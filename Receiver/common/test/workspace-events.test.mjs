import test from 'node:test';
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { setTimeout as delay } from 'node:timers/promises';
import { HubClient } from '../../dsh-acp/src/hub/http.mjs';
import { WorkspaceIntentSubscription } from '../workspace-intents.mjs';

async function until(check, timeoutMs = 3000) {
  const deadline = Date.now() + timeoutMs;
  while (!check()) {
    if (Date.now() > deadline) throw new Error('Synthetic fixture timeout');
    await delay(5);
  }
}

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

test('first reconnect after a stream ends is immediate while repeated failures keep the backoff schedule', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const snapshot = { connector_id: '22222222-2222-4222-8222-222222222222', receiver_instance_id: instanceId, workspaces: [] };
  const times = [];
  const hub = await server(t, (_, response) => {
    times.push(performance.now());
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot)}\n\n`);
    response.end();
  });
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: () => {}, onError: () => {}, backoffMs: [200, 400] });
  t.after(() => subscription.stop());
  subscription.start();
  await until(() => times.length >= 4, 3000);
  assert.ok(times[1] - times[0] < 150, 'first reconnect after stream end is immediate, not delayed by backoff');
  assert.ok(times[2] - times[1] >= 150, 'the failed immediate attempt enters the first backoff step');
  assert.ok(times[3] - times[2] >= 300, 'repeated failures keep escalating through the backoff schedule');
  await subscription.stop();
  assert.equal(times.length, 4, 'stopping prevents another reconnect');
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

test('slow workspace snapshot application does not delay a following inbox_wake', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const project = '33333333-3333-4333-8333-333333333333';
  const snapshot = { connector_id: '22222222-2222-4222-8222-222222222222', receiver_instance_id: instanceId, workspaces: [] };
  const gate = Promise.withResolvers();
  const hub = await server(t, (_, response) => {
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot)}\n\n`);
    response.write(`event: inbox_wake\ndata: ${JSON.stringify({ project_id: project })}\n\n`);
  });
  let snapshotStarted = false;
  const woken = [];
  const errors = [];
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: async () => { snapshotStarted = true; await gate.promise; },
    onInboxWake: projectId => woken.push(projectId), onError: error => errors.push(error) });
  t.after(() => { gate.resolve(); return subscription.stop(); });
  subscription.start();
  for (let attempt = 0; attempt < 100 && !snapshotStarted; attempt++) await delay(5);
  assert.equal(snapshotStarted, true);
  for (let attempt = 0; attempt < 100 && woken.length === 0; attempt++) await delay(5);
  assert.deepEqual(woken, [project], 'inbox_wake must be dispatched while the snapshot is still applying');
  assert.deepEqual(errors, []);
});

test('slow browser site synchronization does not delay a following inbox_wake', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const project = '33333333-3333-4333-8333-333333333333';
  const snapshot = { connector_id: '22222222-2222-4222-8222-222222222222', receiver_instance_id: instanceId, workspaces: [] };
  const gate = Promise.withResolvers();
  const hub = await server(t, (_, response) => {
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot)}\n\n`);
    response.write(`event: inbox_wake\ndata: ${JSON.stringify({ project_id: project })}\n\n`);
  });
  let browserStarted = false;
  const woken = [];
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: () => {},
    applyBrowserSites: async () => { browserStarted = true; await gate.promise; },
    onInboxWake: projectId => woken.push(projectId), onError: () => {} });
  t.after(() => { gate.resolve(); return subscription.stop(); });
  subscription.start();
  for (let attempt = 0; attempt < 100 && !browserStarted; attempt++) await delay(5);
  assert.equal(browserStarted, true);
  for (let attempt = 0; attempt < 100 && woken.length === 0; attempt++) await delay(5);
  assert.deepEqual(woken, [project], 'inbox_wake must be dispatched while browser sites are still syncing');
});

test('decoupled workspace snapshots still apply in arrival order', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const connectorId = '22222222-2222-4222-8222-222222222222';
  const project = '33333333-3333-4333-8333-333333333333';
  const membership = '44444444-4444-4444-8444-444444444444';
  const request = '55555555-5555-4555-8555-555555555555';
  const snapshots = [0, 1].map(generation => ({ connector_id: connectorId, receiver_instance_id: instanceId,
    workspaces: [{ project_id: project, membership_id: membership, branch_id: null,
      workspace: { generation, request_id: generation ? request : null, requested_path: '/synthetic',
        history_after_event_seq: 0, state: 'pending' } }] }));
  const hub = await server(t, (_, response) => {
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    for (const snapshot of snapshots) response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot)}\n\n`);
  });
  const applied = [];
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: async snapshot => {
      const generation = snapshot.workspaces[0].workspace.generation;
      if (!generation) await delay(40);
      applied.push(`start:${generation}`);
      applied.push(`end:${generation}`);
    }, onError: () => {} });
  t.after(() => subscription.stop());
  subscription.start();
  for (let attempt = 0; attempt < 100 && applied.length < 4; attempt++) await delay(5);
  assert.deepEqual(applied, ['start:0', 'end:0', 'start:1', 'end:1']);
});

test('a failed snapshot discards later queued snapshots from the same connection', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const connectorId = '22222222-2222-4222-8222-222222222222';
  const refresh = ['33333333-3333-4333-8333-333333333331', '33333333-3333-4333-8333-333333333332', '33333333-3333-4333-8333-333333333333'];
  const snapshot = (sequence, version) => ({ connector_id: connectorId, receiver_instance_id: instanceId,
    workspaces: [{ sequence }], model_settings_version: String(version).repeat(64), model_catalog_refresh_id: refresh[sequence - 1] });
  const gate = Promise.withResolvers();
  let connections = 0;
  const hub = await server(t, (_, response) => {
    connections++;
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    if (connections === 1) {
      for (const sequence of [1, 2]) response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot(sequence, sequence))}\n\n`);
      response.end();
      return;
    }
    response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot(3, 3))}\n\n`);
  });
  const applied = [];
  const models = [];
  const errors = [];
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: async value => {
      const sequence = value.workspaces[0].sequence;
      applied.push(sequence);
      if (sequence === 1) { await gate.promise; throw Object.assign(new Error('synthetic snapshot failure'), { code: 'SYNTHETIC_SNAPSHOT_FAILURE' }); }
    },
    onModelSettingsChange: refreshId => models.push(refreshId),
    onError: error => errors.push(error.code), backoffMs: [20, 20] });
  t.after(() => subscription.stop());
  subscription.start();
  await delay(30); // both frames are queued and the first connection has ended
  gate.resolve();
  await until(() => applied.includes(3));
  assert.deepEqual(applied, [1, 3], 'snapshot 2 from the failed connection must not be applied');
  assert.deepEqual(models, [refresh[2]], 'the stale connection must not publish model settings');
  assert.deepEqual(errors, ['SYNTHETIC_SNAPSHOT_FAILURE']);
  assert.equal(connections, 2);
});

test('control snapshots apply before their model settings notification', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const connectorId = '22222222-2222-4222-8222-222222222222';
  const refresh = ['33333333-3333-4333-8333-333333333331', '33333333-3333-4333-8333-333333333332'];
  const snapshot = sequence => ({ connector_id: connectorId, receiver_instance_id: instanceId,
    workspaces: [{ sequence }], model_settings_version: String(sequence).repeat(64), model_catalog_refresh_id: refresh[sequence - 1] });
  const hub = await server(t, (_, response) => {
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    for (const sequence of [1, 2]) response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot(sequence))}\n\n`);
  });
  const order = [];
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: async value => {
      const sequence = value.workspaces[0].sequence;
      order.push(`snapshot:${sequence}:start`);
      await delay(30);
      order.push(`snapshot:${sequence}:end`);
    },
    onModelSettingsChange: refreshId => order.push(`model:${refreshId}`), onError: () => {} });
  t.after(() => subscription.stop());
  subscription.start();
  await until(() => order.length === 6);
  assert.deepEqual(order, ['snapshot:1:start', 'snapshot:1:end', `model:${refresh[0]}`,
    'snapshot:2:start', 'snapshot:2:end', `model:${refresh[1]}`]);
});

test('stopping a subscription does not apply already-queued control snapshots', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const connectorId = '22222222-2222-4222-8222-222222222222';
  const snapshot = sequence => ({ connector_id: connectorId, receiver_instance_id: instanceId, workspaces: [{ sequence }] });
  const gate = Promise.withResolvers();
  const hub = await server(t, (_, response) => {
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    for (const sequence of [1, 2]) response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot(sequence))}\n\n`);
  });
  const applied = [];
  let started = false;
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: async value => {
      const sequence = value.workspaces[0].sequence;
      if (sequence === 1) { started = true; await gate.promise; }
      applied.push(sequence);
    }, onError: () => {} });
  subscription.start();
  await until(() => started);
  await delay(20);
  const stopping = subscription.stop();
  gate.resolve();
  await stopping;
  assert.deepEqual(applied, [1], 'the queued snapshot must not start after stop');
  await subscription.stop();
});

test('a failed snapshot application is reported and reconnects for a fresh snapshot', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const snapshot = { connector_id: '22222222-2222-4222-8222-222222222222', receiver_instance_id: instanceId, workspaces: [] };
  let connections = 0;
  const hub = await server(t, (_, response) => {
    connections += 1;
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    // Keep streams open so only the failed snapshot abort triggers reconnect and the fresh connection stays active.
    response.write(`event: workspace_intents\ndata: ${JSON.stringify(snapshot)}\n\n`);
  });
  let calls = 0;
  const errors = [];
  const subscription = new WorkspaceIntentSubscription({ hub, instanceId,
    onSnapshot: () => { if (++calls === 1) throw Object.assign(new Error('synthetic snapshot failure'), { code: 'SYNTHETIC_SNAPSHOT_FAILURE' }); },
    onError: error => errors.push(error.code), backoffMs: [1, 2] });
  t.after(() => subscription.stop());
  subscription.start();
  await until(() => calls >= 2 && errors.length >= 1);
  await delay(20);
  assert.equal(connections, 2);
  assert.equal(calls, 2);
  assert.deepEqual(errors, ['SYNTHETIC_SNAPSHOT_FAILURE']);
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

test('pending model version flag is raised immediately on SSE arrival and cleared on settle, error/reconnect, and stop', async t => {
  const instanceId = '11111111-1111-4111-8111-111111111111';
  const connectorId = '22222222-2222-4222-8222-222222222222';
  const makeSnap = version => ({ connector_id: connectorId, receiver_instance_id: instanceId, workspaces: [], model_settings_version: version });
  const v1 = 'a'.repeat(64);
  const v2 = 'b'.repeat(64);
  let gate = Promise.withResolvers();
  let streamCount = 0;
  const hub = await server(t, (_, response) => {
    streamCount++;
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    if (streamCount === 1) {
      response.write(`event: workspace_intents\ndata: ${JSON.stringify(makeSnap(v1))}\n\n`);
      response.write(`event: workspace_intents\ndata: ${JSON.stringify(makeSnap(v2))}\n\n`);
    } else {
      response.write(`event: workspace_intents\ndata: ${JSON.stringify(makeSnap(v2))}\n\n`);
    }
  });

  let snapCalls = 0;
  let modelCalls = 0;
  const subscription = new WorkspaceIntentSubscription({
    hub,
    instanceId,
    onSnapshot: async () => {
      snapCalls++;
      if (snapCalls === 1) await gate.promise;
    },
    onModelSettingsChange: () => { modelCalls++; },
    onError: () => {},
    backoffMs: [5, 5],
  });
  t.after(() => subscription.stop());
  subscription.start();

  await until(() => snapCalls === 1 && subscription.modelNoticeSequence >= 1);
  assert.equal(subscription.hasPendingModelVersion, true, 'must expose pending model version while snapshotChain is blocked');
  assert.equal(modelCalls, 0);

  gate.resolve();
  await until(() => modelCalls >= 1 && subscription.hasPendingModelVersion === false);

  // If the connection fails while a model change is still pending behind a slow snapshot,
  // pendingModelTokens and hasModelVersion reset cleanly until the reconnect frame settles.
  gate = Promise.withResolvers();
  const v3 = 'c'.repeat(64);
  const v4 = 'd'.repeat(64);
  let reconnectHubCalls = 0;
  const errHub = await server(t, (_, response) => {
    reconnectHubCalls++;
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    if (reconnectHubCalls === 1) {
      response.write(`event: workspace_intents\ndata: ${JSON.stringify(makeSnap(v3))}\n\n`);
      response.write(`event: workspace_intents\ndata: ${JSON.stringify(makeSnap(v4))}\n\n`);
    } else {
      response.write(`event: workspace_intents\ndata: ${JSON.stringify(makeSnap(v4))}\n\n`);
    }
  });
  let errSnaps = 0;
  let errModels = 0;
  const errSub = new WorkspaceIntentSubscription({
    hub: errHub,
    instanceId,
    onSnapshot: async () => {
      errSnaps++;
      if (errSnaps === 1) {
        await gate.promise;
        throw Object.assign(new Error('boom'), { code: 'SYNTHETIC_ERR' });
      }
    },
    onModelSettingsChange: () => { errModels++; },
    onError: () => {},
    backoffMs: [5, 5],
  });
  t.after(() => errSub.stop());
  errSub.start();
  await until(() => errSnaps === 1 && errSub.hasPendingModelVersion === true);
  gate.resolve();
  await until(() => errModels >= 1 && errSnaps >= 2 && errSub.hasPendingModelVersion === false);

  await subscription.stop();
  assert.equal(subscription.hasPendingModelVersion, false);
  assert.equal(subscription.hasModelVersion, false);
});
