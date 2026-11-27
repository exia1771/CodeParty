import { useState } from 'preact/hooks';
import { Icon } from '../components/icons.tsx';
import { Button, Kbd, Modal } from '../components/ui.tsx';
import { activity, confirmRequest, dialog, run, state } from '../store.ts';
import { AddReceiver } from './AddReceiver.tsx';
import { Palette } from './Palette.tsx';
import { receiverCredentialPattern } from '../../../../common/receiver-credential.mjs';

function Confirm() {
  const request = confirmRequest.value;
  const [option, setOption] = useState(false);
  if (!request) return null;
  const close = (ok: boolean) => {
    confirmRequest.value = null;
    request.resolve({ ok, option: ok && option });
    setOption(false);
  };
  return (
    <Modal title={request.title} icon={request.danger ? 'alert' : 'info'} size="sm" danger={request.danger} onClose={() => close(false)}
      footer={<>
        <Button variant="ghost" onClick={() => close(false)} data-autofocus>取消</Button>
        <Button variant={request.danger ? 'danger-solid' : 'primary'} onClick={() => close(true)}>{request.confirm}</Button>
      </>}>
      <div class="confirm-body">{request.body}</div>
      {request.option && (
        <label class="check-option">
          <input type="checkbox" checked={option} onChange={event => setOption((event.currentTarget as HTMLInputElement).checked)} />
          <span><strong>{request.option.label}</strong>{request.option.hint && <span>{request.option.hint}</span>}</span>
        </label>
      )}
    </Modal>
  );
}

function Credential() {
  const [value, setValue] = useState('');
  const saved = state.value?.credentialSaved;
  const valid = receiverCredentialPattern.test(value.trim());
  const save = async () => {
    if (!valid) return;
    const result = await run('保存接收端凭证', '/api/credential', { credential: value.trim() });
    if (result?.ok) { setValue(''); dialog.value = null; }
  };
  return (
    <Modal title="接收端凭证" icon="key" size="sm" onClose={() => { dialog.value = null; }}
      footer={<>
        <Button variant="ghost" onClick={() => { dialog.value = null; }}>取消</Button>
        <Button variant="primary" disabled={!valid} onClick={save}>{saved ? '更换凭证' : '保存凭证'}</Button>
      </>}>
      <p class="muted">在 Hub 生成接收端凭证后粘贴到这里。本机所有接收端共用；保存后会自动重启正在用它报到的接收端。</p>
      <div class={`cred-state ${saved ? 'is-saved' : ''}`}><Icon name={saved ? 'check' : 'info'} size={16} />{saved ? '已保存一份凭证。粘贴新的会替换它。' : '还没有保存凭证。'}</div>
      <label class="field">
        <span class="field-label">凭证</span>
        <input class="input mono" type="password" autocomplete="off" spellcheck={false} value={value} placeholder="hhr_…" data-autofocus
          onInput={event => setValue((event.currentTarget as HTMLInputElement).value)} onKeyDown={event => { if (event.key === 'Enter') save(); }} />
        {value.trim() && !valid
          ? <span class="field-error">请从 Hub 的「发现好友 → 接收端凭证」重新复制完整凭证。</span>
          : <span class="field-hint">只经标准输入交给 service.sh，不显示、不回传。</span>}
      </label>
    </Modal>
  );
}

function Activity() {
  return (
    <Modal title="最近的操作" icon="activity" size="lg" onClose={() => { dialog.value = null; }}>
      {activity.value.length === 0 ? <p class="muted">这次打开页面后还没有操作。</p> : (
        <ul class="activity">
          {activity.value.map(item => (
            <li class={item.ok ? 'is-ok' : 'is-bad'}>
              <header><Icon name={item.ok ? 'check' : 'alert'} size={16} /><strong>{item.title}</strong><time>{new Date(item.at).toLocaleTimeString()}</time></header>
              <pre class="console">{item.output}</pre>
            </li>
          ))}
        </ul>
      )}
    </Modal>
  );
}

const SHORTCUTS: [string, string][] = [
  ['Ctrl K', '命令与跳转'],
  ['J / K', '下一个 / 上一个实例'],
  ['1 – 5', '切换实例页面'],
  ['N', '添加接收端'],
  ['R', '刷新状态'],
  ['Ctrl S', '保存当前编辑'],
  ['/', '筛选日志（日志页）'],
  ['A', '最近的操作'],
  ['?', '这份快捷键表'],
];

function Help() {
  return (
    <Modal title="快捷键" icon="keyboard" size="sm" onClose={() => { dialog.value = null; }}>
      <dl class="shortcuts">
        {SHORTCUTS.map(([keys, label]) => <><dt>{keys.split(' / ').map((key, index) => <>{index > 0 && ' / '}<Kbd>{key}</Kbd></>)}</dt><dd>{label}</dd></>)}
      </dl>
      <p class="field-hint">在输入框里时，单键快捷键不生效。</p>
    </Modal>
  );
}

export function Dialogs() {
  return (
    <>
      {dialog.value === 'add' && <AddReceiver />}
      {dialog.value === 'credential' && <Credential />}
      {dialog.value === 'palette' && <Palette />}
      {dialog.value === 'activity' && <Activity />}
      {dialog.value === 'help' && <Help />}
      <Confirm />
    </>
  );
}
