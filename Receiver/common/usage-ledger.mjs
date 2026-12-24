// Durable per-completed-turn usage ledger (Hub contract: friend-usage-dashboard.md).
//
// The ledger stores only opaque identifiers and accounting fields. Native session/turn ids,
// prompts, response text, credentials and absolute paths never enter the file. Writes are
// atomic (temporary file + rename) so an acknowledged turn is never lost on restart.
import { createHash } from 'node:crypto';
import { mkdir, readFile, rename, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { estimateCost } from './cost-estimates.mjs';

const VERSION = 1;
const HEX64 = /^[a-f0-9]{64}$/;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
// Acknowledged ids are only tombstones so a duplicate native completion cannot re-add
// an already delivered turn; the bounded history is not the pending queue.
const ACK_HISTORY = 8192;
const COUNTERS = ['input_tokens', 'output_tokens', 'cached_input_tokens', 'reasoning_output_tokens', 'cache_write_input_tokens'];
const USAGE_SOURCE = 'receiver.native.turn';
const fault = code => Object.assign(new Error(code), { code });
const digest = value => createHash('sha256').update(value).digest('hex');

const text = (value, max) => typeof value === 'string' && value.length > 0 && value.length <= max
  && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value) ? value : null;
const time = value => {
  if (value === null || value === undefined) return null;
  const date = value instanceof Date ? value : new Date(value);
  return Number.isFinite(date.getTime()) ? date.toISOString() : null;
};
const count = value => Number.isSafeInteger(value) && value >= 0 ? value : null;

function emptyState() {
  return { version: VERSION, entries: [], sessions: {}, acknowledged: {} };
}

function validateState(state) {
  if (!state || state.version !== VERSION || !Array.isArray(state.entries)
    || typeof state.sessions !== 'object' || state.sessions === null || Array.isArray(state.sessions)
    || typeof state.acknowledged !== 'object' || state.acknowledged === null || Array.isArray(state.acknowledged)) {
    throw fault('USAGE_LEDGER_UNSUPPORTED');
  }
  return state;
}

/**
 * `session_key` is derived from the Hub instance, route identity, branch and native session.
 * The native id is only an input to the hash; it is never stored or sent.
 */
export function usageSessionKey({ hubInstanceId, connectorId = null, projectId, membershipId, branchId = null, nativeSessionId }) {
  if (!text(hubInstanceId, 200) || !UUID.test(projectId ?? '') || !UUID.test(membershipId ?? '')
    || branchId !== null && branchId !== undefined && !UUID.test(branchId)
    || typeof nativeSessionId !== 'string' || nativeSessionId.length === 0) throw fault('USAGE_KEY_INVALID');
  return digest(JSON.stringify(['receiver-usage/session/v1', hubInstanceId, connectorId ?? null,
    projectId, membershipId, branchId ?? null, nativeSessionId]));
}

/** A native turn id is opaque; without one the persisted per-session sequence is the fallback. */
export function usageTurnKey({ sessionKey, nativeTurnId = null, sequence = null }) {
  if (!HEX64.test(sessionKey ?? '')) throw fault('USAGE_KEY_INVALID');
  if (typeof nativeTurnId === 'string' && nativeTurnId.length > 0 && nativeTurnId.length <= 512)
    return digest(JSON.stringify(['receiver-usage/turn/v1', sessionKey, 'native', nativeTurnId]));
  if (!Number.isSafeInteger(sequence) || sequence <= 0) throw fault('USAGE_KEY_INVALID');
  return digest(JSON.stringify(['receiver-usage/turn/v1', sessionKey, 'sequence', sequence]));
}

/** The Hub contract requires entry_id = sha256(session_key + ":" + turn_key). */
export function usageEntryId(sessionKey, turnKey) {
  if (!HEX64.test(sessionKey ?? '') || !HEX64.test(turnKey ?? '')) throw fault('USAGE_KEY_INVALID');
  return digest(`${sessionKey}:${turnKey}`);
}

const counter = (value, source) => {
  const number = count(value);
  return number === null ? { value: null, quality: 'unknown', source: null }
    : { value: number, quality: 'reported', source };
};

/**
 * Raw native turn counters → the Hub's per-turn `usage` block. A counter the native side
 * could not attribute stays unknown, never 0. `input` is the whole input (uncached + cache
 * read + cache write) so it is never double counted with the cache subsets.
 */
export function usageCounters(counters, { source = USAGE_SOURCE } = {}) {
  return {
    coverage: 'self',
    input_tokens: counter(counters?.input, source),
    output_tokens: counter(counters?.output, source),
    cached_input_tokens: counter(counters?.cached, source),
    reasoning_output_tokens: counter(counters?.reasoning, source),
    cache_write_input_tokens: counter(counters?.written, source),
  };
}

function usageBlock(value) {
  if (!value || typeof value !== 'object' || value.coverage !== 'self') throw fault('USAGE_ENTRY_INVALID');
  const result = { coverage: 'self' };
  for (const field of COUNTERS) {
    const item = value[field];
    if (!item || typeof item !== 'object' || !['reported', 'estimated', 'unknown', 'unsupported'].includes(item.quality)
      || item.value !== null && !Number.isSafeInteger(item.value) || item.value !== null && item.value < 0
      || item.value !== null && typeof item.source !== 'string') throw fault('USAGE_ENTRY_INVALID');
    result[field] = { value: item.value, quality: item.quality, source: item.quality === 'unknown' || item.quality === 'unsupported' ? null : item.source };
  }
  return result;
}

function modelBlock(value) {
  if (value === null || value === undefined) return null;
  const modelId = text(value.model_id, 512);
  if (modelId === null) throw fault('USAGE_ENTRY_INVALID');
  const provider = value.provider === null || value.provider === undefined ? null : text(value.provider, 200);
  return { provider, model_id: modelId };
}

function costBlock(value, modelId) {
  if (value === null || value === undefined) return null;
  if (!Array.isArray(value.amounts) || value.quality !== 'estimated'
    || !['complete', 'partial'].includes(value.completeness) || value.source !== 'receiver.configured_prices'
    || value.model_id !== modelId || !HEX64.test(value.pricing_version ?? '')) throw fault('USAGE_ENTRY_INVALID');
  return { amounts: value.amounts.map(item => ({ currency: item.currency, amount: item.amount })),
    quality: value.quality, completeness: value.completeness, source: value.source,
    model_id: value.model_id, pricing_version: value.pricing_version };
}

/** The Hub's exact wire shape; internal context fields never leave the Receiver. */
export function usageWireEntry(entry, { activitySnapshots = false, memberTurnSnapshots = false } = {}) {
  return {
    entry_id: entry.entry_id,
    session_key: entry.session_key,
    turn_key: entry.turn_key,
    project_id: entry.project_id,
    membership_id: entry.membership_id,
    branch_id: entry.branch_id ?? null,
    source_event_id: entry.source_event_id ?? null,
    ...(activitySnapshots && entry.activity_source_confirmed === true ? { activity_source_confirmed: true } : {}),
    ...(activitySnapshots && memberTurnSnapshots && entry.activity_source_confirmed && entry.turn_snapshot
      ? { turn_snapshot: entry.turn_snapshot } : {}),
    occurred_at: entry.occurred_at ?? null,
    model: entry.model,
    usage: entry.usage,
    cost: entry.cost ?? null,
    ...(entry.turn_duration_ms !== null && entry.turn_duration_ms !== undefined
      ? { turn_duration_ms: entry.turn_duration_ms } : {}),
    ...(entry.output_throughput ? { output_throughput: entry.output_throughput } : {}),
    observed_at: entry.observed_at,
  };
}

/** A price lookup that understands both the plain model id and DSH's native `[provider, model]` id. */
export function priceFor(prices, modelId) {
  if (!Array.isArray(prices) || typeof modelId !== 'string') return null;
  return prices.find(price => price.model_id === modelId)
    ?? prices.find(price => {
      try {
        const parsed = JSON.parse(price.model_id);
        return Array.isArray(parsed) && parsed[1] === modelId;
      } catch { return false; }
    }) ?? null;
}

/** Per-turn cost is optional: only a real counter snapshot plus a matching configured price. */
export function costFor(prices, modelId, counters, priceModelId = modelId) {
  const price = priceFor(prices, priceModelId);
  const estimate = price ? estimateCost(price, counters) : null;
  if (!estimate || !estimate.amounts.length) return null;
  // The amount was priced by the native price entry, but the Hub requires cost.model_id to
  // match the turn's actual model id.
  return { ...estimate, model_id: modelId };
}

export class UsageLedger {
  #dir;
  #file;
  #state = emptyState();
  #loaded = false;
  #loading = null;
  #writing = Promise.resolve();

  constructor(dir) {
    this.#dir = dir;
    this.#file = path.join(dir, 'usage-ledger.json');
  }

  get file() { return this.#file; }
  get dir() { return this.#dir; }

  static async open(dir) {
    const ledger = new UsageLedger(dir);
    await ledger.load();
    return ledger;
  }

  async load() {
    if (this.#loaded) return this;
    if (!this.#loading) {
      this.#loading = (async () => {
        await mkdir(this.#dir, { recursive: true });
        let raw = null;
        try {
          raw = JSON.parse(await readFile(this.#file, 'utf8'));
        } catch (error) {
          if (error.code !== 'ENOENT') {
            // A damaged optional ledger must not kill the connector. Keep the bad file for
            // diagnosis and start clean; no content is logged.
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
   * Record one finished native turn. The same turn (same opaque key) is kept once, and an
   * already acknowledged turn is never resurrected. Returns the stored entry or null.
   */
  async recordTurn({ hubInstanceId, connectorId = null, projectId, membershipId, branchId = null, sessionBranchId = branchId,
    nativeSessionId, nativeTurnId = null, sourceEventId = null, sourceMessageId = null, activitySourceConfirmed = false,
    turnSnapshot = null, model, usage, cost = null, occurredAt = null, turnDurationMs = null, outputThroughput = null,
    observedAt = new Date() }) {
    await this.load();
    const sessionKey = usageSessionKey({ hubInstanceId, connectorId, projectId, membershipId, branchId: sessionBranchId, nativeSessionId });
    const session = this.#state.sessions[sessionKey] ?? { nextTurnSequence: 0 };
    let sequence = null;
    if (typeof nativeTurnId !== 'string' || nativeTurnId.length === 0) {
      sequence = session.nextTurnSequence + 1;
      if (!Number.isSafeInteger(sequence) || sequence <= 0) throw fault('USAGE_SEQUENCE_EXHAUSTED');
    }
    const turnKey = usageTurnKey({ sessionKey, nativeTurnId, sequence });
    const entryId = usageEntryId(sessionKey, turnKey);
    const existing = this.#state.entries.find(entry => entry.entry_id === entryId);
    if (existing) {
      // The same turn is never duplicated; a changed payload is a caller bug, not a new turn.
      return { entry: existing, duplicate: true };
    }
    if (Object.hasOwn(this.#state.acknowledged, entryId)) return { entry: null, duplicate: true };
    const observed = time(observedAt) ?? new Date().toISOString();
    const entry = {
      entry_id: entryId,
      session_key: sessionKey,
      turn_key: turnKey,
      project_id: projectId,
      membership_id: membershipId,
      branch_id: UUID.test(branchId ?? '') ? branchId : null,
      source_event_id: UUID.test(sourceEventId ?? '') ? sourceEventId : null,
      ...(activitySourceConfirmed === true && typeof nativeTurnId === 'string' && nativeTurnId.length > 0 && UUID.test(sourceEventId ?? '')
        ? { activity_source_confirmed: true, ...(turnSnapshot ? { turn_snapshot: turnSnapshot } : {}) } : {}),
      // Kept only for local diagnosis; the Hub DTO has no source_message_id field.
      ...(UUID.test(sourceMessageId ?? '') ? { source_message_id: sourceMessageId } : {}),
      occurred_at: time(occurredAt),
      model: modelBlock(model),
      usage: usageBlock(usage),
      cost: null,
      turn_duration_ms: count(turnDurationMs),
      output_throughput: outputThroughput ?? null,
      observed_at: observed,
      hub_instance_id: hubInstanceId,
      connector_id: connectorId ?? null,
      sequence: (this.#state.sequence ?? 0) + 1,
    };
    // A cost snapshot without a model cannot satisfy the Hub's cost.model_id match.
    entry.cost = entry.model ? costBlock(cost, entry.model.model_id) : null;
    this.#state.sequence = entry.sequence;
    this.#state.entries.push(entry);
    this.#state.sessions[sessionKey] = {
      nextTurnSequence: sequence ?? session.nextTurnSequence,
      ...(session.createdAt ? { createdAt: session.createdAt } : {}),
    };
    await this.#persist();
    return { entry, duplicate: false };
  }

  /** True once the Hub acknowledged this turn; request rows wait for it before sending. */
  async isAcknowledged(entryId) {
    await this.load();
    return Object.hasOwn(this.#state.acknowledged, entryId);
  }

  /** Pending entries for one authenticated (Hub, Connector) ownership, oldest first. */
  async pending({ hubInstanceId, connectorId } = {}) {    await this.load();
    if (typeof connectorId !== 'string' || connectorId.length === 0) return [];
    return this.#state.entries
      .filter(entry => entry.hub_instance_id === hubInstanceId && entry.connector_id === connectorId)
      .sort((left, right) => left.sequence - right.sequence)
      .map(entry => structuredClone(entry));
  }

  async count({ hubInstanceId, connectorId } = {}) {
    return (await this.pending({ hubInstanceId, connectorId })).length;
  }

  /**
   * Remove only the entries the Hub acknowledged in this batch. Unknown or duplicate ids
   * are ignored, so a repeated ACK is a no-op. Returns the number removed.
   */
  async acknowledge({ hubInstanceId, connectorId } = {}, entryIds = []) {
    await this.load();
    if (typeof connectorId !== 'string' || connectorId.length === 0) return 0;
    const accepted = new Set(entryIds.filter(entryId => HEX64.test(entryId ?? '')));
    if (!accepted.size) return 0;
    const removed = [];
    this.#state.entries = this.#state.entries.filter(entry => {
      if (entry.hub_instance_id !== hubInstanceId || entry.connector_id !== connectorId || !accepted.has(entry.entry_id)) return true;
      removed.push(entry.entry_id);
      return false;
    });
    if (!removed.length) return 0;
    const now = new Date().toISOString();
    for (const entryId of removed) this.#state.acknowledged[entryId] = now;
    const acknowledged = Object.entries(this.#state.acknowledged)
      .sort(([, left], [, right]) => right.localeCompare(left))
      .slice(0, ACK_HISTORY);
    this.#state.acknowledged = Object.fromEntries(acknowledged);
    await this.#persist();
    return removed.length;
  }

  async snapshot() {
    await this.load();
    return structuredClone(this.#state);
  }
}

const leaseFault = () => fault('USAGE_SYNC_LEASE');

/**
 * Sync worker for `POST /api/v1/receiver-usage/sync`. It only runs while the Hub advertises
 * `receiver_usage_ledger`, renews the live lease before every batch, sends at most 64
 * entries, and removes exactly the acknowledged ids. Failures back off and leave the queue
 * durable for the next attempt or process start.
 */
export class UsageSync {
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
    this.activitySnapshots = false;
    this.memberTurnSnapshots = false;
    this.hubInstanceId = null;
    this.instanceId = null;
    // Confirmed by an empty-entries sync; a token/credential change starts a new epoch.
    this.connectorId = null;
    this.epoch = 0;
    this.syncing = null;
    this.failures = 0;
    this.retryAt = 0;
  }

  configure(enabled, hubInstanceId, instanceId, activitySnapshots = false, memberTurnSnapshots = false) {
    if (enabled !== this.enabled || hubInstanceId !== this.hubInstanceId || instanceId !== this.instanceId ||
        (activitySnapshots === true) !== this.activitySnapshots || (memberTurnSnapshots === true) !== this.memberTurnSnapshots) {
      this.epoch++;
      this.connectorId = null;
      this.syncing = null;
      this.failures = 0;
      this.retryAt = 0;
    }
    this.enabled = enabled === true;
    this.activitySnapshots = activitySnapshots === true;
    this.memberTurnSnapshots = memberTurnSnapshots === true;
    this.hubInstanceId = hubInstanceId ?? null;
    this.instanceId = instanceId ?? null;
  }

  get pendingHint() { return this.retryAt; }

  async sync({ hub, renew }) {
    if (!this.enabled || !this.hubInstanceId || !this.instanceId) return { accepted: 0, sent: 0 };
    if (this.syncing) return this.syncing;
    if (this.#now() < this.retryAt) return { accepted: 0, sent: 0 };
    const epoch = this.epoch, hubInstanceId = this.hubInstanceId, instanceId = this.instanceId;
    const current = () => this.enabled && this.epoch === epoch && this.hubInstanceId === hubInstanceId && this.instanceId === instanceId;
    const operation = (async () => {
      let sent = 0, accepted = 0;
      // The token determines the connector; never export pending entries from a previous
      // credential to a different connector. The first empty sync proves the current one.
      const authenticate = async () => {
        if (this.connectorId) return this.connectorId;
        if (!await renew()) throw leaseFault();
        if (!current()) throw fault('USAGE_SYNC_STALE');
        const probe = await hub.post('/api/v1/receiver-usage/sync', { receiver_instance_id: instanceId, entries: [] });
        if (!current()) throw fault('USAGE_SYNC_STALE');
        if (!probe || typeof probe.connector_id !== 'string' || probe.connector_id.length === 0
          || !Array.isArray(probe.accepted) || probe.accepted.length) throw fault('USAGE_SYNC_RESPONSE_INVALID');
        this.connectorId = probe.connector_id;
        return this.connectorId;
      };
      let connectorId = await authenticate();
      for (;;) {
        const pending = await this.#ledger.pending({ hubInstanceId, connectorId });
        if (!pending.length) break;
        if (!current()) throw fault('USAGE_SYNC_STALE');
        if (!await renew()) throw leaseFault();
        if (!current()) throw fault('USAGE_SYNC_STALE');
        const batch = pending.slice(0, this.#batchSize);
        const body = { receiver_instance_id: instanceId, entries: batch.map(entry => usageWireEntry(entry, this)) };
        const result = await hub.post('/api/v1/receiver-usage/sync', body);
        if (!current()) throw fault('USAGE_SYNC_STALE');
        if (!result || typeof result.connector_id !== 'string' || !Array.isArray(result.accepted))
          throw fault('USAGE_SYNC_RESPONSE_INVALID');
        if (result.connector_id !== connectorId) {
          // Credentials changed under this epoch: do not attribute or acknowledge another
          // connector's entries. A later sync re-probes and scopes the queue again.
          this.connectorId = null;
          throw fault('USAGE_SYNC_CONNECTOR_CHANGED');
        }
        const requested = new Set(batch.map(entry => entry.entry_id));
        const acknowledged = [];
        const seen = new Set();
        for (const item of result.accepted) {
          const entryId = item?.entry_id;
          if (typeof entryId !== 'string' || !requested.has(entryId) || seen.has(entryId)) continue;
          seen.add(entryId);
          acknowledged.push(entryId);
        }
        sent += batch.length;
        if (acknowledged.length) {
          if (!current()) throw fault('USAGE_SYNC_STALE');
          accepted += await this.#ledger.acknowledge({ hubInstanceId, connectorId }, acknowledged);
        }
        // A partial ACK leaves the rest durable; retry them later rather than spinning.
        if (acknowledged.length !== batch.length) break;
        connectorId = this.connectorId;
        if (!connectorId) throw fault('USAGE_SYNC_CONNECTOR_CHANGED');
      }
      this.failures = 0;
      this.retryAt = 0;
      return { accepted, sent };
    })();
    this.syncing = operation;
    try {
      return await operation;
    } catch (error) {
      if (error?.status === 401 || error?.status === 403) this.connectorId = null;
      this.failures += 1;
      const wait = Math.min(this.#retryMaxMs, this.#retryBaseMs * 2 ** Math.min(this.failures - 1, 16));
      this.retryAt = this.#now() + wait;
      throw error;
    } finally {
      if (this.syncing === operation) this.syncing = null;
    }
  }
}
