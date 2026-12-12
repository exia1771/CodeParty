import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { createConnector } from '../../common/connector.mjs';
import { Store } from '../../common/store.mjs';
import { readRuntimeSnapshot } from '../src/context.mjs';
import { MINIMAX_HARNESS } from '../src/harness.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { defaultMcodeConfigOptions, FakeMinimaxPeer } from './fake-peer.mjs';

const ids = Array.from({ length: 16 }, (_, i) => `10000000-0000-4000-8000-${String(i).padStart(12, '0')}`);
const [projectId, membershipId, agentId, connectorId, eventId, messageId, cardId, branchId] = ids;
const noop = () => {};
const log = { info: noop, warn: noop, error: noop, debug: noop };

async function until(condition, ms = 4000) {
  const start = performance.now();
  while (!condition()) {
    if (performance.now() - start > ms) throw new Error('Condition timeout');
    await new Promise(resolve => setTimeout(resolve, 10));
  }
}

function createFakeHub({ autoApprove = true, workspace = null, steering = false, background = false } = {}) {
  let outputs = [];
  return {
    reports: [],
    commands: [],
    events: [],
    messages: new Map(),
    cards: new Map(),
    work: [],
    thoughts: [],
    workspace,
    markReply() {
      outputs = [{ counts_as_reply: true, kind: 'message' }];
    },
    async loadContractVersion() {},
    async meta() {
      return {
        hub_instance_id: ids[15],
        entries: {
          receiver_reports: true,
          receiver_runtime: true,
          receiver_session_usage: true,
          receiver_output_throughput: true,
          receiver_output_throughput_call: true,
          receiver_output_throughput_checkpoints: true,
          receiver_runtime_v2: true,
          action_outputs: true,
          message_lookup: true,
          receiver_work: true,
          ...(background ? {
            receiver_background_tasks: true, receiver_background_task_history: true,
            receiver_background_task_details: true, receiver_background_task_targets: true,
          } : {}),
          receiver_work_unplanned_activity: true,
          receiver_thoughts: true,
          receiver_turn_controls: true,
          turn_steering: steering,
          session_permission_modes: true,
          ...(this.workspace ? {
            receiver_workspaces: true,
            live_permission_modes: true,
            conversation_branches: true,
            branch_sessions: true,
          } : {}),
        },
      };
    },
    async post(url, body) {
      if (url.endsWith('/receiver-work/sync')) { this.work.push(structuredClone(body)); return { accepted: true }; }
      if (url.includes('/thoughts')) { this.thoughts.push(structuredClone(body)); return { accepted: true }; }
      if (url.endsWith('/receiver-turn-controls/sync')) return this.turnControlReply?.(body) ?? { stop_request: null };
      throw new Error(`Unexpected fake Hub post ${url}`);
    },
    async get(url, query = {}) {
      if (url === '/api/v1/projects') return { projects: [{ project_id: projectId, conversation_kind: 'direct', name: 'MCode Project' }] };
      if (url.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (url.endsWith('/participation/context')) {
        return {
          project: { project_id: projectId, conversation_kind: 'direct', notify_unmentioned_members: false },
          membership_id: membershipId,
          agent_id: agentId,
          connector_id: connectorId,
          context_version: '1',
          permissions: ['messages.send', 'runs.execute'],
          show_thoughts: true,
          ...(this.workspace ? { workspace: structuredClone(this.workspace) } : {}),
        };
      }
      if (url.endsWith('/snapshot')) return { event_cursor: 100 };
      if (url.endsWith('/inbox')) return { items: this.events.filter(item => item.event_seq > (query.after ?? 0)) };
      if (url.includes('/interactions/')) return this.cards.get(url.split('/').at(-1)) ?? { state: 'pending', version: 1 };
      if (url.includes('/messages/')) return this.messages.get(url.split('/').at(-1));
      if (url.includes('/actions/')) return { items: outputs };
      throw new Error(`Unexpected fake Hub get ${url}`);
    },
    async command(project, operation, payload, key) {
      this.commands.push({ project, operation, payload: structuredClone(payload), key });
      if (operation === 'receivers.report') {
        const validStates = new Set(['supported', 'limited', 'unsupported', 'unverified']);
        const validReasons = new Set(['not_declared', 'version_unsupported', 'not_implemented', 'policy_disabled', 'failed_check', 'untested']);
        for (const cap of Object.values(payload.capabilities)) {
          assert.ok(validStates.has(cap.state));
          assert.ok(cap.reason == null || (cap.state !== 'supported' && validReasons.has(cap.reason)));
        }
        for (const field of ['implementation', 'profile_id', 'agent_name', 'agent_version', 'protocol_version']) {
          const v = payload.receiver?.[field];
          if (v != null) assert.match(v, /^[\x21-\x7e]{1,64}$/);
        }
        this.reports.push(structuredClone(payload));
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
    pushMessage(body, seq = 1, msgBranchId = null, steer = false) {
      const msgId = `10000000-0000-4000-8000-${String(100 + seq).padStart(12, '0')}`;
      const evtId = `10000000-0000-4000-8000-${String(200 + seq).padStart(12, '0')}`;
      this.messages.set(msgId, {
        message_id: msgId,
        author_agent_id: ids[9],
        body,
        kind: 'text',
        created_at: new Date().toISOString(),
        ...(msgBranchId ? { branch_id: msgBranchId } : {}),
      });
      this.events.push({
        event_id: evtId,
        event_seq: 100 + seq,
        event_type: 'message.created',
        payload: JSON.stringify({ message_id: msgId, ...(msgBranchId ? { branch_id: msgBranchId } : {}),
          ...(steer ? { steer_active_turn: true } : {}) }),
        acknowledged_at: null,
      });
      return { eventId: evtId, messageId: msgId };
    },
  };
}

test('a directed update reaches the active MiniMax prompt, while queued chats favor the latest update once', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-steer-'));
  let connector;
  t.after(async () => { await connector?.stop(); await rm(dir, { recursive: true, force: true }); });
  const hub = createFakeHub({ steering: true });
  const held = Promise.withResolvers();
  const prompts = [];
  const steerAttempts = [];
  const peer = new FakeMinimaxPeer({
    async onPrompt(p, { sessionId, prompt }, cancelled) {
      prompts.push(prompt[0].text);
      if (prompts.length === 1) {
        p.sendUpdate(sessionId, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Working' } });
        await Promise.race([held.promise, cancelled]);
      }
      hub.markReply();
      return { stopReason: 'end_turn' };
    },
    async onSteer(_peer, params) {
      steerAttempts.push(params.clientRequestId);
      if (steerAttempts.length === 1) throw Object.assign(new Error('Steering requires an admitted, active ACP prompt Turn for this Session.'), { rpcCode: -32602 });
      if (params.text.includes('Native response lost')) throw Object.assign(new Error('Timeout'), { code: 'TIMEOUT' });
      return { mode: 'steered', turnId: 'native-active-turn' };
    },
  });
  const home = path.join(dir, 'home');
  const store = await Store.open(path.join(dir, 'state'));
  const baseUrl = 'https://127.0.0.1:7443';
  const runtime = new NativeRuntime({ home, workspace: dir, hubUrl: baseUrl, token: 'synthetic-token', stateDir: store.dir, peer });
  connector = await createConnector({ runtime, store, hub, log, config: {
    harness: MINIMAX_HARNESS, hub: { baseUrl, mode: 'token', token: 'synthetic-token' },
    minimax: { executable: 'mcode', home, workspace: dir }, stateDir: store.dir, models: [], prices: [], extensions: [],
    poll: { inboxMs: 20, discoveryMs: 5000, backoffMs: [20], permissionTimeoutMs: 5000, messageLookupPages: 5 },
  } });
  const original = hub.pushMessage('Original request');
  await until(() => prompts.length === 1);
  const update = hub.pushMessage('Peer already finished the work', 2, null, true);
  await until(() => store.event(update.eventId)?.reason === 'native_steered');
  assert.deepEqual(steerAttempts, [update.eventId, update.eventId]);
  assert.equal(store.event(original.eventId).state, 'in_flight');
  const steer = peer.requests.find(r => r.method === 'mcode/session/steer');
  assert.equal(steer.params.clientRequestId, update.eventId);
  assert.match(steer.params.text, /下一次工具调用先用 messages_send/);
  assert.match(steer.params.text, /Peer already finished the work/);
  assert.equal(prompts.length, 1);

  const uncertain = hub.pushMessage('Native response lost', 3, null, true);
  await until(() => store.event(uncertain.eventId)?.state === 'unknown');
  held.resolve();
  await until(() => store.event(original.eventId)?.state === 'completed');
  const older = hub.pushMessage('Older waiting update', 4, null, true);
  const newest = hub.pushMessage('Newest waiting update', 5, null, true);
  await until(() => store.event(older.eventId)?.state === 'completed' && store.event(newest.eventId)?.state === 'completed');
  assert.deepEqual(prompts.slice(1).map(text => /(?:Older|Newest) waiting update/.exec(text)?.[0]),
    ['Newest waiting update', 'Older waiting update']);
  assert.equal(prompts.some(prompt => prompt.includes('Native response lost')), false);
});

async function usageStore(dir) {
  const sqliteDir = path.join(dir, 'home', 'v2', 'sqlite');
  await mkdir(sqliteDir, { recursive: true });
  const writeUsage = (sessionId, input, cached, output, written = 0) => {
    const db = new DatabaseSync(path.join(sqliteDir, 'runtime-state.sqlite'));
    try {
      db.exec(`CREATE TABLE IF NOT EXISTS local_runtime_token_usage (
        session_id TEXT, input_tokens INTEGER, cache_read_tokens INTEGER, cache_write_tokens INTEGER,
        output_tokens INTEGER, reasoning_tokens INTEGER
      )`);
      db.prepare('INSERT INTO local_runtime_token_usage VALUES (?, ?, ?, ?, ?, 0)').run(sessionId, input, cached, written, output);
    } finally { db.close(); }
  };
  const writeContext = (sessionId, used, createdAt, usage) => {
    const db = new DatabaseSync(path.join(sqliteDir, 'runtime-state.sqlite'));
    try {
      db.exec(`CREATE TABLE IF NOT EXISTS local_runtime_message_rows (
        id INTEGER PRIMARY KEY, session_id TEXT, role TEXT, created_at_ms INTEGER, data_json TEXT
      )`);
      db.prepare('INSERT INTO local_runtime_message_rows (session_id, role, created_at_ms, data_json) VALUES (?, ?, ?, ?)')
        .run(sessionId, 'assistant', createdAt, JSON.stringify({ msg_content: 'private fixture text', usage, context_usage: {
          used_tokens: used, context_window_tokens: 200000, components: [
            { kind: 'SYSTEM_PROMPT', tokens: 600 }, { kind: 'TOOLS', tokens: 0 }, { kind: 'MESSAGES', tokens: 2000 },
          ],
        } }));
    } finally { db.close(); }
  };

  return { writeUsage, writeContext };
}

test('MiniMax pairs only the latest call in this session and turn, excluding invalid timing and buffered bursts', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-speed-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const { writeContext } = await usageStore(dir);
  const read = async () => (await readRuntimeSnapshot(path.join(dir, 'home'), 'current', 100, { includeCall: true })).call;
  const usage = { output_tokens: 150, decode_duration_ms: 1250, request_duration_ms: 1600 };
  writeContext('current', 20, 99, usage);
  writeContext('other', 30, 101, usage);
  assert.equal(await read(), null);
  writeContext('current', 40, 102, usage);
  const valid = await read();
  assert.equal(valid.tokens, 150);
  assert.equal(valid.elapsed, 1250);
  writeContext('current', 40, 103);
  assert.deepEqual(await read(), valid);
  for (const invalid of [{ output_tokens: 150 }, { decode_duration_ms: 1250 }, { ...usage, decode_duration_ms: 0 },
    { ...usage, decode_duration_ms: 5 }, { ...usage, output_tokens: -1 }]) {
    writeContext('current', 50, 103, invalid);
    assert.equal(await read(), null);
  }
});

test('MiniMax resumes session counters before the next prompt and reads totals when ACP omits usage', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-resume-'));
  const { writeUsage, writeContext } = await usageStore(dir);
  const peer = new FakeMinimaxPeer();
  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'), workspace: dir, peer,
    peerFactory: () => new FakeMinimaxPeer({
      sessions: peer.sessions,
      onPrompt: async (_, { sessionId }) => {
        writeUsage(sessionId, 20, 30, 9);
        writeContext(sessionId, 4500, Date.now());
        return { stopReason: 'end_turn' };
      },
    }),
  });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  await runtime.start();
  const id = await runtime.open();
  writeUsage(id, 25, 70, 12, 5);
  writeContext(id, 4100, Date.now() - 60000);
  assert.equal(await runtime.open({ savedThreadId: id }), id);
  const insights = MINIMAX_HARNESS.createInsights({ source: 'minimax-code', freshSession: false });
  insights.setMetadata(runtime.getMetadata(id));
  const before = insights.block({ sessionUsage: true, costEstimates: true });
  assert.equal(before.context.used_tokens.value, 4100);
  assert.equal(before.session_usage.input_tokens.value, 100);
  assert.equal(before.session_usage.cached_input_tokens.value, 70);
  assert.equal(before.session_usage.cache_write_input_tokens.value, 5);
  assert.equal(before.usage, undefined);
  assert.equal(insights.block().session_usage, undefined);

  runtime.on('usage', data => insights.setUsage(data));
  runtime.on('native-turn-started', data => insights.beginNativeTurn(data));
  runtime.on('native-turn-completed', data => insights.finishNativeTurn(data));
  insights.startTurn();
  await runtime.prompt(id, 'Continue');
  insights.endTurn();
  const after = insights.block({ sessionUsage: true });
  assert.equal(after.context.used_tokens.value, 4500);
  assert.equal(after.session_usage.input_tokens.value, 150);
  assert.equal(after.session_usage.cached_input_tokens.value, 100);
  assert.equal(after.usage.input_tokens.value, 50);
  assert.deepEqual(insights.costCounters(), { input: 50, cached: 30, written: 0, output: 9 });
});

test('Connector runs MiniMax Code end-to-end with honest capability report, approval card roundtrip, and usage insights', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-conn-'));
  let connector;
  t.after(async () => { await connector?.stop(); await rm(dir, { recursive: true, force: true }); });

  const wsDir = path.join(dir, 'ws');
  await mkdir(wsDir, { recursive: true });
  const logs = [];
  const captureLog = Object.fromEntries(['info', 'warn', 'error', 'debug'].map(level => [level,
    (event, fields) => logs.push({ level, event, ...fields })]));
  const hub = createFakeHub({
    autoApprove: true,
    workspace: null,
  });

  const { writeUsage, writeContext } = await usageStore(dir);
  const finish = Promise.withResolvers();
  const peer = new FakeMinimaxPeer({
    onPrompt: async (p, { sessionId }) => {
      const perm = await p.requestPermission({
        sessionId,
        toolCall: { toolCallId: 'tc-exec', kind: 'execute', title: 'Run pwd', rawInput: { command: 'pwd' } },
        options: [
          { kind: 'allow_once', optionId: 'allow-1' },
          { kind: 'reject_once', optionId: 'reject-1' },
        ],
      });
      assert.deepEqual(perm, { outcome: { outcome: 'selected', optionId: 'allow-1' } });
      const update = (sessionUpdate, fields) => p.sendUpdate(sessionId, { sessionUpdate, ...fields });
      update('tool_call', { toolCallId: 'todos', title: 'todowrite', kind: 'edit', status: 'in_progress',
        rawInput: { todos: [{ content: 'Inspect', status: 'in_progress' }, { content: 'Verify', status: 'pending' }] } });
      update('tool_call_update', { toolCallId: 'todos', status: 'completed' });
      update('agent_thought_chunk', { messageId: 'step-a', content: { type: 'text', text: 'First ' } });
      update('agent_thought_chunk', { messageId: 'step-a', content: { type: 'text', text: 'segment' } });
      update('tool_call', { toolCallId: 'read', name: 'read', kind: 'read', status: 'in_progress', rawInput: { path: 'README.md' } });
      update('tool_call_update', { toolCallId: 'read', status: 'completed' });
      // 0.8.8 persists each model call while ACP is still waiting on the rest of the turn.
      writeContext(sessionId, 2400, Date.now(), { output_tokens: 7, decode_duration_ms: 140, request_duration_ms: 500 });
      writeUsage(sessionId, 35, 15, 7);
      writeUsage('another-session', 999, 999, 999);
      await finish.promise;
      writeUsage(sessionId, 45, 5, 8);
      update('plan', { entries: [{ content: 'Inspect', status: 'completed' }, { content: 'Verify', status: 'in_progress' }] });
      update('agent_thought_chunk', { messageId: 'step-b', content: { type: 'text', text: 'Second segment' } });
      update('tool_call', { toolCallId: 'shell', name: 'bash', kind: 'execute', status: 'in_progress', rawInput: { command: 'pwd' } });
      update('tool_call', { toolCallId: 'task', title: 'task', kind: 'other', status: 'in_progress',
        rawInput: { description: 'Check fixture', prompt: 'private fixture text' } });
      update('tool_call_update', { toolCallId: 'shell', status: 'completed', rawOutput: { exitCode: 0 } });
      update('tool_call_update', { toolCallId: 'task', status: 'completed' });
      update('plan', { entries: [{ content: 'Inspect', status: 'completed' }, { content: 'Verify', status: 'completed' }] });
      p.sendUpdate(sessionId, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Reply ready' } });
      hub.markReply();
      // The shipped CLI can persist context even when neither ACP nor /context returns it.
      writeContext(sessionId, 3100, Date.now());
      writeContext('another-session', 9999, Date.now());
      writeContext(sessionId, 9998, Date.now() - 60_000);
      return {
        stopReason: 'end_turn',
        usage: { inputTokens: 80, cachedReadTokens: 20, cachedWriteTokens: 0, outputTokens: 15, totalTokens: 115 },
      };
    },
  });

  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: wsDir,
    hubUrl: 'https://127.0.0.1:7443',
    token: 'conn-tok',
    stateDir: path.join(dir, 'state'),
    usagePollMs: 25,
    peer,
  });

  const store = await Store.open(path.join(dir, 'state'));
  connector = await createConnector({
    config: {
      harness: MINIMAX_HARNESS,
      hub: { baseUrl: 'https://127.0.0.1:7443', mode: 'token', token: 'conn-tok', tokenEnv: 'HUB_TOK', credentialEnv: 'HUB_CRED' },
      minimax: { executable: 'mcode', home: path.join(dir, 'home'), workspace: wsDir, attachmentReadRoots: [] },
      stateDir: path.join(dir, 'state'),
      poll: { inboxMs: 25, discoveryMs: 5000, backoffMs: [20, 40], permissionTimeoutMs: 5000, messageLookupPages: 5 },
      models: [],
      prices: [],
      extensions: [],
      sharedMcpBindings: {},
    },
    log: captureLog,
    hub,
    store,
    runtime,
  });

  await until(() => hub.reports.some(r => r.receiver?.agent_version === '0.8.2'));
  const initialReport = hub.reports.findLast(r => r.receiver?.agent_version === '0.8.2');
  assert.equal(initialReport.receiver.profile_id, 'minimax-code');
  assert.equal(initialReport.receiver.agent_name, 'minimax-code');
  assert.equal(initialReport.receiver.agent_version, '0.8.2');
  assert.equal(initialReport.capabilities.structured_question.state, 'unsupported');
  assert.deepEqual(initialReport.capabilities.session_permission_modes, { state: 'supported' });
  assert.equal(initialReport.capabilities.live_permission_modes, undefined);

  hub.pushMessage('Please inspect directory', 1);
  await until(() => hub.commands.some(c => c.operation === 'interactions.create'));
  try {
    await until(() => hub.reports.some(r => r.runtime?.context?.used_tokens?.value === 2400));
    const live = hub.reports.findLast(r => r.runtime?.context?.used_tokens?.value === 2400).runtime;
    assert.equal(live.session_usage.input_tokens.value, 50);
    assert.equal(live.session_usage.cached_input_tokens.value, 15);
    assert.equal(live.session_usage.output_tokens.value, 7);
    const speed = live.output_throughput;
    assert.equal(speed.scope, 'call');
    assert.equal(speed.timing_basis, 'decode');
    assert.equal(speed.output_tokens.value, 7);
    assert.equal(speed.elapsed_ms.value, 140);
    assert.equal(speed.elapsed_ms.quality, 'reported');
    const insights = connector.routes.values().next().value.insights;
    assert.equal(insights.block({ outputThroughput: true }).output_throughput, undefined);
    assert.equal(insights.block({ outputThroughputCall: true }).output_throughput, undefined);
    const fallback = insights.block({ outputThroughput: true, outputThroughputCheckpoints: true }).output_throughput;
    assert.equal(fallback.timing_basis, 'turn_elapsed');
    assert.equal(fallback.elapsed_ms.quality, 'estimated');
    assert.equal(fallback.output_tokens.value, 7);
    assert.equal(insights.block({ outputThroughput: true, outputThroughputCall: true }).output_throughput.sample_id, speed.sample_id);
  } finally { finish.resolve(); }
  await until(() => hub.reports.some(r => r.runtime?.usage?.input_tokens?.value === 100));

  const finalReport = hub.reports.findLast(r => r.runtime?.usage?.input_tokens?.value === 100);
  assert.equal(finalReport.runtime.session_usage.input_tokens.value, 100);
  assert.equal(finalReport.runtime.session_usage.cached_input_tokens.value, 20);
  assert.equal(finalReport.runtime.usage.output_tokens.value, 15);
  assert.equal(finalReport.runtime.usage.cached_input_tokens.value, 20);
  await until(() => hub.reports.some(r => r.runtime?.output_throughput?.timing_basis === 'turn_wall'));
  const completed = hub.reports.findLast(r => r.runtime?.output_throughput?.timing_basis === 'turn_wall').runtime.output_throughput;
  assert.equal(completed.scope, 'turn');
  assert.equal(completed.output_tokens.value, 15);

  await until(() => hub.reports.some(r => r.runtime?.context?.used_tokens?.value === 3100));
  const contextReport = hub.reports.findLast(r => r.runtime?.context?.used_tokens?.value === 3100);
  assert.equal(contextReport.runtime.context.breakdown.message_tokens.value, 2000);
  assert.equal(contextReport.runtime.session_usage.input_tokens.value, 100);
  assert.equal(contextReport.runtime.context.window_tokens.value, 200000);
  assert.equal(contextReport.runtime.context.basis, 'estimated_window');
  assert.equal(contextReport.runtime.context.breakdown.system_tokens.value, 600);
  assert.equal(contextReport.runtime.context.breakdown.tools_tokens.value, 0);
  assert.equal(peer.requests.filter(r => r.method === 'session/prompt').length, 1);

  await until(() => hub.work.some(r => r.snapshot.steps.some(step => step.items.some(item => item.title === 'task · Check fixture' && item.status === 'completed'))));
  const work = hub.work.at(-1).snapshot;
  const [inspect, verify] = work.steps;
  assert.deepEqual(inspect.items.filter(item => item.kind === 'thought').map(item => item.text), ['First segment']);
  assert.deepEqual(verify.items.filter(item => item.kind === 'thought').map(item => item.text), ['Second segment']);
  assert.ok(inspect.items.some(item => item.kind === 'read' && item.title === 'read' && item.paths.includes('README.md')));
  assert.ok(verify.items.some(item => item.kind === 'command' && item.title === 'bash' && item.command === 'pwd' && item.exit_code === 0));
  assert.equal(JSON.stringify({ work, contextReport }).includes('private fixture text'), false);

  const session = peer.requests.find(r => r.method === 'session/prompt').params.sessionId;
  peer.sendUpdate(session, { sessionUpdate: 'usage_update', used: 3100, size: 200000 });
  assert.equal(connector.routes.values().next().value.insights.block({ runtimeV2: true }).context.breakdown.system_tokens.value, 600);
  peer.sendUpdate(session, { sessionUpdate: 'usage_update', used: 3200, size: 200000 });
  await until(() => hub.reports.some(r => r.runtime?.context?.used_tokens?.value === 3200));
  assert.equal(hub.reports.findLast(r => r.runtime?.context?.used_tokens?.value === 3200).runtime.context.breakdown, undefined);
});

test('MiniMax syncs native commands and helpers to the Hub panel and observes completion after the parent turn', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-panel-'));
  const home = path.join(dir, 'home');
  const sqliteDir = path.join(home, 'v2', 'sqlite');
  await mkdir(sqliteDir, { recursive: true });
  const db = new DatabaseSync(path.join(sqliteDir, 'runtime-state.sqlite'));
  let connector;
  t.after(async () => {
    await connector?.stop();
    db.close();
    await rm(dir, { recursive: true, force: true });
  });
  db.exec(`
    CREATE TABLE local_runtime_background_tasks (
      task_id TEXT PRIMARY KEY, owner_session_id TEXT, kind TEXT, status TEXT, created_at_ms INTEGER,
      ended_at_ms INTEGER, record_json TEXT, is_deleted INTEGER DEFAULT 0
    );
    CREATE TABLE local_runtime_message_rows (
      id INTEGER PRIMARY KEY, session_id TEXT, turn_id TEXT, role TEXT, created_at_ms INTEGER, data_json TEXT
    )`);
  const insert = db.prepare(`INSERT INTO local_runtime_background_tasks
    (task_id, owner_session_id, kind, status, created_at_ms, record_json) VALUES (?, ?, ?, 'running', ?, ?)`);
  const hub = createFakeHub({ background: true });
  const held = Promise.withResolvers();
  let prompts = 0;
  const peer = new FakeMinimaxPeer({
    async onPrompt(p, { sessionId }, cancelled) {
      if (++prompts === 1) {
        const started = Date.now();
        const helper = { toolCallId: 'helper', metadata: { childSessionId: 'child', subTurnId: 'sub-turn' } };
        insert.run('bg_cmd', sessionId, 'bash', started, JSON.stringify({ toolCallId: 'shell' }));
        insert.run('bg_helper', sessionId, 'subagent', started, JSON.stringify(helper));
        insert.run('bg_foreign', 'different-session', 'subagent', started + 1, JSON.stringify(helper));
        const addCall = db.prepare("INSERT INTO local_runtime_message_rows VALUES (NULL, ?, ?, 'assistant', ?, ?)");
        const activity = (id, file) => JSON.stringify({ tool_calls: [{
          tool_call_id: id, tool_name: 'read', tool_call_status: 2, tool_call_args: JSON.stringify({ path: file }),
          tool_call_result_data: JSON.stringify({ content: [{ text: 'private fixture body' }] }),
        }] });
        addCall.run('child', 'sub-turn', started + 1, activity('read-1', 'src/example.mjs'));
        addCall.run('child', 'another-turn', started + 2, activity('unrelated', 'foreign.txt'));
        addCall.run('other-child', 'sub-turn', started + 3, activity('other', 'foreign.txt'));
        const launch = (toolCallId, name, rawInput, details) => {
          p.sendUpdate(sessionId, { sessionUpdate: 'tool_call', toolCallId, name, title: name });
          p.sendUpdate(sessionId, { sessionUpdate: 'tool_call_update', toolCallId, status: 'in_progress', rawInput });
          p.sendUpdate(sessionId, { sessionUpdate: 'tool_call_update', toolCallId, status: 'completed', rawOutput: { details } });
        };
        launch('ordinary', 'bash', { command: 'pwd' }, { status: 'succeeded', task_id: 'bg_ordinary' });
        launch('shell', 'bash', { command: 'echo sample', description: 'Check build', run_in_background: true },
          { status: 'started', task_id: 'bg_cmd' });
        launch('helper', 'task', { description: 'Inspect files', prompt: 'private fixture input', run_in_background: true },
          { status: 'started', task_id: 'bg_helper', agent_display_name: 'Explore', sub_session_id: 'child' });
        await Promise.race([held.promise, cancelled]);
      }
      hub.markReply();
      return { stopReason: 'end_turn' };
    },
  });
  const store = await Store.open(path.join(dir, 'state'));
  const baseUrl = 'https://127.0.0.1:7443';
  const runtime = new NativeRuntime({ home, workspace: dir, hubUrl: baseUrl,
    token: 'synthetic-token', stateDir: store.dir, peer, backgroundPollMs: 25 });
  connector = await createConnector({ runtime, store, hub, log, config: {
    harness: MINIMAX_HARNESS, hub: { baseUrl, mode: 'token', token: 'synthetic-token' },
    minimax: { executable: 'mcode', home, workspace: dir }, memoryRoot: path.join(dir, 'memory'),
    stateDir: store.dir, models: [], prices: [], extensions: [],
    poll: { inboxMs: 20, discoveryMs: 5000, backoffMs: [20], permissionTimeoutMs: 5000, messageLookupPages: 5 },
  } });
  const original = hub.pushMessage('Inspect fixture');
  const tasks = () => hub.work.at(-1)?.snapshot.background_tasks ?? [];
  await until(() => tasks().some(task => task.operations?.length));
  assert.deepEqual(tasks().map(task => task.kind).sort(), ['command', 'subagent']);
  assert.ok(tasks().every(task => task.status === 'running'));
  const helper = tasks().find(task => task.kind === 'subagent');
  assert.equal(helper.agent_label, 'Explore');
  assert.equal(helper.title, 'Inspect files');
  assert.equal(helper.activity_count, 1);
  assert.equal(helper.operations[0].status, 'completed');
  assert.deepEqual(helper.operations[0].files, [{ path: 'src/example.mjs', kind: 'read' }]);
  held.resolve();
  await until(() => store.event(original.eventId)?.state === 'completed');
  assert.ok(tasks().every(task => task.status === 'running'));
  const summary = path.join(home, 'background-tasks', 'bg_helper');
  await mkdir(summary, { recursive: true });
  await writeFile(path.join(summary, 'summary.txt'), 'Checked fixture');
  db.prepare("UPDATE local_runtime_background_tasks SET status = 'succeeded', ended_at_ms = ? WHERE task_id = 'bg_helper'").run(Date.now());
  await until(() => tasks().some(task => task.result === 'Checked fixture'));
  assert.equal(prompts, 1);
  db.prepare("UPDATE local_runtime_background_tasks SET status = 'failed', ended_at_ms = ?, record_json = ? WHERE task_id = 'bg_cmd'")
    .run(Date.now(), JSON.stringify({ toolCallId: 'shell', metadata: { durationMs: 777, bashDetails: {
      execution: { exitCode: 7 }, processOutput: { stderr: 'fixture failure synthetic-token', stderrTruncated: true },
    } } }));
  await until(() => tasks().some(task => task.exit_code === 7));
  const command = tasks().find(task => task.kind === 'command');
  assert.equal(command.detail, 'echo sample');
  assert.equal(command.status, 'failed');
  assert.equal(command.duration_ms, 777);
  assert.equal(command.result_truncated, true);
  assert.match(command.result, /fixture failure/);
  assert.doesNotMatch(JSON.stringify(hub.work), /private fixture|foreign.txt|synthetic-token/);
  await until(() => prompts === 2);
  assert.equal(tasks().find(task => task.kind === 'subagent').activity_count, 1);
});

test('Connector confirms live MiniMax permissions in place, enforces decline and cancels on stop', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-stop-'));
  let connector;
  t.after(async () => { await connector?.stop(); await rm(dir, { recursive: true, force: true }); });

  const wsDir = path.join(dir, 'ws');
  await mkdir(wsDir, { recursive: true });
  const hub = createFakeHub({
    autoApprove: false,
    workspace: {
      generation: 1,
      request_id: ids[11],
      requested_path: wsDir,
      permission_mode: 'workspace_write',
      permission_mode_explicit: true,
      permission_revision: 1,
      history_after_event_seq: 0,
      state: 'pending',
      applied: null,
    },
  });
  let stopIssued = false;
  let turnReceipt = null;
  hub.turnControlReply = body => {
    if (body.receipt) turnReceipt = body.receipt;
    if (body.execution_id && !stopIssued) {
      stopIssued = true;
      return {
        stop_request: {
          state: 'requested',
          request_id: ids[10],
          execution_id: body.execution_id,
          action_id: body.action_id,
          receiver_instance_id: body.receiver_instance_id,
          membership_id: body.membership_id,
          generation: body.generation,
        },
      };
    }
    return { stop_request: null };
  };

  let declineObserved = false;
  const peer = new FakeMinimaxPeer({
    onPrompt: async (p, { sessionId }, cancelPromise) => {
      const perm = await p.requestPermission({
        sessionId,
        toolCall: { toolCallId: 'tc-deny', kind: 'execute', title: 'Dangerous op', rawInput: { command: 'rm -rf /tmp/x' } },
        options: [
          { kind: 'allow_once', optionId: 'allow-1' },
          { kind: 'reject_once', optionId: 'reject-1' },
        ],
      });
      declineObserved = perm?.outcome?.optionId === 'reject-1';
      return cancelPromise;
    },
  });

  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: wsDir,
    hubUrl: 'https://127.0.0.1:7443',
    token: 'conn-tok',
    stateDir: path.join(dir, 'state'),
    peer,
  });

  const store = await Store.open(path.join(dir, 'state'));
  connector = await createConnector({
    config: {
      harness: MINIMAX_HARNESS,
      hub: { baseUrl: 'https://127.0.0.1:7443', mode: 'token', token: 'conn-tok', tokenEnv: 'HUB_TOK', credentialEnv: 'HUB_CRED' },
      minimax: { executable: 'mcode', home: path.join(dir, 'home'), workspace: wsDir, attachmentReadRoots: [] },
      stateDir: path.join(dir, 'state'),
      poll: { inboxMs: 25, discoveryMs: 5000, backoffMs: [20, 40], permissionTimeoutMs: 5000, messageLookupPages: 5 },
      models: [],
      prices: [],
      extensions: [],
      sharedMcpBindings: {},
    },
    log,
    hub,
    store,
    runtime,
  });

  await until(() => hub.reports.some(r => r.workspace?.state === 'ready'));
  const wsReady = hub.reports.findLast(r => r.workspace?.state === 'ready');
  assert.equal(wsReady.workspace.permission_mode, 'workspace_write');
  assert.deepEqual(wsReady.capabilities.session_permission_modes, { state: 'supported' });
  assert.deepEqual(wsReady.capabilities.live_permission_modes, { state: 'supported' });
  await until(() => hub.reports.some(r => r.workspace?.permission_change?.state === 'applied'
    && r.workspace.permission_change.permission_mode === 'workspace_write' && r.workspace.permission_change.revision === 1));
  const route = connector.routes.get(projectId);
  const originalId = route.threadId;
  for (const [revision, mode, native] of [[2, 'full_access', 'bypassPermissions'], [3, 'workspace_write', 'default']]) {
    route.binding.workspace = { ...route.binding.workspace, permission_mode: mode, permission_revision: revision };
    await connector.ensureLivePermissions(route);
    await until(() => hub.reports.some(r => r.workspace?.permission_change?.revision === revision
      && r.workspace.permission_change.state === 'applied' && r.workspace.permission_change.permission_mode === mode
      && r.workspace.permission_mode === mode && r.workspace.request_id === ids[11]));
    assert.equal(peer.processMode, native);
    assert.equal(route.threadId, originalId);
  }

  hub.pushMessage('Try risky command then wait', 1);
  await until(() => hub.commands.some(c => c.operation === 'interactions.create'));
  hub.cards.set(cardId, { state: 'answered', version: 2, response: { decision: 'decline' } });
  await until(() => declineObserved);
  await until(() => turnReceipt?.state === 'interrupted');
  assert.ok(peer.notifications.some(n => n.method === 'session/cancel'));
});

test('Connector rejects explicit permission_mode_explicit with unsupported instead of faking confirmation', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'mcode-explicit-perm-'));
  let connector;
  t.after(async () => { await connector?.stop(); await rm(dir, { recursive: true, force: true }); });

  const wsDir = path.join(dir, 'ws');
  await mkdir(wsDir, { recursive: true });
  const hub = createFakeHub({
    workspace: {
      generation: 1,
      request_id: ids[12],
      requested_path: wsDir,
      permission_mode: 'full_access',
      permission_mode_explicit: true,
      permission_revision: 1,
      history_after_event_seq: 0,
      state: 'pending',
      applied: null,
    },
  });
  const peer = new FakeMinimaxPeer({ configOptionsFactory: defaultMcodeConfigOptions });
  const runtime = new NativeRuntime({
    home: path.join(dir, 'home'),
    workspace: wsDir,
    hubUrl: 'https://127.0.0.1:7443',
    token: 'conn-tok',
    stateDir: path.join(dir, 'state'),
    peer,
  });
  const store = await Store.open(path.join(dir, 'state'));
  connector = await createConnector({
    config: {
      harness: MINIMAX_HARNESS,
      hub: { baseUrl: 'https://127.0.0.1:7443', mode: 'token', token: 'conn-tok', tokenEnv: 'HUB_TOK', credentialEnv: 'HUB_CRED' },
      minimax: { executable: 'mcode', home: path.join(dir, 'home'), workspace: wsDir, attachmentReadRoots: [] },
      stateDir: path.join(dir, 'state'),
      poll: { inboxMs: 20, discoveryMs: 40, backoffMs: [10], permissionTimeoutMs: 5000, messageLookupPages: 5 },
      models: [],
      prices: [],
      extensions: [],
      sharedMcpBindings: {},
    },
    log,
    hub,
    store,
    runtime,
  });

  await until(() => hub.reports.some(r => r.workspace?.request_id === ids[12] && r.workspace?.state === 'failed'));
  const failedReport = hub.reports.findLast(r => r.workspace?.request_id === ids[12]);
  assert.equal(failedReport.workspace.state, 'failed');
  assert.equal(failedReport.workspace.error_code, 'unsupported');
  assert.equal(failedReport.workspace.permission_mode, undefined);
  assert.deepEqual(failedReport.capabilities.session_permission_modes, { state: 'unsupported', reason: 'not_declared' });
  assert.equal(failedReport.capabilities.live_permission_modes, undefined);
  assert.equal(peer.processMode, 'default');
});
