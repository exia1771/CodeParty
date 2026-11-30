import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import http from 'node:http';
import https from 'node:https';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { startTenantGateway } from '../../src/gateway/index.mjs';
import { DESKTOP_PROTOCOL } from '../../src/contracts/constants.mjs';
import { TenantRuntimeError } from '../../src/tenant/index.mjs';

const workerEntryPath = fileURLToPath(new URL('./synthetic-gateway-worker.mjs', import.meta.url));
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

      // 2. POSIX stopSignal shutdown and unexpected root lock loss both stop workers and fail /health/ready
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

          sigSource.emit('SIGTERM');
          await new Promise((r) => setTimeout(r, 40));
          await sigGw.workers.stopAll();
          assert.equal(worker.hasExited(), true);
          assert.equal(sigGw.isStopping(), true);
          assert.equal((await httpRequest(sigGw.url, '/health/ready')).status, 503);
          assert.equal(
            (await httpRequest(sigGw.url, '/desktop/v1/connection', {
              token: enrolled.json.access_token,
              clientId,
            })).status,
            503,
          );
        } finally {
          await sigGw.stop();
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
