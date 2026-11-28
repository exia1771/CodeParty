// Account-level remaining quota for DSH (Hub docs/contracts/receiver-quotas.md).
//
// DSH's connector uses the DeepSeek API key, so the native account fact is the wallet
// balance: GET /user/balance returns the same total_balance the API bills from. Each
// currency becomes one balance meter; the shared QuotaSync owns timing, whole-snapshot
// replacement, error fallback and the clear.
import { msg } from '../../common/locale.mjs';

const DEFAULT_BALANCE_URL = 'https://api.deepseek.com/user/balance';
const REQUEST_TIMEOUT_MS = 10000;

const fault = (message, code) => Object.assign(new Error(message), { code });

/**
 * Normalize a provider decimal into the Hub's plain decimal grammar (no exponent,
 * ≤18 integer and ≤12 fraction digits). Returns null for anything else.
 */
export function plainDecimal(value) {
  if (typeof value !== 'string') return null;
  const text = value.trim();
  let sign = '';
  let body = text;
  if (body.startsWith('+') || body.startsWith('-')) { sign = body[0] === '-' ? '-' : ''; body = body.slice(1); }
  const match = /^(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d+))?$/.exec(body);
  if (!match || (!match[1] && !match[2])) return null;
  let digits = (match[1] || '') + (match[2] || '');
  let point = (match[1] || '').length + (match[3] ? Number(match[3]) : 0);
  if (!Number.isSafeInteger(point) || Math.abs(point) > 64) return null;
  if (point <= 0) { digits = '0'.repeat(1 - point) + digits; point = 1; }
  if (point > digits.length) digits += '0'.repeat(point - digits.length);
  const integer = digits.slice(0, point).replace(/^0+(?=\d)/, '');
  const fraction = digits.slice(point).replace(/0+$/, '');
  if (integer.length > 18 || fraction.length > 12) return null;
  const result = `${sign}${integer}${fraction ? `.${fraction}` : ''}`;
  return result === '-0' ? '0' : result;
}

/** Wallet balances → the Hub's balance meters; anything unusable is a refresh failure. */
export function balanceMeters(body) {
  const infos = body?.balance_infos;
  if (!Array.isArray(infos)) throw fault('BALANCE_SHAPE', 'unavailable');
  const meters = [];
  const seen = new Set();
  for (const info of infos) {
    const currency = typeof info?.currency === 'string' ? info.currency.trim().toUpperCase() : '';
    if (!/^[A-Z]{3}$/.test(currency) || seen.has(currency)) continue;
    const remaining = plainDecimal(info.total_balance);
    if (remaining === null) continue;
    seen.add(currency);
    meters.push({
      id: `balance_${currency.toLowerCase()}`,
      label: infos.length > 1 ? msg(`余额 · ${currency}`, `Balance · ${currency}`) : msg('余额', 'Balance'),
      label_key: 'balance',
      ...(infos.length > 1 ? { label_subject: currency } : {}),
      kind: 'balance',
      unit: 'currency',
      currency,
      remaining,
      quality: 'reported',
    });
  }
  // A wallet list that produced no usable meter is a failed refresh, not "no quota concept".
  if (infos.length > 0 && meters.length === 0) throw fault('BALANCE_SHAPE', 'unavailable');
  return meters.slice(0, 16);
}

function classifyStatus(status) {
  if (status === 401 || status === 403) return 'unauthorized';
  if (status === 429) return 'rate_limited';
  if ([404, 405, 501].includes(status)) return 'unsupported';
  return 'unavailable';
}

/**
 * Read the DeepSeek wallet balance. Only the sanitized meters are returned; the key and
 * the response body never leave this function. `fetchImpl` is injectable for tests.
 */
export async function fetchDeepSeekBalance({ url = DEFAULT_BALANCE_URL, apiKey, fetchImpl = globalThis.fetch } = {}) {
  if (typeof apiKey !== 'string' || !apiKey) throw fault('BALANCE_NO_KEY', 'unsupported');
  let response;
  try {
    response = await fetchImpl(url, {
      method: 'GET',
      headers: { Accept: 'application/json', Authorization: `Bearer ${apiKey}`, Connection: 'close' },
      redirect: 'error',
      signal: AbortSignal.timeout(REQUEST_TIMEOUT_MS),
    });
  } catch {
    throw fault('BALANCE_UNAVAILABLE', 'unavailable');
  }
  if (!response.ok) throw fault('BALANCE_HTTP', classifyStatus(response.status));
  let body;
  try { body = await response.json(); } catch { throw fault('BALANCE_INVALID', 'unavailable'); }
  return balanceMeters(body);
}

export { DEFAULT_BALANCE_URL };
