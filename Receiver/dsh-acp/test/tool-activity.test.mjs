import { test } from 'node:test';
import assert from 'node:assert/strict';
import { ToolActivity, toolKind } from '../src/tool-activity.mjs';

const T0 = new Date('2026-10-24T01:00:00.000Z');
const at = offsetMs => new Date(T0.getTime() + offsetMs);
const note = (activity, toolCallId, kind, status, offsetMs) =>
  activity.note({ toolCallId, kind, status }, at(offsetMs));

test('ACP tool kinds map to the fixed coarse categories and never guess from a title', () => {
  assert.equal(toolKind('execute'), 'shell');
  assert.equal(toolKind('read'), 'file_read');
  assert.equal(toolKind('edit'), 'file_write');
  assert.equal(toolKind('delete'), 'file_write');
  assert.equal(toolKind('move'), 'file_write');
  assert.equal(toolKind('search'), 'search');
  assert.equal(toolKind('fetch'), 'network');
  assert.equal(toolKind('think'), 'other');
  assert.equal(toolKind('switch_mode'), 'other');
  assert.equal(toolKind('other'), 'other');
  // A real tool outside the known table is still a tool: other, not unknown.
  assert.equal(toolKind('custom_tool'), 'other');
  // A missing category is unknown, which is not the same statement as other.
  assert.equal(toolKind(undefined), 'unknown');
  assert.equal(toolKind(null), 'unknown');
  assert.equal(toolKind(''), 'unknown');
  assert.equal(toolKind(7), 'unknown');
});

test('each tool call id counts once and repeated updates only refine it', () => {
  const activity = new ToolActivity();
  activity.beginTurn();
  note(activity, 'a', 'execute', 'pending', 0);
  note(activity, 'a', 'execute', 'in_progress', 10);
  note(activity, 'a', 'execute', 'completed', 20);
  note(activity, 'a', 'execute', 'completed', 30);
  const snapshot = activity.snapshot();
  assert.equal(snapshot.calls, 1);
  assert.equal(snapshot.failed, 0);
  assert.deepEqual(snapshot.last, { kind: 'shell', status: 'completed', durationMs: 20 });
  assert.equal(snapshot.totalMs, 20);
});

test('a failed call is counted once even when the failure is repeated', () => {
  const activity = new ToolActivity();
  activity.beginTurn();
  note(activity, 'a', 'read', 'pending', 0);
  note(activity, 'a', 'read', 'failed', 5);
  note(activity, 'a', 'read', 'failed', 8);
  note(activity, 'b', 'read', 'failed', 9);
  const snapshot = activity.snapshot();
  assert.equal(snapshot.calls, 2);
  assert.equal(snapshot.failed, 2);
  // The first call was observed running for 5 ms; the second was first seen already
  // failed, so its own duration is unknown (and not a fake 0).
  assert.equal(snapshot.totalMs, 5);
  assert.deepEqual(snapshot.last, { kind: 'file_read', status: 'failed', durationMs: null });
});

test('active is the most recently started running tool and last the latest finished one', () => {
  const activity = new ToolActivity();
  activity.beginTurn();
  note(activity, 'a', 'execute', 'in_progress', 0);
  note(activity, 'b', 'read', 'pending', 10);
  let snapshot = activity.snapshot();
  assert.deepEqual(snapshot.active, { kind: 'file_read', since: at(10) });
  assert.equal(snapshot.last, null);

  // When the newer call ends, the first one is still running: it becomes active again.
  note(activity, 'b', 'read', 'completed', 20);
  snapshot = activity.snapshot();
  assert.deepEqual(snapshot.active, { kind: 'shell', since: at(0) });
  assert.deepEqual(snapshot.last, { kind: 'file_read', status: 'completed', durationMs: 10 });
  assert.equal(snapshot.totalMs, 10);

  // Ending the turn clears active even if no terminal frame ever arrived.
  activity.finishTurn();
  assert.equal(activity.snapshot().active, null);
  assert.equal(activity.snapshot().calls, 2);
});

test('durations add up per call; a call first seen finished has an unknown duration', () => {
  const activity = new ToolActivity();
  activity.beginTurn();
  note(activity, 'a', 'execute', 'pending', 0);
  note(activity, 'a', 'execute', 'completed', 800);
  note(activity, 'b', 'search', 'completed', 900);
  const snapshot = activity.snapshot();
  assert.equal(snapshot.calls, 2);
  assert.equal(snapshot.totalMs, 800, 'a call first seen completed contributes no fake interval');
  assert.deepEqual(snapshot.last, { kind: 'search', status: 'completed', durationMs: null });
});

test('a cancelled tool ends with cancelled, not completed, and is not a failure', () => {
  const activity = new ToolActivity();
  activity.beginTurn();
  note(activity, 'a', 'fetch', 'in_progress', 0);
  note(activity, 'a', 'fetch', 'cancelled', 40);
  const snapshot = activity.snapshot();
  assert.deepEqual(snapshot.last, { kind: 'network', status: 'cancelled', durationMs: 40 });
  assert.equal(snapshot.failed, 0);
});

test('a new turn starts from zero and an unknown kind can be refined by a later update', () => {
  const activity = new ToolActivity();
  activity.beginTurn();
  note(activity, 'a', undefined, 'in_progress', 0);
  assert.deepEqual(activity.snapshot().active, { kind: 'unknown', since: at(0) });
  note(activity, 'a', 'edit', 'in_progress', 5);
  assert.deepEqual(activity.snapshot().active, { kind: 'file_write', since: at(0) });
  note(activity, 'a', 'edit', 'completed', 15);
  assert.deepEqual(activity.snapshot().last, { kind: 'file_write', status: 'completed', durationMs: 15 });

  activity.beginTurn();
  assert.deepEqual(activity.snapshot(), { calls: 0, failed: 0, totalMs: 0, active: null, last: null });
});

test('nothing is collected before a turn starts, and reset makes the route empty again', () => {
  const activity = new ToolActivity();
  note(activity, 'a', 'execute', 'completed', 0);
  assert.equal(activity.snapshot(), null, 'a frame we cannot prove complete is not reported');
  activity.beginTurn();
  note(activity, 'a', 'execute', 'pending', 1);
  activity.reset();
  assert.equal(activity.snapshot(), null);
});

test('the snapshot never carries a title, arguments, command or result', () => {
  const activity = new ToolActivity();
  activity.beginTurn();
  activity.note({
    toolCallId: 'a',
    kind: 'execute',
    status: 'in_progress',
    title: 'FAKE-TOOL-TITLE-丁',
    rawInput: { command: 'FAKE-COMMAND-丙', path: 'D:/fake/secret' },
    content: [{ type: 'text', text: 'FAKE-RESULT-乙' }],
  }, at(0));
  const snapshot = activity.snapshot();
  assert.deepEqual(Object.keys(snapshot).sort(), ['active', 'calls', 'failed', 'last', 'totalMs']);
  const text = JSON.stringify(snapshot);
  for (const secret of ['FAKE-TOOL-TITLE-丁', 'FAKE-COMMAND-丙', 'D:/fake/secret', 'FAKE-RESULT-乙']) {
    assert.ok(!text.includes(secret), `leaked ${secret}`);
  }
});
