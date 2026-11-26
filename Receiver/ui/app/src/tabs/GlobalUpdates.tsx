import { signal } from '@preact/signals';
import { useEffect, useRef, useState } from 'preact/hooks';
import { api, Offline } from '../api.ts';
import { isRunning } from '../actions.tsx';
import { Button, IconButton, Modal } from '../components/ui.tsx';
import { Icon } from '../components/icons.tsx';
import { ask, busy as siteBusy, notify, offline, onState, refresh, state } from '../store.ts';
import {
  canRequestMaintenance, canRestoreInstall, checkFailureMessage, didNotSubmitUpdate, installStatus, installWriteBlocked,
  instancesGone, jobInProgress, matchesUpdateJob, serverManagedJob, serviceStopped,
  type InstallCard, type UpdateCheckFailure, type UpdateRequestReceipt,
} from '../lib/maintenance.ts';
import { defaultDownloadSource, downloadGroups, jobsForProgram, programRows, type ProgramRow } from '../lib/program-list.ts';
import { waitForFresh } from '../lib/refresh.ts';
import { mergeDownloads, proxyRequest, transferProgressView } from '../lib/program-transfer.ts';
import type { HarnessUpdateJob, ProgramDownload, ProgramDownloadReceipt, ProgramProxyMode, ProgramProxySettings,
  ProgramTransferProgress, Target } from '../types.ts';

const SOURCE_LABEL: Record<string, string> = {
  'npm-global': 'npm', standalone: '独立版', 'desktop-app': '桌面版', store: '商店版', sdk: 'SDK',
};

const JOB_LABEL: Record<string, string> = {
  requested: '已请求', accepted: '已接受', draining: '等待空闲', staging: '准备中',
  installing: '正在安装', verifying: '正在复核', succeeded: '已完成',
  failed: '失败', blocked: '已阻止', cancelled: '已取消', unknown: '回执待对账',
  restore_failed: '服务恢复失败',
};
const RESTORE_LABEL: Record<string, string> = {
  pending: '等待恢复接收端', restoring: '正在恢复接收端', succeeded: '接收端已恢复',
  failed: '接收端恢复失败', skipped: '未启动接收端',
};

interface MaintenanceResult { state: string; message: string; job?: HarnessUpdateJob | null }
type LogTone = 'info' | 'ok' | 'error';
interface ProgramLogEntry { at: number; message: string; tone: LogTone; url?: string }
type Reporter = (message: string, tone?: LogTone, url?: string) => void;

// A user may switch to an instance while a program operation is in flight. Keep the live
// operation and its log in page-session state, rather than losing both on view unmount.
const checking = signal(false);
const operation = signal<{ key: string; kind: 'update' | 'download'; batch?: boolean } | null>(null);
const logs = signal<Record<string, ProgramLogEntry[]>>({});
const liveDownloads = signal<ProgramDownloadReceipt[]>([]);
const sleep = (ms: number) => new Promise<void>(resolve => setTimeout(resolve, ms));
onState(next => {
  const persisted = next.program_downloads ?? [];
  liveDownloads.value = mergeDownloads(persisted, liveDownloads.value)
    .filter(record => record.state !== 'downloading' || operation.value?.kind === 'download'
      || persisted.some(item => item.request_id === record.request_id))
    .slice(0, 32);
});
function reporter(key: string): Reporter {
  return (message, tone = 'info', url) => {
    logs.value = { ...logs.value, [key]: [...(logs.value[key] ?? []), { at: Date.now(), message, tone, url }].slice(-120) };
  };
}

function waitFor(check: () => boolean | null, timeoutMs: number, intervalMs = 2000): Promise<boolean> {
  return waitForFresh(refresh, check, timeoutMs, intervalMs);
}

function allJobs(): HarnessUpdateJob[] {
  const updates = state.value?.updates;
  const jobs = [...(updates?.jobs?.active ?? []), ...(updates?.jobs?.recent ?? [])];
  for (const target of state.value?.integrations.flatMap(item => item.targets) ?? []) {
    jobs.push(...(target.updates?.jobs ?? []));
  }
  const seen = new Set<string>();
  return jobs.filter(job => !seen.has(job.job_id) && Boolean(seen.add(job.job_id)));
}

function allDownloads() {
  return mergeDownloads(state.value?.program_downloads ?? [], liveDownloads.value);
}

function rememberDownload(record: ProgramDownloadReceipt) {
  liveDownloads.value = mergeDownloads(liveDownloads.value, [record]).slice(0, 32);
}

function downloadsForRow(row: ProgramRow) {
  return allDownloads().filter(record => record.integration === row.provider.integration
    && row.provider.downloads.some(source => source.id === record.source_id));
}

function activeDownloadForRow(row: ProgramRow) {
  return downloadsForRow(row).find(record => record.state === 'downloading') ?? null;
}

function findJob(id: string): HarnessUpdateJob | null {
  return allJobs().find(job => job.job_id === id) ?? null;
}

function findJobByRequestId(requestId: string): HarnessUpdateJob | null {
  return allJobs().find(job => job.request_id === requestId) ?? null;
}

function findTarget(name: string): Target | null {
  return state.value?.integrations.flatMap(item => item.targets).find(item => item.target === name) ?? null;
}

async function lifecycle(target: Target, action: 'start' | 'stop') {
  const result = await api<{ ok: boolean; output?: string }>('/api/action', { target: target.target, action });
  if (!result.ok) throw new Error(result.output || `${action} ${target.target} 失败。`);
}

function jobStateMessage(job: HarnessUpdateJob): string {
  const error = job.error ? `${job.error.code}：${job.error.message || '更新失败。'}` : '';
  const restore = job.restoration;
  const restoration = restore ? RESTORE_LABEL[restore.state] ?? restore.state : '';
  const detail = restore?.message || '';
  const targetErrors = (restore?.targets ?? []).filter(target => target.code || target.state === 'failed')
    .map(target => `${target.target}：${target.code || target.state}`).join('；');
  const recovery = job.recovery && !job.recovery.safe_to_restore
    ? '未确认安装安全，不自动启动接收端。'
    : job.recovery?.installed_version ? '已复核安装版本：' + job.recovery.installed_version : '';
  return [error, recovery, restoration, detail, targetErrors].filter(Boolean).join('；');
}

async function applyInstallUpdate(card: InstallCard, toVersion: string, requestId: string, log: Reporter,
  releaseSiteBusy: () => void): Promise<MaintenanceResult> {
  const { install, targets } = card;
  const primary = targets[0];
  if (!primary || !install.install_id) return { state: 'blocked', message: '找不到这个安装对应的接收端。' };
  if (!canRequestMaintenance(install)) {
    return { state: 'blocked', message: '暂不可更新：候选版本不高于当前安装，或来源只读；没有停止服务。' };
  }

  const originallyRunning = targets.filter(isRunning);
  let phase = '准备';
  let jobStarted = false;
  let markNeedsClear = false;
  let stopAttempted = false;
  let outcome: MaintenanceResult = { state: 'failed', message: '更新没有完成。' };

  const clearMaintenance = async (): Promise<string | null> => {
    try {
      const result = await api<{ ok: boolean; output?: string }>('/api/harness-update-maintenance', {
        target: primary.target, active: false, reason: `ui:${requestId}`,
      });
      return result.ok ? null : result.output || '清除维护状态未确认。';
    } catch (error) {
      return error instanceof Error ? error.message : String(error);
    }
  };
  const restore = async (): Promise<string[]> => {
    const errors: string[] = [];
    // This path is only reached before a job was submitted. Even then, check
    // the exact old install and version before issuing a start command.
    if (!stopAttempted) return errors;
    for (const item of [...originallyRunning].reverse()) {
      try {
        if (!await refresh()) throw new Error('未取得最新状态，没有自动启动。');
        const fresh = findTarget(item.target);
        if (!fresh) throw new Error('无法确认接收端仍存在，没有自动启动。');
        if (fresh.active === 'active') continue;
        if (!serviceStopped(fresh.active, fresh.mainPid) || !canRestoreInstall(fresh.updates, install, install.installed_version))
          throw new Error('未确认原安装、版本与停止状态，没有自动启动。');
        log(`恢复接收端 ${item.target}`);
        await lifecycle(item, 'start');
        const started = await waitFor(() => {
          const fresh = findTarget(item.target);
          return fresh ? fresh.active === 'active' && canRestoreInstall(fresh.updates, install, install.installed_version) : null;
        }, 30_000);
        if (!started) errors.push(`${item.target}：启动后未确认 active`);
        else log(`${item.target} 已恢复`, 'ok');
      } catch (error) {
        errors.push(`${item.target}：${error instanceof Error ? error.message : String(error)}`);
      }
    }
    return errors;
  };

  try {
    phase = '准备更新状态';
    log('准备更新，等待当前工作自然结束。');
    markNeedsClear = true; // A timeout can lose the receipt after the mark was written.
    const marked = await api<{ ok: boolean; output?: string; job_submitted?: boolean }>('/api/harness-update-maintenance', {
      target: primary.target, active: true, reason: `ui:${requestId}`,
    });
    if (!marked.ok) {
      // The server explicitly refused before touching another owner's marker.
      // Otherwise try to clear only our own request marker in the finally path.
      markNeedsClear = marked.job_submitted !== false;
      outcome = { state: 'blocked', message: marked.output ?? '暂不可更新：无法标记维护状态。' };
      return outcome;
    }

    phase = '等待空闲';
    log('等待相关接收端空闲。');
    const idle = await waitFor(() => {
      const fresh = findTarget(primary.target);
      if (!fresh?.updates?.instances) return null;
      return fresh.updates.instances.confirmed_idle === true;
    }, 10 * 60 * 1000);
    if (!idle) {
      outcome = { state: 'blocked', message: '未能确认当前轮次/后台工作结束，没有停止服务。' };
      return outcome;
    }

    phase = '停止服务';
    for (const item of originallyRunning) {
      log(`停止接收端 ${item.target}`);
      stopAttempted = true;
      try {
        await lifecycle(item, 'stop');
      } catch (error) {
        const fresh = await refresh() ? findTarget(item.target) : null;
        if (!fresh || !serviceStopped(fresh.active, fresh.mainPid)) {
          outcome = { state: 'blocked', message: `${item.target} 未确认停止：${error instanceof Error ? error.message : String(error)}` };
          return outcome;
        }
      }
      const stoppedOk = await waitFor(() => {
        const fresh = findTarget(item.target);
        return fresh ? serviceStopped(fresh.active, fresh.mainPid) : null;
      }, 60 * 1000);
      if (!stoppedOk) {
        outcome = { state: 'blocked', message: `${item.target} 没有给出已停止的正向证据，已取消这个安装的更新。` };
        return outcome;
      }
      log(`${item.target} 已停止`);
    }

    phase = '确认实例退出';
    log('确认相关实例已退出。');
    const gone = await waitFor(() => {
      const fresh = findTarget(primary.target);
      const current = fresh?.updates?.instances;
      if (!current) return null;
      if (!instancesGone(current)) return false;
      return targets.every(item => {
        const fresh = findTarget(item.target);
        return fresh ? serviceStopped(fresh.active, fresh.mainPid) : false;
      });
    }, 120 * 1000);
    if (!gone) {
      outcome = { state: 'blocked', message: '实例退出或服务停止没有可确认的正向证据，已取消这个安装的更新。' };
      return outcome;
    }

    phase = '请求更新';
    log(`提交更新任务：${install.installed_version ?? '未知版本'} → ${toVersion}`);
    let requested: UpdateRequestReceipt | null = null;
    let requestError = '';
    // From this point an absent/lost response does not authorize a start or a
    // maintenance clear. Only explicit no-submission evidence can change that.
    jobStarted = true;
    try {
      requested = await api('/api/harness-update-request', {
        target: primary.target,
        toVersion,
        expectedInstalledVersion: install.installed_version,
        requestId,
        execute: true,
        restoreTargets: originallyRunning.map(item => item.target),
      });
    } catch (error) {
      requestError = error instanceof Error ? error.message : String(error);
      log('更新请求结果未确认，正在核对任务回执。');
    }
    if (requested && didNotSubmitUpdate(requested)) {
      jobStarted = false;
      outcome = { state: requested.ok ? 'succeeded' : 'blocked',
        message: requested.ok ? '已经是最新版本。' : requested.output || '更新在创建任务前被拒绝。' };
      return outcome;
    }
    const matchingJob = (job: HarnessUpdateJob | null | undefined): job is HarnessUpdateJob =>
      matchesUpdateJob(job, requestId, install.install_id, toVersion);
    let accepted = matchingJob(requested?.job) ? requested.job : null;
    if (!accepted) {
      // A stale snapshot cannot prove that a timed-out request did or did not create a job.
      const recovered = await refresh() ? findJobByRequestId(requestId) : null;
      if (matchingJob(recovered)) {
        accepted = recovered;
        log('已按 requestId 重新取得更新任务回执。');
      }
    }
    if (!accepted) {
      outcome = { state: 'unknown', message: `更新请求未确认（${requestError || requested?.output || '没有任务回执'}）；未恢复接收端、未清除维护状态。请查看任务记录，不要重复提交。` };
      return outcome;
    }

    const managed = serverManagedJob(accepted, requested?.restore_managed);
    // The backend now owns installation and restoration. Keep the local program
    // write lock, but do not lock every other page while merely observing a job.
    if (managed) releaseSiteBusy();
    phase = '执行更新';
    const jobId = accepted.job_id;
    let latest = accepted;
    let lastJobState = '';
    let lastRestoreState = '';
    const reportJob = (job: HarnessUpdateJob) => {
      if (job.state !== lastJobState) {
        lastJobState = job.state;
        log(`安装任务：${JOB_LABEL[job.state] ?? job.state}`);
      }
      if (job.restoration?.state && job.restoration.state !== lastRestoreState) {
        lastRestoreState = job.restoration.state;
        log(RESTORE_LABEL[job.restoration.state] ?? job.restoration.state,
          job.restoration.state === 'failed' ? 'error' : job.restoration.state === 'succeeded' ? 'ok' : 'info');
      }
    };
    reportJob(accepted);
    const finished = await waitFor(() => {
      const job = findJob(jobId) ?? findJobByRequestId(requestId);
      if (!matchingJob(job)) return false;
      latest = job;
      reportJob(job);
      if (managed && originallyRunning.length && !job.restoration?.state) return false;
      return !jobInProgress(job);
    }, 10 * 60 * 1000, 1500);

    if (!finished) {
      outcome = { state: 'unknown', message: `页面等待回执超时（${JOB_LABEL[latest.state] ?? latest.state}）；后台任务可能仍在执行，请查看任务日志。`, job: latest };
      return outcome;
    }

    let finalState = latest.state;
    let message = jobStateMessage(latest);
    if (latest.restoration?.state === 'failed'
        || (finalState === 'succeeded' && originallyRunning.length && latest.restoration?.state !== 'succeeded')) {
      finalState = 'restore_failed';
      if (!managed) message = [message, '服务器未确认托管恢复；没有自动启动接收端，请核对安装后处理。'].filter(Boolean).join('；');
    }
    outcome = { state: finalState, message, job: latest };
    return outcome;
  } catch (error) {
    outcome = { state: error instanceof Offline ? 'unknown' : 'failed',
      message: `${phase}阶段${error instanceof Offline ? '回执未确认' : '出错'}：${error instanceof Error ? error.message : String(error)}` };
    return outcome;
  } finally {
    if (!jobStarted) {
      const clearError = markNeedsClear ? await clearMaintenance() : null;
      const errors = clearError ? ['维护状态清除未确认：' + clearError + '；没有自动恢复接收端。'] : await restore();
      if (errors.length) {
        outcome.state = 'restore_failed';
        outcome.message = `${outcome.message}${outcome.message ? ' ' : ''}服务恢复失败：${errors.join('；')}`;
      }
    }
  }
}

function activeProgramWrites() {
  return allJobs().some(jobInProgress)
    || allDownloads().some(record => record.state === 'downloading')
    || Boolean(state.value?.integrations.some(item => item.targets.some(target => installWriteBlocked(target.updates))));
}

function locked() {
  return checking.value || Boolean(operation.value) || Boolean(siteBusy.value) || Boolean(offline.value) || activeProgramWrites();
}

/** Once installation/restoration is server-owned, inspection remains available;
 * no second install/download is allowed until the previous job is confirmed done. */
function checkLocked() {
  return checking.value || Boolean(siteBusy.value);
}

async function checkAll() {
  if (checkLocked()) return;
  checking.value = true;
  try {
    const count = state.value?.integrations.reduce((sum, item) => sum + item.targets.length, 0) ?? 1;
    const result = await api<{ ok: boolean; output?: string; results?: UpdateCheckFailure[] }>('/api/harness-update-check-all', {},
      Math.min(10 * 60 * 1000, 45_000 + count * 45_000));
    if (!result.ok) notify(false, '检查更新', checkFailureMessage(result.results) || result.output || '部分程序未能完成检查。');
    await refresh();
  } catch (error) {
    notify(false, '检查更新', error instanceof Error ? error.message : String(error));
  } finally {
    checking.value = false;
  }
}

interface OperationControl {
  acquireSiteBusy: () => boolean; releaseSiteBusy: () => void;
}

async function withOperation(row: ProgramRow, kind: 'update' | 'download', batch: boolean, work: (control: OperationControl) => Promise<void>) {
  if (locked()) return;
  const label = (kind === 'update' ? '更新 ' : '下载 ') + (batch ? '全部程序' : row.name);
  siteBusy.value = label;
  operation.value = { key: row.key, kind, batch };
  const releaseSiteBusy = () => { if (siteBusy.value === label) siteBusy.value = null; };
  const acquireSiteBusy = () => {
    if (checking.value || offline.value || activeProgramWrites() || (siteBusy.value && siteBusy.value !== label)) return false;
    siteBusy.value = label;
    return true;
  };
  try {
    await work({ acquireSiteBusy, releaseSiteBusy });
  } finally {
    operation.value = null;
    releaseSiteBusy();
    // Do not let a failed status refresh indefinitely retain operation locks.
    void refresh();
  }
}

async function updateRow(row: ProgramRow, control: OperationControl): Promise<MaintenanceResult> {
  const card = row.card;
  if (!card?.install.candidate_version) return { state: 'blocked', message: '没有可确认的候选版本。' };
  const log = reporter(row.key);
  log('开始更新 ' + row.name + '：' + (row.version ?? '未知版本') + ' → ' + card.install.candidate_version);
  try {
    const result = await applyInstallUpdate(card, card.install.candidate_version, crypto.randomUUID(), log, control.releaseSiteBusy);
    const ok = result.state === 'succeeded';
    log((JOB_LABEL[result.state] ?? result.state) + (result.message ? '：' + result.message : '。'), ok ? 'ok' : 'error');
    return result;
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error);
    log('更新未确认：' + message, 'error');
    return { state: 'unknown', message };
  }
}

async function updateOne(row: ProgramRow) {
  if (locked() || row.action !== 'update' || !row.card?.install.candidate_version) return;
  const answer = await ask({
    title: '更新 ' + row.name,
    body: <p>更新到 <code>{row.card.install.candidate_version}</code>。可能短暂停止并恢复相关接收端。</p>,
    confirm: '确认更新',
  });
  if (!answer.ok) return;
  await withOperation(row, 'update', false, async control => {
    const result = await updateRow(row, control);
    const ok = result.state === 'succeeded';
    notify(ok, row.name + (ok ? ' 更新完成' : result.state === 'unknown' ? ' 更新结果待确认' : ' 更新未完成'),
      result.message || (ok ? '已完成。' : '请查看这一行的日志。'));
  });
}

async function updateAll(rows: ProgramRow[]) {
  const updateable = rows.filter(row => row.action === 'update');
  if (locked() || !updateable.length) return;
  const answer = await ask({
    title: '更新 ' + updateable.length + ' 个程序',
    body: <p>逐个更新所有可更新的程序，必要时短暂停止并恢复相关接收端。</p>,
    confirm: '确认全部更新',
  });
  if (!answer.ok) return;
  await withOperation(updateable[0], 'update', true, async control => {
    let completed = 0;
    for (const [index, row] of updateable.entries()) {
      if (index > 0 && !control.acquireSiteBusy()) break;
      operation.value = { key: row.key, kind: 'update', batch: true };
      const result = await updateRow(row, control);
      if (result.state === 'succeeded') completed++;
      if (result.state === 'unknown' || activeProgramWrites()) break;
    }
    notify(completed === updateable.length, '全部更新', completed + '/' + updateable.length + ' 项完成。详情见各行日志。');
  });
}

function sourceDescription(source: ProgramDownload): string {
  if (source.kind === 'npm-package') return (source.package_name ?? source.label) + (source.version ? '@' + source.version : ' · 最新版');
  return source.url ? '官方页面' : source.label;
}

async function downloadProgram(row: ProgramRow, sources: ProgramDownload[]) {
  if (!sources.length) return;
  await withOperation(row, 'download', false, async control => {
    const log = reporter(row.key);
    log('开始获取 ' + sources.length + ' 项程序包。');
    let completed = 0;
    let unconfirmed = false;
    // The server owns the download; status/navigation remain usable while waiting.
    control.releaseSiteBusy();
    for (const source of sources) {
      const label = (source.component_label ?? row.name) + ' · ' + source.label;
      log('获取 ' + label + '（' + sourceDescription(source) + '）');
      const requestId = crypto.randomUUID();
      let observing = true;
      const observe = async (): Promise<ProgramDownloadReceipt | null> => {
        try {
          const result = await api<{ ok: boolean; download?: ProgramDownloadReceipt }>(
            '/api/harness-program-download-progress?requestId=' + encodeURIComponent(requestId), undefined, 8_000);
          const record = result.download;
          if (!result.ok || !record || record.request_id !== requestId
            || record.integration !== row.provider.integration || record.source_id !== source.id) return null;
          rememberDownload(record);
          return record;
        } catch {
          return null; // Missing observation is not proof of a stopped download.
        }
      };
      const poll = async () => {
        while (observing) {
          const record = await observe();
          if (!observing || (record && record.state !== 'downloading')) return;
          await sleep(1500);
        }
      };
      // Start the POST before observing its durable progress record.
      const pending = api<{
        ok: boolean; output?: string; kind?: string; url?: string; file_path?: string; version?: string;
        download?: ProgramDownloadReceipt;
      }>('/api/harness-program-download', {
        integration: row.provider.integration,
        sourceId: source.id,
        requestId,
        execute: true,
      }, 360_000);
      void poll();
      try {
        let result: { ok: boolean; output?: string; kind?: string; url?: string; file_path?: string; version?: string };
        try {
          const response = await pending;
          if (response.download?.request_id === requestId && response.download.integration === row.provider.integration
              && response.download.source_id === source.id) {
            rememberDownload(response.download);
            if (response.download.state === 'downloading') {
              unconfirmed = true;
              log(label + '：后台仍在获取，未收到终态回执。', 'error');
              break;
            }
            result = { ...response.download, ...response };
          } else result = response;
        } catch (error) {
          const record = await observe();
          if (record && record.state !== 'downloading') {
            result = { ...record, ok: record.state === 'succeeded', output: record.error?.message || record.error?.code };
            log('已按请求编号找回下载回执。');
          } else {
            unconfirmed = true;
            log(label + '：下载回执未确认，后台可能仍在获取；' + (error instanceof Error ? error.message : String(error)), 'error');
            break;
          }
        }
        if (!result.ok) throw new Error(result.output || '下载没有完成。');
        if (result.kind === 'official-page' && result.url && result.url === source.url) {
          window.open(result.url, '_blank', 'noopener,noreferrer');
          log(label + '：官方下载入口已就绪。', 'ok', result.url);
        } else if (result.kind === 'npm-package' && result.file_path) {
          log(label + '：已保存到 ' + result.file_path + (result.version ? '（' + result.version + '）' : ''), 'ok');
        } else throw new Error('下载回执缺少已确认的文件位置或官方入口。');
        completed++;
      } catch (error) {
        log(label + '：' + (error instanceof Error ? error.message : String(error)), 'error');
      } finally {
        observing = false;
        // Read the persisted result independently, without keeping the page locked.
        void observe();
      }
    }
    log('已处理 ' + completed + '/' + sources.length + ' 项。', completed === sources.length ? 'ok' : 'error');
    notify(completed === sources.length, row.name + (unconfirmed ? ' 下载回执待确认' : ' 下载'),
      completed + '/' + sources.length + ' 项完成。' + (unconfirmed ? '请等待后台任务或查看日志，不要重复提交。' : '文件位置或官方入口见日志。'));
  });
}

function DownloadDialog({ row, onClose }: { row: ProgramRow; onClose: () => void }) {
  const groups = downloadGroups(row.provider);
  const [selected, setSelected] = useState<Record<string, string>>(() => Object.fromEntries(
    groups.filter(group => !group.optional).map(group => [group.id, defaultDownloadSource(group, row).id]),
  ));
  const sources = groups.flatMap(group => group.sources.filter(source => source.id === selected[group.id]));
  return (
    <Modal title={'下载 ' + row.name} icon="download" size="md" onClose={onClose}
      footer={<>
        <Button variant="ghost" onClick={onClose}>取消</Button>
        <Button variant="primary" disabled={!sources.length || locked()} onClick={() => {
          onClose();
          void downloadProgram(row, sources);
        }}>开始下载</Button>
      </>}>
      <p class="muted">选择需要获取的程序包和依赖。下载不会自动安装或替换现有程序。</p>
      <ul class="program-download-plan" aria-label="下载清单">
        {groups.map(group => {
          const included = Boolean(selected[group.id]);
          const current = group.sources.find(source => source.id === selected[group.id]) ?? defaultDownloadSource(group, row);
          return (
            <li class="program-package" key={group.id}>
              {group.optional ? (
                <input type="checkbox" checked={included} aria-label={'获取 ' + group.label} onChange={event => {
                  const checked = event.currentTarget.checked;
                  setSelected(previous => ({ ...previous, [group.id]: checked ? current.id : '' }));
                }} />
              ) : <Icon name="check" size={17} class="program-package-required" />}
              <div class="program-package-info">
                <strong>{group.label}{group.optional && <small>可选依赖</small>}</strong>
                <span class="mono" title={sourceDescription(current)}>{sourceDescription(current)}</span>
              </div>
              {group.sources.length > 1 ? (
                <select class="input program-package-source" aria-label={group.label + ' 来源'} value={current.id}
                  disabled={!included} onChange={event => {
                    const id = event.currentTarget.value;
                    setSelected(previous => ({ ...previous, [group.id]: id }));
                  }}>
                  {group.sources.map(source => <option value={source.id} key={source.id}>{source.label}</option>)}
                </select>
              ) : <span class="muted program-package-channel">{current.label}</span>}
            </li>
          );
        })}
      </ul>
    </Modal>
  );
}

function ProgramProxyDialog({ onClose }: { onClose: () => void }) {
  const [settings, setSettings] = useState<ProgramProxySettings | null>(null);
  const [mode, setMode] = useState<ProgramProxyMode>('inherit');
  const [url, setUrl] = useState('');
  const [noProxy, setNoProxy] = useState('');
  const [error, setError] = useState('');
  const [saving, setSaving] = useState(false);
  useEffect(() => {
    let current = true;
    void api<ProgramProxySettings & { ok: boolean; output?: string }>('/api/harness-program-proxy', undefined, 15_000)
      .then(result => {
        if (!current) return;
        if (!result.ok || !['inherit', 'direct', 'proxy'].includes(result.mode)) {
          setError(result.output || '无法取得程序代理设置。'); return;
        }
        setSettings(result);
        setMode(result.mode);
        // Authentication is never echoed into the edit field.
        setUrl(result.mode === 'proxy' ? result.editable_url ?? '' : '');
        setNoProxy(result.mode === 'direct' ? '' : result.no_proxy ?? '');
      }).catch(failure => { if (current) setError(failure instanceof Error ? failure.message : String(failure)); });
    return () => { current = false; };
  }, []);
  const request = proxyRequest(mode, url, noProxy, settings);
  const save = async () => {
    if (!request || saving || !settings) return;
    setSaving(true);
    setError('');
    try {
      const result = await api<ProgramProxySettings & { ok: boolean; output?: string }>('/api/harness-program-proxy', request, 15_000);
      if (!result.ok) { setError(result.output || '程序代理设置未确认。'); return; }
      setUrl('');
      notify(true, '程序 Proxy', '已保存，从下一次程序网络操作生效。');
      onClose();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure));
    } finally { setSaving(false); }
  };
  return (
    <Modal title="程序 Proxy" size="sm" onClose={() => { if (!saving) onClose(); }}
      footer={<>
        <Button variant="ghost" disabled={saving} onClick={onClose}>取消</Button>
        <Button variant="primary" busy={saving} disabled={!settings || !request} onClick={() => void save()}>保存</Button>
      </>}>
      <p class="muted">仅用于程序下载、检查和更新；不改变 Harness 的模型代理，也不改变正在进行的网络操作。</p>
      {!settings && !error && <p class="muted">正在读取…</p>}
      {settings && <>
        <label class="field">
          <span class="field-label">代理模式</span>
          <select class="input" value={mode} disabled={saving} onChange={event => setMode(event.currentTarget.value as ProgramProxyMode)}>
            <option value="inherit">沿用环境</option>
            <option value="direct">直连</option>
            <option value="proxy">自定义</option>
          </select>
        </label>
        {settings.url && <p class="field-hint">当前代理：<span class="mono">{settings.url}</span></p>}
        {mode === 'proxy' && <>
          <label class="field">
            <span class="field-label">代理地址</span>
            <input type="text" class="input mono" value={url} disabled={saving} autocomplete="off"
              placeholder={settings.mode === 'proxy' && !settings.editable_url && settings.url ? '留空保留已保存地址' : 'http://host:port'}
              onInput={event => setUrl(event.currentTarget.value)} spellcheck={false} />
            <span class="field-hint">支持 HTTP(S) 和 SOCKS5(H)；认证地址不回填，更换时须重新输入。</span>
          </label>
          <label class="field">
            <span class="field-label">no_proxy（可选）</span>
            <input class="input mono" value={noProxy} disabled={saving} onInput={event => setNoProxy(event.currentTarget.value)}
              placeholder="localhost,127.0.0.1" spellcheck={false} />
          </label>
        </>}
      </>}
      {error && <p class="field-error" role="alert">{error}</p>}
    </Modal>
  );
}

function ProgramProgress({ progress }: { progress?: ProgramTransferProgress | null }) {
  const view = transferProgressView(progress);
  return (
    <div class="program-progress" title={view.text}>
      <progress aria-label={view.text} max={view.total ?? 1} value={view.value} />
      <span class="mono">{view.text}</span>
    </div>
  );
}

function jobEntries(row: ProgramRow): ProgramLogEntry[] {
  return jobsForProgram(row, allJobs()).map(job => ({
    at: Date.parse(job.updated_at),
    tone: job.restoration?.state === 'failed' || ['failed', 'blocked', 'cancelled'].includes(job.state) ? 'error' as const
      : job.state === 'succeeded' && !jobInProgress(job) ? 'ok' as const : 'info' as const,
    message: (job.from_version ?? '未知版本') + ' → ' + job.to_version + '：' + (JOB_LABEL[job.state] ?? job.state)
      + (jobStateMessage(job) ? '，' + jobStateMessage(job) : ''),
  })).sort((left, right) => left.at - right.at);
}

function downloadEntries(row: ProgramRow): ProgramLogEntry[] {
  return downloadsForRow(row).map(record => {
    const source = row.provider.downloads.find(item => item.id === record.source_id);
    const message = '下载 ' + (source?.label ?? record.source_id) + '：'
      + (record.state === 'succeeded' ? '已完成' : record.state === 'failed' ? '失败' : '进行中')
      + (record.file_path ? '，' + record.file_path : '')
      + (record.version ? '（' + record.version + '）' : '')
      + (record.error ? '，' + [record.error.code, record.error.message].filter(Boolean).join('：') : '');
    return { at: Date.parse(record.updated_at ?? ''), message,
      tone: record.state === 'succeeded' ? 'ok' : record.state === 'failed' ? 'error' : 'info',
      url: record.kind === 'official-page' && record.url === source?.url ? record.url : undefined };
  });
}

function progressForRow(row: ProgramRow, download = activeDownloadForRow(row)) {
  if (download || (operation.value?.key === row.key && operation.value.kind === 'download'))
    return { active: true, progress: download?.progress };
  const job = row.activeJob;
  if (job && ['staging', 'installing', 'verifying'].includes(job.state)) return { active: true, progress: job.progress };
  return { active: false };
}

function LogDialog({ row, onClose }: { row: ProgramRow; onClose: () => void }) {
  const recorded = logs.value[row.key] ?? [];
  const entries = [...recorded, ...jobEntries(row), ...downloadEntries(row)].sort((a, b) => a.at - b.at);
  const download = activeDownloadForRow(row);
  const progress = progressForRow(row, download);
  const inProgress = operation.value?.key === row.key || Boolean(row.activeJob) || Boolean(download);
  const view = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (view.current) view.current.scrollTop = view.current.scrollHeight;
  }, [entries.length]);
  return (
    <Modal title={row.name + ' · 日志'} icon="scroll" size="md" onClose={onClose}
      footer={<Button onClick={onClose}>关闭</Button>}>
      {inProgress && <p class="program-log-running"><span class="spinner" aria-hidden="true" />操作中…</p>}
      {progress.active && <ProgramProgress progress={progress.progress} />}
      <div class="program-log" role="log" aria-label="操作日志" aria-live="polite" ref={view}>
        {!entries.length ? <p class="muted">暂无操作记录。</p> : entries.map((entry, index) => (
          <div class={'program-log-line is-' + entry.tone} key={entry.at + ':' + index}>
            <time>{Number.isFinite(entry.at) ? new Date(entry.at).toLocaleTimeString('zh-CN', { hour12: false }) : '—'}</time>
            <span>{entry.message}{entry.url && <> <a href={entry.url} target="_blank" rel="noopener noreferrer">打开官方页面</a></>}</span>
          </div>
        ))}
      </div>
    </Modal>
  );
}

function rowStatus(row: ProgramRow, download = activeDownloadForRow(row)): string | null {
  if (download) return '下载中';
  if (row.activeJob) {
    const job = row.activeJob;
    const restoration = job.restoration?.state;
    const phase = restoration === 'pending' || restoration === 'restoring'
      ? RESTORE_LABEL[restoration] : JOB_LABEL[job.state] ?? job.state;
    return phase + (job.to_version ? ' · ' + (job.from_version ?? '未知版本') + ' → ' + job.to_version : '');
  }
  const install = row.card?.install;
  const failed = row.latestJob && (['failed', 'blocked', 'cancelled'].includes(row.latestJob.state)
    || row.latestJob.restoration?.state === 'failed'
    || (row.latestJob.restore_targets?.length && row.latestJob.restoration?.state === 'skipped'));
  const previousDownload = downloadsForRow(row)[0];
  const failure = failed ? '上次更新未完成' + (row.latestJob?.error?.code ? '：' + row.latestJob.error.code : '')
    : previousDownload?.state === 'failed' ? '上次下载失败' + (previousDownload.error?.code ? '：' + previousDownload.error.code : '') : '';
  if (!install) return [row.path ? '版本未知' : '未配置', failure].filter(Boolean).join(' · ');
  const status = installStatus(install);
  if (['restoring', 'updating', 'maintenance'].includes(status.kind)) return status.text;
  if (status.kind === 'available' || status.kind === 'blocked') {
    return [install.candidate_version ? '→ ' + install.candidate_version : status.text, failure].filter(Boolean).join(' · ');
  }
  if (status.kind === 'latest') return ['已是最新', failure].filter(Boolean).join(' · ');
  if (status.kind === 'unchecked') return ['未检查', failure].filter(Boolean).join(' · ');
  if (status.kind === 'unknown') return [status.text, failure].filter(Boolean).join(' · ');
  return failure || null;
}

export function GlobalUpdates() {
  const [downloadRow, setDownloadRow] = useState<ProgramRow | null>(null);
  const [logRow, setLogRow] = useState<ProgramRow | null>(null);
  const [showProxy, setShowProxy] = useState(false);
  const rows = programRows(state.value?.updates?.programs ?? [], state.value?.integrations ?? [], allJobs());
  const updateable = rows.filter(row => row.action === 'update');
  const disabled = locked();

  return (
    <section class="program-page" aria-label="程序更新">
      <header class="program-toolbar">
        <h1>程序更新</h1>
        <div class="program-toolbar-actions">
          <Button size="sm" onClick={() => setShowProxy(true)}>Proxy</Button>
          <Button icon="restart" size="sm" onClick={() => void checkAll()} busy={checking.value} disabled={checkLocked()}>检查更新</Button>
          <Button icon="download" size="sm" variant="soft" onClick={() => void updateAll(rows)}
            busy={operation.value?.batch === true} disabled={disabled || !updateable.length}>
            全部更新{updateable.length ? '（' + updateable.length + '）' : ''}
          </Button>
        </div>
      </header>
      {!rows.length && <p class="program-empty muted">当前环境没有已接入的程序。</p>}
      <ul class="program-list" aria-label="程序列表">
        {rows.map(row => {
          const install = row.card?.install;
          const download = activeDownloadForRow(row);
          const status = rowStatus(row, download);
          const running = operation.value?.key === row.key || Boolean(row.activeJob) || Boolean(download);
          const progress = progressForRow(row, download);
          const downloading = Boolean(download) || (operation.value?.key === row.key && operation.value.kind === 'download');
          const source = install?.source ? SOURCE_LABEL[install.source] : null;
          return (
            <li class="program-row" key={row.key} data-program={row.provider.integration}>
              <div class="program-identity">
                <div class="program-name-line">
                  <strong>{row.name}</strong>
                  {source && <span class="program-source">{source}</span>}
                  {row.version && <span class="program-version mono">{row.version}</span>}
                  {status && <span class={'program-version-note' + (row.action === 'update' ? ' has-update' : '')}
                    title={[install ? installStatus(install).text : status, row.latestJob ? jobStateMessage(row.latestJob) : ''].filter(Boolean).join('；')}>{status}</span>}
                </div>
                {row.path && <div class="program-path mono" title={row.path}>{row.path}</div>}
                {progress.active && <ProgramProgress progress={progress.progress} />}
              </div>
              <div class="program-row-actions">
                {(row.action || running) && <Button size="sm" variant="soft" class="program-action"
                  icon={row.action === 'download' || downloading ? 'download' : 'restart'}
                  busy={running} disabled={disabled || running}
                  aria-label={(row.action === 'download' || downloading ? '下载 ' : '更新 ') + row.name}
                  onClick={() => row.action === 'update' ? void updateOne(row) : setDownloadRow(row)}>
                  {running ? downloading ? '下载中' : row.activeJob?.restoration?.state === 'restoring' ? '恢复中' : '更新中'
                    : row.action === 'update' ? '更新' : '下载'}
                </Button>}
                <IconButton icon="scroll" size="sm" label={row.name + ' 日志'} onClick={() => setLogRow(row)} />
              </div>
            </li>
          );
        })}
      </ul>
      {downloadRow && <DownloadDialog key={downloadRow.key} row={downloadRow} onClose={() => setDownloadRow(null)} />}
      {logRow && <LogDialog key={logRow.key} row={rows.find(row => row.key === logRow.key) ?? logRow} onClose={() => setLogRow(null)} />}
      {showProxy && <ProgramProxyDialog onClose={() => setShowProxy(false)} />}
    </section>
  );
}
