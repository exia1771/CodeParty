// Official read-only print command (agy >=1.1.11), verified against agy 1.5.5.
// The JSON schema is not versioned by upstream: reject drift, never scrape response prose.
import { execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import { stat } from 'node:fs/promises';
import { devNull } from 'node:os';
import path from 'node:path';
import { nativeCommand } from '../../common/native-command.mjs';
import { msg } from '../../common/locale.mjs';
import { antigravityEnvironment } from './native/environment.mjs';

const fault = (code = 'unavailable') => Object.assign(new Error('QUOTA_REFRESH_FAILED'), { code });
const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const WINDOWS = {
  '5h': { get label() { return msg('5 小时', '5h'); }, kind: 'window', seconds: 18000 },
  weekly: { get label() { return msg('本周', 'Weekly'); }, kind: 'period', seconds: 604800 },
};
const GROUP_LABELS = new Map([['Gemini Models', 'Gemini'], ['Claude and GPT models', 'Claude/GPT']]);
const errors = value => /\b401\b|\b403\b|not logged in|not signed in|signed out|unauth|authentication required|sign.in required/i.test(value) ? 'unauthorized'
  : /\b429\b|rate.limit|too many requests/i.test(value) ? 'rate_limited'
  : /unknown (?:flag|option|command)|unsupported|not supported/i.test(value) ? 'unsupported' : 'unavailable';

/** Never let an older CLI treat /usage as a model prompt. */
export function supportsQuotaCommand(version) {
  const match = typeof version === 'string' && /^(\d+)\.(\d+)\.(\d+)$/.exec(version);
  if (!match) return false;
  const [major, minor, patch] = match.slice(1).map(Number);
  if (![major, minor, patch].every(Number.isSafeInteger)) return false;
  return major > 1 || major === 1 && (minor > 1 || minor === 1 && patch >= 11);
}

function commandData(response, name) {
  if (!object(response)) throw fault();
  if (response.status !== 'SUCCESS') throw fault(errors(String(response.error?.message ?? response.error ?? response.response ?? '')));
  if (response.command?.name !== name || !object(response.command.data)) throw fault();
  // A read-only slash command never has a model turn. Do not accept model-produced JSON.
  if (response.num_turns !== 0 || response.command.data.stale === true || response.command.data.error != null) throw fault();
  return response.command.data;
}

function creditsMeter(response) {
  const value = commandData(response, 'credits').remaining_credits;
  let remaining;
  if (value != null) {
    if (typeof value === 'number' && Number.isFinite(value) && Math.abs(value) <= Number.MAX_SAFE_INTEGER) {
      remaining = value.toFixed(12).replace(/\.?0+$/, '') || '0';
    } else if (typeof value === 'string' && /^-?\d{1,18}(?:\.\d{1,12})?$/.test(value)) remaining = value;
    else throw fault();
  }
  return { id: 'antigravity_ai_credits', label: msg('AI 积分', 'AI Credits'), label_key: 'ai_credits',
    kind: 'credits', unit: 'credits', unit_label: msg('积分', 'credits'),
    quality: 'reported', ...(remaining !== undefined ? { remaining } : {}) };
}

/** Only native quota fields leave this mapper; descriptions, response, account and usage never do. */
export function antigravityQuotaSnapshot(response, creditsResponse, now = new Date().toISOString()) {
  const data = commandData(response, 'usage');
  if (!Array.isArray(data.groups)) throw fault();
  const meters = [], seen = new Set();
  let unknownWindows = false;
  for (const group of data.groups) {
    if (!object(group) || !Array.isArray(group.buckets)) throw fault();
    for (const bucket of group.buckets) {
      if (!object(bucket)) throw fault();
      if (bucket.disabled === true) continue;
      if (typeof bucket.window !== 'string') throw fault();
      const window = WINDOWS[bucket.window];
      if (!window || !Object.hasOwn(WINDOWS, bucket.window)) { unknownWindows = true; continue; }
      if (typeof bucket.id !== 'string' || !bucket.id || bucket.id.length > 512 || seen.has(bucket.id)) throw fault();
      seen.add(bucket.id);
      const fraction = bucket.remaining_fraction;
      if (fraction != null && (typeof fraction !== 'number' || !Number.isFinite(fraction) || fraction < 0 || fraction > 1)) throw fault();
      let resets;
      if (bucket.reset_time != null) {
        if (typeof bucket.reset_time !== 'string' || bucket.reset_time.length > 64
          || !/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|[+-]\d\d:\d\d)$/.test(bucket.reset_time)
          || !Number.isFinite(Date.parse(bucket.reset_time))) throw fault();
        resets = new Date(bucket.reset_time).toISOString();
      }
      const subject = GROUP_LABELS.get(group.name) ?? (bucket.id === 'gemini-argon-wtu-weekly' ? 'Argon' : null);
      const label = subject ?? msg('模型额度', 'Model quota');
      const labelKey = subject
        ? (bucket.window === '5h' ? 'group_five_hours' : 'group_weekly')
        : (bucket.window === '5h' ? 'model_quota_five_hours' : 'model_quota_weekly');
      meters.push({ id: `antigravity_${createHash('sha256').update(bucket.id).digest('hex').slice(0, 20)}`,
        label: `${label} · ${window.label}`, label_key: labelKey, ...(subject ? { label_subject: subject } : {}),
        kind: window.kind, unit: 'percent', quality: 'reported',
        window_seconds: window.seconds,
        ...(fraction != null ? { remaining: (fraction * 100).toFixed(12).replace(/\.?0+$/, '') || '0' } : {}),
        ...(resets ? { resets_at: resets } : {}) });
    }
  }
  if (meters.length === 0 && unknownWindows) throw fault('unsupported');
  const credits = creditsResponse !== undefined ? creditsMeter(creditsResponse) : null;
  return { observed_at: now, stale_after_seconds: 900,
    meters: [...meters.slice(0, credits ? 15 : 16), ...(credits ? [credits] : [])] };
}

/** Query the dedicated sign-in; no shell, no prompts, no stdin or credential arguments. */
export async function readAntigravityQuotaSnapshot({ executable = 'agy', home, version, apiKey, scrubEnv = [], signal },
  run = execFile) {
  if (apiKey) return null; // API keys have no verified subscription-quota source.
  if (!supportsQuotaCommand(version)) throw fault('unsupported');
  if (typeof home !== 'string' || !path.isAbsolute(home)) throw fault();
  // Avoid starting an interactive OAuth flow when the dedicated sign-in has been removed.
  const signedIn = await Promise.all([
    path.join(home, '.gemini', 'antigravity-cli', 'antigravity-oauth-token'),
    path.join(home, '.config', 'antigravity', 'plugin-secrets.json'),
  ].map(file => stat(file).then(info => info.isFile() && info.size > 0).catch(() => false)));
  if (!signedIn.some(Boolean)) throw fault('unauthorized');
  const env = antigravityEnvironment(home);
  for (const name of scrubEnv) delete env[name];
  // These native overrides can otherwise redirect the query to another profile/account.
  for (const name of ['GEMINI_API_KEY', 'GOOGLE_API_KEY', 'ANTIGRAVITY_GEMINI_DIR',
    'ANTIGRAVITY_APP_DATA_DIR', 'ANTIGRAVITY_CONFIG_REL_DIR', 'AGY_ACCOUNT']) delete env[name];
  const command = name => new Promise((resolve, reject) => {
    // --gemini-dir / --app-data-dir / --disable-telemetry are ACP-only flags.
    // Print mode uses HOME/.gemini/antigravity-cli, as verified with a disposable sign-in.
    const args = ['--print', `/${name}`, '--output-format', 'json', '--log-file', devNull];
    const done = (error, stdout, stderr) => {
      if (error) {
        // Native errors/stdout/stderr can contain account details. Keep only an allowlisted code.
        const code = error.code === 'ENOENT' ? 'unsupported'
          : error.killed || error.code === 'ABORT_ERR' || error.code === 'ERR_CHILD_PROCESS_STDIO_MAXBUFFER' ? 'unavailable'
            : errors(`${stderr ?? ''}\n${stdout ?? ''}`);
        reject(fault(code));
        return;
      }
      try { const response = JSON.parse(stdout); commandData(response, name); resolve(response); }
      catch (error) { reject(fault(['unavailable', 'unauthorized', 'rate_limited', 'unsupported'].includes(error?.code) ? error.code : 'unavailable')); }
    };
    try {
      const launch = nativeCommand(executable || 'agy', args);
      const child = run(launch.file, launch.args, { cwd: home, env, timeout: 30_000, maxBuffer: 1024 * 1024,
        killSignal: 'SIGKILL', windowsHide: true, signal }, done);
      child.stdin?.end();
    } catch { reject(fault()); }
  });
  // Sequential calls share the dedicated profile, avoiding concurrent native cache writes.
  const usage = await command('usage');
  const credits = await command('credits');
  return antigravityQuotaSnapshot(usage, credits);
}
