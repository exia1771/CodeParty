import { dirtyTargets } from '../drafts.ts';
import { dialog, globalPage, offline, openUpdates, select, selected, state, targets } from '../store.ts';
import { Icon } from './icons.tsx';
import { Beacon, IconButton, Kbd } from './ui.tsx';
import { ThemeToggle } from './Theme.tsx';

function HubStatus() {
  const hub = state.value?.hub;
  if (offline.value) return <div class="hub hub-error"><Beacon tone="error" /><div><strong>管理服务已停止</strong><span>重新启动接收端管理页</span></div></div>;
  if (!hub) return <div class="hub"><Beacon tone="off" /><div><strong>正在读取…</strong></div></div>;
  const tone = !hub.reachable ? 'warn' : !hub.discovery ? 'warn' : 'ok';
  const text = !hub.reachable ? '默认 Hub 不可达' : !hub.discovery ? '默认 Hub 未启用发现好友' : '默认 Hub 可达';
  return (
    <div class={`hub hub-${tone}`} title={hub.url ?? ''}>
      <Beacon tone={tone} />
      <div><strong>{text}</strong><span class="mono">{hub.url?.replace(/^https?:\/\//, '') ?? '未知地址'}{hub.version ? `，契约 ${hub.version}` : ''}</span></div>
    </div>
  );
}

export function Sidebar() {
  const list = targets.value;
  const credentialSaved = state.value?.credentialSaved;
  // Group by integration only when several kinds are installed; one kind needs no heading.
  const kinds = new Set(list.map(item => item.integration.name));
  return (
    <aside class="sidebar glass" aria-label="接收端">
      <div class="brand">
        <span class="brand-mark" aria-hidden="true"><span /><span /><span /></span>
        <div>
          <strong>接收端驿站</strong>
          <span>Code Party</span>
        </div>
      </div>

      <HubStatus />

      <nav class="roster" aria-label="接收端实例">
        <div class="roster-head">
          <span>实例</span>
          <span class="roster-count">{list.length}</span>
        </div>
        {list.length === 0 && state.value && (
          <p class="roster-empty">还没有安装接收端。</p>
        )}
        <ul role="listbox" aria-label="选择实例">
          {list.map(({ integration, target }, index) => {
            const showKind = kinds.size > 1 && list[index - 1]?.integration.name !== integration.name;
            const name = target.instance ?? '默认实例';
            const active = !globalPage.value && selected.value === target.target;
            return (
              <>
                {showKind && <li class="roster-kind" role="presentation">{integration.name}</li>}
                <li role="option" aria-selected={active} key={target.target}>
                  <button type="button" class={`roster-item ${active ? 'is-active' : ''}`}
                    onClick={() => select(target.target)} title={target.status.text}>
                    <Beacon tone={target.status.tone} />
                    <span class="roster-text">
                      <span class="roster-name roster-name-short">{kinds.size > 1 ? name : target.target}</span>
                      <span class="roster-name roster-name-full">{target.target}</span>
                      <span class="roster-sub">{target.status.text}</span>
                    </span>
                    {dirtyTargets.value.has(target.target) && <span class="roster-dirty" title="有未保存的修改" aria-label="有未保存的修改" />}
                  </button>
                </li>
              </>
            );
          })}
        </ul>
        <button type="button" class="roster-add" onClick={() => { dialog.value = 'add'; }}>
          <Icon name="plus" /><span>添加接收端</span><Kbd>N</Kbd>
        </button>
      </nav>

      <div class="sidebar-foot">
        <button type="button" class={`credential program-update ${globalPage.value === 'updates' ? 'is-active' : ''}`}
          aria-current={globalPage.value === 'updates' ? 'page' : undefined} onClick={() => { openUpdates(); }}>
          <Icon name="download" />
          <span><strong>程序更新</strong><span>检查并更新本机 Harness 程序</span></span>
        </button>
        <button type="button" class={`credential ${credentialSaved ? 'is-saved' : ''}`} onClick={() => { dialog.value = 'credential'; }}>
          <Icon name="key" />
          <span><strong>接收端凭证</strong><span>{credentialSaved ? '已保存，所有实例共用' : '未保存，点这里粘贴'}</span></span>
        </button>
        <div class="sidebar-tools">
          <button type="button" class="palette-open" onClick={() => { dialog.value = 'palette'; }}>
            <Icon name="search" size={16} /><span>命令与跳转</span><Kbd>Ctrl K</Kbd>
          </button>
          <IconButton icon="keyboard" label="快捷键（?）" onClick={() => { dialog.value = 'help'; }} />
          <ThemeToggle />
        </div>
      </div>
    </aside>
  );
}
