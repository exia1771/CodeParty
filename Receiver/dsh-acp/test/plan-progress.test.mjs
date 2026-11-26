// Bounded long-turn plan progress reminder. Fixed synthetic session events only:
// no native model, no prompts and no Hub data.
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  PLAN_PROGRESS_MAX_REMINDERS, PLAN_PROGRESS_TOOL_THRESHOLD, PlanProgressTracker,
  canonicalTodos, planSignature, planUnfinished,
} from '../src/acp/plan-progress.mjs';

const session = { id: 'synthetic-session' };
const todo = (content, status) => ({ content, status });
const start = (turn = 1) => ({ type: 'turn/start', data: { turn } });
const write = todos => ({ type: 'todo/write', data: { todos } });
const result = (turn = 1) => ({ type: 'tool/result', data: { turn, step: 1 } });

function feed(tracker, count, turn = 1) {
  for (let index = 0; index < count; index += 1) tracker.observe(session, result(turn));
}

test('no plan, unfinished-only plan and completed plan stay silent', () => {
  const tracker = new PlanProgressTracker();
  tracker.observe(session, start());
  feed(tracker, PLAN_PROGRESS_TOOL_THRESHOLD + 5);
  assert.equal(tracker.peek(session, 1), null);

  tracker.observe(session, write([todo('one', 'completed'), todo('two', 'pending')]));
  feed(tracker, PLAN_PROGRESS_TOOL_THRESHOLD - 1);
  assert.equal(tracker.peek(session, 1), null, 'threshold is not reached yet');
  tracker.observe(session, result());
  assert.ok(tracker.peek(session, 1));

  tracker.observe(session, write([todo('one', 'completed'), todo('two', 'completed')]));
  assert.equal(tracker.peek(session, 1), null, 'a fully completed plan stops reminders');
});

test('one reminder per threshold, at most three per turn, then silence', () => {
  const tracker = new PlanProgressTracker();
  tracker.observe(session, start());
  tracker.observe(session, write([todo('one', 'in_progress'), todo('two', 'pending')]));
  let reminders = 0;
  for (let round = 0; round < 6; round += 1) {
    feed(tracker, PLAN_PROGRESS_TOOL_THRESHOLD);
    while (tracker.peek(session, 1)) {
      reminders += 1;
      tracker.consume(session, 1);
      assert.equal(tracker.peek(session, 1), null, 'one reminder per tool batch');
    }
  }
  assert.equal(reminders, PLAN_PROGRESS_MAX_REMINDERS);
});

test('re-writing the same list cannot reset the counter; a real change can', () => {
  const tracker = new PlanProgressTracker();
  tracker.observe(session, start());
  tracker.observe(session, write([todo('one', 'in_progress'), todo('two', 'pending')]));
  feed(tracker, PLAN_PROGRESS_TOOL_THRESHOLD - 1);
  tracker.observe(session, write([todo('one', 'in_progress'), todo('two', 'pending')]));
  feed(tracker, 1);
  assert.ok(tracker.peek(session, 1), 'identical rewrite kept the count');

  tracker.consume(session, 1);
  feed(tracker, PLAN_PROGRESS_TOOL_THRESHOLD - 1);
  tracker.observe(session, write([todo('one', 'completed'), todo('two', 'in_progress')]));
  feed(tracker, 1);
  assert.equal(tracker.peek(session, 1), null, 'a real plan change restarts counting');
  feed(tracker, PLAN_PROGRESS_TOOL_THRESHOLD - 1);
  assert.ok(tracker.peek(session, 1));
});

test('a new turn resets the budget and stale turns never remind', () => {
  const tracker = new PlanProgressTracker();
  tracker.observe(session, start(1));
  tracker.observe(session, write([todo('one', 'in_progress')]));
  feed(tracker, PLAN_PROGRESS_TOOL_THRESHOLD);
  assert.ok(tracker.peek(session, 1));
  assert.equal(tracker.peek(session, 2), null, 'another turn cannot spend this reminder');
  tracker.consume(session, 1);

  tracker.observe(session, start(2));
  tracker.observe(session, write([todo('one', 'in_progress')]));
  feed(tracker, PLAN_PROGRESS_TOOL_THRESHOLD, 1);
  assert.equal(tracker.peek(session, 2), null, 'tool results from the previous turn do not count');
  feed(tracker, PLAN_PROGRESS_TOOL_THRESHOLD, 2);
  assert.ok(tracker.peek(session, 2));
});

test('replayed native events never inflate the tool budget', () => {
  const tracker = new PlanProgressTracker();
  tracker.observe(session, { ...start(1), seq: 1 });
  tracker.observe(session, { ...write([todo('one', 'in_progress')]), seq: 2 });
  for (let index = 0; index < PLAN_PROGRESS_TOOL_THRESHOLD; index += 1) {
    tracker.observe(session, { ...result(1), seq: 10 + index });
  }
  // The same sequence numbers replayed must not count again.
  for (let index = 0; index < PLAN_PROGRESS_TOOL_THRESHOLD; index += 1) {
    tracker.observe(session, { ...result(1), seq: 10 + index });
  }
  assert.ok(tracker.peek(session, 1));
  tracker.consume(session, 1);
  for (let index = 0; index < PLAN_PROGRESS_TOOL_THRESHOLD; index += 1) {
    tracker.observe(session, { ...result(1), seq: 10 + index });
  }
  assert.equal(tracker.peek(session, 1), null, 'a replayed batch cannot trigger another reminder');
});

test('canonical plan values reject malformed lists and ignore unknown ordering tricks', () => {
  assert.equal(canonicalTodos([]), null);
  assert.equal(canonicalTodos([todo('one', 'unknown')]), null);
  assert.equal(canonicalTodos([todo('   ', 'pending')]), null);
  assert.equal(planUnfinished(null), false);
  assert.equal(planUnfinished([todo('one', 'completed')]), false);
  assert.equal(planUnfinished([todo('one', 'completed'), todo('two', 'pending')]), true);
  assert.equal(planSignature(canonicalTodos([todo('one', 'in_progress')])), planSignature(canonicalTodos([todo('one', 'in_progress')])));
  assert.notEqual(planSignature(canonicalTodos([todo('one', 'in_progress')])), planSignature(canonicalTodos([todo('one', 'completed')])));
});
