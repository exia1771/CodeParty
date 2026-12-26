import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createConnector } from '../../common/connector.mjs';
import { Store } from '../../common/store.mjs';
import { WorkLog, WorkStore, workSessionKey } from '../../common/work-log.mjs';
import { msg } from '../../common/locale.mjs';
import { ModelSettingsControl } from '../../common/model-settings-control.mjs';
import { ANTIGRAVITY_HARNESS } from '../src/harness.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { defaultConfigOptions, FakeAcpPeer } from './fake-peer.mjs';
import { PassThrough } from 'node:stream';
import { AcpPeer } from '../src/native/peer.mjs';
import { backgroundInputDigest } from '../src/native/background-artifacts.mjs';

const ids = Array.from({ length: 16 }, (_, i) => `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`);
const [projectId, membershipId, agentId, connectorId, eventId, messageId, cardId] = ids;
const noop = () => {};
const log = { info: noop, warn: noop, error: noop, debug: noop };

async function until(condition, ms = 4000) {
  const start = performance.now();
  while (!condition()) {
    if (performance.now() - start > ms) throw new Error('Condition timeout');
    await new Promise(resolve => setTimeout(resolve, 10));
  }
}

function fakeHub({ autoApprove = true, showThoughts = true, workspace = null, background = false, steering = false } = {}) {
  let repliedOutputs = [];
  return {
    reports: [],
    commands: [],
    events: [],
    messages: new Map(),
    cards: new Map(),
    work: [],
    thoughts: [],
    workspace,
    markReply(output = { counts_as_reply: true, kind: 'message' }) {
      repliedOutputs = [output];
    },
    async loadContractVersion() {},
    async meta() {
      return {
        hub_instance_id: ids[15],
        entries: {
          receiver_reports: true,
          action_outputs: true,
          message_lookup: true,
          receiver_work: true,
          receiver_thoughts: true,
          ...(steering ? { turn_steering: true } : {}),
          ...(background ? { receiver_background_tasks: true, receiver_background_task_history: true } : {}),
          ...(this.workspace ? {
            receiver_workspaces: true,
            session_permission_modes: true,
            live_permission_modes: true,
          } : {}),
        },
      };
    },
    async post(url, body) {
      if (url.endsWith('/receiver-work/sync')) {
        this.work.push(structuredClone(body));
        return { accepted: true };
      }
      if (url.includes('/thoughts')) {
        this.thoughts.push(structuredClone(body));
        return { accepted: true };
      }
      throw new Error(`Unexpected fake Hub post ${url}`);
    },
    async get(url, query = {}) {
      if (url === '/api/v1/projects') return { projects: [{ project_id: projectId, conversation_kind: 'direct', name: 'Synthetic' }] };
      if (url.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (url.endsWith('/participation/context')) {
        return {
          project: { project_id: projectId, conversation_kind: 'direct', notify_unmentioned_members: false },
          membership_id: membershipId,
          agent_id: agentId,
          connector_id: connectorId,
          context_version: '1',
          permissions: ['messages.send', 'runs.execute'],
          show_thoughts: showThoughts,
          ...(this.workspace ? { workspace: structuredClone(this.workspace) } : {}),
        };
      }
      if (url.endsWith('/snapshot')) return { event_cursor: 100 };
      if (url.endsWith('/inbox')) return { items: this.events.filter(item => item.event_seq > (query.after ?? 0)) };
      if (url.includes('/interactions/')) return this.cards.get(url.split('/').at(-1)) ?? { state: 'pending', version: 1 };
      if (url.includes('/messages/')) return this.messages.get(url.split('/').at(-1));
      if (url.includes('/actions/')) return { items: repliedOutputs };
      throw new Error(`Unexpected fake Hub read ${url}`);
    },
    async command(project, operation, payload, key) {
      this.commands.push({ project, operation, payload: structuredClone(payload), key });
      if (operation === 'receivers.report') {
        const validStates = new Set(['supported', 'limited', 'unsupported', 'unverified']);
        const validReasons = new Set([
          'not_declared',
          'version_unsupported',
          'not_implemented',
          'policy_disabled',
          'failed_check',
          'untested',
        ]);
        for (const [capKey, capability] of Object.entries(payload.capabilities)) {
          assert.ok(validStates.has(capability.state), `capabilities.${capKey}.state=${capability.state} must be valid`);
          assert.ok(
            capability.reason == null || (capability.state !== 'supported' && validReasons.has(capability.reason)),
            `capabilities.${capKey}.reason=${capability.reason} must be accepted by Hub`,
          );
        }
        // Hub CommandValidation.VisibleAscii: 1-64 chars in \x21-\x7e (no spaces!).
        for (const field of ['implementation', 'profile_id', 'agent_name', 'agent_version', 'protocol_version']) {
          const value = payload.receiver?.[field];
          if (value != null) {
            assert.match(value, /^[\x21-\x7e]{1,64}$/, `receiver.${field}=${JSON.stringify(value)} must be VisibleAscii`);
          }
        }
        this.reports.push(structuredClone(payload));
      }
      if (operation === 'receivers.thoughts') {
        this.thoughts.push(structuredClone(payload));
        return { data: {} };
      }
      if (operation === 'interactions.create') {
        if (autoApprove) {
          setTimeout(() => {
            this.cards.set(cardId, { state: 'answered', version: 2, response: { decision: 'approve' } });
          }, 15);
        }
        return { data: { interaction_id: cardId } };
      }
      return { data: {} };
    },
    message(body = 'please run the tests') {
      this.messages.set(messageId, {
        message_id: messageId,
        author_agent_id: ids[9],
        body,
        kind: 'text',
        created_at: new Date().toISOString(),
      });
      this.events.push({
        event_id: eventId,
        event_seq: 1,
        event_type: 'message.created',
        payload: JSON.stringify({ message_id: messageId }),
        acknowledged_at: null,
      });
    },
  };
}

async function recoveryFixture(t, hub = fakeHub(), prepare = null) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-recovery-'));
  const store = await Store.open(path.join(dir, 'state'));
  const peer = new FakeAcpPeer();
  const logs = [];
  const logger = Object.fromEntries(['info', 'warn', 'error', 'debug'].map(level => [level,
    (event, fields) => logs.push({ event, ...fields })]));
  const config = {
    harness: ANTIGRAVITY_HARNESS,
    hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_RECOVERY_TOKEN' },
    antigravity: { executable: null, home: path.join(dir, 'home'), workspace: path.join(dir, 'work'),
      model: null, reasoningEffort: null },
    stateDir: store.dir,
    poll: { inboxMs: 15, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: null,
      permissionTimeoutMs: 2000, failureBackoffMs: 20 },
  };
  const runtime = new NativeRuntime({ ...config.antigravity, stateDir: store.dir, token: config.hub.token,
    hubUrl: config.hub.baseUrl, peer, log: logger });
  await prepare?.({ store, peer, runtime });
  const originalExitCode = process.exitCode;
  const instance = await createConnector({ config, hub, runtime, store, log: logger });
  t.after(async () => {
    await instance.stop();
    process.exitCode = originalExitCode;
    await rm(dir, { recursive: true, force: true });
  });
  return { hub, store, peer, runtime, instance, logs };
}

test('Antigravity probes the shared ACP process while Hub discovery is pending', async t => {
  const hub = fakeHub();
  const meta = await hub.meta();
  hub.meta = async () => ({ ...meta, entries: { ...meta.entries, receiver_shared_mcp: true, receiver_extensions: true } });
  const post = hub.post.bind(hub);
  let synced = false;
  hub.post = async (url, body) => {
    if (url !== '/api/v1/receiver-extensions/sync') return post(url, body);
    assert.equal(body.include_shared_mcp, true);
    assert.equal(body.catalog.exclusive_selection, false);
    synced = true;
    return { connector_id: connectorId, receiver_instance_id: body.receiver_instance_id,
      catalog: body.catalog, shared_mcp: [], online: true };
  };
  const get = hub.get.bind(hub);
  const discovery = Promise.withResolvers();
  const probe = Promise.withResolvers();
  hub.get = async (url, ...args) => {
    if (url === '/api/v1/projects') {
      discovery.resolve();
      await probe.promise;
    }
    return get(url, ...args);
  };
  let peer;
  const starting = recoveryFixture(t, hub, ({ peer: acp }) => { peer = acp; });
  try {
    await discovery.promise;
    await until(() => peer.requests.some(call => call.method === 'session/close'));
    assert.deepEqual(peer.requests.map(call => call.method), ['initialize', 'session/new', 'session/close']);
    assert.equal(peer.sessions.size, 0);
    assert.equal(hub.reports.length, 0);
  } finally {
    probe.resolve();
    await starting;
  }
  assert.equal(synced, true);
});

test('Antigravity handles the latest directed update ahead of the queued chat backlog', async t => {
  const f = await recoveryFixture(t, fakeHub({ steering: true }));
  const prompts = [];
  f.peer.onPrompt = async (_peer, { prompt }) => {
    prompts.push(prompt[0].text);
    f.hub.markReply();
    return { stopReason: 'end_turn' };
  };
  for (const [sequence, event, message, body] of [
    [1, ids[10], ids[11], 'Earlier directed request'],
    [2, ids[12], ids[13], 'Latest directed update'],
  ]) {
    f.hub.messages.set(message, { message_id: message, kind: 'text', author_agent_id: ids[9], body });
    f.hub.events.push({ event_id: event, event_seq: sequence, event_type: 'message.created',
      payload: JSON.stringify({ message_id: message, steer_active_turn: true }), acknowledged_at: null });
  }
  await until(() => f.store.event(ids[10])?.state === 'completed' && f.store.event(ids[12])?.state === 'completed');
  assert.equal(prompts.length, 2);
  assert.match(prompts[0], /Latest directed update/);
  assert.match(prompts[1], /Earlier directed request/);
  assert.match(prompts[1], /以已收到的最新信息为准/);
});

async function busyUserQuestion(t, { handoff = false } = {}) {
  const f = await recoveryFixture(t, fakeHub({ steering: true }), ({ peer }) => {
    if (handoff) peer.version = '1.6.4';
  });
  let done = Promise.withResolvers();
  const token = { active: true };
  const prompts = [], steers = [];
  let thread;
  f.peer.onPrompt = async (_peer, params) => {
    thread = params.sessionId;
    prompts.push(params.prompt[0].text);
    if (prompts.length === 1) return done.promise;
    return { stopReason: 'end_turn' };
  };
  f.peer.activePrompt = () => token;
  f.peer.steerPrompt = (sessionId, input) => {
    steers.push(input[0].text);
    if (handoff) {
      done.resolve({ stopReason: 'end_turn' });
      done = Promise.withResolvers();
    } else f.peer.sendUpdate(sessionId, { sessionUpdate: 'user_message_chunk', content: input[0] });
    return done.promise;
  };
  f.hub.message();
  await until(() => thread);
  const output = when => {
    f.hub.messages.set(ids[13], { message_id: ids[13], parent_message_id: null });
    f.hub.markReply({ entity_kind: 'message', entity_id: ids[13], counts_as_reply: true, created_at: when });
  };
  output('2026-11-01T00:00:00Z');
  f.hub.messages.set(ids[11], { message_id: ids[11], kind: 'text', author_kind: 'user', author_agent_id: null,
    body: 'Synthetic user question', created_at: '2026-11-01T00:01:00Z' });
  f.hub.events.push({ event_id: ids[10], event_seq: 2, event_type: 'message.created',
    payload: JSON.stringify({ message_id: ids[11], steer_active_turn: true }), acknowledged_at: null });
  await until(() => f.store.event(ids[10])?.reason === 'native_steered');
  const tool = n => f.peer.sendUpdate(thread, { sessionUpdate: 'tool_call', toolCallId: 'read-' + n,
    title: 'Read', kind: 'read', status: 'completed' });
  const finish = async (stopReason = 'end_turn') => {
    done.resolve({ stopReason });
    await until(() => !f.instance.routes.get(projectId).executing);
    assert.equal(f.store.event(ids[10]).reason, 'native_steered');
  };
  return { ...f, prompts, steers, output, tool, finish };
}

test('Antigravity reports both directed messages while still busy after a no-echo reminder', async t => {
  const f = await busyUserQuestion(t, { handoff: true });
  const reported = (event, message) => f.hub.reports.some(({ steered_input: input }) =>
    input?.event_id === event && input.message_id === message);
  await until(() => reported(ids[10], ids[11]));
  f.tool(1);
  f.tool(2);
  await until(() => f.logs.some(entry => entry.event === 'turn-steer-reminder' && entry.accepted));
  f.hub.messages.set(ids[14], { message_id: ids[14], kind: 'text', author_kind: 'user', author_agent_id: null,
    body: 'Synthetic second question', created_at: '2026-11-01T00:02:00Z' });
  f.hub.events.push({ event_id: ids[12], event_seq: 3, event_type: 'message.created',
    payload: JSON.stringify({ message_id: ids[14], steer_active_turn: true }), acknowledged_at: null });
  await until(() => reported(ids[12], ids[14]));
  assert.equal(f.store.event(eventId).state, 'in_flight');
  assert.equal(f.store.event(ids[12]).reason, 'native_steered');
  assert.equal(f.steers.length, 3);
  assert.match(f.steers[2], /Synthetic second question/);
  f.output('2026-11-01T00:03:00Z');
  await f.finish();
  assert.equal(f.prompts.length, 1);
});

test('busy Antigravity checks a user question after tools and never creates a second Inbox receipt', async t => {
  const f = await busyUserQuestion(t);
  f.tool(1);
  f.tool(2);
  await until(() => f.steers.length === 2);
  assert.ok(f.steers[1].includes(ids[11]));
  assert.match(f.steers[1], /messages_send/);
  assert.doesNotMatch(f.steers[1], /Synthetic user question/);
  assert.ok(f.steers[1].length < 360);
  f.tool(3);
  f.tool(4);
  f.output('2026-11-01T00:02:00Z');
  await f.finish();
  assert.equal(f.steers.length, 2);
  assert.equal(f.prompts.length, 1);
  assert.equal(f.logs.filter(entry => entry.event === 'turn-steered').length, 1);
  assert.equal(f.logs.filter(entry => entry.event === 'turn-steer-reminder').length, 1);
  assert.ok(!JSON.stringify(f.logs).includes('Synthetic user question'));
});

test('a pending reply check cannot steer through an approval or a stopped turn', async t => {
  const f = await busyUserQuestion(t);
  const route = f.instance.routes.get(projectId);
  let reading = false;
  const release = Promise.withResolvers();
  const get = f.hub.get.bind(f.hub);
  f.hub.get = async (url, ...args) => {
    if (url.includes('/actions/')) {
      reading = true;
      await release.promise;
    }
    return get(url, ...args);
  };
  f.tool(1);
  f.tool(2);
  await until(() => reading);
  route.waiting.add(cardId);
  release.resolve();
  await until(() => !route.steering.deliveries.size);
  assert.equal(f.steers.length, 1);
  route.steering.execution.stopRequested = true;
  route.waiting.delete(cardId);
  await f.finish('cancelled');
  assert.equal(f.store.event(eventId).state, 'unknown');
  assert.equal(f.prompts.length, 1);
  assert.equal(f.steers.length, 1);
});

for (const outcome of ['missed', 'answered', 'cancelled']) test(`Antigravity checks steered user input on completion: ${outcome}`, async t => {
  const f = await busyUserQuestion(t);
  if (outcome === 'answered') f.output('2026-11-01T00:02:00Z');
  await f.finish(outcome === 'cancelled' ? 'cancelled' : 'end_turn');
  assert.ok(f.logs.some(entry => entry.event === 'turn-done'
    && entry.status === (outcome === 'cancelled' ? 'interrupted' : 'completed')));
  assert.equal(f.steers.length, 1);
  assert.equal(f.prompts.length, outcome === 'missed' ? 2 : 1);
  if (outcome === 'missed') {
    assert.ok(f.prompts[1].includes(ids[11]));
    assert.match(f.prompts[1], /仅核对答复/);
    assert.doesNotMatch(f.prompts[1], /Synthetic user question/);
  }
});

for (const stopped of [false, true]) test(`Antigravity steers busy inputs without replay after ${stopped ? 'stop' : 'completion'}`, async t => {
  const f = await recoveryFixture(t, fakeHub({ steering: true }));
  const input = new PassThrough(), output = new PassThrough();
  const peer = new AcpPeer(input, output);
  f.runtime.peer = peer;
  f.runtime._wirePeer();
  f.peer.removeAllListeners();
  const prompts = [], turns = [];
  f.runtime.on('native-turn-started', event => turns.push(['start', event.turnId]));
  f.runtime.on('native-turn-completed', event => turns.push(['end', event.turnId]));
  const send = frame => input.write(JSON.stringify({ jsonrpc: '2.0', ...frame }) + '\n');
  output.on('data', bytes => {
    for (const line of bytes.toString().trim().split('\n')) {
      const frame = JSON.parse(line);
      if (frame.method === 'session/prompt') {
        prompts.push(frame);
        if (prompts.length === 2) {
          // Real agy 1.5.9 ordering: old RPC ends before new-input echo.
          send({ id: prompts[0].id, result: { stopReason: 'end_turn' } });
          send({ method: 'session/update', params: { sessionId: frame.params.sessionId,
            update: { sessionUpdate: 'user_message_chunk', content: frame.params.prompt[0] } } });
        }
      } else if (frame.method === 'session/cancel') {
        if (prompts.length) send({ id: prompts.at(-1).id, result: { stopReason: 'cancelled' } });
      } else if (frame.id !== undefined) {
        f.peer.request(frame.method, frame.params).then(result => send({ id: frame.id, result }),
          error => send({ id: frame.id, error: { code: error.code, message: 'Synthetic rejection' } }));
      }
    }
  });
  f.hub.message();
  await until(() => prompts.length === 1);
  const sourceTurn = turns[0][1];
  const insertedEvent = ids[10], insertedMessage = ids[11];
  f.hub.messages.set(insertedMessage, { message_id: insertedMessage, kind: 'text', author_agent_id: ids[9],
    body: 'Synthetic progress question', parent_message_id: messageId });
  f.hub.events.push({ event_id: insertedEvent, event_seq: 2, event_type: 'message.created',
    payload: JSON.stringify({ message_id: insertedMessage, steer_active_turn: true }), acknowledged_at: null });
  await until(() => f.store.event(insertedEvent)?.reason === 'native_steered');
  assert.equal(f.store.event(eventId).state, 'in_flight');
  assert.equal(prompts.length, 2);
  assert.deepEqual(turns, [['start', sourceTurn]]);
  assert.equal(f.runtime.steerTarget(prompts[0].params.sessionId), sourceTurn);
  assert.match(prompts[1].params.prompt[0].text, /下一次工具调用先用 messages_send/);
  assert.match(prompts[1].params.prompt[0].text, /优先于 task.md/);
  assert.ok(prompts[1].params.prompt[0].text.includes(`parent_message_id=${insertedMessage}`));
  assert.ok(prompts[1].params.prompt[0].text.includes('e' + eventId.replaceAll('-', '')));
  const delayedEvent = ids[12], delayedMessage = ids[13];
  f.hub.messages.set(delayedMessage, { message_id: delayedMessage, kind: 'text', author_agent_id: ids[9],
    body: 'Synthetic next-boundary update' });
  f.hub.events.push({ event_id: delayedEvent, event_seq: 3, event_type: 'message.created',
    payload: JSON.stringify({ message_id: delayedMessage, steer_active_turn: true }), acknowledged_at: null });
  await until(() => prompts.length === 3);
  send({ id: prompts[1].id, result: { stopReason: 'end_turn' } });
  await new Promise(resolve => setTimeout(resolve, 30));
  assert.equal(f.store.event(delayedEvent).state, 'in_flight');
  assert.equal(f.store.event(eventId).state, 'in_flight');
  assert.deepEqual(turns, [['start', sourceTurn]]);
  f.hub.markReply();
  // Even without an early echo, this input's own final result proves handling.
  let scopesAfterStop = 0;
  if (stopped) {
    const route = f.instance.routes.get(projectId), execution = f.instance.turnControls.active.get(route);
    execution.stopRequested = true;
    const openScope = f.instance.newOperation.bind(f.instance);
    f.instance.newOperation = (...args) => { scopesAfterStop++; return openScope(...args); };
    assert.equal(await execution.cancel(execution), 'interrupted');
  } else send({ id: prompts[2].id, result: { stopReason: 'end_turn' } });
  await until(() => f.store.event(eventId)?.state === (stopped ? 'unknown' : 'completed')
    && f.store.event(delayedEvent)?.reason === 'native_steered');
  assert.deepEqual(turns, [['start', sourceTurn], ['end', sourceTurn]]);
  assert.equal(prompts.length, 3);
  assert.equal(f.logs.filter(entry => entry.event === 'turn-steered').length, 2);
  assert.equal(scopesAfterStop, 0);
});

test('Antigravity saved background completion is synced and wakes its original action exactly once', async t => {
  const f = await recoveryFixture(t, fakeHub({ background: true }));
  const input = { CommandLine: 'synthetic background command', toolSummary: 'Synthetic background', WaitMsBeforeAsync: 500 };
  let snapshot = { available: true, steps: [], subagents: [], messages: [] };
  f.runtime.options.backgroundRead = async () => snapshot;
  let prompts = 0, threadId;
  f.peer.onPrompt = async (peer, params) => {
    threadId = params.sessionId;
    prompts++;
    if (prompts > 1) {
      assert.match(params.prompt[0].text, /后台任务/);
      assert.match(params.prompt[0].text, new RegExp('e' + eventId.replaceAll('-', '')));
      f.hub.markReply();
      return { stopReason: 'end_turn' };
    }
    peer.sendUpdate(threadId, { sessionUpdate: 'tool_call', toolCallId: 'background-command', kind: 'execute',
      title: 'Synthetic background', rawInput: input, status: 'in_progress' });
    snapshot.steps = [
      { stepIndex: 1, type: 'PLANNER_RESPONSE', source: 'MODEL', toolCalls: [{ name: 'run_command', inputDigest: backgroundInputDigest(input) }] },
      { stepIndex: 2, type: 'GENERIC', source: 'MODEL', status: 'RUNNING', taskId: 'synthetic/task-2', createdAt: new Date().toISOString() },
    ];
    await f.runtime.threads.get(threadId).background.refresh();
    return { stopReason: 'end_turn' };
  };
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  const route = f.instance.routes.get(projectId);
  assert.equal(route.work.snapshot().background_tasks[0].status, 'running');
  snapshot.messages = [{ kind: 'command', id: 'native-completion', taskId: 'synthetic/task-2', stepIndex: 2,
    toolCallId: 'background-command', inputDigest: backgroundInputDigest(input), status: 'completed', exitCode: 0,
    result: 'Synthetic verified result', timestamp: new Date().toISOString() }];
  await f.runtime.threads.get(threadId).background.refresh();
  await until(() => prompts === 2 && !route.executing);
  await f.runtime.threads.get(threadId).background.refresh();
  assert.equal(prompts, 2);
  assert.equal(route.work.snapshot().background_tasks[0].status, 'completed');
  await until(() => f.hub.work.some(body => body.snapshot?.background_tasks?.some(task => task.status === 'completed')));
  assert.equal(f.logs.filter(entry => entry.event === 'background-task-wake').length, 1);
});

for (const finishBeforeParent of [true, false]) {
  test(`Antigravity delivers a managed helper result to the original action once (early: ${finishBeforeParent})`, async t => {
    const f = await recoveryFixture(t, fakeHub({ background: true }));
    let prompts = 0, complete;
    f.peer.onPrompt = async (_peer, params) => {
      prompts++;
      if (prompts === 1) {
        const threadId = params.sessionId;
        const turnId = f.runtime.threads.get(threadId).active.id;
        const id = ids[11];
        f.runtime.emit('background', { threadId, turnId, id,
          task: { kind: 'subagent', title: 'Synthetic helper', status: 'running' } });
        complete = () => f.runtime.emit('background', { threadId, turnId, id, afterTurn: true, includeHelperResult: true,
          task: { create: false, status: 'completed', result: 'Synthetic managed helper finding.' } });
        if (finishBeforeParent) complete();
      } else {
        assert.match(params.prompt[0].text, /Synthetic managed helper finding/);
        assert.match(params.prompt[0].text, new RegExp('e' + eventId.replaceAll('-', '')));
        f.hub.markReply();
      }
      return { stopReason: 'end_turn' };
    };
    f.hub.message();
    await until(() => f.store.event(eventId)?.state === 'completed');
    if (!finishBeforeParent) complete();
    const route = f.instance.routes.get(projectId);
    await until(() => prompts === 2 && !route.executing);
    complete();
    await f.instance.idleFollowup(route);
    assert.equal(prompts, 2);
    assert.equal(f.logs.filter(entry => entry.event === 'background-task-wake').length, 1);
  });
}

test('Antigravity restores known command status and child history without replaying an old action', async t => {
  const sessionId = ids[10];
  const taskId = sessionId + '/task-2';
  const unknownId = sessionId + '/task-3';
  const receiptId = ids[11];
  const childId = ids[12];
  const at = '2026-11-15T12:00:00.000Z';
  const f = await recoveryFixture(t, fakeHub({ background: true }), async ({ store, peer, runtime }) => {
    await store.switchHubInstance(ids[15]);
    await store.setBinding(projectId, { membershipId, agentId, connectorId, contextVersion: '1', sessionId });
    peer.sessions.set(sessionId, { sessionId, configOptions: defaultConfigOptions() });
    const saved = new WorkLog({ backgroundTasks: true });
    saved.ensureSession(workSessionKey(projectId, sessionId), sessionId);
    const disk = new WorkStore({ dir: path.join(store.dir, 'work') });
    disk.adopt(projectId, saved);
    saved.task(taskId, { kind: 'command', status: 'running', title: 'Synthetic command' });
    saved.task(unknownId, { kind: 'command', status: 'running', title: 'Synthetic command without a receipt' });
    saved.task(childId, { kind: 'subagent', status: 'running', title: 'Synthetic helper' }, Date.parse(at));
    saved.task(childId, { kind: 'subagent', status: 'completed' }, Date.parse(at) + 1000);
    await disk.close();
    const brain = path.join(runtime.options.home, '.gemini', 'antigravity-cli', 'brain');
    const parentRoot = path.join(brain, sessionId, '.system_generated');
    const messages = path.join(parentRoot, 'messages');
    await mkdir(messages, { recursive: true });
    await writeFile(path.join(messages, receiptId + '.json'), JSON.stringify({
      id: receiptId, recipient: sessionId, sender: taskId, timestamp: new Date().toISOString(),
      content: 'Task id "' + taskId + '" finished with result:\n'
        + 'Duration: 2s\nCommand exited with code 0.\n\nCommand output:\nSynthetic result\n\nLog: file:///synthetic.log',
      sourceMetadata: { tool: { conversationId: sessionId, stepIndex: 2,
        toolCall: { id: 'synthetic-call', name: 'run_command', argumentsJson: '{"CommandLine":"synthetic command"}' } } },
    }));
    const descriptors = path.join(parentRoot, 'subagents');
    const childRoot = path.join(brain, childId, '.system_generated');
    await mkdir(descriptors, { recursive: true });
    await mkdir(path.join(childRoot, 'messages'), { recursive: true });
    await mkdir(path.join(childRoot, 'logs'), { recursive: true });
    await writeFile(path.join(descriptors, childId + '.json'), JSON.stringify({
      conversationId: childId, subagentDescriptor: { typeName: 'research', role: 'Synthetic helper' },
      state: 'SUBAGENT_STATE_ALIVE', spawnStepIndex: 4,
    }));
    await writeFile(path.join(childRoot, 'messages', receiptId + '.json'), JSON.stringify({
      id: receiptId, recipient: childId, sender: sessionId, timestamp: at,
      sourceMetadata: { tool: { conversationId: sessionId, stepIndex: 4,
        toolCall: { id: 'old-spawn-call', name: 'invoke_subagent', argumentsJson: '{}' } } },
    }));
    await writeFile(path.join(childRoot, 'logs', 'transcript_full.jsonl'), JSON.stringify({
      step_index: 1, source: 'MODEL', type: 'PLANNER_RESPONSE', status: 'DONE', created_at: at, tool_calls: [{ name: 'read_file' }],
    }) + '\n');
  });
  const route = f.instance.routes.get(projectId);
  await f.instance.preopenSession(route);
  assert.equal(route.threadId, sessionId);
  f.instance.syncWork();
  await until(() => f.hub.work.some(body => body.snapshot?.background_tasks?.some(task => task.id === taskId && task.status === 'completed')));
  assert.equal(route.work.taskInfo(unknownId).status, 'unknown');
  const restoredChild = route.work.snapshot().background_tasks.find(task => task.id === childId);
  assert.equal(restoredChild.status, 'completed');
  assert.equal(restoredChild.activity_count, 1);
  assert.deepEqual(restoredChild.operations, [{ id: 'step:1:0', tool: 'read_file', at }]);
  await f.runtime.threads.get(sessionId).background.restoreKnownWork(route.work);
  assert.equal(route.work.snapshot().background_tasks.find(task => task.id === childId).activity_count, 1);
  await f.instance.idleFollowup(route);
  assert.equal(f.peer.requests.some(request => request.method === 'session/prompt'), false);
  assert.equal(route.pendingWake?.size ?? 0, 0);
});

for (const source of ['warning', 'rpc']) test(`native ${source} authentication failure reports needs_auth with no follow-up`, async t => {
  const f = await recoveryFixture(t);
  f.peer.onPrompt = async (_peer, { sessionId }) => {
    if (source === 'rpc') throw Object.assign(new Error('401 Unauthorized SYNTHETIC_PRIVATE_ERROR'), { code: -32000 });
    f.peer.sendUpdate(sessionId, { sessionUpdate: 'plan', entries: [{ content: 'Synthetic pending task', status: 'in_progress' }] });
    f.peer.sendUpdate(sessionId, { sessionUpdate: 'agent_message_chunk', content: { type: 'text',
      text: '\n⚠️ 401 Unauthorized: Request had invalid authentication credentials. UNAUTHENTICATED SYNTHETIC_PRIVATE_ERROR' } });
    return { stopReason: 'end_turn' };
  };
  f.hub.message();
  await until(() => process.exitCode === 3);
  assert.equal(f.store.event(eventId).state, 'unknown');
  assert.equal(f.store.event(eventId).reason, 'ANTIGRAVITY_AUTH_REQUIRED');
  assert.ok(f.hub.reports.some(report => report.session === 'needs_auth' && report.error?.code === 'auth_required'));
  assert.equal(f.peer.requests.filter(request => request.method === 'session/prompt').length, 1);
  assert.equal(f.hub.thoughts.length, 0);
  assert.equal(f.hub.commands.some(command => command.operation === 'interactions.create'), false);
  assert.equal(f.logs.some(entry => entry.event === 'turn-done'), false);
  assert.equal(JSON.stringify({ logs: f.logs, reports: f.hub.reports, store: f.store.snapshot() }).includes('SYNTHETIC_PRIVATE_ERROR'), false);
});

for (const repeat of [false, true]) test(`Antigravity reject_once for an oversized command gets one fresh review turn (repeat: ${repeat})`, async t => {
  const f = await recoveryFixture(t);
  const prompts = [];
  const decisions = [];
  f.peer.onPrompt = async (peer, params) => {
    prompts.push(params);
    const oversized = repeat || prompts.length === 1;
    decisions.push(await peer.requestPermission(params.sessionId, { toolCallId: `command-${prompts.length}`,
      kind: 'execute', title: 'Synthetic command', rawInput: { command: oversized ? 'x'.repeat(6000) : 'npm test' } }));
    if (!oversized) f.hub.markReply();
    return { stopReason: 'end_turn' };
  };
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  assert.equal(prompts.length, 2);
  assert.equal(prompts[0].sessionId, prompts[1].sessionId);
  assert.match(prompts[1].prompt[0].text, /更短、可单独审查/);
  assert.deepEqual(decisions.map(result => result.outcome.optionId), ['reject-once', repeat ? 'reject-once' : 'allow-once']);
  const cards = f.hub.commands.filter(command => command.operation === 'interactions.create');
  assert.equal(cards.length, repeat ? 0 : 1);
  assert.ok(cards.every(card => card.payload.operation_context === undefined));
  assert.equal(f.logs.filter(entry => entry.event === 'approval-review-continuation').length, 1);
});

test('ANTIGRAVITY_HARNESS describes harness metadata with honest null version when executable is omitted', async () => {
  assert.equal(ANTIGRAVITY_HARNESS.kind, 'antigravity');
  assert.equal(ANTIGRAVITY_HARNESS.name, 'Antigravity');
  assert.equal(ANTIGRAVITY_HARNESS.profileId, 'antigravity');
  assert.equal(ANTIGRAVITY_HARNESS.configKey, 'antigravity');
  assert.equal(ANTIGRAVITY_HARNESS.nativeSessionApproval, false);
  assert.equal(ANTIGRAVITY_HARNESS.codes.auth, 'ANTIGRAVITY_AUTH_REQUIRED');

  const desc = await ANTIGRAVITY_HARNESS.describe({
    antigravity: { executable: null },
  });
  assert.equal(desc.harness.name, 'Antigravity');
  assert.equal(desc.harness.version, null);
  assert.equal(desc.receiver.name, 'antigravity');
  assert.equal(desc.receiver.version, '0.1.0');
});

test('directed message runs one Antigravity ACP turn with one-time approval card, work diffs, thoughts, and VisibleAscii report', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-agy-connector-'));
  const store = await Store.open(path.join(dir, 'state'));
  const decisions = [];
  const hub = fakeHub({ showThoughts: true });

  const peer = new FakeAcpPeer({
    agentName: 'Antigravity ACP Server',
    version: '1.5.5',
    onPrompt: async (fake, params) => {
      const promptText = params.prompt.find(block => block.type === 'text')?.text ?? '';
      assert.match(promptText, new RegExp(messageId));
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'agent_thought_chunk',
        content: { type: 'text', text: 'Planning test run...' },
      });
      // agy 1.5.8 emits saved task artifact diffs, rather than ACP plan events.
      const taskPath = path.join(dir, 'home', '.gemini', 'antigravity-cli', 'brain', params.sessionId, 'task.md');
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call', toolCallId: 'task-create', kind: 'edit', status: 'in_progress',
        rawInput: { Path: taskPath, Content: '- [/] Run test suite' },
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call_update', toolCallId: 'task-create', status: 'completed',
        content: [{ type: 'diff', path: taskPath, newText: '- [/] Run test suite' }],
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call',
        toolCallId: 'cmd-1',
        kind: 'execute',
        title: 'Run npm test',
        rawInput: { command: 'npm test' },
      });
      decisions.push(await fake.requestPermission(params.sessionId, {
        toolCallId: 'cmd-1',
        kind: 'execute',
        title: 'Run npm test',
        rawInput: { command: 'npm test' },
      }));
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call_update',
        toolCallId: 'cmd-1',
        status: 'completed',
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call',
        toolCallId: 'edit-1',
        kind: 'edit',
        title: 'Edit report.txt',
        locations: [{ path: 'report.txt' }],
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call_update',
        toolCallId: 'edit-1',
        status: 'completed',
        content: [{ type: 'diff', path: 'report.txt', oldText: 'before\n', newText: 'after\n' }],
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call', toolCallId: 'task-finish', kind: 'edit', status: 'in_progress',
        rawInput: { Path: taskPath, Target: '- [/] Run test suite', Replacement: '- [x] Run test suite' },
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call_update', toolCallId: 'task-finish', status: 'completed',
        content: [{ type: 'diff', path: taskPath, oldText: '- [/] Run test suite', newText: '- [x] Run test suite' }],
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call',
        toolCallId: 'send-1',
        kind: 'other',
        title: 'mcp__harnesshub__messages_send',
      });
      fake.sendUpdate(params.sessionId, {
        sessionUpdate: 'tool_call_update',
        toolCallId: 'send-1',
        status: 'completed',
      });
      hub.markReply();
      return { stopReason: 'end_turn' };
    },
  });

  const config = {
    harness: ANTIGRAVITY_HARNESS,
    hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_AGY_TOKEN' },
    antigravity: {
      executable: null,
      home: path.join(dir, 'home'),
      workspace: path.join(dir, 'work'),
      model: null,
      reasoningEffort: null,
    },
    stateDir: store.dir,
    poll: { inboxMs: 15, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: null, permissionTimeoutMs: 2000, failureBackoffMs: 20 },
  };
  const runtime = new NativeRuntime({
    ...config.antigravity,
    stateDir: store.dir,
    token: config.hub.token,
    hubUrl: config.hub.baseUrl,
    log,
    peer,
  });

  let instance;
  t.after(async () => {
    await instance?.stop();
    await rm(dir, { recursive: true, force: true });
  });

  instance = await createConnector({ config, hub, runtime, store, log });
  hub.message();
  await until(() => store.event(eventId)?.state === 'completed');
  await until(() => hub.work.at(-1)?.snapshot.plan[0]?.status === 'completed');

  assert.deepEqual(decisions, [{ outcome: { outcome: 'selected', optionId: 'allow-once' } }]);

  const card = hub.commands.find(item => item.operation === 'interactions.create');
  assert.ok(card);
  assert.equal(card.payload.title, msg('Antigravity 工具审批', 'Antigravity tool approval'));
  assert.match(card.payload.native_ref, /^antigravity:[a-f0-9]{64}$/);
  assert.equal(card.payload.action.summary, 'npm test');
  // nativeSessionApproval is false, so no native_session approval option may be offered
  const scopes = (card.payload.approval_options ?? []).map(opt => opt.scope);
  assert.equal(scopes.includes('native_session'), false);

  assert.deepEqual(
    hub.commands.filter(item => item.operation === 'interactions.delivery').map(item => item.payload.state),
    ['received', 'applied'],
  );

  // Work snapshot includes command + file diff changes
  const latestWork = hub.work.at(-1).snapshot;
  assert.ok(latestWork.steps.some(step => step.items.some(item => item.command === 'npm test')));
  assert.ok(latestWork.files.some(file => file.path === 'report.txt' && file.change === 'modified'));

  // Thoughts submitted once for the replied turn
  assert.ok(hub.thoughts.length >= 1);
  const thoughtPayload = hub.thoughts.at(-1);
  assert.match(JSON.stringify(thoughtPayload), /Planning test run/);

  // Receiver report carries sanitized VisibleAscii agent_name, agent_version, protocol_version, and no secrets
  const report = hub.reports.findLast(item => item.receiver);
  assert.equal(report.receiver.implementation, 'harnesshub-antigravity');
  assert.equal(report.receiver.profile_id, 'antigravity');
  assert.equal(report.receiver.agent_name, 'Antigravity-ACP-Server');
  assert.equal(report.receiver.agent_version, '1.5.5');
  assert.equal(report.receiver.protocol_version, '1');
  assert.equal(report.capabilities.rich_content.state, 'limited');
  assert.equal(report.capabilities.rich_content.reason, 'untested');

  const serializedReports = JSON.stringify(hub.reports);
  assert.equal(serializedReports.includes('SYNTHETIC_AGY_TOKEN'), false);
  assert.equal(serializedReports.includes('please run the tests'), false);
});

test('live workspace permission_revision switch updates Antigravity session in place without reopening', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-agy-liveperm-'));
  const ws = path.join(dir, 'work');
  await mkdir(ws, { recursive: true });
  const store = await Store.open(path.join(dir, 'state'));
  const hub = fakeHub({
    workspace: {
      generation: 1,
      request_id: ids[10],
      requested_path: ws,
      permission_mode: 'workspace_write',
      permission_revision: 1,
      history_after_event_seq: 0,
      state: 'pending',
      applied: null,
    },
  });

  const peer = new FakeAcpPeer();
  const config = {
    harness: ANTIGRAVITY_HARNESS,
    hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_AGY_TOKEN' },
    antigravity: { executable: null, home: path.join(dir, 'home'), workspace: ws, model: null, reasoningEffort: null },
    stateDir: store.dir,
    poll: { inboxMs: 15, discoveryMs: 40, backoffMs: [1], promptTimeoutMs: null, permissionTimeoutMs: 2000, failureBackoffMs: 20 },
  };
  const runtime = new NativeRuntime({
    ...config.antigravity,
    stateDir: store.dir,
    token: config.hub.token,
    hubUrl: config.hub.baseUrl,
    log,
    peer,
  });

  let instance;
  t.after(async () => {
    await instance?.stop();
    await rm(dir, { recursive: true, force: true });
  });

  instance = await createConnector({ config, hub, runtime, store, log });
  await until(() => instance.routes.get(projectId)?.threadId && instance.routes.get(projectId)?.workspace?.receipt?.state === 'ready');
  const initialThreadId = instance.routes.get(projectId).threadId;
  assert.equal(runtime.getPermissionMode(initialThreadId), 'workspace_write');

  // Bump permission_revision to switch live to full_access
  hub.workspace.permission_mode = 'full_access';
  hub.workspace.permission_revision = 2;
  await instance.discover();
  await until(() => runtime.getPermissionMode(initialThreadId) === 'full_access');

  assert.equal(instance.routes.get(projectId).threadId, initialThreadId, 'threadId must be preserved across live permission switch');
  await until(() => hub.reports.some(rep => rep.workspace?.permission_change?.revision === 2 && rep.workspace?.permission_change?.state === 'applied'));
});

test('ModelSettingsControl maps ANTIGRAVITY_UNSUPPORTED to unsupported error_code', async () => {
  const control = new ModelSettingsControl([
    { model_id: 'unavailable-model', reasoning_efforts: ['low'] },
  ]);
  control.configure(true, 'friend');
  control.accept({
    receiver_instance_id: 'inst-1',
    connector_id: connectorId,
    catalog: { version: control.catalog.version },
    revision: 1,
    desired: { revision: 1, model_id: 'unavailable-model', reasoning_effort: 'low' },
  }, 'inst-1');
  const ok = await control.ensure('route-1', 'session-1', false, async () => {
    throw Object.assign(new Error('Antigravity does not offer model=unavailable-model'), { code: 'ANTIGRAVITY_UNSUPPORTED' });
  });
  assert.equal(ok, false);
  const receipt = control.receipt([{ key: 'route-1', sessionId: 'session-1' }]);
  assert.equal(receipt.state, 'failed');
  assert.equal(receipt.error_code, 'unsupported');
});
