import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { once } from 'node:events';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { FakeMinimaxPeer } from './fake-peer.mjs';

const entries = { receiver_work: true, receiver_background_tasks: true };

async function fixture(t, onPrompt) {
  const home = await mkdtemp(path.join(os.tmpdir(), 'mcode-bg-'));
  const peer = new FakeMinimaxPeer({ onPrompt });
  const runtime = new NativeRuntime({ home, workspace: home, peer, backgroundPollMs: 20 });
  const events = [];
  runtime.on('background', data => events.push(data));
  t.after(async () => {
    await runtime.stop();
    await rm(home, { recursive: true, force: true });
  });
  runtime.setEntries(entries);
  await runtime.start();
  const session = await runtime.open();
  return { home, runtime, session, peer, events };
}

function receipt(peer, sessionId, name, toolCallId, details, { input, text } = {}) {
  peer.sendUpdate(sessionId, { sessionUpdate: 'tool_call', toolCallId, name, rawInput: input });
  peer.sendUpdate(sessionId, { sessionUpdate: 'tool_call_update', toolCallId, status: 'completed',
    rawOutput: { details, content: [{ type: 'text', text }] } });
}

test('only negotiated, structured MiniMax launch receipts create jobs, including auto-promotion', async t => {
  const { runtime, session, events } = await fixture(t, async (peer, { sessionId }) => {
    receipt(peer, sessionId, 'bash', 'fg', { status: 'succeeded', task_id: 'bg_foreground' });
    receipt(peer, sessionId, 'read', 'file', { status: 'started', task_id: 'bg_file' });
    receipt(peer, sessionId, 'bash', 'fake', {}, { text: '<bash_background task_id="bg_fake">' });
    receipt(peer, sessionId, 'task_query', 'history', { tasks: [{ task_id: 'bg_old', status: 'succeeded' }] });
    receipt(peer, sessionId, 'bash', 'cmd', { status: 'auto_promoted', task_id: 'bg_command' },
      { input: { command: 'echo test' } });
    receipt(peer, sessionId, 'task_output', 'output', {
      status: 'succeeded', task_id: 'bg_command', execution: { exitCode: 0 }, truncated: true,
    }, { text: '<task_output status="succeeded">\n<task_output_cursor next_offset="9" />\n<bash_status>Command exited with code 0</bash_status>\nfixture\n</task_output>' });
    return { stopReason: 'end_turn' };
  });
  for (const disabled of [{ receiver_work: true }, { receiver_background_tasks: true }]) {
    runtime.setEntries(disabled);
    await runtime.prompt(session, 'fixture');
    assert.equal(events.length, 0);
  }
  runtime.setEntries(entries);
  await runtime.prompt(session, 'fixture');
  assert.deepEqual(events.map(e => [e.id, e.task.status]), [['bg_command', 'running'], ['bg_command', 'completed']]);
  assert.equal(events[0].task.detail, 'echo test');
  assert.equal(events[1].task.result, 'fixture');
  assert.equal(events[1].task.exitCode, 0);
  assert.equal(events[1].task.resultTruncated, true);
});

test('stop, loss and foreground completion keep native identities and ignore unrelated results', async t => {
  const { runtime, session, events } = await fixture(t, async (peer, { sessionId }) => {
    receipt(peer, sessionId, 'task', 'agent', { status: 'started', task_id: 'bg_child', agent_name: 'worker' });
    receipt(peer, sessionId, 'task_stop', 'cancel', { status: 'canceled', task_id: 'bg_child' });
    receipt(peer, sessionId, 'bash', 'command', { status: 'started', task_id: 'bg_shell' });
    receipt(peer, sessionId, 'task_query', 'check', { tasks: [
      { status: 'lost', task_id: 'bg_shell' }, { status: 'failed', task_id: 'bg_other' },
    ] });
    receipt(peer, sessionId, 'task', 'sync', { status: 'succeeded', task_id: 'bg_sync', final_text: 'Verified' },
      { input: { prompt: 'private fixture input', agent_name: 'verifier' } });
    return { stopReason: 'end_turn' };
  });
  await runtime.prompt(session, 'fixture');
  assert.deepEqual(events.filter(e => e.task.create === false).map(e => [e.id, e.task.status]), [
    ['bg_child', 'cancelled'], ['bg_shell', 'unknown'], ['bg_sync', 'completed'],
  ]);
  assert.equal(events.at(-1).task.result, 'Verified');
  assert.ok(events.every(e => e.threadId === session && e.turnId === events[0].turnId && !e.afterTurn));
  assert.doesNotMatch(JSON.stringify(events), /private fixture input|bg_other/);
});

test('live foreground helper discovery requires the parent, call and current turn, and stops on session close', async t => {
  const hold = Promise.withResolvers();
  const { home, runtime, session, events } = await fixture(t, async (peer, { sessionId }, cancelled) => {
    peer.sendUpdate(sessionId, { sessionUpdate: 'tool_call', toolCallId: 'child-call', name: 'task' });
    peer.sendUpdate(sessionId, { sessionUpdate: 'tool_call_update', toolCallId: 'child-call', status: 'in_progress',
      rawInput: { agent_name: 'explore', description: 'Inspect sample' } });
    return Promise.race([hold.promise, cancelled]);
  });
  const dir = path.join(home, 'v2', 'sqlite');
  await mkdir(dir, { recursive: true });
  const db = new DatabaseSync(path.join(dir, 'runtime-state.sqlite'));
  db.exec(`CREATE TABLE local_runtime_background_tasks (
    task_id TEXT, owner_session_id TEXT, kind TEXT, status TEXT, created_at_ms INTEGER,
    ended_at_ms INTEGER, record_json TEXT, is_deleted INTEGER DEFAULT 0)`);
  const launch = db.prepare(`INSERT INTO local_runtime_background_tasks
    VALUES (?, ?, 'subagent', 'running', ?, NULL, ?, 0)`);
  const started = once(runtime, 'background', { signal: AbortSignal.timeout(3000) });
  const prompt = runtime.prompt(session, 'fixture');
  const call = JSON.stringify({ toolCallId: 'child-call' });
  launch.run('bg_correct', session, Date.now(), call);
  launch.run('bg_stale', session, 1, call);
  launch.run('bg_foreign', 'other', Date.now() + 1, call);
  launch.run('bg_unrelated', session, Date.now() + 2, JSON.stringify({ toolCallId: 'different-call' }));
  db.close();
  // The runtime's poll timer is unref'd so it never keeps the Receiver alive.
  const timeout = setTimeout(() => hold.resolve({ stopReason: 'cancelled' }), 4000);
  t.after(() => clearTimeout(timeout));
  const [event] = await started;
  assert.equal(event.id, 'bg_correct');
  assert.equal(event.task.agentLabel, 'explore');
  await runtime.close(session);
  hold.resolve({ stopReason: 'end_turn' });
  await prompt;
  assert.deepEqual(events.map(e => e.task.status), ['running', 'unknown']);
});
