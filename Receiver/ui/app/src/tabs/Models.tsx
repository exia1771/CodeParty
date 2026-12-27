import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { signal } from '@preact/signals';
import { draftFor, markDirty } from '../drafts.ts';
import { beginSave, canSave, editDraft, endSave, reloadDraft } from '../lib/draft.ts';
import {
  codexSpeedOptions, effortLabel, formToSettings, jsonToSettingsForm, MAX_MODELS, MAX_PRICES, modelEfforts, modelImportKey, modelLimits, newModelRow, newPriceRow,
  PRICE_FIELDS, priceFieldLabel, settingsKind, settingsProblems, settingsToJson, speedLabel, supportedSettings, unpricedModels, type ModelRow, type PriceRow, type SettingsForm,
} from '../lib/settings.ts';
import { EffortPicker } from '../components/EffortPicker.tsx';
import { SuggestionInput } from '../components/Picker.tsx';
import { Icon } from '../components/icons.tsx';
import { RestartNotice } from '../components/AppliedState.tsx';
import { Button, Field, IconButton, JsonEditor, Notice, SaveBar, Section, Segmented, Switch } from '../components/ui.tsx';
import { resolvedLang, t } from '../i18n.ts';
import { notify, run } from '../store.ts';
import type { Integration, Target } from '../types.ts';
import { ImportModels } from '../dialogs/ImportModels.tsx';
import { modelCatalogReader } from '../lib/native-model-catalog.ts';

const CURRENCIES = ['USD', 'CNY', 'EUR', 'JPY', 'GBP', 'HKD'];

type CatalogProps = { form: SettingsForm; update: (form: SettingsForm) => void };

function Pricing({ form, update, id, price }: CatalogProps & { id: string; price?: PriceRow }) {
  const lang = resolvedLang.value;
  const disabled = !price && (!id || form.prices.length >= MAX_PRICES);
  function edit(patch: (current: PriceRow) => PriceRow) {
    if (price) {
      update({ ...form, prices: form.prices.map(item => item === price ? patch(item) : item) });
    } else if (form.prices.length < MAX_PRICES) {
      update({ ...form, prices: [...form.prices, patch(newPriceRow(id, form.prices.at(-1)?.currency))] });
    } else priceLimit();
  }
  return <div class="price-fields">
    <Field label={t('币种', 'Currency')}>
      <SuggestionInput choices={CURRENCIES} value={price?.currency ?? ''} maxLength={3}
        label={id + t(' 币种', ' currency')} placeholder={price ? 'USD' : '—'} disabled={disabled}
        onValue={value => edit(item => ({ ...item, currency: value.toUpperCase() }))} />
    </Field>
    {PRICE_FIELDS.map(([field]) => {
      const label = priceFieldLabel(field, lang);
      return <Field key={field} label={label}>
        <input class="input mono num" inputMode="decimal" value={price?.amounts[field] ?? ''} maxLength={25} spellcheck={false}
          disabled={disabled} aria-label={t(`${id} ${label}每百万 Token 单价`, `${id} ${label} per 1M tokens`)} placeholder="—"
          onInput={event => edit(item => ({ ...item, amounts: { ...item.amounts, [field]: event.currentTarget.value } }))} />
      </Field>;
    })}
    {price && <Button size="sm" variant="ghost"
      aria-label={t(`移除 ${id || '这一行'} 的价格`, `Remove price for ${id || 'row'}`)}
      title={t('清除价格', 'Clear price')} onClick={() => update({ ...form, prices: form.prices.filter(item => item !== price) })}>
      {t('清除价格', 'Clear price')}
    </Button>}
  </div>;
}

function priceLimit() {
  notify(false, t('添加价格', 'Add Price'), t(`最多配置 ${MAX_PRICES} 组价格。`, `At most ${MAX_PRICES} price entries supported.`));
}

function Catalog({ form, update, codex, minimax, available, loading }: CatalogProps & {
  codex: boolean; minimax: boolean; available: Map<string, string[]>; loading: boolean;
}) {
  const focusNext = useRef<string | null>(null);
  const [editingPrice, setEditingPrice] = useState<string | null>(null);
  useEffect(() => {
    if (!focusNext.current) return;
    document.querySelector<HTMLInputElement>(`[data-model-row="${focusNext.current}"]`)?.focus();
    focusNext.current = null;
  });
  // Prices follow the ID in the native usage receipt, not the provider.
  // Preserve unmatched prices (including duplicates being corrected in JSON).
  const ids = new Set(form.models.map(row => row.model_id.trim()).filter(Boolean));
  const prices = new Map<string, PriceRow>();
  const standalone: PriceRow[] = [];
  for (const price of form.prices) {
    const id = price.model_id.trim();
    if (price.key !== editingPrice && ids.has(id) && !prices.has(id)) prices.set(id, price);
    else standalone.push(price);
  }
  const missing = unpricedModels(form);
  const addPrices = (ids: string[]) => {
    const room = MAX_PRICES - form.prices.length;
    if (room <= 0) return priceLimit();
    const added = ids.slice(0, room).map(id => newPriceRow(id, form.prices.at(-1)?.currency));
    if (!ids[0]) focusNext.current = added[0].key;
    update({ ...form, prices: [...form.prices, ...added] });
  };
  const insert = (index = form.models.length, source?: ModelRow) => {
    if (form.models.length >= MAX_MODELS) return notify(false, t('添加模型', 'Add Model'), t(`最多配置 ${MAX_MODELS} 个模型。`, `At most ${MAX_MODELS} models supported.`));
    const row = source ? { ...source, ...newModelRow(source.model_id + '-copy'), provider: source.provider } : newModelRow();
    const models = [...form.models];
    models.splice(index, 0, row);
    focusNext.current = row.key;
    update({ ...form, models });
  };

  return <>
    <div class="catalog">
      {form.models.map((row, index) => {
        const id = row.model_id.trim();
        const label = id || t(`第 ${index + 1} 行`, `Row ${index + 1}`);
        const limits = modelLimits(form, row);
        const choices = available.get(modelImportKey(row, form.dsh)) ?? [];
        const set = (patch: Partial<ModelRow>) => update({ ...form, models: form.models.map(item => item === row ? { ...row, ...patch } : item) });
        return <div class="catalog-row" key={row.key}>
          <div class={'model-fields' + (codex ? ' is-codex' : minimax ? ' is-minimax' : '')}>
            <Field label={t('模型 ID', 'Model ID')}>
              <input class="input mono" data-model-row={row.key} value={row.model_id} maxLength={512} spellcheck={false}
                aria-label={t(`模型 ID 第 ${index + 1} 行`, `Model ID row ${index + 1}`)} placeholder={form.dsh ? '["provider","model-id"]' : t('原生模型 ID', 'Native model ID')}
                onInput={event => set({ model_id: event.currentTarget.value })}
                onKeyDown={event => { if (event.key === 'Enter' && !event.isComposing) { event.preventDefault(); insert(index + 1); } }} />
            </Field>
            {codex && <Field label="Provider">
              <input class="input mono" value={row.provider} maxLength={128} spellcheck={false}
                aria-label={t(`Provider 第 ${index + 1} 行`, `Provider row ${index + 1}`)} placeholder={t('沿用原生', 'Native')}
                onInput={event => set({ provider: event.currentTarget.value })} />
            </Field>}
            {codex && (['contextWindowTokens', 'autoCompactTokenLimit'] as const).map(key => {
              const isWindow = key === 'contextWindowTokens';
              const title = isWindow ? t('上下文窗口', 'Context window') : t('自动压缩阈值', 'Auto-compact at');
              return <Field key={key} label={isWindow ? title : t('自动压缩阈值', 'Auto-compact')}>
                <input class="input mono" type="number" min={1} step={1} value={(isWindow ? limits.window : limits.compact) ?? ''}
                  aria-label={label + ' ' + title} placeholder={t('沿用原生', 'Native')}
                  onInput={event => set({ [key]: event.currentTarget.value ? event.currentTarget.valueAsNumber : null })} />
              </Field>;
            })}
            {minimax && <Field label={t('上下文窗口', 'Context window')}>
              <select class="input" value={limits.window ?? ''} aria-label={label + t(' 上下文窗口', ' Context window')}
                onChange={event => set({ contextWindowTokens: event.currentTarget.value ? Number(event.currentTarget.value) : null })}>
                <option value="1000000">1M</option><option value="400000">400K</option>
                <option value="">{t('沿用原生', 'Native')}</option>
                {limits.window != null && ![1_000_000, 400_000].includes(limits.window) &&
                  <option value={limits.window}>{limits.window.toLocaleString(resolvedLang.value)}</option>}
              </select>
            </Field>}
            <div class={'field' + (!row.noEffort && !row.efforts.length ? ' has-error' : '')}>
              <span class="field-label">{t('思考级别', 'Reasoning')}</span>
              <EffortPicker key={modelImportKey(row, form.dsh)} label={label + t(' 思考级别', ' reasoning levels')}
                choices={choices} loading={loading} selected={row.efforts.filter(level => choices.includes(level))}
                onChange={efforts => {
                  const reset = (form.dsh || !row.provider) && id === form.model.trim() && form.effort !== null && !efforts.includes(form.effort);
                  update({ ...form, effort: reset ? null : form.effort, models: form.models.map(item =>
                    item === row ? { ...row, efforts, noEffort: efforts.length === 0 } : item) });
                }} />
            </div>
          </div>
          <Pricing form={form} update={update} id={id} price={prices.get(id)} />
          <div class="catalog-tools">
            <IconButton icon="duplicate" size="sm" label={t('复制这一行', 'Duplicate row')} onClick={() => insert(index + 1, row)} />
            <IconButton icon="trash" size="sm" label={t(`移除 ${id || '这一行'}`, `Remove ${id || 'row'}`)}
              onClick={() => update({ ...form, models: form.models.filter(item => item !== row) })} />
          </div>
        </div>;
      })}
      {standalone.map((price, index) => <div class="catalog-row" key={price.key}>
        <div class="price-only">
          <Field label={t('模型 ID', 'Model ID')}>
            <SuggestionInput choices={[...ids]} rowKey={price.key} value={price.model_id} maxLength={512}
              label={t(`费用模型 ID 第 ${index + 1} 行`, `Price model ID row ${index + 1}`)}
              placeholder={t('原生回执中的模型 ID', 'Model ID from native receipt')}
              onFocus={() => setEditingPrice(price.key)} onBlur={() => setEditingPrice(null)}
              onValue={model_id => update({ ...form, prices: form.prices.map(item => item === price ? { ...item, model_id } : item) })} />
          </Field>
          <span class="tag">{t('仅计价', 'Pricing only')}</span>
        </div>
        <Pricing form={form} update={update} id={price.model_id} price={price} />
      </div>)}
    </div>
    <div class="table-foot">
      <Button icon="plus" size="sm" variant="plain" onClick={() => insert()}>{t('添加模型', 'Add Model')}</Button>
      <Button icon="plus" size="sm" variant="plain" onClick={() => addPrices([''])}>{t('仅添加价格', 'Add Price Only')}</Button>
      {missing.length > 0 && <Button size="sm" variant="plain" onClick={() => addPrices(missing)}>{t(`补齐价格行 (${missing.length})`, `Add missing prices (${missing.length})`)}</Button>}
      <span class="muted">{form.models.length}/{MAX_MODELS}</span>
    </div>
  </>;
}

export function Models({ integration, target }: { integration: Integration; target: Target }) {
  const lang = resolvedLang.value;
  const draftSignal = draftFor(target, 'settings', settingsKind, item => item.settings);
  const draft = draftSignal.value;
  const form = draft.form;
  const importedSpeed = form.importedSpeed;
  const [mode, setMode] = useState<'table' | 'json'>('table');
  const [jsonText, setJsonText] = useState('');
  const [jsonError, setJsonError] = useState<string | null>(null);
  const lastFromJson = useRef<SettingsForm | null>(null);
  const dsh = integration.name === 'dsh-acp';
  const codex = integration.name === 'codex-app-server';
  const minimax = integration.name === 'minimax-code';
  const canImport = integration.native?.includes('models') ?? false;
  // Share the native probe with Import. A different worker or follow source
  // gets a new reader, so a late response cannot replace its catalog.
  const { readCatalog, catalog } = useMemo(() => {
    const catalog = signal<Map<string, string[]> | null | undefined>(undefined);
    const read = modelCatalogReader(target.target, true);
    const readCatalog = async (refresh = false) => {
      try {
        const result = await read(refresh);
        catalog.value = result.ok && result.models ? modelEfforts(result.models, dsh) : null;
        return result;
      } catch (error) {
        catalog.value = null;
        throw error;
      }
    };
    return { readCatalog, catalog };
  }, [target.target, dsh, target.executable, target.mainPid, target.nativeFollow?.version]);
  useEffect(() => {
    if (canImport) void readCatalog().catch(() => {});
  }, [canImport, readCatalog]);
  const loading = canImport && catalog.value === undefined;
  const available = modelEfforts(draft.latest?.models ?? [], dsh);
  for (const [id, levels] of catalog.value ?? []) available.set(id, levels);
  const supported = supportedSettings(form, catalog.value);
  // Local defaults store only an ID. DSH encodes the provider in the ID itself.
  const localModels = form.models.filter(row => {
    const id = row.model_id.trim();
    return (dsh || !row.provider) && id && id.length <= (dsh || minimax ? 512 : 128)
      && !(integration.name === 'claude-code' && id === 'default');
  });
  const initialRow = localModels.find(row => row.model_id.trim() === form.model.trim());
  const initialEffort = supported.effort;
  const efforts = initialRow && !initialRow.noEffort
    ? (available.get(modelImportKey(initialRow, dsh)) ?? []).filter(level => initialRow.efforts.includes(level)) : [];
  // Use option indices so native inheritance (null) and DSH provider default ('') stay distinct.
  const effortOptions = [null, ...efforts];
  const missingModel = !!form.model && !initialRow;
  const missingEffort = initialEffort !== null && !efforts.includes(initialEffort);
  const problems = settingsProblems(form, lang);
  if (supported !== form) problems.push({ where: t('思考级别', 'Reasoning effort'),
    message: t('请移除模型不支持的级别', 'Remove unsupported levels') });
  const savedRow = draft.latest?.models?.find(row => (dsh || !row.provider) && row.model_id.trim() === draft.latest?.model);
  // Keep legacy defaults on unrelated edits, but don't save a newly orphaned selection.
  if (missingModel && (form.model !== draft.latest?.model || savedRow)) {
    problems.push({ where: t('初始模型', 'Initial model'), message: t('请重新选择模型或沿用原生配置', 'Choose a listed model or use the native default') });
  } else if (missingEffort && (form.model !== draft.latest?.model || initialEffort !== draft.latest?.reasoning_effort || savedRow?.reasoning_efforts.includes(initialEffort))) {
    problems.push({ where: t('思考级别', 'Reasoning effort'), message: t('请重新选择思考级别或沿用原生配置', 'Choose a listed effort or use the native default') });
  }
  const speedOptions = codex ? codexSpeedOptions(form) : [];
  const selectedSpeed = form.defaultSpeed === 'priority' ? 'fast' : form.defaultSpeed ?? '';
  const harness = dsh ? 'DSH' : integration.name === 'codex-app-server' ? 'Codex' : integration.name === 'claude-code' ? 'Claude Code' : integration.name === 'antigravity' ? 'Antigravity' : integration.name === 'minimax-code' ? 'MiniMax Code' : integration.name;
  const [importing, setImporting] = useState(false);
  const [saveError, setSaveError] = useState<string | null>(null);

  // Keep the JSON text in step with table edits and external reloads, but not with its own edits.
  useEffect(() => {
    if (mode !== 'json' || lastFromJson.current === form) return;
    setJsonText(settingsToJson(form));
    setJsonError(null);
  }, [form, mode]);

  const update = (next: SettingsForm) => { draftSignal.value = editDraft(draftSignal.value, next); markDirty(); };
  const save = async () => {
    if (!canSave(draftSignal.value) || problems.length) return;
    setSaveError(null);
    draftSignal.value = beginSave(draftSignal.value);
    const result = await run(t(`${target.target} 保存模型设置`, `Save model settings for ${target.target}`), '/api/settings',
      { target: target.target, settings: formToSettings(draftSignal.value.form), expectedVersion: draftSignal.value.baseline });
    draftSignal.value = endSave(settingsKind, draftSignal.value, Boolean(result?.ok));
    if (!result?.ok) setSaveError(result?.output || t('保存模型设置失败。', 'Saving model settings failed.'));
    markDirty();
  };
  const reload = () => { setSaveError(null); draftSignal.value = reloadDraft(settingsKind, draftSignal.value); markDirty(); };

  if (target.settings?.invalid) {
    return <div class="tab-body"><RestartNotice target={target} /><Notice tone="error" title={t('已保存的模型设置无法读取', 'Saved model settings cannot be read')}>{t(
      <>配置文件里的 models / prices 不合规。用 <code>codeparty-receiver {target.target} settings show</code> 查看并修正后刷新。</>,
      <>models / prices in config.json are invalid. Inspect with <code>codeparty-receiver {target.target} settings show</code>, fix, and refresh.</>,
    )}</Notice></div>;
  }
  return (
    <div class="tab-body has-savebar">
      <RestartNotice target={target} />
      <div class="tab-toolbar">
        {codex && mode === 'table' ? (
          <div class="model-global">
            <Switch label={t('并发思考摘要', 'Concurrent reasoning summaries')} checked={form.concurrentReasoningSummaries ?? false}
              onChange={checked => update({ ...form, concurrentReasoningSummaries: checked })} />
            <span class="field-hint">{t('适用于本实例的所有模型。开启后摘要可能延迟或缺失，旧版 Codex 沿用原有方式。', 'Applies to all models on this instance. Summaries may arrive late or be missing when enabled. Older Codex versions keep their original behavior.')}</span>
          </div>
        ) : <p class="muted">{t('导入后请保存设置，接收端会自动把模型目录同步到 Hub。', 'Save after importing; the receiver syncs the model catalog to Hub automatically.')}</p>}
        <Segmented label={t('编辑方式', 'Editor view')} value={mode} onChange={next => {
          if (next === 'json') { setJsonText(settingsToJson(form)); setJsonError(null); lastFromJson.current = null; }
          setMode(next);
        }} options={[{ value: 'table', label: t('表格', 'Table'), icon: 'table' }, { value: 'json', label: 'JSON', icon: 'braces' }]} />
      </div>

      {supported !== form && <Notice tone="warn" title={t('已隐藏原生模型不支持的思考级别', 'Unsupported reasoning levels are hidden')}>
        <Button size="sm" variant="plain" onClick={() => update(supported)}>{t('从草稿移除失效级别', 'Remove unsupported levels from draft')}</Button>
      </Notice>}
      {mode === 'json' ? (
        <Section title={t('模型设置 JSON', 'Model Settings JSON')} icon="braces" description={t(
          <>与 <code>codeparty-receiver {target.target} settings set</code> 读取的格式相同。可整段粘贴或批量修改。</>,
          <>Same JSON schema accepted by <code>codeparty-receiver {target.target} settings set</code>.</>,
        )}>
          <JsonEditor label={t('模型设置 JSON', 'Model Settings JSON')} value={jsonText} error={jsonError} onChange={text => {
            setJsonText(text);
            const parsed = jsonToSettingsForm(text, target.settings?.section ?? 'codex', lang);
            setJsonError(parsed.error ?? null);
            if (parsed.form) {
              if (importedSpeed && !importedSpeed.confirmed && parsed.form.serviceTier === form.serviceTier) {
                parsed.form.importedSpeed = importedSpeed;
              }
              lastFromJson.current = parsed.form;
              update(parsed.form);
            }
          }} />
        </Section>
      ) : (
        <>
          <details class="section section-details" open>
            <summary><Icon name="chevron" size={16} class="summary-chevron" />{t('本机初始配置', 'Local Initial Defaults')}</summary>
            <div class="form-grid">
              <Field label={t('模型', 'Model')}>
                <select class="input mono" aria-label={t('初始模型', 'Initial model')}
                  value={form.model.trim()}
                  onChange={event => {
                    const model = event.currentTarget.value;
                    const row = localModels.find(item => item.model_id.trim() === model);
                    const keepEffort = row && !row.noEffort && initialEffort !== null && row.efforts.includes(initialEffort)
                      && available.get(modelImportKey(row, dsh))?.includes(initialEffort);
                    update({ ...form, model, effort: keepEffort ? initialEffort : null });
                  }}>
                  <option value="">{t('沿用原生配置', 'Use native default')}</option>
                  {localModels.map(row => <option key={row.key} value={row.model_id.trim()}>{row.model_id.trim()}</option>)}
                  {missingModel && <option disabled value={form.model.trim()}>{form.model}{t('（不在可选模型中）', ' (unlisted)')}</option>}
                </select>
              </Field>
              <Field label={t('思考级别', 'Reasoning effort')}>
                <select class="input" aria-label={t('初始思考级别', 'Initial reasoning effort')} disabled={loading}
                  value={effortOptions.indexOf(initialEffort)}
                  onChange={event => update({ ...form, effort: effortOptions[event.currentTarget.selectedIndex] })}>
                  {effortOptions.map((level, index) => <option value={index}>
                    {level === null ? t('沿用原生配置', 'Use native default') : effortLabel(level, lang)}
                  </option>)}
                  {missingEffort && <option hidden disabled value={-1}>{t('未匹配', 'Unlisted')}</option>}
                </select>
              </Field>
              {codex && <Field label={t('默认速度', 'Default speed')}>
                <select class="input" aria-label={t('Codex 默认速度', 'Codex default speed')} value={selectedSpeed}
                  onChange={event => update({ ...form, defaultSpeed: event.currentTarget.value || null })}>
                  <option value="">{speedLabel(null, lang)}</option>
                  {speedOptions.map(tier => <option key={tier} value={tier}>{speedLabel(tier, lang)}</option>)}
                  {selectedSpeed && !speedOptions.includes(selectedSpeed) && <option value={selectedSpeed} disabled>
                    {speedLabel(selectedSpeed, lang)}{t('（未在导入目录中）', ' (not in imported catalog)')}
                  </option>}
                </select>
                <span class="field-hint">{speedOptions.length === 1
                  ? t('从 Codex 导入模型后可选该实例提供的加速档。', 'Import models from Codex to see speed tiers offered by this instance.')
                  : t('实际模型支持所选档位时才使用加速，否则用标准速度。', 'Uses the faster tier only when supported by the active model; otherwise Standard.')}</span>
                {selectedSpeed && selectedSpeed !== 'default' && <span class="field-hint">{t('加速可能增加额度消耗或费用。加速回合只统计用量，费用显示为未知。', 'Acceleration may cost more. Accelerated turns show usage with unknown cost.')}</span>}
                {form.serviceTier !== undefined && <span class="field-hint">{t('上次导入的原生默认速度', 'Last imported native default speed:')} {speedLabel(form.serviceTier, lang)}</span>}
              </Field>}
            </div>
          </details>

          <Section title={t('模型与单价', 'Models & Pricing')} icon="chip"
            actions={canImport ? <Button size="sm" variant="soft" icon="arrowDown" onClick={() => setImporting(true)}>{t(`从 ${harness} 导入`, `Import from ${harness}`)}</Button> : null}
            description={t('模型保存后同步到 Hub。单价按每百万 Token 估算，同名模型共用价格。', 'Saving syncs models to Hub. Prices are per million tokens and shared by model ID.')}>
            {catalog.value === null && <p class="field-hint">{t('原生目录读取失败，仅显示各模型已保存的级别。', 'Native catalog unavailable. Only saved levels for each model are shown.')}</p>}
            <Catalog form={form} update={update} codex={codex} minimax={minimax} available={available} loading={loading} />
            <details class="catalog-help">
              <summary>{t('模型与计价说明', 'Model and pricing details')}</summary>
              <p>{t('在模型 ID 中按 Enter 添加下一行。移除模型会保留价格，可单独清除。', 'Press Enter in a model ID to insert a row. Removing a model keeps its price until cleared separately.')}</p>
              <p>{t('输入仅计未缓存部分，输出含推理，缓存读写单独计价。留空表示未知，0 表示免费。各币种分开估算，不换汇。', 'Input excludes cached tokens. Output includes reasoning. Cache reads and writes are separate. Blank means unknown, 0 means free. Currencies are estimated separately.')}</p>
              {codex && <p>{t('窗口和压缩阈值以 Token 为单位，留空沿用原生配置。保存后空闲重启生效。', 'Window and compaction values are in tokens. Leave blank for native settings. Restart when idle to apply.')}</p>}
              {minimax && <p>{t('保存后空闲重启生效，仅应用模型支持的窗口档位。', 'Restart when idle to apply. Only windows supported by the selected model take effect.')}</p>}
              {integration.name === 'codex-app-server' && <p>{t('同名模型可分别填写不同 Provider；未支持 Provider 的 Hub 仅接收无 Provider 的模型项。', 'Same model ID may repeat under different Providers; legacy Hubs without Provider support receive entries without Provider only.')}</p>}
              {dsh && <p>{t(
                <>DSH 模型 ID 用原生配置值，例如 <code>["provider","model-id"]</code>；“提供方默认”表示显式使用模型提供方的默认级别。</>,
                <>DSH model IDs use native JSON form such as <code>["provider","model-id"]</code>; “Provider default” explicitly selects the provider’s default effort.</>,
              )}</p>}
            </details>
          </Section>
        </>
      )}

      {importing && <ImportModels readCatalog={readCatalog} harness={harness} form={form} onImport={update} onClose={() => setImporting(false)} />}
      {importedSpeed && <Section title={t('确认导入的默认速度', 'Confirm Imported Default Speed')} icon="check">
        <label class="field-hint">
          <input type="checkbox" checked={importedSpeed.confirmed} disabled={draft.saving || draft.conflict}
            onChange={event => update({ ...form, importedSpeed: { ...importedSpeed, confirmed: event.currentTarget.checked } })} />
          {t('同时保存 Codex 默认速度', 'Also save Codex default speed')} <strong>{speedLabel(importedSpeed.tier, lang)}</strong>
        </label>
        <p class="field-hint">{t('勾选后才会保存本次导入的默认速度。加速档可能增加额度消耗或费用。', 'Only saved when checked. Accelerated tiers may increase quota usage or cost.')}</p>
      </Section>}
      <SaveBar dirty={draft.dirty} conflict={draft.conflict} saving={draft.saving} problems={problems} error={saveError}
        onSave={save} onDiscard={reload} onReload={reload} note={t('默认设置和价格在接收端重启后生效', 'Defaults and prices take effect after receiver restart')} saveLabel={t('保存设置', 'Save Settings')} />
    </div>
  );
}
