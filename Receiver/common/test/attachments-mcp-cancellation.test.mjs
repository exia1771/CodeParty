import test from 'node:test';
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { PassThrough } from 'node:stream';
import { mkdtemp, mkdir, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { startMcpServer } from '../attachments-bridge.mjs';

const PROJECT = '00000000-0000-4000-8000-000000000001';
const MEMBER = '00000000-0000-4000-8000-000000000002';
const MESSAGE = '00000000-0000-4000-8000-000000000003';
const KEY = 'act:fixed-attachment-cancel:1';
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

async function fixture(t, route, options = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-attachment-cancel-'));
  await mkdir(path.join(root, 'work'));
  const file = path.join(root, 'work', 'fixed.txt');
  await writeFile(file, 'fixed synthetic bytes');
  const requests = [];
  const server = createServer(async (request, response) => {
    const entry = { url: request.url, method: request.method, key: request.headers['idempotency-key'] };
    requests.push(entry);
    response.on('close', () => { entry.closed = true; });
    if (request.method === 'POST') {
      let body = '';
      for await (const chunk of request) body += chunk;
      entry.payload = JSON.parse(body).payload;
    }
    if (await route(request, response, entry, requests) === true) return;
    response.setHeader('Content-Type', 'application/json');
    response.end(JSON.stringify(request.url === '/api/v1/meta'
      ? { data: { contract_version: '1.0', limits: {} } }
      : { data: { message_id: MESSAGE } }));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const input = new PassThrough();
  const output = new PassThrough();
  const replies = [];
  let pending = '';
  output.on('data', bytes => {
    pending += bytes;
    let end;
    while ((end = pending.indexOf('\n')) >= 0) {
      replies.push(JSON.parse(pending.slice(0, end)));
      pending = pending.slice(end + 1);
    }
  });
  const control = await startMcpServer({ input, output, env: {
    HARNESSHUB_BASE_URL: `http://127.0.0.1:${server.address().port}`,
    HARNESSHUB_LOCAL_TOKEN: 'fixed-synthetic-token', HARNESSHUB_PROJECT_ID: PROJECT,
    HARNESSHUB_MEMBERSHIP_ID: MEMBER, HARNESSHUB_WORKSPACE: path.join(root, 'work'),
    HARNESSHUB_STATE_DIR: path.join(root, 'state'), HARNESSHUB_CACHE_DIR: path.join(root, 'cache'),
  }, ...options });
  t.after(async () => {
    control.close(); input.end(); output.destroy();
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
    await rm(root, { recursive: true, force: true });
  });
  const send = value => input.write(JSON.stringify(value) + '\n');
  const call = id => send({ jsonrpc: '2.0', id, method: 'tools/call', params: {
    name: 'attachments_send', arguments: { paths: [file], body: 'fixed synthetic body', client_message_id: KEY },
  } });
  const wait = async predicate => {
    const until = Date.now() + 1000;
    while (!predicate() && Date.now() < until) await sleep(5);
    assert.ok(predicate(), 'attachment call did not reach its expected terminal state');
  };
  const result = id => replies.find(reply => reply.id === id)?.result;
  const payload = id => result(id) && JSON.parse(result(id).content[0].text);
  return { requests, send, call, wait, result, payload, file, input };
}

test('cancelling metadata initialization aborts that call and a later call can initialize', async t => {
  let stalled = true;
  const f = await fixture(t, async (request) => request.url === '/api/v1/meta' && stalled);
  f.call(1);
  await f.wait(() => f.requests.length === 1);
  f.send({ jsonrpc: '2.0', method: 'notifications/cancelled', params: { requestId: 1 } });
  await f.wait(() => f.result(1));
  assert.equal(f.payload(1).code, 'REQUEST_CANCELLED');
  assert.equal(f.payload(1).details.client_message_id, KEY);
  stalled = false;
  f.call(2);
  await f.wait(() => f.result(2));
  assert.equal(f.payload(2).message_id, MESSAGE);
  assert.equal(f.requests.filter(request => request.method === 'POST').length, 1);
});

test('cancelling one concurrent initialization does not cancel another call', async t => {
  let metaReads = 0;
  const f = await fixture(t, async request => request.url === '/api/v1/meta' && ++metaReads === 1);
  f.call('first');
  await f.wait(() => f.requests.length === 1);
  f.call('second');
  f.send({ jsonrpc: '2.0', method: 'notifications/cancelled', params: { requestId: 'first' } });
  await f.wait(() => f.result('first') && f.result('second'));
  assert.equal(f.payload('first').code, 'REQUEST_CANCELLED');
  assert.equal(f.payload('second').message_id, MESSAGE);
});

test('call deadline bounds initialization and returns the stable retry key', async t => {
  const f = await fixture(t, async request => request.url === '/api/v1/meta', { callTimeoutMs: 50 });
  f.call(1);
  await f.wait(() => f.result(1));
  assert.equal(f.payload(1).code, 'ATTACHMENT_TIMEOUT');
  assert.equal(f.payload(1).details.client_message_id, KEY);
  assert.equal(f.requests.filter(request => request.method === 'POST').length, 0);
});

test('cancellation aborts a pending send without retrying or losing its snapshot', async t => {
  let stall = true;
  const f = await fixture(t, async request => request.method === 'POST' && stall);
  f.call(1);
  await f.wait(() => f.requests.some(request => request.method === 'POST'));
  f.send({ jsonrpc: '2.0', method: 'notifications/cancelled', params: { requestId: 1 } });
  await f.wait(() => f.result(1));
  assert.equal(f.payload(1).code, 'REQUEST_CANCELLED');
  await f.wait(() => f.requests.find(request => request.method === 'POST')?.closed);
  await writeFile(f.file, 'changed after uncertain send');
  stall = false;
  f.call(2);
  await f.wait(() => f.result(2));
  assert.equal(f.payload(2).message_id, MESSAGE);
  assert.deepEqual(f.requests.filter(request => request.method === 'POST').map(request => request.key), [KEY, KEY]);
  assert.deepEqual(f.requests.filter(request => request.method === 'POST').map(request => request.payload.attachments[0].data_base64),
    [Buffer.from('fixed synthetic bytes').toString('base64'), Buffer.from('fixed synthetic bytes').toString('base64')]);
});

test('known send success returns even when optional attachment metadata stalls', async t => {
  const f = await fixture(t, async request => request.url.includes('/messages/'),
    { callTimeoutMs: 500, metadataTimeoutMs: 40 });
  f.call(1);
  await f.wait(() => f.result(1));
  assert.equal(f.payload(1).message_id, MESSAGE);
  assert.equal(f.result(1).isError, undefined);
  assert.equal(f.requests.filter(request => request.url === '/api/v1/meta').length, 1);
});

test('call deadline aborts a pending upload and keeps its result uncertain', async t => {
  const f = await fixture(t, async request => request.method === 'POST', { callTimeoutMs: 100 });
  f.call(1);
  await f.wait(() => f.result(1));
  assert.equal(f.payload(1).code, 'ATTACHMENT_TIMEOUT');
  assert.equal(f.payload(1).details.client_message_id, KEY);
  await f.wait(() => f.requests.find(request => request.method === 'POST')?.closed);
  assert.equal(f.requests.filter(request => request.method === 'POST').length, 1);
});

test('cancellation during optional metadata preserves the already confirmed send receipt', async t => {
  const f = await fixture(t, async request => request.url.includes('/messages/'));
  f.call(1);
  await f.wait(() => f.requests.some(request => request.url.includes('/messages/')));
  f.send({ jsonrpc: '2.0', method: 'notifications/cancelled', params: { requestId: 1 } });
  await f.wait(() => f.result(1));
  assert.equal(f.payload(1).message_id, MESSAGE);
  assert.equal(f.result(1).isError, undefined);
});

test('closing MCP input aborts pending upload and never emits a late reply', async t => {
  const f = await fixture(t, async request => request.method === 'POST');
  f.call(1);
  await f.wait(() => f.requests.some(request => request.method === 'POST'));
  f.input.end();
  await f.wait(() => f.requests.find(request => request.method === 'POST')?.closed);
  assert.equal(f.result(1), undefined);
  assert.equal(f.requests.filter(request => request.method === 'POST').length, 1);
});
