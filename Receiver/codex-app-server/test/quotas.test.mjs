import test from 'node:test';
import assert from 'node:assert/strict';
import { msg, runWithLang } from '../../common/locale.mjs';
import { codexQuotaSnapshot } from '../src/quotas.mjs';

test('Codex quota windows and credits keep units, reset times, quality and unknown values', () => {
  const snapshot = codexQuotaSnapshot({ accountId: 'PRIVATE', rateLimits: { planType: 'pro',
    primary: { usedPercent: 63, windowDurationMins: 300, resetsAt: 2000000000 },
    secondary: { usedPercent: 18, windowDurationMins: 10080 },
    credits: { unlimited: false, hasCredits: false, balance: null } } }, '2026-11-07T00:00:00Z');
  assert.deepEqual(snapshot, { observed_at: '2026-11-07T00:00:00Z', stale_after_seconds: 900, plan: 'pro', meters: [
    { id: 'codex_primary', label: msg('5 小时', '5h'), label_key: 'five_hours', kind: 'window', unit: 'percent', remaining: '37', quality: 'reported',
      window_seconds: 18000, resets_at: '2033-05-18T03:33:20.000Z' },
    { id: 'codex_secondary', label: msg('本周', 'Weekly'), label_key: 'weekly', kind: 'period', unit: 'percent', remaining: '82', quality: 'reported', window_seconds: 604800 },
    { id: 'codex_credits', label: msg('积分', 'Credits'), label_key: 'credits', kind: 'credits', unit: 'credits', unit_label: msg('积分', 'credits'), remaining: null, quality: 'reported' },
  ] });
  assert.ok(!JSON.stringify(snapshot).includes('PRIVATE'));

  const enSnapshot = runWithLang('en', () => codexQuotaSnapshot({ accountId: 'PRIVATE', rateLimits: { planType: 'pro',
    primary: { usedPercent: 63, windowDurationMins: 300 },
    secondary: { usedPercent: 18, windowDurationMins: 10080 },
    credits: { unlimited: false, hasCredits: false, balance: null } } }, '2026-11-07T00:00:00Z'));
  assert.deepEqual(enSnapshot.meters.map(m => m.label), ['5h', 'Weekly', 'Credits']);
});

test('multi-bucket snapshots replace legacy bucket without exposing native bucket names or identities', () => {
  const response = { rateLimits: { primary: { usedPercent: 99 } }, rateLimitsByLimitId: {
    'PRIVATE-account-key': { limitName: 'PRIVATE display', primary: { usedPercent: 25 }, credits: { unlimited: true } },
    codex: { secondary: { usedPercent: 0, windowDurationMins: 10080 } },
  } };
  const result = codexQuotaSnapshot(response);
  assert.equal(result.meters.length, 2);
  assert.equal(result.meters[0].remaining, '100');
  assert.equal(result.meters[1].remaining, '75');
  assert.ok(!JSON.stringify(result).includes('PRIVATE'));
  assert.equal(codexQuotaSnapshot(response).meters[1].id, result.meters[1].id);
  assert.throws(() => codexQuotaSnapshot({ rateLimits: { primary: { usedPercent: NaN } } }), { code: 'unavailable' });
  assert.throws(() => codexQuotaSnapshot({}), { code: 'unavailable' });
  assert.equal(codexQuotaSnapshot({ rateLimits: { primary: { usedPercent: 90.1 } } }).meters[0].remaining, '9.9');
});

test('credits remain decimal strings, unsupported plans and unknown limits are not invented', () => {
  const result = codexQuotaSnapshot({ rateLimits: { planType: 'PRIVATE plan',
    credits: { unlimited: false, hasCredits: true, balance: '123456789123456789.123456789123' } } });
  assert.equal(result.meters[0].remaining, '123456789123456789.123456789123');
  assert.equal(result.plan, undefined);
  assert.equal(result.meters[0].limit, undefined);
});
