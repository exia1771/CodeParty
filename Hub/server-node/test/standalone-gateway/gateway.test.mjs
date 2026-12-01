import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import crypto from 'node:crypto';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

import { DESKTOP_PROTOCOL } from '../../src/contracts/constants.mjs';
import {
  DEFAULT_STANDALONE_SERVER_URL,
  DEFAULT_WORKER_ENTRY_PATH,
  parseStandaloneGatewayArgs,
  runStandaloneGatewayCli,
  startStandaloneGateway,
} from '../../src/standalone/gateway.mjs';
import { WorkerStorageRuntime } from '../../src/storage/runtime/index.mjs';
import {
  TenantRuntimeError,
  acquireInstanceLock,
  ensurePrivateDirectory,
} from '../../src/tenant/index.mjs';

const serverNodeRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const gatewayCliPath = path.join(serverNodeRoot, 'src', 'standalone', 'gateway.mjs');
const testWorkerPath = fileURLToPath(new URL('./test-desktop-worker.mjs', import.meta.url));
const isWin = process.platform === 'win32';
const LEGACY_SENTINEL = Buffer.from('SYNTHETIC_LEGACY_DATABASE_DO_NOT_OPEN_STANDALONE_GATEWAY\n');
const MAX_TEST_STDERR_CAPTURE_CHARS = 2048;

function sanitizeBoundedFailureText(raw, maxChars = 400) {
  if (typeof raw !== 'string' || raw.length === 0) return '(empty)';
  const redacted = raw
    .replace(/Bearer\s+\S+/gi, 'Bearer [REDACTED]')
    .replace(/\bhh[tc]\.[0-9a-f]+\.[0-9a-f]+\b/gi, '[REDACTED_TOKEN]')
    .replace(/\b[0-9a-f]{64}\b/gi, '[REDACTED_HEX64]')
    .replace(/[\x00-\x1f\x7f]+/g, ' ')
    .trim();
  if (redacted.length <= maxChars) return redacted || '(empty)';
  return `${redacted.slice(0, maxChars)}...(truncated)`;
}

function cleanEnv(overrides = {}) {
  const env = { ...process.env };
  for (const key of [
    'HARNESSHUB_DATA_DIR',
    'HARNESSHUB_SERVER_URL',
    'HARNESSHUB_DESKTOP_TOKEN_FILE',
    'HARNESSHUB_DECISION_SECRET_KEY_FILE',
    'HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE',
    'HARNESSHUB_ALLOWED_HOSTS',
    'HARNESSHUB_LANG',
    'NODE_OPTIONS',
  ]) {
    delete env[key];
  }
  return { ...env, ...overrides };
}

function runCliSync(args, envOverrides = {}) {
  return spawnSync(process.execPath, [gatewayCliPath, ...args], {
    cwd: serverNodeRoot,
    encoding: 'utf8',
    env: cleanEnv(envOverrides),
  });
}

function httpRequest(baseUrl, reqPath, options = {}) {
  const target = new URL(reqPath, baseUrl);
  const headers = { ...(options.headers ?? {}) };
  if (options.version !== undefined) {
    if (options.version !== null) headers[DESKTOP_PROTOCOL.headers.version] = options.version;
  } else {
    headers[DESKTOP_PROTOCOL.headers.version] = DESKTOP_PROTOCOL.version;
  }
  if (options.token) {
    headers.Authorization = `Bearer ${options.token}`;
  }
  if (options.clientId) {
    headers[DESKTOP_PROTOCOL.headers.clientId] = options.clientId;
  }
  if (options.sessionId) {
    headers[DESKTOP_PROTOCOL.headers.session] = options.sessionId;
  }
  const rawBody = options.rawBody !== undefined
    ? options.rawBody
    : (options.body !== undefined ? JSON.stringify(options.body) : null);
  if (rawBody !== null && headers['Content-Type'] === undefined && headers['content-type'] === undefined) {
    headers['Content-Type'] = 'application/json';
  }

  return new Promise((resolve, reject) => {
    const req = http.request(
      target,
      {
        method: options.method ?? 'GET',
        headers,
      },
      (res) => {
        const chunks = [];
        res.on('data', (chunk) => chunks.push(chunk));
        res.on('end', () => {
          const text = Buffer.concat(chunks).toString('utf8');
          let json = null;
          try {
            json = text ? JSON.parse(text) : null;
          } catch {
            json = null;
          }
          resolve({ status: res.statusCode ?? 0, headers: res.headers, text, json });
        });
      },
    );
    req.on('error', reject);
    if (rawBody !== null) req.write(rawBody);
    req.end();
  });
}

function isPidAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return err?.code !== 'ESRCH';
  }
}

async function withTempDir(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-standalone-gw-'));
  try {
    return await fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

async function spawnGatewayCli(args, envOverrides = {}) {
  const child = spawn(process.execPath, [gatewayCliPath, ...args], {
    cwd: serverNodeRoot,
    env: cleanEnv(envOverrides),
    stdio: ['ignore', 'pipe', 'pipe'],
  });

  let stderrBuf = '';
  let stdoutBuf = '';
  child.stderr.on('data', (chunk) => {
    if (stderrBuf.length < MAX_TEST_STDERR_CAPTURE_CHARS) {
      stderrBuf += chunk.toString('utf8').slice(0, MAX_TEST_STDERR_CAPTURE_CHARS - stderrBuf.length);
    }
  });

  const exitPromise = new Promise((resolve) => {
    child.once('close', (code, signal) => resolve({ code, signal }));
  });

  const bootInfo = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      reject(new Error(`Timed out waiting for standalone gateway readiness (stderr=${sanitizeBoundedFailureText(stderrBuf)})`));
    }, 20_000);

    child.stdout.on('data', (chunk) => {
      stdoutBuf += chunk.toString('utf8');
      const line = stdoutBuf.split(/\r?\n/).find((l) => l.trim().startsWith('{'));
      if (line) {
        clearTimeout(timer);
        resolve(JSON.parse(line));
      }
    });

    child.once('error', (err) => {
      clearTimeout(timer);
      reject(new Error(`Failed to spawn standalone gateway (${err?.code ?? 'ERR'}).`));
    });

    child.once('close', (code) => {
      if (!stdoutBuf.includes('{')) {
        clearTimeout(timer);
        reject(new Error(`Standalone gateway exited early (${code}): ${sanitizeBoundedFailureText(stderrBuf)}`));
      }
    });
  });

  return {
    child,
    bootInfo,
    exitPromise,
    getBoundedStderr: () => sanitizeBoundedFailureText(stderrBuf),
    async stopAndWait() {
      if (child.exitCode === null && child.signalCode === null) {
        if (isWin) {
          const stopRes = runCliSync(['--stop', '--data-dir', bootInfo.data_directory]);
          assert.equal(stopRes.status, 0, `gateway --stop failed: ${sanitizeBoundedFailureText(stopRes.stderr)}`);
        } else {
          child.kill('SIGTERM');
        }
      }
      return exitPromise;
    },
    async forceCleanup() {
      if (child.exitCode === null && child.signalCode === null) {
        try {
          child.kill('SIGKILL');
        } catch {}
        await exitPromise;
      }
    },
  };
}

function listTenantWorkerPids(tenantDir) {
  // Helper only for defensive cleanup on test failure; normal verification inspects HTTP/lock state.
  const lockFile = path.join(tenantDir, 'server-instance.lock');
  if (!fs.existsSync(lockFile)) return null;
  try {
    const parsed = JSON.parse(fs.readFileSync(lockFile, 'utf8'));
    return Number.isInteger(parsed?.pid) ? parsed.pid : null;
  } catch {
    return null;
  }
}

test('standalone gateway argument parser and default worker path align with sibling worker.mjs contract', async () => {
  assert.equal(
    DEFAULT_WORKER_ENTRY_PATH,
    path.resolve(serverNodeRoot, 'src', 'standalone', 'worker.mjs'),
  );
  assert.equal(DEFAULT_STANDALONE_SERVER_URL, 'http://127.0.0.1:0');

  await withTempDir(async (tmpDir) => {
    const dataDir = path.join(tmpDir, 'gw-root');
    const parsedDefaults = parseStandaloneGatewayArgs(['--data-dir', dataDir], {
      env: {},
      platform: 'linux',
    });
    assert.equal(parsedDefaults.mode, 'start');
    assert.equal(parsedDefaults.settings.dataDirectory, path.resolve(dataDir));
    assert.equal(parsedDefaults.settings.serverUrl, 'http://127.0.0.1:0');
    assert.equal(parsedDefaults.workerEntryPath, DEFAULT_WORKER_ENTRY_PATH);

    const parsedEnv = parseStandaloneGatewayArgs(['--worker-entry', testWorkerPath], {
      env: { HARNESSHUB_DATA_DIR: dataDir, HARNESSHUB_SERVER_URL: 'http://localhost:0' },
      platform: 'linux',
    });
    assert.equal(parsedEnv.mode, 'start');
    assert.equal(parsedEnv.settings.dataDirectory, path.resolve(dataDir));
    assert.equal(parsedEnv.settings.serverUrl, 'http://localhost:0');
    assert.equal(parsedEnv.workerEntryPath, path.resolve(testWorkerPath));

    assert.throws(
      () => parseStandaloneGatewayArgs([], { env: {}, platform: 'linux' }),
      (err) => err?.code === 'MISSING_DATA_DIRECTORY',
    );
    assert.throws(
      () => parseStandaloneGatewayArgs(['--data-dir', dataDir, '--unknown-flag'], { env: {}, platform: 'linux' }),
      (err) => err?.code === 'UNSUPPORTED_ARGUMENT' && !String(err?.message).includes('--unknown-flag'),
    );
    assert.throws(
      () => parseStandaloneGatewayArgs(['--data-dir', dataDir, '--lang'], { env: {}, platform: 'linux' }),
      (err) => err?.code === 'MISSING_ARGUMENT_VALUE',
    );
    assert.throws(
      () => parseStandaloneGatewayArgs(['--data-dir', dataDir, '--worker-entry', '   '], { env: {}, platform: 'linux' }),
      (err) => err?.code === 'INVALID_WORKER_ENTRY',
    );

    await assert.rejects(
      () => startStandaloneGateway({ dataDirectory: '' }),
      /explicit isolated dataDirectory/,
    );
    await assert.rejects(
      () => startStandaloneGateway({ dataDirectory: dataDir, workerEntryPath: path.join(tmpDir, 'missing.mjs') }),
      (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_ENTRY_MISSING',
    );
    assert.equal(fs.existsSync(dataDir), false);
  });
});

test('standalone gateway CLI enforces --help, --bootstrap-demo, --tenant-worker, isolated dir, loopback URL, and --stop guards', async () => {
  await withTempDir(async (tmpDir) => {
    const neverCreated = path.join(tmpDir, 'never-created');

    const enHelp = runCliSync(['--lang=en', '--help', '--data-dir', neverCreated]);
    assert.equal(enHelp.status, 0);
    assert.match(enHelp.stdout, /Usage: node src\/standalone\/gateway\.mjs/);
    assert.match(enHelp.stdout, /worker\.mjs/);
    assert.equal(fs.existsSync(neverCreated), false);

    const zhHelp = runCliSync(['--lang', 'zh-CN', '--help']);
    assert.equal(zhHelp.status, 0);
    assert.match(zhHelp.stdout, /用法：node src\/standalone\/gateway\.mjs/);

    const demo = runCliSync(['--lang=en', '--bootstrap-demo', '--data-dir', neverCreated]);
    assert.equal(demo.status, 1);
    assert.match(demo.stderr, /Demo data cannot be initialized/);
    assert.equal(fs.existsSync(neverCreated), false);

    const workerFlag = runCliSync(['--lang=en', '--tenant-worker', '--data-dir', neverCreated]);
    assert.equal(workerFlag.status, 2);
    assert.match(workerFlag.stderr, /worker\.mjs/);
    assert.equal(fs.existsSync(neverCreated), false);

    const missingDataDir = runCliSync(['--lang=en']);
    assert.equal(missingDataDir.status, 2);
    assert.match(missingDataDir.stderr, /\[MISSING_DATA_DIRECTORY\]/);

    const nonLoopback = runCliSync(['--lang=en', '--data-dir', neverCreated, '--urls', 'http://192.168.1.50:5617']);
    assert.equal(nonLoopback.status, 2);
    assert.match(nonLoopback.stderr, /\[NON_LOOPBACK_HTTP_FORBIDDEN\]/);
    assert.equal(nonLoopback.stderr.includes('192.168.1.50'), false);
    assert.equal(fs.existsSync(neverCreated), false);

    if (!isWin) {
      const posixStop = runCliSync(['--lang=en', '--stop', '--data-dir', neverCreated]);
      assert.equal(posixStop.status, 1);
      assert.match(posixStop.stderr, /\[PLATFORM_NOT_SUPPORTED\]/);
      assert.match(posixStop.stderr, /SIGTERM/);
      assert.equal(fs.existsSync(neverCreated), false);
    }

    // Simulated Windows --stop path via runStandaloneGatewayCli
    let capturedStopDir = null;
    const stopOut = { chunks: '', write(s) { this.chunks += s; } };
    const stopErr = { chunks: '', write(s) { this.chunks += s; } };
    const winStopOk = await runStandaloneGatewayCli(['--lang=en', '--stop', '--data-dir', neverCreated], {
      platform: 'win32',
      env: {},
      stdout: stopOut,
      stderr: stopErr,
      requestStop(dir) {
        capturedStopDir = dir;
        return { ok: true, exitCode: 0 };
      },
    });
    assert.equal(winStopOk, 0);
    assert.equal(capturedStopDir, path.resolve(neverCreated));
    assert.match(stopOut.chunks, /Signaled standalone gateway shutdown/);
    assert.equal(stopOut.chunks.includes('never-created'), false);

    const winStopMissing = await runStandaloneGatewayCli(['--lang=en', '--stop', '--data-dir', neverCreated], {
      platform: 'win32',
      env: {},
      stdout: stopOut,
      stderr: stopErr,
      requestStop() {
        return { ok: false, exitCode: 2, code: 'STOP_SIGNAL_NOT_FOUND', message: 'SYNTHETIC_INTERNAL_STOP_MSG' };
      },
    });
    assert.equal(winStopMissing, 2);
    assert.match(stopErr.chunks, /\[STOP_SIGNAL_NOT_FOUND\]/);
    assert.equal(stopErr.chunks.includes('SYNTHETIC_INTERNAL_STOP_MSG'), false);
  });
});

test('standalone gateway CLI redacts synthetic bad arguments, URLs, paths, and raw exception messages from error output', async () => {
  const SYNTHETIC_ARG = '--SYNTHETIC_LEAK_ARG_9417';
  const SYNTHETIC_VAL = 'SYNTHETIC_LEAK_VAL_7352';
  const SYNTHETIC_URL = 'http://synthetic-leak-8812.invalid:5617/secret?k=SYNTHETIC_URL_9911';
  const SYNTHETIC_PATH = 'SYNTHETIC_MISSING_WORKER_PATH_4921.mjs';
  const SYNTHETIC_ERR = 'SYNTHETIC_INTERNAL_ERR_6603';

  await withTempDir(async (tmpDir) => {
    const dataDir = path.join(tmpDir, 'redact-root');

    for (const lang of ['en', 'zh-CN']) {
      const badFlag = runCliSync([`--lang=${lang}`, SYNTHETIC_ARG, SYNTHETIC_VAL]);
      assert.equal(badFlag.status, 2);
      assert.equal(badFlag.stdout, '');
      assert.match(badFlag.stderr, /\[UNSUPPORTED_ARGUMENT\]/);
      assert.equal(badFlag.stderr.includes(SYNTHETIC_ARG), false);
      assert.equal(badFlag.stderr.includes(SYNTHETIC_VAL), false);

      const missingVal = runCliSync([`--lang=${lang}`, '--urls', SYNTHETIC_ARG]);
      assert.equal(missingVal.status, 2);
      assert.equal(missingVal.stdout, '');
      assert.match(missingVal.stderr, /\[MISSING_ARGUMENT_VALUE\]/);
      assert.equal(missingVal.stderr.includes(SYNTHETIC_ARG), false);

      const badUrl = runCliSync([`--lang=${lang}`, '--data-dir', dataDir, '--urls', SYNTHETIC_URL]);
      assert.equal(badUrl.status, 2);
      assert.equal(badUrl.stdout, '');
      assert.match(badUrl.stderr, /\[INVALID_LISTENER_URL\]/);
      assert.equal(badUrl.stderr.includes('synthetic-leak-8812'), false);
      assert.equal(badUrl.stderr.includes('SYNTHETIC_URL_9911'), false);

      const missingWorker = runCliSync([
        `--lang=${lang}`,
        '--data-dir', dataDir,
        '--worker-entry', path.join(tmpDir, SYNTHETIC_PATH),
      ]);
      assert.equal(missingWorker.status, 1);
      assert.equal(missingWorker.stdout, '');
      assert.match(missingWorker.stderr, /\[WORKER_ENTRY_MISSING\]/);
      assert.equal(missingWorker.stderr.includes(SYNTHETIC_PATH), false);
      assert.equal(fs.existsSync(dataDir), false);
    }

    // Startup catch, --stop catch, and runtime stop catch never echo raw error.message
    const startErrOut = { chunks: '', write(s) { this.chunks += s; } };
    const startErr = { chunks: '', write(s) { this.chunks += s; } };
    const startFailCode = await runStandaloneGatewayCli(['--lang=en', '--data-dir', dataDir], {
      env: {},
      stdout: startErrOut,
      stderr: startErr,
      async startGateway() {
        throw new Error(`boom:${SYNTHETIC_ERR}`);
      },
    });
    assert.equal(startFailCode, 1);
    assert.equal(startErrOut.chunks, '');
    assert.match(startErr.chunks, /\[GATEWAY_START_FAILED\]/);
    assert.equal(startErr.chunks.includes(SYNTHETIC_ERR), false);

    const stopCatchErr = { chunks: '', write(s) { this.chunks += s; } };
    const stopFailCode = await runStandaloneGatewayCli(['--lang=zh-CN', '--stop', '--data-dir', dataDir], {
      platform: 'win32',
      env: {},
      stdout: startErrOut,
      stderr: stopCatchErr,
      requestStop() {
        throw new Error(`stop-boom:${SYNTHETIC_ERR}`);
      },
    });
    assert.equal(stopFailCode, 1);
    assert.match(stopCatchErr.chunks, /\[STOP_SIGNAL_FAILED\]/);
    assert.equal(stopCatchErr.chunks.includes(SYNTHETIC_ERR), false);

    const runtimeStopErr = { chunks: '', write(s) { this.chunks += s; } };
    let capturedOnStopError = null;
    const runtimeExitCode = await runStandaloneGatewayCli(['--lang=en', '--data-dir', dataDir], {
      env: {},
      stdout: { chunks: '', write() {} },
      stderr: runtimeStopErr,
      waitForExit: true,
      async startGateway(opts) {
        capturedOnStopError = opts.onStopError;
        let stoppedState = false;
        return {
          url: 'http://127.0.0.1:45678',
          port: 45678,
          dataDirectory: dataDir,
          tokenFile: path.join(dataDir, 'desktop-access-token'),
          workerEntryPath: testWorkerPath,
          gatewayLock: { signal: new AbortController().signal },
          stopSignal: { wasSignaled: () => true },
          isStopped: () => stoppedState,
          async stop() { stoppedState = true; },
          _markStopped() { stoppedState = true; },
        };
      },
      onReady(gw) {
        capturedOnStopError(new TenantRuntimeError(503, 'WORKER_STOP_FAILED', `worker-leak:${SYNTHETIC_ERR}`));
        gw._markStopped();
      },
    });
    assert.equal(runtimeExitCode, 1);
    assert.match(runtimeStopErr.chunks, /\[WORKER_STOP_FAILED\]/);
    assert.equal(runtimeStopErr.chunks.includes(SYNTHETIC_ERR), false);
  });
});

test(
  'repeatable isolated CLI command covers registration, real SQLite worker forwarding, shutdown, lock release, and restart persistence',
  { timeout: 90_000 },
  async () => {
    await withTempDir(async (tmpDir) => {
      const dataDir = path.join(tmpDir, 'gateway-root');
      ensurePrivateDirectory(dataDir);
      const legacySentinelPath = path.join(dataDir, 'harnesshub.db');
      fs.writeFileSync(legacySentinelPath, LEGACY_SENTINEL);

      const trackedPids = new Set();
      let gw1 = null;
      let gw2 = null;

      try {
        // 1. Launch #1 via repeatable isolated CLI command
        gw1 = await spawnGatewayCli([
          '--data-dir', dataDir,
          '--urls', 'http://127.0.0.1:0',
          '--worker-entry', testWorkerPath,
        ]);

        assert.equal(gw1.bootInfo.status, 'ready');
        assert.equal(gw1.bootInfo.mode, 'tenant_gateway');
        assert.equal(gw1.bootInfo.data_directory, path.resolve(dataDir));
        assert.equal(gw1.bootInfo.worker_entry_path, path.resolve(testWorkerPath));
        assert.ok(gw1.bootInfo.port > 0);
        assert.equal(gw1.bootInfo.url, `http://127.0.0.1:${gw1.bootInfo.port}`);

        const live = await httpRequest(gw1.bootInfo.url, '/health/live');
        assert.equal(live.status, 200);
        assert.deepEqual(live.json, { status: 'alive', mode: 'tenant_gateway' });

        const ready = await httpRequest(gw1.bootInfo.url, '/health/ready');
        assert.equal(ready.status, 200);
        assert.deepEqual(ready.json, { status: 'ready', mode: 'tenant_gateway', database: 'not_applicable' });
        assert.deepEqual(fs.readFileSync(legacySentinelPath), LEGACY_SENTINEL);

        // Concurrent launch against the same dataDir MUST fail with INSTANCE_LOCKED
        const dup = runCliSync([
          '--data-dir', dataDir,
          '--urls', 'http://127.0.0.1:0',
          '--worker-entry', testWorkerPath,
        ]);
        assert.equal(dup.status, 1);
        assert.match(dup.stderr, /INSTANCE_LOCKED/);

        // 2. Enrollment (bootstrap + enroll two tenants)
        const rootToken = fs.readFileSync(gw1.bootInfo.token_file, 'utf8').trim();
        assert.ok(rootToken.length >= 64);

        const bootstrap = await httpRequest(gw1.bootInfo.url, '/desktop/v1/tenants/bootstrap', { token: rootToken });
        assert.equal(bootstrap.status, 200);
        assert.deepEqual(bootstrap.json, { valid: true, mode: 'tenant_gateway' });

        const clientA = crypto.randomUUID();
        const clientB = crypto.randomUUID();
        const keyA = crypto.randomBytes(24).toString('hex');
        const keyB = crypto.randomBytes(24).toString('hex');

        const enrollA = await httpRequest(gw1.bootInfo.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          clientId: clientA,
          body: { client_id: clientA, client_name: 'Standalone Tenant A', enrollment_key: keyA },
        });
        assert.equal(enrollA.status, 200);
        const tenantA = enrollA.json;
        assert.ok(tenantA.access_token.startsWith('hht.'));

        const enrollB = await httpRequest(gw1.bootInfo.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          clientId: clientB,
          body: { client_id: clientB, client_name: 'Standalone Tenant B', enrollment_key: keyB },
        });
        assert.equal(enrollB.status, 200);
        const tenantB = enrollB.json;
        assert.notEqual(tenantA.tenant_id, tenantB.tenant_id);

        const tenantADir = path.join(dataDir, 'tenants', tenantA.tenant_id.replaceAll('-', ''));
        const tenantBDir = path.join(dataDir, 'tenants', tenantB.tenant_id.replaceAll('-', ''));
        assert.equal(fs.existsSync(path.join(tenantADir, 'harnesshub.db')), false);
        assert.equal(fs.existsSync(path.join(tenantBDir, 'harnesshub.db')), false);

        // Unauthorized desktop requests fail closed before starting workers
        assert.equal((await httpRequest(gw1.bootInfo.url, '/desktop/v1/connection', { token: rootToken, clientId: clientA })).status, 401);
        assert.equal((await httpRequest(gw1.bootInfo.url, '/desktop/v1/connection', { token: tenantA.access_token, clientId: clientB })).status, 401);

        // 3. Forwarding: /desktop/v1/connection + session + RPC queries
        const connA = await httpRequest(gw1.bootInfo.url, '/desktop/v1/connection', {
          token: tenantA.access_token,
          clientId: clientA,
        });
        assert.equal(connA.status, 200);
        assert.equal(connA.json.tenant_id, tenantA.tenant_id);
        assert.equal(connA.json.meta.entries.http, true);
        const hubIdA = connA.json.meta.hub_instance_id;
        assert.ok(hubIdA);

        const connB = await httpRequest(gw1.bootInfo.url, '/desktop/v1/connection', {
          token: tenantB.access_token,
          clientId: clientB,
        });
        assert.equal(connB.status, 200);
        assert.equal(connB.json.tenant_id, tenantB.tenant_id);
        const hubIdB = connB.json.meta.hub_instance_id;
        assert.ok(hubIdB);
        assert.notEqual(hubIdA, hubIdB);

        const workerPidA1 = listTenantWorkerPids(tenantADir);
        const workerPidB1 = listTenantWorkerPids(tenantBDir);
        if (workerPidA1) trackedPids.add(workerPidA1);
        if (workerPidB1) trackedPids.add(workerPidB1);
        if (!isWin) {
          assert.ok(isPidAlive(workerPidA1));
          assert.ok(isPidAlive(workerPidB1));
          assert.notEqual(workerPidA1, workerPidB1);
        }
        await assert.rejects(
          () => acquireInstanceLock(tenantADir, { role: 'tenant-worker', acquireTimeoutMs: 250 }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
        );
        await assert.rejects(
          () => acquireInstanceLock(tenantBDir, { role: 'tenant-worker', acquireTimeoutMs: 250 }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
        );

        const sessionA = crypto.randomUUID();
        const renewA = await httpRequest(gw1.bootInfo.url, '/desktop/v1/session/renew', {
          method: 'POST',
          token: tenantA.access_token,
          clientId: clientA,
          sessionId: sessionA,
        });
        assert.equal(renewA.status, 200);
        assert.deepEqual(renewA.json, {});

        const emptyProjectsA = await httpRequest(gw1.bootInfo.url, '/desktop/v1/rpc/queries', {
          method: 'POST',
          token: tenantA.access_token,
          clientId: clientA,
          sessionId: sessionA,
          body: { method: 'GetProjectsAsync(System.Boolean)', arguments: [true] },
        });
        assert.equal(emptyProjectsA.status, 200);
        assert.deepEqual(emptyProjectsA.json, { projects: [] });

        const releaseA = await httpRequest(gw1.bootInfo.url, '/desktop/v1/session', {
          method: 'DELETE',
          token: tenantA.access_token,
          clientId: clientA,
          sessionId: sessionA,
        });
        assert.equal(releaseA.status, 200);

        // 4. Clean shutdown & release root lock
        const stop1 = await gw1.stopAndWait();
        assert.equal(stop1.code, 0, `gateway #1 stderr: ${gw1.getBoundedStderr()}`);
        if (!isWin) {
          assert.equal(isPidAlive(workerPidA1), false);
          assert.equal(isPidAlive(workerPidB1), false);
        }
        await assert.rejects(() => httpRequest(gw1.bootInfo.url, '/health/ready'));
        assert.deepEqual(fs.readFileSync(legacySentinelPath), LEGACY_SENTINEL);

        // Root lock and tenant worker locks MUST be released so acquiring them succeeds immediately
        const relock = await acquireInstanceLock(dataDir, { role: 'gateway' });
        await relock.release();
        const relockTenantA = await acquireInstanceLock(tenantADir, { role: 'tenant-worker' });
        await relockTenantA.release();
        const relockTenantB = await acquireInstanceLock(tenantBDir, { role: 'tenant-worker' });
        await relockTenantB.release();

        // 5. Seed distinct synthetic SQLite data in Tenant A & Tenant B while stopped
        const seedTenant = async (tenantDir, tenantId, teamName, projectName) => {
          const storage = new WorkerStorageRuntime({ dataDir: tenantDir, tenantId });
          await storage.start();
          try {
            await storage.withWrite((db) => {
              const teamId = crypto.randomUUID();
              const projectId = crypto.randomUUID();
              const nowIso = '2026-03-01T12:00:00.000Z';
              db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(teamId, teamName, nowIso);
              db.prepare(
                'INSERT INTO projects (id, team_id, name, conversation_kind, execution_approval, review_policy, dispatch_paused, version, created_at) '
                + 'VALUES (?, ?, ?, ?, ?, ?, 0, 1, ?)',
              ).run(projectId, teamId, projectName, 'group', 'not_required', 'flexible', nowIso);
            });
          } finally {
            await storage.close();
          }
        };
        await seedTenant(tenantADir, tenantA.tenant_id, 'Alpha Team', 'Alpha SQLite Project');
        await seedTenant(tenantBDir, tenantB.tenant_id, 'Beta Team', 'Beta SQLite Project');

        // 6. Repeat isolated CLI startup against same dataDir (omitting --urls -> default dynamic loopback)
        gw2 = await spawnGatewayCli([
          '--data-dir', dataDir,
          '--worker-entry', testWorkerPath,
        ]);
        assert.equal(gw2.bootInfo.status, 'ready');
        assert.ok(gw2.bootInfo.port > 0);
        assert.equal(fs.readFileSync(gw2.bootInfo.token_file, 'utf8').trim(), rootToken);

        // Idempotent re-enrollment preserves identity + token across restart
        const reEnrollA = await httpRequest(gw2.bootInfo.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          clientId: clientA,
          body: { client_id: clientA, client_name: 'Standalone Tenant A', enrollment_key: keyA },
        });
        assert.equal(reEnrollA.status, 200);
        assert.deepEqual(reEnrollA.json, tenantA);

        // Restored workers preserve hub_instance_id and return each tenant's isolated SQLite rows
        const connA2 = await httpRequest(gw2.bootInfo.url, '/desktop/v1/connection', {
          token: tenantA.access_token,
          clientId: clientA,
        });
        const connB2 = await httpRequest(gw2.bootInfo.url, '/desktop/v1/connection', {
          token: tenantB.access_token,
          clientId: clientB,
        });
        assert.equal(connA2.status, 200);
        assert.equal(connB2.status, 200);
        assert.equal(connA2.json.meta.hub_instance_id, hubIdA);
        assert.equal(connB2.json.meta.hub_instance_id, hubIdB);

        const workerPidA2 = listTenantWorkerPids(tenantADir);
        const workerPidB2 = listTenantWorkerPids(tenantBDir);
        if (workerPidA2) trackedPids.add(workerPidA2);
        if (workerPidB2) trackedPids.add(workerPidB2);

        const projectsA2 = await httpRequest(gw2.bootInfo.url, '/desktop/v1/rpc/queries', {
          method: 'POST',
          token: tenantA.access_token,
          clientId: clientA,
          body: { method: 'GetProjectsAsync(System.Boolean)', arguments: [true] },
        });
        const projectsB2 = await httpRequest(gw2.bootInfo.url, '/desktop/v1/rpc/queries', {
          method: 'POST',
          token: tenantB.access_token,
          clientId: clientB,
          body: { method: 'GetProjectsAsync(System.Boolean)', arguments: [true] },
        });
        assert.equal(projectsA2.status, 200);
        assert.equal(projectsB2.status, 200);
        assert.deepEqual(projectsA2.json.projects.map((p) => p.name), ['Alpha SQLite Project']);
        assert.deepEqual(projectsB2.json.projects.map((p) => p.name), ['Beta SQLite Project']);

        const teamsA2 = await httpRequest(gw2.bootInfo.url, '/desktop/v1/rpc/admin', {
          method: 'POST',
          token: tenantA.access_token,
          clientId: clientA,
          body: { method: 'GetTeamsAsync()', arguments: [] },
        });
        const teamsB2 = await httpRequest(gw2.bootInfo.url, '/desktop/v1/rpc/admin', {
          method: 'POST',
          token: tenantB.access_token,
          clientId: clientB,
          body: { method: 'GetTeamsAsync()', arguments: [] },
        });
        assert.equal(teamsA2.status, 200);
        assert.equal(teamsB2.status, 200);
        assert.deepEqual(teamsA2.json.teams.map((t) => t.name), ['Alpha Team']);
        assert.deepEqual(teamsB2.json.teams.map((t) => t.name), ['Beta Team']);

        const stop2 = await gw2.stopAndWait();
        assert.equal(stop2.code, 0, `gateway #2 stderr: ${gw2.getBoundedStderr()}`);
        if (!isWin) {
          assert.equal(isPidAlive(workerPidA2), false);
          assert.equal(isPidAlive(workerPidB2), false);
        }

        const relock2 = await acquireInstanceLock(dataDir, { role: 'gateway' });
        await relock2.release();
        const relock2A = await acquireInstanceLock(tenantADir, { role: 'tenant-worker' });
        await relock2A.release();
        const relock2B = await acquireInstanceLock(tenantBDir, { role: 'tenant-worker' });
        await relock2B.release();
        assert.deepEqual(fs.readFileSync(legacySentinelPath), LEGACY_SENTINEL);
      } finally {
        await gw1?.forceCleanup();
        await gw2?.forceCleanup();
        for (const pid of trackedPids) {
          if (isPidAlive(pid)) {
            try {
              process.kill(pid, 'SIGKILL');
            } catch {}
          }
        }
      }
    });
  },
);

test(
  'default worker.mjs resolution either fails closed cleanly pre-merge or boots end-to-end post-merge',
  { timeout: 60_000 },
  async () => {
    await withTempDir(async (tmpDir) => {
      const dataDir = path.join(tmpDir, 'default-worker-root');

      if (!fs.existsSync(DEFAULT_WORKER_ENTRY_PATH)) {
        const res = runCliSync(['--lang=en', '--data-dir', dataDir, '--urls', 'http://127.0.0.1:0']);
        assert.equal(res.status, 1);
        assert.match(res.stderr, /WORKER_ENTRY_MISSING/);
        assert.equal(fs.existsSync(dataDir), false);
        return;
      }

      const gw = await spawnGatewayCli(['--data-dir', dataDir, '--urls', 'http://127.0.0.1:0']);
      try {
        assert.equal(gw.bootInfo.worker_entry_path, DEFAULT_WORKER_ENTRY_PATH);
        const rootToken = fs.readFileSync(gw.bootInfo.token_file, 'utf8').trim();
        const clientId = crypto.randomUUID();
        const enrolled = await httpRequest(gw.bootInfo.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          clientId,
          body: { client_id: clientId, client_name: 'Merged Default Worker', enrollment_key: crypto.randomBytes(24).toString('hex') },
        });
        assert.equal(enrolled.status, 200);

        const conn = await httpRequest(gw.bootInfo.url, '/desktop/v1/connection', {
          token: enrolled.json.access_token,
          clientId,
        });
        assert.equal(conn.status, 200);
        assert.equal(conn.json.tenant_id, enrolled.json.tenant_id);

        const projects = await httpRequest(gw.bootInfo.url, '/desktop/v1/rpc/queries', {
          method: 'POST',
          token: enrolled.json.access_token,
          clientId,
          body: { method: 'GetProjectsAsync(System.Boolean)', arguments: [true] },
        });
        assert.equal(projects.status, 200);
        assert.ok(Array.isArray(projects.json.projects));

        const stopRes = await gw.stopAndWait();
        assert.equal(stopRes.code, 0);
        const relock = await acquireInstanceLock(dataDir, { role: 'gateway' });
        await relock.release();
      } finally {
        await gw.forceCleanup();
      }
    });
  },
);

test('standalone gateway handles simulated Windows stopSignal and unexpected root lock loss cleanly', async () => {
  await withTempDir(async (tmpDir) => {
    // 1. Simulated win32 stop signal via startStandaloneGateway
    const winDir = path.join(tmpDir, 'win-sim-standalone');
    class MockPsStopChild extends EventEmitter {
      constructor() {
        super();
        this.pid = 61234;
        this.exitCode = null;
        this.signalCode = null;
        this.stdout = new PassThrough();
        this.stderr = new PassThrough();
        this.stdin = {
          destroyed: false,
          end: () => {
            this.stdin.destroyed = true;
            this.exitCode = 0;
            this.emit('exit', 0, null);
            this.emit('close', 0, null);
          },
        };
      }
    }
    const mockPs = new MockPsStopChild();
    const gw = await startStandaloneGateway({
      dataDirectory: winDir,
      workerEntryPath: testWorkerPath,
      stopSignal: {
        platform: 'win32',
        dataDirectory: winDir,
        windowsOptions: {
          spawner: () => {
            queueMicrotask(() => mockPs.stdout.write('READY\r\n'));
            return mockPs;
          },
        },
      },
    });
    try {
      const rootToken = fs.readFileSync(gw.tokenFile, 'utf8').trim();
      const clientId = crypto.randomUUID();
      const enrolled = await httpRequest(gw.url, '/desktop/v1/tenants/enroll', {
        method: 'POST',
        token: rootToken,
        body: { client_id: clientId, client_name: 'WinSimStandalone', enrollment_key: crypto.randomBytes(24).toString('hex') },
      });
      assert.equal(enrolled.status, 200);
      const conn = await httpRequest(gw.url, '/desktop/v1/connection', {
        token: enrolled.json.access_token,
        clientId,
      });
      assert.equal(conn.status, 200);
      const worker = gw.workers.peekWorker(enrolled.json.tenant_id);
      assert.ok(worker);

      mockPs.stdout.write('SIGNALED\r\n');
      const deadline = Date.now() + 8_000;
      while (!gw.isStopped() && Date.now() < deadline) {
        await new Promise((r) => setTimeout(r, 25));
      }
      assert.equal(gw.isStopped(), true);
      assert.equal(worker.hasExited(), true);
      assert.equal(gw.gatewayLock.isHeld(), false);
      const relock = await acquireInstanceLock(winDir, { role: 'gateway' });
      await relock.release();
    } finally {
      await gw.stop().catch(() => {});
    }

    // 2. Unexpected root lock loss inside runStandaloneGatewayCli exits with code 1 and stops workers
    if (!isWin) {
      const lockLossDir = path.join(tmpDir, 'lockloss-cli');
      let capturedGateway = null;
      const out = { chunks: '', write(s) { this.chunks += s; } };
      const err = { chunks: '', write(s) { this.chunks += s; } };
      const sigSource = new EventEmitter();

      const cliPromise = runStandaloneGatewayCli(
        ['--data-dir', lockLossDir, '--urls', 'http://127.0.0.1:0', '--worker-entry', testWorkerPath],
        {
          env: {},
          stdout: out,
          stderr: err,
          stopSignal: { enabled: true, dataDirectory: lockLossDir, processObj: sigSource },
          async onReady(readyGw) {
            capturedGateway = readyGw;
            try {
              const rootToken = fs.readFileSync(readyGw.tokenFile, 'utf8').trim();
              const clientId = crypto.randomUUID();
              const enrolled = await httpRequest(readyGw.url, '/desktop/v1/tenants/enroll', {
                method: 'POST',
                token: rootToken,
                body: { client_id: clientId, client_name: 'LockLossCli', enrollment_key: crypto.randomBytes(24).toString('hex') },
              });
              assert.equal(enrolled.status, 200);
              const conn = await httpRequest(readyGw.url, '/desktop/v1/connection', {
                token: enrolled.json.access_token,
                clientId,
              });
              assert.equal(conn.status, 200);
              process.kill(readyGw.gatewayLock.holderPid, 'SIGKILL');
            } catch (testErr) {
              err.chunks += `hook error (${testErr?.code ?? testErr?.name ?? 'Error'})\n`;
              await readyGw.stop().catch(() => {});
            }
          },
        },
      );

      const exitCode = await cliPromise;
      assert.equal(exitCode, 1, `unexpected lock loss should exit 1 (stderr=${sanitizeBoundedFailureText(err.chunks)})`);
      assert.equal(capturedGateway.isStopped(), true);
      const relock = await acquireInstanceLock(lockLossDir, { role: 'gateway' });
      await relock.release();
    }
  });
});
