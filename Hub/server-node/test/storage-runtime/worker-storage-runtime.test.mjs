import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import crypto from 'node:crypto';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import test from 'node:test';
import {
  INSTANCE_LOCK_FILE,
  POSIX_SECURITY_BACKEND,
  TenantRuntimeError,
  acquireInstanceLock,
} from '../../src/tenant/index.mjs';
import {
  LATEST_MIGRATION_ID,
  MIGRATIONS,
  MIGRATION_ERROR_CODES,
  MigrationError,
  getAppliedMigrations,
  initializeStorageFile,
  isStorageReady,
} from '../../src/storage/migrations/index.mjs';
import {
  WorkerStorageRuntime,
  assertIsolatedBackupPath,
  resolveTenantDatabasePath,
} from '../../src/storage/runtime/index.mjs';

const runtimeIndexUrl = new URL('../../src/storage/runtime/index.mjs', import.meta.url).href;
const tenantIndexUrl = new URL('../../src/tenant/index.mjs', import.meta.url).href;

/**
 * Explicit test-only directory/file security backend used solely to exercise storage runtime
 * behavior on hosts where Windows NTFS DACL backend is not yet wired, without weakening
 * real Windows fail-closed checks when `securityBackend` is omitted.
 */
const TEST_CROSS_PLATFORM_SECURITY_BACKEND = process.platform === 'win32'
  ? Object.freeze({
      platform: 'win32',
      supported: true,
      ensurePrivateDirectory(dirPath) {
        const resolved = path.resolve(dirPath);
        fs.mkdirSync(resolved, { recursive: true });
        return resolved;
      },
      validatePrivateFilePermissions() {},
      createExclusiveProtectedFile(filePath, contents) {
        fs.writeFileSync(filePath, contents, { flag: 'wx', encoding: 'utf8' });
      },
    })
  : POSIX_SECURITY_BACKEND;

async function withTempDir(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-storage-runtime-'));
  try {
    return await fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

function createControllableLock(dataDir, role = 'tenant-worker', tenantId = null) {
  fs.mkdirSync(dataDir, { recursive: true });
  const lockPath = path.join(dataDir, INSTANCE_LOCK_FILE);
  if (!fs.existsSync(lockPath)) {
    fs.writeFileSync(lockPath, '', 'utf8');
  }
  let fakeProc = null;

  class ControlledHolder extends EventEmitter {
    constructor() {
      super();
      this.pid = 424242;
      this.exitCode = null;
      this.signalCode = null;
      this.stdin = {
        destroyed: false,
        end: () => {
          this.exitCode = 0;
          this.emit('exit', 0, null);
          this.emit('close', 0, null);
        },
      };
    }
    kill(sig = 'SIGKILL') {
      this.exitCode = null;
      this.signalCode = sig;
      this.emit('exit', null, sig);
      this.emit('close', null, sig);
      return true;
    }
    simulateCrash() {
      this.exitCode = 137;
      this.emit('exit', 137, 'SIGKILL');
      this.emit('close', 137, 'SIGKILL');
    }
  }

  return acquireInstanceLock(dataDir, {
    role,
    tenantId,
    _spawnHolder: async () => {
      fakeProc = new ControlledHolder();
      return { process: fakeProc, mechanism: 'controlled-test-holder' };
    },
  }).then((lock) => ({
    lock,
    simulateLoss: () => fakeProc.simulateCrash(),
  }));
}

function seedLegacyCSharpLikeDb(dbPath, targetMigrationId = '20261107080611_AddReceiverQuotas') {
  return initializeStorageFile(dbPath, { targetMigrationId }).then((seedInfo) => {
    const teamId = crypto.randomUUID();
    const agentId = crypto.randomUUID();
    const projectId = crypto.randomUUID();
    const branchId = crypto.randomUUID();
    const msgId = crypto.randomUUID();

    const db = new DatabaseSync(dbPath);
    try {
      db.exec('PRAGMA foreign_keys = ON;');
      db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
        .run(teamId, 'CSharp Legacy Team', '2026-11-07T08:00:00.000Z');
      db.prepare(
        'INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version, show_thoughts) VALUES (?, ?, ?, ?, ?, ?, 0, 2, 1);',
      ).run(agentId, teamId, 'Codex', 'developer', '', '["messages.send"]');
      db.prepare(
        'INSERT INTO team_roles (team_id, role_key, display_name, prompt, permission_preset, built_in, version, created_at, updated_at) VALUES (?, ?, ?, ?, ?, 1, 1, ?, ?);',
      ).run(teamId, 'developer', '开发', '', 'collaborate', '2026-11-07T08:00:00.000Z', '2026-11-07T08:00:00.000Z');
      db.prepare(
        `INSERT INTO projects (
           id, team_id, name, execution_approval, review_policy, version, created_at,
           conversation_kind, active_branch_id, branch_revision,
           dispatch_paused, allow_harness_acceptance_requests, notify_unmentioned_members,
           idle_close_minutes, switch_harness_on_branch_view
         ) VALUES (?, ?, ?, 'not_required', 'flexible', 1, ?, 'group', ?, 1, 0, 1, 0, 30, 0);`,
      ).run(projectId, teamId, 'Legacy Group', '2026-11-07T08:00:00.000Z', branchId);
      // Use zero GUID membership_id to exercise StorageInitializer.InitializeCoreAsync backfill parity.
      db.prepare(
        `INSERT INTO project_members (
           project_id, agent_id, joined_at, added_by_principal_id, membership_id
         ) VALUES (?, ?, ?, 'local-user', '00000000-0000-0000-0000-000000000000');`,
      ).run(projectId, agentId, '2026-11-07T08:00:00.000Z');
      db.prepare(
        `INSERT INTO conversation_branches (
           project_id, branch_id, ordinal, custom_title, auto_title,
           created_at, created_by_principal_id, activated_at, message_count, version
         ) VALUES (?, ?, 1, NULL, NULL, ?, 'local-user', ?, 1, 1);`,
      ).run(projectId, branchId, '2026-11-07T08:00:00.000Z', '2026-11-07T08:00:00.000Z');
      db.prepare(
        `INSERT INTO messages (
           id, project_id, author_principal_id, author_agent_id, branch_id,
           kind, body, client_message_id, mentions_json, created_at
         ) VALUES (?, ?, 'local-user', NULL, ?, 'text', ?, 'legacy-msg-1', '[]', ?);`,
      ).run(msgId, projectId, branchId, '   \n  Hello C#   World\t!  ', '2026-11-07T08:01:00.000Z');
    } finally {
      db.close();
    }

    return { ...seedInfo, teamId, agentId, projectId, branchId };
  });
}

test('WorkerStorageRuntime fails closed with WINDOWS_ACL_UNSUPPORTED when win32 lacks verified ACL backend', async () => {
  await withTempDir(async (tmp) => {
    const winTenantDir = path.join(tmp, 'win-tenant');
    const runtime = new WorkerStorageRuntime({
      dataDir: winTenantDir,
      tenantId: crypto.randomUUID(),
      platform: 'win32',
    });

    await assert.rejects(
      () => runtime.start(),
      (err) => err instanceof TenantRuntimeError && err.code === 'WINDOWS_ACL_UNSUPPORTED',
    );
    assert.equal(runtime.state, 'failed');
    assert.equal(fs.existsSync(winTenantDir), false, 'Must fail closed before creating directories or DB files on win32');
    await runtime.close();
    assert.equal(runtime.state, 'closed');
  });
});

test('path resolution and isolation checks reject sidecars, reserved files, key dirs, cross-tenant dirs, and gateway sentinel', async () => {
  await withTempDir(async (tmp) => {
    const tenantDir = path.join(tmp, 'root', 'tenants', '11111111111141118111111111111111');
    const otherTenantDir = path.join(tmp, 'root', 'tenants', '22222222222242228222222222222222');
    const gatewayRoot = path.join(tmp, 'root');
    fs.mkdirSync(tenantDir, { recursive: true });
    fs.mkdirSync(otherTenantDir, { recursive: true });

    const dbPath = resolveTenantDatabasePath(tenantDir);
    assert.equal(dbPath, path.join(tenantDir, 'harnesshub.db'));

    for (const badName of ['../escape.db', 'sub/foo.db', ':memory:', 'file:x', 'harnesshub.db-wal', 'server-instance.lock', 'desktop-access-token']) {
      assert.throws(
        () => resolveTenantDatabasePath(tenantDir, badName),
        (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
      );
    }

    const fakeRegistry = {
      dataDirectory: gatewayRoot,
      directoryFor: (t) => path.join(gatewayRoot, 'tenants', t.tenant_id.replaceAll('-', '')),
      snapshot: () => [
        { tenant_id: '11111111-1111-4111-8111-111111111111' },
        { tenant_id: '22222222-2222-4222-8222-222222222222' },
      ],
    };

    for (const badBackup of [
      dbPath,
      `${dbPath}-wal`,
      path.join(tenantDir, 'server-instance.lock'),
      path.join(tenantDir, 'desktop-access-token'),
      path.join(gatewayRoot, 'tenants.json'),
      path.join(gatewayRoot, 'harnesshub.db'),
      path.join(gatewayRoot, 'backup-in-root.db'),
      path.join(gatewayRoot, 'tenants', 'harnesshub-decision-keys', 'abc.key'),
      path.join(gatewayRoot, 'tenants', 'harnesshub-key-vault-keys', 'abc.key'),
      path.join(otherTenantDir, 'harnesshub.db'),
      path.join(otherTenantDir, 'backup.db'),
    ]) {
      assert.throws(
        () => assertIsolatedBackupPath(badBackup, {
          role: 'destinationPath',
          tenantDir,
          databasePath: dbPath,
          tenantId: '11111111-1111-4111-8111-111111111111',
          registry: fakeRegistry,
        }),
        (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
      );
    }

    // Backups under tenant's own backups/ folder or an external backup directory are allowed.
    const validInternal = assertIsolatedBackupPath(path.join(tenantDir, 'backups', 'snap.db'), {
      role: 'destinationPath',
      tenantDir,
      databasePath: dbPath,
      tenantId: '11111111-1111-4111-8111-111111111111',
      registry: fakeRegistry,
    });
    assert.equal(validInternal, path.join(tenantDir, 'backups', 'snap.db'));

    if (process.platform !== 'win32') {
      const linkPath = path.join(tmp, 'link-dir');
      fs.symlinkSync(tenantDir, linkPath);
      assert.throws(
        () => resolveTenantDatabasePath(linkPath),
        (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
      );
    }
  });
});

test('WorkerStorageRuntime handles startup coalescing, C#-compatible upgrade, explicit read/write sessions, and clean close draining', async () => {
  await withTempDir(async (tmp) => {
    const tenantId = crypto.randomUUID();
    const tenantDir = path.join(tmp, 'tenant-a');
    fs.mkdirSync(tenantDir, { recursive: true });
    const dbPath = path.join(tenantDir, 'harnesshub.db');

    const seeded = await seedLegacyCSharpLikeDb(dbPath);
    const { lock } = await createControllableLock(tenantDir, 'tenant-worker', tenantId);

    const runtime = new WorkerStorageRuntime({
      dataDir: tenantDir,
      tenantId,
      instanceLock: lock,
      acquireLock: false,
      backupBeforeUpgrade: true,
      securityBackend: TEST_CROSS_PLATFORM_SECURITY_BACKEND,
    });

    try {
      // Refuses reads/writes before initialization completes.
      assert.equal((await runtime.getReadiness({ probe: false })).ready, false);
      await assert.rejects(
        () => runtime.withRead(() => {}),
        (err) => err instanceof TenantRuntimeError && err.code === 'SERVICE_UNREACHABLE',
      );

      // Concurrent startup coalesces cleanly.
      const [start1, start2] = await Promise.all([runtime.start(), runtime.start()]);
      assert.equal(start1, start2);
      assert.ok(start1.backupPath && fs.existsSync(start1.backupPath));
      assert.equal(runtime.hubInstanceId, seeded.hubInstanceId);

      const readiness = await runtime.getReadiness();
      assert.equal(readiness.ready, true);
      assert.equal(readiness.status, 'ready');
      assert.equal(readiness.database, 'ready');
      assert.equal(readiness.tenant_id, tenantId);
      assert.equal(readiness.hub_instance_id, seeded.hubInstanceId);

      // Verify C#-compatible upgrade + all 3 backfills applied accurately.
      const upgraded = await runtime.withRead((db) => {
        const { applied } = getAppliedMigrations(db);
        const member = db.prepare('SELECT membership_id FROM project_members WHERE project_id = ?;').get(seeded.projectId);
        const branch = db.prepare('SELECT auto_title FROM conversation_branches WHERE branch_id = ?;').get(seeded.branchId);
        const agent = db.prepare('SELECT role FROM agents WHERE id = ?;').get(seeded.agentId);
        return {
          appliedCount: applied.length,
          latestId: applied[applied.length - 1].migrationId,
          latestProductVersion: applied[applied.length - 1].productVersion,
          membershipId: member.membership_id,
          autoTitle: branch.auto_title,
          agentRole: agent.role,
          readyCheck: isStorageReady(db),
        };
      });
      assert.equal(upgraded.appliedCount, MIGRATIONS.length);
      assert.equal(upgraded.latestId, LATEST_MIGRATION_ID);
      assert.equal(upgraded.latestProductVersion, '10.0.13');
      assert.notEqual(upgraded.membershipId, '00000000-0000-0000-0000-000000000000');
      assert.equal(upgraded.autoTitle, 'Hello C# World !');
      assert.equal(upgraded.agentRole, '');
      assert.equal(upgraded.readyCheck.ready, true);

      // Guarded online backup while runtime holds lock respects isolated directory checks.
      const runtimeBackupPath = path.join(tenantDir, 'backups', 'online-snap.db');
      const onlineBackup = await runtime.backupTo(runtimeBackupPath);
      assert.equal(onlineBackup.destinationPath, runtimeBackupPath);
      assert.equal(fs.existsSync(runtimeBackupPath), true);

      // Explicit session acquisition via session accessor: rollback leaves DB untouched, commit persists.
      const accessor = runtime.getSessionAccessor();
      const rolledBackId = crypto.randomUUID();
      {
        await using s1 = await accessor.beginWrite();
        s1.db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
          .run(rolledBackId, 'Should Roll Back', '2026-12-01T00:00:00.000Z');
        // Exiting await using without commit() invokes close() -> atomic ROLLBACK.
      }
      const afterDispose = await accessor.withRead((db) =>
        db.prepare('SELECT id FROM teams WHERE id = ?;').get(rolledBackId));
      assert.equal(afterDispose, undefined);

      const committedId = crypto.randomUUID();
      const s2 = await accessor.beginWrite();
      s2.db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
        .run(committedId, 'Committed Team', '2026-12-01T00:00:00.000Z');
      await s2.commit();
      await s2.close();

      // In-flight write drains cleanly during graceful close while rejecting new operations immediately.
      let releaseSlowWrite;
      const slowWriteStarted = new Promise((r) => {
        // resolved below
        releaseSlowWrite = r;
      });
      const slowWrite = runtime.withWrite(async (db, { assertWritable }) => {
        releaseSlowWrite();
        await new Promise((r) => setTimeout(r, 40));
        assertWritable();
        db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
          .run(crypto.randomUUID(), 'Drained Gracefully', '2026-12-01T00:00:00.000Z');
      });
      await slowWriteStarted;

      const closePromise = runtime.close({ drainTimeoutMs: 2000 });
      await assert.rejects(
        () => runtime.withRead(() => {}),
        (err) => err instanceof TenantRuntimeError && err.code === 'SERVICE_UNREACHABLE',
      );
      await slowWrite;
      await closePromise;
      assert.equal(runtime.state, 'closed');
      assert.equal(runtime.activeOperationCount, 0);

      // Verify drained write landed cleanly on disk.
      const verifyDb = new DatabaseSync(dbPath, { readOnly: true });
      try {
        const count = verifyDb.prepare('SELECT COUNT(*) AS c FROM teams;').get().c;
        assert.equal(count, 3);
      } finally {
        verifyDb.close();
      }
    } finally {
      await runtime.close({ forceAbort: true }).catch(() => {});
      await lock.release().catch(() => {});
    }
  });
});

test('WorkerStorageRuntime refuses commits and forces rollback when instanceLock is lost or drain times out', async () => {
  await withTempDir(async (tmp) => {
    // Part A: Unexpected lock loss mid-write rolls back BEGIN IMMEDIATE before COMMIT
    const tenantDirA = path.join(tmp, 'tenant-lock-loss');
    const tenantIdA = crypto.randomUUID();
    const { lock: lockA, simulateLoss } = await createControllableLock(tenantDirA, 'tenant-worker', tenantIdA);
    const runtimeA = new WorkerStorageRuntime({
      dataDir: tenantDirA,
      tenantId: tenantIdA,
      instanceLock: lockA,
      acquireLock: false,
      securityBackend: TEST_CROSS_PLATFORM_SECURITY_BACKEND,
    });

    await runtimeA.start();

    await assert.rejects(
      () => runtimeA.withWrite(async (db) => {
        db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
          .run(crypto.randomUUID(), 'Must Rollback On Lock Loss', '2026-12-01T00:00:00.000Z');
        simulateLoss();
        await new Promise((r) => setTimeout(r, 10));
        // Deliberately return normally to verify pre-COMMIT lock verification catches it.
        return 'swallowed';
      }),
      (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
    );

    const inspectA = new DatabaseSync(runtimeA.databasePath, { readOnly: true });
    try {
      assert.equal(inspectA.prepare('SELECT COUNT(*) AS c FROM teams;').get().c, 0);
    } finally {
      inspectA.close();
    }

    await assert.rejects(
      () => runtimeA.withWrite(() => {}),
      (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
    );
    await runtimeA.close({ forceAbort: true });

    // Part B: Explicit open write session past close() drainTimeoutMs is aborted & rolled back
    const tenantDirB = path.join(tmp, 'tenant-timeout-drain');
    const { lock: lockB } = await createControllableLock(tenantDirB, 'tenant-worker', crypto.randomUUID());
    const runtimeB = new WorkerStorageRuntime({
      dataDir: tenantDirB,
      instanceLock: lockB,
      acquireLock: false,
      drainTimeoutMs: 40,
      securityBackend: TEST_CROSS_PLATFORM_SECURITY_BACKEND,
    });
    await runtimeB.start();

    const stalledSession = await runtimeB.beginWrite();
    stalledSession.db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
      .run(crypto.randomUUID(), 'Stalled Uncommitted Row', '2026-12-01T00:00:00.000Z');

    await runtimeB.close({ drainTimeoutMs: 40 });
    await assert.rejects(
      () => stalledSession.commit(),
      (err) => err instanceof TenantRuntimeError && err.code === 'SERVICE_UNREACHABLE',
    );

    const inspectB = new DatabaseSync(runtimeB.databasePath, { readOnly: true });
    try {
      assert.equal(inspectB.prepare('SELECT COUNT(*) AS c FROM teams;').get().c, 0);
    } finally {
      inspectB.close();
      await lockB.release();
    }
  });
});

test('WorkerStorageRuntime pre-upgrade backup rolls back cleanly on migration FK error and refuses rollback if lock is lost', async () => {
  await withTempDir(async (tmp) => {
    const dir = path.join(tmp, 'fk-rollback-tenant');
    fs.mkdirSync(dir, { recursive: true });
    const dbPath = path.join(dir, 'harnesshub.db');

    // Seed legacy DB + inject an orphan FK violation so upgrade with verifyForeignKeys: true fails cleanly.
    const seeded = await seedLegacyCSharpLikeDb(dbPath, '20261107080611_AddReceiverQuotas');
    const badDb = new DatabaseSync(dbPath);
    try {
      badDb.exec('PRAGMA foreign_keys = OFF;');
      badDb.prepare(
        'INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version, show_thoughts) VALUES (?, ?, ?, ?, ?, ?, 0, 1, 1);',
      ).run(crypto.randomUUID(), crypto.randomUUID(), 'Orphan', 'developer', '', '[]');
    } finally {
      badDb.close();
    }

    const { lock } = await createControllableLock(dir, 'tenant-worker', crypto.randomUUID());
    const runtime = new WorkerStorageRuntime({
      dataDir: dir,
      instanceLock: lock,
      acquireLock: false,
      backupBeforeUpgrade: true,
      verifyForeignKeys: true,
      securityBackend: TEST_CROSS_PLATFORM_SECURITY_BACKEND,
    });

    await assert.rejects(
      () => runtime.start(),
      (err) =>
        err instanceof MigrationError &&
        err.code === MIGRATION_ERROR_CODES.ForeignKeyViolation &&
        err.restoredFromBackup === true &&
        Boolean(err.backupPath) &&
        fs.existsSync(err.backupPath),
    );
    assert.equal(runtime.state, 'failed');

    // Legacy DB was restored atomically to exact pre-upgrade 36-migration state.
    const checkDb = new DatabaseSync(dbPath, { readOnly: true });
    try {
      const { applied } = getAppliedMigrations(checkDb);
      assert.equal(applied.length, 36);
      assert.equal(checkDb.prepare('SELECT role FROM agents WHERE id = ?;').get(seeded.agentId).role, 'developer');
    } finally {
      checkDb.close();
      await runtime.close({ forceAbort: true });
      await lock.release();
    }

    // Part B: If lock is lost mid-upgrade after pre-upgrade backup was captured, runtime must
    // abort commit AND refuse post-lock-loss rollback writes while preserving backupPath & error.
    const dirB = path.join(tmp, 'lock-loss-upgrade-tenant');
    fs.mkdirSync(dirB, { recursive: true });
    const dbPathB = path.join(dirB, 'harnesshub.db');
    await seedLegacyCSharpLikeDb(dbPathB, '20261107080611_AddReceiverQuotas');

    const { lock: lockB, simulateLoss: simulateLossB } = await createControllableLock(dirB, 'tenant-worker', crypto.randomUUID());
    let triggeredWriteLoss = false;
    const runtimeB = new WorkerStorageRuntime({
      dataDir: dirB,
      instanceLock: lockB,
      acquireLock: false,
      backupBeforeUpgrade: true,
      securityBackend: TEST_CROSS_PLATFORM_SECURITY_BACKEND,
      openDatabase(targetPath, opts) {
        const realDb = new DatabaseSync(targetPath, opts);
        if (!opts.readOnly && !triggeredWriteLoss) {
          const origExec = realDb.exec.bind(realDb);
          return {
            get isTransaction() { return realDb.isTransaction; },
            get isOpen() { return realDb.isOpen; },
            prepare: (sql) => realDb.prepare(sql),
            exec: (sql) => {
              if (!triggeredWriteLoss && String(sql).includes('__EFMigrationsHistory')) {
                triggeredWriteLoss = true;
                simulateLossB();
              }
              return origExec(sql);
            },
            close: () => realDb.close(),
          };
        }
        return realDb;
      },
    });

    await assert.rejects(
      () => runtimeB.start(),
      (err) =>
        err instanceof TenantRuntimeError &&
        err.code === 'INSTANCE_LOCK_LOST' &&
        err.restoredFromBackup === false &&
        err.rollbackError?.code === 'INSTANCE_LOCK_LOST' &&
        Boolean(err.backupPath) &&
        fs.existsSync(err.backupPath),
    );
    assert.equal(runtimeB.state, 'failed');

    const checkDbB = new DatabaseSync(dbPathB, { readOnly: true });
    try {
      assert.equal(getAppliedMigrations(checkDbB).applied.length, 36);
    } finally {
      checkDbB.close();
      await runtimeB.close({ forceAbort: true });
    }
  });
});

test('OS-locked child process and WorkerStorageRuntime coordinate isolation across cross-platform spawn', async () => {
  await withTempDir(async (tmp) => {
    const dir = path.join(tmp, 'child-runtime');
    fs.mkdirSync(dir, { recursive: true });
    const tenantId = crypto.randomUUID();
    const { lock } = await createControllableLock(dir, 'tenant-worker', tenantId);
    const runtime = new WorkerStorageRuntime({
      dataDir: dir,
      tenantId,
      instanceLock: lock,
      acquireLock: false,
      securityBackend: TEST_CROSS_PLATFORM_SECURITY_BACKEND,
    });
    await runtime.start();

    try {
      // Spawn an external Node child process verifying it cannot acquire server-instance.lock
      // while the parent runtime holds it? Only when real OS lock is held (POSIX/Windows acquireInstanceLock).
      const probeScript = `
        import { WorkerStorageRuntime } from ${JSON.stringify(runtimeIndexUrl)};
        const r = new WorkerStorageRuntime({
          dataDir: ${JSON.stringify(dir)},
          tenantId: ${JSON.stringify(tenantId)},
          acquireLock: false,
        });
        try {
          await r.start();
          process.exit(2);
        } catch (err) {
          process.stdout.write(JSON.stringify({ code: err?.code ?? null }));
          process.exit(0);
        }
      `;
      const child = spawn(process.execPath, ['--input-type=module', '-e', probeScript], {
        stdio: ['ignore', 'pipe', 'pipe'],
      });
      let out = '';
      child.stdout.on('data', (c) => { out += c.toString('utf8'); });
      const code = await new Promise((resolve) => child.once('exit', resolve));
      assert.equal(code, 0);
      const parsed = JSON.parse(out);
      assert.ok(
        parsed.code === 'INSTANCE_LOCK_LOST' || parsed.code === 'WINDOWS_ACL_UNSUPPORTED',
        `Unexpected error code from unlocked child runtime: ${parsed.code}`,
      );

      // Even verify real acquireInstanceLock contention in isolated child when using default acquireInstanceLock on real dir
      const realDir = path.join(tmp, 'real-os-lock-dir');
      const realLock = await acquireInstanceLock(realDir, { role: 'maintenance', tenantId });
      try {
        const lockRaceScript = `
          import { acquireInstanceLock } from ${JSON.stringify(tenantIndexUrl)};
          try {
            await acquireInstanceLock(${JSON.stringify(realDir)}, { role: 'tenant-worker', tenantId: ${JSON.stringify(tenantId)} });
            process.exit(2);
          } catch (err) {
            process.stdout.write(JSON.stringify({ code: err?.code ?? null }));
            process.exit(0);
          }
        `;
        const child2 = spawn(process.execPath, ['--input-type=module', '-e', lockRaceScript], {
          stdio: ['ignore', 'pipe', 'pipe'],
        });
        let out2 = '';
        child2.stdout.on('data', (c) => { out2 += c.toString('utf8'); });
        const code2 = await new Promise((resolve) => child2.once('exit', resolve));
        assert.equal(code2, 0);
        assert.equal(JSON.parse(out2).code, 'INSTANCE_LOCKED');
      } finally {
        await realLock.release();
      }
    } finally {
      await runtime.close();
      await lock.release();
    }
  });
});
