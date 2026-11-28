// Claude subscription limits -> the Hub quota snapshot (Hub docs/contracts/receiver-quotas.md).
// Source: the Agent SDK's experimental usage request (0.3.319, get_usage), shape checked against a
// Claude Max sign-in on 2026-11-07: utilization is a 0-100 percentage, resets_at an ISO timestamp.
// No account identifiers, spend, credits or undocumented buckets leave this mapper.
import { createHash } from 'node:crypto';
import { msg } from '../../common/locale.mjs';

const fault = () => Object.assign(new Error('QUOTA_UNAVAILABLE'), { code: 'unavailable' });
const PLANS = new Set(['free', 'pro', 'max', 'team', 'enterprise']);
// Documented windows only, in display order: [field, id, label, kind, window seconds, label_key, label_subject].
const WINDOWS = [
  ['five_hour', 'claude_five_hour', () => msg('5 小时', '5h'), 'window', 18000, 'five_hours', null],
  ['seven_day', 'claude_seven_day', () => msg('本周', 'Weekly'), 'period', 604800, 'weekly', null],
  ['seven_day_opus', 'claude_seven_day_opus', () => msg('本周 · Opus', 'Weekly · Opus'), 'period', 604800, 'weekly', 'Opus'],
  ['seven_day_sonnet', 'claude_seven_day_sonnet', () => msg('本周 · Sonnet', 'Weekly · Sonnet'), 'period', 604800, 'weekly', 'Sonnet'],
];
const MODEL_NAME = /^[A-Za-z0-9][A-Za-z0-9 .+-]{0,15}$/;

function timestamp(value) {
  if (typeof value !== 'string' || value.length > 64) return null;
  const at = Date.parse(value);
  return Number.isFinite(at) ? new Date(at).toISOString() : null;
}

/** One window: unknown utilization stays unknown (never 0); out-of-range values reject the snapshot. */
function meter(window, fields) {
  if (window === undefined || window === null) return null;
  if (typeof window !== 'object') throw fault();
  const used = window.utilization;
  if (used !== null && used !== undefined && (!Number.isFinite(used) || used < 0 || used > 100)) throw fault();
  const resets = timestamp(window.resets_at);
  return { ...fields, unit: 'percent', quality: 'reported',
    ...(Number.isFinite(used) ? { remaining: (100 - used).toFixed(12).replace(/\.?0+$/, '') || '0' } : {}),
    ...(resets ? { resets_at: resets } : {}) };
}

/** null: this sign-in has no subscription limits (API key, Bedrock, Vertex) — the Hub clears its snapshot. */
export function claudeQuotaSnapshot(response, now = new Date().toISOString()) {
  if (!response || typeof response !== 'object') throw fault();
  if (response.rate_limits_available !== true) return null;
  const limits = response.rate_limits;
  if (!limits || typeof limits !== 'object') throw fault();
  const meters = [];
  for (const [field, id, label, kind, seconds, labelKey, labelSubject] of WINDOWS) {
    const value = meter(limits[field], { id, label: label(), label_key: labelKey,
      ...(labelSubject ? { label_subject: labelSubject } : {}), kind, window_seconds: seconds });
    if (value) meters.push(value);
  }
  for (const entry of Array.isArray(limits.model_scoped) ? limits.model_scoped : []) {
    const name = typeof entry?.display_name === 'string' ? entry.display_name.trim() : '';
    if (!MODEL_NAME.test(name)) continue;
    const id = `claude_model_${createHash('sha256').update(name).digest('hex').slice(0, 16)}`;
    if (meters.some(item => item.id === id)) continue;
    const value = meter(entry, { id, label: msg(`本周 · ${name}`, `Weekly · ${name}`).slice(0, 24),
      label_key: 'weekly', label_subject: name, kind: 'period', window_seconds: 604800 });
    if (value) meters.push(value);
  }
  const plan = response.subscription_type;
  return { observed_at: now, stale_after_seconds: 900, meters: meters.slice(0, 16),
    ...(PLANS.has(plan) ? { plan } : {}) };
}
