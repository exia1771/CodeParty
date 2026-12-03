// Local program-transfer settings only. In particular, this does not change
// process.env, a user's npmrc, or any of the per-Connector model proxies.
import { randomUUID } from 'node:crypto';
import { lstat, mkdir, readFile, readdir, rename, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { msg } from './locale.mjs';

const PROXY_MODES = new Set(['inherit', 'direct', 'proxy']);
const PROXY_SCHEMES = new Set(['http:', 'https:', 'socks5:', 'socks5h:']);
const PROXY_ENV_NAMES = [
  'http_proxy', 'https_proxy', 'all_proxy', 'no_proxy',
  'npm_config_proxy', 'npm_config_https_proxy', 'npm_config_noproxy', 'npm_config_no_proxy',
];
const PROXY_ENV_SET = new Set(PROXY_ENV_NAMES);
const PROXY_FILE = 'program-proxy.env';
// Loopback traffic must not be sent through a program proxy even when an old
// settings file predates the default. New settings persist this list.
export const DEFAULT_PROGRAM_NO_PROXY = '127.0.0.1,localhost,::1';

function invalidProxy(message) {
  return Object.assign(new Error(message), { code: 'INVALID_ARGUMENT', status: 400 });
}

function proxyStorageError(code, message) {
  // Deliberately never attach a raw parser error, file contents, or a proxy URL.
  return Object.assign(new Error(message), { code });
}

function normalizeProxyUrl(value) {
  const message = msg(
    '代理地址应为 http://、https://、socks5:// 或 socks5h:// 主机:端口（可含 URL 编码的认证信息），不能含路径、查询、片段或控制字符。',
    'Proxy address must be http://, https://, socks5://, or socks5h:// host:port (with optional URL-encoded credentials), without path, query, fragment, or control characters.',
  );
  if (typeof value !== 'string' || value.length > 4096 || /[\s\p{Cc}\\"'`$?#]/u.test(value) || !/^[a-z][a-z0-9+.-]*:\/\/[^/]+\/?$/i.test(value)) {
    throw invalidProxy(message);
  }
  let url;
  try { url = new URL(value); } catch { throw invalidProxy(message); }
  const validHost = /^[A-Za-z0-9._-]+$/.test(url.hostname) || /^\[[0-9a-f:.]+\]$/i.test(url.hostname);
  if (!PROXY_SCHEMES.has(url.protocol) || !validHost || !['', '/'].includes(url.pathname) || url.search || url.hash) {
    throw invalidProxy(message);
  }
  return url.href.replace(/\/$/, '');
}

function normalizeNoProxy(value) {
  const message = msg(
    '不走代理的地址请使用逗号分隔，只能包含字母、数字、点、星号、冒号、下划线、连字符和方括号。',
    'No-proxy hosts must be comma-separated using only letters, digits, dots, asterisks, colons, underscores, hyphens, and brackets.',
  );
  if (typeof value !== 'string' || value.length > 4096 || /\p{Cc}/u.test(value)) throw invalidProxy(message);
  const entries = value.split(',').map(item => item.trim()).filter(Boolean);
  if (!entries.every(item => /^[A-Za-z0-9.*:_\-\[\]]+$/.test(item))) throw invalidProxy(message);
  return entries.join(',');
}

function displayUrl(url) {
  if (!url) return { url: null, editable_url: null };
  const parsed = new URL(url);
  if (parsed.username || parsed.password) {
    // Authentication data belongs only to the private environment file. Never
    // send either the username or password back to the page as editable data.
    return { url: `${parsed.protocol}//***@${parsed.host}`, editable_url: null };
  }
  return { url, editable_url: url };
}

function envValue(env, key) {
  const value = env[key] ?? env[key.toUpperCase()] ??
    Object.entries(env).find(([name]) => name.toLowerCase() === key)?.[1];
  return typeof value === 'string' ? value : '';
}

function inheritedProxy(env) {
  const value = ['npm_config_https_proxy', 'npm_config_proxy', 'https_proxy', 'http_proxy', 'all_proxy']
    .map(name => envValue(env, name)).find(Boolean);
  let url = null;
  let noProxy = '';
  // An inherited string can be a nonstandard URL or arbitrary shell value.
  // It may still be forwarded unchanged, but must never be reflected raw.
  try { if (value) url = normalizeProxyUrl(value); } catch { /* not safe to display */ }
  try {
    noProxy = normalizeNoProxy(envValue(env, 'npm_config_noproxy') || envValue(env, 'npm_config_no_proxy') || envValue(env, 'no_proxy'));
  } catch { /* not safe to display */ }
  return { mode: 'inherit', ...displayUrl(url), no_proxy: noProxy };
}

function publicProxy(settings, baseEnv) {
  if (settings.mode === 'inherit') return inheritedProxy(baseEnv);
  if (settings.mode === 'direct') return { mode: 'direct', url: null, editable_url: null, no_proxy: '*' };
  return { mode: 'proxy', ...displayUrl(settings.url), no_proxy: settings.no_proxy };
}

async function loadPrivateProxy(stateDir) {
  const file = path.join(stateDir, PROXY_FILE);
  try {
    const info = await lstat(file);
    if (!info.isFile() || info.isSymbolicLink() || info.size > 16384) throw new Error('invalid proxy file');
    // Keep secrets in a private, dedicated env file, as with the service's
    // proxy.env; no credentials are copied to normal JSON settings.
    if (process.platform !== 'win32' && (info.mode & 0o077) !== 0) throw new Error('non-private proxy file');
    const pairs = new Map();
    const lines = (await readFile(file, 'utf8')).split(/\r?\n/).filter(Boolean);
    for (const line of lines) {
      const equal = line.indexOf('=');
      const key = line.slice(0, equal);
      if (equal < 1 || !['PROGRAM_PROXY_MODE', 'PROGRAM_PROXY_URL', 'PROGRAM_NO_PROXY'].includes(key) || pairs.has(key)) {
        throw new Error('invalid proxy file');
      }
      pairs.set(key, line.slice(equal + 1));
    }
    const mode = pairs.get('PROGRAM_PROXY_MODE');
    if (!PROXY_MODES.has(mode)) throw new Error('invalid proxy file');
    return mode === 'proxy'
      ? { mode, url: normalizeProxyUrl(pairs.get('PROGRAM_PROXY_URL')), no_proxy: normalizeNoProxy(pairs.get('PROGRAM_NO_PROXY') ?? '') }
      : { mode };
  } catch (error) {
    if (error?.code === 'ENOENT') return { mode: 'inherit' };
    throw proxyStorageError('PROGRAM_PROXY_READ_FAILED', msg(
      '无法读取程序代理设置（请重新保存设置）。',
      'Could not read program proxy settings (save the settings again).',
    ));
  }
}

/** The page-facing proxy view. Any authentication information is masked. */
export async function readProgramProxy(stateDir, baseEnv = process.env) {
  return publicProxy(await loadPrivateProxy(stateDir), baseEnv);
}

/** Explicit program-only settings, written atomically to a dedicated private file. */
export async function setProgramProxy(stateDir, input, baseEnv = process.env) {
  if (!input || typeof input !== 'object' || Array.isArray(input) || !PROXY_MODES.has(input.mode)) {
    throw invalidProxy(msg('无效的程序代理模式。', 'Invalid program proxy mode.'));
  }
  let settings = { mode: input.mode };
  if (input.mode === 'proxy') {
    // Omit the URL to keep an already saved authenticated proxy when only
    // editing no_proxy. A newly selected proxy still requires a real URL.
    let previous = { mode: 'inherit' };
    if (input.url === undefined) previous = await loadPrivateProxy(stateDir);
    else if (input.no_proxy === undefined) {
      // A complete replacement must also be able to repair a malformed old
      // settings file. Retain its bypass list only if it is actually valid.
      previous = await loadPrivateProxy(stateDir).catch(() => previous);
    }
    const retained = previous.mode === 'proxy' ? previous : {};
    // Keep an existing bypass list when the field is omitted or left blank.
    // A first custom proxy gets the loopback defaults so they are persisted,
    // not merely assumed by the child-process environment.
    const requestedNoProxy = input.no_proxy === undefined ? '' : normalizeNoProxy(input.no_proxy);
    settings = {
      mode: 'proxy',
      url: normalizeProxyUrl(input.url === undefined ? retained.url : input.url),
      no_proxy: requestedNoProxy || retained.no_proxy || DEFAULT_PROGRAM_NO_PROXY,
    };
  }
  const file = path.join(stateDir, PROXY_FILE);
  const temporary = path.join(stateDir, `.${PROXY_FILE}.${randomUUID()}.tmp`);
  try {
    await mkdir(stateDir, { recursive: true, mode: 0o700 });
    const lines = [`PROGRAM_PROXY_MODE=${settings.mode}`];
    if (settings.mode === 'proxy') {
      lines.push(`PROGRAM_PROXY_URL=${settings.url}`, `PROGRAM_NO_PROXY=${settings.no_proxy}`);
    }
    await writeFile(temporary, `${lines.join('\n')}\n`, { mode: 0o600, flag: 'wx' });
    for (let attempt = 0; ; attempt++) {
      try { await rename(temporary, file); break; }
      catch (error) {
        if (!['EPERM', 'EACCES', 'EBUSY'].includes(error?.code) || attempt >= 4) throw error;
        await sleep(25 * (attempt + 1));
      }
    }
  } catch {
    await unlink(temporary).catch(() => {});
    throw proxyStorageError('PROGRAM_PROXY_WRITE_FAILED', msg('无法保存程序代理设置。', 'Could not save program proxy settings.'));
  }
  return publicProxy(settings, baseEnv);
}

/** A clone for one program child process, never a mutation of the service env. */
export async function programTransferEnv(stateDir, baseEnv = process.env) {
  const settings = await loadPrivateProxy(stateDir);
  const env = { ...baseEnv };
  if (settings.mode === 'inherit') return env;
  // Remove case variants too, especially for Windows child-process env keys.
  for (const key of Object.keys(env)) {
    if (PROXY_ENV_SET.has(key.toLowerCase())) delete env[key];
  }
  if (settings.mode === 'direct') {
    // Counter both inherited environment proxies and npmrc proxy settings for
    // this npm process only. A wildcard bypass prevents proxy use even if npm
    // obtains a proxy URL from its npmrc.
    return { ...env, NO_PROXY: '*', no_proxy: '*', npm_config_noproxy: '*', npm_config_proxy: '', npm_config_https_proxy: '' };
  }
  const proxy = settings.url;
  // An old file without a bypass list still must not proxy loopback traffic.
  const noProxy = settings.no_proxy || DEFAULT_PROGRAM_NO_PROXY;
  return {
    ...env, HTTP_PROXY: proxy, HTTPS_PROXY: proxy, ALL_PROXY: proxy,
    http_proxy: proxy, https_proxy: proxy, all_proxy: proxy,
    NO_PROXY: noProxy, no_proxy: noProxy,
    npm_config_proxy: proxy, npm_config_https_proxy: proxy, npm_config_noproxy: noProxy,
  };
}

// npm stores response bodies in _cacache/content-v2 and incomplete ones in
// _cacache/tmp. Their added file bytes are an observed cache metric, not a
// promise of complete network byte counts or a known download total.
async function cacheBytes(cacheDir) {
  const infoOf = async file => {
    try { return await lstat(file); }
    catch (error) { if (error?.code === 'ENOENT' || error?.code === 'ENOTDIR') return null; throw error; }
  };
  const isDirectory = info => info?.isDirectory() && !info.isSymbolicLink();
  if (!isDirectory(await infoOf(cacheDir))) return 0;
  const root = path.join(cacheDir, '_cacache');
  if (!isDirectory(await infoOf(root))) return 0;
  const pending = [];
  for (const name of ['content-v2', 'tmp']) {
    const directory = path.join(root, name);
    if (isDirectory(await infoOf(directory))) pending.push(directory);
  }
  let total = 0;
  while (pending.length) {
    const entry = pending.pop();
    const info = await infoOf(entry);
    if (!info || info.isSymbolicLink()) continue;
    if (info.isFile()) total += info.size;
    else if (info.isDirectory()) {
      let names;
      try { names = await readdir(entry, { withFileTypes: true }); }
      catch (error) { if (error?.code === 'ENOENT' || error?.code === 'ENOTDIR') continue; throw error; }
      for (const name of names) if (!name.isSymbolicLink()) pending.push(path.join(entry, name.name));
    }
  }
  return total;
}

/** Wrap one transfer and report observed npm cache bytes and estimated speed.
 * Samples are serialized (including an async observer) and all reports have
 * settled before returning/rethrowing, so they cannot overwrite a terminal job.
 * The observer is optional and observational failure never fails the transfer.
 */
export function trackTransferProgress(cacheDir, options, operation) {
  return trackBytes(() => cacheBytes(cacheDir), 'npm_cache_bytes', options, operation);
}

export function trackFileTransferProgress(file, options, operation) {
  const fileBytes = async () => {
    const info = await lstat(file).catch(error => {
      if (error.code !== 'ENOENT') throw error;
      return null;
    });
    return info?.isFile() ? info.size : 0;
  };
  return trackBytes(fileBytes, 'file_bytes', options, operation);
}

async function trackBytes(measure, metric, { phase, onProgress, intervalMs = 1000 } = {}, operation) {
  if (typeof onProgress !== 'function') return operation();
  const interval = Number.isFinite(intervalMs) && intervalMs > 0 ? Math.max(1, intervalMs) : 1000;
  let baseline = null;
  let highWater = 0;
  let previousTime = null;
  let previousBytes = 0;
  const sample = async () => {
    try {
      const bytes = await measure();
      const now = performance.now();
      if (baseline === null) baseline = bytes;
      const received = Math.max(0, bytes - baseline, highWater);
      const elapsed = previousTime === null ? 0 : (now - previousTime) / 1000;
      const speed = elapsed > 0 ? Math.round((received - previousBytes) / elapsed) : null;
      highWater = received;
      previousBytes = received;
      previousTime = now;
      await onProgress({
        phase, bytes_received: received, bytes_per_second: speed, total_bytes: null,
        metric, observed_at: new Date().toISOString(),
      });
    } catch { /* Observation must not break downloading or installation. */ }
  };
  await sample();
  let stopped = false;
  let timer = null;
  let current = Promise.resolve();
  const schedule = () => {
    if (stopped) return;
    timer = setTimeout(() => { current = sample().finally(schedule); }, interval);
    timer.unref?.();
  };
  schedule();
  try { return await operation(); }
  finally {
    stopped = true;
    clearTimeout(timer);
    await current;
    await sample();
  }
}
