import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { Store } from '../src/store.mjs';

const projectId = '11111111-1111-1111-1111-111111111111';

async function open() {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-connector-store-'));
  return { dir, store: await Store.open(dir) };
}

test('deduplicates a replayed inbox event', async () => {
  const { store } = await open();
  const event = { eventId: 'e1', projectId, seq: 1, type: 'message.created', payload: { message_id: 'm1' } };
  assert.equal(await store.ingest(event), true);
  assert.equal(await store.ingest(event), false);
  assert.equal(store.nextQueued(projectId).eventId, 'e1');
});

test('does not advance the cursor past a pending event', async () => {
  const { store } = await open();
  await store.ingest({ eventId: 'e1', projectId, seq: 1, type: 'message.created', payload: {} });
  await store.ingest({ eventId: 'e2', projectId, seq: 2, type: 'message.created', payload: {} });
  await store.advanceCursor(projectId, 3);
  assert.equal(store.cursor(projectId), 0, 'a pending event at seq 1 blocks the cursor');
  await store.updateEvent('e1', { state: 'completed' });
  await store.advanceCursor(projectId, 3);
  assert.equal(store.cursor(projectId), 1, 'the cursor stops before the still pending seq 2');
  await store.updateEvent('e2', { state: 'skipped' });
  await store.advanceCursor(projectId, 3);
  assert.equal(store.cursor(projectId), 3);
});

test('survives a restart with its cursor and terminal states', async () => {
  const { dir, store } = await open();
  await store.ingest({ eventId: 'e1', projectId, seq: 4, type: 'message.created', payload: { message_id: 'm4' } });
  await store.updateEvent('e1', { state: 'completed' });
  await store.advanceCursor(projectId, 4);
  await store.setBinding(projectId, { membershipId: 'm', sessionId: 's' });

  const reopened = await Store.open(dir);
  assert.equal(reopened.cursor(projectId), 4);
  assert.equal(reopened.event('e1').state, 'completed');
  assert.equal(reopened.binding(projectId).sessionId, 's');
  const persisted = JSON.parse(await readFile(path.join(dir, 'state.json'), 'utf8'));
  assert.equal(persisted.cursors[projectId], 4);
});

test('reports interrupted work as recoverable without replaying it', async () => {
  const { store } = await open();
  await store.ingest({ eventId: 'e1', projectId, seq: 1, type: 'message.created', payload: {} });
  await store.updateEvent('e1', { state: 'in_flight' });
  const recoverable = store.recoverable();
  assert.equal(recoverable.length, 1);
  await store.updateEvent('e1', { state: 'unknown', reason: 'interrupted before completion' });
  assert.equal(store.recoverable().length, 0);
  assert.equal(store.nextQueued(projectId), null);
});

test('requeue keeps pending work for the next membership generation', async () => {
  const { store } = await open();
  await store.ingest({ eventId: 'e1', projectId, seq: 1, type: 'message.created', payload: {} });
  await store.updateEvent('e1', { state: 'in_flight' });
  await store.requeueProject(projectId, 'membership_replaced');
  assert.equal(store.event('e1').state, 'queued');
  assert.equal(store.nextQueued(projectId).eventId, 'e1');
});

test('a submitted native failure is never replayed by membership requeue, including after restart', async () => {
  const { dir, store } = await open();
  await store.ingest({ eventId: 'e1', projectId, seq: 1, type: 'message.created', payload: { message_id: 'm1' } });
  await store.updateEvent('e1', { state: 'in_flight', nativeInputFailed: true });
  const reopened = await Store.open(dir);
  await reopened.requeueProject(projectId, 'membership_replaced');
  assert.equal(reopened.event('e1').state, 'unknown');
  assert.equal(reopened.event('e1').reason, 'native_recovery_cancelled');
  assert.equal(reopened.nextQueued(projectId), null);
  assert.equal((await Store.open(dir)).event('e1').state, 'unknown');
  await reopened.advanceCursor(projectId, 1);
  assert.equal(reopened.cursor(projectId), 1);
});

test('a completed native input awaiting outputs keeps its no-replay fence across restart and membership replacement', async () => {
  const { dir, store } = await open();
  await store.ingest({ eventId: 'settling', projectId, seq: 1, type: 'message.created', payload: { message_id: 'm1' } });
  await store.updateEvent('settling', { state: 'in_flight', nativeInputSubmitted: true });
  const reopened = await Store.open(dir);
  assert.equal(reopened.event('settling').nativeInputSubmitted, true);
  assert.equal(reopened.recoverable()[0].nativeInputSubmitted, true);
  await reopened.requeueProject(projectId, 'membership_replaced');
  assert.equal(reopened.event('settling').state, 'unknown');
  assert.equal(reopened.nextQueued(projectId), null);
  const persisted = await Store.open(dir);
  assert.equal(persisted.event('settling').state, 'unknown');
  assert.equal(persisted.snapshot().queue[0].payload, null);
  await persisted.advanceCursor(projectId, 1);
  assert.equal(persisted.cursor(projectId), 1);
});

test('first start adopts state that never recorded a Hub instance', async () => {
  const { store } = await open();
  await store.ingest({ eventId: 'e1', projectId, seq: 3, type: 'message.created', payload: {} });
  assert.equal(await store.switchHubInstance('hub-a'), false);
  assert.equal(store.hubInstanceId, 'hub-a');
  assert.equal(store.event('e1').state, 'queued');
});

test('progress of another Hub instance is parked and restored when it returns', async () => {
  const { dir, store } = await open();
  await store.switchHubInstance('hub-a');
  await store.setBinding(projectId, { membershipId: 'm', sessionId: 's' });
  for (const [eventId, seq] of [['e1', 1], ['e2', 2], ['e3', 3]]) {
    await store.ingest({ eventId, projectId, seq, type: 'message.created', payload: { message_id: eventId } });
  }
  await store.updateEvent('e1', { state: 'completed' });
  await store.updateEvent('e2', { state: 'in_flight' });
  await store.advanceCursor(projectId, 3);

  assert.equal(await store.switchHubInstance('hub-test'), false);
  assert.equal(store.cursor(projectId), 0);
  assert.equal(store.event('e1'), null);
  assert.equal(store.binding(projectId), null);

  const reopened = await Store.open(dir);
  assert.equal(await reopened.switchHubInstance('hub-a'), true);
  assert.equal(reopened.cursor(projectId), 1);
  assert.equal(reopened.event('e1').state, 'completed');
  // A running turn cannot be resumed against another instance; untouched work waits.
  assert.equal(reopened.event('e2').state, 'unknown');
  assert.equal(reopened.event('e2').reason, 'hub_instance_changed');
  assert.equal(reopened.nextQueued(projectId).eventId, 'e3');
  assert.equal(reopened.binding(projectId), null, 'discovery rebuilds bindings');
  assert.deepEqual(Object.keys(reopened.snapshot().parked), ['hub-test']);
});

test('only the most recent parked Hub instances are kept', async () => {
  const { store } = await open();
  await store.switchHubInstance('hub-0');
  for (let n = 1; n <= 12; n++) {
    await store.switchHubInstance(`hub-${n}`);
    await new Promise(resolve => setTimeout(resolve, 2));
  }
  const parked = Object.keys(store.snapshot().parked);
  assert.equal(parked.length, 8);
  assert.ok(parked.includes('hub-11') && !parked.includes('hub-0'));
});

test('conversation branches: whole-binding writes of the same route keep the branch map; another route starts empty', async () => {
  const { dir, store } = await open();
  const route = { membershipId: 'm1', agentId: 'a1', connectorId: 'c1' };
  const map = { 'branch-a': { sessionId: 's-a', actualPath: '/w', updatedAt: '2026-11-04T00:00:00.000Z' } };
  await store.setBinding(projectId, { ...route, sessionId: 's-a', sessionBranchId: 'branch-a', branchSessions: map });
  // The many call sites that rebuild the binding without mentioning the map.
  await store.setBinding(projectId, { ...route, contextVersion: '2', sessionId: null });
  await store.setBinding(projectId, { ...route, sessionId: 's-b', workspaceGeneration: 3 });
  assert.deepEqual(store.branchSessions(projectId, route), map);
  assert.equal(store.binding(projectId).sessionBranchId, 'branch-a');
  await store.resetProject(projectId);
  assert.deepEqual(store.branchSessions(projectId, route), map);
  const reread = await Store.open(dir);
  assert.deepEqual(reread.branchSessions(projectId, route), map);
  assert.deepEqual(reread.branchSessions(projectId, { ...route, membershipId: 'm2' }), {});
  await store.setBinding(projectId, { ...route, membershipId: 'm2', sessionId: null });
  assert.equal(store.binding(projectId).branchSessions, undefined);
  assert.equal(store.binding(projectId).sessionBranchId, undefined);
  // The map holds identifiers and paths only.
  assert.doesNotMatch(await readFile(path.join(dir, 'state.json'), 'utf8'), /body|prompt|token/i);
});


test('CB2 persists branch identity and interaction ownership, including Hub parking, and never ACKs the pending candidate itself', async () => {
  const { dir, store } = await open();
  await store.switchHubInstance('hub-a');
  const key = `${projectId}:branch-b`;
  await store.ingest({ eventId: 'branch-event', projectId: key, routeProjectId: projectId, branchId: 'branch-b',
    seq: 3, type: 'message.created', payload: {} });
  assert.equal(await store.advanceCursor(key, 3), true);
  assert.equal(store.cursor(key), 2);
  await store.setInteractionSession('card-b', key);
  const reopened = await Store.open(dir);
  assert.equal(reopened.nextQueued(key).branchId, 'branch-b');
  assert.equal(reopened.interactionSession('card-b'), key);
  await reopened.switchHubInstance('hub-b');
  assert.equal(reopened.interactionSession('card-b'), null);
  await reopened.switchHubInstance('hub-a');
  assert.equal(reopened.interactionSession('card-b'), key);
});
