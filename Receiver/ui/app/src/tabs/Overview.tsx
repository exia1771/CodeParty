import type { ComponentChildren } from 'preact';
import { useState } from 'preact/hooks';
import { isRunning, start, switchToDiscovery, uninstall } from '../actions.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, copyText, Field, Notice, Section } from '../components/ui.tsx';
import { dialog, notify, run, selectTab, state } from '../store.ts';
import type { Integration, Target } from '../types.ts';
import { secretLabel } from './Access.tsx';
import { BrowseRootsSettings } from './BrowseRootsSettings.tsx';
import { ConnectionSettings } from './ConnectionSettings.tsx';
import { supportsNativeConfigDirectory } from './NativeFollow.tsx';

type CheckState = 'ok' | 'todo' | 'bad' | 'na';
interface Check { state: CheckState; title: string; detail?: ComponentChildren; action?: ComponentChildren }

const MODE_TEXT = { token: '手动模式：用接入 Token 连接 Hub', discovery: '发现好友：用接收端凭证向 Hub 报到', none: '还没有凭证' };

function checks(integration: Integration, target: Target): Check[] {
  const credentialSaved = state.value?.credentialSaved ?? false;
  const list: Check[] = [];
  list.push({
    state: target.mode === 'none' ? 'bad' : 'ok',
    title: MODE_TEXT[target.mode],
    detail: target.mode === 'none' ? '保存接收端凭证（发现好友），或填一位已有好友的接入 Token。' : undefined,
    action: target.mode === 'none'
      ? <Button size="sm" variant="primary" icon="key" onClick={() => { dialog.value = 'credential'; }}>保存接收端凭证</Button>
      : target.mode === 'token' && credentialSaved
        ? <Button size="sm" onClick={() => switchToDiscovery(target)}>改用发现好友</Button>
        : null,
  });
  const follow = target.nativeFollow?.follow ?? null;
  const useDirectory = supportsNativeConfigDirectory(integration);
  if (follow) {
    list.push({
      state: 'ok',
      title: `跟随本机配置 ${follow.home}${follow.profile ? ` / ${follow.profile}` : ''}`,
      detail: useDirectory ? '启动 Harness 时使用此配置目录。' : '启动时读取那里的 provider 和已保存的 Key。',
      action: <Button size="sm" variant="ghost" onClick={() => selectTab('access')}>调整</Button>,
    });
  }
  for (const [name, saved] of Object.entries(target.secrets)) {
    // While following, the followed setup may hold the integration's own key; extension keys stay local.
    const fromFollow = !saved && follow && integration.secrets.includes(name);
    list.push({
      state: saved ? 'ok' : fromFollow ? 'todo' : 'bad',
      title: `${secretLabel(name)} ${saved ? "已保存" : fromFollow ? '未在接收端保存' : "未保存"}`,
      detail: saved ? undefined : fromFollow ? '跟随的本机配置里保存了它就能用；没有的话服务会停在“需要 Key”。'
        : (target.extensionSecrets ?? []).includes(name) ? '扩展引用了这个变量名，但本机还没有值。' : '接收端需要它才能调用模型。',
      action: <Button size="sm" variant={saved ? 'ghost' : 'primary'} onClick={() => selectTab('access')}>{saved ? '更换' : '去填写'}</Button>,
    });
  }
  if (target.login && !(useDirectory && follow)) {
    const signedIn = target.login.state === 'signed_in';
    list.push({
      state: signedIn ? 'ok' : target.login.state === 'unknown' ? 'todo' : 'bad',
      title: signedIn ? `Harness 已登录${target.login.summary ? `：${target.login.summary}` : ''}` : target.login.state === 'unknown' ? '登录状态未知' : 'Harness 还没登录',
      detail: signedIn ? undefined : `用 ${integration.name} 自己的官方账号登录；凭据只保存在这个实例的目录里。`,
      action: signedIn ? null : <Button size="sm" variant="primary" icon="user" onClick={() => selectTab('access')}>去登录</Button>,
    });
  }
  if (target.proxy || !target.proxyReady) {
    list.push({
      state: target.proxyReady ? 'ok' : 'todo',
      title: target.proxy ? `代理 ${target.proxy.url}` : '服务定义是旧版，不读代理设置',
      detail: target.proxyReady ? undefined : '保存一次代理会顺带更新服务定义。',
      action: <Button size="sm" variant="ghost" onClick={() => selectTab('access')}>调整</Button>,
    });
  }
  const running = isRunning(target);
  list.push({
    state: running ? 'ok' : target.status.tone === 'error' ? 'bad' : 'todo',
    title: running ? '服务正在运行' : '服务没有运行',
    detail: target.status.detail ?? undefined,
    action: running ? null : <Button size="sm" variant="primary" icon="play" onClick={() => start(target)}>启动</Button>,
  });
  return list;
}

const CHECK_ICON: Record<CheckState, string> = { ok: 'check', todo: 'info', bad: 'alert', na: 'dots' };

function Migrate({ integration, target }: { integration: Integration; target: Target }) {
  const [values, setValues] = useState<Record<string, string>>({});
  return (
    <Notice tone="warn" title="这是旧版安装，需要迁移">
      <p>模型 Key 原来存在 Hub；现在改由本机保存。填好后点“一键迁移”（已保存过的 Key 可以留空）。</p>
      <div class="form-grid">
        {integration.secrets.map(name => (
          <Field label={secretLabel(name)} hint="只存本机（0600）">
            <input class="input" type="password" autocomplete="off" spellcheck={false} value={values[name] ?? ''}
              onInput={event => setValues({ ...values, [name]: (event.currentTarget as HTMLInputElement).value })} />
          </Field>
        ))}
      </div>
      <div class="row-actions">
        <Button variant="primary" onClick={async () => {
          const secrets = Object.fromEntries(Object.entries(values).map(([key, value]) => [key, value.trim()]).filter(([, value]) => value));
          const result = await run(`迁移 ${target.target}`, '/api/migrate', { target: target.target, secrets });
          if (result?.ok) setValues({});
        }}>一键迁移</Button>
      </div>
    </Notice>
  );
}

function Fact({ label, value, mono, copy }: { label: string; value: ComponentChildren; mono?: boolean; copy?: string | null }) {
  return (
    <div class="fact">
      <dt>{label}</dt>
      <dd class={mono ? 'mono' : ''}>
        <span>{value}</span>
        {copy && <button type="button" class="fact-copy" aria-label={`复制${label}`} title="复制" onClick={async () => notify(await copyText(copy), `复制${label}`, copy)}><Icon name="copy" size={14} /></button>}
      </dd>
    </div>
  );
}

export function Overview({ integration, target }: { integration: Integration; target: Target }) {
  const list = checks(integration, target);
  const open = list.filter(item => item.state !== 'ok').length;
  const settings = target.settings;
  const experimental = target.experimental || integration.experimental;
  const hubUrl = target.hubUrl ?? state.value?.hub.url ?? null;
  return (
    <div class="tab-body">
      {target.needsMigration && <Migrate integration={integration} target={target} />}
      {experimental && <Notice tone="warn" title="实验性接入">{experimental}</Notice>}

      <div class="overview-grid">
        <Section title={open ? `就绪检查：还有 ${open} 项` : '就绪检查：全部就绪'} icon="shield">
          <ul class="checklist">
            {list.map(item => (
              <li class={`check check-${item.state}`}>
                <span class="check-icon"><Icon name={CHECK_ICON[item.state]} size={15} /></span>
                <div class="check-text">
                  <strong>{item.title}</strong>
                  {item.detail && <span>{item.detail}</span>}
                </div>
                {item.action}
              </li>
            ))}
          </ul>
        </Section>

        <Section title="配置" icon="server"
          description={target.connectionVersion ? '保存后，启动或重启接收端以应用新设置。' : undefined}>
          {target.connectionVersion && <ConnectionSettings integration={integration} target={target} />}
          <dl class="facts">
            {!target.connectionVersion && <Fact label="Hub 地址" value={hubUrl ?? '未知'} mono copy={hubUrl} />}
            <Fact label="工作区" value={target.workspace ?? '未配置'} mono copy={target.workspace} />
            {!target.connectionVersion && <Fact label="Harness 程序" value={target.executable ?? '默认查找'} mono copy={target.executable} />}
            <Fact label="服务" value={target.service} mono copy={target.service} />
            {settings && !settings.invalid && (
              <Fact label="模型" value={
                <button type="button" class="linkish" onClick={() => selectTab('models')}>
                  目录 {settings.models?.length ?? 0} 个，价格 {settings.prices?.length ?? 0} 组；本机初始 {settings.model ?? '沿用原生配置'}
                </button>
              } />
            )}
            {settings?.invalid && <Fact label="模型" value="已保存的设置无法读取，请检查配置文件" />}
            {target.extensions && !target.extensions.invalid && (
              <Fact label="扩展" value={
                <button type="button" class="linkish" onClick={() => selectTab('extensions')}>
                  本机 {target.extensions.definitions?.length ?? 0} 个，Hub 共享 MCP {target.sharedMcp?.entries.length ?? 0} 个
                </button>
              } />
            )}
          </dl>
        </Section>
      </div>

      {target.browseRoots && (
        <Section title="可浏览根目录" icon="folder"
          description="控制 Hub 建群和邀请的远程目录选择器可枚举哪些根目录；默认从接收端工作区开始，保存后需重启接收端生效。">
          <BrowseRootsSettings target={target} />
        </Section>
      )}

      <Section title="维护" icon="terminal">
        <div class="maintenance">
          <div>
            <strong>卸载</strong>
            <span>停止并移除系统服务；可选择是否连同配置和 Key 一起删除。</span>
          </div>
          <Button variant="danger" icon="trash" onClick={() => uninstall(target)}>卸载…</Button>
        </div>
      </Section>
    </div>
  );
}
