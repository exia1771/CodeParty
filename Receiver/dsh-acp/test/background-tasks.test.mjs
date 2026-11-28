import { test } from 'node:test';
import assert from 'node:assert/strict';
import { AcpWorkAdapter } from '../src/work-activity.mjs';
import { msg } from '../../common/locale.mjs';
import { WorkLog } from '../../common/work-log.mjs';
import { secretRedactor } from '../../common/secret-redaction.mjs';
import { parseBackgroundJob, parseSubagentOperation } from '../src/background-jobs.mjs';

// Background tasks from DSH 0.2.1-rc.2 ACP shapes (receiver-background-tasks.md §3): every
// tool kind "other", tool name as title, arguments as rawInput, result text in content[].
// All text is fixed fake text.
const FAKE_TOKEN = 'FAKE-BG-TOKEN-VALUE-31';
const out = text => [{ type: 'content', content: { type: 'text', text } }];

function setup({ background = true, dsh = true, nativeHelperOperations = false, onCommandSettled } = {}) {
  let now = Date.parse('2026-11-05T00:00:00Z');
  const work = new WorkLog({ now: () => now, backgroundTasks: background, redact: secretRedactor([FAKE_TOKEN]) });
  work.ensureSession('k', 'sess-1');
  const adapter = new AcpWorkAdapter(work, { dsh, nativeHelperOperations, onCommandSettled });
  const call = (id, name, rawInput, text, status = 'completed') => {
    adapter.apply({ sessionUpdate: 'tool_call', toolCallId: id, title: name, kind: 'other', status: 'in_progress', rawInput });
    return adapter.apply({ sessionUpdate: 'tool_call_update', toolCallId: id, status, ...(text === null ? {} : { content: out(text) }) });
  };
  const tasks = () => work.snapshot().background_tasks ?? null;
  const byId = id => tasks().find(task => task.id === id);
  return { work, adapter, call, tasks, byId, advance: ms => { now += ms; } };
}

test('subagent operation files survive the realtime parser into WorkLog', () => {
  const work = new WorkLog({ backgroundTasks: true, backgroundTaskHistory: true, backgroundTaskDetails: true, backgroundTaskTargets: true });
  work.ensureSession('k', 'sess-1');
  const adapter = new AcpWorkAdapter(work, { dsh: true, nativeHelperOperations: true });
  adapter.apply({ sessionUpdate: 'tool_call', toolCallId: 'sub-call', title: 'subagent', kind: 'other', status: 'in_progress',
    rawInput: { description: 'Inspect parser code', prompt: 'Synthetic prompt' } });
  adapter.apply({ sessionUpdate: 'tool_call_update', toolCallId: 'sub-call', status: 'completed',
    content: out('started subagent sub-files') });
  adapter.applyBackgroundJob({ sessionId: 'sess-1', jobId: 'sub-files', kind: 'subagent', status: 'running', runId: 'run-files' });
  assert.equal(adapter.applySubagentOperation({ sessionId: 'sess-1', jobId: 'sub-files', runId: 'run-files',
    operation: { id: 'dsh:1', tool: 'read', at: 100, files: [{ path: 'src/read.js', kind: 'read' }] } }), true);
  const task = work.snapshot().background_tasks.find(item => item.id === 'sub-files');
  assert.deepEqual(task.operations, [{ id: 'dsh:1', tool: 'read', at: '1970-01-01T00:00:00.100Z',
    files: [{ path: 'src/read.js', kind: 'read' }] }]);
});

test('subagent history operations keep files through the shared parser into WorkLog', () => {
  const work = new WorkLog({ backgroundTasks: true, backgroundTaskHistory: true, backgroundTaskDetails: true, backgroundTaskTargets: true });
  work.ensureSession('k', 'sess-1');
  work.task('sub-history', { kind: 'subagent', title: 'History helper', status: 'running' });
  const operation = parseSubagentOperation({ id: 'dsh:9', tool: 'edit', at: 200,
    files: [{ path: 'src/history.js', kind: 'modified' }] });
  assert.deepEqual(operation, { id: 'dsh:9', tool: 'edit', at: 200,
    files: [{ path: 'src/history.js', kind: 'modified' }] });
  const longPath = 'src/' + 'a'.repeat(300) + '.js';
  assert.deepEqual(parseSubagentOperation({ id: 'dsh:10', tool: 'read', at: 201,
    files: [{ path: longPath, kind: 'read' }] }).files, [{ path: longPath, kind: 'read' }]);
  assert.equal(parseSubagentOperation({ id: 'dsh:11', tool: 'read', at: 202,
    files: [{ path: 'a'.repeat(1025), kind: 'read' }] }).files, undefined);
  work.task('sub-history', { operation }, 200);
  const task = work.snapshot().background_tasks.find(item => item.id === 'sub-history');
  assert.deepEqual(task.operations, [{ id: 'dsh:9', tool: 'edit', at: '1970-01-01T00:00:00.200Z',
    files: [{ path: 'src/history.js', kind: 'modified' }] }]);
});

test('subagent start: description, prompt, model and preset; before any plan; survives the turn end', () => {
  const h = setup();
  h.call('s1', 'subagent', { description: 'Inspect parser code', prompt: `FAKE-PROMPT look at the parser ${FAKE_TOKEN}`,
    model: 'fake-flash', agent_preset: 'explorer' }, 'started subagent sub-7f3a');
  h.work.endTurn();
  const task = h.byId('sub-7f3a');
  assert.deepEqual([task.kind, task.title, task.detail, task.model, task.agent_label, task.status],
    ['subagent', 'Inspect parser code', 'FAKE-PROMPT look at the parser [REDACTED]', 'fake-flash', 'explorer', 'running']);
  assert.deepEqual([task.activity_count, task.latest_activity], [1, msg('子任务已启动', 'Subagent started')]);
  assert.equal(h.work.snapshot().plan.length, 0);
  // The tool call itself stays an ordinary (unattributed, no plan) work item: no step.
  assert.deepEqual(h.work.snapshot().steps, []);
  // A failed subagent call starts nothing.
  h.call('s2', 'subagent', { description: 'Other', prompt: 'FAKE' }, 'error: FAKE failure', 'failed');
  assert.equal(h.tasks().length, 1);
});

test('native helper operations are buffered by exact activation and lifecycle does not inflate the count', () => {
  const h = setup({ nativeHelperOperations: true });
  const start = { sessionId: 'sess-1', jobId: 'sub-1', kind: 'subagent', status: 'running', runId: 'run-1' };
  h.adapter.applyBackgroundJob(start);
  const at = Date.parse('2026-11-05T00:00:00Z');
  const operation = { sessionId: 'sess-1', jobId: 'sub-1', runId: 'run-1', operation: { id: 'dsh:21', tool: 'read', at } };
  assert.equal(h.adapter.applySubagentOperation(operation), false, 'wait for parent acknowledgement');
  assert.deepEqual(h.tasks(), []);
  h.call('s1', 'subagent', { description: 'FAKE review', prompt: 'FAKE' }, 'started subagent sub-1');
  assert.equal(h.byId('sub-1').activity_count, 1);
  assert.equal(h.byId('sub-1').latest_activity, 'read');
  assert.equal(h.adapter.applySubagentOperation(operation), false, 'deduplicate native replay');
  const later = { ...operation, operation: { ...operation.operation, id: 'dsh:24', tool: 'bash' } };
  assert.equal(h.adapter.applySubagentOperation({ ...later, runId: 'old-run' }), false);
  assert.equal(h.adapter.applySubagentOperation(later), true);
  assert.equal(h.adapter.applyBackgroundJob({ ...start, status: 'completed' }).urgent, true);
  assert.deepEqual([h.byId('sub-1').activity_count, h.byId('sub-1').latest_activity, h.byId('sub-1').status], [2, 'bash', 'completed']);
});

test('restored DSH helpers count recovered tools without retaining legacy lifecycle increments', () => {
  const legacy = setup();
  legacy.call('s1', 'subagent', { description: 'FAKE review', prompt: 'FAKE' }, 'started subagent sub-1');
  legacy.adapter.applyBackgroundJob({ sessionId: 'sess-1', jobId: 'sub-1', kind: 'subagent', status: 'completed', runId: 'run-1' });
  assert.equal(legacy.byId('sub-1').activity_count, 2);
  const restored = setup({ nativeHelperOperations: true });
  assert.equal(restored.work.restore(legacy.work.persisted()), true);
  const at = Date.parse('2026-11-05T00:00:00Z');
  const operation = { id: 'dsh:40', tool: 'read', at };
  assert.equal(restored.adapter.applyKnownSubagentOperation('sub-1', operation), true);
  assert.equal(restored.adapter.applyKnownSubagentOperation('sub-1', operation), false);
  assert.deepEqual([restored.byId('sub-1').activity_count, restored.byId('sub-1').latest_activity, restored.byId('sub-1').status],
    [1, 'read', 'completed']);
});

test('background bash, a promoted foreground command and job_output / job_kill / job_list statuses', () => {
  const h = setup();
  h.call('b1', 'bash', { command: 'npm run build\nnpm test', description: 'Build and test', run_in_background: true }, 'started background job job-1');
  h.call('b2', 'pwsh', { command: 'Start-Sleep 600', timeout_ms: 1000 }, 'FAKE-OUTPUT partial\n[still running after 1000ms; moved to background job job-2]');
  // Output of a foreground command that merely prints the phrase is not a job.
  h.call('b3', 'bash', { command: 'echo FAKE', description: 'Echo' }, 'started background job job-x');
  assert.deepEqual(h.tasks().map(task => [task.id, task.kind, task.title, task.detail, task.status]), [
    ['job-1', 'command', 'Build and test', 'npm run build\nnpm test', 'running'],
    ['job-2', 'command', 'Start-Sleep 600', 'Start-Sleep 600', 'running'],
  ]);
  assert.deepEqual([h.byId('job-1').activity_count, h.byId('job-1').latest_activity], [1, msg('后台命令已启动', 'Background command started')]);
  h.advance(2000);
  let result = h.call('o1', 'job_output', { job_id: 'job-1', wait: false }, `FAKE line 1\nFAKE line 2 ${FAKE_TOKEN}\n[status: running]`);
  assert.equal(result.urgent, false);
  assert.deepEqual([h.byId('job-1').status, h.byId('job-1').result], ['running', 'FAKE line 1\nFAKE line 2 [REDACTED]']);
  assert.deepEqual([h.byId('job-1').activity_count, h.byId('job-1').latest_activity], [2, 'FAKE line 2 [REDACTED]']);
  // Reading the exact same running output again is not a new task activity.
  h.call('o1b', 'job_output', { job_id: 'job-1', wait: false }, `FAKE line 1\nFAKE line 2 ${FAKE_TOKEN}\n[status: running]`);
  assert.equal(h.byId('job-1').result, 'FAKE line 1\nFAKE line 2 [REDACTED]');
  assert.equal(h.byId('job-1').activity_count, 2);
  // Appended output advances the stored result.
  h.call('o1c', 'job_output', { job_id: 'job-1', wait: false }, 'phase 1\nphase 2\n[status: running]');
  assert.equal(h.byId('job-1').result, 'phase 1\nphase 2');
  assert.deepEqual([h.byId('job-1').activity_count, h.byId('job-1').latest_activity], [3, 'phase 2']);
  h.advance(1000);
  result = h.call('o2', 'job_output', { job_id: 'job-1', wait: true }, 'FAKE done\n[status: completed, exit code 0]');
  assert.equal(result.urgent, true, 'a finished task syncs at once');
  const done = h.byId('job-1');
  assert.deepEqual([done.status, done.exit_code, done.result, done.duration_ms], ['completed', 0, 'FAKE done', 3000]);
  assert.deepEqual([done.activity_count, done.latest_activity], [4, 'FAKE done']);
  // job_output of an id never seen starts nothing.
  h.call('o3', 'job_output', { job_id: 'job-unknown' }, 'FAKE\n[status: failed]');
  assert.equal(h.byId('job-unknown'), undefined);
  h.call('k1', 'job_kill', { job_id: 'job-2' }, 'killed job-2');
  assert.equal(h.byId('job-2').status, 'cancelled');
  assert.deepEqual([h.byId('job-2').activity_count, h.byId('job-2').latest_activity], [2, msg('任务已请求停止', 'Task stop requested')]);
  // A later kill of a finished job keeps its first end.
  h.call('k2', 'job_kill', { job_id: 'job-1' }, 'killed job-1');
  assert.equal(h.byId('job-1').status, 'completed');
  // A stale job_list still saying running must not overwrite the completed task or its result.
  h.call('l0', 'job_list', {}, 'job-1 [bash] running — Build and test');
  assert.deepEqual([h.byId('job-1').status, h.byId('job-1').result], ['completed', 'FAKE done']);
  h.call('l1', 'job_list', {}, ['job-1 [bash] completed — Build and test', 'job-3 [pwsh] failed — FAKE nightly',
    'job-4 [watch] stopping — FAKE watcher', 'sub-9 [subagent] running — unknown helper'].join('\n'));
  assert.deepEqual(h.tasks().map(task => [task.id, task.kind, task.status]), [
    ['job-1', 'command', 'completed'], ['job-2', 'command', 'cancelled'], ['job-3', 'command', 'failed'], ['job-4', 'other', 'running'],
  ], 'an unmatched subagent job is not invented');
  h.call('l2', 'job_list', {}, '(no background jobs)');
  assert.equal(h.tasks().length, 4);
});

test('completion notices in message text, split across chunks; subagent jobs match by id, then label', () => {
  const h = setup();
  h.call('s1', 'subagent', { description: 'Review the diff', prompt: 'FAKE-PROMPT' }, 'started subagent sub-1');
  h.call('s2', 'subagent', { description: 'Write tests', prompt: 'FAKE-PROMPT' }, 'started subagent sub-2');
  h.call('b1', 'bash', { command: 'make', description: 'Make', run_in_background: true }, 'started background job job-1');
  const chunk = (stream, text) => h.adapter.apply({ sessionUpdate: stream, content: { type: 'text', text } });
  assert.equal(chunk('user_message_chunk', 'background job job-1 (bash: Make) fini').urgent, false);
  assert.equal(chunk('user_message_chunk', 'shed [status: failed, exit code 2]. Read its output with job_output.').urgent, true);
  assert.deepEqual([h.byId('job-1').status, h.byId('job-1').exit_code], ['failed', 2]);
  // A subagent job whose id differs: matched by its label among running subagents.
  assert.equal(chunk('agent_message_chunk', 'FAKE note. background job j-77 (subagent: Write tests) finished [status: completed]. Read its output with job_output.').urgent, true);
  assert.deepEqual([h.byId('sub-1').status, h.byId('sub-2').status], ['running', 'completed']);
  assert.equal(h.byId('j-77'), undefined);
  chunk('agent_message_chunk', 'background job sub-1 (subagent: Review the diff) finished [status: killed]');
  assert.equal(h.byId('sub-1').status, 'cancelled');
  // An unknown command job is reported as first seen finished.
  chunk('agent_message_chunk', 'background job job-9 (pwsh: FAKE cleanup) finished [status: completed]');
  assert.deepEqual([h.byId('job-9').kind, h.byId('job-9').title, h.byId('job-9').duration_ms], ['command', 'FAKE cleanup', null]);
  // The message text itself never becomes task text.
  assert.ok(!JSON.stringify(h.tasks()).includes('FAKE note'));
});

test('rawOutput is read when content has no text; nothing is collected without the Hub switch or for generic ACP', () => {
  const h = setup();
  h.adapter.apply({ sessionUpdate: 'tool_call', toolCallId: 'b1', title: 'bash', kind: 'other', status: 'in_progress',
    rawInput: { command: 'sleep 9', run_in_background: true } });
  h.adapter.apply({ sessionUpdate: 'tool_call_update', toolCallId: 'b1', status: 'completed', rawOutput: { output: 'started background job job-5' } });
  assert.equal(h.byId('job-5').status, 'running');

  for (const options of [{ background: false }, { dsh: false }]) {
    const off = setup(options);
    off.call('s1', 'subagent', { description: 'X', prompt: 'FAKE' }, 'started subagent sub-1');
    off.adapter.apply({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'background job sub-1 (subagent: X) finished [status: completed]' } });
    if (options.background === false) assert.ok(!('background_tasks' in off.work.snapshot()));
    else assert.deepEqual(off.tasks(), []);
  }
});

test('native settlement completes known work without an ACP message notice, with native duration', () => {
  const h = setup();
  h.call('b1', 'bash', { command: 'make', run_in_background: true }, 'started background job job-1');
  const start = Date.parse('2026-11-05T00:00:00Z');
  const job = { sessionId: 'sess-1', jobId: 'job-1', kind: 'bash', status: 'completed',
    startedAt: start, finishedAt: start + 20, exitCode: 0 };
  h.advance(1000);
  assert.deepEqual(h.adapter.applyBackgroundJob(job), { changed: true, urgent: true });
  assert.deepEqual([h.byId('job-1').status, h.byId('job-1').duration_ms, h.byId('job-1').exit_code], ['completed', 20, 0]);
  assert.equal(h.byId('job-1').ended_at, new Date(start + 20).toISOString());
  assert.deepEqual(h.adapter.applyBackgroundJob(job), { changed: false, urgent: false });
});

test('known background commands publish terminal status before optional redacted output', () => {
  const requests = [];
  const h = setup({ onCommandSettled: id => {
    assert.equal(typeof id, 'string');
    requests.push(id);
    assert.ok(['completed', 'failed'].includes(h.byId(id).status));
  } });
  const start = Date.parse('2026-11-05T00:00:00Z');
  const job = { sessionId: 'sess-1', jobId: 'bash-fixture', kind: 'bash', status: 'completed',
    startedAt: start, finishedAt: start + 15, exitCode: 7 };
  h.adapter.applyBackgroundJob({ ...job, jobId: 'foreground' });
  h.adapter.applyBackgroundJob(job);
  assert.deepEqual(requests, []);
  h.call('b1', 'bash', { command: 'FAKE', run_in_background: true }, 'started background job bash-fixture');
  assert.deepEqual(requests, [job.jobId]);
  assert.deepEqual([h.byId(job.jobId).status, h.byId(job.jobId).exit_code, h.byId(job.jobId).result],
    ['completed', 7, undefined]);
  assert.deepEqual(h.adapter.applyBackgroundCommandResult({ sessionId: job.sessionId, jobId: job.jobId,
    result: `FAKE output ${FAKE_TOKEN}`, resultTruncated: true }), { changed: true, ended: false });
  const result = h.byId(job.jobId);
  assert.deepEqual([result.status, result.result, result.exit_code, result.result_truncated, result.duration_ms],
    ['completed', 'FAKE output [REDACTED]', 7, true, 15]);
  assert.deepEqual(h.adapter.applyBackgroundJob(job), { changed: false, urgent: false });
  assert.deepEqual(requests, [job.jobId], 'a repeated terminal event does not request output again');
  h.call('b2', 'job_output', { job_id: job.jobId }, '(no new output)\n[status: completed, exit code 7]');
  assert.equal(h.byId(job.jobId).result, 'FAKE output [REDACTED]');
  h.call('b3', 'bash', { command: 'FAKE', run_in_background: true }, 'started background job bash-no-output');
  assert.deepEqual(h.adapter.applyBackgroundJob({ ...job, jobId: 'bash-no-output', status: 'failed' }),
    { changed: true, urgent: true });
  assert.deepEqual(requests, [job.jobId, 'bash-no-output']);
  assert.deepEqual(h.adapter.applyBackgroundCommandResult(null), { changed: false, ended: false });
  assert.equal(h.byId('bash-no-output').status, 'failed');
  assert.equal(h.byId('bash-no-output').result, undefined);
});

test('native settlement before tool acknowledgement is retained without inventing foreground tasks', () => {
  const h = setup();
  const job = { sessionId: 'sess-1', jobId: 'fast-1', kind: 'bash', status: 'failed', exitCode: 2 };
  assert.deepEqual(h.adapter.applyBackgroundJob(job), { changed: false, urgent: false });
  assert.deepEqual(h.tasks(), []);
  const result = h.call('b1', 'bash', { command: 'false', run_in_background: true }, 'started background job fast-1');
  assert.equal(result.urgent, true);
  assert.deepEqual([h.byId('fast-1').status, h.byId('fast-1').exit_code], ['failed', 2]);
  h.adapter.applyBackgroundJob({ ...job, jobId: 'foreground' });
  assert.equal(h.tasks().length, 1);
});

test('native settlement validates session and capability and cannot leak across sessions', () => {
  const job = { sessionId: 'sess-1', jobId: 'job-1', kind: 'bash', status: 'killed' };
  for (const options of [{}, { background: false }, { dsh: false }]) {
    const h = setup(options);
    h.call('b1', 'bash', { command: 'make', run_in_background: true }, 'started background job job-1');
    h.adapter.applyBackgroundJob({ ...job, sessionId: 'old-session' });
    if (options.background !== false && options.dsh !== false) assert.equal(h.byId('job-1')?.status, 'running');
    h.adapter.applyBackgroundJob({ ...job, jobId: 'pending' });
    h.work.ensureSession('k2', 'sess-2');
    h.call('b2', 'bash', { command: 'make', run_in_background: true }, 'started background job pending');
    if (options.background !== false && options.dsh !== false) assert.equal(h.byId('pending').status, 'running');
  }
  assert.equal(parseBackgroundJob({ ...job, jobId: 'bad\n' }), null);
  assert.equal(parseBackgroundJob({ ...job, status: 'running' }), null);
  assert.equal(parseBackgroundJob({ ...job, startedAt: 2, finishedAt: 1 }), null);
  assert.equal(parseBackgroundJob({ ...job, finishedAt: Number.MAX_SAFE_INTEGER }), null);
  assert.deepEqual(parseBackgroundJob({ ...job, result: FAKE_TOKEN, detail: FAKE_TOKEN }), job);
});

test('all completion notices in one chunk are applied even after the first job ends', () => {
  const h = setup();
  for (const n of [1, 2]) h.call(`b${n}`, 'bash', { command: 'make', run_in_background: true }, `started background job job-${n}`);
  const result = h.adapter.apply({ sessionUpdate: 'user_message_chunk', content: { type: 'text', text:
    'background job job-1 (bash: Make) finished [status: completed]\nbackground job job-2 (bash: Make) finished [status: failed]' } });
  assert.equal(result.urgent, true);
  assert.deepEqual(h.tasks().map(t => t.status), ['completed', 'failed']);
});

test('native terminal evidence restores a persisted unconfirmed task to its actual end state', () => {
  const h = setup();
  h.call('b1', 'bash', { command: 'make', run_in_background: true }, 'started background job job-1');
  const restored = setup();
  assert.equal(restored.work.restore(h.work.persisted()), true);
  assert.equal(restored.byId('job-1').status, 'unknown');
  const result = restored.adapter.applyBackgroundJob({ sessionId: 'sess-1', jobId: 'job-1', kind: 'bash', status: 'completed', exitCode: 0 });
  assert.equal(result.urgent, true);
  assert.equal(restored.byId('job-1').status, 'completed');
});

test('native subagent activations finish by exact child ID and can reopen for further work', () => {
  const h = setup();
  for (const id of ['sub-1', 'sub-2']) h.call(id, 'subagent', { description: 'Same title', prompt: 'FAKE' }, `started subagent ${id}`);
  const start = { sessionId: 'sess-1', jobId: 'sub-1', kind: 'subagent', runId: 'run-1', status: 'running' };
  assert.equal(h.adapter.applyBackgroundJob({ ...start, status: 'completed' }).urgent, true);
  assert.deepEqual(h.tasks().map(task => [task.id, task.status]), [['sub-1', 'completed'], ['sub-2', 'running']]);
  assert.equal(h.adapter.applyBackgroundJob({ ...start, runId: 'run-2' }).changed, true);
  assert.equal(h.byId('sub-1').status, 'running');
  assert.equal(h.byId('sub-1').activity_count, 3, 'a valid new activation records one state activity');
  assert.equal(h.byId('sub-1').latest_activity, msg('任务状态：running', 'Task status: running'));
  assert.equal(h.adapter.applyBackgroundJob({ ...start, runId: undefined, status: 'completed' }).changed, false,
    'an older restore snapshot cannot finish a newly started activation');
  assert.equal(h.byId('sub-1').activity_count, 3, 'a stale restore snapshot cannot fabricate activity');
  assert.equal(h.byId('sub-1').latest_activity, msg('任务状态：running', 'Task status: running'));
  assert.equal(h.adapter.applyBackgroundJob({ ...start, runId: 'run-2', status: 'killed' }).urgent, true);
  assert.equal(h.byId('sub-1').status, 'cancelled');
  assert.equal(h.byId('sub-2').status, 'running');
  assert.equal(parseBackgroundJob({ ...start, runId: undefined }), null);
  assert.equal(parseBackgroundJob({ ...start, kind: 'bash' }), null);
  assert.deepEqual(parseBackgroundJob({ ...start, lastAssistantMessage: 'PRIVATE' }), start);
});

test('subagent terminal before tool acknowledgement supersedes its buffered start and restores unknown', () => {
  const h = setup();
  const frame = { sessionId: 'sess-1', jobId: 'sub-1', kind: 'subagent', runId: 'run-1', status: 'running' };
  h.adapter.applyBackgroundJob(frame);
  h.adapter.applyBackgroundJob({ ...frame, status: 'failed' });
  assert.deepEqual(h.tasks(), []);
  assert.equal(h.call('s1', 'subagent', { description: 'Fake review', prompt: 'FAKE' }, 'started subagent sub-1').urgent, true);
  assert.equal(h.byId('sub-1').status, 'failed');
  const restored = setup();
  h.call('s2', 'subagent', { description: 'Fake tests', prompt: 'FAKE' }, 'started subagent sub-2');
  assert.equal(restored.work.restore(h.work.persisted()), true);
  assert.equal(restored.byId('sub-2').status, 'unknown');
  assert.equal(restored.adapter.applyBackgroundJob({ ...frame, jobId: 'sub-2', status: 'completed' }).urgent, true);
  assert.equal(restored.byId('sub-2').status, 'completed');
});
