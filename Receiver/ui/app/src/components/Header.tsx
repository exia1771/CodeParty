import { isExternalManaged, isRunning, restart, restartLabel, start, startLabel, stop, stopLabel, uninstall } from '../actions.tsx';
import { t } from '../i18n.ts';
import { busy, run, select, selectTab, state, TABS } from '../store.ts';
import { readinessOf } from '../lib/readiness.ts';
import type { Integration, Target } from '../types.ts';
import { Icon } from './icons.tsx';
import { ReceiverName } from './Receivers.tsx';
import { Button, IconButton } from './ui.tsx';

const TAB_ICON: Record<string, string> = { overview: 'compass', models: 'chip', extensions: 'puzzle', access: 'shield', logs: 'scroll' };

export function availableTabs(integration: Integration, target: Target) {
  return TABS.filter(item => {
    if (item.id === 'models') return Boolean(target.settings) || ['codex-app-server', 'dsh-acp', 'claude-code', 'antigravity', 'minimax-code'].includes(integration.name);
    if (item.id === 'extensions') return Boolean(target.extensions) || Boolean(target.sharedMcp?.entries?.length);
    return true;
  });
}

export function Header({ integration, target, active, expanded, onExpand }: {
  integration: Integration; target: Target; active: string; expanded: boolean; onExpand: () => void;
}) {
  const running = isRunning(target);
  const externalManaged = isExternalManaged(target);
  const tabs = availableTabs(integration, target);
  const experimental = target.experimental || integration.experimental;
  const readiness = readinessOf(integration, target, state.value?.credentialSaved ?? false, t);
  const issue = readiness.items.find(item => item.severity !== 'ready');
  const health = readiness.state === 'ready' ? t('全部就绪', 'All ready')
    : [readiness.blocking ? t(`${readiness.blocking} 阻塞`, `${readiness.blocking} blocker(s)`) : '',
      readiness.attention ? t(`${readiness.attention} 待确认`, `${readiness.attention} to confirm`) : ''].filter(Boolean).join(' · ');
  return (
    <header class="instance-head">
      <div class="instance-top">
        <ReceiverName integration={integration} target={target} />
        <button type="button" class={`readiness-pill is-${readiness.state}`} onClick={() => selectTab('overview')}
          title={issue?.title ?? t('全部就绪', 'All ready')}>
          <Icon name={readiness.state === 'ready' ? 'check' : readiness.state === 'blocked' ? 'alert' : 'info'} size={13} />
          <span>{health}</span>
        </button>
        <span class="spacer" />
        <IconButton icon={expanded ? 'shrink' : 'expand'} label={expanded ? t('还原宽度', 'Restore width') : t('展开至全屏', 'Expand')} onClick={onExpand} />
        <IconButton icon="x" label={t('关闭实例详情', 'Close receiver details')} onClick={() => select(null, 'overview')} />
      </div>
      <div class="instance-toolbar">
        <div class="instance-info">
          <span class={`tone-text-${target.status.tone}`} title={target.status.detail ?? target.status.text}>{target.status.text}</span>
          {externalManaged && <span class="tag tag-warn" title={target.managementHint ?? undefined}>{t('外部托管（只读）', 'External (Read-Only)')}</span>}
          {experimental && <span class="tag tag-warn" title={experimental}>{t('实验性', 'Experimental')}</span>}
        </div>
        <div class="instance-actions">
          {typeof target.autostart === 'boolean' && (
            <Button disabled={Boolean(busy.value)} aria-pressed={target.autostart} icon={target.autostart ? 'check' : undefined}
              onClick={() => void run(target.autostart ? t('关闭自启', 'Disable autostart') : t('开启自启', 'Enable autostart'),
                '/api/action', { target: target.target, action: target.autostart ? 'autostart-disable' : 'autostart-enable' })}>
              {state.value?.manager === 'node' ? t('随总控自启', 'Auto-start with console') : t('开机时启动', 'Start on boot')}
            </Button>
          )}
          {running
            ? <Button icon="stop" disabled={externalManaged || !!busy.value} title={externalManaged ? (target.managementHint ?? undefined) : undefined} onClick={() => stop(target)} busy={busy.value === stopLabel(target)}>{t('停止', 'Stop')}</Button>
            : <Button icon="play" variant="primary" disabled={externalManaged || !!busy.value} title={externalManaged ? (target.managementHint ?? undefined) : undefined} onClick={() => start(target)} busy={busy.value === startLabel(target)}>{t('启动', 'Start')}</Button>}
          <Button icon="restart" disabled={externalManaged || !!busy.value} title={externalManaged ? (target.managementHint ?? undefined) : undefined} onClick={() => restart(target)} busy={busy.value === restartLabel(target)}>{t('重启', 'Restart')}</Button>
          <Button variant="danger" icon="trash" disabled={externalManaged || !!busy.value} title={externalManaged ? (target.managementHint ?? undefined) : undefined} onClick={() => uninstall(target)}>{t('卸载', 'Uninstall')}</Button>
        </div>
      </div>
      <nav class="tabs" role="tablist" aria-label={t('实例页面', 'Instance tabs')}>
        {tabs.map(item => (
          <button type="button" role="tab" aria-selected={active === item.id} class={active === item.id ? 'is-active' : ''}
            onClick={() => selectTab(item.id)} title={`${item.label} (${item.key})`}>
            <Icon name={TAB_ICON[item.id]} size={16} />
            <span>{item.label}</span>
          </button>
        ))}
      </nav>
    </header>
  );
}
