// Durable connector state: inbox cursor, event state machine and session bindings.
//
// The file is the only source of truth across restarts. Every mutation is written
// atomically (temp file + rename) before the caller acts on it, so a crash can
// lose at most the in-flight step, never the acknowledgement that an event was
// received.
import { mkdir, readFile, rename, writeFile } from 'node:fs/promises';
import path from 'node:path';

const STATE_VERSION = 1;
export const EVENT_STATES = new Set(['queued', 'in_flight', 'waiting_user', 'completed', 'failed', 'unknown', 'skipped', 'superseded']);
const TERMINAL = new Set(['completed', 'failed', 'unknown', 'skipped', 'superseded']);
// Other Hub instances whose progress is kept, newest first. Each test Hub started with a
// temporary data directory is a new instance, so the list has to stay bounded.
const PARKED_LIMIT = 8;

function emptyState() {
  return { version: STATE_VERSION, installationId: null, hubInstanceId: null, bindings: {}, cursors: {}, events: {}, queue: [], parked: {}, reboundProjects: {} };
}

export class Store {
  #dir;
  #file;
  #state;
  #tail = Promise.resolve();

  constructor(dir, state) {
    this.#dir = dir;
    this.#file = path.join(dir, 'state.json');
    this.#state = state;
  }

  static async open(dir) {
    await mkdir(dir, { recursive: true });
    const file = path.join(dir, 'state.json');
    let raw = null;
    try {
      raw = JSON.parse(await readFile(file, 'utf8'));
    } catch (error) {
      if (error.code !== 'ENOENT') throw error;
    }
    const state = raw === null ? emptyState() : raw;
    if (state.version !== STATE_VERSION || typeof state.bindings !== 'object' || typeof state.cursors !== 'object' ||
        typeof state.events !== 'object' || !Array.isArray(state.queue)) {
      const error = new Error(`Unsupported connector state in ${file}.`);
      error.code = 'STATE_UNSUPPORTED';
      throw error;
    }
    // Files written before parking existed have no `parked` map.
    if (state.parked === undefined) state.parked = {};
    if (typeof state.parked !== 'object' || state.parked === null) {
      const error = new Error(`Unsupported connector state in ${file}.`);
      error.code = 'STATE_UNSUPPORTED';
      throw error;
    }
    if (state.reboundProjects === undefined || typeof state.reboundProjects !== 'object' || state.reboundProjects === null) {
      state.reboundProjects = {};
    }
    return new Store(dir, state);
  }

  get file() {
    return this.#file;
  }

  get dir() {
    return this.#dir;
  }

  async #locked(fn) {
    const run = this.#tail.then(fn, fn);
    this.#tail = run.catch(() => {});
    return run;
  }

  async #persist(state = this.#state, commit = null) {
    const payload = `${JSON.stringify(state, null, 2)}\n`;
    const temporary = `${this.#file}.tmp`;
    try {
      await writeFile(temporary, payload, { mode: 0o600 });
      await rename(temporary, this.#file);
      commit?.();
    } catch (error) {
      // No later mutation can run before this lock is released. Discard the
      // rejected in-memory view and restore the last durable file so a
      // following successful commit cannot capture pre-failure residue.
      try {
        this.#state = JSON.parse(await readFile(this.#file, 'utf8'));
      } catch (readError) {
        if (readError.code === 'ENOENT') this.#state = emptyState();
      }
      throw error;
    }
  }

  // ----- instance identity ----------------------------------------------
  get installationId() {
    return this.#state.installationId;
  }

  get hubInstanceId() {
    return this.#state.hubInstanceId;
  }

  async ensureInstallationId(generate) {
    return this.#locked(async () => {
    if (this.#state.installationId) return this.#state.installationId;
    this.#state.installationId = generate();
    await this.#persist();
    return this.#state.installationId;

    });
  }

  /**
   * Switch to another Hub instance. Progress against the previous instance is parked under
   * its id instead of dropped: a test Hub briefly answering on the same address must not
   * make the receiver forget what it already handled, or every directed message would be
   * replayed once the real Hub is back. Turns that were running cannot be resumed against
   * another instance, so they are closed as `unknown` (contract acp §3, §8.3); events that
   * never reached the model stay queued for when their instance returns. Bindings are not
   * kept: discovery rebuilds them. Returns true when parked progress was restored. State
   * that never recorded an instance (first start) is adopted as it is.
   */
  async switchHubInstance(value) {
    return this.#locked(async () => {
    const previous = this.#state.hubInstanceId;
    if (previous === value) return false;
    if (!previous) {
      this.#state.hubInstanceId = value;
      await this.#persist();
      return false;
    }
    const now = new Date().toISOString();
    for (const item of this.#state.queue) {
      if (item.state !== 'in_flight' && item.state !== 'waiting_user') continue;
      item.state = 'unknown';
      item.reason = 'hub_instance_changed';
      item.payload = null;
      item.updatedAt = now;
      const known = this.#state.events[item.eventId];
      if (known) Object.assign(known, { state: 'unknown', reason: 'hub_instance_changed', updatedAt: now });
    }
    this.#state.parked[previous] = { cursors: this.#state.cursors, events: this.#state.events, queue: this.#state.queue, interactionSessions: this.#state.interactionSessions ?? {}, parkedAt: now };
    const restored = this.#state.parked[value];
    delete this.#state.parked[value];
    this.#state.parked = Object.fromEntries(Object.entries(this.#state.parked)
      .sort(([, left], [, right]) => right.parkedAt.localeCompare(left.parkedAt))
      .slice(0, PARKED_LIMIT));
    this.#state.hubInstanceId = value;
    this.#state.bindings = {};
    this.#state.reboundProjects = {};
    this.#state.cursors = restored?.cursors ?? {};
    this.#state.events = restored?.events ?? {};
    this.#state.queue = restored?.queue ?? [];
    this.#state.interactionSessions = restored?.interactionSessions ?? {};
    await this.#persist();
    return restored !== undefined;

    });
  }

  // ----- bindings -------------------------------------------------------
  binding(projectId) {
    return this.#state.bindings[projectId] ?? null;
  }

  wasRebound(projectId) {
    return Boolean(this.#state.reboundProjects?.[projectId]);
  }

  async setBinding(projectId, binding) {
    return this.#locked(async () => {
    const previous = this.#state.bindings[projectId];
    if (binding.sessionId && previous?.taskHistorySessionId === binding.sessionId && binding.taskHistorySessionId === undefined) {
      binding = { ...binding, taskHistorySessionId: previous.taskHistorySessionId };
    }
    // Conversation branches: the route's branch → native session map is private state that
    // many call sites never mention. A whole-binding write of the same route keeps it (and
    // the branch of the current session); a different membership/connector starts empty.
    const sameRoute = previous && previous.membershipId === binding.membershipId && previous.connectorId === binding.connectorId;
    if (sameRoute && binding.branchSessions === undefined && previous.branchSessions) {
      binding = { ...binding, branchSessions: previous.branchSessions };
    }
    if (sameRoute && binding.sessionBranchId === undefined && previous.sessionBranchId !== undefined) {
      binding = { ...binding, sessionBranchId: previous.sessionBranchId };
    }
    this.#state.bindings[projectId] = binding;
    if (binding.sessionId) delete this.#state.reboundProjects?.[projectId];
    await this.#persist();

    });
  }

  /** The route's branch → native session map; empty for another membership/connector. */
  branchSessions(projectId, { membershipId, connectorId } = {}) {
    const binding = this.#state.bindings[projectId];
    if (!binding?.branchSessions || binding.membershipId !== membershipId || binding.connectorId !== connectorId) return {};
    return structuredClone(binding.branchSessions);
  }

  async clearBinding(projectId, { markRebound = false } = {}) {
    return this.#locked(async () => {
    const hadBinding = this.#state.bindings[projectId] !== undefined;
    if (!hadBinding && (!markRebound || this.#state.reboundProjects?.[projectId])) return false;
    delete this.#state.bindings[projectId];
    if (markRebound) {
      this.#state.reboundProjects ??= {};
      this.#state.reboundProjects[projectId] = true;
    }
    await this.#persist();
    return hadBinding;

    });
  }

  // ----- cursor ---------------------------------------------------------
  cursor(projectId) {
    return this.#state.cursors[projectId] ?? 0;
  }

  /** Advance the pull cursor only past events that already reached a terminal state. */
  async advanceCursor(projectId, seq) {
    return this.#locked(async () => {
    const current = this.cursor(projectId);
    if (seq <= current) return false;
    const pending = this.#state.queue
      .filter(item => item.projectId === projectId && item.seq <= seq && !TERMINAL.has(item.state))
      .map(item => item.seq);
    const next = pending.length === 0 ? seq : Math.min(seq, Math.min(...pending) - 1);
    if (next <= current) return false;
    this.#state.cursors[projectId] = next;
    await this.#persist();
    return true;

    });
  }

  // ----- events ---------------------------------------------------------
  event(eventId) {
    return this.#state.events[eventId] ?? null;
  }

  /**
   * Persist an event before acting on it. Returns false when the event id was seen
   * before, which is how replayed inbox pages are deduplicated.
   */
  async ingest(record) {
    const accepted = await this.ingestBatch([record]);
    return accepted.length === 1;
  }

  /**
   * Persist several already-fetched events in one atomic rewrite. Existing
   * eventIds are skipped, the queue order is the input order, and a failed
   * commit rolls the in-memory additions back so callers never see a partial
   * batch or advance a cursor past it.
   */
  async ingestBatch(records) {
    return this.#locked(async () => {
      // Build a candidate so readers never see events before the file commit.
      const candidate = { ...this.#state, events: { ...this.#state.events }, queue: [...this.#state.queue] };
      const inserted = [];
      for (const { eventId, projectId, branchId, routeProjectId, seq, type, payload, entityId, receivedAt } of records) {
        if (candidate.events[eventId]) continue;
        const now = receivedAt ?? new Date().toISOString();
        candidate.events[eventId] = { projectId, ...(branchId ? { branchId } : {}), ...(routeProjectId ? { routeProjectId } : {}), seq, type, state: 'queued', attempts: 0, updatedAt: now };
        candidate.queue.push({ eventId, projectId, ...(branchId ? { branchId } : {}), ...(routeProjectId ? { routeProjectId } : {}), seq, type, payload, entityId, state: 'queued', attempts: 0, receivedAt: now, updatedAt: now });
        inserted.push(eventId);
      }
      if (!inserted.length) return [];
      await this.#persist(candidate, () => { this.#state = candidate; });
      return inserted;
    });
  }

  async updateEvent(eventId, patch) {
    return this.#locked(async () => {
    const known = this.#state.events[eventId];
    const item = this.#state.queue.find(entry => entry.eventId === eventId);
    if (!known || !item) throw new Error(`Unknown event ${eventId}.`);
    if (patch.state !== undefined && !EVENT_STATES.has(patch.state)) throw new Error(`Unknown event state ${patch.state}.`);
    Object.assign(known, patch, { updatedAt: new Date().toISOString() });
    Object.assign(item, patch, { updatedAt: new Date().toISOString() });
    if (TERMINAL.has(known.state)) {
      // Terminal entries carry no payload: the job no longer needs the body.
      item.payload = null;
    }
    await this.#persist();
    return item;

    });
  }

  /**
   * Read a scoped slice of the queue as detached values. This is the narrow
   * replacement for `snapshot().queue` readers: no internal item or payload is
   * exposed, and callers keep the documented queue order.
   */
  queueItems({ projectId, states } = {}) {
    const allowed = states ? new Set(states) : null;
    return this.#state.queue
      .filter(item => (projectId === undefined || item.projectId === projectId)
        && (allowed === null || allowed.has(item.state)))
      .map(item => structuredClone(item));
  }

  nextQueued(projectId) {
    let next = null;
    for (const item of this.#state.queue) {
      if (item.projectId !== projectId || item.state !== 'queued') continue;
      if (!next || item.seq < next.seq) next = item;
    }
    return next === null ? null : structuredClone(next);
  }

  /** Failed events whose failure receipt still has to reach the Hub (local record stays). */
  pendingFailures(projectId) {
    return this.#state.queue.filter(item => item.projectId === projectId && item.state === 'failed'
      && item.failure && item.failure.report_state === 'pending');
  }

  /** Items that must resume on startup, oldest first. */
  recoverable() {
    return this.#state.queue
      .filter(item => item.state === 'in_flight' || item.state === 'waiting_user')
      .sort((left, right) => left.seq - right.seq);
  }

  queueCounts(projectId) {
    const counts = { queued: 0, in_flight: 0, waiting_user: 0, failed: 0, unknown: 0 };
    for (const item of this.#state.queue) {
      if (item.projectId !== projectId) continue;
      if (item.state in counts) counts[item.state] += 1;
    }
    return counts;
  }

  lastReceivedSeq(projectId) {
    return this.#state.queue.filter(item => item.projectId === projectId).reduce((max, item) => Math.max(max, item.seq), 0);
  }

  lastHandledSeq(projectId) {
    return this.#state.queue
      .filter(item => item.projectId === projectId && TERMINAL.has(item.state))
      .reduce((max, item) => Math.max(max, item.seq), 0);
  }

  /** A new membership generation takes over work that never reached a native turn. */
  async requeueProject(projectId, reason) {
    return this.#locked(async () => {
    const now = new Date().toISOString();
    for (const item of this.#state.queue) {
      if (item.projectId !== projectId) continue;
      if (item.state !== 'in_flight' && item.state !== 'waiting_user') continue;
      // A completed native attempt may already have side effects. Only its own
      // same-session continuation can recover it; rebinding never replays it.
      const submitted = item.nativeInputFailed || item.nativeInputSubmitted;
      item.state = submitted ? 'unknown' : 'queued';
      item.reason = submitted ? 'native_recovery_cancelled' : reason;
      if (submitted) item.payload = null;
      item.updatedAt = now;
      const known = this.#state.events[item.eventId];
      if (known) {
        known.state = item.state;
        known.reason = item.reason;
        known.updatedAt = now;
      }
    }
    await this.#persist();

    });
  }

  /** Called when a route is revoked: keep evidence, never replay it. */
  async abandonProject(projectId, reason) {
    return this.#locked(async () => {
    const now = new Date().toISOString();
    for (const item of this.#state.queue) {
      if (item.projectId !== projectId || TERMINAL.has(item.state)) continue;
      item.state = item.state === 'in_flight' || item.state === 'waiting_user' ? 'unknown' : 'skipped';
      item.reason = reason;
      item.updatedAt = now;
      const known = this.#state.events[item.eventId];
      if (known) {
        known.state = item.state;
        known.reason = reason;
        known.updatedAt = now;
      }
    }
    await this.#persist();

    });
  }

  /** Contract §3: a regressed event cursor means local progress is untrustworthy. */
  async resetProject(projectId) {
    return this.#locked(async () => {
    this.#state.queue = this.#state.queue.filter(item => item.projectId !== projectId);
    for (const [eventId, known] of Object.entries(this.#state.events)) {
      if (known.projectId === projectId) delete this.#state.events[eventId];
    }
    this.#state.cursors[projectId] = 0;
    const binding = this.#state.bindings[projectId];
    if (binding) binding.sessionId = null;
    await this.#persist();

    });
  }

  pendingCount(projectId) {
    return this.#state.queue.filter(item => item.projectId === projectId && !TERMINAL.has(item.state)).length;
  }

  interactionSession(interactionId) {
    return this.#state.interactionSessions?.[interactionId] ?? null;
  }

  async setInteractionSession(interactionId, key) {
    return this.#locked(async () => {
    this.#state.interactionSessions ??= {};
    this.#state.interactionSessions[interactionId] = key;
    await this.#persist();

    });
  }

  snapshot() {
    return structuredClone(this.#state);
  }

  costState(key) {
    return this.#state.costStates?.[key] ? structuredClone(this.#state.costStates[key]) : null;
  }

  costStates() {
    return structuredClone(this.#state.costStates ?? {});
  }

  async setCostState(key, value) {
    return this.#locked(async () => {
    this.#state.costStates ??= {};
    this.#state.costStates[key] = structuredClone(value);
    await this.#persist();

    });
  }
}
