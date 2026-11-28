import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, readdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { countLineDiff, countTextLines, countUnifiedDiff, normalizeWorkPath, WorkLog, WorkStore, WorkSync, WORK_LIMITS,
  workSessionKey } from '../work-log.mjs';
import { collectSecretValues, secretRedactor } from '../secret-redaction.mjs';

// Fixed fake text only; nothing here resembles a real credential.
const FAKE_SECRET = 'FAKE-SECRET-VALUE-0001';

function clock(start = Date.parse('2026-11-03T00:00:00Z')) {
  let value = start;
  return { now: () => value, advance: ms => { value += ms; return value; } };
}

test('line diff counts a real shortest edit script, new/deleted files and gives up on huge input', () => {
  assert.deepEqual(countLineDiff('a\nb\nc\n', 'a\nB\nc\nd\n'), { added: 2, removed: 1 });
  assert.deepEqual(countLineDiff(null, 'x\ny\n'), { added: 2, removed: 0 });
  assert.deepEqual(countLineDiff('x\ny', ''), { added: 0, removed: 2 });
  assert.deepEqual(countLineDiff('same\n', 'same\n'), { added: 0, removed: 0 });
  // Moving a block: LCS keeps the longest common run, not a naive line-by-line compare.
  assert.deepEqual(countLineDiff('1\n2\n3\n4\n5\n', '3\n4\n5\n1\n2\n'), { added: 2, removed: 2 });
  assert.deepEqual(countLineDiff('a\r\nb\r\n', 'a\nb\n'), { added: 0, removed: 0 });
  const big = Array.from({ length: 30000 }, (_, i) => `line ${i}`).join('\n');
  assert.equal(countLineDiff(big, `${big.replaceAll('line', 'LINE')}`), null);
  assert.equal(countLineDiff('a', 'b', { maxEdits: 1 }), null);
  assert.equal(countLineDiff(null, null), null);
  assert.equal(countTextLines('one\ntwo\n'), 2);
});

test('unified diff counts only hunk lines, not file headers', () => {
  const diff = ['--- a/x', '+++ b/x', '@@ -1,3 +1,4 @@', ' keep', '-old', '+new', '+more', ' keep',
    '@@ -10 +11,2 @@', '--- removed line that looks like a header', '+++ added line that looks like a header', '+x', ''].join('\n');
  assert.deepEqual(countUnifiedDiff(diff), { added: 4, removed: 2 });
  assert.deepEqual(countUnifiedDiff('+a\n-b\n+c\n'), { added: 2, removed: 1 });
  assert.equal(countUnifiedDiff(null), null);
});

test('paths are workspace-relative inside the root and native absolute outside', () => {
  assert.equal(normalizeWorkPath('/w/proj/src/a.js', '/w/proj'), 'src/a.js');
  assert.equal(normalizeWorkPath('src/b.js', '/w/proj'), 'src/b.js');
  assert.equal(normalizeWorkPath('/etc/hosts', '/w/proj'), '/etc/hosts');
  assert.equal(normalizeWorkPath('../other/c.js', '/w/proj'), '/w/other/c.js');
  assert.equal(normalizeWorkPath('C:\\Work\\Proj\\src\\d.cs', 'c:\\work\\proj'), 'src/d.cs');
  assert.equal(normalizeWorkPath('D:\\elsewhere\\e.cs', 'C:\\Work\\Proj'), 'D:\\elsewhere\\e.cs');
  assert.equal(normalizeWorkPath('bad\u0001name', '/w'), null);
  assert.equal(normalizeWorkPath('x'.repeat(1100), null), null);
});

test('plan replaces the previous one, records start/completion and attributes activity per §4', () => {
  const c = clock();
  const work = new WorkLog({ now: c.now });
  work.ensureSession(workSessionKey('instance', 'native-1'));
  const revision = work.revision;
  assert.equal(work.item('before-plan', { kind: 'command', command: 'echo', status: 'running' }), false, 'no plan: not attributed');
  assert.equal(work.revision, revision);
  assert.equal('unplanned_activity' in work.snapshot(), false);
  work.setPlan([{ text: 'Read', status: 'pending' }, { text: 'Edit', status: 'pending' }]);
  work.item('first', { kind: 'read', title: 'read', status: 'running' }); // all pending → first pending
  c.advance(1000);
  work.setPlan([{ text: 'Read', status: 'in_progress' }, { text: 'Edit', status: 'pending' }]);
  work.item('second', { kind: 'command', command: 'ls', status: 'running' });
  c.advance(500);
  work.item('second', { status: 'completed', exitCode: 0 });
  work.item('before-plan', { status: 'completed' }); // stays unattributed
  c.advance(1000);
  work.setPlan([{ text: 'Read', status: 'completed' }, { text: 'Edit', status: 'in_progress' }]);
  work.item('third', { kind: 'edit', status: 'completed', paths: ['a.txt'], lines: { added: 3, removed: 1 } });
  c.advance(1000);
  work.setPlan([{ text: 'Read', status: 'completed' }, { text: 'Edit', status: 'completed' }]);
  work.item('fourth', { kind: 'search', status: 'running' }); // none in progress → most recently started ("Edit")
  const snapshot = work.snapshot();
  assert.deepEqual(snapshot.plan.map(entry => [entry.id, entry.status]), [['0', 'completed'], ['1', 'completed']]);
  assert.ok(snapshot.plan[0].started_at && snapshot.plan[0].completed_at);
  assert.deepEqual(snapshot.steps.map(step => [step.plan_entry_id, step.items.map(item => item.id)]),
    [['0', ['first', 'second']], ['1', ['third', 'fourth']]]);
  const second = snapshot.steps[0].items[1];
  assert.equal(second.duration_ms, 500);
  assert.equal(second.exit_code, 0);
  assert.equal(second.command, 'ls');
  const third = snapshot.steps[1].items[0];
  assert.equal(third.duration_ms, null, 'first seen already finished: unknown, not 0');
  assert.deepEqual([third.added_lines, third.removed_lines], [3, 1]);
  assert.ok(!JSON.stringify(snapshot).includes('before-plan'));
});

test('a rewritten plan keeps activity of entries with the same text and drops removed ones', () => {
  const work = new WorkLog();
  work.ensureSession('k');
  work.setPlan([{ text: 'A', status: 'in_progress' }, { text: 'B', status: 'pending' }]);
  work.item('x', { kind: 'tool', status: 'running' });
  work.setPlan([{ text: 'New first', status: 'pending' }, { text: 'A', status: 'in_progress' }]);
  let snapshot = work.snapshot();
  assert.deepEqual(snapshot.steps.map(step => step.plan_entry_id), ['1']);
  work.setPlan([{ text: 'Only', status: 'pending' }]);
  snapshot = work.snapshot();
  assert.deepEqual(snapshot.steps, []);
  assert.equal(work.item('x', { status: 'completed' }), false);
});

test('opted-in activity stays outside the plan and remains bounded', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'harnesshub-work-unplanned-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const settings = { redact: secretRedactor([FAKE_SECRET]), showThoughts: true, unplannedActivity: true };
  const work = new WorkLog(settings);
  work.ensureSession('same', 'native');
  const store = new WorkStore({ dir });
  store.adopt('route', work);
  assert.equal(work.appendThought('FAKE-EARLY-SUMMARY'), true);
  for (let i = 0; i < WORK_LIMITS.itemsPerStep; i += 1)
    work.item(`tool-${i}`, { kind: 'tool', status: 'completed' });
  work.item('command', { kind: 'command', command: `echo ${FAKE_SECRET}` });
  work.item('still-running', { kind: 'read' });
  work.setPlan([{ text: 'Inspect', status: 'in_progress' }]);
  work.item('command', { status: 'completed' });
  work.item('within-plan', { kind: 'tool', status: 'completed' });
  work.endTurn();
  const snapshot = work.snapshot();
  assert.deepEqual(snapshot.steps[0].items.map(item => item.id), ['within-plan']);
  assert.equal(snapshot.unplanned_activity.items_truncated, true);
  assert.equal(snapshot.unplanned_activity.items.length, WORK_LIMITS.itemsPerStep);
  assert.deepEqual(snapshot.unplanned_activity.items.slice(-2).map(item => [item.id, item.status, item.command]),
    [['command', 'completed', 'echo [REDACTED]'], ['still-running', 'unknown', undefined]]);
  assert.ok(!JSON.stringify(snapshot).includes('FAKE-EARLY-SUMMARY'), 'oldest thought is trimmed with other activity');

  await store.close();
  const next = new WorkStore({ dir });
  await next.load();
  const restored = new WorkLog(settings);
  restored.ensureSession('same', 'native');
  assert.equal(next.adopt('route', restored), true);
  assert.deepEqual(restored.snapshot().unplanned_activity, snapshot.unplanned_activity);
  restored.unplannedActivity = false;
  assert.equal('unplanned_activity' in restored.snapshot(), false);
  assert.equal(restored.item('command', { status: 'completed' }), false, 'a late completion cannot move to the plan');
  await next.close();
  assert.ok(!(await readFile(path.join(dir, stateName('route')), 'utf8')).includes('unplanned_activity'));
});

test('unplanned summaries survive persistence with redaction and are cleared when thoughts are disabled', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'harnesshub-work-thoughts-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const settings = { redact: secretRedactor([FAKE_SECRET]), showThoughts: true, unplannedActivity: true };
  const work = new WorkLog(settings);
  work.ensureSession('same', 'native');
  assert.ok(work.appendThought(`FAKE-SUMMARY ${FAKE_SECRET}`));
  work.closeThought();
  const snapshot = work.snapshot();
  assert.equal(snapshot.plan.length, 0);
  assert.equal(snapshot.unplanned_activity.items[0].kind, 'thought');
  assert.equal(snapshot.unplanned_activity.items[0].text, 'FAKE-SUMMARY [REDACTED]');
  const store = new WorkStore({ dir });
  store.adopt('route', work);
  await store.close();
  const next = new WorkStore({ dir });
  await next.load();
  const restored = new WorkLog(settings);
  restored.ensureSession('same', 'native');
  assert.equal(next.adopt('route', restored), true);
  assert.deepEqual(restored.snapshot().unplanned_activity, snapshot.unplanned_activity);
  restored.showThoughts = false;
  assert.equal(restored.snapshot().unplanned_activity.items[0].kind, 'thought');
  assert.equal(restored.snapshot().unplanned_activity.items[0].text, undefined);
  await next.close();
  const persisted = await readFile(path.join(dir, stateName('route')), 'utf8');
  assert.ok(!persisted.includes('FAKE-SUMMARY'));
  assert.ok(!persisted.includes(FAKE_SECRET));
});

test('resuming with an older Hub discards an unplanned-only work log without advancing its revision', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'harnesshub-work-legacy-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const work = new WorkLog({ unplannedActivity: true });
  work.ensureSession('same', 'native');
  work.item('command', { kind: 'command', status: 'completed' });
  const store = new WorkStore({ dir });
  store.adopt('route', work);
  await store.close();

  const next = new WorkStore({ dir });
  await next.load();
  const legacy = new WorkLog();
  legacy.ensureSession('same', 'native');
  assert.equal(next.adopt('route', legacy), false);
  assert.equal(legacy.revision, 1);
  assert.equal('unplanned_activity' in legacy.snapshot(), false);
  await next.close();
  assert.deepEqual(await readdir(dir), []);
});

test('per-step items are trimmed oldest first and marked truncated; plan entries are capped', () => {
  const work = new WorkLog();
  work.ensureSession('k');
  work.setPlan(Array.from({ length: 70 }, (_, i) => ({ text: `step ${i}`, status: i === 0 ? 'in_progress' : 'pending' })));
  for (let i = 0; i < 100; i += 1) work.item(`item-${i}`, { kind: 'tool', status: 'completed' });
  const snapshot = work.snapshot();
  assert.equal(snapshot.plan.length, WORK_LIMITS.planEntries);
  assert.equal(snapshot.steps[0].items.length, WORK_LIMITS.itemsPerStep);
  assert.equal(snapshot.steps[0].items[0].id, 'item-20');
  assert.equal(snapshot.steps[0].items_truncated, true);
  assert.equal(work.item('item-0', { status: 'failed' }), false, 'a dropped item does not come back');
});

test('files accumulate per path, sort newest first, keep unknown counts null and cap at 300', () => {
  const c = clock();
  const work = new WorkLog({ now: c.now, root: '/w' });
  work.ensureSession('k');
  work.file({ path: '/w/a.txt', change: 'modified', lines: { added: 2, removed: 1 } });
  c.advance(10);
  work.file({ path: 'a.txt', change: 'modified', lines: { added: 1, removed: 0 } });
  c.advance(10);
  work.file({ path: '/w/new.txt', change: 'added', lines: { added: 5, removed: 0 } });
  c.advance(10);
  work.file({ path: '/w/new.txt', change: 'modified', lines: null });
  c.advance(10);
  work.file({ path: '/w/b.txt', change: 'renamed', previousPath: '/w/a.txt', lines: { added: 0, removed: 0 } });
  let files = work.snapshot().files;
  assert.deepEqual(files.map(file => [file.path, file.change, file.previous_path, file.added_lines, file.removed_lines]), [
    ['b.txt', 'renamed', 'a.txt', 3, 1],
    ['new.txt', 'added', undefined, null, null],
  ]);
  for (let i = 0; i < 320; i += 1) { c.advance(1); work.file({ path: `/w/many/${i}`, change: 'modified', lines: null }); }
  const snapshot = work.snapshot();
  assert.equal(snapshot.files.length, 300);
  assert.equal(snapshot.files_truncated, true);
  assert.equal(snapshot.files[0].path, 'many/319');
  files = snapshot.files;
  assert.ok(files.every((file, index) => index === 0 || file.updated_at <= files[index - 1].updated_at));
});

test('thought text is grouped, redacted and sent only while show_thoughts is on', () => {
  const secrets = collectSecretValues({ values: [FAKE_SECRET], envs: [{ SOME_TOKEN: 'FAKE-ENV-TOKEN-02', PATH: '/usr/bin', SHORT_KEY: '1' }] });
  assert.deepEqual(secrets, [FAKE_SECRET, 'FAKE-ENV-TOKEN-02', '1']);
  const redact = secretRedactor(secrets);
  for (const showThoughts of [true, false]) {
    const work = new WorkLog({ redact, showThoughts });
    work.ensureSession('k');
    work.setPlan([{ text: 'Think', status: 'in_progress' }]);
    work.appendThought('FAKE-THOUGHT part one ');
    work.appendThought(`uses ${FAKE_SECRET} and sk-FAKEFAKEFAKE123 once`);
    work.item('cmd', { kind: 'command', title: `run with ${FAKE_SECRET}`, command: `curl -H "Authorization: Bearer FAKEBEARER123" x --key FAKE-ENV-TOKEN-02 -n 1`, status: 'running' });
    work.appendThought('FAKE-THOUGHT second block');
    work.endTurn();
    const snapshot = work.snapshot();
    const text = JSON.stringify(snapshot);
    const items = snapshot.steps[0].items;
    assert.deepEqual(items.map(item => [item.kind, item.status]), [['thought', 'completed'], ['command', 'unknown'], ['thought', 'completed']]);
    assert.ok(!text.includes(FAKE_SECRET) && !text.includes('FAKE-ENV-TOKEN-02') && !text.includes('FAKEBEARER123') && !text.includes('sk-FAKE'));
    assert.ok(items[1].command.includes('-n 1'), 'short configuration values are not secrets');
    assert.ok(items[1].title.includes('[REDACTED]'));
    if (showThoughts) {
      assert.equal(items[0].text, 'FAKE-THOUGHT part one uses [REDACTED] and [REDACTED] once');
      assert.equal(items[2].text, 'FAKE-THOUGHT second block');
    } else {
      assert.ok(!text.includes('FAKE-THOUGHT'));
      assert.ok(items.every(item => !('text' in item)));
    }
  }
});

test('long text keeps the thought tail, truncates commands and titles and stays contract-clean', () => {
  const work = new WorkLog({ showThoughts: true });
  work.ensureSession('k');
  work.setPlan([{ text: 'x\u0007y', status: 'in_progress' }]);
  work.appendThought(`${'a'.repeat(20000)}END`);
  work.item('c', { kind: 'command', command: 'b'.repeat(5000), title: `t\u0001${'c'.repeat(400)}`, status: 'running' });
  work.item('e', { kind: 'edit', command: 'not for edits', exitCode: 3, status: 'completed' });
  const snapshot = work.snapshot();
  const [thought, command, edit] = snapshot.steps[0].items;
  assert.equal(snapshot.plan[0].text, 'x y');
  assert.equal(thought.text.length, WORK_LIMITS.thought);
  assert.ok(thought.text.endsWith('END'));
  assert.equal(command.command.length, WORK_LIMITS.command);
  assert.equal(command.title.length, WORK_LIMITS.title);
  assert.ok(!/[\u0000-\u0008]/.test(command.title));
  assert.ok(!('command' in edit) && edit.exit_code === null);
  assert.ok(!('text' in command));
});

test('the snapshot shrinks under the 1 MiB body limit', () => {
  const work = new WorkLog({ showThoughts: true });
  work.ensureSession('k');
  work.setPlan(Array.from({ length: 50 }, (_, i) => ({ text: `s${i}`, status: 'pending' })));
  for (let step = 0; step < 50; step += 1) {
    work.setPlan(Array.from({ length: 50 }, (_, i) => ({ text: `s${i}`, status: i === step ? 'in_progress' : 'pending' })));
    for (let i = 0; i < 20; i += 1) { work.appendThought('t'.repeat(16000)); work.item(`c${step}-${i}`, { kind: 'command', command: 'x'.repeat(4000) }); }
  }
  const body = JSON.stringify(work.snapshot());
  assert.ok(Buffer.byteLength(body) < WORK_LIMITS.bodyBytes);
});

test('a new session key starts from zero at revision 1', () => {
  const work = new WorkLog();
  work.ensureSession('one');
  work.setPlan([{ text: 'A', status: 'in_progress' }]);
  work.file({ path: '/x', change: 'added', lines: { added: 1, removed: 0 } });
  assert.ok(work.revision > 2);
  work.ensureSession('one');
  assert.equal(work.snapshot().files.length, 1);
  work.ensureSession('two');
  assert.equal(work.revision, 1);
  assert.deepEqual([work.snapshot().files, work.snapshot().plan, work.snapshot().steps], [[], [], []]);
  assert.match(workSessionKey('i', 's'), /^w1-[0-9a-f]{40}$/);
});

function manualTimers() {
  const queue = [];
  let now = 0;
  return {
    now: () => now,
    timers: {
      setTimeout(fn, ms) { const timer = { fn, at: now + ms, cancelled: false }; queue.push(timer); return timer; },
      clearTimeout(timer) { if (timer) timer.cancelled = true; },
    },
    async advance(ms) {
      now += ms;
      for (;;) {
        const due = queue.filter(timer => !timer.cancelled && timer.at <= now).sort((a, b) => a.at - b.at)[0];
        if (!due) break;
        due.cancelled = true;
        due.fn();
        await new Promise(resolve => setImmediate(resolve));
      }
    },
  };
}

test('sync throttles to one request per second, flushes urgently, and retries only the latest snapshot', async () => {
  const clockTimers = manualTimers();
  const posts = [];
  let fail = 0;
  const hub = { async post(url, body, options) {
    posts.push({ url, body: structuredClone(body), options });
    if (fail > 0) { fail -= 1; throw Object.assign(new Error('x'), { status: 503, code: 'HTTP_ERROR' }); }
    return { accepted: true, revision: body.revision };
  } };
  const warnings = [];
  const sync = new WorkSync({ hub, instanceId: 'instance', now: clockTimers.now, timers: clockTimers.timers,
    log: { warn: (event, fields) => warnings.push([event, fields]) } });
  const work = new WorkLog({ showThoughts: true });
  const identity = { projectId: 'p', membershipId: 'm', generation: 2 };
  sync.track('route', work, () => identity);
  work.ensureSession('k');
  sync.changed('route');
  await clockTimers.advance(0);
  assert.equal(posts.length, 0, 'meta flag off: nothing is sent');
  sync.configure(true);
  sync.changed('route');
  await clockTimers.advance(0);
  assert.equal(posts.length, 1);
  assert.deepEqual(Object.keys(posts[0].body), ['membership_id', 'receiver_instance_id', 'generation', 'session_key', 'revision', 'snapshot']);
  assert.equal(posts[0].url, '/api/v1/projects/p/receiver-work/sync');
  assert.deepEqual(posts[0].options, { retries: 0 });
  for (let i = 0; i < 5; i += 1) { work.file({ path: `/f${i}`, change: 'modified' }); sync.changed('route'); await clockTimers.advance(100); }
  assert.equal(posts.length, 1, 'changes inside the interval wait');
  await clockTimers.advance(600);
  assert.equal(posts.length, 2);
  assert.equal(posts[1].body.snapshot.files.length, 5, 'one request carries all intermediate changes');
  work.setPlan([{ text: 'A', status: 'in_progress' }]);
  sync.changed('route', { urgent: true });
  await clockTimers.advance(0);
  assert.equal(posts.length, 3, 'plan change flushes immediately');
  fail = 1;
  work.file({ path: '/g', change: 'added' });
  sync.changed('route', { urgent: true });
  await clockTimers.advance(0);
  assert.equal(posts.length, 4);
  work.file({ path: '/h', change: 'added' });
  work.file({ path: '/i', change: 'added' });
  sync.changed('route', { urgent: true });
  await clockTimers.advance(1000);
  assert.equal(posts.length, 4, 'failure backs off');
  await clockTimers.advance(1500);
  assert.equal(posts.length, 5);
  assert.equal(posts[4].body.revision, work.revision, 'the retry is the latest snapshot, not the failed one');
  assert.ok(posts[4].body.revision > posts[3].body.revision);
  await clockTimers.advance(5000);
  assert.equal(posts.length, 5, 'nothing left to send');
  assert.deepEqual(warnings, [['work-sync-failed', { code: 'HTTP_ERROR', status: 503 }]]);
  assert.ok(!JSON.stringify(warnings).includes('/g'));
});

test('work synchronization includes branch identity only for non-base sessions', async () => {
  const clockTimers = manualTimers(), posts = [];
  const sync = new WorkSync({ hub: { async post(_url, body) { posts.push(body); return { accepted: true }; } },
    instanceId: 'i', timers: clockTimers.timers, now: clockTimers.now });
  sync.configure(true);
  for (const branchId of [null, 'branch-b']) {
    const key = branchId ?? 'base', work = new WorkLog();
    work.ensureSession(key);
    sync.track(key, work, () => ({ projectId: 'p', membershipId: 'm', generation: 1, branchId }));
    sync.changed(key, { urgent: true });
  }
  await clockTimers.advance(0);
  assert.equal(posts.length, 2);
  assert.equal(Object.hasOwn(posts[0], 'branch_id'), false);
  assert.equal(posts[1].branch_id, 'branch-b');
});

test('sync skips unready routes, does not repeat a rejected revision and follows a newer stored revision', async () => {
  const clockTimers = manualTimers();
  const posts = [];
  let reply = body => ({ accepted: true, revision: body.revision });
  const hub = { async post(url, body) { posts.push(structuredClone(body)); return reply(body); } };
  const sync = new WorkSync({ hub, instanceId: 'i', now: clockTimers.now, timers: clockTimers.timers });
  sync.configure(true);
  const work = new WorkLog();
  let ready = null;
  sync.track('r', work, () => ready);
  work.ensureSession('k');
  sync.changed('r', { urgent: true });
  await clockTimers.advance(0);
  assert.equal(posts.length, 0);
  ready = { projectId: 'p', membershipId: 'm', generation: 0 };
  sync.poll();
  await clockTimers.advance(0);
  assert.equal(posts.length, 1);
  reply = () => { throw Object.assign(new Error('x'), { status: 422, code: 'VALIDATION_FAILED' }); };
  work.setPlan([{ text: 'A', status: 'pending' }]);
  sync.changed('r', { urgent: true });
  await clockTimers.advance(2000);
  sync.poll();
  await clockTimers.advance(2000);
  assert.equal(posts.length, 2, 'a rejected revision is not resent');
  reply = body => ({ accepted: false, revision: body.revision + 10 });
  work.setPlan([{ text: 'A', status: 'in_progress' }]);
  sync.changed('r', { urgent: true });
  await clockTimers.advance(2000);
  const behind = posts.at(-1).revision;
  reply = body => ({ accepted: true, revision: body.revision });
  await clockTimers.advance(2000);
  sync.poll();
  await clockTimers.advance(2000);
  assert.ok(posts.at(-1).revision > behind + 10, 'continues above the stored revision');
  work.ensureSession('k2');
  sync.changed('r', { urgent: true });
  await clockTimers.advance(2000);
  assert.deepEqual([posts.at(-1).session_key, posts.at(-1).revision], ['k2', 1]);
  sync.configure(false);
  work.setPlan([{ text: 'B', status: 'pending' }]);
  sync.changed('r', { urgent: true });
  await clockTimers.advance(5000);
  assert.equal(posts.at(-1).session_key, 'k2');
  assert.equal(posts.at(-1).revision, 1);
});

// ----- persistence across receiver restarts ---------------------------------------------
const stateName = route => `${createHash('sha256').update(route).digest('hex').slice(0, 32)}.json`;

function persistTimers() {
  const queue = [];
  return {
    queue,
    active: () => queue.filter(timer => !timer.cancelled),
    setTimeout(fn, ms) { const timer = { fn, ms, cancelled: false }; queue.push(timer); return timer; },
    clearTimeout(timer) { if (timer) timer.cancelled = true; },
    fire() { for (const timer of this.active()) { timer.cancelled = true; timer.fn(); } },
  };
}

async function tempDir(t) {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-work-store-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

/** A log with a plan, every item kind that carries text, files and a rename. Fixed fake text only. */
function busyLog({ showThoughts = true, redact = secretRedactor([FAKE_SECRET]), key = 'w1-route-a', native = 'native-a' } = {}) {
  const c = clock();
  const work = new WorkLog({ now: c.now, redact, root: '/w', showThoughts });
  work.ensureSession(key, native);
  work.setPlan([{ text: 'Inspect', status: 'in_progress' }, { text: 'Patch', status: 'pending' }]);
  c.advance(10);
  work.appendThought(`FAKE-THOUGHT about ${FAKE_SECRET}`);
  work.item('cmd', { kind: 'command', title: `Run ${FAKE_SECRET}`, command: `echo ${FAKE_SECRET}`, status: 'running' }, c.advance(5));
  work.item('cmd', { status: 'failed', exitCode: 2 }, c.advance(40));
  work.setPlan([{ text: 'Inspect', status: 'completed' }, { text: 'Patch', status: 'in_progress' }], c.advance(5));
  work.item('edit', { kind: 'edit', title: 'Edit', status: 'completed', paths: ['/w/src/a.js'], lines: { added: 2, removed: 1 } }, c.advance(5));
  work.file({ path: '/w/src/a.js', change: 'modified', lines: { added: 2, removed: 1 } }, c.now());
  work.file({ path: '/w/b.txt', previousPath: '/w/a.txt', change: 'renamed', lines: null }, c.advance(5));
  work.item('still', { kind: 'read', title: 'Read', status: 'running', paths: ['src/c.js'] }, c.advance(5));
  return { work, clock: c };
}

test('the persisted state round-trips: same session restores files, plan, steps and thoughts; revision continues', () => {
  const { work } = busyLog();
  const state = JSON.parse(JSON.stringify(work.persisted()));
  const raw = JSON.stringify(state);
  assert.ok(!raw.includes(FAKE_SECRET), 'only redacted text is persisted');
  assert.ok(raw.includes('FAKE-THOUGHT about [REDACTED]') && raw.includes('echo [REDACTED]'));
  assert.equal(state.native_session_id, 'native-a');
  const restored = new WorkLog({ redact: secretRedactor([FAKE_SECRET]), root: '/w', showThoughts: true });
  restored.ensureSession('w1-route-a', 'native-a');
  assert.equal(restored.restore(state), true);
  assert.equal(restored.revision, work.revision + 1);
  const before = work.snapshot(), after = restored.snapshot();
  assert.deepEqual(after.files, before.files);
  assert.deepEqual(after.plan, before.plan);
  assert.equal(after.plan_updated_at, before.plan_updated_at);
  // The read still running when the receiver stopped is unknown now; everything else is identical.
  const running = before.steps[1].items.find(item => item.id === 'still');
  assert.equal(running.status, 'running');
  running.status = 'unknown';
  assert.deepEqual(after.steps, before.steps);
  // New activity continues the restored log.
  restored.item('more', { kind: 'command', command: 'ls', status: 'completed' });
  restored.appendThought('FAKE-THOUGHT later');
  const ids = restored.snapshot().steps[1].items.map(item => item.id);
  assert.equal(ids.at(-2), 'more');
  assert.match(ids.at(-1), /^thought-\d+$/);
  assert.equal(new Set(restored.snapshot().steps.flatMap(step => step.items.map(item => item.id))).size,
    restored.snapshot().steps.flatMap(step => step.items).length, 'a new thought never reuses a restored id');
  // Another key or a damaged state never restores anything.
  const other = new WorkLog();
  other.ensureSession('w1-route-b', 'native-a');
  assert.equal(other.restore(state), false);
  const damaged = new WorkLog();
  damaged.ensureSession('w1-route-a', 'native-a');
  assert.equal(damaged.restore({ ...state, steps: [{ ...state.steps[0], items: [{ ...state.steps[0].items[0], kind: 'shell' }] }] }), false);
  assert.equal(damaged.restore({ ...state, files: [{ ...state.files[0], path: 'a\u0007b' }] }), false);
  assert.deepEqual([damaged.snapshot().files, damaged.snapshot().plan, damaged.revision], [[], [], 1]);
  // Nothing worth keeping: no file and no plan.
  const empty = new WorkLog();
  empty.ensureSession('k', 'n');
  assert.equal(empty.persisted(), null);
});

test('turning show_thoughts off strips kept thought text, also from a restored state', () => {
  const { work } = busyLog();
  const changes = [];
  work.onChange = change => changes.push(change);
  work.showThoughts = false;
  assert.deepEqual(changes, [{ urgent: true }]);
  assert.ok(!JSON.stringify(work.persisted()).includes('FAKE-THOUGHT'));
  work.showThoughts = true;
  assert.ok(!JSON.stringify(work.snapshot()).includes('FAKE-THOUGHT'), 'turning it on again does not bring text back');
  const saved = busyLog().work.persisted();
  const quiet = new WorkLog({ showThoughts: false });
  quiet.ensureSession('w1-route-a', 'native-a');
  assert.ok(quiet.restore(saved));
  assert.ok(!JSON.stringify([quiet.persisted(), quiet.snapshot()]).includes('FAKE-THOUGHT'));
  assert.ok(quiet.snapshot().steps[0].items.some(item => item.kind === 'thought' && item.started_at), 'the thought item keeps its timing');
  // Without show_thoughts nothing was collected in the first place.
  assert.ok(!JSON.stringify(busyLog({ showThoughts: false }).work.persisted()).includes('FAKE-THOUGHT'));
});

test('the persisted state stays bounded like the snapshot', () => {
  const work = new WorkLog({ showThoughts: true });
  work.ensureSession('k', 'n');
  for (let i = 0; i < 400; i += 1) work.file({ path: `/${'p'.repeat(900)}/${i}`, change: 'added', lines: null });
  for (let step = 0; step < 50; step += 1) {
    work.setPlan(Array.from({ length: 50 }, (_, i) => ({ text: `s${i}`, status: i === step ? 'in_progress' : 'pending' })));
    for (let i = 0; i < 20; i += 1) {
      work.appendThought('t'.repeat(16000));
      work.item(`c${step}-${i}`, { kind: 'command', command: 'x'.repeat(4000), paths: Array.from({ length: 20 }, (_, n) => `/${'q'.repeat(1000)}${n}`) });
    }
  }
  const state = work.persisted();
  assert.ok(Buffer.byteLength(JSON.stringify(state)) <= WORK_LIMITS.bodyBytes * 2);
  assert.equal(state.files.length, WORK_LIMITS.files);
  assert.equal(state.files_truncated, true);
  const restored = new WorkLog({ showThoughts: true });
  restored.ensureSession('k', 'n');
  assert.ok(restored.restore(JSON.parse(JSON.stringify(state))));
  assert.equal(restored.snapshot().files[0].path, `/${'p'.repeat(900)}/399`);
});

test('the work store writes debounced, atomically and owner-only, and a restart adopts the same native session', async t => {
  const dir = path.join(await tempDir(t), 'work');
  const timers = persistTimers();
  const logs = [];
  const log = { warn: (event, fields) => logs.push([event, fields]) };
  const store = new WorkStore({ dir, log, delayMs: 1500, timers });
  const { work, clock: c } = busyLog();
  assert.equal(store.adopt('route-a', work), false);
  assert.equal(timers.active().length, 1, 'adopting a log with content writes it soon');
  timers.fire();
  await store.flush();
  const file = path.join(dir, stateName('route-a'));
  const first = JSON.parse(await readFile(file, 'utf8'));
  assert.equal(first.version, 1);
  assert.equal(first.route, 'route-a');
  assert.equal(first.work.revision, work.revision);
  // Many changes → one pending write after delayMs; turn end writes at once.
  for (let i = 0; i < 10; i += 1) work.item(`r${i}`, { kind: 'read', status: 'completed' }, c.advance(1));
  assert.deepEqual(timers.active().map(timer => timer.ms), [1500]);
  assert.equal(JSON.parse(await readFile(file, 'utf8')).work.revision, first.work.revision, 'nothing written before the delay');
  work.endTurn(c.advance(1));
  assert.deepEqual(timers.active().map(timer => timer.ms), [0]);
  timers.fire();
  await store.flush();
  assert.equal(JSON.parse(await readFile(file, 'utf8')).work.revision, work.revision);
  assert.deepEqual((await readdir(dir)).sort(), [stateName('route-a')], 'no temporary file is left behind');
  if (process.platform !== 'win32') {
    assert.equal((await stat(file)).mode & 0o777, 0o600);
    assert.equal((await stat(dir)).mode & 0o777, 0o700);
  }
  await store.close();
  work.item('after-close', { kind: 'read', status: 'completed' });
  assert.equal(timers.active().length, 0, 'a closed store follows nothing');

  // Restart: an interrupted write leaves a temp file; it is removed, the state is adopted.
  await writeFile(`${file}.tmp`, '{"partial":');
  const next = new WorkStore({ dir, log, timers: persistTimers() });
  await next.load();
  assert.deepEqual(next.pendingRoutes, ['route-a']);
  assert.deepEqual(await readdir(dir), [stateName('route-a')]);
  const resumed = new WorkLog({ redact: secretRedactor([FAKE_SECRET]), root: '/w', showThoughts: true });
  resumed.ensureSession('w1-route-a', 'native-a');
  assert.equal(next.adopt('route-a', resumed), true);
  assert.equal(resumed.revision, work.revision);
  assert.deepEqual(resumed.snapshot().files, work.snapshot().files);
  assert.deepEqual(resumed.snapshot().plan, work.snapshot().plan);
  assert.equal(resumed.snapshot().steps[1].items.at(-1).id, 'r9');
  assert.deepEqual(logs, []);

  // Another native session for the route: the persisted file is deleted and the log starts empty.
  await next.close();
  const third = new WorkStore({ dir, timers: persistTimers() });
  await third.load();
  const replaced = new WorkLog();
  replaced.ensureSession('w1-route-a-other', 'native-b');
  assert.equal(third.adopt('route-a', replaced), false);
  await third.flush();
  assert.deepEqual(await readdir(dir), []);
  assert.deepEqual([replaced.snapshot().files, replaced.revision], [[], 1]);
});

test('a reset session, a removed route, pruning and a disabled entry delete persisted work', async t => {
  const dir = path.join(await tempDir(t), 'work');
  const timers = persistTimers();
  const store = new WorkStore({ dir, timers });
  const a = busyLog().work, b = busyLog({ key: 'w1-route-b', native: 'native-b' }).work;
  store.adopt('route-a', a);
  store.adopt('route-b', b);
  timers.fire();
  await store.flush();
  assert.equal((await readdir(dir)).length, 2);
  // A Hub-side session reset (or any new native session) replaces the key: file deleted at once.
  a.ensureSession('w1-route-a-new', 'native-a2');
  assert.deepEqual(timers.active().map(timer => timer.ms), [0]);
  timers.fire();
  await store.flush();
  assert.deepEqual(await readdir(dir), [stateName('route-b')]);
  await store.remove('route-b');
  assert.deepEqual(await readdir(dir), []);
  b.item('late', { kind: 'read', status: 'completed' });
  assert.equal(timers.active().length, 0);
  // Pruning keeps only routes still bound after the first discovery.
  const c1 = busyLog({ key: 'w1-c', native: 'n-c' }).work, d1 = busyLog({ key: 'w1-d', native: 'n-d' }).work;
  store.adopt('route-c', c1);
  store.adopt('route-d', d1);
  await store.flush();
  await store.close();
  const restarted = new WorkStore({ dir, timers: persistTimers() });
  await restarted.load();
  await restarted.prune(['route-c']);
  assert.deepEqual(restarted.pendingRoutes, ['route-c']);
  assert.deepEqual(await readdir(dir), [stateName('route-c')]);
  await restarted.clear();
  await assert.rejects(readdir(dir), { code: 'ENOENT' });
});

test('corrupt, oversized, foreign and invalid persisted files are deleted and logged by code only', async t => {
  const dir = path.join(await tempDir(t), 'work');
  await mkdir(dir, { recursive: true });
  const { work } = busyLog();
  const valid = { version: 1, route: 'route-ok', saved_at: new Date().toISOString(), work: work.persisted() };
  await writeFile(path.join(dir, stateName('route-corrupt')), `{"version":1,"route":"route-corrupt","work":{"session_key":"FAKE-THOUGHT`);
  await writeFile(path.join(dir, stateName('route-big')), `{"pad":"${'x'.repeat(WORK_LIMITS.bodyBytes * 4)}"}`);
  await writeFile(path.join(dir, stateName('route-moved')), JSON.stringify({ ...valid, route: 'route-elsewhere' }));
  await writeFile(path.join(dir, stateName('route-future')), JSON.stringify({ ...valid, route: 'route-future', version: 99 }));
  const broken = structuredClone(valid);
  broken.route = 'route-invalid';
  broken.work.plan[0].status = 'FAKE-THOUGHT';
  await writeFile(path.join(dir, stateName('route-invalid')), JSON.stringify(broken));
  await writeFile(path.join(dir, stateName('route-ok')), JSON.stringify(valid));
  await writeFile(path.join(dir, 'unrelated.txt'), 'kept');
  const logs = [];
  const store = new WorkStore({ dir, log: { warn: (event, fields) => logs.push([event, fields]) }, timers: persistTimers() });
  await store.load();
  assert.deepEqual(store.pendingRoutes.sort(), ['route-invalid', 'route-ok']);
  const sameSession = () => { const log = new WorkLog({ showThoughts: true }); log.ensureSession('w1-route-a', 'native-a'); return log; };
  const invalidLog = sameSession();
  assert.equal(store.adopt('route-invalid', invalidLog), false);
  assert.deepEqual([invalidLog.snapshot().plan, invalidLog.revision], [[], 1]);
  assert.equal(store.adopt('route-ok', sameSession()), true);
  await store.flush();
  assert.deepEqual((await readdir(dir)).sort(), [stateName('route-ok'), 'unrelated.txt'].sort());
  assert.deepEqual(logs.map(([event, fields]) => [event, fields.code]).sort(), [
    ['work-state-discarded', 'WORK_STATE_CORRUPT'], ['work-state-discarded', 'WORK_STATE_INVALID'],
    ['work-state-discarded', 'WORK_STATE_TOO_LARGE'], ['work-state-discarded', 'WORK_STATE_UNSUPPORTED'],
    ['work-state-discarded', 'WORK_STATE_UNSUPPORTED'],
  ]);
  assert.ok(logs.every(([, fields]) => Object.keys(fields).join() === 'code'));
  assert.ok(!JSON.stringify(logs).includes('FAKE'));
});

test('conversation branches: a parked branch log is restored only when the same native session resumes', async t => {
  const dir = path.join(await tempDir(t), 'work');
  const timers = persistTimers();
  const store = new WorkStore({ dir, timers });
  const { work } = busyLog({ key: 'w1-branch-a', native: 'native-a' });
  store.adopt('route:A', work);
  timers.fire();
  await store.flush();
  // Leaving branch A: written and kept for a later resume; the route moves on to branch B.
  await store.park('route:A');
  assert.deepEqual(store.pendingRoutes, ['route:A']);
  const other = new WorkLog();
  other.ensureSession('w1-branch-b', 'native-b');
  assert.equal(store.adopt('route:B', other), false);
  // Back on A with the same native session: everything comes back.
  const back = new WorkLog({ showThoughts: true, root: '/w' });
  back.ensureSession('w1-branch-a', 'native-a');
  assert.equal(store.adopt('route:A', back), true);
  assert.deepEqual(back.snapshot().files, work.snapshot().files);
  // Dropping the route removes every branch file, parked or followed.
  await store.removeWhere(key => key.startsWith('route:'));
  await store.flush();
  assert.deepEqual(await readdir(dir).catch(() => []), []);
});

test('conversation branches: a held route sends nothing until the resumed session has new activity', async () => {
  const clockTimers = manualTimers();
  const posts = [];
  const hub = { async post(url, body) { posts.push(structuredClone(body)); return { accepted: true, revision: body.revision }; } };
  const sync = new WorkSync({ hub, instanceId: 'i', now: clockTimers.now, timers: clockTimers.timers });
  sync.configure(true);
  const work = new WorkLog();
  sync.track('route', work, () => ({ projectId: 'p', membershipId: 'm', generation: 3 }));
  work.ensureSession('resumed-key', 'native');
  sync.hold('route');
  sync.changed('route', { urgent: true });
  sync.poll();
  await clockTimers.advance(5000);
  assert.equal(posts.length, 0, 'no empty snapshot replaces the branch\'s last one');
  work.file({ path: '/w/new.txt', change: 'added', lines: { added: 1, removed: 0 } });
  sync.changed('route', { urgent: true });
  await clockTimers.advance(0);
  assert.equal(posts.length, 1);
  assert.equal(posts[0].snapshot.files.length, 1);
});

test('negotiated planless command releases a held branch on its current generation', async () => {
  const clockTimers = manualTimers();
  const posts = [];
  const hub = { async post(url, body) { posts.push(structuredClone(body)); return { accepted: true, revision: body.revision }; } };
  const sync = new WorkSync({ hub, instanceId: 'i', now: clockTimers.now, timers: clockTimers.timers });
  sync.configure(true);
  const work = new WorkLog({ unplannedActivity: true });
  sync.track('route', work, () => ({ projectId: 'p', membershipId: 'm', branchId: 'b', generation: 3 }));
  work.ensureSession('resumed-key', 'native');
  sync.hold('route');
  sync.changed('route', { urgent: true });
  await clockTimers.advance(0);
  assert.deepEqual(posts, []);
  assert.equal(work.item('command', { kind: 'command', command: 'echo fixed' }), true);
  sync.changed('route');
  await clockTimers.advance(0);
  assert.equal(posts.length, 1);
  const [{ branch_id, generation, revision, snapshot }] = posts;
  assert.deepEqual([branch_id, generation, revision], ['b', 3, 2]);
  assert.deepEqual(snapshot.plan, []);
  assert.deepEqual(snapshot.unplanned_activity.items.map(item => [item.id, item.command]), [['command', 'echo fixed']]);
});

test('cross-end display metadata is emitted only when negotiated, clears on custom text, and survives persistence', () => {
  const work = new WorkLog({ backgroundTasks: true, unplannedActivity: true });
  work.ensureSession(workSessionKey('p', 's'), 's');
  work.item('thought-1', { kind: 'thought', title: '模型思考', systemLabel: 'thought', status: 'completed' });
  work.item('prep-1', { kind: 'tool_preparation', title: '生成工具调用 · Bash', systemLabel: 'tool_preparation', systemDetail: 'Bash', status: 'running' });
  work.task('task-1', { kind: 'subagent', title: '后台子代理', titleKey: 'background_subagent',
    latestActivity: '等待用户审批', latestActivityKey: 'awaiting_user', status: 'cancelled',
    result: '已取消', resultKey: 'approval_cancelled' });

  const legacy = work.snapshot();
  for (const item of legacy.unplanned_activity.items) {
    assert.equal('system_label' in item, false);
    assert.equal('system_detail' in item, false);
  }
  assert.equal('title_key' in legacy.background_tasks[0], false);
  assert.equal('latest_activity_key' in legacy.background_tasks[0], false);
  assert.equal('result_key' in legacy.background_tasks[0], false);

  const saved = work.persisted();
  work.displayMetadata = true;
  const optIn = work.snapshot();
  assert.equal(optIn.unplanned_activity.items[0].system_label, 'thought');
  assert.equal(optIn.unplanned_activity.items[1].system_label, 'tool_preparation');
  assert.equal(optIn.unplanned_activity.items[1].system_detail, 'Bash');
  assert.equal(optIn.background_tasks[0].title_key, 'background_subagent');
  assert.equal(optIn.background_tasks[0].latest_activity_key, 'awaiting_user');
  assert.equal(optIn.background_tasks[0].result_key, 'approval_cancelled');

  const restored = new WorkLog({ backgroundTasks: true, unplannedActivity: true, displayMetadata: true });
  restored.ensureSession(workSessionKey('p', 's'), 's');
  assert.equal(restored.restore(saved), true);
  assert.equal(restored.snapshot().unplanned_activity.items[1].system_detail, 'Bash');
  assert.equal(restored.snapshot().background_tasks[0].latest_activity_key, 'awaiting_user');

  // Plain text override without metadata key clears the stale system key.
  restored.item('prep-1', { title: 'Custom title' });
  restored.task('task-1', { latestActivity: 'Custom output' });
  const updated = restored.snapshot();
  assert.equal('system_label' in updated.unplanned_activity.items[1], false);
  assert.equal('system_detail' in updated.unplanned_activity.items[1], false);
  assert.equal('latest_activity_key' in updated.background_tasks[0], false);
});

test('system_detail reuses WorkLog redaction and single-line length constraints online and when persisted', () => {
  const work = new WorkLog({
    redact: secretRedactor([FAKE_SECRET]),
    unplannedActivity: true,
    displayMetadata: true,
  });
  work.ensureSession(workSessionKey('p', 's-redact'), 's-redact');
  work.item('prep-secret', {
    kind: 'tool_preparation',
    title: `生成工具调用 · Bash ${FAKE_SECRET}`,
    systemLabel: 'tool_preparation',
    systemDetail: `Bash\n\u0001${FAKE_SECRET} ${'x'.repeat(140)}`,
    status: 'running',
  });
  work.item('prep-control-only', {
    kind: 'tool_preparation',
    title: '生成工具调用',
    systemLabel: 'tool_preparation',
    systemDetail: '  \n\t\u0001  ',
    status: 'running',
  });

  const live = work.snapshot().unplanned_activity.items;
  assert.equal(live[0].system_label, 'tool_preparation');
  assert.ok(!live[0].system_detail.includes(FAKE_SECRET));
  assert.ok(live[0].system_detail.startsWith('Bash [REDACTED] '));
  assert.ok(!/[\r\n\u0000-\u001f]/.test(live[0].system_detail));
  assert.equal(live[0].system_detail.length, 128);
  assert.equal('system_detail' in live[1], false);

  const persisted = work.persisted();
  const persistedItem = persisted.unplanned_activity.items[0];
  assert.ok(!persistedItem.system_detail.includes(FAKE_SECRET));
  assert.equal(persistedItem.system_detail, live[0].system_detail);
  assert.equal('system_detail' in persisted.unplanned_activity.items[1], false);

  const restored = new WorkLog({
    redact: secretRedactor([FAKE_SECRET]),
    unplannedActivity: true,
    displayMetadata: true,
  });
  restored.ensureSession(workSessionKey('p', 's-redact'), 's-redact');
  assert.equal(restored.restore(persisted), true);
  assert.equal(restored.snapshot().unplanned_activity.items[0].system_detail, live[0].system_detail);
});
