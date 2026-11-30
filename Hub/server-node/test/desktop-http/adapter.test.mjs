import assert from 'node:assert/strict';
import test from 'node:test';

import { createDesktopHttpAdapter } from '../../src/desktop/http/index.mjs';
import { IDENTITY, createSyntheticDesktopHttpHarness, desktopFetch } from './harness.mjs';

const SESSION = '22222222-2222-2222-2222-222222222222';
const PROJECT = '33333333-3333-3333-3333-333333333333';

async function withHarness(options, run) {
  const harness = createSyntheticDesktopHttpHarness(options);
  const baseUrl = await harness.start();
  try {
    return await run(harness, baseUrl);
  } finally {
    await harness.close();
  }
}

test('unauthenticated requests fail before probe or RPC work', async () => {
  await withHarness({ identity: null }, async (harness, baseUrl) => {
    const { response, json } = await desktopFetch(baseUrl, '/desktop/v1/connection');
    assert.equal(response.status, 401);
    assert.equal(json.error.code, 'DESKTOP_UNAUTHORIZED');
    assert.match(response.headers.get('x-request-id'), /^req-[0-9a-f]{32}$/);
    assert.equal(harness.probeCalls.length, 0);
    assert.equal(harness.calls.length, 0);
  });
});

test('an empty or malformed worker identity is rejected before probe', async () => {
  for (const identity of [
    { tenantId: 'tenant-synthetic', clientId: '11111111-1111-1111-1111-111111111111' },
    { tenantId: IDENTITY.tenantId, clientId: '00000000-0000-0000-0000-000000000000' },
    { tenantId: '', clientId: IDENTITY.clientId },
  ]) {
    await withHarness({ identity }, async (harness, baseUrl) => {
      const { response, json } = await desktopFetch(baseUrl, '/desktop/v1/connection');
      assert.equal(response.status, 401);
      assert.equal(json.error.code, 'DESKTOP_UNAUTHORIZED');
      assert.equal(harness.probeCalls.length, 0);
    });
  }
});

test('the protocol version is required after trusted identity resolution', async () => {
  await withHarness({}, async (harness, baseUrl) => {
    const response = await fetch(`${baseUrl}/desktop/v1/connection`);
    const json = await response.json();
    assert.equal(response.status, 400);
    assert.equal(json.error.code, 'UNSUPPORTED_CONTRACT_VERSION');
    assert.equal(response.headers.get('cache-control'), 'no-store');
    assert.equal(harness.probeCalls.length, 0);
  });
});

test('the worker identity context, not a forged client header, reaches the RPC handler', async () => {
  await withHarness({}, async (harness, baseUrl) => {
    const { response, json } = await desktopFetch(baseUrl, '/desktop/v1/rpc/queries', {
      method: 'POST',
      headers: {
        'X-HarnessHub-Client-Id': '99999999-9999-9999-9999-999999999999',
        'Content-Type': 'application/json',
      },
      body: JSON.stringify({ method: 'GetProjectsAsync(System.Boolean)', arguments: [true] }),
    });
    assert.equal(response.status, 200);
    assert.equal(json.client_id, IDENTITY.clientId);
    assert.equal(json.tenant_id, IDENTITY.tenantId);
    assert.equal(json.include_task_conversations, true);
    assert.equal(response.headers.get('content-type'), 'application/json; charset=utf-8');
    assert.equal(response.headers.get('x-content-type-options'), 'nosniff');
  });
});

test('probe provider functions are mandatory and invalid results fail without a partial 200', async () => {
  const dispatcher = { dispatchRaw: async () => ({ status: 200, body: {} }) };
  assert.throws(
    () => createDesktopHttpAdapter({ dispatcher, authorize: () => IDENTITY, getApplicationInfo: () => ({}) }),
    /getMeta/,
  );
  assert.throws(
    () => createDesktopHttpAdapter({ dispatcher, authorize: () => IDENTITY, getMeta: () => ({}) }),
    /getApplicationInfo/,
  );

  await withHarness({ getMeta: () => ({}) }, async (harness, baseUrl) => {
    const { response, json } = await desktopFetch(baseUrl, '/desktop/v1/connection');
    assert.equal(response.status, 500);
    assert.equal(json.error.code, 'INTERNAL_ERROR');
    assert.equal(Object.hasOwn(json, 'meta'), false);
    assert.equal(harness.probeCalls.length, 2);
  });

  await withHarness({ getApplicationInfo: () => undefined }, async (harness, baseUrl) => {
    const { response, json } = await desktopFetch(baseUrl, '/desktop/v1/connection');
    assert.equal(response.status, 500);
    assert.equal(json.error.code, 'INTERNAL_ERROR');
    assert.equal(Object.hasOwn(json, 'application_info'), false);
  });
});

test('connection probe projects meta capabilities and returns tenant/application context', async () => {
  await withHarness({}, async (harness, baseUrl) => {
    const { response, json } = await desktopFetch(baseUrl, '/desktop/v1/connection', {
      headers: { 'X-HarnessHub-Model-Service-Tiers': '1' },
    });
    assert.equal(response.status, 200);
    assert.equal(json.tenant_id, IDENTITY.tenantId);
    assert.equal(json.application_info.contract_version, '1.0');
    assert.equal(json.meta.entries.receiver_model_service_tiers, true);
    assert.equal(json.meta.entries.tool_help, false);
    assert.equal(json.meta.entries.attachment_staging, false);
    assert.equal(Object.hasOwn(json.meta.entries, 'receiver_endpoint_profiles'), false);
    assert.equal(Object.hasOwn(json.meta.entries, 'receiver_directory_verify'), false);
    assert.equal(json.meta.limits.staged_total_bytes, 0);
    assert.equal(json.meta.limits.page_max, 50);
    assert.equal(harness.probeCalls.length, 2);
    assert.equal(harness.probeCalls[0].context.tenantId, IDENTITY.tenantId);
    assert.equal(harness.probeCalls[0].context.capabilities.receiver_model_service_tiers, true);
  });
});

test('session renew and release require and update desktop presence', async () => {
  await withHarness({}, async (harness, baseUrl) => {
    const missing = await desktopFetch(baseUrl, '/desktop/v1/session/renew', { method: 'POST' });
    assert.equal(missing.response.status, 422);
    assert.equal(missing.json.error.code, 'VALIDATION_ERROR');
    assert.equal(missing.json.error.details.field, 'desktop_session');

    const renew = await desktopFetch(baseUrl, '/desktop/v1/session/renew', {
      method: 'POST',
      headers: { 'X-HarnessHub-Desktop-Session': SESSION },
    });
    assert.equal(renew.response.status, 200);
    assert.deepEqual(renew.json, {});
    assert.equal(harness.sessions.isActive(SESSION), true);

    const release = await desktopFetch(baseUrl, '/desktop/v1/session', {
      method: 'DELETE',
      headers: { 'X-HarnessHub-Desktop-Session': SESSION },
    });
    assert.equal(release.response.status, 200);
    assert.deepEqual(release.json, {});
    assert.equal(harness.sessions.isActive(SESSION), false);
  });
});

test('an invalid session header is rejected for every desktop route', async () => {
  await withHarness({}, async (harness, baseUrl) => {
    const result = await desktopFetch(baseUrl, '/desktop/v1/rpc/queries', {
      method: 'POST',
      headers: { 'X-HarnessHub-Desktop-Session': 'not-a-session' },
      body: JSON.stringify({ method: 'GetProjectsAsync(System.Boolean)', arguments: [true] }),
    });
    assert.equal(result.response.status, 422);
    assert.equal(result.json.error.code, 'VALIDATION_ERROR');
    assert.equal(result.json.error.details, null);
    assert.equal(harness.calls.length, 0);
  });
});

test('RPC dispatch touches the session and preserves identity/session context', async () => {
  await withHarness({}, async (harness, baseUrl) => {
    const { response, json } = await desktopFetch(baseUrl, '/desktop/v1/rpc/queries', {
      method: 'POST',
      headers: { 'X-HarnessHub-Desktop-Session': SESSION },
      body: JSON.stringify({ method: 'GetProjectsAsync(System.Boolean)', arguments: [false] }),
    });
    assert.equal(response.status, 200);
    assert.equal(json.session_id, SESSION);
    assert.equal(json.tenant_id, IDENTITY.tenantId);
    assert.equal(json.client_id, IDENTITY.clientId);
    assert.equal(harness.sessions.isActive(SESSION), true);
  });
});

test('unknown services, unsupported methods, malformed calls and wrong methods fail explicitly', async () => {
  await withHarness({}, async (harness, baseUrl) => {
    const unknown = await desktopFetch(baseUrl, '/desktop/v1/rpc/unknown', {
      method: 'POST',
      body: JSON.stringify({ method: 'GetProjectsAsync(System.Boolean)', arguments: [true] }),
    });
    assert.equal(unknown.response.status, 404);
    assert.equal(unknown.json.error.code, 'NOT_FOUND');

    const unsupported = await desktopFetch(baseUrl, '/desktop/v1/rpc/queries', {
      method: 'POST',
      body: JSON.stringify({ method: 'GetMeta()', arguments: [] }),
    });
    assert.equal(unsupported.response.status, 422);
    assert.equal(unsupported.json.error.code, 'UNSUPPORTED_CAPABILITY');

    const malformed = await desktopFetch(baseUrl, '/desktop/v1/rpc/queries', {
      method: 'POST',
      body: '{"method":"GetProjectsAsync(System.Boolean)","arguments":[}',
    });
    assert.equal(malformed.response.status, 422);
    assert.equal(malformed.json.error.code, 'VALIDATION_ERROR');

    const wrongMethod = await desktopFetch(baseUrl, '/desktop/v1/rpc/queries');
    assert.equal(wrongMethod.response.status, 405);
    assert.equal(harness.calls.length, 0);
  });
});

test('oversized bodies return PAYLOAD_TOO_LARGE without dispatching', async () => {
  await withHarness({ maxBodyBytes: 64 }, async (harness, baseUrl) => {
    const { response, json } = await desktopFetch(baseUrl, '/desktop/v1/rpc/queries', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ method: 'GetProjectsAsync(System.Boolean)', arguments: [true], padding: 'x'.repeat(128) }),
    });
    assert.equal(response.status, 413);
    assert.equal(json.error.code, 'PAYLOAD_TOO_LARGE');
    assert.equal(json.error.details.limit_bytes, 64);
    assert.equal(harness.calls.length, 0);
  });
});

test('aborting the HTTP request aborts the dispatcher cancellation signal', async () => {
  let started;
  const startedPromise = new Promise((resolve) => {
    started = resolve;
  });
  let aborted = false;

  await withHarness({
    extraHandlers: [{
      service: 'queries',
      methodKey: 'GetMessageAsync(System.Guid,System.Guid)',
      handle(args, context) {
        started();
        return new Promise((resolve) => {
          const finish = () => {
            aborted = true;
            resolve({});
          };
          if (context.cancellationToken.aborted) finish();
          else context.cancellationToken.addEventListener('abort', finish, { once: true });
        });
      },
    }],
  }, async (harness, baseUrl) => {
    const controller = new AbortController();
    const pending = desktopFetch(baseUrl, '/desktop/v1/rpc/queries', {
      method: 'POST',
      body: JSON.stringify({
        method: 'GetMessageAsync(System.Guid,System.Guid)',
        arguments: [PROJECT, '44444444-4444-4444-4444-444444444444'],
      }),
      signal: controller.signal,
    });
    await startedPromise;
    controller.abort();
    await assert.rejects(pending, { name: 'AbortError' });
    for (let index = 0; index < 50 && !aborted; index += 1) {
      await new Promise((resolve) => setTimeout(resolve, 10));
    }
    assert.equal(aborted, true);
  });
});
