import { constants } from 'node:fs';
import { lstat, realpath, open, opendir } from 'node:fs/promises';
import path from 'node:path';
import { isSingleLinkFile } from './public-file.mjs';

export const RESOURCE_MAX_BYTES = 1024 * 1024;
export const RESOURCE_MAX_ENTRIES = 500;
const privateParts = new Set(['.harness', '.git']);
const fault = code => Object.assign(new Error('Workspace resource unavailable.'), { resourceCode: code });

function hasPrivatePart(value) {
  return value.split(/[\\/]/u).some(part => privateParts.has(part.replace(/[. ]+$/u, '').toLowerCase()));
}

function samePath(left, right) {
  const a = path.resolve(left), b = path.resolve(right);
  return process.platform === 'win32' ? a.toLowerCase() === b.toLowerCase() : a === b;
}

function within(root, target) {
  const offset = path.relative(root, target);
  return offset === '' || (!path.isAbsolute(offset) && offset !== '..' && !offset.startsWith(`..${path.sep}`));
}

/** Trusted Receiver-private roots, not supplied by the resource request. Keep both configured
 * and canonical paths, even if a configured directory does not exist yet. */
export async function resolveResourceExclusions(values = []) {
  const roots = [];
  for (const value of values) {
    if (typeof value !== 'string' || !path.isAbsolute(value)) continue;
    const configured = path.resolve(value);
    const canonical = await realpath(configured).catch(() => null);
    for (const candidate of [configured, canonical]) {
      if (candidate && !roots.some(root => samePath(root, candidate))) roots.push(candidate);
    }
  }
  return roots;
}

function excluded(target, roots) { return hasPrivatePart(target) || roots.some(root => within(root, target)); }

export function validResourcePath(value) {
  if (typeof value !== 'string' || value.length > 2000 || /[\\:\x00-\x1f\x7f]/u.test(value) || value.startsWith('/')) return false;
  return value === '' || value.split('/').every(part => part.length > 0 && part !== '.' && part !== '..'
    && !/[. ]$/u.test(part) && !privateParts.has(part.toLowerCase()));
}

async function locate(root, relative, excludedRoots) {
  if (!validResourcePath(relative) || typeof root !== 'string' || !path.isAbsolute(root)) throw fault('invalid_path');
  if (excluded(root, excludedRoots)) throw fault('invalid_path');
  const rootInfo = await lstat(root);
  if (!rootInfo.isDirectory() || rootInfo.isSymbolicLink()) throw fault('unavailable');
  const resolvedRoot = await realpath(root);
  // Check actual directory identities as well as the request spelling. A
  // platform alias or ancestor link must not bypass a private path segment.
  if (!samePath(root, resolvedRoot) || excluded(resolvedRoot, excludedRoots)) throw fault('invalid_path');
  let current = resolvedRoot;
  for (const part of relative.split('/').filter(Boolean)) {
    current = path.join(current, part);
    if (excluded(current, excludedRoots)) throw fault('invalid_path');
    if ((await lstat(current)).isSymbolicLink()) throw fault('invalid_path');
  }
  const resolved = await realpath(current);
  if (!samePath(current, resolved) || excluded(resolved, excludedRoots) || !within(resolvedRoot, resolved)) throw fault('invalid_path');
  const info = await lstat(current, { bigint: true });
  if (info.isFile() && !isSingleLinkFile(info)) throw fault('invalid_path');
  return { target: current, resolved, info };
}

async function publicChild(root, relative, excludedRoots) {
  try { return await locate(root, relative, excludedRoots); }
  catch (error) {
    // A private/aliased child is omitted; it must not break the entire public
    // parent listing or reveal that a protected directory exists.
    if (error.resourceCode === 'invalid_path') return null;
    throw error;
  }
}

// Resource data remains transient: it is returned to the requesting desktop,
// never saved in receiver state, native prompts, public messages or logs.
export async function readWorkspaceResource(root, relative, operation, { excludedRoots = [] } = {}) {
  try {
    if (operation !== 'list' && operation !== 'read') throw fault('invalid_path');
    const privateRoots = await resolveResourceExclusions(excludedRoots);
    const located = await locate(root, relative, privateRoots);
    if (operation === 'list') {
      if (!located.info.isDirectory()) throw fault('unavailable');
      const entries = [];
      let truncated = false;
      let encodedBytes = 0;
      const directory = await opendir(located.target);
      for await (const entry of directory) {
        if (!validResourcePath(entry.name) || entry.isSymbolicLink() || !(entry.isDirectory() || entry.isFile())) continue;
        const child = await publicChild(root, relative ? `${relative}/${entry.name}` : entry.name, privateRoots);
        if (!child || child.info.isSymbolicLink() || !(child.info.isDirectory() || child.info.isFile())) continue;
        if (entries.length === RESOURCE_MAX_ENTRIES) { truncated = true; break; }
        const item = { name: entry.name, relative_path: relative ? `${relative}/${entry.name}` : entry.name,
          is_directory: child.info.isDirectory(), size_bytes: child.info.isDirectory() ? null : Number(child.info.size) };
        encodedBytes += Buffer.byteLength(JSON.stringify(item), 'utf8') + 1;
        if (encodedBytes > 1400 * 1024) { truncated = true; break; }
        entries.push(item);
      }
      if (!samePath(await realpath(located.target), located.resolved)) throw fault('unavailable');
      entries.sort((a, b) => Number(b.is_directory) - Number(a.is_directory) || a.name.localeCompare(b.name));
      return { state: 'ready', entries, truncated };
    }
    if (!located.info.isFile()) throw fault('unavailable');
    if (located.info.size > RESOURCE_MAX_BYTES) throw fault('too_large');
    const file = await open(located.target, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0));
    try {
      const current = await file.stat({ bigint: true });
      if (current.isFile() && !isSingleLinkFile(current)) throw fault('invalid_path');
      // Windows path stat reports dev=0 while descriptor stat reports a volume
      // serial. Compare the file index and canonical path there instead.
      if (!current.isFile() || process.platform !== 'win32' && current.dev !== located.info.dev || current.ino !== located.info.ino
        || !samePath(await realpath(located.target), located.resolved)) throw fault('unavailable');
      const buffer = Buffer.alloc(RESOURCE_MAX_BYTES + 1);
      let length = 0;
      while (length < buffer.length) {
        const { bytesRead } = await file.read(buffer, length, buffer.length - length, length);
        if (bytesRead === 0) break;
        length += bytesRead;
      }
      const after = await file.stat({ bigint: true });
      if (!isSingleLinkFile(after)) throw fault('invalid_path');
      if (length > RESOURCE_MAX_BYTES || after.size > BigInt(RESOURCE_MAX_BYTES)) throw fault('too_large');
      if (after.ino !== current.ino || process.platform !== 'win32' && after.dev !== current.dev
        || !samePath(await realpath(located.target), located.resolved)) throw fault('unavailable');
      return { state: 'ready', content_base64: buffer.subarray(0, length).toString('base64') };
    } finally { await file.close(); }
  } catch (error) {
    return { state: 'failed', error_code: error.resourceCode ?? 'unavailable' };
  }
}

/** Directory-only listing for the endpoint profile; files and symlinks are not advertised. */
export async function listWorkspaceDirectories(root, relative, { excludedRoots = [] } = {}) {
  try {
    const privateRoots = await resolveResourceExclusions(excludedRoots);
    const located = await locate(root, relative, privateRoots);
    if (!located.info.isDirectory()) throw fault('unavailable');
    const entries = [];
    let truncated = false;
    const directory = await opendir(located.target);
    for await (const entry of directory) {
      if (!entry.isDirectory() || entry.isSymbolicLink() || !validResourcePath(entry.name)) continue;
      const child = await publicChild(root, relative ? `${relative}/${entry.name}` : entry.name, privateRoots);
      if (!child || !child.info.isDirectory() || child.info.isSymbolicLink()) continue;
      if (entries.length === RESOURCE_MAX_ENTRIES) { truncated = true; break; }
      entries.push({ name: entry.name, relative_path: relative ? `${relative}/${entry.name}` : entry.name });
    }
    if (!samePath(await realpath(located.target), located.resolved)) throw fault('unavailable');
    entries.sort((a, b) => a.name.localeCompare(b.name));
    return { state: 'ready', entries, truncated };
  } catch (error) {
    return { state: 'failed', error_code: error.resourceCode ?? 'unavailable' };
  }
}

export class WorkspaceResourcesControl {
  constructor() { this.enabled = false; this.epoch = 0; this.syncing = null; }
  configure(enabled, hubInstanceId) {
    if (enabled !== this.enabled || hubInstanceId !== this.hubInstanceId) {
      this.enabled = enabled; this.hubInstanceId = hubInstanceId; this.epoch++;
    }
  }
  async sync({ hub, instanceId, routes, renew, excludedRoots = [] }) {
    if (!this.enabled) return;
    if (this.syncing) return this.syncing;
    const epoch = this.epoch;
    const operation = (async () => {
      if (renew && !await renew()) return;
      // A bounded sequential pass avoids multiplying file buffers and HTTP bodies.
      for (const route of routes) {
        if (epoch !== this.epoch || !this.enabled) return;
        const body = { membership_id: route.membershipId, receiver_instance_id: instanceId,
          generation: route.generation, workspace_request_id: route.requestId ?? null };
        const endpoint = `/api/v1/projects/${route.projectId}/receiver-resources/sync`;
        const reply = await hub.post(endpoint, body);
        const request = reply?.request;
        if (!request || epoch !== this.epoch || request.membership_id !== route.membershipId
          || request.receiver_instance_id !== instanceId || request.generation !== route.generation
          || (request.workspace_request_id ?? null) !== (route.requestId ?? null)
          || request.actual_path !== route.directory || !Number.isFinite(Date.parse(request.expires_at))
          || Date.parse(request.expires_at) <= Date.now()) continue;
        const receipt = { request_id: request.request_id,
          ...await readWorkspaceResource(route.localDirectory ?? route.directory, request.relative_path, request.operation, { excludedRoots }) };
        if (epoch !== this.epoch || Date.parse(request.expires_at) <= Date.now()) continue;
        await hub.post(endpoint, { ...body, receipt });
      }
    })();
    this.syncing = operation;
    try { await operation; } finally { if (this.syncing === operation) this.syncing = null; }
  }
}
