import test from 'node:test';
import assert from 'node:assert/strict';
import { link, mkdtemp, mkdir, realpath, writeFile, rm, symlink } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { WorkspaceResourcesControl, listWorkspaceDirectories, readWorkspaceResource, RESOURCE_MAX_BYTES, validResourcePath } from '../workspace-resources.mjs';
import { Connector } from '../connector.mjs';
import { isSingleLinkFile } from '../public-file.mjs';

async function fixture(t) {
  const base = await mkdtemp(path.join(await realpath(os.tmpdir()), 'hub-resources-'));
  t.after(() => rm(base, { recursive: true, force: true }));
  const root = path.join(base, 'root');
  await mkdir(root);
  return { base, root };
}

test('lists directories lazily and reads exact bounded bytes without private state', async t => {
  const { root } = await fixture(t);
  await mkdir(path.join(root, 'nested'));
  await mkdir(path.join(root, '.harness'));
  await mkdir(path.join(root, '.git'));
  await writeFile(path.join(root, '.harness', 'state.json'), 'fixed private state');
  const bytes = Buffer.from([0, 255, 1, 2, 13, 10]);
  await writeFile(path.join(root, 'nested', 'fixed.bin'), bytes);
  const listing = await readWorkspaceResource(root, '', 'list');
  assert.equal(listing.state, 'ready');
  assert.deepEqual(listing.entries.map(row => row.name), ['nested']);
  assert.equal(listing.entries[0].relative_path, 'nested');
  const nested = await readWorkspaceResource(root, 'nested', 'list');
  assert.equal(nested.entries[0].relative_path, 'nested/fixed.bin');
  assert.equal(nested.entries[0].size_bytes, bytes.length);
  const read = await readWorkspaceResource(root, 'nested/fixed.bin', 'read');
  assert.deepEqual(Buffer.from(read.content_base64, 'base64'), bytes);
});

test('rejects traversal, alternate separators, absolute paths and private aliases', async t => {
  const { root } = await fixture(t);
  for (const value of ['../outside', '/outside', 'C:/outside', 'a\\b', '.git/config', 'a/.HARNESS/state',
    'a//b', 'a/./b', '.harness.', '.git ', 'a\0b']) {
    assert.equal(validResourcePath(value), false, value);
    assert.deepEqual(await readWorkspaceResource(root, value, 'read'), { state: 'failed', error_code: 'invalid_path' });
  }
  assert.deepEqual(await readWorkspaceResource(root, '', 'execute'), { state: 'failed', error_code: 'invalid_path' });
});

test('workspace resource and directory listings exclude the entire configured private memory root', async t => {
  const { root } = await fixture(t);
  const memoryRoot = path.join(root, 'receiver-memory');
  const memoryFolder = path.join(memoryRoot, '.harness', 'v2', 'fixture-hub');
  await mkdir(memoryFolder, { recursive: true });
  await mkdir(path.join(root, 'public-directory'));
  await writeFile(path.join(root, 'public.txt'), 'synthetic public text');
  await writeFile(path.join(memoryRoot, 'local-metadata.txt'), 'synthetic private metadata');
  await writeFile(path.join(memoryFolder, 'global.json'), 'synthetic private note');
  const options = { excludedRoots: [memoryRoot] };
  const listing = await readWorkspaceResource(root, '', 'list', options);
  assert.equal(listing.state, 'ready');
  assert.deepEqual(listing.entries.map(entry => entry.name), ['public-directory', 'public.txt']);
  assert.deepEqual((await listWorkspaceDirectories(root, '', options)).entries,
    [{ name: 'public-directory', relative_path: 'public-directory' }]);
  for (const [relative, operation] of [['receiver-memory', 'list'], ['receiver-memory/local-metadata.txt', 'read']]) {
    assert.deepEqual(await readWorkspaceResource(root, relative, operation, options),
      { state: 'failed', error_code: 'invalid_path' });
  }
  assert.deepEqual(await listWorkspaceDirectories(root, 'receiver-memory', options), { state: 'failed', error_code: 'invalid_path' });
  assert.deepEqual(await readWorkspaceResource(memoryRoot, '', 'list', options), { state: 'failed', error_code: 'invalid_path' });
  // Even without an explicit memory root, the reserved metadata directory is private.
  assert.deepEqual(await readWorkspaceResource(root, 'receiver-memory/.harness/v2/fixture-hub/global.json', 'read'),
    { state: 'failed', error_code: 'invalid_path' });
});

test('workspace resource roots must resolve to their own canonical directory identity', async t => {
  const { base, root } = await fixture(t);
  const canonical = path.join(root, 'public-directory');
  await mkdir(canonical);
  const otherName = path.join(base, 'public-parent-reference');
  try { await symlink(root, otherName, process.platform === 'win32' ? 'junction' : 'dir'); }
  catch (error) { if (error.code === 'EPERM') return t.skip('OS does not permit test symlinks'); throw error; }
  assert.equal((await readWorkspaceResource(canonical, '', 'list')).state, 'ready');
  assert.deepEqual(await readWorkspaceResource(path.join(otherName, 'public-directory'), '', 'list'),
    { state: 'failed', error_code: 'invalid_path' });
});

test('resource projection omits multiply-linked ordinary files and requires a known single link', async t => {
  const { root } = await fixture(t);
  const first = path.join(root, 'ordinary.txt'), second = path.join(root, 'second-fixture.txt');
  await writeFile(first, 'synthetic shared file');
  await writeFile(path.join(root, 'independent.txt'), 'synthetic independent file');
  try { await link(first, second); }
  catch (error) { if (['EPERM', 'ENOTSUP', 'EOPNOTSUPP', 'EXDEV'].includes(error.code)) return t.skip('Test filesystem does not support hard links'); throw error; }
  assert.deepEqual((await readWorkspaceResource(root, '', 'list')).entries.map(entry => entry.name), ['independent.txt']);
  for (const relative of ['ordinary.txt', 'second-fixture.txt']) {
    assert.deepEqual(await readWorkspaceResource(root, relative, 'read'), { state: 'failed', error_code: 'invalid_path' });
  }
  const ordinary = await readWorkspaceResource(root, 'independent.txt', 'read');
  assert.equal(Buffer.from(ordinary.content_base64, 'base64').toString(), 'synthetic independent file');
  for (const nlink of [undefined, null, 0, 0n, 2, 2n]) assert.equal(isSingleLinkFile({ isFile: () => true, nlink }), false);
  for (const nlink of [1, 1n]) assert.equal(isSingleLinkFile({ isFile: () => true, nlink }), true);
});

test('never follows directory or file links outside the confirmed root', async t => {
  const { root, base } = await fixture(t);
  const outside = path.join(base, 'outside');
  await mkdir(outside);
  await writeFile(path.join(outside, 'fixed.txt'), 'fixed outside text');
  try { await symlink(outside, path.join(root, 'linked'), process.platform === 'win32' ? 'junction' : 'dir'); }
  catch (error) { if (error.code === 'EPERM') return t.skip('OS does not permit test symlinks'); throw error; }
  assert.deepEqual((await readWorkspaceResource(root, '', 'list')).entries, []);
  assert.deepEqual(await readWorkspaceResource(root, 'linked/fixed.txt', 'read'), { state: 'failed', error_code: 'invalid_path' });
  assert.equal((await readWorkspaceResource(path.join(root, 'linked'), '', 'list')).state, 'failed');
});

test('file size limit is exact and huge directory results are bounded', async t => {
  const { root } = await fixture(t);
  await writeFile(path.join(root, 'bounded.bin'), Buffer.alloc(RESOURCE_MAX_BYTES));
  assert.equal(Buffer.from((await readWorkspaceResource(root, 'bounded.bin', 'read')).content_base64, 'base64').length, RESOURCE_MAX_BYTES);
  await writeFile(path.join(root, 'bounded.bin'), Buffer.alloc(RESOURCE_MAX_BYTES + 1));
  assert.deepEqual(await readWorkspaceResource(root, 'bounded.bin', 'read'), { state: 'failed', error_code: 'too_large' });
  for (let i = 0; i < 501; i++) await writeFile(path.join(root, `fixed-${i}.txt`), 'fixed');
  const listing = await readWorkspaceResource(root, '', 'list');
  assert.equal(listing.entries.length, 500);
  assert.equal(listing.truncated, true);
});

test('sync executes only the exact root and active identity, never an expired or foreign request', async t => {
  const { root } = await fixture(t);
  await writeFile(path.join(root, 'fixed.txt'), 'fixed test text');
  const route = { projectId: 'project', membershipId: 'member', generation: 2, requestId: 'workspace', directory: root };
  const control = new WorkspaceResourcesControl();
  control.configure(true, 'hub');
  const request = { request_id: 'resource', membership_id: 'member', receiver_instance_id: 'instance', generation: 2,
    workspace_request_id: 'workspace', actual_path: root, relative_path: 'fixed.txt', operation: 'read',
    expires_at: new Date(Date.now() + 10000).toISOString() };
  let receipts = [];
  let offered = request;
  const hub = { async post(endpoint, body) { assert.equal(endpoint, '/api/v1/projects/project/receiver-resources/sync');
    if (body.receipt) { receipts.push(body.receipt); return {}; } return { request: offered }; } };
  for (const patch of [{ actual_path: path.dirname(root) }, { generation: 1 }, { receiver_instance_id: 'other' },
    { workspace_request_id: 'old' }, { expires_at: new Date(0).toISOString() }]) {
    offered = { ...request, ...patch };
    await control.sync({ hub, instanceId: 'instance', routes: [route] });
    assert.equal(receipts.length, 0);
  }
  offered = request;
  await control.sync({ hub, instanceId: 'instance', routes: [route] });
  assert.equal(receipts.length, 1);
  assert.equal(receipts[0].request_id, 'resource');
  assert.equal(Buffer.from(receipts[0].content_base64, 'base64').toString(), 'fixed test text');
  // A native Windows root reported by a WSL-hosted receiver may have a distinct
  // local mapping; the RPC still matches the exact reported root.
  offered = { ...request, actual_path: 'C:\\fixed-native-root' };
  await control.sync({ hub, instanceId: 'instance', routes: [{ ...route, directory: offered.actual_path, localDirectory: root }] });
  assert.equal(receipts.length, 2);
  assert.equal(Buffer.from(receipts[1].content_base64, 'base64').toString(), 'fixed test text');
  control.configure(false, 'hub');
  await control.sync({ hub: { post() { throw Error('disabled control polled'); } }, routes: [route] });
});

test('Connector supplies trusted private roots to resource sync and the receipt excludes them', async t => {
  const { base, root } = await fixture(t);
  const memoryRoot = path.join(root, 'private-notes'), stateDir = path.join(base, 'state');
  await mkdir(memoryRoot);
  await writeFile(path.join(memoryRoot, 'metadata.txt'), 'synthetic private metadata');
  await writeFile(path.join(root, 'visible.txt'), 'synthetic public text');
  const route = { binding: { project: { project_id: 'project' }, membershipId: 'member' },
    workspace: { workspaceGeneration: 2, workspaceRequestId: 'workspace', receipt: { state: 'ready', actual_path: root } },
    workspaceResolved: { directory: root } };
  const control = new WorkspaceResourcesControl();
  control.configure(true, 'hub');
  const receipts = [];
  let relative = '';
  let operation = 'list';
  const hub = { async post(_endpoint, body) {
    if (body.receipt) { receipts.push(body.receipt); return {}; }
    return { request: { request_id: 'resource', membership_id: 'member', receiver_instance_id: 'instance', generation: 2,
      workspace_request_id: 'workspace', actual_path: root, relative_path: relative, operation,
      expires_at: new Date(Date.now() + 10000).toISOString() } };
  } };
  const connector = Object.assign(Object.create(Connector.prototype), { config: { memoryRoot }, store: { dir: stateDir },
    resources: control, hub, instanceId: 'instance', routes: new Map([['route', route]]), current: () => true, renew: () => true });
  await connector.syncWorkspaceResources();
  assert.deepEqual(receipts[0].entries.map(entry => entry.name), ['visible.txt']);
  relative = 'private-notes/metadata.txt'; operation = 'read';
  await connector.syncWorkspaceResources();
  assert.deepEqual(receipts[1], { request_id: 'resource', state: 'failed', error_code: 'invalid_path' });
});
