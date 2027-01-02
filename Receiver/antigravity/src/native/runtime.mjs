// Antigravity native runtime for the shared receiver connector.
// Drives Antigravity through its Agent Client Protocol (ACP) stdio server (`agy acp --stdio`).
//
// Prompts, replies, thoughts, tool inputs/outputs and credentials never reach logs;
// only bounded display projections (titles, commands, paths, line-diff counts) and
// structured telemetry counters leave this adapter.
import { EventEmitter } from 'node:events';
import { spawn } from 'node:child_process';
import { nativeCommand } from '../../../common/native-command.mjs';
import { msg } from '../../../common/locale.mjs';
import { antigravityEnvironment } from './environment.mjs';
import { createHash, randomUUID } from 'node:crypto';
import { chmod, mkdir, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { performance } from 'node:perf_hooks';
import { AcpPeer } from './peer.mjs';
import { AntigravityPlan } from './plan.mjs';
import { AntigravityBackground } from './background.mjs';
import { addGenerationTotals, readContextGeneration, readGenerationProgress } from './context-breakdown.mjs';
import { startLifecycleHooks } from './lifecycle-hooks.mjs';
import { HELPER_TOOL, helperToolArguments, startHelperBridge } from './helper-bridge.mjs';
import { HELPER_NATIVE_VERSION, runHelperSession } from './helper-session.mjs';
import { ANTIGRAVITY_EXTENSION_CAPABILITIES } from './extensions.mjs';
import { readAntigravityQuotaSnapshot } from '../quotas.mjs';
import { collectSecretValues, secretRedactor } from '../../../common/secret-redaction.mjs';
import {
  LOCAL_SERVER_NAME,
  createAttachmentPermissionState,
  setAttachmentPermissionMode,
  writeAntigravityAttachmentBinding,
} from '../../../common/local-attachments.mjs';
import { acpResumeError } from '../../../common/branch-sessions.mjs';
import { confirmNativeCompletion } from '../../../common/turn-controls.mjs';
import { StreamingText } from '../../../common/live-activity.mjs';
import { acpPromptProgressKind, startPromptTiming } from '../../../common/prompt-timing.mjs';
import { countLineDiff, countTextLines } from '../../../common/work-log.mjs';

const INIT_TIMEOUT = 30_000;
const SETTINGS_TIMEOUT = 120_000;
const CLOSE_TIMEOUT = 10_000;
const CANCEL_TIMEOUT = 10_000;
const STOP_GRACE_MS = 1_500;
const STOP_KILL_MS = 500;
const MAX_CALLS_PER_TURN = 500;
const MAX_LIFECYCLE_SESSIONS = 500;
const MAX_LIFECYCLE_EVENTS = 64;
const MAX_DIFF_CHARS = 4_000;
const THOUGHT_LIMIT_BYTES = 64 * 1024;
const THOUGHT_CHUNK_LIMIT = 100_000;
const AUTH_WARNING_LIMIT = 4_096;

// agy 1.5.9 renders an upstream OAuth failure as an agent_message_chunk even
// though session/prompt succeeds. Match its warning envelope and credential
// markers together, never a bare 401 in a normal answer or tool result.
function isNativeAuthWarning(text) {
  return /^\s*⚠\uFE0F?/u.test(text)
    && /\b401\b/.test(text)
    && /\b(?:unauthorized|unauthenticated)\b/i.test(text)
    && /\binvalid authentication credentials\b/i.test(text);
}

function isAuthError(error) {
  return error?.code === 'ANTIGRAVITY_AUTH_REQUIRED' || error?.code === 401
    || error?.code === 'UNAUTHENTICATED'
    || error?.code === -32000 && /auth|unauthorized|unauthenticated/i.test(error?.message ?? '');
}

const USAGE_COUNTERS = {
  inputTokens: ['inputTokens', 'input_tokens'],
  outputTokens: ['outputTokens', 'output_tokens'],
  cachedInputTokens: ['cachedReadTokens', 'cachedInputTokens', 'cached_input_tokens', 'cacheReadInputTokens'],
  reasoningOutputTokens: ['thoughtTokens', 'reasoningOutputTokens', 'reasoning_output_tokens'],
  cacheWriteInputTokens: ['cachedWriteTokens', 'cacheWriteInputTokens', 'cache_write_input_tokens'],
};
const usageCounters = value => Object.fromEntries(Object.keys(USAGE_COUNTERS).map(key => [key, value]));
const tokenCount = value => Number.isSafeInteger(value) && value >= 0 ? value : null;
const addTokens = (base, value) => base !== null && value !== null ? tokenCount(base + value) : null;

function normalizeUsage(raw) {
  const values = Object.fromEntries(Object.entries(USAGE_COUNTERS).map(([key, aliases]) => {
    const alias = aliases.find(name => Object.hasOwn(raw, name));
    return [key, tokenCount(alias === undefined ? undefined : raw[alias])];
  }));
  // agy 1.5.9's native cache fields are disjoint buckets: inputTokens is
  // uncached input, unlike Hub's inclusive input_tokens. Verified with the
  // real ACP executable against a synthetic Gemini response (1000/700 -> 300/700).
  if (Object.hasOwn(raw, 'cachedReadTokens') || Object.hasOwn(raw, 'cachedWriteTokens')) {
    const sum = addTokens(addTokens(values.inputTokens, values.cachedInputTokens), values.cacheWriteInputTokens);
    const total = tokenCount(raw.totalTokens);
    const fromTotal = total !== null && values.outputTokens !== null ? tokenCount(total - values.outputTokens) : null;
    values.inputTokens = Object.hasOwn(raw, 'totalTokens') && fromTotal !== sum ? null : sum;
  }
  for (const [part, whole] of [['cachedInputTokens', 'inputTokens'], ['reasoningOutputTokens', 'outputTokens'],
    ['cacheWriteInputTokens', 'inputTokens']]) {
    if (values[part] !== null && values[whole] !== null && values[part] > values[whole]) values[part] = null;
  }
  if (values.cacheWriteInputTokens !== null && values.inputTokens !== null && values.cachedInputTokens !== null
    && values.cacheWriteInputTokens > values.inputTokens - values.cachedInputTokens) values.cacheWriteInputTokens = null;
  return values;
}

const DISALLOWED_CONTROLS = /[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F-\u009F]/g;
const INLINE_APPROVAL_CREDENTIAL = /(?:bearer\s+(?!\[redacted\])\S+|(?:token|password|secret|api[_-]?key)\s*[=:]\s*(?!["']?\[redacted\])\S+)/i;

const nativeError = (code, message, extra = {}) => Object.assign(new Error(message), { code, ...extra });

// 1.5.9 can end the old RPC before echoing queued input. 1.5.14 is the
// earliest verified no-echo release. Keep unknown and older builds on the
// matching echo / supplemental result path.
function supportsPromptHandoff(version) {
  const match = /^1\.(\d+)\.(\d+)$/.exec(version);
  return !!match && (Number(match[1]) > 5 || (Number(match[1]) === 5 && Number(match[2]) >= 14));
}

/**
 * Appended to Antigravity's system prompt for every route session: its final answer is
 * invisible; the Hub MCP tools (`harnesshub`) and local attachment bridge (`harnesshub_local`)
 * are how it speaks and exchanges files.
 */
export const CHANNEL_INSTRUCTIONS = [
  '你在 HarnessHub 里替一位好友发言。这个会话里的最终回答和过程说明不会显示给任何人。',
  '让别人看到回复时，调用 harnesshub 的 messages_send 工具（payload 是 JSON 对象：membership_id、client_message_id、body，回复时加 parent_message_id）；需要用户选择或确认时，也可以用 interactions_create 发布公开卡片。',
  '发送本机图片或文件附件时，调用本次会话绑定的附件 MCP 服务的 attachments_send；读取消息中的原附件字节时，调用该服务的 attachments_cache。',
  'MCP 工具按原生提供的 schema 调用：延迟加载的工具先读取当前服务目录中的工具 JSON，再用 call_mcp_tool，参数为 ServerName、ToolName、Arguments（JSON 对象）。不要从服务名猜造 mcp_ 开头的工具名，也不要把 MCP 调用交给通用命令执行工具。',
  '需要公开回应时，先发布消息、附件或卡片，再结束这一轮；不需要回应时不要调用写工具，最终回答留空。',
  '工作期间收到新的定向消息，若需要回应，下一次工具调用先用 messages_send 公开有内容的简短回复，再继续当前任务；这次回复优先于 task.md 更新和业务工具。能直接回答的现在回答，需核实的说明已知进展、调整或阻塞；纯同步、致谢和已经答复的内容保持静默。',
  '多步骤工作先用原生文件写入/编辑工具维护当前会话 artifact 目录中的 task.md；用 Markdown 清单 - [ ] 表示待做、- [/] 表示进行中、- [x] 表示完成。同一时间只有一项进行中。',
  '先单独保存 task.md 并等待成功，再开始该步骤的业务工具；切换步骤前先保存上一步完成和下一步进行中的状态，不与新步骤操作并发。失败或未核实的工作保留未完成，核实完成后及时更新；恢复会话时先读取核对已有 task.md。',
  'task.md 只用于自己的进度，不要把它当作消息发到 HarnessHub；简单问答或一步就能完成的事不需要清单。',
  '独立且值得并行的代码库研究、文件定位和审查，优先用 invoke_subagent 委派给 research；明确任务范围、已知信息和返回要求。默认 Model=inherit，不自行改用其他模型。简单工作不强造子任务。',
  '子代理向主代理返回结果，由主代理核实后统一通过 Hub 公开回应。当前 ACP 未验证子代理命令/写入审批转发，子代理优先只读研究；需要命令或修改时由主代理在本会话正常审批和执行，不绕过权限、不向子代理复制渠道凭据。',
  '耗时命令可用 run_command 的 WaitMsBeforeAsync 转后台。交付前核实相关结果。',
  '不支持原生 schedule 定时唤醒。不要用 schedule 安排本任务的续跑；可继续的工作在当前回合完成，需要外部条件时用 Hub 消息或交互卡说明具体阻塞并等待新输入。',
].join('\n');

// Antigravity exposes `default` / `accept-edits` / `plan`. It has no `bypassPermissions` mode,
// so `full_access` sets `accept-edits` natively and additionally auto-approves `allow_once`
// permission requests inside `_handlePermissionRequest`.
const PERMISSION_MODES = Object.freeze({
  default: 'default',
  workspace_write: 'accept-edits',
  full_access: 'accept-edits',
});

const EDIT_KINDS = new Set(['edit', 'delete', 'move']);
const DENY_AUTO_EDIT_SEGMENTS = new Set(['.git', '.harness', '.ssh', '.gnupg', 'connector-state']);

const ACP_WORK_KINDS = new Map([
  ['execute', 'command'],
  ['read', 'read'],
  ['edit', 'edit'],
  ['delete', 'edit'],
  ['move', 'edit'],
  ['search', 'search'],
  ['fetch', 'fetch'],
]);

const ACP_METRIC_KINDS = new Map([
  ['execute', 'shell'],
  ['read', 'file_read'],
  ['edit', 'file_write'],
  ['delete', 'file_write'],
  ['move', 'file_write'],
  ['search', 'search'],
  ['fetch', 'network'],
]);

const ACP_TOOL_STATUSES = new Map([
  ['pending', 'running'],
  ['in_progress', 'running'],
  ['completed', 'completed'],
  ['failed', 'failed'],
  ['cancelled', 'cancelled'],
]);

const PLAN_STATUSES = new Map([
  ['pending', 'pending'],
  ['in_progress', 'in_progress'],
  ['inProgress', 'in_progress'],
  ['completed', 'completed'],
  ['cancelled', 'cancelled'],
]);

const LIVE_DISPLAY_KINDS = new Set(['waiting', 'thought', 'reply', 'plan', 'tool_preparation']);
const LIVE_EXECUTION_KINDS = new Set(['command', 'edit', 'read', 'search', 'fetch', 'tool']);

const HUB_SERVER = 'harnesshub';
const HUB_PUBLIC_SEND_TOOLS = /(?:^|[\s:/.]|__)(?:messages_send|interactions_create|attachments_send|web_artifact_publish)(?:$|\b)/i;
const ATTACHMENT_TOOLS = ['attachments_send', 'attachments_cache', 'web_artifact_publish', 'web_artifact_receive',
  'memory_save', 'memory_list', 'memory_search', 'memory_read', 'memory_delete',
  'browser_open', 'browser_open_site', 'browser_observe', 'browser_snapshot', 'browser_click', 'browser_fill',
  'browser_scroll', 'browser_reload', 'browser_close',
  'web_draft_open', 'web_draft_close'];

/** ACP `PromptCapabilities.image` may be an object (`{}`), `true`, `false`, or null/absent. */
export function acceptsImageCapability(value) {
  return value === true || (value !== null && value !== false && typeof value === 'object' && !Array.isArray(value));
}

function promptContent(text, images) {
  const content = [{ type: 'text', text }];
  if (Array.isArray(images)) {
    for (const image of images) {
      if (!Buffer.isBuffer(image?.bytes) || image.bytes.length === 0 || typeof image.mediaType !== 'string') continue;
      content.push({ type: 'image', data: image.bytes.toString('base64'), mimeType: image.mediaType });
    }
  }
  return content;
}

function truncateUtf8(text, limit) {
  const bytes = Buffer.from(text, 'utf8');
  if (bytes.length <= limit) return { text, truncated: false };
  let end = limit;
  while (end > 0 && (bytes[end] & 0xc0) === 0x80) end -= 1;
  return { text: bytes.subarray(0, end).toString('utf8'), truncated: true };
}

/**
 * Per-turn `agent_thought_chunk` collector (Hub `acp-participation` §15.2: <=64 KiB UTF-8,
 * <=100000 chunks, control chars stripped). Lives strictly in memory until submitted.
 */
export class ThoughtBuffer {
  #parts = [];
  #bytes = 0;
  #overflow = false;
  chunkCount = 0;

  append(text) {
    if (typeof text !== 'string' || text.length === 0) return;
    this.chunkCount += 1;
    if (this.#overflow) return;
    this.#parts.push(text);
    this.#bytes += Buffer.byteLength(text, 'utf8');
    if (this.#bytes > THOUGHT_LIMIT_BYTES) this.#overflow = true;
  }

  take(limit = THOUGHT_LIMIT_BYTES) {
    const cleaned = this.#parts.join('').toWellFormed().replace(DISALLOWED_CONTROLS, '');
    const { text, truncated } = truncateUtf8(cleaned, limit);
    this.#parts = [];
    this.#bytes = 0;
    return { text, chunk_count: Math.min(this.chunkCount, THOUGHT_CHUNK_LIMIT), truncated: truncated || this.#overflow };
  }
}

/**
 * Projects one ACP turn's streaming updates onto `live.work.v1` (`common/live-activity.mjs`).
 * Never exposes reply text or raw tool arguments/outputs.
 */
class AcpLiveStream {
  #sequence = 0;
  #activitySeq = 0;
  #phase = null;
  #tools = new Map();
  #closed = false;

  constructor({ executionId, emit, showThoughts = () => false }) {
    this.executionId = executionId;
    this.emit = emit;
    this.showThoughts = showThoughts;
  }

  #send(type, activityId, extra = {}) {
    if (this.#closed) return;
    this.emit({
      version: 1,
      execution_id: this.executionId,
      sequence: ++this.#sequence,
      type,
      ...(activityId ? { activity_id: activityId } : {}),
      ...extra,
    });
  }

  #closePhase(status = 'completed') {
    if (!this.#phase) return;
    const current = this.#phase;
    this.#phase = null;
    if (current.kind === 'thought') {
      const visible = this.showThoughts() === true;
      if (!visible) current.text.clear();
      this.#send('complete', current.id, { status, text: visible ? current.text.value : '' });
      current.text.clear();
    } else {
      this.#send('complete', current.id, { status });
    }
  }

  refreshVisibility() {
    if (this.showThoughts() !== true && this.#phase?.kind === 'thought') {
      this.#phase.text.clear();
    }
  }

  thought(chunk) {
    if (this.#closed || typeof chunk !== 'string' || chunk.length === 0) return;
    if (this.#phase?.kind !== 'thought') {
      this.#closePhase();
      const id = `phase-${++this.#activitySeq}`;
      this.#phase = { id, kind: 'thought', text: new StreamingText() };
      this.#send('start', id, { kind: 'thought', title: msg('模型思考', 'Model thinking'), system_label: 'thought' });
    }
    const visible = this.showThoughts() === true;
    if (visible) this.#phase.text.append(chunk, 0);
    else this.#phase.text.clear();
    this.#send('update', this.#phase.id, { text: visible ? this.#phase.text.value : '' });
  }

  reply() {
    if (this.#closed) return;
    if (this.#phase?.kind !== 'reply') {
      this.#closePhase();
      const id = `phase-${++this.#activitySeq}`;
      this.#phase = { id, kind: 'reply', text: null };
      this.#send('start', id, { kind: 'reply', title: msg('生成回复', 'Generating reply'), system_label: 'reply' });
    }
    this.#send('update', this.#phase.id, { title: msg('生成回复', 'Generating reply'), system_label: 'reply' });
  }

  toolStarted(id, kind) {
    if (this.#closed || !id || this.#tools.has(id)) return;
    this.#closePhase();
    const liveKind = LIVE_EXECUTION_KINDS.has(kind) ? kind : 'tool';
    if (LIVE_DISPLAY_KINDS.has(liveKind)) return;
    this.#tools.set(id, { id, kind: liveKind, closed: false });
    this.#send('start', id, { kind: liveKind, work_item_id: id });
  }

  toolPulse(id) {
    const entry = this.#tools.get(id);
    if (this.#closed || !entry || entry.closed) return;
    this.#send('pulse', id);
  }

  toolCompleted(id, status) {
    const entry = this.#tools.get(id);
    if (this.#closed || !entry || entry.closed) return;
    entry.closed = true;
    const normalized = ['completed', 'failed', 'cancelled'].includes(status) ? status : 'unknown';
    this.#send('complete', id, { status: normalized });
  }

  end(status = 'unknown') {
    if (this.#closed) return;
    const normalized = ['completed', 'failed', 'cancelled', 'unknown'].includes(status) ? status : 'unknown';
    this.#closePhase(normalized === 'cancelled' ? 'cancelled' : normalized === 'completed' ? 'completed' : 'unknown');
    this.#send('end', null, { status: normalized });
    this.#closed = true;
    this.#tools.clear();
  }
}

function optionById(options, id) {
  return Array.isArray(options) ? options.find(option => option?.id === id) ?? null : null;
}

function optionEntries(option) {
  const entries = [];
  for (const entry of option?.options ?? []) {
    if (entry && Array.isArray(entry.options)) entries.push(...entry.options);
    else if (entry && typeof entry.value === 'string') entries.push(entry);
  }
  return entries.filter(entry => typeof entry?.value === 'string');
}

function optionValues(option) {
  return optionEntries(option).map(entry => entry.value);
}

function nonEmptyString(value) {
  return typeof value === 'string' && value.length > 0 ? value : null;
}

function plainObject(value) {
  return value && typeof value === 'object' && !Array.isArray(value) ? value : null;
}

function safeId(value, max = 200) {
  return typeof value === 'string' && value.length > 0 && value.length <= max
    && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value)
    ? value : null;
}

function isInsideDirectory(root, candidate, extraProtectedDirs = []) {
  if (typeof root !== 'string' || !root || typeof candidate !== 'string' || !candidate) return false;
  if (candidate.includes('\0')) return false;
  const resolvedRoot = path.resolve(root);
  const resolvedTarget = path.isAbsolute(candidate)
    ? path.resolve(candidate)
    : path.resolve(resolvedRoot, candidate);
  const rel = path.relative(resolvedRoot, resolvedTarget);
  if (rel !== '' && (rel.startsWith(`..${path.sep}`) || rel === '..' || path.isAbsolute(rel))) return false;
  const segments = rel.split(/[\\/]+/).filter(Boolean);
  if (segments.some(seg => DENY_AUTO_EDIT_SEGMENTS.has(seg.toLowerCase()))) return false;
  for (const dir of extraProtectedDirs) {
    if (typeof dir !== 'string' || !dir) continue;
    const relProtected = path.relative(path.resolve(dir), resolvedTarget);
    if (relProtected === '' || (!relProtected.startsWith(`..${path.sep}`) && relProtected !== '..' && !path.isAbsolute(relProtected))) {
      return false;
    }
  }
  return true;
}

/** agy 1.5.5 labels MCP calls `execute`, with a PascalCase MCP envelope. */
function nativeMcpTool(kind, title, rawInput) {
  if (EDIT_KINDS.has(kind)) return null;
  const serverName = nonEmptyString(rawInput?.ServerName);
  const toolName = nonEmptyString(rawInput?.ToolName);
  if (!serverName || !toolName || title !== `MCP Tool ${toolName}`
    || !/^[a-z0-9_.-]+$/i.test(toolName) || !plainObject(rawInput?.Arguments)) return null;
  // A shell command must never gain channel privileges from its title or extra MCP fields.
  if (['command', 'cmd', 'CommandLine'].some(key => Object.hasOwn(rawInput, key))) return null;
  return { serverName, toolName };
}

/** Eager MCP declarations use their full native name in both the name and title fields. */
function nativeDirectMcpTool(kind, name, title, rawInput, serverName, tools) {
  if (kind !== 'other' || !serverName || typeof name !== 'string' || title !== `Run ${name}`
    || !plainObject(rawInput) || ['command', 'cmd', 'CommandLine'].some(key => Object.hasOwn(rawInput, key))) return null;
  return tools.find(tool => name === `mcp_${serverName}_${tool}`) ?? null;
}

/** Recognizes our configured channel MCP servers, without treating shell titles as identity. */
function isOwnedChannelMcpTool(kind, title, rawInput, meta, localServerName = null) {
  const native = nativeMcpTool(kind, title, rawInput);
  if (native) return native.serverName === HUB_SERVER || native.serverName === localServerName;
  if (kind === 'execute' || EDIT_KINDS.has(kind)) return false;
  const mcpServer = meta?.mcp?.serverName ?? meta?.serverName ?? rawInput?.server_name ?? rawInput?.serverName ?? null;
  // Local attachment privileges require the canonical native envelope above. A flattened
  // generic runner or a guessed name must not acquire them from a display title/argument.
  if (mcpServer !== null) return mcpServer === HUB_SERVER;
  if (typeof title !== 'string' || !title.trim()) return false;
  const normalized = title.trim();
  return /^(?:mcp__)?harnesshub(?:__|\s*[:/.]\s*)[a-z0-9_]+$/i.test(normalized);
}

function classifyResumeFailure(error) {
  if (error?.code === -32002 || error?.code === -32001 || /not found|unknown session|does not exist/i.test(error?.message ?? '')) {
    return 'not_found';
  }
  return acpResumeError(error);
}

export class NativeRuntime extends EventEmitter {
  constructor(options = {}) {
    super();
    const secretList = [...new Set([options.token, options.apiKey, ...(options.secretValues ?? [])].filter(Boolean))];
    this.options = {
      ...options,
      secretValues: secretList,
    };
    this.log = options.log ?? { info() {}, warn() {}, error() {}, debug() {} };
    this.peer = options.peer ?? null;
    this.child = null;
    this.childExited = null;
    this.agentInfo = null;
    this.protocolVersion = null;
    this.capabilities = null;
    this.acceptsImages = false;
    this.sessionPermissionModes = false;
    this.nativeDefaults = null;
    this.catalog = [];
    this.configOptions = [];
    this.modes = null;
    this.threads = new Map();
    this.lifecycleHooks = null;
    this.lifecycleEvents = new Map();
    this.helpers = new Map();
    this.approvals = new Map();
    this.entries = {};
    this.liveActivity = { enabled: false, showThoughts: () => false };
    this.ready = false;
    this.closed = false;
    this.shuttingDown = false;
    this.quotaAbort = new AbortController();
    // Tells `common/connector.mjs` that `execution.nativeStarted` becomes true only when
    // `onInputSubmitted()` fires, enabling accurate queued-vs-responding states and stale-event retries.
    this.inputSubmissionNotifications = true;
    this.promptTiming = true;
    this.redact = secretRedactor(collectSecretValues({
      values: secretList,
      envs: [process.env],
    }));
  }

  _secretValues() {
    return collectSecretValues({
      values: [this.options.token, this.options.apiKey, ...(this.options.secretValues ?? [])],
      envs: [process.env],
    });
  }

  _assertReady() {
    if (!this.ready || this.closed || this.peer?.closed) {
      throw nativeError('PROCESS_EXIT', 'Antigravity runtime is not ready');
    }
  }

  setEntries(entries) {
    this.entries = entries ?? {};
    const enabled = this.entries.receiver_work === true && this.entries.receiver_background_tasks === true;
    for (const thread of this.threads.values()) thread.background?.configure(enabled);
    if (!enabled) {
      this.lifecycleEvents.clear();
      for (const { controller } of this.helpers.values()) controller.abort();
    }
  }

  _recordLifecycle(event) {
    if (!this.ready || this.closed || this.shuttingDown || this.threads.has(event.conversationId)
      || this.entries.receiver_work !== true || this.entries.receiver_background_tasks !== true) return;
    const events = this.lifecycleEvents.get(event.conversationId) ?? [];
    this.lifecycleEvents.delete(event.conversationId);
    this.lifecycleEvents.set(event.conversationId, [...events.slice(1 - MAX_LIFECYCLE_EVENTS), event]);
    if (this.lifecycleEvents.size > MAX_LIFECYCLE_SESSIONS) {
      this.lifecycleEvents.delete(this.lifecycleEvents.keys().next().value);
    }
    for (const thread of this.threads.values()) {
      if (thread.background?.tracksChild(event.conversationId)) void thread.background.refresh();
    }
  }

  configureLiveActivity(options = {}) {
    this.liveActivity = {
      enabled: options.enabled === true,
      showThoughts: typeof options.showThoughts === 'function' ? options.showThoughts : () => false,
    };
    for (const thread of this.threads.values()) {
      thread.active?.live?.refreshVisibility();
    }
  }

  extensionsSupported() { return false; }
  getExtensionCapabilities() { return ANTIGRAVITY_EXTENSION_CAPABILITIES; }

  beginShutdown() {
    this.shuttingDown = true;
    this.quotaAbort.abort();
    for (const thread of this.threads.values()) thread.background?.close();
    for (const { controller } of this.helpers.values()) controller.abort();
  }

  async start() {
    const { home, workspace, token, hubUrl, executable, apiKey, peer: mockPeer, writeMcpConfig = true } = this.options;
    this.closed = false;
    this.shuttingDown = false;
    this.quotaAbort = new AbortController();

    if (!mockPeer) {
      if (!home) throw nativeError('CONFIG_INVALID', 'antigravity.home is required');
      const geminiDir = path.join(home, '.gemini');
      const geminiConfigDir = path.join(geminiDir, 'config');
      await mkdir(home, { recursive: true, mode: 0o700 });
      await mkdir(geminiConfigDir, { recursive: true, mode: 0o700 });
      await mkdir(path.join(home, 'connector-state'), { recursive: true, mode: 0o700 });
      if (workspace) await mkdir(workspace, { recursive: true });

      // Antigravity reads global HTTP MCP servers with auth headers from `<gemini-dir>/config/mcp_config.json`.
      // Write strictly our managed `harnesshub` entry with 0600 permissions so no stale server lingers.
      if (writeMcpConfig !== false && token && hubUrl) {
        const mcpFile = path.join(geminiConfigDir, 'mcp_config.json');
        const mcpConfig = {
          mcpServers: {
            [HUB_SERVER]: {
              disabled: false,
              url: `${hubUrl.replace(/\/+$/, '')}/mcp`,
              headers: {
                Authorization: `Bearer ${token}`,
              },
            },
          },
        };
        await writeFile(mcpFile, JSON.stringify(mcpConfig, null, 2), { mode: 0o600 });
        await chmod(mcpFile, 0o600).catch(() => {});
      }

      const agyBin = executable || 'agy';
      const args = [
        'acp',
        '--stdio',
        '--disable-telemetry',
        '--gemini-dir', geminiDir,
        '--app-data-dir', 'antigravity-cli',
        '--log-file', path.join(home, 'agy.log'),
      ];

      const env = antigravityEnvironment(home);
      for (const scrub of this.options.scrubEnv ?? []) delete env[scrub];
      this.lifecycleHooks = await startLifecycleHooks({
        configDir: geminiConfigDir,
        onEvent: event => this._recordLifecycle(event),
      }).catch(() => {
        this.log.warn('antigravity-lifecycle-hooks-unavailable');
        return null;
      });
      if (apiKey) {
        env.GEMINI_API_KEY = apiKey;
      } else {
        delete env.GEMINI_API_KEY;
        delete env.GOOGLE_API_KEY;
      }

      const command = nativeCommand(agyBin, args);
      const child = spawn(command.file, command.args, {
        env: { ...env, ...this.lifecycleHooks?.env }, stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true,
      });
      this.helperLaunch = { executable: agyBin, env };
      this.child = child;
      child.stderr.resume();
      this.peer = new AcpPeer(child.stdout, child.stdin);

      let resolveExit;
      this.childExited = new Promise(resolve => { resolveExit = resolve; });

      child.on('exit', code => {
        resolveExit();
        const unexpected = !this.closed && !this.shuttingDown;
        this.ready = false;
        this.peer?.close();
        if (unexpected) {
          this._failAllActiveTurns('PROCESS_EXIT');
          this.emit('closed', { code });
        }
      });
      child.on('error', error => {
        resolveExit();
        const unexpected = !this.closed && !this.shuttingDown;
        this.ready = false;
        this.peer?.close();
        if (unexpected) {
          this._failAllActiveTurns('PROCESS_EXIT');
          this.emit('closed', { code: 'PROCESS_EXIT', error });
        }
      });
    }

    try {
      this._wirePeer();

      // 1. Initialize and verify ACP protocol version
      let initResult;
      try {
        initResult = await this.peer.request('initialize', {
          protocolVersion: 1,
          clientInfo: { name: 'harnesshub-antigravity', version: '0.1.0' },
          capabilities: {},
        }, INIT_TIMEOUT);
      } catch (error) {
        throw nativeError(/auth/i.test(error.message) ? 'ANTIGRAVITY_AUTH_REQUIRED' : 'PROCESS_EXIT',
          `Antigravity initialize failed: ${error.message}`);
      }

      if (initResult?.protocolVersion !== 1) {
        throw nativeError('PROTOCOL_MISMATCH',
          `Unsupported ACP protocolVersion: ${String(initResult?.protocolVersion ?? 'missing')}`);
      }

      this.protocolVersion = initResult.protocolVersion;
      this.agentInfo = plainObject(initResult.agentInfo) ? {
        name: nonEmptyString(initResult.agentInfo.name),
        version: nonEmptyString(initResult.agentInfo.version),
      } : null;
      this.capabilities = plainObject(initResult.agentCapabilities) ?? {};
      this.acceptsImages = acceptsImageCapability(this.capabilities?.promptCapabilities?.image);

      // 2. Authenticate when GEMINI_API_KEY is configured; Google OAuth lives in the dedicated home.
      if (apiKey) {
        try {
          await this.peer.request('authenticate', {
            methodId: 'gemini-api-key',
            _meta: { apiKey },
          }, INIT_TIMEOUT);
        } catch (error) {
          throw nativeError('ANTIGRAVITY_AUTH_REQUIRED', `Antigravity API key authentication failed: ${error.message}`);
        }
      }

      // 3. Probe one session to collect the real model list, native defaults and mode options.
      // Closed immediately; no prompt is sent.
      try {
        const probeCwd = workspace || home || '/tmp';
        const probeRes = await this.peer.request('session/new', { cwd: probeCwd }, INIT_TIMEOUT);
        this.catalog = Array.isArray(probeRes?.models?.availableModels) ? probeRes.models.availableModels : [];
        this.configOptions = Array.isArray(probeRes?.configOptions) ? probeRes.configOptions : [];
        this.modes = probeRes?.modes ?? null;
        this._refreshProbeCapabilities(this.configOptions);
        if (probeRes?.sessionId) {
          await this.peer.request('session/close', { sessionId: probeRes.sessionId }, CLOSE_TIMEOUT).catch(() => {});
        }
      } catch (error) {
        if (error.code === -32000 || /authentication required|unauthorized|unauthenticated/i.test(error.message ?? '')) {
          throw nativeError('ANTIGRAVITY_AUTH_REQUIRED', 'Antigravity authentication required');
        }
        if (error.code === -32601) {
          throw nativeError('ANTIGRAVITY_UNSUPPORTED', 'Antigravity does not support ACP sessions');
        }
        if (['TIMEOUT', 'PROCESS_EXIT', 'PEER_CLOSED', 'PROTOCOL_MISMATCH'].includes(error.code)) {
          throw nativeError(error.code === 'PROTOCOL_MISMATCH' ? 'PROTOCOL_MISMATCH' : 'PROCESS_EXIT',
            `Antigravity did not start a session: ${error.message}`);
        }
        // Honest empty catalog on non-fatal probe failure; real sessions populate options on open().
        this.catalog = [];
        this.configOptions = [];
        this.sessionPermissionModes = false;
      }

      this.ready = true;
      if (this.helperLaunch && this.agentInfo?.version === HELPER_NATIVE_VERSION) {
        try {
          this.helperBridge = await startHelperBridge(id => this.threads.get(id),
            (thread, input, profile) => this._startExactHelper(thread, input, profile), { home, apiKey });
        } catch {
          this.log.warn('antigravity-exact-helper-unavailable');
        }
      }
      return {
        name: 'Antigravity',
        version: this.agentInfo?.version ?? null,
      };
    } catch (error) {
      await this.stop().catch(() => {});
      throw error;
    }
  }

  _refreshProbeCapabilities(configOptions) {
    const modelOption = optionById(configOptions, 'model');
    const effortOption = optionById(configOptions, 'thought_level');
    const modeOption = optionById(configOptions, 'mode');
    if (modelOption?.currentValue && !this.nativeDefaults) {
      this.nativeDefaults = {
        model: modelOption.currentValue,
        reasoningEffort: effortOption?.currentValue ?? null,
      };
    }
    const availableModes = optionValues(modeOption);
    this.sessionPermissionModes = availableModes.includes('default') && availableModes.includes('accept-edits');
  }

  _failAllActiveTurns(code = 'PROCESS_EXIT') {
    for (const thread of this.threads.values()) {
      thread.background?.close();
      this._cancelApprovals(thread.id, 'process_exited');
      if (thread.active) {
        thread.active.steerReceipt?.resolve(false);
        thread.active.live?.end('unknown');
        thread.active = null;
      }
    }
    if (code === 'PROTOCOL_MISMATCH') {
      this.peer?.failPending?.('PROTOCOL_MISMATCH');
    }
  }

  _wirePeer() {
    this.peer.on('noise', ({ reason }) => {
      this.log.warn?.('acp-protocol-noise', { reason });
      this.emit('protocol-noise', {});
    });

    this.peer.on('closed', ({ code } = {}) => {
      if (this.closed || this.shuttingDown) return;
      const wasReady = this.ready;
      this.ready = false;
      for (const { controller } of this.helpers.values()) controller.abort();
      this._failAllActiveTurns(code ?? 'PEER_CLOSED');
      if (wasReady && !this.child) {
        this.emit('closed', { code: code ?? 'PEER_CLOSED' });
      }
    });

    this.peer.on('notification', frame => {
      if (frame.method !== 'session/update') return;
      const { sessionId, update } = frame.params ?? {};
      const thread = this.threads.get(sessionId);
      if (!thread || !plainObject(update)) return;
      this._onSessionUpdate(thread, update);
    });

    this.peer.on('request', (frame, respond, requestMeta) => {
      if (frame.method === 'session/request_permission') {
        this._handlePermissionRequest(frame.params ?? {}, respond, requestMeta);
      } else {
        this.emit('unsupported-request', { method: String(frame.method ?? 'unknown') });
        respond(undefined, { code: -32601, message: 'Method not found' });
      }
    });
  }

  _onSessionUpdate(thread, update) {
    const sessionId = thread.id;
    const turn = thread.active;
    const kind = update.sessionUpdate;

    if (kind === 'config_option_update' && Array.isArray(update.configOptions)) {
      thread.configOptions = update.configOptions;
      this._refreshProbeCapabilities(update.configOptions);
      const model = optionById(update.configOptions, 'model')?.currentValue ?? thread.settings.model ?? null;
      const reasoningEffort = optionById(update.configOptions, 'thought_level')?.currentValue ?? thread.settings.reasoningEffort ?? null;
      const mode = optionById(update.configOptions, 'mode')?.currentValue ?? thread.mode;
      thread.settings = { model, reasoningEffort };
      thread.mode = mode;
      if (thread.confirmedPermissionMode && mode && mode !== PERMISSION_MODES[thread.confirmedPermissionMode]) {
        thread.confirmedPermissionMode = null;
      }
      this.emit('metadata', { threadId: sessionId, model, modelProvider: null, reasoningEffort });
      return;
    }

    if (kind === 'current_mode_update' && typeof update.currentModeId === 'string') {
      thread.mode = update.currentModeId;
      if (thread.confirmedPermissionMode && update.currentModeId !== PERMISSION_MODES[thread.confirmedPermissionMode]) {
        thread.confirmedPermissionMode = null;
      }
      return;
    }

    if (kind === 'usage_update') {
      this._recordUsageUpdate(thread, turn, update);
      return;
    }

    // AcpPeer ends its prompt synchronously on the response; thread.active is
    // cleared only in the await continuation. Reject work arriving later in the
    // same stdout chunk, while still accepting metadata/usage above this gate.
    const nativePromptActive = typeof this.peer.activePrompt !== 'function'
      || this.peer.activePrompt(sessionId)?.active === true;
    if (!turn || !turn.active || thread.closing || !nativePromptActive) return;

    if (kind === 'user_message_chunk') {
      const receipt = turn.steerReceipt;
      if (receipt && update.content?.type === 'text' && update.content.text === receipt.text) {
        receipt.accepted = true;
        receipt.resolve(true);
      }
      return;
    }

    if (kind === 'agent_thought_chunk') {
      if (update.content?.type === 'text' && typeof update.content.text === 'string' && update.content.text.length > 0) {
        if (turn.timing) turn.timing.progress(acpPromptProgressKind(update));
        if (turn.thoughts) turn.thoughts.append(update.content.text);
        turn.live?.thought(update.content.text);
      }
      return;
    }

    if (kind === 'agent_message_chunk') {
      if (update.content?.type === 'text' && typeof update.content.text === 'string') {
        // A warning may arrive after progress text or tools. Start a fresh bounded
        // candidate at each warning block rather than retaining the turn's first text.
        const text = update.content.text;
        const candidate = /^\s*⚠/u.test(text) ? text : (turn.authWarningText ?? '') + text;
        turn.authWarningText = /^\s*(?:⚠|$)/u.test(candidate) ? candidate.slice(0, AUTH_WARNING_LIMIT) : '';
        if (isNativeAuthWarning(turn.authWarningText)) turn.authRequired = true;
        if (turn.authRequired) return;
        if (update.content.text.length > 0) {
          if (turn.timing) turn.timing.progress(acpPromptProgressKind(update));
          turn.live?.reply();
        }
        if (update.content.text.trim().length > 0) thread.output.textAfterTool = true;
      }
      return;
    }

    if (kind === 'plan' && Array.isArray(update.entries)) {
      const plan = update.entries
        .map(entry => ({
          text: typeof entry?.content === 'string' ? this.redact(entry.content) : '',
          status: PLAN_STATUSES.get(entry?.status) ?? 'pending',
        }))
        .filter(entry => entry.text.trim().length > 0);
      if (plan.length > 0 && turn.timing) turn.timing.progress(acpPromptProgressKind(update));
      this.emit('work', {
        threadId: sessionId,
        turnId: turn.id,
        type: 'plan',
        at: Date.now(),
        plan,
      });
      return;
    }

    if (kind === 'tool_call' || kind === 'tool_call_update') {
      this._onToolUpdate(thread, turn, update);
    }
  }

  _watchGenerations(thread, turn, index) {
    if (index === null) return;
    let output = 0, reading = false;
    let sessionTotal = turn.usageBase;
    const timer = setInterval(async () => {
      if (reading || !turn.active || thread.active !== turn || thread.closing) return;
      reading = true;
      const progress = await readGenerationProgress(this.options.home, thread.id, index);
      reading = false;
      if (!progress || !turn.active || thread.active !== turn || thread.closing || this.closed) return;
      index = progress.index;
      output = output === null || progress.output === null ? null : output + progress.output;
      sessionTotal = addGenerationTotals(sessionTotal, progress.total);
      // Native request counts are progress only. ACP owns final usage and session accounting.
      const liveOutput = turn.usageSnapshot?.outputTokens == null && output !== null && this.entries.receiver_output_throughput === true
        && this.entries.receiver_output_throughput_checkpoints === true
        ? { value: output, quality: 'reported', source: 'antigravity.gen_metadata.output_tokens' } : undefined;
      this.emit('usage', { threadId: thread.id, turnId: turn.id, receivedTick: performance.now(),
        runtimeRefresh: true, generationProgress: { liveOutput,
          sessionTotal: this.entries.receiver_session_usage === true ? sessionTotal : null,
          breakdown: this.entries.receiver_runtime_v2 === true ? progress.breakdown : null } });
    }, 1000);
    timer.unref();
    return timer;
  }

  _recordUsageUpdate(thread, turn, update, contextBreakdown = null) {
    const used = tokenCount(update.used);
    const size = tokenCount(update.size);
    if (used !== null) thread.contextUsedTokens = used;
    if (size !== null && size > 0) thread.contextWindowTokens = size;
    const rawUsage = plainObject(update.usage);
    if (rawUsage && turn) {
      // Progress and final usage are snapshots of one turn, not separate token contributions.
      // A restored session has unobserved history; do not label this process's subtotal as its total.
      turn.usageBase ??= thread.tokenTotals ? { ...thread.tokenTotals } : usageCounters(thread.resumed ? null : 0);
      turn.usageSeen = true;
      const values = normalizeUsage(rawUsage);
      turn.usageSnapshot = values;
      thread.tokenTotals = Object.fromEntries(Object.keys(USAGE_COUNTERS)
        .map(key => [key, addTokens(turn.usageBase[key], values[key])]));
    }
    if (used === null && !(size > 0) && !rawUsage && !contextBreakdown) return;
    const turnId = turn?.id ?? thread.lastTurnId ?? 'session-usage';
    this.emit('usage', {
      threadId: thread.id,
      turnId,
      receivedTick: performance.now(),
      runtimeRefresh: true,
      ...(turn?.usageSnapshot ? { turnUsage: { ...turn.usageSnapshot } } : {}),
      ...(contextBreakdown ? { contextBreakdown } : {}),
      tokenUsage: {
        ...(thread.tokenTotals ? { total: { ...thread.tokenTotals } } : {}),
        last: { totalTokens: thread.contextUsedTokens ?? null },
        modelContextWindow: thread.contextWindowTokens ?? null,
      },
    });
  }

  _onToolUpdate(thread, turn, update) {
    const id = safeId(update.toolCallId, 200);
    if (!id) return;

    let call = turn.calls.get(id);
    const isNew = !call;
    if (!call) {
      if (turn.calls.size >= MAX_CALLS_PER_TURN) {
        this.emit('metric-gap', { threadId: thread.id, turnId: turn.id });
        return;
      }
      call = {
        id,
        kind: null,
        title: null,
        nativeName: null,
        rawInput: null,
        locations: [],
        diffs: [],
        meta: null,
        startedAt: Date.now(),
        startedTick: performance.now(),
        metricStarted: false,
        metricCompleted: false,
        workCompleted: false,
        countedAsSend: false,
        countedAfterSend: false,
        terminal: false,
      };
      turn.calls.set(id, call);
    }
    if (update.sessionUpdate === 'tool_call' && turn.timing) turn.timing.progress(acpPromptProgressKind(update));

    if (update.sessionUpdate === 'tool_call') {
      thread.output.textAfterTool = false;
    }

    if ('kind' in update && typeof update.kind === 'string') call.kind = update.kind;
    if ('name' in update && typeof update.name === 'string') call.nativeName = update.name;
    if ('title' in update && typeof update.title === 'string') call.title = update.title;
    if ('rawInput' in update && plainObject(update.rawInput)) call.rawInput = update.rawInput;
    if ('_meta' in update && plainObject(update._meta)) call.meta = update._meta;
    if (Array.isArray(update.locations)) {
      const locs = update.locations.map(loc => nonEmptyString(loc?.path)).filter(Boolean);
      if (locs.length) call.locations = locs;
    }
    if (Array.isArray(update.content)) {
      const diffs = update.content
        .filter(item => item?.type === 'diff' && nonEmptyString(item.path))
        .map(item => ({
          path: item.path,
          oldText: typeof item.oldText === 'string' ? item.oldText : null,
          newText: typeof item.newText === 'string' ? item.newText : null,
        }));
      if (diffs.length) call.diffs = diffs;
    }

    const status = ACP_TOOL_STATUSES.get(update.status) ?? (isNew ? 'running' : 'running');
    call.status = status;
    const isTerminal = ['completed', 'failed', 'cancelled'].includes(status);
    if (isTerminal) call.terminal = true;
    thread.background?.observe(turn, call);

    const attachmentTool = nativeDirectMcpTool(call.kind, call.nativeName, call.title, call.rawInput,
      thread.attachmentServerName, ATTACHMENT_TOOLS);
    const isChannelTool = isOwnedChannelMcpTool(call.kind, call.title, call.rawInput, call.meta, thread.attachmentServerName);
    const isSendTool = ['attachments_send', 'web_artifact_publish'].includes(attachmentTool) || (isChannelTool && HUB_PUBLIC_SEND_TOOLS.test(call.title ?? ''));
    if (isNew && !isSendTool && thread.output.sends > 0 && !call.countedAfterSend) {
      call.countedAfterSend = true;
      thread.output.toolsAfterSend += 1;
    }
    if (isSendTool && status === 'completed' && !call.countedAsSend) {
      call.countedAsSend = true;
      thread.output.sends += 1;
      thread.output.toolsAfterSend = 0;
    } else if (isSendTool && update.sessionUpdate === 'tool_call' && update.status === undefined && !call.countedAsSend) {
      // Optimistically note send start when no explicit status is sent yet; rolled back if it later fails.
      call.optimisticSend = true;
      call.countedAsSend = true;
      thread.output.sends += 1;
      thread.output.toolsAfterSend = 0;
    } else if (isSendTool && ['failed', 'cancelled'].includes(status) && call.optimisticSend) {
      call.optimisticSend = false;
      call.countedAsSend = false;
      thread.output.sends = Math.max(0, thread.output.sends - 1);
    }

    const projected = this._projectWorkItem(call, status);
    const now = Date.now();
    const tick = performance.now();

    if (!call.metricStarted) {
      call.metricStarted = true;
      const metricKind = isChannelTool || attachmentTool
        ? 'hub'
        : nativeMcpTool(call.kind, call.title, call.rawInput) ? 'other' : (ACP_METRIC_KINDS.get(call.kind) ?? 'other');
      call.metricKind = metricKind;
      this.emit('work', {
        threadId: thread.id,
        turnId: turn.id,
        type: 'item',
        phase: 'started',
        at: call.startedAt,
        item: { ...projected, status: 'running', changes: [] },
      });
      turn.live?.toolStarted(id, projected.kind);
      this.emit('metric-item', {
        threadId: thread.id,
        turnId: turn.id,
        itemId: id,
        phase: 'started',
        kind: metricKind,
        status: 'running',
        receivedAt: new Date(call.startedAt).toISOString(),
        receivedTick: call.startedTick,
      });
    } else if (!isTerminal && !call.workCompleted) {
      this.emit('work', {
        threadId: thread.id,
        turnId: turn.id,
        type: 'item',
        phase: 'updated',
        at: now,
        item: { ...projected, status: 'running', changes: [] },
      });
      turn.live?.toolPulse(id);
    }

    if (isTerminal && !call.workCompleted) {
      // Only the terminal frame's native saved-state diff is evidence of a task
      // update. Cached request/preparation diffs must never advance the plan.
      const plan = thread.plan.apply(call, status, update);
      if (plan !== null) {
        this.emit('work', { threadId: thread.id, turnId: turn.id, type: 'plan', at: now, plan });
      }
      call.workCompleted = true;
      const durationMs = Math.max(0, Math.round(tick - call.startedTick));
      this.emit('work', {
        threadId: thread.id,
        turnId: turn.id,
        type: 'item',
        phase: 'completed',
        at: now,
        item: { ...projected, status, durationMs },
      });
      turn.live?.toolCompleted(id, status);
      if (!call.metricCompleted) {
        call.metricCompleted = true;
        this.emit('metric-item', {
          threadId: thread.id,
          turnId: turn.id,
          itemId: id,
          phase: 'completed',
          kind: call.metricKind ?? 'other',
          status,
          durationMs,
          receivedAt: new Date(now).toISOString(),
          receivedTick: tick,
        });
      }
    }
  }

  _projectWorkItem(call, status) {
    const kind = nativeMcpTool(call.kind, call.title, call.rawInput) ? 'tool' : (ACP_WORK_KINDS.get(call.kind) ?? 'tool');
    const raw = call.rawInput ?? {};
    const title = call.title ? this.redact(call.title) : null;
    const rawCmd = nonEmptyString(raw.command) ?? nonEmptyString(raw.cmd) ?? nonEmptyString(raw.CommandLine);
    const command = kind === 'command' && rawCmd ? this.redact(rawCmd) : undefined;
    const inputPaths = ['path', 'file_path', 'filePath', 'target_file', 'TargetFile']
      .map(key => nonEmptyString(raw[key]))
      .filter(Boolean);
    const paths = [...new Set([
      ...call.locations,
      ...call.diffs.map(diff => diff.path),
      ...inputPaths,
    ])].map(item => this.redact(item));

    let changes = [];
    if (status === 'completed') {
      if (call.diffs.length > 0) {
        changes = call.diffs.map(diff => {
          const safePath = this.redact(diff.path);
          if (call.kind === 'delete') {
            return {
              path: safePath,
              change: 'deleted',
              lines: { added: 0, removed: countTextLines(diff.oldText ?? '') },
            };
          }
          return {
            path: safePath,
            change: diff.oldText === null ? 'added' : 'modified',
            lines: countLineDiff(diff.oldText, diff.newText ?? ''),
          };
        });
      } else if (call.kind === 'delete' && paths.length > 0) {
        changes = paths.map(filePath => ({ path: filePath, change: 'deleted', lines: null }));
      } else if (EDIT_KINDS.has(call.kind) && paths.length > 0) {
        changes = paths.map(filePath => ({ path: filePath, change: 'modified', lines: null }));
      }
    }

    return {
      id: call.id,
      kind,
      title,
      ...(command !== undefined ? { command } : {}),
      status,
      paths,
      changes,
    };
  }

  _extractTargetPaths(toolCall, cachedCall) {
    const raw = plainObject(toolCall?.rawInput) ?? cachedCall?.rawInput ?? {};
    const locations = Array.isArray(toolCall?.locations)
      ? toolCall.locations.map(loc => nonEmptyString(loc?.path)).filter(Boolean)
      : (cachedCall?.locations ?? []);
    const contentDiffs = Array.isArray(toolCall?.content)
      ? toolCall.content.filter(item => item?.type === 'diff' && nonEmptyString(item.path)).map(item => item.path)
      : (cachedCall?.diffs?.map(diff => diff.path) ?? []);
    const inputPaths = ['path', 'file_path', 'filePath', 'target_file', 'TargetFile']
      .map(key => nonEmptyString(raw[key]))
      .filter(Boolean);
    return [...new Set([...locations, ...contentDiffs, ...inputPaths])];
  }

  _buildApprovalReview({ id, effectiveKind, title, raw, diffs, targetPaths, cwd }) {
    const secrets = this._secretValues();
    const redactExact = value => {
      let safe = value;
      for (const secret of secrets) {
        if (typeof secret === 'string' && secret.length > 0) safe = safe.replaceAll(secret, '[redacted]');
      }
      return safe;
    };
    const scope = typeof cwd === 'string' && cwd ? redactExact(cwd) : null;
    if (scope && scope.length > 2000) return { tooLong: 'scope' };

    if (effectiveKind === 'execute') {
      const rawCommand = nonEmptyString(raw.command) ?? nonEmptyString(raw.cmd) ?? nonEmptyString(raw.CommandLine);
      if (!rawCommand || !rawCommand.trim()) return { unavailable: 'missing_command' };
      const command = redactExact(rawCommand);
      if (INLINE_APPROVAL_CREDENTIAL.test(command)) return { unavailable: 'inline_credentials' };
      const long = command.length > 2000;
      const split = command.length > 4000;
      const boundary = /[\uD800-\uDBFF]/.test(command.charAt(1899)) ? 1899 : 1900;
      const remainder = split ? command.slice(boundary) : command;
      if (remainder.length > 4000) return { tooLong: 'command' };
      const cleanTitle = title ? redactExact(title).trim() : '';
      const safeDesc = cleanTitle && cleanTitle !== command.trim()
        && !INLINE_APPROVAL_CREDENTIAL.test(cleanTitle)
        && !/[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]/.test(cleanTitle)
        ? (cleanTitle.length > 800 ? `${cleanTitle.slice(0, 799).toWellFormed()}…` : cleanTitle)
        : null;
      return {
        kind: 'command',
        forcePrompt: false,
        summary: long ? `${command.slice(0, boundary)}\n…${msg(`（${split ? '剩余命令' : '完整命令'}见参数摘要）`, ` (${split ? 'remainder' : 'full command'} in parameters summary)`)}` : command,
        description: safeDesc,
        scope,
        parametersSummary: long ? remainder : null,
        fingerprint: createHash('sha256')
          .update(JSON.stringify({ id, kind: 'command', command: rawCommand, cwd }))
          .digest('hex'),
      };
    }

    if (EDIT_KINDS.has(effectiveKind)) {
      if (targetPaths.length === 0) return { unavailable: 'file_change' };
      const primary = targetPaths[0];
      if (/[\u0000-\u001f\u007f]/.test(primary)) return { unavailable: 'file_change' };
      const protectedDirs = [this.options.stateDir, this.options.home].filter(Boolean);
      const allInside = Boolean(cwd) && targetPaths.every(target => isInsideDirectory(cwd, target, protectedDirs));
      const shown = allInside ? (path.relative(cwd, path.resolve(cwd, primary)) || primary) : primary;
      const splitLines = text => (text === '' || text == null ? [] : text.replace(/\r?\n$/, '').split(/\r?\n/));

      let diffPreview = null;
      if (diffs.length > 0) {
        const parts = [];
        for (const diff of diffs) {
          const removed = splitLines(diff.oldText);
          const added = splitLines(diff.newText);
          parts.push(...removed.map(line => `-${line}`), ...added.map(line => `+${line}`));
        }
        diffPreview = parts.join('\n');
      } else if (typeof raw.old_string === 'string' && typeof raw.new_string === 'string') {
        const removed = splitLines(raw.old_string);
        const added = splitLines(raw.new_string);
        diffPreview = [...removed.map(line => `-${line}`), ...added.map(line => `+${line}`)].join('\n');
      } else if (typeof raw.content === 'string') {
        diffPreview = splitLines(raw.content).map(line => `+${line}`).join('\n');
      }

      // Outside the workspace directory we require a concrete diff preview; never offer a blind edit outside cwd.
      if (!allInside && diffPreview === null) return { unavailable: 'file_change' };
      if (diffPreview !== null && diffPreview.length > MAX_DIFF_CHARS) return { unavailable: 'diff_too_long' };

      const verb = effectiveKind === 'delete'
        ? msg('删除文件', 'Delete')
        : effectiveKind === 'move'
          ? msg('移动文件', 'Move')
          : msg('修改文件', 'Edit');
      const summary = msg(
        `${verb}：${shown}${targetPaths.length > 1 ? ` 等 ${targetPaths.length} 个文件` : ''}`,
        `${verb}: ${shown}${targetPaths.length > 1 ? ` (+${targetPaths.length - 1} more files)` : ''}`,
      );
      if ([summary, primary, diffPreview ?? ''].some(part => redactExact(part) !== part || INLINE_APPROVAL_CREDENTIAL.test(part))) {
        return { unavailable: 'inline_credentials' };
      }
      const fileScope = allInside ? path.resolve(cwd, primary) : msg(`${primary}（工作目录外）`, `${primary} (outside workspace)`);
      if (fileScope.length > 2000 || summary.length > 2000) return { tooLong: 'scope' };
      return {
        kind: 'file_change',
        forcePrompt: !allInside,
        summary,
        description: diffPreview
          ? msg('Antigravity 请求修改文件，展开参数摘要查看改动内容。', 'Antigravity requests editing files; expand parameters summary to inspect changes.')
          : msg('Antigravity 请求修改工作目录内的文件。', 'Antigravity requests editing files in the workspace.'),
        scope: fileScope,
        parametersSummary: diffPreview || null,
        fingerprint: createHash('sha256')
          .update(JSON.stringify({ id, kind: 'file_change', effectiveKind, targetPaths, diffs, raw }))
          .digest('hex'),
      };
    }

    // Non-command, non-edit tool (e.g., fetch / external MCP tool): never aggregate into an operation grant.
    const cleanName = title ? redactExact(title).trim() : '';
    if (!cleanName || INLINE_APPROVAL_CREDENTIAL.test(cleanName)) return { unavailable: 'unsupported_tool' };
    const serializedArgs = Object.keys(raw).length > 0 ? JSON.stringify(raw, null, 2) : null;
    if (serializedArgs && (redactExact(serializedArgs) !== serializedArgs || INLINE_APPROVAL_CREDENTIAL.test(serializedArgs))) {
      return { unavailable: 'inline_credentials' };
    }
    if (serializedArgs && serializedArgs.length > MAX_DIFF_CHARS) return { tooLong: 'command' };
    const summary = msg(`调用工具：${cleanName}`, `Call tool: ${cleanName}`);
    if (summary.length > 2000) return { tooLong: 'command' };
    return {
      kind: 'command',
      forcePrompt: true,
      summary,
      description: msg('Antigravity 请求执行一次外部工具调用；仅批准当前这一次请求。', 'Antigravity requests running an external tool call; approves only this single request.'),
      scope,
      parametersSummary: serializedArgs,
      fingerprint: createHash('sha256')
        .update(JSON.stringify({ id, kind: 'tool', effectiveKind, title: cleanName, raw }))
        .digest('hex'),
    };
  }

  _handlePermissionRequest(params, respond, requestMeta) {
    const { sessionId, toolCall } = params ?? {};
    const options = Array.isArray(params?.options) ? params.options : [];
    // Strict one-time mapping (`接收端实现约定.md` §10.1–10.2): never fall back to allow_always / reject_always.
    const allow = options.find(option => option?.kind === 'allow_once') ?? null;
    const reject = options.find(option => option?.kind === 'reject_once') ?? null;

    let responded = false;
    const sendOnce = payload => {
      if (responded) return false;
      // Expiry forbids selecting an option, but it must not suppress a cancellation
      // response to a newly arrived late request. AcpPeer enforces response-once.
      if (payload?.outcome?.outcome === 'selected' && requestMeta?.isPending && !requestMeta.isPending()) return false;
      responded = true;
      return respond(payload) !== false;
    };
    const cancel = () => sendOnce({ outcome: { outcome: 'cancelled' } });

    const thread = this.threads.get(sessionId);
    const turn = thread?.active ?? null;
    if (!thread || !turn || thread.closing || thread.permissionChanging
      || (requestMeta?.isPending && !requestMeta.isPending())) {
      cancel();
      return;
    }

    const rawToolId = nonEmptyString(toolCall?.toolCallId);
    const cachedCall = rawToolId ? turn.calls?.get(rawToolId) ?? null : null;
    if (cachedCall?.terminal) {
      cancel();
      return;
    }
    const id = rawToolId || randomUUID();
    if (this.approvals.has(id)) {
      cancel();
      return;
    }

    const reportedKind = nonEmptyString(toolCall?.kind) ?? cachedCall?.kind ?? 'other';
    const rawTitle = nonEmptyString(toolCall?.title) ?? cachedCall?.title ?? '';
    const nativeName = nonEmptyString(toolCall?.name) ?? cachedCall?.nativeName ?? null;
    const raw = plainObject(toolCall?.rawInput) ?? cachedCall?.rawInput ?? {};
    const meta = plainObject(toolCall?._meta) ?? cachedCall?.meta ?? null;
    const effectiveKind = nativeMcpTool(reportedKind, rawTitle, raw) ? 'other' : reportedKind;
    const diffs = Array.isArray(toolCall?.content)
      ? toolCall.content
          .filter(item => item?.type === 'diff' && nonEmptyString(item.path))
          .map(item => ({
            path: item.path,
            oldText: typeof item.oldText === 'string' ? item.oldText : null,
            newText: typeof item.newText === 'string' ? item.newText : null,
          }))
      : (cachedCall?.diffs ?? []);
    const targetPaths = this._extractTargetPaths(toolCall, cachedCall);
    const protectedDirs = [this.options.stateDir, this.options.home].filter(Boolean);

    const activePermissionMode = thread.confirmedPermissionMode;
    const isChannelTool = isOwnedChannelMcpTool(effectiveKind, rawTitle, raw, meta, thread.attachmentServerName)
      || nativeDirectMcpTool(reportedKind, nativeName, rawTitle, raw, thread.attachmentServerName, ATTACHMENT_TOOLS);
    const mcp = nativeMcpTool(effectiveKind, rawTitle, raw);
    const helperBinding = thread.helperBinding;
    const isHelperTool = helperBinding && (
      (mcp?.toolName === HELPER_TOOL && mcp.serverName === helperBinding.server.name && helperToolArguments(raw.Arguments))
      || (nativeDirectMcpTool(reportedKind, nativeName, rawTitle, raw, helperBinding.server.name, [HELPER_TOOL])
        && helperToolArguments(raw))
    );
    const isSafeWorkspaceEdit = activePermissionMode === 'workspace_write'
      && EDIT_KINDS.has(effectiveKind)
      && targetPaths.length > 0
      && Boolean(thread.cwd)
      && targetPaths.every(target => isInsideDirectory(thread.cwd, target, protectedDirs));

    if (isChannelTool || isHelperTool || activePermissionMode === 'full_access' || isSafeWorkspaceEdit) {
      if (allow && typeof allow.optionId === 'string') {
        sendOnce({ outcome: { outcome: 'selected', optionId: allow.optionId } });
      } else {
        cancel();
      }
      return;
    }

    if (!allow || typeof allow.optionId !== 'string') {
      this.emit('unsupported-request', { method: 'session/request_permission' });
      cancel();
      return;
    }

    const turnId = turn.id;
    const permissionEpoch = thread.permissionEpoch ?? 0;
    const isCurrent = () => this.threads.get(sessionId) === thread
      && !thread.closing
      && !thread.permissionChanging
      && (thread.permissionEpoch ?? 0) === permissionEpoch
      && thread.active === turn
      && turn.id === turnId
      && (!requestMeta?.isPending || requestMeta.isPending());

    const built = this._buildApprovalReview({
      id,
      effectiveKind,
      title: rawTitle,
      raw,
      diffs,
      targetPaths,
      cwd: thread.cwd || this.options.workspace || null,
    });

    const reviewUnavailable = built.unavailable ?? null;
    const review = built.unavailable
      ? null
      : built.tooLong
        ? { tooLong: built.tooLong }
        : {
            summary: built.summary,
            description: built.description,
            scope: built.scope,
            parametersSummary: built.parametersSummary,
            fingerprint: built.fingerprint,
          };

    const approval = {
      id,
      threadId: sessionId,
      turnId,
      kind: built.kind ?? (EDIT_KINDS.has(effectiveKind) ? 'file_change' : 'command'),
      forcePrompt: built.forcePrompt === true,
      decisions: reject ? ['accept', 'decline', 'cancel'] : ['accept', 'cancel'],
      isCurrent,
      review,
      reviewUnavailable,
      respond: decision => {
        if (this.approvals.get(id) !== approval) return false;
        this.approvals.delete(id);
        if (decision === 'accept' || decision === 'acceptForSession') {
          if (!isCurrent() || !review || review.tooLong || reviewUnavailable) {
            cancel();
            return false;
          }
          return sendOnce({ outcome: { outcome: 'selected', optionId: allow.optionId } });
        }
        if (decision === 'decline') {
          if (reject && typeof reject.optionId === 'string') {
            return sendOnce({ outcome: { outcome: 'selected', optionId: reject.optionId } });
          }
          return cancel();
        }
        return cancel();
      },
    };

    this.approvals.set(id, approval);
    if (!this.emit('approval', approval)) approval.respond('cancel');
  }

  _cancelApprovals(threadId, reason = 'approval_cancelled') {
    for (const approval of [...this.approvals.values()]) {
      if (approval.threadId === threadId) approval.respond('cancel', { reason });
    }
  }

  modelCatalog() {
    const modelOption = optionById(this.configOptions, 'model');
    const effortOption = optionById(this.configOptions, 'thought_level');
    const effortsByModel = new Map();
    for (const item of this.catalog) {
      const id = typeof item?.modelId === 'string' ? item.modelId : null;
      const match = id ? /^(.*)-(xhigh|high|medium|low)$/.exec(id) : null;
      if (!match) continue;
      const current = effortsByModel.get(match[1]) ?? new Set();
      current.add(match[2]);
      effortsByModel.set(match[1], current);
    }
    const orderedEfforts = set => ['low', 'medium', 'high', 'xhigh'].filter(value => set?.has(value));

    if (modelOption) {
      const entries = optionEntries(modelOption);
      if (entries.length) {
        return entries.map(entry => ({
          model_id: entry.value,
          display_name: entry.name ?? entry.value,
          provider: null,
          reasoning_efforts: orderedEfforts(effortsByModel.get(entry.value))
            .concat(effortsByModel.has(entry.value) ? [] : optionValues(effortOption)),
          current: entry.value === modelOption.currentValue,
        }));
      }
    }

    const models = new Map();
    for (const item of this.catalog) {
      const id = typeof item?.modelId === 'string' ? item.modelId : null;
      if (!id) continue;
      const base = id.replace(/-(xhigh|high|medium|low)$/, '');
      if (!models.has(base)) {
        models.set(base, {
          model_id: base,
          display_name: item.name || base,
          provider: null,
          reasoning_efforts: orderedEfforts(effortsByModel.get(base)),
          current: false,
        });
      }
    }
    const current = modelOption?.currentValue ?? null;
    for (const model of models.values()) model.current = current !== null && model.model_id === current;
    return [...models.values()];
  }

  readNativeModelDefault() {
    const model = this.options.model ?? this.nativeDefaults?.model ?? null;
    return model ? { model, reasoningEffort: this.options.reasoningEffort ??
      (model === this.nativeDefaults?.model ? this.nativeDefaults?.reasoningEffort : null) ?? null } : null;
  }

  async _applyOption(sessionId, configOptions, configId, value) {
    const option = optionById(configOptions, configId);
    if (!option) throw nativeError('ANTIGRAVITY_UNSUPPORTED', `Antigravity does not expose ${configId}`);
    const values = optionValues(option);
    if (values.length && !values.includes(value)) {
      throw nativeError('ANTIGRAVITY_UNSUPPORTED', `Antigravity does not offer ${configId}=${value}`);
    }
    let result;
    try {
      result = await this.peer.request('session/set_config_option', { sessionId, configId, value }, SETTINGS_TIMEOUT);
    } catch (error) {
      const code = error?.code === -32601 || error?.code === -32602 ? 'ANTIGRAVITY_UNSUPPORTED' : 'ANTIGRAVITY_REQUEST_FAILED';
      throw nativeError(code, `Antigravity rejected ${configId}: ${error.message}`);
    }
    const next = Array.isArray(result?.configOptions) ? result.configOptions : configOptions;
    const current = optionById(next, configId)?.currentValue;
    if (current !== undefined && current !== value) {
      throw nativeError('ANTIGRAVITY_UNSUPPORTED', `Antigravity kept ${configId}=${current}`);
    }
    return next;
  }

  async _buildSessionMcpServers(attachment, cwd, permissionMode, existingThread = null) {
    const { hubUrl, token, stateDir, cacheDir, home, attachmentReadRoots } = this.options;
    if (!hubUrl || !token || !stateDir || !attachment?.projectId || !attachment?.membershipId) {
      return { mcpServers: null, attachmentPermissionState: null, attachmentBindingFile: null };
    }
    const effectiveMode = permissionMode === 'full_access' ? 'full_access' : 'workspace_write';
    const permissionStatePath = existingThread?.attachmentPermissionState
      ?? await createAttachmentPermissionState(stateDir, 'workspace_write');
    await setAttachmentPermissionMode(permissionStatePath, 'workspace_write');
    const bindingId = existingThread?.attachmentBindingId ?? randomUUID();
    const bindingFile = path.join(stateDir, 'attachment-bindings', `${bindingId}.json`);
    const server = await writeAntigravityAttachmentBinding(bindingFile, {
      baseUrl: hubUrl,
      token,
      projectId: attachment.projectId,
      membershipId: attachment.membershipId,
      workspace: cwd,
      stateDir,
      cacheDir: cacheDir || path.join(stateDir, 'attachment-cache'),
      permissionMode: effectiveMode,
      permissionStatePath,
      routeContext: attachment.localContext,
      readRoots: attachmentReadRoots ?? [],
      harnessRoots: home ? [path.join(home, 'attachments')] : [],
    });
    // agy aliases duplicate requested names when their process specs differ. Bind a unique
    // name ourselves so the permission envelope can be checked against this exact route.
    // Antigravity validates the assembled mcp_<server>_<tool> name against a 64-character cap.
    const routeSuffix = Buffer.from(bindingId.replaceAll('-', ''), 'hex').toString('base64url');
    const attachmentServerName = `${LOCAL_SERVER_NAME}_${routeSuffix}`;
    server.name = attachmentServerName;
    return {
      mcpServers: [server],
      attachmentServerName,
      attachmentPermissionState: permissionStatePath,
      attachmentBindingId: bindingId,
      attachmentBindingFile: bindingFile,
    };
  }

  async _cleanupAttachmentFiles(thread) {
    if (!thread) return;
    thread.helperBinding?.close();
    if (thread.attachmentPermissionState) {
      await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write').catch(() => {});
      await unlink(thread.attachmentPermissionState).catch(() => {});
    }
    if (thread.attachmentBindingFile) {
      await unlink(thread.attachmentBindingFile).catch(() => {});
    }
  }

  async open({ savedThreadId = null, cwd = null, settings = null, permissionMode = null, attachment = null, route = null } = {}) {
    this._assertReady();
    const effectiveCwd = cwd || this.options.workspace || this.options.home || '/tmp';
    const routeContext = attachment ?? route ?? null;
    const attachmentSetup = await this._buildSessionMcpServers(routeContext, effectiveCwd, permissionMode);
    const helperBinding = this.entries.receiver_work === true && this.entries.receiver_background_tasks === true
      ? this.helperBridge?.bind() : null;
    attachmentSetup.helperBinding = helperBinding;
    const mcpServers = [...(attachmentSetup.mcpServers ?? []), ...(helperBinding ? [helperBinding.server] : [])];
    const sessionMeta = {
      antigravity: {
        systemPrompt: {
          append: [CHANNEL_INSTRUCTIONS, ...(attachmentSetup.attachmentServerName ? [
            `本次本地协作 MCP 服务的精确名称是 ${attachmentSetup.attachmentServerName}。附件、网页作品、Memory 和 Browser 工具以本次实际声明为准；直接声明的工具例如 mcp_${attachmentSetup.attachmentServerName}_attachments_send 或 mcp_${attachmentSetup.attachmentServerName}_attachments_cache，其它工具同样使用当前精确服务名和实际工具名；否则用 call_mcp_tool，ServerName 使用上述精确名称，ToolName 使用实际声明的工具名，Arguments 按该工具 schema 填写。不要使用 harnesshub_local 简称或历史会话中的服务名。`,
          ] : []), ...(helperBinding ? [
            `明确指定帮手的模型 ID 和思考级别时，直接调用已声明的 ${helperBinding.toolName}，或通过 call_mcp_tool 调用 ServerName=${helperBinding.server.name}、ToolName=${HELPER_TOOL}，参数为 model_id、thinking_level、prompt。它启动独立的只读帮手，默认委派仍用原生 invoke_subagent。收到帮手 ID 后可继续独立工作，结果由 Hub 自动交付，无需查询或汇报状态。需要结果时结束本回合等待交付。`,
          ] : [])].join('\n'),
        },
      },
    };
    const sessionParamsBase = {
      cwd: effectiveCwd,
      ...(mcpServers.length ? { mcpServers } : {}),
      _meta: sessionMeta,
    };

    let sessionId = null;
    let resumed = false;
    let resumeError = null;
    let configOptions = null;

    if (savedThreadId) {
      const sessions = this.capabilities?.sessionCapabilities ?? {};
      const canResume = sessions.resume !== undefined;
      const canLoad = this.capabilities?.loadSession === true || sessions.load !== undefined;
      // When the server explicitly declared sessionCapabilities without resume/load, report unsupported;
      // when capabilities were minimal/empty (e.g. legacy mock), fall back to attempting session/load.
      const method = canResume ? 'session/resume' : (canLoad || Object.keys(this.capabilities ?? {}).length === 0) ? 'session/load' : null;
      if (!method) {
        resumeError = 'unsupported';
      } else {
        try {
          const res = await this.peer.request(method, {
            sessionId: savedThreadId,
            ...sessionParamsBase,
          }, INIT_TIMEOUT);
          sessionId = res?.sessionId || savedThreadId;
          configOptions = Array.isArray(res?.configOptions) ? res.configOptions : null;
          resumed = true;
        } catch (error) {
          if (error?.code === -32000 || /authentication required|unauthorized|unauthenticated/i.test(error?.message ?? '')) {
            await this._cleanupAttachmentFiles(attachmentSetup);
            throw nativeError('ANTIGRAVITY_AUTH_REQUIRED', `Antigravity authentication required: ${error.message}`);
          }
          if (['PROCESS_EXIT', 'PEER_CLOSED', 'PROTOCOL_MISMATCH'].includes(error?.code)) {
            await this._cleanupAttachmentFiles(attachmentSetup);
            throw error;
          }
          resumeError = classifyResumeFailure(error);
          resumed = false;
          sessionId = null;
        }
      }
    }

    if (!sessionId) {
      try {
        const newRes = await this.peer.request('session/new', sessionParamsBase, INIT_TIMEOUT);
        sessionId = newRes?.sessionId;
        configOptions = Array.isArray(newRes?.configOptions) ? newRes.configOptions : null;
        if (!sessionId) throw nativeError('ANTIGRAVITY_REQUEST_FAILED', 'Antigravity returned no session ID');
      } catch (error) {
        await this._cleanupAttachmentFiles(attachmentSetup);
        if (error?.code === -32000 || /authentication required|unauthorized|unauthenticated/i.test(error?.message ?? '')) {
          throw nativeError('ANTIGRAVITY_AUTH_REQUIRED', `Antigravity authentication required: ${error.message}`);
        }
        throw error?.code ? error : nativeError('ANTIGRAVITY_REQUEST_FAILED', `Failed to open session: ${error.message}`);
      }
    }

    // Only this session's ACP response can confirm an existing setting. The startup
    // probe provides a fallback catalog, never evidence of a resumed session's values.
    const sessionOptions = configOptions;
    const selected = (id, value) => {
      const option = optionById(sessionOptions, id);
      return option?.currentValue === value && optionValues(option).includes(value);
    };
    configOptions ??= this.configOptions.length ? this.configOptions : null;
    this._refreshProbeCapabilities(configOptions);

    // Explicit `settings` object (even `{ model: null, reasoningEffort: null }` when Hub model control
    // manages this route) takes precedence over local config defaults; omitted `settings` uses local config.
    const hasExplicitSettings = settings !== null && typeof settings === 'object';
    const requestedModel = hasExplicitSettings ? (settings.model ?? null) : (this.options.model ?? null);
    const requestedEffort = hasExplicitSettings
      ? (settings.reasoningEffort ?? settings.reasoning_effort ?? null)
      : (this.options.reasoningEffort ?? null);

    let confirmedPermissionMode = null;
    try {
      const changeModel = requestedModel && !selected('model', requestedModel);
      if (changeModel) {
        configOptions = await this._applyOption(sessionId, configOptions, 'model', requestedModel);
      }
      // Changing model can reset effort. Always apply the requested effort after a switch.
      if (requestedEffort && (changeModel || !selected('thought_level', requestedEffort))) {
        configOptions = await this._applyOption(sessionId, configOptions, 'thought_level', requestedEffort);
      }
      if (permissionMode) {
        if (!['workspace_write', 'full_access'].includes(permissionMode)) {
          throw nativeError('WORKSPACE_UNSUPPORTED', `Unsupported permission mode: ${permissionMode}`);
        }
        if (!this.sessionPermissionModes) {
          throw nativeError('WORKSPACE_UNSUPPORTED', 'Antigravity does not expose session permission modes');
        }
        const targetMode = PERMISSION_MODES[permissionMode];
        configOptions = await this._applyOption(sessionId, configOptions, 'mode', targetMode);
        if (optionById(configOptions, 'mode')?.currentValue !== targetMode) {
          throw nativeError('PERMISSION_MODE_UNCONFIRMED', 'Antigravity did not confirm session mode');
        }
        confirmedPermissionMode = permissionMode;
      }
      if (attachmentSetup.attachmentPermissionState) {
        await setAttachmentPermissionMode(
          attachmentSetup.attachmentPermissionState,
          confirmedPermissionMode === 'full_access' ? 'full_access' : 'workspace_write',
        );
      }
    } catch (error) {
      await this._cleanupAttachmentFiles(attachmentSetup);
      if (sessionId) {
        await this.peer.request('session/close', { sessionId }, CLOSE_TIMEOUT).catch(() => {});
      }
      throw error;
    }

    const modelOption = optionById(configOptions, 'model');
    const effortOption = optionById(configOptions, 'thought_level');
    const modeOption = optionById(configOptions, 'mode');
    const thread = {
      id: sessionId,
      plan: new AntigravityPlan({ home: this.options.home, threadId: sessionId, redact: this.redact }),
      cwd: effectiveCwd,
      settings: {
        model: modelOption?.currentValue ?? requestedModel ?? null,
        reasoningEffort: effortOption?.currentValue ?? requestedEffort ?? null,
      },
      permissionMode: confirmedPermissionMode,
      confirmedPermissionMode,
      permissionEpoch: 0,
      permissionChanging: false,
      permissionTail: null,
      deferredPermissionMode: null,
      mode: modeOption?.currentValue ?? null,
      configOptions,
      resumed,
      resumeError,
      hasHistory: resumed,
      attachmentPermissionState: attachmentSetup.attachmentPermissionState,
      attachmentBindingId: attachmentSetup.attachmentBindingId ?? null,
      attachmentBindingFile: attachmentSetup.attachmentBindingFile,
      attachmentServerName: attachmentSetup.attachmentServerName ?? null,
      helperBinding,
      // A resumed session needs a complete native baseline. Never use the first
      // post-restart prompt as the entirety of a session with unknown history.
      tokenTotals: resumed && this.entries.receiver_runtime === true && this.entries.receiver_session_usage === true
        ? (await readGenerationProgress(this.options.home, sessionId, -1))?.total ?? null : null,
      contextUsedTokens: null,
      contextWindowTokens: null,
      lastTurnId: null,
      closing: false,
      active: null,
      output: { sends: 0, toolsAfterSend: 0, textAfterTool: false },
    };
    this.threads.set(sessionId, thread);
    if (helperBinding) helperBinding.threadId = sessionId;
    thread.background = new AntigravityBackground({ home: this.options.home, threadId: sessionId,
      emit: data => this.emit('background', data),
      isCurrent: () => this.ready && !this.closed && !this.shuttingDown && !thread.closing && this.threads.get(sessionId) === thread,
      lifecycleEvents: id => this.lifecycleEvents.get(id) ?? [],
      ...(this.options.backgroundRead ? { read: this.options.backgroundRead } : {}),
      ...(this.options.backgroundPollMs ? { pollMs: this.options.backgroundPollMs } : {}) });
    thread.background.configure(this.entries.receiver_work === true && this.entries.receiver_background_tasks === true);
    this.emit('metadata', {
      threadId: sessionId,
      model: thread.settings.model,
      modelProvider: null,
      reasoningEffort: thread.settings.reasoningEffort,
    });
    return sessionId;
  }

  attachWork(threadId, work) {
    const thread = this.threads.get(threadId);
    if (thread?.resumed) void thread.background.restoreKnownWork(work).catch(() => {});
  }

  _startExactHelper(thread, input, profile) {
    const turn = thread.active;
    if (!turn?.active || turn.stopping || thread.closing || !this.ready || this.shuttingDown
      || this.peer.activePrompt(thread.id)?.active !== true
      || this.entries.receiver_work !== true || this.entries.receiver_background_tasks !== true) {
      return { error: '当前回合无法启动帮手。' };
    }
    if (this.helpers.size >= 8 || [...this.helpers.values()].filter(item => item.thread === thread).length >= 3) {
      return { error: '后台帮手已达并发上限。' };
    }
    const id = randomUUID();
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 600_000);
    timeout.unref();
    const helper = { controller, thread, turn };
    this.helpers.set(id, helper);
    const publish = (task, finished = false) => {
      if (this.threads.get(thread.id) !== thread || this.closed) return;
      // The MCP caller receives only an ID, so even a fast result must be queued for delivery.
      this.emit('background', { threadId: thread.id, turnId: turn.id, afterTurn: finished,
        includeHelperResult: finished, id, task });
    };
    publish({ kind: 'subagent', status: 'running', title: msg('Antigravity 只读帮手', 'Antigravity read-only helper'),
      agentLabel: input.thinking_level, model: input.model_id });
    helper.done = runHelperSession({ launch: this.helperLaunch, ...profile, cwd: thread.cwd, input,
      signal: controller.signal, redact: this.redact, isNativeAuthWarning,
      onOperation: operation => publish({ create: false, operation, latestActivity: operation.tool }),
    }).then(({ text, clipped }) => {
      publish({ create: false, status: 'completed', result: text, resultTruncated: clipped }, true);
    }, error => {
      const cancelled = controller.signal.aborted;
      publish({ create: false, status: cancelled ? 'cancelled' : 'failed',
        result: cancelled ? msg('帮手已停止。', 'Helper stopped.') : (error?.publicMessage ?? msg('Antigravity 帮手未能完成。', 'Antigravity helper did not complete.')) }, true);
    }).finally(() => {
      clearTimeout(timeout);
      this.helpers.delete(id);
    });
    return { id, status: 'running' };
  }

  async reconfigure(threadId, settings = null, cwd = null, permissionMode = null) {
    this._assertReady();
    const thread = this.threads.get(threadId);
    if (!thread || thread.closing) throw nativeError('ANTIGRAVITY_REQUEST_FAILED', `Unknown session: ${threadId}`);
    if (thread.active) throw nativeError('ANTIGRAVITY_REQUEST_FAILED', 'Antigravity thread already has an active turn');
    if (cwd && path.resolve(cwd) !== path.resolve(thread.cwd)) {
      throw nativeError('ANTIGRAVITY_UNSUPPORTED', 'An Antigravity session cannot move to another directory');
    }

    let configOptions = thread.configOptions ?? this.configOptions;
    const hasExplicitSettings = settings !== null && typeof settings === 'object';
    const hasModelField = hasExplicitSettings && Object.hasOwn(settings, 'model');
    const hasEffortField = hasExplicitSettings && (Object.hasOwn(settings, 'reasoningEffort') || Object.hasOwn(settings, 'reasoning_effort'));

    const targetModel = hasModelField
      ? (settings.model ?? this.options.model ?? this.nativeDefaults?.model ?? null)
      : null;
    if (targetModel) {
      configOptions = await this._applyOption(threadId, configOptions, 'model', targetModel);
    }

    if (hasEffortField) {
      const explicitEffort = settings.reasoningEffort ?? settings.reasoning_effort ?? null;
      let targetEffort = explicitEffort;
      if (targetEffort === null) {
        const effortOption = optionById(configOptions, 'thought_level');
        const allowedEfforts = optionValues(effortOption);
        const fallbackEffort = (hasModelField && settings.model === null ? this.options.reasoningEffort : null)
          ?? this.nativeDefaults?.reasoningEffort
          ?? allowedEfforts[0]
          ?? null;
        if (fallbackEffort && (!allowedEfforts.length || allowedEfforts.includes(fallbackEffort))
          && effortOption?.currentValue !== fallbackEffort) {
          targetEffort = fallbackEffort;
        }
      }
      if (targetEffort) {
        configOptions = await this._applyOption(threadId, configOptions, 'thought_level', targetEffort);
      }
    }

    thread.configOptions = configOptions;
    if (permissionMode) {
      await this.setPermissionMode(threadId, permissionMode);
      configOptions = thread.configOptions ?? configOptions;
    }

    const modelOption = optionById(configOptions, 'model');
    const effortOption = optionById(configOptions, 'thought_level');
    const modeOption = optionById(configOptions, 'mode');
    thread.configOptions = configOptions;
    thread.settings = {
      model: modelOption?.currentValue ?? thread.settings?.model ?? null,
      reasoningEffort: effortOption?.currentValue ?? thread.settings?.reasoningEffort ?? null,
    };
    thread.mode = modeOption?.currentValue ?? thread.mode;
    this.emit('metadata', {
      threadId,
      model: thread.settings.model,
      modelProvider: null,
      reasoningEffort: thread.settings.reasoningEffort,
    });
    return threadId;
  }

  /**
   * Live in-place permission mode switch (`common/live-permissions.mjs`).
   * Immediately revokes `full_access` attachment reads and invalidates pending approvals before
   * confirming the new mode; never restarts the session or drops conversation history.
   */
  async setPermissionMode(threadId, permissionMode) {
    this._assertReady();
    const thread = this.threads.get(threadId);
    const failSwitch = (code, actualPermissionMode) => Object.assign(
      nativeError(code, `Cannot apply permission mode ${permissionMode}`),
      { actualPermissionMode },
    );
    if (!thread || thread.closing) throw failSwitch('PERMISSION_MODE_UNCONFIRMED', null);
    if (!['workspace_write', 'full_access'].includes(permissionMode)) {
      throw failSwitch('WORKSPACE_UNSUPPORTED', this.getPermissionMode(threadId));
    }
    if (!this.sessionPermissionModes) {
      throw failSwitch('WORKSPACE_UNSUPPORTED', this.getPermissionMode(threadId));
    }

    const previous = thread.permissionTail ?? Promise.resolve();
    const operation = previous.catch(() => {}).then(async () => {
      const current = () => !this.closed && this.ready && !this.peer?.closed
        && this.threads.get(threadId) === thread && !thread.closing;
      if (!current()) throw failSwitch('PERMISSION_MODE_UNCONFIRMED', null);

      thread.permissionChanging = true;
      thread.permissionEpoch = (thread.permissionEpoch ?? 0) + 1;
      try {
        if (thread.attachmentPermissionState) {
          await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write');
        }
        this._cancelApprovals(threadId, 'permission_mode_changed');

        const targetNativeMode = PERMISSION_MODES[permissionMode];
        // When a turn is active and the native mode is not yet `accept-edits`, try in-place; if
        // the ACP server refuses mid-turn config updates, defer cleanly until the turn settles.
        if (thread.active && thread.mode !== targetNativeMode) {
          thread.confirmedPermissionMode = permissionMode === 'workspace_write' && thread.confirmedPermissionMode === 'full_access'
            ? null : thread.confirmedPermissionMode;
          thread.deferredPermissionMode = permissionMode;
          return { state: 'deferred' };
        }

        const nextOptions = await this._applyOption(
          threadId,
          thread.configOptions ?? this.configOptions,
          'mode',
          targetNativeMode,
        );
        if (!current()) throw failSwitch('PERMISSION_MODE_UNCONFIRMED', null);
        const readback = optionById(nextOptions, 'mode')?.currentValue;
        if (readback !== targetNativeMode) {
          thread.confirmedPermissionMode = null;
          throw failSwitch('PERMISSION_MODE_UNCONFIRMED', null);
        }
        thread.configOptions = nextOptions;
        thread.mode = readback;
        thread.permissionMode = permissionMode;
        thread.confirmedPermissionMode = permissionMode;
        thread.deferredPermissionMode = null;
        if (thread.attachmentPermissionState) {
          await setAttachmentPermissionMode(thread.attachmentPermissionState, permissionMode);
          if (!current()) {
            await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write');
            throw failSwitch('PERMISSION_MODE_UNCONFIRMED', null);
          }
        }
      } catch (error) {
        if (error?.code === 'WORKSPACE_UNSUPPORTED' || error?.code === 'PERMISSION_MODE_UNCONFIRMED') throw error;
        thread.confirmedPermissionMode = null;
        throw failSwitch('PERMISSION_MODE_UNCONFIRMED', null);
      } finally {
        thread.permissionChanging = false;
      }

      this.emit('permission-mode-applied', { threadId, permissionMode });
      return { state: 'applied', permissionMode };
    });

    thread.permissionTail = operation;
    try {
      return await operation;
    } finally {
      if (thread.permissionTail === operation) thread.permissionTail = null;
    }
  }

  async _flushDeferredPermissionMode(thread) {
    const requested = thread?.deferredPermissionMode;
    if (!requested || this.closed || !this.ready || this.threads.get(thread.id) !== thread || thread.closing) return;
    thread.deferredPermissionMode = null;
    try {
      await this.setPermissionMode(thread.id, requested);
    } catch {
      this.emit('permission-mode-failed', { threadId: thread.id, requestedPermissionMode: requested });
    }
  }

  async _followPrompt(turn) {
    for (;;) {
      const current = turn.promptPromise;
      let result;
      try { result = await current; }
      catch (error) { if (turn.promptPromise !== current) continue; throw error; }
      if (turn.promptPromise === current) return result;
    }
  }

  async prompt(threadId, promptText, { onInputSubmitted, onTiming, beforeInput, images = [], route = null, showThoughts = false } = {}) {
    if (!this.ready || this.closed || this.peer?.closed) {
      throw nativeError('PROCESS_EXIT', 'Antigravity runtime is not ready', { nativeInputNotSubmitted: true });
    }
    const thread = this.threads.get(threadId);
    if (!thread || thread.closing) {
      throw nativeError('PARTICIPATION_STALE', `Unknown session: ${threadId}`, { nativeInputNotSubmitted: true });
    }
    if (thread.active) {
      throw nativeError('ANTIGRAVITY_REQUEST_FAILED', 'Antigravity thread already has an active turn', { nativeInputNotSubmitted: true });
    }
    if (typeof promptText !== 'string') {
      throw nativeError('ANTIGRAVITY_REQUEST_FAILED', 'Antigravity prompt text is required', { nativeInputNotSubmitted: true });
    }

    try {
      await beforeInput?.();
    } catch (error) {
      error.nativeInputNotSubmitted = true;
      throw error;
    }

    while (thread.permissionTail) await thread.permissionTail.catch(() => {});

    if (!this.ready || this.closed || this.peer?.closed || this.threads.get(threadId) !== thread || thread.closing) {
      throw nativeError('PARTICIPATION_STALE', 'Session state changed before prompt submission', {
        nativeInputNotSubmitted: true,
        retryable: !this.closed && Boolean(this.peer?.closed),
      });
    }

    await thread.background?.refresh();
    const contextIndex = this.entries.receiver_runtime === true && (this.entries.receiver_runtime_v2 === true
      || this.entries.receiver_session_usage === true
      || this.entries.receiver_output_throughput === true && this.entries.receiver_output_throughput_checkpoints === true)
      ? await readContextGeneration(this.options.home, threadId) : null;
    if (!this.ready || this.closed || this.peer?.closed || thread.closing || this.threads.get(threadId) !== thread) {
      throw nativeError('PARTICIPATION_STALE', 'Session changed before input submission', { nativeInputNotSubmitted: true });
    }
    if (thread.active) throw nativeError('ANTIGRAVITY_REQUEST_FAILED', 'Antigravity thread already has an active turn', { nativeInputNotSubmitted: true });
    const backgroundAfterStep = thread.background?.frontier ?? -1;
    try {
      onInputSubmitted?.();
    } catch (error) {
      error.nativeInputNotSubmitted = true;
      throw error;
    }

    const turnId = randomUUID();
    const hubAllowsThoughts = Object.keys(this.entries).length === 0 || this.entries.receiver_thoughts === true;
    const collectThoughts = hubAllowsThoughts && (showThoughts === true || route?.showThoughts === true);
    const live = this.liveActivity.enabled
      ? new AcpLiveStream({
          executionId: turnId,
          emit: event => this.emit('work', { threadId, turnId, type: 'live', event }),
          showThoughts: () => this.liveActivity.showThoughts(threadId) === true,
        })
      : null;

    const turn = {
      id: turnId,
      threadId,
      active: true,
      startedAt: Date.now(),
      backgroundAfterStep,
      backgroundOrigin: { id: turnId, active: true },
      calls: new Map(),
      thoughts: collectThoughts ? new ThoughtBuffer() : null,
      live,
      promptPromise: null,
      usageBase: thread.tokenTotals ? { ...thread.tokenTotals } : usageCounters(thread.resumed ? null : 0),
      usageSeen: false,
    };

    thread.active = turn;
    thread.lastTurnId = turnId;
    thread.hasHistory = true;
    thread.output = { sends: 0, toolsAfterSend: 0, textAfterTool: false };
    this.emit('native-turn-started', { threadId, turnId });

    const content = promptContent(promptText, this.acceptsImages ? images : undefined);

    let result;
    const generationTimer = this._watchGenerations(thread, turn, contextIndex);
    turn.timing = startPromptTiming(onTiming);
    try {
      const promptPromise = this.peer.request('session/prompt', {
        sessionId: threadId,
        prompt: content,
      }, this.options.promptTimeoutMs ?? 0);
      turn.promptPromise = promptPromise;
      // A busy session/prompt replaces the native RPC: the previous RPC returns
      // end_turn before the new input is even echoed. Keep one owned Hub turn
      // through every replacement, including its final usage and stop result.
      result = await this._followPrompt(turn);
      if (turn.authRequired) throw nativeError('ANTIGRAVITY_AUTH_REQUIRED', 'Antigravity authentication required');
      turn.timing?.finish(result?.stopReason === 'cancelled' ? 'interrupted' : 'completed');
    } catch (error) {
      const transportClosed = ['PROCESS_EXIT', 'PEER_CLOSED', 'PROCESS_IO_FAILED'].includes(error?.code);
      turn.timing?.finish((this.closed || this.shuttingDown) && transportClosed ? 'interrupted' : 'failed');
      this._cancelApprovals(threadId, 'turn_ended');
      if (thread.active === turn) thread.active = null;
      turn.active = false;
      turn.backgroundOrigin.active = false;
      await thread.background?.refresh();
      // A failed turn can have consumed unreported tokens; do not keep a falsely complete total.
      this._recordUsageUpdate(thread, turn, { usage: {} });
      if (error?.code === 'TIMEOUT') this.peer.notify('session/cancel', { sessionId: threadId });

      // Intentional connector shutdown interrupts the active turn cleanly instead of crashing.
      if ((this.closed || this.shuttingDown) && transportClosed) {
        live?.end('cancelled');
        this.emit('native-turn-completed', { threadId, turnId, status: 'interrupted' });
        return { status: 'interrupted', stopReason: 'cancelled', finalAnswer: false, answeredAfterSend: false };
      }

      live?.end('failed');
      const auth = isAuthError(error);
      const code = auth
        ? 'ANTIGRAVITY_AUTH_REQUIRED'
        : ['TIMEOUT', 'PROCESS_EXIT', 'PEER_CLOSED', 'PROTOCOL_MISMATCH'].includes(error?.code)
          ? error.code
          : 'ANTIGRAVITY_REQUEST_FAILED';
      const errorKind = error?.code === 'TIMEOUT'
        ? 'network'
        : /rate.?limit|quota|429|overloaded/i.test(error?.message ?? '')
          ? 'limited'
          : 'other';
      this.emit('native-turn-completed', { threadId, turnId, status: 'failed' });
      this.emit('turn-error', { threadId, willRetry: false, kind: errorKind });
      await this._flushDeferredPermissionMode(thread);
      throw nativeError(code, auth ? 'Antigravity authentication required' : `Prompt failed: ${error.message}`);
    } finally {
      clearInterval(generationTimer);
      turn.timing?.close();
      turn.timing = null;
    }

    this._cancelApprovals(threadId, 'turn_ended');
    turn.active = false;
    turn.backgroundOrigin.active = false;
    await thread.background?.refresh();

    const interrupted = result?.stopReason === 'cancelled';
    const breakdown = !interrupted && contextIndex !== null && this.entries.receiver_runtime === true && this.entries.receiver_runtime_v2 === true
      ? await readContextGeneration(this.options.home, threadId, contextIndex) : null;
    if (thread.active === turn) thread.active = null;
    // Missing counters (including the unreported tail of a cancelled turn) are not zero usage.
    const update = plainObject(result?.usage) ? { usage: result.usage } : !turn.usageSeen || interrupted ? { usage: {} } : {};
    this._recordUsageUpdate(thread, turn, update, breakdown);
    const status = interrupted ? 'interrupted' : 'completed';
    live?.end(interrupted ? 'cancelled' : 'completed');

    const thoughts = !interrupted && turn.thoughts && turn.thoughts.chunkCount > 0 ? turn.thoughts.take() : null;
    const finalAnswer = !interrupted && thread.output.textAfterTool === true && thread.output.toolsAfterSend === 0;
    const answeredAfterSend = !interrupted && thread.output.textAfterTool === true && thread.output.toolsAfterSend > 0;

    this.emit('native-turn-completed', { threadId, turnId, status });
    await this._flushDeferredPermissionMode(thread);

    return {
      status,
      stopReason: result?.stopReason ?? 'end_turn',
      finalAnswer,
      answeredAfterSend,
      ...(thoughts && thoughts.text.length > 0 ? { thoughts } : {}),
    };
  }

  get steeringUnsupported() {
    return typeof this.peer?.steerPrompt !== 'function' || typeof this.peer?.activePrompt !== 'function';
  }

  get acceptsSteeringImages() { return this.acceptsImages; }

  steerTarget(threadId) {
    const thread = this.threads.get(threadId);
    const turn = thread?.active;
    if (!this.ready || this.closed || this.shuttingDown || this.peer?.closed || this.steeringUnsupported
      || thread?.closing || !turn?.active || turn.stopping || turn.steering || turn.authRequired
      || !this.peer.activePrompt(threadId)?.active
      || [...this.approvals.values()].some(item => item.threadId === threadId)) return null;
    return turn.id;
  }

  async steer(threadId, expectedTurnId, text, { images = [] } = {}) {
    if (!expectedTurnId || this.steerTarget(threadId) !== expectedTurnId || typeof text !== 'string' || !text.trim()) return false;
    const turn = this.threads.get(threadId).active;
    const token = this.peer.activePrompt(threadId);
    const previous = turn.promptPromise;
    const completion = Promise.withResolvers();
    const receipt = { text, accepted: false, ...completion };
    turn.steerReceipt = receipt;
    turn.steering = true;
    // Install the replacement before native stdout can end the preceding RPC.
    const content = promptContent(text, this.acceptsSteeringImages ? images : undefined);
    const replacement = this.peer.steerPrompt(threadId, content, token,
      this.options.promptTimeoutMs ?? 0).then(result => {
      // A later supplement can wait for the preceding model step before its
      // echo. Its own final RPC result also proves receipt, even when cancelled:
      // agy retains queued text in session history across cancellation. Consuming
      // this event prevents replay; the owned turn still reports interrupted.
      receipt.resolve(typeof result?.stopReason === 'string');
      return result;
    }).catch(error => {
      if (!receipt.accepted && ['STEER_TARGET_CHANGED', -32600, -32601, -32602].includes(error?.code)) {
        if (turn.promptPromise === replacement) turn.promptPromise = previous;
        receipt.resolve(false);
      } else receipt.reject(nativeError('STEER_UNCONFIRMED', 'Antigravity did not confirm steered input'));
      throw error;
    });
    // The main prompt follows this promise; observe errors immediately as well,
    // since a native rejection can precede the previous RPC's completion.
    replacement.catch(() => {});
    turn.promptPromise = replacement;
    // Without an echo, agy acknowledges a replacement by ending the
    // displaced RPC without usage while the new one stays open.
    // A normal result with usage, cancellation or a stale token proves nothing.
    if (supportsPromptHandoff(this.agentInfo?.version)) {
      previous.then(result => {
        if (result?.stopReason !== 'end_turn' || result.usage !== undefined || turn.stopping
          || turn.steerReceipt !== receipt || turn.promptPromise !== replacement
          || !token.active || this.peer.activePrompt(threadId) !== token) return;
        receipt.accepted = true;
        receipt.resolve(true);
      }, () => {}); // _followPrompt owns RPC errors.
    }
    try {
      return await completion.promise;
    } finally {
      if (turn.steerReceipt === receipt) turn.steerReceipt = null;
      turn.steering = false;
    }
  }

  async cancel(threadId) {
    if (!this.peer || this.closed || this.peer.closed) {
      throw nativeError('CONTROL_UNAVAILABLE', 'Antigravity peer is not available');
    }
    const thread = this.threads.get(threadId);
    const turn = thread?.active;
    if (!turn) return 'already_finished';

    turn.stopping = true;
    for (const helper of this.helpers.values()) if (helper.turn === turn) helper.controller.abort();
    this._cancelApprovals(threadId, 'user_stop');
    this.peer.notify('session/cancel', { sessionId: threadId });

    if (!turn.promptPromise) return 'interrupted';
    const timeoutMs = this.options.cancelTimeoutMs ?? CANCEL_TIMEOUT;
    try {
      const result = await confirmNativeCompletion(this._followPrompt(turn), timeoutMs);
      return result?.stopReason === 'cancelled' ? 'interrupted' : 'already_finished';
    } catch (error) {
      if (error?.code === 'INTERRUPT_UNCONFIRMED') throw error;
      if (!this.peer.closed) return 'interrupted';
      throw nativeError('INTERRUPT_UNCONFIRMED', 'Antigravity disconnected before confirming cancellation');
    }
  }

  async close(threadId, { keepNative = false } = {}) {
    const thread = this.threads.get(threadId);
    if (!thread) return;
    thread.closing = true;
    thread.helperBinding?.close();
    const helpers = [...this.helpers.values()].filter(helper => helper.thread === thread);
    for (const helper of helpers) helper.controller.abort();
    thread.background?.close();
    this._cancelApprovals(threadId, 'session_closed');
    if (thread.active && this.peer && !this.closed && !this.peer.closed) {
      await this.cancel(threadId).catch(() => {});
    }
    await Promise.allSettled(helpers.map(helper => helper.done));
    this.threads.delete(threadId);
    if (!keepNative) {
      await this._cleanupAttachmentFiles(thread);
      const canClose = this.capabilities?.sessionCapabilities?.close !== undefined
        || Object.keys(this.capabilities ?? {}).length === 0;
      if (!this.shuttingDown && canClose && this.peer && !this.closed && !this.peer.closed) {
        await this.peer.request('session/close', { sessionId: threadId }, CLOSE_TIMEOUT).catch(() => {});
      }
    } else if (thread.attachmentPermissionState) {
      await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write').catch(() => {});
    }
  }

  getMetadata(threadId) {
    const thread = this.threads.get(threadId);
    return {
      ...(thread?.tokenTotals ? { usageSnapshot: { turnId: thread.lastTurnId ?? 'session-usage',
        tokenUsage: { total: { ...thread.tokenTotals }, last: { totalTokens: thread.contextUsedTokens },
          modelContextWindow: thread.contextWindowTokens } } } : {}),
      model: thread?.settings?.model || null,
      modelProvider: null,
      reasoningEffort: thread?.settings?.reasoningEffort || null,
    };
  }

  async readQuotaSnapshot() {
    this._assertReady();
    if (this.shuttingDown) throw nativeError('unavailable', 'QUOTA_REFRESH_FAILED');
    return readAntigravityQuotaSnapshot({ executable: this.options.executable ?? 'agy', home: this.options.home,
      apiKey: this.options.apiKey, version: this.agentInfo?.version, scrubEnv: this.options.scrubEnv,
      signal: this.quotaAbort.signal }, this.options.quotaExecFile);
  }

  getPermissionMode(threadId) {
    return this.threads.get(threadId)?.confirmedPermissionMode || null;
  }

  wasResumed(threadId) {
    return this.threads.get(threadId)?.resumed === true;
  }

  resumeErrorFor(threadId) {
    return this.threads.get(threadId)?.resumeError ?? null;
  }

  hasThreadHistory(threadId) {
    return this.threads.get(threadId)?.hasHistory === true;
  }

  async stop() {
    if (this.closed) return;
    this.closed = true;
    this.shuttingDown = true;
    this.ready = false;

    this.quotaAbort.abort();
    for (const helper of this.helpers.values()) helper.controller.abort();
    await Promise.allSettled([...this.helpers.values()].map(helper => helper.done));
    await this.helperBridge?.close();
    this.helperBridge = null;

    for (const approval of [...this.approvals.values()]) {
      approval.respond('cancel');
    }
    for (const thread of [...this.threads.values()]) {
      thread.background?.close();
      thread.closing = true;
      thread.active?.live?.end('cancelled');
      await this._cleanupAttachmentFiles(thread);
    }
    this.threads.clear();

    if (this.peer) {
      this.peer.close();
    }

    const child = this.child;
    this.child = null;
    if (child && child.exitCode === null && child.signalCode === null) {
      try { child.stdin?.end(); } catch { /* ignore */ }
      try { child.kill('SIGTERM'); } catch { /* ignore */ }
      if (this.childExited) {
        let timer;
        const exitedInGrace = await Promise.race([
          this.childExited.then(() => true),
          new Promise(resolve => { timer = setTimeout(() => resolve(false), STOP_GRACE_MS); timer.unref?.(); }),
        ]);
        clearTimeout(timer);
        if (!exitedInGrace && child.exitCode === null && child.signalCode === null) {
          try { child.kill('SIGKILL'); } catch { /* ignore */ }
          await Promise.race([
            this.childExited,
            new Promise(resolve => { const killTimer = setTimeout(resolve, STOP_KILL_MS); killTimer.unref?.(); }),
          ]);
        }
      }
    }
    await this.lifecycleHooks?.close().catch(() => {});
    this.lifecycleHooks = null;
    this.lifecycleEvents.clear();
  }
}
