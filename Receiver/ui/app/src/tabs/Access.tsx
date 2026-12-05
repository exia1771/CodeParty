import { signal } from '@preact/signals';
import { useEffect, useState } from 'preact/hooks';
import { api, post } from '../api.ts';
import { logout, switchToDiscovery } from '../actions.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, copyText, Field, IconButton, Notice, Section, Segmented } from '../components/ui.tsx';
import { draftFor, markDirty } from '../drafts.ts';
import { resolvedLang, t } from '../i18n.ts';
import {
  CUSTOM_ENV_LIMIT,
  canKeepSavedSecret,
  isDeclaredSecret,
  looksLikeSecretName,
  customEnvDirty,
  validateCustomEnvForm,
  type CustomEnvRow,
} from '../lib/custom-env.ts';
import { beginSave, canSave, editDraft, endSave, reloadDraft } from '../lib/draft.ts';
import { rowKey } from '../lib/settings.ts';
import { accessFocus, busy, notify, refresh, run, state } from '../store.ts';
import type { CustomEnvEntry, Integration, Target } from '../types.ts';
import { NativeFollow, supportsNativeConfigDirectory } from './NativeFollow.tsx';

export const secretLabel = (name: string) => name === 'DEEPSEEK_API_KEY' ? 'DeepSeek API Key' : name;

function loginMethodMeta(key: string): { label: string; hint: string } {
  switch (key) {
    case 'device': return { label: t('设备码', 'Device code'), hint: t('在浏览器打开登录页、输入一次性验证码；WSL 里也能用（推荐）', 'Open the sign-in page in any browser and enter a one-time code; works inside WSL (recommended)') };
    case 'browser': return { label: t('浏览器', 'Browser'), hint: t('打开官方登录页，登录后回调到本机端口', 'Open the official sign-in page with local callback') };
    case 'api_key': return { label: 'API Key', hint: t('保存在本机接收端，不经过 Hub，也不会回显', 'Stored locally on the receiver; never sent to Hub or echoed back') };
    case 'cn': return { label: t('MiniMax 中国账号', 'MiniMax China Account'), hint: t('运行官方中国区登录；浏览器完成授权后回到这里', 'Starts the official China-region sign-in; finish in the browser and return here') };
    case 'global': return { label: t('MiniMax Global 账号', 'MiniMax Global Account'), hint: t('运行官方 Global 登录；浏览器完成授权后回到这里', 'Starts the official Global sign-in; finish in the browser and return here') };
    case 'google': return { label: t('Google 账号', 'Google Account'), hint: t('打开官方登录页登录 Google 账号，再把页面给出的授权码或跳转网址粘贴到这里', 'Sign in with Google on the official page, then paste the authorization code or redirect URL here') };
    case 'claudeai': return { label: t('Claude 订阅', 'Claude Subscription'), hint: t('打开官方登录页登录 Claude 账号，再把页面给出的授权码粘贴到这里', 'Sign in to Claude on the official page, then paste the authorization code here') };
    case 'console': return { label: 'Anthropic Console', hint: t('用 Console 账号（按 API 计费）登录，再把页面给出的授权码粘贴到这里', 'Sign in with a Console (API-billed) account, then paste the authorization code here') };
    default: return { label: key, hint: '' };
  }
}
// A sign-in that waits for the code its page shows (Claude Code prints "Paste code here if prompted";
// Antigravity prints "Then paste the authorization code, or the full URL of the page you land on, and press Enter:").
const PASTE_PROMPT = /paste (?:the )?(?:authorization )?code/i;
// Sign-in pages are https and carry no user:password@; a masked proxy line must not become the link.
const URL_PATTERN = /https:\/\/[^\s<>"'@]+(?=[\s<>"']|$)/g;
const CODE_PATTERN = /\b[A-Z0-9]{4}-[A-Z0-9]{4,6}\b/;

// Sign-ins outlive tab switches: one job per target.
interface LoginJob { job: string; output: string; done: boolean; ok: boolean }
const loginJobs = signal<Record<string, LoginJob>>({});
const setJob = (target: string, job: LoginJob | null) => {
  const next = { ...loginJobs.value };
  if (job) next[target] = job; else delete next[target];
  loginJobs.value = next;
};

async function pollLogin(target: string, job: string) {
  while (loginJobs.value[target]?.job === job) {
    const progress = await api<{ done: boolean; ok: boolean; output: string }>(`/api/login?job=${encodeURIComponent(job)}`).catch(() => null);
    if (loginJobs.value[target]?.job !== job) return;
    if (progress && typeof progress.output === 'string') setJob(target, { job, output: progress.output, done: progress.done !== false, ok: Boolean(progress.ok) });
    if (!progress || progress.done !== false) {
      notify(Boolean(progress?.ok), t(`${target} 登录`, `${target} sign-in`), progress?.ok ? t('登录完成；重启接收端后生效。', 'Sign-in finished; restart the receiver to apply it.') : t('登录没有完成，详情见登录面板。', 'Sign-in did not finish; check the sign-in panel for details.'));
      refresh();
      return;
    }
    await new Promise(resolve => setTimeout(resolve, 1500));
  }
}

function LoginOutput({ output }: { output: string }) {
  const parts: (string | preact.JSX.Element)[] = [];
  let last = 0;
  for (const match of output.matchAll(URL_PATTERN)) {
    parts.push(output.slice(last, match.index), <a href={match[0]} target="_blank" rel="noopener noreferrer">{match[0]}</a>);
    last = match.index! + match[0].length;
  }
  parts.push(output.slice(last));
  return <pre class="console">{parts}</pre>;
}

function Login({ integration, target }: { integration: Integration; target: Target }) {
  const [method, setMethod] = useState(integration.login[0]);
  const [key, setKey] = useState('');
  const [authCode, setAuthCode] = useState('');
  const [codeSent, setCodeSent] = useState('');
  const job = loginJobs.value[target.target];
  const signedIn = target.login?.state === 'signed_in';
  const running = job && !job.done;
  const output = job?.output ?? '';
  const code = output.match(CODE_PATTERN)?.[0];
  const link = output.split('\n').filter(line => !line.startsWith('使用代理') && !line.startsWith('Using proxy')).join('\n').match(URL_PATTERN)?.[0];
  const wantsCode = Boolean(running && PASTE_PROMPT.test(output) && codeSent !== job?.job);
  const apiKeySignInLabel = t(`${target.target} 用 API Key 登录`, `Sign in ${target.target} with API Key`);

  const submitCode = async () => {
    if (!job || !authCode.trim()) return notify(false, t('授权码', 'Authorization Code'), t('没有填写授权码。', 'Enter the authorization code.'));
    const result = await post('/api/login-code', { job: job.job, code: authCode.trim() }).catch(() => ({ ok: false, output: t('页面连不上管理服务。', 'Cannot reach the management service.') }));
    if (!result.ok) return notify(false, t(`${target.target} 登录`, `${target.target} sign-in`), result.output);
    setAuthCode('');
    setCodeSent(job.job);
  };

  const begin = async () => {
    if (method === 'api_key') {
      if (!key.trim()) return notify(false, t('登录', 'Sign In'), t('没有填写 API Key。', 'Enter an API Key.'));
      const result = await run(apiKeySignInLabel, '/api/login', { target: target.target, method, key: key.trim() });
      if (result?.ok) setKey('');
      return;
    }
    const result = await post('/api/login', { target: target.target, method }).catch(() => ({ ok: false, output: t('页面连不上管理服务。', 'Cannot reach the management service.'), job: undefined }));
    if (!result.ok || !result.job) return notify(false, t(`${target.target} 登录`, `${target.target} sign-in`), result.output);
    setJob(target.target, { job: result.job, output: t('正在启动登录…', 'Starting sign-in…'), done: false, ok: false });
    pollLogin(target.target, result.job);
  };

  return (
    <Section title={t('Harness 登录', 'Harness Sign-In')} icon="user"
      description={t(
        `${target.target} 的登录进程${target.proxy ? '使用实例代理 ' + target.proxy.url : '未设置代理，将直接连接'}。可在本页「代理」中修改。浏览器授权页面使用浏览器自己的网络设置。`,
        `Sign-in for ${target.target} ${target.proxy ? 'uses instance proxy ' + target.proxy.url : 'has no proxy set and connects directly'}. Change it under Proxy on this tab. Your browser’s authorization tab uses your browser network settings.`,
      )}
      actions={signedIn && !running ? <Button size="sm" variant="ghost" icon="logout" onClick={() => logout(target)}>{t('退出登录', 'Sign Out')}</Button> : null}>
      {signedIn && !running ? (
        <div class="signed-in"><Icon name="check" /><span>{t('已登录', 'Signed in')}{target.login?.summary ? `${t('：', ': ')}${target.login.summary}` : ''}{t('。要换账号先退出登录。', '. Sign out first to switch accounts.')}</span></div>
      ) : (
        <>
          {integration.login.length > 1 && (
            <Segmented label={t('登录方式', 'Sign-in method')} value={method} onChange={setMethod}
              options={integration.login.map(item => ({ value: item, label: loginMethodMeta(item).label }))} />
          )}
          <p class="field-hint">{loginMethodMeta(method).hint}</p>
          {method === 'api_key' && (
            <Field label="API Key">
              <input class="input" type="password" autocomplete="off" spellcheck={false} value={key}
                onInput={event => setKey((event.currentTarget as HTMLInputElement).value)}
                onKeyDown={event => { if (event.key === 'Enter') begin(); }} />
            </Field>
          )}
          <div class="row-actions">
            <Button variant="primary" icon="user" disabled={Boolean(running)} busy={busy.value === apiKeySignInLabel} onClick={begin}>{t('开始登录', 'Start Sign-In')}</Button>
            {running && <Button variant="ghost" onClick={() => post('/api/login-cancel', { job: job.job }).catch(() => null)}>{t('取消登录', 'Cancel Sign-In')}</Button>}
          </div>
        </>
      )}
      {running && (code || link) && (
        <div class="device-code">
          {code && <div class="device-code-value" aria-label={t('一次性验证码', 'One-time verification code')}>{code}</div>}
          <div class="row-actions">
            {link && <a class="btn btn-primary btn-md" href={link} target="_blank" rel="noopener noreferrer"><Icon name="external" size={17} /><span>{t('打开登录页', 'Open Sign-In Page')}</span></a>}
            {code && <Button icon="copy" onClick={async () => notify(await copyText(code), t('复制验证码', 'Copy Code'), code)}>{t('复制验证码', 'Copy Code')}</Button>}
          </div>
        </div>
      )}
      {wantsCode && (
        <div class="row-actions">
          <Field label={t('授权码', 'Authorization Code')}>
            <input class="input" type="password" autocomplete="off" spellcheck={false} value={authCode}
              aria-label={t('登录页给出的授权码', 'Authorization code from the sign-in page')}
              onInput={event => setAuthCode((event.currentTarget as HTMLInputElement).value)}
              onKeyDown={event => { if (event.key === 'Enter') submitCode(); }} />
          </Field>
          <Button variant="primary" icon="check" onClick={submitCode}>{t('提交授权码', 'Submit Code')}</Button>
        </div>
      )}
      {job && output.trim() && <LoginOutput output={output} />}
    </Section>
  );
}

function Proxy({ target }: { target: Target }) {
  const [url, setUrl] = useState('');
  // Only the extra entries: service.sh adds loopback and the Hub host itself.
  const [noProxy, setNoProxy] = useState('');
  const suggest = state.value?.terminalProxy;
  const setProxyLabel = t(`${target.target} 设置代理`, `Set proxy for ${target.target}`);
  const save = async () => {
    if (!url.trim()) return notify(false, t('设置代理', 'Set Proxy'), t('没有填写代理地址。', 'Enter a proxy URL.'));
    const result = await run(setProxyLabel, '/api/proxy', { target: target.target, url: url.trim(), noProxy: noProxy.trim() });
    if (result?.ok) setUrl('');
  };
  return (
    <Section title={t('代理', 'Proxy')} icon="globe"
      description={t(
        '代理只给这个实例用（服务和登录都用），不沿用终端里的代理变量；本机地址和 Hub 自动不走代理。保存后需手动重启接收端。端口填错是最常见的问题：Hub 上会一直显示“思考中”。',
        'Applies only to this instance (runtime and sign-in); ignores terminal proxy env vars. Loopback and Hub bypass automatically. Restart the receiver manually to apply. A wrong proxy port commonly shows as permanent “Thinking” on Hub.',
      )}
      actions={target.proxy ? <Button size="sm" variant="ghost" onClick={() => run(t(`${target.target} 清除代理`, `Clear proxy for ${target.target}`), '/api/proxy', { target: target.target, clear: true })}>{t('清除代理', 'Clear Proxy')}</Button> : null}>
      <div class="kv-line"><span>{t('当前', 'Current')}</span><strong class="mono">{target.proxy ? target.proxy.url : t('没有设置', 'Not set')}</strong></div>
      {target.proxy && <div class="kv-line"><span>{t('不走代理', 'Bypass')}</span><span class="mono">{target.proxy.noProxy || t('（默认）', '(default)')}</span></div>}
      {suggest && suggest.url !== target.proxy?.url && (
        <div class="suggest">
          <Icon name="sparkle" size={16} />
          <span>{t('运行这个页面的终端在用', 'Terminal proxy detected:')} <code>{suggest.url}</code></span>
          {suggest.fill ? <Button size="sm" onClick={() => setUrl(suggest.fill!)}>{t('填入', 'Use')}</Button> : <span class="muted">{t('（带账号，需手动填写）', '(contains credentials; enter manually)')}</span>}
        </div>
      )}
      <div class="form-grid">
        <Field label={t('代理地址', 'Proxy URL')} hint={t('http://主机:端口；也可 https、socks5、socks5h，可带 用户:密码@', 'http://host:port (also https, socks5, socks5h; optional user:pass@)')}>
          <input class="input mono" value={url} spellcheck={false} placeholder="http://127.0.0.1:7890"
            onInput={event => setUrl((event.currentTarget as HTMLInputElement).value)} onKeyDown={event => { if (event.key === 'Enter') save(); }} />
        </Field>
        <Field label={t('额外不走代理（可选）', 'Additional bypass hosts (optional)')} hint={t('逗号分隔', 'Comma-separated')}>
          <input class="input mono" value={noProxy} spellcheck={false} placeholder="example.internal,10.0.0.0/8"
            onInput={event => setNoProxy((event.currentTarget as HTMLInputElement).value)} onKeyDown={event => { if (event.key === 'Enter') save(); }} />
        </Field>
      </div>
      <div class="row-actions"><Button variant="primary" onClick={save} busy={busy.value === setProxyLabel}>{t('保存代理', 'Save Proxy')}</Button></div>
    </Section>
  );
}

function SecretRow({ target, name, saved }: { target: Target; name: string; saved: boolean }) {
  const [value, setValue] = useState('');
  const label = t(`更换 ${name}`, `Update ${name}`);
  const save = async () => {
    if (!value.trim()) return;
    const result = await run(label, '/api/secret', { target: target.target, name, value: value.trim() });
    if (result?.ok) setValue('');
  };
  return (
    <div class="secret-row" data-access-focus={`secret:${name}`}>
      <div class="secret-name">
        <span class={`dot ${saved ? 'dot-ok' : 'dot-bad'}`} />
        <div><strong>{secretLabel(name)}</strong><span>{saved ? t('已保存', 'Saved') : t('未保存', 'Not saved')}{(target.extensionSecrets ?? []).includes(name) ? t('，扩展引用', ', referenced by extension') : ''}</span></div>
      </div>
      <input class="input" type="password" autocomplete="off" spellcheck={false} value={value} aria-label={t(`${secretLabel(name)} 新的值`, `New value for ${secretLabel(name)}`)}
        placeholder={saved ? t('输入新值以更换', 'Enter new value to replace') : t('输入值', 'Enter value')} onInput={event => setValue((event.currentTarget as HTMLInputElement).value)}
        onKeyDown={event => { if (event.key === 'Enter') save(); }} />
      <Button variant={value.trim() ? 'primary' : 'soft'} disabled={!value.trim()} busy={busy.value === label} onClick={save}>{t('保存', 'Save')}</Button>
    </div>
  );
}

function Token({ target }: { target: Target }) {
  const [token, setToken] = useState('');
  const credentialSaved = state.value?.credentialSaved;
  const save = async () => {
    if (!token.trim()) return notify(false, t('使用接入 Token', 'Use Access Token'), t('没有填写 Token。', 'Enter a token.'));
    const result = await run(t(`${target.target} 使用接入 Token`, `Set access token for ${target.target}`), '/api/token', { target: target.target, token: token.trim() });
    if (result?.ok) setToken('');
  };
  return (
    <Section title={t('接入方式', 'Connection Auth')} icon="link"
      description={target.mode === 'token'
        ? t('现在是手动模式：用一位已有好友的接入 Token 连接 Hub。', 'Manual mode: connecting to Hub using an existing friend’s access token.')
        : t('现在用接收端凭证向 Hub 报到（发现好友）。也可以改用一位已有好友的接入 Token。', 'Currently registering via the receiver credential (Friend Discovery). You can also switch to an existing friend’s access token.')}
      actions={target.mode === 'token' && credentialSaved ? <Button size="sm" variant="ghost" onClick={() => switchToDiscovery(target)}>{t('改用发现好友', 'Switch to Discovery')}</Button> : null}>
      <div class="inline-form labeled">
        <Field label={t('接入 Token', 'Access Token')} hint={t('Hub 好友资料页 → 设置接入凭据 → 生成接入 Token', 'Hub Friend Profile → Connection Credentials → Generate Access Token')}>
          <input class="input" type="password" autocomplete="off" spellcheck={false} value={token}
            onInput={event => setToken((event.currentTarget as HTMLInputElement).value)} onKeyDown={event => { if (event.key === 'Enter') save(); }} />
        </Field>
        <Button variant={token.trim() ? 'primary' : 'soft'} disabled={!token.trim()} onClick={save}>{t('保存', 'Save')}</Button>
      </div>
    </Section>
  );
}

interface SavedCustomEnv {
  entries: CustomEnvEntry[];
  version: string | null;
}

const customEnvKind = {
  version: (saved: SavedCustomEnv) => saved.version,
  toForm: ({ entries }: SavedCustomEnv): CustomEnvRow[] => entries.map(entry => ({
    key: rowKey(),
    name: entry.name,
    secret: entry.secret,
    value: entry.secret ? '' : (entry.value ?? ''),
    savedSecret: entry.secret,
    savedName: entry.name,
    savedHasValue: entry.hasValue,
  })),
};

const savedCustomEnv = (target: Target): SavedCustomEnv => ({
  entries: target.customEnv?.entries ?? [],
  version: target.customEnv?.version ?? null,
});

const toCustomEnvRows = (entries: CustomEnvEntry[]): CustomEnvRow[] => entries.map(entry => ({
  key: rowKey(),
  name: entry.name,
  secret: entry.secret,
  value: entry.secret ? '' : (entry.value ?? ''),
  savedSecret: entry.secret,
  savedName: entry.name,
  savedHasValue: entry.hasValue,
}));

const restartReasonText = (reason: string | null | undefined) => {
  switch (reason) {
    case 'env': return t('环境变量已保存。', 'Environment variables were saved.');
    case 'secret': case 'login': return t('凭据或登录状态已更新。', 'Credentials or sign-in state changed.');
    case 'logout': return t('已退出登录。', 'Sign-out was saved.');
    case 'proxy': return t('代理设置已保存。', 'Proxy settings were saved.');
    case 'token': case 'credential': return t('接入凭据已保存。', 'Connection credentials were saved.');
    case 'follow': return t('跟随本机配置已更新。', 'Local follow settings changed.');
    default: return t('配置已保存。', 'Configuration was saved.');
  }
};

/** One banner for every saved-but-not-yet-live change; a manual restart clears it. */
function RestartNotice({ target }: { target: Target }) {
  if (!target.restartRequired) return null;
  const label = t(`重启 ${target.target}`, `Restart ${target.target}`);
  return (
    <Notice tone="warn" title={t('有配置等待重启后生效', 'Saved changes are waiting for a restart')}>
      <div class="restart-notice">
        <span>{restartReasonText(target.restartReason)}{t('当前接收端仍在用旧配置；确认后手动重启。', 'The running receiver still uses the previous configuration. Restart it when ready.')}</span>
        <Button size="sm" variant="primary" icon="restart" busy={busy.value === label} onClick={() => run(label, '/api/action', { target: target.target, action: 'restart' })}>
          {t('立即重启', 'Restart Now')}
        </Button>
      </div>
    </Notice>
  );
}

function EnvRows({ rows, disabled, validation, declaredSecrets, onPatch, onRemove }: {
  rows: CustomEnvRow[];
  disabled: boolean;
  validation: ReturnType<typeof validateCustomEnvForm>;
  declaredSecrets: string[];
  onPatch: (key: string, patch: Partial<CustomEnvRow>) => void;
  onRemove: (key: string) => void;
}) {
  return (
    <>
      {rows.map((row, index) => {
        const error = validation.rowErrors[row.key];
        const keepingSecret = canKeepSavedSecret(row);
        const valuePlaceholder = keepingSecret
          ? t('已保存（留空保持不变，或输入新值覆盖）', 'Saved (leave blank to keep, or enter new value)')
          : row.secret
            ? t('输入敏感值', 'Enter secret value')
            : t('输入值', 'Enter value');
        return (
          <div class={`custom-env-row ${error ? 'has-error' : ''}`} key={row.key}>
            <div class="custom-env-row-main">
              <input
                class="input mono custom-env-name"
                value={row.name}
                placeholder="CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"
                aria-label={t(`环境变量名 ${index + 1}`, `Environment variable name ${index + 1}`)}
                autocomplete="off"
                spellcheck={false}
                disabled={disabled}
                onInput={event => {
                  const name = (event.currentTarget as HTMLInputElement).value;
                  onPatch(row.key, isDeclaredSecret(name, declaredSecrets) ? { name, secret: true } : { name });
                }}
              />
              <Segmented
                label={t(`${row.name || `变量 ${index + 1}`} 类型`, `Type for ${row.name || `variable ${index + 1}`}`)}
                value={row.secret ? 'secret' : 'plain'}
                onChange={mode => {
                  const nextSecret = mode === 'secret';
                  onPatch(row.key, {
                    secret: nextSecret,
                    value: !nextSecret && row.savedSecret && row.secret ? '' : row.value,
                  });
                }}
                options={[
                  { value: 'plain', label: t('普通', 'Plain') },
                  { value: 'secret', label: t('敏感', 'Secret') },
                ]}
              />
              {row.secret ? (
                <input
                  class="input custom-env-value"
                  type="password"
                  value={row.value}
                  placeholder={valuePlaceholder}
                  aria-label={t(`${row.name || `变量 ${index + 1}`} 的值`, `Value for ${row.name || `variable ${index + 1}`}`)}
                  autocomplete="off"
                  spellcheck={false}
                  disabled={disabled}
                  onInput={event => onPatch(row.key, { value: (event.currentTarget as HTMLInputElement).value })}
                />
              ) : (
                <input
                  class="input mono custom-env-value"
                  type="text"
                  value={row.value}
                  placeholder={valuePlaceholder}
                  aria-label={t(`${row.name || `变量 ${index + 1}`} 的值`, `Value for ${row.name || `variable ${index + 1}`}`)}
                  autocomplete="off"
                  spellcheck={false}
                  disabled={disabled}
                  onInput={event => onPatch(row.key, { value: (event.currentTarget as HTMLInputElement).value })}
                />
              )}
              <IconButton
                icon="trash"
                size="sm"
                label={t(`删除环境变量 ${row.name || index + 1}`, `Delete environment variable ${row.name || index + 1}`)}
                disabled={disabled}
                onClick={() => onRemove(row.key)}
              />
            </div>
            {error && <p class="custom-env-error">{error}</p>}
          </div>
        );
      })}
    </>
  );
}

/**
 * Receiver-wide defaults, edited from any instance. Secrets here are scoped by name: only an
 * instance that declares the same key receives the value. The instance editor overrides this page.
 */
function GlobalEnv({ target }: { target: Target }) {
  const saved = state.value?.globalEnv ?? { entries: [], version: null as string | null, invalid: false };
  const lang = resolvedLang.value;
  const [rows, setRows] = useState<CustomEnvRow[]>(() => toCustomEnvRows(saved.entries ?? []));
  const [baseline, setBaseline] = useState<string | null>(saved.version ?? null);
  const [dirty, setDirty] = useState(false);
  const [conflict, setConflict] = useState(false);
  const [saving, setSaving] = useState(false);
  const latestVersion = saved.version ?? null;
  const declaredSecrets = [...new Set((state.value?.integrations ?? []).flatMap(item => [
    ...item.secrets,
    ...(item.targets ?? []).flatMap(target => target.extensionSecrets ?? []),
    ...(item.name === 'antigravity' ? ['GEMINI_API_KEY', 'GOOGLE_API_KEY'] : []),
  ]))];
  const validation = validateCustomEnvForm(rows, declaredSecrets, lang);
  const unclaimedKeys = rows.filter(row => row.name.trim() && looksLikeSecretName(row.name)
    && !isDeclaredSecret(row.name, declaredSecrets));
  const saveLabel = t('保存全局环境变量', 'Save global environment');

  useEffect(() => {
    if (!latestVersion || latestVersion === baseline) return;
    if (saving) return;
    if (dirty) { setConflict(true); return; }
    const current = state.value?.globalEnv;
    setRows(toCustomEnvRows(current?.entries ?? []));
    setBaseline(latestVersion);
  }, [latestVersion, saving]);

  const update = (next: CustomEnvRow[]) => {
    setRows(next);
    setDirty(true);
    markDirty();
  };
  const addRow = () => {
    if (rows.length >= CUSTOM_ENV_LIMIT || saving) return;
    update([...rows, { key: rowKey(), name: '', secret: false, value: '', savedSecret: false, savedName: null, savedHasValue: false }]);
  };
  const patchRow = (key: string, patch: Partial<CustomEnvRow>) => update(rows.map(row => row.key === key ? { ...row, ...patch } : row));
  const removeRow = (key: string) => update(rows.filter(row => row.key !== key));
  const reload = () => {
    const current = state.value?.globalEnv;
    setRows(toCustomEnvRows(current?.entries ?? []));
    setBaseline(current?.version ?? null);
    setDirty(false);
    setConflict(false);
  };
  const save = async () => {
    if (!dirty || !baseline || !validation.ok || saving || busy.value) return;
    setSaving(true);
    const result = await run(saveLabel, '/api/custom-env', {
      scope: 'global',
      target: target.target,
      expectedVersion: baseline,
      entries: validation.entries,
    });
    setSaving(false);
    if (!result?.ok) return;
    const current = state.value?.globalEnv;
    if (current) {
      setRows(toCustomEnvRows(current.entries ?? []));
      setBaseline(current.version);
    }
    setDirty(false);
    setConflict(false);
  };

  return (
    <Section
      title={t('全局环境变量', 'Global Environment')}
      icon="globe"
      description={t(
        '对所有接收端生效的默认值。优先级从低到高：全局环境变量 → 实例环境变量 → 实例密钥文件 → 接入 Token/接收端凭据 → 实例代理；保留的系统变量不可覆盖。敏感值只注入声明了该名称的接收端（例如 DEEPSEEK_API_KEY 只给 DSH），不会串到其他实例。保存后各接收端需手动重启。',
        'Defaults for every receiver. Precedence, low to high: global environment → instance environment → instance key file → access token/receiver credential → instance proxy; reserved product/system names cannot be overridden. A secret is only injected into receivers that declare that name (for example DEEPSEEK_API_KEY reaches only DSH), never into unrelated instances. Restart each receiver manually to apply.',
      )}
      actions={(
        <Button size="sm" variant="soft" icon="plus" disabled={saving || rows.length >= CUSTOM_ENV_LIMIT} onClick={addRow}>
          {t('添加变量', 'Add Variable')}
        </Button>
      )}
    >
      {saved.invalid && (
        <Notice tone="warn" title={t('全局环境变量配置文件损坏', 'Corrupted global environment file')}>
          {t('保存新列表将覆盖无效配置。', 'Saving a new list overwrites the invalid file.')}
        </Notice>
      )}
      {conflict && (
        <Notice tone="warn" title={t('全局环境变量已在别处更新', 'Global environment updated elsewhere')}>
          {t('重新载入当前配置后再保存。', 'Reload the saved configuration before saving.')}
          <Button size="sm" onClick={reload}>{t('重新载入', 'Reload')}</Button>
        </Notice>
      )}
      {unclaimedKeys.length > 0 && (
        <Notice tone="warn" title={t('这些密钥名没有接收端声明', 'No receiver declares these key names')}>
          {t(
            `保存后不会注入任何实例：${unclaimedKeys.map(row => row.name).join('、')}。请先在对应实例的密钥或扩展中声明，或改用实例环境变量。`,
            `They will not reach any instance: ${unclaimedKeys.map(row => row.name).join(', ')}. Declare them in that instance's keys/extension first, or use the instance environment.`,
          )}
        </Notice>
      )}
      {validation.formError && <Notice tone="warn" title={validation.formError} />}
      {rows.length === 0 ? (
        <p class="field-hint">{t('未设置全局环境变量。', 'No global environment variables configured.')}</p>
      ) : (
        <div class="custom-env-list">
          <EnvRows rows={rows} disabled={saving} validation={validation} declaredSecrets={declaredSecrets} onPatch={patchRow} onRemove={removeRow} />
        </div>
      )}
      {(dirty || rows.length > 0) && (
        <div class="row-actions custom-env-footer">
          <Button variant="primary" disabled={!dirty || !validation.ok || saving || !baseline} busy={saving} onClick={save}>
            {t('保存', 'Save')}
          </Button>
          {dirty && <Button variant="ghost" disabled={saving} onClick={reload}>{t('放弃修改', 'Discard')}</Button>}
          <span class="custom-env-count mono">{rows.length}/{CUSTOM_ENV_LIMIT}</span>
        </div>
      )}
    </Section>
  );
}

function CustomEnv({ integration, target }: { integration: Integration; target: Target }) {
  const info = target.customEnv;
  const lang = resolvedLang.value;
  const draftSignal = draftFor(target, 'custom-env', customEnvKind, savedCustomEnv);
  const draft = draftSignal.value;
  const declaredSecrets = [
    ...integration.secrets,
    ...(target.extensionSecrets ?? []),
    ...(integration.name === 'antigravity' ? ['GEMINI_API_KEY', 'GOOGLE_API_KEY'] : []),
  ];
  const validation = validateCustomEnvForm(draft.form, declaredSecrets, lang);
  const disabled = draft.saving || draft.conflict;
  const saveLabel = t(`保存 ${target.target} 的环境变量`, `Save environment variables for ${target.target}`);
  const canSubmit = !busy.value && draft.dirty && canSave(draft) && draft.baseline !== null && validation.ok;

  const update = (rows: CustomEnvRow[]) => {
    const current = draftSignal.value;
    const next = editDraft(current, rows);
    next.dirty = customEnvDirty(rows, current.latest.entries);
    draftSignal.value = next;
    markDirty();
  };

  const addRow = () => {
    if (draft.form.length >= CUSTOM_ENV_LIMIT || disabled) return;
    update([...draftSignal.value.form, {
      key: rowKey(),
      name: '',
      secret: false,
      value: '',
      savedSecret: false,
      savedName: null,
      savedHasValue: false,
    }]);
  };

  const patchRow = (key: string, patch: Partial<CustomEnvRow>) => {
    update(draftSignal.value.form.map(row => row.key === key ? { ...row, ...patch } : row));
  };

  const removeRow = (key: string) => {
    update(draftSignal.value.form.filter(row => row.key !== key));
  };

  const reload = () => {
    draftSignal.value = reloadDraft(customEnvKind, draftSignal.value);
    markDirty();
  };

  const save = async () => {
    const current = draftSignal.value;
    const checked = validateCustomEnvForm(current.form, declaredSecrets, lang);
    if (!current.dirty || !canSave(current) || current.baseline === null || !checked.ok || busy.value) return;
    draftSignal.value = beginSave(current);
    const result = await run(saveLabel, '/api/custom-env', {
      target: target.target,
      expectedVersion: current.baseline,
      entries: checked.entries,
    });
    draftSignal.value = endSave(customEnvKind, draftSignal.value, Boolean(result?.ok));
    markDirty();
  };

  return (
    <Section
      title={t('环境变量', 'Environment Variables')}
      icon="terminal"
      description={t(
        '作用于此接收端及其 Harness 子进程，同名变量会覆盖「全局环境变量」。密钥名也可在这里保存，保存后会同步移除旧密钥文件中的同名副本。区分普通值与敏感值；敏感值仅存于本机私有配置文件（Linux 0600 / Windows 目录权限，非保险库加密），不回显、不进日志。保存后需手动重启接收端。',
        'Applies to this receiver and its Harness child processes; same-name entries override Global Environment. Key names can be saved here too and the old key-file copy is removed. Supports plain and secret values; secrets stay in the local private env file (Linux 0600 / Windows directory ACLs, not vault-encrypted) and are never displayed or logged. Restart the receiver manually to apply.',
      )}
      actions={(
        <Button size="sm" variant="soft" icon="plus" disabled={disabled || draft.form.length >= CUSTOM_ENV_LIMIT} onClick={addRow}>
          {t('添加变量', 'Add Variable')}
        </Button>
      )}
    >
      {info?.invalid && (
        <Notice tone="warn" title={t('自定义环境变量配置文件损坏', 'Corrupted custom environment file')}>
          {t('保存新列表将覆盖无效配置。', 'Saving a new list overwrites the invalid file.')}
        </Notice>
      )}
      {draft.conflict && (
        <Notice tone="warn" title={t('环境变量已在别处更新', 'Environment variables updated elsewhere')}>
          {t('重新载入当前配置后再保存。', 'Reload the saved configuration before saving.')}
          <Button size="sm" onClick={reload}>{t('重新载入', 'Reload')}</Button>
        </Notice>
      )}
      {validation.formError && <Notice tone="warn" title={validation.formError} />}

      {draft.form.length === 0 ? (
        <p class="field-hint">{t('未设置自定义环境变量。', 'No custom environment variables configured.')}</p>
      ) : (
        <div class="custom-env-list">
          <EnvRows rows={draft.form} disabled={disabled} validation={validation} declaredSecrets={declaredSecrets}
            onPatch={patchRow} onRemove={removeRow} />
        </div>
      )}

      {(draft.dirty || draft.form.length > 0) && (
        <div class="row-actions custom-env-footer">
          <Button variant="primary" disabled={!canSubmit} busy={draft.saving || busy.value === saveLabel} onClick={save}>
            {t('保存', 'Save')}
          </Button>
          {draft.dirty && (
            <Button variant="ghost" disabled={draft.saving} onClick={reload}>
              {t('放弃修改', 'Discard')}
            </Button>
          )}
          <span class="custom-env-count mono">{draft.form.length}/{CUSTOM_ENV_LIMIT}</span>
        </div>
      )}
    </Section>
  );
}

export function Access({ integration, target }: { integration: Integration; target: Target }) {
  const names = Object.keys(target.secrets).sort();
  const followsDirectory = supportsNativeConfigDirectory(integration) && target.nativeFollow?.follow;
  useEffect(() => {
    const focus = accessFocus.value;
    if (!focus) return;
    const node = document.querySelector(`[data-access-focus="${focus.replace(/"/g, '\\"')}"]`);
    if (node instanceof HTMLElement) {
      node.scrollIntoView({ block: 'center' });
      const field = node.matches('input,select,textarea,button') ? node
        : node.querySelector('input:not([type="hidden"]),select,textarea')
          ?? node.querySelector('.row-actions .btn-primary')
          ?? node.querySelector('.row-actions .btn')
          ?? node.querySelector('button');
      if (field instanceof HTMLElement) field.focus({ preventScroll: true });
    }
    accessFocus.value = null;
  }, [accessFocus.value, target.target]);
  return (
    // Keyed per target so half-typed secrets never carry over to another instance's form.
    <div class="tab-body" key={target.target}>
      <RestartNotice target={target} />
      {!target.proxyReady && <Notice tone="warn" title={t('服务定义是旧版', 'Legacy service definition')}>{t('它还不读取代理设置；保存一次代理会顺带重写服务定义。', 'This service definition ignores proxy settings; saving any proxy updates the definition.')}</Notice>}
      {integration.native?.includes('follow') && <div data-access-focus="follow"><NativeFollow integration={integration} target={target} /></div>}
      <GlobalEnv target={target} />
      <div class="access-grid">
        <div class="access-stack">
          {integration.login.length > 0 && !followsDirectory && <div data-access-focus="login"><Login integration={integration} target={target} /></div>}
          {names.length > 0 && (
            <Section title={t('密钥', 'Keys')} icon="key" description={t('保存到本机（0600），不显示、不回传 Hub；与「环境变量」中的同名敏感项是同一份值。保存后需手动重启接收端。', 'Stored locally (0600), never displayed or sent to Hub; the same value as a same-name secret under Environment Variables. Restart the receiver manually to apply.')}>
              <div class="secret-list">{names.map(name => <SecretRow target={target} name={name} saved={target.secrets[name]} />)}</div>
            </Section>
          )}
          <div data-access-focus="proxy"><Proxy target={target} /></div>
          <Token target={target} />
        </div>
        <CustomEnv integration={integration} target={target} />
      </div>
      {(target.configDir || target.dataDir) && (
        <Section title={t('实例目录', 'Instance Directories')} icon="folder"
          description={t('专用配置和数据目录；排查配置、密钥或登录状态时按这里的实际路径查看。', 'Dedicated configuration and data locations; use these actual paths when checking settings, keys, or sign-in state.')}>
          {target.configDir && <div class="kv-line"><span>{t('配置目录', 'Config directory')}</span><code class="mono">{target.configDir}</code></div>}
          {target.dataDir && <div class="kv-line"><span>{t('数据目录', 'Data directory')}</span><code class="mono">{target.dataDir}</code></div>}
          {target.workspace && <div class="kv-line"><span>{t('工作区', 'Workspace')}</span><code class="mono">{target.workspace}</code></div>}
        </Section>
      )}
    </div>
  );
}
