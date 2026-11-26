// Instance operations shared by the header, the overview and the command palette.
import { ask, run } from './store.ts';
import type { Target } from './types.ts';

export const isRunning = (target: Target) => target.active === 'active' || target.active === 'activating';

export const start = (target: Target) => run(`启动 ${target.target}`, '/api/action', { target: target.target, action: 'start' });
export const stop = (target: Target) => run(`停止 ${target.target}`, '/api/action', { target: target.target, action: 'stop' });
export const restart = (target: Target) => run(`重启 ${target.target}`, '/api/action', { target: target.target, action: 'restart' });

export async function switchToDiscovery(target: Target) {
  const answer = await ask({
    title: '改用发现好友',
    body: <p>删除 <code>{target.target}</code> 保存的接入 Token，改用接收端凭证报到。之后要在 Hub 的「发现好友」里重新把它加为好友。</p>,
    confirm: '删除 Token 并改用发现好友',
    danger: true,
  });
  if (answer.ok) await run(`${target.target} 改用发现好友`, '/api/action', { target: target.target, action: 'discover' });
}

export async function logout(target: Target) {
  const answer = await ask({
    title: '退出 Harness 登录',
    body: <p>退出 <code>{target.target}</code> 的 Harness 账号。之后它会停在“需要登录”，直到重新登录。</p>,
    confirm: '退出登录',
    danger: true,
  });
  if (answer.ok) await run(`${target.target} 退出登录`, '/api/action', { target: target.target, action: 'logout' });
}

export async function uninstall(target: Target) {
  const answer = await ask({
    title: `卸载 ${target.target}`,
    body: <p>停止并移除这个接收端的系统服务。运行数据（会话、费用记录）都会保留。</p>,
    confirm: '停止并卸载',
    danger: true,
    option: { label: '同时删除它的配置、接入 Token 和 Key', hint: '不勾选时保留，以后重新安装可以直接用。' },
  });
  if (answer.ok) await run(`卸载 ${target.target}`, '/api/action', { target: target.target, action: answer.option ? 'purge' : 'uninstall' });
}
