import { spawn } from 'node:child_process';
import crypto from 'node:crypto';
import { TENANT_PROTOCOL } from '../contracts/constants.mjs';
import { TenantRuntimeError, normalizeGuidD } from './data-directory.mjs';
import { acquireInstanceLock } from './instance-lock.mjs';
import {
  createDiagnosticDrain,
  createEphemeralWorkerCertificate,
  createPinnedWorkerAgent,
  findAvailableLoopbackPort,
  pinnedWorkerGet,
} from './worker-transport.mjs';

export const MAX_CONCURRENT_STARTUP_SLOTS = 4;
export const DEFAULT_READY_TIMEOUT_MS = 40_000;
export const DEFAULT_READY_POLL_MS = 100;
export const DEFAULT_GRACEFUL_STOP_MS = 12_000;
export const DEFAULT_FINAL_KILL_MS = 3_000;

const STRIPPED_WORKER_ENV_VARS = Object.freeze([
  'HARNESSHUB_SERVER_URL',
  'HARNESSHUB_DESKTOP_TOKEN_FILE',
  'HARNESSHUB_ALLOWED_HOSTS',
  'HARNESSHUB_DECISION_SECRET_KEY_FILE',
  'HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE',
]);

class AsyncSemaphore {
  #capacity;
  #inUse = 0;
  #waiters = [];

  constructor(capacity) {
    this.#capacity = capacity;
  }

  get inUse() {
    return this.#inUse;
  }

  async acquire(signal) {
    if (signal?.aborted) {
      throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Operation was cancelled.');
    }
    if (this.#inUse < this.#capacity) {
      this.#inUse += 1;
      return;
    }

    await new Promise((resolve, reject) => {
      const entry = { resolve, reject, onAbort: null };
      if (signal) {
        entry.onAbort = () => {
          const idx = this.#waiters.indexOf(entry);
          if (idx >= 0) this.#waiters.splice(idx, 1);
          reject(new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Operation was cancelled.'));
        };
        signal.addEventListener('abort', entry.onAbort, { once: true });
      }
      this.#waiters.push(entry);
    });
  }

  release() {
    if (this.#waiters.length > 0) {
      const next = this.#waiters.shift();
      // Handoff keeps inUse incremented for the woken waiter.
      next.resolve();
      return;
    }
    if (this.#inUse > 0) {
      this.#inUse -= 1;
    }
  }
}

/**
 * Build the sanitized child environment passed to a tenant worker process (`TenantWorkers.StartWorker`):
 * strips gateway listener & global secret-key overrides and injects per-launch worker key & certificate.
 * @param {Record<string, string | undefined>} baseEnv
 * @param {string} workerKey
 * @param {string} encodedCertificate
 * @returns {Record<string, string | undefined>}
 */
export function buildSanitizedWorkerEnv(baseEnv, workerKey, encodedCertificate) {
  const childEnv = { ...baseEnv };
  for (const key of STRIPPED_WORKER_ENV_VARS) {
    delete childEnv[key];
  }
  childEnv[TENANT_PROTOCOL.workerKeyEnv] = workerKey;
  childEnv[TENANT_PROTOCOL.workerCertificateEnv] = encodedCertificate;
  return childEnv;
}

/**
 * Monitor worker `stdin` pipe for parent close / EOF (`WorkerParentLifetime`), ensuring an abrupt
 * gateway crash triggers prompt graceful worker exit (and OS `server-instance.lock` release).
 * @param {{ inputStream?: import('node:stream').Readable, onParentClosed: () => void }} options
 * @returns {() => void} cleanup listener remover
 */
export function watchParentStdinLifetime(options) {
  const input = options.inputStream ?? process.stdin;
  let triggered = false;
  const trigger = () => {
    if (triggered) return;
    triggered = true;
    cleanup();
    options.onParentClosed();
  };

  const onData = () => {
    // Discard any unexpected input bytes; only EOF/close matters.
  };

  const cleanup = () => {
    input.off('data', onData);
    input.off('end', trigger);
    input.off('close', trigger);
    input.off('error', trigger);
  };

  input.on('data', onData);
  input.once('end', trigger);
  input.once('close', trigger);
  input.once('error', trigger);
  input.resume();
  return cleanup;
}

/**
 * Isolated OS-process tenant worker lifecycle manager matching `TenantWorkers.cs`:
 * - One OS process per enrolled tenant, started lazily on demand
 * - Serialized per-tenant `Slot` gate + global `startupSlots` cold-start cap (default 4)
 * - Ephemeral loopback HTTPS + ECDSA P-256 certificate SHA-256 pinning
 * - Stdin EOF graceful shutdown (`stopAll` / `stopTenant`) + escalated SIGTERM -> SIGKILL
 * - True lifetime-held exclusivity via `withExclusiveTenantMaintenance`, guaranteeing worker
 *   process termination + OS `server-instance.lock` acquisition before offline storage recovery
 */
export class TenantWorkers {
  #registry;
  #workerEntryPath;
  #execPath;
  #readyTimeoutMs;
  #readyPollMs;
  #readyRequestTimeoutMs;
  #gracefulStopMs;
  #finalKillMs;
  #onDiagnostic;
  #slots = new Map();
  #startupSlots;
  #stopping = false;

  /**
   * @param {{
   *   registry: import('./tenant-registry.mjs').TenantRegistry,
   *   workerEntryPath: string,
   *   execPath?: string,
   *   maxConcurrentStarts?: number,
   *   readyTimeoutMs?: number,
   *   readyPollMs?: number,
   *   readyRequestTimeoutMs?: number,
   *   gracefulStopMs?: number,
   *   finalKillMs?: number,
   *   onDiagnostic?: (tenantId: string, diag: Record<string, unknown>) => void,
   * }} options
   */
  constructor(options) {
    if (!options?.registry) {
      throw new Error('TenantWorkers requires a TenantRegistry instance.');
    }
    if (typeof options.workerEntryPath !== 'string' || options.workerEntryPath.trim().length === 0) {
      throw new Error('TenantWorkers requires a workerEntryPath script.');
    }

    this.#registry = options.registry;
    this.#workerEntryPath = options.workerEntryPath;
    this.#execPath = options.execPath ?? process.execPath;
    this.#maxStartupCheck(options.maxConcurrentStarts);
    this.#startupSlots = new AsyncSemaphore(options.maxConcurrentStarts ?? MAX_CONCURRENT_STARTUP_SLOTS);
    this.#readyTimeoutMs = options.readyTimeoutMs ?? DEFAULT_READY_TIMEOUT_MS;
    this.#readyPollMs = options.readyPollMs ?? DEFAULT_READY_POLL_MS;
    this.#readyRequestTimeoutMs = options.readyRequestTimeoutMs ?? 2000;
    this.#gracefulStopMs = options.gracefulStopMs ?? DEFAULT_GRACEFUL_STOP_MS;
    this.#finalKillMs = options.finalKillMs ?? DEFAULT_FINAL_KILL_MS;
    this.#onDiagnostic = options.onDiagnostic ?? null;
  }

  #maxStartupCheck(val) {
    if (val !== undefined && (!Number.isInteger(val) || val < 1)) {
      throw new RangeError('maxConcurrentStarts must be a positive integer.');
    }
  }

  get isStopping() {
    return this.#stopping;
  }

  get activeStartupCount() {
    return this.#startupSlots.inUse;
  }

  /**
   * Snapshot active (unexited) worker PIDs / addresses for diagnostics & testing.
   * @param {string} tenantId
   */
  peekWorker(tenantId) {
    const normalized = normalizeGuidD(tenantId);
    if (!normalized) return null;
    const slot = this.#slots.get(normalized);
    if (!slot?.worker || slot.worker.hasExited()) return null;
    return slot.worker;
  }

  /**
   * Lazily start (or reuse) a healthy isolated tenant worker process, authenticating readiness over
   * certificate-pinned loopback HTTPS before returning.
   *
   * @param {{ tenant_id: string, client_id: string, name: string }} tenant
   * @param {{ signal?: AbortSignal, extraWorkerArgs?: string[] }} [options]
   */
  async getWorker(tenant, options = {}) {
    if (this.#stopping) {
      throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.');
    }
    const tenantId = normalizeGuidD(tenant?.tenant_id);
    if (!tenantId) {
      throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'A valid tenant is required.');
    }

    const slot = this.#getOrCreateSlot(tenantId);
    return this.#withSlotGate(slot, async () => {
      if (this.#stopping) {
        throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.');
      }

      if (slot.worker && !slot.worker.hasExited()) {
        return slot.worker;
      }
      if (slot.worker) {
        await this.#stopWorker(slot.worker);
        slot.worker = null;
      }

      await this.#startupSlots.acquire(options.signal);
      try {
        const worker = await this.#startWorker(tenant, options.extraWorkerArgs ?? []);
        slot.worker = worker;
        try {
          await this.#waitReady(worker, tenantId, options.signal);
        } catch (error) {
          await this.#stopWorker(worker);
          slot.worker = null;
          throw error;
        }
        return worker;
      } finally {
        this.#startupSlots.release();
      }
    });
  }

  /**
   * Gracefully stop a single tenant's worker if running and wait until OS exit + drain complete.
   * @param {string} tenantId
   */
  async stopTenant(tenantId) {
    const normalized = normalizeGuidD(tenantId);
    if (!normalized) return;
    const slot = this.#slots.get(normalized);
    if (!slot) return;

    await this.#withSlotGate(slot, async () => {
      if (!slot.worker) return;
      await this.#stopWorker(slot.worker);
      slot.worker = null;
    });
  }

  /**
   * Quiesce the tenant lifecycle, wait for confirmed worker exit, acquire and HOLD the tenant's
   * OS `server-instance.lock` (`role='maintenance'`), run `fn`, and release the OS lock before
   * lifting the per-tenant lifecycle gate.
   *
   * This implements the real held stop/exclusivity boundary required by future storage recovery
   * rather than probing worker health or lock existence before proceeding.
   *
   * @template T
   * @param {{ tenant_id: string, client_id: string }} tenant
   * @param {(ctx: { tenantDir: string, tokenFile: string, lock: Awaited<ReturnType<typeof acquireInstanceLock>> }) => Promise<T> | T} fn
   * @param {{ acquireTimeoutMs?: number }} [options]
   * @returns {Promise<T>}
   */
  async withExclusiveTenantMaintenance(tenant, fn, options = {}) {
    if (this.#stopping) {
      throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.');
    }
    const tenantId = normalizeGuidD(tenant?.tenant_id);
    if (!tenantId) {
      throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'A valid tenant is required.');
    }

    const slot = this.#getOrCreateSlot(tenantId);
    return this.#withSlotGate(slot, async () => {
      if (this.#stopping) {
        throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.');
      }
      if (slot.worker) {
        await this.#stopWorker(slot.worker);
        slot.worker = null;
      }

      const tenantDir = this.#registry.directoryFor(tenant);
      const tokenFile = this.#registry.tokenFileFor(tenant);
      const lock = await acquireInstanceLock(tenantDir, {
        role: 'maintenance',
        tenantId,
        acquireTimeoutMs: options.acquireTimeoutMs ?? 5000,
      });
      try {
        return await fn({ tenantDir, tokenFile, lock });
      } finally {
        await lock.release();
      }
    });
  }

  /**
   * Stop all running tenant workers concurrently, honoring each tenant slot gate
   * and waiting until every subprocess exits cleanly (`TenantWorkers.StopAsync`).
   */
  async stopAll() {
    this.#stopping = true;
    const entries = Array.from(this.#slots.values());
    await Promise.all(
      entries.map((slot) =>
        this.#withSlotGate(slot, async () => {
          if (slot.worker) {
            await this.#stopWorker(slot.worker);
            slot.worker = null;
          }
        })),
    );
  }

  #getOrCreateSlot(tenantId) {
    let slot = this.#slots.get(tenantId);
    if (!slot) {
      slot = {
        gate: Promise.resolve(),
        worker: null,
      };
      this.#slots.set(tenantId, slot);
    }
    return slot;
  }

  async #withSlotGate(slot, fn) {
    let release;
    const gateAcquired = new Promise((resolve) => {
      release = resolve;
    });
    const prior = slot.gate;
    slot.gate = gateAcquired;
    await prior;
    try {
      return await fn();
    } finally {
      release();
    }
  }

  async #startWorker(tenant, extraWorkerArgs) {
    const port = await findAvailableLoopbackPort('127.0.0.1');
    const address = `https://127.0.0.1:${port}`;
    const internalKey = crypto.randomBytes(32).toString('hex');
    const cert = createEphemeralWorkerCertificate();
    const agent = createPinnedWorkerAgent(cert.sha256Digest, cert.certPem);

    const args = [
      this.#workerEntryPath,
      '--tenant-worker',
      '--tenant-id', tenant.tenant_id,
      '--client-id', tenant.client_id,
      '--urls', address,
      '--data-dir', this.#registry.directoryFor(tenant),
      '--desktop-token-file', this.#registry.tokenFileFor(tenant),
      ...extraWorkerArgs,
    ];

    const childEnv = buildSanitizedWorkerEnv(process.env, internalKey, cert.encodedEnvValue);

    let child;
    try {
      child = spawn(this.#execPath, args, {
        stdio: ['pipe', 'pipe', 'pipe'],
        windowsHide: true,
        env: childEnv,
      });
    } catch (error) {
      agent.destroy();
      throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Could not start a tenant worker.', { cause: error });
    }

    let exited = false;
    let spawnError = null;
    const exitPromise = new Promise((resolve) => {
      child.once('error', (err) => {
        exited = true;
        spawnError = err;
        resolve();
      });
      child.once('close', () => {
        exited = true;
        resolve();
      });
    });

    const diagHandler = this.#onDiagnostic
      ? (diag) => this.#onDiagnostic(tenant.tenant_id, diag)
      : undefined;

    const drainStdout = createDiagnosticDrain(child.stdout, diagHandler);
    const drainStderr = createDiagnosticDrain(child.stderr, diagHandler);

    return {
      tenantId: tenant.tenant_id,
      clientId: tenant.client_id,
      address,
      port,
      pid: child.pid ?? null,
      internalKey,
      agent,
      process: child,
      exitPromise,
      drainStdout,
      drainStderr,
      hasExited: () => exited || child.exitCode !== null || child.signalCode !== null,
      getSpawnError: () => spawnError,
    };
  }

  async #waitReady(worker, expectedTenantId, signal) {
    const deadlineAt = Date.now() + this.#readyTimeoutMs;

    while (Date.now() < deadlineAt) {
      if (signal?.aborted) {
        throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Worker startup was cancelled.');
      }
      if (worker.hasExited()) {
        throw new TenantRuntimeError(
          503,
          'SERVICE_UNREACHABLE',
          'The tenant service could not start.',
          worker.getSpawnError() ? { cause: worker.getSpawnError() } : undefined,
        );
      }

      const remaining = deadlineAt - Date.now();
      const attemptTimeout = Math.max(100, Math.min(this.#readyRequestTimeoutMs, remaining));
      try {
        const res = await pinnedWorkerGet(worker, '/health/ready', attemptTimeout);
        if (res.statusCode >= 200 && res.statusCode < 300) {
          const payload = JSON.parse(res.bodyText);
          if (payload?.status === 'ready') {
            if (payload.tenant_id && normalizeGuidD(payload.tenant_id) !== expectedTenantId) {
              throw new TenantRuntimeError(
                503,
                'SERVICE_UNREACHABLE',
                'The tenant worker responded for a mismatched tenant identity.',
              );
            }
            return;
          }
        }
      } catch (error) {
        if (error instanceof TenantRuntimeError) throw error;
        // Transient connection refused / TLS startup error while worker initializes.
      }

      if (worker.hasExited()) {
        throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant service could not start.');
      }
      await delayMs(Math.min(this.#readyPollMs, Math.max(10, deadlineAt - Date.now())));
    }

    throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant service is not ready; retry shortly.');
  }

  async #stopWorker(worker) {
    try {
      if (!worker.hasExited()) {
        try {
          if (worker.process.stdin && !worker.process.stdin.destroyed) {
            worker.process.stdin.end();
          }
        } catch {
          // Ignore pipe error if process exited concurrently.
        }

        const stoppedGracefully = await waitForPromise(worker.exitPromise, this.#gracefulStopMs);
        if (!stoppedGracefully && !worker.hasExited()) {
          if (process.platform !== 'win32') {
            try {
              worker.process.kill('SIGTERM');
            } catch {
              // Ignore race if process exited concurrently.
            }
          }
          const stoppedOnTerm = await waitForPromise(worker.exitPromise, this.#finalKillMs);
          if (!stoppedOnTerm && !worker.hasExited()) {
            try {
              worker.process.kill('SIGKILL');
            } catch {
              // Ignore race if process exited concurrently.
            }
            await worker.exitPromise;
          }
        }
      }

      await Promise.allSettled([worker.drainStdout, worker.drainStderr, worker.exitPromise]);
    } finally {
      worker.agent.destroy();
    }
  }
}

function waitForPromise(promise, ms) {
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve(false), ms);
    promise.then(() => {
      clearTimeout(timer);
      resolve(true);
    }, () => {
      clearTimeout(timer);
      resolve(true);
    });
  });
}

function delayMs(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}
