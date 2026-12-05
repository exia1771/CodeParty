import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';
import os from 'node:os';
import path from 'node:path';
import { Store } from '../store.mjs';
import { Connector } from '../connector.mjs';

const P = '11111111-1111-4111-8111-111111111111';

function item(seq, { payload = { message_id: randomUUID() }, acknowledged_at } = {}) {
  return { event_id: randomUUID(), event_seq: seq, event_type: 'message.created',
    payload: JSON.stringify(payload), entity_id: null, ...(acknowledged_at ? { acknowledged_at } : {}) };
}

async function fixture(t, items) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-inbox-batch-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(dir);
  const connector = Object.assign(Object.create(Connector.prototype), {
    store,
    hub: { get: async () => ({ items, has_more: false }) },
    current: () => true,
    branchSessionsOn: () => false,
    interactionRoutes: new Map(),
    advance: Connector.prototype.advance,
  });
  const route = { binding: { project: { project_id: P } } };
  let batches = 0;
  const originalBatch = store.ingestBatch.bind(store);
  store.ingestBatch = async records => { batches++; return originalBatch(records); };
  return { connector, store, route, batches: () => batches };
}

test('pullInboxNow batches consecutive qualified events into one commit', async t => {
  const items = Array.from({ length: 10 }, (_, index) => item(index + 1));
  const { connector, store, route, batches } = await fixture(t, items);
  const received = await connector.pullInboxNow(route, 0, () => true);
  assert.equal(received, 10);
  assert.equal(batches(), 1);
  assert.deepEqual(store.snapshot().queue.map(entry => entry.seq), [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
  assert.equal(store.snapshot().queue.every(entry => entry.state === 'queued'), true);
  assert.equal(store.cursor(P), 0, 'queued entries keep the cursor clamped');
});

test('invalid events and already-acknowledged first-sync items are barriers, not batch members', async t => {
  const valid1 = item(1), valid2 = item(2), invalid = item(3, { payload: {} }), valid4 = item(4), valid5 = item(5);
  const first = await fixture(t, [valid1, valid2, invalid, valid4, valid5]);
  await first.connector.pullInboxNow(first.route, 0, () => true);
  assert.equal(first.batches(), 3, 'flush pair, single invalid commit, then pair');
  assert.deepEqual(first.store.snapshot().queue.map(entry => entry.eventId), [valid1.event_id, valid2.event_id,
    invalid.event_id, valid4.event_id, valid5.event_id]);
  assert.equal(first.store.snapshot().queue.find(entry => entry.eventId === invalid.event_id).state, 'failed');

  const ack = item(1, { acknowledged_at: '2026-01-01T00:00:00.000Z' });
  const second = await fixture(t, [ack, item(2), item(3)]);
  await second.connector.pullInboxNow(second.route, 0, () => true);
  assert.equal(second.batches(), 2, 'single acknowledged item then pair');
  assert.equal(second.store.snapshot().queue.find(entry => entry.eventId === ack.event_id).state, 'skipped');
});

test('a failed batch leaves no events and no advanced cursor; replay is deduplicated', async t => {
  const items = [item(1), item(2)];
  const { connector, store, route, batches } = await fixture(t, items);
  const original = store.ingestBatch;
  store.ingestBatch = async () => { throw Object.assign(new Error('synthetic batch failure'), { code: 'SYNTHETIC' }); };
  await assert.rejects(connector.pullInboxNow(route, 0, () => true), /synthetic batch failure/);
  assert.deepEqual(store.snapshot().queue, []);
  assert.equal(store.cursor(P), 0);
  store.ingestBatch = original;
  await connector.pullInboxNow(route, 0, () => true);
  assert.equal(store.snapshot().queue.length, 2);
  await connector.pullInboxNow(route, 0, () => true);
  assert.equal(store.snapshot().queue.length, 2);
  assert.equal(batches(), 2, 'successful batch + duplicate replay; the forced failure never reached the counter');
});
