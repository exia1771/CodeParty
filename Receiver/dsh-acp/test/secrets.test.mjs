import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { loadConfig } from '../src/config.mjs';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';

async function configFile(dir, dsh) {
  const file = path.join(dir, 'config.json');
  await writeFile(file, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:1', token_env: 'TOKEN_OK' },
    dsh: { executable: '/bin/true', home: dir, ...dsh },
    state_dir: dir,
  }));
  return file;
}

test('api_key_source hub is rejected with a hint to store the key locally', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-hub-key-config-'));
  const file = await configFile(dir, { api_key_source: 'hub' });
  await assert.rejects(() => loadConfig(file, { TOKEN_OK: 'synthetic-token', DEEPSEEK_API_KEY: 'sk-synthetic' }),
    error => error.code === 'CONFIG_INVALID' && /"env"/.test(error.message) && /service\.sh dsh-acp secret/.test(error.message));
});

test('the model key must be set in the environment', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-env-key-config-'));
  const file = await configFile(dir, { api_key_source: 'env' });
  await assert.rejects(() => loadConfig(file, { TOKEN_OK: 'synthetic-token' }),
    error => error.code === 'CONFIG_INVALID' && /DEEPSEEK_API_KEY/.test(error.message));
  const config = await loadConfig(file, { TOKEN_OK: 'synthetic-token', DEEPSEEK_API_KEY: 'sk-synthetic' });
  assert.equal(config.dsh.apiKeyEnv, 'DEEPSEEK_API_KEY');
  assert.equal('apiKeySource' in config.dsh, false);
});

test('the environment key is injected into the native child, never logged, and no Hub secret is read', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-env-key-'));
  const trace = path.join(dir, 'trace.txt');
  const agent = path.join(dir, 'agent.mjs');
  await writeFile(agent, `#!${process.execPath}
import { createInterface } from 'node:readline';
import { appendFileSync } from 'node:fs';
const send = (id, result) => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\\n');
const lines = createInterface({ input: process.stdin });
lines.on('line', line => {
  const f = JSON.parse(line);
  if (f.method === 'initialize') {
    appendFileSync(process.env.KEY_TRACE, String((process.env.SYNTH_DSH_KEY ?? '').length));
    send(f.id, { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: { resume: {}, close: {} } }, agentInfo: { name: 'synthetic-agent', version: '9.9.9' } });
  } else if (f.method === 'session/new') send(f.id, { sessionId: 's1' });
  else if (f.method === 'session/close') send(f.id, {});
  else if (f.method === 'session/prompt') send(f.id, { stopReason: 'end_turn' });
});
lines.on('close', () => process.exit(0));
`, { mode: 0o700 });
  const logs = [];
  const routes = [];
  const hub = {
    async loadContractVersion() { return '1.0'; },
    async meta() { return { contract_version: '1.0', hub_instance_id: '44444444-4444-4444-8444-444444444444', entries: {} }; },
    async get(route) {
      routes.push(route);
      if (route === '/api/v1/projects') return { projects: [] };
      throw new Error('unexpected route ' + route);
    },
    async command() { return { data: {} }; },
  };
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
    dsh: { executable: agent, profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'work'),
      apiKeyEnv: 'SYNTH_DSH_KEY', extraEnv: { KEY_TRACE: trace }, guard: 'off', guardTags: [] },
    poll: { inboxMs: 50, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: 500, permissionTimeoutMs: 500 },
    stateDir: path.join(dir, 'state'),
  };
  const log = { info: (...args) => logs.push(JSON.stringify(args)), warn: (...args) => logs.push(JSON.stringify(args)), error: (...args) => logs.push(JSON.stringify(args)) };
  process.env.SYNTH_DSH_KEY = 'sk-synthetic';
  let connector;
  try {
    connector = await createConnector({ config, log, hub });
    assert.equal((await readFile(trace, 'utf8')).trim(), String('sk-synthetic'.length));
    assert.equal(logs.join('').includes('sk-synthetic'), false);
    assert.equal(routes.some(route => route.includes('/secrets/')), false);
  } finally {
    delete process.env.SYNTH_DSH_KEY;
    await connector?.stop();
  }
});

test('a missing environment key stops startup as auth_required', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-env-key-missing-'));
  const hub = {
    async loadContractVersion() { return '1.0'; },
    async meta() { return { contract_version: '1.0', entries: {} }; },
    async get(route) {
      if (route === '/api/v1/projects') return { projects: [] };
      throw new Error('unexpected route');
    },
    async command() { return { data: {} }; },
  };
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
    dsh: { executable: '/bin/true', profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'work'),
      apiKeyEnv: 'SYNTH_DSH_KEY_MISSING', extraEnv: {}, guard: 'off', guardTags: [] },
    poll: { inboxMs: 50, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: 500, permissionTimeoutMs: 500 },
    stateDir: path.join(dir, 'state'),
  };
  const store = await Store.open(path.join(dir, 'state'));
  await assert.rejects(() => createConnector({ config, log: { info() {}, warn() {}, error() {} }, store, hub }),
    error => error.code === 'AUTH_REQUIRED');
});
