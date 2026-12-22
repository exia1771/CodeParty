import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';
import { UsageLedger } from '../../common/usage-ledger.mjs';

const projectId = '11111111-1111-4111-8111-111111111111';
const agentId = '22222222-2222-4222-8222-222222222222';
const membershipId = '33333333-3333-4333-8333-333333333333';
const hubId = '44444444-4444-4444-8444-444444444444';
const connectorId = '66666666-6666-4666-8666-666666666666';
const eventIds = ['55555555-5555-4555-8555-555555555551', '55555555-5555-4555-8555-555555555552',
  '55555555-5555-4555-8555-555555555553', '55555555-5555-4555-8555-555555555554'];
// Fixed fake thought text: it must reach receivers.thoughts and nowhere else.
const THOUGHT_A = 'FAKE-THOUGHT-甲乙';
const THOUGHT_B = 'FAKE-THOUGHT-丙丁';
const SLEEP = ms => new Promise(resolve => setTimeout(resolve, ms));

const AGENT = `#!${process.execPath}
import { createInterface } from 'node:readline';
import { appendFileSync, readFileSync, writeFileSync, mkdirSync } from 'node:fs';
const out = frame => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', ...frame }) + '\\n');
const send = (id, result) => out({ id, result });
const update = (sessionId, body) => out({ method: 'session/update', params: { sessionId, update: body } });
const model = JSON.stringify(['deepseek', 'deepseek-v4']);
const options = effort => [
  ...(process.env.NO_MODEL ? [] : [
    { id: 'model', category: 'model', type: 'select', currentValue: model, options: [{ group: 'deepseek', name: 'DeepSeek', options: [{ value: model, name: 'DeepSeek V4' }] }] },
  ]),
  { id: 'reasoning_effort', category: 'thought_level', type: 'select', currentValue: effort, options: [{ value: '', name: 'Provider default' }, { value: 'high', name: 'High' }] },
];
const plan = process.env.PROMPT_PLAN.split(',');
const counter = process.env.PROMPT_TRACE + '.n';
const lines = createInterface({ input: process.stdin });
const writeUsage = (sessionId, n) => {
  if (!process.env.FAKE_CACHE_HOME) return;
  const dir = process.env.FAKE_CACHE_HOME + '/storages/session_projcache/sessions';
  mkdirSync(dir, { recursive: true });
  const totals = { uncachedInputTokens: 95 * n, outputTokens: 20 * n, cacheReadTokens: 900 * n, cacheWriteTokens: 5 * n };
  writeFileSync(dir + '/' + sessionId + '.json', JSON.stringify({ version: 7, record: { identity: { formatVersion: 4, createdAt: 100 }, rows: {
    tokenUsage: { ver: 2, seq: n * 10, val: { totals, last: { turn: n } } },
    turnBoundary: { ver: 2, seq: n * 10, val: { lastTurn: n, openTurnStartSeq: null, lastStepBoundary: { kind: 'end' } } }
  } } }));
};
let pending = null;
lines.on('line', line => {
  const f = JSON.parse(line);
  if (f.method === 'initialize') send(f.id, { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: { resume: {}, close: {} } }, agentInfo: { name: 'synthetic', version: '0.0.1' } });
  else if (f.method === 'session/new') { const sessionId = 's' + Date.now(); writeUsage(sessionId, 0); send(f.id, { sessionId, configOptions: options('') }); }
  else if (f.method === 'session/resume') send(f.id, { configOptions: options('') });
  else if (f.method === 'session/close') {
    appendFileSync(process.env.PROMPT_TRACE + '.close', f.params.sessionId + '\\n');
    if (pending !== null) { send(pending, { stopReason: 'cancelled' }); pending = null; }
    send(f.id, {});
  } else if (f.method === 'session/cancel') {
    if (pending !== null) { send(pending, { stopReason: 'cancelled' }); pending = null; }
  } else if (f.method === 'session/prompt') {
    let n = 0;
    try { n = Number(readFileSync(counter, 'utf8')); } catch {}
    writeFileSync(counter, String(n + 1));
    appendFileSync(process.env.PROMPT_TRACE, JSON.stringify(f.params.prompt[0].text) + '\\n');
    const step = plan[n] ?? 'ok';
    const sid = f.params.sessionId;
    if (step === 'exit') { setTimeout(() => process.exit(9), 400); return; }
    if (step === 'hang') { pending = f.id; return; }
    setTimeout(() => {
      writeUsage(sid, n + 1);
      update(sid, { sessionUpdate: 'agent_thought_chunk', messageId: 'x', content: { type: 'text', text: ${JSON.stringify(THOUGHT_A)} } });
      update(sid, { sessionUpdate: 'agent_thought_chunk', messageId: 'x', content: { type: 'text', text: ${JSON.stringify(THOUGHT_B)} } });
      update(sid, { sessionUpdate: 'agent_message_chunk', messageId: 'x', content: { type: 'text', text: 'hi' } });
      update(sid, { sessionUpdate: 'usage_update', used: 1000 + n, size: 128000 });
      update(sid, { sessionUpdate: 'config_option_update', configOptions: options('high') });
      if (step === 'error') out({ id: f.id, error: { code: -32603, message: 'synthetic failure' } });
      else send(f.id, { stopReason: step === 'cancel' ? 'cancelled' : 'end_turn' });
    }, 400);
  }
});
lines.on('close', () => process.exit(0));
`;

async function harness({ entries = {}, context = {}, plan = 'ok', promptTimeoutMs = 5000, discoveryMs = 60, prices = [], cacheUsage = false, noModel = false } = {}) {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-runtime-'));
  const trace = path.join(dir, 'prompts.txt');
  const agent = path.join(dir, 'agent.mjs');
  await writeFile(agent, AGENT, { mode: 0o700 });

  const state = { events: 0, archived: false, inboxReads: 0, reports: [], costPosts: [], usagePosts: [], usageAccepted: [],
    usageFailure: false, thoughts: [], thoughtCalls: 0, thoughtFailures: 0, thoughtFailureStatus: 500, context: { ...context } };
  const hub = {
    async loadContractVersion() { return '1.0'; },
    async meta() { return { contract_version: '1.0', hub_instance_id: hubId, entries }; },
    async post(url, body) {
      if (url === '/api/v1/receiver-usage/sync') {
        state.usagePosts.push(structuredClone(body));
        if (state.usageFailure) throw Object.assign(new Error('synthetic usage failure'), { status: 503, code: 'INTERNAL', retryable: true });
        const accepted = body.entries.map(entry => ({ entry_id: entry.entry_id }));
        state.usageAccepted.push(...accepted.map(item => item.entry_id));
        return { connector_id: connectorId, accepted };
      }
      if (url.endsWith('/receiver-work/sync')) return { accepted: true, revision: body.revision };
      assert.equal(url, '/api/v1/receiver-costs/sync');
      state.costPosts.push(structuredClone(body));
      return { connector_id: connectorId, accepted: body.scopes.map(scope => ({ scope_id: scope.scope_id, revision: scope.revision })) };
    },
    async get(route) {
      const gone = () => Object.assign(new Error('not found'), { status: 404, code: 'NOT_FOUND' });
      if (route === '/api/v1/projects') return { projects: state.archived ? [] : [{ project_id: projectId, name: 'g', conversation_kind: 'group' }] };
      if (state.archived && route.startsWith(`/api/v1/projects/${projectId}`)) {
        if (route.endsWith('/inbox')) state.inboxReads += 1;
        throw gone();
      }
      if (route.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (route.endsWith('/participation/context')) return { project: { project_id: projectId, name: 'g', conversation_kind: 'group' }, membership_id: membershipId, agent_id: agentId, connector_id: connectorId, context_version: 'v1', permissions: ['messages.send'], ...state.context };
      if (route.endsWith('/inbox')) {
        state.inboxReads += 1;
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
      if (operation === 'receivers.thoughts') {
        state.thoughtCalls += 1;
        if (state.thoughtFailures > 0) {
          state.thoughtFailures -= 1;
          throw Object.assign(new Error('refused'), { status: state.thoughtFailureStatus, code: state.thoughtFailureStatus === 409 ? 'IDEMPOTENCY_CONFLICT' : 'INTERNAL' });
        }
        state.thoughts.push(structuredClone(payload));
      }
      return { data: {} };
    },
  };
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
    prices,
    dsh: { executable: agent, profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'work'), apiKeyEnv: 'SYNTHETIC_KEY', extraEnv: { SYNTHETIC_KEY: 'synthetic', PROMPT_TRACE: trace, PROMPT_PLAN: plan }, guard: 'off', guardTags: [] },
    poll: { inboxMs: 30, discoveryMs, backoffMs: [1], promptTimeoutMs, permissionTimeoutMs: 500 },
    stateDir: path.join(dir, 'state'),
  };
  if (cacheUsage) config.dsh.extraEnv.FAKE_CACHE_HOME = config.dsh.home;
  if (noModel) config.dsh.extraEnv.NO_MODEL = '1';
  const store = await Store.open(config.stateDir);
  const logs = [];
  const log = { info: (e, f) => logs.push([e, f]), warn: (e, f) => logs.push([e, f]), error: (e, f) => logs.push([e, f]) };
  const connector = await createConnector({ config, log, store, hub });
  const prompts = async () => (await readFile(trace, 'utf8').catch(() => '')).split('\n').filter(Boolean).map(line => JSON.parse(line));
  const closes = async () => (await readFile(`${trace}.close`, 'utf8').catch(() => '')).split('\n').filter(Boolean);
  const until = async (check, ms = 8000) => {
    const deadline = Date.now() + ms;
    while (Date.now() < deadline) {
      if (await check()) return true;
      await SLEEP(30);
    }
    return false;
  };
  const lastReport = () => state.reports.at(-1);
  return { connector, store, state, logs, prompts, closes, until, lastReport, dir, config };
}

const settled = h => h.lastReport()?.activity !== 'responding' && h.lastReport()?.queue?.in_flight === 0;

test('DSH prices native disjoint cache buckets, persists estimates and suppresses extensions for old Hub', async () => {
  for (const enabled of [true, false]) {
    const h = await harness({ entries: { receiver_runtime: true, receiver_session_usage: true,
      receiver_cost_estimates: enabled, receiver_lifetime_costs: enabled }, cacheUsage: true, prices: [{ model_id: '["deepseek","deepseek-v4"]',
      currency: 'USD', input_per_million: '2', output_per_million: '4', cache_read_per_million: '0.2', cache_write_per_million: '3' }] });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && settled(h)));
      const first = h.lastReport().runtime;
      if (enabled) {
        assert.equal(first.cost_estimates.latest_turn.amounts[0].amount, '0.000465');
        assert.equal(first.cost_estimates.session.completeness, 'complete');
        assert.equal(first.usage.cache_write_input_tokens.value, 5);
      } else {
        assert.equal(first.cost_estimates, undefined);
        assert.equal(first.usage.cache_write_input_tokens, undefined);
      }
      h.state.events = 2;
      assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed' && settled(h)));
      const second = h.lastReport().runtime;
      if (enabled) {
        assert.equal(second.cost_estimates.session.amounts[0].amount, '0.00093');
        assert.equal(second.session_usage.cache_write_input_tokens.value, 10);
        const reloaded = await Store.open(h.store.dir);
        assert.equal(Object.values(reloaded.snapshot().costStates)[0].session.amounts[0].amount, '0.00093');
        assert.ok(await h.until(() => h.state.costPosts.filter(post => post.scopes.length).at(-1)?.scopes[0].estimate.amounts[0].amount === '0.00093'));
        await h.connector.stop();
        h.state.archived = true;
        const beforeRestart = h.state.costPosts.length;
        const restarted = await createConnector({ config: h.config, hub: h.connector.hub, store: await Store.open(h.store.dir),
          log: { info() {}, warn() {}, error() {} } });
        try {
          assert.deepEqual(h.state.costPosts.slice(beforeRestart).map(post => post.scopes.length), [0, 1]);
          assert.equal(h.state.costPosts.at(-1).scopes[0].estimate.amounts[0].amount, '0.00093');
          assert.equal((await h.prompts()).length, 2, 'synchronizing historical fees does not reopen native prompts');
        } finally { await restarted.stop(); }
      } else {
        assert.equal(h.store.snapshot().costStates, undefined);
        assert.equal(h.state.costPosts.length, 0);
      }
    } finally { await h.connector.stop(); }
  }
});

test('fresh DSH session reports its configured model and reasoning before any input', async () => {
  const h = await harness({ entries: { receiver_runtime: true } });
  try {
    assert.ok(await h.until(() => h.lastReport()?.runtime?.model?.id === 'deepseek-v4'), JSON.stringify(h.logs));
    const report = h.lastReport();
    assert.equal(report.session, 'ready');
    assert.equal(report.activity, 'idle');
    assert.deepEqual(report.runtime.model, { provider: 'deepseek', id: 'deepseek-v4', display_name: 'DeepSeek V4', basis: 'configured', source: 'acp.config_options' });
    assert.equal(report.runtime.reasoning.effort_raw, 'Provider default');
    assert.equal(report.runtime.reasoning.basis, 'configured');
    assert.equal(report.runtime.turn, null);
    assert.equal(report.runtime.context.used_tokens.value, null);
    assert.equal((await h.prompts()).length, 0);
  } finally {
    await h.connector.stop();
  }
});

test('DSH isolated default probe reads only model and effort without a native prompt', async () => {
  const h = await harness();
  try {
    assert.deepEqual(await h.connector.runtime.readNativeModelDefault(),
      { model: JSON.stringify(['deepseek', 'deepseek-v4']), reasoningEffort: '' });
    assert.equal((await h.prompts()).length, 0);
  } finally {
    await h.connector.stop();
  }
});

test('runtime, response time and thoughts are reported when the Hub offers them', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_thoughts: true },
    context: {
      role: { key: 'developer', display_name: '开发', prompt: '先读代码再动手。', version: 1 },
      agent_preferences: '回答尽量短。', agent_version: 4, show_thoughts: true,
    },
  });
  try {
    const sentAt = Date.now();
    h.state.events = 1;
    assert.ok(await h.until(() => h.state.reports.some(r => r.activity === 'responding')), 'responding is reported while the turn runs');
    const responding = h.state.reports.find(r => r.activity === 'responding');
    const since = Date.parse(responding.activity_since);
    assert.ok(since >= sentAt - 50 && since <= Date.now(), 'activity_since is when the prompt was sent');
    assert.ok(await h.until(() => h.state.thoughts.length === 1 && settled(h)), JSON.stringify(h.logs));

    const report = h.lastReport();
    assert.equal(report.activity, 'idle');
    assert.deepEqual(report.runtime.model, { provider: 'deepseek', id: 'deepseek-v4', display_name: 'DeepSeek V4', basis: 'configured', source: 'acp.config_options' });
    // config_option_update during the turn overwrote the session/new value.
    assert.deepEqual(report.runtime.reasoning, { effort_raw: 'high', basis: 'configured', source: 'acp.config_options' });
    assert.equal(report.runtime.context.used_tokens.value, 1000);
    assert.equal(report.runtime.context.used_tokens.quality, 'estimated');
    assert.equal(report.runtime.context.window_tokens.value, 128000);
    assert.equal(report.runtime.context.basis, 'estimated_window');
    assert.equal(report.runtime.usage.coverage, 'unsupported');
    assert.equal(report.runtime.usage.input_tokens.value, null);
    assert.ok(report.runtime.turn.duration_ms >= 350, JSON.stringify(report.runtime.turn));
    assert.ok(Date.parse(report.runtime.turn.ended_at) >= Date.parse(report.runtime.turn.started_at));

    const [thought] = h.state.thoughts;
    assert.deepEqual(thought, {
      membership_id: membershipId, action_id: 'e' + eventIds[0].replaceAll('-', ''),
      text: THOUGHT_A + THOUGHT_B, chunk_count: 2, truncated: false,
    });

    // A second turn after the role prompt changed says so; the first one did not.
    h.state.context.role = { ...h.state.context.role, prompt: '先写测试。', version: 2 };
    await SLEEP(150);
    h.state.events = 2;
    assert.ok(await h.until(async () => (await h.prompts()).length === 2 && h.state.thoughts.length === 2 && settled(h)));
    const [first, second] = await h.prompts();
    assert.match(first, /先读代码再动手。/);
    assert.match(first, /回答尽量短。/);
    assert.doesNotMatch(first, /已更新/);
    assert.match(second, /先写测试。/);
    assert.match(second, /角色提示词已更新/);
    assert.doesNotMatch(second, /补充已更新/);
    assert.equal(h.lastReport().runtime.context.used_tokens.value, 1001);

    // A subsequent source on the same native session carries only the role/profile
    // version reference; the user's unchanged text is not sent again.
    h.state.context.agent_version += 1;
    await SLEEP(150);
    h.state.events = 3;
    assert.ok(await h.until(async () => (await h.prompts()).length === 3 && h.state.thoughts.length === 3 && settled(h)));
    const third = (await h.prompts())[2];
    assert.match(third, /角色\/补充沿用当前版本/);
    assert.match(third, /版本 2/);
    assert.match(third, /participation_context/);
    assert.doesNotMatch(third, /先读代码再动手。|先写测试。|回答尽量短。/);
    assert.equal(h.lastReport().runtime.context.used_tokens.value, 1002);

    // The clear is an explicit update, not silence that would leave the native
    // conversation following a deleted role or supplement.
    h.state.context.role = null;
    h.state.context.agent_preferences = null;
    h.state.context.agent_version += 1;
    await SLEEP(150);
    h.state.events = 4;
    assert.ok(await h.until(async () => (await h.prompts()).length === 4 && h.state.thoughts.length === 4 && settled(h)));
    const fourth = (await h.prompts())[3];
    assert.match(fourth, /角色.*补充.*为空.*已清除/);
    assert.doesNotMatch(fourth, /先读代码再动手。|先写测试。|回答尽量短。/);
    assert.equal(h.lastReport().runtime.context.used_tokens.value, 1003);
  } finally {
    await h.connector.stop();
  }
  // Thought text and prompts stay out of logs and the state file.
  const persisted = await readFile(path.join(h.config.stateDir, 'state.json'), 'utf8');
  for (const haystack of [JSON.stringify(h.logs), persisted]) {
    assert.ok(!haystack.includes('FAKE-THOUGHT'), 'thought text leaked');
    assert.ok(!haystack.includes('先读代码再动手') && !haystack.includes('先写测试') && !haystack.includes('回答尽量短'), 'prompt text leaked');
  }
});

test('without the Hub entries nothing new is sent', async () => {
  const h = await harness({ entries: {}, context: { show_thoughts: true } });
  try {
    h.state.events = 1;
    assert.ok(await h.until(async () => (await h.prompts()).length === 1 && h.store.event(eventIds[0])?.state === 'completed' && settled(h)));
    await SLEEP(300);
    assert.ok(h.state.reports.length > 0);
    assert.ok(h.state.reports.every(r => r.runtime === undefined));
    assert.equal(h.state.thoughts.length, 0);
  } finally {
    await h.connector.stop();
  }
});

test('the friend switch off means no thoughts are sent', async () => {
  const h = await harness({ entries: { receiver_runtime: true, receiver_thoughts: true }, context: { show_thoughts: false } });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && settled(h)));
    await SLEEP(200);
    assert.equal(h.state.thoughts.length, 0);
    assert.ok(h.lastReport().runtime);
  } finally {
    await h.connector.stop();
  }
});

test('a failed thought submission is retried once, then dropped without blocking the next turn', async () => {
  const h = await harness({ entries: { receiver_thoughts: true }, context: { show_thoughts: true } });
  h.state.thoughtFailures = 3;
  try {
    h.state.events = 2;
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed' && settled(h)));
    await SLEEP(200);
    // Turn 1: two failures, dropped. Turn 2: one failure, then accepted.
    assert.equal(h.state.thoughts.length, 1);
    assert.equal(h.state.thoughts[0].action_id, 'e' + eventIds[1].replaceAll('-', ''));
    const dropped = h.logs.filter(([event]) => event === 'thoughts-dropped');
    assert.equal(dropped.length, 1);
    assert.ok(!JSON.stringify(h.logs).includes('FAKE-THOUGHT'));
  } finally {
    await h.connector.stop();
  }
});

test('a thought submission the Hub refused for good is not retried', async () => {
  const h = await harness({ entries: { receiver_thoughts: true }, context: { show_thoughts: true } });
  h.state.thoughtFailures = 1;
  h.state.thoughtFailureStatus = 409;
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && settled(h)));
    assert.ok(await h.until(() => h.logs.some(([event]) => event === 'thoughts-dropped')));
    await SLEEP(200);
    assert.equal(h.state.thoughtCalls, 1);
    assert.equal(h.state.thoughts.length, 0);
  } finally {
    await h.connector.stop();
  }
});

for (const [name, plan, extra] of [
  ['cancelled', 'cancel', {}],
  ['failed', 'error', {}],
  ['ended by the native process exiting', 'exit', {}],
]) {
  test(`responding is withdrawn when a turn is ${name}`, async () => {
    const h = await harness({ plan, ...extra });
    try {
      h.state.events = 1;
      assert.ok(await h.until(() => h.state.reports.some(r => r.activity === 'responding')));
      assert.ok(await h.until(() => ['failed', 'unknown'].includes(h.store.event(eventIds[0])?.state) && settled(h)),
        JSON.stringify({ last: h.lastReport(), event: h.store.event(eventIds[0]), logs: h.logs }));
      assert.notEqual(h.lastReport().activity, 'responding');
    } finally {
      await h.connector.stop();
    }
  });
}

test('long thinking ignores legacy deadlines and force heartbeat publishes unchanged responding status', async () => {
  const h = await harness({ plan: 'hang', promptTimeoutMs: 10 });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.state.reports.some(report => report.activity === 'responding')));
    await SLEEP(100);
    assert.equal(h.store.event(eventIds[0]).state, 'in_flight');
    const before = h.state.reports.length;
    await h.connector.heartbeat();
    assert.ok(h.state.reports.length > before);
    assert.equal(h.lastReport().activity, 'responding');
    assert.equal((await h.closes()).length, 0);
  } finally { await h.connector.stop(); }
});

test('an earlier failure does not hide the next turn as blocked', async () => {
  const h = await harness({ plan: 'error,ok' });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'failed' && h.lastReport()?.activity === 'blocked'));
    h.state.events = 2;
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed' && settled(h)));
    const after = h.state.reports.slice(h.state.reports.findIndex(r => r.activity === 'blocked'));
    assert.ok(after.some(r => r.activity === 'responding'), JSON.stringify(after.map(r => r.activity)));
    assert.equal(h.lastReport().activity, 'idle');
    assert.equal(h.lastReport().error, null);
  } finally {
    await h.connector.stop();
  }
});

test('an archived group is dropped on 404 instead of being retried', async () => {
  // Slow discovery, so the inbox 404 is what notices the archive (not a missing project).
  const h = await harness({ discoveryMs: 60000 });
  try {
    assert.ok(await h.until(() => h.state.inboxReads > 0 && h.store.binding(projectId)?.sessionId));
    const sessionId = h.store.binding(projectId).sessionId;
    h.state.archived = true;
    assert.ok(await h.until(() => h.store.binding(projectId) === null), JSON.stringify(h.logs));
    assert.ok(await h.until(async () => (await h.closes()).includes(sessionId)), 'native session closed');
    const reads = h.state.inboxReads;
    await SLEEP(400);
    assert.equal(h.state.inboxReads, reads, 'inbox is no longer polled');
    assert.equal(h.logs.filter(([event]) => event === 'project-gone').length, 1);
    assert.equal(h.logs.filter(([event]) => event === 'loop-error' || event === 'report-failed').length, 0);
  } finally {
    await h.connector.stop();
  }
});

test('a group restored after archiving is bound again and served by a single loop', async () => {
  const h = await harness({ entries: { receiver_runtime: true }, context: { agent_preferences: '回答尽量短。', agent_version: 1 } });
  try {
    assert.ok(await h.until(() => h.store.binding(projectId)?.sessionId));
    h.state.archived = true;
    assert.ok(await h.until(() => h.store.binding(projectId) === null));
    h.state.archived = false;
    const discovered = () => h.logs.filter(([event]) => event === 'project-discovered').length;
    assert.ok(await h.until(() => discovered() >= 2), JSON.stringify(h.logs));
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && settled(h)), JSON.stringify(h.logs));
    // One loop: inbox reads over a quiet window match a single 30 ms poller, and the turn ran once.
    const before = h.state.inboxReads;
    await SLEEP(600);
    const reads = h.state.inboxReads - before;
    assert.ok(reads <= 600 / 30 + 3, `inbox polled ${reads} times in 600 ms`);
    const prompts = await h.prompts();
    assert.equal(prompts.length, 1);
    // The restored route still carries the friend's extra prompt.
    assert.match(prompts[0], /回答尽量短。/);
    assert.ok(h.lastReport().runtime.model.id, 'the new session reported its model');
  } finally {
    await h.connector.stop();
  }
});

test('one completed DSH turn produces exactly one usage ledger entry with its actual model and turn counters', async () => {
  const h = await harness({ entries: { receiver_usage_ledger: true }, cacheUsage: true });
  try {
    const sentAt = Date.now();
    h.state.events = 1;
    assert.ok(await h.until(() => h.state.usagePosts.some(post => post.entries.length === 1)
      && h.store.event(eventIds[0])?.state === 'completed' && settled(h)), JSON.stringify(h.logs));
    const post = h.state.usagePosts.find(item => item.entries.length === 1);
    assert.equal(post.receiver_instance_id, h.connector.instanceId);
    assert.equal(post.entries.length, 1);
    const [entry] = post.entries;
    assert.equal(entry.entry_id, createHash('sha256').update(`${entry.session_key}:${entry.turn_key}`).digest('hex'));
    assert.match(entry.session_key, /^[a-f0-9]{64}$/);
    assert.match(entry.turn_key, /^[a-f0-9]{64}$/);
    assert.equal(entry.project_id, projectId);
    assert.equal(entry.membership_id, membershipId);
    assert.equal(entry.branch_id, null);
    assert.equal(entry.source_event_id, eventIds[0]);
    assert.equal(entry.activity_source_confirmed, undefined);
    assert.equal(entry.model.provider, 'deepseek');
    assert.equal(entry.model.model_id, 'deepseek-v4');
    assert.deepEqual(entry.usage, {
      coverage: 'self',
      input_tokens: { value: 1000, quality: 'reported', source: 'dsh.session_projcache.tokenUsage.turn' },
      output_tokens: { value: 20, quality: 'reported', source: 'dsh.session_projcache.tokenUsage.turn' },
      cached_input_tokens: { value: 900, quality: 'reported', source: 'dsh.session_projcache.tokenUsage.turn' },
      reasoning_output_tokens: { value: null, quality: 'unknown', source: null },
      cache_write_input_tokens: { value: 5, quality: 'reported', source: 'dsh.session_projcache.tokenUsage.turn' },
    });
    // Native completion time, not Hub receipt time, and not the session total.
    assert.ok(entry.occurred_at, JSON.stringify(entry));
    assert.ok(Date.parse(entry.occurred_at) >= sentAt && Date.parse(entry.occurred_at) <= Date.parse(entry.observed_at),
      JSON.stringify({ sentAt, occurred_at: entry.occurred_at, observed_at: entry.observed_at }));
    assert.equal(entry.cost, null);
    // Read the live ledger while it is running; reopen the file only after the
    // writer stops. Windows readers can otherwise block its atomic rename.
    assert.ok(await h.until(async () => await h.connector.usageLedger.count({ hubInstanceId: hubId, connectorId }) === 0));
    await h.connector.stop();
    const stored = await (await UsageLedger.open(h.store.dir)).snapshot();
    assert.equal(stored.entries.length, 0);
    const file = await readFile(path.join(h.store.dir, 'usage-ledger.json'), 'utf8');
    assert.ok(!file.includes('native-session') && !file.includes(eventIds[0]));
  } finally {
    await h.connector.stop();
  }
});

test('a capable Hub receives exact activity source proof for two native turns', async () => {
  const h = await harness({ entries: { receiver_usage_ledger: true, receiver_work: true, timeline_activities: true,
    activity_attributions: true, chat_activity_snapshots: true }, cacheUsage: true });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.state.usageAccepted.length === 1 && settled(h)));
    h.state.events = 2;
    assert.ok(await h.until(() => h.state.usageAccepted.length === 2 && settled(h)));
    const entries = h.state.usagePosts.flatMap(post => post.entries);
    assert.deepEqual(entries.map(entry => entry.source_event_id), eventIds.slice(0, 2));
    assert.ok(entries.every(entry => entry.activity_source_confirmed === true));
    assert.ok(entries.every(entry => entry.nativeTurnId === undefined));
  } finally {
    await h.connector.stop();
  }
});

test('each completed DSH turn is a per-turn delta, never the session cumulative total', async () => {
  const h = await harness({ entries: { receiver_usage_ledger: true }, cacheUsage: true });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && settled(h)
      && h.state.usageAccepted.length === 1));
    assert.ok(await h.until(async () => await h.connector.usageLedger.count({ hubInstanceId: hubId, connectorId }) === 0));
    h.state.events = 2;
    assert.ok(await h.until(() => h.store.event(eventIds[1])?.state === 'completed' && settled(h)
      && h.state.usageAccepted.length === 2), JSON.stringify(h.logs));
    const batches = h.state.usagePosts.filter(post => post.entries.length === 1).map(post => post.entries[0]);
    assert.equal(batches.length, 2);
    assert.deepEqual(batches.map(entry => entry.usage.input_tokens.value), [1000, 1000]);
    assert.deepEqual(batches.map(entry => entry.usage.output_tokens.value), [20, 20]);
    assert.deepEqual(batches.map(entry => entry.usage.cached_input_tokens.value), [900, 900]);
    assert.equal(batches[0].session_key, batches[1].session_key);
    assert.notEqual(batches[0].turn_key, batches[1].turn_key);
    assert.notEqual(batches[0].entry_id, batches[1].entry_id);
    assert.ok(await h.until(async () => await h.connector.usageLedger.count({ hubInstanceId: hubId, connectorId }) === 0));
    await h.connector.stop();
    assert.equal(await (await UsageLedger.open(h.store.dir)).count({ hubInstanceId: hubId, connectorId }), 0);
  } finally {
    await h.connector.stop();
  }
});

test('without receiver_usage_ledger the DSH runtime sends no usage sync and writes no ledger', async () => {
  const h = await harness({ entries: {}, cacheUsage: true });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.store.event(eventIds[0])?.state === 'completed' && settled(h)));
    await SLEEP(250);
    assert.equal(h.state.usagePosts.length, 0);
    const stored = await readFile(path.join(h.store.dir, 'usage-ledger.json'), 'utf8').catch(() => null);
    assert.equal(stored, null);
  } finally {
    await h.connector.stop();
  }
});

test('a pending usage entry survives a restart and is acknowledged exactly once without replaying the turn', async () => {
  const h = await harness({ entries: { receiver_usage_ledger: true }, cacheUsage: true });
  h.state.usageFailure = true;
  try {
    h.state.events = 1;
    assert.ok(await h.until(async () => h.store.event(eventIds[0])?.state === 'completed' && settled(h)
      && await h.connector.usageLedger.count({ hubInstanceId: hubId, connectorId }) === 1), JSON.stringify(h.logs));
    const pending = await h.connector.usageLedger.pending({ hubInstanceId: hubId, connectorId });
    assert.equal(pending.length, 1);
    const entryId = pending[0].entry_id;
    assert.ok(await h.until(() => h.state.usagePosts.some(post => post.entries[0]?.entry_id === entryId)));
    await h.connector.stop();
    assert.deepEqual((await (await UsageLedger.open(h.store.dir)).pending({ hubInstanceId: hubId, connectorId })).map(entry => entry.entry_id), [entryId]);

    h.state.usageFailure = false;
    const before = h.state.usageAccepted.length;
    const inboxReadsBeforeRestart = h.state.inboxReads;
    const reopenedStore = await Store.open(h.store.dir);
    const restarted = await createConnector({ config: h.config, hub: h.connector.hub, store: reopenedStore,
      log: { info() {}, warn() {}, error() {} } });
    try {
      assert.ok(await h.until(async () => await restarted.usageLedger.count({ hubInstanceId: hubId, connectorId }) === 0));
      assert.deepEqual(h.state.usageAccepted.slice(before), [entryId]);
      assert.ok(await h.until(() => h.state.inboxReads > inboxReadsBeforeRestart && settled(h)),
        'the restarted route must poll the inbox before checking for replay');
      assert.equal(reopenedStore.event(eventIds[0])?.state, 'completed');
      assert.equal((await h.prompts()).length, 1, 'restart must not replay the completed native turn');
      await SLEEP(150);
      assert.deepEqual(h.state.usageAccepted.slice(before), [entryId], 'ACK is not re-sent for a removed entry');
      await restarted.stop();
      assert.equal(await (await UsageLedger.open(h.store.dir)).count({ hubInstanceId: hubId, connectorId }), 0);
    } finally { await restarted.stop(); }
  } finally { await h.connector.stop(); }
});

test('a completed turn with no native model is still queued for the Hub unknown-model bucket', async () => {
  const h = await harness({ entries: { receiver_usage_ledger: true }, cacheUsage: true, noModel: true });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.state.usagePosts.some(post => post.entries.length === 1)
      && h.store.event(eventIds[0])?.state === 'completed' && settled(h)), JSON.stringify(h.logs));
    const [entry] = h.state.usagePosts.find(item => item.entries.length === 1).entries;
    assert.equal(entry.model, null);
    assert.equal(entry.usage.input_tokens.value, 1000);
    assert.equal(entry.usage.output_tokens.value, 20);
    assert.equal(entry.cost, null);
    assert.equal(entry.source_event_id, eventIds[0]);
  } finally {
    await h.connector.stop();
  }
});

test('per-turn cost is attached only when the native turn and configured price snapshot are both known', async () => {
  const h = await harness({
    entries: { receiver_runtime: true, receiver_cost_estimates: true, receiver_usage_ledger: true },
    cacheUsage: true,
    prices: [{ model_id: '["deepseek","deepseek-v4"]', currency: 'USD', input_per_million: '2',
      output_per_million: '4', cache_read_per_million: '0.2', cache_write_per_million: '3' }],
  });
  try {
    h.state.events = 1;
    assert.ok(await h.until(() => h.state.usagePosts.some(post => post.entries.length === 1)
      && h.store.event(eventIds[0])?.state === 'completed' && settled(h)), JSON.stringify(h.logs));
    const [entry] = h.state.usagePosts.find(item => item.entries.length === 1).entries;
    assert.equal(entry.cost.quality, 'estimated');
    assert.equal(entry.cost.completeness, 'complete');
    assert.equal(entry.cost.source, 'receiver.configured_prices');
    assert.equal(entry.cost.model_id, 'deepseek-v4');
    assert.equal(entry.cost.amounts[0].currency, 'USD');
    assert.equal(entry.cost.amounts[0].amount, '0.000465');
    assert.match(entry.cost.pricing_version, /^[a-f0-9]{64}$/);
  } finally {
    await h.connector.stop();
  }
});
