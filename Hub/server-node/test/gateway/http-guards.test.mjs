import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  buildProxiedRequestHeaders,
  buildProxiedResponseHeaders,
  buildPublicMeta,
  formatGatewayErrorPayload,
  normalizeGatewayConfig,
  parseBearerToken,
  parseRelativeRequestUrl,
  requireDesktopClientId,
  requireDesktopVersion,
  startTenantGateway,
  validateHostAndOrigin,
} from '../../src/gateway/index.mjs';
import { TenantRuntimeError } from '../../src/tenant/index.mjs';

const workerEntryPath = fileURLToPath(new URL('./synthetic-gateway-worker.mjs', import.meta.url));

test('gateway config rejects insecure non-loopback HTTP before creating state on disk', async () => {
  const tempRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-gw-guard-'));
  const uncreatedDir = path.join(tempRoot, 'must-not-exist');
  try {
    assert.throws(
      () =>
        normalizeGatewayConfig({
          serverUrl: 'http://0.0.0.0:5618',
          dataDirectory: uncreatedDir,
        }),
      /Non-loopback listeners require HTTPS/,
    );
    await assert.rejects(
      () =>
        startTenantGateway({
          serverUrl: 'http://0.0.0.0:5618',
          dataDirectory: uncreatedDir,
          workerEntryPath,
        }),
      /Non-loopback listeners require HTTPS/,
    );
    assert.equal(fs.existsSync(uncreatedDir), false);

    assert.throws(
      () => normalizeGatewayConfig({ serverUrl: 'http://127.0.0.1:5617/extra', dataDirectory: uncreatedDir }),
      /absolute HTTP\(S\) listener URL/,
    );
    assert.throws(
      () => normalizeGatewayConfig({ serverUrl: 'https://0.0.0.0:5618', dataDirectory: uncreatedDir }),
      /require httpsOptions/,
    );
  } finally {
    fs.rmSync(tempRoot, { recursive: true, force: true });
  }
});

test('validateHostAndOrigin allows configured loopback hosts and rejects foreign Hosts or non-empty Origin', () => {
  const { allowedHosts } = normalizeGatewayConfig({ serverUrl: 'http://127.0.0.1:5617' });

  for (const okHost of ['127.0.0.1:5617', 'localhost:5617', '[::1]:5617', 'LOCALHOST']) {
    validateHostAndOrigin({ headers: { host: okHost } }, allowedHosts);
    validateHostAndOrigin({ headers: { host: okHost, origin: '' } }, allowedHosts);
  }

  for (const badReq of [
    { headers: {} },
    { headers: { host: 'evil.example:5617' } },
    { headers: { host: '127.0.0.1@evil.com:5617' } },
    { headers: { host: '127.0.0.1:5617', origin: 'https://evil.example' } },
  ]) {
    assert.throws(
      () => validateHostAndOrigin(badReq, allowedHosts),
      (err) => err instanceof TenantRuntimeError && err.statusCode === 403 && err.code === 'FORBIDDEN',
    );
  }
});

test('version, bearer, client-id, header sanitization, public meta, and Accept-Language localization match C# rules', () => {
  assert.throws(
    () => requireDesktopVersion({ headers: {} }),
    (err) => err instanceof TenantRuntimeError && err.statusCode === 409 && err.code === 'UNSUPPORTED_CONTRACT_VERSION',
  );
  assert.throws(
    () => requireDesktopVersion({ headers: { 'x-harnesshub-desktop-version': '2' } }),
    (err) => err instanceof TenantRuntimeError && err.statusCode === 409 && err.code === 'UNSUPPORTED_CONTRACT_VERSION',
  );
  requireDesktopVersion({ headers: { 'x-harnesshub-desktop-version': '1' } });

  assert.equal(parseBearerToken({ headers: { authorization: 'bearer my-secret-token' } }), 'my-secret-token');
  assert.throws(
    () => parseBearerToken({ headers: { authorization: 'Basic abc' } }),
    (err) => err instanceof TenantRuntimeError && err.statusCode === 401 && err.code === 'DESKTOP_UNAUTHORIZED',
  );
  assert.throws(
    () => parseBearerToken({ headers: { authorization: `Bearer ${'x'.repeat(513)}` } }),
    (err) => err instanceof TenantRuntimeError && err.statusCode === 401,
  );

  assert.throws(
    () => requireDesktopClientId({ headers: {} }),
    (err) => err instanceof TenantRuntimeError && err.statusCode === 401,
  );
  assert.throws(
    () => requireDesktopClientId({ headers: { 'x-harnesshub-client-id': '00000000-0000-0000-0000-000000000000' } }),
    (err) => err instanceof TenantRuntimeError && err.statusCode === 401,
  );
  assert.equal(
    requireDesktopClientId({ headers: { 'x-harnesshub-client-id': 'AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA' } }),
    'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  );

  const reqHeaders = buildProxiedRequestHeaders(
    {
      host: '127.0.0.1:5617',
      connection: 'keep-alive, X-Custom-Hop',
      'x-custom-hop': 'strip-me',
      'x-harnesshub-worker-key': 'spoofed-key',
      'x-forwarded-for': '10.0.0.99',
      forwarded: 'for=10.0.0.99',
      'x-harnesshub-client-id': 'client-1',
    },
    'real-gateway-worker-key',
    null,
  );
  assert.equal(reqHeaders['X-HarnessHub-Worker-Key'], 'real-gateway-worker-key');
  assert.equal(Object.hasOwn(reqHeaders, 'x-harnesshub-worker-key'), false);
  assert.equal(Object.hasOwn(reqHeaders, 'x-custom-hop'), false);
  assert.equal(Object.hasOwn(reqHeaders, 'x-forwarded-for'), false);
  assert.equal(Object.hasOwn(reqHeaders, 'forwarded'), false);
  assert.equal(Object.hasOwn(reqHeaders, 'host'), false);
  assert.equal(reqHeaders['x-harnesshub-client-id'], 'client-1');

  const resHeaders = buildProxiedResponseHeaders({
    connection: 'X-Upstream-Hop',
    'x-upstream-hop': 'secret',
    'x-harnesshub-worker-key': 'leak',
    'content-type': 'application/json',
  });
  assert.equal(Object.hasOwn(resHeaders, 'x-upstream-hop'), false);
  assert.equal(Object.hasOwn(resHeaders, 'x-harnesshub-worker-key'), false);
  assert.equal(resHeaders['Cache-Control'], 'no-store');
  assert.equal(resHeaders['content-type'], 'application/json');

  const meta = buildPublicMeta();
  assert.equal(meta.product_name, 'Code Party');
  assert.equal(meta.hub_instance_id, null);
  assert.equal(meta.entries.http, false);
  assert.equal(meta.entries.mcp, false);
  assert.equal(meta.entries.a2a, false);
  assert.equal(meta.entries.event_stream, false);
  assert.equal(meta.entries.delegation_retired, true);
  assert.equal(Object.hasOwn(meta.entries, 'updates'), false);

  const zhErr = formatGatewayErrorPayload(
    new TenantRuntimeError(403, 'FORBIDDEN', 'The request Host or browser Origin is not allowed.'),
    'zh-CN,zh;q=0.9,en;q=0.8',
  );
  assert.equal(zhErr.statusCode, 403);
  assert.equal(zhErr.code, 'FORBIDDEN');
  assert.equal(zhErr.message, '不允许该请求的 Host 或浏览器 Origin。');
  assert.equal(zhErr.retryable, false);

  const retryErr = formatGatewayErrorPayload(new Error('boom'), 'en-US');
  assert.equal(retryErr.statusCode, 503);
  assert.equal(retryErr.code, 'SERVICE_UNREACHABLE');
  assert.equal(retryErr.retryable, true);

  assert.equal(parseRelativeRequestUrl('/desktop/v1/connection?foo=1').pathname, '/desktop/v1/connection');
  for (const smuggled of ['//evil.example/foo', '/\\evil.example/foo', '/desktop/v1\\evil', 'http://127.0.0.1/x', '/a\r\nb']) {
    assert.throws(
      () => parseRelativeRequestUrl(smuggled),
      (err) => err instanceof TenantRuntimeError && err.statusCode === 404,
    );
  }
});
