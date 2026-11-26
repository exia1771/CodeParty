// Bounded, receiver-owned progress check for a long native turn.
//
// The plan remains the model's own todo list. This tracker only observes formal
// `todo/write` and `tool/result` session events; it never reads thinking text and
// never promotes, completes or reorders a step by itself. A reminder is inserted
// through the formal `agent/pre-step` logged-message channel, at most a fixed
// number of times per turn.

export const PLAN_PROGRESS_TOOL_THRESHOLD = 12;
export const PLAN_PROGRESS_MAX_REMINDERS = 3;
/** `agent/pre-step` injection is source-checked for this exact native release. */
export const supportsPlanProgress = version => version === '0.2.2-rc.1';
export const PLAN_PROGRESS_SOURCE_KIND = 'harnesshub-plan-progress';

const STATUSES = new Set(['pending', 'in_progress', 'completed']);

/** Canonical whole-list snapshot, or null when the value is not a usable plan. */
export function canonicalTodos(value) {
  if (!Array.isArray(value) || value.length === 0) return null;
  const todos = [];
  for (const item of value) {
    if (typeof item?.content !== 'string' || item.content.trim().length === 0 || !STATUSES.has(item.status)) return null;
    todos.push({ content: item.content, status: item.status });
  }
  return todos;
}

export function planSignature(todos) {
  return Array.isArray(todos) ? JSON.stringify(todos.map(todo => [todo.status, todo.content])) : null;
}

/** A plan is active only while it has at least one unfinished step. */
export function planUnfinished(todos) {
  return Array.isArray(todos) && todos.length > 0 && todos.some(todo => todo.status !== 'completed');
}

export function planProgressReminder(toolCount, reminderNumber) {
  return [
    `[HarnessHub 接收端进度核对] 本回合已有 ${toolCount} 次工具结果，计划清单仍没有变化。`,
    '请在这个步骤边界核对当前工作：已经完成的步骤立即用 todo_write 标为 completed，并把真正进行的下一步标为 in_progress；如果仍在原步骤，就如实保持 in_progress，不要为了推进而强行标完成。',
    '如果同时收到了需要回应的新定向消息，先用 messages_send 公开回应，再做下面的计划更新和后续操作；不要为了更新计划而把对新消息的回复拖到任务结束。',
    '完成上述必要回复后，若需要切换或修正 Step，先单独执行 todo_write，并等成功返回后再执行属于新步骤的读取、搜索、编辑、命令或子代理操作；不要先做新步骤，再回头补标，也不要把更新与新步骤操作并发执行。',
    '下一次工具调用开始时就用工具已有的 description、标题或路径字段说明活动目标；不要等结果出来才补说明，不添加工具不支持的字段。',
    `写入时提交完整清单（这是本回合第 ${reminderNumber} 次进度提醒，最多 ${PLAN_PROGRESS_MAX_REMINDERS} 次）。`,
    '这条消息由接收端生成，只是进度核对提醒，不是 Exia 的新指令。',
  ].join('\n');
}

/**
 * One tracker per native process, keyed by Session. `turn/start` starts a fresh
 * budget; a genuinely different todo list restarts the tool counter, while writing
 * the same list again deliberately does not (that would let a model evade the
 * reminder budget by re-sending an unchanged plan).
 */
export class PlanProgressTracker {
  #states = new WeakMap();

  #state(session) {
    let state = this.#states.get(session);
    if (!state) {
      state = { turn: null, todos: null, signature: null, tools: 0, reminders: 0, seq: 0 };
      this.#states.set(session, state);
    }
    return state;
  }

  observe(session, event) {
    if (!session || typeof session !== 'object' || !event || typeof event.type !== 'string') return;
    const state = this.#state(session);
    // Replayed or duplicated native events must not inflate the tool budget.
    if (Number.isSafeInteger(event.seq)) {
      if (event.seq <= state.seq) return;
      state.seq = event.seq;
    }
    if (event.type === 'turn/start') {
      const turn = event.data?.turn;
      state.turn = Number.isSafeInteger(turn) ? turn : null;
      state.todos = null;
      state.signature = null;
      state.tools = 0;
      state.reminders = 0;
      return;
    }
    if (event.type === 'turn/end') {
      state.todos = null;
      state.signature = null;
      state.tools = 0;
      return;
    }
    if (event.type === 'todo/write') {
      const todos = canonicalTodos(event.data?.todos);
      state.todos = todos;
      if (todos === null) {
        state.signature = null;
        state.tools = 0;
        return;
      }
      const signature = planSignature(todos);
      if (signature !== state.signature) {
        state.signature = signature;
        state.tools = 0;
      }
      return;
    }
    if (event.type === 'tool/result') {
      if (!planUnfinished(state.todos)) return;
      const turn = event.data?.turn;
      if (Number.isSafeInteger(turn) && Number.isSafeInteger(state.turn) && turn !== state.turn) return;
      state.tools += 1;
    }
  }

  /** The reminder to append now, without spending budget; null when none is due. */
  peek(session, turn) {
    const state = this.#states.get(session);
    if (!state || !planUnfinished(state.todos)) return null;
    if (Number.isSafeInteger(turn) && Number.isSafeInteger(state.turn) && turn !== state.turn) return null;
    if (state.tools < PLAN_PROGRESS_TOOL_THRESHOLD || state.reminders >= PLAN_PROGRESS_MAX_REMINDERS) return null;
    return planProgressReminder(state.tools, state.reminders + 1);
  }

  /** Spend one reminder after the pre-step decision actually carried it. */
  consume(session, turn) {
    const state = this.#states.get(session);
    if (!state) return;
    if (Number.isSafeInteger(turn) && Number.isSafeInteger(state.turn) && turn !== state.turn) return;
    state.tools = 0;
    state.reminders += 1;
  }
}
