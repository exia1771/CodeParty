// DSH 0.2.2-rc.1 commits owned job settlements to its Session log even when
// ACP omits the plugin's completion notice. The frame carries lifecycle only.
import { MAX_COMMAND_RESULT_CHARS } from '../background-jobs.mjs';
import { subagentStopStatus } from './subagents.mjs';

const count = value => Number.isSafeInteger(value) && value >= 0;
const identifier = value => typeof value === 'string' && /^[a-zA-Z0-9][a-zA-Z0-9_.:/-]{0,255}$/.test(value);
const terminal = new Set(['completed', 'failed', 'killed']);
const commandKinds = new Set(['bash', 'pwsh']);
// DSH 0.2.2-rc.1 runtime-owned source metadata, not user/assistant text.
// Child activations no longer share the command job registry.
const SUBAGENT_SUMMARIES = new Map([
  ['finished and will do no further work unless you send it more.', 'completed'],
  ['finished. It cannot receive follow-up messages.', 'completed'],
  ['was stopped before it finished.', 'killed'],
  ['ran out of room before it finished.', 'failed'],
  ['declined the task.', 'failed'],
  ['failed before it finished.', 'failed'],
]);

export function subagentNoticeFrame(session, event, { namedSubagents = false } = {}) {
  const source = event?.data?.source;
  if (!identifier(session?.id) || event?.type !== 'user/message' || source?.kind !== 'subagent-settled'
      || source.form !== 'notice' || !identifier(source.senderSessionId) || !count(event.time)
      || event.time > 8640000000000000) return null;
  if (namedSubagents) {
    const status = subagentStopStatus(source.stopReason);
    return status ? { sessionId: session.id, jobId: source.senderSessionId, kind: 'subagent', status, finishedAt: event.time } : null;
  }
  for (const [suffix, status] of SUBAGENT_SUMMARIES) {
    if (source.summary === `Background subagent ${source.senderSessionId} ${suffix}`) {
      return { sessionId: session.id, jobId: source.senderSessionId, kind: 'subagent', status, finishedAt: event.time };
    }
  }
  return null;
}

export function backgroundJobFrame(session, event) {
  const data = event?.data;
  if (event?.type !== 'job/settled' || !identifier(session?.id) || data?.owner !== session.id
      || !identifier(data.jobId) || typeof data.kind !== 'string' || !/^[a-zA-Z0-9_.-]{1,64}$/.test(data.kind)
      || !terminal.has(data.status)) return null;
  const frame = { sessionId: session.id, jobId: data.jobId, kind: data.kind, status: data.status };
  if (typeof data.label === 'string') {
    const label = data.label.slice(0, 300).split(/[\r\n]/, 1)[0].replace(/[\u0000-\u001f\u007f]/g, ' ').trim().toWellFormed();
    if (label) frame.label = label;
  }
  if (count(data.startedAt) && data.startedAt <= 8640000000000000) frame.startedAt = data.startedAt;
  if (count(data.finishedAt) && data.finishedAt <= 8640000000000000
      && (frame.startedAt === undefined || data.finishedAt >= frame.startedAt)) frame.finishedAt = data.finishedAt;
  // The native producer's detail may contain arbitrary output/errors. Accept
  // only its complete, bounded exit-code status line; never transport detail.
  if (commandKinds.has(data.kind) && typeof data.detail === 'string' && data.detail.length <= 64) {
    const match = /^exit code:\s*(-?\d{1,10})$/i.exec(data.detail.trim());
    const code = match ? Number(match[1]) : null;
    if (Number.isSafeInteger(code) && code >= -2147483648 && code <= 2147483647) frame.exitCode = code;
  }
  return frame;
}

export function foldBackgroundJobs(state, event, options) {
  const session = { id: state.sessionId };
  const frame = backgroundJobFrame(session, event) ?? subagentNoticeFrame(session, event, options);
  if (!frame || (frame.kind !== 'subagent' && state.jobs.some(job => job.jobId === frame.jobId))) return state;
  return { sessionId: state.sessionId, jobs: [...state.jobs.filter(job => job.jobId !== frame.jobId), frame].slice(-500) };
}

/** Host-only pure fold: restored events are read by DSH's projection driver. */
export function backgroundJobProjection(z, { namedSubagents = false } = {}) {
  const timestamp = z.number().int().min(0).max(8640000000000000);
  const frame = z.object({ sessionId: z.string().min(1).max(256), jobId: z.string().min(1).max(256),
    kind: z.string().min(1).max(64), status: z.enum(['completed', 'failed', 'killed']),
    label: z.string().max(300).optional(), startedAt: timestamp.optional(), finishedAt: timestamp.optional(),
    exitCode: z.number().int().min(-2147483648).max(2147483647).optional() }).strict();
  return { key: 'harnesshubBackgroundJobs', stateVersion: namedSubagents ? 3 : 2,
    stateSchema: z.object({ sessionId: z.string().min(1).max(256), jobs: z.array(frame).max(500) }).strict(),
    init: header => ({ sessionId: header.id, jobs: [] }), apply: (state, event) => foldBackgroundJobs(state, event, { namedSubagents }) };
}

export function backgroundJobSnapshot(handle, session, jobIds, subagentTaskId = id => id) {
  if (!handle || !identifier(session?.id) || !Array.isArray(jobIds) || jobIds.length < 1 || jobIds.length > 50
      || !jobIds.every(identifier) || new Set(jobIds).size !== jobIds.length) return null;
  const wanted = new Set(jobIds);
  const state = handle.stateOf(session);
  if (state?.sessionId !== session.id || !Array.isArray(state.jobs)) return null;
  // Revalidate cached state at this boundary as well. A fork's copied job
  // owner cannot become this session's execution through persisted metadata.
  const jobs = state.jobs.filter(job => job.sessionId === session.id && wanted.has(job.kind === 'subagent' ? subagentTaskId(job.jobId) : job.jobId))
    .map(job => backgroundJobFrame(session, { type: 'job/settled', data: {
      owner: job.sessionId, ...job, ...(job.exitCode !== undefined ? { detail: `exit code: ${job.exitCode}` } : {}),
    } })).filter(Boolean);
  return { sessionId: session.id, jobs };
}

/** Read only a settled, owned command's buffered output, without consuming the model cursor. */
export function readCommandJobResult(jobs, sessionId, jobId) {
  if (!identifier(sessionId) || !identifier(jobId) || typeof jobs?.get !== 'function' || typeof jobs?.readAt !== 'function') return null;
  try {
    const job = jobs.get(jobId, sessionId);
    if (job?.id !== jobId || job.owner !== sessionId || !commandKinds.has(job.kind) || !terminal.has(job.status)
      || !count(job.output?.total)) return null;
    const from = Math.max(0, job.output.total - MAX_COMMAND_RESULT_CHARS);
    const read = jobs.readAt(jobId, from, sessionId);
    if (!Array.isArray(read?.chunks) || read.next !== job.output.total) return null;
    let stdout = '', stderr = '', clipped = read.lossy === true;
    for (const chunk of read.chunks) {
      if (chunk?.channel === 'log' || typeof chunk?.text !== 'string') continue;
      const text = chunk.text.slice(-MAX_COMMAND_RESULT_CHARS);
      clipped ||= chunk.gapBefore === true || text.length < chunk.text.length;
      if (chunk.channel === 'stderr') {
        clipped ||= stderr.length + text.length > MAX_COMMAND_RESULT_CHARS;
        stderr = (stderr + text).slice(-MAX_COMMAND_RESULT_CHARS);
      } else {
        clipped ||= stdout.length + text.length > MAX_COMMAND_RESULT_CHARS;
        stdout = (stdout + text).slice(-MAX_COMMAND_RESULT_CHARS);
      }
    }
    const output = stderr ? `${stdout}${stdout && !stdout.endsWith('\n') ? '\n' : ''}[stderr]\n${stderr}` : stdout;
    return { sessionId, jobId, result: output.slice(-MAX_COMMAND_RESULT_CHARS).toWellFormed(),
      resultTruncated: clipped || from > 0 || output.length > MAX_COMMAND_RESULT_CHARS };
  } catch { return null; }
}

/** A cold ring is unavailable. Recover only inline output from the native owned completion notice, if committed. */
export async function restoreCommandJobResult({ query, job, signal }) {
  if (!identifier(job?.sessionId) || !identifier(job?.jobId) || !commandKinds.has(job.kind) || !terminal.has(job.status)
    || !count(job.finishedAt) || typeof query?.observeSession !== 'function' || signal?.aborted) return null;
  let observation;
  try {
    observation = await query.observeSession(job.sessionId, { projectionMode: 'none', ...(signal ? { signal } : {}) });
    const inherited = observation?.inheritedEventCount;
    const events = observation?.events;
    if (signal?.aborted || observation?.header?.id !== job.sessionId || !Array.isArray(events)
      || !Number.isSafeInteger(inherited) || inherited < 0 || inherited > events.length) return null;
    const start = `background job ${job.jobId} (${job.kind}: `;
    const marker = ']. Output:\n';
    for (let index = events.length - 1; index >= inherited; index--) {
      const event = events[index];
      if (event?.type !== 'user/message' || !count(event.time) || event.time < job.finishedAt
        || event.data?.source?.kind !== 'tool-jobs' || event.data.source.form !== 'notice') continue;
      const content = event.data.content;
      if (!Array.isArray(content) || content.length !== 1 || content[0]?.type !== 'text') continue;
      const text = content[0].text;
      if (typeof text !== 'string' || !text.startsWith(start)) continue;
      const end = text.indexOf(marker, start.length);
      if (end < 0 || text.indexOf('\n') !== end + marker.length - 1) continue;
      const status = `) finished [status: ${job.status}`;
      const statusAt = text.lastIndexOf(status, end);
      const detail = text.slice(statusAt + status.length, end);
      if (statusAt < start.length || (detail && !detail.startsWith(', '))) continue;
      if (job.exitCode !== undefined) {
        const code = /^, exit code: (-?\d{1,10})(?:;|$)/i.exec(detail)?.[1];
        if (code === undefined || Number(code) !== job.exitCode) continue;
      }
      const result = text.slice(end + marker.length).slice(-MAX_COMMAND_RESULT_CHARS).toWellFormed();
      // A native notice may represent only the final unread delta, since DSH
      // allows independent model reads before settlement.
      if (result.length) return { sessionId: job.sessionId, jobId: job.jobId, result, resultTruncated: true };
    }
    return null;
  } catch { return null; }
  finally {
    try { observation?.[Symbol.dispose]?.(); } catch { /* Release failures do not affect the native session. */ }
  }
}

export class NativeBackgroundJobs {
  #cursors = new WeakMap();
  #closed = false;

  constructor({ send } = {}) {
    if (typeof send !== 'function') throw new TypeError('A background job sink is required.');
    this.send = send;
  }

  observeSession(session, event) {
    if (this.#closed || !session || !count(event?.seq) || event.seq <= (this.#cursors.get(session) ?? -1)) return;
    this.#cursors.set(session, event.seq);
    const frame = backgroundJobFrame(session, event);
    if (!frame) return;
    // Synchronous writes share ACP stdout ordering. write(false) has already
    // accepted the complete bounded terminal frame into Node's output queue.
    try { this.send(frame); } catch { this.close(); }
  }

  close() { this.#closed = true; }
}
