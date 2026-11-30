import assert from 'node:assert/strict';
import fs from 'node:fs';
import test from 'node:test';

import {
  CAPABILITY_FIELDS,
  DESKTOP_WORKER_CAPABILITIES,
  buildWorkerApplicationInfo,
  buildWorkerMeta,
  createDesktopWorkerOnRequest,
} from '../../src/desktop/worker/index.mjs';

const READY_STORAGE = Object.freeze({
  async getReadiness() {
    return { ready: true, hub_instance_id: '55555555-5555-5555-5555-555555555555' };
  },
});

test('the worker capability map exactly matches the C# MetaEntriesView snapshot', () => {
  const fixture = JSON.parse(fs.readFileSync(
    new URL('../desktop-contracts/fixtures/csharp-desktop-contract.json', import.meta.url),
    'utf8',
  ));
  const expected = fixture.meta_entries.map((entry) => entry.json_name).sort();
  assert.equal(expected.length, 77);
  assert.deepEqual([...CAPABILITY_FIELDS].sort(), expected);
  assert.equal(DESKTOP_WORKER_CAPABILITIES.http, true);
  assert.equal(DESKTOP_WORKER_CAPABILITIES.delegation_retired, true);
  for (const field of CAPABILITY_FIELDS) {
    if (field !== 'http' && field !== 'delegation_retired') {
      assert.equal(DESKTOP_WORKER_CAPABILITIES[field], false, field);
    }
  }
  assert.ok(Object.isFrozen(DESKTOP_WORKER_CAPABILITIES));
});

test('worker meta uses contract constants, real readiness and injected time/limits', async () => {
  const now = Date.parse('2026-01-02T03:04:05.000Z');
  const meta = await buildWorkerMeta({ storage: READY_STORAGE, now: () => now });

  assert.equal(meta.product_name, 'Code Party');
  assert.equal(meta.application_version, '0.2.0');
  assert.equal(meta.contract_version, '1.0');
  assert.equal(meta.server_time, '2026-01-02T03:04:05.000Z');
  assert.equal(meta.hub_instance_id, '55555555-5555-5555-5555-555555555555');
  assert.deepEqual(meta.ui_capabilities, []);
  assert.deepEqual(meta.protocol_support, []);
  assert.equal(meta.limits.page_default, 50);
  assert.equal(meta.limits.page_max, 100);
  assert.equal(meta.limits.team_members, 16);
  assert.equal(meta.limits.command_body_bytes, 64 * 1024 * 1024);
  assert.equal(meta.limits.attachment_bytes, 0);
  assert.equal(meta.limits.staged_total_bytes, 0);
  assert.equal(meta.entries.http, true);
  assert.equal(meta.entries.delegation_retired, true);
  assert.equal(meta.entries.live_permission_modes, false);
  assert.equal(meta.entries.event_stream, false);
});

test('probe command_body_bytes follows the adapter body limit', async () => {
  const meta = await buildWorkerMeta({ storage: READY_STORAGE, maxBodyBytes: 4096 });
  assert.equal(meta.limits.command_body_bytes, 4096);
});

test('worker meta fails instead of fabricating a probe when storage is unavailable', async () => {
  await assert.rejects(
    buildWorkerMeta({ storage: { getReadiness: async () => ({ ready: false, reason: 'starting' }) } }),
    (error) => error.code === 'INTERNAL_ERROR' && /not ready/.test(error.message),
  );
  await assert.rejects(() => buildWorkerMeta({ storage: null }), TypeError);
  await assert.rejects(
    buildWorkerMeta({ storage: READY_STORAGE, now: () => new Date('invalid') }),
    TypeError,
  );
  await assert.rejects(
    buildWorkerMeta({ storage: { getReadiness: async () => ({ ready: true }) } }),
    (error) => error.code === 'INTERNAL_ERROR' && /hub instance id/.test(error.message),
  );
  await assert.rejects(
    buildWorkerMeta({
      storage: { getReadiness: async () => ({ ready: true, hub_instance_id: 'not-a-guid' }) },
    }),
    (error) => error.code === 'INTERNAL_ERROR' && /hub instance id/.test(error.message),
  );
});

test('application info is the real build identity', () => {
  assert.deepEqual(buildWorkerApplicationInfo(), {
    product_name: 'Code Party',
    contract_version: '1.0',
  });
});

test('worker composition refuses a dispatcher or returns false for non-desktop paths', async () => {
  assert.throws(() => createDesktopWorkerOnRequest({}), TypeError);
  assert.throws(
    () => createDesktopWorkerOnRequest({ dispatcher: { dispatchRaw: 'not-a-function' } }),
    TypeError,
  );

  const onRequest = createDesktopWorkerOnRequest({
    dispatcher: { dispatchRaw: async () => ({ status: 200, body: null }) },
  });
  const handled = await onRequest({ url: '/health/ready' }, {}, {
    tenantId: '55555555-5555-5555-5555-555555555555',
    clientId: '11111111-1111-1111-1111-111111111111',
    storage: READY_STORAGE,
  });
  assert.equal(handled, false);
});
