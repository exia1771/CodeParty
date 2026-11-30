import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import crypto from 'node:crypto';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import test from 'node:test';
import { TENANT_PROTOCOL } from '../../src/contracts/constants.mjs';
import {
  INSTANCE_LOCK_FILE,
  TenantRuntimeError,
  UNSUPPORTED_WINDOWS_SECURITY_BACKEND,
  acquireInstanceLock,
  createDesktopTenantToken,
  createEphemeralWorkerCertificate,
  findAvailableLoopbackPort,
  resolveSecurityBackend,
  writeProtectedFile,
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
  startStorageWorkerHost,
} from '../../src/storage/runtime/index.mjs';

const hostSecurityBackend = resolveSecurityBackend();
const hostSecuritySupported = Boolean(hostSecurityBackend?.supported);
const windowsHostCredSkip = hostSecuritySupported
  ? false
  : 'Requires verified host private-state security backend (WINDOWS_ACL_UNSUPPORTED)';

const runtimeIndexUrl = new URL('../../src/storage/runtime/index.mjs', import.meta.url).href;
const tenantIndexUrl = new URL('../../src/tenant/index.mjs', import.meta.url).href;

/**
 * When the active host provides a real private-state security backend (POSIX or Windows NTFS DACL),
 * pass NO override so tests exercise genuine OS security checks without stubbing. Only on legacy
 * pre-ACL checkouts where `resolveSecurityBackend().supported === false` do non-credential storage/lock
 * unit tests supply an explicit unverified directory helper so SQLite unit behavior remains testable.
 */
const UNIT_STORAGE_SECURITY_OPTIONS = hostSecuritySupported
  ? {}
  : Object.freeze({
      securityBackend: Object.freeze({
        platform: 'win32',
        supported: false,
        ensurePrivateDirectory(dirPath) {
          const resolved = path.resolve(dirPath);
          fs.mkdirSync(resolved, { recursive: true });
          return resolved;
        },
      }),
    });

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
    // Subcase 1: Explicitly injected unsupported Windows security backend fails closed on both pre-ACL & NTFS-ACL hosts.
    const winTenantDirA = path.join(tmp, 'win-tenant-unsupported-backend');
    const runtimeA = new WorkerStorageRuntime({
      dataDir: winTenantDirA,
      tenantId: crypto.randomUUID(),
      platform: 'win32',
      securityBackend: UNSUPPORTED_WINDOWS_SECURITY_BACKEND,
    });

    try {
      await assert.rejects(
        () => runtimeA.start(),
        (err) => err instanceof TenantRuntimeError && err.code === 'WINDOWS_ACL_UNSUPPORTED',
      );
      assert.equal(runtimeA.state, 'failed');
      assert.equal(fs.existsSync(winTenantDirA), false, 'Must fail closed before creating directories or DB files');
    } finally {
      await runtimeA.close({ forceAbort: true }).catch(() => {});
    }
    assert.equal(runtimeA.state, 'closed');

    // Subcase 2: Disabling Windows NTFS DACL backend (`windowsBackendAvailable: false`) fails closed without leaving locks or files.
    const disabledBackend = resolveSecurityBackend({ platform: 'win32', windowsBackendAvailable: false });
    assert.equal(disabledBackend.supported, false);
    assert.equal(disabledBackend, UNSUPPORTED_WINDOWS_SECURITY_BACKEND);

    const winTenantDirB = path.join(tmp, 'win-tenant-disabled-option');
    const runtimeB = new WorkerStorageRuntime({
      dataDir: winTenantDirB,
      tenantId: crypto.randomUUID(),
      platform: 'win32',
      windowsBackendAvailable: false,
    });

    try {
      await assert.rejects(
        () => runtimeB.start(),
        (err) => err instanceof TenantRuntimeError && err.code === 'WINDOWS_ACL_UNSUPPORTED',
      );
      assert.equal(runtimeB.state, 'failed');
      assert.equal(fs.existsSync(winTenantDirB), false, 'Must fail closed before creating directories or locks');
    } finally {
      await runtimeB.close({ forceAbort: true }).catch(() => {});
    }
    assert.equal(runtimeB.state, 'closed');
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
      ...UNIT_STORAGE_SECURITY_OPTIONS,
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
      ...UNIT_STORAGE_SECURITY_OPTIONS,
    });

    try {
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
    } finally {
      await runtimeA.close({ forceAbort: true }).catch(() => {});
      await lockA.release().catch(() => {});
    }

    // Part B: Explicit open write session past close() drainTimeoutMs is aborted & rolled back
    const tenantDirB = path.join(tmp, 'tenant-timeout-drain');
    const { lock: lockB } = await createControllableLock(tenantDirB, 'tenant-worker', crypto.randomUUID());
    const runtimeB = new WorkerStorageRuntime({
      dataDir: tenantDirB,
      instanceLock: lockB,
      acquireLock: false,
      drainTimeoutMs: 40,
      ...UNIT_STORAGE_SECURITY_OPTIONS,
    });

    try {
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
      }
    } finally {
      await runtimeB.close({ forceAbort: true }).catch(() => {});
      await lockB.release().catch(() => {});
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
      ...UNIT_STORAGE_SECURITY_OPTIONS,
    });

    try {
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
      }
    } finally {
      await runtime.close({ forceAbort: true }).catch(() => {});
      await lock.release().catch(() => {});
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
      ...UNIT_STORAGE_SECURITY_OPTIONS,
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

    try {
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
      }
    } finally {
      await runtimeB.close({ forceAbort: true }).catch(() => {});
      await lockB.release().catch(() => {});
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
      ...UNIT_STORAGE_SECURITY_OPTIONS,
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

test('WorkerStorageRuntime startup failure rollback aborts safely when lock is lost before swap', async () => {
    await withTempDir(async (tmp) => {
      const dataDir = path.join(tmp, 'tenant-rollback-lock-loss');
      const dbPath = resolveTenantDatabasePath(dataDir);
      const backupPath = path.join(tmp, 'backups', 'pre-upgrade.db');
      const tenantId = crypto.randomUUID();
      const { lock, simulateLoss } = await createControllableLock(dataDir, 'tenant-worker', tenantId);
      const seed = await seedLegacyCSharpLikeDb(dbPath, '20261107080611_AddReceiverQuotas');

      let intercepted = false;
      const runtime = new WorkerStorageRuntime({
        dataDir,
        tenantId,
        instanceLock: lock,
        acquireLock: false,
        ...UNIT_STORAGE_SECURITY_OPTIONS,
        backupBeforeUpgrade: true,
        rollbackOnFailure: true,
        backupPath,
        openDatabase: (target, opts) => {
          const db = new DatabaseSync(target, opts);
          if (!opts?.readOnly && !intercepted) {
            const origPrepare = db.prepare.bind(db);
            db.prepare = (sql, ...rest) => {
              if (!intercepted && typeof sql === 'string' && sql.includes('__EFMigrationsHistory') && /INSERT/i.test(sql)) {
                intercepted = true;
                simulateLoss();
                throw new Error('simulated upgrade failure after lock loss');
              }
              return origPrepare(sql, ...rest);
            };
          }
          return db;
        },
      });

      try {
        let caught = null;
        try {
          await runtime.start();
        } catch (err) {
          caught = err;
        }
        assert.ok(caught, 'Expected start() to reject on simulated upgrade failure');
        assert.equal(caught.restoredFromBackup, false);
        assert.equal(caught.backupPath, backupPath);
        assert.equal(caught.rollbackError?.code, 'INSTANCE_LOCK_LOST');
        assert.equal(fs.existsSync(backupPath), true);

        const verifyDb = new DatabaseSync(dbPath, { readOnly: true });
        try {
          const applied = getAppliedMigrations(verifyDb);
          assert.equal(applied.latestAppliedId, seed.latestAppliedId);
        } finally {
          verifyDb.close();
        }
      } finally {
        await runtime.close({ forceAbort: true }).catch(() => {});
        await lock.release().catch(() => {});
      }
    });
  });

  test('WorkerStorageRuntime.close() during in-flight start() converges cleanly to closed without marking ready', async () => {
    await withTempDir(async (tmp) => {
      // Case A: delayed async lock spawn completes after close() drain timeout.
      const dirA = path.join(tmp, 'close-during-start-timeout');
      fs.mkdirSync(dirA, { recursive: true });
      const tenantId = crypto.randomUUID();
      let spawnedHolder = null;
      const runtimeA = new WorkerStorageRuntime({
        dataDir: dirA,
        tenantId,
        acquireLock: true,
        ...UNIT_STORAGE_SECURITY_OPTIONS,
        lockOptions: {
          _spawnHolder: async () => {
            await new Promise((r) => setTimeout(r, 35));
            spawnedHolder = new (class extends EventEmitter {
              constructor() {
                super();
                this.pid = 515151;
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
                this.signalCode = sig;
                this.emit('exit', null, sig);
                this.emit('close', null, sig);
                return true;
              }
            })();
            return { process: spawnedHolder, mechanism: 'delayed-test-holder' };
          },
        },
      });

      try {
        const startA = runtimeA.start();
        assert.equal(runtimeA.state, 'starting');
        const closeA = runtimeA.close({ drainTimeoutMs: 15 });

        await assert.rejects(() => startA, (err) => err instanceof Error);
        await closeA;

        assert.equal(runtimeA.state, 'closed');
        assert.equal(runtimeA.isInitialized, false);
        assert.equal(await runtimeA.isReady(), false);
        assert.ok(spawnedHolder);
        await assert.rejects(
          () => runtimeA.start(),
          (err) => err instanceof TenantRuntimeError && err.code === 'SERVICE_UNREACHABLE',
        );
        await assert.rejects(
          () => runtimeA.withRead(() => {}),
          (err) => err instanceof TenantRuntimeError && err.code === 'SERVICE_UNREACHABLE',
        );
      } finally {
        await runtimeA.close({ forceAbort: true }).catch(() => {});
        spawnedHolder?.kill?.('SIGKILL');
      }

      // Owned lock must have been released after aborted startup settled.
      const freshA = await acquireInstanceLock(dirA, { role: 'maintenance' });
      try {
        // Lock cleanly re-acquirable.
      } finally {
        await freshA.release();
      }

      // Case B: close() invoked before fast startup promise settles must still reject start() and stay closed.
      const dirB = path.join(tmp, 'close-before-start-resolves');
      fs.mkdirSync(dirB, { recursive: true });
      const { lock: lockB } = await createControllableLock(dirB, 'tenant-worker', tenantId);
      const runtimeB = new WorkerStorageRuntime({
        dataDir: dirB,
        tenantId,
        instanceLock: lockB,
        acquireLock: false,
        ...UNIT_STORAGE_SECURITY_OPTIONS,
      });

      try {
        const startB = runtimeB.start();
        const closeB = runtimeB.close({ drainTimeoutMs: 500 });
        await assert.rejects(() => startB, (err) => err instanceof Error);
        await closeB;
        assert.equal(runtimeB.state, 'closed');
        assert.equal(runtimeB.isInitialized, false);
        assert.equal(await runtimeB.isReady(), false);
      } finally {
        await runtimeB.close({ forceAbort: true }).catch(() => {});
        await lockB.release().catch(() => {});
      }
    });
  });

  test('WorkerStorageRuntime.close() propagates LOCK_RELEASE_FAILED instead of swallowing release errors', async () => {
    await withTempDir(async (tmp) => {
      const dataDir = path.join(tmp, 'close-release-fail');
      fs.mkdirSync(dataDir, { recursive: true });
      const tenantId = crypto.randomUUID();

      class StubbornHolder extends EventEmitter {
        constructor() {
          super();
          this.pid = 999998;
          this.exitCode = null;
          this.signalCode = null;
          this.stdin = { destroyed: false, end() {} };
        }
        kill() {
          return true;
        }
        forceFinish() {
          this.exitCode = 0;
          this.emit('exit', 0, null);
          this.emit('close', 0, null);
        }
      }

      const holder = new StubbornHolder();
      const runtime = new WorkerStorageRuntime({
        dataDir,
        tenantId,
        acquireLock: true,
        ...UNIT_STORAGE_SECURITY_OPTIONS,
        lockOptions: {
          releaseTimeoutMs: 40,
          _spawnHolder: async () => ({ process: holder, mechanism: 'stubborn-test-holder' }),
        },
      });

      try {
        await runtime.start();
        assert.equal(runtime.isInitialized, true);
        assert.equal(await runtime.isReady(), true);

        await assert.rejects(
          () => runtime.close(),
          (err) => err instanceof TenantRuntimeError && err.code === 'LOCK_RELEASE_FAILED',
        );
        assert.equal(runtime.state, 'closed');
      } finally {
        holder.forceFinish();
        await new Promise((r) => setTimeout(r, 15));
      }
    });
  });

  test('startStorageWorkerHost fails closed on missing token file without creating credentials, lock, or DB', async () => {
    await withTempDir(async (tmp) => {
      const tenantId = crypto.randomUUID();
      const clientId = crypto.randomUUID();
      const dataDir = path.join(tmp, 'worker-missing-token');
      fs.mkdirSync(dataDir, { recursive: true });
      const tokenFile = path.join(dataDir, 'desktop-access-token');
      const cert = createEphemeralWorkerCertificate();
      const port = await findAvailableLoopbackPort();

      await assert.rejects(
        () => startStorageWorkerHost({
          argv: [
            '--tenant-id', tenantId,
            '--client-id', clientId,
            '--urls', `https://127.0.0.1:${port}`,
            '--data-dir', dataDir,
            '--desktop-token-file', tokenFile,
          ],
          env: {
            [TENANT_PROTOCOL.workerKeyEnv]: crypto.randomBytes(32).toString('hex'),
            [TENANT_PROTOCOL.workerCertificateEnv]: cert.encodedEnvValue,
          },
          exitOnShutdown: false,
          watchStdin: false,
        }),
        (err) => err instanceof TenantRuntimeError && err.statusCode === 401 && err.code === 'DESKTOP_UNAUTHORIZED',
      );

      assert.equal(fs.existsSync(tokenFile), false);
      assert.equal(fs.existsSync(path.join(dataDir, INSTANCE_LOCK_FILE)), false);
      assert.equal(fs.existsSync(resolveTenantDatabasePath(dataDir)), false);
    });
  });

  test(
    'startStorageWorkerHost enforces matching protected hht token and rejects extraStorageOptions worker binding overrides',
    { skip: windowsHostCredSkip },
    async () => {
      await withTempDir(async (tmp) => {
        const tenantId = crypto.randomUUID();
        const otherTenantId = crypto.randomUUID();
        const clientId = crypto.randomUUID();
        const dataDir = path.join(tmp, 'worker-token-preconditions');
        const tokenFile = path.join(dataDir, 'desktop-access-token');
        const cert = createEphemeralWorkerCertificate();

        const buildEnv = () => ({
          [TENANT_PROTOCOL.workerKeyEnv]: crypto.randomBytes(32).toString('hex'),
          [TENANT_PROTOCOL.workerCertificateEnv]: cert.encodedEnvValue,
        });
        const buildArgv = async () => [
          '--tenant-id', tenantId,
          '--client-id', clientId,
          '--urls', `https://127.0.0.1:${await findAvailableLoopbackPort()}`,
          '--data-dir', dataDir,
          '--desktop-token-file', tokenFile,
        ];

        // Case 1: token belongs to a different tenant -> fail closed without initializing DB or lock.
        const wrongToken = createDesktopTenantToken(otherTenantId);
        writeProtectedFile(tokenFile, wrongToken);
        await assert.rejects(
          async () => startStorageWorkerHost({
            argv: await buildArgv(),
            env: buildEnv(),
            exitOnShutdown: false,
            watchStdin: false,
          }),
          (err) => err instanceof TenantRuntimeError && err.code === 'DESKTOP_UNAUTHORIZED',
        );
        assert.equal(fs.readFileSync(tokenFile, 'utf8'), wrongToken);
        assert.equal(fs.existsSync(path.join(dataDir, INSTANCE_LOCK_FILE)), false);
        assert.equal(fs.existsSync(resolveTenantDatabasePath(dataDir)), false);

        // Case 2: matching token with insecure permissions (POSIX 0o644 or Windows BuiltinUsersSid Read) -> fail closed.
        const validToken = createDesktopTenantToken(tenantId);
        writeProtectedFile(tokenFile, validToken);
        if (process.platform === 'win32') {
          execFileSync('icacls.exe', [tokenFile, '/grant', '*S-1-5-32-545:(R)'], { stdio: 'ignore' });
        } else {
          fs.chmodSync(tokenFile, 0o644);
        }
        await assert.rejects(
          async () => startStorageWorkerHost({
            argv: await buildArgv(),
            env: buildEnv(),
            exitOnShutdown: false,
            watchStdin: false,
          }),
          (err) => err instanceof Error,
        );
        assert.equal(fs.existsSync(path.join(dataDir, INSTANCE_LOCK_FILE)), false);
        assert.equal(fs.existsSync(resolveTenantDatabasePath(dataDir)), false);

        // Restore protected permissions, then verify forbidden extraStorageOptions override keys fail closed with 422 VALIDATION_ERROR.
        writeProtectedFile(tokenFile, validToken);
        const forbiddenOverrides = [
          { dataDir: tmp },
          { tenantId: otherTenantId },
          { instanceLock: {} },
          { acquireLock: true },
          { lockOptions: { role: 'gateway' } },
          { registry: {} },
          { platform: 'linux' },
          { securityBackend: UNSUPPORTED_WINDOWS_SECURITY_BACKEND },
          { windowsBackendAvailable: false },
          { windowsOptions: {} },
        ];
        for (const extraStorageOptions of forbiddenOverrides) {
          await assert.rejects(
            async () => startStorageWorkerHost({
              argv: await buildArgv(),
              env: buildEnv(),
              extraStorageOptions,
              exitOnShutdown: false,
              watchStdin: false,
            }),
            (err) => err instanceof TenantRuntimeError && err.statusCode === 422 && err.code === 'VALIDATION_ERROR',
          );
          assert.equal(fs.existsSync(path.join(dataDir, INSTANCE_LOCK_FILE)), false);
          assert.equal(fs.existsSync(resolveTenantDatabasePath(dataDir)), false);
        }
      });
    },
  );

  test(
    'startStorageWorkerHost propagates storage close errors on shutdown and converges cleanly on SIGTERM mid-startup',
    { skip: windowsHostCredSkip },
    async () => {
      await withTempDir(async (tmp) => {
        const cert = createEphemeralWorkerCertificate();

        // Part A: close/checkpoint error during shutdown(0, 'normal') must propagate instead of silently succeeding.
        const tenantA = crypto.randomUUID();
        const dirA = path.join(tmp, 'host-close-error');
        const tokenA = path.join(dirA, 'desktop-access-token');
        writeProtectedFile(tokenA, createDesktopTenantToken(tenantA));

        let failNextWriteOpen = false;
        const hostA = await startStorageWorkerHost({
          argv: [
            '--tenant-id', tenantA,
            '--client-id', crypto.randomUUID(),
            '--urls', `https://127.0.0.1:${await findAvailableLoopbackPort()}`,
            '--data-dir', dirA,
            '--desktop-token-file', tokenA,
          ],
          env: {
            [TENANT_PROTOCOL.workerKeyEnv]: crypto.randomBytes(32).toString('hex'),
            [TENANT_PROTOCOL.workerCertificateEnv]: cert.encodedEnvValue,
          },
          extraStorageOptions: {
            openDatabase: (target, opts) => {
              if (failNextWriteOpen && !opts?.readOnly) {
                throw new Error('simulated checkpoint close failure');
              }
              return new DatabaseSync(target, opts);
            },
          },
          exitOnShutdown: false,
          watchStdin: false,
        });

        try {
          failNextWriteOpen = true;
          await assert.rejects(
            () => hostA.shutdown(0, 'normal'),
            /simulated checkpoint close failure/,
          );
        } finally {
          failNextWriteOpen = false;
          await hostA.shutdown(0, 'normal').catch(() => {});
        }
        const verifyLockA = await acquireInstanceLock(dirA, { role: 'maintenance' });
        try {
          // Verified lock is free immediately after hostA shutdown.
        } finally {
          await verifyLockA.release();
        }

        // Part B: SIGTERM firing while storage.start() is still in flight converges cleanly and releases lock.
        const tenantB = crypto.randomUUID();
        const dirB = path.join(tmp, 'host-sigterm-mid-start');
        const tokenB = path.join(dirB, 'desktop-access-token');
        writeProtectedFile(tokenB, createDesktopTenantToken(tenantB));

        let sigtermSent = false;
        await assert.rejects(
          async () => startStorageWorkerHost({
            argv: [
              '--tenant-id', tenantB,
              '--client-id', crypto.randomUUID(),
              '--urls', `https://127.0.0.1:${await findAvailableLoopbackPort()}`,
              '--data-dir', dirB,
              '--desktop-token-file', tokenB,
            ],
            env: {
              [TENANT_PROTOCOL.workerKeyEnv]: crypto.randomBytes(32).toString('hex'),
              [TENANT_PROTOCOL.workerCertificateEnv]: cert.encodedEnvValue,
            },
            extraStorageOptions: {
              openDatabase: (target, opts) => {
                if (!sigtermSent && !opts?.readOnly) {
                  sigtermSent = true;
                  process.emit('SIGTERM');
                }
                return new DatabaseSync(target, opts);
              },
            },
            exitOnShutdown: false,
            watchStdin: false,
          }),
          (err) => err instanceof Error,
        );
        assert.equal(sigtermSent, true);
        const verifyLockB = await acquireInstanceLock(dirB, { role: 'maintenance' });
        await verifyLockB.release();
      });
    },
  );
