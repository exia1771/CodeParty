import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { constants } from 'node:fs';
import { copyFile, chmod, lstat, mkdir, readFile, realpath, rename, rm, writeFile } from 'node:fs/promises';
import { homedir, release } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { windowsDrivePath, workspacePath } from './workspace.mjs';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
const systemEnv = ['PATH', 'HOME', 'USERPROFILE', 'SystemRoot', 'ComSpec', 'PATHEXT',
  'TEMP', 'TMP', 'TMPDIR', 'LANG', 'LC_ALL', 'WSL_DISTRO_NAME', 'WSL_INTEROP'];

const text = value => typeof value === 'string' && value.trim() ? value.trim() : null;
const wsl = /microsoft/i.test(release());

function fail(code, message) {
  return Object.assign(new Error(message), { code });
}

function log(level, event, fields = {}) {
  process.stdout.write(`${JSON.stringify({ ts: new Date().toISOString(), level, event, ...fields })}\n`);
}

export async function availableCloneFiles(home, names) {
  const files = [];
  for (const name of names) {
    try {
      if ((await lstat(path.join(home, name))).isFile()) files.push(name);
    } catch (error) {
      if (error.code !== 'ENOENT') throw error;
    }
  }
  return files;
}

/**
 * A controlled source-host launcher for branch clones.
 *
 * It authenticates as the source Receiver Connector, lists only that connector's pending
 * launch intents, claims one with the source and clone instance ids, writes a clone-owned
 * config under the supervisor state dir, spawns the configured harness entrypoint with the
 * clone token, and reports starting/ready/failed back with the clone token. It never reads
 * or forwards the source membership, conversation, prompt, or native ids.
 */
const defaultFailedReportRetryMs = [200, 500, 1000];
const defaultFailedReportBudgetMs = 4000;
const defaultFailedReportAttemptTimeoutMs = 1500;

export class CloneSupervisor {
  #sourceToken;
  #abort = new AbortController();

  constructor(config, { sourceToken, cloneCache, fetchImpl = fetch, spawnImpl = spawn, retryBaseMs = 2000, retryMaxMs = 60000, pollMs = null, failedReportRetryMs = defaultFailedReportRetryMs, failedReportBudgetMs = defaultFailedReportBudgetMs } = {}) {
    this.config = config;
    this.cloneCache = cloneCache;
    this.preparing = new Set();
    this.fetch = fetchImpl;
    this.spawn = spawnImpl;
    this.#sourceToken = text(sourceToken);
    this.children = new Map();
    this.pendingFailedReports = new Set();
    this.stopping = false;
    this.failures = new Map();
    this.retryAt = new Map();
    this.requestedLaunches = new Map();
    this.retryBaseMs = retryBaseMs;
    this.retryMaxMs = retryMaxMs;
    this.pollMsOverride = Number.isSafeInteger(pollMs) && pollMs > 0 ? pollMs : null;
    this.failedReportRetryMs = Array.isArray(failedReportRetryMs)
      ? failedReportRetryMs.filter(ms => Number.isSafeInteger(ms) && ms >= 0)
      : defaultFailedReportRetryMs;
    this.failedReportBudgetMs = Number.isSafeInteger(failedReportBudgetMs) && failedReportBudgetMs > 0
      ? failedReportBudgetMs
      : defaultFailedReportBudgetMs;
  }

  static async fromFile(file) {
    const raw = JSON.parse(await readFile(file, 'utf8'));
    if (!raw || typeof raw !== 'object') throw fail('CONFIG_INVALID', 'supervisor config must be an object');
    if (!text(raw.hub?.base_url)) throw fail('CONFIG_INVALID', 'hub.base_url is required');
    if (!UUID.test(raw.source_receiver_instance_id ?? '')) throw fail('CONFIG_INVALID', 'source_receiver_instance_id is required');
    if (!text(raw.state_dir)) throw fail('CONFIG_INVALID', 'state_dir is required');
    if (!text(raw.launch?.command)) throw fail('CONFIG_INVALID', 'launch.command is required');
    if (!Array.isArray(raw.launch?.args)) throw fail('CONFIG_INVALID', 'launch.args must be an array');
    if (!text(raw.launch?.config_template)) throw fail('CONFIG_INVALID', 'launch.config_template is required');
    return new CloneSupervisor(raw);
  }

  get token() {
    const name = text(this.config.hub.token_env) ?? 'HARNESSHUB_TOKEN';
    return this.#sourceToken ?? text(process.env[name]);
  }

  get pollMs() {
    if (this.pollMsOverride !== null) return this.pollMsOverride;
    return Number.isSafeInteger(this.config.poll_ms) && this.config.poll_ms >= 500 ? this.config.poll_ms : 1000;
  }

  async hub(pathname, { method = 'GET', token = this.token, body, signal, timeoutMs = 30_000 } = {}) {
    if (!token) throw fail('TOKEN_MISSING', 'supervisor token is not set');
    const timeout = AbortSignal.timeout(timeoutMs);
    const response = await this.fetch(`${this.config.hub.base_url.replace(/\/+$/, '')}${pathname}`, {
      method,
      headers: { authorization: `Bearer ${token}`, ...(body ? { 'content-type': 'application/json' } : {}) },
      body: body ? JSON.stringify(body) : undefined,
      signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
    });
    const parsed = await response.json().catch(() => null);
    if (!response.ok) {
      const code = parsed?.error?.code ?? `HTTP_${response.status}`;
      throw Object.assign(fail(code, parsed?.error?.message ?? `Hub returned ${response.status}`), { status: response.status });
    }
    return parsed?.data ?? parsed;
  }

  async pending() {
    const value = await this.hub('/api/v1/receiver-launches/pending', { signal: this.#abort.signal });
    return Array.isArray(value) ? value.filter(item => UUID.test(item?.agent_id ?? '')) : [];
  }

  async start() {
    await this.#ensurePrivateDirectory(this.config.state_dir, 'state_dir');
    log('info', 'supervisor-started', { pollMs: this.pollMs });
    let maintenance;
    let nextMaintenance = 0;
    while (!this.stopping) {
      try {
        const intents = await this.pending();
        const now = Date.now();
        for (const intent of intents) {
          if (this.stopping) break;
          if (this.children.has(intent.agent_id)) continue;
          if (Array.isArray(this.config.agent_ids) && this.config.agent_ids.length > 0
            && !this.config.agent_ids.includes(intent.agent_id)) continue;
          // Leave space for an explicit start while restoring older clones after a restart.
          const starting = [...this.children.values()].filter(child => !child.ready).length;
          if (starting >= (intent.user_requested === true ? 2 : 1)) continue;
          if (intent.user_requested === true && typeof intent.expires_at === 'string'
            && this.requestedLaunches.get(intent.agent_id) !== intent.expires_at) {
            this.requestedLaunches.set(intent.agent_id, intent.expires_at);
            this.failures.delete(intent.agent_id);
            this.retryAt.delete(intent.agent_id);
          }
          if ((this.retryAt.get(intent.agent_id) ?? 0) > now) continue;
          await this.launch(intent).catch(error => {
            this.#scheduleRetry(intent.agent_id);
            log('warn', 'clone-launch-failed', { agentId: intent.agent_id, code: error?.code ?? 'UNKNOWN' });
          });
        }
      } catch (error) {
        if (this.stopping) break;
        log('warn', 'pending-failed', { code: error?.code ?? 'UNKNOWN', retryMs: this.pollMs });
      }
      if (this.cloneCache && !this.stopping && !maintenance && Date.now() >= nextMaintenance) {
        nextMaintenance = Date.now() + 6 * 60 * 60 * 1000;
        maintenance = this.cloneCache.sweep({
          busy: id => this.children.has(id) || this.preparing.has(id),
          signal: this.#abort.signal,
        }).then(result => log('info', 'clone-cache-maintained', result))
          .catch(() => log('warn', 'clone-cache-maintenance-failed'))
          .finally(() => { maintenance = null; });
      }
      await delay(this.pollMs, undefined, { signal: this.#abort.signal }).catch(error => {
        if (!this.stopping) throw error;
      });
    }
    await this.stopChildren();
    await maintenance;
    log('info', 'supervisor-stopped');
  }

  async stop() {
    this.stopping = true;
    this.#abort.abort();
  }

  async launch(intent) {
    const cloneInstanceId = randomUUID();
    const claim = await this.hub('/api/v1/receiver-launches/claim', {
      method: 'POST',
      signal: this.#abort.signal,
      body: {
        agent_id: intent.agent_id,
        source_receiver_instance_id: this.config.source_receiver_instance_id,
        clone_receiver_instance_id: cloneInstanceId,
        ...(text(this.config.host_key) ? { host_key: this.config.host_key } : {}),
      },
    });
    if (!UUID.test(claim?.connector_id ?? '') || !text(claim?.access_token)) {
      throw fail('CLAIM_INVALID', 'claim response has no connector/token');
    }

    const state = { intent, cloneInstanceId, token: claim.access_token, ready: false, exited: false };
    this.preparing.add(intent.agent_id);
    try {
      state.child = await this.#spawn(state, claim);
    } catch (error) {
      await this.#reportFailed(state, `prepare:${error?.code ?? 'UNKNOWN'}`);
      throw error;
    } finally {
      this.preparing.delete(intent.agent_id);
    }
    const child = state.child;
    this.children.set(intent.agent_id, state);
    const finish = async detail => {
      if (state.finished) return state.finished;
      state.exited = true;
      clearTimeout(state.readyTimeout);
      clearTimeout(state.readyRetry);
      this.children.delete(intent.agent_id);
      if (!this.stopping) this.#scheduleRetry(intent.agent_id);
      state.finished = this.#reportFailed(state, detail);
      return state.finished;
    };
    state.finish = finish;
    child.once('error', error => { void finish(`spawn:${error?.code ?? 'UNKNOWN'}`); });
    child.once('exit', (code, signal) => {
      void finish(`exit:${code ?? signal ?? 'unknown'}`);
      log('warn', 'clone-exited', { agentId: intent.agent_id, code: code ?? null, signal: signal ?? null });
    });
    const timeoutMs = Number.isSafeInteger(this.config.launch.ready_timeout_ms)
      ? this.config.launch.ready_timeout_ms : 30_000;
    state.readyTimeout = setTimeout(() => {
      if (state.ready || state.exited) return;
      void finish('ready_timeout');
      child.kill('SIGTERM');
    }, timeoutMs);
    state.readyTimeout.unref?.();
    this.#watchOutput(state);
  }

  async #spawn(state, claim) {
    const { intent, cloneInstanceId } = state;
    const stateDir = await this.#ensurePrivateDirectory(this.config.state_dir, 'state_dir');
    const cloneDir = path.resolve(stateDir, 'clones', intent.agent_id);
    await this.#ensurePrivateDirectory(cloneDir, 'clone directory');
    const configPath = path.join(cloneDir, 'config.json');
    const cloneStateDir = path.join(cloneDir, 'state');
    const requestedWorkspace = text(claim.workspace) ?? text(intent.workspace);
    const workspace = requestedWorkspace === null ? null : workspacePath(requestedWorkspace);
    const config = JSON.parse(await readFile(this.config.launch.config_template, 'utf8'));
    const templateAuth = config.hub ?? {};
    const native = config.dsh ?? config.codex ?? config.antigravity ?? config.minimax ?? config.claude;
    if (!native || typeof native !== 'object') throw fail('CONFIG_INVALID', 'Unsupported clone harness configuration');
    const windowsNative = wsl && native === config.codex && /\.exe$/i.test(native.executable ?? '');
    const cloneHome = windowsNative
      ? await this.#mountedCodexHome(native.home, intent.agent_id)
      : await this.#ensurePrivateDirectory(path.join(cloneDir, 'home'), 'clone home');
    await this.cloneCache?.prepare(intent.agent_id, cloneHome);
    if (windowsNative && workspace && !windowsDrivePath(workspace))
      throw fail('WORKSPACE_UNSUPPORTED', 'Windows Codex needs a Windows drive workspace');
    config.hub = { base_url: this.config.hub.base_url, token_env: 'HARNESSHUB_TOKEN' };
    if (native === config.dsh) {
      // DSH follows providers through a separate overlay, while sessions use cloneHome.
      for (const name of Object.keys(native.extra_env ?? {})) {
        if (name.toUpperCase() === 'DSH_HOME') delete native.extra_env[name];
      }
    } else {
      delete config.native_follow;
    }
    native.home = cloneHome;
    native.workspace = workspace ?? path.join(windowsNative ? cloneHome : cloneDir, 'workspace');
    config.state_dir = cloneStateDir;
    await this.#ensurePrivateDirectory(cloneStateDir, 'clone state directory');
    if (!workspace) await mkdir(native.workspace, { recursive: true, mode: 0o700 });
    await this.#prepareHome(cloneHome, windowsNative);
    const temporaryConfig = path.join(cloneDir, `.config-${randomUUID()}.tmp`);
    try {
      await writeFile(temporaryConfig, JSON.stringify(config, null, 2), { mode: 0o600, flag: 'wx' });
      await this.#assertPrivateFile(temporaryConfig, 'clone config');
      await rename(temporaryConfig, configPath);
    } finally {
      await rm(temporaryConfig, { force: true });
    }
    const protectedNames = new Set(['HARNESSHUB_TOKEN', 'HARNESSHUB_RECEIVER_CREDENTIAL',
      this.config.hub.token_env, this.config.hub.credential_env, templateAuth.token_env, templateAuth.credential_env]
      .filter(Boolean).map(name => name.toUpperCase()));
    const env = Object.fromEntries([...systemEnv, ...(this.config.launch.passthrough_env ?? [])]
      .filter(name => typeof name === 'string' && !protectedNames.has(name.toUpperCase()) && process.env[name] !== undefined)
      .map(name => [name, process.env[name]]));
    env.HARNESSHUB_TOKEN = state.token;
    env.HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID = cloneInstanceId;
    // A replacement can have the same display name as a retired clone. Pin discovery
    // to this claim, without persisting the binding in the template or native home.
    const membershipId = claim.membership_id ?? intent.clone_membership_id;
    if (UUID.test(membershipId)) env.HARNESSHUB_CLONE_MEMBERSHIP_ID = membershipId;
    const args = this.config.launch.args.map(value => String(value).replaceAll('{config}', configPath));
    log('info', 'clone-spawning', { agentId: intent.agent_id, connectorId: claim.connector_id, branchId: intent.branch_id });
    return this.spawn(this.config.launch.command, args, {
      cwd: this.config.launch.cwd ?? process.cwd(), env, stdio: ['ignore', 'pipe', 'pipe'],
    });
  }

  async #mountedCodexHome(source, agentId) {
    if (typeof source !== 'string' || !windowsDrivePath(source) || path.posix.normalize(source) !== source ||
        /^\/mnt\/[a-z]\/?$/i.test(source) || !(await lstat(source)).isDirectory() || await realpath(source) !== source)
      throw fail('STATE_DIR_PERMISSIONS', 'Windows Codex needs a dedicated, real home directory on a Windows drive');
    // DrvFs may not expose POSIX modes. Use a child of the existing native
    // receiver home so both the directory and new files inherit its Windows ACL.
    const root = path.join(source, 'harnesshub-clones');
    const home = path.join(root, agentId);
    for (const directory of [root, home]) {
      await mkdir(directory, { mode: 0o700, recursive: true });
      if (!(await lstat(directory)).isDirectory() || await realpath(directory) !== directory)
        throw fail('STATE_DIR_PERMISSIONS', 'The Windows Codex clone home cannot be a symbolic link');
    }
    return home;
  }

  async #prepareHome(target, windowsNative) {
    const source = text(this.config.launch.copy_home_from);
    if (!source) return;
    for (const name of this.config.launch.copy_home_files ?? []) {
      const parts = typeof name === 'string' ? name.split('/') : [];
      if (!parts.length || parts.some(part => !/^[A-Za-z0-9_.-]+$/.test(part) || part === '.' || part === '..'))
        throw fail('CONFIG_INVALID', 'copy_home_files must contain relative file paths');
      let inputDirectory = source;
      let outputDirectory = target;
      for (const part of parts.slice(0, -1)) {
        inputDirectory = path.join(inputDirectory, part);
        if (!(await lstat(inputDirectory)).isDirectory()) throw fail('CONFIG_INVALID', 'Invalid clone home file directory');
        const destination = path.join(outputDirectory, part);
        outputDirectory = await this.#ensurePrivateDirectory(destination, 'clone login directory');
        if (path.relative(destination, outputDirectory))
          throw fail('STATE_DIR_PERMISSIONS', 'The clone login directory must stay inside the clone home');
      }
      const input = path.join(inputDirectory, parts.at(-1));
      if (!(await lstat(input)).isFile()) throw fail('CONFIG_INVALID', 'Invalid clone home file');
      const output = path.join(outputDirectory, parts.at(-1));
      const existing = await lstat(output).catch(error => { if (error.code !== 'ENOENT') throw error; });
      if (existing) {
        if (!existing.isFile()) throw fail('CONFIG_INVALID', 'Invalid clone home destination');
        await this.#assertPrivateFile(output, 'copied clone home file', windowsNative);
        continue;
      }
      await copyFile(input, output, constants.COPYFILE_EXCL);
      await this.#assertPrivateFile(output, 'copied clone home file', windowsNative);
    }
  }

  #watchOutput(state) {
    const pattern = text(this.config.launch.ready_pattern);
    for (const stream of [state.child.stdout, state.child.stderr]) {
      let buffer = '';
      stream?.on('data', chunk => {
        if (state.ready || state.exited) return;
        const lines = (buffer + chunk.toString('utf8')).split('\n');
        buffer = lines.pop().slice(-8192);
        for (const line of lines) {
          try {
            const event = JSON.parse(line)?.event;
            if (pattern ? event === pattern : event === 'connector-started' || event === 'clone-receiver-ready') {
              void this.markReady(state).catch(() => {});
              break;
            }
          } catch { /* ignore non-JSON output */ }
        }
      });
    }
  }

  async markReady(state) {
    if (state.ready || state.exited || state.reportingReady) return;
    // The child finished starting. Hub queueing can delay the acknowledgement
    // without making this a startup failure.
    clearTimeout(state.readyTimeout);
    state.reportingReady = true;
    try {
      await this.report(state, 'ready', null);
      if (state.exited) return;
      state.ready = true;
      this.failures.delete(state.intent.agent_id);
      this.retryAt.delete(state.intent.agent_id);
      this.requestedLaunches.delete(state.intent.agent_id);
      log('info', 'clone-ready', { agentId: state.intent.agent_id, receiverInstanceId: state.cloneInstanceId });
    } catch (error) {
      if (state.exited || this.stopping) return;
      if ([401, 403, 404].includes(error?.status)) {
        state.child.kill('SIGTERM');
        return;
      }
      clearTimeout(state.readyRetry);
      state.readyRetry = setTimeout(() => { void this.markReady(state); }, this.pollMs);
      state.readyRetry.unref?.();
    } finally {
      state.reportingReady = false;
    }
  }

  report(state, value, detail, { timeoutMs, signal } = {}) {
    return this.hub('/api/v1/receiver-launches/state', {
      method: 'POST',
      token: state.token,
      signal,
      timeoutMs: timeoutMs ?? (this.stopping ? 5000 : 30_000),
      body: {
        agent_id: state.intent.agent_id,
        receiver_instance_id: state.cloneInstanceId,
        state: value,
        ...(detail ? { detail: String(detail).slice(0, 1000) } : {}),
      },
    });
  }

  #canRetryFailedReport(error) {
    if (error?.code === 'TOKEN_MISSING') return false;
    const status = error?.status;
    if (status === undefined) return true;
    return status === 408 || status === 429 || status >= 500;
  }

  #reportFailed(state, detail) {
    const run = (async () => {
      const budgetMs = this.failedReportBudgetMs;
      const deadline = Date.now() + budgetMs;
      const budget = new AbortController();
      const budgetTimer = setTimeout(() => {
        budget.abort(fail('EXIT_REPORT_TIMEOUT', 'clone exit report budget exceeded'));
      }, budgetMs);
      budgetTimer.unref?.();
      const maxAttemptMs = this.failedReportRetryMs.length === 0
        ? budgetMs
        : Math.max(1, Math.min(defaultFailedReportAttemptTimeoutMs, Math.ceil(budgetMs / 2)));
      const maxAttempts = this.failedReportRetryMs.length + 1;
      let lastError = null;
      try {
        for (let attempt = 0; attempt < maxAttempts; attempt += 1) {
          const remaining = deadline - Date.now();
          if (remaining <= 0 || budget.signal.aborted) break;
          const timeoutMs = Math.max(1, Math.min(remaining, maxAttemptMs));
          try {
            await this.report(state, 'failed', detail, { timeoutMs, signal: budget.signal });
            return;
          } catch (error) {
            lastError = error;
            if (!this.#canRetryFailedReport(error) || attempt >= this.failedReportRetryMs.length) break;
            const remainingAfter = deadline - Date.now();
            const waitMs = this.failedReportRetryMs[attempt];
            if (remainingAfter <= waitMs || budget.signal.aborted) break;
            try {
              await delay(waitMs, undefined, { signal: budget.signal });
            } catch {
              break;
            }
          }
        }
      } finally {
        clearTimeout(budgetTimer);
      }
      if (lastError && ![401, 403, 404, 409].includes(lastError?.status)) {
        log('warn', 'clone-exit-report-failed', {
          agentId: state.intent.agent_id,
          receiverInstanceId: state.cloneInstanceId,
          detail: detail ? String(detail).slice(0, 120) : null,
          code: lastError?.code ?? 'UNKNOWN',
          status: lastError?.status ?? null,
        });
      }
    })();
    this.pendingFailedReports.add(run);
    run.finally(() => { this.pendingFailedReports.delete(run); });
    return run;
  }

  #scheduleRetry(agentId) {
    const failures = (this.failures.get(agentId) ?? 0) + 1;
    this.failures.set(agentId, failures);
    // 2s, 4s, 8s ... capped at 60s; one clone's gate never blocks another clone.
    const exponent = Math.min(failures - 1, 16);
    const delayMs = Math.min(this.retryMaxMs, this.retryBaseMs * 2 ** exponent);
    this.retryAt.set(agentId, Date.now() + delayMs);
    log('info', 'clone-retry-scheduled', { agentId, failures, retryInMs: delayMs });
  }

  async #ensurePrivateDirectory(target, label) {
    const resolved = path.resolve(target);
    this.#validateDirectoryLocation(resolved, label);
    await mkdir(resolved, { recursive: true, mode: 0o700 });
    const info = await lstat(resolved);
    if (!info.isDirectory() || (process.platform !== 'win32' && (info.mode & 0o777) !== 0o700)) {
      throw fail('STATE_DIR_PERMISSIONS',
        `${label} must be a dedicated private directory (0700), not a link. Use a new state_dir or fix the permissions of ${resolved}.`);
    }
    const canonical = await realpath(resolved);
    if (canonical !== resolved) this.#validateDirectoryLocation(canonical, label);
    return canonical;
  }

  #validateDirectoryLocation(resolved, label) {
    if (resolved === path.parse(resolved).root || resolved === '/tmp' || resolved === '/var/tmp'
      || resolved === path.resolve(homedir())) {
      throw fail('STATE_DIR_PERMISSIONS',
        `${label} must be a dedicated clone directory, not ${resolved}; use a state_dir such as /tmp/harnesshub-clone`);
    }
    if (wsl && /^\/mnt\/[a-z](\/|$)/i.test(resolved)) {
      throw fail('STATE_DIR_PERMISSIONS',
        `${label} must be on a Linux filesystem under WSL, not ${resolved} on /mnt; use a state_dir such as /tmp/harnesshub-clone`);
    }
  }

  async #assertPrivateFile(file, label, windowsNative = false) {
    const original = await lstat(file);
    if (!original.isFile() || original.nlink !== 1) {
      throw fail('STATE_DIR_PERMISSIONS', `${label} must be a private regular file: ${file}`);
    }
    if (process.platform === 'win32' || windowsNative) return;
    await chmod(file, 0o600).catch(() => {});
    const info = await lstat(file);
    if (!info.isFile() || (info.mode & 0o077) !== 0) {
      throw fail('STATE_DIR_PERMISSIONS',
        `${label} must be private (0600); ${file} is ${(info.mode & 0o777).toString(8)}. Use a state_dir on a Linux filesystem, not DrvFs /mnt.`);
    }
  }

  async stopChildren() {
    const children = [...this.children.values()];
    const reports = children.map(state => {
      const report = state.finish('source_receiver_stopped');
      state.child.kill('SIGTERM');
      return report;
    });
    await Promise.allSettled(new Set([...reports, ...this.pendingFailedReports]));
  }
}
