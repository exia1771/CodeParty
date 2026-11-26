// Project only successful structured native tool results. Tool-result prose,
// requested values and hook-modifiable inputs are not evidence of saved state.
const MAX_TASKS = 500;
const MAX_TEXT = 500;
const statuses = new Set(['pending', 'in_progress', 'completed']);
const record = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const identifier = value => typeof value === 'string' && value.length > 0 && value.length <= 256
  && value.isWellFormed() && !/[\u0000-\u0020\u007f-\u009f]/.test(value);
const subject = value => typeof value === 'string' && value.isWellFormed() && value.trim()
  ? value.replace(/[\u0000-\u0020\u007f-\u009f]+/g, ' ').trim().slice(0, MAX_TEXT).toWellFormed() : null;

function taskOf(value) {
  if (!record(value) || !identifier(value.id) || !statuses.has(value.status)) return null;
  const text = subject(value.subject);
  return text ? { id: value.id, text, status: value.status } : null;
}

export class ClaudePlan {
  #tasks = new Map();
  #mode = null;

  reset() { this.#tasks.clear(); this.#mode = null; }

  #view() { return [...this.#tasks.values()].map(({ text, status }) => ({ text, status })); }

  /** Returns a changed complete plan, [] to clear it, or null for no verified change. */
  apply(name, input, output) {
    if (!record(output)) return null;
    const before = JSON.stringify(this.#view());
    if (name === 'TodoWrite') {
      if (!Array.isArray(output.oldTodos) || !Array.isArray(output.newTodos)
        || output.newTodos.length > MAX_TASKS) return null;
      const next = new Map();
      for (const [index, todo] of output.newTodos.entries()) {
        const text = subject(todo?.content);
        if (!text || !statuses.has(todo?.status)) return null;
        next.set(`todo:${index}`, { text, status: todo.status });
      }
      this.#tasks = next;
      this.#mode = 'todo';
    } else if (name === 'TaskList') {
      if (!Array.isArray(output.tasks) || output.tasks.length > MAX_TASKS) return null;
      const next = new Map();
      for (const raw of output.tasks) {
        const task = taskOf(raw);
        if (!task || next.has(task.id)) return null;
        next.set(task.id, { text: task.text, status: task.status });
      }
      this.#tasks = next;
      this.#mode = 'tasks';
    } else if (name === 'TaskCreate') {
      if (!record(output.task) || !identifier(output.task.id)) return null;
      const text = subject(output.task.subject);
      if (!text) return null;
      const next = this.#mode === 'tasks' ? new Map(this.#tasks) : new Map();
      if (!next.has(output.task.id) && next.size >= MAX_TASKS) return null;
      // Replayed creation cannot undo a later verified status update.
      if (!next.has(output.task.id)) next.set(output.task.id, { text, status: 'pending' });
      this.#tasks = next;
      this.#mode = 'tasks';
    } else if (name === 'TaskGet') {
      if (!identifier(input?.taskId)) return null;
      if (output.task === null) {
        // A missing result does not identify the actual lookup target after
        // hooks. Only a full list or explicit update can prove removal.
        return null;
      } else {
        const task = taskOf(output.task);
        if (!task || task.id !== input.taskId) return null;
        const next = this.#mode === 'tasks' ? new Map(this.#tasks) : new Map();
        if (!next.has(task.id) && next.size >= MAX_TASKS) return null;
        next.set(task.id, { text: task.text, status: task.status });
        this.#tasks = next;
        this.#mode = 'tasks';
      }
    } else if (name === 'TaskUpdate') {
      if (this.#mode !== 'tasks' || output.success !== true || !identifier(input?.taskId)
        || output.taskId !== input.taskId || !this.#tasks.has(output.taskId)
        || !Array.isArray(output.updatedFields) || output.updatedFields.length > 64
        || output.updatedFields.some(field => !identifier(field)) || output.error !== undefined) return null;
      const change = output.statusChange;
      if (change !== undefined && (!record(change) || !statuses.has(change.from)
        || (!statuses.has(change.to) && change.to !== 'deleted'))) return null;
      if (change?.to === 'deleted' || output.updatedFields.includes('deleted')) this.#tasks.delete(output.taskId);
      else if (change && output.updatedFields.includes('status')) {
        this.#tasks.set(output.taskId, { ...this.#tasks.get(output.taskId), status: change.to });
      }
      // TaskUpdateOutput omits the actual saved subject. A hook can rewrite
      // input.subject, so wait for TaskGet/List rather than guessing a rename.
    } else return null;
    const plan = this.#view();
    return JSON.stringify(plan) === before ? null : plan;
  }
}
