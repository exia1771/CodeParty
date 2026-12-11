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

test('connector does not sync when the capability is absent', async t => {
  const f = await fixture(t, []);
  f.connector.memorySettingsEnabled = false;
  await f.connector.syncMemorySettings();
  assert.equal(f.posted.length, 0);
});
