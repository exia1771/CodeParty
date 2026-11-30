import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { DatabaseSync, backup } from 'node:sqlite';
import { MIGRATION_ERROR_CODES, MigrationError } from './errors.mjs';
import {
  getAppliedMigrations,
  getMigrationPlan,
  initializeStorageDatabase,
  listUserTables,
} from './migrator.mjs';

function assertFilePath(filePath, label) {
  if (typeof filePath !== 'string' || filePath.trim().length === 0) {
    throw new Error(`${label} must be a non-empty file path.`);
  }
  if (filePath.trim() === ':memory:' || filePath.trim().startsWith('file:')) {
    throw new Error(`${label} must be a local filesystem path, got "${filePath}".`);
  }
  return path.resolve(filePath);
}

function openConnection(databasePath, { readOnly, busyTimeoutMs = 5000 }) {
  const db = new DatabaseSync(databasePath, {
    readOnly,
    timeout: busyTimeoutMs,
    enableForeignKeyConstraints: true,
  });
  db.exec(`PRAGMA busy_timeout = ${Math.trunc(busyTimeoutMs)};`);
  db.exec('PRAGMA foreign_keys = ON;');
  return db;
}

function unlinkSidecars(databasePath) {
  for (const suffix of ['-wal', '-shm']) {
    const sidecar = `${databasePath}${suffix}`;
    if (fs.existsSync(sidecar)) {
      fs.unlinkSync(sidecar);
    }
  }
}

/**
 * Create a consistent online backup copy of a SQLite database using `node:sqlite`'s `backup()`
 * and atomic temp-file rename.
 *
 * @param {string} sourcePath
 * @param {string} destinationPath
 * @param {{ busyTimeoutMs?: number }} [options]
 * @returns {Promise<{ sourcePath: string, destinationPath: string, totalPages: number }>}
 */
export async function createDatabaseBackup(sourcePath, destinationPath, options = {}) {
  const resolvedSource = assertFilePath(sourcePath, 'sourcePath');
  const resolvedDest = assertFilePath(destinationPath, 'destinationPath');
  const busyTimeoutMs = options.busyTimeoutMs ?? 5000;

  if (!fs.existsSync(resolvedSource)) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.BackupNotFound,
      `Source database file does not exist: ${resolvedSource}`,
      { details: { sourcePath: resolvedSource } },
    );
  }

  fs.mkdirSync(path.dirname(resolvedDest), { recursive: true });
  const tempPath = `${resolvedDest}.${crypto.randomBytes(8).toString('hex')}.tmp`;

  const source = openConnection(resolvedSource, { readOnly: true, busyTimeoutMs });
  try {
    const totalPages = await backup(source, tempPath);
    fs.renameSync(tempPath, resolvedDest);
    return {
      sourcePath: resolvedSource,
      destinationPath: resolvedDest,
      totalPages,
    };
  } finally {
    source.close();
    if (fs.existsSync(tempPath)) {
      try {
        fs.unlinkSync(tempPath);
      } catch {
        // Best-effort cleanup of incomplete temp backup.
      }
    }
  }
}

/**
 * Verify that a SQLite backup file passes `PRAGMA integrity_check` and inspect its migration state.
 *
 * @param {string} backupPath
 * @param {{ busyTimeoutMs?: number }} [options]
 * @returns {{ ok: boolean, integrity: string, appliedCount: number, tablesCount: number }}
 */
export function verifyDatabaseBackup(backupPath, options = {}) {
  const resolvedBackup = assertFilePath(backupPath, 'backupPath');
  const busyTimeoutMs = options.busyTimeoutMs ?? 5000;

  if (!fs.existsSync(resolvedBackup)) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.BackupNotFound,
      `Backup database file does not exist: ${resolvedBackup}`,
      { details: { backupPath: resolvedBackup } },
    );
  }

  const db = openConnection(resolvedBackup, { readOnly: true, busyTimeoutMs });
  try {
    const integrityRow = db.prepare('PRAGMA integrity_check;').get();
    const integrity = String(integrityRow?.integrity_check ?? '');
    if (integrity.toLowerCase() !== 'ok') {
      throw new MigrationError(
        MIGRATION_ERROR_CODES.BackupCorrupted,
        `Backup database failed integrity_check: ${integrity}`,
        { details: { backupPath: resolvedBackup, integrity } },
      );
    }

    const { applied } = getAppliedMigrations(db);
    const tables = listUserTables(db);
    return {
      ok: true,
      integrity,
      appliedCount: applied.length,
      tablesCount: tables.length,
    };
  } catch (error) {
    if (error instanceof MigrationError) throw error;
    throw new MigrationError(
      MIGRATION_ERROR_CODES.BackupCorrupted,
      `Failed to inspect backup database: ${error instanceof Error ? error.message : String(error)}`,
      { cause: error, details: { backupPath: resolvedBackup } },
    );
  } finally {
    db.close();
  }
}

/**
 * Restore a verified SQLite backup copy back over `targetPath` safely (including WAL sidecars).
 *
 * @param {string} backupPath
 * @param {string} targetPath
 * @param {{ busyTimeoutMs?: number }} [options]
 * @returns {Promise<{ backupPath: string, targetPath: string, totalPages: number }>}
 */
export async function restoreDatabaseBackup(backupPath, targetPath, options = {}) {
  const resolvedBackup = assertFilePath(backupPath, 'backupPath');
  const resolvedTarget = assertFilePath(targetPath, 'targetPath');
  const busyTimeoutMs = options.busyTimeoutMs ?? 5000;

  verifyDatabaseBackup(resolvedBackup, { busyTimeoutMs });
  fs.mkdirSync(path.dirname(resolvedTarget), { recursive: true });

  const source = openConnection(resolvedBackup, { readOnly: true, busyTimeoutMs });
  try {
    try {
      const totalPages = await backup(source, resolvedTarget);
      return { backupPath: resolvedBackup, targetPath: resolvedTarget, totalPages };
    } catch {
      // If the existing target is unreadable/corrupted on disk, remove target + sidecars and retry cleanly.
      if (fs.existsSync(resolvedTarget)) {
        fs.unlinkSync(resolvedTarget);
      }
      unlinkSidecars(resolvedTarget);
      const totalPages = await backup(source, resolvedTarget);
      return { backupPath: resolvedBackup, targetPath: resolvedTarget, totalPages };
    }
  } finally {
    source.close();
  }
}

function buildDefaultBackupPath(databasePath) {
  const stamp = new Date().toISOString().replace(/[:.]/g, '-');
  const suffix = crypto.randomBytes(4).toString('hex');
  return `${databasePath}.pre-upgrade-${stamp}-${suffix}.bak`;
}

/**
 * File-level initialization and upgrade entrypoint matching `StorageInitializer.InitializeCoreAsync`,
 * with optional pre-upgrade fallback backup copy and automatic rollback on upgrade failure.
 *
 * @param {string} databasePath
 * @param {{
 *   busyTimeoutMs?: number,
 *   targetMigrationId?: string | null,
 *   productVersion?: string,
 *   verifyForeignKeys?: boolean,
 *   now?: Date,
 *   backupBeforeUpgrade?: boolean,
 *   backupPath?: string | null,
 *   alwaysBackup?: boolean,
 *   rollbackOnFailure?: boolean,
 * }} [options]
 */
export async function initializeStorageFile(databasePath, options = {}) {
  const resolvedDbPath = assertFilePath(databasePath, 'databasePath');
  const busyTimeoutMs = options.busyTimeoutMs ?? 5000;
  const rollbackOnFailure = options.rollbackOnFailure ?? true;
  const shouldBackup = Boolean(options.backupBeforeUpgrade || options.backupPath);

  fs.mkdirSync(path.dirname(resolvedDbPath), { recursive: true });

  let createdBackupPath = null;
  if (shouldBackup && fs.existsSync(resolvedDbPath)) {
    const inspectDb = openConnection(resolvedDbPath, { readOnly: true, busyTimeoutMs });
    let pendingCount = 0;
    try {
      const plan = getMigrationPlan(inspectDb, { targetMigrationId: options.targetMigrationId });
      pendingCount = plan.pending.length;
    } finally {
      inspectDb.close();
    }

    if (options.alwaysBackup || pendingCount > 0) {
      const targetBackupPath = options.backupPath
        ? assertFilePath(options.backupPath, 'backupPath')
        : buildDefaultBackupPath(resolvedDbPath);
      await createDatabaseBackup(resolvedDbPath, targetBackupPath, { busyTimeoutMs });
      createdBackupPath = targetBackupPath;
    }
  }

  const db = openConnection(resolvedDbPath, { readOnly: false, busyTimeoutMs });
  let closed = false;
  try {
    db.exec('PRAGMA journal_mode = WAL;');
    db.exec('PRAGMA synchronous = NORMAL;');
    const result = initializeStorageDatabase(db, options);
    return {
      databasePath: resolvedDbPath,
      ...result,
      backupPath: createdBackupPath,
    };
  } catch (error) {
    db.close();
    closed = true;

    if (createdBackupPath && rollbackOnFailure) {
      await restoreDatabaseBackup(createdBackupPath, resolvedDbPath, { busyTimeoutMs });
      if (error && typeof error === 'object') {
        error.restoredFromBackup = true;
        error.backupPath = createdBackupPath;
      }
    }
    throw error;
  } finally {
    if (!closed) {
      db.close();
    }
  }
}
