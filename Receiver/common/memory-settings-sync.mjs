// Connector-side Memory switch sync. The Hub may request a switch change, but the
// Receiver applies it to its own local file and answers with a receipt. No note
// metadata or body is ever part of this exchange.
import { memorySettingsSnapshot, readMemorySettings, writeMemorySettings } from './memory-settings.mjs';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const SCOPES = new Set(['conversation', 'friend', 'global']);
const STALE_RETRY_MS = 30_000;
const fault = code => Object.assign(new Error(code), { code });
const participationStale = error => error?.status === 409 && error.code === 'PARTICIPATION_STALE';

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
  #retryAfter = 0;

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

  sync({ hub, stateDir, hubInstanceId, renew = () => true, onError = () => {} }) {
    if (!this.enabled || !this.instanceId || !hubInstanceId || this.#now() < this.#retryAfter) return Promise.resolve();
    if (this.#running) return this.#running;
    this.#running = this.#exchange(hub, stateDir, hubInstanceId, renew, onError)
      .finally(() => { this.#running = null; });
    return this.#running;
  }

  async #exchange(hub, stateDir, hubInstanceId, renew, onError) {
    const url = '/api/v1/receiver-memory/settings/sync';
    const post = async body => {
      try { return await hub.post(url, body); }
      catch (error) {
        if (!participationStale(error) || !await renew(true)) throw error;
        return hub.post(url, body);
      }
    };
    try {
      if (!await renew(false)) return;
      let current = null, readError = null;
      try { current = await this.#read({ stateDir, hubInstanceId }); }
      catch (error) { readError = memorySettingsErrorCode(error); }
      const response = await post({
        receiver_instance_id: this.instanceId,
        ...(current ? { state: memorySettingsSnapshot(current) } : { error_code: readError ?? 'unavailable' }),
      });
      const request = response?.request;
      if (!request) { this.#retryAfter = 0; return; }
      if (!validRequest(request, this.instanceId, this.#now())) {
        if (typeof request?.request_id === 'string' && UUID.test(request.request_id))
          await this.#receipt(post, current, { request_id: request.request_id, state: 'failed', error_code: 'stale' });
        this.#retryAfter = 0;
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
      await this.#receipt(post, saved, receipt);
      this.#retryAfter = 0;
    } catch (error) {
      if (participationStale(error)) {
        const alreadyReported = this.#retryAfter !== 0;
        this.#retryAfter = this.#now() + STALE_RETRY_MS;
        if (alreadyReported) return;
      }
      onError(error);
    }
  }

  #receipt(post, state, receipt) {
    return post({
      receiver_instance_id: this.instanceId,
      ...(state ? { state: memorySettingsSnapshot(state) } : {}),
      receipt,
    });
  }
}
