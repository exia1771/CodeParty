import { dirtyTargets } from '../drafts.ts';
import { langPref, setLangPref, t, urlLangOverride, type LangPref } from '../i18n.ts';
import { dialog, globalPage, offline, openUpdates, refresh, select, selected, state, targets } from '../store.ts';
import { Icon } from './icons.tsx';
import { Beacon, IconButton, Kbd } from './ui.tsx';
import { ThemeToggle } from './Theme.tsx';
import { readinessOf } from '../lib/readiness.ts';

function HubStatus() {
  const hub = state.value?.hub;
  if (offline.value) return <div class="hub hub-error"><Beacon tone="error" /><div><strong>{t('管理服务已停止', 'Management service offline')}</strong><span>{t('重新启动接收端管理页', 'Restart the Receiver console')}</span></div></div>;
  if (!hub) return <div class="hub"><Beacon tone="off" /><div><strong>{t('正在读取…', 'Loading…')}</strong></div></div>;
  const tone = !hub.reachable ? 'warn' : !hub.discovery ? 'warn' : 'ok';
  const text = !hub.reachable ? t('默认 Hub 不可达', 'Default Hub unreachable') : !hub.discovery ? t('默认 Hub 未启用发现好友', 'Friend Discovery disabled on Hub') : t('默认 Hub 可达', 'Default Hub reachable');
  return (
    <div class={`hub hub-${tone}`} title={hub.url ?? ''}>
      <Beacon tone={tone} />
      <div><strong>{text}</strong><span class="mono">{hub.url?.replace(/^https?:\/\//, '') ?? t('未知地址', 'Unknown URL')}{hub.version ? t(`，契约 ${hub.version}`, ` · contract ${hub.version}`) : ''}</span></div>
    </div>
  );
}

export function Sidebar() {
  const list = targets.value;
  const credentialSaved = state.value?.credentialSaved;
  const readiness = list.map(({ integration, target }) => readinessOf(integration, target, credentialSaved ?? false, t));
  const blocked = readiness.reduce((count, item) => count + item.blocking, 0);
  const attention = readiness.reduce((count, item) => count + item.attention, 0);
  const health = blocked && attention
    ? t(`${blocked} 阻塞 · ${attention} 待确认`, `${blocked} blocker(s) · ${attention} to confirm`)
    : blocked ? t(`${blocked} 需处理`, `${blocked} need action`)
      : attention ? t(`${attention} 待确认`, `${attention} to confirm`) : t('全部就绪', 'All ready');
  // Group by integration only when several kinds are installed; one kind needs no heading.
  const kinds = new Set(list.map(item => item.integration.name));
  return (
    <aside class="sidebar glass" aria-label={t('接收端', 'Receiver')}>
      <div class="brand">
        <span class="brand-mark" aria-hidden="true"><span /><span /><span /></span>
        <div>
          <strong>{t('接收端驿站', 'Receiver Station')}</strong>
          <span>Code Party</span>
        </div>
      </div>

      <HubStatus />

      <nav class="roster" aria-label={t('接收端实例', 'Receiver instances')}>
        <div class="roster-head">
          <span>{t('实例', 'Instances')}</span>
          <span class="roster-head-meta">
            {list.length > 0 && (
              <span class={`roster-health is-${blocked ? 'blocked' : attention ? 'attention' : 'ready'}`}
                title={blocked && attention
                  ? t(`${blocked} 项阻塞，${attention} 项待确认`, `${blocked} blocker(s), ${attention} to confirm`)
                  : blocked ? t(`${blocked} 项需要处理`, `${blocked} item(s) need action`)
                    : attention ? t(`${attention} 项待确认`, `${attention} to confirm`) : t('所有实例已就绪', 'All instances ready')}>
                {health}
              </span>
            )}
            <span class="roster-count">{list.length}</span>
          </span>
        </div>
        {list.length === 0 && state.value && (
          <p class="roster-empty">{t('还没有安装接收端。', 'No receivers installed yet.')}</p>
        )}
        <ul role="listbox" aria-label={t('选择实例', 'Select instance')}>
          {list.map(({ integration, target }, index) => {
            const showKind = kinds.size > 1 && list[index - 1]?.integration.name !== integration.name;
            const name = target.instance ?? t('默认实例', 'default');
            const active = !globalPage.value && selected.value === target.target;
            return (
              <>
                {showKind && <li class="roster-kind" role="presentation">{integration.displayName ?? integration.name}</li>}
                <li role="option" aria-selected={active} key={target.target}>
                  <button type="button" class={`roster-item ${active ? 'is-active' : ''}`}
                    onClick={() => select(target.target)} title={target.status.text}>
                    <Beacon tone={target.status.tone} />
                    <span class="roster-text">
                      <span class="roster-name roster-name-short">{kinds.size > 1 ? name : target.target}</span>
                      <span class="roster-name roster-name-full">{target.target}</span>
                      <span class="roster-sub">{target.status.text}</span>
                    </span>
                    {dirtyTargets.value.has(target.target) && <span class="roster-dirty" title={t('有未保存的修改', 'Unsaved changes')} aria-label={t('有未保存的修改', 'Unsaved changes')} />}
                  </button>
                </li>
              </>
            );
          })}
        </ul>
        <button type="button" class="roster-add" onClick={() => { dialog.value = 'add'; }}>
          <Icon name="plus" /><span>{t('添加接收端', 'Add Receiver')}</span><Kbd>N</Kbd>
        </button>
      </nav>

      <div class="sidebar-foot">
        <button type="button" class={`credential program-update ${globalPage.value === 'updates' ? 'is-active' : ''}`}
          aria-current={globalPage.value === 'updates' ? 'page' : undefined} onClick={() => { openUpdates(); }}>
          <Icon name="download" />
          <span><strong>{t('程序更新', 'Program Updates')}</strong><span>{t('检查并更新本机 Harness 程序', 'Check and update local Harness CLIs')}</span></span>
        </button>
        <button type="button" class={`credential ${credentialSaved ? 'is-saved' : ''}`} onClick={() => { dialog.value = 'credential'; }}>
          <Icon name="key" />
          <span><strong>{t('接收端凭证', 'Receiver Credential')}</strong><span>{credentialSaved ? t('已保存，所有实例共用', 'Saved, shared across instances') : t('未保存，点这里粘贴', 'Not saved, click to paste')}</span></span>
        </button>
        <label class="lang-switch">
          <Icon name="globe" size={16} />
          <span class="lang-label">{t('显示语言', 'Language')}</span>
          <select class="lang-select" aria-label={t('显示语言', 'Language')}
            value={urlLangOverride.value ?? langPref.value}
            onChange={event => {
              setLangPref((event.currentTarget as HTMLSelectElement).value as LangPref);
              void refresh();
            }}>
            <option value="auto">{t('跟随系统', 'Follow system')}</option>
            <option value="zh-CN">简体中文</option>
            <option value="en">English</option>
          </select>
        </label>
        <div class="sidebar-tools">
          <button type="button" class="palette-open" onClick={() => { dialog.value = 'palette'; }}>
            <Icon name="search" size={16} /><span>{t('命令与跳转', 'Command Palette')}</span><Kbd>Ctrl K</Kbd>
          </button>
          <IconButton icon="keyboard" label={t('快捷键（?）', 'Shortcuts (?)')} onClick={() => { dialog.value = 'help'; }} />
          <ThemeToggle />
        </div>
      </div>
    </aside>
  );
}
