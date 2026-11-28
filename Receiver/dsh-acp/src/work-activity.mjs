// receivers.work for ACP: reduces `session/update` frames of one route into its WorkLog.
// Unlike tool-activity.mjs (runtime metrics, which never reads titles or arguments) this
// reads titles, commands, paths, diffs and thought text — for the desktop work panel
// only, and only while the Hub declares `receiver_work`. Tool output is not read, except
// (DSH, only while the Hub also declares `receiver_background_tasks`) the result text of
// the tools that start or report background work: `subagent`, `bash`/`pwsh` (only for the
// background job id), `job_output` / `job_list` / `job_kill`, and DSH's completion notice
// in message text (Hub docs/contracts/receiver-background-tasks.md).
import { countLineDiff, countTextLines } from '../../common/work-log.mjs';
import { msg } from '../../common/locale.mjs';
import { parseBackgroundJob, parseBackgroundCommandResult, parseSubagentOperation, parseSubagentOperationFrame } from './background-jobs.mjs';

const ACP_KINDS = new Map([
  ['read', 'read'], ['edit', 'edit'], ['delete', 'edit'], ['move', 'edit'], ['search', 'search'],
  ['fetch', 'fetch'], ['execute', 'command'],
]);
const ACP_STATUSES = new Map([
  ['pending', 'running'], ['in_progress', 'running'], ['completed', 'completed'], ['failed', 'failed'], ['cancelled', 'cancelled'],
]);
// DSH 0.2.1-rc.2 reports every tool as kind "other" with the tool name as title and the
// parsed arguments as rawInput (no diff content, no locations, no ACP `plan`). These
// names and argument shapes were read from that version's tool packages.
const DSH_KINDS = new Map([
  ['bash', 'command'], ['pwsh', 'command'], ['read', 'read'], ['write', 'edit'], ['edit', 'edit'],
  ['glob', 'search'], ['grep', 'search'], ['web_search', 'search'], ['web_fetch', 'fetch'],
]);
const MAX_CALLS = 500;
// DSH 0.2.1-rc.2 background work, read from its tool packages: `subagent` answers
// "started subagent <id>"; bash/pwsh "started background job <id>" (run_in_background) or
// "[still running after <ms>ms; moved to background job <id>]"; job_output ends with
// "[status: <s>]" / "[status: <s>, <detail>]"; job_list lines "<id> [<kind>] <status> — <label>";
// finished jobs are announced as "background job <id> (<kind>: <label>) finished [status: …]".
const BACKGROUND_TOOLS = new Set(['subagent', 'bash', 'pwsh', 'job_output', 'job_list', 'job_kill']);
const JOB_STATUSES = new Map([['running', 'running'], ['stopping', 'running'], ['completed', 'completed'], ['failed', 'failed'], ['killed', 'cancelled']]);
const ID = '([^\\s\\[\\](),;]+?)\\.?(?=[\\s\\]),;]|$)';
const SUBAGENT_STARTED = new RegExp(`started subagent ${ID}`);
const JOB_STARTED = new RegExp(`^\\s*started background job ${ID}`, 'm');
const JOB_PROMOTED = new RegExp(`\\[still running after \\d+ms; moved to background job ${ID}\\]`);
const STATUS_LINE = /\[status: ([a-z_]+)(?:, ([^\]\n]*))?\]\s*$/;
const JOB_LINE = /^\s*(\S+) \[([^\]\n]+)\] ([a-z_]+)(?: [—-] (.*))?$/;
const NOTICE = /background job (\S+) \(([^:()\n]+): ([^\n]*?)\) finished \[status: ([a-z_]+)(?:, ([^\]\n]*))?\]/g;
const MAX_NOTICE_BUFFER = 4096;
const MAX_OUTPUT = 32 * 1024;
const COMMAND_JOB_KINDS = new Set(['bash', 'pwsh', 'shell', 'command']);
const exitCodeOf = detail => {
  const match = /exit(?:\s*code)?[\s:=]*(-?\d+)/i.exec(detail ?? '');
  const value = match ? Number(match[1]) : NaN;
  return Number.isSafeInteger(value) ? value : undefined;
};
const firstLine = value => string(value)?.split(/\r?\n/).map(line => line.trim()).find(Boolean) ?? undefined;
const lastLine = value => string(value)?.split(/\r?\n/).map(line => line.trim()).filter(Boolean).at(-1) ?? undefined;
const TERMINAL_TASK_STATUSES = new Set(['completed', 'failed', 'cancelled']);
const acceptedStatusChange = (before, next, reopen = false) => Boolean(before && next && before.status !== next
  && (!TERMINAL_TASK_STATUSES.has(before.status) || (reopen && next === 'running')));

/** Result text of one ACP tool update: `content[]` text entries, else a string `rawOutput`. */
function resultText(update) {
  const parts = [];
  if (Array.isArray(update.content)) {
    for (const entry of update.content) {
      if (entry?.type === 'content' && entry.content?.type === 'text' && typeof entry.content.text === 'string') parts.push(entry.content.text);
    }
  }
  if (parts.length === 0) {
    const raw = update.rawOutput;
    if (typeof raw === 'string') parts.push(raw);
    else if (raw && typeof raw === 'object') for (const key of ['output', 'text', 'content', 'result']) if (typeof raw[key] === 'string') parts.push(raw[key]);
  }
  return parts.join('\n');
}
const string = value => (typeof value === 'string' && value.length > 0 ? value : null);
const object = value => (value && typeof value === 'object' && !Array.isArray(value) ? value : null);

export class AcpWorkAdapter {
  #calls = new Map();
  #sessionKey = null;
  #notices = new Map();
  #settledJobs = new Map();
  #subagentRuns = new Map();
  #pendingOperations = new Map();
  #jobOutputs = new Map();
  #nativeCommandResults = new Set();

  /** `dsh` enables the DSH tool-name mapping (agentInfo name deepseek-harness-acp). */
  constructor(work, { dsh = false, nativeHelperOperations = false, onCommandSettled } = {}) {
    this.work = work;
    this.dsh = dsh;
    this.nativeHelperOperations = this.dsh && nativeHelperOperations;
    this.onCommandSettled = onCommandSettled;
  }

  #call(id) {
    this.#sameSession();
    let call = this.#calls.get(id);
    if (!call) {
      call = { title: null, kind: null, rawInput: null, diffs: [], locations: [], applied: false, output: '', background: false };
      this.#calls.set(id, call);
      if (this.#calls.size > MAX_CALLS) this.#calls.delete(this.#calls.keys().next().value);
    }
    return call;
  }

  #sameSession() {
    if (this.#sessionKey === this.work.sessionKey) return;
    this.#calls.clear();
    this.#notices.clear();
    this.#settledJobs.clear();
    this.#subagentRuns.clear();
    this.#pendingOperations.clear();
    this.#jobOutputs.clear();
    this.#nativeCommandResults.clear();
    this.#sessionKey = this.work.sessionKey;
  }

  /** Native job events include notices ACP does not forward, and can precede the start acknowledgement. */
  applyBackgroundJob(raw) {
    const none = { changed: false, urgent: false };
    if (!this.dsh || !this.work.backgroundTasks || !this.work.sessionKey) return none;
    const job = parseBackgroundJob(raw);
    if (!job || job.sessionId !== this.work.nativeSessionId) return none;
    this.#sameSession();
    if (job.kind === 'subagent') {
      // Restore replies travel on fd 3, independently of the ordered lifecycle
      // notifications. An older snapshot cannot end an activation just started.
      const current = this.#subagentRuns.get(job.jobId);
      if (!job.runId && current?.status === 'running') return none;
      if (job.runId) {
        this.#subagentRuns.set(job.jobId, { runId: job.runId, status: job.status });
        if (this.#subagentRuns.size > MAX_CALLS) this.#subagentRuns.delete(this.#subagentRuns.keys().next().value);
      }
    }
    // Subagents have their own activation lifecycle. A start may precede the
    // tool acknowledgement, then be replaced by that activation's terminal.
    if (job.kind === 'subagent' || !this.#settledJobs.has(job.jobId)) this.#settledJobs.set(job.jobId, job);
    if (this.#settledJobs.size > MAX_CALLS) this.#settledJobs.delete(this.#settledJobs.keys().next().value);
    return this.#settleKnownJobs();
  }

  applySubagentOperation(raw) {
    if (!this.nativeHelperOperations || !this.work.backgroundTasks || !this.work.sessionKey) return false;
    const frame = parseSubagentOperationFrame(raw);
    if (!frame || frame.sessionId !== this.work.nativeSessionId) return false;
    this.#sameSession();
    const current = this.#subagentRuns.get(frame.jobId);
    if (current?.runId !== frame.runId || current.status !== 'running') return false;
    if (this.work.taskInfo(frame.jobId)) return this.applyKnownSubagentOperation(frame.jobId, frame.operation);
    // The child's first call can race the parent tool's acknowledgement. Hold
    // only frame metadata from a verified activation until that exact ID exists.
    this.#pendingOperations.set(`${frame.jobId}\0${frame.operation.id}`, frame);
    if (this.#pendingOperations.size > MAX_CALLS) this.#pendingOperations.delete(this.#pendingOperations.keys().next().value);
    return false;
  }

  /** Also used for committed operation metadata from the private read-only query. */
  applyKnownSubagentOperation(id, raw) {
    if (!this.nativeHelperOperations || this.work.taskInfo(id)?.kind !== 'subagent') return false;
    const operation = parseSubagentOperation(raw);
    return operation ? this.work.task(id, { create: false, operation, operationCountOnly: true, latestActivity: operation.tool }, operation.at).changed : false;
  }

  applyBackgroundCommandResult(raw) {
    const none = { changed: false, ended: false };
    if (!this.dsh || !this.work.backgroundTasks || !this.work.sessionKey) return none;
    const result = parseBackgroundCommandResult(raw);
    if (!result || result.sessionId !== this.work.nativeSessionId) return none;
    this.#sameSession();
    const task = this.work.taskInfo(result.jobId);
    if (task?.kind !== 'command' || !TERMINAL_TASK_STATUSES.has(task.status)) return none;
    if (result.result) {
      this.#nativeCommandResults.add(task.id);
      if (this.#nativeCommandResults.size > MAX_CALLS) this.#nativeCommandResults.delete(this.#nativeCommandResults.values().next().value);
    }
    return this.work.task(task.id, { create: false, result: result.result, resultTruncated: result.resultTruncated });
  }

  #settleKnownJobs() {
    let changed = false, urgent = false;
    for (const [id, job] of this.#settledJobs) {
      // Foreground commands also use the native registry. Only explicitly observed
      // background work belongs in this panel; never invent a task from settlement.
      const before = this.work.taskInfo(id);
      if (!before || (job.kind === 'subagent' && before.kind !== 'subagent')) continue;
      const nextStatus = JOB_STATUSES.get(job.status);
      const reopen = job.kind === 'subagent' && job.status === 'running';
      const patch = { create: false, status: nextStatus,
        reopen,
        exitCode: job.exitCode, ...(job.finishedAt !== undefined && job.startedAt !== undefined
          ? { durationMs: job.finishedAt - job.startedAt } : {}),
        ...((job.kind !== 'subagent' || !this.nativeHelperOperations) && acceptedStatusChange(before, nextStatus, reopen)
          ? { latestActivity: msg(`任务状态：${nextStatus}`, `Task status: ${nextStatus}`), activity: true } : {}) };
      this.#settledJobs.delete(id);
      const result = this.work.task(id, patch, job.finishedAt);
      if (result.ended && before.kind === 'command' && ['bash', 'pwsh'].includes(job.kind)) this.onCommandSettled?.(id);
      changed ||= result.changed;
      urgent ||= result.ended;
    }
    return { changed, urgent };
  }

  /**
   * Apply one ACP update. Returns { changed, urgent }: urgent for a plan change or a
   * background task that just finished, so the caller can flush immediately.
   */
  apply(update) {
    const work = this.work;
    if (!work.sessionKey || !object(update)) return { changed: false, urgent: false };
    switch (update.sessionUpdate) {
      case 'plan': {
        if (!Array.isArray(update.entries)) return { changed: false, urgent: false };
        const changed = work.setPlan(update.entries.map(entry => ({ text: entry?.content, status: entry?.status })));
        return { changed, urgent: changed };
      }
      case 'agent_thought_chunk':
        if (update.content?.type !== 'text') return { changed: false, urgent: false };
        return { changed: work.appendThought(update.content.text), urgent: false };
      case 'agent_message_chunk':
      case 'user_message_chunk': {
        work.closeThought();
        const ended = this.dsh && update.content?.type === 'text' ? this.#notice(update.sessionUpdate, update.content.text) : false;
        return { changed: true, urgent: ended };
      }
      case 'tool_call':
      case 'tool_call_update':
        return this.#tool(update);
      default:
        return { changed: false, urgent: false };
    }
  }

  #tool(update) {
    const id = string(update.toolCallId);
    if (!id || id.length > 256) return { changed: false, urgent: false };
    const call = this.#call(id);
    if ('title' in update) call.title = string(update.title);
    if ('kind' in update) call.kind = string(update.kind);
    if ('rawInput' in update) call.rawInput = object(update.rawInput);
    if (Array.isArray(update.locations)) call.locations = update.locations.map(location => string(location?.path)).filter(Boolean);
    if (Array.isArray(update.content)) {
      const diffs = update.content.filter(item => item?.type === 'diff' && string(item.path));
      if (diffs.length) call.diffs = diffs.map(item => ({ path: item.path,
        oldText: typeof item.oldText === 'string' ? item.oldText : null, newText: typeof item.newText === 'string' ? item.newText : null }));
    }
    const status = ACP_STATUSES.get(update.status);
    const dshName = this.dsh && (call.kind === 'other' || call.kind === null) ? call.title : null;
    // DSH's todo list is its plan: a completed todo_write replaces the latest plan.
    if (dshName === 'todo_write') {
      if (status !== 'completed' || call.applied || !Array.isArray(call.rawInput?.todos)) return { changed: false, urgent: false };
      call.applied = true;
      const changed = this.work.setPlan(call.rawInput.todos.map(todo => ({ text: todo?.content, status: todo?.status })));
      return { changed, urgent: changed };
    }
    const shape = this.#shape(call, dshName);
    const files = status === 'completed' && !call.applied ? this.#fileChanges(call, dshName) : [];
    if (status === 'completed') call.applied = true;
    const paths = [...call.locations, ...call.diffs.map(diff => diff.path), ...shape.paths];
    let lines;
    if (files.length) {
      lines = files.every(file => file.lines) ? files.reduce((total, file) => ({ added: total.added + file.lines.added,
        removed: total.removed + file.lines.removed }), { added: 0, removed: 0 }) : null;
    }
    const changed = this.work.item(id, { kind: shape.kind, title: shape.title, command: shape.command, status, paths, lines });
    for (const file of files) this.work.file(file);
    const background = BACKGROUND_TOOLS.has(dshName) ? this.#backgroundTool(call, dshName, status, update) : { changed: false, ended: false };
    return { changed: changed || files.length > 0 || background.changed, urgent: background.ended };
  }

  /** DSH tools that start or report background work, read once their call finished. */
  #backgroundTool(call, name, status, update) {
    const none = { changed: false, ended: false };
    if (!this.work.backgroundTasks) return none;
    const output = resultText(update);
    if (output) call.output = output.length > MAX_OUTPUT ? output.slice(output.length - MAX_OUTPUT) : output;
    if (!['completed', 'failed'].includes(status) || call.background) return none;
    call.background = true;
    const input = call.rawInput ?? {};
    const text = call.output;
    let changed = false, ended = false;
    const apply = (id, patch) => {
      const result = this.work.task(id, patch);
      changed ||= result.changed;
      ended ||= result.ended;
    };
    if (name === 'subagent') {
      const match = status === 'completed' ? SUBAGENT_STARTED.exec(text) : null;
      if (match) {
        const id = match[1];
        apply(id, { kind: 'subagent', title: string(input.description) ?? undefined, detail: string(input.prompt) ?? undefined,
          model: string(input.model) ?? undefined, agentLabel: string(input.agent_preset) ?? undefined, status: 'running',
          ...(!this.nativeHelperOperations || !this.work.taskInfo(id) ? { latestActivity: msg('子任务已启动', 'Subagent started') } : {}), activity: !this.nativeHelperOperations });
        for (const [key, frame] of this.#pendingOperations) {
          if (frame.jobId !== id) continue;
          changed = this.applyKnownSubagentOperation(id, frame.operation) || changed;
          this.#pendingOperations.delete(key);
        }
      }
    } else if (name === 'bash' || name === 'pwsh') {
      // Only DSH's own marker: the command's output itself is never taken for one.
      const match = (input.run_in_background === true ? JOB_STARTED.exec(text) : null) ?? JOB_PROMOTED.exec(text);
      if (match) apply(match[1], { kind: 'command', title: string(input.description) ?? firstLine(input.command),
        detail: string(input.command) ?? undefined, status: 'running', latestActivity: msg('后台命令已启动', 'Background command started'), activity: true });
    } else if (name === 'job_output' || name === 'job_kill') {
      const id = string(input.job_id);
      if (!id) return none;
      const line = STATUS_LINE.exec(text);
      let next = line ? JOB_STATUSES.get(line[1]) : undefined;
      // A kill DSH accepted without a status line: the job was cancelled (a finished job keeps its end).
      if (!line && name === 'job_kill' && status === 'completed' && !/not found|no such|unknown/i.test(text)) next = 'cancelled';
      const body = name === 'job_output' ? (line ? text.slice(0, line.index) : text).replace(/\s+$/, '') : '';
      const before = this.work.taskInfo(id);
      const patch = { create: false, status: next, exitCode: exitCodeOf(line?.[2]),
        result: body && !this.#nativeCommandResults.has(id) ? body : undefined };
      if (body && (before?.kind !== 'subagent' || !this.nativeHelperOperations)) {
        const previous = this.#jobOutputs.get(id);
        if (previous !== body) {
          this.#jobOutputs.set(id, body);
          if (this.#jobOutputs.size > 100) this.#jobOutputs.delete(this.#jobOutputs.keys().next().value);
          patch.latestActivity = lastLine(body) ?? msg('任务有新的输出', 'Task produced new output');
          patch.activity = true;
        }
      } else if ((before?.kind !== 'subagent' || !this.nativeHelperOperations) && acceptedStatusChange(before, next)) {
        patch.latestActivity = name === 'job_kill' ? msg('任务已请求停止', 'Task stop requested') : msg(`任务状态：${next}`, `Task status: ${next}`);
        patch.activity = true;
      }
      apply(id, patch);
    } else if (name === 'job_list') {
      for (const raw of text.split(/\r?\n/)) {
        const match = JOB_LINE.exec(raw);
        if (match) this.#job(match[1], match[2], match[3], match[4], undefined, apply);
      }
    }
    const settled = this.#settleKnownJobs();
    return { changed: changed || settled.changed, ended: ended || settled.urgent };
  }

  /**
   * One job DSH reported by id, kind, status and label: a known id, else a running subagent
   * task whose title is the label, else (not a subagent) a new task.
   */
  #job(rawId, kind, rawStatus, label, detail, apply) {
    const status = JOB_STATUSES.get(rawStatus);
    const work = this.work;
    let id = work.taskInfo(rawId) ? rawId : null;
    if (!id && kind === 'subagent' && string(label)) {
      id = work.findTask(task => task.kind === 'subagent' && task.status === 'running' && task.title === label.trim());
    }
    if (!id && kind === 'subagent') return;
    const before = this.work.taskInfo(id ?? rawId);
    apply(id ?? rawId, { kind: kind === 'subagent' ? 'subagent' : COMMAND_JOB_KINDS.has(kind) ? 'command' : 'other',
      title: string(label?.trim()) ?? undefined, status, exitCode: exitCodeOf(detail),
      ...((kind !== 'subagent' || !this.nativeHelperOperations) && acceptedStatusChange(before, status)
        ? { latestActivity: msg(`任务状态：${status}`, `Task status: ${status}`), activity: true } : {}) });
  }

  /** Completion notices in message text (chunks may split one); returns whether a task ended. */
  #notice(stream, chunk) {
    if (!this.work.backgroundTasks || typeof chunk !== 'string' || chunk.length === 0) return false;
    this.#sameSession();
    let buffer = (this.#notices.get(stream) ?? '') + chunk;
    let ended = false, consumed = 0;
    const apply = (id, patch) => { const result = this.work.task(id, patch); ended ||= result.ended; };
    NOTICE.lastIndex = 0;
    for (let match = NOTICE.exec(buffer); match; match = NOTICE.exec(buffer)) {
      this.#job(match[1], match[2].trim(), match[4], match[3], match[5], apply);
      consumed = NOTICE.lastIndex;
    }
    buffer = buffer.slice(consumed);
    this.#notices.set(stream, buffer.length > MAX_NOTICE_BUFFER ? buffer.slice(buffer.length - MAX_NOTICE_BUFFER) : buffer);
    return ended;
  }

  #shape(call, dshName) {
    const input = call.rawInput ?? {};
    let kind = ACP_KINDS.get(call.kind) ?? 'tool';
    let title = call.title;
    let command;
    const paths = [];
    if (dshName && DSH_KINDS.has(dshName)) kind = DSH_KINDS.get(dshName);
    if (dshName === 'str_replace_editor') kind = input.command === 'view' ? 'read' : 'edit';
    if (kind === 'command') {
      command = string(input.command) ?? undefined;
      if (dshName) title = string(input.description) ?? title;
    }
    if (dshName) {
      for (const key of ['file_path', 'path']) if (string(input[key])) paths.push(input[key]);
      if (['glob', 'grep'].includes(dshName) && string(input.pattern)) title = `${dshName} ${input.pattern}`;
      if (dshName === 'web_search' && Array.isArray(input.queries)) title = `web_search ${input.queries.filter(string).join(' | ')}`;
      if (dshName === 'web_fetch' && string(input.url)) title = `web_fetch ${input.url}`;
    }
    return { kind, title, command, paths };
  }

  /** File effects of a call that completed: ACP diff content first, else DSH edit arguments. */
  #fileChanges(call, dshName) {
    if (call.diffs.length) {
      return call.diffs.map(diff => {
        if (call.kind === 'delete') return { path: diff.path, change: 'deleted', lines: { added: 0, removed: countTextLines(diff.oldText ?? '') } };
        return { path: diff.path, change: diff.oldText === null ? 'added' : 'modified', lines: countLineDiff(diff.oldText, diff.newText ?? '') };
      });
    }
    if (call.kind === 'delete') return call.locations.map(path => ({ path, change: 'deleted', lines: null }));
    if (call.kind === 'edit') return call.locations.map(path => ({ path, change: 'modified', lines: null }));
    const input = call.rawInput ?? {};
    if (dshName === 'edit' && string(input.file_path)) {
      return [{ path: input.file_path, change: 'modified',
        lines: input.replace_all === true || typeof input.old_string !== 'string' || typeof input.new_string !== 'string'
          ? null : countLineDiff(input.old_string, input.new_string) }];
    }
    // `write` may create or overwrite; without the previous content the counts are unknown.
    if (dshName === 'write' && string(input.file_path)) return [{ path: input.file_path, change: 'modified', lines: null }];
    if (dshName === 'str_replace_editor' && string(input.path)) {
      if (input.command === 'create' && typeof input.file_text === 'string') {
        return [{ path: input.path, change: 'added', lines: { added: countTextLines(input.file_text), removed: 0 } }];
      }
      if (input.command === 'str_replace' && typeof input.old_str === 'string') {
        return [{ path: input.path, change: 'modified', lines: countLineDiff(input.old_str, typeof input.new_str === 'string' ? input.new_str : '') }];
      }
      if (input.command === 'insert' && typeof input.new_str === 'string') {
        return [{ path: input.path, change: 'modified', lines: { added: countTextLines(input.new_str), removed: 0 } }];
      }
    }
    return [];
  }
}
