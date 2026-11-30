import { spawn } from 'node:child_process';
import crypto from 'node:crypto';
import { TENANT_PROTOCOL } from '../contracts/constants.mjs';
import { TenantRuntimeError, normalizeGuidD } from './data-directory.mjs';
import { withInstanceLock } from './instance-lock.mjs';
import {
  WORKER_INSTANCE_ENV,
  captureWorkerTreeTracker,
  collectProcessTreeSnapshot,
  markWorkerRootExited,
  terminateProcessTree,
} from './process-tree.mjs';
import { createServerStopSignal } from './stop-signal.mjs';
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

/**
 * Lifecycle & shutdown signal capability report for the Node.js worker supervisor.
 * Preserves `data-directory.mjs` untouched while reporting exact Linux/Windows coverage honestly.
 */
export const WORKER_LIFECYCLE_CAPABILITIES = Object.freeze({
  platform: process.platform,
  supportsPosixProcessGroupIsolation: process.platform !== 'win32',
  supportsVerifiedProcessTreeKill: process.platform === 'linux' || process.platform === 'win32',
  supportsWindowsNamedStopEvent: process.platform === 'win32',
  windowsNamedStopEventFormat: 'Local\\HarnessHub.Server.Stop.<sha256_24>',
  windowsProcessTreeKillHostVerified: false,
  windowsStopEventHostVerified: false,
  usesPosixShutdownSignals: process.platform !== 'win32',
  managesInstalledSystemServices: false,
});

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
 * @param {{ workerInstanceId?: string | null }} [options]
 * @returns {Record<string, string | undefined>}
 */
export function buildSanitizedWorkerEnv(baseEnv, workerKey, encodedCertificate, options = {}) {
  const childEnv = { ...baseEnv };
  for (const key of STRIPPED_WORKER_ENV_VARS) {
    delete childEnv[key];
  }
  childEnv[TENANT_PROTOCOL.workerKeyEnv] = workerKey;
  childEnv[TENANT_PROTOCOL.workerCertificateEnv] = encodedCertificate;
  if (typeof options?.workerInstanceId === 'string' && options.workerInstanceId.length > 0) {
    childEnv[WORKER_INSTANCE_ENV] = options.workerInstanceId;
  }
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
    // Discard unexpected input bytes; only pipe EOF/close matters.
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
 * - Optional `gatewayLock` ownership binding: if the gateway loses its root instance lock
 *   unexpectedly, immediately shuts down all workers and rejects further runtime operations
 * - True lifetime-held exclusivity via `withExclusiveTenantMaintenance`, guaranteeing confirmed
 *   worker OS exit + held OS `server-instance.lock` + loss/release-failure propagation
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
  #gatewayLock;
  #windowsOptions;
  #alwaysSweepDescendants;
  #stopSignal = null;
  #stopSignalStartPromise = null;
  #lockLostError = null;
  #slots = new Map();
  #startupSlots;
  #stopping = false;
  #stopAllPromise = null;

  /**
   * @param {{
   *   registry: import('./tenant-registry.mjs').TenantRegistry,
   *   workerEntryPath: string,
   *   execPath?: string,
   *   gatewayLock?: {
   *     signal: AbortSignal,
   *     isHeld: () => boolean,
   *     assertHeld: () => void,
   *     getLossError: () => TenantRuntimeError | null,
   *   } | null,
   *   maxConcurrentStarts?: number,
   *   readyTimeoutMs?: number,
   *   readyPollMs?: number,
   *   readyRequestTimeoutMs?: number,
   *   gracefulStopMs?: number,
   *   finalKillMs?: number,
   *   alwaysSweepDescendants?: boolean,
   *   windowsOptions?: Record<string, unknown>,
   *   stopSignal?: { enabled?: boolean, dataDirectory?: string, watchPosixSignals?: boolean, processObj?: import('node:events').EventEmitter, windowsOptions?: Record<string, unknown>, onError?: (err: Error) => void } | null,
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
    if (options.maxConcurrentStarts !== undefined && (!Number.isInteger(options.maxConcurrentStarts) || options.maxConcurrentStarts < 1)) {
      throw new RangeError('maxConcurrentStarts must be a positive integer.');
    }
    this.#startupSlots = new AsyncSemaphore(options.maxConcurrentStarts ?? MAX_CONCURRENT_STARTUP_SLOTS);
    this.#readyTimeoutMs = options.readyTimeoutMs ?? DEFAULT_READY_TIMEOUT_MS;
    this.#readyPollMs = options.readyPollMs ?? DEFAULT_READY_POLL_MS;
    this.#readyRequestTimeoutMs = options.readyRequestTimeoutMs ?? 2000;
    this.#gracefulStopMs = options.gracefulStopMs ?? DEFAULT_GRACEFUL_STOP_MS;
    this.#finalKillMs = options.finalKillMs ?? DEFAULT_FINAL_KILL_MS;
    this.#onDiagnostic = options.onDiagnostic ?? null;
    this.#gatewayLock = options.gatewayLock ?? null;
    this.#windowsOptions = options.windowsOptions ?? {};
    this.#alwaysSweepDescendants = options.alwaysSweepDescendants ?? (process.platform === 'linux');

    if (options.stopSignal?.enabled) {
      const targetDir = options.stopSignal.dataDirectory ?? this.#registry.dataDirectory;
      this.#stopSignal = createServerStopSignal(targetDir, {
        platform: options.stopSignal.platform,
        watchPosixSignals: options.stopSignal.watchPosixSignals,
        processObj: options.stopSignal.processObj,
        windowsOptions: options.stopSignal.windowsOptions,
        onError: options.stopSignal.onError,
        onStop: () => this.stopAll(),
      });
    }

    if (this.#gatewayLock?.signal) {
      if (this.#gatewayLock.signal.aborted) {
        this.#onGatewayLockLost();
      } else {
        this.#gatewayLock.signal.addEventListener('abort', () => this.#onGatewayLockLost(), { once: true });
      }
    }
  }

  get stopSignal() {
    return this.#stopSignal;
  }

  async startStopSignal() {
    if (!this.#stopSignal) return null;
    if (!this.#stopSignalStartPromise) {
      this.#stopSignalStartPromise = this.#stopSignal.start();
    }
    await this.#stopSignalStartPromise;
    return this.#stopSignal;
  }

  get isStopping() {
    return this.#stopping;
  }

  get lockLostError() {
    return this.#lockLostError;
  }

  get activeStartupCount() {
    return this.#startupSlots.inUse;
  }

  peekWorker(tenantId) {
    const normalized = normalizeGuidD(tenantId);
    if (!normalized) return null;
    const slot = this.#slots.get(normalized);
    if (!slot?.worker || slot.worker.hasExited()) return null;
    return slot.worker;
  }

  async getWorker(tenant, options = {}) {
    this.#assertRuntimeHealthy();
    const tenantId = normalizeGuidD(tenant?.tenant_id);
    if (!tenantId) {
      throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'A valid tenant is required.');
    }

    const slot = this.#getOrCreateSlot(tenantId);
    return this.#withSlotGate(slot, async () => {
      this.#assertRuntimeHealthy();

      if (slot.worker && !slot.worker.hasExited()) {
        return slot.worker;
      }
      if (slot.worker) {
        await this.#stopWorker(slot.worker);
        slot.worker = null;
      }

      await this.#startupSlots.acquire(options.signal);
      try {
        this.#assertRuntimeHealthy();
        const combinedController = new AbortController();
        const abortOnParent = () => combinedController.abort(options.signal?.reason);
        const abortOnLockLoss = () => combinedController.abort(this.#gatewayLock?.getLossError() ?? this.#lockLostError);
        if (options.signal) {
          if (options.signal.aborted) abortOnParent();
          else options.signal.addEventListener('abort', abortOnParent, { once: true });
        }
        if (this.#gatewayLock?.signal) {
          if (this.#gatewayLock.signal.aborted) abortOnLockLoss();
          else this.#gatewayLock.signal.addEventListener('abort', abortOnLockLoss, { once: true });
        }

        const worker = await this.#startWorker(tenant, options.extraWorkerArgs ?? []);
        slot.worker = worker;
        try {
          await this.#waitReady(worker, tenantId, combinedController.signal);
        } catch (error) {
          await this.#stopWorker(worker);
          slot.worker = null;
          throw this.#lockLostError ?? error;
        } finally {
          options.signal?.removeEventListener('abort', abortOnParent);
          this.#gatewayLock?.signal?.removeEventListener('abort', abortOnLockLoss);
        }
        return worker;
      } finally {
        this.#startupSlots.release();
      }
    });
  }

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
   * OS `server-instance.lock` (`role='maintenance'`), run `fn`, and confirm lock release cleanly.
   *
   * Propagates unexpected lock loss (`409 INSTANCE_LOCK_LOST`) and release failures
   * (`503 LOCK_RELEASE_FAILED`) directly rather than allowing maintenance to report success.
   *
   * @template T
   * @param {{ tenant_id: string, client_id: string }} tenant
   * @param {(ctx: {
   *   tenantDir: string,
   *   tokenFile: string,
   *   lock: Awaited<ReturnType<typeof import('./instance-lock.mjs').acquireInstanceLock>>,
   *   signal: AbortSignal,
   *   assertWritable: () => void,
   * }) => Promise<T> | T} fn
   * @param {Parameters<typeof withInstanceLock>[1]} [options]
   * @returns {Promise<T>}
   */
  async withExclusiveTenantMaintenance(tenant, fn, options = {}) {
    this.#assertRuntimeHealthy();
    const tenantId = normalizeGuidD(tenant?.tenant_id);
    if (!tenantId) {
      throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'A valid tenant is required.');
    }

    const slot = this.#getOrCreateSlot(tenantId);
    return this.#withSlotGate(slot, async () => {
      this.#assertRuntimeHealthy();
      if (slot.worker) {
        await this.#stopWorker(slot.worker);
        slot.worker = null;
      }

      const tenantDir = this.#registry.directoryFor(tenant);
      const tokenFile = this.#registry.tokenFileFor(tenant);
      return withInstanceLock(
        tenantDir,
        {
          ...options,
          role: 'maintenance',
          tenantId,
        },
        (lock) => fn({
          tenantDir,
          tokenFile,
          lock,
          signal: lock.signal,
          assertWritable: () => {
            this.#assertRuntimeHealthy();
            lock.assertHeld();
          },
        }),
      );
    });
  }

  async stopAll() {
    this.#stopping = true;
    if (!this.#stopAllPromise) {
      const entries = Array.from(this.#slots.values());
      this.#stopAllPromise = Promise.all(
        entries.map((slot) =>
          this.#withSlotGate(slot, async () => {
            if (slot.worker) {
              await this.#stopWorker(slot.worker);
              slot.worker = null;
            }
          })),
      )
        .then(async () => {
          if (this.#stopSignal) {
            await this.#stopSignal.stop();
          }
        });
    }
    return this.#stopAllPromise;
  }

  #onGatewayLockLost() {
    this.#lockLostError = this.#gatewayLock?.getLossError()
      ?? new TenantRuntimeError(409, 'INSTANCE_LOCK_LOST', 'Gateway instance lock was lost unexpectedly.');
    void this.stopAll();
  }

  #assertRuntimeHealthy() {
    if (this.#gatewayLock) {
      try {
        this.#gatewayLock.assertHeld();
      } catch (error) {
        this.#lockLostError = error;
        void this.stopAll();
        throw error;
      }
    }
    if (this.#lockLostError) {
      throw this.#lockLostError;
    }
    if (this.#stopping) {
      throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.');
    }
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

    const workerInstanceId = crypto.randomUUID().toLowerCase();
    const childEnv = buildSanitizedWorkerEnv(process.env, internalKey, cert.encodedEnvValue, {
      workerInstanceId,
    });

    let child;
    try {
      child = spawn(this.#execPath, args, {
        detached: process.platform !== 'win32',
        stdio: ['pipe', 'pipe', 'pipe'],
        windowsHide: true,
        env: childEnv,
      });
    } catch (error) {
      agent.destroy();
      throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Could not start a tenant worker.', { cause: error });
    }

    const treeTracker = captureWorkerTreeTracker(child, { workerInstanceId });

    let exited = false;
    let spawnError = null;
    const exitPromise = new Promise((resolve) => {
      child.once('error', (err) => {
        exited = true;
        spawnError = err;
        markWorkerRootExited(treeTracker);
        resolve();
      });
      child.once('exit', () => {
        markWorkerRootExited(treeTracker);
      });
      child.once('close', () => {
        exited = true;
        markWorkerRootExited(treeTracker);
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
      workerInstanceId,
      address,
      port,
      pid: child.pid ?? null,
      internalKey,
      agent,
      process: child,
      treeTracker,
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
        if (this.#lockLostError) throw this.#lockLostError;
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
      }

      if (worker.hasExited()) {
        throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant service could not start.');
      }
      await delayMs(Math.min(this.#readyPollMs, Math.max(10, deadlineAt - Date.now())));
    }

    throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant service is not ready; retry shortly.');
  }

  async #stopWorker(worker) {
    let escalatedToForce = false;
    try {
      if (process.platform === 'linux') {
        // Capture current live descendants cleanly before closing stdin so orphaned descendants remain bounded.
        collectProcessTreeSnapshot(worker.treeTracker);
      }

      if (!worker.hasExited()) {
        try {
          if (worker.process.stdin && !worker.process.stdin.destroyed) {
            worker.process.stdin.end();
          }
        } catch {
          // Ignore broken pipe on concurrent exit.
        }
      }

      const waitBudget = worker.hasExited() ? Math.min(this.#gracefulStopMs, 250) : this.#gracefulStopMs;
      const stoppedGracefully = await waitForPromise(worker.exitPromise, waitBudget);
      if (!stoppedGracefully) {
        if (process.platform !== 'win32') {
          await terminateProcessTree(worker.treeTracker, {
            signal: 'SIGTERM',
            waitMs: 0,
          });
        }
        const stoppedOnTerm = await waitForPromise(worker.exitPromise, this.#finalKillMs);
        if (!stoppedOnTerm) {
          escalatedToForce = true;
          await terminateProcessTree(worker.treeTracker, {
            force: true,
            windowsOptions: this.#windowsOptions,
          });
          if (!worker.hasExited()) {
            try {
              worker.process.kill('SIGKILL');
            } catch {
              // Ignore concurrent exit.
            }
          }
          await waitForPromise(worker.exitPromise, 2_000);
        }
      }

      markWorkerRootExited(worker.treeTracker);
      const abnormalExit = worker.process.exitCode !== 0 || worker.process.signalCode !== null;
      if (escalatedToForce || abnormalExit || this.#alwaysSweepDescendants) {
        await terminateProcessTree(worker.treeTracker, {
          force: true,
          waitMs: 1_000,
          windowsOptions: this.#windowsOptions,
        });
      }

      await Promise.allSettled([
        worker.drainStdout,
        worker.drainStderr,
        waitForPromise(worker.exitPromise, 1_000),
      ]);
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
