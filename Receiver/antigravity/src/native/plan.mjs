// Only completed ACP diffs prove the saved task artifact's full contents.
// Requested Content, previews and result prose are never a plan source.
import path from 'node:path';

const MAX_BYTES = 64 * 1024;
const MAX_TASKS = 50;
const MAX_TEXT = 500;
const record = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const controls = /[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f-\u009f]/;
const statuses = { ' ': 'pending', '/': 'in_progress', x: 'completed', X: 'completed' };
const shellOrMcpFields = ['ServerName', 'ToolName', 'serverName', 'toolName', 'command', 'cmd', 'CommandLine'];

function parseTasks(markdown, redact) {
  if (typeof markdown !== 'string' || !markdown.isWellFormed()
    || Buffer.byteLength(markdown, 'utf8') > MAX_BYTES || controls.test(markdown)) return null;
  if (!markdown.trim()) return [];
  const tasks = [];
  let fence = null;
  for (const line of markdown.split(/\r?\n/)) {
    const marker = /^\s*(`{3,}|~{3,})(.*)$/.exec(line);
    if (fence) {
      if (marker && marker[1][0] === fence.character && marker[1].length >= fence.length && !marker[2].trim()) fence = null;
      continue;
    }
    if (marker) {
      fence = { character: marker[1][0], length: marker[1].length };
      continue;
    }
    const task = /^\s*(?:[-+*]|\d+[.)])\s+\[([ /xX])\]\s+(.+?)\s*$/.exec(line);
    if (!task) {
      // An invalid checkbox is not an instruction to drop that entry.
      if (/^\s*(?:[-+*]|\d+[.)])\s+\[/.test(line)) return null;
      continue;
    }
    const source = task[2].trim();
    if (!source || source.length > MAX_TEXT || tasks.length >= MAX_TASKS) return null;
    const text = redact(source);
    if (typeof text !== 'string' || !text.trim() || !text.isWellFormed()
      || text.length > MAX_TEXT || controls.test(text)) return null;
    tasks.push({ text: text.trim(), status: statuses[task[1]] });
  }
  // A partial fenced block or a nonempty document without tasks is not a clear.
  return fence || !tasks.length ? null : tasks;
}

export class AntigravityPlan {
  #path = null;
  #signature = null;
  #redact;

  constructor({ home, threadId, redact = text => text } = {}) {
    this.#redact = redact;
    if (typeof home === 'string' && path.isAbsolute(home) && !home.includes('\0')
      && typeof threadId === 'string' && /^[a-zA-Z0-9_-]{1,200}$/.test(threadId)) {
      this.#path = path.join(home, '.gemini', 'antigravity-cli', 'brain', threadId, 'task.md');
    }
  }

  /** Changed full plan, [] for a verified clear, or null for no verified change. */
  apply(call, status, update) {
    if (!this.#path || !record(call) || call.kind !== 'edit' || status !== 'completed'
      || !record(update) || update.status !== 'completed' || !Array.isArray(update.content)) return null;
    if (record(call.rawInput) && shellOrMcpFields.some(key => Object.hasOwn(call.rawInput, key))) return null;
    const diffs = update.content.filter(item => item?.type === 'diff' && typeof item.path === 'string'
      && path.isAbsolute(item.path) && item.path === this.#path);
    // More than one snapshot of the same artifact in one update is ambiguous.
    if (diffs.length !== 1) return null;
    const plan = parseTasks(diffs[0].newText, this.#redact);
    if (plan === null) return null;
    const signature = JSON.stringify(plan);
    if (signature === this.#signature) return null;
    this.#signature = signature;
    return plan;
  }
}
