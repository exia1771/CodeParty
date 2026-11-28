// Pure validation and display helpers for hub.browse_roots (Node-testable with erasable syntax).
import type { BrowseRootEntry, BrowseRootsState } from '../types.ts';
import { langMsg, type Lang } from './i18n.ts';

export const BROWSE_ROOTS_LIMIT = 16;
export const BROWSE_ROOT_PATH_MAX = 500;

export interface BrowseRootRow { key: string; value: string }

export function isAbsoluteDirectoryPath(value: string): boolean {
  const trimmed = value.trim();
  if (!trimmed) return false;
  if (trimmed.startsWith('/')) return true;
  if (/^[a-zA-Z]:[\\/]/.test(trimmed)) return true;
  if (trimmed.startsWith('\\\\') && !trimmed.startsWith('\\\\?\\') && !trimmed.startsWith('\\\\.\\')) return true;
  return false;
}

export function validateBrowseRootPath(value: string, lang: Lang = 'zh-CN'): string | null {
  const trimmed = value.trim();
  if (!trimmed) return langMsg('请填写目录绝对路径，或移除空行。', 'Enter an absolute directory path or remove the empty row.', lang);
  if (trimmed.length > BROWSE_ROOT_PATH_MAX) return langMsg(`路径不能超过 ${BROWSE_ROOT_PATH_MAX} 个字符。`, `Path must not exceed ${BROWSE_ROOT_PATH_MAX} characters.`, lang);
  if (/[\u0000-\u001f\u007f]/u.test(trimmed)) return langMsg('路径不能包含控制字符或换行。', 'Path cannot contain control characters or line breaks.', lang);
  if (trimmed.startsWith('\\\\?\\') || trimmed.startsWith('\\\\.\\')) return langMsg('不支持 Windows 设备路径。', 'Windows device paths are not supported.', lang);
  if (trimmed.split(/[\\/]/).some(part => part.replace(/[ .]+$/, '').toLowerCase() === '.harness')) {
    return langMsg('目录路径不能包含 .harness。', 'Directory path cannot include .harness.', lang);
  }
  if (!isAbsoluteDirectoryPath(trimmed)) return langMsg('请填写绝对目录路径（例如 /home/work 或 D:\\Projects）。', 'Enter an absolute directory path (e.g. /home/work or D:\\Projects).', lang);
  return null;
}

export function validateBrowseRootsForm(rows: BrowseRootRow[], lang: Lang = 'zh-CN'): {
  ok: boolean;
  roots: string[];
  rowErrors: Record<string, string>;
  formError: string | null;
} {
  const rowErrors: Record<string, string> = {};
  const roots: string[] = [];
  if (rows.length > BROWSE_ROOTS_LIMIT) {
    return { ok: false, roots: [], rowErrors, formError: langMsg(`最多配置 ${BROWSE_ROOTS_LIMIT} 个目录。`, `At most ${BROWSE_ROOTS_LIMIT} directories can be configured.`, lang) };
  }
  for (const row of rows) {
    const error = validateBrowseRootPath(row.value, lang);
    if (error) rowErrors[row.key] = error;
    else roots.push(row.value.trim());
  }
  const ok = Object.keys(rowErrors).length === 0;
  return { ok, roots: ok ? roots : [], rowErrors, formError: null };
}

export function browseRootsEqual(left: readonly string[], right: readonly string[]): boolean {
  if (left.length !== right.length) return false;
  for (let i = 0; i < left.length; i++) if (left[i] !== right[i]) return false;
  return true;
}

export function browseRootsPendingRestart(info: BrowseRootsState | null | undefined, running: boolean): boolean {
  if (!info || !running || !info.live?.isCurrent || !Array.isArray(info.effective)) return false;
  return !browseRootsEqual(info.live.browseRoots, info.effective);
}

export function browseRootsPublishedTitle(info: BrowseRootsState, running: boolean, lang: Lang = 'zh-CN'): string {
  if (info.live) {
    return running && info.live.isCurrent
      ? langMsg('实际对外发布的根（当前运行中）', 'Published roots (currently running)', lang)
      : langMsg('上次对外发布的根（来自已停止或更早的接收端实例）', 'Previously published roots (from a stopped or older instance)', lang);
  }
  return langMsg('预计对外发布的根（启动后生效）', 'Expected published roots (effective after start)', lang);
}

export function browseRootSourceLabel(source: BrowseRootEntry['source'], lang: Lang = 'zh-CN'): string {
  switch (source) {
    case 'default_workspace': return langMsg('默认工作区', 'Default workspace', lang);
    case 'config': return langMsg('配置文件', 'Config file', lang);
    case 'attachment_read_roots': return langMsg('附件根目录', 'Attachment roots', lang);
    case 'env': return langMsg('环境变量', 'Environment', lang);
    default: return source;
  }
}

export function browseRootDropReason(reason: string | null, lang: Lang = 'zh-CN'): string {
  switch (reason) {
    case 'not_found': return langMsg('目录不存在', 'Directory does not exist', lang);
    case 'not_directory': return langMsg('路径不是目录', 'Path is not a directory', lang);
    case 'symlink_unsupported': return langMsg('不支持符号链接', 'Symlinks are not supported', lang);
    case 'permission_denied': return langMsg('无权读取或遍历', 'Permission denied', lang);
    case 'unsupported_path_kind': return langMsg('当前系统不支持此路径格式', 'Path style unsupported on this system', lang);
    case 'private_directory': return langMsg('路径包含 .harness', 'Path contains .harness', lang);
    case 'duplicate': return langMsg('与已有根目录重复', 'Duplicate of existing root', lang);
    case 'limit_exceeded': return langMsg(`超出 ${BROWSE_ROOTS_LIMIT} 个上限`, `Exceeds limit of ${BROWSE_ROOTS_LIMIT}`, lang);
    case 'invalid_path': return langMsg('路径格式无效', 'Invalid path', lang);
    default: return langMsg('目录暂不可用', 'Directory unavailable', lang);
  }
}
