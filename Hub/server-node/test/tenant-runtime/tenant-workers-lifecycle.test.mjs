import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  TenantRegistry,
  TenantRuntimeError,
  TenantWorkers,
  acquireInstanceLock,
} from '../../src/tenant/index.mjs';

const workerEntryPath = fileURLToPath(new URL('./synthetic-worker.mjs', import.meta.url));

async function withTempGateway(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-workers-test-'));
  const rootToken = crypto.randomBytes(32).toString('hex');
  const registry = new TenantRegistry({ dataDirectory: dir, rootToken });
  try {
    return await fn({ dir, rootToken, registry });
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

async function enrollSyntheticTenant(registry, rootToken, name) {
  return registry.enroll(
    {
      client_id: crypto.randomUUID(),
      client_name: name,
      enrollment_key: `key-${crypto.randomBytes(24).toString('hex')}`,
    },
    rootToken,
  );
}

test('TenantWorkers manages isolated child processes, stripped env, OS locks, crash recovery, and exclusive storage maintenance', async () => {
  await withTempGateway(async ({ dir, rootToken, registry }) => {
    const tenantA = await enrollSyntheticTenant(registry, rootToken, 'Tenant A');
    const tenantB = await enrollSyntheticTenant(registry, rootToken, 'Tenant B');
    const tenantDirA = registry.directoryFor(tenantA);

    // Inject caller env overrides that MUST be stripped before spawning tenant workers.
    const prevKeyEnv = process.env.HARNESSHUB_DECISION_SECRET_KEY_FILE;
    const prevKvEnv = process.env.HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE;
    const prevUrlEnv = process.env.HARNESSHUB_SERVER_URL;
    process.env.HARNESSHUB_DECISION_SECRET_KEY_FILE = '/tmp/should-be-stripped-decision.key';
    process.env.HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE = '/tmp/should-be-stripped-kv.key';
    process.env.HARNESSHUB_SERVER_URL = 'http://127.0.0.1:9999';

    const workers = new TenantWorkers({
      registry,
      workerEntryPath,
      readyTimeoutMs: 6000,
      gracefulStopMs: 2500,
      finalKillMs: 1000,
    });

    try {
      // 1. Concurrent getWorker calls for the same tenant share a single OS child process.
      const [wA1, wA2] = await Promise.all([
        workers.getWorker(tenantA),
        workers.getWorker(tenantA),
      ]);
      assert.ok(wA1.pid > 0);
      assert.equal(wA1.pid, wA2.pid);

      // Verify sanitized worker env & worker-side scrubbing via pinned HTTPS endpoint.
      const { pinnedWorkerGet } = await import('../../src/tenant/worker-transport.mjs');
      const readyPayload = JSON.parse((await pinnedWorkerGet(wA1, '/health/ready')).bodyText);
      assert.equal(readyPayload.tenant_id, tenantA.tenant_id);
      assert.deepEqual(readyPayload.forbidden_inherited, []);
      assert.equal(readyPayload.worker_env_scrubbed, true);
      assert.equal(readyPayload.lock_held, true);

      // Separate tenant spawns separate OS process; first tenant stays alive.
      const wB = await workers.getWorker(tenantB);
      assert.notEqual(wB.pid, wA1.pid);

      // 2. While workerA runs, external acquisition of tenantDirA lock is blocked by OS kernel lock.
      await assert.rejects(
        () => acquireInstanceLock(tenantDirA, { role: 'maintenance' }),
        (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
      );

      // 3. Exclusive storage maintenance stops workerA cleanly, holds OS lock for its full body,
      //    gates concurrent worker restarts until completion, then frees the lock.
      let lockContentionDuringMaintenance = false;
      let restartStartedDuringMaintenance = false;
      let restartCompleted = false;

      const maintenanceResult = await workers.withExclusiveTenantMaintenance(tenantA, async ({ lock }) => {
        assert.equal(wA1.hasExited(), true, 'Worker OS process must be completely exited before maintenance runs');
        assert.equal(lock.isHeld(), true);

        await assert.rejects(
          () => acquireInstanceLock(tenantDirA, { role: 'gateway' }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
        );
        lockContentionDuringMaintenance = true;

        // Kick off a concurrent getWorker(tenantA) while maintenance holds the slot + OS lock.
        restartStartedDuringMaintenance = true;
        const restartPromise = workers.getWorker(tenantA).then((restarted) => {
          restartCompleted = true;
          return restarted;
        });

        await new Promise((r) => setTimeout(r, 80));
        assert.equal(restartCompleted, false, 'New worker must not start while exclusive maintenance holds lifecycle');

        return { ok: true, restartPromise };
      });

      assert.equal(lockContentionDuringMaintenance, true);
      assert.equal(restartStartedDuringMaintenance, true);
      const wAAfterMaint = await maintenanceResult.restartPromise;
      assert.equal(restartCompleted, true);
      assert.notEqual(wAAfterMaint.pid, wA1.pid);

      // 4. Crash recovery: kill workerA abruptly and verify next getWorker cleans slot and starts fresh worker.
      const crashedPid = wAAfterMaint.pid;
      wAAfterMaint.process.kill('SIGKILL');
      await wAAfterMaint.exitPromise;

      const wARecovered = await workers.getWorker(tenantA);
      assert.notEqual(wARecovered.pid, crashedPid);

      // 5. stopTenant stops only tenantA; tenantB remains alive; external rogue lock blocks maintenance.
      await workers.stopTenant(tenantA.tenant_id);
      assert.equal(workers.peekWorker(tenantA.tenant_id), null);
      assert.equal(workers.peekWorker(tenantB.tenant_id)?.pid, wB.pid);

      const externalBlocker = await acquireInstanceLock(tenantDirA, { role: 'gateway' });
      try {
        await assert.rejects(
          () => workers.withExclusiveTenantMaintenance(tenantA, () => 'never-runs'),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
        );
      } finally {
        await externalBlocker.release();
      }

      await workers.stopAll();
      assert.equal(workers.isStopping, true);
      assert.equal(wB.hasExited(), true);

      // Post-shutdown requests reject 503 SERVICE_UNREACHABLE
      await assert.rejects(
        () => workers.getWorker(tenantA),
        (err) => err instanceof TenantRuntimeError && err.statusCode === 503,
      );
      await assert.rejects(
        () => workers.withExclusiveTenantMaintenance(tenantA, () => {}),
        (err) => err instanceof TenantRuntimeError && err.statusCode === 503,
      );

      // Confirm instance locks can be acquired immediately after stopAll
      const postStopLock = await acquireInstanceLock(tenantDirA, { role: 'maintenance' });
      await postStopLock.release();
    } finally {
      if (prevKeyEnv === undefined) delete process.env.HARNESSHUB_DECISION_SECRET_KEY_FILE;
      else process.env.HARNESSHUB_DECISION_SECRET_KEY_FILE = prevKeyEnv;
      if (prevKvEnv === undefined) delete process.env.HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE;
      else process.env.HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE = prevKvEnv;
      if (prevUrlEnv === undefined) delete process.env.HARNESSHUB_SERVER_URL;
      else process.env.HARNESSHUB_SERVER_URL = prevUrlEnv;
      await workers.stopAll();
    }
  });
});

test('TenantWorkers handles startup failures, timeouts, mismatched identities, SIGTERM->SIGKILL escalation, diagnostics, and startup semaphore', async () => {
  await withTempGateway(async ({ rootToken, registry }) => {
    const diagnostics = [];
    const workers = new TenantWorkers({
      registry,
      workerEntryPath,
      maxConcurrentStarts: 2,
      readyTimeoutMs: 450,
      readyPollMs: 40,
      gracefulStopMs: 120,
      finalKillMs: 120,
      onDiagnostic: (tid, diag) => diagnostics.push({ tid, diag }),
    });

    try {
      const tFail = await enrollSyntheticTenant(registry, rootToken, 'FailEarly');
      await assert.rejects(
        () => workers.getWorker(tFail, { extraWorkerArgs: ['--mode', 'fail-early'] }),
        (err) => err instanceof TenantRuntimeError && err.statusCode === 503,
      );
      assert.equal(workers.peekWorker(tFail.tenant_id), null);

      const tHang = await enrollSyntheticTenant(registry, rootToken, 'SlowHang');
      await assert.rejects(
        () => workers.getWorker(tHang, { extraWorkerArgs: ['--mode', 'slow-hang'] }),
        (err) => err instanceof TenantRuntimeError && err.statusCode === 503,
      );
      // After timeout cleanup, lock must NOT stay held by zombie process.
      const afterHangLock = await acquireInstanceLock(registry.directoryFor(tHang), { role: 'maintenance' });
      await afterHangLock.release();

      const tMismatch = await enrollSyntheticTenant(registry, rootToken, 'WrongTenant');
      await assert.rejects(
        () => workers.getWorker(tMismatch, { extraWorkerArgs: ['--mode', 'wrong-tenant'] }),
        (err) => err instanceof TenantRuntimeError && err.message.includes('mismatched tenant identity'),
      );
      const afterMismatchLock = await acquireInstanceLock(registry.directoryFor(tMismatch), { role: 'maintenance' });
      await afterMismatchLock.release();

      // SIGTERM -> SIGKILL escalation when worker ignores stdin EOF and SIGTERM
      const tStubborn = await enrollSyntheticTenant(registry, rootToken, 'Stubborn');
      const stubbornWorker = await workers.getWorker(tStubborn, { extraWorkerArgs: ['--mode', 'ignore-sigterm'] });
      assert.ok(stubbornWorker.pid > 0);
      await workers.stopTenant(tStubborn.tenant_id);
      assert.equal(stubbornWorker.hasExited(), true);
      const afterKillLock = await acquireInstanceLock(registry.directoryFor(tStubborn), { role: 'maintenance' });
      await afterKillLock.release();

      // Diagnostic pipe allowlist filters secrets & >4096 overflow while retaining valid records
      const tDiag = await enrollSyntheticTenant(registry, rootToken, 'Diag');
      await workers.getWorker(tDiag, { extraWorkerArgs: ['--mode', 'emit-diag'] });
      await workers.stopTenant(tDiag.tenant_id);
      assert.equal(diagnostics.length, 1);
      assert.equal(diagnostics[0].tid, tDiag.tenant_id);
      assert.equal(diagnostics[0].diag.request_id, 'req-synth-1');

      // Concurrency cap test: 4 distinct tenants started concurrently under maxConcurrentStarts=2
      const batchTenants = [];
      for (let i = 0; i < 4; i += 1) {
        batchTenants.push(await enrollSyntheticTenant(registry, rootToken, `Batch ${i}`));
      }
      let peakActive = 0;
      const sample = setInterval(() => {
        if (workers.activeStartupCount > peakActive) peakActive = workers.activeStartupCount;
      }, 5);
      const started = await Promise.all(
        batchTenants.map((t) => workers.getWorker(t, { extraWorkerArgs: ['--ready-delay-ms', '40'] })),
      );
      clearInterval(sample);
      assert.equal(started.length, 4);
      assert.ok(peakActive <= 2, `Startup semaphore exceeded cap 2 (observed ${peakActive})`);
      assert.equal(workers.activeStartupCount, 0);
    } finally {
      await workers.stopAll();
    }
  });
});
