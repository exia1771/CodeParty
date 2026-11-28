import { test } from 'node:test';
import assert from 'node:assert/strict';
import { QuotaSync, normalizeQuotaSnapshot } from '../quota-sync.mjs';

const connector = '00000000-0000-4000-8000-000000000001';
const instance = '00000000-0000-4000-8000-000000000002';
function setup() {
  let now = Date.parse('2026-11-07T08:00:00Z');
  const sync = new QuotaSync({ now: () => now });
  sync.configure(true, 'hub-a', instance);
  const posts = [];
  const snapshot = () => ({ observed_at: new Date(now).toISOString(), stale_after_seconds: 120,
    meters: [{ id: 'five_hour', label: '5 小时', kind: 'window', unit: 'percent', remaining: '37',
      window_seconds: 18000, quality: 'reported' }] });
  const options = { renew: async () => true, refresh: async () => snapshot(), hub: { post: async (url, body) => {
    assert.equal(url, '/api/v1/receiver-quotas/sync');
    posts.push(structuredClone(body));
    return { connector_id: connector, accepted_observed_at: body.snapshot?.observed_at ?? null };
  } } };
  return { sync, posts, options, snapshot, advance: ms => { now += ms; } };
}

test('quota sync needs its own gate and live lease, including without routes', async () => {
  const f = setup();
  f.sync.configure(false, 'hub-a', instance);
  await f.sync.sync({ ...f.options, renew: () => assert.fail('disabled gate') });
  assert.equal(f.posts.length, 0);
  f.sync.configure(true, 'hub-a', instance);
  await assert.rejects(f.sync.sync({ ...f.options, renew: async () => false }), { code: 'QUOTA_SYNC_UNAVAILABLE' });
  assert.equal(f.posts.length, 0);
  f.advance(30_000);
  assert.equal(await f.sync.sync(f.options), true);
  assert.equal(f.posts[0].receiver_instance_id, instance);
});

test('turn changes are throttled, unchanged values skipped, idle refresh renews observation', async () => {
  const f = setup();
  await f.sync.sync(f.options);
  f.sync.changed();
  f.advance(29_999);
  assert.equal(await f.sync.sync(f.options), false);
  f.advance(1);
  assert.equal(await f.sync.sync(f.options), false);
  assert.equal(f.posts.length, 1);
  f.advance(60_000);
  await f.sync.sync(f.options);
  assert.equal(f.posts.length, 2);
  assert.notEqual(f.posts[0].snapshot.observed_at, f.posts[1].snapshot.observed_at);
  f.advance(30_000); f.sync.changed();
  await f.sync.sync({ ...f.options, refresh: async () => ({ ...f.snapshot(), meters: [] }) });
  assert.deepEqual(f.posts.at(-1).snapshot.meters, []); // Whole snapshot replaces, no stale meters merged.
});

test('refresh failure retains last observed values and only a safe error; logout clears', async () => {
  const f = setup();
  await f.sync.sync(f.options);
  const previous = structuredClone(f.posts[0].snapshot);
  f.advance(60_000);
  await f.sync.sync({ ...f.options, refresh: async () => { throw Object.assign(new Error('private-native-details'), { status: 429 }); } });
  const failed = f.posts.at(-1).snapshot;
  assert.deepEqual(failed.meters, previous.meters);
  assert.equal(failed.observed_at, previous.observed_at);
  assert.equal(failed.error.code, 'rate_limited');
  assert.equal(JSON.stringify(failed).includes('private-native-details'), false);
  f.advance(30_000); f.sync.changed();
  await f.sync.sync({ ...f.options, refresh: async () => null });
  assert.equal(f.posts.at(-1).snapshot, null);
  f.advance(60_000); f.sync.changed();
  await f.sync.sync({ ...f.options, refresh: async () => { throw { code: 'unsupported' }; } });
  assert.deepEqual(f.posts.at(-1).snapshot.meters, []);
  assert.equal(f.posts.at(-1).snapshot.error.code, 'unsupported');
});

test('frequent unchanged turn polls still publish fresh observation watermarks periodically', async () => {
  const f = setup();
  await f.sync.sync(f.options);
  for (let i = 0; i < 4; i++) {
    f.advance(30_000); f.sync.changed();
    await f.sync.sync(f.options);
  }
  assert.equal(f.posts.length, 3); // startup, 60 seconds, 120 seconds
});

test('a gate toggle fences requests but preserves the same account snapshot for failed refresh', async () => {
  const f = setup();
  await f.sync.sync(f.options);
  const previous = structuredClone(f.posts[0].snapshot);
  f.sync.configure(false, 'hub-a', instance);
  f.sync.configure(true, 'hub-a', instance);
  f.advance(30_000);
  await f.sync.sync({ ...f.options, refresh: async () => { throw { code: 'unavailable' }; } });
  assert.equal(f.posts[1].snapshot.observed_at, previous.observed_at);
  assert.deepEqual(f.posts[1].snapshot.meters, previous.meters);
  assert.equal(f.posts[1].snapshot.error.code, 'unavailable');
});

test('HTTP failure is retried after 30 seconds and cannot acknowledge pending state', async () => {
  const f = setup();
  await assert.rejects(f.sync.sync({ ...f.options, hub: { post: async () => { throw { status: 503 }; } } }));
  assert.equal(f.sync.acknowledged, undefined);
  assert.equal(await f.sync.sync(f.options), false);
  f.advance(30_000);
  assert.equal(await f.sync.sync(f.options), true);
  assert.equal(f.posts.length, 1);
});

test('in-flight Hub switch fences cache and acknowledgement; concurrent dirty signal is retained', async () => {
  const f = setup();
  let release, entered;
  const ready = new Promise(resolve => { entered = resolve; });
  const pending = f.sync.sync({ ...f.options, refresh: async () => { entered(); await new Promise(resolve => { release = resolve; }); return f.snapshot(); } });
  await ready;
  f.sync.configure(true, 'hub-b', instance);
  release();
  await assert.rejects(pending, { code: 'QUOTA_SYNC_UNAVAILABLE' });
  assert.equal(f.sync.snapshot, null);
  assert.equal(f.posts.length, 0);
  f.advance(30_000);
  const post = f.options.hub.post;
  f.options.hub.post = async (...args) => { f.sync.changed(); return post(...args); };
  await f.sync.sync(f.options);
  assert.equal(f.sync.dirty, true);
});

test('invalid acknowledgements never discard unsent snapshot', async () => {
  for (const result of [{ connector_id: connector }, { connector_id: 'bad', accepted_observed_at: null },
    { connector_id: connector, accepted_observed_at: '2026-01-01T00:00:00Z' }]) {
    const f = setup();
    await assert.rejects(f.sync.sync({ ...f.options, hub: { post: async () => result } }));
    assert.equal(f.sync.dirty, true);
    assert.equal(f.sync.acknowledged, undefined);
  }
});

test('snapshot rules reject invalid ranges and extra account/error data, preserving unknown vs zero', () => {
  const f = setup(), now = Date.parse('2026-11-07T08:00:00Z');
  for (const mutate of [s => { s.email = 'private'; }, s => { s.meters[0].remaining = '101'; },
    s => { s.meters[0].limit = '100'; }, s => { s.meters[0].remaining = '1e2'; },
    s => { s.meters[0].currency = 'USD'; }, s => { s.meters.push(s.meters[0]); },
    s => { s.meters[0].quality = 'unknown'; }, s => { s.meters[0].unit = 'tokens'; s.meters[0].limit = '-0'; },
    s => { s.error = { code: 'unavailable', at: s.observed_at, message: 'private' }; },
    s => { s.observed_at = '2026-11-07T08:06:00Z'; }]) {
    const s = f.snapshot(); mutate(s);
    assert.throws(() => normalizeQuotaSnapshot(s, now), { code: 'QUOTA_SYNC_UNAVAILABLE' });
  }
  const s = f.snapshot(); s.meters[0].remaining = null;
  assert.equal(normalizeQuotaSnapshot(s, now).meters[0].remaining, null);
  s.meters[0].remaining = '0';
  assert.equal(normalizeQuotaSnapshot(s, now).meters[0].remaining, '0');
});

test('quota sync strips label_key and label_subject unless receiver_display_metadata is enabled', async () => {
  const f = setup();
  const snapshotWithMeta = () => ({
    ...f.snapshot(),
    meters: [{
      id: 'weekly_opus', label: '本周 · Opus', label_key: 'weekly', label_subject: 'Opus',
      kind: 'period', unit: 'percent', remaining: '75', window_seconds: 604800, quality: 'reported',
    }],
  });
  await f.sync.sync({ ...f.options, refresh: async () => snapshotWithMeta() });
  assert.equal('label_key' in f.posts[0].snapshot.meters[0], false);
  assert.equal('label_subject' in f.posts[0].snapshot.meters[0], false);

  f.sync.configure(true, 'hub-a', instance, { displayMetadata: true });
  assert.equal(f.sync.dirty, true);
  f.advance(30_000);
  await f.sync.sync({ ...f.options, refresh: async () => snapshotWithMeta() });
  assert.equal(f.posts[1].snapshot.meters[0].label_key, 'weekly');
  assert.equal(f.posts[1].snapshot.meters[0].label_subject, 'Opus');
});
