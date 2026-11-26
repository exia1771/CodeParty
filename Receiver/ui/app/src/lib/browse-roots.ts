// Pure validation and display helpers for hub.browse_roots (Node-testable with erasable syntax).
import type { BrowseRootEntry, BrowseRootsState } from '../types.ts';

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

export function validateBrowseRootPath(value: string): string | null {
  const trimmed = value.trim();
  if (!trimmed) return '请填写目录绝对路径，或移除空行。';
  if (trimmed.length > BROWSE_ROOT_PATH_MAX) return `路径不能超过 ${BROWSE_ROOT_PATH_MAX} 个字符。`;
  if (/[\u0000-\u001f\u007f]/u.test(trimmed)) return '路径不能包含控制字符或换行。';
  if (trimmed.startsWith('\\\\?\\') || trimmed.startsWith('\\\\.\\')) return '不支持 Windows 设备路径。';
  if (trimmed.split(/[\\/]/).some(part => part.replace(/[ .]+$/, '').toLowerCase() === '.harness')) {
    return '目录路径不能包含 .harness。';
  }
  if (!isAbsoluteDirectoryPath(trimmed)) return '请填写绝对目录路径（例如 /home/work 或 D:\\Projects）。';
  return null;
}

export function validateBrowseRootsForm(rows: BrowseRootRow[]): {
  ok: boolean;
  roots: string[];
  rowErrors: Record<string, string>;
  formError: string | null;
} {
  const rowErrors: Record<string, string> = {};
  const roots: string[] = [];
  if (rows.length > BROWSE_ROOTS_LIMIT) {
    return { ok: false, roots: [], rowErrors, formError: `最多配置 ${BROWSE_ROOTS_LIMIT} 个目录。` };
  }
  for (const row of rows) {
    const error = validateBrowseRootPath(row.value);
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

export function browseRootsPublishedTitle(info: BrowseRootsState, running: boolean): string {
  if (info.live) {
    return running && info.live.isCurrent
      ? '实际对外发布的根（当前运行中）'
      : '上次对外发布的根（来自已停止或更早的接收端实例）';
  }
  return '预计对外发布的根（启动后生效）';
}

export function browseRootSourceLabel(source: BrowseRootEntry['source']): string {
  switch (source) {
    case 'default_workspace': return '默认工作区';
    case 'config': return '配置文件';
    case 'attachment_read_roots': return '附件根目录';
    case 'env': return '环境变量';
    default: return source;
  }
}

export function browseRootDropReason(reason: string | null): string {
  switch (reason) {
    case 'not_found': return '目录不存在';
    case 'not_directory': return '路径不是目录';
    case 'symlink_unsupported': return '不支持符号链接';
    case 'permission_denied': return '无权读取或遍历';
    case 'unsupported_path_kind': return '当前系统不支持此路径格式';
    case 'private_directory': return '路径包含 .harness';
    case 'duplicate': return '与已有根目录重复';
    case 'limit_exceeded': return `超出 ${BROWSE_ROOTS_LIMIT} 个上限`;
    case 'invalid_path': return '路径格式无效';
    default: return '目录暂不可用';
  }
}
