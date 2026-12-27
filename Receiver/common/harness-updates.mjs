// Harness program installations: stable install identity, source/version probing and
// per-install update jobs.
//
// This module never edits the running Connector. The local UI imports it directly; the
// Connector can use scripts/harness-updates-cli.mjs (JSON in/out) or the exported class.
//
// Safety rules that are intentionally encoded here:
// - Only a verified per-user npm global install is auto-updatable. Desktop-app bundles,
//   SDK/embedded packages, unknown entries and system-wide/shared installs are read-only.
// - A job is refused while any instance is running, and refused again after draining. The
//   Connector may pass `running.busy=false` after it has paused new turns; this module
//   still re-checks immediately before staging.
// - Dry-run / execution-not-enabled is persisted as `blocked` + `execution_disabled`; it is
//   never reported as a successful upgrade.
// - Every state transition is written atomically before the next step. A restart can
//   reconcile the ledger without relying on in-memory state.

import { execFile, spawn } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { lstat, mkdir, mkdtemp, readFile, readdir, realpath, rename, rm, rmdir, stat, unlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { nativeCommand } from './native-command.mjs';
import { currentLang, msg, runWithLang } from './locale.mjs';
import { installProgram, installedPrograms } from './program-install.mjs';
import { antigravityRelease } from '../antigravity/managed-install.mjs';
import { isProgramDownloadVersion, officialNpmUpdatePackage, programProviderForHarness, programProviderForIntegration } from './program-providers.mjs';
import { programTransferEnv, trackTransferProgress } from './program-transfer.mjs';

export { listProgramProviders } from './program-providers.mjs';

export const HARNESS_SOURCES = Object.freeze({
  npmGlobal: 'npm-global',
  standalone: 'standalone',
  desktopApp: 'desktop-app',
  store: 'store',
  sdk: 'sdk',
  unknown: 'unknown',
});

export const UPDATE_JOB_STATES = Object.freeze([
  'requested', 'accepted', 'draining', 'staging', 'installing', 'verifying',
  'succeeded', 'failed', 'blocked', 'cancelled',
]);

const TERMINAL_STATES = new Set(['succeeded', 'failed', 'blocked', 'cancelled']);
const ACTIVE_STATES = new Set(UPDATE_JOB_STATES.filter(state => !TERMINAL_STATES.has(state)));
const RESTORATION_STATES = new Set(['pending', 'restoring', 'succeeded', 'failed', 'skipped']);
const restorationPending = job => job?.restore_managed === true && TERMINAL_STATES.has(job.state)
  && (['pending', 'restoring'].includes(job.restoration?.state)
    || (Array.isArray(job.restore_targets) && job.restore_targets.length > 0
      && !['succeeded', 'failed', 'skipped'].includes(job.restoration?.state ?? '')));
const workInProgress = job => ACTIVE_STATES.has(job?.state) || restorationPending(job);
const VERSION_RE = /^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$/;
const PACKAGE_NAME_RE = /^(?:@[a-z0-9][a-z0-9._-]*\/)?[a-z0-9][a-z0-9._-]*$/i;
const JOB_FILE_RE = /^upd_[0-9a-f-]{36}\.json$/i;
const TARGET_RE = /^[a-z0-9][a-z0-9-]*(?:@[A-Za-z0-9][A-Za-z0-9._-]*)?$/;
const STAGING_TIMEOUT_MS = 30 * 60 * 1000;
const INSTALL_TIMEOUT_MS = 15 * 60 * 1000;

export class HarnessUpdateError extends Error {
  constructor(code, message, details = null, status = 409) {
    super(message);
    this.name = 'HarnessUpdateError';
    this.code = code;
    this.details = details;
    this.status = status;
  }
}

const fault = (code, message, details = null, status = 409) => new HarnessUpdateError(code, message, details, status);

function cleanText(value, max = 300) {
  if (typeof value !== 'string') return null;
  const text = value.replace(/[\u0000-\u001f\u007f]+/g, ' ').trim();
  return text ? text.slice(0, max) : null;
}

function normalizeHarness(value) {
  if (typeof value !== 'string' || !programProviderForHarness(value)) {
    throw fault('INVALID_ARGUMENT', msg('这不是已实现的 Receiver 对应的 Harness。', 'Not a Harness for an implemented Receiver.'), { field: 'harness' }, 400);
  }
  return value;
}

function normalizePath(value) {
  if (typeof value !== 'string' || !value) return '';
  const resolved = path.isAbsolute(value) ? path.normalize(value) : path.resolve(value);
  // Windows drive paths are case-insensitive even when this process is WSL. Keep Linux paths exact.
  const windows = process.platform === 'win32' || /^[a-z]:[\\/]/i.test(resolved) || /^\/mnt\/[a-z]\//i.test(resolved);
  return (windows ? resolved.replaceAll('\\', '/').toLowerCase() : resolved);
}

function samePath(left, right) {
  return normalizePath(left) === normalizePath(right);
}

function inside(base, file) {
  const relative = path.relative(base, file);
  return relative !== '' && relative !== '..' && !relative.startsWith(`..${path.sep}`) && !path.isAbsolute(relative);
}

function isSystemWide(root) {
  const value = normalizePath(root);
  return /\/program files(?:\s|\(|$)/.test(value)
    || /\/programdata\//.test(value)
    || /\/windowsapps\//.test(value)
    || /^\/usr\/.*\/node_modules\//.test(value)
    || /^\/opt\/.*\/node_modules\//.test(value);
}

function looksLikeGlobalLayout(root) {
  const value = normalizePath(root);
  return /\/lib\/node_modules\//.test(value)
    || /\/npm\/node_modules\//.test(value)
    || /\/appdata\/(?:roaming|local)\/npm\/node_modules\//.test(value)
    || /\/\.npm-global\//.test(value);
}

function looksLikeNpmGlobal(root, options = {}) {
  const value = normalizePath(root);
  const prefix = options.npmPrefix ? normalizePath(options.npmPrefix) : '';
  if (prefix && (value === prefix || value.startsWith(`${prefix}/`))) return true;
  return /\/npm\/node_modules\//.test(value)
    || /\/\.npm-global\//.test(value)
    || /\/appdata\/roaming\/npm\/node_modules\//.test(value)
    || /\/appdata\/local\/npm\/node_modules\//.test(value);
}

function npmLayout(prefix) {
  const value = String(prefix).replaceAll('\\', '/');
  if (process.platform === 'win32' || /^[a-z]:\//i.test(value) || /^\/mnt\/[a-z]\//i.test(value)) return 'windows';
  return 'posix';
}

function npmGlobalBase(prefix) {
  return npmLayout(prefix) === 'windows'
    ? path.join(prefix, 'node_modules')
    : path.join(prefix, 'lib', 'node_modules');
}

function npmGlobalPackageRoot(prefix, packageName) {
  return path.join(npmGlobalBase(prefix), ...String(packageName).split('/'));
}

async function npmEntryFor(prefix) {
  if (!prefix || !path.isAbsolute(prefix)) return null;
  // Resolve the selected installation prefix and the actual npm package, never
  // a PATH shim or a symlink into another prefix.
  try {
    const canonicalPrefix = await realpath(prefix);
    const base = await realpath(npmGlobalBase(canonicalPrefix));
    const npm = await realpath(path.join(base, 'npm'));
    const resolved = await realpath(path.join(npm, 'bin', 'npm-cli.js'));
    const info = await lstat(resolved);
    return inside(canonicalPrefix, base) && inside(base, npm) && inside(npm, resolved) &&
      info.isFile() && !info.isSymbolicLink() ? resolved : null;
  } catch { return null; }
}

function officialPackageFor(harness, packageName) {
  return officialNpmUpdatePackage(harness, packageName);
}

function desktopRoot(entry) {
  const value = entry.replaceAll('\\', '/');
  const match = /^(.*\/OpenAI\/Codex\/bin)\/[^/]+\/codex\.exe$/i.exec(value);
  if (!match) return null;
  return { binRoot: match[1], identityRoot: match[1].replace(/\/bin$/i, '') };
}

function defaultStateDir(env = process.env) {
  if (env.HARNESSHUB_UPDATE_STATE_DIR) return path.resolve(env.HARNESSHUB_UPDATE_STATE_DIR);
  if (process.platform === 'win32') {
    const base = env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local');
    return path.join(base, 'HarnessHub', 'Receiver', 'updates');
  }
  const base = env.XDG_STATE_HOME || path.join(os.homedir(), '.local', 'state');
  return path.join(base, 'harnesshub-receiver', 'updates');
}

async function exists(file) {
  return stat(file).then(() => true, () => false);
}

async function readJson(file, fallback = null) {
  try {
    return JSON.parse(await readFile(file, 'utf8'));
  } catch {
    return fallback;
  }
}

async function writeJson(file, value) {
  const directory = path.dirname(file);
  await mkdir(directory, { recursive: true });
  const temporary = path.join(directory, `.${path.basename(file)}.${randomUUID()}.tmp`);
  try {
    await writeFile(temporary, `${JSON.stringify(value, null, 2)}\n`, { mode: 0o600, flag: 'wx' });
    for (let attempt = 0; ; attempt++) {
      try {
        await rename(temporary, file);
        break;
      } catch (error) {
        const retryable = ['EPERM', 'EACCES', 'EBUSY'].includes(error?.code);
        if (!retryable || attempt >= 4) throw error;
        await sleep(25 * (attempt + 1));
      }
    }
  } catch (error) {
    await unlink(temporary).catch(() => {});
    throw error;
  }
}

async function secureDownloadDirectory(directory, create = false) {
  if (create) await mkdir(directory, { mode: 0o700 }).catch(error => { if (error.code !== 'EEXIST') throw error; });
  const info = await lstat(directory);
  if (!info.isDirectory() || info.isSymbolicLink() || !samePath(await realpath(directory), directory))
    throw fault('DOWNLOAD_STORAGE_UNAVAILABLE', msg('下载目录不是可验证的本地目录。', 'Download directory is not a verifiable local directory.'));
}

// Best effort only inside the unique directory this operation created. Never
// recurse into a directory or follow a link returned by the pack process.
async function cleanupDownload(directory) {
  try {
    await secureDownloadDirectory(directory);
    for (const entry of await readdir(directory, { withFileTypes: true })) {
      if (entry.isFile() || entry.isSymbolicLink()) await unlink(path.join(directory, entry.name)).catch(() => {});
    }
    await rmdir(directory).catch(() => {});
  } catch { /* The failed download isn't an available artifact. */ }
}

function sleep(ms) {
  return new Promise(resolve => setTimeout(resolve, ms));
}

function pidAlive(pid) {
  if (!Number.isSafeInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (error) {
    return error?.code === 'EPERM';
  }
}

/** An exclusive, stale-aware file lock. A lock is a JSON owner record written with wx. */
async function acquireFileLock(file, { owner = process.pid, attempts = 2, retryMs = 50 } = {}) {
  await mkdir(path.dirname(file), { recursive: true });
  const token = randomUUID();
  for (let attempt = 0; attempt < attempts; attempt++) {
    try {
      await writeFile(file, `${JSON.stringify({ owner, token, started_at: new Date().toISOString() })}\n`,
        { mode: 0o600, flag: 'wx' });
      return {
        async release() {
          const held = await readJson(file);
          if (held?.token !== token) return;
          await unlink(file).catch(() => {});
        },
      };
    } catch (error) {
      if (error?.code !== 'EEXIST') throw fault('STATE_UNAVAILABLE', msg('无法写入更新协调状态。', 'Could not write update coordination state.'), null, 500);
      const held = await readJson(file);
      if (held && pidAlive(Number(held.owner))) {
        throw fault('INSTALL_BUSY', msg('同一安装已有更新任务或维护进程在运行。', 'An update job or maintenance task is already running for this installation.'), { install_lock: true });
      }
      // A crash left the lock behind: remove only the exact stale record we inspected.
      if (held?.token) {
        const again = await readJson(file);
        if (again?.token === held.token) await unlink(file).catch(() => {});
      }
      if (attempt + 1 < attempts) await sleep(retryMs);
    }
  }
  throw fault('INSTALL_BUSY', msg('同一安装已有更新任务或维护进程在运行。', 'An update job or maintenance task is already running for this installation.'), { install_lock: true });
}

function parseVersion(value) {
  if (typeof value !== 'string') return null;
  const match = /^(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$/.exec(value.trim());
  if (!match) return null;
  return {
    major: Number(match[1]), minor: Number(match[2]), patch: Number(match[3]),
    pre: match[4] ? match[4].split('.') : [],
  };
}

/** SemVer-ish comparison; returns null when either side is not a version. */
export function compareVersions(left, right) {
  const a = parseVersion(left);
  const b = parseVersion(right);
  if (!a || !b) return null;
  for (const key of ['major', 'minor', 'patch']) {
    if (a[key] !== b[key]) return a[key] > b[key] ? 1 : -1;
  }
  if (!a.pre.length && !b.pre.length) return 0;
  if (!a.pre.length) return 1;
  if (!b.pre.length) return -1;
  const length = Math.max(a.pre.length, b.pre.length);
  for (let index = 0; index < length; index++) {
    const one = a.pre[index];
    const two = b.pre[index];
    if (one === undefined) return -1;
    if (two === undefined) return 1;
    const oneNumber = /^\d+$/.test(one);
    const twoNumber = /^\d+$/.test(two);
    if (oneNumber && twoNumber) {
      if (Number(one) !== Number(two)) return Number(one) > Number(two) ? 1 : -1;
    } else if (oneNumber !== twoNumber) {
      return oneNumber ? -1 : 1;
    } else if (one !== two) {
      return one > two ? 1 : -1;
    }
  }
  return 0;
}

function normalizeRunning(value) {
  const instances = Number.isSafeInteger(value?.instances) && value.instances > 0 ? value.instances : 0;
  return {
    instances,
    busy: value?.busy === true || instances > 0,
    version: typeof value?.version === 'string' && VERSION_RE.test(value.version) ? value.version : null,
    receiver_instance_id: cleanText(value?.receiverInstanceId ?? value?.receiver_instance_id, 64),
  };
}

async function defaultProbeVersion(entry, env = process.env) {
  const command = nativeCommand(entry, ['--version']);
  return new Promise(resolve => {
    const child = execFile(command.file, command.args, {
      env: { ...env, PATH: `${path.dirname(entry)}${path.delimiter}${env.PATH ?? ''}` },
      timeout: 10000, maxBuffer: 65536, windowsHide: true,
    }, (error, stdout) => {
      if (error) return resolve(null);
      const match = String(stdout).match(/\b\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?\b/);
      resolve(match ? match[0] : null);
    });
    child.on?.('error', () => resolve(null));
  });
}

async function findPackageRoot(entry) {
  let directory = path.dirname(entry);
  for (let depth = 0; depth < 8; depth++) {
    if (await exists(path.join(directory, 'package.json'))) return directory;
    const parent = path.dirname(directory);
    if (parent === directory) break;
    directory = parent;
  }
  return null;
}

async function packageEntries(packageRoot, manifest, entry) {
  const points = new Set([entry]);
  const candidates = typeof manifest?.bin === 'string'
    ? { cli: manifest.bin }
    : manifest?.bin && typeof manifest.bin === 'object' ? manifest.bin : {};
  for (const value of Object.values(candidates)) {
    if (typeof value !== 'string') continue;
    const resolved = path.resolve(packageRoot, value);
    if (inside(packageRoot, resolved) && await exists(resolved)) points.add(resolved);
  }
  return [...points];
}

async function desktopEntries(binRoot) {
  const entries = await readdir(binRoot, { withFileTypes: true }).catch(() => []);
  const builds = [];
  for (const entry of entries) {
    if (!entry.isDirectory()) continue;
    const candidate = path.join(binRoot, entry.name, 'codex.exe');
    const info = await stat(candidate).catch(() => null);
    if (info?.isFile()) builds.push({ candidate, modified: info.mtimeMs });
  }
  builds.sort((left, right) => right.modified - left.modified);
  return builds.map(item => item.candidate).slice(0, 8);
}

export class HarnessUpdateManager {
  #options;
  #stateDir;
  #probeCache = new Map();
  #managedCandidates = new Map();
  #npmPrefixCache;
  #locks = new Map();
  #waiters = new Map();
  #chain = Promise.resolve();

  constructor(options = {}) {
    this.#options = options;
    this.#stateDir = options.stateDir ? path.resolve(options.stateDir) : defaultStateDir(options.env ?? process.env);
  }

  get stateDir() {
    return this.#stateDir;
  }

  async installProgram(request) {
    const env = this.#options.env ?? process.env;
    const npmEntry = request.integration === 'antigravity' ? null : await this.#localNpmEntry();
    return installProgram({ ...request, stateDir: this.#stateDir, env, npmEntry });
  }

  async removeManagedProgram({ integration, version, references }) {
    // Only the verified inventory identifies a removable directory. Never use
    // a launcher, npm prefix, or a path supplied by the browser as the root.
    const program = (await installedPrograms(this.#stateDir, integration)).find(item => item.version === version);
    const changed = () => fault('INSTALL_CHANGED', msg('未找到对应的管理页安装，请刷新。', 'Console installation not found. Refresh the page.'));
    if (!program) throw changed();
    const directory = path.join(this.#stateDir, 'programs', integration, program.version);
    const expected = path.join(await realpath(this.#stateDir), 'programs', integration, program.version);
    const entry = await realpath(program.path);
    if (!inside(expected, entry)) throw changed();
    const belongs = async file => {
      if (!file) return false;
      const resolved = await realpath(file).catch(() => null);
      return samePath(directory, file) || inside(directory, file)
        || (resolved && (samePath(expected, resolved) || inside(expected, resolved)));
    };
    for (const { target, executable } of references) {
      if (await belongs(executable)) throw fault('PROGRAM_IN_USE', msg(
        `${target} 已关联此版本，请先切换程序。`, `${target} uses this version. Switch programs first.`));
    }
    const id = (await this.#recordByEntry(entry))?.install_id;
    const lock = id && await acquireFileLock(this.#lockFile(id));
    try {
      if (id && ((await this.maintenanceState(id)).active || (await this.#allJobs()).some(job => job.install_id === id && workInProgress(job))))
        throw fault('INSTALL_BUSY', msg('程序正在维护，请稍后重试。', 'Program under maintenance. Try again later.'));
      // A saved connection may already point to the next version while its
      // previous worker is still alive pending restart.
      for (const worker of (await this.instances()).instances) {
        if (worker.stale && !pidAlive(worker.pid)) continue;
        if ((id && worker.install_id === id) || await belongs(worker.executable))
          throw fault('PROGRAM_IN_USE', msg('仍有接收端在运行此版本，请先停止或重启。', 'A receiver is still running this version. Stop or restart it first.'));
      }
      if (await realpath(directory).catch(() => null) !== expected) throw changed();
      try { await rm(directory, { recursive: true, maxRetries: 3 }); }
      catch { throw fault('PROGRAM_REMOVE_FAILED', msg('删除未完成，请检查文件占用和目录权限。', 'Removal incomplete. Check for open files and directory permissions.')); }
    } finally {
      await lock?.release();
    }
  }

  async installStandalone({ provider, from, toVersion }, onProgress) {
    const env = await programTransferEnv(this.#stateDir, this.#options.env);
    return provider.standalone.install({ from, toVersion, env, onProgress, run: this.#options.runStandalone });
  }

  async managedPrograms(integration, { check = false, lang = null } = {}) {
    const installed = await installedPrograms(this.#stateDir, integration, { lang: currentLang(lang, this.#options.env) });
    if (check && installed.length) {
      this.#managedCandidates.delete(integration);
      const provider = programProviderForIntegration(integration);
      const source = provider.downloads.find(item => item.component_id === 'program' && item.kind === 'npm-package');
      const latest = source
        ? source.version ?? await this.#npmView(source.package_name, { npmPrefix: await this.#globalNpmPrefix(), npmEntry: await this.#localNpmEntry() })
        : (await antigravityRelease({ env: await programTransferEnv(this.#stateDir, this.#options.env), windowsHide: true })).version;
      if (!isProgramDownloadVersion(latest)) throw fault('CANDIDATE_UNAVAILABLE', msg('无法核实官方程序的最新版本。', 'Could not verify the latest official program version.', lang, this.#options.env));
      this.#managedCandidates.set(integration, latest);
    }
    // A previous download (or interrupted switch) may already have installed the
    // new version. Keep it selectable for instances still using an older copy.
    const newest = installed.map(item => item.version).sort(compareVersions).at(-1);
    const latest = this.#managedCandidates.get(integration);
    const available = latest && newest && compareVersions(latest, newest) > 0;
    return installed.map(program => ({ ...program,
      candidate_version: available ? latest : null,
      installed_candidate_version: compareVersions(newest, program.version) > 0 ? newest : null }));
  }

  async #localNpmEntry() {
    const env = this.#options.env ?? process.env;
    let npmEntry = await npmEntryFor(await this.#globalNpmPrefix());
    if (npmEntry || this.#options.npmPrefix || env.HARNESSHUB_NPM_PREFIX) return npmEntry;
    // The npm shipped with Node can live outside the user's global package prefix.
    const directories = [path.dirname(process.execPath), ...(env.PATH ?? env.Path ?? '').split(path.delimiter)];
    for (const dir of directories.filter(value => path.isAbsolute(value))) {
      if (npmEntry) break;
      if (process.platform === 'win32') npmEntry = await npmEntryFor(dir);
      else {
        const file = await realpath(path.join(dir, 'npm')).catch(() => null);
        if (file?.endsWith('/npm/bin/npm-cli.js')) npmEntry = file;
      }
    }
    return npmEntry;
  }

  #now() {
    const value = this.#options.now ? this.#options.now() : new Date();
    return value instanceof Date ? value.toISOString() : String(value);
  }

  #registryFile() { return path.join(this.#stateDir, 'installs.json'); }
  #settingsFile() { return path.join(this.#stateDir, 'settings.json'); }
  #maintenanceFile() { return path.join(this.#stateDir, 'maintenance.json'); }
  #candidatesFile() { return path.join(this.#stateDir, 'candidates.json'); }
  #instancesDir() { return path.join(this.#stateDir, 'instances'); }
  #instanceFile(receiverInstanceId) {
    const key = createHash('sha256').update(String(receiverInstanceId)).digest('hex').slice(0, 40);
    return path.join(this.#instancesDir(), `${key}.json`);
  }
  #jobsDir() { return path.join(this.#stateDir, 'jobs'); }
  #jobFile(jobId) { return path.join(this.#jobsDir(), `${jobId}.json`); }
  #lockFile(installId) { return path.join(this.#stateDir, 'locks', `${installId}.lock`); }

  async #probe(entry, fresh = false) {
    const info = await stat(entry).catch(() => null);
    const key = `${normalizePath(entry)}\0${info?.mtimeMs ?? 0}\0${info?.size ?? 0}`;
    const cached = fresh ? null : this.#probeCache.get(key);
    if (cached && Date.now() - cached.at < (this.#options.probeTtlMs ?? 60000)) return cached.value;
    const probe = this.#options.probeVersion ?? defaultProbeVersion;
    const value = await Promise.resolve(probe(entry, this.#options.env ?? process.env)).catch(() => null);
    this.#probeCache.set(key, { at: Date.now(), value });
    return value;
  }

  #forgetProbe(entry) {
    const prefix = `${normalizePath(entry)}\0`;
    for (const key of this.#probeCache.keys()) {
      if (key.startsWith(prefix)) this.#probeCache.delete(key);
    }
  }

  async #globalNpmPrefix() {
    if (this.#npmPrefixCache !== undefined) return this.#npmPrefixCache;
    const env = this.#options.env ?? process.env;
    const explicit = this.#options.npmPrefix ?? env.HARNESSHUB_NPM_PREFIX ?? env.npm_config_prefix ?? env.NPM_CONFIG_PREFIX;
    if (explicit) return (this.#npmPrefixCache = path.resolve(explicit));
    const command = process.platform === 'win32'
      ? { file: env.ComSpec || 'cmd.exe', args: ['/d', '/s', '/c', 'npm prefix -g'] }
      : { file: 'npm', args: ['prefix', '-g'] };
    this.#npmPrefixCache = await new Promise(resolve => {
      const child = execFile(command.file, command.args, { env, timeout: 10000, maxBuffer: 65536, windowsHide: true },
        (error, stdout) => {
          if (error) return resolve(null);
          const line = String(stdout).split(/\r?\n/).map(item => item.trim()).filter(Boolean).at(-1);
          resolve(line && path.isAbsolute(line) ? line : null);
        });
      child.on?.('error', () => resolve(null));
    });
    return this.#npmPrefixCache;
  }

  async #classify(harness, entry, options) {
    const desktop = desktopRoot(entry);
    if (desktop) {
      const points = [entry, ...(await desktopEntries(desktop.binRoot)).filter(item => !samePath(item, entry))];
      return {
        source: HARNESS_SOURCES.desktopApp,
        sourceDetail: 'OpenAI Codex desktop app',
        identityRoot: desktop.identityRoot,
        entryPoints: points,
        packageName: null,
        packageRoot: null,
        packageVersion: null,
        npmPrefix: null,
        npmEntry: null,
        officialPackage: false,
        adapter: 'desktop-app',
        supported: false,
        reason: 'managed_by_desktop_app',
        requiresElevation: false,
        shared: false,
      };
    }

    if (/\/WindowsApps\//i.test(entry.replaceAll('\\', '/'))) {
      return {
        source: HARNESS_SOURCES.store, sourceDetail: 'Microsoft Store package',
        identityRoot: path.dirname(entry), entryPoints: [entry], packageName: null,
        packageRoot: null, packageVersion: null, npmPrefix: null, npmEntry: null,
        officialPackage: false, adapter: 'store', supported: false,
        reason: 'managed_by_store', requiresElevation: false, shared: true,
      };
    }

    const packageRootRaw = await findPackageRoot(entry);
    if (packageRootRaw) {
      const packageRoot = await realpath(packageRootRaw).catch(() => packageRootRaw);
      const manifest = await readJson(path.join(packageRoot, 'package.json'));
      const packageName = typeof manifest?.name === 'string' && PACKAGE_NAME_RE.test(manifest.name) ? manifest.name : null;
      const packageVersion = typeof manifest?.version === 'string' && VERSION_RE.test(manifest.version) ? manifest.version : null;
      const points = await packageEntries(packageRoot, manifest, entry);
      const npmPrefix = options.npmPrefix ? path.resolve(options.npmPrefix) : await this.#globalNpmPrefix();
      const looksGlobal = looksLikeGlobalLayout(packageRoot)
        || (options.npmPrefix && /\/node_modules\//.test(normalizePath(packageRoot)))
        || (npmPrefix ? looksLikeNpmGlobal(packageRoot, { ...options, npmPrefix }) : false);
      const expectedRoot = packageName && npmPrefix ? npmGlobalPackageRoot(npmPrefix, packageName) : null;
      const expectedReal = expectedRoot ? await realpath(expectedRoot).catch(() => path.resolve(expectedRoot)) : null;
      const exactPrefix = Boolean(packageName && npmPrefix && expectedReal && samePath(packageRoot, expectedReal));
      const npmEntry = exactPrefix ? await npmEntryFor(npmPrefix) : null;
      const official = officialPackageFor(harness, packageName);
      const shared = isSystemWide(packageRoot);
      if (looksGlobal || exactPrefix) {
        let reason = null;
        if (!packageName) reason = 'package_name_unknown';
        else if (!official) reason = 'package_not_official';
        else if (!exactPrefix) reason = 'prefix_mismatch';
        else if (!npmEntry) reason = 'npm_entry_unavailable';
        else if (shared) reason = 'shared_install';
        const supported = reason === null;
        return {
          source: HARNESS_SOURCES.npmGlobal,
          sourceDetail: packageName ? `npm:${packageName}` : 'npm',
          identityRoot: packageRoot,
          entryPoints: points,
          packageName,
          packageRoot,
          packageVersion,
          npmPrefix: exactPrefix ? npmPrefix : null,
          npmEntry,
          officialPackage: official,
          adapter: supported ? 'npm' : 'none',
          supported,
          reason,
          requiresElevation: shared ? null : false,
          shared,
        };
      }
      return {
        source: HARNESS_SOURCES.sdk,
        sourceDetail: packageName ? `bundled:${packageName}` : 'bundled package',
        identityRoot: packageRoot,
        entryPoints: points,
        packageName,
        packageRoot,
        packageVersion,
        npmPrefix: null,
        npmEntry: null,
        officialPackage: official,
        adapter: 'none',
        supported: false,
        reason: 'bundled_with_host',
        requiresElevation: null,
        shared: false,
      };
    }

    const sdkBundled = /\/node_modules\/@anthropic-ai\/claude-agent-sdk/.test(normalizePath(entry));
    if (sdkBundled) {
      return {
        source: HARNESS_SOURCES.sdk,
        sourceDetail: 'Claude Agent SDK bundled binary',
        identityRoot: path.dirname(entry),
        entryPoints: [entry],
        packageName: null,
        packageRoot: null,
        packageVersion: null,
        npmPrefix: null,
        npmEntry: null,
        officialPackage: false,
        adapter: 'none',
        supported: false,
        reason: 'bundled_with_host',
        requiresElevation: null,
        shared: false,
      };
    }
    const selfUpdate = options.selfUpdate === true || options.selfUpdate?.supported === true;
    return {
      source: HARNESS_SOURCES.standalone,
      sourceDetail: selfUpdate ? 'vendor self-update' : 'standalone executable',
      identityRoot: path.dirname(entry),
      entryPoints: [entry],
      packageName: null,
      packageRoot: null,
      packageVersion: null,
      npmPrefix: null,
      npmEntry: null,
      officialPackage: false,
      adapter: selfUpdate ? 'self-update' : 'none',
      supported: selfUpdate,
      reason: selfUpdate ? null : 'no_verified_updater',
      requiresElevation: null,
      shared: false,
    };
  }

  async #candidateFor(installId) {
    if (!installId) return null;
    const state = await readJson(this.#candidatesFile(), { version: 1, installs: {} });
    return state.installs?.[installId] ?? null;
  }

  async #saveCandidate(installId, candidateVersion) {
    if (!installId) return;
    const file = this.#candidatesFile();
    const state = await readJson(file, { version: 1, installs: {} });
    state.installs ??= {};
    state.installs[installId] = {
      candidate_version: candidateVersion && VERSION_RE.test(candidateVersion) ? candidateVersion : null,
      checked_at: this.#now(),
    };
    await writeJson(file, state);
  }

  async #npmView(packageName, install = null) {
    if (this.#options.npmView) return Promise.resolve(this.#options.npmView(packageName)).catch(() => null);
    const npmEntry = install?.npmEntry ?? install?.npm_entry;
    if (!npmEntry || !(await exists(npmEntry))) return null;
    const env = await programTransferEnv(this.#stateDir, {
      ...(this.#options.env ?? process.env), npm_config_prefix: install?.npmPrefix ?? install?.npm_prefix,
    });
    const command = { file: process.execPath, args: [npmEntry, 'view', packageName, 'version', '--json'] };
    return new Promise(resolve => {
      const child = execFile(command.file, command.args, {
        env, timeout: 15000, maxBuffer: 1024 * 1024, windowsHide: true,
      }, (error, stdout) => {
        if (error) return resolve(null);
        try {
          const parsed = JSON.parse(String(stdout));
          const value = Array.isArray(parsed) ? parsed.at(-1) : parsed;
          resolve(typeof value === 'string' && VERSION_RE.test(value) ? value : null);
        } catch {
          resolve(null);
        }
      });
      child.on?.('error', () => resolve(null));
    });
  }

  /** Download only. The chosen Receiver provider, not caller-supplied package
   * names, URLs or paths, determines the source. No update job, install, service
   * restart, or global maintenance switch is involved. */
  async downloadProgram(options = {}) {
    if (!options || typeof options !== 'object' || Array.isArray(options) ||
        Object.keys(options).some(key => !['integration', 'sourceId', 'execute', 'onProgress'].includes(key)) ||
        (options.onProgress !== undefined && typeof options.onProgress !== 'function') ||
        typeof options.integration !== 'string' || !/^[a-z0-9][a-z0-9-]{0,79}$/.test(options.integration) ||
        typeof options.sourceId !== 'string' || !/^[a-z0-9][a-z0-9-]{0,79}$/.test(options.sourceId))
      throw fault('INVALID_ARGUMENT', msg('必须选择现有 Receiver 的固定下载来源。', 'Must choose a fixed download source for an existing Receiver.'), null, 400);
    const provider = programProviderForIntegration(options.integration, { platform: this.#options.platform ?? process.platform });
    if (!provider) throw fault('UNSUPPORTED_INTEGRATION', msg('当前平台没有这个已实现的 Receiver。', 'No implemented Receiver for this integration on the current platform.'), { integration: options.integration }, 400);
    const source = provider.downloads.find(item => item.id === options.sourceId);
    if (!source) throw fault('UNSUPPORTED_SOURCE', msg('所选 Receiver 没有此官方下载来源。', 'Selected Receiver has no such official download source.'), null, 400);
    if (options.execute !== true) throw fault('EXECUTION_DISABLED', msg('本次下载尚未明确确认。', 'Download has not been explicitly confirmed.'));
    const identity = { integration: provider.integration, harness: provider.harness, source_id: source.id };
    if (source.kind === 'official-page') return { ok: true, kind: source.kind, url: source.url, ...identity };

    const officialUrl = provider.downloads.find(item => item.kind === 'official-page')?.url ?? null;
    const packageName = source.package_name;
    // The provider's validated download list is authoritative here. A pinned
    // dependency may be download-only without granting npm update permission.
    const prefix = await this.#globalNpmPrefix();
    const npmEntry = await this.#localNpmEntry();
    if (!npmEntry) throw fault('NPM_ENTRY_UNAVAILABLE', msg('找不到与本机 npm 安装 prefix 对应的真实 npm 入口，请使用官方安装页。', 'Could not locate the real npm entry matching the local npm prefix; use the official download page.'), { official_url: officialUrl });
    const version = source.version ?? await this.#npmView(packageName, { npmPrefix: prefix, npmEntry });
    if (!isProgramDownloadVersion(version))
      throw fault('CANDIDATE_UNAVAILABLE', msg('无法核实官方 NPM 的精确最新版本，请稍后重试或使用官方安装页。', 'Could not verify the exact latest official npm version; retry later or use the official page.'), { official_url: officialUrl });
    if (!samePath(await this.#localNpmEntry() ?? '', npmEntry))
      throw fault('NPM_ENTRY_UNAVAILABLE', msg('npm 入口在检查版本后发生变化，请重试。', 'The npm entry changed after checking the version; try again.'), { official_url: officialUrl });

    let directory, transferStage, created = false;
    try {
      await mkdir(this.#stateDir, { recursive: true, mode: 0o700 });
      const stateRoot = await realpath(this.#stateDir);
      await secureDownloadDirectory(stateRoot);
      const downloads = path.join(stateRoot, 'downloads');
      await secureDownloadDirectory(downloads, true);
      directory = path.join(downloads, randomUUID());
      await mkdir(directory, { mode: 0o700 });
      created = true;
      await secureDownloadDirectory(directory);
      const cacheDirectory = await mkdtemp(path.join(stateRoot, 'download-cache-'));
      transferStage = { parent: stateRoot, directory: cacheDirectory, cache: path.join(cacheDirectory, 'cache') };
      await secureDownloadDirectory(cacheDirectory);
      await mkdir(transferStage.cache, { mode: 0o700 });
    } catch {
      if (created) await cleanupDownload(directory);
      await this.#cleanupStage(transferStage);
      throw fault('DOWNLOAD_STORAGE_UNAVAILABLE', msg('无法创建隔离的 Receiver 下载目录。', 'Could not create an isolated Receiver download directory.'));
    }

    try {
      const args = ['pack', `${packageName}@${version}`, '--json', '--ignore-scripts', '--pack-destination', directory,
        '--cache', transferStage.cache];
      const stdout = await trackTransferProgress(transferStage.cache, {
        phase: 'downloading', onProgress: options.onProgress, intervalMs: this.#options.transferProgressIntervalMs,
      }, async () => {
        const timeoutMs = this.#options.stageTimeoutMs ?? STAGING_TIMEOUT_MS;
        if (typeof this.#options.runner === 'function') {
          const result = await this.#options.runner({ command: 'npm', operation: 'download', file: process.execPath, args,
            npmEntry, npmPrefix: prefix, packageName, version, cwd: directory, destination: directory,
            cacheDir: transferStage.cache, timeoutMs });
          if (result?.ok === false) throw fault('DOWNLOAD_FAILED', msg('NPM 下载失败。', 'npm download failed.'), { official_url: officialUrl });
          return result?.stdout;
        }
        const env = await programTransferEnv(this.#stateDir, {
          ...(this.#options.env ?? process.env),
          npm_config_prefix: prefix, npm_config_cache: transferStage.cache, npm_config_ignore_scripts: 'true',
        });
        // The download is private as well. Allow a bounded transfer time and
        // wait for process close before deleting its temporary cache/artifact.
        const child = spawn(process.execPath, [npmEntry, ...args], {
          env, cwd: directory, windowsHide: true, stdio: ['ignore', 'pipe', 'ignore'],
        });
        let output = '', overflow = false, timedOut = false, failed = false, forceTimer;
        child.stdout.setEncoding('utf8');
        child.stdout.on('data', chunk => {
          if (overflow) return;
          if (output.length + chunk.length > 4 * 1024 * 1024) {
            overflow = true;
            child.kill('SIGTERM');
            return;
          }
          output += chunk;
        });
        const closed = new Promise(resolve => {
          child.once('error', () => { failed = true; });
          child.once('close', code => resolve(code));
        });
        const timer = setTimeout(() => {
          timedOut = true;
          child.kill('SIGTERM');
          forceTimer = setTimeout(() => child.kill('SIGKILL'), this.#options.stageTerminateGraceMs ?? 60000);
        }, timeoutMs);
        try {
          const code = await closed;
          if (code !== 0 || failed || overflow || timedOut)
            throw fault('DOWNLOAD_FAILED', msg('NPM 下载失败，请检查网络。', 'npm download failed; check network and proxy settings.'), { official_url: officialUrl });
          return output;
        } finally {
          clearTimeout(timer);
          if (forceTimer) clearTimeout(forceTimer);
        }
      });
      let result;
      try { result = typeof stdout === 'string' ? JSON.parse(stdout) : null; } catch { /* invalid verification receipt */ }
      const receipt = Array.isArray(result) && result.length === 1 ? result[0] : null;
      const filename = receipt?.filename;
      if (receipt?.name !== packageName || receipt?.version !== version || typeof filename !== 'string' ||
          !/^[A-Za-z0-9][A-Za-z0-9._+-]{0,240}\.tgz$/.test(filename) || filename !== path.basename(filename))
        throw fault('DOWNLOAD_VERIFY_FAILED', msg('NPM 下载回执的包名、版本或文件名不匹配。', 'npm download receipt package name, version, or filename mismatch.'));
      await secureDownloadDirectory(directory);
      const file = path.join(directory, filename);
      const info = await lstat(file).catch(() => null);
      const resolved = await realpath(file).catch(() => null);
      if (!info?.isFile() || info.isSymbolicLink() || info.nlink !== 1 || info.size < 1 || !resolved ||
          !inside(directory, resolved) || !samePath(resolved, file) ||
          receipt.size !== undefined && (!Number.isSafeInteger(receipt.size) || receipt.size !== info.size))
        throw fault('DOWNLOAD_VERIFY_FAILED', msg('未在隔离目录找到与 NPM 回执匹配的普通程序包文件。', 'No matching regular package archive found in isolated download directory.'));
      return { ok: true, kind: 'npm-package', ...identity, package_name: packageName, version, file_path: resolved,
        size_bytes: info.size, downloaded_at: this.#now() };
    } catch (error) {
      await cleanupDownload(directory);
      if (error instanceof HarnessUpdateError) throw error;
      throw fault('DOWNLOAD_FAILED', msg('无法完成或验证 NPM 文件下载。', 'Could not complete or verify npm download.'), { official_url: officialUrl });
    } finally {
      await this.#cleanupStage(transferStage);
    }
  }

  /**
   * Inspect one executable. Never throws for a missing entry: the caller gets an install-shaped
   * object with `error_code`, so a management page can explain what is wrong.
   */
  async inspect(options = {}) {
    return this.#inspect(options);
  }

  async #activeInstallView(record, job, running, executable) {
    const maintenance = await this.maintenanceState(record.install_id);
    const restoring = restorationPending(job);
    return {
      version: 1, harness: record.harness, display_name: programProviderForHarness(record.harness)?.display_name,
      install_id: record.install_id, source: record.source, source_detail: record.source_detail,
      identity_root: record.identity_root, launch_entry: job.launch_entry ?? record.launch_entry ?? executable,
      entry_point: record.entry_point, entry_points: record.entry_points ?? [],
      package_name: record.package_name, package_root: record.package_root, npm_prefix: record.npm_prefix,
      npm_entry: record.npm_entry, official_package: record.official_package,
      installed_version: null, probed_version: null, manifest_version: null,
      running_version: running.version ?? (await this.instances({ installId: record.install_id })).running_version ?? null,
      candidate_version: job.to_version, candidate_checked_at: null, active_job: job,
      update: {
        state: restoring ? 'restoring' : 'updating', available: false,
        supported: record.source === HARNESS_SOURCES.npmGlobal && record.official_package === true,
        adapter: record.source === HARNESS_SOURCES.npmGlobal ? 'npm' : 'none',
        reason: restoring ? 'restore_in_progress' : 'update_in_progress', requires_elevation: null,
        requires_network: !restoring, rollback: 'unavailable',
      },
      running: { ...running, maintenance: maintenance.active === true, maintenance_reason: maintenance.reason ?? null },
      receiver_instance_id: running.receiver_instance_id,
      error_code: null, checked_at: this.#now(),
    };
  }

  async #inspect(options = {}, { verifyActive = false, registrationOnly = false } = {}) {
    const harness = normalizeHarness(options.harness);
    if (this.#options.enforcePlatform === true && !programProviderForHarness(harness).platforms.includes(this.#options.platform ?? process.platform))
      throw fault('UNSUPPORTED_INTEGRATION', msg('当前平台没有这个已实现的 Receiver。', 'No implemented Receiver for this platform.'), { harness }, 400);
    const executable = typeof options.executable === 'string' ? options.executable : '';
    const running = normalizeRunning(options.running);
    const missing = code => ({
      version: 1,
      harness,
      display_name: programProviderForHarness(harness).display_name,
      install_id: null,
      source: HARNESS_SOURCES.unknown,
      source_detail: null,
      identity_root: null,
      launch_entry: cleanText(executable, 4096),
      entry_point: cleanText(executable, 4096),
      entry_points: [],
      package_name: null,
      package_root: null,
      npm_prefix: null,
      npm_entry: null,
      official_package: false,
      installed_version: null,
      probed_version: null,
      manifest_version: null,
      running_version: running.version,
      candidate_version: null,
      update: {
        state: 'unsupported', available: false, supported: false, adapter: 'none', reason: code,
        requires_elevation: null, requires_network: false, rollback: 'unavailable',
      },
      running: { ...running, maintenance: false },
      receiver_instance_id: cleanText(options.receiverInstanceId, 64),
      error_code: code,
      checked_at: this.#now(),
    });

    if (!executable || !path.isAbsolute(executable)) return missing('INVALID_EXECUTABLE');
    // npm temporarily removes/recreates the launcher. During a live update the
    // recorded lexical launcher/install identity is authoritative, not PATH and
    // not whatever realpath happens to report while npm is moving files.
    const launchEntry = path.resolve(executable);
    const activeRecord = !verifyActive ? await this.#activeRecordForEntry(harness, launchEntry) : null;
    if (activeRecord && ACTIVE_STATES.has(activeRecord.job.state))
      return this.#activeInstallView(activeRecord.record, activeRecord.job, running, launchEntry);
    const entry = await realpath(executable).catch(() => path.resolve(executable));
    const info = await stat(entry).catch(() => null);
    if (!info?.isFile()) {
      if (activeRecord) return this.#activeInstallView(activeRecord.record, activeRecord.job, running, launchEntry);
      // A broken terminal install still needs its exact installation/job history
      // visible, but this is not evidence of a runnable program or update.
      const recorded = !verifyActive ? await this.#recordedLaunch(harness, launchEntry) : null;
      if (recorded) {
        const latest = (await this.#allJobs()).find(job => job.install_id === recorded.install_id);
        return {
          ...missing('ENTRY_MISSING'), install_id: recorded.install_id, source: recorded.source,
          source_detail: recorded.source_detail, identity_root: recorded.identity_root,
          package_name: recorded.package_name, package_root: recorded.package_root,
          npm_prefix: recorded.npm_prefix, npm_entry: recorded.npm_entry, official_package: recorded.official_package,
          candidate_version: latest?.to_version ?? null,
          update: { ...missing('ENTRY_MISSING').update, state: 'unknown' },
        };
      }
      return missing('ENTRY_MISSING');
    }

    const classified = await this.#classify(harness, entry, options);
    const record = await this.#ensureRecord({ harness, entry, launchEntry, classified });
    const active = !verifyActive ? await this.#activeJobForInstall(record.install_id) : null;
    if (active) return this.#activeInstallView(record, active, running, launchEntry);
    // Startup needs only the locked install identity. Running version comes from
    // the native handshake. Public inventory and update verification still probe.
    if (registrationOnly) return { install_id: record.install_id };
    const restoring = !verifyActive ? await this.#restoringJobForInstall(record.install_id) : null;
    const probed = await this.#probe(launchEntry, options.freshProbe === true);
    const versionVerified = classified.source !== HARNESS_SOURCES.npmGlobal || Boolean(probed && classified.packageVersion && probed === classified.packageVersion);
    const installedVersion = versionVerified ? (probed ?? classified.packageVersion ?? null) : null;
    const standalone = classified.source === HARNESS_SOURCES.standalone && samePath(launchEntry, entry)
      ? programProviderForHarness(harness).standalone : null;
    const switchable = standalone?.matches(entry, installedVersion);

    const cachedCandidate = await this.#candidateFor(record.install_id);
    let candidateVersion = typeof options.candidateVersion === 'string' && VERSION_RE.test(options.candidateVersion)
      ? options.candidateVersion : (cachedCandidate?.candidate_version ?? null);
    let candidateCheckedAt = cachedCandidate?.checked_at ?? null;
    if (options.checkCandidate === true && !restoring && switchable) {
      const env = await programTransferEnv(this.#stateDir, this.#options.env);
      candidateVersion = (await standalone.release(env, this.#options.runStandalone)).version;
      candidateCheckedAt = this.#now();
      await this.#saveCandidate(record.install_id, candidateVersion);
    }
    if (options.checkCandidate === true && !restoring && classified.source === HARNESS_SOURCES.npmGlobal && classified.officialPackage && classified.packageName) {
      candidateVersion = await this.#npmView(classified.packageName, classified);
      candidateCheckedAt = this.#now();
      await this.#saveCandidate(record.install_id, candidateVersion);
    }

    const maintenance = await this.maintenanceState(record.install_id);
    let runningVersion = running.version;
    if (!runningVersion) {
      runningVersion = (await this.instances({ installId: record.install_id })).running_version ?? null;
    }
    const available = Boolean(!restoring && versionVerified && classified.supported && candidateVersion && installedVersion
      && compareVersions(candidateVersion, installedVersion) !== null
      && compareVersions(candidateVersion, installedVersion) > 0);
    let state = 'unsupported';
    let reason = classified.reason;
    if (restoring) {
      state = 'restoring';
      reason = 'restore_in_progress';
    } else if (classified.supported) {
      if (!versionVerified) {
        state = 'unknown';
        reason = 'version_unverified';
      } else if (running.busy || running.instances > 0) {
        state = 'blocked';
        reason = 'instances_running';
      } else if (candidateVersion && installedVersion && compareVersions(candidateVersion, installedVersion) > 0) {
        state = 'available';
        reason = null;
      } else if (candidateVersion && installedVersion) {
        state = 'up_to_date';
        reason = null;
      } else {
        state = 'unknown';
        reason = 'candidate_unknown';
      }
    }

    return {
      version: 1,
      harness,
      display_name: programProviderForHarness(harness).display_name,
      install_id: record.install_id,
      source: classified.source,
      source_detail: classified.sourceDetail,
      identity_root: classified.identityRoot,
      launch_entry: launchEntry,
      entry_point: entry,
      entry_points: classified.entryPoints,
      package_name: classified.packageName,
      package_root: classified.packageRoot,
      npm_prefix: classified.npmPrefix,
      npm_entry: classified.npmEntry,
      official_package: classified.officialPackage,
      installed_version: installedVersion,
      // Side-by-side upgrades require a confirmed instance switch. They never
      // authorize an in-place update through the npm job API.
      ...(switchable ? { standalone_upgrade: {
        path: launchEntry, version: installedVersion, source_id: standalone.sourceId,
        candidate_version: compareVersions(candidateVersion, installedVersion) === 1 ? candidateVersion : null,
      } } : {}),
      probed_version: probed ?? null,
      manifest_version: classified.packageVersion ?? null,
      running_version: runningVersion,
      candidate_version: restoring?.to_version ?? candidateVersion,
      candidate_checked_at: candidateCheckedAt,
      ...(restoring ? { active_job: restoring } : {}),
      update: {
        state,
        available,
        supported: classified.supported,
        adapter: classified.adapter,
        reason,
        requires_elevation: classified.requiresElevation,
        requires_network: classified.adapter === 'npm',
        rollback: 'unavailable',
      },
      running: {
        instances: running.instances,
        busy: running.busy,
        version: running.version,
        maintenance: maintenance.active === true,
        maintenance_reason: maintenance.reason ?? null,
      },
      receiver_instance_id: cleanText(options.receiverInstanceId, 64),
      error_code: null,
      checked_at: this.#now(),
    };
  }

  async #ensureRecord({ harness, entry, launchEntry, classified }) {
    const key = createHash('sha256').update(`${harness}\0${normalizePath(classified.identityRoot)}`).digest('hex').slice(0, 40);
    const file = this.#registryFile();
    const lock = await acquireFileLock(`${file}.lock`, { attempts: 8, retryMs: 50 });
    try {
      const registry = await readJson(file, { version: 1, installs: {} });
      registry.installs ??= {};
      const existing = registry.installs[key];
      const now = this.#now();
      if (existing) {
        const launchEntries = [...new Set([...(existing.launch_entries ?? []), ...(existing.launch_entry ? [existing.launch_entry] : []), launchEntry])];
        const lastSeen = Date.parse(existing.last_seen ?? '');
        const changed = existing.entry_point !== entry
          || existing.launch_entry !== launchEntry
          || JSON.stringify(existing.launch_entries ?? []) !== JSON.stringify(launchEntries)
          || existing.source !== classified.source
          || existing.package_name !== classified.packageName
          || !samePath(existing.package_root ?? '', classified.packageRoot ?? '')
          || !samePath(existing.npm_prefix ?? '', classified.npmPrefix ?? '')
          || !samePath(existing.npm_entry ?? '', classified.npmEntry ?? '')
          || JSON.stringify(existing.entry_points ?? []) !== JSON.stringify(classified.entryPoints);
        if (changed || !Number.isFinite(lastSeen) || Date.now() - lastSeen > 300000) {
          existing.last_seen = now;
          existing.entry_point = entry;
          existing.launch_entry = launchEntry;
          existing.launch_entries = launchEntries;
          existing.entry_points = classified.entryPoints;
          existing.source = classified.source;
          existing.source_detail = classified.sourceDetail;
          existing.package_name = classified.packageName;
          existing.package_root = classified.packageRoot;
          existing.npm_prefix = classified.npmPrefix;
          existing.npm_entry = classified.npmEntry;
          existing.official_package = classified.officialPackage;
          delete existing.classification;
          await writeJson(file, registry);
        }
        return existing;
      }
      const record = {
        install_id: `hi_${randomUUID()}`,
        harness,
        identity_root: classified.identityRoot,
        launch_entry: launchEntry,
        launch_entries: [launchEntry],
        entry_point: entry,
        entry_points: classified.entryPoints,
        source: classified.source,
        source_detail: classified.sourceDetail,
        package_name: classified.packageName,
        package_root: classified.packageRoot,
        npm_prefix: classified.npmPrefix,
        npm_entry: classified.npmEntry,
        official_package: classified.officialPackage,
        first_seen: now,
        last_seen: now,
      };
      registry.installs[key] = record;
      await writeJson(file, registry);
      return record;
    } finally {
      await lock?.release();
    }
  }

  async #recordByEntry(executable) {
    const [registry, entry] = await Promise.all([
      readJson(this.#registryFile(), { version: 1, installs: {} }),
      realpath(executable).catch(() => null),
    ]);
    const records = Object.values(registry.installs ?? {});
    const resolved = entry && records.find(item =>
      item?.entry_point && samePath(item.entry_point, entry)
      || Array.isArray(item?.entry_points) && item.entry_points.some(point => samePath(point, entry)));
    if (resolved) return resolved;
    // While a job owns this install, keep its stable lexical aliases usable
    // for maintenance/liveness even if npm has removed the actual entry.
    return (await this.#activeRecordForEntry(null, executable))?.record ?? null;
  }

  async #recordedLaunch(harness, executable) {
    const registry = await readJson(this.#registryFile(), { version: 1, installs: {} });
    return Object.values(registry.installs ?? {}).filter(record => record.harness === harness &&
      [record.launch_entry, record.entry_point, ...(record.launch_entries ?? []), ...(record.entry_points ?? [])]
        .some(point => point && samePath(point, executable)))
      .sort((left, right) => String(right.last_seen).localeCompare(String(left.last_seen)))[0] ?? null;
  }

  async #activeRecordForEntry(harness, executable) {
    const registry = await readJson(this.#registryFile(), { version: 1, installs: {} });
    const records = Object.values(registry.installs ?? {});
    const jobs = await this.#allJobs();
    for (const job of jobs) {
      if (!workInProgress(job) || (harness && job.harness !== harness)) continue;
      const record = records.find(item => item.install_id === job.install_id);
      if (!record) continue;
      const points = [job.launch_entry, job.entry_point, record.launch_entry, record.entry_point,
        ...(record.launch_entries ?? []), ...(record.entry_points ?? [])];
      if (points.some(point => point && samePath(point, executable))) return { record, job };
    }
    return null;
  }

  async #recordByInstallId(installId) {
    if (typeof installId !== 'string' || !installId.startsWith('hi_')) return null;
    const registry = await readJson(this.#registryFile(), { version: 1, installs: {} });
    return Object.values(registry.installs ?? {}).find(item => item?.install_id === installId) ?? null;
  }

  async #allJobs() {
    const entries = await readdir(this.#jobsDir()).catch(() => []);
    const jobs = [];
    for (const name of entries) {
      if (!JOB_FILE_RE.test(name)) continue;
      const job = await readJson(path.join(this.#jobsDir(), name));
      if (job?.job_id) jobs.push(job);
    }
    jobs.sort((left, right) => String(right.updated_at).localeCompare(String(left.updated_at)));
    return jobs;
  }

  async #findByRequestId(requestId) {
    if (!requestId) return null;
    return (await this.#allJobs()).find(job => job.request_id === requestId) ?? null;
  }

  async #activeJobForInstall(installId) {
    return (await this.#allJobs()).find(job => job.install_id === installId && ACTIVE_STATES.has(job.state)) ?? null;
  }

  async #restoringJobForInstall(installId) {
    return (await this.#allJobs()).find(job => job.install_id === installId && restorationPending(job)) ?? null;
  }

  async #saveJob(job) {
    job.updated_at = this.#now();
    if (TERMINAL_STATES.has(job.state)) job.finished_at ??= job.updated_at;
    // Progress sampling and the npm subprocess may write at the same time.
    // Serialize immutable snapshots so a later phase/PID cannot be rolled back
    // by an older progress write whose rename finishes later.
    const snapshot = structuredClone(job);
    const write = this.#chain.then(() => writeJson(this.#jobFile(snapshot.job_id), snapshot));
    this.#chain = write.catch(() => {});
    await write;
  }

  /**
   * Connector-owned liveness record. One atomic file per receiver instance, refreshed on
   * heartbeat and turn-state changes. This is the only idle signal the UI trusts.
   */
  async observeInstance(options = {}) {
    const receiverInstanceId = cleanText(options.receiverInstanceId, 128);
    if (!receiverInstanceId) throw fault('INVALID_ARGUMENT', msg('receiverInstanceId 不能为空。', 'receiverInstanceId is required.'), { field: 'receiverInstanceId' }, 400);
    const harness = normalizeHarness(options.harness);
    if (typeof options.executable !== 'string' || !path.isAbsolute(options.executable)) {
      throw fault('INVALID_ARGUMENT', msg('executable 必须是绝对路径。', 'executable must be an absolute path.'), { field: 'executable' }, 400);
    }
    let record = await this.#recordByEntry(options.executable);
    if (!record) {
      const install = await this.#inspect({ harness, executable: options.executable }, { registrationOnly: true });
      if (!install.install_id) throw fault(install.error_code ?? 'UNKNOWN_INSTALL', msg('无法识别这个安装入口。', 'Unrecognized installation entry point.'), null, 404);
      record = await this.#recordByInstallId(install.install_id);
    }
    if (!record) throw fault('UNKNOWN_INSTALL', msg('没有这个安装记录。', 'No installation record found.'), { executable: options.executable }, 404);
    const activity = ['starting', 'idle', 'responding', 'waiting', 'background', 'maintenance', 'cancelling', 'unknown'].includes(options.activity)
      ? options.activity : 'unknown';
    const entry = {
      version: 1,
      instance_id: receiverInstanceId,
      receiver_instance_id: receiverInstanceId,
      install_id: record.install_id,
      harness,
      executable: cleanText(options.executable, 4096),
      pid: Number.isSafeInteger(options.pid) && options.pid > 0 ? options.pid : null,
      started_at: cleanText(options.startedAt, 64),
      running_version: typeof options.runningVersion === 'string' && VERSION_RE.test(options.runningVersion)
        ? options.runningVersion : null,
      activity,
      busy: options.busy === true,
      queued: Number.isSafeInteger(options.queued) && options.queued > 0 ? options.queued : 0,
      background: Number.isSafeInteger(options.background) && options.background > 0 ? options.background : 0,
      waiting: Number.isSafeInteger(options.waiting) && options.waiting > 0 ? options.waiting : 0,
      stale_after_ms: Number.isSafeInteger(options.staleAfterMs) && options.staleAfterMs > 0
        ? options.staleAfterMs : (this.#options.instanceStaleMs ?? 90000),
      updated_at: this.#now(),
    };
    await writeJson(this.#instanceFile(receiverInstanceId), entry);
    return {
      ok: true,
      instance_id: receiverInstanceId,
      install_id: record.install_id,
      running_version: entry.running_version,
      updated_at: entry.updated_at,
      stale_after_ms: entry.stale_after_ms,
    };
  }

  async releaseInstance(receiverInstanceId) {
    const id = cleanText(receiverInstanceId, 128);
    if (!id) return { ok: true, released: false };
    const file = this.#instanceFile(id);
    const existing = await readJson(file);
    if (!existing) return { ok: true, released: false };
    await unlink(file).catch(() => {});
    return { ok: true, released: true };
  }

  /**
   * Aggregate live records for one physical install. `serviceStopped` must be true only when
   * the caller positively verified the service is down; absence of heartbeats is `stale`, not idle.
   */
  async instances({ installId = null, serviceStopped = false } = {}) {
    const entries = await readdir(this.#instancesDir()).catch(() => []);
    const now = Date.now();
    const rows = [];
    for (const name of entries) {
      if (!name.endsWith('.json')) continue;
      const record = await readJson(path.join(this.#instancesDir(), name));
      if (!record?.receiver_instance_id) continue;
      if (installId && record.install_id !== installId) continue;
      const updated = Date.parse(record.updated_at ?? '');
      const age = Number.isFinite(updated) ? Math.max(0, now - updated) : Number.POSITIVE_INFINITY;
      const stale = age > (record.stale_after_ms ?? 90000);
      rows.push({ ...record, age_ms: Number.isFinite(age) ? age : null, stale });
    }
    const alive = rows.filter(row => !row.stale);
    const busy = alive.some(row => row.busy === true);
    const queued = alive.reduce((sum, row) => sum + (row.queued ?? 0), 0);
    const background = alive.reduce((sum, row) => sum + (row.background ?? 0), 0);
    const waiting = alive.reduce((sum, row) => sum + (row.waiting ?? 0), 0);
    const allIdle = alive.length > 0 && alive.every(row => {
      if (row.busy === true) return false;
      if ((row.background ?? 0) > 0 || (row.waiting ?? 0) > 0) return false;
      // A Connector that has positively stopped taking new turns may keep a durable queue.
      // `maintenance` is that confirmed pause; queued items survive the stop/restart.
      if (row.activity === 'maintenance') return true;
      return (row.queued ?? 0) === 0;
    });
    const confirmedIdle = alive.length > 0 ? allIdle : serviceStopped === true;
    const latestRunningVersion = alive
      .filter(row => row.running_version)
      .sort((left, right) => String(right.updated_at).localeCompare(String(left.updated_at)))[0]?.running_version ?? null;
    return {
      install_id: installId,
      instances: rows.sort((left, right) => String(right.updated_at).localeCompare(String(left.updated_at))),
      alive: alive.length,
      stale: rows.length - alive.length,
      busy,
      queued,
      background,
      waiting,
      running_version: latestRunningVersion,
      queue_held: confirmedIdle && queued > 0,
      confirmed_idle: confirmedIdle,
    };
  }

  async jobsForInstall(installId) {
    return (await this.#allJobs())
      .filter(job => job.install_id === installId)
      .slice(0, 10);
  }

  async list(options = {}) {
    const entries = Array.isArray(options.entries) ? options.entries : [];
    const installs = [];
    const seen = new Set();
    for (const entry of entries) {
      const install = await this.inspect(entry).catch(error => ({
        version: 1, harness: entry?.harness ?? null, install_id: null,
        error_code: error?.code ?? 'INSPECT_FAILED', update: { state: 'unsupported', supported: false, reason: error?.code ?? 'INSPECT_FAILED' },
      }));
      if (install.install_id) {
        if (seen.has(install.install_id)) continue;
        seen.add(install.install_id);
      }
      installs.push(install);
    }
    for (const install of installs) {
      if (install.install_id) {
        install.jobs = await this.jobsForInstall(install.install_id);
        install.instances = await this.instances({
          installId: install.install_id,
          serviceStopped: options.serviceStopped === true,
        });
      }
    }
    return {
      version: 1,
      state_dir: this.#stateDir,
      allow_execute: await this.allowExecute(),
      installs,
      jobs: {
        active: (await this.#allJobs()).filter(workInProgress),
        recent: (await this.#allJobs()).filter(job => TERMINAL_STATES.has(job.state) && !restorationPending(job)).slice(0, 20),
      },
    };
  }

  /**
   * Refresh the available candidate for one install without creating a job. This is the only
   * method that may touch the network; `list` never does.
   */
  /** Cheap read for Connector gating: resolve a recorded executable without spawning a version probe. */
  async maintenanceStateFor({ harness, executable } = {}) {
    if (typeof executable !== 'string' || !executable) return { install_id: null, active: false, reason: null };
    const record = await this.#recordByEntry(executable);
    if (!record) return { install_id: null, active: false, reason: null };
    if (harness && record.harness !== harness) return { install_id: null, active: false, reason: null };
    return { install_id: record.install_id, ...(await this.maintenanceState(record.install_id)) };
  }

  async checkAll(options = {}) {
    const entries = Array.isArray(options.entries) ? options.entries : [];
    const results = [];
    for (const entry of entries) {
      try {
        const result = await this.check({
          ...entry,
          npmPrefix: options.npmPrefix ?? entry.npmPrefix,
          selfUpdate: options.selfUpdate ?? entry.selfUpdate,
        });
        results.push({
          target: entry.target ?? null, harness: entry.harness ?? result.install.harness ?? null,
          install_id: result.install.install_id, ok: true, install: result.install,
          ...(result.skipped ? { skipped: true, reason: result.reason } : {}),
        });
      } catch (error) {
        results.push({
          target: entry.target ?? null, harness: entry.harness ?? null,
          install_id: entry.installId ?? error?.details?.install_id ?? null,
          ok: false,
          error: { code: error?.code ?? 'CHECK_FAILED', message: cleanText(error?.message, 300) },
        });
      }
    }
    return { ok: results.every(item => item.ok), checked_at: this.#now(), results };
  }

  /**
   * Sequential batch requests. Each item is independent: a conflict on one install never marks
   * another install as failed or succeeds as a side effect.
   */
  async requestAll(options = {}) {
    const items = Array.isArray(options.items) ? options.items : [];
    const results = [];
    for (const item of items) {
      try {
        const result = await this.request({
          ...item,
          execute: options.execute,
          running: options.running ?? item.running,
          waitForIdle: options.waitForIdle === true || item.waitForIdle === true,
          runningProvider: item.runningProvider ?? options.runningProvider,
          idleTimeoutMs: item.idleTimeoutMs ?? options.idleTimeoutMs,
          wait: options.wait === true,
        });
        results.push({ install_id: item.installId ?? item.install_id ?? null, ok: true, ...result });
      } catch (error) {
        results.push({
          install_id: item.installId ?? item.install_id ?? null,
          ok: false,
          error: { code: error?.code ?? 'UPDATE_FAILED', message: cleanText(error?.message, 300), details: error?.details ?? null },
        });
      }
    }
    return { ok: results.every(item => item.ok), requested_at: this.#now(), results };
  }

  async check(options = {}) {
    let record = null;
    if (options.installId) {
      record = await this.#recordByInstallId(options.installId);
      if (!record) throw fault('UNKNOWN_INSTALL', msg('没有这个安装记录。', 'No installation record found.'), { install_id: options.installId }, 404);
    }
    const harness = options.harness ?? record?.harness;
    const executable = options.executable ?? record?.launch_entry ?? record?.entry_point;
    if (!harness || !executable) throw fault('INVALID_ARGUMENT', msg('check 需要 installId，或 harness + executable。', 'check requires installId or harness + executable.'), { field: 'installId' }, 400);
    const install = await this.inspect({
      harness,
      executable,
      running: options.running,
      receiverInstanceId: options.receiverInstanceId,
      npmPrefix: options.npmPrefix ?? record?.npm_prefix,
      selfUpdate: options.selfUpdate,
      checkCandidate: true,
      freshProbe: true,
    });
    if (!install.install_id || install.error_code) throw fault(install.error_code ?? 'CHECK_FAILED', msg('无法识别这个安装入口。', 'Unrecognized installation entry point.'), {
      executable, harness, install_id: install.install_id,
    }, 404);
    if (options.installId && install.install_id !== options.installId) {
      throw fault('ENTRY_MISMATCH', msg('入口不属于指定的安装。', 'Entry point does not belong to the specified installation.'), {
        expected: options.installId, actual: install.install_id,
      });
    }
    return {
      ok: true, install, checked_at: install.candidate_checked_at ?? this.#now(),
      ...(install.active_job ? { skipped: true, reason: install.update.reason } : {}),
    };
  }

  async allowExecute() {
    const settings = await readJson(this.#settingsFile(), { version: 1, allow_execute: false });
    return settings?.allow_execute === true;
  }

  async setAllowExecute(active, { actor = null } = {}) {
    if (typeof active !== 'boolean') throw fault('INVALID_ARGUMENT', msg('allow 必须是布尔值。', 'allow must be a boolean.'), { field: 'allow' }, 400);
    const settings = {
      version: 1,
      allow_execute: active,
      updated_at: this.#now(),
      actor: cleanText(actor, 120),
    };
    await writeJson(this.#settingsFile(), settings);
    return settings;
  }

  async maintenanceState(installId) {
    if (typeof installId !== 'string' || !installId) return { active: false, reason: null };
    const state = await readJson(this.#maintenanceFile(), { version: 1, installs: {} });
    return state.installs?.[installId] ?? { active: false, reason: null };
  }

  async maintenance({ installId, active, reason = null, receiverInstanceId = null, expectedReason } = {}) {
    if (typeof installId !== 'string' || !installId) throw fault('INVALID_ARGUMENT', msg('installId 不能为空。', 'installId is required.'), { field: 'installId' }, 400);
    if (typeof active !== 'boolean') throw fault('INVALID_ARGUMENT', msg('active 必须是布尔值。', 'active must be a boolean.'), { field: 'active' }, 400);
    return this.#mutateMaintenance(state => {
      if (expectedReason !== undefined && (state.installs[installId]?.reason ?? null) !== expectedReason) {
        throw fault('INSTALL_BUSY', msg('程序维护状态已变化。', 'Program maintenance changed.'));
      }
      if (active) {
        state.installs[installId] = {
          active: true,
          reason: cleanText(reason, 200) ?? 'maintenance',
          receiver_instance_id: cleanText(receiverInstanceId, 64),
          since: this.#now(),
        };
      } else {
        delete state.installs[installId];
      }
      return { changed: true, value: state.installs[installId] ?? { active: false, reason: null } };
    });
  }

  async #mutateMaintenance(mutate) {
    const file = this.#maintenanceFile();
    let lock;
    // Mark and clear are read/modify/write operations on one registry. Serialize
    // them so reconciliation never clears a newer or another install's flag.
    for (let attempt = 0; attempt < 40; attempt++) {
      try { lock = await acquireFileLock(`${file}.lock`); break; }
      catch (error) {
        if (error?.code !== 'INSTALL_BUSY' || attempt === 39) throw error;
        await sleep(50);
      }
    }
    try {
      const state = await readJson(file, { version: 1, installs: {} });
      state.installs ??= {};
      const result = mutate(state);
      if (result.changed) await writeJson(file, state);
      return result.value;
    } finally {
      await lock?.release();
    }
  }

  async #clearMaintenance(installId, jobId) {
    return this.#mutateMaintenance(state => {
      const current = state.installs[installId];
      if (!current?.active || current.reason !== `update:${jobId}`) return { changed: false, value: false };
      delete state.installs[installId];
      return { changed: true, value: true };
    });
  }

  #adapterFor(install) {
    if (install.update.adapter === 'npm' && install.package_name && install.npm_prefix && install.npm_entry) {
      return {
        prepare: async job => this.#stageNpmInstall(install, job),
        install: async (job, stage) => this.#runNpmInstall(install, job, stage),
        cleanup: async stage => this.#cleanupStage(stage),
      };
    }
    if (install.update.adapter === 'self-update' && typeof this.#options.selfUpdate?.run === 'function') {
      return {
        prepare: async () => {},
        install: async (job) => this.#options.selfUpdate.run({ install, job }),
      };
    }
    throw fault('UNSUPPORTED_SOURCE', msg('这个安装来源没有已验证的更新执行器。', 'This installation source has no verified update executor.'), { source: install.source });
  }

  async #verifiedNpmEntry(install, version) {
    const packageName = install.package_name;
    const prefix = install.npm_prefix;
    const npmEntry = install.npm_entry;
    if (!packageName || !PACKAGE_NAME_RE.test(packageName)
        || !officialPackageFor(install.harness, packageName)) {
      throw fault('UNSUPPORTED_SOURCE', msg('npm 包名未通过官方包名校验。', 'npm package name failed official package validation.'), {
        harness: install.harness, package_name: packageName,
      });
    }
    if (!isProgramDownloadVersion(version)) throw fault('INVALID_ARGUMENT', msg('目标版本不是有效 SemVer。', 'Target version is not valid SemVer.'), { field: 'toVersion' }, 400);
    if (!prefix || !path.isAbsolute(prefix)) throw fault('UNSUPPORTED_SOURCE', msg('npm prefix 不是绝对路径。', 'npm prefix is not an absolute path.'));
    if (!npmEntry || !path.isAbsolute(npmEntry)) throw fault('NPM_ENTRY_UNAVAILABLE', msg('找不到这个 npm prefix 对应的 npm 入口。', 'npm entry point for this npm prefix was not found.'));
    const prefixEntry = await realpath(npmEntry).catch(() => null);
    if (!prefixEntry || !(await exists(prefixEntry))) {
      throw fault('NPM_ENTRY_UNAVAILABLE', msg('这个 npm prefix 对应的 npm 入口不可用。', 'The npm entry point for this npm prefix is unavailable.'), { npm_entry: npmEntry });
    }
    if (!samePath(await npmEntryFor(prefix) ?? '', prefixEntry)) {
      throw fault('UNSUPPORTED_SOURCE', msg('npm 入口不属于所选 prefix。', 'The npm entry point does not belong to the selected prefix.'), {
        npm_prefix: prefix, npm_entry: prefixEntry,
      });
    }
    const expectedRoot = npmGlobalPackageRoot(prefix, packageName);
    const expectedReal = await realpath(expectedRoot).catch(() => path.resolve(expectedRoot));
    const actualReal = await realpath(install.package_root).catch(() => path.resolve(install.package_root));
    if (!samePath(expectedReal, actualReal)) {
      throw fault('UNSUPPORTED_SOURCE', msg('包根不属于所选 npm prefix，拒绝更新另一份安装。', 'Package root does not belong to the selected npm prefix; refusing to update a separate installation.'), {
        npm_prefix: prefix, package_root: actualReal, expected_package_root: expectedReal,
      });
    }

    return prefixEntry;
  }

  /** A manifest is not proof the actual configured CLI still works. Verify its
   * exact launcher inside this physical package and the actual --version. */
  async #verifyNpmVersion(install, prefix, launchEntry, versions = []) {
    const expectedRoot = npmGlobalPackageRoot(prefix, install.package_name);
    const canonicalPrefix = await realpath(prefix).catch(() => null);
    const root = await realpath(expectedRoot).catch(() => null);
    const entry = await realpath(launchEntry).catch(() => null);
    if (!canonicalPrefix || !root || !inside(canonicalPrefix, root) ||
        !entry || !inside(root, entry) || !(await stat(entry).catch(() => null))?.isFile())
      throw fault('ENTRY_MISSING', msg('无法在选定 npm 包根内确认实际程序入口。', 'Could not verify the actual program entry within the selected npm package root.'), { launch_entry: launchEntry });
    const manifest = await readJson(path.join(root, 'package.json'));
    if (manifest?.name !== install.package_name || !isProgramDownloadVersion(manifest?.version))
      throw fault('PACKAGE_VERIFY_FAILED', msg('实际 npm 包的名称或 manifest 版本不可验证。', 'Actual npm package name or manifest version could not be verified.'), {
        manifest_version: cleanText(manifest?.version, 128),
      });
    // The entry must be an actual declared CLI, not an unrelated leftover
    // binary under the package root or a PATH fallback to another install.
    const bins = typeof manifest.bin === 'string' ? [manifest.bin]
      : manifest.bin && typeof manifest.bin === 'object' ? Object.values(manifest.bin) : [];
    let declared = false;
    for (const value of bins) {
      if (typeof value !== 'string') continue;
      const candidate = path.resolve(root, value);
      if (!inside(root, candidate)) continue;
      const real = await realpath(candidate).catch(() => null);
      if (real && inside(root, real) && samePath(real, entry)) { declared = true; break; }
    }
    if (!declared) throw fault('ENTRY_MISMATCH', msg('配置的程序入口不是此 npm 包声明的 CLI。', 'Configured program entry is not a CLI declared by this npm package.'), {
      launch_entry: launchEntry, manifest_version: manifest.version,
    });
    const probed = await this.#probe(launchEntry, true);
    if (!probed || probed !== manifest.version || (versions.length && !versions.includes(probed)))
      throw fault('VERSION_MISMATCH', msg('实际程序版本与 npm manifest 或目标版本不一致。', 'Actual program version does not match npm manifest or target version.'), {
        expected: versions.length === 1 ? versions[0] : versions,
        actual: probed ?? null, manifest_version: manifest.version,
      });
    return {
      installed_version: probed, probed_version: probed, manifest_version: manifest.version,
      launch_entry: launchEntry, entry_point: entry, package_root: root,
    };
  }

  async #cleanupStage(stage) {
    if (!stage?.directory || !stage?.parent) return;
    try {
      await secureDownloadDirectory(stage.parent);
      await secureDownloadDirectory(stage.directory);
      if (path.dirname(stage.directory) === stage.parent && /^(update|download)-/.test(path.basename(stage.directory)))
        await rm(stage.directory, { recursive: true, force: true });
    } catch { /* Only the unique, verified stage directory is eligible for cleanup. */ }
  }

  async #stageNpmInstall(install, job) {
    const npmEntry = await this.#verifiedNpmEntry(install, job.to_version);
    const prefix = install.npm_prefix;
    const launchEntry = job.launch_entry ?? job.entry_point;
    // For a lexical launcher outside this prefix, stage the actual target's
    // relative path. A candidate that removes it cannot safely preserve that
    // external launcher's link; never follow another executable in PATH.
    let relative = inside(prefix, launchEntry) ? path.relative(prefix, launchEntry) : null;
    if (relative === null) {
      const canonical = await realpath(prefix);
      const entry = await realpath(launchEntry);
      if (inside(canonical, entry)) relative = path.relative(canonical, entry);
    }
    if (!relative || path.isAbsolute(relative)) throw fault('UNSUPPORTED_SOURCE', msg('无法在隔离 prefix 复现当前程序入口。', 'Unable to reproduce current program entrypoint in isolated prefix.'));
    let stage;
    try {
      await mkdir(this.#stateDir, { recursive: true, mode: 0o700 });
      const stateRoot = await realpath(this.#stateDir);
      const parent = path.join(stateRoot, 'staging');
      await secureDownloadDirectory(parent, true);
      const directory = await mkdtemp(path.join(parent, 'update-'));
      stage = { parent, directory, prefix: path.join(directory, 'prefix'), cache: path.join(directory, 'cache') };
      stage.launchEntry = path.join(stage.prefix, relative);
      await secureDownloadDirectory(directory);
      await mkdir(stage.prefix, { mode: 0o700 });
      await mkdir(stage.cache, { mode: 0o700 });
      await trackTransferProgress(stage.cache, {
        phase: 'staging', intervalMs: this.#options.transferProgressIntervalMs,
        onProgress: async progress => {
          job.progress = progress;
          await this.#saveJob(job);
        },
      }, () => this.#runNpmCommand(install, job, {
        operation: 'stage', npmEntry, prefix: stage.prefix, cache: stage.cache, launchEntry: stage.launchEntry,
        timeoutMs: this.#options.stageTimeoutMs ?? STAGING_TIMEOUT_MS, offline: false,
      }));
      const verified = await this.#verifyNpmVersion(install, stage.prefix, stage.launchEntry, [job.to_version]);
      job.staging_receipt = {
        package_name: install.package_name, verified_version: verified.installed_version, verified_at: this.#now(),
      };
      await this.#saveJob(job);
      return stage;
    } catch (error) {
      await this.#cleanupStage(stage);
      throw error;
    }
  }

  async #runNpmInstall(install, job, stage) {
    if (!stage || job.staging_receipt?.verified_version !== job.to_version)
      throw fault('STAGING_REQUIRED', msg('未验证隔离安装，拒绝修改真实 npm prefix。', 'Staging installation was not verified; refusing to modify live npm prefix.'));
    const npmEntry = await this.#verifiedNpmEntry(install, job.to_version);
    await this.#verifyNpmVersion(install, stage.prefix, stage.launchEntry, [job.to_version]);
    await this.#runNpmCommand(install, job, {
      operation: 'install', npmEntry, prefix: install.npm_prefix, cache: stage.cache,
      launchEntry: job.launch_entry ?? job.entry_point,
      timeoutMs: this.#options.installTimeoutMs ?? INSTALL_TIMEOUT_MS, offline: true,
    });
  }

  async #runNpmCommand(install, job, { operation, npmEntry, prefix, cache, launchEntry, timeoutMs, offline }) {
    const packageName = install.package_name, version = job.to_version;
    const args = ['install', '--global', `${packageName}@${version}`, '--prefix', prefix,
      '--cache', cache, '--no-audit', '--no-fund', ...(offline ? ['--offline'] : [])];
    if (typeof this.#options.runner === 'function') {
      const result = await this.#options.runner({
        command: 'npm', operation, file: process.execPath, args,
        npmEntry, npmPrefix: prefix, liveNpmPrefix: install.npm_prefix,
        cacheDir: cache, launchEntry, cwd: prefix, packageName, version, timeoutMs, offline,
      });
      if (result?.ok === false) {
        throw fault('RUNNER_FAILED', cleanText(result.message, 300) ?? msg('更新命令失败。', 'Update command failed.'), {
          operation, exit_code: result.code ?? null,
        });
      }
      return;
    }
    const env = await programTransferEnv(this.#stateDir, {
      ...(this.#options.env ?? process.env), npm_config_prefix: prefix,
      npm_config_cache: cache, npm_config_offline: offline ? 'true' : 'false',
    });
    // execFile's timeout destroys its streams and can resolve the error callback
    // while npm is still handling SIGTERM and rolling back its global package.
    // Request termination on timeout, but keep the job/maintenance/lock active
    // until the actual child's close event. A live install must be allowed to
    // finish rollback; only isolated staging may be forcibly terminated.
    const child = spawn(process.execPath, [npmEntry, ...args], {
      env, cwd: prefix, windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'],
    });
    // Drain without logging potentially secret-bearing npm/proxy output; close
    // also waits for inherited stdio from normal npm lifecycle children.
    child.stdout?.resume();
    child.stderr?.resume();
    const terminate = signal => { try { child.kill(signal); } catch { /* Still await close. */ } };
    let spawnError = null, timedOut = false, forceTimer = null, persistenceError = null;
    let timer = null;
    const closed = new Promise(resolve => {
      child.once('error', error => { spawnError = error; });
      child.once('close', (code, signal) => {
        if (timer) clearTimeout(timer);
        if (forceTimer) clearTimeout(forceTimer);
        resolve({ code, signal });
      });
    });
    timer = setTimeout(() => {
      timedOut = true;
      // On Windows SIGTERM behaves like a hard kill. Never abruptly kill the
      // live installer there; wait for its exit to verify a coherent result.
      if (operation === 'stage' || process.platform !== 'win32') terminate('SIGTERM');
      if (operation === 'stage') forceTimer = setTimeout(() => terminate('SIGKILL'), this.#options.stageTerminateGraceMs ?? 60000);
    }, timeoutMs);
    try {
      if (Number.isSafeInteger(child.pid)) {
        job.npm_process = { pid: child.pid, operation, started_at: this.#now() };
        try { await this.#saveJob(job); } catch (error) {
          persistenceError = error;
          if (operation === 'stage' || process.platform !== 'win32') terminate('SIGTERM');
        }
      }
      const result = await closed;
      job.npm_process = null;
      if (persistenceError) throw persistenceError;
      if (timedOut) throw fault('RUNNER_TIMEOUT', msg('npm 更新超时，已等待实际进程退出再确认安装状态。', 'npm update timed out; waited for process exit before checking install state.'), {
        operation, exit_code: result.code, signal: result.signal,
      });
      if (spawnError || result.code !== 0) throw fault('RUNNER_FAILED', msg('npm 更新命令失败。', 'npm update command failed.'), {
        operation, exit_code: result.code, signal: result.signal,
      });
    } finally {
      clearTimeout(timer);
      if (forceTimer) clearTimeout(forceTimer);
    }
  }

  /**
   * Create (or replay) one update request. The returned job is already persisted; the worker
   * continues in the background unless `wait: true`.
   */
  async request(options = {}) {
    const requestLang = currentLang(options.lang, this.#options.env);
    return runWithLang(requestLang, async () => {
    const installId = typeof options.installId === 'string' ? options.installId : '';
    const toVersion = typeof options.toVersion === 'string' ? options.toVersion.trim() : '';
    if (!installId) throw fault('INVALID_ARGUMENT', msg('installId 不能为空。', 'installId is required.'), { field: 'installId' }, 400);
    if (!isProgramDownloadVersion(toVersion)) throw fault('INVALID_ARGUMENT', msg('toVersion 不是有效 SemVer。', 'toVersion is not valid SemVer.'), { field: 'toVersion' }, 400);
    const restoreManaged = Array.isArray(options.restoreTargets);
    if (options.restoreTargets !== undefined && (!restoreManaged ||
        options.restoreTargets.some(target => typeof target !== 'string' || target.length > 160 || !TARGET_RE.test(target))))
      throw fault('INVALID_ARGUMENT', msg('restoreTargets 不是有效的接收端目标列表。', 'restoreTargets is not a valid list of receiver targets.'), { field: 'restoreTargets' }, 400);
    const restoreTargets = restoreManaged ? [...new Set(options.restoreTargets)] : [];
    const requestId = cleanText(options.requestId, 200) ?? randomUUID();

    const replay = await this.#findByRequestId(requestId);
    if (replay) return { ok: true, replay: true, job: replay };

    const record = await this.#recordByInstallId(installId);
    if (!record) throw fault('UNKNOWN_INSTALL', msg('没有这个安装记录。', 'No installation record found.'), { install_id: installId }, 404);
    // A previously observed prefix mismatch is a read-only installation, not
    // permission to retry against whatever npm prefix is now on PATH.
    if (record.source === HARNESS_SOURCES.npmGlobal &&
        (!record.npm_prefix || !record.npm_entry || record.official_package !== true))
      throw fault('UNSUPPORTED_SOURCE', msg('这个安装没有已验证的 npm prefix/包名，请重新检查。', 'This installation has no verified npm prefix/package name; check again.'), { install_id: installId });
    const active = await this.#activeJobForInstall(installId) ?? await this.#restoringJobForInstall(installId);
    if (active) {
      throw fault('INSTALL_BUSY', msg('同一安装已有进行中的更新任务或服务恢复。', 'An update or service restoration is already in progress for this installation.'), {
        install_id: installId, job_id: active.job_id, state: active.state,
      });
    }

    const install = await this.inspect({
      harness: record.harness,
      executable: options.executable ?? record.launch_entry ?? record.entry_point,
      running: options.running,
      receiverInstanceId: options.receiverInstanceId,
      candidateVersion: toVersion,
      npmPrefix: record.npm_prefix,
      freshProbe: true,
    });
    if (!install.install_id) throw fault(install.error_code ?? 'UNKNOWN_INSTALL', msg('安装入口不可用。', 'Installation entry point is unavailable.'), { install_id: installId }, 404);
    if (install.install_id !== installId) {
      throw fault('INSTALL_CHANGED', msg('安装入口已经指向另一份物理安装，请重新检查。', 'Installation entry now points to a different physical install; check again.'), {
        expected: installId, actual: install.install_id,
      });
    }
    if (!install.update.supported) {
      throw fault('UNSUPPORTED_SOURCE', msg('这个安装来源只读，不能自动更新。', 'This installation source is read-only and cannot be updated automatically.'), {
        install_id: installId, source: install.source, reason: install.update.reason,
      });
    }
    if (install.source === HARNESS_SOURCES.npmGlobal &&
        (!install.probed_version || install.probed_version !== install.manifest_version)) {
      throw fault('VERSION_UNVERIFIED', msg('无法同时确认已安装程序入口与 npm 包版本，未执行更新。', 'Could not verify both executable and npm package versions; update aborted.'), {
        install_id: installId, actual: install.probed_version, manifest_version: install.manifest_version,
      });
    }
    const busy = install.running.busy || install.running.instances > 0;
    if (busy && options.waitForIdle !== true) {
      throw fault('INSTALL_BUSY_RUNNING', msg('接收端正在运行，先停止或等待空闲。', 'Receiver is currently running; stop it or wait until idle.'), {
        install_id: installId, instances: install.running.instances,
      });
    }
    if (options.expectedInstalledVersion != null
        && String(options.expectedInstalledVersion) !== String(install.installed_version ?? '')) {
      throw fault('VERSION_CONFLICT', msg('安装版本已经变化，请重新检查。', 'Installed version changed; check again.'), {
        install_id: installId,
        expected: String(options.expectedInstalledVersion),
        actual: install.installed_version,
      });
    }
    const order = install.installed_version ? compareVersions(toVersion, install.installed_version) : null;
    if (order !== null && order <= 0) {
      return { ok: true, up_to_date: true, job: null, install };
    }

    const execute = options.execute === true || (options.execute !== false && await this.allowExecute());
    const lock = await acquireFileLock(this.#lockFile(installId));
    let job;
    try {
      // Restoration stays busy after the installer lock is released. Recheck
      // under the lock before accepting another request.
      const pending = await this.#activeJobForInstall(installId) ?? await this.#restoringJobForInstall(installId);
      if (pending) throw fault('INSTALL_BUSY', msg('同一安装已有进行中的更新任务或服务恢复。', 'An update or service restoration is already in progress for this installation.'), {
        install_id: installId, job_id: pending.job_id, state: pending.state,
      });
      job = {
        job_id: `upd_${randomUUID()}`,
        request_id: requestId,
        install_id: installId,
        harness: install.harness,
        source: install.source,
        launch_entry: install.launch_entry,
        entry_point: install.entry_point,
        from_version: install.installed_version,
        to_version: toVersion,
        expected_installed_version: options.expectedInstalledVersion ?? null,
        state: 'requested',
        execution: execute ? 'enabled' : 'dry-run',
        wait_for_idle: options.waitForIdle === true,
        idle_timeout_ms: Number.isSafeInteger(options.idleTimeoutMs) && options.idleTimeoutMs > 0
          ? options.idleTimeoutMs : 30 * 60 * 1000,
        last_checked_at: null,
        attempt: 1,
        created_at: this.#now(),
        updated_at: this.#now(),
        error: null,
        receipt: null,
        recovery: null,
        ...(restoreManaged ? {
          restore_managed: true, restore_targets: restoreTargets,
          restoration: { state: restoreTargets.length ? 'pending' : 'skipped' },
        } : {}),
      };
      await this.#saveJob(job);
      this.#locks.set(job.job_id, lock);
      const work = runWithLang(requestLang, () => this.#pump(job.job_id, {
        execute,
        running: options.running,
        waitForIdle: options.waitForIdle === true,
        runningProvider: options.runningProvider,
        idleTimeoutMs: job.idle_timeout_ms,
      })).catch(async error => {
        await runWithLang(requestLang, () => this.#fail(job.job_id, error)).catch(() => {});
      });
      this.#waiters.set(job.job_id, work);
      if (options.wait === true) await work;
      return { ok: true, job: await readJson(this.#jobFile(job.job_id), job) };
    } catch (error) {
      if (!this.#locks.has(job?.job_id)) await lock.release();
      if (job) await this.#saveJob({ ...job, state: 'failed', error: { code: error.code ?? 'UPDATE_FAILED', message: cleanText(error.message, 300) } }).catch(() => {});
      throw error;
    }
    });
  }

  #assertSameInstall(record, install) {
    if (!install?.install_id || install.install_id !== record.install_id
        || install.source !== HARNESS_SOURCES.npmGlobal
        || install.update?.supported !== true
        || install.package_name !== record.package_name
        || !samePath(install.package_root ?? '', record.package_root ?? '')
        || !samePath(install.npm_prefix ?? '', record.npm_prefix ?? '')
        || !samePath(install.npm_entry ?? '', record.npm_entry ?? '')) {
      throw fault('INSTALL_CHANGED', msg('执行前复核发现安装身份、包根或 npm prefix 已变化，已放弃更新。', 'Pre-update check detected a changed install identity, package root, or npm prefix; update aborted.'), {
        expected_install_id: record.install_id,
        actual_install_id: install?.install_id ?? null,
        expected_package_root: record.package_root,
        actual_package_root: install?.package_root ?? null,
        expected_npm_prefix: record.npm_prefix,
        actual_npm_prefix: install?.npm_prefix ?? null,
      });
    }
  }

  async #reverifyInstall(record, job, running) {
    const fresh = await this.#inspect({
      harness: record.harness,
      executable: job.launch_entry ?? job.entry_point,
      running,
      candidateVersion: job.to_version,
      npmPrefix: record.npm_prefix,
      freshProbe: true,
    }, { verifyActive: true });
    this.#assertSameInstall(record, fresh);
    if (job.from_version != null && String(fresh.probed_version ?? '') !== String(job.from_version)) {
      throw fault('VERSION_CONFLICT', msg('执行前复核发现已安装版本已经变化，请重新检查。', 'Pre-update check detected the installed version changed; check again.'), {
        expected: job.from_version, actual: fresh.probed_version ?? null,
      });
    }
    await this.#verifyNpmVersion(fresh, record.npm_prefix, job.launch_entry ?? job.entry_point, [job.from_version]);
    return fresh;
  }

  /** A failed installer may have finished a rollback, or actually installed the
   * target despite an error. Only a positively reverified original/target
   * installation may be used for restarting receiver services. */
  async #recoveryFor(record, job) {
    const launchEntry = job.launch_entry ?? job.entry_point;
    let actual = null;
    try {
      if (!record) throw fault('UNKNOWN_INSTALL', msg('没有这个安装记录。', 'No installation record found.'));
      actual = await this.#inspect({
        harness: record.harness, executable: launchEntry, npmPrefix: record.npm_prefix,
        freshProbe: true, running: { instances: 0, busy: false },
      }, { verifyActive: true });
      this.#assertSameInstall(record, actual);
      const verified = await this.#verifyNpmVersion(actual, record.npm_prefix, launchEntry);
      const safe = [job.from_version, job.to_version].includes(verified.installed_version);
      return {
        safe_to_restore: safe, installed_version: verified.installed_version, launch_entry: launchEntry,
        probed_version: verified.probed_version, manifest_version: verified.manifest_version,
        verified_at: this.#now(), code: safe ? null : 'VERSION_MISMATCH',
      };
    } catch (error) {
      return {
        safe_to_restore: false, installed_version: null, launch_entry: launchEntry,
        probed_version: actual?.probed_version ?? null, manifest_version: actual?.manifest_version ?? null,
        verified_at: this.#now(), code: error?.code ?? 'RECOVERY_UNVERIFIED',
      };
    }
  }

  #cancelFile(jobId) { return `${this.#jobFile(jobId)}.cancel`; }
  async #finishCancelled(job, record) {
    if (!await exists(this.#cancelFile(job.job_id))) return false;
    job.cancel_requested = true;
    job.recovery = await this.#recoveryFor(record, job);
    job.state = 'cancelled';
    job.error = { code: 'CANCELLED', message: msg('用户取消了更新。', 'Update cancelled by user.') };
    await this.#saveJob(job);
    return true;
  }

  async #pump(jobId, { execute, running = null, waitForIdle = false, runningProvider = null, idleTimeoutMs = 30 * 60 * 1000 }) {
    const job = await readJson(this.#jobFile(jobId));
    if (!job) return;
    const record = await this.#recordByInstallId(job.install_id);
    let adapter = null, stage = null;
    try {
      job.state = 'accepted';
      await this.#saveJob(job);
      await this.maintenance({
        installId: job.install_id, active: true, reason: `update:${job.job_id}`,
        receiverInstanceId: null,
      });
      if (await this.#finishCancelled(job, record)) return;

      job.state = 'draining';
      await this.#saveJob(job);
      if (waitForIdle) {
        const deadline = Date.now() + idleTimeoutMs;
        const pollMs = Math.min(Math.max(Number(this.#options.idlePollMs) || 5000, 500), 30000);
        while (true) {
          if (await this.#finishCancelled(job, record)) return;
          const current = typeof runningProvider === 'function'
            ? await runningProvider()
            : running;
          const idleNow = current?.confirmed_idle === true
            || (!current?.busy && !(Number(current?.instances) > 0));
          if (idleNow) break;
          if (Date.now() >= deadline) {
            await this.#block(job, 'IDLE_TIMEOUT', msg('等待空闲超时；未执行更新。', 'Timed out waiting for idle state; update was not run.'));
            return;
          }
          job.waiting_for_idle = true;
          job.last_checked_at = this.#now();
          await this.#saveJob(job);
          await sleep(pollMs);
        }
        job.waiting_for_idle = false;
        await this.#saveJob(job);
        const finalCheck = typeof runningProvider === 'function' ? await runningProvider() : running;
        const finalIdle = finalCheck?.confirmed_idle === true
          || (!finalCheck?.busy && !(Number(finalCheck?.instances) > 0));
        if (!finalIdle) {
          await this.#block(job, 'INSTALL_BUSY_RUNNING', msg('确认空闲后又有实例启动，已放弃本次更新。', 'Another instance started after idle confirmation; update aborted.'));
          return;
        }
      }
      let fresh;
      try {
        fresh = await this.#reverifyInstall(record, job, { instances: 0, busy: false });
      } catch (error) {
        await this.#block(job, error.code ?? 'INSTALL_CHANGED', error.message, error.details ?? null);
        return;
      }
      if (fresh.running.busy || fresh.running.instances > 0) {
        await this.#block(job, 'INSTALL_BUSY_RUNNING', msg('接收端仍有活跃实例，已放弃本次更新。', 'Receiver still has active instances; update aborted.'));
        return;
      }
      if (!execute) {
        await this.#block(job, 'EXECUTION_DISABLED', msg('实际维护未启用；这是 dry-run，没有执行任何更新。', 'Live maintenance is disabled; this is a dry-run and no update was applied.'));
        return;
      }
      if (await this.#finishCancelled(job, record)) return;

      job.state = 'staging';
      await this.#saveJob(job);
      adapter = this.#adapterFor(fresh ?? { update: {}, source: job.source });
      stage = await adapter.prepare(job);
      if (await this.#finishCancelled(job, record)) return;

      // Download may take many minutes. A service/user could change the live
      // installation or restart work during staging. Reconfirm both immediately
      // before touching the selected prefix.
      if (waitForIdle) {
        const current = typeof runningProvider === 'function' ? await runningProvider() : running;
        if (!(current?.confirmed_idle === true || (!current?.busy && !(Number(current?.instances) > 0)))) {
          await this.#block(job, 'INSTALL_BUSY_RUNNING', msg('隔离安装完成后发现接收端不再空闲，未修改真实安装。', 'Receiver became busy after isolated install completed; live installation was left untouched.'));
          return;
        }
      }
      try {
        await this.#reverifyInstall(record, job, { instances: 0, busy: false });
      } catch (error) {
        await this.#block(job, error.code ?? 'INSTALL_CHANGED', error.message, error.details ?? null);
        return;
      }

      job.state = 'installing';
      await this.#saveJob(job);
      // A cancellation accepted just as the staging phase ended must still
      // prevent the live command. Once installing is persisted, cancel refuses.
      if (await this.#finishCancelled(job, record)) return;
      job.live_mutation_started = true;
      await this.#saveJob(job);
      await adapter.install(job, stage);
      this.#forgetProbe(job.entry_point);
      this.#forgetProbe(job.launch_entry ?? job.entry_point);

      job.state = 'verifying';
      await this.#saveJob(job);
      const after = await this.#inspect({
        harness: record.harness, executable: job.launch_entry ?? job.entry_point, running: { instances: 0, busy: false },
        candidateVersion: job.to_version, npmPrefix: record.npm_prefix, freshProbe: true,
      }, { verifyActive: true });
      this.#assertSameInstall(record, after);
      const verified = await this.#verifyNpmVersion(after, record.npm_prefix, job.launch_entry ?? job.entry_point, [job.to_version]);

      job.state = 'succeeded';
      job.error = null;
      job.receipt = {
        installed_version: verified.installed_version,
        launch_entry: verified.launch_entry,
        running_version: null,
        verified_at: this.#now(),
        source: job.source,
        adapter: after.update.adapter,
      };
      job.recovery = {
        safe_to_restore: true, installed_version: verified.installed_version, launch_entry: verified.launch_entry,
        probed_version: verified.probed_version, manifest_version: verified.manifest_version,
        verified_at: this.#now(), code: null,
      };
      await this.#saveJob(job);
    } catch (error) {
      await this.#fail(jobId, error, job, record);
    } finally {
      try {
        await adapter?.cleanup?.(stage);
        if (job.recovery?.safe_to_restore === true)
          await this.#clearMaintenance(job.install_id, job.job_id);
        if (TERMINAL_STATES.has(job.state)) await unlink(this.#cancelFile(jobId)).catch(() => {});
      } finally {
        const lock = this.#locks.get(job.job_id);
        this.#locks.delete(job.job_id);
        await lock?.release();
        this.#waiters.delete(job.job_id);
      }
    }
  }

  async #block(job, code, message, details = null) {
    job.recovery = await this.#recoveryFor(await this.#recordByInstallId(job.install_id), job);
    job.state = 'blocked';
    job.error = { code, message: cleanText(message, 300), details };
    await this.#saveJob(job);
  }

  async #fail(jobId, error, loaded = null, record = null) {
    const job = loaded ?? await readJson(this.#jobFile(jobId));
    if (!job || TERMINAL_STATES.has(job.state)) return;
    job.recovery = await this.#recoveryFor(record ?? await this.#recordByInstallId(job.install_id), job);
    job.state = 'failed';
    job.error = {
      code: error?.code ?? 'UPDATE_FAILED',
      message: cleanText(error?.message, 300) ?? msg('更新失败。', 'Update failed.'),
      details: error?.details ?? null,
    };
    await this.#saveJob(job);
  }

  async waitFor(jobId) {
    await this.#waiters.get(jobId)?.catch(() => {});
    return readJson(this.#jobFile(jobId));
  }

  async status({ jobId = null, requestId = null } = {}) {
    let job = null;
    if (jobId) job = await readJson(this.#jobFile(jobId));
    if (!job && requestId) job = await this.#findByRequestId(cleanText(requestId, 200));
    if (!job) throw fault('JOB_NOT_FOUND', msg('没有这个更新任务。', 'Update job not found.'), { job_id: jobId, request_id: requestId }, 404);
    return { ok: true, job };
  }

  /** Persist the server-owned service recovery independently of the install
   * receipt. Repeated writes of the same restoration state are idempotent. */
  async setRestoration(jobId, value = {}) {
    if (typeof jobId !== 'string' || !JOB_FILE_RE.test(`${jobId}.json`) || !RESTORATION_STATES.has(value.state))
      throw fault('INVALID_ARGUMENT', msg('服务恢复回执无效。', 'Invalid service restoration receipt.'), null, 400);
    const lock = await acquireFileLock(`${this.#jobFile(jobId)}.restoration.lock`, { attempts: 8, retryMs: 50 });
    try {
      const job = await readJson(this.#jobFile(jobId));
      if (!job) throw fault('JOB_NOT_FOUND', msg('没有这个更新任务。', 'Update job not found.'), null, 404);
      if (!TERMINAL_STATES.has(job.state) || job.restore_managed !== true)
        throw fault('RESTORATION_UNAVAILABLE', msg('更新尚未结束或没有服务恢复授权。', 'Update has not finished or service restoration is unavailable.'));
      const restoration = { ...job.restoration, state: value.state, updated_at: this.#now() };
      if (Object.hasOwn(value, 'message')) restoration.message = cleanText(value.message, 300);
      if (Object.hasOwn(value, 'targets')) {
        if (!Array.isArray(value.targets) || value.targets.some(row =>
          typeof row?.target !== 'string' || !job.restore_targets?.includes(row.target)))
          throw fault('INVALID_ARGUMENT', msg('服务恢复目标不属于此更新任务。', 'Service restoration target does not belong to this update job.'), null, 400);
        restoration.targets = value.targets.map(row => ({
          target: row.target, state: cleanText(row.state, 64), code: cleanText(row.code, 100),
        }));
      }
      job.restoration = restoration;
      await this.#saveJob(job);
      return job;
    } finally {
      await lock.release();
    }
  }

  async cancel({ jobId } = {}) {
    if (typeof jobId !== 'string' || !JOB_FILE_RE.test(`${jobId}.json`))
      throw fault('INVALID_ARGUMENT', msg('jobId 无效。', 'Invalid jobId.'), null, 400);
    const job = await readJson(this.#jobFile(jobId));
    if (!job) throw fault('JOB_NOT_FOUND', msg('没有这个更新任务。', 'Update job not found.'), { job_id: jobId }, 404);
    if (TERMINAL_STATES.has(job.state)) throw fault('JOB_NOT_CANCELLABLE', msg('任务已经结束。', 'Job has already finished.'), { state: job.state });
    if (job.state === 'installing' || job.state === 'verifying') {
      throw fault('JOB_NOT_CANCELLABLE', msg('更新已经开始写入，不能取消。', 'Update has already started writing and cannot be cancelled.'), { state: job.state });
    }
    // A staging command owns a private prefix but must still finish/exit
    // before the worker drops its maintenance flag and install lock. Persist a
    // separate request, so concurrent progress writes cannot lose cancellation.
    await writeJson(this.#cancelFile(jobId), { requested_at: this.#now() });
    if (await this.#workerAlive(job)) return { ok: true, job: { ...job, cancel_requested: true } };
    const lock = await acquireFileLock(this.#lockFile(job.install_id)).catch(() => null);
    if (!lock) return { ok: true, job: { ...job, cancel_requested: true } };
    try {
      const latest = await readJson(this.#jobFile(jobId), job);
      if (!TERMINAL_STATES.has(latest.state)) await this.#finishCancelled(latest, await this.#recordByInstallId(latest.install_id));
      if (latest.recovery?.safe_to_restore === true) await this.#clearMaintenance(latest.install_id, latest.job_id);
      await unlink(this.#cancelFile(jobId)).catch(() => {});
      return { ok: true, job: latest };
    } finally {
      await lock.release();
    }
  }

  async #workerAlive(job) {
    if (this.#locks.has(job.job_id) || pidAlive(job.npm_process?.pid)) return true;
    const lock = await readJson(this.#lockFile(job.install_id));
    return pidAlive(lock?.owner);
  }

  /**
   * Reconcile persisted jobs after a restart. By default, in-flight install/verify jobs older
   * than `staleMs` become `failed/INTERRUPTED`; pending jobs stay queryable. `resume: true`
   * restarts pending jobs with their original execution mode.
   */
  async reconcile({ resume = false, staleMs = 10 * 60 * 1000 } = {}) {
    const all = await this.#allJobs();
    const jobs = all.filter(job => ACTIVE_STATES.has(job.state));
    const summary = { checked: jobs.length, failed: 0, resumed: 0, recovery_reverified: 0, maintenance_cleared: 0 };
    for (const job of jobs) {
      // A long download is not an interruption. Also retain the job when the
      // owner crashed but the recorded npm child still lives and may roll back.
      if (await this.#workerAlive(job)) continue;
      const age = Date.now() - Date.parse(job.updated_at ?? '');
      if (Number.isFinite(age) && age > staleMs) {
        await this.#fail(job.job_id, fault('INTERRUPTED', msg('更新过程在重启前中断，结果未知。', 'Update was interrupted before restart; outcome is unknown.')), job);
        if (job.recovery?.safe_to_restore === true) await this.#clearMaintenance(job.install_id, job.job_id);
        summary.failed++;
        continue;
      }
      if (resume && ['requested', 'accepted', 'draining', 'staging'].includes(job.state) && !this.#locks.has(job.job_id)) {
        const lock = await acquireFileLock(this.#lockFile(job.install_id)).catch(() => null);
        if (!lock) continue;
        this.#locks.set(job.job_id, lock);
        const work = this.#pump(job.job_id, {
          execute: job.execution === 'enabled', running: null,
          waitForIdle: job.wait_for_idle === true,
          idleTimeoutMs: job.idle_timeout_ms,
        }).catch(async error => {
          await this.#fail(job.job_id, error).catch(() => {});
        });
        this.#waiters.set(job.job_id, work);
        summary.resumed++;
      }
    }
    // A crash can occur after the terminal recovery receipt was written but
    // before finally cleared the job-owned maintenance flag/lock. Treat only
    // this exact managed restoration as recoverable, not a generic stale flag.
    for (const candidate of all.filter(restorationPending)) {
      const marked = await this.maintenanceState(candidate.install_id);
      if (!marked.active || marked.reason !== `update:${candidate.job_id}` || await this.#workerAlive(candidate)) continue;
      const installLock = await acquireFileLock(this.#lockFile(candidate.install_id)).catch(() => null);
      if (!installLock) continue;
      let restorationLock;
      try {
        restorationLock = await acquireFileLock(`${this.#jobFile(candidate.job_id)}.restoration.lock`).catch(() => null);
        if (!restorationLock) continue;
        const job = await readJson(this.#jobFile(candidate.job_id));
        const current = await this.maintenanceState(candidate.install_id);
        if (!restorationPending(job) || pidAlive(job.npm_process?.pid) ||
            !current.active || current.reason !== `update:${candidate.job_id}`) continue;
        job.recovery = await this.#recoveryFor(await this.#recordByInstallId(job.install_id), job);
        await this.#saveJob(job);
        summary.recovery_reverified++;
        if (job.recovery.safe_to_restore === true && await this.#clearMaintenance(job.install_id, job.job_id))
          summary.maintenance_cleared++;
      } finally {
        await restorationLock?.release();
        await installLock.release();
      }
    }
    return summary;
  }
}

export default HarnessUpdateManager;
