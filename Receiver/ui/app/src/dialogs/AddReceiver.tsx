import { useState } from 'preact/hooks';
import { HarnessProgramField, HubAddressField, hubAddress } from '../components/ConnectionFields.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, Field, Modal, Notice, Segmented } from '../components/ui.tsx';
import { resolvedLang, t } from '../i18n.ts';
import { busy, dialog, run, select, state } from '../store.ts';
import { secretLabel } from '../tabs/Access.tsx';
import { supportsNativeConfigDirectory } from '../tabs/NativeFollow.tsx';

const INSTANCE = /^[a-z0-9][a-z0-9-]*$/;

export function AddReceiver() {
  const lang = resolvedLang.value;
  const integrations = state.value?.integrations ?? [];
  const credentialSaved = state.value?.credentialSaved ?? false;
  const [name, setName] = useState(integrations[0]?.name ?? '');
  const [instance, setInstance] = useState('');
  const [secrets, setSecrets] = useState<Record<string, string>>({});
  const [mode, setMode] = useState<'discovery' | 'token'>('token');
  const [token, setToken] = useState('');
  const [accept, setAccept] = useState(false);
  const [bin, setBin] = useState('');
  const [hubUrl, setHubUrl] = useState(state.value?.hub.url ?? '');
  const integration = integrations.find(item => item.name === name) ?? integrations[0];
  const destination = hubAddress(hubUrl);
  const customHub = destination !== null && destination !== hubAddress(state.value?.hub.url ?? '');
  const authMode = customHub ? 'token' : mode;
  const claudeCapability = integration?.name === 'claude-code' ? state.value?.capabilities?.claudeCode : null;

  const chooseIntegration = (next: string) => {
    setName(next);
    setSecrets({});
    setAccept(false);
    setBin('');
  };

  const close = () => { dialog.value = null; };
  if (!integration) {
    return <Modal title={t('添加接收端', 'Add Receiver')} icon="plus" onClose={close}><p class="muted">{t('这个仓库里没有可安装的接入。', 'No installable integrations are available.')}</p></Modal>;
  }
  const target = instance.trim() ? `${integration.name}@${instance.trim()}` : integration.name;
  const installLabel = t(`安装 ${target}`, `Install ${target}`);
  const installing = busy.value === installLabel;
  const missing = integration.secrets.filter(secret => !secrets[secret]?.trim());
  let blocker: string | null = null;
  if (instance.trim() && !INSTANCE.test(instance.trim())) blocker = t('实例名只能用小写字母、数字和 -，且不能以 - 开头。', 'Instance name may only use lowercase letters, digits, and -, and cannot start with -.');
  else if (integration.targets.some(item => item.target === target)) blocker = t(`${target} 已经装好了；要再加一个，填一个实例名。`, `${target} is already installed; enter an instance name to add another.`);
  else if (hubUrl.trim() && !destination) blocker = t('检查 Hub 地址。', 'Check the Hub URL.');
  else if (authMode === 'discovery' && !credentialSaved) blocker = t('发现好友需要先保存接收端凭证；或者改用接入 Token。', 'Friend Discovery requires a saved receiver credential, or switch to an access token.');
  else if (authMode === 'token' && !token.trim()) blocker = t('填写接入 Token。', 'Enter the access token.');
  else if (missing.length) blocker = t(`填写 ${missing.map(secretLabel).join('、')}。`, `Enter ${missing.map(secretLabel).join(', ')}.`);
  else if (integration.experimental && !accept) blocker = t('这是实验性接入：先勾选确认。', 'Experimental integration: check the confirmation box first.');

  const submit = async () => {
    if (blocker) return;
    const result = await run(installLabel, '/api/install', {
      integration: integration.name, instance: instance.trim() || null,
      secrets: Object.fromEntries(Object.entries(secrets).map(([key, value]) => [key, value.trim()]).filter(([, value]) => value)),
      token: authMode === 'token' ? token.trim() : null, bin: bin.trim() || undefined,
      hubUrl: destination ?? undefined, acceptExperimental: accept,
    });
    if (result?.ok) { close(); select(target, 'overview'); }
  };

  return (
    <Modal title={t('添加接收端', 'Add Receiver')} icon="plus" size="lg" onClose={close}
      footer={<>
        <span class="foot-hint">{blocker ?? (authMode === 'discovery'
          ? t(`装好后到 Hub 的「发现好友」里把 ${target} 加为好友。`, `After installation, add ${target} as a friend under Discover Friends on Hub.`)
          : t('装好后直接以这位好友的身份连接 Hub。', 'After installation, connects to Hub directly as that friend.'))}</span>
        <Button variant="ghost" onClick={close}>{t('取消', 'Cancel')}</Button>
        <Button variant="primary" icon="play" busy={installing} disabled={Boolean(blocker) || installing} onClick={submit}>{t('安装并启动', 'Install & Start')}</Button>
      </>}>
      <div class="add-grid">
        <fieldset class="pick">
          <legend class="field-label">{t('接入', 'Integration')}</legend>
          {integrations.map(item => (
            <label class={`pick-card ${item.name === integration.name ? 'is-active' : ''}`}>
              <input type="radio" name="integration" value={item.name} checked={item.name === integration.name} onChange={() => chooseIntegration(item.name)} />
              <span class="pick-title"><strong>{item.displayName ?? item.name}</strong>{item.displayName && item.displayName !== item.name && <span class="pick-id">{item.name}</span>}{item.experimental && <span class="tag tag-warn">{t('实验性', 'Experimental')}</span>}</span>
              <span class="pick-desc">{item.description}</span>
              <span class="pick-meta">{item.targets.length ? t(`已装 ${item.targets.length} 个`, `${item.targets.length} installed`) : t('未安装', 'Not installed')}{supportsNativeConfigDirectory(item) ? t('，可跟随本机配置', ', local config supported') : item.login.length ? t('，官方账号登录', ', official account sign-in') : ''}</span>
            </label>
          ))}
        </fieldset>

        <div class="form-stack">
          <Field label={t('实例名（可选）', 'Instance name (optional)')} hint={t(`留空 = 默认实例；再加一个时填，例如 work。目标：${target}`, `Leave blank for default; enter one to add another (e.g. work). Target: ${target}`)}>
            <input class="input mono" value={instance} spellcheck={false} placeholder="work" onInput={event => setInstance((event.currentTarget as HTMLInputElement).value)} />
          </Field>
          <HubAddressField value={hubUrl} optional onChange={value => {
            if (hubAddress(value) !== destination) setToken('');
            setHubUrl(value);
          }} />
          <HarnessProgramField key={integration.name} integration={integration} value={bin} onChange={setBin} optional />
          {integration.secrets.map(secret => (
            <Field label={secretLabel(secret)} hint={t('保存在此接收端的本机配置中', 'Stored in this receiver’s local configuration')}>
              <input class="input" type="password" autocomplete="off" spellcheck={false} value={secrets[secret] ?? ''}
                onInput={event => setSecrets({ ...secrets, [secret]: (event.currentTarget as HTMLInputElement).value })} />
            </Field>
          ))}
          {!customHub && <div class="field">
            <span class="field-label">{t('连接 Hub 的方式', 'Hub connection mode')}</span>
            <Segmented label={t('连接 Hub 的方式', 'Hub connection mode')} value={mode} onChange={setMode} options={[
              { value: 'discovery', label: lang === 'zh-CN' ? '发现好友' : 'Friend Discovery', icon: 'sparkle' },
              { value: 'token', label: lang === 'zh-CN' ? '接入 Token' : 'Access Token', icon: 'link' },
            ]} />
            <span class="field-hint">{mode === 'discovery'
              ? t('用接收端凭证报到，在 Hub 的「发现好友」里确认。', 'Announce with the receiver credential and approve in Discover Friends on Hub.')
              : t('用一位已有好友的接入 Token，不走发现好友。', 'Connect with an existing friend access token, skipping discovery.')}</span>
          </div>}
          {authMode === 'token' && (
            <Field label={t('接入 Token', 'Access Token')} hint={t('在 Hub 的「好友编辑 → 接收端」里生成配对 Token。', 'Generate a pairing token under Hub Edit Friend → Receiver.')}>
              <input class="input" type="password" autocomplete="off" spellcheck={false} value={token} onInput={event => setToken((event.currentTarget as HTMLInputElement).value)} />
            </Field>
          )}
          {integration.login.length > 0 && <p class="field-hint"><Icon name="user" size={14} />
            {supportsNativeConfigDirectory(integration)
              ? t('装好后在「凭据与代理」查看本机配置目录或登录此实例。', 'After install, choose a local config directory or sign in under Credentials & Proxy.')
              : t(`装好后在“凭据与代理”里用 ${integration.displayName ?? integration.name} 自己的官方账号登录。`, `After install, sign in with ${integration.displayName ?? integration.name}'s official account under Credentials & Proxy.`)}
          </p>}
          {claudeCapability && !claudeCapability.available && (
            <Notice tone="warn" title={t('Claude Code 可选依赖未就绪', 'Claude Code Optional Dependency Missing')}>
              <p>{claudeCapability.hint}</p>
            </Notice>
          )}
          {integration.experimental && (
            <Notice tone="warn" title={t('实验性接入', 'Experimental integration')}>
              <p>{integration.experimental}</p>
              <label class="check-option">
                <input type="checkbox" checked={accept} onChange={event => setAccept((event.currentTarget as HTMLInputElement).checked)} />
                <span><strong>{t('我了解它依赖实验性接口，仍要安装', 'I understand this depends on an experimental API and want to install anyway')}</strong></span>
              </label>
            </Notice>
          )}
        </div>
      </div>
    </Modal>
  );
}
