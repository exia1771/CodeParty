import test from 'node:test';
import assert from 'node:assert/strict';
import { Connector } from '../connector.mjs';
import { LivePermissionControl } from '../live-permissions.mjs';
import { ModelSettingsControl } from '../model-settings-control.mjs';

test('a permission revision waits for model reconfiguration and cannot close or reset the current native session', async () => {
  const connector = Object.create(Connector.prototype);
  const route = { extraBranch: true, threadId: 'same-thread', waiting: new Set(),
    binding: { project: { project_id: 'project' }, membershipId: 'member', agentId: 'agent', connectorId: 'connector',
      workspace: { generation: 7, request_id: null, history_after_event_seq: 0, requested_path: null,
        permission_mode: 'full_access', permission_revision: 1 } },
    workspace: { receipt: { state: 'ready', generation: 7, request_id: null, permission_mode: 'full_access' } },
    workspaceResolved: { nativePath: '/synthetic/workspace' }, insights: { setMetadata() {} } };
  let actual = 'full_access', release;
  const gate = new Promise(resolve => { release = resolve; });
  const started = Promise.withResolvers();
  const nativeCalls = [];
  const saved = { sessionId: 'same-thread', membershipId: 'member', agentId: 'agent', connectorId: 'connector' };
  Object.assign(connector, {
    workspaceReports: true, interactionEntries: { session_permission_modes: true, live_permission_modes: true },
    livePermissions: new LivePermissionControl(), modelSettings: new ModelSettingsControl(),
    nativeReady: true, harness: {}, native: {}, turnControls: { active: new Map() },
    runtime: {
      async reconfigure(id, settings, cwd, permission) {
        nativeCalls.push(['model', permission]);
        started.resolve();
        await gate;
        return id;
      },
      async setPermissionMode(id, mode) { nativeCalls.push(['policy', mode]); actual = mode; return { state: 'applied', permissionMode: mode }; },
      getPermissionMode: () => actual, hasThreadHistory: () => true, getMetadata: () => ({}),
      async close() { assert.fail('a policy revision must never close the existing thread'); },
    },
    store: { binding: () => saved, async setBinding(_, value) { Object.assign(saved, value); } },
    current: () => true, report: async () => true, ensureCostSession: async () => {},
    rememberBranchThread: async () => {}, track: promise => promise,
  });
  const model = connector.applyModelSettings(route, { model_id: 'fixed-model', reasoning_effort: null });
  connector.modelSettings.applying.set(route, model);
  await started.promise;
  route.binding.workspace = { ...route.binding.workspace, permission_mode: 'workspace_write', permission_revision: 2 };
  assert.equal(await connector.ensureLivePermissions(route), false);
  assert.deepEqual(nativeCalls, [['model', 'full_access']]);
  release(); await model;
  connector.modelSettings.applying.delete(route);
  assert.equal(route.threadId, 'same-thread');
  assert.equal(await connector.ensureLivePermissions(route), true);
  assert.deepEqual(nativeCalls, [['model', 'full_access'], ['policy', 'workspace_write']]);
  assert.equal(route.threadId, 'same-thread');
  assert.equal(route.binding.workspace.generation, 7);
});

test('model configuration cannot start while a native permission application is in flight', async () => {
  const connector = Object.create(Connector.prototype), route = { waiting: new Set() };
  connector.current = () => true;
  connector.livePermissions = new LivePermissionControl();
  connector.livePermissions.running.set(route, Promise.resolve());
  await assert.rejects(connector.applyModelSettings(route, {}), { code: 'MODEL_SETTINGS_UNAVAILABLE' });
});
