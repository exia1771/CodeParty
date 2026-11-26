import { test } from 'node:test';
import assert from 'node:assert/strict';
import { setImmediate, setTimeout } from 'node:timers/promises';
import { CodexBackgroundCommands } from '../src/native/background-commands.mjs';

const threadId = 'route-1';
const turnId = 'turn-1';
const item = { id: 'cmd-1', type: 'commandExecution', processId: '100', command: 'synthetic command', status: 'inProgress' };
const notification = (patch = {}, params = {}) => ({ threadId, turnId, item: { ...item, ...patch }, ...params });
const turnState = () => ({ id: turnId, owned: true, terminal: false });
const terminalState = { status: 'failed', exitCode: 7, aggregatedOutput: 'synthetic result' };

function fixture(t, respond, pollMs = 10000) {
  const requests = [], events = [];
  const tracker = new CodexBackgroundCommands({ pollMs, current: id => id === threadId,
    request: (...args) => { requests.push(args); return respond(...args); }, emit: frame => events.push(frame) });
  tracker.configure(true);
  t.after(() => tracker.configure(false));
  return { tracker, requests, events };
}

test('only a matching native terminal remains a background command after the owned turn ends', async t => {
  const { tracker, requests, events } = fixture(t, async () => ({ data: [
    { itemId: item.id, processId: item.processId }, { itemId: 'wrong-process', processId: 'other' },
    { itemId: 'unknown-command', processId: '102' }, { itemId: 'foreign', processId: '100' },
  ] }));
  const turn = turnState();
  tracker.observe('item/started', notification(), turn);
  tracker.observe('item/started', notification({ id: 'foreground', processId: '101' }), turn);
  tracker.observe('item/completed', notification({ id: 'foreground', processId: '101', ...terminalState }), turn);
  tracker.observe('item/started', notification({ id: 'wrong-process' }), turn);
  tracker.observe('item/started', notification({ id: 'foreign' }, { turnId: 'foreign-turn' }), turn);
  assert.equal(requests.length, 0);
  turn.terminal = true;
  tracker.completeTurn(threadId, turn);
  await setImmediate();
  assert.deepEqual(requests.map(([method]) => method), ['thread/backgroundTerminals/list']);
  assert.deepEqual(events.map(frame => [frame.id, frame.turnId, frame.afterTurn, frame.task]), [
    ['command:cmd-1', turnId, true, { kind: 'command', status: 'running', detail: 'synthetic command' }],
  ]);
  tracker.observe('item/completed', notification({ processId: 'other', ...terminalState }));
  tracker.observe('item/completed', notification(terminalState, { turnId: 'foreign-turn' }));
  assert.equal(events.length, 1);
  tracker.observe('item/completed', notification(terminalState));
  tracker.observe('item/completed', notification(terminalState));
  assert.deepEqual(events.slice(1).map(frame => frame.task), [
    { create: false, status: 'failed', exitCode: 7, result: 'synthetic result' },
  ]);
});

test('a disappearing terminal uses an exact saved result or leaves its status unknown', async t => {
  for (const saved of [true, false]) {
    let listed = false;
    const { tracker, requests, events } = fixture(t, async method => {
      if (method === 'thread/items/read') return { data: [
        { turnId, item: { ...item, ...terminalState, processId: saved ? item.processId : 'wrong' } },
      ] };
      if (listed) return { data: [] };
      listed = true;
      return { data: [{ itemId: item.id, processId: item.processId }] };
    }, 5);
    const turn = turnState();
    tracker.observe('item/started', notification(), turn);
    turn.terminal = true;
    tracker.completeTurn(threadId, turn);
    const deadline = Date.now() + 2000;
    while (events.length < 2 && Date.now() < deadline) await setTimeout(10);
    assert.deepEqual(requests.at(-1)?.slice(0, 2), ['thread/items/read', { threadId, turnId, itemIds: [item.id] }]);
    assert.deepEqual(events.map(frame => frame.task.status), ['running', saved ? 'failed' : 'unknown']);
    if (!saved) {
      tracker.observe('item/completed', notification(terminalState));
      assert.equal(events.at(-1).task.status, 'failed');
    }
  }
});

test('a late command result cannot publish when background observation is revoked', async t => {
  const requested = Promise.withResolvers();
  const { tracker, events, requests } = fixture(t, () => requested.promise);
  const turn = turnState();
  tracker.observe('item/started', notification(), turn);
  turn.terminal = true;
  tracker.completeTurn(threadId, turn);
  assert.equal(requests.length, 1);
  tracker.observe('item/completed', notification(terminalState));
  tracker.configure(false);
  tracker.configure(true);
  requested.resolve({ data: [{ itemId: item.id, processId: item.processId }] });
  await setImmediate();
  assert.deepEqual(events, []);
});
