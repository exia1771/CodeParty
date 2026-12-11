import test from 'node:test';
import assert from 'node:assert/strict';
import { once } from 'node:events';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { currentLang } from '../../common/locale.mjs';
import { fakeSdk, result, system } from './fake-sdk.mjs';

const tick = () => new Promise(resolve => setImmediate(resolve));
async function fixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'claude-background-approval-'));
  const sdk = fakeSdk({ onInput: () => {} });
  const runtime = new NativeRuntime({ home: path.join(root, 'home'), workspace: path.join(root, 'workspace'),
    token: 'synthetic-test-token', hubUrl: 'http://127.0.0.1:5617/', log: () => {}, sdk });
  await runtime.start();
  const id = await runtime.open();
  const q = sdk.queries.at(-1);
  q.onInterrupt = () => q.emit(result({ is_error: true, subtype: 'error_during_execution' }));
  const approvals = [], states = [], tasks = [];
  runtime.on('approval', approval => approvals.push(approval));
  runtime.on('approval-state', state => states.push(state));
  runtime.on('background', state => tasks.push(state));
  t.after(async () => { await runtime.stop(); await rm(root, { recursive: true, force: true }); });
  return { runtime, id, q, approvals, states, tasks };
}
async function pending(f, options = {}) {
  const answer = f.q.options.canUseTool('Bash', { command: 'synthetic-build' },
    { toolUseID: `permission-${f.approvals.length}`, agentID: 'synthetic-helper', ...options });
  await tick();
  return { answer, approval: f.approvals.at(-1) };
}

test('a pending helper approval survives the parent result and can be answered in the live session', async t => {
  const f = await fixture(t);
  const main = f.runtime.prompt(f.id, 'synthetic task');
  const { answer, approval } = await pending(f);
  f.q.emit(result());
  assert.equal((await main).status, 'completed');
  assert.equal(approval.isCurrent(), true);
  assert.equal(approval.respond('accept'), true);
  assert.equal((await answer).behavior, 'allow');
  assert.equal(f.q.interrupts, 0);
  assert.deepEqual(f.states.map(state => [state.status, state.reason]), [['pending', 'approval_requested'], ['approved', 'approved']]);
  assert.equal(JSON.stringify(f.states).includes('synthetic-build'), false, 'diagnostics never contain command inputs');
});

test('a helper can request review after the main result without allowing unowned MCP writes', async t => {
  const f = await fixture(t);
  const main = f.runtime.prompt(f.id, 'synthetic task');
  f.q.emit(result());
  await main;
  f.q.emit(system('task_started', { task_id: 'fixed-task', agent_id: 'synthetic-helper', task_type: 'local_agent' }));
  await tick();
  const { answer, approval } = await pending(f);
  assert.ok(approval, 'the helper must reach approval instead of being denied at the turn gate');
  assert.equal(approval.helperThreadId, 'synthetic-helper');
  assert.equal(approval.activityTaskId, 'fixed-task');
  approval.respond('accept');
  assert.equal((await answer).behavior, 'allow');
  const publicWrite = await f.q.options.canUseTool('mcp__harnesshub__messages_send', {},
    { toolUseID: 'synthetic-public-write', agentID: 'synthetic-helper' });
  assert.equal(publicWrite.behavior, 'deny');
  assert.equal(publicWrite.interrupt, undefined);
  const localWrite = await f.q.options.canUseTool('mcp__harnesshub_local__attachments_send', {},
    { toolUseID: 'synthetic-local-write', agentID: 'synthetic-helper' });
  assert.equal(localWrite.behavior, 'deny');
  f.runtime.threads.get(f.id).extensionState = { names: ['synthetic_import'] };
  const selected = await f.q.options.canUseTool('mcp__synthetic_import__read', {},
    { toolUseID: 'synthetic-imported-tool', agentID: 'synthetic-helper', mcpServer: { name: 'synthetic_import' } });
  assert.equal(selected.behavior, 'allow');
  f.runtime.threads.get(f.id).extensionState = null;
});

test('stale approval and SDK abort deny only the request; explicit stop still interrupts the native query', async t => {
  const f = await fixture(t);
  const main = f.runtime.prompt(f.id, 'synthetic task');
  const { answer, approval } = await pending(f);
  approval.respond('cancel', { reason: 'operation_changed' });
  const denied = await answer;
  assert.equal(denied.behavior, 'deny');
  assert.equal(denied.interrupt, undefined);
  assert.equal(f.q.interrupts, 0);
  const signal = new AbortController();
  const aborted = await pending(f, { signal: signal.signal });
  signal.abort();
  assert.equal((await aborted.answer).interrupt, undefined);
  assert.equal(await f.runtime.cancel(f.id), 'interrupted');
  assert.equal((await main).status, 'interrupted');
  assert.equal(f.q.interrupts, 1);
});

test('helper approvals do not block main steering but main approvals still do', async t => {
  const f = await fixture(t);
  f.q.emit(system('init', { capabilities: ['msg_lifecycle_v1'], model: 'claude-opus-5-5' }));
  await tick();
  const main = f.runtime.prompt(f.id, 'synthetic task');
  const turn = f.runtime.threads.get(f.id).active;
  f.q.emit({ type: 'command_lifecycle', command_uuid: turn.id, state: 'started' });
  await tick();
  const helper = await pending(f);
  assert.equal(f.runtime.steerTarget(f.id), turn.id);
  const foreground = await pending(f, { agentID: undefined });
  assert.equal(f.runtime.steerTarget(f.id), null);
  foreground.approval.respond('accept'); helper.approval.respond('accept');
  await Promise.all([foreground.answer, helper.answer]);
  f.q.emit(result({ user_message_uuids: [turn.id] }));
  await main;
});

test('background stop diagnostics distinguish receiver denial, native report and process exit', async t => {
  const f = await fixture(t);
  const main = f.runtime.prompt(f.id, 'synthetic task');
  f.q.emit(system('task_started', { task_id: 'synthetic-helper', task_type: 'local_agent' }));
  const helper = await pending(f);
  helper.approval.respond('cancel', { reason: 'approval_timeout' });
  await helper.answer;
  f.q.emit(system('task_notification', { task_id: 'synthetic-helper', status: 'killed', summary: 'stopped by user' }));
  f.q.emit(system('task_started', { task_id: 'synthetic-native-task', task_type: 'local_agent' }));
  f.q.emit(system('task_notification', { task_id: 'synthetic-native-task', status: 'killed', summary: 'stopped by user' }));
  f.q.emit(system('task_started', { task_id: 'synthetic-running-task', task_type: 'local_agent' }));
  f.q.emit(result()); await main;
  await tick();
  const denied = f.tasks.find(state => state.id === 'synthetic-helper' && state.task.status === 'cancelled');
  assert.match(denied.task.result, /approval_timeout/);
  assert.match(denied.task.result, currentLang() === 'zh-CN' ? /是否导致停止未确认/ : /whether that caused termination is unconfirmed/i);
  assert.match(denied.task.result, currentLang() === 'zh-CN' ? /未经 Hub 验证/ : /unverified by Hub/i);
  const native = f.tasks.find(state => state.id === 'synthetic-native-task' && state.task.status === 'cancelled');
  assert.match(native.task.result, /native_stop_unconfirmed/);
  f.q.crash(); await tick();
  assert.match(f.tasks.at(-1).task.result, /process_exited/);
});

test('stale query callbacks and unknown reason strings cannot acquire authority or forge diagnostics', async t => {
  const f = await fixture(t);
  const main = f.runtime.prompt(f.id, 'synthetic task');
  const helper = await pending(f);
  helper.approval.respond('cancel', { reason: 'synthetic-private-reason' });
  assert.match((await helper.answer).message, /approval_cancelled/);
  assert.equal(JSON.stringify(f.states).includes('synthetic-private-reason'), false);
  f.q.emit(result()); await main;
  const thread = f.runtime.threads.get(f.id);
  const owner = thread.query;
  const beforeStale = f.states.length;
  thread.query = {};
  const rejected = await f.q.options.canUseTool('Bash', { command: 'synthetic-build' },
    { toolUseID: 'stale-owner', agentID: 'synthetic-helper' });
  thread.query = owner;
  assert.equal(rejected.behavior, 'deny');
  assert.equal(rejected.interrupt, undefined);
  assert.equal(f.approvals.length, 1);
  assert.equal(f.states.length, beforeStale, 'old process callbacks do not publish state into the replacement session');
});

test('approved/reopened helpers clear old denial attribution and killed patches get an unconfirmed stop reason', async t => {
  const f = await fixture(t);
  const main = f.runtime.prompt(f.id, 'synthetic task');
  f.q.emit(system('task_started', { task_id: 'synthetic-helper', task_type: 'local_agent', run_id: 'first' }));
  const first = await pending(f); first.approval.respond('decline', { reason: 'user_rejected' }); await first.answer;
  const second = await pending(f); second.approval.respond('accept'); await second.answer;
  f.q.emit(system('task_updated', { task_id: 'synthetic-helper', patch: { status: 'killed' } }));
  await tick();
  assert.match(f.tasks.at(-1).task.result, /native_stop_unconfirmed/);
  assert.doesNotMatch(f.tasks.at(-1).task.result, /user_rejected/);
  f.q.emit(system('task_started', { task_id: 'synthetic-helper', task_type: 'local_agent', run_id: 'second' }));
  await tick();
  assert.equal(f.runtime.threads.get(f.id).helperApprovalReasons.has('synthetic-helper'), false);
  const preAborted = new AbortController(); preAborted.abort();
  const expired = await f.q.options.canUseTool('Bash', { command: 'synthetic-build' },
    { agentID: 'synthetic-helper', signal: preAborted.signal });
  assert.equal(expired.interrupt, undefined);
  assert.equal(f.states.at(-1).reason, 'native_request_aborted');
  f.q.emit(result()); await main;
});

test('a new-file validation completing after query replacement cannot attach diagnostics to the new owner', async t => {
  const f = await fixture(t);
  const main = f.runtime.prompt(f.id, 'synthetic task');
  const ready = once(f.runtime, 'approval');
  const answer = f.q.options.canUseTool('Write', { file_path: path.join(f.runtime.options.workspace, 'new-synthetic-file.txt'), content: 'synthetic' },
    { toolUseID: 'new-file-race', agentID: 'synthetic-helper' });
  const [approval] = await ready;
  assert.ok(approval?.review?.newFile);
  assert.equal(approval.respond('accept'), true);
  const thread = f.runtime.threads.get(f.id);
  const owner = thread.query;
  thread.query = {};
  const denied = await answer;
  assert.equal(denied.behavior, 'deny');
  assert.deepEqual(f.states.map(state => state.status), ['pending']);
  assert.equal(thread.helperApprovalReasons.size, 0);
  thread.query = owner;
  f.q.emit(result()); await main;
});

test('explicit stop and session close carry their own background reason instead of a fabricated native user claim', async t => {
  const f = await fixture(t);
  const main = f.runtime.prompt(f.id, 'synthetic task');
  f.q.emit(system('task_started', { task_id: 'synthetic-stopped-task', task_type: 'local_agent' }));
  await tick();
  await f.runtime.cancel(f.id); await main;
  f.q.emit(system('task_notification', { task_id: 'synthetic-stopped-task', status: 'stopped', summary: 'stopped' }));
  await tick();
  assert.match(f.tasks.at(-1).task.result, /user_stop/);
  const next = f.runtime.prompt(f.id, 'synthetic next task');
  f.q.emit(system('task_started', { task_id: 'synthetic-closed-task', task_type: 'local_agent' }));
  await tick();
  await f.runtime.close(f.id); await next;
  assert.match(f.tasks.at(-1).task.result, /session_closed/);
});
