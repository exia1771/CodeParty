import { msg } from '../../../common/locale.mjs';
import { helperOperation, isTaskId, readBackgroundTasks } from './background-store.mjs';

const terminalStatuses = new Map([
  ['succeeded', 'completed'], ['completed', 'completed'], ['failed', 'failed'],
  ['canceled', 'cancelled'], ['cancelled', 'cancelled'], ['lost', 'unknown'],
]);

function commandResult(row, receipt) {
  const result = [row?.stdout, row?.stderr].filter(Boolean).join('\n');
  return {
    exitCode: row?.exitCode ?? receipt?.exitCode,
    result: result || receipt?.result,
    resultTruncated: Boolean(row?.stdoutTruncated || row?.stderrTruncated || row?.omitted > 0 || !result && receipt?.truncated),
  };
}

// task_output wraps a native result in a cursor and an optional command status.
// Only consume this envelope from the matching tool's structured receipt.
function outputText(output) {
  const text = output.content?.[0]?.text;
  if (typeof text !== 'string') return undefined;
  const header = /^<task_output [^>]+>\n<task_output_cursor [^>]+>\n(?:<bash_status>[^\n]*<\/bash_status>\n)?/.exec(text);
  const footer = '\n</task_output>';
  return header && text.endsWith(footer) ? text.slice(header[0].length, -footer.length) : undefined;
}

/** One observer per native session. ACP proves the launch. The tool call can
 * finish long before the native job, including across parent turn boundaries. */
export class MiniMaxBackground {
  constructor({ home, sessionId, emit, pollMs = 1000 }) {
    this.home = home;
    this.sessionId = sessionId;
    this.emit = emit;
    this.pollMs = pollMs;
    this.jobs = new Set();
    this.closed = false;
    this.timer = null;
    this.pending = null;
  }

  publish(job, task, at) {
    this.emit({ threadId: this.sessionId, turnId: job.turnId, afterTurn: job.afterTurn,
      id: job.id, task, at });
  }

  start(job, id, at) {
    if (job.id || !isTaskId(id)) return;
    job.id = id;
    const command = job.kind === 'command';
    const title = job.description || (command ? msg('后台命令', 'Background command') : msg('后台子代理', 'Background subagent'));
    this.publish(job, {
      kind: job.kind, status: 'running', title,
      ...(!job.description ? { titleKey: command ? 'background_command' : 'background_subagent' } : {}),
      detail: job.command, agentLabel: job.agent, model: job.model,
    }, at);
  }

  // A task_query can also list historical jobs. Only refine observed launches.
  recordReceipts(receipts, output, offset) {
    if (!Array.isArray(receipts) || !this.jobs.size) return;
    for (const receipt of receipts) {
      const status = terminalStatuses.get(receipt?.status);
      if (!status || !isTaskId(receipt.task_id)) continue;
      const job = [...this.jobs].find(item => item.id === receipt.task_id);
      if (!job || job.receipt && (!output || job.receipt.status !== status)) continue;
      job.receipt = { status, exitCode: receipt.execution?.exitCode,
        ...(output ? { result: outputText(output), truncated: receipt.truncated || offset > 0 } : {}) };
    }
  }

  observe(turn, tracked, name, update, at) {
    if (this.closed) return;
    const details = update.rawOutput?.details;
    if (name === 'task_query') return this.recordReceipts(details?.tasks);
    if (name === 'task_stop') return this.recordReceipts([details]);
    if (name === 'task_output') return this.recordReceipts([details], update.rawOutput, update.rawInput?.offset);
    if (name !== 'bash' && name !== 'task') return;
    const input = update.rawInput;
    if (input) {
      // Keep presentation fields only. In particular, task.prompt is private.
      tracked.display = { description: input.description, command: name === 'bash' ? input.command : undefined,
        agent: input.agent_name, model: input.model };
    }
    // MiniMax also assigns bg_ IDs to ordinary managed foreground shell calls.
    if (name === 'bash' && !['started', 'auto_promoted'].includes(details?.status)) return;
    if (!input && !details && !tracked.job) return;
    const job = tracked.job ??= {
      kind: name === 'bash' ? 'command' : 'subagent', callId: update.toolCallId,
      turnId: turn.turnId, turnStart: turn.startedAt, observedAt: at, afterTurn: false, ...tracked.display,
    };
    if (job.finished) return;
    if (isTaskId(details?.task_id)) {
      if (job.id && job.id !== details.task_id) return;
      job.child = details.sub_session_id;
      job.agent = details.agent_display_name ?? details.agent_name ?? job.agent;
      this.start(job, details.task_id, job.observedAt);
      const status = terminalStatuses.get(details.status);
      if (status) job.receipt = { status, result: details.final_text };
    }
    if (tracked.completed && !job.id) {
      this.jobs.delete(job);
      return;
    }
    this.jobs.add(job);
    this.schedule();
  }

  schedule() {
    if (this.timer || this.pending || !this.jobs.size) return;
    this.timer = setTimeout(() => {
      this.timer = null;
      void this.refresh();
    }, this.pollMs);
    this.timer.unref();
  }

  async refresh() {
    if (this.pending) return this.pending;
    if (!this.jobs.size) return;
    const batch = [...this.jobs];
    this.pending = readBackgroundTasks(this.home, this.sessionId, batch).then(rows => {
      if (!rows) return;
      for (const job of batch) {
        if (!this.jobs.has(job)) continue;
        const row = rows.get(job);
        if (row && job.id && row.id !== job.id) continue;
        this.advance(job, row);
      }
    }).catch(() => {
      // Observing progress must never fail the parent prompt or expose a native payload in logs.
    }).finally(() => {
      this.pending = null;
      this.schedule();
    });
    return this.pending;
  }

  advance(job, row) {
    if (row) this.start(job, row.id, row.startedAt ?? row.createdAt);
    if (!job.id) return;
    for (const call of row?.calls ?? []) {
      const operation = helperOperation(call);
      if (!operation) continue;
      if (job.afterRow !== call.rowId) {
        job.afterRow = call.rowId;
        job.seen = new Map();
      }
      if (job.seen.get(operation.id) === operation.status) continue;
      job.seen.set(operation.id, operation.status);
      this.publish(job, { create: false, operation, latestActivity: operation.summary ?? operation.tool }, call.at);
    }
    const status = terminalStatuses.get(row?.status) ?? job.receipt?.status;
    if (!status) {
      if (!row && job.afterTurn) this.finish(job, { status: 'unknown' });
      return;
    }
    const result = job.kind === 'command' ? commandResult(row, job.receipt)
      : row?.summary ?? { result: job.receipt?.result, resultTruncated: job.receipt?.truncated };
    this.finish(job, { status, durationMs: row?.durationMs, ...result }, row?.endedAt);
  }

  finish(job, patch, at) {
    job.finished = true;
    this.jobs.delete(job);
    this.publish(job, { create: false, ...patch }, at);
  }

  async endTurn(turnId) {
    // Drain any outstanding observation, then check the final native state
    // before deciding which tasks outlived this turn.
    if (this.pending) await this.pending;
    await this.refresh();
    for (const job of this.jobs) {
      if (job.turnId !== turnId) continue;
      if (!job.id) this.jobs.delete(job);
      else job.afterTurn = true;
    }
  }

  close() {
    this.closed = true;
    clearTimeout(this.timer);
    for (const job of this.jobs) {
      job.finished = true;
      if (job.id) this.publish(job, { create: false, status: 'unknown' });
    }
    this.jobs.clear();
  }
}
