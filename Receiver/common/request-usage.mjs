// Durable per-model-request queue (Hub contract: friend-usage-dashboard.md §模型请求明细).
//
// A row exists only when the native adapter observed a stable request/response identity and
// its own usage. The queue is independent from the completed-turn ledger: it never feeds
// turn/Run/lifetime totals, and it waits for the parent turn's ACK before sending.
import { createHash } from 'node:crypto';
import { mkdir, readFile, rename, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { usageCounters as turnUsageCounters } from './usage-ledger.mjs';

const VERSION = 1;
const HEX64 = /^[a-f0-9]{64}$/;
const ACK_HISTORY = 8192;
const fault = code => Object.assign(new Error(code), { code });
const digest = value => createHash('sha256').update(value).digest('hex');
const text = (value, max) => typeof value === 'string' && value.length > 0 && value.length <= max
  && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value) ? value : null;
const time = value => {
  if (value === null || value === undefined) return null;
  const date = value instanceof Date ? value : new Date(value);
  return Number.isFinite(date.getTime()) ? date.toISOString() : null;
};

const emptyState = () => ({ version: VERSION, items: {}, acknowledged: {}, sequence: 0 });

function validateState(state) {
  if (!state || state.version !== VERSION || typeof state.items !== 'object' || state.items === null
    || Array.isArray(state.items) || typeof state.acknowledged !== 'object' || state.acknowledged === null
    || Array.isArray(state.acknowledged)) throw fault('REQUEST_USAGE_UNSUPPORTED');
  return state;
}

/** Namespaced hash of a stable native response id; never store the native id itself. */
export function requestUsageKey(source, nativeRequestId) {
  const name = text(source, 200), id = text(nativeRequestId, 512);
  if (!name || !id || /[\u0000-\u001f]/.test(name)) throw fault('REQUEST_USAGE_KEY_INVALID');
  return digest(`receiver-request/v1\0${name}\0${id}`);
}

/** Hub contract: request_id = SHA256(session_key + ":" + request_key). */
export function requestUsageId(sessionKey, requestKey) {
  if (!HEX64.test(sessionKey ?? '') || !HEX64.test(requestKey ?? '')) throw fault('REQUEST_USAGE_KEY_INVALID');
  return digest(`${sessionKey}:${requestKey}`);
}

const modelBlock = value => {
  if (value === null || value === undefined) return null;
  const modelId = text(value.model_id, 512);
  if (!modelId) throw fault('REQUEST_USAGE_INVALID');
  return { provider: text(value.provider, 200), model_id: modelId };
};

const STATUS = new Set(['unknown', 'succeeded', 'failed', 'cancelled']);

/** One adapter observation → the safe row the Hub accepts. Null counters stay unknown. */
export function normalizeRequest({ entryId, requestKey, source, model, status, counters, occurredAt, observedAt }) {
  if (!HEX64.test(entryId ?? '') || !HEX64.test(requestKey ?? '')) throw fault('REQUEST_USAGE_KEY_INVALID');
  if (!text(source, 200) || !STATUS.has(status)) throw fault('REQUEST_USAGE_INVALID');
  const observed = time(observedAt) ?? new Date().toISOString();
  const countersInput = {
    input: counters?.input ?? counters?.inputTokens,
    output: counters?.output ?? counters?.outputTokens,
    cached: counters?.cached ?? counters?.cachedInputTokens,
    reasoning: counters?.reasoning ?? counters?.reasoningOutputTokens,
    written: counters?.written ?? counters?.cacheWriteInputTokens,
  };
  return {
    entry_id: entryId,
    request_key: requestKey,
    source,
    model: modelBlock(model),
    started_at: null,
    occurred_at: time(occurredAt),
    observed_at: observed,
    status,
    usage: turnUsageCounters(countersInput, { source: `${source}.usage` }),
    duration_ms: null,
    ttft_ms: null,
    http_status: null,
    cost: null,
  };
}

const contentOf = row => JSON.stringify({
  entry_id: row.entry_id, request_key: row.request_key, source: row.source, model: row.model,
  started_at: row.started_at, occurred_at: row.occurred_at, status: row.status, usage: row.usage,
  duration_ms: row.duration_ms, ttft_ms: row.ttft_ms, http_status: row.http_status, cost: row.cost,
});

export class RequestUsageLedger {
  #dir;
  #file;
  #state = emptyState();
  #loaded = false;
  #loading = null;
  #writing = Promise.resolve();

  constructor(dir) {
    this.#dir = dir;
    this.#file = path.join(dir, 'request-usage.json');
  }

  get file() { return this.#file; }

  static async open(dir) {
    const ledger = new RequestUsageLedger(dir);
    await ledger.load();
    return ledger;
  }

  async load() {
    if (this.#loaded) return this;
    if (!this.#loading) {
      this.#loading = (async () => {
        await mkdir(this.#dir, { recursive: true });
        let raw = null;
        try { raw = JSON.parse(await readFile(this.#file, 'utf8')); }
        catch (error) {
          if (error.code !== 'ENOENT') {
            await rename(this.#file, `${this.#file}.corrupt-${Date.now()}`).catch(() => {});
            raw = null;
          }
        }
        this.#state = raw === null ? emptyState() : validateState(raw);
        this.#loaded = true;
        return this;
      })();
    }
    return this.#loading;
  }

  async #persist() {
    const payload = `${JSON.stringify(this.#state, null, 2)}\n`;
    this.#writing = this.#writing.then(async () => {
      const temporary = `${this.#file}.tmp`;
      await writeFile(temporary, payload, { mode: 0o600 });
      await rename(temporary, this.#file);
    });
    return this.#writing;
  }

  /**
   * Link observations to an already recorded (not necessarily acknowledged) turn. The same
   * request keeps its row while the content is unchanged; a real update bumps revision.
   */
  async recordTurnRequests({ hubInstanceId, connectorId, entryId, sessionKey, requests = [], observedAt = new Date() }) {
    await this.load();
    if (typeof connectorId !== 'string' || !connectorId || !Array.isArray(requests)) return 0;
    let changed = 0;
    for (const request of requests) {
      const requestKey = requestUsageKey(request.source, request.nativeRequestId);
      const requestId = requestUsageId(sessionKey, requestKey);
      const next = normalizeRequest({ entryId, requestKey, source: request.source, model: request.model,
        status: request.status, counters: request.counters, occurredAt: request.occurredAt, observedAt });
      const existing = this.#state.items[requestId];
      if (!existing) {
        const acked = this.#state.acknowledged[requestId];
        const acknowledged = acked && typeof acked === 'object' ? acked : null;
        // Freeze the first known native stop time even after the row was ACKed.
        if (acknowledged?.occurred_at) next.occurred_at = acknowledged.occurred_at;
        const contentDigest = digest(contentOf(next));
        // Already delivered unchanged: a late duplicate must not become a new row.
        if (acknowledged?.digest === contentDigest) continue;
        this.#state.sequence += 1;
        this.#state.items[requestId] = { request_id: requestId,
          // A real change after an ACK is a newer snapshot of the same request.
          revision: acknowledged ? acknowledged.revision + 1 : typeof acked === 'number' ? acked + 1 : 1, ...next,
          hub_instance_id: hubInstanceId, connector_id: connectorId, sequence: this.#state.sequence };
        changed += 1;
        continue;
      }
      // The parent turn linkage is immutable; a different parent is not an update.
      if (existing.entry_id !== entryId) continue;
      // The first observed native stop time wins; a replay must not move the request date.
      if (existing.occurred_at) next.occurred_at = existing.occurred_at;
      if (contentOf(existing) === contentOf(next)) continue;
      this.#state.items[requestId] = { ...existing, ...next, revision: existing.revision + 1 };
      changed += 1;
    }
    if (changed) await this.#persist();
    return changed;
  }

  /** Rows ready to send: parent turn already acknowledged by the Hub, oldest first. */
  async pending({ hubInstanceId, connectorId, parentAcknowledged = async () => true } = {}) {
    await this.load();
    if (typeof connectorId !== 'string' || !connectorId) return [];
    const rows = [];
    for (const row of Object.values(this.#state.items)) {
      if (row.hub_instance_id !== hubInstanceId || row.connector_id !== connectorId) continue;
      if (!await parentAcknowledged(row.entry_id)) continue;
      rows.push(structuredClone(row));
    }
    return rows.sort((left, right) => left.sequence - right.sequence);
  }

  /** Drop only the revisions the Hub acknowledged; a newer local revision stays pending. */
  async acknowledge(accepted = []) {
    await this.load();
    let removed = 0;
    for (const item of accepted) {
      const requestId = item?.request_id;
      const revision = item?.revision;
      const row = this.#state.items[requestId];
      if (!row || !Number.isSafeInteger(revision) || revision < row.revision) continue;
      delete this.#state.items[requestId];
      this.#state.acknowledged[requestId] = { revision, digest: digest(contentOf(row)),
        occurred_at: row.occurred_at ?? null };
      removed += 1;
    }
    if (removed) {
      const entries = Object.entries(this.#state.acknowledged)
        .sort((left, right) => right[1].revision - left[1].revision).slice(0, ACK_HISTORY);
      this.#state.acknowledged = Object.fromEntries(entries);
      await this.#persist();
    }
    return removed;
  }
}

const wireEntry = row => ({
  request_id: row.request_id,
  entry_id: row.entry_id,
  request_key: row.request_key,
  revision: row.revision,
  source: row.source,
  model: row.model,
  started_at: row.started_at,
  occurred_at: row.occurred_at,
  observed_at: row.observed_at,
  status: row.status,
  usage: row.usage,
  duration_ms: row.duration_ms,
  ttft_ms: row.ttft_ms,
  http_status: row.http_status,
  cost: row.cost,
});

/**
 * Sync worker for `POST /api/v1/receiver-request-usage/sync`. It only runs after the turn
 * worker proved the connector, and only sends rows whose parent entry is acknowledged.
 */
export class RequestUsageSync {
  #ledger;
  #now;
  #retryBaseMs;
  #retryMaxMs;
  #batchSize;

  constructor(ledger, { now = () => Date.now(), retryBaseMs = 1000, retryMaxMs = 60000, batchSize = 64 } = {}) {
    this.#ledger = ledger;
    this.#now = now;
    this.#retryBaseMs = retryBaseMs;
    this.#retryMaxMs = retryMaxMs;
    this.#batchSize = Math.min(64, Math.max(1, batchSize));
    this.enabled = false;
    this.hubInstanceId = null;
    this.instanceId = null;
    this.epoch = 0;
    this.syncing = null;
    this.failures = 0;
    this.retryAt = 0;
  }

  configure(enabled, hubInstanceId, instanceId) {
    if (enabled !== this.enabled || hubInstanceId !== this.hubInstanceId || instanceId !== this.instanceId) {
      this.epoch++;
      this.syncing = null;
      this.failures = 0;
      this.retryAt = 0;
    }
    this.enabled = enabled === true;
    this.hubInstanceId = hubInstanceId ?? null;
    this.instanceId = instanceId ?? null;
  }

  async sync({ hub, connectorId, parentAcknowledged }) {
    if (!this.enabled || !this.hubInstanceId || !this.instanceId || !connectorId) return { accepted: 0, sent: 0 };
    if (this.syncing) return this.syncing;
    if (this.#now() < this.retryAt) return { accepted: 0, sent: 0 };
    const epoch = this.epoch, hubInstanceId = this.hubInstanceId, instanceId = this.instanceId;
    const current = () => this.enabled && this.epoch === epoch && this.hubInstanceId === hubInstanceId
      && this.instanceId === instanceId;
    const operation = (async () => {
      let sent = 0, accepted = 0;
      for (;;) {
        const pending = await this.#ledger.pending({ hubInstanceId, connectorId, parentAcknowledged });
        if (!pending.length) break;
        if (!current()) throw fault('REQUEST_USAGE_SYNC_STALE');
        const batch = pending.slice(0, this.#batchSize);
        const result = await hub.post('/api/v1/receiver-request-usage/sync',
          { receiver_instance_id: instanceId, entries: batch.map(wireEntry) });
        if (!current()) throw fault('REQUEST_USAGE_SYNC_STALE');
        if (!result || typeof result.connector_id !== 'string' || !Array.isArray(result.accepted))
          throw fault('REQUEST_USAGE_SYNC_RESPONSE_INVALID');
        if (result.connector_id !== connectorId) throw fault('REQUEST_USAGE_SYNC_CONNECTOR_CHANGED');
        const wanted = new Map(batch.map(row => [row.request_id, row.revision]));
        const acknowledged = [];
        const seen = new Set();
        for (const item of result.accepted) {
          if (!wanted.has(item?.request_id) || seen.has(item.request_id)) continue;
          if (!Number.isSafeInteger(item.revision) || item.revision < wanted.get(item.request_id)) continue;
          seen.add(item.request_id);
          acknowledged.push({ request_id: item.request_id, revision: item.revision });
        }
        sent += batch.length;
        if (acknowledged.length) accepted += await this.#ledger.acknowledge(acknowledged);
        // A partial ACK leaves the rest durable; retry later rather than spinning.
        if (acknowledged.length !== batch.length) break;
      }
      this.failures = 0;
      this.retryAt = 0;
      return { accepted, sent };
    })();
    this.syncing = operation;
    try {
      return await operation;
    } catch (error) {
      this.failures += 1;
      const wait = Math.min(this.#retryMaxMs, this.#retryBaseMs * 2 ** Math.min(this.failures - 1, 16));
      this.retryAt = this.#now() + wait;
      throw error;
    } finally {
      if (this.syncing === operation) this.syncing = null;
    }
  }
}
