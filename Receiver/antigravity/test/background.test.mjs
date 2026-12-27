import { test } from 'node:test';
import assert from 'node:assert/strict';
import { AntigravityBackground } from '../src/native/background.mjs';
import { backgroundInputDigest } from '../src/native/background-artifacts.mjs';

const parent = '00000000-0000-4000-8000-000000000001';
const child = '00000000-0000-4000-8000-000000000002';
const input = { CommandLine: 'synthetic command', WaitMsBeforeAsync: 500, toolSummary: 'Synthetic command' };
const at = '2026-11-15T12:00:00Z';
const later = '2026-11-15T12:00:05Z';
const state = () => ({ available: true, steps: [], subagents: [], messages: [] });
function fixture(t) {
  let snapshot = state();
  const lifecycle = [];
  const events = [];
  const observer = new AntigravityBackground({ home: '/synthetic', threadId: parent, pollMs: 60000,
    emit: event => events.push(event), isCurrent: () => true, read: async () => snapshot,
    lifecycleEvents: id => lifecycle.filter(event => event.conversationId === id) });
  observer.configure(true);
  t.after(() => observer.close());
  return { observer, events, lifecycle, set: value => { snapshot = value; } };
}
const commandCall = (id = 'command-call') => ({ id, kind: 'execute', title: 'Synthetic command', rawInput: input, terminal: false });
const commandSteps = () => [
  { stepIndex: 1, type: 'PLANNER_RESPONSE', source: 'MODEL', toolCalls: [{ name: 'run_command', inputDigest: backgroundInputDigest(input) }] },
  { stepIndex: 2, type: 'GENERIC', source: 'MODEL', status: 'RUNNING', taskId: parent + '/task-2', createdAt: at },
];
const done = (toolCallId = 'command-call') => ({ kind: 'command', id: 'message', taskId: parent + '/task-2', stepIndex: 2,
  toolCallId, toolName: 'run_command', inputDigest: backgroundInputDigest(input), status: 'completed', exitCode: 0,
  result: 'Synthetic command result', timestamp: later });

test('background commands retain their origin after the main turn and emit one real terminal', async t => {
  const f = fixture(t);
  const turn = { id: 'origin-turn', active: true };
  f.observer.observe(turn, commandCall());
  f.set({ ...state(), steps: commandSteps() });
  await f.observer.refresh();
  assert.equal(f.events.length, 1);
  assert.equal(f.events[0].task.status, 'running');
  assert.equal(f.events[0].afterTurn, false);
  turn.active = false;
  f.set({ ...state(), messages: [done()] });
  await f.observer.refresh();
  await f.observer.refresh();
  assert.equal(f.events.length, 2);
  assert.equal(f.events[1].turnId, turn.id);
  assert.equal(f.events[1].afterTurn, true);
  assert.deepEqual(f.events[1].task, { status: 'completed', result: 'Synthetic command result', exitCode: 0 });
});

const commandStepsAt = (step, toolCallId = 'command-call') => [
  { stepIndex: step, type: 'PLANNER_RESPONSE', source: 'MODEL', toolCalls: [{ name: 'run_command', inputDigest: backgroundInputDigest(input) }] },
  { stepIndex: step + 1, type: 'GENERIC', source: 'MODEL', status: 'RUNNING', taskId: parent + '/task-' + (step + 1), createdAt: at },
];
const doneAt = (step, toolCallId = 'command-call') => ({ kind: 'command', id: 'message-' + step,
  taskId: parent + '/task-' + (step + 1), stepIndex: step + 1, toolCallId, toolName: 'run_command',
  inputDigest: backgroundInputDigest(input), status: 'completed', exitCode: 0,
  result: 'Synthetic command result', timestamp: later });

test('artifact watch stops after the last terminal and re-arms for the next task', async t => {
  let snapshot = state();
  const events = [];
  let listener = null;
  let reads = 0;
  const roots = [];
  const closers = [];
  const observer = new AntigravityBackground({ home: '/synthetic', threadId: parent, pollMs: 60000,
    emit: event => events.push(event), isCurrent: () => true, read: async () => { reads += 1; return snapshot; },
    watch: (root, options, callback) => {
      roots.push(root);
      assert.equal(options.recursive, true);
      listener = callback;
      const watcher = { closed: false, close() { this.closed = true; } };
      closers.push(watcher);
      return { close() { watcher.close(); }, on() {} };
    } });
  observer.configure(true);
  t.after(() => observer.close());
  const turn = { id: 'origin-turn', active: true };
  observer.observe(turn, { ...commandCall('first'), terminal: true });
  snapshot = { ...state(), steps: commandStepsAt(1, 'first') };
  await observer.refresh();
  assert.equal(events.at(-1).task.status, 'running');
  assert.equal(roots.length, 1);

  turn.active = false;
  snapshot = { ...state(), messages: [doneAt(1, 'first')] };
  listener('rename', 'messages/one.json');
  await new Promise(resolve => setTimeout(resolve, 120));
  assert.equal(events.at(-1).task.status, 'completed');
  assert.equal(closers[0].closed, true, 'watcher closes when nothing is pending');
  const readsAtIdle = reads;

  // The watcher is gone: an unrelated artifact write must not trigger another read.
  listener('rename', 'messages/unrelated.json');
  await new Promise(resolve => setTimeout(resolve, 80));
  assert.equal(reads, readsAtIdle);

  turn.active = true;
  snapshot = state();
  observer.observe(turn, { ...commandCall('second'), terminal: true });
  snapshot = { ...state(), steps: commandStepsAt(10, 'second') };
  await observer.refresh();
  assert.equal(events.at(-1).task.status, 'running');
  assert.equal(roots.length, 2, 'a new pending task subscribes again');
});

test('foreground completion, absent files and forged/unobserved command IDs never invent background tasks', async t => {
  const f = fixture(t);
  const turn = { id: 'turn', active: true };
  const call = commandCall();
  call.terminal = true;
  f.observer.observe(turn, call);
  f.set({ ...state(), messages: [done('foreign-call')] });
  await f.observer.refresh();
  assert.equal(f.events.length, 0);
  f.set({ available: false });
  await f.observer.refresh();
  assert.equal(f.events.length, 0);
  f.set({ ...state(), steps: commandSteps() });
  await f.observer.refresh();
  const count = f.events.length;
  f.set(state());
  await f.observer.refresh();
  assert.equal(f.events.length, count, 'a missing record cannot end previously observed work');
});

test('identical commands wait for exact native call identity instead of borrowing the newer source', async t => {
  const f = fixture(t);
  f.observer.observe({ id: 'old-turn', active: false }, commandCall('not-observed'));
  const old = { id: 'old-turn', active: true };
  f.observer.observe(old, commandCall('old-call'));
  old.active = false;
  f.observer.observe({ id: 'new-turn', active: true }, commandCall('new-call'));
  f.set({ ...state(), steps: commandSteps() });
  await f.observer.refresh();
  assert.equal(f.events.length, 0, 'ambiguous start must remain unreported');
  f.set({ ...state(), messages: [done('old-call')] });
  await f.observer.refresh();
  assert.deepEqual(f.events.map(event => event.turnId), ['old-turn', 'old-turn']);
  assert.equal(f.events[1].afterTurn, true);
});

test('parallel commands sharing the description line wait for the exact call receipt', async t => {
  const f = fixture(t);
  const steps = commandSteps();
  const sibling = { ...input, CommandLine: input.CommandLine + '\nsecond line' };
  steps[0].toolCalls[0].rawInput = input;
  steps[0].toolCalls.push({ name: 'run_command', rawInput: sibling, inputDigest: backgroundInputDigest(sibling) });
  steps[1].taskDescriptionLine = input.CommandLine;
  f.observer.observe({ id: 'turn', active: true }, commandCall());
  f.set({ ...state(), steps });
  await f.observer.refresh();
  assert.equal(f.events.length, 0);
  f.set({ ...state(), steps, messages: [done()] });
  await f.observer.refresh();
  assert.deepEqual(f.events.map(event => event.task.status), ['running', 'completed']);
});

test('persisted RUNNING history cannot capture an identical command from a new turn', async t => {
  const f = fixture(t);
  f.set({ ...state(), steps: commandSteps() });
  const turn = { id: 'new-source', active: true };
  await f.observer.beginTurn(turn);
  f.observer.observe(turn, commandCall('fresh-command'));
  await f.observer.refresh();
  assert.equal(f.events.length, 0, 'old native RUNNING rows stay outside this input boundary');
  const fresh = commandSteps().map(step => ({ ...step, stepIndex: step.stepIndex + 2,
    ...(step.taskId ? { taskId: parent + '/task-4' } : {}) }));
  f.set({ ...state(), steps: [...commandSteps(), ...fresh] });
  await f.observer.refresh();
  assert.equal(f.events.length, 1);
  assert.equal(f.events[0].id, parent + '/task-4');
});

test('only a proved child is observed; ALIVE is not completion and old idle notices cannot end it', async t => {
  const f = fixture(t);
  const turn = { id: 'child-origin', active: true };
  const rawInput = { TypeName: 'research', Role: 'Synthetic Researcher', Model: 'inherit', Prompt: 'Synthetic private task' };
  const call = { id: 'spawn-call', kind: 'other', title: 'Run invoke_subagent', rawInput, terminal: true };
  const metadata = { id: child, state: 'SUBAGENT_STATE_ALIVE', spawnStepIndex: 2, role: rawInput.Role, typeName: rawInput.TypeName,
    origin: { toolCallId: call.id, toolName: 'invoke_subagent', stepIndex: 2, inputDigest: backgroundInputDigest(rawInput), timestamp: later } };
  f.observer.observe(turn, call);
  f.set({ ...state(), subagents: [metadata, { ...metadata, id: 'foreign-child', origin: { ...metadata.origin, toolCallId: 'foreign-call' } }],
    messages: [{ kind: 'subagent', subagentId: child, timestamp: at, status: 'completed', result: 'Old result' }] });
  await f.observer.refresh();
  assert.equal(f.events.length, 1);
  assert.equal(f.events[0].id, child);
  assert.equal(f.events[0].task.status, 'running');
  assert.equal(JSON.stringify(f.events).includes('Synthetic private task'), false);
  turn.active = false;
  f.set({ ...state(), subagents: [{ ...metadata, state: 'SUBAGENT_STATE_KILLED' }], messages: [
    { kind: 'subagent', subagentId: child, timestamp: '2026-11-15T12:00:10Z', result: 'Verified synthetic result' },
  ] });
  await f.observer.refresh();
  assert.equal(f.events[1].task.status, 'completed', 'a completed child stays completed when subsequently killed');
  await f.observer.refresh();
  assert.equal(f.events.length, 2);
});

test('gate revocation and closing during a read discard pending results and cannot restore old ownership', async t => {
  const f = fixture(t);
  f.observer.observe({ id: 'origin', active: true }, commandCall());
  f.observer.configure(false);
  f.observer.configure(true);
  f.set({ ...state(), steps: commandSteps(), messages: [done()] });
  await f.observer.refresh();
  assert.equal(f.events.length, 0);
  const deferred = Promise.withResolvers();
  f.observer.read = () => deferred.promise;
  f.observer.observe({ id: 'new-origin', active: true }, commandCall());
  const reading = f.observer.refresh();
  f.observer.close();
  deferred.resolve({ ...state(), messages: [done()] });
  await reading;
  assert.equal(f.events.length, 0);
});

function helperLifecycleFixture(t) {
  const f = fixture(t);
  const turn = { id: 'parent-spawn-turn', active: true };
  const rawInput = { TypeName: 'research', Role: 'Synthetic Researcher', Prompt: 'Synthetic task' };
  const spawn = { id: 'spawn-child', kind: 'other', title: 'Run invoke_subagent', rawInput, terminal: true };
  const metadata = { id: child, state: 'SUBAGENT_STATE_ALIVE', typeName: rawInput.TypeName, role: rawInput.Role,
    origin: { toolCallId: spawn.id, stepIndex: 2, inputDigest: backgroundInputDigest(rawInput), timestamp: at } };
  const start = (sequence, offset, extra = {}) => ({ type: 'start', invocationNum: 0, sequence,
    conversationId: child, at: Date.parse(at) + offset, ...extra });
  const stop = (sequence, offset, extra = {}) => ({ type: 'stop', fullyIdle: true, terminationReason: 'NO_TOOL_CALL',
    executionNum: 0, sequence, conversationId: child, at: Date.parse(at) + offset, ...extra });
  f.observer.observe(turn, spawn);
  f.set({ ...state(), subagents: [metadata] });
  return { ...f, metadata, start, stop };
}

test('a second activation has its own task and source, and rejects delayed prior Stop and idle notices', async t => {
  const { observer, events, lifecycle, metadata, set, start, stop } = helperLifecycleFixture(t);
  lifecycle.push(start(1, 100), stop(2, 200, { fullyIdle: false }));
  await observer.refresh();
  assert.deepEqual(events.map(event => event.task.status), ['running']);
  lifecycle.push(stop(3, 400));
  await observer.refresh();
  assert.deepEqual(events.map(event => event.task.status), ['running', 'completed']);

  const wake = { id: 'wake-child', kind: 'other', title: 'Run send_message',
    rawInput: { Recipient: child, Message: 'Synthetic next task' }, status: 'completed', terminal: true };
  observer.observe({ id: 'parent-wake-turn', active: true, backgroundAfterStep: 3 }, wake);
  const receipt = { id: '00000000-0000-4000-8000-000000000003', timestamp: new Date(Date.parse(at) + 500).toISOString(),
    stepIndex: 4, toolCallId: wake.id, inputDigest: backgroundInputDigest(wake.rawInput) };
  set({ ...state(), subagents: [{ ...metadata, activations: [receipt] }],
    messages: [{ kind: 'subagent', subagentId: child, timestamp: new Date(Date.parse(at) + 450).toISOString(), result: 'First result' }] });
  lifecycle.push(start(4, 600), stop(5, 410));
  await observer.refresh();
  assert.deepEqual(events.filter(event => event.task.status).map(event => [event.id, event.turnId, event.task.status]), [
    [child, 'parent-spawn-turn', 'running'], [child, 'parent-spawn-turn', 'completed'],
    [child + '/run-' + receipt.id, 'parent-wake-turn', 'running'],
  ]);
  lifecycle.push(stop(6, 800));
  await observer.refresh();
  await observer.refresh();
  assert.deepEqual(events.filter(event => event.task.status).map(event => event.task.status),
    ['running', 'completed', 'running', 'completed']);
  assert.equal(events.at(-1).turnId, 'parent-wake-turn');
});

test('an unmatched Stop or a Stop before a competing hook decides cannot finish a child', async t => {
  const { observer, events, lifecycle, metadata, set, start, stop } = helperLifecycleFixture(t);
  lifecycle.push(stop(1, 30), start(2, 100, { competingStop: true }), stop(3, 200), start(4, 300, { invocationNum: 1 }));
  await observer.refresh();
  assert.deepEqual(events.map(event => event.task.status), ['running']);
  set({ ...state(), subagents: [metadata],
    messages: [{ kind: 'subagent', subagentId: child, timestamp: later, result: 'Native final result' }] });
  await observer.refresh();
  assert.deepEqual(events.map(event => event.task.status), ['running', 'completed']);
});
