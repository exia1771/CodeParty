import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { draftFor, markDirty } from '../drafts.ts';
import { beginSave, canSave, editDraft, endSave, reloadDraft } from '../lib/draft.ts';
import {
  codexSpeedOptions, effortColumns, effortLabel, formToSettings, jsonToSettingsForm, MAX_MODELS, MAX_PRICES, newModelRow, newPriceRow,
  PRICE_FIELDS, settingsKind, settingsProblems, settingsToJson, speedLabel, unpricedModels, type ModelRow, type PriceRow, type SettingsForm,
} from '../lib/settings.ts';
import { Icon } from '../components/icons.tsx';
import { Button, Field, IconButton, JsonEditor, Notice, SaveBar, Section, Segmented } from '../components/ui.tsx';
import { notify, run } from '../store.ts';
import type { Integration, Target } from '../types.ts';
import { ImportModels } from '../dialogs/ImportModels.tsx';
import { modelCatalogReader } from '../lib/native-model-catalog.ts';

const CURRENCIES = ['USD', 'CNY', 'EUR', 'JPY', 'GBP', 'HKD'];

function Matrix({ form, update, providers }: { form: SettingsForm; update: (form: SettingsForm) => void; providers: boolean }) {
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
    if (form.models.length >= MAX_MODELS) return notify(false, '添加模型', `最多配置 ${MAX_MODELS} 个模型。`);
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
        <p>还没有提供给 Hub 的模型。添加后，Hub 好友设置里可以为这位好友选模型和思考级别。</p>
        <Button variant="primary" icon="plus" onClick={() => addRow()}>添加第一个模型</Button>
      </div>
    );
  }
  return (
    <div class="matrix-wrap">
      <table class="matrix">
        <thead>
          <tr>
            {providers && <th class="matrix-provider">Provider（可选）</th>}
            <th class="matrix-model">模型 ID</th>
            <th class="matrix-none" title="这个模型没有可调的思考级别">无级别</th>
            {columns.map(effort => (
              <th>
                <button type="button" class="matrix-col" title={`为全部模型切换 ${effortLabel(effort)}`} onClick={() => toggleColumn(effort)}>{effortLabel(effort)}</button>
              </th>
            ))}
            <th class="matrix-add">
              <input class="input input-sm mono" value={custom} placeholder="+ 级别" aria-label="添加自定义思考级别列" maxLength={64} spellcheck={false}
                onInput={event => setCustom((event.currentTarget as HTMLInputElement).value)}
                onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); addColumn(); } }} onBlur={addColumn} />
            </th>
            <th class="matrix-tools" aria-label="操作" />
          </tr>
        </thead>
        <tbody>
          {form.models.map((row, index) => (
            <tr key={row.key} class={!row.noEffort && row.efforts.length === 0 ? 'is-invalid' : ''}>
              {providers && <td class="matrix-provider">
                <input class="input mono" value={row.provider} maxLength={128} spellcheck={false}
                  aria-label={`Provider 第 ${index + 1} 行`} placeholder="沿用原生提供方"
                  onInput={event => setRow(row.key, { provider: (event.currentTarget as HTMLInputElement).value })} />
              </td>}
              <td class="matrix-model">
                <input class="input mono" data-model-row={row.key} value={row.model_id} maxLength={512} spellcheck={false}
                  aria-label={`模型 ID 第 ${index + 1} 行`} placeholder={form.dsh ? '["provider","model-id"]' : '原生模型 ID'}
                  onInput={event => setRow(row.key, { model_id: (event.currentTarget as HTMLInputElement).value })}
                  onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); addRow(row.key); } }} />
              </td>
              <td class="matrix-none">
                <button type="button" class={`cell ${row.noEffort ? 'on' : ''}`} aria-pressed={row.noEffort} aria-label={`${row.model_id || `第 ${index + 1} 行`} 无可调思考级别`}
                  onClick={() => setRow(row.key, { noEffort: !row.noEffort })}><Icon name={row.noEffort ? 'check' : 'dots'} size={14} /></button>
              </td>
              {columns.map(effort => {
                const on = !row.noEffort && row.efforts.includes(effort);
                return (
                  <td>
                    <button type="button" class={`cell ${on ? 'on' : ''}`} disabled={row.noEffort} aria-pressed={on}
                      aria-label={`${row.model_id || `第 ${index + 1} 行`} 允许 ${effortLabel(effort)}`} onClick={() => toggle(row, effort)}>
                      {on ? <Icon name="check" size={14} /> : null}
                    </button>
                  </td>
                );
              })}
              <td />
              <td class="matrix-tools">
                <IconButton icon="duplicate" size="sm" label="复制这一行" onClick={() => {
                  if (form.models.length >= MAX_MODELS) return notify(false, '添加模型', `最多配置 ${MAX_MODELS} 个模型。`);
                  const copy = { ...row, key: newModelRow().key, model_id: `${row.model_id}-copy`, efforts: [...row.efforts] };
                  const models = [...form.models];
                  models.splice(index + 1, 0, copy);
                  focusNext.current = copy.key;
                  update({ ...form, models });
                }} />
                <IconButton icon="trash" size="sm" label={`移除 ${row.model_id || '这一行'}`} onClick={() => update({ ...form, models: form.models.filter(item => item.key !== row.key) })} />
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      <div class="table-foot">
        <Button icon="plus" size="sm" variant="plain" onClick={() => addRow()}>添加模型</Button>
        <span class="muted">在模型 ID 里按 Enter 添加下一行；点列名为全部模型切换该级别。{form.models.length}/{MAX_MODELS}</span>
      </div>
    </div>
  );
}

function Prices({ form, update }: { form: SettingsForm; update: (form: SettingsForm) => void }) {
  const missing = unpricedModels(form);
  const setRow = (key: string, patch: Partial<PriceRow>) => update({ ...form, prices: form.prices.map(row => row.key === key ? { ...row, ...patch } : row) });
  const add = (ids: string[]) => {
    const room = MAX_PRICES - form.prices.length;
    if (room <= 0) return notify(false, '添加价格', `最多配置 ${MAX_PRICES} 组价格。`);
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
                <th class="sheet-model">模型 ID</th>
                <th class="sheet-currency">币种</th>
                {PRICE_FIELDS.map(([, label]) => <th class="sheet-num">{label}<span>/百万</span></th>)}
                <th aria-label="操作" />
              </tr>
            </thead>
            <tbody>
              {form.prices.map((row, index) => (
                <tr key={row.key}>
                  <td class="sheet-model">
                    <input class="input mono" list="catalog-models" value={row.model_id} maxLength={512} spellcheck={false} aria-label={`费用模型 ID 第 ${index + 1} 行`}
                      placeholder="与原生回执的模型 ID 一致" onInput={event => setRow(row.key, { model_id: (event.currentTarget as HTMLInputElement).value })} />
                  </td>
                  <td class="sheet-currency">
                    <input class="input mono" list="currencies" value={row.currency} maxLength={3} spellcheck={false} aria-label={`币种第 ${index + 1} 行`}
                      placeholder="USD" onInput={event => setRow(row.key, { currency: (event.currentTarget as HTMLInputElement).value.toUpperCase() })} />
                  </td>
                  {PRICE_FIELDS.map(([field, label]) => (
                    <td class="sheet-num">
                      <input class="input mono num" inputMode="decimal" value={row.amounts[field]} maxLength={25} spellcheck={false}
                        aria-label={`第 ${index + 1} 行${label}每百万 Token 单价`} placeholder="未知"
                        onInput={event => setRow(row.key, { amounts: { ...row.amounts, [field]: (event.currentTarget as HTMLInputElement).value } })} />
                    </td>
                  ))}
                  <td class="sheet-tools">
                    <IconButton icon="trash" size="sm" label={`移除 ${row.model_id || '这一行'} 的价格`} onClick={() => update({ ...form, prices: form.prices.filter(item => item.key !== row.key) })} />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          <datalist id="currencies">{CURRENCIES.map(code => <option value={code} />)}</datalist>
          <datalist id="catalog-models">{form.models.map(row => row.model_id.trim()).filter(Boolean).map(id => <option value={id} />)}</datalist>
        </div>
      )}
      <div class="table-foot">
        <Button icon="plus" size="sm" variant="plain" onClick={() => add([])}>添加价格</Button>
        {missing.length > 0 && <Button icon="sparkle" size="sm" variant="plain" onClick={() => add(missing)}>为目录里 {missing.length} 个模型补上价格行</Button>}
        <span class="muted">留空表示未知，0 表示免费；币种分开累计，不换汇。</span>
      </div>
    </>
  );
}

export function Models({ integration, target }: { integration: Integration; target: Target }) {
  const draftSignal = draftFor(target, 'settings', settingsKind, item => item.settings);
  const draft = draftSignal.value;
  const form = draft.form;
  const importedSpeed = form.importedSpeed;
  const [mode, setMode] = useState<'table' | 'json'>('table');
  const [jsonText, setJsonText] = useState('');
  const [jsonError, setJsonError] = useState<string | null>(null);
  const lastFromJson = useRef<SettingsForm | null>(null);
  const problems = useMemo(() => settingsProblems(form), [form]);
  const dsh = integration.name === 'dsh-acp';
  const codex = integration.name === 'codex-app-server';
  const speedOptions = codex ? codexSpeedOptions(form) : [];
  const selectedSpeed = form.defaultSpeed === 'priority' ? 'fast' : form.defaultSpeed ?? '';
  const canImport = integration.native?.includes('models') ?? false;
  const harness = dsh ? 'DSH' : integration.name === 'codex-app-server' ? 'Codex' : integration.name === 'claude-code' ? 'Claude Code' : integration.name === 'antigravity' ? 'Antigravity' : integration.name;
  const [importing, setImporting] = useState(false);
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
    draftSignal.value = beginSave(draftSignal.value);
    const result = await run(`${target.target} 保存模型设置`, '/api/settings',
      { target: target.target, settings: formToSettings(draftSignal.value.form), expectedVersion: draftSignal.value.baseline });
    draftSignal.value = endSave(settingsKind, draftSignal.value, Boolean(result?.ok));
    markDirty();
  };
  const reload = () => { draftSignal.value = reloadDraft(settingsKind, draftSignal.value); markDirty(); };

  if (target.settings?.invalid) {
    return <div class="tab-body"><Notice tone="error" title="已保存的模型设置无法读取">配置文件里的 models / prices 不合规。用 <code>scripts/service.sh {target.target} settings show</code> 查看并修正后刷新。</Notice></div>;
  }
  return (
    <div class="tab-body has-savebar">
      <div class="tab-toolbar">
        <p class="muted">导入后请保存设置，接收端会自动把模型目录同步到 Hub。</p>
        <Segmented label="编辑方式" value={mode} onChange={next => {
          if (next === 'json') { setJsonText(settingsToJson(form)); setJsonError(null); lastFromJson.current = null; }
          setMode(next);
        }} options={[{ value: 'table', label: '表格', icon: 'table' }, { value: 'json', label: 'JSON', icon: 'braces' }]} />
      </div>

      {mode === 'json' ? (
        <Section title="模型设置 JSON" icon="braces" description={<>与 <code>scripts/service.sh {target.target} settings set</code> 读取的格式相同。可整段粘贴或批量修改。</>}>
          <JsonEditor label="模型设置 JSON" value={jsonText} error={jsonError} onChange={text => {
            setJsonText(text);
            const parsed = jsonToSettingsForm(text, target.settings?.section ?? 'codex');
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
          <Section title="提供给 Hub 的模型" icon="chip"
            actions={canImport ? <Button size="sm" variant="soft" icon="arrowDown" onClick={() => setImporting(true)}>从 {harness} 导入</Button> : null}
            description="每行一个模型，勾选允许 Hub 选择的思考级别。Hub 每次选一个模型和一个级别，对这位好友的全部会话生效；能否应用以原生回执为准。">
            <Matrix form={form} update={update} providers={integration.name === 'codex-app-server'} />
            {integration.name === 'codex-app-server' && <p class="field-hint">同名模型可分别填写不同 Provider；未支持 Provider 的 Hub 仅接收无 Provider 的模型项。</p>}
            {dsh && <p class="field-hint">DSH 模型 ID 用原生配置值，例如 <code>["provider","model-id"]</code>；“提供方默认”表示显式使用模型提供方的默认级别。</p>}
          </Section>

          <Section title="费用估算单价" icon="activity"
            description="按模型 ID 配置每百万 Token 的单价。输入价用于未缓存部分，缓存读写分别计价，推理已含在输出里。这是展示估算，不是账单。">
            <Prices form={form} update={update} />
          </Section>

          <details class="section section-details" open={codex || undefined}>
            <summary><Icon name="chevron" size={16} class="summary-chevron" />本机初始配置<span class="muted">{codex ? `默认速度 ${speedLabel(form.defaultSpeed ?? null)}` : 'Hub 还没为这位好友选择时使用'}</span></summary>
            <div class="form-grid">
              <Field label="模型" hint="留空沿用原生配置">
                <input class="input mono" value={form.model} maxLength={dsh ? 512 : 128} spellcheck={false}
                  placeholder={dsh ? '["provider","model-id"]' : '原生模型 ID'} onInput={event => update({ ...form, model: (event.currentTarget as HTMLInputElement).value })} />
              </Field>
              <Field label="思考级别">
                <div class="inline-form">
                  <select class="input" value={form.effortMode} aria-label="思考级别选择方式"
                    onChange={event => update({ ...form, effortMode: (event.currentTarget as HTMLSelectElement).value as SettingsForm['effortMode'] })}>
                    <option value="inherit">沿用原生配置</option>
                    {dsh && <option value="default">模型提供方默认</option>}
                    <option value="custom">指定级别</option>
                  </select>
                  {form.effortMode === 'custom' && (
                    <input class="input mono" value={form.effort} maxLength={dsh ? 128 : 64} placeholder="例如 high" aria-label="指定思考级别" spellcheck={false}
                      onInput={event => update({ ...form, effort: (event.currentTarget as HTMLInputElement).value })} />
                  )}
                </div>
              </Field>
              {codex && <Field label="默认速度" hint="保存并空闲重启后用于该实例的新回合。加速可能消耗更多额度或费用。">
                <select class="input" aria-label="Codex 默认速度" value={selectedSpeed}
                  onChange={event => update({ ...form, defaultSpeed: event.currentTarget.value || null })}>
                  <option value="">{speedLabel(null)}</option>
                  {speedOptions.map(tier => <option key={tier} value={tier}>{speedLabel(tier)}</option>)}
                  {selectedSpeed && !speedOptions.includes(selectedSpeed) && <option value={selectedSpeed} disabled>
                    {speedLabel(selectedSpeed)}（未在导入目录中）
                  </option>}
                </select>
                <span class="field-hint">{speedOptions.length === 1
                  ? '从 Codex 导入模型后可选该实例提供的加速档。'
                  : '实际模型支持所选档位时才使用加速，否则用标准速度。'}</span>
                {selectedSpeed && selectedSpeed !== 'default' && <span class="field-hint">加速回合的费用会显示为未知，用量照常统计。</span>}
                {form.serviceTier !== undefined && <span class="field-hint">上次导入的原生默认速度 {speedLabel(form.serviceTier)}</span>}
              </Field>}
            </div>
          </details>
        </>
      )}

      {importing && <ImportModels readCatalog={readCatalog} harness={harness} form={form} onImport={update} onClose={() => setImporting(false)} />}
      {importedSpeed && <Section title="确认导入的默认速度" icon="check">
        <label class="field-hint">
          <input type="checkbox" checked={importedSpeed.confirmed} disabled={draft.saving || draft.conflict}
            onChange={event => update({ ...form, importedSpeed: { ...importedSpeed, confirmed: event.currentTarget.checked } })} />
          同时保存 Codex 默认速度 <strong>{speedLabel(importedSpeed.tier)}</strong>
        </label>
        <p class="field-hint">勾选后才会保存本次导入的默认速度。加速档可能增加额度消耗或费用。</p>
      </Section>}
      <SaveBar dirty={draft.dirty} conflict={draft.conflict} saving={draft.saving} problems={problems}
        onSave={save} onDiscard={reload} onReload={reload} note="默认设置和价格在接收端重启后生效" saveLabel="保存设置" />
    </div>
  );
}
