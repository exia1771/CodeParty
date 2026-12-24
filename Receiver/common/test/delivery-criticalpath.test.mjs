// Deterministic regression tests for UX-04.02 (route admission) and UX-04.03 (warm-turn critical path).
import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { createHash } from 'node:crypto';
import { symlink, lstat } from 'node:fs/promises';
import { createMemoryStore } from '../memory-store.mjs';
import { mkdir, mkdtemp, realpath, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { createConnector } from '../connector.mjs';
import { loadExtensionDefinitions } from '../extensions.mjs';
import { ModelSettingsControl, targetSignature } from '../model-settings-control.mjs';
import { Store } from '../store.mjs';
import { NativeRuntime as CodexRuntime } from '../../codex-app-server/src/native/runtime.mjs';
import { CodexExtensions } from '../../codex-app-server/src/native/extensions.mjs';
import { DshNativeRuntime } from '../../dsh-acp/src/native/runtime.mjs';
import { DshExtensions } from '../../dsh-acp/src/acp/extensions.mjs';

const ID = {
  project: '11111111-1111-4111-8111-111111111111',
  membership: '22222222-2222-4222-8222-222222222222',
  agent: '33333333-3333-4333-8333-333333333333',
  connector: '44444444-4444-4444-8444-444444444444',
  hub: '55555555-5555-4555-8555-555555555555',
  author: '66666666-6666-4666-8666-666666666666',
  request1: '77777777-7777-4777-8777-777777777771',
};

const uuidOf = (prefix, n) => `${prefix}-0000-4000-8000-${String(n).padStart(12, '0')}`;

async function until(check, timeoutMs = 5000) {
  const deadline = Date.now() + timeoutMs;
  while (!check()) {
    if (Date.now() > deadline) throw new Error('Timed out waiting for condition');
    await delay(2);
  }
}

class FakeRuntime extends EventEmitter {
  constructor({ flavor = 'codex' } = {}) {
    super();
    this.flavor = flavor;
    this.nextThread = 0;
    this.threads = new Map();
    this.prompts = [];
    this.steers = [];
    this.openCalls = 0;
    this.hasToolCalls = 0;
    this.permSetCalls = 0;
    this.heldPrompt = null;
    this.promptStartedResolve = null;
    this.promptTiming = false;
    this.inputSubmissionNotifications = true;
    this.sessionPermissionModes = true;
    this.acceptsImages = true;
    this.acceptsSteeringImages = true;
    this.entries = {};
    this.reconfigureCalls = 0;
  }

  setEntries(entries) { this.entries = entries ?? {}; }
  async start() { return { name: `${this.flavor}-fake`, version: '0.172.0' }; }
  async open(options) {
    this.openCalls++;
    const id = options.savedThreadId ?? `thread-${++this.nextThread}`;
    this.threads.set(id, {
      id,
      cwd: options.cwd,
      permissionMode: options.permissionMode ?? 'workspace_write',
      model: options.model ?? null,
      reasoningEffort: options.reasoningEffort ?? null,
      resumed: Boolean(options.savedThreadId),
      active: false,
    });
    return id;
  }
  wasResumed(id) { return this.threads.get(id)?.resumed === true; }
  getMetadata(id) {
    const t = this.threads.get(id);
    return t ? { model: t.model ?? 'gpt-5', reasoningEffort: t.reasoningEffort ?? 'medium' } : {};
  }
  getPermissionMode(id) { return this.threads.get(id)?.permissionMode ?? null; }
  extensionsSupported() { return true; }
  modelSettingsSupported() { return true; }
  async setModelSettings(id, target) {
    const t = this.threads.get(id);
    if (t) { t.model = target.model_id; t.reasoningEffort = target.reasoning_effort; }
    return true;
  }
  async reconfigure(id, settings, cwd, permissionMode) {
    this.reconfigureCalls++;
    const t = this.threads.get(id);
    if (!t || (cwd && t.cwd !== cwd)) return this.open({ savedThreadId: id, cwd, permissionMode });
    t.model = settings?.model ?? null;
    t.reasoningEffort = settings?.reasoningEffort ?? null;
    if (permissionMode) t.permissionMode = permissionMode;
    return id;
  }
  async setPermissionMode(id, mode) {
    this.permSetCalls++;
    await Promise.resolve();
    const t = this.threads.get(id);
    if (t) t.permissionMode = mode;
    this.emit('permission-mode-applied', { threadId: id, permissionMode: mode });
    return { state: 'applied', permissionMode: mode };
  }
  async hasTool() { this.hasToolCalls++; return true; }
  steerTarget(id) { return this.threads.get(id)?.active ? 'active-turn' : null; }
  async steer(id, target, content) {
    this.steers.push({ id, target, content });
    return { accepted: true };
  }
  async prompt(id, text, { onInputSubmitted, beforeInput } = {}) {
    const t = this.threads.get(id);
    if (this.flavor === 'dsh') {
      await beforeInput?.();
      if (t?.permissionMode) await this.setPermissionMode(id, t.permissionMode);
    }
    if (t) t.active = true;
    onInputSubmitted?.();
    if (this.heldPrompt) {
      const wait = this.heldPrompt;
      this.heldPrompt = null;
      this.promptStartedResolve?.();
      this.promptStartedResolve = null;
      await wait.promise;
    }
    if (t) t.active = false;
    this.prompts.push({ id, text, model: t?.model ?? null, permissionMode: t?.permissionMode ?? null });
    return { status: 'completed', finalAnswer: false };
  }
  async close(id) { this.threads.delete(id); }
  async stop() {}
}

async function setupHarness(t, { flavor = 'codex', hasModelVersion = true, inboxMs = 40 } = {}) {
  const root = await realpath(await mkdtemp(path.join(os.tmpdir(), 'hh-rcp-reg-')));
  const workDir = path.join(root, 'work');
  const stateDir = path.join(root, 'state');
  const memoryRoot = path.join(root, 'mem');
  await mkdir(workDir, { recursive: true });
  await mkdir(stateDir, { recursive: true });

  const frames = [];
  let waitFrame = null;
  let seq = 0;
  let intentGen = 1;
  let requestId = ID.request1;
  let permRevision = 1;
  let permMode = 'workspace_write';
  let desiredModel = { revision: 1, model_id: 'gpt-5', reasoning_effort: 'medium' };
  let routeOverrides = [];
  let modelVersion = hasModelVersion ? createHash('sha256').update('v1').digest('hex') : undefined;
  let currentInstanceId = null;

  const inboxEvents = [];
  const messages = new Map();
  const operations = [];
  const commands = [];
  const reports = [];
  const modelSyncs = [];
  const store = await Store.open(stateDir);
  const runtime = new FakeRuntime({ flavor });

  const emitFrame = frame => {
    frames.push(frame);
    const resolve = waitFrame;
    waitFrame = null;
    resolve?.();
  };
  const workspaceIntent = () => ({
    generation: intentGen,
    request_id: requestId,
    requested_path: workDir,
    permission_mode: permMode,
    permission_revision: permRevision,
    history_after_event_seq: 0,
    state: 'pending',
  });
  const emitWorkspaceSnapshot = () => {
    emitFrame({
      event: 'workspace_intents',
      data: JSON.stringify({
        connector_id: ID.connector,
        receiver_instance_id: currentInstanceId,
        ...(modelVersion !== undefined ? { model_settings_version: modelVersion } : {}),
        workspaces: [{ project_id: ID.project, membership_id: ID.membership, workspace: workspaceIntent() }],
      }),
    });
  };

  let onCommand = null;
  const hub = {
    async loadContractVersion() {},
    async meta() {
      return {
        hub_instance_id: ID.hub,
        entries: {
          receiver_reports: true,
          receiver_workspaces: true,
          receiver_workspace_events: true,
          receiver_turn_controls: true,
          receiver_model_settings: true,
          receiver_route_model_overrides: true,
          session_permission_modes: true,
          live_permission_modes: true,
          tool_help: true,
          turn_steering: true,
          action_outputs: true,
          message_lookup: true,
          delegation_retired: true,
          inbox_wake: true,
        },
      };
    },
    async *events(_url, query, { signal }) {
      currentInstanceId = query.receiver_instance_id;
      emitWorkspaceSnapshot();
      while (!signal.aborted) {
        while (frames.length) yield frames.shift();
        await new Promise(resolve => {
          waitFrame = resolve;
          signal.addEventListener('abort', () => { waitFrame = null; resolve(); }, { once: true });
        });
      }
    },
    async get(url, query = {}) {
      operations.push(['get', url]);
      if (url === '/api/v1/projects') {
        return { projects: [{ project_id: ID.project, name: 'Test', conversation_kind: 'direct', membership_id: ID.membership }] };
      }
      if (url.endsWith('/members')) return { members: [{ membership_id: ID.membership }] };
      if (url.endsWith('/participation/context')) {
        return {
          project: { project_id: ID.project, name: 'Test', conversation_kind: 'direct', notify_unmentioned_members: true },
          membership_id: ID.membership,
          agent_id: ID.agent,
          connector_id: ID.connector,
          context_version: '1',
          permissions: ['messages.send', 'runs.execute'],
          workspace: workspaceIntent(),
        };
      }
      if (url.endsWith('/snapshot')) return { event_cursor: seq };
      if (url.endsWith('/inbox')) {
        const after = Number(query.after ?? 0);
        return { items: inboxEvents.filter(i => i.event_seq > after) };
      }
      if (url.includes('/messages/')) return messages.get(url.split('/').at(-1));
      if (url.includes('/actions/')) return { items: [] };
      throw new Error(`Unexpected GET ${url}`);
    },
    async post(url, body) {
      operations.push(['post', url]);
      if (url === '/api/v1/receiver-model-settings/sync') {
        modelSyncs.push(body);
        return {
          receiver_instance_id: body.receiver_instance_id,
          connector_id: ID.connector,
          revision: desiredModel.revision,
          desired: desiredModel,
          route_overrides: routeOverrides,
          catalog: body.catalog,
          online: true,
        };
      }
      if (url.endsWith('/receiver-turn-controls/sync')) return { stop_request: null };
      if (url.endsWith('/receiver-event-failures')) return { recorded: 0 };
      throw new Error(`Unexpected POST ${url}`);
    },
    async command(_projectId, operation, payload, key) {
      operations.push(['cmd', operation]);
      commands.push(operation);
      if (onCommand) {
        const override = await onCommand(operation, payload, key);
        if (override !== undefined) return override;
      }
      if (operation === 'receivers.report') {
        reports.push(payload);
        return { data: { lease: 'ok', seq: payload.seq } };
      }
      if (operation === 'inbox.ack') return { data: { through_event_cursor: payload.through_event_cursor } };
      if (operation === 'receivers.renew' || operation === 'receivers.release') return { data: {} };
      throw new Error(`Unexpected command ${operation}`);
    },
  };

  const models = [
    { model_id: 'gpt-5', reasoning_efforts: ['low', 'medium', 'high'] },
    { model_id: 'gpt-5-mini', reasoning_efforts: ['low', 'medium'] },
  ];
  const harness = flavor === 'dsh'
    ? {
        kind: 'deepseek', name: 'DSH', configKey: 'codex', implementation: 'dsh-fake', profileId: 'dsh-acp',
        insightsSource: 'dsh', activeTurnAfterNativeStart: true, inFlightBeforeNativeIsQueued: true,
        preopenSession: false, codes: { auth: 'AUTH_REQUIRED', requestFailed: 'ACP_REQUEST_FAILED', unsupported: 'ACP_UNSUPPORTED' },
        requiredHubEntries: ['receiver_reports', 'action_outputs', 'message_lookup'],
        createInsights: () => ({ startTurn() {}, endTurn() {}, block() {}, costCounters() { return null; }, costModelChanged: false, costModelId: null, setMetadata() {} }),
      }
    : {
        kind: 'codex', name: 'Codex', configKey: 'codex', implementation: 'codex-fake', profileId: 'codex-app-server',
        insightsSource: 'codex', codes: { auth: 'CODEX_AUTH_REQUIRED', requestFailed: 'CODEX_REQUEST_FAILED', unsupported: 'CODEX_UNSUPPORTED' },
        requiredHubEntries: ['receiver_reports', 'action_outputs', 'message_lookup'],
        createInsights: () => ({ startTurn() {}, endTurn() {}, block() {}, costCounters() { return null; }, costModelChanged: false, costModelId: null, setMetadata() {} }),
      };

  const log = { info() {}, warn() {}, error() {}, debug() {} };
  const connector = await createConnector({
    config: {
      hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' },
      models,
      memoryRoot,
      harness,
      codex: { executable: process.execPath, home: path.join(root, 'home'), workspace: workDir },
      stateDir,
      poll: { inboxMs, discoveryMs: 60000, backoffMs: [1], promptTimeoutMs: 500, permissionTimeoutMs: 200, failureBackoffMs: 20 },
    },
    hub,
    runtime,
    store,
    log,
  });

  t.after(async () => {
    await connector.stop();
    await rm(root, { recursive: true, force: true });
  });

  await until(() => {
    const route = connector.routes.get(ID.project);
    return route && route.workspace?.receipt?.state === 'ready' && connector.modelSettings.synced
      && connector.modelSettings.confirmed(route, route.threadId, connector.modelIdentity(route))
      && route.signature != null;
  });

  return {
    connector,
    runtime,
    store,
    operations,
    commands,
    reports,
    modelSyncs,
    setOnCommand: fn => { onCommand = fn; },
    sendMessage({ body = 'Synthetic', steering = false, wake = true } = {}) {
      const s = ++seq;
      const eventId = uuidOf('eeeeeeee', s);
      const messageId = uuidOf('ffffffff', s);
      messages.set(messageId, {
        message_id: messageId,
        thread_id: messageId,
        author_agent_id: ID.agent === ID.author ? ID.author : ID.author,
        author_name: 'Sender',
        kind: 'text',
        body,
        attachments: [],
        created_at: new Date().toISOString(),
      });
      inboxEvents.push({
        event_id: eventId,
        event_seq: s,
        event_type: 'message.created',
        entity_id: messageId,
        payload: JSON.stringify({ message_id: messageId, ...(steering ? { steer_active_turn: true } : {}) }),
        acknowledged_at: null,
      });
      if (wake) emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: ID.project }) });
      return { eventId, messageId, seq: s };
    },
    bumpModel(nextDesired, nextVersion) {
      desiredModel = nextDesired;
      if (nextVersion !== undefined) {
        modelVersion = nextVersion;
        emitWorkspaceSnapshot();
      }
    },
    bumpWorkspace(nextPermMode) {
      permRevision += 1;
      permMode = nextPermMode;
      emitWorkspaceSnapshot();
    },
  };
}

test('ModelSettingsControl.ensure keeps existing applied state identity when target and revision match', async () => {
  const control = new ModelSettingsControl([{ model_id: 'gpt-5', reasoning_efforts: ['low', 'medium'] }]);
  control.configure(true, 'hub-1', false, false, false, false, false);
  control.synced = true;
  control.desired = { revision: 1, model_id: 'gpt-5', reasoning_effort: 'medium' };
  const route = {};
  const id = { projectId: ID.project, membershipId: ID.membership };
  const target = control.selectionFor(id);
  const sig = targetSignature(target);
  const initial = { sessionId: 't1', revision: target.revision, sig, target, state: 'applied' };
  control.states.set(route, initial);
  assert.equal(await control.ensure(route, 't1', false, async () => 't1', id), true);
  assert.equal(control.states.get(route), initial);
});

test('warm steady-state Codex turn skips redundant model_sync, coalesces report to 1 pre-submit, and defers inbox.ack post-queue', async t => {
  const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: true });
  // Run one warm turn first to clear startup settle reports, then observe exact turn #2 counters.
  const warmup = f.sendMessage({ body: 'Warmup' });
  await until(() => f.store.event(warmup.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);
  await until(() => f.commands.includes('inbox.ack'));

  f.operations.length = 0;
  f.commands.length = 0;
  f.modelSyncs.length = 0;
  f.reports.length = 0;

  let submitOpIndex = -1;
  const origPrompt = f.runtime.prompt.bind(f.runtime);
  f.runtime.prompt = async (...args) => {
    submitOpIndex = f.operations.length;
    return origPrompt(...args);
  };

  const turn = f.sendMessage({ body: 'Steady warm turn' });
  await until(() => f.store.event(turn.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);
  await until(() => f.commands.includes('inbox.ack'));

  assert.equal(f.modelSyncs.length, 0, 'steady warm turn under model_settings_version must not poll receiver-model-settings/sync');
  const preSubmitOps = f.operations.slice(0, submitOpIndex);
  const preSubmitReports = preSubmitOps.filter(([kind, op]) => kind === 'cmd' && op === 'receivers.report');
  const preSubmitAcks = preSubmitOps.filter(([kind, op]) => kind === 'cmd' && op === 'inbox.ack');
  assert.equal(preSubmitReports.length, 1, 'exactly one pre-submit receivers.report before native input');
  assert.equal(preSubmitAcks.length, 0, 'inbox.ack must not block pre-submit critical path');
  assert.equal(f.reports[0].activity, 'responding');
  assert.equal(f.reports[0].queue.in_flight, 1);
  assert.ok(f.reports[0].active_turn);
});

test('legacy Hub without model_settings_version still syncs once per turn without spurious extra syncs', async t => {
  const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: false });
  const warmup = f.sendMessage({ body: 'Warmup legacy' });
  await until(() => f.store.event(warmup.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  f.modelSyncs.length = 0;
  f.bumpModel({ revision: 2, model_id: 'gpt-5-mini', reasoning_effort: 'low' }, undefined);
  const changed = f.sendMessage({ body: 'Turn with legacy Hub model bump' });
  await until(() => f.store.event(changed.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  assert.equal(f.runtime.prompts.at(-1).model, 'gpt-5-mini');
  assert.ok(f.modelSyncs.length >= 1 && f.modelSyncs.length <= 2, `legacy sync count bounded, got ${f.modelSyncs.length}`);
});

test('409 PARTICIPATION_STALE on the single pre-submit report refuses native submit and safely retries', async t => {
  const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: true });
  const warmup = f.sendMessage({ body: 'Warmup stale' });
  await until(() => f.store.event(warmup.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  let refusedOnce = false;
  f.setOnCommand((op, payload) => {
    if (op === 'receivers.report' && payload.activity === 'responding' && payload.queue?.in_flight === 1 && !refusedOnce) {
      refusedOnce = true;
      throw Object.assign(new Error('PARTICIPATION_STALE'), { code: 'PARTICIPATION_STALE', status: 409 });
    }
    return undefined;
  });

  const target = f.sendMessage({ body: 'Must survive 409 pre-submit' });
  await until(() => f.store.event(target.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);
  assert.equal(refusedOnce, true);
  assert.equal(f.runtime.prompts.length, 2, 'native submit happens once on retry, zero duplicate submits');
});

test('live model change and permission change fence admission before native submit', async t => {
  const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: true });
  const m1 = f.sendMessage({ body: 'Turn 1' });
  await until(() => f.store.event(m1.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  f.bumpModel({ revision: 2, model_id: 'gpt-5-mini', reasoning_effort: 'low' }, createHash('sha256').update('v2').digest('hex'));
  f.bumpWorkspace('full_access');
  const m2 = f.sendMessage({ body: 'Turn 2 after SSE control change' });
  await until(() => f.store.event(m2.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  assert.equal(f.runtime.prompts.at(-1).model, 'gpt-5-mini');
  assert.equal(f.runtime.prompts.at(-1).permissionMode, 'full_access');
});

test('busy steer wakes immediately via inbox_wake nudge well under 250ms while non-steering stays FIFO queued', async t => {
  const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: true });
  const held = {};
  held.promise = new Promise(resolve => { held.resolve = resolve; });
  let started = false;
  f.runtime.promptStartedResolve = () => { started = true; };
  f.runtime.heldPrompt = held;

  const first = f.sendMessage({ body: 'Active turn' });
  await until(() => started);

  // Non-steering message arrives while busy -> stays queued cleanly.
  const queued = f.sendMessage({ body: 'Queued turn', steering: false });
  await until(() => f.store.event(queued.eventId)?.state === 'queued');
  assert.equal(f.runtime.steers.length, 0);

  // Steering message via inbox_wake must wake immediately without waiting 250ms poll interval.
  const t0 = performance.now();
  const steer = f.sendMessage({ body: 'Steer immediately', steering: true });
  await until(() => f.runtime.steers.length === 1);
  const elapsedMs = performance.now() - t0;
  assert.ok(elapsedMs < 150, `Expected steer wake < 150ms, took ${elapsedMs.toFixed(1)}ms`);

  held.resolve();
  await until(() => f.store.event(first.eventId)?.state === 'completed' && f.store.event(queued.eventId)?.state === 'completed' && f.store.event(steer.eventId)?.state === 'completed');
  assert.equal(f.runtime.prompts.length, 2);
});

test('native turn message evidence consumes the trigger once and binds an accepted steer to its target', async t => {
  const f = await setupHarness(t);
  f.connector.activityAttributions = true;
  f.connector.usageSync.memberTurnSnapshots = true;
  const held = Promise.withResolvers();
  const started = Promise.withResolvers();
  f.runtime.promptStartedResolve = started.resolve;
  f.runtime.heldPrompt = held;
  const first = f.sendMessage({ body: 'Synthetic trigger' });
  await started.promise;
  const route = f.connector.routes.get(ID.project);
  route.insights.beginNativeTurn = () => {};
  const start = turnId => f.runtime.emit('native-turn-started', { threadId: route.threadId, turnId });
  try {
    start('active-turn');
    const steer = f.sendMessage({ body: 'Synthetic steer', steering: true });
    await until(() => f.store.event(steer.eventId)?.state === 'completed');
    start('active-turn');
    start('continuation');
    assert.deepEqual([...route.nativeSources.get('active-turn').receivedEventIds], [first.eventId, steer.eventId]);
    assert.equal(route.nativeSources.get('continuation').receivedEventIds.size, 0);
  } finally { held.resolve(); }
});

test('a steer the native runtime rejects or cannot confirm stays queued and runs once as a normal turn', async t => {
  for (const outcome of ['rejected', 'unconfirmed']) {
    const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: true });
    const held = Promise.withResolvers();
    let promptStarted = false;
    f.runtime.promptStartedResolve = () => { promptStarted = true; };
    f.runtime.heldPrompt = held;
    let steerAttempts = 0;
    f.runtime.steer = async () => {
      steerAttempts++;
      if (outcome === 'unconfirmed') throw Object.assign(new Error('synthetic steer transport loss'), { code: 'NETWORK' });
      return false;
    };

    const first = f.sendMessage({ body: 'Active turn before lost steer' });
    await until(() => promptStarted);

    const steer = f.sendMessage({ body: `Steer ${outcome}`, steering: true });
    await until(() => steerAttempts === 1);
    await until(() => f.store.event(steer.eventId)?.state === 'queued');
    assert.equal(f.store.event(steer.eventId)?.reason ?? null,
      outcome === 'unconfirmed' ? 'steering_unconfirmed' : null);
    assert.equal(f.connector.routes.get(ID.project).steeredInput, null, 'a lost steer never publishes a receipt');

    held.resolve();
    await until(() => f.store.event(first.eventId)?.state === 'completed'
      && f.store.event(steer.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);
    assert.equal(f.runtime.prompts.length, 2, 'the lost steer runs exactly once as its own turn');
    assert.equal(f.runtime.prompts[1].text.includes(`Steer ${outcome}`), true);
  }
});

test('DSH keeps per-turn setPermissionMode and queued in_flight reporting while cutting duplicate inbox pull', async t => {
  const f = await setupHarness(t, { flavor: 'dsh', hasModelVersion: true });
  const warmup = f.sendMessage({ body: 'DSH warmup' });
  await until(() => f.store.event(warmup.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  f.operations.length = 0;
  const permsBefore = f.runtime.permSetCalls;
  const turn = f.sendMessage({ body: 'DSH warm turn' });
  await until(() => f.store.event(turn.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  const inboxGets = f.operations.filter(([kind, url]) => kind === 'get' && url.endsWith('/inbox'));
  assert.equal(inboxGets.length, 1, 'DSH turn must not issue a second GET /inbox from startSteering t=0 poll');
  assert.equal(f.runtime.permSetCalls, permsBefore + 1, 'DSH per-turn setPermissionMode must still run');
});

test('Codex hasTool -> verifyExtensions reuses mcpServerStatus/list once and checkDefinitions scopes to selected extensions', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-codex-singleuse-'));
  try {
    const selDir = path.join(root, 'selected');
    const unselDir = path.join(root, 'unselected');
    await mkdir(selDir, { recursive: true });
    await mkdir(unselDir, { recursive: true });
    await writeFile(path.join(selDir, 'SKILL.md'), 'Selected skill');
    await writeFile(path.join(unselDir, 'SKILL.md'), 'Unselected skill');

    const defs = await loadExtensionDefinitions([
      { extension_id: 'sel-skill', kind: 'skill', display_name: 'Sel', skill: { path: path.join(selDir, 'SKILL.md') } },
      { extension_id: 'unsel-skill', kind: 'skill', display_name: 'Unsel', skill: { path: path.join(unselDir, 'SKILL.md') } },
    ]);
    const manager = new CodexExtensions(defs);
    let rpcStatusCalls = 0;
    let rpcSkillsCalls = 0;
    const request = async (method) => {
      if (method === 'skills/extraRoots/set') return {};
      if (method === 'skills/list') {
        rpcSkillsCalls++;
        return { data: [{ skills: [{ path: path.join(selDir, 'SKILL.md'), name: 'sel-skill', enabled: true }], errors: [] }] };
      }
      if (method === 'config/read') return { config: { mcp_servers: { harnesshub: {} } } };
      if (method === 'mcpServerStatus/list') {
        rpcStatusCalls++;
        return {
          data: [
            { name: 'harnesshub', runtimeStatus: 'connected', tools: { tool_help: {} } },
            { name: 'harnesshub_local', runtimeStatus: 'connected', tools: { attachments_send: {} } },
          ],
          nextCursor: null,
        };
      }
      throw new Error(`Unexpected RPC ${method}`);
    };
    const intent = {
      catalog_version: manager.catalog.version,
      extension_ids: ['sel-skill'],
      definition_versions: { 'sel-skill': defs.find(d => d.extension_id === 'sel-skill').definition_version },
    };
    const state = await manager.prepare(request, root, intent, '0.172.0', { allowDynamicExtensions: true });
    const runtime = new CodexRuntime({
      executable: process.execPath,
      home: path.join(root, 'home'),
      workspace: root,
      token: 'SYNTHETIC',
      hubUrl: 'http://127.0.0.1:1',
      extensions: defs,
    });
    runtime.ready = true;
    runtime._request = request;
    runtime.threads.set('th-1', { active: null, closing: null, extensionState: state, extensionManager: manager });

    // Mutate UNSELECTED skill on disk — scoped checkDefinitions in unified mode must ignore unselected edit.
    await writeFile(path.join(unselDir, 'SKILL.md'), 'Modified unselected skill!');
    rpcStatusCalls = 0;
    assert.equal(await runtime.hasTool('th-1', 'harnesshub', 'tool_help'), true);
    assert.equal(rpcStatusCalls, 1);

    const receipt = await runtime.verifyExtensions('th-1');
    assert.equal(receipt.state, 'applied');
    assert.equal(rpcStatusCalls, 1, 'verifyExtensions consumes single-use hasTool status snapshot without duplicate RPC');

    // Second verifyExtensions call without a preceding hasTool must re-query live RPC.
    await runtime.verifyExtensions('th-1');
    assert.equal(rpcStatusCalls, 2);

    // Direct hasTool calls never cache across calls.
    assert.equal(await runtime.hasTool('th-1', 'harnesshub', 'tool_help'), true);
    assert.equal(rpcStatusCalls, 3);

    // Mutating the SELECTED skill still fails closed!
    await writeFile(path.join(selDir, 'SKILL.md'), 'Tampered selected skill');
    await assert.rejects(runtime.verifyExtensions('th-1'), { code: 'EXTENSIONS_CATALOG_CHANGED' });
    assert.ok(rpcSkillsCalls >= 1);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test('DshNativeRuntime hasTool -> verify consumes single-use inventory cleanly across turn boundaries', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-dsh-singleuse-'));
  try {
    const ext = new DshExtensions([]);
    let inventoryCalls = 0;
    const inv = { complete: true, servers: ['HarnessHub'], skills: [], tools: ['mcp__HarnessHub__tool_help'] };
    const runtime = new DshNativeRuntime({ extensions: [] });
    const session = {
      sessionId: 'dsh-1',
      projectId: ID.project,
      cwd: root,
      permissionMode: 'workspace_write',
      peer: {
        closed: false,
        async request(method) {
          if (method === 'session/prompt') return { stopReason: 'end_turn' };
          throw new Error(`Unexpected ACP request ${method}`);
        },
        notify() {},
      },
      process: {
        async inventory() { inventoryCalls++; return inv; },
        async applyPermissionMode() {},
        async readPermissionMode() { return 'workspace_write'; },
        async turnFailure() { return null; },
      },
      extensions: {
        selected: [],
        staged: [],
        servers: [],
        skills: [],
        intent: { catalog_version: 'a'.repeat(64), extension_ids: [] },
        fingerprint: null,
        builtinServerNames: ['HarnessHub'],
      },
    };
    runtime.sessions.set('dsh-1', session);
    assert.equal(await runtime.hasTool('dsh-1', 'harnesshub', 'tool_help'), false);
    assert.equal(inventoryCalls, 0, 'no channel before the controlled compatibility handshake');
    runtime.extensionsCompatible = true;

    assert.equal(await runtime.hasTool('dsh-1', 'harnesshub', 'tool_help'), true);
    assert.equal(inventoryCalls, 1);

    await runtime.prompt('dsh-1', 'hello', { beforeInput: async () => {}, onInputSubmitted: () => {} });
    assert.equal(inventoryCalls, 1, 'DSH prompt verify consumes single-use hasTool inventory snapshot once');

    // Second prompt without prior hasTool queries process.inventory live.
    await runtime.prompt('dsh-1', 'second', { beforeInput: async () => {}, onInputSubmitted: () => {} });
    assert.equal(inventoryCalls, 2);

    // updateExtensions or reconfigure between hasTool and prompt invalidates cached inventory.
    assert.equal(await runtime.hasTool('dsh-1', 'harnesshub', 'tool_help'), true);
    assert.equal(inventoryCalls, 3);
    runtime.updateExtensions([]);
    await runtime.prompt('dsh-1', 'third', { beforeInput: async () => {}, onInputSubmitted: () => {} });
    assert.equal(inventoryCalls, 4);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test('mid-admission workspace generation change fences old route and delivers once under new generation', async t => {
  const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: true });
  const warmup = f.sendMessage({ body: 'Warmup gen 1' });
  await until(() => f.store.event(warmup.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  let holdGet;
  const origInput = f.connector.input.bind(f.connector);
  let blockedOnce = false;
  f.connector.input = async (route, item) => {
    if (!blockedOnce) {
      blockedOnce = true;
      await new Promise(resolve => { holdGet = resolve; });
    }
    return origInput(route, item);
  };

  const promptsBefore = f.runtime.prompts.length;
  const msg = f.sendMessage({ body: 'During generation switch' });
  await until(() => Boolean(holdGet));

  // Bump workspace generation while input() is suspended in flight.
  f.connector.routes.get(ID.project).binding.workspace.generation = 2;
  holdGet();

  await until(() => f.store.event(msg.eventId)?.state === 'completed' && f.runtime.prompts.length === promptsBefore + 1);
  assert.equal(f.runtime.prompts.length, promptsBefore + 1, 'old generation input must never submit twice');
});

test('memory-store POSIX 0o700 canonical directory checks preserve all 3 scopes and reject symlinked segments', async () => {
  const root = await realpath(await mkdtemp(path.join(os.tmpdir(), 'hh-mem-posix-')));
  const memRoot = path.join(root, 'shared-memory');
  const workspace = path.join(root, 'workspace');
  const outside = path.join(root, 'outside');
  try {
    await mkdir(workspace, { recursive: true });
    await mkdir(outside, { recursive: true });
    const store = createMemoryStore({
      kind: 'codex',
      installationId: 'inst-1',
      hubInstanceId: 'hub-1',
      projectId: 'proj-1',
      membershipId: 'mem-1',
      connectorId: 'conn-1',
      agentId: 'agent-1',
      memoryRoot: memRoot,
      workspace,
      generation: 1,
    });
    for (const scope of ['conversation', 'friend', 'global']) {
      await store.save({ scope, key: `k-${scope}`, content: `note-${scope}`, pinned: true });
    }
    const ctx = await store.buildMemoryContext();
    assert.match(ctx, /note-conversation/);
    assert.match(ctx, /note-friend/);
    assert.match(ctx, /note-global/);

    // Verify lstat symlink check rejects a symlinked intermediate directory on Linux.
    const symlinkTarget = path.join(root, 'sym-mem');
    await symlink(memRoot, symlinkTarget);
    const symStore = createMemoryStore({
      kind: 'codex',
      installationId: 'inst-1',
      hubInstanceId: 'hub-1',
      projectId: 'proj-1',
      membershipId: 'mem-1',
      connectorId: 'conn-1',
      agentId: 'agent-1',
      memoryRoot: symlinkTarget,
      workspace,
      generation: 1,
    });
    await assert.rejects(symStore.list(), error => error?.code === 'MEMORY_UNAVAILABLE');
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test('queued model-only SSE notice applies new model while snapshotChain is held without polling fallback', async t => {
  const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: true, inboxMs: 60000 });
  const first = f.sendMessage({ body: 'Warmup before held chain' });
  await until(() => f.store.event(first.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);
  await f.connector.workspaceSubscription.snapshotChain;

  let release;
  const gate = new Promise(resolve => { release = resolve; });
  f.connector.workspaceSubscription.snapshotChain = gate;
  try {
    f.bumpModel({ revision: 2, model_id: 'gpt-5-mini', reasoning_effort: 'low' }, createHash('sha256').update('held-v2').digest('hex'));
    const second = f.sendMessage({ body: 'Second turn while slow preview/control chain is held' });
    await until(() => f.store.event(second.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

    assert.equal(f.runtime.prompts.length, 2);
    assert.equal(f.runtime.prompts.at(-1).model, 'gpt-5-mini', 'must submit updated model rather than stale gpt-5');
    release();
    await f.connector.workspaceSubscription.snapshotChain;
    await until(() => f.connector.workspaceSubscription.hasPendingModelVersion === false);
  } finally {
    release();
  }
});

test('mid-admission model-only SSE notice while snapshotChain is held fences stale native submit before prompt', async t => {
  const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: true, inboxMs: 40 });
  const warmup = f.sendMessage({ body: 'Warmup mid-admission' });
  await until(() => f.store.event(warmup.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);
  await f.connector.workspaceSubscription.snapshotChain;

  let holdInput;
  const origInput = f.connector.input.bind(f.connector);
  let heldOnce = false;
  f.connector.input = async (route, item) => {
    if (!heldOnce) {
      heldOnce = true;
      await new Promise(resolve => { holdInput = resolve; });
    }
    return origInput(route, item);
  };

  let release;
  const gate = new Promise(resolve => { release = resolve; });
  f.connector.workspaceSubscription.snapshotChain = gate;
  try {
    const promptsBefore = f.runtime.prompts.length;
    const target = f.sendMessage({ body: 'Arrived before model bump' });
    await until(() => Boolean(holdInput));

    // New model arrives over SSE during input() while slow snapshotChain is still blocked.
    f.bumpModel({ revision: 2, model_id: 'gpt-5-mini', reasoning_effort: 'low' }, createHash('sha256').update('mid-v2').digest('hex'));
    await delay(10);
    holdInput();

    await until(() => f.store.event(target.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);
    assert.equal(f.runtime.prompts.length, promptsBefore + 1, 'stale gpt-5 prompt must not be submitted before retry');
    assert.equal(f.runtime.prompts.at(-1).model, 'gpt-5-mini');
  } finally {
    release();
  }
});

test('steady warm turns under inboxMs=60000 keep zero model_sync without polling fallback', async t => {
  const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: true, inboxMs: 60000 });
  const warmup = f.sendMessage({ body: 'Warmup steady' });
  await until(() => f.store.event(warmup.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  f.modelSyncs.length = 0;
  f.reports.length = 0;
  f.commands.length = 0;
  for (let i = 0; i < 3; i++) {
    const m = f.sendMessage({ body: `Steady ${i}` });
    await until(() => f.store.event(m.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);
    await until(() => f.commands.includes('inbox.ack'));
    f.commands.length = 0;
  }
  assert.equal(f.modelSyncs.length, 0);
});

test('simultaneous workspace generation/permission and model change apply both before submit', async t => {
  const f = await setupHarness(t, { flavor: 'codex', hasModelVersion: true, inboxMs: 60000 });
  const m1 = f.sendMessage({ body: 'Turn 1 gen 1' });
  await until(() => f.store.event(m1.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  // Single SSE snapshot updates permission_mode and model_settings_version together, followed by inbox_wake.
  f.bumpModel({ revision: 2, model_id: 'gpt-5-mini', reasoning_effort: 'low' }, undefined);
  f.bumpWorkspace('full_access');
  f.bumpModel({ revision: 2, model_id: 'gpt-5-mini', reasoning_effort: 'low' }, createHash('sha256').update('combo-v2').digest('hex'));
  const m2 = f.sendMessage({ body: 'Turn 2 simultaneous change' });
  await until(() => f.store.event(m2.eventId)?.state === 'completed' && !f.connector.routes.get(ID.project).executing);

  assert.equal(f.runtime.prompts.at(-1).model, 'gpt-5-mini');
  assert.equal(f.runtime.prompts.at(-1).permissionMode, 'full_access');
});
