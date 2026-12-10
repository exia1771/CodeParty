import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import { chmod, mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { createMemoryStore } from '../memory-store.mjs';
import { MemoryManagement } from '../memory-management.mjs';

const UUID = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const bindingFor = (dir, memoryRoot) => ({ kind: 'receiver', installationId: 'synthetic-install',
  hubInstanceId: UUID(1), projectId: UUID(2), membershipId: UUID(3), connectorId: UUID(4), agentId: UUID(5),
  memoryRoot, workspace: path.join(dir, 'workspace'), generation: 0 });

test('management list is metadata-only, read-only and does not create a missing root', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'memory-manage-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const root = path.join(dir, 'memory');
  const workspace = path.join(dir, 'workspace');
  await chmod(dir, 0o700);
  await import('node:fs/promises').then(fs => fs.mkdir(root, { recursive: true, mode: 0o700 }));
  await import('node:fs/promises').then(fs => fs.mkdir(workspace, { recursive: true, mode: 0o700 }));
  const store = createMemoryStore(bindingFor(dir, root));
  await store.save({ scope: 'friend', key: 'synthetic-preference', content: 'synthetic note body' });
  const listed = await store.managementList({ scope: 'friend' });
  assert.match(listed.root_id, /^[a-f0-9]{64}$/);
  assert.equal(listed.scope, 'friend');
  assert.equal(listed.partial, false);
  assert.equal(listed.entries.length, 1);
  assert.equal(listed.entries[0].key, 'synthetic-preference');
  assert.equal(listed.entries[0].revision, 1);
  assert.equal(listed.entries[0].can_view, false);
  assert.equal(JSON.stringify(listed).includes('synthetic note body'), false, 'the directory never carries a body');
  assert.equal(JSON.stringify(listed).includes(root), false, 'no absolute path leaves the store');
  await assert.rejects(store.managementRead({ scope: 'friend', key: 'synthetic-preference', expected_revision: 1, root_id: listed.root_id }),
    { code: 'MEMORY_FORBIDDEN' });
  const visible = await store.managementList({ scope: 'friend' }, { canView: true });
  assert.equal(visible.entries[0].can_view, true);
  const body = await store.managementRead({ scope: 'friend', key: 'synthetic-preference',
    expected_revision: 1, root_id: listed.root_id }, { authorized: true });
  assert.equal(body.content, 'synthetic note body');
  assert.equal(body.revision, 1);
  await assert.rejects(store.managementRead({ scope: 'friend', key: 'synthetic-preference',
    expected_revision: 1, root_id: 'b'.repeat(64) }, { authorized: true }), { code: 'MEMORY_STALE' });
  await assert.rejects(store.managementRead({ scope: 'friend', key: 'synthetic-preference',
    expected_revision: 2, root_id: listed.root_id }, { authorized: true }), { code: 'MEMORY_CONFLICT' });

  const missingRoot = path.join(dir, 'missing-memory');
  const missing = createMemoryStore(bindingFor(dir, missingRoot));
  const empty = await missing.managementList({ scope: 'global' });
  assert.deepEqual(empty.entries, []);
  assert.equal(empty.partial, false);
  assert.equal(existsSync(missingRoot), false, 'listing cannot create the private root');
});

test('an unmigrated legacy conversation is reported partial without being read or migrated', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'memory-legacy-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const root = path.join(dir, 'memory');
  const workspace = path.join(dir, 'workspace');
  await chmod(dir, 0o700);
  await import('node:fs/promises').then(fs => fs.mkdir(root, { recursive: true, mode: 0o700 }));
  await import('node:fs/promises').then(fs => fs.mkdir(workspace, { recursive: true, mode: 0o700 }));
  const binding = bindingFor(dir, root);
  const legacy = path.join(workspace, '.harness', 'receiver', 'synthetic-install', binding.hubInstanceId,
    binding.projectId, binding.membershipId, 'memory');
  await import('node:fs/promises').then(fs => fs.mkdir(legacy, { recursive: true, mode: 0o700 }));
  await import('node:fs/promises').then(fs => fs.writeFile(path.join(legacy, 'conversation.json'), '{}\n'));
  const store = createMemoryStore(binding);
  const listed = await store.managementList({ scope: 'conversation' });
  assert.equal(listed.partial, true, 'the legacy source is omitted and flagged, not migrated');
  assert.equal(listed.entries.length, 0);
  const canonical = path.join(root, '.harness', 'v2', binding.hubInstanceId, 'friends', binding.agentId,
    'conversations', binding.projectId, binding.membershipId, 'conversation.json');
  assert.equal(existsSync(canonical), false, 'listing must not create the migrated file');
});

test('an unsafe legacy source does not hide readable canonical conversation rows', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'memory-legacy-unsafe-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  await chmod(dir, 0o700);
  const root = path.join(dir, 'memory');
  const workspace = path.join(dir, 'workspace');
  await import('node:fs/promises').then(fs => fs.mkdir(root, { recursive: true, mode: 0o700 }));
  await import('node:fs/promises').then(fs => fs.mkdir(workspace, { recursive: true, mode: 0o700 }));
  const binding = bindingFor(dir, root);
  const store = createMemoryStore(binding);
  await store.save({ scope: 'conversation', key: 'canonical-note', content: 'synthetic canonical body' });
  const legacy = path.join(workspace, '.harness', 'receiver', 'synthetic-install', binding.hubInstanceId,
    binding.projectId, binding.membershipId, 'memory');
  await import('node:fs/promises').then(fs => fs.mkdir(legacy, { recursive: true, mode: 0o755 }));
  await import('node:fs/promises').then(fs => fs.writeFile(path.join(legacy, 'conversation.json'), '{}\n'));
  await chmod(legacy, 0o755);
  const listed = await store.managementList({ scope: 'conversation' });
  assert.equal(listed.entries.length, 1, 'the safe canonical row is still returned');
  assert.equal(listed.entries[0].key, 'canonical-note');
  assert.equal(listed.partial, true, 'the unsafe legacy source is omitted and never read or migrated');
});

test('the transient worker sends a directory receipt only for the exact route and never a body', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'memory-worker-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const instanceId = UUID(6);
  const route = { key: 'route', projectId: UUID(2), membershipId: UUID(3), generation: 1,
    workspaceRequestId: null, expiresAt: Infinity };
  const requestId = UUID(7);
  const listRequest = { request_id: requestId, membership_id: route.membershipId, receiver_instance_id: instanceId,
    generation: 1, workspace_request_id: null, operation: 'list', scope: 'friend',
    expires_at: new Date(Date.now() + 20_000).toISOString() };
  const readRequest = { ...listRequest, request_id: UUID(8), operation: 'read', key: 'synthetic-preference',
    expected_revision: 1, root_id: 'a'.repeat(64) };
  const responses = [{ request: listRequest }, { request: null }, { request: readRequest }, { request: null }];
  const posted = [];
  const hub = { post: async (url, body) => { posted.push({ url, body }); return responses.shift() ?? { request: null }; } };
  const worker = new MemoryManagement({ storeFor: async () => ({
    list: async scope => ({ scope, root_id: 'a'.repeat(64), partial: false,
      entries: [{ key: 'synthetic-preference', revision: 1, updated_at: '2026-12-10T00:00:00.000Z', can_view: false }] }),
    read: async () => { throw Object.assign(new Error('synthetic'), { code: 'MEMORY_FORBIDDEN' }); },
  }) });
  worker.configure(true, instanceId);
  await worker.sync({ hub, routes: [route] });
  assert.equal(posted[0].url, `/api/v1/projects/${route.projectId}/receiver-memory/sync`);
  assert.equal(posted[0].body.receipt, undefined);
  await worker.sync({ hub, routes: [route] });
  assert.equal(posted[1].body.receipt.state, 'ready');
  assert.equal(posted[1].body.receipt.partial, false);
  assert.equal(posted[1].body.receipt.entries.length, 1);
  assert.equal(posted[1].body.receipt.entries[0].can_view, false);
  assert.equal(JSON.stringify(posted[1].body).includes('synthetic note body'), false);
  await worker.sync({ hub, routes: [route] });
  await worker.sync({ hub, routes: [route] });
  assert.equal(posted[3].body.receipt.state, 'failed');
  assert.equal(posted[3].body.receipt.error_code, 'forbidden');
  assert.equal(posted[3].body.receipt.content, undefined);
  assert.equal(posted[3].body.receipt.entries, undefined);
});

test('an authorized worker read returns exactly one body with its revision', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'memory-read-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const instanceId = UUID(6);
  const route = { key: 'route', projectId: UUID(2), membershipId: UUID(3), generation: 1,
    workspaceRequestId: null, expiresAt: Infinity };
  const request = { request_id: UUID(11), membership_id: route.membershipId, receiver_instance_id: instanceId,
    generation: 1, workspace_request_id: null, operation: 'read', scope: 'friend', key: 'synthetic-preference',
    expected_revision: 1, root_id: 'a'.repeat(64), expires_at: new Date(Date.now() + 20_000).toISOString() };
  const posted = [];
  const hub = { post: async (url, body) => { posted.push(body); return posted.length === 1 ? { request } : { request: null }; } };
  const worker = new MemoryManagement({ storeFor: async () => ({
    list: async () => assert.fail('read must not list'),
    read: async args => {
      assert.equal(args.root_id, 'a'.repeat(64));
      assert.equal(args.expected_revision, 1);
      return { scope: 'friend', root_id: args.root_id, key: 'synthetic-preference', revision: 1,
        updated_at: '2026-12-10T00:00:00.000Z', content: 'synthetic note body' };
    },
  }) });
  worker.configure(true, instanceId);
  await worker.sync({ hub, routes: [route] });
  await worker.sync({ hub, routes: [route] });
  const receipt = posted[1].receipt;
  assert.equal(receipt.state, 'ready');
  assert.equal(receipt.content, 'synthetic note body');
  assert.equal(receipt.key, 'synthetic-preference');
  assert.equal(receipt.revision, 1);
  assert.equal(receipt.root_id, 'a'.repeat(64));
});

test('a request for another membership or receiver instance is stale and carries no metadata', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'memory-stale-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const instanceId = UUID(6);
  const route = { key: 'route', projectId: UUID(2), membershipId: UUID(3), generation: 1,
    workspaceRequestId: null, expiresAt: Infinity };
  const request = { request_id: UUID(9), membership_id: UUID(10), receiver_instance_id: instanceId,
    generation: 1, workspace_request_id: null, operation: 'list', scope: 'global',
    expires_at: new Date(Date.now() + 20_000).toISOString() };
  const posted = [];
  const hub = { post: async (url, body) => { posted.push(body); return posted.length === 1 ? { request } : { request: null }; } };
  const worker = new MemoryManagement({ storeFor: async () => ({ list: async () => assert.fail('stale must not read'),
    read: async () => assert.fail('stale must not read') }) });
  worker.configure(true, instanceId);
  await worker.sync({ hub, routes: [route] });
  await worker.sync({ hub, routes: [route] });
  assert.equal(posted[1].receipt.state, 'failed');
  assert.equal(posted[1].receipt.error_code, 'stale');
  assert.equal(posted[1].receipt.scope, undefined);
  assert.equal(posted[1].receipt.entries, undefined);
});
