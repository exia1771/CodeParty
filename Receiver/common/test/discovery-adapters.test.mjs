// Exercise the production config -> discovery adapter -> description -> announce path.
// Only the remote Hub and post-acceptance connector are synthetic; no native model starts.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm, unlink, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { loadConfig as loadCodex } from '../../codex-app-server/src/config.mjs';
import { loadConfig as loadClaude } from '../../claude-code/src/config.mjs';
import { loadConfig as loadAntigravity } from '../../antigravity/src/config.mjs';
import { loadConfig as loadDsh } from '../../dsh-acp/src/config.mjs';
import { DiscoveryReceiver as SharedDiscoveryAdapter } from '../../codex-app-server/src/discovery.mjs';
import { DiscoveryReceiver as DshDiscovery } from '../../dsh-acp/src/discovery.mjs';

const adapters = [
  { key: 'codex', directory: 'codex-app-server', name: 'Codex', entryType: 'codex-app-server', load: loadCodex, Receiver: SharedDiscoveryAdapter },
  { key: 'claude', directory: 'claude-code', name: 'Claude Code', entryType: 'claude-code', load: loadClaude, Receiver: SharedDiscoveryAdapter },
  { key: 'antigravity', directory: 'antigravity', name: 'Antigravity', entryType: 'antigravity', load: loadAntigravity, Receiver: SharedDiscoveryAdapter },
  { key: 'dsh', directory: 'dsh-acp', name: 'DeepSeek Harness', entryType: 'acp', load: loadDsh, Receiver: DshDiscovery },
];

for (const adapter of adapters) {
  test(`${adapter.directory} announces with its production config and default description`, { timeout: 3000 }, async t => {
    const dir = await mkdtemp(path.join(tmpdir(), 'receiver-discovery-adapter-'));
    let receiver, running;
    t.after(async () => {
      try {
        await receiver?.stop();
        await running?.catch(() => {});
      } finally {
        await rm(dir, { recursive: true, force: true });
      }
    });
    const raw = {
      hub: { base_url: 'http://synthetic.invalid', credential_env: 'SYNTHETIC_CREDENTIAL' },
      [adapter.key]: { executable: path.join(dir, 'unavailable-synthetic-harness'), home: path.join(dir, 'home'), workspace: path.join(dir, 'work') },
      state_dir: path.join(dir, 'state'),
      poll: { backoff_ms: [1] },
    };
    const file = path.join(dir, 'config.json');
    await writeFile(file, JSON.stringify(raw));
    const credential = 'hhr_' + 'c'.repeat(43);
    const config = await adapter.load(file, { HOME: dir, SYNTHETIC_CREDENTIAL: credential, DEEPSEEK_API_KEY: 'synthetic-key' });
    assert.equal(config.hub.mode, 'discovery');
    const calls = [], logs = [];
    const started = Promise.withResolvers();
    const log = Object.fromEntries(['info', 'warn', 'error', 'debug'].map(level => [level, (event, fields) => logs.push({ event, ...fields })]));
    receiver = new adapter.Receiver({
      config, log,
      hub: {
        async meta() { return { entries: { receiver_discovery: true } }; },
        async post(route, body) {
          assert.equal(route, '/api/v1/receivers/announce');
          calls.push(body);
          return { status: 'accepted', discovery_id: 'synthetic-discovery', agent_id: 'synthetic-agent', connector_id: 'synthetic-connector' };
        },
      },
      async createConnector({ config: acceptedConfig, store }) {
        started.resolve(acceptedConfig);
        return {
          async stop() {
            for (const name of ['connector.lock', 'connector.pid']) await unlink(path.join(store.dir, name)).catch(() => {});
            return 0;
          },
        };
      },
    });
    running = receiver.run();
    running.catch(started.reject);
    const acceptedConfig = await started.promise;
    const manifest = JSON.parse(await readFile(new URL(`../../${adapter.directory}/package.json`, import.meta.url), 'utf8'));
    assert.equal(calls.length, 1);
    assert.equal(calls[0].harness.name, adapter.name);
    assert.deepEqual(calls[0].receiver, { name: adapter.directory, version: manifest.version });
    assert.equal(calls[0].entry_type, adapter.entryType);
    assert.equal(acceptedConfig.hub.token, calls[0].proposed_token);
    assert.ok(logs.some(line => line.event === 'discovery-accepted'));
    assert.equal(logs.some(line => line.event === 'discovery-retry'), false);
    assert.equal(JSON.stringify(logs).includes(credential), false);
    assert.equal(JSON.stringify(logs).includes(calls[0].proposed_token), false);
  });
}
