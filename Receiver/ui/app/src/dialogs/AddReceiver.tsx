import { useState } from 'preact/hooks';
import { HarnessProgramField, HubAddressField, hubAddress } from '../components/ConnectionFields.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, Field, Modal, Notice, Segmented } from '../components/ui.tsx';
import { busy, dialog, run, select, state } from '../store.ts';
import { secretLabel } from '../tabs/Access.tsx';
import { supportsNativeConfigDirectory } from '../tabs/NativeFollow.tsx';

const INSTANCE = /^[a-z0-9][a-z0-9-]*$/;

export function AddReceiver() {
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

  const chooseIntegration = (next: string) => {
    setName(next);
    setSecrets({});
    setAccept(false);
    setBin('');
  };

  const close = () => { dialog.value = null; };
  if (!integration) {
    return <Modal title="添加接收端" icon="plus" onClose={close}><p class="muted">这个仓库里没有可安装的接入。</p></Modal>;
  }
  const target = instance.trim() ? `${integration.name}@${instance.trim()}` : integration.name;
  const installing = busy.value === `安装 ${target}`;
  const missing = integration.secrets.filter(secret => !secrets[secret]?.trim());
  let blocker: string | null = null;
  if (instance.trim() && !INSTANCE.test(instance.trim())) blocker = '实例名只能用小写字母、数字和 -，且不能以 - 开头。';
  else if (integration.targets.some(item => item.target === target)) blocker = `${target} 已经装好了；要再加一个，填一个实例名。`;
  else if (hubUrl.trim() && !destination) blocker = '检查 Hub 地址。';
  else if (authMode === 'discovery' && !credentialSaved) blocker = '发现好友需要先保存接收端凭证；或者改用接入 Token。';
  else if (authMode === 'token' && !token.trim()) blocker = '填写接入 Token。';
  else if (missing.length) blocker = `填写 ${missing.map(secretLabel).join('、')}。`;
  else if (integration.experimental && !accept) blocker = '这是实验性接入：先勾选确认。';

  const submit = async () => {
    if (blocker) return;
    const result = await run(`安装 ${target}`, '/api/install', {
      integration: integration.name, instance: instance.trim() || null,
      secrets: Object.fromEntries(Object.entries(secrets).map(([key, value]) => [key, value.trim()]).filter(([, value]) => value)),
      token: authMode === 'token' ? token.trim() : null, bin: bin.trim() || undefined,
      hubUrl: destination ?? undefined, acceptExperimental: accept,
    });
    if (result?.ok) { close(); select(target, 'overview'); }
  };

  return (
    <Modal title="添加接收端" icon="plus" size="lg" onClose={close}
      footer={<>
        <span class="foot-hint">{blocker ?? (authMode === 'discovery' ? `装好后到 Hub 的「发现好友」里把 ${target} 加为好友。` : '装好后直接以这位好友的身份连接 Hub。')}</span>
        <Button variant="ghost" onClick={close}>取消</Button>
        <Button variant="primary" icon="play" busy={installing} disabled={Boolean(blocker) || installing} onClick={submit}>安装并启动</Button>
      </>}>
      <div class="add-grid">
        <fieldset class="pick">
          <legend class="field-label">接入</legend>
          {integrations.map(item => (
            <label class={`pick-card ${item.name === integration.name ? 'is-active' : ''}`}>
              <input type="radio" name="integration" value={item.name} checked={item.name === integration.name} onChange={() => chooseIntegration(item.name)} />
              <span class="pick-title"><strong>{item.name}</strong>{item.experimental && <span class="tag tag-warn">实验性</span>}</span>
              <span class="pick-desc">{item.description}</span>
              <span class="pick-meta">{item.targets.length ? `已装 ${item.targets.length} 个` : '未安装'}{supportsNativeConfigDirectory(item) ? '，可跟随本机配置' : item.login.length ? '，官方账号登录' : ''}</span>
            </label>
          ))}
        </fieldset>

        <div class="form-stack">
          <Field label="实例名（可选）" hint={`留空 = 默认实例；再加一个时填，例如 work。目标：${target}`}>
            <input class="input mono" value={instance} spellcheck={false} placeholder="work" onInput={event => setInstance((event.currentTarget as HTMLInputElement).value)} />
          </Field>
          <HubAddressField value={hubUrl} optional onChange={value => {
            if (hubAddress(value) !== destination) setToken('');
            setHubUrl(value);
          }} />
          <HarnessProgramField key={integration.name} integration={integration} value={bin} onChange={setBin} optional />
          {integration.secrets.map(secret => (
            <Field label={secretLabel(secret)} hint="保存在此接收端的本机配置中">
              <input class="input" type="password" autocomplete="off" spellcheck={false} value={secrets[secret] ?? ''}
                onInput={event => setSecrets({ ...secrets, [secret]: (event.currentTarget as HTMLInputElement).value })} />
            </Field>
          ))}
          {!customHub && <div class="field">
            <span class="field-label">连接 Hub 的方式</span>
            <Segmented label="连接 Hub 的方式" value={mode} onChange={setMode} options={[
              { value: 'discovery', label: '发现好友', icon: 'sparkle' },
              { value: 'token', label: '接入 Token', icon: 'link' },
            ]} />
            <span class="field-hint">{mode === 'discovery' ? '用接收端凭证报到，在 Hub 的「发现好友」里确认。' : '用一位已有好友的接入 Token，不走发现好友。'}</span>
          </div>}
          {authMode === 'token' && (
            <Field label="接入 Token" hint="在 Hub 的「好友编辑 → 接收端」里生成配对 Token。">
              <input class="input" type="password" autocomplete="off" spellcheck={false} value={token} onInput={event => setToken((event.currentTarget as HTMLInputElement).value)} />
            </Field>
          )}
          {integration.login.length > 0 && <p class="field-hint"><Icon name="user" size={14} />
            {supportsNativeConfigDirectory(integration)
              ? '装好后在「凭据与代理」查看本机配置目录或登录此实例。'
              : `装好后在“凭据与代理”里用 ${integration.name} 自己的官方账号登录。`}
          </p>}
          {integration.experimental && (
            <Notice tone="warn" title="实验性接入">
              <p>{integration.experimental}</p>
              <label class="check-option">
                <input type="checkbox" checked={accept} onChange={event => setAccept((event.currentTarget as HTMLInputElement).checked)} />
                <span><strong>我了解它依赖实验性接口，仍要安装</strong></span>
              </label>
            </Notice>
          )}
        </div>
      </div>
    </Modal>
  );
}
