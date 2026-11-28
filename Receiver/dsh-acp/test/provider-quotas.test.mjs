import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { msg } from '../../common/locale.mjs';
import { Store } from '../src/store.mjs';

const projectId = '11111111-1111-4111-8111-111111111111';
const agentId = '22222222-2222-4222-8222-222222222222';
const membershipId = '33333333-3333-4333-8333-333333333333';
const hubId = '44444444-4444-4444-8444-444444444444';
const connectorId = '66666666-6666-4666-8666-666666666666';
const eventId = '55555555-5555-4555-8555-555555555551';
const SLEEP = ms => new Promise(resolve => setTimeout(resolve, ms));

const AGENT = `#!${process.execPath}
import { createInterface } from 'node:readline';
import { appendFileSync } from 'node:fs';
const out = frame => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', ...frame }) + '\\n');
const send = (id, result) => out({ id, result });
const update = (sessionId, body) => out({ method: 'session/update', params: { sessionId, update: body } });
const models = [JSON.stringify(['alpha', 'shared']), JSON.stringify(['beta', 'shared'])];
const options = current => [
  { id: 'model', category: 'model', type: 'select', currentValue: current,
    options: [{ group: 'alpha', name: 'Alpha', options: [{ value: models[0], name: 'Alpha shared' }] },
      { group: 'beta', name: 'Beta', options: [{ value: models[1], name: 'Beta shared' }] }] },
  { id: 'reasoning_effort', category: 'thought_level', type: 'select', currentValue: 'high',
    options: [{ value: '', name: 'Provider default' }, { value: 'high', name: 'High' }] },
];
let current = models[0];
const lines = createInterface({ input: process.stdin });
lines.on('line', line => {
  const frame = JSON.parse(line);
  if (frame.method === 'initialize') send(frame.id, { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: { resume: {}, close: {} } }, agentInfo: { name: 'synthetic-provider', version: '0.0.1' } });
  else if (frame.method === 'session/new') send(frame.id, { sessionId: 's1', configOptions: options(current) });
  else if (frame.method === 'session/resume') send(frame.id, { configOptions: options(current) });
  else if (frame.method === 'session/set_config_option') {
    appendFileSync(process.env.SET_TRACE, JSON.stringify(frame.params) + '\\n');
    if (frame.params.configId === 'model') current = frame.params.value;
    send(frame.id, { configOptions: options(current) });
  } else if (frame.method === 'session/prompt') {
    update(frame.params.sessionId, { sessionUpdate: 'agent_message_chunk', messageId: 'm', content: { type: 'text', text: 'ok' } });
    setTimeout(() => send(frame.id, { stopReason: 'end_turn' }), 20);
  } else if (frame.method === 'session/close') send(frame.id, {});
  else if (frame.method === 'session/cancel') {}
});
lines.on('close', () => process.exit(0));
`;

function hub(entries, state) {
  return {
    async loadContractVersion() { return '1.0'; },
    async meta() { return { contract_version: '1.0', hub_instance_id: hubId, entries }; },
    async post(url, body) {
      if (url === '/api/v1/receiver-model-settings/sync') {
        state.modelPosts.push(structuredClone(body));
        return { connector_id: connectorId, receiver_instance_id: body.receiver_instance_id, catalog: body.catalog,
          revision: state.desired?.revision ?? 0, desired: state.desired ?? null };
      }
      if (url === '/api/v1/receiver-quotas/sync') {
        state.quotaPosts.push(structuredClone(body));
        return { connector_id: connectorId, accepted_observed_at: body.snapshot?.observed_at ?? null };
      }
      throw new Error('unexpected POST ' + url);
    },
    async get(route) {
      if (route === '/api/v1/projects') return { projects: [{ project_id: projectId, name: 'g', conversation_kind: 'group' }] };
      if (route.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (route.endsWith('/participation/context')) return { project: { project_id: projectId, name: 'g', conversation_kind: 'group' },
        membership_id: membershipId, agent_id: agentId, connector_id: connectorId, context_version: 'v1', permissions: ['messages.send'] };
      if (route.endsWith('/inbox')) return { items: state.events ? [{ event_id: eventId, event_seq: 1, event_type: 'message.created',
        entity_id: eventId, payload: JSON.stringify({ message_id: eventId, author_agent_id: null }), acknowledged_at: null }] : [], next_cursor: null };
      if (route.includes('/messages/')) return { message_id: eventId, thread_id: eventId, parent_message_id: null, author_agent_id: null,
        author_name: 'user', body: 'hello', kind: 'text' };
      if (route.includes('/actions/')) return { items: [{ counts_as_reply: true }] };
      if (route.endsWith('/snapshot')) return { event_cursor: 0 };
      throw new Error('unexpected GET ' + route);
    },
    async command(project, operation, payload) {
      if (operation === 'receivers.report') state.reports.push(structuredClone(payload));
      return { data: {} };
    },
  };
}

async function harness({ entries, models = [], quotas = null, state }) {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-provider-quota-'));
  const agent = path.join(dir, 'agent.mjs');
  const trace = path.join(dir, 'set.jsonl');
  await writeFile(agent, AGENT, { mode: 0o700 });
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
    models,
    ...(quotas ? { quotas } : {}),
    dsh: { executable: agent, profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'work'),
      apiKeyEnv: 'SYNTHETIC_KEY', extraEnv: { SYNTHETIC_KEY: 'SYNTHETIC_KEY_VALUE', SET_TRACE: trace }, guard: 'off', guardTags: [] },
    poll: { inboxMs: 30, discoveryMs: 60000, backoffMs: [1], promptTimeoutMs: 5000, permissionTimeoutMs: 500 },
    stateDir: path.join(dir, 'state'),
  };
  const store = await Store.open(config.stateDir);
  const connector = await createConnector({ config, log: { info() {}, warn() {}, error() {} }, store, hub: hub(entries, state) });
  const setCalls = async () => (await readFile(trace, 'utf8').catch(() => '')).split('\n').filter(Boolean).map(line => JSON.parse(line));
  const until = async (check, ms = 6000) => {
    const deadline = Date.now() + ms;
    while (Date.now() < deadline) { if (await check()) return true; await SLEEP(20); }
    return false;
  };
  return { connector, config, setCalls, until, dir };
}

test('the provider gate splits DSH model pairs, applies the Hub provider and echoes it in receipts', async () => {
  const state = { reports: [], modelPosts: [], quotaPosts: [], desired: null };
  // The Hub asks for beta/shared; the route is discovered after the first catalog sync.
  state.desired = { revision: 1, provider: 'beta', model_id: 'shared', reasoning_effort: 'high' };
  const h = await harness({ state, entries: { receiver_model_settings: true, receiver_model_providers: true, receiver_runtime: true },
    models: [
      { model_id: '["alpha","shared"]', reasoning_efforts: ['high'] },
      { model_id: '["beta","shared"]', reasoning_efforts: ['high'] },
    ] });
  try {
    assert.ok(await h.until(() => state.modelPosts.some(body => body.receipt?.state === 'applied')));
    const first = state.modelPosts[0];
    assert.equal(first.catalog.models.length, 2);
    assert.deepEqual(first.catalog.models.map(model => [model.provider, model.model_id]), [['alpha', 'shared'], ['beta', 'shared']]);
    assert.notEqual(first.catalog.version, undefined);
    // Native got exactly DSH's pair value for the Hub's provider, never the bare model id.
    assert.ok(await h.until(async () => (await h.setCalls()).some(call => call.configId === 'model')));
    assert.deepEqual((await h.setCalls()).find(call => call.configId === 'model').value, '["beta","shared"]');
    const applied = state.modelPosts.find(body => body.receipt?.state === 'applied');
    assert.equal(applied.receipt.provider, 'beta');
    assert.equal(applied.receipt.model_id, 'shared');
    // Runtime information carries the provider the native session actually runs.
    state.events = 1;
    assert.ok(await h.until(() => state.reports.some(report => report.runtime?.model?.provider === 'beta')));
  } finally { await h.connector.stop(); }
});

test('without the provider gate the old opaque catalog and request shape stay unchanged', async () => {
  const state = { reports: [], modelPosts: [], quotaPosts: [], desired: { revision: 1, model_id: '["alpha","shared"]', reasoning_effort: 'high' } };
  const h = await harness({ state, entries: { receiver_model_settings: true },
    models: [{ model_id: '["alpha","shared"]', reasoning_efforts: ['high'] }] });
  try {
    assert.ok(await h.until(() => state.modelPosts.length > 0));
    const body = state.modelPosts[0];
    assert.equal(body.catalog.models[0].model_id, '["alpha","shared"]');
    assert.equal('provider' in body.catalog.models[0], false);
    assert.equal(JSON.stringify(body).includes('"provider"'), false);
  } finally { await h.connector.stop(); }
});

test('quota sync publishes the DSH wallet balance at startup when the Hub offers the gate', async () => {
  const requests = [];
  const server = createServer((request, response) => {
    requests.push({ url: request.url, authorization: request.headers.authorization });
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.end(JSON.stringify({ is_available: true, balance_infos: [{ currency: 'CNY', total_balance: '12.50' }] }));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address();
  const state = { reports: [], modelPosts: [], quotaPosts: [], desired: null };
  const h = await harness({ state, entries: { receiver_quotas: true },
    quotas: { enabled: true, balanceUrl: `http://127.0.0.1:${port}/user/balance`, staleAfterSeconds: 900 } });
  try {
    assert.ok(await h.until(() => state.quotaPosts.length > 0));
    assert.equal(requests.length, 1);
    assert.equal(requests[0].url, '/user/balance');
    assert.equal(requests[0].authorization, 'Bearer SYNTHETIC_KEY_VALUE');
    const snapshot = state.quotaPosts[0].snapshot;
    assert.equal(snapshot.meters.length, 1);
    assert.deepEqual(snapshot.meters[0], { id: 'balance_cny', label: msg('余额', 'Balance'), kind: 'balance', unit: 'currency',
      currency: 'CNY', remaining: '12.5', quality: 'reported' });
    assert.equal(snapshot.error, undefined);
    assert.equal(snapshot.stale_after_seconds, 900);
  } finally { await h.connector.stop(); server.close(); }
});

test('a locally disabled quota clears the connector snapshot once when the Hub gate is on', async () => {
  const state = { reports: [], modelPosts: [], quotaPosts: [], desired: null };
  const h = await harness({ state, entries: { receiver_quotas: true }, quotas: { enabled: false } });
  try {
    assert.ok(await h.until(() => state.quotaPosts.length === 1));
    assert.equal(state.quotaPosts[0].snapshot, null);
  } finally { await h.connector.stop(); }
});

test('no quota gate means no balance request and no quota sync', async () => {
  const state = { reports: [], modelPosts: [], quotaPosts: [], desired: null, events: 0 };
  const h = await harness({ state, entries: {} });
  try {
    await SLEEP(150);
    assert.equal(state.quotaPosts.length, 0);
  } finally { await h.connector.stop(); }
});
