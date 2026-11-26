import { useState } from 'preact/hooks';
import { isRunning, restart } from '../actions.tsx';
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

  const draftSignal = draftFor(target, 'browse-roots', browseRootsKind, savedBrowseRoots);
  const draft = draftSignal.value;
  const [diagnosing, setDiagnosing] = useState(false);
  const running = isRunning(target);
  const validation = validateBrowseRootsForm(draft.form);
  const disabled = draft.saving || draft.conflict;
  const canSubmit = !busy.value && draft.dirty && canSave(draft) && draft.baseline !== null && validation.ok;
  const pendingRestart = browseRootsPendingRestart(info, running);
  const effectiveRoots = info.effective;
  const publishedNow = info.live ? info.live.browseRoots : (effectiveRoots ?? []);
  const publishedEntries = info.entries.filter(item => item.status === 'published');
  const droppedEntries = info.entries.filter(item => item.status === 'dropped');
  const diagState = info.diagnostics?.state ?? (effectiveRoots ? 'ready' : 'pending');
  const placeholder = info.pathKind === 'windows' ? '例如 D:\\Projects' : '例如 /mnt/d/Projects 或 /home/user/work';

  const recheckDiagnostics = async () => {
    if (diagnosing) return;
    setDiagnosing(true);
    try {
      await api(`/api/browse-roots-diagnostics?target=${encodeURIComponent(target.target)}`);
      await refresh();
    } catch {
      notify(false, '目录诊断失败', '请稍后重试。');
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
    const checked = validateBrowseRootsForm(current.form);
    if (!current.dirty || !canSave(current) || current.baseline === null || !checked.ok || busy.value) return;
    draftSignal.value = beginSave(current);
    const result = await run(`保存 ${target.target} 的可浏览根目录`, '/api/browse-roots', {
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
        <Notice tone="warn" title="配置文件里的 hub.browse_roots 格式无效">
          保存新的目录列表会覆盖无效配置。
        </Notice>
      )}
      {draft.conflict && (
        <Notice tone="warn" title="可浏览根目录配置已更新">
          重新载入当前配置后再保存。<Button size="sm" onClick={reload}>重新载入</Button>
        </Notice>
      )}
      {pendingRestart && (
        <Notice tone="warn" title="已保存的配置尚未生效">
          当前运行中的接收端仍对外发布旧列表，重启后才会按最新配置发布。
          <div class="row-actions">
            <Button size="sm" variant="primary" icon="restart" onClick={() => restart(target)}>重启接收端</Button>
          </div>
        </Notice>
      )}

      <form class="form-stack" noValidate onSubmit={event => { event.preventDefault(); void save(); }}>
        <div class="browse-roots-head">
          <div>
            <strong>配置文件目录（hub.browse_roots）</strong>
            <span class="field-hint">默认工作区会自动包含；这里可追加额外允许 Hub 远程目录选择器浏览的绝对路径（最多 {info.limit} 个）。</span>
          </div>
          <span class="browse-roots-count mono">已配置 {draft.form.length}/{info.limit}</span>
        </div>

        {draft.form.length === 0 ? (
          <p class="field-hint">未配置额外根目录，当前只对外发布默认工作区及其他来源的有效目录。</p>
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
                      aria-label={`可浏览根目录 ${index + 1}`}
                      spellcheck={false}
                      disabled={disabled}
                      onInput={event => changeRow(row.key, (event.currentTarget as HTMLInputElement).value)}
                    />
                    <IconButton icon="x" label={`移除目录 ${row.value || index + 1}`} size="sm" disabled={disabled}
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
            添加目录
          </Button>
          <Button type="submit" variant="primary" icon="check" disabled={!canSubmit} busy={draft.saving}>
            保存目录配置
          </Button>
          {draft.dirty && !disabled && <Button size="sm" variant="ghost" onClick={reload}>取消更改</Button>}
        </div>
      </form>

      <div class="browse-roots-published">
        <div class="browse-roots-head">
          <div>
            <strong>{browseRootsPublishedTitle(info, running)}</strong>
            <span class="field-hint">
              目录选择器只枚举这些根；建群/邀请手填根外绝对路径时走接收端只读核对和单次确认，不会新增浏览根。实际执行权限仍由接收端和原生 Harness 决定。
            </span>
          </div>
          <span class="browse-roots-meta">
            <span class="browse-roots-count mono">{info.live && !info.live.isCurrent ? '上次发布' : '已发布'} {publishedNow.length}/{info.limit}</span>
            <Button size="sm" variant="ghost" icon="restart" busy={diagnosing} onClick={() => void recheckDiagnostics()}>重新检测</Button>
          </span>
        </div>

        {publishedNow.length === 0 ? (
          <p class="field-hint">
            {diagState === 'pending' && !info.live
              ? '正在后台检测候选目录…'
              : '当前没有有效的可发布根目录，请检查默认工作区或配置路径是否存在且可访问。'}
          </p>
        ) : (
          <ul class="browse-roots-facts">
            {publishedNow.map(root => {
              const entry = publishedEntries.find(item => item.canonical === root);
              return (
                <li key={root}>
                  <span class="mono browse-roots-path">{root}</span>
                  <span class="browse-roots-meta">
                    {entry && <span class="browse-roots-tag">{browseRootSourceLabel(entry.source)}</span>}
                    <button type="button" class="fact-copy" aria-label={`复制根目录 ${root}`} title="复制"
                      onClick={async () => notify(await copyText(root), '复制根目录', root)}>
                      <Icon name="copy" size={14} />
                    </button>
                  </span>
                </li>
              );
            })}
          </ul>
        )}

        {diagState === 'pending' && info.live && (
          <p class="field-hint">正在后台检测当前配置文件的候选目录（不会阻塞页面刷新）…</p>
        )}

        {pendingRestart && effectiveRoots && (
          <div class="browse-roots-sub">
            <span class="field-hint">重启后将发布（{effectiveRoots.length}/{info.limit}）：</span>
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
            <span class="field-hint">未发布的候选路径（重启时会被跳过）：</span>
            <ul class="browse-roots-dropped">
              {droppedEntries.map((item, idx) => (
                <li key={`${item.source}-${item.raw}-${idx}`}>
                  <span class="mono browse-roots-path">{item.raw}</span>
                  <span class="browse-roots-drop-reason">{browseRootSourceLabel(item.source)} · {browseRootDropReason(item.reason)}</span>
                </li>
              ))}
            </ul>
          </div>
        )}
      </div>
    </div>
  );
}
