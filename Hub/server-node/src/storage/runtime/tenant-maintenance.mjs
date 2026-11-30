import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { TenantRuntimeError, normalizeGuidD } from '../../tenant/data-directory.mjs';
import {
  createDatabaseBackup,
  restoreDatabaseBackup,
  verifyDatabaseBackup,
} from '../migrations/backup.mjs';
import { MIGRATIONS } from '../migrations/catalog.mjs';
import { MIGRATION_ERROR_CODES, MigrationError } from '../migrations/errors.mjs';
import {
  DEFAULT_DATABASE_FILE_NAME,
  assertIsolatedBackupPath,
  resolveTenantDatabasePath,
} from './paths.mjs';
import { WorkerStorageRuntime } from './worker-storage-runtime.mjs';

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

function resolveRegisteredTenant(registry, tenantOrId) {
  if (!registry) {
    throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'Tenant maintenance requires a TenantRegistry instance.');
  }
  const candidateId = typeof tenantOrId === 'string' ? tenantOrId : tenantOrId?.tenant_id;
  const normalizedId = normalizeGuidD(candidateId);
  if (!normalizedId) {
    throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'A valid tenant_id is required for storage maintenance.');
  }

  const enrolled = registry.find(normalizedId);
  if (!enrolled) {
    throw new TenantRuntimeError(404, 'NOT_FOUND', `Tenant ${normalizedId} is not enrolled in this gateway.`);
  }

  if (typeof tenantOrId === 'object' && tenantOrId !== null && tenantOrId.client_id !== undefined) {
    const expectedClient = normalizeGuidD(tenantOrId.client_id);
    if (expectedClient && expectedClient !== enrolled.client_id) {
      throw new TenantRuntimeError(
        422,
        'VALIDATION_ERROR',
        `Tenant ${normalizedId} client_id does not match registered tenant record.`,
      );
    }
  }

  return enrolled;
}

function assertMaintenanceWritable(assertWritable, signal) {
  assertWritable();
  if (signal?.aborted) {
    const reason = signal.reason;
    if (reason instanceof Error) throw reason;
    throw new TenantRuntimeError(409, 'INSTANCE_LOCK_LOST', 'Exclusive maintenance lock aborted.');
  }
}

/**
 * Backup an enrolled tenant's isolated `harnesshub.db` while holding exclusive worker-quiesced
 * lifecycle boundary via `TenantWorkers.withExclusiveTenantMaintenance`.
 *
 * @param {{
 *   registry: import('../../tenant/tenant-registry.mjs').TenantRegistry,
 *   workers: import('../../tenant/tenant-workers.mjs').TenantWorkers,
 *   tenant: string | { tenant_id: string, client_id?: string },
 *   destinationPath: string,
 *   databaseFileName?: string,
 *   busyTimeoutMs?: number,
 *   lockOptions?: Parameters<import('../../tenant/tenant-workers.mjs').TenantWorkers['withExclusiveTenantMaintenance']>[2],
 * }} options
 */
export async function backupTenantDatabase(options) {
  const { registry, workers, tenant, destinationPath } = options ?? {};
  if (!workers) {
    throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'backupTenantDatabase requires a TenantWorkers instance.');
  }

  const enrolled = resolveRegisteredTenant(registry, tenant);
  const tenantDir = registry.directoryFor(enrolled);
  const dbPath = resolveTenantDatabasePath(tenantDir, options.databaseFileName ?? DEFAULT_DATABASE_FILE_NAME);
  const busyTimeoutMs = options.busyTimeoutMs ?? 5000;

  const resolvedDest = assertIsolatedBackupPath(destinationPath, {
    role: 'destinationPath',
    tenantDir,
    databasePath: dbPath,
    tenantId: enrolled.tenant_id,
    registry,
  });

  return workers.withExclusiveTenantMaintenance(
    enrolled,
    async ({ tenantDir: lockedDir, signal, assertWritable }) => {
      assertMaintenanceWritable(assertWritable, signal);

      const lockedDbPath = resolveTenantDatabasePath(lockedDir, options.databaseFileName ?? DEFAULT_DATABASE_FILE_NAME);
      if (!lstatSafe(lockedDbPath)) {
        throw new MigrationError(
          MIGRATION_ERROR_CODES.BackupNotFound,
          `Tenant database does not exist for backup: ${lockedDbPath}`,
          { details: { tenantId: enrolled.tenant_id, databasePath: lockedDbPath } },
        );
      }

      fs.mkdirSync(path.dirname(resolvedDest), { recursive: true });
      const stagedDest = `${resolvedDest}.maint-stage-${crypto.randomBytes(8).toString('hex')}.tmp`;
      try {
        const result = await createDatabaseBackup(lockedDbPath, stagedDest, {
          busyTimeoutMs,
          signal,
          beforeCommit: async (ctx) => {
            assertMaintenanceWritable(assertWritable, signal);
            if (typeof options.beforeCommit === 'function') {
              await options.beforeCommit(ctx);
            }
            assertMaintenanceWritable(assertWritable, signal);
          },
        });
        // Re-check exclusive maintenance lock BEFORE exposing the backup file at destinationPath.
        assertMaintenanceWritable(assertWritable, signal);
        const verification = verifyDatabaseBackup(stagedDest, { busyTimeoutMs });
        assertMaintenanceWritable(assertWritable, signal);
        if (typeof options.beforePublish === 'function') {
          await options.beforePublish({ sourcePath: lockedDbPath, destinationPath: resolvedDest, stagedPath: stagedDest });
          assertMaintenanceWritable(assertWritable, signal);
        }
        fs.renameSync(stagedDest, resolvedDest);
        return {
          tenantId: enrolled.tenant_id,
          tenantDir: lockedDir,
          sourcePath: lockedDbPath,
          destinationPath: resolvedDest,
          totalPages: result.totalPages,
          verification,
        };
      } finally {
        for (const candidate of [stagedDest, `${stagedDest}-wal`, `${stagedDest}-shm`, `${stagedDest}-journal`]) {
          try {
            if (lstatSafe(candidate)) fs.unlinkSync(candidate);
          } catch {
            // Best-effort cleanup of temp staging files only.
          }
        }
      }
    },
    options.lockOptions,
  );
}

/**
 * Restore a verified SQLite backup copy into an enrolled tenant's isolated directory under
 * exclusive `TenantWorkers.withExclusiveTenantMaintenance` lifecycle ownership.
 * Guarantees non-destructive staged failure semantics and preserves original DB/WAL/backup on error.
 *
 * @param {{
 *   registry: import('../../tenant/tenant-registry.mjs').TenantRegistry,
 *   workers: import('../../tenant/tenant-workers.mjs').TenantWorkers,
 *   tenant: string | { tenant_id: string, client_id?: string },
 *   backupPath: string,
 *   databaseFileName?: string,
 *   busyTimeoutMs?: number,
 *   exclusiveLockTimeoutMs?: number,
 *   requireLatestSchema?: boolean,
 *   lockOptions?: Parameters<import('../../tenant/tenant-workers.mjs').TenantWorkers['withExclusiveTenantMaintenance']>[2],
 * }} options
 */
export async function restoreTenantDatabase(options) {
  const { registry, workers, tenant, backupPath } = options ?? {};
  if (!workers) {
    throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'restoreTenantDatabase requires a TenantWorkers instance.');
  }

  const enrolled = resolveRegisteredTenant(registry, tenant);
  const tenantDir = registry.directoryFor(enrolled);
  const dbPath = resolveTenantDatabasePath(tenantDir, options.databaseFileName ?? DEFAULT_DATABASE_FILE_NAME);
  const busyTimeoutMs = options.busyTimeoutMs ?? 5000;
  const exclusiveLockTimeoutMs = options.exclusiveLockTimeoutMs ?? 0;

  const resolvedBackup = assertIsolatedBackupPath(backupPath, {
    role: 'backupPath',
    tenantDir,
    databasePath: dbPath,
    tenantId: enrolled.tenant_id,
    registry,
  });

  return workers.withExclusiveTenantMaintenance(
    enrolled,
    async ({ tenantDir: lockedDir, signal, assertWritable }) => {
      assertMaintenanceWritable(assertWritable, signal);

      const targetDbPath = resolveTenantDatabasePath(lockedDir, options.databaseFileName ?? DEFAULT_DATABASE_FILE_NAME);
      const verification = verifyDatabaseBackup(resolvedBackup, { busyTimeoutMs });
      if (options.requireLatestSchema && verification.appliedCount !== MIGRATIONS.length) {
        throw new MigrationError(
          MIGRATION_ERROR_CODES.BackupCorrupted,
          `Backup must contain all ${MIGRATIONS.length} applied migrations (found ${verification.appliedCount}).`,
          { details: { tenantId: enrolled.tenant_id, backupPath: resolvedBackup, ...verification } },
        );
      }

      assertMaintenanceWritable(assertWritable, signal);
      const restored = await restoreDatabaseBackup(resolvedBackup, targetDbPath, {
        busyTimeoutMs,
        exclusiveLockTimeoutMs,
        signal,
        beforeSwap: async (ctx) => {
          assertMaintenanceWritable(assertWritable, signal);
          if (typeof options.beforeSwap === 'function') {
            await options.beforeSwap(ctx);
          }
          assertMaintenanceWritable(assertWritable, signal);
        },
      });
      assertMaintenanceWritable(assertWritable, signal);
      const postRestore = verifyDatabaseBackup(targetDbPath, { busyTimeoutMs });

      return {
        tenantId: enrolled.tenant_id,
        tenantDir: lockedDir,
        backupPath: restored.backupPath,
        targetPath: restored.targetPath,
        totalPages: restored.totalPages,
        verification: postRestore,
      };
    },
    options.lockOptions,
  );
}

/**
 * Initialize or upgrade an enrolled tenant's SQLite database offline under exclusive
 * `TenantWorkers.withExclusiveTenantMaintenance` lifecycle ownership, with optional pre-upgrade
 * backup and automatic rollback on failure.
 *
 * @param {{
 *   registry: import('../../tenant/tenant-registry.mjs').TenantRegistry,
 *   workers: import('../../tenant/tenant-workers.mjs').TenantWorkers,
 *   tenant: string | { tenant_id: string, client_id?: string },
 *   databaseFileName?: string,
 *   busyTimeoutMs?: number,
 *   backupBeforeUpgrade?: boolean,
 *   backupPath?: string | null,
 *   alwaysBackup?: boolean,
 *   rollbackOnFailure?: boolean,
 *   targetMigrationId?: string | null,
 *   verifyForeignKeys?: boolean,
 *   now?: Date,
 *   lockOptions?: Parameters<import('../../tenant/tenant-workers.mjs').TenantWorkers['withExclusiveTenantMaintenance']>[2],
 * }} options
 */
export async function initializeTenantStorageExclusive(options) {
  const { registry, workers, tenant } = options ?? {};
  if (!workers) {
    throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'initializeTenantStorageExclusive requires a TenantWorkers instance.');
  }

  const enrolled = resolveRegisteredTenant(registry, tenant);
  return workers.withExclusiveTenantMaintenance(
    enrolled,
    async ({ tenantDir, lock, signal, assertWritable }) => {
      assertMaintenanceWritable(assertWritable, signal);
      const runtime = new WorkerStorageRuntime({
        dataDir: tenantDir,
        tenantId: enrolled.tenant_id,
        databaseFileName: options.databaseFileName,
        instanceLock: lock,
        acquireLock: false,
        registry,
        busyTimeoutMs: options.busyTimeoutMs,
        backupBeforeUpgrade: options.backupBeforeUpgrade,
        backupPath: options.backupPath,
        alwaysBackup: options.alwaysBackup,
        rollbackOnFailure: options.rollbackOnFailure,
        targetMigrationId: options.targetMigrationId,
        verifyForeignKeys: options.verifyForeignKeys,
        now: options.now,
      });

      let result;
      let startError = null;
      let closeError = null;
      try {
        result = await runtime.start({ signal });
        assertMaintenanceWritable(assertWritable, signal);
      } catch (err) {
        startError = err;
      } finally {
        try {
          await runtime.close({ forceAbort: Boolean(signal.aborted || !lock.isHeld() || startError) });
        } catch (err) {
          closeError = err;
        }
      }
      if (startError) {
        if (closeError && closeError !== startError && startError && typeof startError === 'object') {
          startError.closeError = closeError;
        }
        throw startError;
      }
      if (closeError) {
        throw closeError;
      }
      return result;
    },
    options.lockOptions,
  );
}
