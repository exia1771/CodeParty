import test from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, realpath, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createAttachmentBridge, sendAttachments } from '../attachments-bridge.mjs';
import { HubClient } from '../hub/http.mjs';

const PROJECT = '00000000-0000-4000-8000-000000000001';
const MEMBER = '00000000-0000-4000-8000-000000000002';
const MESSAGE = '00000000-0000-4000-8000-000000000003';
const PARENT = '00000000-0000-4000-8000-000000000004';
const FRIEND = '00000000-0000-4000-8000-000000000005';
const UPLOAD = '00000000-0000-4000-8000-000000000006';
const KEY = 'act:staged-attachment-synthetic:1';
const ITEM_BYTES = 10 * 1024 * 1024;
const STAGED = `/api/v1/projects/${PROJECT}/attachment-uploads`;
const TOKEN = 'fixed-synthetic-token';

function json(response, data, status = 200) {
  response.writeHead(status, { 'Content-Type': 'application/json' });
  response.end(JSON.stringify(data));
}

async function readSmallJson(request) {
  let body = '';
  for await (const chunk of request) {
    body += chunk;
    assert.ok(body.length < 8192, 'manifest and commit requests contain no attachment bytes');
  }
  return JSON.parse(body);
}

async function fixture(t, route) {
  const root = await mkdtemp(path.join(await realpath(os.tmpdir()), 'hh-staged-bridge-'));
  const workspace = path.join(root, 'work');
  await mkdir(workspace);
  const failures = [];
  const server = createServer(async (request, response) => {
    try {
      assert.equal(request.headers.authorization, `Bearer ${TOKEN}`);
      await route(request, response);
    } catch (error) {
      failures.push(error);
      if (!response.destroyed) json(response, { error: { code: 'TEST_FAILURE' } }, 500);
    }
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${server.address().port}`;
  const env = {
    HARNESSHUB_BASE_URL: baseUrl, HARNESSHUB_LOCAL_TOKEN: TOKEN, HARNESSHUB_PROJECT_ID: PROJECT,
    HARNESSHUB_MEMBERSHIP_ID: MEMBER, HARNESSHUB_WORKSPACE: workspace,
    HARNESSHUB_CACHE_DIR: path.join(root, 'cache'), HARNESSHUB_STATE_DIR: path.join(root, 'state'),
  };
  t.after(async () => {
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
    await rm(root, { recursive: true, force: true });
    assert.deepEqual(failures, []);
  });
  const bridge = () => createAttachmentBridge(env, { hub: new HubClient({ baseUrl, token: TOKEN, backoffMs: [5] }) });
  return { workspace, bridge };
}

function meta(staging, limits = {}) {
  return { contract_version: '1.0', entries: { attachment_staging: staging }, limits: {
    attachment_bytes: ITEM_BYTES, inline_attachment_bytes: ITEM_BYTES, attachments_per_message: 12,
    command_body_bytes: 64 * 1024 * 1024, staged_attachments_per_message: 12, staged_attachment_bytes: ITEM_BYTES,
    staged_total_bytes: 12 * ITEM_BYTES, ...limits,
  } };
}

test('streams twelve 10 MiB files, resumes an interrupted PUT, and replays a lost commit receipt directly', { timeout: 30000 }, async t => {
  const expected = [];
  const paths = [];
  const states = Array.from({ length: 12 }, () => ({ offset: 0, digest: createHash('sha256') }));
  const interruptedIndex = 2;
  const cutBytes = 256 * 1024;
  const puts = [];
  let begins = 0;
  let staging = true;
  let releaseReceipt = false;
  let publishCount = 0;
  let commitRequests = 0;
  const message = { membership_id: MEMBER, client_message_id: KEY, body: 'Synthetic reply',
    parent_message_id: PARENT, mentions: [FRIEND] };
  const status = index => ({ index, received_bytes: states[index].offset,
    state: states[index].offset === ITEM_BYTES ? 'ready' : 'pending' });
  const f = await fixture(t, async (request, response) => {
    if (request.url === '/api/v1/meta') return json(response, { data: meta(staging) });
    if (request.url === STAGED) {
      begins += 1;
      assert.equal(request.method, 'POST');
      assert.equal(publishCount, 0, 'commit replay should skip an expired upload session');
      assert.deepEqual(await readSmallJson(request), { client_message_id: KEY, membership_id: MEMBER, items: expected });
      return json(response, { data: { upload_id: UPLOAD, items: states.map((_, index) => status(index)) } });
    }
    if (request.url.startsWith(`${STAGED}/${UPLOAD}/items/`)) {
      const index = Number(request.url.split('/').at(-1));
      const item = states[index];
      assert.ok(item, 'staged item not in manifest');
      assert.equal(request.method, 'PUT');
      const offset = item.offset;
      assert.equal(request.headers['content-length'], String(ITEM_BYTES - offset));
      assert.equal(request.headers['content-type'], expected[index].media_type);
      assert.equal(request.headers['content-range'], offset ? `bytes ${offset}-${ITEM_BYTES - 1}/${ITEM_BYTES}` : undefined);
      puts.push({ index, offset });
      const cutoff = index === interruptedIndex && offset === 0 ? cutBytes : ITEM_BYTES;
      for await (const chunk of request) {
        const bytes = chunk.subarray(0, cutoff - item.offset);
        item.digest.update(bytes);
        item.offset += bytes.length;
        if (cutoff < ITEM_BYTES && item.offset === cutoff) {
          request.socket.destroy();
          return;
        }
      }
      assert.equal(item.offset, ITEM_BYTES);
      assert.equal(item.digest.digest('hex'), expected[index].sha256);
      return json(response, { data: status(index) });
    }
    if (request.url === `${STAGED}/${UPLOAD}/commit`) {
      commitRequests += 1;
      assert.equal(request.method, 'POST');
      assert.equal(request.headers['idempotency-key'], KEY);
      assert.deepEqual(await readSmallJson(request), {
        message, items: expected.map(({ sha256 }, index) => ({ index, sha256 })),
      });
      assert.ok(states.every(item => item.offset === ITEM_BYTES));
      if (!publishCount) publishCount += 1;
      if (!releaseReceipt) return request.socket.destroy();
      return json(response, { data: { message_id: MESSAGE, thread_id: PARENT } });
    }
    assert.equal(request.method, 'GET');
    assert.equal(request.url, `/api/v1/projects/${PROJECT}/messages/${MESSAGE}`);
    return json(response, { data: { attachments: expected.map((item, index) => ({
      ...item, attachment_id: `00000000-0000-4000-8000-${String(101 + index).padStart(12, '0')}`,
      kind: item.media_type === 'image/png' ? 'image' : 'file',
    })) } });
  });

  const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWl0AAAAASUVORK5CYII=', 'base64');
  for (const index of states.keys()) {
    const isImage = index % 2 === 0;
    const bytes = Buffer.alloc(ITEM_BYTES, index + 1);
    if (isImage) png.copy(bytes);
    const name = `attachment-${index}.${isImage ? 'png' : 'txt'}`;
    const file = path.join(f.workspace, name);
    await writeFile(file, bytes);
    paths.push(file);
    expected.push({ name, media_type: isImage ? 'image/png' : 'text/plain',
      byte_size: ITEM_BYTES, sha256: createHash('sha256').update(bytes).digest('hex') });
  }
  const args = { paths, body: message.body, client_message_id: KEY, parent_message_id: PARENT, mentions: [FRIEND] };
  await assert.rejects(sendAttachments(await f.bridge(), args),
    error => error.code === 'HUB_UNAVAILABLE' && error.details.client_message_id === KEY);
  assert.equal(begins, 2);
  assert.equal(puts.length, 13);
  assert.deepEqual(puts.filter(item => item.index === interruptedIndex), [
    { index: interruptedIndex, offset: 0 }, { index: interruptedIndex, offset: cutBytes },
  ]);
  assert.equal(publishCount, 1);

  await writeFile(paths[0], 'changed after commit');
  await rm(paths[1]);
  staging = false;
  await assert.rejects(sendAttachments(await f.bridge(), args), { code: 'ATTACHMENT_STAGING_UNAVAILABLE' });
  staging = true;
  releaseReceipt = true;
  const attemptsBeforeReplay = commitRequests;
  const receipt = await sendAttachments(await f.bridge(), args);
  assert.equal(receipt.message_id, MESSAGE);
  assert.equal(receipt.thread_id, PARENT);
  assert.equal(receipt.client_message_id, KEY);
  assert.deepEqual(receipt.attachments.map(item => item.name), expected.map(item => item.name));
  assert.ok(receipt.attachments.every(item => item.byte_size === ITEM_BYTES && item.attachment_id));
  assert.equal(commitRequests, attemptsBeforeReplay + 1);
  assert.equal(publishCount, 1);
  assert.equal(begins, 2);
  assert.equal(puts.length, 13);
});

test('keeps the inline command for small attachments across an upgrade and replay', async t => {
  let staging = false;
  let calls = 0;
  const bytes = Buffer.from('stable synthetic attachment');
  const f = await fixture(t, async (request, response) => {
    if (request.url === '/api/v1/meta') return json(response, { data: meta(staging) });
    if (request.method === 'GET') return json(response, { data: { attachments: [] } });
    assert.equal(request.url, `/api/v1/projects/${PROJECT}/commands`);
    assert.equal(request.headers['idempotency-key'], KEY);
    assert.deepEqual(await readSmallJson(request), { contract_version: '1.0', operation: 'messages.send',
      payload: { client_message_id: KEY, membership_id: MEMBER, body: '', attachments: [
        { data_base64: bytes.toString('base64'), name: 'one.txt', media_type: 'text/plain' },
      ] },
    });
    calls += 1;
    return json(response, { data: { message_id: MESSAGE } });
  });
  const file = path.join(f.workspace, 'one.txt');
  await writeFile(file, bytes);
  await sendAttachments(await f.bridge(), { paths: [file], client_message_id: KEY });
  staging = true;
  await rm(file);
  await sendAttachments(await f.bridge(), { paths: [file], client_message_id: KEY });
  assert.equal(calls, 2);
});
