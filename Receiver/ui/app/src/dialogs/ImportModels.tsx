// Import the models the Harness itself offers (common/native-harness.mjs "models") into the catalog
// draft. Nothing is saved here: the rows land in the draft and the save bar takes it from there.
import { useEffect, useMemo, useState } from 'preact/hooks';
import type { modelCatalogReader } from '../lib/native-model-catalog.ts';
import { Icon } from '../components/icons.tsx';
import { Button, Modal, Notice, Switch } from '../components/ui.tsx';
import { resolvedLang, t } from '../i18n.ts';
import { effortLabel, MAX_MODELS, mergeImported, missingFromNative, modelImportKey, speedLabel, type NativeModel, type SettingsForm } from '../lib/settings.ts';
import { notify } from '../store.ts';

export function ImportModels({ readCatalog, harness, form, onImport, onClose }: {
  readCatalog: ReturnType<typeof modelCatalogReader>; harness: string; form: SettingsForm; onImport: (form: SettingsForm) => void; onClose: () => void;
}) {
  const lang = resolvedLang.value;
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
        if (!result.ok || !result.models) { setError(result.output ?? t('读取失败。', 'Read failed.')); return; }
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
    preview.added ? t(`新增 ${preview.added} 个模型`, `Add ${preview.added} model(s)`) : '',
    preview.updated ? t(`更新 ${preview.updated} 个模型的思考级别`, `Update efforts for ${preview.updated} model(s)`) : '',
    preview.speedsUpdated ? t(`导入 ${preview.speedsUpdated} 个模型的速度档位`, `Import speeds for ${preview.speedsUpdated} model(s)`) : '',
    preview.removed ? t(`移除 ${preview.removed} 个模型`, `Remove ${preview.removed} model(s)`) : '',
    preview.defaultSpeedChanged ? t('更新默认速度草稿', 'Update default speed draft') : '',
  ].filter(Boolean) : [];
  const sep = t('、', ', ');

  return (
    <Modal title={t(`从 ${harness} 导入模型`, `Import Models from ${harness}`)} icon="arrowDown" size="lg" onClose={onClose}
      footer={<>
        <span class="foot-hint">
          {changes.length > 0 && t(`${changes.join(sep)}。`, `${changes.join(sep)}.`)}
          {preview && preview.skipped > 0 && t(`最多 ${MAX_MODELS} 个模型，跳过 ${preview.skipped} 个。`, `Maximum ${MAX_MODELS} models; skipped ${preview.skipped}.`)}
        </span>
        <Button variant="ghost" onClick={onClose}>{t('取消', 'Cancel')}</Button>
        <Button variant="primary" icon="check" disabled={!preview || changes.length === 0} onClick={() => {
          onImport(preview!.form);
          notify(true, t('已导入到草稿', 'Imported to Draft'), t(`${changes.join(sep)}。请检查后保存。`, `${changes.join(sep)}. Review and save.`));
          onClose();
        }}>{t('导入到草稿', 'Import to Draft')}</Button>
      </>}>
      <p class="muted">{t(`读取 ${harness} 提供的模型和思考级别。有速度档位时会一起显示。读取过程不调用模型。`, `Reads models and reasoning levels offered by ${harness}, including speed tiers when available. No model calls are made.`)}</p>
      {form.dsh && (models || error) && <Button size="sm" variant="ghost" onClick={() => setRefresh(count => count + 1)}>{t('重新读取 DSH 目录', 'Reload DSH catalog')}</Button>}
      {serviceTier !== undefined && <p class="field-hint">{t('Codex 当前默认速度', 'Current Codex default speed')} <strong>{speedLabel(serviceTier, lang)}</strong>{t('。导入后单独确认。', '. Confirm separately after importing.')}</p>}
      {error && <Notice tone="error" title={t('没能读取模型', 'Failed to read models')}>{error}</Notice>}
      {!models && !error && <div class="import-loading"><span class="spinner" />{t(`正在询问 ${harness}…（要临时启动一次，通常几秒到十几秒）`, `Querying ${harness}… (starts briefly; usually takes a few seconds)`)}</div>}
      {models && (
        <>
          <div class="import-toolbar">
            <div class="log-search">
              <Icon name="search" size={16} />
              <input class="input" value={filter} placeholder={t('筛选模型', 'Filter models')} aria-label={t('筛选模型', 'Filter models')} onInput={event => setFilter((event.currentTarget as HTMLInputElement).value)} />
            </div>
            <Button size="sm" variant="ghost" onClick={() => setSelected(new Set(models.filter(model => !model.hidden).map(identity)))}>{t('全选', 'Select all')}</Button>
            <Button size="sm" variant="ghost" onClick={() => setSelected(new Set(models.filter(model => !model.hidden && !inCatalog.has(identity(model))).map(identity)))}>{t('只选新的', 'New only')}</Button>
            <Button size="sm" variant="ghost" onClick={() => setSelected(new Set())}>{t('清空', 'Clear')}</Button>
          </div>
          <div class="import-list">
            {groups.map(group => (
              <div class="import-group">
                {groups.length > 1 || group ? <h4 class="import-group-title mono">{group || t('其他', 'Other')}</h4> : null}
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
                          {t('速度', 'Speed')} {model.service_tiers.length ? [...new Set([t('标准', 'Standard'), ...model.service_tiers.map(tier => speedLabel(tier, lang))])].join(' / ') : t('标准', 'Standard')}
                          {model.default_service_tier != null && t(`（模型默认 ${speedLabel(model.default_service_tier, lang)}）`, ` (model default ${speedLabel(model.default_service_tier, lang)})`)}
                        </span>}
                      </span>
                      <span class="import-efforts">
                        {model.reasoning_efforts.length ? model.reasoning_efforts.map(effort => <span class="tag tag-info mono">{effortLabel(effort, lang)}</span>) : <span class="muted">{t('无可调级别', 'No adjustable efforts')}</span>}
                      </span>
                      <span class="import-tags">
                        {inCatalog.has(key) && <span class="tag tag-accent">{t('已在目录', 'In catalog')}</span>}
                        {model.current && <span class="tag tag-warn">{t(`${harness} 当前`, `${harness} current`)}</span>}
                      </span>
                    </label>
                  );
                })}
              </div>
            ))}
            {shown.length === 0 && <p class="muted">{t('没有符合筛选的模型。', 'No matching models.')}</p>}
          </div>
          <div class="import-options">
            <Switch checked={overwrite} onChange={setOverwrite} label={t(`已在目录的模型：用 ${harness} 的级别覆盖`, `Existing catalog models: overwrite efforts from ${harness}`)} />
            {missing.length > 0 && (
              <div class="import-missing">
                <Switch checked={removeMissing} onChange={setRemoveMissing} label={t(`移除目录里 ${harness} 没有的 ${missing.length} 个模型`, `Remove ${missing.length} model(s) not offered by ${harness}`)} />
                <span class="mono muted">{missing.join(sep)}</span>
              </div>
            )}
          </div>
        </>
      )}
    </Modal>
  );
}
