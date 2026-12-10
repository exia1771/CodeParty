import assert from 'node:assert/strict';
import { chmod, mkdir, mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { Connector } from '../connector.mjs';
import { createMemoryStore } from '../memory-store.mjs';
import { MemoryManagement } from '../memory-management.mjs';

const UUID = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const instanceId = UUID(6);
const noop = () => {};

test('a live connector route reaches Memory list without the request projection replacing it', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'connector-memory-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  await chmod(dir, 0o700);
  const root = path.join(dir, 'memory');
  const workspace = path.join(dir, 'workspace');
  await mkdir(root, { recursive: true, mode: 0o700 });
  await mkdir(workspace, { recursive: true, mode: 0o700 });
  const local = { kind: 'receiver', installationId: 'synthetic', hubInstanceId: UUID(1), projectId: UUID(2),
    membershipId: UUID(3), connectorId: UUID(4), agentId: UUID(5), memoryRoot: root, workspace,
    generation: 1, branchId: null, receiverInstanceId: instanceId, requestId: null };
  const route = { threadId: 'synthetic-thread',
    binding: { project: { project_id: UUID(2) }, membershipId: UUID(3), agentId: UUID(5), connectorId: UUID(4),
      workspace: { generation: 1, request_id: null } },
    workspace: { receipt: { state: 'ready', generation: 1, request_id: null } },
    workspaceResolved: { directory: workspace } };
  const store = createMemoryStore({ ...local, workspace });
  await store.save({ scope: 'friend', key: 'synthetic-preference', content: 'synthetic note body' });

  const connector = Object.create(Connector.prototype);
  connector.stopped = false;
  connector.memoryManagementEnabled = true;
  connector.instanceId = instanceId;
  connector.config = { memoryManagementRead: false, hub: {}, customEnv: { secretValues: [] } };
  connector.log = { warn: noop };
  connector.routes = new Map([['synthetic-route', route]]);
  connector.current = candidate => candidate === route;
  connector.routeKey = () => 'synthetic-route';
  const seen = [];
  connector.nativeRoute = candidate => {
    seen.push(candidate);
    assert.equal(candidate, route, 'only the real live route reaches nativeRoute');
    return { localContext: local };
  };
  connector.memoryManagement = new MemoryManagement({ storeFor: candidate => connector.memoryStoreFor(candidate) });
  connector.memoryManagement.configure(true, instanceId);

  const request = { request_id: UUID(7), membership_id: UUID(3), receiver_instance_id: instanceId,
    generation: 1, workspace_request_id: null, operation: 'list', scope: 'friend',
    expires_at: new Date(Date.now() + 20_000).toISOString() };
  const posted = [];
  connector.hub = { post: async (url, body) => {
    posted.push({ url, body });
    return posted.length === 1 ? { request } : { request: null };
  } };

  await connector.syncMemoryManagement();
  assert.ok(seen.length >= 1);
  await connector.syncMemoryManagement();
  const receipt = posted[1].body.receipt;
  assert.equal(receipt.state, 'ready');
  assert.equal(receipt.scope, 'friend');
  assert.match(receipt.root_id, /^[a-f0-9]{64}$/);
  assert.equal(receipt.partial, false);
  assert.equal(receipt.entries.length, 1);
  assert.equal(receipt.entries[0].key, 'synthetic-preference');
  assert.equal(receipt.entries[0].can_view, false);
  assert.equal(receipt.content, undefined);
  assert.equal(JSON.stringify(receipt).includes('synthetic note body'), false);

  // The local opt-in is read through the connector; without it View stays unavailable.
  connector.config.memoryManagementRead = true;
  const memory = await connector.memoryStoreFor(route);
  const visible = await memory.list('friend');
  assert.equal(visible.entries[0].can_view, true);
  const body = await memory.read({ scope: 'friend', key: 'synthetic-preference',
    expected_revision: 1, root_id: visible.root_id });
  assert.equal(body.content, 'synthetic note body');
});

test('a generation change drops an old pending Memory receipt instead of sending it', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'connector-memory-gen-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  await chmod(dir, 0o700);
  const root = path.join(dir, 'memory');
  const workspace = path.join(dir, 'workspace');
  await mkdir(root, { recursive: true, mode: 0o700 });
  await mkdir(workspace, { recursive: true, mode: 0o700 });
  const local = { kind: 'receiver', installationId: 'synthetic', hubInstanceId: UUID(1), projectId: UUID(2),
    membershipId: UUID(3), connectorId: UUID(4), agentId: UUID(5), memoryRoot: root, workspace,
    generation: 1, branchId: null, receiverInstanceId: instanceId, requestId: null };
  const route = { threadId: 'synthetic-thread',
    binding: { project: { project_id: UUID(2) }, membershipId: UUID(3), agentId: UUID(5), connectorId: UUID(4),
      workspace: { generation: 1, request_id: null } },
    workspace: { receipt: { state: 'ready', generation: 1, request_id: null } },
    workspaceResolved: { directory: workspace } };
  const connector = Object.create(Connector.prototype);
  connector.stopped = false;
  connector.memoryManagementEnabled = true;
  connector.instanceId = instanceId;
  connector.config = { memoryManagementRead: false, hub: {}, customEnv: { secretValues: [] } };
  connector.log = { warn: noop };
  connector.routes = new Map([['synthetic-route', route]]);
  connector.current = candidate => candidate === route;
  connector.routeKey = () => 'synthetic-route';
  connector.nativeRoute = () => ({ localContext: local });
  connector.memoryManagement = new MemoryManagement({ storeFor: candidate => connector.memoryStoreFor(candidate) });
  connector.memoryManagement.configure(true, instanceId);

  const request = { request_id: UUID(8), membership_id: UUID(3), receiver_instance_id: instanceId,
    generation: 1, workspace_request_id: null, operation: 'list', scope: 'friend',
    expires_at: new Date(Date.now() + 20_000).toISOString() };
  const posted = [];
  connector.hub = { post: async (url, body) => {
    posted.push({ url, body });
    return posted.length === 1 ? { request } : { request: null };
  } };
  await connector.syncMemoryManagement();
  // The pending receipt was created for generation 1; generation 2 must not carry it.
  route.binding.workspace.generation = 2;
  route.workspace.receipt.generation = 2;
  await connector.syncMemoryManagement();
  assert.equal(posted[1].body.receipt, undefined);
  assert.equal(posted[1].body.generation, 2);
  assert.equal(connector.memoryManagement.pending.size, 0, 'a replaced generation drops the old receipt');
});
