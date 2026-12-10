import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createConnector } from '../../common/connector.mjs';
import { Store } from '../../common/store.mjs';
import { MINIMAX_HARNESS } from '../src/harness.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { FakeMinimaxPeer } from './fake-peer.mjs';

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

function createFakeHub({ autoApprove = true, workspace = null } = {}) {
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
          receiver_runtime_v2: true,
          action_outputs: true,
          message_lookup: true,
          receiver_work: true,
          receiver_thoughts: true,
          receiver_turn_controls: true,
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
    pushMessage(body, seq = 1, msgBranchId = null) {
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
        payload: JSON.stringify({ message_id: msgId, ...(msgBranchId ? { branch_id: msgBranchId } : {}) }),
        acknowledged_at: null,
      });
    },
  };
}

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
      p.sendUpdate(sessionId, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Reply ready' } });
      hub.markReply();
      setTimeout(() => p.sendUpdate(sessionId, { sessionUpdate: 'usage_update', used: 3100, size: 200000 }), 30);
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
  assert.deepEqual(initialReport.capabilities.session_permission_modes, { state: 'unsupported', reason: 'not_declared' });
  assert.equal(initialReport.capabilities.live_permission_modes, undefined);

  hub.pushMessage('Please inspect directory', 1);
  await until(() => hub.commands.some(c => c.operation === 'interactions.create'));
  await until(() => hub.reports.some(r => r.runtime?.usage?.input_tokens?.value === 100));

  const finalReport = hub.reports.findLast(r => r.runtime?.usage?.input_tokens?.value === 100);
  assert.equal(finalReport.runtime.usage.output_tokens.value, 15);
  assert.equal(finalReport.runtime.usage.cached_input_tokens.value, 20);

  // The late context update arrives after the turn's report; it must refresh the
  // runtime block rather than leave the card at "not provided / window unknown".
  await until(() => hub.reports.some(r => r.runtime?.context?.used_tokens?.value === 3100));
  const contextReport = hub.reports.findLast(r => r.runtime?.context?.used_tokens?.value === 3100);
  assert.equal(contextReport.runtime.context.window_tokens.value, 200000);
  assert.equal(contextReport.runtime.context.basis, 'estimated_window');
});

test('Connector enforces approval card decline and cancels active turn on stop request', async t => {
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
  assert.equal(wsReady.workspace.permission_mode, undefined);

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
  const peer = new FakeMinimaxPeer();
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
