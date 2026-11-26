import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { FakeAcpPeer } from './fake-peer.mjs';

const mcpCall = (id, server, tool = 'attachments_send') => ({ toolCallId: id, kind: 'execute',
  title: `MCP Tool ${tool}`, rawInput: { ServerName: server, ToolName: tool, Arguments: {} } });
const directSend = (id, server) => ({ toolCallId: id, kind: 'other', name: `mcp_${server}_attachments_send`,
  title: `Run mcp_${server}_attachments_send`, rawInput: {
    paths: ['/synthetic/file.svg'], client_message_id: 'synthetic', body: '', toolSummary: 'synthetic',
  } });

async function fixture(t) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-attachment-routes-'));
  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({ home: path.join(dir, 'home'), workspace: dir, stateDir: path.join(dir, 'state'),
    hubUrl: 'http://hub.synthetic.invalid', token: 'synthetic-hub-token', peer });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  await runtime.start();
  const open = savedThreadId => runtime.open({ cwd: dir, savedThreadId, permissionMode: 'workspace_write',
    attachment: { projectId: 'synthetic-project', membershipId: 'synthetic-member' } });
  return { runtime, peer, open };
}

test('attachment routes configure unique exact MCP names and canonical per-session invocation instructions', async t => {
  const { runtime, peer, open } = await fixture(t);
  const a = await open();
  const first = peer.requests.filter(request => request.method === 'session/new').at(-1).params;
  const b = await open();
  const second = peer.requests.filter(request => request.method === 'session/new').at(-1).params;
  assert.match(first.mcpServers[0].name, /^harnesshub_local_[A-Za-z0-9_-]{22}$/);
  assert.notEqual(first.mcpServers[0].name, second.mcpServers[0].name);
  for (const [id, params] of [[a, first], [b, second]]) {
    assert.equal(runtime.threads.get(id).attachmentServerName, params.mcpServers[0].name);
    const instructions = params._meta.antigravity.systemPrompt.append;
    assert.ok(instructions.includes(params.mcpServers[0].name));
    assert.match(instructions, /call_mcp_tool/);
    assert.match(instructions, /ServerName.*ToolName.*Arguments/);
    for (const tool of ['attachments_send', 'attachments_cache']) {
      const nativeName = `mcp_${params.mcpServers[0].name}_${tool}`;
      assert(nativeName.length <= 64);
      assert(instructions.includes(nativeName));
    }
  }
  await runtime.close(a);
  await open(a);
  const resumed = peer.requests.filter(request => request.method === 'session/resume').at(-1).params;
  assert.notEqual(resumed.mcpServers[0].name, first.mcpServers[0].name, 'restored binding must not trust the old attachment process');
  assert.ok(resumed._meta.antigravity.systemPrompt.append.includes(resumed.mcpServers[0].name));
});

test('configured attachment permissions and sends trust only the current route canonical MCP envelope', async t => {
  const { runtime, peer, open } = await fixture(t);
  const a = await open();
  const b = await open();
  const own = runtime.threads.get(a).attachmentServerName;
  const foreign = runtime.threads.get(b).attachmentServerName;
  const metrics = [];
  runtime.on('metric-item', event => metrics.push(event));
  const approvals = [];
  runtime.on('approval', approval => { approvals.push(approval); approval.respond('decline'); });
  peer.onPrompt = async fake => {
    for (const call of [mcpCall('attachments_send', own), mcpCall('attachments_cache', own, 'attachments_cache'),
      directSend('direct-send', own)]) {
      const id = call.toolCallId;
      fake.sendUpdate(a, { ...call, sessionUpdate: 'tool_call', status: 'in_progress' });
      assert.deepEqual(await fake.requestPermission(a, { toolCallId: id }),
        { outcome: { outcome: 'selected', optionId: 'allow-once' } });
      fake.sendUpdate(a, { sessionUpdate: 'tool_call_update', toolCallId: id, status: 'completed' });
    }
    for (const [index, call] of [
      mcpCall('other-route', foreign), mcpCall('generic', 'harnesshub_local'),
      mcpCall('unbound-hash', 'harnesshub_local_b74b9948'),
      directSend('foreign-direct', foreign),
      { ...directSend('shell-direct', own), kind: 'execute',
        rawInput: { ...directSend('shell-direct', own).rawInput, CommandLine: 'synthetic shell command' } },
      { toolCallId: 'title-only', kind: 'other', title: `mcp__${own}__attachments_send`,
        rawInput: { serverName: own } },
    ].entries()) {
      fake.sendUpdate(a, { ...call, sessionUpdate: 'tool_call', status: 'in_progress' });
      assert.deepEqual(await fake.requestPermission(a, { toolCallId: call.toolCallId }),
        { outcome: { outcome: 'selected', optionId: 'reject-once' } }, `untrusted identity ${index}`);
      fake.sendUpdate(a, { sessionUpdate: 'tool_call_update', toolCallId: call.toolCallId, status: 'failed' });
    }
    return { stopReason: 'end_turn' };
  };
  await runtime.prompt(a, 'Synthetic attachment request');
  assert.equal(approvals.length, 6);
  assert.equal(runtime.threads.get(a).output.sends, 2);
  assert.equal(metrics.find(item => item.itemId === 'attachments_send').kind, 'hub');
  assert.equal(metrics.find(item => item.itemId === 'direct-send').kind, 'hub');
  assert.equal(metrics.find(item => item.itemId === 'other-route').kind, 'other');
  assert.equal(metrics.find(item => item.itemId === 'generic').kind, 'other');
});
