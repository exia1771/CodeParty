import { test } from 'node:test';
import assert from 'node:assert/strict';
import { WorkLog } from '../../common/work-log.mjs';
import { secretRedactor } from '../../common/secret-redaction.mjs';
import { msg } from '../../common/locale.mjs';
import { LiveWorkActivity, parseLiveActivity, supportsLiveActivity } from '../src/live-activity.mjs';

const token = '00000000-0000-4000-8000-000000000001';
const items = work => work.snapshot().steps.flatMap(s => s.items).concat(work.snapshot().unplanned_activity?.items ?? []);
function harness({ plan = true, showThoughts = true } = {}) {
  let now = 1000;
  const work = new WorkLog({ now: () => ++now, showThoughts, unplannedActivity: true,
    redact: secretRedactor(['SYNTHETIC_SECRET']) });
  work.ensureSession('synthetic-session', 'synthetic');
  if (plan) work.setPlan([{ text: 'Synthetic step', status: 'in_progress' }]);
  return { work, live: new LiveWorkActivity(work, token, { secrets: ['SYNTHETIC_SECRET'] }) };
}
const start = (revision = 1, attemptId = 'attempt-1') => ({ type: 'start', revision, attemptId, turn: 1, step: 1 });
const delta = (revision, phase, text) => ({ type: 'delta', revision, attemptId: 'attempt-1', phase, ...(text !== undefined ? { text } : {}) });
const end = (revision, outcome = 'committed') => ({ type: 'end', revision, attemptId: 'attempt-1', outcome });

test('live generation updates before commit, preserves reasoning once, and separates tool preparation from execution', () => {
  const { work, live } = harness();
  live.apply(start());
  live.apply(delta(2, 'reasoning', 'Synthetic '));
  const before = work.revision;
  live.apply(delta(3, 'reasoning', 'SYNTHETIC_SECRET reasoning.'));
  assert.ok(work.revision > before);
  assert.equal(items(work).find(i => i.kind === 'thought').status, 'running');
  assert.equal(items(work).find(i => i.kind === 'thought').text, 'Synthetic [REDACTED] reasoning.');
  live.apply(delta(4, 'text'));
  live.apply({ ...delta(5, 'tool'), toolName: 'bash' });
  live.apply(end(6));
  assert.ok(items(work).every(i => i.status === 'completed'));
  assert.equal(items(work).filter(i => i.kind === 'thought').length, 1);
  assert.ok(items(work).some(i => i.kind === 'tool' && i.title === msg('生成回复', 'Generating reply')));
  assert.ok(items(work).some(i => i.kind === 'tool' && i.title.includes('bash')));
  assert.ok(!items(work).some(i => i.kind === 'command' || i.command));
});

test('hidden thoughts still show activity without exposing reasoning text', () => {
  for (const options of [{ showThoughts: false }, { plan: false, showThoughts: false }]) {
    const { work, live } = harness(options);
    live.apply(start()); live.apply(delta(2, 'reasoning', 'SYNTHETIC_PRIVATE_REASONING'));
    assert.ok(items(work).some(i => i.status === 'running'));
    assert.ok(!JSON.stringify(work.snapshot()).includes('SYNTHETIC_PRIVATE_REASONING'));
    assert.ok(!JSON.stringify(work.persisted()).includes('SYNTHETIC_PRIVATE_REASONING'));
    live.finish('completed');
    assert.ok(items(work).every(i => i.status !== 'running'));
  }
});

test('no-plan generation retains streamed and canonical-only readable summaries', () => {
  for (const stream of [true, false]) {
    const { work, live } = harness({ plan: false });
    live.apply(start());
    if (stream) live.apply(delta(2, 'reasoning', 'Synthetic streamed summary'));
    live.apply({ ...end(3), eventType: 'assistant/message', text: 'Synthetic final summary' });
    const thoughts = items(work).filter(item => item.kind === 'thought');
    assert.equal(thoughts.length, 1);
    assert.equal(thoughts[0].text, 'Synthetic final summary');
    assert.equal(thoughts[0].status, 'completed');
    assert.equal(work.snapshot().plan.length, 0);
  }
});

test('attempt/revision fences and prompt finalization reject stale or late activity', () => {
  const { work, live } = harness();
  live.apply(start()); live.apply(delta(2, 'reasoning', 'A'));
  const before = work.revision;
  assert.equal(live.apply(delta(2, 'reasoning', 'duplicate')), false);
  assert.equal(live.apply({ ...delta(3, 'reasoning', 'wrong'), attemptId: 'other' }), false);
  assert.equal(work.revision, before);
  live.apply(end(4, 'abandoned'));
  assert.equal(live.apply(delta(5, 'reasoning', 'after-end')), false);
  live.apply(start(6, 'attempt-2'));
  live.finish('cancelled');
  const closed = work.revision;
  assert.equal(live.apply(start(7, 'attempt-3')), false);
  assert.equal(work.revision, closed);
  assert.ok(items(work).every(i => i.status !== 'running'));
});

test('committed reasoning reconciles the same stable item even when ACP closes thoughts or executes tools', () => {
  const { work, live } = harness();
  live.apply(start()); live.apply(delta(2, 'reasoning', 'initial'));
  work.closeThought();
  work.item('synthetic-command', { kind: 'command', status: 'running', title: 'Synthetic command' });
  live.apply(delta(3, 'reasoning', ' transient'));
  live.apply({ ...end(4), eventType: 'assistant/message', text: 'initial canonical complete tail' });
  const thoughts = items(work).filter(i => i.kind === 'thought');
  assert.equal(thoughts.length, 1);
  assert.equal(thoughts[0].text, 'initial canonical complete tail');
  assert.equal(thoughts[0].status, 'completed');
  assert.equal(live.apply(delta(5, 'reasoning', 'late')), false);
});

test('a credential split across streamed deltas is withheld until WorkLog can redact it', () => {
  const { work, live } = harness();
  live.apply(start());
  live.apply(delta(2, 'reasoning', 'safe SYNTHETIC_SE'));
  assert.equal(items(work).find(i => i.kind === 'thought').text, 'safe ');
  assert.ok(!JSON.stringify(work.persisted()).includes('SYNTHETIC_SE'));
  live.apply(delta(3, 'reasoning', 'CRET remains hidden'));
  assert.equal(items(work).find(i => i.kind === 'thought').text, 'safe [REDACTED] remains hidden');
  live.apply({ ...end(4), eventType: 'assistant/message', text: 'safe SYNTHETIC_SECRET remains hidden' });
  assert.equal(items(work).find(i => i.kind === 'thought').text, 'safe [REDACTED] remains hidden');
});

test('native display parser selects only bounded fields and rejects unsafe or unknown frames', () => {
  const frame = update => ({ event: 'activity', sessionId: 'synthetic', token, update });
  const parsed = parseLiveActivity(frame({ ...delta(2, 'reasoning', 'synthetic'), rawInput: 'PRIVATE', usage: 'PRIVATE' }));
  assert.deepEqual(parsed.update, delta(2, 'reasoning', 'synthetic'));
  for (const value of [
    { ...frame(start()), token: 'wrong' }, frame({ ...start(), turn: -1 }),
    frame({ ...delta(2, 'text'), text: 'PRIVATE_REPLY' }),
    frame({ ...delta(2, 'tool'), text: 'PRIVATE_ARGUMENTS' }),
    frame(delta(2, 'reasoning', 'x'.repeat(32769))),
    frame({ ...delta(2, 'tool'), toolName: 'bad\nname' }), frame(end(3, 'unknown')),
    frame({ ...end(3), text: 'PRIVATE' }), frame({ ...end(3, 'abandoned'), eventType: 'assistant/message', text: 'PRIVATE' }),
  ]) assert.equal(parseLiveActivity(value), null);
  assert.equal(supportsLiveActivity('0.2.2-rc.1'), true);
  assert.equal(supportsLiveActivity('0.2.1-rc.2'), false);
});
