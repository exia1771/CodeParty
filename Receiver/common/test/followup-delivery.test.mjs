// Deferred work must survive pre-input failures, while a possibly submitted
// follow-up is never replayed. Only synthetic Hub/runtime fixtures are used.
import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtemp, mkdir, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createConnector } from '../connector.mjs';
import { DSH_HARNESS } from '../../dsh-acp/src/harness.mjs';

const P = '11111111-1111-4111-8111-111111111111';
const M = '22222222-2222-4222-8222-222222222222';
const A = '33333333-3333-4333-8333-333333333333';
const C = '44444444-4444-4444-8444-444444444444';
const H = '55555555-5555-4555-8555-555555555555';
const MESSAGE = '66666666-6666-4666-8666-666666666666';
const EVENT = '77777777-7777-4777-8777-777777777777';
const network = () => Object.assign(new Error('Synthetic outage'), { code: 'NETWORK', retryable: true });

async function until(check) {
  const deadline = Date.now() + 5000;
  while (!check()) {
    if (Date.now() > deadline) throw new Error('Synthetic fixture timeout');
    await new Promise(resolve => setTimeout(resolve, 10));
  }
}

class Runtime extends EventEmitter {
  constructor() {
    super();
    this.options = {};
    this.inputSubmissionNotifications = true;
    this.capabilities = { sessionCapabilities: { resume: {}, close: {} } };
    this.submitted = 0;
    this.attempts = 0;
    this.next = null;
  }
  async start() { return { name: 'synthetic', version: '1' }; }
  async open() { return 'thread-1'; }
  async prompt(_threadId, _text, { beforeInput, onInputSubmitted }) {
    this.attempts++;
    await beforeInput();
    const next = this.next;
    this.next = null;
    if (next === 'unsubmitted') throw Object.assign(new Error('Synthetic dead peer'),
      { code: 'PARTICIPATION_STALE', nativeInputNotSubmitted: true, retryable: true });
    if (next === 'unknown') throw Object.assign(new Error('Synthetic lost submission acknowledgement'), { code: 'PROCESS_EXIT' });
    if (next === 'stopped') {
      this.stopCurrent();
      throw Object.assign(new Error('Synthetic stop'), { code: 'NATIVE_INPUT_CANCELLED', nativeInputNotSubmitted: true });
    }
    onInputSubmitted();
    this.submitted++;
    if (next === 'uncertain') throw Object.assign(new Error('Synthetic process exit'), { code: 'PROCESS_EXIT' });
    return { status: 'completed', finalAnswer: false };
  }
  getMetadata() { return {}; }
  getPermissionMode() { return null; }
  extensionsSupported() { return false; }
  async close() {}
  async stop() {}
}

async function setup(t, kind, { modelControl = false, leaveRunning = false } = {}) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-followup-delivery-'));
  const workspaceDir = path.join(dir, 'workspace');
  await mkdir(workspaceDir);
  const workspace = { generation: 0, request_id: null, requested_path: workspaceDir, history_after_event_seq: 0, state: 'pending' };
  const state = { outputFailures: 0, outputReads: 0 };
  const runtime = new Runtime();
  const models = [{ model_id: 'synthetic-model', reasoning_efforts: ['low', 'medium', 'high'] }];
  if (modelControl) {
    state.modelSelection = { revision: 1, model_id: 'synthetic-model', reasoning_effort: 'high' };
    state.appliedEfforts = [];
    state.receipts = [];
    runtime.reconfigure = async (thread, settings) => {
      state.appliedEfforts.push(settings.reasoningEffort);
      return thread;
    };
  }
  const hub = {
    async loadContractVersion() {},
    async meta() { return { hub_instance_id: H, entries: { receiver_reports: true, receiver_workspaces: true,
      action_outputs: true, message_lookup: true, receiver_work: true, receiver_background_tasks: true,
      receiver_turn_controls: true, ...(modelControl ? { receiver_model_settings: true } : {}) } }; },
    ...(modelControl ? { async post(url, body) {
      if (url !== '/api/v1/receiver-model-settings/sync') return {};
      state.catalog = body.catalog;
      if (body.catalog_refresh) state.modelCatalogRefresh = body.catalog_refresh;
      if (body.receipt) state.receipts.push(body.receipt);
      return { connector_id: C, receiver_instance_id: body.receiver_instance_id, catalog: body.catalog,
        revision: state.modelSelection.revision, desired: state.modelSelection };
    } } : {}),
    async get(url, query = {}) {
      const project = { project_id: P, name: 'Synthetic', conversation_kind: 'direct' };
      if (url === '/api/v1/projects') return { projects: [project] };
      if (url.endsWith('/members')) return { members: [{ membership_id: M }] };
      if (url.endsWith('/participation/context')) return { project, membership_id: M, agent_id: A,
        connector_id: C, context_version: '1', permissions: ['messages.send'], workspace };
      if (url.endsWith('/snapshot')) return { event_cursor: 10 };
      if (url.endsWith('/inbox')) return { items: query.after >= 1 ? [] : [{ event_id: EVENT, event_seq: 1,
        event_type: 'message.created', entity_id: MESSAGE, payload: JSON.stringify({ message_id: MESSAGE }) }] };
      if (url.includes('/messages/')) return { message_id: MESSAGE, body: 'Synthetic input', kind: 'text', author_agent_id: null };
      if (url.includes('/actions/')) {
        state.outputReads++;
        if (state.outputFailures-- > 0) throw network();
        return { items: [] };
      }
      throw new Error('Unexpected synthetic request');
    },
    async command() { return { data: {} }; },
  };
  const connector = await createConnector({ config: { harness: DSH_HARNESS,
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic' }, stateDir: path.join(dir, 'state'),
    ...(modelControl ? { models } : {}),
    dsh: { home: path.join(dir, 'home'), workspace: workspaceDir },
    poll: { inboxMs: 60000, discoveryMs: 60000, backoffMs: [1] } }, hub, runtime,
  log: { info() {}, warn() {}, error() {} } });
  t.after(async () => { await connector.stop(); await rm(dir, { recursive: true, force: true }); });
  const route = connector.routes.get(P);
  if (modelControl) {
    // The first automatic tick can overlap startup model configuration, and
    // this fixture holds later ticks for manual follow-up delivery.
    await until(() => !route.busy);
    await connector.pollRoute(route);
  }
  await until(() => connector.store.event(EVENT)?.state === 'completed');
  await until(() => !route.executing && !route.busy);
  runtime.stopCurrent = () => { connector.turnControls.active.get(route).stopRequested = true; };
  if (kind === 'plan') {
    connector.workFor(route).setPlan([{ step: 'Synthetic pending step', status: 'pending' }]);
    route.planResume = true;
  } else {
    runtime.emit('background', { threadId: route.threadId, id: 'job-1', task: { kind: 'command', title: 'Synthetic helper', status: 'running' } });
    if (!leaveRunning) {
      runtime.emit('background', { threadId: route.threadId, id: 'job-1', task: { kind: 'command', title: 'Synthetic helper', status: 'completed' } });
      assert.equal(route.pendingWake.size, 1);
    }
  }
  return { connector, route, runtime, state,
    pending: () => kind === 'plan' ? route.planResume : route.pendingWake.has('job-1'),
    wake: () => connector.idleFollowup(route) };
}

test('saved catalogs are published automatically and manual refresh does not wait for native application', async t => {
  const { connector, route, runtime, state } = await setup(t, 'plan', { modelControl: true });
  const file = path.join(connector.config.stateDir, 'config.json');
  connector.config.configFile = file;
  const saved = { hub: { base_url: connector.config.hub.baseUrl }, dsh: {},
    models: [...state.catalog.models, { model_id: 'added-model', reasoning_efforts: [] }] };
  await writeFile(file, JSON.stringify(saved));
  await connector.discover();
  assert.ok(state.catalog.models.some(item => item.model_id === 'added-model'));
  route.planResume = false;
  state.modelSelection = { ...state.modelSelection, revision: 2, reasoning_effort: 'low' };
  const release = Promise.withResolvers();
  const reconfigure = runtime.reconfigure;
  const closedThreads = [];
  runtime.close = async threadId => { closedThreads.push(threadId); };
  let applying = false;
  runtime.reconfigure = async (...args) => {
    applying = true;
    await release.promise;
    return reconfigure(...args);
  };
  const sync = connector.syncModelSettings();
  const refreshId = '77777777-7777-4777-8777-777777777778';
  try {
    await until(() => applying);
    saved.models = [...saved.models, { model_id: 'refreshed-model', reasoning_efforts: [] }];
    await writeFile(file, JSON.stringify(saved));
    const refresh = connector.workspaceSubscription.onModelSettingsChange(refreshId);
    await until(() => state.modelCatalogRefresh?.request_id === refreshId);
    await refresh;
    assert.deepEqual(state.modelCatalogRefresh, { request_id: refreshId, success: true });
    assert.ok(state.catalog.models.some(item => item.model_id === 'refreshed-model'));
  } finally {
    release.resolve();
    await sync;
    await connector.modelSettingsWorker;
  }
  assert.deepEqual(closedThreads, [], 'adding a model must preserve the active native thread');
  const version = state.catalog.version;
  for (const edit of [{ ...saved, models: ['invalid'] }, { ...saved, hub: { base_url: 'https://other.invalid' }, models: [] }]) {
    await writeFile(file, JSON.stringify(edit));
    await connector.syncSavedModelCatalog(refreshId);
    assert.deepEqual(state.modelCatalogRefresh, { request_id: refreshId, success: false });
    assert.equal(state.catalog.version, version);
  }
});

test('idle plan continuation survives a transient output read failure', async t => {
  const f = await setup(t, 'plan');
  f.state.outputFailures = 1;
  await assert.rejects(f.wake(), { code: 'NETWORK' });
  assert.equal(f.pending(), true);
  assert.equal(f.runtime.submitted, 1);
  await f.wake();
  assert.equal(f.pending(), false);
  assert.equal(f.runtime.submitted, 2);
  await f.wake();
  assert.equal(f.runtime.submitted, 2);
});

test('background completion survives model synchronization failure before delivery', async t => {
  const f = await setup(t, 'background');
  const sync = f.connector.syncModelSettings.bind(f.connector);
  f.connector.syncModelSettings = async () => { throw network(); };
  await assert.rejects(f.wake(), { code: 'NETWORK' });
  assert.equal(f.pending(), true);
  assert.equal(f.route.wokenTasks?.has('job-1') ?? false, false);
  f.connector.syncModelSettings = sync;
  await f.wake();
  assert.equal(f.pending(), false);
  assert.equal(f.route.wokenTasks.has('job-1'), true);
  assert.equal(f.runtime.submitted, 2);
  await f.wake();
  assert.equal(f.runtime.submitted, 2);
});

test('model reconfiguration waits for the background completion prompt and preserves its input fence', async t => {
  const f = await setup(t, 'background', { modelControl: true, leaveRunning: true });
  assert.deepEqual(f.state.appliedEfforts, ['high']);
  assert.equal(f.route.work.hasRunningTasks, true);
  f.state.modelSelection = { ...f.state.modelSelection, revision: 2, reasoning_effort: 'medium' };
  f.connector.requestModelSettingsSync();
  await f.connector.modelSettingsWorker;
  assert.equal(f.state.receipts.at(-1).state, 'deferred');
  assert.deepEqual(f.state.appliedEfforts, ['high']);
  f.runtime.emit('background', { threadId: f.route.threadId, id: 'job-1',
    task: { kind: 'command', title: 'Synthetic helper', status: 'completed' } });
  await f.connector.syncModelSettings();
  assert.equal(f.state.receipts.at(-1).state, 'deferred');
  assert.ok(f.pending());
  const prompt = f.runtime.prompt.bind(f.runtime);
  f.runtime.prompt = async (thread, text, options) => {
    f.state.modelSelection = { ...f.state.modelSelection, revision: 3, reasoning_effort: 'low' };
    await f.connector.syncModelSettings();
    assert.deepEqual(f.state.appliedEfforts, ['high']);
    return await prompt(thread, text, options);
  };
  await f.wake();
  assert.equal(f.runtime.submitted, 2);
  assert.equal(f.pending(), false);
  assert.equal(await f.connector.ensureModelSettings(f.route), true);
  await f.connector.modelSettingsWorker;
  assert.equal(f.state.receipts.at(-1).state, 'applied');
  assert.deepEqual(f.state.appliedEfforts, ['high', 'low']);
});

test('a delayed plan output read never clears a newer source continuation', async t => {
  const f = await setup(t, 'plan');
  const { promise, resolve } = Promise.withResolvers();
  let reading = false;
  const get = f.connector.hub.get.bind(f.connector.hub);
  f.connector.hub.get = async (...args) => {
    if (args[0].includes('/actions/')) { reading = true; return promise; }
    return get(...args);
  };
  const wake = f.wake();
  await until(() => reading);
  f.route.lastSource = { ...f.route.lastSource };
  resolve({ items: [{ entity_kind: 'interaction' }] });
  await wake;
  assert.equal(f.pending(), true);
  assert.equal(f.runtime.submitted, 1);
});

for (const kind of ['plan', 'background']) {
  test(`${kind} follow-up survives an explicitly unsubmitted native failure`, async t => {
    const f = await setup(t, kind);
    f.runtime.next = 'unsubmitted';
    await f.wake();
    assert.equal(f.pending(), true);
    assert.equal(f.runtime.submitted, 1);
    await f.wake();
    assert.equal(f.pending(), false);
    assert.equal(f.runtime.submitted, 2);
    await f.wake();
    assert.equal(f.runtime.submitted, 2);
    assert.equal(f.connector.store.event(EVENT).state, 'completed', 'follow-ups never replay or change the original event');
  });

  test(`${kind} follow-up is consumed at submission even if its peer exits afterward`, async t => {
    const f = await setup(t, kind);
    f.runtime.next = 'uncertain';
    await f.wake();
    assert.equal(f.pending(), false);
    await f.wake();
    assert.equal(f.runtime.submitted, 2);
    assert.equal(f.connector.store.event(EVENT).state, 'completed');
  });

  test(`${kind} follow-up with uncertain submission is never replayed`, async t => {
    const f = await setup(t, kind);
    f.runtime.next = 'unknown';
    await f.wake();
    assert.equal(f.pending(), false);
    const attempts = f.runtime.attempts;
    await f.wake();
    assert.equal(f.runtime.attempts, attempts);
    assert.equal(f.connector.store.event(EVENT).state, 'completed');
  });

  test(`${kind} follow-up stays pending when the model control gate defers it`, async t => {
    const f = await setup(t, kind);
    const ensure = f.connector.ensureModelSettings.bind(f.connector);
    f.connector.ensureModelSettings = async () => false;
    await f.wake();
    assert.equal(f.pending(), true);
    assert.equal(f.runtime.submitted, 1);
    f.connector.ensureModelSettings = ensure;
    await f.wake();
    assert.equal(f.pending(), false);
    assert.equal(f.runtime.submitted, 2);
  });

  test(`${kind} follow-up stopped before submission does not restart on the next tick`, async t => {
    const f = await setup(t, kind);
    f.runtime.next = 'stopped';
    await f.wake();
    assert.equal(f.route.lastSource.stopped, true);
    await f.wake();
    assert.equal(f.pending(), false);
    assert.equal(f.runtime.submitted, 1);
  });

  test(`${kind} follow-up from a previous workspace generation is discarded without submission`, async t => {
    const f = await setup(t, kind);
    f.route.binding.workspace = { ...f.route.binding.workspace, generation: 1 };
    // Retain a ready receipt only to isolate the source-generation fence.
    f.connector.workspaceReady = () => true;
    await f.wake();
    assert.equal(f.pending(), false);
    assert.equal(f.runtime.submitted, 1);
  });

  test(`${kind} follow-up stopped during model synchronization is not submitted`, async t => {
    const f = await setup(t, kind);
    const sync = f.connector.syncModelSettings.bind(f.connector);
    f.connector.syncModelSettings = async () => { await sync(); f.route.lastSource.stopped = true; };
    await f.wake();
    await f.wake();
    assert.equal(f.pending(), false);
    assert.equal(f.runtime.submitted, 1);
  });
}

test('model routes defer on a running background task, and on queued work only for a route override', async t => {
  const f = await setup(t, 'background');
  const { connector, route, runtime } = f;
  const record = () => connector.modelRoutes().find(item => item.key === route);

  // A still-running background task always defers the model application.
  runtime.emit('background', { threadId: route.threadId, id: 'job-2', task: { kind: 'command', title: 'Synthetic running', status: 'running' } });
  assert.equal(record().busy, true, 'modelRoutes must count a running background task as busy');
  runtime.emit('background', { threadId: route.threadId, id: 'job-2', task: { kind: 'command', title: 'Synthetic running', status: 'completed' } });
  assert.equal(record().busy, true, 'a completed helper still needs its follow-up before the model changes');
  await f.wake();

  // Queued (already-received) work does NOT defer a friend-level target: an idle route still applies it.
  await connector.store.ingest({ eventId: '88888888-8888-4888-8888-888888888888', projectId: P, seq: 2,
    type: 'message.created', entityId: MESSAGE, payload: JSON.stringify({ message_id: MESSAGE }) });
  const selectionFor = connector.modelSettings.selectionFor.bind(connector.modelSettings);
  connector.modelSettings.selectionFor = () => ({ source: 'connector' });
  assert.equal(record().busy, false, 'a friend-level target must not defer on queued work');
  // ...but a route override defers while the queued work drains.
  connector.modelSettings.selectionFor = () => ({ source: 'override' });
  assert.equal(record().busy, true, 'a route override must defer on queued work');
  connector.modelSettings.selectionFor = selectionFor;

  // The gate must not hold the queue while the only deferral is pending work: already-received
  // work finishes on the old settings and the model applies once after the last of it ends.
  connector.modelSettings.synced = true;
  connector.modelSettings.states = new Map([[route, { state: 'applied', sig: 'stale' }]]);
  const ensure = connector.modelSettings.ensure.bind(connector.modelSettings);
  connector.modelSettings.ensure = async () => false;
  connector.modelSettings.selectionFor = () => ({ source: 'override' });
  assert.equal(await connector.ensureModelSettings(route), true,
    'deferral due to pending work must not hold the model gate (the queue keeps draining)');
  connector.modelSettings.ensure = ensure;
  connector.modelSettings.selectionFor = selectionFor;

  // With no pending work and the model still unapplied, the gate holds (a real apply or failure).
  await connector.store.updateEvent('88888888-8888-4888-8888-888888888888', { state: 'completed' });
  connector.modelSettings.ensure = async () => false;
  connector.modelSettings.states = new Map([[route, { state: 'failed', sig: 'stale' }]]);
  assert.equal(await connector.ensureModelSettings(route), false, 'a failed selection must hold the queue');
  connector.modelSettings.ensure = ensure;
});

for (const scenario of ['user input', 'stopped peer input']) {
  test(`deferred plan cleared by ${scenario} leaves unrelated background wake intact`, async t => {
    const f = await setup(t, 'background');
    const { connector, route, runtime } = f;
    connector.workFor(route).setPlan([{ step: 'Previous task', status: 'pending' }]);
    route.planResume = true;
    const stopped = scenario === 'stopped peer input';
    const messageId = '99999999-9999-4999-8999-999999999991';
    const get = connector.hub.get.bind(connector.hub);
    connector.hub.get = async (url, query) => url.endsWith(`/messages/${messageId}`)
      ? { message_id: messageId, body: 'Synthetic input', kind: 'text', author_agent_id: stopped ? C : null }
      : get(url, query);
    await connector.store.ingest({ eventId: '88888888-8888-4888-8888-888888888881', projectId: P, seq: 2,
      type: 'message.created', entityId: messageId, payload: { message_id: messageId } });
    if (stopped) runtime.next = 'stopped';
    await connector.processItem(route, connector.store.nextQueued(P));
    assert.equal(route.planResume, false);
    assert.equal(f.pending(), true);

    const prompt = t.mock.method(runtime, 'prompt');
    await f.wake();
    assert.equal(prompt.mock.callCount(), 1);
    assert.match(prompt.mock.calls[0].arguments[1], /后台任务/);
    assert.equal(f.pending(), false);
  });
}
