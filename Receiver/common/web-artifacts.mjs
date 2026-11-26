// A versioned, portable web project transported as one ordinary authenticated attachment.
// The receiver never follows a page's links or executes its content. The selected directory is
// read only under this route's bound workspace; receiving creates a new directory, never merges.
import { createHash, randomUUID } from 'node:crypto';
import { constants } from 'node:fs';
import { lstat, mkdir, open, opendir, realpath, rename, rmdir, unlink } from 'node:fs/promises';
import path from 'node:path';
import { isSingleLinkFile } from './public-file.mjs';

export const WEB_ARTIFACT_FORMAT = 'harnesshub.web-artifact/1';
export const WEB_ARTIFACT_EXTENSION = '.hhweb';
export const WEB_ARTIFACT_MAX_FILES = 256;
export const WEB_ARTIFACT_MAX_BYTES = 10 * 1024 * 1024; // Includes the JSON and base64 overhead.
const MAX_PATH = 240;
const MAX_DEPTH = 16;
const MAX_TREE_ENTRIES = 2048;
const MAX_RECORD_BYTES = 16 * 1024;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const DIGEST = /^[0-9a-f]{64}$/;
const STAGING_NAME = /^\.hhweb-publish-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.hhweb$/;
const PRIVATE_PARTS = new Set([
  '.harness', '.git', '.hg', '.svn', '.ssh', '.gnupg', '.aws', '.agent', '.agents', '.codex', '.claude',
  '.config', '.cursor', 'connector-state', '.npmrc', '.netrc', '.pypirc', '.git-credentials',
  'access-token', 'token.env', 'auth.json', 'credentials', 'credentials.json', 'id_rsa', 'id_ed25519', '.hhweb-verified',
]);

export class WebArtifactError extends Error {
  constructor(code, message, details = {}) {
    super(message);
    this.name = 'WebArtifactError';
    this.code = code;
    this.details = details;
  }
}

const invalid = message => new WebArtifactError('WEB_ARTIFACT_INVALID', message);
const denied = () => new WebArtifactError('WEB_ARTIFACT_PATH_DENIED', '网页作品路径不可访问、包含链接或超出当前工作区。');
const tooLarge = message => new WebArtifactError('WEB_ARTIFACT_TOO_LARGE', message);
const changed = () => new WebArtifactError('WEB_ARTIFACT_CHANGED', '网页作品文件在读取时发生变化，请重试。');
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const ordinal = (a, b) => a < b ? -1 : a > b ? 1 : 0;
const isObject = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const exactFields = (value, fields) => isObject(value) && Object.keys(value).length === fields.length
  && fields.every(field => Object.hasOwn(value, field));

function checkCancelled(signal) {
  if (!signal?.aborted) return;
  if (signal.reason instanceof Error && typeof signal.reason.code === 'string') throw signal.reason;
  throw new WebArtifactError('REQUEST_CANCELLED', '网页作品操作已取消；重试发布时请使用同一 client_message_id。');
}

function byteLimit(limit = WEB_ARTIFACT_MAX_BYTES) {
  if (!Number.isSafeInteger(limit) || limit < 1) throw invalid('网页作品大小上限无效。');
  return Math.min(WEB_ARTIFACT_MAX_BYTES, limit);
}

function wireTooLarge(limit) {
  return tooLarge(`网页作品包（含 JSON/base64）超过 ${limit} 字节；请选择更小的网页输出目录。`);
}

function privatePart(part) {
  const lower = part.toLowerCase();
  return PRIVATE_PARTS.has(lower) || lower === '.env' || lower === '.envrc'
    || lower.startsWith('.env.') || STAGING_NAME.test(lower);
}

function wellFormed(value) {
  return [...value].every(char => char.length !== 1 || char.charCodeAt(0) < 0xd800 || char.charCodeAt(0) > 0xdfff);
}

const reservedName = part => /^(?:con|prn|aux|nul|conin\$|conout\$|com[1-9¹²³]|lpt[1-9¹²³])$/iu.test(part.split('.')[0].trimEnd());

/** Portable POSIX paths; Windows also receives these packages. */
export function validWebArtifactPath(value) {
  if (typeof value !== 'string' || !value || value.length > MAX_PATH || !wellFormed(value)) return false;
  const parts = value.split('/');
  return parts.length <= MAX_DEPTH && parts.every(part => part.length > 0 && part.length <= 255
    && part !== '.' && part !== '..' && !/[\\:<>"|?*\p{Cc}]/u.test(part)
    && !/[. ]$/u.test(part) && !reservedName(part)
    && !privatePart(part));
}

function entryPath(value) {
  if (!validWebArtifactPath(value) || !/\.html?$/i.test(value))
    throw invalid('entry 必须是网页目录内的相对 HTML 文件路径。');
  return value;
}

function titleOf(value) {
  if (typeof value !== 'string' || !value.trim() || value.length > 200 || /\p{Cc}/u.test(value) || !wellFormed(value))
    throw invalid('title 必须是 1–200 字符的网页作品标题。');
  return value.trim();
}

function artifactIdentity(artifactId, parentRevision) {
  const id = artifactId == null ? null : typeof artifactId === 'string' ? artifactId.toLowerCase() : '';
  const parent = parentRevision ?? null;
  if ((id !== null && !UUID.test(id)) || (parent !== null && (!id || typeof parent !== 'string' || !DIGEST.test(parent))))
    throw invalid('artifact_id 必须是 UUID；发布后续版本时须同时提供原 artifact_id 和 parent_revision。');
  return { artifact_id: id, parent_revision: parent };
}

function relativeRoot(value) {
  if (value === '.' || validWebArtifactPath(value)) return value;
  throw denied();
}

function within(root, target) {
  const relative = path.relative(root, target);
  return relative === '' || (!path.isAbsolute(relative) && relative !== '..' && !relative.startsWith(`..${path.sep}`));
}

function samePath(left, right) {
  const a = path.resolve(left), b = path.resolve(right);
  return process.platform === 'win32' ? a.toLowerCase() === b.toLowerCase() : a === b;
}

function statIdentity(a, b) {
  // On Windows lstat.dev can be 0 while handle.stat.dev is the volume serial.
  return a.ino === b.ino && (process.platform === 'win32' || a.dev === b.dev);
}

function pathParts(absolute) {
  if (typeof absolute !== 'string' || !path.isAbsolute(absolute)) throw denied();
  const full = path.resolve(absolute);
  const root = path.parse(full).root;
  return { full, root, parts: full.slice(root.length).split(path.sep).filter(Boolean) };
}

async function inspect(absolute, kind) {
  const { full, root, parts } = pathParts(absolute);
  let current = root;
  let info;
  try {
    info = await lstat(root, { bigint: true });
    if (info.isSymbolicLink() || !info.isDirectory()) throw denied();
    for (let index = 0; index < parts.length; index += 1) {
      current = path.join(current, parts[index]);
      info = await lstat(current, { bigint: true });
      if (info.isSymbolicLink() || (index < parts.length - 1 && !info.isDirectory())) throw denied();
    }
    if (!samePath(await realpath(full), full)) throw denied();
  } catch (error) {
    if (error instanceof WebArtifactError) throw error;
    throw denied();
  }
  if (kind === 'directory' && !info.isDirectory() || kind === 'file' && !info.isFile()
    || info.isFile() && !isSingleLinkFile(info)) throw denied();
  return info;
}

async function workspaceRoot(value) {
  const { full, parts } = pathParts(value);
  if (parts.some(privatePart)) throw denied();
  await inspect(full, 'directory');
  return full;
}

async function exists(absolute) {
  try { await lstat(absolute); return true; }
  catch (error) { if (error.code === 'ENOENT') return false; throw denied(); }
}

/** Create only trusted cache directories, component by component, without following links. */
async function ensureDirectory(absolute) {
  const { full, root, parts } = pathParts(absolute);
  await inspect(root, 'directory');
  let current = root;
  for (const part of parts) {
    current = path.join(current, part);
    if (!await exists(current)) {
      try { await mkdir(current, { mode: 0o700 }); }
      catch (error) { if (error.code !== 'EEXIST') throw denied(); }
    }
    await inspect(current, 'directory');
  }
  return full;
}

async function readRegular(absolute, limit, signal, reportLimit = limit) {
  checkCancelled(signal);
  const before = await inspect(absolute, 'file');
  if (before.size > BigInt(limit)) throw wireTooLarge(reportLimit);
  let handle;
  try { handle = await open(absolute, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0)); }
  catch { throw denied(); }
  try {
    const opened = await handle.stat({ bigint: true });
    const current = await inspect(absolute, 'file');
    if (!isSingleLinkFile(opened)) throw denied();
    if (!opened.isFile() || !statIdentity(before, opened) || !statIdentity(opened, current)) throw changed();
    if (opened.size > BigInt(limit)) throw wireTooLarge(reportLimit);
    const expected = Number(opened.size);
    const buffer = Buffer.alloc(expected + 1);
    let length = 0;
    while (length < buffer.length) {
      checkCancelled(signal);
      const { bytesRead } = await handle.read(buffer, length, buffer.length - length, length);
      if (!bytesRead) break;
      length += bytesRead;
    }
    const after = await handle.stat({ bigint: true });
    const finalPath = await inspect(absolute, 'file');
    if (!isSingleLinkFile(after)) throw denied();
    if (length > limit) throw wireTooLarge(reportLimit);
    if (length !== expected || after.size !== opened.size || after.mtimeNs !== opened.mtimeNs
      || !statIdentity(opened, finalPath)) throw changed();
    checkCancelled(signal);
    return buffer.subarray(0, length);
  } finally { await handle.close().catch(() => {}); }
}

/** Reject file/directory, case-folding and Unicode normalization collisions before writing. */
function addTreePath(tree, value) {
  const parts = value.split('/');
  for (let i = 1; i <= parts.length; i += 1) {
    const prefix = parts.slice(0, i).join('/');
    const key = prefix.normalize('NFC').toLowerCase();
    const isFile = i === parts.length;
    const existing = tree.get(key);
    if (existing && (existing.path !== prefix || existing.isFile || isFile)) throw invalid('网页作品含有冲突或重复路径。');
    if (!existing) tree.set(key, { path: prefix, isFile });
  }
}

function revisionOf({ artifact_id, parent_revision, entry, files }) {
  const digest = createHash('sha256').update(`HHWEB1\n${artifact_id}\n${parent_revision ?? ''}\n${entry}\n`, 'utf8');
  for (const file of files) digest.update(`${file.path}\t${file.size}\t${file.sha256}\n`, 'utf8');
  return digest.digest('hex');
}

function metadataOf(manifest) {
  return { artifact_id: manifest.artifact_id, revision: manifest.revision, parent_revision: manifest.parent_revision,
    title: manifest.title, entry: manifest.entry, file_count: manifest.files.length,
    total_bytes: manifest.files.reduce((sum, file) => sum + file.size, 0) };
}

/**
 * Pack an explicitly selected directory under the bound workspace. Private paths are omitted
 * rather than sent; symlinks, unsupported entries, a missing entry or a partial tree are errors.
 */
export async function packWebArtifact({ workspace, root, entry, title, artifact_id, parent_revision,
  maxArtifactBytes, signal, excludedRoots = [] } = {}) {
  const limit = byteLimit(maxArtifactBytes);
  const identity = artifactIdentity(artifact_id, parent_revision);
  const selected = relativeRoot(root);
  entry = entryPath(entry);
  title = titleOf(title);
  checkCancelled(signal);
  const bound = await workspaceRoot(workspace);
  const directory = selected === '.' ? bound : path.join(bound, ...selected.split('/'));
  const excluded = excludedRoots.filter(item => typeof item === 'string' && path.isAbsolute(item)).map(item => path.resolve(item));
  if (!within(bound, directory) || excluded.some(item => within(item, directory))) throw denied();
  const files = [];
  const tree = new Map();
  let visited = 0, total = 0, skipped = 0;
  const rawLimit = Math.floor(limit * 3 / 4); // JSON only increases the encoded size.
  const scan = async (absolute, relative = '') => {
    checkCancelled(signal);
    const before = await inspect(absolute, 'directory');
    let handle;
    try { handle = await opendir(absolute); } catch { throw denied(); }
    for await (const item of handle) {
      checkCancelled(signal);
      if (++visited > MAX_TREE_ENTRIES) throw tooLarge('网页目录项目过多；请选择精简的输出目录。');
      const target = path.join(absolute, item.name), name = relative ? `${relative}/${item.name}` : item.name;
      if (privatePart(item.name) || excluded.some(value => within(value, target))) { skipped += 1; continue; }
      if (!validWebArtifactPath(name) || !within(directory, target) || item.isSymbolicLink()) throw denied();
      const info = await inspect(target);
      if (info.isDirectory()) {
        await scan(target, name);
      } else if (info.isFile()) {
        if (files.length >= WEB_ARTIFACT_MAX_FILES) throw tooLarge(`网页作品最多包含 ${WEB_ARTIFACT_MAX_FILES} 个文件。`);
        addTreePath(tree, name);
        const bytes = await readRegular(target, rawLimit - total, signal, limit);
        total += bytes.length;
        files.push({ path: name, size: bytes.length, sha256: sha256(bytes), content_base64: bytes.toString('base64') });
      } else { throw denied(); }
    }
    const after = await inspect(absolute, 'directory');
    if (!statIdentity(before, after) || before.mtimeNs !== after.mtimeNs) throw changed();
  };
  await scan(directory);
  files.sort((a, b) => ordinal(a.path, b.path));
  if (!files.some(file => file.path === entry)) throw invalid('网页目录内找不到指定的 HTML 入口。');
  const manifest = { format: WEB_ARTIFACT_FORMAT, artifact_id: identity.artifact_id ?? randomUUID(),
    revision: '', parent_revision: identity.parent_revision, title, entry, files };
  manifest.revision = revisionOf(manifest);
  const bytes = Buffer.from(JSON.stringify(manifest), 'utf8');
  if (bytes.length > limit) throw wireTooLarge(limit);
  checkCancelled(signal);
  return { manifest, bytes, skipped_private_entries: skipped };
}

/** Validate the entire envelope, its canonical ordered manifest, every byte digest and revision. */
export function validateWebArtifact(inputBytes, { maxArtifactBytes } = {}) {
  const limit = byteLimit(maxArtifactBytes);
  if (!(inputBytes instanceof Uint8Array) || inputBytes.byteLength === 0) throw invalid('网页作品包为空或类型错误。');
  if (inputBytes.byteLength > limit) throw wireTooLarge(limit);
  let value;
  try { value = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(inputBytes)); }
  catch { throw invalid('网页作品包不是有效的 UTF-8 JSON。'); }
  if (!exactFields(value, ['format', 'artifact_id', 'revision', 'parent_revision', 'title', 'entry', 'files'])
    || value.format !== WEB_ARTIFACT_FORMAT || typeof value.artifact_id !== 'string' || !UUID.test(value.artifact_id)
    || typeof value.revision !== 'string' || !DIGEST.test(value.revision)
    || !(value.parent_revision === null || typeof value.parent_revision === 'string' && DIGEST.test(value.parent_revision)))
    throw invalid('网页作品包格式、标识或版本无效。');
  if (titleOf(value.title) !== value.title) throw invalid('网页作品标题无效。');
  entryPath(value.entry);
  if (!Array.isArray(value.files) || value.files.length === 0) throw invalid('网页作品没有文件。');
  if (value.files.length > WEB_ARTIFACT_MAX_FILES) throw tooLarge(`网页作品最多包含 ${WEB_ARTIFACT_MAX_FILES} 个文件。`);
  let previous = null, total = 0, hasEntry = false;
  const tree = new Map();
  for (const file of value.files) {
    if (!exactFields(file, ['path', 'size', 'sha256', 'content_base64']) || !validWebArtifactPath(file.path)
      || !Number.isSafeInteger(file.size) || file.size < 0 || typeof file.sha256 !== 'string' || !DIGEST.test(file.sha256)
      || typeof file.content_base64 !== 'string' || file.content_base64.length !== Math.ceil(file.size / 3) * 4)
      throw invalid('网页作品文件清单无效。');
    if (previous !== null && ordinal(previous, file.path) >= 0) throw invalid('网页作品文件清单未按路径排序或含重复文件。');
    addTreePath(tree, file.path);
    total += file.size;
    if (total > Math.floor(limit * 3 / 4)) throw wireTooLarge(limit);
    const bytes = Buffer.from(file.content_base64, 'base64');
    if (bytes.length !== file.size || bytes.toString('base64') !== file.content_base64 || sha256(bytes) !== file.sha256)
      throw invalid('网页作品文件大小、编码或 SHA-256 不匹配。');
    previous = file.path;
    hasEntry ||= file.path === value.entry;
  }
  if (!hasEntry || revisionOf(value) !== value.revision) throw invalid('网页作品入口或修订摘要不匹配。');
  return value;
}

/** Exclusive file creation; callers own only files created by this operation. */
async function writeNew(absolute, bytes, ownedFiles, signal) {
  checkCancelled(signal);
  await inspect(path.dirname(absolute), 'directory');
  let handle;
  try { handle = await open(absolute, 'wx', 0o600); }
  catch (error) {
    if (error.code === 'EEXIST') throw new WebArtifactError('WEB_ARTIFACT_DESTINATION_EXISTS', '网页作品目标已存在，不会覆盖。');
    throw denied();
  }
  try {
    const opened = await handle.stat({ bigint: true });
    ownedFiles.set(absolute, opened);
    await handle.writeFile(bytes);
    await handle.sync();
    const after = await handle.stat({ bigint: true });
    ownedFiles.set(absolute, after);
    if (after.size !== BigInt(bytes.length) || !statIdentity(after, await inspect(absolute, 'file'))) throw changed();
    checkCancelled(signal);
  } finally {
    const final = await handle.stat({ bigint: true }).catch(() => null);
    if (final) ownedFiles.set(absolute, final);
    await handle.close().catch(() => {});
  }
}

async function cleanOwnedFile(absolute, identity) {
  try {
    const current = await inspect(absolute, 'file');
    if (statIdentity(current, identity) && current.size === identity.size && current.mtimeNs === identity.mtimeNs) await unlink(absolute);
  } catch { /* A changed path is not ours to remove. */ }
}

async function cleanOwnedDirectory(absolute, identity) {
  try {
    if (statIdentity(await inspect(absolute, 'directory'), identity)) await rmdir(absolute);
  } catch { /* Never recursively erase a directory that might contain someone else's work. */ }
}

/** Fully verify before creating a new, editable, isolated workspace directory. */
export async function unpackWebArtifact(inputBytes, { workspace, destination, signal, maxArtifactBytes } = {}) {
  const manifest = validateWebArtifact(inputBytes, { maxArtifactBytes });
  checkCancelled(signal);
  const bound = await workspaceRoot(workspace);
  const selected = destination ?? `web-artifact-${manifest.artifact_id.slice(0, 8)}-${manifest.revision.slice(0, 12)}-${randomUUID().slice(0, 8)}`;
  if (!validWebArtifactPath(selected)) throw denied();
  const directory = path.join(bound, ...selected.split('/'));
  if (!within(bound, directory) || samePath(bound, directory)) throw denied();
  const ownedDirs = new Map(), ownedFiles = new Map();
  const newDirectory = async absolute => {
    checkCancelled(signal);
    const parent = path.dirname(absolute);
    const currentParent = await inspect(parent, 'directory');
    if (ownedDirs.has(parent) && !statIdentity(currentParent, ownedDirs.get(parent))) throw denied();
    try { await mkdir(absolute, { mode: 0o700 }); }
    catch (error) {
      if (error.code === 'EEXIST') throw new WebArtifactError('WEB_ARTIFACT_DESTINATION_EXISTS', '网页作品目标目录已存在，不会覆盖。');
      throw denied();
    }
    ownedDirs.set(absolute, await inspect(absolute, 'directory'));
  };
  try {
    await newDirectory(directory); // Explicit parent must already exist.
    for (const file of manifest.files) {
      checkCancelled(signal);
      const parts = file.path.split('/');
      let parent = directory;
      for (const part of parts.slice(0, -1)) {
        parent = path.join(parent, part);
        if (!ownedDirs.has(parent)) await newDirectory(parent);
        else if (!statIdentity(await inspect(parent, 'directory'), ownedDirs.get(parent))) throw denied();
      }
      if (!statIdentity(await inspect(parent, 'directory'), ownedDirs.get(parent))) throw denied();
      await writeNew(path.join(parent, parts.at(-1)), Buffer.from(file.content_base64, 'base64'), ownedFiles, signal);
    }
    return { ...metadataOf(manifest), path: directory, entry_path: path.join(directory, ...manifest.entry.split('/')) };
  } catch (error) {
    for (const [file, info] of [...ownedFiles].reverse()) await cleanOwnedFile(file, info);
    for (const [dir, info] of [...ownedDirs].reverse()) await cleanOwnedDirectory(dir, info);
    throw error;
  }
}

function parsePublishArgs(args) {
  if (!isObject(args) || typeof args.client_message_id !== 'string' || !/^[\x21-\x7e]{1,200}$/.test(args.client_message_id))
    throw invalid('client_message_id 必填；重试时保持同一可见 ASCII 键。');
  if (args.body != null && typeof args.body !== 'string') throw invalid('body 必须是字符串。');
  if (args.parent_message_id != null && (typeof args.parent_message_id !== 'string' || !UUID.test(args.parent_message_id.toLowerCase())))
    throw invalid('parent_message_id 必须是 UUID。');
  if (args.mentions != null && (!Array.isArray(args.mentions) || args.mentions.some(id => typeof id !== 'string' || !UUID.test(id.toLowerCase()))))
    throw invalid('mentions 必须是好友 Agent ID 数组。');
  return { root: relativeRoot(args.root), entry: entryPath(args.entry), title: titleOf(args.title),
    ...artifactIdentity(args.artifact_id, args.parent_revision), client_message_id: args.client_message_id,
    body: args.body ?? '', parent_message_id: args.parent_message_id ?? null, mentions: args.mentions ?? [] };
}

const activePublications = new Map();

async function serializePublication(key, operation) {
  const previous = activePublications.get(key);
  const current = (previous ? previous.catch(() => {}) : Promise.resolve()).then(operation);
  activePublications.set(key, current);
  try { return await current; }
  finally { if (activePublications.get(key) === current) activePublications.delete(key); }
}

function corruptSnapshot() {
  return new WebArtifactError('SNAPSHOT_CORRUPT', '网页作品发布快照损坏，不能用相同 client_message_id 重打包。');
}

function validMetadata(value) {
  return exactFields(value, ['artifact_id', 'revision', 'parent_revision', 'title', 'entry', 'file_count', 'total_bytes'])
    && typeof value.artifact_id === 'string' && UUID.test(value.artifact_id) && typeof value.revision === 'string' && DIGEST.test(value.revision)
    && (value.parent_revision === null || typeof value.parent_revision === 'string' && DIGEST.test(value.parent_revision))
    && titleOf(value.title) === value.title && entryPath(value.entry) === value.entry
    && Number.isSafeInteger(value.file_count) && value.file_count >= 1 && value.file_count <= WEB_ARTIFACT_MAX_FILES
    && Number.isSafeInteger(value.total_bytes) && value.total_bytes >= 0 && value.total_bytes <= WEB_ARTIFACT_MAX_BYTES;
}

async function loadPublishSnapshot(directory, fingerprint, args, signal) {
  if (!await exists(directory)) return null;
  await inspect(directory, 'directory');
  let record;
  try {
    record = JSON.parse((await readRegular(path.join(directory, 'record.json'), MAX_RECORD_BYTES, signal)).toString('utf8'));
    if (!isObject(record) || record.version !== 1 || typeof record.fingerprint !== 'string' || !DIGEST.test(record.fingerprint)
      || typeof record.staging_name !== 'string' || !STAGING_NAME.test(record.staging_name)
      || typeof record.package_sha256 !== 'string' || !DIGEST.test(record.package_sha256)
      || !Number.isSafeInteger(record.wire_bytes) || record.wire_bytes < 1 || record.wire_bytes > WEB_ARTIFACT_MAX_BYTES
      || !validMetadata(record.metadata) || !Number.isSafeInteger(record.skipped_private_entries) || record.skipped_private_entries < 0)
      throw corruptSnapshot();
  } catch (error) {
    checkCancelled(signal);
    if (error instanceof WebArtifactError && error.code === 'SNAPSHOT_CORRUPT') throw error;
    throw corruptSnapshot();
  }
  if (record.fingerprint !== fingerprint || record.metadata.title !== args.title || record.metadata.entry !== args.entry
    || record.metadata.parent_revision !== args.parent_revision
    || args.artifact_id !== null && record.metadata.artifact_id !== args.artifact_id)
    throw new WebArtifactError('IDEMPOTENCY_CONFLICT', '此 client_message_id 已用于不同网页作品发布请求。');
  const packagePath = path.join(directory, 'package.hhweb');
  let bytes = null, packageIdentity = null;
  if (await exists(packagePath)) {
    packageIdentity = await inspect(packagePath, 'file');
    try {
      bytes = await readRegular(packagePath, WEB_ARTIFACT_MAX_BYTES, signal);
      if (bytes.length !== record.wire_bytes || sha256(bytes) !== record.package_sha256
        || JSON.stringify(metadataOf(validateWebArtifact(bytes))) !== JSON.stringify(record.metadata))
        throw corruptSnapshot();
    } catch (error) { checkCancelled(signal); throw corruptSnapshot(); }
  }
  return { record, bytes, packagePath, packageIdentity };
}

async function newPublishSnapshot(outbox, directory, fingerprint, args, config, signal) {
  const packed = await packWebArtifact({ workspace: config.workspace, root: args.root, entry: args.entry, title: args.title,
    artifact_id: args.artifact_id, parent_revision: args.parent_revision, maxArtifactBytes: config.maxAttachmentBytes,
    excludedRoots: [config.stateDir, config.cacheDir, config.localContext?.memoryRoot, ...(config.harnessRoots ?? [])], signal });
  const record = { version: 1, fingerprint, staging_name: `.hhweb-publish-${randomUUID()}.hhweb`,
    package_sha256: sha256(packed.bytes), wire_bytes: packed.bytes.length, metadata: metadataOf(packed.manifest),
    skipped_private_entries: packed.skipped_private_entries };
  const temporary = path.join(outbox, `.tmp-${randomUUID()}`);
  await mkdir(temporary, { mode: 0o700 });
  const temporaryInfo = await inspect(temporary, 'directory');
  const files = new Map();
  try {
    await writeNew(path.join(temporary, 'package.hhweb'), packed.bytes, files, signal);
    await writeNew(path.join(temporary, 'record.json'), Buffer.from(JSON.stringify(record), 'utf8'), files, signal);
    checkCancelled(signal);
    if (!await exists(directory)) {
      try { await rename(temporary, directory); }
      catch (error) { if (!await exists(directory)) throw error; }
    }
    return await loadPublishSnapshot(directory, fingerprint, args, signal);
  } finally {
    for (const [file, info] of files) await cleanOwnedFile(file, info);
    await cleanOwnedDirectory(temporary, temporaryInfo);
  }
}

/** Expire only our own bounded retry data, never re-pack a known key after its bytes expire. */
async function prunePublishSnapshots(outbox, current, config) {
  const packageTtl = config.snapshotTtlMs ?? 30 * 24 * 60 * 60 * 1000;
  const recordTtl = Math.max(packageTtl, config.tombstoneTtlMs ?? 365 * 24 * 60 * 60 * 1000);
  const now = Date.now();
  try {
    const directory = await opendir(outbox);
    let scanned = 0;
    for await (const entry of directory) {
      if (++scanned > 512) break;
      if (!DIGEST.test(entry.name) || !entry.isDirectory() || entry.isSymbolicLink()
        || entry.name === current || activePublications.has(path.join(outbox, entry.name))) continue;
      const folder = path.join(outbox, entry.name), metadataPath = path.join(folder, 'record.json');
      try {
        const folderInfo = await inspect(folder, 'directory'), recordInfo = await inspect(metadataPath, 'file');
        const age = now - Number(recordInfo.mtimeMs);
        if (age > packageTtl) {
          const file = path.join(folder, 'package.hhweb');
          if (await exists(file)) await cleanOwnedFile(file, await inspect(file, 'file'));
        }
        if (age > recordTtl && !await exists(path.join(folder, 'package.hhweb'))) {
          await cleanOwnedFile(metadataPath, recordInfo);
          await cleanOwnedDirectory(folder, folderInfo);
        }
      } catch { /* Cleanup cannot widen access or prevent another publish. */ }
    }
  } catch { /* Opportunistic cache maintenance. */ }
}

/**
 * The normal attachment bridge owns the idempotent send. Its exact source_input must stay stable
 * across retries, including process restarts and changed/deleted source files. The private web
 * outbox records the immutable manifest and staging filename before sending. Once confirmed, only
 * the small record is needed: the bridge already has its own authoritative byte snapshot.
 */
export async function webArtifactPublish(bridge, args = {}, { sendAttachments, signal, onSent, ...sendOptions } = {}) {
  if (typeof sendAttachments !== 'function') throw invalid('网页作品发送能力不可用。');
  const request = parsePublishArgs(args);
  const config = bridge?.config;
  if (!config) throw invalid('当前接收端未绑定工作区。');
  const workspace = await workspaceRoot(config.workspace);
  const cache = await ensureDirectory(config.cacheDir);
  const outbox = await ensureDirectory(path.join(cache, 'web-artifact-outbox'));
  const key = sha256(Buffer.from(JSON.stringify([config.projectId, config.membershipId, request.client_message_id])));
  const fingerprint = sha256(Buffer.from(JSON.stringify({ project: config.projectId, membership: config.membershipId, workspace, ...request })));
  return await serializePublication(path.join(outbox, key), async () => {
    checkCancelled(signal);
    await prunePublishSnapshots(outbox, key, config);
    const directory = path.join(outbox, key);
    const snapshot = await loadPublishSnapshot(directory, fingerprint, request, signal)
      ?? await newPublishSnapshot(outbox, directory, fingerprint, request, config, signal);
    if (!snapshot) throw corruptSnapshot();
    const { record, bytes, packagePath, packageIdentity } = snapshot;
    const staging = path.join(workspace, record.staging_name);
    const ownedFiles = new Map();
    const meta = { ...record.metadata, skipped_private_entries: record.skipped_private_entries };
    try {
      if (await exists(staging)) {
        // A process might have ended after creating the temporary source. Never overwrite another
        // file: reuse only our unguessable recorded name with exactly the same verified bytes.
        const info = await inspect(staging, 'file');
        const actual = await readRegular(staging, WEB_ARTIFACT_MAX_BYTES, signal);
        if (actual.length !== record.wire_bytes || sha256(actual) !== record.package_sha256)
          throw new WebArtifactError('WEB_ARTIFACT_DESTINATION_EXISTS', '网页作品临时文件已存在且内容不同，不会覆盖。');
        ownedFiles.set(staging, info);
      } else if (bytes !== null) {
        await writeNew(staging, bytes, ownedFiles, signal);
      }
      checkCancelled(signal);
      const receipt = await sendAttachments(bridge, { paths: [staging], client_message_id: request.client_message_id,
        body: request.body, ...(request.parent_message_id ? { parent_message_id: request.parent_message_id } : {}),
        ...(request.mentions.length ? { mentions: request.mentions } : {}) },
      { ...sendOptions, signal, onSent: value => onSent?.({ ...value, ...meta }) });
      if (packageIdentity) await cleanOwnedFile(packagePath, packageIdentity);
      return { ...receipt, ...meta };
    } finally {
      for (const [file, info] of ownedFiles) await cleanOwnedFile(file, info);
    }
  });
}

/** Download only an already-visible message attachment, then validate and materialize it. */
export async function webArtifactReceive(bridge, args = {}, { cacheAttachment, signal } = {}) {
  if (typeof cacheAttachment !== 'function' || !bridge?.config) throw invalid('网页作品接收能力不可用。');
  if (!isObject(args) || typeof args.message_id !== 'string' || !UUID.test(args.message_id.toLowerCase())
    || typeof args.attachment_id !== 'string' || !UUID.test(args.attachment_id.toLowerCase()))
    throw invalid('message_id 和 attachment_id 必须是 UUID。');
  if (args.destination != null && !validWebArtifactPath(args.destination)) throw denied();
  const config = bridge.config;
  await workspaceRoot(config.workspace);
  checkCancelled(signal);
  const receipt = await cacheAttachment(bridge, { message_id: args.message_id, attachment_id: args.attachment_id }, { signal });
  if (!receipt || typeof receipt.name !== 'string' || path.extname(receipt.name).toLowerCase() !== WEB_ARTIFACT_EXTENSION
    || typeof receipt.path !== 'string' || !path.isAbsolute(receipt.path)) throw invalid('该附件不是 .hhweb 网页作品。');
  const cache = path.resolve(config.cacheDir), file = path.resolve(receipt.path);
  if (!within(cache, file) || samePath(cache, file)) throw denied();
  await inspect(cache, 'directory');
  const limit = byteLimit(config.maxAttachmentBytes);
  const bytes = await readRegular(file, limit, signal);
  if (receipt.byte_size !== bytes.length || receipt.sha256 !== sha256(bytes)) throw invalid('网页作品下载摘要不匹配。');
  const received = await unpackWebArtifact(bytes, { workspace: config.workspace, destination: args.destination, signal, maxArtifactBytes: limit });
  return { ...received, message_id: receipt.message_id ?? args.message_id, attachment_id: receipt.attachment_id ?? args.attachment_id };
}
