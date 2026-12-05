import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { Store } from '../store.mjs';

const P1 = '11111111-1111-4111-8111-111111111111';
const P2 = '22222222-2222-4222-8222-222222222222';
const event = (id, projectId, seq, payload = { text: `payload-${seq}` }) => ({
  eventId: id, projectId, seq, type: 'message.created', payload, entityId: null,
  receivedAt: '2026-01-01T00:00:00.000Z',
});

test('queueItems returns detached, ordered project/state slices; nextQueued clones one item', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-store-queue-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(dir);
  await store.ingest(event('e1', P1, 1));
  await store.ingest(event('e2', P1, 2));
  await store.ingest(event('e3', P2, 3));
  await store.updateEvent('e1', { state: 'completed' });
  await store.updateEvent('e2', { state: 'in_flight' });
  await store.ingest(event('e4', P1, 4));

  const activeP1 = store.queueItems({ projectId: P1, states: ['queued', 'in_flight'] });
  const oldPath = store.snapshot().queue.filter(item => item.projectId === P1 && ['queued', 'in_flight'].includes(item.state));
  assert.deepEqual(activeP1, oldPath);
  assert.deepEqual(activeP1.map(item => item.eventId), ['e2', 'e4']);
  assert.deepEqual(store.queueItems().map(item => item.eventId), ['e1', 'e2', 'e3', 'e4']);
  assert.deepEqual(store.queueItems({ projectId: P2, states: ['queued'] }).map(item => item.eventId), ['e3']);
  assert.deepEqual(store.queueItems({ states: [] }), []);

  activeP1[0].state = 'queued';
  activeP1[0].payload.text = 'mutated';
  const fresh = store.snapshot().queue.find(item => item.eventId === 'e2');
  assert.equal(fresh.state, 'in_flight');
  assert.equal(fresh.payload.text, 'payload-2');

  const next = store.nextQueued(P1);
  assert.equal(next.eventId, 'e4');
  assert.notStrictEqual(next, store.snapshot().queue.find(item => item.eventId === 'e4'));
  next.state = 'failed';
  next.payload.text = 'mutated';
  const freshNext = store.snapshot().queue.find(item => item.eventId === 'e4');
  assert.equal(freshNext.state, 'queued');
  assert.equal(freshNext.payload.text, 'payload-4');

  assert.equal(store.nextQueued('33333333-3333-4333-8333-333333333333'), null);
});
