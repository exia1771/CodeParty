import assert from 'node:assert/strict';
import test from 'node:test';
import { PreviewControl } from '../browser-control.mjs';

const PREVIEW = '11111111-1111-4111-8111-111111111111';
const BRANCH = '22222222-2222-4222-8222-222222222222';

const control = () => new PreviewControl({ previewId: PREVIEW, branchId: BRANCH, viewport: { width: 1280, height: 720 } });
const input = (input_seq, body = {}) => ({ input_seq, control_revision: 1, viewport_width: 1280, viewport_height: 720,
  x: 10, y: 20, event: 'mouse_down', ...body });

function takenOver() {
  const c = control();
  const applied = c.applyControl({ controller: 'user', revision: 1 });
  assert.equal(applied.applied, true);
  assert.equal(applied.state.applied, true);
  assert.equal(applied.state.controller, 'user');
  return c;
}

test('a preview stays an observer until the Hub confirms a user take-over', () => {
  const c = control();
  const rejected = c.prepareInput(input(1));
  assert.equal(rejected.ok, false);
  assert.equal(rejected.ack.accepted, false);
  assert.equal(rejected.ack.reason, 'not_in_control');
  assert.deepEqual(c.state, { type: 'control_state', controller: 'agent', revision: 0, applied: false, reason: null });

  const applied = c.applyControl({ controller: 'user', revision: 1 });
  assert.equal(applied.applied, true);
  assert.equal(applied.state.controller, 'user');
  assert.equal(applied.state.revision, 1);
});

test('stale control revisions do not reopen input', () => {
  const c = control();
  c.applyControl({ controller: 'user', revision: 2 });
  const stale = c.applyControl({ controller: 'agent', revision: 1 });
  assert.equal(stale.applied, false);
  assert.equal(stale.state.controller, 'user');
  assert.equal(c.prepareInput(input(1, { control_revision: 2 })).ok, true);
});

test('only the expected next sequence is accepted, one input pending at a time', () => {
  const c = takenOver();
  const first = c.prepareInput(input(1));
  assert.equal(first.ok, true);
  assert.deepEqual(first.event, { type: 'mouse', action: 'down', x: 10, y: 20, button: 'left' });

  const concurrent = c.prepareInput(input(2, { event: 'mouse_up' }));
  assert.equal(concurrent.ok, false);
  assert.equal(concurrent.ack.reason, 'throttled');
  assert.deepEqual(concurrent.releases, []);
  assert.equal(c.state.controller, 'agent');
  assert.equal(c.state.revision, 1);

  assert.equal(c.prepareInput(input(3)).ack.reason, 'not_in_control');
});

test('a duplicate input replays the cached acknowledgement instead of executing twice', () => {
  const c = takenOver();
  const prepared = c.prepareInput(input(1));
  const { ack } = c.complete(prepared);
  assert.equal(ack.accepted, true);
  assert.equal(ack.input_seq, 1);
  assert.deepEqual(Object.keys(ack).sort(), ['accepted', 'control_revision', 'input_seq', 'reason', 'type']);
  const replay = c.prepareInput(input(1));
  assert.equal(replay.replay, true);
  assert.deepEqual(replay.ack, ack);
  assert.equal(c.prepareInput(input(2)).ok, true);
});

test('a sequence gap ends the take-over and releases held input', () => {
  const c = takenOver();
  const key = c.prepareInput(input(1, { event: 'key_down', key: 'Shift' }));
  assert.deepEqual(key.event.modifiers, []);
  c.complete(key);
  const mouse = c.prepareInput(input(2));
  c.complete(mouse);
  assert.deepEqual(c.heldKeys, ['Shift']);
  assert.deepEqual(c.heldButtons, ['left']);

  const gap = c.prepareInput(input(9, { event: 'key_up', key: 'Shift' }));
  assert.equal(gap.ack.reason, 'throttled');
  assert.equal(gap.released, true);
  assert.deepEqual(gap.releases.sort((a, b) => a.type.localeCompare(b.type)),
    [{ type: 'key_up', key: 'Shift' }, { type: 'mouse_up', button: 'left' }]);
  assert.equal(c.state.controller, 'agent');
  assert.deepEqual(c.heldKeys, []);
});

test('a late completion from the previous take-over cannot disturb the new generation', () => {
  const c = takenOver();
  const oldKey = c.prepareInput(input(1, { event: 'key_down', key: 'Shift' }));
  assert.equal(oldKey.ok, true);

  // Hub hands control back, then a new user take-over starts with its own sequence at 1.
  const released = c.applyControl({ controller: 'agent', revision: 2, reason: 'focus_lost' });
  assert.equal(released.applied, true);
  c.applyControl({ controller: 'user', revision: 3 });
  const fresh = c.prepareInput(input(1, { control_revision: 3, event: 'mouse_down' }));
  assert.equal(fresh.ok, true);

  // The old page callback arrives late: it must not clear the new pending input or mark Shift held.
  const late = c.complete(oldKey);
  assert.equal(late.ignored, true);
  assert.equal(c.pending.inputSeq, 1);
  assert.deepEqual(c.heldKeys, []);
  assert.equal(c.heldButtons.length, 0);
  assert.equal(c.complete(fresh).ack.accepted, true);
});

test('mouse move scales client coordinates into the current viewport and clamps', () => {
  const c = takenOver();
  const prepared = c.prepareInput(input(1, { event: 'mouse_move', x: 640, y: 360, viewport_width: 1280, viewport_height: 720 }));
  assert.deepEqual(prepared.event, { type: 'mouse', action: 'move', x: 640, y: 360, button: 'left' });
  c.complete(prepared);

  c.setViewport({ width: 1920, height: 1080 });
  const scaled = c.prepareInput(input(2, { event: 'mouse_move', x: 640, y: 360,
    viewport_width: 1280, viewport_height: 720 }));
  assert.deepEqual({ x: scaled.event.x, y: scaled.event.y }, { x: 960, y: 540 });

  c.complete(scaled);
  const clamped = c.prepareInput(input(3, { event: 'mouse_move', x: 5000, y: 5000 }));
  assert.deepEqual({ x: clamped.event.x, y: clamped.event.y }, { x: 1919, y: 1079 });
});

test('release_all lifts every held key and button without ending the take-over', () => {
  const c = takenOver();
  c.complete(c.prepareInput(input(1, { event: 'key_down', key: 'Shift' })));
  c.complete(c.prepareInput(input(2, { event: 'mouse_down' })));
  assert.deepEqual(c.heldKeys, ['Shift']);

  const release = c.prepareInput(input(3, { event: 'release_all' }));
  assert.deepEqual(release.event, { type: 'release_all' });
  const { ack } = c.complete(release);
  assert.equal(ack.accepted, true);
  assert.deepEqual(c.heldKeys, []);
  assert.deepEqual(c.heldButtons, []);
  assert.equal(c.state.controller, 'user');
});

test('a failed application is reported and hands control back', () => {
  const c = takenOver();
  const prepared = c.prepareInput(input(1, { event: 'key_down', key: 'Alt' }));
  const { ack, releases } = c.complete(prepared, { applied: false, reason: 'action_failed' });
  assert.equal(ack.accepted, false);
  assert.equal(ack.reason, 'action_failed');
  assert.deepEqual(releases, []);
  assert.equal(c.state.controller, 'agent');
  assert.equal(c.state.reason, 'disconnected');
});

test('an unknown outcome can be abandoned without inventing a success', () => {
  const c = takenOver();
  const prepared = c.prepareInput(input(1, { event: 'key_down', key: 'Alt' }));
  assert.equal(c.complete({ ok: false }).ignored, true);
  const abandoned = c.abandon(prepared);
  assert.equal(abandoned.ack.accepted, false);
  assert.equal(abandoned.ack.reason, 'action_failed');
  assert.equal(c.state.controller, 'agent');
});

test('invalid input consumes its sequence so a retry cannot be re-executed', () => {
  const c = takenOver();
  const invalid = c.prepareInput(input(1, { event: 'mouse_down', button: 'side' }));
  assert.equal(invalid.ack.reason, 'invalid_input');
  const retry = c.prepareInput(input(1, { event: 'mouse_down', button: 'right' }));
  assert.deepEqual(retry.ack, invalid.ack);
  assert.equal(c.prepareInput(input(2, { event: 'text_input', text: '合成中文' })).ok, true);
});

test('key, text and release_all do not require mouse coordinates', () => {
  const c = takenOver();
  const key = c.prepareInput({ input_seq: 1, control_revision: 1, event: 'key_down', key: 'Shift' });
  assert.equal(key.ok, true);
  c.complete(key);

  const text = c.prepareInput({ input_seq: 2, control_revision: 1, event: 'text_input', text: '合成中文输入' });
  assert.deepEqual(text.event, { type: 'text', text: '合成中文输入' });
  c.complete(text);

  // The window may already be resized away or minimized: releasing held input still works.
  const release = c.prepareInput({ input_seq: 3, control_revision: 1, event: 'release_all' });
  assert.equal(release.ok, true);
  c.complete(release);
  assert.deepEqual(c.heldKeys, []);
});

test('release_all and a control hand-back cannot both release the same held input', () => {
  const c = takenOver();
  c.complete(c.prepareInput(input(1, { event: 'key_down', key: 'Shift' })));
  c.complete(c.prepareInput(input(2, { event: 'mouse_down', button: 'left' })));

  const drained = c.drainHeldInputs();
  assert.deepEqual(drained.sort((a, b) => a.type.localeCompare(b.type)),
    [{ type: 'key_up', key: 'Shift' }, { type: 'mouse_up', button: 'left' }]);
  const release = c.releaseLocal('disconnected');
  assert.deepEqual(release.releases, []);
});
