import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  TenantRegistry,
  TenantRuntimeError,
  TenantWorkers,
  acquireInstanceLock,
  createDesktopTenantToken,
  resolveSecurityBackend,
  writeProtectedFile,
} from '../../src/tenant/index.mjs';
import { pinnedWorkerGet } from '../../src/tenant/worker-transport.mjs';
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
  backupTenantDatabase,
  initializeTenantStorageExclusive,
  restoreTenantDatabase,
} from '../../src/storage/runtime/index.mjs';

const testWorkerEntryPath = fileURLToPath(new URL('./test-storage-worker.mjs', import.meta.url));
const securitySupported = Boolean(resolveSecurityBackend()?.supported);
const windowsCredSkip = securitySupported
  ? false
  : 'Requires verified host security backend (WINDOWS_ACL_UNSUPPORTED) before running credential-backed tenant storage lifecycle tests';
const isWin = process.platform === 'win32';
const WORKER_READY_TIMEOUT_MS = isWin ? 15_000 : 8_000;
const WORKER_GRACEFUL_STOP_MS = isWin ? 5_000 : 3_000;
const WORKER_FINAL_KILL_MS = isWin ? 2_000 : 1_000;

async function withTempGateway(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-tenant-storage-test-'));
  const rootToken = crypto.randomBytes(32).toString('hex');
  const registry = new TenantRegistry({ dataDirectory: dir, rootToken });
  try {
    return await fn({ dir, rootToken, registry });
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

async function enrollTenant(registry, rootToken, name) {
  return registry.enroll(
    {
      client_id: crypto.randomUUID(),
      client_name: name,
      enrollment_key: `key-${crypto.randomBytes(24).toString('hex')}`,
    },
    rootToken,
  );
}

async function seedCSharpCompatibleLegacyDb(dbPath) {
  const seed = await initializeStorageFile(dbPath, { targetMigrationId: '20261105130849_AddBranchSessions' });
  const teamId = crypto.randomUUID();
  const agentId = crypto.randomUUID();
  const db = new DatabaseSync(dbPath);
  try {
    db.exec('PRAGMA foreign_keys = ON;');
    db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
      .run(teamId, 'Pre-Upgrade C# Team', '2026-11-05T14:00:00.000Z');
    db.prepare(
      'INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version, show_thoughts) VALUES (?, ?, ?, ?, ?, ?, 0, 1, 1);',
    ).run(agentId, teamId, 'Hydrogen', 'developer', '', '["messages.send"]');
  } finally {
    db.close();
  }
  return { ...seed, teamId, agentId };
}

test(
  'Pure startStorageWorkerHost boots real child process, initializes DB, reports /health/ready, rejects business routes, and stops cleanly on stdin EOF',
  { skip: windowsCredSkip },
  async () => {
    await withTempGateway(async ({ dir, rootToken, registry }) => {
      const tenant = await enrollTenant(registry, rootToken, 'PureHostTenant');
      const sentinelPath = path.join(dir, 'harnesshub.db');
      fs.writeFileSync(sentinelPath, 'sentinel-never-open-or-overwrite', 'utf8');

      const workers = new TenantWorkers({
        registry,
        workerEntryPath: testWorkerEntryPath,
        readyTimeoutMs: WORKER_READY_TIMEOUT_MS,
        gracefulStopMs: WORKER_GRACEFUL_STOP_MS,
        finalKillMs: WORKER_FINAL_KILL_MS,
      });

      try {
        const w = await workers.getWorker(tenant, { extraWorkerArgs: ['--mode', 'pure-host'] });
        const liveRes = await pinnedWorkerGet(w, '/health/live');
        assert.equal(liveRes.statusCode, 200);
        assert.equal(JSON.parse(liveRes.bodyText).status, 'alive');

        const readyRes = await pinnedWorkerGet(w, '/health/ready');
        assert.equal(readyRes.statusCode, 200);
        const ready = JSON.parse(readyRes.bodyText);
        assert.equal(ready.status, 'ready');
        assert.equal(ready.database, 'ready');
        assert.equal(ready.tenant_id, tenant.tenant_id);
        assert.ok(ready.hub_instance_id);

        // No HTTP business routes mounted in this slice.
        const bizRes = await pinnedWorkerGet(w, '/api/v1/projects');
        assert.equal(bizRes.statusCode, 404);

        await workers.stopTenant(tenant.tenant_id);
        assert.equal(w.hasExited(), true);

        // Gateway sentinel DB untouched.
        assert.equal(fs.readFileSync(sentinelPath, 'utf8'), 'sentinel-never-open-or-overwrite');

        // Confirm OS lock & SQLite DB were cleanly released by acquiring maintenance lock right away.
        const maintLock = await acquireInstanceLock(registry.directoryFor(tenant), { role: 'maintenance' });
        await maintLock.release();
      } finally {
        await workers.stopAll();
      }
    });
  },
);

test(
  'Multi-tenant child workers isolate DBs, upgrade C#-compatible legacy DBs, enforce lock-loss rollback, and run exclusive backup/restore',
  { skip: windowsCredSkip },
  async () => {
    await withTempGateway(async ({ dir, rootToken, registry }) => {
      const tenantA = await enrollTenant(registry, rootToken, 'Tenant Alpha');
      const tenantB = await enrollTenant(registry, rootToken, 'Tenant Beta');
      const dirA = registry.directoryFor(tenantA);
      const dirB = registry.directoryFor(tenantB);
      const dbPathA = path.join(dirA, 'harnesshub.db');
      const sentinelPath = path.join(dir, 'harnesshub.db');
      fs.writeFileSync(sentinelPath, 'gateway-root-untouched', 'utf8');

      // Seed Tenant A with an older C#-compatible schema snapshot before worker boot.
      const legacySeed = await seedCSharpCompatibleLegacyDb(dbPathA);

      const workers = new TenantWorkers({
        registry,
        workerEntryPath: testWorkerEntryPath,
        readyTimeoutMs: WORKER_READY_TIMEOUT_MS,
        gracefulStopMs: WORKER_GRACEFUL_STOP_MS,
        finalKillMs: WORKER_FINAL_KILL_MS,
      });

      try {
        // 1. Start both tenants concurrently -> A upgrades legacy DB cleanly, B creates fresh DB cleanly.
        const [wA, wB] = await Promise.all([
          workers.getWorker(tenantA),
          workers.getWorker(tenantB),
        ]);
        assert.notEqual(wA.pid, wB.pid);

        const writeB = await pinnedWorkerGet(wB, '/_test/write-team?name=BetaOnlyTeam');
        assert.equal(writeB.statusCode, 200);

        const sumA1 = JSON.parse((await pinnedWorkerGet(wA, '/_test/summary')).bodyText);
        const sumB1 = JSON.parse((await pinnedWorkerGet(wB, '/_test/summary')).bodyText);
        assert.equal(sumA1.applied_count, MIGRATIONS.length);
        assert.equal(sumA1.hub_instance_id, legacySeed.hubInstanceId);
        assert.equal(sumA1.teams.length, 1);
        assert.equal(sumA1.teams[0].name, 'Pre-Upgrade C# Team');
        assert.equal(sumB1.teams.length, 1);
        assert.equal(sumB1.teams[0].name, 'BetaOnlyTeam');
        assert.notEqual(sumA1.hub_instance_id, sumB1.hub_instance_id);

        // Write durable row to Tenant A, then test mid-transaction lock loss inside child worker A.
        const writeAOk = await pinnedWorkerGet(wA, '/_test/write-team?name=AlphaDurableTeam');
        assert.equal(writeAOk.statusCode, 200);

        const lockLossRes = await pinnedWorkerGet(wA, '/_test/write-team?name=LostLockGhost&abort=lock-loss');
        assert.equal(lockLossRes.statusCode, 409);
        assert.equal(JSON.parse(lockLossRes.bodyText).code, 'INSTANCE_LOCK_LOST');

        await wA.exitPromise;
        assert.equal(wA.hasExited(), true);

        // Recover Worker A and verify ghost write did NOT commit.
        const wARecovered = await workers.getWorker(tenantA);
        const sumA2 = JSON.parse((await pinnedWorkerGet(wARecovered, '/_test/summary')).bodyText);
        assert.deepEqual(
          sumA2.teams.map((t) => t.name),
          ['AlphaDurableTeam', 'Pre-Upgrade C# Team'],
        );

        // 2. Exclusive maintenance backup stops ONLY Worker A, leaves Worker B untouched.
        const externalBackupDir = path.join(tmpRootBackupDir(dir), 'backups');
        const backupPathA = path.join(externalBackupDir, 'tenant-a-snap.db');
        const pidB = wB.pid;

        const backupRes = await backupTenantDatabase({
          registry,
          workers,
          tenant: tenantA,
          destinationPath: backupPathA,
        });
        assert.equal(wARecovered.hasExited(), true, 'backupTenantDatabase must stop target worker cleanly');
        assert.equal(wB.hasExited(), false, 'Other tenant worker B must remain live untouched');
        assert.equal(workers.peekWorker(tenantB.tenant_id)?.pid, pidB);
        assert.equal(backupRes.verification.ok, true);
        assert.equal(backupRes.verification.appliedCount, MIGRATIONS.length);

        // Cross-tenant backup/restore isolation checks.
        await assert.rejects(
          () => backupTenantDatabase({
            registry,
            workers,
            tenant: tenantA,
            destinationPath: path.join(dirB, 'cross-tenant.db'),
          }),
          (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
        );
        await assert.rejects(
          () => restoreTenantDatabase({
            registry,
            workers,
            tenant: tenantA,
            backupPath: path.join(dirB, 'harnesshub.db'),
          }),
          (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.InvalidBackupPath,
        );

        // 3. Mutate Tenant A further, crash worker mid-write, then test non-destructive failure & successful restore.
        const wA3 = await workers.getWorker(tenantA);
        await pinnedWorkerGet(wA3, '/_test/write-team?name=AfterBackupMutation');
        // Attempt restore with corrupted backup while Worker A runs -> Worker A stops for maintenance check,
        // restore fails BEFORE swapping, leaving AfterBackupMutation + existing DB intact.
        const corruptBackup = path.join(externalBackupDir, 'corrupt.db');
        fs.writeFileSync(corruptBackup, 'NOT_SQLITE_BYTES', 'utf8');

        await assert.rejects(
          () => restoreTenantDatabase({
            registry,
            workers,
            tenant: tenantA,
            backupPath: corruptBackup,
          }),
          (err) => err instanceof MigrationError && err.code === MIGRATION_ERROR_CODES.BackupCorrupted,
        );

        const wAAfterCorruptFail = await workers.getWorker(tenantA);
        const sumBeforeRestore = JSON.parse((await pinnedWorkerGet(wAAfterCorruptFail, '/_test/summary')).bodyText);
        assert.deepEqual(
          sumBeforeRestore.teams.map((t) => t.name),
          ['AfterBackupMutation', 'AlphaDurableTeam', 'Pre-Upgrade C# Team'],
        );

        // Real exclusive restore back to snapshot removes AfterBackupMutation while keeping hub_instance & earlier data.
        const restoreRes = await restoreTenantDatabase({
          registry,
          workers,
          tenant: tenantA,
          backupPath: backupPathA,
          requireLatestSchema: true,
        });
        assert.equal(wAAfterCorruptFail.hasExited(), true);
        assert.equal(restoreRes.verification.ok, true);
        assert.equal(restoreRes.verification.appliedCount, MIGRATIONS.length);

        const wAAfterRestore = await workers.getWorker(tenantA);
        const sumAfterRestore = JSON.parse((await pinnedWorkerGet(wAAfterRestore, '/_test/summary')).bodyText);
        assert.equal(sumAfterRestore.hub_instance_id, legacySeed.hubInstanceId);
        assert.deepEqual(
          sumAfterRestore.teams.map((t) => t.name),
          ['AlphaDurableTeam', 'Pre-Upgrade C# Team'],
        );

        // 4. Abrupt worker SIGKILL mid-transaction leaves Tenant A consistent on disk & recovers cleanly.
        await assert.rejects(
          () => pinnedWorkerGet(wAAfterRestore, '/_test/write-team?name=CrashGhost&abort=crash-worker'),
          /./,
        );
        await wAAfterRestore.exitPromise;

        const wAAfterCrash = await workers.getWorker(tenantA);
        const sumAfterCrash = JSON.parse((await pinnedWorkerGet(wAAfterCrash, '/_test/summary')).bodyText);
        assert.deepEqual(
          sumAfterCrash.teams.map((t) => t.name),
          ['AlphaDurableTeam', 'Pre-Upgrade C# Team'],
        );

        // Verify Beta never leaked or lost data and gateway sentinel remained untouched.
        const sumBFinal = JSON.parse((await pinnedWorkerGet(wB, '/_test/summary')).bodyText);
        assert.deepEqual(sumBFinal.teams.map((t) => t.name), ['BetaOnlyTeam']);
        assert.equal(fs.readFileSync(sentinelPath, 'utf8'), 'gateway-root-untouched');

        fs.rmSync(externalBackupDir, { recursive: true, force: true });
      } finally {
        await workers.stopAll();
      }
    });
  },
);

test(
  'Exclusive maintenance backup & exclusive offline init obey OS lock contention and abort cleanly on maintenance lock loss',
  { skip: windowsCredSkip },
  async () => {
    await withTempGateway(async ({ dir, rootToken, registry }) => {
      const tenant = await enrollTenant(registry, rootToken, 'MaintLockTenant');
      const tenantDir = registry.directoryFor(tenant);
      const dbPath = path.join(tenantDir, 'harnesshub.db');

      await seedCSharpCompatibleLegacyDb(dbPath);

      const workers = new TenantWorkers({
        registry,
        workerEntryPath: testWorkerEntryPath,
        readyTimeoutMs: WORKER_READY_TIMEOUT_MS,
        gracefulStopMs: WORKER_GRACEFUL_STOP_MS,
        finalKillMs: WORKER_FINAL_KILL_MS,
      });

      try {
        // 1. Offline initialize/upgrade via withExclusiveTenantMaintenance upgrades cleanly to 55.
        const initRes = await initializeTenantStorageExclusive({
          registry,
          workers,
          tenant,
          backupBeforeUpgrade: true,
        });
        assert.equal(initRes.migration.latestAppliedId, LATEST_MIGRATION_ID);
        assert.ok(initRes.backupPath && fs.existsSync(initRes.backupPath));

        const verifyDb = new DatabaseSync(dbPath, { readOnly: true });
        try {
          assert.equal(isStorageReady(verifyDb).ready, true);
          assert.equal(getAppliedMigrations(verifyDb).applied.length, MIGRATIONS.length);
        } finally {
          verifyDb.close();
        }

        // 2. External OS instance lock blocks backupTenantDatabase & restoreTenantDatabase cleanly.
        const externalLock = await acquireInstanceLock(tenantDir, { role: 'gateway' });
        const extBackupTarget = path.join(dir, '..', `blocked-backup-${crypto.randomBytes(4).toString('hex')}.db`);
        try {
          await assert.rejects(
            () => backupTenantDatabase({
              registry,
              workers,
              tenant,
              destinationPath: extBackupTarget,
            }),
            (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
          );
          assert.equal(fs.existsSync(extBackupTarget), false);
        } finally {
          await externalLock.release();
        }

        // 3. Unexpected maintenance lock loss during withExclusiveTenantMaintenance aborts without fake success.
        let maintLostChecked = false;
        await assert.rejects(
          () => workers.withExclusiveTenantMaintenance(tenant, async ({ lock, assertWritable }) => {
            assertWritable();
            process.kill(lock.holderPid, 'SIGKILL');
            await new Promise((r) => lock.signal.addEventListener('abort', r, { once: true }));
            maintLostChecked = true;
            assert.throws(
              () => assertWritable(),
              (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
            );
            return 'must-not-succeed';
          }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
        );
        assert.equal(maintLostChecked, true);

        // Confirm DB remained healthy and uncorrupted despite maintenance abort.
        const afterAbortWorker = await workers.getWorker(tenant);
        const readyAfter = JSON.parse((await pinnedWorkerGet(afterAbortWorker, '/health/ready')).bodyText);
        assert.equal(readyAfter.status, 'ready');
      } finally {
        await workers.stopAll();
      }
    });
  },
);

test(
  'Child worker fails startup cleanly and releases OS lock on untracked schema without overwriting pre-existing DB',
  { skip: windowsCredSkip },
  async () => {
    await withTempGateway(async ({ rootToken, registry }) => {
      const tenant = await enrollTenant(registry, rootToken, 'BadSchemaTenant');
      const tenantDir = registry.directoryFor(tenant);
      fs.mkdirSync(tenantDir, { recursive: true });
      const dbPath = path.join(tenantDir, 'harnesshub.db');

      // Populate an untracked foreign SQLite table without __EFMigrationsHistory.
      const db = new DatabaseSync(dbPath);
      try {
        db.exec('CREATE TABLE legacy_custom (id INTEGER PRIMARY KEY, note TEXT);');
        db.exec("INSERT INTO legacy_custom (note) VALUES ('preserve-me');");
      } finally {
        db.close();
      }

      const workers = new TenantWorkers({
        registry,
        workerEntryPath: testWorkerEntryPath,
        readyTimeoutMs: WORKER_READY_TIMEOUT_MS,
        gracefulStopMs: WORKER_GRACEFUL_STOP_MS,
        finalKillMs: WORKER_FINAL_KILL_MS,
      });

      try {
        await assert.rejects(
          () => workers.getWorker(tenant),
          (err) => err instanceof TenantRuntimeError && err.statusCode === 503,
        );
        assert.equal(workers.peekWorker(tenant.tenant_id), null);

        // Untracked DB content preserved intact and lock cleanly released.
        const check = new DatabaseSync(dbPath, { readOnly: true });
        try {
          assert.equal(check.prepare('SELECT note FROM legacy_custom WHERE id = 1;').get().note, 'preserve-me');
        } finally {
          check.close();
        }
        const postFailLock = await acquireInstanceLock(tenantDir, { role: 'maintenance' });
        await postFailLock.release();
      } finally {
        await workers.stopAll();
      }
    });
  },
);

test(
  'restoreTenantDatabase and backupTenantDatabase re-verify exclusive lock right before swap/publish (Stage 3->4 guard)',
  { skip: windowsCredSkip },
  async () => {
    await withTempGateway(async ({ dir, rootToken, registry }) => {
      const tenant = await enrollTenant(registry, rootToken, 'MaintLockGuardTenant');
      const tenantDir = registry.directoryFor(tenant);
      const dbPath = path.join(tenantDir, 'harnesshub.db');
      const extBackupDir = path.join(tmpRootBackupDir(dir), 'lock-guard-backups');
      const goodBackupPath = path.join(extBackupDir, 'good-backup.db');
      const abortedBackupPath = path.join(extBackupDir, 'aborted-publish.db');

      // Seed valid backup and subsequent live row while gateway lock is held.
      const gatewayLockDir1 = path.join(dir, 'gateway-lock-1');
      const gatewayLock1 = await acquireInstanceLock(gatewayLockDir1, { role: 'gateway' });
      const workers1 = new TenantWorkers({
        registry,
        workerEntryPath: testWorkerEntryPath,
        gatewayLock: gatewayLock1,
        readyTimeoutMs: WORKER_READY_TIMEOUT_MS,
        gracefulStopMs: WORKER_GRACEFUL_STOP_MS,
        finalKillMs: WORKER_FINAL_KILL_MS,
      });

      try {
        const w1 = await workers1.getWorker(tenant);
        assert.equal((await pinnedWorkerGet(w1, '/_test/write-team?name=BeforeBackupRow')).statusCode, 200);
        await backupTenantDatabase({ registry, workers: workers1, tenant, destinationPath: goodBackupPath });

        const w2 = await workers1.getWorker(tenant);
        assert.equal((await pinnedWorkerGet(w2, '/_test/write-team?name=PostBackupLiveRow')).statusCode, 200);
        await workers1.stopTenant(tenant.tenant_id);

        // Losing gatewayLock right inside beforeSwap AFTER Stage 3 staging must abort restore cleanly.
        await assert.rejects(
          () => restoreTenantDatabase({
            registry,
            workers: workers1,
            tenant,
            backupPath: goodBackupPath,
            beforeSwap: async ({ stagedPath }) => {
              assert.equal(fs.existsSync(stagedPath), true);
              process.kill(gatewayLock1.holderPid, 'SIGKILL');
              await new Promise((r) => gatewayLock1.signal.addEventListener('abort', r, { once: true }));
            },
          }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
        );

        assert.deepEqual(
          fs.readdirSync(tenantDir).filter((n) => n.includes('.restore-stage-') || n.includes('.pre-restore-')),
          [],
        );
        const liveCheck = new DatabaseSync(dbPath, { readOnly: true });
        try {
          const teamNames = liveCheck.prepare('SELECT name FROM teams ORDER BY name ASC').all().map((r) => r.name);
          assert.deepEqual(teamNames, ['BeforeBackupRow', 'PostBackupLiveRow']);
        } finally {
          liveCheck.close();
        }
      } finally {
        await workers1.stopAll();
        await gatewayLock1.release().catch(() => {});
      }

      // Now test backupTenantDatabase losing lock right inside beforePublish before exposing destinationPath.
      const gatewayLockDir2 = path.join(dir, 'gateway-lock-2');
      const gatewayLock2 = await acquireInstanceLock(gatewayLockDir2, { role: 'gateway' });
      const workers2 = new TenantWorkers({
        registry,
        workerEntryPath: testWorkerEntryPath,
        gatewayLock: gatewayLock2,
        readyTimeoutMs: WORKER_READY_TIMEOUT_MS,
        gracefulStopMs: WORKER_GRACEFUL_STOP_MS,
        finalKillMs: WORKER_FINAL_KILL_MS,
      });

      try {
        await assert.rejects(
          () => backupTenantDatabase({
            registry,
            workers: workers2,
            tenant,
            destinationPath: abortedBackupPath,
            beforePublish: async ({ stagedPath }) => {
              assert.equal(fs.existsSync(stagedPath), true);
              process.kill(gatewayLock2.holderPid, 'SIGKILL');
              await new Promise((r) => gatewayLock2.signal.addEventListener('abort', r, { once: true }));
            },
          }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
        );

        assert.equal(fs.existsSync(abortedBackupPath), false);
        assert.deepEqual(
          fs.readdirSync(extBackupDir).filter((n) => n.includes('.maint-stage-')),
          [],
        );
      } finally {
        await workers2.stopAll();
        await gatewayLock2.release().catch(() => {});
      }
    });
  },
);

test(
  'Real child worker refuses startup when desktop-access-token is missing or mismatched without creating credentials or DB',
  { skip: windowsCredSkip },
  async () => {
    await withTempGateway(async ({ rootToken, registry }) => {
      const tenant = await enrollTenant(registry, rootToken, 'CredPreconditionChild');
      const tenantDir = registry.directoryFor(tenant);
      const tokenFile = registry.tokenFileFor(tenant);
      const dbPath = path.join(tenantDir, 'harnesshub.db');

      const workers = new TenantWorkers({
        registry,
        workerEntryPath: testWorkerEntryPath,
        readyTimeoutMs: WORKER_READY_TIMEOUT_MS,
        gracefulStopMs: WORKER_GRACEFUL_STOP_MS,
        finalKillMs: WORKER_FINAL_KILL_MS,
      });

      try {
        // Case 1: missing credential file must fail closed without creating tokenFile or DB.
        fs.unlinkSync(tokenFile);
        await assert.rejects(() => workers.getWorker(tenant));
        assert.equal(fs.existsSync(tokenFile), false);
        assert.equal(fs.existsSync(dbPath), false);

        // Case 2: mismatched tenant hht token must fail closed without overwriting tokenFile or creating DB.
        const wrongToken = createDesktopTenantToken(crypto.randomUUID());
        writeProtectedFile(tokenFile, wrongToken);
        await assert.rejects(() => workers.getWorker(tenant));
        assert.equal(fs.readFileSync(tokenFile, 'utf8'), wrongToken);
        assert.equal(fs.existsSync(dbPath), false);
      } finally {
        await workers.stopAll();
      }
    });
  },
);

test(
  'Aborting or stopping real child worker during startup converges cleanly and releases server-instance.lock',
  { skip: windowsCredSkip },
  async () => {
    await withTempGateway(async ({ rootToken, registry }) => {
      const tenant = await enrollTenant(registry, rootToken, 'AbortStartupChild');
      const tenantDir = registry.directoryFor(tenant);

      const workers = new TenantWorkers({
        registry,
        workerEntryPath: testWorkerEntryPath,
        readyTimeoutMs: WORKER_READY_TIMEOUT_MS,
        gracefulStopMs: WORKER_GRACEFUL_STOP_MS,
        finalKillMs: WORKER_FINAL_KILL_MS,
      });

      try {
        const ac = new AbortController();
        const startPromise = workers.getWorker(tenant, { signal: ac.signal });
        setTimeout(() => ac.abort(new Error('abort child startup cleanly')), 15);
        await assert.rejects(() => startPromise);
        assert.equal(workers.peekWorker(tenant.tenant_id), null);

        const postAbortLock = await acquireInstanceLock(tenantDir, { role: 'maintenance' });
        await postAbortLock.release();

        // Concurrent stopTenant serializes cleanly through the per-tenant slot gate and stops any started worker.
        const startPromise2 = workers.getWorker(tenant);
        const stopPromise = workers.stopTenant(tenant.tenant_id);
        await Promise.all([
          startPromise2.catch(() => null),
          stopPromise,
        ]);
        assert.equal(workers.peekWorker(tenant.tenant_id), null);

        const postStopLock = await acquireInstanceLock(tenantDir, { role: 'maintenance' });
        await postStopLock.release();
      } finally {
        await workers.stopAll();
      }
    });
  },
);

function tmpRootBackupDir(gatewayDir) {
  return path.join(path.dirname(gatewayDir), `ext-backups-${path.basename(gatewayDir)}`);
}
