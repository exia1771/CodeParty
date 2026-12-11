// Local attachment bridge for HarnessHub receivers.
//
// The receiver owns this process, so it can read the Harness host's files and write a real local
// cache. Uploads send bytes from an immutable outbox snapshot, and downloads use the authenticated
// per-attachment route. The project/membership/workspace come from the receiver's binding.
import { createHash, randomUUID } from 'node:crypto';
import { lstat, mkdir, open, readFile, readdir, realpath, rename, rm, unlink } from 'node:fs/promises';
import { constants as fsConstants } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { HubClient, HubError } from './hub/http.mjs';
import { readAttachmentPermissionMode } from './attachment-permission-state.mjs';
import { isSingleLinkFile } from './public-file.mjs';
import { callMemoryTool, EXTENSION_ACTIVATION_TOOLS, isExtensionActivationTool, isMemoryTool, MEMORY_TOOLS, memoryToolsFor, readLocalContext, recordExtensionActivationRequest, WEB_ARTIFACT_TOOLS } from './local-collaboration-tools.mjs';
import { readMemorySettings } from './memory-settings.mjs';
import { startCliSession } from './cli-session.mjs';
import { WebArtifactError, webArtifactPublish, webArtifactReceive } from './web-artifacts.mjs';
import { BROWSER_PREVIEW_TOOLS, WEB_DRAFT_TOOLS, isBrowserPreviewTool, isWebDraftTool, callBrowserPreviewTool, closeBrowserPreviews, closeWebDraftForArtifact } from './browser-preview.mjs';

export const LOCAL_SERVER_NAME = 'harnesshub_local';
export const LOCAL_SERVER_VERSION = '1.0.0';
export const ATTACHMENT_CACHE_TTL_MS = 7 * 24 * 60 * 60 * 1000;
export const SNAPSHOT_TTL_MS = 30 * 24 * 60 * 60 * 1000;
export const TOMBSTONE_TTL_MS = 365 * 24 * 60 * 60 * 1000;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const MAX_FILES = 12;
// Services that predate limits.attachments_per_message published the old wire limit.
const LEGACY_MAX_FILES = 4;
const HARD_MAX_BYTES = 10 * 1024 * 1024;
const INLINE_BODY_LIMIT = 64 * 1024 * 1024;
const STAGING_THRESHOLD = 48 * 1024 * 1024;
const UPLOAD_ATTEMPTS = 3;
const COPY_BUFFER_BYTES = 64 * 1024;
const CALL_TIMEOUT_MS = 60_000;
const METADATA_TIMEOUT_MS = 2_000;
const IMAGE_TYPES = new Map([
  ['image/png', 'png'], ['image/jpeg', 'jpg'], ['image/gif', 'gif'], ['image/webp', 'webp'], ['image/bmp', 'bmp'],
]);
const EXTENSION_TYPES = new Map([
  ['.pdf', 'application/pdf'], ['.txt', 'text/plain'], ['.md', 'text/markdown'], ['.markdown', 'text/markdown'],
  ['.json', 'application/json'], ['.zip', 'application/zip'], ['.csv', 'text/csv'], ['.log', 'text/plain'],
  ['.yaml', 'application/yaml'], ['.yml', 'application/yaml'], ['.html', 'text/html'], ['.htm', 'text/html'],
  ['.hhweb', 'application/vnd.harnesshub.web-artifact+json'],
  ['.xml', 'application/xml'], ['.png', 'image/png'], ['.jpg', 'image/jpeg'], ['.jpeg', 'image/jpeg'],
  ['.gif', 'image/gif'], ['.webp', 'image/webp'], ['.bmp', 'image/bmp'],
]);
const DENY_SEGMENTS = new Set(['.ssh', '.gnupg', '.aws', '.harness', '.git', 'connector-state']);
const DENY_NAMES = new Set(['access-token', 'token.env', 'auth.json', 'credentials', 'credentials.json',
  'id_rsa', 'id_ed25519', '.env']);
const DENY_ROOTS = process.platform === 'win32'
  ? ['C:\\Windows\\System32\\config']
  : ['/proc', '/sys', '/dev', '/etc'];

export class BridgeError extends Error {
  constructor(code, message, details = {}) {
    super(message);
    this.name = 'BridgeError';
    this.code = code;
    this.details = details;
  }
}

function checkCancelled(signal) {
  if (!signal?.aborted) return;
  throw signal.reason instanceof BridgeError ? signal.reason
    : new BridgeError('REQUEST_CANCELLED', '附件操作已取消；发送结果未确认时，重试必须沿用同一 client_message_id。');
}

/** Bound even local filesystem waits; the operation still checks cancellation before any upload. */
async function waitForOperation(operation, signal) {
  if (signal.aborted) {
    void Promise.resolve(operation).catch(() => {});
    checkCancelled(signal);
  }
  let abort;
  const cancelled = new Promise((_, reject) => {
    abort = () => { try { checkCancelled(signal); } catch (error) { reject(error); } };
    signal.addEventListener('abort', abort, { once: true });
  });
  try { return await Promise.race([operation, cancelled]); }
  finally { signal.removeEventListener('abort', abort); }
}

const hasOwn = (value, key) => Object.prototype.hasOwnProperty.call(value, key);

const visibleAscii = value => typeof value === 'string' && value.length > 0 && value.length <= 200
  && [...value].every(char => char >= '\x21' && char <= '\x7e');

const uniqueMention = value => Array.isArray(value) && value.every(item => typeof item === 'string' && UUID.test(item));

/** WSL/Linux receivers accept Windows absolute paths by mapping the drive; Windows does the reverse. */
export function normalizeLocalPath(value) {
  if (typeof value !== 'string' || !value || value.includes('\0')) throw new BridgeError('INVALID_ARGUMENT', 'A file path is required.');
  if (process.platform === 'win32') {
    const mapped = /^\/mnt\/([a-zA-Z])\/(.*)$/.exec(value);
    if (mapped) return `${mapped[1].toUpperCase()}:\\${mapped[2].replaceAll('/', '\\')}`;
    return value;
  }
  const windows = /^([a-zA-Z]):[\\/](.*)$/.exec(value);
  if (windows) return `/mnt/${windows[1].toLowerCase()}/${windows[2].replaceAll('\\', '/')}`;
  return value.replaceAll('\\', '/');
}

function inside(root, candidate) {
  const relative = path.relative(root, candidate);
  return relative === '' || (!relative.startsWith(`..${path.sep}`) && relative !== '..' && !path.isAbsolute(relative));
}

function samePath(left, right) {
  const normalize = value => process.platform === 'win32' ? value.toLowerCase() : value;
  return normalize(path.resolve(left)) === normalize(path.resolve(right));
}

function sameFileIdentity(left, right) {
  return left.ino === right.ino && (process.platform === 'win32' || left.dev === right.dev);
}

function parseRoots(raw) {
  if (raw == null || raw === '') return [];
  let parsed;
  try { parsed = JSON.parse(raw); }
  catch { throw new BridgeError('CONFIG_INVALID', 'HARNESSHUB_READ_ROOTS must be a JSON array.'); }
  if (!Array.isArray(parsed) || parsed.some(item => typeof item !== 'string')) {
    throw new BridgeError('CONFIG_INVALID', 'HARNESSHUB_READ_ROOTS must hold absolute paths.');
  }
  return parsed.map(item => {
    const mapped = normalizeLocalPath(item);
    if (!path.isAbsolute(mapped)) throw new BridgeError('CONFIG_INVALID', 'HARNESSHUB_READ_ROOTS must hold absolute paths.');
    return path.normalize(mapped);
  });
}

function tokenPath(env) {
  if (env.HARNESSHUB_TOKEN_FILE) return env.HARNESSHUB_TOKEN_FILE;
  if (env.HARNESSHUB_STATE_DIR) return path.join(env.HARNESSHUB_STATE_DIR, 'access-token');
  return null;
}

async function credential(env) {
  const direct = typeof env.HARNESSHUB_TOKEN === 'string' && env.HARNESSHUB_TOKEN.trim()
    ? env.HARNESSHUB_TOKEN.trim()
    : typeof env.HARNESSHUB_LOCAL_TOKEN === 'string' && env.HARNESSHUB_LOCAL_TOKEN.trim() ? env.HARNESSHUB_LOCAL_TOKEN.trim() : null;
  if (direct) return direct;
  const file = tokenPath(env);
  if (!file) throw new BridgeError('NOT_BOUND', 'HARNESSHUB_TOKEN or a token file is required.');
  try {
    const value = (await readFile(file, 'utf8')).trim();
    if (!value) throw new Error('empty');
    return value;
  } catch {
    throw new BridgeError('NOT_BOUND', 'The local receiver token file could not be read.');
  }
}

/** Validate and freeze the bridge's binding. The model never supplies these values. */
export async function resolveBridgeConfig(env = process.env, { cwd = process.cwd() } = {}) {
  const baseUrl = String(env.HARNESSHUB_BASE_URL ?? '').trim().replace(/\/$/, '');
  if (!/^https?:\/\//i.test(baseUrl)) throw new BridgeError('NOT_BOUND', 'HARNESSHUB_BASE_URL is not configured.');
  const projectId = String(env.HARNESSHUB_PROJECT_ID ?? '').trim();
  const membershipId = String(env.HARNESSHUB_MEMBERSHIP_ID ?? '').trim();
  if (!UUID.test(projectId) || !UUID.test(membershipId)) throw new BridgeError('NOT_BOUND', 'The current project and membership are not bound.');
  const workspace = env.HARNESSHUB_WORKSPACE ? path.normalize(normalizeLocalPath(env.HARNESSHUB_WORKSPACE)) : path.normalize(cwd);
  if (!path.isAbsolute(workspace)) throw new BridgeError('CONFIG_INVALID', 'HARNESSHUB_WORKSPACE must be absolute.');
  const stateDir = env.HARNESSHUB_STATE_DIR ? path.normalize(normalizeLocalPath(env.HARNESSHUB_STATE_DIR)) : null;
  const cacheDir = path.normalize(env.HARNESSHUB_CACHE_DIR
    ? normalizeLocalPath(env.HARNESSHUB_CACHE_DIR)
    : path.join(stateDir ?? os.tmpdir(), 'harnesshub-attachment-cache'));
  if (!path.isAbsolute(cacheDir)) throw new BridgeError('CONFIG_INVALID', 'HARNESSHUB_CACHE_DIR must be absolute.');
  const permissionMode = env.HARNESSHUB_PERMISSION_MODE === 'full_access' ? 'full_access' : 'workspace_write';
  const permissionStatePath = env.HARNESSHUB_PERMISSION_STATE_PATH
    ? path.normalize(normalizeLocalPath(env.HARNESSHUB_PERMISSION_STATE_PATH)) : null;
  if (permissionStatePath && (!stateDir || !path.isAbsolute(permissionStatePath) || !inside(stateDir, permissionStatePath)))
    throw new BridgeError('CONFIG_INVALID', 'The permission state must be inside the receiver state directory.');
  const readRoots = parseRoots(env.HARNESSHUB_READ_ROOTS);
  const harnessRoots = parseRoots(env.HARNESSHUB_HARNESS_ROOTS);
  return {
    baseUrl, projectId, membershipId, workspace, stateDir, cacheDir, permissionMode, permissionStatePath, readRoots, harnessRoots,
    localContext: readLocalContext(env, projectId, membershipId),
    token: await credential(env),
    cacheTtlMs: ATTACHMENT_CACHE_TTL_MS,
    snapshotTtlMs: SNAPSHOT_TTL_MS,
    tombstoneTtlMs: TOMBSTONE_TTL_MS,
  };
}

export async function createAttachmentBridge(env = process.env, { hub = null, cwd = process.cwd(), signal } = {}) {
  checkCancelled(signal);
  const config = await resolveBridgeConfig(env, { cwd });
  const client = hub ?? new HubClient({ baseUrl: config.baseUrl, token: config.token });
  checkCancelled(signal);
  const meta = await client.meta({ signal });
  await client.loadContractVersion({ signal, meta });
  checkCancelled(signal);
  const limits = meta?.limits ?? {};
  const attachmentBytes = Math.min(Number(limits.attachment_bytes) || HARD_MAX_BYTES, HARD_MAX_BYTES);
  const publishedFiles = Number(limits.attachments_per_message);
  // A missing/zero field is an older Hub, whose wire limit was 4; never trust a value above this build's ceiling.
  const perMessage = Number.isFinite(publishedFiles) && publishedFiles > 0 ? publishedFiles : LEGACY_MAX_FILES;
  config.maxAttachmentBytes = Math.max(1, attachmentBytes);
  config.maxFiles = Math.min(Math.max(1, Math.floor(perMessage)), MAX_FILES);
  config.maxInlineAttachmentBytes = publishedLimit(limits.inline_attachment_bytes, config.maxAttachmentBytes, HARD_MAX_BYTES);
  config.inlineBodyLimit = publishedLimit(limits.command_body_bytes, INLINE_BODY_LIMIT, INLINE_BODY_LIMIT);
  config.contractVersion = meta?.contract_version ?? meta?.ContractVersion ?? '1.0';
  config.staging = meta?.entries?.attachment_staging === true ? {
    maxFiles: publishedLimit(limits.staged_attachments_per_message, config.maxFiles, MAX_FILES),
    maxBytes: publishedLimit(limits.staged_attachment_bytes, config.maxAttachmentBytes, HARD_MAX_BYTES),
    maxTotalBytes: publishedLimit(limits.staged_total_bytes, MAX_FILES * HARD_MAX_BYTES, MAX_FILES * HARD_MAX_BYTES),
  } : null;
  config.protocolSupport = Array.isArray(meta?.protocol_support) ? meta.protocol_support : [];
  return { config, hub: client, meta };
}

function publishedLimit(value, fallback, ceiling) {
  return Number.isSafeInteger(value) && value > 0 ? Math.min(value, ceiling) : fallback;
}

function safeName(value, fallback = 'attachment') {
  const base = path.basename(String(value ?? '')).replace(/[\u0000-\u001f\u007f]/g, '').trim();
  const cleaned = base.replace(/[^\w.\- ()\u4e00-\u9fff]/g, '_').replace(/^\.+$/, '');
  return (cleaned || fallback).slice(0, 160);
}

function detectImage(bytes) {
  if (!Buffer.isBuffer(bytes) || bytes.length < 4) return null;
  if (bytes.length >= 8 && bytes.subarray(0, 8).equals(Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]))) return 'image/png';
  if (bytes[0] === 0xff && bytes[1] === 0xd8 && bytes[2] === 0xff) return 'image/jpeg';
  if (bytes.subarray(0, 6).toString('ascii') === 'GIF87a' || bytes.subarray(0, 6).toString('ascii') === 'GIF89a') return 'image/gif';
  if (bytes.subarray(0, 4).toString('ascii') === 'RIFF' && bytes.length >= 12 && bytes.subarray(8, 12).toString('ascii') === 'WEBP') return 'image/webp';
  if (bytes[0] === 0x42 && bytes[1] === 0x4d) return 'image/bmp';
  return null;
}

function mediaTypeFor(name, bytes) {
  // Only magic bytes may declare an image. A .png suffix on non-image bytes is still a file;
  // otherwise the local receipt would say image while the Hub stores it as a file.
  const image = detectImage(bytes);
  if (image) return image;
  const mapped = EXTENSION_TYPES.get(path.extname(name).toLowerCase());
  return mapped && !mapped.startsWith('image/') ? mapped : 'application/octet-stream';
}

function kindFor(mediaType) {
  return IMAGE_TYPES.has(mediaType) ? 'image' : 'file';
}

function hash(bytes) {
  return createHash('sha256').update(bytes).digest('hex');
}

function denied(candidate, config) {
  const resolved = path.normalize(candidate);
  if (config.stateDir && inside(path.normalize(config.stateDir), resolved)) return true;
  if (config.cacheDir && inside(path.normalize(config.cacheDir), resolved)) return true;
  if (config.localContext?.memoryRoot && inside(path.normalize(config.localContext.memoryRoot), resolved)) return true;
  const segments = resolved.split(/[\\/]+/).filter(Boolean);
  if (segments.some(segment => DENY_SEGMENTS.has(segment.toLowerCase()))) return true;
  if (DENY_NAMES.has(path.basename(resolved).toLowerCase())) return true;
  return DENY_ROOTS.some(root => inside(path.normalize(root), resolved));
}

/**
 * Walk every component and refuse a symbolic link / junction at any level. Cache paths can be
 * pre-planted by another local process, so checking only the final path is not enough.
 */
async function walkComponents(absolute, { linkCode = 'CACHE_PATH_DENIED', missingCode = 'CACHE_PATH_DENIED' } = {}) {
  const root = path.parse(absolute).root;
  let current = root;
  for (const part of absolute.slice(root.length).split(path.sep).filter(Boolean)) {
    current = path.join(current, part);
    let info;
    try { info = await lstat(current); }
    catch { throw new BridgeError(missingCode, `Path component does not exist: ${path.basename(absolute)}`); }
    if (info.isSymbolicLink()) throw new BridgeError(linkCode, 'Path contains a symbolic link or junction.');
  }
  return await lstat(absolute);
}

async function assertRegularFile(absolute) {
  const info = await walkComponents(absolute, { linkCode: 'ATTACHMENT_PATH_DENIED', missingCode: 'ATTACHMENT_NOT_FOUND' });
  if (!info.isFile()) throw new BridgeError('ATTACHMENT_NOT_FILE', `Attachment is not a regular file: ${path.basename(absolute)}`);
  if (!isSingleLinkFile(info)) throw new BridgeError('ATTACHMENT_PATH_DENIED', 'Attachment source must be an independent regular file.');
  if (info.size <= 0) throw new BridgeError('ATTACHMENT_EMPTY', `Attachment is empty: ${path.basename(absolute)}`);
  return info;
}

/** Create (if needed) and verify a cache directory; return its real path. */
async function secureDirectory(directory, root = null) {
  const absolute = path.normalize(directory);
  await mkdir(absolute, { recursive: true, mode: 0o700 });
  await walkComponents(absolute, { linkCode: 'CACHE_PATH_DENIED', missingCode: 'CACHE_PATH_DENIED' });
  const real = await realpath(absolute);
  if (!samePath(real, absolute)) throw new BridgeError('CACHE_PATH_DENIED', 'The cache directory resolves through a link.');
  if (root && !inside(root, real)) throw new BridgeError('CACHE_PATH_DENIED', 'The cache path leaves the configured cache root.');
  return real;
}

export async function secureAttachmentCache(config) {
  const root = await secureDirectory(config.cacheDir);
  await secureDirectory(path.join(root, 'attachments'), root);
  await secureDirectory(path.join(root, 'outbox'), root);
  await secureDirectory(path.join(root, 'outbox-tombstones'), root);
  return root;
}

/** Inspect the opened file under the bound read roots and recheck the permission after reading. */
async function withAttachmentSource(input, config, read) {
  if (typeof input !== 'string' || !input.trim()) throw new BridgeError('INVALID_ARGUMENT', 'Each path must be a non-empty string.');
  const mapped = normalizeLocalPath(input);
  const absolute = path.normalize(path.isAbsolute(mapped) ? mapped : path.resolve(config.workspace, mapped));
  if (!path.isAbsolute(absolute)) throw new BridgeError('ATTACHMENT_PATH_DENIED', 'Relative attachment paths need an absolute workspace.');
  const roots = [config.workspace, ...config.readRoots, ...config.harnessRoots];
  const permissionMode = config.permissionStatePath
    ? await readAttachmentPermissionMode(config.permissionStatePath) : config.permissionMode;
  if (permissionMode === 'full_access') roots.push(path.parse(absolute).root);
  const realRoots = [];
  for (const root of roots) {
    try { realRoots.push(await realpath(path.normalize(root))); } catch { /* a missing optional root is ignored */ }
  }
  const info = await assertRegularFile(absolute);
  let real;
  try { real = await realpath(absolute); }
  catch { throw new BridgeError('ATTACHMENT_NOT_FOUND', `Attachment path does not exist: ${path.basename(absolute)}`); }
  if (!samePath(real, absolute) || denied(real, config) || denied(absolute, config)) throw new BridgeError('ATTACHMENT_PATH_DENIED', 'Attachment path is outside the allowed roots.');
  if (!realRoots.some(root => inside(root, real))) throw new BridgeError('ATTACHMENT_PATH_DENIED', 'Attachment path is outside the allowed roots.');
  if (info.size > config.maxAttachmentBytes) {
    throw new BridgeError('ATTACHMENT_TOO_LARGE', `Attachment exceeds the ${config.maxAttachmentBytes} byte limit.`,
      { limit_bytes: config.maxAttachmentBytes, byte_size: info.size });
  }
  // Re-check the size on the open descriptor and read at most limit+1: an lstat followed by an
  // unbounded readFile would load a file that grew after the check.
  let handle;
  try {
    handle = await open(real, fsConstants.O_RDONLY | (fsConstants.O_NOFOLLOW ?? 0));
  } catch (error) {
    if (error.code === 'ELOOP') throw new BridgeError('ATTACHMENT_PATH_DENIED', 'Attachment path is a symbolic link.');
    throw new BridgeError('ATTACHMENT_NOT_FOUND', `Attachment path could not be opened: ${path.basename(absolute)}`);
  }
  try {
    const opened = await handle.stat();
    if (!opened.isFile()) throw new BridgeError('ATTACHMENT_NOT_FILE', `Attachment is not a regular file: ${path.basename(absolute)}`);
    if (!isSingleLinkFile(opened) || !sameFileIdentity(info, opened))
      throw new BridgeError('ATTACHMENT_PATH_DENIED', 'Attachment source identity is not independently verified.');
    if (opened.size <= 0) throw new BridgeError('ATTACHMENT_EMPTY', `Attachment is empty: ${path.basename(absolute)}`);
    if (opened.size > config.maxAttachmentBytes) {
      throw new BridgeError('ATTACHMENT_TOO_LARGE', `Attachment exceeds the ${config.maxAttachmentBytes} byte limit.`,
        { limit_bytes: config.maxAttachmentBytes, byte_size: opened.size });
    }
    const captured = await read(handle, opened.size);
    const after = await handle.stat();
    const finalPath = await assertRegularFile(absolute);
    if (!isSingleLinkFile(after) || !sameFileIdentity(opened, after) || !sameFileIdentity(opened, finalPath)
      || !samePath(await realpath(absolute), real))
      throw new BridgeError('ATTACHMENT_PATH_DENIED', 'Attachment source identity changed during capture.');
    if (permissionMode === 'full_access' && config.permissionStatePath &&
      await readAttachmentPermissionMode(config.permissionStatePath) !== 'full_access' &&
      !await Promise.all([config.workspace, ...config.readRoots, ...config.harnessRoots].map(root =>
        realpath(root).then(value => inside(value, real), () => false))).then(values => values.some(Boolean)))
      throw new BridgeError('ATTACHMENT_PATH_DENIED', 'Attachment access changed while the file was being read.');
    const name = safeName(normalizeLocalPath(input));
    const mediaType = mediaTypeFor(name, captured.prefix);
    return { input, absolute, real, name, media_type: mediaType, kind: kindFor(mediaType),
      byte_size: opened.size, sha256: captured.sha256, ...(captured.bytes ? { bytes: captured.bytes } : {}) };
  } finally {
    await handle.close().catch(() => {});
  }
}

/** Read one source file inside the configured workspace/roots. */
export async function readAttachmentSource(input, config) {
  return await withAttachmentSource(input, config, async (handle, size) => {
    const buffer = Buffer.alloc(size + 1);
    const { bytesRead } = await handle.read(buffer, 0, buffer.length, 0);
    if (bytesRead > config.maxAttachmentBytes)
      throw new BridgeError('ATTACHMENT_TOO_LARGE', `Attachment exceeds the ${config.maxAttachmentBytes} byte limit.`,
        { limit_bytes: config.maxAttachmentBytes, byte_size: bytesRead });
    if (bytesRead !== size) throw new BridgeError('ATTACHMENT_CHANGED', 'Attachment changed while it was being read.');
    const bytes = buffer.subarray(0, bytesRead);
    return { bytes, prefix: bytes, sha256: hash(bytes) };
  });
}

async function copyAttachmentSource(input, config, target, signal) {
  return await withAttachmentSource(input, config, async (source, size) => {
    const destination = await open(target, 'wx', 0o600);
    try {
      const buffer = Buffer.allocUnsafe(COPY_BUFFER_BYTES);
      const prefix = Buffer.alloc(Math.min(12, size));
      const digest = createHash('sha256');
      let written = 0;
      for (;;) {
        checkCancelled(signal);
        // Read one byte beyond the recorded length to detect a source that grew during the copy.
        const { bytesRead } = await source.read(buffer, 0, Math.min(buffer.length, size - written + 1), written);
        if (bytesRead === 0) break;
        if (written + bytesRead > size) throw new BridgeError('ATTACHMENT_CHANGED', 'Attachment grew during capture.');
        const chunk = buffer.subarray(0, bytesRead);
        if (written < prefix.length) chunk.copy(prefix, written);
        digest.update(chunk);
        await destination.writeFile(chunk);
        written += bytesRead;
      }
      if (written !== size) throw new BridgeError('ATTACHMENT_CHANGED', 'Attachment was truncated during capture.');
      await destination.sync();
      return { prefix, sha256: digest.digest('hex') };
    } finally {
      await destination.close();
    }
  });
}

async function writeAtomic(file, bytes, { root = null, mode = 0o600 } = {}) {
  const parent = await secureDirectory(path.dirname(file), root);
  const target = path.join(parent, path.basename(file));
  if (root && !inside(root, target)) throw new BridgeError('CACHE_PATH_DENIED', 'The target leaves the cache root.');
  const existing = await lstat(target).catch(() => null);
  if (existing?.isSymbolicLink()) throw new BridgeError('CACHE_PATH_DENIED', 'The target is a symbolic link.');
  if (existing && !existing.isFile()) throw new BridgeError('CACHE_PATH_DENIED', 'The target is not a regular file.');
  const temporary = `${target}.${randomUUID()}.tmp`;
  let handle;
  try {
    handle = await open(temporary, fsConstants.O_WRONLY | fsConstants.O_CREAT | fsConstants.O_EXCL, mode);
    await handle.writeFile(bytes);
    await handle.sync();
    await handle.close();
    handle = null;
    try { await rename(temporary, target); }
    catch (error) {
      if (error.code !== 'EEXIST' && error.code !== 'EPERM' && error.code !== 'ENOTEMPTY') throw error;
      if ((await lstat(target).catch(() => null))?.isSymbolicLink()) throw new BridgeError('CACHE_PATH_DENIED', 'The target is a symbolic link.');
      await rm(target, { force: true });
      await rename(temporary, target);
    }
  } finally {
    if (handle) await handle.close().catch(() => {});
    await unlink(temporary).catch(() => {});
  }
}

async function prune(root, ttlMs, cacheRoot, limit = 500) {
  let info;
  try { info = await lstat(root); } catch { return; }
  if (info.isSymbolicLink() || !info.isDirectory()) throw new BridgeError('CACHE_PATH_DENIED', 'The cache subdirectory is not a real directory.');
  await walkComponents(root, { linkCode: 'CACHE_PATH_DENIED', missingCode: 'CACHE_PATH_DENIED' });
  if (!inside(cacheRoot, await realpath(root))) throw new BridgeError('CACHE_PATH_DENIED', 'The cache subdirectory leaves the cache root.');
  let entries;
  try { entries = await readdir(root, { withFileTypes: true }); } catch { return; }
  const cutoff = Date.now() - ttlMs;
  let seen = 0;
  for (const entry of entries) {
    if (++seen > limit) return;
    const target = path.join(root, entry.name);
    let targetInfo;
    try { targetInfo = await lstat(target); } catch { continue; }
    if (targetInfo.mtimeMs >= cutoff) continue;
    if (targetInfo.isSymbolicLink()) { await unlink(target).catch(() => {}); continue; }
    if (targetInfo.isDirectory()) await rm(target, { recursive: true, force: true }).catch(() => {});
    else await unlink(target).catch(() => {});
  }
}

/** Creates and verifies the cache root, then prunes old snapshots/cache entries. */
export async function pruneAttachmentCache(config) {
  const cache = await secureAttachmentCache(config);
  await Promise.all([
    prune(path.join(cache, 'attachments'), config.cacheTtlMs, cache),
    prune(path.join(cache, 'outbox'), config.snapshotTtlMs, cache),
    prune(path.join(cache, 'outbox-tombstones'), config.tombstoneTtlMs, cache),
  ]);
  return cache;
}

function snapshotRefs(args) {
  return {
    project_id: args.projectId, membership_id: args.membershipId,
    body: String(args.body ?? ''),
    parent_message_id: args.parentMessageId ?? null,
    task_id: args.taskId ?? null,
    mentions: args.mentions ?? [],
    source_inputs: args.sourceInputs ?? [],
  };
}

function snapshotFingerprint(args) {
  return hash(Buffer.from(JSON.stringify(snapshotRefs(args))));
}

function snapshotFiles(directory, manifest) {
  return { directory, manifest, attachments: manifest.attachments.map((item, index) => ({
    ...item, file: path.join(directory, `${index}.bin`),
  })) };
}

async function withSnapshotFile(item, read) {
  const before = await walkComponents(item.file, { linkCode: 'CACHE_PATH_DENIED', missingCode: 'SNAPSHOT_MISSING' });
  if (!isSingleLinkFile(before)) throw new BridgeError('SNAPSHOT_CORRUPT', '附件快照不是可独立验证的普通文件。');
  let handle;
  try { handle = await open(item.file, fsConstants.O_RDONLY | (fsConstants.O_NOFOLLOW ?? 0)); }
  catch { throw new BridgeError('SNAPSHOT_MISSING', '附件快照不可读。'); }
  try {
    const info = await handle.stat();
    if (!isSingleLinkFile(info) || !sameFileIdentity(before, info) || info.size !== item.byte_size)
      throw new BridgeError('SNAPSHOT_CORRUPT', '附件快照大小或类型与清单不符。');
    return await read(handle);
  } finally {
    await handle.close();
  }
}

async function verifySnapshotFile(item, signal) {
  await withSnapshotFile(item, async handle => {
    const digest = createHash('sha256');
    const stream = handle.createReadStream({ start: 0, end: item.byte_size, autoClose: false, signal });
    for await (const chunk of stream) digest.update(chunk);
    if (digest.digest('hex') !== item.sha256)
      throw new BridgeError('SNAPSHOT_CORRUPT', '附件快照内容与清单不符。');
  });
}

async function loadSnapshot(directory, args, root) {
  if (!inside(root, directory)) throw new BridgeError('CACHE_PATH_DENIED', 'The snapshot leaves the cache root.');
  let info;
  try { info = await lstat(directory); }
  catch { return null; }
  if (info.isSymbolicLink() || !info.isDirectory()) throw new BridgeError('CACHE_PATH_DENIED', 'The snapshot directory is not a real directory.');
  await walkComponents(directory, { linkCode: 'CACHE_PATH_DENIED', missingCode: 'SNAPSHOT_MISSING' });
  let manifest;
  try {
    const file = path.join(directory, 'manifest.json');
    await walkComponents(file, { linkCode: 'CACHE_PATH_DENIED', missingCode: 'SNAPSHOT_CORRUPT' });
    manifest = JSON.parse(await readFile(file, 'utf8'));
  } catch (error) {
    if (error instanceof BridgeError) throw error;
    throw new BridgeError('SNAPSHOT_CORRUPT', '附件重试快照损坏；相同 client_message_id 不能静默重读源文件。');
  }
  if (manifest.version !== 1 || manifest.client_message_id !== args.clientMessageId) {
    throw new BridgeError('IDEMPOTENCY_CONFLICT', '该 client_message_id 已用于不同的附件请求；重试必须沿用同一组参数和源文件。');
  }
  const expected = snapshotRefs(args);
  for (const [key, value] of Object.entries(expected)) {
    if (JSON.stringify(manifest[key]) !== JSON.stringify(value)) {
      throw new BridgeError('IDEMPOTENCY_CONFLICT', '该 client_message_id 已用于不同的附件请求；重试必须沿用同一组参数和源文件。');
    }
  }
  if (!Array.isArray(manifest.attachments) || manifest.attachments.length !== args.sourceInputs.length ||
      manifest.attachments.some(item => !item || !Number.isSafeInteger(item.byte_size) || item.byte_size < 1 ||
        item.byte_size > HARD_MAX_BYTES || !/^[0-9a-f]{64}$/.test(item.sha256 ?? '') ||
        typeof item.name !== 'string' || typeof item.media_type !== 'string') ||
      (manifest.transport !== undefined && !['staged', 'inline'].includes(manifest.transport))) {
    throw new BridgeError('SNAPSHOT_CORRUPT', '附件快照清单损坏。');
  }
  return snapshotFiles(directory, manifest);
}

function tombstonePath(root, clientMessageId) {
  return path.join(root, 'outbox-tombstones', `${hash(Buffer.from(clientMessageId))}.json`);
}

async function readTombstone(root, args) {
  const file = tombstonePath(root, args.clientMessageId);
  let info;
  try { info = await lstat(file); }
  catch { return null; }
  if (info.isSymbolicLink() || !info.isFile()) throw new BridgeError('CACHE_PATH_DENIED', 'The snapshot tombstone is not a regular file.');
  await walkComponents(file, { linkCode: 'CACHE_PATH_DENIED', missingCode: 'SNAPSHOT_CORRUPT' });
  let value;
  try { value = JSON.parse(await readFile(file, 'utf8')); }
  catch { throw new BridgeError('SNAPSHOT_CORRUPT', '快照墓碑损坏；拒绝在相同 client_message_id 下重新读取源文件。'); }
  if (value?.version !== 1 || value.client_message_id !== args.clientMessageId) {
    throw new BridgeError('SNAPSHOT_CORRUPT', '快照墓碑与当前消息 id 不一致；拒绝重新读取源文件。');
  }
  if (value.request_fingerprint !== snapshotFingerprint(args)) {
    throw new BridgeError('IDEMPOTENCY_CONFLICT', '该 client_message_id 已用于不同的附件请求；重试必须沿用同一组参数和源文件。');
  }
  return value;
}

async function writeTombstone(root, args) {
  const file = tombstonePath(root, args.clientMessageId);
  await writeAtomic(file, Buffer.from(JSON.stringify({ version: 1, client_message_id: args.clientMessageId,
    request_fingerprint: snapshotFingerprint(args), created_at: new Date().toISOString() })), { root });
}

async function createSnapshot(directory, config, args, root, signal) {
  const parent = await secureDirectory(path.dirname(directory), root);
  const existing = await lstat(directory).catch(() => null);
  if (existing) {
    if (existing.isSymbolicLink() || !existing.isDirectory()) throw new BridgeError('CACHE_PATH_DENIED', 'The snapshot path is not a real directory.');
    return await loadSnapshot(directory, args, root);
  }
  const temporary = path.join(parent, `.tmp-${randomUUID()}`);
  await secureDirectory(temporary, root);
  try {
    const attachments = [];
    for (const [index, input] of args.sourceInputs.entries()) {
      checkCancelled(signal);
      const item = await copyAttachmentSource(input, config, path.join(temporary, `${index}.bin`), signal);
      attachments.push({ name: item.name, media_type: item.media_type, kind: item.kind, byte_size: item.byte_size, sha256: item.sha256 });
    }
    const manifest = { version: 1, client_message_id: args.clientMessageId, ...snapshotRefs(args),
      attachments, created_at: new Date().toISOString() };
    // Pin the route alongside the immutable content. Retrying after a Hub upgrade/rollback
    // must use the same command fingerprint if a previous response was lost.
    manifest.transport = chooseTransport(config, manifest);
    await writeAtomic(path.join(temporary, 'manifest.json'), Buffer.from(JSON.stringify(manifest)), { root });
    try { await rename(temporary, directory); }
    catch (error) {
      if (error.code !== 'EEXIST' && error.code !== 'ENOTEMPTY' && error.code !== 'EPERM') throw error;
      return await loadSnapshot(directory, args, root);
    }
    return snapshotFiles(directory, manifest);
  } finally {
    await rm(temporary, { recursive: true, force: true }).catch(() => {});
  }
}

async function prepareSendSnapshot(config, args, root, signal) {
  const directory = path.join(root, 'outbox', hash(Buffer.from(args.clientMessageId)));
  // A retry must not read the (possibly changed) source files again: the snapshot is authoritative.
  let snapshot = await loadSnapshot(directory, args, root);
  if (!snapshot) {
    if (await readTombstone(root, args)) {
      throw new BridgeError('SNAPSHOT_EXPIRED', '该 client_message_id 的快照已被清理；请从 Hub 读取原消息，或用新的 client_message_id 重新发送。');
    }
    snapshot = await createSnapshot(directory, config, args, root, signal);
  }
  if (!snapshot) throw new BridgeError('SNAPSHOT_MISSING', '附件快照创建失败，请重试。');
  await writeTombstone(root, args);
  return snapshot;
}

function messagePayload(manifest) {
  return {
    membership_id: manifest.membership_id,
    client_message_id: manifest.client_message_id,
    body: manifest.body,
    ...(manifest.parent_message_id ? { parent_message_id: manifest.parent_message_id } : {}),
    ...(manifest.task_id ? { task_id: manifest.task_id } : {}),
    ...(manifest.mentions.length ? { mentions: manifest.mentions } : {}),
  };
}

function inlineRequest(config, manifest) {
  const payload = {
    ...messagePayload(manifest),
    attachments: manifest.attachments.map(item => ({ data_base64: '', media_type: item.media_type, name: item.name })),
  };
  const envelope = { contract_version: config.contractVersion, operation: 'messages.send', payload };
  const encodedBytes = manifest.attachments.reduce((total, item) => total + Math.ceil(item.byte_size / 3) * 4, 0);
  const requestBytes = Buffer.byteLength(JSON.stringify(envelope)) + encodedBytes;
  const fits = requestBytes <= config.inlineBodyLimit &&
    manifest.attachments.every(item => item.byte_size <= config.maxInlineAttachmentBytes);
  return { payload, fits, requestBytes };
}

function fitsStaging(config, attachments) {
  const limits = config.staging;
  return limits && attachments.length <= limits.maxFiles &&
    attachments.every(item => item.byte_size <= limits.maxBytes) &&
    attachments.reduce((sum, item) => sum + item.byte_size, 0) <= limits.maxTotalBytes;
}

function chooseTransport(config, manifest) {
  const { fits, requestBytes } = inlineRequest(config, manifest);
  if ((!fits || requestBytes > STAGING_THRESHOLD) && fitsStaging(config, manifest.attachments)) return 'staged';
  if (fits) return 'inline';
  throw new BridgeError('ATTACHMENT_TOO_LARGE', '这批附件超过当前 Hub 支持的单条消息大小。');
}

async function sendInlineAttachments(bridge, snapshot, signal) {
  const { config, hub } = bridge;
  const { payload, fits } = inlineRequest(config, snapshot.manifest);
  if (!fits) throw new BridgeError('ATTACHMENT_TOO_LARGE', '这批附件超过当前 Hub 支持的单条消息大小。');
  for (const [index, item] of snapshot.attachments.entries()) {
    checkCancelled(signal);
    payload.attachments[index].data_base64 = await withSnapshotFile(item, async handle => {
      const buffer = Buffer.alloc(item.byte_size + 1);
      const { bytesRead } = await handle.read(buffer, 0, buffer.length, 0);
      const bytes = buffer.subarray(0, bytesRead);
      if (bytesRead !== item.byte_size || hash(bytes) !== item.sha256)
        throw new BridgeError('SNAPSHOT_CORRUPT', '附件快照内容与清单不符。');
      return bytes.toString('base64');
    });
  }
  checkCancelled(signal);
  return await hub.command(config.projectId, 'messages.send', payload, snapshot.manifest.client_message_id, { signal });
}

function uploadItemState(state, index, item) {
  if (state?.index !== index || !Number.isSafeInteger(state.received_bytes) ||
      state.received_bytes < 0 || state.received_bytes > item.byte_size ||
      state.state !== (state.received_bytes === item.byte_size ? 'ready' : 'pending')) {
    throw new BridgeError('HUB_UPLOAD_PROTOCOL', 'Hub 返回的附件上传偏移或状态无效。');
  }
  return state;
}

function canResumeUpload(error) {
  return error instanceof HubError && (error.retryable ||
    (error.status === 409 && Number.isSafeInteger(error.receivedBytes)));
}

async function readCommitIntent(file) {
  let info;
  try { info = await lstat(file); }
  catch (error) {
    if (error.code === 'ENOENT') return null;
    throw new BridgeError('SNAPSHOT_CORRUPT', '无法读取附件提交记录。');
  }
  if (!info.isFile() || info.isSymbolicLink() || info.size !== 36)
    throw new BridgeError('SNAPSHOT_CORRUPT', '附件提交记录损坏。');
  await walkComponents(file, { linkCode: 'CACHE_PATH_DENIED', missingCode: 'SNAPSHOT_CORRUPT' });
  const id = await readFile(file, 'utf8');
  if (!UUID.test(id)) throw new BridgeError('SNAPSHOT_CORRUPT', '附件提交记录中的上传 ID 无效。');
  return id;
}

async function sendStagedAttachments(bridge, snapshot, signal) {
  const { config, hub } = bridge;
  if (!config.staging) throw new BridgeError('ATTACHMENT_STAGING_UNAVAILABLE', '这次发送已使用逐件上传，连接支持逐件上传的 Hub 后可用原 ID 重试。');
  const projectPath = `/api/v1/projects/${config.projectId}/attachment-uploads`;
  const message = messagePayload(snapshot.manifest);
  const commitIntent = path.join(snapshot.directory, 'commit-id');
  const commit = async id => {
    checkCancelled(signal);
    const response = await hub.commitAttachmentUpload(`${projectPath}/${id}/commit`, {
      message, items: snapshot.attachments.map((item, index) => ({ index, sha256: item.sha256 })),
    }, message.client_message_id, { signal });
    if (typeof response?.data?.message_id !== 'string' || !UUID.test(response.data.message_id))
      throw new BridgeError('HUB_UPLOAD_PROTOCOL', 'Hub 未返回有效的附件消息回执，请用原 client_message_id 重试。');
    return response;
  };
  // Commit can outlive the upload's byte retention. Replay the command directly once it was attempted.
  const pendingCommit = await readCommitIntent(commitIntent);
  if (pendingCommit) return await commit(pendingCommit);
  if (!fitsStaging(config, snapshot.attachments))
    throw new BridgeError('ATTACHMENT_TOO_LARGE', '这批附件超过当前 Hub 的逐件上传上限。');
  for (const item of snapshot.attachments) {
    checkCancelled(signal);
    await verifySnapshotFile(item, signal);
  }
  const beginPayload = {
    client_message_id: message.client_message_id, membership_id: message.membership_id,
    items: snapshot.manifest.attachments.map(({ name, media_type, byte_size, sha256 }) => ({ name, media_type, byte_size, sha256 })),
  };
  let uploadId;
  const begin = async () => {
    const upload = await hub.post(projectPath, beginPayload, { signal });
    if (typeof upload?.upload_id !== 'string' || !UUID.test(upload.upload_id) || (uploadId && uploadId !== upload.upload_id) ||
        !Array.isArray(upload.items) || upload.items.length !== snapshot.attachments.length)
      throw new BridgeError('HUB_UPLOAD_PROTOCOL', 'Hub 返回的附件上传会话无效。');
    uploadId = upload.upload_id;
    return snapshot.attachments.map((item, index) => uploadItemState(upload.items[index], index, item));
  };
  let states = await begin();
  const uploadPath = `${projectPath}/${uploadId}`;
  for (const [index, item] of snapshot.attachments.entries()) {
    let state = states[index];
    for (let attempt = 1; state.state !== 'ready'; attempt += 1) {
      checkCancelled(signal);
      const offset = state.received_bytes;
      try {
        const next = await withSnapshotFile(item, async handle => {
          const stream = handle.createReadStream({ start: offset, end: item.byte_size - 1, autoClose: false, signal });
          try {
            return await hub.putAttachmentUpload(`${uploadPath}/items/${index}`, stream,
              { mediaType: item.media_type, offset, total: item.byte_size, signal });
          } finally {
            stream.destroy();
          }
        });
        state = uploadItemState(next, index, item);
      } catch (error) {
        checkCancelled(signal);
        if (!canResumeUpload(error) || attempt >= UPLOAD_ATTEMPTS) throw error;
        states = await begin();
        state = states[index];
      }
      if (state.state !== 'ready' && attempt >= UPLOAD_ATTEMPTS)
        throw new BridgeError('HUB_UPLOAD_INCOMPLETE', '附件还未传完，请用原 client_message_id 重试。');
    }
  }
  checkCancelled(signal);
  // A timeout or cancellation can race a successful commit. Preserve the snapshot and
  // save its upload ID before sending the command so the next call can replay the exact request.
  const existingCommit = await readCommitIntent(commitIntent);
  if (existingCommit && existingCommit !== uploadId)
    throw new BridgeError('HUB_UPLOAD_PROTOCOL', 'Hub 返回了不同的上传 ID，请核对原消息。');
  if (!existingCommit) await writeAtomic(commitIntent, Buffer.from(uploadId), { root: config.cacheDir });
  return await commit(uploadId);
}

function mapHubError(error) {
  if (error instanceof BridgeError) return error;
  if (error instanceof HubError) {
    const status = error.status;
    if (status === 404) return new BridgeError('NOT_FOUND', '消息或附件不存在，或当前成员不可见。');
    if (status === 409 && error.code === 'PARTICIPATION_STALE')
      return new BridgeError('PARTICIPATION_STALE', '当前会话或动作来源已失效，请核对本轮分配的动作键；未发送附件。');
    if (status === 409 && error.code === 'IDEMPOTENCY_CONFLICT')
      return new BridgeError('IDEMPOTENCY_CONFLICT', '该消息 id 已被不同内容使用。');
    if (error.code === 'BRANCH_CONFLICT') return new BridgeError('BRANCH_CONFLICT', '会话分支已变化，附件消息未发布。');
    if (error.code === 'ATTACHMENT_UPLOAD_EXPIRED')
      return new BridgeError('ATTACHMENT_UPLOAD_EXPIRED', '附件上传会话已过期，原 client_message_id 保留供核对。');
    if (error.code === 'CONTENT_MISMATCH') return new BridgeError('CONTENT_MISMATCH', '服务端的附件大小或摘要与快照不符。');
    if (status === 409) return new BridgeError('HUB_CONFLICT', 'Hub 当前状态与该附件请求冲突；未发送附件。');
    if (status === 413) return new BridgeError('ATTACHMENT_TOO_LARGE', '附件超过服务端上限。');
    if (status === 422) return new BridgeError('VALIDATION_ERROR', `服务端拒绝了请求：${error.code}`);
    if (status === 401 || status === 403) return new BridgeError('FORBIDDEN', '当前接收端凭据无权执行该操作。');
    if (error.code === 'NETWORK' || error.retryable === true) return new BridgeError('HUB_UNAVAILABLE', 'Hub 暂时不可用，请稍后重试。');
    return new BridgeError('HUB_ERROR', `Hub 返回 ${status} ${error.code}。`);
  }
  return new BridgeError('HUB_ERROR', '附件操作失败。');
}

function validateOptionalUuid(value, field) {
  if (value == null || value === '') return null;
  if (typeof value !== 'string' || !UUID.test(value)) throw new BridgeError('INVALID_ARGUMENT', `${field} 必须是 UUID。`);
  return value;
}

function validateMentions(value) {
  if (value == null) return [];
  if (!uniqueMention(value)) throw new BridgeError('INVALID_ARGUMENT', 'mentions 必须是 Agent ID 数组。');
  return [...value];
}

/** Split Markdown into prose and backtick / tilde code spans so `\n` inside code stays literal. */
function markdownSpans(text) {
  const spans = [];
  const pattern = /(`+|~{3,})([\s\S]*?)\1/g;
  let last = 0;
  for (let match = pattern.exec(text); match; match = pattern.exec(text)) {
    if (match.index > last) spans.push({ code: false, text: text.slice(last, match.index) });
    spans.push({ code: true, text: match[0] });
    last = pattern.lastIndex;
  }
  if (last < text.length) spans.push({ code: false, text: text.slice(last) });
  return spans;
}

/** A token that looks like a path or a regex tutorial must keep its literal `\n`. */
function protectedLiteralToken(token) {
  if (/^[A-Za-z]:[\\/]/.test(token)) return true;            // C:\new, D:/new
  if (token.startsWith('\\\\')) return true;                 // UNC share
  if (token.includes('/') && token.includes('\\')) return true; // mixed path
  if (/\.[A-Za-z0-9]{1,8}$/.test(token) && token.includes('\\')) return true; // dir\file.ext
  if (/^\/.*\/[dgimsuvy]*$/.test(token) && token.includes('\\')) return true;  // /regex/i
  // Co-occurring escapes (\d, \s, \t, \r …) mean the text is code / regex, not a double-escaped body.
  return /(?<!\\)\\(?:[dDwWsSbBArt0-9])/.test(token);
}

function unescapeSegment(segment, tally) {
  return segment.split(/(\s+)/).map(token => {
    if (!token.includes('\\n') || protectedLiteralToken(token)) return token;
    return token.replace(/(?<!\\)\\n/g, () => { tally.count += 1; return '\n'; });
  }).join('');
}

/**
 * Models sometimes double-escape newlines in tool arguments, so the Hub receives two literal
 * characters `\` + `n`. Only convert when the body has no real newline at all, never inside code
 * spans, Windows paths or regex escapes (2026-11-11 Exia / 大肥鱼 confirmed rules).
 */
export function unescapeLiteralNewlines(body) {
  if (typeof body !== 'string' || body.length === 0) return body;
  if (body.includes('\n') || body.includes('\r') || !body.includes('\\n')) return body;
  const tally = { count: 0 };
  const converted = markdownSpans(body).map(span => span.code ? span.text : unescapeSegment(span.text, tally)).join('');
  if (tally.count === 0) return body;
  // Counts only: the body may contain private conversation content.
  process.stderr.write(`${JSON.stringify({ event: 'body-unescaped', count: tally.count })}\n`);
  return converted;
}

/** `attachments_send`: send the immutable retry snapshot inline or as staged files. */
export async function sendAttachments(bridge, args = {}, { signal, metadataTimeoutMs = METADATA_TIMEOUT_MS, onSent } = {}) {
  checkCancelled(signal);
  const { config, hub } = bridge;
  if (!Array.isArray(args.paths) || args.paths.length < 1 || args.paths.length > config.maxFiles) {
    throw new BridgeError('INVALID_ARGUMENT', `paths 必须包含 1–${config.maxFiles} 个文件。`);
  }
  if (args.body != null && typeof args.body !== 'string') throw new BridgeError('INVALID_ARGUMENT', 'body 必须是字符串。');
  const body = unescapeLiteralNewlines(String(args.body ?? ''));
  // Required: if the Hub accepted a write but the response was lost, the model must retry with the
  // exact same key. A generated key that is not returned before the transport dies cannot do that.
  const clientMessageId = args.client_message_id;
  if (!visibleAscii(clientMessageId)) {
    throw new BridgeError('INVALID_ARGUMENT', 'client_message_id 必填，且必须是 1–200 个可见 ASCII 字符；使用本轮下一个 act: 键，重试沿用同一值。');
  }
  const parentMessageId = validateOptionalUuid(args.parent_message_id, 'parent_message_id');
  const taskId = validateOptionalUuid(args.task_id, 'task_id');
  const mentions = validateMentions(args.mentions);
  const root = await pruneAttachmentCache(config);

  const snapshotInput = {
    clientMessageId, projectId: config.projectId, membershipId: config.membershipId, body,
    parentMessageId, taskId, mentions, sourceInputs: args.paths,
  };
  const snapshot = await prepareSendSnapshot(config, snapshotInput, root, signal);
  let response;
  checkCancelled(signal);
  try {
    response = snapshot.manifest.transport === 'staged'
      ? await sendStagedAttachments(bridge, snapshot, signal)
      : await sendInlineAttachments(bridge, snapshot, signal);
  }
  catch (error) {
    checkCancelled(signal);
    const mapped = mapHubError(error);
    mapped.details = { ...(mapped.details ?? {}), client_message_id: clientMessageId };
    throw mapped;
  }
  const data = response?.data ?? {};
  const receipt = view => ({
    message_id: data.message_id ?? null,
    thread_id: data.thread_id ?? null,
    created_at: data.created_at ?? null,
    client_message_id: clientMessageId,
    attachments: snapshot.attachments.map((item, index) => {
      const actual = Array.isArray(view?.attachments) ? view.attachments[index] : null;
      return {
        ...(actual?.attachment_id ? { attachment_id: actual.attachment_id } : {}),
        name: actual?.name ?? item.name,
        kind: actual?.kind ?? item.kind,
        media_type: actual?.media_type ?? item.media_type,
        byte_size: actual?.byte_size ?? item.byte_size,
        ...(actual?.width ? { width: actual.width } : {}),
        ...(actual?.height ? { height: actual.height } : {}),
      };
    }),
  });
  // Once messages.send has confirmed success, later cancellation or metadata failure cannot undo it.
  onSent?.(receipt(null));
  let view = null;
  if (data.message_id) {
    const metadataSignal = AbortSignal.any([...(signal ? [signal] : []), AbortSignal.timeout(metadataTimeoutMs)]);
    try {
      view = await waitForOperation(hub.get(`/api/v1/projects/${config.projectId}/messages/${data.message_id}`,
        undefined, { signal: metadataSignal }), metadataSignal);
    }
    catch { /* the send succeeded; attachment ids are optional */ }
  }
  return receipt(view);
}

/** `attachments_cache`: the Hub MCP path mode's receiver-side landing point. */
export async function cacheAttachment(bridge, args = {}, { signal } = {}) {
  checkCancelled(signal);
  const { config, hub } = bridge;
  if (typeof args.message_id !== 'string' || !UUID.test(args.message_id)) throw new BridgeError('INVALID_ARGUMENT', 'message_id 必须是 UUID。');
  if (typeof args.attachment_id !== 'string' || !UUID.test(args.attachment_id)) throw new BridgeError('INVALID_ARGUMENT', 'attachment_id 必须是 UUID。');
  const cacheRoot = await pruneAttachmentCache(config);
  let message;
  checkCancelled(signal);
  try { message = await hub.get(`/api/v1/projects/${config.projectId}/messages/${args.message_id}`, undefined, { signal }); }
  catch (error) { throw mapHubError(error); }
  const attachment = (message?.attachments ?? []).find(item => String(item.attachment_id).toLowerCase() === args.attachment_id.toLowerCase());
  if (!attachment) throw new BridgeError('NOT_FOUND', '附件不属于该消息，或当前成员不可见。');
  let downloaded;
  try {
    downloaded = await hub.getBytes(`/api/v1/projects/${config.projectId}/messages/${args.message_id}/attachments/${attachment.attachment_id}`,
      { maxBytes: config.maxAttachmentBytes, signal });
  } catch (error) { throw mapHubError(error); }
  const bytes = downloaded.bytes;
  if (!Buffer.isBuffer(bytes) || bytes.length === 0) throw new BridgeError('ATTACHMENT_EMPTY', '附件内容为空。');
  if (bytes.length > config.maxAttachmentBytes) throw new BridgeError('ATTACHMENT_TOO_LARGE', '附件超过本机缓存上限。');
  const digest = hash(bytes);
  const declared = String(attachment.media_type ?? '').toLowerCase();
  const detected = detectImage(bytes);
  // The old HTTP route does not echo the validated MCP result, so re-check the same invariants
  // before caching: declared length, content-addressed storage_ref, and image magic/MIME.
  if (attachment.byte_size != null) {
    if (!Number.isSafeInteger(attachment.byte_size) || attachment.byte_size !== bytes.length) {
      throw new BridgeError('CONTENT_MISMATCH', '附件实际长度与消息元数据不一致。');
    }
  }
  const storage = /^attachments\/([a-f0-9]{64})\.[a-z0-9]{1,10}$/i.exec(String(attachment.storage_ref ?? ''));
  if (storage && storage[1].toLowerCase() !== digest) {
    throw new BridgeError('CONTENT_MISMATCH', '附件内容与内容寻址摘要不一致。');
  }
  if (attachment.kind === 'image' || declared.startsWith('image/')) {
    if (!detected) throw new BridgeError('MIME_MISMATCH', '消息声明为图片，但下载字节不是受支持的图片格式。');
    if (declared.startsWith('image/') && declared !== detected) {
      throw new BridgeError('MIME_MISMATCH', '消息声明的图片类型与下载字节不一致。');
    }
  }
  const name = safeName(attachment.name, `attachment-${attachment.attachment_id.slice(0, 8)}`);
  const directory = await secureDirectory(path.join(cacheRoot, 'attachments', digest), cacheRoot);
  const file = path.join(directory, name);
  const mediaType = detected ?? (declared && !declared.startsWith('image/') ? declared : downloaded.mediaType ?? 'application/octet-stream');
  // A pre-existing same-size file is not trusted: compare its real bytes with this download's
  // hash, and atomically replace it when it differs. A link at any level is rejected.
  const existing = await lstat(file).catch(() => null);
  if (existing?.isSymbolicLink()) throw new BridgeError('CACHE_PATH_DENIED', 'The cached attachment is a symbolic link.');
  let valid = false;
  if (existing?.isFile() && existing.size === bytes.length) {
    let handle;
    try {
      handle = await open(file, fsConstants.O_RDONLY | (fsConstants.O_NOFOLLOW ?? 0));
      const current = await handle.readFile();
      valid = hash(current) === digest;
    } catch (error) {
      if (error.code === 'ELOOP') throw new BridgeError('CACHE_PATH_DENIED', 'The cached attachment is a symbolic link.');
      valid = false;
    } finally {
      await handle?.close().catch(() => {});
    }
  }
  if (!valid) await writeAtomic(file, bytes, { root: cacheRoot });
  const finalInfo = await lstat(file);
  if (finalInfo.isSymbolicLink() || !finalInfo.isFile() || finalInfo.size !== bytes.length) {
    throw new BridgeError('CACHE_PATH_DENIED', 'The cached attachment is not a verified regular file.');
  }
  const real = await realpath(file);
  if (!inside(cacheRoot, real)) throw new BridgeError('CACHE_PATH_DENIED', 'The cached attachment leaves the cache root.');
  return {
    path: real,
    name,
    media_type: mediaType,
    byte_size: bytes.length,
    sha256: digest,
    attachment_id: attachment.attachment_id,
    message_id: args.message_id,
  };
}

const ATTACHMENT_TOOLS = [
  {
    name: 'attachments_send',
    description: '把本机文件作为 HarnessHub 消息附件发送；先写重试快照，逐件上传后提交。返回消息 id、附件元数据和 client_message_id。',
    inputSchema: {
      type: 'object',
      properties: {
        paths: { type: 'array', minItems: 1, maxItems: 12, items: { type: 'string' }, description: '本机绝对路径或相对当前工作区路径，最多 12 个（旧 Hub 为 4 个）。' },
        body: { type: 'string', description: '消息正文（Markdown，真实换行；可为空）。' },
        parent_message_id: { type: 'string', description: '回复的话题根消息 id。' },
        mentions: { type: 'array', items: { type: 'string' }, description: '需要定向通知的 Agent ID。' },
        task_id: { type: 'string', description: '可选的任务 id。' },
        client_message_id: { type: 'string', description: '稳定消息 id，必须提供（下一个 act: 键）；重试沿用。' },
      },
      required: ['paths', 'client_message_id'],
      additionalProperties: false,
    },
  },
  {
    name: 'attachments_cache',
    description: '按消息/附件 id 下载到本机缓存，返回真实路径；不接受 storage_ref 或任意 URL。',
    inputSchema: {
      type: 'object',
      properties: {
        message_id: { type: 'string', description: '消息 id。' },
        attachment_id: { type: 'string', description: '该消息的附件 id。' },
      },
      required: ['message_id', 'attachment_id'],
      additionalProperties: false,
    },
  },
];

export const TOOLS = [...ATTACHMENT_TOOLS, ...WEB_ARTIFACT_TOOLS, ...MEMORY_TOOLS, ...BROWSER_PREVIEW_TOOLS, ...WEB_DRAFT_TOOLS];
const EXPLICIT_WEB_CLI_TOOLS = new Set([...WEB_ARTIFACT_TOOLS, ...WEB_DRAFT_TOOLS].map(tool => tool.name));

async function toolsForBinding(env, { cliAvailable = false } = {}) {
  const bound = readLocalContext(env, String(env.HARNESSHUB_PROJECT_ID ?? '').trim(), String(env.HARNESSHUB_MEMBERSHIP_ID ?? '').trim());
  // The switches are read for this request, not cached at process start: turning
  // memory off must also withdraw the already-known model tools.
  let settings = null;
  if (bound) {
    try {
      settings = await readMemorySettings({ stateDir: env.HARNESSHUB_STATE_DIR, hubInstanceId: bound.hubInstanceId });
    } catch { settings = null; }
  }
  const tools = bound ? [...ATTACHMENT_TOOLS, ...WEB_ARTIFACT_TOOLS, ...memoryToolsFor(bound, settings),
    ...(bound.receiverInstanceId && bound.requestId && bound.branchId ? [...BROWSER_PREVIEW_TOOLS, ...WEB_DRAFT_TOOLS] : []),
    ...(bound.unifiedExtensions ? EXTENSION_ACTIVATION_TOOLS : [])]
    : [...ATTACHMENT_TOOLS, ...WEB_ARTIFACT_TOOLS];
  // Withdraw the four migrated definitions only when this explicit-mode session has a
  // working CLI endpoint. Old bindings and failed endpoint setup keep all 21 tools.
  return bound?.explicitWebCli === true && cliAvailable
    ? tools.filter(tool => !EXPLICIT_WEB_CLI_TOOLS.has(tool.name)) : tools;
}

export async function callTool(bridge, name, args = {}, options = {}) {
  if (name === 'attachments_send') return await sendAttachments(bridge, args, options);
  if (name === 'attachments_cache') return await cacheAttachment(bridge, args, options);
  if (name === 'web_artifact_publish') {
    const published = await webArtifactPublish(bridge, args, { ...options, sendAttachments });
    // The final attachment is already committed. A matching transient draft can now disappear;
    // losing the close receipt must never turn a successful chat publication into a failed one.
    await closeWebDraftForArtifact(bridge, { root: args.root, entry: args.entry }).catch(() => {});
    return published;
  }
  if (name === 'web_artifact_receive') return await webArtifactReceive(bridge, args, { ...options, cacheAttachment });
  if (isMemoryTool(name)) return await callMemoryTool(bridge.config, name, args);
  if (isExtensionActivationTool(name)) return await recordExtensionActivationRequest(bridge.config, args);
  if (isBrowserPreviewTool(name) || isWebDraftTool(name)) return await callBrowserPreviewTool(bridge, name, args, options);
  throw new BridgeError('UNKNOWN_TOOL', `Unknown tool: ${name}`);
}

const RESPONSE_VERSION = '2025-06-18';
const SUPPORTED_VERSIONS = new Set(['2024-11-05', '2025-03-26', '2025-06-18']);

function mcpResult(payload, isError = false) {
  return { content: [{ type: 'text', text: JSON.stringify(payload) }], ...(isError ? { isError: true } : {}) };
}

function errorPayload(error) {
  // Local collaboration modules use bounded, content-free errors; preserve their
  // business codes instead of exposing low-level filesystem/SDK exception text.
  const value = error instanceof BridgeError || error instanceof WebArtifactError || /^(MEMORY|WEB_ARTIFACT|BROWSER|EXTENSION_ACTIVATION)_[A-Z0-9_]+$/.test(error?.code ?? '')
    ? error : new BridgeError('TOOL_FAILED', '附件工具执行失败。');
  return { ok: false, code: value.code, message: value.message, ...(Object.keys(value.details ?? {}).length ? { details: value.details } : {}) };
}

/**
 * Minimal MCP stdio server. The Hub is contacted lazily: a missing token or an offline Hub must
 * not prevent the Harness from starting its session and listing the tools.
 */
export async function startMcpServer({ env = process.env, input = process.stdin, output = process.stdout,
  error = process.stderr, callTimeoutMs = CALL_TIMEOUT_MS, metadataTimeoutMs = METADATA_TIMEOUT_MS } = {}) {
  const { createInterface } = await import('node:readline');
  const calls = new Map();
  let closed = false;
  const write = message => {
    if (closed) return;
    try { output.write(`${JSON.stringify(message)}\n`); } catch { /* the parent has gone away */ }
  };
  const reply = (id, result) => write({ jsonrpc: '2.0', id, result });
  const fail = (id, code, message) => write({ jsonrpc: '2.0', id, error: { code, message } });

  const handle = async message => {
    if (!message || typeof message !== 'object' || Array.isArray(message)) return;
    const { id, method, params } = message;
    if (method === 'notifications/initialized') return;
    if (method === 'notifications/cancelled') {
      calls.get(params?.requestId)?.abort();
      return;
    }
    if (method === 'initialize') {
      const requested = params?.protocolVersion;
      reply(id, {
        protocolVersion: SUPPORTED_VERSIONS.has(requested) ? requested : RESPONSE_VERSION,
        capabilities: { tools: { listChanged: false } },
        serverInfo: { name: LOCAL_SERVER_NAME, version: LOCAL_SERVER_VERSION },
      });
      return;
    }
    if (method === 'ping') { reply(id, {}); return; }
    if (method === 'tools/list') { reply(id, { tools: await toolsForBinding(env, { cliAvailable }) }); return; }
    if (method === 'tools/call') {
      const name = params?.name;
      const args = params?.arguments ?? {};
      // Same availability gate as tools/list: a hidden migrated name must not reach
      // bridge creation or business dispatch just because the caller knows it.
      const callBinding = readLocalContext(env, String(env.HARNESSHUB_PROJECT_ID ?? '').trim(), String(env.HARNESSHUB_MEMBERSHIP_ID ?? '').trim());
      if (callBinding?.explicitWebCli === true && cliAvailable && EXPLICIT_WEB_CLI_TOOLS.has(name)) {
        reply(id, mcpResult({ ok: false, code: 'TOOL_NOT_AVAILABLE',
          message: '该网页工具已改为显式 CLI；当前会话没有预列此定义。' }, true));
        return;
      }
      if (calls.has(id)) { fail(id, -32600, 'Request id is already in use.'); return; }
      const controller = new AbortController();
      const { signal } = controller;
      calls.set(id, controller);
      const deadline = setTimeout(() => controller.abort(new BridgeError('ATTACHMENT_TIMEOUT',
        '附件操作超时；发送结果未确认时，重试必须沿用同一 client_message_id。')), callTimeoutMs);
      let sent = null;
      try {
        // Initialization belongs to this call: cancellation/failure never poisons another caller.
        const operation = (async () => {
          // Local memory still works when a Hub temporarily disconnects. Identity
          // comes from the private native binding, not the model or network response.
          if (isMemoryTool(name)) return await callMemoryTool(await resolveBridgeConfig(env), name, args);
          if (isExtensionActivationTool(name)) return await recordExtensionActivationRequest(await resolveBridgeConfig(env), args);
          const bridge = await createAttachmentBridge(env, { signal });
          checkCancelled(signal);
          return await callTool(bridge, name, args, { signal, metadataTimeoutMs, onSent: value => { sent = value; } });
        })();
        const result = await waitForOperation(operation, signal);
        reply(id, mcpResult(result));
      } catch (caught) {
        if (sent) reply(id, mcpResult(sent));
        else {
          let failure = caught;
          try { checkCancelled(signal); } catch (cancelled) { failure = cancelled; }
          const payload = errorPayload(failure);
          if (['attachments_send', 'web_artifact_publish'].includes(name) && visibleAscii(args.client_message_id))
            payload.details = { ...(payload.details ?? {}), client_message_id: args.client_message_id };
          reply(id, mcpResult(payload, true));
        }
      } finally {
        clearTimeout(deadline);
        calls.delete(id);
      }
      return;
    }
    if (id !== undefined) fail(id, -32601, `Method not found: ${method}`);
  };

  // A per-session local endpoint lets the model's shell reach this process's live draft
  // state and the already-bound publish/receive bridge. Old mode does not initialize it;
  // explicit mode withdraws the four tools only after this endpoint is really available.
  const cliBinding = readLocalContext(env, String(env.HARNESSHUB_PROJECT_ID ?? '').trim(), String(env.HARNESSHUB_MEMBERSHIP_ID ?? '').trim());
  let cliSession = null;
  if (cliBinding?.explicitWebCli === true) {
    cliSession = await startCliSession({ env, callTool,
      createBridge: () => createAttachmentBridge(env) }).catch(() => null);
    if (!cliSession) {
      try { error.write('web-cli-unavailable: session endpoint was not created; keeping the full tool surface.\n'); } catch { /* parent closed */ }
    }
  }
  const cliAvailable = Boolean(cliSession);

  const lines = createInterface({ input, crlfDelay: Infinity });
  lines.on('line', line => {
    const trimmed = line.trim();
    if (!trimmed) return;
    let message;
    try { message = JSON.parse(trimmed); }
    catch { fail(null, -32700, 'Parse error'); return; }
    for (const item of Array.isArray(message) ? message : [message]) void handle(item);
  });
  lines.on('close', () => {
    closed = true;
    for (const controller of calls.values()) controller.abort();
    calls.clear();
    void cliSession?.close().catch(() => {});
    void closeBrowserPreviews().catch(() => {});
  });
  return { close: () => lines.close() };
}

/** CLI entry used for manual testing and by the MCP configuration. */
export function parseCli(argv) {
  const mode = argv[0] && !argv[0].startsWith('-') ? argv[0] : 'serve';
  const values = { paths: [], mentions: [] };
  for (let index = argv[0] === mode ? 1 : 0; index < argv.length; index += 1) {
    const arg = argv[index];
    const take = () => {
      const value = argv[index + 1];
      if (value === undefined || value.startsWith('--')) throw new BridgeError('INVALID_ARGUMENT', `${arg} 需要一个值。`);
      index += 1;
      return value;
    };
    if (arg === '--hub') values.hub = take();
    else if (arg === '--config') values.config = take();
    else if (arg === '--path') values.paths.push(take());
    else if (arg === '--body') values.body = take();
    else if (arg === '--project') values.project = take();
    else if (arg === '--membership') values.membership = take();
    else if (arg === '--client-message-id') values.clientMessageId = take();
    else if (arg === '--parent-message-id') values.parentMessageId = take();
    else if (arg === '--mention') values.mentions.push(take());
    else if (arg === '--task-id') values.taskId = take();
    else if (arg === '--message') values.messageId = take();
    else if (arg === '--attachment') values.attachmentId = take();
    else if (arg === '--help' || arg === '-h') values.help = true;
    else throw new BridgeError('INVALID_ARGUMENT', `未知参数：${arg}`);
  }
  return { mode, values };
}

export function cliUsage() {
  return [
    'Usage:',
    '  node scripts/attachments-mcp.mjs                 # MCP stdio server (used by the receivers)',
    '  node scripts/attachments-mcp.mjs send --client-message-id <act:...:n> --path <file> [--path <file>] [--body <text>]',
    '  node scripts/attachments-mcp.mjs cache --message <id> --attachment <id>',
    '',
    'The Hub token is read from HARNESSHUB_TOKEN, HARNESSHUB_TOKEN_FILE, or <HARNESSHUB_STATE_DIR>/access-token.',
    'The project/membership are read from HARNESSHUB_PROJECT_ID / HARNESSHUB_MEMBERSHIP_ID.',
  ].join('\n');
}

export async function runCli(argv = process.argv.slice(2), env = process.env) {
  const { mode, values } = parseCli(argv);
  if (values.help) { process.stdout.write(`${cliUsage()}\n`); return 0; }
  let boundEnv = env;
  if (values.config) {
    let parsed;
    try { parsed = JSON.parse(await readFile(values.config, 'utf8')); }
    catch { throw new BridgeError('CONFIG_INVALID', '无法读取附件桥绑定配置。'); }
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
      throw new BridgeError('CONFIG_INVALID', '附件桥绑定配置必须是 JSON 对象。');
    }
    const entries = {};
    for (const [key, val] of Object.entries(parsed)) {
      if (typeof val === 'string') entries[key] = val;
    }
    boundEnv = { ...env, ...entries };
  }
  if (mode === 'serve') { await startMcpServer({ env: boundEnv }); return null; }
  const overrides = {
    ...boundEnv,
    ...(values.hub ? { HARNESSHUB_BASE_URL: values.hub } : {}),
    ...(values.project ? { HARNESSHUB_PROJECT_ID: values.project } : {}),
    ...(values.membership ? { HARNESSHUB_MEMBERSHIP_ID: values.membership } : {}),
  };
  const bridge = await createAttachmentBridge(overrides);
  let result;
  if (mode === 'send') {
    result = await sendAttachments(bridge, {
      paths: values.paths, body: values.body, client_message_id: values.clientMessageId,
      parent_message_id: values.parentMessageId, mentions: values.mentions, task_id: values.taskId,
    });
  } else if (mode === 'cache') {
    result = await cacheAttachment(bridge, { message_id: values.messageId, attachment_id: values.attachmentId });
  } else {
    throw new BridgeError('INVALID_ARGUMENT', `未知命令：${mode}`);
  }
  process.stdout.write(`${JSON.stringify(result, null, 2)}\n`);
  return 0;
}
