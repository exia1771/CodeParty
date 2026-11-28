// Pending Hub Skill requests are local definitions, not Hub-owned catalogs. A request is
// reported saved only after config.extensions was written; appearing in the catalog is a
// later, independent sync step. File contents and absolute paths never reach logs or Hub errors.
import { createHash } from 'node:crypto';
import { access, lstat, readFile } from 'node:fs/promises';
import { constants as fsConstants } from 'node:fs';
import path from 'node:path';
import { extensionConfigVersion, loadExtensionDefinitions, saveExtensions } from './extensions.mjs';
import { msg } from './locale.mjs';

const PENDING_ENDPOINT = '/api/v1/receiver-skill-requests';
const REPORT_ENDPOINT = '/api/v1/receiver-skill-requests/report';
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/;
const SKILL_ERROR_MAX = 200;

const text = (value, max) => typeof value === 'string' && value.length > 0 && value.length <= max
  && value.isWellFormed() && !CONTROL.test(value);
const absolute = value => text(value, 4096) && (path.isAbsolute(value) || path.win32.isAbsolute(value));
const slashPath = value => value.replaceAll('\\', '/');
const basenameOf = value => path.basename(slashPath(value));
const parentNameOf = value => path.posix.basename(path.posix.dirname(slashPath(value)));
const normalizedPath = value => {
  const normalized = path.posix.normalize(slashPath(value));
  return process.platform === 'win32' ? normalized.toLowerCase() : normalized;
};
const samePath = (left, right) => typeof left === 'string' && typeof right === 'string'
  && normalizedPath(left) === normalizedPath(right);
const requestIdOf = value => text(value, 128);
const safeError = value => {
  if (typeof value !== 'string') return undefined;
  const trimmed = value.trim();
  if (!trimmed || trimmed.length > SKILL_ERROR_MAX || !trimmed.isWellFormed() || CONTROL.test(trimmed)) return undefined;
  return trimmed;
};
const warn = (log, event, fields) => {
  try { log?.warn?.(event, fields); } catch { /* Diagnostics must never break the discovery loop. */ }
};
const fileExists = async file => {
  try { await access(file); return true; }
  catch { return false; }
};

const failure = error => {
  switch (error?.code) {
    case 'EXTENSIONS_CONFLICT': return msg('扩展配置冲突', 'Extension settings conflict');
    case 'EXTENSIONS_INVALID': return msg('扩展定义无效', 'Invalid extension definition');
    case 'EXTENSIONS_SAVE_FAILED': return msg('扩展配置写入失败', 'Failed to save extension settings');
    default: return msg('扩展配置写入失败', 'Failed to save extension settings');
  }
};

const saveFailure = error => {
  if (error?.code === 'EXTENSIONS_CONFLICT') return msg('扩展配置冲突', 'Extension settings conflict');
  return failure(error);
};

const skillFailure = error => error?.code === 'EXTENSIONS_INVALID'
  ? msg('路径不可用', 'Path unavailable')
  : msg('SKILL.md 不存在', 'SKILL.md not found');

function validExisting(items, requestPath) {
  return items.find(item => item?.kind === 'skill' && samePath(item?.skill?.path, requestPath)) ?? null;
}

function validDefinition(items, definition) {
  const collision = items.find(item => item?.extension_id === definition.extension_id);
  return !collision || samePath(collision?.skill?.path, definition.skill.path);
}

function displayNameOf(request) {
  const requested = request?.display_name;
  if (text(requested, 200) && requested.trim().length > 0) return requested.trim();
  const parent = parentNameOf(request.path);
  return text(parent, 200) ? parent : 'Skill';
}

function descriptionOf(request) {
  const value = request?.description;
  if (typeof value !== 'string' || !value.isWellFormed() || CONTROL.test(value)) return undefined;
  const trimmed = value.trim();
  return trimmed.length > 0 && trimmed.length <= 1000 ? trimmed : undefined;
}

function definitionFor(request) {
  const description = descriptionOf(request);
  return {
    extension_id: `skill-${createHash('sha256').update(request.path).digest('hex').slice(0, 12)}`,
    kind: 'skill',
    display_name: displayNameOf(request),
    ...(description ? { description } : {}),
    skill: { path: request.path },
  };
}

async function readConfig(configFile) {
  const config = JSON.parse(await readFile(configFile, 'utf8'));
  if (!config || typeof config !== 'object' || Array.isArray(config)) throw Object.assign(new Error('CONFIG_INVALID'), { code: 'CONFIG_INVALID' });
  const items = config.extensions ?? [];
  if (!Array.isArray(items)) throw Object.assign(new Error('CONFIG_INVALID'), { code: 'CONFIG_INVALID' });
  return { config, items };
}

export class SkillRequestsControl {
  constructor(options = {}) {
    this.save = options.save ?? saveExtensions;
    this.enabled = false;
    this.configFile = null;
    this.epoch = 0;
    this.syncing = null;
    // Request ids already answered in this process. A failed report removes the id so the
    // next poll retries; a written definition is found again by path and never duplicated.
    this.seen = new Set();
  }

  configure(enabled, configFile) {
    const nextEnabled = enabled === true;
    const nextFile = typeof configFile === 'string' && configFile.length > 0 ? configFile : null;
    if (nextEnabled !== this.enabled || nextFile !== this.configFile) {
      this.enabled = nextEnabled;
      this.configFile = nextFile;
      this.epoch++;
    }
  }

  async sync({ hub, instanceId, renew, extensions, log } = {}) {
    if (!this.enabled || !this.configFile) return;
    if (this.syncing) return this.syncing;
    const configFile = this.configFile;
    const epoch = this.epoch;
    // A configured path that does not exist (for example during installation) is treated
    // like no config file: no fetch and no invented receipt. The next poll retries.
    if (!await fileExists(configFile)) return;

    const operation = (async () => {
      if (typeof renew !== 'function' || !await renew()) return;
      if (!this.enabled || this.configFile !== configFile || this.epoch !== epoch) return;

      let view;
      try {
        view = await hub.get(PENDING_ENDPOINT, { receiver_instance_id: instanceId });
      } catch (error) {
        // An older Hub has no request channel; that is not a receiver fault.
        if (error?.status === 404) return;
        warn(log, 'skill-requests-fetch-failed', { code: error?.code ?? 'UNKNOWN', status: error?.status ?? 0 });
        return;
      }
      if (!Array.isArray(view?.requests)) {
        warn(log, 'skill-requests-invalid', { code: 'INVALID_VIEW' });
        return;
      }
      const requests = view.requests.filter(request => requestIdOf(request?.request_id)
        && (request?.status === undefined || request.status === 'pending'));
      if (!requests.length) return;

      for (const request of requests) {
        if (!this.enabled || this.configFile !== configFile || this.epoch !== epoch) return;
        const requestId = request.request_id;
        if (this.seen.has(requestId)) continue;
        this.seen.add(requestId);
        let result;
        try {
          result = await this.#apply({ request, configFile, extensions, log });
        } catch (error) {
          // Unexpected local I/O failures are reported as a short failed receipt, never as
          // a saved request and never with the local path or file contents.
          this.seen.delete(requestId);
          warn(log, 'skill-request-failed', { requestId, code: error?.code ?? 'UNKNOWN' });
          result = { status: 'failed', error: failure(error) };
        }
        const reported = await this.#report({ hub, instanceId, requestId, status: result.status, error: result.error, log });
        if (!reported) {
          // The Hub still considers this request pending. The next poll re-reads config,
          // finds the same definition by path and only re-sends the receipt.
          this.seen.delete(requestId);
          continue;
        }
        this.seen.add(requestId);
        if (result.extensionId) {
          try { log?.info?.('skill-request-saved', { requestId, extensionId: result.extensionId }); }
          catch { /* logging is best effort */ }
        }
      }
    })();

    this.syncing = operation;
    try { await operation; }
    finally { if (this.syncing === operation) this.syncing = null; }
  }

  async #apply({ request, configFile, extensions, log }) {
    const requestPath = request?.path;
    if (!text(requestPath, 4096)) return { status: 'failed', error: msg('路径不可用', 'Path unavailable') };
    if (!absolute(requestPath)) return { status: 'failed', error: msg('路径不是绝对路径', 'Path is not absolute') };
    if (basenameOf(requestPath) !== 'SKILL.md') return { status: 'failed', error: msg('路径不是 SKILL.md', 'Path is not SKILL.md') };
    try {
      const info = await lstat(requestPath);
      if (!info.isFile() || info.isSymbolicLink()) return { status: 'failed', error: msg('SKILL.md 不存在', 'SKILL.md not found') };
      await access(requestPath, fsConstants.R_OK);
    } catch {
      return { status: 'failed', error: msg('SKILL.md 不存在', 'SKILL.md not found') };
    }

    let read;
    try { read = await readConfig(configFile); }
    catch { return { status: 'failed', error: msg('扩展配置不可用', 'Extension settings unavailable') }; }

    let expectedVersion;
    try { expectedVersion = extensionConfigVersion(read.items); }
    catch { return { status: 'failed', error: msg('扩展配置无效', 'Invalid extension settings') }; }

    const existing = validExisting(read.items, requestPath);
    if (existing) {
      // A restarted process may have the definition on disk but not in the in-memory catalog
      // yet (e.g. the management page saved it while running). Restore it before reporting saved.
      try { extensions?.addLocalDefinition?.(existing); }
      catch (error) { warn(log, 'skill-request-catalog-update-failed', { requestId: request.request_id, code: error?.code ?? 'UNKNOWN' }); }
      return { status: 'saved' };
    }

    const definition = definitionFor({ ...request, path: requestPath });
    if (!validDefinition(read.items, definition)) return { status: 'failed', error: msg('扩展标识冲突', 'Extension ID conflict') };

    let loaded;
    try { [loaded] = await loadExtensionDefinitions([definition]); }
    catch (error) {
      warn(log, 'skill-request-path-unavailable', { requestId: request.request_id, code: error?.code ?? 'UNKNOWN' });
      return { status: 'failed', error: skillFailure(error) };
    }

    let saved;
    try {
      saved = await this.save(configFile, [...read.items, loaded], expectedVersion);
    } catch (error) {
      if (error?.code !== 'EXTENSIONS_CONFLICT') {
        warn(log, 'skill-request-save-failed', { requestId: request.request_id, code: error?.code ?? 'UNKNOWN' });
        return { status: 'failed', error: saveFailure(error) };
      }
      // One retry after a fresh read: another local writer may have added an unrelated
      // definition between our read and save. A matching Skill path is already saved.
      let retry;
      try {
        retry = await readConfig(configFile);
        expectedVersion = extensionConfigVersion(retry.items);
      } catch {
        return { status: 'failed', error: msg('扩展配置冲突', 'Extension settings conflict') };
      }
      const retryExisting = validExisting(retry.items, requestPath);
      if (retryExisting) {
        // The concurrent writer added the same path; restore it into the live catalog before
        // reporting saved, exactly like the main existing-definition branch.
        try { extensions?.addLocalDefinition?.(retryExisting); }
        catch (error) { warn(log, 'skill-request-catalog-update-failed', { requestId: request.request_id, code: error?.code ?? 'UNKNOWN' }); }
        return { status: 'saved' };
      }
      if (!validDefinition(retry.items, definition)) return { status: 'failed', error: msg('扩展标识冲突', 'Extension ID conflict') };
      try {
        saved = await this.save(configFile, [...retry.items, loaded], expectedVersion);
      } catch (retryError) {
        warn(log, 'skill-request-save-failed', { requestId: request.request_id, code: retryError?.code ?? 'UNKNOWN' });
        return { status: 'failed', error: saveFailure(retryError) };
      }
    }

    const persisted = saved?.find(item => item.extension_id === loaded.extension_id) ?? loaded;
    try { extensions?.addLocalDefinition?.(persisted); }
    catch (error) { warn(log, 'skill-request-catalog-update-failed', { requestId: request.request_id, code: error?.code ?? 'UNKNOWN' }); }
    return { status: 'saved', extensionId: persisted.extension_id };
  }

  async #report({ hub, instanceId, requestId, status, error, log }) {
    const short = safeError(error);
    try {
      await hub.post(REPORT_ENDPOINT, {
        receiver_instance_id: instanceId,
        request_id: requestId,
        status,
        ...(short ? { error: short } : {}),
      });
      return true;
    } catch (reportError) {
      warn(log, 'skill-request-report-failed', { requestId, status,
        code: reportError?.code ?? 'UNKNOWN', httpStatus: reportError?.status ?? 0 });
      return false;
    }
  }
}
