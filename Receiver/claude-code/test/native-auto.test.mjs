import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { currentLang } from '../../common/locale.mjs';
import { DEFAULT_INIT, fakeSdk, result } from './fake-sdk.mjs';

const tick = () => new Promise(resolve => setImmediate(resolve));
async function fixture(t, sdkOptions = {}, options = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'claude-native-auto-'));
  const sdk = fakeSdk(sdkOptions), logs = [];
  const runtime = new NativeRuntime({ home: path.join(root, 'home'), workspace: path.join(root, 'workspace'),
    token: 'synthetic-token', hubUrl: 'http://synthetic.invalid', sdk,
    log: { info: (...args) => logs.push(args), warn: (...args) => logs.push(args) }, ...options });
  t.after(async () => { await runtime.stop(); await rm(root, { recursive: true, force: true }); });
  await runtime.start();
  return { runtime, sdk, logs };
}
const guardOf = query => query.options.hooks.PreToolUse.at(-1).hooks[0];
const hookInput = (id, extra = {}) => ({ session_id: id, hook_event_name: 'PreToolUse',
  tool_name: 'Bash', tool_input: { command: 'synthetic-build' }, permission_mode: 'auto', ...extra });

test('workspace auto enables only after guard acknowledgement and actual status readback', async t => {
  const f = await fixture(t);
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1);
  assert.equal(q.options.permissionMode, 'default');
  assert.deepEqual(q.permissionModes, ['auto']);
  assert.equal(q.options.sandbox, undefined, 'classifier auto requires no command sandbox');
  assert.equal(q.options.allowDangerouslySkipPermissions, true, 'bypass is selectable later, but the current native mode is still auto');
  assert.deepEqual(f.runtime.getNativePermissionStatus(id), {
    requested: 'auto', actual: 'auto', state: 'active', reason: null, source: 'system_status',
  });
  assert.equal(f.runtime.getPermissionMode(id), 'workspace_write', 'the Hub permission contract stays unchanged');
  assert.equal(f.runtime.getMetadata(id).nativePermission.actual, 'auto');
  assert.equal(q.inputs.length, 0, 'no model input was required for the status');
});

test('a mode-change ACK without native evidence remains pending until main init', async t => {
  const f = await fixture(t, { onPermissionMode: async () => {} });
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1);
  assert.deepEqual(f.runtime.getNativePermissionStatus(id), {
    requested: 'auto', actual: null, state: 'pending', reason: null, source: null,
  });
  q.emit({ type: 'system', subtype: 'init', session_id: id, permissionMode: 'auto' });
  await tick();
  assert.equal(f.runtime.getNativePermissionStatus(id).state, 'active');
  assert.equal(f.runtime.getNativePermissionStatus(id).source, 'system_init');
  q.emit({ type: 'system', subtype: 'status', session_id: id, agent_id: 'helper', permissionMode: 'bypassPermissions' });
  await tick();
  assert.equal(f.runtime.getNativePermissionStatus(id).actual, 'auto', 'a helper status cannot change the main mode');
});

test('unregistered or fail-open ownership hooks cannot start an auto session', async t => {
  for (const patch of [{ hooks_applied: false }, { hook_on_failure_supported: false }, { hooks_applied: undefined }]) {
    const f = await fixture(t, { init: { ...DEFAULT_INIT, ...patch } });
    await assert.rejects(f.runtime.open({ permissionMode: 'workspace_write' }), { code: 'CLAUDE_UNSUPPORTED' });
    const q = f.sdk.queries.at(-1);
    assert.equal(q.closed, true);
    assert.deepEqual(q.permissionModes, [], 'auto is never enabled before the guards are verified');
  }
});

test('the Hub permission button controls auto despite legacy settings, while manual and full access keep their modes', async t => {
  const f = await fixture(t, {}, { workspaceApprovalMode: 'acceptEdits' });
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  assert.equal(f.sdk.queries.at(-1).options.permissionMode, 'default');
  assert.deepEqual(f.sdk.queries.at(-1).permissionModes, ['auto']);
  assert.equal(f.runtime.getNativePermissionStatus(id).actual, 'auto');
  await f.runtime.open();
  assert.equal(f.sdk.queries.at(-1).options.permissionMode, 'default');
  await f.runtime.open({ permissionMode: 'full_access' });
  assert.equal(f.sdk.queries.at(-1).options.permissionMode, 'default');
  assert.deepEqual(f.sdk.queries.at(-1).permissionModes, ['bypassPermissions']);
  assert.equal(f.sdk.queries.at(-1).options.allowDangerouslySkipPermissions, true);
});

test('auto native callbacks stay once-only and disclose verified manual fallback safely', async t => {
  const f = await fixture(t, { onPermissionMode: async (q, mode) => {
    q.emit({ type: 'system', subtype: 'status', session_id: q.options.sessionId, permissionMode: 'default' });
  } });
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1), approvals = [];
  f.runtime.on('approval', approval => { approvals.push(approval); approval.respond('accept'); });
  const main = f.runtime.prompt(id, 'synthetic task');
  const answer = await q.options.canUseTool('Bash', { command: 'synthetic-build' }, { toolUseID: 'auto-ask' });
  assert.equal(answer.behavior, 'allow');
  assert.equal(approvals[0].forcePrompt, true);
  assert.equal(approvals[0].decisions.includes('acceptForSession'), false);
  assert.match(approvals[0].review.description, currentLang() === 'zh-CN' ? /手动模式/ : /manual mode/i);
  assert.doesNotMatch(approvals[0].review.description, /native_fallback/);
  assert.equal(f.runtime.getNativePermissionStatus(id).actual, 'default');
  q.emit(result()); await main;
});

test('model-switch hooks and subsequent status reflect the actual downgraded mode', async t => {
  const f = await fixture(t, { init: { ...DEFAULT_INIT, models: [
    ...DEFAULT_INIT.models, { value: 'synthetic-no-auto', supportsAutoMode: false },
  ] } });
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1), changed = q.options.hooks.PostModelSwitch.at(-1).hooks[0];
  await changed({ session_id: id, to_model: 'synthetic-no-auto', permission_mode: 'default' });
  assert.equal(f.runtime.getMetadata(id).model, 'synthetic-no-auto');
  assert.deepEqual(f.runtime.getNativePermissionStatus(id), {
    requested: 'auto', actual: 'default', state: 'fallback', reason: 'model_unsupported', source: 'model_switch',
  });
  q.emit({ type: 'system', subtype: 'status', session_id: id, permissionMode: 'auto' });
  await tick();
  assert.equal(f.runtime.getNativePermissionStatus(id).state, 'active', 'trust actual native readback instead of guessing from the catalog');
  await changed({ session_id: id, agent_id: 'helper', to_model: 'synthetic-no-auto', permission_mode: 'bypassPermissions' });
  assert.equal(f.runtime.getNativePermissionStatus(id).actual, 'auto');
  await changed({ session_id: id, to_model: 'claude-opus-5-5' });
  assert.equal(f.runtime.getNativePermissionStatus(id).state, 'pending', 'a model change without mode evidence cannot inherit the old mode');
});

test('guard abstains for owned actions, permits local helpers, and fences unowned notification actions', async t => {
  const f = await fixture(t);
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1), guard = guardOf(q);
  for (const name of ['Bash', 'Edit', 'mcp__harnesshub__messages_send', 'mcp__harnesshub_local__attachments_send']) {
    assert.equal((await guard(hookInput(id, { tool_name: name }))).hookSpecificOutput.permissionDecision, 'deny');
  }
  assert.deepEqual(await guard(hookInput(id, { agent_id: 'helper', permission_mode: 'default' })), {});
  assert.equal(f.runtime.getNativePermissionStatus(id).actual, 'auto', 'helper permission_mode cannot poison main status');
  assert.equal((await guard(hookInput(id, { agent_id: 'helper', tool_name: 'mcp__harnesshub__messages_send' })))
    .hookSpecificOutput.permissionDecision, 'deny');
  const main = f.runtime.prompt(id, 'synthetic task');
  for (const name of ['Bash', 'Edit', 'mcp__harnesshub__messages_send']) {
    assert.deepEqual(await guard(hookInput(id, { tool_name: name })), {}, 'never return allow over a native ask/deny');
  }
  assert.equal((await guard(hookInput(id, { tool_name: 'mcp__unselected__write' }))).hookSpecificOutput.permissionDecision, 'deny');
  const turn = f.runtime.threads.get(id).active;
  turn.native = false;
  assert.equal((await guard(hookInput(id))).hookSpecificOutput.permissionDecision, 'deny',
    'a notification turn cannot borrow the pending main action');
  assert.deepEqual(await guard(hookInput(id, { agent_id: 'helper' })), {});
  turn.native = true;
  queueMicrotask(() => { turn.native = false; });
  assert.equal((await guard(hookInput(id, { tool_name: 'mcp__harnesshub__messages_send' })))
    .hookSpecificOutput.permissionDecision, 'deny', 'a queued native notification cannot borrow the preceding owned frame');
  turn.native = true;
  q.emit(result()); await main;
});

test('stale owner, foreign session and abort cannot pass the auto PreToolUse fence or alter status', async t => {
  const f = await fixture(t);
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1), guard = guardOf(q), thread = f.runtime.threads.get(id);
  const before = f.runtime.getNativePermissionStatus(id);
  const helper = hookInput(id, { agent_id: 'helper', permission_mode: 'bypassPermissions' });
  assert.equal((await guard({ ...helper, session_id: 'foreign' })).hookSpecificOutput.permissionDecision, 'deny');
  const abort = new AbortController(); abort.abort();
  assert.equal((await guard(helper, undefined, { signal: abort.signal })).hookSpecificOutput.permissionDecision, 'deny');
  thread.query = {};
  assert.equal((await guard(helper)).hookSpecificOutput.permissionDecision, 'deny');
  thread.query = q;
  assert.deepEqual(f.runtime.getNativePermissionStatus(id), before);
});

test('auto-control failure falls back to native manual prompts without logging its raw error', async t => {
  const f = await fixture(t, { onPermissionMode: async (q, mode) => {
    if (mode === 'auto') throw new Error('PRIVATE_NATIVE_ERROR_NOT_FOR_HUB');
    q.emit({ type: 'system', subtype: 'status', session_id: q.options.sessionId, permissionMode: 'default' });
  } });
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1);
  assert.deepEqual(q.permissionModes, ['auto', 'default']);
  assert.equal(f.runtime.getNativePermissionStatus(id).reason, 'auto_control_unavailable');
  assert.equal(f.runtime.getNativePermissionStatus(id).state, 'fallback');
  assert.equal(JSON.stringify(f.logs).includes('PRIVATE_NATIVE_ERROR_NOT_FOR_HUB'), false);
});

test('idle permissions switch in the same query after actual mode readback and update attachment scope', async t => {
  const f = await fixture(t);
  f.runtime.options.stateDir = path.join(f.runtime.options.home, 'state');
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1), applied = [];
  f.runtime.on('permission-mode-applied', event => applied.push(event));
  assert.deepEqual(await f.runtime.setPermissionMode(id, 'full_access'), { state: 'applied', permissionMode: 'full_access' });
  const state = f.runtime.threads.get(id).attachmentPermissionState;
  assert.equal(JSON.parse(await readFile(state, 'utf8')).permission_mode, 'full_access');
  assert.deepEqual(await f.runtime.setPermissionMode(id, 'workspace_write'), { state: 'applied', permissionMode: 'workspace_write' });
  assert.equal(JSON.parse(await readFile(state, 'utf8')).permission_mode, 'workspace_write');
  assert.equal(f.sdk.queries.length, 2, 'no replacement native query is created');
  assert.equal(f.runtime.threads.get(id).query, q);
  assert.deepEqual(applied.map(event => event.permissionMode), ['full_access', 'workspace_write']);
  assert.equal(q.interrupts, 0);
  assert.equal(q.inputs.length, 0, 'mode control itself sends no model input');
});

test('a busy permission change neither interrupts nor broadens an already pending native approval', async t => {
  const f = await fixture(t);
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1);
  const main = f.runtime.prompt(id, 'synthetic task');
  const turn = f.runtime.threads.get(id).active;
  const asked = new Promise(resolve => f.runtime.once('approval', resolve));
  const answer = q.options.canUseTool('Bash', { command: 'synthetic-build' }, { toolUseID: 'pending-before-switch' });
  const approval = await asked;
  await f.runtime.setPermissionMode(id, 'full_access');
  assert.equal(approval.forcePrompt, true);
  assert.equal(approval.decisions.includes('acceptForSession'), false);
  assert.equal(approval.isCurrent(), true);
  assert.equal(f.runtime.threads.get(id).active, turn);
  assert.equal(q.interrupts, 0);
  const guard = guardOf(q);
  assert.deepEqual(await guard(hookInput(id, { permission_mode: 'auto' })), {});
  assert.equal(f.runtime.getNativePermissionStatus(id).actual, 'bypassPermissions', 'an old tool snapshot cannot replace a newer main status');
  assert.equal(approval.respond('accept'), true);
  assert.equal((await answer).behavior, 'allow');
  await f.runtime.setPermissionMode(id, 'workspace_write');
  q.emit(result()); await main;
});

test('a live mode ACK without readback fails with unknown actual mode instead of claiming applied', async t => {
  const f = await fixture(t, { onPermissionMode: async (q, mode) => {
    if (mode === 'auto') q.emit({ type: 'system', subtype: 'status', session_id: q.options.sessionId, permissionMode: mode });
  } });
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1), applied = [];
  f.runtime.on('permission-mode-applied', event => applied.push(event));
  await assert.rejects(f.runtime.setPermissionMode(id, 'full_access'), {
    code: 'PERMISSION_MODE_UNCONFIRMED', actualPermissionMode: null,
  });
  assert.equal(f.runtime.getPermissionMode(id), null);
  assert.deepEqual(applied, []);
  await assert.rejects(f.runtime.prompt(id, 'must not submit'), { nativeInputNotSubmitted: true });
  assert.equal(q.inputs.length, 0);
  assert.equal(q.interrupts, 0);
});

test('native refusal preserves the observed mode and never falls back or exposes its private error', async t => {
  const f = await fixture(t, { onPermissionMode: async (q, mode) => {
    if (mode === 'bypassPermissions') throw new Error('PRIVATE_PERMISSION_REFUSAL');
    q.emit({ type: 'system', subtype: 'status', session_id: q.options.sessionId, permissionMode: mode });
  } });
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1);
  await assert.rejects(f.runtime.setPermissionMode(id, 'full_access'), {
    code: 'PERMISSION_MODE_UNCONFIRMED', actualPermissionMode: 'workspace_write',
  });
  assert.deepEqual(q.permissionModes, ['auto', 'bypassPermissions'], 'a refusal does not trigger a second native mode request');
  assert.equal(q.interrupts, 0);
  assert.equal(JSON.stringify(f.logs).includes('PRIVATE_PERMISSION_REFUSAL'), false);
});

test('query replacement fences an in-flight mode request without poisoning the new owner', async t => {
  let release;
  const held = new Promise(resolve => { release = resolve; });
  const f = await fixture(t, { onPermissionMode: async (q, mode) => {
    if (mode === 'bypassPermissions') { await held; return; }
    q.emit({ type: 'system', subtype: 'status', session_id: q.options.sessionId, permissionMode: mode });
  } });
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const q = f.sdk.queries.at(-1), thread = f.runtime.threads.get(id);
  const change = f.runtime.setPermissionMode(id, 'full_access');
  await tick();
  thread.query = {};
  release();
  await assert.rejects(change, { code: 'PERMISSION_MODE_UNCONFIRMED', actualPermissionMode: null });
  assert.equal(thread.permissionChangeFailure, undefined);
  thread.query = q;
  assert.equal(f.runtime.getPermissionMode(id), 'workspace_write');
});

test('a newer live intent fences an older native mode completion', async t => {
  let release;
  const held = new Promise(resolve => { release = resolve; });
  const f = await fixture(t, { onPermissionMode: async (q, mode) => {
    if (mode === 'bypassPermissions') await held;
    q.emit({ type: 'system', subtype: 'status', session_id: q.options.sessionId, permissionMode: mode });
  } });
  f.runtime.options.stateDir = path.join(f.runtime.options.home, 'state');
  const id = await f.runtime.open({ permissionMode: 'workspace_write' });
  const applied = [];
  f.runtime.on('permission-mode-applied', event => applied.push(event.permissionMode));
  const first = f.runtime.setPermissionMode(id, 'full_access');
  await tick();
  const second = f.runtime.setPermissionMode(id, 'workspace_write');
  release();
  await assert.rejects(first, { code: 'PERMISSION_MODE_UNCONFIRMED' });
  assert.deepEqual(await second, { state: 'applied', permissionMode: 'workspace_write' });
  assert.deepEqual(applied, ['workspace_write']);
  assert.equal(JSON.parse(await readFile(f.runtime.threads.get(id).attachmentPermissionState, 'utf8')).permission_mode, 'workspace_write');
});
