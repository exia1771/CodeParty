import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { DatabaseSync } from 'node:sqlite';
import {
  EF_PRODUCT_VERSION,
  LATEST_MIGRATION_ID,
  MIGRATIONS,
  MIGRATIONS_HISTORY_TABLE,
  MIGRATION_ERROR_CODES,
  MigrationError,
  applyMigrations,
  createDatabaseBackup,
  getAppliedMigrations,
  initializeStorageDatabase,
  initializeStorageFile,
  isStorageReady,
  restoreDatabaseBackup,
  verifyDatabaseBackup,
} from '../../src/storage/migrations/index.mjs';

async function withTempDir(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-migrations-backup-'));
  try {
    return await fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

test('pre-upgrade backup copy enables clean verification and rollback after upgrading a legacy WAL database', async () => {
  await withTempDir(async (dir) => {
    const dbPath = path.join(dir, 'harnesshub.db');
    const backupPath = path.join(dir, 'backups', 'pre-upgrade.db');

    // Seed a legacy database at migration 36 (before TeamRolesPermissionsAndSkillRequests & KeyVault).
    const teamId = crypto.randomUUID();
    const agentId = crypto.randomUUID();
    const initialInit = await initializeStorageFile(dbPath, { targetMigrationId: '20261107080611_AddReceiverQuotas' });
    assert.ok(initialInit.hubInstanceId);

    const legacyDb = new DatabaseSync(dbPath);
    try {
      legacyDb.exec('PRAGMA foreign_keys = ON;');
      legacyDb.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
        .run(teamId, 'Alpha Team', '2026-11-07T10:00:00.000Z');
      legacyDb.prepare(
        'INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version, show_thoughts) VALUES (?, ?, ?, ?, ?, ?, 0, 2, 1);',
      ).run(agentId, teamId, 'Codex', 'developer', '', '["messages.send","runs.execute"]');
      legacyDb.prepare(
        'INSERT INTO team_roles (team_id, role_key, display_name, prompt, permission_preset, built_in, version, created_at, updated_at) VALUES (?, ?, ?, ?, ?, 1, 1, ?, ?);',
      ).run(teamId, 'developer', '开发', '', 'collaborate', '2026-11-07T10:00:00.000Z', '2026-11-07T10:00:00.000Z');
    } finally {
      legacyDb.close();
    }

    // Upgrade to latest while automatically capturing a pre-upgrade fallback copy.
    const upgradeResult = await initializeStorageFile(dbPath, {
      backupBeforeUpgrade: true,
      backupPath,
    });
    assert.equal(upgradeResult.backupPath, backupPath);
    assert.equal(upgradeResult.hubInstanceId, initialInit.hubInstanceId);
    assert.equal(upgradeResult.backfill.hubInstanceCreated, false);
    assert.equal(upgradeResult.migration.alreadyAppliedCount, 36);
    assert.equal(upgradeResult.migration.appliedNow.length, MIGRATIONS.length - 36);
    assert.equal(upgradeResult.migration.latestAppliedId, LATEST_MIGRATION_ID);

    const backupInfo = verifyDatabaseBackup(backupPath);
    assert.equal(backupInfo.ok, true);
    assert.equal(backupInfo.integrity, 'ok');
    assert.equal(backupInfo.appliedCount, 36);

    const upgradedDb = new DatabaseSync(dbPath, { readOnly: true });
    try {
      assert.equal(isStorageReady(upgradedDb).ready, true);
      assert.equal(upgradedDb.prepare('SELECT role FROM agents WHERE id = ?;').get(agentId).role, '');
      assert.equal(upgradedDb.prepare('SELECT COUNT(*) AS c FROM team_roles;').get().c, 0);
    } finally {
      upgradedDb.close();
    }

    // Roll back to the pre-upgrade backup copy and confirm legacy schema & data are restored verbatim.
    const restored = await restoreDatabaseBackup(backupPath, dbPath);
    assert.ok(restored.totalPages >= 1);

    const rolledBackDb = new DatabaseSync(dbPath, { readOnly: true });
    try {
      assert.equal(rolledBackDb.prepare('PRAGMA integrity_check;').get().integrity_check, 'ok');
      const { applied } = getAppliedMigrations(rolledBackDb);
      assert.equal(applied.length, 36);
      assert.equal(applied[35].migrationId, '20261107080611_AddReceiverQuotas');
      assert.equal(rolledBackDb.prepare('SELECT role FROM agents WHERE id = ?;').get(agentId).role, 'developer');
      assert.equal(rolledBackDb.prepare('SELECT built_in, permission_preset FROM team_roles WHERE team_id = ?;').get(teamId).built_in, 1);
      assert.equal(isStorageReady(rolledBackDb).ready, false);
    } finally {
      rolledBackDb.close();
    }
  });
});

test('initializeStorageFile rolls back automatically from fallback backup when an upgrade fails', async () => {
  await withTempDir(async (dir) => {
    const dbPath = path.join(dir, 'failing.db');
    const backupPath = path.join(dir, 'failing.pre-upgrade.bak');

    await initializeStorageFile(dbPath, { targetMigrationId: '20261022171330_AddReceiverReports' });

    // Seed a duplicate row in hub_instance (id=1 was created by init above; add id=2) so
    // StorageInitializer backfill fails after migrations and triggers automatic backup restore.
    const db = new DatabaseSync(dbPath);
    try {
      db.prepare('INSERT INTO hub_instance (id, instance_id, created_at) VALUES (2, ?, ?);')
        .run(crypto.randomUUID(), '2026-10-22T18:01:00.000Z');
    } finally {
      db.close();
    }

    await assert.rejects(
      () => initializeStorageFile(dbPath, {
        backupBeforeUpgrade: true,
        backupPath,
        rollbackOnFailure: true,
      }),
      (err) =>
        err instanceof MigrationError &&
        err.code === MIGRATION_ERROR_CODES.InconsistentHubInstance &&
        err.restoredFromBackup === true &&
        err.backupPath === backupPath,
    );

    const afterFailureDb = new DatabaseSync(dbPath, { readOnly: true });
    try {
      const { applied } = getAppliedMigrations(afterFailureDb);
      assert.equal(applied.length, 7, 'Must be restored back to 7 applied migrations');
      assert.equal(applied[6].migrationId, '20261022171330_AddReceiverReports');
      assert.equal(afterFailureDb.prepare('SELECT COUNT(*) AS c FROM hub_instance;').get().c, 2);
    } finally {
      afterFailureDb.close();
    }
  });
});

test('verifyForeignKeys rolls back transaction atomically when pre-existing orphan violates FK constraints', () => {
  const db = new DatabaseSync(':memory:');
  try {
    applyMigrations(db, { targetMigrationId: '20261021115849_InitialCreate' });
    db.exec('PRAGMA foreign_keys = OFF;');
    db.prepare(
      'INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at) VALUES (?, ?, ?, 0, 1, ?);',
    ).run(crypto.randomUUID(), crypto.randomUUID(), 'Orphan Project', '2026-10-21T12:00:00.000Z');
    db.exec('PRAGMA foreign_keys = ON;');

    assert.throws(
      () => applyMigrations(db, { verifyForeignKeys: true }),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.ForeignKeyViolation,
    );

    const { applied } = getAppliedMigrations(db);
    assert.equal(applied.length, 1);
    assert.equal(applied[0].migrationId, '20261021115849_InitialCreate');
  } finally {
    db.close();
  }
});

test('migration guardrails reject untracked tables, unknown future migrations, downgrades, and corrupted backups', async () => {
  // 1. Untracked schema without __EFMigrationsHistory.
  const untracked = new DatabaseSync(':memory:');
  try {
    untracked.exec('CREATE TABLE legacy_custom (id TEXT PRIMARY KEY);');
    assert.throws(
      () => initializeStorageDatabase(untracked),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.UntrackedSchema,
    );
  } finally {
    untracked.close();
  }

  // 2. Unknown future migration recorded in __EFMigrationsHistory.
  const futureDb = new DatabaseSync(':memory:');
  try {
    applyMigrations(futureDb, { targetMigrationId: '20261021115849_InitialCreate' });
    futureDb.prepare(`INSERT INTO "${MIGRATIONS_HISTORY_TABLE}" ("MigrationId", "ProductVersion") VALUES (?, ?);`)
      .run('20990101000000_FutureFeature', EF_PRODUCT_VERSION);
    assert.throws(
      () => applyMigrations(futureDb),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.UnknownAppliedMigrations,
    );
  } finally {
    futureDb.close();
  }

  // 3. Downgrade target rejected cleanly.
  const latestDb = new DatabaseSync(':memory:');
  try {
    initializeStorageDatabase(latestDb);
    assert.throws(
      () => applyMigrations(latestDb, { targetMigrationId: '20261021115849_InitialCreate' }),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.DowngradeNotSupported,
    );
    assert.throws(
      () => applyMigrations(latestDb, { targetMigrationId: '19990101000000_DoesNotExist' }),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.UnknownTargetMigration,
    );
  } finally {
    latestDb.close();
  }

  // 4. Backup error handling (missing and corrupted).
  await withTempDir(async (dir) => {
    const missing = path.join(dir, 'missing.db');
    const dest = path.join(dir, 'copy.db');
    await assert.rejects(
      () => createDatabaseBackup(missing, dest),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.BackupNotFound,
    );
    assert.throws(
      () => verifyDatabaseBackup(missing),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.BackupNotFound,
    );

    const corrupt = path.join(dir, 'corrupt.bak');
    fs.writeFileSync(corrupt, Buffer.from('not a valid sqlite database file'));
    assert.throws(
      () => verifyDatabaseBackup(corrupt),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.BackupCorrupted,
    );
    await assert.rejects(
      () => restoreDatabaseBackup(corrupt, dest),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.BackupCorrupted,
    );
  });
});
