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

const SIDECAR_SUFFIXES = Object.freeze(['-wal', '-shm', '-journal']);
const SQLITE_BUSY = 5;
const SQLITE_LOCKED = 6;
const SQLITE_NOTADB = 26;

function getSqlitePrimaryErrorCode(error) {
  if (!error || typeof error !== 'object') return null;
  const candidate = /** @type {{ errcode?: unknown }} */ (error).errcode;
  if (typeof candidate !== 'number') return null;
  return candidate & 0xff;
}

function isBusyOrLockedError(error) {
  const code = getSqlitePrimaryErrorCode(error);
  return code === SQLITE_BUSY || code === SQLITE_LOCKED;
}

function assertFilePath(filePath, label) {
  if (typeof filePath !== 'string' || filePath.trim().length === 0) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${label} must be a non-empty file path.`,
      { details: { label } },
    );
  }
  if (filePath.includes('\0')) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${label} must not contain null bytes.`,
      { details: { label } },
    );
  }
  const trimmed = filePath.trim();
  if (trimmed === ':memory:' || trimmed.startsWith('file:')) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${label} must be a local filesystem path, got "${filePath}".`,
      { details: { label, filePath } },
    );
  }
  return path.resolve(trimmed);
}

function lstatSafe(filePath) {
  try {
    return fs.lstatSync(filePath);
  } catch (error) {
    if (error && typeof error === 'object' && error.code === 'ENOENT') {
      return null;
    }
    throw error;
  }
}

function hasSidecarSuffix(filePath) {
  const lower = filePath.toLowerCase();
  return SIDECAR_SUFFIXES.some((suffix) => lower.endsWith(suffix));
}

function assertValidRegularFileTarget(resolvedPath, label, { mustExist = false } = {}) {
  if (hasSidecarSuffix(resolvedPath)) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${label} cannot target a SQLite sidecar file (-wal/-shm/-journal): ${resolvedPath}`,
      { details: { label, path: resolvedPath } },
    );
  }

  const stat = lstatSafe(resolvedPath);
  if (!stat) {
    if (mustExist) {
      throw new MigrationError(
        MIGRATION_ERROR_CODES.BackupNotFound,
        `${label} does not exist: ${resolvedPath}`,
        { details: { label, path: resolvedPath } },
      );
    }
    const parentStat = lstatSafe(path.dirname(resolvedPath));
    if (parentStat) {
      if (parentStat.isSymbolicLink() || !parentStat.isDirectory()) {
        throw new MigrationError(
          MIGRATION_ERROR_CODES.InvalidBackupPath,
          `Parent of ${label} is not a regular directory: ${path.dirname(resolvedPath)}`,
          { details: { label, path: resolvedPath } },
        );
      }
    }
    return;
  }

  if (stat.isSymbolicLink()) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${label} must not be a symbolic link: ${resolvedPath}`,
      { details: { label, path: resolvedPath } },
    );
  }
  if (!stat.isFile()) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${label} must be a regular file, not a directory or special file: ${resolvedPath}`,
      { details: { label, path: resolvedPath } },
    );
  }
}

function assertDistinctDatabasePaths(pathA, pathB, labelA, labelB) {
  if (pathA === pathB) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${labelA} and ${labelB} must refer to distinct files: ${pathA}`,
      { details: { [labelA]: pathA, [labelB]: pathB } },
    );
  }

  // Reject targets pointing to any sidecar of the other path as well.
  for (const suffix of SIDECAR_SUFFIXES) {
    if (pathA === `${pathB}${suffix}` || pathB === `${pathA}${suffix}`) {
      throw new MigrationError(
        MIGRATION_ERROR_CODES.InvalidBackupPath,
        `${labelA} and ${labelB} conflict across SQLite sidecar paths.`,
        { details: { [labelA]: pathA, [labelB]: pathB } },
      );
    }
  }

  const statA = lstatSafe(pathA);
  const statB = lstatSafe(pathB);
  if (statA && statB) {
    const sameInode = statA.ino !== 0 && statA.dev === statB.dev && statA.ino === statB.ino;
    const sameRealPath = fs.realpathSync(pathA) === fs.realpathSync(pathB);
    if (sameInode || sameRealPath) {
      throw new MigrationError(
        MIGRATION_ERROR_CODES.InvalidBackupPath,
        `${labelA} and ${labelB} resolve to the same underlying file.`,
        { details: { [labelA]: pathA, [labelB]: pathB } },
      );
    }
  }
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

function cleanupUnlinkedTemp(filePath) {
  if (!filePath) return;
  for (const candidate of [filePath, `${filePath}-wal`, `${filePath}-shm`, `${filePath}-journal`]) {
    try {
      if (lstatSafe(candidate)) {
        fs.unlinkSync(candidate);
      }
    } catch {
      // Best-effort cleanup of temp staging files only (never touches real DB/backup files).
    }
  }
}

function rollbackMovedPairs(movedPairs) {
  for (let i = movedPairs.length - 1; i >= 0; i -= 1) {
    const [originalPath, stagedPath] = movedPairs[i];
    if (lstatSafe(stagedPath) && !lstatSafe(originalPath)) {
      fs.renameSync(stagedPath, originalPath);
    }
  }
}

function assertOperationNotAborted(signal, operation) {
  if (!signal?.aborted) return;
  if (signal.reason instanceof Error) {
    throw signal.reason;
  }
  throw new MigrationError(
    MIGRATION_ERROR_CODES.RestoreFailed,
    `${operation} aborted before commit.`,
    { details: { operation, reason: signal.reason ?? null } },
  );
}

/**
 * Create a consistent online backup copy of a SQLite database using `node:sqlite`'s `backup()`,
 * verifying the resulting backup file before atomically renaming it into place.
 *
 * @param {string} sourcePath
 * @param {string} destinationPath
 * @param {{
 *   busyTimeoutMs?: number,
 *   signal?: AbortSignal | null,
 *   beforeCommit?: (ctx: { sourcePath: string, destinationPath: string, stagedPath: string, totalPages: number }) => Promise<void> | void,
 * }} [options]
 * @returns {Promise<{ sourcePath: string, destinationPath: string, totalPages: number }>}
 */
export async function createDatabaseBackup(sourcePath, destinationPath, options = {}) {
  const resolvedSource = assertFilePath(sourcePath, 'sourcePath');
  const resolvedDest = assertFilePath(destinationPath, 'destinationPath');
  const busyTimeoutMs = options.busyTimeoutMs ?? 5000;

  assertOperationNotAborted(options.signal, 'Database backup');
  assertValidRegularFileTarget(resolvedSource, 'sourcePath', { mustExist: true });
  assertValidRegularFileTarget(resolvedDest, 'destinationPath', { mustExist: false });
  assertDistinctDatabasePaths(resolvedSource, resolvedDest, 'sourcePath', 'destinationPath');

  fs.mkdirSync(path.dirname(resolvedDest), { recursive: true });
  const tempPath = `${resolvedDest}.backup-${crypto.randomBytes(8).toString('hex')}.tmp`;

  const source = openConnection(resolvedSource, { readOnly: true, busyTimeoutMs });
  try {
    const totalPages = await backup(source, tempPath);
    verifyDatabaseBackup(tempPath, { busyTimeoutMs });
    assertOperationNotAborted(options.signal, 'Database backup');
    if (typeof options.beforeCommit === 'function') {
      await options.beforeCommit({
        sourcePath: resolvedSource,
        destinationPath: resolvedDest,
        stagedPath: tempPath,
        totalPages,
      });
    }
    assertOperationNotAborted(options.signal, 'Database backup');
    fs.renameSync(tempPath, resolvedDest);
    return {
      sourcePath: resolvedSource,
      destinationPath: resolvedDest,
      totalPages,
    };
  } finally {
    source.close();
    cleanupUnlinkedTemp(tempPath);
  }
}

/**
 * Verify that a SQLite backup file exists as a regular file, passes `PRAGMA integrity_check`,
 * and inspect its migration state.
 *
 * @param {string} backupPath
 * @param {{ busyTimeoutMs?: number }} [options]
 * @returns {{ ok: boolean, integrity: string, appliedCount: number, tablesCount: number }}
 */
export function verifyDatabaseBackup(backupPath, options = {}) {
  const resolvedBackup = assertFilePath(backupPath, 'backupPath');
  const busyTimeoutMs = options.busyTimeoutMs ?? 5000;

  assertValidRegularFileTarget(resolvedBackup, 'backupPath', { mustExist: true });

  let db;
  try {
    db = openConnection(resolvedBackup, { readOnly: true, busyTimeoutMs });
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
    if (db) {
      db.close();
    }
  }
}

function assertExclusiveTargetOffline(resolvedTarget, exclusiveLockTimeoutMs) {
  const parentDir = path.dirname(resolvedTarget);
  try {
    fs.accessSync(parentDir, fs.constants.W_OK | fs.constants.X_OK);
  } catch (error) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.RestoreFailed,
      `Target directory is not writable for restore: ${parentDir}`,
      { cause: error, details: { targetPath: resolvedTarget, parentDir } },
    );
  }

  if (!lstatSafe(resolvedTarget)) {
    return;
  }

  for (const candidate of [resolvedTarget, ...SIDECAR_SUFFIXES.map((s) => `${resolvedTarget}${s}`)]) {
    if (!lstatSafe(candidate)) continue;
    try {
      fs.accessSync(candidate, fs.constants.W_OK);
    } catch (error) {
      throw new MigrationError(
        MIGRATION_ERROR_CODES.RestoreFailed,
        `Restore target or sidecar is not writable: ${candidate}`,
        { cause: error, details: { targetPath: resolvedTarget, readOnlyPath: candidate } },
      );
    }
  }

  let probeDb;
  try {
    probeDb = openConnection(resolvedTarget, { readOnly: false, busyTimeoutMs: exclusiveLockTimeoutMs });
    // Exclusive locking mode checks WAL read-marks too, catching active readers as well as writers.
    probeDb.exec('PRAGMA locking_mode = EXCLUSIVE;');
    probeDb.exec('BEGIN EXCLUSIVE;');
    probeDb.exec('ROLLBACK;');
  } catch (error) {
    const sqliteCode = getSqlitePrimaryErrorCode(error);
    if (isBusyOrLockedError(error)) {
      throw new MigrationError(
        MIGRATION_ERROR_CODES.RestoreTargetBusy,
        `Restore requires exclusive offline access; target database is currently locked or in use: ${resolvedTarget}`,
        { cause: error, details: { targetPath: resolvedTarget, sqliteCode } },
      );
    }
    // Allow staged replacement of an unreadable/corrupted non-SQLite target file when not locked;
    // any other I/O/permission error must abort non-destructively before touching files.
    if (sqliteCode !== SQLITE_NOTADB) {
      throw new MigrationError(
        MIGRATION_ERROR_CODES.RestoreFailed,
        `Cannot acquire exclusive access to restore target: ${error instanceof Error ? error.message : String(error)}`,
        { cause: error, details: { targetPath: resolvedTarget, sqliteCode } },
      );
    }
  } finally {
    if (probeDb) {
      try {
        if (probeDb.isTransaction) {
          probeDb.exec('ROLLBACK;');
        }
      } catch {
        // Ignore rollback cleanup failure on probe handle.
      }
      probeDb.close();
    }
  }
}

/**
 * Restore a verified SQLite backup copy to `targetPath` using non-destructive staged replacement.
 *
 * **Operational requirement (enforced by tenant lifecycle integration):**
 * Restoration explicitly requires the target database to be offline/stopped with exclusive access
 * (no active tenant worker or concurrent readers/writers). The pre-flight probe inside this function
 * (`assertExclusiveTargetOffline`) is only an early safety guard to catch active handles before staging;
 * it does NOT hold an exclusive lock across the filesystem swap, so tenant-lifecycle shutdown remains
 * mandatory. On any failure, the original target database, its WAL/SHM sidecar files, and the original
 * backup file remain intact, and the primary failure is preserved.
 *
 * Stages:
 * 1. Validate both paths (regular files, distinct targets, no sidecars/symlinks/directories) and verify backup integrity.
 * 2. Probe exclusive offline access (`BEGIN EXCLUSIVE`) on existing target without modifying files.
 * 3. Materialize and verify a standalone staged file (`backup()` -> temp file -> `PRAGMA integrity_check`).
 * 4. Move existing target + sidecars into a reversible rollback stage, swap the verified staged file into place,
 *    verify the restored target, and only then clean up the rollback stage (or restore the rollback stage on failure).
 *
 * @param {string} backupPath
 * @param {string} targetPath
 * @param {{
 *   busyTimeoutMs?: number,
 *   exclusiveLockTimeoutMs?: number,
 *   signal?: AbortSignal | null,
 *   beforeSwap?: (ctx: { backupPath: string, targetPath: string, stagedPath: string, totalPages: number }) => Promise<void> | void,
 * }} [options]
 * @returns {Promise<{ backupPath: string, targetPath: string, totalPages: number }>}
 */
export async function restoreDatabaseBackup(backupPath, targetPath, options = {}) {
  const resolvedBackup = assertFilePath(backupPath, 'backupPath');
  const resolvedTarget = assertFilePath(targetPath, 'targetPath');
  const busyTimeoutMs = options.busyTimeoutMs ?? 5000;
  const exclusiveLockTimeoutMs = options.exclusiveLockTimeoutMs ?? 0;

  // Stage 1: Validate paths and verify backup before touching any target files.
  assertOperationNotAborted(options.signal, 'Database restore');
  assertValidRegularFileTarget(resolvedBackup, 'backupPath', { mustExist: true });
  assertValidRegularFileTarget(resolvedTarget, 'targetPath', { mustExist: false });
  assertDistinctDatabasePaths(resolvedBackup, resolvedTarget, 'backupPath', 'targetPath');
  verifyDatabaseBackup(resolvedBackup, { busyTimeoutMs });

  fs.mkdirSync(path.dirname(resolvedTarget), { recursive: true });

  // Stage 2: Refuse restore if target is currently locked / active.
  assertOperationNotAborted(options.signal, 'Database restore');
  assertExclusiveTargetOffline(resolvedTarget, exclusiveLockTimeoutMs);

  // Stage 3: Materialize and verify a standalone staged database from the backup.
  const token = crypto.randomBytes(8).toString('hex');
  const stagedPath = `${resolvedTarget}.restore-${token}.tmp`;
  const rollbackPrefix = `${resolvedTarget}.pre-restore-${token}.rollback`;

  let totalPages = 0;
  const source = openConnection(resolvedBackup, { readOnly: true, busyTimeoutMs });
  try {
    totalPages = await backup(source, stagedPath);
  } catch (error) {
    cleanupUnlinkedTemp(stagedPath);
    throw new MigrationError(
      MIGRATION_ERROR_CODES.RestoreFailed,
      `Failed to materialize staged restore copy from backup: ${error instanceof Error ? error.message : String(error)}`,
      { cause: error, details: { backupPath: resolvedBackup, targetPath: resolvedTarget } },
    );
  } finally {
    source.close();
  }

  try {
    verifyDatabaseBackup(stagedPath, { busyTimeoutMs });
  } catch (error) {
    cleanupUnlinkedTemp(stagedPath);
    throw new MigrationError(
      MIGRATION_ERROR_CODES.RestoreFailed,
      `Staged restore copy failed integrity verification: ${error instanceof Error ? error.message : String(error)}`,
      { cause: error, details: { backupPath: resolvedBackup, targetPath: resolvedTarget } },
    );
  }

  // Re-verify caller lock/abort guard AFTER async staging and BEFORE touching target files.
  try {
    assertOperationNotAborted(options.signal, 'Database restore');
    if (typeof options.beforeSwap === 'function') {
      await options.beforeSwap({
        backupPath: resolvedBackup,
        targetPath: resolvedTarget,
        stagedPath,
        totalPages,
      });
    }
    assertOperationNotAborted(options.signal, 'Database restore');
  } catch (error) {
    cleanupUnlinkedTemp(stagedPath);
    throw error;
  }

  // Stage 4: Reversible swap — move existing target + sidecars to rollback staging rather than deleting them.
  const movedPairs = [];
  const candidateTargets = [resolvedTarget, ...SIDECAR_SUFFIXES.map((s) => `${resolvedTarget}${s}`)];
  let swapped = false;
  try {
    for (const originalPath of candidateTargets) {
      if (!lstatSafe(originalPath)) continue;
      const suffix = originalPath.slice(resolvedTarget.length);
      const rollbackPath = `${rollbackPrefix}${suffix}`;
      fs.renameSync(originalPath, rollbackPath);
      movedPairs.push([originalPath, rollbackPath]);
    }

    fs.renameSync(stagedPath, resolvedTarget);
    swapped = true;
    verifyDatabaseBackup(resolvedTarget, { busyTimeoutMs });
  } catch (error) {
    // Roll back: restore staged copy out of target if swap already landed, then restore original target + sidecars.
    try {
      if (swapped && lstatSafe(resolvedTarget)) {
        fs.renameSync(resolvedTarget, stagedPath);
      }
      rollbackMovedPairs(movedPairs);
    } catch (rollbackErr) {
      cleanupUnlinkedTemp(stagedPath);
      throw new MigrationError(
        MIGRATION_ERROR_CODES.RestoreFailed,
        `Restore failed and rollback of prior target encountered an error: ${error instanceof Error ? error.message : String(error)}`,
        {
          cause: error,
          rollbackError: rollbackErr,
          details: {
            backupPath: resolvedBackup,
            targetPath: resolvedTarget,
            rollbackPrefix,
          },
        },
      );
    }

    cleanupUnlinkedTemp(stagedPath);
    throw new MigrationError(
      MIGRATION_ERROR_CODES.RestoreFailed,
      `Failed to swap verified backup onto target database; original target preserved: ${error instanceof Error ? error.message : String(error)}`,
      {
        cause: error,
        details: { backupPath: resolvedBackup, targetPath: resolvedTarget },
      },
    );
  }

  // Final cleanup of the superseded pre-restore snapshot files only after verified swap succeeded.
  for (const [, rollbackPath] of movedPairs) {
    try {
      if (lstatSafe(rollbackPath)) {
        fs.unlinkSync(rollbackPath);
      }
    } catch {
      // Best-effort cleanup after confirmed restore; target is already verified.
    }
  }

  return { backupPath: resolvedBackup, targetPath: resolvedTarget, totalPages };
}

function buildDefaultBackupPath(databasePath) {
  const stamp = new Date().toISOString().replace(/[:.]/g, '-');
  const suffix = crypto.randomBytes(4).toString('hex');
  return `${databasePath}.pre-upgrade-${stamp}-${suffix}.bak`;
}

/**
 * File-level initialization and upgrade entrypoint matching `StorageInitializer.InitializeCoreAsync`,
 * with optional pre-upgrade fallback backup copy and non-destructive rollback on upgrade failure.
 *
 * @param {string} databasePath
 * @param {{
 *   busyTimeoutMs?: number,
 *   exclusiveLockTimeoutMs?: number,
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

  assertValidRegularFileTarget(resolvedDbPath, 'databasePath', { mustExist: false });

  let resolvedRequestedBackupPath = null;
  if (options.backupPath) {
    resolvedRequestedBackupPath = assertFilePath(options.backupPath, 'backupPath');
    assertValidRegularFileTarget(resolvedRequestedBackupPath, 'backupPath', { mustExist: false });
    assertDistinctDatabasePaths(resolvedDbPath, resolvedRequestedBackupPath, 'databasePath', 'backupPath');
  }

  fs.mkdirSync(path.dirname(resolvedDbPath), { recursive: true });

  let createdBackupPath = null;
  if (shouldBackup && fs.existsSync(resolvedDbPath)) {
    const inspectDb = openConnection(resolvedDbPath, { readOnly: true, busyTimeoutMs });
    let shouldCreateSnapshot = false;
    try {
      const plan = getMigrationPlan(inspectDb, { targetMigrationId: options.targetMigrationId });
      const executable =
        !plan.untrackedSchema &&
        !plan.discontinuousHistory &&
        plan.unknownApplied.length === 0 &&
        !plan.downgradeRequested;
      shouldCreateSnapshot = executable && (Boolean(options.alwaysBackup) || plan.pending.length > 0);
    } finally {
      inspectDb.close();
    }

    if (shouldCreateSnapshot) {
      const targetBackupPath = resolvedRequestedBackupPath ?? buildDefaultBackupPath(resolvedDbPath);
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
  } catch (primaryError) {
    db.close();
    closed = true;

    if (createdBackupPath && rollbackOnFailure) {
      try {
        await restoreDatabaseBackup(createdBackupPath, resolvedDbPath, {
          busyTimeoutMs,
          exclusiveLockTimeoutMs: options.exclusiveLockTimeoutMs ?? 0,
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
  } finally {
    if (!closed) {
      db.close();
    }
  }
}
