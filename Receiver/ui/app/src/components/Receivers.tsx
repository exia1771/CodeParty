import { useEffect, useRef, useState } from 'preact/hooks';
import { isExternalManaged, isRunning, restart, start, stop, uninstall } from '../actions.tsx';
import codex from '../assets/codex.svg';
import claude from '../assets/claude.svg';
import antigravity from '../assets/antigravity.svg';
import deepseek from '../assets/deepseek.svg';
import minimax from '../assets/minimax.svg';
import { dirtyTargets } from '../drafts.ts';
import { resolvedLang, t } from '../i18n.ts';
import { readinessOf, type Readiness } from '../lib/readiness.ts';
import { busy, dialog, select, state, targets } from '../store.ts';
import { RepairButton } from '../tabs/Overview.tsx';
import type { Integration, Target } from '../types.ts';
import { Icon } from './icons.tsx';
import { Button, IconButton, relativeTime } from './ui.tsx';

const brands: Record<string, [string, string]> = {
  'codex-app-server': ['Codex', codex],
  'claude-code': ['Claude Code', claude],
  antigravity: ['Antigravity', antigravity],
  'dsh-acp': ['DeepSeek', deepseek],
  'minimax-code': ['MiniMax Code', minimax],
};

export function ReceiverName({ integration, target }: { integration: Integration; target: Target }) {
  const brand = brands[integration.name];
  const dirty = dirtyTargets.value.has(target.target);
  return (
    <>
      <span class={`vendor vendor-${integration.name}`}>{brand ? <img src={brand[1]} alt="" /> : <Icon name="server" />}</span>
      <span class="receiver-name" title={target.target}>
        <strong>{integration.displayName || brand?.[0] || integration.name}</strong>
        <small>{target.instance ? '@' + target.instance : t('默认实例', 'Default')}</small>
      </span>
      {dirty && <span class="dirty-dot" role="img" title={t('有未保存的修改', 'Unsaved changes')} aria-label={t('有未保存的修改', 'Unsaved changes')} />}
    </>
  );
}

function Actions({ target }: { target: Target }) {
  const [open, setOpen] = useState(false);
  const ref = useRef<HTMLDivElement>(null);
  const running = isRunning(target);
  useEffect(() => {
    if (!open) return;
    const node = ref.current!;
    const close = (event: Event) => { if (!node.contains(event.target as Node)) setOpen(false); };
    const popup = node.querySelector<HTMLElement>('.popup');
    popup?.scrollIntoView({ block: 'nearest' });
    popup?.querySelector('button')?.focus({ preventScroll: true });
    document.addEventListener('pointerdown', close);
    document.addEventListener('focusin', close);
    return () => {
      document.removeEventListener('pointerdown', close);
      document.removeEventListener('focusin', close);
    };
  }, [open]);
  const closeMenu = () => {
    setOpen(false);
    ref.current?.querySelector('button')?.focus({ preventScroll: true });
  };
  return (
    <div class="action-menu" ref={ref} onKeyDown={event => {
      if (open && event.key === 'Escape') { event.preventDefault(); closeMenu(); }
    }}>
      <IconButton icon="more" label={t('更多操作', 'More actions')} aria-expanded={open} onClick={() => setOpen(!open)} />
      {open && <div class="popup" onClick={closeMenu}>
        <Button variant="ghost" icon="compass" onClick={() => select(target.target, 'overview')}>{t('实例详情', 'Instance Details')}</Button>
        <Button variant="ghost" icon="scroll" onClick={() => select(target.target, 'logs')}>{t('查看日志', 'View Logs')}</Button>
        <Button variant="ghost" icon="key" onClick={() => select(target.target, 'access')}>{t('凭据与代理', 'Credentials & Proxy')}</Button>
        {!isExternalManaged(target) && <>
          <Button variant="ghost" icon="restart" disabled={!!busy.value} onClick={() => restart(target)}>{t('重启', 'Restart')}</Button>
          <Button variant="ghost" icon={running ? 'stop' : 'play'} disabled={!!busy.value}
            onClick={() => running ? stop(target) : start(target)}>{running ? t('停止', 'Stop') : t('启动', 'Start')}</Button>
          <Button variant="danger" icon="trash" disabled={!!busy.value} onClick={() => uninstall(target)}>{t('卸载', 'Uninstall')}</Button>
        </>}
      </div>}
    </div>
  );
}

type Group = 'running' | 'attention' | 'stopped';
function groupLabel(group: Group) {
  return { running: t('运行中', 'Running'), attention: t('需处理', 'Needs attention'), stopped: t('已停止', 'Stopped') }[group];
}

function Card({ integration, target, readiness, group }: {
  integration: Integration; target: Target; readiness: Readiness; group: Group;
}) {
  const name = target.target;
  const issue = readiness.open.find(item => item.severity === 'block') ?? readiness.open[0];
  const repair = group === 'attention' && issue;
  const status = target.status;
  const readOnly = isExternalManaged(target);
  const model = target.settings?.invalid ? t('模型配置无效', 'Invalid settings')
    : target.settings?.model || t('原生默认模型', 'Native default');
  const reason = issue?.id === 'service' ? status.text : issue?.title;
  return (
    <article class="receiver-card" aria-label={name}>
      <button type="button" class="card-open" title={[name, status.text, model, target.workspace].filter(Boolean).join(' · ')} aria-label={t(`查看 ${name}`, `Open ${name}`)} onClick={() => select(name, 'overview')} />
      <div class="card-head">
        <ReceiverName integration={integration} target={target} />
        <span class={`status-chip ${group}`} title={status.text}>
          {status.tone === 'wait' && group === 'attention' && !readiness.blocking ? t('等待中', 'Waiting') : groupLabel(group)}
        </span>
        <Actions target={target} />
      </div>
      <div class="card-facts">
        <span title={model}><Icon name="box" size={17} /><span>{model}</span></span>
        <span title={target.workspace ?? undefined}><Icon name="folder" size={17} /><span>{target.workspace || t('工作区未配置', 'No workspace configured')}</span></span>
      </div>
      <div class="card-foot">
        {repair ? <>
          <span class="card-issue" title={issue.detail || reason}><Icon name="alert" size={16} /><span>{reason}</span></span>
          {issue.action && issue.action.kind !== 'start' ? <RepairButton item={issue} target={target} />
            : <Button size="sm" onClick={() => select(name, 'overview')}>{t('查看详情', 'Details')}</Button>}
        </> : <>
          <span class="card-time" title={target.lastEventAt ?? undefined}>
            <Icon name={readOnly ? 'shield' : 'history'} size={16} />
            <span>{readOnly ? t('外部托管 · 只读', 'External · Read-only') : relativeTime(target.lastEventAt, resolvedLang.value)}</span>
          </span>
          <IconButton label={t('查看日志', 'View Logs')} icon="scroll" onClick={() => select(name, 'logs')} />
          {!readOnly && (isRunning(target)
            ? <IconButton icon="restart" label={t('重启', 'Restart')} disabled={!!busy.value} onClick={() => restart(target)} />
            : <Button icon="play" size="sm" disabled={!!busy.value} onClick={() => start(target)}>{t('启动', 'Start')}</Button>)}
        </>}
      </div>
    </article>
  );
}

export function Receivers() {
  const [filter, setFilter] = useState<Group | 'all'>('all');
  const [list, setList] = useState(false);
  const [sort, setSort] = useState('default');
  const rows = targets.value.map(({ integration, target }) => {
    const readiness = readinessOf(integration, target, !!state.value?.credentialSaved, t);
    const stopped = target.status.tone === 'off' && !isRunning(target)
      && readiness.open.every(item => item.id === 'service');
    const group: Group = stopped ? 'stopped' : readiness.state === 'ready' ? 'running' : 'attention';
    return { integration, target, readiness, group };
  });
  const blocked = rows.reduce((sum, row) => sum + row.readiness.blocking, 0);
  const attention = rows.reduce((sum, row) => sum + row.readiness.attention, 0);
  const groups = ['all', 'running', 'attention', 'stopped'] as const;
  const visible = rows.filter(row => filter === 'all' || row.group === filter);
  if (sort === 'name') visible.sort((a, b) => a.target.target.localeCompare(b.target.target));
  if (sort === 'time') visible.sort((a, b) => (Date.parse(b.target.lastEventAt ?? '') || 0) - (Date.parse(a.target.lastEventAt ?? '') || 0));
  return (
    <section class="roster">
      <div class="roster-heading">
        <h1>{t('接收端', 'Receivers')}</h1>
        <Button icon="plus" variant="primary" onClick={() => { dialog.value = 'add'; }}>{t('添加接收端', 'Add Receiver')}</Button>
      </div>
      <div class="roster-tools">
        <div class="roster-filters">
          {groups.map(group => (
            <button type="button" key={group} class={group} aria-pressed={filter === group}
              title={group === 'attention' ? t(`${blocked} 项阻塞 · ${attention} 项待确认`, `${blocked} blocker(s) · ${attention} to confirm`) : undefined} onClick={() => setFilter(group)}>
              {group === 'all' ? t('全部', 'All') : groupLabel(group)}
              <span>{group === 'all' ? rows.length : rows.filter(row => row.group === group).length}</span>
            </button>
          ))}
        </div>
        <label class="roster-sort">
          <Icon name="sort" size={17} />
          <select aria-label={t('排序', 'Sort')} value={sort} onChange={event => setSort(event.currentTarget.value)}>
            <option value="default">{t('默认排序', 'Default')}</option>
            <option value="time">{t('最近活动', 'Recent')}</option>
            <option value="name">{t('按名称', 'Name')}</option>
          </select>
        </label>
        <div class="view-toggle">
          <IconButton label={t('卡片视图', 'Grid view')} icon="grid" aria-pressed={!list} onClick={() => setList(false)} />
          <IconButton label={t('列表视图', 'List view')} icon="list" aria-pressed={list} onClick={() => setList(true)} />
        </div>
      </div>
      <div class={`receiver-grid${list ? ' is-list' : ''}`}>
        {visible.map(row => <Card key={row.target.target} {...row} />)}
      </div>
      {!visible.length && <div class="roster-empty">{t('没有匹配的接收端', 'No matching receivers')}
        <Button variant="plain" onClick={() => setFilter('all')}>{t('查看全部', 'Show all')}</Button>
      </div>}
    </section>
  );
}
