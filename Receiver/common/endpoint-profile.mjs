// Receiver endpoint profile: the receiver-owned name, default workspace and the explicit roots
// the desktop may browse. This is separate from route/workspace receipts: the profile is stable
// for one instance, while each route reports its own actual workspace after it is applied.
import { createHash, randomUUID } from 'node:crypto';
import { execFile } from 'node:child_process';
import { constants } from 'node:fs';
import { access, lstat, mkdir, opendir, readFile, realpath, rename, stat, unlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import { isWsl, windowsDrivePath, workspacePath } from './workspace.mjs';
import { listWorkspaceDirectories, RESOURCE_MAX_ENTRIES, resolveResourceExclusions, validResourcePath } from './workspace-resources.mjs';
import { resolveMemoryRoot } from './local-collaboration-tools.mjs';
import { msg } from './locale.mjs';

const execFileAsync = promisify(execFile);
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
export const PROFILE_ROOTS_MAX = 16;
const PROFILE_PATH_MAX = 500;
const PROFILE_NAME_MAX = 64;
const DEVICE_FINGERPRINT_LABEL = 'harnesshub-workspace-device-v1';
const ENDPOINT_WAIT_MS = 8000;
const CONTROL_CHARACTER = /[\u0000-\u001f\u007f]/u;
const WINDOWS_DEVICE_NAME = /^(?:con|prn|aux|nul|conin\$|conout\$|(?:com|lpt)[1-9¹²³])$/iu;
const INVALID_WINDOWS_NAME_CHARACTER = /[\\:*?"<>|]/u;

export const ENDPOINT_SYNC_PATH = '/api/v1/receiver-endpoint/sync';
export const ENDPOINT_PROFILE_SNAPSHOT_FILE = 'endpoint-profile.json';

/** Windows MachineGuid fingerprint; WSL and every other namespace deliberately have none. */
export async function workspaceDeviceFingerprint({ platform = process.platform, exec = execFileAsync } = {}) {
  if (platform !== 'win32') return null;
  try {
    const result = await exec('reg.exe', ['query', 'HKLM\\SOFTWARE\\Microsoft\\Cryptography', '/v', 'MachineGuid'],
      { timeout: 5000, windowsHide: true });
    const output = typeof result === 'string' ? result : result?.stdout ?? '';
    const match = /^\s*MachineGuid\s+REG_SZ\s+(\S+)\s*$/im.exec(output);
    const guid = match?.[1]?.trim().toLowerCase();
    if (!guid) return null;
    return createHash('sha256').update(`${DEVICE_FINGERPRINT_LABEL}\n${guid}`).digest('hex');
  } catch {
    return null;
  }
}

function cleanName(value, fallback) {
  const text = typeof value === 'string' ? value.trim().replace(/[\u0000-\u001f\u007f]/g, '') : '';
  return (text || fallback).slice(0, PROFILE_NAME_MAX);
}

function endpointName(suggestedName, installationId) {
  const base = cleanName(suggestedName, os.hostname()) || 'receiver';
  if (typeof suggestedName === 'string' && suggestedName.trim()) return base;
  const suffix = typeof installationId === 'string'
    ? installationId.replace(/[^a-z0-9]/gi, '').slice(0, 8)
    : '';
  if (!suffix) return base;
  const tail = ` \u00b7 ${suffix}`;
  return `${base.slice(0, Math.max(0, PROFILE_NAME_MAX - tail.length))}${tail}`;
}

function pathKindOf(platform) {
  return platform === 'win32' ? 'windows' : 'posix';
}

export function pathKey(value, pathKind) {
  if (typeof value !== 'string') return null;
  if (pathKind === 'windows') {
    const slashed = value.replace(/\\/g, '/');
    let normalized;
    if (slashed === '/' || /^\/+$/.test(slashed)) {
      normalized = '/';
    } else if (/^[a-z]:\/+$/i.test(slashed)) {
      normalized = `${slashed[0]}:/`;
    } else {
      normalized = slashed.replace(/\/+$/, '');
    }
    return normalized.toLowerCase();
  }
  if (value === '/' || /^\/+$/.test(value)) return '/';
  return value.replace(/\/+$/, '');
}

export function isInsideBrowseRoots(roots, candidate, pathKind) {
  if (!Array.isArray(roots) || roots.length === 0) return false;
  const candidateKey = pathKey(candidate, pathKind);
  if (!candidateKey) return false;
  for (const root of roots) {
    const rootKey = pathKey(root, pathKind);
    if (!rootKey) continue;
    if (candidateKey === rootKey) return true;
    if (rootKey === '/' || (pathKind === 'windows' && /^[a-z]:\/$/i.test(rootKey))) {
      if (candidateKey.startsWith(rootKey)) return true;
    } else if (candidateKey.startsWith(`${rootKey}/`)) {
      return true;
    }
  }
  return false;
}

function hasPrivateHarnessSegment(value, pathKind = null) {
  const parts = pathKind === 'posix' ? value.split('/') : value.split(/[\\/]/);
  return parts.some(part => part.replace(/[ .]+$/, '').toLowerCase() === '.harness');
}

function isWindowsDevicePath(value) {
  return value.startsWith('\\\\?\\') || value.startsWith('\\\\.\\');
}

function isFullyQualifiedWindowsPath(value) {
  return /^[a-z]:[\\/]/i.test(value) || /^[\\/]{2}[^\\/]+[\\/][^\\/]+/.test(value);
}

function isWindowsDeviceName(value) {
  return WINDOWS_DEVICE_NAME.test(value.split('.')[0].trimEnd());
}

function isAbsoluteBrowsePath(value, kind) {
  if (CONTROL_CHARACTER.test(value) || /^[\\/]{2}[.?][\\/]/u.test(value) || /^\\\?\?\\/u.test(value)) return false;
  if (kind === 'posix' && value.startsWith('/')) return true;
  const windows = windowsDrivePath(value) ?? value;
  if (!isFullyQualifiedWindowsPath(windows)) return false;
  const withoutDrive = windows.replace(/^[a-z]:/iu, '');
  return withoutDrive.split(/[\\/]/u).every(part => !INVALID_WINDOWS_NAME_CHARACTER.test(part) && !isWindowsDeviceName(part));
}

function directoryError(error) {
  if (error?.code === 'ENOENT') return 'not_found';
  if (error?.code === 'ENOTDIR') return 'not_directory';
  if (error?.code === 'EACCES' || error?.code === 'EPERM') return 'permission_denied';
  return 'directory_unavailable';
}

function failedDirectory(error_code) {
  return { state: 'failed', error_code };
}

async function protectedStateRoots(stateDir, { config = {}, env = process.env,
  platform = process.platform, wsl = isWsl(env, platform) } = {}) {
  let memoryRoot = null;
  try { memoryRoot = resolveMemoryRoot(env, { platform, wsl, override: config.memoryRoot }); }
  catch { /* An invalid memory configuration does not activate a different root. */ }
  return resolveResourceExclusions([stateDir ? path.resolve(stateDir) : null, memoryRoot]);
}

function envRoots(environment) {
  const raw = environment.HARNESSHUB_BROWSE_ROOTS;
  if (typeof raw !== 'string' || !raw.trim()) return [];
  const text = raw.trim();
  if (text.startsWith('[')) {
    try {
      const parsed = JSON.parse(text);
      if (Array.isArray(parsed)) return parsed;
    } catch { /* Fall back to the path list below. */ }
  }
  return text.split(path.delimiter);
}

async function inspectRootCandidate(candidate, options) {
  if (typeof candidate !== 'string' || !candidate.trim()) return { ok: false, reason: 'invalid_path' };
  const trimmed = candidate.trim();
  if (trimmed.length > PROFILE_PATH_MAX || /[\u0000-\u001f\u007f]/u.test(trimmed) || isWindowsDevicePath(trimmed)) {
    return { ok: false, reason: 'invalid_path' };
  }
  if (hasPrivateHarnessSegment(trimmed, options.platform === 'win32' ? 'windows' : null)) return { ok: false, reason: 'private_directory' };
  let local;
  try {
    local = workspacePath(trimmed, options);
  } catch (error) {
    return { ok: false, reason: error?.code === 'WORKSPACE_UNSUPPORTED' ? 'unsupported_path_kind' : 'invalid_path' };
  }
  const kind = pathKindOf(options.platform ?? process.platform);
  if (isInsideBrowseRoots(options.stateRoots, local, kind)) return { ok: false, reason: 'private_directory' };
  try {
    const info = await lstat(local);
    if (info.isSymbolicLink()) return { ok: false, reason: 'symlink_unsupported' };
    if (!info.isDirectory()) return { ok: false, reason: 'not_directory' };
    await access(local, constants.R_OK | constants.X_OK);
    const canonical = await realpath(local);
    if (canonical.length > PROFILE_PATH_MAX) return { ok: false, reason: 'invalid_path' };
    if (hasPrivateHarnessSegment(canonical, kind) || isInsideBrowseRoots(options.stateRoots, canonical, kind)) {
      return { ok: false, reason: 'private_directory' };
    }
    return { ok: true, canonical };
  } catch (error) {
    if (error?.code === 'ENOENT') return { ok: false, reason: 'not_found' };
    if (error?.code === 'ENOTDIR') return { ok: false, reason: 'not_directory' };
    if (error?.code === 'EACCES' || error?.code === 'EPERM') return { ok: false, reason: 'permission_denied' };
    return { ok: false, reason: 'unavailable' };
  }
}

async function existingRoot(candidate, options) {
  const result = await inspectRootCandidate(candidate, options);
  return result.ok ? result.canonical : null;
}

/** Validate the optional hub.browse_roots configuration field. Paths are resolved later. */
export function normalizeConfiguredBrowseRoots(value) {
  if (value === undefined || value === null) return [];
  if (!Array.isArray(value) || value.length > PROFILE_ROOTS_MAX) {
    throw new Error(msg(
      'hub.browse_roots 必须是最多包含 16 个目录路径的数组。',
      'hub.browse_roots must be an array of at most 16 directory paths.',
    ));
  }
  const roots = value.map(item => typeof item === 'string' ? item.trim() : '');
  if (roots.some(item => !item || item.length > PROFILE_PATH_MAX || /[\u0000-\u001f\u007f]/u.test(item)
    || isWindowsDevicePath(item) || hasPrivateHarnessSegment(item)
    || (!path.isAbsolute(item) && !path.win32.isAbsolute(item)))) {
    throw new Error(msg(
      'hub.browse_roots 只能包含绝对目录路径。',
      'hub.browse_roots must contain absolute directory paths.',
    ));
  }
  return roots;
}

/** Stable CAS version for config.hub.browse_roots edits in the local management UI. */
export function configuredBrowseRootsState(config) {
  const raw = config?.hub?.browse_roots;
  let roots = [];
  let invalid = false;
  try {
    roots = normalizeConfiguredBrowseRoots(raw);
  } catch {
    invalid = true;
  }
  const version = createHash('sha256').update(JSON.stringify(raw ?? null)).digest('hex');
  return { roots, version, invalid };
}

/**
 * Inspects every root candidate in the exact same order as buildEndpointProfile, returning both
 * the canonical published list (up to 16) and per-entry drop reasons for the management UI.
 */
export async function inspectBrowseRoots({ config = {}, native = {}, env = process.env,
  platform = process.platform, wsl = isWsl(env, platform), stateDir = config.stateDir ?? null } = {}) {
  const pathKind = pathKindOf(platform);
  const options = { platform, wsl, stateRoots: await protectedStateRoots(stateDir, { config, env, platform, wsl }) };
  let defaultWorkspace = null;
  try {
    if (typeof native.workspace === 'string' && native.workspace) defaultWorkspace = workspacePath(native.workspace, options);
    if (defaultWorkspace && defaultWorkspace.length > PROFILE_PATH_MAX) defaultWorkspace = null;
  } catch { /* Fall back to the receiver's working directory below. */ }
  if (!defaultWorkspace) {
    try { defaultWorkspace = await existingRoot(process.cwd(), options); } catch { /* Keep the absolute cwd below. */ }
  }
  if (!defaultWorkspace) defaultWorkspace = path.resolve(process.cwd());

  const sources = [];
  if (defaultWorkspace) sources.push({ raw: defaultWorkspace, source: 'default_workspace' });
  const configured = Array.isArray(config.hub?.browseRoots) ? config.hub.browseRoots
    : Array.isArray(config.hub?.browse_roots) ? config.hub.browse_roots : [];
  for (const item of configured) sources.push({ raw: item, source: 'config' });
  const attachmentRoots = Array.isArray(native.attachmentReadRoots) ? native.attachmentReadRoots
    : Array.isArray(config.attachment_read_roots) ? config.attachment_read_roots : [];
  for (const item of attachmentRoots) sources.push({ raw: item, source: 'attachment_read_roots' });
  for (const item of envRoots(env)) sources.push({ raw: item, source: 'env' });

  const published = [];
  const entries = [];
  for (const candidate of sources) {
    if (typeof candidate.raw !== 'string' || !candidate.raw.trim()) continue;
    const checked = await inspectRootCandidate(candidate.raw, options);
    if (!checked.ok) {
      entries.push({ raw: candidate.raw, source: candidate.source, status: 'dropped', reason: checked.reason, canonical: null });
      continue;
    }
    if (published.some(item => pathKey(item, pathKind) === pathKey(checked.canonical, pathKind))) {
      entries.push({ raw: candidate.raw, source: candidate.source, status: 'dropped', reason: 'duplicate', canonical: checked.canonical });
      continue;
    }
    if (published.length >= PROFILE_ROOTS_MAX) {
      entries.push({ raw: candidate.raw, source: candidate.source, status: 'dropped', reason: 'limit_exceeded', canonical: checked.canonical });
      continue;
    }
    published.push(checked.canonical);
    entries.push({ raw: candidate.raw, source: candidate.source, status: 'published', reason: null, canonical: checked.canonical });
  }
  if (defaultWorkspace) {
    const canonical = published.find(item => pathKey(item, pathKind) === pathKey(defaultWorkspace, pathKind));
    if (canonical) defaultWorkspace = canonical;
  }
  return { defaultWorkspace, pathKind, published, entries, limit: PROFILE_ROOTS_MAX };
}

/**
 * Build the profile sent with every endpoint sync. `browse_roots` is a string array of canonical
 * absolute directories; the default workspace is first when it exists. Extra roots can be added
 * with HARNESSHUB_BROWSE_ROOTS (JSON array or the platform path-list separator).
 */
export async function buildEndpointProfile({ config = {}, native = {}, env = process.env,
  platform = process.platform, wsl = isWsl(env, platform), exec = execFileAsync, installationId = null,
  directoryVerify = false, stateDir = config.stateDir ?? null } = {}) {
  const inspected = await inspectBrowseRoots({ config, native, env, platform, wsl, stateDir });
  const fingerprint = await workspaceDeviceFingerprint({ platform, exec });
  const profile = {
    display_name: endpointName(config.hub?.suggestedName, installationId),
    default_workspace: inspected.defaultWorkspace,
    path_kind: inspected.pathKind,
    browse_roots: inspected.published,
  };
  if (directoryVerify) profile.supports_directory_verify = true;
  if (fingerprint) profile.device_fingerprint = fingerprint;
  return profile;
}

/**
 * Read-only directory verification for manually typed out-of-root absolute paths.
 * Never enumerates subdirectories and never writes anything (no .harness creation).
 * Checks readability and traversability (R_OK | X_OK) only — never claims writability.
 */
export async function verifyDirectoryReadOnly(rawPath, { browseRoots = [], pathKind = null, config = {}, env = process.env,
  platform = process.platform, wsl = isWsl(env, platform), windowsNative = false, absoluteBrowse = false,
  stateDir = config.stateDir ?? null, stateRoots = null } = {}) {
  const kind = pathKind === 'windows' || pathKind === 'posix' ? pathKind : pathKindOf(platform);
  if (typeof rawPath !== 'string') return failedDirectory('invalid_path');
  const selected = absoluteBrowse ? rawPath : rawPath.trim();
  if (!selected || selected.length > PROFILE_PATH_MAX || CONTROL_CHARACTER.test(selected) || isWindowsDevicePath(selected)
    || (absoluteBrowse && !isAbsoluteBrowsePath(selected, kind))) {
    return failedDirectory('invalid_path');
  }
  const rawKind = kind === 'posix' && selected.startsWith('/') ? 'posix' : 'windows';
  if (hasPrivateHarnessSegment(selected, rawKind)) {
    return failedDirectory('private_directory');
  }
  if (!path.isAbsolute(selected) && !path.win32.isAbsolute(selected)) {
    return failedDirectory('invalid_path');
  }
  let local;
  try {
    local = workspacePath(selected, { platform, wsl });
  } catch (error) {
    return failedDirectory(error?.code === 'WORKSPACE_UNSUPPORTED' ? 'unsupported_path_kind' : 'invalid_path');
  }
  stateRoots ??= await protectedStateRoots(stateDir, { config, env, platform, wsl });
  if ((rawKind === kind && isInsideBrowseRoots(stateRoots, selected, kind)) || isInsideBrowseRoots(stateRoots, local, kind)) {
    return failedDirectory('private_directory');
  }
  let canonical;
  try {
    const info = await stat(local);
    if (!info.isDirectory()) return failedDirectory('not_directory');
    canonical = await realpath(local);
    if (canonical.length > PROFILE_PATH_MAX || (absoluteBrowse && !isAbsoluteBrowsePath(canonical, kind))) {
      return failedDirectory('invalid_path');
    }
    if (hasPrivateHarnessSegment(canonical, kind) || isInsideBrowseRoots(stateRoots, canonical, kind)) {
      return failedDirectory('private_directory');
    }
    const canonicalInfo = await stat(canonical);
    if (!canonicalInfo.isDirectory()) return failedDirectory('not_directory');
    await access(canonical, constants.R_OK | constants.X_OK);
  } catch (error) {
    return failedDirectory(directoryError(error));
  }
  if (windowsNative && !windowsDrivePath(canonical)) {
    return failedDirectory('unsupported_path_kind');
  }
  return {
    state: 'ready',
    canonical_path: canonical,
    path_kind: kind,
    in_browse_roots: isInsideBrowseRoots(browseRoots, canonical, kind),
  };
}

export async function listAbsoluteReceiverDirectories(rawPath, { config = {}, env = process.env,
  stateDir = config.stateDir ?? null, ...options } = {}) {
  const stateRoots = await protectedStateRoots(stateDir, { config, env, ...options });
  const verified = await verifyDirectoryReadOnly(rawPath, { ...options, absoluteBrowse: true, stateRoots });
  if (verified.state !== 'ready') return verified;
  const { canonical_path: canonical, path_kind: kind } = verified;
  try {
    const before = await lstat(canonical, { bigint: true });
    if (!before.isDirectory() || await realpath(canonical) !== canonical) return failedDirectory('directory_unavailable');
    const directory = await opendir(canonical, { bufferSize: 128 });
    const entries = [];
    let truncated = false;
    for await (const entry of directory) {
      const name = entry.name;
      if (!entry.isDirectory() || entry.isSymbolicLink() || name.length > PROFILE_PATH_MAX || CONTROL_CHARACTER.test(name)
        || name.includes('/') || (kind === 'windows' && (INVALID_WINDOWS_NAME_CHARACTER.test(name) || isWindowsDeviceName(name)))
        || hasPrivateHarnessSegment(name, kind) || isInsideBrowseRoots(stateRoots, path.join(canonical, name), kind)) continue;
      const child = path.join(canonical, name);
      const childCanonical = await realpath(child).catch(() => null);
      if (!childCanonical || pathKey(childCanonical, kind) !== pathKey(child, kind)
        || hasPrivateHarnessSegment(childCanonical, kind) || isInsideBrowseRoots(stateRoots, childCanonical, kind)) continue;
      if (entries.length === RESOURCE_MAX_ENTRIES) {
        truncated = true;
        break;
      }
      entries.push({ name, relative_path: name });
    }
    const after = await lstat(canonical, { bigint: true });
    if (!after.isDirectory() || before.dev !== after.dev || before.ino !== after.ino || await realpath(canonical) !== canonical) {
      return failedDirectory('directory_unavailable');
    }
    entries.sort((a, b) => a.name.localeCompare(b.name));
    return { state: 'ready', canonical_path: canonical, entries, ...(truncated ? { truncated: true } : {}) };
  } catch (error) {
    return failedDirectory(directoryError(error));
  }
}

export function endpointProfileSnapshotFile(stateDir) {
  return typeof stateDir === 'string' && stateDir ? path.join(stateDir, ENDPOINT_PROFILE_SNAPSHOT_FILE) : null;
}

export async function writeEndpointProfileSnapshot(stateDir, { profile, installationId = null, instanceId = null, pid = process.pid, syncedAt = new Date().toISOString() } = {}) {
  const file = endpointProfileSnapshotFile(stateDir);
  if (!file || !profile) return;
  const payload = {
    version: 1,
    installation_id: installationId,
    receiver_instance_id: instanceId,
    pid: Number.isSafeInteger(pid) && pid > 0 ? pid : null,
    synced_at: syncedAt,
    display_name: profile.display_name,
    default_workspace: profile.default_workspace,
    path_kind: profile.path_kind,
    browse_roots: Array.isArray(profile.browse_roots) ? [...profile.browse_roots] : [],
  };
  const temp = `${file}.${randomUUID()}.tmp`;
  try {
    await mkdir(stateDir, { recursive: true, mode: 0o700 });
    await writeFile(temp, `${JSON.stringify(payload, null, 2)}\n`, { mode: 0o600, flag: 'wx' });
    await rename(temp, file);
  } catch { /* Snapshot is informational for the local management UI; never fail sync. */ }
  finally { await unlink(temp).catch(() => {}); }
}

export async function readEndpointProfileSnapshot(stateDir) {
  const file = endpointProfileSnapshotFile(stateDir);
  if (!file) return null;
  try {
    const data = JSON.parse(await readFile(file, 'utf8'));
    if (!data || data.version !== 1 || !Array.isArray(data.browse_roots)) return null;
    const browseRoots = data.browse_roots.filter(item => typeof item === 'string' && item.trim()).slice(0, PROFILE_ROOTS_MAX);
    return {
      installationId: typeof data.installation_id === 'string' ? data.installation_id : null,
      instanceId: typeof data.receiver_instance_id === 'string' ? data.receiver_instance_id : null,
      pid: Number.isSafeInteger(data.pid) && data.pid > 0 ? data.pid : null,
      syncedAt: typeof data.synced_at === 'string' ? data.synced_at : null,
      displayName: typeof data.display_name === 'string' ? data.display_name : null,
      defaultWorkspace: typeof data.default_workspace === 'string' ? data.default_workspace : null,
      pathKind: typeof data.path_kind === 'string' ? data.path_kind : null,
      browseRoots,
    };
  } catch {
    return null;
  }
}

/**
 * Synchronizes the profile after the native runtime is ready. A request may carry one browse
 * request and/or one read-only verify request and their receipts. Legacy browse receipts
 * stay inside advertised roots. Absolute browsing and waiting require independent negotiation.
 */
export class ReceiverEndpointProfileSync {
  constructor({ now = () => Date.now(), profile = null } = {}) {
    this.now = now;
    this.enabled = false;
    this.directoryVerify = false;
    this.absoluteBrowse = false;
    this.endpointWait = false;
    this.hubInstanceId = null;
    this.epoch = 0;
    this.controller = new AbortController();
    this.syncing = null;
    this.pendingReceipt = null;
    this.pendingVerifyReceipt = null;
    this.profile = profile;
    this.profilePromise = null;
    this.snapshotWrittenKey = null;
  }

  configure(enabled, hubInstanceId, { directoryVerify = false, absoluteBrowse = false, endpointWait = false } = {}) {
    const next = enabled === true;
    const nextVerify = next && directoryVerify === true;
    const nextBrowse = next && absoluteBrowse === true;
    const nextWait = next && endpointWait === true;
    const nextHub = hubInstanceId ?? null;
    if (next === this.enabled && nextVerify === this.directoryVerify && nextBrowse === this.absoluteBrowse
      && nextWait === this.endpointWait && nextHub === this.hubInstanceId) return;
    this.controller.abort();
    this.controller = new AbortController();
    this.enabled = next;
    this.directoryVerify = nextVerify;
    this.absoluteBrowse = nextBrowse;
    this.endpointWait = nextWait;
    this.hubInstanceId = nextHub;
    this.epoch++;
    this.pendingReceipt = null;
    this.pendingVerifyReceipt = null;
    this.snapshotWrittenKey = null;
  }

  async sync({ hub, store, instanceId, config = {}, native = {}, env = process.env,
    platform = process.platform, wsl = isWsl(env, platform), exec = execFileAsync, profile = null, stateDir = null } = {}) {
    if (!this.enabled || !store?.installationId || !instanceId) return;
    if (this.syncing) return this.syncing;
    const epoch = this.epoch;
    const { signal } = this.controller;
    let snapshot;
    const operation = (async () => {
      const resolvedStateDir = stateDir ?? store?.dir ?? config.stateDir ?? null;
      const baseProfile = profile ?? this.profile ?? await this.profileFor({ config, native, env, platform, wsl, exec,
        installationId: store.installationId, stateDir: resolvedStateDir });
      const current = { ...baseProfile };
      if (this.directoryVerify) current.supports_directory_verify = true;
      else delete current.supports_directory_verify;
      if (this.absoluteBrowse) current.supports_absolute_browse = true;
      else delete current.supports_absolute_browse;
      let receipt = this.pendingReceipt;
      let verifyReceipt = this.directoryVerify ? this.pendingVerifyReceipt : null;
      let worked = Boolean(receipt || verifyReceipt);
      for (let round = 0; round < 4; round++) {
        if (signal.aborted) return;
        const body = { installation_id: store.installationId, receiver_instance_id: instanceId, profile: current };
        if (receipt) body.receipt = receipt;
        if (this.directoryVerify && verifyReceipt) body.verify_receipt = verifyReceipt;
        if (round === 0 && this.endpointWait && !receipt && !verifyReceipt) body.wait_ms = ENDPOINT_WAIT_MS;
        const reply = await hub.post(ENDPOINT_SYNC_PATH, body, { signal, ...(this.endpointWait ? { retries: 0 } : {}) });
        if (signal.aborted) return;
        // Record the live published profile once per epoch/profile change so the local management UI
        // can show what this running process actually published to the Hub.
        const snapshotKey = `${epoch}:${instanceId}:${JSON.stringify(current.browse_roots ?? [])}:${current.default_workspace ?? ''}`;
        if (resolvedStateDir && this.snapshotWrittenKey !== snapshotKey) {
          this.snapshotWrittenKey = snapshotKey;
          snapshot = writeEndpointProfileSnapshot(resolvedStateDir, {
            profile: current,
            installationId: store.installationId,
            instanceId,
            syncedAt: new Date(this.now()).toISOString(),
          });
        }
        // The request is acknowledged only after the POST succeeds. A transport failure keeps
        // the receipt for the next tick instead of losing the desktop's pending request.
        receipt = null;
        verifyReceipt = null;
        this.pendingReceipt = null;
        this.pendingVerifyReceipt = null;
        const request = reply?.request;
        const verifyRequest = this.directoryVerify ? reply?.verify_request : null;
        if (!request && !verifyRequest) return worked;
        const options = { platform, wsl, config, env, stateDir: resolvedStateDir, absoluteBrowse: this.absoluteBrowse };
        if (request) {
          receipt = await this.receiptFor(request, current, options);
          if (signal.aborted) return;
          if (receipt) this.pendingReceipt = receipt;
        }
        if (verifyRequest) {
          verifyReceipt = await this.verifyReceiptFor(verifyRequest, current, { ...options, windowsNative: Boolean(native?.windows) });
          if (signal.aborted) return;
          if (verifyReceipt) this.pendingVerifyReceipt = verifyReceipt;
        }
        if (!receipt && !verifyReceipt) return worked;
        worked = true;
      }
      // More than four queued requests in one tick: keep the last receipt for the next tick.
      return worked;
    })().catch(error => {
      if (!signal.aborted) throw error;
    }).finally(async () => { await snapshot; });
    this.syncing = operation;
    try { return await operation; } finally { if (this.syncing === operation) this.syncing = null; }
  }

  async profileFor({ config, native, env, platform, wsl, exec, installationId, stateDir }) {
    if (this.profile) return this.profile;
    if (!this.profilePromise) {
      this.profilePromise = buildEndpointProfile({ config, native, env, platform, wsl, exec, installationId, stateDir });
    }
    try {
      this.profile = await this.profilePromise;
      return this.profile;
    } catch (error) {
      this.profilePromise = null;
      throw error;
    }
  }

  async receiptFor(request, profile, { config = {}, env = process.env, platform = process.platform,
    wsl = isWsl(env, platform), stateDir = config.stateDir ?? null, absoluteBrowse = false } = {}) {
    const requestId = request?.request_id;
    if (typeof requestId !== 'string' || !UUID.test(requestId)) return null;
    if (!Number.isFinite(Date.parse(request?.expires_at)) || Date.parse(request.expires_at) <= this.now()) {
      return { request_id: requestId, state: 'failed', error_code: 'stale' };
    }
    const kind = profile?.path_kind === 'windows' ? 'windows' : 'posix';
    if (request.absolute_path != null) {
      if (!absoluteBrowse) return { request_id: requestId, ...failedDirectory('forbidden') };
      if (request.root !== '' || request.relative_path !== '') return { request_id: requestId, ...failedDirectory('invalid_path') };
      const result = await listAbsoluteReceiverDirectories(request.absolute_path, { pathKind: kind, platform, wsl, stateDir, config, env });
      return { request_id: requestId, ...(Date.parse(request.expires_at) <= this.now() ? failedDirectory('stale') : result) };
    }
    const requestedRoot = request?.root;
    if (typeof requestedRoot !== 'string' || !requestedRoot || requestedRoot.length > PROFILE_PATH_MAX
      || (!path.isAbsolute(requestedRoot) && !path.win32.isAbsolute(requestedRoot))) {
      return { request_id: requestId, state: 'failed', error_code: 'forbidden' };
    }
    const root = Array.isArray(profile?.browse_roots)
      ? profile.browse_roots.find(item => pathKey(item, kind) === pathKey(requestedRoot, kind))
      : null;
    if (!root) return { request_id: requestId, state: 'failed', error_code: 'forbidden' };
    const relative = request?.relative_path ?? '';
    if (typeof relative !== 'string' || relative.length > PROFILE_PATH_MAX || !validResourcePath(relative)) {
      return { request_id: requestId, state: 'failed', error_code: 'invalid_path' };
    }
    const excludedRoots = await protectedStateRoots(stateDir, { config, env, platform, wsl });
    const result = await listWorkspaceDirectories(root, relative, { excludedRoots });
    if (result.state !== 'ready') {
      return { request_id: requestId, state: 'failed', error_code: result.error_code ?? 'unavailable' };
    }
    const entries = result.entries.filter(entry => entry.relative_path.length <= PROFILE_PATH_MAX);
    return { request_id: requestId, state: 'ready', entries,
      ...(result.truncated ? { truncated: true } : {}) };
  }

  async verifyReceiptFor(request, profile, { config = {}, env = process.env, platform = process.platform,
    wsl = isWsl(env, platform), stateDir = config.stateDir ?? null, windowsNative = false } = {}) {
    const requestId = request?.request_id;
    if (typeof requestId !== 'string' || !UUID.test(requestId)) return null;
    if (!Number.isFinite(Date.parse(request?.expires_at)) || Date.parse(request.expires_at) <= this.now()) {
      return { request_id: requestId, state: 'failed', error_code: 'stale' };
    }
    const kind = profile?.path_kind === 'windows' ? 'windows' : 'posix';
    const result = await verifyDirectoryReadOnly(request?.path, {
      browseRoots: Array.isArray(profile?.browse_roots) ? profile.browse_roots : [],
      pathKind: kind,
      platform,
      wsl,
      config,
      env,
      stateDir,
      windowsNative,
    });
    return { request_id: requestId, ...result };
  }
}
