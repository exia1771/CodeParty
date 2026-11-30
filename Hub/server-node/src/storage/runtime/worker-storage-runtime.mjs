import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { CONTRACT_INFO } from '../../contracts/constants.mjs';
import {
  TenantRuntimeError,
  ensurePrivateDirectory,
  normalizeGuidD,
} from '../../tenant/data-directory.mjs';
import { INSTANCE_LOCK_FILE, acquireInstanceLock } from '../../tenant/instance-lock.mjs';
import { createDatabaseBackup, restoreDatabaseBackup } from '../migrations/backup.mjs';
import { MIGRATION_ERROR_CODES, MigrationError } from '../migrations/errors.mjs';
import {
  getMigrationPlan,
  initializeStorageDatabase,
  isStorageReady,
} from '../migrations/migrator.mjs';
import { SqliteSessionManager } from '../sqlite-session.mjs';
import {
  DEFAULT_DATABASE_FILE_NAME,
  assertIsolatedBackupPath,
  resolveTenantDatabasePath,
} from './paths.mjs';

const INTERNAL_ROLLBACK_SIGNAL = Symbol('InternalSessionRollback');

function buildDefaultPreUpgradeBackupPath(databasePath) {
  const stamp = new Date().toISOString().replace(/[:.]/g, '-');
  const suffix = crypto.randomBytes(4).toString('hex');
  return `${databasePath}.pre-upgrade-${stamp}-${suffix}.bak`;
}

function lstatSafe(targetPath) {
  try {
    return fs.lstatSync(targetPath);
  } catch (error) {
    if (error && typeof error === 'object' && error.code === 'ENOENT') {
      return null;
    }
    throw error;
  }
}

function createAbortError(reason, defaultMessage = 'Storage operation was aborted.') {
  if (reason instanceof Error) {
    return reason;
  }
  if (typeof reason === 'string' && reason.trim().length > 0) {
    return new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', reason);
  }
  return new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', defaultMessage);
}

/**
 * Per-tenant worker SQLite storage runtime bridging `SqliteSessionManager`, S2 migrations/backup,
 * OS `server-instance.lock` lifecycle enforcement, lock-loss cancellation, session acquisition,
 * and clean shutdown draining.
 */
export class WorkerStorageRuntime {
  #dataDir;
  #databaseFileName;
  #databasePath;
  #tenantId;
  #busyTimeoutMs;
  #openDatabase;
  #securityOptions;
  #registry;
  #migrationOptions;
  #backupBeforeUpgrade;
  #requestedBackupPath;
  #alwaysBackup;
  #rollbackOnFailure;
  #drainTimeoutMs;
  #checkpointOnClose;
  #acquireLockOnStart;
  #lockOptions;
  #sessions;

  #lock = null;
  #ownsLock = false;
  #lockLostError = null;
  #state = 'created';
  #startPromise = null;
  #startupResult = null;
  #hubInstanceId = null;
  #lastBackupPath = null;
  #closePromise = null;
  #forceAbortController = new AbortController();
  #inFlight = new Map();
  #nextOpId = 0;

  /**
   * @param {{
   *   dataDir: string,
   *   tenantId?: string | null,
   *   databaseFileName?: string,
   *   instanceLock?: Awaited<ReturnType<typeof acquireInstanceLock>> | null,
   *   acquireLock?: boolean,
   *   lockOptions?: Parameters<typeof acquireInstanceLock>[1],
   *   busyTimeoutMs?: number,
   *   openDatabase?: (databasePath: string, options: object) => DatabaseSync,
   *   platform?: NodeJS.Platform,
   *   securityBackend?: ReturnType<typeof resolveSecurityBackend>,
   *   windowsBackendAvailable?: boolean,
   *   windowsOptions?: Record<string, unknown>,
   *   registry?: import('../../tenant/tenant-registry.mjs').TenantRegistry | null,
   *   targetMigrationId?: string | null,
   *   productVersion?: string,
   *   verifyForeignKeys?: boolean,
   *   now?: Date,
   *   backupBeforeUpgrade?: boolean,
   *   backupPath?: string | null,
   *   alwaysBackup?: boolean,
   *   rollbackOnFailure?: boolean,
   *   drainTimeoutMs?: number,
   *   checkpointOnClose?: boolean,
   * }} options
   */
  constructor(options) {
    if (!options || typeof options.dataDir !== 'string' || options.dataDir.trim().length === 0) {
      throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'WorkerStorageRuntime requires a dataDir.');
    }

    this.#dataDir = path.resolve(options.dataDir.trim());
    if (options.tenantId !== undefined && options.tenantId !== null) {
      const normalized = normalizeGuidD(options.tenantId);
      if (!normalized) {
        throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'WorkerStorageRuntime received an invalid tenantId.');
      }
      this.#tenantId = normalized;
    } else {
      this.#tenantId = null;
    }

    this.#databaseFileName = options.databaseFileName ?? DEFAULT_DATABASE_FILE_NAME;
    this.#databasePath = resolveTenantDatabasePath(this.#dataDir, this.#databaseFileName);
    this.#busyTimeoutMs = options.busyTimeoutMs ?? 5000;
    this.#openDatabase = options.openDatabase;
    this.#securityOptions = Object.freeze({
      platform: options.platform,
      securityBackend: options.securityBackend,
      windowsBackendAvailable: options.windowsBackendAvailable,
      windowsOptions: options.windowsOptions,
    });
    this.#registry = options.registry ?? null;

    this.#migrationOptions = {
      targetMigrationId: options.targetMigrationId,
      productVersion: options.productVersion,
      verifyForeignKeys: options.verifyForeignKeys,
      now: options.now,
    };
    this.#backupBeforeUpgrade = Boolean(options.backupBeforeUpgrade || options.backupPath);
    this.#requestedBackupPath = options.backupPath ?? null;
    this.#alwaysBackup = Boolean(options.alwaysBackup);
    this.#rollbackOnFailure = options.rollbackOnFailure ?? true;
    this.#drainTimeoutMs = options.drainTimeoutMs ?? 5000;
    this.#checkpointOnClose = options.checkpointOnClose ?? true;
    this.#acquireLockOnStart = options.acquireLock ?? true;
    this.#lockOptions = options.lockOptions ?? {};

    if (options.instanceLock) {
      this.#bindInstanceLock(options.instanceLock, false);
    }

    this.#sessions = new SqliteSessionManager(this.#databasePath, {
      busyTimeoutMs: this.#busyTimeoutMs,
      openDatabase: this.#openDatabase,
    });
  }

  get tenantId() {
    return this.#tenantId;
  }

  get dataDir() {
    return this.#dataDir;
  }

  get databasePath() {
    return this.#databasePath;
  }

  get state() {
    return this.#state;
  }

  get isInitialized() {
    return this.#state === 'ready';
  }

  get isClosingOrClosed() {
    return this.#state === 'closing' || this.#state === 'closed';
  }

  get hubInstanceId() {
    return this.#hubInstanceId;
  }

  get lastBackupPath() {
    return this.#lastBackupPath;
  }

  get activeOperationCount() {
    return this.#inFlight.size;
  }

  get lock() {
    return this.#lock;
  }

  get lockLostError() {
    return this.#lockLostError;
  }

  /**
   * Bind an externally managed or runtime-acquired `server-instance.lock` for `dataDir`.
   */
  #bindInstanceLock(lock, ownsLock) {
    const expectedLockPath = path.join(this.#dataDir, INSTANCE_LOCK_FILE);
    if (!lock?.lockPath || path.resolve(lock.lockPath) !== expectedLockPath) {
      throw new TenantRuntimeError(
        422,
        'VALIDATION_ERROR',
        `Bound instance lock path does not match tenant storage directory (${expectedLockPath}).`,
      );
    }
    if (!lock.isHeld()) {
      const existingLoss = lock.getLossError?.();
      this.#lockLostError = existingLoss
        ?? new TenantRuntimeError(409, 'INSTANCE_LOCK_LOST', 'Tenant instance lock is not held.');
      throw this.#lockLostError;
    }

    this.#lock = lock;
    this.#ownsLock = ownsLock;

    if (lock.signal) {
      if (lock.signal.aborted) {
        this.#onLockLost();
      } else {
        lock.signal.addEventListener('abort', () => this.#onLockLost(), { once: true });
      }
    }
  }

  #onLockLost() {
    const error = this.#lock?.getLossError?.()
      ?? new TenantRuntimeError(409, 'INSTANCE_LOCK_LOST', `Exclusive instance lock was lost for ${this.#dataDir}.`);
    if (!this.#lockLostError) {
      this.#lockLostError = error;
    }
    if (!this.#forceAbortController.signal.aborted) {
      this.#forceAbortController.abort(this.#lockLostError);
    }
  }

  #assertLockStillHeld() {
    if (this.#lockLostError) {
      throw this.#lockLostError;
    }
    if (!this.#lock) {
      throw new TenantRuntimeError(
        409,
        'INSTANCE_LOCK_LOST',
        'No exclusive OS instance lock is bound to tenant storage runtime.',
      );
    }
    try {
      this.#lock.assertHeld();
    } catch (error) {
      this.#lockLostError = error;
      if (!this.#forceAbortController.signal.aborted) {
        this.#forceAbortController.abort(error);
      }
      throw error;
    }
    if (this.#lock.signal?.aborted) {
      this.#onLockLost();
      throw this.#lockLostError;
    }
  }

  #assertAcceptingNewOperations(callerSignal = null) {
    if (this.#lockLostError) {
      throw this.#lockLostError;
    }
    if (this.isClosingOrClosed) {
      throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Tenant storage runtime is closing or closed.');
    }
    this.#assertLockStillHeld();
    if (this.#forceAbortController.signal.aborted) {
      throw createAbortError(this.#forceAbortController.signal.reason, 'Tenant storage runtime has been aborted.');
    }
    if (callerSignal?.aborted) {
      throw createAbortError(callerSignal.reason, 'Storage operation was aborted.');
    }
  }

  #assertInFlightContinue(callerSignal = null) {
    this.#assertLockStillHeld();
    if (this.#forceAbortController.signal.aborted) {
      throw createAbortError(this.#forceAbortController.signal.reason, 'Storage operation aborted during shutdown.');
    }
    if (callerSignal?.aborted) {
      throw createAbortError(callerSignal.reason, 'Storage operation was aborted.');
    }
  }

  #requireReady(callerSignal = null) {
    this.#assertAcceptingNewOperations(callerSignal);
    if (this.#state !== 'ready') {
      throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Tenant storage runtime is not initialized.');
    }
  }

  #assertStartupActive() {
    this.#assertLockStillHeld();
    if (this.isClosingOrClosed) {
      throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Tenant storage runtime closed during startup.');
    }
    if (this.#forceAbortController.signal.aborted) {
      throw createAbortError(this.#forceAbortController.signal.reason, 'Tenant storage startup was aborted.');
    }
  }

  /**
   * Initialize tenant private storage directory, ensure OS lock ownership, run any pre-upgrade
   * backup + atomic migrations/backfills inside `BEGIN IMMEDIATE`, and mark storage ready.
   * Concurrent calls coalesce; failures clear startup promise so recovery retries stay possible.
   *
   * @param {{ signal?: AbortSignal }} [options]
   */
  async start(options = {}) {
    if (this.isClosingOrClosed) {
      throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Tenant storage runtime is closing or closed.');
    }
    if (this.#lockLostError) {
      throw this.#lockLostError;
    }
    if (options.signal?.aborted) {
      throw createAbortError(options.signal.reason, 'Storage startup was aborted.');
    }
    if (this.#state === 'ready' && this.#startupResult) {
      this.#assertLockStillHeld();
      return this.#startupResult;
    }

    if (!this.#startPromise) {
      this.#state = 'starting';
      this.#startPromise = this.#performStartup().then(
        (result) => {
          // Never transition to 'ready' if close() or lock loss occurred while startup was in flight.
          if (this.isClosingOrClosed || this.#forceAbortController.signal.aborted || this.#lockLostError) {
            throw this.#lockLostError
              ?? createAbortError(this.#forceAbortController.signal.reason, 'Tenant storage runtime closed during startup.');
          }
          this.#startupResult = result;
          this.#state = 'ready';
          return result;
        },
        (error) => {
          if (!this.isClosingOrClosed) {
            this.#state = 'failed';
          }
          this.#startPromise = null;
          throw error;
        },
      );
    }

    if (!options.signal) {
      return this.#startPromise;
    }

    return new Promise((resolve, reject) => {
      const onAbort = () => reject(createAbortError(options.signal.reason, 'Storage startup was aborted.'));
      options.signal.addEventListener('abort', onAbort, { once: true });
      this.#startPromise.then(
        (res) => {
          options.signal.removeEventListener('abort', onAbort);
          resolve(res);
        },
        (err) => {
          options.signal.removeEventListener('abort', onAbort);
          reject(err);
        },
      );
    });
  }

  ensureReady(options = {}) {
    return this.start(options);
  }

  async #performStartup() {
    // 1. Validate private directory permissions & platform security boundary BEFORE disk DB writes.
    // On win32 without an explicit verified ACL backend, fails closed with WINDOWS_ACL_UNSUPPORTED.
    ensurePrivateDirectory(this.#dataDir, this.#securityOptions);
    this.#databasePath = resolveTenantDatabasePath(this.#dataDir, this.#databaseFileName);

    // 2. Acquire or validate OS server-instance.lock before touching SQLite database.
    if (!this.#lock) {
      if (!this.#acquireLockOnStart) {
        throw new TenantRuntimeError(409, 'INSTANCE_LOCK_LOST', 'Storage startup requires an exclusive instance lock.');
      }
      const acquired = await acquireInstanceLock(this.#dataDir, {
        role: 'tenant-worker',
        tenantId: this.#tenantId,
        ...this.#lockOptions,
      });
      try {
        this.#bindInstanceLock(acquired, true);
      } catch (error) {
        await acquired.release().catch(() => {});
        throw error;
      }
    }

    let createdBackupPath = null;
    try {
      this.#assertStartupActive();

      if (this.#requestedBackupPath) {
        assertIsolatedBackupPath(this.#requestedBackupPath, {
          role: 'destinationPath',
          tenantDir: this.#dataDir,
          databasePath: this.#databasePath,
          tenantId: this.#tenantId,
          registry: this.#registry,
          platform: this.#securityOptions.platform,
        });
      }

      // 3. Optional pre-upgrade backup: inspect plan read-only without changing journal mode first.
      if (this.#backupBeforeUpgrade && lstatSafe(this.#databasePath)) {
        const inspectPlan = this.#inspectMigrationPlanReadOnly();
        const executable =
          !inspectPlan.untrackedSchema &&
          !inspectPlan.discontinuousHistory &&
          inspectPlan.unknownApplied.length === 0 &&
          !inspectPlan.downgradeRequested;
        if (executable && (this.#alwaysBackup || inspectPlan.pending.length > 0)) {
          this.#assertStartupActive();
          const targetBackupPath = this.#requestedBackupPath
            ? path.resolve(this.#requestedBackupPath)
            : buildDefaultPreUpgradeBackupPath(this.#databasePath);
          createdBackupPath = await this.#createLockGuardedBackup(this.#databasePath, targetBackupPath);
          this.#lastBackupPath = createdBackupPath;
        }
      }

      this.#assertStartupActive();

      // 4. Initialize/upgrade SQLite database inside FIFO write gate + BEGIN IMMEDIATE + lock guard.
      let initResult;
      try {
        initResult = await this.#runGuardedOperation(
          'write',
          null,
          () => this.#sessions.withWrite((db) => {
            this.#assertInFlightContinue();
            const res = initializeStorageDatabase(db, this.#migrationOptions);
            // Verify lock stayed held throughout migration BEFORE SqliteSessionManager executes COMMIT.
            this.#assertInFlightContinue();
            return res;
          }),
        );
      } catch (primaryError) {
        if (createdBackupPath && this.#rollbackOnFailure) {
          // Never overwrite files on disk after losing OS lock ownership or closing/aborting.
          const assertRollbackSafe = () => {
            if (
              !this.#lock?.isHeld() ||
              this.#lockLostError ||
              this.isClosingOrClosed ||
              this.#forceAbortController.signal.aborted
            ) {
              throw this.#lockLostError
                ?? createAbortError(
                  this.#forceAbortController.signal.reason,
                  'Skipped rollback restore because instance lock or lifecycle state was aborted.',
                );
            }
          };

          try {
            assertRollbackSafe();
            await restoreDatabaseBackup(createdBackupPath, this.#databasePath, {
              busyTimeoutMs: this.#busyTimeoutMs,
              signal: this.#forceAbortController.signal,
              beforeSwap: () => {
                assertRollbackSafe();
              },
            });
            if (primaryError && typeof primaryError === 'object') {
              primaryError.restoredFromBackup = true;
              primaryError.backupPath = createdBackupPath;
            }
          } catch (rollbackError) {
            if (primaryError && typeof primaryError === 'object') {
              primaryError.restoredFromBackup = false;
              primaryError.backupPath = createdBackupPath;
              primaryError.rollbackError = rollbackError;
            }
          }
        }
        throw primaryError;
      }

      this.#assertStartupActive();

      // 5. Confirm readiness state and record singleton hubInstanceId.
      const readiness = await this.#runGuardedOperation(
        'read',
        null,
        () => this.#sessions.withRead((db) => {
          this.#assertInFlightContinue();
          return isStorageReady(db);
        }),
      );
      if (!readiness.ready) {
        throw new MigrationError(
          MIGRATION_ERROR_CODES.InconsistentHubInstance,
          'Tenant storage initialization completed, but readiness verification did not pass.',
          { details: readiness },
        );
      }

      this.#assertStartupActive();
      this.#hubInstanceId = initResult.hubInstanceId ?? readiness.hubInstanceId ?? null;
      return {
        tenantId: this.#tenantId,
        dataDir: this.#dataDir,
        databasePath: this.#databasePath,
        backupPath: createdBackupPath,
        ...initResult,
      };
    } catch (error) {
      // When close() is actively closing, close() itself owns awaiting & surfacing release() failures.
      if (this.#ownsLock && this.#lock && !this.isClosingOrClosed) {
        try {
          await this.#lock.release();
        } catch (releaseErr) {
          if (error && typeof error === 'object' && error !== releaseErr) {
            error.lockReleaseError = releaseErr;
          }
        }
      }
      throw error;
    }
  }

  #inspectMigrationPlanReadOnly() {
    const opener = this.#openDatabase ?? ((target, opts) => new DatabaseSync(target, opts));
    let db = null;
    try {
      db = opener(this.#databasePath, {
        readOnly: true,
        timeout: this.#busyTimeoutMs,
        enableForeignKeyConstraints: true,
      });
      db.exec(`PRAGMA busy_timeout = ${Math.trunc(this.#busyTimeoutMs)};`);
      db.exec('PRAGMA foreign_keys = ON;');
      return getMigrationPlan(db, { targetMigrationId: this.#migrationOptions.targetMigrationId });
    } finally {
      if (db?.isOpen) {
        db.close();
      }
    }
  }

  async #createLockGuardedBackup(sourceDbPath, destinationPath) {
    this.#assertInFlightContinue();
    const resolvedDest = path.resolve(destinationPath);
    fs.mkdirSync(path.dirname(resolvedDest), { recursive: true });
    const stagedPath = `${resolvedDest}.stage-${crypto.randomBytes(8).toString('hex')}.tmp`;
    try {
      await createDatabaseBackup(sourceDbPath, stagedPath, {
        busyTimeoutMs: this.#busyTimeoutMs,
        signal: this.#forceAbortController.signal,
        beforeCommit: () => {
          this.#assertInFlightContinue();
        },
      });
      // Re-verify OS lock is STILL held before committing the backup file rename.
      this.#assertInFlightContinue();
      fs.renameSync(stagedPath, resolvedDest);
      return resolvedDest;
    } finally {
      for (const candidate of [stagedPath, `${stagedPath}-wal`, `${stagedPath}-shm`, `${stagedPath}-journal`]) {
        try {
          if (lstatSafe(candidate)) fs.unlinkSync(candidate);
        } catch {
          // Best-effort cleanup of temp staging file only.
        }
      }
    }
  }

  /**
   * Read-only health/readiness check matching `/health/ready` worker storage contract.
   * @param {{ probe?: boolean }} [options]
   */
  async getReadiness(options = {}) {
    const probe = options.probe ?? true;
    const base = {
      contract_version: CONTRACT_INFO.version,
      tenant_id: this.#tenantId,
      database_path: this.#databasePath,
    };

    if (this.isClosingOrClosed) {
      return {
        ...base,
        ready: false,
        status: 'not_ready',
        reason: 'shutting_down',
        database: 'unavailable',
        lock_held: Boolean(this.#lock?.isHeld?.()),
      };
    }
    if (this.#lockLostError || (this.#lock && !this.#lock.isHeld())) {
      return {
        ...base,
        ready: false,
        status: 'not_ready',
        reason: 'lock_lost',
        code: 'INSTANCE_LOCK_LOST',
        database: 'unavailable',
        lock_held: false,
      };
    }
    if (this.#state !== 'ready') {
      return {
        ...base,
        ready: false,
        status: 'not_ready',
        reason: this.#state === 'starting' ? 'starting' : 'storage_unavailable',
        database: 'unavailable',
        lock_held: Boolean(this.#lock?.isHeld?.()),
      };
    }

    if (!probe) {
      return {
        ...base,
        ready: true,
        status: 'ready',
        database: 'ready',
        hub_instance_id: this.#hubInstanceId,
        lock_held: true,
      };
    }

    try {
      const check = await this.withRead((db) => isStorageReady(db));
      return {
        ...base,
        ready: check.ready,
        status: check.ready ? 'ready' : 'not_ready',
        reason: check.ready ? null : 'storage_unavailable',
        database: check.ready ? 'ready' : 'unavailable',
        hub_instance_id: check.hubInstanceId ?? this.#hubInstanceId,
        lock_held: Boolean(this.#lock?.isHeld?.()),
        details: check,
      };
    } catch (error) {
      return {
        ...base,
        ready: false,
        status: 'not_ready',
        reason: error?.code === 'INSTANCE_LOCK_LOST' ? 'lock_lost' : 'storage_unavailable',
        code: error?.code ?? null,
        database: 'unavailable',
        lock_held: Boolean(this.#lock?.isHeld?.()),
      };
    }
  }

  async isReady() {
    const result = await this.getReadiness({ probe: true });
    return result.ready === true;
  }

  /**
   * Execute a read-only unit of work inside `BEGIN DEFERRED` under runtime lock/close guards.
   * @template T
   * @param {(db: DatabaseSync, ctx: { signal: AbortSignal, assertReadable: () => void }) => T | Promise<T>} fn
   * @param {{ signal?: AbortSignal }} [options]
   * @returns {Promise<T>}
   */
  async withRead(fn, options = {}) {
    this.#requireReady(options.signal);
    return this.#runGuardedOperation('read', options.signal ?? null, (opSignal) =>
      this.#sessions.withRead(async (db) => {
        const assertReadable = () => this.#assertInFlightContinue(opSignal);
        assertReadable();
        const res = await fn(db, { signal: opSignal, assertReadable });
        assertReadable();
        return res;
      }));
  }

  /**
   * Execute a serialized FIFO write transaction inside `BEGIN IMMEDIATE` under lock/abort guards.
   * Re-verifies lock/abort before committing so lost locks trigger atomic rollback instead of commit.
   * @template T
   * @param {(db: DatabaseSync, ctx: { signal: AbortSignal, assertWritable: () => void }) => T | Promise<T>} fn
   * @param {{ signal?: AbortSignal }} [options]
   * @returns {Promise<T>}
   */
  async withWrite(fn, options = {}) {
    this.#requireReady(options.signal);
    return this.#runGuardedOperation('write', options.signal ?? null, (opSignal) =>
      this.#sessions.withWrite(async (db) => {
        const assertWritable = () => this.#assertInFlightContinue(opSignal);
        assertWritable();
        const res = await fn(db, { signal: opSignal, assertWritable });
        assertWritable();
        return res;
      }));
  }

  /**
   * Acquire an explicit tracked read session handle with `commit()` / `rollback()` / `close()`.
   * @param {{ signal?: AbortSignal }} [options]
   */
  beginRead(options = {}) {
    this.#requireReady(options.signal);
    return this.#acquireExplicitSession('read', options.signal ?? null);
  }

  /**
   * Acquire an explicit tracked FIFO `BEGIN IMMEDIATE` write session handle with
   * `commit()` / `rollback()` / `close()` and lock/shutdown abort enforcement.
   * @param {{ signal?: AbortSignal }} [options]
   */
  beginWrite(options = {}) {
    this.#requireReady(options.signal);
    return this.#acquireExplicitSession('write', options.signal ?? null);
  }

  /**
   * Acquire a read or write session handle (`mode: 'read' | 'write'`).
   * @param {{ mode?: 'read' | 'write', signal?: AbortSignal }} [options]
   */
  acquireSession(options = {}) {
    const mode = options.mode ?? 'read';
    if (mode === 'write') return this.beginWrite(options);
    if (mode === 'read') return this.beginRead(options);
    throw new TenantRuntimeError(422, 'VALIDATION_ERROR', `Unsupported storage session mode: ${String(mode)}`);
  }

  /**
   * Return a lock-and-lifecycle-guarded session accessor facade for worker subsystems.
   */
  getSessionAccessor() {
    return Object.freeze({
      databasePath: this.#databasePath,
      withRead: (fn, opts) => this.withRead(fn, opts),
      withWrite: (fn, opts) => this.withWrite(fn, opts),
      beginRead: (opts) => this.beginRead(opts),
      beginWrite: (opts) => this.beginWrite(opts),
      isReady: () => this.isReady(),
      getReadiness: (opts) => this.getReadiness(opts),
    });
  }

  /**
   * Create a verified online SQLite backup while holding worker runtime lock & directory guards.
   * @param {string} destinationPath
   * @param {{ signal?: AbortSignal }} [options]
   */
  async backupTo(destinationPath, options = {}) {
    this.#requireReady(options.signal);
    const resolvedDest = assertIsolatedBackupPath(destinationPath, {
      role: 'destinationPath',
      tenantDir: this.#dataDir,
      databasePath: this.#databasePath,
      tenantId: this.#tenantId,
      registry: this.#registry,
      platform: this.#securityOptions.platform,
    });

    return this.#runGuardedOperation('backup', options.signal ?? null, async (opSignal) => {
      this.#assertInFlightContinue(opSignal);
      const result = await this.#createLockGuardedBackup(this.#databasePath, resolvedDest);
      this.#lastBackupPath = result;
      return {
        sourcePath: this.#databasePath,
        destinationPath: result,
      };
    });
  }

  /**
   * Gracefully drain active sessions, checkpoint WAL when safe, refuse new operations,
   * and release any owned OS `server-instance.lock` cleanly.
   * @param {{ drainTimeoutMs?: number, forceAbort?: boolean }} [options]
   */
  async close(options = {}) {
    if (this.#closePromise) {
      if (options.forceAbort && !this.#forceAbortController.signal.aborted) {
        this.#forceAbortController.abort(
          this.#lockLostError ?? new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Storage runtime force-aborted during shutdown.'),
        );
      }
      return this.#closePromise;
    }

    const priorState = this.#state;
    this.#state = 'closing';
    const drainTimeoutMs = options.drainTimeoutMs ?? this.#drainTimeoutMs;
    const forceAbort = Boolean(options.forceAbort || this.#lockLostError);

    this.#closePromise = (async () => {
      if (forceAbort && !this.#forceAbortController.signal.aborted) {
        this.#forceAbortController.abort(
          this.#lockLostError ?? new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Storage runtime aborted during shutdown.'),
        );
      }

      if (this.#startPromise) {
        const settledStartup = this.#startPromise.catch(() => {});
        if (!forceAbort && drainTimeoutMs > 0) {
          let startTimer = null;
          const startupFinished = await Promise.race([
            settledStartup.then(() => true),
            new Promise((resolve) => {
              startTimer = setTimeout(() => resolve(false), drainTimeoutMs);
            }),
          ]);
          if (startTimer) clearTimeout(startTimer);
          if (!startupFinished && !this.#forceAbortController.signal.aborted) {
            this.#forceAbortController.abort(
              new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Storage startup drain timed out during shutdown.'),
            );
            await settledStartup;
          }
        } else {
          await settledStartup;
        }
      }

      if (this.#inFlight.size > 0) {
        const allSettled = Promise.allSettled(Array.from(this.#inFlight.values(), (entry) => entry.promise));
        if (!forceAbort && drainTimeoutMs > 0) {
          let timer = null;
          const drained = await Promise.race([
            allSettled.then(() => true),
            new Promise((resolve) => {
              timer = setTimeout(() => resolve(false), drainTimeoutMs);
            }),
          ]);
          if (timer) clearTimeout(timer);
          if (!drained && !this.#forceAbortController.signal.aborted) {
            this.#forceAbortController.abort(
              new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'Storage runtime drain timed out; rolling back active sessions.'),
            );
            await allSettled;
          }
        } else {
          await allSettled;
        }
      }

      let checkpointError = null;
      // Flush WAL cleanly on normal shutdown only while we still cleanly hold the lock.
      if (
        this.#checkpointOnClose &&
        !forceAbort &&
        !this.#forceAbortController.signal.aborted &&
        !this.#lockLostError &&
        this.#lock?.isHeld?.() &&
        lstatSafe(this.#databasePath)
      ) {
        let db = null;
        try {
          const opener = this.#openDatabase ?? ((target, opts) => new DatabaseSync(target, opts));
          db = opener(this.#databasePath, {
            readOnly: false,
            timeout: Math.min(this.#busyTimeoutMs, 1000),
            enableForeignKeyConstraints: true,
          });
          db.exec('PRAGMA wal_checkpoint(TRUNCATE);');
        } catch (err) {
          checkpointError = err;
        } finally {
          if (db?.isOpen) db.close();
        }
      }

      let releaseError = null;
      if (this.#ownsLock && this.#lock) {
        try {
          await this.#lock.release();
        } catch (err) {
          releaseError = err;
        }
      }

      this.#state = 'closed';

      // Normal completion path never swallows lock release failures or unexpected lock loss.
      if (releaseError) {
        throw releaseError;
      }
      if (!options.forceAbort && priorState !== 'failed' && this.#lockLostError) {
        throw this.#lockLostError;
      }
      if (!options.forceAbort && checkpointError) {
        throw checkpointError;
      }
    })();

    return this.#closePromise;
  }

  async #acquireExplicitSession(mode, callerSignal) {
    const id = ++this.#nextOpId;
    const opController = new AbortController();
    const unlinkAbort = this.#linkAbortSignals(opController, callerSignal);

    let settleReady;
    let rejectReady;
    const readyPromise = new Promise((resolve, reject) => {
      settleReady = resolve;
      rejectReady = reject;
    });

    let settleSession;
    let rejectSession;
    const sessionPromise = new Promise((resolve, reject) => {
      settleSession = resolve;
      rejectSession = reject;
    });

    let settledCompletion = false;
    let activeDb = null;

    const assertActive = () => {
      this.#assertInFlightContinue(opController.signal);
      if (settledCompletion) {
        throw new TenantRuntimeError(409, 'INVALID_TRANSITION', 'Storage session has already completed.');
      }
    };

    const failOnAbort = () => {
      if (!settledCompletion) {
        settledCompletion = true;
        rejectSession(createAbortError(opController.signal.reason, 'Storage session aborted.'));
      }
    };
    opController.signal.addEventListener('abort', failOnAbort, { once: true });

    const run = mode === 'write'
      ? (cb) => this.#sessions.withWrite(cb)
      : (cb) => this.#sessions.withRead(cb);

    const txPromise = run(async (db) => {
      try {
        assertActive();
      } catch (err) {
        settledCompletion = true;
        rejectReady(err);
        throw err;
      }

      activeDb = db;
      let commitPending = false;
      const handle = {
        mode,
        db,
        signal: opController.signal,
        isActive: () => !settledCompletion && db.isOpen,
        assertWritable: assertActive,
        assertReadable: assertActive,
        commit: async () => {
          if (commitPending) return txPromise;
          assertActive();
          commitPending = true;
          settledCompletion = true;
          settleSession();
          return txPromise;
        },
        rollback: async () => {
          if (settledCompletion) return txPromise.catch((err) => {
            if (err !== INTERNAL_ROLLBACK_SIGNAL) throw err;
          });
          settledCompletion = true;
          rejectSession(INTERNAL_ROLLBACK_SIGNAL);
          return txPromise;
        },
        close: async () => {
          if (settledCompletion) return txPromise.catch((err) => {
            if (err !== INTERNAL_ROLLBACK_SIGNAL) throw err;
          });
          settledCompletion = true;
          rejectSession(INTERNAL_ROLLBACK_SIGNAL);
          return txPromise;
        },
        [Symbol.asyncDispose]: async () => handle.close(),
      };

      settleReady(handle);
      await sessionPromise;
      // Re-verify OS lock & abort state right BEFORE SqliteSessionManager executes COMMIT.
      this.#assertInFlightContinue(opController.signal);
    }).catch((error) => {
      if (!settledCompletion) {
        settledCompletion = true;
        rejectReady(error);
      }
      if (error === INTERNAL_ROLLBACK_SIGNAL) {
        return undefined;
      }
      throw error;
    }).finally(() => {
      activeDb = null;
      opController.signal.removeEventListener('abort', failOnAbort);
      unlinkAbort();
      this.#inFlight.delete(id);
    });

    // Attach catch so force-aborting an unawaited rollback does not emit unhandled rejection.
    txPromise.catch(() => {});
    this.#inFlight.set(id, { kind: mode, promise: txPromise, controller: opController });

    return readyPromise;
  }

  #linkAbortSignals(targetController, callerSignal) {
    const cleanups = [];
    const bind = (source) => {
      if (!source) return;
      if (source.aborted) {
        targetController.abort(source.reason);
        return;
      }
      const onAbort = () => targetController.abort(source.reason);
      source.addEventListener('abort', onAbort, { once: true });
      cleanups.push(() => source.removeEventListener('abort', onAbort));
    };

    bind(this.#forceAbortController.signal);
    bind(this.#lock?.signal ?? null);
    bind(callerSignal);

    return () => {
      for (const cleanup of cleanups) {
        cleanup();
      }
    };
  }

  async #runGuardedOperation(kind, callerSignal, runner) {
    const id = ++this.#nextOpId;
    const opController = new AbortController();
    const unlink = this.#linkAbortSignals(opController, callerSignal);

    const promise = (async () => {
      this.#assertInFlightContinue(opController.signal);
      return await runner(opController.signal);
    })().finally(() => {
      unlink();
      this.#inFlight.delete(id);
    });

    this.#inFlight.set(id, { kind, promise, controller: opController });
    return promise;
  }
}
