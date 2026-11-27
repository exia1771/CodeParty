import { isRunning, restart, start, stop } from '../actions.tsx';
import { busy, run, selectTab, tab, TABS } from '../store.ts';
import type { Integration, Target } from '../types.ts';
import { Icon } from './icons.tsx';
import { Beacon, Button, relativeTime, TONE_LABEL } from './ui.tsx';

const TAB_ICON: Record<string, string> = { overview: 'compass', models: 'chip', extensions: 'puzzle', access: 'shield', logs: 'scroll' };

export function availableTabs(integration: Integration, target: Target) {
  return TABS.filter(item => {
    if (item.id === 'models') return Boolean(target.settings) || ['codex-app-server', 'dsh-acp', 'claude-code', 'antigravity'].includes(integration.name);
    if (item.id === 'extensions') return Boolean(target.extensions);
    return true;
  });
}

export function Header({ integration, target }: { integration: Integration; target: Target }) {
  const running = isRunning(target);
  const tabs = availableTabs(integration, target);
  const experimental = target.experimental || integration.experimental;
  return (
    <header class={`instance-head glass tone-${target.status.tone}`}>
      <div class="instance-top">
        <Beacon tone={target.status.tone} size="lg" />
        <div class="instance-title">
          <h1>
            <span class="instance-kind">{integration.name}</span>
            {target.instance ? <span class="instance-name">@{target.instance}</span> : null}
          </h1>
          <p class="instance-status">
            <strong class={`tone-text-${target.status.tone}`}>{TONE_LABEL[target.status.tone]}</strong>
            {target.status.text !== TONE_LABEL[target.status.tone] && <span>{target.status.text}</span>}
          </p>
          <p class="instance-meta">
            <span>{integration.description}</span>
            <span class="mono">{target.service}</span>
            <span>上次事件 {relativeTime(target.lastEventAt)}</span>
            {experimental && <span class="tag tag-warn" title={experimental}>实验性</span>}
          </p>
        </div>
        <div class="instance-actions">
          {typeof target.autostart === 'boolean' && (
            <Button disabled={Boolean(busy.value)} onClick={() => void run(
              target.autostart ? '关闭开机启动' : '开启开机启动', '/api/action',
              { target: target.target, action: target.autostart ? 'autostart-disable' : 'autostart-enable' },
            )}>{target.autostart ? '关闭开机启动' : '开机时启动'}</Button>
          )}
          {running
            ? <Button icon="stop" onClick={() => stop(target)} busy={busy.value === `停止 ${target.target}`}>停止</Button>
            : <Button icon="play" variant="primary" onClick={() => start(target)} busy={busy.value === `启动 ${target.target}`}>启动</Button>}
          <Button icon="restart" onClick={() => restart(target)} busy={busy.value === `重启 ${target.target}`}>重启</Button>
        </div>
      </div>
      <nav class="tabs" role="tablist" aria-label="实例页面">
        {tabs.map(item => (
          <button type="button" role="tab" aria-selected={tab.value === item.id} class={tab.value === item.id ? 'is-active' : ''}
            onClick={() => selectTab(item.id)} title={`${item.label}（${item.key}）`}>
            <Icon name={TAB_ICON[item.id]} size={16} />
            <span>{item.label}</span>
          </button>
        ))}
      </nav>
    </header>
  );
}
