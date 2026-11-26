import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, realpath, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { Connector } from '../connector.mjs';
import { inspectBrowseRoots, listAbsoluteReceiverDirectories, ReceiverEndpointProfileSync, verifyDirectoryReadOnly } from '../endpoint-profile.mjs';
import { HubClient } from '../hub/http.mjs';

const REQUEST_ID = '11111111-1111-4111-8111-111111111111';
const pathKind = process.platform === 'win32' ? 'windows' : 'posix';
const linkKind = process.platform === 'win32' ? 'junction' : 'dir';

async function fixture(t) {
  const base = await mkdtemp(path.join(os.tmpdir(), 'hh-directory-v2-'));
  t.after(() => rm(base, { recursive: true, force: true }));
  const root = path.join(base, 'published');
  const outside = path.join(base, '\u6d4b\u8bd5 workspace');
  const stateDir = path.join(outside, 'receiver-state');
  await Promise.all([
    mkdir(path.join(root, 'legacy-child'), { recursive: true }),
    mkdir(path.join(outside, 'nested folder'), { recursive: true }),
    mkdir(path.join(outside, '.harness', 'private'), { recursive: true }),
    mkdir(path.join(stateDir, 'private'), { recursive: true }),
  ]);
  await writeFile(path.join(outside, 'do-not-read.txt'), 'synthetic');
  const profile = { display_name: 'Synthetic receiver', path_kind: pathKind, browse_roots: [await realpath(root)] };
  const syncOptions = { profile, store: { installationId: 'synthetic-installation' }, instanceId: 'synthetic-instance', stateDir };
  return { base, root, outside, stateDir, syncOptions };
}

function absoluteRequest(absolutePath, fields = {}) {
  return { request_id: REQUEST_ID, root: '', relative_path: '', absolute_path: absolutePath,
    expires_at: new Date(Date.now() + 60000).toISOString(), ...fields };
}

test('absolute browse lists only immediate public directories outside the advertised roots', async t => {
  const { outside, stateDir } = await fixture(t);
  const child = path.join(outside, 'nested folder');
  await mkdir(path.join(child, 'not immediate'));
  await symlink(path.join(outside, '.harness'), path.join(outside, 'harness-alias'), linkKind);
  await symlink(stateDir, path.join(outside, 'state-alias'), linkKind);
  if (pathKind === 'posix') await mkdir(path.join(outside, 'valid:\\name'));

  const entries = [{ name: 'nested folder', relative_path: 'nested folder' }];
  if (pathKind === 'posix') entries.push({ name: 'valid:\\name', relative_path: 'valid:\\name' });
  assert.deepEqual(await listAbsoluteReceiverDirectories(outside, { stateDir }), {
    state: 'ready', canonical_path: await realpath(outside), entries,
  });
  for (const name of ['.harness', 'receiver-state', 'harness-alias', 'state-alias']) {
    assert.deepEqual(await listAbsoluteReceiverDirectories(path.join(outside, name, 'private'), { stateDir }),
      { state: 'failed', error_code: 'private_directory' });
  }
  const publicAlias = path.join(outside, 'public-alias');
  await symlink(child, publicAlias, linkKind);
  assert.equal((await listAbsoluteReceiverDirectories(publicAlias, { stateDir })).canonical_path, await realpath(child));
});

test('absolute browse rejects ambiguous paths, control characters and device paths', async t => {
  const { outside, stateDir } = await fixture(t);
  for (const value of ['relative/dir', 'C:relative', '\\drive-relative', '\\\\?\\C:\\work',
    '//?/C:/work', '\\\\.\\C:\\work', '\\??\\C:\\work', '\n' + outside, outside + '\t']) {
    assert.deepEqual(await listAbsoluteReceiverDirectories(value, { stateDir }), { state: 'failed', error_code: 'invalid_path' });
  }
  assert.deepEqual(await listAbsoluteReceiverDirectories(path.join(outside, 'not found'), { stateDir }),
    { state: 'failed', error_code: 'not_found' });
  assert.deepEqual(await listAbsoluteReceiverDirectories(path.join(outside, 'do-not-read.txt'), { stateDir }),
    { state: 'failed', error_code: 'not_directory' });
  if (pathKind === 'windows') {
    for (const child of ['NUL.txt', 'con', 'nested:ads', 'asterisk*']) {
      assert.deepEqual(await listAbsoluteReceiverDirectories(path.join(outside, child), { stateDir }),
        { state: 'failed', error_code: 'invalid_path' });
    }
    const mounted = '/mnt/' + outside[0].toLowerCase() + outside.slice(2).replaceAll('\\', '/');
    assert.equal((await listAbsoluteReceiverDirectories(mounted, { stateDir })).canonical_path, await realpath(outside));
  }
});

test('absolute browse reports truncation after the existing 500 directory limit', async t => {
  const { outside, stateDir } = await fixture(t);
  for (let first = 0; first < 501; first += 50) {
    await Promise.all(Array.from({ length: Math.min(50, 501 - first) }, (_, i) =>
      mkdir(path.join(outside, 'fixture-' + (first + i)))));
  }
  const receipt = await listAbsoluteReceiverDirectories(outside, { stateDir });
  assert.equal(receipt.state, 'ready');
  assert.equal(receipt.entries.length, 500);
  assert.equal(receipt.truncated, true);
});

test('configured memory root is private in profile discovery, legacy/absolute browsing and directory verification', async t => {
  const { base, root, stateDir, syncOptions } = await fixture(t);
  const memoryRoot = path.join(root, 'receiver-memory');
  await mkdir(path.join(memoryRoot, 'local-metadata'), { recursive: true });
  const config = { memoryRoot, hub: { browseRoots: [memoryRoot] } };
  // The Receiver's explicit configured root takes precedence over its environment.
  const env = { HARNESSHUB_MEMORY_STATE_DIR: path.join(base, 'other-memory-root') };
  const inspected = await inspectBrowseRoots({ config, env, native: { workspace: root }, stateDir });
  assert.deepEqual(inspected.published, [await realpath(root)]);
  assert.equal(inspected.entries.find(entry => entry.source === 'config')?.reason, 'private_directory');
  assert.deepEqual((await listAbsoluteReceiverDirectories(root, { config, env, stateDir })).entries,
    [{ name: 'legacy-child', relative_path: 'legacy-child' }]);
  assert.deepEqual(await listAbsoluteReceiverDirectories(memoryRoot, { config, env, stateDir }),
    { state: 'failed', error_code: 'private_directory' });
  // Env-only configuration has the same boundary as the explicit Receiver root.
  assert.deepEqual(await verifyDirectoryReadOnly(memoryRoot, { env: { HARNESSHUB_MEMORY_STATE_DIR: memoryRoot }, stateDir }),
    { state: 'failed', error_code: 'private_directory' });

  const sync = new ReceiverEndpointProfileSync();
  sync.configure(true, 'memory-private', { absoluteBrowse: true, directoryVerify: true });
  const posts = [];
  const replies = [
    { request: { ...absoluteRequest(root), absolute_path: null, root } },
    { request: absoluteRequest(memoryRoot) },
    { verify_request: { request_id: REQUEST_ID, path: memoryRoot, expires_at: new Date(Date.now() + 60000).toISOString() } },
    {},
  ];
  await sync.sync({ ...syncOptions, config, env, hub: { async post(_url, body) {
    posts.push(body); return replies[posts.length - 1];
  } } });
  assert.deepEqual(posts[1].receipt.entries, [{ name: 'legacy-child', relative_path: 'legacy-child' }]);
  assert.deepEqual(posts[2].receipt, { request_id: REQUEST_ID, state: 'failed', error_code: 'private_directory' });
  assert.deepEqual(posts[3].verify_receipt, { request_id: REQUEST_ID, state: 'failed', error_code: 'private_directory' });
});

test('sync advertises and processes absolute and wait capabilities independently', async t => {
  const { root, outside, syncOptions } = await fixture(t);
  const sync = new ReceiverEndpointProfileSync();
  const posts = [];
  const hub = { post: async (url, body) => {
    posts.push(body);
    if (posts.length === 1 || posts.length === 3) return { request: absoluteRequest(outside) };
    if (posts.length === 5) return { request: { ...absoluteRequest(outside), absolute_path: null, root } };
    return {};
  } };
  sync.configure(true, 'legacy');
  await sync.sync({ hub, ...syncOptions });
  assert.equal(Object.hasOwn(posts[0].profile, 'supports_absolute_browse'), false);
  assert.equal(Object.hasOwn(posts[0], 'wait_ms'), false);
  assert.equal(posts[1].receipt.error_code, 'forbidden');
  sync.configure(true, 'modern', { absoluteBrowse: true, endpointWait: true });
  await sync.sync({ hub, ...syncOptions });
  assert.equal(posts[2].profile.supports_absolute_browse, true);
  assert.equal(posts[2].wait_ms, 8000);
  assert.equal(Object.hasOwn(posts[3], 'wait_ms'), false);
  assert.equal(posts[3].receipt.canonical_path, await realpath(outside));
  await sync.sync({ hub, ...syncOptions });
  assert.equal(posts[4].wait_ms, 8000);
  assert.equal(Object.hasOwn(posts[5], 'wait_ms'), false);
  assert.deepEqual(posts[5].receipt.entries, [{ name: 'legacy-child', relative_path: 'legacy-child' }]);
  for (const [name, options] of [['browse', { absoluteBrowse: true }], ['wait', { endpointWait: true }]]) {
    sync.configure(true, name, options);
    await sync.sync({ hub, ...syncOptions });
    const post = posts.at(-1);
    assert.equal(Boolean(post.profile.supports_absolute_browse), name === 'browse');
    assert.equal(Boolean(post.wait_ms), name === 'wait');
  }
});

test('absolute directory jobs require legacy fields to be empty and honor expiry', async t => {
  const { outside, syncOptions } = await fixture(t);
  const sync = new ReceiverEndpointProfileSync();
  const stale = new Date(0).toISOString();
  for (const [fields, error] of [[{ root: 'unexpected' }, 'invalid_path'],
    [{ relative_path: 'unexpected' }, 'invalid_path'], [{ expires_at: stale }, 'stale']]) {
    const request = absoluteRequest(outside, fields);
    assert.deepEqual(await sync.receiptFor(request, syncOptions.profile, { absoluteBrowse: true }),
      { request_id: REQUEST_ID, state: 'failed', error_code: error });
  }
});

test('an active wait is shared and capability changes abort it without posting stale receipts', async t => {
  const { outside, syncOptions } = await fixture(t);
  const sync = new ReceiverEndpointProfileSync();
  const posts = [];
  const hub = { post: async (url, body, { signal }) => {
    posts.push(body);
    if (posts.length !== 1) return {};
    return new Promise(resolve => signal.addEventListener('abort', () => resolve({ request: absoluteRequest(outside) }), { once: true }));
  } };
  sync.configure(true, 'modern', { absoluteBrowse: true, endpointWait: true });
  const first = sync.sync({ hub, ...syncOptions });
  const overlapping = sync.sync({ hub, ...syncOptions });
  assert.equal(posts.length, 1);
  sync.configure(true, 'legacy');
  await Promise.all([first, overlapping]);
  await sync.sync({ hub, ...syncOptions });
  assert.equal(posts.length, 2);
  assert.equal(Object.hasOwn(posts[1], 'wait_ms'), false);
  assert.equal(Object.hasOwn(posts[1], 'receipt'), false);
});

test('failed immediate replies are retried before rearming the wait', async t => {
  const { outside, syncOptions } = await fixture(t);
  const sync = new ReceiverEndpointProfileSync();
  const posts = [];
  const hub = { post: async (url, body) => {
    posts.push(body);
    if (posts.length === 1) return { request: absoluteRequest(outside) };
    if (posts.length === 2) throw new Error('synthetic transport failure');
    return {};
  } };
  sync.configure(true, 'hub', { absoluteBrowse: true, endpointWait: true });
  await assert.rejects(sync.sync({ hub, ...syncOptions }), /synthetic transport failure/);
  await sync.sync({ hub, ...syncOptions });
  await sync.sync({ hub, ...syncOptions });
  assert.deepEqual(posts[2].receipt, posts[1].receipt);
  assert.equal(Object.hasOwn(posts[2], 'wait_ms'), false);
  assert.equal(posts[3].wait_ms, 8000);
});

test('connector preserves legacy polling and backs off repeated V2 failures and empty replies', async () => {
  const scheduled = [];
  const receiver = {
    endpointProfileSync: { endpointWait: false },
    later: (operation, delay) => scheduled.push({ operation, delay }),
    pollEndpointProfile: Connector.prototype.pollEndpointProfile,
    syncEndpointProfile: async () => false,
    handleFailure: async () => {},
  };
  const expectDelay = async delay => {
    const next = scheduled.shift();
    assert.equal(next.delay, delay);
    await next.operation();
  };
  receiver.pollEndpointProfile();
  await expectDelay(0);
  await expectDelay(1000);
  receiver.endpointProfileSync.endpointWait = true;
  await expectDelay(1000);
  receiver.syncEndpointProfile = async () => true;
  await expectDelay(1000);
  receiver.syncEndpointProfile = async () => { throw new Error('synthetic transport failure'); };
  await expectDelay(40);
  await expectDelay(1000);
  await expectDelay(2000);
  assert.equal(scheduled[0].delay, 4000);
});

test('meta sends the group, directory and background task negotiation headers', async t => {
  const server = createServer((request, response) => {
    response.setHeader('Content-Type', 'application/json');
    response.end(JSON.stringify({ data: {
      group: request.headers['x-harnesshub-receiver-group-workflows'],
      directory: request.headers['x-harnesshub-receiver-directory-v2'],
      details: request.headers['x-harnesshub-background-task-details'],
    } }));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => server.close(resolve)));
  const hub = new HubClient({ baseUrl: 'http://127.0.0.1:' + server.address().port, token: 'synthetic-test' });
  assert.deepEqual(await hub.meta(), { group: '1', directory: '1', details: '1' });
});

test('a pending HTTP wait exchanges a directory job and immediate receipt', { timeout: 5000 }, async t => {
  const { outside, syncOptions } = await fixture(t);
  let releaseWait;
  let receiveReceipt;
  const waiting = new Promise(resolve => { releaseWait = resolve; });
  const receiptArrived = new Promise(resolve => { receiveReceipt = resolve; });
  const server = createServer(async (request, response) => {
    const chunks = [];
    for await (const chunk of request) chunks.push(chunk);
    const body = JSON.parse(Buffer.concat(chunks).toString());
    response.setHeader('Content-Type', 'application/json');
    if (body.wait_ms === 8000) {
      releaseWait(response);
      return;
    }
    receiveReceipt(body);
    response.end(JSON.stringify({ data: {} }));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => {
    server.closeAllConnections();
    return new Promise(resolve => server.close(resolve));
  });
  const hub = new HubClient({ baseUrl: 'http://127.0.0.1:' + server.address().port, token: 'synthetic-test' });
  const sync = new ReceiverEndpointProfileSync();
  sync.configure(true, 'hub', { absoluteBrowse: true, endpointWait: true });
  const synced = sync.sync({ hub, ...syncOptions });
  const response = await waiting;
  const started = performance.now();
  response.end(JSON.stringify({ data: { request: absoluteRequest(outside) } }));
  const body = await receiptArrived;
  t.diagnostic('Directory job release to receipt over loopback: ' + (performance.now() - started).toFixed(1) + ' ms');
  assert.equal(Object.hasOwn(body, 'wait_ms'), false);
  assert.equal(body.receipt.canonical_path, await realpath(outside));
  await synced;
});
