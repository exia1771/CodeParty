import type { ComponentChildren } from 'preact';
import { useState } from 'preact/hooks';
import { isExternalManaged, isRunning, start, switchToDiscovery, uninstall } from '../actions.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, copyText, Field, Notice, Section } from '../components/ui.tsx';
import { t } from '../i18n.ts';
import { dialog, notify, run, selectTab, state } from '../store.ts';
import type { Integration, Target } from '../types.ts';
import { secretLabel } from './Access.tsx';
import { BrowseRootsSettings } from './BrowseRootsSettings.tsx';
import { ConnectionSettings } from './ConnectionSettings.tsx';
import { supportsNativeConfigDirectory } from './NativeFollow.tsx';

type CheckState = 'ok' | 'todo' | 'bad' | 'na';
interface Check { state: CheckState; title: string; detail?: ComponentChildren; action?: ComponentChildren }

const modeText = (mode: Target['mode']) => mode === 'token'
  ? t('手动模式：用接入 Token 连接 Hub', 'Manual mode: connecting to Hub via access token')
  : mode === 'discovery'
    ? t('发现好友：用接收端凭证向 Hub 报到', 'Friend Discovery: announcing to Hub with receiver credential')
    : t('还没有凭证', 'No credential yet');

function checks(integration: Integration, target: Target): Check[] {
  const credentialSaved = state.value?.credentialSaved ?? false;
  const list: Check[] = [];
  list.push({
    state: target.mode === 'none' ? 'bad' : 'ok',
    title: modeText(target.mode),
    detail: target.mode === 'none' ? t('保存接收端凭证（发现好友），或填一位已有好友的接入 Token。', 'Save a receiver credential (Friend Discovery), or enter an access token for an existing friend.') : undefined,
    action: target.mode === 'none'
      ? <Button size="sm" variant="primary" icon="key" onClick={() => { dialog.value = 'credential'; }}>{t('保存接收端凭证', 'Save Receiver Credential')}</Button>
      : target.mode === 'token' && credentialSaved
        ? <Button size="sm" onClick={() => switchToDiscovery(target)}>{t('改用发现好友', 'Switch to Discovery')}</Button>
        : null,
  });
  const follow = target.nativeFollow?.follow ?? null;
  const useDirectory = supportsNativeConfigDirectory(integration);
  if (follow) {
    list.push({
      state: 'ok',
      title: t(`跟随本机配置 ${follow.home}${follow.profile ? ` / ${follow.profile}` : ''}`, `Following local setup ${follow.home}${follow.profile ? ` / ${follow.profile}` : ''}`),
      detail: useDirectory ? t('启动 Harness 时使用此配置目录。', 'Uses this configuration directory when launching Harness.') : t('启动时读取那里的 provider 和已保存的 Key。', 'Loads providers and saved keys from there on startup.'),
      action: <Button size="sm" variant="ghost" onClick={() => selectTab('access')}>{t('调整', 'Configure')}</Button>,
    });
  }
  for (const [name, saved] of Object.entries(target.secrets)) {
    // While following, the followed setup may hold the integration's own key; extension keys stay local.
    const fromFollow = !saved && follow && integration.secrets.includes(name);
    list.push({
      state: saved ? 'ok' : fromFollow ? 'todo' : 'bad',
      title: `${secretLabel(name)} ${saved ? t('已保存', 'saved') : fromFollow ? t('未在接收端保存', 'not saved locally') : t('未保存', 'not saved')}`,
      detail: saved ? undefined : fromFollow ? t('跟随的本机配置里保存了它就能用；没有的话服务会停在“需要 Key”。', 'Works if saved in the followed local setup; otherwise the service pauses until set.')
        : (target.extensionSecrets ?? []).includes(name) ? t('扩展引用了这个变量名，但本机还没有值。', 'Referenced by an extension, but not yet set locally.') : t('接收端需要它才能调用模型。', 'Required by the receiver to call models.'),
      action: <Button size="sm" variant={saved ? 'ghost' : 'primary'} onClick={() => selectTab('access')}>{saved ? t('更换', 'Replace') : t('去填写', 'Enter Value')}</Button>,
    });
  }
  if (target.login && !(useDirectory && follow)) {
    const signedIn = target.login.state === 'signed_in';
    list.push({
      state: signedIn ? 'ok' : target.login.state === 'unknown' ? 'todo' : 'bad',
      title: signedIn
        ? t(`Harness 已登录${target.login.summary ? `：${target.login.summary}` : ''}`, `Harness signed in${target.login.summary ? `: ${target.login.summary}` : ''}`)
        : target.login.state === 'unknown' ? t('登录状态未知', 'Sign-in status unknown') : t('Harness 还没登录', 'Harness not signed in'),
      detail: signedIn ? undefined : t(`用 ${integration.name} 自己的官方账号登录；凭据只保存在这个实例的目录里。`, `Sign in with your official ${integration.name} account; credentials stay inside this instance directory.`),
      action: signedIn ? null : <Button size="sm" variant="primary" icon="user" onClick={() => selectTab('access')}>{t('去登录', 'Sign In')}</Button>,
    });
  }
  if (target.proxy || !target.proxyReady) {
    list.push({
      state: target.proxyReady ? 'ok' : 'todo',
      title: target.proxy ? t(`代理 ${target.proxy.url}`, `Proxy ${target.proxy.url}`) : t('服务定义是旧版，不读代理设置', 'Legacy service definition ignores proxy settings'),
      detail: target.proxyReady ? undefined : t('保存一次代理会顺带更新服务定义。', 'Saving any proxy updates the service definition.'),
      action: <Button size="sm" variant="ghost" onClick={() => selectTab('access')}>{t('调整', 'Configure')}</Button>,
    });
  }
  const running = isRunning(target);
  const externalManaged = isExternalManaged(target);
  list.push({
    state: running ? 'ok' : target.status.tone === 'error' ? 'bad' : 'todo',
    title: externalManaged
      ? t('由外部进程管理器运行（只读）', 'Running externally (read-only)')
      : running ? t('服务正在运行', 'Service running') : t('服务没有运行', 'Service stopped'),
    detail: (externalManaged ? target.managementHint : null) ?? target.status.detail ?? undefined,
    action: running || externalManaged ? null : <Button size="sm" variant="primary" icon="play" onClick={() => start(target)}>{t('启动', 'Start')}</Button>,
  });
  return list;
}

const CHECK_ICON: Record<CheckState, string> = { ok: 'check', todo: 'info', bad: 'alert', na: 'dots' };

function Migrate({ integration, target }: { integration: Integration; target: Target }) {
  const [values, setValues] = useState<Record<string, string>>({});
  return (
    <Notice tone="warn" title={t('这是旧版安装，需要迁移', 'Legacy installation needs migration')}>
      <p>{t('模型 Key 原来存在 Hub；现在改由本机保存。填好后点“一键迁移”（已保存过的 Key 可以留空）。', 'Model keys moved from Hub to local receiver storage. Enter keys and click Migrate (leave already-saved keys blank).')}</p>
      <div class="form-grid">
        {integration.secrets.map(name => (
          <Field label={secretLabel(name)} hint={t('只存本机（0600）', 'Local only (0600)')}>
            <input class="input" type="password" autocomplete="off" spellcheck={false} value={values[name] ?? ''}
              onInput={event => setValues({ ...values, [name]: (event.currentTarget as HTMLInputElement).value })} />
          </Field>
        ))}
      </div>
      <div class="row-actions">
        <Button variant="primary" onClick={async () => {
          const secrets = Object.fromEntries(Object.entries(values).map(([key, value]) => [key, value.trim()]).filter(([, value]) => value));
          const result = await run(t(`迁移 ${target.target}`, `Migrate ${target.target}`), '/api/migrate', { target: target.target, secrets });
          if (result?.ok) setValues({});
        }}>{t('一键迁移', 'One-Click Migrate')}</Button>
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
        {copy && <button type="button" class="fact-copy" aria-label={t(`复制${label}`, `Copy ${label}`)} title={t('复制', 'Copy')} onClick={async () => notify(await copyText(copy), t(`复制${label}`, `Copy ${label}`), copy)}><Icon name="copy" size={14} /></button>}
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
      {experimental && <Notice tone="warn" title={t('实验性接入', 'Experimental Integration')}>{experimental}</Notice>}

      <div class="overview-grid">
        <Section title={open ? t(`就绪检查：还有 ${open} 项`, `Readiness: ${open} item(s) left`) : t('就绪检查：全部就绪', 'Readiness: All Ready')} icon="shield">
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

        <Section title={t('配置', 'Configuration')} icon="server"
          description={target.connectionVersion ? t('保存后，启动或重启接收端以应用新设置。', 'Start or restart the receiver after saving to apply changes.') : undefined}>
          {target.connectionVersion && <ConnectionSettings integration={integration} target={target} />}
          <dl class="facts">
            {!target.connectionVersion && <Fact label={t('Hub 地址', 'Hub URL')} value={hubUrl ?? t('未知', 'Unknown')} mono copy={hubUrl} />}
            <Fact label={t('工作区', 'Workspace')} value={target.workspace ?? t('未配置', 'Not configured')} mono copy={target.workspace} />
            {!target.connectionVersion && <Fact label={t('Harness 程序', 'Harness executable')} value={target.executable ?? t('默认查找', 'Auto-detected')} mono copy={target.executable} />}
            <Fact label={t('服务', 'Service')} value={target.service} mono copy={target.service} />
            {settings && !settings.invalid && (
              <Fact label={t('模型', 'Models')} value={
                <button type="button" class="linkish" onClick={() => selectTab('models')}>
                  {t(
                    `目录 ${settings.models?.length ?? 0} 个，价格 ${settings.prices?.length ?? 0} 组；本机初始 ${settings.model ?? '沿用原生配置'}`,
                    `${settings.models?.length ?? 0} catalog model(s), ${settings.prices?.length ?? 0} price(s); local default: ${settings.model ?? 'native default'}`,
                  )}
                </button>
              } />
            )}
            {settings?.invalid && <Fact label={t('模型', 'Models')} value={t('已保存的设置无法读取，请检查配置文件', 'Saved settings unreadable; check config file')} />}
            {target.extensions && !target.extensions.invalid && (
              <Fact label={t('扩展', 'Extensions')} value={
                <button type="button" class="linkish" onClick={() => selectTab('extensions')}>
                  {t(
                    `本机 ${target.extensions.definitions?.length ?? 0} 个，Hub 共享 MCP ${target.sharedMcp?.entries.length ?? 0} 个`,
                    `${target.extensions.definitions?.length ?? 0} local, ${target.sharedMcp?.entries.length ?? 0} Hub shared MCP(s)`,
                  )}
                </button>
              } />
            )}
          </dl>
        </Section>
      </div>

      {target.browseRoots && (
        <Section title={t('可浏览根目录', 'Browsable Roots')} icon="folder"
          description={t('控制 Hub 建群和邀请的远程目录选择器可枚举哪些根目录；默认从接收端工作区开始，保存后需重启接收端生效。', 'Controls which roots Hub’s remote folder picker can browse during chat creation or invites. Defaults to the receiver workspace; restart to apply changes.')}>
          <BrowseRootsSettings target={target} />
        </Section>
      )}

      {target.legacyService?.exists && (
        <Notice tone="warn" title={t('存在旧版系统服务', 'Legacy System Service Detected')}>
          {target.legacyService.hint ?? t(
            `发现旧版 ${target.legacyService.manager ?? '服务'} (${target.legacyService.unitName ?? target.service})；请先停止或卸载旧服务，再由总控托管。`,
            `Legacy ${target.legacyService.manager ?? 'service'} (${target.legacyService.unitName ?? target.service}) exists; disable/stop it before migrating to console management.`,
          )}
        </Notice>
      )}
      {target.externalManaged && !target.legacyService?.exists && (
        <Notice tone="info" title={t('外部托管（只读状态）', 'Externally Managed (Read-Only)')}>
          {target.managementHint ?? t(
            '当前实例由外部进程或终端托管；请在其自身进程管理器中停止或重启。',
            'This instance is managed externally; stop or restart it from its own terminal or process manager.',
          )}
        </Notice>
      )}

      <Section title={t('维护', 'Maintenance')} icon="terminal">
        <div class="maintenance">
          <div>
            <strong>{t('卸载', 'Uninstall')}</strong>
            <span>{t('停止并移除接收端实例；可选择是否连同配置和 Key 一起删除。', 'Stop and remove the receiver instance; optionally delete config and keys.')}</span>
          </div>
          <Button variant="danger" icon="trash" onClick={() => uninstall(target)}>{t('卸载…', 'Uninstall…')}</Button>
        </div>
      </Section>
    </div>
  );
}
