import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { LiveActivity, StreamingText, safeStreamingText } from '../live-activity.mjs';
import { WorkLog, WorkSync } from '../work-log.mjs';
import { secretRedactor } from '../secret-redaction.mjs';

const items = work => work.snapshot().steps.flatMap(step => step.items).concat(work.snapshot().unplanned_activity?.items ?? []);
function fixture({ plan = true, showThoughts = true, maxItems } = {}) {
  let clock = 1000, sequence = 0;
  const work = new WorkLog({ now: () => ++clock, showThoughts, unplannedActivity: true, redact: secretRedactor(['SYNTHETIC_SECRET']) });
  work.ensureSession('synthetic-session', 'native-session');
  if (plan) work.setPlan([{ text: 'Synthetic step', status: 'in_progress' }]);
  const live = new LiveActivity(work, 'execution-1', { secrets: ['SYNTHETIC_SECRET'], maxItems });
  const emit = (type, fields = {}) => live.apply({ version: 1, execution_id: 'execution-1', sequence: ++sequence, type, ...fields });
  return { live, work, emit };
}

test('one stable activity streams bounded snapshots then reconciles canonical completion without duplicate text', () => {
  const { work, emit } = fixture();
  emit('start', { activity_id: 'reasoning', kind: 'thought' });
  emit('update', { activity_id: 'reasoning', text: 'safe SYNTHETIC_SE' });
  assert.equal(items(work)[0].text, 'safe ');
  emit('update', { activity_id: 'reasoning', text: 'safe SYNTHETIC_SECRET is hidden' });
  assert.equal(items(work)[0].text, 'safe [REDACTED] is hidden');
  work.closeThought();
  emit('complete', { activity_id: 'reasoning', status: 'completed', text: 'Canonical final summary' });
  emit('update', { activity_id: 'reasoning', text: 'late' });
  assert.equal(items(work).length, 1);
  assert.equal(items(work)[0].text, 'Canonical final summary');
  assert.equal(items(work)[0].status, 'completed');
});

test('tool progress touches only a registered active execution and cannot declare a missing completion successful', () => {
  const { work, emit } = fixture();
  assert.equal(emit('pulse', { activity_id: 'unknown' }), false);
  work.item('command', { kind: 'command', command: 'synthetic command', status: 'running' });
  emit('start', { activity_id: 'command', kind: 'command', work_item_id: 'command' });
  const before = work.revision;
  assert.ok(emit('pulse', { activity_id: 'command' }));
  assert.ok(work.revision > before);
  assert.equal(items(work)[0].command, 'synthetic command');
  emit('start', { activity_id: 'reply', kind: 'reply' });
  assert.equal(emit('pulse', { activity_id: 'reply' }), false);
  emit('end', { status: 'completed' });
  assert.ok(items(work).every(item => item.status === 'unknown'));
  assert.equal(emit('start', { activity_id: 'after-end', kind: 'reply' }), false);
});

test('linked live activity preserves a canonical tool classification refined during execution', () => {
  const { work, emit } = fixture();
  emit('start', { activity_id: 'web', kind: 'search', work_item_id: 'canonical-web', title: 'Outdated search classification' });
  work.item('canonical-web', { kind: 'fetch', title: 'Synthetic open page', status: 'completed' });
  emit('complete', { activity_id: 'web', status: 'completed' });
  emit('end', { status: 'completed' });
  assert.equal(items(work).length, 1);
  assert.equal(items(work)[0].kind, 'fetch');
  assert.equal(items(work)[0].title, 'Synthetic open page');
});

test('revoking thought text advances the shared snapshot revision without a native update', () => {
  const { work, emit } = fixture();
  emit('start', { activity_id: 'reason', kind: 'thought' });
  emit('update', { activity_id: 'reason', text: 'Synthetic visible summary' });
  const revision = work.revision;
  work.showThoughts = false;
  assert.ok(work.revision > revision);
  assert.ok(!JSON.stringify(work.snapshot()).includes('Synthetic visible summary'));
});

test('version, execution, sequence, terminal IDs and item cap prevent stale activity from reopening', () => {
  const { live, work, emit } = fixture({ maxItems: 1 });
  emit('start', { activity_id: 'one', kind: 'reply' });
  const unchanged = work.revision;
  for (const event of [
    { version: 2, execution_id: 'execution-1', sequence: 2, type: 'update', activity_id: 'one' },
    { version: 1, execution_id: 'foreign', sequence: 2, type: 'update', activity_id: 'one' },
    { version: 1, execution_id: 'execution-1', sequence: 1, type: 'update', activity_id: 'one' },
    { version: 1, execution_id: 'execution-1', sequence: 2, type: 'update', activity_id: 'one', rawOutput: 'PRIVATE' },
  ]) assert.equal(live.apply(event), false);
  assert.equal(work.revision, unchanged);
  emit('complete', { activity_id: 'one', status: 'completed' });
  assert.equal(emit('start', { activity_id: 'two', kind: 'reply' }), false);
  assert.equal(emit('start', { activity_id: 'one', kind: 'reply' }), false);
  assert.equal(emit('complete', { activity_id: 'one', status: 'failed' }), false);
  assert.equal(items(work)[0].status, 'completed');
});

test('two executions may reuse a native generation ID without mutating past session activity', () => {
  const { work, emit } = fixture();
  emit('start', { activity_id: 'reused', kind: 'thought' });
  emit('complete', { activity_id: 'reused', status: 'completed', text: 'First execution' });
  emit('end', { status: 'completed' });
  const next = new LiveActivity(work, 'execution-2');
  next.apply({ version: 1, execution_id: 'execution-2', sequence: 1, type: 'start', activity_id: 'reused', kind: 'thought' });
  next.apply({ version: 1, execution_id: 'execution-2', sequence: 2, type: 'update', activity_id: 'reused', text: 'Second execution' });
  assert.equal(items(work).length, 2);
  assert.deepEqual(items(work).map(item => [item.status, item.text]), [['completed', 'First execution'], ['running', 'Second execution']]);
  assert.notEqual(items(work)[0].id, items(work)[1].id);
});

test('hidden reasoning contains metadata only and replies never accept display text', () => {
  for (const options of [{ showThoughts: false }, { plan: false, showThoughts: false }]) {
    const { work, emit } = fixture(options);
    emit('start', { activity_id: 'reason', kind: 'thought' });
    emit('update', { activity_id: 'reason', text: 'SYNTHETIC_PRIVATE_REASONING' });
    assert.ok(items(work).some(item => item.status === 'running'));
    assert.ok(!JSON.stringify(work.persisted()).includes('SYNTHETIC_PRIVATE_REASONING'));
  }
  const { work, emit } = fixture();
  emit('start', { activity_id: 'reply', kind: 'reply' });
  assert.equal(emit('update', { activity_id: 'reply', text: 'PRIVATE_REPLY' }), false);
  emit('complete', { activity_id: 'reply', status: 'completed' });
  assert.ok(!JSON.stringify(work.snapshot()).includes('PRIVATE_REPLY'));
});

test('reasoning started before a plan retains its summary and identity in unplanned activity', () => {
  const { work, emit } = fixture({ plan: false });
  emit('start', { activity_id: 'reason', kind: 'thought' });
  emit('update', { activity_id: 'reason', text: 'Synthetic early summary' });
  const first = items(work)[0];
  assert.equal(first.kind, 'thought');
  assert.equal(first.text, 'Synthetic early summary');
  work.setPlan([{ text: 'Synthetic later plan', status: 'in_progress' }]);
  emit('complete', { activity_id: 'reason', status: 'completed', text: 'Synthetic final summary' });
  assert.equal(work.snapshot().steps.length, 0);
  const final = work.snapshot().unplanned_activity.items;
  assert.equal(final.length, 1);
  assert.equal(final[0].id, first.id);
  assert.equal(final[0].text, 'Synthetic final summary');
  assert.equal(final[0].status, 'completed');
});

test('summary assembly preserves section order and bounds total text and sections', () => {
  const text = new StreamingText();
  text.append('second', 1); text.append('first', 0); text.append(' tail', 0);
  assert.equal(text.value, 'first tail\n\nsecond');
  text.replace('canonical'); assert.equal(text.value, 'canonical');
  for (let i = 0; i < 200; i++) text.append('x'.repeat(2000), i);
  assert.ok(text.value.length <= 32768);
  text.clear(); assert.equal(text.value, '');
  const tiny = new StreamingText({ limit: 1 });
  tiny.append('', 0); tiny.append('', 1); assert.ok(tiny.value.length <= 1);
  assert.equal(safeStreamingText('safe SYNTHETIC_SE', ['SYNTHETIC_SECRET']), 'safe ');
});

test('schema rejects control characters and describes the same versioned lifecycle', async () => {
  const schema = JSON.parse(await readFile(new URL('../../docs/contracts/live-activity.schema.json', import.meta.url), 'utf8'));
  assert.equal(schema.properties.version.const, 1);
  const validId = new RegExp(schema.$defs.id.pattern, 'u');
  assert.ok(validId.test('turn-1'));
  assert.equal(validId.test('bad\nidentity'), false);
  assert.equal(validId.test('bad\0identity'), false);
});

test('rapid native updates share WorkSync throttling and do not manufacture timer activity', async () => {
  const { work, emit } = fixture();
  const requests = [];
  let now = 0;
  const scheduled = [];
  const timers = { setTimeout(fn, delay) { const item = { fn, delay, unref() {} }; scheduled.push(item); return item; }, clearTimeout() {} };
  const sync = new WorkSync({ hub: { async post(_url, body) { requests.push(body); return { accepted: true }; } },
    instanceId: 'synthetic', now: () => now, timers });
  sync.configure(true); sync.track('route', work, () => ({ projectId: 'synthetic', membershipId: 'synthetic', generation: 0 }));
  emit('start', { activity_id: 'reason', kind: 'thought' }); sync.changed('route');
  for (let i = 0; i < 500; i++) { emit('update', { activity_id: 'reason', text: String(i) }); sync.changed('route'); }
  assert.equal(scheduled.length, 1);
  scheduled.shift().fn(); await new Promise(resolve => setImmediate(resolve));
  assert.equal(requests.length, 1);
  const before = work.revision; now += 1000; sync.poll();
  assert.equal(work.revision, before);
});

test('live activity propagates system_label and system_detail only for unlinked items when displayMetadata is on', () => {
  const { work, emit } = fixture();
  emit('start', { activity_id: 'prep', kind: 'tool_preparation', title: '生成工具调用 · Read',
    system_label: 'tool_preparation', system_detail: 'Read' });
  work.item('exec-1', { kind: 'command', command: 'echo ok', status: 'running' });
  emit('start', { activity_id: 'exec', kind: 'command', work_item_id: 'exec-1',
    system_label: 'tool_preparation', system_detail: 'Ignored' });
  assert.equal('system_label' in items(work)[0], false);
  work.displayMetadata = true;
  assert.equal(items(work)[0].system_label, 'tool_preparation');
  assert.equal(items(work)[0].system_detail, 'Read');
  assert.equal('system_label' in items(work)[1], false);
});
