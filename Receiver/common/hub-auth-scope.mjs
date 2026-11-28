import { msg } from './locale.mjs';

export function normalizeHubUrl(value) {
  if (typeof value !== 'string' || /[\u0000-\u001f\u007f]/.test(value)) {
    throw new Error(msg('请输入完整的 http:// 或 https:// Hub 地址。', 'Enter an absolute HTTP or HTTPS Hub address.'));
  }
  const url = new URL(value);
  if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash) {
    throw new Error(msg(
      'Hub 地址只能使用 http:// 或 https://，不能包含账号、查询参数或片段。',
      'The Hub address must use HTTP or HTTPS without credentials, a query or a fragment.',
    ));
  }
  return url.origin + url.pathname.replace(/\/+$/, '');
}

export function requireManagedHubScope(value, environment) {
  const expected = environment.HARNESSHUB_MANAGED_HUB_URL;
  if (!expected) return;
  try {
    if (normalizeHubUrl(value) === normalizeHubUrl(expected)) return;
  } catch { /* Invalid configuration. */ }
  throw Object.assign(new Error(msg(
    '已保存的凭据属于另一个 Hub 地址。',
    'The saved credentials belong to a different Hub address.',
  )), { code: 'CONFIG_INVALID' });
}
