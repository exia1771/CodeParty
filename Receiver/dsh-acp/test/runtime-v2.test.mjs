import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';

// Phase 2: context composition from the projection cache, turn outcome from the ACP
// stopReason, and coarse tool activity from tool_call / tool_call_update. The synthetic
// agent below sends fixed fake titles/commands/results: none of them may reach a log,
// the state file or a report.
const projectId = '11111111-1111-4111-8111-111111111111';
const agentId = '22222222-2222-4222-8222-222222222222';
const membershipId = '33333333-3333-4333-8333-333333333333';
const hubId = '44444444-4444-4444-8444-444444444444';
const connectorId = '66666666-6666-4666-8666-666666666666';
const eventIds = ['55555555-5555-4555-8555-555555555551', '55555555-5555-4555-8555-555555555552', '55555555-5555-4555-8555-555555555553', '55555555-5555-4555-8555-555555555554'];
const CREATED = 1792826945226;
const TOOL_TITLE = 'FAKE-TOOL-TITLE-丁';
const TOOL_COMMAND = 'FAKE-COMMAND-丙';
const TOOL_RESULT = 'FAKE-RESULT-乙';
const CACHE_TITLE = 'FAKE-CACHE-TITLE-甲';
const SLEEP = ms => new Promise(resolve => setTimeout(resolve, ms));

const totals = (uncachedInputTokens = 0, outputTokens = 0, cacheReadTokens = 0, cacheWriteTokens = 0) =>
  ({ uncachedInputTokens, outputTokens, cacheReadTokens, cacheWriteTokens });
const T0 = totals(1000, 200, 5000, 0);
const T1 = totals(1100, 260, 5500, 0);
const T2 = totals(1300, 400, 6200, 0);
const BREAKDOWN = { systemTokens: 687, toolsTokens: 8922, messageTokens: 5701 };

const AGENT = `#!${process.execPath}
import { createInterface } from 'node:readline';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
const out = frame => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', ...frame }) + '\\n');
const send = (id, result) => out({ id, result });
const update = (sessionId, body) => out({ method: 'session/update', params: { sessionId, update: body } });
const model = JSON.stringify(['deepseek', 'deepseek-v4']);
const options = effort => [
  { id: 'model', category: 'model', type: 'select', currentValue: model, options: [{ group: 'deepseek', name: 'DeepSeek', options: [{ value: model, name: 'DeepSeek V4' }] }] },
  { id: 'reasoning_effort', category: 'thought_level', type: 'select', currentValue: effort, options: [{ value: '', name: 'Provider default' }, { value: 'high', name: 'High' }] },
];
const cachePlan = JSON.parse(process.env.CACHE_PLAN || '[]');
const toolPlan = JSON.parse(process.env.TOOL_PLAN || '[]');
const stopPlan = JSON.parse(process.env.STOP_PLAN || '[]');
const createdAt = Number(process.env.CACHE_CREATED || 0);
const promptDelay = Number(process.env.PROMPT_DELAY_MS || 0);
const TITLE = ${JSON.stringify(TOOL_TITLE)};
const COMMAND = ${JSON.stringify(TOOL_COMMAND)};
const RESULT = ${JSON.stringify(TOOL_RESULT)};
const CACHE_TITLE = ${JSON.stringify(CACHE_TITLE)};
const bump = file => {
  let n = 0;
  try { n = Number(readFileSync(file, 'utf8')); } catch {}
  writeFileSync(file, String(n + 1));
  return n;
};
const cacheFile = sid => path.join(process.env.DSH_HOME, 'storages', 'session_projcache', 'sessions', sid + '.json');
const cacheText = spec => {
  const rows = {
    tokenUsage: { ver: 2, seq: spec.tokenSeq ?? spec.seq, val: { totals: spec.totals, last: { turn: spec.tokenTurn ?? spec.lastTurn, step: 1, buckets: spec.totals } } },
    turnBoundary: { ver: 2, seq: spec.seq, val: { openTurnStartSeq: null, lastStepStartSeq: spec.seq - 1, lastStepBoundary: { kind: 'end', seq: spec.seq - 1 }, lastTurn: spec.lastTurn } },
    titleInput: { ver: 7, seq: 1, val: CACHE_TITLE },
  };
  if (spec.stats) rows.sessionStats = { ver: 1, seq: spec.seq, val: spec.stats };
  if (spec.pressure) rows.contextPressure = { ver: 5, seq: spec.seq, val: { surfaceTokens: 100, contextWindow: spec.pressure.window, pressureTokens: spec.pressure.used, sampledSurfaceTokens: 90 } };
  if (spec.breakdown) rows.contextBreakdown = { ver: spec.breakdownVer ?? 6, seq: spec.breakdownSeq ?? spec.seq, val: { breakdown: spec.breakdown } };
  return JSON.stringify({ version: 7, record: { identity: { formatVersion: 4, createdAt, cwd: 'D:/fake/cwd' }, rows } });
};
const writeCache = (sid, spec) => {
  mkdirSync(path.dirname(cacheFile(sid)), { recursive: true });
  writeFileSync(cacheFile(sid), spec.malformed ? '{ broken' : cacheText(spec));
};
const lines = createInterface({ input: process.stdin });
lines.on('line', line => {
  const f = JSON.parse(line);
  if (f.method === 'initialize') send(f.id, { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: { resume: {}, close: {} } }, agentInfo: { name: 'synthetic', version: '0.0.1' } });
  else if (f.method === 'session/new') { const n = bump(process.env.SESSION_COUNTER); send(f.id, { sessionId: 'sess-' + (n + 1), configOptions: options('high') }); }
  else if (f.method === 'session/resume') send(f.id, { configOptions: options('high') });
  else if (f.method === 'session/close') send(f.id, {});
  else if (f.method === 'session/prompt') {
    const n = bump(process.env.PROMPT_COUNTER);
    const spec = cachePlan[n] ?? null;
    if (spec) {
      const write = () => {
        writeCache(f.params.sessionId, spec);
        if (spec.notify) update(f.params.sessionId, { sessionUpdate: 'usage_update', used: 25000, size: 1000000 });
      };
      if (spec.writeAfterMs > 0) setTimeout(write, spec.writeAfterMs);
      else write();
    }
    let delay = 0;
    for (const event of toolPlan[n] ?? []) {
      delay = Math.max(delay, event.at ?? 0);
      setTimeout(() => {
        if (event.type === 'tool_call') {
          update(f.params.sessionId, {
            sessionUpdate: 'tool_call', toolCallId: event.id, kind: event.toolKind, status: event.status,
            title: TITLE, rawInput: { command: COMMAND }, content: [{ type: 'text', text: RESULT }],
          });
        } else {
          update(f.params.sessionId, { sessionUpdate: 'tool_call_update', toolCallId: event.id, kind: event.toolKind, status: event.status });
        }
      }, event.at ?? 0);
    }
    // null means the synthetic turn remains active until explicit control/stop.
    const stop = Object.hasOwn(stopPlan, n) ? stopPlan[n] : 'end_turn';
    if (stop !== null) setTimeout(() => send(f.id, { stopReason: stop }), delay + 10 + promptDelay);
  }
});
lines.on('close', () => process.exit(0));
`;

function cacheTextFor(spec, createdAt = CREATED) {
  const rows = {
    tokenUsage: { ver: 2, seq: spec.tokenSeq ?? spec.seq, val: { totals: spec.totals, last: { turn: spec.tokenTurn ?? spec.lastTurn, step: 1, buckets: spec.totals } } },
    turnBoundary: { ver: 2, seq: spec.seq, val: { openTurnStartSeq: null, lastStepStartSeq: spec.seq - 1, lastStepBoundary: { kind: 'end', seq: spec.seq - 1 }, lastTurn: spec.lastTurn } },
    titleInput: { ver: 7, seq: 1, val: CACHE_TITLE },
  };
  if (spec.stats) rows.sessionStats = { ver: 1, seq: spec.seq, val: spec.stats };
  if (spec.pressure) rows.contextPressure = { ver: 5, seq: spec.seq, val: { surfaceTokens: 100, contextWindow: spec.pressure.window, pressureTokens: spec.pressure.used, sampledSurfaceTokens: 90 } };
  if (spec.breakdown) rows.contextBreakdown = { ver: spec.breakdownVer ?? 6, seq: spec.breakdownSeq ?? spec.seq, val: { breakdown: spec.breakdown } };
  return JSON.stringify({ version: 7, record: { identity: { formatVersion: 4, createdAt, cwd: 'D:/fake/cwd' }, rows } });
}

async function harness({ entries = {}, cachePlan = [], toolPlan = [], stopPlan = [], initial = null, delayMs = 0, resume = false, promptTimeoutMs = 5000 } = {}) {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-runtime-v2-'));
  const home = path.join(dir, 'home');
  const agent = path.join(dir, 'agent.mjs');
  await writeFile(agent, AGENT, { mode: 0o700 });
  const sessionId = 'sess-1';
  if (initial) {
    const file = path.join(home, 'storages', 'session_projcache', 'sessions', `${sessionId}.json`);
    await mkdir(path.dirname(file), { recursive: true });
    await writeFile(file, cacheTextFor(initial));
  }

  const state = { events: 0, archived: false, reports: [], entries, metaCalls: 0 };
  const hub = {
    async loadContractVersion() { return '1.0'; },
    async meta() { state.metaCalls += 1; return { contract_version: '1.0', hub_instance_id: hubId, entries: { ...state.entries } }; },
    async get(route) {
      const gone = () => Object.assign(new Error('not found'), { status: 404, code: 'NOT_FOUND' });
      if (route === '/api/v1/projects') return { projects: state.archived ? [] : [{ project_id: projectId, name: 'g', conversation_kind: 'group' }] };
      if (state.archived && route.startsWith(`/api/v1/projects/${projectId}`)) throw gone();
      if (route.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (route.endsWith('/participation/context')) return { project: { project_id: projectId, name: 'g', conversation_kind: 'group' }, membership_id: membershipId, agent_id: agentId, connector_id: connectorId, context_version: 'v1', permissions: ['messages.send'] };
      if (route.endsWith('/inbox')) {
        return { items: eventIds.slice(0, state.events).map((id, index) => ({
          event_id: id, event_seq: index + 1, event_type: 'message.created', entity_id: id,
          payload: JSON.stringify({ message_id: id, author_agent_id: null }), acknowledged_at: null,
        })), next_cursor: null };
      }
      if (route.includes('/messages/')) { const id = route.split('/').at(-1); return { message_id: id, thread_id: id, parent_message_id: null, author_agent_id: null, author_name: 'user', body: 'hello', kind: 'text' }; }
      if (route.includes('/actions/')) return { items: [{ counts_as_reply: true }] };
      if (route.endsWith('/snapshot')) return { event_cursor: state.events };
      throw new Error('unexpected route ' + route);
    },
    async command(project, operation, payload) {
      if (operation === 'receivers.report') {
        if (state.archived) throw Object.assign(new Error('not found'), { status: 404, code: 'NOT_FOUND' });
        state.reports.push(structuredClone(payload));
      }
      return { data: {} };
    },
  };
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
    dsh: {
      executable: agent, profile: 'acp', home, workspace: path.join(dir, 'work'), apiKeyEnv: 'SYNTHETIC_KEY',
      extraEnv: {
        SYNTHETIC_KEY: 'synthetic', CACHE_PLAN: JSON.stringify(cachePlan), CACHE_CREATED: String(CREATED),
        TOOL_PLAN: JSON.stringify(toolPlan), STOP_PLAN: JSON.stringify(stopPlan),
        SESSION_COUNTER: path.join(dir, 'sessions.n'), PROMPT_COUNTER: path.join(dir, 'prompts.n'), PROMPT_DELAY_MS: String(delayMs),
      },
      guard: 'off', guardTags: [],
    },
    poll: { inboxMs: 30, discoveryMs: 60, backoffMs: [1], promptTimeoutMs, permissionTimeoutMs: 500 },
    stateDir: path.join(dir, 'state'),
  };
  const store = await Store.open(config.stateDir);
  if (resume) await store.setBinding(projectId, { membershipId, agentId, connectorId, contextVersion: 'v1', sessionId });
  const logs = [];
  const log = { info: (e, f) => logs.push([e, f]), warn: (e, f) => logs.push([e, f]), error: (e, f) => logs.push([e, f]) };
  const connector = await createConnector({ config, log, store, hub });
  const until = async (check, ms = 8000) => {
    const deadline = Date.now() + ms;
    while (Date.now() < deadline) {
      if (await check()) return true;
      await SLEEP(25);
    }
    return false;
  };
  const lastReport = () => state.reports.at(-1);
  return { connector, store, state, logs, until, lastReport, dir, config };
}

const reportText = h => JSON.stringify(h.state.reports);
const stateText = async h => readFile(path.join(h.config.stateDir, 'state.json'), 'utf8');

async function assertNoToolLeak(h) {
  const persisted = await stateText(h);
  for (const haystack of [JSON.stringify(h.logs), persisted, reportText(h)]) {
    for (const secret of [TOOL_TITLE, TOOL_COMMAND, TOOL_RESULT, CACHE_TITLE]) {
      assert.ok(!haystack.includes(secret), `a tool/cache text leaked: ${secret}`);
    }
  }
}

test('Phase 2 blocks reach the report only when receiver_runtime_v2 is declared', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_runtime_v2: true, receiver_session_usage: true },
    resume: true,
    initial: { seq: 10, lastTurn: 0, totals: T0, pressure: { used: 30000, window: 1000000 } },
    cachePlan: [{ seq: 11, lastTurn: 1, totals: T1, pressure: { used: 34344, window: 1000000 }, breakdown: BREAKDOWN }],
    toolPlan: [[
      { at: 0, type: 'tool_call', id: 't1', toolKind: 'execute', status: 'pending' },
      { at: 10, type: 'tool_call_update', id: 't1', toolKind: 'execute', status: 'in_progress' },
      { at: 20, type: 'tool_call', id: 't2', toolKind: 'read', status: 'completed' },
      { at: 300, type: 'tool_call_update', id: 't1', toolKind: 'execute', status: 'completed' },
    ]],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && h.lastReport()?.runtime?.turn != null), JSON.stringify(h.logs));
    const reports = h.state.reports.filter(report => report.runtime);

    // A snapshot taken while the turn was running shows the active tool, and its
    // observed_at is never earlier than active.since (the Hub rejects that).
    const running = reports.find(report => report.runtime.tools?.active);
    assert.ok(running, JSON.stringify(reports.map(report => report.runtime.tools)));
    assert.equal(running.runtime.tools.active.kind, 'shell');
    assert.ok(Date.parse(running.runtime.tools.active.since) <= Date.parse(running.runtime.observed_at));

    const report = h.lastReport();
    assert.deepEqual(report.runtime.context.breakdown, {
      system_tokens: { value: 687, quality: 'estimated', source: 'dsh.session_projcache.contextBreakdown' },
      tools_tokens: { value: 8922, quality: 'estimated', source: 'dsh.session_projcache.contextBreakdown' },
      message_tokens: { value: 5701, quality: 'estimated', source: 'dsh.session_projcache.contextBreakdown' },
    });
    assert.equal(report.runtime.turn.outcome, 'completed');
    assert.equal(report.runtime.tools.calls.value, 2);
    assert.equal(report.runtime.tools.failed.value, 0);
    assert.equal(report.runtime.tools.active, null);
    assert.deepEqual(report.runtime.tools.last.kind, 'shell');
    assert.equal(report.runtime.tools.last.status, 'completed');
    assert.ok(report.runtime.tools.last.duration_ms >= 200, 'the receiver measured the tool interval');
    assert.ok(report.runtime.tools.total_ms.value >= 200);
    // Phase 1 blocks coexist with the Phase 2 ones.
    assert.deepEqual(report.runtime.session_usage.input_tokens, { value: 6600, quality: 'reported', source: 'dsh.session_projcache.tokenUsage.totals' });
    await assertNoToolLeak(h);
  } finally {
    await h.connector.stop();
  }
});

test('without receiver_runtime_v2 the receiver keeps its Phase 1 report, with no new blocks', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    resume: true,
    initial: { seq: 10, lastTurn: 0, totals: T0, pressure: { used: 30000, window: 1000000 } },
    cachePlan: [{ seq: 11, lastTurn: 1, totals: T1, pressure: { used: 34344, window: 1000000 }, breakdown: BREAKDOWN }],
    toolPlan: [[
      { at: 0, type: 'tool_call', id: 't1', toolKind: 'execute', status: 'pending' },
      { at: 100, type: 'tool_call_update', id: 't1', toolKind: 'execute', status: 'completed' },
    ]],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && h.lastReport()?.runtime?.usage?.coverage === 'self'), JSON.stringify(h.logs));
    for (const report of h.state.reports) {
      if (!report.runtime) continue;
      assert.equal(Object.hasOwn(report.runtime.context, 'breakdown'), false);
      assert.equal(Object.hasOwn(report.runtime.turn ?? {}, 'outcome'), false);
      assert.equal(Object.hasOwn(report.runtime, 'tools'), false);
    }
    // The Phase 1 blocks are untouched.
    assert.deepEqual(h.lastReport().runtime.context.used_tokens, { value: 34344, quality: 'reported', source: 'dsh.session_projcache.contextPressure' });
    await assertNoToolLeak(h);
  } finally {
    await h.connector.stop();
  }
});

test('the four coarse stop reasons map to turn.outcome and an unlimited prompt has no invented terminal outcome', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_runtime_v2: true },
    cachePlan: [null, null, null, null],
    stopPlan: ['max_tokens', 'cancelled', 'refusal', 'end_turn'],
  });
  try {
    // Four queued events, one per stop reason: the drain loop answers each in order.
    h.state.events = 4;
    assert.ok(await h.until(() => eventIds.every(id => ['completed', 'failed'].includes(h.store.event(id)?.state))), JSON.stringify(h.logs));
    assert.ok(await h.until(() => new Set(h.state.reports.map(report => report.runtime?.turn?.outcome).filter(Boolean)).size === 4), JSON.stringify(h.logs));
    const outcomes = new Set(h.state.reports.map(report => report.runtime?.turn?.outcome).filter(Boolean));
    assert.deepEqual([...outcomes].sort(), ['blocked', 'cancelled', 'completed', 'max_tokens']);
  } finally {
    await h.connector.stop();
  }

  // A prompt that never answers remains active, regardless of legacy deadlines.
  const timedOut = await harness({
    entries: { receiver_runtime: true, receiver_runtime_v2: true },
    cachePlan: [null],
    stopPlan: [null],
    promptTimeoutMs: 150,
  });
  try {
    timedOut.state.events = 1;
    assert.ok(await timedOut.until(() => timedOut.lastReport()?.activity === 'responding'));
    await SLEEP(250);
    assert.equal(timedOut.store.event(eventIds[0]).state, 'in_flight');
    assert.notEqual(timedOut.lastReport()?.runtime?.turn?.outcome, 'error');
  } finally {
    await timedOut.connector.stop();
  }
});

test('a failed tool is counted once and each new turn starts tool activity from zero', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_runtime_v2: true },
    cachePlan: [
      { seq: 11, lastTurn: 1, totals: T1 },
      { seq: 12, lastTurn: 2, totals: T2 },
    ],
    toolPlan: [
      [
        { at: 0, type: 'tool_call', id: 't1', toolKind: 'search', status: 'pending' },
        { at: 50, type: 'tool_call_update', id: 't1', toolKind: 'search', status: 'failed' },
        { at: 60, type: 'tool_call_update', id: 't1', toolKind: 'search', status: 'failed' },
        { at: 70, type: 'tool_call', id: 't2', toolKind: 'fetch', status: 'pending' },
      ],
      [],
    ],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'
      && h.lastReport()?.runtime?.turn?.outcome === 'completed'
      && h.lastReport()?.runtime?.tools?.calls?.value === 2), JSON.stringify(h.logs));
    const first = h.lastReport().runtime.tools;
    assert.equal(first.failed.value, 1);
    assert.equal(first.last.kind, 'search');
    assert.equal(first.last.status, 'failed');
    // Timers are not exact: the receiver measures roughly the 50 ms between the frames.
    assert.ok(first.last.duration_ms >= 30 && first.last.duration_ms <= 120, `duration ${first.last.duration_ms}`);
    assert.equal(first.active, null, 'the turn ended, so nothing is shown as running');

    const boundary = Date.now();
    h.state.events = 2;
    const completedSecondReport = () => h.state.reports.find(report => report.runtime?.turn?.outcome === 'completed'
      && Date.parse(report.runtime.turn.started_at) >= boundary);
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed' && completedSecondReport()), JSON.stringify(h.logs));
    const second = completedSecondReport();
    assert.ok(second, 'the second turn reported');
    assert.deepEqual(second.runtime.tools, {
      calls: { value: 0, quality: 'reported', source: 'acp.tool_call' },
      failed: { value: 0, quality: 'reported', source: 'acp.tool_call' },
      total_ms: { value: 0, quality: 'estimated', source: 'receiver.tool_timing' },
      active: null,
      last: null,
    });
  } finally {
    await h.connector.stop();
  }
});

test('a new native session drops the previous tool activity and composition', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_runtime_v2: true, receiver_session_usage: true },
    cachePlan: [
      { seq: 11, lastTurn: 1, totals: T1, breakdown: BREAKDOWN },
      { seq: 20, lastTurn: 1, totals: T2, breakdown: BREAKDOWN, breakdownVer: 5 },
    ],
    toolPlan: [
      [{ at: 0, type: 'tool_call', id: 't1', toolKind: 'execute', status: 'pending' }],
      [],
    ],
    // The new session's first prompt stays open long enough to observe its reset report.
    delayMs: 400,
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'
      && h.lastReport()?.runtime?.tools?.calls?.value === 1
      && h.lastReport()?.runtime?.context?.breakdown), JSON.stringify(h.logs));
    assert.ok(h.lastReport().runtime.context.breakdown, 'the first session had a composition');

    h.state.archived = true;
    assert.ok(await h.until(() => h.store.binding(projectId) === null), JSON.stringify(h.logs));
    const beforeRestore = h.state.reports.length;
    h.state.archived = false;
    h.state.events = 2;
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed'), JSON.stringify(h.logs));
    const resetReport = h.state.reports.slice(beforeRestore).find(report => report.runtime?.turn === null);
    assert.ok(resetReport, JSON.stringify(h.state.reports.slice(beforeRestore).map(report => ({ activity: report.activity, runtime: !!report.runtime, turn: report.runtime?.turn ?? null, tools: report.runtime?.tools?.calls?.value ?? null }))));
    assert.equal(resetReport.runtime.tools.calls.value, 0, 'the old count is gone');
    assert.equal(resetReport.runtime.context.breakdown, undefined, 'the old composition is gone');

    // The second session's cache row has a wrong version: only the composition is missing.
    assert.ok(await h.until(() => h.state.reports.slice(beforeRestore).some(report => report.runtime?.turn != null)), JSON.stringify(h.logs));
    const settled = h.state.reports.slice(beforeRestore).find(report => report.runtime?.turn != null);
    assert.equal(settled.runtime.context.breakdown, undefined);
    assert.deepEqual(settled.runtime.session_usage.input_tokens, { value: 7500, quality: 'reported', source: 'dsh.session_projcache.tokenUsage.totals' });
  } finally {
    await h.connector.stop();
  }
});

test('a Hub that enables receiver_runtime_v2 after startup is picked up without a restart', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    resume: true,
    initial: { seq: 10, lastTurn: 0, totals: T0, pressure: { used: 30000, window: 1000000 } },
    cachePlan: [
      { seq: 11, lastTurn: 1, totals: T1, breakdown: BREAKDOWN },
      { seq: 12, lastTurn: 2, totals: T2, breakdown: BREAKDOWN },
    ],
    toolPlan: [
      [{ at: 0, type: 'tool_call', id: 't1', toolKind: 'execute', status: 'pending' }, { at: 20, type: 'tool_call_update', id: 't1', toolKind: 'execute', status: 'completed' }],
      [{ at: 0, type: 'tool_call', id: 't2', toolKind: 'read', status: 'pending' }, { at: 20, type: 'tool_call_update', id: 't2', toolKind: 'read', status: 'completed' }],
    ],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && h.lastReport()?.runtime?.turn != null), JSON.stringify(h.logs));
    assert.equal(h.lastReport().runtime.tools, undefined, 'the v2 switch is still off');
    assert.equal(Object.hasOwn(h.lastReport().runtime.turn, 'outcome'), false);

    // The Hub adopts Phase 2 while the receiver is running.
    const callsBefore = h.state.metaCalls;
    h.state.entries.receiver_runtime_v2 = true;
    assert.ok(await h.until(() => h.state.metaCalls >= callsBefore + 2), 'meta is re-read on the discovery poll');

    h.state.events = 2;
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed'
      && h.lastReport()?.runtime?.turn?.outcome === 'completed'
      && h.lastReport()?.runtime?.tools?.calls?.value === 1
      && h.lastReport()?.runtime?.context?.breakdown), JSON.stringify(h.logs));
    const report = h.lastReport();
    assert.deepEqual(report.runtime.tools.last, { kind: 'file_read', status: 'completed', duration_ms: report.runtime.tools.last.duration_ms });
    assert.equal(report.runtime.tools.last.kind, 'file_read');
    assert.equal(report.runtime.tools.failed.value, 0);
    assert.deepEqual(report.runtime.context.breakdown.tools_tokens, { value: 8922, quality: 'estimated', source: 'dsh.session_projcache.contextBreakdown' });
  } finally {
    await h.connector.stop();
  }
});

test('a composition is not taken from a cache that has not advanced yet', async () => {
  const OLD = { systemTokens: 1, toolsTokens: 2, messageTokens: 3 };
  const NEW = { systemTokens: 111, toolsTokens: 222, messageTokens: 333 };
  const h = await harness({
    // Without receiver_session_usage there is no token-turn proof; the composition must
    // still wait for the cache document itself to advance instead of reusing the old row.
    entries: { receiver_runtime: true, receiver_runtime_v2: true },
    resume: true,
    initial: { seq: 10, lastTurn: 0, totals: T0, breakdown: OLD },
    cachePlan: [{ seq: 11, lastTurn: 1, totals: T1, breakdown: NEW, writeAfterMs: 120 }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.lastReport()?.runtime?.context?.breakdown?.system_tokens?.value === 111), JSON.stringify(h.logs));
    assert.deepEqual(h.lastReport().runtime.context.breakdown.tools_tokens, { value: 222, quality: 'estimated', source: 'dsh.session_projcache.contextBreakdown' });
    assert.equal(h.lastReport().runtime.session_usage, undefined, 'the session usage switch is off');
  } finally {
    await h.connector.stop();
  }
});

test('DSH 0.3 cache flush without ACP usage notification refreshes breakdown and speed before completion', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_runtime_v2: true, receiver_session_usage: true,
      receiver_output_throughput: true, receiver_output_throughput_checkpoints: true },
    resume: true, delayMs: 2400,
    initial: { seq: 10, lastTurn: 0, totals: T0 },
    cachePlan: [{ seq: 11, lastTurn: 1, totals: T1, breakdown: BREAKDOWN, breakdownVer: 7,
      pressure: { used: 25010, window: 1000000 } }],
  });
  try {
    h.state.events = 1;
    const live = () => h.state.reports.find(r => r.runtime?.output_throughput?.timing_basis === 'turn_elapsed')?.runtime;
    assert.ok(await h.until(live));
    assert.equal(live().turn, null);
    assert.equal(live().context.breakdown.tools_tokens.value, BREAKDOWN.toolsTokens);
    assert.equal(live().usage, undefined);
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed'));
  } finally { await h.connector.stop(); }
});

test('live DSH reports carry call speed, session cache and context, falling back to a checkpoint without stats', async () => {
  const stats = (steps, decodeTokens, decodeMs) => ({ turns: 1, steps, llmMs: 4000, toolMs: 0, ttftMs: 100,
    ttftSteps: steps, decodeTokens, decodeMs });
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true, receiver_output_throughput: true,
      receiver_output_throughput_call: true, receiver_output_throughput_checkpoints: true },
    resume: true, delayMs: 750,
    initial: { seq: 10, lastTurn: 0, totals: T0, stats: stats(1, 200, 2000) },
    cachePlan: [
      { seq: 11, lastTurn: 1, totals: T1, stats: stats(2, 260, 2500), notify: true, pressure: { used: 25010, window: 1000000 } },
      { seq: 12, lastTurn: 2, totals: T2, notify: true },
    ],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.state.reports.some(r => r.runtime?.output_throughput?.scope === 'call')));
    const live = h.state.reports.find(r => r.runtime?.output_throughput?.scope === 'call').runtime;
    assert.equal(live.turn, null);
    assert.equal(live.usage, undefined);
    assert.equal(live.session_usage.cached_input_tokens.value, 5500);
    assert.equal(live.context.used_tokens.value, 25010);
    assert.equal(live.output_throughput.timing_basis, 'decode');
    assert.equal(live.output_throughput.output_tokens.value, 60);
    assert.equal(live.output_throughput.elapsed_ms.value, 500);
    assert.ok(await h.until(() => h.lastReport()?.runtime?.output_throughput?.timing_basis === 'turn_wall'));
    h.state.events = 2;
    assert.ok(await h.until(() => h.state.reports.some(r => r.runtime?.output_throughput?.timing_basis === 'turn_elapsed')));
    const next = h.state.reports.find(r => r.runtime?.output_throughput?.timing_basis === 'turn_elapsed').runtime;
    assert.equal(next.output_throughput.output_tokens.value, 140);
    assert.equal(next.output_throughput.elapsed_ms.quality, 'estimated');
    assert.equal(next.context.used_tokens.value, 25000);
    assert.equal(next.session_usage.cached_input_tokens.value, 6200);
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed'));
  } finally { await h.connector.stop(); }
});

test('DSH without a turn baseline keeps the last decode across usage-only refreshes', async () => {
  const snapshot = (seq, steps, output) => ({
    seq, lastTurn: 1, totals: totals(1000, output, 5000), pressure: { used: 25000 + seq, window: 1000000 },
    stats: { turns: 1, steps, llmMs: 4000, toolMs: 0, ttftMs: 100, ttftSteps: steps,
      decodeTokens: output, decodeMs: steps * 500 },
  });
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true, receiver_output_throughput: true,
      receiver_output_throughput_call: true, receiver_output_throughput_checkpoints: true },
    cachePlan: [{ ...snapshot(1, 1, 200), notify: true }], stopPlan: [null],
  });
  try {
    h.state.events = 1;
    const cacheFile = path.join(h.config.dsh.home, 'storages', 'session_projcache', 'sessions', 'sess-1.json');
    const refresh = async spec => {
      if (spec.seq > 1) await writeFile(cacheFile, cacheTextFor(spec));
      assert.ok(await h.until(() => h.lastReport()?.runtime?.context?.used_tokens?.value === spec.pressure.used));
      return h.lastReport().runtime.output_throughput;
    };
    assert.equal(await refresh(snapshot(1, 1, 200)), undefined);
    const first = await refresh(snapshot(2, 2, 260));
    assert.equal(first.timing_basis, 'decode');
    assert.equal(first.output_tokens.value, 60);
    assert.deepEqual(await refresh(snapshot(3, 2, 260)), first);
    const next = await refresh(snapshot(4, 3, 340));
    assert.notEqual(next.sample_id, first.sample_id);
    assert.equal(next.output_tokens.value, 80);
  } finally { await h.connector.stop(); }
});

test('output_throughput reaches the report only when receiver_output_throughput is declared', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    resume: true,
    initial: { seq: 10, lastTurn: 0, totals: T0 },
    cachePlan: [{ seq: 11, lastTurn: 1, totals: T1 }, { seq: 12, lastTurn: 2, totals: T2 }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && h.lastReport()?.runtime?.turn != null), JSON.stringify(h.logs));
    for (const report of h.state.reports) {
      if (report.runtime) assert.equal(Object.hasOwn(report.runtime, 'output_throughput'), false, 'the block was sent without the Hub switch');
    }

    const callsBefore = h.state.metaCalls;
    h.state.entries.receiver_output_throughput = true;
    assert.ok(await h.until(() => h.state.metaCalls >= callsBefore + 2), 'meta is re-read on the discovery poll');
    assert.equal(h.connector.outputThroughputReports, true, 'the connector did not adopt the throughput gate');

    const callBefore = h.state.metaCalls;
    h.state.entries.receiver_output_throughput_call = true;
    assert.ok(await h.until(() => h.state.metaCalls >= callBefore + 2), 'meta is re-read for the call-scope gate');
    assert.equal(h.connector.outputThroughputCall, true, 'the connector did not adopt the call-scope gate');

    h.state.events = 2;
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed'
      && h.lastReport()?.runtime?.output_throughput?.output_tokens?.value === T2.outputTokens - T1.outputTokens), JSON.stringify(h.logs));
    const sample = h.lastReport().runtime.output_throughput;
    assert.equal(sample.timing_basis, 'turn_wall');
    assert.equal(sample.scope, 'turn');
    assert.equal(sample.token_basis, 'main_loop_output');
    assert.equal(sample.output_tokens.value, T2.outputTokens - T1.outputTokens);
    assert.equal(sample.output_tokens.source, 'dsh.session_projcache.tokenUsage.turn');
    assert.ok(sample.elapsed_ms.value > 0);
    assert.equal(sample.elapsed_ms.source, 'receiver.turn_wall');
    assert.equal(typeof sample.sample_id, 'string');
    assert.ok(sample.sample_id.length > 0 && !sample.sample_id.includes('/'), 'the sample id is opaque');
  } finally {
    await h.connector.stop();
  }
});

test('a second turn without attributable cache counters does not reuse the first turn sample', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true, receiver_runtime_v2: true, receiver_output_throughput: true },
    resume: true,
    initial: { seq: 10, lastTurn: 0, totals: T0 },
    cachePlan: [{ seq: 11, lastTurn: 1, totals: T1 }, { malformed: true }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.lastReport()?.runtime?.output_throughput?.output_tokens?.value === T1.outputTokens - T0.outputTokens), JSON.stringify(h.logs));
    const firstObservedAt = h.lastReport().runtime.observed_at;

    h.state.events = 2;
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed'
      && h.lastReport()?.runtime?.turn?.outcome === 'completed'
      && h.lastReport()?.runtime?.observed_at !== firstObservedAt), JSON.stringify(h.logs));
    assert.equal(Object.hasOwn(h.lastReport().runtime, 'output_throughput'), false,
      'a turn without attributable counters reused the previous sample');
  } finally {
    await h.connector.stop();
  }
});
