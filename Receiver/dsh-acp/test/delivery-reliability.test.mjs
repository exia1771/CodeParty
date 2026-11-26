import { test, mock } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';

// Follow-ups that keep long work moving: plan continuations (budgeted, deferred behind a
// queue), turn-limit continuation, unpublished-reply reminder, background-task wake-up,
// lease recovery and ACP restart backoff. The synthetic agent records only prompt kinds.

const projectId = '11111111-1111-4111-8111-111111111111';
const agentId = '22222222-2222-4222-8222-222222222222';
const membershipId = '33333333-3333-4333-8333-333333333333';
const hubId = '44444444-4444-4444-8444-444444444444';
const connectorId = '66666666-6666-4666-8666-666666666666';
const eventIds = ['55555555-5555-4555-8555-555555555551', '55555555-5555-4555-8555-555555555552', '55555555-5555-4555-8555-555555555553'];
const SLEEP = ms => new Promise(resolve => setTimeout(resolve, ms));

const AGENT = `#!${process.execPath}
import { createInterface } from 'node:readline';
import { appendFileSync, readFileSync, writeFileSync } from 'node:fs';
const out = frame => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', ...frame }) + '\\n');
const send = (id, result) => out({ id, result });
const env = name => JSON.parse(process.env[name] || '[]');
const bump = file => { let n = 0; try { n = Number(readFileSync(file, 'utf8')); } catch {} writeFileSync(file, String(n + 1)); return n; };
const spawn = bump(process.env.SPAWNS);
if (process.env.CRASH && spawn > 0) process.exit(1);
const KINDS = [['继续当前任务清单', 'continuation'], ['刚才收到的定向协作消息', 'handoff'], ['你刚才这一轮的最终回答', 'reminder'],
  ['你在这一轮最后一次', 'reminder-after-send'], ['你之前启动的后台任务', 'wake'], ['上一轮因达到单轮', 'limit']];
const counters = {};
let pending = null;
const updates = (sessionId, list) => { for (const update of list ?? []) out({ method: 'session/update', params: { sessionId, update } }); };
const lines = createInterface({ input: process.stdin });
lines.on('line', line => {
  const f = JSON.parse(line);
  if (f.method === 'initialize') send(f.id, { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: { resume: {}, close: {} } }, agentInfo: { name: 'deepseek-harness-acp', version: '0.0.1' } });
  else if (f.method === 'session/new') send(f.id, { sessionId: 'sess-1' });
  else if (f.method === 'session/resume' || f.method === 'session/close') send(f.id, {});
  else if (f.id === 'perm-1' && !f.method) {
    writeFileSync(process.env.PERM_OUT, JSON.stringify(f.result?.outcome ?? null));
    updates(pending.sessionId, env('SOURCE_UPDATES')[0]);
    send(pending.id, { stopReason: 'end_turn' });
  } else if (f.method === 'session/prompt') {
    const text = f.params.prompt[0]?.text ?? '';
    const kind = KINDS.find(([prefix]) => text.startsWith(prefix))?.[1] ?? 'source';
    const n = counters[kind] = (counters[kind] ?? -1) + 1;
    // Only the kind, plus whether the prompt said newer input is already queued.
    appendFileSync(process.env.TRACE, kind + (kind === 'source' && text.includes('较新事项已在排队') ? ':queued' : '') + '\\n');
    if (process.env.CRASH) process.exit(0);
    if (kind === 'continuation') { updates(f.params.sessionId, env('CONT_UPDATES')[n]); send(f.id, { stopReason: 'end_turn' }); return; }
    if (kind !== 'source') { send(f.id, { stopReason: 'end_turn' }); return; }
    if (process.env.PERMISSION && n === 0) {
      pending = { id: f.id, sessionId: f.params.sessionId };
      updates(f.params.sessionId, [{ sessionUpdate: 'tool_call', toolCallId: 'perm-call', title: 'FAKE tool', kind: 'other', status: 'pending' }]);
      out({ id: 'perm-1', method: 'session/request_permission', params: { sessionId: f.params.sessionId, toolCall: { toolCallId: 'perm-call' },
        options: [{ optionId: 'allow-once', name: 'Allow', kind: 'allow_once' }, { optionId: 'reject-once', name: 'Reject', kind: 'reject_once' }] } });
      return;
    }
    updates(f.params.sessionId, env('SOURCE_UPDATES')[n]);
    setTimeout(() => {
      send(f.id, { stopReason: n === 0 && process.env.STOP_REASON || 'end_turn' });
      if (n === 0) setTimeout(() => updates(f.params.sessionId, env('LATE_UPDATES')), 250);
    }, 30);
  }
});
lines.on('close', () => process.exit(0));
`;

const todo = (id, steps) => [
  { sessionUpdate: 'tool_call', toolCallId: id, title: 'todo_write', kind: 'other', status: 'in_progress',
    rawInput: { todos: steps.map(([content, status]) => ({ content, status })) } },
  { sessionUpdate: 'tool_call_update', toolCallId: id, status: 'completed' },
];
const tool = (id, title) => [
  { sessionUpdate: 'tool_call', toolCallId: id, title, kind: 'other', status: 'in_progress', rawInput: {} },
  { sessionUpdate: 'tool_call_update', toolCallId: id, status: 'completed' },
];
const answer = { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'FAKE-ANSWER' } };

async function harness({ entries = { receiver_work: true }, source = [[]], continuations = [], late = [], stopReason = '',
  replied = true, permission = null, crash = false } = {}) {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-delivery-'));
  const agent = path.join(dir, 'agent.mjs');
  await writeFile(agent, AGENT, { mode: 0o700 });
  const state = { events: 0, entries, renew: 'ok', reports: 0 };
  const hub = {
    async loadContractVersion() { return '1.0'; },
    async meta() { return { contract_version: '1.0', hub_instance_id: hubId, entries: { ...state.entries } }; },
    async get(route) {
      if (route === '/api/v1/projects') return { projects: [{ project_id: projectId, name: 'g', conversation_kind: 'group' }] };
      if (route.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (route.endsWith('/participation/context')) return { project: { project_id: projectId, name: 'g', conversation_kind: 'group' },
        membership_id: membershipId, agent_id: agentId, connector_id: connectorId, context_version: membershipId, permissions: ['messages.send'] };
      if (route.endsWith('/inbox')) {
        return { items: eventIds.slice(0, state.events).map((id, index) => ({ event_id: id, event_seq: index + 1, event_type: 'message.created',
          entity_id: id, payload: JSON.stringify({ message_id: id, author_agent_id: null }), acknowledged_at: null })), next_cursor: null };
      }
      if (route.includes('/messages/')) { const id = route.split('/').at(-1); return { message_id: id, thread_id: id, parent_message_id: null, author_agent_id: null, author_name: 'synthetic', body: 'FAKE-REQUEST', kind: 'text' }; }
      if (route.includes('/interactions/')) return { state: 'answered', response: { decision: permission } };
      if (route.includes('/actions/')) return { items: replied ? [{ counts_as_reply: true }] : [] };
      if (route.endsWith('/snapshot')) return { event_cursor: eventIds.length };
      throw new Error('unexpected route ' + route);
    },
    async post(_route, body) { return { accepted: true, revision: body.revision }; },
    async command(_id, operation) {
      // Offline: every lease command fails; a conflict is answered to renewals.
      if ((operation === 'receivers.renew' || operation === 'receivers.report' && state.renew === 'network') && state.renew !== 'ok') {
        throw state.renew === 'conflict' ? Object.assign(new Error('conflict'), { status: 409, code: 'RECEIVER_CONFLICT' })
          : Object.assign(new Error('offline'), { code: 'NETWORK' });
      }
      if (operation === 'interactions.create') return { data: { interaction_id: '77777777-7777-4777-8777-777777777777' } };
      if (operation === 'receivers.report') state.reports += 1;
      return { data: {} };
    },
  };
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic-hub-token' },
    dsh: { executable: agent, profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'work'), apiKeyEnv: 'SYNTHETIC_KEY',
      extraEnv: { SYNTHETIC_KEY: 'synthetic', SOURCE_UPDATES: JSON.stringify(source), CONT_UPDATES: JSON.stringify(continuations),
        LATE_UPDATES: JSON.stringify(late), STOP_REASON: stopReason, TRACE: path.join(dir, 'trace'), SPAWNS: path.join(dir, 'spawns'),
        PERM_OUT: path.join(dir, 'permission'), ...(permission ? { PERMISSION: '1' } : {}), ...(crash ? { CRASH: '1' } : {}) },
      guard: 'off', guardTags: [] },
    poll: { inboxMs: 30, discoveryMs: 60, backoffMs: [1], promptTimeoutMs: 5000, permissionTimeoutMs: 2000 },
    stateDir: path.join(dir, 'state'),
  };
  const store = await Store.open(config.stateDir);
  const logs = [];
  const log = { info: (e, f) => logs.push([e, f]), warn: (e, f) => logs.push([e, f]), error: (e, f) => logs.push([e, f]) };
  const connector = await createConnector({ config, log, store, hub });
  const until = async (check, ms = 8000) => {
    const deadline = Date.now() + ms;
    while (Date.now() < deadline) { if (await check()) return true; await SLEEP(25); }
    return false;
  };
  const trace = async () => { try { return (await readFile(path.join(dir, 'trace'), 'utf8')).trim().split('\n').filter(Boolean); } catch { return []; } };
  const close = async () => { await connector.stop(); await rm(dir, { recursive: true, force: true }); };
  return { connector, store, state, logs, until, trace, dir, close };
}

const plan = [['Inspect', 'in_progress'], ['Fix', 'pending'], ['Verify', 'pending']];

test('DSH logs the first active ACP progress without an invented start acknowledgement', async () => {
  const priorTool = tool('PRIVATE_TOOL_ID', 'PRIVATE_TOOL_TITLE');
  const h = await harness({ source: [priorTool, [
    ...priorTool,
    { sessionUpdate: 'user_message_chunk', content: { type: 'text', text: 'PRIVATE_USER_ECHO' } },
    { sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: '' } },
    answer,
  ]] });
  try {
    h.state.events = 2;
    assert.ok(await h.until(() => h.logs.some(([event, fields]) => event === 'turn-done' && fields.eventId === eventIds[1])));
    for (const [index, kind] of ['tool', 'reply'].entries()) {
      const timeline = h.logs.filter(([, fields]) => fields?.eventId === eventIds[index]);
      const timing = timeline.filter(([event]) => event.startsWith('native-prompt-'));
      assert.deepEqual(timing.map(([event]) => event), ['native-prompt-first-progress', 'native-prompt-ended']);
      const [, progress] = timing[0];
      const [, ended] = timing[1];
      assert.equal(progress.kind, kind);
      assert.equal(ended.status, 'completed');
      assert.equal(ended.progressSeen, true);
      assert.ok(ended.elapsedMs >= progress.elapsedMs);
      assert.ok(timeline.some(([event]) => event === 'prompt-start'));
      assert.doesNotMatch(JSON.stringify(timeline), /PRIVATE_|FAKE-ANSWER|FAKE-REQUEST/);
    }
  } finally { await h.close(); }
});

test('DSH plan continuation repeats while the plan moves, up to the budget, and stops when a continuation makes no progress', async () => {
  for (const [name, continuations, expected] of [
    ['progress', [todo('c1', [['Inspect', 'completed'], ['Fix', 'in_progress'], ['Verify', 'pending']]),
      todo('c2', [['Inspect', 'completed'], ['Fix', 'completed'], ['Verify', 'in_progress']]),
      todo('c3', [['Inspect', 'completed'], ['Fix', 'completed'], ['Verify', 'in_progress'], ['Extra', 'pending']]),
      todo('c4', [['Inspect', 'completed'], ['Fix', 'completed'], ['Verify', 'completed'], ['Extra', 'in_progress']])], 3],
    ['stalled', [todo('c1', plan), todo('c2', plan)], 1],
    ['finished', [todo('c1', plan.map(([text]) => [text, 'completed']))], 1],
  ]) {
    const h = await harness({ source: [todo('t1', plan)], continuations });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'), name);
      await SLEEP(200);
      assert.deepEqual(await h.trace(), ['source', ...Array(expected).fill('continuation')], name);
    } finally { await h.close(); }
  }
});

test('DSH granted approval keeps the plan continuation; a rejected one stops it', async () => {
  for (const decision of ['approve', 'reject']) {
    const h = await harness({ source: [todo('t1', plan)], permission: decision });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'), decision);
      await SLEEP(200);
      assert.equal(JSON.parse(await readFile(path.join(h.dir, 'permission'), 'utf8')).optionId, decision === 'approve' ? 'allow-once' : 'reject-once');
      assert.deepEqual(await h.trace(), decision === 'approve' ? ['source', 'continuation'] : ['source'], decision);
    } finally { await h.close(); }
  }
});

test('DSH tells the model newer input is queued, and a plan continuation skipped for it is sent once the route is idle', async () => {
  const h = await harness({ source: [todo('t1', plan), []] });
  try {
    h.state.events = 2;
    assert.ok(await h.until(async () => (await h.trace()).length === 3));
    await SLEEP(300);
    assert.deepEqual(await h.trace(), ['source:queued', 'source', 'continuation']);
    assert.ok(h.logs.some(([event]) => event === 'plan-continuation-deferred'));
    assert.ok(h.logs.some(([event]) => event === 'idle-plan-continuation'));
  } finally { await h.close(); }
});

test('DSH a turn that hit a native turn limit continues once instead of failing', async () => {
  for (const stopReason of ['max_turn_requests', 'max_tokens']) {
    const h = await harness({ source: [[]], stopReason });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'), stopReason);
      await SLEEP(150);
      assert.deepEqual(await h.trace(), ['source', 'limit'], stopReason);
    } finally { await h.close(); }
  }
});

test('DSH reminds once when a directed turn answered only in the native session', async () => {
  for (const [name, source, replied, expected] of [
    ['nothing published', [[answer]], false, ['source', 'reminder']],
    ['answer after early send and more work', [[...tool('s1', 'harnesshub/messages_send'), ...tool('b1', 'bash'), answer]], true, ['source', 'reminder-after-send']],
    ['send was the last tool', [[...tool('b1', 'bash'), ...tool('s1', 'harnesshub/messages_send'), answer]], true, ['source']],
    ['no native answer', [tool('b1', 'bash')], false, ['source']],
  ]) {
    const h = await harness({ source, replied });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'), name);
      await SLEEP(200);
      assert.deepEqual(await h.trace(), expected, name);
    } finally { await h.close(); }
  }
});

const subagentStart = [
  { sessionUpdate: 'tool_call', toolCallId: 'sub-call', title: 'subagent', kind: 'other', status: 'in_progress', rawInput: { description: 'FAKE review' } },
  { sessionUpdate: 'tool_call_update', toolCallId: 'sub-call', status: 'completed', content: [{ type: 'content', content: { type: 'text', text: 'started subagent sub-1' } }] },
];
const subagentDone = { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'background job sub-1 (subagent: FAKE review) finished [status: completed]' } };

test('DSH background work that ends after the turn wakes the harness once; work that ended in the turn does not', async () => {
  for (const [name, source, late, expected] of [
    ['ended after the turn', [subagentStart], [subagentDone], ['source', 'wake']],
    ['ended in the turn', [[...subagentStart, subagentDone]], [], ['source']],
  ]) {
    const h = await harness({ entries: { receiver_work: true, receiver_background_tasks: true }, source, late });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'), name);
      await SLEEP(900);
      assert.deepEqual(await h.trace(), expected, name);
    } finally { await h.close(); }
  }
});

test('DSH a failed renewal waits for the next tick; a lease conflict freezes until a renewal succeeds', async () => {
  const realNow = Date.now.bind(Date);
  const realMonotonicNow = performance.now.bind(performance);
  let offset = 0;
  const now = mock.method(Date, 'now', () => realNow() + offset);
  const monotonicNow = mock.method(performance, 'now', () => realMonotonicNow() + offset);
  // The 30 s renew loop runs every 50 ms here.
  const realTimeout = globalThis.setTimeout;
  const timeout = mock.method(globalThis, 'setTimeout', (fn, ms, ...args) => realTimeout(fn, ms === 30000 ? 50 : ms, ...args));
  const h = await harness();
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'));
    h.state.renew = 'network';
    offset += 120000;
    h.state.events = 2;
    await SLEEP(400);
    assert.equal(h.store.event(eventIds[1])?.state, 'queued');
    assert.ok(!h.logs.some(([event]) => ['receiver-frozen', 'receiver-conflict'].includes(event)));
    h.state.renew = 'ok';
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed'), 'resumes after a transient failure');
    h.state.renew = 'conflict';
    offset += 120000;
    assert.ok(await h.until(() => h.logs.some(([event]) => event === 'receiver-conflict')));
    h.state.events = 3;
    await SLEEP(400);
    assert.notEqual(h.store.event(eventIds[2])?.state, 'completed');
    h.state.renew = 'ok';
    assert.ok(await h.until(() => h.store.event(eventIds[2])?.state === 'completed'), 'a later renewal lifts the conflict freeze');
    assert.ok(h.logs.some(([event]) => event === 'receiver-conflict-cleared'));
  } finally {
    await h.close();
    now.mock.restore();
    monotonicNow.mock.restore();
    timeout.mock.restore();
  }
});

test('DSH backs off between failed ACP restarts', async () => {
  const h = await harness({ crash: true });
  try {
    h.state.events = 1;
    assert.ok(await h.until(async () => (await h.trace()).length === 1));
    await SLEEP(4500);
    const spawns = Number(await readFile(path.join(h.dir, 'spawns'), 'utf8'));
    // 1 s, 2 s, then 4 s: two restarts in 4.5 s (retrying every second would make four).
    assert.ok(spawns >= 2 && spawns <= 3, `spawns=${spawns}`);
  } finally { await h.close(); }
});
