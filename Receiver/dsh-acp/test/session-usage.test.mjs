import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';

const projectId = '11111111-1111-4111-8111-111111111111';
const agentId = '22222222-2222-4222-8222-222222222222';
const membershipId = '33333333-3333-4333-8333-333333333333';
const hubId = '44444444-4444-4444-8444-444444444444';
const connectorId = '66666666-6666-4666-8666-666666666666';
const eventIds = ['55555555-5555-4555-8555-555555555551', '55555555-5555-4555-8555-555555555552'];
const CREATED = 1792826945226;
// Cache text the receiver must never copy anywhere.
const CACHE_SECRET = 'FAKE-CACHE-TITLE-丙';
const SLEEP = ms => new Promise(resolve => setTimeout(resolve, ms));

const totals = (uncachedInputTokens = 0, outputTokens = 0, cacheReadTokens = 0, cacheWriteTokens = 0) =>
  ({ uncachedInputTokens, outputTokens, cacheReadTokens, cacheWriteTokens });
const T0 = totals(1000, 200, 5000, 0);
const T1 = totals(1100, 260, 5500, 0);
const T2 = totals(1300, 400, 6200, 0);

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
const plan = JSON.parse(process.env.CACHE_PLAN || '[]');
const createdAt = Number(process.env.CACHE_CREATED || 0);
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
    titleInput: { ver: 7, seq: 1, val: ${JSON.stringify(CACHE_SECRET)} },
  };
  if (spec.pressure) rows.contextPressure = { ver: 5, seq: spec.seq, val: { surfaceTokens: 100, contextWindow: spec.pressure.window, pressureTokens: spec.pressure.used, sampledSurfaceTokens: 90 } };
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
    const spec = plan[n] ?? null;
    if (spec) writeCache(f.params.sessionId, spec);
    const delay = Number(process.env.PROMPT_DELAY_MS || 0);
    setTimeout(() => {
      update(f.params.sessionId, { sessionUpdate: 'usage_update', used: 1000 + n, size: 128000 });
      send(f.id, { stopReason: 'end_turn' });
    }, delay);
  }
});
lines.on('close', () => process.exit(0));
`;

function cacheTextFor(spec, createdAt = CREATED) {
  const rows = {
    tokenUsage: { ver: 2, seq: spec.tokenSeq ?? spec.seq, val: { totals: spec.totals, last: { turn: spec.tokenTurn ?? spec.lastTurn, step: 1, buckets: spec.totals } } },
    turnBoundary: { ver: 2, seq: spec.seq, val: { openTurnStartSeq: null, lastStepStartSeq: spec.seq - 1, lastStepBoundary: { kind: 'end', seq: spec.seq - 1 }, lastTurn: spec.lastTurn } },
    titleInput: { ver: 7, seq: 1, val: CACHE_SECRET },
  };
  if (spec.pressure) rows.contextPressure = { ver: 5, seq: spec.seq, val: { surfaceTokens: 100, contextWindow: spec.pressure.window, pressureTokens: spec.pressure.used, sampledSurfaceTokens: 90 } };
  return JSON.stringify({ version: 7, record: { identity: { formatVersion: 4, createdAt, cwd: 'D:/fake/cwd' }, rows } });
}

async function harness({ entries = {}, plan = [], initial = null, delayMs = 0, resume = false } = {}) {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-session-usage-'));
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
    // A fresh object per call: the connector must re-read meta to see a changed switch.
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
        SYNTHETIC_KEY: 'synthetic', CACHE_PLAN: JSON.stringify(plan), CACHE_CREATED: String(CREATED),
        SESSION_COUNTER: path.join(dir, 'sessions.n'), PROMPT_COUNTER: path.join(dir, 'prompts.n'), PROMPT_DELAY_MS: String(delayMs),
      },
      guard: 'off', guardTags: [],
    },
    poll: { inboxMs: 30, discoveryMs: 60, backoffMs: [1], promptTimeoutMs: 5000, permissionTimeoutMs: 500 },
    stateDir: path.join(dir, 'state'),
  };
  const store = await Store.open(config.stateDir);
  // Seed a saved session so the connector takes the resume path on start.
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

const turnReported = h => h.lastReport()?.runtime?.turn != null && h.lastReport()?.activity !== 'responding';

const sessionUsage = (input, output, cached, source = 'dsh.session_projcache.tokenUsage.totals') => ({
  coverage: 'self',
  input_tokens: { value: input, quality: 'reported', source },
  output_tokens: { value: output, quality: 'reported', source },
  cached_input_tokens: { value: cached, quality: 'reported', source },
  reasoning_output_tokens: { value: null, quality: 'unknown', source: null },
});

test('the projection cache feeds session_usage, this turn and an exact context when the Hub declares it', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    initial: { seq: 10, lastTurn: 0, totals: T0, pressure: { used: 30000, window: 1000000 } },
    plan: [{ seq: 11, lastTurn: 1, totals: T1, pressure: { used: 34344, window: 1000000 } }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && h.lastReport()?.runtime?.usage?.coverage === 'self'), JSON.stringify(h.logs));
    const report = h.lastReport();
    assert.deepEqual(report.runtime.session_usage, sessionUsage(6600, 260, 5500));
    // This turn: +100 uncached, +60 output, +500 cache read; input is the sum of buckets.
    assert.deepEqual(report.runtime.usage, sessionUsage(600, 60, 500, 'dsh.session_projcache.tokenUsage.turn'));
    assert.deepEqual(report.runtime.context.used_tokens, { value: 34344, quality: 'reported', source: 'dsh.session_projcache.contextPressure' });
    assert.deepEqual(report.runtime.context.window_tokens, { value: 1000000, quality: 'reported', source: 'dsh.session_projcache.contextPressure' });
    assert.equal(report.runtime.context.basis, 'exact_window');
    assert.equal(report.runtime.model.id, 'deepseek-v4');
    // The cache's own text never leaves memory.
    const persisted = await readFile(path.join(h.config.stateDir, 'state.json'), 'utf8');
    for (const haystack of [JSON.stringify(h.logs), persisted, JSON.stringify(h.state.reports)]) {
      assert.ok(!haystack.includes(CACHE_SECRET), 'projection cache text leaked');
    }
  } finally {
    await h.connector.stop();
  }
});

test('without receiver_session_usage the older behaviour stays: no session_usage, unsupported usage, ACP context', async () => {
  const h = await harness({
    entries: { receiver_runtime: true },
    initial: { seq: 10, lastTurn: 0, totals: T0, pressure: { used: 30000, window: 1000000 } },
    plan: [{ seq: 11, lastTurn: 1, totals: T1, pressure: { used: 34344, window: 1000000 } }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && turnReported(h) && h.lastReport().runtime.context.used_tokens.value === 1000), JSON.stringify(h.logs));
    const report = h.lastReport();
    assert.equal(report.runtime.session_usage, undefined);
    assert.equal(report.runtime.usage.coverage, 'unsupported');
    assert.deepEqual(report.runtime.context.used_tokens, { value: 1000, quality: 'estimated', source: 'acp.usage_update' });
    assert.equal(report.runtime.context.basis, 'estimated_window');
  } finally {
    await h.connector.stop();
  }
});

test('a cache that never covers the turn leaves its usage out instead of borrowing old numbers', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    initial: { seq: 10, lastTurn: 0, totals: T0, pressure: { used: 30000, window: 1000000 } },
    plan: [null],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && turnReported(h) && h.lastReport().runtime.context.used_tokens.value === 1000), JSON.stringify(h.logs));
    const report = h.lastReport();
    // The token row could not prove this turn: no usage key at all, not a fake zero.
    assert.equal(report.runtime.usage, undefined);
    // Session totals stay at the last value the cache actually showed.
    assert.deepEqual(report.runtime.session_usage, sessionUsage(6000, 200, 5000));
    // A stale pressure snapshot must not replace this turn's ACP occupancy.
    assert.deepEqual(report.runtime.context.used_tokens, { value: 1000, quality: 'estimated', source: 'acp.usage_update' });
  } finally {
    await h.connector.stop();
  }
});

test('an unreadable cache changes nothing and does not fail the turn', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    initial: { seq: 10, lastTurn: 0, totals: T0, pressure: { used: 30000, window: 1000000 } },
    plan: [{ malformed: true }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && turnReported(h) && h.lastReport().runtime.context.used_tokens.value === 1000), JSON.stringify(h.logs));
    const report = h.lastReport();
    assert.equal(report.runtime.usage, undefined);
    assert.deepEqual(report.runtime.session_usage, sessionUsage(6000, 200, 5000));
  } finally {
    await h.connector.stop();
  }
});

test('a bucket that went backwards is not reported as this turn', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    initial: { seq: 10, lastTurn: 0, totals: T0 },
    plan: [{ seq: 11, lastTurn: 1, totals: totals(900, 190, 4900, 0) }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && turnReported(h) && h.lastReport().runtime.context.used_tokens.value === 1000), JSON.stringify(h.logs));
    assert.equal(h.lastReport().runtime.usage, undefined);
  } finally {
    await h.connector.stop();
  }
});

test('a resumed native session keeps its totals and attributes the next turn', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    initial: { seq: 10, lastTurn: 0, totals: T0, pressure: { used: 30000, window: 1000000 } },
    plan: [{ seq: 11, lastTurn: 1, totals: T1, pressure: { used: 34344, window: 1000000 } }],
    resume: true,
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && h.lastReport()?.runtime?.usage?.coverage === 'self'), JSON.stringify(h.logs));
    assert.ok(h.logs.some(([event, fields]) => event === 'session-ready' && fields.resumed === true), 'the saved session was resumed');
    const report = h.lastReport();
    assert.deepEqual(report.runtime.usage, sessionUsage(600, 60, 500, 'dsh.session_projcache.tokenUsage.turn'));
    assert.deepEqual(report.runtime.session_usage, sessionUsage(6600, 260, 5500));
  } finally {
    await h.connector.stop();
  }
});

test('a new native session drops the old totals and occupancy before anything is observed', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    initial: { seq: 10, lastTurn: 0, totals: T0, pressure: { used: 30000, window: 1000000 } },
    plan: [{ seq: 11, lastTurn: 1, totals: T1, pressure: { used: 34344, window: 1000000 } }, { seq: 20, lastTurn: 1, totals: T2, pressure: { used: 41000, window: 1000000 } }],
    // Keep the first prompt of the new session open long enough to observe its reset report.
    delayMs: 400,
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && h.lastReport()?.runtime?.usage?.coverage === 'self'), JSON.stringify(h.logs));
    assert.ok(h.lastReport().runtime.session_usage, 'the first session reported its totals');

    h.state.archived = true;
    assert.ok(await h.until(() => h.store.binding(projectId) === null), JSON.stringify(h.logs));
    const beforeRestore = h.state.reports.length;
    h.state.archived = false;
    h.state.events = 2;
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed'), JSON.stringify(h.logs));

    // While the new session's first turn was still running, a report carried the reset
    // runtime: no session totals and no old occupancy.
    const reset = h.state.reports.slice(beforeRestore).find(report => report.runtime && report.runtime.session_usage === undefined && report.activity === 'responding');
    assert.ok(reset, JSON.stringify(h.state.reports.slice(beforeRestore).map(report => ({ activity: report.activity, runtime: !!report.runtime, session: !!report.runtime?.session_usage }))));
    assert.equal(reset.runtime.context.used_tokens.value, null, 'old occupancy must not be presented as the new session');
    assert.equal(reset.runtime.context.used_tokens.quality, 'unknown');

    // The synthetic ACP agent reports 1000 + prompt index as its occupancy.
    assert.ok(await h.until(() => turnReported(h) && h.lastReport().runtime.context.used_tokens.value === 1001), JSON.stringify(h.state.reports.slice(-3)));
    const second = h.lastReport();
    // First turn of a brand-new session has no baseline, so this turn's counters stay out
    // (the new Hub gets no usage key), but the session totals come from the new cache.
    assert.equal(second.runtime.usage, undefined);
    assert.deepEqual(second.runtime.session_usage, sessionUsage(7500, 400, 6200));
  } finally {
    await h.connector.stop();
  }
});

test('a lagging token row cannot turn an unattributed turn into a zero', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    initial: { seq: 10, lastTurn: 0, totals: T0 },
    // The turn boundary row moved on, but the tokenUsage row is still the previous turn's.
    plan: [{ seq: 12, lastTurn: 1, tokenSeq: 10, tokenTurn: 0, totals: T0 }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && turnReported(h) && h.lastReport().runtime.context.used_tokens.value === 1000), JSON.stringify(h.logs));
    assert.equal(h.lastReport().runtime.usage, undefined, 'a stale token row is not a zero-token turn');
    assert.deepEqual(h.lastReport().runtime.session_usage, sessionUsage(6000, 200, 5000));
  } finally {
    await h.connector.stop();
  }
});

test('an advanced token row proves the turn even when its last.turn lags', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    initial: { seq: 10, lastTurn: 0, totals: T0 },
    plan: [{ seq: 11, lastTurn: 1, tokenSeq: 11, tokenTurn: 0, totals: T1 }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && h.lastReport()?.runtime?.usage?.coverage === 'self'), JSON.stringify(h.logs));
    assert.deepEqual(h.lastReport().runtime.usage, sessionUsage(600, 60, 500, 'dsh.session_projcache.tokenUsage.turn'));
  } finally {
    await h.connector.stop();
  }
});

test('a turn that really consumed nothing reports zero once the token row proves it', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_session_usage: true },
    initial: { seq: 10, lastTurn: 0, totals: T0 },
    plan: [{ seq: 11, lastTurn: 1, totals: T0 }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && h.lastReport()?.runtime?.usage?.coverage === 'self'), JSON.stringify(h.logs));
    // The token row moved on and the totals did not: this zero is real, not missing data.
    assert.deepEqual(h.lastReport().runtime.usage, sessionUsage(0, 0, 0, 'dsh.session_projcache.tokenUsage.turn'));
    assert.deepEqual(h.lastReport().runtime.session_usage, sessionUsage(6000, 200, 5000));
  } finally {
    await h.connector.stop();
  }
});

test('a Hub that enables receiver_session_usage after startup is picked up without a restart', async () => {
  const h = await harness({
    entries: { receiver_runtime: true },
    initial: { seq: 10, lastTurn: 0, totals: T0, pressure: { used: 30000, window: 1000000 } },
    plan: [
      { seq: 11, lastTurn: 1, totals: T1, pressure: { used: 34344, window: 1000000 } },
      { seq: 12, lastTurn: 2, totals: T2, pressure: { used: 41000, window: 1000000 } },
    ],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && turnReported(h) && h.lastReport().runtime.usage?.coverage === 'unsupported'), JSON.stringify(h.logs));
    assert.equal(h.lastReport().runtime.session_usage, undefined, 'the old Hub switch is still off');

    // The Hub adopts Phase 1 while the receiver is running.
    const callsBefore = h.state.metaCalls;
    h.state.entries.receiver_session_usage = true;
    assert.ok(await h.until(() => h.state.metaCalls >= callsBefore + 2), 'meta is re-read on the discovery poll');

    h.state.events = 2;
    assert.ok(await h.until(() => h.lastReport()?.runtime?.usage?.coverage === 'self'), JSON.stringify(h.logs));
    const report = h.lastReport();
    assert.deepEqual(report.runtime.session_usage, sessionUsage(7500, 400, 6200));
    assert.deepEqual(report.runtime.usage, sessionUsage(900, 140, 700, 'dsh.session_projcache.tokenUsage.turn'));
  } finally {
    await h.connector.stop();
  }
});
