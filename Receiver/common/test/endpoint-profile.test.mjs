import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, realpath, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import { HubClient } from '../hub/http.mjs';
import {
  buildEndpointProfile,
  ENDPOINT_SYNC_PATH,
  inspectBrowseRoots,
  isInsideBrowseRoots,
  normalizeConfiguredBrowseRoots,
  readEndpointProfileSnapshot,
  ReceiverEndpointProfileSync,
  verifyDirectoryReadOnly,
  workspaceDeviceFingerprint,
} from '../endpoint-profile.mjs';
import { listWorkspaceDirectories } from '../workspace-resources.mjs';
import { Connector } from '../connector.mjs';

const REQUEST = '11111111-1111-4111-8111-111111111111';
const SECOND = '22222222-2222-4222-8222-222222222222';
const nativePlatform = process.platform;
const nativePathKind = nativePlatform === 'win32' ? 'windows' : 'posix';
const noFingerprint = async () => { throw new Error('synthetic unavailable device fingerprint'); };

async function fixture(t) {
  const directory = await mkdtemp(path.join(await realpath(os.tmpdir()), 'endpoint-profile-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const root = path.join(directory, 'workspace');
  await mkdir(path.join(root, 'alpha'), { recursive: true });
  await mkdir(path.join(root, 'beta'), { recursive: true });
  await writeFile(path.join(root, 'alpha', 'nested.txt'), 'synthetic');
  await writeFile(path.join(root, 'file.txt'), 'synthetic');
  await symlink(path.join(root, 'alpha'), path.join(root, 'linked'), process.platform === 'win32' ? 'junction' : 'dir');
  const extra = path.join(directory, 'extra');
  await mkdir(path.join(extra, 'content'), { recursive: true });
  return { directory, root, extra };
}

function profileOf(root, extra) {
  return { display_name: 'Synthetic endpoint', default_workspace: root, path_kind: nativePathKind, browse_roots: [root, extra] };
}

function fakeHub(responses) {
  const posts = [];
  let index = 0;
  return {
    posts,
    post: async (url, body) => {
      posts.push({ url, body: structuredClone(body) });
      return responses[index++] ?? {};
    }
  };
}

function request(requestId, root, relativePath = '', expiresAt = Date.now() + 60000) {
  return { request_id: requestId, root, relative_path: relativePath, expires_at: new Date(expiresAt).toISOString() };
}

test('the default receiver name distinguishes installations on the same host', async t => {
  const f = await fixture(t);
  const first = await buildEndpointProfile({ config: { hub: {} }, native: { workspace: f.root },
    env: {}, platform: nativePlatform, wsl: false, exec: noFingerprint, installationId: 'aaaaaaaa-1111-4111-8111-111111111111' });
  const second = await buildEndpointProfile({ config: { hub: {} }, native: { workspace: f.root },
    env: {}, platform: nativePlatform, wsl: false, exec: noFingerprint, installationId: 'bbbbbbbb-2222-4222-8222-222222222222' });
  assert.match(first.display_name, / \u00b7 aaaaaaaa$/);
  assert.match(second.display_name, / \u00b7 bbbbbbbb$/);
  assert.notEqual(first.display_name, second.display_name);

  const posts = [];
  const sync = new ReceiverEndpointProfileSync();
  sync.configure(true, 'hub-a');
  await sync.sync({ hub: { post: async (url, body) => { posts.push(body); return {}; } },
    store: { installationId: 'cccccccc-3333-4333-8333-333333333333' }, instanceId: 'instance-a',
    config: { hub: {} }, native: { workspace: f.root }, env: {}, platform: nativePlatform, wsl: false, exec: noFingerprint });
  assert.match(posts[0].profile.display_name, / \u00b7 cccccccc$/);
});

test('configured browse roots are bounded and reject non-path values', () => {
  assert.deepEqual(normalizeConfiguredBrowseRoots(undefined), []);
  assert.deepEqual(normalizeConfiguredBrowseRoots([' /synthetic/root ']), ['/synthetic/root']);
  assert.throws(() => normalizeConfiguredBrowseRoots('/synthetic/root'), /browse_roots/);
  assert.throws(() => normalizeConfiguredBrowseRoots(['relative/root']), /browse_roots/);
  assert.throws(() => normalizeConfiguredBrowseRoots(Array.from({ length: 17 }, (_, i) => `/root-${i}`)), /browse_roots/);
  assert.throws(() => normalizeConfiguredBrowseRoots([`/${'x'.repeat(501)}`]), /browse_roots/);
});

test('profile reports the receiver name, default workspace and only existing canonical roots', async t => {
  const f = await fixture(t);
  const profile = await buildEndpointProfile({ config: { hub: { suggestedName: '  Company  ' } },
    native: { workspace: f.root }, env: { HARNESSHUB_BROWSE_ROOTS: JSON.stringify([f.extra]) }, platform: nativePlatform, wsl: false, exec: noFingerprint });
  assert.equal(profile.display_name, 'Company');
  assert.equal(profile.default_workspace, f.root);
  assert.equal(profile.path_kind, nativePathKind);
  assert.deepEqual(profile.browse_roots, [f.root, f.extra]);
  assert.equal(profile.device_fingerprint, undefined);
});

test('hub.browse_roots adds explicit content roots beyond the default workspace', async t => {
  const f = await fixture(t);
  const profile = await buildEndpointProfile({ config: { hub: { suggestedName: 'Company', browseRoots: [f.extra] } },
    native: { workspace: f.root }, env: {}, platform: nativePlatform, wsl: false, exec: noFingerprint });
  assert.deepEqual(profile.browse_roots, [f.root, f.extra]);
});

test('path kind distinguishes WSL and extra roots can be a platform path list', async t => {
  const f = await fixture(t);
  const profile = await buildEndpointProfile({ config: { hub: {} }, native: { workspace: f.root },
    env: { HARNESSHUB_BROWSE_ROOTS: f.extra }, platform: nativePlatform, wsl: nativePlatform !== 'win32', exec: noFingerprint });
  assert.equal(profile.path_kind, nativePathKind);
  assert.deepEqual(profile.browse_roots, [f.root, f.extra]);
  const wslProfile = await buildEndpointProfile({ config: { hub: {} }, native: { workspace: '/synthetic/workspace' },
    env: {}, platform: 'linux', wsl: true, exec: noFingerprint });
  assert.equal(wslProfile.path_kind, 'posix');
});

test('Windows MachineGuid fingerprint is lower-case hexadecimal and other namespaces have none', async () => {
  const calls = [];
  const fingerprint = await workspaceDeviceFingerprint({ platform: 'win32', exec: async (file, args) => {
    calls.push({ file, args });
    return { stdout: 'HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Cryptography\r\n    MachineGuid    REG_SZ    12345678-1234-1234-1234-123456789ABC\r\n' };
  } });
  assert.match(fingerprint, /^[a-f0-9]{64}$/);
  assert.equal(calls[0].file, 'reg.exe');
  assert.equal(await workspaceDeviceFingerprint({ platform: 'linux', exec: async () => { throw new Error('must not run'); } }), null);
});

test('native Windows returns the same fingerprint from the worker as from a direct lookup',
  { skip: nativePlatform !== 'win32' }, async () => {
    const direct = await workspaceDeviceFingerprint({ exec: promisify(execFile) });
    const threaded = await workspaceDeviceFingerprint();
    assert.ok(/^[a-f0-9]{64}$/.test(threaded ?? ''), 'the worker must return a fingerprint');
    assert.ok(threaded === direct, 'moving the query into a worker must preserve the existing fingerprint');

    const controller = new AbortController();
    const lookup = workspaceDeviceFingerprint({ signal: controller.signal });
    controller.abort();
    assert.equal(await lookup, null);
  });

test('an interrupted fingerprint lookup does not publish or cache an incomplete profile', { timeout: 10000 }, async () => {
  const sync = new ReceiverEndpointProfileSync();
  const lookupStarted = Promise.withResolvers();
  const posts = [];
  let reads = 0;
  const args = {
    hub: {
      async post(_resource, body) {
        posts.push(body.profile);
        return {};
      },
    },
    store: { installationId: 'synthetic-installation' },
    instanceId: 'synthetic-receiver',
    platform: 'win32',
    wsl: false,
    env: {},
    async exec(_file, _args, { signal }) {
      if (++reads === 1) {
        lookupStarted.resolve();
        await new Promise((_, reject) => signal.addEventListener('abort', () => reject(signal.reason), { once: true }));
      }
      return { stdout: 'MachineGuid    REG_SZ    12345678-1234-1234-1234-123456789ABC' };
    },
  };

  sync.configure(true, 'first-hub');
  const interrupted = sync.sync(args);
  await lookupStarted.promise;
  sync.configure(true, 'next-hub');
  await interrupted;
  assert.equal(posts.length, 0);

  await sync.sync(args);
  assert.equal(reads, 2);
  assert.equal(posts.length, 1);
  assert.match(posts[0].device_fingerprint, /^[a-f0-9]{64}$/);
});

test('directory listing returns directories only, excludes symlinks and stays inside the root', async t => {
  const f = await fixture(t);
  const listing = await listWorkspaceDirectories(f.root, '');
  assert.equal(listing.state, 'ready');
  assert.deepEqual(listing.entries.map(entry => entry.name), ['alpha', 'beta']);
  assert.deepEqual(await listWorkspaceDirectories(f.root, '../outside'), { state: 'failed', error_code: 'invalid_path' });
  assert.deepEqual(await listWorkspaceDirectories(f.root, 'file.txt'), { state: 'failed', error_code: 'unavailable' });
});

test('sync sends the profile, then only directory receipts, and keeps receipts inside advertised roots', async t => {
  const f = await fixture(t);
  const hub = fakeHub([{ request: request(REQUEST, f.root) }, { request: request(SECOND, f.extra) }, {}]);
  const sync = new ReceiverEndpointProfileSync({ now: () => Date.now(), profile: profileOf(f.root, f.extra) });
  sync.configure(true, 'hub-a');
  await sync.sync({ hub, store: { installationId: 'installation-a' }, instanceId: 'instance-a' });

  assert.deepEqual(hub.posts.map(post => post.url), [ENDPOINT_SYNC_PATH, ENDPOINT_SYNC_PATH, ENDPOINT_SYNC_PATH]);
  assert.equal(hub.posts[0].body.installation_id, 'installation-a');
  assert.equal(hub.posts[0].body.receiver_instance_id, 'instance-a');
  assert.equal(hub.posts[0].body.profile.display_name, 'Synthetic endpoint');
  assert.equal(hub.posts[0].body.receipt, undefined);
  assert.deepEqual(hub.posts[1].body.receipt, { request_id: REQUEST, state: 'ready',
    entries: [{ name: 'alpha', relative_path: 'alpha' }, { name: 'beta', relative_path: 'beta' }] });
  assert.deepEqual(hub.posts[2].body.receipt, { request_id: SECOND, state: 'ready',
    entries: [{ name: 'content', relative_path: 'content' }] });
});

test('a root outside the advertised roots is rejected and invalid or expired requests get deterministic failures', async t => {
  const f = await fixture(t);
  const hub = fakeHub([
    { request: request(REQUEST, f.extra.replace('extra', 'outside')) },
    { request: request(SECOND, f.root, '../outside') },
    { request: request(REQUEST, f.root, '', Date.now() - 1000) },
  ]);
  const sync = new ReceiverEndpointProfileSync({ profile: profileOf(f.root, f.extra) });
  sync.configure(true, 'hub-a');
  await sync.sync({ hub, store: { installationId: 'installation-a' }, instanceId: 'instance-a' });
  assert.deepEqual(hub.posts[1].body.receipt, { request_id: REQUEST, state: 'failed', error_code: 'forbidden' });
  assert.deepEqual(hub.posts[2].body.receipt, { request_id: SECOND, state: 'failed', error_code: 'invalid_path' });
  assert.deepEqual(hub.posts[3].body.receipt, { request_id: REQUEST, state: 'failed', error_code: 'stale' });
});

test('a transport failure retains the pending receipt; disabled syncs send nothing', async t => {
  const f = await fixture(t);
  let fail = true;
  const posts = [];
  const hub = { post: async (url, body) => {
    posts.push({ url, body: structuredClone(body) });
    if (posts.length === 1) return { request: request(REQUEST, f.root) };
    if (fail) { fail = false; throw new Error('synthetic transport failure'); }
    return {};
  } };
  const sync = new ReceiverEndpointProfileSync({ profile: profileOf(f.root, f.extra) });
  sync.configure(true, 'hub-a');
  await assert.rejects(sync.sync({ hub, store: { installationId: 'installation-a' }, instanceId: 'instance-a' }), /synthetic/);
  assert.equal(posts.length, 2);
  await sync.sync({ hub, store: { installationId: 'installation-a' }, instanceId: 'instance-a' });
  assert.equal(posts.length, 3);
  assert.deepEqual(posts[2].body.receipt, { request_id: REQUEST, state: 'ready',
    entries: [{ name: 'alpha', relative_path: 'alpha' }, { name: 'beta', relative_path: 'beta' }] });

  sync.configure(false, 'hub-a');
  const before = posts.length;
  await sync.sync({ hub, store: { installationId: 'installation-a' }, instanceId: 'instance-a' });
  assert.equal(posts.length, before);
});

test('Windows profiles use the windows path kind and carry the MachineGuid fingerprint', async () => {
  const profile = await buildEndpointProfile({ platform: 'win32', config: { hub: { suggestedName: 'Office' } },
    native: { workspace: 'C:\\Synthetic\\workspace' }, env: {},
    exec: async () => ({ stdout: '    MachineGuid    REG_SZ    12345678-1234-1234-1234-123456789ABC\r\n' }) });
  assert.equal(profile.path_kind, 'windows');
  assert.equal(profile.default_workspace, 'C:\\Synthetic\\workspace');
  assert.match(profile.device_fingerprint, /^[a-f0-9]{64}$/);
});

test('the connector only forwards the profile after native readiness', async () => {
  const calls = [];
  const fake = { nativeReady: false, stopped: false, hub: 'hub', store: { installationId: 'installation-a' },
    instanceId: 'instance-a', config: { hub: {} }, native: {},
    endpointProfileSync: { sync: async value => calls.push(value) } };
  await Connector.prototype.syncEndpointProfile.call(fake);
  assert.equal(calls.length, 0);
  fake.nativeReady = true;
  await Connector.prototype.syncEndpointProfile.call(fake);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].hub, 'hub');
  assert.equal(calls[0].instanceId, 'instance-a');
  assert.equal(calls[0].store.installationId, 'installation-a');
});

test('loopback HubClient sends the synthetic bearer token and the profile body', async t => {
  const f = await fixture(t);
  const seen = [];
  const server = createServer(async (req, res) => {
    let text = '';
    for await (const chunk of req) text += chunk;
    seen.push({ url: req.url, auth: req.headers.authorization, body: JSON.parse(text) });
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ data: seen.length === 1 ? { request: request(REQUEST, f.root) } : {} }));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => server.close(resolve)));
  const hub = new HubClient({ baseUrl: `http://127.0.0.1:${server.address().port}`, token: 'hhc.synthetic-token', backoffMs: [1] });
  const sync = new ReceiverEndpointProfileSync({ profile: profileOf(f.root, f.extra) });
  sync.configure(true, 'hub-a');
  await sync.sync({ hub, store: { installationId: 'installation-a' }, instanceId: 'instance-a' });

  assert.equal(seen.length, 2);
  assert.equal(seen[0].url, ENDPOINT_SYNC_PATH);
  assert.equal(seen[0].auth, 'Bearer hhc.synthetic-token');
  assert.equal(seen[0].body.profile.browse_roots[0], f.root);
  assert.deepEqual(seen[1].body.receipt, { request_id: REQUEST, state: 'ready',
    entries: [{ name: 'alpha', relative_path: 'alpha' }, { name: 'beta', relative_path: 'beta' }] });
});

test('isInsideBrowseRoots respects segment boundaries, trailing slashes, drive roots and case rules', () => {
  assert.equal(isInsideBrowseRoots(['D:\\Work'], 'D:\\Work', 'windows'), true);
  assert.equal(isInsideBrowseRoots(['D:\\Work'], 'D:\\work\\sub', 'windows'), true);
  assert.equal(isInsideBrowseRoots(['D:\\Work\\'], 'D:\\Work', 'windows'), true);
  assert.equal(isInsideBrowseRoots(['D:\\Work'], 'D:\\Work2', 'windows'), false);
  assert.equal(isInsideBrowseRoots(['D:\\'], 'D:\\Any\\Sub', 'windows'), true);
  assert.equal(isInsideBrowseRoots(['/mnt/d/Work'], '/mnt/d/Work/sub', 'posix'), true);
  assert.equal(isInsideBrowseRoots(['/mnt/d/Work'], '/mnt/d/work/sub', 'posix'), false);
  assert.equal(isInsideBrowseRoots(['/mnt/d/Work'], '/mnt/d/Work2', 'posix'), false);
  assert.equal(isInsideBrowseRoots(['/tmp/a'], '/tmp/a\\b', 'posix'), false);
  assert.equal(isInsideBrowseRoots(['/tmp/a\\b'], '/tmp/a/b', 'posix'), false);
  assert.equal(isInsideBrowseRoots(['/tmp/a\\b'], '/tmp/a\\b/sub', 'posix'), true);
  assert.equal(isInsideBrowseRoots(['/'], '/home/user', 'posix'), true);
});

test('verifyDirectoryReadOnly checks readability without listing or creating .harness and distinguishes errors', async t => {
  const f = await fixture(t);
  const outside = path.join(f.directory, 'outside-dir');
  await mkdir(outside, { recursive: true });
  const harnessDir = path.join(outside, '.harness');
  await mkdir(harnessDir, { recursive: true });
  const harnessLink = path.join(f.directory, 'link-to-harness');
  await symlink(harnessDir, harnessLink, process.platform === 'win32' ? 'junction' : 'dir');

  const insideOk = await verifyDirectoryReadOnly(path.join(f.root, 'alpha'), {
    browseRoots: [f.root], pathKind: nativePathKind, platform: nativePlatform, wsl: false,
  });
  assert.equal(insideOk.state, 'ready');
  assert.equal(insideOk.in_browse_roots, true);
  assert.equal(insideOk.canonical_path, path.join(f.root, 'alpha'));
  assert.equal(insideOk.entries, undefined);

  const outsideOk = await verifyDirectoryReadOnly(outside, {
    browseRoots: [f.root], pathKind: nativePathKind, platform: nativePlatform, wsl: false,
  });
  assert.equal(outsideOk.state, 'ready');
  assert.equal(outsideOk.in_browse_roots, false);
  assert.equal(outsideOk.canonical_path, outside);

  const missing = await verifyDirectoryReadOnly(path.join(f.directory, 'does-not-exist'), {
    browseRoots: [f.root], pathKind: nativePathKind, platform: nativePlatform, wsl: false,
  });
  assert.deepEqual(missing, { state: 'failed', error_code: 'not_found' });

  const notDir = await verifyDirectoryReadOnly(path.join(f.root, 'file.txt'), {
    browseRoots: [f.root], pathKind: nativePathKind, platform: nativePlatform, wsl: false,
  });
  assert.deepEqual(notDir, { state: 'failed', error_code: 'not_directory' });

  const privateDir = await verifyDirectoryReadOnly(harnessDir, {
    browseRoots: [f.root], pathKind: nativePathKind, platform: nativePlatform, wsl: false,
  });
  assert.deepEqual(privateDir, { state: 'failed', error_code: 'private_directory' });

  const linkedPrivate = await verifyDirectoryReadOnly(harnessLink, {
    browseRoots: [f.root], pathKind: nativePathKind, platform: nativePlatform, wsl: false,
  });
  assert.deepEqual(linkedPrivate, { state: 'failed', error_code: 'private_directory' });

  const foreignWindows = await verifyDirectoryReadOnly('D:\\Projects\\Repo', {
    browseRoots: [f.root], pathKind: 'posix', platform: 'linux', wsl: false,
  });
  assert.deepEqual(foreignWindows, { state: 'failed', error_code: 'unsupported_path_kind' });

  const uncOnWsl = await verifyDirectoryReadOnly('\\\\server\\share\\dir', {
    browseRoots: [f.root], pathKind: 'posix', platform: 'linux', wsl: true,
  });
  assert.deepEqual(uncOnWsl, { state: 'failed', error_code: 'unsupported_path_kind' });

  const devicePath = await verifyDirectoryReadOnly('\\\\?\\C:\\Work', {
    browseRoots: [f.root], pathKind: 'windows', platform: 'win32', wsl: false,
  });
  assert.deepEqual(devicePath, { state: 'failed', error_code: 'invalid_path' });
});

test('inspectBrowseRoots reports drop reasons for missing, symlink, duplicate and >16 candidates', async t => {
  const f = await fixture(t);
  const extras = [];
  for (let i = 0; i < 16; i++) {
    const dir = path.join(f.directory, `extra-${i}`);
    await mkdir(dir, { recursive: true });
    extras.push(dir);
  }
  const missing = path.join(f.directory, 'missing-root');
  const linked = path.join(f.root, 'linked');
  const inspected = await inspectBrowseRoots({
    config: { hub: { browseRoots: [f.root, missing, linked, ...extras] } },
    native: { workspace: f.root },
    env: {},
    platform: nativePlatform,
    wsl: false,
  });
  assert.equal(inspected.published.length, 16);
  assert.equal(inspected.published[0], f.root);
  assert.equal(inspected.entries.find(item => item.raw === missing)?.reason, 'not_found');
  assert.equal(inspected.entries.find(item => item.raw === linked)?.reason, 'symlink_unsupported');
  assert.equal(inspected.entries.find(item => item.source === 'config' && item.raw === f.root)?.reason, 'duplicate');
  assert.equal(inspected.entries.find(item => item.raw === extras[15])?.reason, 'limit_exceeded');
});

test('sync negotiates directoryVerify capability, answers verify_request, and writes live snapshot', async t => {
  const f = await fixture(t);
  const outside = path.join(f.directory, 'outside-sync');
  await mkdir(outside, { recursive: true });
  const stateDir = path.join(f.directory, 'state');

  // Without directoryVerify capability, legacy profile omits supports_directory_verify.
  const legacyHub = fakeHub([{}]);
  const legacySync = new ReceiverEndpointProfileSync({ profile: profileOf(f.root, f.extra) });
  legacySync.configure(true, 'hub-legacy', { directoryVerify: false });
  await legacySync.sync({ hub: legacyHub, store: { installationId: 'inst-1', dir: stateDir }, instanceId: 'run-1', platform: nativePlatform, wsl: false });
  assert.equal(legacyHub.posts[0].body.profile.supports_directory_verify, undefined);
  const snapshot = await readEndpointProfileSnapshot(stateDir);
  assert.deepEqual(snapshot?.browseRoots, [f.root, f.extra]);

  // With directoryVerify enabled, handles verify_request and stale verify_request.
  const verifyHub = fakeHub([
    { verify_request: { request_id: REQUEST, path: outside, expires_at: new Date(Date.now() + 60000).toISOString() } },
    { verify_request: { request_id: SECOND, path: outside, expires_at: new Date(Date.now() - 1000).toISOString() } },
    {},
  ]);
  const sync = new ReceiverEndpointProfileSync({ profile: profileOf(f.root, f.extra) });
  sync.configure(true, 'hub-new', { directoryVerify: true });
  await sync.sync({ hub: verifyHub, store: { installationId: 'inst-1', dir: stateDir }, instanceId: 'run-2', platform: nativePlatform, wsl: false });
  assert.equal(verifyHub.posts[0].body.profile.supports_directory_verify, true);
  assert.deepEqual(verifyHub.posts[1].body.verify_receipt, {
    request_id: REQUEST,
    state: 'ready',
    canonical_path: outside,
    path_kind: nativePathKind,
    in_browse_roots: false,
  });
  assert.deepEqual(verifyHub.posts[2].body.verify_receipt, {
    request_id: SECOND,
    state: 'failed',
    error_code: 'stale',
  });
});
