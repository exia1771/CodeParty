import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  TenantRegistry,
  TenantRuntimeError,
  TenantWorkers,
  acquireInstanceLock,
} from '../../src/tenant/index.mjs';
import { pinnedWorkerGet } from '../../src/tenant/worker-transport.mjs';

const workerEntryPath = fileURLToPath(new URL('./synthetic-worker.mjs', import.meta.url));
const isWin = process.platform === 'win32';
const START_READY_TIMEOUT_MS = isWin ? 12_000 : 6_000;
const HANG_READY_TIMEOUT_MS = isWin ? 1_600 : 450;
const STOP_GRACEFUL_MS = isWin ? 4_000 : 2_500;
const STOP_KILL_MS = isWin ? 2_000 : 1_000;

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

test(
  'TenantWorkers manages isolated child processes, stripped env, OS locks, crash recovery, and exclusive storage maintenance',
  async () => {
    await withTempGateway(async ({ rootToken, registry }) => {
      const tenantA = await enrollSyntheticTenant(registry, rootToken, 'Tenant A');
      const tenantB = await enrollSyntheticTenant(registry, rootToken, 'Tenant B');
      const tenantDirA = registry.directoryFor(tenantA);

      const prevKeyEnv = process.env.HARNESSHUB_DECISION_SECRET_KEY_FILE;
      const prevKvEnv = process.env.HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE;
      const prevUrlEnv = process.env.HARNESSHUB_SERVER_URL;
      process.env.HARNESSHUB_DECISION_SECRET_KEY_FILE = '/tmp/should-be-stripped-decision.key';
      process.env.HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE = '/tmp/should-be-stripped-kv.key';
      process.env.HARNESSHUB_SERVER_URL = 'http://127.0.0.1:9999';

      const workers = new TenantWorkers({
        registry,
        workerEntryPath,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: STOP_GRACEFUL_MS,
        finalKillMs: STOP_KILL_MS,
      });

      try {
        const [wA1, wA2] = await Promise.all([
          workers.getWorker(tenantA),
          workers.getWorker(tenantA),
        ]);
        assert.ok(wA1.pid > 0);
        assert.equal(wA1.pid, wA2.pid);

        const readyPayload = JSON.parse((await pinnedWorkerGet(wA1, '/health/ready')).bodyText);
        assert.equal(readyPayload.tenant_id, tenantA.tenant_id);
        assert.deepEqual(readyPayload.forbidden_inherited, []);
        assert.equal(readyPayload.worker_env_scrubbed, true);
        assert.equal(readyPayload.lock_held, true);
        assert.ok(readyPayload.holder_pid > 0);

        const writeOk = JSON.parse((await pinnedWorkerGet(wA1, '/probe-write')).bodyText);
        assert.equal(writeOk.wrote, true);

        const wB = await workers.getWorker(tenantB);
        assert.notEqual(wB.pid, wA1.pid);

        // 1. Unexpected lock loss inside running worker immediately refuses writes and terminates worker
        process.kill(readyPayload.holder_pid, 'SIGKILL');
        await wA1.exitPromise;
        assert.equal(wA1.hasExited(), true);
        assert.notEqual(wA1.process.exitCode, 0);

        // Next getWorker recycles dead worker cleanly
        const wARecoveredFromLockLoss = await workers.getWorker(tenantA);
        assert.notEqual(wARecoveredFromLockLoss.pid, wA1.pid);

        // 2. While workerA runs, external acquisition of tenantDirA lock is blocked by OS kernel lock
        await assert.rejects(
          () => acquireInstanceLock(tenantDirA, { role: 'maintenance' }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
        );

        // 3. Exclusive maintenance stops workerA cleanly, holds OS lock, and detects unexpected maintenance lock loss
        let lockContentionDuringMaintenance = false;
        let restartCompleted = false;
        let restartPromise = null;

        const maintenanceResult = await workers.withExclusiveTenantMaintenance(tenantA, async ({ lock, assertWritable }) => {
          assert.equal(wARecoveredFromLockLoss.hasExited(), true);
          assert.equal(lock.isHeld(), true);
          assertWritable();

          await assert.rejects(
            () => acquireInstanceLock(tenantDirA, { role: 'gateway' }),
            (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
          );
          lockContentionDuringMaintenance = true;

          restartPromise = workers.getWorker(tenantA).then((restarted) => {
            restartCompleted = true;
            return restarted;
          });

          await new Promise((r) => setTimeout(r, 80));
          assert.equal(restartCompleted, false, 'New worker must not start while exclusive maintenance holds lifecycle');
          return { ok: true };
        });

        assert.equal(lockContentionDuringMaintenance, true);
        assert.equal(maintenanceResult.ok, true);
        const wAAfterMaint = await restartPromise;
        assert.equal(restartCompleted, true);

        // 4. Unexpected lock-holder death during withExclusiveTenantMaintenance must reject assertWritable & maintenance
        await assert.rejects(
          () => workers.withExclusiveTenantMaintenance(tenantA, async ({ lock, assertWritable }) => {
            assertWritable();
            process.kill(lock.holderPid, 'SIGKILL');
            await new Promise((r) => lock.signal.addEventListener('abort', r, { once: true }));
            assert.throws(
              () => assertWritable(),
              (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
            );
            return 'swallowed-return-must-not-win';
          }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
        );

        // Crash recovery & stopAll cleanup
        const wABeforeKill = await workers.getWorker(tenantA);
        wABeforeKill.process.kill('SIGKILL');
        await wABeforeKill.exitPromise;

        const wARecovered = await workers.getWorker(tenantA);
        assert.notEqual(wARecovered.pid, wABeforeKill.pid);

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

        await assert.rejects(
          () => workers.getWorker(tenantA),
          (err) => err instanceof TenantRuntimeError && err.statusCode === 503,
        );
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
  },
);

test(
  'TenantWorkers stops all workers and refuses new operations if bound gatewayLock is lost unexpectedly',
  async () => {
    await withTempGateway(async ({ dir, rootToken, registry }) => {
      const tenant = await enrollSyntheticTenant(registry, rootToken, 'GatewayBound');
      const gatewayLock = await acquireInstanceLock(path.join(dir, 'gateway-lock-dir'), { role: 'gateway' });
      const workers = new TenantWorkers({
        registry,
        workerEntryPath,
        gatewayLock,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: STOP_GRACEFUL_MS,
        finalKillMs: STOP_KILL_MS,
      });

      try {
        const w = await workers.getWorker(tenant);
        assert.equal(w.hasExited(), false);

        // Simulate unexpected gateway instance lock loss (holder exits abnormally)
        process.kill(gatewayLock.holderPid, 'SIGKILL');
        await new Promise((resolve) => {
          if (gatewayLock.signal.aborted) resolve();
          else gatewayLock.signal.addEventListener('abort', resolve, { once: true });
        });

        await w.exitPromise;
        assert.equal(w.hasExited(), true);
        assert.equal(workers.lockLostError?.code, 'INSTANCE_LOCK_LOST');

        await assert.rejects(
          () => workers.getWorker(tenant),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
        );
        await assert.rejects(
          () => workers.withExclusiveTenantMaintenance(tenant, () => {}),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
        );
      } finally {
        await workers.stopAll();
        try {
          await gatewayLock.release();
        } catch (err) {
          assert.equal(err?.code, 'INSTANCE_LOCK_LOST');
        }
      }
    });
  },
);

test(
  'TenantWorkers handles startup failures, timeouts, mismatched identities, SIGTERM->SIGKILL escalation, diagnostics, and startup semaphore',
  async () => {
    await withTempGateway(async ({ rootToken, registry }) => {
      const diagnostics = [];
      const shortStopMs = isWin ? 1000 : 120;
      const slowHangWorkers = new TenantWorkers({
        registry,
        workerEntryPath,
        readyTimeoutMs: HANG_READY_TIMEOUT_MS,
        readyPollMs: 40,
        gracefulStopMs: shortStopMs,
        finalKillMs: shortStopMs,
      });
      const workers = new TenantWorkers({
        registry,
        workerEntryPath,
        maxConcurrentStarts: 2,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        readyPollMs: 40,
        gracefulStopMs: shortStopMs,
        finalKillMs: shortStopMs,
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
          () => slowHangWorkers.getWorker(tHang, { extraWorkerArgs: ['--mode', 'slow-hang'] }),
          (err) => err instanceof TenantRuntimeError && err.statusCode === 503,
        );
        const afterHangLock = await acquireInstanceLock(registry.directoryFor(tHang), { role: 'maintenance' });
        await afterHangLock.release();

        const tMismatch = await enrollSyntheticTenant(registry, rootToken, 'WrongTenant');
        await assert.rejects(
          () => workers.getWorker(tMismatch, { extraWorkerArgs: ['--mode', 'wrong-tenant'] }),
          (err) => err instanceof TenantRuntimeError && err.message.includes('mismatched tenant identity'),
        );
        const afterMismatchLock = await acquireInstanceLock(registry.directoryFor(tMismatch), { role: 'maintenance' });
        await afterMismatchLock.release();

        const tStubborn = await enrollSyntheticTenant(registry, rootToken, 'Stubborn');
        const stubbornWorker = await workers.getWorker(tStubborn, { extraWorkerArgs: ['--mode', 'ignore-sigterm'] });
        assert.ok(stubbornWorker.pid > 0);
        await workers.stopTenant(tStubborn.tenant_id);
        assert.equal(stubbornWorker.hasExited(), true);
        const afterKillLock = await acquireInstanceLock(registry.directoryFor(tStubborn), { role: 'maintenance' });
        await afterKillLock.release();

        const tDiag = await enrollSyntheticTenant(registry, rootToken, 'Diag');
        await workers.getWorker(tDiag, { extraWorkerArgs: ['--mode', 'emit-diag'] });
        await workers.stopTenant(tDiag.tenant_id);
        assert.equal(diagnostics.length, 1);
        assert.equal(diagnostics[0].tid, tDiag.tenant_id);
        assert.equal(diagnostics[0].diag.request_id, 'req-synth-1');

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
        await slowHangWorkers.stopAll();
        await workers.stopAll();
      }
    });
  },
);

function isPidAlive(pid) {
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return err?.code !== 'ESRCH';
  }
}

async function waitForPidExit(pid, timeoutMs = 4000) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (!isPidAlive(pid)) return true;
    await new Promise((r) => setTimeout(r, 30));
  }
  return !isPidAlive(pid);
}

test(
  'TenantWorkers default config enforces verified process-tree graceful stop, timeout escalation, orphan cleanup, and external process isolation',
  async () => {
    await withTempGateway(async ({ dir, rootToken, registry }) => {
      // Unrelated external synthetic process that MUST NEVER be touched by any TenantWorkers tree cleanup.
      const sentinel = spawn(process.execPath, ['-e', 'setInterval(() => {}, 10000);'], {
        stdio: 'ignore',
        windowsHide: true,
      });

      const shortStopMs = isWin ? 1000 : 180;
      // Intentionally omit `alwaysSweepDescendants` so Windows exercises default `false` (C# parity)
      // and Linux exercises default `true`.
      const workers = new TenantWorkers({
        registry,
        workerEntryPath,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: shortStopMs,
        finalKillMs: shortStopMs,
        diagnosticDrainTimeoutMs: isWin ? 400 : 250,
      });

      try {
        // 1. Normal graceful shutdown stops descendant subtree cleanly under default production config
        const tGraceful = await enrollSyntheticTenant(registry, rootToken, 'GracefulTree');
        const gracefulMarker = path.join(dir, 'graceful-descendants.json');
        const wGraceful = await workers.getWorker(tGraceful, {
          extraWorkerArgs: ['--descendant-mode', 'graceful', '--descendant-marker', gracefulMarker],
        });
        const gracefulTree = JSON.parse(fs.readFileSync(gracefulMarker, 'utf8'));
        assert.ok(isPidAlive(gracefulTree.childPid));
        assert.ok(isPidAlive(gracefulTree.grandchildPid));

        await workers.stopTenant(tGraceful.tenant_id);
        assert.equal(wGraceful.hasExited(), true);
        assert.equal(workers.peekWorker(tGraceful.tenant_id), null);
        assert.equal(await waitForPidExit(gracefulTree.childPid, 3000), true);
        assert.equal(await waitForPidExit(gracefulTree.grandchildPid, 3000), true);
        const lockAfterGraceful = await acquireInstanceLock(registry.directoryFor(tGraceful), { role: 'maintenance' });
        await lockAfterGraceful.release();

        // 2. Stubborn worker + detached child + grandchild escalate cleanly and terminate entire tree
        const tStubborn = await enrollSyntheticTenant(registry, rootToken, 'StubbornTree');
        const stubbornMarker = path.join(dir, 'stubborn-descendants.json');
        const wStubborn = await workers.getWorker(tStubborn, {
          extraWorkerArgs: ['--descendant-mode', 'stubborn-tree', '--descendant-marker', stubbornMarker],
        });
        const stubbornTree = JSON.parse(fs.readFileSync(stubbornMarker, 'utf8'));
        assert.ok(isPidAlive(stubbornTree.childPid));
        assert.ok(isPidAlive(stubbornTree.grandchildPid));

        await workers.stopTenant(tStubborn.tenant_id);
        assert.equal(wStubborn.hasExited(), true);
        assert.equal(await waitForPidExit(wStubborn.pid, 3000), true);
        assert.equal(await waitForPidExit(stubbornTree.childPid, 3000), true);
        assert.equal(await waitForPidExit(stubbornTree.grandchildPid, 3000), true);
        const lockAfterStubborn = await acquireInstanceLock(registry.directoryFor(tStubborn), { role: 'maintenance' });
        await lockAfterStubborn.release();

        // 3. Pipe-holding grandchild when worker root exits 0 cleanly MUST NOT hang stopTenant even under Windows default config
        const tPipe = await enrollSyntheticTenant(registry, rootToken, 'PipeOrphan');
        const pipeMarker = path.join(dir, 'pipe-descendants.json');
        await workers.getWorker(tPipe, {
          extraWorkerArgs: ['--descendant-mode', 'pipe-orphan', '--descendant-marker', pipeMarker],
        });
        const pipeTree = JSON.parse(fs.readFileSync(pipeMarker, 'utf8'));
        await workers.stopTenant(tPipe.tenant_id);
        assert.equal(await waitForPidExit(pipeTree.grandchildPid, 3000), true);

        // 4. Worker crash (SIGKILL) leaving orphaned descendants still reaps subtree on stopTenant/stopAll
        const tCrash = await enrollSyntheticTenant(registry, rootToken, 'CrashOrphan');
        const crashMarker = path.join(dir, 'crash-descendants.json');
        const wCrash = await workers.getWorker(tCrash, {
          extraWorkerArgs: ['--descendant-mode', 'crash-orphan', '--descendant-marker', crashMarker],
        });
        const crashTree = JSON.parse(fs.readFileSync(crashMarker, 'utf8'));
        process.kill(wCrash.pid, 'SIGKILL');
        await waitForPidExit(wCrash.pid, 3000);

        await workers.stopTenant(tCrash.tenant_id);
        assert.equal(await waitForPidExit(crashTree.childPid, 3000), true);
        assert.equal(await waitForPidExit(crashTree.grandchildPid, 3000), true);

        // External sentinel process stays alive throughout all worker tree cleanups!
        assert.equal(sentinel.exitCode, null);
        assert.equal(isPidAlive(sentinel.pid), true);

        // 5. Out-of-the-box `new TenantWorkers({ registry, workerEntryPath })` (ALL defaults) stops GracefulTree promptly
        const pureDefaultWorkers = new TenantWorkers({ registry, workerEntryPath });
        try {
          const tPure = await enrollSyntheticTenant(registry, rootToken, 'PureDefault');
          const pureMarker = path.join(dir, 'pure-default-descendants.json');
          const wPure = await pureDefaultWorkers.getWorker(tPure, {
            extraWorkerArgs: ['--descendant-mode', 'graceful', '--descendant-marker', pureMarker],
          });
          const pureTree = JSON.parse(fs.readFileSync(pureMarker, 'utf8'));
          const startStopAt = Date.now();
          await pureDefaultWorkers.stopTenant(tPure.tenant_id);
          assert.ok(Date.now() - startStopAt < 5_000, 'Default production shutdown should complete promptly without timeout escalation');
          assert.equal(wPure.hasExited(), true);
          assert.equal(await waitForPidExit(pureTree.childPid, 3000), true);
          assert.equal(await waitForPidExit(pureTree.grandchildPid, 3000), true);
        } finally {
          await pureDefaultWorkers.stopAll();
        }
      } finally {
        await workers.stopAll();
        if (sentinel.exitCode === null) {
          sentinel.kill('SIGKILL');
        }
      }
    });
  },
);

test(
  'TenantWorkers fault injection: failed OS exit or descendant cleanup retains Slot, blocks maintenance, closes resources cleanly, and recovers on retry',
  async () => {
    await withTempGateway(async ({ rootToken, registry }) => {
      const tenantA = await enrollSyntheticTenant(registry, rootToken, 'FaultExit');
      const tenantB = await enrollSyntheticTenant(registry, rootToken, 'FaultTree');

      // 1. OS root exit failure (`EPERM` / unkillable) preserves slot, blocks maintenance & getWorker, destroys agent, and recovers
      let allowKill = false;
      let blockTreeKill = true;
      let failTreeErr = new TenantRuntimeError(500, 'PROCESS_TREE_OP_FAILED', 'Simulated kill-tree failure');
      let realChild = null;
      let realChildKill = null;

      const workers = new TenantWorkers({
        registry,
        workerEntryPath,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: 80,
        finalKillMs: 60,
        forceExitWaitMs: 60,
        reapWaitMs: 40,
        diagnosticDrainTimeoutMs: 100,
        alwaysSweepDescendants: false,
        _spawnProcess: (execPath, args, opts) => {
          const child = spawn(execPath, args, opts);
          const origKill = child.kill.bind(child);
          realChild = child;
          realChildKill = origKill;
          child.kill = (sig) => {
            if (!allowKill) {
              throw Object.assign(new Error('Simulated unkillable EPERM'), { code: 'EPERM' });
            }
            return origKill(sig);
          };
          return child;
        },
        _terminateProcessTree: async (tracker, opts) => {
          if (blockTreeKill && opts?.force) {
            if (failTreeErr) throw failTreeErr;
            return { platform: tracker?.platform ?? process.platform, signaledPids: [], remainingPids: [999001] };
          }
          if (opts?.force && realChild && realChild.exitCode === null && realChild.signalCode === null) {
            realChildKill('SIGKILL');
          }
          return { platform: tracker?.platform ?? process.platform, signaledPids: [], remainingPids: [] };
        },
      });

      try {
        // Keep root stubborn so stdin/SIGTERM don't stop it before force kill
        const wA = await workers.getWorker(tenantA, { extraWorkerArgs: ['--mode', 'ignore-sigterm'] });
        let agentDestroyCount = 0;
        const origDestroy = wA.agent.destroy.bind(wA.agent);
        wA.agent.destroy = () => {
          agentDestroyCount += 1;
          return origDestroy();
        };

        await assert.rejects(
          () => workers.stopTenant(tenantA.tenant_id),
          (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_STOP_FAILED',
        );
        assert.equal(agentDestroyCount >= 1, true, 'Agent sockets must be destroyed even on stop failure');
        assert.equal(workers.peekWorker(tenantA.tenant_id), null, 'Stop-failed worker must never be exposed by peekWorker');
        assert.equal(wA.hasExited(), false);

        let maintenanceEntered = false;
        await assert.rejects(
          () =>
            workers.withExclusiveTenantMaintenance(tenantA, () => {
              maintenanceEntered = true;
              return 'must-not-run';
            }),
          (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_STOP_FAILED',
        );
        assert.equal(maintenanceEntered, false, 'Maintenance MUST NOT start while previous stop failed');

        await assert.rejects(
          () => workers.getWorker(tenantA),
          (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_STOP_FAILED',
        );

        // Allow kill now and verify retry inside maintenance succeeds cleanly
        allowKill = true;
        blockTreeKill = false;
        const recovered = await workers.withExclusiveTenantMaintenance(tenantA, async ({ lock }) => {
          assert.equal(wA.hasExited(), true);
          assert.equal(lock.isHeld(), true);
          return 'recovered-after-retry';
        });
        assert.equal(recovered, 'recovered-after-retry');

        // 2. Root exits 0 cleanly, yet descendant sweep fails (`remainingPids` non-empty, then `PROCESS_TREE_OP_FAILED`)
        //    under `alwaysSweepDescendants: false` (requires explicit initial trigger / retry)
        let injectedTreeCalls = 0;
        let simMode = 'remaining';
        const treeWorkers = new TenantWorkers({
          registry,
          workerEntryPath,
          readyTimeoutMs: START_READY_TIMEOUT_MS,
          gracefulStopMs: 80,
          finalKillMs: 60,
          forceExitWaitMs: 60,
          reapWaitMs: 40,
          diagnosticDrainTimeoutMs: 80,
          alwaysSweepDescendants: false,
          _terminateProcessTree: async (tracker) => {
            injectedTreeCalls += 1;
            if (simMode === 'remaining') {
              return { platform: tracker?.platform ?? process.platform, signaledPids: [], remainingPids: [888001, 888002] };
            }
            if (simMode === 'throw') {
              throw new TenantRuntimeError(500, 'PROCESS_TREE_OP_FAILED', 'Simulated Win32Exception');
            }
            return { platform: tracker?.platform ?? process.platform, signaledPids: [], remainingPids: [] };
          },
        });

        try {
          // Use ignore-sigterm so graceful timeout forces escalated tree sweep (`escalatedToForce=true`), then simulate survivor
          const wB = await treeWorkers.getWorker(tenantB, { extraWorkerArgs: ['--mode', 'ignore-sigterm'] });
          assert.ok(wB.pid > 0);
          await assert.rejects(
            () => treeWorkers.stopTenant(tenantB.tenant_id),
            (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_STOP_FAILED' && err.message.includes('888001'),
          );
          assert.equal(wB.hasExited(), true, 'Root exited via direct SIGKILL fallback even though descendants survived');

          // Next retry (with `alwaysSweepDescendants: false`) MUST STILL sweep because `pendingTreeCleanup` persisted
          simMode = 'throw';
          let enteredMaintB = false;
          const callsBeforeMaint = injectedTreeCalls;
          await assert.rejects(
            () =>
              treeWorkers.withExclusiveTenantMaintenance(tenantB, () => {
                enteredMaintB = true;
              }),
            (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_STOP_FAILED',
          );
          assert.equal(enteredMaintB, false);
          assert.ok(injectedTreeCalls > callsBeforeMaint, 'Retry must re-run process tree sweep even with alwaysSweepDescendants=false');

          // Clear fault -> retry succeeds & releases slot for maintenance
          simMode = 'clear';
          const maintOk = await treeWorkers.withExclusiveTenantMaintenance(tenantB, ({ lock }) => {
            assert.equal(lock.isHeld(), true);
            return 'maint-ok';
          });
          assert.equal(maintOk, 'maint-ok');
        } finally {
          simMode = 'clear';
          await treeWorkers.stopAll();
        }
      } finally {
        allowKill = true;
        blockTreeKill = false;
        try {
          if (realChild && realChild.exitCode === null && realChild.signalCode === null) {
            realChildKill?.('SIGKILL');
          }
        } catch {
          // Ignore cleanup race.
        }
        await workers.stopAll();
      }
    });
  },
);

test(
  'TenantWorkers fault injection: bounded diagnostic drain, waitReady cleanup failure semaphore release, stopAll retry, and C# default Windows parity',
  async () => {
    await withTempGateway(async ({ dir, rootToken, registry }) => {
      const tenantDrain = await enrollSyntheticTenant(registry, rootToken, 'HungDrain');
      const tenantReady = await enrollSyntheticTenant(registry, rootToken, 'ReadyFail');
      const tenantOk = await enrollSyntheticTenant(registry, rootToken, 'StopAllOk');
      const tenantBad = await enrollSyntheticTenant(registry, rootToken, 'StopAllBad');

      // 1. Hung diagnostic stdout/stderr streams converge within bounded diagnosticDrainTimeoutMs and destroy streams
      const diagReceived = [];
      let wrappedOut = null;
      let wrappedErr = null;
      let hungDrainChild = null;
      const drainWorkers = new TenantWorkers({
        registry,
        workerEntryPath,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: STOP_GRACEFUL_MS,
        finalKillMs: STOP_KILL_MS,
        diagnosticDrainTimeoutMs: 120,
        alwaysSweepDescendants: false,
        onDiagnostic: (_tid, diag) => diagReceived.push(diag),
        _spawnProcess: (execPath, args, opts) => {
          const child = spawn(execPath, args, opts);
          hungDrainChild = child;
          const outProxy = new PassThrough();
          const errProxy = new PassThrough();
          child.stdout.on('data', (c) => {
            if (!outProxy.destroyed) outProxy.write(c);
          });
          child.stderr.on('data', (c) => {
            if (!errProxy.destroyed) errProxy.write(c);
          });
          // Intentionally never end outProxy/errProxy when child exits, simulating a permanently wedged pipe
          wrappedOut = outProxy;
          wrappedErr = errProxy;
          Object.defineProperty(child, 'stdout', { value: outProxy, configurable: true });
          Object.defineProperty(child, 'stderr', { value: errProxy, configurable: true });
          return child;
        },
      });

      try {
        const wDrain = await drainWorkers.getWorker(tenantDrain, { extraWorkerArgs: ['--mode', 'emit-diag'] });
        const stopStart = Date.now();
        await drainWorkers.stopTenant(tenantDrain.tenant_id);
        const stopElapsed = Date.now() - stopStart;

        assert.equal(wDrain.hasExited(), true);
        assert.ok(stopElapsed < 4000, `Bounded drain should not hang (elapsed=${stopElapsed}ms)`);
        assert.equal(diagReceived.length, 1);
        assert.equal(diagReceived[0].request_id, 'req-synth-1');
        assert.equal(wrappedOut.destroyed, true, 'Hung stdout must be destroyed on drain timeout');
        assert.equal(wrappedErr.destroyed, true, 'Hung stderr must be destroyed on drain timeout');
        assert.equal(wrappedOut.listenerCount('data'), 0);
        assert.equal(wrappedErr.listenerCount('data'), 0);
        assert.equal(drainWorkers.peekWorker(tenantDrain.tenant_id), null);
      } finally {
        if (hungDrainChild && hungDrainChild.exitCode === null) {
          try {
            hungDrainChild.kill('SIGKILL');
          } catch {}
        }
        await drainWorkers.stopAll();
      }

      // 2. Startup readiness failure + stop failure (tight expected timeout isolated from real starts),
      //    semaphore release, and separate partial stopAll() failure/retry (normal START_READY_TIMEOUT_MS).
      let blockStop = true;
      const children = new Map();
      const createFaultWorkers = (extraOpts, allowKillTenants = new Set()) => {
        const ownedChildren = new Map();
        const instance = new TenantWorkers({
          registry,
          workerEntryPath,
          forceExitWaitMs: 60,
          reapWaitMs: 40,
          diagnosticDrainTimeoutMs: 60,
          alwaysSweepDescendants: false,
          _spawnProcess: (execPath, args, opts) => {
            const tid = args[args.indexOf('--tenant-id') + 1];
            const child = spawn(execPath, args, opts);
            const origKill = child.kill.bind(child);
            const origStdinEnd = child.stdin?.end?.bind(child.stdin);
            const entry = { tid, child, origKill, origStdinEnd };
            ownedChildren.set(tid, entry);
            children.set(`${Date.now()}-${Math.random()}-${tid}`, entry);
            if (!allowKillTenants.has(tid) && child.stdin && origStdinEnd) {
              child.stdin.end = () => {
                if (!blockStop) origStdinEnd();
              };
            }
            child.kill = (sig) => {
              if (blockStop && !allowKillTenants.has(tid)) {
                throw Object.assign(new Error('Injected stop block'), { code: 'EPERM' });
              }
              return origKill(sig);
            };
            return child;
          },
          _terminateProcessTree: async (tracker, opts) => {
            const match = Array.from(ownedChildren.values()).find((c) => c.child.pid === tracker?.rootPid);
            if (blockStop && opts?.force) {
              if (match && allowKillTenants.has(match.tid)) {
                return { platform: tracker?.platform ?? process.platform, signaledPids: [], remainingPids: [] };
              }
              throw new TenantRuntimeError(500, 'PROCESS_TREE_OP_FAILED', 'Blocked tree stop');
            }
            if (opts?.force && match && match.child.exitCode === null) {
              try {
                match.origKill('SIGKILL');
              } catch {}
            }
            return { platform: tracker?.platform ?? process.platform, signaledPids: [], remainingPids: [] };
          },
          ...extraOpts,
        });
        return { instance, ownedChildren };
      };

      const { instance: readyFailWorkers } = createFaultWorkers({
        maxConcurrentStarts: 1,
        readyTimeoutMs: HANG_READY_TIMEOUT_MS,
        readyPollMs: 40,
        gracefulStopMs: 60,
        finalKillMs: 60,
      });

      const { instance: stopAllWorkers, ownedChildren: stopAllChildren } = createFaultWorkers(
        {
          readyTimeoutMs: START_READY_TIMEOUT_MS,
          gracefulStopMs: 300,
          finalKillMs: 150,
          stopSignal: {
            enabled: true,
            dataDirectory: path.join(dir, 'sig-dir'),
            watchPosixSignals: false,
          },
        },
        new Set([tenantOk.tenant_id]),
      );

      try {
        await assert.rejects(
          () => readyFailWorkers.getWorker(tenantReady, { extraWorkerArgs: ['--mode', 'slow-hang'] }),
          (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_STOP_FAILED',
        );
        assert.equal(readyFailWorkers.activeStartupCount, 0, 'Startup semaphore must be released even when cleanup fails');
        assert.equal(readyFailWorkers.peekWorker(tenantReady.tenant_id), null);

        // Second getWorker for tenantReady MUST STILL attempt stop & reject rather than returning unready slot.worker
        await assert.rejects(
          () => readyFailWorkers.getWorker(tenantReady),
          (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_STOP_FAILED',
        );

        blockStop = false;
        await readyFailWorkers.stopTenant(tenantReady.tenant_id);

        // Partial stopAll() failure + stopSignal shutdown + retry on workers started with normal readiness budget
        await stopAllWorkers.startStopSignal();
        assert.equal(stopAllWorkers.stopSignal.isRunning(), true);

        await stopAllWorkers.getWorker(tenantOk);
        await stopAllWorkers.getWorker(tenantBad, { extraWorkerArgs: ['--mode', 'ignore-sigterm'] });
        blockStop = true;

        await assert.rejects(
          () => stopAllWorkers.stopAll(),
          (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_STOP_FAILED',
        );
        assert.equal(stopAllWorkers.peekWorker(tenantOk.tenant_id), null);
        assert.equal(stopAllWorkers.stopSignal.isRunning(), false);

        blockStop = false;
        await stopAllWorkers.stopAll();
        for (const { child } of stopAllChildren.values()) {
          assert.ok(child.exitCode !== null || child.signalCode !== null);
        }
      } finally {
        blockStop = false;
        for (const { child, origKill } of children.values()) {
          try {
            if (child.exitCode === null && child.signalCode === null) origKill('SIGKILL');
          } catch {}
        }
        await readyFailWorkers.stopAll();
        await stopAllWorkers.stopAll();
      }

      // 3. Windows C# parity (`alwaysSweepDescendants=false`): clean exit=0 skips PowerShell kill-tree, while held pipe
      //    after exit=0 triggers single sweep automatically via bounded diagnostic drain timeout.
      let winRunnerCalls = 0;
      let holdNextPipe = false;
      const heldWinChildren = [];
      const winDefaultWorkers = new TenantWorkers({
        registry,
        workerEntryPath,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: STOP_GRACEFUL_MS,
        finalKillMs: STOP_KILL_MS,
        diagnosticDrainTimeoutMs: 120,
        alwaysSweepDescendants: false,
        windowsOptions: {
          existsSync: () => true,
          env: { ...process.env, SystemRoot: 'C:\\Windows' },
          runner: () => {
            winRunnerCalls += 1;
            return '{"pids":[],"terminated":[],"remaining":[],"skipped_reused_root":false}\r\n';
          },
        },
        _spawnProcess: (execPath, args, opts) => {
          const child = spawn(execPath, args, opts);
          if (holdNextPipe) {
            heldWinChildren.push(child);
            const outHold = new PassThrough();
            child.stdout.on('data', (c) => {
              if (!outHold.destroyed) outHold.write(c);
            });
            Object.defineProperty(child, 'stdout', { value: outHold, configurable: true });
          }
          return child;
        },
      });

      const tenantWinNormal = await enrollSyntheticTenant(registry, rootToken, 'WinDefaultNormal');
      const tenantWinHeldPipe = await enrollSyntheticTenant(registry, rootToken, 'WinDefaultHeldPipe');
      try {
        const wNorm = await winDefaultWorkers.getWorker(tenantWinNormal);
        wNorm.treeTracker.platform = 'win32';
        await winDefaultWorkers.stopTenant(tenantWinNormal.tenant_id);
        assert.equal(winRunnerCalls, 0, 'Normal clean exit=0 with closed pipes must not invoke Windows PowerShell tree sweep');

        holdNextPipe = true;
        const wHeld = await winDefaultWorkers.getWorker(tenantWinHeldPipe);
        wHeld.treeTracker.platform = 'win32';
        await winDefaultWorkers.stopTenant(tenantWinHeldPipe.tenant_id);
        assert.equal(winRunnerCalls, 1, 'Held diagnostic pipe after clean exit=0 must invoke bounded post-exit tree sweep once');
      } finally {
        for (const c of heldWinChildren) {
          try {
            if (c.exitCode === null) c.kill('SIGKILL');
          } catch {}
        }
        await winDefaultWorkers.stopAll();
      }
    });
  },
);
