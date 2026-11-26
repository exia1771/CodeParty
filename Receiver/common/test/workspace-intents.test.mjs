import test from 'node:test';
import assert from 'node:assert/strict';
import { loadWorkspaceIntents, workspaceIntentChanges } from '../workspace-intents.mjs';

const ids = Array.from({ length: 6 }, (_, index) => `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`);
const binding = { project: { project_id: ids[0] }, membershipId: ids[1], connectorId: ids[2], workspace: { generation: 2, state: 'failed' } };
const workspace = { generation: 3, request_id: ids[4], history_after_event_seq: 0, state: 'pending' };
const item = { project_id: ids[0], membership_id: ids[1], workspace };
const response = { connector_id: ids[2], receiver_instance_id: ids[3], workspaces: [item] };

test('same-generation permission revisions reach legacy and branch controls without hiding a present branch', () => {
  const base = { ...binding, workspace: { generation: 3, branch_id: ids[5], permission_revision: 2 } };
  const next = { ...workspace, branch_id: ids[5], permission_revision: 3 };
  const batch = { ...response, workspaces: [{ ...item, workspace: next }] };
  assert.equal(workspaceIntentChanges(batch, ids[3], [base]).length, 1);
  const older = { ...batch, workspaces: [{ ...item, workspace: { ...next, permission_revision: 1 } }] };
  assert.equal(workspaceIntentChanges(older, ids[3], [base]).length, 0);
  assert.equal(workspaceIntentChanges(older, ids[3], [base], { branchSessions: true }).length, 1,
    'the full branch snapshot must retain existence; the connector fences the stale revision after recording the branch');
});

test('legacy branch controls can observe a matching ready history without treating it as a newer permission intent', () => {
  const current = { ...workspace, branch_id: ids[5], permission_revision: 3 };
  const base = { ...binding, workspace: current };
  const applied = { state: 'ready', generation: current.generation, request_id: current.request_id,
    branch_id: current.branch_id, native_history: 'not_resumed', resume_error_code: 'not_found' };
  const confirmed = { ...current, state: 'ready', applied, permission_revision: 2 };
  const batch = value => ({ ...response, workspaces: [{ ...item, workspace: value }] });
  const options = { historyReceipts: true };
  assert.deepEqual(workspaceIntentChanges(batch(confirmed), ids[3], [base]), []);
  assert.equal(workspaceIntentChanges(batch(confirmed), ids[3], [base], options)[0].workspace, confirmed);
  for (const stale of [
    { ...confirmed, state: 'pending' }, { ...confirmed, applied: { ...applied, generation: 2 } },
    { ...confirmed, request_id: ids[1] }, { ...confirmed, branch_id: ids[4] },
  ]) assert.deepEqual(workspaceIntentChanges(batch(stale), ids[3], [base], options), []);
});

test('workspace control includes failed routes and returns only newer matching membership intents', async () => {
  const hub = { async get(url, query) {
    assert.equal(url, '/api/v1/receiver-workspaces'); assert.deepEqual(query, { receiver_instance_id: ids[3] });
    return response;
  } };
  const result = await loadWorkspaceIntents(hub, ids[3], [binding]);
  assert.equal(result[0].binding, binding);
  assert.equal(result[0].workspace, workspace);
  assert.deepEqual(await loadWorkspaceIntents(hub, ids[3], [{ ...binding, workspace: { generation: 4 } }]), []);
  assert.deepEqual(await loadWorkspaceIntents(hub, ids[3], [{ ...binding, membershipId: ids[5] }]), []);
  assert.deepEqual(await loadWorkspaceIntents({ get() { assert.fail('Old Hub must not receive control reads'); } }, ids[3], [binding], false), []);
});

test('branch snapshots allow repeated projects, preserve independent generations and expose disappearance', () => {
  const base = { ...binding, workspace: { ...binding.workspace, branch_id: ids[4] } };
  const extra = { ...item, workspace: { ...workspace, generation: 1, branch_id: ids[5] } };
  const first = { ...item, workspace: { ...workspace, generation: 2, branch_id: ids[4] } };
  const batch = { ...response, workspaces: [first, extra] };
  const options = { branchSessions: true };
  assert.deepEqual(workspaceIntentChanges(batch, ids[3], [base], options).map(change => change.workspace), [first.workspace, extra.workspace]);
  assert.deepEqual(workspaceIntentChanges({ ...batch, workspaces: [extra] }, ids[3], [base], options).map(change => change.workspace), [extra.workspace]);
  assert.deepEqual(workspaceIntentChanges({ ...batch, workspaces: [] }, ids[3], [base], options), []);
  assert.throws(() => workspaceIntentChanges({ ...batch, workspaces: [first, extra, extra] }, ids[3], [base], options), { code: 'WORKSPACE_CONTROL_INVALID' });
  assert.throws(() => workspaceIntentChanges(response, ids[3], [base], options), { code: 'WORKSPACE_CONTROL_INVALID' });
  // Without negotiation, unchanged generations still produce no work.
  assert.deepEqual(workspaceIntentChanges({ ...batch, workspaces: [first] }, ids[3], [base]), []);
});

test('workspace control rejects wrong receiver identity and malformed batches before applying any entry', async () => {
  for (const value of [
    { ...response, connector_id: ids[5] }, { ...response, receiver_instance_id: ids[5] },
    { ...response, workspaces: [item, item] }, { ...response, workspaces: [item, { ...item, project_id: ids[5], workspace: { ...workspace, generation: -1 } }] },
  ]) await assert.rejects(loadWorkspaceIntents({ async get() { return value; } }, ids[3], [binding]), { code: 'WORKSPACE_CONTROL_INVALID' });
});
