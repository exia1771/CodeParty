import { createHash } from 'node:crypto';
import { msg } from '../../common/locale.mjs';

const fault = () => Object.assign(new Error('QUOTA_UNAVAILABLE'), { code: 'unavailable' });
const plans = new Set(['free', 'go', 'plus', 'pro', 'prolite', 'promax', 'team', 'self_serve_business_prolite',
  'self_serve_business_usage_based', 'business', 'ent26', 'enterprise_cbp_automation', 'enterprise_cbp_usage_based',
  'enterprise', 'edu', 'edu_plus', 'edu_pro', 'sci', 'sci_plus']);
const timestamp = value => {
  if (!Number.isSafeInteger(value) || value < 0 || value > 253402300799) return null;
  return new Date(value * 1000).toISOString();
};
const decimal = value => typeof value === 'string' && /^-?\d{1,18}(?:\.\d{1,12})?$/.test(value) ? value : null;

// Codex 0.167.0-alpha.3.2 stable generated GetAccountRateLimitsResponse schema.
// No account identifiers, bucket identifiers/names, upsells or raw errors leave this mapper.
export function codexQuotaSnapshot(response, now = new Date().toISOString()) {
  if (!response?.rateLimits || typeof response.rateLimits !== 'object') throw fault();
  const byId = response.rateLimitsByLimitId;
  const buckets = byId && typeof byId === 'object' && !Array.isArray(byId) && Object.keys(byId).length
    ? Object.entries(byId).sort(([a], [b]) => a === b ? 0 : a === 'codex' ? -1 : b === 'codex' ? 1 : a < b ? -1 : 1)
    : [['codex', response.rateLimits]];
  const meters = [];
  for (const [key, bucket] of buckets) {
    if (!bucket || typeof bucket !== 'object') throw fault();
    const prefix = key === 'codex' ? 'codex' : `bucket_${createHash('sha256').update(key).digest('hex').slice(0, 20)}`;
    const subject = buckets.length > 1 && key !== 'codex' ? String(meters.length + 1) : null;
    const extra = subject ? ` · ${subject}` : '';
    for (const slot of ['primary', 'secondary']) {
      const window = bucket[slot];
      if (window == null) continue;
      if (!Number.isFinite(window.usedPercent) || window.usedPercent < 0 || window.usedPercent > 100) throw fault();
      const seconds = Number.isSafeInteger(window.windowDurationMins) && window.windowDurationMins > 0
        && window.windowDurationMins <= 527040 ? window.windowDurationMins * 60 : null;
      const resets = timestamp(window.resetsAt);
      const label = seconds === 18000 ? msg('5 小时', '5h')
        : seconds === 604800 ? msg('本周', 'Weekly')
        : slot === 'primary' ? msg('主要额度', 'Primary quota')
        : msg('次要额度', 'Secondary quota');
      const labelKey = seconds === 18000 ? 'five_hours'
        : seconds === 604800 ? 'weekly'
        : slot === 'primary' ? 'primary_quota'
        : 'secondary_quota';
      meters.push({ id: `${prefix}_${slot}`, label: label + extra,
        label_key: labelKey, ...(subject ? { label_subject: subject } : {}),
        kind: seconds !== null && seconds >= 86400 ? 'period' : 'window', unit: 'percent',
        remaining: (100 - window.usedPercent).toFixed(12).replace(/\.?0+$/, '') || '0', quality: 'reported',
        ...(seconds !== null ? { window_seconds: seconds } : {}), ...(resets ? { resets_at: resets } : {}) });
    }
    const credits = bucket.credits;
    if (credits && credits.unlimited === false) {
      const balance = decimal(credits.balance);
      // `hasCredits=false` does not prove a zero balance; unknown stays unknown.
      meters.push({ id: `${prefix}_credits`, label: msg('积分', 'Credits') + extra,
        label_key: 'credits', ...(subject ? { label_subject: subject } : {}),
        kind: 'credits', unit: 'credits',
        unit_label: msg('积分', 'credits'), remaining: balance, quality: 'reported' });
    }
  }
  // The Hub limit is 16. Keep the native order deterministically, without fabricating totals.
  const plan = response.rateLimits.planType;
  return { observed_at: now, stale_after_seconds: 900, meters: meters.slice(0, 16),
    ...(plans.has(plan) && plan.length <= 32 ? { plan } : {}) };
}
