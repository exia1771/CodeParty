import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { DatabaseSync, backup } from 'node:sqlite';
import { BUSINESS_ERROR_CODES, BusinessError } from '../contracts/errors.mjs';

const SQLITE_BUSY = 5;
const SQLITE_LOCKED = 6;

/**
 * Extract SQLite primary result code from a `node:sqlite` error (`errcode & 0xff`).
 * @param {unknown} error
 * @returns {number | null}
 */
export function getSqlitePrimaryErrorCode(error) {
  if (!error || typeof error !== 'object') return null;
  const candidate = /** @type {{ errcode?: unknown }} */ (error).errcode;
  if (typeof candidate !== 'number') return null;
  return candidate & 0xff;
}

/**
 * Determine whether an error represents `SQLITE_BUSY` (5) or `SQLITE_LOCKED` (6).
 * @param {unknown} error
 * @returns {boolean}
 */
export function isSqliteBusyError(error) {
  const code = getSqlitePrimaryErrorCode(error);
  return code === SQLITE_BUSY || code === SQLITE_LOCKED;
}

function mapBusyError(error) {
  if (isSqliteBusyError(error)) {
    return new BusinessError(
      BUSINESS_ERROR_CODES.StorageBusy,
      'The local database is busy; retry shortly.',
      { retryable: true, cause: error },
    );
  }
  return error;
}

function defaultOpenDatabase(databasePath, options) {
  return new DatabaseSync(databasePath, options);
}

/**
 * Safe session cleanup matching C# `SqliteDataSessionFactory.CleanupFailedBeginAsync` &
 * `EfDataSession.DisposeAsync`: roll back any active transaction (ignoring cleanup faults so
 * primary errors are preserved), close the handle safely, and ALWAYS release the FIFO write gate
 * in an outer `finally` block.
 * @param {DatabaseSync | null} db
 * @param {(() => void) | null} releaseGate
 */
function cleanupSession(db, releaseGate) {
  try {
    if (db) {
      try {
        if (db.isTransaction) {
          db.exec('ROLLBACK;');
        }
      } catch {
        // Ignore rollback failure during error/teardown cleanup.
      }
      try {
        if (db.isOpen) {
          db.close();
        }
      } catch {
        // Ignore close failure so the write gate is still released cleanly.
      }
    }
  } finally {
    releaseGate?.();
  }
}

/**
 * Node 24 `node:sqlite` session manager matching `SqliteDataSessionFactory` & `StorageInitializer`:
 * - Initializes WAL + synchronous=NORMAL once on startup
 * - Enforces foreign_keys=ON + busy_timeout=5000 per opened database handle
 * - Serializes in-process write transactions in FIFO order via `BEGIN IMMEDIATE`
 * - Uses independent read-only snapshots (`BEGIN DEFERRED`) that do not wait on writers in WAL
 * - Guarantees gate release and connection cleanup across ALL open/begin/run/commit/close failure paths
 */
export class SqliteSessionManager {
  #databasePath;
  #busyTimeoutMs;
  #openDatabase;
  #initialized = false;
  #writeQueueTail = Promise.resolve();

  /**
   * @param {string} databasePath
   * @param {{
   *   busyTimeoutMs?: number,
   *   openDatabase?: (databasePath: string, options: object) => DatabaseSync,
   * }} [options]
   */
  constructor(databasePath, options = {}) {
    if (typeof databasePath !== 'string' || databasePath.trim().length === 0) {
      throw new Error('A SQLite database path is required.');
    }
    this.#databasePath = path.resolve(databasePath);
    this.#busyTimeoutMs = options.busyTimeoutMs ?? 5000;
    this.#openDatabase = options.openDatabase ?? defaultOpenDatabase;
  }

  get databasePath() {
    return this.#databasePath;
  }

  get isInitialized() {
    return this.#initialized;
  }

  /**
   * Ensure directory exists and configure WAL journal mode + NORMAL synchronous pragma.
   */
  ensureInitialized() {
    if (this.#initialized) return;
    fs.mkdirSync(path.dirname(this.#databasePath), { recursive: true });
    let db = null;
    try {
      db = this.#openConnection(false);
      db.exec('PRAGMA journal_mode = WAL;');
      db.exec('PRAGMA synchronous = NORMAL;');
      this.#initialized = true;
    } catch (error) {
      throw mapBusyError(error);
    } finally {
      cleanupSession(db, null);
    }
  }

  /**
   * Run a read-only unit of work inside a `BEGIN DEFERRED` transaction.
   * @template T
   * @param {(db: DatabaseSync) => T | Promise<T>} fn
   * @returns {Promise<T>}
   */
  async withRead(fn) {
    this.ensureInitialized();
    let db = null;
    try {
      db = this.#openConnection(true);
      db.exec('BEGIN DEFERRED;');
      const result = await fn(db);
      if (db.isTransaction) {
        db.exec('COMMIT;');
      }
      return result;
    } catch (error) {
      throw mapBusyError(error);
    } finally {
      cleanupSession(db, null);
    }
  }

  /**
   * Run a serialized write unit of work inside a FIFO-queued `BEGIN IMMEDIATE` transaction.
   * Mirrors `SqliteDataSessionFactory.BeginWriteAsync` + `CleanupFailedBeginAsync`: once this call
   * acquires the write gate, all subsequent initialization, connection open, pragma setup,
   * transaction begin/commit, rollback, and close failures still release the gate safely.
   * @template T
   * @param {(db: DatabaseSync) => T | Promise<T>} fn
   * @returns {Promise<T>}
   */
  async withWrite(fn) {
    let releaseGate;
    const gateAcquired = new Promise((resolve) => {
      releaseGate = resolve;
    });
    const prior = this.#writeQueueTail;
    this.#writeQueueTail = gateAcquired;
    await prior;

    let released = false;
    const releaseOnce = () => {
      if (!released) {
        released = true;
        releaseGate();
      }
    };

    let db = null;
    try {
      this.ensureInitialized();
      db = this.#openConnection(false);
      db.exec('BEGIN IMMEDIATE;');
      const result = await fn(db);
      db.exec('COMMIT;');
      return result;
    } catch (error) {
      throw mapBusyError(error);
    } finally {
      cleanupSession(db, releaseOnce);
    }
  }

  /**
   * Online SQLite backup using `node:sqlite` `backup()` + atomic temp file move,
   * matching `Maintenance.Backup`.
   * @param {string} destinationPath
   * @returns {Promise<number>}
   */
  async backupTo(destinationPath) {
    if (!fs.existsSync(this.#databasePath)) {
      throw new BusinessError(BUSINESS_ERROR_CODES.NotFound, 'Source database file does not exist.');
    }
    const resolvedDest = path.resolve(destinationPath);
    fs.mkdirSync(path.dirname(resolvedDest), { recursive: true });
    const tempPath = `${resolvedDest}.${crypto.randomBytes(8).toString('hex')}.tmp`;

    let source = null;
    try {
      source = this.#openConnection(true);
      const totalPages = await backup(source, tempPath);
      fs.renameSync(tempPath, resolvedDest);
      return totalPages;
    } catch (error) {
      throw mapBusyError(error);
    } finally {
      cleanupSession(source, null);
      if (fs.existsSync(tempPath)) {
        try {
          fs.unlinkSync(tempPath);
        } catch {
          // Best-effort cleanup of temp backup file.
        }
      }
    }
  }

  #openConnection(readOnly) {
    let db = null;
    try {
      db = this.#openDatabase(this.#databasePath, {
        readOnly,
        timeout: this.#busyTimeoutMs,
        enableForeignKeyConstraints: true,
      });
      db.exec(`PRAGMA busy_timeout = ${Math.trunc(this.#busyTimeoutMs)};`);
      db.exec('PRAGMA foreign_keys = ON;');
      const ready = db;
      db = null;
      return ready;
    } catch (error) {
      cleanupSession(db, null);
      throw mapBusyError(error);
    }
  }
}
