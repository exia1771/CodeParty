import { BACKGROUND_LIMITS } from '../../../common/work-log.mjs';

const MAX_COMMANDS = 100;
const RPC_TIMEOUT = 5000;
const POLL_MS = 3000;
const TERMINAL = new Map([['completed', 'completed'], ['failed', 'failed'], ['declined', 'cancelled'], ['interrupted', 'cancelled']]);
const key = value => typeof value === 'string' && /^[A-Za-z0-9_.:/-]{1,180}$/.test(value);
const time = value => Number.isSafeInteger(value) && value > 0 && value <= 253402300799999 ? value : undefined;

function terminal(item, at) {
  const status = TERMINAL.get(item.status);
  if (!status) return null;
  return { at: time(item.completedAtMs) ?? time(at), task: { status,
    ...(Number.isInteger(item.exitCode) && item.exitCode >= -2147483648 && item.exitCode <= 2147483647 ? { exitCode: item.exitCode } : {}),
    ...(Number.isSafeInteger(item.durationMs) && item.durationMs >= 0 ? { durationMs: item.durationMs } : {}),
    ...(typeof item.aggregatedOutput === 'string' && item.aggregatedOutput ? { result: item.aggregatedOutput.slice(-(BACKGROUND_LIMITS.result * 2 + 1)) } : {}),
  } };
}

/** Classifies only a native command whose item is still live after its own turn settled. */
export class CodexBackgroundCommands {
  #enabled = false;
  #unsupported = false;
  #generation = 0;
  #threads = new Map();

  constructor({ request, emit, current, pollMs = POLL_MS }) {
    Object.assign(this, { request, emit, current, pollMs });
  }

  configure(enabled) {
    if (enabled === this.#enabled) return;
    this.#enabled = enabled;
    if (!enabled) {
      this.#generation++;
      for (const threadId of this.#threads.keys()) this.forget(threadId);
    }
  }

  forget(threadId) {
    clearTimeout(this.#threads.get(threadId)?.timer);
    this.#threads.delete(threadId);
  }

  observe(method, params, turn) {
    if (!this.#enabled || this.#unsupported || !this.current(params?.threadId)) return;
    const { threadId, turnId, item } = params;
    if (item?.type !== 'commandExecution' || !key(item.id) || !key(item.processId) || !key(turnId)) return;
    const task = this.#threads.get(threadId)?.tasks.get(item.id);
    if (method === 'item/completed' && task?.turnId === turnId && task.processId === item.processId) {
      task.end ??= terminal(item, params.completedAtMs);
      if (task.end && task.status !== 'checking') this.#finish(threadId, task);
      return;
    }
    if (!turn?.owned || turn.terminal || (turn.id && turn.id !== turnId)) return;
    if (turn.commandCandidates?.generation !== this.#generation)
      turn.commandCandidates = { generation: this.#generation, items: new Map() };
    const candidates = turn.commandCandidates.items;
    if (method === 'item/completed') {
      if (candidates.get(item.id)?.processId === item.processId) candidates.delete(item.id);
      return;
    }
    if (item.source === 'user' || candidates.size >= MAX_COMMANDS || candidates.has(item.id)) return;
    const command = typeof item.command === 'string' ? item.command.slice(0, BACKGROUND_LIMITS.detail * 2) : undefined;
    candidates.set(item.id, { itemId: item.id, processId: item.processId, turnId, command,
      startAt: time(item.startedAtMs) ?? time(params.startedAtMs) ?? Date.now(), status: 'checking' });
  }

  completeTurn(threadId, turn) {
    if (!this.#enabled || this.#unsupported || !turn.owned || !this.current(threadId)
      || turn.commandCandidates?.generation !== this.#generation) return;
    const candidates = [...turn.commandCandidates.items.values()].filter(task => task.turnId === turn.id);
    turn.commandCandidates = null;
    if (!candidates.length) return;
    const state = this.#threads.get(threadId) ?? { tasks: new Map(), pending: false, timer: null };
    this.#threads.set(threadId, state);
    for (const task of candidates) {
      if (state.tasks.size >= MAX_COMMANDS) {
        const stale = [...state.tasks.values()].find(item => item.status === 'unknown');
        if (!stale) break;
        state.tasks.delete(stale.itemId);
      }
      if (!state.tasks.has(task.itemId)) state.tasks.set(task.itemId, task);
    }
    clearTimeout(state.timer);
    state.timer = null;
    void this.#refresh(threadId, state);
  }

  #current(threadId, state) {
    return this.#enabled && this.#threads.get(threadId) === state && this.current(threadId);
  }

  #publish(threadId, task, patch, at) {
    this.emit({ threadId, turnId: task.turnId, afterTurn: true, id: `command:${task.itemId}`, task: patch, at });
  }

  #finish(threadId, task) {
    const state = this.#threads.get(threadId);
    if (!state || state.tasks.get(task.itemId) !== task) return;
    state.tasks.delete(task.itemId);
    this.#publish(threadId, task, { create: false, ...task.end.task }, task.end.at);
    if (!state.tasks.size) this.forget(threadId);
  }

  async #refresh(threadId, state) {
    if (state.pending || !this.#current(threadId, state)) return;
    const batch = [...state.tasks.values()].filter(task => task.status !== 'unknown');
    if (!batch.length) return;
    state.pending = true;
    try {
      const response = await this.request('thread/backgroundTerminals/list', { threadId, limit: MAX_COMMANDS }, RPC_TIMEOUT);
      if (!this.#current(threadId, state) || !Array.isArray(response?.data) || response.data.length > MAX_COMMANDS) return;
      const listed = new Map(response.data.filter(entry => key(entry?.itemId) && key(entry?.processId))
        .map(entry => [entry.itemId, entry.processId]));
      const missing = new Map();
      for (const task of batch) {
        if (state.tasks.get(task.itemId) !== task) continue;
        if (listed.get(task.itemId) === task.processId) {
          if (task.status !== 'checking') continue;
          task.status = 'running';
          this.#publish(threadId, task, { kind: 'command', status: 'running', ...(task.command ? { detail: task.command } : {}) }, task.startAt);
          if (task.end) this.#finish(threadId, task);
        } else if (task.status === 'checking') {
          // No live native proof this ever moved to the background.
          state.tasks.delete(task.itemId);
        } else if (response.nextCursor == null) {
          const group = missing.get(task.turnId) ?? [];
          group.push(task);
          missing.set(task.turnId, group);
        }
      }
      for (const [turnId, tasks] of missing) {
        await this.#recoverMissing(threadId, state, turnId, tasks);
        if (!this.#current(threadId, state)) return;
      }
    } catch (error) {
      if (this.#current(threadId, state) && error.nativeCode === -32601) {
        this.#unsupported = true;
        this.configure(false);
      }
    } finally {
      state.pending = false;
      if (this.#current(threadId, state)) {
        if (!state.tasks.size) this.forget(threadId);
        else if ([...state.tasks.values()].some(task => task.status !== 'unknown')) {
          const newCandidates = [...state.tasks.values()].some(task => task.status === 'checking' && !batch.includes(task));
          state.timer = setTimeout(() => { state.timer = null; void this.#refresh(threadId, state); }, newCandidates ? 0 : this.pollMs);
          state.timer.unref?.();
        }
      }
    }
  }

  async #recoverMissing(threadId, state, turnId, tasks) {
    const itemIds = tasks.map(task => task.itemId);
    const read = await this.request('thread/items/read', { threadId, turnId, itemIds }, RPC_TIMEOUT).catch(() => null);
    if (!this.#current(threadId, state)) return;
    const saved = Array.isArray(read?.data) && read.data.length <= itemIds.length ? read.data : [];
    for (const task of tasks) {
      if (state.tasks.get(task.itemId) !== task) continue;
      const row = saved.find(row => row?.turnId === turnId && row.item?.type === 'commandExecution'
        && row.item.id === task.itemId && row.item.processId === task.processId);
      task.end ??= row ? terminal(row.item, row.completedAtMs) : null;
      if (task.end) this.#finish(threadId, task);
      else {
        // Disappearance is not a terminal receipt. Keep correlation for a possible late event.
        task.status = 'unknown';
        this.#publish(threadId, task, { create: false, status: 'unknown' });
      }
    }
  }
}
