import type { ButtonHTMLAttributes, ComponentChildren } from 'preact';
import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { langMsg, t, type Lang } from '../i18n.ts';
import { Icon } from './icons.tsx';
import type { Tone } from '../types.ts';
import type { Pair } from '../lib/extensions.ts';
import { rowKey } from '../lib/settings.ts';

export const TONE_LABEL: Record<Tone, string> = {
  get ok() { return t('工作中', 'Working'); },
  get wait() { return t('等待中', 'Waiting'); },
  get warn() { return t('注意', 'Attention'); },
  get error() { return t('需要处理', 'Action Needed'); },
  get off() { return t('已停止', 'Stopped'); },
};

/** The status orb. Its glow is the page's one loud element; the label keeps it readable without color. */
export function Beacon({ tone, size = 'sm', label }: { tone: Tone; size?: 'sm' | 'lg'; label?: boolean }) {
  return (
    <span class={`beacon beacon-${size} tone-${tone}`} role="img" aria-label={TONE_LABEL[tone]}>
      <span class="beacon-core" />
      {size === 'lg' && <span class="beacon-ring" />}
      {label && <span class="beacon-label">{TONE_LABEL[tone]}</span>}
    </span>
  );
}

type ButtonProps = Omit<ButtonHTMLAttributes<HTMLButtonElement>, 'icon' | 'size' | 'type'> & {
  icon?: string; variant?: 'primary' | 'ghost' | 'danger' | 'danger-solid' | 'soft' | 'plain'; size?: 'sm' | 'md';
  busy?: boolean; kbd?: string; disabled?: boolean; type?: 'button' | 'submit';
};
export function Button({ icon, variant = 'soft', size = 'md', busy, kbd, children, class: className, type = 'button', disabled, ...rest }: ButtonProps) {
  return (
    <button type={type} class={`btn btn-${variant} btn-${size} ${busy ? 'is-busy' : ''} ${className ?? ''}`} disabled={disabled || busy} {...rest}>
      {busy ? <span class="spinner" aria-hidden="true" /> : icon ? <Icon name={icon} size={size === 'sm' ? 15 : 17} /> : null}
      {children && <span>{children}</span>}
      {kbd && <Kbd>{kbd}</Kbd>}
    </button>
  );
}

export function IconButton({ icon, label, ...rest }: Omit<ButtonProps, 'children'> & { icon: string; label: string }) {
  return <Button icon={icon} aria-label={label} title={label} variant="ghost" class="btn-icon" {...rest} />;
}

export const Kbd = ({ children }: { children: ComponentChildren }) => <kbd class="kbd">{children}</kbd>;

export function Field({ label, hint, error, children, wide }: { label: ComponentChildren; hint?: ComponentChildren; error?: string | null; children: ComponentChildren; wide?: boolean }) {
  return (
    <label class={`field ${wide ? 'field-wide' : ''} ${error ? 'has-error' : ''}`}>
      <span class="field-label">{label}</span>
      {children}
      {error ? <span class="field-error">{error}</span> : hint ? <span class="field-hint">{hint}</span> : null}
    </label>
  );
}

export function Notice({ tone = 'info', icon, title, children }: { tone?: 'info' | 'warn' | 'error' | 'ok'; icon?: string; title?: ComponentChildren; children?: ComponentChildren }) {
  return (
    <div class={`notice notice-${tone}`} role={tone === 'error' ? 'alert' : undefined}>
      <Icon name={icon ?? (tone === 'info' ? 'info' : tone === 'ok' ? 'check' : 'alert')} />
      <div>{title && <strong class="notice-title">{title}</strong>}{children}</div>
    </div>
  );
}

export function Segmented<T extends string>({ value, options, onChange, label }: { value: T; options: { value: T; label: ComponentChildren; icon?: string }[]; onChange: (value: T) => void; label: string }) {
  return (
    <div class="segmented" role="radiogroup" aria-label={label}>
      {options.map(option => (
        <button type="button" role="radio" aria-checked={option.value === value} class={option.value === value ? 'on' : ''} onClick={() => onChange(option.value)}>
          {option.icon && <Icon name={option.icon} size={15} />}{option.label}
        </button>
      ))}
    </div>
  );
}

export function Switch({ checked, onChange, label }: { checked: boolean; onChange: (value: boolean) => void; label: ComponentChildren }) {
  return (
    <label class="switch">
      <input type="checkbox" role="switch" checked={checked} onChange={event => onChange((event.currentTarget as HTMLInputElement).checked)} />
      <span class="switch-track"><span class="switch-thumb" /></span>
      <span>{label}</span>
    </label>
  );
}

export function Section({ title, icon, actions, children, description, id }: { title: ComponentChildren; icon?: string; actions?: ComponentChildren; description?: ComponentChildren; children: ComponentChildren; id?: string }) {
  return (
    <section class="section" id={id}>
      <header class="section-head">
        <h3>{icon && <Icon name={icon} />}{title}</h3>
        {actions && <div class="section-actions">{actions}</div>}
      </header>
      {description && <p class="section-desc">{description}</p>}
      {children}
    </section>
  );
}

/** Name → value rows (env var references, header names); Enter in the last row adds one. */
export function PairsEditor({ pairs, onChange, nameLabel, valueLabel, namePlaceholder, valuePlaceholder }: {
  pairs: Pair[]; onChange: (pairs: Pair[]) => void; nameLabel: string; valueLabel: string; namePlaceholder?: string; valuePlaceholder?: string;
}) {
  const update = (key: string, patch: Partial<Pair>) => onChange(pairs.map(pair => pair.key === key ? { ...pair, ...patch } : pair));
  return (
    <div class="pairs">
      {pairs.length > 0 && <div class="pairs-head"><span>{nameLabel}</span><span>{valueLabel}</span><span /></div>}
      {pairs.map(pair => (
        <div class="pairs-row" key={pair.key}>
          <input class="input mono" value={pair.name} placeholder={namePlaceholder} aria-label={nameLabel} spellcheck={false}
            onInput={event => update(pair.key, { name: (event.currentTarget as HTMLInputElement).value })} />
          <input class="input mono" value={pair.value} placeholder={valuePlaceholder} aria-label={valueLabel} spellcheck={false}
            onInput={event => update(pair.key, { value: (event.currentTarget as HTMLInputElement).value })}
            onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); onChange([...pairs, { key: rowKey(), name: '', value: '' }]); } }} />
          <IconButton icon="x" label={t(`移除 ${pair.name || '这一行'}`, `Remove ${pair.name || 'row'}`)} size="sm" onClick={() => onChange(pairs.filter(item => item.key !== pair.key))} />
        </div>
      ))}
      <Button icon="plus" size="sm" variant="plain" onClick={() => onChange([...pairs, { key: rowKey(), name: '', value: '' }])}>{t('添加一行', 'Add row')}</Button>
    </div>
  );
}

/** An ordered list of strings as chips; type and press Enter to add, paste several lines at once. */
export function ListEditor({ values, onChange, placeholder, label }: { values: string[]; onChange: (values: string[]) => void; placeholder?: string; label: string }) {
  const [text, setText] = useState('');
  const add = (raw: string) => {
    const items = raw.split('\n').map(item => item.trim()).filter(Boolean);
    if (items.length) onChange([...values, ...items]);
    setText('');
  };
  return (
    <div class="list-editor" role="group" aria-label={label}>
      {values.map((value, index) => (
        <span class="token" key={`${index}:${value}`}>
          <span class="mono">{value}</span>
          <button type="button" aria-label={t(`移除 ${value}`, `Remove ${value}`)} onClick={() => onChange(values.filter((_, i) => i !== index))}><Icon name="x" size={12} /></button>
        </span>
      ))}
      <input class="list-editor-input mono" value={text} placeholder={values.length ? '' : placeholder} aria-label={label} spellcheck={false}
        onInput={event => setText((event.currentTarget as HTMLInputElement).value)}
        onPaste={event => {
          const pasted = event.clipboardData?.getData('text') ?? '';
          if (pasted.includes('\n')) { event.preventDefault(); add(pasted); }
        }}
        onKeyDown={event => {
          if (event.key === 'Enter') { event.preventDefault(); add(text); }
          else if (event.key === 'Backspace' && !text && values.length) onChange(values.slice(0, -1));
        }}
        onBlur={() => text.trim() && add(text)} />
    </div>
  );
}

/** A monospace JSON editor: tab indents, the parse result shows live under it. */
export function JsonEditor({ value, onChange, error, label, rows = 18 }: { value: string; onChange: (value: string) => void; error?: string | null; label: string; rows?: number }) {
  const ref = useRef<HTMLTextAreaElement>(null);
  const lines = value.split('\n').length;
  return (
    <div class={`json-editor ${error ? 'has-error' : ''}`}>
      <div class="json-gutter" aria-hidden="true">{Array.from({ length: Math.max(lines, rows) }, (_, i) => <span>{i + 1}</span>)}</div>
      <textarea ref={ref} class="json-text" value={value} rows={Math.max(rows, lines + 1)} spellcheck={false} aria-label={label}
        onInput={event => onChange((event.currentTarget as HTMLTextAreaElement).value)}
        onKeyDown={event => {
          if (event.key !== 'Tab') return;
          event.preventDefault();
          const area = event.currentTarget as HTMLTextAreaElement;
          const { selectionStart: start, selectionEnd: end } = area;
          const next = `${area.value.slice(0, start)}  ${area.value.slice(end)}`;
          onChange(next);
          requestAnimationFrame(() => { area.selectionStart = area.selectionEnd = start + 2; });
        }} />
      <div class="json-status">{error ? <><Icon name="alert" size={14} />{error}</> : <><Icon name="check" size={14} />{t('格式正确，内容已同步到表格', 'Valid JSON; synced with table')}</>}</div>
    </div>
  );
}

/**
 * Bottom bar for an editor: what changed, what blocks saving, and the save itself (Ctrl+S).
 * Rendered only while there is something to say.
 */
export function SaveBar({ dirty, conflict, saving, problems, error, onSave, onDiscard, onReload, note, saveLabel }: {
  dirty: boolean; conflict: boolean; saving: boolean; problems: { where: string; message: string }[];
  error?: string | null;
  onSave: () => void; onDiscard: () => void; onReload: () => void; note?: ComponentChildren; saveLabel?: string;
}) {
  const [showProblems, setShowProblems] = useState(false);
  useEffect(() => {
    const key = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 's') {
        event.preventDefault();
        if (document.querySelector('.modal-backdrop')) return;
        if (dirty && !conflict && !saving && problems.length === 0) onSave();
        else if (problems.length) setShowProblems(true);
      }
    };
    window.addEventListener('keydown', key);
    return () => window.removeEventListener('keydown', key);
  }, [dirty, conflict, saving, problems.length, onSave]);
  if (!dirty && !conflict) return null;
  const resolvedSaveLabel = saveLabel ?? t('保存', 'Save');
  return (
    <div class={`savebar ${conflict ? 'is-conflict' : ''} ${error && !conflict ? 'is-error' : ''}`} role="region" aria-label={t('未保存的修改', 'Unsaved changes')}>
      {error && !conflict && <div class="savebar-error" role="alert"><Icon name="alert" size={15} /><span><strong>{t('保存失败，修改还在：', 'Save failed; changes retained: ')}</strong>{error}</span></div>}
      {showProblems && problems.length > 0 && (
        <ul class="savebar-problems">
          {problems.map(problem => <li><strong>{problem.where}</strong>{problem.message}</li>)}
        </ul>
      )}
      <div class="savebar-main">
        {(!error || conflict || problems.length > 0) && <div class="savebar-text">
          {conflict
            ? <><Icon name="alert" /><span><strong>{t('已保存的配置在别处更新了。', 'Saved configuration changed elsewhere.')}</strong>{t('你的草稿还在；重新载入后再改。', 'Your draft is preserved; reload before editing again.')}</span></>
            : problems.length
              ? <button type="button" class="linkish" onClick={() => setShowProblems(!showProblems)}><Icon name="alert" />{t(`${problems.length} 处需要修正`, `${problems.length} issue(s) to fix`)}</button>
              : <><span class="savebar-dot" />{t('有未保存的修改', 'Unsaved changes')}{note && <span class="savebar-note">{note}</span>}</>}
        </div>}
        <div class="savebar-actions">
          {conflict
            ? <Button icon="restart" onClick={onReload} variant="primary">{t('重新载入已保存配置', 'Reload saved configuration')}</Button>
            : <>
                <Button variant="ghost" onClick={onDiscard}>{t('放弃修改', 'Discard')}</Button>
                <Button variant="primary" icon="check" busy={saving} disabled={problems.length > 0} onClick={onSave} kbd="Ctrl S">{error ? t('重试保存', 'Retry Save') : resolvedSaveLabel}</Button>
              </>}
        </div>
      </div>
    </div>
  );
}

/** A modal dialog: focus moves in, Esc and the backdrop close it, focus returns afterwards. */
export function Modal({ title, onClose, children, footer, size = 'md', icon, labelledBy, danger }: {
  title: ComponentChildren; onClose: () => void; children: ComponentChildren; footer?: ComponentChildren; size?: 'sm' | 'md' | 'lg'; icon?: string; labelledBy?: string; danger?: boolean;
}) {
  const ref = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const previous = document.activeElement as HTMLElement | null;
    const node = ref.current!;
    const first = node.querySelector<HTMLElement>('[data-autofocus]')
      ?? node.querySelector<HTMLElement>('.modal-body :is(input:not([type=hidden]):not([type=radio]):not([type=checkbox]),select,textarea)')
      ?? node.querySelector<HTMLElement>('.modal-foot button.btn-primary, .modal-foot button')
      ?? node.querySelector<HTMLElement>('.modal-head button');
    first?.focus();
    const key = (event: KeyboardEvent) => {
      if (event.target instanceof HTMLOptionElement) return;
      if (event.key === 'Escape') { event.stopPropagation(); onClose(); }
      if (event.key === 'Tab') {
        const items = [...node.querySelectorAll<HTMLElement>('input,select,textarea,button,a[href]')].filter(item => !item.hasAttribute('disabled') && item.offsetParent !== null);
        if (!items.length) return;
        const [head, tail] = [items[0], items[items.length - 1]];
        if (event.shiftKey && document.activeElement === head) { event.preventDefault(); tail.focus(); }
        else if (!event.shiftKey && document.activeElement === tail) { event.preventDefault(); head.focus(); }
      }
    };
    node.addEventListener('keydown', key);
    return () => { node.removeEventListener('keydown', key); previous?.focus?.(); };
  }, []);
  const id = labelledBy ?? 'modal-title';
  return (
    <div class="modal-backdrop" onMouseDown={event => { if (event.target === event.currentTarget) onClose(); }}>
      <div ref={ref} class={`modal modal-${size} ${danger ? 'modal-danger' : ''}`} role="dialog" aria-modal="true" aria-labelledby={id}>
        <header class="modal-head">
          <h2 id={id}>{icon && <Icon name={icon} />}{title}</h2>
          <IconButton icon="x" label={t('关闭', 'Close')} onClick={onClose} />
        </header>
        <div class="modal-body">{children}</div>
        {footer && <footer class="modal-foot">{footer}</footer>}
      </div>
    </div>
  );
}

export function relativeTime(iso: string | null, lang: Lang = 'zh-CN'): string {
  if (!iso) return langMsg('没有记录', 'No record', lang);
  const seconds = Math.round((Date.now() - Date.parse(iso)) / 1000);
  if (Number.isNaN(seconds)) return iso;
  if (seconds < 45) return langMsg('刚刚', 'Just now', lang);
  if (seconds < 3600) {
    const minutes = Math.round(seconds / 60);
    return langMsg(`${minutes} 分钟前`, `${minutes}m ago`, lang);
  }
  if (seconds < 86400) {
    const hours = Math.round(seconds / 3600);
    return langMsg(`${hours} 小时前`, `${hours}h ago`, lang);
  }
  const days = Math.round(seconds / 86400);
  return langMsg(`${days} 天前`, `${days}d ago`, lang);
}

export async function copyText(text: string) {
  try { await navigator.clipboard.writeText(text); return true; } catch { return false; }
}
