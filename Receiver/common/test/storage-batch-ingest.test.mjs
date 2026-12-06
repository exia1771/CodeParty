import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { syncBuiltinESMExports } from 'node:module';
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

test('a failed batch is invisible; a concurrent successful batch cannot resurrect it', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-store-batch-overlap-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(dir);
  const original = fs.writeFile;
  let release;
  let entered;
  const enteredPromise = new Promise(resolve => { entered = resolve; });
  const gate = new Promise(resolve => { release = resolve; });
  let calls = 0;
  fs.writeFile = async (...args) => {
    if (String(args[0]) === `${store.file}.tmp` && ++calls === 1) {
      entered();
      await gate;
      throw Object.assign(new Error('synthetic first commit failure'), { code: 'SYNTHETIC' });
    }
    return original(...args);
  };
  syncBuiltinESMExports();
  try {
    const a = store.ingestBatch([event('a1', 1), event('a2', 2)]).then(() => null, error => error);
    await enteredPromise;
    assert.deepEqual(store.snapshot().queue, [], 'uncommitted batch must not be visible');
    assert.deepEqual(store.queueItems(), []);
    const b = store.ingestBatch([event('b1', 1)]);
    release();
    assert.equal((await a)?.code, 'SYNTHETIC');
    assert.deepEqual(await b, ['b1']);
    assert.deepEqual(store.snapshot().queue.map(item => item.eventId), ['b1']);
    const reopened = await Store.open(dir);
    assert.deepEqual(reopened.snapshot().queue.map(item => item.eventId), ['b1']);
    assert.deepEqual(await store.ingestBatch([event('a1', 1), event('a2', 2)]), ['a1', 'a2']);
    assert.deepEqual(store.snapshot().queue.map(item => item.eventId), ['b1', 'a1', 'a2']);
  } finally {
    fs.writeFile = original;
    syncBuiltinESMExports();
  }
});

test('a failed batch does not leak into concurrent binding, cursor or update writes', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-store-batch-ops-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(dir);
  await store.ingest(event('base', 1));
  const original = fs.writeFile;
  let release;
  let entered;
  const enteredPromise = new Promise(resolve => { entered = resolve; });
  const gate = new Promise(resolve => { release = resolve; });
  let calls = 0;
  fs.writeFile = async (...args) => {
    if (String(args[0]) === `${store.file}.tmp` && ++calls === 1) {
      entered();
      await gate;
      throw Object.assign(new Error('synthetic batch failure'), { code: 'SYNTHETIC' });
    }
    return original(...args);
  };
  syncBuiltinESMExports();
  try {
    const a = store.ingestBatch([event('a1', 2), event('a2', 3)]).then(() => null, error => error);
    await enteredPromise;
    const binding = store.setBinding('project-b', { sessionId: 'synthetic' });
    const cursor = store.advanceCursor('project-b', 7);
    const update = store.updateEvent('base', { state: 'completed' });
    release();
    assert.equal((await a)?.code, 'SYNTHETIC');
    await Promise.all([binding, cursor, update]);
    const reopened = await Store.open(dir);
    assert.deepEqual(reopened.snapshot().queue.map(item => item.eventId), ['base']);
    assert.equal(reopened.binding('project-b')?.sessionId, 'synthetic');
    assert.equal(reopened.cursor('project-b'), 7);
    assert.equal(reopened.event('base')?.state, 'completed');
  } finally {
    fs.writeFile = original;
    syncBuiltinESMExports();
  }
});

test('a failed ordinary update cannot leak into a later successful batch', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-store-update-overlap-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(dir);
  await store.ingest(event('base', 1));
  const original = fs.writeFile;
  let release;
  let entered;
  const enteredPromise = new Promise(resolve => { entered = resolve; });
  const gate = new Promise(resolve => { release = resolve; });
  let calls = 0;
  fs.writeFile = async (...args) => {
    if (String(args[0]) === `${store.file}.tmp` && ++calls === 1) {
      entered();
      await gate;
      throw Object.assign(new Error('synthetic update failure'), { code: 'SYNTHETIC' });
    }
    return original(...args);
  };
  syncBuiltinESMExports();
  try {
    const update = store.updateEvent('base', { state: 'completed' }).then(() => null, error => error);
    await enteredPromise;
    const batch = store.ingestBatch([event('b1', 2)]);
    release();
    assert.equal((await update)?.code, 'SYNTHETIC');
    assert.deepEqual(await batch, ['b1']);
    const reopened = await Store.open(dir);
    assert.deepEqual(reopened.snapshot().queue.map(item => item.eventId), ['base', 'b1']);
    assert.equal(reopened.event('base')?.state, 'queued');
  } finally {
    fs.writeFile = original;
    syncBuiltinESMExports();
  }
});
