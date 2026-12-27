import { canRequestMaintenance, groupInstalls, installWriteBlocked, jobInProgress, type InstallCard } from './maintenance.ts';
import type { HarnessActiveJob, HarnessUpdateJob, Integration, ManagedProgram, ProgramDownload, ProgramProvider } from '../types.ts';

export interface ProgramRow {
  key: string;
  provider: ProgramProvider;
  card: InstallCard | null;
  name: string;
  path: string | null;
  version: string | null;
  action: 'download' | 'update' | 'install-newer' | null;
  managed?: ManagedProgram;
  removable?: boolean;
  upgrade?: { fromVersion: string; toVersion: string; targets: { target: string; connectionVersion: string }[] };
  activeJob: HarnessActiveJob | null;
  latestJob: HarnessUpdateJob | null;
  /** A separately downloaded component such as the Claude Agent SDK. */
  source?: ProgramDownload;
  optional?: boolean;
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
    const managed = provider.managed_installs ?? [];
    const attached = new Set<string>();
    // Unknown metadata for the same configured executable is one visible item too. Only a
    // confirmed install_id can be updated; matching a display path never authorizes an update.
    const seenUnknown = new Set<string>();
    for (const card of cards) {
      const install = card.install;
      const path = install.launch_entry ?? install.entry_point ?? install.identity_root ?? card.targets.find(target => target.executable)?.executable ?? null;
      const standalone = install.standalone_upgrade;
      const source = standalone && provider.downloads.find(item => item.id === standalone.source_id);
      const copy = source ? standalone : managed.find(program => [path, install.entry_point, ...card.targets.map(target => target.executable)]
        .some(entry => entry && sameEntry(entry, program.path)));
      if (copy && !standalone) attached.add(copy.path);
      const toVersion = copy?.candidate_version ?? copy?.installed_candidate_version;
      const upgrade = copy && toVersion && install.install_id && card.targets.every(target =>
        target.connectionVersion && target.executable && sameEntry(target.executable, copy.path)) ? {
        fromVersion: copy.version, toVersion,
        targets: card.targets.map(target => ({ target: target.target, connectionVersion: target.connectionVersion! })),
      } : undefined;
      if (!install.install_id) {
        const unknown = path ?? 'unconfigured';
        if (seenUnknown.has(unknown)) continue;
        seenUnknown.add(unknown);
      }
      rows.push(observeJobs({
        key: `${provider.integration}:${card.key}`, provider, card, name: provider.display_name,
        path, version: install.installed_version ?? copy?.version ?? null, managed: copy, upgrade, source,
        action: upgrade || (canRequestMaintenance(install) && install.candidate_version) ? 'update'
          : !copy && !install.installed_version && provider.downloads.length ? 'download' : null,
        activeJob: null, latestJob: null,
      }, jobs));
    }
    for (const copy of managed) {
      if (attached.has(copy.path)) continue;
      rows.push(observeJobs({
        key: provider.integration + ':' + copy.path, provider, card: null, managed: copy, name: provider.display_name,
        path: copy.path, version: copy.version,
        removable: !targets.some(target => target.executable && sameEntry(target.executable, copy.path)),
        action: !attached.size && !copy.installed_candidate_version && copy.candidate_version ? 'install-newer' : null,
        activeJob: null, latestJob: null,
      }, jobs));
    }
    if (!cards.length && !managed.length) rows.push(observeJobs({
      key: `${provider.integration}:catalog`, provider, card: null, name: provider.display_name,
      path: targets.find(target => target.executable)?.executable ?? null, version: null,
      action: provider.downloads.length ? 'download' : null,
      activeJob: null, latestJob: null,
    }, jobs));
    // Optional components are distinct download items, not a second action on
    // the main program row. They never claim an installed version or update
    // authority; a pinned source version is shown as what can be fetched.
    const components = new Set<string>();
    for (const source of provider.downloads) {
      if (!source.component_optional) continue;
      const component = source.component_id ?? source.id;
      if (components.has(component)) continue;
      components.add(component);
      rows.push(observeJobs({
        key: `${provider.integration}:optional:${component}`, provider, card: null,
        name: source.component_label ?? source.id, path: null, version: source.version ?? null,
        action: source.kind === 'npm-package' ? 'download' : null,
        activeJob: null, latestJob: null, source, optional: true,
      }, jobs));
    }
  }
  return rows;
}

export function installSource(provider: ProgramProvider): ProgramDownload | undefined {
  if (provider.integration === 'antigravity') return provider.downloads.find(item => item.id === 'cli');
  return provider.downloads.find(item => item.kind === 'npm-package' && (item.component_id ?? 'program') === 'program');
}
