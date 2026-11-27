// Discovery mode (Hub contract receiver-discovery §3): no access token yet, only the team's
// receiver credential. The receiver proposes an access token of its own, announces itself
// until a user adds it as a friend, then runs as an ordinary connector with that token.
//
// The proposed token lives in <state_dir>/access-token (0600), never in state.json (C0-9).
// The credential, the token and the request body never reach the log.
import { execFile } from 'node:child_process';
import { nativeCommand } from '../../common/native-command.mjs';
import { randomBytes, randomUUID } from 'node:crypto';
import { readFile, rename, unlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { acquireStateLock, createConnector as defaultCreateConnector } from './connector.mjs';
import { HubClient } from './hub/http.mjs';
import { Store } from './store.mjs';

export const ACCESS_TOKEN_FILE = 'access-token';
const TOKEN_PATTERN = /^[A-Za-z0-9_-]{43,128}$/;
const POLL_FALLBACK_MS = { pending: 5000, dismissed: 60000 };
const HARNESS_NAME = 'DeepSeek Harness';
const RECEIVER_NAME = 'dsh-acp';

function coded(code, message) {
  return Object.assign(new Error(message), { code });
}

/** Contract §3: trimmed, no control characters, bounded; null when nothing is left. */
function clean(value, max) {
  if (typeof value !== 'string') return null;
  const text = value.replace(/[\u0000-\u001f\u007f]+/g, ' ').trim();
  return text ? text.slice(0, max).trim() : null;
}

/** The proposed token, created on first use: 32 random bytes as base64url, like the Hub's own. */
export async function loadAccessToken(dir) {
  try {
    const value = (await readFile(path.join(dir, ACCESS_TOKEN_FILE), 'utf8')).trim();
    if (TOKEN_PATTERN.test(value)) return value;
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
  }
  return replaceAccessToken(dir);
}

/** A new proposed token, e.g. after the friend was deleted and the old one revoked. */
export async function replaceAccessToken(dir) {
  const file = path.join(dir, ACCESS_TOKEN_FILE);
  const temporary = `${file}.tmp`;
  const value = randomBytes(32).toString('base64url');
  await unlink(temporary).catch(() => {});
  await writeFile(temporary, `${value}\n`, { mode: 0o600 });
  await rename(temporary, file);
  return value;
}

export function harnessVersion(executable) {
  return new Promise(resolve => {
    const env = { ...process.env, PATH: `${path.dirname(executable)}:${process.env.PATH ?? ''}` };
    const command = nativeCommand(executable, ['--version']);
    execFile(command.file, command.args, { env, timeout: 10000, windowsHide: true }, (error, stdout) => {
      if (error) return resolve(null);
      const line = String(stdout).split('\n').map(item => item.trim()).find(Boolean) ?? '';
      resolve(clean(line.match(/\d+\.\d+\S*/)?.[0] ?? line, 64));
    });
  });
}

async function receiverVersion() {
  try {
    const manifest = JSON.parse(await readFile(new URL('../package.json', import.meta.url), 'utf8'));
    return clean(manifest.version, 64);
  } catch {
    return null;
  }
}

/** For example "WSL Ubuntu-24.04 @ DESKTOP-01". */
export async function hostDescription(environment = process.env) {
  let system = environment.WSL_DISTRO_NAME ?? null;
  if (!system) {
    const release = await readFile('/etc/os-release', 'utf8').catch(() => '');
    system = release.match(/^PRETTY_NAME="?([^"\n]*)"?$/m)?.[1] ?? os.type();
  }
  const wsl = /microsoft/i.test(os.release()) ? 'WSL ' : '';
  return clean(`${wsl}${system} @ ${os.hostname()}`, 128);
}

export async function describeSelf(config) {
  return {
    harness: { name: HARNESS_NAME, version: await harnessVersion(config.dsh.executable) },
    receiver: { name: RECEIVER_NAME, version: await receiverVersion() },
    host: await hostDescription(),
  };
}

/** The request body of §3; optional fields are left out rather than sent as null. */
export function announceBody({ installationId, token, self, suggestedName }) {
  const software = item => (item.version ? { name: item.name, version: item.version } : { name: item.name });
  const body = {
    installation_id: installationId,
    proposed_token: token,
    harness: software(self.harness),
    receiver: software(self.receiver),
    entry_type: 'acp',
  };
  if (self.host) body.host = self.host;
  if (suggestedName) body.suggested_name = suggestedName;
  return body;
}

/** Maps an announce failure to a startup error, or null when retrying can fix it. */
export function announceFailure(error) {
  if (error.status === 401) {
    return coded('AUTH_REQUIRED', `The Hub rejected the receiver credential (${error.code}); issue a new one and run scripts/service.sh credential.`);
  }
  if (error.status === 409 && error.code === 'DISCOVERY_CONFLICT') {
    return coded('AUTH_REQUIRED', 'This installation is already a friend under a different access token: '
      + 'delete that friend or revoke its access in the Hub and it shows up under discovered friends again.');
  }
  if (error.status === 404) return coded('DISCOVERY_UNSUPPORTED', 'This Hub has no receiver announce endpoint.');
  if (error.status >= 400 && error.status < 500 && error.retryable !== true) {
    return coded('CONFIG_INVALID', `The Hub refused the announcement (${error.status} ${error.code}).`);
  }
  return null;
}

export class DiscoveryReceiver {
  #config;
  #log;
  #hub;
  #store;
  #createConnector;
  #describe;
  #abort = new AbortController();
  #connector = null;
  #starting = null;
  #wake = null;
  // The access token was refused while running; keep it until the Hub says the friend is really gone.
  #rejected = false;
  #lockFile = null;
  #stopped = false;

  constructor({ config, log, hub, store, createConnector, describe }) {
    this.#config = config;
    this.#log = log;
    this.#store = store ?? null;
    this.#hub = hub ?? new HubClient({ baseUrl: config.hub.baseUrl, token: config.hub.credential, backoffMs: config.poll.backoffMs });
    this.#createConnector = createConnector ?? defaultCreateConnector;
    this.#describe = describe ?? (() => describeSelf(config));
  }

  get connector() {
    return this.#connector;
  }

  /** Runs until stop(); rejects with a coded error the caller maps to an exit code. */
  async run() {
    try {
      this.#store ??= await Store.open(this.#config.stateDir);
      while (!this.#stopped) {
        this.#lockFile = await acquireStateLock(this.#store.dir);
        // Same pid file as the connector, so a supervisor can signal either phase.
        await writeFile(path.join(this.#store.dir, 'connector.pid'), String(process.pid), { mode: 0o600 });
        const token = await this.#awaitAcceptance();
        if (token === null) return;
        const lost = Promise.withResolvers();
        this.#wake = lost.resolve;
        this.#starting = this.#createConnector({
          config: { ...this.#config, hub: { ...this.#config.hub, token } },
          log: this.#log,
          store: this.#store,
          onAuthFailed: lost.resolve,
        });
        try {
          this.#connector = await this.#starting;
        } catch (error) {
          // Accepted, then deleted or revoked before the connector came up.
          if (error.status !== 401) throw error;
          lost.resolve();
        } finally {
          this.#starting = null;
          // The connector took the lock over and drops it when it stops.
          this.#lockFile = null;
        }
        if (this.#stopped) return;
        await lost.promise;
        this.#connector = null;
        if (this.#stopped) return;
        // Not replaced yet: a 401 can also come from a Hub that is shutting down. The next
        // announcement with the same token tells (receiver-discovery §3): accepted = still a friend.
        this.#rejected = true;
        this.#log.warn('discovery-restarted', { reason: 'access_token_rejected' });
      }
    } catch (error) {
      await this.stop().catch(() => {});
      throw error;
    }
  }

  async stop() {
    if (this.#stopped) return 0;
    this.#stopped = true;
    this.#abort.abort();
    this.#wake?.();
    // A connector still starting is stopped once it is up (or has failed and cleaned up).
    if (this.#starting) this.#connector = await this.#starting.catch(() => null);
    const exitCode = await this.#connector?.stop();
    if (this.#lockFile) {
      const holder = (await readFile(this.#lockFile, 'utf8').catch(() => '')).trim();
      if (holder === String(process.pid)) {
        await unlink(path.join(this.#store.dir, 'connector.pid')).catch(() => {});
        await unlink(this.#lockFile).catch(() => {});
      }
      this.#lockFile = null;
    }
    return exitCode ?? 0;
  }

  /** Announces until accepted; returns the accepted access token, or null once stopped. */
  async #awaitAcceptance() {
    const dir = this.#store.dir;
    const installationId = await this.#store.ensureInstallationId(() => randomUUID());
    let token = await loadAccessToken(dir);
    const backoff = this.#config.poll.backoffMs;
    let supported = false;
    let self = null;
    let attempt = 0;
    let lastStatus = null;
    let lastFailure = null;
    while (!this.#stopped) {
      let wait;
      try {
        if (!supported) {
          const meta = await this.#hub.meta();
          if (meta?.entries?.receiver_discovery !== true) {
            throw coded('DISCOVERY_UNSUPPORTED', 'This Hub does not accept receiver announcements (meta.entries.receiver_discovery).');
          }
          supported = true;
        }
        self ??= await this.#describe();
        const body = announceBody({ installationId, token, self, suggestedName: this.#config.hub.suggestedName });
        const result = await this.#hub.post('/api/v1/receivers/announce', body, { retries: 0 });
        attempt = 0;
        lastFailure = null;
        if (result?.status === 'accepted') {
          if (this.#rejected) this.#log.warn('discovery-token-kept', { reason: 'still_accepted' });
          this.#rejected = false;
          this.#log.info('discovery-accepted', {
            discoveryId: result.discovery_id, agentId: result.agent_id ?? null, connectorId: result.connector_id ?? null,
          });
          return token;
        }
        if (this.#rejected) {
          // The friend was deleted or its access revoked: the old token's digest stays on the revoked
          // access, so a new friend needs a new token (receiver-discovery §3). Announce it right away.
          this.#rejected = false;
          token = await replaceAccessToken(dir);
          this.#log.warn('discovery-token-replaced', {});
          continue;
        }
        if (result?.status !== lastStatus) this.#log.info(`discovery-${result?.status ?? 'unknown'}`, { discoveryId: result?.discovery_id ?? null });
        lastStatus = result?.status ?? null;
        wait = Number.isInteger(result?.poll_after_ms) && result.poll_after_ms > 0
          ? result.poll_after_ms
          : POLL_FALLBACK_MS[lastStatus] ?? POLL_FALLBACK_MS.pending;
      } catch (error) {
        if (error.code === 'DISCOVERY_UNSUPPORTED') throw error;
        const permanent = announceFailure(error);
        if (permanent) throw permanent;
        // Network down, Hub not up yet, 429 / 5xx: keep announcing.
        const failure = `${error.status ?? 0}:${error.code ?? 'UNKNOWN'}`;
        if (failure !== lastFailure) this.#log.warn('discovery-retry', { code: error.code ?? 'UNKNOWN', status: error.status ?? 0 });
        lastFailure = failure;
        wait = backoff[Math.min(attempt, backoff.length - 1)];
        attempt += 1;
      }
      try {
        await delay(wait, undefined, { signal: this.#abort.signal });
      } catch {
        return null;
      }
    }
    return null;
  }
}
