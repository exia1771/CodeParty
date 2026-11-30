import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import https from 'node:https';
import { PassThrough } from 'node:stream';
import test from 'node:test';
import { TENANT_PROTOCOL } from '../../src/contracts/constants.mjs';
import {
  DIAGNOSTIC_PREFIX,
  createDiagnosticDrain,
  createEphemeralWorkerCertificate,
  createPinnedWorkerAgent,
  findAvailableLoopbackPort,
  parseWorkerDiagnosticLine,
  pinnedWorkerGet,
  takeWorkerCertificateFromEnv,
  takeWorkerKeyFromEnv,
} from '../../src/tenant/index.mjs';

test('ephemeral ECDSA P-256 certificate, env scrubbing, and TLS SHA-256 pinning reject wrong certificates', async () => {
  const certA = createEphemeralWorkerCertificate();
  const certB = createEphemeralWorkerCertificate();

  const x509 = new crypto.X509Certificate(certA.certPem);
  assert.match(x509.subject, /CN=HarnessHub private tenant worker/);
  assert.match(x509.subjectAltName ?? '', /IP Address:127\.0\.0\.1/);
  assert.match(x509.subjectAltName ?? '', /DNS:localhost/);
  assert.equal(x509.ca, false);

  const workerKey = crypto.randomBytes(32).toString('hex');
  const fakeEnv = {
    [TENANT_PROTOCOL.workerKeyEnv]: workerKey.toUpperCase(),
    [TENANT_PROTOCOL.workerCertificateEnv]: certA.encodedEnvValue,
  };
  assert.equal(takeWorkerKeyFromEnv(fakeEnv), workerKey);
  assert.equal(Object.hasOwn(fakeEnv, TENANT_PROTOCOL.workerKeyEnv), false);

  const takenCert = takeWorkerCertificateFromEnv(fakeEnv);
  assert.equal(Object.hasOwn(fakeEnv, TENANT_PROTOCOL.workerCertificateEnv), false);
  assert.equal(takenCert.sha256Digest.equals(certA.sha256Digest), true);

  assert.throws(() => takeWorkerKeyFromEnv({}), /launched by its gateway/);
  assert.throws(() => takeWorkerCertificateFromEnv({}), /missing or invalid/);

  const port = await findAvailableLoopbackPort('127.0.0.1');
  assert.ok(port > 0);

  const server = new https.Server({ key: certA.keyPem, cert: certA.certPem }, (req, res) => {
    assert.equal(req.headers[TENANT_PROTOCOL.workerHeader.toLowerCase()], workerKey);
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ status: 'ready' }));
  });
  await new Promise((resolve) => server.listen(port, '127.0.0.1', resolve));

  const goodAgent = createPinnedWorkerAgent(certA.sha256Digest, certA.certPem);
  const wrongAgent = createPinnedWorkerAgent(certB.sha256Digest, certB.certPem);

  try {
    const ok = await pinnedWorkerGet(
      { address: `https://127.0.0.1:${port}`, internalKey: workerKey, agent: goodAgent },
      '/health/ready',
    );
    assert.equal(ok.statusCode, 200);
    assert.deepEqual(JSON.parse(ok.bodyText), { status: 'ready' });

    await assert.rejects(() =>
      pinnedWorkerGet(
        { address: `https://127.0.0.1:${port}`, internalKey: workerKey, agent: wrongAgent },
        '/health/ready',
      ));
  } finally {
    goodAgent.destroy();
    wrongAgent.destroy();
    await new Promise((resolve) => server.close(() => resolve()));
  }
});

test('WorkerDiagnosticProtocol parser and drain accept allowlisted records and discard noise/overflow', async () => {
  const validRequest = {
    kind: 'request',
    request_id: 'req-1',
    method: 'GET',
    route: '/api/v1/meta',
    service: null,
    operation: null,
    status: 200,
    result_code: null,
    elapsed_ms: 4.2,
    open_ms: 0.3,
    begin_ms: 0.1,
    save_ms: 0,
    commit_ms: 0,
    busy: 0,
    locked: 0,
    stream: false,
    aborted: false,
  };
  const validBusy = {
    kind: 'sqlite_busy',
    request_id: 'req-2',
    phase: 'begin',
    code: 5,
    busy_total: 2,
    locked_total: 0,
  };

  assert.deepEqual(parseWorkerDiagnosticLine(DIAGNOSTIC_PREFIX + JSON.stringify(validRequest)), validRequest);
  assert.deepEqual(parseWorkerDiagnosticLine(DIAGNOSTIC_PREFIX + JSON.stringify(validBusy)), validBusy);
  assert.equal(parseWorkerDiagnosticLine('ordinary log line'), null);
  assert.equal(parseWorkerDiagnosticLine(DIAGNOSTIC_PREFIX + '{"kind":"other"}'), null);
  assert.equal(parseWorkerDiagnosticLine(DIAGNOSTIC_PREFIX + JSON.stringify({ ...validRequest, route: '你好' })), null);

  const collected = [];
  const stream = new PassThrough();
  const drainDone = createDiagnosticDrain(stream, (diag) => collected.push(diag));
  stream.write('Authorization: Bearer secret_must_be_dropped\n');
  stream.write(`${DIAGNOSTIC_PREFIX}${'a'.repeat(4500)}\n`);
  stream.write(`${DIAGNOSTIC_PREFIX}${JSON.stringify(validRequest)}\r\n`);
  stream.write(`${DIAGNOSTIC_PREFIX}${JSON.stringify(validBusy)}`);
  stream.end();

  await drainDone;
  assert.deepEqual(collected, [validRequest, validBusy]);

  // Destroyed/hung stream converges cleanly via `'close'` and detaches all listeners.
  const destroyedStream = new PassThrough();
  let closeCollected = 0;
  const closeDrainDone = createDiagnosticDrain(destroyedStream, () => {
    closeCollected += 1;
  });
  destroyedStream.write(`${DIAGNOSTIC_PREFIX}${JSON.stringify(validRequest)}`); // partial line without \n
  destroyedStream.destroy();
  await closeDrainDone;
  assert.equal(closeCollected, 0);
  assert.equal(destroyedStream.listenerCount('data'), 0);
  assert.equal(destroyedStream.listenerCount('end'), 0);
  assert.equal(destroyedStream.listenerCount('close'), 0);
  assert.equal(destroyedStream.listenerCount('error'), 0);
});
