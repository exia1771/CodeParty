import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'preact/hooks';
import { api } from '../api.ts';
import { Icon } from '../components/icons.tsx';
import { Button, copyText, Kbd, Switch } from '../components/ui.tsx';
import { matchesFilter, parseLogs } from '../lib/logs.ts';
import { lastRefresh, notify, within } from '../store.ts';
import type { Target } from '../types.ts';

const LEVELS = [
  { id: 'error', label: '错误' },
  { id: 'warn', label: '警告' },
  { id: 'info', label: '信息' },
];

export function Logs({ target }: { target: Target }) {
  const [text, setText] = useState<string | null>(null);
  const [filter, setFilter] = useState('');
  const [levels, setLevels] = useState(new Set(['error', 'warn', 'info']));
  const [follow, setFollow] = useState(true);
  const box = useRef<HTMLDivElement>(null);
  const filterRef = useRef<HTMLInputElement>(null);

  const load = async () => {
    const next = await api<string | { output?: string }>(`/api/logs?target=${encodeURIComponent(target.target)}`).catch(() => ({ output: '读取失败。' }));
    setText(typeof next === 'string' ? next : next.output ?? '读取失败。');
  };
  // Reload whenever the page refreshes its state (every few seconds while visible).
  useEffect(() => { load(); }, [target.target, lastRefresh.value]);

  useEffect(() => {
    const key = (event: KeyboardEvent) => {
      const typing = within(event);
      if (event.key === '/' && !typing) { event.preventDefault(); filterRef.current?.focus(); }
    };
    window.addEventListener('keydown', key);
    return () => window.removeEventListener('keydown', key);
  }, []);

  const lines = useMemo(() => parseLogs(text ?? ''), [text]);
  const shown = useMemo(() => lines.filter(line => matchesFilter(line, filter, levels)), [lines, filter, levels]);
  const counts = useMemo(() => ({
    error: lines.filter(line => line.level === 'error').length,
    warn: lines.filter(line => line.level === 'warn').length,
  }), [lines]);

  // Following keeps the newest line in view; otherwise the position stays where the reader left it.
  useLayoutEffect(() => {
    if (follow && box.current) box.current.scrollTop = box.current.scrollHeight;
  }, [shown, follow]);

  return (
    <div class="tab-body logs-body">
      <div class="log-toolbar">
        <div class="log-search">
          <Icon name="search" size={16} />
          <input ref={filterRef} class="input" value={filter} placeholder="筛选日志" aria-label="筛选日志" spellcheck={false}
            onInput={event => setFilter((event.currentTarget as HTMLInputElement).value)}
            onKeyDown={event => { if (event.key === 'Escape') { setFilter(''); (event.currentTarget as HTMLInputElement).blur(); } }} />
          {!filter && <Kbd>/</Kbd>}
        </div>
        <div class="log-levels" role="group" aria-label="级别">
          {LEVELS.map(level => {
            const on = levels.has(level.id);
            const count = level.id === 'error' ? counts.error : level.id === 'warn' ? counts.warn : null;
            return (
              <button type="button" aria-pressed={on} class={`chip chip-${level.id} ${on ? 'on' : ''}`} onClick={() => {
                const next = new Set(levels);
                if (on) next.delete(level.id); else next.add(level.id);
                setLevels(next);
              }}>{level.label}{count ? <span class="chip-count">{count}</span> : null}</button>
            );
          })}
        </div>
        <span class="spacer" />
        <Switch checked={follow} onChange={setFollow} label="跟随最新" />
        <Button size="sm" variant="ghost" icon="copy" onClick={async () => notify(await copyText(shown.map(line => `${line.time} ${line.text}`).join('\n')), '复制日志', `${shown.length} 行`)}>复制</Button>
        <Button size="sm" variant="ghost" icon="restart" onClick={load}>刷新</Button>
      </div>
      <div ref={box} class="log-view" tabIndex={0} aria-label={`${target.target} 日志`}
        onScroll={event => {
          const node = event.currentTarget as HTMLDivElement;
          const atBottom = node.scrollHeight - node.scrollTop - node.clientHeight < 24;
          if (follow && !atBottom) setFollow(false);
        }}>
        {text === null && <p class="log-empty">正在读取…</p>}
        {text !== null && lines.length === 0 && <p class="log-empty">还没有日志。</p>}
        {text !== null && lines.length > 0 && shown.length === 0 && <p class="log-empty">没有符合筛选的日志。</p>}
        {shown.map(line => (
          <div class={`log-line log-${line.level}`} key={line.id}>
            <span class="log-time">{line.time}</span>
            <span class="log-level" aria-hidden="true" />
            {line.event
              ? <span class="log-content"><span class="log-event">{line.event}</span>{line.fields.map(([key, value]) => <span class="log-field"><span>{key}</span>{value}</span>)}</span>
              : <span class="log-content">{line.text}</span>}
          </div>
        ))}
      </div>
      {!follow && (
        <button type="button" class="log-jump" onClick={() => setFollow(true)}><Icon name="arrowDown" size={15} />回到最新</button>
      )}
    </div>
  );
}
