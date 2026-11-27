// Import the models the Harness itself offers (common/native-harness.mjs "models") into the catalog
// draft. Nothing is saved here: the rows land in the draft and the save bar takes it from there.
import { useEffect, useMemo, useState } from 'preact/hooks';
import type { modelCatalogReader } from '../lib/native-model-catalog.ts';
import { Icon } from '../components/icons.tsx';
import { Button, Modal, Notice, Switch } from '../components/ui.tsx';
import { effortLabel, MAX_MODELS, mergeImported, missingFromNative, modelImportKey, speedLabel, type NativeModel, type SettingsForm } from '../lib/settings.ts';
import { notify } from '../store.ts';

export function ImportModels({ readCatalog, harness, form, onImport, onClose }: {
  readCatalog: ReturnType<typeof modelCatalogReader>; harness: string; form: SettingsForm; onImport: (form: SettingsForm) => void; onClose: () => void;
}) {
  const [models, setModels] = useState<NativeModel[] | null>(null);
  const [serviceTier, setServiceTier] = useState<string | null | undefined>(undefined);
  const [error, setError] = useState<string | null>(null);
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [overwrite, setOverwrite] = useState(false);
  const [removeMissing, setRemoveMissing] = useState(false);
  const [filter, setFilter] = useState('');
  const [refresh, setRefresh] = useState(0);
  const identity = (model: { model_id: string; provider?: string | null }) => modelImportKey(model, form.dsh);
  const inCatalog = useMemo(() => new Set(form.models.map(identity)), [form]);

  useEffect(() => {
    let live = true;
    setModels(null);
    setError(null);
    setRemoveMissing(false);
    readCatalog(refresh > 0)
      .then(result => {
        if (!live) return;
        if (!result.ok || !result.models) { setError(result.output ?? '读取失败。'); return; }
        setModels(result.models);
        setServiceTier(result.service_tier);
        // Preselect what is new; what is already there stays as configured unless asked.
        setSelected(new Set(result.models.filter(model => !model.hidden && !inCatalog.has(identity(model))).map(identity)));
      })
      .catch(failure => { if (live) setError(String(failure?.message ?? failure)); });
    return () => { live = false; };
  }, [readCatalog, refresh]);

  const missing = models ? missingFromNative(form, models) : [];
  // Hidden models still count as offered (never "missing"), they are just not offered for import.
  const shown = (models ?? []).filter(model => !model.hidden).filter(model => !filter || `${model.provider ?? ''} ${model.display_name} ${model.model_id}`.toLowerCase().includes(filter.toLowerCase()));
  const groups = [...new Set(shown.map(model => model.provider ?? ''))];
  const toggle = (id: string) => { const next = new Set(selected); if (next.has(id)) next.delete(id); else next.add(id); setSelected(next); };
  const preview = models ? mergeImported(form, models, { selected: [...selected], overwrite, removeMissing, serviceTier }) : null;
  const changes = preview ? [
    preview.added ? `新增 ${preview.added} 个模型` : '',
    preview.updated ? `更新 ${preview.updated} 个模型的思考级别` : '',
    preview.speedsUpdated ? `导入 ${preview.speedsUpdated} 个模型的速度档位` : '',
    preview.removed ? `移除 ${preview.removed} 个模型` : '',
    preview.defaultSpeedChanged ? '更新默认速度草稿' : '',
  ].filter(Boolean) : [];

  return (
    <Modal title={`从 ${harness} 导入模型`} icon="arrowDown" size="lg" onClose={onClose}
      footer={<>
        <span class="foot-hint">
          {changes.length > 0 && `${changes.join('、')}。`}
          {preview && preview.skipped > 0 && `最多 ${MAX_MODELS} 个模型，跳过 ${preview.skipped} 个。`}
        </span>
        <Button variant="ghost" onClick={onClose}>取消</Button>
        <Button variant="primary" icon="check" disabled={!preview || changes.length === 0} onClick={() => {
          onImport(preview!.form);
          notify(true, '已导入到草稿', `${changes.join('、')}。请检查后保存。`);
          onClose();
        }}>导入到草稿</Button>
      </>}>
      <p class="muted">读取 {harness} 提供的模型和思考级别。有速度档位时会一起显示。读取过程不调用模型。</p>
      {form.dsh && (models || error) && <Button size="sm" variant="ghost" onClick={() => setRefresh(count => count + 1)}>重新读取 DSH 目录</Button>}
      {serviceTier !== undefined && <p class="field-hint">Codex 当前默认速度 <strong>{speedLabel(serviceTier)}</strong>。导入后单独确认。</p>}
      {error && <Notice tone="error" title="没能读取模型">{error}</Notice>}
      {!models && !error && <div class="import-loading"><span class="spinner" />正在询问 {harness}…（要临时启动一次，通常几秒到十几秒）</div>}
      {models && (
        <>
          <div class="import-toolbar">
            <div class="log-search">
              <Icon name="search" size={16} />
              <input class="input" value={filter} placeholder="筛选模型" aria-label="筛选模型" onInput={event => setFilter((event.currentTarget as HTMLInputElement).value)} />
            </div>
            <Button size="sm" variant="ghost" onClick={() => setSelected(new Set(models.filter(model => !model.hidden).map(identity)))}>全选</Button>
            <Button size="sm" variant="ghost" onClick={() => setSelected(new Set(models.filter(model => !model.hidden && !inCatalog.has(identity(model))).map(identity)))}>只选新的</Button>
            <Button size="sm" variant="ghost" onClick={() => setSelected(new Set())}>清空</Button>
          </div>
          <div class="import-list">
            {groups.map(group => (
              <div class="import-group">
                {groups.length > 1 || group ? <h4 class="import-group-title mono">{group || '其他'}</h4> : null}
                {shown.filter(model => (model.provider ?? '') === group).map(model => {
                  const key = identity(model);
                  const checked = selected.has(key);
                  return (
                    <label key={key} class={`import-row ${checked ? 'is-checked' : ''}`}>
                      <input type="checkbox" checked={checked} onChange={() => toggle(key)} />
                      <span class="import-name">
                        <strong>{model.display_name}</strong>
                        <span class="mono">{model.model_id}</span>
                        {model.service_tiers !== undefined && <span class="muted">
                          速度 {model.service_tiers.length ? [...new Set(['标准', ...model.service_tiers.map(speedLabel)])].join(' / ') : '标准'}
                          {model.default_service_tier != null && `（模型默认 ${speedLabel(model.default_service_tier)}）`}
                        </span>}
                      </span>
                      <span class="import-efforts">
                        {model.reasoning_efforts.length ? model.reasoning_efforts.map(effort => <span class="tag tag-info mono">{effortLabel(effort)}</span>) : <span class="muted">无可调级别</span>}
                      </span>
                      <span class="import-tags">
                        {inCatalog.has(key) && <span class="tag tag-accent">已在目录</span>}
                        {model.current && <span class="tag tag-warn">{harness} 当前</span>}
                      </span>
                    </label>
                  );
                })}
              </div>
            ))}
            {shown.length === 0 && <p class="muted">没有符合筛选的模型。</p>}
          </div>
          <div class="import-options">
            <Switch checked={overwrite} onChange={setOverwrite} label={`已在目录的模型：用 ${harness} 的级别覆盖`} />
            {missing.length > 0 && (
              <div class="import-missing">
                <Switch checked={removeMissing} onChange={setRemoveMissing} label={`移除目录里 ${harness} 没有的 ${missing.length} 个模型`} />
                <span class="mono muted">{missing.join('、')}</span>
              </div>
            )}
          </div>
        </>
      )}
    </Modal>
  );
}
