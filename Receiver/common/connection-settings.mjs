import { createHash } from 'node:crypto';
import { normalizeHubUrl, requireManagedHubScope } from './hub-auth-scope.mjs';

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
    throw new Error('请填写有效的接入 Token。');
  }
  return value.trim();
}

export function retainedAccessToken(token, recordedUrl, nextUrl) {
  if (!token) return null;
  requireManagedHubScope(nextUrl, { HARNESSHUB_MANAGED_HUB_URL: recordedUrl });
  return accessToken(token);
}

export function validateConnectionUpdate(config, section, expectedVersion, value) {
  const current = connectionSettings(config, section);
  if (!current || current.version !== expectedVersion) {
    throw new Error('连接设置已有变化，请重新载入后保存。');
  }
  if (!value || typeof value !== 'object' || typeof value.hubUrl !== 'string' ||
      (typeof value.executable !== 'string' && value.executable !== null)) {
    throw new Error('请填写 Hub 地址和 Harness 程序位置。');
  }
  const hubUrl = normalizeHubUrl(value.hubUrl.trim());
  let previousHub;
  try { previousHub = normalizeHubUrl(current.hubUrl); } catch { previousHub = current.hubUrl; }
  const changedHub = hubUrl !== previousHub;
  const executable = value.executable?.trim() || null;
  if (!executable && current.executable) throw new Error('请输入 Harness 程序或所在目录的绝对路径。');
  if (executable && (executable.length > 4096 || /[\u0000-\u001f\u007f]/.test(executable))) {
    throw new Error('Harness 程序位置无效。');
  }
  const token = changedHub || value.token ? accessToken(value.token) : null;
  return { hubUrl, executable, token, changedHub };
}
