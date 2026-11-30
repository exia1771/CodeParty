import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import util from 'node:util';
import {
  TenantRegistry,
  TenantRuntimeError,
  TenantWorkers,
  WINDOWS_STOP_EVENT_PREFIX,
  WORKER_INSTANCE_ENV,
  WORKER_LIFECYCLE_CAPABILITIES,
  acquireInstanceLock,
  buildWindowsProcessTreeScript,
  buildWindowsStopSignalScript,
  collectVerifiedLinuxTree,
  createServerStopSignal,
  encodePowerShellUtf16Base64,
  formatWindowsStopEventName,
  normalizeStopSignalDirectory,
  parseLinuxProcStat,
  parseWindowsTreeResult,
  requestServerStop,
  sanitizePowerShellErrorCategory,
  terminateProcessTree,
} from '../../src/tenant/index.mjs';

const workerEntryPath = fileURLToPath(new URL('./synthetic-worker.mjs', import.meta.url));
const isWin = process.platform === 'win32';

async function withTempDir(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-stopsig-test-'));
  try {
    return await fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

test('formatWindowsStopEventName matches ServerStopSignal.cs path normalization and SHA-256 prefix', () => {
  assert.equal(WINDOWS_STOP_EVENT_PREFIX, 'Local\\HarnessHub.Server.Stop.');

  const expectedHash = crypto
    .createHash('sha256')
    .update('C:\\USERS\\EXIA\\APPDATA\\LOCAL\\HARNESSHUB', 'utf8')
    .digest('hex')
    .slice(0, 24);
  const expectedName = `Local\\HarnessHub.Server.Stop.${expectedHash}`;

  assert.equal(formatWindowsStopEventName('C:\\Users\\Exia\\AppData\\Local\\HarnessHub'), expectedName);
  assert.equal(formatWindowsStopEventName('c:/users/exia/appdata/local/harnesshub'), expectedName);
  assert.equal(formatWindowsStopEventName('C:\\Users\\Exia\\temp\\..\\AppData\\Local\\HarnessHub'), expectedName);

  // Explicit trailing backslash mirrors .NET Path.GetFullPath("C:\\dir\\") keeping trailing separator.
  const normalizedTrailing = normalizeStopSignalDirectory('C:\\Users\\Exia\\AppData\\', 'win32');
  assert.equal(normalizedTrailing, 'C:\\Users\\Exia\\AppData\\');
  const expectedTrailingHash = crypto
    .createHash('sha256')
    .update('C:\\USERS\\EXIA\\APPDATA\\', 'utf8')
    .digest('hex')
    .slice(0, 24);
  assert.equal(
    formatWindowsStopEventName('C:\\Users\\Exia\\AppData\\'),
    `Local\\HarnessHub.Server.Stop.${expectedTrailingHash}`,
  );

  assert.throws(
    () => formatWindowsStopEventName('   '),
    (err) => err instanceof TenantRuntimeError && err.code === 'VALIDATION_ERROR',
  );
});

test('Windows stop-signal and process-tree scripts stay static, secret-free, and sanitize errors', async () => {
  for (const op of ['listen', 'signal']) {
    const script = buildWindowsStopSignalScript(op);
    assert.match(script, /EventWaitHandle/);
    assert.match(script, /HH_STOP_EVENT_NAME/);
    assert.equal(encodePowerShellUtf16Base64(script).length > 0, true);
  }
  assert.match(buildWindowsStopSignalScript('signal'), /OpenExisting/);
  assert.match(buildWindowsStopSignalScript('signal'), /WaitHandleCannotBeOpenedException/);
  assert.match(buildWindowsStopSignalScript('signal'), /exit 2/);
  assert.match(buildWindowsStopSignalScript('listen'), /BeginRead/);

  for (const op of ['list-tree', 'kill-tree']) {
    const script = buildWindowsProcessTreeScript(op);
    assert.match(script, /Win32_Process/);
    assert.match(script, /CreationDate/);
    assert.match(script, /HH_WINPROC_ROOT_PID/);
    assert.match(script, /HH_WINPROC_MIN_CREATED_MS/);
    assert.equal(Buffer.from(encodePowerShellUtf16Base64(script), 'base64').toString('utf16le'), script);
  }
  const killTreeScript = buildWindowsProcessTreeScript('kill-tree');
  assert.match(killTreeScript, /\$proc\.WaitForExit\(3000\) -and \$proc\.HasExited/);
  assert.match(killTreeScript, /remaining\s*=/);

  // Error sanitization strips -EncodedCommand / raw command lines
  const encodedStopBlob = encodePowerShellUtf16Base64(buildWindowsStopSignalScript('signal'));
  let caughtStopErr;
  try {
    requestServerStop('C:\\Temp\\SyntheticHub', {
      platform: 'win32',
      windowsOptions: {
        runner(_exe, args) {
          throw Object.assign(
            new Error(`Command failed: powershell.exe -EncodedCommand ${encodedStopBlob}`),
            {
              status: 1,
              cmd: `powershell.exe -EncodedCommand ${encodedStopBlob}`,
              spawnargs: args,
              stderr: 'System.UnauthorizedAccessException',
            },
          );
        },
      },
    });
  } catch (err) {
    caughtStopErr = err;
  }
  assert.ok(caughtStopErr instanceof TenantRuntimeError);
  assert.equal(caughtStopErr.code, 'STOP_SIGNAL_FAILED');
  assert.match(caughtStopErr.message, /UnauthorizedAccessException/);
  assert.equal(util.inspect(caughtStopErr, { depth: 5 }).includes('-EncodedCommand'), false);
  assert.equal(util.inspect(caughtStopErr, { depth: 5 }).includes(encodedStopBlob), false);

  // Exit 2 maps cleanly to STOP_SIGNAL_NOT_FOUND matching ServerStopSignal.RequestStop
  const notFoundRes = requestServerStop('C:\\Temp\\SyntheticHub', {
    platform: 'win32',
    windowsOptions: {
      runner() {
        throw Object.assign(new Error('exit 2'), { status: 2, stderr: 'WINSTOP_NOT_FOUND' });
      },
    },
  });
  assert.deepEqual(
    { ok: notFoundRes.ok, signaled: notFoundRes.signaled, exitCode: notFoundRes.exitCode, code: notFoundRes.code },
    { ok: false, signaled: false, exitCode: 2, code: 'STOP_SIGNAL_NOT_FOUND' },
  );

  // Success path returns exitCode 0 and exact eventName
  let seenEnv = null;
  const okRes = requestServerStop('C:\\Temp\\SyntheticHub', {
    platform: 'win32',
    windowsOptions: {
      runner(_exe, _args, opts) {
        seenEnv = opts.env;
        return 'SIGNALED\r\n';
      },
    },
  });
  assert.equal(okRes.ok, true);
  assert.equal(okRes.signaled, true);
  assert.equal(okRes.exitCode, 0);
  assert.equal(seenEnv.HH_STOP_EVENT_NAME, formatWindowsStopEventName('C:\\Temp\\SyntheticHub'));

  // POSIX requestServerStop matches PlatformNotSupportedException cleanly
  assert.throws(
    () => requestServerStop('/tmp/synthetic-hub', { platform: 'linux' }),
    (err) => err instanceof TenantRuntimeError && err.statusCode === 501 && err.code === 'PLATFORM_NOT_SUPPORTED',
  );

  // Mocked Windows stop signal listener transitions READY -> SIGNALED -> invokes onStop -> clean stop()
  let stopReasons = [];
  class MockStopChild extends EventEmitter {
    constructor() {
      super();
      this.pid = 43210;
      this.exitCode = null;
      this.signalCode = null;
      this.stdout = new PassThrough();
      this.stderr = new PassThrough();
      this.stdin = {
        destroyed: false,
        end: () => {
          this.stdin.destroyed = true;
          this.exitCode = 0;
          this.emit('close', 0, null);
        },
      };
    }
  }
  const mockChild = new MockStopChild();
  const winListener = createServerStopSignal('C:\\Temp\\SyntheticHub', {
    platform: 'win32',
    onStop: (reason) => {
      stopReasons.push(reason);
    },
    windowsOptions: {
      spawner() {
        queueMicrotask(() => mockChild.stdout.write('READY\r\n'));
        return mockChild;
      },
    },
  });
  await winListener.start();
  assert.equal(winListener.isRunning(), true);
  assert.equal(winListener.mode, 'windows-named-event');
  mockChild.stdout.write('SIGNALED\r\n');
  await new Promise((r) => setTimeout(r, 20));
  assert.equal(winListener.wasSignaled(), true);
  assert.deepEqual(stopReasons, ['windows-named-event']);
  await winListener.stop();
  assert.equal(winListener.isRunning(), false);

  // Single-element PowerShell ConvertTo-Json array normalization & error category helper
  assert.deepEqual(parseWindowsTreeResult('{"pids":1234,"terminated":1234,"skipped_reused_root":false}'), {
    pids: [1234],
    terminated: [1234],
    skippedReusedRoot: false,
  });
  assert.deepEqual(parseWindowsTreeResult('{"pids":[],"terminated":[],"skipped_reused_root":true}'), {
    pids: [],
    terminated: [],
    skippedReusedRoot: true,
  });
  assert.deepEqual(
    parseWindowsTreeResult('{"pids":[2222,1111],"terminated":2222,"remaining":1111,"skipped_reused_root":false}'),
    {
      pids: [2222, 1111],
      terminated: [2222],
      remaining: [1111],
      skippedReusedRoot: false,
    },
  );
  assert.equal(sanitizePowerShellErrorCategory({ code: 'ENOENT' }), 'ENOENT');

  // Simulated Windows/Linux/POSIX terminateProcessTree failure & remainingPids propagation
  const winTracker = { platform: 'win32', rootPid: 4444, spawnedAtMs: Date.now(), exitedAtMs: null };
  const winRemainingRes = await terminateProcessTree(winTracker, {
    force: true,
    windowsOptions: {
      existsSync: () => true,
      env: { ...process.env, SystemRoot: 'C:\\Windows' },
      runner: () => '{"pids":[4444],"terminated":[],"remaining":[4444],"skipped_reused_root":false}\r\n',
    },
  });
  assert.deepEqual(winRemainingRes.remainingPids, [4444]);
  await assert.rejects(
    () =>
      terminateProcessTree(winTracker, {
        force: true,
        windowsOptions: {
          existsSync: () => true,
          env: { ...process.env, SystemRoot: 'C:\\Windows' },
          runner: () => {
            throw Object.assign(new Error('denied'), { status: 1, stderr: 'System.ComponentModel.Win32Exception' });
          },
        },
      }),
    (err) => err instanceof TenantRuntimeError && err.code === 'PROCESS_TREE_OP_FAILED',
  );

  const linuxTracker = { platform: 'linux', rootPid: 5555, spawnedAtMs: Date.now(), exitedAtMs: null };
  await assert.rejects(
    () =>
      terminateProcessTree(linuxTracker, {
        force: true,
        waitMs: 10,
        collectLinuxTree: () => [{ pid: 5555, ppid: 1, pgid: 5555, startTimeTicks: '10' }],
        killFn: () => {
          throw Object.assign(new Error('operation not permitted'), { code: 'EPERM' });
        },
      }),
    (err) => err instanceof TenantRuntimeError && err.code === 'PROCESS_TREE_OP_FAILED',
  );
});

test('process-tree identity verification handles comm parentheses, zombies, PID reuse, and unrelated processes', () => {
  const parsedSpace = parseLinuxProcStat('45123 (node (helper)) S 100 45123 100 0 -1 4194304 1 0 0 0 0 0 0 0 20 0 1 0 987654 0 0');
  assert.deepEqual(parsedSpace, {
    pid: 45123,
    state: 'S',
    ppid: 100,
    pgid: 45123,
    startTimeTicks: '987654',
  });

  const tracker = {
    platform: 'linux',
    procRoot: '/proc',
    rootPid: 5000,
    workerInstanceId: 'worker-uuid-1',
    spawnedAtMs: 1000,
    exitedAtMs: null,
    detachedGroup: true,
    rootStartTimeTicks: '100',
    knownDescendants: new Map(),
  };

  // Simulated PID reuse on rootPid (different startTimeTicks=999):
  // Must NOT collect reused rootPid=5000 or its unrelated child 5001, nor selfPid/selfPpid,
  // while STILL catching a detached descendant explicitly carrying workerInstanceId!
  const fakeTable = new Map([
    [5000, { pid: 5000, state: 'S', ppid: 1, pgid: 5000, startTimeTicks: '999' }],
    [5001, { pid: 5001, state: 'S', ppid: 5000, pgid: 5000, startTimeTicks: '1000' }],
    [6000, { pid: 6000, state: 'S', ppid: 1, pgid: 6000, startTimeTicks: '250' }],
    [7000, { pid: 7000, state: 'S', ppid: 1, pgid: 7000, startTimeTicks: '120' }],
    [8000, { pid: 8000, state: 'S', ppid: 1, pgid: 5000, startTimeTicks: '150' }],
  ]);

  const found = collectVerifiedLinuxTree(tracker, {
    table: fakeTable,
    selfPid: 7000,
    selfPpid: 1,
    envLookup: (pid, key) => (pid === 6000 && key === WORKER_INSTANCE_ENV ? 'worker-uuid-1' : null),
  });
  assert.deepEqual(
    found.map((n) => n.pid),
    [6000],
    'Reused rootPid/pgid must never be touched; only verified workerInstanceId descendant qualifies',
  );
  assert.equal(WORKER_LIFECYCLE_CAPABILITIES.managesInstalledSystemServices, false);
});

test(
  'POSIX createServerStopSignal shuts down bound TenantWorkers cleanly on SIGTERM without touching external processes',
  { skip: isWin ? 'POSIX signal test' : false },
  async () => {
    await withTempDir(async (tmp) => {
      const rootToken = crypto.randomBytes(32).toString('hex');
      const registry = new TenantRegistry({ dataDirectory: tmp, rootToken });
      const tenant = await registry.enroll(
        {
          client_id: crypto.randomUUID(),
          client_name: 'PosixSignalTenant',
          enrollment_key: `key-${crypto.randomBytes(24).toString('hex')}`,
        },
        rootToken,
      );

      const signalSource = new EventEmitter();
      const workers = new TenantWorkers({
        registry,
        workerEntryPath,
        readyTimeoutMs: 6000,
        gracefulStopMs: 2500,
        finalKillMs: 1000,
        stopSignal: {
          enabled: true,
          dataDirectory: tmp,
          processObj: signalSource,
        },
      });

      try {
        await workers.startStopSignal();
        const w = await workers.getWorker(tenant);
        assert.equal(w.hasExited(), false);

        signalSource.emit('SIGTERM');
        await new Promise((r) => setTimeout(r, 50));
        await workers.stopAll();
        assert.equal(w.hasExited(), true);
        assert.equal(workers.stopSignal.wasSignaled(), true);
        assert.equal(workers.stopSignal.getSignalReason(), 'SIGTERM');
        assert.equal(signalSource.listenerCount('SIGTERM'), 0);

        const lock = await acquireInstanceLock(registry.directoryFor(tenant), { role: 'maintenance' });
        await lock.release();
      } finally {
        await workers.stopAll();
      }
    });
  },
);

test(
  'live Windows ServerStopSignal named EventWaitHandle stops bound TenantWorkers across processes (isolated temp dir)',
  { skip: !isWin ? 'Requires live Windows named EventWaitHandle host (verified by Windows Node 24 run)' : false },
  async () => {
    await withTempDir(async (tmp) => {
      const preStart = requestServerStop(tmp);
      assert.equal(preStart.ok, false);
      assert.equal(preStart.exitCode, 2);
      assert.equal(preStart.code, 'STOP_SIGNAL_NOT_FOUND');

      const rootToken = crypto.randomBytes(32).toString('hex');
      const registry = new TenantRegistry({ dataDirectory: tmp, rootToken });
      const tenant = await registry.enroll(
        {
          client_id: crypto.randomUUID(),
          client_name: 'WinStopSignalTenant',
          enrollment_key: `key-${crypto.randomBytes(24).toString('hex')}`,
        },
        rootToken,
      );

      const workers = new TenantWorkers({
        registry,
        workerEntryPath,
        readyTimeoutMs: 12_000,
        gracefulStopMs: 4_000,
        finalKillMs: 2_000,
        stopSignal: {
          enabled: true,
          dataDirectory: tmp,
        },
      });

      try {
        await workers.startStopSignal();
        assert.equal(workers.stopSignal.isRunning(), true);

        const worker = await workers.getWorker(tenant);
        assert.equal(worker.hasExited(), false);

        const sigRes = requestServerStop(tmp);
        assert.equal(sigRes.ok, true);
        assert.equal(sigRes.signaled, true);
        assert.equal(sigRes.exitCode, 0);
        assert.equal(sigRes.eventName, workers.stopSignal.eventName);

        await worker.exitPromise;
        await workers.stopAll();
        assert.equal(worker.hasExited(), true);
        assert.equal(workers.stopSignal.wasSignaled(), true);

        const lock = await acquireInstanceLock(registry.directoryFor(tenant), { role: 'maintenance' });
        await lock.release();

        const postStop = requestServerStop(tmp);
        assert.equal(postStop.exitCode, 2);
        assert.equal(postStop.code, 'STOP_SIGNAL_NOT_FOUND');
      } finally {
        await workers.stopAll();
      }
    });
  },
);
