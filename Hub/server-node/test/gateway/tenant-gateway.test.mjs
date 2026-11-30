import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import crypto from 'node:crypto';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import http from 'node:http';
import https from 'node:https';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { startTenantGateway } from '../../src/gateway/index.mjs';
import { DESKTOP_PROTOCOL } from '../../src/contracts/constants.mjs';
import {
  TenantRuntimeError,
  acquireInstanceLock,
  requestServerStop,
} from '../../src/tenant/index.mjs';

const workerEntryPath = fileURLToPath(new URL('./synthetic-gateway-worker.mjs', import.meta.url));
const gatewayRunnerPath = fileURLToPath(new URL('./synthetic-gateway-runner.mjs', import.meta.url));
const isWin = process.platform === 'win32';
const START_READY_TIMEOUT_MS = isWin ? 12_000 : 8_000;
const STOP_GRACEFUL_MS = isWin ? 4_000 : 2_500;
const STOP_KILL_MS = isWin ? 2_000 : 1_000;
const LEGACY_SENTINEL = Buffer.from('SYNTHETIC_LEGACY_DATABASE_DO_NOT_OPEN_OR_MIGRATE_GATEWAY_S23\n');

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
  const rawBody = options.rawBody !== undefined
    ? options.rawBody
    : (options.body !== undefined ? JSON.stringify(options.body) : null);
  if (rawBody !== null && headers['Content-Type'] === undefined && headers['content-type'] === undefined) {
    headers['Content-Type'] = 'application/json';
  }

  return new Promise((resolve, reject) => {
    const client = target.protocol === 'https:' ? https : http;
    const req = client.request(
      target,
      {
        method: options.method ?? 'GET',
        headers,
        ...(target.protocol === 'https:' && options.allowSelfSigned ? { rejectUnauthorized: false } : {}),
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

function sendRawUpgrade(port, reqPath, headers = {}) {
  return new Promise((resolve, reject) => {
    const sock = net.connect({ host: '127.0.0.1', port }, () => {
      const headerLines = Object.entries({
        Host: `127.0.0.1:${port}`,
        Connection: 'Upgrade',
        Upgrade: 'websocket',
        'Sec-WebSocket-Key': crypto.randomBytes(16).toString('base64'),
        'Sec-WebSocket-Version': '13',
        ...headers,
      }).map(([k, v]) => `${k}: ${v}`);
      sock.write(`GET ${reqPath} HTTP/1.1\r\n${headerLines.join('\r\n')}\r\n\r\n`);
    });
    const chunks = [];
    sock.setTimeout(3000, () => {
      sock.destroy();
      reject(new Error('Timed out waiting for upgrade rejection'));
    });
    sock.on('data', (chunk) => chunks.push(chunk));
    sock.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
    sock.on('close', () => resolve(Buffer.concat(chunks).toString('utf8')));
    sock.on('error', reject);
  });
}

function isPidAlive(pid) {
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return err?.code !== 'ESRCH';
  }
}

async function withTempDir(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-gw-test-'));
  try {
    return await fn(dir);
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

test(
  'S2.3 root gateway isolates health, bootstrap, enrollment, worker forwarding, security boundaries, and restarts cleanly',
  async () => {
    await withTempDir(async (rootTmp) => {
      const dataDir = path.join(rootTmp, 'gateway-state');
      fs.mkdirSync(dataDir, { recursive: true, mode: 0o700 });
      const legacySentinelPath = path.join(dataDir, 'harnesshub.db');
      fs.writeFileSync(legacySentinelPath, LEGACY_SENTINEL);

      const gatewayOpts = {
        dataDirectory: dataDir,
        serverUrl: 'http://127.0.0.1:0',
        workerEntryPath,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: STOP_GRACEFUL_MS,
        finalKillMs: STOP_KILL_MS,
        stopSignal: false,
      };

      const gateway = await startTenantGateway(gatewayOpts);
      const observedWorkers = [];

      try {
        // 1. Health, private perms, untouched legacy sentinel, and duplicate-lock rejection
        const live = await httpRequest(gateway.url, '/health/live');
        assert.equal(live.status, 200);
        assert.deepEqual(live.json, { status: 'alive', mode: 'tenant_gateway' });
        assert.equal(live.headers['cache-control'], 'no-store');

        const ready = await httpRequest(gateway.url, '/health/ready');
        assert.equal(ready.status, 200);
        assert.deepEqual(ready.json, { status: 'ready', mode: 'tenant_gateway', database: 'not_applicable' });

        if (!isWin) {
          assert.equal(fs.statSync(dataDir).mode & 0o777, 0o700);
          assert.equal(fs.statSync(gateway.tokenFile).mode & 0o777, 0o600);
        }

        const rootToken = fs.readFileSync(gateway.tokenFile, 'utf8').trim();
        assert.ok(rootToken.length >= 64);
        assert.deepEqual(fs.readFileSync(legacySentinelPath), LEGACY_SENTINEL);
        assert.equal(gateway.workers.activeStartupCount, 0);

        await assert.rejects(
          () => startTenantGateway({ ...gatewayOpts, gatewayLockTimeoutMs: 500 }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
        );

        // 2. Host/Origin & public meta (honestly reports unimplemented capabilities)
        const badOrigin = await httpRequest(gateway.url, '/health/live', {
          headers: { Origin: 'https://evil.example', 'Accept-Language': 'zh-CN' },
        });
        assert.equal(badOrigin.status, 403);
        assert.equal(badOrigin.json.error.code, 'FORBIDDEN');
        assert.equal(badOrigin.json.error.message, '不允许该请求的 Host 或浏览器 Origin。');

        const badHost = await httpRequest(gateway.url, '/health/live', {
          headers: { Host: 'evil.example:5617' },
        });
        assert.equal(badHost.status, 403);

        const publicMeta = await httpRequest(gateway.url, '/api/v1/meta', {
          headers: { [DESKTOP_PROTOCOL.headers.updates]: '1' },
        });
        assert.equal(publicMeta.status, 200);
        assert.equal(publicMeta.json.data.hub_instance_id, null);
        assert.equal(publicMeta.json.data.entries.http, false);
        assert.equal(publicMeta.json.data.entries.mcp, false);
        assert.equal(publicMeta.json.data.entries.a2a, false);
        assert.equal(publicMeta.json.data.entries.event_stream, false);
        assert.equal(publicMeta.json.data.entries.delegation_retired, true);
        assert.equal(Object.hasOwn(publicMeta.json.data.entries, 'updates'), false);

        // 3. Deferred update & Connector/MCP routes fail honestly (no fake 200, zero workers spawned)
        for (const updatePath of [
          '/updates/latest.json',
          '/updates/portable/latest.json',
          '/updates/packages/HarnessHub-Setup.exe',
        ]) {
          const upd = await httpRequest(gateway.url, updatePath);
          assert.equal(upd.status, 501);
          assert.equal(upd.json.error.code, 'NOT_IMPLEMENTED');
        }

        const missingConnAuth = await httpRequest(gateway.url, '/api/v1/projects', { token: null });
        assert.equal(missingConnAuth.status, 401);
        const rootConnAuth = await httpRequest(gateway.url, '/api/v1/projects', { token: rootToken });
        assert.equal(rootConnAuth.status, 401);
        const unimplConn = await httpRequest(gateway.url, '/api/v1/projects', {
          token: `hhc.${crypto.randomUUID().replaceAll('-', '')}.${crypto.randomBytes(32).toString('hex')}`,
        });
        assert.equal(unimplConn.status, 501);
        assert.equal(unimplConn.json.error.code, 'NOT_IMPLEMENTED');
        assert.equal((await httpRequest(gateway.url, '/mcp', { token: null })).status, 401);
        assert.equal((await httpRequest(gateway.url, '/mcp', { token: 'opaque-connector-secret' })).status, 501);
        assert.equal((await httpRequest(gateway.url, '/does-not-exist')).status, 404);
        assert.equal((await httpRequest(gateway.url, '/health/ready', { method: 'POST' })).status, 404);

        // 4. Bootstrap & Enrollment contract validation and isolation
        assert.equal((await httpRequest(gateway.url, '/desktop/v1/tenants/bootstrap')).status, 401);
        assert.equal((await httpRequest(gateway.url, '/desktop/v1/tenants/bootstrap', { token: 'wrong-token' })).status, 401);
        assert.equal(
          (await httpRequest(gateway.url, '/desktop/v1/tenants/bootstrap', { token: rootToken, version: '2' })).status,
          409,
        );
        const bootstrapOk = await httpRequest(gateway.url, '/desktop/v1/tenants/bootstrap', { token: rootToken });
        assert.equal(bootstrapOk.status, 200);
        assert.deepEqual(bootstrapOk.json, { valid: true, mode: 'tenant_gateway' });

        const clientA = crypto.randomUUID();
        const clientB = crypto.randomUUID();
        const keyA = crypto.randomBytes(24).toString('hex');
        const keyB = crypto.randomBytes(24).toString('hex');

        // Over 4 KiB -> 413
        const tooBigEnroll = await httpRequest(gateway.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          rawBody: JSON.stringify({ client_id: clientA, client_name: 'x'.repeat(4200), enrollment_key: keyA }),
        });
        assert.equal(tooBigEnroll.status, 413);

        // Duplicate key / unknown field -> 422
        const dupEnroll = await httpRequest(gateway.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          rawBody: `{"client_id":"${clientA}","client_id":"${clientA}","client_name":"A","enrollment_key":"${keyA}"}`,
        });
        assert.equal(dupEnroll.status, 422);

        const unknownFieldEnroll = await httpRequest(gateway.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          body: { client_id: clientA, client_name: 'A', enrollment_key: keyA, extra: 1 },
        });
        assert.equal(unknownFieldEnroll.status, 422);

        // Mismatched X-HarnessHub-Client-Id header -> 403
        const mismatchHeader = await httpRequest(gateway.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          clientId: clientB,
          body: { client_id: clientA, client_name: 'A', enrollment_key: keyA },
        });
        assert.equal(mismatchHeader.status, 403);

        // Enroll Device A (without optional header) & Device B (with matching header)
        const enrollA = await httpRequest(gateway.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          body: { client_id: clientA, client_name: 'Device A', enrollment_key: keyA },
        });
        assert.equal(enrollA.status, 200);
        const tenantA = enrollA.json;
        assert.equal(tenantA.client_id, clientA);
        assert.ok(tenantA.access_token.startsWith('hht.'));

        // Idempotent re-enroll
        const repeatA = await httpRequest(gateway.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          clientId: clientA,
          body: { client_id: clientA, client_name: 'Device A', enrollment_key: keyA },
        });
        assert.equal(repeatA.status, 200);
        assert.deepEqual(repeatA.json, tenantA);

        // Wrong proof must not leak access_token
        const badProof = await httpRequest(gateway.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          clientId: clientA,
          body: { client_id: clientA, client_name: 'Device A', enrollment_key: 'wrong-key-'.padEnd(40, '0') },
        });
        assert.equal(badProof.status, 403);
        assert.equal(badProof.text.includes('access_token'), false);

        const enrollB = await httpRequest(gateway.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          clientId: clientB,
          body: { client_id: clientB, client_name: 'Device B', enrollment_key: keyB },
        });
        assert.equal(enrollB.status, 200);
        const tenantB = enrollB.json;
        assert.notEqual(tenantA.tenant_id, tenantB.tenant_id);
        assert.notEqual(tenantA.access_token, tenantB.access_token);

        // Lazy startup invariant: zero workers started until desktop traffic arrives!
        assert.equal(gateway.workers.peekWorker(tenantA.tenant_id), null);
        assert.equal(gateway.workers.peekWorker(tenantB.tenant_id), null);

        // 5. Desktop authentication rejects wrong tokens, root token, forged prefix, wrong client_id without launching workers
        for (const badReq of [
          { token: null, clientId: clientA },
          { token: rootToken, clientId: clientA },
          { token: `hhc.${tenantA.tenant_id.replaceAll('-', '')}.${crypto.randomBytes(32).toString('hex')}`, clientId: clientA },
          { token: tenantA.access_token, clientId: null },
          { token: tenantA.access_token, clientId: clientB },
          { token: `hht.${tenantB.tenant_id.replaceAll('-', '')}.${tenantA.access_token.split('.')[2]}`, clientId: clientB },
        ]) {
          const denied = await httpRequest(gateway.url, '/desktop/v1/connection', badReq);
          assert.equal(denied.status, 401);
        }
        assert.equal((await httpRequest(gateway.url, '/api/v1/projects', { token: tenantA.access_token, clientId: clientA })).status, 401);
        assert.equal(gateway.workers.peekWorker(tenantA.tenant_id), null);
        assert.equal(gateway.workers.peekWorker(tenantB.tenant_id), null);

        // 6. Probing /desktop/v1/connection starts two isolated SQLite workers & returns distinct hub_instance_id
        const probeA = await httpRequest(gateway.url, '/desktop/v1/connection', {
          token: tenantA.access_token,
          clientId: clientA,
        });
        assert.equal(probeA.status, 200);
        assert.equal(probeA.json.tenant_id, tenantA.tenant_id);
        const hubIdA = probeA.json.meta.hub_instance_id;
        assert.ok(hubIdA);

        const probeB = await httpRequest(gateway.url, '/desktop/v1/connection', {
          token: tenantB.access_token,
          clientId: clientB,
        });
        assert.equal(probeB.status, 200);
        assert.equal(probeB.json.tenant_id, tenantB.tenant_id);
        const hubIdB = probeB.json.meta.hub_instance_id;
        assert.ok(hubIdB);
        assert.notEqual(hubIdA, hubIdB);

        const workerA = gateway.workers.peekWorker(tenantA.tenant_id);
        const workerB = gateway.workers.peekWorker(tenantB.tenant_id);
        assert.ok(workerA && workerB && workerA.pid !== workerB.pid);
        observedWorkers.push(workerA.pid, workerB.pid);

        // Direct loopback worker bypass MUST reject requests missing internal key or matching Client-Id
        const bypassNoKey = await httpRequest(workerA.address, '/desktop/v1/connection', {
          allowSelfSigned: true,
          token: tenantA.access_token,
          clientId: clientA,
        });
        assert.equal(bypassNoKey.status, 401);
        const bypassWrongClient = await httpRequest(workerA.address, '/desktop/v1/connection', {
          allowSelfSigned: true,
          headers: { 'X-HarnessHub-Worker-Key': workerA.internalKey },
          clientId: clientB,
        });
        assert.equal(bypassWrongClient.status, 401);

        // Authenticated SQLite canary write/read isolation across workers
        assert.equal(
          (await httpRequest(gateway.url, '/desktop/v1/_test/canary', {
            method: 'POST',
            token: tenantA.access_token,
            clientId: clientA,
            body: { name: 'CANARY_TENANT_A_ROW' },
          })).status,
          200,
        );
        assert.equal(
          (await httpRequest(gateway.url, '/desktop/v1/_test/canary', {
            method: 'POST',
            token: tenantB.access_token,
            clientId: clientB,
            body: { name: 'CANARY_TENANT_B_ROW' },
          })).status,
          200,
        );

        const readA = await httpRequest(gateway.url, '/desktop/v1/_test/canary', {
          token: tenantA.access_token,
          clientId: clientA,
        });
        const readB = await httpRequest(gateway.url, '/desktop/v1/_test/canary', {
          token: tenantB.access_token,
          clientId: clientB,
        });
        assert.deepEqual(readA.json.names, ['CANARY_TENANT_A_ROW']);
        assert.deepEqual(readB.json.names, ['CANARY_TENANT_B_ROW']);
        assert.notEqual(readA.json.pid, readB.json.pid);

        // Proxy strips spoofed worker key & hop-by-hop headers, injects real key, and preserves upstream 404
        const echoRes = await httpRequest(gateway.url, '/desktop/v1/_test/echo?foo=bar', {
          method: 'POST',
          token: tenantA.access_token,
          clientId: clientA,
          headers: {
            'X-HarnessHub-Worker-Key': 'attacker-forged-key',
            'X-Forwarded-For': '203.0.113.10',
            Forwarded: 'for=203.0.113.10',
            Connection: 'X-Custom-Client-Hop',
            'X-Custom-Client-Hop': 'should-not-arrive',
          },
          body: { hello: 'gateway-proxy' },
        });
        assert.equal(echoRes.status, 200);
        assert.equal(echoRes.headers['x-upstream-custom'], 'preserved');
        assert.equal(echoRes.headers['x-upstream-hop-secret'], undefined);
        assert.equal(echoRes.json.url, '/desktop/v1/_test/echo?foo=bar');
        assert.equal(echoRes.json.headers['x-forwarded-for'], undefined);
        assert.equal(echoRes.json.headers.forwarded, undefined);
        assert.equal(echoRes.json.headers['x-custom-client-hop'], undefined);
        assert.deepEqual(JSON.parse(echoRes.json.body), { hello: 'gateway-proxy' });
        const expectedWorkerKeyHash = crypto.createHash('sha256').update(workerA.internalKey, 'utf8').digest('hex');
        assert.equal(echoRes.json.worker_key_sha256, expectedWorkerKeyHash);

        const missingWorkerRoute = await httpRequest(gateway.url, '/desktop/v1/rpc/unknown', {
          method: 'POST',
          token: tenantA.access_token,
          clientId: clientA,
          body: {},
        });
        assert.equal(missingWorkerRoute.status, 404);

        // WebSocket upgrade refuses unauthenticated cleanly and returns 501 for valid desktop caller
        const unauthWs = await sendRawUpgrade(gateway.port, '/desktop/v1/stream');
        assert.match(unauthWs, /^HTTP\/1\.1 401 Unauthorized/);
        const deferredWs = await sendRawUpgrade(gateway.port, '/desktop/v1/stream', {
          Authorization: `Bearer ${tenantA.access_token}`,
          [DESKTOP_PROTOCOL.headers.version]: '1',
          [DESKTOP_PROTOCOL.headers.clientId]: clientA,
        });
        assert.match(deferredWs, /^HTTP\/1\.1 501 Not Implemented/);

        // Registry JSON never contains secrets or conversation data
        const registryJson = fs.readFileSync(path.join(dataDir, 'tenants.json'), 'utf8');
        for (const secret of [rootToken, tenantA.access_token, tenantB.access_token, keyA, keyB, 'CANARY_TENANT_A_ROW']) {
          assert.equal(registryJson.includes(secret), false);
        }

        // 7. Stop gateway cleanly, verify all workers & locks & ports released, then restart & verify state separation
        await gateway.stop();
        assert.equal(gateway.isStopped(), true);
        assert.equal(isPidAlive(workerA.pid), false);
        assert.equal(isPidAlive(workerB.pid), false);
        assert.deepEqual(fs.readFileSync(legacySentinelPath), LEGACY_SENTINEL);

        const gateway2 = await startTenantGateway(gatewayOpts);
        try {
          assert.equal(fs.readFileSync(gateway2.tokenFile, 'utf8').trim(), rootToken);
          assert.equal(gateway2.workers.peekWorker(tenantA.tenant_id), null);
          assert.equal(gateway2.workers.peekWorker(tenantB.tenant_id), null);

          // Wrong secret against persisted tenant rejects cleanly
          assert.equal(
            (await httpRequest(gateway2.url, '/desktop/v1/connection', {
              token: tenantA.access_token,
              clientId: clientB,
            })).status,
            401,
          );

          // Idempotent enrollment on restarted gateway preserves tenant + token
          const reEnrollB = await httpRequest(gateway2.url, '/desktop/v1/tenants/enroll', {
            method: 'POST',
            token: rootToken,
            clientId: clientB,
            body: { client_id: clientB, client_name: 'Device B', enrollment_key: keyB },
          });
          assert.equal(reEnrollB.status, 200);
          assert.deepEqual(reEnrollB.json, tenantB);

          // Restored workers keep their distinct persistent hub_instance_id & SQLite canary rows
          const probeA2 = await httpRequest(gateway2.url, '/desktop/v1/connection', {
            token: tenantA.access_token,
            clientId: clientA,
          });
          const probeB2 = await httpRequest(gateway2.url, '/desktop/v1/connection', {
            token: tenantB.access_token,
            clientId: clientB,
          });
          assert.equal(probeA2.status, 200);
          assert.equal(probeB2.status, 200);
          assert.equal(probeA2.json.meta.hub_instance_id, hubIdA);
          assert.equal(probeB2.json.meta.hub_instance_id, hubIdB);

          const canaryA2 = await httpRequest(gateway2.url, '/desktop/v1/_test/canary', {
            token: tenantA.access_token,
            clientId: clientA,
          });
          const canaryB2 = await httpRequest(gateway2.url, '/desktop/v1/_test/canary', {
            token: tenantB.access_token,
            clientId: clientB,
          });
          assert.deepEqual(canaryA2.json.names, ['CANARY_TENANT_A_ROW']);
          assert.deepEqual(canaryB2.json.names, ['CANARY_TENANT_B_ROW']);
          observedWorkers.push(canaryA2.json.pid, canaryB2.json.pid);
        } finally {
          await gateway2.stop();
        }
      } finally {
        await gateway.stop();
        for (const pid of observedWorkers) {
          if (isPidAlive(pid)) {
            try {
              process.kill(pid, 'SIGKILL');
            } catch {}
          }
        }
        assert.deepEqual(fs.readFileSync(legacySentinelPath), LEGACY_SENTINEL);
      }
    });
  },
);

test(
  'S2.3 root gateway rejects spoofed worker tenant_id on handshake and handles stopSignal + gatewayLock loss cleanly',
  async () => {
    await withTempDir(async (rootTmp) => {
      // 1. Spoofed worker tenant_id in GET /desktop/v1/connection MUST fail closed (503)
      const spoofDir = path.join(rootTmp, 'spoof-gw');
      const spoofGw = await startTenantGateway({
        dataDirectory: spoofDir,
        serverUrl: 'http://127.0.0.1:0',
        workerEntryPath,
        extraWorkerArgs: ['--mode', 'spoof-tenant'],
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: STOP_GRACEFUL_MS,
        finalKillMs: STOP_KILL_MS,
        stopSignal: false,
      });

      try {
        const rootToken = fs.readFileSync(spoofGw.tokenFile, 'utf8').trim();
        const clientId = crypto.randomUUID();
        const enrolled = await httpRequest(spoofGw.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          body: { client_id: clientId, client_name: 'SpoofProbe', enrollment_key: crypto.randomBytes(24).toString('hex') },
        });
        assert.equal(enrolled.status, 200);

        const mismatched = await httpRequest(spoofGw.url, '/desktop/v1/connection', {
          token: enrolled.json.access_token,
          clientId,
        });
        assert.equal(mismatched.status, 503);
        assert.equal(mismatched.json.error.code, 'SERVICE_UNREACHABLE');
      } finally {
        await spoofGw.stop();
      }

      // 2. Host-owned stopSignal automatically tears down workers + HTTP listener + root lock (no manual gw.stop())
      if (!isWin) {
        const signalDir = path.join(rootTmp, 'sig-gw');
        const sigSource = new EventEmitter();
        const sigGw = await startTenantGateway({
          dataDirectory: signalDir,
          serverUrl: 'http://127.0.0.1:0',
          workerEntryPath,
          readyTimeoutMs: START_READY_TIMEOUT_MS,
          gracefulStopMs: STOP_GRACEFUL_MS,
          finalKillMs: STOP_KILL_MS,
          stopSignal: {
            enabled: true,
            dataDirectory: signalDir,
            processObj: sigSource,
          },
        });
        try {
          const rootToken = fs.readFileSync(sigGw.tokenFile, 'utf8').trim();
          const clientId = crypto.randomUUID();
          const enrolled = await httpRequest(sigGw.url, '/desktop/v1/tenants/enroll', {
            method: 'POST',
            token: rootToken,
            body: { client_id: clientId, client_name: 'SigTenant', enrollment_key: crypto.randomBytes(24).toString('hex') },
          });
          const probe = await httpRequest(sigGw.url, '/desktop/v1/connection', {
            token: enrolled.json.access_token,
            clientId,
          });
          assert.equal(probe.status, 200);
          const worker = sigGw.workers.peekWorker(enrolled.json.tenant_id);
          assert.ok(worker);

          // Signal alone MUST complete full gateway shutdown without calling sigGw.stop().
          sigSource.emit('SIGTERM');
          const deadline = Date.now() + 8_000;
          while (!sigGw.isStopped() && Date.now() < deadline) {
            await new Promise((r) => setTimeout(r, 25));
          }
          assert.equal(sigGw.isStopped(), true);
          assert.equal(sigGw.isStopping(), true);
          assert.equal(worker.hasExited(), true);
          assert.equal(sigGw.stopSignal.wasSignaled(), true);
          assert.equal(sigGw.stopSignal.isRunning(), false);
          assert.equal(sigGw.gatewayLock.isHeld(), false);
          await assert.rejects(() => httpRequest(sigGw.url, '/health/ready'));
          const relock = await acquireInstanceLock(signalDir, { role: 'gateway' });
          await relock.release();
        } finally {
          await sigGw.stop().catch(() => {});
        }
      }

      const lockLossDir = path.join(rootTmp, 'lockloss-gw');
      const lockLossGw = await startTenantGateway({
        dataDirectory: lockLossDir,
        serverUrl: 'http://127.0.0.1:0',
        workerEntryPath,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: STOP_GRACEFUL_MS,
        finalKillMs: STOP_KILL_MS,
        stopSignal: false,
      });
      try {
        const rootToken = fs.readFileSync(lockLossGw.tokenFile, 'utf8').trim();
        const clientId = crypto.randomUUID();
        const enrolled = await httpRequest(lockLossGw.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          body: { client_id: clientId, client_name: 'LockLossTenant', enrollment_key: crypto.randomBytes(24).toString('hex') },
        });
        const probe = await httpRequest(lockLossGw.url, '/desktop/v1/connection', {
          token: enrolled.json.access_token,
          clientId,
        });
        assert.equal(probe.status, 200);
        const worker = lockLossGw.workers.peekWorker(enrolled.json.tenant_id);
        assert.ok(worker);

        process.kill(lockLossGw.gatewayLock.holderPid, 'SIGKILL');
        await new Promise((r) => {
          if (lockLossGw.gatewayLock.signal.aborted) r();
          else lockLossGw.gatewayLock.signal.addEventListener('abort', r, { once: true });
        });
        await worker.exitPromise;
        await lockLossGw.stop();
        assert.equal(worker.hasExited(), true);
        assert.equal(lockLossGw.isStopped(), true);
      } finally {
        await lockLossGw.stop().catch(() => {});
      }

      // 3. Startup rollback: port collision & unsafe root token permissions release gatewayLock cleanly
      const conflictDir = path.join(rootTmp, 'port-conflict-gw');
      const blocker = new http.Server();
      await new Promise((resolve) => blocker.listen(0, '127.0.0.1', resolve));
      const busyPort = blocker.address().port;
      try {
        await assert.rejects(
          () =>
            startTenantGateway({
              dataDirectory: conflictDir,
              serverUrl: `http://127.0.0.1:${busyPort}`,
              workerEntryPath,
              stopSignal: false,
            }),
          (err) => err?.code === 'EADDRINUSE',
        );
      } finally {
        await new Promise((resolve) => blocker.close(() => resolve()));
      }

      // Lock was released cleanly on bind failure, so starting on a free port succeeds immediately.
      const recoveredGw = await startTenantGateway({
        dataDirectory: conflictDir,
        serverUrl: 'http://127.0.0.1:0',
        workerEntryPath,
        stopSignal: false,
      });
      await recoveredGw.stop();

      if (!isWin) {
        fs.chmodSync(recoveredGw.tokenFile, 0o644);
        await assert.rejects(
          () =>
            startTenantGateway({
              dataDirectory: conflictDir,
              serverUrl: 'http://127.0.0.1:0',
              workerEntryPath,
              stopSignal: false,
            }),
          /readable by other users|permissions/i,
        );
        fs.chmodSync(recoveredGw.tokenFile, 0o600);
        const recoveredAfterChmod = await startTenantGateway({
          dataDirectory: conflictDir,
          serverUrl: 'http://127.0.0.1:0',
          workerEntryPath,
          stopSignal: false,
        });
        await recoveredAfterChmod.stop();
      }
    });
  },
);

test(
  'S2.3 gateway stop preserves held root lock and retry state on cleanup failures, drains in-flight enrollments, and surfaces startup rollback errors',
  async () => {
    await withTempDir(async (rootTmp) => {
      // 1. Worker cleanup failure during stop() + signal auto-shutdown retains root lock & stopped=false and converges on retry
      const retryDir = path.join(rootTmp, 'retry-stop-gw');
      let blockStop = true;
      let capturedChild = null;
      let capturedKill = null;
      const sigSource = new EventEmitter();
      const recordedStopErrors = [];

      const faultGw = await startTenantGateway({
        dataDirectory: retryDir,
        serverUrl: 'http://127.0.0.1:0',
        workerEntryPath,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: 80,
        finalKillMs: 60,
        forceExitWaitMs: 60,
        reapWaitMs: 40,
        diagnosticDrainTimeoutMs: 60,
        alwaysSweepDescendants: false,
        stopSignal: isWin
          ? false
          : {
              enabled: true,
              dataDirectory: retryDir,
              processObj: sigSource,
            },
        onStopError: (err) => recordedStopErrors.push(err),
        _spawnProcess: (execPath, args, opts) => {
          const child = spawn(execPath, args, opts);
          const origKill = child.kill.bind(child);
          const origStdinEnd = child.stdin?.end?.bind(child.stdin);
          capturedChild = child;
          capturedKill = origKill;
          if (child.stdin && origStdinEnd) {
            child.stdin.end = () => {
              if (!blockStop) origStdinEnd();
            };
          }
          child.kill = (sig) => {
            if (blockStop) {
              throw Object.assign(new Error('Injected unkillable root EPERM'), { code: 'EPERM' });
            }
            return origKill(sig);
          };
          return child;
        },
        _terminateProcessTree: async (tracker, opts) => {
          if (blockStop && opts?.force) {
            throw new TenantRuntimeError(500, 'PROCESS_TREE_OP_FAILED', 'Simulated tree failure');
          }
          if (opts?.force && capturedChild && capturedChild.exitCode === null) {
            try {
              capturedKill('SIGKILL');
            } catch {}
          }
          return { platform: tracker?.platform ?? process.platform, signaledPids: [], remainingPids: [] };
        },
      });

      try {
        const rootToken = fs.readFileSync(faultGw.tokenFile, 'utf8').trim();
        const clientId = crypto.randomUUID();
        const client2Id = crypto.randomUUID();
        const enrolled = await httpRequest(faultGw.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          body: { client_id: clientId, client_name: 'RetryStop', enrollment_key: crypto.randomBytes(24).toString('hex') },
        });
        assert.equal(enrolled.status, 200);
        assert.equal(
          (await httpRequest(faultGw.url, '/desktop/v1/connection', {
            token: enrolled.json.access_token,
            clientId,
          })).status,
          200,
        );

        // Attempt 1 (triggered via signal on POSIX, or direct stop() on Windows) fails worker cleanup
        if (!isWin) {
          sigSource.emit('SIGTERM');
          const errDeadline = Date.now() + 4_000;
          while (recordedStopErrors.length === 0 && Date.now() < errDeadline) {
            await new Promise((r) => setTimeout(r, 20));
          }
          assert.equal(recordedStopErrors.length, 1);
          assert.equal(recordedStopErrors[0].code, 'WORKER_STOP_FAILED');
        } else {
          await assert.rejects(
            () => faultGw.stop(),
            (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_STOP_FAILED',
          );
        }

        // Gateway MUST remain stopping=true, stopped=false, holding root server-instance.lock, rejecting new writes
        assert.equal(faultGw.isStopping(), true);
        assert.equal(faultGw.isStopped(), false);
        assert.equal(faultGw.gatewayLock.isHeld(), true);
        await assert.rejects(
          () => acquireInstanceLock(retryDir, { role: 'gateway' }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
        );

        // Retry stop while fault still active MUST reject again (NEVER falsely report stopped=true)
        await assert.rejects(
          () => faultGw.stop(),
          (err) => err instanceof TenantRuntimeError && err.code === 'WORKER_STOP_FAILED',
        );
        assert.equal(faultGw.isStopped(), false);
        assert.equal(faultGw.gatewayLock.isHeld(), true);

        // Note: HTTP listener already closed during first stop attempt OR rejects 503 if still open; validate neither lets enrollment through
        try {
          const postStopEnroll = await httpRequest(faultGw.url, '/desktop/v1/tenants/enroll', {
            method: 'POST',
            token: rootToken,
            body: { client_id: client2Id, client_name: 'RejectedEnroll', enrollment_key: crypto.randomBytes(24).toString('hex') },
          });
          assert.equal(postStopEnroll.status, 503);
        } catch (err) {
          assert.equal(err?.code, 'ECONNREFUSED');
        }

        // Clear fault and retry stop(): MUST succeed and release root lock cleanly now
        blockStop = false;
        await faultGw.stop();
        assert.equal(faultGw.isStopped(), true);
        assert.equal(faultGw.gatewayLock.isHeld(), false);
        assert.ok(capturedChild.exitCode !== null || capturedChild.signalCode !== null);

        const freshGw = await startTenantGateway({
          dataDirectory: retryDir,
          serverUrl: 'http://127.0.0.1:0',
          workerEntryPath,
          stopSignal: false,
        });
        await freshGw.stop();
      } finally {
        blockStop = false;
        if (capturedChild && capturedChild.exitCode === null) {
          try {
            capturedKill?.('SIGKILL');
          } catch {}
        }
        await faultGw.stop().catch(() => {});
      }

      // 2. Stopping refuses new enrollments while awaiting already in-flight enrollments before releasing root lock
      const inflightDir = path.join(rootTmp, 'inflight-enroll-gw');
      const inflightGw = await startTenantGateway({
        dataDirectory: inflightDir,
        serverUrl: 'http://127.0.0.1:0',
        workerEntryPath,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        stopSignal: false,
      });

      const rootToken = fs.readFileSync(inflightGw.tokenFile, 'utf8').trim();
      const c1 = crypto.randomUUID();
      const c2 = crypto.randomUUID();
      const key1 = crypto.randomBytes(24).toString('hex');
      const key2 = crypto.randomBytes(24).toString('hex');

      let markEnrollEntered;
      const enrollEntered = new Promise((r) => {
        markEnrollEntered = r;
      });
      let releaseInflightEnroll;
      const holdInflightEnroll = new Promise((r) => {
        releaseInflightEnroll = r;
      });

      const origEnroll = inflightGw.registry.enroll.bind(inflightGw.registry);
      inflightGw.registry.enroll = async (reqBody, cred) => {
        markEnrollEntered();
        await holdInflightEnroll;
        return origEnroll(reqBody, cred);
      };

      const inflightReq = httpRequest(inflightGw.url, '/desktop/v1/tenants/enroll', {
        method: 'POST',
        token: rootToken,
        body: { client_id: c1, client_name: 'InFlightTenant', enrollment_key: key1 },
      });
      await enrollEntered;

      const stopPromise = inflightGw.stop();
      await new Promise((r) => setTimeout(r, 25));

      // Root lock MUST stay held and new enrollment MUST reject 503 while in-flight enrollment is still converging
      assert.equal(inflightGw.isStopping(), true);
      assert.equal(inflightGw.isStopped(), false);
      assert.equal(inflightGw.gatewayLock.isHeld(), true);

      const postStopReq = await httpRequest(inflightGw.url, '/desktop/v1/tenants/enroll', {
        method: 'POST',
        token: rootToken,
        body: { client_id: c2, client_name: 'RejectedNew', enrollment_key: key2 },
      });
      assert.equal(postStopReq.status, 503);
      assert.equal(postStopReq.json.error.code, 'SERVICE_UNREACHABLE');

      // Release in-flight enrollment -> finishes 200 OK atomically, THEN stopPromise releases root lock
      releaseInflightEnroll();
      const inflightRes = await inflightReq;
      assert.equal(inflightRes.status, 200);
      assert.equal(inflightRes.json.client_id, c1);
      await stopPromise;
      assert.equal(inflightGw.isStopped(), true);
      assert.equal(inflightGw.gatewayLock.isHeld(), false);

      // Verify c1 persisted atomically and c2 never existed
      const verifyGw = await startTenantGateway({
        dataDirectory: inflightDir,
        serverUrl: 'http://127.0.0.1:0',
        workerEntryPath,
        stopSignal: false,
      });
      try {
        assert.equal(verifyGw.registry.snapshot().length, 1);
        assert.equal(verifyGw.registry.snapshot()[0].client_id, c1);
      } finally {
        await verifyGw.stop();
      }

      // 3. Startup failure rollback preserves cleanup failure tracing rather than swallowing release error
      const rollbackDir = path.join(rootTmp, 'rollback-trace-gw');
      const blocker = new http.Server();
      await new Promise((resolve) => blocker.listen(0, '127.0.0.1', resolve));
      const busyPort = blocker.address().port;
      let mockLockHeld = true;
      try {
        await assert.rejects(
          () =>
            startTenantGateway({
              dataDirectory: rollbackDir,
              serverUrl: `http://127.0.0.1:${busyPort}`,
              workerEntryPath,
              stopSignal: false,
              _acquireInstanceLock: async () => ({
                holderPid: null,
                signal: new AbortController().signal,
                isHeld: () => mockLockHeld,
                assertHeld: () => {},
                getLossError: () => null,
                release: async () => {
                  throw new TenantRuntimeError(503, 'LOCK_RELEASE_FAILED', 'Simulated startup rollback lock failure.');
                },
              }),
            }),
          (err) =>
            err instanceof TenantRuntimeError
            && err.code === 'EADDRINUSE'
            && err.cause instanceof AggregateError
            && err.cause.errors.some((e) => e?.code === 'EADDRINUSE')
            && err.cause.errors.some((e) => e?.code === 'LOCK_RELEASE_FAILED'),
        );
      } finally {
        mockLockHeld = false;
        await new Promise((resolve) => blocker.close(() => resolve()));
      }
    });
  },
);

test(
  'S2.3 default-config gateway auto-closes workers, listener, and root lock on real OS/Windows stop signal',
  async () => {
    await withTempDir(async (rootTmp) => {
      // 1. Cross-platform simulated win32 host contract: omitting manual gw.stop(), SIGNALED shuts down whole gateway
      const winSimDir = path.join(rootTmp, 'win-sim-default');
      class MockPsStopChild extends EventEmitter {
        constructor() {
          super();
          this.pid = 54321;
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
      const winSimGw = await startTenantGateway({
        dataDirectory: winSimDir,
        serverUrl: 'http://127.0.0.1:0',
        workerEntryPath,
        readyTimeoutMs: START_READY_TIMEOUT_MS,
        gracefulStopMs: STOP_GRACEFUL_MS,
        finalKillMs: STOP_KILL_MS,
        stopSignal: {
          platform: 'win32',
          dataDirectory: winSimDir,
          windowsOptions: {
            spawner: () => {
              queueMicrotask(() => mockPs.stdout.write('READY\r\n'));
              return mockPs;
            },
          },
        },
      });
      try {
        const rootToken = fs.readFileSync(winSimGw.tokenFile, 'utf8').trim();
        const clientId = crypto.randomUUID();
        const enrolled = await httpRequest(winSimGw.url, '/desktop/v1/tenants/enroll', {
          method: 'POST',
          token: rootToken,
          body: { client_id: clientId, client_name: 'WinSimSignal', enrollment_key: crypto.randomBytes(24).toString('hex') },
        });
        assert.equal(
          (await httpRequest(winSimGw.url, '/desktop/v1/connection', {
            token: enrolled.json.access_token,
            clientId,
          })).status,
          200,
        );
        const w = winSimGw.workers.peekWorker(enrolled.json.tenant_id);
        assert.ok(w);

        mockPs.stdout.write('SIGNALED\r\n');
        const deadline = Date.now() + 8_000;
        while (!winSimGw.isStopped() && Date.now() < deadline) {
          await new Promise((r) => setTimeout(r, 25));
        }
        assert.equal(winSimGw.isStopped(), true);
        assert.equal(w.hasExited(), true);
        assert.equal(winSimGw.gatewayLock.isHeld(), false);
        assert.equal(winSimGw.stopSignal.isRunning(), false);
        await assert.rejects(() => httpRequest(winSimGw.url, '/health/ready'));
      } finally {
        await winSimGw.stop().catch(() => {});
      }

      // 2. Real OS subprocess default-config SIGTERM regression (Linux/WSL)
      if (!isWin) {
        const posixDefaultDir = path.join(rootTmp, 'posix-default-sig');
        const child = spawn(
          process.execPath,
          [gatewayRunnerPath, '--data-dir', posixDefaultDir, '--urls', 'http://127.0.0.1:0'],
          { stdio: ['ignore', 'pipe', 'pipe'] },
        );
        let childExited = false;
        const exitInfo = new Promise((resolve) => {
          child.once('close', (code, signal) => {
            childExited = true;
            resolve({ code, signal });
          });
        });

        try {
          const bootInfo = await new Promise((resolve, reject) => {
            const timer = setTimeout(() => reject(new Error('Timed out waiting for synthetic gateway runner')), 10_000);
            let outBuf = '';
            child.stdout.on('data', (chunk) => {
              outBuf += chunk.toString('utf8');
              const line = outBuf.split(/\r?\n/).find((l) => l.trim().startsWith('{'));
              if (line) {
                clearTimeout(timer);
                resolve(JSON.parse(line));
              }
            });
            child.once('error', (err) => {
              clearTimeout(timer);
              reject(err);
            });
            child.once('exit', (code) => {
              if (!outBuf.includes('{')) {
                clearTimeout(timer);
                reject(new Error(`Gateway runner exited early (${code})`));
              }
            });
          });

          const rootToken = fs.readFileSync(path.join(posixDefaultDir, 'desktop-access-token'), 'utf8').trim();
          const clientId = crypto.randomUUID();
          const enrolled = await httpRequest(bootInfo.url, '/desktop/v1/tenants/enroll', {
            method: 'POST',
            token: rootToken,
            body: { client_id: clientId, client_name: 'RealSigterm', enrollment_key: crypto.randomBytes(24).toString('hex') },
          });
          assert.equal(enrolled.status, 200);
          const canaryWrite = await httpRequest(bootInfo.url, '/desktop/v1/_test/canary', {
            method: 'POST',
            token: enrolled.json.access_token,
            clientId,
            body: { name: 'PERSIST_BEFORE_SIGTERM' },
          });
          assert.equal(canaryWrite.status, 200);
          const canaryRead = await httpRequest(bootInfo.url, '/desktop/v1/_test/canary', {
            token: enrolled.json.access_token,
            clientId,
          });
          const workerPid = canaryRead.json.pid;
          assert.ok(isPidAlive(workerPid));

          // Root lock must be held before SIGTERM
          await assert.rejects(
            () => acquireInstanceLock(posixDefaultDir, { role: 'gateway' }),
            (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCKED',
          );

          // Real OS SIGTERM automatically stops worker, listener, and root lock without any manual stop()
          process.kill(child.pid, 'SIGTERM');
          const result = await exitInfo;
          assert.equal(result.code, 0);
          assert.equal(isPidAlive(workerPid), false);
          await assert.rejects(() => httpRequest(bootInfo.url, '/health/ready'));
          const relock = await acquireInstanceLock(posixDefaultDir, { role: 'gateway' });
          await relock.release();
        } finally {
          if (!childExited) {
            try {
              child.kill('SIGKILL');
            } catch {}
            await exitInfo;
          }
        }
      }

      // 3. Live Windows EventWaitHandle cross-process default-config regression (Windows host only)
      if (isWin) {
        const winLiveDir = path.join(rootTmp, 'win-live-default-sig');
        const winLiveGw = await startTenantGateway({
          dataDirectory: winLiveDir,
          serverUrl: 'http://127.0.0.1:0',
          workerEntryPath,
          readyTimeoutMs: START_READY_TIMEOUT_MS,
          gracefulStopMs: STOP_GRACEFUL_MS,
          finalKillMs: STOP_KILL_MS,
        });
        try {
          const rootToken = fs.readFileSync(winLiveGw.tokenFile, 'utf8').trim();
          const clientId = crypto.randomUUID();
          const enrolled = await httpRequest(winLiveGw.url, '/desktop/v1/tenants/enroll', {
            method: 'POST',
            token: rootToken,
            body: { client_id: clientId, client_name: 'WinLiveSig', enrollment_key: crypto.randomBytes(24).toString('hex') },
          });
          assert.equal(
            (await httpRequest(winLiveGw.url, '/desktop/v1/connection', {
              token: enrolled.json.access_token,
              clientId,
            })).status,
            200,
          );
          const w = winLiveGw.workers.peekWorker(enrolled.json.tenant_id);
          assert.ok(w);

          const sigRes = requestServerStop(winLiveDir);
          assert.equal(sigRes.ok, true);
          assert.equal(sigRes.signaled, true);
          assert.equal(sigRes.exitCode, 0);

          const deadline = Date.now() + 12_000;
          while (!winLiveGw.isStopped() && Date.now() < deadline) {
            await new Promise((r) => setTimeout(r, 30));
          }
          assert.equal(winLiveGw.isStopped(), true);
          assert.equal(w.hasExited(), true);
          assert.equal(winLiveGw.gatewayLock.isHeld(), false);
          await assert.rejects(() => httpRequest(winLiveGw.url, '/health/ready'));
          const relock = await acquireInstanceLock(winLiveDir, { role: 'gateway' });
          await relock.release();
        } finally {
          await winLiveGw.stop().catch(() => {});
        }
      }
    });
  },
);
