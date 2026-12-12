// The editable, non-secret part of an instance's configuration. Saving never restarts it.
import { open, readFile, rename, unlink } from 'node:fs/promises';
import { randomUUID } from 'node:crypto';
import { createHash } from 'node:crypto';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { normalizePrices } from './cost-estimates.mjs';
import { msg, parseCliLangArgs, runWithLang } from './locale.mjs';
import { validServiceTier, validServiceTiers } from './native-harness.mjs';

function invalid() {
  throw Object.assign(new Error(msg(
    '模型或费用设置无效，请检查模型 ID、思考级别、上下文窗口、自动压缩阈值、速度档位、币种、单价及重复项。',
    'Invalid model or pricing settings. Check model IDs, reasoning efforts, context limits, speeds, currency, prices, and duplicates.',
  )), { status: 400 });
}

function tokenLimits(value, section) {
  const limits = {};
  for (const key of tokenLimitFields(section)) {
    const limit = value[key];
    if (limit === undefined) continue;
    if (limit !== null && (!Number.isSafeInteger(limit) || limit <= 0)) invalid();
    limits[key] = limit;
  }
  return limits;
}

export function normalizeModels(models, section) {
  const fields = ['provider', 'model_id', 'reasoning_efforts', ...tokenLimitFields(section)];
  if (!Array.isArray(models) || models.length > 32) invalid();
  const seen = new Set();
  return models.map(item => {
    if (!item || typeof item !== 'object' || Array.isArray(item)
        || Object.keys(item).some(key => !fields.includes(key))
        || typeof item.model_id !== 'string' || !item.model_id.trim() || item.model_id.length > 512
        || /[\u0000-\u001f\u007f-\u009f]/.test(item.model_id) || !item.model_id.isWellFormed()
        || !Array.isArray(item.reasoning_efforts) || item.reasoning_efforts.length > 16) invalid();
    const provider = item.provider ?? null;
    if (provider !== null && (typeof provider !== 'string' || !provider.trim() || provider.length > 128
      || /[\u0000-\u001f\u007f-\u009f]/.test(provider) || !provider.isWellFormed())) invalid();
    const identity = JSON.stringify([provider, item.model_id]);
    if (seen.has(identity)) invalid();
    seen.add(identity);
    const efforts = new Set();
    for (const effort of item.reasoning_efforts) {
      if (typeof effort !== 'string' || effort.length > 64 || /[\u0000-\u001f\u007f-\u009f]/.test(effort)
          || !effort.isWellFormed() || efforts.has(effort)) invalid();
      efforts.add(effort);
    }
    return { ...(provider !== null ? { provider } : {}), model_id: item.model_id, reasoning_efforts: [...efforts].sort(), ...tokenLimits(item, section) };
  }).sort((a, b) => {
    if (a.provider !== b.provider) {
      if (a.provider === undefined) return -1;
      if (b.provider === undefined) return 1;
      return a.provider < b.provider ? -1 : 1;
    }
    return a.model_id < b.model_id ? -1 : a.model_id > b.model_id ? 1 : 0;
  });
}

export const selectableServiceTier = tier => tier === 'default' || tier === 'fast' || tier === 'ultrafast';

/** The configured allowlist and the observed native speed options have separate sources. */
export function catalogOf(models, nativeSpeeds = null) {
  // Per-model context limits belong to the local runtime, never the Hub catalog or its hash.
  const normalized = normalizeModels(models.map(({ context_window_tokens, auto_compact_token_limit, ...choice }) => choice));
  const speedBilling = ['chatgpt', 'api'].includes(nativeSpeeds?.speed_billing) ? nativeSpeeds.speed_billing : null;
  const speedModels = new Map((nativeSpeeds?.models ?? []).map(item => [item.model_id, item]));
  const published = normalized.map(model => {
    if (typeof nativeSpeeds?.provider !== 'string' || model.provider && model.provider !== nativeSpeeds.provider) return model;
    const evidence = speedModels.get(model.model_id);
    if (!evidence || !Array.isArray(evidence.service_tiers)) return model;
    const serviceTiers = [...new Set(evidence.service_tiers.filter(tier => tier === 'fast' || tier === 'ultrafast'))].sort();
    if (serviceTiers.length === 0) return model;
    const declared = evidence.default_service_tier;
    return { ...model, service_tiers: serviceTiers,
      ...(declared === 'default' || serviceTiers.includes(declared) ? { default_service_tier: declared } : {}) };
  });
  const sized = value => `${Buffer.byteLength(value, 'utf8')}:${value}`;
  const providers = normalized.some(model => model.provider !== undefined);
  const speeds = published.some(model => model.service_tiers?.length);
  let canonical = speeds ? `receiver-model-settings-v3\n${sized(speedBilling ?? '')}${published.length}:`
    : `receiver-model-settings-v${providers ? 2 : 1}\n${normalized.length}:`;
  for (const model of published) {
    canonical += (providers || speeds ? sized(model.provider ?? '') : '')
      + `${sized(model.model_id)}${model.reasoning_efforts.length}:` + model.reasoning_efforts.map(sized).join('');
    if (speeds) {
      const tiers = model.service_tiers ?? [];
      canonical += `${tiers.length}:` + tiers.map(sized).join('') + sized(model.default_service_tier ?? '');
    }
  }
  return { version: createHash('sha256').update(canonical).digest('hex'), models: published,
    ...(speeds && speedBilling ? { speed_billing: speedBilling } : {}) };
}

function normalizeModelSpeeds(speeds) {
  if (!Array.isArray(speeds) || speeds.length > 32) invalid();
  const speedsByModel = new Map();
  const models = speeds.map(item => {
    if (!item || typeof item !== 'object' || Array.isArray(item)
        || Object.keys(item).some(key => !['provider', 'model_id', 'service_tiers', 'default_service_tier'].includes(key))
        || !validServiceTiers(item.service_tiers)) invalid();
    const tier = item.default_service_tier;
    if (tier !== undefined && tier !== null && !validServiceTier(tier)) invalid();
    const { provider, model_id, service_tiers } = item;
    speedsByModel.set(JSON.stringify([provider ?? null, model_id]), {
      service_tiers: [...new Set(service_tiers)].sort(),
      ...(tier !== undefined ? { default_service_tier: tier } : {}),
    });
    return { provider, model_id, reasoning_efforts: [] };
  });
  return normalizeModels(models).map(({ provider, model_id }) => ({
    ...(provider !== undefined ? { provider } : {}), model_id,
    ...speedsByModel.get(JSON.stringify([provider ?? null, model_id])),
  }));
}

function tokenLimitFields(section) {
  if (section === 'codex') return ['context_window_tokens', 'auto_compact_token_limit'];
  return section === 'minimax' ? ['context_window_tokens'] : [];
}

function optionalSettingsFields(section) {
  const limits = tokenLimitFields(section);
  return section === 'codex' ? ['service_tier', 'model_speeds', 'default_speed', 'concurrent_reasoning_summaries', ...limits] : limits;
}

function savedOptionalSettings(values, section) {
  return Object.fromEntries(optionalSettingsFields(section)
    .filter(key => values?.[key] !== undefined).map(key => [key, values[key]]));
}

export function validateSettings(value, section) {
  const allowed = ['model', 'reasoning_effort', 'models', 'prices', ...optionalSettingsFields(section)];
  if (!['codex', 'dsh', 'claude', 'antigravity', 'minimax'].includes(section) || !value || typeof value !== 'object' || Array.isArray(value)
      || Object.keys(value).some(key => !allowed.includes(key))
      || !Object.hasOwn(value, 'model') || !Object.hasOwn(value, 'reasoning_effort')) invalid();
  const result = {};
  for (const key of ['model', 'reasoning_effort']) {
    const text = value[key];
    const maximum = ['dsh', 'minimax'].includes(section) ? (key === 'model' ? 512 : 128) : (key === 'model' ? 128 : 64);
    if (text !== null && (typeof text !== 'string' || text.length > maximum
        || /[\u0000-\u001f\u007f-\u009f]/.test(text) || !text.isWellFormed() || text !== text.trim()
        || (!text && !(section === 'dsh' && key === 'reasoning_effort')))) invalid();
    // Claude Code: an unset model is its own default; the literal alias is refused by claude-code/src/config.mjs.
    if (section === 'claude' && key === 'model' && text === 'default') invalid();
    result[key] = text;
  }
  if (value.models !== undefined) result.models = normalizeModels(value.models, section);
  if (value.prices !== undefined) {
    try { result.prices = normalizePrices(value.prices); } catch { invalid(); }
  }
  if (value.service_tier !== undefined) {
    if (value.service_tier !== null && !validServiceTier(value.service_tier)) invalid();
    result.service_tier = value.service_tier;
  }
  if (value.model_speeds !== undefined) result.model_speeds = normalizeModelSpeeds(value.model_speeds);
  if (value.concurrent_reasoning_summaries !== undefined) {
    if (typeof value.concurrent_reasoning_summaries !== 'boolean') invalid();
    result.concurrent_reasoning_summaries = value.concurrent_reasoning_summaries;
  }
  if (value.default_speed !== undefined) {
    if (value.default_speed !== null && !validServiceTier(value.default_speed)) invalid();
    result.default_speed = value.default_speed;
  }
  return { ...result, ...tokenLimits(value, section) };
}

export function configuredSettings(config, section) {
  if (!config || !Object.hasOwn(config, section)) invalid();
  const values = config[section];
  return validateSettings({ model: values?.model ?? null, reasoning_effort: values?.reasoning_effort ?? null,
    ...savedOptionalSettings(values, section),
    ...(config.models !== undefined ? { models: config.models } : {}),
    ...(config.prices !== undefined ? { prices: config.prices } : {}) }, section);
}

// Hash only editable settings; unrelated credential/transport edits do not create
// a false conflict. Invalid editable values still have a version so the UI can
// explicitly repair them without overwriting an intervening repair.
export function settingsVersion(config, section) {
  const value = { model: config?.[section]?.model ?? null, reasoning_effort: config?.[section]?.reasoning_effort ?? null,
    models: config?.models ?? [], prices: config?.prices ?? [],
    ...savedOptionalSettings(config?.[section], section) };
  try { value.models = normalizeModels(value.models, section); } catch { /* hash the invalid stored value */ }
  try { value.prices = normalizePrices(value.prices); } catch { /* hash the invalid stored value */ }
  if (value.model_speeds !== undefined) {
    try { value.model_speeds = normalizeModelSpeeds(value.model_speeds); } catch { /* hash the invalid stored value */ }
  }
  return createHash('sha256').update(JSON.stringify(value)).digest('hex');
}

export async function saveSettings(file, section, values, expectedVersion) {
  const settings = validateSettings(values, section);
  if (expectedVersion !== undefined && (typeof expectedVersion !== 'string' || !/^[a-f0-9]{64}$/.test(expectedVersion))) invalid();
  const lockFile = `${file}.settings.lock`;
  let lock;
  try { lock = await open(lockFile, 'wx', 0o600); }
  catch (error) {
    if (error.code !== 'EEXIST') throw error;
    throw Object.assign(new Error(msg('模型设置正在保存，请稍后重新载入。', 'Model settings are being saved; reload later.')), { status: 409 });
  }
  const temporary = `${file}.${randomUUID()}.tmp`;
  try {
    const config = JSON.parse(await readFile(file, 'utf8'));
    if (!config[section] || typeof config[section] !== 'object' || Array.isArray(config[section])) invalid();
    if (expectedVersion !== undefined && settingsVersion(config, section) !== expectedVersion) {
      throw Object.assign(new Error(msg('模型设置已在别处更新，请重新载入已保存配置后再修改。', 'Model settings changed elsewhere; reload saved configuration before editing.')), { status: 409 });
    }
    const { models, prices, ...defaults } = settings;
    Object.assign(config[section], defaults);
    if (models !== undefined) config.models = models;
    if (prices !== undefined) config.prices = prices;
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
  return settings;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const parsed = parseCliLangArgs(process.argv.slice(2));
  const [action, file, section, expectedVersion] = parsed.args;
  await runWithLang(parsed.lang, async () => {
    try {
      if (parsed.invalid !== null) invalid();
      if (action === 'show') {
        const config = JSON.parse(await readFile(file, 'utf8'));
        process.stdout.write(JSON.stringify({ ...configuredSettings(config, section), version: settingsVersion(config, section) }) + '\n');
      } else if (action === 'set') {
        // Limit stdin and never print user-supplied values or the surrounding configuration.
        let body = '';
        process.stdin.setEncoding('utf8'); // Preserve multibyte characters split between pipe chunks.
        for await (const chunk of process.stdin) {
          body += chunk;
          if (Buffer.byteLength(body) > 256 * 1024) invalid();
        }
        await saveSettings(file, section, JSON.parse(body), expectedVersion);
        process.stdout.write(msg(
          '模型与费用设置已保存。在线接收端将在下次同步时向 Hub 上报模型目录。默认设置和价格在空闲重启后生效，历史估算保留当时的价格版本。\n',
          'Model and pricing settings saved. Online receivers will report the catalog on the next sync. Defaults and prices take effect after an idle restart; historical estimates keep their recorded rate version.\n',
        ));
      } else invalid();
    } catch (error) {
      process.stderr.write(error.status === 409
        ? `${error.message}\n`
        : msg(
          '无法读取或保存模型设置，请检查模型设置格式与配置文件权限。\n',
          'Could not read or save model settings; check configuration format and file permissions.\n',
        ));
      process.exitCode = error.status === 409 ? 2 : 1;
    }
  });
}
