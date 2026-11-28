// Harness-neutral live.work.v1 display contract. This is not an execution API:
// adapters must attest native ownership before delivering events, and Hub still
// receives only its existing receiver_work snapshots through WorkSync.
import { createHash } from 'node:crypto';
import { msg } from './locale.mjs';
export const LIVE_ACTIVITY_VERSION = 1;
export const LIVE_TEXT_LIMIT = 32768;
const terminal = new Set(['completed', 'failed', 'cancelled', 'unknown']);
const kinds = new Set(['waiting', 'thought', 'reply', 'plan', 'tool_preparation', 'command', 'edit', 'read', 'search', 'fetch', 'tool']);
const executionKinds = new Set(['command', 'edit', 'read', 'search', 'fetch', 'tool']);
const count = value => Number.isSafeInteger(value) && value >= 0;
const id = (value, limit = 256) => typeof value === 'string' && value.length > 0 && value.length <= limit
  && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
const labelPairs = {
  waiting: ['等待模型输出', 'Waiting for model output'],
  thought: ['模型思考', 'Model thinking'],
  reply: ['生成回复', 'Generating reply'],
  plan: ['生成计划', 'Generating plan'],
  tool_preparation: ['生成工具调用', 'Preparing tool call'],
};
const labelForKind = kind => {
  const pair = labelPairs[kind];
  return pair ? msg(pair[0], pair[1]) : undefined;
};
const fields = {
  start: new Set(['version', 'execution_id', 'sequence', 'type', 'activity_id', 'kind', 'title', 'work_item_id', 'system_label', 'system_detail']),
  update: new Set(['version', 'execution_id', 'sequence', 'type', 'activity_id', 'text', 'title', 'system_label', 'system_detail']),
  complete: new Set(['version', 'execution_id', 'sequence', 'type', 'activity_id', 'text', 'status']),
  pulse: new Set(['version', 'execution_id', 'sequence', 'type', 'activity_id']),
  end: new Set(['version', 'execution_id', 'sequence', 'type', 'status']),
};

/** Generation IDs are local to an execution; WorkLog spans the whole native session. */
export const liveActivityId = (executionId, activityId) =>
  `live-${createHash('sha256').update(JSON.stringify([executionId, activityId])).digest('hex').slice(0, 40)}`;

/** Bounded native summary assembly; section numbers are local to one activity. */
export class StreamingText {
  #parts = new Map();
  constructor({ limit = LIVE_TEXT_LIMIT, maxSections = 64 } = {}) {
    this.limit = Math.max(1, Math.min(LIVE_TEXT_LIMIT, limit));
    this.maxSections = Math.max(1, Math.min(64, maxSections));
  }
  get value() { return [...this.#parts].sort(([a], [b]) => a - b).map(([, value]) => value).join('\n\n'); }
  clear() { this.#parts.clear(); }
  replace(text) {
    this.clear();
    if (typeof text === 'string') this.#parts.set(0, text.slice(-this.limit).toWellFormed());
    return this.value;
  }
  append(text, section = 0) {
    if (typeof text !== 'string' || !count(section)) return this.value;
    this.#parts.set(section, ((this.#parts.get(section) ?? '') + text.slice(-this.limit)).slice(-this.limit).toWellFormed());
    const ordered = [...this.#parts.keys()].sort((a, b) => a - b);
    while (ordered.length > this.maxSections) this.#parts.delete(ordered.shift());
    let excess = this.value.length - this.limit;
    for (const index of ordered) {
      if (excess <= 0) break;
      const value = this.#parts.get(index);
      if (value.length <= excess && this.#parts.size > 1) {
        excess -= value.length + 2; this.#parts.delete(index);
      } else {
        this.#parts.set(index, value.slice(excess).toWellFormed()); excess = 0;
      }
    }
    return this.value;
  }
}

/** Avoid exposing a credential prefix before the rest of its streamed value arrives. */
export function safeStreamingText(text, secrets = []) {
  let withheld = 0;
  for (const secret of secrets) {
    if (typeof secret !== 'string' || secret.length < 6) continue;
    for (let size = Math.min(secret.length - 1, text.length); size > withheld; size--) {
      if (text.endsWith(secret.slice(0, size))) { withheld = size; break; }
    }
  }
  return withheld ? text.slice(0, -withheld) : text;
}

/** Strictly ordered events of exactly one native execution and one WorkLog. */
export class LiveActivity {
  #sequence = 0;
  #closed = false;
  #items = new Map();
  constructor(work, executionId, { secrets = [], maxItems = 1000 } = {}) {
    if (!id(executionId)) throw new TypeError('Invalid live execution identity');
    this.work = work;
    this.executionId = executionId;
    this.secrets = secrets;
    this.maxItems = Math.max(1, Math.min(1000, maxItems));
  }
  get closed() { return this.#closed; }

  apply(event) {
    if (this.#closed || event?.version !== LIVE_ACTIVITY_VERSION || event.execution_id !== this.executionId
      || !count(event.sequence) || event.sequence <= this.#sequence || event.sequence === 0) return false;
    if (!Object.hasOwn(fields, event.type) || Object.keys(event).some(key => !fields[event.type].has(key))) return false;
    if (event.type === 'end') {
      if (!terminal.has(event.status)) return false;
      this.#sequence = event.sequence;
      return this.finish(event.status);
    }
    if (!id(event.activity_id) || !['start', 'update', 'complete', 'pulse'].includes(event.type)) return false;
    if (event.title !== undefined && !id(event.title, 300)) return false;
    if (event.system_label !== undefined && !id(event.system_label, 64)) return false;
    if (event.system_detail !== undefined && !id(event.system_detail, 128)) return false;
    if (event.text !== undefined && (!['update', 'complete'].includes(event.type)
      || typeof event.text !== 'string' || event.text.length > LIVE_TEXT_LIMIT)) return false;
    let item = this.#items.get(event.activity_id);
    if (event.type === 'start') {
      if (item || !kinds.has(event.kind) || this.#items.size >= this.maxItems
        || event.title !== undefined && !id(event.title, 300)
        || event.work_item_id !== undefined && (!executionKinds.has(event.kind) || !id(event.work_item_id))) return false;
      const thought = event.kind === 'thought';
      const linked = event.work_item_id !== undefined;
      const systemLabel = linked ? undefined
        : (event.system_label ?? (event.title === undefined && labelPairs[event.kind] ? event.kind : undefined));
      item = { kind: event.kind, displayKind: thought ? 'thought' : executionKinds.has(event.kind) ? event.kind : 'tool',
        title: event.title ?? labelForKind(event.kind), systemLabel: systemLabel ?? null,
        systemDetail: linked ? null : (event.system_detail ?? null), closed: false, thought, linked,
        displayId: event.work_item_id ?? liveActivityId(this.executionId, event.activity_id) };
      this.#items.set(event.activity_id, item);
    } else if (!item || item.closed) return false;
    if (event.type === 'pulse' && !executionKinds.has(item.kind)) return false;
    if (event.type === 'complete' && !terminal.has(event.status)) return false;
    if (event.title !== undefined && !id(event.title, 300)) return false;
    if (event.text !== undefined && (item.kind !== 'thought' || typeof event.text !== 'string' || event.text.length > LIVE_TEXT_LIMIT)) return false;
    this.#sequence = event.sequence;
    if (event.title !== undefined) item.title = event.title;
    if (!item.linked) {
      if (event.system_label !== undefined) item.systemLabel = event.system_label;
      if (event.system_detail !== undefined) item.systemDetail = event.system_detail;
    }
    const text = item.thought && this.work.showThoughts && typeof event.text === 'string'
      ? safeStreamingText(event.text, this.secrets) : item.thought && !this.work.showThoughts ? '' : undefined;
    const status = event.type === 'complete' ? event.status : 'running';
    if (event.type === 'complete') item.closed = true;
    return this.work.item(item.displayId, { kind: item.linked ? undefined : item.displayKind,
      title: item.linked ? undefined : item.title,
      ...(item.linked ? {} : { systemLabel: item.systemLabel, systemDetail: item.systemDetail }),
      text, status });
  }

  /** Idempotent cleanup. Missing tool completion never implies successful execution. */
  finish(status = 'unknown') {
    if (this.#closed) return false;
    this.#closed = true;
    let changed = false;
    for (const item of this.#items.values()) {
      if (item.closed) continue;
      item.closed = true;
      const end = status === 'cancelled' ? 'cancelled' : 'unknown';
      changed = this.work.item(item.displayId, { kind: item.linked ? undefined : item.displayKind, status: end }) || changed;
    }
    this.#items.clear();
    return changed;
  }
}
