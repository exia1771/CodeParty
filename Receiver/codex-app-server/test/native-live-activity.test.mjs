import test from 'node:test';
import assert from 'node:assert/strict';
import os from 'node:os';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { CodexLiveActivity } from '../src/native/live-activity.mjs';

const threadId = 'synthetic-thread', turnId = 'synthetic-turn';
const params = value => Object.defineProperties({ threadId, turnId }, Object.getOwnPropertyDescriptors(value));
const secretGetter = () => { throw new Error('SYNTHETIC_PRIVATE_GETTER_MUST_NOT_BE_READ'); };
const native = () => new NativeRuntime({ executable: process.execPath, home: os.tmpdir(), workspace: os.tmpdir(),
  token: 'SYNTHETIC_TOKEN', hubUrl: 'http://127.0.0.1:65500', log() {} });
const setup = ({ early = false, owned = true, visible = true } = {}) => {
  const runtime = native(), work = [];
  runtime.configureLiveActivity({ enabled: true, showThoughts: () => visible });
  const turn = runtime._turn(early ? null : turnId, owned);
  runtime.threads.set(threadId, { active: turn });
  runtime.on('work', event => work.push(event));
  if (!early) runtime._beginNativeTurn(threadId, turn, turnId);
  return { runtime, turn, work, live: () => work.filter(e => e.type === 'live').map(e => e.event) };
};

test('Codex adapter streams readable summary sections and aligns canonical completion on one activity', () => {
  const { runtime, live } = setup();
  runtime._notification('item/started', params({ item: { id: 'reason', type: 'reasoning' } }));
  runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'reason', summaryIndex: 0, delta: 'one' }));
  runtime._notification('item/reasoning/summaryPartAdded', params({ itemId: 'reason', summaryIndex: 1 }));
  runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'reason', summaryIndex: 1, delta: 'two' }));
  runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'reason', summaryIndex: 0, delta: ' more' }));
  assert.equal(live().at(-1).text, 'one more\n\ntwo');
  runtime._notification('item/completed', params({ item: { id: 'reason', type: 'reasoning', summary: ['canonical one', 'canonical two'],
    get content() { return secretGetter(); } } }));
  const complete = live().at(-1);
  assert.deepEqual([complete.type, complete.activity_id, complete.status, complete.text],
    ['complete', 'reason', 'completed', 'canonical one\n\ncanonical two']);
  assert.equal(live().filter(e => e.type === 'start' && e.activity_id === 'reason').length, 1);
  const before = live().length;
  runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'reason', summaryIndex: 0, get delta() { return secretGetter(); } }));
  assert.equal(live().length, before, 'an item terminal fence rejects late deltas before reading them');
});

test('empty completions preserve only the streamed summary for the matching reasoning item', () => {
  const { runtime, live } = setup();
  const delta = (itemId, summaryIndex, text) =>
    runtime._notification('item/reasoning/summaryTextDelta', params({ itemId, summaryIndex, delta: text }));
  const finish = (id, summary) => runtime._notification('item/completed', params({ item: {
    id, type: 'reasoning', summary, get content() { return secretGetter(); },
  } }));
  delta('first', 0, 'one');
  delta('second', 0, 'another');
  delta('first', 1, 'two');
  finish('second', [' ', '']);
  finish('first', []);
  finish('empty', []);
  assert.deepEqual(live().filter(e => e.type === 'complete').map(e => [e.activity_id, e.text]),
    [['second', 'another'], ['first', 'one\n\ntwo'], ['empty', '']]);
});

test('late public summaries stay separate from replies and closed empty reasoning until the turn ends', () => {
  const { runtime, live } = setup();
  runtime._notification('item/completed', params({ item: { type: 'reasoning', id: 'empty', summary: [] } }));
  runtime._notification('item/started', params({ item: { type: 'agentMessage', id: 'reply' } }));
  const delta = (itemId, summaryIndex, text) =>
    runtime._notification('item/reasoning/summaryTextDelta', params({ itemId, summaryIndex, delta: text }));
  delta('empty', 0, 'late');
  delta('reply', 0, 'one');
  delta('empty', 0, ' summary');
  delta('reply', 1, 'two');
  runtime._notification('item/completed', params({ item: { type: 'agentMessage', id: 'reply' } }));
  runtime._notification('turn/completed', { threadId, turn: { id: turnId, status: 'completed' } });
  const extra = live().filter(e => e.activity_id && !['empty', 'reply'].includes(e.activity_id));
  assert.deepEqual(extra.filter(e => e.type === 'start').map(e => e.kind), ['thought', 'thought']);
  assert.deepEqual(extra.filter(e => e.type === 'complete').map(e => [e.text, e.status]),
    [['one\n\ntwo', 'completed'], ['late summary', 'completed']]);
  assert.ok(live().filter(e => ['empty', 'reply'].includes(e.activity_id)).every(e => !e.text));
  assert.equal(live().at(-1).type, 'end');
  runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'empty', summaryIndex: 0, get delta() { return secretGetter(); } }));
});

test('delayed summaries respect visibility changes without reading hidden text', () => {
  const { runtime, live } = setup();
  runtime._notification('item/started', params({ item: { type: 'commandExecution', id: 'cmd' } }));
  runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'cmd', summaryIndex: 0, delta: 'visible' }));
  runtime.configureLiveActivity({ enabled: true, showThoughts: () => false });
  runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'cmd', summaryIndex: 0, get delta() { return secretGetter(); } }));
  runtime.configureLiveActivity({ enabled: true, showThoughts: () => true });
  runtime._notification('item/completed', params({ item: { type: 'commandExecution', id: 'cmd', status: 'completed' } }));
  assert.ok(live().filter(e => e.type === 'complete').every(e => !e.text));
});

test('hidden summaries, reply bodies, raw reasoning and progress output are never read or forwarded', () => {
  const { runtime, live } = setup({ visible: false });
  runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'hidden', summaryIndex: 0, get delta() { return secretGetter(); } }));
  runtime._notification('item/completed', params({ item: { id: 'hidden', type: 'reasoning', get summary() { return secretGetter(); }, get content() { return secretGetter(); } } }));
  runtime._notification('item/reasoning/textDelta', params({ itemId: 'raw', contentIndex: 0, get delta() { return secretGetter(); } }));
  runtime._notification('item/agentMessage/delta', params({ itemId: 'reply', get delta() { return secretGetter(); } }));
  runtime._notification('item/plan/delta', params({ itemId: 'plan', get delta() { return secretGetter(); } }));
  runtime._notification('item/started', params({ item: { id: 'cmd', type: 'commandExecution', command: 'synthetic command' } }));
  runtime._notification('item/commandExecution/outputDelta', params({ itemId: 'cmd', get delta() { return secretGetter(); } }));
  runtime._notification('item/started', params({ item: { id: 'mcp', type: 'mcpToolCall', server: 'fixture', tool: 'fixture' } }));
  runtime._notification('item/mcpToolCall/progress', params({ itemId: 'mcp', get message() { return secretGetter(); } }));
  assert.ok(live().every(e => e.text === undefined));
  assert.ok(live().some(e => e.kind === 'reply'));
  assert.ok(live().some(e => e.kind === 'plan'));
  assert.deepEqual(live().filter(e => e.type === 'pulse').map(e => e.activity_id), ['cmd', 'mcp']);
  assert.ok(live().filter(e => e.type === 'start' && ['command', 'tool'].includes(e.kind)).every(e => e.work_item_id === e.activity_id));
  assert.ok(live().filter(e => e.type === 'start' && ['thought', 'reply', 'plan'].includes(e.kind)).every(e => e.work_item_id === undefined));
});

test('only known running tools accept pulses and display deltas cannot finish the native turn', () => {
  const { runtime, turn, live } = setup();
  runtime._notification('item/commandExecution/outputDelta', params({ itemId: 'missing', delta: 'PRIVATE_OUTPUT' }));
  assert.equal(live().length, 0);
  runtime._notification('item/started', params({ item: { id: 'cmd', type: 'commandExecution', command: 'synthetic' } }));
  runtime._notification('item/commandExecution/outputDelta', params({ itemId: 'cmd', delta: 'PRIVATE_OUTPUT' }));
  runtime._notification('item/completed', params({ item: { id: 'cmd', type: 'commandExecution', status: 'completed' } }));
  runtime._notification('item/commandExecution/outputDelta', params({ itemId: 'cmd', delta: 'PRIVATE_OUTPUT' }));
  runtime._notification('item/agentMessage/delta', params({ itemId: 'reply', delta: 'PRIVATE_REPLY' }));
  assert.equal(live().filter(e => e.type === 'pulse').length, 1);
  assert.equal(turn.terminal, false); assert.equal(turn.finalAnswer, undefined);
  runtime._notification('turn/completed', { threadId, turn: { id: turnId, status: 'interrupted' } });
  assert.deepEqual([live().at(-1).type, live().at(-1).status], ['end', 'cancelled']);
  const closed = live().length;
  runtime._notification('item/agentMessage/delta', params({ itemId: 'late', delta: 'PRIVATE_REPLY' }));
  assert.equal(live().length, closed);
  assert.ok(!JSON.stringify(live()).includes('PRIVATE_'));
});

test('early live snapshots coalesce before ownership, preserve lifecycle and get delivery-ordered sequences', () => {
  const { runtime, turn, work, live } = setup({ early: true });
  runtime._notification('item/reasoning/summaryTextDelta', params({ turnId: 'foreign', itemId: 'foreign', summaryIndex: 0, delta: 'PRIVATE_FOREIGN' }));
  runtime._notification('turn/plan/updated', params({ plan: [{ step: 'Synthetic step', status: 'inProgress' }] }));
  runtime._notification('item/started', params({ item: { id: 'reason', type: 'reasoning' } }));
  for (let index = 0; index < 5000; index++) runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'reason', summaryIndex: 0, delta: 'fixed summary ' }));
  runtime._notification('item/started', params({ item: { id: 'reply', type: 'agentMessage' } }));
  runtime._notification('item/completed', params({ item: { id: 'reason', type: 'reasoning', summary: ['Canonical end'] } }));
  assert.equal(work.length, 0);
  assert.ok(turn.earlyWork.length < 10, 'thousands of deltas occupy one pending snapshot');
  assert.ok(turn.earlyLiveBytes <= 512 * 1024);
  runtime._beginNativeTurn(threadId, turn, turnId);
  assert.equal(work[0].type, 'plan');
  assert.ok(live().every((event, index) => event.sequence === index + 1));
  assert.deepEqual(live().filter(e => e.activity_id === 'reason').map(e => e.type), ['start', 'update', 'complete']);
  assert.equal(live().at(-1).text, 'Canonical end');
  assert.ok(!JSON.stringify(work).includes('PRIVATE_FOREIGN'));
  assert.deepEqual([...turn.liveReducers.keys()], [turnId]);
});

test('visibility revocation clears queued summaries, configured disable never reads them, and unconfigured legacy stays intact', () => {
  const { runtime, turn, work } = setup({ early: true });
  runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'reason', summaryIndex: 0, delta: 'SYNTHETIC_VISIBLE' }));
  runtime.configureLiveActivity({ enabled: true, showThoughts: () => false });
  assert.ok(!JSON.stringify(turn.earlyWork).includes('SYNTHETIC_VISIBLE'));
  runtime._beginNativeTurn(threadId, turn, turnId);
  assert.ok(!JSON.stringify(work).includes('SYNTHETIC_VISIBLE'));
  runtime.configureLiveActivity({ enabled: false });
  const before = work.length;
  runtime._notification('item/completed', params({ item: { id: 'disabled', type: 'reasoning', get summary() { return secretGetter(); } } }));
  assert.equal(work.length, before);
  assert.equal(turn.liveReducers.size, 0);
  const legacyRuntime = native(), legacyTurn = legacyRuntime._turn(turnId), legacyWork = [];
  legacyRuntime.threads.set(threadId, { active: legacyTurn });
  legacyRuntime.on('work', event => legacyWork.push(event));
  legacyRuntime._beginNativeTurn(threadId, legacyTurn, turnId);
  legacyRuntime._notification('item/completed', params({ item: { id: 'legacy', type: 'reasoning', summary: ['SYNTHETIC_LEGACY'] } }));
  assert.equal(legacyWork.at(-1).type, 'item'); assert.equal(legacyWork.at(-1).item.text, 'SYNTHETIC_LEGACY');
});

test('unowned and wrong native turns cannot publish or read summaries', () => {
  for (const owned of [true, false]) {
    const { runtime, live } = setup({ owned });
    runtime._notification('item/reasoning/summaryTextDelta', params({ turnId: owned ? 'foreign' : turnId,
      itemId: 'no', summaryIndex: 0, get delta() { return secretGetter(); } }));
    assert.equal(live().length, 0);
  }
});

test('source activity and summary memory remain bounded under large streams', () => {
  const emitted = [];
  const adapter = new CodexLiveActivity({ executionId: turnId, emit: event => emitted.push(event), showThoughts: () => true,
    maxItems: 4, maxTextChars: 1000 });
  for (let index = 0; index < 8; index++) adapter.observe('item/reasoning/summaryTextDelta', { itemId: String(index), summaryIndex: index, delta: 'x'.repeat(40000) });
  assert.equal(emitted.filter(e => e.type === 'start').length, 4);
  assert.ok(emitted.every(e => e.text === undefined || e.text.length <= 1000));
  adapter.end('failed'); const count = emitted.length;
  adapter.observe('item/reasoning/summaryTextDelta', { itemId: 'late', summaryIndex: 0, delta: 'late' });
  assert.equal(emitted.length, count);
});

test('confirmed long turns continue publishing past the smaller early activity budget', () => {
  const { runtime, live } = setup();
  for (let index = 0; index < 300; index++) {
    const id = `reason-${index}`;
    runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: id, summaryIndex: 0, delta: 'Synthetic' }));
    runtime._notification('item/completed', params({ item: { id, type: 'reasoning', summary: ['Synthetic final'] } }));
  }
  assert.equal(live().filter(e => e.type === 'start').length, 300);
  assert.equal(live().at(-1).activity_id, 'reason-299');
  const { runtime: earlyRuntime, turn } = setup({ early: true });
  for (let index = 0; index < 500; index++) earlyRuntime._notification('item/reasoning/summaryTextDelta',
    params({ itemId: String(index), summaryIndex: 0, delta: 'Synthetic' }));
  assert.ok(turn.earlyLiveActivities.size <= 128);
  assert.ok(turn.earlyLiveBytes <= 512 * 1024);
});

test('disable and re-enable cannot revive the same turn; a new turn starts fresh sampling', () => {
  const { runtime, turn, live } = setup();
  runtime._notification('item/reasoning/summaryTextDelta', params({ itemId: 'reason', summaryIndex: 0, delta: 'Synthetic' }));
  runtime._notification('item/completed', params({ item: { id: 'reason', type: 'reasoning', summary: ['Synthetic final'] } }));
  runtime.configureLiveActivity({ enabled: false });
  assert.equal(turn.liveDisabledForTurn, true);
  runtime.configureLiveActivity({ enabled: true, showThoughts: () => true });
  const before = live().length;
  for (const itemId of ['reason', 'new-in-same-turn']) runtime._notification('item/reasoning/summaryTextDelta',
    params({ itemId, summaryIndex: 0, get delta() { return secretGetter(); } }));
  assert.equal(live().length, before);
  const next = runtime._turn('next-turn');
  runtime.threads.set(threadId, { active: next });
  runtime._beginNativeTurn(threadId, next, 'next-turn');
  runtime._notification('item/reasoning/summaryTextDelta', params({ turnId: 'next-turn', itemId: 'reason', summaryIndex: 0, delta: 'Synthetic next' }));
  assert.ok(live().length > before);
  assert.deepEqual([live().at(-1).execution_id, live().at(-1).text], ['next-turn', 'Synthetic next']);
});

test('web search completion can refine a pending unknown action into page fetch without losing its terminal fence', () => {
  for (const type of ['openPage', 'findInPage']) {
    const { runtime, work, live } = setup();
    runtime._notification('item/started', params({ item: { id: 'web', type: 'webSearch', query: 'Synthetic', action: null } }));
    runtime._notification('item/completed', params({ item: { id: 'web', type: 'webSearch', query: 'Synthetic',
      action: { type, url: 'https://synthetic.invalid/page' } } }));
    assert.deepEqual(live().map(e => [e.type, e.activity_id, e.status]), [['start', 'web', undefined], ['complete', 'web', 'completed']]);
    assert.equal(work.filter(e => e.type === 'item').at(-1).item.kind, 'fetch');
    const before = live().length;
    runtime._notification('item/started', params({ item: { id: 'web', type: 'webSearch', action: null } }));
    runtime._notification('item/completed', params({ item: { id: 'web', type: 'webSearch', action: { type } } }));
    assert.equal(live().length, before, 'the refined activity remains closed');
  }
});
