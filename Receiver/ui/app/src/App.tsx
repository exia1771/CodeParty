import { Receivers } from './components/Receivers.tsx';
import { useEffect, useLayoutEffect, useRef, useState } from 'preact/hooks';
import { Header, availableTabs } from './components/Header.tsx';
import { Icon } from './components/icons.tsx';
import { Sidebar } from './components/Sidebar.tsx';
import { Button } from './components/ui.tsx';
import { Dialogs } from './dialogs/Dialogs.tsx';
import { SudoAuthorization } from './dialogs/SudoAuthorization.tsx';
import { t } from './i18n.ts';
import {
  confirmRequest, current, dialog, dismiss, globalPage, offline, refresh, select, state, tab, targets, toasts, within,
} from './store.ts';
import { Access } from './tabs/Access.tsx';
import { Extensions } from './tabs/Extensions.tsx';
import { Logs } from './tabs/Logs.tsx';
import { Models } from './tabs/Models.tsx';
import { Overview } from './tabs/Overview.tsx';
import { GlobalUpdates } from './tabs/GlobalUpdates.tsx';

function Toasts() {
  return (
    <div class="toasts" aria-live="polite">
      {toasts.value.map(toast => (
        <div class={`toast ${toast.ok ? 'is-ok' : 'is-bad'}`} key={toast.id} role={toast.ok ? 'status' : 'alert'}>
          <Icon name={toast.ok ? 'check' : 'alert'} />
          <div class="toast-text">
            <strong>{toast.title}</strong>
            {toast.output && <pre>{toast.output}</pre>}
          </div>
          <button type="button" class="toast-close" aria-label={t('关闭', 'Close')} onClick={() => dismiss(toast.id)}><Icon name="x" size={14} /></button>
        </div>
      ))}
    </div>
  );
}

/** First run: what to do, in order, and where each step happens. */
function Welcome() {
  const credentialSaved = state.value?.credentialSaved;
  const steps = [
    {
      done: Boolean(credentialSaved),
      title: t('保存接收端凭证', 'Save Receiver Credential'),
      text: t('在 Hub 生成，hhr_ 开头；本机所有接收端共用。', 'Generated on Hub (starts with hhr_); shared by all receivers on this machine.'),
      action: () => { dialog.value = 'credential'; },
      label: t('粘贴凭证', 'Paste Credential'),
    },
    {
      done: false,
      title: t('添加接收端', 'Add Receiver'),
      text: t('选一种 Harness，填模型 Key 或之后用官方账号登录。', 'Pick a Harness, enter model API keys or sign in with your official account.'),
      action: () => { dialog.value = 'add'; },
      label: t('添加接收端', 'Add Receiver'),
    },
    {
      done: false,
      title: t('在 Hub 加为好友', 'Add as Friend on Hub'),
      text: t('到 Hub 的「发现好友」里点“加为好友”，它就上线了。', 'Go to Discover Friends on Hub and click Add Friend to bring it online.'),
    },
  ];
  const next = steps.findIndex(step => !step.done);
  return (
    <div class="welcome">
      <div class="welcome-mark" aria-hidden="true"><span /><span /><span /></div>
      <h1>{t('添加第一个接收端', 'Add Your First Receiver')}</h1>
      <p class="muted">{t('每个接收端把 Hub 里的消息送到一个本机 Harness，再把回复带回来。三步接上：', 'Each receiver delivers Hub messages to a local Harness and returns its replies. Get connected in three steps:')}</p>
      <ol class="welcome-steps">
        {steps.map((step, index) => (
          <li class={step.done ? 'is-done' : index === next ? 'is-next' : ''}>
            <span class="welcome-num">{step.done ? <Icon name="check" size={16} /> : index + 1}</span>
            <div><strong>{step.title}</strong><span>{step.text}</span></div>
            {step.action && !step.done && <Button variant={index === next ? 'primary' : 'soft'} onClick={step.action}>{step.label}</Button>}
          </li>
        ))}
      </ol>
    </div>
  );
}

function Home() {
  if (!state.value) return <div class="loading"><span class="spinner" />{t('正在读取本机接收端…', 'Loading local receivers…')}</div>;
  if (globalPage.value === 'updates') return <GlobalUpdates />;
  return targets.value.length ? <Receivers /> : <Welcome />;
}

function Drawer() {
  const { integration, target } = current.value!;
  const [expanded, setExpanded] = useState(false);
  const panel = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const previous = document.activeElement as HTMLElement;
    const shell = document.querySelector<HTMLElement>('.shell')!;
    shell.inert = true;
    panel.current?.focus({ preventScroll: true });
    return () => {
      shell.inert = false;
      if (previous?.isConnected) previous.focus({ preventScroll: true });
    };
  }, []);
  useLayoutEffect(() => {
    panel.current?.querySelector('.tabs .is-active')?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  }, [target.target, tab.value]);
  const tabs = availableTabs(integration, target);
  const active = tabs.some(item => item.id === tab.value) ? tab.value : 'overview';
  return (
    <div class="drawer-shade" onClick={event => { if (event.target === event.currentTarget) select(null, 'overview'); }}>
      <div class={`drawer drawer-${active}${expanded ? ' expanded' : ''}`} role="dialog" aria-modal="true"
        aria-label={target.target} ref={panel} tabIndex={-1}>
        {offline.value && <div class="banner banner-error" role="alert">{offline.value}<Button size="sm" onClick={() => refresh()}>{t('重试', 'Retry')}</Button></div>}
        <Header integration={integration} target={target} active={active} expanded={expanded} onExpand={() => setExpanded(!expanded)} />
        <div class="content" role="tabpanel" key={`${target.target}:${active}`}>
          {active === 'overview' && <Overview integration={integration} target={target} />}
          {active === 'models' && <Models integration={integration} target={target} />}
          {active === 'extensions' && <Extensions target={target} />}
          {active === 'access' && <Access integration={integration} target={target} />}
          {active === 'logs' && <Logs target={target} />}
        </div>
      </div>
    </div>
  );
}

function useShortcuts() {
  useEffect(() => {
    const key = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.isComposing || event.target instanceof HTMLOptionElement || document.querySelector('.nav-shade')) return;
      if (confirmRequest.value || document.querySelector('.modal-backdrop:not(.palette-backdrop)')) return;
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault();
        dialog.value = dialog.value === 'palette' ? null : 'palette';
        return;
      }
      if (event.ctrlKey || event.metaKey || event.altKey) return;
      if (dialog.value) return;
      if (event.key === 'Escape' && current.value) {
        event.preventDefault();
        select(null, 'overview');
        return;
      }
      if (within(event)) return;
      const list = targets.value;
      const card = event.target instanceof Element ? event.target.closest('.receiver-card') : null;
      const position = list.findIndex(item => item.target.target === (current.value?.target.target ?? card?.getAttribute('aria-label')));
      const here = current.value ?? list[position] ?? list[0];
      switch (event.key) {
        case 'j': case 'ArrowDown':
          if (event.key === 'ArrowDown' && !within(event, '.roster')) return;
          if (list.length) { event.preventDefault(); select(list[(position + 1) % list.length].target.target); }
          break;
        case 'k': case 'ArrowUp':
          if (event.key === 'ArrowUp' && !within(event, '.roster')) return;
          if (list.length) { event.preventDefault(); select(list[(Math.max(0, position) - 1 + list.length) % list.length].target.target); }
          break;
        case 'n': case 'N': event.preventDefault(); dialog.value = 'add'; break;
        case 'r': case 'R': event.preventDefault(); refresh(); break;
        case 'a': case 'A': event.preventDefault(); dialog.value = 'activity'; break;
        case '?': event.preventDefault(); dialog.value = 'help'; break;
        default:
          if (here && /^[1-5]$/.test(event.key)) {
            const tabs = availableTabs(here.integration, here.target);
            const item = tabs[Number(event.key) - 1];
            if (item) { event.preventDefault(); select(here.target.target, item.id); }
          }
      }
    };
    window.addEventListener('keydown', key);
    return () => window.removeEventListener('keydown', key);
  }, []);
}

export function App() {
  useShortcuts();
  const systemd = state.value?.systemd;
  const legacyMode = state.value && state.value.manager !== 'windows' && state.value.manager !== 'node';
  const legacyServices = (state.value?.integrations ?? [])
    .flatMap(item => item.targets)
    .filter(item => item.legacyService?.exists);
  return (
    <>
      <div class="shell">
        <Sidebar />
        <main class="main">
          {offline.value && (
            <div class="banner banner-error" role="alert"><Icon name="alert" />{offline.value}<Button size="sm" onClick={() => refresh()}>{t('重试', 'Retry')}</Button></div>
          )}
          {legacyMode && systemd === false && (
            <div class="banner banner-warn" role="alert">
              <Icon name="alert" />
              <span>{t(
                <>systemd 系统服务不可用。WSL 需要在 <code>/etc/wsl.conf</code> 里设 <code>[boot] systemd=true</code>，再在 Windows 上执行 <code>wsl --shutdown</code> 后重新打开。</>,
                <>systemd is unavailable. On WSL, set <code>[boot] systemd=true</code> in <code>/etc/wsl.conf</code>, then run <code>wsl --shutdown</code> on Windows and reopen WSL.</>,
              )}</span>
            </div>
          )}
          {legacyServices.length > 0 && (
            <div class="banner banner-warn" role="status">
              <Icon name="alert" />
              <span>{t(
                <>检测到旧版系统服务实例：{legacyServices.map(item => item.target).join('、')}。当前总控不会自动停用或抢占它们；如需切换，请先用原服务工具停用。</>,
                <>Legacy system service detected for: {legacyServices.map(item => item.target).join(', ')}. The Node console will not forcibly stop or steal their locks; disable old units first when migrating.</>,
              )}</span>
            </div>
          )}
          <Home />
        </main>
      </div>
      {current.value && !globalPage.value && <Drawer />}
      <Toasts />
      <Dialogs />
      {legacyMode && <SudoAuthorization />}
    </>
  );
}
