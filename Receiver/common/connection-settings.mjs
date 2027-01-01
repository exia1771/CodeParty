import { createHash } from 'node:crypto';
import { normalizeHubUrl, requireManagedHubScope } from './hub-auth-scope.mjs';
import { msg } from './locale.mjs';

export function connectionSettings(config, section) {
  const hubUrl = config?.hub?.base_url;
  const runtime = config?.[section];
  if (typeof hubUrl !== 'string' || !runtime || typeof runtime !== 'object') return null;
  const executable = typeof runtime.executable === 'string' ? runtime.executable : null;
  const version = createHash('sha256').update(JSON.stringify([section, hubUrl, executable])).digest('hex');
  return { hubUrl, executable, version };
}

export function accessToken(value) {
  if (typeof value !== 'string' || !/^[A-Za-z0-9._-]{1,512}$/.test(value.trim())) {
    throw new Error(msg('请填写有效的接入 Token。', 'Enter a valid access Token.'));
  }
  return value.trim();
}

export function retainedAccessToken(token, recordedUrl, nextUrl) {
  if (!token) return null;
  requireManagedHubScope(nextUrl, { HARNESSHUB_MANAGED_HUB_URL: recordedUrl });
  return accessToken(token);
}

export function validateConnectionUpdate(config, section, expectedVersion, value, { hasMatchingReceiverCredential = false } = {}) {
  const current = connectionSettings(config, section);
  if (!current || current.version !== expectedVersion) {
    throw new Error(msg('连接设置已有变化，请重新载入后保存。', 'Connection settings have changed; reload before saving.'));
  }
  if (!value || typeof value !== 'object' || typeof value.hubUrl !== 'string' ||
      (typeof value.executable !== 'string' && value.executable !== null)) {
    throw new Error(msg('请填写 Hub 地址和 Harness 程序位置。', 'Enter the Hub address and Harness program path.'));
  }
  const hubUrl = normalizeHubUrl(value.hubUrl.trim());
  let previousHub;
  try { previousHub = normalizeHubUrl(current.hubUrl); } catch { previousHub = current.hubUrl; }
  const changedHub = hubUrl !== previousHub;
  const executable = value.executable?.trim() || null;
  if (!executable && current.executable) {
    throw new Error(msg('请输入 Harness 程序或所在目录的绝对路径。', 'Enter an absolute path to the Harness program or its directory.'));
  }
  if (executable && (executable.length > 4096 || /[\u0000-\u001f\u007f]/.test(executable))) {
    throw new Error(msg('Harness 程序位置无效。', 'Invalid Harness program path.'));
  }
  const tokenRequired = changedHub && !hasMatchingReceiverCredential;
  const token = tokenRequired || value.token ? accessToken(value.token) : null;
  return { hubUrl, executable, token, changedHub };
}
