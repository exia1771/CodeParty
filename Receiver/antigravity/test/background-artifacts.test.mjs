import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm, symlink, writeFile, utimes } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { readBackgroundArtifacts } from '../src/native/background-artifacts.mjs';
import { AntigravityBackground } from '../src/native/background.mjs';
import { WorkLog } from '../../common/work-log.mjs';

const parent = '00000000-0000-4000-8000-000000000001';
const child = '00000000-0000-4000-8000-000000000002';
const messageId = '00000000-0000-4000-8000-000000000003';
const at = '2026-11-15T12:00:00Z';

async function fixture(t) {
  const home = await mkdtemp(path.join(os.tmpdir(), 'agy-background-artifacts-'));
  const brain = path.join(home, '.gemini', 'antigravity-cli', 'brain');
  const root = path.join(brain, parent, '.system_generated');
  for (const dir of ['logs', 'messages', 'subagents']) await mkdir(path.join(root, dir), { recursive: true });
  t.after(() => rm(home, { recursive: true, force: true }));
  return { home, brain, root,
    transcript: rows => writeFile(path.join(root, 'logs', 'transcript_full.jsonl'), rows.map(row => JSON.stringify(row)).join('\n') + '\n'),
    json: (dir, id, value) => writeFile(path.join(root, dir, id + '.json'), JSON.stringify(value)) };
}

function commandMessage(overrides = {}) {
  return { id: messageId, recipient: parent, sender: parent + '/task-2', priority: 'MESSAGE_PRIORITY_HIGH', timestamp: at,
    content: `Task id "${parent}/task-2" finished with result:\nCommand exited with code 0.\n\nCommand output:\nSynthetic finished\n\nLog: file:///synthetic.log`,
    sourceMetadata: { tool: { conversationId: parent, stepIndex: 2, toolCall: { id: 'synthetic-call-2', name: 'run_command',
      argumentsJson: JSON.stringify({ CommandLine: 'synthetic command', WaitMsBeforeAsync: 500, toolSummary: 'Synthetic task' }) } } }, ...overrides };
}

test('only a proved recent native idle list repairs known first-run history without a wake', async t => {
  const f = await fixture(t);
  const childData = path.join(f.brain, child, '.system_generated');
  const firstStep = '2026-11-15T12:00:01Z';
  const listedAt = '2026-11-15T12:00:02Z';
  await mkdir(path.join(childData, 'logs'), { recursive: true });
  await mkdir(path.join(childData, 'messages'), { recursive: true });
  await f.json('subagents', child, { conversationId: child, state: 'SUBAGENT_STATE_ALIVE', spawnStepIndex: 1,
    subagentDescriptor: { typeName: 'research' } });
  await writeFile(path.join(childData, 'messages', messageId + '.json'), JSON.stringify({
    id: messageId, recipient: child, sender: parent, timestamp: at, sourceMetadata: { tool: {
      conversationId: parent, stepIndex: 1, toolCall: { id: 'spawn', name: 'invoke_subagent', argumentsJson: '{}' },
    } },
  }));
  await writeFile(path.join(childData, 'logs', 'transcript_full.jsonl'), JSON.stringify({
    step_index: 1, source: 'MODEL', type: 'PLANNER_RESPONSE', status: 'DONE', created_at: firstStep,
  }) + '\n');
  const output = 'You have 1 active subagent(s):\n' +
    JSON.stringify([{ conversationId: child, state: 'idle', lastStepTime: firstStep }], null, 2) +
    '\n\nSynthetic extra system text.';
  const call = { step_index: 5, source: 'MODEL', type: 'PLANNER_RESPONSE', status: 'DONE', created_at: listedAt,
    tool_calls: [{ name: 'manage_subagents', args: { Action: 'list' } }] };
  const response = { step_index: 6, source: 'MODEL', type: 'GENERIC', status: 'DONE', created_at: listedAt, content: output };
  const makeWork = () => {
    const work = new WorkLog({ backgroundTasks: true });
    work.ensureSession('synthetic', parent);
    work.task(child, { kind: 'subagent', status: 'unknown' }, Date.parse(at));
    return work;
  };
  const observer = new AntigravityBackground({ home: f.home, threadId: parent, isCurrent: () => true,
    emit: () => assert.fail('Historical repairs cannot create a live event') });
  observer.configure(true);
  t.after(() => observer.close());
  const work = makeWork();
  await f.transcript([{ ...call, tool_calls: [...call.tool_calls, { name: 'read_file', args: {} }] }, response]);
  await observer.restoreKnownWork(work);
  assert.equal(work.taskInfo(child).status, 'unknown');
  await f.transcript([call, response]);
  await observer.restoreKnownWork(work);
  assert.equal(work.taskInfo(child).status, 'completed');
  const laterId = '00000000-0000-4000-8000-00000000000a';
  await writeFile(path.join(childData, 'messages', laterId + '.json'), JSON.stringify({
    id: laterId, recipient: child, sender: parent, timestamp: '2026-11-15T12:00:03Z',
  }));
  const reawakened = makeWork();
  await observer.restoreKnownWork(reawakened);
  assert.equal(reawakened.taskInfo(child).status, 'unknown');
});

test('native running command and exact terminal message are projected without reading output logs', async t => {
  const f = await fixture(t);
  await f.transcript([
    { step_index: 1, source: 'MODEL', type: 'PLANNER_RESPONSE', status: 'DONE', created_at: at,
      content: 'Synthetic private thought', tool_calls: [{ name: 'run_command', args: { CommandLine: 'synthetic command', WaitMsBeforeAsync: 500, toolSummary: 'Synthetic task' } }] },
    { step_index: 2, source: 'MODEL', type: 'GENERIC', status: 'RUNNING', created_at: at,
      content: `Created At: ${at}\nTool is running as a background task with task id: ${parent}/task-2\nTask Description: Synthetic task` },
  ]);
  await f.json('messages', messageId, commandMessage());
  const actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.equal(actual.available, true);
  assert.equal(actual.steps[1].taskId, parent + '/task-2');
  assert.equal(actual.messages[0].status, 'completed');
  assert.equal(actual.messages[0].exitCode, 0);
  assert.equal(actual.messages[0].toolCallId, 'synthetic-call-2');
  assert.equal(actual.messages[0].rawInput.CommandLine, 'synthetic command');
  assert.equal(JSON.stringify(actual).includes('Synthetic private thought'), false);
  assert.equal(actual.messages[0].result, 'Synthetic finished');
  const bounded = await readBackgroundArtifacts({ home: f.home, sessionId: parent, afterStep: 1 });
  assert.deepEqual(bounded.steps.map(row => row.stepIndex), [2]);
});

test('subagent creation, ALIVE state and idle result remain separate evidence', async t => {
  const f = await fixture(t);
  const output = { conversationId: child,
    logAbsoluteUri: new URL('file:///' + path.join(f.brain, child, '.system_generated/logs/transcript.jsonl').replaceAll('\\', '/').replace(/^\//, '')).href,
    workspaceUris: ['file:///synthetic'] };
  await f.transcript([
    { step_index: 23, source: 'MODEL', type: 'PLANNER_RESPONSE', status: 'DONE', created_at: at,
      tool_calls: [{ name: 'invoke_subagent', args: { TypeName: 'research', Role: 'Synthetic Researcher', Model: 'inherit', Prompt: 'Synthetic secret prompt' } }] },
    { step_index: 24, source: 'MODEL', type: 'GENERIC', status: 'DONE', created_at: at,
      content: `Created At: ${at}\nCompleted At: ${at}\nCreated the following subagent:\n` + JSON.stringify(output, null, 2) + '\nThe subagent will send you a message.' },
  ]);
  await f.json('subagents', child, { conversationId: child, subagentDescriptor: { typeName: 'research', role: 'Synthetic Researcher' },
    state: 'SUBAGENT_STATE_ALIVE', spawnStepIndex: 24, workspaceUris: ['file:///synthetic'] });
  await f.json('messages', messageId, { id: messageId, recipient: parent, sender: 'system', priority: 'MESSAGE_PRIORITY_HIGH', timestamp: at,
    content: `Subagent ${child} has gone idle. This was the subagent's most recent response: Synthetic child result.` });
  const actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.equal(actual.steps[1].spawnedSubagentId, child);
  assert.equal(actual.subagents[0].state, 'SUBAGENT_STATE_ALIVE');
  assert.equal(actual.messages[0].subagentId, child);
  assert.equal(actual.messages[0].status, 'completed');
  assert.equal(JSON.stringify(actual).includes('Synthetic secret prompt'), false);
  assert.equal('status' in actual.subagents[0], false, 'ALIVE does not prove active execution');
});

test('foreign or malformed completion messages cannot turn a task into completed', async t => {
  const f = await fixture(t);
  await f.transcript([]);
  await f.json('messages', messageId, commandMessage({ recipient: child }));
  const secondId = '00000000-0000-4000-8000-000000000004';
  const value = commandMessage({ id: secondId });
  value.sourceMetadata.tool.conversationId = child;
  await f.json('messages', secondId, value);
  const thirdId = '00000000-0000-4000-8000-000000000005';
  const invalid = commandMessage({ id: thirdId, content: 'Synthetic stdout says Command exited with code 0.' });
  await f.json('messages', thirdId, invalid);
  const actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.deepEqual(actual.messages, []);
});

test('native empty-output failures and explicit cancellation retain their real terminal state', async t => {
  const f = await fixture(t);
  await f.transcript([]);
  await f.json('messages', messageId, commandMessage({ content:
    `Task id "${parent}/task-2" finished with result:\nCommand exited with code 7.\n\nNo output from the command.\nLog: file:///synthetic.log` }));
  let actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.equal(actual.messages[0].status, 'failed');
  assert.equal(actual.messages[0].exitCode, 7);
  await f.json('messages', messageId, commandMessage({ content:
    `Task id "${parent}/task-2" was canceled with result:\nTool execution was canceled\nLog: file:///synthetic.log` }));
  actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.equal(actual.messages[0].status, 'cancelled');
  assert.equal('exitCode' in actual.messages[0], false);
});

test('agy exit receipts with elapsed time complete an already observed background command', async t => {
  const f = await fixture(t);
  const input = { CommandLine: 'synthetic command', WaitMsBeforeAsync: 500, toolSummary: 'Synthetic task' };
  await f.transcript([
    { step_index: 1, source: 'MODEL', type: 'PLANNER_RESPONSE', status: 'DONE', created_at: at,
      tool_calls: [{ name: 'run_command', args: input }] },
    { step_index: 2, source: 'MODEL', type: 'GENERIC', status: 'RUNNING', created_at: at,
      content: `Created At: ${at}\nTool is running as a background task with task id: ${parent}/task-2\nTask Description: Synthetic task` },
  ]);
  const events = [];
  const observer = new AntigravityBackground({ home: f.home, threadId: parent, isCurrent: () => true,
    emit: event => events.push(event) });
  t.after(() => observer.close());
  observer.configure(true);
  const turn = { id: 'synthetic-turn', active: true };
  observer.observe(turn, { id: 'synthetic-call-2', kind: 'execute', rawInput: input, terminal: true, status: 'completed' });
  await observer.refresh();
  assert.deepEqual(events.map(event => event.task.status), ['running']);

  turn.active = false;
  const receipt = commandMessage();
  await f.json('messages', messageId, { ...receipt, content: receipt.content.replace('Command exited', 'Duration: 2s\nCommand exited') });
  await observer.refresh();
  assert.deepEqual(events.map(event => event.task.status), ['running', 'completed']);
  assert.deepEqual(events.at(-1).task, { status: 'completed', exitCode: 0, result: 'Synthetic finished' });
  assert.equal(events.at(-1).afterTurn, true);

  for (const [content, status, exitCode] of [
    [`Task id "${parent}/task-2" finished with result:\nDuration: 3s\nCommand exited with code 7.\n\nNo output from the command.\nLog: file:///synthetic.log`, 'failed', 7],
    [`Task id "${parent}/task-2" was canceled with result:\nDuration: 1s\nTool execution was canceled\nLog: file:///synthetic.log`, 'cancelled', undefined],
  ]) {
    await f.json('messages', messageId, { ...receipt, content });
    const snapshot = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
    assert.equal(snapshot.messages[0]?.status, status);
    assert.equal(snapshot.messages[0]?.exitCode, exitCode);
  }
});

test('a cancelled parallel command cannot be claimed by its already observed foreground sibling', async t => {
  const f = await fixture(t);
  const receipt = commandMessage({ content:
    `Task id "${parent}/task-2" was canceled with result:\nTool execution was canceled\nLog: file:///synthetic.log` });
  const second = JSON.parse(receipt.sourceMetadata.tool.toolCall.argumentsJson);
  const first = { ...second, CommandLine: 'synthetic' };
  await f.transcript([
    { step_index: 0, source: 'MODEL', type: 'PLANNER_RESPONSE', status: 'DONE', created_at: at,
      tool_calls: [first, second].map(args => ({ name: 'run_command', args })) },
    { step_index: 1, source: 'MODEL', type: 'GENERIC', status: 'DONE', created_at: at },
    { step_index: 2, source: 'MODEL', type: 'GENERIC', status: 'RUNNING', created_at: at,
      content: `Created At: ${at}\nTool is running as a background task with task id: ${parent}/task-2\nTask Description: ${second.CommandLine}\nMore metadata` },
  ]);
  const events = [];
  const observer = new AntigravityBackground({ home: f.home, threadId: parent, isCurrent: () => true,
    emit: event => events.push(event) });
  t.after(() => observer.close());
  observer.configure(true);
  const turn = { id: 'synthetic-turn', active: true };
  observer.observe(turn, { id: 'first', kind: 'execute', rawInput: first, terminal: true, status: 'completed' });
  await observer.refresh();
  assert.equal(events.length, 0, 'a partial set of ACP calls cannot identify the owner');
  observer.observe(turn, { id: 'synthetic-call-2', kind: 'execute', rawInput: second, terminal: true, status: 'completed' });
  await observer.refresh();
  assert.equal(events[0]?.task.detail, second.CommandLine);
  await f.json('messages', messageId, receipt);
  await observer.refresh();
  await observer.refresh();
  assert.deepEqual(events.map(event => event.task.status), ['running', 'cancelled']);
});

test('native previews of long background output preserve the exit status', async t => {
  const f = await fixture(t);
  await f.transcript([]);
  const notice = "The tool's output was truncated due to being too long. You can find the full output in a file at "
    + 'file:///synthetic/.system_generated/steps/2/output.txt.\n\nHere is a preview with the middle of the output truncated:\n';
  const result = code => 'Task id "' + parent + '/task-2" finished with result:\n' + notice
    + 'Duration: 2s\nCommand exited with code ' + code + '.\n\nCommand output:\nSynthetic head\r\n...\r\nSynthetic tail\n\nLog: file:///synthetic.log';
  for (const [exitCode, status] of [[0, 'completed'], [7, 'failed']]) {
    await f.json('messages', messageId, commandMessage({ content: result(exitCode) }));
    const actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
    assert.equal(actual.messages[0]?.status, status);
    assert.equal(actual.messages[0].exitCode, exitCode);
    assert.equal(actual.messages[0].resultTruncated, true);
    assert.ok(actual.messages[0].result.endsWith('Synthetic tail'));
    assert.ok(!actual.messages[0].result.includes('file://'));
  }
  await f.json('messages', messageId, commandMessage({
    content: result(0).replace('Here is a preview with the middle of the output truncated:', 'Invalid notice:'),
  }));
  const actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.deepEqual(actual.messages, []);
});

test('child origin comes only from its parent-bound native spawn message and strips the raw prompt', async t => {
  const f = await fixture(t);
  await f.transcript([]);
  await f.json('subagents', child, { conversationId: child, subagentDescriptor: { typeName: 'research', role: 'Synthetic Researcher' },
    state: 'SUBAGENT_STATE_ALIVE', spawnStepIndex: 24 });
  const dir = path.join(f.brain, child, '.system_generated', 'messages');
  await mkdir(dir, { recursive: true });
  const value = { id: messageId, recipient: child, sender: parent, timestamp: at, content: 'Synthetic private prompt',
    sourceMetadata: { tool: { conversationId: parent, stepIndex: 24,
      toolCall: { id: 'spawn-call', name: 'invoke_subagent', argumentsJson: JSON.stringify({ TypeName: 'research', Role: 'Synthetic Researcher', Prompt: 'Synthetic private prompt' }) } } } };
  await writeFile(path.join(dir, messageId + '.json'), JSON.stringify(value));
  let actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.equal(actual.subagents[0].origin.toolCallId, 'spawn-call');
  assert.equal(actual.subagents[0].origin.inputDigest.length, 64);
  assert.equal(JSON.stringify(actual).includes('Synthetic private prompt'), false);
  value.sourceMetadata.tool.conversationId = child;
  await writeFile(path.join(dir, messageId + '.json'), JSON.stringify(value));
  actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.equal(actual.subagents[0].origin, undefined);
});

test('parallel children sharing a descriptor step are published from their exact creation receipts', async t => {
  const f = await fixture(t);
  const sibling = '00000000-0000-4000-8000-000000000004';
  const unconfirmed = '00000000-0000-4000-8000-000000000005';
  const input = { TypeName: 'research', Role: 'Synthetic Researcher', Prompt: 'Synthetic private task' };
  const events = [];
  const observer = new AntigravityBackground({ home: f.home, threadId: parent, isCurrent: () => true,
    pollMs: 60_000, emit: event => events.push(event) });
  observer.configure(true);
  t.after(() => observer.close());

  const turn = { id: 'parent-turn', active: true };
  await f.transcript([{ step_index: 49, source: 'MODEL', type: 'PLANNER_RESPONSE', status: 'DONE', created_at: at }]);
  await observer.beginTurn(turn);
  for (const [childId, step, callId] of [[child, 50, 'first'], [sibling, 51, 'second'], [unconfirmed, 51, 'unconfirmed']]) {
    observer.observe(turn, { id: callId, kind: 'other', title: 'Run invoke_subagent', rawInput: input, terminal: true });
    await f.json('subagents', childId, { conversationId: childId, subagentDescriptor: { typeName: input.TypeName, role: input.Role },
      state: 'SUBAGENT_STATE_ALIVE', spawnStepIndex: 53 });
    const dir = path.join(f.brain, childId, '.system_generated', 'messages');
    await mkdir(dir, { recursive: true });
    await writeFile(path.join(dir, messageId + '.json'), JSON.stringify({ id: messageId, recipient: childId, sender: parent,
      timestamp: '2026-11-15T12:00:00.339599400Z',
      sourceMetadata: { tool: { conversationId: parent, stepIndex: step,
        toolCall: { id: callId, name: 'invoke_subagent', argumentsJson: JSON.stringify(input) } } } }));
    const logs = path.join(dir, '..', 'logs');
    await mkdir(logs, { recursive: true });
    const planner = { step_index: 2, source: 'MODEL', type: 'PLANNER_RESPONSE', status: 'DONE', created_at: at,
      thinking: 'Synthetic hidden thought', tool_calls: [{ name: 'read_file', args: { Path: 'src/read.js' } },
        { name: 'edit_file', args: { Path: 'src/edit.js', Changes: 'Synthetic private edit' } },
        { name: 'read_file', args: {} }, { name: 'read_file', args: JSON.stringify({ Path: 'src/string.js' }) },
        { name: 'invalid\n' }] };
    const rows = [
      { ...planner, step_index: 1, created_at: '2026-11-15T11:59:59Z' },
      planner,
      { ...planner, step_index: 3, status: 'RUNNING' },
    ];
    await writeFile(path.join(logs, 'transcript_full.jsonl'), rows.map(row => JSON.stringify(row)).join('\n') + '\n');
  }
  await observer.refresh();
  assert.deepEqual(events, [], 'a split index requires a matching parent creation receipt');

  const receipt = (step_index, conversationId) => ({ step_index, source: 'MODEL', type: 'GENERIC', status: 'DONE', created_at: at,
    content: 'Created the following subagent:\n' + JSON.stringify({ conversationId }) });
  await f.transcript([receipt(50, child), receipt(51, sibling),
    { step_index: 53, source: 'MODEL', type: 'GENERIC', status: 'DONE', created_at: at }]);
  await observer.refresh();
  assert.deepEqual(events.filter(event => event.task.status).map(event => [event.id, event.turnId, event.task.status]), [
    [child, turn.id, 'running'], [sibling, turn.id, 'running'],
  ]);
  const activity = events.filter(event => event.task.operation);
  assert.deepEqual(activity.map(event => [event.id, event.turnId, event.task.operation]), [child, sibling].flatMap(childId => [
    [childId, turn.id, { id: 'step:2:0', tool: 'read_file', at: '2026-11-15T12:00:00.000Z', files: [{ path: 'src/read.js', kind: 'read' }] }],
    [childId, turn.id, { id: 'step:2:1', tool: 'edit_file', at: '2026-11-15T12:00:00.000Z', files: [{ path: 'src/edit.js', kind: 'modified' }] }],
    [childId, turn.id, { id: 'step:2:2', tool: 'read_file', at: '2026-11-15T12:00:00.000Z' }],
    [childId, turn.id, { id: 'step:2:3', tool: 'read_file', at: '2026-11-15T12:00:00.000Z', files: [{ path: 'src/string.js', kind: 'read' }] }],
  ]));
  assert.doesNotMatch(JSON.stringify(activity), /Synthetic (hidden thought|private path|private edit)/);

  turn.active = false;
  await f.json('messages', messageId, { id: messageId, recipient: parent, sender: 'system', timestamp: '2026-11-15T12:00:05Z',
    content: `Subagent ${sibling} has gone idle. This was the subagent's most recent response: Synthetic result.` });
  await observer.refresh();
  await observer.refresh();
  assert.deepEqual(events.filter(event => event.afterTurn).map(event => [event.id, event.afterTurn, event.task.status]), [[sibling, true, 'completed']]);
});

test('large history and accumulated messages retain the newest bounded task evidence', async t => {
  const f = await fixture(t);
  const row = { step_index: 10000, source: 'MODEL', type: 'GENERIC', status: 'RUNNING', created_at: at,
    content: `Created At: ${at}\nTool is running as a background task with task id: ${parent}/task-10000\nTask Description: Synthetic recent task` };
  await writeFile(path.join(f.root, 'logs', 'transcript_full.jsonl'), 'x'.repeat(4 * 1024 * 1024) + '\n' + JSON.stringify(row) + '\n');
  await Promise.all(Array.from({ length: 501 }, (_, i) => f.json('messages',
    `10000000-0000-4000-8000-${String(i).padStart(12, '0')}`, {})));
  const id = 'ffffffff-0000-4000-8000-000000000001';
  await f.json('messages', id, commandMessage({ id }));
  const future = new Date(Date.now() + 1000);
  await utimes(path.join(f.root, 'messages', id + '.json'), future, future);
  const actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.equal(actual.partial, true);
  assert.equal(actual.steps[0].taskId, parent + '/task-10000');
  assert.equal(actual.messages[0].id, id, 'new completion cannot be permanently hidden by older UUIDs');
});

test('partial JSONL and oversized/malformed files return partial evidence, never an invented terminal', async t => {
  const f = await fixture(t);
  await writeFile(path.join(f.root, 'logs', 'transcript_full.jsonl'), JSON.stringify({ step_index: 1, source: 'MODEL', type: 'GENERIC', status: 'RUNNING', created_at: at }) + '\n{"step_index":2');
  await writeFile(path.join(f.root, 'messages', messageId + '.json'), 'x'.repeat(1024 * 1024));
  await writeFile(path.join(f.root, 'subagents', child + '.json'), '{');
  const actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.equal(actual.available, true);
  assert.equal(actual.partial, true);
  assert.deepEqual(actual.messages, []);
  assert.deepEqual(actual.subagents, []);
  assert.equal(actual.steps.length, 1);
});

test('reader rejects traversal sessions and directory/file links to other sessions', async t => {
  const f = await fixture(t);
  assert.equal((await readBackgroundArtifacts({ home: f.home, sessionId: '../' + parent })).available, false);
  const foreign = path.join(f.home, 'outside.json');
  await writeFile(foreign, JSON.stringify(commandMessage()));
  // Windows without Developer Mode cannot make file symlinks; the junction check
  // below still exercises directory traversal on that platform. Linux covers both.
  let fileLink = true;
  try { await symlink(foreign, path.join(f.root, 'messages', messageId + '.json'), 'file'); }
  catch (error) { if (process.platform !== 'win32' || error.code !== 'EPERM') throw error; fileLink = false; }
  let actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.deepEqual(actual.messages, []);
  if (fileLink) assert.equal(actual.partial, true);
  await rm(path.join(f.root, 'logs'), { recursive: true });
  const outside = path.join(f.home, 'outside-logs');
  await mkdir(outside);
  await writeFile(path.join(outside, 'transcript_full.jsonl'), JSON.stringify({ step_index: 2, source: 'MODEL', type: 'GENERIC', status: 'DONE', created_at: at }) + '\n');
  await symlink(outside, path.join(f.root, 'logs'), process.platform === 'win32' ? 'junction' : 'dir');
  actual = await readBackgroundArtifacts({ home: f.home, sessionId: parent });
  assert.deepEqual(actual.steps, []);
  assert.equal(actual.partial, true);
  assert.equal(await readFile(foreign, 'utf8'), JSON.stringify(commandMessage()), 'all source files remain untouched');
});
