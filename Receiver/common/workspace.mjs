// Receiver-owned filesystem operations. The Hub supplies intent; this module verifies
// the directory on the machine which will actually run the native session.
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { access, realpath, stat } from 'node:fs/promises';
import { constants } from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const exec = promisify(execFile);
const fault = code => Object.assign(new Error(code), { code });

export function isWsl(environment = process.env, platform = process.platform) {
  return platform === 'linux' && Boolean(environment.WSL_DISTRO_NAME || environment.WSL_INTEROP || /microsoft/i.test(os.release()));
}

export function windowsDrivePath(value) {
  const match = /^\/mnt\/([a-z])(?:\/(.*))?$/i.exec(value);
  if (!match) return null;
  return `${match[1].toUpperCase()}:\\${(match[2] ?? '').replaceAll('/', '\\')}`;
}

export function mountedDrivePath(value) {
  const match = /^([a-z]):[\\/](.*)$/i.exec(value);
  return match ? `/mnt/${match[1].toLowerCase()}/${match[2].replaceAll('\\', '/')}` : null;
}

/** Reject foreign paths unless this receiver runs on the same Windows/WSL machine. */
export function workspacePath(value, { platform = process.platform, wsl = isWsl() } = {}) {
  if (typeof value !== 'string' || !value || value.length > 4096 || /[\u0000-\u001f\u007f]/.test(value)) throw fault('WORKSPACE_UNAVAILABLE');
  if (platform === 'win32') {
    const native = windowsDrivePath(value) ?? value;
    if (!path.win32.isAbsolute(native)) throw fault('WORKSPACE_UNAVAILABLE');
    return path.win32.normalize(native);
  }
  if (path.win32.isAbsolute(value) && !value.startsWith('/')) {
    const mounted = wsl ? mountedDrivePath(value) : null;
    if (!mounted) throw fault('WORKSPACE_UNSUPPORTED');
    return path.posix.normalize(mounted);
  }
  if (!path.posix.isAbsolute(value)) throw fault('WORKSPACE_UNAVAILABLE');
  return path.posix.normalize(value);
}

export async function resolveWorkspace(value, { defaultPath, windowsNative = false, platform = process.platform,
  wsl = isWsl(), translate = async directory => (await exec('wslpath', ['-w', directory], { timeout: 5000, windowsHide: true })).stdout.trim() } = {}) {
  const selected = workspacePath(value ?? defaultPath, { platform, wsl });
  let directory;
  try {
    directory = await realpath(selected);
    if (!(await stat(directory)).isDirectory()) throw fault('WORKSPACE_UNAVAILABLE');
    await access(directory, constants.R_OK | constants.X_OK);
  } catch { throw fault('WORKSPACE_UNAVAILABLE'); }
  const nativePath = windowsNative ? windowsDrivePath(directory) : directory;
  if (!nativePath) throw fault('WORKSPACE_UNSUPPORTED');
  let displayPath = platform === 'win32' ? directory : wsl ? windowsDrivePath(directory) : null;
  if (wsl && !displayPath) {
    try {
      const translated = await translate(directory);
      if (typeof translated === 'string' && path.win32.isAbsolute(translated) && !/[\u0000-\u001f\u007f]/.test(translated)) displayPath = translated;
    } catch { /* A remote/native-only directory cannot be browsed by the desktop. */ }
  }
  return { directory, nativePath, displayPath };
}

export function workspaceIntent(binding, { supportsPermissionModes = true } = {}) {
  const desired = binding.workspace;
  if (!desired || !Number.isSafeInteger(desired.generation) || desired.generation < 0 ||
      !Number.isSafeInteger(desired.history_after_event_seq) || desired.history_after_event_seq < 0) throw fault('WORKSPACE_STATE_CONFLICT');
  let permissionMode = desired.permission_mode ?? null;
  if (permissionMode !== null && !['workspace_write', 'full_access'].includes(permissionMode)) throw fault('WORKSPACE_STATE_CONFLICT');
  const explicit = desired.permission_mode_explicit;
  const permissionRevision = desired.permission_revision ?? 0;
  if (!Number.isSafeInteger(permissionRevision) || permissionRevision < 0) throw fault('WORKSPACE_STATE_CONFLICT');
  if (explicit != null && typeof explicit !== 'boolean' || explicit === true && permissionMode === null) throw fault('WORKSPACE_STATE_CONFLICT');
  if (!supportsPermissionModes && permissionMode === 'workspace_write' && explicit !== true) permissionMode = null;
  let requested = desired.requested_path;
  if (desired.generation === 0) {
    const repository = requested ?? binding.project.repository;
    // Legacy Repository is also a location description/URL, not an instruction
    // to clone or to treat a relative string as this machine's working directory.
    requested = typeof repository === 'string' && (path.win32.isAbsolute(repository) || repository.startsWith('/'))
      ? repository : null;
  }
  return { generation: desired.generation, requestId: desired.request_id ?? null, requestedPath: requested ?? null,
    historyAfterEventSeq: desired.history_after_event_seq,
    permissionMode, ...(permissionRevision > 0 ? { permissionRevision } : {}),
    ...(desired.extensions ? { extensions: structuredClone(desired.extensions) } : {}) };
}

export function sameWorkspace(saved, intent, { resumeLegacyDefault = false } = {}) {
  const desiredMode = intent.permissionMode ?? null;
  const savedMode = saved?.workspacePermissionMode ?? (resumeLegacyDefault && desiredMode === 'workspace_write' ? desiredMode : null);
  return saved?.workspaceGeneration === intent.generation && (saved.workspaceRequestId ?? null) === intent.requestId &&
    (saved.workspaceRequestedPath ?? null) === intent.requestedPath &&
    (intent.permissionRevision > 0 || savedMode === desiredMode) &&
    JSON.stringify(saved.workspaceExtensions ?? null) === JSON.stringify(intent.extensions ?? null);
}

export function workspaceFields(intent, receipt) {
  return { workspaceGeneration: intent.generation, workspaceRequestId: intent.requestId,
    workspaceRequestedPath: intent.requestedPath, workspaceReceipt: receipt,
    ...(intent.permissionMode ? { workspacePermissionMode: intent.permissionMode } : {}),
    ...(intent.extensions ? { workspaceExtensions: structuredClone(intent.extensions) } : {}) };
}

/** Best-effort identity of the Git worktree containing the actual native workspace. */
export async function gitWorktree(directory, { windowsNative = false, environment = process.env } = {}) {
  if (!directory) return null;
  try {
    // A receiver may be launched from inside another Git operation. Repository selection must
    // come from the probed directory, not inherited Git environment variables.
    const gitEnvironment = { ...environment };
    for (const key of ['GIT_DIR', 'GIT_WORK_TREE', 'GIT_COMMON_DIR', 'GIT_INDEX_FILE', 'GIT_PREFIX',
      'GIT_OBJECT_DIRECTORY', 'GIT_ALTERNATE_OBJECT_DIRECTORIES']) delete gitEnvironment[key];
    const options = { cwd: directory, timeout: 5000, windowsHide: true, env: gitEnvironment };
    const rootResult = await exec('git', ['rev-parse', '--show-toplevel'], options);
    const headResult = await exec('git', ['rev-parse', '--verify', 'HEAD'], options).catch(() => null);
    const branchResult = await exec('git', ['branch', '--show-current'], options);
    const root = await realpath(rootResult.stdout.trim());
    const head = headResult?.stdout.trim() || null;
    if (head !== null && !/^[0-9a-f]{40}(?:[0-9a-f]{24})?$/i.test(head)) return null;
    let nativePath = root;
    if (windowsNative || isWsl(environment)) {
      nativePath = windowsDrivePath(root) ?? (/^(?:[a-z]:[\\/]|\\\\)/i.test(root) ? root : null);
      if (!nativePath && isWsl(environment)) {
        const translated = await exec('wslpath', ['-w', root], { timeout: 5000, windowsHide: true });
        nativePath = translated.stdout.trim();
      }
      if (!nativePath || !path.win32.isAbsolute(nativePath)) return null;
      nativePath = path.win32.normalize(nativePath);
    }
    const branch = branchResult.stdout.trim() || null;
    if (nativePath.length > 2000 || /[\u0000-\u001f\u007f]/.test(nativePath) ||
      nativePath.split(/[\\/]/).some(part => part.replace(/[ .]+$/, '').toLowerCase() === '.harness') ||
      branch && (branch.length > 255 || /[\u0000-\u001f\u007f]/.test(branch))) return null;
    return { path: nativePath, branch, head };
  } catch {
    // A non-Git directory, an unborn HEAD or unavailable Git does not block the workspace.
    return null;
  }
}

/** Bounded, short-lived Git probes shared by workspace receipts and observed file changes. */
export class GitWorktreeProbe {
  #cache = new Map();
  #active = 0;
  #waiters = [];

  constructor({ ttlMs = 3000, maxEntries = 128, maxConcurrent = 4, maxQueued = 64,
    now = () => Date.now(), probe = gitWorktree } = {}) {
    this.ttlMs = ttlMs;
    this.maxEntries = maxEntries;
    this.maxConcurrent = maxConcurrent;
    this.maxQueued = maxQueued;
    this.now = now;
    this.probe = probe;
  }

  async #limited(operation) {
    let transferred = false;
    if (this.#active >= this.maxConcurrent) {
      if (this.#waiters.length >= this.maxQueued) return undefined;
      await new Promise(resolve => this.#waiters.push(resolve));
      transferred = true;
    }
    if (!transferred) this.#active++;
    try { return await operation(); }
    finally {
      const next = this.#waiters.shift();
      if (next) next(); // Give the queued caller this slot before a new caller may enter.
      else this.#active--;
    }
  }

  async forDirectory(directory, { fresh = false, ...options } = {}) {
    if (!directory) return null;
    const key = `${directory}\0${options.windowsNative === true}`;
    const cached = this.#cache.get(key);
    if (!fresh && cached && cached.until > this.now()) return cached.result;
    const result = this.#limited(() => this.probe(directory, options));
    this.#cache.delete(key);
    this.#cache.set(key, { until: this.now() + this.ttlMs, result });
    while (this.#cache.size > this.maxEntries) this.#cache.delete(this.#cache.keys().next().value);
    return result;
  }

  /** Resolve a changed file's containing directory; a deleted file uses its nearest existing parent. */
  async forFile(filePath, { root = null, windowsNative = false, environment = process.env } = {}) {
    if (typeof filePath !== 'string' || !filePath || filePath.length > 4096 || /[\u0000-\u001f\u007f]/.test(filePath)) return null;
    let absolute;
    if (process.platform === 'win32') {
      absolute = windowsDrivePath(filePath) ?? (/^(?:[a-z]:[\\/]|\\\\)/i.test(filePath) ? filePath : null);
      if (!absolute && !filePath.startsWith('/') && root && path.win32.isAbsolute(root))
        absolute = path.win32.resolve(root, filePath);
    } else {
      absolute = path.posix.isAbsolute(filePath) ? filePath
        : isWsl(environment) && path.win32.isAbsolute(filePath) ? mountedDrivePath(filePath) : null;
      if (!absolute && root && path.posix.isAbsolute(root) && !path.win32.isAbsolute(filePath))
        absolute = path.posix.resolve(root, filePath);
    }
    if (!absolute) return null;
    let directory = path.dirname(absolute);
    for (let depth = 0; depth < 32; depth++) {
      try {
        directory = await realpath(directory);
        if ((await stat(directory)).isDirectory()) return this.forDirectory(directory, { windowsNative, environment });
        return null;
      } catch (error) {
        if (error?.code !== 'ENOENT' && error?.code !== 'ENOTDIR') return null;
        const parent = path.dirname(directory);
        if (parent === directory) return null;
        directory = parent;
      }
    }
    return null;
  }

  /** Recheck a previously verified worktree root without needing another file event. */
  async forReportedRoot(reportedPath, { windowsNative = false, environment = process.env } = {}) {
    if (typeof reportedPath !== 'string' || !reportedPath || reportedPath.length > 2000 ||
      /[\u0000-\u001f\u007f]/.test(reportedPath)) return null;
    let local;
    if (process.platform === 'win32') {
      local = windowsDrivePath(reportedPath) ?? (/^(?:[a-z]:[\\/]|\\\\)/i.test(reportedPath) ? reportedPath : null);
    } else if (path.posix.isAbsolute(reportedPath)) local = reportedPath;
    else if (isWsl(environment)) {
      local = mountedDrivePath(reportedPath);
      if (!local && reportedPath.startsWith('\\\\')) {
        try { local = (await exec('wslpath', ['-u', reportedPath], { timeout: 5000, windowsHide: true })).stdout.trim(); }
        catch { return null; }
      }
    }
    if (!local) return null;
    try {
      const directory = await realpath(local);
      if (!(await stat(directory)).isDirectory()) return null;
      const current = await this.forDirectory(directory, { windowsNative, environment });
      if (current === undefined) return undefined; // A saturated probe queue is not evidence the worktree disappeared.
      const samePath = process.platform === 'win32' || isWsl(environment)
        ? path.win32.normalize(current?.path ?? '').toLowerCase() === path.win32.normalize(reportedPath).toLowerCase()
        : current?.path === path.posix.normalize(reportedPath);
      return samePath ? current : null;
    } catch { return null; }
  }
}

export function workspaceReceipt(intent, resolved, error = null, { windowsNative = false, environment = process.env, worktree } = {}) {
  const wsl = isWsl(environment);
  const translatedDistro = resolved?.displayPath?.match(/^\\\\wsl(?:\.localhost|\$)\\([^\\]+)\\/i)?.[1];
  return { generation: intent.generation, request_id: intent.requestId, state: error ? 'failed' : 'ready',
    actual_path: error ? null : resolved.nativePath, host_name: error ? null : os.hostname(),
    path_kind: error ? null : windowsNative || process.platform === 'win32' ? 'windows' : wsl ? 'wsl' : 'posix',
    wsl_distro: !error && wsl && !windowsNative ? environment.WSL_DISTRO_NAME ?? translatedDistro ?? null : null,
    ...(worktree !== undefined ? { worktree: error ? null : worktree } : {}),
    error_code: error ? ({ WORKSPACE_UNAVAILABLE: 'directory_unavailable', WORKSPACE_UNSUPPORTED: 'unsupported', PERMISSION_MODE_UNSUPPORTED: 'unsupported',
      WORKSPACE_STATE_CONFLICT: 'state_conflict', WORKSPACE_BUSY: 'busy' }[error.code] ?? 'native_start_failed') : null };
}
