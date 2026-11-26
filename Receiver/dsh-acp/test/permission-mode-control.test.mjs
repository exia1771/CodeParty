import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { applySessionPermissionMode, readSessionPermissionMode } from '../src/acp/extension-inventory.mjs';
import { DshNativeRuntime } from '../src/native/runtime.mjs';

async function fixture(t, initial = {}) {
  const root = await mkdtemp(path.join(tmpdir(), 'dsh-permission-readback-'));
  const other = path.join(root, 'other'); await mkdir(other);
  t.after(() => rm(root, { recursive: true, force: true }));
  const session = { id: 'synthetic-session', preset: 'auto', sandboxMode: 'danger-full-access', policy: 'ask', ...initial };
  const calls = [];
  const context = {
    agent: { status: 'idle', session },
    presets: { names: ['auto', 'danger-full-access'], current: selected => selected.preset, set(selected, preset) {
      calls.push(['set', preset]);
      selected.preset = preset;
      selected.sandboxMode = 'danger-full-access';
      selected.policy = preset === 'auto' ? 'ask' : 'never';
    } },
    sandbox: { resolve: ({ session: selected }) => ({ mode: selected.sandboxMode, workspaceRoot: root }) },
    approval: { effectivePolicy: selected => { calls.push(['read-policy']); return selected.policy; } },
    sessions: { async flush(selected) { assert.equal(selected, session); calls.push(['flush']); } },
  };
  return { root, other, session, context, calls, request: { cwd: root, mode: 'workspace_write' } };
}

test('a matching preset still applies native setters to repair a stale approval override and persists before readback', async t => {
  const f = await fixture(t, { policy: 'never' });
  assert.deepEqual(await applySessionPermissionMode(f.context, f.request), { permission_mode: 'workspace_write' });
  assert.equal(f.session.policy, 'ask');
  assert.deepEqual(f.calls, [['set', 'auto'], ['flush'], ['read-policy']]);
  await applySessionPermissionMode(f.context, f.request);
  assert.equal(f.calls.filter(call => call[0] === 'set').length, 2, 'repeat requests still reach the canonical native setter');
});

test('restored full access and Auto → full → Auto use native presets without residual approval overrides', async t => {
  const f = await fixture(t, { preset: 'danger-full-access', sandboxMode: 'danger-full-access', policy: 'never' });
  await applySessionPermissionMode(f.context, f.request);
  assert.deepEqual(f.session, { id: 'synthetic-session', preset: 'auto', sandboxMode: 'danger-full-access', policy: 'ask' });
  assert.deepEqual(await applySessionPermissionMode(f.context, { ...f.request, mode: 'full_access' }), { permission_mode: 'full_access' });
  assert.equal(f.session.sandboxMode, 'danger-full-access');
  assert.equal(f.session.policy, 'never');
  await applySessionPermissionMode(f.context, f.request);
  assert.equal(f.session.policy, 'ask');
  assert.deepEqual(f.calls.filter(call => call[0] === 'set'), [['set', 'auto'], ['set', 'danger-full-access'], ['set', 'auto']]);
});

test('each independent native readback, persistence failure and post-flush identity fence rejects a false confirmation', async t => {
  for (const scenario of ['preset', 'sandbox', 'policy', 'registration', 'workspace', 'busy', 'late-busy', 'session', 'owner', 'flush']) {
    await t.test(scenario, async child => {
      const f = await fixture(child);
      let owned = true;
      f.context.isCurrent = () => owned;
      const originalFlush = f.context.sessions.flush;
      f.context.sessions.flush = async selected => {
        await originalFlush(selected);
        if (scenario === 'preset') selected.preset = 'custom';
        if (scenario === 'sandbox') selected.sandboxMode = 'workspace-write';
        if (scenario === 'policy') selected.policy = 'never';
        if (scenario === 'registration') f.context.presets.names = ['danger-full-access'];
        if (scenario === 'workspace') f.context.sandbox.resolve = () => ({ mode: 'workspace-write', workspaceRoot: f.other });
        if (scenario === 'busy') f.context.agent.status = 'closed';
        if (scenario === 'late-busy') f.context.sandbox.resolve = () => {
          queueMicrotask(() => { f.context.agent.status = 'closed'; });
          return { mode: 'danger-full-access', workspaceRoot: f.root };
        };
        if (scenario === 'session') f.context.agent.session = { ...selected };
        if (scenario === 'owner') owned = false;
        if (scenario === 'flush') throw new Error('SYNTHETIC_FLUSH_FAILURE');
      };
      await assert.rejects(applySessionPermissionMode(f.context, f.request));
    });
  }
});

test('missing native Auto and rejected native admission never fall back to a full-access preset', async t => {
  const f = await fixture(t);
  f.context.presets.names = ['workspace-write', 'danger-full-access'];
  await assert.rejects(applySessionPermissionMode(f.context, f.request));
  assert.deepEqual(f.calls, [], 'missing reviewer is rejected before any native setter');
  await applySessionPermissionMode(f.context, { ...f.request, mode: 'full_access' });
  f.calls.length = 0;
  f.context.presets.names.push('auto');
  f.context.presets.set = (_, preset) => { f.calls.push(['admit', preset]); throw new Error('SYNTHETIC_NATIVE_ADMIT_REJECTION'); };
  await assert.rejects(applySessionPermissionMode(f.context, f.request));
  assert.deepEqual(f.calls, [['admit', 'auto']]);
  assert.equal(f.session.preset, 'danger-full-access', 'a failed admit does not report a successful Auto switch');
});

test('terminal agents and a mismatched real workspace are rejected before changing native state', async t => {
  const f = await fixture(t);
  f.context.agent.status = 'closed';
  await assert.rejects(applySessionPermissionMode(f.context, f.request));
  f.context.agent.status = 'idle';
  await assert.rejects(applySessionPermissionMode(f.context, { ...f.request, cwd: f.other }));
  await assert.rejects(applySessionPermissionMode(f.context, { ...f.request, mode: 'synthetic-invalid-mode' }));
  assert.deepEqual(f.calls, []);
});

test('running agents switch natively, while stale agent ownership and terminal transitions never confirm', async t => {
  const f = await fixture(t);
  f.context.agent.status = 'running';
  assert.deepEqual(await applySessionPermissionMode(f.context, f.request), { permission_mode: 'workspace_write' });
  await applySessionPermissionMode(f.context, { ...f.request, mode: 'full_access' });
  assert.deepEqual(await readSessionPermissionMode(f.context, f.request), { permission_mode: 'full_access' });
  f.context.isCurrent = () => false;
  const before = f.calls.length;
  await assert.rejects(applySessionPermissionMode(f.context, f.request));
  await assert.rejects(readSessionPermissionMode(f.context, f.request));
  assert.equal(f.calls.length, before);
  f.context.isCurrent = () => true;
  f.session.policy = 'ask';
  assert.deepEqual(await readSessionPermissionMode(f.context, f.request), { permission_mode: null },
    'a native identity with inconsistent independent knobs is unknown');
});

test('the canonical approval reader is authoritative; the older verified override reader remains compatible', async t => {
  const f = await fixture(t);
  f.context.approval.overrideOf = () => 'ask';
  f.context.approval.effectivePolicy = () => 'never';
  await assert.rejects(applySessionPermissionMode(f.context, f.request), 'a wrong canonical value must not fall back to an easier value');
  delete f.context.approval.effectivePolicy;
  assert.deepEqual(await applySessionPermissionMode(f.context, f.request), { permission_mode: 'workspace_write' });
  f.context.approval.overrideOf = () => undefined;
  f.context.approval.config = { policy: 'never' };
  await assert.rejects(applySessionPermissionMode(f.context, f.request));
  f.context.approval.config.policy = 'ask';
  await applySessionPermissionMode(f.context, f.request);
  delete f.context.approval.overrideOf;
  await assert.rejects(applySessionPermissionMode(f.context, f.request), 'missing native readers do not confirm an assumed default');
});

test('every new input re-admits native Auto and blocks a disposed or rejecting reviewer before submission', async t => {
  for (const scenario of ['disposed', 'admit-rejected', 'stale-policy', 'available']) {
    await t.test(scenario, async child => {
      const f = await fixture(child);
      const runtime = new DshNativeRuntime({});
      let submitted = 0, prompts = 0;
      const threadId = f.session.id;
      const peer = { closed: false, activePrompt: () => null, async request(method) {
        assert.equal(method, 'session/prompt'); prompts++;
        return { stopReason: 'end_turn' };
      } };
      runtime.sessions.set(threadId, { sessionId: threadId, projectId: 'synthetic-project', home: f.root, cwd: f.root,
        permissionMode: 'workspace_write', peer, process: {
          async turnFailure() { return null; },
          applyPermissionMode: (sessionId, cwd, mode) => {
            assert.equal(sessionId, threadId);
            return applySessionPermissionMode(f.context, { cwd, mode });
          },
        } });
      const run = () => runtime.prompt(threadId, 'Fixed synthetic input', { onInputSubmitted: () => { submitted++; }, beforeInput: async () => {
        if (scenario === 'disposed') {
          f.context.presets.names = ['danger-full-access'];
          f.session.preset = 'danger-full-access'; f.session.policy = 'never';
        }
        if (scenario === 'admit-rejected') f.context.presets.set = () => { throw new Error('SYNTHETIC_ADMIT_REJECTED'); };
        if (scenario === 'stale-policy') f.session.policy = 'never';
      } });
      if (scenario === 'disposed' || scenario === 'admit-rejected') {
        await assert.rejects(run(), error => error.code === 'PERMISSION_MODE_UNCONFIRMED' && error.nativeInputNotSubmitted === true);
        assert.equal(submitted, 0); assert.equal(prompts, 0);
        assert.equal(runtime.getPermissionMode(threadId), null, 'a cached requested mode cannot claim successful Auto');
      } else {
        await run(); await run();
        assert.equal(submitted, 2); assert.equal(prompts, 2);
        assert.equal(f.calls.filter(call => call[0] === 'set').length, 2);
        assert.equal(f.session.policy, 'ask');
        assert.equal(runtime.getPermissionMode(threadId), 'workspace_write');
      }
      assert.equal(runtime.turns.size, 0);
    });
  }
});
