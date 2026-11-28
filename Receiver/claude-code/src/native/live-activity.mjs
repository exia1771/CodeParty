// Claude Agent SDK stream -> harness-neutral live.work.v1 (docs/contracts/live-activity.md).
// Only Claude's displayable thinking text may cross, and only while thoughts are shown; reply
// text, partial tool arguments (input_json_delta) and tool output are never inspected.
import { StreamingText } from '../../../common/live-activity.mjs';
import { msg } from '../../../common/locale.mjs';

const count = value => Number.isSafeInteger(value) && value >= 0;
const validId = value => typeof value === 'string' && value.length > 0 && value.length <= 200
  && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
const validName = value => validId(value) && value.length <= 120;
const BLOCK_KINDS = { thinking: 'thought', redacted_thinking: 'thought', text: 'reply',
  tool_use: 'tool_preparation', server_tool_use: 'tool_preparation', mcp_tool_use: 'tool_preparation' };
const displayKinds = new Set(['waiting', 'thought', 'reply', 'plan', 'tool_preparation']);
const titles = {
  get thought() { return msg('模型思考', 'Model thinking'); },
  get reply() { return msg('生成回复', 'Generating reply'); },
  get tool_preparation() { return msg('生成工具调用', 'Preparing tool call'); },
};

/** A tool name for display: Hub / MCP tools as server.tool, built-in names as they are. */
export const toolDisplayName = name => (validName(name) ? (name.startsWith('mcp__') ? name.slice(5).replace('__', '.') : name) : null);

export class ClaudeLiveActivity {
  #items = new Map();
  #blocks = new Map();
  #message = null;
  #messages = 0;
  #sequence = 0;
  #closed = false;

  constructor({ executionId, emit, showThoughts = () => false, maxItems = 1000, maxTextChars = 131072 } = {}) {
    this.executionId = executionId;
    this.emit = emit;
    this.showThoughts = showThoughts;
    this.maxItems = maxItems;
    this.maxTextChars = maxTextChars;
  }

  get closed() { return this.#closed; }

  #send(type, entry, extra = {}) {
    this.emit({ version: 1, execution_id: this.executionId, sequence: ++this.#sequence, type,
      ...(entry ? { activity_id: entry.id } : {}), ...extra });
  }

  #entry(id, kind, { create = true, title = null, systemLabel = null, systemDetail = null } = {}) {
    if (this.#closed || !validId(id) || !kind) return null;
    let entry = this.#items.get(id);
    if (entry) return entry.closed || entry.kind !== kind ? null : entry;
    if (!create || this.#items.size >= this.maxItems) return null;
    entry = { id, kind, closed: false, text: kind === 'thought' ? new StreamingText() : null };
    this.#items.set(id, entry);
    const resolvedSystemLabel = systemLabel ?? (displayKinds.has(kind) && titles[kind] ? kind : null);
    this.#send('start', entry, { kind, ...(!displayKinds.has(kind) ? { work_item_id: id } : {}),
      ...(title ?? titles[kind] ? { title: title ?? titles[kind] } : {}),
      ...(resolvedSystemLabel ? { system_label: resolvedSystemLabel } : {}),
      ...(systemDetail ? { system_detail: systemDetail } : {}) });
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

  #complete(entry, status) {
    let canonical;
    if (entry.kind === 'thought' && this.#visible(entry)) canonical = this.#snapshot(entry);
    this.#send('complete', entry, { status, ...(canonical !== undefined ? { text: canonical } : {}) });
    entry.closed = true;
    entry.text?.clear();
  }

  /** Clears summaries at once when the display permission is withdrawn during a turn. */
  refreshVisibility() {
    if (this.showThoughts() !== true) for (const item of this.#items.values()) item.text?.clear();
  }

  /** One main-thread Anthropic stream event (SDKPartialAssistantMessage.event). */
  stream(event) {
    if (this.#closed || !event || typeof event !== 'object') return false;
    if (event.type === 'message_start') {
      this.#messages += 1;
      const id = event.message?.id;
      this.#message = validId(id) && id.length <= 120 ? id : `message-${this.#messages}`;
      this.#blocks.clear();
      return true;
    }
    if (!this.#message || !count(event.index)) return false;
    if (event.type === 'content_block_start') {
      const block = event.content_block;
      const kind = BLOCK_KINDS[block?.type] ?? null;
      if (!kind) return false;
      const tool = kind === 'tool_preparation';
      // Distinct from the execution activity (the tool_use id itself): a kind change is never allowed.
      const id = tool && validId(block.id) && block.id.length <= 190 ? `prepare:${block.id}` : `${this.#message}:${event.index}`;
      const name = tool ? toolDisplayName(block.name) : null;
      const entry = this.#entry(id, kind, {
        title: name ? `${titles.tool_preparation} · ${name}` : null,
        ...(tool && name ? { systemLabel: kind, systemDetail: name } : {}),
      });
      if (!entry) return false;
      this.#blocks.set(event.index, entry);
      return true;
    }
    const entry = this.#blocks.get(event.index);
    if (!entry || entry.closed) return false;
    if (event.type === 'content_block_delta') {
      let snapshot;
      // Gate before reading: hidden thinking is never read into this adapter; other deltas never are.
      if (entry.kind === 'thought' && event.delta?.type === 'thinking_delta' && this.#visible(entry)) {
        if (typeof event.delta.thinking === 'string') entry.text.append(event.delta.thinking, 0);
        snapshot = this.#snapshot(entry);
      }
      this.#send('update', entry, snapshot !== undefined ? { text: snapshot } : {});
      return true;
    }
    if (event.type === 'content_block_stop') {
      this.#blocks.delete(event.index);
      this.#complete(entry, 'completed');
      return true;
    }
    return false;
  }

  /** A tool the work panel has just projected (same id as its work item). */
  toolStarted(id, kind) {
    return Boolean(kind && !displayKinds.has(kind) && this.#entry(id, kind));
  }

  toolCompleted(id, status) {
    const entry = this.#items.get(id);
    if (!entry || entry.closed || displayKinds.has(entry.kind)) return false;
    this.#complete(entry, status);
    return true;
  }

  /** Real progress of a running tool (not a timer heartbeat). */
  pulse(id) {
    const entry = this.#items.get(id);
    if (this.#closed || !entry || entry.closed || displayKinds.has(entry.kind)) return false;
    this.#send('pulse', entry);
    return true;
  }

  end(status = 'unknown') {
    if (this.#closed) return;
    this.#send('end', null, { status });
    this.clear();
  }

  clear() {
    this.#closed = true;
    for (const item of this.#items.values()) item.text?.clear();
    this.#items.clear();
    this.#blocks.clear();
  }
}
