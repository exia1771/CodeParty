import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { DshNativeRuntime } from '../src/native/runtime.mjs';
import { createAttachmentPermissionState } from '../../common/local-attachments.mjs';

function fixture() {
  const runtime = new DshNativeRuntime({});
  const threadId = 'synthetic-thread', events = [], calls = [];
  let actual = 'workspace_write';
  const session = { sessionId: threadId, projectId: 'synthetic-project', cwd: 'synthetic-workspace',
    permissionMode: actual, peer: { closed: false, request() { throw new Error('MUST_NOT_REOPEN_OR_SUBMIT'); },
      notify() { throw new Error('MUST_NOT_CANCEL_TURN'); } }, process: {
      async applyPermissionMode(id, cwd, mode) { calls.push(mode); actual = mode; },
      async readPermissionMode() { return actual; },
    } };
  runtime.sessions.set(threadId, session);
  runtime.on('permission-mode-applied', event => events.push(event));
  return { runtime, threadId, session, events, calls, get actual() { return actual; } };
}

test('running-turn switches cancel only old permission requests and preserve thread, peer and turn', async () => {
  const f = fixture();
  let cancelled = 0;
  const pending = { pending: true, cancel(reason) { assert.equal(reason, 'permission_mode_changed'); cancelled++; this.pending = false; } };
  const turn = { sessionId: f.threadId, active: true, calls: new Map([['fixed-call', pending]]) };
  f.runtime.turns.set(f.session.projectId, turn);
  const peer = f.session.peer, proc = f.session.process;
  assert.deepEqual(await f.runtime.setPermissionMode(f.threadId, 'full_access'), { state: 'applied', permissionMode: 'full_access' });
  assert.equal(cancelled, 1);
  assert.equal(f.runtime.sessions.get(f.threadId), f.session);
  assert.equal(f.session.peer, peer); assert.equal(f.session.process, proc);
  assert.equal(f.runtime.turns.get(f.session.projectId), turn); assert.equal(turn.active, true);
  assert.deepEqual(f.events, [{ threadId: f.threadId, permissionMode: 'full_access' }]);
  assert.equal(f.runtime.getPermissionMode(f.threadId), 'full_access');
});

test('concurrent Auto to full to Auto intents serialize and the latest native result owns the receipt', async () => {
  const f = fixture();
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  const original = f.session.process.applyPermissionMode;
  f.session.process.applyPermissionMode = async (...args) => {
    await original(...args);
    if (args[2] === 'full_access') await gate;
  };
  const full = f.runtime.setPermissionMode(f.threadId, 'full_access');
  const auto = f.runtime.setPermissionMode(f.threadId, 'workspace_write');
  for (let step = 0; step < 10 && f.calls.length === 0; step++) await Promise.resolve();
  assert.deepEqual(f.calls, ['full_access']);
  release();
  await Promise.all([full, auto]);
  assert.deepEqual(f.calls, ['full_access', 'workspace_write']);
  assert.equal(f.actual, 'workspace_write'); assert.equal(f.runtime.getPermissionMode(f.threadId), 'workspace_write');
  assert.equal(f.events.at(-1).permissionMode, 'workspace_write');
});

test('set failures report actual independent native state and never emit applied', async t => {
  for (const actual of ['workspace_write', 'full_access', null]) {
    await t.test(String(actual), async () => {
      const f = fixture();
      f.session.process.applyPermissionMode = async () => { throw new Error('SYNTHETIC_PRIVATE_NATIVE_TEXT'); };
      f.session.process.readPermissionMode = async () => actual;
      await assert.rejects(f.runtime.setPermissionMode(f.threadId, 'full_access'), error => {
        assert.equal(error.code, 'PERMISSION_MODE_UNCONFIRMED');
        assert.equal(error.message, 'PERMISSION_MODE_UNCONFIRMED');
        assert.equal(error.actualPermissionMode, actual);
        return true;
      });
      assert.equal(f.runtime.getPermissionMode(f.threadId), actual);
      assert.deepEqual(f.events, []);
      assert.equal(f.session.permissionChanging, false);
      assert.equal(f.session.permissionTail, undefined);
    });
  }
});

test('a replaced session cannot receive an old process completion or actual-state receipt', async () => {
  const f = fixture();
  const replacement = { ...f.session, permissionMode: 'workspace_write' };
  f.session.process.applyPermissionMode = async () => { f.runtime.sessions.set(f.threadId, replacement); };
  await assert.rejects(f.runtime.setPermissionMode(f.threadId, 'full_access'), error =>
    error.code === 'PERMISSION_MODE_UNCONFIRMED' && error.actualPermissionMode === null);
  assert.equal(f.runtime.getPermissionMode(f.threadId), 'workspace_write');
  assert.deepEqual(f.events, []);
});

test('a failed switch does not block a newer explicitly requested intent', async () => {
  const f = fixture();
  const original = f.session.process.applyPermissionMode;
  f.session.process.applyPermissionMode = async (...args) => {
    if (args[2] === 'full_access') throw new Error('SYNTHETIC_FAILURE');
    return original(...args);
  };
  const first = f.runtime.setPermissionMode(f.threadId, 'full_access');
  const second = f.runtime.setPermissionMode(f.threadId, 'workspace_write');
  await assert.rejects(first, { code: 'PERMISSION_MODE_UNCONFIRMED' });
  assert.deepEqual(await second, { state: 'applied', permissionMode: 'workspace_write' });
  assert.equal(f.events.length, 1);
});

test('attachment full access is revoked before native switching and restored only after native confirmation', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-live-dsh-attachments-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const f = fixture();
  f.session.attachmentPermissionState = await createAttachmentPermissionState(root, 'full_access');
  const sibling = await createAttachmentPermissionState(root, 'full_access');
  assert.notEqual(f.session.attachmentPermissionState, sibling);
  const modeOf = async file => JSON.parse(await readFile(file, 'utf8')).permission_mode;
  const original = f.session.process.applyPermissionMode;
  f.session.process.applyPermissionMode = async (...args) => {
    assert.equal(await modeOf(f.session.attachmentPermissionState), 'workspace_write', 'old attachment elevation is revoked first');
    assert.equal(await modeOf(sibling), 'full_access', 'other sessions retain their own policy');
    return original(...args);
  };
  await f.runtime.setPermissionMode(f.threadId, 'full_access');
  assert.equal(await modeOf(f.session.attachmentPermissionState), 'full_access');
  await f.runtime.setPermissionMode(f.threadId, 'workspace_write');
  assert.equal(await modeOf(f.session.attachmentPermissionState), 'workspace_write');
  f.session.process.applyPermissionMode = async () => { throw new Error('SYNTHETIC_ADMIT_FAILURE'); };
  await assert.rejects(f.runtime.setPermissionMode(f.threadId, 'full_access'), { code: 'PERMISSION_MODE_UNCONFIRMED' });
  assert.equal(await modeOf(f.session.attachmentPermissionState), 'workspace_write', 'failed elevation never reopens attachment-wide reads');
});

test('input-time mode confirmation shares the live-switch queue so an old full result cannot undo a later downgrade', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-dsh-input-permission-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const f = fixture();
  f.session.home = root;
  f.session.permissionMode = 'full_access';
  f.session.attachmentPermissionState = await createAttachmentPermissionState(root, 'full_access');
  f.session.process.turnFailure = async () => null;
  let entered, release;
  const started = new Promise(resolve => { entered = resolve; });
  const gate = new Promise(resolve => { release = resolve; });
  const original = f.session.process.applyPermissionMode;
  f.session.process.applyPermissionMode = async (...args) => {
    if (args[2] === 'full_access') { entered(); await gate; }
    return original(...args);
  };
  f.session.peer.activePrompt = () => null;
  f.session.peer.request = async method => { assert.equal(method, 'session/prompt'); return { stopReason: 'end_turn' }; };
  const prompt = f.runtime.prompt(f.threadId, 'Fixed synthetic input');
  await started;
  const downgrade = f.runtime.setPermissionMode(f.threadId, 'workspace_write');
  release();
  await Promise.all([prompt, downgrade]);
  assert.deepEqual(f.calls, ['full_access', 'workspace_write']);
  assert.equal(f.runtime.getPermissionMode(f.threadId), 'workspace_write');
  assert.equal(JSON.parse(await readFile(f.session.attachmentPermissionState, 'utf8')).permission_mode, 'workspace_write');
});
