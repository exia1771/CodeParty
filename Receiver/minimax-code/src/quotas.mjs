// MiniMax PAYG balance, using the instance's own configured API key. The CN
// endpoint was measured against a live sk-api key; the international endpoint
// uses the corresponding official API host. No credentials cross to the Hub.
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { msg } from '../../common/locale.mjs';

const REGIONS = Object.freeze({
  cn: { url: 'https://api.minimaxi.com/account/query_balance', currency: 'CNY' },
  en: { url: 'https://api.minimax.io/account/query_balance', currency: 'USD' },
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
  const status = body?.base_resp?.status_code;
  if (status !== 0) throw fault(status === 1004 || status === 2049 ? 'unauthorized' : status === 1002 ? 'rate_limited' : 'unavailable');
  // The measured API returns a decimal string, not a usage estimate. Do not
  // turn null, malformed data or provider errors into a zero balance.
  const remaining = typeof body.available_amount === 'string' ? body.available_amount.trim() : '';
  if (!/^-?\d{1,18}(?:\.\d{1,12})?$/.test(remaining)) throw fault('unavailable');
  return [{
    id: `balance_${spec.currency.toLowerCase()}`, label: msg('余额', 'Balance'), label_key: 'balance',
    kind: 'balance', unit: 'currency', currency: spec.currency, remaining, quality: 'reported',
  }];
}

export async function fetchMiniMaxBalance({ region, apiKey, fetchImpl = globalThis.fetch } = {}) {
  const spec = REGIONS[region];
  if (!spec || typeof apiKey !== 'string' || !apiKey.startsWith('sk-api-')) throw fault('unsupported');
  let response;
  try {
    response = await fetchImpl(spec.url, {
      method: 'GET', headers: { Accept: 'application/json', Authorization: `Bearer ${apiKey}` },
      redirect: 'error', signal: AbortSignal.timeout(10_000),
    });
  } catch { throw fault('unavailable'); }
  if (!response.ok) throw fault([401, 403].includes(response.status) ? 'unauthorized' : response.status === 429
    ? 'rate_limited' : [404, 405, 501].includes(response.status) ? 'unsupported' : 'unavailable');
  let body;
  try { body = await response.json(); } catch { throw fault('unavailable'); }
  return balanceMeters(body, region);
}
