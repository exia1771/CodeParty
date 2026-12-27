import { usePicker } from './Picker.tsx';
import { effortLabel } from '../lib/settings.ts';
import { resolvedLang, t } from '../i18n.ts';
import { Icon } from './icons.tsx';

export function EffortPicker({ choices, selected, onChange, label, loading }: {
  choices: string[]; selected: string[]; onChange: (values: string[]) => void; label: string; loading: boolean;
}) {
  const { trigger, popup, open, setOpen } = usePicker<HTMLButtonElement>();
  const lang = resolvedLang.value;
  const names = selected.map(level => effortLabel(level, lang));
  const summary = loading ? t('读取中…', 'Loading…')
    : !choices.length ? t('无可调级别', 'Not adjustable')
    : !names.length ? t('未选择', 'None selected')
    : names.length <= 2 ? names.join(', ') : t(`已选 ${names.length} 项`, `${names.length} selected`);

  return <div class="effort-picker" onKeyDown={event => {
    if (open && event.key === 'Escape') {
      event.preventDefault();
      setOpen(false);
      trigger.current?.focus({ preventScroll: true });
    }
  }}>
    <button ref={trigger} type="button" class="input effort-trigger"
      aria-label={label} aria-expanded={open} aria-haspopup="dialog" disabled={loading || !choices.length}
      title={names.join(', ') || summary} onClick={() => setOpen(!open)}>
      <span>{summary}</span>{choices.length > 0 && !loading && <Icon name="down" size={15} />}
    </button>
    {open && <div ref={popup} role="dialog" aria-label={label} class="effort-popup">
      {choices.map(level => <label key={level}>
        <input type="checkbox" checked={selected.includes(level)}
          onChange={event => onChange(event.currentTarget.checked
            ? [...selected, level] : selected.filter(value => value !== level))} />
        {effortLabel(level, lang)}
      </label>)}
    </div>}
  </div>;
}
