// Native subagent activations are independent of command jobs.
// Retain only identity metadata; assistant output never crosses this boundary.
import { MAX_SUBAGENT_OPERATIONS, parseSubagentOperation } from '../background-jobs.mjs';

const identifier = value => typeof value === 'string' && /^[a-zA-Z0-9][a-zA-Z0-9_.:/-]{0,255}$/.test(value);
const statuses = new Map([
  ['completed', 'completed'], ['aborted', 'killed'], ['error', 'failed'],
  ['max-tokens', 'failed'], ['refusal', 'failed'],
]);
export const subagentStopStatus = reason => statuses.get(reason);
const identity = info => info && identifier(info.id) && identifier(info.runId)
  && identifier(info.provider) && typeof info.local === 'boolean';

export function subagentCatalogEntry(data) {
  if (data?.version !== 3 || !identifier(data.childId) || !identifier(data.name) || data.childId === data.name) return null;
  return { id: data.childId, name: data.name };
}

/** Only a unique native catalog row can join a card name and a child session. */
export function catalogSubagent(rows, key, value) {
  if (!Array.isArray(rows) || !identifier(value)) return null;
  const matches = rows.filter(row => row?.[key] === value && identifier(row.id) && identifier(row.name) && row.id !== row.name);
  return matches.length === 1 ? matches[0] : null;
}
const FILE_KINDS = new Map([
  ['read', 'read'], ['read_file', 'read'], ['view_file', 'read'],
  ['list', 'list'], ['ls', 'list'], ['list_directory', 'list'], ['list_files', 'list'],
  ['glob', 'search'], ['grep', 'search'], ['search', 'search'],
  ['edit', 'modified'], ['edit_file', 'modified'], ['write', 'modified'], ['write_file', 'modified'],
  ['str_replace_editor', 'modified'], ['apply_patch', 'modified'],
]);

/** Explicit target paths from one child tool call; arguments are not otherwise retained. */
function helperOperationFiles(tool, raw) {
  if (!FILE_KINDS.has(tool)) return [];
  let value = raw;
  if (typeof value === 'string') {
    try { value = JSON.parse(value); } catch { return []; }
  }
  if (!value || typeof value !== 'object' || Array.isArray(value)) return [];
  const filePath = value.file_path ?? value.path ?? value.filePath ?? value.target_file ?? value.TargetFile;
  return typeof filePath === 'string' && filePath.length > 0
    ? [{ path: filePath, kind: FILE_KINDS.get(tool) }] : [];
}

function operationOf(event) {
  if (event?.type !== 'tool/call' || !Number.isSafeInteger(event.seq) || event.seq < 0) return null;
  const tool = event.data?.name;
  return parseSubagentOperation({
    id: `dsh:${event.seq}`, tool, at: event.time, files: helperOperationFiles(tool, event.data?.arguments),
  });
}

export class NativeSubagents {
  #runs = new Map();
  #seen = new Set();
  #closed = false;

  constructor({ send, sendOperation, agents, catalog } = {}) {
    if (typeof send !== 'function' || typeof agents?.get !== 'function') throw new TypeError('Subagent sink and agent registry are required.');
    this.send = send;
    this.sendOperation = sendOperation;
    this.agents = agents;
    this.catalog = catalog;
  }

  #current(parent) {
    return !this.#closed && identifier(parent?.session?.id) && this.agents.get(parent.session.id) === parent;
  }

  observeStart(parent, info) {
    if (!this.#current(parent) || !identity(info) || this.#seen.has(info.runId)) return;
    // A continuable child has a new run identity on every later activation.
    // Removing its previous run also prevents delayed old endings from winning.
    for (const [runId, run] of this.#runs) if (run.parent === parent && run.id === info.id) this.#runs.delete(runId);
    const jobId = this.catalog ? catalogSubagent(this.catalog(parent.session), 'id', info.id)?.name : info.id;
    const run = { parent, id: info.id, provider: info.provider, local: info.local, jobId };
    this.#runs.set(info.runId, run);
    this.#seen.add(info.runId);
    if (this.#seen.size > 500) {
      const oldest = this.#seen.values().next().value;
      this.#seen.delete(oldest);
      this.#runs.delete(oldest);
    }
    if (jobId) this.#send(run, info.runId, 'running');
  }

  observeEnd(parent, info) {
    if (!this.#current(parent) || !identity(info)) return;
    const run = this.#runs.get(info.runId);
    const status = statuses.get(info.stopReason);
    if (!run || run.parent !== parent || run.id !== info.id || run.provider !== info.provider
      || run.local !== info.local || !status) return;
    if (!run.jobId) { run.terminal = status; return; }
    this.#runs.delete(info.runId);
    this.#send(run, info.runId, status);
  }

  observeSession(session, event) {
    if (this.#closed || !identifier(session?.id) || this.agents.get(session.id)?.session !== session) return;
    if (this.catalog && event?.type === 'subagent/catalog') {
      const child = subagentCatalogEntry(event.data);
      if (!child) return;
      for (const [runId, run] of this.#runs) {
        if (run.parent.session !== session || run.id !== child.id || run.jobId || !this.#current(run.parent)) continue;
        run.jobId = child.name;
        this.#send(run, runId, 'running');
        for (const operation of run.pending ?? []) this.#sendOperation(run, runId, operation);
        delete run.pending;
        if (run.terminal) {
          this.#runs.delete(runId);
          this.#send(run, runId, run.terminal);
        }
        return;
      }
      return;
    }
    if (!this.sendOperation || event?.type !== 'tool/call') return;
    for (const [runId, run] of this.#runs) {
      if (run.id !== session.id || !run.local || run.terminal || !this.#current(run.parent)) continue;
      const operation = operationOf(event);
      if (!operation) return;
      if (run.jobId) this.#sendOperation(run, runId, operation);
      else {
        run.pending ??= [];
        if (run.pending.length < 32) run.pending.push(operation);
      }
      return;
    }
  }

  #sendOperation(run, runId, operation) {
    if (this.#closed) return;
    try { this.sendOperation({ sessionId: run.parent.session.id, jobId: run.jobId, runId, operation }); }
    catch { this.close(); }
  }

  #send(run, runId, status) {
    if (this.#closed) return;
    try {
      this.send({ sessionId: run.parent.session.id, jobId: run.jobId, kind: 'subagent', status, runId });
    } catch { this.close(); }
  }

  close() { this.#closed = true; this.#runs.clear(); this.#seen.clear(); }
}

/** Inspect an exact child of the current parent through DSH's read-only query. */
export async function readSubagentOperations({ query, agents, parent, childId, signal } = {}) {
  const parentId = parent?.session?.id;
  const current = () => !signal?.aborted && identifier(parentId) && agents?.get?.(parentId) === parent;
  if (!current() || !identifier(childId) || childId === parentId || typeof query?.observeSession !== 'function') return null;
  let observation;
  try {
    observation = await query.observeSession(childId, { projectionMode: 'none', ...(signal ? { signal } : {}) });
    const inherited = observation?.inheritedEventCount;
    const events = observation?.events;
    if (!current() || !['prepared', 'live'].includes(observation?.source) || observation.header?.id !== childId
      || observation.header.parentSession !== parentId || !Array.isArray(events)
      || !Number.isSafeInteger(inherited) || inherited < 0 || inherited > events.length) return null;
    const operations = new Map();
    for (let index = events.length - 1; index >= inherited && operations.size < MAX_SUBAGENT_OPERATIONS; index--) {
      const operation = operationOf(events[index]);
      if (operation && !operations.has(operation.id)) operations.set(operation.id, operation);
    }
    return [...operations.values()].reverse();
  } catch { return null; }
  finally {
    try { observation?.[Symbol.dispose]?.(); } catch { /* Release failures do not affect the native session. */ }
  }
}

const timestamp = value => Number.isSafeInteger(value) && value >= 0 && value <= 8640000000000000;

// A native parent-owned settlement notice proves the outcome. The child's
// history is used only to reject stale notices after a later activation/input,
// never to invent a terminal outcome from an ordinary turn boundary.
function settledChild(observation, parentId, childId, finishedAt) {
  if (observation?.source !== 'prepared' || observation.header?.id !== childId
    || observation.header.parentSession !== parentId || !Array.isArray(observation.events)
    || !Number.isSafeInteger(observation.inheritedEventCount) || observation.inheritedEventCount < 0
    || observation.inheritedEventCount > observation.events.length) return false;
  const pending = { 'next-turn': 0, 'next-step': 0 };
  let open = null, lastEnd = null;
  for (const event of observation.events.slice(observation.inheritedEventCount)) {
    if (!['turn/start', 'turn/end', 'step/start', 'step/end', 'agent/inbox/spliced'].includes(event?.type)) continue;
    if (!timestamp(event.time) || event.time > finishedAt) return false;
    const data = event.data;
    if (event.type === 'turn/start') {
      if (open !== null || !Number.isSafeInteger(data?.turn) || data.turn < 0) return false;
      open = data.turn;
    } else if (event.type === 'turn/end') {
      if (open === null || data?.turn !== open) return false;
      open = null;
      lastEnd = event;
    } else if (event.type === 'agent/inbox/spliced') {
      if (!Object.hasOwn(pending, data?.target) || !Array.isArray(data.inserted)
        || !Number.isSafeInteger(data.start) || data.start < 0 || data.start > pending[data.target]) return false;
      const removed = data.removedCount ?? 0;
      if (!Number.isSafeInteger(removed) || removed < 0 || data.start + removed > pending[data.target]) return false;
      pending[data.target] += data.inserted.length - removed;
    }
  }
  return open === null && lastEnd !== null && pending['next-turn'] === 0 && pending['next-step'] === 0;
}

/** Validate only requested native-notice candidates; never load or resume an Agent. */
export async function recoverSubagents({ query, agents, parent, jobs, signal } = {}) {
  const current = () => identifier(parent?.session?.id) && agents?.get?.(parent.session.id) === parent;
  if (typeof query?.observeSession !== 'function' || typeof agents?.get !== 'function' || !current()
    || !Array.isArray(jobs) || jobs.length > 50) return [];
  const accepted = [], seen = new Set();
  for (const job of jobs) {
    if (signal?.aborted || !current()) return [];
    if (job?.sessionId !== parent.session.id || !identifier(job.jobId) || job.kind !== 'subagent'
      || !['completed', 'failed', 'killed'].includes(job.status) || !timestamp(job.finishedAt)
      || seen.has(job.jobId) || agents.get(job.jobId)) continue;
    seen.add(job.jobId);
    let observation;
    try {
      observation = await query.observeSession(job.jobId, { projectionMode: 'none', ...(signal ? { signal } : {}) });
      if (!current() || signal?.aborted) return [];
      if (!agents.get(job.jobId) && settledChild(observation, parent.session.id, job.jobId, job.finishedAt)) {
        accepted.push({ sessionId: parent.session.id, jobId: job.jobId, kind: 'subagent',
          status: job.status, finishedAt: job.finishedAt });
      }
    } catch { /* An unreadable or unsupported child remains unconfirmed. */ }
    finally {
      try { observation?.[Symbol.dispose]?.(); } catch { /* Release failures do not affect the native session. */ }
    }
  }
  if (signal?.aborted || !current()) return [];
  return accepted.filter(job => !agents.get(job.jobId));
}
