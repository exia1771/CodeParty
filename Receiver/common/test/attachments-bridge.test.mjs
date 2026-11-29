import test from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { link, mkdtemp, mkdir, readFile, realpath, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import {
  createAttachmentBridge, readAttachmentSource, sendAttachments, cacheAttachment, secureAttachmentCache,
  unescapeLiteralNewlines, TOOLS,
} from '../attachments-bridge.mjs';
import { claudeAttachmentServer, codexAttachmentServer, writeAntigravityAttachmentBinding } from '../local-attachments.mjs';
import { HubError } from '../hub/http.mjs';

const PROJECT = '00000000-0000-4000-8000-000000000001';
const MEMBERSHIP = '00000000-0000-4000-8000-000000000002';
const MESSAGE = '00000000-0000-4000-8000-000000000003';
const THREAD = '00000000-0000-4000-8000-000000000004';
const ATTACHMENT = '00000000-0000-4000-8000-000000000005';
const KEY = 'act:e00000000000040008000000000000001:1';

test('a stale source action is reported accurately instead of being disguised as an attachment id collision', async t => {
  for (const code of ['PARTICIPATION_STALE', 'IDEMPOTENCY_CONFLICT', 'VERSION_CONFLICT']) {
    await t.test(code, async child => {
      const hub = fakeHub();
      hub.command = async () => { throw new HubError(409, code, 'Fixed synthetic conflict', false); };
      const f = await fixture(child, hub);
      const file = path.join(f.work, 'synthetic.txt'); await writeFile(file, 'Fixed synthetic bytes');
      await assert.rejects(sendAttachments(f.bridge, { paths: [file], body: 'Fixed synthetic body', client_message_id: KEY }),
        error => error.code === (code === 'VERSION_CONFLICT' ? 'HUB_CONFLICT' : code) && error.details.client_message_id === KEY);
    });
  }
});

function fakeHub({ message = null, bytes = Buffer.from('FILE-BYTES'), attachmentsPerMessage = 4 } = {}) {
  const calls = [];
  return {
    calls,
    message,
    bytes,
    async loadContractVersion() {},
    async meta() {
      return { limits: { attachment_bytes: 10 * 1024 * 1024, attachments_per_message: attachmentsPerMessage }, protocol_support: [] };
    },
    async command(projectId, operation, payload, key) {
      calls.push({ projectId, operation, payload, key });
      return { data: { message_id: MESSAGE, thread_id: THREAD, created_at: '2026-11-09T00:00:00Z' } };
    },
    async get() { return this.message; },
    async getBytes() { return { bytes: this.bytes, mediaType: 'application/octet-stream' }; },
  };
}

async function fixture(t, hub = fakeHub(), extra = {}) {
  const root = await mkdtemp(path.join(await realpath(os.tmpdir()), 'hh-attachment-bridge-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const work = path.join(root, 'work');
  const state = path.join(root, 'state');
  const cache = path.join(root, 'cache');
  await mkdir(work);
  await mkdir(state);
  const env = {
    HARNESSHUB_BASE_URL: 'http://127.0.0.1:5617',
    HARNESSHUB_LOCAL_TOKEN: 'local-token',
    HARNESSHUB_PROJECT_ID: PROJECT,
    HARNESSHUB_MEMBERSHIP_ID: MEMBERSHIP,
    HARNESSHUB_WORKSPACE: work,
    HARNESSHUB_STATE_DIR: state,
    HARNESSHUB_CACHE_DIR: cache,
    HARNESSHUB_PERMISSION_MODE: 'workspace_write',
    ...extra,
  };
  const bridge = await createAttachmentBridge(env, { hub });
  return { root, work, state, cache, env, hub, bridge };
}

test('source paths stay inside workspace/roots and never declare a fake image by suffix', async t => {
  const f = await fixture(t);
  const shot = path.join(f.work, 'shot.png');
  await writeFile(shot, 'not a real png');
  const source = await readAttachmentSource(shot, f.bridge.config);
  assert.equal(source.kind, 'file');
  assert.equal(source.media_type, 'application/octet-stream');

  const outside = path.join(f.root, 'outside.txt');
  await writeFile(outside, 'outside');
  await assert.rejects(readAttachmentSource(outside, f.bridge.config), { code: 'ATTACHMENT_PATH_DENIED' });

  await t.test('file symbolic links are denied', async linkTest => {
    const link = path.join(f.work, 'link.png');
    try { await symlink(shot, link, 'file'); }
    catch (error) {
      if (process.platform === 'win32' && error.code === 'EPERM') return linkTest.skip('Windows account cannot create file symbolic links');
      throw error;
    }
    await assert.rejects(readAttachmentSource(link, f.bridge.config), { code: 'ATTACHMENT_PATH_DENIED' });
  });
});

test('full_access still rejects the receiver state directory', async t => {
  const f = await fixture(t, fakeHub(), { HARNESSHUB_PERMISSION_MODE: 'full_access' });
  const secret = path.join(f.state, 'secret.txt');
  await writeFile(secret, 'receiver config');
  await assert.rejects(readAttachmentSource(secret, f.bridge.config), { code: 'ATTACHMENT_PATH_DENIED' });
});

test('outgoing attachments require an independently linked ordinary file before creating a publication', async t => {
  const f = await fixture(t);
  const first = path.join(f.work, 'ordinary-fixture.txt'), second = path.join(f.work, 'second-fixture.txt');
  const independent = path.join(f.work, 'independent.txt');
  await writeFile(first, 'synthetic shared file');
  await writeFile(independent, 'synthetic independent file');
  try { await link(first, second); }
  catch (error) { if (['EPERM', 'ENOTSUP', 'EOPNOTSUPP', 'EXDEV'].includes(error.code)) return t.skip('Test filesystem does not support hard links'); throw error; }
  for (const file of [first, second]) {
    await assert.rejects(readAttachmentSource(file, f.bridge.config), { code: 'ATTACHMENT_PATH_DENIED' });
  }
  await assert.rejects(sendAttachments(f.bridge, { paths: [second], body: 'synthetic', client_message_id: KEY }),
    { code: 'ATTACHMENT_PATH_DENIED' });
  assert.equal(f.hub.calls.length, 0, 'no publication was attempted');
  const accepted = await readAttachmentSource(independent, f.bridge.config);
  assert.equal(accepted.bytes.toString(), 'synthetic independent file');
  await sendAttachments(f.bridge, { paths: [independent], body: 'synthetic', client_message_id: KEY.replace(/:1$/, ':2') });
  assert.equal(f.hub.calls.length, 1);
});

test('send requires a stable client_message_id before any Hub write', async t => {
  const f = await fixture(t);
  const shot = path.join(f.work, 'shot.png');
  await writeFile(shot, 'bytes');
  await assert.rejects(sendAttachments(f.bridge, { paths: [shot] }), { code: 'INVALID_ARGUMENT' });
  assert.equal(f.hub.calls.length, 0);
});

test('twelve paths pass the published limit and a thirteenth is refused before any Hub write', async t => {
  const hub = fakeHub({ attachmentsPerMessage: 12 });
  const f = await fixture(t, hub);
  const files = [];
  for (let index = 0; index < 12; index += 1) {
    const file = path.join(f.work, `synthetic-${index}.txt`);
    await writeFile(file, `fixed synthetic ${index}`);
    files.push(file);
  }
  assert.equal(f.bridge.config.maxFiles, 12);
  const receipt = await sendAttachments(f.bridge, { paths: files, body: 'twelve', client_message_id: KEY });
  assert.equal(receipt.attachments.length, 12);
  assert.equal(hub.calls.length, 1);
  assert.equal(hub.calls[0].payload.attachments.length, 12);
  assert.deepEqual(hub.calls[0].payload.attachments.map(item => Buffer.from(item.data_base64, 'base64').toString()),
    files.map((_, index) => `fixed synthetic ${index}`));

  const extra = path.join(f.work, 'synthetic-12.txt');
  await writeFile(extra, 'fixed synthetic 12');
  await assert.rejects(sendAttachments(f.bridge, { paths: [...files, extra], body: 'thirteen', client_message_id: 'act:thirteen:1' }),
    { code: 'INVALID_ARGUMENT' });
  assert.equal(hub.calls.length, 1, 'the rejected count must not reach the Hub');
});

test('an older Hub without the count field keeps the legacy four', async t => {
  const hub = fakeHub();
  hub.meta = async () => ({ limits: { attachment_bytes: 10 * 1024 * 1024 }, protocol_support: [] });
  const f = await fixture(t, hub);
  assert.equal(f.bridge.config.maxFiles, 4);
  const paths = [];
  for (let index = 0; index < 5; index += 1) {
    const file = path.join(f.work, `legacy-${index}.txt`);
    await writeFile(file, `fixed legacy ${index}`);
    paths.push(file);
  }
  await assert.rejects(sendAttachments(f.bridge, { paths, body: 'legacy', client_message_id: KEY }), { code: 'INVALID_ARGUMENT' });
});

test('the model-visible tool declares twelve paths while the runtime clamps to the Hub', async t => {
  const declaration = TOOLS.find(tool => tool.name === 'attachments_send');
  assert.equal(declaration.inputSchema.properties.paths.maxItems, 12);
  const hub = fakeHub({ attachmentsPerMessage: 4 });
  const f = await fixture(t, hub);
  assert.equal(f.bridge.config.maxFiles, 4);
});

test('send uses the snapshot on retry and prefers real Hub attachment metadata', async t => {
  const hub = fakeHub();
  hub.message = { attachments: [{ attachment_id: ATTACHMENT, name: 'shot.png', kind: 'file',
    media_type: 'application/octet-stream', byte_size: 5 }] };
  const f = await fixture(t, hub);
  const shot = path.join(f.work, 'shot.png');
  await writeFile(shot, 'first');
  const first = await sendAttachments(f.bridge, { paths: [shot], body: 'x', client_message_id: KEY });
  assert.equal(first.attachments[0].kind, 'file', 'the Hub metadata wins over the local guess');
  assert.equal(hub.calls[0].payload.attachments[0].data_base64, Buffer.from('first').toString('base64'));

  await writeFile(shot, 'second'); // source changed after the first attempt
  await sendAttachments(f.bridge, { paths: [shot], body: 'x', client_message_id: KEY });
  assert.equal(hub.calls[1].payload.attachments[0].data_base64, Buffer.from('first').toString('base64'));

  await rm(shot); // even a deleted source must retry from the snapshot
  await sendAttachments(f.bridge, { paths: [shot], body: 'x', client_message_id: KEY });
  assert.equal(hub.calls[2].payload.attachments[0].data_base64, Buffer.from('first').toString('base64'));
});

test('double-escaped newlines become real newlines but code, paths and regex keep them literal', async t => {
  const cases = [
    ['a\\n\\nb', 'a\n\nb'],
    ['a\nb', 'a\nb'],
    ['`a\\nb` c\\nd', '`a\\nb` c\nd'],
    ['~~~a\\nb~~~ c\\nd', '~~~a\\nb~~~ c\nd'],
    ['C:\\new', 'C:\\new'],
    ['C:\\Users\\name\\notes.txt', 'C:\\Users\\name\\notes.txt'],
    ['/\\d+\\n/', '/\\d+\\n/'],
    ['\\t a\\nb', '\\t a\nb'],
    ['a\\\\nb', 'a\\\\nb'],
    ['', ''],
    ['a\r\nb', 'a\r\nb'],
  ];
  for (const [input, expected] of cases) assert.equal(unescapeLiteralNewlines(input), expected, JSON.stringify(input));

  const f = await fixture(t);
  const shot = path.join(f.work, 'shot.png');
  await writeFile(shot, 'bytes');
  let index = 0;
  for (const [input, expected] of cases) {
    await sendAttachments(f.bridge, { paths: [shot], body: input, client_message_id: `act:body-unescape-test:${index += 1}` });
    assert.equal(f.hub.calls.at(-1).payload.body, expected, JSON.stringify(input));
  }
});

test('a retry snapshot stores the unescaped body, not the original escape', async t => {
  const hub = fakeHub();
  const f = await fixture(t, hub);
  const shot = path.join(f.work, 'shot.png');
  await writeFile(shot, 'first');
  await sendAttachments(f.bridge, { paths: [shot], body: '第一段\\n\\n第二段', client_message_id: KEY });
  await writeFile(shot, 'second');
  await sendAttachments(f.bridge, { paths: [shot], body: '第一段\\n\\n第二段', client_message_id: KEY });
  assert.equal(hub.calls[0].payload.body, '第一段\n\n第二段');
  assert.equal(hub.calls[1].payload.body, '第一段\n\n第二段');
  assert.equal(hub.calls[1].payload.attachments[0].data_base64, Buffer.from('first').toString('base64'));
});

test('the same key with a different request is an idempotency conflict', async t => {
  const f = await fixture(t);
  const shot = path.join(f.work, 'shot.png');
  await writeFile(shot, 'bytes');
  await sendAttachments(f.bridge, { paths: [shot], body: 'one', client_message_id: KEY });
  await assert.rejects(sendAttachments(f.bridge, { paths: [shot], body: 'two', client_message_id: KEY }),
    { code: 'IDEMPOTENCY_CONFLICT' });
});

test('a pruned snapshot fails closed and a corrupt manifest is never treated as new', async t => {
  const f = await fixture(t);
  const shot = path.join(f.work, 'shot.png');
  await writeFile(shot, 'bytes');
  await sendAttachments(f.bridge, { paths: [shot], body: 'x', client_message_id: KEY });
  const outbox = path.join(f.cache, 'outbox');
  await rm(outbox, { recursive: true, force: true });
  await rm(shot);
  await assert.rejects(sendAttachments(f.bridge, { paths: [shot], body: 'x', client_message_id: KEY }),
    { code: 'SNAPSHOT_EXPIRED' });

  const fresh = await fixture(t);
  const other = path.join(fresh.work, 'shot.png');
  await writeFile(other, 'bytes');
  const otherKey = 'act:e00000000000040008000000000000002:1';
  await sendAttachments(fresh.bridge, { paths: [other], body: 'x', client_message_id: otherKey });
  const directory = path.join(fresh.cache, 'outbox', createHash('sha256').update(otherKey).digest('hex'));
  await writeFile(path.join(directory, 'manifest.json'), '{');
  await assert.rejects(sendAttachments(fresh.bridge, { paths: [other], body: 'x', client_message_id: otherKey }),
    { code: 'SNAPSHOT_CORRUPT' });
});

test('cache verifies the existing bytes and rejects a pre-planted link', async t => {
  const hub = fakeHub({ bytes: Buffer.from('GOOD') });
  hub.message = { attachments: [{ attachment_id: ATTACHMENT, name: 'a.bin', kind: 'file',
    media_type: 'application/octet-stream', byte_size: 4 }] };
  const f = await fixture(t, hub);
  const first = await cacheAttachment(f.bridge, { message_id: MESSAGE, attachment_id: ATTACHMENT });
  assert.equal(await readFile(first.path, 'utf8'), 'GOOD');
  await writeFile(first.path, 'EVIL'); // same length, different content
  const second = await cacheAttachment(f.bridge, { message_id: MESSAGE, attachment_id: ATTACHMENT });
  assert.equal(second.path, first.path);
  assert.equal(await readFile(second.path, 'utf8'), 'GOOD', 'the verified download replaces the changed cache file');

  const root = await secureAttachmentCache(f.bridge.config);
  const digest = createHash('sha256').update('GOOD').digest('hex');
  const outside = path.join(f.root, 'outside');
  await mkdir(outside);
  const directory = path.join(root, 'attachments', digest);
  await rm(directory, { recursive: true, force: true });
  await symlink(outside, directory, process.platform === 'win32' ? 'junction' : 'dir');
  await assert.rejects(cacheAttachment(f.bridge, { message_id: MESSAGE, attachment_id: ATTACHMENT }),
    { code: 'CACHE_PATH_DENIED' });
});

test('Codex on a Windows host uses the constrained WSL stdio bridge and forwards roots', () => {
  const server = codexAttachmentServer({ baseUrl: 'http://127.0.0.1:5617', token: 'secret', projectId: PROJECT,
    membershipId: MEMBERSHIP, workspace: 'D:\\work', stateDir: '/mnt/d/state', cacheDir: '/mnt/d/cache',
    permissionMode: 'workspace_write', readRoots: ['/mnt/d/extra'], harnessRoots: ['/home/x/.codex/generated_images'],
    windows: true, platform: 'linux', distro: 'Ubuntu' });
  assert.equal(server.command, 'wsl.exe');
  assert.deepEqual(server.args.slice(0, 3), ['--distribution', 'Ubuntu', '--']);
  assert.match(server.env.WSLENV, /HARNESSHUB_READ_ROOTS/);
  assert.match(server.env.WSLENV, /HARNESSHUB_HARNESS_ROOTS/);
  assert.match(server.env.WSLENV, /HARNESSHUB_STATE_DIR/);
  assert.equal(server.env.HARNESSHUB_READ_ROOTS, JSON.stringify(['/mnt/d/extra']));
  assert.equal(server.env.HARNESSHUB_WORKSPACE, 'D:\\work');
  assert.deepEqual(server.env_vars, ['HARNESSHUB_BASE_URL', 'HARNESSHUB_LOCAL_TOKEN', 'HARNESSHUB_CACHE_DIR']);
  assert.equal(codexAttachmentServer({ baseUrl: 'http://127.0.0.1:5617', token: 'x', projectId: PROJECT,
    membershipId: MEMBERSHIP, workspace: '/work', stateDir: '/state', cacheDir: '/cache', windows: false,
    platform: 'linux' }).command, process.execPath);
  assert.equal(claudeAttachmentServer({ baseUrl: 'http://127.0.0.1:5617', token: 'secret', projectId: PROJECT,
    membershipId: MEMBERSHIP, workspace: '/work', stateDir: '/state', cacheDir: '/cache' }).env.HARNESSHUB_LOCAL_TOKEN,
  '${HARNESSHUB_LOCAL_TOKEN}');
});

test('cache rejects a downloaded length mismatch and an image MIME mismatch', async t => {
  const hub = fakeHub({ bytes: Buffer.from('GOOD') });
  hub.message = { attachments: [{ attachment_id: ATTACHMENT, name: 'a.bin', kind: 'file',
    media_type: 'application/octet-stream', byte_size: 5 }] };
  const f = await fixture(t, hub);
  await assert.rejects(cacheAttachment(f.bridge, { message_id: MESSAGE, attachment_id: ATTACHMENT }),
    { code: 'CONTENT_MISMATCH' });

  const imageHub = fakeHub({ bytes: Buffer.from('not-an-image') });
  imageHub.message = { attachments: [{ attachment_id: ATTACHMENT, name: 'fake.png', kind: 'image',
    media_type: 'image/png', byte_size: 12 }] };
  const g = await fixture(t, imageHub);
  await assert.rejects(cacheAttachment(g.bridge, { message_id: MESSAGE, attachment_id: ATTACHMENT }),
    { code: 'MIME_MISMATCH' });
});

test('cache rejects a storage_ref digest mismatch but accepts a real image', async t => {
  const bytes = Buffer.from('GOOD');
  const digest = createHash('sha256').update(bytes).digest('hex');
  const hub = fakeHub({ bytes });
  hub.message = { attachments: [{ attachment_id: ATTACHMENT, name: 'a.bin', kind: 'file',
    media_type: 'application/octet-stream', byte_size: 4,
    storage_ref: `attachments/${'0'.repeat(64)}.bin` }] };
  const f = await fixture(t, hub);
  await assert.rejects(cacheAttachment(f.bridge, { message_id: MESSAGE, attachment_id: ATTACHMENT }),
    { code: 'CONTENT_MISMATCH' });

  const png = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
  const pngHub = fakeHub({ bytes: png });
  const pngDigest = createHash('sha256').update(png).digest('hex');
  pngHub.message = { attachments: [{ attachment_id: ATTACHMENT, name: 'real.png', kind: 'image',
    media_type: 'image/png', byte_size: png.length, width: 1, height: 1,
    storage_ref: `attachments/${pngDigest}.png` }] };
  const g = await fixture(t, pngHub);
  const result = await cacheAttachment(g.bridge, { message_id: MESSAGE, attachment_id: ATTACHMENT });
  assert.equal(result.media_type, 'image/png');
  assert.equal(result.sha256, pngDigest);
  assert.deepEqual(await readFile(result.path), png);
  assert.equal(digest.length, 64);
});

test('Antigravity attachment binding launches attachments-mcp via --config with zero secrets in args', async t => {
  const { spawn } = await import('node:child_process');
  const dir = await mkdtemp(path.join(await realpath(os.tmpdir()), 'hh-agy-mcp-test-'));
  t.after(() => rm(dir, { recursive: true, force: true }));

  const bindingPath = path.join(dir, 'bindings', 'route-1.json');
  const server = await writeAntigravityAttachmentBinding(bindingPath, {
    baseUrl: 'http://127.0.0.1:5617',
    token: 'SECRET_ANTIGRAVITY_BRIDGE_TOKEN',
    projectId: PROJECT,
    membershipId: MEMBERSHIP,
    workspace: path.join(dir, 'ws'),
    stateDir: path.join(dir, 'state'),
    cacheDir: path.join(dir, 'cache'),
    permissionMode: 'workspace_write',
  });
  assert.equal(server.type, 'stdio');
  assert.equal(server.name, 'harnesshub_local');
  assert.equal(JSON.stringify(server.args).includes('SECRET_ANTIGRAVITY_BRIDGE_TOKEN'), false);

  const child = spawn(server.command, server.args, { stdio: ['pipe', 'pipe', 'pipe'] });
  t.after(() => child.kill('SIGTERM'));

  const replies = [];
  let buf = '';
  child.stdout.setEncoding('utf8');
  child.stdout.on('data', chunk => {
    buf += chunk;
    let nl;
    while ((nl = buf.indexOf('\n')) >= 0) {
      const line = buf.slice(0, nl).trim();
      buf = buf.slice(nl + 1);
      if (line) replies.push(JSON.parse(line));
    }
  });

  child.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2024-11-05' } })}\n`);
  child.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} })}\n`);
  child.stdin.end();

  await new Promise((resolve, reject) => {
    child.on('exit', () => resolve());
    child.on('error', reject);
  });

  assert.equal(replies.length, 2);
  const toolNames = replies[1].result.tools.map(tool => tool.name).sort();
  assert.deepEqual(toolNames, ['attachments_cache', 'attachments_send', 'web_artifact_publish', 'web_artifact_receive']);
});
