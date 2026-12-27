import { useId, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { Icon } from './icons.tsx';

export function usePicker<T extends HTMLButtonElement | HTMLInputElement>() {
  const trigger = useRef<T>(null);
  const popup = useRef<HTMLDivElement>(null);
  const [open, setOpen] = useState(false);

  useLayoutEffect(() => {
    if (!open) return;
    const button = trigger.current!;
    const panel = popup.current!;
    // Keep the menu inside the drawer's keyboard order, above its scroll area.
    panel.popover = 'manual';
    panel.showPopover?.();
    const position = () => {
      const rect = button.getBoundingClientRect();
      panel.style.setProperty('--trigger-width', rect.width + 'px');
      const below = innerHeight - rect.bottom - 16;
      const above = rect.top - 16;
      panel.style.maxHeight = Math.min(420, Math.max(above, below)) + 'px';
      panel.style.left = Math.max(10, Math.min(rect.left, innerWidth - panel.offsetWidth - 10)) + 'px';
      panel.style.top = (below >= panel.offsetHeight || below >= above ? rect.bottom + 6 : rect.top - panel.offsetHeight - 6) + 'px';
    };
    const outside = (event: Event) => {
      const target = event.target as Node;
      if (!panel.contains(target) && !button.contains(target)) setOpen(false);
    };
    position();
    const resize = new ResizeObserver(position);
    resize.observe(panel);
    panel.querySelector('input')?.focus({ preventScroll: true });
    document.addEventListener('pointerdown', outside);
    document.addEventListener('focusin', outside);
    window.addEventListener('resize', position);
    const content = button.closest('.content');
    content?.addEventListener('scroll', position);
    return () => {
      resize.disconnect();
      document.removeEventListener('pointerdown', outside);
      document.removeEventListener('focusin', outside);
      window.removeEventListener('resize', position);
      content?.removeEventListener('scroll', position);
    };
  }, [open]);
  return { trigger, popup, open, setOpen };
}

// Editable options for currencies and native model IDs. Keep free text valid
// when an entry is absent from the suggestions.
export function SuggestionInput({ value, choices, label, placeholder, disabled, maxLength, onValue, onFocus, onBlur, rowKey }: {
  value: string; choices: string[]; label: string; placeholder: string; disabled?: boolean; maxLength: number;
  onValue: (value: string) => void; onFocus?: () => void; onBlur?: () => void; rowKey?: string;
}) {
  const { trigger, popup, open, setOpen } = usePicker<HTMLInputElement>();
  const list = useId();
  const [cursor, setCursor] = useState(-1);
  const [filter, setFilter] = useState('');
  const options = choices.filter(item => item.toLowerCase().includes(filter.toLowerCase()));
  const visible = open && options.length > 0;
  function show() {
    setFilter('');
    setCursor(choices.indexOf(value));
    setOpen(choices.length > 0);
  }
  function choose(item: string) {
    onValue(item);
    setOpen(false);
  }
  useLayoutEffect(() => {
    if (visible) popup.current?.children[cursor]?.scrollIntoView({ block: 'nearest' });
  }, [visible, cursor]);
  return <div class="suggestion-field">
    <input ref={trigger} role="combobox" aria-expanded={visible} aria-controls={visible ? list : undefined}
      aria-activedescendant={visible && cursor >= 0 ? list + cursor : undefined} aria-autocomplete="list"
      class="input mono" value={value} disabled={disabled} placeholder={placeholder} data-model-row={rowKey}
      aria-label={label} maxLength={maxLength} autoComplete="off" spellcheck={false}
      onFocus={onFocus} onBlur={() => { setOpen(false); onBlur?.(); }}
      onClick={() => open ? setOpen(false) : show()}
      onInput={event => {
        const text = event.currentTarget.value;
        onValue(text);
        setCursor(-1);
        setFilter(text);
        setOpen(choices.some(item => item.toLowerCase().includes(text.toLowerCase())));
      }}
      onKeyDown={event => {
        if (event.isComposing) return;
        if (event.key === 'Escape' && open) { event.preventDefault(); setOpen(false); }
        if (event.key === 'Enter' && visible && options[cursor]) { event.preventDefault(); choose(options[cursor]); }
        if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
          event.preventDefault();
          if (!visible) show();
          else setCursor(event.key === 'ArrowDown' ? (cursor + 1) % options.length : cursor <= 0 ? options.length - 1 : cursor - 1);
        }
      }} />
    {choices.length > 0 && <Icon name="down" size={14} />}
    {open && <div ref={popup} class="suggestions" role="listbox" id={list} aria-label={label}>
      {options.map((item, index) => <div key={item} id={list + index} role="option" aria-selected={value === item}
        class={index === cursor ? 'highlighted' : ''} onMouseDown={event => event.preventDefault()}
        onClick={event => { event.preventDefault(); choose(item); }}>{item}{item === value && <Icon name="check" size={14} />}</div>)}
    </div>}
  </div>;
}
