// Deterministic regressions for first-start and reconnect delivery:
// early workspace stream, first-frame model confirmation before native submit,
// initial/reconnect catch-up pulls, zero-delay STALE retry, and legacy per-turn model sync.
import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { lstat, mkdir, mkdtemp, realpath, rm, rmdir, symlink, unlink } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { Connector, createConnector } from '../connector.mjs';
import { CODEX_HARNESS } from '../../codex-app-server/src/connector.mjs';

const ID = {
  project: '11111111-1111-4111-8111-111111111111',
  membership: '22222222-2222-4222-8222-222222222222',
  agent: '33333333-3333-4333-8333-333333333333',
  connector: '44444444-4444-4444-8444-444444444444',
  hub: '55555555-5555-4555-8555-555555555555',
  request: '66666666-6666-4666-8666-666666666666',
};
const MODELS = [
  { model_id: 'gpt-5', reasoning_efforts: ['low', 'medium', 'high'] },
  { model_id: 'gpt-5-mini', reasoning_efforts: ['low', 'medium', 'high'] },
];
const MODEL_A = { revision: 1, model_id: 'gpt-5', reasoning_effort: 'medium' };
const MODEL_B = { revision: 2, model_id: 'gpt-5-mini', reasoning_effort: 'high' };
const VERSION_A = 'a'.repeat(64);
const VERSION_B = 'b'.repeat(64);
const uuidOf = (prefix, n) => `${prefix}-0000-4000-8000-${String(n).padStart(12, '0')}`;

async function until(check, timeoutMs = 5000) {
  const deadline = Date.now() + timeoutMs;
  while (!check()) {
    if (Date.now() > deadline) throw new Error('Synthetic fixture timeout');
    await delay(5);
  }
}

class FakeRuntime extends EventEmitter {
  constructor() {
    super();
    this.promptTiming = true;
    this.inputSubmissionNotifications = true;
    this.acceptsImages = false;
    this.nextThread = 0;
    this.threads = new Map();
    this.opens = [];
    this.reconfigures = [];
    this.prompts = [];
    this.hasToolCalls = 0;
    this.attempts = 0;
    this.firstPromptError = null;
  }
  setEntries() {}
  updateExtensions() {}
  async start() { return { name: 'codex-app-server', version: '0.172.0' }; }
  async open(options) {
    const id = options.savedThreadId ?? `thread-${++this.nextThread}`;
    const prior = this.threads.get(id);
    const thread = {
      id,
      cwd: options.cwd ?? prior?.cwd ?? null,
      permissionMode: options.permissionMode ?? prior?.permissionMode ?? 'workspace_write',
      model: options.settings?.model ?? prior?.model ?? 'gpt-5',
      reasoningEffort: options.settings?.reasoningEffort ?? prior?.reasoningEffort ?? 'medium',
    };
    this.threads.set(id, thread);
    this.opens.push({ id, settings: options.settings ?? null, model: thread.model, reasoningEffort: thread.reasoningEffort });
    return id;
  }
  wasResumed(id) { return this.threads.has(id); }
  getMetadata(id) {
    const thread = this.threads.get(id);
    return thread ? { model: thread.model, reasoningEffort: thread.reasoningEffort } : {};
  }
  getPermissionMode(id) { return this.threads.get(id)?.permissionMode ?? null; }
  extensionsSupported() { return false; }
  modelSettingsSupported() { return true; }
  async setPermissionMode(id, mode) {
    const thread = this.threads.get(id);
    if (thread) thread.permissionMode = mode;
    this.emit('permission-mode-applied', { threadId: id, permissionMode: mode });
    return { state: 'applied', permissionMode: mode };
  }
  async reconfigure(id, settings, _cwd = null, permissionMode = null) {
    const thread = this.threads.get(id);
    if (!thread) throw new Error('missing thread');
    if (settings?.model !== undefined && settings.model !== null) thread.model = settings.model;
    if (settings?.reasoningEffort !== undefined && settings.reasoningEffort !== null) thread.reasoningEffort = settings.reasoningEffort;
    if (permissionMode) thread.permissionMode = permissionMode;
    this.reconfigures.push({ id, settings: settings ?? null, model: thread.model, reasoningEffort: thread.reasoningEffort });
    return id;
  }
  async hasTool() { this.hasToolCalls++; return true; }
  steerTarget() { return null; }
  async steer() { return { accepted: true }; }
  async prompt(threadId, text, { onInputSubmitted, beforeInput } = {}) {
    this.attempts++;
    await beforeInput?.();
    if (this.firstPromptError) {
      const error = this.firstPromptError;
      this.firstPromptError = null;
      throw error;
    }
    onInputSubmitted?.();
    const metadata = this.getMetadata(threadId);
    this.prompts.push({ threadId, text, model: metadata.model, reasoningEffort: metadata.reasoningEffort });
    return { status: 'completed', finalAnswer: false };
  }
  async close(id) { this.threads.delete(id); }
  async stop() {}
}

async function createHarness(t, {
  entries = {},
  desired = MODEL_A,
  modelVersion = VERSION_A,
  workspaceEvents = true,
  streamGate = null,
  inboxMs = 60000,
  discoveryMs = 60000,
  runtime = new FakeRuntime(),
  visible = true,
  beforeStart = null,
  branchSessions = false,
  openBranches = 0,
} = {}) {
  const root = await realpath(await mkdtemp(path.join(os.tmpdir(), 'hh-startup-delivery-')));
  const workDir = path.join(root, 'work');
  const stateDir = path.join(root, 'state');
  await mkdir(workDir, { recursive: true });
  await mkdir(stateDir, { recursive: true });
  const workspace = {
    generation: 1,
    request_id: ID.request,
    requested_path: workDir,
    permission_mode: 'workspace_write',
    permission_revision: 1,
    history_after_event_seq: 0,
    state: 'pending',
    ...(branchSessions ? { branch_id: '11111111-2222-4333-8444-555555555555' } : {}),
  };
  const branchWorkspaces = Array.from({ length: branchSessions ? openBranches : 0 }, (_, index) => ({
    ...structuredClone(workspace),
    branch_id: uuidOf('bbbbbbbb', index + 1),
    request_id: uuidOf('cccccccc', index + 1),
  }));
  const allWorkspaces = [workspace, ...branchWorkspaces];
  let instanceId = null;
  let sequence = 0;
  let connectionCount = 0;
  let waitFrame = null;
  let disconnectRequested = false;
  const frames = [];
  const eventQueries = [];
  const inbox = [];
  const messages = new Map();
  const inboxPulls = [];
  const commands = [];
  const posts = [];
  const modelSyncs = [];
  const modelIntentReads = [];
  const sequenceLog = [];
  const hub = {
    metaCalls: 0,
    desired: structuredClone(desired),
    modelVersion,
    visible,
    frames,
    eventQueries,
    inbox,
    messages,
    inboxPulls,
    commands,
    posts,
    modelSyncs,
    modelIntentReads,
    sequenceLog,
    allWorkspaces,
    readMessageGate: null,
    onCommand: null,
    stopRequest: null,
    get connectionCount() { return connectionCount; },
    meta() {
      this.metaCalls++;
      return Promise.resolve({
        contract_version: '1',
        hub_instance_id: ID.hub,
        entries: {
          receiver_reports: true,
          action_outputs: true,
          message_lookup: true,
          receiver_workspaces: true,
          ...(workspaceEvents ? { receiver_workspace_events: true } : {}),
          receiver_model_settings: true,
          receiver_route_model_overrides: true,
          tool_help: true,
          inbox_wake: true,
          delegation_retired: true,
          ...(branchSessions ? { conversation_branches: true, branch_sessions: true, receiver_workspace_intents: true } : {}),
          ...entries,
        },
      });
    },
    async loadContractVersion(options) { this.contractMeta = options?.meta ?? null; },
    async *events(url, query, { signal }) {
      eventQueries.push({ url, query, connection: ++connectionCount });
      if (streamGate) {
        await new Promise(resolve => {
          let settled = false;
          const done = () => { if (!settled) { settled = true; resolve(); } };
          signal.addEventListener('abort', done, { once: true });
          streamGate.then(done, done);
        });
      }
      if (signal.aborted) return;
      const projectId = query.receiver_instance_id;
      instanceId = projectId;
      // Every connection carries one fresh authoritative snapshot. As in the real
      // Hub, inbox_wake notifications are only delivered to live subscribers.
      yield {
        event: 'workspace_intents',
        data: JSON.stringify({
          connector_id: ID.connector,
          receiver_instance_id: instanceId,
          ...(this.modelVersion ? { model_settings_version: this.modelVersion } : {}),
          workspaces: this.visible ? allWorkspaces.map(item => ({ project_id: ID.project, membership_id: ID.membership, workspace: structuredClone(item) })) : [],
        }),
      };
      while (!signal.aborted) {
        if (disconnectRequested) { disconnectRequested = false; return; }
        while (frames.length) yield frames.shift();
        if (disconnectRequested) { disconnectRequested = false; return; }
        await new Promise(resolve => {
          const wake = () => {
            signal.removeEventListener('abort', wake);
            resolve();
          };
          waitFrame = wake;
          signal.addEventListener('abort', wake, { once: true });
        });
      }
    },
    async get(url, query = {}) {
      if (url === '/api/v1/receiver-model-settings/intent') {
        assert.equal(entries.receiver_model_settings_intent_read, true);
        modelIntentReads.push(structuredClone(this.desired));
        return { connector_id: ID.connector, receiver_instance_id: query.receiver_instance_id,
          revision: this.desired?.revision ?? 0, desired: structuredClone(this.desired), route_overrides: [] };
      }
      if (url === '/api/v1/projects') {
        return { projects: this.visible ? [{ project_id: ID.project, name: 'Probe', conversation_kind: 'direct', membership_id: ID.membership }] : [] };
      }
      if (url.endsWith('/members')) {
        return { members: [{ membership_id: ID.membership, workspace: structuredClone(workspace) }] };
      }
      if (url === '/api/v1/receiver-workspaces') {
        return { connector_id: ID.connector, receiver_instance_id: query.receiver_instance_id,
          workspaces: allWorkspaces.map(item => ({ project_id: ID.project, membership_id: ID.membership, workspace: structuredClone(item) })) };
      }
      if (url.endsWith('/participation/context')) {
        const selected = allWorkspaces.find(item => item.branch_id === query.branch_id) ?? allWorkspaces[0];
        return {
          project: { project_id: ID.project, name: 'Probe', conversation_kind: 'direct' },
          membership_id: ID.membership,
          agent_id: ID.agent,
          connector_id: ID.connector,
          context_version: '1',
          permissions: ['messages.send', 'runs.execute'],
          workspace: structuredClone(selected),
          persona: null,
        };
      }
      if (url.endsWith('/snapshot')) return { event_cursor: sequence };
      if (url.endsWith('/inbox')) {
        const after = Number(query.after ?? 0);
        const items = inbox.filter(item => item.event_seq > after);
        inboxPulls.push({ after, items: items.length, connectionCount });
        return { items };
      }
      if (url.includes('/messages/')) {
        const messageId = url.split('/').at(-1);
        const gate = this.readMessageGate;
        if (gate && !gate.used && gate.messageId === messageId) {
          gate.used = true;
          gate.entered = true;
          await gate.promise;
        }
        return messages.get(messageId);
      }
      if (url.includes('/actions/')) return { items: [] };
      throw new Error(`Unexpected synthetic GET ${url}`);
    },
    async post(url, body) {
      posts.push({ url, body: structuredClone(body) });
      if (url === '/api/v1/receiver-model-settings/sync') {
        modelSyncs.push({ desired: structuredClone(this.desired), body: structuredClone(body) });
        sequenceLog.push(`model-sync:${this.desired?.model_id}:${this.desired?.reasoning_effort}`);
        return {
          connector_id: ID.connector,
          receiver_instance_id: body.receiver_instance_id,
          catalog: body.catalog,
          revision: this.desired?.revision ?? 0,
          desired: structuredClone(this.desired),
          route_overrides: [],
        };
      }
      if (url === '/api/v1/receiver-extensions/sync') {
        return { connector_id: ID.connector, receiver_instance_id: body.receiver_instance_id,
          catalog: body.catalog, shared_mcp: [], shared_skills: [], online: true };
      }
      if (url === '/api/v1/receiver-costs/sync') {
        return { connector_id: ID.connector, accepted: (body.scopes ?? []).map(scope => ({ scope_id: scope.scope_id, revision: scope.revision })) };
      }
      if (url === '/api/v1/receiver-quotas/sync') {
        return { connector_id: ID.connector, accepted_observed_at: body.snapshot?.observed_at ?? null };
      }
      if (url === '/api/v1/receiver-usage/sync') {
        return { connector_id: ID.connector, accepted: [] };
      }
      if (url.endsWith('/receiver-turn-controls/sync')) return { stop_request: this.stopRequest ?? null };
      if (url.endsWith('/receiver-event-failures')) return { recorded: 0 };
      throw new Error(`Unexpected synthetic POST ${url}`);
    },
    async command(projectId, operation, payload, key) {
      commands.push({ projectId, operation, payload: structuredClone(payload), key });
      if (this.onCommand) {
        const result = await this.onCommand(operation, payload);
        if (result !== undefined) return result;
      }
      if (operation === 'receivers.report') return { data: { lease: 'ok', seq: payload.seq } };
      if (operation === 'inbox.ack') return { data: { through_event_cursor: payload.through_event_cursor } };
      if (operation === 'receivers.renew' || operation === 'receivers.release') return { data: {} };
      throw new Error(`Unexpected synthetic command ${operation}`);
    },
    commitMessage(body) {
      const seq = ++sequence;
      const eventId = uuidOf('eeeeeeee', seq);
      const messageId = uuidOf('ffffffff', seq);
      messages.set(messageId, {
        message_id: messageId, thread_id: messageId, author_agent_id: null, author_name: 'Sender',
        kind: 'text', body, attachments: [], created_at: new Date().toISOString(),
      });
      inbox.push({ event_id: eventId, event_seq: seq, event_type: 'message.created', entity_id: messageId,
        payload: JSON.stringify({ message_id: messageId }), acknowledged_at: null });
      return { eventId, messageId, seq };
    },
    emitFrame(frame) {
      frames.push(frame);
      if (waitFrame) { const wake = waitFrame; waitFrame = null; wake(); }
    },
    wake(projectId = ID.project) {
      this.emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: projectId }) });
    },
    disconnectStream() {
      disconnectRequested = true;
      if (waitFrame) { const wake = waitFrame; waitFrame = null; wake(); }
    },
  };
  if (beforeStart) await beforeStart(hub, { runtime, root, workDir, stateDir, workspace });
  const connector = await createConnector({
    config: {
      hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' },
      models: MODELS,
      harness: CODEX_HARNESS,
      codex: { executable: process.execPath, home: path.join(root, 'home'), workspace: workDir },
      stateDir,
      poll: { inboxMs, discoveryMs, backoffMs: [1], promptTimeoutMs: 500, permissionTimeoutMs: 200, failureBackoffMs: 20 },
    },
    hub,
    runtime,
    log: { info() {}, warn() {}, error() {}, debug() {} },
  });
  t.after(async () => { await connector.stop(); await rm(root, { recursive: true, force: true }); });
  return { hub, connector, runtime, root, workDir, stateDir, workspace, branchWorkspaces };
}

test('cold default input does not wait for the display catalog or for publication of the observed default', async t => {
  const runtime = new FakeRuntime();
  const report = Promise.withResolvers();
  let defaultPublication;
  let message;
  runtime.readNativeModelDefault = async () => assert.fail('Startup probed a display default');
  runtime.readModelServiceTiers = async () => assert.fail('An ordinary default turn probed the speed catalog');
  t.after(() => report.resolve());
  const { connector, hub } = await createHarness(t, {
    runtime, desired: null,
    entries: { receiver_model_settings_intent_read: true, receiver_native_model_defaults: true,
      receiver_branch_model_overrides: true, receiver_model_service_tiers: true },
    beforeStart(hub) {
      message = hub.commitMessage('First input uses the native default');
      const post = hub.post.bind(hub);
      hub.post = async (url, body) => {
        if (url === '/api/v1/receiver-model-settings/sync' && body.native_default) {
          defaultPublication = body;
          await report.promise;
        }
        return post(url, body);
      };
    },
  });
  try {
    await until(() => defaultPublication && connector.store.event(message.eventId)?.state === 'completed');
    assert.deepEqual(defaultPublication.native_default, { model_id: 'gpt-5', reasoning_effort: 'medium' });
    assert.equal(Object.hasOwn(defaultPublication, 'catalog'), false);
    assert.equal(hub.modelSyncs.length, 0, 'Native input completed while the display update was outstanding');
    assert.ok(hub.modelIntentReads.length >= 2, 'startup and first input confirm the effective intent');
    assert.deepEqual(runtime.prompts.map(({ model, reasoningEffort }) => [model, reasoningEffort]), [['gpt-5', 'medium']]);
  } finally { report.resolve(); }
});

test('the first input re-reads an explicit model change before the stream announces it', async t => {
  const { connector, hub, runtime } = await createHarness(t, {
    desired: null, entries: { receiver_model_settings_intent_read: true },
  });
  const route = connector.routes.get(ID.project);
  await until(() => connector.workspaceSubscription.hasModelVersion && !connector.hasPendingModelNotice() && !route.busy);
  hub.desired = structuredClone(MODEL_B);
  const message = hub.commitMessage('First input uses the freshly saved model');
  hub.wake();
  await until(() => connector.store.event(message.eventId)?.state === 'completed');
  assert.deepEqual(runtime.prompts.map(({ model, reasoningEffort }) => [model, reasoningEffort]), [['gpt-5-mini', 'high']]);
  assert.ok(hub.modelIntentReads.some(selection => selection?.revision === MODEL_B.revision));
  assert.ok(hub.modelSyncs.every(({ body }) => !Object.hasOwn(body, 'catalog')));
});

test('first-frame model change is confirmed before the first native submit and delivers once', async t => {
  const streamGate = Promise.withResolvers();
  const readGate = Promise.withResolvers();
  const runtime = new FakeRuntime();
  const f = await createHarness(t, {
    runtime,
    streamGate: streamGate.promise,
    entries: { receiver_model_settings: true },
    desired: MODEL_A,
    modelVersion: VERSION_A,
  });
  const { hub, connector } = f;
  const route = connector.routes.get(ID.project);
  assert.ok(route);
  await until(() => route.workspace?.receipt?.state === 'ready' && hub.inboxPulls.length >= 1 && !route.busy, 4000);
  const message = hub.commitMessage('First-frame model change');
  hub.readMessageGate = { messageId: message.messageId, entered: false, used: false, promise: readGate.promise };

  // The stream is still gated; trigger one normal route poll so the item is
  // admitted and blocks on message read before the first snapshot arrives.
  connector.scheduleRoute(route, 0);
  await until(() => hub.readMessageGate.entered, 4000);
  assert.equal(runtime.prompts.length, 0, 'no native input before the first-frame model version is confirmed');

  // The first authoritative snapshot now announces a newer model settings version.
  hub.desired = structuredClone(MODEL_B);
  hub.modelVersion = VERSION_B;
  streamGate.resolve();
  await until(() => hub.modelSyncs.some(item => item.desired.revision === MODEL_B.revision), 4000);
  await until(() => !connector.hasPendingModelNotice(), 4000);

  readGate.resolve();
  await until(() => runtime.prompts.length === 1 && connector.store.event(message.eventId)?.state === 'completed', 5000);
  await delay(50);
  assert.equal(runtime.prompts.length, 1, 'the native input must be submitted exactly once');
  assert.equal(runtime.prompts[0].model, 'gpt-5-mini');
  assert.equal(runtime.prompts[0].reasoningEffort, 'high');
  assert.ok(runtime.reconfigures.some(item => item.model === 'gpt-5-mini' && item.reasoningEffort === 'high'),
    'the new model target must be applied natively before submission');
  assert.ok(hub.sequenceLog.indexOf('model-sync:gpt-5-mini:high') >= 0);
});

test('message committed between the first empty inbox pull and stream establishment is pulled on connect', async t => {
  const streamGate = Promise.withResolvers();
  const runtime = new FakeRuntime();
  const f = await createHarness(t, { runtime, streamGate: streamGate.promise, inboxMs: 60000 });
  const { hub, connector } = f;
  const route = connector.routes.get(ID.project);
  await until(() => route.workspace?.receipt?.state === 'ready' && hub.inboxPulls.length >= 1, 4000);
  assert.equal(hub.eventQueries.length, 1, 'the stream is opened but not yet yielding its snapshot');
  assert.equal(hub.inboxPulls.every(pull => pull.items === 0), true, 'the first pull sees an empty Inbox');

  const message = hub.commitMessage('Committed during stream establishment');
  await delay(60);
  assert.equal(runtime.prompts.length, 0, 'no wake arrived for the pre-connect message');
  assert.equal(connector.store.event(message.eventId), null, 'the event is not pulled by the disconnected stream');

  streamGate.resolve();
  await until(() => runtime.prompts.length === 1
    && connector.store.event(message.eventId)?.state === 'completed'
    && connector.store.cursor(ID.project) === 1, 3000);
  assert.equal(runtime.prompts.length, 1);
  assert.equal(hub.inboxPulls.length >= 2, true, 'the connected snapshot triggers an immediate catch-up pull');
  assert.equal(connector.store.cursor(ID.project), 1);
});

test('reconnect confirms a model changed while disconnected and delivers the backlog exactly once', async t => {
  const runtime = new FakeRuntime();
  const f = await createHarness(t, { runtime, inboxMs: 60000, discoveryMs: 60000 });
  const { hub, connector } = f;
  const route = connector.routes.get(ID.project);
  await until(() => route.workspace?.receipt?.state === 'ready'
    && hub.eventQueries.length === 1
    && connector.modelSettings.synced
    && connector.modelSettings.confirmed(route, route.threadId, connector.modelIdentity(route))
    && hub.inboxPulls.length >= 1, 4000);
  await until(() => !route.busy, 4000);
  await delay(150);
  assert.equal(hub.connectionCount, 1, 'an idle stream stays connected without reconnect churn');
  assert.equal(hub.eventQueries.length, 1);
  const connectionsBefore = hub.connectionCount;

  const disconnectedAt = Date.now();
  hub.disconnectStream();
  hub.desired = structuredClone(MODEL_B);
  hub.modelVersion = VERSION_B;
  const first = hub.commitMessage('Backlog while disconnected 1');
  const second = hub.commitMessage('Backlog while disconnected 2');
  await until(() => hub.connectionCount > connectionsBefore, 500);
  assert.ok(Date.now() - disconnectedAt < 500, 'the first reconnect attempt must be immediate');

  await until(() => runtime.prompts.length === 2
    && connector.store.event(first.eventId)?.state === 'completed'
    && connector.store.event(second.eventId)?.state === 'completed'
    && connector.store.cursor(ID.project) === 2, 4000);
  await delay(60);
  assert.ok(hub.connectionCount > connectionsBefore, 'the workspace stream reconnected');
  assert.equal(runtime.prompts.length, 2, 'both backlogged inputs are submitted once');
  assert.deepEqual(runtime.prompts.map(item => [item.model, item.reasoningEffort]),
    [['gpt-5-mini', 'high'], ['gpt-5-mini', 'high']]);
  assert.equal(runtime.prompts[0].text.includes('Backlog while disconnected 1'), true);
  assert.equal(runtime.prompts[1].text.includes('Backlog while disconnected 2'), true);
  assert.equal(connector.store.cursor(ID.project), 2);
});

test('legacy Hub without workspace events keeps per-turn model synchronization and delivers once per turn', async t => {
  const runtime = new FakeRuntime();
  const f = await createHarness(t, {
    runtime,
    workspaceEvents: false,
    discoveryMs: 1000,
    inboxMs: 30,
    desired: MODEL_A,
    modelVersion: null,
  });
  const { hub, connector } = f;
  const route = connector.routes.get(ID.project);
  await until(() => route.workspace?.receipt?.state === 'ready' && !route.busy && hub.eventQueries.length === 0, 4000);
  await delay(60);
  hub.modelSyncs.length = 0;

  hub.desired = structuredClone(MODEL_B);
  const first = hub.commitMessage('Legacy turn one');
  await until(() => runtime.prompts.length === 1 && connector.store.event(first.eventId)?.state === 'completed', 4000);
  assert.equal(runtime.prompts.at(-1).model, 'gpt-5-mini');
  assert.equal(runtime.prompts.at(-1).reasoningEffort, 'high');
  const syncsAfterFirst = hub.modelSyncs.length;
  assert.ok(syncsAfterFirst >= 1, 'legacy delivery performs a per-turn model synchronization');

  hub.desired = { revision: 3, model_id: 'gpt-5', reasoning_effort: 'low' };
  const second = hub.commitMessage('Legacy turn two');
  await until(() => runtime.prompts.length === 2
    && connector.store.event(second.eventId)?.state === 'completed'
    && connector.store.cursor(ID.project) === 2, 4000);
  await delay(40);
  assert.equal(runtime.prompts.length, 2);
  assert.equal(runtime.prompts.at(-1).model, 'gpt-5');
  assert.equal(runtime.prompts.at(-1).reasoningEffort, 'low');
  assert.ok(hub.modelSyncs.length > syncsAfterFirst, 'each legacy turn re-checks model settings');
  assert.equal(hub.eventQueries.length, 0, 'an old Hub does not receive workspace event stream connections');
  assert.equal(connector.store.cursor(ID.project), 2);
});

test('zero-delay PARTICIPATION_STALE retry is scheduled immediately instead of waiting for inboxMs', async t => {
  const runtime = new FakeRuntime();
  const f = await createHarness(t, { runtime, inboxMs: 60000, discoveryMs: 60000 });
  const { hub, connector } = f;
  const route = connector.routes.get(ID.project);
  await until(() => route.workspace?.receipt?.state === 'ready'
    && !route.busy
    && connector.modelSettings.confirmed(route, route.threadId, connector.modelIdentity(route)), 4000);

  runtime.firstPromptError = Object.assign(new Error('Synthetic pre-submit participation race'), {
    code: 'PARTICIPATION_STALE', nativeInputNotSubmitted: true, retryable: true,
  });
  const message = hub.commitMessage('Retry immediately after stale');
  const started = Date.now();
  hub.wake();
  await until(() => runtime.prompts.length === 1 && connector.store.event(message.eventId)?.state === 'completed', 2000);
  const elapsed = Date.now() - started;
  await delay(60);
  assert.equal(runtime.attempts, 2, 'the first pre-submit attempt fails stale, the retry submits once');
  assert.equal(runtime.prompts.length, 1, 'the native input is submitted exactly once');
  assert.ok(elapsed < 1500, `zero-delay stale retry must not wait inboxMs=60000 (took ${elapsed}ms)`);
});

test('startup merges meta, reuses the valid lease, and defers account refreshes until delivery is armed', async t => {
  const runtime = new FakeRuntime();
  runtime.readQuotaSnapshot = async () => null;
  const f = await createHarness(t, {
    runtime,
    visible: false,
    workspaceEvents: false,
    entries: {
      receiver_extensions: true,
      receiver_lifetime_costs: true,
      receiver_quotas: true,
      receiver_usage_ledger: true,
      receiver_request_usage: false,
    },
  });
  const { hub } = f;
  assert.equal(hub.metaCalls, 1, 'startup must read /meta once and reuse it for discovery');
  assert.equal(hub.contractMeta?.entries?.receiver_workspaces, true, 'contract version must reuse that same meta response');
  const renews = hub.commands.filter(command => command.operation === 'receivers.renew');
  assert.equal(renews.length, 1, 'extension/cost/quota/usage sync must reuse the valid startup lease');
  assert.ok(hub.posts.some(post => post.url === '/api/v1/receiver-extensions/sync'));
  assert.ok(hub.posts.some(post => post.url === '/api/v1/receiver-costs/sync'));
  assert.ok(hub.posts.some(post => post.url === '/api/v1/receiver-quotas/sync'));
  assert.ok(hub.posts.some(post => post.url === '/api/v1/receiver-usage/sync'));
  assert.equal(hub.eventQueries.length, 0, 'legacy workspace stream stays disabled');
});

class RecordingRuntime extends FakeRuntime {
  async prompt(threadId, text, options = {}) {
    this.onPromptBeforeSubmit?.();
    return super.prompt(threadId, text, options);
  }
}

test('a pending first input shares the same-generation ready receipt in one pre-submit report', async t => {
  let hubRef = null;
  let preload = null;
  let beforePromptReports = null;
  const runtime = new RecordingRuntime();
  const f = await createHarness(t, {
    runtime,
    desired: MODEL_A,
    modelVersion: null,
    entries: { receiver_model_settings: false, receiver_turn_controls: true },
    beforeStart: hub => {
      hubRef = hub;
      preload = hub.commitMessage('Queued before workspace opens');
      runtime.onPromptBeforeSubmit = () => {
        beforePromptReports = hub.commands.filter(command => command.operation === 'receivers.report')
          .map(command => structuredClone(command.payload));
      };
    },
  });
  const route = f.connector.routes.get(ID.project);
  await until(() => runtime.prompts.length === 1
    && f.connector.store.event(preload.eventId)?.state === 'completed'
    && !route.executing, 4000);
  await delay(40);
  assert.equal(runtime.prompts.length, 1, 'the queued input is submitted once');
  assert.ok(beforePromptReports, 'captured the report state before native submit');
  assert.equal(beforePromptReports.length, 1, 'ready receipt and first pre-submit confirmation share one report');
  const combined = beforePromptReports[0];
  assert.equal(combined.workspace?.state, 'ready');
  assert.equal(combined.workspace?.generation, 1);
  assert.equal(combined.activity, 'responding');
  assert.equal(combined.queue?.in_flight, 1);
  assert.ok(combined.active_turn?.execution_id, 'the combined report publishes the active turn before native submit');
  assert.ok(hubRef.commands.some(command => command.operation === 'receivers.report'
    && command.payload.workspace?.state === 'ready'), 'the Hub received the workspace receipt');
});

test('an idle route without pending input still reports its ready receipt immediately', async t => {
  let hubRef = null;
  let beforePromptReports = null;
  const runtime = new RecordingRuntime();
  const f = await createHarness(t, {
    runtime,
    desired: MODEL_A,
    modelVersion: null,
    entries: { receiver_model_settings: false, receiver_turn_controls: true },
    beforeStart: hub => {
      hubRef = hub;
      runtime.onPromptBeforeSubmit = () => {
        beforePromptReports = hub.commands.filter(command => command.operation === 'receivers.report')
          .map(command => structuredClone(command.payload));
      };
    },
  });
  const route = f.connector.routes.get(ID.project);
  await until(() => route.workspace?.receipt?.state === 'ready'
    && hubRef.commands.some(command => command.operation === 'receivers.report'
      && command.payload.workspace?.state === 'ready'), 4000);
  const readyReports = hubRef.commands.filter(command => command.operation === 'receivers.report'
    && command.payload.workspace?.state === 'ready');
  assert.equal(readyReports.length, 1);
  assert.equal(readyReports[0].payload.activity, 'idle');
  assert.equal(runtime.prompts.length, 0, 'readiness does not wait for an input');

  const message = hubRef.commitMessage('Arrives after the ready receipt');
  hubRef.wake();
  await until(() => runtime.prompts.length === 1
    && f.connector.store.event(message.eventId)?.state === 'completed', 4000);
  assert.equal(beforePromptReports.length, 2, 'the later first turn adds only its own pre-submit report');
  assert.equal(beforePromptReports[1].activity, 'responding');
  assert.equal(beforePromptReports[1].workspace?.state, 'ready');
});

test('a deferred ready report still refuses native input on a stale pre-submit confirmation and retries', async t => {
  let hubRef = null;
  let preload = null;
  let refusedOnce = false;
  let firstAttempt = null;
  let promptsAtRefusal = null;
  const runtime = new RecordingRuntime();
  const f = await createHarness(t, {
    runtime,
    desired: MODEL_A,
    modelVersion: null,
    entries: { receiver_model_settings: false, receiver_turn_controls: true },
    beforeStart: hub => {
      hubRef = hub;
      preload = hub.commitMessage('Queued stale check');
      hub.onCommand = (operation, payload) => {
        if (operation === 'receivers.report' && !refusedOnce && payload.activity === 'responding'
          && payload.queue?.in_flight === 1) {
          refusedOnce = true;
          firstAttempt = structuredClone(payload);
          promptsAtRefusal = runtime.prompts.length;
          throw Object.assign(new Error('PARTICIPATION_STALE'), { code: 'PARTICIPATION_STALE', status: 409 });
        }
        return undefined;
      };
    },
  });
  const route = f.connector.routes.get(ID.project);
  await until(() => runtime.prompts.length === 1 && !route.executing, 5000);
  await delay(40);
  assert.equal(refusedOnce, true);
  assert.equal(promptsAtRefusal, 0, 'the rejected combined report prevented native submit');
  assert.equal(firstAttempt.workspace?.state, 'ready');
  assert.ok(firstAttempt.active_turn?.execution_id);
  assert.equal(runtime.prompts.length, 1, 'after refreshing participation it submits exactly once');
  assert.ok(hubRef.commands.filter(command => command.operation === 'receivers.report'
    && command.payload.activity === 'responding').length >= 2, 'the confirmation is retried after refresh');
  assert.equal(f.connector.store.event(preload.eventId)?.state, 'completed');
});

test('a Hub stop request arriving at the combined pre-submit report prevents native input', async t => {
  const runtime = new RecordingRuntime();
  const f = await createHarness(t, {
    runtime,
    desired: MODEL_A,
    modelVersion: null,
    entries: { receiver_model_settings: false, receiver_turn_controls: true },
    inboxMs: 60000,
    discoveryMs: 60000,
  });
  const route = f.connector.routes.get(ID.project);
  await until(() => route.workspace?.receipt?.state === 'ready' && route.signature != null && !route.busy, 4000);

  const messageId = uuidOf('ffffffff', 99);
  const eventId = uuidOf('eeeeeeee', 99);
  f.hub.messages.set(messageId, {
    message_id: messageId, thread_id: messageId, author_agent_id: null, author_name: 'Sender',
    kind: 'text', body: 'Queued behind a reopened workspace', attachments: [], created_at: new Date().toISOString(),
  });
  await f.connector.store.ingest({
    eventId, projectId: ID.project, seq: f.connector.store.cursor(ID.project) + 1,
    type: 'message.created', payload: { message_id: messageId },
  });
  f.workspace.generation = 2;
  f.workspace.request_id = uuidOf('77777777', 2);

  let stopReport = null;
  let stopSent = false;
  const generationReports = [];
  f.hub.onCommand = async (operation, payload) => {
    if (operation === 'receivers.report' && payload.workspace?.generation === 2 && !stopSent)
      generationReports.push(structuredClone(payload));
    if (operation === 'receivers.report' && payload.workspace?.generation === 2
      && payload.activity === 'responding' && payload.active_turn && !stopSent) {
      stopSent = true;
      stopReport = structuredClone(payload);
      f.hub.stopRequest = {
        request_id: uuidOf('88888888', 1),
        receiver_instance_id: payload.receiver_instance_id,
        membership_id: payload.membership_id,
        generation: payload.workspace.generation,
        execution_id: payload.active_turn.execution_id,
        action_id: payload.active_turn.action_id,
        state: 'requested',
      };
      await f.connector.syncTurnControls();
    }
    return undefined;
  };

  await f.connector.discover();
  f.connector.scheduleRoute(route, 0);
  await until(() => stopSent && !route.executing && f.connector.store.event(eventId)?.state === 'unknown', 5000);
  await delay(40);
  assert.equal(runtime.prompts.length, 0, 'the stop request prevents a native prompt after the combined report');
  assert.equal(generationReports.length, 1, 'the reopened generation published only the combined report before the stop');
  assert.equal(stopReport.workspace?.state, 'ready');
  assert.ok(stopReport.active_turn?.execution_id, 'the Hub could target the published active turn');
  assert.equal(f.connector.queueCounts(route).queued, 0, 'the stopped input is not left queued');
});

test('an old Hub without workspace or turn-control capabilities still delivers with the legacy report path', async t => {
  let preload = null;
  let hubRef = null;
  const runtime = new RecordingRuntime();
  const f = await createHarness(t, {
    runtime,
    workspaceEvents: false,
    desired: MODEL_A,
    modelVersion: null,
    entries: {
      receiver_workspaces: false,
      receiver_workspace_events: false,
      receiver_turn_controls: false,
      receiver_model_settings: false,
    },
    beforeStart: hub => {
      hubRef = hub;
      preload = hub.commitMessage('Legacy Hub queued input');
    },
  });
  const route = f.connector.routes.get(ID.project);
  await until(() => runtime.prompts.length === 1
    && f.connector.store.event(preload.eventId)?.state === 'completed'
    && !route.executing, 4000);
  await delay(40);
  assert.equal(runtime.prompts.length, 1);
  const preSubmit = hubRef.commands.filter(command => command.operation === 'receivers.report'
    && command.payload.activity === 'responding' && command.payload.queue?.in_flight === 1);
  assert.ok(preSubmit.length >= 1, 'legacy pre-submit report is still sent');
  assert.equal(preSubmit[0].payload.workspace, undefined, 'old Hub does not receive a workspace receipt');
  assert.equal(preSubmit[0].payload.active_turn, undefined, 'old Hub does not receive turn-control fields');
  assert.equal(f.connector.store.event(preload.eventId)?.state, 'completed');
});

test('default Hub branch-session switches still coalesce one main route ready and first submit with model sync', async t => {
  let preload = null;
  let beforePromptReports = null;
  const runtime = new RecordingRuntime();
  const f = await createHarness(t, {
    runtime,
    branchSessions: true,
    desired: MODEL_A,
    modelVersion: VERSION_A,
    entries: { receiver_turn_controls: true },
    beforeStart: hub => {
      preload = hub.commitMessage('Queued on default branch-session Hub');
      runtime.onPromptBeforeSubmit = () => {
        beforePromptReports = hub.commands.filter(command => command.operation === 'receivers.report')
          .map(command => structuredClone(command.payload));
      };
    },
  });
  const route = f.connector.routes.get(ID.project);
  await until(() => runtime.prompts.length === 1
    && f.connector.store.event(preload.eventId)?.state === 'completed'
    && !route.executing, 5000);
  await delay(40);
  assert.equal(runtime.prompts.length, 1);
  assert.equal(f.connector.branchSessionsOn(), true, 'the harness exercises the default branch-session Hub switches');
  assert.equal(beforePromptReports.length, 1, 'single main route keeps one pre-submit report even with branch sessions and model sync enabled');
  const combined = beforePromptReports[0];
  assert.equal(combined.workspace?.state, 'ready');
  assert.equal(combined.workspace?.branch_id, '11111111-2222-4333-8444-555555555555');
  assert.equal(combined.activity, 'responding');
  assert.equal(combined.queue?.in_flight, 1);
  assert.ok(combined.active_turn?.execution_id);
});

test('an open extra branch keeps the aggregate ready-report path instead of deferring it', async t => {
  let preload = null;
  let beforePromptReports = null;
  const runtime = new RecordingRuntime();
  const f = await createHarness(t, {
    runtime,
    branchSessions: true,
    openBranches: 1,
    desired: MODEL_A,
    modelVersion: null,
    entries: { receiver_model_settings: false, receiver_turn_controls: true },
    beforeStart: hub => {
      preload = hub.commitMessage('Queued on base branch with linked branch open');
      runtime.onPromptBeforeSubmit = () => {
        beforePromptReports = hub.commands.filter(command => command.operation === 'receivers.report')
          .map(command => structuredClone(command.payload));
      };
    },
  });
  const route = f.connector.routes.get(ID.project);
  await until(() => runtime.prompts.length === 1
    && f.connector.store.event(preload.eventId)?.state === 'completed'
    && !route.executing, 5000);
  await delay(40);
  assert.equal(runtime.prompts.length, 1);
  assert.ok([...f.connector.routes.values()].some(item => item.extraBranch && f.connector.current(item)),
    'an extra branch route is open');
  assert.ok(beforePromptReports.length >= 2, 'the extra open branch retains the immediate aggregate ready report');
  assert.ok(beforePromptReports.some(item => item.activity !== 'responding' && item.workspace?.state === 'ready'),
    'the ready receipt was reported before any first submission');
  assert.ok(beforePromptReports.some(item => item.activity === 'responding' && item.queue?.in_flight === 1));
});

test('only messages newly ingested by a stable online wake read ahead, including after reconnect', async t => {
  const runtime = new FakeRuntime();
  const prepared = [];
  runtime.prepareToolHelp = (threadId, eventId, generation) => {
    prepared.push({ threadId, eventId, generation });
    return async () => () => true;
  };
  let cold;
  const { connector, hub } = await createHarness(t, {
    runtime,
    beforeStart(source) { cold = source.commitMessage('Cold delivery'); },
  });
  const route = connector.routes.get(ID.project);
  const settled = async message => until(() => !route.busy
    && connector.store.event(message.eventId)?.state === 'completed'
    && !connector.hasPendingModelNotice());
  const mature = () => {
    // Advance only the observed connection age, not the lease or retry clocks.
    const subscription = connector.workspaceSubscription;
    subscription.liveInboxStream.since = performance.now() - 2000;
    assert.ok(subscription.stableInboxStream);
  };

  await settled(cold);
  assert.deepEqual(prepared, []);
  const threadId = route.threadId;
  const generation = route.binding.workspace.generation;
  mature();
  const online = hub.commitMessage('Online delivery');
  hub.wake();
  await settled(online);
  assert.deepEqual(prepared, [{ threadId, eventId: online.eventId, generation }]);

  const oldStream = connector.workspaceSubscription.liveInboxStream;
  hub.disconnectStream();
  const offline = hub.commitMessage('Offline delivery');
  await until(() => hub.connectionCount === 2 && connector.workspaceSubscription.liveInboxStream
    && connector.workspaceSubscription.liveInboxStream !== oldStream);
  await settled(offline);
  assert.equal(prepared.length, 1, 'a reconnect catch-up uses the normal final check');
  mature();
  const recovered = hub.commitMessage('Online after recovery');
  hub.wake();
  await settled(recovered);
  assert.deepEqual(prepared.map(p => p.eventId), [online.eventId, recovered.eventId]);
  assert.equal(runtime.hasToolCalls, 2, 'cold and recovery each checked at the input boundary');
  assert.deepEqual(runtime.prompts.map(p => p.threadId), Array(4).fill(threadId));
});

test('a changed stream cannot reuse a prepared tool check', async t => {
  const runtime = new FakeRuntime();
  const { connector, hub } = await createHarness(t, { runtime });
  const route = connector.routes.get(ID.project);
  await until(() => route.workspace?.receipt?.state === 'ready'
    && connector.workspaceSubscription.liveInboxStream && !route.busy && !connector.hasPendingModelNotice());
  const initial = connector.workspaceSubscription.liveInboxStream;
  initial.since = performance.now() - 2000;
  let entered = false;
  const release = Promise.withResolvers();
  runtime.prepareToolHelp = () => async () => {
    entered = true;
    await release.promise;
    return () => true;
  };
  const message = hub.commitMessage('Online before disconnect');
  hub.wake();
  try {
    await until(() => entered);
    assert.equal(runtime.prompts.length, 0);
    hub.disconnectStream();
    await until(() => connector.workspaceSubscription.liveInboxStream !== initial);
  } finally { release.resolve(); }
  await until(() => connector.store.event(message.eventId)?.state === 'completed');
  assert.equal(runtime.hasToolCalls, 1);
  assert.equal(runtime.prompts.length, 1);
});

test('startup starts the native runtime while project discovery is still in flight, before lease/report', async t => {
  const runtime = new FakeRuntime();
  const projectsGate = Promise.withResolvers();
  const order = [];
  let discoveryPending = false;
  let startedDuringDiscovery = false;
  const originalStart = runtime.start.bind(runtime);
  runtime.start = async () => {
    startedDuringDiscovery = discoveryPending;
    order.push('runtime.start');
    projectsGate.resolve();
    return originalStart();
  };
  const f = await createHarness(t, {
    runtime,
    beforeStart(hub) {
      const originalGet = hub.get.bind(hub);
      hub.get = async (url, query) => {
        if (url === '/api/v1/projects') {
          order.push('projects.start');
          discoveryPending = true;
          await Promise.race([projectsGate.promise, delay(500)]);
          order.push('projects.end');
          discoveryPending = false;
        }
        return originalGet(url, query);
      };
      const originalPost = hub.post.bind(hub);
      hub.post = async (url, body) => {
        order.push(`post:${url}`);
        return originalPost(url, body);
      };
      const originalCommand = hub.command.bind(hub);
      hub.command = async (projectId, operation, ...rest) => {
        order.push(`command:${operation}`);
        return originalCommand(projectId, operation, ...rest);
      };
    },
  });
  const { hub, connector } = f;
  assert.equal(startedDuringDiscovery, true, 'native runtime start overlaps Hub project discovery');
  assert.ok(order.indexOf('runtime.start') < order.indexOf('projects.end'),
    'native runtime start begins before discovery returns its project list');
  const route = connector.routes.get(ID.project);
  await until(() => route.workspace?.receipt?.state === 'ready' && !route.busy, 4000);
  const renew = order.indexOf('command:receivers.renew');
  const firstReport = order.indexOf('command:receivers.report');
  const firstModelSync = order.findIndex(item => item === 'post:/api/v1/receiver-model-settings/sync');
  assert.ok(renew >= 0, 'lease renewal still happens at startup');
  assert.ok(firstReport === -1 || renew < firstReport, 'lease renewal still precedes receiver reports');
  assert.ok(firstModelSync >= 0, 'model settings are synced after native readiness');
  assert.ok(renew < firstModelSync, 'lease renewal still precedes the startup model settings sync');
});

test('workspace preflight validation overlaps the initial model settings sync', async t => {
  let harnessRoot = null;
  let observedDuringModelSync = false;
  const f = await createHarness(t, {
    beforeStart(hub, { root, workDir }) {
      harnessRoot = path.join(workDir, '.harness');
      const originalPost = hub.post.bind(hub);
      let checked = false;
      hub.post = async (url, body) => {
        if (url === '/api/v1/receiver-model-settings/sync' && !checked) {
          checked = true;
          const deadline = Date.now() + 500;
          while (Date.now() < deadline) {
            if (await lstat(harnessRoot).then(() => true, () => false)) {
              observedDuringModelSync = true;
              break;
            }
            await delay(5);
          }
        }
        return originalPost(url, body);
      };
    },
  });
  const { connector } = f;
  const route = connector.routes.get(ID.project);
  await until(() => route.workspace?.receipt?.state === 'ready' && !route.busy, 4000);
  assert.ok(harnessRoot);
  assert.equal(observedDuringModelSync, true, 'workspace validation starts before the first model settings response');
  assert.equal(route.workspace.receipt.state, 'ready');
  assert.equal(connector.workspacePreflights.get(route), undefined, 'the preflight result is consumed by workspace application');
});

test('startup cleans up the overlapped runtime after a lease conflict, without opening a workspace', async t => {
  const runtime = new FakeRuntime();
  const resumeStart = Promise.withResolvers();
  const starts = [];
  const stop = runtime.stop.bind(runtime);
  const start = runtime.start.bind(runtime);
  runtime.start = async () => {
    starts.push('spawn');
    await resumeStart.promise;
    starts.push('started');
    return start();
  };
  runtime.stop = async () => {
    starts.push('stopped');
    await stop();
  };
  let stubHub;
  let workDir;
  await assert.rejects(createHarness(t, {
    runtime,
    beforeStart(hub, paths) {
      stubHub = hub;
      workDir = paths.workDir;
      t.after(() => rm(paths.root, { recursive: true }));
      hub.onCommand = operation => {
        if (operation !== 'receivers.renew') return;
        starts.push('conflict');
        resumeStart.resolve();
        throw Object.assign(new Error('Fixture lease conflict'), { code: 'RECEIVER_CONFLICT' });
      };
    },
  }), { code: 'RECEIVER_CONFLICT' });
  assert.deepEqual(starts, ['spawn', 'conflict', 'started', 'stopped']);
  assert.deepEqual(runtime.opens, []);
  assert.deepEqual(runtime.prompts, []);
  assert.equal(stubHub.connectionCount, 0);
  await assert.rejects(lstat(path.join(workDir, '.harness')), { code: 'ENOENT' });
});

test('workspace selector retargeted during preflight opens the new directory instead of stale preflight', async t => {
  const runtime = new FakeRuntime();
  let openedCwd = null;
  const originalOpen = runtime.open.bind(runtime);
  runtime.open = async options => {
    openedCwd ??= options.cwd;
    return originalOpen(options);
  };
  let connectorRef = null;
  const originalStart = Connector.prototype.start;
  Connector.prototype.start = function (...args) {
    connectorRef = this;
    return originalStart.apply(this, args);
  };
  try {
    const f = await createHarness(t, {
      runtime,
      async beforeStart(hub, { root, workDir, workspace }) {
        const target = path.join(root, 'new');
        const link = path.join(root, 'current');
        const linkType = process.platform === 'win32' ? 'junction' : 'dir';
        await mkdir(target, { recursive: true });
        await symlink(workDir, link, linkType);
        workspace.requested_path = link;
        const originalPost = hub.post.bind(hub);
        let retargeted = false;
        hub.post = async (url, body) => {
          if (!retargeted && url === '/api/v1/receiver-model-settings/sync') {
            retargeted = true;
            const route = connectorRef?.routes.get(ID.project);
            const deadline = Date.now() + 1000;
            while (Date.now() < deadline) {
              const entry = route && connectorRef.workspacePreflights?.get(route);
              if (entry) { await entry.promise; break; }
              await delay(5);
            }
            if (process.platform === 'win32') await rmdir(link); else await unlink(link);
            await symlink(target, link, linkType);
          }
          return originalPost(url, body);
        };
      },
    });
    const route = f.connector.routes.get(ID.project);
    await until(() => route.workspace?.receipt?.state === 'ready' && openedCwd != null, 4000);
    assert.equal(path.basename(openedCwd), 'new', 'native open must follow the retargeted selector');
    assert.equal(await realpath(f.workspace.requested_path), await realpath(path.join(f.root, 'new')));
    assert.equal(await lstat(path.join(f.root, 'new', '.harness')).then(info => info.isDirectory(), () => false), true,
      'the new directory must receive its own prepared metadata');
  } finally {
    Connector.prototype.start = originalStart;
  }
});

test('workspace selector removed during preflight reports failure instead of reusing stale preflight', async t => {
  let connectorRef = null;
  const originalStart = Connector.prototype.start;
  Connector.prototype.start = function (...args) {
    connectorRef = this;
    return originalStart.apply(this, args);
  };
  try {
    const f = await createHarness(t, {
      async beforeStart(hub, { root, workDir, workspace }) {
        const link = path.join(root, 'current');
        const linkType = process.platform === 'win32' ? 'junction' : 'dir';
        await symlink(workDir, link, linkType);
        workspace.requested_path = link;
        const originalPost = hub.post.bind(hub);
        let retargeted = false;
        hub.post = async (url, body) => {
          if (!retargeted && url === '/api/v1/receiver-model-settings/sync') {
            retargeted = true;
            const route = connectorRef?.routes.get(ID.project);
            const deadline = Date.now() + 1000;
            while (Date.now() < deadline) {
              const entry = route && connectorRef.workspacePreflights?.get(route);
              if (entry) { await entry.promise; break; }
              await delay(5);
            }
            if (process.platform === 'win32') await rmdir(link); else await unlink(link);
          }
          return originalPost(url, body);
        };
      },
    });
    const route = f.connector.routes.get(ID.project);
    await until(() => route.workspace?.receipt?.state === 'failed', 4000);
    assert.equal(f.runtime.opens.length, 0, 'a retargeted selector that no longer resolves must not open the old directory');
  } finally {
    Connector.prototype.start = originalStart;
  }
});
