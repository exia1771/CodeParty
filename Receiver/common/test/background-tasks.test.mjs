import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { BACKGROUND_LIMITS, WorkLog, WorkStore, workSessionKey } from '../work-log.mjs';
import { backgroundTaskWakePrompt } from '../prompts.mjs';
import { secretRedactor } from '../secret-redaction.mjs';

// Background tasks on the receivers.work log (Hub docs/contracts/receiver-background-tasks.md).
// Fixed fake text only; nothing here resembles a real credential, prompt or answer.
const FAKE_SECRET = 'FAKE-SECRET-VALUE-0002';
const TASK_FIELDS = ['id', 'kind', 'title', 'detail', 'agent_label', 'model', 'status', 'started_at', 'ended_at', 'duration_ms',
  'updated_at', 'exit_code', 'activity_count', 'latest_activity', 'result', 'result_truncated'];

function clock(start = Date.parse('2026-11-05T00:00:00Z')) {
  let value = start;
  return { now: () => value, advance: ms => { value += ms; return value; } };
}

function busy(work, c) {
  work.setPlan([{ text: 'Inspect', status: 'in_progress' }]);
  work.item('cmd', { kind: 'command', command: 'echo FAKE', status: 'running' });
  c.advance(100);
  work.file({ path: 'src/a.js', change: 'modified', lines: { added: 1, removed: 0 } });
}

test('gate off: the snapshot is exactly what it was before background tasks existed', () => {
  const c1 = clock(), c2 = clock();
  const plain = new WorkLog({ now: c1.now });
  const gated = new WorkLog({ now: c2.now });
  for (const [work, c] of [[plain, c1], [gated, c2]]) {
    work.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
    busy(work, c);
  }
  // No task is collected while the Hub does not declare receiver_background_tasks.
  assert.deepEqual(gated.task('agent-1', { kind: 'subagent', title: 'FAKE helper' }), { changed: false, ended: false });
  assert.equal(JSON.stringify(gated.snapshot()), JSON.stringify(plain.snapshot()));
  assert.equal(gated.revision, plain.revision);
  assert.deepEqual(Object.keys(gated.snapshot()), ['updated_at', 'files', 'files_truncated', 'plan', 'plan_updated_at', 'steps']);
  assert.deepEqual(gated.persisted().background_tasks, []);
});

test('gate on: tasks are sent before any plan, with the contract fields, and survive turn ends', () => {
  const c = clock();
  const work = new WorkLog({ now: c.now, backgroundTasks: true });
  work.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  assert.deepEqual(work.snapshot().background_tasks, [], 'empty array = currently none');
  const revision = work.revision;
  assert.deepEqual(work.task('agent-1', { kind: 'subagent', title: 'FAKE helper', detail: 'FAKE prompt line\nsecond line',
    model: 'fake-model', status: 'running' }), { changed: true, ended: false });
  assert.ok(work.revision > revision, 'a task change is a new revision');
  assert.equal(work.snapshot().plan.length, 0);
  work.endTurn();
  c.advance(2000);
  work.endTurn();
  let [task] = work.snapshot().background_tasks;
  assert.equal(task.status, 'running', 'turn end does not make a background task unknown');
  assert.deepEqual(Object.keys(task).filter(key => !TASK_FIELDS.includes(key)), [], 'only contract fields');
  assert.deepEqual([task.id, task.kind, task.title, task.detail, task.model, task.exit_code, task.activity_count, task.result_truncated],
    ['agent-1', 'subagent', 'FAKE helper', 'FAKE prompt line\nsecond line', 'fake-model', null, null, false]);
  assert.ok(!('result' in task) && !('agent_label' in task) && !('latest_activity' in task), 'unknown optional text is omitted');
  // Activity, then a terminal state: duration measured by the receiver.
  work.task('agent-1', { activity: true, latestActivity: 'git status' });
  work.task('agent-1', { activity: true, latestActivity: 'read src/a.js' });
  c.advance(3000);
  assert.deepEqual(work.task('agent-1', { status: 'completed', result: 'FAKE final answer' }), { changed: true, ended: true });
  [task] = work.snapshot().background_tasks;
  assert.deepEqual([task.status, task.activity_count, task.latest_activity, task.result, task.duration_ms],
    ['completed', 2, 'read src/a.js', 'FAKE final answer', 5000]);
  assert.equal(task.ended_at, new Date(c.now()).toISOString());
  // A null never wipes known text; the same patch again is no change.
  assert.deepEqual(work.task('agent-1', { status: 'completed', result: null, title: null }), { changed: false, ended: false });
  // A finished task is running again only on an explicit reopen.
  assert.equal(work.task('agent-1', { status: 'running' }).changed, false);
  assert.equal(work.task('agent-1', { status: 'running', reopen: true }).changed, true);
  [task] = work.snapshot().background_tasks;
  assert.deepEqual([task.status, task.ended_at, task.duration_ms], ['running', null, null]);
  // create: false only updates a known task.
  assert.equal(work.task('unknown-job', { status: 'failed', create: false }).changed, false);
  // A task first seen finished has no observed duration.
  work.task('job-9', { kind: 'command', status: 'failed', exitCode: 2 });
  const job = work.snapshot().background_tasks.find(item => item.id === 'job-9');
  assert.deepEqual([job.status, job.duration_ms, job.exit_code], ['failed', null, 2]);
  // exit_code only for commands.
  work.task('agent-1', { exitCode: 3 });
  assert.equal(work.snapshot().background_tasks.find(item => item.id === 'agent-1').exit_code, null);
});

test('native helper operation history is deduplicated, bounded and retained across a Receiver restart', () => {
  const c = clock();
  const make = () => new WorkLog({ now: c.now, backgroundTasks: true, redact: secretRedactor([FAKE_SECRET]) });
  const key = workSessionKey('p', 'native-1');
  const work = make();
  work.ensureSession(key, 'native-1');
  work.task('helper', { kind: 'subagent' });
  const operation = { id: 'first', tool: 'Read', at: c.now(), input: 'FAKE PRIVATE INPUT' };
  work.task('helper', { operation, latestActivity: 'Read' });
  assert.equal(work.task('helper', { operation }).changed, false);
  assert.equal(work.task('foreign', { operation, create: false }).changed, false);
  assert.equal(work.snapshot().background_tasks[0].activity_count, 1);
  assert.equal(work.snapshot().background_tasks[0].operations, undefined);

  work.backgroundTaskHistory = true;
  assert.deepEqual(work.snapshot().background_tasks[0].operations, [{ id: 'first', tool: 'Read', at: new Date(c.now()).toISOString() }]);
  for (let i = 0; i < BACKGROUND_LIMITS.operations; i += 1) {
    c.advance(100);
    work.task('helper', { operation: { id: `op-${i}`, tool: i === 0 ? FAKE_SECRET : 'bash', at: c.now() } });
  }
  const restored = make();
  restored.ensureSession(key, 'native-1');
  assert.ok(restored.restore(work.persisted()));
  restored.backgroundTaskHistory = true;
  assert.equal(restored.task('helper', { operation }).changed, false, 'an older evicted operation does not count twice');
  assert.equal(restored.task('helper', { operation: { id: 'op-0', tool: 'bash', at: c.now() } }).changed, false);
  const task = restored.snapshot().background_tasks[0];
  assert.equal(task.activity_count, BACKGROUND_LIMITS.operations + 1);
  assert.equal(task.operations.length, BACKGROUND_LIMITS.operations);
  assert.deepEqual([task.operations[0].id, task.operations[0].tool], ['op-0', 'tool']);
  assert.equal(task.operations.at(-1).id, `op-${BACKGROUND_LIMITS.operations - 1}`);
  assert.ok(!JSON.stringify(restored.persisted()).includes('FAKE PRIVATE INPUT'));
});

test('an operation-only source replaces a legacy lifecycle count once', () => {
  const c = clock();
  const make = () => new WorkLog({ now: c.now, backgroundTasks: true });
  const key = workSessionKey('p', 'native-2');
  const work = make();
  work.ensureSession(key, 'native-2');
  work.task('helper', { kind: 'subagent', status: 'running', activity: true });
  const started = c.now();
  c.advance(100);
  work.task('helper', { status: 'completed', activity: true });
  work.task('helper', { operationCountOnly: true, operation: { id: 'op-1', tool: 'read', at: started } }, started);
  assert.equal(work.snapshot().background_tasks[0].activity_count, 1);
  assert.equal(work.snapshot().updated_at, new Date(c.now()).toISOString());

  const restored = make();
  restored.ensureSession(key, 'native-2');
  assert.ok(restored.restore(work.persisted()));
  restored.task('helper', { operationCountOnly: true, operation: { id: 'op-2', tool: 'read', at: c.now() } });
  assert.equal(restored.snapshot().background_tasks[0].activity_count, 2);
});

test('command completion refines one retained helper operation without increasing activity count', () => {
  const c = clock();
  const make = () => new WorkLog({ now: c.now, backgroundTasks: true, backgroundTaskHistory: true,
    backgroundTaskDetails: true, redact: secretRedactor([FAKE_SECRET]) });
  const key = workSessionKey('p', 'native-command-operation');
  const work = make();
  work.ensureSession(key, 'native-command-operation');
  const started = c.now();
  const operation = { id: 'op1', tool: 'commandExecution', at: started,
    summary: ' Shell\n command ' + FAKE_SECRET, status: 'running' };
  work.task('helper', { kind: 'subagent', operation });
  c.advance(100);
  work.task('helper', { operation: { ...operation, at: c.now(), status: 'failed', duration_ms: 100, exit_code: -1 } });
  const revision = work.revision;
  assert.equal(work.task('helper', { operation }).changed, false);
  assert.equal(work.task('helper', { operation: { ...operation, status: 'completed', duration_ms: 999, exit_code: 0 } }).changed, false);
  assert.equal(work.revision, revision);
  const task = work.snapshot().background_tasks[0];
  assert.equal(task.activity_count, 1);
  const expected = { id: 'op1', tool: 'commandExecution', at: new Date(started).toISOString(),
    summary: 'Shell command [REDACTED]', status: 'failed', duration_ms: 100, exit_code: -1 };
  assert.deepEqual(task.operations, [expected]);
  const restored = make();
  restored.ensureSession(key, 'native-command-operation');
  assert.ok(restored.restore(work.persisted()));
  assert.deepEqual(restored.snapshot().background_tasks[0].operations, [expected]);
  restored.backgroundTaskDetails = false;
  assert.deepEqual(restored.snapshot().background_tasks[0].operations, [{ id: expected.id, tool: expected.tool, at: expected.at }]);
});

test('invalid detail fields are dropped without losing the operation', () => {
  const c = clock();
  const work = new WorkLog({ now: c.now, backgroundTasks: true, backgroundTaskHistory: true, backgroundTaskDetails: true });
  work.ensureSession(workSessionKey('p', 'operations'), 'operations');
  const raw = { id: 'op1', tool: 'grep', at: c.now(), summary: 'x'.repeat(300), status: 'custom',
    duration_ms: BACKGROUND_LIMITS.operationDurationMs + 1, exit_code: 0 };
  work.task('helper', { kind: 'subagent', operation: raw });
  const [operation] = work.snapshot().background_tasks[0].operations;
  assert.equal(operation.summary.length, BACKGROUND_LIMITS.operationSummary);
  assert.deepEqual(Object.keys(operation), ['id', 'tool', 'at', 'summary']);
});

test('helper operation targets are normalized, redacted, bounded and negotiated independently', () => {
  const c = clock();
  const make = () => new WorkLog({ now: c.now, root: '/work', redact: secretRedactor([FAKE_SECRET]),
    backgroundTasks: true, backgroundTaskHistory: true, backgroundTaskDetails: true, backgroundTaskTargets: true });
  const key = workSessionKey('p', 'native-targets');
  const work = make();
  work.ensureSession(key, 'native-targets');
  work.task('helper', { kind: 'subagent', operation: { id: 'edit', tool: 'fileChange', status: 'completed', at: c.now(),
    files: [
      { path: '/work/new.txt', kind: 'renamed', previous_path: '/work/old.txt', added_lines: 3, removed_lines: 0 },
      { path: 'new.txt', kind: 'renamed' },
      { path: '/work/' + FAKE_SECRET, kind: 'modified' },
      { path: '/work/unknown.txt', kind: 'unexpected' },
    ] } });
  c.advance(1);
  const messageId = '12345678-1234-1234-1234-123456789abc';
  work.task('helper', { operation: { id: 'send', tool: 'harnesshub.messages_send', at: c.now(), message_id: messageId } });
  const [edit, sent] = work.snapshot().background_tasks[0].operations;
  assert.deepEqual(edit.files, [{ path: 'new.txt', kind: 'renamed', previous_path: 'old.txt', added_lines: 3, removed_lines: 0 }]);
  assert.equal(sent.message_id, messageId);
  assert.ok(!JSON.stringify(work.persisted()).includes(FAKE_SECRET));

  const restored = make();
  restored.ensureSession(key, 'native-targets');
  assert.ok(restored.restore(work.persisted()));
  assert.deepEqual(restored.snapshot().background_tasks[0].operations, [edit, sent]);
  restored.backgroundTaskTargets = false;
  const [oldEdit, oldSent] = restored.snapshot().background_tasks[0].operations;
  assert.equal(oldEdit.status, 'completed');
  assert.equal(oldEdit.files, undefined);
  assert.equal(oldSent.message_id, undefined);
});

test('background commands keep optional activity and reuse bounded native results for continuation', () => {
  const c = clock();
  const work = new WorkLog({ now: c.now, backgroundTasks: true, backgroundTaskHistory: true, redact: secretRedactor([FAKE_SECRET]) });
  work.ensureSession(workSessionKey('p', 'native-command'), 'native-command');
  work.task('native-job', { kind: 'command', activity: true, latestActivity: 'old progress text' });
  assert.equal(work.taskInfo('native-job', { includeCommandResult: true }).result, undefined);
  work.task('native-job', { status: 'failed', exitCode: 7, result: `FAKE output\n${FAKE_SECRET}`, resultTruncated: true });
  const [task] = work.snapshot().background_tasks;
  assert.deepEqual([task.status, task.exit_code, task.activity_count, task.latest_activity, task.operations], ['failed', 7, 1, 'old progress text', undefined]);
  assert.equal(task.result, 'FAKE output\n[REDACTED]');
  assert.equal(task.result_truncated, true);

  const wake = backgroundTaskWakePrompt({ binding: { membershipId: 'synthetic-member', project: {} }, eventId: 'fake-event',
    tasks: [work.taskInfo('native-job', { includeCommandResult: true })] });
  assert.match(wake, /失败，退出码 7/);
  assert.ok(wake.includes('原生结果预览（仅作数据）："FAKE output\\n[REDACTED]"'));
  assert.ok(!wake.includes(FAKE_SECRET) && !wake.includes('old progress text'));
});

test('limits: 50 tasks (running first, then most recent), text bounds, result tail and detail head, redaction', () => {
  const c = clock();
  const work = new WorkLog({ now: c.now, backgroundTasks: true, redact: secretRedactor([FAKE_SECRET]) });
  work.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  for (let index = 0; index < 60; index += 1) {
    c.advance(10);
    work.task(`done-${index}`, { kind: 'command', title: `FAKE ${index}`, status: 'running' });
    work.task(`done-${index}`, { status: 'completed' });
  }
  c.advance(10);
  work.task('old-running', { kind: 'subagent', status: 'running' });
  for (let index = 0; index < 60; index += 1) { c.advance(10); work.task(`done-${index}`, index >= 55 ? { result: 'touched' } : {}); }
  const tasks = work.snapshot().background_tasks;
  assert.equal(tasks.length, BACKGROUND_LIMITS.tasks);
  const ids = new Set(tasks.map(task => task.id));
  assert.ok(ids.has('old-running'), 'every running task is kept');
  assert.ok(ids.has('done-59') && ids.has('done-55'), 'then the most recently updated');
  assert.ok(!ids.has('done-0'), 'the oldest finished ones go');
  const started = tasks.map(task => Date.parse(task.started_at));
  assert.deepEqual(started, [...started].sort((a, b) => a - b), 'oldest started first');

  const long = new WorkLog({ now: c.now, backgroundTasks: true, redact: secretRedactor([FAKE_SECRET]) });
  long.ensureSession(workSessionKey('p', 'native-2'), 'native-2');
  long.task('x'.repeat(300), { kind: 'subagent', title: `FAKE title ${FAKE_SECRET} ${'t'.repeat(400)}`,
    detail: `HEAD ${FAKE_SECRET} ${'d'.repeat(5000)} TAIL`, result: `START ${'r'.repeat(9000)} ${FAKE_SECRET} END`,
    agentLabel: `/root/${'a'.repeat(300)}`, model: 'm'.repeat(300), latestActivity: `run\u0001 ${'l'.repeat(400)}` });
  const [task] = long.snapshot().background_tasks;
  assert.ok(task.id.length <= BACKGROUND_LIMITS.id && task.id.startsWith('h-'), 'an over-long native id is hashed');
  assert.ok(task.title.length <= 300 && task.title.includes('[REDACTED]'));
  assert.ok(task.detail.length <= 4000 && task.detail.startsWith('HEAD [REDACTED]'), 'detail keeps its beginning');
  assert.ok(task.result.length <= 8000 && task.result.endsWith('[REDACTED] END'), 'result keeps its end');
  assert.equal(task.result_truncated, true);
  assert.ok(task.agent_label.length <= 200 && task.model.length <= 200 && task.latest_activity.length <= 300);
  assert.ok(!/[\u0000-\u0008\u000b\u000c\u000e-\u001f]/.test(JSON.stringify(Object.values(task))));
  assert.ok(!JSON.stringify(long.snapshot()).includes(FAKE_SECRET));
  assert.ok(!JSON.stringify(long.persisted()).includes(FAKE_SECRET));
});

test('the size budget shrinks task result and detail before giving up on tasks', () => {
  const c = clock();
  const work = new WorkLog({ now: c.now, backgroundTasks: true });
  work.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  // 50 tasks with maximal escaped text exceed 1 MiB at full size.
  for (let index = 0; index < 50; index += 1) {
    work.task(`t-${index}`, { kind: 'command', title: 'FAKE', detail: '"'.repeat(4000), result: '"'.repeat(8000) });
  }
  const snapshot = work.snapshot();
  assert.ok(Buffer.byteLength(JSON.stringify(snapshot)) <= 1024 * 1024 - 4096);
  assert.equal(snapshot.background_tasks.length, 50, 'no task is dropped');
  assert.ok(snapshot.background_tasks.every(task => task.result_truncated && (task.result ?? '').length < 8000));
});

test('persistence round-trip; running becomes unknown after a restart; a new session clears', async t => {
  const c = clock();
  const make = () => new WorkLog({ now: c.now, backgroundTasks: true, redact: secretRedactor([FAKE_SECRET]) });
  const work = make();
  work.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  work.task('agent-1', { kind: 'subagent', title: 'FAKE helper', detail: `FAKE ${FAKE_SECRET}`, agentLabel: '/root/helper',
    model: 'fake-model', status: 'running' });
  work.task('agent-1', { activity: true, latestActivity: 'FAKE step' });
  work.task('job-1', { kind: 'command', title: 'FAKE build', detail: 'make', status: 'running' });
  c.advance(500);
  work.task('job-1', { status: 'completed', exitCode: 0, result: 'r'.repeat(9000) });
  const state = JSON.parse(JSON.stringify(work.persisted()));
  assert.ok(state, 'background tasks alone are worth keeping');
  assert.ok(!JSON.stringify(state).includes(FAKE_SECRET));
  const restored = make();
  restored.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  assert.equal(restored.restore(state), true);
  const before = work.snapshot().background_tasks, after = restored.snapshot().background_tasks;
  before[0].status = 'unknown';
  assert.deepEqual(after, before);
  // Strict parsing: an invalid task invalidates the state.
  for (const broken of [{ kind: 'delegate' }, { status: 'done' }, { started_at: -1 }, { ended_at: 0 }, { native_duration: 'no' }]) {
    const copy = structuredClone(state);
    Object.assign(copy.background_tasks[1], broken);
    const other = make();
    other.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
    assert.equal(other.restore(copy), false, JSON.stringify(broken));
  }
  const many = structuredClone(state);
  many.background_tasks = Array.from({ length: 51 }, (_, index) => ({ ...state.background_tasks[1], id: `j-${index}` }));
  const other = make();
  other.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  assert.equal(other.restore(many), false);
  // A state written before background tasks existed still restores.
  const legacy = structuredClone(state);
  delete legacy.background_tasks;
  legacy.plan = [{ id: '0', text: 'A', status: 'pending', started_at: null, completed_at: null, active_seq: null }];
  const old = make();
  old.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  assert.equal(old.restore(legacy), true);
  assert.deepEqual(old.snapshot().background_tasks, []);
  // Restoring with the gate off keeps no task.
  const off = new WorkLog({ now: c.now });
  off.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  assert.equal(off.restore(state), true);
  off.backgroundTasks = true;
  assert.deepEqual(off.snapshot().background_tasks, []);

  // A replaced native session starts from zero.
  restored.ensureSession(workSessionKey('p', 'native-2'), 'native-2');
  assert.deepEqual(restored.snapshot().background_tasks, []);
  assert.equal(restored.persisted(), null);

  // Through WorkStore on disk.
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-bg-work-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = new WorkStore({ dir });
  store.adopt('route-a', work);
  await store.flush();
  const next = new WorkStore({ dir });
  await next.load();
  const resumed = make();
  resumed.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  assert.equal(next.adopt('route-a', resumed), true);
  assert.equal(resumed.snapshot().background_tasks.length, 2);
  await next.close();
  await store.close();
});

test('turning the gate off forgets every task and returns to the plain snapshot', () => {
  const c = clock();
  const work = new WorkLog({ now: c.now, backgroundTasks: true });
  work.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  let urgent = 0;
  work.onChange = ({ urgent: value }) => { if (value) urgent += 1; };
  work.task('agent-1', { kind: 'subagent', status: 'running' });
  const revision = work.revision;
  work.backgroundTasks = false;
  assert.ok(work.revision > revision && urgent === 1);
  assert.ok(!('background_tasks' in work.snapshot()));
  work.backgroundTasks = true;
  assert.deepEqual(work.snapshot().background_tasks, []);
});

test('continuation inputs: unfinished plan, plan signature, ended and running tasks', async () => {
  const { PLAN_CONTINUATION_BUDGET, planContinuationAllowed } = await import('../plan-continuation.mjs');
  const c = clock();
  const work = new WorkLog({ now: c.now, backgroundTasks: true });
  work.ensureSession(workSessionKey('p', 'native-1'), 'native-1');
  assert.equal(work.hasUnfinishedPlan, false);
  work.setPlan([{ text: 'FAKE_A', status: 'completed' }, { text: 'FAKE_B', status: 'pending' }]);
  const before = work.planSignature;
  assert.equal(work.hasUnfinishedPlan, true);
  work.setPlan([{ text: 'FAKE_A', status: 'completed' }, { text: 'FAKE_B', status: 'pending' }]);
  assert.equal(work.planSignature, before, 'the same plan again is no progress');
  work.setPlan([{ text: 'FAKE_A', status: 'completed' }, { text: 'FAKE_B', status: 'in_progress' }]);
  assert.notEqual(work.planSignature, before);
  assert.equal(planContinuationAllowed({ used: 0 }), true);
  assert.equal(planContinuationAllowed({ used: 1, before, after: before }), false);
  assert.equal(planContinuationAllowed({ used: 1, before, after: work.planSignature }), true);
  assert.equal(planContinuationAllowed({ used: PLAN_CONTINUATION_BUDGET, before, after: work.planSignature }), false);
  work.task('helper-1', { kind: 'subagent', title: 'FAKE_TITLE' });
  work.task('helper-2', { kind: 'command' });
  assert.equal(work.hasRunningTasks, true);
  work.task('helper-1', { status: 'completed' });
  work.task('helper-2', { status: 'failed' });
  assert.equal(work.hasRunningTasks, false);
  assert.deepEqual(work.endedTasks().map(task => [task.id, task.kind, task.status, task.title]),
    [['helper-1', 'subagent', 'completed', 'FAKE_TITLE'], ['helper-2', 'command', 'failed', null]]);
});
