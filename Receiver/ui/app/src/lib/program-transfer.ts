import type { ProgramDownloadReceipt, ProgramProxyMode, ProgramProxySettings, ProgramTransferProgress } from '../types.ts';
import { langMsg, type Lang } from './i18n.ts';

/** Persist the loopback bypass defaults for a first custom program proxy. */
export const DEFAULT_PROGRAM_NO_PROXY = '127.0.0.1,localhost,::1';

export function formatBytes(bytes: number): string {
  const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB'];
  let value = bytes, unit = 0;
  while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit++; }
  return `${value.toFixed(unit === 0 ? 0 : value < 10 ? 1 : 0)} ${units[unit]}`;
}

function nonnegative(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value) && value >= 0;
}

/** An npm-cache measurement is not the actual number of network bytes or a
 * known total. Never infer percent/speed from elapsed time or from a phase. */
export function transferProgressView(progress: ProgramTransferProgress | null | undefined, lang: Lang = 'zh-CN') {
  const received = nonnegative(progress?.bytes_received) ? progress.bytes_received : null;
  const total = nonnegative(progress?.total_bytes) && progress.total_bytes > 0 && received !== null ? progress.total_bytes : null;
  const speed = nonnegative(progress?.bytes_per_second) ? progress.bytes_per_second : null;
  const cache = progress?.metric === 'npm_cache_bytes';
  const phases: Record<string, string> = {
    staging: langMsg('准备安装包', 'Preparing package', lang),
    installing: langMsg('安装中', 'Installing', lang),
    verifying: langMsg('复核中', 'Verifying', lang),
    downloading: langMsg('下载中', 'Downloading', lang),
    packing: langMsg('获取程序包', 'Fetching package', lang),
    pack: langMsg('获取程序包', 'Fetching package', lang),
  };
  const phase = progress?.phase ? phases[progress.phase] || progress.phase : langMsg('等待进度', 'Waiting for progress', lang);
  const amount = received === null ? '' : (cache ? langMsg('缓存增量 ', 'Cache delta ', lang) : '') + formatBytes(received)
    + (total !== null ? ' / ' + formatBytes(total) : '');
  const rate = speed === null ? langMsg('速度待测', 'Measuring rate', lang) : (cache ? langMsg('估计 ', 'est. ', lang) : '') + formatBytes(speed) + '/s';
  return {
    total, value: total === null || received === null ? undefined : Math.min(total, received),
    rate, text: [phase, amount, rate].filter(Boolean).join(' · '),
  };
}

/** Persisted server snapshots and direct progress observations may overlap. */
export function mergeDownloads(persisted: ProgramDownloadReceipt[], live: ProgramDownloadReceipt[]): ProgramDownloadReceipt[] {
  const byId = new Map<string, ProgramDownloadReceipt>();
  for (const record of [...persisted, ...live]) {
    const previous = byId.get(record.request_id);
    // Never regress a terminal receipt to an earlier downloading snapshot.
    if (previous && previous.state !== 'downloading' && record.state === 'downloading') continue;
    const advances = previous?.state === 'downloading' && record.state !== 'downloading';
    if (previous && !advances && previous.updated_at && record.updated_at
        && Date.parse(previous.updated_at) > Date.parse(record.updated_at)) continue;
    byId.set(record.request_id, record);
  }
  return [...byId.values()].sort((a, b) => Date.parse(b.updated_at ?? '') - Date.parse(a.updated_at ?? ''));
}

/** Newest receipt per provider/source. A later success/downloading clears the current failure. */
export function latestDownloadBySource(records: ProgramDownloadReceipt[]): ProgramDownloadReceipt[] {
  const latest = new Map<string, ProgramDownloadReceipt>();
  const ordered = [...records].sort((a, b) => Date.parse(b.updated_at ?? '') - Date.parse(a.updated_at ?? ''));
  for (const record of ordered) {
    const key = record.integration + '\u0000' + record.source_id;
    if (!latest.has(key)) latest.set(key, record);
  }
  return [...latest.values()];
}

export function proxyRequest(mode: ProgramProxyMode, rawUrl: string, rawNoProxy: string,
  previous: ProgramProxySettings | null): { mode: ProgramProxyMode; url?: string; no_proxy?: string } | null {
  const url = rawUrl.trim();
  const no_proxy = rawNoProxy.trim();
  if (mode !== 'proxy') return { mode };
  if (/[\r\n]/.test(url) || /[\r\n]/.test(no_proxy)) return null;
  if (url) return { mode, url, no_proxy };
  // Empty is only valid when retaining an existing custom proxy; any stored
  // authentication stays on the server rather than being echoed into the form.
  return previous?.mode === 'proxy' && Boolean(previous.url) ? { mode, no_proxy } : null;
}
