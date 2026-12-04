// Projects ACP plan updates and MiniMax Code native `todowrite` calls into WorkLog plan snapshots.

const CONTROL = /[\u0000-\u001f\u007f-\u009f]/g;
const MAX_ITEMS = 50;
const MAX_LABEL = 500;

function mapStatus(raw) {
  const value = String(raw ?? '').toLowerCase();
  if (value === 'completed' || value === 'done') return 'completed';
  if (value === 'in_progress' || value === 'running' || value === 'active') return 'in_progress';
  return 'pending';
}

function cleanLabel(raw) {
  if (typeof raw !== 'string') return '';
  return raw.replace(CONTROL, ' ').replace(/\s+/g, ' ').trim().slice(0, MAX_LABEL);
}

/** Extracts plan entries from an ACP `plan` notification update. */
export function projectAcpPlan(update) {
  const entries = update?.entries;
  if (!Array.isArray(entries)) return null;
  const items = [];
  for (const entry of entries) {
    const label = cleanLabel(entry?.content ?? entry?.title ?? entry?.label);
    if (!label) continue;
    items.push({ label, status: mapStatus(entry?.status) });
    if (items.length >= MAX_ITEMS) break;
  }
  return items.length ? { items } : null;
}

/** Extracts plan entries from MiniMax Code's `todowrite` tool_call / tool_call_update. */
export function projectTodoWrite(update) {
  const toolName = String(update?._meta?.toolName ?? update?.name ?? update?.title ?? '').toLowerCase();
  const todos = update?.rawInput?.todos ?? update?.rawOutput?.todos;
  if (toolName !== 'todowrite' && !Array.isArray(todos)) return null;
  if (!Array.isArray(todos)) return null;
  const items = [];
  for (const todo of todos) {
    const label = cleanLabel(todo?.content ?? todo?.title ?? todo?.subject);
    if (!label) continue;
    items.push({ label, status: mapStatus(todo?.status) });
    if (items.length >= MAX_ITEMS) break;
  }
  return { items };
}
