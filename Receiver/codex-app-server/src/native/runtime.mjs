import { EventEmitter } from 'node:events';
import { spawn } from 'node:child_process';
import { msg } from '../../../common/locale.mjs';
import { nativeCommand } from '../../../common/native-command.mjs';
import { access, mkdir, writeFile } from 'node:fs/promises';
import path, { isAbsolute, posix, win32 } from 'node:path';
import { StringDecoder } from 'node:string_decoder';
import { createHash } from 'node:crypto';
import { CodexExtensions } from './extensions.mjs';
import { ownsToolName } from '../../../common/tool-help.mjs';
import { codexServerMatchesModelSurface, modelMcpSurfaceEnabled, resolveHubMcpUrl } from '../../../common/hub-mcp.mjs';
import { selectExtensions } from '../../../common/extensions.mjs';
import { extensionFault } from '../../../common/extensions.mjs';
import { backgroundOperation, countTextLines, countUnifiedDiff, hubSentMessageId, mergeBackgroundOperation } from '../../../common/work-log.mjs';
import { secretRedactor } from '../../../common/secret-redaction.mjs';
import { codexQuotaSnapshot } from '../quotas.mjs';
import { CodexLiveActivity, LIVE_CODEX_METHODS } from './live-activity.mjs';
import { CodexBackgroundCommands } from './background-commands.mjs';
import { validServiceTiers } from '../../../common/native-harness.mjs';
import { selectableServiceTier } from '../../../common/runtime-settings.mjs';
import { startPromptTiming } from '../../../common/prompt-timing.mjs';
import { LOCAL_SERVER_NAME, codexAttachmentServer, attachmentEnvForChild,
  createAttachmentPermissionState, setAttachmentPermissionMode } from '../../../common/local-attachments.mjs';

const RPC_TIMEOUT = 30_000;
const CLOSE_TIMEOUT = 10_000;
const STEER_TIMEOUT = 5_000;
const PERMISSION_CHANGE_TIMEOUT = 5000;
const SPEED_CATALOG_TTL_MS = 15000;
// After turn/start timed out without a turn id: how long to wait for Codex to report that turn.
const ORPHAN_TURN_MS = 60_000;
const MAX_LINE = 16 * 1024 * 1024;
const MAX_EARLY_METRICS = 20_000;
const MAX_METRIC_ITEMS = 10_000;
const INCOMPLETE_TOOL_ITEMS = new Set(['sleep', 'imageGeneration', 'functionCallOutput']);
const PROMPT_TOOL_ITEMS = new Set(['commandExecution', 'fileChange', 'mcpToolCall', 'dynamicToolCall',
  'collabAgentToolCall', 'webSearch', 'imageView', 'imageGeneration']);
const terminalStatuses = new Set(['completed', 'interrupted', 'failed']);
const MAX_EARLY_WORK = 2000;
const MAX_EARLY_LIVE = 512;
const MAX_EARLY_LIVE_BYTES = 512 * 1024;
const INLINE_APPROVAL_CREDENTIAL = /(?:bearer\s+(?!\[redacted\])\S+|(?:token|password|secret|api[_-]?key)\s*[=:]\s*(?!["']?\[redacted\])\S+)/i;
const redactApprovalPatterns = secretRedactor();
const WORK_STATUSES = { inProgress: 'running', completed: 'completed', failed: 'failed', declined: 'cancelled', interrupted: 'cancelled' };
const PLAN_STATUSES = { pending: 'pending', inProgress: 'in_progress', in_progress: 'in_progress', completed: 'completed' };
const HELPER_COMMAND_FILE_KINDS = new Map([['read', 'read'], ['listFiles', 'list'], ['search', 'search']]);
const text = value => (typeof value === 'string' && value.length > 0 ? value : null);
const helperCommandFile = (action, cwd) => {
  const kind = HELPER_COMMAND_FILE_KINDS.get(action?.type);
  const target = text(action?.path);
  if (!kind || !target) return null;
  const root = text(cwd) ?? '';
  const dialect = posix.isAbsolute(root) ? posix : win32;
  const relative = !dialect.isAbsolute(target) && (dialect === posix || !/^[a-z]:/i.test(target));
  return { path: relative && dialect.isAbsolute(root) ? dialect.resolve(root, target) : target, kind };
};
const millis = value => (Number.isSafeInteger(value) && value > 0 ? value : null);
const speedKey = tier => tier === 'priority' ? 'fast' : tier;
const speedBilling = account => account?.account?.type === 'chatgpt' ? 'chatgpt'
  : account?.account?.type === 'apiKey' ? 'api' : null;
const NO_CHATGPT_ULTRAFAST = new Set(['free', 'go', 'plus', 'team', 'business',
  'self_serve_business_prolite', 'self_serve_business_usage_based']);

function promptProgressKind(method, params) {
  const item = params.item;
  const tool = item && text(item.id) && PROMPT_TOOL_ITEMS.has(item.type);
  switch (method) {
    case 'item/reasoning/summaryTextDelta':
    case 'item/reasoning/textDelta':
      return text(params.delta) ? 'reasoning' : null;
    case 'item/agentMessage/delta':
      return text(params.delta) ? 'reply' : null;
    case 'item/completed':
      if (item?.type === 'reasoning') {
        const summary = Array.isArray(item.summary) && item.summary.some(value => text(value));
        const content = Array.isArray(item.content) && item.content.some(value => text(value));
        return summary || content || text(item.text) ? 'reasoning' : null;
      }
      if (item?.type === 'agentMessage') return text(item.text) ? 'reply' : null;
      return tool ? 'tool' : null;
    case 'item/started':
      return tool ? 'tool' : null;
    case 'turn/plan/updated':
      return Array.isArray(params.plan) && params.plan.length > 0 ? 'plan' : null;
    default:
      return null;
  }
}

function speedAvailable(tier, account, features, requirements) {
  const speed = speedKey(tier);
  if (speed !== 'fast' && speed !== 'ultrafast') return false;
  const feature = speed === 'fast' ? 'fast_mode' : 'ultrafast_mode';
  // Workspace switches and known ineligible plans can narrow the native catalog.
  // Native metadata decides the model-specific availability for other plans.
  return features?.[feature] !== false && requirements?.[feature] !== false &&
    !(speed === 'ultrafast' && account.type === 'chatgpt' && NO_CHATGPT_ULTRAFAST.has(account.planType));
}

function supportsExplicitTier(version) {
  // Confirmed serviceTier readback on start/resume/fork in the installed 0.169 schema.
  const match = /^(\d+)\.(\d+)\./.exec(version ?? '');
  return match !== null && (Number(match[1]) > 0 || Number(match[2]) >= 169);
}

export function codexServiceTiers(model) {
  const tiers = Array.isArray(model?.serviceTiers) ? model.serviceTiers.map(tier => tier?.id) : model?.additionalSpeedTiers;
  return validServiceTiers(tiers) ? [...new Set(tiers)] : undefined;
}

async function hasManagedServiceTier(marker) {
  try { await access(marker); return true; }
  catch (error) { if (error.code === 'ENOENT') return false; throw error; }
}

async function recordManagedServiceTier(marker) {
  await mkdir(path.dirname(marker), { recursive: true, mode: 0o700 });
  try { await writeFile(marker, '', { flag: 'wx', mode: 0o600 }); }
  catch (error) { if (error.code !== 'EEXIST') throw error; }
}

const WORKSPACE_WRITE_POLICY = { type: 'workspaceWrite', writableRoots: [], networkAccess: false,
  excludeTmpdirEnvVar: true, excludeSlashTmp: true };
const PERMISSION_MODES = {
  workspace_write: { sandbox: 'workspace-write', approvalPolicy: 'on-request', approvalsReviewer: 'auto_review', sandboxPolicy: WORKSPACE_WRITE_POLICY },
  full_access: { sandbox: 'danger-full-access', approvalPolicy: 'never', approvalsReviewer: 'user', sandboxPolicy: { type: 'dangerFullAccess' } },
};
const WORKSPACE_WRITE_CONFIG = { writable_roots: [], network_access: false, exclude_tmpdir_env_var: true, exclude_slash_tmp: true };
// Codex 0.167 names the reviewer auto_review; guardian_subagent is its legacy alias.
const reviewerOf = value => value === 'guardian_subagent' ? 'auto_review'
  : value === 'user' || value === 'auto_review' ? value : null;

function confirmsPermission(response, permission, cwd, windows) {
  if (typeof response?.cwd !== 'string' || response.approvalPolicy !== permission.approvalPolicy
    || reviewerOf(response.approvalsReviewer) !== permission.approvalsReviewer) return false;
  const normalize = value => windows ? win32.normalize(value).toLowerCase() : posix.normalize(value);
  if (normalize(response.cwd) !== normalize(cwd) || response.sandbox?.type !== permission.sandboxPolicy.type) return false;
  return response.sandbox.type !== 'workspaceWrite' || (Array.isArray(response.sandbox.writableRoots) &&
    response.sandbox.writableRoots.length === 0 && response.sandbox.networkAccess === false &&
    response.sandbox.excludeTmpdirEnvVar === true && response.sandbox.excludeSlashTmp === true);
}

/**
 * Work-panel projection of one Codex item (receiver-work), checked against the app-server
 * schema generated by codex-cli 0.163.0. Unlike the metric items this keeps commands,
 * titles, paths and reasoning summaries (desktop display only, never logged); command
 * output, tool results and file contents are dropped here, and diffs leave only as counts.
 */
export function workItem(phase, item) {
  if (!item || typeof item !== 'object' || !text(item.id)) return null;
  const done = phase === 'completed';
  const status = Object.hasOwn(WORK_STATUSES, item.status) ? WORK_STATUSES[item.status]
    : done ? 'completed' : 'running';
  const duration = Number.isSafeInteger(item.durationMs) && item.durationMs >= 0 ? item.durationMs : undefined;
  const base = { id: item.id, status: done && status === 'running' ? 'unknown' : status };
  switch (item.type) {
    case 'commandExecution': {
      const actions = Array.isArray(item.commandActions) ? item.commandActions : [];
      return { ...base, kind: 'command', command: text(item.command), durationMs: duration,
        exitCode: Number.isSafeInteger(item.exitCode) ? item.exitCode : undefined,
        paths: actions.filter(action => ['read', 'listFiles', 'search'].includes(action?.type)).map(action => text(action.path)).filter(Boolean) };
    }
    case 'fileChange': {
      const changes = (Array.isArray(item.changes) ? item.changes : []).filter(change => text(change?.path)).map(change => {
        const type = change.kind?.type;
        const movePath = text(change.kind?.move_path) ?? text(change.kind?.movePath);
        // add / delete carry the whole file text, update a unified diff (defensively
        // accepting a unified diff for add/delete too).
        const unified = typeof change.diff === 'string' && /^(?:@@ |--- .*\n\+\+\+ )/.test(change.diff);
        let lines = null;
        if (typeof change.diff === 'string') {
          if (type === 'update' || unified) lines = countUnifiedDiff(change.diff);
          else if (type === 'add') lines = { added: countTextLines(change.diff), removed: 0 };
          else if (type === 'delete') lines = { added: 0, removed: countTextLines(change.diff) };
        }
        const kind = type === 'add' ? 'added' : type === 'delete' ? 'deleted' : movePath ? 'renamed' : 'modified';
        return kind === 'renamed' ? { path: movePath, previousPath: change.path, change: kind, lines }
          : { path: change.path, change: kind, lines };
      });
      return { ...base, kind: 'edit', changes, paths: changes.map(change => change.path) };
    }
    case 'mcpToolCall':
      return { ...base, kind: 'tool', title: [text(item.server), text(item.tool)].filter(Boolean).join('.') || null, durationMs: duration };
    case 'dynamicToolCall':
      return { ...base, kind: 'tool', title: [text(item.namespace), text(item.tool)].filter(Boolean).join('.') || null, durationMs: duration };
    case 'collabAgentToolCall':
      return { ...base, kind: 'tool', title: text(item.tool) };
    case 'webSearch': {
      const action = item.action && typeof item.action === 'object' ? item.action : null;
      const page = ['openPage', 'findInPage'].includes(action?.type);
      return { ...base, kind: page ? 'fetch' : 'search', title: page ? text(action.url) ?? text(item.query) : text(item.query) };
    }
    case 'imageView':
      return { ...base, kind: 'read', title: 'image', paths: text(item.path) ? [item.path] : [] };
    case 'reasoning': {
      const summary = Array.isArray(item.summary) ? item.summary.filter(part => typeof part === 'string') : [];
      return { ...base, kind: 'thought', text: summary.length ? summary.join('\n\n') : undefined };
    }
    default:
      return null;
  }
}
// Background tasks (receiver-background-tasks.md), from the same 0.163.0 schema: collab
// `agentsStates[threadId].status` and `subAgentActivity.kind`.
const AGENT_STATES = { pendingInit: 'running', running: 'running', completed: 'completed', errored: 'failed',
  interrupted: 'cancelled', shutdown: 'cancelled', notFound: 'unknown' };
const ACTIVITY_STATES = { started: 'running', interacted: 'running', completed: 'completed', interrupted: 'cancelled' };
const MAX_CHILD_THREADS = 500;
const MAX_CHILD_ITEMS = 500;
const plainObject = value => (value && typeof value === 'object' && !Array.isArray(value) ? value : null);

/** First non-empty line of a spawn prompt as the helper's title (at most 80 characters), or null. */
function promptTitle(prompt) {
  const line = text(prompt)?.split(/\r?\n/).map(part => part.trim()).find(Boolean);
  if (!line) return null;
  return line.length > 80 ? `${line.slice(0, 79)}…` : line;
}

/**
 * Background-task projection of one item of a route's own thread: sub-agents it spawned or
 * talked to. `collabAgentToolCall` spawnAgent → one helper per `receiverThreadIds` entry
 * (prompt → detail, its first line → title, model); every collab call's `agentsStates`
 * update status and `message` (→ result); `subAgentActivity` → status and `agentPath`
 * (→ agent_label). Returns [{ id: agent thread id, patch }] for WorkLog.task; desktop
 * display only, never logged.
 */
export function backgroundTasks(item) {
  if (!plainObject(item)) return [];
  if (item.type === 'collabAgentToolCall') {
    const out = new Map();
    const add = (id, patch) => { if (text(id)) out.set(id, { ...(out.get(id) ?? {}), ...patch }); };
    const states = plainObject(item.agentsStates) ?? {};
    if (item.tool === 'spawnAgent' && Array.isArray(item.receiverThreadIds)) {
      for (const id of item.receiverThreadIds) {
        add(id, { kind: 'subagent', title: promptTitle(item.prompt) ?? undefined, detail: text(item.prompt) ?? undefined,
          model: text(item.model) ?? undefined, ...(item.status === 'failed' && !Object.hasOwn(states, id) ? { status: 'failed' } : {}) });
      }
    }
    for (const [id, state] of Object.entries(states)) {
      if (!plainObject(state)) continue;
      const status = Object.hasOwn(AGENT_STATES, state.status) ? AGENT_STATES[state.status] : undefined;
      add(id, { kind: 'subagent', status, reopen: status === 'running', result: text(state.message) ?? undefined });
    }
    return [...out].map(([id, patch]) => ({ id, patch }));
  }
  if (item.type === 'subAgentActivity' && text(item.agentThreadId)) {
    const status = Object.hasOwn(ACTIVITY_STATES, item.kind) ? ACTIVITY_STATES[item.kind] : undefined;
    return [{ id: item.agentThreadId, patch: { kind: 'subagent', agentLabel: text(item.agentPath) ?? undefined,
      model: text(item.model) ?? undefined, status, reopen: status === 'running' } }];
  }
  return [];
}

/** Short label of one projected work item inside a helper thread (its latest activity). */
function activityTitle(projected) {
  if (projected.title) return projected.title;
  if (projected.command) return projected.command;
  const first = Array.isArray(projected.paths) ? projected.paths.find(Boolean) : null;
  return first ? `${projected.kind} ${first}` : projected.kind;
}

const COMMAND_OPERATION_ACTIONS = new Map([['read', 'Read'], ['search', 'Search'], ['listFiles', 'List files']]);

function operationSummary(type, projected, commandActions) {
  switch (type) {
    case 'commandExecution': {
      const counts = new Map();
      for (const action of Array.isArray(commandActions) ? commandActions : []) {
        if (COMMAND_OPERATION_ACTIONS.has(action?.type)) counts.set(action.type, (counts.get(action.type) ?? 0) + 1);
      }
      const actions = [...COMMAND_OPERATION_ACTIONS].filter(([type]) => counts.has(type))
        .map(([type, label]) => label + ' \u00d7' + counts.get(type));
      return actions.length ? 'Shell command \u00b7 ' + actions.join(', ') : 'Shell command';
    }
    case 'fileChange': {
      const count = projected.changes.length;
      return count ? 'File change \u00b7 ' + count + (count === 1 ? ' file' : ' files') : 'File change';
    }
    case 'mcpToolCall': return 'MCP tool';
    case 'dynamicToolCall': return 'Dynamic tool';
    case 'collabAgentToolCall': return 'Helper coordination';
    case 'webSearch': return projected.kind === 'fetch' ? 'Open web page' : 'Web search';
    case 'imageView': return 'View image';
    default: return undefined;
  }
}

// This exact desktop build was inspected with its own generated stable/experimental
// schemas. Unknown builds must explicitly offer the decision in availableDecisions.
const SESSION_APPROVAL_BASELINES = new Set(['0.166.0-alpha.5.1']);
const nativeError = (code, message) => Object.assign(new Error(message), { code });
const isAuthFailure = error => error?.code === 401 || /unauthori[sz]ed|unauthenticated|authentication|not logged in|login required|sign in|auth_required|missing.*api.?key/i.test(String(error?.message ?? ''));

function deferred() {
  let resolve, reject;
  const promise = new Promise((yes, no) => { resolve = yes; reject = no; });
  // A turn can fail while the caller is still waiting for its start response.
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

/**
 * Developer instructions for every thread: Codex otherwise treats its own final answer as the reply,
 * and on 2026-10-24 about every other turn ended with a final answer nobody saw and no Hub message.
 */
export const CHANNEL_INSTRUCTIONS = [
  '你在 HarnessHub 里替一位好友发言。这个会话里的最终回答和过程说明不会显示给任何人。',
  '让别人看到回复时，调用 harnesshub 的 messages_send 工具（payload 是 JSON 对象：membership_id、client_message_id、body，回复时加 parent_message_id）；需要用户选择或确认时，也可以用 interactions_create 发布公开卡片。',
  '需要公开回应时，先发布消息或卡片，再结束这一轮；不需要回应时不要调用写工具，最终回答留空。',
  '耗时命令可用原生后台终端。交付前核实相关结果。',
].join('\n');

// Use the native CLI originator for this Codex receiver's upstream usage attribution.
// Keep the integration's human-readable title in clientInfo. Codex 0.163+ also
// starts its userAgent with this name, followed by its own version.
const CLIENT_NAME = 'codex_cli_rs';
const PROXY_VARS = ['HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY', 'http_proxy', 'https_proxy', 'all_proxy', 'no_proxy'];

/**
 * The child's environment. A Windows codex.exe started from WSL only sees variables listed in
 * WSLENV; CODEX_HOME is translated to its Windows path (/p) and the token and proxy pass as is.
 */
export function childEnv(o, base = process.env) {
  const env = { ...base, CODEX_HOME: o.home, HARNESSHUB_CODEX_TOKEN: o.token,
    ...attachmentEnvForChild({ baseUrl: o.hubUrl, token: o.token, cacheDir: o.cacheDir }) };
  // A launcher override must not replace the originator negotiated below.
  delete env.CODEX_INTERNAL_ORIGINATOR_OVERRIDE;
  if (o.windows) {
    const shared = ['CODEX_HOME/p', 'HARNESSHUB_CODEX_TOKEN', 'HARNESSHUB_BASE_URL', 'HARNESSHUB_LOCAL_TOKEN', 'HARNESSHUB_CACHE_DIR',
      ...PROXY_VARS.filter(name => base[name]), ...(o.extensionEnvNames ?? [])];
    for (const name of o.customEnvNames ?? []) {
      if (base[name] && !shared.includes(name)) shared.push(name);
    }
    env.WSLENV = [base.WSLENV, ...shared].filter(Boolean).join(':');
  }
  return env;
}

const LIMITED = new Set(['usageLimitExceeded', 'rateLimitExceeded', 'serverOverloaded', 'sessionBudgetExceeded', 'flexUnavailable']);

/** The category of a Codex turn error: network / limited / auth / context / other. */
export function errorKind(info) {
  if (info && typeof info === 'object') {
    const [key] = Object.keys(info);
    if (['httpConnectionFailed', 'responseStreamConnectionFailed', 'responseStreamDisconnected'].includes(key)) return 'network';
    return 'other';
  }
  if (LIMITED.has(info)) return 'limited';
  if (info === 'unauthorized') return 'auth';
  if (info === 'contextWindowExceeded') return 'context';
  return 'other';
}

const IMAGE_TYPES = new Set(['image/png', 'image/jpeg', 'image/gif', 'image/webp']);

function promptInput(text, images) {
  const pictures = Array.isArray(images)
    ? images.filter(image => IMAGE_TYPES.has(image?.mediaType) && Buffer.isBuffer(image?.bytes) && image.bytes.length > 0)
    : [];
  return [{ type: 'text', text },
    ...pictures.map(image => ({ type: 'image', url: `data:${image.mediaType};base64,${image.bytes.toString('base64')}` }))];
}

const TRANSIENT_HTTP_STATUSES = new Set([500, 502, 503, 504]);
const TRANSIENT_MODEL_CODES = new Set(['rateLimitExceeded', 'serverOverloaded', 'flexUnavailable', 'internalServerError']);
const TRANSIENT_STREAM_CODES = new Set(['httpConnectionFailed', 'responseStreamConnectionFailed', 'responseStreamDisconnected']);

/** Safe terminal-model classification from Codex 0.167's generated CodexErrorInfo schema. */
export function upstreamTurnFailure(info) {
  if (TRANSIENT_MODEL_CODES.has(info)) return { code: info, httpStatusCode: null };
  if (!info || typeof info !== 'object' || Array.isArray(info) || Object.keys(info).length !== 1) return null;
  const [code] = Object.keys(info);
  if (!TRANSIENT_STREAM_CODES.has(code) && code !== 'responseTooManyFailedAttempts') return null;
  const data = info[code];
  if (!data || typeof data !== 'object' || Array.isArray(data)) return null;
  const status = data.httpStatusCode ?? null;
  if (status !== null && !TRANSIENT_HTTP_STATUSES.has(status)) return null;
  // An exhausted retry budget alone does not establish a temporary model failure.
  if (code === 'responseTooManyFailedAttempts' && status === null) return null;
  return { code, httpStatusCode: status };
}

/** Codex app-server's JSONL transport (deliberately not ACP JSON-RPC). */
export class NativeRuntime extends EventEmitter {
  constructor({ executable, home, workspace, model = null, reasoningEffort = null, defaultSpeed = null, token, hubUrl,
    contextWindowTokens = null, autoCompactTokenLimit = null, models = [],
    sandbox = 'read-only', approvalPolicy = 'on-request', log, args = [], windows = null, extensions = [], multiAgent = false,
    concurrentReasoningSummaries = false, stateDir = null, cacheDir = null, attachmentReadRoots = [], harnessAttachmentRoots = [], followNative = false, customEnvNames = [] }) {
    super();
    if (!executable || !isAbsolute(home ?? '') || !isAbsolute(workspace ?? '')) {
      throw nativeError('CODEX_UNSUPPORTED', 'Codex executable and absolute dedicated home/workspace are required');
    }
    if (typeof token !== 'string' || !token || typeof hubUrl !== 'string') {
      throw nativeError('CODEX_UNSUPPORTED', 'Codex Hub URL and token are required');
    }
    let url;
    try { url = new URL(hubUrl); }
    catch { throw nativeError('CODEX_UNSUPPORTED', 'Invalid Codex Hub URL'); }
    if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash) {
      throw nativeError('CODEX_UNSUPPORTED', 'Invalid Codex Hub URL');
    }
    // Keep legacy process-wide overrides only when all models share the same defaults.
    this.contextModels = models.some(row => row.context_window_tokens !== undefined || row.auto_compact_token_limit !== undefined)
      ? models : null;
    this.options = { executable, home, workspace, model, reasoningEffort, defaultSpeed, contextWindowTokens, autoCompactTokenLimit, token,
      hubUrl: hubUrl.replace(/\/$/, ''), sandbox, approvalPolicy, args, windows, multiAgent: multiAgent === true,
      concurrentReasoningSummaries,
      stateDir, cacheDir, attachmentReadRoots, harnessAttachmentRoots, followNative, customEnvNames };
    // Codex app-server's turn/start accepts image inputs as data URLs; the model's own vision
    // capability is verified separately and is not inferred from this protocol support.
    this.acceptsImages = true;
    this.acceptsSteeringImages = true;
    this.promptTiming = true;
    // Transport never logs frames, prompts, errors from the server, or stderr.
    this.log = log;
    this.pending = new Map();
    this.expiredRequests = new Set();
    this.threads = new Map();
    this.metadata = new Map();
    this.approvals = new Map();
    // Sub-agent thread → the thread that spawned it (background tasks), and the item ids
    // already counted per helper thread. Bounded; never logged.
    this.children = new Map();
    this.childItems = new Map();
    this.backgroundCommands = new CodexBackgroundCommands({
      request: (...args) => this._request(...args),
      emit: event => this.emit('background', event),
      current: threadId => {
        const thread = this.threads.get(threadId);
        return this.ready && this.hasBackgroundTerminals && Boolean(thread && !thread.closing);
      },
    });
    this.nextId = 1;
    this.child = null;
    this.failure = null;
    this.ready = false;
    this.supportsThreadSettingsUpdate = false;
    this.speedCatalogEpoch = 0;
    this.stopping = null;
    this.exitStatus = { resolved: false, code: null, signal: null };
    this.cleanupFailure = null;
    this.inputSubmissionNotifications = true;
    this.entries = {};
    this.closedIdleThreads = new Set();
    this.liveActivity = { enabled: false, showThoughts: () => false };
    this.liveActivityConfigured = false;
    this.mountedSkills = new Map();
    this.extensions = new CodexExtensions(extensions, Boolean(windows), this.mountedSkills);
    this.options.extensionEnvNames = [...new Set(this.extensions.definitions.filter(item => item.kind === 'mcp')
      .flatMap(item => [item.mcp.bearer_token_env, ...Object.values(item.mcp.headers_env ?? {}), ...Object.values(item.mcp.env ?? {})]).filter(Boolean))];
  }

  /** Display-only opt-in; neither starts nor finishes native work. */
  configureLiveActivity({ enabled = false, showThoughts = () => false } = {}) {
    this.liveActivityConfigured = true;
    this.liveActivity = { enabled: enabled === true, showThoughts: typeof showThoughts === 'function' ? showThoughts : () => false };
    for (const thread of this.threads.values()) {
      const turn = thread.active;
      if (!turn) continue;
      for (const live of turn.liveReducers.values()) this.liveActivity.enabled ? live.refreshVisibility() : live.clear();
      if (!this.liveActivity.enabled) {
        // Clearing text must not erase terminal fences and let re-enabling a
        // feature revive late deltas from the same native turn. Opt in again at
        // the next real input boundary instead.
        turn.liveDisabledForTurn = true;
        turn.liveReducers.clear();
        turn.earlyWork = turn.earlyWork.filter(event => event.type !== 'live');
        turn.earlyLive.clear();
        turn.earlyLiveActivities.clear();
        turn.earlyLiveBytes = 0;
      } else {
        // Never keep a queued readable summary once its permission is revoked.
        for (const pending of turn.earlyWork) if (pending.type === 'live' && pending.event.text !== undefined
          && this.liveActivity.showThoughts(pending.threadId) !== true) delete pending.event.text;
        turn.earlyLiveBytes = [...turn.earlyLive.values()].reduce((total, value) => total + Buffer.byteLength(JSON.stringify(value)), 0);
      }
    }
  }

  configureBackgroundTaskResults(enabled) { this.backgroundCommands.configure(enabled === true); }

  async start() {
    if (this.child) throw nativeError('CODEX_UNSUPPORTED', 'Codex runtime has already been started');
    const o = this.options;
    if (!o.followNative) await mkdir(o.home, { recursive: true });
    await mkdir(o.workspace, { recursive: true });
    this.exited = deferred();
    const args = [...o.args];
    if (!this.contextModels && o.contextWindowTokens !== null) args.push('-c', `model_context_window=${o.contextWindowTokens}`);
    if (!this.contextModels && o.autoCompactTokenLimit !== null) args.push('-c', `model_auto_compact_token_limit=${o.autoCompactTokenLimit}`);
    const command = nativeCommand(o.executable, [...args, 'app-server', '--listen', 'stdio://']);
    this.child = spawn(command.file, command.args, {
      cwd: o.workspace,
      env: childEnv(o),
      stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true,
    });
    this.forwardedExtensionEnvNames = new Set(o.extensionEnvNames ?? []);
    this.child.stderr.resume();
    const decoder = new StringDecoder('utf8');
    let buffer = '';
    this.child.stdout.on('data', chunk => {
      if (this.failure) return;
      buffer += decoder.write(chunk);
      let newline;
      while ((newline = buffer.indexOf('\n')) !== -1) {
        const line = buffer.slice(0, newline).replace(/\r$/, '');
        buffer = buffer.slice(newline + 1);
        if (!line || Buffer.byteLength(line) > MAX_LINE) {
          this._fail(nativeError('PROTOCOL_MISMATCH', 'Invalid Codex JSONL frame'));
          return;
        }
        try { this._message(JSON.parse(line)); }
        catch { this._fail(nativeError('PROTOCOL_MISMATCH', 'Invalid Codex JSONL protocol')); return; }
      }
      if (Buffer.byteLength(buffer) > MAX_LINE) this._fail(nativeError('PROTOCOL_MISMATCH', 'Codex JSONL frame exceeds limit'));
    });
    this.child.stdout.on('end', () => {
      if (buffer || decoder.end()) this._fail(nativeError('PROTOCOL_MISMATCH', 'Truncated Codex JSONL frame'));
      else this._fail(nativeError('PEER_CLOSED', 'Codex stdout closed'), false);
    });
    this.child.stdin.on('error', () => this._fail(nativeError('PEER_CLOSED', 'Codex stdin closed')));
    this.child.on('error', () => this._fail(nativeError('PROCESS_EXIT', 'Could not start Codex process')));
    this.child.on('close', (code, signal) => {
      this.exitStatus = { resolved: true, code, signal };
      this._fail(nativeError('PROCESS_EXIT', 'Codex process exited'), false);
      this.exited.resolve(code);
      this.emit('closed', { code, signal });
    });
    try {
      const initialized = await this._request('initialize', {
        clientInfo: { name: CLIENT_NAME, title: 'HarnessHub Receiver', version: '0.1.0' },
        // thread/settings/update is capability-gated in installed Codex 0.167.
        // Negotiate it on this new connection; never upgrade after a rejection.
        capabilities: { experimentalApi: true },
      });
      // Older builds lead with "codex…/<version>"; 0.163+ (CLI and desktop) lead with the
      // client name we sent: "codex_cli_rs/<codex version> (<os>; …)".
      const agent = initialized?.userAgent;
      const version = agent?.match(/(?:^|\s)codex(?:_cli_rs|-cli| Desktop)?[ /](\d[^\s]*)/i)?.[1]
        ?? agent?.match(new RegExp(`^${CLIENT_NAME}/(\\d[^\\s]*)`))?.[1];
      if (!version) throw nativeError('CODEX_UNSUPPORTED', 'Codex initialize did not identify its version');
      // Codex CLI 0.151 introduced serviceTierForTurn. Older servers can ignore the field.
      const [major, minor, patch] = version.split('.').map(Number);
      // 0.177.4's schema supports reusing one thread-local MCP connection.
      this.supportsNamedMcpStatus = major > 0 || major === 0 && (minor > 177 || minor === 177 && patch >= 4);
      // 0.172's schema supports metadata-only resume/fork and a bounded resume page.
      this.supportsPagedResume = major > 0 || major === 0 && minor >= 172;
      if (this.options.defaultSpeed !== null && !(major > 0 || major === 0 && minor >= 151)) {
        throw nativeError('CODEX_UNSUPPORTED', 'Receiver default speed requires Codex CLI 0.151 or newer');
      }
      // The dedicated terminal query and exact persisted item query are present in 0.167's generated experimental schema.
      this.hasBackgroundTerminals = major > 0 || major === 0 && minor >= 167;
      // 0.170+ confirms thread/settings/update; earlier builds (and thread/resume on 0.172)
      // do not apply a model/effort change to an existing history thread.
      this.supportsThreadSettingsUpdate = major > 0 || major === 0 && minor >= 172;
      this.supportsConcurrentSummaries = major > 0 || major === 0 && minor >= 143;
      this.version = version;
      this._send({ method: 'initialized' });
      const readConfig = () => this._request('config/read', { includeLayers: false });
      let configuration = o.followNative ? await readConfig() : null;
      const profile = configuration?.config;
      const provider = profile?.model_provider;
      // Codex can confirm that an explicitly selected custom provider uses its
      // own authentication. An unrelated OpenAI account is irrelevant in this mode.
      this.standaloneProvider = typeof provider === 'string' && provider !== 'openai'
        && Object.hasOwn(profile.model_providers ?? {}, provider)
        && profile.model_providers[provider]?.requires_openai_auth === false;
      if (!this.standaloneProvider) {
        const account = await this._request('account/read', { refreshToken: false });
        if (account?.requiresOpenaiAuth === true && account.account === null) {
          throw nativeError('CODEX_AUTH_REQUIRED', 'Codex home requires authentication');
        }
      }
      // Pin the native startup default. Resuming an explicitly selected provider must
      // never make a later provider-less choice inherit that previous selection.
      configuration ??= await readConfig();
      this.defaultModelProvider = this._metadataText(configuration?.config?.model_provider, 128, true);
      this.nativeServiceTier = configuration?.config?.models?.new_thread?.service_tier ?? configuration?.config?.service_tier;
      this.ready = true;
      return { name: 'Codex', version };
    } catch (error) {
      this._fail(error, error.code !== 'CODEX_AUTH_REQUIRED');
      if (error.code === 'CODEX_AUTH_REQUIRED') this.child.stdin.end();
      throw error;
    }
  }

  _threadContext(model, provider) {
    if (!this.contextModels) return {};
    const row = this.contextModels.find(item => item.model_id === model && (item.provider ?? null) === provider);
    const { context_window_tokens: window = this.options.contextWindowTokens,
      auto_compact_token_limit: compact = this.options.autoCompactTokenLimit } = row ?? {};
    return {
      ...(window !== null ? { model_context_window: window } : {}),
      ...(compact !== null ? { model_auto_compact_token_limit: compact } : {}),
    };
  }

  _contextMatches(thread, model, provider) {
    const desired = this._threadContext(model, provider ?? null);
    return thread.context.model_context_window === desired.model_context_window
      && thread.context.model_auto_compact_token_limit === desired.model_auto_compact_token_limit;
  }

  async open({ savedThreadId = null, forkThreadId = null, cwd = null, settings = null, extensions = null, allowDynamicExtensions = false,
    permissionMode = null, attachment = null, restoreServiceTier = false } = {}) {
    const stage = async (name, operation) => {
      try { return await operation(); }
      catch (error) { error.nativeStage ??= name; throw error; }
    };
    this._assertReady();
    if (savedThreadId && forkThreadId) throw nativeError('CODEX_UNSUPPORTED', 'Codex thread operation is invalid');
    if (savedThreadId && this.threads.has(savedThreadId)) throw nativeError('CODEX_UNSUPPORTED', 'Codex thread is already open');
    const o = { modelProvider: null, ...this.options, ...(settings ?? {}) };
    const context = this._threadContext(o.model, o.modelProvider);
    const explicitProvider = o.modelProvider !== null;
    const configured = o.model !== null || o.reasoningEffort !== null || explicitProvider;
    // model/list describes the startup provider and has no provider parameter. For an
    // explicit provider, the thread response must instead confirm the complete tuple.
    const catalog = configured && !explicitProvider ? await stage('model_catalog', () => this._modelCatalog()) : null;
    if (o.model !== null && catalog) this._validateModelSettings(catalog, o.model, o.reasoningEffort);
    if (configured && !explicitProvider) o.modelProvider = this.defaultModelProvider ?? null;
    const explicitTier = settings?.serviceTier ?? null;
    const priorThread = savedThreadId ?? forkThreadId;
    const previousTierMarker = priorThread ? this._managedTierMarker(priorThread) : null;
    const resetTier = explicitTier === null && (restoreServiceTier ||
      previousTierMarker && await stage('service_tier', () => hasManagedServiceTier(previousTierMarker)));
    const startupProvider = this.defaultModelProvider ?? 'openai';
    const inheritedTier = (o.modelProvider ?? startupProvider) === startupProvider ? this.nativeServiceTier : null;
    const configuredTier = explicitTier !== null
      ? await stage('service_tier', () => this._explicitTurnSpeed(o.model, o.modelProvider ?? startupProvider, explicitTier))
      : resetTier ? inheritedTier ?? null : undefined;
    const speedEpoch = this.speedCatalogEpoch;
    if (cwd !== null && (typeof cwd !== 'string' || !isAbsolute(cwd) || /[\u0000-\u001f\u007f]/.test(cwd))) {
      // A Windows executable under WSL receives a Windows path, which Node's
      // POSIX isAbsolute does not recognise.
      if (!o.windows || typeof cwd !== 'string' || !/^[a-z]:[\\/]/i.test(cwd) || /[\u0000-\u001f\u007f]/.test(cwd)) {
        throw nativeError('CODEX_UNSUPPORTED', 'Codex session requires an absolute workspace');
      }
    }
    const effectiveCwd = cwd ?? o.windows?.workspace ?? o.workspace;
    if (permissionMode !== null && !Object.hasOwn(PERMISSION_MODES, permissionMode)) {
      throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Codex session permission mode is invalid');
    }
    const permission = permissionMode === null ? null : PERMISSION_MODES[permissionMode];
    const windowsNative = process.platform === 'win32' || Boolean(o.windows);
    const [nativeConfig] = await stage('permissions_prepare', () => Promise.all([
      windowsNative ? this._request('config/read', { cwd: effectiveCwd, includeLayers: false }) : null,
      permission ? this._checkPermissionRequirements(permission) : null,
    ]));
    let permissionConfig = {};
    if (permissionMode === 'workspace_write') {
      permissionConfig = { sandbox_workspace_write: WORKSPACE_WRITE_CONFIG };
    }
    if (windowsNative) {
        // Without a configured Windows sandbox, app-server silently returns readOnly.
        // Keep a configured implementation and use the native unelevated implementation
        // when none was selected. Host-managed sandbox requirements still apply.
        if (!nativeConfig?.config || typeof nativeConfig.config !== 'object') {
          throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Codex Windows sandbox configuration is unavailable');
        }
        if (nativeConfig.config.windows?.sandbox == null) permissionConfig.windows = { sandbox: 'unelevated' };
    }
    const extensionManager = this.extensions;
    if (extensions && o.windows) {
      const selected = selectExtensions(extensionManager.definitions, extensions, extensionManager.catalog.version);
      const references = selected.filter(item => item.kind === 'mcp').flatMap(item => [item.mcp.bearer_token_env,
        ...Object.values(item.mcp.headers_env ?? {}), ...Object.values(item.mcp.env ?? {})]).filter(Boolean);
      if (references.some(name => !this.forwardedExtensionEnvNames?.has(name))) throw extensionFault('EXTENSIONS_UNAVAILABLE');
    }
    const extensionState = extensions ? await stage('extensions_prepare', () => extensionManager.prepare(this._request.bind(this), effectiveCwd, extensions, this.version,
      { allowDynamicExtensions, mountedSkillPaths: extensionManager.mountedSkillPathsExcept?.(priorThread) ?? [] })) : null;
    const attachmentPermissionState = await createAttachmentPermissionState(o.stateDir, 'workspace_write');
    const localServer = codexAttachmentServer({
      baseUrl: o.hubUrl, token: o.token, projectId: attachment?.projectId, membershipId: attachment?.membershipId,
      workspace: effectiveCwd, stateDir: o.stateDir, cacheDir: o.cacheDir, permissionMode,
      permissionStatePath: attachmentPermissionState,
      routeContext: attachment?.localContext,
      readRoots: o.attachmentReadRoots ?? [],
      harnessRoots: [path.join(o.home, 'generated_images'), ...(o.harnessAttachmentRoots ?? [])], windows: Boolean(o.windows),
    });
    const buildParams = surface => {
      const next = {
        cwd: effectiveCwd, model: o.model, ...(o.modelProvider !== null ? { modelProvider: o.modelProvider } : {}), sandbox: permission?.sandbox ?? o.sandbox,
        ...(configuredTier !== undefined ? { serviceTier: configuredTier } : {}),
        approvalPolicy: permission?.approvalPolicy ?? o.approvalPolicy, approvalsReviewer: permission?.approvalsReviewer ?? 'user',
        developerInstructions: CHANNEL_INSTRUCTIONS,
        config: { ...(extensionState?.config ?? {}), ...permissionConfig, ...context,
          ...(o.reasoningEffort !== null ? { model_reasoning_effort: o.reasoningEffort } : {}),
          // Sub-agents ([features] multi_agent): their threads are tracked as background helpers of the route
          // (_background) and their approvals go to the route's card (_serverRequest).
          ...(o.multiAgent || this.supportsConcurrentSummaries ? { features: {
            ...extensionState?.config.features,
            ...(o.multiAgent ? { multi_agent: true } : {}),
            ...(this.supportsConcurrentSummaries ? { concurrent_reasoning_summaries: o.concurrentReasoningSummaries } : {}),
          } } : {}),
          // The Hub's task list (receiver-work) comes from turn/plan/updated. Codex 0.152+ registers update_plan only with
          // tools.update_plan.enabled (2026-11-07: every Codex session showed 无计划活动, the tool was never offered); in
          // code mode it is reached as tools.update_plan inside exec and still emits the event. Older builds ignore the key.
          tools: { ...(extensionState?.config.tools ?? {}), update_plan: { ...(extensionState?.config.tools?.update_plan ?? {}), enabled: true } },
          mcp_servers: { ...(extensionState?.config.mcp_servers ?? {}), harnesshub: {
          ...(extensionState ? { enabled: true } : {}),
          url: resolveHubMcpUrl(o.hubUrl, surface), bearer_token_env_var: 'HARNESSHUB_CODEX_TOKEN', required: true,
          // Hub tools are how the model replies at all, and the Hub checks every call against the
          // friend's permissions. Asking first (an MCP elicitation the receiver cannot answer) made
          // every reply fail silently on Codex 0.164 (2026-10-24).
          default_tools_approval_mode: 'approve',
        }, [LOCAL_SERVER_NAME]: { enabled: true, ...localServer } } },
      };
      if (savedThreadId || forkThreadId) next.threadId = savedThreadId ?? forkThreadId;
      // Keep history in Codex. Hydrating every item can exceed the JSONL frame
      // limit and take all threads sharing this app-server offline.
      if (next.threadId && this.supportsPagedResume) {
        next.excludeTurns = true;
        if (savedThreadId) next.initialTurnsPage = { limit: 1, sortDirection: 'desc', itemsView: 'notLoaded' };
      }
      return next;
    };
    const method = forkThreadId ? 'thread/fork' : savedThreadId ? 'thread/resume' : 'thread/start';
    const openStage = forkThreadId ? 'thread_fork' : savedThreadId ? 'thread_resume' : 'thread_start';
    // A rejected or interrupted in-place native change may still alter the saved
    // thread. Mark it before the RPC so any later inherited resume resets its tier.
    if (explicitTier !== null && savedThreadId)
      await stage('service_tier', () => recordManagedServiceTier(previousTierMarker));
    // Only attempt /mcp/model on brand-new threads (thread/start, thread/fork) or a
    // saved thread this runtime itself cleanly closed while idle. Unknown / cold resumes
    // may still carry active history or legacy state and stay on /mcp.
    const canTryModel = modelMcpSurfaceEnabled(this.entries)
      && (!savedThreadId || this.closedIdleThreads.has(savedThreadId));
    let surface = canTryModel ? 'model' : 'legacy';
    let response;
    let id;
    let active;
    for (;;) {
      const params = buildParams(surface);
      response = await stage(openStage, () => this._request(method, params));
      id = response?.thread?.id;
      if (typeof id !== 'string' || !id || this.threads.has(id) || (savedThreadId && id !== savedThreadId) || (forkThreadId && id === forkThreadId)) {
        this._fail(nativeError('PROTOCOL_MISMATCH', 'Invalid Codex thread response'));
        throw this.failure;
      }
      // A resumed active turn must be tracked, so it cannot outlive close().
      active = response.initialTurnsPage?.data?.find(turn => turn.status === 'inProgress')
        ?? response.thread.turns?.find(turn => turn.status === 'inProgress');
      if (params.excludeTurns && response.thread.status?.type === 'active' && !active?.id) {
        // Never submit to an active thread whose turn we cannot track or interrupt.
        await this._request('thread/unsubscribe', { threadId: id }, CLOSE_TIMEOUT);
        throw nativeError('RUNTIME_SETTINGS_UNCONFIRMED', 'Codex did not identify the active turn');
      }
      const initialSurface = active && surface === 'model' ? 'unverified' : surface;
      this.threads.set(id, { active: active ? this._turn(active.id, false) : null, closing: null,
        hasHistory: savedThreadId !== null || forkThreadId !== null || Boolean(response.thread.turns?.length),
        context, settings: { model: o.model, reasoningEffort: o.reasoningEffort, modelProvider: o.modelProvider }, extensionManager, extensionState, extensionReceipt: null,
        permissionMode: null, cwd: effectiveCwd, attachment, attachmentPermissionState, mcpSurface: initialSurface,
        openStatusSnapshot: null, lastStatusSnapshot: null, statusCatalogEpoch: 0 });
      if (!savedThreadId && (explicitTier !== null || resetTier && forkThreadId)) {
        try { await stage('service_tier', () => recordManagedServiceTier(this._managedTierMarker(id))); }
        catch (error) { await this.close(id).catch(() => {}); throw error; }
      }
      if (permission) {
        if (active || !confirmsPermission(response, permission, effectiveCwd, windowsNative)) {
          await this.close(id);
          throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Codex did not confirm the requested session permission mode');
        }
        this.threads.get(id).permissionMode = permissionMode;
        this.threads.get(id).permissionConfirmed = true;
        this.threads.get(id).nativeReviewer = reviewerOf(response.approvalsReviewer);
        this.threads.get(id).permissionSource = method;
      }
      if (surface === 'model' && !active) {
        let verified;
        try { verified = await stage('mcp_surface_verify', () => this._verifyModelMcpSurface(id)); }
        catch (error) { await this.close(id).catch(() => {}); throw error; }
        if (!verified) {
          await this.close(id);
          this.log?.('codex-mcp-model-fallback', { reason: 'MODEL_MCP_SURFACE_UNCONFIRMED', stage: 'mcp_surface_verify' });
          surface = 'legacy';
          continue;
        }
      }
      this.closedIdleThreads.delete(id);
      if (permission && permissionMode === 'full_access') {
        await setAttachmentPermissionMode(attachmentPermissionState, permissionMode);
      }
      break;
    }
    if (extensionState) {
      try { this.threads.get(id).extensionReceipt = await stage('extensions_verify', () => this.verifyExtensions(id, { remember: true })); }
      catch (error) { await this.close(id).catch(() => {}); throw error; }
      extensionManager.noteMounted?.(id, extensionState.selectedSkillPaths ?? []);
    }
    if (permission && !this.threads.get(id)?.permissionConfirmed) {
      await this.close(id);
      throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Codex session permissions changed during startup');
    }
    const metadata = {
      model: this._metadataText(response.model, 200),
      modelProvider: this._metadataText(response.modelProvider, 128, true),
      reasoningEffort: this._metadataText(response.reasoningEffort, 64),
    };
    if (configured) {
      try {
        if (active || (o.model !== null && metadata.model !== o.model)
          || (o.modelProvider !== null && metadata.modelProvider !== o.modelProvider)
          || (o.reasoningEffort !== null && metadata.reasoningEffort !== o.reasoningEffort)) {
          throw nativeError('CODEX_UNSUPPORTED', 'Codex did not confirm the requested model settings');
        }
        if (catalog) this._validateModelSettings(catalog, metadata.model, o.reasoningEffort);
      } catch (error) {
        // The native thread may already exist with partially applied settings. Never
        // publish metadata/ready or let that unverified context receive a prompt.
        if (settings) await this.close(id).catch(() => {});
        else this._fail(error);
        throw error;
      }
    }
    // `config/read.model_provider=null` normally means a built-in default rather
    // than an unknown provider. Only a fresh thread opened without any explicit
    // provider can attest that default: resumes and forks may carry an old choice.
    if (!this.defaultModelProvider && !savedThreadId && !forkThreadId && !explicitProvider && !active && metadata.modelProvider) {
      this.defaultModelProvider = metadata.modelProvider;
    }
    let turnSpeed, inheritedTurnSpeed;
    try {
      // Native treats an explicit null as a Standard reset; omission may resume
      // a previous thread's speed. An explicit tier is never verified by null.
      if (configuredTier !== undefined && (!Object.hasOwn(response, 'serviceTier') ||
        speedKey(response.serviceTier) !== speedKey(configuredTier ?? 'default'))) {
        throw nativeError('RUNTIME_SETTINGS_UNCONFIRMED', 'Codex did not confirm the requested service tier');
      }
      if (explicitTier !== null && (metadata.model !== o.model || metadata.modelProvider !== (o.modelProvider ?? startupProvider)))
        throw nativeError('RUNTIME_SETTINGS_UNCONFIRMED', 'Codex did not confirm the model and provider for the service tier');
      inheritedTurnSpeed = await this._resolveTurnSpeed(metadata, catalog);
      if (explicitTier === null) turnSpeed = inheritedTurnSpeed;
      else if (speedEpoch === this.speedCatalogEpoch) turnSpeed = configuredTier;
      else turnSpeed = await this._explicitTurnSpeed(metadata.model, metadata.modelProvider, explicitTier);
    } catch (error) {
      await this.close(id).catch(() => {});
      throw error;
    }
    this._assertReady();
    const thread = this.threads.get(id);
    thread.turnSpeed = turnSpeed;
    thread.explicitServiceTier = explicitTier;
    // The native usage stream has no served tier. Standard price rows cannot price requests for a higher tier.
    const nativeSpeed = Object.hasOwn(response, 'serviceTier') ? response.serviceTier : this.nativeServiceTier;
    // Omission inherits the thread's persisted tier. If we opened it with an override,
    // clearing that override must explicitly send the original default on subsequent turns.
    thread.inheritedTurnSpeed = explicitTier === null ? inheritedTurnSpeed : inheritedTurnSpeed ?? inheritedTier ?? 'default';
    thread.nativeSpeed = nativeSpeed;
    const estimatedTier = turnSpeed ?? nativeSpeed;
    thread.standardPrice = estimatedTier == null || estimatedTier === 'default';
    this.metadata.set(id, metadata);
    this.emit('metadata', { threadId: id, ...metadata });
    return id;
  }

  _managedTierMarker(threadId) {
    // One private flag follows the exact native thread through route restarts
    // and forks, and is only created when this Receiver sets an explicit tier.
    // Keep it across resets: a resume readback need not rewrite saved history
    // until the first new turn, and the Receiver may stop before that turn.
    const directory = this.options.stateDir ?? path.join(this.options.home, 'connector-state');
    return path.join(directory, 'codex-managed-service-tiers', createHash('sha256').update(threadId).digest('hex'));
  }

  async _resolveTurnSpeed(metadata, catalog) {
    const requested = this.options.defaultSpeed;
    if (requested === null || requested === 'default') return requested;
    // This catalog comes from the startup provider. A Hub selection can change the actual model or provider.
    if (metadata.modelProvider === (this.defaultModelProvider ?? 'openai')) {
      const models = catalog ?? await this._modelCatalog().catch(() => []);
      const selected = models.filter(entry => entry?.model === metadata.model);
      if (selected.length === 1) {
        const advertised = codexServiceTiers(selected[0])?.find(tier => speedKey(tier) === speedKey(requested));
        if (advertised) return advertised;
      }
    }
    this.log?.('codex-speed-fallback', { speed: 'default' });
    return 'default';
  }

  // The default and speed lookups can need the same paginated list. Keep
  // session creation and reconfiguration on their own live validation path.
  async _displayModelCatalog() {
    const epoch = this.speedCatalogEpoch;
    const cached = this.displayModels;
    if (cached?.epoch === epoch && performance.now() < cached.expiresAt) return cached.operation;
    const operation = this._modelCatalog();
    this.displayModels = { epoch, operation, expiresAt: performance.now() + SPEED_CATALOG_TTL_MS };
    try { return await operation; }
    catch (error) {
      if (this.displayModels?.operation === operation) this.displayModels = null;
      throw error;
    }
  }

  async readModelServiceTiers() {
    if (!this.ready || !supportsExplicitTier(this.version) ||
      (this.defaultModelProvider && this.defaultModelProvider !== 'openai')) return null;
    const epoch = this.speedCatalogEpoch;
    if (this.speedCatalogSnapshot?.epoch === epoch && performance.now() < this.speedCatalogSnapshot.expiresAt)
      return this.speedCatalogSnapshot.value;
    if (this.speedCatalogRead?.epoch === epoch) return await this.speedCatalogRead.operation;
    const operation = (async () => {
      let value = null;
      try {
        const [account, configuration, requirements] = await Promise.all([
          this._request('account/read', { refreshToken: false }),
          this._request('config/read', { includeLayers: false }),
          this._request('configRequirements/read', {}),
        ]);
        const billing = speedBilling(account);
        if (billing && configuration?.config && (configuration.config.model_provider ?? 'openai') === 'openai') {
          const entries = await this._displayModelCatalog();
          const counts = new Map();
          for (const entry of entries) counts.set(entry?.model, (counts.get(entry?.model) ?? 0) + 1);
          const models = [];
          for (const entry of entries) {
            if (typeof entry?.model !== 'string' || entry.hidden === true || counts.get(entry.model) !== 1) continue;
            const advertisedTiers = codexServiceTiers(entry) ?? [];
            const wireTiers = advertisedTiers.filter(tier =>
              speedAvailable(tier, account.account, configuration.config.features, requirements?.requirements?.featureRequirements));
            const serviceTiers = [...new Set(wireTiers.map(speedKey))].sort();
            if (!serviceTiers.length) continue;
            const portable = this.options.defaultSpeed;
            const inherited = portable !== null && portable !== 'default' && !advertisedTiers.some(tier => speedKey(tier) === speedKey(portable))
              ? 'default' : speedKey(portable ?? this.nativeServiceTier ?? entry.defaultServiceTier);
            models.push({ model_id: entry.model, service_tiers: serviceTiers, wireTiers,
              ...(inherited === 'default' || serviceTiers.includes(inherited) ? { default_service_tier: inherited } : {}) });
          }
          value = { provider: 'openai', speed_billing: billing, models };
        }
      } catch { /* Withhold speeds when native evidence cannot be refreshed. */ }
      if (!this.ready || epoch !== this.speedCatalogEpoch) return null;
      this.speedCatalogSnapshot = { epoch, value, expiresAt: performance.now() + SPEED_CATALOG_TTL_MS };
      return value;
    })();
    this.speedCatalogRead = { epoch, operation };
    try { return await operation; }
    finally { if (this.speedCatalogRead?.operation === operation) this.speedCatalogRead = null; }
  }

  /** Read the receiver's default without opening a real conversation or submitting a turn. */
  async readNativeModelDefault() {
    if (!this.ready) return null;
    const config = (await this._request('config/read', { includeLayers: false }))?.config;
    const model = this.options.model ?? config?.model ?? null;
    const provider = config?.model_provider ?? this.defaultModelProvider ?? null;
    const effort = this.options.reasoningEffort ?? config?.model_reasoning_effort ?? null;
    if (model && effort != null) return { model, modelProvider: provider, reasoningEffort: effort };
    const entries = await this._displayModelCatalog().catch(() => []);
    const matching = entries.filter(entry => model ? entry?.model === model : entry?.isDefault === true);
    const entry = matching.length === 1 ? matching[0] : null;
    return model || entry?.model ? {
      model: model ?? entry.model, modelProvider: provider,
      reasoningEffort: effort ?? entry?.defaultReasoningEffort ?? null
    } : null;
  }

  async _explicitTurnSpeed(model, provider, tier) {
    return this._wireTurnSpeed(await this.readModelServiceTiers(), model, provider, tier);
  }

  _wireTurnSpeed(catalog, model, provider, tier) {
    const selected = catalog?.provider === provider ? catalog.models.find(entry => entry.model_id === model) : null;
    if (!selectableServiceTier(tier) || !selected?.service_tiers.length ||
      (tier !== 'default' && !selected.service_tiers.includes(tier)))
      throw nativeError('RUNTIME_SETTINGS_UNSUPPORTED', 'Codex did not advertise the requested service tier for this model');
    return tier === 'default' || selected.wireTiers.includes(tier)
      ? tier : selected.wireTiers.find(value => speedKey(value) === tier);
  }

  // The connector has already validated the advertised tier. Only the next turn/start
  // consumes this selection; never unsubscribe, steer or mutate the running turn.
  trySetTurnSpeed(threadId, { model, modelProvider, reasoningEffort, serviceTier = null }) {
    const thread = this.threads.get(threadId);
    const current = this.metadata.get(threadId);
    if (!this.ready || !thread || thread.closing || !current || !model || current.model !== model
      || current.modelProvider !== (modelProvider ?? this.defaultModelProvider ?? 'openai')
      // A freshly reopened thread can report the right native model before its per-model limits are applied.
      || !this._contextMatches(thread, model, modelProvider)
      || current.reasoningEffort !== reasoningEffort && !(reasoningEffort == null && thread.settings.reasoningEffort == null))
      return false;
    thread.explicitServiceTier = serviceTier;
    thread.turnSpeed = serviceTier ?? thread.inheritedTurnSpeed;
    const speed = thread.turnSpeed ?? thread.nativeSpeed;
    thread.standardPrice = speed == null || speed === 'default';
    return true;
  }

  canUseConfiguredPrices(threadId) {
    return this.threads.get(threadId)?.standardPrice !== false;
  }

  async _modelCatalog() {
    const models = [];
    const cursors = new Set();
    let cursor = null;
    for (let page = 0; page < 20; page++) {
      const result = await this._request('model/list', { limit: 100, includeHidden: true, ...(cursor ? { cursor } : {}) });
      if (!Array.isArray(result?.data) || result.data.length > 100) {
        throw nativeError('CODEX_UNSUPPORTED', 'Codex model catalog is invalid');
      }
      models.push(...result.data);
      if (result.nextCursor === null || result.nextCursor === undefined) return models;
      if (typeof result.nextCursor !== 'string' || !result.nextCursor || result.nextCursor.length > 4096
        || cursors.has(result.nextCursor)) break;
      cursor = result.nextCursor;
      cursors.add(cursor);
    }
    throw nativeError('CODEX_UNSUPPORTED', 'Codex model catalog pagination is invalid');
  }

  _validateModelSettings(catalog, model, effort = this.options.reasoningEffort) {
    const selected = catalog.filter(entry => entry?.model === model);
    if (typeof model !== 'string' || selected.length !== 1) {
      throw nativeError('CODEX_UNSUPPORTED', 'Configured Codex model is unavailable');
    }
    if (effort !== null && (!Array.isArray(selected[0].supportedReasoningEfforts)
      || !selected[0].supportedReasoningEfforts.some(entry => entry?.reasoningEffort === effort))) {
      throw nativeError('CODEX_UNSUPPORTED', 'Configured Codex reasoning effort is unavailable for this model');
    }
  }

  getMetadata(threadId) {
    const metadata = this.metadata.get(threadId);
    return metadata ? { ...metadata } : null;
  }

  hasThreadHistory(threadId) { return this.threads.get(threadId)?.hasHistory ?? null; }

  async readQuotaSnapshot() {
    this._assertReady();
    if (this.standaloneProvider) return null;
    try {
      const account = await this._request('account/read', { refreshToken: false });
      if (account?.account === null || ['apiKey', 'amazonBedrock', 'gcp'].includes(account?.account?.type)) return null;
      if (!account?.account || typeof account.account.type !== 'string') throw nativeError('QUOTA_UNAVAILABLE', 'Quota account is unavailable');
      if (account.account.type !== 'chatgpt') return null;
      return codexQuotaSnapshot(await this._request('account/rateLimits/read', {}));
    } catch (error) {
      // An old native version that cannot supply quotas no longer has a quota
      // source for this Connector; explicitly clear any previous Hub snapshot.
      if (error?.nativeCode === -32601 || error?.code === 'CODEX_UNSUPPORTED') return null;
      const code = ['unsupported', 'unavailable', 'unauthorized', 'rate_limited'].includes(error?.code) ? error.code
        : error?.code === 'CODEX_AUTH_REQUIRED' || isAuthFailure(error) ? 'unauthorized'
            : error?.nativeCode === 429 ? 'rate_limited' : 'unavailable';
      throw Object.assign(new Error('QUOTA_REFRESH_FAILED'), { code });
    }
  }

  getExtensionsReceipt(threadId) {
    const receipt = this.threads.get(threadId)?.extensionReceipt;
    return receipt ? { ...receipt, extension_ids: [...receipt.extension_ids] } : null;
  }

  getPermissionMode(threadId) {
    const thread = this.threads.get(threadId);
    return thread?.permissionConfirmed ? thread.permissionMode : null;
  }

  getNativePermissionStatus(threadId) {
    const thread = this.threads.get(threadId);
    const permission = PERMISSION_MODES[thread?.permissionMode];
    return permission ? { requested: permission.approvalsReviewer, actual: thread.nativeReviewer ?? null,
      confirmed: thread.permissionConfirmed === true, source: thread.permissionSource } : null;
  }

  async setPermissionMode(threadId, mode) {
    this._assertReady();
    const thread = this.threads.get(threadId);
    if (!thread || thread.closing || !Object.hasOwn(PERMISSION_MODES, mode)) throw this._permissionChangeError(threadId);
    this._invalidateStatusSnapshot(threadId);
    const epoch = (thread.permissionEpoch ?? 0) + 1;
    thread.permissionEpoch = epoch;
    if (thread.deferredPermission || thread.permissionBoundary || thread.permissionChanging) thread.permissionConfirmed = false;
    const operation = (thread.permissionChanging ?? Promise.resolve()).catch(() => {}).then(async () => {
      if (this.threads.get(threadId) !== thread || thread.closing || thread.permissionEpoch !== epoch) throw this._permissionChangeError(threadId);
      await thread.permissionBoundary;
      if (this.threads.get(threadId) !== thread || thread.closing || thread.permissionEpoch !== epoch) throw this._permissionChangeError(threadId);
      if (thread.deferredPermission) {
        // A newer intent supersedes a previously staged future profile. Its old
        // readback must not widen the attachment bridge when this turn ends.
        thread.deferredPermission = null;
        thread.permissionConfirmed = false;
      }
      const permission = PERMISSION_MODES[mode];
      if (mode === 'workspace_write') await setAttachmentPermissionMode(thread.attachmentPermissionState, mode);
      await this._checkPermissionRequirements(permission);
      if (this.threads.get(threadId) !== thread || thread.closing || thread.permissionEpoch !== epoch) throw this._permissionChangeError(threadId);
      if (thread.permissionMode === mode && thread.permissionConfirmed && !thread.deferredPermission) {
        await setAttachmentPermissionMode(thread.attachmentPermissionState, mode);
        if (this.threads.get(threadId) !== thread || thread.closing || thread.permissionEpoch !== epoch) {
          await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write');
          throw this._permissionChangeError(threadId);
        }
        return { state: 'applied', permissionMode: mode };
      }
      const pending = { mode, epoch, evidence: deferred(), nativeConfirmed: false };
      pending.evidence.promise.catch(() => {});
      thread.permissionUpdate = pending;
      let accepted = false;
      try {
        await this._request('thread/settings/update', { threadId, cwd: thread.cwd,
          approvalPolicy: permission.approvalPolicy, approvalsReviewer: permission.approvalsReviewer,
          sandboxPolicy: permission.sandboxPolicy });
        accepted = true;
        await bounded(pending.evidence.promise, PERMISSION_CHANGE_TIMEOUT, 'Codex permission change was not observed');
        if (this.threads.get(threadId) !== thread || thread.closing || thread.permissionEpoch !== epoch) throw this._permissionChangeError(threadId);
        // Thread settings affect subsequent turns. The active turn keeps
        // its captured permissions and outstanding approvals until it ends.
        if (thread.active && !thread.active.terminal) {
          thread.deferredPermission = pending;
          return { state: 'deferred', permissionMode: this.getPermissionMode(threadId) };
        }
        await this._commitPermissionMode(threadId, thread, pending);
        return { state: 'applied', permissionMode: mode };
      } catch (error) {
        if (thread.permissionEpoch === epoch && (accepted || pending.nativeConfirmed || !error?.requestRejected)) thread.permissionConfirmed = false;
        throw error;
      } finally { if (thread.permissionUpdate === pending) thread.permissionUpdate = null; }
    });
    thread.permissionChanging = operation;
    try { return await operation; }
    catch { throw this._permissionChangeError(threadId); }
    finally { if (thread.permissionChanging === operation) thread.permissionChanging = null; }
  }

  _permissionChangeError(threadId) {
    return Object.assign(nativeError('PERMISSION_MODE_UNCONFIRMED', 'Codex permission change was not confirmed'), {
      actualPermissionMode: this.getPermissionMode(threadId),
    });
  }

  async _commitPermissionMode(threadId, thread, pending) {
    if (this.threads.get(threadId) !== thread || thread.closing || !pending.nativeConfirmed
      || thread.permissionEpoch !== pending.epoch) throw this._permissionChangeError(threadId);
    await setAttachmentPermissionMode(thread.attachmentPermissionState, pending.mode);
    if (this.threads.get(threadId) !== thread || thread.closing || thread.permissionEpoch !== pending.epoch) {
      await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write');
      throw this._permissionChangeError(threadId);
    }
    thread.permissionMode = pending.mode;
    thread.permissionConfirmed = true;
    thread.nativeReviewer = PERMISSION_MODES[pending.mode].approvalsReviewer;
    thread.permissionSource = 'thread/settings/updated';
    thread.permissionChangeFailure = null;
    if (thread.deferredPermission === pending) thread.deferredPermission = null;
    this.emit('permission-mode-applied', { threadId, permissionMode: pending.mode });
  }

  _flushDeferredPermission(threadId, thread) {
    if (!thread.deferredPermission || thread.active && !thread.active.terminal) return thread.permissionBoundary;
    if (!thread.permissionBoundary) {
      const pending = thread.deferredPermission;
      const boundary = this._commitPermissionMode(threadId, thread, pending).catch(() => {
        if (thread.permissionEpoch !== pending.epoch) {
          if (thread.deferredPermission === pending) thread.deferredPermission = null;
          return;
        }
        thread.permissionConfirmed = false;
        if (thread.deferredPermission === pending) thread.deferredPermission = null;
        thread.permissionChangeFailure = this._permissionChangeError(threadId);
        if (this.threads.get(threadId) === thread && !thread.closing)
          this.emit('permission-mode-failed', { threadId, requestedPermissionMode: pending.mode,
            permissionMode: null, code: 'PERMISSION_MODE_UNCONFIRMED' });
      });
      thread.permissionBoundary = boundary;
      boundary.finally(() => { if (thread.permissionBoundary === boundary) thread.permissionBoundary = null; });
    }
    return thread.permissionBoundary;
  }

  async _checkPermissionRequirements(permission) {
    let view;
    try { view = await this._request('configRequirements/read', {}); }
    catch (error) {
      // Older servers may not expose this read. Their actual thread response must
      // still confirm the complete profile; never retry a managed/native rejection.
      if (error?.nativeCode === -32601) return;
      throw error;
    }
    if (!view || !Object.hasOwn(view, 'requirements') || view.requirements !== null
      && (typeof view.requirements !== 'object' || Array.isArray(view.requirements)))
      throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Codex permission requirements are unavailable');
    const requirements = view.requirements;
    if (!requirements) return;
    const allows = (list, expected, normalize = value => value) => list == null || Array.isArray(list)
      && list.some(value => normalize(value) === expected);
    if (!allows(requirements.allowedApprovalPolicies, permission.approvalPolicy)
      || !allows(requirements.allowedSandboxModes, permission.sandbox)
      || !allows(requirements.allowedApprovalsReviewers, permission.approvalsReviewer, reviewerOf))
      throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Codex managed requirements do not permit the requested permission profile');
  }

  setEntries(entries) {
    this.entries = entries ?? {};
  }

  extensionsSupported() { return this.extensions.supported(this.version); }

  async _readMcpServerStatus(threadId, serverName, { pages = false, named = false } = {}) {
    let cursor = null;
    const seen = new Set();
    const collected = [];
    let clean = true;
    let found = null;
    for (let page = 0; page < 20; page++) {
      let status;
      try {
        status = await this._request('mcpServerStatus/list', {
          threadId, limit: 100, ...(cursor ? { cursor } : {}),
          ...(named ? { serverName, detail: 'toolsAndAuthOnly' } : {}),
        });
      } catch (error) {
        if (pages && found) return { server: found, pages: null };
        throw error;
      }
      if (!Array.isArray(status?.data)) return pages ? { server: found, pages: null } : null;
      collected.push(status);
      for (const server of status.data) {
        if (typeof server?.name !== 'string' || seen.has(server.name)) { clean = false; continue; }
        seen.add(server.name);
        if (server.name.toLowerCase() === serverName.toLowerCase()) {
          if (!pages) return server;
          found ??= server;
        }
      }
      if (status.nextCursor == null) return pages ? { server: found, pages: clean ? collected : null } : null;
      if (typeof status.nextCursor !== 'string' || !status.nextCursor || status.nextCursor === cursor)
        return pages ? { server: found, pages: null } : null;
      cursor = status.nextCursor;
    }
    return pages ? { server: found, pages: null } : null;
  }

  /**
   * Confirm that the live thread's `harnesshub` server is connected and exposes the exact
   * frozen v1 model allowlist (rejecting stale 26-tool lists, missing tools, or non-connected rows).
   */
  async _verifyModelMcpSurface(threadId) {
    // A thread's initial ready notification can follow thread/start in the
    // next stdout chunk. Capture the epoch after it, without depending on
    // notifications for correctness (some resumes never emit one).
    const opening = this.threads.get(threadId);
    if (this.supportsNamedMcpStatus && opening && !opening.statusCatalogEpoch) {
      await new Promise(resolve => {
        const timer = setTimeout(resolve, 10);
        opening.onHubStartup = () => { clearTimeout(timer); resolve(); };
      });
      delete opening.onHubStartup;
    }
    const settled = new Set(['connected', 'failed', 'disabled', 'disconnected', 'error']);
    for (let attempt = 0; attempt < 5; attempt++) {
      const thread = this.threads.get(threadId);
      const epoch = thread?.statusCatalogEpoch ?? 0;
      // The extension verifier needs a complete inventory.
      const named = this.supportsNamedMcpStatus && !thread?.extensionState;
      let read;
      try {
        read = await this._readMcpServerStatus(threadId, 'harnesshub', { pages: true, named });
      } catch (error) {
        if (error?.code === 'CODEX_UNSUPPORTED' || error?.code === 'CODEX_REQUEST_FAILED') return false;
        throw error;
      }
      const server = read.server;
      if (codexServerMatchesModelSurface(server, 'harnesshub')) {
        if (read.pages) this._rememberOpenStatus(threadId, read.pages, { epoch, expected: thread, serverName: named ? 'harnesshub' : null });
        return true;
      }
      const lifecycle = server ? (server.runtimeStatus ?? server.status) : undefined;
      if (!server || lifecycle === undefined || settled.has(lifecycle)) return false;
      await new Promise(resolve => setTimeout(resolve, 100));
    }
    return false;
  }

  _invalidateStatusSnapshot(threadId = null) {
    if (typeof threadId === 'string' && threadId) {
      const thread = this.threads?.get(threadId);
      if (thread) {
        thread.statusCatalogEpoch = (thread.statusCatalogEpoch ?? 0) + 1;
        thread.openStatusSnapshot = null;
        thread.lastStatusSnapshot = null;
      }
      return;
    }
    for (const thread of this.threads?.values?.() ?? []) {
      thread.statusCatalogEpoch = (thread.statusCatalogEpoch ?? 0) + 1;
      thread.openStatusSnapshot = null;
      thread.lastStatusSnapshot = null;
    }
  }

  _statusEpoch(threadId) {
    return this.threads?.get?.(threadId)?.statusCatalogEpoch ?? 0;
  }

  _usableOpenStatus(thread, serverName = null) {
    const snap = thread?.openStatusSnapshot;
    if (!snap || thread.closing || thread.active || snap.serverName && snap.serverName !== serverName) return null;
    if (snap.manager !== thread.extensionManager || snap.state !== thread.extensionState) return null;
    return snap;
  }

  _rememberOpenStatus(threadId, pages, { epoch = null, expected = null, serverName = null } = {}) {
    const thread = this.threads?.get?.(threadId);
    if (!thread || thread.closing || !Array.isArray(pages) || !pages.length) return;
    if (expected && expected !== thread) return;
    if (epoch !== null && epoch !== (thread.statusCatalogEpoch ?? 0)) return;
    let copy;
    try { copy = structuredClone(pages); }
    catch { return; }
    thread.openStatusSnapshot = { pages: copy, manager: thread.extensionManager, state: thread.extensionState, serverName };
  }

  _hasToolInStatusPages(pages, serverName, toolName) {
    const seen = new Set();
    for (const status of pages) {
      if (!Array.isArray(status?.data)) return false;
      for (const server of status.data) {
        if (typeof server?.name !== 'string' || seen.has(server.name)) continue;
        seen.add(server.name);
        if (server.name.toLowerCase() !== serverName.toLowerCase()) continue;
        const lifecycle = server.runtimeStatus ?? server.status;
        if (lifecycle !== undefined && lifecycle !== 'connected') return false;
        const names = Array.isArray(server.tools)
          ? server.tools.map(tool => typeof tool === 'string' ? tool : tool?.name).filter(Boolean)
          : Object.keys(server.tools ?? {});
        return names.some(name => ownsToolName(name, server.name, toolName, { allowBare: true }));
      }
    }
    return false;
  }

  // A single message may overlap its read-only tool_help inventory with input
  // preparation. Never persist inventory across turns or seed extension checks.
  prepareToolHelp(threadId, eventId, generation) {
    const thread = this.threads.get(threadId);
    if (!thread || thread.active || thread.closing || this._usableOpenStatus(thread, 'harnesshub')) return null;
    const epoch = thread.statusCatalogEpoch;
    const manager = thread.extensionManager, state = thread.extensionState;
    const current = () => this.threads.get(threadId) === thread && !thread.active && !thread.closing
      && thread.statusCatalogEpoch === epoch && thread.extensionManager === manager && thread.extensionState === state;
    // A control change can requeue the same delivery while this read is pending.
    // Share only a still-current, unfinished read for this exact event.
    const old = thread.helpRead;
    let status;
    if (old && old.eventId === eventId && old.generation === generation && old.current()) status = old.status;
    else {
      status = this._readMcpServerStatus(threadId, 'harnesshub', {
        pages: true, named: this.supportsNamedMcpStatus && !state,
      }).catch(() => null);
      thread.helpRead = { eventId, generation, current, status };
      status.then(() => { if (thread.helpRead?.status === status) thread.helpRead = null; });
    }
    return async () => {
      if (!current()) return null;
      const read = await status;
      if (!current() || !read?.pages || !read.server) return null;
      return this._hasToolInStatusPages(read.pages, 'harnesshub', 'tool_help') ? current : null;
    };
  }

  /** Read-only check that one MCP server exposes a tool on this live thread. */
  async hasTool(threadId, serverName, toolName) {
    if (typeof threadId !== 'string' || typeof serverName !== 'string' || typeof toolName !== 'string') return false;
    const thread = this.threads?.get?.(threadId) ?? null;
    const open = this._usableOpenStatus?.(thread, serverName);
    if (open) return this._hasToolInStatusPages(open.pages, serverName, toolName);
    if (thread) thread.lastStatusSnapshot = null;
    const epoch = this._statusEpoch?.(threadId) ?? 0;
    let cursor = null;
    const seen = new Set();
    for (let page = 0; page < 20; page++) {
      const status = await this._request('mcpServerStatus/list', {
        threadId, limit: 100, ...(cursor ? { cursor } : {}),
        ...(this.supportsNamedMcpStatus && thread && !thread.extensionState && serverName === 'harnesshub'
          ? { serverName, detail: 'toolsAndAuthOnly' } : {}),
      });
      if (!Array.isArray(status?.data)) return false;
      let hasRequestedTool = false;
      for (const server of status.data) {
        if (typeof server?.name !== 'string' || seen.has(server.name)) continue;
        seen.add(server.name);
        if (server.name.toLowerCase() !== serverName.toLowerCase()) continue;
        const lifecycle = server.runtimeStatus ?? server.status;
        if (lifecycle !== undefined && lifecycle !== 'connected') return false;
        const names = Array.isArray(server.tools)
          ? server.tools.map(tool => typeof tool === 'string' ? tool : tool?.name).filter(Boolean)
          : Object.keys(server.tools ?? {});
        hasRequestedTool = names.some(name => ownsToolName(name, server.name, toolName, { allowBare: true }));
        break;
      }
      if (hasRequestedTool) {
        if (thread && thread.extensionState && page === 0 && !cursor && status.nextCursor == null
          && !thread.active && !thread.closing && epoch === (this._statusEpoch?.(threadId) ?? 0)) {
          thread.lastStatusSnapshot = {
            pages: [status],
            manager: thread.extensionManager,
            state: thread.extensionState,
            at: performance.now(),
          };
        }
        return true;
      }
      if (seen.has(serverName) || status.data.some(s => typeof s?.name === 'string' && s.name.toLowerCase() === serverName.toLowerCase())) {
        return false;
      }
      if (status.nextCursor == null) return false;
      if (typeof status.nextCursor !== 'string' || !status.nextCursor || status.nextCursor === cursor) return false;
      cursor = status.nextCursor;
    }
    return false;
  }

  updateExtensions(definitions) {
    // CodexExtensions is rebuilt per turn; thread mounts must survive that rebuild.
    this._invalidateStatusSnapshot(null);
    this.extensions = new CodexExtensions(definitions, Boolean(this.options.windows), this.mountedSkills);
    this.options.extensionEnvNames = [...new Set(this.extensions.definitions.filter(item => item.kind === 'mcp')
      .flatMap(item => [item.mcp.bearer_token_env, ...Object.values(item.mcp.headers_env ?? {}), ...Object.values(item.mcp.env ?? {})]).filter(Boolean))];
  }

  async verifyExtensions(threadId, { remember = false } = {}) {
    const thread = this.threads.get(threadId);
    if (!thread?.extensionState) return null;
    const epoch = thread.statusCatalogEpoch ?? 0;
    const open = this._usableOpenStatus(thread);
    const snap = thread.lastStatusSnapshot;
    thread.lastStatusSnapshot = null;
    const prefetchedStatusPages = open?.pages ?? (snap
      && snap.manager === thread.extensionManager
      && snap.state === thread.extensionState
      && !thread.active && !thread.closing
      && performance.now() - snap.at <= 250
      ? snap.pages : null);
    selectExtensions(this.extensions.definitions, thread.extensionState.intent, this.extensions.catalog.version);
    return thread.extensionManager.verify(this._request.bind(this), threadId, thread.extensionState,
      prefetchedStatusPages || remember && !open
        ? {
            ...(prefetchedStatusPages ? { prefetchedStatusPages } : {}),
            ...(remember && !open ? { onStatusPages: pages => this._rememberOpenStatus(threadId, pages, { epoch, expected: thread }) } : {}),
          }
        : undefined);
  }

  async reconfigure(threadId, settings, cwd = null, permissionMode = null) {
    this._assertReady();
    const thread = this.threads.get(threadId);
    this._invalidateStatusSnapshot(threadId);
    if (thread?.active || thread?.closing) throw nativeError('CODEX_UNSUPPORTED', 'Codex thread is busy');
    const options = { cwd: cwd ?? thread?.cwd ?? null, settings, extensions: thread?.extensionState?.intent ?? null,
      permissionMode: permissionMode ?? thread?.permissionMode ?? null, attachment: thread?.attachment ?? null,
      restoreServiceTier: thread?.explicitServiceTier != null && settings?.serviceTier == null };
    if (thread && settings?.modelProvider == null && !this.defaultModelProvider) {
      await this._confirmDefaultModelProvider(options);
    }
    // thread/settings/update has no context fields. A fork can apply the new
    // config while preserving history, even on builds that ignore model on resume.
    const model = settings?.model === undefined ? this.options.model : settings.model;
    const contextChanged = thread && !this._contextMatches(thread, model, settings?.modelProvider);
    if (!contextChanged && thread && thread.hasHistory !== false && this.supportsThreadSettingsUpdate
      && await this._reconfigureInPlace(threadId, settings, thread, cwd, permissionMode)) return threadId;
    // Codex does not create a durable rollout for a brand-new empty thread, so
    // unsubscribe+resume would fail. Only a thread created in THIS process with
    // no submitted input may be replaced; unknown/resumed history never falls
    // back to a fresh thread when resume fails.
    if (thread && thread.hasHistory === false) {
      const replacement = await this.open(options);
      try { await this.close(threadId); }
      catch (error) { await this.close(replacement).catch(() => {}); throw error; }
      return replacement;
    }
    const provider = settings?.modelProvider ?? this.defaultModelProvider;
    const previousProvider = this.metadata.get(threadId)?.modelProvider;
    if (contextChanged || (thread && provider && previousProvider && provider !== previousProvider)) {
      // Native resume refuses provider changes. Fork explicitly preserves all stored
      // history in a new native thread; the original remains intact on disk. Only our
      // own loaded, idle thread is eligible, never an unknown saved id or busy turn.
      const replacement = await this.open({ forkThreadId: threadId, ...options });
      try { await this.close(threadId); }
      catch (error) { await this.close(replacement).catch(() => {}); throw error; }
      return replacement;
    }
    if (thread) await this.close(threadId);
    return this.open({ savedThreadId: threadId, ...options });
  }

  /**
   * Change model/effort on an idle history thread in place. 0.172 ignores these fields on
   * thread/resume, so the close+resume fallback silently keeps the old model and the caller
   * rejects the port. No cwd, provider, permission, extension or service-tier change is
   * handled here; those still need the replace/fork/reopen paths.
   */
  async _reconfigureInPlace(threadId, settings, thread, cwd, permissionMode) {
    if (!settings || settings.model == null && settings.reasoningEffort === undefined) return false;
    // Explicit tier and tier clearing are per-turn state; the resume/fork path owns them.
    if (settings.serviceTier != null) return false;
    if (thread.explicitServiceTier != null && settings.serviceTier == null) return false;
    const current = this.metadata.get(threadId);
    // An omitted provider means the startup default, not "keep the current provider".
    const requestedProvider = settings.modelProvider ?? this.defaultModelProvider ?? null;
    if (requestedProvider != null && current?.modelProvider != null && requestedProvider !== current.modelProvider) return false;
    if (cwd != null && cwd !== thread.cwd) return false;
    if ((permissionMode ?? thread.permissionMode) !== thread.permissionMode) return false;
    // The startup provider catalog is what `open()` validates against. An explicit provider
    // cannot be checked by that catalog, exactly as in open().
    if (settings.model != null && settings.modelProvider == null) this._validateModelSettings(await this._modelCatalog(), settings.model, settings.reasoningEffort);
    try {
      await this._request('thread/settings/update', { threadId,
        ...(settings.model != null ? { model: settings.model } : {}),
        ...(settings.reasoningEffort !== undefined ? { reasoningEffort: settings.reasoningEffort } : {}) });
    } catch (error) {
      // Only "this build has no such method" may fall back; a real rejection must surface.
      if (error?.nativeCode === -32601) return false;
      throw error;
    }
    const read = await this._request('thread/read', { threadId, includeTurns: false });
    const model = this._metadataText(read?.thread?.model, 200);
    const modelProvider = this._metadataText(read?.thread?.modelProvider, 128, true);
    const reasoningEffort = this._metadataText(read?.thread?.reasoningEffort, 64);
    // Null effort means inherit/native default, so its readback is not required to be null.
    if (!model || settings.model != null && model !== settings.model
      || typeof settings.reasoningEffort === 'string' && reasoningEffort !== settings.reasoningEffort
      || requestedProvider != null && modelProvider !== requestedProvider) {
      throw Object.assign(nativeError('CODEX_UNSUPPORTED', 'Codex did not confirm the requested model settings'),
        { nativeStage: 'settings_update' });
    }
    const metadata = { model, modelProvider, reasoningEffort };
    this.metadata.set(threadId, metadata);
    thread.settings = { ...thread.settings, model: metadata.model, reasoningEffort: metadata.reasoningEffort };
    this.emit('metadata', { threadId, ...metadata });
    return true;
  }

  async _confirmDefaultModelProvider(options) {
    if (this.defaultModelProvider) return this.defaultModelProvider;
    if (!this.defaultProviderProbe) {
      const operation = (async () => {
        // A process restarted on an old explicitly selected provider has no fresh
        // default-thread attestation yet. Read that metadata lazily, without any
        // prompt, then close the probe. It never replaces the original history.
        const probe = await this.open({ ...options, settings: { model: null, reasoningEffort: null } });
        try {
          if (!this.defaultModelProvider) throw nativeError('CODEX_UNSUPPORTED', 'Codex default model provider is unconfirmed');
          return this.defaultModelProvider;
        } finally { await this.close(probe); }
      })();
      this.defaultProviderProbe = operation;
    }
    const operation = this.defaultProviderProbe;
    try { return await operation; }
    finally { if (this.defaultProviderProbe === operation) this.defaultProviderProbe = null; }
  }

  _metadataText(value, max, preserve = false) {
    if (typeof value !== 'string' || !value.trim() || value.length > max || !value.isWellFormed() || /[\u0000-\u001f\u007f-\u009f]/.test(value)) return null;
    const secrets = [this.options.token, ...Object.entries(process.env)
      .filter(([key, item]) => /TOKEN|KEY|SECRET|PASSWORD|CREDENTIAL/i.test(key) && item)
      .map(([, item]) => item)];
    if (secrets.some(secret => secret && value.includes(secret))) return null;
    return preserve ? value : value.trim();
  }

  _normalExit() {
    const { resolved, code, signal } = this.exitStatus;
    // null is the Node signal-exit code; WSL interop may omit its signal name.
    // A SIGKILL and a prior protocol/unsubscribe failure are never graceful.
    return resolved && !this.cleanupFailure
      && (!this.failure || ['PROCESS_EXIT', 'PEER_CLOSED'].includes(this.failure.code))
      && (code === 0 || code === 143 || (code === null && [null, 'SIGTERM', 'SIGINT'].includes(signal)));
  }

  async _transportExitedNormally(error) {
    if (!['PROCESS_EXIT', 'PEER_CLOSED'].includes(error?.code)) return false;
    if (!this.exitStatus.resolved) {
      try { await bounded(this.exited.promise, CLOSE_TIMEOUT, 'Codex exit was not confirmed', 'CLEANUP_FAILED'); }
      catch { return false; }
    }
    return this._normalExit();
  }

  async prompt(threadId, text, options = {}) {
    this._assertReady();
    const thread = this.threads.get(threadId);
    if (!thread || thread.closing) throw nativeError('CODEX_UNSUPPORTED', 'Codex thread is not open');
    if (thread.active) throw nativeError('CODEX_UNSUPPORTED', 'Codex thread already has an active turn');
    if (typeof text !== 'string') {
      throw nativeError('CODEX_UNSUPPORTED', 'Codex prompt text is required');
    }
    try {
      const boundary = this._flushDeferredPermission(threadId, thread);
      if (boundary) await boundary;
      if (thread.permissionChangeFailure) throw thread.permissionChangeFailure;
      if (thread.permissionChanging) throw this._permissionChangeError(threadId);
      if (thread.extensionState) await this.verifyExtensions(threadId);
      if (thread.permissionMode && !thread.permissionConfirmed)
        throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Codex session permissions are no longer confirmed');
      if (thread.explicitServiceTier != null) {
        const metadata = this.metadata.get(threadId);
        const catalog = await this.readModelServiceTiers();
        if (this.threads.get(threadId) !== thread || thread.closing || thread.active)
          throw nativeError('RUNTIME_SETTINGS_UNCONFIRMED', 'Codex service tier session changed during input preparation');
        // A new selection may have arrived during the probe. Resolve the latest one
        // synchronously with submission, including a return to inherited speed.
        if (thread.explicitServiceTier != null)
          thread.turnSpeed = this._wireTurnSpeed(catalog, metadata?.model, metadata?.modelProvider, thread.explicitServiceTier);
      }
      options.onInputSubmitted?.();
    } catch (error) {
      error.nativeInputNotSubmitted = true;
      throw error;
    }
    const turn = this._turn();
    turn.fromSessionStart = thread.hasHistory === false;
    turn.permissionMode = thread.permissionMode;
    turn.permissionConfirmed = thread.permissionConfirmed;
    thread.active = turn;
    this._invalidateStatusSnapshot(threadId);
    const settings = thread.settings ?? this.options;
    const permission = thread.permissionMode ? PERMISSION_MODES[thread.permissionMode] : null;
    const input = promptInput(text, this.acceptsImages ? options.images : undefined);
    turn.timing = startPromptTiming(options.onTiming, { waitsForAck: true });
    if (turn.timing) turn.earlyProgress = new Map();
    const started = this._request('turn/start', { threadId, input,
      ...(permission ? { cwd: thread.cwd, approvalPolicy: permission.approvalPolicy,
        approvalsReviewer: permission.approvalsReviewer, sandboxPolicy: permission.sandboxPolicy } : {}),
      ...(settings.model !== null ? { model: settings.model } : {}),
      ...(settings.reasoningEffort !== null ? { effort: settings.reasoningEffort } : {}),
      ...(thread.turnSpeed != null ? { serviceTierForTurn: thread.turnSpeed } : {}),
      // Ask for readable reasoning summaries (TurnStartParams.summary, Codex 0.167): raw reasoning stays encrypted and only
      // summaries may cross, gated by the friend's thought switch (2026-11-08 user: 尝试显示摘要).
      summary: 'auto',
    })
      .then(response => {
        const id = response?.turn?.id;
        if (this._metadataText(id, 200) !== id || !id || (turn.id && turn.id !== id)) {
          this._fail(nativeError('PROTOCOL_MISMATCH', 'Invalid Codex turn response'));
          throw this.failure;
        }
        this._beginNativeTurn(threadId, turn, id);
        if (turn.early.has(id)) {
          const early = turn.early.get(id);
          this._complete(threadId, early, { authRequired: early.authRequired, upstreamFailure: early.upstreamFailure });
        }
        else if (terminalStatuses.has(response.turn.status)) this._complete(threadId, response.turn);
        turn.early.clear();
      }).catch(error => {
        if (error.requestRejected && !turn.id) {
          error.nativeInputNotSubmitted = true;
          if (thread.active === turn) thread.active = null;
        }
        // The start may still have reached Codex: keep the thread busy until that turn reports
        // completion, or free it if no such turn appears soon (never left busy for good).
        else if (error.code === 'TIMEOUT' && !turn.id && thread.active === turn) {
          turn.owned = false;
          const timer = setTimeout(() => { if (thread.active === turn && !turn.id && !turn.terminal) thread.active = null; }, ORPHAN_TURN_MS);
          timer.unref?.();
        }
        if (turn.id) error.nativeTurnStarted = true;
        turn.started.reject(error); turn.done.reject(error); throw error;
      });
    // Only start/control RPCs have deadlines. Thinking and execution have no
    // total deadline, including when callers still pass a legacy timeout option.
    const completion = started.then(() => turn.done.promise);
    completion.catch(() => {});
    try {
      return await completion;
    } catch (error) {
      turn.timing?.finish('failed');
      throw error;
    } finally {
      turn.timing?.close();
      turn.timing = null;
      turn.earlyProgress = null;
      thread.lastStatusSnapshot = null;
      if (turn.terminal && thread.active === turn) thread.active = null;
      void this._flushDeferredPermission(threadId, thread);
    }
  }

  async cancel(threadId) {
    const turn = this.threads.get(threadId)?.active;
    if (!turn || turn.terminal) return 'already_finished';
    return this._interrupt(threadId, turn);
  }

  steerTarget(threadId) {
    const thread = this.threads.get(threadId);
    const turn = thread?.active;
    if (!this.ready || this.failure || this.steeringUnsupported || thread?.closing || !turn?.owned ||
      !turn.id || turn.terminal || turn.interrupting || [...this.approvals.values()].some(item => item.threadId === threadId)) return null;
    return turn.id;
  }

  async steer(threadId, expectedTurnId, text, { images = [] } = {}) {
    if (!expectedTurnId || this.steerTarget(threadId) !== expectedTurnId) return false;
    try {
      const result = await this._request('turn/steer', {
        threadId, expectedTurnId, input: promptInput(text, images),
      }, STEER_TIMEOUT);
      if (result?.turnId !== expectedTurnId) throw nativeError('STEER_UNCONFIRMED', 'Codex did not confirm the steering target');
      return true;
    } catch (error) {
      if (error.requestRejected && error.nativeCode === -32601) this.steeringUnsupported = true;
      if (error.requestRejected && ([-32601, -32602].includes(error.nativeCode) || error.steerTargetRejected)) return false;
      throw error;
    }
  }

  _recordClosedIdleThread(threadId, wasActive) {
    this.closedIdleThreads.delete(threadId);
    if (wasActive || typeof threadId !== 'string' || !threadId) return;
    this.closedIdleThreads.add(threadId);
    while (this.closedIdleThreads.size > 512) {
      this.closedIdleThreads.delete(this.closedIdleThreads.values().next().value);
    }
  }

  async close(threadId) {
    const thread = this.threads.get(threadId);
    if (!thread) return;
    this._invalidateStatusSnapshot(threadId);
    const wasActive = Boolean(thread.active && !thread.active.terminal);
    thread.permissionUpdate?.evidence.reject(this._permissionChangeError(threadId));
    if (this._normalExit()) {
      this.backgroundCommands.forget(threadId);
      thread.extensionManager?.forgetMounted?.(threadId);
      this.threads.delete(threadId);
      this.metadata.delete(threadId);
      this._recordClosedIdleThread(threadId, wasActive);
      return 0;
    }
    if (thread.closing) return thread.closing;
    thread.closing = (async () => {
      if (thread.active && !thread.active.terminal) await this._interrupt(threadId, thread.active);
      this._cancelApprovals(threadId);
      const response = await this._request('thread/unsubscribe', { threadId }, CLOSE_TIMEOUT);
      if (!['unsubscribed', 'notSubscribed', 'notLoaded'].includes(response?.status)) {
        throw nativeError('CLEANUP_FAILED', 'Codex did not confirm thread unsubscribe');
      }
      this.backgroundCommands.forget(threadId);
      thread.extensionManager?.forgetMounted?.(threadId);
      this.threads.delete(threadId);
      this.metadata.delete(threadId);
      this._recordClosedIdleThread(threadId, wasActive);
    })();
    try { await thread.closing; }
    catch (error) {
      thread.closing = null;
      if (await this._transportExitedNormally(error)) {
        this.backgroundCommands.forget(threadId);
        thread.extensionManager?.forgetMounted?.(threadId);
        this.threads.delete(threadId);
        this.metadata.delete(threadId);
        return 0;
      }
      if (!['PROCESS_EXIT', 'PEER_CLOSED'].includes(error?.code)) this.cleanupFailure ??= error;
      throw nativeError('CLEANUP_FAILED', 'Codex thread cleanup failed');
    }
  }

  async stop() {
    if (!this.child) return 0;
    if (this.stopping) return this.stopping;
    this.stopping = this._stop();
    return this.stopping;
  }

  async _stop() {
    this.backgroundCommands.configure(false);
    if (this._normalExit()) {
      this.threads.clear();
      this.metadata.clear();
      return 0;
    }
    let closeError;
    if (!this.failure) {
      try { for (const id of this.threads.keys()) await this.close(id); }
      catch (error) { closeError = error; }
    } else if (this.threads.size) closeError = this.failure;
    this.ready = false;
    this.child.stdin.end();
    try {
      const code = await bounded(this.exited.promise, CLOSE_TIMEOUT, 'Codex process did not exit', 'CLEANUP_FAILED');
      if (code !== 0) closeError ??= nativeError('CLEANUP_FAILED', 'Codex process exited unsuccessfully');
    }
    catch (error) {
      closeError ??= error;
      this.cleanupFailure ??= error;
      this.child.kill();
      try { await bounded(this.exited.promise, CLOSE_TIMEOUT, 'Codex process could not be terminated', 'CLEANUP_FAILED'); }
      catch { this.child.kill('SIGKILL'); await bounded(this.exited.promise, CLOSE_TIMEOUT, 'Codex process could not be killed', 'CLEANUP_FAILED'); }
    }
    if (closeError && !this._normalExit()) throw nativeError('CLEANUP_FAILED', 'Codex runtime cleanup failed');
    this.threads.clear();
    this.metadata.clear();
    return 0;
  }

  _turn(id = null, owned = true) {
    return { id, owned, done: deferred(), started: deferred(), terminal: false, early: new Map(), earlyWork: [], workStarted: false,
      liveReducers: new Map(), liveSequence: 0, liveDisabledForTurn: !this.liveActivity.enabled,
      earlyLive: new Map(), earlyLiveActivities: new Set(), earlyLiveBytes: 0,
      metricsStarted: false, metricsDisabled: false, metricGapEmitted: false,
      metricItems: new Map(), earlyMetrics: [], earlyReroutes: new Map(), earlyUsage: new Map(), reroutedModel: null,
      nonRetryFailures: new Map(), earlyTurnErrors: [], retrying: false };
  }

  _noteTurnRecovered(threadId, turn, kind) {
    if (!turn?.owned || turn.terminal || !turn.id || !turn.retrying) return;
    turn.retrying = false;
    this.emit('turn-recovered', { threadId, turnId: turn.id, kind });
  }

  _beginNativeTurn(threadId, turn, id) {
    turn.id = id;
    turn.started.resolve(id);
    const timing = turn.timing;
    if (turn.owned && timing) {
      timing.accept();
      const early = turn.earlyProgress.get(id);
      turn.earlyProgress.clear();
      if (early) timing.progress(early.kind, early.receivedTick);
    }
    const errors = turn.earlyTurnErrors;
    turn.earlyTurnErrors = [];
    for (const event of errors) if (event.turnId === id) {
      if (event.willRetry === true) turn.retrying = true;
      this.emit('turn-error', {
        threadId, willRetry: event.willRetry, kind: event.kind });
    }
    // Publish the accepted native identity before flushing early work so the receiver
    // has the delivery binding when the first tool or plan is observed.
    const startMetrics = turn.owned && !turn.metricsStarted && !turn.terminal;
    if (startMetrics) {
      turn.metricsStarted = true;
      this.emit('native-turn-started', { threadId, turnId: id });
    }
    if (turn.owned && !turn.workStarted && !turn.terminal) {
      turn.workStarted = true;
      for (const [otherId, live] of turn.liveReducers) if (otherId !== id) { live.clear(); turn.liveReducers.delete(otherId); }
      if (turn.liveReducers.has(id)) turn.liveReducers.get(id).maxItems = 1000;
      const early = turn.earlyWork;
      turn.earlyWork = [];
      turn.earlyLive.clear(); turn.earlyLiveActivities.clear(); turn.earlyLiveBytes = 0;
      for (const event of early) if (event.turnId === id) this._emitWork(turn, event);
    }
    if (startMetrics) {
      const usage = turn.earlyUsage.get(id);
      turn.earlyUsage.clear();
      if (usage) this.emit('usage', usage);
      const model = turn.earlyReroutes.get(id);
      turn.earlyReroutes.clear();
      if (model) this._publishModelRerouted(threadId, turn, model);
      if (turn.metricsDisabled) { this._disableTurnMetrics(threadId, turn); return; }
      const pending = turn.earlyMetrics;
      turn.earlyMetrics = [];
      for (const event of pending) this._publishMetricItem(turn, event);
    }
  }

  _observePromptProgress(method, params) {
    const turn = this.threads.get(params?.threadId)?.active;
    const timing = turn?.timing;
    if (!turn?.owned || turn.terminal) return;
    const needFirstProgress = Boolean(timing && !timing.progressSeen);
    if (!needFirstProgress && !turn.retrying) return;
    const turnId = this._metadataText(params.turnId, 200);
    if (!turnId || turn.early.has(turnId) || (turn.id && turn.id !== turnId)) return;
    const kind = promptProgressKind(method, params);
    if (!kind) {
      if (turn.retrying && turn.id && [
        'item/plan/delta', 'item/commandExecution/outputDelta', 'item/fileChange/outputDelta', 'item/mcpToolCall/progress',
      ].includes(method)) {
        this._noteTurnRecovered(params.threadId, turn, method === 'item/plan/delta' ? 'plan' : 'tool');
      }
      return;
    }
    if (needFirstProgress) {
      const receivedTick = performance.now();
      if (turn.id) timing.progress(kind, receivedTick);
      // Keep timing only until the RPC identifies the owned turn.
      else if (!turn.earlyProgress.has(turnId) && turn.earlyProgress.size < 8) turn.earlyProgress.set(turnId, { kind, receivedTick });
    }
    if (turn.retrying && turn.id) this._noteTurnRecovered(params.threadId, turn, kind);
  }

  _metricItem(phase, params) {
    const receivedAt = new Date().toISOString();
    const receivedTick = performance.now();
    const turn = this.threads.get(params?.threadId)?.active;
    if (!turn?.owned || turn.terminal || turn.metricsDisabled) return;
    const turnId = this._metadataText(params.turnId, 200);
    const itemId = this._metadataText(params.item?.id, 200);
    if (!turnId || !itemId || turn.early.has(turnId) || (turn.id && turn.id !== turnId)) return;
    const item = params.item;
    const kinds = {
      commandExecution: 'shell', fileChange: 'file_write', dynamicToolCall: 'other',
      collabAgentToolCall: 'delegate', webSearch: 'network', imageView: 'file_read',
    };
    const compaction = item.type === 'contextCompaction';
    let kind = Object.hasOwn(kinds, item.type) ? kinds[item.type] : null;
    if (item.type === 'mcpToolCall') kind = item.server === 'harnesshub' ? 'hub' : 'other';
    if (INCOMPLETE_TOOL_ITEMS.has(item.type)) {
      // This is evidence of a call we cannot account for completely. A marker
      // seen before the start response must still wait for ownership confirmation.
      this._queueMetricItem(turn, { threadId: params.threadId, turnId, gap: true });
      return;
    }
    if (!compaction && !kind) return;
    const statuses = { inProgress: 'running', completed: 'completed', failed: 'failed',
      declined: 'cancelled', interrupted: 'cancelled' };
    const nativeStatus = Object.hasOwn(statuses, item.status) ? statuses[item.status] : null;
    const status = phase === 'started' ? 'running'
      : nativeStatus === 'running' ? 'unknown'
      : nativeStatus ?? (compaction || ['webSearch', 'imageView'].includes(item.type) ? 'completed' : 'unknown');
    const event = { threadId: params.threadId, turnId, itemId, phase, kind: compaction ? null : kind,
      status, durationMs: Number.isSafeInteger(item.durationMs) && item.durationMs >= 0 ? item.durationMs : null,
      compaction, receivedAt, receivedTick };
    // A notification may precede the turn/start response. Keep only the safe projection,
    // then publish it after that response establishes which turn belongs to this request.
    this._queueMetricItem(turn, event);
  }

  _queueMetricItem(turn, event) {
    if (!turn.metricsStarted) {
      if (turn.earlyMetrics.length >= MAX_EARLY_METRICS) this._disableTurnMetrics(event.threadId, turn);
      else turn.earlyMetrics.push(event);
    }
    else this._publishMetricItem(turn, event);
  }

  _publishMetricItem(turn, event) {
    if (turn.terminal || turn.metricsDisabled || event.turnId !== turn.id) return;
    if (event.gap) { this._disableTurnMetrics(event.threadId, turn); return; }
    const previous = turn.metricItems.get(event.itemId);
    if (previous === 'completed' || previous === event.phase) return;
    if (!turn.metricItems.has(event.itemId) && turn.metricItems.size >= MAX_METRIC_ITEMS) {
      this._disableTurnMetrics(event.threadId, turn);
      return;
    }
    turn.metricItems.set(event.itemId, event.phase);
    this.emit('metric-item', event);
  }

  _disableTurnMetrics(threadId, turn) {
    turn.metricsDisabled = true;
    turn.earlyMetrics = [];
    turn.metricItems.clear();
    if (turn.metricsStarted && !turn.metricGapEmitted) {
      turn.metricGapEmitted = true;
      this.emit('metric-gap', { threadId, turnId: turn.id });
    }
  }

  /** Work events of the owned turn only; ones that precede the turn/start response wait for it. */
  _work(params, event) {
    const turn = this.threads.get(params?.threadId)?.active;
    if (!turn?.owned || turn.terminal || !event) return;
    const turnId = this._metadataText(params.turnId, 200);
    if (!turnId || turn.early.has(turnId) || (turn.id && turn.id !== turnId)) return;
    const value = { threadId: params.threadId, turnId, ...event };
    if (turn.workStarted) this._emitWork(turn, value);
    else if (event.type === 'live') this._queueEarlyLive(turn, value);
    else if (turn.earlyWork.length < MAX_EARLY_WORK) turn.earlyWork.push(value);
  }

  _emitWork(turn, value) {
    if (value.type === 'live') value.event = { ...value.event, sequence: ++turn.liveSequence };
    this.emit('work', value);
  }

  _queueEarlyLive(turn, value) {
    if (value.event.activity_id !== undefined) {
      const activity = JSON.stringify([value.turnId, value.event.activity_id]);
      if (!turn.earlyLiveActivities.has(activity)) {
        if (value.event.type !== 'start' || turn.earlyLiveActivities.size >= 128) return;
        turn.earlyLiveActivities.add(activity);
      }
    }
    const key = JSON.stringify([value.turnId, value.event.activity_id ?? null, value.event.type]);
    const previous = turn.earlyLive.get(key);
    if (!previous && turn.earlyLive.size >= MAX_EARLY_LIVE && value.event.type !== 'end') return;
    const previousBytes = previous ? Buffer.byteLength(JSON.stringify(previous)) : 0;
    // Keep lifecycle markers even under large pre-start streams; snapshots replace
    // prior snapshots in place, and source sequences are assigned at delivery.
    const available = MAX_EARLY_LIVE_BYTES - turn.earlyLiveBytes + previousBytes;
    const metadata = { ...value, event: { ...value.event } };
    delete metadata.event.text;
    const overhead = Buffer.byteLength(JSON.stringify(metadata));
    if (value.event.text !== undefined) {
      const limit = Math.max(0, Math.floor((available - overhead - 16) / 4));
      value.event = { ...value.event, text: limit ? value.event.text.slice(-limit).toWellFormed() : '' };
    }
    const bytes = Buffer.byteLength(JSON.stringify(value));
    if (bytes > available && value.event.type !== 'end') return;
    turn.earlyLiveBytes += bytes - previousBytes;
    if (previous) Object.assign(previous, value);
    else { turn.earlyLive.set(key, value); turn.earlyWork.push(value); }
  }

  _nativeLive(method, params) {
    if (!this.liveActivity.enabled || this.failure || !LIVE_CODEX_METHODS.has(method)) return;
    const threadId = params?.threadId;
    const turn = this.threads.get(threadId)?.active;
    const turnId = this._metadataText(params?.turnId, 200);
    if (!turn?.owned || turn.terminal || turn.liveDisabledForTurn || !turnId || turn.early.has(turnId) || turn.id && turn.id !== turnId) return;
    let live = turn.liveReducers.get(turnId);
    if (!live) {
      if (turn.liveReducers.size >= 8) return;
      live = new CodexLiveActivity({ executionId: turnId, maxItems: turn.workStarted ? 1000 : 128,
        showThoughts: () => this.liveActivity.enabled && this.liveActivity.showThoughts(threadId) === true,
        emit: event => this._work({ threadId, turnId }, { type: 'live', event }) });
      turn.liveReducers.set(turnId, live);
    }
    live.observe(method, params);
  }

  _endLive(threadId, turn, status) {
    const live = turn.liveReducers.get(turn.id);
    if (live && this.liveActivity.enabled && turn.owned && !turn.terminal) live.end(status === 'interrupted' ? 'cancelled' : status);
    for (const value of turn.liveReducers.values()) value.clear();
    turn.liveReducers.clear();
  }

  _modelRerouted(params) {
    const turn = this.threads.get(params?.threadId)?.active;
    if (!turn?.owned || turn.terminal) return;
    const turnId = this._metadataText(params.turnId, 200);
    const model = this._metadataText(params.toModel, 200);
    if (!turnId || !model || turn.early.has(turnId) || (turn.id && turn.id !== turnId)) return;
    this._noteTurnRecovered(params.threadId, turn, 'model');
    if (turn.metricsStarted) this._publishModelRerouted(params.threadId, turn, model);
    else if (turn.earlyReroutes.has(turnId) || turn.earlyReroutes.size < 8) turn.earlyReroutes.set(turnId, model);
  }

  _publishModelRerouted(threadId, turn, model) {
    if (turn.terminal || turn.reroutedModel === model) return;
    turn.reroutedModel = model;
    this.emit('model-rerouted', { threadId, turnId: turn.id, model });
  }

  async _interrupt(threadId, turn) {
    if (turn.interrupting) return turn.interrupting;
    turn.interrupting = this._interruptTurn(threadId, turn);
    try { return await turn.interrupting; }
    finally { turn.interrupting = null; }
  }

  async _interruptTurn(threadId, turn) {
    if (turn.terminal) return 'already_finished';
    this._cancelApprovals(threadId);
    const id = turn.id ?? await bounded(turn.started.promise, CLOSE_TIMEOUT, 'Codex turn start was not confirmed', 'CLEANUP_FAILED');
    if (turn.terminal) return 'already_finished';
    try { await this._request('turn/interrupt', { threadId, turnId: id }, CLOSE_TIMEOUT); }
    catch (error) { if (!turn.terminal) throw error; }
    const result = await bounded(turn.done.promise, CLOSE_TIMEOUT, 'Codex turn cancellation was not confirmed', 'CLEANUP_FAILED')
      .catch(error => { if (turn.terminal && turn.terminalStatus === 'failed') return { status: 'failed' }; throw error; });
    return result.status === 'interrupted' ? 'interrupted' : 'already_finished';
  }

  _assertReady() {
    if (this.failure) throw this.failure;
    if (!this.ready) throw nativeError('CODEX_UNSUPPORTED', 'Codex runtime is not initialized');
  }

  _send(frame) {
    if (this.failure) throw this.failure;
    if (!this.child || this.child.stdin.destroyed || this.child.stdin.writableEnded) {
      throw nativeError('PEER_CLOSED', 'Codex transport is unavailable');
    }
    this.child.stdin.write(`${JSON.stringify(frame)}\n`);
  }

  _request(method, params, timeoutMs = RPC_TIMEOUT) {
    // Conservatively treat even rejected/uncertain submitted input as history;
    // this flag permits only a provably empty context to be replaced.
    if (['turn/start', 'thread/inject_items'].includes(method)) {
      const thread = this.threads.get(params?.threadId);
      if (thread) thread.hasHistory = true;
    }
    const id = this.nextId++;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        // One late reply to a timed-out request is valid. IDs are never reused.
        this.expiredRequests.add(id);
        if (this.expiredRequests.size > 128) this.expiredRequests.delete(this.expiredRequests.values().next().value);
        reject(nativeError('TIMEOUT', `Codex ${method} request timed out`));
      }, timeoutMs);
      this.pending.set(id, { resolve, reject, timer, method });
      try { this._send({ id, method, params }); }
      catch (error) { clearTimeout(timer); this.pending.delete(id); reject(error); }
    });
  }

  _message(frame) {
    if (!frame || typeof frame !== 'object' || Array.isArray(frame) || 'jsonrpc' in frame) {
      throw new Error('Invalid frame');
    }
    if (typeof frame.method === 'string') {
      if ('result' in frame || 'error' in frame) throw new Error('Invalid method frame');
      if ('id' in frame) this._serverRequest(frame);
      else this._notification(frame.method, frame.params);
      return;
    }
    if (!('id' in frame) || (('result' in frame) === ('error' in frame))) throw new Error('Invalid response');
    const request = this.pending.get(frame.id);
    if (!request && this.expiredRequests.delete(frame.id)) return;
    if (!request) throw new Error('Unknown response');
    this.pending.delete(frame.id);
    clearTimeout(request.timer);
    if ('error' in frame) {
      // Server error text/data can contain command output or credentials.
      const auth = isAuthFailure(frame.error);
      const code = auth ? 'CODEX_AUTH_REQUIRED' : frame.error?.code === -32601 ? 'CODEX_UNSUPPORTED' : 'CODEX_REQUEST_FAILED';
      // Only a classification leaves this frame: a resume of a thread Codex does not know is
      // `notFound` (conversation-branches not_found); the native text itself is dropped.
      const notFound = request.method === 'thread/resume'
        && /not.?found|no such|does not exist|unknown thread|no rollout/i.test(String(frame.error?.message ?? ''));
      const steerTargetRejected = request.method === 'turn/steer' && frame.error?.code === -32600
        && /no active turn|no turn is active|turn id mismatch|expected(?: active)? turn|not steerable/i.test(String(frame.error?.message ?? ''));
      request.reject(Object.assign(nativeError(code, `Codex ${request.method} request failed`), { requestRejected: true,
        nativeMethod: request.method,
        ...(Number.isSafeInteger(frame.error?.code) ? { nativeCode: frame.error.code } : {}),
        ...(notFound ? { notFound: true } : {}),
        ...(steerTargetRejected ? { steerTargetRejected: true } : {}) }));
    } else request.resolve(frame.result);
  }

  /** The route thread a helper thread belongs to (following nested helpers), or null. */
  _rootOf(threadId) {
    let current = threadId;
    for (let depth = 0; depth < 8 && typeof current === 'string'; depth += 1) {
      if (this.threads.has(current)) return current;
      current = this.children.get(current);
    }
    return null;
  }

  _adoptChild(childId, parentId) {
    if (!text(childId) || childId.length > 256 || childId === parentId || this.threads.has(childId)) return false;
    if (!this.children.has(childId)) {
      this.children.set(childId, parentId);
      if (this.children.size > MAX_CHILD_THREADS) {
        const oldest = this.children.keys().next().value;
        this.children.delete(oldest);
        this.childItems.delete(oldest);
      }
    }
    return true;
  }

  /**
   * Background tasks: helpers of a route thread, from that thread's collab / subAgentActivity
   * items (any turn), `thread/started` with a known parent, and the helper threads' own
   * turns and items (activity count / latest activity). Only events of threads known as
   * this route's helpers count; none of it touches the route's own turn, steps or metrics.
   */
  _background(method, params) {
    const threadId = params?.threadId ?? null;
    const emit = (root, id, task, origin = {}) => this.emit('background', { threadId: root, id, task, ...origin });
    const spawned = id => item?.type === 'collabAgentToolCall' && item.tool === 'spawnAgent' &&
      Array.isArray(item.receiverThreadIds) && item.receiverThreadIds.includes(id);
    if (method === 'thread/started') {
      const thread = plainObject(params?.thread);
      const parent = text(thread?.parentThreadId);
      const root = parent ? this._rootOf(parent) : null;
      if (root && this._adoptChild(thread.id, parent)) emit(root, thread.id, { kind: 'subagent' });
      return;
    }
    if (typeof threadId !== 'string') return;
    const item = method === 'item/started' || method === 'item/completed' ? params.item : null;
    if (this.threads.has(threadId)) {
      for (const { id, patch } of backgroundTasks(item)) if (this._adoptChild(id, threadId))
        emit(threadId, id, patch, spawned(id) && typeof params.turnId === 'string' ? { turnId: params.turnId } : {});
      return;
    }
    const root = this._rootOf(threadId);
    if (!root) return;
    if (method === 'turn/started') { emit(root, threadId, { kind: 'subagent', status: 'running', reopen: true }); return; }
    if (!item) return;
    // A helper may spawn helpers of its own; they belong to the same route.
    for (const { id, patch } of backgroundTasks(item)) if (this._adoptChild(id, threadId))
      emit(root, id, patch, spawned(id) ? { parentTaskId: threadId } : {});
    const completed = method === 'item/completed';
    const projected = workItem(completed ? 'completed' : 'started', item);
    if (!projected || projected.kind === 'thought') return;
    let seen = this.childItems.get(threadId);
    if (!seen) { seen = new Map(); this.childItems.set(threadId, seen); }
    const previous = seen.get(projected.id);
    if (previous && !completed) return;
    const at = millis(completed ? params.completedAtMs : params.startedAtMs) ?? Date.now();
    const status = Object.hasOwn(WORK_STATUSES, item.status) ? WORK_STATUSES[item.status] : undefined;
    const files = item.type === 'commandExecution' && Array.isArray(item.commandActions)
      ? item.commandActions.map(action => helperCommandFile(action, item.cwd))
      : [
        ...(projected.changes ?? []).map(change => ({
          path: change.path, kind: change.change, previous_path: change.previousPath,
          added_lines: change.lines?.added, removed_lines: change.lines?.removed,
        })),
        ...(item.type === 'imageView' ? projected.paths.map(path => ({ path, kind: 'read' })) : []),
      ];
    const details = {
      summary: operationSummary(item.type, projected, item.commandActions),
      status: completed && (!status || status === 'running') ? 'unknown' : status,
      duration_ms: completed ? projected.durationMs : undefined,
      exit_code: completed && projected.kind === 'command' ? projected.exitCode : undefined,
      files,
      message_id: completed && item.status === 'completed' && item.type === 'mcpToolCall'
        && item.server === 'harnesshub' && item.tool === 'messages_send' ? hubSentMessageId(item.result) : undefined,
    };
    const tool = previous?.tool ?? (projected.kind === 'tool' ? projected.title : item.type);
    let operation = backgroundOperation(projected.id, tool, at, details) ?? backgroundOperation(projected.id, item.type, at, details);
    if (!operation) return;
    if (previous) {
      operation = mergeBackgroundOperation(previous, operation);
      if (operation === previous) return;
    }
    seen.set(projected.id, operation);
    if (seen.size > MAX_CHILD_ITEMS) seen.delete(seen.keys().next().value);
    emit(root, threadId, { kind: 'subagent', operation, ...(!previous ? { latestActivity: activityTitle(projected) } : {}) });
  }

  _notification(method, params) {
    if (method === 'thread/settings/updated') {
      this._invalidateStatusSnapshot(typeof params?.threadId === 'string' ? params.threadId : null);
      const thread = this.threads.get(params?.threadId);
      const permission = PERMISSION_MODES[thread?.permissionMode];
      if (thread && !thread.closing) {
        const settings = params.threadSettings;
        const pending = thread.permissionUpdate ?? thread.deferredPermission;
        if (pending && pending.epoch !== thread.permissionEpoch) {
          pending.evidence.reject(this._permissionChangeError(params.threadId));
          return;
        }
        if (pending && confirmsPermission({ ...settings, sandbox: settings?.sandboxPolicy }, PERMISSION_MODES[pending.mode],
          thread.cwd, process.platform === 'win32' || Boolean(this.options.windows))) {
          pending.nativeConfirmed = true;
          pending.evidence.resolve();
          return;
        }
        if (!permission) return;
        thread.nativeReviewer = reviewerOf(settings?.approvalsReviewer);
        thread.permissionSource = method;
        thread.permissionConfirmed = confirmsPermission({ ...settings, sandbox: settings?.sandboxPolicy },
          permission, thread.cwd, process.platform === 'win32' || Boolean(this.options.windows));
      }
      return;
    }
    if (method === 'mcpServer/startupStatus/updated'
      || method === 'thread/status/changed'
      || method === 'thread/closed') {
      this._invalidateStatusSnapshot(typeof params?.threadId === 'string' ? params.threadId : null);
      if (method === 'mcpServer/startupStatus/updated' && params?.name === 'harnesshub' && params.status !== 'starting')
        this.threads.get(params.threadId)?.onHubStartup?.();
      return;
    }
    if (method === 'mcpServer/event/stream/notification' || method === 'skills/changed') {
      this._invalidateStatusSnapshot(null);
      return;
    }
    // These are account-level notifications; no route or thread is required.
    // A multi-bucket update may be partial, so refresh the full account snapshot.
    if (method === 'account/updated') {
      this.speedCatalogEpoch++;
      this.speedCatalogSnapshot = null;
      this.displayModels = null;
      this.emit('service-tiers-changed');
    }
    if (method === 'account/rateLimits/updated' || method === 'account/updated') {
      this.emit('quota-changed');
      return;
    }
    this._observePromptProgress(method, params);
    if (['thread/started', 'turn/started', 'item/started', 'item/completed'].includes(method)) {
      // Unverified against a live multi-agent run: never let it disturb the route's own turn.
      try { this._background(method, params); } catch {}
    }
    if (method === 'turn/started') {
      const turn = this.threads.get(params?.threadId)?.active;
      // A turn whose start request timed out: adopt the turn Codex reports starting.
      if (turn && !turn.terminal && !turn.owned && !turn.id && this._metadataText(params?.turn?.id, 200)) turn.id = params.turn.id;
      if (turn && !turn.terminal && turn.id === params?.turn?.id) {
        this._beginNativeTurn(params.threadId, turn, turn.id);
      }
    } else if (method === 'turn/completed') {
      this._complete(params?.threadId, params?.turn);
    } else if (method === 'model/rerouted') {
      this._modelRerouted(params);
    } else if (method === 'serverRequest/resolved') {
      this.approvals.delete(params?.requestId);
    } else if (method === 'thread/tokenUsage/updated' && this.threads.has(params?.threadId)) {
      const turn = this.threads.get(params.threadId).active;
      if (!turn?.owned || turn.terminal || (turn.id && turn.id !== params.turnId)) return;
      const turnId = this._metadataText(params.turnId, 200);
      if (!turnId) return;
      const safeCount = value => Number.isSafeInteger(value) && value >= 0 ? value : null;
      const breakdown = value => {
        if (!value || typeof value !== 'object' || Array.isArray(value)) return null;
        return Object.fromEntries(['inputTokens', 'outputTokens', 'cachedInputTokens', 'cacheWriteInputTokens', 'reasoningOutputTokens', 'totalTokens']
          .map(key => [key, safeCount(value[key])]));
      };
      const usage = params.tokenUsage;
      const modelContextWindow = safeCount(usage?.modelContextWindow);
      const event = { threadId: params.threadId, turnId, receivedTick: performance.now(),
        fromSessionStart: turn.fromSessionStart === true,
        tokenUsage: { last: breakdown(usage?.last), total: breakdown(usage?.total),
          modelContextWindow: modelContextWindow > 0 ? modelContextWindow : null } };
      if (!turn.metricsStarted) {
        if (turn.earlyUsage.has(turnId) || turn.earlyUsage.size < 8) turn.earlyUsage.set(turnId, event);
      } else {
        this._noteTurnRecovered(params.threadId, turn, 'usage');
        this.emit('usage', event);
      }
    } else if (method === 'turn/plan/updated') {
      if (Array.isArray(params?.plan)) {
        this._work(params, { type: 'plan', plan: params.plan.map(step => ({ text: typeof step?.step === 'string' ? step.step : null,
          status: PLAN_STATUSES[step?.status] ?? 'pending' })) });
      }
    } else if (method === 'item/started' || method === 'item/completed') {
      try { this.backgroundCommands.observe(method, params, this.threads.get(params?.threadId)?.active); } catch {}
      this._metricItem(method === 'item/started' ? 'started' : 'completed', params);
      const phase = method === 'item/started' ? 'started' : 'completed';
      // Live summary handling gates before inspecting the summary getter. Legacy
      // mode retains its historical completed-item projection unchanged.
      const projected = this.liveActivityConfigured && params?.item?.type === 'reasoning' ? null : workItem(phase, params?.item);
      if (projected) this._work(params, { type: 'item', phase, at: millis(phase === 'started' ? params.startedAtMs : params.completedAtMs), item: projected });
      // Only whether a final answer was written: its text stays in Codex.
      const turn = this.threads.get(params?.threadId)?.active;
      const item = params?.item;
      if (method === 'item/completed' && turn && !turn.terminal && (!turn.id || turn.id === params.turnId)
        && item?.type === 'agentMessage' && item.phase === 'final_answer' && typeof item.text === 'string' && item.text.trim()) {
        turn.finalAnswer = true;
      }
      // Ordering only (no text): Hub sends, other completed work, and agent messages of this turn.
      if (method === 'item/completed' && turn?.owned && !turn.terminal && (!turn.id || turn.id === params.turnId) && item) {
        turn.itemSeq = (turn.itemSeq ?? 0) + 1;
        if (item.type === 'mcpToolCall' && item.server === 'harnesshub' && item.tool === 'messages_send' && item.status === 'completed') turn.sendSeq = turn.itemSeq;
        else if (item.type === 'agentMessage') { if (typeof item.text === 'string' && item.text.trim()) turn.answerSeq = turn.itemSeq; }
        else if (['commandExecution', 'fileChange', 'mcpToolCall', 'dynamicToolCall', 'collabAgentToolCall', 'webSearch'].includes(item.type)) turn.workSeq = turn.itemSeq;
      }
    } else if (method === 'error') {
      // Only the category leaves this process; the message may quote the prompt or the server.
      const thread = this.threads.get(params?.threadId);
      if (thread?.active && !thread.active.terminal) {
        const turn = thread.active, turnId = this._metadataText(params.turnId, 200);
        if (!turnId || (turn.id && turn.id !== turnId) || turn.early.has(turnId)) return;
        // A notification cannot authorize recovery on its own. Keep only safe metadata
        // for this exact turn, and consult it only after a matching failed completion.
        if (turnId && (!turn.id || turn.id === turnId) && !turn.early.has(turnId)) {
          if (params.willRetry === false && (turn.nonRetryFailures.has(turnId) || turn.nonRetryFailures.size < 8))
            turn.nonRetryFailures.set(turnId, upstreamTurnFailure(params.error?.codexErrorInfo));
          else if (params.willRetry === true) turn.nonRetryFailures.delete(turnId);
        }
        const event = { threadId: params.threadId, willRetry: params.willRetry === true, kind: errorKind(params.error?.codexErrorInfo) };
        if (turn.id) {
          if (event.willRetry) turn.retrying = true;
          this.emit('turn-error', event);
        } else if (turn.earlyTurnErrors.length < 64) turn.earlyTurnErrors.push({ ...event, turnId });
      }
    }
    this._nativeLive(method, params);
    // Raw reasoning, replies and tool output remain private. The opt-in adapter
    // forwards readable summaries and metadata-only generation/progress signals.
  }

  _complete(threadId, result, confirmed = null) {
    const thread = this.threads.get(threadId);
    const turn = thread?.active;
    if (!turn || turn.terminal || !this._metadataText(result?.id, 200) || (turn.id && turn.id !== result.id)) return;
    if (!terminalStatuses.has(result.status)) throw new Error('Invalid turn completion');
    const authRequired = result.status === 'failed' && (confirmed?.authRequired || isAuthFailure(result.error));
    const upstreamFailure = result.status !== 'failed' || authRequired ? null : confirmed
      ? confirmed.upstreamFailure
      : result.error && Object.hasOwn(result.error, 'codexErrorInfo') ? upstreamTurnFailure(result.error.codexErrorInfo)
      : turn.nonRetryFailures.get(result.id) ?? null;
    if (!turn.id && turn.owned) {
      if (turn.early.size >= 8) throw new Error('Too many unmatched Codex completions');
      turn.early.set(result.id, { id: result.id, status: result.status,
        authRequired, upstreamFailure });
      return;
    }
    turn.id = result.id;
    this._endLive(threadId, turn, result.status);
    turn.terminal = true;
    turn.terminalStatus = result.status;
    if (turn.owned) turn.timing?.finish(result.status);
    this.backgroundCommands.completeTurn(threadId, turn);
    void this._flushDeferredPermission(threadId, thread);
    turn.started.resolve(turn.id);
    this._cancelApprovals(threadId);
    // Nobody awaits a resumed (or orphaned) turn's prompt; free the thread for the next input.
    if (!turn.owned && thread.active === turn) thread.active = null;
    if (turn.owned) this.emit('native-turn-completed', { threadId, turnId: turn.id, status: result.status });
    turn.nonRetryFailures.clear();
    if (authRequired) {
      turn.done.reject(nativeError('CODEX_AUTH_REQUIRED', 'Codex turn requires authentication'));
    } else turn.done.resolve({ status: result.status, ...(upstreamFailure ? { upstreamFailure } : {}), ...(turn.finalAnswer ? { finalAnswer: true } : {}),
      // Work and then an answer after the turn's last Hub messages_send (e.g. an early "starting").
      ...(turn.sendSeq > 0 && turn.workSeq > turn.sendSeq && turn.answerSeq > turn.workSeq ? { answeredAfterSend: true } : {}) });
  }

  _serverRequest({ id, method, params }) {
    if (typeof id !== 'number' && typeof id !== 'string') throw new Error('Invalid request ID');
    const kind = method === 'item/commandExecution/requestApproval' ? 'command'
      : method === 'item/fileChange/requestApproval' ? 'file_change' : null;
    if (!kind) {
      // Say which request was refused: a silent refusal looked like a turn that chose not to reply.
      this.emit('unsupported-request', { method: /^[A-Za-z0-9_/]{1,64}$/.test(method ?? '') ? method : 'invalid' });
      this._send({ id, error: { code: -32601, message: 'Unsupported client request' } });
      return;
    }
    // A sub-agent's request belongs to the route thread that spawned it: it is reviewed on that route's card while the
    // route's turn is still running (a helper has its own turn id), and is cancelled once that turn has ended.
    const helperThreadId = this.threads.has(params?.threadId) ? null : this._rootOf(params?.threadId) ? params.threadId : null;
    const routeThreadId = helperThreadId ? this._rootOf(helperThreadId) : params?.threadId;
    const thread = this.threads.get(routeThreadId);
    if (typeof params?.turnId !== 'string' || !thread || thread.closing || !thread.active || thread.active.terminal
      || (thread.active?.permissionMode ?? thread.permissionMode) && !(thread.active?.permissionConfirmed ?? thread.permissionConfirmed)
      || (!helperThreadId && thread.active.id && thread.active.id !== params?.turnId)
      || (helperThreadId && !thread.active.id)) {
      this._send({ id, result: { decision: 'cancel' } });
      return;
    }
    const routeTurnId = helperThreadId ? thread.active.id : params.turnId;
    if (this.approvals.has(id)) throw new Error('Duplicate server request ID');
    const offered = params.availableDecisions;
    const decisions = Array.isArray(offered)
      ? ['accept', 'acceptForSession', 'decline', 'cancel'].filter(value => offered.includes(value))
      : ['accept', 'decline', 'cancel', ...(kind === 'command' && SESSION_APPROVAL_BASELINES.has(this.version) ? ['acceptForSession'] : [])];
    const review = this._review(id, kind, params);
    const originalTurn = thread.active;
    const isCurrent = () => this.threads.get(routeThreadId) === thread && !thread.closing
      && thread.active === originalTurn && !originalTurn.terminal && (!originalTurn.id || originalTurn.id === routeTurnId)
      && (!helperThreadId || this._rootOf(helperThreadId) === routeThreadId);
    const approval = { id, threadId: routeThreadId, turnId: routeTurnId, helperThreadId, kind, decisions, isCurrent,
      review: review.unavailable ? null : review,
      reviewUnavailable: review.unavailable,
      respond: decision => {
        if ((decision !== 'cancel' && (!decisions.includes(decision) || !isCurrent())) || this.approvals.get(id) !== approval || this.failure) return false;
        this.approvals.delete(id);
        this._send({ id, result: { decision } });
        return true;
      } };
    if (!helperThreadId) this._noteTurnRecovered(routeThreadId, originalTurn, 'tool');
    this.approvals.set(id, approval);
    if (!this.emit('approval', approval)) approval.respond('cancel');
  }

  _review(id, kind, params) {
    // File approval frames contain no patch. Do not enable blind file approval.
    // Managed network and extra resource permissions need their own target
    // projection; a shell preview alone does not describe those grants.
    if (kind !== 'command') return { unavailable: 'file_change' };
    if (params.grantRoot) return { unavailable: 'grant_root' };
    if (params.networkApprovalContext) return { unavailable: 'network' };
    if (params.additionalPermissions) return { unavailable: 'additional_permissions' };
    if (typeof params.command !== 'string' || !params.command.trim()) return { unavailable: 'missing_command' };
    const secrets = [this.options.token, ...Object.entries(process.env)
      .filter(([key, value]) => /TOKEN|KEY|SECRET|PASSWORD|CREDENTIAL/i.test(key) && value)
      .map(([, value]) => value)];
    const redact = text => {
      let safe = text;
      for (const secret of secrets) if (secret) safe = safe.replaceAll(secret, '[redacted]');
      return safe;
    };
    const command = redact(params.command);
    // Unknown inline credentials cannot be safely summarized for a Hub card.
    if (INLINE_APPROVAL_CREDENTIAL.test(command))
      return { unavailable: 'inline_credentials' };
    const scope = typeof params.cwd === 'string' ? redact(params.cwd) : null;
    if (scope?.length > 2000) return { tooLong: 'scope' };
    const long = command.length > 2000;
    const split = command.length > 4000;
    // Keep a surrogate pair together when displaying a command across both fields.
    const boundary = /[\uD800-\uDBFF]/.test(command.charAt(1899)) ? 1899 : 1900;
    const remainder = split ? command.slice(boundary) : command;
    if (remainder.length > 4000) return { tooLong: 'command' };
    const reason = typeof params.reason === 'string' ? redactApprovalPatterns(redact(params.reason)).trim() : '';
    const safeReason = reason !== command.trim() && !INLINE_APPROVAL_CREDENTIAL.test(reason) && !/[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]/.test(reason);
    const description = safeReason && reason.length > 800 ? reason.slice(0, 799).toWellFormed() + '…' : reason;
    return {
      summary: long ? `${command.slice(0, boundary)}\n…${msg(`（${split ? '剩余命令' : '完整命令'}见参数摘要）`, ` (${split ? 'remainder' : 'full command'} in parameters summary)`)}` : command,
      ...(safeReason && description ? { description } : {}),
      scope,
      ...(long ? { parametersSummary: remainder } : {}),
      fingerprint: createHash('sha256').update(JSON.stringify({ id, kind, params })).digest('hex'),
    };
  }

  _cancelApprovals(threadId) {
    for (const approval of this.approvals.values()) {
      if (approval.threadId === threadId) approval.respond('cancel');
    }
  }

  _fail(error, kill = true) {
    if (this.failure) return;
    this.failure = error;
    this.ready = false;
    this.backgroundCommands.configure(false);
    for (const request of this.pending.values()) { clearTimeout(request.timer); request.reject(error); }
    this.pending.clear();
    this.expiredRequests.clear();
    this.approvals.clear();
    for (const [threadId, thread] of this.threads) {
      if (thread.active) this._endLive(threadId, thread.active, 'failed');
      thread.active?.started.reject(error);
      thread.active?.done.reject(error);
    }
    if (kill) this.child?.kill();
  }
}
