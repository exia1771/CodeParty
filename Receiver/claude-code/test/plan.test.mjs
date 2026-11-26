import test from 'node:test';
import assert from 'node:assert/strict';
import { ClaudePlan } from '../src/native/plan.mjs';

const create = (plan, id = '1', text = 'Inspect code') => plan.apply('TaskCreate', { subject: 'requested' }, { task: { id, subject: text } });
const update = (plan, taskId, from, to) => plan.apply('TaskUpdate', { taskId, status: to }, {
  success: true, taskId, updatedFields: [to === 'deleted' ? 'deleted' : 'status'], statusChange: { from, to },
});
const task = (id, subject, status = 'pending') => ({ id, subject, status });

test('Task tools create, advance, recover a rename, and delete verified native tasks', () => {
  const plan = new ClaudePlan();
  assert.deepEqual(create(plan), [{ text: 'Inspect code', status: 'pending' }]);
  assert.deepEqual(update(plan, '1', 'pending', 'in_progress'), [{ text: 'Inspect code', status: 'in_progress' }]);
  assert.equal(plan.apply('TaskUpdate', { taskId: '1', subject: 'requested rename' }, {
    success: true, taskId: '1', updatedFields: ['subject'],
  }), null, 'a hook-modifiable input does not prove the actual saved title');
  assert.deepEqual(plan.apply('TaskGet', { taskId: '1' }, { task: task('1', 'Actual saved rename', 'in_progress') }),
    [{ text: 'Actual saved rename', status: 'in_progress' }]);
  assert.deepEqual(update(plan, '1', 'in_progress', 'completed'), [{ text: 'Actual saved rename', status: 'completed' }]);
  assert.deepEqual(update(plan, '1', 'completed', 'deleted'), []);
});

test('TaskList replaces a complete native list while an unidentified missing TaskGet stays conservative', () => {
  const plan = new ClaudePlan();
  const list = { tasks: [task('7', 'Build', 'completed'), task('8', 'Review', 'in_progress')] };
  assert.deepEqual(plan.apply('TaskList', {}, list), [{ text: 'Build', status: 'completed' }, { text: 'Review', status: 'in_progress' }]);
  assert.equal(plan.apply('TaskList', {}, list), null);
  assert.equal(plan.apply('TaskGet', { taskId: '7' }, { task: null }), null);
  assert.deepEqual(plan.apply('TaskList', {}, { tasks: [list.tasks[1]] }), [{ text: 'Review', status: 'in_progress' }]);
  assert.deepEqual(plan.apply('TaskList', {}, { tasks: [] }), []);
});

test('failed, mismatched, unknown and unconfirmed updates cannot invent a successful plan', () => {
  const plan = new ClaudePlan();
  create(plan);
  for (const output of [
    { success: false, taskId: '1', updatedFields: [], error: 'Synthetic failure' },
    { success: true, taskId: 'other', updatedFields: ['status'], statusChange: { from: 'pending', to: 'completed' } },
    { success: true, taskId: '1', updatedFields: ['status'] },
    { success: true, taskId: '1', updatedFields: ['status'], statusChange: { from: 'pending', to: 'unsupported' } },
  ]) assert.equal(plan.apply('TaskUpdate', { taskId: '1', status: 'completed' }, output), null);
  assert.equal(update(plan, 'unknown', 'pending', 'completed'), null);
  assert.equal(plan.apply('TaskCreate', { subject: 'requested' }, 'Task #1 created'), null);
  assert.equal(plan.apply('TaskCreate', { subject: 'requested' }, {}), null);
  assert.equal(plan.apply('TaskGet', { taskId: '1' }, { task: task('other', 'Wrong task') }), null);
  assert.equal(plan.apply('TaskList', {}, { tasks: [task('1', 'Inspect code')] }), null, 'failed updates preserved the pending task');
});

test('malformed snapshots are atomic and creation replay does not reset verified progress', () => {
  const plan = new ClaudePlan();
  create(plan); update(plan, '1', 'pending', 'completed');
  assert.equal(create(plan), null);
  for (const tasks of [
    [task('2', 'Valid'), task('3', '', 'pending')],
    [task('2', 'First'), task('2', 'Duplicate')],
    [task('2', 'Wrong status', 'deleted')],
    [task('invalid\n', 'Wrong identifier')],
  ]) assert.equal(plan.apply('TaskList', {}, { tasks }), null);
  assert.equal(plan.apply('TaskList', {}, { tasks: [task('1', 'Inspect code', 'completed')] }), null);
});

test('TodoWrite uses the actual newTodos result and can clear or switch plan vocabulary', () => {
  const plan = new ClaudePlan();
  create(plan);
  const actual = { oldTodos: [], newTodos: [{ content: 'Actual hook-adjusted todo', status: 'in_progress', activeForm: 'Checking' }] };
  assert.deepEqual(plan.apply('TodoWrite', { todos: [{ content: 'Requested todo', status: 'completed' }] }, actual),
    [{ text: 'Actual hook-adjusted todo', status: 'in_progress' }]);
  assert.equal(plan.apply('TodoWrite', { todos: [] }, {}), null);
  assert.equal(plan.apply('TodoWrite', {}, { oldTodos: [], newTodos: [{ content: 'Invalid', status: 'unknown' }] }), null);
  assert.deepEqual(plan.apply('TodoWrite', {}, { oldTodos: actual.newTodos, newTodos: [] }), []);
  assert.deepEqual(create(plan, '2', 'Native Task'), [{ text: 'Native Task', status: 'pending' }]);
});

test('plan state and returned arrays stay independent across sessions and reset', () => {
  const first = new ClaudePlan(), second = new ClaudePlan();
  const result = create(first); result[0].text = 'Caller mutation';
  assert.equal(create(first), null);
  assert.equal(update(second, '1', 'pending', 'completed'), null);
  first.reset();
  assert.equal(update(first, '1', 'pending', 'completed'), null);
  assert.deepEqual(create(first), [{ text: 'Inspect code', status: 'pending' }]);
});

test('task count and displayed text are bounded without accepting partial malformed state', () => {
  const plan = new ClaudePlan();
  const tasks = Array.from({ length: 500 }, (_, n) => task(String(n), `Task ${n}`));
  assert.equal(plan.apply('TaskList', {}, { tasks }).length, 500);
  assert.equal(create(plan, 'overflow'), null);
  assert.equal(plan.apply('TaskList', {}, { tasks: [...tasks, task('overflow', 'Overflow')] }), null);
  assert.equal(plan.apply('TaskList', {}, { tasks }), null);
  const textPlan = new ClaudePlan();
  const result = create(textPlan, '1', 'Line 1\n\t' + '😀'.repeat(400));
  assert.ok(result[0].text.length <= 500);
  assert.equal(result[0].text.isWellFormed(), true);
  assert.doesNotMatch(result[0].text, /[\n\t]/);
});
