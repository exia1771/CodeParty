// One turn's tool activity, reduced from ACP `tool_call` / `tool_call_update` frames.
//
// Only four things leave this module: how many distinct tool calls were seen, how many
// of them failed, the receiver-measured duration of the ones that ended, and a coarse
// kind / status / timing for the running and the last one. Tool names, titles, arguments,
// commands, paths and results are never read or stored here — the caller hands over just
// `{ toolCallId, kind, status }`.

// ACP's coarse ToolKind → the Hub's fixed nine-value enum (receiver-runtime-metrics §4.2 D).
// A value outside this table is still a real tool, just not one of the known categories:
// `other`. A missing kind is `unknown` — the two must not be mixed.
const KIND_BY_ACP = new Map([
  ['execute', 'shell'],
  ['read', 'file_read'],
  ['edit', 'file_write'],
  ['delete', 'file_write'],
  ['move', 'file_write'],
  ['search', 'search'],
  ['fetch', 'network'],
  ['think', 'other'],
  ['switch_mode', 'other'],
  ['other', 'other'],
]);
const TERMINAL_STATUSES = new Map([
  ['completed', 'completed'],
  ['failed', 'failed'],
  ['cancelled', 'cancelled'],
]);

/** Coarse Hub category for one ACP tool kind; never guesses from a title. */
export function toolKind(kind) {
  if (typeof kind !== 'string' || kind.length === 0) return 'unknown';
  return KIND_BY_ACP.get(kind) ?? 'other';
}

/**
 * Latest-turn tool state for one route. `beginTurn()` starts a clean turn, `finishTurn()`
 * stops showing an active tool, and `reset()` forgets everything when the native session
 * is replaced. Timing is the receiver's own measurement from the first frame that named
 * the call to its terminal frame, so it is an estimate.
 */
export class ToolActivity {
  #calls = new Map();
  #callsCount = 0;
  #failedCount = 0;
  #totalMs = 0;
  #last = null;
  #observed = false;
  #open = false;

  /** A new prompt starts: the previous turn's counts and last tool do not carry over. */
  beginTurn() {
    this.#clear();
    this.#observed = true;
    this.#open = true;
  }

  /** The turn is over. A late terminal frame may still refine `last`, never `active`. */
  finishTurn() {
    this.#open = false;
  }

  /** A new native session starts from zero. */
  reset() {
    this.#clear();
    this.#observed = false;
    this.#open = false;
  }

  #clear() {
    this.#calls.clear();
    this.#callsCount = 0;
    this.#failedCount = 0;
    this.#totalMs = 0;
    this.#last = null;
  }

  /**
   * One `tool_call` / `tool_call_update`, deduplicated by `toolCallId`. Repeated frames
   * for the same call only refine its kind/status; they never add a call or a failure.
   */
  note({ toolCallId, kind, status } = {}, at = new Date()) {
    // Until this receiver starts a turn it cannot know whether it sees every frame:
    // a partial count is worse than no block, so nothing is collected.
    if (!this.#observed) return;
    if (typeof toolCallId !== 'string' || toolCallId.length === 0) return;
    const atMs = at instanceof Date ? at.getTime() : Number.NaN;
    if (!Number.isFinite(atMs)) return;

    let call = this.#calls.get(toolCallId);
    const first = call === undefined;
    if (first) {
      call = {
        kind: toolKind(kind),
        seenAt: at,
        seenMs: atMs,
        terminal: false,
        status: null,
        durationMs: null,
      };
      this.#calls.set(toolCallId, call);
      this.#callsCount += 1;
    } else if (kind !== undefined && kind !== null && kind !== '') {
      // A later update may carry the category the first frame omitted.
      call.kind = toolKind(kind);
    }

    const terminal = TERMINAL_STATUSES.get(status);
    if (!terminal || call.terminal) return;
    call.terminal = true;
    call.status = terminal;
    if (terminal === 'failed') this.#failedCount += 1;
    // A call first seen already terminal has no observed start: its duration is unknown,
    // not 0. Only a real first-seen → terminal interval counts.
    if (!first && atMs >= call.seenMs) {
      call.durationMs = Math.max(0, Math.round(atMs - call.seenMs));
      this.#totalMs += call.durationMs;
    }
    this.#last = call;
  }

  /** The latest-turn snapshot for the report, or null when no turn was observed. */
  snapshot() {
    if (!this.#observed) return null;
    let active = null;
    if (this.#open) {
      // Map order is start order: the last still-running call is the most recent one.
      for (const call of this.#calls.values()) {
        if (!call.terminal) active = call;
      }
    }
    return {
      calls: this.#callsCount,
      failed: this.#failedCount,
      totalMs: this.#totalMs,
      active: active ? { kind: active.kind, since: active.seenAt } : null,
      last: this.#last
        ? { kind: this.#last.kind, status: this.#last.status, durationMs: this.#last.durationMs }
        : null,
    };
  }
}
