import { useEffect } from 'preact/hooks';
import { Header, availableTabs } from './components/Header.tsx';
import { Icon } from './components/icons.tsx';
import { Sidebar } from './components/Sidebar.tsx';
import { Button } from './components/ui.tsx';
import { Dialogs } from './dialogs/Dialogs.tsx';
import { SudoAuthorization } from './dialogs/SudoAuthorization.tsx';
import {
  confirmRequest, current, dialog, dismiss, globalPage, offline, refresh, select, selectTab, state, tab, targets, toasts, within,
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
          <button type="button" class="toast-close" aria-label="关闭" onClick={() => dismiss(toast.id)}><Icon name="x" size={14} /></button>
        </div>
      ))}
    </div>
  );
}

/** First run: what to do, in order, and where each step happens. */
function Welcome() {
  const credentialSaved = state.value?.credentialSaved;
  const steps = [
    { done: Boolean(credentialSaved), title: '保存接收端凭证', text: '在 Hub 生成，hhr_ 开头；本机所有接收端共用。', action: () => { dialog.value = 'credential'; }, label: '粘贴凭证' },
    { done: false, title: '添加接收端', text: '选一种 Harness，填模型 Key 或之后用官方账号登录。', action: () => { dialog.value = 'add'; }, label: '添加接收端' },
    { done: false, title: '在 Hub 加为好友', text: '到 Hub 的「发现好友」里点“加为好友”，它就上线了。' },
  ];
  const next = steps.findIndex(step => !step.done);
  return (
    <div class="welcome">
      <div class="welcome-mark" aria-hidden="true"><span /><span /><span /></div>
      <h1>点亮第一座驿站</h1>
      <p class="muted">每个接收端把 Hub 里的消息送到一个本机 Harness，再把回复带回来。三步接上：</p>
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

function Main() {
  const here = current.value;
  if (!state.value) {
    return <div class="loading"><span class="spinner" />正在读取本机接收端…</div>;
  }
  if (globalPage.value === 'updates') return <GlobalUpdates />;
  if (!here) return <Welcome />;
  const { integration, target } = here;
  const tabs = availableTabs(integration, target);
  const active = tabs.some(item => item.id === tab.value) ? tab.value : 'overview';
  return (
    <>
      <Header integration={integration} target={target} />
      <div class="content" role="tabpanel" key={`${target.target}:${active}`}>
        {active === 'overview' && <Overview integration={integration} target={target} />}
        {active === 'models' && <Models integration={integration} target={target} />}
        {active === 'extensions' && <Extensions target={target} />}
        {active === 'access' && <Access integration={integration} target={target} />}
        {active === 'logs' && <Logs target={target} />}
      </div>
    </>
  );
}

function useShortcuts() {
  useEffect(() => {
    const key = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault();
        dialog.value = dialog.value === 'palette' ? null : 'palette';
        return;
      }
      if (event.ctrlKey || event.metaKey || event.altKey || event.isComposing) return;
      if (dialog.value || confirmRequest.value || document.querySelector('[role="dialog"][aria-modal="true"]')) return;
      if (within(event)) return;
      const list = targets.value;
      const position = list.findIndex(item => item.target.target === current.value?.target.target);
      const here = current.value;
      switch (event.key) {
        case 'j': case 'ArrowDown':
          if (event.key === 'ArrowDown' && !within(event, '.roster')) return;
          if (list.length) { event.preventDefault(); select(list[(position + 1) % list.length].target.target); }
          break;
        case 'k': case 'ArrowUp':
          if (event.key === 'ArrowUp' && !within(event, '.roster')) return;
          if (list.length) { event.preventDefault(); select(list[(position - 1 + list.length) % list.length].target.target); }
          break;
        case 'n': case 'N': event.preventDefault(); dialog.value = 'add'; break;
        case 'r': case 'R': event.preventDefault(); refresh(); break;
        case 'a': case 'A': event.preventDefault(); dialog.value = 'activity'; break;
        case '?': event.preventDefault(); dialog.value = 'help'; break;
        default:
          if (here && /^[1-5]$/.test(event.key)) {
            const tabs = availableTabs(here.integration, here.target);
            const item = tabs[Number(event.key) - 1];
            if (item) { event.preventDefault(); selectTab(item.id); }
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
  return (
    <div class="shell">
      <div class="aurora" aria-hidden="true"><span /><span /><span /></div>
      <Sidebar />
      <main class="main">
        {offline.value && (
          <div class="banner banner-error" role="alert"><Icon name="alert" />{offline.value}<Button size="sm" onClick={() => refresh()}>重试</Button></div>
        )}
        {state.value && state.value.manager !== 'windows' && systemd === false && (
          <div class="banner banner-warn" role="alert">
            <Icon name="alert" />
            <span>systemd 系统服务不可用。WSL 需要在 <code>/etc/wsl.conf</code> 里设 <code>[boot] systemd=true</code>，再在 Windows 上执行 <code>wsl --shutdown</code> 后重新打开。</span>
          </div>
        )}
        <Main />
      </main>
      <Toasts />
      <Dialogs />
      {state.value && state.value.manager !== 'windows' && <SudoAuthorization />}
    </div>
  );
}
