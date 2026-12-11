// Connector-side Memory switch sync. The Hub may request a switch change, but the
// Receiver applies it to its own local file and answers with a receipt. No note
// metadata or body is ever part of this exchange.
import { memorySettingsSnapshot, readMemorySettings, writeMemorySettings } from './memory-settings.mjs';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const SCOPES = new Set(['conversation', 'friend', 'global']);
const fault = code => Object.assign(new Error(code), { code });

export function memorySettingsErrorCode(error) {
  const code = typeof error?.code === 'string' ? error.code : '';
  if (code === 'MEMORY_SETTINGS_CORRUPT') return 'corrupt';
  if (code === 'MEMORY_SETTINGS_CONFLICT') return 'conflict';
  if (code === 'MEMORY_SETTINGS_BUSY') return 'busy';
  if (code === 'MEMORY_SETTINGS_UNAVAILABLE') return 'unavailable';
  return 'unavailable';
}

const safeRevision = value => Number.isSafeInteger(value) && value >= 0;
const sameId = (left, right) => String(left ?? '').toLowerCase() === String(right ?? '').toLowerCase();
const validScopes = value => value !== null && typeof value === 'object' && !Array.isArray(value)
  && Object.keys(value).length === 3 && [...SCOPES].every(scope => typeof value[scope] === 'boolean')
  && Object.keys(value).every(scope => SCOPES.has(scope));

function validRequest(request, instanceId, now) {
  return request !== null && typeof request === 'object' && request.operation === 'update'
    && typeof request.request_id === 'string' && UUID.test(request.request_id)
    && sameId(request.receiver_instance_id, instanceId)
    && safeRevision(request.expected_revision) && typeof request.enabled === 'boolean'
    && validScopes(request.scopes)
    && typeof request.expires_at === 'string' && Number.isFinite(Date.parse(request.expires_at))
    && Date.parse(request.expires_at) > now;
}

/** One settings exchange at a time; an overlapping tick reuses the in-flight promise. */
export class MemorySettingsSync {
  #read;
  #write;
  #now;
  #running = null;

  constructor({ read = readMemorySettings, write = writeMemorySettings, now = () => Date.now() } = {}) {
    this.#read = read;
    this.#write = write;
    this.#now = now;
    this.enabled = false;
    this.instanceId = null;
  }

  configure(enabled, instanceId) {
    this.enabled = enabled === true;
    this.instanceId = instanceId ?? null;
  }

  sync({ hub, stateDir, hubInstanceId, onError = () => {} }) {
    if (!this.enabled || !this.instanceId || !hubInstanceId) return Promise.resolve();
    if (this.#running) return this.#running;
    this.#running = this.#exchange(hub, stateDir, hubInstanceId, onError)
      .finally(() => { this.#running = null; });
    return this.#running;
  }

  async #exchange(hub, stateDir, hubInstanceId, onError) {
    const url = '/api/v1/receiver-memory/settings/sync';
    let current = null, readError = null;
    try { current = await this.#read({ stateDir, hubInstanceId }); }
    catch (error) { readError = memorySettingsErrorCode(error); }
    try {
      const response = await hub.post(url, {
        receiver_instance_id: this.instanceId,
        ...(current ? { state: memorySettingsSnapshot(current) } : { error_code: readError ?? 'unavailable' }),
      });
      const request = response?.request;
      if (!request) return;
      if (!validRequest(request, this.instanceId, this.#now())) {
        if (typeof request?.request_id === 'string' && UUID.test(request.request_id))
          await this.#receipt(hub, url, current, { request_id: request.request_id, state: 'failed', error_code: 'stale' });
        return;
      }
      let receipt, saved = current;
      try {
        if (!current) throw fault(readError === 'corrupt' ? 'MEMORY_SETTINGS_CORRUPT' : 'MEMORY_SETTINGS_UNAVAILABLE');
        if (request.expected_revision !== current.revision) throw fault('MEMORY_SETTINGS_CONFLICT');
        saved = await this.#write({ stateDir, hubInstanceId }, current.revision,
          { enabled: request.enabled, scopes: request.scopes });
        receipt = { request_id: request.request_id, state: 'ready', settings: memorySettingsSnapshot(saved) };
      } catch (error) {
        receipt = { request_id: request.request_id, state: 'failed', error_code: memorySettingsErrorCode(error) };
      }
      await this.#receipt(hub, url, saved, receipt);
    } catch (error) {
      onError(error);
    }
  }

  #receipt(hub, url, state, receipt) {
    return hub.post(url, {
      receiver_instance_id: this.instanceId,
      ...(state ? { state: memorySettingsSnapshot(state) } : {}),
      receipt,
    });
  }
}
