import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { MemorySettingsSync } from '../memory-settings-sync.mjs';
import { memorySettingsPath, readMemorySettings } from '../memory-settings.mjs';

const UUID = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const instanceId = UUID(9);
const hubInstanceId = UUID(1);
const scopes = { conversation: false, friend: false, global: true };
const request = overrides => ({
  request_id: UUID(7), operation: 'update', expected_revision: 0, enabled: false, scopes,
  receiver_instance_id: instanceId, expires_at: new Date(Date.now() + 20_000).toISOString(), ...overrides,
});

async function fixture(t, responses) {
  const stateDir = await mkdtemp(path.join(tmpdir(), 'memory-settings-sync-'));
  t.after(() => rm(stateDir, { recursive: true, force: true }));
  const posted = [];
  const hub = { post: async (url, body) => { posted.push({ url, body }); return responses.shift() ?? { request: null }; } };
  const worker = new MemorySettingsSync();
  worker.configure(true, instanceId);
  return { stateDir, hubInstanceId, posted, worker, hub };
}

test('the connector posts switches, applies one pending update and sends a receipt', async t => {
  const f = await fixture(t, [{ request: request() }, { request: null }]);
  await f.worker.sync(f);
  assert.equal(f.posted[0].url, '/api/v1/receiver-memory/settings/sync');
  assert.equal(f.posted[0].body.receiver_instance_id, instanceId);
  assert.equal(f.posted[0].body.state.revision, 0);
  assert.equal(f.posted[0].body.state.enabled, true);
  assert.equal(f.posted[1].body.receipt.state, 'ready');
  assert.equal(f.posted[1].body.receipt.settings.revision, 1);
  assert.equal(f.posted[1].body.receipt.settings.enabled, false);
  assert.deepEqual(f.posted[1].body.receipt.settings.scopes, scopes);
  const saved = await readMemorySettings(f);
  assert.equal(saved.revision, 1);
  assert.equal(saved.enabled, false);
  assert.equal(JSON.stringify(f.posted).includes('synthetic note body'), false);
});

test('the checked-in Hub wire request is accepted by the Node worker and produces a ready receipt', async t => {
  const wire = JSON.parse(await readFile(
    new URL('./fixtures/hub-memory-settings-request.json', import.meta.url), 'utf8'));
  const f = await fixture(t, [{ request: wire }, { request: null }]);
  await f.worker.sync(f);
  assert.equal(f.posted[0].url, '/api/v1/receiver-memory/settings/sync');
  assert.equal(f.posted[1].body.receipt.state, 'ready');
  assert.equal(f.posted[1].body.receipt.request_id, wire.request_id);
  assert.equal(f.posted[1].body.receipt.settings.enabled, false);
  assert.deepEqual(f.posted[1].body.receipt.settings.scopes, wire.scopes);
  const saved = await readMemorySettings(f);
  assert.equal(saved.revision, 1);
  assert.equal(saved.enabled, false);
  assert.deepEqual(saved.scopes, wire.scopes);
});

test('a stale expected revision fails the receipt without rewriting the file', async t => {
  const f = await fixture(t, [{ request: request({ expected_revision: 5 }) }, { request: null }]);
  await f.worker.sync(f);
  assert.equal(f.posted[0].body.state.revision, 0);
  assert.equal(f.posted[1].body.receipt.state, 'failed');
  assert.equal(f.posted[1].body.receipt.error_code, 'conflict');
  assert.equal((await readMemorySettings(f)).revision, 0);
});

test('a request for another receiver is refused as stale before any write', async t => {
  const f = await fixture(t, [{ request: request({ receiver_instance_id: UUID(8) }) }, { request: null }]);
  await f.worker.sync(f);
  assert.equal(f.posted[1].body.receipt.error_code, 'stale');
  assert.equal((await readMemorySettings(f)).revision, 0);
});

test('an expired request is not applied', async t => {
  const f = await fixture(t, [{ request: request({ expires_at: new Date(Date.now() - 1000).toISOString() }) }, { request: null }]);
  await f.worker.sync(f);
  assert.equal(f.posted[0].body.state.revision, 0);
  assert.equal(f.posted[1].body.receipt.state, 'failed');
  assert.equal(f.posted[1].body.receipt.error_code, 'stale');
  assert.equal((await readMemorySettings(f)).revision, 0);
});

test('a corrupt local switch file is reported instead of pretending defaults', async t => {
  const f = await fixture(t, [{ request: null }]);
  await mkdir(path.dirname(memorySettingsPath(f.stateDir, hubInstanceId)), { recursive: true });
  await writeFile(memorySettingsPath(f.stateDir, hubInstanceId), '{broken');
  await f.worker.sync(f);
  assert.equal(f.posted[0].body.error_code, 'corrupt');
  assert.equal(f.posted[0].body.state, undefined);
});

test('disabled sync never posts', async t => {
  const f = await fixture(t, [{ request: null }]);
  f.worker.configure(false, instanceId);
  await f.worker.sync(f);
  assert.equal(f.posted.length, 0);
});
