import test from 'node:test';
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { setTimeout as delay } from 'node:timers/promises';
import { HubClient } from '../../dsh-acp/src/hub/http.mjs';
import { WorkspaceIntentSubscription } from '../workspace-intents.mjs';

async function server(t, handle) {
  const native = createServer(handle);
  await new Promise(resolve => native.listen(0, '127.0.0.1', resolve));
  t.after(async () => { native.closeAllConnections(); await new Promise(resolve => native.close(resolve)); });
  return new HubClient({ baseUrl: `http://127.0.0.1:${native.address().port}`, token: 'SYNTHETIC_STREAM_TOKEN' });
}

test('authenticated SSE decodes split UTF-8 and CRLF frames and ignores heartbeat comments', async t => {
  const hub = await server(t, (request, response) => {
    assert.equal(request.headers.authorization, 'Bearer SYNTHETIC_STREAM_TOKEN');
    assert.equal(request.headers.accept, 'text/event-stream');
    assert.equal(new URL(request.url, 'http://fixture').searchParams.get('receiver_instance_id'), 'fixture-instance');
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    const bytes = Buffer.from(':heartbeat\r\nevent: workspace_intents\r\ndata: {"value":"合成"}\r\n\r\nevent: workspace_intents\ndata: {"next":true}\n\n');
    for (let index = 0; index < bytes.length; index += 2) response.write(bytes.subarray(index, index + 2));
    response.end();
  });
  const frames = [];
  for await (const frame of hub.events('/events', { receiver_instance_id: 'fixture-instance' })) frames.push(frame);
  assert.deepEqual(frames, [{ event: 'workspace_intents', data: '{"value":"合成"}' }, { event: 'workspace_intents', data: '{"next":true}' }]);
});

test('workspace subscription reconnects for a fresh snapshot, stays quiet while idle, and aborts promptly', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const connectorId = '22222222-2222-4222-8222-222222222222';
  const snapshot = { connector_id: connectorId, receiver_instance_id: instanceId, workspaces: [] };
  const requests = [];
  const hub = await server(t, (request, response) => {
    requests.push(request.url);
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot)}\n\n`);
    if (requests.length === 1) response.end();
  });
  const snapshots = [], errors = [];
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: value => snapshots.push(value), onError: error => errors.push(error.code), backoffMs: [1, 2] });
  t.after(() => subscription.stop());
  subscription.start();
  for (let attempt = 0; snapshots.length < 2 && attempt < 100; attempt++) await delay(5);
  assert.deepEqual(snapshots, [snapshot, snapshot]);
  await delay(25);
  assert.equal(requests.length, 2);
  assert.ok(requests.every(url => url.startsWith('/api/v1/receiver-workspaces/events?')));
  assert.deepEqual(errors, []);
  await subscription.stop();
  assert.equal(subscription.running, null);
});

test('changed model revisions and explicit refresh requests wake settings without reconciling unchanged workspaces', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const snapshot = { connector_id: '22222222-2222-4222-8222-222222222222', receiver_instance_id: instanceId, workspaces: [] };
  const refreshId = '33333333-3333-4333-8333-333333333333';
  const hub = await server(t, (_, response) => {
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    for (const version of ['a'.repeat(64), 'b'.repeat(64), 'b'.repeat(64)]) {
      response.write(`event: workspace_intents\ndata: ${JSON.stringify({ ...snapshot, model_settings_version: version })}\n\n`);
    }
    response.write(`event: workspace_intents\ndata: ${JSON.stringify({ ...snapshot, model_settings_version: 'b'.repeat(64), model_catalog_refresh_id: refreshId })}\n\n`);
  });
  let workspaceReads = 0;
  const modelReads = [];
  const errors = [];
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: () => workspaceReads++, onModelSettingsChange: id => modelReads.push(id), onError: error => errors.push(error.code) });
  t.after(() => subscription.stop());
  subscription.start();
  for (let attempt = 0; modelReads.length < 3 && attempt < 100; attempt++) await delay(5);
  assert.deepEqual(modelReads, [null, null, refreshId]);
  assert.equal(workspaceReads, 1);
  assert.deepEqual(errors, []);
});

test('workspace subscription enables inbox_wake=true, dispatches inbox_wake without touching snapshots, and rejects invalid wake payloads', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const projectA = '33333333-3333-4333-8333-333333333333';
  const projectB = '44444444-4444-4444-8444-444444444444';
  const snapshot = { connector_id: '22222222-2222-4222-8222-222222222222', receiver_instance_id: instanceId, workspaces: [] };
  const queries = [];
  const hub = await server(t, (request, response) => {
    queries.push(new URL(request.url, 'http://fixture').searchParams.get('inbox_wake'));
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    if (queries.length === 1) {
      response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot)}\n\n`);
      response.write(`event: inbox_wake\ndata: ${JSON.stringify({ project_id: projectA })}\n\n`);
      response.write(`event: inbox_wake\ndata: ${JSON.stringify({ project_id: projectB })}\n\n`);
      response.write(`event: inbox_wake\ndata: {"project_id":"not-a-uuid"}\n\n`);
      response.end();
      return;
    }
    response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot)}\n\n`);
  });
  let snapshots = 0;
  const woken = [];
  const errors = [];
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: () => snapshots++, onInboxWake: projectId => woken.push(projectId),
    onError: error => errors.push(error.code), backoffMs: [1, 2] });
  t.after(() => subscription.stop());
  subscription.start();
  for (let attempt = 0; (woken.length < 2 || errors.length < 1 || snapshots < 2) && attempt < 200; attempt++) await delay(5);
  assert.deepEqual(queries.slice(0, 2), ['true', 'true']);
  assert.deepEqual(woken, [projectA, projectB]);
  assert.equal(snapshots, 2);
  assert.deepEqual(errors, ['WORKSPACE_CONTROL_INVALID']);
});

test('SSE authentication and malformed frames produce fixed error codes without leaking body text', async t => {
  const hub = await server(t, (request, response) => {
    if (request.url === '/denied') response.writeHead(401, { 'content-type': 'application/json' }).end(JSON.stringify({ error: { code: 'UNAUTHENTICATED', message: 'SYNTHETIC_PRIVATE_BODY' } }));
    else response.writeHead(200, { 'content-type': 'application/json' }).end('SYNTHETIC_PRIVATE_BODY');
  });
  for (const [path, code] of [['/denied', 'UNAUTHENTICATED'], ['/wrong-type', 'EVENT_STREAM_INVALID']]) {
    await assert.rejects(async () => { for await (const frame of hub.events(path)) assert.fail(frame); }, error => {
      assert.equal(error.code, code);
      assert.equal(error.message.includes('SYNTHETIC_PRIVATE_BODY'), false);
      return true;
    });
  }
});
