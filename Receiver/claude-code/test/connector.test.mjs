// The shared connector driving the Claude runtime (scripted SDK, synthetic Hub): one directed
// message becomes one Claude turn, a native Bash request becomes a "Claude Code" Hub card whose
// answer goes back to that same request, and reports name the Claude receiver.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createConnector } from '../../codex-app-server/src/connector.mjs';
import { Store } from '../../dsh-acp/src/store.mjs';
import { currentLang, msg } from '../../common/locale.mjs';
import { CLAUDE_HARNESS } from '../src/harness.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { assistant, fakeSdk, result, streamEvent, system, toolResult } from './fake-sdk.mjs';

const ids = Array.from({ length: 16 }, (_, i) => `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`);
const [projectId, membershipId, agentId, connectorId, eventId, messageId, cardId] = ids;
const handled = () => {};
const log = { info: handled, warn: handled, error: handled, debug: handled };

async function until(condition, ms = 3000) {
  const start = performance.now();
  while (!condition()) {
    if (performance.now() - start > ms) throw new Error('Condition timeout');
    await new Promise(resolve => setTimeout(resolve, 5));
  }
}

function fakeHub({ autoApprove = true } = {}) {
  return {
    reports: [], commands: [], events: [], messages: new Map(), cards: new Map(), work: [],
    async loadContractVersion() {},
    async meta() { return { hub_instance_id: ids[15], entries: { receiver_reports: true, action_outputs: true, message_lookup: true, receiver_work: true } }; },
    async post(url, body) {
      assert.ok(url.endsWith('/receiver-work/sync'));
      this.work.push(structuredClone(body)); return { accepted: true };
    },
    async get(url, query = {}) {
      if (url === '/api/v1/projects') return { projects: [{ project_id: projectId, conversation_kind: 'direct', name: 'Synthetic' }] };
      if (url.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (url.endsWith('/participation/context')) return { project: { project_id: projectId, conversation_kind: 'direct', notify_unmentioned_members: false },
        membership_id: membershipId, agent_id: agentId, connector_id: connectorId, context_version: '1', permissions: ['messages.send', 'runs.execute'] };
      if (url.endsWith('/snapshot')) return { event_cursor: 100 };
      if (url.endsWith('/inbox')) return { items: this.events.filter(item => item.event_seq > (query.after ?? 0)) };
      if (url.includes('/interactions/')) return this.cards.get(url.split('/').at(-1)) ?? { state: 'pending', version: 1 };
      if (url.includes('/messages/')) return this.messages.get(url.split('/').at(-1));
      if (url.includes('/actions/')) return { items: [] };
      throw new Error(`Unexpected fake Hub read ${url}`);
    },
    async command(project, operation, payload, key) {
      this.commands.push({ project, operation, payload: structuredClone(payload), key });
      if (operation === 'receivers.report') {
        const reasons = new Set(['not_declared', 'version_unsupported', 'not_implemented', 'policy_disabled', 'failed_check', 'untested']);
        for (const [key, capability] of Object.entries(payload.capabilities)) {
          assert.ok(capability.reason == null || capability.state !== 'supported' && reasons.has(capability.reason),
            `capabilities.${key}.reason must be accepted by Hub`);
        }
        // The Hub's CommandValidation.VisibleAscii (1-64, \x21-\x7E): a space in agent_name was a 422 live (2026-11-07).
        for (const field of ['implementation', 'profile_id', 'agent_name', 'agent_version']) {
          const value = payload.receiver?.[field];
          if (value != null) assert.match(value, /^[\x21-\x7e]{1,64}$/, `receiver.${field}`);
        }
        this.reports.push(structuredClone(payload));
      }
      if (operation === 'interactions.create') {
        // The user approves the card shortly after it appears.
        if (autoApprove) setTimeout(() => this.cards.set(cardId, { state: 'answered', version: 2, response: { decision: 'approve' } }), 20);
        return { data: { interaction_id: cardId } };
      }
      return { data: {} };
    },
    message() {
      this.messages.set(messageId, { message_id: messageId, author_agent_id: ids[9], body: 'please run the tests', kind: 'text', created_at: new Date().toISOString() });
      this.events.push({ event_id: eventId, event_seq: 1, event_type: 'message.created', payload: JSON.stringify({ message_id: messageId }), acknowledged_at: null });
    },
  };
}

test('a directed message runs one Claude turn whose Bash request is approved on a Claude Code card', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-claude-connector-'));
  const store = await Store.open(path.join(dir, 'state'));
  const decisions = [];
  const sdk = fakeSdk({ onInput: async (q, message) => {
    assert.match(message.message.content, new RegExp(messageId), 'the prompt references the Hub message by id');
    assert.match(message.message.content, /Claude Code.*TaskCreate.*TaskUpdate/);
    q.emit(assistant([{ type: 'tool_use', id: 'plan-create', name: 'TaskCreate', input: { subject: 'Run tests' } }]));
    q.emit({ ...toolResult('plan-create'), tool_use_result: { task: { id: '1', subject: 'Run tests' } } });
    q.emit(assistant([{ type: 'tool_use', id: 'plan-start', name: 'TaskUpdate', input: { taskId: '1', status: 'in_progress' } }]));
    q.emit({ ...toolResult('plan-start'), tool_use_result: { success: true, taskId: '1', updatedFields: ['status'],
      statusChange: { from: 'pending', to: 'in_progress' } } });
    q.emit(assistant([{ type: 'tool_use', id: 'bash-1', name: 'Bash', input: { command: 'npm test', description: 'Run tests' } }]));
    decisions.push(await q.options.canUseTool('Bash', { command: 'npm test', description: 'Run tests' }, { signal: new AbortController().signal, toolUseID: 'bash-1' }));
    q.emit(toolResult('bash-1'));
    q.emit(assistant([{ type: 'tool_use', id: 'plan-end', name: 'TaskUpdate', input: { taskId: '1', status: 'completed' } }]));
    q.emit({ ...toolResult('plan-end'), tool_use_result: { success: true, taskId: '1', updatedFields: ['status'],
      statusChange: { from: 'in_progress', to: 'completed' } } });
    q.emit(assistant([{ type: 'tool_use', id: 'send-1', name: 'mcp__harnesshub__messages_send', input: { body: 'done' } }]));
    q.emit(toolResult('send-1'));
    q.emit(result());
  } });
  const config = { harness: CLAUDE_HARNESS, hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' },
    claude: { executable: null, home: path.join(dir, 'home'), workspace: path.join(dir, 'work'), model: null, reasoningEffort: null, windows: null },
    stateDir: store.dir, poll: { inboxMs: 15, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: null, permissionTimeoutMs: 2000, failureBackoffMs: 20 } };
  const runtime = new NativeRuntime({ ...config.claude, token: config.hub.token, hubUrl: config.hub.baseUrl, log, sdk });
  const hub = fakeHub();
  let instance;
  t.after(async () => { await instance?.stop(); await rm(dir, { recursive: true, force: true }); });
  instance = await createConnector({ config, hub, runtime, store, log });
  hub.message();
  await until(() => store.event(eventId)?.state === 'completed');
  await until(() => hub.work.at(-1)?.snapshot.plan[0]?.status === 'completed');
  assert.equal(hub.work.at(-1).snapshot.plan[0].text, 'Run tests');
  assert.ok(hub.work.at(-1).snapshot.steps.some(step => step.items.some(item => item.command === 'npm test')));

  assert.equal(sdk.queries.filter(query => query.inputs.length).length, 1, 'one Claude session received the message');
  assert.deepEqual(decisions, [{ behavior: 'allow', updatedInput: { command: 'npm test', description: 'Run tests' } }]);
  const card = hub.commands.find(item => item.operation === 'interactions.create');
  assert.equal(card.payload.title, msg('Claude Code 工具审批', 'Claude Code tool approval'));
  assert.match(card.payload.native_ref, /^claude-code:[a-f0-9]{64}$/);
  assert.equal(card.payload.action.summary, 'npm test');
  assert.match(card.key, /^claude-code-perm-/);
  assert.deepEqual(hub.commands.filter(item => item.operation === 'interactions.delivery').map(item => item.payload.state), ['received', 'applied']);
  const report = hub.reports.findLast(item => item.receiver);
  assert.equal(report.receiver.implementation, 'harnesshub-claude-code');
  assert.equal(report.receiver.profile_id, 'claude-code');
  assert.equal(report.receiver.agent_name, 'claude-code');
  assert.equal(report.receiver.agent_version, '2.1.319');
  const serialized = JSON.stringify(hub.reports);
  assert.ok(!serialized.includes('SYNTHETIC_TOKEN') && !serialized.includes('please run the tests'), 'reports carry no token or message text');
});

async function backgroundApprovalFixture(t) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-claude-background-approval-'));
  const store = await Store.open(path.join(dir, 'state'));
  const hub = fakeHub({ autoApprove: false });
  const meta = hub.meta.bind(hub), get = hub.get.bind(hub), post = hub.post.bind(hub);
  hub.meta = async () => {
    const value = await meta();
    Object.assign(value.entries, { receiver_workspaces: true, receiver_turn_controls: true,
      receiver_background_tasks: true, interaction_approval_scopes: true, interaction_operation_approvals: true });
    return value;
  };
  hub.get = async (url, query) => {
    const value = await get(url, query);
    if (url.endsWith('/participation/context')) value.workspace = {
      generation: 0, request_id: null, requested_path: null, history_after_event_seq: 0, state: 'pending', applied: null,
    };
    return value;
  };
  hub.post = async (url, body) => url.endsWith('/receiver-turn-controls/sync') ? { stop_request: null } : post(url, body);
  const sdk = fakeSdk({ onInput: (q, message) => q.emit(result({ user_message_uuids: [message.uuid] })) });
  const config = { harness: CLAUDE_HARNESS, hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' },
    claude: { executable: null, home: path.join(dir, 'home'), workspace: dir, model: null, reasoningEffort: null, windows: null },
    stateDir: store.dir, poll: { inboxMs: 15, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: null, permissionTimeoutMs: 2000, failureBackoffMs: 20 } };
  const runtime = new NativeRuntime({ ...config.claude, token: config.hub.token, hubUrl: config.hub.baseUrl, log, sdk });
  let instance;
  t.after(async () => { await instance?.stop(); await rm(dir, { recursive: true, force: true }); });
  instance = await createConnector({ config, hub, runtime, store, log });
  await until(() => instance.routes.get(projectId)?.threadId && instance.routes.get(projectId)?.workspace?.receipt?.state === 'ready');
  const route = instance.routes.get(projectId);
  const decisions = [];
  const request = { threadId: route.threadId, helperThreadId: 'synthetic-background-helper', turnId: 'helper-native-turn',
    kind: 'command', decisions: ['accept', 'acceptForSession', 'decline', 'cancel'],
    review: { summary: 'npm test', description: 'Run native checks', scope: dir, parametersSummary: null,
      fingerprint: 'a'.repeat(64), sessionScope: 'Only this exact command in this native session' },
    isCurrent: () => decisions.length === 0,
    respond: (decision, details) => {
      if (decisions.length) return false;
      decisions.push({ decision, details });
      return true;
    } };
  const card = () => hub.commands.find(item => item.operation === 'interactions.create');
  const answer = (decision, option = null) => hub.cards.set(cardId, { state: 'answered', version: 2,
    response: { decision, ...(option ? { approval_option_id: option } : {}) } });
  return { instance, route, hub, request, decisions, card, answer };
}

test('idle Claude helper gets a session-bound card and waiting report without a fabricated active turn', async t => {
  const f = await backgroundApprovalFixture(t);
  const pending = f.instance.approval(f.request);
  await until(() => f.card() || f.decisions.length);
  const card = f.card();
  assert.ok(card, 'a helper outside the main turn must get an approval card');
  assert.equal(card.payload.receiver_context.native_session_ref, f.request.threadId);
  assert.equal(card.payload.receiver_context.session_generation, 0);
  assert.equal(Object.hasOwn(card.payload, 'operation_context'), false);
  assert.deepEqual(card.payload.approval_options.map(option => option.scope), ['native_session']);
  assert.match(card.payload.body, /后台子代理|background subagent/i, 'the card must explain its background helper origin');
  await until(() => f.hub.reports.some(report => report.waiting_interaction_ids?.includes(cardId)));
  const report = f.hub.reports.findLast(item => item.waiting_interaction_ids?.includes(cardId));
  assert.equal(report.activity, 'waiting_user');
  assert.equal(report.queue.in_flight, 0);
  assert.equal(report.active_turn, null);
  f.answer('approve', 'native-session');
  await pending;
  assert.equal(f.decisions[0].decision, 'acceptForSession');
});

test('an explicit ask rule gets a once-only card despite a cached operation grant or pending steer', async t => {
  const f = await backgroundApprovalFixture(t);
  f.request.helperThreadId = null;
  f.request.forcePrompt = true;
  let borrowed = 0;
  const grant = { interactionId: 'cached-approval', ended: false, blocked: false,
    enqueue: async () => { borrowed++; }, use: async () => { borrowed++; }, close: async () => {} };
  f.route.operation = { threadId: f.route.threadId, turn: { id: 'parent-native-turn' }, approval: grant };
  f.route.steering = { gate: new Promise(() => {}) };
  const pending = f.instance.approval(f.request);
  await until(() => f.card() || f.decisions.length);
  const card = f.card();
  assert.ok(card, 'the explicit ask cannot reuse or wait for operation authority');
  assert.equal(borrowed, 0);
  assert.equal(Object.hasOwn(card.payload, 'operation_context'), false);
  assert.equal(Object.hasOwn(card.payload, 'approval_options'), false, 'neither operation nor session scope may be remembered');
  assert.match(card.payload.body, currentLang() === 'zh-CN' ? /人工确认/ : /manually|manual/i);
  f.answer('approve');
  await pending;
  assert.equal(f.decisions[0].decision, 'accept');
  assert.equal(grant.blocked, false);
  f.route.steering = null;
  f.route.operation = null;
});

test('helper approval bypasses parent operation and steer gates without poisoning the parent execution', async t => {
  const f = await backgroundApprovalFixture(t);
  let borrowed = 0;
  const operation = { threadId: f.route.threadId, turn: { id: 'parent-native-turn' }, approval: {
    ended: false, blocked: false, enqueue: async () => { borrowed++; f.request.respond('cancel'); }, close: async () => {} } };
  const execution = { stopRequested: false, permissionDenied: false };
  f.route.operation = operation;
  f.route.steering = { gate: Promise.resolve('unconfirmed'), scopeOutcome: 'unconfirmed' };
  f.instance.turnControls.active.set(f.route, execution);
  const pending = f.instance.approval(f.request);
  await until(() => f.card() || f.decisions.length);
  assert.ok(f.card(), 'helper permission cannot be refused because the parent steer scope is unavailable');
  assert.equal(borrowed, 0, 'a helper cannot inherit its parent operation grant');
  assert.equal(Object.hasOwn(f.card().payload, 'operation_context'), false);
  f.answer('reject');
  await pending;
  assert.equal(f.decisions[0].decision, 'decline');
  assert.equal(f.decisions[0].details?.reason, 'user_rejected');
  assert.equal(execution.permissionDenied, false, 'a helper denial is not the main execution denial');
  assert.equal(operation.approval.blocked, false);
  assert.equal(f.route.operation, operation);
  f.route.operation = null;
  f.route.steering = null;
  f.instance.turnControls.active.delete(f.route);
});

test('pending helper card survives parent completion and a new steer but ends on session generation change', async t => {
  const f = await backgroundApprovalFixture(t);
  const pending = f.instance.approval(f.request);
  await until(() => f.card() || f.decisions.length);
  assert.ok(f.card());
  const original = f.route.binding.workspace;
  f.route.operation = { threadId: f.route.threadId, turn: { id: 'new-parent-turn' }, approval: { close: async () => {} } };
  f.route.steering = { gate: Promise.resolve('unconfirmed'), scopeOutcome: 'unconfirmed' };
  await new Promise(resolve => setTimeout(resolve, 300));
  assert.deepEqual(f.decisions, [], 'a new parent turn or steer must not end the helper native request');
  f.route.binding.workspace = { ...original, generation: 1, request_id: ids[14] };
  await pending;
  assert.equal(f.decisions[0].decision, 'cancel');
  assert.ok(f.decisions[0].details?.reason, 'session invalidation must give a concrete cancellation reason');
  const withdrawal = f.hub.commands.find(item => item.operation === 'interactions.withdraw');
  assert.ok(withdrawal, 'the old session card must be withdrawn');
  assert.match(withdrawal.payload.reason, /会话身份|代次|session identity or generation/i, 'withdrawal must explain the actual session change');
  f.route.binding.workspace = original;
  f.route.operation = null;
  f.route.steering = null;
});

test('helper approval reasons reach Hub background activity without copying native tool arguments', async t => {
  const f = await backgroundApprovalFixture(t);
  const helperId = f.request.helperThreadId;
  f.instance.runtime.emit('background', { threadId: f.request.threadId, id: helperId,
    task: { kind: 'subagent', status: 'running', title: 'Synthetic worker' } });
  f.instance.runtime.emit('approval-state', { threadId: f.request.threadId, helperThreadId: helperId,
    status: 'pending', reason: 'awaiting_user', input: { command: 'synthetic-sensitive-command' } });
  await until(() => f.hub.work.some(item => item.snapshot?.background_tasks?.some(task =>
    task.id === helperId && /等待.*审批|waiting for tool approval/i.test(task.latest_activity ?? ''))));
  f.instance.runtime.emit('approval-state', { threadId: f.request.threadId, helperThreadId: helperId,
    status: 'cancelled', reason: 'session_changed', message: 'synthetic-sensitive-native-error',
    parametersSummary: 'synthetic-sensitive-parameters' });
  await until(() => f.hub.work.some(item => item.snapshot?.background_tasks?.some(task =>
    task.id === helperId && /会话身份|代次|session identity or generation/i.test(task.result ?? ''))));
  const task = f.hub.work.findLast(item => item.snapshot?.background_tasks?.some(task => task.id === helperId))
    .snapshot.background_tasks.find(task => task.id === helperId);
  assert.equal(task.status, 'running', 'a cancelled tool request is not a fabricated task cancellation');
  assert.match(task.latest_activity, /会话身份|代次|session identity or generation/i);
  assert.ok(!JSON.stringify(f.hub.work).includes('synthetic-sensitive-'), 'fixed activity reasons must not copy native tool arguments or error text');
});

for (const invalidation of ['native thread', 'receiver lease']) test(`pending helper card cancels with a reason when its ${invalidation} changes`, async t => {
  const f = await backgroundApprovalFixture(t);
  const pending = f.instance.approval(f.request);
  await until(() => f.card() || f.decisions.length);
  assert.ok(f.card());
  const originalThread = f.route.threadId, originalLease = f.instance.leaseAt, originalFreeze = f.instance.frozenUntil;
  if (invalidation === 'native thread') f.route.threadId = ids[13];
  else {
    f.instance.leaseAt = -Infinity;
    f.instance.frozenUntil = performance.now() + 10000;
  }
  try {
    await pending;
    assert.equal(f.decisions[0].decision, 'cancel');
    assert.ok(f.decisions[0].details?.reason, `${invalidation} invalidation must give a concrete cancellation reason`);
    assert.ok(f.hub.commands.some(item => item.operation === 'interactions.withdraw'));
  } finally {
    f.route.threadId = originalThread;
    f.instance.leaseAt = originalLease;
    f.instance.frozenUntil = originalFreeze;
  }
});

test('Claude background completion resumes the same session with a valid active-turn report', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-claude-wake-'));
  const store = await Store.open(path.join(dir, 'state'));
  const hub = fakeHub();
  const meta = hub.meta.bind(hub), get = hub.get.bind(hub), command = hub.command.bind(hub), post = hub.post.bind(hub);
  hub.meta = async () => {
    const value = await meta();
    Object.assign(value.entries, { receiver_workspaces: true, receiver_turn_controls: true, receiver_background_tasks: true });
    return value;
  };
  hub.get = async (url, query) => {
    const value = await get(url, query);
    if (url.endsWith('/participation/context')) value.workspace = {
      generation: 0, request_id: null, requested_path: null, history_after_event_seq: 0, state: 'pending', applied: null,
    };
    return value;
  };
  hub.post = async (url, body) => url.endsWith('/receiver-turn-controls/sync') ? { stop_request: null } : post(url, body);
  const invalid = [];
  const outputReads = [];
  hub.command = async (project, operation, payload, key) => {
    if (operation === 'receivers.report' && payload.active_turn &&
      (!['responding', 'waiting_user'].includes(payload.activity) || payload.queue.in_flight < 1)) {
      invalid.push(payload);
      throw Object.assign(new Error('active_turn requires current in-flight work'), { code: 'VALIDATION_ERROR', status: 422 });
    }
    return command(project, operation, payload, key);
  };
  const sdk = fakeSdk({ onInput: async (q, message) => {
    if (q.inputs.length === 1) q.emit(system('task_started', {
      session_id: message.session_id, task_id: 'build', run_id: 'build-run', description: 'Build project',
      task_type: 'local_bash', is_backgrounded: true,
    }));
    else {
      assert.equal(store.event(eventId).state, 'completed', 'continuation does not reopen the source Inbox event');
      assert.equal(hub.reports.at(-1).queue.in_flight, 1);
      assert.ok(hub.reports.at(-1).active_turn);
      assert.match(message.message.content, /Synthetic build tail: \[REDACTED\]/);
      assert.doesNotMatch(message.message.content, /SYNTHETIC_TOKEN/);
      assert.equal((await q.options.canUseTool('mcp__harnesshub__messages_send', { body: 'done' })).behavior, 'allow');
    }
    q.emit(result({ user_message_uuids: [message.uuid] }));
  } });
  const config = { harness: CLAUDE_HARNESS, hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' },
    claude: { executable: null, home: path.join(dir, 'home'), workspace: dir, model: null, reasoningEffort: null, windows: null },
    stateDir: store.dir, poll: { inboxMs: 15, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: null, permissionTimeoutMs: 2000, failureBackoffMs: 20 } };
  const runtime = new NativeRuntime({ ...config.claude, token: config.hub.token, hubUrl: config.hub.baseUrl, log, sdk });
  let instance;
  t.after(async () => { await instance?.stop(); await rm(dir, { recursive: true, force: true }); });
  instance = await createConnector({ config, hub, runtime, store, log });
  hub.message();
  await until(() => store.event(eventId)?.state === 'completed');
  await until(() => !instance.routes.get(projectId).executing);
  const q = sdk.queries.find(query => query.inputs.length);
  assert.equal(q.inputs.length, 1);
  q.getTaskOutput = async id => {
    outputReads.push(id);
    const output = 'Synthetic build tail: SYNTHETIC_TOKEN';
    return { output, total_bytes: Buffer.byteLength(output), truncated: false };
  };
  q.emit(system('task_notification', { session_id: q.inputs[0].session_id, task_id: 'build', run_id: 'build-run',
    status: 'completed', summary: 'Build succeeded' }));
  await until(() => q.inputs.length === 2);
  await until(() => !instance.routes.get(projectId).executing);
  await until(() => hub.work.some(work => work.snapshot.background_tasks?.some(task => task.id === 'build' && task.status === 'completed')));
  const snapshots = hub.work.flatMap(work => work.snapshot.background_tasks ?? []);
  assert.ok(snapshots.some(task => task.id === 'build' && task.result === 'Synthetic build tail: [REDACTED]'));
  assert.deepEqual(outputReads, ['build']);
  assert.deepEqual(invalid, []);
  await instance.report(instance.routes.get(projectId), { force: true });
  assert.equal(hub.reports.at(-1).queue.in_flight, 0);
  assert.equal(hub.reports.at(-1).active_turn, null);
  assert.equal(store.event(eventId).state, 'completed');
  assert.equal(sdk.queries.filter(query => query.inputs.length).length, 1);
});

test('Claude publishes deduplicated main-loop speed, context and cache before result and keeps result timing separate', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-claude-speed-'));
  const store = await Store.open(path.join(dir, 'state'));
  const finish = Promise.withResolvers();
  const sdk = fakeSdk({ onInput: async q => {
    const emit = (id, output, extra = {}) => q.emit({ ...assistant([{ type: 'text', text: 'ok' }], { id,
      usage: { input_tokens: 20, cache_read_input_tokens: 70, cache_creation_input_tokens: 10, output_tokens: output } }), ...extra });
    await new Promise(resolve => setTimeout(resolve, 10));
    q.emit(assistant([], { id: 'm1', usage: { input_tokens: 20, output_tokens: 1 } }));
    emit('m1', 20);
    emit('helper', 1000, { parent_tool_use_id: 'helper-call' });
    emit('m2', 30);
    emit('m2', 30);
    await finish.promise;
    q.emit(result({ usage: { output_tokens: 55 }, modelUsage: { synthetic: { contextWindow: 200000 } }, result: 'done' }));
  } });
  const config = { harness: CLAUDE_HARNESS, hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' },
    claude: { home: path.join(dir, 'home'), workspace: dir, model: null, reasoningEffort: null },
    stateDir: store.dir, poll: { inboxMs: 15, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: null, permissionTimeoutMs: 2000 } };
  const runtime = new NativeRuntime({ ...config.claude, token: config.hub.token, hubUrl: config.hub.baseUrl, sdk, log });
  const hub = fakeHub();
  const meta = hub.meta;
  hub.meta = async () => {
    const value = await meta();
    Object.assign(value.entries, { receiver_runtime: true, receiver_session_usage: true,
      receiver_output_throughput: true, receiver_output_throughput_checkpoints: true });
    return value;
  };
  let instance;
  t.after(async () => { finish.resolve(); await instance?.stop(); await rm(dir, { recursive: true, force: true }); });
  instance = await createConnector({ config, hub, runtime, store, log });
  hub.message();
  await until(() => hub.reports.some(r => r.runtime?.output_throughput?.output_tokens.value === 50));
  const live = hub.reports.find(r => r.runtime?.output_throughput?.output_tokens.value === 50).runtime;
  assert.equal(live.turn, null);
  assert.equal(live.output_throughput.timing_basis, 'turn_elapsed');
  assert.equal(live.output_throughput.elapsed_ms.quality, 'estimated');
  assert.equal(live.context.used_tokens.value, 130);
  assert.equal(live.session_usage.input_tokens.value, 200);
  assert.equal(live.session_usage.cached_input_tokens.value, 140);
  const insights = instance.routes.get(projectId).insights;
  assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined);
  assert.equal(insights.costCounters().output, null);
  finish.resolve();
  await until(() => hub.reports.some(r => r.runtime?.output_throughput?.timing_basis === 'turn_wall'));
  const final = hub.reports.find(r => r.runtime?.output_throughput?.timing_basis === 'turn_wall').runtime;
  assert.equal(final.output_throughput.output_tokens.value, 55);
  assert.equal(final.session_usage.output_tokens.value, 50);
  assert.equal(final.context.window_tokens.value, 200000);
});

test('a completed Claude turn syncs one request row only after the turn ACK', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-claude-request-'));
  const store = await Store.open(path.join(dir, 'state'));
  const sdk = fakeSdk({ onInput: async q => {
    q.emit(streamEvent({ type: 'message_start', message: { id: 'msg_api_1', model: 'claude-synthetic' } }));
    q.emit(assistant([{ type: 'text', text: 'done' }], { id: 'msg_api_1', model: 'claude-synthetic',
      usage: { input_tokens: 10, cache_read_input_tokens: 2, cache_creation_input_tokens: 1, output_tokens: 5 } }));
    q.emit(streamEvent({ type: 'message_stop' }));
    q.emit(result({ usage: { input_tokens: 10, output_tokens: 5 }, result: 'done' }));
  } });
  const config = { harness: CLAUDE_HARNESS, hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' },
    claude: { executable: null, home: path.join(dir, 'home'), workspace: path.join(dir, 'work'), model: null, reasoningEffort: null, windows: null },
    stateDir: store.dir, poll: { inboxMs: 15, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: null, permissionTimeoutMs: 2000, failureBackoffMs: 20 } };
  const runtime = new NativeRuntime({ ...config.claude, token: config.hub.token, hubUrl: config.hub.baseUrl, log, sdk });
  const hub = fakeHub();
  const basePost = hub.post.bind(hub);
  hub.usage = { turns: [], requests: [], order: [] };
  hub.meta = async () => ({ hub_instance_id: ids[15], entries: { receiver_reports: true, action_outputs: true,
    message_lookup: true, receiver_work: true, receiver_usage_ledger: true, receiver_request_usage: true } });
  hub.post = async (url, body) => {
    if (url.endsWith('/receiver-usage/sync')) {
      hub.usage.turns.push(structuredClone(body));
      hub.usage.order.push('turn');
      return { connector_id: connectorId, accepted: body.entries.map(entry => ({ entry_id: entry.entry_id })) };
    }
    if (url.endsWith('/receiver-request-usage/sync')) {
      hub.usage.requests.push(structuredClone(body));
      hub.usage.order.push('request');
      return { connector_id: connectorId, accepted: body.entries.map(entry => ({ request_id: entry.request_id, revision: entry.revision })) };
    }
    return basePost(url, body);
  };
  let instance;
  t.after(async () => { await instance?.stop(); await rm(dir, { recursive: true, force: true }); });
  instance = await createConnector({ config, hub, runtime, store, log });
  hub.message();
  await until(() => store.event(eventId)?.state === 'completed');
  await until(() => hub.usage.requests.some(body => body.entries.length > 0), 5000);

  const turnEntry = hub.usage.turns.flatMap(body => body.entries).find(entry => entry.entry_id);
  assert.ok(turnEntry, 'the completed turn must be acknowledged first');
  const requestBody = hub.usage.requests.find(body => body.entries.length > 0);
  const request = requestBody.entries[0];
  assert.equal(request.entry_id, turnEntry.entry_id);
  assert.match(request.request_id, /^[a-f0-9]{64}$/);
  assert.match(request.request_key, /^[a-f0-9]{64}$/);
  assert.equal(request.revision, 1);
  assert.equal(request.source, 'claude.sdk.assistant_message');
  assert.equal(request.status, 'succeeded');
  assert.equal(request.duration_ms, null);
  assert.equal(request.ttft_ms, null);
  assert.equal(request.http_status, null);
  assert.equal(request.cost, null);
  assert.ok(Date.parse(request.occurred_at) > 0, 'message_stop supplies a real observed termination time');
  assert.ok(Date.parse(request.occurred_at) >= Date.now() - 60_000);
  assert.equal(request.usage.coverage, 'self');
  assert.equal(request.usage.input_tokens.value, 13);
  assert.equal(request.usage.cached_input_tokens.value, 2);
  assert.equal(JSON.stringify(request).includes('msg_api_1'), false, 'the native response id never leaves the receiver');
  assert.deepEqual(hub.usage.order.slice(-2), ['turn', 'request'], 'the request batch follows the turn ACK');
});
