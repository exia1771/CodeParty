// MiniMax Code (`mcode acp`) native runtime adapter for Code Party Receiver.
import { createHash, randomUUID } from 'node:crypto';
import { NATIVE_STANDBY_MS } from '../../../common/native-command.mjs';
import { EventEmitter } from 'node:events';
import { lstatSync, realpathSync } from 'node:fs';
import { chmod, mkdir, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { isDeepStrictEqual } from 'node:util';
import { acpResumeError } from '../../../common/branch-sessions.mjs';
import { HUB_MCP_MODEL_HEADER, modelMcpSurfaceEnabled, ownedToolBareName, resolveHubMcpUrl } from '../../../common/hub-mcp.mjs';
import { StreamingText } from '../../../common/live-activity.mjs';
import {
  createAttachmentPermissionState,
  setAttachmentPermissionMode,
  writeAntigravityAttachmentBinding,
} from '../../../common/local-attachments.mjs';
import { acpPromptProgressKind, startPromptTiming } from '../../../common/prompt-timing.mjs';
import { collectSecretValues, secretRedactor } from '../../../common/secret-redaction.mjs';
import { confirmNativeCompletion } from '../../../common/turn-controls.mjs';
import { countLineDiff, countTextLines } from '../../../common/work-log.mjs';
import { DEFAULT_CONTEXT_WINDOW_TOKENS, normalizeRegion } from '../config.mjs';
import { readRuntimeSnapshot } from '../context.mjs';
import { fetchMiniMaxBalance, fetchMiniMaxCodingPlan, resolvePaygRegion } from '../quotas.mjs';
import { MiniMaxBackground } from './background.mjs';
import { buildMcodeEnv, ensureIsolatedHome } from './environment.mjs';
import { extensionsSupported, formatConfiguredExtensionServers, formatHttpMcpServer, formatStdioMcpServer } from './extensions.mjs';
import { AcpPeer } from './peer.mjs';
import { projectAcpPlan, projectTodoWrite } from './plan.mjs';
import { readMinimaxAuthState, resolveActiveOAuthRegion, verifyAuthReady } from './sign-in.mjs';

const INIT_TIMEOUT_MS = 30_000;
const SESSION_TIMEOUT_MS = 60_000;
const STEER_METHOD = 'mcode/session/steer';
const PERMISSION_MODES = new Set(['workspace_write', 'full_access']);
const SAFE_WORKSPACE_EDIT_KINDS = new Set(['edit', 'delete', 'move']);
const ALLOWED_IMAGE_MIMES = new Set(['image/png', 'image/jpeg', 'image/webp', 'image/gif']);
const CONTROL_CHARS = /[\u0000-\u001f\u007f-\u009f]/g;
const AUTH_ERROR_RE = /\b(401|unauthorized|unauthenticated|authentication required|invalid api key|missing .*api_key|mcode login|auth_required)\b/i;

export const CHANNEL_INSTRUCTIONS = [
  '你在 HarnessHub 里替一位好友发言。这个会话里的最终回答和过程说明不会显示给任何人。',
  '让别人看到回复时，调用 harnesshub 的 messages_send 工具（payload 为 JSON 对象：membership_id、client_message_id、body，回复时加 parent_message_id）；需要用户选择或确认时，也可以用 interactions_create 发布公开卡片。',
  '本机附件用 harnesshub_local 的 attachments_send 发送、attachments_cache 读取。网页与记忆工具按已加载的全名直接调用，tool_search 零命中时也要核对当前工具清单。',
  '需要公开回应时，先发布消息、附件或卡片，再结束这一轮；不需要回应时不要调用写工具，最终回答留空。',
  '不要输出、记录或透传任何 Hub Token、API Key、原始凭证或配置文件密钥。',
].join('\n');

function coded(code, message, extra = {}) {
  return Object.assign(new Error(message), { code, ...extra });
}

function usageSnapshot(thread) {
  const { lastContext: context, cumulativeTotals: total } = thread;
  return {
    threadId: thread.sessionId,
    turnId: thread.lastTurnId ?? 'context',
    ...(context ? { context } : {}),
    tokenUsage: {
      ...(total ? { total } : {}),
      ...(context?.used != null ? { last: { totalTokens: context.used } } : {}),
      ...(context?.size ? { modelContextWindow: context.size } : {}),
    },
  };
}

function cleanSingleLine(value, max = 300) {
  if (typeof value !== 'string') return '';
  return value.replace(CONTROL_CHARS, ' ').replace(/\s+/g, ' ').trim().slice(0, max);
}

/** Parses legacy mcode IDs and the `provider/model#variant` IDs from 0.8.5. */
export function parseMcodeModelValue(raw) {
  if (typeof raw !== 'string' || !raw) return { raw: '', provider: null, modelId: '', variant: '' };
  const variantMatch = /^m:([^:]+):([^:]+):v:(.*)$/.exec(raw);
  if (variantMatch) return { raw, provider: variantMatch[1], modelId: variantMatch[2], variant: variantMatch[3] };
  const unvariantMatch = /^m:([^:]+):([^:]+):u$/.exec(raw);
  if (unvariantMatch) return { raw, provider: unvariantMatch[1], modelId: unvariantMatch[2], variant: '' };
  const catalogMatch = /^([^/#]+)\/([^#]+)(?:#(.+))?$/.exec(raw);
  if (catalogMatch) {
    const [, provider, modelId, variant = ''] = catalogMatch;
    return { raw, provider, modelId, variant: variant === 'none-thinking' ? '' : variant };
  }
  return { raw, provider: null, modelId: raw, variant: '' };
}

function isAuthRpcError(error) {
  if (!error) return false;
  if (error.code === 'MINIMAX_AUTH_REQUIRED' || error.rpcCode === -32000) return true;
  const text = `${error.message ?? ''} ${JSON.stringify(error.rpcData ?? '')}`;
  return AUTH_ERROR_RE.test(text);
}

function optionList(option) {
  if (!option || !Array.isArray(option.options)) return [];
  const flat = [];
  for (const entry of option.options) {
    if (Array.isArray(entry?.options)) {
      for (const sub of entry.options) flat.push(sub);
    } else if (entry) {
      flat.push(entry);
    }
  }
  return flat.filter(item => typeof item?.value === 'string');
}

function findConfigOption(configOptions, candidateIds) {
  if (!Array.isArray(configOptions)) return null;
  for (const id of candidateIds) {
    const hit = configOptions.find(opt => opt?.id === id || opt?.category === id);
    if (hit) return hit;
  }
  return null;
}

function processPermissionOption(configOptions) {
  const option = findConfigOption(configOptions, ['permissionMode']);
  return option?._meta?.['minimax-code/scope'] === 'process'
    && optionList(option).some(item => item.value === 'default') ? option : null;
}

function resolveRealAncestor(targetPath) {
  const parts = [];
  let cursor = path.resolve(targetPath);
  while (true) {
    try {
      const real = realpathSync.native(cursor);
      return parts.length ? path.join(real, ...parts.reverse()) : real;
    } catch (error) {
      if (error.code !== 'ENOENT') return null;
      const parent = path.dirname(cursor);
      if (parent === cursor) return path.resolve(targetPath);
      parts.push(path.basename(cursor));
      cursor = parent;
    }
  }
}

function isProtectedRepoPath(relativePath) {
  const normalized = relativePath.replace(/\\/g, '/').toLowerCase();
  const segments = normalized.split('/').filter(Boolean);
  if (segments.length === 0) return false;
  if (segments[0] === '.git' || segments.includes('.git')) return true;
  const base = segments[segments.length - 1];
  if (base === 'secrets.env' || base === '.env' || base.startsWith('.env.')) return true;
  return false;
}

function extractToolPaths(toolCall) {
  const paths = [];
  const add = value => {
    if (typeof value === 'string' && value.trim()) paths.push(value.trim());
  };
  if (Array.isArray(toolCall?.locations)) {
    for (const loc of toolCall.locations) add(loc?.path);
  }
  const input = toolCall?.rawInput;
  if (input && typeof input === 'object') {
    for (const key of ['file_path', 'filePath', 'path', 'target_file', 'targetPath', 'source', 'destination', 'target', 'old_path', 'new_path']) {
      add(input[key]);
    }
    if (Array.isArray(input.paths)) {
      for (const item of input.paths) add(item);
    }
    if (Array.isArray(input.files)) {
      for (const item of input.files) add(typeof item === 'string' ? item : item?.path);
    }
  }
  return [...new Set(paths)];
}

/** Strictly validates all paths in a workspace_write edit/delete/move fall inside cwd. */
export function isSafeWorkspaceEdit(toolCall, cwd) {
  const kind = String(toolCall?.kind ?? '').toLowerCase();
  if (!SAFE_WORKSPACE_EDIT_KINDS.has(kind) || typeof cwd !== 'string' || !cwd) return false;
  const paths = extractToolPaths(toolCall);
  if (paths.length === 0) return false;
  let rootReal;
  try { rootReal = realpathSync.native(path.resolve(cwd)); }
  catch { return false; }

  for (const candidate of paths) {
    if (/[\u0000-\u001f\u007f]/.test(candidate)) return false;
    const resolved = path.isAbsolute(candidate) ? path.resolve(candidate) : path.resolve(cwd, candidate);
    const relLexical = path.relative(path.resolve(cwd), resolved);
    if (relLexical.startsWith('..') || path.isAbsolute(relLexical) || isProtectedRepoPath(relLexical)) return false;
    const realCandidate = resolveRealAncestor(resolved);
    if (!realCandidate) return false;
    const relReal = path.relative(rootReal, realCandidate);
    if (relReal.startsWith('..') || path.isAbsolute(relReal) || isProtectedRepoPath(relReal)) return false;
    try {
      const stat = lstatSync(resolved);
      if (stat.isSymbolicLink()) return false;
    } catch { /* non-existent target inside existing ancestor is ok */ }
  }
  return true;
}

export function isChannelToolCall(toolCall, mcpNames) {
  if (!mcpNames || mcpNames.size === 0) return false;
  const candidates = [toolCall?._meta?.toolName, toolCall?.name, toolCall?.title].filter(v => typeof v === 'string' && v.trim());
  for (const raw of candidates) {
    const token = raw.trim().split(/[\s(]/, 1)[0];
    for (const serverName of mcpNames) {
      if (ownedToolBareName(token, serverName) !== null) return true;
    }
  }
  return false;
}

function acpKindToReceiverWork(kind) {
  switch (String(kind ?? '').toLowerCase()) {
    case 'execute': return 'command';
    case 'edit':
    case 'delete':
    case 'move': return 'edit';
    case 'read': return 'read';
    case 'search': return 'search';
    case 'fetch': return 'fetch';
    default: return 'tool';
  }
}

function acpKindToMetric(kind) {
  switch (String(kind ?? '').toLowerCase()) {
    case 'execute': return 'shell';
    case 'edit':
    case 'delete':
    case 'move': return 'file_write';
    case 'read': return 'file_read';
    case 'search': return 'search';
    case 'fetch': return 'network';
    default: return 'other';
  }
}

function nativeToolKind(name, kind) {
  switch (name?.toLowerCase()) {
    case 'task':
    case 'task_append':
    case 'task_query':
    case 'task_output':
    case 'task_stop': return 'delegate';
    case 'todowrite': return 'think';
    case 'glob':
    case 'grep': return 'search';
    default: return kind;
  }
}

function mapToolStatus(status) {
  switch (String(status ?? '').toLowerCase()) {
    case 'completed':
    case 'done': return 'completed';
    case 'failed':
    case 'error': return 'failed';
    case 'cancelled':
    case 'canceled': return 'cancelled';
    default: return 'running';
  }
}

function buildDiffChanges(update) {
  const contents = Array.isArray(update?.content) ? update.content : [];
  const changes = [];
  for (const item of contents) {
    if (item?.type === 'diff' && typeof item.path === 'string' && item.path.trim()) {
      const lines = typeof item.oldText === 'string' && typeof item.newText === 'string'
        ? countLineDiff(item.oldText, item.newText)
        : typeof item.newText === 'string'
          ? { added: countTextLines(item.newText), removed: 0 }
          : null;
      changes.push({ path: item.path.trim(), kind: item.oldText ? 'modified' : 'added', ...(lines ? { lines } : {}) });
    }
  }
  return changes;
}

export class NativeRuntime extends EventEmitter {
  acceptsImages = true;
  acceptsSteeringImages = false;
  inputSubmissionNotifications = true;
  promptTiming = true;
  // permissionMode is process-scoped. Each open session owns one ACP process.
  sessionPermissionModes = false;

  #idlePeer = null;
  #idleTimer = null;
  #warming = null;
  #retiring = null;
  #peers = new Set();
  #peerOptions = null;
  #injectedPeer = null;
  #store = null;
  #started = false;
  #shuttingDown = false;
  #entries = {};
  #liveActivityEnabled = true;
  #showThoughts = false;
  #instructionsFile = null;
  #threads = new Map();
  #contextHome = null;
  #resumeErrors = new Map();
  #threadHistory = new Set();
  #modelCatalog = [];
  #modelEntries = [];
  #effortValues = [];
  #defaultModelRaw = null;
  #defaultEffort = null;
  #probeProviders;
  #quotaCredential = null;
  #lastQuotaFailure = null;

  constructor(options = {}) {
    super();
    this.options = options;
    this.executable = options.executable ?? 'mcode';
    this.home = options.home ?? null;
    this.workspace = options.workspace ?? null;
    this.region = options.region ?? null;
    this.apiKeyEnv = options.apiKeyEnv === undefined ? 'MINIMAX_API_KEY' : options.apiKeyEnv;
    this.customEnvValues = options.customEnvValues && typeof options.customEnvValues === 'object' ? options.customEnvValues : {};
    this.scrubEnv = Array.isArray(options.scrubEnv)
      ? options.scrubEnv.filter(name => typeof name === 'string' && name.trim())
      : [];
    this.model = options.model ?? null;
    this.reasoningEffort = options.reasoningEffort ?? null;
    this.configuredModels = options.models ?? [];
    this.contextWindowTokens = options.contextWindowTokens === undefined ? DEFAULT_CONTEXT_WINDOW_TOKENS : options.contextWindowTokens;
    this.extensions = Array.isArray(options.extensions) ? options.extensions : [];
    this.attachmentReadRoots = Array.isArray(options.attachmentReadRoots) ? options.attachmentReadRoots : [];
    this.hubUrl = options.hubUrl ?? null;
    this.token = options.token ?? null;
    this.stateDir = options.stateDir ?? null;
    this.cacheDir = options.cacheDir ?? (this.stateDir ? path.join(this.stateDir, 'attachment-cache') : null);
    this.log = typeof options.log === 'function' || (options.log && typeof options.log.info === 'function') ? options.log : null;
    this.writeMcpConfig = options.writeMcpConfig !== false;
    this.verifyAuth = options.verifyAuth ?? !options.peer;
    this.#probeProviders = options.probeProviders;
    this.#injectedPeer = options.peer ?? null;
    this.agentInfo = null;
    this.capabilities = null;
    this.protocolVersion = null;
    this.extensionsMeta = null;
    this.redactor = secretRedactor(collectSecretValues({
      values: [
        this.token,
        ...(options.customSecretValues ?? []),
        ...(options.secretValues ?? []),
        ...this.scrubEnv.flatMap(name => [process.env[name], this.customEnvValues[name]]),
        this.apiKeyEnv ? process.env[this.apiKeyEnv] : null,
        this.apiKeyEnv ? this.customEnvValues[this.apiKeyEnv] : null,
      ],
      envs: [process.env, this.customEnvValues],
    }));
  }

  setStore(store) { this.#store = store; }

  setEntries(entries) {
    this.#entries = entries && typeof entries === 'object' ? entries : {};
    for (const thread of this.#threads.values()) this.#configureBackground(thread);
  }

  #configureBackground(thread) {
    if (this.#entries.receiver_work !== true || this.#entries.receiver_background_tasks !== true) {
      thread.background?.close();
      thread.background = null;
      return;
    }
    thread.background ??= new MiniMaxBackground({
      home: this.#contextHome, sessionId: thread.sessionId, pollMs: this.options.backgroundPollMs,
      emit: data => this.emit('background', data),
    });
  }

  configureLiveActivity({ enabled = true, showThoughts = false } = {}) {
    this.#liveActivityEnabled = Boolean(enabled);
    this.#showThoughts = showThoughts;
  }

  extensionsSupported() { return extensionsSupported(); }

  beginShutdown() {
    this.#shuttingDown = true;
    clearTimeout(this.#idleTimer);
    for (const thread of this.#threads.values()) {
      thread.background?.close();
      for (const cancelPending of thread.pendingApprovals) cancelPending('receiver_stopped');
    }
  }

  async start() {
    if (this.#started) return { name: this.agentInfo?.title ?? this.agentInfo?.name ?? 'MiniMax Code', version: this.agentInfo?.version ?? null };
    this.#shuttingDown = false;

    const mergedEnv = { ...process.env, ...this.customEnvValues };
    let resolvedHome = this.home;
    if (resolvedHome) {
      if (!this.#injectedPeer) resolvedHome = await ensureIsolatedHome(resolvedHome, mergedEnv);
      else await mkdir(resolvedHome, { recursive: true, mode: 0o700 });
    }
    this.#contextHome = resolvedHome;
    let includeApiKey = true;
    let effectiveRegion = this.region;
    if (resolvedHome && this.verifyAuth) {
      const preAuth = await readMinimaxAuthState(resolvedHome, mergedEnv);
      const activeOAuth = resolveActiveOAuthRegion(preAuth, this.region);
      const oauthActive = preAuth.modelSource !== 'minimax_api_key'
        && !preAuth.apiKeyEnvName
        && !preAuth.inlineKeyPresent
        && Boolean(activeOAuth);
      if (oauthActive) {
        includeApiKey = false;
        if (!normalizeRegion(this.region)) effectiveRegion = activeOAuth;
      }
    }
    const env = resolvedHome
      ? buildMcodeEnv({
          home: resolvedHome,
          baseEnv: mergedEnv,
          executable: this.executable,
          stateDir: this.stateDir,
          region: effectiveRegion,
          apiKeyEnv: this.apiKeyEnv,
          includeApiKey,
          scrubEnv: this.scrubEnv,
        })
      : mergedEnv;

    if (!this.#injectedPeer && this.writeMcpConfig && this.stateDir) {
      await mkdir(this.stateDir, { recursive: true, mode: 0o700 });
      this.#instructionsFile = path.join(this.stateDir, 'channel-instructions.txt');
      await writeFile(this.#instructionsFile, `${CHANNEL_INSTRUCTIONS}\n`, { mode: 0o600 });
      await chmod(this.#instructionsFile, 0o600).catch(() => {});
    }

    const spawnCwd = path.resolve(this.workspace || resolvedHome || process.cwd());
    if (!this.#injectedPeer) await mkdir(spawnCwd, { recursive: true, mode: 0o700 });

    this.#peerOptions = {
      executable: this.executable,
      args: ['acp', ...(this.#instructionsFile ? ['--append-system-prompt-file', this.#instructionsFile] : [])],
      cwd: spawnCwd, env, log: this.log, redactor: this.redactor,
    };

    try {
      // Checking a custom provider may launch a separate CLI. It can run
      // during initialize, but no session may start before both succeed.
      const [{ peer, init }, ready] = await Promise.all([
        this.#startPeer(this.#injectedPeer),
        this.verifyAuth && resolvedHome ? verifyAuthReady({
          home: resolvedHome,
          env,
          apiKeyEnv: this.apiKeyEnv,
          region: effectiveRegion,
          executable: this.executable,
          probeProviders: this.#probeProviders,
        }) : null,
      ]);
      this.protocolVersion = init.protocolVersion;
      this.agentInfo = init.agentInfo ?? { name: 'minimax-code', title: 'MiniMax Code', version: null };
      this.capabilities = init.agentCapabilities;
      this.extensionsMeta = init._meta?.['minimax-code/extensions'] ?? null;

      if (ready) {
        if (ready.method.startsWith('oauth:')) {
          this.#quotaCredential = { kind: 'oauth', home: resolvedHome, region: ready.method.slice('oauth:'.length) };
        } else if (['api_key', 'api_key_env'].includes(ready.method) && env.MINIMAX_API_KEY?.startsWith('sk-api-')) {
          this.#quotaCredential = { kind: 'wallet', apiKey: env.MINIMAX_API_KEY, home: resolvedHome, region: normalizeRegion(effectiveRegion) };
        }
      }

      await this.#prepareStandby(peer);
      this.#started = true;
      return {
        name: this.agentInfo.title ?? this.agentInfo.name ?? 'MiniMax Code',
        version: this.agentInfo.version ?? null,
      };
    } catch (error) {
      await this.stop().catch(() => {});
      throw error;
    }
  }

  // Loading the first session imports the model providers. Use the private
  // default cwd without project MCPs, and verify the process permission mode.
  async #prepareStandby(peer) {
    let probe;
    try {
      probe = await peer.request('session/new', { cwd: this.#peerOptions.cwd, mcpServers: [] }, { timeoutMs: SESSION_TIMEOUT_MS });
    } catch (error) {
      if (isAuthRpcError(error)) throw coded('MINIMAX_AUTH_REQUIRED', 'MiniMax Code authentication required.');
      throw error;
    }
    if (!probe?.sessionId) throw coded('ACP_REQUEST_FAILED', 'ACP probe returned no sessionId.');
    const modes = await this.#setNativePermissions(peer, probe.sessionId, probe, null);
    // Some older peers advertise no session/close. Their probe still supplies
    // valid capabilities but a dirty process cannot be used by another session.
    const closed = await peer.request('session/close', { sessionId: probe.sessionId }, { timeoutMs: 10_000 })
      .then(() => true, () => false);
    if (this.#shuttingDown || peer.closed || !this.#peers.has(peer)) throw coded('PEER_CLOSED', 'Standby closed.');
    if (!this.#started) {
      this.#refreshCatalog(probe.configOptions, probe.models);
      this.sessionPermissionModes = modes;
    }
    if (!closed) {
      await this.#releasePeer(peer);
      return;
    }
    this.#idlePeer = peer;
    this.#scheduleIdle(peer);
  }

  #scheduleIdle(peer) {
    clearTimeout(this.#idleTimer);
    this.#idleTimer = setTimeout(() => {
      if (this.#idlePeer !== peer) return;
      this.#idlePeer = null;
      this.#retiring = this.#releasePeer(peer)
        .catch(error => this.log?.warn?.('minimax-idle-stop-failed', { code: error?.code ?? 'UNKNOWN' }))
        .finally(() => { this.#retiring = null; });
    }, this.options.nativeIdleMs ?? NATIVE_STANDBY_MS);
    this.#idleTimer.unref();
  }

  // A project peer may have changed process-level permissions. Only a fresh
  // peer can be offered to another project, and only one is kept in reserve.
  async prewarm({ foreground = false } = {}) {
    if (foreground && this.#retiring) await this.#retiring;
    if (this.#warming) return this.#warming;
    if (!this.#started || this.#shuttingDown || this.#retiring) return;
    if (this.#idlePeer) {
      if (foreground) this.#scheduleIdle(this.#idlePeer);
      return;
    }
    // Allow one clean spare next to active branches only for new foreground demand.
    if ((!foreground && (this.#peers.size || this.#threads.size)) ||
      (this.#injectedPeer && !this.options.peerFactory)) return;
    this.#warming = this.#startPeer().then(async ({ peer }) => {
      try { await this.#prepareStandby(peer); }
      catch (error) { await this.#releasePeer(peer); throw error; }
    }).finally(() => { this.#warming = null; });
    return this.#warming;
  }

  async #startPeer(injected = null) {
    const peer = injected ?? this.options.peerFactory?.() ?? new AcpPeer(this.#peerOptions);
    this.#peers.add(peer);
    peer.onRequest = (method, params) => this.#handlePeerRequest(peer, method, params);
    peer.on('notification', evt => {
      if (this.#threads.get(evt.params?.sessionId)?.peer === peer) this.#handleNotification(evt);
    });
    peer.on('protocol-noise', info => {
      this.emit('protocol-noise', info);
      this.log?.warn?.('acp-protocol-noise', info);
    });
    peer.on('error', error => {
      this.log?.warn?.('acp-peer-error', { code: error?.code ?? 'ACP_PEER_ERROR' });
    });
    peer.on('exit', info => this.#handlePeerExit(peer, info));
    try {
      peer.start?.();
      const init = await peer.request('initialize', {
        protocolVersion: 1,
        clientCapabilities: { fs: { readTextFile: false, writeTextFile: false }, terminal: false },
        clientInfo: { name: 'harnesshub-minimax-code', version: '0.1.0' },
      }, { timeoutMs: INIT_TIMEOUT_MS });

      if (init?.protocolVersion !== 1) {
        throw coded('PROTOCOL_MISMATCH', `Unsupported ACP protocolVersion: ${init?.protocolVersion}`);
      }
      if (init?.agentCapabilities?.mcpCapabilities?.http !== true) {
        throw coded('MCP_HTTP_UNSUPPORTED', 'MiniMax Code did not advertise mcpCapabilities.http = true.');
      }

      return { peer, init };
    } catch (error) {
      await this.#releasePeer(peer);
      throw error;
    }
  }

  async #releasePeer(peer) {
    if (!this.#peers.delete(peer)) return;
    if (!peer.closed) await peer.shutdown();
  }

  async stop() {
    this.beginShutdown();
    this.#started = false;
    this.sessionPermissionModes = false;
    this.#quotaCredential = null;
    this.#lastQuotaFailure = null;
    const threads = [...this.#threads.values()];
    this.#threads.clear();
    for (const thread of threads) {
      if (thread.attachmentPermissionState) await unlink(thread.attachmentPermissionState).catch(() => {});
      if (thread.attachmentBindingFile) await unlink(thread.attachmentBindingFile).catch(() => {});
    }
    this.#idlePeer = null;
    this.#peerOptions = null;
    await Promise.all([...this.#peers].map(peer => this.#releasePeer(peer)));
    await Promise.allSettled([this.#warming, this.#retiring]);
    if (this.#instructionsFile) {
      await unlink(this.#instructionsFile).catch(() => {});
      this.#instructionsFile = null;
    }
  }

  async readQuotaSnapshot() {
    const credential = this.#quotaCredential;
    if (!credential) throw Object.assign(new Error('MINIMAX_QUOTA_UNSUPPORTED'), { code: 'unsupported' });
    const fetchImpl = this.options.quotaFetchImpl;
    try {
      const meters = credential.kind === 'oauth'
        ? await fetchMiniMaxCodingPlan({ ...credential, fetchImpl })
        : await fetchMiniMaxBalance({ ...credential, region: await resolvePaygRegion(credential.home, credential.region), fetchImpl });
      this.#lastQuotaFailure = null;
      return { observed_at: new Date().toISOString(), stale_after_seconds: 900, meters };
    } catch (error) {
      if (error?.quotaStage) {
        const failure = `${error.quotaStage}:${error.code}:${error.quotaReason ?? ''}`;
        if (failure !== this.#lastQuotaFailure) this.log?.warn?.('minimax-quota-refresh-failed', {
          stage: error.quotaStage, code: error.code, ...(error.quotaReason ? { reason: error.quotaReason } : {}),
        });
        this.#lastQuotaFailure = failure;
      }
      throw error;
    }
  }

  modelCatalog() {
    return this.#modelCatalog.map(item => ({
      model_id: item.model_id,
      display_name: item.display_name,
      ...(item.provider ? { provider: item.provider } : {}),
      reasoning_efforts: [...item.reasoning_efforts],
      ...(typeof item.current === 'boolean' ? { current: item.current } : {}),
    }));
  }

  readNativeModelDefault() {
    if (!this.#defaultModelRaw) return null;
    const match = this.#modelEntries.find(item => item.raw === this.#defaultModelRaw);
    if (!match) return null;
    return {
      model_id: match.catalogId,
      ...(match.provider ? { provider: match.provider } : {}),
      reasoning_effort: this.#defaultEffort ?? null,
    };
  }

  #refreshCatalog(configOptions, legacyModels = null) {
    const modelOpt = findConfigOption(configOptions, ['model']);
    const effortOpt = findConfigOption(configOptions, ['thinkingEffort', 'thought_level', 'reasoning_effort']);
    const efforts = optionList(effortOpt).map(item => item.value);
    if (efforts.length) this.#effortValues = efforts;
    if (typeof effortOpt?.currentValue === 'string') this.#defaultEffort = effortOpt.currentValue;
    if (typeof modelOpt?.currentValue === 'string') this.#defaultModelRaw = modelOpt.currentValue;

    const rawOptions = optionList(modelOpt);
    if (rawOptions.length === 0 && Array.isArray(legacyModels?.availableModels)) {
      for (const m of legacyModels.availableModels) {
        if (m?.modelId) rawOptions.push({ value: m.modelId, name: m.name ?? m.modelId });
      }
    }
    if (rawOptions.length === 0) return;

    const parsed = rawOptions.map(opt => {
      const info = parseMcodeModelValue(opt.value);
      const baseId = info.variant ? `${info.modelId}@${info.variant}` : info.modelId;
      return {
        raw: opt.value,
        name: opt.name || baseId,
        provider: info.provider,
        modelId: info.modelId,
        variant: info.variant,
        forcedThinking: opt._meta?.['minimax-code/model']?.thinking?.mode === 'forced_on',
        baseId,
      };
    });

    const baseCounts = new Map();
    for (const item of parsed) baseCounts.set(item.baseId, (baseCounts.get(item.baseId) ?? 0) + 1);

    const usedIds = new Set();
    this.#modelEntries = parsed.map(item => {
      let catalogId = item.baseId;
      if ((baseCounts.get(item.baseId) ?? 0) > 1 && item.provider && item.provider !== 'minimax') {
        catalogId = `${item.provider}/${item.baseId}`;
      }
      if (usedIds.has(catalogId)) {
        catalogId = item.provider ? `${item.provider}/${item.baseId}` : item.raw;
      }
      if (usedIds.has(catalogId)) catalogId = item.raw;
      usedIds.add(catalogId);
      return { ...item, catalogId };
    });

    this.#modelCatalog = this.#modelEntries.map(item => ({
      model_id: item.catalogId,
      display_name: item.name,
      provider: item.provider,
      reasoning_efforts: [...this.#effortValues],
      current: item.raw === this.#defaultModelRaw,
    }));
  }

  #resolveModelRaw(requestedModel, requestedProvider, configOptions, requestedEffort) {
    if (!requestedModel) return null;
    if (configOptions) this.#refreshCatalog(configOptions);
    const exactRaw = this.#modelEntries.find(item => item.raw === requestedModel);
    if (exactRaw) return exactRaw.raw;

    const matches = this.#modelEntries.filter(item => {
      if (requestedProvider && item.provider !== requestedProvider) return false;
      if (item.catalogId === requestedModel || item.baseId === requestedModel || item.modelId === requestedModel) return true;
      if (item.provider && `${item.provider}/${item.baseId}` === requestedModel) return true;
      if (item.provider && `${item.provider}/${item.modelId}` === requestedModel) return true;
      return false;
    });
    if (matches.length === 1) return matches[0].raw;
    // An unqualified managed model is not a request for the empty (non-thinking)
    // variant. mcode 0.8.2 advertises it first even when first-turn validation rejects it.
    const thinking = matches.find(item => item.provider === 'minimax' && item.variant === 'thinking'
      && (requestedModel === item.modelId || requestedModel === `${item.provider}/${item.modelId}`));
    if (thinking && requestedEffort !== 'off') return thinking.raw;
    const minimaxHit = matches.find(item => item.provider === 'minimax');
    if (minimaxHit) return minimaxHit.raw;
    if (matches.length > 0) return matches[0].raw;
    // 0.8.8 collapses forced-thinking variants into a single bare model. Keep
    // existing Hub selections and per-model windows without inventing a variant
    // on providers that do not explicitly guarantee thinking.
    if ((!requestedProvider || requestedProvider === 'minimax') && requestedModel.endsWith('@thinking')) {
      const legacy = requestedModel.replace(/^minimax\//, '').slice(0, -'@thinking'.length);
      return this.#modelEntries.find(item => item.provider === 'minimax' && item.forcedThinking
        && !item.variant && item.modelId === legacy)?.raw ?? null;
    }
    return null;
  }

  async #setNativePermissions(peer, sessionId, session, permissionMode) {
    // session/set_mode controls Plan. Only permissionMode changes the native tool policy.
    const option = processPermissionOption(session.configOptions);
    if (!option) {
      if (permissionMode != null || this.sessionPermissionModes) {
        throw coded('WORKSPACE_UNSUPPORTED', 'MiniMax Code did not confirm permissionMode.');
      }
      if (findConfigOption(session.configOptions, ['permissionMode']) || session.modes?.currentModeId !== 'default')
        throw coded('ACP_UNSUPPORTED', 'Unsupported MiniMax Code permission configuration.');
      return false;
    }
    const value = permissionMode === 'full_access' ? 'bypassPermissions' : 'default';
    const supportsFull = optionList(option).some(item => item.value === 'bypassPermissions');
    if (permissionMode && !supportsFull) throw coded('WORKSPACE_UNSUPPORTED', 'Missing MiniMax Code permission mode.');
    const result = await peer.request('session/set_config_option', {
      sessionId, configId: 'permissionMode', value,
    }, { timeoutMs: 10_000 });
    const confirmed = processPermissionOption(result?.configOptions);
    if (confirmed?.currentValue !== value
        || result?._meta?.['minimax-code/transition'] === 'next_prompt') {
      throw coded('WORKSPACE_UNSUPPORTED', 'MiniMax Code did not confirm the requested permission policy.');
    }
    session.configOptions = result.configOptions;
    return supportsFull && optionList(confirmed).some(item => item.value === 'bypassPermissions');
  }

  async #buildMcpServers({ cwd, attachment, route = null, extensions }) {
    if (!this.writeMcpConfig) {
      return { mcpServers: [], mcpNames: new Set(), attachmentPermissionState: null, attachmentBindingFile: null, attachmentBindingId: null };
    }
    const mcpServers = [];
    const mcpNames = new Set();

    if (this.hubUrl) {
      const headers = {};
      if (this.token) headers.Authorization = `Bearer ${this.token}`;
      if (modelMcpSurfaceEnabled(this.#entries)) headers[HUB_MCP_MODEL_HEADER] = '1';
      mcpServers.push(formatHttpMcpServer({
        name: 'harnesshub',
        url: resolveHubMcpUrl(this.hubUrl, this.#entries),
        headers,
      }));
      mcpNames.add('harnesshub');
    }

    let attachmentPermissionState = null;
    let attachmentBindingFile = null;
    const attachmentBindingId = randomUUID();

    if (this.stateDir && attachment?.projectId && attachment?.membershipId) {
      // Grant broader attachment access only after the native session confirms it.
      attachmentPermissionState = await createAttachmentPermissionState(this.stateDir, 'workspace_write');
      attachmentBindingFile = path.join(this.stateDir, 'attachment-bindings', `${attachmentBindingId}.json`);
      const localServer = await writeAntigravityAttachmentBinding(attachmentBindingFile, {
        baseUrl: this.hubUrl ?? '',
        token: this.token ?? '',
        projectId: attachment.projectId,
        membershipId: attachment.membershipId,
        workspace: cwd,
        stateDir: this.stateDir,
        cacheDir: this.cacheDir ?? path.join(this.stateDir, 'attachment-cache'),
        permissionMode: 'workspace_write',
        permissionStatePath: attachmentPermissionState,
        readRoots: this.attachmentReadRoots,
        harnessRoots: [this.home].filter(Boolean),
        routeContext: (route ?? attachment).localContext,
      });
      mcpServers.push(formatStdioMcpServer({
        name: localServer.name,
        command: localServer.command,
        args: localServer.args,
        env: [],
      }));
      mcpNames.add(localServer.name);
    }

    for (const extra of formatConfiguredExtensionServers(extensions)) {
      mcpServers.push(extra);
    }

    return { mcpServers, mcpNames, attachmentPermissionState, attachmentBindingFile, attachmentBindingId };
  }

  async open({ savedThreadId = null, cwd = null, settings = null, permissionMode = null, extensions = [], attachment = null, route = null } = {}) {
    if (!this.#started || this.#shuttingDown) throw coded('ACP_REQUEST_FAILED', 'Runtime has not been started.');
    if (permissionMode != null && (!this.sessionPermissionModes || !PERMISSION_MODES.has(permissionMode))) {
      throw coded('WORKSPACE_UNSUPPORTED', `MiniMax Code does not expose verified per-session permission modes (${permissionMode}).`);
    }
    const targetCwd = path.resolve(cwd || this.workspace || this.home || process.cwd());
    if (!this.#injectedPeer) await mkdir(targetCwd, { recursive: true, mode: 0o700 });

    const mcp = await this.#buildMcpServers({ cwd: targetCwd, attachment, route, extensions });
    // Losing a speculative warmup must not prevent a normal cold open.
    if (this.#retiring) await this.#retiring;
    if (this.#warming) await this.#warming.catch(() => {});
    clearTimeout(this.#idleTimer);
    let peer = this.#idlePeer;
    this.#idlePeer = null;
    try {
      if (this.#shuttingDown) throw coded('ACP_REQUEST_FAILED', 'Runtime is stopping.');
      peer ??= (await this.#startPeer()).peer;
      return await this.#openSession(peer, { mcp, targetCwd, permissionMode, savedThreadId, settings });
    } catch (error) {
      await this.#releasePeer(peer);
      if (mcp.attachmentPermissionState) await unlink(mcp.attachmentPermissionState).catch(() => {});
      if (mcp.attachmentBindingFile) await unlink(mcp.attachmentBindingFile).catch(() => {});
      throw error;
    }
  }

  async #openSession(peer, { mcp, targetCwd, permissionMode, savedThreadId, settings }) {
    let sessionId = null;
    let resumed = false;
    let resumeError = null;
    let opened = null;

    if (savedThreadId) {
      try {
        opened = await peer.request('session/resume', {
          sessionId: savedThreadId,
          cwd: targetCwd,
          mcpServers: mcp.mcpServers,
        }, { timeoutMs: SESSION_TIMEOUT_MS });
        sessionId = opened?.sessionId ?? savedThreadId;
        resumed = true;
      } catch (error) {
        if (isAuthRpcError(error)) throw coded('MINIMAX_AUTH_REQUIRED', 'MiniMax Code authentication required.');
        resumeError = acpResumeError(error) ?? 'session_unavailable';
      }
    }

    if (!opened) {
      try {
        opened = await peer.request('session/new', {
          cwd: targetCwd,
          mcpServers: mcp.mcpServers,
        }, { timeoutMs: SESSION_TIMEOUT_MS });
        sessionId = opened?.sessionId;
      } catch (error) {
        if (isAuthRpcError(error)) throw coded('MINIMAX_AUTH_REQUIRED', 'MiniMax Code authentication required.');
        throw coded('ACP_REQUEST_FAILED', this.redactor(error.message ?? 'Failed to create ACP session.'), {
          nativeStage: 'open', nativeMethod: 'session/new', nativeCode: error.rpcCode,
        });
      }
    }

    if (!sessionId) throw coded('ACP_REQUEST_FAILED', 'ACP session creation returned no sessionId.');

    await this.#setNativePermissions(peer, sessionId, opened, permissionMode);
    if (permissionMode === 'full_access') await setAttachmentPermissionMode(mcp.attachmentPermissionState, permissionMode);
    const localServerName = [...mcp.mcpNames].find(n => n !== 'harnesshub') ?? null;

    const restored = resumed ? await readRuntimeSnapshot(this.#contextHome, sessionId) : null;
    const thread = {
      peer, sessionId,
      cwd: targetCwd,
      permissionMode,
      permissionConfirmed: true,
      attachmentPermissionState: mcp.attachmentPermissionState,
      attachmentBindingFile: mcp.attachmentBindingFile,
      attachmentBindingId: mcp.attachmentBindingId,
      localServerName,
      mcpNames: mcp.mcpNames,
      configOptions: Array.isArray(opened.configOptions) ? opened.configOptions : [],
      models: opened.models,
      resumed,
      activeTurn: null,
      closed: false,
      cumulativeTotals: restored?.totals ?? null,
      lastContext: restored?.context ?? null,
      lastTurnId: null,
      pendingApprovals: new Set(),
      closedCleanup: false,
    };
    if (resumeError) this.#resumeErrors.set(sessionId, resumeError);
    if (resumed) this.#threadHistory.add(sessionId);

    this.#refreshCatalog(thread.configOptions, opened.models);
    // When Hub has no selection, apply the local initial model before choosing its window.
    await this.#applyThreadSettings(thread, settings ?? (!resumed && this.model ? { model: this.model } : null));
    await this.#applyContextWindow(thread);
    if (this.#threads.has(sessionId)) await this.close(sessionId, { keepNative: true });
    if (this.#shuttingDown || peer.closed || !this.#peers.has(peer)) throw coded('PEER_CLOSED', 'Session peer closed.');
    this.#threads.set(sessionId, thread);
    this.#configureBackground(thread);
    this.emit('metadata', { threadId: sessionId, ...this.getMetadata(sessionId) });
    return sessionId;
  }

  wasResumed(threadId) { return this.#threads.get(threadId)?.resumed === true; }
  resumeErrorFor(threadId) { return this.#resumeErrors.get(threadId) ?? null; }
  hasThreadHistory(threadId) { return this.#threadHistory.has(threadId); }
  getPermissionMode(threadId) {
    const thread = this.#threads.get(threadId);
    return thread?.permissionConfirmed ? thread.permissionMode : null;
  }

  getMetadata(threadId) {
    const thread = this.#threads.get(threadId);
    const opts = thread?.configOptions ?? [];
    const modelOpt = findConfigOption(opts, ['model']);
    const effortOpt = findConfigOption(opts, ['thinkingEffort', 'thought_level', 'reasoning_effort']);
    const rawModel = modelOpt?.currentValue ?? this.#defaultModelRaw ?? null;
    const matched = this.#modelEntries.find(item => item.raw === rawModel);
    const parsed = parseMcodeModelValue(rawModel ?? '');
    const model = optionList(modelOpt).find(option => option.value === rawModel)
      ?? thread?.models?.availableModels?.find(option => option.modelId === rawModel);
    const windowOption = findConfigOption(opts, ['contextWindow']);
    const contextWindow = Number(windowOption?.currentValue ?? model?._meta?.['minimax-code/model']?.contextLimit);
    return {
      model: matched?.catalogId ?? (parsed.modelId || null),
      modelProvider: matched?.provider ?? parsed.provider ?? null,
      reasoningEffort: effortOpt?.currentValue ?? this.#defaultEffort ?? null,
      ...(Number.isSafeInteger(contextWindow) && contextWindow > 0 ? { contextWindow } : {}),
      // The connector creates its insights after open() returns.
      ...(thread?.resumed && !thread.lastTurnId && (thread.lastContext || thread.cumulativeTotals)
        ? { usageSnapshot: usageSnapshot(thread) } : {}),
    };
  }

  async #applyThreadSettings(thread, settings) {
    if (!settings) return;
    const requestedModel = settings.model ?? this.model ?? null;
    const requestedProvider = settings.provider ?? settings.modelProvider ?? null;
    const requestedEffort = settings.reasoning_effort ?? settings.reasoningEffort ?? this.reasoningEffort ?? null;

    if (requestedModel) {
      const rawValue = this.#resolveModelRaw(requestedModel, requestedProvider, thread.configOptions, requestedEffort);
      if (!rawValue) {
        throw coded('ACP_REQUEST_FAILED', `Unsupported model ${requestedModel}.`, {
          nativeStage: 'model_apply', nativeMethod: 'session/set_config_option', nativeCode: -32602,
        });
      }
      const modelOpt = findConfigOption(thread.configOptions, ['model']);
      if (modelOpt && modelOpt.currentValue !== rawValue) {
        try {
          const updated = await thread.peer.request('session/set_config_option', {
            sessionId: thread.sessionId,
            configId: modelOpt.id,
            value: rawValue,
          }, { timeoutMs: 20_000 });
          if (Array.isArray(updated?.configOptions)) {
            thread.configOptions = updated.configOptions;
            this.#refreshCatalog(thread.configOptions);
          }
        } catch (error) {
          throw coded('ACP_REQUEST_FAILED', this.redactor(error.message ?? 'Model update failed.'), {
            nativeStage: 'model_apply', nativeMethod: 'session/set_config_option', nativeCode: error.rpcCode,
          });
        }
      }
    }

    if (requestedEffort) {
      const effortOpt = findConfigOption(thread.configOptions, ['thinkingEffort', 'thought_level', 'reasoning_effort']);
      const validEfforts = optionList(effortOpt).map(item => item.value);
      if (!effortOpt || !validEfforts.includes(requestedEffort)) {
        throw coded('ACP_REQUEST_FAILED', `Unsupported reasoning effort ${requestedEffort}.`, {
          nativeStage: 'model_apply', nativeMethod: 'session/set_config_option', nativeCode: -32602,
        });
      }
      if (effortOpt.currentValue !== requestedEffort) {
        try {
          const updated = await thread.peer.request('session/set_config_option', {
            sessionId: thread.sessionId,
            configId: effortOpt.id,
            value: requestedEffort,
          }, { timeoutMs: 20_000 });
          if (Array.isArray(updated?.configOptions)) {
            thread.configOptions = updated.configOptions;
            this.#refreshCatalog(thread.configOptions);
          }
        } catch (error) {
          throw coded('ACP_REQUEST_FAILED', this.redactor(error.message ?? 'Effort update failed.'), {
            nativeStage: 'model_apply', nativeMethod: 'session/set_config_option', nativeCode: error.rpcCode,
          });
        }
      }
    }
  }

  async #applyContextWindow(thread) {
    const option = findConfigOption(thread.configOptions, ['contextWindow']);
    if (!option) return;
    const raw = findConfigOption(thread.configOptions, ['model'])?.currentValue ?? this.#defaultModelRaw;
    const { model, modelProvider, reasoningEffort } = this.getMetadata(thread.sessionId);
    const candidates = this.configuredModels.filter(row => !row.provider || row.provider === modelProvider);
    const row = candidates.find(item => item.model_id === model && item.provider)
      ?? candidates.find(item => item.model_id === model)
      ?? candidates.find(item => raw && this.#resolveModelRaw(item.model_id, item.provider, null, reasoningEffort) === raw);
    const limit = row?.context_window_tokens === undefined ? this.contextWindowTokens : row.context_window_tokens;
    if (limit === null) return;
    const value = String(limit);
    if (option.currentValue === value || !optionList(option).some(item => item.value === value)) return;
    try {
      const updated = await thread.peer.request('session/set_config_option', {
        sessionId: thread.sessionId,
        configId: option.id,
        value,
      }, { timeoutMs: 20_000 });
      if (Array.isArray(updated?.configOptions)) thread.configOptions = updated.configOptions;
    } catch (error) {
      this.log?.warn?.('minimax-context-window-update-failed', { code: error.rpcCode ?? error.code ?? 'ACP_REQUEST_FAILED' });
    }
  }

  async reconfigure(threadId, settings = null, cwd = null, permissionMode = undefined) {
    const thread = this.#threads.get(threadId);
    if (!thread || thread.closed) throw coded('ACP_REQUEST_FAILED', 'Session not found.');
    if (cwd && path.resolve(cwd) !== thread.cwd) throw coded('REOPEN_REQUIRED', 'Workspace path changed.');
    if (permissionMode !== undefined && permissionMode !== null) {
      await this.setPermissionMode(threadId, permissionMode);
    }
    await this.#applyThreadSettings(thread, settings);
    await this.#applyContextWindow(thread);
    this.emit('metadata', { threadId, ...this.getMetadata(threadId) });
    return threadId;
  }

  async setPermissionMode(threadId, permissionMode) {
    const thread = this.#threads.get(threadId);
    if (!thread || thread.closed) throw coded('ACP_REQUEST_FAILED', 'Session not found.');
    if (!this.sessionPermissionModes || !PERMISSION_MODES.has(permissionMode)) {
      throw coded('WORKSPACE_UNSUPPORTED', 'Unsupported MiniMax Code permission mode.', {
        actualPermissionMode: thread.permissionMode,
      });
    }
    thread.permissionConfirmed = false;
    for (const cancel of thread.pendingApprovals) cancel('permission_mode_changed');
    const current = () => !this.#shuttingDown && !thread.closed && this.#threads.get(threadId) === thread;
    try {
      await setAttachmentPermissionMode(thread.attachmentPermissionState, 'workspace_write');
      await this.#setNativePermissions(thread.peer, threadId, thread, permissionMode);
      if (!current()) throw coded('WORKSPACE_UNSUPPORTED', 'Session no longer active.');
      if (permissionMode === 'full_access') await setAttachmentPermissionMode(thread.attachmentPermissionState, permissionMode);
      if (!current()) {
        if (thread.attachmentPermissionState) await unlink(thread.attachmentPermissionState).catch(() => {});
        throw coded('WORKSPACE_UNSUPPORTED', 'Session no longer active.');
      }
    } catch (error) {
      throw coded('PERMISSION_MODE_UNCONFIRMED', 'MiniMax Code permission change was not confirmed.', {
        actualPermissionMode: null, cause: error,
      });
    }
    thread.permissionConfirmed = true;
    thread.permissionMode = permissionMode;
    return { state: 'applied', permissionMode };
  }

  async prompt(threadId, promptText, { onInputSubmitted = null, onTiming = null, beforeInput = null, images = [] } = {}) {
    const thread = this.#threads.get(threadId);
    if (!thread || thread.closed) throw coded('ACP_REQUEST_FAILED', 'Session not available.');
    if (!thread.permissionConfirmed) throw coded('PERMISSION_MODE_UNCONFIRMED', 'MiniMax Code permission change was not confirmed.');
    if (thread.activeTurn) throw coded('ACP_REQUEST_FAILED', 'Session already has an active turn.');
    if (thread.peer.closed) throw coded('ACP_REQUEST_FAILED', 'ACP peer is closed.');

    const blocks = [{ type: 'text', text: String(promptText ?? '') }];
    for (const img of Array.isArray(images) ? images : []) {
      const mimeType = img?.mimeType ?? img?.mediaType;
      if (typeof img?.data === 'string' && ALLOWED_IMAGE_MIMES.has(mimeType)) {
        blocks.push({ type: 'image', data: img.data, mimeType });
      }
    }

    const turnId = `mcode-turn-${randomUUID()}`;
    const timing = startPromptTiming(onTiming);
    let resolveDone;
    const donePromise = new Promise(resolve => { resolveDone = resolve; });
    const turn = {
      turnId,
      timing,
      startedAt: Date.now(),
      steerable: false,
      steering: false,
      stopping: false,
      liveSeq: 0,
      replyActivityId: 'reply-main',
      replyStarted: false,
      thought: null,
      thoughtSequence: 0,
      waiting: true,
      replyStream: new StreamingText(),
      thoughtStream: new StreamingText(),
      tools: new Map(),
      done: donePromise,
      resolveDone,
    };
    thread.activeTurn = turn;

    let status = 'failed';
    let stopReason = null;
    let submitted = false;
    try {
      if (typeof beforeInput === 'function') await beforeInput();
      if (typeof onInputSubmitted === 'function') await onInputSubmitted();
      if (turn.stopping || thread.closed || this.#shuttingDown) {
        status = 'interrupted';
        throw coded('NATIVE_INPUT_CANCELLED', 'MiniMax input cancelled before submission.', { nativeInputNotSubmitted: true });
      }
      submitted = true;
      thread.lastTurnId = turnId;
      this.emit('native-turn-started', { threadId, turnId });
      this.#emitLive(threadId, turn, { type: 'start', activity_id: 'waiting-main', kind: 'waiting' });
      // The agent can admit a supplement while the first model response is still in flight.
      turn.steerable = true;
      const baseline = thread.cumulativeTotals;
      const stopWatching = this.#watchUsage(thread, turn);
      let response;
      try {
        response = await thread.peer.request('session/prompt', {
          sessionId: threadId,
          prompt: blocks,
        }, { timeoutMs: 0 });
      } finally {
        stopWatching();
      }
      turn.steerable = false;
      stopReason = response?.stopReason ?? 'end_turn';
      status = stopReason === 'cancelled' ? 'interrupted' : stopReason === 'refusal' ? 'failed' : 'completed';
      this.#finishActiveTurnStreams(threadId, turn, status);

      const metaTurn = response?._meta?.['minimax-code/turn'];
      const modelOption = findConfigOption(thread.configOptions, ['model']);
      const nativeModel = parseMcodeModelValue(modelOption?.currentValue ?? this.#defaultModelRaw).modelId;
      if (typeof metaTurn?.model === 'string' && metaTurn.model && metaTurn.model !== nativeModel
        && metaTurn.model !== this.getMetadata(threadId).model) {
        this.emit('model-rerouted', { threadId, turnId, model: metaTurn.model });
      }
      const settled = response?.usage && this.#emitTurnUsage(thread, baseline, response.usage, metaTurn);
      this.#threadHistory.add(threadId);
      timing?.finish(status);
      await thread.background?.endTurn(turnId);
      this.emit('native-turn-completed', { threadId, turnId, status });
      if (status === 'completed') {
        const snapshot = await readRuntimeSnapshot(this.#contextHome, threadId, turn.startedAt,
          { includeTotals: !settled || metaTurn?.usageIncomplete === true });
        if (snapshot && !thread.closed) this.#applySnapshot(thread, snapshot);
      }
      return { status, stopReason, text: turn.replyStream.value };
    } catch (error) {
      if (!submitted) throw error;
      turn.steerable = false;
      this.#finishActiveTurnStreams(threadId, turn, 'failed');
      timing?.finish('failed');
      await thread.background?.endTurn(turnId);
      this.emit('native-turn-completed', { threadId, turnId, status: 'failed' });
      if (isAuthRpcError(error)) {
        throw coded('MINIMAX_AUTH_REQUIRED', 'MiniMax Code authentication required.');
      }
      throw coded('ACP_REQUEST_FAILED', this.redactor(error.message ?? 'Prompt failed'), {
        rpcCode: error.rpcCode,
        nativeCode: error.rpcCode,
        nativeStage: 'native_prompt',
        ...([error.message, error.rpcData?.details].includes('Invalid model reasoning')
          ? { nativeReason: 'invalid_model_reasoning' } : {}),
      });
    } finally {
      timing?.close();
      for (const cancelPending of thread.pendingApprovals) cancelPending('turn_ended');
      if (thread.activeTurn === turn) thread.activeTurn = null;
      resolveDone?.(status === 'interrupted' ? 'interrupted' : status);
    }
  }

  get steeringUnsupported() {
    return this.extensionsMeta?.version !== 1 || !Array.isArray(this.extensionsMeta?.methods)
      || !this.extensionsMeta.methods.includes(STEER_METHOD);
  }

  steerTarget(threadId) {
    const thread = this.#threads.get(threadId);
    const turn = thread?.activeTurn;
    if (!this.#started || this.#shuttingDown || !thread?.permissionConfirmed || thread.peer.closed || this.steeringUnsupported
      || thread?.closed || !turn?.steerable || turn.stopping || turn.steering || thread.pendingApprovals.size) return null;
    return turn.turnId;
  }

  async steer(threadId, turnId, text, { eventId } = {}) {
    if (!turnId || this.steerTarget(threadId) !== turnId || typeof text !== 'string' || !text.trim()) return false;
    const { peer, activeTurn: turn } = this.#threads.get(threadId);
    turn.steering = true;
    try {
      const receipt = await peer.request(STEER_METHOD, {
        sessionId: threadId, text, ...(eventId ? { clientRequestId: eventId } : {}),
      }, { timeoutMs: 10_000 });
      if (receipt?.mode === 'steered' && typeof receipt.turnId === 'string' && receipt.turnId) return true;
    } catch (error) {
      if (error?.rpcCode === -32602 && error.message === 'Steering requires an admitted, active ACP prompt Turn for this Session.') {
        throw coded('STEER_NOT_READY', 'MiniMax Code is still opening the active turn.');
      }
      if (error?.rpcCode === -32601 || (error?.rpcCode === -32602 && error.message === 'The active ACP prompt Turn changed before steering was admitted.')
        || ['prompt-turn-stopping', 'prompt-turn-settling'].includes(error?.rpcData?.reason)) return false;
    } finally {
      turn.steering = false;
    }
    throw coded('STEER_UNCONFIRMED', 'MiniMax Code did not confirm delivery of the new message.');
  }

  async cancel(threadId) {
    const thread = this.#threads.get(threadId);
    if (!thread || thread.closed || !thread.activeTurn) return 'already_finished';
    const turn = thread.activeTurn;
    turn.stopping = true;
    for (const cancelPending of thread.pendingApprovals) cancelPending('user_stop');
    thread.peer.notify('session/cancel', { sessionId: threadId });
    try {
      const outcome = await confirmNativeCompletion(turn.done, 30_000);
      return outcome === 'interrupted' || outcome === 'completed' ? 'interrupted' : 'failed';
    } catch {
      return 'failed';
    }
  }

  async close(threadId, { keepNative = false } = {}) {
    const thread = this.#threads.get(threadId);
    if (!thread) return;
    thread.closed = true;
    thread.background?.close();
    for (const cancelPending of thread.pendingApprovals) cancelPending('session_closed');
    if (!thread.peer.closed && !keepNative) {
      await thread.peer.request('session/close', { sessionId: threadId }, { timeoutMs: 10_000 }).catch(() => {});
    }
    this.#threads.delete(threadId);
    await this.#releasePeer(thread.peer);
    if (thread.attachmentPermissionState) await unlink(thread.attachmentPermissionState).catch(() => {});
    if (thread.attachmentBindingFile) await unlink(thread.attachmentBindingFile).catch(() => {});
  }

  #emitLive(threadId, turn, payload) {
    if (!this.#liveActivityEnabled) return;
    turn.liveSeq += 1;
    this.emit('work', {
      type: 'live',
      threadId,
      turnId: turn.turnId,
      event: { version: 1, execution_id: turn.turnId, sequence: turn.liveSeq, ...payload },
    });
  }

  #finishActiveTurnStreams(threadId, turn, status) {
    const liveStatus = status === 'interrupted' ? 'cancelled' : status;
    this.#finishWaiting(threadId, turn, liveStatus);
    this.#finishThought(threadId, turn, liveStatus);
    if (turn.replyStarted) {
      this.#emitLive(threadId, turn, { type: 'complete', activity_id: turn.replyActivityId, status: liveStatus });
    }
    this.#emitLive(threadId, turn, { type: 'end', status: liveStatus });
  }

  #finishWaiting(threadId, turn, status = 'completed') {
    if (!turn.waiting) return;
    turn.waiting = false;
    this.#emitLive(threadId, turn, { type: 'complete', activity_id: 'waiting-main', status });
  }

  #finishThought(threadId, turn, status = 'completed') {
    if (!turn.thought) return;
    this.#emitLive(threadId, turn, {
      type: 'complete', activity_id: turn.thought.id, text: turn.thoughtStream.value, status,
    });
    turn.thought = null;
    turn.thoughtStream.clear();
  }

  #watchUsage(thread, turn) {
    // ACP can stay silent about usage for the entire tool loop. Read persisted
    // calls only while this prompt is pending, and discard any late read.
    const interval = this.options.usagePollMs ?? 2000;
    let previousCall = null;
    const refresh = async () => {
      const includeCall = this.#entries.receiver_output_throughput === true && this.#entries.receiver_output_throughput_call === true;
      const snapshot = await readRuntimeSnapshot(this.#contextHome, thread.sessionId, turn.startedAt, { includeCall });
      if (!timer || thread.closed || this.#shuttingDown) return;
      if (snapshot) {
        const changed = !isDeepStrictEqual(previousCall, snapshot.call);
        this.#applySnapshot(thread, snapshot, changed ? snapshot.call : undefined);
        previousCall = snapshot.call;
      }
      timer = setTimeout(refresh, interval).unref();
    };
    let timer = setTimeout(refresh, interval).unref();
    return () => { clearTimeout(timer); timer = null; };
  }

  #applySnapshot(thread, { totals, context }, decodeCall) {
    const next = totals ?? thread.cumulativeTotals;
    const latest = context ?? thread.lastContext;
    if (decodeCall === undefined && isDeepStrictEqual(next, thread.cumulativeTotals) && isDeepStrictEqual(latest, thread.lastContext)) return;
    thread.cumulativeTotals = next;
    thread.lastContext = latest;
    this.emit('usage', { ...usageSnapshot(thread), decodeCall, runtimeRefresh: true,
      fromSessionStart: !thread.resumed && !this.#threadHistory.has(thread.sessionId) });
  }

  #updateContext(thread, { used, size, source }) {
    const previous = thread.lastContext;
    used ??= previous?.used ?? null;
    size ??= previous?.size ?? null;
    if (previous?.used === used && previous?.size === size) return;
    this.#applySnapshot(thread, { context: { used, size, breakdown: null, source } });
  }

  #emitTurnUsage(thread, baseline, rawUsage, metaTurn = null) {
    const uncached = Number.isSafeInteger(rawUsage.inputTokens) && rawUsage.inputTokens >= 0 ? rawUsage.inputTokens : null;
    const cachedRead = Number.isSafeInteger(rawUsage.cachedReadTokens) && rawUsage.cachedReadTokens >= 0 ? rawUsage.cachedReadTokens : 0;
    const cachedWrite = Number.isSafeInteger(rawUsage.cachedWriteTokens) && rawUsage.cachedWriteTokens >= 0 ? rawUsage.cachedWriteTokens : 0;
    const output = Number.isSafeInteger(rawUsage.outputTokens) && rawUsage.outputTokens >= 0 ? rawUsage.outputTokens : null;
    const thought = Number.isSafeInteger(rawUsage.thoughtTokens) && rawUsage.thoughtTokens >= 0 ? rawUsage.thoughtTokens : null;
    if (uncached === null || output === null) return;

    const inclusiveInput = uncached + cachedRead + cachedWrite;
    const turnUsage = {
      inputTokens: inclusiveInput,
      outputTokens: output,
      cachedInputTokens: cachedRead,
      cacheWriteInputTokens: cachedWrite,
      ...(thought !== null ? { reasoningOutputTokens: thought } : {}),
    };
    // The ACP result covers the whole prompt, including calls already seen by the poller.
    const prev = baseline ?? {
      inputTokens: 0, outputTokens: 0, cachedInputTokens: 0, cacheWriteInputTokens: 0, reasoningOutputTokens: 0,
    };
    thread.cumulativeTotals = {
      inputTokens: prev.inputTokens + inclusiveInput,
      outputTokens: prev.outputTokens + output,
      cachedInputTokens: prev.cachedInputTokens + cachedRead,
      cacheWriteInputTokens: prev.cacheWriteInputTokens + cachedWrite,
      reasoningOutputTokens: prev.reasoningOutputTokens + (thought ?? 0),
    };
    const durationApiMs = Number.isSafeInteger(metaTurn?.durationMs) && metaTurn.durationMs > 0 ? metaTurn.durationMs : undefined;
    this.emit('usage', {
      ...usageSnapshot(thread),
      turnUsage,
      ...(durationApiMs ? { durationApiMs, resultOutputTokens: output, turnOutputTokens: output } : {}),
    });
    return true;
  }

  #handleNotification({ method, params }) {
    if (method !== 'session/update' || !params?.sessionId) return;
    const thread = this.#threads.get(params.sessionId);
    if (!thread || thread.closed) return;
    const update = params.update;
    if (!update || typeof update !== 'object') return;
    const now = Date.now();
    const tick = performance.now();
    const turn = thread.activeTurn;

    if (turn) {
      // ACP session/updates include input echoes, usage and context-only frames;
      // only a meaningful progress frame is evidence that native work started.
      const progressKind = acpPromptProgressKind(update);
      if (progressKind) {
          this.#finishWaiting(thread.sessionId, turn);
        turn.timing?.accept();
        turn.timing?.progress(progressKind, tick);
      }
    }

    switch (update.sessionUpdate) {
      case 'agent_message_chunk': {
        if (!turn || update.content?.type !== 'text' || typeof update.content.text !== 'string') break;
        const safeText = this.redactor(update.content.text);
        if (!safeText) break;
        this.#finishThought(thread.sessionId, turn);
        if (!turn.replyStarted) {
          turn.replyStarted = true;
          this.#emitLive(thread.sessionId, turn, { type: 'start', activity_id: turn.replyActivityId, kind: 'reply' });
        }
        turn.replyStream.append(safeText);
        break;
      }
      case 'agent_thought_chunk': {
        const visible = typeof this.#showThoughts === 'function' ? this.#showThoughts(thread.sessionId) : this.#showThoughts === true;
        if (!turn || !this.#liveActivityEnabled || !visible || update.content?.type !== 'text' || typeof update.content.text !== 'string') break;
        const safeText = this.redactor(update.content.text);
        if (!safeText) break;
        const messageId = typeof update.messageId === 'string' ? update.messageId : null;
        if (messageId && turn.thought?.messageId && turn.thought.messageId !== messageId) this.#finishThought(thread.sessionId, turn);
        if (!turn.thought) {
          turn.thought = { id: `thought-${++turn.thoughtSequence}`, messageId };
          this.#emitLive(thread.sessionId, turn, { type: 'start', activity_id: turn.thought.id, kind: 'thought' });
        }
        turn.thought.messageId ??= messageId;
        const merged = turn.thoughtStream.append(safeText);
        this.#emitLive(thread.sessionId, turn, { type: 'update', activity_id: turn.thought.id, text: merged });
        break;
      }
      case 'plan': {
        const plan = projectAcpPlan(update);
        if (plan && turn) {
          this.#finishThought(thread.sessionId, turn);
          this.emit('work', { type: 'plan', threadId: thread.sessionId, turnId: turn.turnId, plan, at: now });
        }
        break;
      }
      case 'tool_call':
      case 'tool_call_update': {
        this.#projectToolCall(thread, turn, update, now, tick);
        break;
      }
      case 'config_option_update': {
        if (Array.isArray(update.configOptions)) {
          thread.configOptions = update.configOptions;
          this.#refreshCatalog(thread.configOptions);
          this.emit('metadata', { threadId: thread.sessionId, ...this.getMetadata(thread.sessionId) });
        }
        break;
      }
      case 'usage_update': {
        const used = Number.isSafeInteger(update.used) && update.used >= 0 ? update.used : null;
        const size = Number.isSafeInteger(update.size) && update.size > 0 ? update.size : null;
        if (used !== null || size !== null) this.#updateContext(thread, { used, size, source: 'minimax-code.acp.usage_update' });
        break;
      }
      default:
        break;
    }
  }

  #projectToolCall(thread, turn, update, now, tick) {
    const id = typeof update.toolCallId === 'string' ? update.toolCallId : null;
    if (!id) return;
    let tracked = turn?.tools.get(id);
    const rawName = update.name ?? update._meta?.toolName ?? update.title;
    const name = cleanSingleLine(rawName, 280);
    const nativeKind = nativeToolKind(name, update.kind);
    const status = update.status === undefined ? undefined : mapToolStatus(update.status);
    const terminal = status === 'completed' || status === 'failed' || status === 'cancelled';
    const taskDescription = (name || tracked?.name)?.toLowerCase() === 'task'
      ? cleanSingleLine(this.redactor(update.rawInput?.description), 160) : '';
    const displayName = cleanSingleLine(this.redactor(update.title), 280) || cleanSingleLine(this.redactor(rawName), 280);
    const title = taskDescription ? cleanSingleLine(`${displayName || 'task'} · ${taskDescription}`, 280) : displayName;
    const command = typeof update.rawInput?.command === 'string' ? this.redactor(update.rawInput.command).slice(0, 4000) : null;
    const paths = extractToolPaths(update);
    const changes = buildDiffChanges(update);

    if (!tracked && turn) {
      this.#finishThought(thread.sessionId, turn);
      const metricKind = nativeKind === 'delegate' ? 'delegate' : acpKindToMetric(nativeKind);
      tracked = { startedTick: terminal ? null : tick, metricKind, name, completed: false, plan: null };
      turn.tools.set(id, tracked);
      this.emit('metric-item', {
        threadId: thread.sessionId, turnId: turn.turnId, itemId: id, phase: 'started',
        kind: metricKind, receivedAt: new Date(now).toISOString(), receivedTick: tick,
      });
    }

    const durationMs = terminal && tracked?.startedTick != null ? Math.max(0, Math.round(tick - tracked.startedTick)) : undefined;
    if (tracked && terminal && !tracked.completed) {
      tracked.completed = true;
      this.emit('metric-item', {
        threadId: thread.sessionId, turnId: turn.turnId, itemId: id, phase: 'completed',
        kind: tracked.metricKind, status, durationMs, receivedAt: new Date(now).toISOString(), receivedTick: tick,
      });
    }

    if (tracked) {
      thread.background?.observe(turn, tracked, tracked.name || name, update, now);
      const plan = projectTodoWrite(update, name || tracked.name);
      if (plan) tracked.plan = plan;
      if (status === 'completed' && tracked.plan) {
        this.emit('work', { type: 'plan', threadId: thread.sessionId, turnId: turn.turnId, plan: tracked.plan, at: now });
        tracked.plan = null;
      }
    }

    const exitCode = update.rawOutput?.exit_code ?? update.rawOutput?.exitCode;

    this.emit('work', {
      type: 'item',
      threadId: thread.sessionId,
      turnId: turn?.turnId,
      phase: terminal ? 'completed' : 'started',
      at: now,
      item: {
        id,
        // ACP updates are patches. The end frame often contains only id and status.
        ...(nativeKind !== undefined ? { kind: acpKindToReceiverWork(nativeKind) } : {}),
        ...(title ? { title } : {}),
        ...(command ? { command } : {}),
        ...(status !== undefined ? { status } : {}),
        ...(Number.isSafeInteger(exitCode) ? { exitCode } : {}),
        ...(durationMs !== undefined ? { durationMs } : {}),
        ...(paths.length ? { paths: paths.slice(0, 20) } : {}),
        ...(changes.length ? { changes } : {}),
      },
    });
  }

  async #handlePeerRequest(originPeer, method, params) {
    if (method === 'session/request_permission') return this.#handlePermissionRequest(originPeer, params);
    throw Object.assign(new Error(`Unsupported client RPC: ${method}`), { rpcCode: -32601 });
  }

  async #handlePermissionRequest(originPeer, params = {}) {
    const options = Array.isArray(params.options) ? params.options : [];
    const allowOnceId = options.find(opt => opt?.kind === 'allow_once')?.optionId ?? null;
    const rejectOnceId = options.find(opt => opt?.kind === 'reject_once')?.optionId
      ?? options.find(opt => opt?.kind === 'reject_always')?.optionId
      ?? null;
    const cancelOutcome = { outcome: { outcome: 'cancelled' } };
    const rejectOutcome = rejectOnceId ? { outcome: { outcome: 'selected', optionId: rejectOnceId } } : cancelOutcome;

    if (!allowOnceId || this.#shuttingDown) return cancelOutcome;
    const thread = this.#threads.get(params.sessionId);
    if (thread?.peer !== originPeer || thread.closed || !thread.permissionConfirmed) return rejectOutcome;

    const toolCall = params.toolCall ?? {};
    // Require an active owned turn before deciding or forwarding any permission request.
    const activeTurn = thread.activeTurn;
    if (!activeTurn || activeTurn.stopping) return rejectOutcome;

    // MiniMax also sends questionnaires via request_permission with one allow_once per answer.
    if (options.filter(option => option?.kind === 'allow_once').length !== 1) return cancelOutcome;

    if (isChannelToolCall(toolCall, thread.mcpNames)) {
      return { outcome: { outcome: 'selected', optionId: allowOnceId } };
    }
    // Native policy already permits workspace edits. Do not synthesize approvals for
    // additional requests: mcode may cache an allow_once decision for the directory.
    // Wait for Hub approval card with strict one-time decision (`allow_once` / `reject_once` only).
    const kind = String(toolCall.kind ?? '').toLowerCase();
    const receiverKind = SAFE_WORKSPACE_EDIT_KINDS.has(kind) ? 'file_change' : 'command';
    const command = typeof toolCall.rawInput?.command === 'string' ? this.redactor(toolCall.rawInput.command) : null;
    const paths = extractToolPaths(toolCall);
    const title = cleanSingleLine(this.redactor(toolCall.title ?? toolCall._meta?.toolName ?? kind ?? 'Tool'), 200);
    const summaryRaw = command ? `${title || 'Shell command'}: ${command}` : paths.length ? `${title || 'File change'}: ${paths[0]}` : (title || 'Tool execution');
    const summary = cleanSingleLine(summaryRaw, 290) || 'MiniMax Code tool request';
    const scope = cleanSingleLine(paths.slice(0, 3).join(', ') || thread.cwd || '', 190) || null;
    const nativeRef = cleanSingleLine(String(toolCall.toolCallId ?? randomUUID()), 120);
    const turnId = activeTurn.turnId;
    const fingerprint = createHash('sha256').update(JSON.stringify({
      threadId: thread.sessionId, turnId, nativeRef, receiverKind, command, paths,
    })).digest('hex');

    if (this.listenerCount('approval') === 0) return rejectOutcome;

    let settled = false;
    const isCurrent = () => (
      !settled && !this.#shuttingDown
      && !originPeer.closed
      && !thread.closed
      && this.#threads.get(thread.sessionId) === thread
      && thread.activeTurn?.turnId === turnId
    );
    if (!isCurrent()) return cancelOutcome;

    return new Promise(resolve => {
      const finish = (decision, _details) => {
        if (settled) return false;
        if (decision === 'accept' && !isCurrent()) {
          settled = true;
          thread.pendingApprovals.delete(onCancel);
          resolve(cancelOutcome);
          return false;
        }
        settled = true;
        thread.pendingApprovals.delete(onCancel);
        if (decision === 'accept') resolve({ outcome: { outcome: 'selected', optionId: allowOnceId } });
        else if (decision === 'decline') resolve(rejectOutcome);
        else resolve(cancelOutcome);
        return true;
      };
      const onCancel = reason => finish('cancel', { reason });
      thread.pendingApprovals.add(onCancel);

      this.emit('approval', {
        threadId: thread.sessionId,
        turnId,
        toolCallId: toolCall.toolCallId ?? nativeRef,
        callId: toolCall.toolCallId ?? nativeRef,
        nativeRef,
        kind: receiverKind,
        toolName: cleanSingleLine(String(toolCall._meta?.toolName ?? toolCall.name ?? title), 120),
        title,
        command,
        target: paths[0] ?? null,
        cwd: thread.cwd,
        cwdDisplay: thread.cwd,
        description: summary,
        decisions: ['accept', 'decline'],
        review: {
          summary,
          scope,
          parametersSummary: null,
          fingerprint,
        },
        isCurrent,
        respond: finish,
      });
    });
  }

  #handlePeerExit(peer, info) {
    if (!this.#peers.delete(peer) || this.#shuttingDown) return;
    if (this.#idlePeer === peer) {
      // Losing an unassigned standby does not invalidate the receiver lease.
      clearTimeout(this.#idleTimer);
      this.#idlePeer = null;
      return;
    }
    for (const [threadId, thread] of this.#threads) {
      if (thread.peer !== peer || thread.closed) continue;
      void this.close(threadId, { keepNative: true });
      this.emit('session-lost', { threadId });
    }
  }
}
