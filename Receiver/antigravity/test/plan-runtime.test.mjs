import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { AcpPeer } from '../src/native/peer.mjs';
import { WorkLog } from '../../common/work-log.mjs';
import { FakeAcpPeer } from './fake-peer.mjs';

async function fixture(t) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-plan-runtime-'));
  const peer = new FakeAcpPeer();
  const runtime = new NativeRuntime({ home: dir, workspace: dir, peer, token: 'SYNTHETIC_SECRET' });
  t.after(async () => { await runtime.stop(); await rm(dir, { recursive: true, force: true }); });
  await runtime.start();
  const id = await runtime.open();
  const task = path.join(dir, '.gemini', 'antigravity-cli', 'brain', id, 'task.md');
  const plans = [];
  runtime.on('work', e => { if (e.type === 'plan') plans.push(e); });
  return { dir, peer, runtime, id, task, plans };
}

function save(peer, id, task, callId, text) {
  peer.sendUpdate(id, { sessionUpdate: 'tool_call', toolCallId: callId, kind: 'edit', status: 'in_progress',
    rawInput: { Path: task, Content: text } });
  peer.sendUpdate(id, { sessionUpdate: 'tool_call_update', toolCallId: callId, status: 'completed', rawOutput: {},
    content: [{ type: 'diff', path: task, newText: text }] });
}

test('saved artifact updates reach WorkLog before business tools and final status before turn completion', async t => {
  const { peer, runtime, id, task, plans } = await fixture(t);
  const work = new WorkLog({ unplannedActivity: true });
  work.reset('test-session');
  runtime.on('work', e => {
    if (e.type === 'plan') work.setPlan(e.plan, e.at);
    if (e.type === 'item') work.item(e.item.id, e.item, e.at);
  });
  let finalPlan;
  runtime.on('native-turn-completed', () => { finalPlan = work.snapshot().plan; });
  peer.onPrompt = async () => {
    save(peer, id, task, 'create', '- [/] Inspect\n- [ ] Verify');
    peer.sendUpdate(id, { sessionUpdate: 'tool_call', toolCallId: 'read', kind: 'read', title: 'Read fixture', status: 'completed' });
    save(peer, id, task, 'next', '- [x] Inspect\n- [/] Verify');
    peer.sendUpdate(id, { sessionUpdate: 'tool_call', toolCallId: 'cmd', kind: 'execute', status: 'completed',
      title: 'Run verification', rawInput: { CommandLine: 'npm test' } });
    save(peer, id, task, 'finish', '- [x] Inspect\n- [x] Verify');
    return { stopReason: 'end_turn' };
  };
  await runtime.prompt(id, 'Synthetic task');
  assert.equal(plans.length, 3);
  assert.deepEqual(finalPlan.map(e => e.status), ['completed', 'completed']);
  const steps = work.snapshot().steps;
  assert.ok(steps.find(s => s.plan_entry_id === '0').items.some(i => i.id === 'read'));
  assert.ok(steps.find(s => s.plan_entry_id === '1').items.some(i => i.command === 'npm test'));
});

test('preview, failed, cancelled, duplicate terminal and late events cannot advance the saved plan', async t => {
  const { peer, runtime, id, task, plans } = await fixture(t);
  peer.onPrompt = async () => {
    save(peer, id, task, 'create', '- [/] Keep');
    for (const status of ['failed', 'cancelled', 'completed']) {
      const callId = `candidate-${status}`;
      peer.sendUpdate(id, { sessionUpdate: 'tool_call', toolCallId: callId, kind: 'edit', status: 'in_progress',
        rawInput: { Path: task, Content: '- [x] Requested only' },
        content: [{ type: 'diff', path: task, newText: '- [x] Preview only' }] });
      assert.equal(plans.length, 1);
      peer.sendUpdate(id, { sessionUpdate: 'tool_call_update', toolCallId: callId, status,
        ...(status !== 'completed' ? { content: [{ type: 'diff', path: task, newText: '- [x] Failed' }] } : {}) });
    }
    peer.sendUpdate(id, { sessionUpdate: 'tool_call_update', toolCallId: 'create', status: 'completed',
      content: [{ type: 'diff', path: task, newText: '- [x] Duplicate terminal' }] });
    return { stopReason: 'end_turn' };
  };
  await runtime.prompt(id, 'Synthetic failure cases');
  peer.sendUpdate(id, { sessionUpdate: 'tool_call', toolCallId: 'late', kind: 'edit', status: 'completed',
    content: [{ type: 'diff', path: task, newText: '- [x] Late' }] });
  assert.equal(plans.length, 1);
  assert.equal(plans[0].plan[0].status, 'in_progress');
});

test('resumed sessions rebuild from full saved diff without a cached document and redact step text', async t => {
  const { peer, runtime, id, task, plans } = await fixture(t);
  await runtime.close(id, { keepNative: true });
  const resumed = await runtime.open({ savedThreadId: id });
  assert.equal(resumed, id);
  assert.equal(runtime.wasResumed(id), true);
  peer.onPrompt = async () => {
    peer.sendUpdate(id, { sessionUpdate: 'tool_call', toolCallId: 'edit-after-resume', kind: 'edit', status: 'completed',
      rawInput: { Path: task, Target: '[ ]', Replacement: '[x]' },
      content: [{ type: 'diff', path: task, oldText: '- [ ] SYNTHETIC_SECRET', newText: '- [x] SYNTHETIC_SECRET' }] });
    return { stopReason: 'end_turn' };
  };
  await runtime.prompt(id, 'Synthetic resumed task');
  assert.deepEqual(plans[0].plan, [{ text: '[REDACTED]', status: 'completed' }]);
});

test('real ACP response fences later work in the same stdout chunk without dropping usage', async t => {
  const { peer: fake, runtime, id, task, plans } = await fixture(t);
  const input = new PassThrough();
  const output = new PassThrough();
  runtime.peer = new AcpPeer(input, output);
  runtime._wirePeer();
  fake.removeAllListeners();
  fake.close();
  const notification = update => ({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: id, update } });
  const edit = (callId, text) => notification({ sessionUpdate: 'tool_call', toolCallId: callId,
    kind: 'edit', status: 'completed', content: [{ type: 'diff', path: task, newText: text }] });
  output.once('data', bytes => {
    const request = JSON.parse(bytes.toString());
    input.write([
      edit('saved-before-end', '- [/] Saved'),
      { jsonrpc: '2.0', id: request.id, result: { stopReason: 'end_turn' } },
      edit('late-after-end', '- [x] Late'),
      notification({ sessionUpdate: 'plan', entries: [{ content: 'Late native plan', status: 'completed' }] }),
      notification({ sessionUpdate: 'usage_update', used: 123, size: 1000 }),
    ].map(frame => JSON.stringify(frame) + '\n').join(''));
  });
  await runtime.prompt(id, 'Synthetic same-chunk boundary');
  assert.deepEqual(plans.map(e => e.plan), [[{ text: 'Saved', status: 'in_progress' }]]);
  assert.equal(runtime.threads.get(id).contextUsedTokens, 123);
});
