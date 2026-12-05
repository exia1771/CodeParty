import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { Store } from '../store.mjs';

const P = '11111111-1111-4111-8111-111111111111';
const event = (id, seq, extra = {}) => ({
  eventId: id, projectId: P, seq, type: 'message.created', payload: { message_id: `message-${seq}` },
  entityId: null, receivedAt: '2026-01-01T00:00:00.000Z', ...extra,
});

test('ingestBatch commits once, skips duplicates and keeps input order', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-store-batch-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(dir);
  const accepted = await store.ingestBatch([event('e1', 1), event('e2', 2), event('e3', 3)]);
  assert.deepEqual(accepted, ['e1', 'e2', 'e3']);
  assert.deepEqual(store.snapshot().queue.map(item => item.eventId), ['e1', 'e2', 'e3']);
  assert.deepEqual(store.snapshot().queue.map(item => item.seq), [1, 2, 3]);

  const mixed = await store.ingestBatch([event('e2', 2), event('e4', 4)]);
  assert.deepEqual(mixed, ['e4']);
  assert.deepEqual(store.snapshot().queue.map(item => item.eventId), ['e1', 'e2', 'e3', 'e4']);
  assert.deepEqual(await store.ingestBatch([event('e1', 1)]), []);
});

test('a failed batch commit rolls back all additions and can be retried', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-store-batch-fail-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(dir);
  // A directory at the temp path makes fs.writeFile fail deterministically.
  await mkdir(`${store.file}.tmp`);
  let failure;
  try { await store.ingestBatch([event('e1', 1), event('e2', 2)]); } catch (error) { failure = error; }
  assert.equal(failure?.code, 'EISDIR');
  assert.deepEqual(store.snapshot().queue, []);
  assert.deepEqual(store.snapshot().events, {});
  assert.equal(store.cursor(P), 0);
  await rm(`${store.file}.tmp`, { recursive: true, force: true });
  assert.deepEqual(await store.ingestBatch([event('e1', 1), event('e2', 2)]), ['e1', 'e2']);
  const reopened = await Store.open(dir);
  assert.deepEqual(reopened.snapshot().queue.map(item => item.eventId), ['e1', 'e2']);
  await writeFile(`${store.file}.tmp`, '{"version":1,"broken":true}\n');
  const afterStaleTmp = await Store.open(dir);
  assert.deepEqual(afterStaleTmp.snapshot().queue.map(item => item.eventId), ['e1', 'e2']);
});
