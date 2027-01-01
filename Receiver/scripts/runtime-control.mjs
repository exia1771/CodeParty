// Shared Node lifecycle supervisor, non-destructive legacy service detector, and full
// control plane shared by scripts/receiver-cli.mjs and ui/server.mjs.
import { execFile, spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import { open, readFile, rm, stat, unlink } from 'node:fs/promises';
import http from 'node:http';
import { createHash } from 'node:crypto';
import { createInterface } from 'node:readline';
import { homedir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { promisify } from 'node:util';
import { saveBrowseRoots } from '../common/browse-roots-cli.mjs';
import { connectionSettings, retainedAccessToken, validateConnectionUpdate } from '../common/connection-settings.mjs';
import { globalCustomEnvConfigFile, readCustomEnvState, readRuntimeCustomEnv, saveCustomEnv } from '../common/custom-env.mjs';
import { inspectBrowseRoots, readEndpointProfileSnapshot } from '../common/endpoint-profile.mjs';
import { extensionConfigVersion, normalizeExtensions, saveExtensions } from '../common/extensions.mjs';
import { normalizeHubUrl } from '../common/hub-auth-scope.mjs';
import { currentLang, msg, normalizeLang } from '../common/locale.mjs';
import { followOf, followVersion, normalizeFollow, normalizeNativeModels, normalizeSources, saveFollow } from '../common/native-harness.mjs';
import { configuredSettings, saveSettings, settingsVersion, validateSettings } from '../common/runtime-settings.mjs';
import { secretRedactor } from '../common/secret-redaction.mjs';
import { combinedSecretNames, normalizeSharedBindings, readSharedMcpCache, saveSharedBindings, sharedBindingsVersion, stateDirOf } from '../common/shared-mcp.mjs';
import { antigravityGoogleSignInSource, antigravityLoginFiles, antigravityLoginFilesSnapshot, hasAntigravityWindowsSignIn } from '../antigravity/src/native/sign-in.mjs';
import {
  CREDENTIAL_ENV_NAME,
  NON_RESTART_EXIT_CODES,
  RECEIVER_ROOT,
  TOKEN_ENV_NAME,
  acquireInstanceLock,
  appendInstanceLog,
  buildInstanceEnvironment,
  buildNativeCommandEnvironment,
  collectInstanceSecrets,
  declaredSecretsFor,
  discoverTargets,
  ensureClaudeDependencies,
  ensurePrivateDir,
  existsRegularFile,
  experimentalReason,
  inferHubUrl,
  initializeInstanceConfig,
  inspectInstanceLock,
  inspectOptionalCapabilities,
  integrationByName,
  integrationDescription,
  isProcessAlive,
  listCandidates,
  listIntegrations,
  markRestartRequired,
  normalizeProxyInput,
  parseTargetName,
  processStartedAtIso,
  readConsoleConfig,
  readEnvFile,
  readExitRecord,
  readInstanceLogs,
  readJsonSafe,
  readRestartRequired,
  restartRequiredFor,
  readScopedEnvValue,
  readUnitMetadata,
  recordExit,
  redactProxyEntries,
  resolveExecutable,
  runtimeFault,
  saveConsoleConfig,
  scopedValue,
  targetInstance,
  validateHubUrl,
  validateReceiverCredentialValue,
  validateTokenValue,
  writeEnvFile,
  writePrivateFileAtomic,
  writeUnitMetadata,
} from './runtime-config.mjs';

const execFileAsync = promisify(execFile);
const BACKOFF_MS = [2000, 5000, 10000, 30000];
const SAFE_SECRET_KEY = /^[A-Za-z_][A-Za-z0-9_]*$/;

async function fileFingerprint(file) {
  const info = await stat(file).catch(() => null);
  if (!info?.isFile()) return { exists: false, hash: null, mtimeMs: 0 };
  const text = await readFile(file).catch(() => Buffer.alloc(0));
  return { exists: true, hash: createHash('sha256').update(text).digest('hex'), mtimeMs: info.mtimeMs };
}

async function runCmdSilent(cmd, args, { timeout = 1500, env } = {}) {
  try {
    const { stdout, stderr } = await execFileAsync(cmd, args, { timeout, env, windowsHide: true });
    return { ok: true, code: 0, stdout: String(stdout ?? ''), stderr: String(stderr ?? '') };
  } catch (error) {
    return {
      ok: false,
      code: typeof error.code === 'number' ? error.code : 1,
      stdout: String(error.stdout ?? ''),
      stderr: String(error.stderr ?? ''),
    };
  }
}

export async function inspectLegacyService(shared, instance, { env = process.env, probes = {} } = {}) {
  if (shared.platform === 'win32') {
    const winName = instance.winServiceName;
    if (!winName) return { exists: false, manager: null, unitName: null, scope: null, active: 'inactive', enabled: null, hint: null };
    const installed = await readJsonSafe(shared.legacyInstalledFile, null);
    const inManifest = Boolean(installed && (Array.isArray(installed)
      ? installed.includes(instance.target) || installed.includes(winName)
      : installed[instance.target] || installed[winName] || installed.targets?.[instance.target]));
    const scQuery = probes.scQuery
      ? await probes.scQuery(winName)
      : await runCmdSilent('sc.exe', ['query', winName], { timeout: 1500, env });
    const exists = scQuery.ok || inManifest;
    if (!exists) return { exists: false, manager: null, unitName: winName, scope: 'machine', active: 'inactive', enabled: null, hint: null };
    const running = /STATE\s*:\s*\d+\s+RUNNING/i.test(scQuery.stdout);
    const qc = probes.scQc
      ? await probes.scQc(winName)
      : await runCmdSilent('sc.exe', ['qc', winName], { timeout: 1500, env });
    const autoStart = /START_TYPE\s*:\s*\d+\s+AUTO_START/i.test(qc.stdout);
    return {
      exists: true,
      manager: 'windows-scm',
      scope: 'machine',
      unitName: winName,
      active: running ? 'active' : 'inactive',
      enabled: qc.ok ? autoStart : null,
      hint: msg(
        `检测到旧版 Windows SCM 服务 ${winName}（${running ? '运行中' : '已停止'}）。请先用旧脚本或服务管理器停用/卸载，再由 codeparty-receiver up 接管。`,
        `Legacy Windows SCM service ${winName} detected (${running ? 'running' : 'stopped'}). Stop/uninstall it cleanly before running via codeparty-receiver up.`,
      ),
    };
  }

  const home = env.HOME || homedir();
  const unitFilename = `${instance.serviceName}.service`;
  const userUnit = probes.userUnitPath ?? path.join(env.XDG_CONFIG_HOME || path.join(home, '.config'), 'systemd', 'user', unitFilename);
  const systemUnit = probes.systemUnitPath ?? path.join('/etc/systemd/system', unitFilename);

  let foundPath = null;
  let scope = null;
  if (existsSync(userUnit)) { foundPath = userUnit; scope = 'user'; }
  else if (existsSync(systemUnit)) { foundPath = systemUnit; scope = 'system'; }
  if (!foundPath) {
    return { exists: false, manager: null, scope: null, unitName: unitFilename, active: 'inactive', enabled: null, hint: null };
  }

  const systemctlArgs = scope === 'user' ? ['--user'] : [];
  const activeRes = probes.systemctlActive
    ? await probes.systemctlActive(unitFilename, scope)
    : await runCmdSilent('systemctl', [...systemctlArgs, 'is-active', unitFilename], { timeout: 1500, env });
  const enabledRes = probes.systemctlEnabled
    ? await probes.systemctlEnabled(unitFilename, scope)
    : await runCmdSilent('systemctl', [...systemctlArgs, 'is-enabled', unitFilename], { timeout: 1500, env });
  const activeState = activeRes.stdout.trim() === 'active' || activeRes.stdout.trim() === 'activating'
    ? 'active'
    : activeRes.stdout.trim() === 'failed'
      ? 'failed'
      : 'inactive';
  const enabledText = enabledRes.stdout.trim();
  const enabled = enabledText === 'enabled' ? true : enabledText === 'disabled' ? false : null;

  return {
    exists: true,
    manager: 'systemd',
    scope,
    unitName: unitFilename,
    active: activeState,
    enabled,
    hint: msg(
      `检测到旧版 systemd 服务 ${unitFilename}（${scope === 'user' ? '用户级' : '系统级'}，${activeState === 'active' ? '运行中' : '未运行'}）。新 npm 运行时不会自动停用它；如需迁移，请先用旧 systemctl 停用再由 up 托管。`,
      `Legacy systemd unit ${unitFilename} detected (${scope}, ${activeState}). The npm runtime will not stop it automatically; disable the old unit before switching to codeparty-receiver up.`,
    ),
  };
}

export async function inspectLegacyConsole({ env = process.env, platform = process.platform } = {}) {
  if (platform === 'win32') {
    const reg = await runCmdSilent('reg.exe', ['query', 'HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run', '/v', 'HarnessHubReceiverConsole'], { timeout: 1500, env });
    if (reg.ok) {
      return { exists: true, manager: 'windows-run', unitName: 'HarnessHubReceiverConsole', active: 'unknown' };
    }
    return { exists: false, manager: null, unitName: null, active: 'inactive' };
  }
  const home = env.HOME || homedir();
  const userUnit = path.join(env.XDG_CONFIG_HOME || path.join(home, '.config'), 'systemd', 'user', 'harnesshub-receiver-console.service');
  const sysUnit = '/etc/systemd/system/harnesshub-receiver-console.service';
  if (existsSync(userUnit)) {
    const res = await runCmdSilent('systemctl', ['--user', 'is-active', 'harnesshub-receiver-console.service'], { timeout: 1500, env });
    return { exists: true, manager: 'systemd', unitName: 'harnesshub-receiver-console.service', active: res.stdout.trim() || 'unknown' };
  }
  if (existsSync(sysUnit)) {
    const res = await runCmdSilent('systemctl', ['is-active', 'harnesshub-receiver-console.service'], { timeout: 1500, env });
    return { exists: true, manager: 'systemd', unitName: 'harnesshub-receiver-console.service', active: res.stdout.trim() || 'unknown' };
  }
  return { exists: false, manager: null, unitName: null, active: 'inactive' };
}

const WORKER_WRAPPER = path.join(RECEIVER_ROOT, 'scripts', 'windows-service-worker.mjs');

export async function terminateChildTree(child, { timeoutMs = 6000, processGroup = process.platform !== 'win32' } = {}) {
  if (!child || child.exitCode !== null || child.signalCode !== null) {
    return { exited: true, forced: false };
  }
  const pid = child.pid;
  const closed = new Promise(resolve => child.once('close', () => resolve(true)));
  let graceSent = false;

  if (process.platform === 'win32') {
    // Windows child.kill() hard-terminates without emitting SIGTERM and breaks parent-PID /T tree cleanup.
    // Match windows-service-worker.mjs by sending IPC shutdown first while keeping bounded taskkill fallback.
    if (child.connected) {
      graceSent = true;
      try { child.send({ shutdown: true }, () => {}); } catch { graceSent = false; }
    }
  } else {
    try {
      child.kill('SIGTERM');
      graceSent = true;
    } catch {
      if (child.connected) {
        graceSent = true;
        try { child.send({ shutdown: true }, () => {}); } catch { graceSent = false; }
      }
    }
  }

  if (graceSent && timeoutMs > 0) {
    await Promise.race([closed, delay(timeoutMs)]);
  }

  let forced = false;
  if (child.exitCode === null && child.signalCode === null) {
    forced = true;
    if (process.platform === 'win32') {
      const taskkillExe = path.join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', 'taskkill.exe');
      const res = await runCmdSilent(taskkillExe, ['/PID', String(pid), '/T', '/F'], { timeout: 5000 });
      if (!res.ok) {
        try { child.kill(); } catch { /* ignore */ }
      }
    } else {
      if (processGroup && pid && pid !== process.pid) {
        try { process.kill(-pid, 'SIGKILL'); } catch {
          try { child.kill('SIGKILL'); } catch { /* ignore */ }
        }
      } else {
        try { child.kill('SIGKILL'); } catch { /* ignore */ }
      }
    }
    await Promise.race([closed, delay(2000)]);
  } else if (process.platform !== 'win32' && processGroup && pid && pid !== process.pid) {
    // Reap any stray grandchild remaining in the detached process group after leader exit.
    try {
      process.kill(-pid, 0);
      try { process.kill(-pid, 'SIGTERM'); } catch {}
      await delay(150);
      try { process.kill(-pid, 'SIGKILL'); } catch {}
    } catch { /* process group already gone */ }
  }

  const exited = child.exitCode !== null || child.signalCode !== null || !isProcessAlive(pid);
  return { exited, forced };
}

function formatWorkerLine(rawLine, fallbackLevel, redact) {
  const line = String(rawLine ?? '').trim();
  if (!line) return null;
  try {
    const parsed = JSON.parse(line);
    if (parsed && typeof parsed === 'object' && parsed.event) {
      return {
        level: parsed.level || fallbackLevel,
        event: String(parsed.event),
        fields: Object.fromEntries(Object.entries(parsed).filter(([k]) => !['ts', 'level', 'event'].includes(k))),
      };
    }
  } catch { /* raw text line */ }
  return { level: fallbackLevel, event: 'worker-output', fields: { message: redact(line) } };
}

class ManagedWorker {
  constructor(supervisor, instance) {
    this.supervisor = supervisor;
    this.instance = instance;
    this.state = 'inactive';
    this.pid = null;
    this.startedAt = null;
    this.lastExit = null;
    this.child = null;
    this.lock = null;
    this.stopRequested = false;
    this.restartTimer = null;
    this.backoffIndex = 0;
    this.stoppingPromise = null;
    this.donePromise = Promise.resolve();
  }

  snapshot() {
    return {
      target: this.instance.target,
      active: this.state,
      pid: this.pid,
      startedAt: this.startedAt,
      managedBy: this.supervisor.mode,
      lastExit: this.lastExit,
    };
  }

  async start() {
    if (this.stoppingPromise) await this.stoppingPromise;
    if (this.child && this.child.exitCode === null && this.child.signalCode === null) {
      return this.snapshot();
    }
    if (this.restartTimer) {
      clearTimeout(this.restartTimer);
      this.restartTimer = null;
    }
    this.stopRequested = false;

    const legacy = await inspectLegacyService(this.supervisor.shared, this.instance, { env: this.supervisor.env });
    if (legacy.active === 'active') {
      throw runtimeFault('LEGACY_SERVICE_ACTIVE', legacy.hint, 409);
    }

    const config = await readJsonSafe(this.instance.configFile, null);
    if (!config) {
      throw runtimeFault('NOT_INSTALLED', msg(
        `实例 ${this.instance.target} 尚未初始化配置。`,
        `Instance ${this.instance.target} is not configured yet.`,
        this.supervisor.lang,
      ), 400);
    }

    const { env: workerEnv } = await buildInstanceEnvironment(this.supervisor.shared, this.instance, config, this.supervisor.env, {
      lang: this.supervisor.lang,
    });
    if (this.instance.integration.name === 'claude-code') {
      await ensureClaudeDependencies({
        env: { ...this.supervisor.env, ...workerEnv },
        lang: this.supervisor.lang,
        bin: config?.claude?.executable || null,
        root: this.supervisor.capabilityRoot || RECEIVER_ROOT,
      });
    }
    const secrets = await collectInstanceSecrets(this.supervisor.shared, this.instance, workerEnv);
    const redact = secretRedactor(secrets);

    this.lock = await acquireInstanceLock(this.instance, {
      mode: this.supervisor.mode,
      extra: { supervisorPid: process.pid },
    });

    await this.#spawnAttempt(workerEnv, redact);
    return this.snapshot();
  }

  async #spawnAttempt(workerEnv, redact) {
    const entry = path.join(RECEIVER_ROOT, this.instance.integration.entry);
    if (!existsSync(entry)) {
      await this.#releaseLock();
      throw runtimeFault('ENTRYPOINT_MISSING', `Missing worker entrypoint: ${entry}`, 500);
    }
    this.state = 'activating';
    this.startedAt = new Date().toISOString();
    this.supervisor.emitChange(this.instance.target);
    await appendInstanceLog(this.instance, 'info', 'supervisor-starting', { mode: this.supervisor.mode }, redact);

    const spawnedAt = Date.now();
    const spawnArgs = existsSync(WORKER_WRAPPER)
      ? [WORKER_WRAPPER, entry, this.instance.configFile]
      : [entry, '--config', this.instance.configFile];
    const child = spawn(process.execPath, spawnArgs, {
      cwd: RECEIVER_ROOT,
      env: workerEnv,
      stdio: ['ignore', 'pipe', 'pipe', 'ipc'],
      windowsHide: true,
      detached: process.platform !== 'win32',
    });
    this.child = child;
    this.pid = child.pid ?? null;
    this.state = 'active';
    this.supervisor.emitChange(this.instance.target);

    const forwardStream = (stream, level) => {
      if (!stream) return;
      const rl = createInterface({ input: stream, crlfDelay: Infinity });
      rl.on('line', line => {
        const formatted = formatWorkerLine(line, level, redact);
        if (!formatted) return;
        void appendInstanceLog(this.instance, formatted.level, formatted.event, formatted.fields, redact).catch(() => {});
        this.supervisor.onLog?.(this.instance.target, formatted);
      });
    };
    forwardStream(child.stdout, 'info');
    forwardStream(child.stderr, 'info');

    this.donePromise = new Promise(resolve => {
      child.once('error', async error => {
        await appendInstanceLog(this.instance, 'error', 'worker-spawn-error', { code: error.code || 'SPAWN_FAILED' }, redact).catch(() => {});
      });
      child.once('close', async (code, signal) => {
        this.child = null;
        this.pid = null;
        const ranMs = Date.now() - spawnedAt;
        if (ranMs >= 30_000) this.backoffIndex = 0;
        const nonRestart = this.stopRequested || NON_RESTART_EXIT_CODES.has(code) || (signal && ['SIGINT', 'SIGTERM'].includes(signal));
        const record = {
          pid: child.pid ?? null,
          exitStatus: code ?? (signal ? 1 : 0),
          signal: signal ?? null,
          restart: !nonRestart,
          reason: this.stopRequested ? 'stopped-by-supervisor' : nonRestart ? 'non-retryable-exit' : 'transient-exit',
        };
        this.lastExit = record;
        await recordExit(this.instance, record).catch(() => {});
        await appendInstanceLog(this.instance, record.exitStatus === 0 || this.stopRequested ? 'info' : 'error', 'worker-exited', {
          code: record.exitStatus,
          signal: record.signal,
          willRestart: !nonRestart,
        }, redact).catch(() => {});

        if (this.stopRequested || nonRestart) {
          this.state = this.stopRequested || code === 0 ? 'inactive' : 'failed';
          await this.#releaseLock();
          this.supervisor.emitChange(this.instance.target);
          resolve(record);
          return;
        }

        const waitMs = BACKOFF_MS[Math.min(this.backoffIndex, BACKOFF_MS.length - 1)];
        this.backoffIndex += 1;
        this.state = 'activating';
        this.supervisor.emitChange(this.instance.target);
        this.restartTimer = setTimeout(async () => {
          this.restartTimer = null;
          if (this.stopRequested) return;
          try {
            const nextCfg = await readJsonSafe(this.instance.configFile, null);
            if (!nextCfg) throw new Error('missing config');
            const refreshed = await buildInstanceEnvironment(this.supervisor.shared, this.instance, nextCfg, this.supervisor.env, {
              lang: this.supervisor.lang,
            });
            const nextSecrets = await collectInstanceSecrets(this.supervisor.shared, this.instance, refreshed.env);
            await this.#spawnAttempt(refreshed.env, secretRedactor(nextSecrets));
          } catch (err) {
            this.state = 'failed';
            await appendInstanceLog(this.instance, 'error', 'supervisor-restart-blocked', { code: err.code || 'RESTART_FAILED' }, redact).catch(() => {});
            await this.#releaseLock();
            this.supervisor.emitChange(this.instance.target);
            resolve(record);
          }
        }, waitMs);
        resolve(record);
      });
    });
  }

  isActive() {
    return Boolean(
      (this.child && this.child.exitCode === null && this.child.signalCode === null)
      || this.restartTimer
      || this.state === 'active'
      || this.state === 'activating',
    );
  }

  async stop({ timeoutMs = 6000 } = {}) {
    if (this.stoppingPromise) return this.stoppingPromise;
    this.stoppingPromise = (async () => {
      this.stopRequested = true;
      if (this.restartTimer) {
        clearTimeout(this.restartTimer);
        this.restartTimer = null;
      }
      const targetChild = this.child;
      const targetPid = targetChild?.pid ?? this.pid;
      let treeResult = { exited: true, forced: false };
      if (targetChild) {
        treeResult = await terminateChildTree(targetChild, { timeoutMs });
      }
      await this.donePromise.catch(() => {});
      if (!treeResult.exited || (targetPid && isProcessAlive(targetPid))) {
        throw runtimeFault('STOP_FAILED', msg(
          `实例 ${this.instance.target} 工作进程（PID ${targetPid}）在超时后仍未退出。`,
          `Worker process for ${this.instance.target} (PID ${targetPid}) failed to exit within timeout.`,
          this.supervisor.lang,
        ), 500);
      }
      this.state = 'inactive';
      this.pid = null;
      await this.#releaseLock();
      this.supervisor.emitChange(this.instance.target);
    })().finally(() => {
      this.stoppingPromise = null;
    });
    return this.stoppingPromise;
  }

  async #releaseLock() {
    if (this.lock) {
      await this.lock.release().catch(() => {});
      this.lock = null;
    }
  }
}

function externalManagedHint(target, lock, lang = null) {
  const modeLabel = lock?.mode || 'external';
  const pidLabel = lock?.pid ? `PID ${lock.pid}` : msg('未知进程', 'unknown PID', lang);
  return msg(
    `实例 ${target} 正由外部进程托管（模式：${modeLabel}，${pidLabel}）；当前仅提供只读状态，请在原终端或对应进程管理器中停止或重启。`,
    `Instance ${target} is externally managed (mode ${modeLabel}, ${pidLabel}); status is read-only here — stop or restart it from its own terminal or process manager.`,
    lang,
  );
}

export function createSupervisor({
  shared,
  mode = 'up',
  env = process.env,
  lang = null,
  onLog = null,
  onStateChange = null,
  capabilityRoot = RECEIVER_ROOT,
} = {}) {
  const workers = new Map();
  let shuttingDown = false;
  const supervisorPid = process.pid;

  const ensureWorker = rawTarget => {
    const instance = typeof rawTarget === 'string' ? targetInstance(shared, rawTarget) : rawTarget;
    let worker = workers.get(instance.target);
    if (!worker) {
      worker = new ManagedWorker(api, instance);
      workers.set(instance.target, worker);
    }
    return worker;
  };

  const assertNotExternallyManaged = async instance => {
    const externalLock = await inspectInstanceLock(instance);
    if (externalLock && externalLock.supervisorPid !== supervisorPid) {
      throw runtimeFault('EXTERNAL_MANAGED', externalManagedHint(instance.target, externalLock, lang), 409);
    }
    const legacy = await inspectLegacyService(shared, instance, { env });
    if (legacy.active === 'active') {
      throw runtimeFault('LEGACY_SERVICE_ACTIVE', legacy.hint, 409);
    }
  };

  const api = {
    shared,
    mode,
    env,
    lang,
    onLog,
    capabilityRoot,
    emitChange(target) {
      onStateChange?.(target);
    },
    getStatus(target) {
      return workers.get(target)?.snapshot() ?? null;
    },
    listStatuses() {
      return [...workers.values()].map(w => w.snapshot());
    },
    async start(rawTarget) {
      if (shuttingDown) throw runtimeFault('SHUTTING_DOWN', 'Supervisor is shutting down.', 503);
      const instance = typeof rawTarget === 'string' ? targetInstance(shared, rawTarget) : rawTarget;
      const worker = ensureWorker(instance);
      if (!worker.isActive()) await assertNotExternallyManaged(instance);
      const snap = await worker.start();
      return { ok: true, supervisorPid, ...snap };
    },
    async stop(rawTarget, { timeoutMs = 6000 } = {}) {
      const instance = targetInstance(shared, typeof rawTarget === 'string' ? rawTarget : rawTarget.target, { allowUnsupported: true });
      const worker = workers.get(instance.target);
      if (!worker || !worker.isActive()) {
        await assertNotExternallyManaged(instance);
        return { ok: true, target: instance.target, active: 'inactive', stopped: false, alreadyStopped: true, supervisorPid };
      }
      await worker.stop({ timeoutMs });
      const remainingLock = await inspectInstanceLock(instance);
      if (remainingLock) {
        if (remainingLock.supervisorPid !== supervisorPid) {
          throw runtimeFault('EXTERNAL_MANAGED', externalManagedHint(instance.target, remainingLock, lang), 409);
        }
        throw runtimeFault('STOP_FAILED', msg(
          `实例 ${instance.target} 停止后锁文件仍被占用（PID ${remainingLock.pid}）。`,
          `Instance ${instance.target} remains locked after stop attempt (PID ${remainingLock.pid}).`,
          lang,
        ), 500);
      }
      return { ok: true, target: instance.target, active: 'inactive', stopped: true, alreadyStopped: false, supervisorPid };
    },
    async restart(rawTarget, { timeoutMs = 6000 } = {}) {
      if (shuttingDown) throw runtimeFault('SHUTTING_DOWN', 'Supervisor is shutting down.', 503);
      const instance = typeof rawTarget === 'string' ? targetInstance(shared, rawTarget) : rawTarget;
      const worker = ensureWorker(instance);
      if (!worker.isActive()) await assertNotExternallyManaged(instance);
      else await worker.stop({ timeoutMs });
      const snap = await worker.start();
      return { ok: true, supervisorPid, ...snap };
    },
    async startAllEnabled() {
      const targets = await discoverTargets(shared);
      const report = [];
      for (const item of targets) {
        const unit = await readUnitMetadata(item);
        const enabled = unit ? unit.enabled : false;
        if (!enabled) {
          report.push({ target: item.target, action: 'skipped', reason: 'disabled' });
          continue;
        }
        const lock = await inspectInstanceLock(item);
        if (lock && lock.supervisorPid !== process.pid) {
          report.push({ target: item.target, action: 'skipped', reason: 'externally-locked', pid: lock.pid, mode: lock.mode });
          continue;
        }
        const legacy = await inspectLegacyService(shared, item, { env });
        if (legacy.active === 'active') {
          report.push({ target: item.target, action: 'skipped', reason: 'legacy-active', hint: legacy.hint });
          continue;
        }
        try {
          await api.start(item);
          report.push({ target: item.target, action: 'started' });
        } catch (error) {
          report.push({ target: item.target, action: 'failed', code: error.code || 'START_FAILED', message: error.message });
        }
      }
      return report;
    },
    async shutdown({ timeoutMs = 6000 } = {}) {
      shuttingDown = true;
      await Promise.allSettled([...workers.values()].map(w => w.stop({ timeoutMs })));
    },
  };
  return api;
}

export async function runSingleInstanceForeground(shared, rawTarget, { env = process.env, lang = null } = {}) {
  const instance = targetInstance(shared, rawTarget);
  const legacy = await inspectLegacyService(shared, instance, { env });
  if (legacy.active === 'active') {
    throw runtimeFault('LEGACY_SERVICE_ACTIVE', legacy.hint, 409);
  }
  const activeLock = await inspectInstanceLock(instance);
  if (activeLock) {
    throw runtimeFault('INSTANCE_LOCKED', msg(
      `实例 ${instance.target} 已经在运行中（PID ${activeLock.pid}，模式 ${activeLock.mode}）。`,
      `Instance ${instance.target} is already running (PID ${activeLock.pid}, mode ${activeLock.mode}).`,
      lang,
    ), 409);
  }

  let finished = false;
  let stopping = false;
  let finalCode = 0;
  let resolveDone;
  const donePromise = new Promise(resolve => { resolveDone = resolve; });

  const workerSupervisor = createSupervisor({
    shared,
    mode: 'run',
    env,
    lang,
    onStateChange: () => {
      const snap = workerSupervisor.getStatus(instance.target);
      if (snap && (snap.active === 'inactive' || snap.active === 'failed')) {
        if (!finished) {
          finished = true;
          finalCode = snap.lastExit?.exitStatus ?? (snap.active === 'failed' ? 1 : 0);
          resolveDone(finalCode);
        }
      }
    },
  });

  const onSignal = () => {
    if (stopping) return;
    stopping = true;
    void workerSupervisor.shutdown().then(() => {
      if (!finished) {
        finished = true;
        resolveDone(0);
      }
    });
  };
  process.on('SIGINT', onSignal);
  process.on('SIGTERM', onSignal);
  try {
    await workerSupervisor.start(instance);
    return await donePromise;
  } finally {
    process.off('SIGINT', onSignal);
    process.off('SIGTERM', onSignal);
    await workerSupervisor.shutdown().catch(() => {});
  }
}

export async function readActiveControl(shared) {
  const record = await readJsonSafe(shared.controlFile, null);
  if (!record?.pid || !record?.port || !record?.controlToken) return null;
  if (!isProcessAlive(record.pid)) return null;
  return record;
}

export async function sendControlRequest(shared, payload, { timeoutMs = 15000 } = {}) {
  const control = await readActiveControl(shared);
  if (!control) return null;
  const body = JSON.stringify(payload);
  return new Promise((resolve, reject) => {
    const req = http.request({
      host: '127.0.0.1',
      port: control.port,
      path: '/api/internal/supervisor',
      method: 'POST',
      timeout: timeoutMs,
      headers: {
        Host: `127.0.0.1:${control.port}`,
        'Content-Type': 'application/json',
        'Content-Length': Buffer.byteLength(body),
        'X-Control-Token': control.controlToken,
      },
    }, res => {
      let text = '';
      res.setEncoding('utf8');
      res.on('data', chunk => { text += chunk; });
      res.on('end', () => {
        try {
          const parsed = JSON.parse(text);
          if (res.statusCode >= 400) {
            reject(runtimeFault(parsed.code || 'CONTROL_ERROR', parsed.error || parsed.output || `HTTP ${res.statusCode}`, res.statusCode));
            return;
          }
          if (parsed && typeof parsed === 'object' && parsed.supervisorPid !== undefined && parsed.supervisorPid !== control.pid) {
            reject(runtimeFault('CONTROL_MISMATCH', `Active console supervisor PID mismatch (${parsed.supervisorPid} !== ${control.pid}).`, 409));
            return;
          }
          if (payload?.action === 'stop' && parsed?.active !== 'inactive') {
            reject(runtimeFault('STOP_FAILED', `Supervisor did not confirm stopped state for ${payload.target}.`, 500));
            return;
          }
          resolve(parsed);
        } catch {
          reject(runtimeFault('CONTROL_ERROR', text || `HTTP ${res.statusCode}`, res.statusCode));
        }
      });
    });
    req.on('timeout', () => {
      req.destroy(runtimeFault('CONTROL_TIMEOUT', 'Timed out waiting for running console supervisor.'));
    });
    req.on('error', err => {
      if (err.code === 'ECONNREFUSED') resolve(null);
      else reject(err);
    });
    req.end(body);
  });
}

async function runIntegrationNativeCli(shared, instance, action, extraEnv = {}, { lang = null } = {}) {
  const entry = path.join(RECEIVER_ROOT, instance.integration.nativeEntry);
  const env = { ...extraEnv };
  const effectiveLang = normalizeLang(lang) || normalizeLang(currentLang());
  if (effectiveLang) env.HARNESSHUB_LANG = effectiveLang;
  const { stdout } = await execFileAsync(process.execPath, [entry, ...(effectiveLang ? ['--lang', effectiveLang] : []), action, instance.configFile], {
    cwd: RECEIVER_ROOT,
    env,
    // Model discovery starts the Harness. Allow its own deadline (90s for DSH) and cleanup.
    timeout: action === 'models' ? 120_000 : 20_000,
    windowsHide: true,
  }).catch(err => {
    if (err.killed || err.code === 'ETIMEDOUT') {
      throw runtimeFault('NATIVE_TIMEOUT', action === 'models'
        ? msg('读取原生模型超时，请检查程序能否正常启动。', 'Reading native models timed out. Check that the program starts correctly.', effectiveLang)
        : msg('检测本机配置超时。', 'Detecting local settings timed out.', effectiveLang), 400);
    }
    // execFile's default error includes the full command and config path.
    throw runtimeFault('NATIVE_FAILED', String(err.stderr || '').trim()
      || msg('读取原生信息失败。', 'Native query failed.', effectiveLang), 400);
  });
  return JSON.parse(String(stdout).trim());
}

function invocationFor(executable, args, env, extra = {}) {
  const lower = String(executable ?? '').toLowerCase();
  const isNodeScript = lower.endsWith('.mjs') || lower.endsWith('.js') || lower.endsWith('.cjs');
  const isBatch = process.platform === 'win32' && (lower.endsWith('.cmd') || lower.endsWith('.bat'));
  const cmd = isNodeScript ? process.execPath : executable;
  const fullArgs = isNodeScript ? [executable, ...args] : args;
  return { cmd, fullArgs, options: { env, windowsHide: true, shell: isBatch, ...extra } };
}

async function runNativeCliSync(executable, args, { env, stdinText = '', timeout = 20000 } = {}) {
  const { cmd, fullArgs, options } = invocationFor(executable, args, env, { stdio: ['pipe', 'pipe', 'pipe'] });
  return new Promise((resolve, reject) => {
    const child = spawn(cmd, fullArgs, options);
    let stdout = '';
    let stderr = '';
    const timer = setTimeout(() => {
      try { child.kill(); } catch {}
      reject(runtimeFault('TIMEOUT', 'Command timed out.'));
    }, timeout);
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    child.on('error', err => { clearTimeout(timer); reject(err); });
    child.on('close', code => {
      clearTimeout(timer);
      resolve({ code: code ?? 1, stdout, stderr });
    });
    child.stdin.on('error', () => {});
    child.stdin.end(stdinText);
  });
}

function inspectBrowseRootsQuick(config) {
  return {
    roots: Array.isArray(config?.browse_roots) ? config.browse_roots : [],
    hasConfigured: Array.isArray(config?.browse_roots),
  };
}

function summarizeStatusFromLogs(logsText, exitRecord, activeState, legacy) {
  const lines = String(logsText ?? '').split(/\r?\n/).filter(Boolean);
  let lastEvent = null;
  let failureEvent = null;
  let sawStart = false;
  for (let i = lines.length - 1; i >= 0; i--) {
    try {
      const parsed = JSON.parse(lines[i]);
      if (!lastEvent && parsed.event) lastEvent = parsed;
      if (parsed.event === 'supervisor-starting' || parsed.event === 'connector-started') {
        sawStart = true;
      }
      if (!sawStart && !failureEvent && (parsed.level === 'error' || parsed.event === 'fatal' || parsed.event === 'worker-exited')) {
        failureEvent = parsed;
      }
    } catch { /* ignore non-JSON line */ }
  }
  return { lastEvent, failureEvent, exitRecord, activeState, legacy };
}

export async function inspectTargetStatus(shared, instance, { supervisor = null, env = process.env, lang = null } = {}) {
  const config = await readJsonSafe(instance.configFile, null);
  const unit = await readUnitMetadata(instance);
  const lock = await inspectInstanceLock(instance);
  const legacy = await inspectLegacyService(shared, instance, { env });
  const exitRecord = await readExitRecord(instance);
  const logsText = await readInstanceLogs(instance, { lines: 80 });

  let supSnap = supervisor?.getStatus(instance.target) ?? null;
  const activeControl = supervisor ? null : await readActiveControl(shared);
  if (!supSnap && activeControl) {
    const queried = await sendControlRequest(shared, { action: 'status', target: instance.target }, { timeoutMs: 1500 }).catch(() => null);
    if (queried && queried.supervisorPid === activeControl.pid) supSnap = queried;
  }
  const ownerPid = supervisor ? process.pid : (activeControl?.pid ?? null);
  const lockOwnedBySupervisor = Boolean(lock && ownerPid && lock.supervisorPid === ownerPid);

  let active = 'inactive';
  let pid = null;
  let managedBy = unit?.managedBy ?? null;
  let since = null;
  let externalManaged = false;
  let managementHint = null;
  if (supSnap && (supSnap.active === 'active' || supSnap.active === 'activating' || supSnap.active === 'failed')) {
    active = supSnap.active;
    pid = supSnap.pid;
    managedBy = supSnap.managedBy;
    since = supSnap.startedAt;
  } else if (lock) {
    active = 'active';
    pid = lock.pid;
    managedBy = lock.mode || 'external-run';
    since = lock.startedAt;
    if (!lockOwnedBySupervisor) {
      externalManaged = true;
      managementHint = externalManagedHint(instance.target, lock, lang);
    }
  } else if (legacy.active === 'active') {
    active = 'active';
    managedBy = legacy.manager;
    externalManaged = true;
    managementHint = legacy.hint;
  } else if (exitRecord && exitRecord.exitStatus !== 0 && exitRecord.reason !== 'stopped-by-supervisor') {
    active = 'failed';
  }

  const hubUrl = config?.hub?.base_url ?? null;
  const token = await readScopedEnvValue(instance.tokenFile, config?.hub?.token_env || TOKEN_ENV_NAME, hubUrl, {
    requireScopeOnMismatch: false,
  }).catch(() => null);
  const credential = await readScopedEnvValue(shared.credentialFile, config?.hub?.credential_env || CREDENTIAL_ENV_NAME, hubUrl, {
    requireScopeOnMismatch: false,
  }).catch(() => null);
  const proxyMap = await readEnvFile(instance.proxyFile);
  const secretsMap = await readEnvFile(instance.secretsFile);
  const declaredSecrets = config ? await declaredSecretsFor(instance, config).catch(() => []) : [];
  const customEnv = await readCustomEnvState(instance.configFile, { declaredSecrets }).catch(() => ({ entries: [], version: null, invalid: true }));
  const sharedMcp = config ? await readSharedMcpCache(config, { configFile: instance.configFile }).catch(() => null) : null;
  const endpointProfile = config && stateDirOf(config)
    ? await readEndpointProfileSnapshot(stateDirOf(config)).catch(() => null)
    : null;
  const section = config?.[instance.integration.section] ?? {};
  const autostart = unit ? Boolean(unit.enabled) : false;

  const summary = summarizeStatusFromLogs(logsText, exitRecord, active, legacy);
  const restart = await readRestartRequired(instance);
  if (!since && pid) since = await processStartedAtIso(pid);
  const restartRequired = restartRequiredFor(restart, since, active);

  return {
    target: instance.target,
    integration: instance.integration.name,
    instance: instance.instance,
    serviceName: instance.serviceName,
    configFile: instance.configFile,
    dataDir: instance.dataDir,
    configured: Boolean(config),
    active,
    substate: active === 'active' ? 'running' : active === 'failed' ? 'failed' : 'dead',
    autostart,
    enabled: autostart,
    pid,
    managedBy,
    externalManaged,
    controllable: !externalManaged,
    managementHint,
    since,
    configDir: instance.configDir,
    dataDir: instance.dataDir,
    restartRequired,
    restartReason: restartRequired ? restart.reason : null,
    hubUrl,
    executable: section.executable ?? null,
    home: section.home ?? null,
    workspace: section.workspace ?? null,
    tokenSaved: Boolean(token?.value),
    credentialSaved: Boolean(credential?.value),
    authMode: token?.validScope ? 'token' : credential?.validScope ? 'discovery' : 'none',
    secretsPresent: Object.fromEntries(Object.keys(secretsMap).filter(k => secretsMap[k]).map(k => [k, true])),
    proxy: redactProxyEntries(proxyMap),
    customEnv,
    settings: config ? configuredSettings(config, instance.integration.section) : null,
    settingsVersion: config ? settingsVersion(config, instance.integration.section) : null,
    connection: config ? connectionSettings(config, instance.integration.section) : null,
    extensions: config ? normalizeExtensions(config.extensions ?? []) : [],
    extensionsVersion: config ? extensionConfigVersion(config.extensions ?? []) : null,
    sharedMcp,
    sharedBindings: config ? normalizeSharedBindings(config.shared_mcp_bindings ?? {}) : {},
    sharedBindingsVersion: config ? sharedBindingsVersion(config.shared_mcp_bindings ?? {}) : null,
    nativeFollow: config ? { follow: followOf(config), version: followVersion(config) } : null,
    browseRoots: config ? inspectBrowseRootsQuick(config) : null,
    endpointProfile,
    experimental: experimentalReason(instance.integration, lang),
    experimentalAccepted: Boolean(unit?.acceptedExperimental),
    legacyService: legacy.exists ? legacy : null,
    exitRecord,
    summary,
    logsText,
  };
}

export function createRuntimeController({ shared, env = process.env, supervisor = null, capabilityRoot = RECEIVER_ROOT } = {}) {
  const ctrl = {
    shared,
    supervisor,
    env,

    async capabilities({ lang = null } = {}) {
      return inspectOptionalCapabilities({ env, platform: shared.platform, lang, root: capabilityRoot });
    },

    async describe({ lang = null } = {}) {
      const credMap = await readEnvFile(shared.credentialFile);
      const targets = await discoverTargets(shared);
      const consoleCfg = await readConsoleConfig(shared);
      const activeControl = await readActiveControl(shared);
      const legacyConsole = await inspectLegacyConsole({ env, platform: shared.platform });
      const capabilities = await inspectOptionalCapabilities({ env, platform: shared.platform, lang, root: capabilityRoot });
      const targetDetails = await Promise.all(targets.map(item => inspectTargetStatus(shared, item, { supervisor, env, lang })));
      return {
        manager: 'node',
        platform: shared.platform,
        systemd: null,
        capabilities,
        credentialSaved: Boolean(credMap[CREDENTIAL_ENV_NAME]),
        credentialHubUrl: credMap.HARNESSHUB_MANAGED_HUB_URL ?? null,
        console: {
          ...consoleCfg,
          running: Boolean(supervisor || activeControl),
          pid: supervisor ? process.pid : activeControl?.pid ?? null,
          mode: supervisor ? supervisor.mode : activeControl?.mode ?? null,
          port: consoleCfg.port,
          legacy: legacyConsole.exists ? legacyConsole : null,
        },
        integrations: listIntegrations({ platform: shared.platform }).map(item => ({
          name: item.name,
          description: integrationDescription(item, lang),
          service: item.serviceBase,
          dirname: item.dirname,
          program: item.program,
          section: item.section,
          binVar: item.binVar,
          secrets: [...item.secrets],
          secretLabels: item.secretLabels,
          login: [...item.login],
          native: [...item.native],
          experimental: experimentalReason(item, lang),
          targets: targetDetails.filter(t => t.integration === item.name),
        })),
        targets: targetDetails,
      };
    },

    async install(rawTarget, {
      hubUrl = null,
      bin = null,
      token = null,
      secrets = {},
      acceptExperimental = false,
      enable = true,
      startNow = true,
      lang = null,
    } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const expNote = experimentalReason(instance.integration, lang);
      const existingUnit = await readUnitMetadata(instance);
      if (expNote && !acceptExperimental && !existingUnit?.acceptedExperimental) {
        throw runtimeFault('EXPERIMENTAL_REQUIRED', msg(
          `${instance.integration.name} 目前处于实验阶段：${expNote}\n如确认接入，请加上 --accept-experimental。`,
          `${instance.integration.name} is experimental: ${expNote}\nPass --accept-experimental to confirm.`,
          lang,
        ), 400);
      }

      const cleanHubUrl = await inferHubUrl(shared, hubUrl, env);
      const { config, upgraded } = await initializeInstanceConfig(shared, instance, {
        hubUrl: cleanHubUrl,
        bin,
        env,
        lang,
        root: capabilityRoot,
      });

      if (token) {
        const cleanToken = validateTokenValue(token, lang);
        await writeEnvFile(instance.tokenFile, scopedValue(config.hub.token_env || TOKEN_ENV_NAME, cleanToken, cleanHubUrl), 0o600);
      }
      if (secrets && Object.keys(secrets).length) {
        const existingSecrets = await readEnvFile(instance.secretsFile);
        for (const [k, v] of Object.entries(secrets)) {
          if (!SAFE_SECRET_KEY.test(k)) throw runtimeFault('INVALID_ARGUMENT', `Invalid secret name: ${k}`);
          if (v == null || v === '') delete existingSecrets[k];
          else existingSecrets[k] = String(v).trim();
        }
        await writeEnvFile(instance.secretsFile, existingSecrets, 0o600);
      }

      await writeUnitMetadata(instance, {
        enabled: enable,
        acceptedExperimental: Boolean(acceptExperimental || existingUnit?.acceptedExperimental),
      });

      let startResult = null;
      if (startNow) {
        if (supervisor) {
          startResult = await supervisor.start(instance);
        } else {
          const remote = await sendControlRequest(shared, { action: 'start', target: instance.target }).catch(() => null);
          if (remote) startResult = remote;
        }
      }
      return {
        ok: true,
        target: instance.target,
        configFile: instance.configFile,
        hubUrl: cleanHubUrl,
        executable: config[instance.integration.section]?.executable ?? null,
        upgraded,
        enabled: Boolean(enable),
        started: Boolean(startResult),
      };
    },

    async uninstall(rawTarget, { purge = false, lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget, { allowUnsupported: true });
      const legacy = await inspectLegacyService(shared, instance, { env });
      if (legacy.active === 'active') {
        throw runtimeFault('LEGACY_SERVICE_ACTIVE', legacy.hint, 409);
      }
      if (supervisor) {
        await supervisor.stop(instance.target);
      } else {
        await sendControlRequest(shared, { action: 'stop', target: instance.target });
      }
      const lock = await inspectInstanceLock(instance);
      if (lock) {
        throw runtimeFault('INSTANCE_LOCKED', externalManagedHint(instance.target, lock, lang), 409);
      }
      await rm(instance.unitFile, { force: true });
      if (purge) {
        await rm(instance.configDir, { recursive: true, force: true });
        await rm(instance.dataDir, { recursive: true, force: true });
        if (shared.storageRoot) {
          await rm(path.join(shared.storageRoot, instance.target), { recursive: true, force: true });
        }
      }
      return { ok: true, target: instance.target, purged: Boolean(purge) };
    },

    async start(rawTarget, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      if (supervisor) return supervisor.start(instance);
      const remote = await sendControlRequest(shared, { action: 'start', target: instance.target });
      if (remote) return remote;
      const lock = await inspectInstanceLock(instance);
      if (lock) throw runtimeFault('EXTERNAL_MANAGED', externalManagedHint(instance.target, lock, lang), 409);
      const legacy = await inspectLegacyService(shared, instance, { env });
      if (legacy.active === 'active') throw runtimeFault('LEGACY_SERVICE_ACTIVE', legacy.hint, 409);
      throw runtimeFault('NO_ACTIVE_SUPERVISOR', msg(
        `当前未运行前台总控。请运行 "codeparty-receiver up" 管理全部实例，或运行 "codeparty-receiver run ${instance.target}" 前台启动。`,
        `No active console supervisor is running. Use "codeparty-receiver up" or run "codeparty-receiver run ${instance.target}" in foreground.`,
        lang,
      ), 409);
    },

    async stop(rawTarget, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget, { allowUnsupported: true });
      if (supervisor) return supervisor.stop(instance.target);
      const remote = await sendControlRequest(shared, { action: 'stop', target: instance.target });
      if (remote) return remote;
      const lock = await inspectInstanceLock(instance);
      if (lock) {
        throw runtimeFault('EXTERNAL_MANAGED', externalManagedHint(instance.target, lock, lang), 409);
      }
      const legacy = await inspectLegacyService(shared, instance, { env });
      if (legacy.active === 'active') {
        throw runtimeFault('LEGACY_SERVICE_ACTIVE', legacy.hint, 409);
      }
      return { ok: true, target: instance.target, active: 'inactive', stopped: false, alreadyStopped: true };
    },

    async restart(rawTarget, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      if (supervisor) return supervisor.restart(instance);
      const remote = await sendControlRequest(shared, { action: 'restart', target: instance.target });
      if (remote) return remote;
      const lock = await inspectInstanceLock(instance);
      if (lock) throw runtimeFault('EXTERNAL_MANAGED', externalManagedHint(instance.target, lock, lang), 409);
      const legacy = await inspectLegacyService(shared, instance, { env });
      if (legacy.active === 'active') throw runtimeFault('LEGACY_SERVICE_ACTIVE', legacy.hint, 409);
      throw runtimeFault('NO_ACTIVE_SUPERVISOR', msg(
        `当前未运行前台总控。请运行 "codeparty-receiver up" 或重启外部托管进程。`,
        `No active console supervisor is running. Restart via "codeparty-receiver up" or your external process manager.`,
        lang,
      ), 409);
    },

    async setAutostart(rawTarget, enabled, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      if (!(await existsRegularFile(instance.configFile))) {
        throw runtimeFault('NOT_INSTALLED', msg(`实例 ${instance.target} 尚未配置。`, `Instance ${instance.target} is not configured.`, lang), 404);
      }
      if (enabled && instance.integration.name === 'claude-code') {
        const cfg = await readJsonSafe(instance.configFile, null);
        await ensureClaudeDependencies({ env, lang, bin: cfg?.claude?.executable || null, root: capabilityRoot });
      }
      await writeUnitMetadata(instance, { enabled: Boolean(enabled), acceptedExperimental: true });
      return { ok: true, target: instance.target, autostart: Boolean(enabled) };
    },

    async status(rawTarget, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget, { allowUnsupported: true });
      return inspectTargetStatus(shared, instance, { supervisor, env, lang });
    },

    async logs(rawTarget, { lines = 200 } = {}) {
      const instance = targetInstance(shared, rawTarget, { allowUnsupported: true });
      return readInstanceLogs(instance, { lines });
    },

    async showCredential() {
      const credMap = await readEnvFile(shared.credentialFile);
      return {
        saved: Boolean(credMap[CREDENTIAL_ENV_NAME]),
        hubUrl: credMap.HARNESSHUB_MANAGED_HUB_URL ?? null,
      };
    },

    async setCredential(rawCredential, { hubUrl = null, noRestart = false, lang = null } = {}) {
      const cleanCred = validateReceiverCredentialValue(rawCredential, lang);
      const cleanHub = validateHubUrl(hubUrl || await inferHubUrl(shared, null, env), lang);
      await writeEnvFile(shared.credentialFile, scopedValue(CREDENTIAL_ENV_NAME, cleanCred, cleanHub), 0o600);
      const restarted = [];
      const targets = await discoverTargets(shared);
      for (const item of targets) {
        const config = await readJsonSafe(item.configFile, null);
        const token = await readScopedEnvValue(item.tokenFile, config?.hub?.token_env || TOKEN_ENV_NAME, config?.hub?.base_url).catch(() => null);
        if (token?.value) continue;
        await markRestartRequired(item, 'credential');
        if (!noRestart) {
          const st = await inspectTargetStatus(shared, item, { supervisor, env, lang });
          if (st.active === 'active' && (supervisor || await readActiveControl(shared))) {
            await ctrl.restart(item.target, { lang }).catch(() => {});
            restarted.push(item.target);
          }
        }
      }
      return { ok: true, hubUrl: cleanHub, restarted };
    },

    async clearCredential() {
      await rm(shared.credentialFile, { force: true });
      return { ok: true };
    },

    async setToken(rawTarget, rawToken, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const cleanToken = validateTokenValue(rawToken, lang);
      const cfg = await readJsonSafe(instance.configFile, null);
      const cleanHub = validateHubUrl(cfg?.hub?.base_url || await inferHubUrl(shared, null, env), lang);
      await writeEnvFile(instance.tokenFile, scopedValue(cfg?.hub?.token_env || TOKEN_ENV_NAME, cleanToken, cleanHub), 0o600);
      await markRestartRequired(instance, 'token');
      return { ok: true, target: instance.target, hubUrl: cleanHub };
    },

    async discover(rawTarget, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const cred = await readEnvFile(shared.credentialFile);
      if (!cred[CREDENTIAL_ENV_NAME]) {
        throw runtimeFault('CREDENTIAL_MISSING', msg(
          '当前还没有保存接收端凭据（hhr_...），请先执行 receiver credential set 或在管理页保存凭据。',
          'No receiver credential (hhr_...) saved yet; save one before switching to discovery mode.',
          lang,
        ), 400);
      }
      await rm(instance.tokenFile, { force: true });
      return { ok: true, target: instance.target, mode: 'discovery' };
    },

    async setSecret(rawTarget, keyName, rawValue, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const key = String(keyName ?? '').trim();
      if (!SAFE_SECRET_KEY.test(key)) throw runtimeFault('INVALID_ARGUMENT', msg(`密钥名称不合法：${key}`, `Invalid secret name: ${key}`, lang));
      const cleanValue = String(rawValue ?? '').replace(/[\r\n]/g, '').trim();
      // The environment page and key page share one editable source: keys are stored as secret
      // custom-env entries. A legacy secrets.env value with the same name is removed so the new
      // value cannot be shadowed by a stale duplicate.
      const declaredSecrets = await declaredSecretsFor(instance);
      const state = await readCustomEnvState(instance.configFile, { declaredSecrets });
      const entries = state.entries
        .filter(entry => entry.name !== key)
        .map(entry => (entry.secret
          ? { name: entry.name, secret: true, keep: true }
          : { name: entry.name, secret: false, value: entry.value }));
      if (cleanValue) entries.push({ name: key, secret: true, value: cleanValue });
      await saveCustomEnv(instance.configFile, state.version, { entries }, { declaredSecrets });
      const secretsMap = await readEnvFile(instance.secretsFile);
      if (Object.hasOwn(secretsMap, key)) {
        delete secretsMap[key];
        await writeEnvFile(instance.secretsFile, secretsMap, 0o600);
      }
      await markRestartRequired(instance, 'secret');
      return { ok: true, target: instance.target, key, saved: Boolean(cleanValue) };
    },

    async secretStatus(rawTarget) {
      const instance = targetInstance(shared, rawTarget);
      const secretsMap = await readEnvFile(instance.secretsFile);
      const custom = await readCustomEnvState(instance.configFile, { declaredSecrets: await declaredSecretsFor(instance).catch(() => []) }).catch(() => ({ entries: [] }));
      const fromEnv = (custom.entries ?? []).filter(entry => entry.secret).map(entry => entry.name);
      return Object.fromEntries([...Object.keys(secretsMap).filter(k => secretsMap[k]), ...fromEnv]
        .map(name => [name, true]));
    },

    async showProxy(rawTarget) {
      const instance = targetInstance(shared, rawTarget);
      const map = await readEnvFile(instance.proxyFile);
      return redactProxyEntries(map);
    },

    async setProxy(rawTarget, input, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const config = await readJsonSafe(instance.configFile, null).catch(() => null);
      const normalized = normalizeProxyInput(input, lang, { hubUrl: config?.hub?.base_url ?? null });
      await writeEnvFile(instance.proxyFile, normalized.entries, 0o600);
      await markRestartRequired(instance, 'proxy');
      return { ok: true, target: instance.target, empty: normalized.empty, proxy: redactProxyEntries(normalized.entries) };
    },

    async showCustomEnv(rawTarget) {
      const instance = targetInstance(shared, rawTarget);
      return readCustomEnvState(instance.configFile, { declaredSecrets: await declaredSecretsFor(instance) });
    },

    async setCustomEnv(rawTarget, expectedVersion, input, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const declaredSecrets = await declaredSecretsFor(instance);
      const result = await saveCustomEnv(instance.configFile, expectedVersion, input, { declaredSecrets });
      // An env entry that shadows a declared key is now the single source; drop the old key-file
      // copy so runtime precedence cannot resurrect a stale value.
      const names = new Set((input?.entries ?? []).map(entry => String(entry?.name ?? '').trim()).filter(Boolean));
      const secretsMap = await readEnvFile(instance.secretsFile);
      let changed = false;
      for (const name of Object.keys(secretsMap)) {
        if (names.has(name)) { delete secretsMap[name]; changed = true; }
      }
      if (changed) await writeEnvFile(instance.secretsFile, secretsMap, 0o600);
      await markRestartRequired(instance, 'env');
      return { ok: true, target: instance.target, ...result };
    },

    async showSettings(rawTarget) {
      const instance = targetInstance(shared, rawTarget);
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', `Instance ${instance.target} is not configured.`, 404);
      return {
        settings: configuredSettings(config, instance.integration.section),
        version: settingsVersion(config, instance.integration.section),
      };
    },

    async setSettings(rawTarget, expectedVersion, input) {
      const instance = targetInstance(shared, rawTarget);
      const values = validateSettings(input, instance.integration.section);
      const updated = await saveSettings(instance.configFile, instance.integration.section, values, expectedVersion);
      return { ok: true, target: instance.target, ...updated };
    },

    async showExtensions(rawTarget) {
      const instance = targetInstance(shared, rawTarget);
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', `Instance ${instance.target} is not configured.`, 404);
      const items = normalizeExtensions(config.extensions ?? []);
      return {
        extensions: items,
        version: extensionConfigVersion(items),
        sharedMcp: await readSharedMcpCache(config, { configFile: instance.configFile }).catch(() => null),
        sharedBindings: normalizeSharedBindings(config.shared_mcp_bindings ?? {}),
        sharedBindingsVersion: sharedBindingsVersion(config.shared_mcp_bindings ?? {}),
      };
    },

    async setExtensions(rawTarget, expectedVersion, items) {
      const instance = targetInstance(shared, rawTarget);
      const normalized = normalizeExtensions(items);
      const res = await saveExtensions(instance.configFile, normalized, expectedVersion);
      return { ok: true, target: instance.target, ...res };
    },

    async setSharedBindings(rawTarget, expectedVersion, bindings) {
      const instance = targetInstance(shared, rawTarget);
      const normalized = normalizeSharedBindings(bindings);
      const res = await saveSharedBindings(instance.configFile, normalized, expectedVersion);
      return { ok: true, target: instance.target, ...res };
    },

    async setExtensionSecret(rawTarget, name, rawValue, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', `Instance ${instance.target} is not configured.`, 404);
      const allowed = new Set(await combinedSecretNames(config, { configFile: instance.configFile }));
      if (!allowed.has(name)) {
        throw runtimeFault('UNREGISTERED_SECRET', msg(
          `密钥 ${name} 没有在当前实例的扩展配置中引用。`,
          `Secret ${name} is not referenced in this instance's extension config.`,
          lang,
        ), 400);
      }
      return ctrl.setSecret(rawTarget, name, rawValue, { lang });
    },

    async connectionSet(rawTarget, expectedVersion, input, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', msg(`实例 ${instance.target} 尚未配置。`, `Instance ${instance.target} is not configured.`, lang), 404);
      const section = instance.integration.section;
      const current = connectionSettings(config, section);
      if (expectedVersion !== current.version) {
        throw runtimeFault('SETTINGS_CONFLICT', msg('配置已被外部更新，请重新载入后再保存。', 'Configuration changed externally; reload before saving.', lang), 409);
      }
      const nextHubUrl = input.hubUrl ? validateHubUrl(input.hubUrl, lang) : current.hubUrl;
      const destination = normalizeHubUrl(nextHubUrl);
      const hubChanged = destination !== normalizeHubUrl(current.hubUrl);
      const nextToken = input.token ? validateTokenValue(input.token, lang) : null;
      let hasMatchingReceiverCredential = false;
      if (hubChanged && !nextToken) {
        const credential = await readScopedEnvValue(shared.credentialFile, config.hub?.credential_env || CREDENTIAL_ENV_NAME, destination);
        hasMatchingReceiverCredential = Boolean(credential.value && credential.managedHubUrl === destination);
        if (!hasMatchingReceiverCredential) {
          throw runtimeFault('TOKEN_REQUIRED', msg(
            '更换 Hub 地址时必须同时提供新 Token（或已绑定目标 Hub 的接收端凭据）。',
            'Changing Hub URL requires a matching access token (or a receiver credential scoped to that Hub).',
            lang,
          ), 400);
        }
      }

      const nextExec = input.executable !== undefined
        ? (input.executable === null ? null : await resolveExecutable(instance.integration, input.executable, { env, platform: shared.platform, lang }))
        : config[section]?.executable ?? null;
      if (instance.integration.name === 'claude-code') {
        await ensureClaudeDependencies({ env, lang, bin: nextExec, root: capabilityRoot });
      }

      validateConnectionUpdate(config, section, expectedVersion, {
        hubUrl: nextHubUrl,
        executable: nextExec,
        token: nextToken,
      }, { hasMatchingReceiverCredential });

      const tokenVar = config.hub?.token_env || TOKEN_ENV_NAME;
      if (!nextToken) {
        const saved = await readScopedEnvValue(instance.tokenFile, tokenVar, current.hubUrl);
        const retained = hubChanged ? saved.value
          : retainedAccessToken(saved.value, saved.managedHubUrl ?? current.hubUrl, nextHubUrl);
        if (retained && !saved.managedHubUrl) {
          // Bind legacy tokens to the current Hub before the new address can take effect.
          await writeEnvFile(instance.tokenFile, scopedValue(tokenVar, retained, current.hubUrl), 0o600);
        }
      }

      const nextConfig = structuredClone(config);
      nextConfig.hub = { ...(nextConfig.hub ?? {}), base_url: nextHubUrl };
      nextConfig[section] = { ...(nextConfig[section] ?? {}), executable: nextExec };
      if (hubChanged) {
        nextConfig.state_dir = path.join(instance.dataDir, `connector-state-${Date.now().toString(36)}`);
        await ensurePrivateDir(nextConfig.state_dir, 0o700);
      }
      await writePrivateFileAtomic(instance.configFile, `${JSON.stringify(nextConfig, null, 2)}\n`, 0o600);

      if (nextToken) {
        await writeEnvFile(instance.tokenFile, scopedValue(tokenVar, nextToken, nextHubUrl), 0o600);
      }
      return { ok: true, target: instance.target, hubChanged, hubUrl: nextHubUrl, executable: nextExec };
    },

    async browseRootsShow(rawTarget) {
      const instance = targetInstance(shared, rawTarget);
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', `Instance ${instance.target} is not configured.`, 404);
      const native = await followShowSafe(instance, config);
      const inspected = await inspectBrowseRoots({ config, native, env });
      const snapshot = stateDirOf(config) ? await readEndpointProfileSnapshot(stateDirOf(config)).catch(() => null) : null;
      return { ...inspected, snapshot };
    },

    async browseRootsSet(rawTarget, expectedVersion, input) {
      const instance = targetInstance(shared, rawTarget);
      return saveBrowseRoots(instance.configFile, expectedVersion, input);
    },

    async followShow(rawTarget) {
      const instance = targetInstance(shared, rawTarget);
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', `Instance ${instance.target} is not configured.`, 404);
      return { follow: followOf(config), version: followVersion(config) };
    },

    async followDetect(rawTarget, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      if (!instance.integration.native.includes('follow')) {
        throw runtimeFault('UNSUPPORTED', `${instance.integration.name} does not support native follow detection.`, 400);
      }
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', `Instance ${instance.target} is not configured.`, 404);
      const { env: nativeEnv } = await buildNativeCommandEnvironment(shared, instance, config, env, { lang });
      const detected = await runIntegrationNativeCli(shared, instance, 'detect', nativeEnv, { lang });
      return normalizeSources(detected?.sources ? detected : { sources: detected });
    },

    async followSet(rawTarget, expectedVersion, input) {
      const instance = targetInstance(shared, rawTarget);
      if (!instance.integration.native.includes('follow')) {
        throw runtimeFault('UNSUPPORTED', `${instance.integration.name} does not support native follow.`, 400);
      }
      const normalized = input === null ? null : normalizeFollow(input);
      const saved = await saveFollow(instance.configFile, normalized, expectedVersion);
      await markRestartRequired(instance, 'follow');
      return saved;
    },

    async nativeModels(rawTarget, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      if (!instance.integration.native.includes('models')) {
        throw runtimeFault('UNSUPPORTED', `${instance.integration.name} does not expose native models.`, 400);
      }
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', `Instance ${instance.target} is not configured.`, 404);
      // The adapter validates the configured home before applying it to the Harness subprocess.
      const { env: nativeEnv } = await buildInstanceEnvironment(shared, instance, config, env, { hubAuth: 'omit', lang });
      const res = await runIntegrationNativeCli(shared, instance, 'models', nativeEnv, { lang });
      return normalizeNativeModels(res);
    },

    async loginStatus(rawTarget, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', `Instance ${instance.target} is not configured.`, 404);
      if (!instance.integration.login.length) {
        return { state: 'unsupported', label: msg('无需单独登录', 'No interactive sign-in required', lang) };
      }
      const { env: nativeEnv, home, executable } = await buildNativeCommandEnvironment(shared, instance, config, env, { lang });

      if (instance.integration.name === 'codex-app-server') {
        const res = await runNativeCliSync(executable, ['login', 'status'], { env: nativeEnv, timeout: 10000 });
        const out = `${res.stdout}\n${res.stderr}`.replace(/\r/g, '');
        if (res.code !== 0) return { state: 'signed_out', label: msg('未登录', 'Not signed in', lang) };
        if (/ChatGPT/i.test(out)) return { state: 'signed_in', label: msg('ChatGPT 账号', 'ChatGPT account', lang) };
        if (/API key/i.test(out)) return { state: 'signed_in', label: 'API Key' };
        return { state: 'signed_in', label: msg('已登录', 'Signed in', lang) };
      }

      if (instance.integration.name === 'antigravity') {
        // Status must reflect the environment a fresh process would receive: global env, instance
        // env, and secrets.env. Reading only secrets.env hid keys saved from the environment page.
        const { env: launchEnv } = await buildInstanceEnvironment(shared, instance, config, env, { hubAuth: 'optional', lang });
        if (launchEnv.GEMINI_API_KEY || launchEnv.GOOGLE_API_KEY) return { state: 'signed_in', label: 'Gemini API Key' };
        const source = await antigravityGoogleSignInSource(home);
        if (source === 'windows_credential_manager') {
          return { state: 'signed_in', label: msg('Google 账号（Windows 凭据管理器）', 'Google account (Windows Credential Manager)', lang) };
        }
        if (source === 'profile') {
          return { state: 'signed_in', label: msg('Google 账号', 'Google account', lang) };
        }
        return { state: 'signed_out', label: msg('未登录', 'Not signed in', lang) };
      }

      if (instance.integration.name === 'claude-code') {
        const exe = executable || await ensureClaudeDependencies({ env, lang }).catch(() => null);
        if (!exe) return { state: 'signed_out', label: msg('未检测到 Claude CLI', 'Claude CLI not found', lang) };
        const res = await runNativeCliSync(exe, ['auth', 'status', '--json'], { env: nativeEnv, timeout: 10000 });
        const parsed = (() => { try { return JSON.parse(res.stdout); } catch { return null; } })();
        if (!parsed || parsed.loggedIn !== true) return { state: 'signed_out', label: msg('未登录', 'Not signed in', lang) };
        const sub = msg('Claude 订阅账号', 'Claude subscription', lang);
        const labels = {
          'claude.ai': sub,
          claude_ai: sub,
          claudeai: sub,
          oauth_token: sub,
          console: 'Anthropic Console',
          api_key_helper: 'API Key',
          api_key: 'API Key',
        };
        return { state: 'signed_in', label: labels[parsed.authMethod] ?? msg('已登录', 'Signed in', lang) };
      }

      if (instance.integration.name === 'minimax-code') {
        const apiKeyEnv = config?.minimax?.api_key_env ?? 'MINIMAX_API_KEY';
        try {
          const { verifyAuthReady } = await import('../minimax-code/src/native/sign-in.mjs');
          const readiness = await verifyAuthReady({
            home, env: nativeEnv, apiKeyEnv, region: config?.minimax?.region ?? null, executable,
          });
          if (readiness.method === 'oauth:cn') return { state: 'signed_in', label: msg('MiniMax 中国版账号', 'MiniMax CN account', lang) };
          if (readiness.method === 'oauth:en') return { state: 'signed_in', label: msg('MiniMax Global 账号', 'MiniMax Global account', lang) };
          if (readiness.method === 'api_key' || readiness.method === 'api_key_env') return { state: 'signed_in', label: 'API Key' };
          if (readiness.method.startsWith('provider:')) return { state: 'signed_in', label: msg('自定义模型来源', 'Custom provider', lang) };
          return { state: 'signed_in', label: msg('已登录', 'Signed in', lang) };
        } catch {
          return { state: 'signed_out', label: msg('未登录', 'Not signed in', lang) };
        }
      }

      return { state: 'unknown', label: msg('未知', 'Unknown', lang) };
    },

    async logout(rawTarget, { lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', `Instance ${instance.target} is not configured.`, 404);
      if (followOf(config)) {
        throw runtimeFault('FOLLOW_PROTECTED', msg(
          `实例 ${instance.target} 当前正跟随本机 ${instance.integration.program === 'codex' ? 'Codex' : 'CLI'} 配置：为保护本机个人账号，禁止从接收端退出登录。`,
          `Instance ${instance.target} is following a local ${instance.integration.program === 'codex' ? 'Codex' : 'CLI'} home; logout is refused to protect your personal account.`,
          lang,
        ), 400);
      }
      const { env: nativeEnv, home, executable } = await buildNativeCommandEnvironment(shared, instance, config, env, { lang });
      if (instance.integration.name === 'codex-app-server') {
        const authFile = path.join(home, 'auth.json');
        const before = await fileFingerprint(authFile);
        const res = await runNativeCliSync(executable, ['logout'], { env: nativeEnv, timeout: 10000 });
        if (res.code !== 0) throw runtimeFault('LOGOUT_FAILED', (res.stderr || res.stdout || 'Logout failed').trim());
        const after = await fileFingerprint(authFile);
        const statusAfter = await runNativeCliSync(executable, ['login', 'status'], { env: nativeEnv, timeout: 10000 }).catch(() => ({ code: 1 }));
        if (statusAfter.code === 0 || (before.exists && after.exists && after.hash === before.hash)) {
          throw runtimeFault('LOGOUT_UNCONFIRMED', msg(
            'Codex 退出命令已返回，但 CLI 仍报告已登录或本地 auth 凭据仍在；未确认退出，请检查 CODEX_HOME。',
            'The Codex sign-out command returned but the CLI still reports signed in or the local auth credential is still present; sign-out is unconfirmed. Check CODEX_HOME.', lang,
          ), 409);
        }
        await markRestartRequired(instance, 'logout');
        return { ok: true };
      }
      if (instance.integration.name === 'antigravity') {
        if (await hasAntigravityWindowsSignIn()) {
          throw runtimeFault('SHARED_SIGN_IN', msg(
            '此 Google 登录由 Windows 凭据管理器共享。请在 Antigravity CLI 内运行 /logout。',
            'This Google sign-in is shared through Windows Credential Manager. Run /logout in the Antigravity CLI.', lang,
          ), 409);
        }
        // A receiver-wide GEMINI_API_KEY cannot be removed for just one instance.
        const globalEnv = await readRuntimeCustomEnv(globalCustomEnvConfigFile(shared.sharedConfigDir)).catch(() => ({ names: [] }));
        if (globalEnv.names.some(name => /^(GEMINI|GOOGLE)_API_KEY$/i.test(name))) {
          throw runtimeFault('SHARED_ENV_KEY', msg(
            'GEMINI_API_KEY 仍由 Receiver 全局环境变量提供；请先在全局环境变量中删除，再退出此实例。',
            'GEMINI_API_KEY is still supplied by the receiver-wide environment; remove it from the global environment before signing out this instance.', lang,
          ), 409);
        }
        await Promise.all(antigravityLoginFiles(home).map(file => rm(file, { force: true })));
        await ctrl.setSecret(rawTarget, 'GEMINI_API_KEY', '', { lang });
        await ctrl.setSecret(rawTarget, 'GOOGLE_API_KEY', '', { lang });
        await markRestartRequired(instance, 'logout');
        return { ok: true };
      }
      if (instance.integration.name === 'claude-code') {
        const exe = executable || await ensureClaudeDependencies({ env, lang }).catch(() => null);
        if (exe) await runNativeCliSync(exe, ['auth', 'logout'], { env: nativeEnv, timeout: 10000 });
        await rm(path.join(home, 'harnesshub-api-key'), { force: true });
        const settingsFile = path.join(home, 'settings.json');
        const settings = await readJsonSafe(settingsFile, null);
        if (settings && typeof settings === 'object' && 'apiKeyHelper' in settings) {
          delete settings.apiKeyHelper;
          await writePrivateFileAtomic(settingsFile, `${JSON.stringify(settings, null, 2)}\n`, 0o600);
        }
        await markRestartRequired(instance, 'logout');
        return { ok: true };
      }
      if (instance.integration.name === 'minimax-code') {
        const apiKeyEnv = config?.minimax?.api_key_env ?? 'MINIMAX_API_KEY';
        const { readMinimaxAuthState, clearIsolatedAuth } = await import('../minimax-code/src/native/sign-in.mjs');
        const globalEnv = await readRuntimeCustomEnv(globalCustomEnvConfigFile(shared.sharedConfigDir)).catch(() => ({ names: [] }));
        if (globalEnv.names.includes(apiKeyEnv)) {
          throw runtimeFault('SHARED_ENV_KEY', msg(
            `${apiKeyEnv} 仍由 Receiver 全局环境变量提供；请先在全局环境变量中删除，再退出此实例。`,
            `${apiKeyEnv} is still supplied by the receiver-wide environment; remove it from the global environment before signing out this instance.`,
            lang,
          ), 409);
        }
        await runNativeCliSync(executable, ['logout'], { env: nativeEnv, timeout: 20000 }).catch(() => null);
        await ctrl.setSecret(rawTarget, apiKeyEnv, '', { lang });
        await clearIsolatedAuth(home);
        const after = await readMinimaxAuthState(home, nativeEnv);
        if (after.oauthRegions.length) {
          throw runtimeFault('LOGOUT_UNCONFIRMED', msg(
            'MiniMax 退出命令已返回，但隔离 home 中仍检测到账号授权；未确认退出，请重试。',
            'The MiniMax sign-out command returned but account authorization is still present in the isolated home; sign-out is unconfirmed. Retry.',
            lang,
          ), 409);
        }
        await markRestartRequired(instance, 'logout');
        return { ok: true };
      }

      throw runtimeFault('UNSUPPORTED', `${instance.integration.name} does not support logout.`);
    },

    async login(rawTarget, method, { stdinText = '', inheritStdio = false, lang = null } = {}) {
      const instance = targetInstance(shared, rawTarget);
      const config = await readJsonSafe(instance.configFile, null);
      if (!config) throw runtimeFault('NOT_INSTALLED', `Instance ${instance.target} is not configured.`, 404);
      const chosen = method || instance.integration.login[0];
      if (!instance.integration.login.includes(chosen)) {
        throw runtimeFault('INVALID_ARGUMENT', msg(
          `不支持的登录方式：${chosen}（支持：${instance.integration.login.join('、')}）`,
          `Unsupported sign-in method: ${chosen} (supported: ${instance.integration.login.join(', ')})`,
          lang,
        ));
      }
      const { env: nativeEnv, home, executable } = await buildNativeCommandEnvironment(shared, instance, config, env, { lang });

      if (instance.integration.name === 'antigravity') {
        if (chosen === 'api_key') {
          const cleanKey = String(stdinText ?? '').replace(/\s+/g, '');
          if (!cleanKey) throw runtimeFault('INVALID_ARGUMENT', msg('没有读到 GEMINI_API_KEY。', 'No GEMINI_API_KEY received.', lang));
          await ctrl.setSecret(rawTarget, 'GEMINI_API_KEY', cleanKey, { lang });
          await ctrl.setSecret(rawTarget, 'GOOGLE_API_KEY', '', { lang });
          await Promise.all(antigravityLoginFiles(home).map(file => rm(file, { force: true })));
          await markRestartRequired(instance, 'login');
          return { ok: true, output: msg('已保存 GEMINI_API_KEY。', 'Saved GEMINI_API_KEY.', lang) };
        }
        const globalEnv = await readRuntimeCustomEnv(globalCustomEnvConfigFile(shared.sharedConfigDir)).catch(() => ({ names: [] }));
        if (globalEnv.names.some(name => /^(GEMINI|GOOGLE)_API_KEY$/i.test(name))) {
          throw runtimeFault('SHARED_ENV_KEY', msg(
            'GEMINI_API_KEY 仍由 Receiver 全局环境变量提供；请先在全局环境变量中删除，再用 Google 账号登录。',
            'GEMINI_API_KEY is still supplied by the receiver-wide environment; remove it from the global environment before signing in with Google.', lang,
          ), 409);
        }
        const args = ['acp', '--disable-telemetry', '--gemini-dir', path.join(home, '.gemini'), '--app-data-dir', 'antigravity-cli', '--login'];
        const before = await antigravityLoginFilesSnapshot(home);
        if (inheritStdio) {
          await spawnInherited(executable, args, nativeEnv);
        } else {
          const res = await runNativeCliSync(executable, args, { env: nativeEnv, stdinText, timeout: 120000 });
          if (res.code !== 0) throw runtimeFault('LOGIN_FAILED', (res.stderr || res.stdout || 'Google login failed').trim());
        }
        const after = await antigravityLoginFilesSnapshot(home);
        const changedProfile = after.files.some((item, index) => item.exists
          && (item.mtimeMs !== before.files[index].mtimeMs || item.size !== before.files[index].size));
        const newSource = !before.source && Boolean(after.source);
        if (!changedProfile && !newSource) {
          throw runtimeFault('LOGIN_UNCONFIRMED', msg(
            'Google 登录命令已返回，但未检测到新写入的凭据；未确认切换，旧授权已保留，请重试或检查 Antigravity 登录状态。',
            'The Google sign-in command returned but no newly written credential was detected; the switch is unconfirmed and the previous authorization was kept. Retry or check Antigravity sign-in status.', lang,
          ), 409);
        }
        await ctrl.setSecret(rawTarget, 'GEMINI_API_KEY', '', { lang });
        await ctrl.setSecret(rawTarget, 'GOOGLE_API_KEY', '', { lang });
        await markRestartRequired(instance, 'login');
        return { ok: true, output: msg('Google 登录成功。', 'Google sign-in completed.', lang) };
      }

      if (instance.integration.name === 'codex-app-server') {
        const authFile = path.join(home, 'auth.json');
        const before = await fileFingerprint(authFile);
        const beforeStatus = await runNativeCliSync(executable, ['login', 'status'], { env: nativeEnv, timeout: 10000 }).catch(() => ({ stdout: '', stderr: '', code: 1 }));
        const beforeText = `${beforeStatus.stdout ?? ''}${beforeStatus.stderr ?? ''}`.trim();
        const args = chosen === 'device' ? ['login', '--device-auth']
          : chosen === 'api_key' ? ['login', '--with-api-key']
            : ['login'];
        if (inheritStdio && chosen !== 'api_key') {
          await spawnInherited(executable, args, nativeEnv);
        } else {
          const res = await runNativeCliSync(executable, args, { env: nativeEnv, stdinText, timeout: 120000 });
          if (res.code !== 0) throw runtimeFault('LOGIN_FAILED', (res.stderr || res.stdout || 'Codex sign-in failed').trim());
        }
        const after = await fileFingerprint(authFile);
        const afterStatus = await runNativeCliSync(executable, ['login', 'status'], { env: nativeEnv, timeout: 10000 }).catch(() => ({ stdout: '', stderr: '', code: 1 }));
        const afterText = `${afterStatus.stdout ?? ''}${afterStatus.stderr ?? ''}`.trim();
        if (afterStatus.code !== 0 || !after.exists || (after.hash === before.hash && afterText === beforeText)) {
          throw runtimeFault('LOGIN_UNCONFIRMED', msg(
            'Codex 登录命令已返回，但没有检测到新的 auth 凭据或认证来源变化；未确认切换，请重试或检查 CODEX_HOME。',
            'The Codex sign-in command returned but no new auth credential or authentication-source change was detected; the switch is unconfirmed. Check CODEX_HOME or retry.', lang,
          ), 409);
        }
        await markRestartRequired(instance, 'login');
        return { ok: true, output: msg('登录完成；重启接收端后生效。', 'Sign-in completed; restart the receiver to apply.', lang) };
      }

      if (instance.integration.name === 'claude-code') {
        if (chosen === 'api_key') {
          const cleanKey = String(stdinText ?? '').replace(/[\r\n\t ]+/g, '');
          if (!/^[A-Za-z0-9_-]{20,256}$/.test(cleanKey)) {
            throw runtimeFault('INVALID_ARGUMENT', msg('API Key 格式不正确。', 'Invalid Anthropic API key format.', lang));
          }
          await ensurePrivateDir(home, 0o700);
          const keyFile = path.join(home, 'harnesshub-api-key');
          await writePrivateFileAtomic(keyFile, `${cleanKey}\n`, 0o600);
          const settingsFile = path.join(home, 'settings.json');
          const settings = (await readJsonSafe(settingsFile, {})) || {};
          settings.apiKeyHelper = `cat ${JSON.stringify(keyFile)}`;
          await writePrivateFileAtomic(settingsFile, `${JSON.stringify(settings, null, 2)}\n`, 0o600);
          await markRestartRequired(instance, 'login');
          return { ok: true, output: msg('已保存 Anthropic API Key。', 'Saved Anthropic API key.', lang) };
        }
        const exe = executable || await ensureClaudeDependencies({ env, lang });
        const args = ['auth', 'login', chosen === 'console' ? '--console' : '--claudeai'];
        if (inheritStdio) {
          await spawnInherited(exe, args, nativeEnv);
          await markRestartRequired(instance, 'login');
          return { ok: true, output: '' };
        }
        const res = await runNativeCliSync(exe, args, { env: nativeEnv, stdinText, timeout: 120000 });
        if (res.code !== 0) throw runtimeFault('LOGIN_FAILED', (res.stderr || res.stdout || 'Claude sign-in failed').trim());
        await markRestartRequired(instance, 'login');
        return { ok: true, output: (res.stdout || res.stderr).trim() };
      }

      if (instance.integration.name === 'minimax-code') {
        const apiKeyEnv = config?.minimax?.api_key_env ?? 'MINIMAX_API_KEY';
        const region = config?.minimax?.region ?? null;
        const { readMinimaxAuthState, verifyAuthReady, writeEnvRefConfigYaml, clearApiKeyConfigYaml } = await import('../minimax-code/src/native/sign-in.mjs');
        if (chosen === 'api_key') {
          const key = String(stdinText ?? '').replace(/\s+/g, '');
          if (!key) throw runtimeFault('INVALID_ARGUMENT', msg('没有收到 MiniMax API Key。', 'No MiniMax API key received.', lang));
          await ctrl.setSecret(rawTarget, apiKeyEnv, key, { lang });
          const readiness = await verifyAuthReady({
            home, env: { ...nativeEnv, [apiKeyEnv]: key, MINIMAX_API_KEY: key }, apiKeyEnv, region, executable,
          }).catch(() => null);
          if (!readiness) {
            throw runtimeFault('LOGIN_UNCONFIRMED', msg(
              'API Key 已保存，但隔离环境未通过认证校验；请检查 home 与密钥名。',
              'The API key was saved but the isolated environment did not validate it; check the home and key name.',
              lang,
            ), 409);
          }
          // Keep the key out of config.yaml: reference the env var instead, as the adapter expects.
          await writeEnvRefConfigYaml(home, apiKeyEnv);
          await markRestartRequired(instance, 'login');
          return { ok: true, output: msg('已保存 API Key；重启接收端后生效。', 'Saved API key; restart the receiver to apply.', lang) };
        }
        const before = await readMinimaxAuthState(home, nativeEnv);
        const args = ['login', '--region', chosen === 'global' ? 'global' : 'cn'];
        if (inheritStdio) {
          await spawnInherited(executable, args, nativeEnv);
        } else {
          const res = await runNativeCliSync(executable, args, { env: nativeEnv, stdinText, timeout: 180000 });
          if (res.code !== 0) throw runtimeFault('LOGIN_FAILED', (res.stderr || res.stdout || 'MiniMax sign-in failed').trim());
        }
        const after = await readMinimaxAuthState(home, nativeEnv);
        const wanted = chosen === 'global' ? 'en' : 'cn';
        if (!after.oauthRegions.includes(wanted)) {
          throw runtimeFault('LOGIN_UNCONFIRMED', msg(
            'MiniMax 登录命令已返回，但隔离 home 中未检测到对应区域的新授权；未确认登录，请重试。',
            'The MiniMax sign-in command returned but no authorization for the selected region was detected in the isolated home; sign-in is unconfirmed. Retry.',
            lang,
          ), 409);
        }
        // Only a confirmed account switch replaces the previous API-key mode and
        // makes the selected region explicit for status and the next launch.
        try {
          await switchMinimaxAccount(instance, config, chosen, () => clearApiKeyConfigYaml(home));
        } catch (error) {
          throw runtimeFault('LOGIN_UNCONFIRMED', msg(
            `MiniMax 授权已确认，但切换活动账号配置失败：${error.message}`,
            `MiniMax authorization was confirmed but switching the active account configuration failed: ${error.message}`,
            lang,
          ), 409);
        }
        await markRestartRequired(instance, 'login');
        const fresh = !before.oauthRegions.includes(wanted);
        return { ok: true, output: msg(
          fresh ? '登录完成；重启接收端后生效。' : '该区域已有授权，未检测到新的登录；已设为当前账号，重启接收端后生效。',
          fresh ? 'Sign-in completed; restart the receiver to apply.' : 'This region was already authorized; no new sign-in was observed. It is now the active account; restart the receiver to apply.',
          lang,
        ) };
      }

      throw runtimeFault('UNSUPPORTED', `${instance.integration.name} does not support login.`);
    },

    async candidates(integrationName, { lang = null } = {}) {
      return listCandidates(shared, integrationName, { env, lang });
    },

    async resolveProgram(integrationName, candidate, { lang = null } = {}) {
      const integration = integrationByName(integrationName);
      if (!integration) throw runtimeFault('INVALID_ARGUMENT', `Unknown integration: ${integrationName}`);
      return resolveExecutable(integration, candidate, { env, platform: shared.platform, lang });
    },

    async consoleConfig(patch = null) {
      if (!patch) return readConsoleConfig(shared);
      return saveConsoleConfig(shared, patch);
    },
  };

  return ctrl;
}

/** Switch only minimax.region under the shared settings lock; never write a stale config. */
async function switchMinimaxAccount(instance, loginConfig, region, clearApiKey) {
  const lockFile = `${instance.configFile}.settings.lock`;
  let lock;
  try {
    lock = await open(lockFile, 'wx', 0o600);
  } catch (error) {
    if (error.code === 'EEXIST') throw runtimeFault('SETTINGS_CONFLICT', msg('配置正在保存，请稍后重试。', 'Configuration save is in progress; retry later.'));
    throw error;
  }
  try {
    const current = await readJsonSafe(instance.configFile, null);
    if (!current || typeof current.minimax !== 'object') throw runtimeFault('CONFIG_INVALID', 'Instance configuration is missing minimax settings.');
    if (current.minimax.home !== loginConfig.minimax?.home || current.minimax.executable !== loginConfig.minimax?.executable) {
      throw runtimeFault('SETTINGS_CONFLICT', msg('登录期间实例 home 或程序已变更，请重新登录。', 'The instance home or program changed during sign-in; sign in again.'));
    }
    const previous = current.minimax.region ?? null;
    const writeRegion = async value => {
      const next = { ...current, minimax: { ...current.minimax, region: value } };
      await writePrivateFileAtomic(instance.configFile, `${JSON.stringify(next, null, 2)}\n`, 0o600);
    };
    await writeRegion(region);
    try {
      await clearApiKey();
    } catch (error) {
      // Keep the previous active mode when the API-key part of the switch fails.
      await writeRegion(previous).catch(() => {});
      throw error;
    }
  } finally {
    await lock.close();
    await unlink(lockFile).catch(() => {});
  }
}

async function followShowSafe(instance, config) {
  const follow = followOf(config);
  return follow ? { home: follow.home ?? null, profile: follow.profile ?? null } : {};
}

function spawnInherited(executable, args, env) {
  const { cmd, fullArgs, options } = invocationFor(executable, args, env, { stdio: 'inherit' });
  return new Promise((resolve, reject) => {
    const child = spawn(cmd, fullArgs, options);
    child.on('error', reject);
    child.on('close', code => {
      if (code === 0) resolve();
      else reject(runtimeFault('LOGIN_FAILED', `Exited with code ${code}`));
    });
  });
}

export function spawnLoginProcess(shared, instance, config, method, hostEnv, { lang = null } = {}) {
  return (async () => {
    const { env: nativeEnv, home, executable } = await buildNativeCommandEnvironment(shared, instance, config, hostEnv, { lang });
    let exe = executable;
    let args;
    if (instance.integration.name === 'codex-app-server') {
      args = method === 'device' ? ['login', '--device-auth'] : method === 'api_key' ? ['login', '--with-api-key'] : ['login'];
    } else if (instance.integration.name === 'antigravity') {
      args = ['acp', '--disable-telemetry', '--gemini-dir', path.join(home, '.gemini'), '--app-data-dir', 'antigravity-cli', '--login'];
    } else if (instance.integration.name === 'claude-code') {
      exe = exe || await ensureClaudeDependencies({ env: hostEnv, lang });
      args = ['auth', 'login', method === 'console' ? '--console' : '--claudeai'];
    } else if (instance.integration.name === 'minimax-code') {
      exe = path.join(RECEIVER_ROOT, 'scripts', 'minimax-login-session.mjs');
      args = [instance.configFile, method === 'global' ? 'global' : 'cn'];
    } else {
      throw runtimeFault('UNSUPPORTED', `${instance.integration.name} does not support interactive login.`);
    }
    const { cmd, fullArgs, options } = invocationFor(exe, args, nativeEnv, { stdio: ['pipe', 'pipe', 'pipe'] });
    return spawn(cmd, fullArgs, options);
  })();
}
