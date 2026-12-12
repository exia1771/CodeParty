import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { msg } from '../../common/locale.mjs';
import { assistant, fakeSdk, result, streamEvent, system, toolResult, unreadable } from './fake-sdk.mjs';

const tick = () => new Promise(resolve => setImmediate(resolve));

async function runtimeWith(sdkOptions = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'claude-live-'));
  const sdk = fakeSdk(sdkOptions);
  const runtime = new NativeRuntime({ home: path.join(root, 'home'), workspace: path.join(root, 'ws'), token: 'hub-secret-token',
    hubUrl: 'http://127.0.0.1:5617/', log: () => {}, sdk });
  await runtime.start();
  return { runtime, sdk };
}

const collect = (runtime, event) => { const items = []; runtime.on(event, value => items.push(value)); return items; };
const live = work => work.filter(item => item.type === 'live').map(item => item.event);
const done = q => result({ user_message_uuids: [q.inputs.at(-1).uuid] });

/** One generation of a thinking block, a reply and a Bash call, streamed and then delivered complete. */
function streamTurn(q, { thinking = 'plan a', hideThinking = false } = {}) {
  q.emit(streamEvent({ type: 'message_start', message: { id: 'm1' } }));
  q.emit(streamEvent({ type: 'content_block_start', index: 0, content_block: { type: 'thinking', thinking: '' } }));
  const delta = { type: 'thinking_delta' };
  if (hideThinking) unreadable(delta, 'thinking'); else delta.thinking = thinking;
  q.emit(streamEvent({ type: 'content_block_delta', index: 0, delta }));
  q.emit(streamEvent({ type: 'content_block_stop', index: 0 }));
  q.emit(streamEvent({ type: 'content_block_start', index: 1, content_block: { type: 'text', text: '' } }));
  q.emit(streamEvent({ type: 'content_block_delta', index: 1, delta: unreadable({ type: 'text_delta' }, 'text') }));
  q.emit(streamEvent({ type: 'content_block_stop', index: 1 }));
  q.emit(streamEvent({ type: 'content_block_start', index: 2, content_block: { type: 'tool_use', id: 'b1', name: 'Bash', input: {} } }));
  q.emit(streamEvent({ type: 'content_block_delta', index: 2, delta: unreadable({ type: 'input_json_delta' }, 'partial_json') }));
  q.emit(streamEvent({ type: 'content_block_stop', index: 2 }));
  q.emit(assistant([{ type: 'tool_use', id: 'b1', name: 'Bash', input: { command: 'npm test' } }], { id: 'm1' }));
  q.emit({ type: 'tool_progress', tool_use_id: 'b1', tool_name: 'Bash', parent_tool_use_id: null, elapsed_time_seconds: 1, heartbeat: true, uuid: 'p0', session_id: 's' });
  q.emit({ type: 'tool_progress', tool_use_id: 'b1', tool_name: 'Bash', parent_tool_use_id: null, elapsed_time_seconds: 2, uuid: 'p1', session_id: 's' });
  // A subagent's stream never becomes the route's own activity.
  q.emit(streamEvent({ type: 'message_start', message: { id: 'sub' } }, { parent: 'agent-x' }));
  q.emit(toolResult('b1'));
  q.emit(done(q));
}

test('live activity: thinking text only while shown, replies and tool arguments as metadata, tools linked to work items', async () => {
  const { runtime, sdk } = await runtimeWith({ onInput: async q => streamTurn(q) });
  runtime.configureLiveActivity({ enabled: true, showThoughts: () => true });
  const work = collect(runtime, 'work');
  const id = await runtime.open();
  assert.equal(sdk.queries[1].options.includePartialMessages, true);
  assert.equal((await runtime.prompt(id, 'go')).status, 'completed');
  const turnId = work[0].turnId;
  const base = { version: 1, execution_id: turnId };
  assert.deepEqual(live(work), [
    { ...base, sequence: 1, type: 'start', activity_id: 'm1:0', kind: 'thought', title: msg('模型思考', 'Model thinking'), system_label: 'thought' },
    { ...base, sequence: 2, type: 'update', activity_id: 'm1:0', text: 'plan a' },
    { ...base, sequence: 3, type: 'complete', activity_id: 'm1:0', status: 'completed', text: 'plan a' },
    { ...base, sequence: 4, type: 'start', activity_id: 'm1:1', kind: 'reply', title: msg('生成回复', 'Generating reply'), system_label: 'reply' },
    { ...base, sequence: 5, type: 'update', activity_id: 'm1:1' },
    { ...base, sequence: 6, type: 'complete', activity_id: 'm1:1', status: 'completed' },
    { ...base, sequence: 7, type: 'start', activity_id: 'prepare:b1', kind: 'tool_preparation', title: msg('生成工具调用 · Bash', 'Preparing tool call · Bash'), system_label: 'tool_preparation', system_detail: 'Bash' },
    { ...base, sequence: 8, type: 'update', activity_id: 'prepare:b1' },
    { ...base, sequence: 9, type: 'complete', activity_id: 'prepare:b1', status: 'completed' },
    { ...base, sequence: 10, type: 'start', activity_id: 'b1', kind: 'command', work_item_id: 'b1' },
    { ...base, sequence: 11, type: 'pulse', activity_id: 'b1' },
    { ...base, sequence: 12, type: 'complete', activity_id: 'b1', status: 'completed' },
    { ...base, sequence: 13, type: 'end', status: 'completed' },
  ]);
  // The linked activity follows the work item it refines.
  const started = work.findIndex(item => item.type === 'item' && item.item.id === 'b1');
  const linked = work.findIndex(item => item.type === 'live' && item.event.activity_id === 'b1');
  assert.ok(started >= 0 && started < linked);
  assert.ok(work.every(item => item.turnId === turnId));
});

test('live activity: hidden thoughts are never read, disabled runtimes emit nothing, disabling seals the running turn', async () => {
  const hidden = await runtimeWith({ onInput: async q => streamTurn(q, { hideThinking: true }) });
  hidden.runtime.configureLiveActivity({ enabled: true, showThoughts: () => false });
  const hiddenWork = collect(hidden.runtime, 'work');
  await hidden.runtime.prompt(await hidden.runtime.open(), 'go');
  const thought = live(hiddenWork).filter(event => event.activity_id === 'm1:0');
  assert.deepEqual(thought.map(event => [event.type, event.text]), [['start', undefined], ['update', undefined], ['complete', undefined]]);

  const off = await runtimeWith({ onInput: async q => streamTurn(q) });
  const offWork = collect(off.runtime, 'work');
  await off.runtime.prompt(await off.runtime.open(), 'go');
  assert.deepEqual(live(offWork), []);
  assert.ok(offWork.some(item => item.type === 'item'), 'the work panel itself still runs');

  let release;
  const sealed = await runtimeWith({ onInput: async q => {
    q.emit(streamEvent({ type: 'message_start', message: { id: 'm1' } }));
    q.emit(streamEvent({ type: 'content_block_start', index: 0, content_block: { type: 'text', text: '' } }));
    await new Promise(resolve => { release = resolve; });
    q.emit(streamEvent({ type: 'content_block_delta', index: 0, delta: { type: 'text_delta' } }));
    q.emit(done(q));
  } });
  sealed.runtime.configureLiveActivity({ enabled: true });
  const sealedWork = collect(sealed.runtime, 'work');
  const pending = sealed.runtime.prompt(await sealed.runtime.open(), 'go');
  while (!release) await tick();
  await tick();
  sealed.runtime.configureLiveActivity({ enabled: false });
  sealed.runtime.configureLiveActivity({ enabled: true });
  release();
  await pending;
  assert.deepEqual(live(sealedWork).map(event => event.type), ['start'], 're-enabling never revives the sealed turn');
});

test('background tasks: subagents and background commands, their activity, notifications after the turn', async () => {
  const { runtime, sdk } = await runtimeWith({ onInput: async q => {
    q.emit(assistant([{ type: 'tool_use', id: 'agent1', name: 'Agent', input: { description: 'Scan docs', prompt: 'Look at docs\nthen report' } }], { id: 'm1' }));
    q.emit(system('task_started', { task_id: 't1', tool_use_id: 'agent1', description: 'Scan docs', task_type: 'local_agent', subagent_type: 'Explore',
      prompt: 'Look at docs\nthen report' }));
    q.emit(assistant([{ type: 'tool_use', id: 'h1', name: 'Read', input: { file_path: '/ws/a.md' } }], { id: 'sub1', parent: 'agent1',
      usage: { input_tokens: 1000, output_tokens: 1000 } }));
    q.emit(assistant([{ type: 'tool_use', id: 'h1', name: 'Read', input: { file_path: '/ws/a.md' } }], { id: 'sub1', parent: 'agent1' }));
    q.emit(assistant([{ type: 'tool_use', id: 'h2', name: 'Edit', input: { file_path: '/ws/b.md', old_string: 'a', new_string: 'b' } }], { id: 'sub2', parent: 'agent1' }));
    q.emit(assistant([{ type: 'tool_use', id: 'h3', name: 'Read', input: {} }], { id: 'sub3', parent: 'agent1' }));
    q.emit(assistant([{ type: 'tool_use', id: 'h4', name: 'Read', input: { file_path: '/ws/c.md' } }], { id: 'sub4', parent: 'missing' }));
    q.emit(toolResult('agent1'));
    q.emit(assistant([{ type: 'tool_use', id: 'bg1', name: 'Bash', input: { command: 'npm test', run_in_background: true } }], { id: 'm2',
      usage: { input_tokens: 10, output_tokens: 5 } }));
    // As 2.1.319 really orders it: the task set changes before task_started arrives.
    q.emit(system('background_tasks_changed', { tasks: [{ task_id: 't2', task_type: 'local_bash', description: 'npm test' }] }));
    q.emit(system('task_started', { task_id: 't2', tool_use_id: 'bg1', description: 'npm test', task_type: 'local_bash', is_backgrounded: true }));
    q.emit(system('task_started', { task_id: 'amb', description: 'internal', task_type: 'local_agent', ambient: true }));
    // A long foreground command is a task in Claude Code too: not background work, until it is backgrounded.
    q.emit(assistant([{ type: 'tool_use', id: 'fg1', name: 'Bash', input: { command: 'sleep 5' } }], { id: 'm3' }));
    q.emit(system('task_started', { task_id: 'fg', tool_use_id: 'fg1', description: 'Pause', task_type: 'local_bash', is_backgrounded: false }));
    q.emit(system('task_notification', { task_id: 'fg', tool_use_id: 'fg1', status: 'completed', output_file: '/x', summary: 'done' }));
    q.emit(toolResult('fg1'));
    q.emit(assistant([{ type: 'tool_use', id: 'fg2', name: 'Bash', input: { command: 'npm run build' } }], { id: 'm4' }));
    q.emit(system('task_started', { task_id: 'moved', tool_use_id: 'fg2', description: 'Build', task_type: 'local_bash', is_backgrounded: false }));
    q.emit(system('task_updated', { task_id: 'moved', patch: { is_backgrounded: true } }));
    q.emit(toolResult('fg2'));
    q.emit(toolResult('bg1'));
    q.emit(done(q));
  } });
  const background = collect(runtime, 'background');
  const nativeTurns = collect(runtime, 'native-turn-started');
  const usage = collect(runtime, 'usage');
  const id = await runtime.open();
  await runtime.prompt(id, 'go');
  assert.equal(usage[0].tokenUsage.total.totalTokens, 15, 'subagent usage is not the route thread usage');
  const q = sdk.queries[1];
  q.emit(system('task_progress', { task_id: 't1', description: 'Scan docs', usage: { total_tokens: 1, tool_uses: 1, duration_ms: 5 } }));
  q.emit(system('task_notification', { task_id: 't1', status: 'completed', output_file: '/private/out', summary: 'Found 3 files',
    usage: { total_tokens: 1, tool_uses: 1, duration_ms: 1200 } }));
  q.emit(system('task_updated', { task_id: 't2', patch: { status: 'killed' } }));
  q.emit(system('task_notification', { task_id: 'unknown', status: 'completed', output_file: '/x', summary: 'x' }));
  await tick();
  assert.deepEqual(background.filter(event => event.turnId).map(event => [event.id, event.turnId]),
    ['t1', 't2', 'moved'].map(id => [id, nativeTurns[0].turnId]));
  assert.ok(background.filter(event => event.task.operation).every(event => Number.isFinite(Date.parse(event.task.operation.at))));
  assert.deepEqual(background.map(({ threadId, id: taskId, task: { operation, ...task } }) => [threadId === id, taskId, operation
    ? { ...task, operation: { id: operation.id, tool: operation.tool, ...(operation.files ? { files: operation.files } : {}) } } : task]), [
    [true, 't1', { kind: 'subagent', status: 'running', reopen: true, title: 'Scan docs', detail: 'Look at docs\nthen report', agentLabel: 'Explore' }],
    [true, 't1', { operation: { id: 'h1', tool: 'Read', files: [{ path: '/ws/a.md', kind: 'read' }] }, latestActivity: 'read /ws/a.md' }],
    [true, 't1', { operation: { id: 'h2', tool: 'Edit', files: [{ path: '/ws/b.md', kind: 'modified' }] }, latestActivity: 'edit /ws/b.md' }],
    [true, 't1', { operation: { id: 'h3', tool: 'Read' }, latestActivity: 'read' }],
    [true, 't2', { kind: 'command', status: 'running', reopen: true, title: 'npm test' }],
    [true, 't2', { kind: 'command', status: 'running', reopen: true, title: 'npm test', detail: 'npm test' }],
    [true, 'moved', { kind: 'command', status: 'running', reopen: true, title: 'Build', detail: 'npm run build' }],
    [true, 't1', { status: 'completed', result: 'Found 3 files', durationMs: 1200 }],
    [true, 't2', { status: 'cancelled', result: msg('原生端报告停止；Hub 未确认用户停止（native_stop_unconfirmed）。', 'Native runtime reported stop; user stop was not confirmed by Hub (native_stop_unconfirmed).') }],
  ]);
});

test('finished background commands use one read-only SDK tail for the exact run', async () => {
  const { runtime, sdk } = await runtimeWith();
  runtime.configureBackgroundTaskResults(true);
  const id = await runtime.open();
  const q = sdk.queries[1];
  const background = collect(runtime, 'background');
  const calls = [];
  let release;
  q.getTaskOutput = taskId => {
    calls.push(taskId);
    return new Promise(resolve => { release = resolve; });
  };
  const task = (subtype, fields = {}) => system(subtype, { session_id: id, task_id: 'build', run_id: 'run-1', ...fields });
  const done = fields => unreadable(task('task_notification', { status: 'completed', summary: 'Native summary', ...fields }), 'output_file');
  q.emit(task('task_started', { task_type: 'local_bash', is_backgrounded: true }));
  q.emit(done({ task_id: 'foreign' }));
  q.emit(done({ run_id: 'older-run' }));
  q.emit(task('task_updated', { patch: { status: 'completed' } }));
  q.emit(done({ usage: { duration_ms: 487 } }));
  await tick();
  assert.deepEqual(calls, ['build']);
  assert.deepEqual(background.map(entry => entry.task.status), ['running'], 'briefly hold terminal until the bound receipt can include the result');
  release({ output: 'Synthetic build tail\n', total_bytes: 9000, truncated: true });
  await tick();
  assert.deepEqual(background.at(-1).task, { status: 'completed', result: 'Synthetic build tail', resultTruncated: true, durationMs: 487 });
  q.emit(done({ run_id: undefined }));
  await tick();
  assert.deepEqual(calls, ['build']);
  assert.equal(background.at(-1).task.result, undefined, 'a later notification cannot overwrite a native tail with its summary');

  q.emit(task('task_started', { run_id: 'run-2', task_type: 'local_bash', is_backgrounded: true }));
  q.emit(done({ run_id: 'run-2' }));
  await tick();
  const releasePrevious = release;
  q.emit(task('task_started', { run_id: 'run-3', task_type: 'local_bash', is_backgrounded: true }));
  await tick();
  releasePrevious({ output: 'Synthetic older run', total_bytes: 19, truncated: false });
  await tick();
  assert.equal(background.at(-1).task.status, 'running', 'an ended run cannot publish its output after the native task reopens');
  assert.deepEqual(q.inputs, [], 'observing a result does not start a model turn');
  await runtime.stop();
});

test('background command SDK output failures and disabled reads keep the terminal summary', async () => {
  const { runtime, sdk } = await runtimeWith();
  runtime.configureBackgroundTaskResults(true);
  const id = await runtime.open();
  const q = sdk.queries[1];
  const background = collect(runtime, 'background');
  const calls = [];
  q.getTaskOutput = async taskId => { calls.push(taskId); throw new Error('Claude does not expose a readable tail'); };
  for (const taskId of ['with-read', 'disabled']) {
    const common = { session_id: id, task_id: taskId, run_id: 'run-1' };
    q.emit(system('task_started', { ...common, task_type: 'local_bash', is_backgrounded: true }));
    q.emit(system('task_notification', { ...common, status: 'failed', summary: 'Native failure' }));
    await tick();
    assert.deepEqual(background.at(-1).task, { status: 'failed', result: 'Native failure' });
    runtime.configureBackgroundTaskResults(false);
  }
  assert.deepEqual(calls, ['with-read']);
  await runtime.stop();
});

test('a turn Claude starts itself neither ends ours nor runs tools; a crash leaves running tasks unknown', async () => {
  let script = null;
  const { runtime, sdk } = await runtimeWith({ onInput: async q => script(q) });
  const id = await runtime.open();
  const completed = collect(runtime, 'native-turn-completed');
  const background = collect(runtime, 'background');
  script = q => {
    q.emit(system('task_started', { task_id: 't1', description: 'Watch build', task_type: 'local_bash', is_backgrounded: true }));
    q.emit(done(q));
  };
  await runtime.prompt(id, 'start');
  const q = sdk.queries[1];
  // Claude's own notification turn: no events, tools denied without an interrupt.
  q.emit(assistant([{ type: 'tool_use', id: 'self1', name: 'Bash', input: { command: 'cat out' } }], { id: 'self' }));
  const denied = await q.options.canUseTool('Bash', { command: 'cat out' }, { toolUseID: 'self1' });
  assert.deepEqual([denied.behavior, denied.interrupt], ['deny', undefined]);
  q.emit(result({ origin: { kind: 'task-notification' } }));
  await tick();
  assert.equal(completed.length, 1);

  // Our input queued behind another self-started turn: that turn's result does not end ours.
  let finish;
  script = q2 => {
    q2.emit(result({ user_message_uuids: ['someone-else'] }));
    finish = () => q2.emit(done(q2));
  };
  let settled = false;
  const pending = runtime.prompt(id, 'next').then(value => { settled = true; return value; });
  while (!finish) await tick();
  await tick();
  assert.equal(settled, false);
  finish();
  assert.equal((await pending).status, 'completed');

  // A helper's approval names the helper; the route turn owns it.
  const approvals = collect(runtime, 'approval');
  script = async q3 => {
    const answer = q3.options.canUseTool('Bash', { command: 'ls' }, { toolUseID: 'h-1', agentID: 'agent-7' });
    await tick();
    approvals[0].respond('accept');
    assert.equal((await answer).behavior, 'allow');
    q3.emit(done(q3));
  };
  await runtime.prompt(id, 'helper');
  assert.equal(approvals[0].helperThreadId, 'agent-7');

  // A resumed task keeps its id under a new run id: running again; a late frame of the old run is not.
  q.emit(system('task_notification', { task_id: 't1', status: 'completed', output_file: '/x', summary: 'ok' }));
  q.emit(system('task_started', { task_id: 't1', run_id: 'run-2', description: 'Watch build', task_type: 'local_bash', is_backgrounded: true }));
  await tick();
  assert.deepEqual(background.slice(-2).map(event => event.task.status), ['completed', 'running']);
  q.crash();
  await tick();
  assert.deepEqual(background.at(-1), { threadId: id, id: 't1', task: { status: 'unknown',
    result: msg('接收端确认原生进程已退出（process_exited）；后台结果未知。', 'Receiver observed native process exit (process_exited); background result is unknown.') } });
});
