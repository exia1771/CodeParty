// Claude Code native runtime for the shared receiver connector (codex-app-server/src/connector.mjs).
// Same interface and events as the Codex NativeRuntime; driven through the Claude Agent SDK.
// One SDK query (one Claude Code process) per route thread, in streaming-input mode; the thread id
// is the Claude session id. Prompts, replies, tool input/output and thinking never leave this
// module except as the display projections below (commands, paths, titles), and are never logged.
import { EventEmitter } from 'node:events';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, stat } from 'node:fs/promises';
import { isAbsolute, join, relative, sep } from 'node:path';
import { msg } from '../../../common/locale.mjs';
import { backgroundOperation, countTextLines } from '../../../common/work-log.mjs';
import { collectSecretValues, secretRedactor } from '../../../common/secret-redaction.mjs';
import { extensionFault, selectExtensions } from '../../../common/extensions.mjs';
import { startPromptTiming } from '../../../common/prompt-timing.mjs';
import { ClaudeExtensions } from './extensions.mjs';
import { ClaudeLiveActivity } from './live-activity.mjs';
import { claudeQuotaSnapshot } from '../quotas.mjs';
import { ClaudePlan } from './plan.mjs';

const INIT_TIMEOUT = 60_000;
const CLOSE_TIMEOUT = 10_000;
const USAGE_TIMEOUT = 15_000;
const TASK_OUTPUT_TIMEOUT = 1_500;
const MAX_NATIVE_TASK_OUTPUT = 8 * 1024;
const STEER_TIMEOUT = 5_000;
const PERMISSION_READBACK_TIMEOUT = 1000;
const PERMISSION_CHANGE_TIMEOUT = 5000;
const STEERS_PER_TURN = 32;
const BACKGROUND_REASON_TTL_MS = 10 * 60_000;
const APPROVAL_REASONS = new Set(['approval_requested', 'approved', 'permission_denied', 'approval_cancelled',
  'session_unavailable', 'session_changed', 'session_closed', 'session_suspended', 'receiver_stopped', 'lease_expired',
  'permission_revoked', 'native_request_expired', 'native_request_aborted', 'operation_changed', 'user_stop',
  'approval_timeout', 'approval_closed', 'user_rejected', 'review_unavailable', 'review_too_long',
  'approval_validation_failed', 'approval_failed', 'parent_turn_completed', 'process_exited', 'new_file_exists', 'no_active_action']);
const approvalReason = (value, fallback) => APPROVAL_REASONS.has(value) ? value : fallback;
// Image types Claude accepts as base64 image blocks.
const IMAGE_TYPES = new Set(['image/png', 'image/jpeg', 'image/gif', 'image/webp']);

const nonEmptyText = value => typeof value === 'string' && value.length > 0 ? value : null;

function streamProgressKind(event) {
  if (event?.type === 'content_block_start' && event.content_block?.type === 'tool_use')
    return nonEmptyText(event.content_block.id) ? 'tool' : null;
  if (event?.type !== 'content_block_delta') return null;
  if (event.delta?.type === 'text_delta') return nonEmptyText(event.delta.text) ? 'reply' : null;
  if (event.delta?.type === 'thinking_delta') return nonEmptyText(event.delta.thinking) ? 'reasoning' : null;
  return null;
}

function promptContent(text, images) {
  const pictures = Array.isArray(images)
    ? images.filter(image => IMAGE_TYPES.has(image?.mediaType) && Buffer.isBuffer(image.bytes) && image.bytes.length > 0)
    : [];
  return pictures.length === 0 ? text : [{ type: 'text', text },
    ...pictures.map(image => ({ type: 'image', source: { type: 'base64', media_type: image.mediaType, data: image.bytes.toString('base64') } }))];
}

// Experimental in the Agent SDK (0.3.319); a missing method means no quota source, never a failure.
const USAGE_METHOD = 'usage_EXPERIMENTAL_MAY_CHANGE_DO_NOT_RELY_ON_THIS_API_YET';
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const INLINE_APPROVAL_CREDENTIAL = /(?:bearer\s+(?!\[redacted\])\S+|(?:token|password|secret|api[_-]?key)\s*[=:]\s*(?!["']?\[redacted\])\S+)/i;
const redactApprovalPatterns = secretRedactor();
import { LOCAL_SERVER_NAME, claudeAttachmentServer, attachmentEnvForChild,
  createAttachmentPermissionState, setAttachmentPermissionMode } from '../../../common/local-attachments.mjs';

const HUB_SERVER = 'harnesshub';
const HUB_TOKEN_VAR = 'HARNESSHUB_CLAUDE_TOKEN';
const SEND_TOOL = `mcp__${HUB_SERVER}__messages_send`;
// Hub action fields (harness-interactions.md §2): parameters_summary at most 4000 characters.
const MAX_DIFF = 4000;
// "Remember for this session" (§13): only an exact-command rule held in the Claude Code process,
// never Claude's own suggestions (prefix rules saved to local settings / acceptEdits for the session).
const MAX_SESSION_COMMAND = 800;
// Hub session permission modes (acp-participation session_permission_modes) → Claude permission modes.
// The Hub mode names stay unchanged: approval strategy is a separate native setting.
const PERMISSION_MODES = { workspace_write: 'auto', full_access: 'bypassPermissions' };
const NATIVE_PERMISSION_MODES = new Set(['default', 'auto', 'acceptEdits', 'bypassPermissions', 'plan', 'dontAsk']);
const AUTO_FALLBACK_TEXT = {
  get model_unsupported() { return msg('当前模型不支持自动审批', 'Current model does not support auto-approval'); },
  get auto_control_unavailable() { return msg('原生自动审批未能启用', 'Native auto-approval could not be enabled'); },
  get native_fallback() { return msg('原生会话已回到手动模式', 'Native session fell back to manual mode'); },
  get native_mode_changed() { return msg('原生会话已切换到其他权限模式', 'Native session switched to another permission mode'); },
};
const EDIT_TOOLS = new Set(['Edit', 'Write', 'MultiEdit', 'NotebookEdit']);
const METRIC_KINDS = { Bash: 'shell', BashOutput: 'shell', KillShell: 'shell', Edit: 'file_write', Write: 'file_write',
  MultiEdit: 'file_write', NotebookEdit: 'file_write', Read: 'file_read', NotebookRead: 'file_read', Glob: 'search',
  Grep: 'search', WebFetch: 'network', WebSearch: 'network', Task: 'delegate', Agent: 'delegate' };
const PLAN_STATUSES = { pending: 'pending', in_progress: 'in_progress', completed: 'completed' };
const PLAN_TOOLS = new Set(['TodoWrite', 'TaskCreate', 'TaskUpdate', 'TaskList', 'TaskGet']);
// Background tasks (receiver-background-tasks.md) from the SDK's system task_* messages (0.3.319).
const TASK_KINDS = { local_agent: 'subagent', local_bash: 'command' };
const TASK_STATUSES = { pending: 'running', running: 'running', paused: 'running', completed: 'completed', failed: 'failed', killed: 'cancelled', stopped: 'cancelled' };
const NOTIFIED_STATUSES = { completed: 'completed', failed: 'failed', stopped: 'cancelled', killed: 'cancelled' };
const MAX_TASKS = 500;
const LIVE_END = { completed: 'completed', failed: 'failed', interrupted: 'cancelled' };
// SDKAssistantMessageError / api_retry error → the connector's turn-error kinds.
const LIMITED = new Set(['rate_limit', 'overloaded', 'billing_error']);
const AUTH = new Set(['authentication_failed', 'oauth_org_not_allowed', 'account_on_hold', 'verification_required', 'cloud_credential_error']);
const TRANSIENT = new Set(['rate_limit', 'overloaded', 'server_error']);
const TRANSIENT_HTTP = new Set([500, 502, 503, 504, 529]);
const text = value => (typeof value === 'string' && value.length > 0 ? value : null);
const count = value => (Number.isSafeInteger(value) && value >= 0 ? value : null);
const nativeError = (code, message, extra = {}) => Object.assign(new Error(message), { code, ...extra });

/**
 * Appended to Claude Code's own system prompt for every route session: its final answer is
 * invisible, the Hub MCP tools are how it speaks (same contract as the Codex receiver).
 */
export const CHANNEL_INSTRUCTIONS = [
  '你在 HarnessHub 里替一位好友发言。这个会话里的最终回答和过程说明不会显示给任何人。',
  '让别人看到回复时，调用 harnesshub 的 messages_send 工具（payload 是 JSON 对象：membership_id、client_message_id、body，回复时加 parent_message_id）；需要用户选择或确认时，也可以用 interactions_create 发布公开卡片，不要用 AskUserQuestion。',
  '需要公开回应时，先发布消息或卡片，再结束这一轮；不需要回应时不要调用写工具，最终回答留空。',
  '多步骤工作开始前，先用 ToolSearch 发现 TaskCreate、TaskUpdate、TaskList、TaskGet；恢复会话或已有清单时先用 TaskList 核对，再创建缺少的步骤；旧版只有 TodoWrite 时使用它。计划工具不可用时如实说明，不要用正文冒充工具调用。',
  '用原生任务清单记录进度：开始每一步前用 TaskUpdate 标为 in_progress，完成后立即标为 completed；不要全部工作结束后才一次性补标。只有原生工具成功的状态才会显示为 Step；简单问答或一步操作不必建清单。',
  '有相互独立且值得并行的子工作时，优先用 Agent（旧名 Task）启动子代理；需要它在当前回合之外继续执行时设 run_in_background: true。委派时说明目标、文件范围和验收方式，避免并行修改相同文件，自己继续能独立推进的工作。',
  '耗时命令可用 Bash 的 run_in_background: true。交付前核实相关的原生结果。',
  '后台任务结束时自动开始的通知回合里不要调用任何工具（会被拒绝），直接结束；所有后台任务结束后 HarnessHub 会另开一轮，届时再核实并公开结果。',
].join('\n');

function deferred() {
  let resolve, reject;
  const promise = new Promise((yes, no) => { resolve = yes; reject = no; });
  promise.catch(() => {});
  return { promise, resolve, reject };
}

async function bounded(promise, timeoutMs, message, code = 'TIMEOUT') {
  let timer;
  try {
    return await Promise.race([promise, new Promise((_, reject) => {
      timer = setTimeout(() => reject(nativeError(code, message)), timeoutMs);
    })]);
  } finally { clearTimeout(timer); }
}

/** Streaming input for one SDK query: user messages are pushed, the query reads them in order. */
class InputQueue {
  #items = [];
  #waiting = null;
  #ended = false;
  push(message) {
    if (this.#ended) throw nativeError('PEER_CLOSED', 'Claude input is closed');
    if (this.#waiting) { const wake = this.#waiting; this.#waiting = null; wake({ value: message, done: false }); }
    else this.#items.push(message);
  }
  end() {
    this.#ended = true;
    if (this.#waiting) { const wake = this.#waiting; this.#waiting = null; wake({ value: undefined, done: true }); }
  }
  [Symbol.asyncIterator]() {
    return { next: () => {
      if (this.#items.length) return Promise.resolve({ value: this.#items.shift(), done: false });
      if (this.#ended) return Promise.resolve({ value: undefined, done: true });
      return new Promise(resolve => { this.#waiting = resolve; });
    }, return: () => { this.end(); return Promise.resolve({ value: undefined, done: true }); } };
  }
}

/** Claude message usage → the connector's Codex-shaped counters (input includes cache reads and writes). */
export function usageCounters(usage) {
  if (!usage || typeof usage !== 'object') return null;
  const read = count(usage.cache_read_input_tokens), written = count(usage.cache_creation_input_tokens);
  const uncached = count(usage.input_tokens), output = count(usage.output_tokens);
  const input = uncached === null ? null : count(uncached + (read ?? 0) + (written ?? 0));
  return { inputTokens: input, outputTokens: output, cachedInputTokens: read, cacheWriteInputTokens: written,
    reasoningOutputTokens: null, totalTokens: input !== null && output !== null ? count(input + output) : null };
}

/**
 * Per-response counters for the request ledger. Unlike the turn total helper this never
 * turns a missing field into 0: a real 0 is reported, absence/invalid stays unknown, and
 * the inclusive input total exists only when all three components are evidenced.
 */
export function requestUsageCounters(usage) {
  const uncached = count(usage?.input_tokens);
  const cached = count(usage?.cache_read_input_tokens);
  const written = count(usage?.cache_creation_input_tokens);
  const output = count(usage?.output_tokens);
  return {
    input: uncached !== null && cached !== null && written !== null ? uncached + cached + written : null,
    output,
    cached,
    written,
    reasoning: null,
  };
}

// A later copy of an SDK response can fill in a missing counter. Keep the
// partial sum so that a corrected response can restore the session total.
function recordUsage(state, id, counters) {
  const previous = state.byId.get(id);
  state.byId.set(id, counters);
  const total = { reasoningOutputTokens: null };
  for (const key of ['inputTokens', 'outputTokens', 'cachedInputTokens', 'cacheWriteInputTokens', 'totalTokens']) {
    state.sum[key] += (counters[key] ?? 0) - (previous?.[key] ?? 0);
    state.missing[key] += Number(counters[key] === null) - Number(previous?.[key] === null);
    total[key] = state.missing[key] ? null : count(state.sum[key]);
  }
  state.total = total;
  state.last = counters;
}

const zeroCounters = () => ({ inputTokens: 0, outputTokens: 0, cachedInputTokens: 0, cacheWriteInputTokens: 0, reasoningOutputTokens: null, totalTokens: 0 });

/** Main-thread assistant usage of a stored session (one entry per API message id, the last copy wins). */
function storedUsage(messages = []) {
  const state = { byId: new Map(), sum: zeroCounters(), missing: zeroCounters(), total: zeroCounters(), last: null };
  for (const entry of messages ?? []) {
    if (entry?.type !== 'assistant' || entry.parent_tool_use_id || entry.error || entry.aborted === true) continue;
    const message = entry.message;
    const counters = usageCounters(message?.usage);
    if (counters) recordUsage(state, text(message.id) ?? entry.uuid, counters);
  }
  if (state.byId.size > 2000) state.byId = new Map([...state.byId].slice(-2000));
  return state;
}

export function sessionTotals(messages) { return storedUsage(messages).total; }

/**
 * Work-panel projection of a Claude tool call (receiver-work): commands, titles and paths for the
 * desktop only; tool output and file contents are dropped, edits leave as line counts.
 */
export function workItem(id, name, input, status = 'running') {
  const base = { id, status };
  const value = input && typeof input === 'object' ? input : {};
  if (name === 'Bash') return { ...base, kind: 'command', command: text(value.command) };
  if (EDIT_TOOLS.has(name)) {
    const path = text(value.file_path) ?? text(value.notebook_path);
    let lines = null;
    if (name === 'Edit') lines = { added: countTextLines(value.new_string ?? ''), removed: countTextLines(value.old_string ?? '') };
    else if (name === 'MultiEdit' && Array.isArray(value.edits)) lines = value.edits.reduce((sum, edit) => ({
      added: sum.added + countTextLines(edit?.new_string ?? ''), removed: sum.removed + countTextLines(edit?.old_string ?? '') }), { added: 0, removed: 0 });
    else if (name === 'Write') lines = { added: countTextLines(value.content ?? ''), removed: null };
    const changes = path ? [{ path, change: 'modified', lines }] : [];
    return { ...base, kind: 'edit', changes, paths: changes.map(change => change.path) };
  }
  if (name === 'Read' || name === 'NotebookRead') return { ...base, kind: 'read', title: null, paths: [text(value.file_path) ?? text(value.notebook_path)].filter(Boolean) };
  if (name === 'Glob' || name === 'Grep') return { ...base, kind: 'search', title: text(value.pattern), paths: [text(value.path)].filter(Boolean) };
  if (name === 'WebSearch') return { ...base, kind: 'search', title: text(value.query) };
  if (name === 'WebFetch') return { ...base, kind: 'fetch', title: text(value.url) };
  if (name.startsWith('mcp__')) return { ...base, kind: 'tool', title: name.slice(5).replace('__', '.') };
  // The native tool_use name proves a Skill invocation; the name/parameters of a
  // selected skill are not timeline metadata, nor is a mounted extension a use.
  if (name === 'Skill') return { ...base, kind: 'tool', title: name, skill: true };
  if (name === 'Task' || name === 'Agent') return { ...base, kind: 'tool', title: text(value.description) ?? name };
  return { ...base, kind: 'tool', title: name };
}

/** First non-empty line of a task description or prompt (at most 80 characters), or null. */
function firstLine(value) {
  const line = text(value)?.split(/\r?\n/).map(part => part.trim()).find(Boolean);
  if (!line) return null;
  return line.length > 80 ? `${line.slice(0, 79)}…` : line;
}

/** Explicit file targets of one helper tool call; no result means no change type or line counts. */
function helperOperationFiles(name, input) {
  const value = input && typeof input === 'object' ? input : {};
  const target = kind => {
    const filePath = name === 'NotebookRead' || name === 'NotebookEdit' ? value.notebook_path : value.file_path ?? value.path;
    return typeof filePath === 'string' && filePath.length > 0 ? [{ path: filePath, kind }] : [];
  };
  if (name === 'Read' || name === 'NotebookRead') return target('read');
  if (name === 'LS' || name === 'List') return target('list');
  if (name === 'Glob' || name === 'Grep') {
    return typeof value.path === 'string' && value.path.length > 0 ? [{ path: value.path, kind: 'search' }] : [];
  }
  if (EDIT_TOOLS.has(name)) return target('modified');
  return [];
}

/** A work item as one background task's latest activity line. */
function activityTitle(item) {
  if (item.title) return item.title;
  if (item.command) return item.command;
  const first = Array.isArray(item.paths) ? item.paths.find(Boolean) : null;
  return first ? `${item.kind} ${first}` : item.kind;
}

/** TodoWrite input → the Hub task list (receiver-work plan), or null. */
export function planOf(input) {
  if (!Array.isArray(input?.todos)) return null;
  return input.todos.map(todo => ({ text: text(todo?.content), status: PLAN_STATUSES[todo?.status] ?? 'pending' }));
}

function errorKind(error, status) {
  if (AUTH.has(error) || status === 401) return 'auth';
  if (LIMITED.has(error) || status === 429) return 'limited';
  if (error === 'server_error' || status === null || TRANSIENT_HTTP.has(status)) return 'network';
  return 'other';
}

export class NativeRuntime extends EventEmitter {
  /**
   * `home` is the receiver-owned directory; `followedHome`, when set, is Claude's native profile.
   * `executable: null` uses the SDK binary. `scrubEnv` lists receiver variables kept from Claude.
   */
  constructor({ executable = null, home, followedHome = null, workspace, model = null, reasoningEffort = null, token, hubUrl, log,
    extensions = [], scrubEnv = [], sdk = null, windows = null, stateDir = null, cacheDir = null, attachmentReadRoots = [], harnessAttachmentRoots = [],
    sandboxAutoAllow = false, workspaceApprovalMode = 'auto' } = {}) {
    super();
    if (!isAbsolute(home ?? '') || !isAbsolute(workspace ?? '') || (executable !== null && !isAbsolute(executable))) {
      throw nativeError('CLAUDE_UNSUPPORTED', 'Claude dedicated home, workspace and executable must be absolute');
    }
    if (followedHome !== null && (typeof followedHome !== 'string' || !isAbsolute(followedHome))) {
      throw nativeError('CONFIG_INVALID', 'The followed Claude Code configuration must be an absolute directory');
    }
    if (typeof token !== 'string' || !token || typeof hubUrl !== 'string') throw nativeError('CLAUDE_UNSUPPORTED', 'Claude Hub URL and token are required');
    if (!['auto', 'acceptEdits'].includes(workspaceApprovalMode)) throw nativeError('CLAUDE_UNSUPPORTED', 'Claude workspace approval mode is invalid');
    let url;
    try { url = new URL(hubUrl); } catch { throw nativeError('CLAUDE_UNSUPPORTED', 'Invalid Claude Hub URL'); }
    if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash) {
      throw nativeError('CLAUDE_UNSUPPORTED', 'Invalid Claude Hub URL');
    }
    // windows: always null; a Windows claude.exe is not supported by this receiver.
    this.options = { executable, home, followedHome, workspace, model, reasoningEffort, token, hubUrl: hubUrl.replace(/\/$/, ''),
      windows: null, stateDir, cacheDir, attachmentReadRoots, harnessAttachmentRoots, sandboxAutoAllow, workspaceApprovalMode: 'auto', extensionEnvNames: [] };
    this.extensions = new ClaudeExtensions(extensions);
    this.options.extensionEnvNames = this.extensions.envNames;
    void windows;
    this.log = log;
    if (workspaceApprovalMode !== 'auto')
      this.log?.warn?.('claude-legacy-approval-setting-ignored', { permission_mode: 'workspace_write' });
    this.sdk = sdk;
    this.scrubEnv = new Set(scrubEnv.filter(name => typeof name === 'string' && name).map(name => name.toUpperCase()));
    this.threads = new Map();
    this.metadata = new Map();
    this.approvals = new Map();
    this.catalog = [];
    this.ready = false;
    this.failure = null;
    // Per thread, steering also needs the CLI's command lifecycle frames (system/init msg_lifecycle_v1).
    this.steeringUnsupported = false;
    this.inputSubmissionNotifications = true;
    this.promptTiming = true;
    // prompt() accepts options.images (message attachments) as image blocks.
    this.acceptsImages = true;
    this.acceptsSteeringImages = true;
    this.liveActivity = { enabled: false, showThoughts: () => false };
    this.backgroundTaskResults = false;
  }

  configureBackgroundTaskResults(enabled) { this.backgroundTaskResults = enabled === true; }

  setEntries(entries) { this.runtimeReports = entries?.receiver_runtime === true; }

  /** Display-only opt-in (live.work.v1); neither starts nor finishes native work. */
  configureLiveActivity({ enabled = false, showThoughts = () => false } = {}) {
    this.liveActivity = { enabled: enabled === true, showThoughts: typeof showThoughts === 'function' ? showThoughts : () => false };
    for (const thread of this.threads.values()) {
      const turn = thread.active;
      if (!turn) continue;
      if (this.liveActivity.enabled) { turn.live?.refreshVisibility(); continue; }
      // Disabling seals this turn: re-enabling applies from the next input, never to late events of this one.
      turn.liveDisabled = true;
      turn.live?.clear();
      turn.live = null;
    }
  }

  /** The live adapter of an owned, running turn, created on first use; null while disabled. */
  _live(thread, turn) {
    if (!turn || turn.terminal || turn.liveDisabled || !this.liveActivity.enabled) return null;
    turn.live ??= new ClaudeLiveActivity({ executionId: turn.id,
      showThoughts: () => this.liveActivity.enabled && this.liveActivity.showThoughts(thread.id) === true,
      emit: event => { if (thread.active === turn && !turn.terminal) this.emit('work', { threadId: thread.id, turnId: turn.id, type: 'live', event }); } });
    return turn.live;
  }

  _endLive(turn, status) {
    if (!turn.live) return;
    if (!turn.liveDisabled && this.liveActivity.enabled) turn.live.end(LIVE_END[status] ?? 'unknown');
    turn.live.clear();
    turn.live = null;
  }

  async _loadSdk() {
    this.sdk ??= await import('@anthropic-ai/claude-agent-sdk');
    return this.sdk;
  }

  /** The native profile and the existing credential fence for receiver-owned variables. */
  _childEnv() {
    const env = {};
    for (const [key, value] of Object.entries(process.env)) {
      const name = key.toUpperCase();
      if (this.scrubEnv.has(name) || name.startsWith('HARNESSHUB_') || name === 'CLAUDE_CONFIG_DIR') continue;
      env[key] = value;
    }
    // A sign-in placed in the service environment would silently replace the dedicated home's own.
    delete env.CLAUDE_CODE_OAUTH_TOKEN;
    // Restore the SDK's standard upstream identity, even when the service was
    // started by another client. A custom client-app header can be classified as
    // unknown; claiming the interactive CLI entrypoint also changes native mode checks.
    delete env.CLAUDE_AGENT_SDK_CLIENT_APP;
    delete env.CLAUDE_CODE_ENTRYPOINT_ON_REQUESTS;
    return { ...env, CLAUDE_CONFIG_DIR: this.options.followedHome ?? this.options.home, [HUB_TOKEN_VAR]: this.options.token,
      ...attachmentEnvForChild({ baseUrl: this.options.hubUrl, token: this.options.token, cacheDir: this.options.cacheDir }),
      CLAUDE_CODE_ENTRYPOINT: 'sdk-ts',
      // The receiver must never update the user's Claude Code installation.
      DISABLE_AUTOUPDATER: '1' };
  }

  async _requireFollowedHome() {
    const directory = this.options.followedHome;
    if (directory && !await stat(directory).then(info => info.isDirectory(), () => false)) {
      throw nativeError('CONFIG_INVALID', 'The followed Claude Code configuration is unavailable');
    }
  }

  async start() {
    if (this.ready || this.starting) throw nativeError('CLAUDE_UNSUPPORTED', 'Claude runtime has already been started');
    this.starting = true;
    const o = this.options;
    const input = new InputQueue();
    let probe, drained;
    try {
      await this._requireFollowedHome();
      await mkdir(o.home, { recursive: true, mode: 0o700 });
      await mkdir(o.workspace, { recursive: true });
      if (o.executable && !await stat(o.executable).then(info => info.isFile(), () => false)) {
        throw nativeError('PROCESS_EXIT', 'Claude executable is missing');
      }
      // The SDK session helpers read CLAUDE_CONFIG_DIR of this process.
      process.env.CLAUDE_CONFIG_DIR = o.followedHome ?? o.home;
      const sdk = await this._loadSdk();
      // 'user' loads settings.json from the selected profile, including its native authentication.
      probe = sdk.query({ prompt: input, options: { cwd: o.workspace, env: this._childEnv(), settingSources: ['user'],
        persistSession: false, pathToClaudeCodeExecutable: o.executable ?? undefined, stderr: () => {} } });
      drained = (async () => { try { for await (const _ of probe); } catch { /* reported by initializationResult */ } })();
      let init;
      try { init = await bounded(probe.initializationResult(), INIT_TIMEOUT, 'Claude did not initialize'); }
      catch (error) { throw error.code === 'TIMEOUT' ? error : nativeError('PROCESS_EXIT', 'Could not start Claude Code'); }
      const version = this._metadataText(init?.claude_code_version, 64);
      if (!version) throw nativeError('CLAUDE_UNSUPPORTED', 'Claude Code did not identify its version');
      // Signed out: { tokenSource: 'none', apiProvider } only. A Claude subscription sign-in carries no
      // tokenSource at all, only email / organization / subscriptionType (2.1.319, 2026-11-07);
      // an API key carries apiKeySource. Only the field's presence is read, never its value.
      const account = init.account ?? {};
      const signedIn = [account.tokenSource, account.apiKeySource, account.subscriptionType, account.email, account.organization]
        .some(value => typeof value === 'string' && value && value !== 'none');
      if (!signedIn) throw nativeError('CLAUDE_AUTH_REQUIRED', 'The active Claude configuration requires authentication');
      this.catalog = Array.isArray(init.models) ? init.models.filter(entry => typeof entry?.value === 'string') : [];
      this.version = version;
      this.ready = true;
      // agent_name in receiver reports: the Hub accepts 1-64 visible ASCII characters, no spaces.
      return { name: 'claude-code', version };
    } finally {
      input.end();
      probe?.close();
      if (drained) await bounded(drained, CLOSE_TIMEOUT, 'Claude probe did not exit').catch(() => {});
      this.starting = false;
    }
  }

  /** The model catalog of the active profile, deduplicated by resolved model id. */
  modelCatalog() {
    const out = new Map();
    for (const entry of this.catalog) {
      const id = this._metadataText(entry.resolvedModel, 200) ?? this._metadataText(entry.value, 200);
      if (!id) continue;
      const efforts = Array.isArray(entry.supportedEffortLevels) ? entry.supportedEffortLevels.filter(value => typeof value === 'string') : [];
      const current = entry.value === 'default';
      const previous = out.get(id);
      const display = !current && this._metadataText(entry.displayName, 200);
      out.set(id, { model_id: id, display_name: display || previous?.display_name || id, provider: null,
        reasoning_efforts: previous?.reasoning_efforts.length ? previous.reasoning_efforts : efforts,
        current: Boolean(previous?.current) || current });
    }
    return [...out.values()];
  }

  /** The catalog entry for a configured model (alias or real id), or throws. */
  _resolveModel(model, effort) {
    if (model === null) {
      const entry = this.catalog.find(item => item.value === 'default');
      if (effort !== null && entry && Array.isArray(entry.supportedEffortLevels) && !entry.supportedEffortLevels.includes(effort)) {
        throw nativeError('CLAUDE_UNSUPPORTED', 'Configured Claude effort is unavailable for the default model');
      }
      return entry ?? null;
    }
    const entry = this.catalog.find(item => item.value === model) ?? this.catalog.find(item => item.resolvedModel === model);
    // 'default' is Claude's own pick: an unset model (null) selects it, never the literal alias.
    if (!entry || model === 'default') throw nativeError('CLAUDE_UNSUPPORTED', 'Configured Claude model is unavailable');
    if (effort !== null && (!Array.isArray(entry.supportedEffortLevels) || !entry.supportedEffortLevels.includes(effort))) {
      throw nativeError('CLAUDE_UNSUPPORTED', 'Configured Claude effort is unavailable for this model');
    }
    return entry;
  }

  async open({ savedThreadId = null, forkThreadId = null, cwd = null, settings = null, extensions = null, allowDynamicExtensions = false, permissionMode = null, attachment = null } = {}) {
    const stage = async (name, operation) => {
      try { return await operation(); } catch (error) { error.nativeStage ??= name; throw error; }
    };
    this._assertReady();
    if (savedThreadId && forkThreadId) throw nativeError('CLAUDE_UNSUPPORTED', 'Claude thread operation is invalid');
    if ((savedThreadId && (!UUID.test(savedThreadId) || this.threads.has(savedThreadId))) || (forkThreadId && !UUID.test(forkThreadId))) {
      throw nativeError('CLAUDE_UNSUPPORTED', 'Claude thread is already open or invalid');
    }
    if (cwd !== null && (typeof cwd !== 'string' || !isAbsolute(cwd) || /[\u0000-\u001f\u007f]/.test(cwd))) {
      throw nativeError('CLAUDE_UNSUPPORTED', 'Claude session requires an absolute workspace');
    }
    if (permissionMode !== null && !Object.hasOwn(PERMISSION_MODES, permissionMode)) {
      throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Claude session permission mode is invalid');
    }
    const o = { ...this.options, ...(settings ?? {}) };
    const model = o.model ?? null, effort = o.reasoningEffort ?? null;
    const entry = await stage('model_catalog', async () => this._resolveModel(model, effort));
    const effectiveCwd = cwd ?? o.workspace;
    const sdk = await this._loadSdk();
    let baseline = storedUsage();
    const source = savedThreadId ?? forkThreadId;
    if (source) {
      // Sessions are stored per project directory: a resume elsewhere would silently start empty.
      const info = await sdk.getSessionInfo(source, { dir: effectiveCwd }).catch(() => undefined);
      if (!info) {
        throw nativeError('CLAUDE_REQUEST_FAILED', 'Claude session was not found', { requestRejected: true, notFound: true,
          nativeStage: forkThreadId ? 'thread_fork' : 'thread_resume' });
      }
      // Usage before this process: unknown when the stored session cannot be read (never 0).
      baseline = await sdk.getSessionMessages(source, { dir: effectiveCwd }).then(storedUsage, () => null);
    }
    const id = savedThreadId ?? randomUUID();
    // Session MCP / Skill selection (receiver-extensions.md): prepared before the process starts, verified after.
    const extensionManager = this.extensions;
    const extensionState = extensions ? await stage('extensions_prepare', () => extensionManager.prepare({ intent: extensions,
      version: this.version, root: join(o.home, 'harnesshub-extensions'), sessionId: id, env: this._childEnv(), allowDynamicExtensions })) : null;
    const thread = { id, cwd: effectiveCwd, attachment, settings: { model, reasoningEffort: effort }, permissionMode,
      adaptiveThinking: entry?.supportsAdaptiveThinking === true,
      extensionManager, extensionState, extensionReceipt: null, init: null,
      hasHistory: Boolean(source), active: null, closing: null, query: null, input: null, pump: null, dead: false,
      totals: baseline?.total ?? null, last: baseline?.last ?? null, window: null,
      sessionUsage: baseline,
      requestStops: new Map(), requestStopEmitted: new Set(), requestLatest: new Map(), streamResponseId: null, tasks: new Map(), taskTools: new Map(), foreground: new Map(),
      helperApprovalReasons: new Map(),
      plan: new ClaudePlan(),
      lifecycle: false, acks: new Map(),
      resume: savedThreadId ? { resume: savedThreadId } : forkThreadId ? { resume: forkThreadId, forkSession: true, sessionId: id } : { sessionId: id } };
    this.threads.set(id, thread);
    try {
      await stage(forkThreadId ? 'thread_fork' : savedThreadId ? 'thread_resume' : 'thread_start', () => this._spawn(thread));
    } catch (error) {
      this.threads.delete(id);
      throw error;
    }
    if (extensionState) {
      try { thread.extensionReceipt = await stage('extensions_verify', () => this.verifyExtensions(id)); }
      catch (error) { await this.close(id).catch(() => {}); throw error; }
    }
    const metadata = { model: this._metadataText(entry?.resolvedModel ?? entry?.value ?? model, 200), modelProvider: null,
      reasoningEffort: effort };
    this.metadata.set(id, metadata);
    this.emit('metadata', { threadId: id, ...this.getMetadata(id) });
    return id;
  }

  /** Starts (or restarts after a crash) the Claude Code process of one thread. */
  async _spawn(thread) {
    await this._requireFollowedHome();
    thread.helperApprovalReasons.clear();
    const sdk = await this._loadSdk();
    const o = this.options;
    const mode = thread.permissionMode ? PERMISSION_MODES[thread.permissionMode] : 'default';
    // initialize/setPermissionMode ACKs carry no actual mode. Only a native main
    // session event or hook can confirm auto, including downgrades after a model switch.
    thread.nativePermission = { requested: mode, actual: null, state: 'pending', reason: null, source: null };
    thread.nativeAutoUnavailable = false;
    thread.permissionSystemSeq = 0;
    thread.nativePermissionEvidence = deferred();
    thread.nativePermissionEvidenceTarget = mode;
    thread.attachmentPermissionState ??= await createAttachmentPermissionState(o.stateDir, 'workspace_write');
    thread.attachmentPermissionLimit = thread.permissionMode === 'full_access' ? 'full_access' : 'workspace_write';
    await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write');
    thread.attachmentPermissionMode = 'workspace_write';
    const input = new InputQueue();
    const extension = thread.extensionState ? thread.extensionManager.options(thread.extensionState) : null;
    const hubServer = { type: 'http', url: `${o.hubUrl}/mcp`, headers: { Authorization: `Bearer \${${HUB_TOKEN_VAR}}` } };
    const localServer = claudeAttachmentServer({
      baseUrl: o.hubUrl, token: o.token, projectId: thread.attachment?.projectId, membershipId: thread.attachment?.membershipId,
      workspace: thread.cwd, stateDir: o.stateDir, cacheDir: o.cacheDir, permissionMode: thread.permissionMode,
      permissionStatePath: thread.attachmentPermissionState,
      routeContext: thread.attachment?.localContext,
      readRoots: o.attachmentReadRoots ?? [], harnessRoots: o.harnessAttachmentRoots ?? [],
    });
    let owner;
    const query = sdk.query({ prompt: input, options: {
      cwd: thread.cwd, env: { ...this._childEnv(),
        // Verified with SDK 0.3.319 / CLI 2.1.319: Opus 5.5 otherwise hides
        // both task systems. Keep every route's native task list session-local.
        ...(this.version === '2.1.319' ? { CLAUDE_CODE_ENABLE_TODO_TOOLS: 'true', CLAUDE_CODE_TASK_LIST_ID: thread.id } : {}) },
      pathToClaudeCodeExecutable: o.executable ?? undefined,
      ...(thread.settings.model !== null ? { model: thread.settings.model } : {}),
      ...(thread.settings.reasoningEffort !== null ? { effort: thread.settings.reasoningEffort } : {}),
      // Readable thinking summaries instead of omitted thinking (2026-11-08 user: 尝试显示摘要). Only for models that
      // report adaptive thinking (their default mode), so the thinking mode itself is unchanged; whether a summary
      // crosses to the Hub is still gated by the friend's thought switch in live-activity.
      ...(thread.adaptiveThinking ? { thinking: { type: 'adaptive', display: 'summarized' } } : {}),
      // Start manual until the fail-closed ownership hooks are acknowledged.
      // A real default -> auto transition also emits a status readback; an
      // initial auto -> auto ACK alone does not (SDK 0.3.319 / CLI 2.1.319).
      permissionMode: mode === 'auto' || mode === 'bypassPermissions' ? 'default' : mode,
      // Exia explicitly permits later Auto/full switches. This makes bypass
      // selectable through the host control API; it does not activate it.
      allowDangerouslySkipPermissions: true,
      // Opt-in: the SDK has no effective sandbox-policy readback, so this is Claude's
      // own sandbox policy (including managed/user settings), not a verified Hub
      // workspace-only boundary. Missing dependencies must never degrade silently.
      ...(o.sandboxAutoAllow === true && thread.permissionMode === 'workspace_write' ? { sandbox: {
        enabled: true, failIfUnavailable: true, autoAllowBashIfSandboxed: true, allowUnsandboxedCommands: false,
      } } : {}),
      // The token stays out of argv: Claude expands ${VAR} from its own environment (checked 2026-11-07).
      // Selected MCP servers sit beside the Hub; strictMcpConfig keeps every other source out.
      mcpServers: { ...(extension?.mcpServers ?? {}), [HUB_SERVER]: hubServer, [LOCAL_SERVER_NAME]: localServer },
      strictMcpConfig: true,
      ...(extension ? { skills: extension.skills, settings: extension.settings,
        ...(extension.plugins ? { plugins: extension.plugins, pluginDelivery: extension.pluginDelivery } : {}) } : {}),
      hooks: {
        ...(extension?.hooks ?? {}),
        PreToolUse: [...(extension?.hooks?.PreToolUse ?? []), { onFailure: 'block',
          hooks: [(input, _id, options) => this._preToolUse(thread, input, options, owner)] }],
        SessionStart: [...(extension?.hooks?.SessionStart ?? []), { onFailure: 'block',
          hooks: [async input => { this._permissionHook(thread, input, 'session_start', owner); return {}; }] }],
        PostModelSwitch: [...(extension?.hooks?.PostModelSwitch ?? []), { onFailure: 'block',
          hooks: [async input => { this._permissionHook(thread, input, 'model_switch', owner); return {}; }] }],
      },
      // Hub tools are allowed in canUseTool (_permission), not allowedTools: one place decides every call.
      disallowedTools: ['AskUserQuestion'],
      // Always streamed (gated in _live): toggling live activity must not need a new process.
      includePartialMessages: true,
      canUseTool: (name, toolInput, options) => this._permission(thread, name, toolInput, options, owner),
      systemPrompt: { type: 'preset', preset: 'claude_code', append: CHANNEL_INSTRUCTIONS },
      settingSources: ['user', 'project', 'local'],
      persistSession: true, ...thread.resume,
      stderr: () => {},
    } });
    thread.query = query;
    thread.input = input;
    thread.dead = false;
    thread.lifecycle = false;
    owner = query;
    thread.nativePermissionOwner = owner;
    thread.pump = (async () => {
      try { for await (const message of query) { if (thread.query === owner) this._message(thread, message); } }
      catch { /* the process ended; handled below */ }
      if (thread.query === owner) this._died(thread);
    })();
    try { thread.init = await bounded(query.initializationResult(), INIT_TIMEOUT, 'Claude session did not initialize'); }
    catch (error) {
      input.end();
      query.close();
      thread.query = null;
      throw error.code === 'TIMEOUT' ? error : nativeError('PROCESS_EXIT', 'Could not start the Claude session');
    }
    if (thread.init.hooks_applied !== true || thread.init.hook_on_failure_supported !== true) {
      input.end(); query.close(); thread.query = null;
      throw nativeError('CLAUDE_UNSUPPORTED', 'Claude native action guards could not be verified');
    }
    if (mode === 'auto' || mode === 'bypassPermissions') {
      try {
        if (typeof query.setPermissionMode !== 'function') throw new Error('native auto control unavailable');
        await bounded(query.setPermissionMode(mode), INIT_TIMEOUT, 'Claude native permission change timed out');
      } catch {
        if (mode === 'bypassPermissions') {
          input.end(); query.close(); thread.query = null;
          throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Claude full access could not be confirmed');
        }
        // Mode-control errors are not readback. Keep ordinary manual approvals
        // available, and disclose only this fixed reason until native evidence arrives.
        thread.nativeAutoUnavailable = true;
        if (typeof query.setPermissionMode === 'function') {
          try { await bounded(query.setPermissionMode('default'), INIT_TIMEOUT, 'Claude manual fallback timed out'); }
          catch {
            input.end(); query.close(); thread.query = null;
            throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Claude native approval mode could not be restored');
          }
        }
        if (thread.nativePermission.actual === null)
          thread.nativePermission.reason = 'auto_control_unavailable';
      }
      // A status normally accompanies default -> auto. Missing evidence is not
      // a startup failure and never turns an ACK into a confirmed auto state.
      await bounded(thread.nativePermissionEvidence.promise, PERMISSION_READBACK_TIMEOUT,
        'Claude native approval mode has not been observed').catch(() => {});
      if (mode === 'bypassPermissions') {
        if (thread.nativePermission.actual !== mode) {
          input.end(); query.close(); thread.query = null;
          throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Claude full access was not observed');
        }
        await setAttachmentPermissionMode(thread.attachmentPermissionState, 'full_access');
        thread.attachmentPermissionMode = 'full_access';
      }
    }
    // After the first spawn the session exists on disk: a restart resumes it.
    thread.resume = { resume: thread.id };
  }

  _died(thread) {
    thread.dead = true;
    thread.permissionUpdate?.evidence.reject(this._permissionChangeError(thread));
    for (const ack of thread.acks.values()) ack.reject(nativeError('PROCESS_EXIT', 'Claude Code exited'));
    thread.acks.clear();
    this._cancelApprovals(thread.id, { reason: 'process_exited' });
    thread.query = null;
    // Background work lives in the Claude Code process: whatever was still running is lost with it.
    for (const [id, task] of thread.tasks) if (!task.ended)
      this._emitTask(thread, id, { status: 'unknown', result: msg('接收端确认原生进程已退出（process_exited）；后台结果未知。', 'Receiver observed native process exit (process_exited); background result is unknown.') });
    thread.tasks.clear();
    thread.taskTools.clear();
    thread.foreground.clear();
    const turn = thread.active;
    if (turn && !turn.terminal) this._abandon(thread, turn, turn.interrupting ? 'interrupted' : 'failed');
  }

  /** Ends a turn no result will end (process gone, session closed, input cancelled). */
  _abandon(thread, turn, status) {
    if (turn.terminal) return;
    this._endLive(turn, status);
    turn.terminal = true;
    turn.timing?.finish(status);
    this._cancelApprovals(thread.id, { turnId: turn.id, includeHelpers: false, reason: 'native_request_expired' });
    if (turn.owned) this.emit('native-turn-completed', { threadId: thread.id, turnId: turn.id, status });
    if (status === 'interrupted') turn.done.resolve({ status: 'interrupted' });
    else turn.done.reject(nativeError('PROCESS_EXIT', 'Claude Code ended the turn without a result'));
  }

  getMetadata(threadId) {
    const metadata = this.metadata.get(threadId);
    const thread = this.threads.get(threadId);
    return metadata ? { ...metadata,
      ...(thread?.last && !thread.active ? { usageSnapshot: { turnId: 'history',
        tokenUsage: { last: thread.last, total: thread.totals, modelContextWindow: thread.window } } } : {}),
      ...(thread?.permissionMode === 'workspace_write'
      ? { nativePermission: this.getNativePermissionStatus(threadId) } : {}) } : null;
  }

  getNativePermissionStatus(threadId) {
    const thread = this.threads.get(threadId);
    const status = thread?.nativePermission;
    if (status && thread.query && thread.nativePermissionOwner !== thread.query)
      return { requested: status.requested, actual: null, state: 'pending', reason: 'mode_unconfirmed', source: null };
    return status ? { ...status } : null;
  }

  _nativePermissionMode(thread, value, source) {
    const previous = thread.nativePermission;
    if (!previous) return;
    const actual = NATIVE_PERMISSION_MODES.has(value) ? value : null;
    if (source === 'system_init' || source === 'system_status')
      thread.permissionSystemSeq = (thread.permissionSystemSeq ?? 0) + 1;
    const pending = thread.permissionUpdate?.epoch === thread.permissionEpoch ? thread.permissionUpdate : null;
    const requested = pending?.nativeMode ?? previous.requested;
    const model = this.metadata.get(thread.id)?.model ?? thread.settings.model;
    const entry = this.catalog.find(item => item.value === model || item.resolvedModel === model)
      ?? (model === null ? this.catalog.find(item => item.value === 'default') : null);
    const state = actual === null ? 'pending' : actual === requested ? 'active' : 'fallback';
    const reason = actual === null ? 'mode_unconfirmed' : state === 'active' ? null
      : requested === 'auto' && actual === 'default'
        ? entry?.supportsAutoMode === false ? 'model_unsupported'
          : thread.nativeAutoUnavailable ? 'auto_control_unavailable' : 'native_fallback' : 'native_mode_changed';
    const next = { requested, actual, state, reason, source };
    if (pending && thread.query === pending.query && actual === pending.nativeMode) {
      pending.targetObserved = true;
      pending.evidence.resolve();
    }
    if (JSON.stringify(previous) === JSON.stringify(next)) return;
    thread.nativePermission = next;
    if (actual !== null && actual === thread.nativePermissionEvidenceTarget) thread.nativePermissionEvidence?.resolve(next);
    const metadata = this.getMetadata(thread.id);
    if (metadata) this.emit('metadata', { threadId: thread.id, ...metadata });
    // All fields are receiver-owned enums; never log native errors, rules or hook input.
    const level = state === 'fallback' ? 'warn' : 'info';
    this.log?.[level]?.('claude-native-permission-status', { ...next });
  }

  _permissionHook(thread, input, source, owner) {
    if (!owner || this.threads.get(thread.id) !== thread || thread.query !== owner || thread.closing || thread.dead
      || input?.session_id !== thread.id || input.agent_id || input.agentID) return;
    if ((source === 'tool' || source === 'session_start') && thread.permissionSystemSeq > 0
      && input.permission_mode !== thread.nativePermission?.actual) {
      const pending = thread.permissionUpdate;
      // An old tool can retain its captured mode after a global status change.
      // Only target evidence predating a new status may confirm a pending change.
      if (!pending || pending.epoch !== thread.permissionEpoch || pending.systemSeq !== thread.permissionSystemSeq
        || input.permission_mode !== pending.nativeMode) return;
    }
    let modelChanged = false;
    if (source === 'model_switch') {
      const model = this._metadataText(input.to_model, 200);
      const metadata = this.metadata.get(thread.id);
      if (model && metadata && metadata.model !== model) { metadata.model = model; modelChanged = true; }
    }
    const previous = thread.nativePermission;
    if (input.permission_mode !== undefined || source === 'model_switch')
      this._nativePermissionMode(thread, input.permission_mode, source);
    if (modelChanged && previous === thread.nativePermission)
      this.emit('metadata', { threadId: thread.id, ...this.getMetadata(thread.id) });
  }

  async _preToolUse(thread, input, { signal } = {}, owner) {
    // Control callbacks may arrive just before the pump consumes the native
    // lifecycle frame that starts or ends ownership of this turn. Yield even
    // when the preceding frame was ours, so a notification cannot borrow it.
    if (thread.active && !thread.active.terminal) await new Promise(resolve => setImmediate(resolve));
    let reason = null;
    if (!owner || this.threads.get(thread.id) !== thread || thread.query !== owner || input?.session_id !== thread.id)
      reason = 'session_changed';
    else if (thread.closing || thread.dead) reason = 'session_unavailable';
    else if (signal?.aborted) reason = 'native_request_aborted';
    const helper = text(input?.agent_id)?.length <= 256 ? text(input.agent_id) : null;
    const turn = thread.active;
    const owned = turn && !turn.terminal && turn.native;
    const name = typeof input?.tool_name === 'string' ? input.tool_name : '';
    if (!reason && (!owned && !helper || !owned &&
      (name.startsWith(`mcp__${HUB_SERVER}__`) || name.startsWith(`mcp__${LOCAL_SERVER_NAME}__`)))) reason = 'no_active_action';
    if (!reason && !name) reason = 'permission_denied';
    if (!reason && name.startsWith('mcp__')) {
      const selected = [HUB_SERVER, LOCAL_SERVER_NAME, ...(thread.extensionState?.names ?? [])]
        .find(server => name.startsWith(`mcp__${server}__`));
      if (!selected || input.mcp_server && input.mcp_server.name !== selected) reason = 'permission_denied';
    }
    if (reason) {
      if (helper) this._approvalState(thread, { threadId: thread.id, turnId: turn?.id ?? null,
        helperThreadId: helper, queryOwner: owner }, 'rejected', reason);
      return { hookSpecificOutput: { hookEventName: 'PreToolUse', permissionDecision: 'deny',
        permissionDecisionReason: `HarnessHub 原生工具归属检查未通过（${reason}）。` } };
    }
    this._permissionHook(thread, input, 'tool', owner);
    if (name.startsWith(`mcp__${LOCAL_SERVER_NAME}__`) && thread.attachmentPermissionMode === 'full_access'
      && (thread.attachmentPermissionLimit !== 'full_access' || thread.nativePermission?.actual !== 'bypassPermissions')) {
      await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write');
      thread.attachmentPermissionMode = 'workspace_write';
      return this._preToolUse(thread, input, { signal }, owner);
    }
    // Abstain: an allow here could override Claude's native deny/ask/classifier policy.
    return {};
  }

  hasThreadHistory(threadId) { return this.threads.get(threadId)?.hasHistory ?? null; }

  getPermissionMode(threadId) { return this.threads.get(threadId)?.permissionMode ?? null; }

  _actualPermissionMode(thread) {
    if (!thread || thread.nativePermissionOwner !== thread.query) return null;
    return thread?.nativePermission?.actual === 'bypassPermissions' ? 'full_access'
      : thread?.nativePermission?.actual === 'auto' ? 'workspace_write' : null;
  }

  _permissionChangeError(thread) {
    return Object.assign(nativeError('PERMISSION_MODE_UNCONFIRMED', 'Claude permission change was not confirmed'), {
      actualPermissionMode: thread && this.threads.get(thread.id) === thread && thread.query && !thread.dead && !thread.closing
        ? this._actualPermissionMode(thread) : null,
    });
  }

  async setPermissionMode(threadId, mode) {
    this._assertReady();
    const thread = this.threads.get(threadId), owner = thread?.query;
    if (!owner || thread.dead || thread.closing || !Object.hasOwn(PERMISSION_MODES, mode)) throw this._permissionChangeError(thread);
    const epoch = (thread.permissionEpoch ?? 0) + 1;
    thread.permissionEpoch = epoch;
    if (mode === 'workspace_write') thread.attachmentPermissionLimit = 'workspace_write';
    const operation = (thread.permissionChanging ?? Promise.resolve()).catch(() => {}).then(async () => {
      const current = () => this.threads.get(threadId) === thread && thread.query === owner && !thread.closing
        && !thread.dead && thread.permissionEpoch === epoch;
      if (!current()) throw this._permissionChangeError(thread);
      if (mode === 'workspace_write') {
        await setAttachmentPermissionMode(thread.attachmentPermissionState, mode);
        thread.attachmentPermissionMode = mode;
      }
      if (!current()) throw this._permissionChangeError(thread);
      const nativeMode = PERMISSION_MODES[mode];
      if (thread.nativePermission?.actual === nativeMode) {
        await setAttachmentPermissionMode(thread.attachmentPermissionState, mode);
        if (!current()) {
          await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write');
          throw this._permissionChangeError(thread);
        }
        thread.attachmentPermissionLimit = mode;
        thread.attachmentPermissionMode = mode;
        thread.permissionMode = mode;
        thread.nativePermission = { ...thread.nativePermission, requested: nativeMode, state: 'active', reason: null };
        thread.permissionChangeFailure = null;
        return { state: 'applied', permissionMode: mode };
      }
      const pending = { mode, nativeMode, epoch, query: owner, systemSeq: thread.permissionSystemSeq ?? 0, evidence: deferred() };
      pending.evidence.promise.catch(() => {});
      thread.permissionUpdate = pending;
      let accepted = false;
      try {
        await bounded(owner.setPermissionMode(nativeMode), INIT_TIMEOUT, 'Claude permission control timed out');
        accepted = true;
        if (!current()) throw this._permissionChangeError(thread);
        await bounded(pending.evidence.promise, PERMISSION_CHANGE_TIMEOUT, 'Claude permission mode was not observed');
        if (!current() || thread.nativePermission.actual !== nativeMode) throw this._permissionChangeError(thread);
        await setAttachmentPermissionMode(thread.attachmentPermissionState, mode);
        if (!current()) {
          await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write');
          throw this._permissionChangeError(thread);
        }
        thread.permissionMode = mode;
        thread.attachmentPermissionLimit = mode;
        thread.attachmentPermissionMode = mode;
        thread.permissionChangeFailure = null;
        this.emit('permission-mode-applied', { threadId, permissionMode: mode });
        return { state: 'applied', permissionMode: mode };
      } catch (error) {
        if (accepted && !pending.targetObserved && current()) this._nativePermissionMode(thread, undefined, 'mode_control');
        throw error;
      } finally { if (thread.permissionUpdate === pending) thread.permissionUpdate = null; }
    });
    thread.permissionChanging = operation;
    try { return await operation; }
    catch {
      const error = this._permissionChangeError(thread);
      if (thread.permissionEpoch === epoch && this.threads.get(threadId) === thread && thread.query === owner && !thread.closing) {
        thread.permissionMode = error.actualPermissionMode;
        thread.permissionChangeFailure = error;
      }
      throw error;
    } finally { if (thread.permissionChanging === operation) thread.permissionChanging = null; }
  }

  /**
   * Subscription limits through the SDK's experimental usage request (no model call), on an open
   * session's process when there is one, else a short-lived probe of the dedicated home.
   */
  async readQuotaSnapshot() {
    this._assertReady();
    try {
      const usage = await this._usage();
      return usage === null ? null : claudeQuotaSnapshot(usage);
    } catch (error) {
      const code = ['unavailable', 'unauthorized', 'rate_limited'].includes(error?.code) ? error.code
        : error?.code === 'CLAUDE_AUTH_REQUIRED' ? 'unauthorized' : 'unavailable';
      throw Object.assign(new Error('QUOTA_REFRESH_FAILED'), { code });
    }
  }

  async _usage() {
    const live = [...this.threads.values()].find(thread => thread.query && !thread.dead && !thread.closing)?.query;
    if (live) return typeof live[USAGE_METHOD] === 'function' ? bounded(live[USAGE_METHOD]({ skipBehaviors: true }), USAGE_TIMEOUT, 'Claude usage timed out') : null;
    await this._requireFollowedHome();
    const sdk = await this._loadSdk();
    const input = new InputQueue();
    const probe = sdk.query({ prompt: input, options: { cwd: this.options.workspace, env: this._childEnv(), settingSources: ['user'],
      persistSession: false, pathToClaudeCodeExecutable: this.options.executable ?? undefined, stderr: () => {} } });
    const drained = (async () => { try { for await (const _ of probe); } catch { /* ended */ } })();
    try {
      await bounded(probe.initializationResult(), INIT_TIMEOUT, 'Claude did not initialize');
      if (typeof probe[USAGE_METHOD] !== 'function') return null;
      return await bounded(probe[USAGE_METHOD]({ skipBehaviors: true }), USAGE_TIMEOUT, 'Claude usage timed out');
    } finally {
      input.end();
      probe.close();
      await bounded(drained, CLOSE_TIMEOUT, 'Claude probe did not exit').catch(() => {});
    }
  }

  getExtensionsReceipt(threadId) {
    const receipt = this.threads.get(threadId)?.extensionReceipt;
    return receipt ? { ...receipt, extension_ids: [...receipt.extension_ids] } : null;
  }

  /** Exclusive MCP / Skill loading is verified for these Claude Code versions only. */
  extensionsSupported() { return this.ready && this.extensions.supported(this.version); }

  updateExtensions(definitions) {
    this.extensions = new ClaudeExtensions(definitions);
    this.options.extensionEnvNames = this.extensions.envNames;
  }

  /** The session still loads exactly its selection; throws an EXTENSIONS_* fault otherwise. */
  async verifyExtensions(threadId) {
    const thread = this.threads.get(threadId);
    if (!thread?.extensionState) return null;
    if (!this.extensions.catalog) throw extensionFault('EXTENSIONS_UNCONFIRMED');
    // The current local definitions must still hold the selected versions (edits freeze the session).
    selectExtensions(this.extensions.definitions, thread.extensionState.intent, this.extensions.catalog.version);
    if (!thread.query || thread.dead) throw Object.assign(extensionFault('EXTENSIONS_UNCONFIRMED'), { nativeStage: 'extensions_verify' });
    return thread.extensionManager.verify(thread.query, thread.init, thread.extensionState);
  }

  async reconfigure(threadId, settings, cwd = null, permissionMode = null) {
    this._assertReady();
    const thread = this.threads.get(threadId);
    if (thread?.active || thread?.closing) throw nativeError('CLAUDE_UNSUPPORTED', 'Claude thread is busy');
    const options = { cwd: cwd ?? thread?.cwd ?? null, settings, permissionMode: permissionMode ?? thread?.permissionMode ?? null,
      extensions: thread?.extensionState?.intent ?? null, attachment: thread?.attachment ?? null };
    // Nothing was ever submitted: a fresh session replaces it, no history is lost.
    if (thread && thread.hasHistory === false) {
      const replacement = await this.open(options);
      try { await this.close(threadId); } catch (error) { await this.close(replacement).catch(() => {}); throw error; }
      return replacement;
    }
    if (thread && options.cwd !== thread.cwd) throw nativeError('CLAUDE_UNSUPPORTED', 'A Claude session cannot move to another directory');
    if (thread) await this.close(threadId);
    return this.open({ savedThreadId: threadId, ...options });
  }

  async prompt(threadId, value, options = {}) {
    this._assertReady();
    const thread = this.threads.get(threadId);
    if (!thread || thread.closing) throw nativeError('CLAUDE_UNSUPPORTED', 'Claude thread is not open');
    if (thread.active) throw nativeError('CLAUDE_UNSUPPORTED', 'Claude thread already has an active turn');
    if (typeof value !== 'string') throw nativeError('CLAUDE_UNSUPPORTED', 'Claude prompt text is required');
    try {
      if (thread.permissionChanging || thread.permissionChangeFailure)
        throw thread.permissionChangeFailure ?? this._permissionChangeError(thread);
      if (thread.dead || !thread.query) await this._spawn(thread);
      // Before every input: still exactly the selected MCP / Skills (a respawned process included).
      if (thread.extensionState) thread.extensionReceipt = await this.verifyExtensions(threadId);
      options.onInputSubmitted?.();
    } catch (error) {
      error.nativeInputNotSubmitted = true;
      throw error;
    }
    const turn = { id: randomUUID(), owned: true, permissionMode: thread.permissionMode,
      done: deferred(), terminal: false, interrupting: null, tools: new Map(),
      itemSeq: 0, sendSeq: 0, workSeq: 0, answerSeq: 0, finalText: false, assistantError: null, retryKind: null, retrying: false, usage: new Map(),
      live: null, liveDisabled: !this.liveActivity.enabled,
      // Our inputs (the prompt, then steers) and steers Claude has queued but not yet taken into a turn.
      inputs: new Set(), pendingSteers: new Set(), heldResult: null,
      // Main-loop output tokens of every native result that consumed our input (result.usage is
      // one native turn, subagents and helper calls excluded); null once any of them lacks it.
      resultOutputTokens: 0, countedResults: new Set(),
      // Whether the native turn now running consumed one of our inputs (command_lifecycle 'started').
      // A CLI without lifecycle frames cannot say: every frame counts as ours, as before.
      native: !thread.lifecycle };
    turn.inputs.add(turn.id);
    thread.active = turn;
    thread.hasHistory = true;
    // Pictures the message carried go in as image blocks next to the text (Anthropic content blocks), so Claude sees them.
    const content = promptContent(value, options.images);
    turn.timing = startPromptTiming(options.onTiming, { waitsForAck: thread.lifecycle });
    try {
      thread.input.push({ type: 'user', message: { role: 'user', content }, parent_tool_use_id: null, uuid: turn.id, session_id: thread.id });
    } catch (error) {
      turn.timing?.finish('failed');
      thread.active = null;
      throw error;
    }
    this.emit('native-turn-started', { threadId, turnId: turn.id });
    try { return await turn.done.promise; }
    finally {
      turn.timing?.close();
      if (thread.active === turn) thread.active = null;
    }
  }

  async cancel(threadId) {
    const thread = this.threads.get(threadId);
    const turn = thread?.active;
    if (!turn || turn.terminal) return 'already_finished';
    return this._interrupt(thread, turn);
  }

  async _interrupt(thread, turn, reason = 'user_stop') {
    if (turn.interrupting) return turn.interrupting;
    turn.interrupting = (async () => {
      for (const task of thread.tasks.values()) if (!task.ended) task.stopReason = reason;
      this._cancelApprovals(thread.id, { reason });
      try { await bounded(thread.query.interrupt(), CLOSE_TIMEOUT, 'Claude interrupt was not confirmed', 'CLEANUP_FAILED'); }
      catch (error) { if (!turn.terminal) throw error; }
      // Our native turn already ended and only waits for a queued steer: stop waiting for it.
      if (turn.heldResult && !turn.terminal) { turn.pendingSteers.clear(); this._releaseHeld(thread, turn); }
      const result = await bounded(turn.done.promise, CLOSE_TIMEOUT, 'Claude turn cancellation was not confirmed', 'CLEANUP_FAILED');
      return result.status === 'interrupted' ? 'interrupted' : 'already_finished';
    })();
    return turn.interrupting;
  }

  /** The owned turn that can take more input now, or null. */
  steerTarget(threadId) {
    const thread = this.threads.get(threadId);
    const turn = thread?.active;
    if (!this.ready || this.failure || !thread?.lifecycle || thread.closing || thread.dead || !thread.query || !turn?.owned
      || turn.terminal || turn.interrupting || turn.inputs.size > STEERS_PER_TURN
      || [...this.approvals.values()].some(item => item.threadId === threadId && !item.helperThreadId)) return null;
    return turn.id;
  }

  /**
   * More input for the running turn (priority 'next': taken in at the next tool boundary). true once
   * Claude has queued it (command_lifecycle, probed 2026-11-07 on 2.1.319). Input that arrives too
   * late for this turn runs as Claude's next turn: our turn then continues through that turn's result.
   */
  async steer(threadId, expectedTurnId, value, { images = [] } = {}) {
    if (!expectedTurnId || this.steerTarget(threadId) !== expectedTurnId || typeof value !== 'string' || !value) return false;
    const thread = this.threads.get(threadId);
    const turn = thread.active;
    const uuid = randomUUID();
    const ack = deferred();
    thread.acks.set(uuid, ack);
    try {
      thread.input.push({ type: 'user', message: { role: 'user', content: promptContent(value, images) },
        parent_tool_use_id: null, uuid, session_id: thread.id, priority: 'next' });
    } catch {
      thread.acks.delete(uuid);
      return false;
    }
    turn.inputs.add(uuid);
    turn.pendingSteers.add(uuid);
    try {
      const state = await bounded(ack.promise, STEER_TIMEOUT, 'Claude did not confirm the steered input', 'STEER_UNCONFIRMED');
      if (state !== 'cancelled') return true;
      // Claude dropped it: not submitted, the connector delivers it as a normal turn later.
      turn.pendingSteers.delete(uuid);
      this._releaseHeld(thread, turn);
      return false;
    } catch (error) {
      // Unconfirmed: never hold the turn open for it.
      turn.pendingSteers.delete(uuid);
      this._releaseHeld(thread, turn);
      throw error.code === 'STEER_UNCONFIRMED' ? error : nativeError('STEER_UNCONFIRMED', 'Claude did not confirm the steered input');
    } finally {
      thread.acks.delete(uuid);
    }
  }

  /** command_lifecycle (msg_lifecycle_v1): queued → started → completed, or cancelled. */
  _lifecycle(thread, turn, message) {
    const uuid = text(message.command_uuid);
    if (!uuid || !['queued', 'started', 'completed', 'cancelled'].includes(message.state)) return;
    thread.lifecycle = true;
    thread.acks.get(uuid)?.resolve(message.state);
    if (!turn || !turn.inputs.has(uuid)) return;
    if (message.state === 'started') {
      turn.native = true;
      if (uuid === turn.id) turn.timing?.accept();
    }
    // Our prompt itself dropped before it ran (an interrupt that cancels queued input).
    if (uuid === turn.id && message.state === 'cancelled' && !turn.native) { this._abandon(thread, turn, 'interrupted'); return; }
    if (!turn.pendingSteers.has(uuid) || message.state === 'queued') return;
    turn.pendingSteers.delete(uuid);
    // A steer that will never run (cancelled) no longer holds a finished turn open.
    if (message.state === 'cancelled') this._releaseHeld(thread, turn);
  }

  _releaseHeld(thread, turn) {
    if (!turn.heldResult || turn.pendingSteers.size || turn.terminal || thread.active !== turn) return;
    const held = turn.heldResult;
    turn.heldResult = null;
    this._result(thread, turn, held, { release: true });
  }

  async close(threadId) {
    const thread = this.threads.get(threadId);
    if (!thread) return;
    thread.permissionUpdate?.evidence.reject(this._permissionChangeError(thread));
    if (thread.closing) return thread.closing;
    thread.closing = (async () => {
      if (thread.active && !thread.active.terminal && thread.query) await this._interrupt(thread, thread.active, 'session_closed').catch(() => {});
      this._cancelApprovals(threadId, { reason: 'session_closed' });
      const pump = thread.pump;
      const query = thread.query;
      thread.query = null;
      thread.input?.end();
      query?.close();
      if (pump) await bounded(pump, CLOSE_TIMEOUT, 'Claude session did not exit', 'CLEANUP_FAILED');
      // The pump of a closed query no longer ends the turn (_died is skipped): never leave prompt() pending.
      if (thread.active && !thread.active.terminal) this._abandon(thread, thread.active, 'interrupted');
      for (const [id, task] of thread.tasks) if (!task.ended)
        this._emitTask(thread, id, { status: 'unknown', result: msg('接收端已关闭原生会话（session_closed）；后台执行结果未知。', 'Receiver closed the native session (session_closed); background result is unknown.') });
      this.threads.delete(threadId);
      this.metadata.delete(threadId);
      return 0;
    })();
    try { return await thread.closing; }
    catch (error) { thread.closing = null; throw nativeError('CLEANUP_FAILED', 'Claude session cleanup failed'); }
  }

  async stop() {
    this.ready = false;
    let failed = null;
    for (const id of [...this.threads.keys()]) {
      try { await this.close(id); } catch (error) { failed ??= error; }
    }
    if (failed) throw failed;
    return 0;
  }

  // ---- SDK messages -------------------------------------------------------------------------

  _message(thread, message) {
    if (!message || typeof message !== 'object') return;
    const turn = thread.active && !thread.active.terminal ? thread.active : null;
    // A frame that names the inputs its native turn consumed settles whose turn it is.
    const echo = Array.isArray(message.user_message_uuids) ? message.user_message_uuids : null;
    if (turn && echo && !message.parent_tool_use_id && ['assistant', 'stream_event'].includes(message.type)) {
      turn.native = echo.some(id => turn.inputs.has(id));
      if (echo.includes(turn.id)) turn.timing?.accept();
    }
    // Frames of a native turn that is not ours (Claude's own notification turn, or one queued ahead of
    // our input) never reach our turn's work, live activity, metrics or answer markers.
    const native = turn?.native ? turn : null;
    switch (message.type) {
      case 'system': return this._system(thread, native, message);
      case 'assistant': return this._assistant(thread, native, message);
      case 'user': return this._toolResults(thread, native, message);
      case 'result': return this._result(thread, turn, message);
      case 'stream_event':
        // Subagent streams stay out of the route's own activity.
        if (!message.parent_tool_use_id) {
          if ((native?.timing && !native.timing.progressSeen) || native?.retrying) {
            const progressKind = streamProgressKind(message.event);
            native.timing?.progress(progressKind);
            if (progressKind) this._noteTurnRecovered(thread, native, progressKind);
          }
          this._live(thread, native)?.stream(message.event);
          this._streamRequestBoundary(thread, message.event);
        }
        return undefined;
      case 'command_lifecycle': return this._lifecycle(thread, turn, message);
      case 'rate_limit_event':
        // Account-level: the connector re-reads the whole snapshot (the event covers one window only).
        this.emit('quota-changed');
        return undefined;
      case 'tool_progress':
        // Elapsed-time heartbeats are timers, not progress (live-activity.md: no timer pulses).
        if (!message.parent_tool_use_id && message.heartbeat !== true && native?.tools.has(message.tool_use_id)) this._live(thread, native)?.pulse(message.tool_use_id);
        return undefined;
      default: return undefined;
    }
  }

  _system(thread, turn, message) {
    if (typeof message.subtype === 'string' && (message.subtype.startsWith('task_') || message.subtype === 'background_tasks_changed')) {
      this._task(thread, turn, message);
    } else if (message.subtype === 'init') {
      // Steering relies on command lifecycle frames; a CLI without them is never steered.
      thread.lifecycle = Array.isArray(message.capabilities) && message.capabilities.includes('msg_lifecycle_v1');
      // The model Claude really runs this session with (an alias resolves here).
      const model = this._metadataText(message.model, 200);
      const current = this.metadata.get(thread.id);
      if (model && current && current.model !== model) {
        current.model = model;
        this.emit('metadata', { threadId: thread.id, ...this.getMetadata(thread.id) });
      }
      if ((!message.session_id || message.session_id === thread.id) && !message.agent_id && !message.agentID
        && !message.parent_tool_use_id && message.permissionMode !== undefined)
        this._nativePermissionMode(thread, message.permissionMode, 'system_init');
    } else if (message.subtype === 'status') {
      if ((!message.session_id || message.session_id === thread.id) && !message.agent_id && !message.agentID
        && !message.parent_tool_use_id && message.permissionMode !== undefined)
        this._nativePermissionMode(thread, message.permissionMode, 'system_status');
    } else if (message.subtype === 'api_retry' && turn) {
      const status = Number.isSafeInteger(message.error_status) ? message.error_status : null;
      turn.retryKind = errorKind(message.error, status);
      turn.retrying = true;
      this.emit('turn-error', { threadId: thread.id, willRetry: true, kind: turn.retryKind });
    } else if (message.subtype === 'compact_boundary' && turn) {
      this.emit('metric-item', { threadId: thread.id, turnId: turn.id, itemId: text(message.uuid) ?? randomUUID(), phase: 'completed',
        kind: null, status: 'completed', durationMs: null, compaction: true, receivedAt: new Date().toISOString(), receivedTick: performance.now() });
    }
  }

  /** Pair a streamed response id with its message_stop observation, for request timing. */
  _streamRequestBoundary(thread, event) {
    if (!event || typeof event !== 'object') return;
    if (event.type === 'message_start' && text(event.message?.id)) {
      thread.streamResponseId = event.message.id;
      return;
    }
    if (event.type !== 'message_stop' || !text(thread.streamResponseId)) return;
    const id = thread.streamResponseId;
    thread.streamResponseId = null;
    // The first observed stop wins. A repeated stop (same active turn or a replayed
    // frame) must not move the request date or publish another snapshot.
    if (!thread.requestStops.has(id)) {
      thread.requestStops.set(id, new Date().toISOString());
      if (thread.requestStops.size > 2000) thread.requestStops.delete(thread.requestStops.keys().next().value);
    }
    if (thread.requestStopEmitted.has(id)) return;
    const at = thread.requestStops.get(id);
    const latest = thread.requestLatest.get(id);
    if (!latest?.turnId) return;
    thread.requestStopEmitted.add(id);
    if (thread.requestStopEmitted.size > 2000) thread.requestStopEmitted.delete(thread.requestStopEmitted.keys().next().value);
    // Rewrite the same request id with the observed stop; the connector keeps one snapshot.
    this.emit('request-usage', { threadId: thread.id, turnId: latest.turnId,
      nativeRequestId: id, source: 'claude.sdk.assistant_message', model: latest.model,
      status: 'succeeded', counters: latest.counters, occurredAt: at });
  }

  _assistant(thread, turn, message) {
    const body = message.message;
    if (!body || typeof body !== 'object') return;
    if (message.parent_tool_use_id) { this._helperActivity(thread, message.parent_tool_use_id, body); return; }
    // Usage of every main-thread API message, background turns included (it is real usage).
    if (body.usage && typeof body.usage === 'object' && !message.error && message.aborted !== true) {
      const key = text(body.id) ?? message.uuid;
      const counters = usageCounters(body.usage);
      if (thread.sessionUsage) {
        recordUsage(thread.sessionUsage, key, counters);
        thread.totals = thread.sessionUsage.total;
        const seen = thread.sessionUsage.byId;
        if (seen.size > 2000) seen.delete(seen.keys().next().value);
      }
      thread.last = counters;
      // One main-thread API response, keyed by its native message id. Several streamed
      // frames share that id; the connector keeps the latest usage snapshot and only
      // links it to the turn once the turn ledger stores an entry.
      // SDK error frames can carry a synthetic body.id/usage; they are not a verified
      // provider response, so they never become a request row. Same for aborted streams.
      if (turn?.id && text(body.id)) {
        const model = text(body.model) ? { model_id: body.model } : null;
        const counters = requestUsageCounters(body.usage);
        // Several assistant blocks can share an API response id. Keep one
        // main-loop count per response, independent of session/background usage.
        if (this.runtimeReports && !turn.terminal) {
          const previous = turn.usage.get(body.id);
          if (!previous || previous.output !== counters.output || previous.input !== counters.input
            || previous.cached !== counters.cached || previous.written !== counters.written) {
            turn.usage.set(body.id, counters);
            let output = 0;
            for (const sample of turn.usage.values()) {
              if (sample.output === null) { output = null; break; }
              output += sample.output;
            }
            this.emit('usage', { threadId: thread.id, turnId: turn.id, runtimeRefresh: true,
              receivedTick: performance.now(),
              preview: { output: { value: output, quality: 'reported', source: 'claude.sdk.assistant_message.usage.output_tokens' } },
              tokenUsage: { last: thread.last, total: thread.totals, modelContextWindow: thread.window } });
          }
        }
        thread.requestLatest.set(body.id, { turnId: turn.id, model, counters });
        if (thread.requestLatest.size > 2000) thread.requestLatest.delete(thread.requestLatest.keys().next().value);
        this.emit('request-usage', { threadId: thread.id, turnId: turn.id, nativeRequestId: body.id,
          source: 'claude.sdk.assistant_message', model, status: 'succeeded', counters,
          // Only a paired message_stop is a native termination observation; the assistant
          // frame timestamp is a display stamp and is never used as the request clock.
          occurredAt: thread.requestStops.get(body.id) ?? null });
      }
    }
    if (!turn) return;
    if (typeof message.error === 'string') turn.assistantError = message.error;
    const timing = message.error ? null : turn.timing;
    const okAssistant = !message.error && message.aborted !== true;
    for (const block of Array.isArray(body.content) ? body.content : []) {
      if (block?.type === 'text' && typeof block.text === 'string' && block.text.trim()) {
        timing?.progress('reply');
        if (okAssistant) this._noteTurnRecovered(thread, turn, 'reply');
        turn.itemSeq += 1; turn.answerSeq = turn.itemSeq; turn.finalText = true;
      } else if (block?.type === 'tool_use' && text(block.id) && text(block.name)) {
        turn.finalText = false;
        if (turn.tools.has(block.id)) continue;
        timing?.progress('tool');
        if (okAssistant) this._noteTurnRecovered(thread, turn, 'tool');
        const name = block.name;
        const startedAt = Date.now();
        turn.tools.set(block.id, { name, input: block.input, startedAt, tick: performance.now() });
        const item = workItem(block.id, name, block.input);
        this.emit('work', { threadId: thread.id, turnId: turn.id, type: 'item', phase: 'started', at: startedAt, item });
        // After the projection: a linked live activity refines the work item that now exists.
        this._live(thread, turn)?.toolStarted(block.id, item.kind);
        this._metric(thread, turn, block.id, name, 'started', 'running', null);
      } else if (block?.type === 'thinking' || block?.type === 'redacted_thinking') {
        timing?.progress('reasoning');
        if (okAssistant) this._noteTurnRecovered(thread, turn, 'reasoning');
      }
    }
  }

  _noteTurnRecovered(thread, turn, kind) {
    if (!turn?.owned || turn.terminal || !turn.retrying) return;
    turn.retrying = false;
    this.emit('turn-recovered', { threadId: thread.id, turnId: turn.id, kind });
  }

  _toolResults(thread, turn, message) {
    if (!turn || message.parent_tool_use_id) return;
    const content = message.message?.content;
    const singleResult = Array.isArray(content) && content.filter(block => block?.type === 'tool_result').length === 1;
    for (const block of Array.isArray(content) ? content : []) {
      if (block?.type !== 'tool_result' || !turn.tools.has(block.tool_use_id)) continue;
      const tool = turn.tools.get(block.tool_use_id);
      if (tool.done) continue;
      tool.done = true;
      const status = block.is_error === true ? 'failed' : 'completed';
      if (status === 'completed' && singleResult && PLAN_TOOLS.has(tool.name)) {
        const plan = thread.plan.apply(tool.name, tool.input, message.tool_use_result);
        if (plan !== null) this.emit('work', { threadId: thread.id, turnId: turn.id, type: 'plan', plan });
      }
      const durationMs = Math.max(0, Math.round(performance.now() - tool.tick));
      turn.itemSeq += 1;
      if (tool.name === SEND_TOOL && status === 'completed') turn.sendSeq = turn.itemSeq;
      else if (!tool.name.startsWith(`mcp__${HUB_SERVER}__`) && !PLAN_TOOLS.has(tool.name)) turn.workSeq = turn.itemSeq;
      const item = { ...workItem(block.tool_use_id, tool.name, tool.input, status), ...(tool.name === 'Bash' || tool.name.startsWith('mcp__') ? { durationMs } : {}) };
      this.emit('work', { threadId: thread.id, turnId: turn.id, type: 'item', phase: 'completed', at: Date.now(), item });
      this._live(thread, turn)?.toolCompleted(block.tool_use_id, status);
      this._metric(thread, turn, block.tool_use_id, tool.name, 'completed', status, durationMs);
    }
  }

  // ---- Background tasks ---------------------------------------------------------------------

  _emitTask(thread, id, task, originTurnId = null) {
    const known = thread.tasks.get(id);
    if (known && ['completed', 'failed', 'cancelled', 'unknown'].includes(task.status)) known.ended = true;
    else if (known && task.status === 'running' && task.reopen) known.ended = false;
    this.emit('background', { threadId: thread.id, id, task, ...(originTurnId ? { turnId: originTurnId } : {}) });
  }

  _settleTask(thread, id, known, message, patch) {
    const owningCommand = known.kind === 'command' && message.session_id === thread.id;
    const previous = owningCommand ? known.commandResult : null;
    const definitive = ['completed', 'failed', 'cancelled'].includes(patch.status);
    if (previous && (definitive || patch.status === 'unknown')) {
      if (!previous.reported) Object.assign(previous.patch, patch);
      else {
        // Older notifications can omit run_id; once the owning query supplied
        // output, a later summary still must not replace it.
        if (previous.hasOutput) delete patch.result;
        this._emitTask(thread, id, patch);
      }
      return;
    }
    const query = thread.query;
    if (!owningCommand || !this.backgroundTaskResults || typeof query?.getTaskOutput !== 'function'
      || !known.runId || message.run_id !== known.runId || !/^[a-zA-Z0-9_-]{1,128}$/.test(id)
      || !definitive) {
      this._emitTask(thread, id, patch);
      return;
    }
    // Read the native shell tail by exact task id on its owning SDK connection.
    // The control reply is independent of the normal model/event stream.
    const result = known.commandResult = { patch, reported: false, hasOutput: false };
    const current = () => this.threads.get(thread.id) === thread && thread.query === query
      && !thread.dead && !thread.closing && thread.tasks.get(id) === known;
    const finish = native => {
      if (!current()) return;
      const report = result.patch;
      result.patch = null;
      result.reported = true;
      const output = this.backgroundTaskResults && report.status !== 'unknown' && typeof native?.output === 'string'
        && native.output.length <= MAX_NATIVE_TASK_OUTPUT && Number.isSafeInteger(native.total_bytes)
        && native.total_bytes >= 0 && typeof native.truncated === 'boolean' ? native.output.trimEnd() : '';
      result.hasOutput = output.length > 0;
      if (result.hasOutput) {
        report.result = report.status === 'cancelled' && report.result ? `${report.result}\n${output}` : output;
        if (native.truncated) report.resultTruncated = true;
      }
      this._emitTask(thread, id, report);
    };
    const request = Promise.resolve().then(() => this.backgroundTaskResults && current() ? query.getTaskOutput(id) : null);
    void bounded(request, TASK_OUTPUT_TIMEOUT, 'Claude task output not available')
      .then(finish, () => finish(null));
  }

  /** task_started / task_updated / task_progress / task_notification / background_tasks_changed → background events. */
  _task(thread, turn, message) {
    // Only background work counts: background_tasks_changed lists exactly that set (2.1.319).
    if (message.subtype === 'background_tasks_changed') {
      for (const entry of Array.isArray(message.tasks) ? message.tasks : []) {
        const id = text(entry?.task_id);
        if (entry?.ambient === true || !id || thread.tasks.has(id)) continue;
        const held = thread.foreground.get(id);
        thread.foreground.delete(id);
        this._trackTask(thread, held?.entry ?? entry, held?.input ?? null, held?.originTurnId ?? null);
      }
      return;
    }
    const id = text(message.task_id);
    if (!id || id.length > 256) return;
    if (message.subtype === 'task_started') {
      // background_tasks_changed may announce it first (seen live): task_started still refines it.
      const known = thread.tasks.get(id);
      const runId = text(message.run_id);
      // A resumed task keeps its id with a new run id: running again. A late frame of an ended run is not.
      if (message.ambient === true || (known?.ended && (!runId || runId === known.runId))) return;
      if (known?.kind === 'command' && known.runId && (runId && runId < known.runId
        || known.commandResult && (!runId || runId === known.runId))) return;
      const owner = turn ?? thread.active;
      const tool = owner?.tools.get(text(message.tool_use_id));
      const input = tool?.input ?? null;
      const originTurnId = tool ? owner.id : null;
      // A long foreground command is a task too (is_backgrounded false): part of the turn, not background
      // work, unless it is moved to the background later. Subagents are helpers either way.
      if (message.task_type === 'local_bash' && message.is_backgrounded !== true && !thread.tasks.has(id)) {
        thread.foreground.set(id, { entry: message, input, originTurnId });
        if (thread.foreground.size > MAX_TASKS) thread.foreground.delete(thread.foreground.keys().next().value);
        return;
      }
      this._trackTask(thread, message, input, originTurnId);
      return;
    }
    if (message.subtype === 'task_updated' && message.patch?.is_backgrounded === true && thread.foreground.has(id)) {
      const held = thread.foreground.get(id);
      thread.foreground.delete(id);
      this._trackTask(thread, held.entry, held.input, held.originTurnId);
    }
    if (message.subtype === 'task_notification') thread.foreground.delete(id);
    const known = thread.tasks.get(id);
    if (!known) return;
    if (known.kind === 'command' && known.runId && text(message.run_id) && message.run_id !== known.runId) return;
    if (message.subtype === 'task_updated') {
      const patch = message.patch && typeof message.patch === 'object' ? message.patch : {};
      const status = TASK_STATUSES[patch.status];
      const update = { ...(status ? { status } : {}), ...(firstLine(patch.description) ? { title: firstLine(patch.description) } : {}),
        ...(status === 'failed' && text(patch.error) ? { result: patch.error } : {}),
        ...(status === 'cancelled' ? { result: this._taskStopResult(thread, id, text(patch.error)) } : {}) };
      if (Object.keys(update).length) this._settleTask(thread, id, known, message, update);
    } else if (message.subtype === 'task_notification') {
      const durationMs = message.usage?.duration_ms;
      // Native summary remains the fallback. The file path is never needed.
      const nativeSummary = text(message.summary);
      const summary = NOTIFIED_STATUSES[message.status] === 'cancelled'
        ? this._taskStopResult(thread, id, nativeSummary) : nativeSummary;
      this._settleTask(thread, id, known, message, { status: message.reason === 'worker_restart' ? 'unknown' : NOTIFIED_STATUSES[message.status] ?? 'unknown',
        ...(summary ? { result: summary } : {}),
        ...(Number.isSafeInteger(durationMs) && durationMs >= 0 ? { durationMs } : {}) });
    }
  }

  _trackTask(thread, entry, toolInput, originTurnId = null) {
    const id = entry.task_id;
    const kind = TASK_KINDS[entry.task_type] ?? (text(entry.subagent_type) ? 'subagent' : 'other');
    const previous = thread.tasks.get(id);
    const agentId = text(entry.agent_id) ?? text(entry.agentID) ?? id;
    const runId = text(entry.run_id);
    const reopened = previous?.ended && runId && runId !== previous.runId;
    // The task list can announce a helper before task_started provides its tool_use_id.
    // Refine only that same task/run; later reopens cannot replace the initial origin.
    const sourceTurnId = previous?.originTurnId ?? (!reopened && (!previous?.runId || previous.runId === runId) ? originTurnId : null);
    if (reopened) { thread.helperApprovalReasons.delete(id); thread.helperApprovalReasons.delete(agentId); }
    thread.tasks.set(id, { kind, ended: false, runId, agentId, originTurnId: sourceTurnId,
      ...(!reopened && previous?.stopReason ? { stopReason: previous.stopReason } : {}) });
    if (thread.tasks.size > MAX_TASKS) thread.tasks.delete(thread.tasks.keys().next().value);
    const toolUseId = text(entry.tool_use_id);
    if (toolUseId) {
      thread.taskTools.set(toolUseId, { id, seen: new Set() });
      if (thread.taskTools.size > MAX_TASKS) thread.taskTools.delete(thread.taskTools.keys().next().value);
    }
    const detail = kind === 'command' ? text(toolInput?.command) : kind === 'subagent' ? text(entry.prompt) ?? text(toolInput?.prompt) : null;
    this._emitTask(thread, id, { kind, status: 'running', reopen: true, ...(firstLine(entry.description) ? { title: firstLine(entry.description) } : {}),
      ...(detail ? { detail } : {}), ...(text(entry.subagent_type) ? { agentLabel: entry.subagent_type } : {}) }, previous?.originTurnId ? null : sourceTurnId);
  }

  _taskStopResult(thread, id, nativeSummary) {
    const known = thread.tasks.get(id);
    const denied = thread.helperApprovalReasons.get(known?.agentId ?? id);
    const recent = denied && performance.now() - denied.at <= BACKGROUND_REASON_TTL_MS ? denied.reason : null;
    const reason = known?.stopReason ? msg(`接收端发出停止请求（${known.stopReason}）。`, `Receiver issued stop request (${known.stopReason}).`)
      : msg('原生端报告停止；Hub 未确认用户停止（native_stop_unconfirmed）。', 'Native runtime reported stop; user stop was not confirmed by Hub (native_stop_unconfirmed).')
        + (recent ? msg(` 该子代理近期有未获批请求（${recent}）；是否导致停止未确认。`, ` This subagent had a recent unapproved request (${recent}); whether that caused termination is unconfirmed.`) : '');
    return reason + (nativeSummary ? msg(` 原生摘要（未经 Hub 验证）：${nativeSummary}`, ` Native summary (unverified by Hub): ${nativeSummary}`) : '');
  }

  /** A subagent's tool calls count as its activity; nothing of it reaches the route's own work or usage. */
  _helperActivity(thread, parentToolUseId, body) {
    const helper = thread.taskTools.get(parentToolUseId);
    if (!helper || !thread.tasks.has(helper.id)) return;
    for (const block of Array.isArray(body.content) ? body.content : []) {
      if (block?.type !== 'tool_use' || !text(block.id) || !text(block.name) || helper.seen.has(block.id)) continue;
      helper.seen.add(block.id);
      if (helper.seen.size > 500) helper.seen.delete(helper.seen.values().next().value);
      const files = helperOperationFiles(block.name, block.input);
      const operation = backgroundOperation(block.id, block.name, Date.now(), files.length ? { files } : undefined)
        ?? backgroundOperation(block.id, 'tool', Date.now(), files.length ? { files } : undefined);
      this._emitTask(thread, helper.id, { operation, latestActivity: activityTitle(workItem(block.id, block.name, block.input)) });
    }
  }

  _metric(thread, turn, itemId, name, phase, status, durationMs) {
    const kind = name.startsWith(`mcp__${HUB_SERVER}__`) ? 'hub' : METRIC_KINDS[name] ?? 'other';
    this.emit('metric-item', { threadId: thread.id, turnId: turn.id, itemId, phase, kind, status, durationMs,
      compaction: false, receivedAt: new Date().toISOString(), receivedTick: performance.now() });
  }

  _result(thread, turn, message, { release = false } = {}) {
    if (!turn) return;
    // A turn Claude started itself (a background task notification) or one queued ahead of ours ends
    // with its own result: only a result that consumed our input ends our turn. Producers without
    // the echo (older CLIs) end the turn at the next result, as before.
    const echoed = Array.isArray(message.user_message_uuids) ? message.user_message_uuids
      : typeof message.user_message_uuid === 'string' ? [message.user_message_uuid] : null;
    // No echo (a task-notification turn): ours only if our input started that native turn.
    const ours = echoed ? echoed.some(id => turn.inputs.has(id)) : turn.native;
    if (!release) turn.native = !thread.lifecycle;
    if (!release && !ours) return;
    // Steers this native turn consumed are done, whatever order their lifecycle frames come in.
    for (const id of echoed ?? []) turn.pendingSteers.delete(id);
    // Count each of our native results once, before a later one may replace it as the held result.
    if (!release && !turn.countedResults.has(message)) {
      turn.countedResults.add(message);
      const output = message.usage?.output_tokens;
      turn.resultOutputTokens = turn.resultOutputTokens !== null && Number.isSafeInteger(output) && output >= 0
        && Number.isSafeInteger(turn.resultOutputTokens + output) ? turn.resultOutputTokens + output : null;
    }
    // A steer queued too late for this native turn runs as the next one: ours goes on until it ends.
    if (!release && turn.pendingSteers.size && !turn.interrupting) { turn.heldResult = message; return; }
    turn.heldResult = null;
    const window = Object.values(message.modelUsage ?? {}).map(item => item?.contextWindow).filter(value => Number.isSafeInteger(value) && value > 0);
    if (window.length) thread.window = Math.max(...window);
    // duration_api_ms stays carried for a future verified mapping: its scope against retries,
    // subagents and cumulative history is unproven, so no api_elapsed sample is published.
    // turnOutputTokens (the sum of our results' main-loop output) is the turn_wall numerator.
    const durationApiMs = Number.isSafeInteger(message.duration_api_ms) && message.duration_api_ms >= 0
      ? message.duration_api_ms : null;
    const resultOutputTokens = Number.isSafeInteger(message.usage?.output_tokens) && message.usage.output_tokens >= 0
      ? message.usage.output_tokens : null;
    this.emit('usage', { threadId: thread.id, turnId: turn.id,
      ...(durationApiMs !== null ? { durationApiMs } : {}),
      ...(resultOutputTokens !== null ? { resultOutputTokens } : {}),
      turnOutputTokens: turn.resultOutputTokens,
      tokenUsage: { last: thread.last, total: thread.totals, modelContextWindow: thread.window } });
    const status = Number.isSafeInteger(message.api_error_status) ? message.api_error_status : null;
    const failedStatus = turn.interrupting ? 'interrupted'
      : message.subtype === 'success' && message.is_error !== true ? 'completed' : 'failed';
    this._endLive(turn, failedStatus);
    turn.terminal = true;
    turn.timing?.finish(failedStatus);
    this._cancelApprovals(thread.id, { turnId: turn.id, includeHelpers: false, reason: 'parent_turn_completed' });
    for (const [id, tool] of turn.tools) if (!tool.done) {
      tool.done = true;
      this.emit('work', { threadId: thread.id, turnId: turn.id, type: 'item', phase: 'completed', at: Date.now(),
        item: workItem(id, tool.name, tool.input, failedStatus === 'interrupted' ? 'cancelled' : 'unknown') });
    }
    this.emit('native-turn-completed', { threadId: thread.id, turnId: turn.id, status: failedStatus });
    if (failedStatus === 'failed' && (AUTH.has(turn.assistantError) || status === 401)) {
      turn.done.reject(nativeError('CLAUDE_AUTH_REQUIRED', 'Claude turn requires authentication'));
      return;
    }
    if (failedStatus === 'failed') this.emit('turn-error', { threadId: thread.id, willRetry: false, kind: errorKind(turn.assistantError, status) });
    const upstream = failedStatus === 'failed' && (TRANSIENT.has(turn.assistantError) || TRANSIENT_HTTP.has(status))
      ? { upstreamFailure: { code: turn.assistantError ?? 'server_error', httpStatusCode: status } } : {};
    turn.done.resolve({ status: failedStatus, ...upstream,
      ...(failedStatus === 'completed' && turn.finalText ? { finalAnswer: true } : {}),
      ...(turn.sendSeq > 0 && turn.workSeq > turn.sendSeq && turn.answerSeq > turn.workSeq ? { answeredAfterSend: true } : {}) });
  }

  // ---- Approvals ----------------------------------------------------------------------------

  /** canUseTool → the connector's approval request; resolves only with the answer written back here. */
  async _permission(thread, name, input, { signal, toolUseID, mcpServer, agentID, suppressAlwaysAllowRule, matchedAskRule } = {}, sourceQuery = null) {
    // Retain only the policy bit: rule text may contain private paths or commands.
    const forcePrompt = matchedAskRule != null || suppressAlwaysAllowRule === true
      || (thread.nativePermission?.requested === 'auto' || thread.nativePermission?.actual === 'auto'
        || thread.active?.permissionMode === 'workspace_write') && !name.startsWith('mcp__');
    // The SDK runs control requests as soon as it reads them, possibly before our pump has taken the
    // frames read just ahead (the lifecycle 'started' that makes the native turn ours): let it catch up.
    if (thread.active && !thread.active.terminal && !thread.active.native) await new Promise(resolve => setImmediate(resolve));
    const turn = thread.active;
    const helper = text(agentID)?.length <= 256 ? text(agentID) : null;
    const query = sourceQuery ?? thread.query;
    const sessionCurrent = () => this.threads.get(thread.id) === thread && !thread.closing && !thread.dead
      && query !== null && thread.query === query && !signal?.aborted;
    if (!sessionCurrent()) {
      const reason = signal?.aborted ? 'native_request_aborted' : thread.query !== query ? 'session_changed' : 'session_unavailable';
      if (helper) this._approvalState(thread, { turnId: turn?.id ?? null, helperThreadId: helper, queryOwner: query }, 'cancelled', reason);
      return { behavior: 'deny', message: `HarnessHub 原生会话或请求已失效（${reason}）。` };
    }
    if ((!turn || turn.terminal || !turn.native) && !helper) {
      // A turn Claude started itself (a background task notification) has no Hub action to write
      // under; HarnessHub wakes it once all background work ended. No interrupt: that would also
      // stop the background tasks still running.
      return Promise.resolve({ behavior: 'deny', message: text(agentID)
        ? 'HarnessHub 只在回合进行中审批；后台子代理的这个操作没有被批准，请在结果里说明它被阻塞。'
        : 'HarnessHub 这一轮不接受操作：所有后台任务结束后 HarnessHub 会另开一轮，届时再核实并公开结果。' });
    }
    // A background helper may ask for local tool review after its parent completed. It has no
    // current Hub source action then, so public/attachment writes stay fenced. User-selected
    // imported MCP servers retain the session authorization they already had.
    if ((!turn || turn.terminal || !turn.native) &&
      (name.startsWith(`mcp__${HUB_SERVER}__`) || name.startsWith(`mcp__${LOCAL_SERVER_NAME}__`))) {
      this._approvalState(thread, { threadId: thread.id, turnId: null, helperThreadId: helper, queryOwner: query }, 'rejected', 'no_active_action');
      return { behavior: 'deny', message: 'HarnessHub 后台子代理当前没有可用于公开写入的回合（no_active_action）。' };
    }
    // Hub tools are how the model replies at all, and the Hub checks every call against the friend's
    // permissions; asking first made every Codex reply fail (2026-10-24). Only our configured server
    // (strictMcpConfig: no other server can take this name).
    if (!forcePrompt && name.startsWith(`mcp__${HUB_SERVER}__`) && (!mcpServer || mcpServer.name === HUB_SERVER)) {
      return Promise.resolve({ behavior: 'allow', updatedInput: input });
    }
    // The receiver-owned attachment bridge only reads the thread's bound workspace/roots and
    // only talks to the configured Hub; it is not a user-selected external MCP server.
    if (!forcePrompt && name.startsWith(`mcp__${LOCAL_SERVER_NAME}__`) && (!mcpServer || mcpServer.name === LOCAL_SERVER_NAME)) {
      return Promise.resolve({ behavior: 'allow', updatedInput: input });
    }
    // MCP servers the user selected for this session: selecting them is the authorization
    // (user decision 2026-11-08). strictMcpConfig loads no other server under these names.
    const imported = (thread.extensionState?.names ?? []).find(server => server !== HUB_SERVER && name.startsWith(`mcp__${server}__`));
    if (!forcePrompt && imported && (!mcpServer || mcpServer.name === imported)) return Promise.resolve({ behavior: 'allow', updatedInput: input });
    const id = text(toolUseID) ?? randomUUID();
    const kind = name === 'Bash' ? 'command' : EDIT_TOOLS.has(name) ? 'file_change' : 'tool';
    return this._review(id, kind, name, input, thread.cwd, { suppressAlwaysAllowRule: suppressAlwaysAllowRule || forcePrompt }).then(review => new Promise(resolve => {
      if (thread.nativePermission?.requested === 'auto' && (thread.nativePermission.state === 'fallback'
        || thread.nativePermission.reason === 'auto_control_unavailable')) {
        const cause = AUTO_FALLBACK_TEXT[thread.nativePermission.reason] ?? msg('原生自动审批尚未确认生效', 'Native auto-approval has not taken effect');
        const note = msg(`${cause}，本次需要人工确认。`, `${cause}; manual confirmation is required for this step.`);
        review.description = review.description ? `${review.description}\n${note}` : note;
      }
      const isCurrent = () => sessionCurrent() && (Boolean(helper) || thread.active === turn && !turn.terminal);
      const sessionRule = review.sessionRule ?? null;
      // The SDK uses agentID for helper approvals, which need not equal task_id.
      const helperTasks = helper ? [...thread.tasks].filter(([taskId, task]) => taskId === helper || task.agentId === helper) : [];
      const activityTaskId = helperTasks.length === 1 ? helperTasks[0][0] : null;
      const approval = { id, threadId: thread.id, turnId: turn?.id ?? null, helperThreadId: helper,
        ...(activityTaskId ? { activityTaskId } : {}), queryOwner: query, kind, forcePrompt,
        decisions: sessionRule ? ['accept', 'acceptForSession', 'decline', 'cancel'] : ['accept', 'decline', 'cancel'], isCurrent,
        review: review.unavailable ? null : review, reviewUnavailable: review.unavailable,
        respond: (decision, details = {}) => {
          if ((decision !== 'cancel' && (!approval.decisions.includes(decision) || !isCurrent())) || this.approvals.get(id) !== approval) return false;
          // Nothing the receiver could not show is ever allowed, whoever answers.
          if ((decision === 'accept' || decision === 'acceptForSession') && (review.unavailable || review.tooLong)) return false;
          this.approvals.delete(id);
          signal?.removeEventListener?.('abort', aborted);
          const reason = approvalReason(details?.reason, decision === 'accept' || decision === 'acceptForSession' ? 'approved'
            : decision === 'decline' ? 'permission_denied' : 'approval_cancelled');
          const finish = (answer, status, cause = reason) => {
            this._approvalState(thread, approval, status, cause);
            resolve(answer);
          };
          if (decision === 'accept' && review.newFile) {
            // Approved as a new file: one created meanwhile is never overwritten under that approval.
            stat(review.newFile).then(() => true, () => false).then(exists => {
              if (exists) finish({ behavior: 'deny', message: 'HarnessHub 批准的是新建文件，但该文件现在已存在；不会覆盖。' }, 'rejected', 'new_file_exists');
              else if (!isCurrent()) finish({ behavior: 'deny', message: 'HarnessHub 请求已失效（native_request_expired）。' }, 'cancelled', 'native_request_expired');
              else finish({ behavior: 'allow', updatedInput: input }, 'approved');
            });
          } else if (decision === 'accept') finish({ behavior: 'allow', updatedInput: input }, 'approved');
          else if (decision === 'acceptForSession') finish({ behavior: 'allow', updatedInput: input, decisionClassification: 'user_temporary',
            updatedPermissions: [{ type: 'addRules', rules: [sessionRule], behavior: 'allow', destination: 'session' }] }, 'approved');
          else finish({ behavior: 'deny', message: `HarnessHub 此次操作未获批准（${reason}）。` }, decision === 'decline' ? 'rejected' : 'cancelled');
          return true;
        } };
      const aborted = () => approval.respond('cancel', { reason: 'native_request_aborted' });
      signal?.addEventListener?.('abort', aborted, { once: true });
      if (signal?.aborted || !isCurrent()) {
        signal?.removeEventListener?.('abort', aborted);
        this._approvalState(thread, approval, 'cancelled', signal?.aborted ? 'native_request_aborted' : 'native_request_expired');
        resolve({ behavior: 'deny', message: 'HarnessHub 请求已失效（native_request_expired）。' }); return;
      }
      this.approvals.set(id, approval);
      this._approvalState(thread, approval, 'pending', 'approval_requested');
      if (!this.emit('approval', approval)) approval.respond('cancel');
    }));
  }

  async _review(id, kind, name, input, cwd, { suppressAlwaysAllowRule = false } = {}) {
    // Shell commands and Edit / new-file Write have a reviewed projection; blind approval is never offered.
    if (kind === 'file_change') return this._fileReview(id, name, input, cwd);
    if (kind !== 'command') return { unavailable: 'unsupported_tool' };
    if (typeof input?.command !== 'string' || !input.command.trim()) return { unavailable: 'missing_command' };
    const secrets = [this.options.token, ...Object.entries(process.env)
      .filter(([key, value]) => /TOKEN|KEY|SECRET|PASSWORD|CREDENTIAL/i.test(key) && value).map(([, value]) => value)];
    const redact = value => { let safe = value; for (const secret of secrets) if (secret) safe = safe.replaceAll(secret, '[redacted]'); return safe; };
    const command = redact(input.command);
    if (INLINE_APPROVAL_CREDENTIAL.test(command)) return { unavailable: 'inline_credentials' };
    const scope = typeof cwd === 'string' ? redact(cwd) : null;
    if (scope?.length > 2000) return { tooLong: 'scope' };
    const long = command.length > 2000;
    const split = command.length > 4000;
    const boundary = /[\uD800-\uDBFF]/.test(command.charAt(1899)) ? 1899 : 1900;
    const remainder = split ? command.slice(boundary) : command;
    if (remainder.length > 4000) return { tooLong: 'command' };
    // Claude's own one-line description of the command (model text, redacted like Codex's reason).
    const reason = typeof input.description === 'string' ? redactApprovalPatterns(redact(input.description)).trim() : '';
    const safeReason = reason && reason !== command.trim() && !INLINE_APPROVAL_CREDENTIAL.test(reason) && !/[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]/.test(reason);
    const description = safeReason && reason.length > 800 ? reason.slice(0, 799).toWellFormed() + '…' : reason;
    const background = input.run_in_background === true ? msg('（后台运行）', ' (background)') : '';
    const exact = input.command.trim();
    // Exact rule only: no wildcard (a "*" makes a Claude rule a pattern), no multi-line or compound command
    // (Claude checks those part by part, so a whole-command rule would promise more than it does), no
    // redirection or substitution, nothing Claude marks as broader than this request, nothing a card cannot show.
    const remember = !suppressAlwaysAllowRule && exact === input.command && exact.length <= MAX_SESSION_COMMAND
      && !/[*\r\n;&|`<>]|\$\(/.test(exact) && command === input.command;
    return {
      summary: long ? `${command.slice(0, boundary)}\n…${msg(`（${split ? '剩余命令' : '完整命令'}见参数摘要）`, ` (${split ? 'remainder' : 'full command'} in parameters summary)`)}` : command,
      ...(remember ? { sessionRule: { toolName: 'Bash', ruleContent: exact },
        sessionScopeCommand: exact,
        // Probed 2026-11-07 (2.1.319): only the identical command matches; a compound command is approved part by part.
        sessionScope: msg(
          `本会话内再次运行完全相同的命令 Bash(${exact}) 时不再询问；它出现在复合命令（&&、;）里时，其余部分照常审批。这条规则不区分工作目录；命令有任何不同、新开会话或接收端重启都会重新询问。`,
          `Skip future prompts in this session only for the exact command Bash(${exact}); inside compound commands (&&, ;), other parts still ask. Applies regardless of working directory; any command change, new session, or receiver restart will prompt again.`,
        ) } : {}),
      ...(safeReason && description ? { description: description + background } : background ? { description: msg(`后台运行的命令${background}`, `Background command${background}`) } : {}),
      scope,
      ...(long ? { parametersSummary: remainder } : {}),
      fingerprint: createHash('sha256').update(JSON.stringify({ id, kind, name, input })).digest('hex'),
    };
  }

  /** Edit / new-file Write → a file_change card with the whole change as a -/+ preview, or why not. */
  async _fileReview(id, name, input, cwd) {
    const value = input && typeof input === 'object' ? input : {};
    const path = text(value.file_path);
    if (name !== 'Edit' && name !== 'Write') return { unavailable: 'file_change' };
    if (!path || !isAbsolute(path) || /[\u0000-\u001f\u007f]/.test(path)) return { unavailable: 'file_change' };
    const inside = typeof cwd === 'string' && (path === cwd || path.startsWith(cwd.endsWith(sep) ? cwd : cwd + sep));
    const shown = inside ? relative(cwd, path) || path : path;
    const lines = value => value === '' ? [] : value.replace(/\r?\n$/, '').split(/\r?\n/);
    let summary, diff, newFile = null;
    if (name === 'Edit') {
      if (typeof value.old_string !== 'string' || typeof value.new_string !== 'string' || !value.old_string) return { unavailable: 'file_change' };
      const removed = lines(value.old_string), added = lines(value.new_string);
      summary = msg(
        `编辑 ${shown}（-${removed.length} +${added.length} 行${value.replace_all === true ? '，全部匹配处都替换' : ''}）`,
        `Edit ${shown} (-${removed.length} +${added.length} lines${value.replace_all === true ? ', replace all' : ''})`,
      );
      diff = [...removed.map(line => `-${line}`), ...added.map(line => `+${line}`)].join('\n');
    } else {
      if (typeof value.content !== 'string') return { unavailable: 'file_change' };
      // Overwriting shows only the new content: refused (user decision 2026-11-07), never a blind approval.
      if (await stat(path).then(() => true, () => false)) return { unavailable: 'file_overwrite' };
      const added = lines(value.content);
      summary = msg(`新建 ${shown}（+${added.length} 行）`, `Create ${shown} (+${added.length} lines)`);
      diff = added.map(line => `+${line}`).join('\n');
      newFile = path;
    }
    // Nothing may be hidden from the reviewer: a change that holds a secret is refused, not redacted.
    const redact = secretRedactor(collectSecretValues({
      values: [this.options.token, ...(this.options.secretValues ?? [])],
      envs: [process.env],
    }));
    if ([summary, diff, path].some(part => redact(part) !== part)) return { unavailable: 'inline_credentials' };
    if (diff.length > MAX_DIFF) return { unavailable: 'diff_too_long' };
    if (path.length > 1900 || summary.length > 2000) return { tooLong: 'scope' };
    return { summary, scope: inside ? path : msg(`${path}（工作目录外）`, `${path} (outside workspace)`), ...(diff ? { parametersSummary: diff } : {}),
      description: name === 'Edit'
        ? msg('Claude 请求修改这个文件，展开参数摘要查看全部改动（- 删除，+ 新增）。', 'Claude requests editing this file; expand parameters summary to inspect all changes (- removed, + added).')
        : msg('Claude 请求新建这个文件，展开参数摘要查看全部内容。', 'Claude requests creating this file; expand parameters summary to inspect full content.'),
      ...(newFile ? { newFile } : {}),
      fingerprint: createHash('sha256').update(JSON.stringify({ id, kind: 'file_change', name, input })).digest('hex') };
  }

  _approvalState(thread, approval, status, reason) {
    // New-file validation is asynchronous after the pending request was removed. An old
    // completion must never attach diagnostics to a respawned process of the same session id.
    if (this.threads.get(thread.id) !== thread || approval.queryOwner && thread.query !== approval.queryOwner) return;
    if (approval.helperThreadId && ['rejected', 'cancelled'].includes(status)) {
      thread.helperApprovalReasons.set(approval.helperThreadId, { reason, at: performance.now() });
      if (thread.helperApprovalReasons.size > MAX_TASKS) thread.helperApprovalReasons.delete(thread.helperApprovalReasons.keys().next().value);
    }
    if (approval.helperThreadId && status === 'approved') thread.helperApprovalReasons.delete(approval.helperThreadId);
    this.emit('approval-state', { threadId: thread.id, turnId: approval.turnId ?? null,
      helperThreadId: approval.helperThreadId ?? null, ...(approval.activityTaskId ? { activityTaskId: approval.activityTaskId } : {}), status, reason });
  }

  _cancelApprovals(threadId, { turnId = null, includeHelpers = true, reason = 'approval_cancelled' } = {}) {
    for (const approval of [...this.approvals.values()]) if (approval.threadId === threadId
      && (turnId === null || approval.turnId === turnId) && (includeHelpers || !approval.helperThreadId))
      approval.respond('cancel', { reason });
  }

  _assertReady() {
    if (this.failure) throw this.failure;
    if (!this.ready) throw nativeError('CLAUDE_UNSUPPORTED', 'Claude runtime is not initialized');
  }

  _metadataText(value, max) {
    if (typeof value !== 'string' || !value.trim() || value.length > max || !value.isWellFormed() || /[\u0000-\u001f\u007f-\u009f]/.test(value)) return null;
    const secrets = [this.options.token, ...Object.entries(process.env)
      .filter(([key, item]) => /TOKEN|KEY|SECRET|PASSWORD|CREDENTIAL/i.test(key) && item).map(([, item]) => item)];
    if (secrets.some(secret => secret && value.includes(secret))) return null;
    return value.trim();
  }
}
