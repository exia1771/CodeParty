// Receiver discovery is independent of the Codex protocol. Credentials and proposed
// access tokens are never logged or written into the shared Store state.
import { execFile } from 'node:child_process';
import { nativeCommand } from './native-command.mjs';
import { randomBytes, randomUUID } from 'node:crypto';
import { chmod, readFile, rename, unlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { acquireStateLock, createConnector as defaultCreateConnector } from './connector.mjs';
import { HubClient } from './hub/http.mjs';
import { Store } from './store.mjs';

export const ACCESS_TOKEN_FILE = 'access-token';
const TOKEN_PATTERN = /^[A-Za-z0-9_-]{43,128}$/;
const coded = code => Object.assign(new Error(code), { code });
const RETRY_CODES = new Set(['NETWORK', 'HTTP_ERROR', 'UNAVAILABLE', 'RATE_LIMITED']);
const safeCode = code => RETRY_CODES.has(code) ? code : 'UNKNOWN';
function clean(value, max) {
  if (typeof value !== 'string') return null;
  const text = value.replace(/[\u0000-\u001f\u007f]+/g, ' ').trim();
  return text ? text.slice(0, max).trim() : null;
}
async function requireStateLock(dir) {
  const holder = (await readFile(path.join(dir, 'connector.lock'), 'utf8').catch(() => '')).trim();
  if (holder !== String(process.pid)) throw coded('INSTANCE_LOCKED');
}

export async function loadAccessToken(dir) {
  await requireStateLock(dir);
  const file = path.join(dir, ACCESS_TOKEN_FILE);
  try {
    const value = (await readFile(file, 'utf8')).trim();
    if (TOKEN_PATTERN.test(value)) {
      await chmod(file, 0o600);
      return value;
    }
  } catch (error) { if (error.code !== 'ENOENT') throw error; }
  return replaceAccessToken(dir);
}

export async function replaceAccessToken(dir) {
  await requireStateLock(dir);
  const file = path.join(dir, ACCESS_TOKEN_FILE);
  const temporary = `${file}.tmp`;
  const value = randomBytes(32).toString('base64url');
  await unlink(temporary).catch(() => {});
  await writeFile(temporary, `${value}\n`, { mode: 0o600, flag: 'wx' });
  await rename(temporary, file);
  return value;
}

export function harnessVersion(executable) {
  return new Promise(resolve => {
    const env = { ...process.env, PATH: `${path.dirname(executable)}${path.delimiter}${process.env.PATH ?? ''}` };
    const command = nativeCommand(executable, ['--version']);
    execFile(command.file, command.args, { env, timeout: 10000, maxBuffer: 65536, windowsHide: true }, (error, stdout) => {
      if (error) return resolve(null);
      // Only a version, never arbitrary stdout or stderr from a failed executable.
      resolve(clean(String(stdout).match(/\b\d+\.\d+\.\d+(?:[-+][A-Za-z0-9.-]+)?\b/)?.[0], 64));
    });
  });
}

export async function hostDescription(environment = process.env) {
  let system = environment.WSL_DISTRO_NAME ?? null;
  if (!system) {
    const release = await readFile('/etc/os-release', 'utf8').catch(() => '');
    system = release.match(/^PRETTY_NAME="?([^"\n]*)"?$/m)?.[1] ?? os.type();
  }
  return clean(`${/microsoft/i.test(os.release()) ? 'WSL ' : ''}${system} @ ${os.hostname()}`, 128);
}

/**
 * Each Harness adapter (config.harness) supplies
 * `describe(config)` → { harness: { name, version }, receiver: { name, version } }.
 */
export async function describeSelf(config) {
  const own = config.harness?.describe ? await config.harness.describe(config) : null;
  if (!own) throw Object.assign(new Error('The native Harness descriptor must provide describe(config).'), { code: 'CONFIG_INVALID' });
  return { harness: { name: own.harness.name, version: clean(own.harness.version, 64) },
    receiver: { name: own.receiver.name, version: clean(own.receiver.version, 64) },
    entryType: config.harness.profileId, host: await hostDescription() };
}

export function announceBody({ installationId, token, self, suggestedName }) {
  const software = item => item.version ? { name: item.name, version: item.version } : { name: item.name };
  const body = {
    installation_id: installationId,
    proposed_token: token,
    harness: software(self.harness),
    receiver: software(self.receiver),
    entry_type: self.entryType ?? 'codex-app-server',
  };
  if (self.host) body.host = self.host;
  if (suggestedName) body.suggested_name = suggestedName;
  return body;
}

export function announceFailure(error) {
  if (error.status === 409 && error.code === 'DISCOVERY_CONFLICT') return coded('DISCOVERY_CONFLICT');
  if (error.status === 401) return coded('AUTH_REQUIRED');
  if (error.status === 404) return coded('DISCOVERY_UNSUPPORTED');
  if (error.status >= 400 && error.status < 500 && error.retryable !== true) return coded('CONFIG_INVALID');
  return null;
}

export class DiscoveryReceiver {
  #config; #log; #hub; #store; #createConnector; #describe;
  #abort = new AbortController();
  #connector = null; #starting = null; #wake = null; #lockFile = null; #discoveryWork = null;
  #stopped = false; #stopping = null;
  // The access token was refused while running; keep it until the Hub says the friend is really gone.
  #rejected = false;

  constructor({ config, log, hub, store, createConnector, describe }) {
    this.#config = config;
    this.#log = log;
    this.#store = store ?? null;
    this.#hub = hub ?? new HubClient({ baseUrl: config.hub.baseUrl, token: config.hub.credential,
      backoffMs: config.poll.backoffMs, signal: this.#abort.signal });
    this.#createConnector = createConnector ?? defaultCreateConnector;
    this.#describe = describe ?? (() => describeSelf(config));
  }

  get connector() { return this.#connector; }

  async run() {
    try {
      this.#store ??= await Store.open(this.#config.stateDir);
      while (!this.#stopped) {
        this.#lockFile ??= await acquireStateLock(this.#store.dir);
        if (this.#stopped) break;
        // stop() waits for discovery-owned work before releasing its lock.
        this.#discoveryWork = (async () => {
          await writeFile(path.join(this.#store.dir, 'connector.pid'), String(process.pid), { mode: 0o600 });
          return this.#awaitAcceptance();
        })();
        let token;
        try { token = await this.#discoveryWork; }
        finally { this.#discoveryWork = null; }
        if (token === null || this.#stopped) break;
        const lost = Promise.withResolvers();
        this.#wake = lost.resolve;
        this.#starting = this.#createConnector({
          config: { ...this.#config, hub: { ...this.#config.hub, token } },
          log: this.#log, store: this.#store, onAuthFailed: lost.resolve, onHarnessAuthFailed: lost.resolve,
        });
        try {
          this.#connector = await this.#starting;
          // The connector now owns and cleans up the same pid lock.
          this.#lockFile = null;
        } catch (error) {
          if (error.status !== 401) throw error;
          lost.resolve();
        } finally { this.#starting = null; }
        if (!this.#stopped) {
          const harnessAuthError = await lost.promise;
          if (harnessAuthError) throw harnessAuthError;
        }
        await this.#connector?.stop();
        this.#connector = null;
        await this.#releaseLock();
        if (this.#stopped) break;
        // stop() may release the connector's lock. Another process can take over
        // during that handoff, so reacquire before touching its token or state.
        this.#lockFile = await acquireStateLock(this.#store.dir);
        if (this.#stopped) break;
        // Not replaced yet: a 401 can also come from a Hub that is shutting down. The next
        // announcement with the same token tells (receiver-discovery §3): accepted = still a friend.
        this.#rejected = true;
        this.#log.warn('discovery-restarted', { reason: 'access_token_rejected' });
      }
    } catch (error) {
      await this.stop().catch(() => {});
      throw error;
    }
    await this.#releaseLock();
  }

  stop() {
    this.#stopping ??= this.#stop();
    return this.#stopping;
  }

  async #stop() {
    this.#stopped = true;
    this.#abort.abort();
    this.#wake?.();
    if (this.#starting) this.#connector = await this.#starting.catch(() => null);
    const exitCode = await this.#connector?.stop();
    await this.#discoveryWork?.catch(() => {});
    await this.#releaseLock();
    return exitCode ?? 0;
  }

  async #releaseLock() {
    if (!this.#lockFile) return;
    const file = this.#lockFile;
    this.#lockFile = null;
    if ((await readFile(file, 'utf8').catch(() => '')).trim() === String(process.pid)) {
      await unlink(path.join(this.#store.dir, 'connector.pid')).catch(() => {});
      await unlink(file).catch(() => {});
    }
  }

  async #awaitAcceptance() {
    const installationId = await this.#store.ensureInstallationId(() => randomUUID());
    let token = await loadAccessToken(this.#store.dir);
    const backoff = this.#config.poll.backoffMs;
    let supported = false, self = null, attempt = 0, lastStatus = null, lastFailure = null;
    while (!this.#stopped) {
      let wait;
      try {
        if (!supported) {
          if ((await this.#hub.meta())?.entries?.receiver_discovery !== true) throw coded('DISCOVERY_UNSUPPORTED');
          supported = true;
        }
        self ??= await this.#describe();
        const result = await this.#hub.post('/api/v1/receivers/announce', announceBody({ installationId, token, self, suggestedName: this.#config.hub.suggestedName }), { retries: 0 });
        if (!['accepted', 'pending', 'dismissed'].includes(result?.status)) throw coded('PROTOCOL_MISMATCH');
        attempt = 0;
        lastFailure = null;
        if (result.status === 'accepted') {
          if (this.#rejected) this.#log.warn('discovery-token-kept', { reason: 'still_accepted' });
          this.#rejected = false;
          this.#log.info('discovery-accepted', { discoveryId: result.discovery_id, agentId: result.agent_id ?? null, connectorId: result.connector_id ?? null });
          return token;
        }
        if (this.#rejected) {
          // The friend was deleted or its access revoked: the old token's digest stays on the revoked
          // access, so a new friend needs a new token (receiver-discovery §3). Announce it right away.
          this.#rejected = false;
          token = await replaceAccessToken(this.#store.dir);
          this.#log.warn('discovery-token-replaced', {});
          continue;
        }
        if (result.status !== lastStatus) this.#log.info(`discovery-${result.status}`, { discoveryId: result.discovery_id ?? null });
        lastStatus = result.status;
        wait = Number.isSafeInteger(result.poll_after_ms) && result.poll_after_ms > 0 ? result.poll_after_ms : result.status === 'dismissed' ? 60000 : 5000;
      } catch (error) {
        if (['CONFIG_INVALID', 'DISCOVERY_UNSUPPORTED', 'PROTOCOL_MISMATCH'].includes(error.code)) throw error;
        const permanent = announceFailure(error);
        if (permanent) throw permanent;
        const code = safeCode(error.code);
        const status = Number.isInteger(error.status) ? error.status : 0;
        const failure = `${status}:${code}`;
        if (failure !== lastFailure) this.#log.warn('discovery-retry', { code, status });
        lastFailure = failure;
        wait = backoff[Math.min(attempt++, backoff.length - 1)];
      }
      try { await delay(wait, undefined, { signal: this.#abort.signal }); }
      catch { return null; }
    }
    return null;
  }
}
