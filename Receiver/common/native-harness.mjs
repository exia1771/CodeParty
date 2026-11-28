// The cross-integration contract between a receiver and the Harness's own, standalone setup.
//
// Two optional capabilities, declared per integration in service.conf (INTEGRATION_NATIVE):
//   follow  The instance uses an existing local Harness configuration. The adapter owns how the
//           followed home and any profile name get passed to the native runtime.
//   models  The Harness lists the model IDs (and reasoning levels per model) it really offers, so the
//           Hub catalog can be imported instead of typed by hand.
//
// Each integration implements them in its own adapter (INTEGRATION_NATIVE_ENTRY, run as
// `<entry> detect|models <config.json>`), printing the shapes normalized below. This module owns the
// shared configuration section `native_follow`, its version (compare-and-swap) and the result shapes,
// so service.sh and the management page never contain Harness-specific code.
import { createHash, randomUUID } from 'node:crypto';
import { open, readFile, rename, unlink } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { msg, parseCliLangArgs, runWithLang } from './locale.mjs';

export const nativeFault = (code, status = 400) => Object.assign(new Error(code), { code, status });
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/;
const text = (value, max) => typeof value === 'string' && value.length > 0 && value.length <= max && !CONTROL.test(value) && value.isWellFormed();
export const validServiceTier = value => text(value, 64) && value === value.trim();
export const validServiceTiers = value => Array.isArray(value) && value.length <= 16 && value.every(validServiceTier);
const absolute = value => text(value, 4096) && (path.posix.isAbsolute(value) || path.win32.isAbsolute(value));
const PROFILE = /^[a-z0-9][a-z0-9-]{0,63}$/;

// ----- native_follow --------------------------------------------------------------------------
/** null (not following) or { home, profile } — profile is null when the Harness has no profiles. */
export function normalizeFollow(value) {
  if (value === null || value === undefined) return null;
  if (!value || typeof value !== 'object' || Array.isArray(value)
    || Object.keys(value).some(key => !['home', 'profile'].includes(key))) throw nativeFault('NATIVE_FOLLOW_INVALID');
  if (!absolute(value.home)) throw nativeFault('NATIVE_FOLLOW_INVALID');
  const profile = value.profile ?? null;
  if (profile !== null && (typeof profile !== 'string' || !PROFILE.test(profile))) throw nativeFault('NATIVE_FOLLOW_INVALID');
  return { home: value.home, profile };
}

export function followOf(config) {
  try { return normalizeFollow(config?.native_follow); } catch { return undefined; }
}

/** Version of the stored section; an invalid stored value still has one so the page can repair it. */
export function followVersion(config) {
  const stored = config?.native_follow ?? null;
  let canonical;
  try { canonical = normalizeFollow(stored); } catch { canonical = { invalid: stored }; }
  return createHash('sha256').update(`native-follow-v1\n${JSON.stringify(canonical)}`).digest('hex');
}

export async function saveFollow(file, value, expectedVersion) {
  const follow = normalizeFollow(value);
  if (typeof expectedVersion !== 'string' || !/^[a-f0-9]{64}$/.test(expectedVersion)) throw nativeFault('NATIVE_FOLLOW_VERSION');
  // The same lock as every other config.json writer (settings, extensions, shared MCP bindings).
  const lockFile = `${file}.settings.lock`;
  let lock;
  try { lock = await open(lockFile, 'wx', 0o600); }
  catch (error) {
    if (error.code !== 'EEXIST') throw error;
    throw nativeFault('NATIVE_FOLLOW_BUSY', 409);
  }
  const temporary = `${file}.${randomUUID()}.tmp`;
  try {
    const config = JSON.parse(await readFile(file, 'utf8'));
    if (followVersion(config) !== expectedVersion) throw nativeFault('NATIVE_FOLLOW_CONFLICT', 409);
    if (follow) config.native_follow = follow;
    else delete config.native_follow;
    const handle = await open(temporary, 'wx', 0o600);
    try {
      await handle.writeFile(JSON.stringify(config, null, 2) + '\n');
      await handle.sync();
    } finally { await handle.close(); }
    await rename(temporary, file);
  } finally {
    await unlink(temporary).catch(() => {});
    await lock.close();
    await unlink(lockFile).catch(() => {});
  }
  return follow;
}

// ----- adapter results ------------------------------------------------------------------------
const CREDENTIAL_STATES = new Set(['ok', 'missing', 'insecure', 'unknown']);

/** `detect`: the local standalone setups this instance could follow. */
export function normalizeSources(value) {
  const sources = value?.sources;
  if (!Array.isArray(sources) || sources.length > 32) throw nativeFault('NATIVE_RESULT_INVALID');
  return sources.map(source => {
    const follow = normalizeFollow({ home: source?.home, profile: source?.profile ?? null });
    const providers = Array.isArray(source.providers) ? source.providers.filter(item => text(item, 128)).slice(0, 64) : [];
    return {
      ...follow,
      label: text(source.label, 200) ? source.label : follow.home,
      providers,
      credentials: CREDENTIAL_STATES.has(source.credentials) ? source.credentials : 'unknown',
      ...(text(source.note, 500) ? { note: source.note } : {}),
    };
  });
}

/** `models`: what the Harness offers, in the shape of the receiver's `models` catalog plus labels. */
export function normalizeNativeModels(value) {
  const models = value?.models;
  if (!Array.isArray(models) || models.length > 256) throw nativeFault('NATIVE_RESULT_INVALID');
  const seen = new Set();
  const result = [];
  for (const item of models) {
    if (!text(item?.model_id, 512) || seen.has(item.model_id)) throw nativeFault('NATIVE_RESULT_INVALID');
    seen.add(item.model_id);
    const efforts = Array.isArray(item.reasoning_efforts) ? item.reasoning_efforts : [];
    if (efforts.length > 16 || !efforts.every(effort => typeof effort === 'string' && effort.length <= 64 && !CONTROL.test(effort))) throw nativeFault('NATIVE_RESULT_INVALID');
    const tiers = item.service_tiers;
    const defaultTier = item.default_service_tier;
    result.push({
      model_id: item.model_id,
      display_name: text(item.display_name, 200) ? item.display_name : item.model_id,
      provider: text(item.provider, 128) ? item.provider : null,
      reasoning_efforts: [...new Set(efforts)],
      ...(validServiceTiers(tiers) ? { service_tiers: [...new Set(tiers)] } : {}),
      ...(defaultTier === null || validServiceTier(defaultTier) ? { default_service_tier: defaultTier } : {}),
      ...(typeof item.current === 'boolean' ? { current: item.current } : {}),
      // Offered but hidden by the Harness: not listed for import, never counted as missing.
      ...(item.hidden === true ? { hidden: true } : {}),
    });
  }
  const tier = value.service_tier;
  return { models: result, ...(tier === null || validServiceTier(tier) ? { service_tier: tier } : {}) };
}

// ----- CLI for service.sh ---------------------------------------------------------------------
const nativeMessage = (code) => {
  switch (code) {
    case 'NATIVE_FOLLOW_INVALID':
      return msg('跟随设置无效：home 必须是绝对路径，profile 只能用小写字母、数字和 -。', 'Invalid follow settings: home must be an absolute path, and profile may use only lowercase letters, digits, and -.');
    case 'NATIVE_FOLLOW_VERSION':
      return msg('请重新载入跟随设置后再保存。', 'Reload follow settings before saving.');
    case 'NATIVE_FOLLOW_BUSY':
      return msg('配置正在被另一项保存占用，请稍后重新载入。', 'Configuration is busy with another save; reload shortly.');
    case 'NATIVE_FOLLOW_CONFLICT':
      return msg('跟随设置已在别处更新，请重新载入后再修改。', 'Follow settings changed elsewhere; reload before editing.');
    default:
      return msg(`原生配置操作失败（${code ?? 'ERROR'}）。`, `Native configuration action failed (${code ?? 'ERROR'}).`);
  }
};

async function readStdin() {
  let body = '';
  process.stdin.setEncoding('utf8');
  for await (const chunk of process.stdin) {
    body += chunk;
    if (Buffer.byteLength(body) > 64 * 1024) throw nativeFault('NATIVE_FOLLOW_INVALID');
  }
  return body;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const parsed = parseCliLangArgs(process.argv.slice(2));
  const [action, file, extra] = parsed.args;
  await runWithLang(parsed.lang, async () => {
    try {
      if (parsed.invalid !== null) throw nativeFault('NATIVE_ACTION_UNKNOWN');
      if (action === 'follow-show') {
        const config = JSON.parse(await readFile(file, 'utf8'));
        const follow = followOf(config);
        process.stdout.write(JSON.stringify({ follow: follow ?? null, invalid: follow === undefined, version: followVersion(config) }) + '\n');
      } else if (action === 'follow-set') {
        let value;
        try { value = JSON.parse(await readStdin()); } catch { throw nativeFault('NATIVE_FOLLOW_INVALID'); }
        const saved = await saveFollow(file, value, extra);
        process.stdout.write(saved
          ? msg(
            `已设为跟随本机配置：${saved.home}${saved.profile ? `（profile ${saved.profile}）` : ''}。重启接收端后生效。\n`,
            `Following local setup: ${saved.home}${saved.profile ? ` (profile ${saved.profile})` : ''}. Restart the receiver to apply.\n`,
          )
          : msg('已停止跟随本机配置。重启接收端后生效。\n', 'Stopped following local setup. Restart the receiver to apply.\n'));
      } else if (action === 'normalize-sources' || action === 'normalize-models') {
        // Validates an adapter's stdout before it reaches the page.
        const value = JSON.parse(await readStdin());
        process.stdout.write(JSON.stringify(action === 'normalize-sources' ? { sources: normalizeSources(value) } : normalizeNativeModels(value)) + '\n');
      } else throw nativeFault('NATIVE_ACTION_UNKNOWN');
    } catch (error) {
      process.stderr.write(`${nativeMessage(error.code)}\n`);
      process.exitCode = error.status === 409 ? 2 : 1;
    }
  });
}
