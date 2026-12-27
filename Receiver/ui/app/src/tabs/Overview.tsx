import type { ComponentChildren } from 'preact';
import { useState } from 'preact/hooks';
import { start, switchToDiscovery, uninstall } from '../actions.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, copyText, relativeTime, Field, Notice, Section } from '../components/ui.tsx';
import { resolvedLang, t } from '../i18n.ts';
import { dialog, notify, openAccess, run, select, selectTab, state } from '../store.ts';
import type { Integration, Target } from '../types.ts';
import { readinessOf, secretLabel, type ReadinessItem } from '../lib/readiness.ts';
import { BrowseRootsSettings } from './BrowseRootsSettings.tsx';
import { ConnectionSettings } from './ConnectionSettings.tsx';

const CHECK_ICON: Record<'block' | 'attention' | 'ready', string> = { ready: 'check', attention: 'info', block: 'alert' };

export function RepairButton({ item, target, primary = false }: { item: ReadinessItem; target: Target; primary?: boolean }) {
  const action = item.action;
  if (!action) return null;
  const icon = action.kind === 'start' ? 'play' : action.kind === 'credential' ? 'key' : action.kind === 'login' ? 'user' : action.kind === 'discovery' ? 'compass' : 'chevron';
  const run = () => {
    if (action.kind === 'credential') dialog.value = 'credential';
    else if (action.kind === 'discovery') void switchToDiscovery(target);
    else if (action.kind === 'start') void start(target);
    else if (action.kind === 'models') select(target.target, 'models');
    else openAccess(action.focus, target.target);
  };
  return <Button size="sm" variant={primary ? 'primary' : 'soft'} icon={icon} onClick={run}>{action.label}</Button>;
}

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
  const readiness = readinessOf(integration, target, state.value?.credentialSaved ?? false, t);
  const rank = { block: 0, attention: 1, ready: 2 } as const;
  const issues = [...readiness.open].sort((a, b) => rank[a.severity] - rank[b.severity]);
  const primary = issues.find(item => item.action) ?? issues[0];
  const readyItems = readiness.items.filter(item => item.severity === 'ready');
  const settings = target.settings;
  const experimental = target.experimental || integration.experimental;
  const hubUrl = target.hubUrl ?? state.value?.hub.url ?? null;
  const headline = readiness.blocking
      ? t(`${readiness.blocking} 项阻塞`, `${readiness.blocking} blocker(s)`)
      : t(`${readiness.attention} 项待确认`, `${readiness.attention} item(s) to confirm`);
  const summary = readiness.state === 'blocked'
      ? [
        readiness.attention ? t(`${readiness.attention} 项待确认`, `${readiness.attention} to confirm`) : '',
        t(`${readiness.ready} 项已就绪`, `${readiness.ready} already ready`),
      ].filter(Boolean).join(' · ')
      : t(`${readiness.ready} 项已就绪`, `${readiness.ready} already ready`);
  return (
    <div class="tab-body">
      {target.needsMigration && <Migrate integration={integration} target={target} />}

      <div class="overview-grid">
        <Section title={t('就绪检查', 'Readiness')} icon="shield">
          {issues.length > 0 && <div class={`readiness-summary is-${readiness.state}`} role="status" aria-live="polite">
            <span class="readiness-mark"><Icon name={readiness.state === 'blocked' ? 'alert' : 'info'} size={18} /></span>
            <div class="readiness-copy"><strong>{headline}</strong><span>{summary}</span></div>
            {primary?.action && <RepairButton item={primary} target={target} primary />}
          </div>}
          {issues.length > 0 && (
            <ul class="checklist readiness-open">
              {issues.map(item => (
                <li class={`check check-${item.severity}`}>
                  <span class="check-icon"><Icon name={CHECK_ICON[item.severity]} size={15} /></span>
                  <div class="check-text">
                    <strong>{item.title}</strong>
                    {item.detail && <span>{item.detail}</span>}
                  </div>
                  {item !== primary && <RepairButton item={item} target={target} />}
                </li>
              ))}
            </ul>
          )}
          {readyItems.length > 0 && (
            <details class="readiness-details">
              <summary>
                <Icon name="chevron" size={14} />
                {readiness.state === 'ready' ? t(`${readiness.total} 项检查通过`, `${readiness.total} checks passed`) : t(`查看 ${readyItems.length} 项已就绪检查`, `View ${readyItems.length} ready check(s)`)}
              </summary>
              <ul class="checklist">
                {readyItems.map(item => (
                  <li class={`check check-${item.severity}`}>
                    <span class="check-icon"><Icon name={CHECK_ICON[item.severity]} size={15} /></span>
                    <div class="check-text">
                      <strong>{item.title}</strong>
                      {item.detail && <span>{item.detail}</span>}
                    </div>
                    <RepairButton item={item} target={target} />
                  </li>
                ))}
              </ul>
            </details>
          )}
        </Section>

        <Section title={t('配置', 'Configuration')} icon="server"
          description={target.connectionVersion ? t('保存后，启动或重启接收端以应用新设置。', 'Start or restart the receiver after saving to apply changes.') : undefined}>
          {target.connectionVersion && <ConnectionSettings integration={integration} target={target} />}
          <dl class="facts">
            {experimental && <Fact label={t('实验性接入', 'Experimental')} value={experimental} />}
            <Fact label={t('接入方式', 'Integration')} value={integration.description} />
            <Fact label={t('上次事件', 'Last event')} value={relativeTime(target.lastEventAt, resolvedLang.value)} />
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
