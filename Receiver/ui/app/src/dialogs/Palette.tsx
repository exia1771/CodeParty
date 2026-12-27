import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { isExternalManaged, isRunning, restart, start, stop } from '../actions.tsx';
import { availableTabs } from '../components/Header.tsx';
import { Icon } from '../components/icons.tsx';
import { Beacon, Kbd } from '../components/ui.tsx';
import { cycleTheme } from '../components/Theme.tsx';
import { resolvedLang, setLangPref, t } from '../i18n.ts';
import { current, dialog, openUpdates, refresh, select, targets } from '../store.ts';
import type { Tone } from '../types.ts';

interface Command { id: string; label: string; hint?: string; icon?: string; tone?: Tone; run: () => void; keywords?: string }

/** Subsequence match with a bonus for consecutive and word-start hits; null when it does not match. */
function score(query: string, text: string): number | null {
  if (!query) return 0;
  const q = query.toLowerCase();
  const t = text.toLowerCase();
  let position = -1;
  let total = 0;
  for (const char of q) {
    const next = t.indexOf(char, position + 1);
    if (next < 0) return null;
    total += next === position + 1 ? 3 : 1;
    if (next === 0 || /[\s@\-_/]/.test(t[next - 1])) total += 2;
    position = next;
  }
  return total - t.length * 0.01;
}

export function Palette() {
  const lang = resolvedLang.value;
  const [query, setQuery] = useState('');
  const [index, setIndex] = useState(0);
  const list = useRef<HTMLUListElement>(null);
  const close = () => { dialog.value = null; };

  const commands = useMemo<Command[]>(() => {
    const result: Command[] = [];
    const here = current.value;
    if (here) {
      const { integration, target } = here;
      for (const item of availableTabs(integration, target)) {
        result.push({ id: `tab:${item.id}`, label: t(`打开${item.label}`, `Open ${item.label}`), hint: target.target, icon: 'chevron', run: () => select(target.target, item.id), keywords: item.id });
      }
      if (!isExternalManaged(target)) {
        if (isRunning(target)) result.push({ id: 'stop', label: t(`停止 ${target.target}`, `Stop ${target.target}`), icon: 'stop', run: () => stop(target), keywords: 'stop 停止' });
        else result.push({ id: 'start', label: t(`启动 ${target.target}`, `Start ${target.target}`), icon: 'play', run: () => start(target), keywords: 'start 启动' });
        result.push({ id: 'restart', label: t(`重启 ${target.target}`, `Restart ${target.target}`), icon: 'restart', run: () => restart(target), keywords: 'restart 重启' });
      }
    }
    for (const { integration, target } of targets.value) {
      result.push({ id: `go:${target.target}`, label: target.target, hint: target.status.text, tone: target.status.tone, run: () => select(target.target), keywords: ['go switch 切换', integration.displayName, target.settings?.model, target.workspace].join(' ') });
    }
    result.push(
      { id: 'updates', label: t('程序更新', 'Program Updates'), icon: 'download', run: openUpdates },
      { id: 'settings', label: t('设置', 'Settings'), icon: 'settings', run: () => { dialog.value = 'settings'; } },
      { id: 'add', label: t('添加接收端', 'Add Receiver'), icon: 'plus', run: () => { dialog.value = 'add'; }, keywords: 'install new 添加 安装' },
      { id: 'credential', label: t('接收端凭证', 'Receiver Credential'), icon: 'key', run: () => { dialog.value = 'credential'; }, keywords: 'credential hhr 凭证' },
      { id: 'refresh', label: t('刷新状态', 'Refresh Status'), icon: 'restart', run: () => { refresh(); }, keywords: 'refresh reload 刷新' },
      { id: 'activity', label: t('最近的操作', 'Recent Activity'), icon: 'activity', run: () => { dialog.value = 'activity'; }, keywords: 'history 操作' },
      { id: 'theme', label: t('切换主题', 'Switch Theme'), icon: 'sun', run: cycleTheme, keywords: 'theme dark light 主题' },
      { id: 'lang', label: t('切换语言（Switch to English）', 'Switch Language (切换到简体中文)'), icon: 'globe', run: () => { setLangPref(lang === 'zh-CN' ? 'en' : 'zh-CN'); void refresh(); }, keywords: 'language locale english chinese 语言 中文 英文' },
      { id: 'help', label: t('快捷键', 'Keyboard Shortcuts'), icon: 'keyboard', run: () => { dialog.value = 'help'; }, keywords: 'help shortcuts 快捷键' },
    );
    return result;
  }, [current.value, targets.value, lang]);

  const matches = useMemo(() => commands
    .map(command => ({ command, score: score(query, `${command.label} ${command.hint ?? ''} ${command.keywords ?? ''}`) }))
    .filter(item => item.score !== null)
    .sort((a, b) => (b.score ?? 0) - (a.score ?? 0))
    .map(item => item.command), [commands, query]);

  useEffect(() => { setIndex(0); }, [query]);
  useEffect(() => { list.current?.querySelector('[aria-selected="true"]')?.scrollIntoView({ block: 'nearest' }); }, [index]);

  const choose = (command: Command | undefined) => {
    if (!command) return;
    // Close first: a command may open another dialog.
    close();
    command.run();
  };

  return (
    <div class="modal-backdrop palette-backdrop" onMouseDown={event => { if (event.target === event.currentTarget) close(); }}>
      <div class="palette" role="dialog" aria-modal="true" aria-label={t('命令与跳转', 'Command Palette')}>
        <div class="palette-input">
          <Icon name="search" />
          <input autoFocus value={query} placeholder={t('跳到实例、打开页面、执行操作…', 'Jump to instance, open tab, run action…')} aria-label={t('搜索命令', 'Search commands')} role="combobox" aria-expanded="true" aria-controls="palette-list"
            onInput={event => setQuery((event.currentTarget as HTMLInputElement).value)}
            onKeyDown={event => {
              if (event.key === 'ArrowDown') { event.preventDefault(); setIndex(Math.min(index + 1, matches.length - 1)); }
              else if (event.key === 'ArrowUp') { event.preventDefault(); setIndex(Math.max(index - 1, 0)); }
              else if (event.key === 'Enter') { event.preventDefault(); choose(matches[index]); }
              else if (event.key === 'Escape') { event.preventDefault(); close(); }
            }} />
          <Kbd>Esc</Kbd>
        </div>
        <ul ref={list} class="palette-list" id="palette-list" role="listbox">
          {matches.length === 0 && <li class="palette-empty">{t('没有匹配的命令。', 'No matching commands.')}</li>}
          {matches.map((command, i) => (
            <li role="option" aria-selected={i === index} class={i === index ? 'is-active' : ''}
              onMouseMove={() => setIndex(i)} onClick={() => choose(command)}>
              {command.tone ? <Beacon tone={command.tone} /> : <Icon name={command.icon ?? 'chevron'} size={16} />}
              <span class="palette-label">{command.label}</span>
              {command.hint && <span class="palette-hint">{command.hint}</span>}
            </li>
          ))}
        </ul>
      </div>
    </div>
  );
}
