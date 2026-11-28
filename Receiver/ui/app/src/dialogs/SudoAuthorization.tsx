import { useEffect, useRef, useState } from 'preact/hooks';
import { api } from '../api.ts';
import { Button, Field, Modal } from '../components/ui.tsx';
import { t } from '../i18n.ts';
import { busy } from '../store.ts';
import type { Result } from '../types.ts';

interface Prompt { id: string; target: string; action: string }

function PasswordDialog({ prompt, onAnswered }: { prompt: Prompt; onAnswered: () => void }) {
  const input = useRef<HTMLInputElement>(null);
  const [sending, setSending] = useState(false);
  const [error, setError] = useState('');
  const answer = async (cancel = false) => {
    if (sending || !input.current) return;
    const password = input.current.value;
    if (!cancel && !password) { input.current.focus(); return; }
    input.current.value = '';
    setSending(true);
    try {
      const result = await api<Result>('/api/sudo-prompt', cancel ? { id: prompt.id, cancel: true } : { id: prompt.id, password });
      if (result.ok) onAnswered();
      else setError(result.output || t('授权请求已结束。', 'Authorization request has ended.'));
    } catch {
      setError(t('未收到管理页回执，请查看当前授权状态。', 'Did not receive confirmation from console; check current authorization state.'));
    } finally { setSending(false); }
  };
  return (
    <Modal title={t('需要 Linux 管理员授权', 'Linux Administrator Authorization Required')} labelledBy="sudo-title" icon="key" size="sm" onClose={() => void answer(true)}
      footer={<>
        <Button onClick={() => void answer(true)} disabled={sending}>{t('取消授权', 'Cancel')}</Button>
        <Button variant="primary" type="submit" form="sudo-auth" busy={sending}>{t('授权并继续', 'Authorize & Continue')}</Button>
      </>}>
      <form id="sudo-auth" onSubmit={event => { event.preventDefault(); void answer(); }}>
        <p>{t(
          <>接收端 <code>{prompt.target}</code> 正在执行 <code>{prompt.action}</code>。请输入运行管理页的 Linux 账号密码，交给本机 sudo 验证。</>,
          <>Receiver <code>{prompt.target}</code> is running <code>{prompt.action}</code>. Enter the Linux password for the user running this console for local sudo verification.</>,
        )}</p>
        <Field label={t('Linux 登录密码', 'Linux login password')} error={error}>
          <input class="input" ref={input} type="password" autoComplete="off" data-autofocus required />
        </Field>
      </form>
    </Modal>
  );
}

export function SudoAuthorization() {
  const [prompt, setPrompt] = useState<Prompt | null>(null);
  useEffect(() => {
    let active = true;
    let timer: ReturnType<typeof setTimeout>;
    const poll = async () => {
      try {
        const result = await api<{ prompt?: Prompt | null }>('/api/sudo-prompt', undefined, 4000);
        if (active) setPrompt(result.prompt ?? null);
      } catch { /* The next poll reconciles an unanswered prompt. */ }
      if (active) timer = setTimeout(poll, busy.peek() ? 500 : 2000);
    };
    void poll();
    return () => { active = false; clearTimeout(timer); };
  }, []);
  return prompt && <PasswordDialog key={prompt.id} prompt={prompt}
    onAnswered={() => setPrompt(current => current?.id === prompt.id ? null : current)} />;
}
