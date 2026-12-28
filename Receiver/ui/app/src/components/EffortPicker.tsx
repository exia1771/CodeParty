import { useLayoutEffect, useRef } from 'preact/hooks';
import { usePicker } from './Picker.tsx';
import { effortLabel } from '../lib/settings.ts';
import { resolvedLang, t } from '../i18n.ts';
import { Icon } from './icons.tsx';

function EffortSummary({ text }: { text: string }) {
  const viewport = useRef<HTMLSpanElement>(null);
  const content = useRef<HTMLSpanElement>(null);
  useLayoutEffect(() => {
    const box = viewport.current!;
    const line = content.current!;
    const resize = new ResizeObserver(() => {
      line.classList.toggle('scrolling', line.offsetWidth > box.clientWidth);
      line.style.setProperty('--duration', Math.max(6, line.offsetWidth / 32) + 's');
    });
    resize.observe(box);
    resize.observe(line);
    return () => resize.disconnect();
  }, []);
  return <span class="effort-summary" ref={viewport}><span ref={content} data-text={text}>{text}</span></span>;
}

export function EffortPicker({ choices, selected, onChange, label }: {
  choices: string[]; selected: string[]; onChange: (values: string[]) => void; label: string;
}) {
  const { trigger, popup, open, setOpen } = usePicker<HTMLButtonElement>();
  const lang = resolvedLang.value;
  const names = selected.map(level => effortLabel(level, lang));
  const summary = !choices.length ? t('无可调级别', 'Not adjustable')
    : names.join(', ') || t('未选择', 'None selected');

  return <div class="effort-picker" onKeyDown={event => {
    if (open && event.key === 'Escape') {
      event.preventDefault();
      setOpen(false);
      trigger.current?.focus({ preventScroll: true });
    }
  }}>
    <button ref={trigger} type="button" class="input effort-trigger"
      aria-label={label} aria-expanded={open} aria-haspopup="dialog" disabled={!choices.length}
      title={summary} onClick={() => setOpen(!open)}>
      <EffortSummary text={summary} />{choices.length > 0 && <Icon name="down" size={15} />}
    </button>
    {open && <div ref={popup} role="dialog" aria-label={label} class="effort-popup">
      {choices.map(level => <label key={level}>
        <input type="checkbox" checked={selected.includes(level)}
          onChange={event => onChange(event.currentTarget.checked
            ? [...selected, level] : selected.filter(value => value !== level))} />
        <Icon name="check" size={16} />{effortLabel(level, lang)}
      </label>)}
    </div>}
  </div>;
}
