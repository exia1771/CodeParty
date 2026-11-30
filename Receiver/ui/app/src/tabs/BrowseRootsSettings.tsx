import { useState } from 'preact/hooks';
import { isExternalManaged, isRunning, restart } from '../actions.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, copyText, IconButton, Notice } from '../components/ui.tsx';
import { draftFor, markDirty } from '../drafts.ts';
import {
  BROWSE_ROOTS_LIMIT,
  browseRootDropReason,
  browseRootsEqual,
  browseRootSourceLabel,
  browseRootsPendingRestart,
  browseRootsPublishedTitle,
  validateBrowseRootsForm,
  type BrowseRootRow,
} from '../lib/browse-roots.ts';
import { beginSave, canSave, editDraft, endSave, reloadDraft } from '../lib/draft.ts';
import { rowKey } from '../lib/settings.ts';
import { api } from '../api.ts';
import { resolvedLang, t } from '../i18n.ts';
import { busy, notify, refresh, run } from '../store.ts';
import type { BrowseRootsState, Target } from '../types.ts';

interface SavedBrowseRoots {
  roots: string[];
  version: string | null;
}

const browseRootsKind = {
  version: (saved: SavedBrowseRoots) => saved.version,
  toForm: ({ roots }: SavedBrowseRoots): BrowseRootRow[] => roots.map(value => ({ key: rowKey(), value })),
};

const savedBrowseRoots = (target: Target): SavedBrowseRoots => ({
  roots: target.browseRoots?.configured ?? [],
  version: target.browseRoots?.version ?? null,
});

export function BrowseRootsSettings({ target }: { target: Target }) {
  const info: BrowseRootsState | null | undefined = target.browseRoots;
  if (!info) return null;

  const lang = resolvedLang.value;
  const draftSignal = draftFor(target, 'browse-roots', browseRootsKind, savedBrowseRoots);
  const draft = draftSignal.value;
  const [diagnosing, setDiagnosing] = useState(false);
  const running = isRunning(target);
  const validation = validateBrowseRootsForm(draft.form, lang);
  const disabled = draft.saving || draft.conflict;
  const canSubmit = !busy.value && draft.dirty && canSave(draft) && draft.baseline !== null && validation.ok;
  const pendingRestart = browseRootsPendingRestart(info, running);
  const effectiveRoots = info.effective;
  const publishedNow = info.live ? info.live.browseRoots : (effectiveRoots ?? []);
  const publishedEntries = info.entries.filter(item => item.status === 'published');
  const droppedEntries = info.entries.filter(item => item.status === 'dropped');
  const diagState = info.diagnostics?.state ?? (effectiveRoots ? 'ready' : 'pending');
  const placeholder = info.pathKind === 'windows' ? t('例如 D:\\Projects', 'e.g. D:\\Projects') : t('例如 /mnt/d/Projects 或 /home/user/work', 'e.g. /mnt/d/Projects or /home/user/work');

  const recheckDiagnostics = async () => {
    if (diagnosing) return;
    setDiagnosing(true);
    try {
      await api(`/api/browse-roots-diagnostics?target=${encodeURIComponent(target.target)}`);
      await refresh();
    } catch {
      notify(false, t('目录诊断失败', 'Directory diagnostics failed'), t('请稍后重试。', 'Try again later.'));
    } finally {
      setDiagnosing(false);
    }
  };

  const update = (rows: BrowseRootRow[]) => {
    const current = draftSignal.value;
    const next = editDraft(current, rows);
    const trimmed = rows.map(row => row.value.trim());
    next.dirty = !browseRootsEqual(trimmed, current.latest.roots);
    draftSignal.value = next;
    markDirty();
  };

  const addRow = () => {
    if (draft.form.length >= BROWSE_ROOTS_LIMIT) return;
    update([...draftSignal.value.form, { key: rowKey(), value: '' }]);
  };

  const changeRow = (key: string, value: string) => {
    update(draftSignal.value.form.map(row => row.key === key ? { ...row, value } : row));
  };

  const removeRow = (key: string) => {
    update(draftSignal.value.form.filter(row => row.key !== key));
  };

  const reload = () => {
    draftSignal.value = reloadDraft(browseRootsKind, draftSignal.value);
    markDirty();
  };

  const save = async () => {
    const current = draftSignal.value;
    const checked = validateBrowseRootsForm(current.form, lang);
    if (!current.dirty || !canSave(current) || current.baseline === null || !checked.ok || busy.value) return;
    draftSignal.value = beginSave(current);
    const result = await run(t(`保存 ${target.target} 的可浏览根目录`, `Save browsable roots for ${target.target}`), '/api/browse-roots', {
      target: target.target,
      expectedVersion: current.baseline,
      roots: checked.roots,
    });
    draftSignal.value = endSave(browseRootsKind, draftSignal.value, Boolean(result?.ok));
    markDirty();
  };

  return (
    <div class="browse-roots">
      {info.invalid && (
        <Notice tone="warn" title={t('配置文件里的 hub.browse_roots 格式无效', 'Invalid hub.browse_roots format in config')}>
          {t('保存新的目录列表会覆盖无效配置。', 'Saving a new directory list overwrites the invalid setting.')}
        </Notice>
      )}
      {draft.conflict && (
        <Notice tone="warn" title={t('可浏览根目录配置已更新', 'Browsable roots updated elsewhere')}>
          {t('重新载入当前配置后再保存。', 'Reload the saved configuration before saving.')}<Button size="sm" onClick={reload}>{t('重新载入', 'Reload')}</Button>
        </Notice>
      )}
      {pendingRestart && (
        <Notice tone="warn" title={t('已保存的配置尚未生效', 'Saved configuration not yet active')}>
          {t('当前运行中的接收端仍对外发布旧列表，重启后才会按最新配置发布。', 'The running receiver still publishes the previous list until restarted.')}
          {!isExternalManaged(target) && (
            <div class="row-actions">
              <Button size="sm" variant="primary" icon="restart" onClick={() => restart(target)}>{t('重启接收端', 'Restart Receiver')}</Button>
            </div>
          )}
        </Notice>
      )}

      <form class="form-stack" noValidate onSubmit={event => { event.preventDefault(); void save(); }}>
        <div class="browse-roots-head">
          <div>
            <strong>{t('配置文件目录（hub.browse_roots）', 'Configured Directories (hub.browse_roots)')}</strong>
            <span class="field-hint">{t(`默认工作区会自动包含；这里可追加额外允许 Hub 远程目录选择器浏览的绝对路径（最多 ${info.limit} 个）。`, `The default workspace is included automatically; append extra absolute paths accessible to Hub’s remote directory picker (up to ${info.limit}).`)}</span>
          </div>
          <span class="browse-roots-count mono">{t('已配置', 'Configured')} {draft.form.length}/{info.limit}</span>
        </div>

        {draft.form.length === 0 ? (
          <p class="field-hint">{t('未配置额外根目录，当前只对外发布默认工作区及其他来源的有效目录。', 'No extra roots configured; only valid directories from the default workspace and other sources are published.')}</p>
        ) : (
          <div class="browse-roots-list">
            {draft.form.map((row, index) => {
              const rowError = validation.rowErrors[row.key];
              return (
                <div class={`browse-roots-row ${rowError ? 'has-error' : ''}`} key={row.key}>
                  <div class="browse-roots-row-main">
                    <input
                      class="input mono"
                      value={row.value}
                      placeholder={placeholder}
                      aria-label={t(`可浏览根目录 ${index + 1}`, `Browsable root ${index + 1}`)}
                      spellcheck={false}
                      disabled={disabled}
                      onInput={event => changeRow(row.key, (event.currentTarget as HTMLInputElement).value)}
                    />
                    <IconButton icon="x" label={t(`移除目录 ${row.value || index + 1}`, `Remove directory ${row.value || index + 1}`)} size="sm" disabled={disabled}
                      onClick={() => removeRow(row.key)} />
                  </div>
                  {rowError && <span class="field-error">{rowError}</span>}
                </div>
              );
            })}
          </div>
        )}

        {validation.formError && <span class="field-error">{validation.formError}</span>}

        <div class="row-actions">
          <Button icon="plus" size="sm" variant="plain" disabled={disabled || draft.form.length >= BROWSE_ROOTS_LIMIT} onClick={addRow}>
            {t('添加目录', 'Add Directory')}
          </Button>
          <Button type="submit" variant="primary" icon="check" disabled={!canSubmit} busy={draft.saving}>
            {t('保存目录配置', 'Save Directories')}
          </Button>
          {draft.dirty && !disabled && <Button size="sm" variant="ghost" onClick={reload}>{t('取消更改', 'Discard')}</Button>}
        </div>
      </form>

      <div class="browse-roots-published">
        <div class="browse-roots-head">
          <div>
            <strong>{browseRootsPublishedTitle(info, running, lang)}</strong>
            <span class="field-hint">
              {t('目录选择器只枚举这些根；建群/邀请手填根外绝对路径时走接收端只读核对和单次确认，不会新增浏览根。实际执行权限仍由接收端和原生 Harness 决定。', 'Directory picker lists only these roots; paths entered manually outside roots use read-only verification and one-time confirmation without adding roots. Actual execution permissions remain enforced by the receiver and Harness.')}
            </span>
          </div>
          <span class="browse-roots-meta">
            <span class="browse-roots-count mono">{info.live && !info.live.isCurrent ? t('上次发布', 'Last published') : t('已发布', 'Published')} {publishedNow.length}/{info.limit}</span>
            <Button size="sm" variant="ghost" icon="restart" busy={diagnosing} onClick={() => void recheckDiagnostics()}>{t('重新检测', 'Recheck')}</Button>
          </span>
        </div>

        {publishedNow.length === 0 ? (
          <p class="field-hint">
            {diagState === 'pending' && !info.live
              ? t('正在后台检测候选目录…', 'Scanning candidate directories in background…')
              : t('当前没有有效的可发布根目录，请检查默认工作区或配置路径是否存在且可访问。', 'No valid publishable roots found; verify that the default workspace or configured paths exist and are accessible.')}
          </p>
        ) : (
          <ul class="browse-roots-facts">
            {publishedNow.map(root => {
              const entry = publishedEntries.find(item => item.canonical === root);
              return (
                <li key={root}>
                  <span class="mono browse-roots-path">{root}</span>
                  <span class="browse-roots-meta">
                    {entry && <span class="browse-roots-tag">{browseRootSourceLabel(entry.source, lang)}</span>}
                    <button type="button" class="fact-copy" aria-label={t(`复制根目录 ${root}`, `Copy root ${root}`)} title={t('复制', 'Copy')}
                      onClick={async () => notify(await copyText(root), t('复制根目录', 'Copy Root'), root)}>
                      <Icon name="copy" size={14} />
                    </button>
                  </span>
                </li>
              );
            })}
          </ul>
        )}

        {diagState === 'pending' && info.live && (
          <p class="field-hint">{t('正在后台检测当前配置文件的候选目录（不会阻塞页面刷新）…', 'Scanning candidate directories from the config file in background…')}</p>
        )}

        {pendingRestart && effectiveRoots && (
          <div class="browse-roots-sub">
            <span class="field-hint">{t(`重启后将发布（${effectiveRoots.length}/${info.limit}）：`, `Will publish after restart (${effectiveRoots.length}/${info.limit}):`)}</span>
            <ul class="browse-roots-facts">
              {effectiveRoots.map(root => (
                <li key={`next-${root}`}>
                  <span class="mono browse-roots-path">{root}</span>
                </li>
              ))}
            </ul>
          </div>
        )}

        {droppedEntries.length > 0 && (
          <div class="browse-roots-sub">
            <span class="field-hint">{t('未发布的候选路径（重启时会被跳过）：', 'Skipped candidate paths (ignored on restart):')}</span>
            <ul class="browse-roots-dropped">
              {droppedEntries.map((item, idx) => (
                <li key={`${item.source}-${item.raw}-${idx}`}>
                  <span class="mono browse-roots-path">{item.raw}</span>
                  <span class="browse-roots-drop-reason">{browseRootSourceLabel(item.source, lang)} · {browseRootDropReason(item.reason, lang)}</span>
                </li>
              ))}
            </ul>
          </div>
        )}
      </div>
    </div>
  );
}
