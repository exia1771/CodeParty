// MiniMax wallet and coding plan meters. Only the meters cross to the Hub.
import { createHash } from 'node:crypto';
import { readFile, realpath } from 'node:fs/promises';
import path from 'node:path';
import { msg } from '../../common/locale.mjs';

const REGIONS = Object.freeze({
  cn: {
    origin: 'https://api.minimaxi.com', agent: 'https://agent.minimaxi.com', platform: 'https://www.minimaxi.com',
    currency: 'CNY', language: 'zh',
  },
  en: {
    origin: 'https://api.minimax.io', agent: 'https://agent.minimax.io', platform: 'https://platform.minimax.io',
    currency: 'USD', language: 'en',
  },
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

function providerFault(status) {
  if ([1004, 2049, 1000048].includes(status)) return fault('unauthorized');
  return fault(status === 1002 ? 'rate_limited' : 'unavailable');
}

function requireProviderSuccess(body) {
  if (body?.base_resp?.status_code !== 0) throw providerFault(body?.base_resp?.status_code);
}

async function fetchQuota(url, token, fetchImpl, { headers, body, timeout = 10_000 } = {}) {
  let response;
  try {
    response = await fetchImpl(url, {
      method: body === undefined ? 'GET' : 'POST', body,
      headers: { Accept: 'application/json', Authorization: `Bearer ${token}`, ...headers },
      redirect: 'error', signal: AbortSignal.timeout(timeout),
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
  const authHome = path.resolve(home, 'auth');
  const dir = path.join(authHome, 'prod', region, 'mcode-public');
  const oauthFault = (code, quotaReason) => Object.assign(fault(code), { quotaReason });
  const read = async file => {
    const target = await realpath(path.join(dir, file));
    const relative = path.relative(await realpath(home), target);
    if (relative.startsWith(`..${path.sep}`) || path.isAbsolute(relative)) throw fault('unavailable');
    return JSON.parse(await readFile(target, 'utf8'));
  };
  let state, data;
  try { [state, data] = await Promise.all([read('auth-state.json'), read('auth.json')]); }
  catch (error) {
    if (error?.code === 'ENOENT') throw oauthFault('unauthorized', 'store_missing');
    throw oauthFault('unavailable', 'store_unreadable');
  }
  if (state?.status === 'refreshing') throw oauthFault('unavailable', 'refresh_in_progress');
  if (state?.status !== 'authenticated') throw oauthFault('unauthorized', 'login_inactive');

  // mcode joins its OAuth service and directory-scoped account ID with a NUL.
  const service = `com.minimax.mcode.oauth.prod.${region}`;
  const account = createHash('sha256').update(`${authHome}\0mcode-public`).digest('base64url');
  const current = data?.records?.[`${service}\0${account}`];
  const record = current ?? data?.records?.[service];
  if (!record) throw oauthFault('unauthorized', 'record_missing');
  if ((current || state.generation !== undefined) && (!Number.isSafeInteger(state.generation)
    || state.generation < 0 || record.generation !== state.generation)) throw oauthFault('unavailable', 'generation_mismatch');
  if (typeof record.accessToken !== 'string' || !/^[A-Za-z0-9._~+/=-]+$/.test(record.accessToken)
    || !Number.isFinite(record.expiresAtMs)) throw oauthFault('unauthorized', 'record_invalid');
  if (record.expiresAtMs <= Date.now()) throw oauthFault('unauthorized', 'token_expired');
  return record.accessToken;
}

const md5 = value => createHash('md5').update(value).digest('hex');
const accountId = value => (typeof value === 'string' && /^[\w-]{1,128}$/.test(value)) || (Number.isSafeInteger(value) && value >= 0)
  ? String(value) : null;

// MiniMax Code's public account client uses these fields for client attribution.
// The OAuth bearer remains the only credential. Keep account data out of Hub snapshots.
async function accountRequest(spec, endpoint, token, fetchImpl, userId) {
  const now = Date.now();
  const seconds = Math.floor(now / 1000);
  const url = new URL(endpoint, spec.agent);
  url.search = new URLSearchParams({
    device_platform: 'mcode', biz_id: '3', app_id: '3001', version_code: '22201', unix: String(now),
    timezone_offset: String(-new Date(now).getTimezoneOffset() * 60),
    sys_language: spec.language, lang: spec.language, device_id: '0', os_name: process.platform,
    browser_name: 'mcode', user_id: userId ?? '0', client: 'mcode',
  }).toString();
  const response = await fetchQuota(url.href, token, fetchImpl, {
    timeout: 5_000,
    body: userId ? '{}' : undefined,
    headers: {
      'Content-Type': 'application/json', 'User-Agent': 'MiniMaxCode',
      yy: md5(`${encodeURIComponent(url.pathname + url.search)}_{}${md5(String(now))}ooui`),
      'x-timestamp': String(seconds), 'x-signature': md5(`${seconds}I*7Cf%WZ#S&%1RlZJ&C2${userId ? '{}' : ''}`),
    },
  });
  for (const status of [response?.statusInfo?.code, response?.base_resp?.status_code]) {
    if (typeof status === 'number' && status !== 0) throw providerFault(status);
  }
  return response;
}

async function withQuotaStage(stage, query) {
  try { return await query(); }
  catch (error) {
    const code = ['unauthorized', 'rate_limited', 'unsupported'].includes(error?.code) ? error.code : 'unavailable';
    throw Object.assign(fault(code), { quotaStage: stage, quotaReason: error?.quotaReason });
  }
}

function percent(value) {
  if (typeof value === 'string' && /^\d+(?:\.\d+)?%?$/.test(value)) return Number.parseFloat(value);
  return typeof value === 'number' ? value : NaN;
}

function planMeters(body) {
  if (body?.base_resp?.status_code === 2062) return [];
  if (body?.base_resp != null) requireProviderSuccess(body);
  const rows = Array.isArray(body?.model_remains) ? body.model_remains : [];
  const coding = rows.find(item => item?.model_name === 'general') ?? rows.find(item =>
    item && typeof item === 'object' && !/video|speech|music|image/i.test(item.model_name ?? ''));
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
    // The legacy count named usage_count represents the remaining allowance.
    const remainingCount = coding?.[`${prefix}usage_count`];
    const totalCount = coding?.[`${prefix}total_count`];
    const remaining = Number.isFinite(reported) ? reported
      : total > 0 && used >= 0 && used <= total ? (total - used) / total * 100
        : Number.isFinite(totalCount) && totalCount > 0 && Number.isFinite(remainingCount)
          ? remainingCount / totalCount * 100 : NaN;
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
  const token = await withQuotaStage('oauth_store', () => readOAuthAccessToken(home, region));
  const userId = await withQuotaStage('account', async () => {
    const body = await accountRequest(spec, '/v1/api/user/info', token, fetchImpl);
    const user = body?.data?.userInfo ?? body?.data?.user_info ?? body?.userInfo ?? body?.user_info;
    const id = accountId(user?.realUserID ?? user?.real_user_id);
    if (!id) throw fault('unavailable');
    return id;
  });
  const groupId = await withQuotaStage('workspace', async () => {
    const body = await accountRequest(spec, '/matrix/api/v1/user/get_user_extra_info', token, fetchImpl, userId);
    const workspaces = body?.workspaces ?? body?.data?.workspaces;
    const personal = Array.isArray(workspaces) && workspaces.find(workspace => workspace?.workspace_type === 0);
    const id = accountId(personal?.op_group_id);
    if (!id) throw fault('unavailable');
    return id;
  });
  return withQuotaStage('subscription', async () => planMeters(await fetchQuota(
    `${spec.platform}/v1/api/openplatform/coding_plan/remains`, token, fetchImpl, { headers: { 'X-Group-Id': groupId } },
  )));
}
