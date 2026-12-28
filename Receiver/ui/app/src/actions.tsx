// Instance operations shared by the header, the overview and the command palette.
import { t } from './i18n.ts';
import { ask, busy, run, state } from './store.ts';
import type { Target } from './types.ts';

export const isRunning = (target: Target) => target.active === 'active' || target.active === 'activating';
export const isExternalManaged = (target: Target) => Boolean(target.externalManaged);

export const startLabel = (target: Target) => t(`启动 ${target.target}`, `Start ${target.target}`);
export const stopLabel = (target: Target) => t(`停止 ${target.target}`, `Stop ${target.target}`);
export const restartLabel = (target: Target) => t(`重启 ${target.target}`, `Restart ${target.target}`);

async function serviceAction(target: Target, action: 'start' | 'stop' | 'restart') {
  if (busy.value || isExternalManaged(target)) return;
  const label = { start: startLabel, stop: stopLabel, restart: restartLabel }[action](target);
  const answer = await ask({
    title: label,
    body: action === 'start'
      ? t('启动此实例并连接 Hub。', 'Start this instance and connect to Hub.')
      : t('此实例将断开连接，进行中的任务可能中断。', 'This instance will disconnect. Running tasks may be interrupted.'),
    confirm: { start: t('启动', 'Start'), stop: t('停止', 'Stop'), restart: t('重启', 'Restart') }[action],
    danger: action === 'stop',
  });
  if (answer.ok) return run(label, '/api/action', { target: target.target, action });
}

export const start = (target: Target) => serviceAction(target, 'start');
export const stop = (target: Target) => serviceAction(target, 'stop');
export const restart = (target: Target) => serviceAction(target, 'restart');

export async function switchToDiscovery(target: Target) {
  const answer = await ask({
    title: t('改用发现好友', 'Switch to Friend Discovery'),
    body: t(
      <p>删除 <code>{target.target}</code> 保存的接入 Token，改用接收端凭证报到。之后要在 Hub 的「发现好友」里重新把它加为好友。</p>,
      <p>Remove the saved access token for <code>{target.target}</code> and register using the receiver credential instead. Pair it again from Discover Friends on Hub.</p>,
    ),
    confirm: t('删除 Token 并改用发现好友', 'Remove Token & Switch'),
    danger: true,
  });
  if (answer.ok) await run(t(`${target.target} 改用发现好友`, `Switch ${target.target} to Discovery`), '/api/action', { target: target.target, action: 'discover' });
}

export async function logout(target: Target) {
  const answer = await ask({
    title: t('退出 Harness 登录', 'Sign Out of Harness'),
    body: t(
      <p>清除 <code>{target.target}</code> 的 Harness 登录。保存后需手动重启接收端才生效；重启前运行中的服务可能仍使用旧会话。</p>,
      <p>Sign out of the Harness account for <code>{target.target}</code>. It will stay at sign-in required until you sign in again.</p>,
    ),
    confirm: t('退出登录', 'Sign Out'),
    danger: true,
  });
  if (answer.ok) await run(t(`${target.target} 退出登录`, `Sign out ${target.target}`), '/api/action', { target: target.target, action: 'logout' });
}

export async function uninstall(target: Target) {
  if (busy.value || isExternalManaged(target)) return;
  const purgeData = state.value?.manager === 'node';
  const answer = await ask({
    title: t(`卸载 ${target.target}`, `Uninstall ${target.target}`),
    body: t(
      <p>停止并移除此实例，默认保留配置和数据。</p>,
      <p>Stop and remove this instance. Configuration and data are kept by default.</p>,
    ),
    confirm: t('停止并卸载', 'Stop & Uninstall'),
    danger: true,
    option: {
      label: purgeData
        ? t('同时永久删除配置、凭据和实例数据', 'Permanently delete configuration, credentials and instance data')
        : t('同时删除配置、接入 Token 和 Key', 'Also delete configuration, access token and keys'),
      hint: purgeData ? t('包括本地会话和费用记录。', 'Includes local sessions and usage records.') : undefined,
    },
  });
  if (answer.ok) await run(t(`卸载 ${target.target}`, `Uninstall ${target.target}`), '/api/action', { target: target.target, action: answer.option ? 'purge' : 'uninstall' });
}
