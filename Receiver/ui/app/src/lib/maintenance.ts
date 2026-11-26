// Pure decisions shared by the maintenance tab. Keeping them out of the component lets the
// synthetic UI checks cover "already latest", "execution disabled", "do not restart while a job
// is still active" and positive stop evidence without a browser.
import type { HarnessActiveJob, HarnessUpdateInstall, HarnessUpdateJob, Target } from '../types.ts';

export interface InstallGroup {
  install: HarnessUpdateInstall;
  targets: Target[];
}

export interface InstallCard extends InstallGroup {
  key: string;
}

function parse(value: string | null | undefined): number[] | null {
  if (!value) return null;
  const match = /^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?/.exec(value.trim());
  if (!match) return null;
  return [Number(match[1]), Number(match[2]), Number(match[3])];
}

/** True only when candidate is strictly newer. Equal, older and unknown are all false. */
export function candidateAvailable(installed: string | null | undefined, candidate: string | null | undefined): boolean {
  const one = parse(installed);
  const two = parse(candidate);
  if (!one || !two) return false;
  for (let index = 0; index < 3; index++) {
    if (two[index] !== one[index]) return two[index] > one[index];
  }
  return false;
}

export function canRequestMaintenance(install: HarnessUpdateInstall | null | undefined): boolean {
  return Boolean(install?.install_id
    && install.update?.supported
    && install.update?.available === true
    && !installWriteBlocked(install));
}

/** Installing and the subsequent server-managed restoration are both in flight.
 * A terminal install with a nonempty restoration plan but no restoration receipt
 * yet is not positive confirmation that it is safe to repeat the update. */
export function jobInProgress(job: Pick<HarnessActiveJob, 'state'> & Partial<HarnessActiveJob> | null | undefined): boolean {
  if (!job) return false;
  if (!['succeeded', 'failed', 'blocked', 'cancelled'].includes(job.state)) return true;
  const restoration = job.restoration?.state;
  return restoration === 'pending' || restoration === 'restoring'
    || (job.restore_managed === true && Boolean(job.restore_targets?.length)
      && !['succeeded', 'failed', 'skipped'].includes(restoration ?? ''));
}

export function installWriteBlocked(install: HarnessUpdateInstall | null | undefined): boolean {
  return Boolean(install && (jobInProgress(install.active_job)
    || ['updating', 'restoring'].includes(install.update?.state)
    || install.running?.maintenance));
}

/** Do not automatically start an installation changed or left unverified by a
 * failed update, even if a previous process happened to be running. */
export function canRestoreInstall(current: HarnessUpdateInstall | null | undefined, before: HarnessUpdateInstall,
  expectedVersion: string | null): boolean {
  return Boolean(current && before.install_id && current.install_id === before.install_id && !current.error_code
    && expectedVersion && current.installed_version === expectedVersion);
}

/** A managed job stays backend-owned if its original HTTP response was lost. */
export function serverManagedJob(job: HarnessUpdateJob | null | undefined, explicit?: boolean): boolean {
  return explicit === true || job?.restore_managed === true || Array.isArray(job?.restore_targets);
}

export interface UpdateRequestReceipt {
  ok: boolean; output?: string; job?: HarnessUpdateJob | null; job_submitted?: boolean;
  up_to_date?: boolean; restore_managed?: boolean;
}

/** A transport error, generic {ok:false}, or malformed success is not evidence
 * that the server failed to create a job. */
export function didNotSubmitUpdate(receipt: UpdateRequestReceipt | null | undefined): boolean {
  return Boolean(receipt && !receipt.job
    && (receipt.job_submitted === false || (receipt.ok && receipt.job === null && receipt.up_to_date === true)));
}

export function matchesUpdateJob(job: HarnessUpdateJob | null | undefined, requestId: string,
  installId: string | null, version: string): job is HarnessUpdateJob {
  return Boolean(job && job.request_id === requestId && job.install_id === installId && job.to_version === version);
}

export interface UpdateCheckFailure {
  ok: boolean; target?: string | null; harness?: string | null; install_id?: string | null;
  error?: { code?: string; message?: string | null } | null;
}

export function checkFailureMessage(results: UpdateCheckFailure[] | undefined): string {
  return (results ?? []).filter(item => !item.ok).map(item => {
    const name = item.target || item.harness || item.install_id || '未知程序';
    const reason = item.error?.code ? `${item.error.code}：${item.error.message || '检查失败。'}` : item.error?.message || '检查失败。';
    return `${name}：${reason}`;
  }).join('\n');
}

/** Positive evidence only: deactivating, activating, unknown and missing are not stopped. */
export function serviceStopped(active: string | null | undefined, mainPid?: number | null): boolean {
  return (active === 'inactive' || active === 'failed')
    && !(Number.isSafeInteger(mainPid) && (mainPid as number) > 0);
}

/** Missing instance data is unknown, never "zero instances". */
export function instancesGone(instances: { alive?: number } | null | undefined): boolean {
  return Boolean(instances && instances.alive === 0);
}

/** Restore stopped services only before an update starts, or after a confirmed terminal job. */
export function shouldRestore(jobStarted: boolean, jobState: string | null | undefined): boolean {
  if (!jobStarted) return true;
  return ['succeeded', 'failed', 'blocked', 'cancelled'].includes(jobState ?? '');
}

/** Deduplicate targets by physical install and keep only really updateable ones. */
export function groupMaintainable(targets: Target[]): InstallGroup[] {
  const groups = new Map<string, InstallGroup>();
  for (const target of targets) {
    const install = target.updates;
    if (!install?.install_id || !canRequestMaintenance(install)) continue;
    const group = groups.get(install.install_id) ?? { install, targets: [] };
    group.targets.push(target);
    groups.set(install.install_id, group);
  }
  return [...groups.values()];
}


/** Every identified install for the global page, including latest and read-only entries. */
export function groupInstalls(targets: Target[]): InstallCard[] {
  const cards = new Map<string, InstallCard>();
  for (const target of targets) {
    const install = target.updates;
    if (!install) continue;
    const key = install.install_id ?? `unknown:${target.target}`;
    const card = cards.get(key) ?? { install, targets: [], key };
    card.targets.push(target);
    cards.set(key, card);
  }
  return [...cards.values()];
}


export type InstallStatusKind = 'available' | 'blocked' | 'updating' | 'restoring' | 'maintenance' | 'latest' | 'unknown' | 'unchecked' | 'readonly';

export interface InstallStatus {
  kind: InstallStatusKind;
  text: string;
}

/** Display-only state. "latest" requires both versions to be known and compared. */
export function installStatus(install: HarnessUpdateInstall | null | undefined): InstallStatus {
  if (!install) return { kind: 'unchecked', text: '尚未检查' };
  if (install.update?.state === 'restoring' || install.active_job?.restoration?.state === 'restoring'
      || install.active_job?.restoration?.state === 'pending')
    return { kind: 'restoring', text: '正在恢复接收端' };
  if (install.update?.state === 'updating' || jobInProgress(install.active_job)) return { kind: 'updating', text: '更新进行中' };
  if (install.running?.maintenance) return { kind: 'maintenance', text: '维护状态尚未结束' };
  if (install.error_code) return { kind: 'unknown', text: `未知：${install.error_code}` };
  const update = install.update;
  if (!update?.supported) return { kind: 'readonly', text: '只读来源' };
  if (update.available === true) {
    return update.state === 'blocked'
      ? { kind: 'blocked', text: '有更新，等待相关接收端空闲' }
      : { kind: 'available', text: '有可用更新' };
  }
  if (install.installed_version && install.candidate_version) {
    return { kind: 'latest', text: '已是最新' };
  }
  if (install.candidate_checked_at) return { kind: 'unknown', text: '版本未知' };
  return { kind: 'unchecked', text: '尚未检查' };
}
