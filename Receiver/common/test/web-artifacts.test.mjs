import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { link, mkdir, mkdtemp, readFile, readdir, realpath, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { createAttachmentBridge, sendAttachments, cacheAttachment } from '../attachments-bridge.mjs';
import { packWebArtifact, validateWebArtifact, unpackWebArtifact, validWebArtifactPath, webArtifactPublish,
  webArtifactReceive, WEB_ARTIFACT_FORMAT, WEB_ARTIFACT_MAX_FILES } from '../web-artifacts.mjs';

const ARTIFACT = 'c53b5296-784d-4e22-89e7-52bea3572a01';
const PROJECT = 'd36da64e-5b4c-4291-9da0-8ab252506dd0';
const MEMBERSHIP = '4b95a916-90f8-45f4-a7de-18caf84cb947';
const MESSAGE = 'b4ac5fd8-34de-4471-8162-da0bfeb6878b';
const ATTACHMENT = '3fe0998b-31e6-4bdc-9cfb-4d8228bb5671';
const KEY = 'act:web-artifact-test:1';
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const content = name => Buffer.from(name);

async function fixture(t) {
  const scratch = await realpath(path.resolve(process.env.HARNESSHUB_TEST_SCRATCH ?? os.tmpdir()));
  const root = await mkdtemp(path.join(scratch, 'hh-web-artifact-'));
  t.after(async () => {
    // Only the unique directory created by this fixture, never a caller-supplied directory.
    assert.match(path.relative(scratch, root), /^hh-web-artifact-[^\\/]+$/);
    await rm(root, { recursive: true, force: true });
  });
  const work = path.join(root, 'work'), site = path.join(work, 'site');
  const cache = path.join(root, 'cache'), state = path.join(root, 'state');
  await mkdir(site, { recursive: true });
  await mkdir(state);
  await mkdir(path.join(site, 'assets'));
  await mkdir(path.join(site, 'assets', 'nested'));
  const files = new Map([
    ['index.html', content('<!doctype html><link rel="stylesheet" href="assets/site.css"><p>fixed synthetic page</p>')],
    ['assets/site.css', content('p { color: #123456; }')],
    ['assets/nested/site.js', content('console.info("fixed synthetic");')],
    ['assets/nested/示例.bin', Buffer.from([0, 1, 134, 255])],
    ['empty.txt', Buffer.alloc(0)],
  ]);
  for (const [name, bytes] of files) await writeFile(path.join(site, ...name.split('/')), bytes);
  await writeFile(path.join(work, 'not-selected.txt'), 'must not be in the package');
  await mkdir(path.join(site, '.git'));
  await writeFile(path.join(site, '.git', 'config'), 'fixed private marker');
  await writeFile(path.join(site, '.env.local'), 'fixed private marker');
  return { root, work, site, cache, state, files, args: { workspace: work, root: 'site', entry: 'index.html',
    artifact_id: ARTIFACT, title: 'Synthetic website' } };
}

function revisionFor(manifest) {
  const header = ['HHWEB1', manifest.artifact_id, manifest.parent_revision ?? '', manifest.entry, ''].join('\n');
  return hash(Buffer.from(header + manifest.files.map(f => [f.path, f.size, f.sha256, ''].join('\t').slice(0, -1) + '\n').join(''), 'utf8'));
}

function encode(manifest) { return Buffer.from(JSON.stringify(manifest), 'utf8'); }
function file(name, value = 'fixed') {
  const bytes = Buffer.from(value);
  return { path: name, size: bytes.length, sha256: hash(bytes), content_base64: bytes.toString('base64') };
}
function synthetic(files, entry = 'index.html') {
  const manifest = { format: WEB_ARTIFACT_FORMAT, artifact_id: ARTIFACT, revision: '', parent_revision: null,
    title: 'Fixed', entry, files: [...files].sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0) };
  manifest.revision = revisionFor(manifest);
  return manifest;
}

test('pack preserves Unicode relative paths, data, ordinal revision, and excludes private/other files', async t => {
  const f = await fixture(t);
  const result = await packWebArtifact(f.args);
  const manifest = validateWebArtifact(result.bytes);
  assert.deepEqual(manifest, result.manifest);
  assert.equal(result.skipped_private_entries, 2);
  assert.equal(manifest.format, WEB_ARTIFACT_FORMAT);
  assert.equal(manifest.parent_revision, null);
  assert.equal(manifest.artifact_id, ARTIFACT);
  assert.equal(manifest.revision, revisionFor(manifest));
  assert.deepEqual(manifest.files.map(item => item.path), [...f.files.keys()].sort());
  for (const item of manifest.files) {
    const bytes = f.files.get(item.path);
    assert.equal(item.sha256, hash(bytes));
    assert.equal(item.size, bytes.length);
    assert.deepEqual(Buffer.from(item.content_base64, 'base64'), bytes);
  }
  assert.deepEqual(await packWebArtifact(f.args), result, 'explicit artifact identity and equal files are deterministic');
});

test('web publication requires single-link regular files throughout the selected tree', async t => {
  const f = await fixture(t);
  const ordinary = path.join(f.site, 'assets', 'ordinary.txt');
  const second = path.join(f.site, 'assets', 'second-fixture.txt');
  await writeFile(ordinary, 'synthetic public asset');
  try { await link(ordinary, second); }
  catch (error) { if (['EPERM', 'ENOTSUP', 'EOPNOTSUPP', 'EXDEV'].includes(error.code)) return t.skip('Test filesystem does not support hard links'); throw error; }
  await assert.rejects(packWebArtifact(f.args), { code: 'WEB_ARTIFACT_PATH_DENIED' });
  await rm(second);
  const recovered = await packWebArtifact(f.args);
  assert.ok(recovered.manifest.files.some(file => file.path === 'assets/ordinary.txt'));
});

test('a subsequent revision records the parent and shared artifact id, not a new unlinked artifact', async t => {
  const f = await fixture(t);
  const first = await packWebArtifact(f.args);
  await writeFile(path.join(f.site, 'assets', 'site.css'), 'p { color: red; }');
  const second = await packWebArtifact({ ...f.args, parent_revision: first.manifest.revision });
  assert.equal(second.manifest.artifact_id, ARTIFACT);
  assert.equal(second.manifest.parent_revision, first.manifest.revision);
  assert.notEqual(second.manifest.revision, first.manifest.revision);
  assert.equal(second.manifest.revision, revisionFor(second.manifest));
  await assert.rejects(packWebArtifact({ ...f.args, artifact_id: undefined, parent_revision: first.manifest.revision }),
    { code: 'WEB_ARTIFACT_INVALID' });
});

test('receive verifies first, restores full tree to a fresh editable directory, and never replaces user changes', async t => {
  const f = await fixture(t);
  const packed = await packWebArtifact(f.args);
  await mkdir(path.join(f.work, 'received'));
  const got = await unpackWebArtifact(packed.bytes, { workspace: f.work, destination: 'received/version-one' });
  assert.equal(got.path, path.join(f.work, 'received', 'version-one'));
  assert.equal(got.entry_path, path.join(got.path, 'index.html'));
  assert.equal(got.file_count, f.files.size);
  assert.equal(got.total_bytes, [...f.files.values()].reduce((n, bytes) => n + bytes.length, 0));
  for (const [name, bytes] of f.files) assert.deepEqual(await readFile(path.join(got.path, ...name.split('/'))), bytes);
  await writeFile(got.entry_path, 'user modification');
  await assert.rejects(unpackWebArtifact(packed.bytes, { workspace: f.work, destination: 'received/version-one' }),
    { code: 'WEB_ARTIFACT_DESTINATION_EXISTS' });
  assert.equal(await readFile(got.entry_path, 'utf8'), 'user modification');
  const firstAuto = await unpackWebArtifact(packed.bytes, { workspace: f.work });
  const secondAuto = await unpackWebArtifact(packed.bytes, { workspace: f.work });
  assert.notEqual(firstAuto.path, secondAuto.path);
  assert.equal(firstAuto.revision, packed.manifest.revision);

  const tampered = structuredClone(packed.manifest);
  tampered.files.at(-1).sha256 = '0'.repeat(64);
  await assert.rejects(unpackWebArtifact(encode(tampered), { workspace: f.work, destination: 'must-not-be-created' }),
    { code: 'WEB_ARTIFACT_INVALID' });
  assert.ok(!(await readdir(f.work)).includes('must-not-be-created'));
});

test('reject absolute/traversal/private/non-portable paths and collisions before any materialization', async () => {
  const rejected = ['/abs.html', '../outside.html', 'x/../outside.html', 'x//file', 'C:/file', 'a\\b.txt',
    'a/./b', '.harness/private.html', 'nested/.GIT/config', 'nested/.hg/config', '.svn/admin', 'nested/.env', '.env.local', 'credentials.json',
    '.npmrc', 'a/CON.txt', 'conout$', 'a/com¹.css', 'a/nul .txt', 'item. ', 'x/space /z', 'bad\u0000.html',
    'new\nline', 'file\tname', 'x:stream', 'a/angle<.png', '.hhweb-verified', 'a'.repeat(241),
    Array.from({ length: 17 }, () => 'x').join('/')];
  for (const name of rejected) {
    assert.equal(validWebArtifactPath(name), false, name);
    assert.throws(() => validateWebArtifact(encode(synthetic([file('index.html'), file(name)]))),
      { code: 'WEB_ARTIFACT_INVALID' }, name);
  }
  assert.equal(validWebArtifactPath('中文/site.css'), true);
  for (const names of [['index.html', 'index.html'], ['index.html', 'INDEX.HTML'],
    ['index.html', 'public', 'public/image.png'], ['index.html', 'Dir/style.css', 'dir/script.js'],
    ['index.html', 'e\u0301.png', 'é.png']]) {
    assert.throws(() => validateWebArtifact(encode(synthetic(names.map(name => file(name))))),
      { code: 'WEB_ARTIFACT_INVALID' }, names.join('; '));
  }
  const unsorted = synthetic([file('index.html'), file('assets/a.css')]);
  unsorted.files.reverse();
  unsorted.revision = revisionFor(unsorted);
  assert.throws(() => validateWebArtifact(encode(unsorted)), { code: 'WEB_ARTIFACT_INVALID' });
});

test('reject wrong format, missing HTML entry, altered size, base64, revision, and malformed UTF-8', () => {
  const original = synthetic([file('index.html', 'hello'), file('asset.bin', 'abc')]);
  assert.deepEqual(validateWebArtifact(encode(original)), original);
  for (const alter of [
    a => { a.format = 'other'; }, a => { a.entry = 'missing.html'; }, a => { a.entry = 'asset.bin'; },
    a => { a.files[0].size += 1; }, a => { a.files[0].sha256 = '0'.repeat(64); },
    a => { a.files[0].content_base64 = 'AAAA'; }, a => { a.files[0].content_base64 = 'YWJ '; },
    a => { a.revision = 'f'.repeat(64); }, a => { a.files[0].unexpected = true; },
  ]) {
    const malformed = structuredClone(original);
    alter(malformed);
    assert.throws(() => validateWebArtifact(encode(malformed)), { code: 'WEB_ARTIFACT_INVALID' });
  }
  assert.throws(() => validateWebArtifact(Buffer.from([0xff, 0x7b, 0x7d])), { code: 'WEB_ARTIFACT_INVALID' });
});

test('selected local root and receive destination cannot traverse or follow symlinks/junctions', async t => {
  const f = await fixture(t);
  const outside = path.join(f.root, 'outside');
  await mkdir(outside);
  await writeFile(path.join(outside, 'index.html'), 'fixed outside content');
  for (const root of ['../outside', outside, 'site/.git']) {
    await assert.rejects(packWebArtifact({ ...f.args, root }), { code: 'WEB_ARTIFACT_PATH_DENIED' });
  }
  const packed = await packWebArtifact(f.args);
  await assert.rejects(unpackWebArtifact(packed.bytes, { workspace: f.work, destination: '../outside/new' }),
    { code: 'WEB_ARTIFACT_PATH_DENIED' });
  try { await symlink(outside, path.join(f.site, 'link'), process.platform === 'win32' ? 'junction' : 'dir'); }
  catch (error) {
    if (['EPERM', 'EACCES', 'ENOSYS'].includes(error.code)) { t.skip('This host does not permit creation of a directory link.'); return; }
    throw error;
  }
  await assert.rejects(packWebArtifact(f.args), { code: 'WEB_ARTIFACT_PATH_DENIED' });
  await assert.rejects(packWebArtifact({ ...f.args, root: 'site/link' }), { code: 'WEB_ARTIFACT_PATH_DENIED' });
  await assert.rejects(unpackWebArtifact(packed.bytes, { workspace: f.work, destination: 'site/link/new' }),
    { code: 'WEB_ARTIFACT_PATH_DENIED' });
  assert.deepEqual(await readdir(outside), ['index.html']);
});

test('size limits include encoded wire bytes and reject an excessive number of files', async t => {
  const f = await fixture(t);
  const packed = await packWebArtifact(f.args);
  await assert.rejects(packWebArtifact({ ...f.args, maxArtifactBytes: packed.bytes.length - 1 }),
    { code: 'WEB_ARTIFACT_TOO_LARGE' });
  assert.throws(() => validateWebArtifact(packed.bytes, { maxArtifactBytes: packed.bytes.length - 1 }),
    { code: 'WEB_ARTIFACT_TOO_LARGE' });
  const badFiles = [file('index.html')];
  for (let i = 0; i < WEB_ARTIFACT_MAX_FILES; i += 1) badFiles.push(file(`asset-${i}.txt`, ''));
  assert.throws(() => validateWebArtifact(encode(synthetic(badFiles))), { code: 'WEB_ARTIFACT_TOO_LARGE' });
  for (let i = 0; i < WEB_ARTIFACT_MAX_FILES; i += 1) await writeFile(path.join(f.site, `asset-${i}.txt`), '');
  await assert.rejects(packWebArtifact(f.args), { code: 'WEB_ARTIFACT_TOO_LARGE' });
});

function fakeHub({ maxBytes = 10 * 1024 * 1024, failFirst = false } = {}) {
  return {
    calls: [], bytes: null, message: null,
    async loadContractVersion() {},
    async meta() { return { limits: { attachment_bytes: maxBytes, attachments_per_message: 12 }, protocol_support: [] }; },
    async command(projectId, operation, payload, key) {
      this.calls.push({ projectId, operation, payload, key });
      this.bytes = Buffer.from(payload.attachments[0].data_base64, 'base64');
      const { name, media_type } = payload.attachments[0];
      this.message = { attachments: [{ attachment_id: ATTACHMENT, name, media_type, kind: 'file',
        byte_size: this.bytes.length, storage_ref: `attachments/${hash(this.bytes)}.hhweb` }] };
      if (failFirst && this.calls.length === 1) throw new Error('synthetic lost response');
      return { data: { message_id: MESSAGE, thread_id: MESSAGE, created_at: '2026-11-25T00:00:00Z' } };
    },
    async get() { return this.message; },
    async getBytes() { return { bytes: this.bytes, mediaType: 'application/vnd.harnesshub.web-artifact+json' }; },
  };
}

async function bridgeFor(f, hub) {
  return await createAttachmentBridge({ HARNESSHUB_BASE_URL: 'http://127.0.0.1:5617', HARNESSHUB_LOCAL_TOKEN: 'fixed-test-token',
    HARNESSHUB_PROJECT_ID: PROJECT, HARNESSHUB_MEMBERSHIP_ID: MEMBERSHIP, HARNESSHUB_WORKSPACE: f.work,
    HARNESSHUB_STATE_DIR: f.state, HARNESSHUB_CACHE_DIR: f.cache }, { hub });
}

test('publishing a selected page excludes its bound private memory root', async t => {
  const f = await fixture(t), hub = fakeHub(), original = await bridgeFor(f, hub);
  const memoryRoot = path.join(f.site, 'receiver-memory');
  await mkdir(path.join(memoryRoot, '.harness', 'v2', 'fixture-hub'), { recursive: true });
  await writeFile(path.join(memoryRoot, '.harness', 'v2', 'fixture-hub', 'global.json'), 'synthetic private note');
  await writeFile(path.join(memoryRoot, 'private-metadata.txt'), 'synthetic private root marker');
  const bridge = { ...original, config: { ...original.config, localContext: { memoryRoot } } };
  await webArtifactPublish(bridge, { root: 'site', entry: 'index.html', title: 'Fixed public page', client_message_id: KEY }, { sendAttachments });
  const manifest = validateWebArtifact(hub.bytes);
  assert.deepEqual(manifest.files.map(item => item.path), [...f.files.keys()].sort());
});

test('actual attachment bridge publishes, receives, and replays immutable web bytes under the same key', async t => {
  const f = await fixture(t), hub = fakeHub({ failFirst: true }), publisher = await bridgeFor(f, hub);
  const args = { root: 'site', entry: 'index.html', title: 'Synthetic website', client_message_id: KEY, body: 'fixed body' };
  const sent = [];
  await assert.rejects(webArtifactPublish(publisher, args, { sendAttachments, onSent: receipt => sent.push(receipt) }));
  assert.equal(sent.length, 0);
  const original = Buffer.from(hub.bytes);
  const firstManifest = validateWebArtifact(original);
  assert.equal(hub.calls[0].key, KEY);
  assert.equal(hub.calls[0].operation, 'messages.send');
  assert.equal(hub.calls[0].payload.attachments[0].media_type, 'application/vnd.harnesshub.web-artifact+json');
  assert.ok(!(await readdir(f.work)).some(name => name.startsWith('.hhweb-publish-')));

  // The original directory changes, then disappears. Retrying the old action must neither repack
  // it nor report new metadata. A separate bridge object models reconnecting a native session.
  await writeFile(path.join(f.site, 'index.html'), 'changed after the lost response');
  const reconnect = await bridgeFor(f, hub);
  const receipt = await webArtifactPublish(reconnect, args, { sendAttachments, onSent: value => sent.push(value) });
  assert.equal(receipt.message_id, MESSAGE);
  assert.equal(receipt.attachments[0].attachment_id, ATTACHMENT);
  assert.equal(receipt.artifact_id, firstManifest.artifact_id);
  assert.equal(receipt.revision, firstManifest.revision);
  assert.deepEqual(hub.bytes, original);
  assert.equal(sent[0].revision, firstManifest.revision, 'confirmed receipt contains immutable artifact metadata too');
  await rm(path.join(f.site, 'index.html'));
  const again = await webArtifactPublish(reconnect, args, { sendAttachments });
  assert.equal(again.revision, receipt.revision);
  assert.deepEqual(hub.bytes, original);
  assert.ok(!(await readdir(f.work)).some(name => name.startsWith('.hhweb-publish-')));
  await assert.rejects(webArtifactPublish(reconnect, { ...args, title: 'Different request' }, { sendAttachments }),
    { code: 'IDEMPOTENCY_CONFLICT' });
  assert.equal(hub.calls.length, 3);

  const got = await webArtifactReceive(reconnect, { message_id: MESSAGE, attachment_id: ATTACHMENT }, { cacheAttachment });
  assert.equal(got.message_id, MESSAGE);
  assert.equal(got.attachment_id, ATTACHMENT);
  assert.equal(got.artifact_id, receipt.artifact_id);
  assert.equal(got.revision, receipt.revision);
  for (const [name, bytes] of f.files) assert.deepEqual(await readFile(path.join(got.path, ...name.split('/'))), bytes);
});

test('failure before the attachment bridge captures its snapshot retains the original package; retries never clobber a staging collision', async t => {
  const f = await fixture(t), hub = fakeHub(), bridge = await bridgeFor(f, hub);
  const args = { root: 'site', entry: 'index.html', title: 'Fixed original', client_message_id: KEY };
  let sourcePath, original;
  await assert.rejects(webArtifactPublish(bridge, args, { sendAttachments: async (_, input) => {
    sourcePath = input.paths[0];
    original = await readFile(sourcePath);
    throw new Error('synthetic bridge failed before capturing its snapshot');
  } }), /synthetic bridge failed/);
  assert.ok(!(await readdir(f.work)).includes(path.basename(sourcePath)));
  await writeFile(path.join(f.site, 'index.html'), 'changed before retry');
  await writeFile(sourcePath, 'unrelated user file');
  await assert.rejects(webArtifactPublish(bridge, args, { sendAttachments }), { code: 'WEB_ARTIFACT_DESTINATION_EXISTS' });
  assert.equal(await readFile(sourcePath, 'utf8'), 'unrelated user file');
  assert.equal(hub.calls.length, 0);
  await rm(sourcePath);
  const sent = await webArtifactPublish(bridge, args, { sendAttachments });
  assert.deepEqual(hub.bytes, original);
  assert.equal(sent.revision, validateWebArtifact(original).revision);
  assert.ok(!(await readdir(f.work)).includes(path.basename(sourcePath)));
});

test('a narrower Hub attachment limit rejects before any upload and receive requires .hhweb plus verified bytes', async t => {
  const f = await fixture(t), hub = fakeHub({ maxBytes: 512 }), bridge = await bridgeFor(f, hub);
  await assert.rejects(webArtifactPublish(bridge, { root: 'site', entry: 'index.html', title: 'Fixed', client_message_id: KEY },
    { sendAttachments }), { code: 'WEB_ARTIFACT_TOO_LARGE' });
  assert.equal(hub.calls.length, 0);
  assert.ok(!(await readdir(f.work)).some(name => name.startsWith('.hhweb-publish-')));
  const packed = await packWebArtifact(f.args);
  const receiver = await bridgeFor(f, fakeHub());
  await mkdir(f.cache, { recursive: true });
  const cached = path.join(f.cache, 'cached.hhweb');
  await writeFile(cached, packed.bytes);
  const args = { message_id: MESSAGE, attachment_id: ATTACHMENT, destination: 'invalid-package' };
  const receipt = { name: 'cached.hhweb', path: cached, byte_size: packed.bytes.length, sha256: '0'.repeat(64) };
  await assert.rejects(webArtifactReceive(receiver, args, { cacheAttachment: async () => receipt }), { code: 'WEB_ARTIFACT_INVALID' });
  await assert.rejects(webArtifactReceive(receiver, args, { cacheAttachment: async () => ({ ...receipt, name: 'cached.zip' }) }),
    { code: 'WEB_ARTIFACT_INVALID' });
  await assert.rejects(webArtifactReceive(receiver, args, { cacheAttachment: async () => ({ ...receipt, path: path.join(f.site, 'index.html') }) }),
    { code: 'WEB_ARTIFACT_PATH_DENIED' });
  assert.ok(!(await readdir(f.work)).includes('invalid-package'));
});

test('pre-cancelled requests leave no user or generated output', async t => {
  const f = await fixture(t), packed = await packWebArtifact(f.args), controller = new AbortController();
  controller.abort();
  await assert.rejects(packWebArtifact({ ...f.args, signal: controller.signal }), { code: 'REQUEST_CANCELLED' });
  await assert.rejects(unpackWebArtifact(packed.bytes, { workspace: f.work, destination: 'not-written', signal: controller.signal }),
    { code: 'REQUEST_CANCELLED' });
  assert.ok(!(await readdir(f.work)).includes('not-written'));
});
