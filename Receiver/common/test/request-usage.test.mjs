import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { RequestUsageLedger, RequestUsageSync, normalizeRequest, requestUsageId, requestUsageKey } from '../request-usage.mjs';

const sessionKey = 'a'.repeat(64);
const entryId = 'b'.repeat(64);
const connectorId = '00000000-0000-4000-8000-000000000001';
const observed = '2026-12-10T12:00:00.000Z';
const request = (over = {}) => ({ nativeRequestId: 'msg_synthetic_1', source: 'claude.sdk.assistant_message',
  model: { model_id: 'claude-synthetic' }, status: 'succeeded',
  counters: { input: 100, output: 20, cached: 30, written: 5 }, occurredAt: '2026-12-10T11:59:58.000Z', ...over });

test('request identity is namespaced, stable and matches the Hub hashing rule', () => {
  const key = requestUsageKey('claude.sdk.assistant_message', 'msg_synthetic_1');
  assert.match(key, /^[a-f0-9]{64}$/);
  assert.equal(key, requestUsageKey('claude.sdk.assistant_message', 'msg_synthetic_1'));
  assert.notEqual(key, requestUsageKey('other.harness', 'msg_synthetic_1'));
  assert.equal(requestUsageId(sessionKey, key),
    createHash('sha256').update(`${sessionKey}:${key}`).digest('hex'));
});

test('normalizing missing request counters keeps unknown instead of zero', () => {
  const row = normalizeRequest({ entryId, requestKey: requestUsageKey('claude.sdk.assistant_message', 'msg_missing'),
    source: 'claude.sdk.assistant_message', model: null, status: 'succeeded',
    counters: { input: null, output: 7, cached: null, written: null, reasoning: null },
    occurredAt: null, observedAt: observed });
  assert.equal(row.usage.input_tokens.value, null);
  assert.equal(row.usage.input_tokens.quality, 'unknown');
  assert.equal(row.usage.output_tokens.value, 7);
  assert.equal(row.usage.cached_input_tokens.value, null);
  assert.equal(row.usage.cache_write_input_tokens.value, null);
});

test('request rows wait for the parent turn ACK and only a changed snapshot bumps revision', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'request-usage-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const ledger = await RequestUsageLedger.open(dir);
  const base = { hubInstanceId: 'hub', connectorId, entryId, sessionKey };
  await ledger.recordTurnRequests({ ...base, requests: [request()], observedAt: observed });
  assert.equal((await ledger.pending({ hubInstanceId: 'hub', connectorId,
    parentAcknowledged: async () => false })).length, 0, 'a request cannot precede its parent ACK');
  const first = await ledger.pending({ hubInstanceId: 'hub', connectorId, parentAcknowledged: async () => true });
  assert.equal(first.length, 1);
  assert.equal(first[0].revision, 1);
  assert.equal(first[0].observed_at, observed);
  assert.equal(first[0].usage.coverage, 'self');
  assert.equal(first[0].usage.input_tokens.value, 100);
  assert.equal(first[0].usage.cached_input_tokens.value, 30);
  assert.equal(first[0].usage.cache_write_input_tokens.value, 5);
  assert.equal(first[0].usage.reasoning_output_tokens.value, null);
  assert.equal(first[0].duration_ms, null);
  assert.equal(first[0].ttft_ms, null);
  assert.equal(first[0].http_status, null);
  assert.equal(first[0].cost, null);
  assert.equal(first[0].started_at, null);
  assert.equal(first[0].occurred_at, '2026-12-10T11:59:58.000Z');

  // A replay with a later local clock must not move the request date.
  await ledger.recordTurnRequests({ ...base, observedAt: '2026-12-10T12:00:04.000Z',
    requests: [request({ occurredAt: '2026-12-10T12:00:04.000Z' })] });
  const replay = await ledger.pending({ hubInstanceId: 'hub', connectorId, parentAcknowledged: async () => true });
  assert.equal(replay[0].occurred_at, '2026-12-10T11:59:58.000Z');
  assert.equal(replay[0].revision, 1);

  // A repeated identical observation is a resend, not a new revision.
  await ledger.recordTurnRequests({ ...base, requests: [request()], observedAt: '2026-12-10T12:00:05.000Z' });
  const same = await ledger.pending({ hubInstanceId: 'hub', connectorId, parentAcknowledged: async () => true });
  assert.equal(same[0].revision, 1);
  assert.equal(same[0].observed_at, observed);

  // Real updated counters are a new full snapshot.
  await ledger.recordTurnRequests({ ...base, observedAt: '2026-12-10T12:00:06.000Z',
    requests: [request({ counters: { input: 100, output: 24, cached: 30, written: 5 } })] });
  const updated = await ledger.pending({ hubInstanceId: 'hub', connectorId, parentAcknowledged: async () => true });
  assert.equal(updated[0].revision, 2);
  assert.equal(updated[0].usage.output_tokens.value, 24);

  // An old revision ACK cannot drop the newer local snapshot.
  await ledger.acknowledge([{ request_id: updated[0].request_id, revision: 1 }]);
  assert.equal((await ledger.pending({ hubInstanceId: 'hub', connectorId,
    parentAcknowledged: async () => true })).length, 1);
  await ledger.acknowledge([{ request_id: updated[0].request_id, revision: 2 }]);
  assert.equal((await ledger.pending({ hubInstanceId: 'hub', connectorId,
    parentAcknowledged: async () => true })).length, 0);

  // A late duplicate after the ACK stays silent; a real late change is revision 3,
  // never a fresh revision-1 row that would collide with the delivered snapshot.
  await ledger.recordTurnRequests({ ...base, observedAt: '2026-12-10T12:00:07.000Z',
    requests: [request({ counters: { input: 100, output: 24, cached: 30, written: 5 } })] });
  assert.equal((await ledger.pending({ hubInstanceId: 'hub', connectorId,
    parentAcknowledged: async () => true })).length, 0);
  await ledger.recordTurnRequests({ ...base, observedAt: '2026-12-10T12:00:08.000Z',
    requests: [request({ counters: { input: 100, output: 31, cached: 30, written: 5 } })] });
  const late = await ledger.pending({ hubInstanceId: 'hub', connectorId, parentAcknowledged: async () => true });
  assert.equal(late[0].revision, 3);
  assert.equal(late[0].usage.output_tokens.value, 31);
  assert.equal(late[0].occurred_at, '2026-12-10T11:59:58.000Z', 'a late counter revision keeps the first stop time');
  await ledger.acknowledge([{ request_id: late[0].request_id, revision: 3 }]);
});

test('an ACKed request keeps its first stop time across ledger reopen and UTC-day replay', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'request-replay-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const first = await RequestUsageLedger.open(dir);
  const original = request({ occurredAt: '2026-12-10T23:59:58.000Z' });
  await first.recordTurnRequests({ hubInstanceId: 'hub', connectorId, entryId, sessionKey,
    requests: [original], observedAt: '2026-12-10T23:59:59.000Z' });
  const [row] = await first.pending({ hubInstanceId: 'hub', connectorId, parentAcknowledged: async () => true });
  assert.equal(row.occurred_at, '2026-12-10T23:59:58.000Z');
  await first.acknowledge([{ request_id: row.request_id, revision: row.revision }]);

  // A restarted process sees only the tombstone; a next-day replay must stay silent.
  const second = await RequestUsageLedger.open(dir);
  await second.recordTurnRequests({ hubInstanceId: 'hub', connectorId, entryId, sessionKey,
    requests: [request({ occurredAt: '2026-12-11T00:00:04.000Z' })], observedAt: '2026-12-11T00:00:05.000Z' });
  assert.equal((await second.pending({ hubInstanceId: 'hub', connectorId,
    parentAcknowledged: async () => true })).length, 0);

  // A real counter change is a newer revision, but the first date stays frozen.
  await second.recordTurnRequests({ hubInstanceId: 'hub', connectorId, entryId, sessionKey,
    requests: [request({ counters: { input: 100, output: 24, cached: 30, written: 5 },
      occurredAt: '2026-12-11T00:00:06.000Z' })], observedAt: '2026-12-11T00:00:07.000Z' });
  const [again] = await second.pending({ hubInstanceId: 'hub', connectorId, parentAcknowledged: async () => true });
  assert.equal(again.revision, 2);
  assert.equal(again.occurred_at, '2026-12-10T23:59:58.000Z');
});

test('sync posts safe request rows only and removes acknowledged revisions', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'request-sync-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const ledger = await RequestUsageLedger.open(dir);
  await ledger.recordTurnRequests({ hubInstanceId: 'hub', connectorId, entryId, sessionKey,
    requests: [request()], observedAt: observed });
  const posted = [];
  const hub = { post: async (url, body) => {
    posted.push({ url, body });
    return { connector_id: connectorId, accepted: body.entries.map(item => ({ request_id: item.request_id, revision: item.revision })) };
  } };
  const sync = new RequestUsageSync(ledger, { retryBaseMs: 1 });
  sync.configure(true, 'hub', '00000000-0000-4000-8000-000000000002');
  const result = await sync.sync({ hub, connectorId, parentAcknowledged: async () => true });
  assert.deepEqual(result, { sent: 1, accepted: 1 });
  assert.equal(posted[0].url, '/api/v1/receiver-request-usage/sync');
  const entry = posted[0].body.entries[0];
  assert.equal(entry.entry_id, entryId);
  assert.equal(entry.request_key, requestUsageKey('claude.sdk.assistant_message', 'msg_synthetic_1'));
  assert.equal(entry.revision, 1);
  assert.equal(entry.source, 'claude.sdk.assistant_message');
  assert.equal(entry.status, 'succeeded');
  assert.equal(entry.model.model_id, 'claude-synthetic');
  assert.equal(entry.usage.coverage, 'self');
  assert.equal(entry.duration_ms, null);
  assert.equal(entry.ttft_ms, null);
  assert.equal(entry.http_status, null);
  assert.equal(entry.cost, null);
  assert.equal(JSON.stringify(entry).includes('msg_synthetic_1'), false, 'native request ids stay local');
  assert.equal((await ledger.pending({ hubInstanceId: 'hub', connectorId,
    parentAcknowledged: async () => true })).length, 0);
});
