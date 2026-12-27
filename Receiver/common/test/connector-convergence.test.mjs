// Cross-end consistency: the same Hub core must expose active_turn / in_flight while a
// background completion wakes the harness, and clear both after the wake-up turn ends.
// The native runtimes are synthetic, so this exercises the shared connector only.
import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtemp, mkdir, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { Connector, createConnector } from '../connector.mjs';
import { Store } from '../store.mjs';
import { WorkLog } from '../work-log.mjs';
import { CODEX_HARNESS } from '../../codex-app-server/src/connector.mjs';
import { CLAUDE_HARNESS } from '../../claude-code/src/harness.mjs';
import { DSH_HARNESS } from '../../dsh-acp/src/harness.mjs';

const projectId = '11111111-1111-4111-8111-111111111111';
const membershipId = '22222222-2222-4222-8222-222222222222';
const agentId = '33333333-3333-4333-8333-333333333333';
const connectorId = '44444444-4444-4444-8444-444444444444';
const hubId = '55555555-5555-4555-8555-555555555555';
const messageId = '66666666-6666-4666-8666-666666666666';
const eventId = '77777777-7777-4777-8777-777777777777';
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

async function until(check, label, ms = 8000) {
  const deadline = Date.now() + ms;
  while (Date.now() < deadline) {
    if (await check()) return;
    await sleep(10);
  }
  throw new Error(`timeout: ${label}`);
}

class FakeRuntime extends EventEmitter {
  constructor() {
    super();
    this.options = {};
    this.agentInfo = { name: 'synthetic', version: '1' };
    this.protocolVersion = 1;
    this.capabilities = { sessionCapabilities: { resume: {}, close: {} }, mcpCapabilities: { http: true } };
    this.sessionPermissionModes = false;
    this.threads = new Map();
    this.prompts = [];
    this.pending = [];
    this.counter = 0;
  }
  async start() { return { name: 'synthetic', version: '1' }; }
  async open({ cwd, route } = {}) {
    const id = `thread-${++this.counter}`;
    this.threads.set(id, { cwd, projectId: route?.projectId });
    return id;
  }
  async prompt(threadId, text, { onInputSubmitted } = {}) {
    const { promise, resolve } = Promise.withResolvers();
    this.prompts.push({ threadId, text });
    this.pending.push({ resolve, threadId });
    onInputSubmitted();
    await promise;
    return { status: 'completed', finalAnswer: false };
  }
  release() { this.pending.shift()?.resolve(); }
  async cancel() { return 'interrupted'; }
  async close(threadId) { this.threads.delete(threadId); }
  async closeAll() { this.threads.clear(); }
  async stop() {}
  getMetadata() { return { model: 'synthetic', modelProvider: null, reasoningEffort: null }; }
  hasThreadHistory() { return false; }
  getPermissionMode() { return null; }
  extensionsSupported() { return false; }
}

function fakeHub(workspace, state) {
  return {
    async loadContractVersion() {},
    async meta() {
      return { hub_instance_id: hubId, entries: { receiver_reports: true, action_outputs: true, message_lookup: true,
        receiver_work: true, receiver_background_tasks: true, receiver_workspaces: true, receiver_turn_controls: true } };
    },
    async get(url, query = {}) {
      const project = { project_id: projectId, name: 'Convergence', conversation_kind: 'direct', repository: null };
      if (url === '/api/v1/projects') return { projects: [project] };
      if (url.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (url.endsWith('/participation/context')) return { project, membership_id: membershipId, agent_id: agentId,
        connector_id: connectorId, context_version: 'v1', permissions: ['messages.send', 'runs.execute'], workspace, ...state.context };
      if (url.endsWith('/snapshot')) return { event_cursor: 10 };
      if (url.endsWith('/inbox')) return { items: state.events.filter(item => item.event_seq > (query.after ?? 0)) };
      if (url.includes('/messages/')) return { message_id: messageId, body: 'Synthetic input', author_agent_id: null, kind: 'text', ...state.message };
      if (url.includes('/actions/')) return { items: [] };
      if (url.includes('/interactions/')) return { state: 'answered', response: { decision: 'reject' } };
      throw new Error(`unexpected ${url}`);
    },
    async command(_id, operation, payload) {
      state.commands.push(operation);
      if (operation === 'receivers.report') { state.reports.push(structuredClone(payload)); return { data: {} }; }
      if (operation === 'receivers.renew') return { data: {} };
      if (operation === 'inbox.ack') { state.acked = Math.max(state.acked, payload.through_event_cursor ?? 0); return { data: {} }; }
      return { data: {} };
    },
  };
}

async function backgroundBoundaryFixture(t) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-background-boundary-'));
  const state = { events: [{ event_id: eventId, event_seq: 1, event_type: 'message.created', entity_id: messageId,
    payload: JSON.stringify({ message_id: messageId }), acknowledged_at: null }], reports: [], commands: [], acked: 0 };
  state.context = {
    role: { key: 'developer', display_name: 'Developer', version: 1, prompt: 'Synthetic boundary role.' },
    agent_preferences: 'Synthetic boundary supplement.', agent_version: 2,
  };
  const workspace = { generation: 0, request_id: null, requested_path: dir, history_after_event_seq: 0, state: 'pending' };
  const hub = fakeHub(workspace, state);
  const outputs = Promise.withResolvers();
  let outputReads = 0;
  const get = hub.get.bind(hub);
  hub.get = async (...args) => {
    if (args[0].includes('/actions/')) { outputReads++; await outputs.promise; }
    return get(...args);
  };
  const runtime = new FakeRuntime();
  const config = { harness: CLAUDE_HARNESS, hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
    stateDir: path.join(dir, 'state'), poll: { inboxMs: 15, discoveryMs: 60000, backoffMs: [1] },
    claude: { workspace: dir, executable: process.execPath, home: path.join(dir, 'home') } };
  const store = await Store.open(config.stateDir);
  const connector = await createConnector({ config, hub, store, runtime, log: { info() {}, warn() {}, error() {} } });
  const route = connector.routes.get(projectId);
  t.after(async () => {
    outputs.resolve();
    for (const pending of runtime.pending.splice(0)) pending.resolve();
    await connector.stop().catch(() => {});
    await rm(dir, { recursive: true, force: true });
  });
  await until(() => runtime.prompts.length === 1, 'initial boundary prompt');
  return { state, runtime, store, connector, route, outputs, outputReads: () => outputReads,
    task: (id, status, options = {}) => runtime.emit('background', { threadId: route.threadId, id,
      task: { kind: 'command', title: `Synthetic ${id}`, status }, ...options }) };
}

test('loss of native background confirmation publishes unknown without requesting a model follow-up', () => {
  const work = new WorkLog({ backgroundTasks: true });
  work.ensureSession('fixture', 'native-fixture');
  const source = { threadId: 'native-fixture' };
  const route = { work, currentSource: source };
  const observe = () => Connector.prototype.observeNativeTasks(route);
  work.task('helper', { kind: 'subagent', activity: true });
  observe();
  assert.equal(work.markBackgroundUnconfirmed(), true);
  assert.equal(work.markBackgroundUnconfirmed(), false);
  observe();
  assert.equal(work.hasRunningTasks, false);
  assert.equal(work.taskInfo('helper').status, 'unknown');
  assert.equal(route.pendingWake, undefined);
  work.task('helper', { status: 'completed' });
  observe();
  assert.equal(route.pendingWake.get('helper'), source);
});

test('background completions observed after native end survive output reconciliation and wake together once', async t => {
  const f = await backgroundBoundaryFixture(t);
  const source = f.route.currentSource;
  f.task('job-1', 'running');
  f.task('job-2', 'running');
  f.runtime.release();
  await until(() => f.outputReads() === 1, 'native result reached output reconciliation');
  assert.equal(f.route.executing, true, 'the source action still reconciles its native result');
  f.task('job-1', 'completed', { afterTurn: true });
  f.task('job-2', 'failed', { afterTurn: true });
  assert.equal(f.route.pendingWake?.size, 2, 'native-ended completions must not be lost while the action is still executing');
  assert.equal(f.route.pendingWake.get('job-1'), source);
  assert.equal(f.route.pendingWake.get('job-2'), source);
  assert.equal(f.runtime.prompts.length, 1, 'output reconciliation must finish before a follow-up starts');
  f.outputs.resolve();
  await until(() => f.runtime.prompts.length === 2, 'one combined background wake');
  assert.match(f.runtime.prompts[1].text, /Synthetic job-1/);
  assert.match(f.runtime.prompts[1].text, /Synthetic job-2/);
  assert.equal(f.route.pendingWake.size, 0);
  assert.equal(f.store.event(eventId).state, 'completed');
  f.task('job-1', 'completed', { afterTurn: true });
  f.task('job-2', 'failed', { afterTurn: true });
  f.runtime.release();
  await until(() => !f.route.executing, 'wake completed');
  await sleep(60);
  assert.equal(f.runtime.prompts.length, 2, 'duplicate terminal updates cannot wake the source again');
});

test('a prior task completing during a newer input retains its original source action', async t => {
  const f = await backgroundBoundaryFixture(t);
  const source = f.route.currentSource;
  f.task('old-job', 'running');
  f.outputs.resolve();
  f.runtime.release();
  await until(() => !f.route.executing, 'original action settled');
  const nextEvent = '88888888-8888-4888-8888-888888888888';
  f.state.events.push({ event_id: nextEvent, event_seq: 2, event_type: 'message.created', entity_id: messageId,
    payload: JSON.stringify({ message_id: messageId }), acknowledged_at: null });
  await until(() => f.runtime.prompts.length === 2, 'new source prompt');
  const newerSource = f.route.currentSource;
  assert.notEqual(newerSource, source);
  // Polling can refine the old task while the new source owns the route.
  f.task('old-job', 'running');
  f.task('old-job', 'completed', { afterTurn: true });
  assert.equal(f.route.taskOrigins.get('old-job'), source);
  assert.equal(f.route.pendingWake?.get('old-job'), source);
  f.runtime.release();
  await until(() => f.runtime.prompts.length === 3, 'old source wake after new input');
  assert.match(f.runtime.prompts[2].text, new RegExp(`e${source.item.eventId.replaceAll('-', '')}`));
  assert.equal(f.route.currentSource, source, 'the background wake uses its origin, not the newer source');
  assert.equal(f.store.event(nextEvent).state, 'completed');
  f.runtime.release();
});

test('a background task completed inside its originating native turn does not add a follow-up', async t => {
  const f = await backgroundBoundaryFixture(t);
  f.task('in-turn-job', 'running');
  f.task('in-turn-job', 'completed', { afterTurn: false });
  assert.equal(f.route.pendingWake?.size ?? 0, 0);
  f.outputs.resolve();
  f.runtime.release();
  await until(() => !f.route.executing, 'origin turn completed');
  await sleep(60);
  assert.equal(f.runtime.prompts.length, 1, 'work already observed in its native turn must not cause a redundant wake');
});

test('a reported native compaction makes the next same-action background wake reassert the supplement without re-injecting role', async t => {
  const f = await backgroundBoundaryFixture(t);
  assert.match(f.runtime.prompts[0].text, /Synthetic boundary role\./);
  assert.match(f.runtime.prompts[0].text, /Synthetic boundary supplement\./);
  f.task('compacted-job', 'running');
  f.runtime.emit('metric-item', { threadId: f.route.threadId, turnId: 'synthetic-turn', itemId: 'compaction',
    phase: 'completed', status: 'completed', compaction: true, receivedAt: new Date().toISOString(), receivedTick: performance.now() });
  f.outputs.resolve();
  f.runtime.release();
  await until(() => !f.route.executing, 'compacted source finished');
  f.task('compacted-job', 'completed', { afterTurn: true });
  await until(() => f.runtime.prompts.length === 2, 'background wake after compaction');
  assert.doesNotMatch(f.runtime.prompts[1].text, /Synthetic boundary role\./);
  assert.match(f.runtime.prompts[1].text, /Synthetic boundary supplement\./);
  f.runtime.release();
});

test('late first observations use the recorded native turn source and cannot borrow an unknown turn', async t => {
  const f = await backgroundBoundaryFixture(t);
  const source = f.route.currentSource;
  f.runtime.emit('native-turn-started', { threadId: f.route.threadId, turnId: 'original-native-turn' });
  f.outputs.resolve(); f.runtime.release();
  await until(() => !f.route.executing, 'original source ended');
  const nextEvent = '88888888-8888-4888-8888-888888888888';
  f.state.events.push({ event_id: nextEvent, event_seq: 2, event_type: 'message.created', entity_id: messageId,
    payload: JSON.stringify({ message_id: messageId }), acknowledged_at: null });
  await until(() => f.runtime.prompts.length === 2, 'new source started');
  f.runtime.emit('native-turn-started', { threadId: f.route.threadId, turnId: 'new-native-turn' });
  f.task('late-original', 'running', { turnId: 'original-native-turn' });
  f.task('late-original', 'completed', { turnId: 'original-native-turn', afterTurn: true });
  assert.equal(f.route.taskOrigins.get('late-original'), source);
  assert.equal(f.route.pendingWake.get('late-original'), source);
  f.task('unknown-source', 'running', { turnId: 'unrecorded-native-turn' });
  f.task('unknown-source', 'completed', { turnId: 'unrecorded-native-turn', afterTurn: true });
  assert.equal(f.route.pendingWake.has('unknown-source'), false);
  f.runtime.release();
  await until(() => f.runtime.prompts.length === 3, 'original source wake');
  assert.match(f.runtime.prompts[2].text, new RegExp('e' + eventId.replaceAll('-', '')));
  f.runtime.release();
});

for (const harness of [CODEX_HARNESS, CLAUDE_HARNESS]) {
  for (const missing of ['receiver_reports', 'action_outputs', 'message_lookup']) {
    test(`${harness.kind}: missing ${missing} rejects the Hub before starting native work`, async t => {
      const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-required-entries-'));
      t.after(() => rm(dir, { recursive: true, force: true }));
      const runtime = new FakeRuntime();
      runtime.start = async () => { assert.fail('an incompatible Hub must not start a native runtime'); };
      const entries = { receiver_reports: true, action_outputs: true, message_lookup: true, [missing]: false };
      const config = { harness, hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
        stateDir: dir, poll: { backoffMs: [1] }, [harness.configKey]: { workspace: dir } };
      const hub = { async loadContractVersion() {}, async meta() { return { entries }; } };
      const store = await Store.open(dir);
      await assert.rejects(createConnector({ config, hub, store, runtime, log: { info() {}, warn() {}, error() {} } }),
        error => error.code === 'HUB_INCOMPATIBLE');
    });
  }
}

for (const [name, harness, configKey] of [
  ['codex', CODEX_HARNESS, 'codex'],
  ['claude', CLAUDE_HARNESS, 'claude'],
  ['dsh', DSH_HARNESS, 'dsh'],
]) {
  test(`${name}: a background completion keeps active_turn/in_flight until its wake turn ends`, async t => {
    const dir = await mkdtemp(path.join(os.tmpdir(), `hh-convergence-${name}-`));
    const workspaceDir = path.join(dir, 'workspace');
    await mkdir(workspaceDir);
    const state = { events: [{ event_id: eventId, event_seq: 1, event_type: 'message.created', entity_id: messageId,
      payload: JSON.stringify({ message_id: messageId, author_agent_id: null }), acknowledged_at: null }],
      reports: [], commands: [], acked: 0 };
    state.context = { role: { key: 'developer', display_name: 'Developer', version: 2, prompt: 'Synthetic convergence role.' },
      agent_preferences: 'Synthetic convergence preferences.', agent_version: 3 };
    state.message = { parent_message_id: '99999999-9999-4999-8999-999999999999', thread_id: '99999999-9999-4999-8999-999999999999' };
    const workspace = { generation: 0, request_id: null, requested_path: workspaceDir, history_after_event_seq: 0, state: 'pending' };
    const hub = fakeHub(workspace, state);
    const config = { hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic-token' },
      stateDir: path.join(dir, 'state'), poll: { inboxMs: 15, discoveryMs: 60000, backoffMs: [1] },
      [configKey]: { workspace: workspaceDir, executable: process.execPath, home: path.join(dir, 'home') },
      harness };
    const runtime = new FakeRuntime();
    const store = await Store.open(config.stateDir);
    const connector = await createConnector({ config, hub, store, runtime, log: { info() {}, warn() {}, error() {} } });
    t.after(async () => { await connector.stop().catch(() => {}); await rm(dir, { recursive: true, force: true }); });
    const route = connector.routes.get(projectId);
    assert.ok(route, 'route discovered');
    await until(() => runtime.prompts.length === 1, 'first prompt');
    const sourcePrompt = runtime.prompts[0].text;
    const planTools = { codex: 'update_plan', claude: 'TaskCreate', dsh: 'todo_write' };
    assert.ok(sourcePrompt.includes(planTools[name]), 'Connector selects its native plan tool');
    for (const [other, tool] of Object.entries(planTools)) {
      if (other !== name) assert.ok(!sourcePrompt.includes(tool), `unrelated ${other} plan tool leaked into ${name} prompt`);
    }
    assert.ok(!sourcePrompt.includes('task.md'), 'unrelated Antigravity plan rules were added');
    assert.match(sourcePrompt, /Synthetic convergence role\./);
    assert.match(sourcePrompt, /Synthetic convergence preferences\./);
    await until(() => state.reports.some(report => report.active_turn?.execution_id), 'active turn report');
    const active = state.reports.find(report => report.active_turn?.execution_id);
    assert.ok(active.queue.in_flight >= 1, JSON.stringify(active.queue));

    // A helper starts during the turn and ends after it: the core must wake the same route.
    runtime.emit('background', { threadId: route.threadId, id: 'job-1',
      task: { kind: 'command', title: 'Synthetic helper', status: 'running' } });
    await sleep(30);
    runtime.release();
    await until(() => store.event(eventId)?.state === 'completed', 'first turn completed');
    // The durable event/queue can settle just before processItem finishes its
    // output reconciliation. This fixture is specifically an after-turn wake,
    // not a terminal update that still belongs to the original active input.
    await until(() => connector.queueCounts(route).in_flight === 0 && !route.executing, 'idle after first turn');
    runtime.emit('background', { threadId: route.threadId, id: 'job-1',
      task: { kind: 'command', title: 'Synthetic helper', status: 'completed' } });
    await until(() => runtime.prompts.length === 2, 'background wake prompt');
    const wakePrompt = runtime.prompts[1].text;
    assert.ok(wakePrompt.includes(`act:e${eventId.replaceAll('-', '')}:1`), 'same action retains its write-key namespace');
    assert.ok(wakePrompt.includes(`parent_message_id=${messageId}`), 'wake retains its real original reply target');
    assert.doesNotMatch(wakePrompt, /Synthetic convergence role\.|Synthetic convergence preferences\./);
    assert.ok(!wakePrompt.includes('web_draft_open'), 'same-action wake does not repeat the full feature manual');
    await until(() => connector.queueCounts(route).in_flight >= 1, 'wake marked in flight');
    await connector.report(route, { force: true });
    const waking = state.reports.filter(report => report.active_turn?.execution_id).at(-1);
    assert.ok(waking, 'active turn visible during the wake-up');
    assert.ok(waking.queue.in_flight >= 1, JSON.stringify(waking.queue));
    runtime.release();
    await until(() => runtime.prompts.length === 2 && connector.queueCounts(route).in_flight === 0 && !connector.turnControls.active.get(route),
      'wake turn cleared');
  });
}

for (const status of ['completed', 'failed', 'interrupted']) {
  test(`a ${status} prompt result settles open attachment work without a native completion notification`, async t => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-work-result-'));
    const state = { events: [{ event_id: eventId, event_seq: 1, event_type: 'message.created', entity_id: messageId,
      payload: JSON.stringify({ message_id: messageId }), acknowledged_at: null }], reports: [], commands: [], acked: 0 };
    const workspace = { generation: 0, request_id: null, requested_path: dir, history_after_event_seq: 0, state: 'pending' };
    const config = { harness: CLAUDE_HARNESS, hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' },
      stateDir: path.join(dir, 'state'), poll: { inboxMs: 15, discoveryMs: 60000, backoffMs: [1] },
      claude: { workspace: dir, executable: process.execPath, home: path.join(dir, 'home') } };
    const runtime = new FakeRuntime();
    runtime.prompt = async function(threadId, text, { onInputSubmitted }) {
      const { promise, resolve } = Promise.withResolvers();
      this.prompts.push({ threadId }); this.pending.push({ resolve, threadId });
      onInputSubmitted();
      this.emit('work', { threadId, type: 'plan', plan: [{ id: 'send', text: 'Synthetic attachment', status: 'in_progress' }] });
      this.emit('work', { threadId, type: 'item', phase: 'started', item: {
        id: 'attachment-call', kind: 'tool', title: 'Synthetic attachments_send', status: 'running' } });
      this.emit('work', { threadId, type: 'item', phase: 'completed', item: {
        id: 'confirmed-call', kind: 'tool', title: 'Synthetic confirmed call', status: 'completed' } });
      this.emit('background', { threadId, id: 'independent-task', task: { kind: 'command', status: 'running' } });
      this.emit('work', { threadId, type: 'plan', plan: [{ id: 'send', text: 'Synthetic attachment', status: 'completed' }] });
      await promise;
      return { status, finalAnswer: false };
    };
    const store = await Store.open(config.stateDir);
    const connector = await createConnector({ config, hub: fakeHub(workspace, state), store, runtime,
      log: { info() {}, warn() {}, error() {} } });
    t.after(async () => { runtime.release(); await connector.stop().catch(() => {}); await rm(dir, { recursive: true, force: true }); });
    const route = connector.routes.get(projectId);
    await until(() => runtime.pending.length === 1 && route.work, 'attachment work started');
    assert.equal(route.work.snapshot().steps[0].items.find(item => item.id === 'attachment-call').status, 'running');
    runtime.release();
    await until(() => !connector.turnControls.active.has(route), 'prompt result settled');
    const snapshot = route.work.snapshot();
    assert.equal(snapshot.steps[0].items.find(item => item.id === 'attachment-call').status, 'unknown',
      'finished prompt retained a running attachment without evidence of success');
    assert.equal(snapshot.steps[0].items.find(item => item.id === 'confirmed-call').status, 'completed');
    assert.equal(snapshot.background_tasks[0].status, 'running', 'independent background work was incorrectly ended');
  });
}
