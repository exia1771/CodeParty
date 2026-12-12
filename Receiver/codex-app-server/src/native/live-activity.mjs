// Codex app-server -> harness-neutral live.work.v1. Only readable summary text
// may cross this boundary. Raw reasoning, reply text, tool output and progress
// message bodies are deliberately never inspected.
import { randomUUID } from 'node:crypto';
import { StreamingText } from '../../../common/live-activity.mjs';
import { msg } from '../../../common/locale.mjs';

const count = value => Number.isSafeInteger(value) && value >= 0;
const validId = value => typeof value === 'string' && value.length > 0 && value.length <= 200
  && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
const kinds = { reasoning: 'thought', agentMessage: 'reply', plan: 'plan', commandExecution: 'command',
  fileChange: 'edit', imageView: 'read', webSearch: 'search', mcpToolCall: 'tool', dynamicToolCall: 'tool', collabAgentToolCall: 'tool' };
const displayKinds = new Set(['thought', 'reply', 'plan']);
const statuses = { completed: 'completed', failed: 'failed', declined: 'cancelled', interrupted: 'cancelled', inProgress: 'unknown' };
const titles = {
  get thought() { return msg('模型思考', 'Model thinking'); },
  get reply() { return msg('生成回复', 'Generating reply'); },
  get plan() { return msg('生成计划', 'Generating plan'); },
};

export class CodexLiveActivity {
  #items = new Map();
  #sequence = 0;
  #closed = false;

  constructor({ executionId, emit, showThoughts = () => false, maxItems = 1000, maxTextChars = 131072 } = {}) {
    this.executionId = executionId;
    this.emit = emit;
    this.showThoughts = showThoughts;
    this.maxItems = maxItems;
    this.maxTextChars = maxTextChars;
  }

  #send(type, entry, extra = {}) {
    this.emit({ version: 1, execution_id: this.executionId, sequence: ++this.#sequence, type,
      ...(entry ? { activity_id: entry.id } : {}), ...extra });
  }

  #entry(id, kind, create = true, refineWebSearch = false) {
    if (!validId(id) || !kind) return null;
    let entry = this.#items.get(id);
    if (entry && (entry.closed || entry.kind !== kind && !(refineWebSearch
      && ['search', 'fetch'].includes(entry.kind) && ['search', 'fetch'].includes(kind)))) return null;
    if (entry && entry.kind !== kind) entry.kind = kind;
    if (!entry) {
      if (!create || this.#items.size >= this.maxItems) return null;
      entry = { id, kind, closed: false, text: kind === 'thought' ? new StreamingText() : null };
      this.#items.set(id, entry);
      this.#send('start', entry, { kind,
        ...(!displayKinds.has(kind) ? { work_item_id: entry.id } : {}),
        ...(titles[kind] ? { title: titles[kind], system_label: kind } : {}) });
    }
    return entry;
  }

  #visible(entry) {
    if (this.showThoughts() === true) return true;
    entry.text?.clear();
    return false;
  }

  #snapshot(entry) {
    let remaining = this.maxTextChars;
    for (const other of this.#items.values()) if (other !== entry) remaining -= other.text?.value.length ?? 0;
    if (remaining <= 0) entry.text.clear();
    else if (entry.text.value.length > remaining) entry.text.replace(entry.text.value.slice(-remaining));
    return entry.text.value;
  }

  #summaryEntry(id, method) {
    const source = this.#items.get(id);
    if (!source || source.kind === 'thought' && !source.closed) return this.#entry(id, 'thought');
    // Codex can tag delayed summary deltas with the current reply/tool ID.
    // Keep a separate display item without reopening or guessing a previous step.
    if (source.closed && !source.emptySummary) return null;
    if (!source.extraSummary && method === 'item/reasoning/summaryTextDelta' && this.showThoughts() === true) {
      source.extraSummary = this.#entry(randomUUID(), 'thought');
    }
    return source.extraSummary;
  }

  #finishSummary(entry, status) {
    if (!entry || entry.closed) return;
    this.#send('complete', entry, { status, ...(this.#visible(entry) ? { text: this.#snapshot(entry) } : {}) });
    entry.closed = true;
    entry.text.clear();
  }

  /** Clear summaries immediately if display permission changes during a turn. */
  refreshVisibility() {
    if (this.showThoughts() !== true) for (const item of this.#items.values()) item.text?.clear();
  }

  observe(method, params) {
    if (this.#closed) return false;
    if (method === 'item/started' || method === 'item/completed') {
      const item = params?.item;
      const kind = item?.type === 'webSearch' && ['openPage', 'findInPage'].includes(item.action?.type) ? 'fetch'
        : Object.hasOwn(kinds, item?.type) ? kinds[item.type] : null;
      const entry = this.#entry(item?.id, kind, true, item?.type === 'webSearch');
      if (!entry) return false;
      if (method === 'item/started') return true;
      let canonical;
      if (kind === 'thought' && this.#visible(entry) && Array.isArray(item.summary)) {
        const summary = item.summary.slice(0, 64).filter(part => typeof part === 'string').join('\n\n');
        // Codex can stream public summary deltas and still complete with an empty summary.
        if (summary.trim()) entry.text.replace(summary);
        canonical = this.#snapshot(entry);
        entry.emptySummary = !canonical.trim();
      }
      this.#finishSummary(entry.extraSummary, 'completed');
      this.#send('complete', entry, { status: Object.hasOwn(statuses, item.status) ? statuses[item.status]
        : displayKinds.has(kind) || ['imageView', 'webSearch'].includes(item.type) ? 'completed' : 'unknown',
        ...(canonical !== undefined ? { text: canonical } : {}) });
      entry.closed = true;
      entry.text?.clear();
      return true;
    }
    if (method === 'item/reasoning/summaryTextDelta' || method === 'item/reasoning/summaryPartAdded') {
      if (!count(params?.summaryIndex)) return false;
      const entry = this.#summaryEntry(params.itemId, method);
      if (!entry) return false;
      let snapshot;
      if (this.#visible(entry)) {
        // Gate before the getter: hidden summaries are not read into this adapter.
        if (method === 'item/reasoning/summaryTextDelta' && typeof params.delta === 'string') entry.text.append(params.delta, params.summaryIndex);
        else if (method === 'item/reasoning/summaryPartAdded') entry.text.append('', params.summaryIndex);
        snapshot = this.#snapshot(entry);
      }
      this.#send('update', entry, snapshot !== undefined ? { text: snapshot } : {});
      return true;
    }
    if (method === 'item/agentMessage/delta' || method === 'item/plan/delta') {
      const entry = this.#entry(params?.itemId, method === 'item/plan/delta' ? 'plan' : 'reply');
      if (!entry) return false;
      this.#send('update', entry);
      return true;
    }
    if (method === 'item/commandExecution/outputDelta' || method === 'item/mcpToolCall/progress') {
      const kind = method === 'item/commandExecution/outputDelta' ? 'command' : 'tool';
      const entry = this.#entry(params?.itemId, kind, false);
      if (!entry) return false;
      this.#send('pulse', entry);
      return true;
    }
    return false;
  }

  end(status = 'unknown') {
    if (this.#closed) return;
    for (const entry of this.#items.values()) this.#finishSummary(entry.extraSummary, status);
    this.#send('end', null, { status });
    this.clear();
  }

  clear() {
    this.#closed = true;
    for (const item of this.#items.values()) item.text?.clear();
    this.#items.clear();
  }
}

export const LIVE_CODEX_METHODS = new Set(['item/started', 'item/completed',
  'item/reasoning/summaryTextDelta', 'item/reasoning/summaryPartAdded',
  'item/agentMessage/delta', 'item/plan/delta', 'item/commandExecution/outputDelta', 'item/mcpToolCall/progress']);
export const isCodexDisplayKind = type => Object.hasOwn(kinds, type) && displayKinds.has(kinds[type]);
