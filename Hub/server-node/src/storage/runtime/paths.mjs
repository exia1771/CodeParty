import fs from 'node:fs';
import path from 'node:path';
import { MIGRATION_ERROR_CODES, MigrationError } from '../migrations/errors.mjs';
import { TenantRuntimeError, normalizeGuidD } from '../../tenant/data-directory.mjs';

export const DEFAULT_DATABASE_FILE_NAME = 'harnesshub.db';
export const SIDECAR_SUFFIXES = Object.freeze(['-wal', '-shm', '-journal']);
export const PROTECTED_RUNTIME_FILES = Object.freeze([
  'server-instance.lock',
  'desktop-access-token',
  'tenants.json',
]);
export const PROTECTED_KEY_DIRECTORY_NAMES = Object.freeze([
  'harnesshub-decision-keys',
  'harnesshub-key-vault-keys',
]);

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

/**
 * Verify that no existing path component at or above `targetPath` is a symbolic link
 * and that the leaf itself (if it exists) is a regular file or directory as expected.
 * @param {string} targetPath
 * @param {'file' | 'directory' | 'any'} [expectedLeaf]
 */
export function assertNoSymlinkAncestors(targetPath, expectedLeaf = 'any') {
  const resolved = path.resolve(targetPath);
  const root = path.parse(resolved).root;

  let cursor = resolved;
  while (cursor && cursor !== root) {
    const st = lstatSafe(cursor);
    if (st) {
      if (st.isSymbolicLink()) {
        throw new MigrationError(
          MIGRATION_ERROR_CODES.InvalidBackupPath,
          `Path component must not be a symbolic link: ${cursor}`,
          { details: { path: resolved, symlinkPath: cursor } },
        );
      }
      if (cursor === resolved) {
        if (expectedLeaf === 'file' && !st.isFile()) {
          throw new MigrationError(
            MIGRATION_ERROR_CODES.InvalidBackupPath,
            `Path must refer to a regular file: ${resolved}`,
            { details: { path: resolved } },
          );
        }
        if (expectedLeaf === 'directory' && !st.isDirectory()) {
          throw new MigrationError(
            MIGRATION_ERROR_CODES.InvalidBackupPath,
            `Path must refer to a directory: ${resolved}`,
            { details: { path: resolved } },
          );
        }
      } else if (!st.isDirectory()) {
        throw new MigrationError(
          MIGRATION_ERROR_CODES.InvalidBackupPath,
          `Ancestor path component is not a directory: ${cursor}`,
          { details: { path: resolved, ancestor: cursor } },
        );
      }
    }
    const parent = path.dirname(cursor);
    if (parent === cursor) break;
    cursor = parent;
  }
}

/**
 * Determine whether `candidatePath` resides inside (or equals) `directoryPath`.
 * @param {string} candidatePath
 * @param {string} directoryPath
 * @param {NodeJS.Platform} [platform]
 * @returns {boolean}
 */
export function isPathInsideDirectory(candidatePath, directoryPath, platform = process.platform) {
  const normCandidate = path.resolve(candidatePath).replace(/[\\/]+$/, '');
  const normDir = path.resolve(directoryPath).replace(/[\\/]+$/, '');
  const a = platform === 'win32' ? normCandidate.toLowerCase() : normCandidate;
  const b = platform === 'win32' ? normDir.toLowerCase() : normDir;
  return a === b || a.startsWith(b + path.sep);
}

/**
 * Normalize and validate a local file path candidate without touching disk state.
 * @param {unknown} rawPath
 * @param {string} label
 * @returns {string}
 */
export function normalizeLocalFilePath(rawPath, label) {
  if (typeof rawPath !== 'string' || rawPath.trim().length === 0) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${label} must be a non-empty local file path.`,
      { details: { label } },
    );
  }
  if (rawPath.includes('\0')) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${label} must not contain null bytes.`,
      { details: { label } },
    );
  }
  const trimmed = rawPath.trim();
  if (trimmed === ':memory:' || trimmed.startsWith('file:')) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${label} must be a local filesystem path, got "${rawPath}".`,
      { details: { label, filePath: rawPath } },
    );
  }
  return path.resolve(trimmed);
}

/**
 * Resolve the isolated SQLite database path inside a tenant data directory.
 * Rejects path traversal, sidecar targets, reserved credential/lock names, and symlinks.
 *
 * @param {string} tenantDir
 * @param {string} [databaseFileName]
 * @returns {string}
 */
export function resolveTenantDatabasePath(tenantDir, databaseFileName = DEFAULT_DATABASE_FILE_NAME) {
  if (typeof tenantDir !== 'string' || tenantDir.trim().length === 0 || tenantDir.includes('\0')) {
    throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'A valid tenant data directory is required.');
  }
  if (
    typeof databaseFileName !== 'string' ||
    databaseFileName.trim().length === 0 ||
    databaseFileName !== databaseFileName.trim() ||
    databaseFileName.includes('\0') ||
    databaseFileName.includes('/') ||
    databaseFileName.includes('\\') ||
    databaseFileName === '.' ||
    databaseFileName === '..' ||
    databaseFileName === ':memory:' ||
    databaseFileName.startsWith('file:')
  ) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `Invalid tenant database file name: ${String(databaseFileName)}`,
      { details: { databaseFileName } },
    );
  }

  const lowerName = databaseFileName.toLowerCase();
  if (
    SIDECAR_SUFFIXES.some((suffix) => lowerName.endsWith(suffix)) ||
    PROTECTED_RUNTIME_FILES.includes(lowerName)
  ) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `Tenant database file name conflicts with reserved runtime or sidecar file: ${databaseFileName}`,
      { details: { databaseFileName } },
    );
  }

  const resolvedDir = path.resolve(tenantDir.trim());
  assertNoSymlinkAncestors(resolvedDir, 'directory');

  const resolvedDb = path.join(resolvedDir, databaseFileName);
  assertNoSymlinkAncestors(resolvedDb, 'file');
  return resolvedDb;
}

function sameUnderlyingFile(pathA, pathB) {
  if (pathA === pathB) return true;
  for (const suffix of SIDECAR_SUFFIXES) {
    if (pathA === `${pathB}${suffix}` || pathB === `${pathA}${suffix}`) {
      return true;
    }
  }
  const stA = lstatSafe(pathA);
  const stB = lstatSafe(pathB);
  if (stA && stB) {
    const sameInode = stA.ino !== 0 && stA.dev === stB.dev && stA.ino === stB.ino;
    const sameReal = fs.realpathSync(pathA) === fs.realpathSync(pathB);
    return sameInode || sameReal;
  }
  return false;
}

/**
 * Validate a backup destination or restore source path against multi-tenant and credential/lock
 * isolation boundaries. Ensures backups can never target gateway root sentinels, key stores,
 * lock/token files, sidecars, symlinks, or another tenant's isolated directory.
 *
 * @param {string} candidatePath
 * @param {{
 *   role: 'destinationPath' | 'backupPath',
 *   tenantDir: string,
 *   databasePath: string,
 *   tenantId?: string | null,
 *   registry?: import('../../tenant/tenant-registry.mjs').TenantRegistry | null,
 *   platform?: NodeJS.Platform,
 * }} context
 * @returns {string}
 */
export function assertIsolatedBackupPath(candidatePath, context) {
  const { role, tenantDir, databasePath, tenantId = null, registry = null, platform = process.platform } = context;
  const resolved = normalizeLocalFilePath(candidatePath, role);
  const lowerBase = path.basename(resolved).toLowerCase();

  if (SIDECAR_SUFFIXES.some((suffix) => resolved.toLowerCase().endsWith(suffix))) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${role} cannot target a SQLite sidecar file (-wal/-shm/-journal): ${resolved}`,
      { details: { role, path: resolved } },
    );
  }

  if (PROTECTED_RUNTIME_FILES.includes(lowerBase)) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${role} cannot target protected runtime or credential file "${path.basename(resolved)}": ${resolved}`,
      { details: { role, path: resolved } },
    );
  }

  assertNoSymlinkAncestors(resolved, 'file');

  const resolvedDb = path.resolve(databasePath);
  if (sameUnderlyingFile(resolved, resolvedDb)) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${role} must be distinct from the target tenant database file: ${resolved}`,
      { details: { role, path: resolved, databasePath: resolvedDb } },
    );
  }

  // Reject any path under protected sibling key directories (`harnesshub-decision-keys`, `harnesshub-key-vault-keys`).
  const segments = resolved.split(/[\\/]+/).filter(Boolean).map((s) => (platform === 'win32' ? s.toLowerCase() : s));
  if (PROTECTED_KEY_DIRECTORY_NAMES.some((dirName) => segments.includes(dirName))) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.InvalidBackupPath,
      `${role} cannot reside inside protected secret key storage: ${resolved}`,
      { details: { role, path: resolved } },
    );
  }

  if (registry) {
    const dataRoot = path.resolve(registry.dataDirectory);
    const normalizedId = tenantId ? normalizeGuidD(tenantId) : null;
    const resolvedTenantDir = path.resolve(tenantDir);

    // Protect legacy gateway sentinel `<dataRoot>/harnesshub.db` and `<dataRoot>` root files.
    const gatewaySentinelDb = path.join(dataRoot, DEFAULT_DATABASE_FILE_NAME);
    if (sameUnderlyingFile(resolved, gatewaySentinelDb) || path.dirname(resolved) === dataRoot) {
      throw new MigrationError(
        MIGRATION_ERROR_CODES.InvalidBackupPath,
        `${role} cannot write to or read from the gateway root directory or sentinel database: ${resolved}`,
        { details: { role, path: resolved, dataRoot } },
      );
    }

    const tenantsParent = path.join(dataRoot, 'tenants');
    if (isPathInsideDirectory(resolved, tenantsParent, platform) && !isPathInsideDirectory(resolved, resolvedTenantDir, platform)) {
      throw new MigrationError(
        MIGRATION_ERROR_CODES.InvalidBackupPath,
        `${role} cannot cross into another tenant directory or shared tenants folder: ${resolved}`,
        { details: { role, path: resolved, tenantId: normalizedId } },
      );
    }

    for (const enrolled of registry.snapshot()) {
      if (normalizedId && enrolled.tenant_id === normalizedId) continue;
      const otherDir = path.resolve(registry.directoryFor(enrolled));
      if (isPathInsideDirectory(resolved, otherDir, platform)) {
        throw new MigrationError(
          MIGRATION_ERROR_CODES.InvalidBackupPath,
          `${role} cannot cross into tenant ${enrolled.tenant_id} directory: ${resolved}`,
          { details: { role, path: resolved, otherTenantId: enrolled.tenant_id } },
        );
      }
    }
  }

  return resolved;
}
