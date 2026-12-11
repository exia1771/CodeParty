import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { Connector } from '../connector.mjs';
import { MemorySettingsSync } from '../memory-settings-sync.mjs';
import { readMemorySettings } from '../memory-settings.mjs';

const UUID = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const instanceId = UUID(6);
const hubInstanceId = UUID(1);
const noop = () => {};
const scopes = { conversation: true, friend: false, global: true };

async function fixture(t, responses) {
  const stateDir = await mkdtemp(path.join(tmpdir(), 'connector-memory-settings-'));
  t.after(() => rm(stateDir, { recursive: true, force: true }));
  const posted = [];
  const connector = Object.create(Connector.prototype);
  connector.stopped = false;
  connector.memorySettingsEnabled = true;
  connector.instanceId = instanceId;
  connector.store = { dir: stateDir, hubInstanceId };
  connector.log = { warn: noop };
  connector.leaseValid = () => true;
  connector.frozenUntil = 0;
  connector.hub = { post: async (url, body) => { posted.push({ url, body }); return responses.shift() ?? { request: null }; } };
  connector.memorySettings = new MemorySettingsSync();
  connector.memorySettings.configure(true, instanceId);
  return { stateDir, hubInstanceId, posted, connector };
}

test('connector sync posts only switches and applies one Hub request', async t => {
  const request = { request_id: UUID(7), operation: 'update', expected_revision: 0, enabled: false, scopes,
    receiver_instance_id: instanceId, expires_at: new Date(Date.now() + 20_000).toISOString() };
  const f = await fixture(t, [{ request: null }, { request }, { request: null }]);
  await f.connector.syncMemorySettings();
  assert.equal(f.posted[0].url, '/api/v1/receiver-memory/settings/sync');
  assert.equal(f.posted[0].body.state.revision, 0);
  assert.equal(f.posted[0].body.state.enabled, true);
  await f.connector.syncMemorySettings();
  assert.equal(f.posted[1].body.state.revision, 0);
  assert.equal(f.posted[2].body.receipt.state, 'ready');
  assert.equal(f.posted[2].body.receipt.settings.enabled, false);
  assert.equal(JSON.stringify(f.posted).includes('synthetic note body'), false);
  const saved = await readMemorySettings(f);
  assert.equal(saved.revision, 1);
  assert.equal(saved.enabled, false);
});

test('Memory settings renews a stale lease and retries the same receipt without applying the update twice', async t => {
  const request = { request_id: UUID(7), operation: 'update', expected_revision: 0, enabled: false, scopes,
    receiver_instance_id: instanceId, expires_at: new Date(Date.now() + 20_000).toISOString() };
  const f = await fixture(t, []);
  let renewals = 0;
  f.connector.renew = options => { assert.deepEqual(options, { accountScoped: true }); renewals++; return true; };
  f.connector.hub.post = async (url, body) => {
    f.posted.push({ url, body });
    if (f.posted.length === 1) return { request };
    if (f.posted.length === 2) throw Object.assign(new Error('stale'), { status: 409, code: 'PARTICIPATION_STALE' });
    return { request: null };
  };
  await f.connector.syncMemorySettings();
  assert.equal(renewals, 1);
  assert.equal(f.posted.length, 3);
  assert.deepEqual(f.posted[1].body, f.posted[2].body);
  assert.equal((await readMemorySettings(f)).revision, 1);
});

test('Memory settings backs off after a repeated participation conflict and resumes after the backoff', async t => {
  const f = await fixture(t, []);
  let now = Date.now();
  let calls = 0;
  const errors = [];
  f.connector.memorySettings = new MemorySettingsSync({ now: () => now });
  f.connector.memorySettings.configure(true, instanceId);
  f.connector.renew = () => true;
  f.connector.log.warn = (...args) => errors.push(args);
  f.connector.hub.post = async () => {
    calls++;
    if (calls <= 4) throw Object.assign(new Error('stale'), { status: 409, code: 'PARTICIPATION_STALE' });
    return { request: null };
  };
  await f.connector.syncMemorySettings();
  await f.connector.syncMemorySettings();
  assert.equal(calls, 2);
  assert.deepEqual(errors, [['memory-settings-sync-failed', { code: 'PARTICIPATION_STALE', status: 409 }]]);
  now += 30_000;
  await f.connector.syncMemorySettings();
  assert.equal(calls, 4);
  assert.equal(errors.length, 1);
  now += 30_000;
  await f.connector.syncMemorySettings();
  assert.equal(calls, 5);
});

test('connector does not sync when the capability is absent', async t => {
  const f = await fixture(t, []);
  f.connector.memorySettingsEnabled = false;
  await f.connector.syncMemorySettings();
  assert.equal(f.posted.length, 0);
});
