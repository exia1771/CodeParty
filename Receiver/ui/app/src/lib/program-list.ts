import { canRequestMaintenance, groupInstalls, installWriteBlocked, jobInProgress, type InstallCard } from './maintenance.ts';
import type { HarnessActiveJob, HarnessUpdateJob, Integration, ProgramDownload, ProgramProvider } from '../types.ts';

export interface ProgramRow {
  key: string;
  provider: ProgramProvider;
  card: InstallCard | null;
  name: string;
  path: string | null;
  version: string | null;
  action: 'download' | 'update' | null;
  activeJob: HarnessActiveJob | null;
  latestJob: HarnessUpdateJob | null;
}

function sameEntry(left: string, right: string): boolean {
  if (left === right) return true;
  // Only Windows drive/UNC paths can be case-insensitive; POSIX paths must match exactly.
  const windows = (value: string) => /^[a-z]:[\\/]|^\\\\/i.test(value);
  return windows(left) && windows(right) && left.replaceAll('\\', '/').toLowerCase() === right.replaceAll('\\', '/').toLowerCase();
}

/** When an entry disappeared, the last job remains observable without using its
 * historical ID/path to grant update authority to some other install. */
export function jobsForProgram(row: ProgramRow, jobs: HarnessUpdateJob[]): HarnessUpdateJob[] {
  const install = row.card?.install;
  const id = install?.install_id;
  const entries = [row.path, install?.entry_point, install?.launch_entry, ...(row.card?.targets.map(target => target.executable) ?? [])]
    .filter((entry): entry is string => typeof entry === 'string' && Boolean(entry));
  return jobs.filter(job => id ? job.install_id === id
    : job.harness === row.provider.harness && [job.entry_point, job.launch_entry].some(
      entry => typeof entry === 'string' && entries.some(path => sameEntry(entry, path))))
    .sort((a, b) => Date.parse(b.updated_at) - Date.parse(a.updated_at));
}

function observeJobs(row: ProgramRow, jobs: HarnessUpdateJob[]): ProgramRow {
  const related = jobsForProgram(row, jobs);
  const active = related.find(jobInProgress) ?? row.card?.install.active_job ?? null;
  row.activeJob = active && jobInProgress(active) ? active : null;
  row.latestJob = related[0] ?? null;
  if (row.activeJob || installWriteBlocked(row.card?.install)) row.action = null;
  return row;
}

/** The catalog is the single source of visible programs. Installed copies replace their catalog
 * placeholder; two distinct physical installations keep independent update actions. */
export function programRows(providers: ProgramProvider[], integrations: Integration[], jobs: HarnessUpdateJob[] = []): ProgramRow[] {
  const rows: ProgramRow[] = [];
  for (const provider of providers) {
    const targets = integrations.find(item => item.name === provider.integration)?.targets ?? [];
    const cards = groupInstalls(targets);
    // Unknown metadata for the same configured executable is one visible item too. Only a
    // confirmed install_id can be updated; matching a display path never authorizes an update.
    const seenUnknown = new Set<string>();
    for (const card of cards) {
      const install = card.install;
      const path = install.launch_entry ?? install.entry_point ?? install.identity_root ?? card.targets.find(target => target.executable)?.executable ?? null;
      if (!install.install_id) {
        const unknown = path ?? 'unconfigured';
        if (seenUnknown.has(unknown)) continue;
        seenUnknown.add(unknown);
      }
      rows.push(observeJobs({
        key: `${provider.integration}:${card.key}`, provider, card, name: provider.display_name,
        path, version: install.installed_version ?? null,
        action: canRequestMaintenance(install) && install.candidate_version ? 'update'
          : provider.downloads.length ? 'download' : null,
        activeJob: null, latestJob: null,
      }, jobs));
    }
    if (!cards.length) rows.push(observeJobs({
      key: `${provider.integration}:catalog`, provider, card: null, name: provider.display_name,
      path: targets.find(target => target.executable)?.executable ?? null, version: null,
      action: provider.downloads.length ? 'download' : null,
      activeJob: null, latestJob: null,
    }, jobs));
  }
  return rows;
}

export interface DownloadGroup {
  id: string;
  label: string;
  optional: boolean;
  sources: ProgramDownload[];
}

/** Each component is a distinct acquisition item; its sources are alternatives, not a batch. */
export function downloadGroups(provider: ProgramProvider): DownloadGroup[] {
  const groups = new Map<string, DownloadGroup>();
  for (const source of provider.downloads) {
    const id = source.component_id ?? 'program';
    const group = groups.get(id) ?? {
      id, label: source.component_label ?? provider.display_name, optional: source.component_optional === true, sources: [],
    };
    group.sources.push(source);
    groups.set(id, group);
  }
  return [...groups.values()];
}

/** Prefer the installed channel, or the first verified npm acquisition for a new program. */
export function defaultDownloadSource(group: DownloadGroup, row: ProgramRow): ProgramDownload {
  const install = row.card?.install;
  return group.sources.find(source => source.package_name && source.package_name === install?.package_name)
    ?? (install && install.source !== 'npm-global' && group.id === 'program'
      ? group.sources.find(source => source.kind === 'official-page') : undefined)
    ?? group.sources.find(source => source.kind === 'npm-package')
    ?? group.sources[0];
}
