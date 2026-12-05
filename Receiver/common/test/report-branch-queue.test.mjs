import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';
import os from 'node:os';
import path from 'node:path';
import { Store } from '../store.mjs';
import { Connector } from '../connector.mjs';

const P = '11111111-1111-4111-8111-111111111111';
const B1 = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa1';
const B2 = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa2';
const B3 = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa3';
const B4 = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaa4';

function route(branch, generation = 1, cutoff = 0, extra = true) {
  return { extraBranch: extra, followupActive: false, waiting: new Set(),
    binding: { project: { project_id: P }, workspace: { branch_id: branch, generation, history_after_event_seq: cutoff } } };
}

test('one report projection matches legacy per-route queue counts', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-branch-queue-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(dir);
  const base = route(B1, 0, 0, false);
  const second = route(B2, 2, 5);
  const third = route(B3, 1, 0);
  third.followupActive = true;
  const records = [];
  const add = (branch, seq, state, extra = {}) => {
    const eventId = randomUUID();
    records.push({ eventId, projectId: P, branchId: branch, seq, type: 'message.created',
      payload: { message_id: randomUUID(), ...extra }, entityId: null });
    return { eventId, state };
  };
  const queued = [
    add(B1, 1, 'queued'),
    add(B2, 2, 'queued'),
    add(B3, 3, 'queued'),
    add(B4, 4, 'queued'), // unknown branch: no route owns it
    add(undefined, 5, 'queued'), // base fallback
  ];
  const keyed = add(B2, 6, 'queued', { session_key: `${P}:${B2}` }); // explicit session ownership
  const unknownOld = add(B2, 4, 'unknown');
  const unknownNew = add(B2, 9, 'unknown');
  const failed = add(B3, 10, 'failed');
  const waiting = add(B3, 11, 'waiting_user');
  await store.ingestBatch(records);
  for (const item of [...queued, keyed, unknownOld, unknownNew, failed, waiting]) {
    await store.updateEvent(item.eventId, { state: item.state });
  }
  const connector = Object.assign(Object.create(Connector.prototype), { store, workspaceReports: true,
    branchSessionsOn: () => true, turnControls: { enabled: false, active: new Map() }, harness: {} });
  const routes = [base, second, third];
  let reads = 0;
  const originalQueueItems = store.queueItems.bind(store);
  store.queueItems = (...args) => { reads++; return originalQueueItems(...args); };
  const grouped = connector.queueCountsForRoutes(routes);
  store.queueItems = originalQueueItems;
  assert.equal(reads, 1, 'one scoped projection for the whole report');
  for (const entry of routes) {
    const legacy = connector.queueCounts(entry);
    assert.deepEqual(grouped.get(entry), legacy);
    const activity = connector.activityFor(entry, legacy);
    const left = { ...entry, activity, since: '2026-01-01T00:00:00.000Z', waiting: new Set() };
    const right = { ...entry, activity, since: '2026-01-01T00:00:00.000Z', waiting: new Set() };
    assert.deepEqual(connector.branchReport(right, grouped.get(entry)), connector.branchReport(left));
  }
  assert.deepEqual([...grouped.values()].map(count => count.queued), [2, 2, 1]);
  assert.equal(grouped.get(second).unknown, 1, 'unknown at/before cutoff is superseded');
  assert.equal(grouped.get(third).in_flight, 1, 'followupActive adds one in-flight');
  assert.equal(grouped.get(second).failed, 0);
  assert.equal(grouped.get(third).failed, 1);
  assert.equal(grouped.get(third).waiting_user, 1);
});
