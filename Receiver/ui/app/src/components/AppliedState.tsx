// One banner for every saved-but-not-yet-live change, shared by Models, Extensions and Access.
import { isExternalManaged, restart, restartLabel } from '../actions.tsx';
import { busy } from '../store.ts';
import { resolvedLang, t } from '../i18n.ts';
import type { Target } from '../types.ts';
import { Button, Notice } from './ui.tsx';

export function restartReasonText(reason: string | null | undefined) {
  switch (reason) {
    case 'env': return t('环境变量已保存。', 'Environment variables were saved.');
    case 'secret': case 'login': return t('凭据或登录状态已更新。', 'Credentials or sign-in state changed.');
    case 'logout': return t('已退出登录。', 'Sign-out was saved.');
    case 'proxy': return t('代理设置已保存。', 'Proxy settings were saved.');
    case 'token': case 'credential': return t('接入凭据已保存。', 'Connection credentials were saved.');
    case 'follow': return t('跟随本机配置已更新。', 'Local follow settings changed.');
    default: return t('配置已保存。', 'Configuration was saved.');
  }
}

export function RestartNotice({ target }: { target: Target }) {
  if (!target.restartRequired) return null;
  return (
    <Notice tone="warn" title={t('有配置等待重启后生效', 'Saved changes are waiting for a restart')}>
      <div class="restart-notice">
        <span>{restartReasonText(target.restartReason)}{resolvedLang.value === 'en' ? ' ' : ''}{t('当前接收端仍在用旧配置；确认后手动重启。', 'The running receiver still uses the previous configuration. Restart it when ready.')}</span>
        <Button size="sm" variant="primary" icon="restart" busy={busy.value === restartLabel(target)} disabled={isExternalManaged(target) || !!busy.value} onClick={() => restart(target)}>
          {t('立即重启', 'Restart Now')}
        </Button>
      </div>
    </Notice>
  );
}
