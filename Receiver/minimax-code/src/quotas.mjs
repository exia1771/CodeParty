// MiniMax wallet and coding plan meters. Only the meters cross to the Hub.
import { readFile, realpath } from 'node:fs/promises';
import path from 'node:path';
import { msg } from '../../common/locale.mjs';

const REGIONS = Object.freeze({
  cn: { origin: 'https://api.minimaxi.com', currency: 'CNY' },
  en: { origin: 'https://api.minimax.io', currency: 'USD' },
});
const fault = code => Object.assign(new Error('MINIMAX_QUOTA_' + code.toUpperCase()), { code });

export function officialProviderRegion(configYaml) {
  // mcode writes the official provider URL within provider.minimax.options.
  // Ignore unrelated custom-provider URLs, including private/relay hosts.
  const provider = /^provider:[ \t]*\r?\n((?:[ \t]+[^\n]*\n?)*)/m.exec(configYaml)?.[1];
  const minimax = /^  minimax:[ \t]*\r?\n((?:[ \t]{4,}[^\n]*\n?)*)/m.exec(provider ?? '')?.[1];
  const options = /^    options:[ \t]*\r?\n((?:[ \t]{6,}[^\n]*\n?)*)/m.exec(minimax ?? '')?.[1];
  const raw = /^      baseURL:[ \t]*([^\r\n#]+)/m.exec(options ?? '')?.[1]?.trim().replace(/^['"]|['"]$/g, '');
  if (!raw) return null;
  try {
    const url = new URL(raw);
    if (url.protocol !== 'https:' || url.username || url.password || url.port) return null;
    if (['agent.minimaxi.com', 'api.minimaxi.com'].includes(url.hostname)) return 'cn';
    if (['agent.minimax.io', 'api.minimax.io'].includes(url.hostname)) return 'en';
  } catch { /* unknown provider is not a verified quota source */ }
  return null;
}

export async function resolvePaygRegion(home, region = null) {
  const yaml = home ? await readFile(path.join(home, 'config.yaml'), 'utf8').catch(() => '') : '';
  const inferred = officialProviderRegion(yaml);
  if (region && inferred && region !== inferred) return null;
  return inferred ?? region;
}

export function balanceMeters(body, region) {
  const spec = REGIONS[region];
  if (!spec) throw fault('unsupported');
  requireProviderSuccess(body);
  // The measured API returns a decimal string, not a usage estimate. Do not
  // turn null, malformed data or provider errors into a zero balance.
  const remaining = typeof body.available_amount === 'string' ? body.available_amount.trim() : '';
  if (!/^-?\d{1,18}(?:\.\d{1,12})?$/.test(remaining)) throw fault('unavailable');
  return [{
    id: `balance_${spec.currency.toLowerCase()}`, label: msg('余额', 'Balance'), label_key: 'balance',
    kind: 'balance', unit: 'currency', currency: spec.currency, remaining, quality: 'reported',
  }];
}

function requireProviderSuccess(body) {
  const status = body?.base_resp?.status_code;
  if (status !== 0) throw fault(status === 1004 || status === 2049 ? 'unauthorized' : status === 1002 ? 'rate_limited' : 'unavailable');
}

async function fetchQuota(url, token, fetchImpl) {
  let response;
  try {
    response = await fetchImpl(url, {
      method: 'GET', headers: { Accept: 'application/json', Authorization: `Bearer ${token}` },
      redirect: 'error', signal: AbortSignal.timeout(10_000),
    });
  } catch { throw fault('unavailable'); }
  if (!response.ok) throw fault([401, 403].includes(response.status) ? 'unauthorized' : response.status === 429
    ? 'rate_limited' : [404, 405, 501].includes(response.status) ? 'unsupported' : 'unavailable');
  try { return await response.json(); } catch { throw fault('unavailable'); }
}

export async function fetchMiniMaxBalance({ region, apiKey, fetchImpl = globalThis.fetch } = {}) {
  const spec = REGIONS[region];
  if (!spec || typeof apiKey !== 'string' || !apiKey.startsWith('sk-api-')) throw fault('unsupported');
  return balanceMeters(await fetchQuota(`${spec.origin}/account/query_balance`, apiKey, fetchImpl), region);
}

async function readOAuthAccessToken(home, region) {
  const dir = path.join(home, 'auth', 'prod', region, 'mcode-public');
  const read = async file => {
    const target = await realpath(path.join(dir, file));
    const relative = path.relative(await realpath(home), target);
    if (relative.startsWith(`..${path.sep}`) || path.isAbsolute(relative)) throw fault('unavailable');
    return JSON.parse(await readFile(target, 'utf8'));
  };
  let state, data;
  try { [state, data] = await Promise.all([read('auth-state.json'), read('auth.json')]); }
  catch (error) { throw fault(error?.code === 'ENOENT' ? 'unauthorized' : 'unavailable'); }
  const record = data?.records?.[`com.minimax.mcode.oauth.prod.${region}`];
  if (state?.status !== 'authenticated' || typeof record?.accessToken !== 'string'
    || !/^[A-Za-z0-9._~+/=-]+$/.test(record.accessToken)
    || !Number.isFinite(record.expiresAtMs) || record.expiresAtMs <= Date.now()) throw fault('unauthorized');
  return record.accessToken;
}

function percent(value) {
  if (typeof value === 'string' && /^\d+(?:\.\d+)?%?$/.test(value)) return Number.parseFloat(value);
  return typeof value === 'number' ? value : NaN;
}

function planMeters(body, { percentEndpoint = false } = {}) {
  if (!percentEndpoint || body?.base_resp != null) requireProviderSuccess(body);
  const coding = Array.isArray(body.model_remains) ? body.model_remains.find(item => item?.model_name === 'general') : null;
  const meters = [];
  let unlimited = false;
  for (const [period, id, label, kind, seconds, reset] of [
    ['interval', 'five_hours', msg('5 小时', '5 hours'), 'window', 18000, 'end_time'],
    ['weekly', 'weekly', msg('本周', 'Weekly'), 'period', 604800, 'weekly_end_time'],
  ]) {
    const prefix = `current_${period}_`;
    if (coding?.[`${prefix}status`] === 3) { unlimited = true; continue; }
    const reported = percent(coding?.[`${prefix}remaining_percent`]);
    const used = percent(coding?.[`${prefix}used_percent`]);
    const total = percent(coding?.[`${prefix}total_percent`]);
    const remaining = Number.isFinite(reported) ? reported
      : total > 0 && used >= 0 && used <= total ? (total - used) / total * 100 : NaN;
    if (!Number.isFinite(remaining) || remaining < 0 || remaining > 100) continue;
    const end = coding[reset];
    meters.push({ id, label, kind, unit: 'percent', quality: 'reported', window_seconds: seconds,
      remaining: remaining.toFixed(12).replace(/\.?0+$/, '') || '0',
      ...(Number.isSafeInteger(end) && end > 0 && end <= 8.64e15 ? { resets_at: new Date(end).toISOString() } : {}) });
  }
  if (!meters.length && !unlimited) throw fault('unavailable');
  return meters;
}

export async function fetchMiniMaxCodingPlan({ region, home, fetchImpl = globalThis.fetch } = {}) {
  const spec = REGIONS[region];
  if (!spec || !home) throw fault('unsupported');
  const token = await readOAuthAccessToken(home, region);
  try {
    return planMeters(await fetchQuota(`${spec.origin}/v1/api/openplatform/coding_plan/remains`, token, fetchImpl));
  } catch (error) {
    if (!['unsupported', 'unavailable', 'unauthorized'].includes(error.code)) throw error;
    return planMeters(await fetchQuota(`${spec.origin}/backend/account/token_plan/remains_percent`, token, fetchImpl), { percentEndpoint: true });
  }
}
