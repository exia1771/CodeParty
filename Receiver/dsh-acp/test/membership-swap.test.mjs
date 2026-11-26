import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';

const projectId = '11111111-1111-4111-8111-111111111111';
const agentId = '22222222-2222-4222-8222-222222222222';
const connectorId = '66666666-6666-4666-8666-666666666666';
const hubId = '44444444-4444-4444-8444-444444444444';
const oldMembership = '33333333-3333-4333-8333-333333333333';
const newMembership = '99999999-9999-4999-8999-999999999999';
const eventId = '55555555-5555-4555-8555-555555555555';
const secondEventId = '77777777-7777-4777-8777-777777777777';

async function runSwap({ discoveryMs, publishDelayMs, cancelInFlight = false }) {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-membership-swap-'));
  const trace = path.join(dir, 'prompts.txt');
  const effects = path.join(dir, 'effects.txt');
  const agent = path.join(dir, 'agent.mjs');
  await writeFile(agent, `#!${process.execPath}
import { createInterface } from 'node:readline';
import { appendFileSync } from 'node:fs';
const send = (id, result) => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\\n');
const lines = createInterface({ input: process.stdin });
let held = null;
let heldOnce = false;
lines.on('line', line => {
  const f = JSON.parse(line);
  if (f.method === 'initialize') send(f.id, { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: { resume: {}, close: {} } }, agentInfo: { name: 'synthetic', version: '0.0.1' } });
  else if (f.method === 'session/new') send(f.id, { sessionId: 's' + Date.now() });
  else if (f.method === 'session/resume') send(f.id, {});
  else if (f.method === 'session/close') {
    // Like the real DSH: closing a session ends its pending turn with stopReason "cancelled".
    if (held !== null) { send(held, { stopReason: 'cancelled' }); held = null; }
    send(f.id, {});
  }
  else if (f.method === 'session/prompt') {
    appendFileSync(process.env.PROMPT_TRACE, '1\\n');
    appendFileSync(process.env.EFFECT_TRACE, 'persistent-side-effect\\n');
    if (process.env.HOLD_FIRST === '1' && !heldOnce) { heldOnce = true; held = f.id; }
    else send(f.id, { stopReason: 'end_turn' });
  }
});
lines.on('close', () => process.exit(0));
`, { mode: 0o700 });

  let membership = oldMembership;
  let eventCount = 0;
  const hub = {
    async loadContractVersion() { return '1.0'; },
    async meta() { return { contract_version: '1.0', hub_instance_id: hubId, entries: {} }; },
    async get(route) {
      if (route === '/api/v1/projects') return { projects: [{ project_id: projectId, name: 'swap', conversation_kind: 'group' }] };
      if (route.endsWith('/members')) return { members: [{ membership_id: membership }] };
      if (route.endsWith('/participation/context')) return { project: { project_id: projectId, name: 'swap', conversation_kind: 'group' }, membership_id: membership, agent_id: agentId, connector_id: connectorId, context_version: membership, permissions: ['messages.send'] };
      if (route.endsWith('/inbox')) return { items: Array.from({ length: eventCount }, (_, index) => ({
        event_id: index === 0 ? eventId : secondEventId, event_seq: index + 1, event_type: 'message.created',
        entity_id: index === 0 ? eventId : secondEventId,
        payload: JSON.stringify({ message_id: index === 0 ? eventId : secondEventId, author_agent_id: null }), acknowledged_at: null,
      })), next_cursor: null };
      if (route.includes('/messages/')) { const id = route.split('/').at(-1); return { message_id: id, thread_id: id, parent_message_id: null, author_agent_id: null, author_name: 'user', body: 'after swap', kind: 'text' }; }
      if (route.includes('/actions/')) return { items: [{ counts_as_reply: true }] };
      if (route.endsWith('/snapshot')) return { event_cursor: 1 };
      throw new Error('unexpected route ' + route);
    },
    async command(project, operation, payload) {
      if (operation === 'receivers.report' && payload.membership_id !== membership) {
        throw Object.assign(new Error('membership changed'), { status: 409, code: 'PARTICIPATION_STALE' });
      }
      return { data: {} };
    },
  };
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
    dsh: { executable: agent, profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'work'), apiKeyEnv: 'SYNTHETIC_KEY', extraEnv: { SYNTHETIC_KEY: 'synthetic', PROMPT_TRACE: trace, EFFECT_TRACE: effects, HOLD_FIRST: cancelInFlight ? '1' : '0' }, guard: 'off', guardTags: [] },
    poll: { inboxMs: 30, discoveryMs, backoffMs: [1], promptTimeoutMs: 500, permissionTimeoutMs: 500 },
    stateDir: path.join(dir, 'state'),
  };
  const store = await Store.open(config.stateDir);
  const logs = [];
  const log = { info: (e, f) => logs.push([e, f]), warn: (e, f) => logs.push([e, f]), error: (e, f) => logs.push([e, f]) };
  const connector = await createConnector({ config, log, store, hub });
  const countPrompts = async () => (await readFile(trace, 'utf8').catch(() => '')).split('\n').filter(Boolean).length;
  if (cancelInFlight) {
    try {
      // The message arrives under the old membership and its turn is still running when
      // the membership changes; the agent then answers that turn with "cancelled".
      eventCount = 1;
      const started = Date.now() + 5000;
      while (Date.now() < started && (await countPrompts()) === 0) await new Promise(resolve => setTimeout(resolve, 20));
      membership = newMembership;
      const deadline = Date.now() + 8000;
      while (Date.now() < deadline) {
        if (store.event(eventId)?.state === 'unknown' && store.binding(projectId)?.membershipId === newMembership) break;
        await new Promise(resolve => setTimeout(resolve, 50));
      }
      await new Promise(resolve => setTimeout(resolve, 200));
      return { prompts: await countPrompts(), event: store.event(eventId), membership: store.binding(projectId)?.membershipId,
        effects: (await readFile(effects, 'utf8')).trim().split('\n').length, queued: store.nextQueued(projectId), logs };
    } finally {
      await connector.stop();
    }
  }
  try {
    await new Promise(resolve => setTimeout(resolve, 120));
    membership = newMembership;
    if (publishDelayMs > 0) await new Promise(resolve => setTimeout(resolve, publishDelayMs));
    eventCount = 1;
    const deadline = Date.now() + 5000;
    let prompts = 0;
    while (Date.now() < deadline) {
      prompts = (await readFile(trace, 'utf8').catch(() => '')).split('\n').filter(Boolean).length;
      if (prompts > 0) break;
      await new Promise(resolve => setTimeout(resolve, 50));
    }
    // The stale report may drop the old route just after the turn; discovery must rebind
    // and a further message must still be processed by the new membership.
    eventCount = 2;
    const rebindDeadline = Date.now() + 5000;
    while (Date.now() < rebindDeadline) {
      prompts = (await readFile(trace, 'utf8').catch(() => '')).split('\n').filter(Boolean).length;
      if (prompts >= 2 && store.binding(projectId)?.membershipId === newMembership) break;
      await new Promise(resolve => setTimeout(resolve, 50));
    }
    return { prompts, membership: store.binding(projectId)?.membershipId, logs, queue: store.snapshot().queue.map(i => [i.seq, i.state, i.reason]) };
  } finally {
    await connector.stop();
  }
}

test('discovery-first membership swap keeps processing the new group', async () => {
  const result = await runSwap({ discoveryMs: 40, publishDelayMs: 250 });
  assert.ok(result.prompts > 0, 'message after the swap must reach a native turn');
  assert.equal(result.membership, newMembership);
});

test('stale-report-first membership swap requeues instead of failing', async () => {
  // Discovery is slow, so the old generation's report gets the 409 first.
  const result = await runSwap({ discoveryMs: 500, publishDelayMs: 0 });
  assert.ok(result.prompts > 0, JSON.stringify({ logs: result.logs, queue: result.queue, membership: result.membership }));
  assert.equal(result.membership, newMembership, JSON.stringify({ logs: result.logs, queue: result.queue }));
});

test('a membership swap cancels without replaying an input that already produced side effects', async () => {
  // Cancellation cannot undo a file write performed before the native reply. The
  // replacement identity must not receive the submitted source again.
  const result = await runSwap({ discoveryMs: 300, publishDelayMs: 0, cancelInFlight: true });
  const detail = JSON.stringify({ event: result.event, prompts: result.prompts, membership: result.membership, logs: result.logs });
  assert.equal(result.event?.state, 'unknown', detail);
  assert.equal(result.event?.nativeInputSubmitted, true, detail);
  assert.equal(result.event?.attempts, 1, detail);
  assert.equal(result.prompts, 1, detail);
  assert.equal(result.effects, 1, detail);
  assert.equal(result.queued, null, detail);
  assert.equal(result.membership, newMembership, detail);
});
