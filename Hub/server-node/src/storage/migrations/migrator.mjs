import {
  EF_PRODUCT_VERSION,
  EXPECTED_TABLE_NAMES,
  MIGRATIONS,
  MIGRATION_BY_ID,
  MIGRATIONS_HISTORY_TABLE,
  getMigrationSql,
  resolveTargetMigration,
} from './catalog.mjs';
import { applyStorageBackfills } from './backfill.mjs';
import { MIGRATION_ERROR_CODES, MigrationError } from './errors.mjs';

const CREATE_HISTORY_TABLE_SQL = `
CREATE TABLE IF NOT EXISTS "${MIGRATIONS_HISTORY_TABLE}" (
    "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
    "ProductVersion" TEXT NOT NULL
);`.trim();

/**
 * List non-internal SQLite user tables in alphabetical order.
 * @param {import('node:sqlite').DatabaseSync} db
 * @returns {string[]}
 */
export function listUserTables(db) {
  return db
    .prepare("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;")
    .all()
    .map((row) => String(row.name));
}

/**
 * Check whether a table exists in the given SQLite database.
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {string} tableName
 * @returns {boolean}
 */
export function tableExists(db, tableName) {
  const row = db
    .prepare("SELECT 1 AS found FROM sqlite_master WHERE type = 'table' AND name = ? LIMIT 1;")
    .get(tableName);
  return row !== undefined;
}

/**
 * Ensure the EF Core `__EFMigrationsHistory` table exists with identical columns and PK constraint.
 * @param {import('node:sqlite').DatabaseSync} db
 */
export function ensureMigrationsHistoryTable(db) {
  db.exec(CREATE_HISTORY_TABLE_SQL);
}

/**
 * Read applied migrations recorded in `__EFMigrationsHistory`.
 * @param {import('node:sqlite').DatabaseSync} db
 * @returns {{ historyTableExists: boolean, applied: { migrationId: string, productVersion: string }[] }}
 */
export function getAppliedMigrations(db) {
  if (!tableExists(db, MIGRATIONS_HISTORY_TABLE)) {
    return { historyTableExists: false, applied: [] };
  }

  const rows = db
    .prepare(`SELECT "MigrationId" AS migrationId, "ProductVersion" AS productVersion FROM "${MIGRATIONS_HISTORY_TABLE}" ORDER BY "MigrationId" ASC;`)
    .all();

  return {
    historyTableExists: true,
    applied: rows.map((row) => ({
      migrationId: String(row.migrationId),
      productVersion: String(row.productVersion),
    })),
  };
}

/**
 * Compute the migration execution plan without mutating the database.
 * Call inside `BEGIN IMMEDIATE` whenever deciding and executing a write migration.
 *
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {{ targetMigrationId?: string | null }} [options]
 */
export function getMigrationPlan(db, options = {}) {
  const target = resolveTargetMigration(options.targetMigrationId);
  const { historyTableExists, applied } = getAppliedMigrations(db);
  const existingUserTables = listUserTables(db).filter((name) => name !== MIGRATIONS_HISTORY_TABLE);

  const appliedIds = new Set(applied.map((row) => row.migrationId));
  const unknownApplied = applied
    .map((row) => row.migrationId)
    .filter((id) => !MIGRATION_BY_ID.has(id));

  let highestKnownOrdinal = 0;
  for (const row of applied) {
    const desc = MIGRATION_BY_ID.get(row.migrationId);
    if (desc && desc.ordinal > highestKnownOrdinal) {
      highestKnownOrdinal = desc.ordinal;
    }
  }

  // Every applied history for this linear chain must form an unbroken prefix 1..highestKnownOrdinal.
  const missingHistoryIds = highestKnownOrdinal > 0
    ? MIGRATIONS
        .filter((migration) => migration.ordinal <= highestKnownOrdinal && !appliedIds.has(migration.id))
        .map((migration) => migration.id)
    : [];

  const untrackedSchema = existingUserTables.length > 0 && applied.length === 0;
  const discontinuousHistory = missingHistoryIds.length > 0;
  const downgradeRequested = target.ordinal < highestKnownOrdinal;

  const pending = MIGRATIONS.filter(
    (migration) => migration.ordinal <= target.ordinal && !appliedIds.has(migration.id),
  );

  return {
    historyTableExists,
    existingUserTables,
    applied,
    unknownApplied,
    missingHistoryIds,
    highestKnownOrdinal,
    targetMigrationId: target.id,
    targetOrdinal: target.ordinal,
    downgradeRequested,
    untrackedSchema,
    discontinuousHistory,
    pending,
    isUpToDate:
      !untrackedSchema &&
      !discontinuousHistory &&
      unknownApplied.length === 0 &&
      !downgradeRequested &&
      pending.length === 0,
  };
}

function assertPlanExecutable(plan) {
  if (plan.untrackedSchema) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.UntrackedSchema,
      `Database contains ${plan.existingUserTables.length} user table(s) without ${MIGRATIONS_HISTORY_TABLE} records.`,
      {
        details: {
          historyTableExists: plan.historyTableExists,
          existingUserTables: plan.existingUserTables,
        },
      },
    );
  }
  if (plan.unknownApplied.length > 0) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.UnknownAppliedMigrations,
      `Database contains unrecognized applied migration(s): ${plan.unknownApplied.join(', ')}.`,
      { details: { unknownApplied: plan.unknownApplied } },
    );
  }
  if (plan.discontinuousHistory) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.DiscontinuousHistory,
      `Applied migration history has gap(s) before ordinal ${plan.highestKnownOrdinal}; missing: ${plan.missingHistoryIds.join(', ')}.`,
      {
        details: {
          highestKnownOrdinal: plan.highestKnownOrdinal,
          missingMigrationIds: plan.missingHistoryIds,
          appliedMigrationIds: plan.applied.map((row) => row.migrationId),
        },
      },
    );
  }
  if (plan.downgradeRequested) {
    throw new MigrationError(
      MIGRATION_ERROR_CODES.DowngradeNotSupported,
      `Target migration ${plan.targetMigrationId} (ordinal ${plan.targetOrdinal}) precedes already applied ordinal ${plan.highestKnownOrdinal}; use a pre-upgrade backup copy to roll back.`,
      {
        details: {
          targetMigrationId: plan.targetMigrationId,
          targetOrdinal: plan.targetOrdinal,
          highestKnownOrdinal: plan.highestKnownOrdinal,
        },
      },
    );
  }
}

function runInImmediateTransaction(db, fn) {
  if (db.isTransaction) {
    return fn();
  }
  db.exec('BEGIN IMMEDIATE;');
  try {
    const result = fn();
    db.exec('COMMIT;');
    return result;
  } catch (error) {
    try {
      if (db.isTransaction) {
        db.exec('ROLLBACK;');
      }
    } catch {
      // Preserve the original failure when rollback also errors.
    }
    throw error;
  }
}

/**
 * Apply pending EF Core SQL migrations onto a `node:sqlite` `DatabaseSync` instance.
 * Reads the migration plan and executes pending migrations inside the same protected
 * `BEGIN IMMEDIATE` transaction boundary (or reuses the caller's active transaction).
 *
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {{
 *   targetMigrationId?: string | null,
 *   productVersion?: string,
 *   verifyForeignKeys?: boolean,
 * }} [options]
 */
export function applyMigrations(db, options = {}) {
  const target = resolveTargetMigration(options.targetMigrationId);
  const productVersion = options.productVersion ?? EF_PRODUCT_VERSION;
  const verifyForeignKeys = options.verifyForeignKeys ?? false;

  // Enable foreign keys before starting a transaction when not already inside one
  // (SQLite ignores PRAGMA foreign_keys changes inside an active transaction).
  if (!db.isTransaction) {
    db.exec('PRAGMA foreign_keys = ON;');
  }

  return runInImmediateTransaction(db, () => {
    const plan = getMigrationPlan(db, { targetMigrationId: target.id });
    assertPlanExecutable(plan);

    if (plan.pending.length === 0) {
      return {
        appliedNow: [],
        alreadyAppliedCount: plan.applied.length,
        latestAppliedId: plan.highestKnownOrdinal > 0 ? MIGRATIONS[plan.highestKnownOrdinal - 1].id : null,
        rolledBack: false,
      };
    }

    ensureMigrationsHistoryTable(db);
    const insertHistory = db.prepare(
      `INSERT INTO "${MIGRATIONS_HISTORY_TABLE}" ("MigrationId", "ProductVersion") VALUES (?, ?);`,
    );

    const appliedNow = [];
    for (const migration of plan.pending) {
      try {
        const sql = getMigrationSql(migration);
        db.exec(sql);
        insertHistory.run(migration.id, productVersion);
        appliedNow.push(migration.id);
      } catch (error) {
        if (error instanceof MigrationError) throw error;
        throw new MigrationError(
          MIGRATION_ERROR_CODES.ExecutionFailed,
          `Failed while executing migration ${migration.id}: ${error instanceof Error ? error.message : String(error)}`,
          {
            cause: error,
            details: { failedMigrationId: migration.id, appliedBeforeFailure: appliedNow },
          },
        );
      }
    }

    if (verifyForeignKeys) {
      const violations = db.prepare('PRAGMA foreign_key_check;').all();
      if (violations.length > 0) {
        throw new MigrationError(
          MIGRATION_ERROR_CODES.ForeignKeyViolation,
          `Foreign key verification failed with ${violations.length} violation(s).`,
          { details: { violations } },
        );
      }
    }

    const finalLatest = appliedNow[appliedNow.length - 1] ?? plan.targetMigrationId;
    return {
      appliedNow,
      alreadyAppliedCount: plan.applied.length,
      latestAppliedId: finalLatest,
      rolledBack: false,
    };
  });
}

/**
 * Execute pending migrations and `StorageInitializer` post-migration backfills atomically.
 * Plan inspection, DDL/DML migrations, and post-migration backfills share one `BEGIN IMMEDIATE` boundary.
 * Mirrors `StorageInitializer.InitializeCoreAsync`.
 *
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {{
 *   targetMigrationId?: string | null,
 *   productVersion?: string,
 *   verifyForeignKeys?: boolean,
 *   now?: Date,
 * }} [options]
 */
export function initializeStorageDatabase(db, options = {}) {
  const target = resolveTargetMigration(options.targetMigrationId);

  if (!db.isTransaction) {
    db.exec('PRAGMA foreign_keys = ON;');
  }

  return runInImmediateTransaction(db, () => {
    const migration = applyMigrations(db, { ...options, targetMigrationId: target.id });
    const backfill = applyStorageBackfills(db, { now: options.now });
    return {
      migration,
      backfill,
      hubInstanceId: backfill.hubInstanceId,
    };
  });
}

/**
 * Read-only readiness check matching `StorageInitializer.IsReadyAsync` semantics.
 * @param {import('node:sqlite').DatabaseSync} db
 */
export function isStorageReady(db) {
  const plan = getMigrationPlan(db);
  const existingSet = new Set(plan.existingUserTables);
  const missingTables = EXPECTED_TABLE_NAMES.filter((name) => !existingSet.has(name));

  let hubInstanceId = null;
  let hubInstanceCount = 0;
  if (existingSet.has('hub_instance')) {
    const rows = db.prepare('SELECT "instance_id" FROM "hub_instance";').all();
    hubInstanceCount = rows.length;
    if (rows.length === 1) {
      hubInstanceId = String(rows[0].instance_id);
    }
  }

  const ready =
    plan.historyTableExists &&
    !plan.untrackedSchema &&
    !plan.discontinuousHistory &&
    plan.pending.length === 0 &&
    plan.unknownApplied.length === 0 &&
    missingTables.length === 0 &&
    hubInstanceCount === 1;

  return {
    ready,
    historyTableExists: plan.historyTableExists,
    untrackedSchema: plan.untrackedSchema,
    discontinuousHistory: plan.discontinuousHistory,
    missingHistoryCount: plan.missingHistoryIds.length,
    pendingCount: plan.pending.length,
    unknownCount: plan.unknownApplied.length,
    missingTables,
    hubInstanceCount,
    hubInstanceId,
  };
}
