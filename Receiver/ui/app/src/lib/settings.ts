// Model catalog, cost prices and the local initial model as an editable form, and back.
import type { ModelEntry, ModelSpeed, PriceEntry, Settings } from '../types.ts';
import type { DraftKind } from './draft.ts';
import { langMsg, type Lang } from './i18n.ts';

export const PRICE_FIELDS = [
  ['input_per_million', '输入'],
  ['output_per_million', '输出'],
  ['cache_read_per_million', '缓存读'],
  ['cache_write_per_million', '缓存写'],
] as const;
export type PriceField = typeof PRICE_FIELDS[number][0];

export function priceFieldLabel(field: PriceField, lang: Lang = 'zh-CN'): string {
  switch (field) {
    case 'input_per_million': return langMsg('输入', 'Input', lang);
    case 'output_per_million': return langMsg('输出', 'Output', lang);
    case 'cache_read_per_million': return langMsg('缓存读', 'Cache Read', lang);
    case 'cache_write_per_million': return langMsg('缓存写', 'Cache Write', lang);
  }
}

export interface ModelRow {
  key: string; provider: string; model_id: string; efforts: string[]; noEffort: boolean;
  contextWindowTokens?: number | null; autoCompactTokenLimit?: number | null;
}
export interface PriceRow { key: string; model_id: string; currency: string; amounts: Record<PriceField, string> }
export interface SettingsForm {
  dsh: boolean;
  model: string;
  /** null inherits the native setting. DSH uses '' for an explicit provider default. */
  effort: string | null;
  contextWindowTokens?: number | null;
  autoCompactTokenLimit?: number | null;
  models: ModelRow[];
  prices: PriceRow[];
  serviceTier?: string | null;
  defaultSpeed?: string | null;
  concurrentReasoningSummaries?: boolean;
  modelSpeeds?: ModelSpeed[];
  importedSpeed?: { tier: string | null; confirmed: boolean };
}

export interface SettingsPayload {
  model: string | null; reasoning_effort: string | null; models: ModelEntry[]; prices: PriceEntry[];
  context_window_tokens?: number | null;
  auto_compact_token_limit?: number | null;
  service_tier?: string | null; model_speeds?: ModelSpeed[]; default_speed?: string | null;
  concurrent_reasoning_summaries?: boolean;
}

export const MAX_MODELS = 32;
export const MAX_PRICES = 32;
const DECIMAL = /^\d{1,18}(\.\d{1,6})?$/;
const CURRENCY = /^[A-Z]{3}$/;
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/;

let counter = 0;
export const rowKey = () => `r${++counter}`;

export const effortLabel = (effort: string, lang: Lang = 'zh-CN') => effort === '' ? langMsg('提供方默认', 'Provider default', lang) : effort;
export function speedLabel(tier: string | null, lang: Lang = 'zh-CN'): string {
  if (tier === null) return langMsg('沿用原生默认', 'Use native default', lang);
  if (tier === 'default') return langMsg('标准', 'Standard', lang);
  return tier === 'priority' || tier === 'fast' ? 'Fast' : tier === 'ultrafast' ? 'Ultrafast' : tier;
}

export function codexSpeedOptions(form: SettingsForm): string[] {
  const modelIds = new Set(form.models.filter(item => !item.provider).map(item => item.model_id.trim()));
  const tiers = (form.modelSpeeds ?? []).filter(item => !item.provider && modelIds.has(item.model_id)).flatMap(item => item.service_tiers);
  return [...new Set(['default', ...tiers.map(tier => tier === 'priority' ? 'fast' : tier)])];
}

/** The native catalog is an upper bound, independent of the user's selected subset. */
export function modelEfforts(models: ModelEntry[], dsh: boolean) {
  return new Map(models.map(model => [modelImportKey(model, dsh),
    [...new Set(model.reasoning_efforts.filter(level => dsh || level !== ''))]]));
}

/** Only an exact native match can invalidate stored levels. A missing model
 * or failed probe is not evidence that an existing setting is unsupported. */
export function supportedSettings(form: SettingsForm, native?: Map<string, string[]> | null) {
  if (!native) return form;
  let changed = false;
  const models = form.models.map(row => {
    const choices = native.get(modelImportKey(row, form.dsh));
    if (!choices || row.noEffort) return row;
    const efforts = row.efforts.filter(level => choices.includes(level));
    if (efforts.length === row.efforts.length) return row;
    changed = true;
    return { ...row, efforts, noEffort: !efforts.length };
  });
  const initial = native.get(modelImportKey({ model_id: form.model }, form.dsh));
  const effort = initial && form.effort !== null && !initial.includes(form.effort) ? null : form.effort;
  return changed || effort !== form.effort ? { ...form, models, effort } : form;
}

export function newModelRow(model_id = '', efforts: string[] = []): ModelRow {
  return { key: rowKey(), provider: '', model_id, efforts, noEffort: efforts.length === 0 };
}

export function newPriceRow(model_id = '', currency = ''): PriceRow {
  return { key: rowKey(), model_id, currency, amounts: { input_per_million: '', output_per_million: '', cache_read_per_million: '', cache_write_per_million: '' } };
}

export function settingsToForm(settings: Settings | null): SettingsForm {
  const dsh = settings?.section === 'dsh';
  return {
    dsh,
    model: settings?.model ?? '',
    effort: settings?.reasoning_effort ?? null,
    contextWindowTokens: settings?.section === 'minimax' && settings.context_window_tokens === undefined
      ? 1_000_000 : settings?.context_window_tokens,
    autoCompactTokenLimit: settings?.auto_compact_token_limit,
    serviceTier: settings?.service_tier,
    defaultSpeed: settings?.default_speed,
    concurrentReasoningSummaries: settings?.concurrent_reasoning_summaries,
    modelSpeeds: settings?.model_speeds,
    models: (settings?.models ?? []).map(model => ({
      key: rowKey(), provider: model.provider ?? '', model_id: model.model_id,
      efforts: [...model.reasoning_efforts], noEffort: model.reasoning_efforts.length === 0,
      contextWindowTokens: model.context_window_tokens, autoCompactTokenLimit: model.auto_compact_token_limit,
    })),
    prices: (settings?.prices ?? []).map(price => ({
      key: rowKey(), model_id: price.model_id, currency: price.currency,
      amounts: Object.fromEntries(PRICE_FIELDS.map(([field]) => [field, price[field] ?? ''])) as Record<PriceField, string>,
    })),
  };
}

// Missing fields inherit existing instance defaults. Explicit null requests the native setting.
export function modelLimits(form: SettingsForm, row?: ModelRow) {
  return {
    window: row?.contextWindowTokens === undefined ? form.contextWindowTokens : row.contextWindowTokens,
    compact: row?.autoCompactTokenLimit === undefined ? form.autoCompactTokenLimit : row.autoCompactTokenLimit,
  };
}

export const settingsKind: DraftKind<Settings | null, SettingsForm> = {
  version: settings => settings?.version ?? null,
  toForm: settingsToForm,
};

export interface Problem { where: string; message: string }

function validTokenLimit(value: unknown): value is number | null | undefined {
  return value == null || (typeof value === 'number' && Number.isSafeInteger(value) && value > 0);
}

/** Problems a person can fix before saving; the server validates again either way. */
export function settingsProblems(form: SettingsForm, lang: Lang = 'zh-CN'): Problem[] {
  const problems: Problem[] = [];
  const ids = new Map<string, number>();
  form.models.forEach((row, index) => {
    const id = row.model_id.trim();
    const where = langMsg(`模型第 ${index + 1} 行`, `Model row ${index + 1}`, lang);
    const identity = JSON.stringify([row.provider || null, id]);
    if (row.provider && (!row.provider.trim() || row.provider.length > 128 || CONTROL.test(row.provider))) {
      problems.push({ where, message: langMsg('Provider 过长、为空白或含控制字符', 'Provider is too long, blank, or contains control characters', lang) });
    }
    if (!id) problems.push({ where, message: langMsg('模型 ID 不能为空', 'Model ID cannot be empty', lang) });
    else if (id.length > 512 || CONTROL.test(id)) problems.push({ where, message: langMsg('模型 ID 过长或含控制字符', 'Model ID is too long or contains control characters', lang) });
    else if (ids.has(identity)) problems.push({ where, message: langMsg(`与第 ${ids.get(identity)! + 1} 行重复`, `Duplicates row ${ids.get(identity)! + 1}`, lang) });
    else ids.set(identity, index);
    if (!validTokenLimit(row.contextWindowTokens) || !validTokenLimit(row.autoCompactTokenLimit)) {
      problems.push({ where, message: langMsg('Token 数应为正整数或留空', 'Use a positive whole token count or leave blank', lang) });
    }
    if (!row.noEffort && row.efforts.length === 0) problems.push({ where, message: langMsg('至少勾选一个级别，或标为无可调级别', 'Select at least one effort level or mark as no adjustable efforts', lang) });
    if (row.efforts.length > 16) problems.push({ where, message: langMsg('最多 16 个级别', 'At most 16 effort levels', lang) });
  });
  if (form.models.length > MAX_MODELS) problems.push({ where: langMsg('模型目录', 'Model catalog', lang), message: langMsg(`最多 ${MAX_MODELS} 个模型`, `At most ${MAX_MODELS} models`, lang) });
  const priced = new Set<string>();
  form.prices.forEach((row, index) => {
    const where = langMsg(`价格第 ${index + 1} 行`, `Price row ${index + 1}`, lang);
    const id = row.model_id.trim();
    if (!id) problems.push({ where, message: langMsg('模型 ID 不能为空', 'Model ID cannot be empty', lang) });
    else if (priced.has(id)) problems.push({ where, message: langMsg('同一模型只能有一组价格', 'Only one price entry per model', lang) });
    priced.add(id);
    if (!CURRENCY.test(row.currency.trim().toUpperCase())) problems.push({ where, message: langMsg('币种是三位字母代码，例如 USD', 'Currency must be a 3-letter code such as USD', lang) });
    for (const [field] of PRICE_FIELDS) {
      const value = row.amounts[field].trim();
      const label = priceFieldLabel(field, lang);
      if (value && !DECIMAL.test(value)) problems.push({ where, message: langMsg(`${label}单价应为非负小数（最多 6 位小数）`, `${label} unit price must be a non-negative decimal (up to 6 decimal places)`, lang) });
    }
  });
  if (form.prices.length > MAX_PRICES) problems.push({ where: langMsg('价格', 'Pricing', lang), message: langMsg(`最多 ${MAX_PRICES} 组价格`, `At most ${MAX_PRICES} price entries`, lang) });
  const tokenLimitMessage = langMsg('请输入正整数或留空', 'Enter a positive integer or leave blank', lang);
  if (!validTokenLimit(form.contextWindowTokens)) problems.push({ where: langMsg('上下文窗口', 'Context window', lang), message: tokenLimitMessage });
  if (!validTokenLimit(form.autoCompactTokenLimit)) problems.push({ where: langMsg('自动压缩阈值', 'Auto-compaction threshold', lang), message: tokenLimitMessage });
  return problems;
}

export function formToSettings(form: SettingsForm): SettingsPayload {
  const tier = form.importedSpeed?.confirmed ? form.importedSpeed.tier : form.serviceTier;
  const models = form.models.map(row => ({
    ...(row.provider ? { provider: row.provider } : {}), model_id: row.model_id.trim(), reasoning_efforts: row.noEffort ? [] : [...row.efforts],
    ...(row.contextWindowTokens !== undefined ? { context_window_tokens: row.contextWindowTokens } : {}),
    ...(row.autoCompactTokenLimit !== undefined ? { auto_compact_token_limit: row.autoCompactTokenLimit } : {}),
  }));
  const identities = new Set(models.map(model => modelImportKey(model, form.dsh)));
  return {
    model: form.model.trim() || null,
    reasoning_effort: form.effort,
    ...(form.contextWindowTokens !== undefined ? { context_window_tokens: form.contextWindowTokens } : {}),
    ...(form.autoCompactTokenLimit !== undefined ? { auto_compact_token_limit: form.autoCompactTokenLimit } : {}),
    models,
    ...(tier !== undefined ? { service_tier: tier } : {}),
    ...(form.defaultSpeed !== undefined ? { default_speed: form.defaultSpeed } : {}),
    ...(form.concurrentReasoningSummaries !== undefined ? { concurrent_reasoning_summaries: form.concurrentReasoningSummaries } : {}),
    ...(form.modelSpeeds !== undefined ? { model_speeds: form.modelSpeeds.filter(item => identities.has(modelImportKey(item, form.dsh))) } : {}),
    prices: form.prices.map(row => ({
      model_id: row.model_id.trim(),
      currency: row.currency.trim().toUpperCase(),
      ...Object.fromEntries(PRICE_FIELDS.map(([field]) => [field, row.amounts[field].trim() || null])),
    }) as PriceEntry),
  };
}

/** The raw-JSON editor's text for a form. */
export function settingsToJson(form: SettingsForm): string {
  return JSON.stringify(formToSettings(form), null, 2);
}

/** Parses the raw-JSON editor; the result replaces the form. */
export function jsonToSettingsForm(text: string, section: Settings['section'], lang: Lang = 'zh-CN'): { form?: SettingsForm; error?: string } {
  let value: unknown;
  try { value = JSON.parse(text); } catch (error) { return { error: langMsg(`JSON 格式有误：${(error as Error).message}`, `Invalid JSON: ${(error as Error).message}`, lang) }; }
  if (!value || typeof value !== 'object' || Array.isArray(value)) return { error: langMsg('顶层应是对象：{ "model", "reasoning_effort", "models", "prices" }', 'Top-level value must be an object: { "model", "reasoning_effort", "models", "prices" }', lang) };
  const raw = value as Record<string, unknown>;
  const allowed = ['model', 'reasoning_effort', 'models', 'prices'];
  if (section === 'codex') allowed.push('service_tier', 'model_speeds', 'default_speed', 'concurrent_reasoning_summaries', 'auto_compact_token_limit');
  if (section === 'codex' || section === 'minimax') allowed.push('context_window_tokens');
  const unknown = Object.keys(raw).filter(key => !allowed.includes(key));
  if (unknown.length) return { error: langMsg(`不认识的字段：${unknown.join('、')}`, `Unknown fields: ${unknown.join(', ')}`, lang) };
  if (raw.model !== undefined && raw.model !== null && typeof raw.model !== 'string') return { error: langMsg('model 应是文本或 null', 'model must be a string or null', lang) };
  if (raw.reasoning_effort !== undefined && raw.reasoning_effort !== null && typeof raw.reasoning_effort !== 'string') return { error: langMsg('reasoning_effort 应是文本或 null', 'reasoning_effort must be a string or null', lang) };
  const contextWindow = raw.context_window_tokens;
  if (!validTokenLimit(contextWindow)) {
    return { error: langMsg('context_window_tokens 应是正整数或 null', 'context_window_tokens must be a positive integer or null', lang) };
  }
  const autoCompactLimit = raw.auto_compact_token_limit;
  if (!validTokenLimit(autoCompactLimit)) {
    return { error: langMsg('auto_compact_token_limit 应是正整数或 null', 'auto_compact_token_limit must be a positive integer or null', lang) };
  }
  const models = raw.models ?? [];
  const prices = raw.prices ?? [];
  if (!Array.isArray(models) || !models.every(item => item && typeof item.model_id === 'string' && (item.provider == null || typeof item.provider === 'string') && Array.isArray(item.reasoning_efforts) && item.reasoning_efforts.every((e: unknown) => typeof e === 'string'))) {
    return { error: langMsg('models 应是 [{ "model_id": "…", "reasoning_efforts": ["…"] }] 数组', 'models must be an array of { "model_id": "…", "reasoning_efforts": ["…"] }', lang) };
  }
  for (const row of models) {
    for (const key of ['context_window_tokens', 'auto_compact_token_limit']) {
      if (key in row && (!allowed.includes(key) || !validTokenLimit(row[key]))) {
        return { error: langMsg(`模型的 ${key} 无效或当前接收端不支持`, `Invalid or unsupported model field ${key}`, lang) };
      }
    }
  }
  if (!Array.isArray(prices) || !prices.every(item => item && typeof item.model_id === 'string')) {
    return { error: langMsg('prices 应是 [{ "model_id": "…", "currency": "USD", … }] 数组', 'prices must be an array of { "model_id": "…", "currency": "USD", … }', lang) };
  }
  if (raw.service_tier != null && typeof raw.service_tier !== 'string') return { error: langMsg('service_tier 应是文本或 null', 'service_tier must be a string or null', lang) };
  if (raw.default_speed != null && (typeof raw.default_speed !== 'string' || !raw.default_speed
    || raw.default_speed !== raw.default_speed.trim() || raw.default_speed.length > 64 || CONTROL.test(raw.default_speed))) {
    return { error: langMsg('default_speed 应是有效的速度档位或 null', 'default_speed must be a valid speed tier or null', lang) };
  }
  if (raw.concurrent_reasoning_summaries !== undefined && typeof raw.concurrent_reasoning_summaries !== 'boolean') {
    return { error: langMsg('concurrent_reasoning_summaries 应为 true 或 false', 'concurrent_reasoning_summaries must be true or false', lang) };
  }
  const speeds = raw.model_speeds;
  if (speeds !== undefined && (!Array.isArray(speeds) || !speeds.every(item => item && typeof item.model_id === 'string'
    && (item.provider == null || typeof item.provider === 'string') && Array.isArray(item.service_tiers)
    && item.service_tiers.every((tier: unknown) => typeof tier === 'string')
    && (item.default_service_tier == null || typeof item.default_service_tier === 'string')))) {
    return { error: langMsg('model_speeds 应是包含 model_id 和 service_tiers 的数组', 'model_speeds must be an array containing model_id and service_tiers', lang) };
  }
  const settings: Settings = {
    section, version: null,
    model: (raw.model as string | null | undefined) ?? null,
    reasoning_effort: (raw.reasoning_effort as string | null | undefined) ?? null,
    context_window_tokens: contextWindow,
    auto_compact_token_limit: autoCompactLimit,
    models: models as ModelEntry[],
    service_tier: raw.service_tier as string | null | undefined,
    default_speed: raw.default_speed as string | null | undefined,
    concurrent_reasoning_summaries: raw.concurrent_reasoning_summaries,
    model_speeds: speeds as ModelSpeed[] | undefined,
    prices: (prices as Partial<PriceEntry>[]).map(item => ({
      model_id: item.model_id!, currency: typeof item.currency === 'string' ? item.currency : '',
      ...Object.fromEntries(PRICE_FIELDS.map(([field]) => [field, item[field] == null ? null : String(item[field])])),
    }) as PriceEntry),
  };
  return { form: settingsToForm(settings) };
}

/** Catalog models that have no price row yet, to add in one click. */
export function unpricedModels(form: SettingsForm): string[] {
  const priced = new Set(form.prices.map(row => row.model_id.trim()));
  return [...new Set(form.models.map(row => row.model_id.trim()).filter(id => id && !priced.has(id)))];
}

// ----- importing what the Harness offers (common/native-harness.mjs "models") -------------------
export interface NativeModel extends ModelEntry, Partial<Pick<ModelSpeed, 'service_tiers' | 'default_service_tier'>> {
  display_name: string; provider: string | null; current?: boolean; hidden?: boolean;
}
/** DSH's model ID already encodes its provider; Codex has a separate provider field. */
export function modelImportKey(model: { model_id: string; provider?: string | null }, dsh: boolean): string {
  return dsh ? model.model_id.trim() : JSON.stringify([model.provider || null, model.model_id.trim()]);
}
export interface ImportChoice {
  /** modelImportKey values to add (or, with `overwrite`, to refresh). */
  selected: string[];
  /** Replace the reasoning levels of models already in the catalog with the Harness's. */
  overwrite: boolean;
  /** Remove catalog models the Harness no longer offers. */
  removeMissing: boolean;
  serviceTier?: string | null;
}

/** Catalog models the Harness does not offer (typos, retired or unconfigured models). */
export function missingFromNative(form: SettingsForm, offered: NativeModel[]): string[] {
  const ids = new Set(offered.map(model => modelImportKey(model, form.dsh)));
  return form.models.filter(row => row.model_id.trim() && !ids.has(modelImportKey(row, form.dsh)))
    .map(row => !form.dsh && row.provider ? `${row.provider} · ${row.model_id.trim()}` : row.model_id.trim());
}

/** Applies an import to the draft: the new form and how many rows were added, updated, removed or skipped. */
export function mergeImported(form: SettingsForm, offered: NativeModel[], choice: ImportChoice) {
  const identity = (model: { model_id: string; provider?: string | null }) => modelImportKey(model, form.dsh);
  const byId = new Map(offered.map(model => [identity(model), model]));
  const selected = new Set(choice.selected.filter(id => byId.has(id)));
  let updated = 0;
  const kept = form.models.filter(row => !choice.removeMissing || !row.model_id.trim() || byId.has(identity(row))).map(row => {
    const key = identity(row);
    const native = byId.get(key);
    if (!native || !selected.has(key) || !choice.overwrite) return row;
    const efforts = row.noEffort ? [] : row.efforts;
    if (efforts.length === native.reasoning_efforts.length && efforts.every(effort => native.reasoning_efforts.includes(effort))) return row;
    updated++;
    return { ...row, efforts: [...native.reasoning_efforts], noEffort: native.reasoning_efforts.length === 0 };
  });
  const models = [...kept];
  const present = new Set(models.map(identity));
  let added = 0;
  let skipped = 0;
  for (const id of selected) {
    if (present.has(id)) continue;
    if (models.length >= MAX_MODELS) { skipped++; continue; }
    const native = byId.get(id)!;
    models.push({ ...newModelRow(native.model_id, [...native.reasoning_efforts]), provider: form.dsh ? '' : native.provider ?? '' });
    present.add(id);
    added++;
  }
  const speeds = new Map(form.modelSpeeds?.map(speed => [identity(speed), speed]));
  let speedsUpdated = 0;
  for (const id of selected) {
    const native = byId.get(id)!;
    if (!present.has(id) || native.service_tiers === undefined) continue;
    const previous = speeds.get(id);
    const tiers = [...native.service_tiers].sort();
    const defaultTier = native.default_service_tier === undefined ? previous?.default_service_tier : native.default_service_tier;
    if (previous && previous.default_service_tier === defaultTier
      && previous.service_tiers.length === tiers.length && tiers.every(tier => previous.service_tiers.includes(tier))) continue;
    speeds.set(id, {
      ...(native.provider ? { provider: native.provider } : {}),
      model_id: native.model_id,
      service_tiers: tiers,
      ...(defaultTier !== undefined ? { default_service_tier: defaultTier } : {}),
    });
    speedsUpdated++;
  }
  let importedSpeed = form.importedSpeed;
  if (choice.serviceTier !== undefined) {
    if (choice.serviceTier === form.serviceTier) importedSpeed = undefined;
    else if (choice.serviceTier !== importedSpeed?.tier) importedSpeed = { tier: choice.serviceTier, confirmed: false };
  }
  return {
    form: { ...form, models, importedSpeed,
      modelSpeeds: form.modelSpeeds !== undefined || speeds.size > 0 ? [...speeds.values()].filter(speed => present.has(identity(speed))) : undefined },
    added, updated, removed: form.models.length - kept.length, skipped,
    speedsUpdated, defaultSpeedChanged: importedSpeed !== form.importedSpeed,
  };
}
