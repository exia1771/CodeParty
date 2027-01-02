import assert from 'node:assert/strict';
import { test } from 'node:test';
import { Connector } from '../connector.mjs';
import { HubClient } from '../hub/http.mjs';
import { directedMessagePrompt, interactionAnswerPrompt } from '../prompts.mjs';
import { NativeRuntime as CodexRuntime } from '../../codex-app-server/src/native/runtime.mjs';
import { dshInventoryHasTool, ownsToolName } from '../tool-help.mjs';

const binding = { membershipId: '22222222-2222-4222-8222-222222222222', agentId: '33333333-3333-4333-8333-333333333333',
  project: { project_id: '11111111-1111-4111-8111-111111111111', name: 'Synthetic', conversation_kind: 'group', user_call_name: '用户' } };
const message = { message_id: '44444444-4444-4444-8444-444444444444', thread_id: '44444444-4444-4444-8444-444444444444',
  author_agent_id: null, author_name: '用户', created_at: '2026-11-28T00:00:00Z', body: 'Synthetic body.',
  task_id: null, parent_message_id: null, attachments: [] };
const entries = { receiver_work: true, delegation_retired: true, receiver_message_attachments: true, interaction_markdown: true };

test('tool_help prompt is only used when both Hub and native are confirmed', () => {
  const old = directedMessagePrompt({ binding, project: binding.project, message, eventId: 'event',
    persona: null, entries, harnessKind: 'codex', toolHelp: false });
  const compact = directedMessagePrompt({ binding, project: binding.project, message, eventId: 'event',
    persona: null, entries, harnessKind: 'codex', toolHelp: true });
  assert.ok(old.includes('web_draft_open'));
  assert.ok(old.includes('interactions_create 问答/确认'));
  assert.ok(!old.includes('tool_help'));
  assert.ok(compact.includes('tool_help(topic)'));
  assert.ok(!compact.includes('web_draft_open'));
  assert.ok(!compact.includes('interactions_create 问答/确认'));
  // Core send/approval/image rules must survive the compact branch.
  for (const required of ['messages_send', 'idempotency_key', '普通卡非原生授权', '图片须用附件', '无需回复']) {
    assert.ok(compact.includes(required), required);
  }
  assert.ok(compact.length < old.length);

  const interaction = { interaction_id: 'i', kind: 'text', title: 'Question', body: 'Answer?', options: [],
    state: 'answered', response: { text: 'Synthetic answer' } };
  const answer = interactionAnswerPrompt({ binding, project: binding.project, interaction, eventId: 'event',
    persona: null, entries, harnessKind: 'codex', toolHelp: true });
  assert.ok(answer.includes('tool_help(topic)'));
  assert.ok(!answer.includes('interactions_create 问答/确认'));
  assert.ok(answer.includes('普通卡非原生授权'));
});

test('choice cards and plain text both remain options in full and compact prompts', () => {
  for (const conversation_kind of ['direct', 'group']) {
    for (const [toolHelp, explicitWebCli] of [[false, false], [true, false], [true, true]]) {
      const prompt = directedMessagePrompt({ binding, project: { ...binding.project, conversation_kind },
        message, eventId: 'event', entries, toolHelp, explicitWebCli });
      assert.match(prompt, /选方案或确认下一步.*可发卡片，也可用文字/);
      assert.match(prompt, /推荐理由.*allow_text=true/);
      assert.doesNotMatch(prompt, /低频能力（[^）]*cards/);
      assert.match(prompt, /interactions_create/);
      assert.equal(prompt.includes('tool_help("cards")'), toolHelp);
    }
  }
});

test('compact cards preserve retired and old-Hub acceptance conditions', () => {
  const base = { binding, project: binding.project, message, eventId: 'event', persona: null, harnessKind: 'codex', toolHelp: true };
  const retired = directedMessagePrompt({ ...base, entries: { ...entries, delegation_retired: true } });
  assert.ok(retired.includes('委托/分配/验收已移除'));
  const old = directedMessagePrompt({ ...base, entries: { ...entries, delegation_retired: false, task_acceptance_cards: true } });
  assert.ok(old.includes('关联委托的卡片带 task_id'));
  assert.ok(old.includes('成果验收卡只用于已有任务/成果'));
  const direct = directedMessagePrompt({ ...base, project: { ...binding.project, conversation_kind: 'direct' },
    entries: { ...entries, delegation_retired: false, task_acceptance_cards: true } });
  assert.ok(direct.includes('私聊不支持委托任务'));
  const unsupported = directedMessagePrompt({ ...base, entries: { ...entries, delegation_retired: false, task_acceptance_cards: false } });
  assert.ok(unsupported.includes('当前 Hub 未提供成果验收卡'));
});

test('routeHasToolHelp never reuses a stale confirmation (same id reopen, capability withdrawal)', async () => {
  const route = { threadId: 'thread', binding: { workspace: { generation: 1 } } };
  const runtime = { calls: 0, values: [true, false], async hasTool() { this.calls++; return this.values.shift(); } };
  const self = { toolHelpProtocol: true, current: () => true, runtime };
  assert.equal(await Connector.prototype.routeHasToolHelp.call(self, route), true);
  assert.equal(await Connector.prototype.routeHasToolHelp.call(self, route), false);
  assert.equal(runtime.calls, 2, 'same id must be rechecked, never served from an old confirmation');
  route.binding.workspace = { generation: 2 };
  runtime.values.push(false);
  assert.equal(await Connector.prototype.routeHasToolHelp.call(self, route), false);
  assert.equal(runtime.calls, 3, 'new generation must re-check');
  self.toolHelpProtocol = false;
  assert.equal(await Connector.prototype.routeHasToolHelp.call(self, route), false);
  assert.equal(runtime.calls, 3, 'withdrawn Hub capability must not call native or reuse a result');

  const old = { toolHelpProtocol: false, current: () => true, runtime: { hasTool: async () => { throw new Error('must not call'); } } };
  assert.equal(await Connector.prototype.routeHasToolHelp.call(old, { threadId: 't', binding: { workspace: { generation: 1 } } }), false);

  const failing = { toolHelpProtocol: true, current: () => true, runtime: { hasTool: async () => { throw new Error('native missing'); } } };
  assert.equal(await Connector.prototype.routeHasToolHelp.call(failing, { threadId: 't2', binding: { workspace: { generation: 1 } } }), false);
});

test('final prompt selection uses the final capability confirmation and clears stale pending text', async () => {
  const item = { eventId: 'event-1' };
  const route = { pendingToolHelp: { eventId: 'event-1', text: 'compact' } };
  const yes = { async routeHasToolHelp() { return true; } };
  assert.equal(await Connector.prototype.finalToolHelpText.call(yes, route, item, 'full'), 'compact');
  assert.equal(route.pendingToolHelp, null);

  const no = { async routeHasToolHelp() { return false; } };
  assert.equal(await Connector.prototype.finalToolHelpText.call(no, { pendingToolHelp: { eventId: 'event-1', text: 'compact' } }, item, 'full'), 'full');
  assert.equal(await Connector.prototype.finalToolHelpText.call(yes, { pendingToolHelp: { eventId: 'other', text: 'compact' } }, item, 'full'), 'full');
});

test('strict ownership rejects other servers and lookalike suffixes', () => {
  assert.equal(ownsToolName('tool_help', 'harnesshub', 'tool_help', { allowBare: true }), true);
  assert.equal(ownsToolName('tool_help', 'harnesshub', 'tool_help'), false);
  assert.equal(ownsToolName('mcp__harnesshub__tool_help', 'harnesshub', 'tool_help'), true);
  assert.equal(ownsToolName('mcp__HarnessHub__tool_help', 'harnesshub', 'tool_help'), true);
  assert.equal(ownsToolName('mcp__other__tool_help', 'harnesshub', 'tool_help'), false);
  assert.equal(ownsToolName('mcp__harnesshub__other__tool_help', 'harnesshub', 'tool_help'), false);
  assert.equal(ownsToolName('mcp__harnesshub__tool_help_extra', 'harnesshub', 'tool_help'), false);
  assert.equal(ownsToolName('evil__tool_help', 'harnesshub', 'tool_help', { allowBare: true }), false);
});

test('Hub meta request opts into tool_help with the documented header', async () => {
  const original = globalThis.fetch;
  let captured = null;
  globalThis.fetch = async (url, init) => {
    captured = { url, init };
    return new Response(JSON.stringify({ data: { contract_version: '1.0', entries: { tool_help: true } } }),
      { status: 200, headers: { 'content-type': 'application/json' } });
  };
  try {
    const client = new HubClient({ baseUrl: 'http://synthetic.invalid', token: 'synthetic' });
    const meta = await client.meta();
    assert.equal(captured.url, 'http://synthetic.invalid/api/v1/meta');
    assert.equal(captured.init.headers['X-HarnessHub-Tool-Help'], '1');
    assert.equal(meta.entries.tool_help, true);
  } finally { globalThis.fetch = original; }
});

test('DSH inventory requires complete, connected harnesshub and a fully-qualified tool', () => {
  const valid = { complete: true, servers: ['HarnessHub'], tools: ['mcp__HarnessHub__tool_help'] };
  assert.equal(dshInventoryHasTool(valid, 'harnesshub', 'tool_help'), true);
  assert.equal(dshInventoryHasTool({ ...valid, complete: false }, 'harnesshub', 'tool_help'), false);
  assert.equal(dshInventoryHasTool({ ...valid, servers: [] }, 'harnesshub', 'tool_help'), false);
  assert.equal(dshInventoryHasTool({ ...valid, servers: [{ name: 'HarnessHub', status: 'disabled' }] }, 'harnesshub', 'tool_help'), false);
  assert.equal(dshInventoryHasTool({ ...valid, tools: ['tool_help'] }, 'harnesshub', 'tool_help'), false);
  assert.equal(dshInventoryHasTool({ ...valid, tools: ['mcp__Other__tool_help'] }, 'harnesshub', 'tool_help'), false);
  assert.equal(dshInventoryHasTool({ ...valid, tools: ['mcp__HarnessHub__other__tool_help'] }, 'harnesshub', 'tool_help'), false);
  assert.equal(dshInventoryHasTool({ ...valid, tools: ['mcp__HarnessHub__tool_help_extra'] }, 'harnesshub', 'tool_help'), false);
});

test('Codex hasTool is server-scoped, rejects lookalikes and non-connected rows', async () => {
  const pages = [
    { data: [{ name: 'other', tools: { unrelated: {} } }], nextCursor: 'next' },
    { data: [{ name: 'harnesshub', tools: { tool_help: {} }, status: 'connected' }], nextCursor: null },
  ];
  const fake = { _request: async () => pages.shift() };
  assert.equal(await CodexRuntime.prototype.hasTool.call(fake, 'thread', 'harnesshub', 'tool_help'), true);

  const arrayPage = { data: [{ name: 'harnesshub', tools: ['mcp__harnesshub__tool_help'], runtimeStatus: 'connected' }], nextCursor: null };
  assert.equal(await CodexRuntime.prototype.hasTool.call({ _request: async () => arrayPage }, 'thread', 'harnesshub', 'tool_help'), true);
  for (const tools of [['evil__tool_help'], ['mcp__other__tool_help'], ['mcp__harnesshub__other__tool_help']]) {
    assert.equal(await CodexRuntime.prototype.hasTool.call({ _request: async () => ({ data: [{ name: 'harnesshub', tools, status: 'connected' }], nextCursor: null }) },
      'thread', 'harnesshub', 'tool_help'), false, JSON.stringify(tools));
  }
  for (const field of ['runtimeStatus', 'status']) {
    for (const lifecycle of ['disabled', 'failed', 'needs-auth', 'pending']) {
      assert.equal(await CodexRuntime.prototype.hasTool.call({ _request: async () => ({ data: [{ name: 'harnesshub', tools: ['tool_help'], [field]: lifecycle }], nextCursor: null }) },
        'thread', 'harnesshub', 'tool_help'), false, `${field}:${lifecycle}`);
    }
  }
  assert.equal(await CodexRuntime.prototype.hasTool.call({ _request: async () => ({ data: [{ name: 'harnesshub', tools: ['tool_help'], runtimeStatus: 'connected' }], nextCursor: null }) },
    'thread', 'harnesshub', 'tool_help'), true);
  assert.equal(await CodexRuntime.prototype.hasTool.call({ _request: async () => ({ data: [], nextCursor: null }) }, 'thread', 'harnesshub', 'tool_help'), false);
});

test('directed input retains attachment and peer metadata and chooses help only for the final native session', async () => {
  const attachmentId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
  const peerId = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';
  const source = { ...message, kind: 'text', author_agent_id: peerId, author_name: 'Peer',
    parent_message_id: message.message_id, attachments: [
      { attachment_id: attachmentId, name: 'example.png', kind: 'image', media_type: 'image/png',
        byte_size: 1000, width: 400, height: 300 }
    ] };
  const observedThreads = [];
  const self = Object.assign(Object.create(Connector.prototype), {
    interactionEntries: entries, protocolSupport: ['mcp-attachment-content/1'],
    harness: { kind: 'codex' }, toolHelpProtocol: true,
    current: () => true, branchesOn: () => false, routeKey: () => 'route',
    queueCounts: () => ({ queued: 0 }), store: { binding: () => null, snapshot: () => ({ queue: [] }), queueItems: () => [] },
    hub: { get: async () => source },
    runtime: { async hasTool(id, server, tool) {
      observedThreads.push(id);
      assert.equal(server, 'harnesshub');
      assert.equal(tool, 'tool_help');
      return id === 'new-thread';
    } }
  });
  const route = { threadId: 'old-thread', binding: { ...binding, workspace: { generation: 1 } } };
  const item = { eventId: 'event-1', type: 'message.created', payload: { message_id: source.message_id } };
  const full = await self.input(route, item);
  assert.deepEqual(observedThreads, [], 'preparing input must not query the old session');
  assert.ok(full.includes('web_draft_open'));
  route.threadId = 'new-thread';
  const compact = await self.finalToolHelpText(route, item, full);
  assert.deepEqual(observedThreads, ['new-thread']);
  assert.ok(compact.includes('tool_help(topic)'));
  for (const marker of [attachmentId, 'example.png', peerId, source.message_id, 'parent_message_id=', 'idempotency_key']) {
    assert.ok(compact.includes(marker), marker);
  }
  const retryFull = await self.input(route, item);
  route.threadId = 'resumed-without-help';
  assert.equal(await self.finalToolHelpText(route, item, retryFull), retryFull);
  assert.deepEqual(observedThreads, ['new-thread', 'resumed-without-help']);
});

test('late positive native inventory cannot enable compact text after capability withdrawal or generation change', async () => {
  for (const change of ['capability', 'generation', 'thread']) {
    let complete;
    const pending = new Promise(resolve => { complete = resolve; });
    const route = { threadId: 'thread', binding: { workspace: { generation: 1 } } };
    const self = { toolHelpProtocol: true, current: () => true, runtime: { hasTool: () => pending } };
    const result = Connector.prototype.routeHasToolHelp.call(self, route);
    if (change === 'capability') self.toolHelpProtocol = false;
    if (change === 'generation') route.binding.workspace.generation = 2;
    if (change === 'thread') route.threadId = 'other-thread';
    complete(true);
    assert.equal(await result, false, change);
  }
});
