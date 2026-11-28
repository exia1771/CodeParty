import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { claudeQuotaSnapshot } from '../src/quotas.mjs';
import { msg, runWithLang } from '../../common/locale.mjs';
import { normalizeQuotaSnapshot } from '../../common/quota-sync.mjs';
import { fakeSdk } from './fake-sdk.mjs';

const NOW = '2026-11-07T15:23:04.000Z';
// The shape a Claude Max sign-in returned on 2026-11-07 (values changed; unrelated buckets kept as null).
const MAX = {
  session: { total_cost_usd: 0 }, subscription_type: 'max', rate_limits_available: true,
  rate_limits: {
    five_hour: { utilization: 10, resets_at: '2026-11-07T19:10:00.203701+00:00', limit_dollars: null },
    seven_day: { utilization: 77.5, resets_at: '2026-11-10T03:00:00.203729+00:00' },
    seven_day_opus: null, seven_day_sonnet: { utilization: null, resets_at: null }, seven_day_oauth_apps: { utilization: 3, resets_at: null },
    tangelo: { utilization: 50 }, extra_usage: { is_enabled: true, monthly_limit: 5000, used_credits: 100, utilization: 2, currency: 'USD' },
    model_scoped: [{ display_name: 'Fable', utilization: 0, resets_at: '2026-11-10T03:00:00+00:00' }, { display_name: '<script>', utilization: 1, resets_at: null }],
  },
  behaviors: null,
};

test('Claude limits map to percent meters; unknown stays unknown, spend and undocumented buckets never leave', () => {
  const snapshot = claudeQuotaSnapshot(MAX, NOW);
  assert.deepEqual(snapshot, { observed_at: NOW, stale_after_seconds: 900, plan: 'max', meters: [
    { id: 'claude_five_hour', label: msg('5 小时', '5h'), label_key: 'five_hours', kind: 'window', window_seconds: 18000, unit: 'percent', quality: 'reported', remaining: '90', resets_at: '2026-11-07T19:10:00.203Z' },
    { id: 'claude_seven_day', label: msg('本周', 'Weekly'), label_key: 'weekly', kind: 'period', window_seconds: 604800, unit: 'percent', quality: 'reported', remaining: '22.5', resets_at: '2026-11-10T03:00:00.203Z' },
    { id: 'claude_seven_day_sonnet', label: msg('本周 · Sonnet', 'Weekly · Sonnet'), label_key: 'weekly', label_subject: 'Sonnet', kind: 'period', window_seconds: 604800, unit: 'percent', quality: 'reported' },
    { id: snapshot.meters[3].id, label: msg('本周 · Fable', 'Weekly · Fable'), label_key: 'weekly', label_subject: 'Fable', kind: 'period', window_seconds: 604800, unit: 'percent', quality: 'reported', remaining: '100', resets_at: '2026-11-10T03:00:00.000Z' },
  ] });
  assert.deepEqual(runWithLang('en', () => claudeQuotaSnapshot(MAX, NOW)).meters.map(m => m.label), ['5h', 'Weekly', 'Weekly · Sonnet', 'Weekly · Fable']);
  assert.match(snapshot.meters[3].id, /^claude_model_[0-9a-f]{16}$/);
  assert.deepEqual(normalizeQuotaSnapshot(snapshot), snapshot, 'the shared Hub validator accepts it unchanged');
  assert.equal(claudeQuotaSnapshot({ ...MAX, rate_limits_available: false, rate_limits: null }), null, 'API key sign-ins have no limits');
  assert.throws(() => claudeQuotaSnapshot({ ...MAX, rate_limits: { five_hour: { utilization: 140 } } }), { code: 'unavailable' });
  assert.throws(() => claudeQuotaSnapshot(null), { code: 'unavailable' });
});

async function runtimeWith(sdkOptions) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'claude-quota-'));
  const sdk = fakeSdk(sdkOptions);
  const runtime = new NativeRuntime({ home: path.join(root, 'home'), workspace: path.join(root, 'ws'), token: 'hub-secret-token',
    hubUrl: 'http://127.0.0.1:5617/', log: () => {}, sdk });
  await runtime.start();
  return { runtime, sdk };
}

test('readQuotaSnapshot uses an open session, else a closed probe; no method or no limits clears, failures carry a code', async () => {
  const idle = await runtimeWith({ usage: MAX });
  assert.equal((await idle.runtime.readQuotaSnapshot()).meters[0].id, 'claude_five_hour');
  const probe = idle.sdk.queries[1];
  assert.equal(probe.options.persistSession, false);
  assert.equal(probe.closed, true, 'the probe process is closed');

  const open = await runtimeWith({ usage: MAX });
  await open.runtime.open();
  assert.equal(open.sdk.queries.length, 2);
  await open.runtime.readQuotaSnapshot();
  assert.equal(open.sdk.queries.length, 2, 'the open session answers; no extra process');

  assert.equal(await (await runtimeWith({})).runtime.readQuotaSnapshot(), null, 'an SDK without the experimental request has no source');
  assert.equal(await (await runtimeWith({ usage: { ...MAX, rate_limits_available: false } })).runtime.readQuotaSnapshot(), null);
  await assert.rejects((await runtimeWith({ usage: () => { throw new Error('control request failed'); } })).runtime.readQuotaSnapshot(),
    { message: 'QUOTA_REFRESH_FAILED', code: 'unavailable' });
});

test('a rate limit event asks the connector to re-read the snapshot', async () => {
  const { runtime, sdk } = await runtimeWith({ usage: MAX });
  await runtime.open();
  let changed = 0;
  runtime.on('quota-changed', () => { changed += 1; });
  sdk.queries[1].emit({ type: 'rate_limit_event', rate_limit_info: { status: 'allowed_warning', rateLimitType: 'five_hour' }, uuid: 'r', session_id: 's' });
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(changed, 1);
});
