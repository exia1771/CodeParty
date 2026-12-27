import { HubInfo, Preferences } from '../components/Sidebar.tsx';
import { useState } from 'preact/hooks';
import { Icon } from '../components/icons.tsx';
import { Button, Kbd, Modal } from '../components/ui.tsx';
import { resolvedLang, t } from '../i18n.ts';
import { intlLocale } from '../lib/i18n.ts';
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
        <Button variant="ghost" onClick={() => close(false)} data-autofocus>{t('取消', 'Cancel')}</Button>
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
    const result = await run(t('保存接收端凭证', 'Save Receiver Credential'), '/api/credential', { credential: value.trim() });
    if (result?.ok) { setValue(''); dialog.value = null; }
  };
  return (
    <Modal title={t('接收端凭证', 'Receiver Credential')} icon="key" size="sm" onClose={() => { dialog.value = null; }}
      footer={<>
        <Button variant="ghost" onClick={() => { dialog.value = null; }}>{t('取消', 'Cancel')}</Button>
        <Button variant="primary" disabled={!valid} onClick={save}>{saved ? t('更换凭证', 'Replace Credential') : t('保存凭证', 'Save Credential')}</Button>
      </>}>
      <p class="muted">{t('在 Hub 生成接收端凭证后粘贴到这里。本机所有接收端共用；保存后需在各实例手动重启，正在用它报到的接收端才会换用新凭证。', 'Paste the receiver credential generated on Hub. Shared across all receivers on this machine; restart each announcing instance manually to apply it.')}</p>
      <div class={`cred-state ${saved ? 'is-saved' : ''}`}><Icon name={saved ? 'check' : 'info'} size={16} />{saved ? t('已保存一份凭证。粘贴新的会替换它。', 'A credential is saved. Pasting a new one replaces it.') : t('还没有保存凭证。', 'No credential saved yet.')}</div>
      <label class="field">
        <span class="field-label">{t('凭证', 'Credential')}</span>
        <input class="input mono" type="password" autocomplete="off" spellcheck={false} value={value} placeholder="hhr_…" data-autofocus
          onInput={event => setValue((event.currentTarget as HTMLInputElement).value)} onKeyDown={event => { if (event.key === 'Enter') save(); }} />
        {value.trim() && !valid
          ? <span class="field-error">{t('请从 Hub 的「发现好友 → 接收端凭证」重新复制完整凭证。', 'Copy the complete credential from Hub Discover Friends → Receiver Credential.')}</span>
          : <span class="field-hint">{t('只经标准输入保存，不显示、不回传。', 'Passed on stdin only; never displayed or sent to Hub.')}</span>}
      </label>
    </Modal>
  );
}

function Activity() {
  const locale = intlLocale(resolvedLang.value);
  return (
    <Modal title={t('最近的操作', 'Recent Activity')} icon="activity" size="lg" onClose={() => { dialog.value = null; }}>
      {activity.value.length === 0 ? <p class="muted">{t('这次打开页面后还没有操作。', 'No operations run since opening this page.')}</p> : (
        <ul class="activity">
          {activity.value.map(item => (
            <li class={item.ok ? 'is-ok' : 'is-bad'}>
              <header><Icon name={item.ok ? 'check' : 'alert'} size={16} /><strong>{item.title}</strong><time>{new Date(item.at).toLocaleTimeString(locale)}</time></header>
              <pre class="console">{item.output}</pre>
            </li>
          ))}
        </ul>
      )}
    </Modal>
  );
}

function Help() {
  const shortcuts: [string, string][] = [
    ['Ctrl K', t('命令与跳转', 'Command Palette')],
    ['J / K', t('下一个 / 上一个实例', 'Next / previous instance')],
    ['1 – 5', t('切换实例页面', 'Switch instance tab')],
    ['N', t('添加接收端', 'Add Receiver')],
    ['R', t('刷新状态', 'Refresh status')],
    ['Ctrl S', t('保存当前编辑', 'Save current edits')],
    ['/', t('筛选日志（日志页）', 'Filter logs (Logs tab)')],
    ['A', t('最近的操作', 'Recent activity')],
    ['?', t('这份快捷键表', 'Keyboard shortcuts')],
  ];
  return (
    <Modal title={t('快捷键', 'Keyboard Shortcuts')} icon="keyboard" size="sm" onClose={() => { dialog.value = null; }}>
      <dl class="shortcuts">
        {shortcuts.map(([keys, label]) => <><dt>{keys.split(' / ').map((key, index) => <>{index > 0 && ' / '}<Kbd>{key}</Kbd></>)}</dt><dd>{label}</dd></>)}
      </dl>
      <p class="field-hint">{t('在输入框里时，单键快捷键不生效。', 'Single-key shortcuts are disabled while typing in an input.')}</p>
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
      {dialog.value === 'hub' && <HubInfo />}
      {dialog.value === 'settings' && <Preferences />}
      <Confirm />
    </>
  );
}
