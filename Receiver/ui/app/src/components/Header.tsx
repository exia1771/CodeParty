import { isExternalManaged, isRunning, restart, restartLabel, start, startLabel, stop, stopLabel } from '../actions.tsx';
import { resolvedLang, t } from '../i18n.ts';
import { busy, run, selectTab, state, tab, TABS } from '../store.ts';
import { readinessOf } from '../lib/readiness.ts';
import type { Integration, Target } from '../types.ts';
import { Icon } from './icons.tsx';
import { Beacon, Button, relativeTime, TONE_LABEL } from './ui.tsx';

const TAB_ICON: Record<string, string> = { overview: 'compass', models: 'chip', extensions: 'puzzle', access: 'shield', logs: 'scroll' };

export function availableTabs(integration: Integration, target: Target) {
  return TABS.filter(item => {
    if (item.id === 'models') return Boolean(target.settings) || ['codex-app-server', 'dsh-acp', 'claude-code', 'antigravity', 'minimax-code'].includes(integration.name);
    if (item.id === 'extensions') return Boolean(target.extensions) || Boolean(target.sharedMcp?.entries?.length);
    return true;
  });
}

export function Header({ integration, target }: { integration: Integration; target: Target }) {
  const lang = resolvedLang.value;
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
    <header class={`instance-head glass tone-${target.status.tone}`}>
      <div class="instance-top">
        <Beacon tone={target.status.tone} size="lg" />
        <div class="instance-title">
          <h1>
            <span class="instance-kind">{integration.displayName ?? integration.name}</span>
            {target.instance ? <span class="instance-name">@{target.instance}</span> : null}
          </h1>
          <p class="instance-status">
            <strong class={`tone-text-${target.status.tone}`}>{TONE_LABEL[target.status.tone]}</strong>
            {target.status.text !== TONE_LABEL[target.status.tone] && <span>{target.status.text}</span>}
            <button type="button" class={`readiness-pill is-${readiness.state}`} onClick={() => selectTab('overview')}
              title={issue?.title ?? t('全部就绪', 'All ready')}>
              <Icon name={readiness.state === 'ready' ? 'check' : readiness.state === 'blocked' ? 'alert' : 'info'} size={13} />
              <span>{health}</span>
            </button>
          </p>
          <p class="instance-meta">
            <span>{integration.description}</span>
            <span class="mono">{target.service}</span>
            <span>{t('上次事件', 'Last event')} {relativeTime(target.lastEventAt, lang)}</span>
            {externalManaged && <span class="tag tag-warn" title={target.managementHint ?? undefined}>{t('外部托管（只读）', 'External (Read-Only)')}</span>}
            {experimental && <span class="tag tag-warn" title={experimental}>{t('实验性', 'Experimental')}</span>}
          </p>
        </div>
        <div class="instance-actions">
          {typeof target.autostart === 'boolean' && (
            <Button disabled={Boolean(busy.value)} onClick={() => void run(
              state.value?.manager === 'node'
                ? (target.autostart ? t('关闭随总控自启', 'Disable auto-start') : t('开启随总控自启', 'Enable auto-start'))
                : (target.autostart ? t('关闭开机启动', 'Disable autostart') : t('开启开机启动', 'Enable autostart')),
              '/api/action',
              { target: target.target, action: target.autostart ? 'autostart-disable' : 'autostart-enable' },
            )}>
              {state.value?.manager === 'node'
                ? (target.autostart ? t('关闭随总控自启', 'Disable auto-start') : t('随总控自启', 'Auto-start with console'))
                : (target.autostart ? t('关闭开机启动', 'Disable autostart') : t('开机时启动', 'Start on boot'))}
            </Button>
          )}
          {running
            ? <Button icon="stop" disabled={externalManaged} title={externalManaged ? (target.managementHint ?? undefined) : undefined} onClick={() => stop(target)} busy={busy.value === stopLabel(target)}>{t('停止', 'Stop')}</Button>
            : <Button icon="play" variant="primary" disabled={externalManaged} title={externalManaged ? (target.managementHint ?? undefined) : undefined} onClick={() => start(target)} busy={busy.value === startLabel(target)}>{t('启动', 'Start')}</Button>}
          <Button icon="restart" disabled={externalManaged} title={externalManaged ? (target.managementHint ?? undefined) : undefined} onClick={() => restart(target)} busy={busy.value === restartLabel(target)}>{t('重启', 'Restart')}</Button>
        </div>
      </div>
      <nav class="tabs" role="tablist" aria-label={t('实例页面', 'Instance tabs')}>
        {tabs.map(item => (
          <button type="button" role="tab" aria-selected={tab.value === item.id} class={tab.value === item.id ? 'is-active' : ''}
            onClick={() => selectTab(item.id)} title={`${item.label} (${item.key})`}>
            <Icon name={TAB_ICON[item.id]} size={16} />
            <span>{item.label}</span>
          </button>
        ))}
      </nav>
    </header>
  );
}
