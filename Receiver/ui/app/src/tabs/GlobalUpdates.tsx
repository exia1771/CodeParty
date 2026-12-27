import { signal } from '@preact/signals';
import { useEffect, useRef, useState } from 'preact/hooks';
import { api, Offline } from '../api.ts';
import { isRunning } from '../actions.tsx';
import { Icon } from '../components/icons.tsx';
import { Button, IconButton, Modal } from '../components/ui.tsx';
import { langMsg, resolvedLang, t, type Lang } from '../i18n.ts';
import { intlLocale } from '../lib/i18n.ts';
import { ask, busy as siteBusy, notify, offline, onState, refresh, run, state } from '../store.ts';
import {
  canRequestMaintenance, canRestoreInstall, checkFailureMessage, didNotSubmitUpdate, installStatus, installWriteBlocked,
  instancesGone, jobInProgress, matchesUpdateJob, serverManagedJob, serviceStopped,
  type InstallCard, type UpdateCheckFailure, type UpdateRequestReceipt,
} from '../lib/maintenance.ts';
import { installSource, jobsForProgram, programRows, type ProgramRow } from '../lib/program-list.ts';
import { waitForFresh } from '../lib/refresh.ts';
import { DEFAULT_PROGRAM_NO_PROXY, latestDownloadBySource, mergeDownloads, proxyRequest, transferProgressView } from '../lib/program-transfer.ts';
import type { HarnessUpdateJob, OptionalCapabilities, ProgramDownloadReceipt, ProgramProxyMode, ProgramProxySettings,
  ProgramTransferProgress, Target } from '../types.ts';

function sourceLabel(source: string, lang: Lang): string {
  switch (source) {
    case 'npm-global': return 'npm';
    case 'standalone': return langMsg('独立版', 'Standalone', lang);
    case 'desktop-app': return langMsg('桌面版', 'Desktop', lang);
    case 'store': return langMsg('商店版', 'Store', lang);
    case 'sdk': return 'SDK';
    default: return source;
  }
}

function jobLabel(value: string, lang: Lang): string {
  switch (value) {
    case 'requested': return langMsg('已请求', 'Requested', lang);
    case 'accepted': return langMsg('已接受', 'Accepted', lang);
    case 'draining': return langMsg('等待空闲', 'Waiting for idle', lang);
    case 'staging': return langMsg('准备中', 'Staging', lang);
    case 'installing': return langMsg('正在安装', 'Installing', lang);
    case 'verifying': return langMsg('正在复核', 'Verifying', lang);
    case 'succeeded': return langMsg('已完成', 'Succeeded', lang);
    case 'failed': return langMsg('失败', 'Failed', lang);
    case 'blocked': return langMsg('已阻止', 'Blocked', lang);
    case 'cancelled': return langMsg('已取消', 'Cancelled', lang);
    case 'unknown': return langMsg('回执待对账', 'Pending confirmation', lang);
    case 'restore_failed': return langMsg('服务恢复失败', 'Service restoration failed', lang);
    default: return value;
  }
}

function restoreLabel(value: string, lang: Lang): string {
  switch (value) {
    case 'pending': return langMsg('等待恢复接收端', 'Pending receiver restore', lang);
    case 'restoring': return langMsg('正在恢复接收端', 'Restoring receivers', lang);
    case 'succeeded': return langMsg('接收端已恢复', 'Receivers restored', lang);
    case 'failed': return langMsg('接收端恢复失败', 'Receiver restoration failed', lang);
    case 'skipped': return langMsg('未启动接收端', 'Receivers not restarted', lang);
    default: return value;
  }
}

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

export function updateRows() {
  return programRows(state.value?.updates?.programs ?? [], state.value?.integrations ?? [], allJobs());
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
  const source = row.source ?? installSource(row.provider);
  return allDownloads().filter(record => record.integration === row.provider.integration
    && record.source_id === source?.id
    && (!record.from_version || record.from_version === row.managed?.version));
}

function activeDownloadForRow(row: ProgramRow) {
  const latest = downloadsForRow(row)[0];
  return latest?.state === 'downloading' ? latest : null;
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
  if (!result.ok) throw new Error(result.output || t(`${action} ${target.target} 失败。`, `${action} ${target.target} failed.`));
}

function jobStateMessage(job: HarnessUpdateJob, lang: Lang): string {
  const sep = langMsg('；', '; ', lang);
  const colon = langMsg('：', ': ', lang);
  const error = job.error ? `${job.error.code}${colon}${job.error.message || langMsg('更新失败。', 'Update failed.', lang)}` : '';
  const restore = job.restoration;
  const restoration = restore ? restoreLabel(restore.state, lang) : '';
  const detail = restore?.message || '';
  const targetErrors = (restore?.targets ?? []).filter(target => target.code || target.state === 'failed')
    .map(target => `${target.target}${colon}${target.code || target.state}`).join(sep);
  const recovery = job.recovery && !job.recovery.safe_to_restore
    ? langMsg('未确认安装安全，不自动启动接收端。', 'Installation not confirmed safe; receivers not auto-started.', lang)
    : job.recovery?.installed_version ? langMsg('已复核安装版本：', 'Verified installed version: ', lang) + job.recovery.installed_version : '';
  return [error, recovery, restoration, detail, targetErrors].filter(Boolean).join(sep);
}

async function applyInstallUpdate(card: InstallCard, toVersion: string, requestId: string, log: Reporter,
  releaseSiteBusy: () => void, lang: Lang): Promise<MaintenanceResult> {
  const { install, targets } = card;
  const primary = targets[0];
  if (!primary || !install.install_id) return { state: 'blocked', message: langMsg('找不到这个安装对应的接收端。', 'Cannot find a receiver for this installation.', lang) };
  if (!canRequestMaintenance(install)) {
    return { state: 'blocked', message: langMsg('暂不可更新：候选版本不高于当前安装，或来源只读；没有停止服务。', 'Cannot update right now: candidate is not newer or source is read-only; services left running.', lang) };
  }

  const originallyRunning = targets.filter(isRunning);
  let phase = langMsg('准备', 'Prepare', lang);
  let jobStarted = false;
  let markNeedsClear = false;
  let stopAttempted = false;
  let outcome: MaintenanceResult = { state: 'failed', message: langMsg('更新没有完成。', 'Update did not finish.', lang) };

  const clearMaintenance = async (): Promise<string | null> => {
    try {
      const result = await api<{ ok: boolean; output?: string }>('/api/harness-update-maintenance', {
        target: primary.target, active: false, reason: `ui:${requestId}`,
      });
      return result.ok ? null : result.output || langMsg('清除维护状态未确认。', 'Clearing maintenance state unconfirmed.', lang);
    } catch (error) {
      return error instanceof Error ? error.message : String(error);
    }
  };
  const restore = async (): Promise<string[]> => {
    const errors: string[] = [];
    // This path is only reached before a job was submitted. Even then, check
    // the exact old install and version before issuing a start command.
    if (!stopAttempted) return errors;
    const colon = langMsg('：', ': ', lang);
    for (const item of [...originallyRunning].reverse()) {
      try {
        if (!await refresh()) throw new Error(langMsg('未取得最新状态，没有自动启动。', 'Latest state unavailable; did not auto-start.', lang));
        const fresh = findTarget(item.target);
        if (!fresh) throw new Error(langMsg('无法确认接收端仍存在，没有自动启动。', 'Receiver existence unconfirmed; did not auto-start.', lang));
        if (fresh.active === 'active') continue;
        if (!serviceStopped(fresh.active, fresh.mainPid) || !canRestoreInstall(fresh.updates, install, install.installed_version))
          throw new Error(langMsg('未确认原安装、版本与停止状态，没有自动启动。', 'Original installation, version, or stopped state unconfirmed; did not auto-start.', lang));
        log(langMsg(`恢复接收端 ${item.target}`, `Restoring receiver ${item.target}`, lang));
        await lifecycle(item, 'start');
        const started = await waitFor(() => {
          const fresh = findTarget(item.target);
          return fresh ? fresh.active === 'active' && canRestoreInstall(fresh.updates, install, install.installed_version) : null;
        }, 30_000);
        if (!started) errors.push(`${item.target}${colon}${langMsg('启动后未确认 active', 'not confirmed active after start', lang)}`);
        else log(langMsg(`${item.target} 已恢复`, `${item.target} restored`, lang), 'ok');
      } catch (error) {
        errors.push(`${item.target}${colon}${error instanceof Error ? error.message : String(error)}`);
      }
    }
    return errors;
  };

  try {
    phase = langMsg('准备更新状态', 'Prepare update state', lang);
    log(langMsg('准备更新，等待当前工作自然结束。', 'Preparing update; waiting for active work to finish.', lang));
    markNeedsClear = true; // A timeout can lose the receipt after the mark was written.
    const marked = await api<{ ok: boolean; output?: string; job_submitted?: boolean }>('/api/harness-update-maintenance', {
      target: primary.target, active: true, reason: `ui:${requestId}`,
    });
    if (!marked.ok) {
      // The server explicitly refused before touching another owner's marker.
      // Otherwise try to clear only our own request marker in the finally path.
      markNeedsClear = marked.job_submitted !== false;
      outcome = { state: 'blocked', message: marked.output ?? langMsg('暂不可更新：无法标记维护状态。', 'Cannot update right now: unable to enter maintenance mode.', lang) };
      return outcome;
    }

    phase = langMsg('等待空闲', 'Wait for idle', lang);
    log(langMsg('等待相关接收端空闲。', 'Waiting for related receivers to become idle.', lang));
    const idle = await waitFor(() => {
      const fresh = findTarget(primary.target);
      if (!fresh?.updates?.instances) return null;
      return fresh.updates.instances.confirmed_idle === true;
    }, 10 * 60 * 1000);
    if (!idle) {
      outcome = { state: 'blocked', message: langMsg('未能确认当前轮次/后台工作结束，没有停止服务。', 'Could not confirm active turns/background work ended; services left running.', lang) };
      return outcome;
    }

    phase = langMsg('停止服务', 'Stop services', lang);
    for (const item of originallyRunning) {
      log(langMsg(`停止接收端 ${item.target}`, `Stopping receiver ${item.target}`, lang));
      stopAttempted = true;
      try {
        await lifecycle(item, 'stop');
      } catch (error) {
        const fresh = await refresh() ? findTarget(item.target) : null;
        if (!fresh || !serviceStopped(fresh.active, fresh.mainPid)) {
          outcome = { state: 'blocked', message: langMsg(`${item.target} 未确认停止：`, `${item.target} stop unconfirmed: `, lang) + (error instanceof Error ? error.message : String(error)) };
          return outcome;
        }
      }
      const stoppedOk = await waitFor(() => {
        const fresh = findTarget(item.target);
        return fresh ? serviceStopped(fresh.active, fresh.mainPid) : null;
      }, 60 * 1000);
      if (!stoppedOk) {
        outcome = { state: 'blocked', message: langMsg(`${item.target} 没有给出已停止的正向证据，已取消这个安装的更新。`, `Positive stop evidence missing for ${item.target}; update cancelled for this install.`, lang) };
        return outcome;
      }
      log(langMsg(`${item.target} 已停止`, `${item.target} stopped`, lang));
    }

    phase = langMsg('确认实例退出', 'Verify process exit', lang);
    log(langMsg('确认相关实例已退出。', 'Verifying related instances exited.', lang));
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
      outcome = { state: 'blocked', message: langMsg('实例退出或服务停止没有可确认的正向证据，已取消这个安装的更新。', 'Could not verify process exit and stopped services; update cancelled.', lang) };
      return outcome;
    }

    phase = langMsg('请求更新', 'Submit update', lang);
    log(langMsg('提交更新任务：', 'Submitting update job: ', lang) + `${install.installed_version ?? langMsg('未知版本', 'unknown', lang)} → ${toVersion}`);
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
      log(langMsg('更新请求结果未确认，正在核对任务回执。', 'Update request result unconfirmed; checking job receipt.', lang));
    }
    if (requested && didNotSubmitUpdate(requested)) {
      jobStarted = false;
      outcome = { state: requested.ok ? 'succeeded' : 'blocked',
        message: requested.ok ? langMsg('已经是最新版本。', 'Already up to date.', lang) : requested.output || langMsg('更新在创建任务前被拒绝。', 'Update rejected before creating a job.', lang) };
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
        log(langMsg('已按 requestId 重新取得更新任务回执。', 'Recovered update job receipt via requestId.', lang));
      }
    }
    if (!accepted) {
      outcome = { state: 'unknown', message: langMsg(
        `更新请求未确认（${requestError || requested?.output || '没有任务回执'}）；未恢复接收端、未清除维护状态。请查看任务记录，不要重复提交。`,
        `Update request unconfirmed (${requestError || requested?.output || 'no job receipt'}); receivers not restored and maintenance lock retained. Check job logs before retrying.`,
        lang,
      ) };
      return outcome;
    }

    const managed = serverManagedJob(accepted, requested?.restore_managed);
    // The backend now owns installation and restoration. Keep the local program
    // write lock, but do not lock every other page while merely observing a job.
    if (managed) releaseSiteBusy();
    phase = langMsg('执行更新', 'Execute update', lang);
    const jobId = accepted.job_id;
    let latest = accepted;
    let lastJobState = '';
    let lastRestoreState = '';
    const reportJob = (job: HarnessUpdateJob) => {
      if (job.state !== lastJobState) {
        lastJobState = job.state;
        log(langMsg('安装任务：', 'Install job: ', lang) + jobLabel(job.state, lang));
      }
      if (job.restoration?.state && job.restoration.state !== lastRestoreState) {
        lastRestoreState = job.restoration.state;
        log(restoreLabel(job.restoration.state, lang),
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
      outcome = { state: 'unknown', message: langMsg(
        `页面等待回执超时（${jobLabel(latest.state, lang)}）；后台任务可能仍在执行，请查看任务日志。`,
        `Timed out waiting for completion receipt (${jobLabel(latest.state, lang)}); background task may still be running. Check logs.`,
        lang,
      ), job: latest };
      return outcome;
    }

    let finalState = latest.state;
    let message = jobStateMessage(latest, lang);
    if (latest.restoration?.state === 'failed'
        || (finalState === 'succeeded' && originallyRunning.length && latest.restoration?.state !== 'succeeded')) {
      finalState = 'restore_failed';
      if (!managed) message = [message, langMsg('服务器未确认托管恢复；没有自动启动接收端，请核对安装后处理。', 'Server did not confirm managed restoration; receivers not auto-started. Verify post-install state.', lang)].filter(Boolean).join(langMsg('；', '; ', lang));
    }
    outcome = { state: finalState, message, job: latest };
    return outcome;
  } catch (error) {
    outcome = { state: error instanceof Offline ? 'unknown' : 'failed',
      message: langMsg(
        `${phase}阶段${error instanceof Offline ? '回执未确认' : '出错'}：${error instanceof Error ? error.message : String(error)}`,
        `${phase} ${error instanceof Offline ? 'receipt unconfirmed' : 'failed'}: ${error instanceof Error ? error.message : String(error)}`,
        lang,
      ) };
    return outcome;
  } finally {
    if (!jobStarted) {
      const clearError = markNeedsClear ? await clearMaintenance() : null;
      const errors = clearError ? [langMsg('维护状态清除未确认：' + clearError + '；没有自动恢复接收端。', 'Maintenance clear unconfirmed: ' + clearError + '; receivers not auto-started.', lang)] : await restore();
      if (errors.length) {
        outcome.state = 'restore_failed';
        outcome.message = `${outcome.message}${outcome.message ? ' ' : ''}${langMsg('服务恢复失败：', 'Service restoration failed: ', lang)}${errors.join(langMsg('；', '; ', lang))}`;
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
  const lang = resolvedLang.value;
  checking.value = true;
  try {
    const count = state.value?.integrations.reduce((sum, item) => sum + item.targets.length, 0) ?? 1;
    const result = await api<{ ok: boolean; output?: string; results?: UpdateCheckFailure[] }>('/api/harness-update-check-all', {},
      Math.min(10 * 60 * 1000, 105_000 + count * 45_000));
    if (!result.ok) notify(false, langMsg('检查更新', 'Check for Updates', lang), checkFailureMessage(result.results, lang) || result.output || langMsg('部分程序未能完成检查。', 'Some programs could not be checked.', lang));
    await refresh();
  } catch (error) {
    notify(false, langMsg('检查更新', 'Check for Updates', lang), error instanceof Error ? error.message : String(error));
  } finally {
    checking.value = false;
  }
}

interface OperationControl {
  acquireSiteBusy: () => boolean; releaseSiteBusy: () => void;
}

async function withOperation(row: ProgramRow, kind: 'update' | 'download', batch: boolean, work: (control: OperationControl) => Promise<void>) {
  if (locked()) return;
  const label = (kind === 'update' ? t('更新 ', 'Update ') : t('下载 ', 'Download ')) + (batch ? t('全部程序', 'all programs') : row.name);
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

async function updateRow(row: ProgramRow, control: OperationControl, lang: Lang): Promise<MaintenanceResult> {
  const card = row.card;
  if (row.upgrade) {
    const result = await transferProgram(row, control, lang);
    await refresh();
    return result;
  }
  if (!card?.install.candidate_version) return { state: 'blocked', message: langMsg('没有可确认的候选版本。', 'No confirmed candidate version.', lang) };
  const log = reporter(row.key);
  log(langMsg('开始更新 ', 'Starting update for ', lang) + row.name + langMsg('：', ': ', lang) + (row.version ?? langMsg('未知版本', 'unknown', lang)) + ' → ' + card.install.candidate_version);
  try {
    const result = await applyInstallUpdate(card, card.install.candidate_version, crypto.randomUUID(), log, control.releaseSiteBusy, lang);
    const ok = result.state === 'succeeded';
    log(jobLabel(result.state, lang) + (result.message ? langMsg('：', ': ', lang) + result.message : langMsg('。', '.', lang)), ok ? 'ok' : 'error');
    return result;
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error);
    log(langMsg('更新未确认：', 'Update unconfirmed: ', lang) + message, 'error');
    return { state: 'unknown', message };
  }
}

async function removeProgram(row: ProgramRow) {
  if (locked() || !row.removable || !row.managed) return;
  const { version, path } = row.managed;
  const title = t('删除 ', 'Delete ') + row.name + ' ' + version;
  const answer = await ask({
    title, danger: true, confirm: t('确认删除', 'Confirm Delete'),
    body: <p>{t('将永久删除此版本的安装目录。其他版本和接收端配置会保留。', 'Permanently delete this installation directory. Other versions and receiver settings will be kept.')}
      <br /><code>{path}</code></p>,
  });
  if (answer.ok) await run(title, '/api/harness-program-remove', { integration: row.provider.integration, version, execute: true });
}

function cleanupNotice(lang: Lang) {
  return langMsg('新版启动成功后，将自动删除不再使用的旧版。', 'After a successful restart, the previous version is deleted if unused.', lang);
}

async function updateOne(row: ProgramRow) {
  const toVersion = row.upgrade?.toVersion ?? row.card?.install.candidate_version;
  if (locked() || row.action !== 'update' || !toVersion) return;
  const lang = resolvedLang.value;
  const answer = await ask({
    title: langMsg('更新 ', 'Update ', lang) + row.name,
    body: row.upgrade
      ? <p>{langMsg(`切换到 ${toVersion}，运行中的接收端将在空闲后重启。`, `Switch to ${toVersion}. Running receivers will restart when idle.`, lang)}<br />
        <code>{row.upgrade.targets.map(item => item.target).join(', ')}</code>
        {!row.card?.install.standalone_upgrade && <><br />{cleanupNotice(lang)}</>}</p>
      : lang === 'zh-CN'
        ? <p>更新到 <code>{toVersion}</code>。可能短暂停止并恢复相关接收端。</p>
        : <p>Update to <code>{toVersion}</code>. Related receivers may restart briefly.</p>,
    confirm: langMsg('确认更新', 'Confirm Update', lang),
  });
  if (!answer.ok) return;
  await withOperation(row, 'update', false, async control => {
    const result = await updateRow(row, control, lang);
    const ok = result.state === 'succeeded';
    notify(ok, row.name + (ok ? langMsg(' 更新完成', ' updated', lang) : result.state === 'unknown' ? langMsg(' 更新结果待确认', ' update unconfirmed', lang) : langMsg(' 更新未完成', ' update incomplete', lang)),
      result.message || (ok ? langMsg('已完成。', 'Completed.', lang) : langMsg('请查看这一行的日志。', 'See logs on this row.', lang)));
  });
}

async function updateAll(rows: ProgramRow[]) {
  const updateable = rows.filter(row => row.action === 'update');
  if (locked() || !updateable.length) return;
  const lang = resolvedLang.value;
  const answer = await ask({
    title: langMsg(`更新 ${updateable.length} 个程序`, `Update ${updateable.length} program(s)`, lang),
    body: <p>{langMsg('逐个更新所有可更新的程序，必要时短暂停止并恢复相关接收端。', 'Update all eligible programs sequentially, restarting related receivers if needed.', lang)}
      {updateable.some(row => row.upgrade && !row.card?.install.standalone_upgrade) && <><br />{cleanupNotice(lang)}</>}</p>,
    confirm: langMsg('确认全部更新', 'Confirm Update All', lang),
  });
  if (!answer.ok) return;
  await withOperation(updateable[0], 'update', true, async control => {
    let completed = 0;
    for (const [index, row] of updateable.entries()) {
      if (index > 0 && !control.acquireSiteBusy()) break;
      operation.value = { key: row.key, kind: 'update', batch: true };
      const result = await updateRow(row, control, lang);
      if (result.state === 'succeeded') completed++;
      if (result.state === 'unknown' || activeProgramWrites()) break;
    }
    notify(completed === updateable.length, langMsg('全部更新', 'Update All', lang), langMsg(`${completed}/${updateable.length} 项完成。详情见各行日志。`, `${completed}/${updateable.length} completed. See individual logs.`, lang));
  });
}

async function downloadProgram(row: ProgramRow) {
  const lang = resolvedLang.value;
  await withOperation(row, 'download', false, async control => {
    const result = await transferProgram(row, control, lang);
    notify(result.state === 'succeeded', row.name, result.message);
  });
}

async function transferProgram(row: ProgramRow, control: OperationControl, lang: Lang): Promise<MaintenanceResult> {
  const source = row.source ?? installSource(row.provider);
  const optional = row.optional === true;
  if (!source) return { state: 'blocked', message: langMsg('没有可安装的下载源。', 'No installable download source available.', lang) };
  const expectedKind = row.upgrade ? 'switched' : optional ? 'npm-package' : 'installed';
  const completed = row.upgrade
    ? langMsg(`已切换到 ${row.upgrade.toVersion}。`, `Switched to ${row.upgrade.toVersion}.`, lang)
    : langMsg('已安装，可在「添加接收端」中选择。', 'Installed; available under Add Receiver.', lang);
  const log = reporter(row.key);
  control.releaseSiteBusy();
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
  const pending = api<{ ok: boolean; download?: ProgramDownloadReceipt; kind?: string; output?: string }>(
    '/api/harness-program-download', { integration: row.provider.integration, sourceId: source.id,
      requestId, execute: true, autoInstall: !optional, upgrade: row.upgrade }, 3_600_000);
  void poll();
  try {
    const response = await pending;
    if (response.download) rememberDownload(response.download);
    if (row.upgrade && response.kind === 'installed') {
      throw new Error(langMsg('新版已安装，尚未确认实例切换。', 'Installed, but receiver switch not confirmed.', lang));
    }
    if (!response.ok || response.kind !== expectedKind)
      throw new Error(response.output || (optional
        ? langMsg('尚未确认下载完成。', 'Download completion unconfirmed.', lang)
        : langMsg('尚未确认安装完成。', 'Installation completion unconfirmed.', lang)));
    if (optional) {
      const file = response.download?.file_path;
      const message = langMsg('已下载可选依赖；不会自动安装或参与主程序更新。', 'Optional dependency downloaded; it is not installed automatically and does not participate in main-program updates.', lang)
        + (file ? langMsg(' 文件：', ' File: ', lang) + file : '');
      log(message, 'ok');
      return { state: 'succeeded', message };
    } else {
      log(response.output || completed, 'ok');
      return { state: 'succeeded', message: response.output || completed };
    }
  } catch (error) {
    const receipt = await observe();
    const installed = !optional && receipt?.state === 'succeeded' && receipt.kind === expectedKind;
    const downloaded = optional && receipt?.state === 'succeeded' && receipt.kind === 'npm-package';
    const message = installed ? completed
      : downloaded ? langMsg('已下载可选依赖，但未自动安装。', 'Optional dependency downloaded but not installed.', lang)
      : receipt?.error?.message
      || (receipt?.state === 'downloading' ? langMsg('后台仍在处理，请查看日志。', 'Still processing in background; check logs.', lang) : error instanceof Error ? error.message : String(error));
    log(message, installed || downloaded ? 'ok' : 'error');
    return { state: installed || downloaded ? 'succeeded' : receipt?.state === 'downloading' || (!receipt && error instanceof Offline) ? 'unknown' : 'failed', message };
  } finally {
    observing = false;
  }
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
          setError(result.output || t('无法取得程序代理设置。', 'Unable to load program proxy settings.')); return;
        }
        setSettings(result);
        setMode(result.mode);
        // Authentication is never echoed into the edit field.
        setUrl(result.mode === 'proxy' ? result.editable_url ?? '' : '');
        // Persist the loopback defaults for a first proxy; an existing custom
        // list (including one saved by an older build) is shown unchanged.
        setNoProxy(result.mode === 'direct' ? '' : result.no_proxy || DEFAULT_PROGRAM_NO_PROXY);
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
      if (!result.ok) { setError(result.output || t('程序代理设置未确认。', 'Program proxy update unconfirmed.')); return; }
      setUrl('');
      notify(true, t('程序 Proxy', 'Program Proxy'), t('已保存，从下一次程序网络操作生效。', 'Saved; takes effect on the next program network operation.'));
      onClose();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure));
    } finally { setSaving(false); }
  };
  return (
    <Modal title={t('程序 Proxy', 'Program Proxy')} size="sm" onClose={() => { if (!saving) onClose(); }}
      footer={<>
        <Button variant="ghost" disabled={saving} onClick={onClose}>{t('取消', 'Cancel')}</Button>
        <Button variant="primary" busy={saving} disabled={!settings || !request} onClick={() => void save()}>{t('保存', 'Save')}</Button>
      </>}>
      <p class="muted">{t('此代理用于程序下载、检查和更新。要为登录或模型请求设置代理，请打开对应接收端的「凭据与代理」。', 'Used for program downloads, checks, and updates. For sign-in or model requests, configure Proxy under the receiver’s Credentials & Proxy tab.')}</p>
      {!settings && !error && <p class="muted">{t('正在读取…', 'Loading…')}</p>}
      {settings && <>
        <label class="field">
          <span class="field-label">{t('代理模式', 'Proxy mode')}</span>
          <select class="input" value={mode} disabled={saving} onChange={event => setMode(event.currentTarget.value as ProgramProxyMode)}>
            <option value="inherit">{t('沿用环境', 'Inherit env')}</option>
            <option value="direct">{t('直连', 'Direct')}</option>
            <option value="proxy">{t('自定义', 'Custom')}</option>
          </select>
        </label>
        {settings.url && <p class="field-hint">{t('当前代理：', 'Current proxy: ')}<span class="mono">{settings.url}</span></p>}
        {mode === 'proxy' && <>
          <label class="field">
            <span class="field-label">{t('代理地址', 'Proxy URL')}</span>
            <input type="text" class="input mono" value={url} disabled={saving} autocomplete="off"
              placeholder={settings.mode === 'proxy' && !settings.editable_url && settings.url ? t('留空保留已保存地址', 'Leave blank to keep saved URL') : 'http://host:port'}
              onInput={event => setUrl(event.currentTarget.value)} spellcheck={false} />
            <span class="field-hint">{t('支持 HTTP(S) 和 SOCKS5(H)；认证地址不回填，更换时须重新输入。', 'Supports HTTP(S) and SOCKS5(H); URLs with credentials are not echoed and must be re-entered when changed.')}</span>
          </label>
          <label class="field">
            <span class="field-label">{t('no_proxy', 'no_proxy')}</span>
            <input class="input mono" value={noProxy} disabled={saving} onInput={event => setNoProxy(event.currentTarget.value)}
              placeholder={DEFAULT_PROGRAM_NO_PROXY} spellcheck={false} />
            <span class="field-hint">{t('默认 127.0.0.1,localhost,::1；留空保留已保存的列表。', 'Defaults to 127.0.0.1,localhost,::1; leave blank to keep the saved list.')}</span>
          </label>
        </>}
      </>}
      {error && <p class="field-error" role="alert">{error}</p>}
    </Modal>
  );
}

function ProgramProgress({ progress, lang }: { progress?: ProgramTransferProgress | null; lang: Lang }) {
  const view = transferProgressView(progress, lang);
  return (
    <div class="program-progress" title={view.text}>
      <progress aria-label={view.text} max={view.total ?? 1} value={view.value} />
      <span class="mono">{view.text}</span>
    </div>
  );
}

function jobEntries(row: ProgramRow, lang: Lang): ProgramLogEntry[] {
  const colon = langMsg('：', ': ', lang);
  const comma = langMsg('，', ', ', lang);
  return jobsForProgram(row, allJobs()).map(job => ({
    at: Date.parse(job.updated_at),
    tone: job.restoration?.state === 'failed' || ['failed', 'blocked', 'cancelled'].includes(job.state) ? 'error' as const
      : job.state === 'succeeded' && !jobInProgress(job) ? 'ok' as const : 'info' as const,
    message: (job.from_version ?? langMsg('未知版本', 'unknown', lang)) + ' → ' + job.to_version + colon + jobLabel(job.state, lang)
      + (jobStateMessage(job, lang) ? comma + jobStateMessage(job, lang) : ''),
  })).sort((left, right) => left.at - right.at);
}

function downloadEntries(row: ProgramRow, lang: Lang): ProgramLogEntry[] {
  const colon = langMsg('：', ': ', lang);
  const comma = langMsg('，', ', ', lang);
  return downloadsForRow(row).map(record => {
    const source = row.provider.downloads.find(item => item.id === record.source_id);
    const message = (record.from_version ? langMsg('更新 ', 'Update ', lang) + record.from_version
      : langMsg('下载 ', 'Download ', lang) + (source?.label ?? record.source_id)) + colon
      + (record.state === 'succeeded' ? langMsg('已完成', 'Completed', lang) : record.state === 'failed' ? langMsg('失败', 'Failed', lang) : langMsg('进行中', 'In progress', lang))
      + (record.file_path ? comma + record.file_path : '')
      + (record.version ? ` (${record.version})` : '')
      + (record.state !== 'downloading' && record.last_transfer ? comma + langMsg('最近传输速度 ', 'last rate ', lang) + transferProgressView(record.last_transfer, lang).rate : '')
      + (record.error ? comma + [record.error.code, record.error.message].filter(Boolean).join(colon) : '');
    return { at: Date.parse(record.updated_at ?? ''), message,
      tone: record.state === 'succeeded' ? 'ok' : record.state === 'failed' ? 'error' : 'info',
      url: record.kind === 'official-page' && record.url === source?.url ? record.url : undefined };
  });
}

function progressForRow(row: ProgramRow, download = activeDownloadForRow(row)) {
  if (download?.phase === 'draining' || download?.phase === 'switching') return { active: false };
  if (download || (operation.value?.key === row.key && operation.value.kind === 'download'))
    return { active: true, progress: download?.progress };
  const job = row.activeJob;
  if (job && ['staging', 'installing', 'verifying'].includes(job.state)) return { active: true, progress: job.progress };
  return { active: false };
}

function LogDialog({ row, onClose }: { row: ProgramRow; onClose: () => void }) {
  const lang = resolvedLang.value;
  const recorded = logs.value[row.key] ?? [];
  const entries = [...recorded, ...jobEntries(row, lang), ...downloadEntries(row, lang)].sort((a, b) => a.at - b.at);
  const download = activeDownloadForRow(row);
  const progress = progressForRow(row, download);
  const inProgress = operation.value?.key === row.key || Boolean(row.activeJob) || Boolean(download);
  const view = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (view.current) view.current.scrollTop = view.current.scrollHeight;
  }, [entries.length]);
  return (
    <Modal title={row.name + t(' · 日志', ' · Logs')} icon="scroll" size="md" onClose={onClose}
      footer={<Button onClick={onClose}>{t('关闭', 'Close')}</Button>}>
      {inProgress && <p class="program-log-running"><span class="spinner" aria-hidden="true" />{t('操作中…', 'In progress…')}</p>}
      {progress.active && <ProgramProgress progress={progress.progress} lang={lang} />}
      <div class="program-log" role="log" aria-label={t('操作日志', 'Operation log')} aria-live="polite" ref={view}>
        {!entries.length ? <p class="muted">{t('暂无操作记录。', 'No operation history yet.')}</p> : entries.map((entry, index) => (
          <div class={'program-log-line is-' + entry.tone} key={entry.at + ':' + index}>
            <time>{Number.isFinite(entry.at) ? new Date(entry.at).toLocaleTimeString(intlLocale(lang), { hour12: false }) : '—'}</time>
            <span>{entry.message}{entry.url && <> <a href={entry.url} target="_blank" rel="noopener noreferrer">{t('打开官方页面', 'Open Official Page')}</a></>}</span>
          </div>
        ))}
      </div>
    </Modal>
  );
}

function OptionalDependencyRows({ capabilities, lang }: { capabilities: OptionalCapabilities; lang: Lang }) {
  const browser = capabilities.browserPreview;
  if (!browser) return null;
  const status = browser.available
    ? langMsg('已就绪', 'Ready', lang) + (browser.version ? ' · ' + browser.version : '')
    : browser.reason === 'UNSUPPORTED_PLATFORM' ? langMsg('当前平台不支持', 'Unsupported on this platform', lang)
      : langMsg('未就绪', 'Not ready', lang);
  const note = browser.available
    ? langMsg('隔离浏览器预览可用。', 'Isolated browser preview is available.', lang)
    : browser.hint || browser.reason || langMsg('缺少 playwright-core。', 'playwright-core is missing.', lang);
  return (
    <div class="program-optional">
      <p class="program-optional-title">{t('可选依赖', 'Optional dependencies')}</p>
      <ul class="program-list" aria-label={t('可选依赖', 'Optional dependencies')}>
        <li class="program-row" data-program="optional:browser-preview">
          <div class="program-identity">
            <div class="program-name-line">
              <strong>{t('浏览器预览', 'Browser Preview')}</strong>
              <span class="program-source">playwright-core</span>
              <span class="program-version-note">{status}</span>
            </div>
            <div class="program-note" title={note}>{note}</div>
          </div>
          <div class="program-row-actions" />
        </li>
      </ul>
    </div>
  );
}

interface ProgramFailure {
  key: string;
  kind: 'download' | 'update';
  message: string;
}

function sourceOwnsDownload(row: ProgramRow): boolean {
  // A download belongs to a provider/source, not to each physical install. Show it on the
  // catalog/optional row only; install rows keep install-specific update failures.
  return Boolean(row.optional || (!row.card && !row.managed));
}

function updateFailure(row: ProgramRow, lang: Lang): ProgramFailure | null {
  const upgrade = row.managed && downloadsForRow(row).find(record => record.from_version);
  if (upgrade?.state === 'failed') {
    return { key: 'switch:' + upgrade.request_id, kind: 'update', message: downloadFailureMessage(upgrade, lang) };
  }
  const job = row.latestJob;
  if (!job) return null;
  const failed = ['failed', 'blocked', 'cancelled'].includes(job.state)
    || job.restoration?.state === 'failed'
    || (job.restore_targets?.length && job.restoration?.state === 'skipped');
  if (!failed) return null;
  return {
    key: 'job:' + job.job_id,
    kind: 'update',
    message: jobStateMessage(job, lang) || jobLabel(job.state, lang),
  };
}

function downloadFailureMessage(download: ProgramDownloadReceipt, lang: Lang): string {
  return [download.error?.code, download.error?.message].filter(Boolean).join(langMsg('：', ': ', lang))
    || langMsg('下载失败。', 'Download failed.', lang);
}

function downloadFailure(row: ProgramRow, lang: Lang): ProgramFailure | null {
  if (!sourceOwnsDownload(row)) return null;
  const download = downloadsForRow(row)[0];
  if (download?.state !== 'failed') return null;
  return { key: 'download:' + download.request_id, kind: 'download', message: downloadFailureMessage(download, lang) };
}

function rowFailure(row: ProgramRow, lang: Lang): ProgramFailure | null {
  return updateFailure(row, lang) ?? downloadFailure(row, lang);
}

function rowStatus(row: ProgramRow, lang: Lang, download = activeDownloadForRow(row)): string | null {
  const colon = langMsg('：', ': ', lang);
  if (download?.phase === 'draining') return langMsg('等待空闲', 'Waiting for idle', lang);
  if (download?.phase === 'switching') return langMsg('切换中', 'Switching', lang);
  if (download) return download.phase === 'installing' ? langMsg('安装中', 'Installing', lang) : langMsg('下载中', 'Downloading', lang);
  if (row.optional) {
    const previous = downloadsForRow(row)[0];
    return [row.version ? langMsg('可下载 ', 'Downloadable ', lang) + row.version : langMsg('可选依赖', 'Optional dependency', lang),
      previous?.state === 'failed' ? langMsg('上次下载失败', 'Last download failed', lang) + (previous.error?.code ? colon + previous.error.code : '') : '']
      .filter(Boolean).join(' · ');
  }
  if (row.activeJob) {
    const job = row.activeJob;
    const restoration = job.restoration?.state;
    const phase = restoration === 'pending' || restoration === 'restoring'
      ? restoreLabel(restoration, lang) : jobLabel(job.state, lang);
    return phase + (job.to_version ? ' · ' + (job.from_version ?? langMsg('未知版本', 'unknown', lang)) + ' → ' + job.to_version : '');
  }
  const install = row.card?.install;
  const rowIssue = rowFailure(row, lang);
  const failure = rowIssue?.kind === 'update'
    ? langMsg('上次更新未完成', 'Last update failed', lang) + (row.latestJob?.error?.code ? colon + row.latestJob.error.code : '')
    : rowIssue?.kind === 'download' ? langMsg('来源下载失败', 'Source download failed', lang) : '';
  if (row.upgrade && row.action) return langMsg('可更新到 ', 'Update to ', lang) + row.upgrade.toVersion;
  if (row.managed && !install?.standalone_upgrade && row.action !== 'update') {
    const label = row.card ? langMsg(`已关联 ${row.card.targets.length} 个实例`, `Receivers: ${row.card.targets.length}`, lang)
      : row.action === 'install-newer' ? langMsg('可安装 ', 'Installable ', lang) + row.managed.candidate_version
        : row.removable ? langMsg('未关联', 'Unassigned', lang) : langMsg('已关联', 'Assigned', lang);
    return [label, failure].filter(Boolean).join(' · ');
  }
  if (!install) return [row.path ? langMsg('版本未知', 'Version unknown', lang) : langMsg('未配置', 'Not configured', lang), failure].filter(Boolean).join(' · ');
  const status = installStatus(install, lang);
  if (['restoring', 'updating', 'maintenance'].includes(status.kind)) return status.text;
  if (status.kind === 'available' || status.kind === 'blocked') {
    return [install.candidate_version ? '→ ' + install.candidate_version : status.text, failure].filter(Boolean).join(' · ');
  }
  if (status.kind === 'latest') return [langMsg('已是最新', 'Up to date', lang), failure].filter(Boolean).join(' · ');
  if (status.kind === 'unchecked') return [langMsg('未检查', 'Unchecked', lang), failure].filter(Boolean).join(' · ');
  if (status.kind === 'unknown') return [status.text, failure].filter(Boolean).join(' · ');
  return failure || null;
}

export function GlobalUpdates() {
  const lang = resolvedLang.value;
  const [logRow, setLogRow] = useState<ProgramRow | null>(null);
  const [showProxy, setShowProxy] = useState(false);
  const rows = updateRows();
  const capabilities = state.value?.capabilities;
  const updateable = rows.filter(row => row.action === 'update');
  const updateFailures = [...new Map(rows.flatMap(row => {
    const failure = rowFailure(row, lang);
    return failure?.kind === 'update' ? [[failure.key, { row, failure }] as const] : [];
  })).values()];
  const downloadFailures = latestDownloadBySource(allDownloads())
    .filter(download => !download.from_version && download.state === 'failed')
    .map(download => {
      const row = rows.find(item => item.provider.integration === download.integration
        && (item.source?.id ?? installSource(item.provider)?.id) === download.source_id)
        ?? rows.find(item => item.provider.integration === download.integration);
      return { row, failure: { key: 'download:' + download.request_id, kind: 'download' as const, message: downloadFailureMessage(download, lang) } };
    });
  const uniqueFailures = [...updateFailures, ...downloadFailures];
  const failureLabel = downloadFailures.length && !updateFailures.length
    ? t(`${uniqueFailures.length} 次来源下载未完成`, `${uniqueFailures.length} source download(s) failed`)
    : updateFailures.length && !downloadFailures.length
      ? t(`${uniqueFailures.length} 个程序更新未完成`, `${uniqueFailures.length} program update(s) did not finish`)
      : t(`${uniqueFailures.length} 项更新或下载未完成`, `${uniqueFailures.length} update/download(s) did not finish`);
  const disabled = locked();

  return (
    <section class="program-page" aria-label={t('程序更新', 'Program Updates')}>
      <header class="program-toolbar">
        <div class="program-heading">
          <h1>{t('程序更新', 'Program Updates')}</h1>
          <p class="program-hint muted">{t('首次使用可直接下载官方程序；安装到管理页独立目录，不改写系统 PATH。', 'Download official programs here on first use; they install into the console\'s private directory without changing the system PATH.')}</p>
        </div>
        <div class="program-toolbar-actions">
          <Button size="sm" onClick={() => setShowProxy(true)}>Proxy</Button>
          <Button icon="restart" size="sm" onClick={() => void checkAll()} busy={checking.value} disabled={checkLocked()}>{t('检查更新', 'Check Updates')}</Button>
          <Button icon="download" size="sm" variant="soft" onClick={() => void updateAll(rows)}
            busy={operation.value?.batch === true} disabled={disabled || !updateable.length}>
            {t('全部更新', 'Update All')}{updateable.length ? ` (${updateable.length})` : ''}
          </Button>
        </div>
      </header>
      {!rows.length && <p class="program-empty muted">{t('当前环境没有已接入的程序。', 'No integrated programs found in this environment.')}</p>}
      {uniqueFailures.length > 0 && (
        <div class="program-attention" role="alert">
          <Icon name="alert" />
          <div><strong>{failureLabel}</strong>
            <span>{uniqueFailures[0].failure.message}</span>
            {downloadFailures.length > 0 && <span class="program-failure-note">{t('下载属于来源操作，不是单个安装失败；按请求去重。', 'Downloads belong to the source, not an individual install; counted once per request.')}</span>}</div>
          {uniqueFailures[0].row && <Button size="sm" onClick={() => setLogRow(uniqueFailures[0].row!)}>{t('查看日志', 'View Logs')}</Button>}
        </div>
      )}
      <ul class="program-list" aria-label={t('程序列表', 'Program list')}>
        {rows.map(row => {
          const install = row.card?.install;
          const download = activeDownloadForRow(row);
          const status = rowStatus(row, lang, download);
          const failure = rowFailure(row, lang);
          const running = operation.value?.key === row.key || Boolean(row.activeJob) || Boolean(download);
          const progress = progressForRow(row, download);
          const downloading = Boolean(download && !download.from_version) || (operation.value?.key === row.key && operation.value.kind === 'download');
          const source = row.managed && !install?.standalone_upgrade ? t('管理页安装', 'Console-installed')
            : row.optional ? row.source?.label ?? null : install?.source ? sourceLabel(install.source, lang) : null;
          return (
            <li class="program-row" key={row.key} data-program={row.provider.integration}>
              <div class="program-identity">
                <div class="program-name-line">
                  <strong>{row.name}</strong>
                  {source && <span class="program-source">{source}</span>}
                  {row.version && <span class="program-version mono">{row.version}</span>}
                  {status && <span class={'program-version-note' + (row.action === 'update' ? ' has-update' : '')}
                    title={[install ? installStatus(install, lang).text : status, row.latestJob ? jobStateMessage(row.latestJob, lang) : ''].filter(Boolean).join(t('；', '; '))}>{status}</span>}
                </div>
                {row.path && <div class="program-path mono" title={row.path}>{row.path}</div>}
                {failure && <div class="program-failure" role="alert"><Icon name="alert" size={14} /><span>{failure.kind === 'download' && <strong class="program-failure-kind">{t('来源下载', 'Source download')}</strong>}{failure.message}</span>{!running && <Button size="sm" variant="plain" onClick={() => setLogRow(row)}>{t('查看日志', 'View Logs')}</Button>}</div>}
                {row.optional && <div class="program-note">{t('可选依赖，不参与主程序更新；这里只下载官方程序包，不自动安装。', 'Optional dependency, not part of main-program updates; this only downloads the official package and does not install it.')}</div>}
                {progress.active && <ProgramProgress progress={progress.progress} lang={lang} />}
              </div>
              <div class="program-row-actions">
                {(row.action || running) && <Button size="sm" variant="soft" class="program-action"
                  icon={row.action === 'download' || downloading ? 'download' : 'restart'}
                  busy={running} disabled={disabled || running}
                  aria-label={(row.action === 'download' || downloading ? t('下载 ', 'Download ') : t('更新 ', 'Update ')) + row.name}
                  onClick={() => row.action === 'update' ? void updateOne(row) : void downloadProgram(row)}>
                  {running
                    ? downloading
                      ? (download?.phase === 'installing' ? t('安装中', 'Installing') : t('下载中', 'Downloading'))
                      : row.activeJob?.restoration?.state === 'restoring' ? t('恢复中', 'Restoring') : t('更新中', 'Updating')
                    : row.action === 'update' ? t('更新', 'Update') : row.action === 'install-newer' ? t('安装新版', 'Install Newer') : t('下载', 'Download')}
                </Button>}
                <IconButton icon="scroll" size="sm" label={row.name + t(' 日志', ' Logs')} onClick={() => setLogRow(row)} />
                {row.removable && <IconButton icon="trash" size="sm" variant="danger" disabled={disabled || running}
                  label={t('删除 ', 'Delete ') + row.name + ' ' + row.version} onClick={() => void removeProgram(row)} />}
              </div>
            </li>
          );
        })}
      </ul>
      {capabilities && <OptionalDependencyRows capabilities={capabilities} lang={lang} />}
      {logRow && <LogDialog key={logRow.key} row={rows.find(row => row.key === logRow.key) ?? logRow} onClose={() => setLogRow(null)} />}
      {showProxy && <ProgramProxyDialog onClose={() => setShowProxy(false)} />}
    </section>
  );
}
