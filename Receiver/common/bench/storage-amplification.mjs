#!/usr/bin/env node
// Read-only UX-04.04 measurement against the verified 8e007cd Store.
// Synthetic state, temporary directories, no connector/runtime/network.
//
//   node --expose-gc common/bench/storage-amplification.mjs [--out results.json]
//
// Measures whole-state rewrite amplification, serialization/clone cost, replay
// scans and bounded-memory effects. It never changes Store or product data.

import { mkdtemp, mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { performance } from 'node:perf_hooks';
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { Store } from '../store.mjs';

const PROJECT = '11111111-1111-4111-8111-111111111111';
const HUB = '22222222-2222-4222-8222-222222222222';
const INSTALL = '33333333-3333-4333-8333-333333333333';
const SIZES = [10, 100, 10000];
const PAYLOAD = 'x'.repeat(1024);
const NOW = '2026-01-01T00:00:00.000Z';

const args = process.argv.slice(2);
const outIndex = args.indexOf('--out');
const outFile = outIndex >= 0 ? args[outIndex + 1] : null;

const pct = (values, fraction) => {
  const sorted = [...values].sort((a, b) => a - b);
  if (!sorted.length) return null;
  const index = Math.min(sorted.length - 1, Math.max(0, Math.ceil(fraction * sorted.length) - 1));
  return sorted[index];
};
const stats = values => ({
  n: values.length,
  p50: pct(values, 0.5),
  p95: pct(values, 0.95),
  min: Math.min(...values),
  max: Math.max(...values),
});
const round = value => Math.round(value * 100) / 100;

function ids(index) {
  const suffix = String(index).padStart(8, '0');
  return { eventId: `88888888-8888-4888-8888-${suffix}`, entityId: `99999999-9999-4999-8999-${suffix}` };
}

function eventRecord(index, state = 'completed') {
  const { eventId, entityId } = ids(index);
  return {
    eventId, entityId, seq: index, projectId: PROJECT, type: 'message', state,
    payload: state === 'completed' ? null : PAYLOAD,
    receivedAt: NOW, updatedAt: NOW, attempts: state === 'completed' ? 1 : 0,
  };
}

function makeState(n) {
  const events = {}, queue = [], cursors = { [PROJECT]: n };
  for (let index = 1; index <= n; index++) {
    const record = eventRecord(index, index === n ? 'in_flight' : 'completed');
    events[record.eventId] = {
      projectId: PROJECT, seq: index, type: 'message', state: record.state,
      attempts: record.attempts, updatedAt: NOW,
    };
    queue.push(record);
  }
  return {
    version: 1, installationId: INSTALL, hubInstanceId: HUB,
    bindings: { [PROJECT]: {
      membershipId: '44444444-4444-4444-8444-444444444444', connectorId: '55555555-5555-4555-8555-555555555555',
      sessionId: 'thread-synthetic', sessionBranchId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      branchSessions: { 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa': 'thread-synthetic' },
    } },
    cursors, events, queue, parked: {}, reboundProjects: {},
  };
}

async function makeHistoryDir(n) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-store-bench-'));
  const state = makeState(n);
  await writeFile(path.join(dir, 'state.json'), `${JSON.stringify(state, null, 2)}\n`, { mode: 0o600 });
  return dir;
}

async function openStore(dir, n) {
  const started = performance.now();
  const store = await Store.open(dir);
  const openMs = performance.now() - started;
  const stateBytes = await stat(path.join(dir, 'state.json')).then(info => info.size).catch(error => error.code === 'ENOENT' ? 0 : Promise.reject(error));
  return { store, openMs, stateBytes, history: n };
}

async function measureIngest(store, suffix) {
  const started = performance.now();
  const record = eventRecord(100000 + suffix, 'queued');
  record.payload = PAYLOAD;
  const changed = await store.ingest(record);
  const elapsed = performance.now() - started;
  return { changed, elapsed, bytes: (await stat(store.file)).size };
}

async function measureAppendFromEmpty(n) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-store-append-'));
  const { store } = await openStore(dir, 0);
  const ingestTimes = [], terminalTimes = [], sizes = [];
  let ingestBytes = 0, terminalBytes = 0;
  const initial = await stat(store.file).then(info => info.size).catch(error => error.code === 'ENOENT' ? 0 : Promise.reject(error));
  for (let index = 1; index <= n; index++) {
    const record = eventRecord(index, 'queued');
    const started = performance.now();
    await store.ingest(record);
    ingestTimes.push(performance.now() - started);
    const afterIngest = (await stat(store.file)).size;
    ingestBytes += afterIngest;
    const terminal = performance.now();
    await store.updateEvent(record.eventId, { state: 'completed' });
    terminalTimes.push(performance.now() - terminal);
    const afterTerminal = (await stat(store.file)).size;
    terminalBytes += afterTerminal;
    sizes.push(afterTerminal);
  }
  const result = {
    n, history: n, writes: n * 2, initialBytes: initial, finalBytes: sizes.at(-1) ?? initial,
    ingest: { ...stats(ingestTimes), totalBytes: ingestBytes },
    terminal: { ...stats(terminalTimes), totalBytes: terminalBytes },
    totalBytes: ingestBytes + terminalBytes,
    amplification: (ingestBytes + terminalBytes) / (sizes.at(-1) ?? initial),
  };
  await rm(dir, { recursive: true, force: true });
  return result;
}

async function measureAtSize(n, appends) {
  const dir = await makeHistoryDir(n);
  const { store, openMs, stateBytes } = await openStore(dir, n);
  const cloneTimes = [], serializeTimes = [], scanTimes = [], ingestTimes = [], ingestBytes = [];
  let snapshot;
  for (let i = 0; i < 20; i++) {
    const started = performance.now();
    snapshot = store.snapshot();
    cloneTimes.push(performance.now() - started);
  }
  for (let i = 0; i < 20; i++) {
    const started = performance.now();
    JSON.stringify(snapshot, null, 2);
    serializeTimes.push(performance.now() - started);
  }
  for (let i = 0; i < 100; i++) {
    const started = performance.now();
    store.queueCounts(PROJECT);
    store.nextQueued(PROJECT);
    store.recoverable();
    store.lastHandledSeq(PROJECT);
    scanTimes.push(performance.now() - started);
  }
  for (let i = 0; i < appends; i++) {
    const started = performance.now();
    const record = eventRecord(200000 + i, 'queued');
    await store.ingest(record);
    ingestTimes.push(performance.now() - started);
    ingestBytes.push((await stat(store.file)).size);
  }
  global.gc?.();
  const heap = process.memoryUsage();
  const result = {
    n, openMs, stateBytes, appends,
    snapshotBytes: Buffer.byteLength(JSON.stringify(snapshot), 'utf8'),
    snapshot: stats(cloneTimes), serialize: stats(serializeTimes), scans: stats(scanTimes),
    ingest: { ...stats(ingestTimes), totalBytes: ingestBytes.reduce((a, b) => a + b, 0), sizes: ingestBytes },
    memory: { heapUsed: heap.heapUsed, rss: heap.rss, external: heap.external,
    deltaHeap: heap.heapUsed - baselineMemory.heapUsed, deltaRss: heap.rss - baselineMemory.rss },
    counts: { events: Object.keys(store.snapshot().events).length, queue: store.snapshot().queue.length,
      recoverable: store.recoverable().length, pending: store.pendingCount(PROJECT) },
  };
  await rm(dir, { recursive: true, force: true });
  return result;
}


async function measureQueueRead(n) {
  const dir = await makeHistoryDir(n);
  const { store } = await openStore(dir, n);
  await store.ingest(eventRecord(300000, 'queued'));
  const activeStates = ['queued', 'in_flight', 'waiting_user', 'unknown'];
  const oldTimes = [], newTimes = [], oldNextTimes = [], newNextTimes = [];
  let oldItems, newItems, oldNext, newNext, fullBytes = 0, queueBytes = 0;
  for (let i = 0; i < 20; i++) {
    const started = performance.now();
    const snapshot = store.snapshot();
    oldItems = snapshot.queue.filter(item => activeStates.includes(item.state));
    oldTimes.push(performance.now() - started);
    if (i === 0) {
      fullBytes = Buffer.byteLength(JSON.stringify(snapshot), 'utf8');
      queueBytes = Buffer.byteLength(JSON.stringify(snapshot.queue), 'utf8');
    }
  }
  for (let i = 0; i < 20; i++) {
    const started = performance.now();
    newItems = store.queueItems({ projectId: PROJECT, states: activeStates });
    newTimes.push(performance.now() - started);
  }
  for (let i = 0; i < 20; i++) {
    const started = performance.now();
    oldNext = store.snapshot().queue.filter(item => item.state === 'queued').sort((a, b) => a.seq - b.seq)[0] ?? null;
    oldNextTimes.push(performance.now() - started);
  }
  for (let i = 0; i < 20; i++) {
    const started = performance.now();
    newNext = store.nextQueued(PROJECT);
    newNextTimes.push(performance.now() - started);
  }
  assert.deepEqual(JSON.parse(JSON.stringify(newItems)), JSON.parse(JSON.stringify(oldItems)));
  assert.equal(newNext?.eventId, oldNext?.eventId);
  const result = {
    n,
    old: { calls: 20, ...stats(oldTimes), fullSnapshotBytes: fullBytes, queueBytes },
    new: { calls: 20, ...stats(newTimes), bytes: Buffer.byteLength(JSON.stringify(newItems), 'utf8') },
    next: {
      old: { calls: 20, mode: 'connector-style snapshot/filter/sort simulation (not Store.nextQueued itself)',
        ...stats(oldNextTimes), eventId: oldNext?.eventId ?? null },
      new: { calls: 20, mode: 'Store.nextQueued (internal scan + clone)', ...stats(newNextTimes), eventId: newNext?.eventId ?? null },
    },
    equal: true,
    newBytes: Buffer.byteLength(JSON.stringify(newItems), 'utf8'),
    fullCloneReductionPercent: fullBytes ? (1 - (Buffer.byteLength(JSON.stringify(newItems), 'utf8') / fullBytes)) * 100 : null,
    queueCloneReductionPercent: queueBytes ? (1 - (Buffer.byteLength(JSON.stringify(newItems), 'utf8') / queueBytes)) * 100 : null,
  };
  await rm(dir, { recursive: true, force: true });
  return result;
}


async function measureContinuous(n, count) {
  const dir = await makeHistoryDir(n);
  const { store, stateBytes } = await openStore(dir, n);
  const times = [], sizes = [];
  for (let i = 0; i < count; i++) {
    const record = eventRecord(400000 + i, 'queued');
    const started = performance.now();
    await store.ingest(record);
    times.push(performance.now() - started);
    sizes.push((await stat(store.file)).size);
  }
  const result = {
    n, count, writes: count,
    p50: stats(times).p50, p95: stats(times).p95, min: stats(times).min, max: stats(times).max,
    firstMs: times[0], lastMs: times.at(-1),
    stateBytesBefore: stateBytes, stateBytesAfter: sizes.at(-1),
    totalBytes: sizes.reduce((a, b) => a + b, 0),
    averageBytes: sizes.reduce((a, b) => a + b, 0) / sizes.length,
  };
  await rm(dir, { recursive: true, force: true });
  return result;
}


async function measureBatchIngest(n, count) {
  const batchDir = await makeHistoryDir(n);
  const batch = await openStore(batchDir, n);
  const batchRecords = Array.from({ length: count }, (_, index) => eventRecord(500000 + index, 'queued'));
  const batchStart = performance.now();
  const accepted = await batch.store.ingestBatch(batchRecords);
  const batchMs = performance.now() - batchStart;
  const batchBytes = (await stat(batch.store.file)).size;
  const batchQueue = batch.store.snapshot().queue.length;
  await rm(batchDir, { recursive: true, force: true });

  const serialDir = await makeHistoryDir(n);
  const serial = await openStore(serialDir, n);
  const serialTimes = [], serialSizes = [];
  let firstMs = null;
  const serialStart = performance.now();
  for (let index = 0; index < count; index++) {
    const started = performance.now();
    await serial.store.ingest(eventRecord(600000 + index, 'queued'));
    const elapsed = performance.now() - started;
    if (firstMs === null) firstMs = performance.now() - serialStart;
    serialTimes.push(elapsed);
    serialSizes.push((await stat(serial.store.file)).size);
  }
  const serialTotal = performance.now() - serialStart;
  const result = {
    n, count,
    batch: { writes: 1, accepted: accepted.length, firstVisibleMs: batchMs, finalMs: batchMs,
      bytes: batchBytes, queue: batchQueue, p50: batchMs, p95: batchMs },
    serial: { writes: count, firstVisibleMs: firstMs, finalMs: serialTotal,
      bytes: serialSizes.reduce((a, b) => a + b, 0), queue: serial.store.snapshot().queue.length,
      p50: stats(serialTimes).p50, p95: stats(serialTimes).p95 },
  };
  await rm(serialDir, { recursive: true, force: true });
  return result;
}

async function idempotencyAndRecovery() {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-store-idempotency-'));
  const { store } = await openStore(dir, 0);
  const record = eventRecord(1, 'queued');
  const first = await store.ingest(record);
  const sizeAfterFirst = (await stat(store.file)).size;
  const second = await store.ingest(record);
  const sizeAfterSecond = (await stat(store.file)).size;
  await store.updateEvent(record.eventId, { state: 'completed' });
  const terminalSize = (await stat(store.file)).size;
  const reopened = await Store.open(dir);
  const replay = reopened.event(record.eventId);
  // A crash between temp write and rename leaves the prior state.json authoritative.
  await writeFile(`${reopened.file}.tmp`, '{"version":1,"broken":true}\n', { mode: 0o600 });
  const afterStaleTmp = await Store.open(dir);
  const staleIgnored = afterStaleTmp.event(record.eventId)?.state === 'completed';
  const result = {
    firstIngest: first, duplicateIngest: second,
    bytes: { first: sizeAfterFirst, afterDuplicate: sizeAfterSecond, terminal: terminalSize },
    duplicateWroteNothing: sizeAfterFirst === sizeAfterSecond,
    reopenState: replay?.state, staleTmpIgnored: staleIgnored,
    recoverableAfterReopen: reopened.recoverable().length,
  };
  await rm(dir, { recursive: true, force: true });
  return result;
}

global.gc?.();
const baselineMemory = process.memoryUsage();
const started = performance.now();
const result = {
  generatedAt: new Date().toISOString(),
  node: process.version,
  baselineMemory,
  sizes: SIZES,
  append: [],
  atSize: [],
  idempotency: null,
  queueRead: null,
  continuous: null,
  batchIngest: [],
  notes: {
    writeUnit: 'Store.#persist: one JSON.stringify + one writeFile + one rename per mutation',
    retention: 'terminal events and queue entries are retained; terminal payload is nulled; parked instances limited to 8; resetProject removes one project',
    stateLimit: 'no Store-level state size cap; open reads the whole state.json and persist rewrites it',
  },
};

for (const n of [10, 100]) result.append.push(await measureAppendFromEmpty(n));
for (const n of SIZES) result.atSize.push(await measureAtSize(n, n === 10000 ? 20 : n));
result.queueRead = await measureQueueRead(10000);
result.continuous = await measureContinuous(10000, 100);
for (const count of [10, 100]) result.batchIngest.push(await measureBatchIngest(10000, count));
result.idempotency = await idempotencyAndRecovery();
result.totalMs = performance.now() - started;

const text = JSON.stringify(result, (key, value) => typeof value === 'number' ? round(value) : value, 2);
if (outFile) await writeFile(outFile, `${text}\n`, 'utf8');
console.log(text);
