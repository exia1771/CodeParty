import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { draftFor, markDirty } from '../drafts.ts';
import { beginSave, canSave, editDraft, endSave, reloadDraft } from '../lib/draft.ts';
import {
  codexSpeedOptions, effortColumns, effortLabel, formToSettings, jsonToSettingsForm, MAX_MODELS, MAX_PRICES, modelLimits, newModelRow, newPriceRow,
  PRICE_FIELDS, priceFieldLabel, settingsKind, settingsProblems, settingsToJson, speedLabel, unpricedModels, type ModelRow, type PriceRow, type SettingsForm,
} from '../lib/settings.ts';
import { Icon } from '../components/icons.tsx';
import { RestartNotice } from '../components/AppliedState.tsx';
import { Button, Field, IconButton, JsonEditor, Notice, SaveBar, Section, Segmented, Switch } from '../components/ui.tsx';
import { resolvedLang, t } from '../i18n.ts';
import { notify, run } from '../store.ts';
import type { Integration, Target } from '../types.ts';
import { ImportModels } from '../dialogs/ImportModels.tsx';
import { modelCatalogReader } from '../lib/native-model-catalog.ts';

const CURRENCIES = ['USD', 'CNY', 'EUR', 'JPY', 'GBP', 'HKD'];

function ContextCells({ form, row, index, codex, setRow }: {
  form: SettingsForm; row: ModelRow; index: number; codex: boolean;
  setRow: (key: string, patch: Partial<ModelRow>) => void;
}) {
  const limits = modelLimits(form, row);
  const label = row.model_id || t(`第 ${index + 1} 行`, `Row ${index + 1}`);
  if (codex) {
    return (['contextWindowTokens', 'autoCompactTokenLimit'] as const).map(key => {
      const isWindow = key === 'contextWindowTokens';
      return <td class="matrix-limit" key={key}>
        <input class="input mono" type="number" min={1} step={1} value={(isWindow ? limits.window : limits.compact) ?? ''}
          aria-label={`${label} ${isWindow ? t('上下文窗口', 'Context window') : t('自动压缩阈值', 'Auto-compact at')}`}
          placeholder={t('沿用原生', 'Native')}
          onInput={event => setRow(row.key, { [key]: event.currentTarget.value ? event.currentTarget.valueAsNumber : null })} />
      </td>;
    });
  }
  return <td class="matrix-limit">
    <select class="input" value={limits.window ?? ''} aria-label={`${label} ${t('上下文窗口', 'Context window')}`}
      onChange={event => setRow(row.key, { contextWindowTokens: event.currentTarget.value ? Number(event.currentTarget.value) : null })}>
      <option value="1000000">1M</option>
      <option value="400000">400K</option>
      <option value="">{t('沿用原生', 'Native')}</option>
      {limits.window != null && ![1_000_000, 400_000].includes(limits.window) &&
        <option value={limits.window}>{limits.window.toLocaleString(resolvedLang.value)}</option>}
    </select>
  </td>;
}

function Matrix({ form, update, codex, minimax }: {
  form: SettingsForm; update: (form: SettingsForm) => void; codex: boolean; minimax: boolean;
}) {
  const lang = resolvedLang.value;
  const columns = effortColumns(form);
  const [custom, setCustom] = useState('');
  const focusNext = useRef<string | null>(null);
  useEffect(() => {
    if (!focusNext.current) return;
    document.querySelector<HTMLInputElement>(`[data-model-row="${focusNext.current}"]`)?.focus();
    focusNext.current = null;
  });
  const setRow = (key: string, patch: Partial<ModelRow>) => update({ ...form, models: form.models.map(row => row.key === key ? { ...row, ...patch } : row) });
  const toggle = (row: ModelRow, effort: string) => setRow(row.key, {
    efforts: row.efforts.includes(effort) ? row.efforts.filter(item => item !== effort) : [...row.efforts, effort], noEffort: false,
  });
  const toggleColumn = (effort: string) => {
    const rows = form.models.filter(row => !row.noEffort);
    const all = rows.length > 0 && rows.every(row => row.efforts.includes(effort));
    update({ ...form, models: form.models.map(row => row.noEffort ? row : { ...row, efforts: all ? row.efforts.filter(item => item !== effort) : [...new Set([...row.efforts, effort])] }) });
  };
  const addRow = (after?: string) => {
    if (form.models.length >= MAX_MODELS) return notify(false, t('添加模型', 'Add Model'), t(`最多配置 ${MAX_MODELS} 个模型。`, `At most ${MAX_MODELS} models supported.`));
    const row = newModelRow('', ['medium']);
    const index = after ? form.models.findIndex(item => item.key === after) + 1 : form.models.length;
    const models = [...form.models];
    models.splice(index, 0, row);
    focusNext.current = row.key;
    update({ ...form, models });
  };
  const addColumn = () => {
    const value = custom.trim();
    if (!value || columns.includes(value)) { setCustom(''); return; }
    update({ ...form, extraEfforts: [...form.extraEfforts, value] });
    setCustom('');
  };

  if (form.models.length === 0) {
    return (
      <div class="empty-block">
        <Icon name="chip" size={28} />
        <p>{t('还没有提供给 Hub 的模型。添加后，Hub 好友设置里可以为这位好友选模型和思考级别。', 'No models exposed to Hub yet. Once added, Hub friend settings can select a model and reasoning effort.')}</p>
        <Button variant="primary" icon="plus" onClick={() => addRow()}>{t('添加第一个模型', 'Add First Model')}</Button>
      </div>
    );
  }
  return (
    <div class="matrix-wrap">
      <table class="matrix">
        <thead>
          <tr>
            {codex && <th class="matrix-provider">{t('Provider（可选）', 'Provider (opt.)')}</th>}
            <th class="matrix-model">{t('模型 ID', 'Model ID')}</th>
            {(codex || minimax) && <th class="matrix-limit">{t('上下文窗口', 'Context window')}</th>}
            {codex && <th class="matrix-limit">{t('自动压缩阈值', 'Auto-compact at')}</th>}
            <th class="matrix-none" title={t('这个模型没有可调的思考级别', 'No adjustable reasoning levels')}>{t('无级别', 'None')}</th>
            {columns.map(effort => (
              <th>
                <button type="button" class="matrix-col" title={t(`为全部模型切换 ${effortLabel(effort, lang)}`, `Toggle ${effortLabel(effort, lang)} for all models`)} onClick={() => toggleColumn(effort)}>{effortLabel(effort, lang)}</button>
              </th>
            ))}
            <th class="matrix-add">
              <input class="input input-sm mono" value={custom} placeholder={t('+ 级别', '+ level')} aria-label={t('添加自定义思考级别列', 'Add custom reasoning level column')} maxLength={64} spellcheck={false}
                onInput={event => setCustom((event.currentTarget as HTMLInputElement).value)}
                onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); addColumn(); } }} onBlur={addColumn} />
            </th>
            <th class="matrix-tools" aria-label={t('操作', 'Actions')} />
          </tr>
        </thead>
        <tbody>
          {form.models.map((row, index) => (
            <tr key={row.key} class={!row.noEffort && row.efforts.length === 0 ? 'is-invalid' : ''}>
              {codex && <td class="matrix-provider">
                <input class="input mono" value={row.provider} maxLength={128} spellcheck={false}
                  aria-label={t(`Provider 第 ${index + 1} 行`, `Provider row ${index + 1}`)} placeholder={t('沿用原生提供方', 'Native provider')}
                  onInput={event => setRow(row.key, { provider: (event.currentTarget as HTMLInputElement).value })} />
              </td>}
              <td class="matrix-model">
                <input class="input mono" data-model-row={row.key} value={row.model_id} maxLength={512} spellcheck={false}
                  aria-label={t(`模型 ID 第 ${index + 1} 行`, `Model ID row ${index + 1}`)} placeholder={form.dsh ? '["provider","model-id"]' : t('原生模型 ID', 'Native model ID')}
                  onInput={event => setRow(row.key, { model_id: (event.currentTarget as HTMLInputElement).value })}
                  onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); addRow(row.key); } }} />
              </td>
              {(codex || minimax) && <ContextCells form={form} row={row} index={index} codex={codex} setRow={setRow} />}
              <td class="matrix-none">
                <button type="button" class={`cell ${row.noEffort ? 'on' : ''}`} aria-pressed={row.noEffort} aria-label={t(`${row.model_id || `第 ${index + 1} 行`} 无可调思考级别`, `${row.model_id || `row ${index + 1}`} has no adjustable efforts`)}
                  onClick={() => setRow(row.key, { noEffort: !row.noEffort })}><Icon name={row.noEffort ? 'check' : 'dots'} size={14} /></button>
              </td>
              {columns.map(effort => {
                const on = !row.noEffort && row.efforts.includes(effort);
                return (
                  <td>
                    <button type="button" class={`cell ${on ? 'on' : ''}`} disabled={row.noEffort} aria-pressed={on}
                      aria-label={t(`${row.model_id || `第 ${index + 1} 行`} 允许 ${effortLabel(effort, lang)}`, `${row.model_id || `row ${index + 1}`} allow ${effortLabel(effort, lang)}`)} onClick={() => toggle(row, effort)}>
                      {on ? <Icon name="check" size={14} /> : null}
                    </button>
                  </td>
                );
              })}
              <td />
              <td class="matrix-tools">
                <IconButton icon="duplicate" size="sm" label={t('复制这一行', 'Duplicate row')} onClick={() => {
                  if (form.models.length >= MAX_MODELS) return notify(false, t('添加模型', 'Add Model'), t(`最多配置 ${MAX_MODELS} 个模型。`, `At most ${MAX_MODELS} models supported.`));
                  const copy = { ...row, key: newModelRow().key, model_id: `${row.model_id}-copy`, efforts: [...row.efforts] };
                  const models = [...form.models];
                  models.splice(index + 1, 0, copy);
                  focusNext.current = copy.key;
                  update({ ...form, models });
                }} />
                <IconButton icon="trash" size="sm" label={t(`移除 ${row.model_id || '这一行'}`, `Remove ${row.model_id || 'row'}`)} onClick={() => update({ ...form, models: form.models.filter(item => item.key !== row.key) })} />
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      <div class="table-foot">
        <Button icon="plus" size="sm" variant="plain" onClick={() => addRow()}>{t('添加模型', 'Add Model')}</Button>
        <span class="muted">{t(`在模型 ID 里按 Enter 添加下一行；点列名为全部模型切换该级别。${form.models.length}/${MAX_MODELS}`, `Press Enter in Model ID to add a row; click a column header to toggle all. ${form.models.length}/${MAX_MODELS}`)}</span>
      </div>
    </div>
  );
}

function Prices({ form, update }: { form: SettingsForm; update: (form: SettingsForm) => void }) {
  const lang = resolvedLang.value;
  const missing = unpricedModels(form);
  const setRow = (key: string, patch: Partial<PriceRow>) => update({ ...form, prices: form.prices.map(row => row.key === key ? { ...row, ...patch } : row) });
  const add = (ids: string[]) => {
    const room = MAX_PRICES - form.prices.length;
    if (room <= 0) return notify(false, t('添加价格', 'Add Price'), t(`最多配置 ${MAX_PRICES} 组价格。`, `At most ${MAX_PRICES} price entries supported.`));
    const currency = form.prices.at(-1)?.currency ?? '';
    update({ ...form, prices: [...form.prices, ...(ids.length ? ids : ['']).slice(0, room).map(id => newPriceRow(id, currency))] });
  };
  return (
    <>
      {form.prices.length > 0 && (
        <div class="grid-wrap">
          <table class="sheet">
            <thead>
              <tr>
                <th class="sheet-model">{t('模型 ID', 'Model ID')}</th>
                <th class="sheet-currency">{t('币种', 'Currency')}</th>
                {PRICE_FIELDS.map(([field]) => <th class="sheet-num">{priceFieldLabel(field, lang)}<span>{t('/百万', '/1M')}</span></th>)}
                <th aria-label={t('操作', 'Actions')} />
              </tr>
            </thead>
            <tbody>
              {form.prices.map((row, index) => (
                <tr key={row.key}>
                  <td class="sheet-model">
                    <input class="input mono" list="catalog-models" value={row.model_id} maxLength={512} spellcheck={false} aria-label={t(`费用模型 ID 第 ${index + 1} 行`, `Price model ID row ${index + 1}`)}
                      placeholder={t('与原生回执的模型 ID 一致', 'Exact model ID from native receipt')} onInput={event => setRow(row.key, { model_id: (event.currentTarget as HTMLInputElement).value })} />
                  </td>
                  <td class="sheet-currency">
                    <input class="input mono" list="currencies" value={row.currency} maxLength={3} spellcheck={false} aria-label={t(`币种第 ${index + 1} 行`, `Currency row ${index + 1}`)}
                      placeholder="USD" onInput={event => setRow(row.key, { currency: (event.currentTarget as HTMLInputElement).value.toUpperCase() })} />
                  </td>
                  {PRICE_FIELDS.map(([field]) => {
                    const label = priceFieldLabel(field, lang);
                    return (
                      <td class="sheet-num">
                        <input class="input mono num" inputMode="decimal" value={row.amounts[field]} maxLength={25} spellcheck={false}
                          aria-label={t(`第 ${index + 1} 行${label}每百万 Token 单价`, `Row ${index + 1} ${label} per 1M tokens`)} placeholder={t('未知', 'Unknown')}
                          onInput={event => setRow(row.key, { amounts: { ...row.amounts, [field]: (event.currentTarget as HTMLInputElement).value } })} />
                      </td>
                    );
                  })}
                  <td class="sheet-tools">
                    <IconButton icon="trash" size="sm" label={t(`移除 ${row.model_id || '这一行'} 的价格`, `Remove price for ${row.model_id || 'row'}`)} onClick={() => update({ ...form, prices: form.prices.filter(item => item.key !== row.key) })} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          <datalist id="currencies">{CURRENCIES.map(code => <option value={code} />)}</datalist>
        </div>
      )}
      <div class="table-foot">
        <Button icon="plus" size="sm" variant="plain" onClick={() => add([])}>{t('添加价格', 'Add Price')}</Button>
        {missing.length > 0 && <Button icon="sparkle" size="sm" variant="plain" onClick={() => add(missing)}>{t(`为目录里 ${missing.length} 个模型补上价格行`, `Add rows for ${missing.length} unpriced model(s)`)}</Button>}
        <span class="muted">{t('留空表示未知，0 表示免费；币种分开累计，不换汇。', 'Blank = unknown, 0 = free; currencies stay separate without conversion.')}</span>
      </div>
    </>
  );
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
  const problems = useMemo(() => settingsProblems(form, lang), [form, lang]);
  const dsh = integration.name === 'dsh-acp';
  const codex = integration.name === 'codex-app-server';
  const minimax = integration.name === 'minimax-code';
  const localModels = form.models.filter(row => !codex || !row.provider);
  const initialRow = localModels.find(row => row.model_id.trim() && row.model_id.trim() === form.model.trim());
  const initial = modelLimits(form, initialRow);
  const [customModel, setCustomModel] = useState(false);
  const chooseModel = (codex || minimax) && localModels.length > 0;
  const manual = customModel || Boolean(form.model && !initialRow);
  const formatLimit = (limit?: number | null) => limit == null ? t('沿用原生', 'Native') : limit.toLocaleString(lang);
  const speedOptions = codex ? codexSpeedOptions(form) : [];
  const selectedSpeed = form.defaultSpeed === 'priority' ? 'fast' : form.defaultSpeed ?? '';
  const canImport = integration.native?.includes('models') ?? false;
  const harness = dsh ? 'DSH' : integration.name === 'codex-app-server' ? 'Codex' : integration.name === 'claude-code' ? 'Claude Code' : integration.name === 'antigravity' ? 'Antigravity' : integration.name === 'minimax-code' ? 'MiniMax Code' : integration.name;
  const [importing, setImporting] = useState(false);
  const [saveError, setSaveError] = useState<string | null>(null);
  const readCatalog = useMemo(() => modelCatalogReader(target.target, dsh),
    [target.target, dsh, target.executable, target.mainPid, target.nativeFollow?.version]);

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
  const reload = () => { setCustomModel(false); setSaveError(null); draftSignal.value = reloadDraft(settingsKind, draftSignal.value); markDirty(); };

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
        <p class="muted">{t('导入后请保存设置，接收端会自动把模型目录同步到 Hub。', 'Save after importing; the receiver syncs the model catalog to Hub automatically.')}</p>
        <Segmented label={t('编辑方式', 'Editor view')} value={mode} onChange={next => {
          if (next === 'json') { setJsonText(settingsToJson(form)); setJsonError(null); lastFromJson.current = null; }
          setMode(next);
        }} options={[{ value: 'table', label: t('表格', 'Table'), icon: 'table' }, { value: 'json', label: 'JSON', icon: 'braces' }]} />
      </div>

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
          <Section title={t('提供给 Hub 的模型', 'Models Exposed to Hub')} icon="chip"
            actions={canImport ? <Button size="sm" variant="soft" icon="arrowDown" onClick={() => setImporting(true)}>{t(`从 ${harness} 导入`, `Import from ${harness}`)}</Button> : null}
            description={t('每行一个模型，勾选允许 Hub 选择的思考级别。Hub 每次选一个模型和一个级别，对这位好友的全部会话生效；能否应用以原生回执为准。', 'One model per row; check allowed reasoning efforts. Hub picks one model and effort per friend; native receipts confirm actual application.')}>
            <Matrix form={form} update={update} codex={codex} minimax={minimax} />
            {codex && <p class="field-hint">{t('窗口和压缩阈值以 Token 为单位，留空沿用原生配置。保存后空闲重启生效。', 'Window and compaction values are in tokens. Leave blank for native settings. Restart when idle to apply.')}</p>}
            {minimax && <p class="field-hint">{t('保存后空闲重启生效，仅应用模型支持的窗口档位。', 'Restart when idle to apply. Only windows supported by the selected model take effect.')}</p>}
            <datalist id="catalog-models">{form.models.map(row => row.model_id.trim()).filter(Boolean).map(id => <option value={id} />)}</datalist>
            {integration.name === 'codex-app-server' && <p class="field-hint">{t('同名模型可分别填写不同 Provider；未支持 Provider 的 Hub 仅接收无 Provider 的模型项。', 'Same model ID may repeat under different Providers; legacy Hubs without Provider support receive entries without Provider only.')}</p>}
            {dsh && <p class="field-hint">{t(
              <>DSH 模型 ID 用原生配置值，例如 <code>["provider","model-id"]</code>；“提供方默认”表示显式使用模型提供方的默认级别。</>,
              <>DSH model IDs use native JSON form such as <code>["provider","model-id"]</code>; “Provider default” explicitly selects the provider’s default effort.</>,
            )}</p>}
          </Section>

          <Section title={t('费用估算单价', 'Cost Estimate Pricing')}
            description={t('按模型 ID 配置每百万 Token 的单价。输入价用于未缓存部分，缓存读写分别计价，推理已含在输出里。这是展示估算，不是账单。', 'Per-million token pricing by model ID. Input applies to uncached tokens; cache reads/writes are billed separately; reasoning is included in output. Informational estimates only.')}>
            <Prices form={form} update={update} />
          </Section>

          <details class="section section-details" open={codex || minimax || undefined}>
            <summary><Icon name="chevron" size={16} class="summary-chevron" />{t('本机初始配置', 'Local Initial Defaults')}{!minimax && <span class="muted">{codex ? t(`默认速度 ${speedLabel(form.defaultSpeed ?? null, lang)}`, `Default speed: ${speedLabel(form.defaultSpeed ?? null, lang)}`) : t('Hub 还没为这位好友选择时使用', 'Used before Hub selects one for this friend')}</span>}</summary>
            <div class="form-grid">
              <Field label={t('模型', 'Model')} hint={!chooseModel && t('留空沿用原生配置', 'Leave blank to use native default')}>
                {chooseModel && <select class="input mono" aria-label={t('初始模型', 'Initial model')}
                  value={manual ? 'custom' : initialRow?.key ?? ''}
                  onChange={event => {
                    const key = event.currentTarget.value;
                    setCustomModel(key === 'custom');
                    if (key !== 'custom') update({ ...form, model: localModels.find(row => row.key === key)?.model_id.trim() ?? '' });
                  }}>
                  <option value="">{t('沿用原生配置', 'Use native default')}</option>
                  {localModels.filter(row => row.model_id.trim()).map(row => <option value={row.key}>{row.model_id.trim()}</option>)}
                  <option value="custom">{t('手动填写', 'Enter manually')}</option>
                </select>}
                {(!chooseModel || manual) && <input class="input mono" value={form.model} maxLength={dsh || minimax ? 512 : 128} spellcheck={false}
                  placeholder={dsh ? '["provider","model-id"]' : t('原生模型 ID', 'Native model ID')} onInput={event => update({ ...form, model: event.currentTarget.value })} />}
              </Field>
              <Field label={t('思考级别', 'Reasoning effort')}>
                <div class="inline-form">
                  <select class="input" value={form.effortMode} aria-label={t('思考级别选择方式', 'Reasoning effort mode')}
                    onChange={event => update({ ...form, effortMode: (event.currentTarget as HTMLSelectElement).value as SettingsForm['effortMode'] })}>
                    <option value="inherit">{t('沿用原生配置', 'Use native default')}</option>
                    {dsh && <option value="default">{t('模型提供方默认', 'Provider default')}</option>}
                    <option value="custom">{t('指定级别', 'Custom level')}</option>
                  </select>
                  {form.effortMode === 'custom' && (
                    <input class="input mono" value={form.effort} maxLength={dsh ? 128 : 64} placeholder={t('例如 high', 'e.g. high')} aria-label={t('指定思考级别', 'Custom reasoning effort')} spellcheck={false}
                      onInput={event => update({ ...form, effort: (event.currentTarget as HTMLInputElement).value })} />
                  )}
                </div>
              </Field>
              {(codex || minimax) && <Field label={t('上下文窗口', 'Context window')}>
                <output class="input mono model-reference">{formatLimit(initial.window)}</output>
              </Field>}
              {codex && <Field label={t('自动压缩阈值', 'Auto-compact at')}>
                <output class="input mono model-reference">{formatLimit(initial.compact)}</output>
              </Field>}
              {codex && <div class="field">
                <Switch label={t('并发思考摘要', 'Concurrent reasoning summaries')} checked={form.concurrentReasoningSummaries ?? false}
                  onChange={checked => update({ ...form, concurrentReasoningSummaries: checked })} />
                <span class="field-hint">{t('关闭时优先显示摘要。开启后摘要可能晚到或缺失。旧版不支持时沿用原有方式。', 'Off prioritizes summary visibility. When on, summaries may arrive late or be missing. Older versions without support keep their original behavior.')}</span>
              </div>}
              {codex && <Field label={t('默认速度', 'Default speed')} hint={t('保存并空闲重启后用于该实例的新回合。加速可能消耗更多额度或费用。', 'Used on new turns after saving and an idle restart. Faster tiers may consume more quota/cost.')}>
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
                {selectedSpeed && selectedSpeed !== 'default' && <span class="field-hint">{t('加速回合的费用会显示为未知，用量照常统计。', 'Cost on accelerated turns shows as unknown; token usage is still recorded.')}</span>}
                {form.serviceTier !== undefined && <span class="field-hint">{t('上次导入的原生默认速度', 'Last imported native default speed:')} {speedLabel(form.serviceTier, lang)}</span>}
              </Field>}
            </div>
          </details>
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
