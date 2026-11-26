// A test Hub on the same address, a fresh state directory and the receiver's own inbox.ack:
// none of them may make the receiver answer history it already handled.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';

const projectId = '11111111-1111-4111-8111-111111111111';
const agentId = '22222222-2222-4222-8222-222222222222';
const membershipId = '33333333-3333-4333-8333-333333333333';
const realHub = '44444444-4444-4444-8444-444444444444';
const testHub = '77777777-7777-4777-8777-777777777777';
const connectorId = '66666666-6666-4666-8666-666666666666';
const eventId = n => `55555555-5555-4555-8555-55555555555${n}`;
const SLEEP = ms => new Promise(resolve => setTimeout(resolve, ms));

const AGENT = `#!${process.execPath}
import { createInterface } from 'node:readline';
import { appendFileSync } from 'node:fs';
const send = (id, result) => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\\n');
createInterface({ input: process.stdin }).on('line', line => {
  const f = JSON.parse(line);
  if (f.method === 'initialize') send(f.id, { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: { close: {} } }, agentInfo: { name: 'synthetic', version: '0.0.1' } });
  else if (f.method === 'session/new') send(f.id, { sessionId: 's' + Date.now() });
  else if (f.method === 'session/close') send(f.id, {});
  else if (f.method === 'session/prompt') {
    appendFileSync(process.env.PROMPT_TRACE, JSON.stringify(f.params.prompt[0].text) + '\\n');
    setTimeout(() => send(f.id, { stopReason: 'end_turn' }), 20);
  }
}).on('close', () => process.exit(0));
`;

/** One state directory; each `start` is a receiver process against whatever Hub answers. */
async function harness() {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-hub-instance-'));
  const trace = path.join(dir, 'prompts.txt');
  const agent = path.join(dir, 'agent.mjs');
  await writeFile(agent, AGENT, { mode: 0o700 });
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
    dsh: { executable: agent, profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'work'), apiKeyEnv: 'SYNTHETIC_KEY', extraEnv: { SYNTHETIC_KEY: 'synthetic', PROMPT_TRACE: trace }, guard: 'off', guardTags: [] },
    poll: { inboxMs: 20, discoveryMs: 60000, backoffMs: [1], promptTimeoutMs: 5000, permissionTimeoutMs: 500 },
    stateDir: path.join(dir, 'state'),
  };
  const prompted = async () => (await readFile(trace, 'utf8').catch(() => '')).split('\n').filter(Boolean)
    .map(line => [1, 2, 3, 4].find(n => JSON.parse(line).includes(eventId(n).replaceAll('-', ''))));
  const until = async (check, ms = 8000) => {
    const deadline = Date.now() + ms;
    while (Date.now() < deadline) {
      if (await check()) return true;
      await SLEEP(20);
    }
    return false;
  };
  const start = async hub => createConnector({ config, hub, store: await Store.open(config.stateDir), log: { info() {}, warn() {}, error() {} } });
  return { config, prompted, until, start };
}

/**
 * A fake Hub. `pages` is a list of inbox pages, each a list of [n, acknowledged] pairs where
 * n picks the event (seq n). `reject` answers every authenticated read with 401.
 */
function fakeHub({ instance = realHub, pages = [[]], reject = false } = {}) {
  const hub = {
    commands: [],
    async loadContractVersion() { return '1.0'; },
    async meta() { return { contract_version: '1.0', hub_instance_id: instance, entries: {} }; },
    async get(route, query = {}) {
      if (reject) throw Object.assign(new Error('rejected'), { status: 401, code: 'UNAUTHENTICATED' });
      if (route === '/api/v1/projects') return { projects: [{ project_id: projectId, name: 'g', conversation_kind: 'direct' }] };
      if (route.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (route.endsWith('/participation/context')) return { project: { project_id: projectId, name: 'g', conversation_kind: 'direct' }, membership_id: membershipId, agent_id: agentId, connector_id: connectorId, context_version: 'v1', permissions: ['messages.send'] };
      if (route.endsWith('/snapshot')) return { event_cursor: 100 };
      if (route.endsWith('/inbox')) {
        const after = Number(query.after ?? 0);
        const index = pages.findIndex(page => page.some(([n]) => n > after));
        if (index < 0) return { items: [], next_cursor: null };
        const items = pages[index].filter(([n]) => n > after).map(([n, acknowledged]) => ({
          event_id: eventId(n), event_seq: n, event_type: 'message.created', entity_id: eventId(n), created_at: new Date().toISOString(),
          payload: JSON.stringify({ message_id: eventId(n), author_agent_id: null }), acknowledged_at: acknowledged ? new Date().toISOString() : null,
        }));
        return { items, next_cursor: index < pages.length - 1 ? String(items.at(-1).event_seq) : null };
      }
      if (route.includes('/messages/')) { const id = route.split('/').at(-1); return { message_id: id, thread_id: id, parent_message_id: null, author_agent_id: null, author_name: 'user', body: 'hello', kind: 'text' }; }
      if (route.includes('/actions/')) return { items: [{ counts_as_reply: true }] };
      throw new Error('unexpected route ' + route);
    },
    async command(project, operation, payload, key) {
      hub.commands.push({ operation, payload: structuredClone(payload), key });
      return { data: {} };
    },
  };
  return hub;
}

const acks = hub => hub.commands.filter(command => command.operation === 'inbox.ack');

test('a fresh state directory skips acknowledged history on every page and acknowledges what it handled', async () => {
  const h = await harness();
  const hub = fakeHub({ pages: [[[1, true]], [[2, true], [3, false]]] });
  const connector = await h.start(hub);
  try {
    assert.ok(await h.until(async () => acks(hub).some(ack => ack.payload.through_event_cursor === 3)), 'inbox.ack through seq 3');
    assert.deepEqual(await h.prompted(), [3], 'acknowledged history on the second page is not replayed');
    assert.equal(acks(hub).at(-1).key, `ack:${projectId}:3`);
  } finally {
    await connector.stop();
  }
});

test('a Hub that rejects the token cannot take over local progress', async () => {
  const h = await harness();
  const first = await h.start(fakeHub({ pages: [[[1, false], [2, false]]] }));
  assert.ok(await h.until(async () => (await h.prompted()).length === 2));
  await h.until(async () => (await Store.open(h.config.stateDir)).cursor(projectId) === 2);
  await first.stop();

  await assert.rejects(h.start(fakeHub({ instance: testHub, reject: true })), error => error.code === 'AUTH_REQUIRED');
  const store = await Store.open(h.config.stateDir);
  assert.equal(store.hubInstanceId, realHub);
  assert.equal(store.cursor(projectId), 2);
});

test('returning from a test Hub resumes the cursor instead of replaying history', async () => {
  const h = await harness();
  const first = await h.start(fakeHub({ pages: [[[1, false], [2, false]]] }));
  assert.ok(await h.until(async () => (await h.prompted()).length === 2));
  await h.until(async () => (await Store.open(h.config.stateDir)).cursor(projectId) === 2);
  await first.stop();

  // A test Hub with its own data directory that accepts the token.
  const test = await h.start(fakeHub({ instance: testHub }));
  await test.stop();

  // Back on the real Hub; nothing in its inbox carries acknowledged_at.
  const back = await h.start(fakeHub({ pages: [[[1, false], [2, false], [3, false]]] }));
  try {
    assert.ok(await h.until(async () => (await h.prompted()).length >= 3));
    await SLEEP(200);
    assert.deepEqual(await h.prompted(), [1, 2, 3], 'only the new message reaches the model');
    assert.equal((await Store.open(h.config.stateDir)).hubInstanceId, realHub);
  } finally {
    await back.stop();
  }
});
