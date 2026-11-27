import { signal } from '@preact/signals';
import { useState } from 'preact/hooks';
import { api, post } from '../api.ts';
import { logout, switchToDiscovery } from '../actions.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, copyText, Field, Notice, Section, Segmented } from '../components/ui.tsx';
import { busy, notify, refresh, run, state } from '../store.ts';
import type { Integration, Target } from '../types.ts';
import { NativeFollow, supportsNativeConfigDirectory } from './NativeFollow.tsx';

export const secretLabel = (name: string) => name === 'DEEPSEEK_API_KEY' ? 'DeepSeek API Key' : name;

const LOGIN_METHOD: Record<string, { label: string; hint: string }> = {
  device: { label: '设备码', hint: '在浏览器打开登录页、输入一次性验证码；WSL 里也能用（推荐）' },
  browser: { label: '浏览器', hint: '打开官方登录页，登录后回调到本机端口' },
  api_key: { label: 'API Key', hint: '交给 Harness 自己保存，不经过 Hub' },
  google: { label: 'Google 账号', hint: '打开官方登录页登录 Google 账号，再把页面给出的授权码或跳转网址粘贴到这里' },
  claudeai: { label: 'Claude 订阅', hint: '打开官方登录页登录 Claude 账号，再把页面给出的授权码粘贴到这里' },
  console: { label: 'Anthropic Console', hint: '用 Console 账号（按 API 计费）登录，再把页面给出的授权码粘贴到这里' },
};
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
      notify(Boolean(progress?.ok), `${target} 登录`, progress?.ok ? '登录完成，服务已重启。' : '登录没有完成，详情见登录面板。');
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
  const link = output.split('\n').filter(line => !line.startsWith('使用代理')).join('\n').match(URL_PATTERN)?.[0];
  const wantsCode = Boolean(running && PASTE_PROMPT.test(output) && codeSent !== job?.job);

  const submitCode = async () => {
    if (!job || !authCode.trim()) return notify(false, '授权码', '没有填写授权码。');
    const result = await post('/api/login-code', { job: job.job, code: authCode.trim() }).catch(() => ({ ok: false, output: '页面连不上管理服务。' }));
    if (!result.ok) return notify(false, `${target.target} 登录`, result.output);
    setAuthCode('');
    setCodeSent(job.job);
  };

  const begin = async () => {
    if (method === 'api_key') {
      if (!key.trim()) return notify(false, '登录', '没有填写 API Key。');
      const result = await run(`${target.target} 用 API Key 登录`, '/api/login', { target: target.target, method, key: key.trim() });
      if (result?.ok) setKey('');
      return;
    }
    const result = await post('/api/login', { target: target.target, method }).catch(() => ({ ok: false, output: '页面连不上管理服务。', job: undefined }));
    if (!result.ok || !result.job) return notify(false, `${target.target} 登录`, result.output);
    setJob(target.target, { job: result.job, output: '正在启动登录…', done: false, ok: false });
    pollLogin(target.target, result.job);
  };

  return (
    <Section title="Harness 登录" icon="user"
      description={`${target.target} 的登录进程${target.proxy ? '使用实例代理 ' + target.proxy.url : '未设置代理，将直接连接'}。可在本页「代理」中修改。浏览器授权页面使用浏览器自己的网络设置。`}
      actions={signedIn && !running ? <Button size="sm" variant="ghost" icon="logout" onClick={() => logout(target)}>退出登录</Button> : null}>
      {signedIn && !running ? (
        <div class="signed-in"><Icon name="check" /><span>已登录{target.login?.summary ? `：${target.login.summary}` : ''}。要换账号先退出登录。</span></div>
      ) : (
        <>
          {integration.login.length > 1 && (
            <Segmented label="登录方式" value={method} onChange={setMethod}
              options={integration.login.map(item => ({ value: item, label: LOGIN_METHOD[item]?.label ?? item }))} />
          )}
          <p class="field-hint">{LOGIN_METHOD[method]?.hint}</p>
          {method === 'api_key' && (
            <Field label="API Key">
              <input class="input" type="password" autocomplete="off" spellcheck={false} value={key}
                onInput={event => setKey((event.currentTarget as HTMLInputElement).value)}
                onKeyDown={event => { if (event.key === 'Enter') begin(); }} />
            </Field>
          )}
          <div class="row-actions">
            <Button variant="primary" icon="user" disabled={Boolean(running)} busy={busy.value === `${target.target} 用 API Key 登录`} onClick={begin}>开始登录</Button>
            {running && <Button variant="ghost" onClick={() => post('/api/login-cancel', { job: job.job }).catch(() => null)}>取消登录</Button>}
          </div>
        </>
      )}
      {running && (code || link) && (
        <div class="device-code">
          {code && <div class="device-code-value" aria-label="一次性验证码">{code}</div>}
          <div class="row-actions">
            {link && <a class="btn btn-primary btn-md" href={link} target="_blank" rel="noopener noreferrer"><Icon name="external" size={17} /><span>打开登录页</span></a>}
            {code && <Button icon="copy" onClick={async () => notify(await copyText(code), '复制验证码', code)}>复制验证码</Button>}
          </div>
        </div>
      )}
      {wantsCode && (
        <div class="row-actions">
          <Field label="授权码">
            <input class="input" type="password" autocomplete="off" spellcheck={false} value={authCode}
              aria-label="登录页给出的授权码"
              onInput={event => setAuthCode((event.currentTarget as HTMLInputElement).value)}
              onKeyDown={event => { if (event.key === 'Enter') submitCode(); }} />
          </Field>
          <Button variant="primary" icon="check" onClick={submitCode}>提交授权码</Button>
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
  const save = async () => {
    if (!url.trim()) return notify(false, '设置代理', '没有填写代理地址。');
    const result = await run(`${target.target} 设置代理`, '/api/proxy', { target: target.target, url: url.trim(), noProxy: noProxy.trim() });
    if (result?.ok) setUrl('');
  };
  return (
    <Section title="代理" icon="globe"
      description="代理只给这个实例用（服务和登录都用），不沿用终端里的代理变量；本机地址和 Hub 自动不走代理。保存后重启服务。端口填错是最常见的问题：Hub 上会一直显示“思考中”。"
      actions={target.proxy ? <Button size="sm" variant="ghost" onClick={() => run(`${target.target} 清除代理`, '/api/proxy', { target: target.target, clear: true })}>清除代理</Button> : null}>
      <div class="kv-line"><span>当前</span><strong class="mono">{target.proxy ? target.proxy.url : '没有设置'}</strong></div>
      {target.proxy && <div class="kv-line"><span>不走代理</span><span class="mono">{target.proxy.noProxy || '（默认）'}</span></div>}
      {suggest && suggest.url !== target.proxy?.url && (
        <div class="suggest">
          <Icon name="sparkle" size={16} />
          <span>运行这个页面的终端在用 <code>{suggest.url}</code></span>
          {suggest.fill ? <Button size="sm" onClick={() => setUrl(suggest.fill!)}>填入</Button> : <span class="muted">（带账号，需手动填写）</span>}
        </div>
      )}
      <div class="form-grid">
        <Field label="代理地址" hint="http://主机:端口；也可 https、socks5、socks5h，可带 用户:密码@">
          <input class="input mono" value={url} spellcheck={false} placeholder="http://127.0.0.1:7890"
            onInput={event => setUrl((event.currentTarget as HTMLInputElement).value)} onKeyDown={event => { if (event.key === 'Enter') save(); }} />
        </Field>
        <Field label="额外不走代理（可选）" hint="逗号分隔">
          <input class="input mono" value={noProxy} spellcheck={false} placeholder="example.internal,10.0.0.0/8"
            onInput={event => setNoProxy((event.currentTarget as HTMLInputElement).value)} onKeyDown={event => { if (event.key === 'Enter') save(); }} />
        </Field>
      </div>
      <div class="row-actions"><Button variant="primary" onClick={save} busy={busy.value === `${target.target} 设置代理`}>保存代理并重启</Button></div>
    </Section>
  );
}

function SecretRow({ target, name, saved }: { target: Target; name: string; saved: boolean }) {
  const [value, setValue] = useState('');
  const label = `更换 ${name}`;
  const save = async () => {
    if (!value.trim()) return;
    const result = await run(label, '/api/secret', { target: target.target, name, value: value.trim() });
    if (result?.ok) setValue('');
  };
  return (
    <div class="secret-row">
      <div class="secret-name">
        <span class={`dot ${saved ? 'dot-ok' : 'dot-bad'}`} />
        <div><strong>{secretLabel(name)}</strong><span>{saved ? '已保存' : '未保存'}{(target.extensionSecrets ?? []).includes(name) ? '，扩展引用' : ''}</span></div>
      </div>
      <input class="input" type="password" autocomplete="off" spellcheck={false} value={value} aria-label={`${secretLabel(name)} 新的值`}
        placeholder={saved ? '输入新值以更换' : '输入值'} onInput={event => setValue((event.currentTarget as HTMLInputElement).value)}
        onKeyDown={event => { if (event.key === 'Enter') save(); }} />
      <Button variant={value.trim() ? 'primary' : 'soft'} disabled={!value.trim()} busy={busy.value === label} onClick={save}>保存并重启</Button>
    </div>
  );
}

function Token({ target }: { target: Target }) {
  const [token, setToken] = useState('');
  const credentialSaved = state.value?.credentialSaved;
  const save = async () => {
    if (!token.trim()) return notify(false, '使用接入 Token', '没有填写 Token。');
    const result = await run(`${target.target} 使用接入 Token`, '/api/token', { target: target.target, token: token.trim() });
    if (result?.ok) setToken('');
  };
  return (
    <Section title="接入方式" icon="link"
      description={target.mode === 'token' ? '现在是手动模式：用一位已有好友的接入 Token 连接 Hub。' : '现在用接收端凭证向 Hub 报到（发现好友）。也可以改用一位已有好友的接入 Token。'}
      actions={target.mode === 'token' && credentialSaved ? <Button size="sm" variant="ghost" onClick={() => switchToDiscovery(target)}>改用发现好友</Button> : null}>
      <div class="inline-form labeled">
        <Field label="接入 Token" hint="Hub 好友资料页 → 设置接入凭据 → 生成接入 Token">
          <input class="input" type="password" autocomplete="off" spellcheck={false} value={token}
            onInput={event => setToken((event.currentTarget as HTMLInputElement).value)} onKeyDown={event => { if (event.key === 'Enter') save(); }} />
        </Field>
        <Button variant={token.trim() ? 'primary' : 'soft'} disabled={!token.trim()} onClick={save}>保存并重启</Button>
      </div>
    </Section>
  );
}

export function Access({ integration, target }: { integration: Integration; target: Target }) {
  const names = Object.keys(target.secrets).sort();
  const followsDirectory = supportsNativeConfigDirectory(integration) && target.nativeFollow?.follow;
  return (
    // Keyed per target so half-typed secrets never carry over to another instance's form.
    <div class="tab-body" key={target.target}>
      {!target.proxyReady && <Notice tone="warn" title="服务定义是旧版">它还不读取代理设置；保存一次代理会顺带重写服务定义。</Notice>}
      {integration.native?.includes('follow') && <NativeFollow integration={integration} target={target} />}
      <div class="access-grid">
        {integration.login.length > 0 && !followsDirectory && <Login integration={integration} target={target} />}
        {names.length > 0 && (
          <Section title="密钥" icon="key" description="只经标准输入交给 service.sh，存本机（0600），不显示、不回传 Hub。保存后重启服务。">
            <div class="secret-list">{names.map(name => <SecretRow target={target} name={name} saved={target.secrets[name]} />)}</div>
          </Section>
        )}
        <Proxy target={target} />
        <Token target={target} />
      </div>
    </div>
  );
}
