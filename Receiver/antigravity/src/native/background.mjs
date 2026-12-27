import { watch as fsWatch } from 'node:fs';
import path from 'node:path';
import { readBackgroundArtifacts, backgroundInputDigest } from './background-artifacts.mjs';
import { msg } from '../../../common/locale.mjs';
import { BACKGROUND_LIMITS } from '../../../common/work-log.mjs';
import { randomUUID } from 'node:crypto';

const LIMIT = 500;
const WATCH_DEBOUNCE_MS = 40;
const WATCH_FALLBACK_MS = 3000;
const terminal = status => ['completed', 'failed', 'cancelled'].includes(status);
const normalStop = new Set(['NO_TOOL_CALL', 'MODEL_STOP']);
const failedStop = new Set(['ERROR', 'MAX_STEPS_EXCEEDED']);

/** Saved native state supplies observation, never approval or new execution authority. */
export class AntigravityBackground {
  constructor({ home, threadId, emit, isCurrent, read = readBackgroundArtifacts, pollMs = 1000, lifecycleEvents = () => [], watch = fsWatch }) {
    Object.assign(this, { home, threadId, emit, isCurrent, read, pollMs, lifecycleEvents, watch });
    this.calls = new Map();
    this.tasks = new Map();
    this.children = new Map();
    this.epoch = 0;
    this.enabled = false;
    this.closed = false;
    this.timer = null;
    this.pending = null;
    this.frontier = -1;
    this.watcher = null;
    this.watchTimer = null;
  }

  async beginTurn(turn) {
    await this.refresh();
    turn.backgroundAfterStep = this.frontier;
  }

  configure(enabled) {
    this.enabled = enabled === true;
    if (!this.enabled) {
      clearTimeout(this.timer); this.timer = null;
      this.#disarmWatch();
      this.calls.clear(); this.tasks.clear(); this.children.clear(); this.epoch++;
    }
  }

  observe(turn, call) {
    if (!this.enabled || this.closed || !turn.active || !call.rawInput) return;
    const input = call.rawInput;
    const name = call.kind === 'execute' && typeof input.CommandLine === 'string' && !input.ServerName
      ? 'run_command' : call.kind === 'other' && call.title === 'Run invoke_subagent'
        && typeof input.TypeName === 'string' && typeof input.Role === 'string' && typeof input.Prompt === 'string'
        ? 'invoke_subagent' : call.kind === 'other' && (call.title === 'Run send_message' || call.nativeName === 'send_message')
          && typeof input.Recipient === 'string' && typeof input.Message === 'string' && this.tracksChild(input.Recipient)
          ? 'send_message' : null;
    if (!name) return;
    let known = this.calls.get(call.id);
    if (!known) {
      if (this.calls.size >= LIMIT) {
        const stale = [...this.calls].find(([, item]) => item.call.terminal && ![...this.tasks.values()].some(task => task.callId === item.call.id && !terminal(task.status)));
        if (!stale) return;
        this.calls.delete(stale[0]);
      }
      // Keep a small origin token, not the turn's tool/diff/thought buffers or the
      // original subagent prompt. Only the full input digest is needed as proof.
      const display = Object.fromEntries(['CommandLine', 'toolSummary', 'TypeName', 'Role', 'Recipient'].filter(key => typeof input[key] === 'string')
        .map(key => [key, input[key].slice(0, key === 'CommandLine' ? 8000 : 300)]));
      known = { name, call: { id: call.id, rawInput: display, terminal: call.terminal, status: call.status },
        turn: turn.backgroundOrigin ?? turn, digest: backgroundInputDigest(input), observedAt: Date.now(), afterStep: turn.backgroundAfterStep ?? -1 };
      this.calls.set(call.id, known);
    }
    known.call.terminal = call.terminal;
    known.call.status = call.status;
    this.schedule();
  }

  tracksChild(id) { return this.children.has(id); }

  schedule() {
    if (this.closed || !this.enabled || !this.isCurrent()) return;
    const pending = [...this.tasks.values()].some(task => !terminal(task.status) || task.awaitingIdleUntil > Date.now())
      || [...this.calls.values()].some(item => !item.call.terminal || item.name === 'invoke_subagent' && !item.taskId && Date.now() - item.observedAt < 10000);
    if (!pending) {
      // No native work is waiting: stop observing the artifact tree instead of
      // reading it again on every unrelated write.
      clearTimeout(this.timer);
      this.timer = null;
      this.#disarmWatch();
      return;
    }
    this.#armWatch();
    if (this.timer) return;
    // The native writes a terminal message; watching the artifact tree makes it
    // visible immediately. A bounded fallback query still covers a missed or
    // unsupported filesystem event.
    const delay = this.watcher ? Math.max(this.pollMs, WATCH_FALLBACK_MS) : this.pollMs;
    this.timer = setTimeout(() => {
      this.timer = null;
      void this.refresh().finally(() => this.schedule());
    }, delay);
    this.timer.unref?.();
  }

  #artifactRoot() {
    return path.join(this.home, '.gemini', 'antigravity-cli', 'brain', this.threadId, '.system_generated');
  }

  #armWatch() {
    if (this.watcher || this.closed || !this.enabled) return;
    try {
      this.watcher = this.watch(this.#artifactRoot(), { recursive: true, persistent: false }, () => this.#onArtifactChange());
      this.watcher.on?.('error', () => this.#disarmWatch());
    } catch {
      // The native tree may not exist until the first step. The fallback poll
      // retries the watch on its next turn.
      this.watcher = null;
    }
  }

  #disarmWatch() {
    try { this.watcher?.close?.(); } catch { /* already closed */ }
    this.watcher = null;
    clearTimeout(this.watchTimer);
    this.watchTimer = null;
  }

  #onArtifactChange() {
    if (!this.watcher || this.watchTimer || this.closed || !this.enabled) return;
    this.watchTimer = setTimeout(() => {
      this.watchTimer = null;
      void this.refresh().catch(() => {});
    }, WATCH_DEBOUNCE_MS);
    this.watchTimer.unref?.();
  }

  /** Repair known same-session work without creating a wake source. */
  async restoreKnownWork(work) {
    const sessionKey = work.sessionKey;
    const epoch = this.epoch;
    const current = () => !this.closed && this.enabled && this.isCurrent() &&
      this.epoch === epoch && work.nativeSessionId === this.threadId && work.sessionKey === sessionKey;
    if (!current()) return;
    const tasks = work.snapshot().background_tasks ?? [];
    const unknown = new Set(tasks.filter(task => task.kind === 'command' && task.status === 'unknown').map(task => task.id));
    const helpers = new Map(tasks.filter(task => task.kind === 'subagent').map(task => [task.id, task]));
    const childIds = new Set(helpers.keys());
    if (!unknown.size && !childIds.size) return;
    const snapshot = await this.read({ home: this.home, sessionId: this.threadId, childIds, operationAfterStep: () => -1 });
    if (!snapshot?.available || !current()) return;
    for (const child of snapshot.subagents) {
      if (!child.origin || !childIds.has(child.id) || work.taskInfo(child.id)?.kind !== 'subagent') continue;
      for (const { stepIndex: _step, ...operation } of (child.operations ?? []).slice(-BACKGROUND_LIMITS.operations)) {
        work.task(child.id, { create: false, operation, latestActivity: operation.tool }, Date.parse(operation.at));
      }
      if (snapshot.partial || work.taskInfo(child.id)?.status !== 'unknown' || !child.latestInputAt || !child.latestStepAt) continue;
      const latestInput = Date.parse(child.latestInputAt);
      const latestStep = Date.parse(child.latestStepAt);
      const started = Date.parse(helpers.get(child.id).started_at);
      // A historical list can repair the original run only if it still describes
      // the same child and there was no later activation or input.
      if (child.state !== 'SUBAGENT_STATE_ALIVE' || latestInput !== Date.parse(child.origin.timestamp)) continue;
      const receipt = snapshot.subagentLists?.find(item => item.childId === child.id &&
        Date.parse(item.at) >= Math.max(latestInput, latestStep, started) &&
        Date.parse(item.lastStepAt) >= Math.max(Math.floor(latestInput / 1000) * 1000, latestStep));
      if (receipt) work.task(child.id, { create: false, status: 'completed' }, Date.parse(receipt.at));
    }
    for (const message of [...snapshot.messages].sort((a, b) => a.timestamp.localeCompare(b.timestamp))) {
      if (message.kind !== 'command' || !unknown.has(message.taskId) || !terminal(message.status)
        || work.taskInfo(message.taskId)?.status !== 'unknown') continue;
      work.task(message.taskId, { create: false, status: message.status, result: message.result,
        ...(message.resultKey ? { resultKey: message.resultKey } : {}),
        exitCode: message.exitCode, resultTruncated: message.resultTruncated });
    }
  }

  publish(task, patch, at) {
    if (this.closed || !this.enabled || !this.isCurrent()) return;
    if (terminal(task.status)) return;
    task.status = patch.status ?? task.status;
    this.emit({ threadId: this.threadId, turnId: task.turn.id,
      afterTurn: task.turn.active === false, id: task.id, task: patch, ...(Number.isFinite(at) ? { at } : {}) });
  }

  #childOwner(child) {
    const proof = child.origin;
    const owner = proof && this.calls.get(proof.toolCallId);
    if (!owner || owner.name !== 'invoke_subagent' || owner.digest !== proof.inputDigest
      || proof.stepIndex <= owner.afterStep || owner.call.rawInput.TypeName !== child.typeName
      || ['failed', 'cancelled'].includes(owner.call.status) || owner.taskId && owner.taskId !== child.id) return null;
    return owner;
  }

  #operationAfterStep(child) {
    const record = this.children.get(child.id);
    if (!record) return this.#childOwner(child) ? -1 : null;
    const task = record.task;
    const pending = this.lifecycleEvents(child.id).some(event => event.sequence > record.sequence);
    return !terminal(task.status) || pending ? task.operationStep ?? -1 : null;
  }

  #wakeOwner(child, event, previous) {
    const matches = (child.activations ?? []).filter(proof => {
      const at = Date.parse(proof.timestamp);
      const owner = this.calls.get(proof.toolCallId);
      return at > (previous.endedAt ?? previous.startedAt) && at <= event.at && owner?.name === 'send_message' &&
        !owner.taskId && !['failed', 'cancelled'].includes(owner.call.status) && owner.call.rawInput.Recipient === child.id &&
        owner.digest === proof.inputDigest && proof.stepIndex > owner.afterStep;
    });
    if (matches.length !== 1) return null;
    const proof = matches[0];
    return { proof, owner: this.calls.get(proof.toolCallId) };
  }

  #operations(task, child, nextStart) {
    if (terminal(task.status)) return;
    const afterStep = task.operationStep ?? -1;
    for (const { stepIndex, ...operation } of child.operations ?? []) {
      if (stepIndex <= afterStep) continue;
      if (nextStart && (Number.isSafeInteger(nextStart.initialNumSteps)
        ? stepIndex >= nextStart.initialNumSteps
        : Date.parse(operation.at) >= Math.floor(nextStart.at / 1000) * 1000)) continue;
      if (task.laterRun && !Number.isSafeInteger(task.hookStart?.initialNumSteps) &&
        Date.parse(operation.at) <= Math.floor(task.startedAt / 1000) * 1000) continue;
      this.publish(task, { kind: 'subagent', create: false, operation, latestActivity: operation.tool });
      task.operationStep = stepIndex;
    }
  }

  #endChild(task, status, at, result) {
    if (terminal(task.status)) return;
    task.endedAt = at;
    this.publish(task, { status, ...(typeof result === 'string' ? { result } : {}) }, at);
  }

  #advanceChild(child, record, idleMessages) {
    const events = this.lifecycleEvents(child.id).filter(event => event.sequence > record.sequence);
    const idle = (task, before = Infinity) => idleMessages.find(message => {
      const at = Date.parse(message.timestamp);
      return (task.laterRun ? at > task.startedAt : at >= task.startedAt) && at < before;
    });
    const finishIdle = (task, receipt, nextStart) => {
      if (!receipt) return;
      if (task.awaitingIdleUntil && task.status === 'completed') {
        task.awaitingIdleUntil = null;
        if (typeof receipt.result === 'string') this.emit({ threadId: this.threadId, turnId: task.turn.id, id: task.id,
          task: { create: false, result: receipt.result } });
        return;
      }
      this.#operations(task, child, nextStart);
      this.#endChild(task, 'completed', Date.parse(receipt.timestamp), receipt.result);
    };

    for (const [position, event] of events.entries()) {
      record.sequence = event.sequence;
      let task = record.task;
      if (event.at < task.startedAt) continue;
      if (event.type === 'start' && event.invocationNum === 0) {
        finishIdle(task, idle(task, event.at), event);
        if (terminal(task.status)) {
          if (event.at <= task.endedAt) continue;
          const wake = this.#wakeOwner(child, event, task);
          const id = child.id + '/run-' + (wake?.proof.id ?? randomUUID());
          const owner = wake?.owner ?? { turn: { id, active: false }, call: { id, rawInput: {} } };
          const next = this.start(id, owner, { kind: 'subagent', stepIndex: wake?.proof.stepIndex,
            startedAt: new Date(event.at).toISOString(), agentLabel: child.typeName, title: child.role });
          if (!next) continue;
          next.laterRun = true;
          next.operationStep = Number.isSafeInteger(event.initialNumSteps) ? event.initialNumSteps - 1 : task.operationStep;
          record.task = next;
          task = next;
        } else if ((task.hookStart && !task.continues) || task.ambiguousStart) {
          // A new zero without a confirmed end could be a continued or interrupted
          // execution. A later Stop cannot close the earlier run on that evidence.
          task.hookStart = null;
          task.ambiguousStart = true;
          continue;
        }
        task.hookStart = event;
        task.continues = false;
      }
      if (event.type !== 'stop' || !task.hookStart || terminal(task.status) ||
        event.at < task.hookStart.at) continue;
      if (event.fullyIdle !== true || task.hookStart.competingStop || event.competingStop || event.continuationActive) {
        task.continues = true;
        continue;
      }
      const reason = event.terminationReason?.toUpperCase();
      if (!normalStop.has(reason) && !failedStop.has(reason)) continue;
      const nextStart = events.slice(position + 1).find(item => item.type === 'start' && item.invocationNum === 0);
      const receipt = idle(task, nextStart?.at);
      this.#operations(task, child, nextStart);
      this.#endChild(task, normalStop.has(reason) ? 'completed' : 'failed', event.at, receipt?.result);
      if (!receipt && task.status === 'completed') task.awaitingIdleUntil = Date.now() + 2 * this.pollMs;
    }
    const task = record.task;
    this.#operations(task, child);
    finishIdle(task, idle(task));
    if (child.state === 'SUBAGENT_STATE_KILLED') this.#endChild(task, 'cancelled', Date.now(), msg('原生子代理已终止', 'Native subagent terminated'));
  }

  start(id, owner, { kind, stepIndex, startedAt = null, agentLabel = null, title = null }) {
    if (this.tasks.has(id)) return this.tasks.get(id);
    if (owner.taskId && owner.taskId !== id) return null;
    if (this.tasks.size >= LIMIT) {
      const stale = [...this.tasks].find(([, task]) => terminal(task.status));
      if (!stale) return null;
      this.tasks.delete(stale[0]);
      for (const [child, record] of this.children) if (record.task === stale[1]) this.children.delete(child);
    }
    owner.taskId = id;
    const task = { id, turn: owner.turn, callId: owner.call.id, kind, stepIndex,
      startedAt: startedAt ? Date.parse(startedAt) : owner.observedAt, status: 'running' };
    this.tasks.set(id, task);
    this.publish(task, { kind, status: 'running', ...(title ? { title } : kind === 'command'
      ? (owner.call.rawInput.toolSummary ? { title: owner.call.rawInput.toolSummary } : { title: msg('后台命令', 'Background command'), titleKey: 'background_command' })
      : (owner.call.rawInput.Role ? { title: owner.call.rawInput.Role } : { title: msg('后台子代理', 'Background subagent'), titleKey: 'background_subagent' })),
      ...(agentLabel ? { agentLabel } : {}),
      ...(kind === 'command' ? { detail: owner.call.rawInput.CommandLine } : {}) },
    kind === 'subagent' ? task.startedAt : undefined);
    return task;
  }

  async refresh() {
    if (this.pending) return this.pending;
    if (this.closed || !this.enabled || !this.isCurrent()) return;
    const epoch = this.epoch;
    const run = async () => {
      let snapshot;
      try {
        snapshot = await this.read({ home: this.home, sessionId: this.threadId,
          operationAfterStep: child => this.#operationAfterStep(child) });
      }
      catch { return; }
      if (!snapshot?.available || this.closed || !this.enabled || this.epoch !== epoch || !this.isCurrent()) return;
      const steps = [...snapshot.steps].sort((a, b) => a.stepIndex - b.stepIndex);
      for (const step of steps) this.frontier = Math.max(this.frontier, step.stepIndex);
      let planner = null;
      for (const step of steps) {
        if (step.type === 'PLANNER_RESPONSE') { planner = step; continue; }
        if (!step.taskId || !planner || step.source !== 'MODEL' || step.type !== 'GENERIC') continue;
        if (this.tasks.has(step.taskId)) continue;
        // ACP updates can lag the transcript. Resolve the step against the whole
        // batch first, or the first observed sibling can steal another task's ID.
        const commands = planner.toolCalls.filter(call => call.name === 'run_command');
        const candidates = commands.length === 1 ? commands : commands.filter(call =>
          step.taskDescriptionLine && typeof call.rawInput?.CommandLine === 'string' &&
          call.rawInput.CommandLine.split(/\r?\n/, 1)[0] === step.taskDescriptionLine);
        if (candidates.length !== 1) continue;
        const matches = [...this.calls.values()].filter(owner => owner.name === 'run_command' && !owner.taskId && owner.digest === candidates[0].inputDigest
          && step.stepIndex > owner.afterStep
          && !['failed', 'cancelled'].includes(owner.call.status));
        // Repeated identical requests are ambiguous until a completion supplies the exact call ID.
        if (matches.length === 1) this.start(step.taskId, matches[0], { kind: 'command', stepIndex: step.stepIndex, startedAt: step.createdAt });
      }
      const messages = [...snapshot.messages].sort((a, b) => Date.parse(a.timestamp) - Date.parse(b.timestamp));
      for (const child of snapshot.subagents) {
        let record = this.children.get(child.id);
        if (!record) {
          const owner = this.#childOwner(child);
          if (!owner) continue;
          const proof = child.origin;
          const task = this.start(child.id, owner, { kind: 'subagent', stepIndex: proof.stepIndex,
            startedAt: proof.timestamp, agentLabel: child.typeName, title: child.role });
          if (!task || task.callId !== owner.call.id) continue;
          record = { task, sequence: 0 };
          this.children.set(child.id, record);
        }
        this.#advanceChild(child, record, messages.filter(message => message.kind === 'subagent' && message.subagentId === child.id));
      }
      for (const message of messages) {
        if (message.kind === 'command') {
          const owner = this.calls.get(message.toolCallId);
          if (!owner || owner.name !== 'run_command' || owner.digest !== message.inputDigest) continue;
          if (message.stepIndex <= owner.afterStep) continue;
          const task = this.tasks.get(message.taskId) ?? this.start(message.taskId, owner,
            { kind: 'command', stepIndex: message.stepIndex });
          if (!task || task.callId !== message.toolCallId || task.stepIndex !== message.stepIndex) continue;
          this.publish(task, { status: message.status, result: message.result,
            ...(message.resultKey ? { resultKey: message.resultKey } : {}),
            ...(message.resultTruncated ? { resultTruncated: true } : {}),
            ...(Number.isSafeInteger(message.exitCode) ? { exitCode: message.exitCode } : {}) });
        }
      }
    };
    // Observation must never fail a chat turn or convert an I/O/format error
    // into a successful task. Preserve the last confirmed state instead.
    this.pending = run().catch(() => {}).finally(() => { this.pending = null; });
    await this.pending;
    this.schedule();
  }

  close() {
    this.closed = true;
    clearTimeout(this.timer); this.timer = null;
    this.#disarmWatch();
    this.calls.clear(); this.tasks.clear(); this.children.clear();
  }
}
