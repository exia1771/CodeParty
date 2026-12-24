// receivers.work (Hub docs/contracts/receiver-work.md): desktop-only display data about
// what the route's current native session did. Nothing of it is ever logged. It leaves the
// process only two ways: `snapshot()`, which only the work sync sends, and `persisted()`,
// which `WorkStore` writes to the receiver's own state directory (`<stateDir>/work/`, one
// owner-only file per route) so the panel survives a receiver restart that resumes the same
// native session. Both carry only redacted, contract-bounded text; thought text only while
// show_thoughts is on (turning it off strips it from memory and disk).
//
// Separate from the runtime / metrics reports on purpose: those keep discarding titles,
// commands, paths and reasoning. This path exists only while the Hub declares
// `receiver_work`, and thought text only while the friend's show_thoughts is on.
//
// Background tasks (Hub docs/contracts/receiver-background-tasks.md) ride on the same log:
// sub-agents and background commands the harness started on its own. They are collected and
// sent only while the Hub also declares `receiver_background_tasks` (`backgroundTasks`);
// otherwise the snapshot stays exactly what older Hubs accept. They are not plan activity,
// survive turn ends, and leave only with a replaced native session.
import { createHash } from 'node:crypto';
import { mkdir, readdir, readFile, rename, rm, stat, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { msg } from './locale.mjs';

export const WORK_LIMITS = Object.freeze({
  sessionKey: 128, files: 300, path: 1024, planEntries: 50, planText: 500, steps: 60,
  itemsPerStep: 80, itemId: 256, title: 300, command: 4000, thought: 16000, itemPaths: 20,
  bodyBytes: 1024 * 1024,
});
export const BACKGROUND_LIMITS = Object.freeze({
  tasks: 50, id: 256, title: 300, detail: 4000, agentLabel: 200, model: 200, latestActivity: 300, result: 8000,
  operations: 256, operationSummary: 240, operationDurationMs: 31536000000, operationFiles: 8,
});
const TASK_KINDS = new Set(['subagent', 'command', 'other']);
// Tasks kept in memory beyond the 50 sent (finished ones go first when this is exceeded).
const MAX_TRACKED_TASKS = 200;
const ITEM_KINDS = new Set(['thought', 'command', 'edit', 'read', 'search', 'fetch', 'tool']);
const ITEM_STATUSES = new Set(['running', 'completed', 'failed', 'cancelled', 'unknown']);
const TERMINAL = new Set(['completed', 'failed', 'cancelled']);
const FILE_CHANGES = new Set(['added', 'modified', 'deleted', 'renamed']);
// Files kept in memory beyond the 300 sent, so a busy session still ranks by recency.
const MAX_TRACKED_FILES = 1000;
const MAX_UNATTRIBUTED = 5000;
// Body budget below the Hub's 1 MiB limit, leaving room for the command envelope.
const BODY_BUDGET = WORK_LIMITS.bodyBytes - 4096;
// The persisted form carries a little more per item (timing flags, plan sequence), so it
// gets twice the body budget; a file above `MAX_STATE_BYTES` is never read.
const PERSIST_BUDGET = WORK_LIMITS.bodyBytes * 2;
const MAX_STATE_BYTES = WORK_LIMITS.bodyBytes * 4;
const PERSIST_VERSION = 1;
// Snapshot / persisted budgets, tried in order until the result fits.
// Background task result / detail shrink first, before step items are dropped.
const BUDGETS = [
  { thought: WORK_LIMITS.thought, command: WORK_LIMITS.command, items: WORK_LIMITS.itemsPerStep,
    result: BACKGROUND_LIMITS.result, detail: BACKGROUND_LIMITS.detail },
  { thought: 4000, command: 1000, items: WORK_LIMITS.itemsPerStep, result: 1000, detail: 500 },
  { thought: 1000, command: 400, items: 40, result: 200, detail: 200 },
  { thought: 0, command: 200, items: 20, result: 0, detail: 0 },
  { thought: 0, command: 0, items: 5, result: 0, detail: 0 },
];
const CONTROL = /[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/g;
const ANY_CONTROL = /[\u0000-\u001f\u007f-\u009f]/;
const TIMELINE_ATTRIBUTION_LIMIT = 256;
const TIMELINE_TURN_KEY = /^[a-f0-9]{64}$/;
const validSourceEventId = value => typeof value === "string" && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value) && value !== "00000000-0000-0000-0000-000000000000";
const validTimelineTurnKey = value => typeof value === 'string' && TIMELINE_TURN_KEY.test(value);

/**
 * Opaque, stable key for one native session of one route: (route, native session id), never
 * the receiver instance, so a restart that resumes the same native session keeps its key.
 */
export function workSessionKey(...parts) {
  return `w1-${createHash('sha256').update(parts.map(String).join('\u0000')).digest('hex').slice(0, 40)}`;
}

/** One observed execution in the given work session. Native turn identifiers never leave this reducer. */
export function timelineTurnKey(sessionKey, turnId) {
  if (typeof sessionKey !== 'string' || !sessionKey || sessionKey.length > WORK_LIMITS.sessionKey
    || typeof turnId !== 'string' || !turnId || turnId.length > 256 || ANY_CONTROL.test(turnId) || !turnId.isWellFormed()) return null;
  return createHash('sha256').update(JSON.stringify(['harnesshub.timeline.turn.v1', sessionKey, turnId])).digest('hex');
}

/** Contract-safe text: no control characters except \t \n \r, no lone surrogates. */
function clean(value, max, { tail = false, line = false } = {}) {
  if (typeof value !== 'string') return null;
  let text = value.replace(CONTROL, ' ');
  if (line) text = text.replace(/\s+/g, ' ').trim();
  if (text.length > max) text = tail ? text.slice(text.length - max) : `${text.slice(0, max - 1)}…`;
  text = text.toWellFormed();
  return text.length > 0 ? text : null;
}

function safeItemId(value) {
  if (typeof value !== 'string' || value.length === 0) return null;
  if (value.length <= WORK_LIMITS.itemId && !ANY_CONTROL.test(value) && value.isWellFormed()) return value;
  return `h-${createHash('sha256').update(value).digest('hex')}`;
}

const isWindowsAbsolute = value => /^[a-z]:[\\/]/i.test(value) || /^\\\\[^\\]/.test(value);

/**
 * Workspace-relative with '/' when inside the bound workspace root, otherwise the native
 * absolute path. Relative native paths are taken relative to the root. Invalid → null.
 */
export function normalizeWorkPath(value, root = null) {
  if (typeof value !== 'string' || value.length === 0 || ANY_CONTROL.test(value) || !value.isWellFormed()) return null;
  let result = value;
  const windowsRoot = typeof root === 'string' && isWindowsAbsolute(root);
  const posixRoot = typeof root === 'string' && root.startsWith('/');
  if (windowsRoot && !value.startsWith('/')) {
    const resolved = path.win32.resolve(root, value);
    const relative = path.win32.relative(root, resolved);
    result = relative && !relative.startsWith('..') && !path.win32.isAbsolute(relative) ? relative.replaceAll('\\', '/') : resolved;
  } else if (posixRoot && !isWindowsAbsolute(value)) {
    const resolved = path.posix.resolve(root, value);
    const relative = path.posix.relative(root, resolved);
    result = relative && !relative.startsWith('..') && !path.posix.isAbsolute(relative) ? relative : resolved;
  } else if (!root && !isWindowsAbsolute(value) && !value.startsWith('/')) {
    result = value.replaceAll('\\', '/').replace(/^\.\//, '');
  }
  return result.length > 0 && result.length <= WORK_LIMITS.path ? result : null;
}

function splitLines(text) {
  if (text.length === 0) return [];
  const lines = text.split(/\r?\n/);
  if (lines.at(-1) === '') lines.pop();
  return lines;
}

/**
 * Lines added / removed going from oldText to newText (null oldText = new file, null
 * newText = deleted file), by a Myers shortest edit script. Very large or very different
 * inputs return null (unknown) instead of blocking the event loop.
 */
export function countLineDiff(oldText, newText, { maxLines = 20000, maxEdits = 2000 } = {}) {
  if (oldText != null && typeof oldText !== 'string') return null;
  if (newText != null && typeof newText !== 'string') return null;
  if (oldText == null && newText == null) return null;
  const a = oldText == null ? [] : splitLines(oldText);
  const b = newText == null ? [] : splitLines(newText);
  let start = 0;
  while (start < a.length && start < b.length && a[start] === b[start]) start += 1;
  let endA = a.length, endB = b.length;
  while (endA > start && endB > start && a[endA - 1] === b[endB - 1]) { endA -= 1; endB -= 1; }
  const n = endA - start, m = endB - start;
  if (n === 0 || m === 0) return { added: m, removed: n };
  if (n + m > maxLines) return null;
  const max = Math.min(n + m, maxEdits);
  const offset = max + 1;
  const v = new Int32Array(2 * max + 3);
  for (let d = 0; d <= max; d += 1) {
    for (let k = -d; k <= d; k += 2) {
      let x = k === -d || (k !== d && v[offset + k - 1] < v[offset + k + 1]) ? v[offset + k + 1] : v[offset + k - 1] + 1;
      let y = x - k;
      while (x < n && y < m && a[start + x] === b[start + y]) { x += 1; y += 1; }
      v[offset + k] = x;
      if (x >= n && y >= m) {
        const common = (n + m - d) / 2;
        return { added: m - common, removed: n - common };
      }
    }
  }
  return null;
}

/** '+' / '-' lines of a unified diff, counted inside its @@ hunks (headers excluded). */
export function countUnifiedDiff(diff) {
  if (typeof diff !== 'string') return null;
  let added = 0, removed = 0, oldLeft = 0, newLeft = 0, hunks = 0;
  const lines = diff.split('\n');
  for (const raw of lines) {
    const line = raw.endsWith('\r') ? raw.slice(0, -1) : raw;
    const header = /^@@ -\d+(?:,(\d+))? \+\d+(?:,(\d+))? @@/.exec(line);
    if (header) {
      hunks += 1;
      oldLeft = header[1] === undefined ? 1 : Number(header[1]);
      newLeft = header[2] === undefined ? 1 : Number(header[2]);
      continue;
    }
    if (oldLeft <= 0 && newLeft <= 0) continue;
    if (line.startsWith('+')) { added += 1; newLeft -= 1; }
    else if (line.startsWith('-')) { removed += 1; oldLeft -= 1; }
    else if (line.startsWith('\\')) continue;
    else if (line.startsWith(' ') || line === '') { oldLeft -= 1; newLeft -= 1; }
    else { oldLeft = 0; newLeft = 0; }
  }
  if (hunks > 0) return { added, removed };
  // No hunk headers: a bare +/- listing. File headers are not changes.
  for (const line of lines) {
    if (line.startsWith('+') && !line.startsWith('+++ ')) added += 1;
    else if (line.startsWith('-') && !line.startsWith('--- ')) removed += 1;
  }
  return { added, removed };
}

/** Whole-file text as line counts (an added or deleted file). */
export function countTextLines(text) {
  return typeof text === 'string' ? splitLines(text).length : null;
}

const sum = (left, right) => (left == null || right == null ? null : left + right);
const iso = ms => (ms == null ? null : new Date(ms).toISOString());
const OPERATION_KEY = /^[A-Za-z0-9_.:/-]{1,128}$/;
const MESSAGE_ID = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i;
const validMessageId = id => typeof id === 'string' && MESSAGE_ID.test(id) && /[1-9a-f]/i.test(id);
const compareOperations = (left, right) => left.at < right.at ? -1 : left.at > right.at ? 1
  : left.id < right.id ? -1 : left.id > right.id ? 1 : 0;

/** Read only the message ID from the successful Hub tool response envelope. */
export function hubSentMessageId(result) {
  if (!result || result.isError || result.is_error) return undefined;
  const viewId = view => view?.error ? undefined : view?.data?.message_id;
  const structured = viewId(result.structuredContent ?? result.structured_content ?? result);
  if (validMessageId(structured)) return structured;
  for (const block of Array.isArray(result.content) ? result.content : []) {
    if (block?.type !== 'text' || typeof block.text !== 'string' || block.text.length > 16_384) continue;
    try {
      const id = viewId(JSON.parse(block.text));
      if (validMessageId(id)) return id;
    } catch { /* A tool content block can be plain text. */ }
  }
  return undefined;
}

export function backgroundOperationFiles(files) {
  if (!Array.isArray(files)) return [];
  const targets = new Map();
  const safe = value => typeof value === 'string' && value.length > 0 && value.length <= WORK_LIMITS.path
    && !ANY_CONTROL.test(value) && value.isWellFormed();
  const lineCount = value => Number.isInteger(value) && value >= 0 && value <= 2147483647;
  for (const file of files) {
    if (!safe(file?.path)) continue;
    const { path, kind, previous_path, added_lines, removed_lines } = file;
    const edit = FILE_CHANGES.has(kind);
    if (!edit && !['read', 'list', 'search'].includes(kind)) continue;
    const key = kind + '\0' + path;
    if (targets.has(key)) continue;
    targets.set(key, { path, kind,
      ...(kind === 'renamed' && safe(previous_path) ? { previous_path } : {}),
      ...(edit && lineCount(added_lines) ? { added_lines } : {}),
      ...(edit && lineCount(removed_lines) ? { removed_lines } : {}) });
    if (targets.size >= BACKGROUND_LIMITS.operationFiles) break;
  }
  return [...targets.values()];
}

/** Native identity, tool, observation time and bounded presentation data. */
export function backgroundOperation(id, tool, at = Date.now(), { summary, status, duration_ms, exit_code, files, message_id } = {}) {
  if (typeof id !== 'string' || !id || typeof tool !== 'string' || !OPERATION_KEY.test(tool)) return null;
  const timestamp = typeof at === 'string' ? Date.parse(at) : at;
  if (!Number.isSafeInteger(timestamp) || timestamp < 0 || timestamp > 253402300799999) return null;
  const description = clean(summary, BACKGROUND_LIMITS.operationSummary, { line: true });
  const targets = backgroundOperationFiles(files);
  return { id: OPERATION_KEY.test(id) ? id : `h-${createHash('sha256').update(id).digest('hex')}`, tool, at: iso(timestamp),
    ...(description ? { summary: description } : {}),
    ...(ITEM_STATUSES.has(status) ? { status } : {}),
    ...(Number.isSafeInteger(duration_ms) && duration_ms >= 0 && duration_ms <= BACKGROUND_LIMITS.operationDurationMs ? { duration_ms } : {}),
    ...(tool === 'commandExecution' && Number.isInteger(exit_code) && exit_code >= -2147483648 && exit_code <= 2147483647 ? { exit_code } : {}),
    ...(targets.length ? { files: targets } : {}),
    ...(validMessageId(message_id) ? { message_id: message_id.toLowerCase() } : {}) };
}

/** Keep the first identity and time; a terminal observation refines the same operation. */
export function mergeBackgroundOperation(previous, incoming) {
  if (previous.tool !== incoming.tool) return previous;
  let status = previous.status;
  if (!status || status === 'running' && incoming.status === 'unknown' || !TERMINAL.has(status) && TERMINAL.has(incoming.status)) {
    status = incoming.status ?? status;
  }
  const compatible = !TERMINAL.has(previous.status) || !incoming.status || previous.status === incoming.status;
  const expandsSummary = previous.summary && incoming.summary?.startsWith(previous.summary + ' \u00b7 ');
  const summary = compatible && expandsSummary ? incoming.summary : previous.summary ?? incoming.summary;
  const duration = previous.duration_ms ?? (compatible ? incoming.duration_ms : undefined);
  const exitCode = previous.exit_code ?? (compatible ? incoming.exit_code : undefined);
  const files = compatible && incoming.files && (!TERMINAL.has(previous.status) || incoming.status === previous.status)
    ? incoming.files : previous.files ?? (compatible ? incoming.files : undefined);
  const message = previous.message_id ?? (compatible ? incoming.message_id : undefined);
  if (status === previous.status && summary === previous.summary && duration === previous.duration_ms && exitCode === previous.exit_code
      && message === previous.message_id && JSON.stringify(files) === JSON.stringify(previous.files))
    return previous;
  return { ...previous, ...(summary ? { summary } : {}), ...(status ? { status } : {}),
    ...(duration != null ? { duration_ms: duration } : {}), ...(exitCode != null ? { exit_code: exitCode } : {}),
    ...(files ? { files } : {}), ...(message ? { message_id: message } : {}) };
}
const planStatus = value => (value === 'in_progress' || value === 'inProgress' ? 'in_progress'
  : value === 'completed' ? 'completed' : 'pending');

function mergeChange(prior, next) {
  if (!prior) return next;
  if (next === 'deleted') return 'deleted';
  if (prior === 'deleted') return 'modified';
  if (prior === 'added') return 'added';
  if (prior === 'renamed') return 'renamed';
  return next === 'added' ? 'modified' : next;
}

/** One route's work data for its current native session. */
export class WorkLog {
  #now;
  #files = new Map();
  #filesTruncated = false;
  #plan = [];
  #planObservations = 0;
  #planUpdatedAt = null;
  #steps = new Map();
  #unplanned = { items: [], truncated: false };
  #unplannedActivity = false;
  #items = new Map();
  #timelineActivities = false;
  #timelinePlanTurnKey = null;
  #activityAttributions = false;
  #timelinePlanSourceEventId = null;
  #backgroundSources = new Map();
  #unattributed = new Set();
  #thought = null;
  #sequence = 0;
  #showThoughts = false;
  #tasks = new Map();
  #backgroundTasks = false;
  #backgroundTaskHistory = false;
  #backgroundTaskDetails = false;
  #backgroundTaskTargets = false;

  /**
   * `redact` is applied to titles, commands and thought text when a snapshot (or the
   * persisted form) is built; `showThoughts` gates whether thought text is kept at all.
   * `onChange({ urgent })` is set by WorkStore to persist changes.
   */
  constructor({ now = () => Date.now(), redact = text => text, root = null, showThoughts = false,
    backgroundTasks = false, backgroundTaskHistory = false, backgroundTaskDetails = false, backgroundTaskTargets = false,
    unplannedActivity = false, fileWorktrees = false, displayMetadata = false, timelineActivities = false, activityAttributions = false } = {}) {
    this.#now = now;
    this.redact = redact;
    this.root = root;
    this.#showThoughts = showThoughts === true;
    this.#backgroundTasks = backgroundTasks === true;
    this.#backgroundTaskHistory = backgroundTaskHistory === true;
    this.#backgroundTaskDetails = backgroundTaskDetails === true;
    this.#backgroundTaskTargets = backgroundTaskTargets === true;
    this.#unplannedActivity = unplannedActivity === true;
    this.#fileWorktrees = fileWorktrees === true;
    this.#displayMetadata = displayMetadata === true;
    this.#timelineActivities = timelineActivities === true;
    this.#activityAttributions = activityAttributions === true;
    this.sessionKey = null;
    this.nativeSessionId = null;
    this.revision = 0;
    this.updatedAt = null;
    this.onChange = null;
    this.onFile = null;
  }

  #displayMetadata;
  get displayMetadata() { return this.#displayMetadata; }
  set displayMetadata(value) {
    const next = value === true;
    if (next === this.#displayMetadata) return;
    this.#displayMetadata = next;
    if (this.hasContent) this.#metadataChanged();
  }

  #fileWorktrees;
  get fileWorktrees() { return this.#fileWorktrees; }
  set fileWorktrees(value) {
    const next = value === true;
    if (next === this.#fileWorktrees) return;
    this.#fileWorktrees = next;
    if (!next) for (const entry of this.#files.values()) delete entry.worktree;
    if (this.#files.size) this.#metadataChanged();
  }

  get showThoughts() { return this.#showThoughts; }

  get activityAttributions() { return this.#activityAttributions; }
  set activityAttributions(value) {
    const next = value === true;
    if (next === this.#activityAttributions) return;
    this.#activityAttributions = next;
    if (!next) {
      this.#timelinePlanSourceEventId = null;
      this.#backgroundSources.clear();
      for (const item of this.#items.values()) if (item.timelineAttribution) delete item.timelineAttribution.sourceEventId;
      this.#metadataChanged();
    }
  }

  get timelineActivities() { return this.#timelineActivities; }
  set timelineActivities(value) {
    const next = value === true;
    if (next === this.#timelineActivities) return;
    this.#timelineActivities = next;
    if (next) return;
    // No backfill when the capability returns. Only observations made while it is enabled
    // carry proof; this metadata is deliberately absent from WorkStore's persisted schema.
    let changed = this.#timelinePlanTurnKey !== null;
    this.#timelinePlanTurnKey = null;
    this.#timelinePlanSourceEventId = null;
    for (const item of this.#items.values()) {
      if (item.timelineAttribution) { delete item.timelineAttribution; changed = true; }
    }
    if (changed) this.#metadataChanged();
  }

  /** Turning show_thoughts off forgets every collected thought text (memory and, via onChange, disk). */
  set showThoughts(value) {
    const next = value === true;
    if (next === this.#showThoughts) return;
    this.#showThoughts = next;
    if (next) return;
    let stripped = false;
    for (const item of this.#items.values()) {
      if (item.text) { item.text = ''; stripped = true; }
    }
    if (stripped) {
      // WorkSync compares revisions; revocation must supersede the previously
      // sent text even when no further native delta arrives.
      this.#touch(this.#now(), true);
    }
  }

  get backgroundTasks() { return this.#backgroundTasks; }

  /**
   * The Hub declares `receiver_background_tasks`: only then are tasks collected and the
   * snapshot carries `background_tasks`. Turning it off forgets every task (memory and disk).
   */
  set backgroundTasks(value) {
    const next = value === true;
    if (next === this.#backgroundTasks) return;
    this.#backgroundTasks = next;
    if (next) { this.#touch(this.#now()); return; }
    const had = this.#tasks.size > 0;
    this.#tasks.clear();
    this.#backgroundSources.clear();
    this.#touch(this.#now());
    if (had) this.onChange?.({ urgent: true });
  }

  get backgroundTaskHistory() { return this.#backgroundTaskHistory; }

  set backgroundTaskHistory(value) {
    const next = value === true;
    if (next === this.#backgroundTaskHistory) return;
    this.#backgroundTaskHistory = next;
    if (this.#tasks.size) this.#touch(this.#now());
  }

  get backgroundTaskDetails() { return this.#backgroundTaskDetails; }

  set backgroundTaskDetails(value) {
    const next = value === true;
    if (next === this.#backgroundTaskDetails) return;
    this.#backgroundTaskDetails = next;
    if (this.#tasks.size) this.#touch(this.#now());
  }

  get backgroundTaskTargets() { return this.#backgroundTaskTargets; }

  set backgroundTaskTargets(value) {
    const next = value === true;
    if (next === this.#backgroundTaskTargets) return;
    this.#backgroundTaskTargets = next;
    if (this.#tasks.size) this.#touch(this.#now());
  }

  get unplannedActivity() { return this.#unplannedActivity; }

  set unplannedActivity(value) {
    const next = value === true;
    if (next === this.#unplannedActivity) return;
    this.#unplannedActivity = next;
    if (next || this.#unplanned.items.length === 0) return;
    this.#forgetItems(this.#unplanned);
    this.#unplanned = { items: [], truncated: false };
    this.#touch(this.#now());
    this.onChange?.({ urgent: true });
  }

  /**
   * Switch to `key` (the native session `nativeSessionId`); a different key is a replaced
   * native session and starts from zero.
   */
  ensureSession(key, nativeSessionId = this.nativeSessionId) {
    if (key !== this.sessionKey) this.reset(key);
    this.nativeSessionId = this.sessionKey && typeof nativeSessionId === 'string' ? nativeSessionId : null;
    return this.sessionKey;
  }

  /** New native session: new key, revision 1 (an empty snapshot replaces the old one), nothing carried over. */
  reset(key = null) {
    this.nativeSessionId = null;
    this.sessionKey = typeof key === 'string' && key.length > 0 && key.length <= WORK_LIMITS.sessionKey ? key : null;
    this.#files.clear();
    this.#filesTruncated = false;
    this.#plan = [];
    this.#planUpdatedAt = null;
    this.#timelinePlanTurnKey = null;
    this.#timelinePlanSourceEventId = null;
    this.#backgroundSources.clear();
    this.#steps.clear();
    this.#unplanned = { items: [], truncated: false };
    this.#items.clear();
    this.#unattributed.clear();
    this.#thought = null;
    this.#tasks.clear();
    this.revision = this.sessionKey ? 1 : 0;
    this.updatedAt = this.sessionKey ? this.#now() : null;
    // The previous session's persisted state goes at once.
    this.onChange?.({ urgent: true });
  }

  /** A newer stored revision exists for this key (e.g. a lost response); continue above it. */
  advanceRevision(stored) {
    if (Number.isSafeInteger(stored) && stored >= this.revision) this.revision = stored + 1;
  }

  #touch(at, urgent = false) {
    if (!this.sessionKey) return;
    this.revision += 1;
    this.updatedAt = at;
    this.onChange?.({ urgent });
  }

  #metadataChanged() {
    if (!this.sessionKey) return;
    this.revision += 1;
    this.onChange?.({ urgent: false });
  }

  get hasPlan() { return this.#plan.length > 0; }

  get planObservations() { return this.#planObservations; }

  hasUnfinishedPlanSince(observation) {
    return this.#planObservations > observation && this.#plan.some(step => step.status !== 'completed');
  }

  /** The plan has steps and at least one is not completed (regardless of when it was observed). */
  get hasUnfinishedPlan() { return this.#plan.some(step => step.status !== 'completed'); }

  /** Step texts and statuses: a continuation that leaves it unchanged made no plan progress. */
  get planSignature() { return JSON.stringify(this.#plan.map(step => [step.text, step.status])); }

  /** Background tasks in a final state (continuations wake the harness for ones it has not seen end). */
  endedTasks() {
    return [...this.#tasks.values()].filter(task => TERMINAL.has(task.status))
      .map(task => ({ id: task.id, kind: task.kind, status: task.status, title: task.title }));
  }

  /** Any background task still running. */
  get hasRunningTasks() { return [...this.#tasks.values()].some(task => task.status === 'running'); }

  get hasContent() {
    return this.#files.size > 0 || this.hasPlan || this.#tasks.size > 0 || this.#unplanned.items.length > 0;
  }

  /** Replace the plan with the harness's latest one. Returns true when anything changed. */
  setPlan(entries, at = this.#now(), turnKey = null, sourceEventId = null) {
    if (!this.sessionKey || !Array.isArray(entries)) return false;
    this.#planObservations++;
    const next = entries.slice(0, WORK_LIMITS.planEntries).map((entry, index) => ({
      text: clean(entry?.text, WORK_LIMITS.planText, { line: true }) ?? msg(`步骤 ${index + 1}`, `Step ${index + 1}`),
      status: planStatus(entry?.status),
    }));
    const old = this.#plan, used = new Set(), steps = new Map();
    const plan = next.map((entry, index) => {
      // The same text keeps its timing and activity even when entries move.
      let match = old[index]?.text === entry.text ? index : -1;
      if (match < 0) match = old.findIndex((item, position) => !used.has(position) && item.text === entry.text);
      if (match >= 0 && used.has(match)) match = -1;
      const prior = match >= 0 ? old[match] : null;
      if (match >= 0) used.add(match);
      const id = String(index);
      let { startedAt = null, completedAt = null, activeSeq = null } = prior ?? {};
      if (entry.status === 'in_progress' && prior?.status !== 'in_progress') {
        startedAt ??= at;
        activeSeq = ++this.#sequence;
      }
      if (entry.status === 'completed') { if (prior?.status !== 'completed') completedAt = at; }
      else completedAt = null;
      if (prior && this.#steps.has(prior.id)) steps.set(id, this.#steps.get(prior.id));
      return { id, text: entry.text, status: entry.status, startedAt, completedAt, activeSeq };
    });
    const changed = plan.length !== old.length || plan.some((entry, index) =>
      entry.text !== old[index].text || entry.status !== old[index].status);
    // Activity of entries that left the plan leaves with them.
    const kept = new Set([...steps.values()]);
    for (const step of this.#steps.values()) if (!kept.has(step)) this.#forgetItems(step);
    for (const [id, step] of steps) step.id = id;
    this.#plan = plan;
    this.#steps = steps;
    if (changed) {
      this.#planUpdatedAt = at;
      this.#timelinePlanTurnKey = this.#timelineActivities && validTimelineTurnKey(turnKey) ? turnKey : null;
      this.#timelinePlanSourceEventId = this.#activityAttributions && this.#timelinePlanTurnKey && validSourceEventId(sourceEventId) ? sourceEventId : null;
      this.#touch(at);
    }
    return changed;
  }

  #forgetItems(step) {
    for (const item of step.items) {
      this.#items.delete(item.id);
      this.#remember(item.id);
    }
  }

  #remember(id) {
    this.#unattributed.add(id);
    if (this.#unattributed.size > MAX_UNATTRIBUTED) this.#unattributed.delete(this.#unattributed.values().next().value);
  }

  /** Contract §4 step attribution: current → most recently started → first pending. */
  #target() {
    if (this.#plan.length === 0) return null;
    let best = null;
    for (const entry of this.#plan) {
      if (entry.status === 'in_progress' && (!best || (entry.activeSeq ?? 0) > (best.activeSeq ?? 0))) best = entry;
    }
    if (best) return best.id;
    for (const entry of this.#plan) {
      if (entry.activeSeq != null && (!best || entry.activeSeq > best.activeSeq)) best = entry;
    }
    if (best) return best.id;
    return (this.#plan.find(entry => entry.status === 'pending') ?? this.#plan.at(-1)).id;
  }

  #create(id, kind, at) {
    const stepId = this.#target();
    let step;
    if (stepId === null) {
      if (!this.#unplannedActivity) { this.#remember(id); return null; }
      step = this.#unplanned;
    } else {
      step = this.#steps.get(stepId);
      if (!step) { step = { id: stepId, items: [], truncated: false }; this.#steps.set(stepId, step); }
    }
    const item = { id, kind, title: null, systemLabel: null, systemDetail: null, status: 'running', startedAt: at, endedAt: null, durationMs: null,
      nativeDuration: false, text: '', command: null, exitCode: null, paths: [], addedLines: null, removedLines: null,
      step, firstTerminal: false };
    step.items.push(item);
    this.#items.set(id, item);
    while (step.items.length > WORK_LIMITS.itemsPerStep) {
      const dropped = step.items.shift();
      this.#items.delete(dropped.id);
      this.#remember(dropped.id);
      step.truncated = true;
    }
    return item;
  }

  /**
   * Create or refine one native activity by its native id. Fields left undefined keep
   * their value. Activity first seen without a plan stays separate from later plans.
   */
  item(nativeId, patch = {}, at = this.#now(), timeline = undefined) {
    if (!this.sessionKey) return false;
    if (patch.kind !== 'thought') this.closeThought(at);
    const id = safeItemId(nativeId);
    if (!id || this.#unattributed.has(id)) return false;
    let item = this.#items.get(id);
    const first = !item;
    if (!item) {
      item = this.#create(id, ITEM_KINDS.has(patch.kind) ? patch.kind : 'tool', at);
      if (!item) return false;
    } else if (ITEM_KINDS.has(patch.kind)) {
      item.kind = patch.kind;
    }
    if (this.#timelineActivities && timeline !== undefined) {
      const turnKey = validTimelineTurnKey(timeline?.turnKey) ? timeline.turnKey : null;
      const skill = timeline?.skill === true && item.kind === 'tool';
      // The first canonical observation owns the ID. A later event with a different or
      // missing turn cannot repurpose that same WorkLog item; omit its ambiguous proof.
      // An already restored or unclassified item is never retroactively attributed.
      if (first && item.kind !== 'thought' && (turnKey || skill))
        item.timelineAttribution = { turnKey, skill, ...(this.#activityAttributions && turnKey && validSourceEventId(timeline?.sourceEventId) ? { sourceEventId: timeline.sourceEventId } : {}) };
      else if (item.timelineAttribution && (item.timelineAttribution.turnKey !== turnKey
        || item.timelineAttribution.skill !== skill))
        delete item.timelineAttribution;
    }
    if (patch.title !== undefined) item.title = typeof patch.title === 'string' ? patch.title : null;
    if (patch.systemLabel !== undefined) {
      item.systemLabel = typeof patch.systemLabel === 'string' && patch.systemLabel.length > 0 && patch.systemLabel.length <= 64 ? patch.systemLabel : null;
    } else if (patch.title !== undefined && patch.systemDetail === undefined) {
      item.systemLabel = null;
    }
    if (patch.systemDetail !== undefined) {
      item.systemDetail = typeof patch.systemDetail === 'string' && patch.systemDetail.length > 0
        ? patch.systemDetail.slice(0, 256) : null;
    } else if (patch.title !== undefined || patch.systemLabel !== undefined) {
      item.systemDetail = null;
    }
    if (patch.command !== undefined) item.command = typeof patch.command === 'string' ? patch.command : null;
    if (patch.text !== undefined && this.showThoughts && item.kind === 'thought')
      item.text = typeof patch.text === 'string' ? patch.text : '';
    if (Number.isSafeInteger(patch.exitCode)) item.exitCode = patch.exitCode;
    if (Array.isArray(patch.paths)) {
      for (const raw of patch.paths) {
        const normalized = normalizeWorkPath(raw, this.root);
        if (normalized && !item.paths.includes(normalized) && item.paths.length < WORK_LIMITS.itemPaths) item.paths.push(normalized);
      }
    }
    if (patch.lines !== undefined) {
      item.addedLines = patch.lines ? patch.lines.added : null;
      item.removedLines = patch.lines ? patch.lines.removed : null;
    }
    if (Number.isSafeInteger(patch.durationMs) && patch.durationMs >= 0) { item.durationMs = patch.durationMs; item.nativeDuration = true; }
    if (ITEM_STATUSES.has(patch.status) && item.status !== patch.status && !TERMINAL.has(item.status)) {
      item.status = patch.status;
      if (TERMINAL.has(patch.status)) {
        item.endedAt = Math.max(at, item.startedAt);
        // A call first seen already finished has no observed start: unknown, never 0.
        if (first) item.firstTerminal = true;
        if (!item.nativeDuration && !item.firstTerminal) item.durationMs = Math.max(0, item.endedAt - item.startedAt);
      }
    }
    this.#touch(at);
    return true;
  }

  /** Consecutive thought chunks form one thought item until other activity or turn end. */
  appendThought(text, at = this.#now()) {
    if (!this.sessionKey || typeof text !== 'string') return false;
    if (!this.#thought) {
      const id = `thought-${++this.#sequence}`;
      const item = this.#create(id, 'thought', at);
      this.#thought = { id, item };
    }
    const { item } = this.#thought;
    if (!item) return false;
    if (this.showThoughts) {
      item.text += text;
      // Keep twice the sendable tail so redaction sees whole secrets before trimming.
      if (item.text.length > WORK_LIMITS.thought * 2) item.text = item.text.slice(item.text.length - WORK_LIMITS.thought * 2);
    }
    this.#touch(at);
    return true;
  }

  closeThought(at = this.#now()) {
    const open = this.#thought;
    this.#thought = null;
    if (!open?.item || TERMINAL.has(open.item.status)) return;
    open.item.status = 'completed';
    open.item.endedAt = Math.max(at, open.item.startedAt);
    open.item.durationMs = open.item.endedAt - open.item.startedAt;
    this.#touch(at);
  }

  /** The native turn ended: open thoughts close, still-running items become unknown. */
  endTurn(at = this.#now()) {
    if (!this.sessionKey) return;
    this.closeThought(at);
    let changed = false;
    for (const item of this.#items.values()) {
      if (item.status === 'running') { item.status = 'unknown'; changed = true; }
    }
    if (changed) this.#touch(at);
    this.onChange?.({ urgent: true });
  }

  /**
   * Create or refine one background task by its native id (Codex agent thread id, DSH
   * subagent / job id). Only strings replace text fields (a null never wipes a known value);
   * `activity: true` counts one more observed activity inside the task; `create: false`
   * only updates a known task. An `operation` counts a deduplicated native helper tool event.
   * A finished task keeps its first end state and goes back to
   * running only with `reopen`.
   * Never touched by endTurn and never attributed to plan steps. Returns { changed, ended }
   * (`ended`: the task just reached completed / failed / cancelled).
   */
  task(nativeId, patch = {}, at = this.#now()) {
    const none = { changed: false, ended: false };
    if (!this.sessionKey || !this.#backgroundTasks || !patch || typeof patch !== 'object') return none;
    const id = safeItemId(nativeId);
    if (!id) return none;
    let task = this.#tasks.get(id);
    const first = !task;
    if (!task) {
      if (patch.create === false) return none;
      task = { id, kind: TASK_KINDS.has(patch.kind) ? patch.kind : 'other', title: null, titleKey: null, detail: null, agentLabel: null,
        model: null, status: 'running', startedAt: at, endedAt: null, durationMs: null, nativeDuration: false,
        firstTerminal: false, updatedAt: at, exitCode: null, activityCount: null, latestActivity: null, latestActivityKey: null,
        result: null, resultKey: null, resultClipped: false };
    }
    const rawOperation = patch.operation;
    const operation = rawOperation && backgroundOperation(rawOperation.id, rawOperation.tool, rawOperation.at ?? at, {
      ...rawOperation,
      summary: typeof rawOperation.summary === 'string' ? this.redact(rawOperation.summary) : undefined,
      files: backgroundOperationFiles(rawOperation.files).map(file => ({
        ...file,
        path: this.#operationPath(file.path),
        previous_path: this.#operationPath(file.previous_path),
      })),
    });
    if (patch.operation && (!operation || (patch.kind ?? task.kind) !== 'subagent')) return none;
    const previousOperations = task.operations ?? [];
    let safeOperation = operation;
    if (operation && this.redact(operation.tool) !== operation.tool) {
      safeOperation = backgroundOperation(operation.id, 'tool', operation.at, operation);
    }
    if (safeOperation) {
      const index = previousOperations.findIndex(entry => entry.id === safeOperation.id);
      if (index >= 0) {
        const merged = mergeBackgroundOperation(previousOperations[index], safeOperation);
        if (merged === previousOperations[index]) return none;
        task.operations = previousOperations.with(index, merged);
        task.updatedAt = Math.max(at, task.updatedAt);
        this.#touch(Math.max(at, this.updatedAt ?? at));
        return { changed: true, ended: false };
      }
      if (previousOperations.length === BACKGROUND_LIMITS.operations && compareOperations(safeOperation, previousOperations[0]) <= 0) return none;
    }
    const { operations: _operations, ...previousTask } = task;
    const before = first ? null : JSON.stringify(previousTask);
    if (TASK_KINDS.has(patch.kind) && (task.kind === 'other' || patch.kind !== 'other')) task.kind = patch.kind;
    // Raw text is kept up to twice the sendable size so redaction sees whole secrets.
    const keep = (value, max) => (typeof value === 'string' ? value.slice(0, max * 2) : undefined);
    const metaKey = value => (typeof value === 'string' && value.length > 0 && value.length <= 64 ? value : null);
    for (const [field, max] of [['title', BACKGROUND_LIMITS.title], ['agentLabel', BACKGROUND_LIMITS.agentLabel],
      ['model', BACKGROUND_LIMITS.model], ['latestActivity', BACKGROUND_LIMITS.latestActivity], ['detail', BACKGROUND_LIMITS.detail]]) {
      if (field === 'latestActivity' && operation && previousOperations.length && compareOperations(operation, previousOperations.at(-1)) < 0) continue;
      const value = keep(patch[field], max);
      if (value !== undefined && value.length > 0) task[field] = value;
    }
    if (patch.titleKey !== undefined) task.titleKey = metaKey(patch.titleKey);
    else if (typeof patch.title === 'string' && patch.title.length > 0) task.titleKey = null;
    if (!(operation && previousOperations.length && compareOperations(operation, previousOperations.at(-1)) < 0)) {
      if (patch.latestActivityKey !== undefined) task.latestActivityKey = metaKey(patch.latestActivityKey);
      else if (typeof patch.latestActivity === 'string' && patch.latestActivity.length > 0) task.latestActivityKey = null;
    }
    if (typeof patch.result === 'string' && patch.result.length > 0) {
      const max = BACKGROUND_LIMITS.result * 2;
      task.resultClipped = patch.resultTruncated === true || patch.result.length > max;
      task.result = task.resultClipped ? patch.result.slice(patch.result.length - max) : patch.result;
    }
    if (patch.resultKey !== undefined) task.resultKey = metaKey(patch.resultKey);
    else if (typeof patch.result === 'string' && patch.result.length > 0) task.resultKey = null;
    if (operation) {
      if (patch.operationCountOnly === true && !task.operationCountOnly) {
        task.activityCount = previousOperations.length;
        task.operationCountOnly = true;
      }
      task.activityCount = (task.activityCount ?? 0) + 1;
      task.operations = [...previousOperations, safeOperation].sort(compareOperations).slice(-BACKGROUND_LIMITS.operations);
    } else if (patch.activity === true && !task.operationCountOnly) task.activityCount = (task.activityCount ?? 0) + 1;
    if (Number.isSafeInteger(patch.exitCode)) task.exitCode = patch.exitCode;
    if (Number.isSafeInteger(patch.durationMs) && patch.durationMs >= 0) { task.durationMs = patch.durationMs; task.nativeDuration = true; }
    let ended = false;
    if (ITEM_STATUSES.has(patch.status) && patch.status !== task.status) {
      const wasTerminal = TERMINAL.has(task.status), toTerminal = TERMINAL.has(patch.status);
      if (!wasTerminal && toTerminal) {
        task.status = patch.status;
        task.endedAt = Math.max(at, task.startedAt);
        // First seen already finished: no observed start, so the duration is unknown, never 0.
        if (first) task.firstTerminal = true;
        if (!task.nativeDuration && !task.firstTerminal) task.durationMs = Math.max(0, task.endedAt - task.startedAt);
        ended = true;
      } else if (wasTerminal && toTerminal) {
        // The first native end wins: a helper closed after it completed stays completed.
      } else if (!wasTerminal) {
        task.status = patch.status;
      } else if (patch.reopen === true && patch.status === 'running') {
        task.status = 'running';
        task.endedAt = null;
        if (!task.nativeDuration) task.durationMs = null;
      }
    }
    if (first) {
      this.#tasks.set(id, task);
      this.#pruneTasks();
    } else if (!operation) {
      const { operations: _history, ...summary } = task;
      if (JSON.stringify(summary) === before) return none;
    }
    task.updatedAt = Math.max(at, task.updatedAt);
    this.#touch(operation ? Math.max(at, this.updatedAt ?? at) : at);
    return { changed: true, ended };
  }

  #pruneTasks() {
    while (this.#tasks.size > MAX_TRACKED_TASKS) {
      let victim = null;
      for (const task of this.#tasks.values()) {
        const rank = candidate => (candidate.status === 'running' ? 1 : 0);
        if (!victim || rank(task) < rank(victim) || (rank(task) === rank(victim) && task.updatedAt < victim.updatedAt)) victim = task;
      }
      this.#tasks.delete(victim.id);
      this.#backgroundSources.delete(victim.id);
    }
  }

  /** Bind only a proven origin, never the current turn when an old task reports an update. */
  bindBackgroundSource(nativeId, sourceEventId, turnKey = null) {
    const id = safeItemId(nativeId);
    if (!this.#activityAttributions || !validSourceEventId(sourceEventId) || !this.#tasks.has(id)
      || this.#backgroundSources.has(id)) return false;
    this.#backgroundSources.set(id, { sourceEventId, turnKey });
    this.#metadataChanged();
    return true;
  }

  backgroundSource(nativeId) { return this.#backgroundSources.get(safeItemId(nativeId))?.sourceEventId ?? null; }

  // Only direct spawns carry their native origin. Titles may be copied from raw
  // prompts, so the usage ledger keeps only redacted display labels and a count.
  turnSubagents(turnKey) {
    let count = 0;
    const labels = [];
    for (const [id, source] of this.#backgroundSources) {
      const task = this.#tasks.get(id);
      if (source.turnKey !== turnKey || task?.kind !== 'subagent') continue;
      count++;
      if (labels.length < 20 && task.agentLabel && task.agentLabel !== id) {
        const label = clean(this.redact(task.agentLabel), 80, { line: true });
        if (label) labels.push(label);
      }
    }
    return count ? { subagent_count: count, ...(labels.length ? { subagent_labels: labels } : {}) } : {};
  }

  /** What is known about one task (adapters matching native notices), or null. */
  taskInfo(nativeId, { includeCommandResult = false, includeHelperResult = false } = {}) {
    const task = this.#tasks.get(safeItemId(nativeId) ?? '');
    if (!task) return null;
    const info = { id: task.id, kind: task.kind, status: task.status, title: task.title };
    if (!TERMINAL.has(task.status)) return info;
    const commandResult = includeCommandResult && task.kind === 'command';
    const helperResult = includeHelperResult && task.kind === 'subagent';
    if (!commandResult && !helperResult) return info;
    const { title, result, resultTruncated } = this.#taskText(task, { detail: 0, result: helperResult ? 2_048 : 512 });
    return { ...info, title, result, resultTruncated, ...(commandResult ? { exitCode: task.exitCode } : {}) };
  }

  /** A lost native process can no longer confirm that its pending tasks are running. */
  markBackgroundUnconfirmed(at = this.#now()) {
    let changed = false;
    for (const task of this.#tasks.values()) {
      if (task.status !== 'running') continue;
      task.status = 'unknown';
      task.updatedAt = Math.max(at, task.updatedAt);
      changed = true;
    }
    if (changed) this.#touch(Math.max(at, this.updatedAt ?? at));
    return changed;
  }

  /** The id of the most recently updated task `match({ id, kind, status, title })` selects, or null. */
  findTask(match) {
    let best = null;
    for (const task of this.#tasks.values()) {
      if (match({ id: task.id, kind: task.kind, status: task.status, title: task.title }) && (!best || task.updatedAt >= best.updatedAt)) best = task;
    }
    return best?.id ?? null;
  }

  /** Contract §3: at most 50, every running one first, then the most recently updated; oldest started first. */
  #selectedTasks() {
    const byUpdate = (left, right) => right.updatedAt - left.updatedAt;
    const all = [...this.#tasks.values()];
    const running = all.filter(task => task.status === 'running').sort(byUpdate);
    const rest = all.filter(task => task.status !== 'running').sort(byUpdate);
    return [...running, ...rest].slice(0, BACKGROUND_LIMITS.tasks)
      .sort((left, right) => left.startedAt - right.startedAt || (left.id < right.id ? -1 : left.id > right.id ? 1 : 0));
  }

  /** Redacted, contract-bounded text of one task (shared by the snapshot and the persisted form). */
  #taskText(task, budget) {
    const line = (value, max) => (value ? clean(this.redact(value), max, { line: true }) : null);
    const out = { title: line(task.title, BACKGROUND_LIMITS.title), agentLabel: line(task.agentLabel, BACKGROUND_LIMITS.agentLabel),
      model: line(task.model, BACKGROUND_LIMITS.model), latestActivity: line(task.latestActivity, BACKGROUND_LIMITS.latestActivity),
      detail: null, result: null, resultTruncated: false };
    const detailMax = Math.min(BACKGROUND_LIMITS.detail, budget.detail);
    if (task.detail && detailMax > 0) out.detail = clean(this.redact(task.detail), detailMax);
    if (task.result) {
      const redacted = this.redact(task.result);
      const max = Math.min(BACKGROUND_LIMITS.result, budget.result);
      // The end is kept: the latest output / the final answer.
      if (max > 0) out.result = clean(redacted, max, { tail: true });
      out.resultTruncated = task.resultClipped || redacted.length > max;
    }
    return out;
  }

  #taskJson(task, budget) {
    const textOf = this.#taskText(task, budget);
    return {
      id: task.id, kind: task.kind, title: textOf.title,
      ...(this.#displayMetadata && textOf.title && task.titleKey ? { title_key: task.titleKey } : {}),
      ...(textOf.detail ? { detail: textOf.detail } : {}),
      ...(textOf.agentLabel ? { agent_label: textOf.agentLabel } : {}),
      ...(textOf.model ? { model: textOf.model } : {}),
      status: task.status, started_at: iso(task.startedAt), ended_at: iso(task.endedAt), duration_ms: task.durationMs,
      updated_at: iso(task.updatedAt), exit_code: task.kind === 'command' ? task.exitCode : null,
      activity_count: task.activityCount,
      ...(textOf.latestActivity ? { latest_activity: textOf.latestActivity } : {}),
      ...(this.#displayMetadata && textOf.latestActivity && task.latestActivityKey ? { latest_activity_key: task.latestActivityKey } : {}),
      ...(textOf.result ? { result: textOf.result } : {}),
      ...(this.#displayMetadata && textOf.result && task.resultKey ? { result_key: task.resultKey } : {}),
      result_truncated: textOf.resultTruncated,
    };
  }

  #operationPath(value) {
    if (typeof value !== 'string' || this.redact(value) !== value) return null;
    const normalized = normalizeWorkPath(value, this.root);
    return normalized && this.redact(normalized) === normalized ? normalized : null;
  }

  #withTaskOperations(value, byteBudget, bytes, includeDetails = true, includeTargets = true) {
    let available = byteBudget - bytes;
    // Under body pressure, give newer helpers priority. Hub retains earlier accepted records.
    for (const row of (value.background_tasks ?? []).toReversed()) {
      if (row.kind !== 'subagent') continue;
      const operations = this.#tasks.get(row.id)?.operations;
      if (!operations?.length) continue;
      const history = !includeDetails ? operations.map(({ id, tool, at }) => ({ id, tool, at }))
        : includeTargets ? operations : operations.map(({ files, message_id, ...details }) => details);
      let cost = 16; // JSON field name, delimiters and separator, rounded up.
      let start = history.length;
      while (start > 0) {
        const itemBytes = Buffer.byteLength(JSON.stringify(history[start - 1])) + 1;
        if (cost + itemBytes > available) break;
        cost += itemBytes;
        start -= 1;
      }
      if (start === history.length) continue;
      row.operations = history.slice(start);
      available -= cost;
    }
    return value;
  }

  /**
   * One change the harness made to a file. `lines` is { added, removed } or null when the
   * receiver saw no diff. Renames carry `previousPath`.
   */
  file({ path: filePath, change, previousPath = null, lines = null }, at = this.#now()) {
    if (!this.sessionKey || !FILE_CHANGES.has(change)) return null;
    const key = normalizeWorkPath(filePath, this.root);
    if (!key) return null;
    let prior = this.#files.get(key) ?? null;
    let result = null, origin = null;
    if (change === 'renamed') {
      const from = normalizeWorkPath(previousPath, this.root);
      if (from && from !== key) {
        const moved = this.#files.get(from);
        this.#files.delete(from);
        if (moved) {
          // The moved file's history follows it; a file created in this session stays "added".
          prior = moved;
          result = moved.change === 'added' ? 'added' : 'renamed';
          origin = moved.change === 'renamed' ? moved.previousPath : from;
        } else {
          result = 'renamed';
          origin = from;
        }
      }
    }
    if (result === null) {
      result = mergeChange(prior?.change ?? null, change === 'renamed' ? 'modified' : change);
      origin = result === 'renamed' ? prior?.previousPath ?? null : null;
    }
    // Renamed back to where it started (or from an unknown place): just modified.
    if (result === 'renamed' && (!origin || origin === key)) result = 'modified';
    const added = lines ? lines.added : null, removed = lines ? lines.removed : null;
    const entry = {
      change: result,
      previousPath: result === 'renamed' ? origin : null,
      added: prior ? sum(prior.added, added) : added,
      removed: prior ? sum(prior.removed, removed) : removed,
      updatedAt: at,
      ...(this.#fileWorktrees ? { worktree: prior?.worktree ?? null } : {}),
    };
    this.#files.delete(key);
    this.#files.set(key, entry);
    while (this.#files.size > MAX_TRACKED_FILES) {
      this.#files.delete(this.#files.keys().next().value);
      this.#filesTruncated = true;
    }
    this.#touch(at);
    if (this.#fileWorktrees && this.onFile) {
      const sessionKey = this.sessionKey;
      this.onFile({ path: filePath, root: this.root }, worktree => {
        if (!this.#fileWorktrees || this.sessionKey !== sessionKey || this.#files.get(key) !== entry ||
          !validWorktree(worktree) || JSON.stringify(entry.worktree) === JSON.stringify(worktree)) return false;
        entry.worktree = worktree;
        this.#metadataChanged();
        return true;
      });
    }
    return key;
  }

  /** A branch/HEAD change relabels observed files of that same worktree without replaying edits. */
  refreshWorktree(previous, current) {
    if (!this.#fileWorktrees || !previous?.path || current && previous.path !== current.path ||
      !validWorktree(current)) return false;
    let changed = false;
    for (const entry of this.#files.values()) {
      if (entry.worktree?.path !== previous.path || JSON.stringify(entry.worktree) === JSON.stringify(current)) continue;
      entry.worktree = current;
      changed = true;
    }
    if (changed) this.#metadataChanged();
    return changed;
  }

  /** Only roots that were established from observed file events, newest visible files first. */
  knownWorktreePaths() {
    if (!this.#fileWorktrees) return [];
    const seen = new Set();
    const result = [];
    for (const entry of [...this.#files.values()].slice(-WORK_LIMITS.files).reverse()) {
      const root = entry.worktree?.path;
      if (!root || seen.has(root)) continue;
      seen.add(root);
      result.push(root);
    }
    return result;
  }

  /** Previously saved files can be probed only against this session's verified native root. */
  unknownWorktreeCandidates() {
    if (!this.#fileWorktrees || !this.root || !this.sessionKey) return [];
    const sessionKey = this.sessionKey;
    return [...this.#files].slice(-WORK_LIMITS.files).reverse().filter(([key, entry]) =>
      entry.worktree == null && normalizeWorkPath(key, this.root) === key).map(([key, entry]) => ({
      path: key,
      update: worktree => {
        if (!worktree || !validWorktree(worktree) || !this.#fileWorktrees || this.sessionKey !== sessionKey ||
          this.#files.get(key) !== entry || entry.worktree != null) return false;
        entry.worktree = worktree;
        this.#metadataChanged();
        return true;
      },
    }));
  }

  #itemSystemDetail(item) {
    if (!item.systemLabel || !item.systemDetail) return null;
    return clean(this.redact(item.systemDetail), 128, { line: true });
  }

  #itemJson(item, budget) {
    const systemDetail = this.#displayMetadata ? this.#itemSystemDetail(item) : null;
    const value = {
      id: item.id, kind: item.kind,
      title: clean(this.redact(item.title ?? ''), WORK_LIMITS.title, { line: true }),
      ...(this.#displayMetadata && item.systemLabel ? { system_label: item.systemLabel } : {}),
      ...(systemDetail ? { system_detail: systemDetail } : {}),
      status: item.status, started_at: iso(item.startedAt), ended_at: iso(item.endedAt), duration_ms: item.durationMs,
      exit_code: item.kind === 'command' ? item.exitCode : null, paths: item.paths,
      added_lines: item.kind === 'edit' ? item.addedLines : null, removed_lines: item.kind === 'edit' ? item.removedLines : null,
    };
    if (item.kind === 'command' && item.command && budget.command > 0) {
      const command = clean(this.redact(item.command), Math.min(WORK_LIMITS.command, budget.command));
      if (command) value.command = command;
    }
    if (item.kind === 'thought' && this.showThoughts && item.text && budget.thought > 0) {
      // Redact the whole retained text first, then keep the end (the latest reasoning).
      const text = clean(this.redact(item.text), Math.min(WORK_LIMITS.thought, budget.thought), { tail: true });
      if (text) value.text = text;
    }
    return value;
  }

  #build(budget, { includeUnplanned = true } = {}) {
    const files = [...this.#files.entries()].reverse();
    return {
      updated_at: iso(this.updatedAt ?? this.#now()),
      files: files.slice(0, WORK_LIMITS.files).map(([key, entry]) => ({
        path: key, change: entry.change, ...(entry.previousPath ? { previous_path: entry.previousPath } : {}),
        added_lines: entry.added, removed_lines: entry.removed, updated_at: iso(entry.updatedAt),
        ...(this.#fileWorktrees ? { worktree: entry.worktree ?? null } : {}),
      })),
      files_truncated: this.#filesTruncated || files.length > WORK_LIMITS.files,
      plan: this.#plan.map(entry => ({ id: entry.id, text: entry.text, status: entry.status,
        started_at: iso(entry.startedAt), completed_at: iso(entry.completedAt) })),
      plan_updated_at: iso(this.#planUpdatedAt),
      steps: this.#plan.filter(entry => this.#steps.get(entry.id)?.items.length).slice(0, WORK_LIMITS.steps).map(entry => {
        const step = this.#steps.get(entry.id);
        const items = step.items.slice(-budget.items);
        return { plan_entry_id: entry.id, items: items.map(item => this.#itemJson(item, budget)),
          items_truncated: step.truncated || items.length < step.items.length };
      }),
      ...(includeUnplanned && this.#unplanned.items.length > 0 ? {
        unplanned_activity: {
          items: this.#unplanned.items.slice(-budget.items).map(item => this.#itemJson(item, budget)),
          items_truncated: this.#unplanned.truncated || this.#unplanned.items.length > budget.items,
        },
      } : {}),
      // Only for Hubs that declare receiver_background_tasks: older ones reject unknown fields.
      ...(this.#backgroundTasks ? { background_tasks: this.#selectedTasks().map(task => this.#taskJson(task, budget)) } : {}),
    };
  }

  /** The complete snapshot, shrunk (thoughts, commands, then oldest items) to fit the body limit. */
  snapshot() {
    let snapshot;
    for (const budget of BUDGETS) {
      snapshot = this.#build(budget);
      const bytes = Buffer.byteLength(JSON.stringify(snapshot));
      if (bytes <= BODY_BUDGET) return this.#backgroundTaskHistory
        ? this.#withTaskOperations(snapshot, BODY_BUDGET, bytes, this.#backgroundTaskDetails, this.#backgroundTaskTargets) : snapshot;
    }
    if (this.#unplanned.items.length === 0) return snapshot;
    // Preserve the existing groups and mark the extra group as clipped if its items cannot fit.
    const base = this.#build(BUDGETS.at(-1), { includeUnplanned: false });
    const clipped = { ...base, unplanned_activity: { items: [], items_truncated: true } };
    return Buffer.byteLength(JSON.stringify(clipped)) <= BODY_BUDGET ? clipped : base;
  }

  /** Optional sync-envelope metadata restricted to the exact outgoing, possibly clipped snapshot. */
  timelinePayload(snapshot) {
    if (!this.#timelineActivities) return {};
    const budget = Math.max(0, BODY_BUDGET - Buffer.byteLength(JSON.stringify(snapshot)));
    const result = this.#timelinePlanTurnKey && snapshot.plan_updated_at != null
      ? { timeline_plan_turn_key: this.#timelinePlanTurnKey,
        ...(this.#activityAttributions && this.#timelinePlanSourceEventId ? { timeline_plan_source_event_id: this.#timelinePlanSourceEventId } : {}) } : {};
    if (this.#activityAttributions) {
      const sources = (snapshot.background_tasks ?? []).flatMap(task => {
        const source = this.#backgroundSources.get(task.id)?.sourceEventId;
        return source ? [{ task_id: task.id, source_event_id: source }] : [];
      });
      // Metadata fits only when the exact outgoing snapshot has room.
      while (sources.length && Buffer.byteLength(JSON.stringify({ ...result, background_attribution: sources })) + 2 > budget)
        sources.pop();
      if (sources.length) result.background_attribution = sources;
    }
    if (Buffer.byteLength(JSON.stringify(result)) > budget) return {};
    const items = [...snapshot.steps.flatMap(step => step.items), ...(snapshot.unplanned_activity?.items ?? [])]
      .sort((left, right) => String(right.started_at).localeCompare(String(left.started_at)));
    const attribution = [];
    let remaining = budget - Buffer.byteLength(JSON.stringify({ ...result, timeline_attribution: [] }));
    for (const item of items) {
      const original = this.#items.get(item.id), proof = original?.timelineAttribution;
      // Live generation/structured system labels are not executed work, even where the
      // legacy WorkSnapshot represents those transient activities as kind=tool.
      if (!proof || item.kind === 'thought' || original.systemLabel) continue;
      const row = { item_id: item.id, ...(proof.turnKey ? { turn_key: proof.turnKey } : {}),
        ...(proof.skill && item.kind === 'tool' ? { skill: true } : {}),
        ...(this.#activityAttributions && proof.sourceEventId ? { source_event_id: proof.sourceEventId } : {}) };
      if (!row.turn_key && !row.skill) continue;
      const bytes = Buffer.byteLength(JSON.stringify(row)) + (attribution.length ? 1 : 0);
      if (bytes > remaining) continue;
      remaining -= bytes;
      attribution.push(row);
      if (attribution.length >= TIMELINE_ATTRIBUTION_LIMIT) break;
    }
    if (attribution.length) result.timeline_attribution = attribution;
    return result;
  }

  #persistItem(item, budget) {
    const systemDetail = this.#itemSystemDetail(item);
    const value = {
      id: item.id, kind: item.kind, title: clean(this.redact(item.title ?? ''), WORK_LIMITS.title, { line: true }),
      ...(item.systemLabel ? { system_label: item.systemLabel } : {}),
      ...(systemDetail ? { system_detail: systemDetail } : {}),
      status: item.status, started_at: item.startedAt, ended_at: item.endedAt, duration_ms: item.durationMs,
      native_duration: item.nativeDuration, first_terminal: item.firstTerminal, exit_code: item.exitCode,
      paths: item.paths, added_lines: item.addedLines, removed_lines: item.removedLines,
    };
    if (item.command && budget.command > 0) {
      const command = clean(this.redact(item.command), Math.min(WORK_LIMITS.command, budget.command));
      if (command) value.command = command;
    }
    if (item.kind === 'thought' && this.showThoughts && item.text && budget.thought > 0) {
      const text = clean(this.redact(item.text), Math.min(WORK_LIMITS.thought, budget.thought), { tail: true });
      if (text) value.text = text;
    }
    return value;
  }

  #persistTask(task, budget) {
    const textOf = this.#taskText(task, budget);
    return { id: task.id, kind: task.kind, title: textOf.title,
      ...(textOf.title && task.titleKey ? { title_key: task.titleKey } : {}),
      detail: textOf.detail, agent_label: textOf.agentLabel,
      model: textOf.model, status: task.status, started_at: task.startedAt, ended_at: task.endedAt, duration_ms: task.durationMs,
      native_duration: task.nativeDuration, first_terminal: task.firstTerminal, updated_at: task.updatedAt,
      exit_code: task.exitCode, activity_count: task.activityCount, latest_activity: textOf.latestActivity,
      ...(textOf.latestActivity && task.latestActivityKey ? { latest_activity_key: task.latestActivityKey } : {}),
      ...(task.operationCountOnly ? { operation_count_only: true } : {}),
      result: textOf.result,
      ...(textOf.result && task.resultKey ? { result_key: task.resultKey } : {}),
      result_clipped: textOf.resultTruncated };
  }

  #persistable(budget, { steps = true } = {}) {
    const files = [...this.#files.entries()];
    const kept = files.slice(-WORK_LIMITS.files);
    return {
      session_key: this.sessionKey, native_session_id: this.nativeSessionId, revision: this.revision,
      updated_at: this.updatedAt, plan_updated_at: this.#planUpdatedAt, sequence: this.#sequence,
      files_truncated: this.#filesTruncated || kept.length < files.length,
      files: kept.map(([key, entry]) => ({ path: key, change: entry.change, previous_path: entry.previousPath,
        added: entry.added, removed: entry.removed, updated_at: entry.updatedAt,
        ...(this.#fileWorktrees ? { worktree: entry.worktree ?? null } : {}) })),
      plan: this.#plan.map(entry => ({ id: entry.id, text: entry.text, status: entry.status,
        started_at: entry.startedAt, completed_at: entry.completedAt, active_seq: entry.activeSeq })),
      steps: steps ? this.#plan.filter(entry => this.#steps.get(entry.id)?.items.length).map(entry => {
        const step = this.#steps.get(entry.id);
        const items = step.items.slice(-budget.items);
        return { id: entry.id, truncated: step.truncated || items.length < step.items.length,
          items: items.map(item => this.#persistItem(item, budget)) };
      }) : [],
      ...(this.#unplanned.items.length > 0 ? {
        unplanned_activity: {
          items: this.#unplanned.items.slice(-budget.items).map(item => this.#persistItem(item, budget)),
          truncated: this.#unplanned.truncated || this.#unplanned.items.length > budget.items,
        },
      } : {}),
      background_tasks: this.#selectedTasks().map(task => this.#persistTask(task, budget)),
    };
  }

  /**
   * The state WorkStore keeps across restarts: redacted text only, the same contract limits
   * as the snapshot, shrunk the same way, at most PERSIST_BUDGET bytes. Null when there is
   * nothing worth keeping.
   */
  persisted() {
    if (!this.sessionKey || !this.hasContent) return null;
    for (const budget of BUDGETS) {
      const state = this.#persistable(budget);
      const bytes = Buffer.byteLength(JSON.stringify(state));
      if (bytes <= PERSIST_BUDGET) return this.#withTaskOperations(state, PERSIST_BUDGET, bytes);
    }
    const bare = this.#persistable(BUDGETS.at(-1), { steps: false });
    const bytes = Buffer.byteLength(JSON.stringify(bare));
    return bytes <= PERSIST_BUDGET ? this.#withTaskOperations(bare, PERSIST_BUDGET, bytes) : null;
  }

  /**
   * Continue a persisted state of this same session (`ensureSession` first). The revision
   * continues above the persisted one; items still running when the receiver stopped are
   * unknown; thought text is dropped unless show_thoughts is on. Invalid state → false and
   * nothing changes.
   */
  restore(state) {
    if (!this.sessionKey || state?.session_key !== this.sessionKey) return false;
    let parsed;
    try { parsed = parsePersisted(state, { fileWorktrees: this.#fileWorktrees }); } catch { return false; }
    this.#files = new Map(parsed.files);
    this.#filesTruncated = parsed.filesTruncated;
    this.#plan = parsed.plan;
    this.#planUpdatedAt = parsed.planUpdatedAt;
    this.#timelinePlanTurnKey = null;
    this.#timelinePlanSourceEventId = null;
    this.#backgroundSources.clear();
    this.#steps = new Map();
    this.#unplanned = { items: [], truncated: false };
    this.#items = new Map();
    this.#unattributed.clear();
    this.#thought = null;
    const restoreItems = (step, raw) => {
      step.truncated = raw.truncated;
      for (const item of raw.items) {
        item.step = step;
        if (item.status === 'running') item.status = 'unknown';
        if (!this.showThoughts) item.text = '';
        step.items.push(item);
        this.#items.set(item.id, item);
      }
    };
    for (const raw of parsed.steps) {
      const step = { id: raw.id, items: [], truncated: false };
      restoreItems(step, raw);
      this.#steps.set(step.id, step);
    }
    if (this.#unplannedActivity && parsed.unplanned) restoreItems(this.#unplanned, parsed.unplanned);
    else for (const item of parsed.unplanned?.items ?? []) this.#remember(item.id);
    // Background tasks: the native process restarted with the receiver, so a task last seen
    // running is no longer confirmed (unknown) until the harness reports it again.
    this.#tasks = new Map();
    if (this.#backgroundTasks) {
      for (const task of parsed.tasks) {
        if (task.status === 'running') task.status = 'unknown';
        this.#tasks.set(task.id, task);
      }
    }
    this.#sequence = Math.max(parsed.sequence, ...parsed.plan.map(entry => entry.activeSeq ?? 0));
    if (this.hasContent || parsed.unplanned === null) {
      this.revision = Math.max(this.revision, parsed.revision + 1);
      this.updatedAt = parsed.updatedAt ?? this.#now();
    }
    return true;
  }
}

// ----- persisted state -------------------------------------------------------
const invalid = () => { throw Object.assign(new Error('WORK_STATE_INVALID'), { code: 'WORK_STATE_INVALID' }); };
const record = value => (value && typeof value === 'object' && !Array.isArray(value) ? value : invalid());
const list = (value, max) => (Array.isArray(value) && value.length <= max ? value : invalid());
const flag = value => (typeof value === 'boolean' ? value : invalid());
const time = value => (value == null ? null : Number.isFinite(value) && value >= 0 ? value : invalid());
const count = value => (value == null ? null : Number.isSafeInteger(value) && value >= 0 ? value : invalid());
const text = (value, max) => (value == null ? null
  : typeof value === 'string' && value.length <= max && value.isWellFormed() ? value : invalid());
const required = value => (value == null ? invalid() : value);
const pathText = value => (typeof value === 'string' && value.length > 0 && !ANY_CONTROL.test(value)
  ? required(text(value, WORK_LIMITS.path)) : invalid());
const validWorktree = value => value === null || value && typeof value === 'object' && !Array.isArray(value) &&
  typeof value.path === 'string' && value.path.length > 0 && value.path.length <= 2000 && !ANY_CONTROL.test(value.path) &&
  (value.path.startsWith('/') || /^(?:[a-z]:[\\/]|\\\\)/i.test(value.path)) &&
  !value.path.split(/[\\/]/).some(part => part.replace(/[ .]+$/, '').toLowerCase() === '.harness') &&
  (value.branch == null || typeof value.branch === 'string' && value.branch.length <= 255 && !ANY_CONTROL.test(value.branch)) &&
  (value.head == null || typeof value.head === 'string' && /^(?:[0-9a-f]{40}|[0-9a-f]{64})$/i.test(value.head));

/** Strict reading of `WorkLog.persisted()`: anything unexpected makes the whole state invalid. */
function parsePersisted(raw, { fileWorktrees = false } = {}) {
  record(raw);
  if (!Number.isSafeInteger(raw.revision) || raw.revision < 1) invalid();
  const files = list(raw.files, WORK_LIMITS.files).map(file => {
    record(file);
    if (!FILE_CHANGES.has(file.change)) invalid();
    const key = pathText(file.path);
    return [key, { change: file.change,
      previousPath: file.change === 'renamed' ? pathText(file.previous_path) : null,
      added: count(file.added), removed: count(file.removed), updatedAt: required(time(file.updated_at)),
      ...(fileWorktrees && file.worktree !== undefined ? { worktree: validWorktree(file.worktree) ? file.worktree : invalid() } : {}) }];
  });
  const plan = list(raw.plan, WORK_LIMITS.planEntries).map((entry, index) => {
    record(entry);
    if (entry.id !== String(index) || !['pending', 'in_progress', 'completed'].includes(entry.status)) invalid();
    return { id: entry.id, text: required(text(entry.text, WORK_LIMITS.planText)), status: entry.status,
      startedAt: time(entry.started_at), completedAt: time(entry.completed_at), activeSeq: count(entry.active_seq) };
  });
  const planIds = new Set(plan.map(entry => entry.id)), stepIds = new Set(), itemIds = new Set();
  const readGroup = group => {
    record(group);
    const items = list(group.items, WORK_LIMITS.itemsPerStep).map(item => {
      record(item);
      if (typeof item.id !== 'string' || safeItemId(item.id) !== item.id || itemIds.has(item.id)) invalid();
      if (!ITEM_KINDS.has(item.kind) || !ITEM_STATUSES.has(item.status)) invalid();
      if (item.kind !== 'thought' && item.text != null) invalid();
      if (item.exit_code != null && !Number.isSafeInteger(item.exit_code)) invalid();
      itemIds.add(item.id);
      const paths = list(item.paths, WORK_LIMITS.itemPaths).map(pathText);
      return { id: item.id, kind: item.kind, title: text(item.title, WORK_LIMITS.title),
        systemLabel: text(item.system_label, 64), systemDetail: text(item.system_detail, 128), status: item.status,
        startedAt: required(time(item.started_at)), endedAt: time(item.ended_at), durationMs: count(item.duration_ms),
        nativeDuration: flag(item.native_duration), text: text(item.text, WORK_LIMITS.thought) ?? '',
        command: text(item.command, WORK_LIMITS.command), exitCode: item.exit_code ?? null, paths,
        addedLines: count(item.added_lines), removedLines: count(item.removed_lines), step: null,
        firstTerminal: flag(item.first_terminal) };
    });
    return { truncated: flag(group.truncated), items };
  };
  const steps = list(raw.steps, WORK_LIMITS.planEntries).map(step => {
    record(step);
    if (!planIds.has(step.id) || stepIds.has(step.id)) invalid();
    stepIds.add(step.id);
    return { id: step.id, ...readGroup(step) };
  });
  const unplanned = raw.unplanned_activity === undefined ? null : readGroup(raw.unplanned_activity);
  const taskIds = new Set();
  // Absent in states written before background tasks existed.
  const tasks = (raw.background_tasks === undefined ? [] : list(raw.background_tasks, BACKGROUND_LIMITS.tasks)).map(task => {
    record(task);
    if (typeof task.id !== 'string' || safeItemId(task.id) !== task.id || taskIds.has(task.id)) invalid();
    if (!TASK_KINDS.has(task.kind) || !ITEM_STATUSES.has(task.status)) invalid();
    if (task.exit_code != null && !Number.isSafeInteger(task.exit_code)) invalid();
    taskIds.add(task.id);
    const startedAt = required(time(task.started_at)), endedAt = time(task.ended_at);
    if (endedAt != null && endedAt < startedAt) invalid();
    const operationIds = new Set();
    const operations = (task.kind !== 'subagent' || task.operations == null ? [] : list(task.operations, BACKGROUND_LIMITS.operations)).map(raw => {
      record(raw);
      const operation = backgroundOperation(raw.id, raw.tool, raw.at, raw);
      if (!operation || operation.id !== raw.id || operation.at !== raw.at || operationIds.has(operation.id)) invalid();
      operationIds.add(operation.id);
      return operation;
    }).sort(compareOperations);
    return { id: task.id, kind: task.kind, title: text(task.title, BACKGROUND_LIMITS.title),
      titleKey: text(task.title_key, 64),
      detail: text(task.detail, BACKGROUND_LIMITS.detail), agentLabel: text(task.agent_label, BACKGROUND_LIMITS.agentLabel),
      model: text(task.model, BACKGROUND_LIMITS.model), status: task.status, startedAt, endedAt,
      durationMs: count(task.duration_ms), nativeDuration: flag(task.native_duration), firstTerminal: flag(task.first_terminal),
      updatedAt: required(time(task.updated_at)), exitCode: task.exit_code ?? null, activityCount: count(task.activity_count),
      latestActivity: text(task.latest_activity, BACKGROUND_LIMITS.latestActivity),
      latestActivityKey: text(task.latest_activity_key, 64),
      ...(operations.length ? { operations } : {}),
      ...(task.operation_count_only === true ? { operationCountOnly: true } : {}),
      result: text(task.result, BACKGROUND_LIMITS.result), resultKey: text(task.result_key, 64),
      resultClipped: flag(task.result_clipped) };
  });
  return { files, filesTruncated: flag(raw.files_truncated), plan, planUpdatedAt: time(raw.plan_updated_at),
    steps, unplanned, tasks, sequence: count(raw.sequence) ?? 0, revision: raw.revision, updatedAt: time(raw.updated_at) };
}

const STATE_FILE = /^[0-9a-f]{32}\.json$/;
const SAFE_FS_CODES = new Set(['ENOENT', 'EACCES', 'EPERM', 'ENOSPC', 'EROFS', 'EISDIR', 'EBUSY', 'EMFILE', 'EIO']);
const fsCode = error => (SAFE_FS_CODES.has(error?.code) ? error.code : 'UNKNOWN');

/**
 * Keeps each route's WorkLog in `<dir>/<sha256(route)[0..32]>.json` (dir is
 * `<receiver stateDir>/work`), written atomically (temp + rename, owner-only mode where the
 * platform has one), at most once per `delayMs` per route and at once on turn end / reset /
 * stripped thoughts / `flush()`. File operations run one at a time in call order, so a
 * removal can never be overtaken by an older write. Logs carry codes only.
 */
export class WorkStore {
  #routes = new Map();
  #pending = new Map();
  #chain = Promise.resolve();
  #cleared = false;

  constructor({ dir, log = null, delayMs = 1000, timers = globalThis } = {}) {
    this.dir = dir;
    this.log = log;
    this.delayMs = delayMs;
    this.timers = timers;
  }

  #file(key) {
    return path.join(this.dir, `${createHash('sha256').update(String(key)).digest('hex').slice(0, 32)}.json`);
  }

  #enqueue(operation) {
    const run = this.#chain.then(operation);
    this.#chain = run.catch(() => {});
    return run;
  }

  #discard(file, code) {
    this.log?.warn?.('work-state-discarded', { code });
    return unlink(file).catch(() => {});
  }

  /**
   * Read every persisted route once at startup. Unreadable, oversized or malformed files
   * are deleted. The states wait for `adopt()` of their route.
   */
  load() {
    return this.#enqueue(async () => {
      let names;
      try { names = await readdir(this.dir); }
      catch (error) { if (error?.code !== 'ENOENT') this.log?.warn?.('work-state-unreadable', { code: fsCode(error) }); return; }
      for (const name of names) {
        const file = path.join(this.dir, name);
        if (name.endsWith('.tmp')) { await unlink(file).catch(() => {}); continue; }
        if (!STATE_FILE.test(name)) continue;
        try {
          if ((await stat(file)).size > MAX_STATE_BYTES) { await this.#discard(file, 'WORK_STATE_TOO_LARGE'); continue; }
          const raw = JSON.parse(await readFile(file, 'utf8'));
          if (raw?.version !== PERSIST_VERSION || typeof raw.route !== 'string' || this.#file(raw.route) !== file
            || !raw.work || typeof raw.work !== 'object' || typeof raw.work.session_key !== 'string') {
            await this.#discard(file, 'WORK_STATE_UNSUPPORTED');
            continue;
          }
          this.#pending.set(raw.route, raw.work);
        } catch (error) {
          await this.#discard(file, error instanceof SyntaxError ? 'WORK_STATE_CORRUPT' : fsCode(error));
        }
      }
    });
  }

  /** Routes still waiting for `adopt()` (tests and pruning). */
  get pendingRoutes() { return [...this.#pending.keys()]; }

  /**
   * Attach `work` (already on its current session via `ensureSession`) to route `key`. If
   * that route's persisted state is the same native session, it is restored and true is
   * returned; any other persisted state for the route is deleted.
   */
  adopt(key, work) {
    const previous = this.#routes.get(key);
    if (previous && previous.work !== work) this.#detach(key);
    let route = this.#routes.get(key);
    if (!route) {
      route = { key, work, timer: null, dirty: false };
      this.#routes.set(key, route);
      work.onChange = ({ urgent = false } = {}) => this.#schedule(route, urgent);
    }
    const saved = this.#pending.get(key);
    this.#pending.delete(key);
    if (!saved) {
      if (work.persisted()) this.#schedule(route, false);
      return false;
    }
    const same = typeof work.nativeSessionId === 'string' && saved.native_session_id === work.nativeSessionId
      && saved.session_key === work.sessionKey;
    if (same && work.restore(saved)) {
      // Rewrite at once: the revision may have moved on or unsupported data may need removal.
      this.#schedule(route, true);
      // When unplanned activity was the only persisted data and the Hub no
      // longer supports it, keep holding this resumed route for fresh work.
      return saved.unplanned_activity === undefined || work.hasContent;
    }
    if (same) this.log?.warn?.('work-state-discarded', { code: 'WORK_STATE_INVALID' });
    const file = this.#file(key);
    void this.#enqueue(() => unlink(file).catch(() => {}));
    if (work.persisted()) this.#schedule(route, true);
    return false;
  }

  #detach(key) {
    const route = this.#routes.get(key);
    if (!route) return null;
    if (route.timer) this.timers.clearTimeout(route.timer);
    route.timer = null;
    if (route.work.onChange) route.work.onChange = null;
    this.#routes.delete(key);
    return route;
  }

  #schedule(route, urgent) {
    if (this.#routes.get(route.key) !== route) return;
    route.dirty = true;
    if (route.timer && !urgent) return;
    if (route.timer) this.timers.clearTimeout(route.timer);
    route.timer = this.timers.setTimeout(() => {
      route.timer = null;
      void this.#write(route);
    }, urgent ? 0 : this.delayMs);
    route.timer?.unref?.();
  }

  #write(route) {
    return this.#enqueue(async () => {
      if (this.#routes.get(route.key) !== route || !route.dirty) return;
      route.dirty = false;
      const file = this.#file(route.key);
      try {
        const state = route.work.persisted();
        if (!state) { await unlink(file).catch(error => { if (error?.code !== 'ENOENT') throw error; }); return; }
        const payload = JSON.stringify({ version: PERSIST_VERSION, route: route.key, saved_at: new Date().toISOString(), work: state });
        await mkdir(this.dir, { recursive: true, mode: 0o700 });
        const temporary = `${file}.tmp`;
        await writeFile(temporary, payload, { mode: 0o600 });
        await rename(temporary, file);
        this.#cleared = false;
      } catch (error) {
        this.log?.warn?.('work-state-write-failed', { code: fsCode(error) });
      }
    });
  }

  /**
   * Conversation branches: the route leaves this branch's native session but may resume it
   * later. Its state is written now and kept (memory and disk) for a later `adopt()` of the
   * same key, which restores it only when the same native session comes back.
   */
  park(key) {
    const route = this.#routes.get(key);
    if (!route) return this.#chain;
    const state = route.work.persisted();
    this.#detach(key);
    const file = this.#file(key);
    if (!state) {
      this.#pending.delete(key);
      return this.#enqueue(() => unlink(file).catch(() => {}));
    }
    this.#pending.set(key, state);
    return this.#enqueue(async () => {
      try {
        const payload = JSON.stringify({ version: PERSIST_VERSION, route: key, saved_at: new Date().toISOString(), work: state });
        await mkdir(this.dir, { recursive: true, mode: 0o700 });
        const temporary = `${file}.tmp`;
        await writeFile(temporary, payload, { mode: 0o600 });
        await rename(temporary, file);
        this.#cleared = false;
      } catch (error) {
        this.log?.warn?.('work-state-write-failed', { code: fsCode(error) });
      }
    });
  }

  /** Remove every followed or persisted key `match` selects (a route and all its branches). */
  removeWhere(match) {
    const keys = new Set([...this.#routes.keys(), ...this.#pending.keys()].filter(match));
    return Promise.all([...keys].map(key => this.remove(key)));
  }

  /** The route is gone or its native session will not be resumed: forget it and delete its file. */
  remove(key) {
    this.#detach(key);
    this.#pending.delete(key);
    const file = this.#file(key);
    return this.#enqueue(() => unlink(file).catch(() => {}));
  }

  /** Delete persisted routes that are no longer bound (after the first discovery). */
  prune(keep) {
    const wanted = typeof keep === 'function' ? keep : (set => key => set.has(key))(new Set(keep));
    return Promise.all(this.pendingRoutes.filter(key => !wanted(key)).map(key => this.remove(key)));
  }

  /** Write every pending change now and wait for the disk (turn end callers, tests, shutdown). */
  async flush() {
    const writes = [];
    for (const route of this.#routes.values()) {
      if (route.timer) { this.timers.clearTimeout(route.timer); route.timer = null; }
      if (route.dirty) writes.push(this.#write(route));
    }
    await Promise.all(writes);
    await this.#chain;
  }

  /** Shutdown: flush, then stop following the logs (files stay for the next start). */
  async close() {
    await this.flush();
    for (const key of [...this.#routes.keys()]) this.#detach(key);
  }

  /** receiver_work is off: nothing collected any more may be shown later, so delete everything. */
  clear() {
    if (this.#cleared && this.#routes.size === 0 && this.#pending.size === 0) return this.#chain;
    this.#cleared = true;
    for (const key of [...this.#routes.keys()]) this.#detach(key);
    this.#pending.clear();
    return this.#enqueue(() => rm(this.dir, { recursive: true, force: true }).catch(error => {
      this.log?.warn?.('work-state-clear-failed', { code: fsCode(error) });
    }));
  }
}

const SYNC_PATH = projectId => `/api/v1/projects/${projectId}/receiver-work/sync`;
const SAFE_CODES = new Set(['PARTICIPATION_STALE', 'VALIDATION_FAILED', 'PAYLOAD_TOO_LARGE', 'NETWORK', 'HTTP_ERROR',
  'FORBIDDEN', 'NOT_FOUND', 'UNAUTHENTICATED', 'TOKEN_REVOKED', 'REQUEST_CANCELLED']);

/**
 * Per-route sync of WorkLog snapshots: at most once per `intervalMs`, immediately on plan
 * change / turn end, and after a failure only the latest snapshot is retried. Nothing is
 * sent while the Hub does not declare `receiver_work`.
 */
export class WorkSync {
  #routes = new Map();

  constructor({ hub, instanceId, log = null, onAuthFailed = null, intervalMs = 1000,
    retryMs = [2000, 5000, 15000, 30000], now = () => performance.now(), timers = globalThis } = {}) {
    this.hub = hub;
    this.instanceId = instanceId;
    this.log = log;
    this.onAuthFailed = onAuthFailed;
    this.intervalMs = intervalMs;
    this.retryMs = retryMs;
    this.now = now;
    this.timers = timers;
    this.enabled = false;
  }

  configure(enabled) {
    this.enabled = enabled === true;
    if (!this.enabled) for (const state of this.#routes.values()) this.#cancel(state);
  }

  /**
   * Register (or refresh) a route. `identity()` returns { projectId, membershipId,
   * generation, branchId? } while the session may sync, otherwise null. Only
   * negotiated non-base sessions supply branchId.
   */
  track(key, work, identity) {
    let state = this.#routes.get(key);
    if (!state) {
      state = { key, work, identity, timer: null, urgentTimer: false, inflight: null, again: false,
        nextAt: 0, failures: 0, sent: null, rejected: null, held: null };
      this.#routes.set(key, state);
    } else { state.work = work; state.identity = identity; }
    return state;
  }

  /** Send nothing for the route's current log until it changes (see #dirty). */
  hold(key) {
    const state = this.#routes.get(key);
    if (state?.work.sessionKey) state.held = { key: state.work.sessionKey, revision: state.work.revision };
  }

  forget(key) {
    const state = this.#routes.get(key);
    if (!state) return;
    this.#cancel(state);
    this.#routes.delete(key);
  }

  #cancel(state) {
    if (state.timer) this.timers.clearTimeout(state.timer);
    state.timer = null;
    state.urgentTimer = false;
  }

  #dirty(state) {
    const { work } = state;
    if (!work.sessionKey) return false;
    // A resumed native session whose log could not be restored: the Hub's "last" snapshot of
    // that branch must not be replaced by an empty one before real activity (branches §8).
    if (state.held) {
      if (state.held.key === work.sessionKey && work.revision <= state.held.revision) return false;
      state.held = null;
    }
    if (state.rejected?.key === work.sessionKey && state.rejected.revision === work.revision) return false;
    return state.sent?.key !== work.sessionKey || state.sent.revision < work.revision;
  }

  /** The route's log changed; `urgent` for plan changes and turn ends. */
  changed(key, { urgent = false } = {}) {
    const state = this.#routes.get(key);
    if (state) this.#schedule(state, urgent);
  }

  #schedule(state, urgent) {
    if (!this.enabled || !this.#dirty(state)) return;
    if (state.inflight) { state.again = true; return; }
    const immediate = urgent && state.failures === 0;
    if (state.timer && (state.urgentTimer || !immediate)) return;
    this.#cancel(state);
    const wait = immediate ? 0 : Math.max(0, state.nextAt - this.now());
    state.urgentTimer = immediate;
    state.timer = this.timers.setTimeout(() => {
      state.timer = null;
      state.urgentTimer = false;
      void this.#flush(state);
    }, wait);
    state.timer?.unref?.();
  }

  /** Called from the receiver's control loop: picks up routes whose identity became ready. */
  poll() {
    for (const state of this.#routes.values()) if (!state.timer && !state.inflight) this.#schedule(state, false);
  }

  /** Resolves when no send is in flight (tests and shutdown). */
  async settle() {
    for (;;) {
      const pending = [...this.#routes.values()].map(state => state.inflight).filter(Boolean);
      if (pending.length === 0) return;
      await Promise.allSettled(pending);
    }
  }

  async #flush(state) {
    if (!this.enabled || this.#routes.get(state.key) !== state || state.inflight || !this.#dirty(state)) return;
    const identity = state.identity();
    if (!identity) return;
    const { work } = state;
    const sessionKey = work.sessionKey, revision = work.revision;
    const snapshot = work.snapshot();
    const body = { membership_id: identity.membershipId, receiver_instance_id: this.instanceId,
      generation: identity.generation, ...(identity.branchId ? { branch_id: identity.branchId } : {}),
      session_key: sessionKey, revision, snapshot, ...work.timelinePayload(snapshot) };
    state.nextAt = this.now() + this.intervalMs;
    const run = (async () => {
      try {
        const result = await this.hub.post(SYNC_PATH(identity.projectId), body, { retries: 0 });
        state.failures = 0;
        state.sent = { key: sessionKey, revision };
        // An older or equal revision is ignored; a stored newer one means this key's
        // counter is behind (a response lost earlier), so continue above it.
        if (result?.accepted === false && Number.isSafeInteger(result.revision) && result.revision > revision
          && work.sessionKey === sessionKey) {
          work.advanceRevision(result.revision);
        }
      } catch (error) {
        if (error?.status === 401) this.onAuthFailed?.(error);
        if ([413, 422].includes(error?.status)) {
          // The same snapshot would be rejected again: wait for the next change.
          state.rejected = { key: sessionKey, revision };
        } else {
          state.failures += 1;
          state.nextAt = this.now() + this.retryMs[Math.min(state.failures - 1, this.retryMs.length - 1)];
        }
        this.log?.warn?.('work-sync-failed', { code: SAFE_CODES.has(error?.code) ? error.code : 'UNKNOWN', status: error?.status ?? 0 });
      }
    })();
    state.inflight = run;
    try { await run; }
    finally {
      state.inflight = null;
      state.again = false;
      if (this.#routes.get(state.key) === state) this.#schedule(state, false);
    }
  }
}
