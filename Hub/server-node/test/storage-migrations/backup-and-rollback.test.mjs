import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { DatabaseSync } from 'node:sqlite';
import { Worker } from 'node:worker_threads';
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
  // 1. Untracked schema without __EFMigrationsHistory, and with an empty __EFMigrationsHistory.
  const untracked = new DatabaseSync(':memory:');
  try {
    untracked.exec('CREATE TABLE legacy_custom (id TEXT PRIMARY KEY);');
    assert.throws(
      () => initializeStorageDatabase(untracked),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.UntrackedSchema,
    );
    assert.equal(isStorageReady(untracked).ready, false);
    assert.equal(isStorageReady(untracked).untrackedSchema, true);

    untracked.exec(
      `CREATE TABLE "${MIGRATIONS_HISTORY_TABLE}" ("MigrationId" TEXT NOT NULL PRIMARY KEY, "ProductVersion" TEXT NOT NULL);`,
    );
    assert.throws(
      () => applyMigrations(untracked),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.UntrackedSchema,
    );
  } finally {
    untracked.close();
  }

  // 2. Discontinuous __EFMigrationsHistory (gap in prefix or missing InitialCreate).
  const gappedDb = new DatabaseSync(':memory:');
  try {
    applyMigrations(gappedDb, { targetMigrationId: '20261021181313_AddAutomaticParticipation' });
    gappedDb.prepare(`DELETE FROM "${MIGRATIONS_HISTORY_TABLE}" WHERE "MigrationId" = ?;`)
      .run('20261021154815_AddProjectMembers');

    assert.throws(
      () => applyMigrations(gappedDb),
      (err) =>
        err instanceof MigrationError &&
        err.code === MIGRATION_ERROR_CODES.DiscontinuousHistory &&
        Array.isArray(err.details?.missingMigrationIds) &&
        err.details.missingMigrationIds.includes('20261021154815_AddProjectMembers'),
    );
    const readiness = isStorageReady(gappedDb);
    assert.equal(readiness.ready, false);
    assert.equal(readiness.discontinuousHistory, true);
    assert.equal(readiness.missingHistoryCount, 1);

    gappedDb.prepare(`DELETE FROM "${MIGRATIONS_HISTORY_TABLE}" WHERE "MigrationId" = ?;`)
      .run('20261021115849_InitialCreate');
    assert.throws(
      () => applyMigrations(gappedDb),
      (err) =>
        err instanceof MigrationError &&
        err.code === MIGRATION_ERROR_CODES.DiscontinuousHistory &&
        err.details?.missingMigrationIds?.includes('20261021115849_InitialCreate'),
    );
  } finally {
    gappedDb.close();
  }

  // 3. Unknown future migration recorded in __EFMigrationsHistory.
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

  // 4. Downgrade target rejected cleanly.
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

  // 5. Backup error handling (missing and corrupted).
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

test('backup and restore reject identical paths, sidecar paths, directories, and symlinks', async () => {
  await withTempDir(async (dir) => {
    const dbPath = path.join(dir, 'harnesshub.db');
    const backupPath = path.join(dir, 'backup.db');
    const subDir = path.join(dir, 'subdir');
    fs.mkdirSync(subDir);

    await initializeStorageFile(dbPath);
    await createDatabaseBackup(dbPath, backupPath);

    const symlinkToDb = path.join(dir, 'link.db');
    try {
      fs.symlinkSync(dbPath, symlinkToDb);
    } catch {
      // Symlinks may require privilege on some Windows hosts; test remaining guards unconditionally.
    }

    // Identical source/destination or sidecar paths rejected for backup.
    await assert.rejects(
      () => createDatabaseBackup(dbPath, dbPath),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
    );
    for (const suffix of ['-wal', '-shm', '-journal']) {
      await assert.rejects(
        () => createDatabaseBackup(dbPath, `${dbPath}${suffix}`),
        (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
      );
      await assert.rejects(
        () => restoreDatabaseBackup(backupPath, `${dbPath}${suffix}`),
        (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
      );
    }
    await assert.rejects(
      () => createDatabaseBackup(dbPath, subDir),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
    );
    await assert.rejects(
      () => restoreDatabaseBackup(backupPath, backupPath),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
    );
    await assert.rejects(
      () => restoreDatabaseBackup(backupPath, subDir),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
    );
    await assert.rejects(
      () => initializeStorageFile(dbPath, { backupPath: dbPath }),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
    );
    await assert.rejects(
      () => initializeStorageFile(dbPath, { backupPath: `${dbPath}-wal` }),
      (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
    );

    if (fs.existsSync(symlinkToDb)) {
      await assert.rejects(
        () => createDatabaseBackup(dbPath, symlinkToDb),
        (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
      );
      await assert.rejects(
        () => restoreDatabaseBackup(backupPath, symlinkToDb),
        (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
      );
    }
  });
});

test('restoreDatabaseBackup fails non-destructively when target is locked, preserving target, WAL/SHM, and backup', async () => {
  await withTempDir(async (dir) => {
    const dbPath = path.join(dir, 'live.db');
    const backupPath = path.join(dir, 'pre-change.bak');

    await initializeStorageFile(dbPath);
    await createDatabaseBackup(dbPath, backupPath);

    // Mutate target DB in WAL mode and keep an active write transaction open.
    const teamId = crypto.randomUUID();
    const writer = new DatabaseSync(dbPath);
    try {
      writer.exec('PRAGMA foreign_keys = ON;');
      writer.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
        .run(teamId, 'Committed WAL Row', '2026-12-01T00:00:00.000Z');
      writer.exec('BEGIN IMMEDIATE;');

      await assert.rejects(
        () => restoreDatabaseBackup(backupPath, dbPath, { exclusiveLockTimeoutMs: 0 }),
        (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.RestoreTargetBusy,
      );

      assert.equal(fs.existsSync(dbPath), true);
      assert.equal(fs.existsSync(backupPath), true);
      assert.equal(verifyDatabaseBackup(backupPath).ok, true);
      writer.exec('COMMIT;');
    } finally {
      writer.close();
    }

    // Target and its committed WAL data remain completely intact after rejected restore.
    const checkDb = new DatabaseSync(dbPath, { readOnly: true });
    try {
      assert.equal(checkDb.prepare('PRAGMA integrity_check;').get().integrity_check, 'ok');
      assert.equal(checkDb.prepare('SELECT name FROM teams WHERE id = ?;').get(teamId).name, 'Committed WAL Row');
    } finally {
      checkDb.close();
    }
  });
});

test('restoreDatabaseBackup fails non-destructively when target file or sidecar is read-only without deleting files', async () => {
  if (typeof process.getuid === 'function' && process.getuid() === 0) return;

  await withTempDir(async (dir) => {
    const targetDir = path.join(dir, 'protected');
    fs.mkdirSync(targetDir);
    const dbPath = path.join(targetDir, 'harnesshub.db');
    const walPath = `${dbPath}-wal`;
    const backupPath = path.join(dir, 'backup.db');

    await initializeStorageFile(dbPath);
    await createDatabaseBackup(dbPath, backupPath);

    const teamId = crypto.randomUUID();
    const db = new DatabaseSync(dbPath);
    try {
      db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
        .run(teamId, 'Preserved Row', '2026-12-01T00:00:00.000Z');
    } finally {
      db.close();
    }

    // Sub-scenario 1 (Windows + POSIX): read-only database file fails pre-flight check without touching files.
    fs.chmodSync(dbPath, 0o444);
    try {
      await assert.rejects(
        () => restoreDatabaseBackup(backupPath, dbPath),
        (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.RestoreFailed && err.cause != null,
      );
      assert.equal(fs.existsSync(dbPath), true);
      assert.equal(fs.existsSync(backupPath), true);
    } finally {
      fs.chmodSync(dbPath, 0o644);
    }

    // Sub-scenario 2 (Windows + POSIX): read-only sidecar file fails pre-flight check without deleting sidecar or DB.
    if (!fs.existsSync(walPath)) {
      fs.writeFileSync(walPath, Buffer.alloc(0));
    }
    fs.chmodSync(walPath, 0o444);
    try {
      await assert.rejects(
        () => restoreDatabaseBackup(backupPath, dbPath),
        (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.RestoreFailed && err.cause != null,
      );
      assert.equal(fs.existsSync(dbPath), true);
      assert.equal(fs.existsSync(walPath), true);
      assert.equal(fs.existsSync(backupPath), true);
    } finally {
      fs.chmodSync(walPath, 0o644);
      if (fs.statSync(walPath).size === 0) {
        fs.unlinkSync(walPath);
      }
    }

    const checkDb = new DatabaseSync(dbPath, { readOnly: true });
    try {
      assert.equal(checkDb.prepare('SELECT name FROM teams WHERE id = ?;').get(teamId).name, 'Preserved Row');
    } finally {
      checkDb.close();
    }
  });
});

test(
  'restoreDatabaseBackup fails non-destructively on POSIX read-only directory without deleting original DB or backup',
  {
    skip:
      process.platform === 'win32'
        ? 'POSIX chmod(0o555) directory mode does not restrict NTFS directory writes on Windows; Windows NTFS ACL verification is deferred to S2.2/S2.3 ACL integration'
        : typeof process.getuid === 'function' && process.getuid() === 0
          ? 'Root user bypasses POSIX directory mode 0o555'
          : false,
  },
  async () => {
    await withTempDir(async (dir) => {
      const targetDir = path.join(dir, 'protected-dir');
      fs.mkdirSync(targetDir);
      const dbPath = path.join(targetDir, 'harnesshub.db');
      const backupPath = path.join(dir, 'backup.db');

      await initializeStorageFile(dbPath);
      await createDatabaseBackup(dbPath, backupPath);

      const teamId = crypto.randomUUID();
      const db = new DatabaseSync(dbPath);
      try {
        db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
          .run(teamId, 'Preserved Dir Row', '2026-12-01T00:00:00.000Z');
      } finally {
        db.close();
      }

      fs.chmodSync(targetDir, 0o555);
      try {
        await assert.rejects(
          () => restoreDatabaseBackup(backupPath, dbPath),
          (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.RestoreFailed && err.cause != null,
        );
        assert.equal(fs.existsSync(dbPath), true);
        assert.equal(fs.existsSync(backupPath), true);
      } finally {
        fs.chmodSync(targetDir, 0o755);
      }

      const checkDb = new DatabaseSync(dbPath, { readOnly: true });
      try {
        assert.equal(checkDb.prepare('SELECT name FROM teams WHERE id = ?;').get(teamId).name, 'Preserved Dir Row');
      } finally {
        checkDb.close();
      }
    });
  },
);

test('restoreDatabaseBackup replaces a corrupted offline non-SQLite target file cleanly while keeping backup', async () => {
  await withTempDir(async (dir) => {
    const dbPath = path.join(dir, 'corrupted-target.db');
    const backupPath = path.join(dir, 'clean.bak');

    await initializeStorageFile(dbPath);
    await createDatabaseBackup(dbPath, backupPath);

    fs.writeFileSync(dbPath, Buffer.from('corrupted-non-sqlite-bytes'));

    await restoreDatabaseBackup(backupPath, dbPath);
    assert.equal(fs.existsSync(backupPath), true);

    const checkDb = new DatabaseSync(dbPath, { readOnly: true });
    try {
      assert.equal(checkDb.prepare('PRAGMA integrity_check;').get().integrity_check, 'ok');
      assert.equal(isStorageReady(checkDb).ready, true);
    } finally {
      checkDb.close();
    }
  });
});

test('initializeStorageFile preserves primary error, rollbackError, and backup when rollback restore is blocked', async () => {
  await withTempDir(async (dir) => {
    const dbPath = path.join(dir, 'blocked-rollback.db');
    const backupPath = path.join(dir, 'blocked-rollback.pre.bak');

    await initializeStorageFile(dbPath, { targetMigrationId: '20261022171330_AddReceiverReports' });

    const seed = new DatabaseSync(dbPath);
    try {
      seed.prepare('INSERT INTO hub_instance (id, instance_id, created_at) VALUES (2, ?, ?);')
        .run(crypto.randomUUID(), '2026-10-22T18:01:00.000Z');
    } finally {
      seed.close();
    }

    // Hold a shared read transaction open so upgrade fails in StorageInitializer backfill AND
    // exclusive rollback restore is rejected with RestoreTargetBusy without masking primaryError.
    const reader = new DatabaseSync(dbPath, { readOnly: true });
    try {
      reader.exec('BEGIN DEFERRED;');
      reader.prepare('SELECT COUNT(*) AS c FROM hub_instance;').get();

      await assert.rejects(
        () => initializeStorageFile(dbPath, {
          backupBeforeUpgrade: true,
          backupPath,
          rollbackOnFailure: true,
          exclusiveLockTimeoutMs: 0,
        }),
        (err) =>
          err instanceof MigrationError &&
          err.code === MIGRATION_ERROR_CODES.InconsistentHubInstance &&
          err.restoredFromBackup === false &&
          err.backupPath === backupPath &&
          err.rollbackError instanceof MigrationError &&
          err.rollbackError.code === MIGRATION_ERROR_CODES.RestoreTargetBusy,
      );

      assert.equal(verifyDatabaseBackup(backupPath).appliedCount, 7);
    } finally {
      if (reader.isTransaction) reader.exec('ROLLBACK;');
      reader.close();
    }

    // Once reader closes, manual restore from the preserved backup succeeds.
    await restoreDatabaseBackup(backupPath, dbPath);
    const restoredDb = new DatabaseSync(dbPath, { readOnly: true });
    try {
      assert.equal(getAppliedMigrations(restoredDb).applied.length, 7);
    } finally {
      restoredDb.close();
    }
  });
});

test('standalone applyMigrations reads plan and applies inside one BEGIN IMMEDIATE boundary across concurrent threads', async () => {
  await withTempDir(async (dir) => {
    const dbPath = path.join(dir, 'concurrent.db');
    const migrationsIndexUrl = new URL('../../src/storage/migrations/index.mjs', import.meta.url).href;

    const workerScript = `
      import { parentPort, workerData } from 'node:worker_threads';
      import { DatabaseSync } from 'node:sqlite';
      import { applyMigrations } from ${JSON.stringify(migrationsIndexUrl)};

      const db = new DatabaseSync(workerData.dbPath, { timeout: 5000 });
      db.exec('PRAGMA busy_timeout = 5000;');
      db.exec('PRAGMA foreign_keys = ON;');
      db.exec('BEGIN IMMEDIATE;');
      parentPort.postMessage('locked');
      // Hold the write lock briefly while applying migrations so the main thread blocks on BEGIN IMMEDIATE.
      Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 120);
      const res = applyMigrations(db);
      db.exec('COMMIT;');
      db.close();
      parentPort.postMessage({ done: true, appliedCount: res.appliedNow.length });
    `;

    const worker = new Worker(workerScript, { eval: true, workerData: { dbPath } });
    await new Promise((resolve, reject) => {
      worker.once('error', reject);
      worker.once('message', (msg) => {
        if (msg === 'locked') resolve();
      });
    });

    const db2 = new DatabaseSync(dbPath, { timeout: 5000 });
    let result2;
    try {
      db2.exec('PRAGMA busy_timeout = 5000;');
      // Standalone applyMigrations enters BEGIN IMMEDIATE before reading getMigrationPlan, so it waits
      // for the worker commit and then observes all 55 migrations already applied cleanly.
      result2 = applyMigrations(db2);
    } finally {
      db2.close();
    }

    const workerResult = await new Promise((resolve, reject) => {
      worker.once('error', reject);
      worker.once('message', resolve);
    });
    await worker.terminate();

    assert.equal(workerResult.appliedCount, 55);
    assert.equal(result2.appliedNow.length, 0);
    assert.equal(result2.alreadyAppliedCount, 55);
  });
});

test('createDatabaseBackup beforeCommit and restoreDatabaseBackup beforeSwap/signal abort preserve target DB and clean stage files', async () => {
  await withTempDir(async (dir) => {
    const targetPath = path.join(dir, 'target.db');
    await initializeStorageFile(targetPath);

    const seededDb = new DatabaseSync(targetPath);
    try {
      seededDb.exec('PRAGMA journal_mode = WAL;');
      seededDb.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(
        crypto.randomUUID(),
        'BeforeTeam',
        '2026-12-01T00:00:00.000Z',
      );
    } finally {
      seededDb.close();
    }

    const abortedBackupPath = path.join(dir, 'aborted-backup.db');
    await assert.rejects(
      () => createDatabaseBackup(targetPath, abortedBackupPath, {
        beforeCommit: async () => {
          throw new Error('simulated lock lost before backup commit');
        },
      }),
      /simulated lock lost before backup commit/,
    );
    assert.equal(fs.existsSync(abortedBackupPath), false);

    const goodBackupPath = path.join(dir, 'good-backup.db');
    await createDatabaseBackup(targetPath, goodBackupPath);

    const liveDb = new DatabaseSync(targetPath);
    try {
      liveDb.exec('PRAGMA journal_mode = WAL;');
      liveDb.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(
        crypto.randomUUID(),
        'AfterTeam',
        '2026-12-01T00:01:00.000Z',
      );
    } finally {
      liveDb.close();
    }

    // Case 1: beforeSwap rejects after Stage 3 verification.
    await assert.rejects(
      () => restoreDatabaseBackup(goodBackupPath, targetPath, {
        beforeSwap: async ({ stagedPath }) => {
          assert.equal(fs.existsSync(stagedPath), true);
          throw new Error('simulated lock lost before restore swap');
        },
      }),
      /simulated lock lost before restore swap/,
    );

    // Case 2: AbortController signal aborts inside beforeSwap right before Stage 4 target swap.
    const controller = new AbortController();
    await assert.rejects(
      () => restoreDatabaseBackup(goodBackupPath, targetPath, {
        signal: controller.signal,
        beforeSwap: async ({ stagedPath }) => {
          assert.equal(fs.existsSync(stagedPath), true);
          controller.abort(new Error('maintenance aborted right before swap'));
        },
      }),
      (err) => err instanceof Error,
    );

    // No leftover restore stage or pre-restore backup files in target dir; target WAL data intact.
    const dirEntries = fs.readdirSync(dir);
    assert.deepEqual(
      dirEntries.filter((name) => name.includes('.restore-stage-') || name.includes('.pre-restore-')),
      [],
    );
    assert.equal(fs.existsSync(goodBackupPath), true);

    const verifyLive = new DatabaseSync(targetPath, { readOnly: true });
    try {
      const rows = verifyLive.prepare('SELECT name FROM teams ORDER BY name ASC').all();
      assert.deepEqual(rows.map((r) => r.name), ['AfterTeam', 'BeforeTeam']);
    } finally {
      verifyLive.close();
    }
  });
});
