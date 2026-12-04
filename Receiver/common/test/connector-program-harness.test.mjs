import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { Connector } from '../connector.mjs';

async function connect(configKey, kind) {
  const stateDir = await mkdtemp(path.join(tmpdir(), 'hh-connector-identity-'));
  const calls = [];
  const manager = {
    async maintenanceStateFor(identity) { calls.push(identity); return { active: false }; },
    async observeInstance() {},
    async releaseInstance() {},
  };
  const log = { warn() {}, info() {}, debug() {}, error() {} };
  const config = {
    harness: { kind, configKey },
    [configKey]: { executable: '/tmp/fixture-mcode' },
    hub: { baseUrl: 'http://127.0.0.1:1', token: 'synthetic' },
    poll: { backoffMs: [1] },
    stateDir,
    configFile: path.join(stateDir, 'config.json'),
    customEnv: { names: [], secretValues: [] },
  };
  const store = { dir: stateDir, installationId: 'installation', hubInstanceId: 'hub',
    snapshot: () => ({ queue: [] }) };
  const runtime = { setStore() {}, on() {}, options: {}, capabilities: {}, getPermissionMode: () => null };
  const connector = new Connector({
    config, log, hub: {}, store, runtime, maintenanceManager: manager,
  });
  return { connector, calls, cleanup: () => rm(stateDir, { recursive: true, force: true }) };
}

test('program maintenance identity uses the provider harness for a differing config section', async t => {
  const { connector, calls, cleanup } = await connect('minimax', 'minimax-code');
  t.after(cleanup);
  assert.deepEqual(connector.updateIdentity, { harness: 'mcode', executable: '/tmp/fixture-mcode' });
  await connector.programMaintenanceActive();
  assert.deepEqual(calls, [{ harness: 'mcode', executable: '/tmp/fixture-mcode' }]);
});

test('existing integrations keep the configuration section as the program harness', async t => {
  const { connector, calls, cleanup } = await connect('dsh', 'deepseek');
  t.after(cleanup);
  assert.equal(connector.updateIdentity.harness, 'dsh');
  await connector.programMaintenanceActive();
  assert.equal(calls[0].harness, 'dsh');
});
