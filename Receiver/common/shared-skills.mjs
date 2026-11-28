// Hub-managed team Skill metadata normalization and safe local bundle staging/verification.
// Never scans or uploads private local receiver skill directories.
import { createHash, randomUUID } from 'node:crypto';
import { lstat, mkdir, readdir, readFile, realpath, rename, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { extensionFault } from './extensions.mjs';

const UUID = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i;
const SHA256_HEX = /^[a-f0-9]{64}$/;
const MAX_SKILLS = 128;
const MAX_FILES = 256;
const MAX_TOTAL_BYTES = 4 * 1024 * 1024;
const plain = value => value && typeof value === 'object' && !Array.isArray(value);
const text = (value, max, allowEmpty = false) => typeof value === 'string' && value.length <= max
  && (allowEmpty || value.trim().length > 0) && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value);

export const sharedSkillExtensionId = (id, version) => `shared-skill-${id.replaceAll('-', '').toLowerCase()}-v${version}`;

export function normalizeSharedSkills(items = [], { teamId = null } = {}) {
  if (!Array.isArray(items) || items.length > MAX_SKILLS) throw extensionFault('SHARED_SKILL_INVALID');
  let selectedTeam = teamId?.toLowerCase() ?? null;
  const seen = new Set();
  const result = items.map(item => {
    if (!plain(item)
      || !UUID.test(item.skill_id ?? '') || !UUID.test(item.team_id ?? '')
      || !Number.isSafeInteger(item.version) || item.version < 1 || item.version > 2147483647
      || item.extension_id !== sharedSkillExtensionId(item.skill_id, item.version)
      || !SHA256_HEX.test(item.definition_version ?? '')
      || !text(item.display_name, 200)
      || (item.description != null && !text(item.description, 1000, true))
      || typeof item.enabled !== 'boolean'
      || !Number.isSafeInteger(item.file_count) || item.file_count < 1 || item.file_count > MAX_FILES
      || !Number.isSafeInteger(item.total_bytes) || item.total_bytes < 0 || item.total_bytes > MAX_TOTAL_BYTES
      || seen.has(item.skill_id.toLowerCase())) {
      throw extensionFault('SHARED_SKILL_INVALID');
    }
    selectedTeam ??= item.team_id.toLowerCase();
    if (item.team_id.toLowerCase() !== selectedTeam) throw extensionFault('SHARED_SKILL_INVALID');
    seen.add(item.skill_id.toLowerCase());
    return {
      skill_id: item.skill_id.toLowerCase(),
      team_id: selectedTeam,
      version: item.version,
      extension_id: item.extension_id,
      definition_version: item.definition_version,
      display_name: item.display_name,
      ...(item.description ? { description: item.description } : {}),
      enabled: item.enabled,
      file_count: item.file_count,
      total_bytes: item.total_bytes,
    };
  });
  return result.sort((a, b) => a.extension_id < b.extension_id ? -1 : a.extension_id > b.extension_id ? 1 : 0);
}

const WINDOWS_INVALID_SEGMENT_CHARS = /[<>:"|?*]/;
const WINDOWS_RESERVED_DEVICE = /^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)/i;

/** Validates a portable POSIX relative path inside a Skill bundle (no traversal, drive letters, backslashes, Windows reserved/invalid names, or control chars). */
export function validateRelativeSkillPath(raw) {
  if (typeof raw !== 'string' || raw.length === 0 || raw.length > 512) throw extensionFault('SHARED_SKILL_INVALID');
  if (raw.includes('\\') || raw.startsWith('/') || raw.endsWith('/') || raw.includes(':') || /[\u0000-\u001f\u007f-\u009f]/.test(raw)) {
    throw extensionFault('SHARED_SKILL_INVALID');
  }
  const segments = raw.split('/');
  if (segments.length > 32) throw extensionFault('SHARED_SKILL_INVALID');
  for (const segment of segments) {
    if (!segment || segment === '.' || segment === '..' || segment.endsWith(' ') || segment.endsWith('.')
      || WINDOWS_INVALID_SEGMENT_CHARS.test(segment) || WINDOWS_RESERVED_DEVICE.test(segment)) {
      throw extensionFault('SHARED_SKILL_INVALID');
    }
  }
  return raw;
}

/** Computes canonical SHA-256 digest matching Hub SharedSkillRules.BundleDigest. */
export function computeSkillBundleDigest(files) {
  const hash = createHash('sha256');
  hash.update('shared-skill-bundle-v1\n', 'utf8');
  const sorted = [...files].sort((left, right) => left.path < right.path ? -1 : left.path > right.path ? 1 : 0);
  for (const file of sorted) {
    hash.update(`${Buffer.byteLength(file.path, 'utf8')}:${file.path}\n${file.byte_size}:${file.sha256}\n`, 'utf8');
  }
  return hash.digest('hex');
}

export function validateSkillBundlePayload(bundle, { expectedSkillId = null, expectedVersion = null, expectedDefinitionVersion = null } = {}) {
  if (!plain(bundle) || !plain(bundle.skill) || !Array.isArray(bundle.files)
    || bundle.files.length === 0 || bundle.files.length > MAX_FILES) {
    throw extensionFault('SHARED_SKILL_INVALID');
  }
  const [skill] = normalizeSharedSkills([bundle.skill]);
  if (!skill.enabled) throw extensionFault('EXTENSIONS_UNAVAILABLE');
  if (expectedSkillId && skill.skill_id !== expectedSkillId.toLowerCase()) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');
  if (expectedVersion != null && skill.version !== expectedVersion) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');
  if (expectedDefinitionVersion && skill.definition_version !== expectedDefinitionVersion) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');

  const seenLower = new Set();
  const directorySpellings = new Map();
  const decoded = [];
  let totalBytes = 0;
  let hasSkillMd = false;

  for (const entry of bundle.files) {
    if (!plain(entry) || typeof entry.content_base64 !== 'string') throw extensionFault('SHARED_SKILL_INVALID');
    const rel = validateRelativeSkillPath(entry.path);
    const lower = rel.toLowerCase();
    if (seenLower.has(lower)) throw extensionFault('SHARED_SKILL_INVALID');
    seenLower.add(lower);
    const parts = rel.split('/');
    for (let i = 1; i < parts.length; i++) {
      const dir = parts.slice(0, i).join('/');
      const dirLower = dir.toLowerCase();
      const prev = directorySpellings.get(dirLower);
      if (prev !== undefined && prev !== dir) throw extensionFault('SHARED_SKILL_INVALID');
      directorySpellings.set(dirLower, dir);
    }
    if (rel === 'SKILL.md') hasSkillMd = true;

    const bytes = Buffer.from(entry.content_base64, 'base64');
    if (bytes.toString('base64') !== entry.content_base64.replace(/\s+/g, '')) throw extensionFault('SHARED_SKILL_INVALID');
    totalBytes += bytes.length;
    if (totalBytes > MAX_TOTAL_BYTES) throw extensionFault('SHARED_SKILL_INVALID');
    const sha256 = createHash('sha256').update(bytes).digest('hex');
    if (entry.sha256 && entry.sha256 !== sha256) throw extensionFault('SHARED_SKILL_INVALID');
    if (entry.byte_size != null && entry.byte_size !== bytes.length) throw extensionFault('SHARED_SKILL_INVALID');
    decoded.push({ path: rel, bytes, byte_size: bytes.length, sha256 });
  }

  for (const file of decoded) {
    if (directorySpellings.has(file.path.toLowerCase())) throw extensionFault('SHARED_SKILL_INVALID');
  }
  if (!hasSkillMd) throw extensionFault('SHARED_SKILL_INVALID');

  const digest = computeSkillBundleDigest(decoded);
  if (digest !== skill.definition_version) throw extensionFault('EXTENSIONS_UNCONFIRMED');
  return { skill, files: decoded, digest, totalBytes };
}

export function skillCacheScopeDir({ stateDir, hubInstanceId, connectorId }) {
  const scopeHash = createHash('sha256').update(`${hubInstanceId ?? ''}\0${connectorId ?? ''}`).digest('hex').slice(0, 24);
  return path.join(stateDir, 'shared-skill-cache', scopeHash);
}

export function skillCacheEntryDir({ stateDir, hubInstanceId, connectorId, skillId, definitionVersion }) {
  return path.join(skillCacheScopeDir({ stateDir, hubInstanceId, connectorId }), skillId.toLowerCase(), definitionVersion);
}

function insideRoot(rootReal, targetReal) {
  const rel = path.relative(rootReal, targetReal);
  return rel === '' || (!rel.startsWith(`..${path.sep}`) && rel !== '..' && !path.isAbsolute(rel));
}

/** Verifies every path segment from `rootDir` down to `targetDir` is free of symlinks and stays inside `rootDir`. */
async function verifyNoSymlinkChain(rootDir, targetDir) {
  const rootInfo = await lstat(rootDir);
  if (!rootInfo.isDirectory() || rootInfo.isSymbolicLink()) return null;
  const realRoot = await realpath(rootDir);
  const rel = path.relative(path.resolve(rootDir), path.resolve(targetDir));
  if (rel.startsWith(`..${path.sep}`) || rel === '..' || path.isAbsolute(rel)) return null;
  let current = path.resolve(rootDir);
  for (const part of rel ? rel.split(path.sep) : []) {
    current = path.join(current, part);
    const info = await lstat(current);
    if (info.isSymbolicLink() || !info.isDirectory()) return null;
  }
  const realTarget = await realpath(current);
  if (!insideRoot(realRoot, realTarget)) return null;
  return { realRoot, realTarget };
}

async function walkVerifiedFiles(dir, realRoot, prefix = '', out = []) {
  const entries = await readdir(dir, { withFileTypes: true });
  for (const entry of entries) {
    const full = path.join(dir, entry.name);
    const info = await lstat(full);
    if (info.isSymbolicLink()) return null;
    const realEntry = await realpath(full);
    if (!insideRoot(realRoot, realEntry)) return null;
    const rel = prefix ? `${prefix}/${entry.name}` : entry.name;
    if (info.isDirectory()) {
      const sub = await walkVerifiedFiles(full, realRoot, rel, out);
      if (!sub) return null;
    } else if (info.isFile()) {
      out.push(rel);
    } else {
      return null;
    }
  }
  return out;
}

/**
 * Verifies an already-staged cache directory on disk without following symlinks at any parent or leaf level.
 * When `cacheRoot` is supplied, validates the full chain from `cacheRoot` down to `entryDir` and `filesRoot`.
 */
export async function verifyStagedSkillCache(entryDir, expectedDefinitionVersion, { cacheRoot = null } = {}) {
  try {
    let realEntry;
    if (cacheRoot) {
      const chain = await verifyNoSymlinkChain(cacheRoot, entryDir);
      if (!chain) return null;
      realEntry = chain.realTarget;
    } else {
      const entryInfo = await lstat(entryDir);
      if (!entryInfo.isDirectory() || entryInfo.isSymbolicLink()) return null;
      realEntry = await realpath(entryDir);
    }
    const manifestPath = path.join(entryDir, '.manifest.json');
    const info = await lstat(manifestPath);
    if (!info.isFile() || info.isSymbolicLink()) return null;
    if (!insideRoot(realEntry, await realpath(manifestPath))) return null;
    const manifest = JSON.parse(await readFile(manifestPath, 'utf8'));
    if (manifest?.definition_version !== expectedDefinitionVersion || !Array.isArray(manifest.files) || manifest.files.length === 0) {
      return null;
    }
    const filesRoot = path.join(entryDir, 'files');
    const rootInfo = await lstat(filesRoot);
    if (!rootInfo.isDirectory() || rootInfo.isSymbolicLink()) return null;
    const realFilesRoot = await realpath(filesRoot);
    if (!insideRoot(realEntry, realFilesRoot)) return null;
    const diskFiles = await walkVerifiedFiles(filesRoot, realFilesRoot);
    if (!diskFiles || diskFiles.length !== manifest.files.length) return null;
    const expectedSet = new Set(manifest.files.map(entry => entry.path));
    if (diskFiles.some(rel => !expectedSet.has(rel))) return null;
    const verified = [];
    for (const entry of manifest.files) {
      const rel = validateRelativeSkillPath(entry.path);
      const target = path.join(filesRoot, ...rel.split('/'));
      const fileInfo = await lstat(target);
      if (!fileInfo.isFile() || fileInfo.isSymbolicLink()) return null;
      if (!insideRoot(realFilesRoot, await realpath(target))) return null;
      const bytes = await readFile(target);
      const sha256 = createHash('sha256').update(bytes).digest('hex');
      if (sha256 !== entry.sha256 || bytes.length !== entry.byte_size) return null;
      verified.push({ path: rel, byte_size: bytes.length, sha256 });
    }
    if (computeSkillBundleDigest(verified) !== expectedDefinitionVersion) return null;
    return { entryDir, filesRoot, skillMdPath: path.join(filesRoot, 'SKILL.md'), files: verified, reused: true };
  } catch {
    return null;
  }
}

/**
 * Safely materializes a Hub-managed Skill bundle into an isolated, verified cache directory.
 * Idempotent for the same (hubInstanceId, connectorId, skillId, definitionVersion).
 * If a previous entry for the same digest is corrupt inside the managed cache, safely quarantines and rebuilds it.
 */
export async function stageSharedSkillBundle({ stateDir, hubInstanceId, connectorId, bundle, expectedSkillId, expectedVersion, expectedDefinitionVersion }) {
  const validated = validateSkillBundlePayload(bundle, { expectedSkillId, expectedVersion, expectedDefinitionVersion });
  const cacheRoot = skillCacheScopeDir({ stateDir, hubInstanceId, connectorId });
  const entryDir = skillCacheEntryDir({
    stateDir,
    hubInstanceId,
    connectorId,
    skillId: validated.skill.skill_id,
    definitionVersion: validated.digest,
  });
  const existing = await verifyStagedSkillCache(entryDir, validated.digest, { cacheRoot });
  if (existing) return { ...existing, skill: validated.skill };

  const parentDir = path.dirname(entryDir);
  await mkdir(parentDir, { recursive: true, mode: 0o700 });
  // Ensure the managed cache root and skill parent directory are real non-symlink directories before writing or healing.
  const parentChain = await verifyNoSymlinkChain(cacheRoot, parentDir);
  if (!parentChain) throw extensionFault('EXTENSIONS_UNCONFIRMED');

  // If a corrupt/incomplete entry already sits at entryDir inside our managed cache, remove it safely (never following symlinks).
  const staleEntry = await lstat(entryDir).catch(() => null);
  if (staleEntry) {
    if (staleEntry.isSymbolicLink()) throw extensionFault('EXTENSIONS_UNCONFIRMED');
    const quarantine = path.join(parentDir, `.corrupt-${randomUUID()}`);
    await rename(entryDir, quarantine).catch(() => {});
    await rm(quarantine, { recursive: true, force: true }).catch(() => {});
  }

  const stagingDir = path.join(parentDir, `.staging-${randomUUID()}`);
  const filesRoot = path.join(stagingDir, 'files');
  try {
    await mkdir(filesRoot, { recursive: true, mode: 0o700 });
    for (const file of validated.files) {
      const target = path.join(filesRoot, ...file.path.split('/'));
      await mkdir(path.dirname(target), { recursive: true, mode: 0o700 });
      await writeFile(target, file.bytes, { mode: 0o600, flag: 'wx' });
    }
    const manifest = {
      schema_version: 1,
      skill_id: validated.skill.skill_id,
      definition_version: validated.digest,
      files: validated.files.map(({ path: rel, byte_size, sha256 }) => ({ path: rel, byte_size, sha256 })),
    };
    await writeFile(path.join(stagingDir, '.manifest.json'), JSON.stringify(manifest) + '\n', { mode: 0o600, flag: 'wx' });
    try {
      await rename(stagingDir, entryDir);
    } catch (error) {
      // Another concurrent call may have populated the same immutable cache directory.
      const raced = await verifyStagedSkillCache(entryDir, validated.digest, { cacheRoot });
      if (raced) return { ...raced, skill: validated.skill };
      throw error;
    }
  } finally {
    await rm(stagingDir, { recursive: true, force: true }).catch(() => {});
  }
  const confirmed = await verifyStagedSkillCache(entryDir, validated.digest, { cacheRoot });
  if (!confirmed) throw extensionFault('EXTENSIONS_UNCONFIRMED');
  return { ...confirmed, reused: false, skill: validated.skill };
}

/**
 * Reads a verified cached Skill bundle for content-loaded fallback (e.g. Antigravity where no native Skill registry exists).
 * Explicitly labels itself as content-loaded, never claiming native registration.
 */
export async function readContentLoadedSkill(staged) {
  const body = await readFile(staged.skillMdPath, 'utf8');
  const relativeFiles = staged.files.filter(item => item.path !== 'SKILL.md').map(item => item.path);
  return {
    mode: 'content_loaded',
    nativeRegistered: false,
    skillMdPath: staged.skillMdPath,
    filesRoot: staged.filesRoot,
    body,
    relativeFiles,
  };
}
