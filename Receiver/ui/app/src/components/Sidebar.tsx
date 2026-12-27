import { useLayoutEffect, useRef, useState } from 'preact/hooks';
import { langPref, setLangPref, t, urlLangOverride, type LangPref } from '../i18n.ts';
import { dialog, globalPage, lastRefresh, offline, openUpdates, refresh, select, state } from '../store.ts';
import { updateRows } from '../tabs/GlobalUpdates.tsx';
import logo from '../assets/logo.svg';
import scene from '../assets/scene.svg';
import { Icon } from './icons.tsx';
import { Beacon, Button, Field, IconButton, Kbd, Modal } from './ui.tsx';
import { applyTheme, theme, ThemeToggle } from './Theme.tsx';

export function HubInfo() {
  const hub = state.value?.hub;
  return (
    <Modal title={t('默认 Hub', 'Default Hub')} size="sm" icon="server" onClose={() => { dialog.value = null; }}>
      <dl class="hub-info">
        <dt>{t('地址', 'Address')}</dt><dd>{hub?.url ?? '—'}</dd>
        <dt>{t('契约版本', 'Contract')}</dt><dd>{hub?.version ?? '—'}</dd>
        <dt>{t('发现好友', 'Friend Discovery')}</dt><dd>{hub?.discovery ? t('已启用', 'Enabled') : t('未启用', 'Disabled')}</dd>
        <dt>{t('接收端凭证', 'Receiver Credential')}</dt><dd>{state.value?.credentialSaved ? t('已保存', 'Saved') : t('未保存', 'Not saved')}</dd>
      </dl>
      {offline.value && <p role="alert">{offline.value}</p>}
      <Button icon="key" onClick={() => { dialog.value = 'credential'; }}>{t('管理凭证', 'Manage Credential')}</Button>
    </Modal>
  );
}

export function Preferences() {
  const [query, setQuery] = useState('');
  const [section, setSection] = useState('appearance');
  const groups = [
    { id: 'appearance', name: t('外观', 'Appearance'), icon: 'sun', field: t('主题', 'Theme') },
    { id: 'language', name: t('语言', 'Language'), icon: 'globe', field: t('显示语言', 'Language') },
    { id: 'keys', name: t('快捷键', 'Shortcuts'), icon: 'keyboard', field: t('键盘快捷键', 'Keyboard shortcuts') },
  ].filter(item => (item.name + item.field).toLowerCase().includes(query.toLowerCase().trim()));
  const item = groups.find(group => group.id === section) ?? groups[0];
  return (
    <Modal title={t('设置', 'Settings')} icon="settings" onClose={() => { dialog.value = null; }}>
      <div class="preferences">
        <nav>
          <input type="search" class="input" placeholder={t('搜索设置', 'Search settings')} aria-label={t('搜索设置', 'Search settings')}
            value={query} onInput={event => setQuery(event.currentTarget.value)} />
          {groups.map(group => <button type="button" key={group.id} aria-pressed={item.id === group.id}
            onClick={() => setSection(group.id)}><Icon name={group.icon} />{group.name}</button>)}
        </nav>
        <div>
          {!item && t('没有匹配项', 'No matches')}
          {item?.id === 'appearance' && <Field label={item.field}>
            <select class="input" value={theme.value} onChange={event => applyTheme(event.currentTarget.value as typeof theme.value)}>
              <option value="auto">{t('跟随系统', 'Follow system')}</option>
              <option value="light">{t('浅色', 'Light')}</option><option value="dark">{t('深色', 'Dark')}</option>
            </select>
          </Field>}
          {item?.id === 'language' && <Field label={item.field}>
            <select class="input" value={urlLangOverride.value ?? langPref.value} onChange={event => {
              setLangPref(event.currentTarget.value as LangPref);
              void refresh();
            }}>
              <option value="auto">{t('跟随系统', 'Follow system')}</option>
              <option value="zh-CN">简体中文</option><option value="en">English</option>
            </select>
          </Field>}
          {item?.id === 'keys' && <Button icon="keyboard" kbd="?" onClick={() => { dialog.value = 'help'; }}>{item.field}</Button>}
        </div>
      </div>
    </Modal>
  );
}

export function Sidebar() {
  const [collapsed, setCollapsed] = useState(false);
  const [mobile, setMobile] = useState(false);
  const logoAction = mobile ? t('关闭导航', 'Close navigation')
    : collapsed ? t('展开侧栏', 'Expand sidebar') : t('收起侧栏', 'Collapse sidebar');
  const sidebar = useRef<HTMLElement>(null);
  const updates = globalPage.value === 'updates';
  const count = updateRows().filter(row => row.action === 'update').length;
  const hub = state.value?.hub;
  const platform = state.value?.platform;
  const tone = offline.value ? 'error' : !hub ? 'off' : !hub.reachable || !hub.discovery ? 'warn' : 'ok';
  const status = offline.value ? t('管理服务已停止', 'Console offline')
    : !hub ? t('正在读取…', 'Loading…')
    : !hub.reachable ? t('默认 Hub 不可达', 'Hub unreachable')
    : !hub.discovery ? t('未启用发现好友', 'Discovery disabled') : t('Hub 可达', 'Hub reachable');
  useLayoutEffect(() => {
    if (!mobile) return;
    const button = document.activeElement as HTMLElement;
    const behind = document.querySelectorAll<HTMLElement>('.app-bar, main');
    behind.forEach(element => { element.inert = true; });
    sidebar.current?.querySelector<HTMLButtonElement>('nav button')?.focus();
    const close = () => setMobile(false);
    const escape = (event: KeyboardEvent) => { if (event.key === 'Escape') close(); };
    window.addEventListener('keydown', escape);
    window.addEventListener('resize', close);
    return () => {
      window.removeEventListener('keydown', escape);
      window.removeEventListener('resize', close);
      behind.forEach(element => { element.inert = false; });
      if (document.activeElement === document.body || sidebar.current?.contains(document.activeElement)) button?.focus();
    };
  }, [mobile]);

  return (
    <>
      {mobile && <div class="nav-shade" onClick={() => setMobile(false)} />}
      <aside ref={sidebar} class={`sidebar${collapsed ? ' collapsed' : ''}${mobile ? ' mobile' : ''}`}
        aria-label={t('主导航', 'Navigation')} onClick={() => setMobile(false)}>
        <div class="brand">
          <button type="button" aria-label={logoAction} title={logoAction} aria-expanded={mobile || !collapsed}
            onClick={() => mobile ? setMobile(false) : setCollapsed(!collapsed)}>
            <img src={logo} alt="Code Party" />
          </button>
          <div><strong>Code Party</strong><span>Receiver Web UI</span></div>
        </div>
        <nav>
          <button type="button" title={t('接收端', 'Receivers')} aria-current={!updates ? 'page' : undefined} onClick={() => select(null, 'overview')}>
            <Icon name="server" /><span class="nav-label">{t('接收端', 'Receivers')}</span>
          </button>
          <button type="button" title={t('程序更新', 'Program Updates')} aria-current={updates ? 'page' : undefined} onClick={openUpdates}>
            <Icon name="download" /><span class="nav-label">{t('程序更新', 'Program Updates')}</span>
            {count > 0 && <span class="nav-count">{count}</span>}
          </button>
          <button type="button" title={t('接收端凭证', 'Receiver Credential')} onClick={() => { dialog.value = 'credential'; }}>
            <Icon name="key" /><span class="nav-label">{t('接收端凭证', 'Receiver Credential')}</span>
            {state.value && !state.value.credentialSaved && <Icon name="alert" class="tone-text-warn" size={15} />}
          </button>
          <button type="button" title={t('操作记录', 'Recent Activity')} onClick={() => { dialog.value = 'activity'; }}>
            <Icon name="history" /><span class="nav-label">{t('操作记录', 'Recent Activity')}</span>
          </button>
        </nav>
        <img class="landscape" src={scene} alt="" />
        <button type="button" class="hub" title={status} onClick={() => { dialog.value = 'hub'; }}>
          <Beacon tone={tone} /><span><strong>{status}</strong><small>{hub?.url?.replace(/^https?:\/\//, '')}</small></span>
          <Icon name="chevron" size={16} />
        </button>
      </aside>
      <header class="app-bar">
        <IconButton icon="panel" class="btn-icon mobile-nav" label={t('切换导航', 'Toggle navigation')} onClick={() => setMobile(true)} />
        <button type="button" class="search-launch" onClick={() => { dialog.value = 'palette'; }}>
          <Icon name="search" /><span>{t('搜索实例或命令', 'Search or run a command')}</span><Kbd>Ctrl K</Kbd>
        </button>
        <span class="spacer" />
        {platform && <span class="platform"><Icon name="monitor" size={17} />{platform === 'win32' ? 'Windows' : platform === 'linux' ? 'Linux' : platform}</span>}
        <IconButton icon="restart" label={t('刷新状态', 'Refresh Status')}
          title={t('刷新状态', 'Refresh Status') + (lastRefresh.value ? ' · ' + new Date(lastRefresh.value).toLocaleTimeString() : '')} onClick={() => void refresh()} />
        <ThemeToggle />
        <IconButton icon="settings" label={t('设置', 'Settings')} onClick={() => { dialog.value = 'settings'; }} />
      </header>
    </>
  );
}
