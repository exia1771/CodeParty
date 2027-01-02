// Shared receiver orchestration. Native answers are never copied to the Hub:
// each Harness publishes through its own authenticated Hub MCP connection.
import { createHash, randomUUID } from 'node:crypto';
import { existsSync } from 'node:fs';
import { open, readFile, writeFile, unlink } from 'node:fs/promises';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { normalizeHubUrl } from './hub-auth-scope.mjs';
import { isLockOwnerAlive } from './lock-owner.mjs';
import { msg } from './locale.mjs';
import { modelMcpSurfaceEnabled } from './hub-mcp.mjs';
import { HubClient } from './hub/http.mjs';
import { loadActionOutputs, settleActionOutputs, loadBranchContext, loadMessage, loadProposal, loadInteraction, loadExecutionApproval, loadMessageImages, MESSAGE_IMAGE_REASONS } from './hub/messages.mjs';
import { branchesEnabled, branchReceipt, branchSessionsOf, codexResumeError, confirmedWorkspaceReceipt, lostSessionReceipt,
  matchingBranchReceipt, nativeHistoryFields, reportedReceipt, resumeCandidate, sameReceiptGeneration,
  withBranchSession, workspaceBranch } from './branch-sessions.mjs';
import { Store } from './store.mjs';
import { actionIdOf, directedMessagePrompt, proposalDecisionPrompt, interactionAnswerPrompt, executionApprovalPrompt,
  unpublishedReplyPrompt, isPeerHandoff, peerHandoffRule, peerHandoffReviewPrompt, backgroundTaskWakePrompt, attachmentLines, personaLines } from './prompts.mjs';
import { ambientRecipientsOf, messageDelivery } from './group-notifications.mjs';
import { isolatedProposalDecision, taskConversationAllowed, taskHistoryPending, taskProjectsQuery } from './task-conversations.mjs';
import { isApprovalValidationError, OperationApproval } from './operation-approval.mjs';
import { ModelSettingsControl } from './model-settings-control.mjs';
import { LivePermissionControl } from './live-permissions.mjs';
import { CostLedger, costSessionKey } from './cost-estimates.mjs';
import { CostSync } from './cost-sync.mjs';
import { UsageLedger, UsageSync, costFor, usageCounters } from './usage-ledger.mjs';
import { RequestUsageLedger, RequestUsageSync } from './request-usage.mjs';
import { MemorySettingsSync } from './memory-settings-sync.mjs';
import { enabledMemoryScopes, readMemorySettings } from './memory-settings.mjs';
import { QuotaSync } from './quota-sync.mjs';
import { TurnControls } from './turn-controls.mjs';
import { SteeringReplies } from './steering-replies.mjs';
import { WorkLog, WorkStore, WorkSync, workSessionKey, timelineTurnKey } from './work-log.mjs';
import { LiveActivity } from './live-activity.mjs';
import { hasInteractionOutput, PLAN_CONTINUATION_PROMPT, planContinuationAllowed } from './plan-continuation.mjs';
import { upstreamRetryDelay, UPSTREAM_RECOVERY_PROMPT } from './upstream-recovery.mjs';
import { collectSecretValues, secretRedactor } from './secret-redaction.mjs';
import { ExtensionControl, failedExtensionReceipt } from './extension-control.mjs';
import { OnDemandExtensionManager, formatExplicitExtensionPrompt } from './on-demand-extensions.mjs';
import { WorkspaceResourcesControl } from './workspace-resources.mjs';
import { workspaceIntentChanges, newerWorkspaceIntent, WorkspaceIntentSubscription } from './workspace-intents.mjs';
import { loadExtensionDefinitions, selectExtensions } from './extensions.mjs';
import { programProviderForSettingsSection } from './program-providers.mjs';
import { GitWorktreeProbe, resolveWorkspace, sameWorkspace, workspaceFields, workspaceIntent, workspaceReceipt } from './workspace.mjs';
import { ReceiverEndpointProfileSync } from './endpoint-profile.mjs';
import { createMemoryStore } from './memory-store.mjs';
import { clearExtensionTurnStamp, consumeExtensionActivationRequests, normalizeMemoryRoot, resolveMemoryRoot, writeExtensionTurnStamp } from './local-collaboration-tools.mjs';
import { builtinExtensionsEnabled, clearWebSkillGrant, detectWebSkill, explicitWebCliForSession, webCliPaths, webSkillDoneActions, webSkillPromptBlock, writeWebSkillGrant } from './web-skill.mjs';
import { HarnessUpdateManager } from './harness-updates.mjs';

const TTL = 90;
const ENDPOINT_LEGACY_POLL_MS = 1000;
const ENDPOINT_WAIT_REARM_MS = 40;
const ENDPOINT_RETRY_MAX_MS = 16000;
const STEER_INBOX_INTERVAL = 250;
const LEGACY_MODEL_SYNC_MS = 1250;
// A slow attachment download cannot hold up a live correction indefinitely.
const STEER_IMAGE_TIMEOUT_MS = 5000;
// A permission request may wait this long for a just-steered input's new scope.
const STEER_SCOPE_WAIT_MS = 2000;
// A held branch's open / closed state is asked at most this often.
const BRANCH_CHECK_INTERVAL = 60_000;
const INBOX_INGEST_BATCH = 100;
// A failed turn or a native request timeout backs the route off instead of freezing it for good.
const FAILURE_BACKOFF_MS = 5000;
const FAILURE_BACKOFF_MAX_MS = 60000;
// A participation context that stays stale is retried with exponential backoff, then failed
// once and released so later events are never blocked behind it (2026-11-10 stale loop).
const STALE_RETRY_BASE_MS = 1000;
const STALE_RETRY_MAX_MS = 60000;
const STALE_RETRY_MAX_ATTEMPTS = 20;
const STALE_RETRY_WINDOW_MS = 5 * 60 * 1000;
// Turn errors the Hub shows as "can't reach its service, retrying" (agent_upstream_unavailable).
const UPSTREAM_KINDS = new Set(['network', 'limited']);
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
// Native identity is observed at the accepted turn. Never borrow route.currentSource for
// a later item or background notice whose native turn is missing / unknown.
function activitySourceFor(route, threadId, turnId) {
  if (typeof turnId !== 'string' || !turnId || threadId !== route.threadId) return null;
  const origin = route.nativeSources?.get(turnId);
  const branchId = route.branch?.branchId ?? route.binding?.workspace?.branch_id ?? null;
  return origin?.threadId === threadId && origin.generation === route.binding?.workspace?.generation
    && (origin.branchId ?? null) === branchId
    && UUID.test(origin.activitySourceEventId ?? '') ? origin.activitySourceEventId : null;
}
function isUserMessage(message) {
  if (!message || message.author_agent_id) return false;
  return message.author_kind === 'user' || (message.author_kind == null && message.author_agent_id === null);
}
const OBJECT_KEYS = { 'message.created': 'message_id', 'proposal.decided': 'proposal_id',
  'interaction.answered': 'interaction_id', 'interaction.closed': 'interaction_id', 'execution_approval.decided': 'approval_id' };
const fault = code => Object.assign(new Error(code), { code });
const contextProgress = version => {
  if (typeof version !== 'string') return null;
  const hub = /^proj:(\d+);evt:(\d+)(?:;br:(\d+))?/.exec(version);
  if (hub) return [Number(hub[1]), Number(hub[2]), hub[3] ? Number(hub[3]) : 0];
  return /^\d+$/.test(version) ? [Number(version), 0, 0] : null;
};
const contextVersionAdvanced = (next, previous) => {
  const a = contextProgress(next), b = contextProgress(previous);
  if (!a || !b) return false;
  return a[0] !== b[0] ? a[0] > b[0] : a[1] !== b[1] ? a[1] > b[1] : a[2] > b[2];
};

/**
 * 409 is not one thing: a stale report is retryable, a lease conflict freezes,
 * and a stale membership means re-discover instead of freezing the route forever.
 */
export function reportStatusAction(error) {
  if (!error || error.status !== 409) return 'throw';
  if (error.code === 'STALE_REPORT') return 'retry';
  if (error.code === 'RECEIVER_CONFLICT') return 'freeze';
  return 'refresh';
}
const ERROR_CODES = new Set(['TIMEOUT', 'CLEANUP_FAILED', 'PROTOCOL_MISMATCH', 'PROCESS_EXIT', 'PEER_CLOSED',
  'AUTH_REQUIRED', 'CODEX_AUTH_REQUIRED', 'CODEX_REQUEST_FAILED', 'CODEX_UNSUPPORTED', 'NETWORK', 'HTTP_ERROR',
  'CLAUDE_AUTH_REQUIRED', 'CLAUDE_REQUEST_FAILED', 'CLAUDE_UNSUPPORTED',
  'ANTIGRAVITY_AUTH_REQUIRED', 'ANTIGRAVITY_REQUEST_FAILED', 'ANTIGRAVITY_UNSUPPORTED', 'MINIMAX_AUTH_REQUIRED', 'ACP_REQUEST_FAILED',
  'MESSAGE_NOT_FOUND', 'INBOX_CURSOR_INVALID', 'STALE_REPORT', 'RECEIVER_CONFLICT', 'PARTICIPATION_STALE',
  'IDEMPOTENCY_CONFLICT', 'UNAUTHENTICATED', 'FORBIDDEN', 'TOKEN_REVOKED', 'VALIDATION_ERROR', 'INVALID_TRANSITION',
  'BRANCH_CONTEXT_UNAVAILABLE', 'BRANCH_CONTEXT_INVALID', 'EXTENSIONS_UNSUPPORTED', 'EXTENSIONS_UNAVAILABLE',
  'EXTENSIONS_UNCONFIRMED', 'EXTENSIONS_CHANGED', 'EXTENSIONS_CATALOG_CHANGED', 'WORKSPACE_CONTROL_INVALID', 'EVENT_STREAM_INVALID',
  'PERMISSION_MODE_UNCONFIRMED', 'WORKSPACE_UNSUPPORTED', 'STEER_UNCONFIRMED',
  'MEMORY_INVALID', 'MEMORY_UNAVAILABLE', 'MEMORY_CORRUPT', 'MEMORY_CONFLICT', 'MEMORY_LIMIT', 'MEMORY_BUSY', 'MEMORY_SENSITIVE_CONTENT']);
const safeCode = error => ERROR_CODES.has(error?.code) ? error.code : 'UNKNOWN';
// Fixed receiver diagnostics only: no tool arguments, source text or native errors enter activity reasons.
const APPROVAL_REASON_PAIRS = Object.freeze({
  permission_mode_changed: ['会话权限策略已切换，旧审批已取消', 'Session permission policy changed; previous approval was cancelled.'],
  awaiting_user: ['后台子代理正在等待用户审批工具操作', 'Background subagent is waiting for tool approval.'],
  approved: ['后台子代理工具操作已获批准', 'Background subagent tool operation was approved.'],
  permission_denied: ['后台子代理工具操作未获批准', 'Background subagent tool operation was denied.'],
  user_rejected: ['用户拒绝了后台子代理的这次工具操作', 'User rejected this background subagent tool operation.'],
  approval_timeout: ['后台子代理工具审批已超时，本次操作未执行', 'Background subagent tool approval timed out; action was not executed.'],
  approval_closed: ['后台子代理工具审批卡已关闭', 'Background subagent tool approval card was closed.'],
  review_unavailable: ['无法提供可核实的工具审查内容，本次操作未执行', 'Could not provide verifiable tool review details; action was not executed.'],
  review_too_long: ['工具审查内容超出审批卡限制，本次操作未执行', 'Tool review exceeds approval card limits; action was not executed.'],
  new_file_exists: ['批准的新建文件目标已存在，本次操作未覆盖文件', 'Approved target file already exists; existing file was not overwritten.'],
  no_active_action: ['后台子代理当前没有可用于公开消息或附件的回合，等待接收端唤醒后汇报', 'Background subagent has no active turn to post public messages or attachments; waiting for receiver wakeup to report.'],
  approval_validation_failed: ['工具审批未通过服务端校验，本次操作未执行', 'Tool approval failed Hub server validation; action was not executed.'],
  approval_failed: ['工具审批通道失败，本次操作未执行', 'Tool approval channel failed; action was not executed.'],
  approval_cancelled: ['接收端已取消这次工具审批', 'Receiver cancelled this tool approval.'],
  native_request_aborted: ['原生端撤销了这次工具审批请求', 'Native runtime aborted this tool approval request.'],
  native_request_expired: ['原生工具审批请求已失效', 'Native tool approval request expired.'],
  turn_ended: ['主回合已结束，这次主线程审批已失效', 'Main turn ended; this main-thread approval expired.'],
  session_unavailable: ['原生会话当前不可用于审批', 'Native session is unavailable for approval.'],
  session_changed: ['原生会话身份或代次已变化，旧审批已取消', 'Native session identity or generation changed; previous approval was cancelled.'],
  session_closed: ['原生会话已关闭，旧审批已取消', 'Native session closed; previous approval was cancelled.'],
  session_suspended: ['原生会话已挂起，旧审批已取消', 'Native session suspended; previous approval was cancelled.'],
  receiver_stopped: ['接收端已停止，旧审批已取消', 'Receiver stopped; previous approval was cancelled.'],
  process_exited: ['原生会话进程已退出，旧审批已取消', 'Native session process exited; previous approval was cancelled.'],
  lease_expired: ['接收端租约已失效，旧审批已取消', 'Receiver lease expired; previous approval was cancelled.'],
  permission_revoked: ['原生工具权限已撤销，旧审批已取消', 'Native tool permission was revoked; previous approval was cancelled.'],
  operation_changed: ['主回合操作范围已变化，旧审批已取消', 'Main turn operation scope changed; previous approval was cancelled.'],
  user_stop: ['已收到用户停止指令，工具审批已取消', 'User stop received; tool approval was cancelled.'],
});
const approvalReasonText = (code) => {
  const pair = APPROVAL_REASON_PAIRS[code];
  return pair ? msg(pair[0], pair[1]) : null;
};
const APPROVAL_FIELDS = new Set(['action', 'action.tool', 'action.summary', 'action.scope', 'action.parameters_summary', 'action.fingerprint',
  'receiver_context', 'operation_context', 'native_ref', 'approval_options']);
const OPEN_STAGES = new Set(['model_catalog', 'extensions_prepare', 'thread_resume', 'thread_start', 'settings_update',
  'extensions_verify', 'skills_inventory', 'extensions_config', 'mcp_inventory', 'permissions_prepare']);
const OPEN_METHODS = new Set(['model/list', 'skills/list', 'skills/extraRoots/set', 'config/read',
  'thread/start', 'thread/resume', 'thread/settings/update', 'thread/read', 'mcpServerStatus/list']);
const USAGE_VALIDATION_FIELD = /^entries(?:\.(?:entry_id|session_key|turn_key|branch_id|observed_at|turn_duration_ms|model\.(?:model_id|provider)|(?:cost|output_throughput)(?:\.[a-z_]+){0,2}|usage(?:\.[a-z_]+){0,2}))?$/;

export async function acquireStateLock(dir) {
  const file = path.join(dir, 'connector.lock');
  for (let attempt = 0; attempt < 2; attempt++) {
    try {
      await writeFile(file, String(process.pid), { flag: 'wx', mode: 0o600 });
      return file;
    } catch (error) {
      if (error.code !== 'EEXIST') throw error;
      const lock = await open(file, 'r').catch(error => {
        if (error.code === 'ENOENT') return null;
        throw error;
      });
      if (!lock) continue;
      try {
        const holder = Number((await lock.readFile('utf8')).trim());
        const { mtimeMs } = await lock.stat();
        if (holder !== process.pid && await isLockOwnerAlive(holder, mtimeMs)) throw fault('INSTANCE_LOCKED');
      } finally {
        await lock.close();
      }
      await unlink(file).catch(() => {});
    }
  }
  throw fault('INSTANCE_LOCKED');
}

export class Connector {
  constructor({ config, log, hub, store, onAuthFailed, onHarnessAuthFailed, runtime, maintenanceManager = null }) {
    this.config = config;
    this.log = log;
    this.abort = new AbortController();
    this.hub = hub ?? new HubClient({ baseUrl: config.hub.baseUrl, token: config.hub.token,
      backoffMs: config.poll.backoffMs, signal: this.abort.signal });
    this.store = store;
    this.harness = config.harness;
    if (!this.harness) throw Object.assign(new Error('Missing native Harness descriptor.'), { code: 'CONFIG_INVALID' });
    // The native section (config.codex for Codex): executable, workspace, model, reasoningEffort, windows.
    this.native = config[this.harness.configKey];
    // Program maintenance is keyed by provider harness, which can differ from the
    // configuration section (MiniMax Code: section minimax, harness mcode).
    const programHarness = programProviderForSettingsSection(this.harness.configKey)?.harness ?? this.harness.configKey;
    this.updateIdentity = typeof this.native?.executable === 'string' && this.native.executable
      ? { harness: programHarness, executable: this.native.executable } : null;
    // Injected runtime fixtures must never write to a real OS user's maintenance registry.
    this.maintenanceManager = this.updateIdentity ? maintenanceManager ?? (!runtime ? new HarnessUpdateManager() : null) : null;
    this.maintenanceObserveChain = Promise.resolve();
    this.maintenanceHeld = false;
    this.programStarting = false;
    this.runtime = runtime ?? this.harness.createRuntime({ ...this.native, ...(this.harness.runtimeOptions?.(config) ?? {}),
      ...(config.customEnv?.names?.length ? { customEnvNames: config.customEnv.names } : {}),
      ...(config.customEnv?.secretValues?.length ? { secretValues: [...new Set([...(this.native?.secretValues ?? []), ...config.customEnv.secretValues])] } : {}),
      extensions: config.extensions ?? [], token: config.hub.token, hubUrl: config.hub.baseUrl,
      stateDir: config.stateDir, cacheDir: path.join(config.stateDir, 'attachment-cache'), log });
    this.runtime.setStore?.(store);
    this.onAuthFailed = onAuthFailed;
    this.onHarnessAuthFailed = onHarnessAuthFailed;
    const cloneInstanceId = process.env.HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID;
    if (cloneInstanceId !== undefined && !/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(cloneInstanceId)) {
      throw Object.assign(new Error('Invalid managed clone instance ID.'), { code: 'CONFIG_INVALID' });
    }
    this.instanceId = cloneInstanceId ?? randomUUID();
    this.cloneMembershipId = cloneInstanceId ? process.env.HARNESSHUB_CLONE_MEMBERSHIP_ID : undefined;
    // Prototype request for the explicit CLI/Skill mode. It is enabled only after
    // the Hub declares the builtin/author_kind negotiation; old Hubs keep all tools.
    this.explicitWebCliRequested = config.explicitWebCli === true || process.env.HARNESSHUB_EXPLICIT_WEB_CLI === '1';
    this.explicitWebCli = false;
    this.turnControls = new TurnControls();
    this.startedAt = new Date().toISOString();
    this.seq = 0;
    this.routes = new Map();
    this.interactionRoutes = new Map();
    this.personaSeen = new Map();
    this.personaRoleSubmitted = new Map();
    this.workspaceSnapshotChain = Promise.resolve();
    this.discoveryChain = Promise.resolve();
    // projectId → event seq the Hub last accepted an inbox.ack through.
    this.acked = new Map();
    this.steeringReads = new Map();
    this.inboxPulls = new Map();
    this.projectWakes = new Map();
    this.liveDeliveries = new WeakMap();
    this.startupInbox = new WeakMap();
    this.timers = new Set();
    this.tasks = new Set();
    this.reportChain = Promise.resolve();
    this.leaseAt = -Infinity;
    this.frozenUntil = 0;
    this.stopped = false;
    this.nativeReady = false;
    this.eventRetries = false;
    this.turnProgressReports = false;
    this.stopping = null;
    this.nativeInfo = null;
    this.lockFile = null;
    this.lastProjectId = null;
    this.authFailed = false;
    this.modelSettings = new ModelSettingsControl(config.models ?? [], {
      expandModel: this.harness.expandModel,
      trySetTurnSpeed: (route, threadId, target) => {
        if (!this.nativeReady || !this.current(route) || route.threadId !== threadId
          || route.workspaceApplying || !this.workspaceReady(route)) return false;
        const settings = this.nativeModelSettings(target);
        if (!settings || !this.runtime.trySetTurnSpeed?.(threadId, settings)) return false;
        route.settingsThreadId = threadId;
        return true;
      },
    });
    this.modelEpoch = -1;
    this.modelSettingsSyncRequested = false;
    this.modelSettingsWorker = null;
    this.catalogAccount = 0;
    this.livePermissions = new LivePermissionControl();
    this.runtime.on('permission-mode-applied', ({ threadId }) => {
      const route = [...this.routes.values()].find(item => item.threadId === threadId && this.current(item));
      if (route) this.track(this.ensureLivePermissions(route).catch(error => this.handleFailure(error)));
    });
    this.runtime.on('permission-mode-failed', ({ threadId, requestedPermissionMode }) => {
      const route = [...this.routes.values()].find(item => item.threadId === threadId && this.current(item));
      if (route && route.binding.workspace?.permission_mode === requestedPermissionMode &&
        this.runtime.getPermissionMode(threadId) == null && this.livePermissions.failDeferred(route, requestedPermissionMode)) {
        route.signature = null;
        this.track(this.report(route).catch(error => this.handleFailure(error)));
      }
    });
    this.resources = new WorkspaceResourcesControl();
    this.endpointProfileSync = new ReceiverEndpointProfileSync();
    this.worktreeProbe = new GitWorktreeProbe();
    this.extensions = new ExtensionControl(config.extensions ?? [], { stateDir: store.dir, hubUrl: config.hub.baseUrl,
      configFile: config.configFile, bindings: config.sharedMcpBindings ?? {}, windowsNative: Boolean(this.native.windows),
      authReferences: { tokenEnv: config.hub.tokenEnv === null ? null : config.hub.tokenEnv ?? 'HARNESSHUB_TOKEN',
        credentialEnv: config.hub.credentialEnv === null ? null : config.hub.credentialEnv ?? 'HARNESSHUB_RECEIVER_CREDENTIAL' },
      protectedNames: [config.hub.tokenEnv, config.hub.credentialEnv], onChange: definitions => this.runtime.updateExtensions?.(definitions) });
    this.onDemandExtensions = new OnDemandExtensionManager({ extensions: this.extensions, stateDir: store.dir });
    this.costLedger = new CostLedger(store, config.prices ?? []);
    this.costSync = new CostSync(this.costLedger);
    this.usageLedger = new UsageLedger(store.dir);
    this.usageSync = new UsageSync(this.usageLedger);
    this.requestUsageLedger = new RequestUsageLedger(store.dir);
    this.requestUsageSync = new RequestUsageSync(this.requestUsageLedger);
    this.memorySettingsEnabled = false;
    this.memorySettings = new MemorySettingsSync();
    this.quotaSync = new QuotaSync();
    this.runtime.on('quota-changed', () => {
      this.quotaSync.changed();
      if (this.nativeReady && !this.stopped) this.track(this.syncQuotas().catch(error => this.handleFailure(error)));
    });
    this.runtime.on('service-tiers-changed', () => {
      this.catalogAccount++;
      this.nativeDefaultRead = null;
      if (!this.nativeReady || this.stopped || !this.modelSettings.serviceTiers) return;
      if (this.modelSettings.intentRead) this.warmModelCatalog();
      this.track(this.syncModelSettings().catch(error => this.handleFailure(error)));
    });
    this.runtime.on('native-turn-completed', () => {
      this.quotaSync.changed();
      if (this.nativeReady && !this.stopped) this.track(this.syncQuotas().catch(error => this.handleFailure(error)));
    });
    this.workSync = new WorkSync({ hub: this.hub, instanceId: this.instanceId, log: this.log,
      onAuthFailed: error => { void this.handleFailure(error); } });
    this.workStore = new WorkStore({ dir: path.join(store.dir, 'work'), log: this.log });
    this.redactWork = null;
    this.backgroundTasks = false;
    this.backgroundTaskHistory = false;
    this.backgroundTaskDetails = false;
    this.backgroundTaskTargets = false;
    this.unplannedActivity = false;
    this.displayMetadata = false;
    this.timelineActivities = false;
    // Desktop work panel (receiver-work): only while the Hub declares receiver_work.
    this.runtime.on('work', data => {
      const route = [...this.routes.values()].find(item => item.threadId === data.threadId);
      if (!route || !this.current(route)) return;
      const liveProgress = data.type === 'plan'
        || (data.type === 'item' && (data.phase === 'started' || data.item?.status === 'completed'))
        || (data.type === 'live' && data.event?.type !== 'end');
      if (liveProgress) this.clearUpstreamRetry(route);
      if (this.workSync.enabled) this.applyWork(route, data);
    });
    // Background tasks (receiver-background-tasks): only while the Hub also declares receiver_background_tasks.
    this.runtime.on('background', data => {
      const route = [...this.routes.values()].find(item => item.threadId === data.threadId);
      if (route && this.current(route) && this.workSync.enabled && this.backgroundTasks) this.applyBackground(route, data);
    });
    this.runtime.on('native-turn-completed', data => {
      const route = [...this.routes.values()].find(item => item.threadId === data.threadId);
      if (route && this.current(route) && data.status === 'completed') this.clearUpstreamRetry(route);
      if (!route?.work || !this.current(route) || !this.workSync.enabled || route.work.sessionKey !== this.workKey(route)) return;
      if (route.liveActivity?.executionId === data.turnId)
        route.liveActivity.finish(data.status === 'interrupted' ? 'cancelled' : data.status);
      route.work.endTurn();
      this.workSync.changed(route, { urgent: true });
    });
    // Durable per-completed-turn usage ledger. Only a completed native turn is counted;
    // interrupted/failed turns are not ledger rows. The event is captured before the route
    // can be reused, and persistence errors never include entry or native identifiers.
    this.runtime.on('native-turn-completed', data => {
      if (data.status !== 'completed' || !this.usageSync.enabled) return;
      const route = [...this.routes.values()].find(item => item.threadId === data.threadId);
      if (!route || !this.current(route)) return;
      this.track(this.recordUsageTurn(route, data).catch(error => {
        this.log.warn('usage-ledger-record-failed', { code: safeCode(error) });
      }));
    });
    this.runtime.on('approval', request => {
      this.track(this.approval(request).catch(() => request.respond('cancel', { reason: 'approval_failed' })));
    });
    this.runtime.on('approval-state', data => {
      const route = [...this.routes.values()].find(item => item.threadId === data.threadId);
      if (route && this.current(route)) this.applyApprovalState(route, data);
    });
    this.runtime.on('metadata', data => {
      const route = [...this.routes.values()].find(item => item.threadId === data.threadId);
      if (route && this.current(route)) route.insights.setMetadata(data);
    });
    this.runtime.on('usage', data => {
      const route = [...this.routes.values()].find(item => item.threadId === data.threadId);
      if (!route || !this.current(route)) return;
      route.insights.setUsage(data);
      // A native context update can land after the turn's own report (MiniMax
      // emits it from session.finish). Refresh the runtime block once so the card
      // reflects the context the turn actually left behind.
      const refreshRuntime = data.runtimeRefresh === true && this.runtimeReports;
      if ((data.callThroughput === true && this.outputThroughputCall || refreshRuntime) && !route.metricReportScheduled) {
        route.metricReportScheduled = true;
        this.later(async () => {
          route.metricReportScheduled = false;
          if (this.current(route)) await this.report(route).catch(error => this.handleFailure(error));
        }, 250);
      }
    });
    this.runtime.on('request-usage', data => {
      const route = [...this.routes.values()].find(item => item.threadId === data.threadId);
      if (!route || !this.current(route) || typeof data.turnId !== 'string' || !data.turnId
        || typeof data.nativeRequestId !== 'string' || !data.nativeRequestId) return;
      route.requestUsage ??= new Map();
      const list = route.requestUsage.get(data.turnId) ?? [];
      // One row per native response id; a later copy carries the newer usage snapshot.
      const next = list.filter(item => item.nativeRequestId !== data.nativeRequestId);
      next.push({ nativeRequestId: data.nativeRequestId, source: data.source, model: data.model,
        status: data.status, counters: data.counters, occurredAt: data.occurredAt });
      if (!route.requestUsage.has(data.turnId) && route.requestUsage.size >= 64)
        route.requestUsage.delete(route.requestUsage.keys().next().value);
      route.requestUsage.set(data.turnId, next);
    });
    for (const [event, method] of [['native-turn-started', 'beginNativeTurn'], ['native-turn-completed', 'finishNativeTurn'], ['metric-item', 'setItem'], ['metric-gap', 'invalidateMetrics'], ['model-rerouted', 'setRoutedModel']]) {
      this.runtime.on(event, data => {
        const route = [...this.routes.values()].find(item => item.threadId === data.threadId);
        if (route && this.current(route)) {
          if (event === 'metric-item' && data.compaction === true && data.phase === 'completed') {
            // A reported native context compaction can discard old role and
            // memory guidance even when the thread id does not change.
            this.invalidatePromptContext(route, data.threadId);
          }
          if (event === 'native-turn-started' && data.turnId && route.currentSource) {
            route.nativeSources ??= new Map();
            const source = route.currentSource;
            const generation = route.binding.workspace?.generation;
            const branchId = route.branch?.branchId ?? route.binding.workspace?.branch_id ?? null;
            const previous = route.nativeSources.get(data.turnId);
            const priorProof = previous?.threadId === data.threadId && previous?.generation === generation
              && (previous.branchId ?? null) === branchId ? previous.activitySourceEventId : null;
            const activitySourceEventId = priorProof ?? (this.activityAttributions && source.threadId === data.threadId &&
              source.generation === generation && UUID.test(source.item?.eventId ?? '') ? source.item.eventId : null);
            // A continuation can reuse the delivery source without receiving its message again.
            const receivedEventIds = priorProof ? previous.receivedEventIds : new Set();
            if (activitySourceEventId && route.pendingTurnMessage === activitySourceEventId) {
              receivedEventIds.add(activitySourceEventId);
              route.pendingTurnMessage = null;
            }
            route.nativeSources.set(data.turnId, { threadId: data.threadId, source, generation, branchId, activitySourceEventId, receivedEventIds });
            if (activitySourceEventId) this.resolvePendingBackgroundSources(route, data.threadId, data.turnId);
            if (route.nativeSources.size > 500) route.nativeSources.delete(route.nativeSources.keys().next().value);
          }
          if (event === 'native-turn-started' && route.operation?.turn) {
            route.operation.turn.id = data.turnId;
            route.operation.turn.rebind = false;
          }
          route.insights[method](data);
          if (event === 'model-rerouted'
            || (event === 'metric-item' && (data.phase === 'started' || data.status === 'completed'))) {
            this.clearUpstreamRetry(route);
          }
          if (event === 'metric-item' && data.turnId && route.steering?.turnId === data.turnId) route.steering.replies.tool(data);
          if (event === 'native-turn-started' && route.steering) route.steering.turnId = data.turnId;
          if (this.runtimeReports && (this.runtimeV2Reports || this.harness.midTurnReport === true
            || this.outputThroughputCheckpoints) && !route.metricReportScheduled) {
            route.metricReportScheduled = true;
            this.later(async () => {
              route.metricReportScheduled = false;
              if (this.current(route)) await this.report(route).catch(error => this.handleFailure(error));
            }, 250);
          }
        }
      });
    }
    // A turn the Harness keeps retrying (no network, proxy down, rate limits) looks like a long
    // "responding" from outside; say what it is in the log the management page reads.
    this.runtime.on('turn-error', ({ threadId, willRetry, kind }) => {
      const route = [...this.routes.values()].find(item => item.threadId === threadId);
      if (!route) return;
      route.turnRetried = true;
      const key = `${willRetry}:${kind}`;
      if (route.nativeError === key) return;
      route.nativeError = key;
      this.log.warn(willRetry ? 'native-retrying' : 'native-error', { kind });
      // The Hub shows "can't reach its service, retrying" instead of thinking (acp-participation §4.9).
      if (willRetry && UPSTREAM_KINDS.has(kind) && !route.upstream) {
        route.upstream = { at: new Date().toISOString() };
        void this.report(route).catch(() => {});
      }
    });
    this.runtime.on('turn-recovered', ({ threadId }) => {
      const route = [...this.routes.values()].find(item => item.threadId === threadId);
      if (route && this.current(route)) this.clearUpstreamRetry(route);
    });
    this.runtime.on('unsupported-request', ({ method }) => this.log.warn(`${this.harness.kind}-request-unsupported`, { method }));
    this.runtime.on('protocol-noise', ({ projectId } = {}) => {
      for (const route of this.routes.values()) {
        if (!this.current(route) || projectId && projectId !== this.routeKey(route)) continue;
        route.error = 'protocol_violation';
        route.protocolViolation = true;
        this.track(this.report(route).catch(error => this.handleFailure(error)));
      }
    });
    this.runtime.on('session-lost', ({ threadId }) => {
      const route = [...this.routes.values()].find(item => item.threadId === threadId);
      if (!route || !this.current(route)) return;
      this.invalidatePromptContext(route, threadId);
      route.threadId = null;
      route.workspace = null;
      route.signature = null;
      route.error = 'agent_exited';
    });
    this.runtime.on('closed', () => {
      const wasReady = this.nativeReady;
      this.nativeReady = false;
      this.personaSeen.clear();
      this.personaRoleSubmitted.clear();
      for (const route of this.routes.values()) {
        this.invalidatePromptContext(route);
        route.liveActivity?.finish('unknown');
        route.work?.endTurn();
        route.threadId = null;
        route.error = 'agent_exited';
        route.frozen = true;
      }
      if (!this.stopped && wasReady) {
        this.log.error('native-closed', {});
        this.track(Promise.allSettled([...this.routes.values()].map(route => this.report(route))).then(() => {
          // A supervisor may restart a dead native runtime; never renew a stale
          // ready report indefinitely. The CLI drains cleanly with exit 1.
          void this.stop().then(() => { process.exitCode = 1; });
        }));
      }
    });
  }

  get pidFile() { return path.join(this.store.dir, 'connector.pid'); }

  async start() {
    const started = performance.now();
    const phases = {};
    const elapsed = () => Math.round(performance.now() - started);
    this.lockFile = await acquireStateLock(this.store.dir);
    const [meta] = await Promise.all([
      this.hub.meta(),
      writeFile(this.pidFile, String(process.pid), { mode: 0o600 }),
    ]);
    await this.hub.loadContractVersion({ meta });
    if (this.harness.requiredHubEntries?.some(entry => meta.entries?.[entry] !== true)) throw fault('HUB_INCOMPATIBLE');
    this.explicitWebCli = this.explicitWebCliRequested && builtinExtensionsEnabled(meta.entries);
    // A receiver may run against a Hub without optional report features; each
    // capability below is enabled only when its entry is declared.
    this.upstreamErrors = meta.entries?.receiver_upstream_errors === true;
    this.eventRetries = meta.entries?.receiver_event_retries === true;
    this.runtimeReports = meta.entries?.receiver_runtime === true;
    this.sessionUsageReports = meta.entries?.receiver_session_usage === true;
    this.costEstimateReports = meta.entries?.receiver_cost_estimates === true;
    this.usageSync.configure(meta.entries?.receiver_usage_ledger === true, meta.hub_instance_id ?? null, this.instanceId,
      meta.entries?.chat_activity_snapshots === true, meta.entries?.member_turn_snapshots === true);
    this.requestUsageEnabled = meta.entries?.receiver_request_usage === true && meta.entries?.receiver_usage_ledger === true;
    this.requestUsageSync.configure(this.requestUsageEnabled, meta.hub_instance_id ?? null, this.instanceId);
    this.memorySettingsEnabled = meta.entries?.receiver_memory_settings === true;
    this.memorySettings.configure(this.memorySettingsEnabled, this.instanceId);
    this.runtimeV2Reports = meta.entries?.receiver_runtime_v2 === true;
    this.outputThroughputReports = meta.entries?.receiver_output_throughput === true;
    this.outputThroughputCheckpoints = this.outputThroughputReports && meta.entries?.receiver_output_throughput_checkpoints === true;
    this.outputThroughputCall = this.outputThroughputReports && meta.entries?.receiver_output_throughput_call === true;
    this.workspaceReports = meta.entries?.receiver_workspaces === true;
    this.configureEndpointProfile(meta);
    this.worktreeReports = this.workspaceReports && meta.entries?.receiver_worktrees === true;
    this.fileWorktrees = meta.entries?.receiver_work_file_worktrees === true;
    this.displayMetadata = meta.entries?.receiver_display_metadata === true;
    this.taskConversations = this.workspaceReports && meta.entries?.task_conversations === true && meta.entries?.delegation_retired !== true;
    this.interactionEntries = meta.entries ?? {};
    this.configureToolHelp(meta);
    this.configureModelMcpSurface(meta);
    this.protocolSupport = Array.isArray(meta.protocol_support) ? meta.protocol_support : [];
    this.runtime.setEntries?.(this.interactionEntries);
    this.turnProgressReports = meta.entries?.receiver_turn_progress === true;
    this.turnControls.configure(this.workspaceReports && meta.entries?.receiver_turn_controls === true);
    this.configureWork();
    // Work logs of threads this start may resume (adopted in workFor).
    if (this.workSync.enabled) await this.workStore.load();
    this.approvalScopes = this.workspaceReports && meta.entries?.interaction_approval_scopes === true;
    this.operationApprovals = this.approvalScopes && meta.entries?.interaction_operation_approvals === true;
    this.configureModelSettings(meta);
    await this.store.ensureInstallationId(() => randomUUID());
    phases.metaMs = elapsed();
    const discovery = this.discover(meta);
    discovery.catch(() => {});
    const sharedMcpExtensions = this.interactionEntries.receiver_shared_mcp === true;
    const overlapRuntime = (!sharedMcpExtensions || this.harness.sessionScopedExtensions === true)
      && !this.cloneMembershipId;
    let runtimeStart = null;
    let initialModelIntent = null;
    const launchRuntime = () => {
      const started = (async () => {
        try {
          const runtimeAt = performance.now();
          this.nativeInfo = await this.runtime.start();
          phases.nativeMs = Math.round(performance.now() - runtimeAt);
          return this.nativeInfo;
        } catch (error) {
          if (error?.code === this.harness.codes.auth) {
            this.quotaLoggedOut = true;
            await this.syncQuotas();
          }
          throw error;
        } finally { this.programStarting = false; }
      })();
      started.catch(() => {});
      return started;
    };
    try {
      // Hub discovery and native runtime initialization are independent; keep lease
      // renewal and route checks before nativeReady/SSE/apply as before. Only adapters
      // that bind shared MCPs exclusively at session open can start before sync.
      // Managed clones must validate membership before starting a native process.
      if (overlapRuntime) {
        await this.waitForProgramMaintenance();
        runtimeStart = launchRuntime();
      }
      await discovery;
      phases.discoveredAtMs = elapsed();
      // A managed clone without its claimed membership cannot receive any input.
      // Let the supervisor report failure and retry instead of announcing readiness.
      if (this.cloneMembershipId && !this.routes.size) throw fault('PARTICIPATION_STALE');
      if (this.workSync.enabled) await this.workStore.prune(key => this.routes.has(key.split(':')[0]));
      // A restarted nonzero generation must not send an incomplete workspace
      // report: the Hub would reject it as stale and revoke the saved route.
      // Renewal acquires the lease without replacing the durable route receipt.
      if (this.workspaceReports && this.routes.size || this.modelSettings.enabled || this.costSync.enabled
        || this.quotaSync.enabled || this.usageSync.enabled || this.memorySettingsEnabled) {
        if (!this.leaseValid() && !await this.renew()) throw fault('RECEIVER_CONFLICT');
      } else for (const route of this.routes.values()) await this.report(route);
      // Session-scoped adapters bind extensions on open. Upload once with the
      // verified runtime capabilities instead of publishing a provisional catalog.
      if (sharedMcpExtensions && !overlapRuntime) await this.syncExtensions();
      if (!overlapRuntime) {
        await this.waitForProgramMaintenance();
        runtimeStart = launchRuntime();
      }
      // This read needs a lease and the discovered Hub capabilities, but no
      // native session. Keep the separate confirmation at the first input.
      if (this.modelSettings.intentRead) {
        initialModelIntent = this.readModelIntent();
        initialModelIntent.catch(() => {});
      }
      await runtimeStart;
      runtimeStart = null;
    } catch (error) {
      if (runtimeStart) await runtimeStart.catch(() => {});
      throw error;
    }
    this.nativeReady = true;
    // Establish the workspace/inbox-wake stream before the first route and before
    // account-level refreshes; the initial valid snapshot triggers one catch-up
    // Inbox pull per project, while workspace/model gates still hold delivery.
    this.configureWorkspaceSubscription();
    phases.subscriptionAtMs = elapsed();
    if (!initialModelIntent) this.track(this.refreshNativeModelDefault());
    await Promise.all([this.observeProgramInstance(), this.syncExtensions()]);
    this.pollEndpointProfile();
    if (initialModelIntent) await initialModelIntent;
    else await this.syncModelSettings();
    for (const item of this.store.recoverable()) {
      let replied = false;
      try { replied = await this.hasReply(item); } catch { /* uncertainty must not replay a native turn */ }
      await this.store.updateEvent(item.eventId, { state: replied ? 'completed' : 'unknown', reason: 'restart_reconciled' });
      await this.store.advanceCursor(item.projectId, item.seq);
    }
    for (const route of this.routes.values()) {
      if (this.workspaceReports) await this.applyWorkspace(route);
      this.scheduleRoute(route, 0);
    }
    if (this.cloneMembershipId) this.log.info('clone-receiver-ready', {});
    await this.reportSuspendedBases();
    if (this.modelSettings.intentRead) this.publishModelObservations();
    else await this.syncModelSettings();
    this.repeat(() => this.discover(), this.config.poll.discoveryMs);
    if (this.config.poll.discoveryMs > LEGACY_MODEL_SYNC_MS)
      this.repeat(() => this.checkLegacyModelSettings(), LEGACY_MODEL_SYNC_MS);
    this.repeat(() => this.renew(), TTL * 1000 / 3);
    this.repeat(() => this.syncTurnControls(), 2000);
    this.repeat(() => this.syncQuotas(), 30000);
    this.repeat(() => this.syncUsage(), 1000);
    this.repeat(() => this.syncMemorySettings(), 1500);
    this.repeat(async () => this.syncWork(), 1000);
    this.repeat(() => this.syncWorkspaceResources(), 1000);
    this.repeat(() => this.heartbeat(), 15000);
    if (this.maintenanceManager) this.repeat(() => this.observeProgramInstance(), 30000);
    if (this.interactionEntries.friend_clones === true && this.harness.createCloneSupervisor &&
      !process.env.HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID) {
      this.cloneSupervisorTask = this.startCloneSupervisor().catch(error =>
        this.log.warn('clone-supervisor-failed', { code: safeCode(error) }));
    }
    // Let first input and its lease report go first. No session or user turn is
    // required to publish the allowlist already loaded from the receiver config.
    if (this.modelSettings.intentRead) this.later(async () => this.warmModelCatalog(), 250);
    // Account display writes compete with the first ready/active report on
    // the Hub. Give queued delivery a head start, even if the turn runs long.
    const refreshAccounts = () => Promise.all([this.syncCosts(), this.syncQuotas(), this.syncUsage()]);
    if ([...this.routes.values()].some(route => route.readyReportDeferred))
      this.later(() => refreshAccounts().catch(error => this.handleFailure(error)), 250);
    else if (this.routes.size) this.track(refreshAccounts().catch(error => this.handleFailure(error)));
    else await refreshAccounts();
    this.log.info('connector-started', { projects: this.routes.size, ...phases, totalMs: elapsed() });
    return this;
  }

  async startCloneSupervisor() {
    const supervisor = await this.harness.createCloneSupervisor(this);
    if (!supervisor || this.stopped) return;
    this.cloneSupervisor = supervisor;
    await supervisor.start();
  }

  track(promise) {
    this.tasks.add(promise);
    promise.finally(() => this.tasks.delete(promise)).catch(() => {});
    return promise;
  }

  later(operation, ms) {
    if (this.stopped) return;
    const timer = setTimeout(() => {
      this.timers.delete(timer);
      if (!this.stopped) this.track(operation());
    }, ms);
    this.timers.add(timer);
  }

  repeat(operation, ms) {
    const tick = async () => {
      try { await operation(); } catch (error) { await this.handleFailure(error); }
      this.later(tick, ms);
    };
    this.later(tick, ms);
  }

  async handleFailure(error) {
    if (error?.status === 401) {
      if (!this.authFailed) {
        this.authFailed = true;
        this.log.warn('auth-required', {});
        // Do not await stop from a tracked task which stop itself will drain.
        void this.stop().then(() => {
          if (this.onAuthFailed) this.onAuthFailed();
          else process.exitCode = 3;
        }).catch(() => { process.exitCode = 1; });
      }
    } else {
      this.log.warn('receiver-operation-failed', { code: safeCode(error), status: error?.status ?? 0,
        ...(error?.operation ? { operation: error.operation } : {}),
        ...(APPROVAL_FIELDS.has(error?.validationField) ? { field: error.validationField } : {}) });
      if (['NETWORK', 'PARTICIPATION_STALE'].includes(error?.code) || error?.status >= 500 || error?.retryable === true) this.requestHubRecovery();
    }
  }

  stopForHarnessAuth(error) {
    this.log.warn('harness-auth-required', { code: safeCode(error) });
    void this.stop().then(() => {
      if (this.onHarnessAuthFailed) this.onHarnessAuthFailed(error);
      else process.exitCode = 3;
    }).catch(() => { process.exitCode = 1; });
  }

  requestHubRecovery() {
    if (this.stopped || !this.nativeReady || this.hubRecoveryPending) return;
    this.hubRecoveryPending = true;
    // Recovery must not wait inside the report/approval queue: discovery renews
    // through that same queue. Regular discovery remains the outage fallback.
    this.later(async () => {
      try { await this.discover(); }
      catch (error) { await this.handleFailure(error); }
      finally { this.hubRecoveryPending = false; }
    }, 250);
  }

  async discover(meta) {
    const next = this.discoveryChain.then(() => this.discoverNow(meta));
    this.discoveryChain = next.catch(() => {});
    return next;
  }

  async discoverNow(knownMeta) {
    if (this.stopped) return;
    const meta = knownMeta ?? await this.hub.meta();
    this.runtimeReports = meta.entries?.receiver_runtime === true;
    this.sessionUsageReports = meta.entries?.receiver_session_usage === true;
    this.costEstimateReports = meta.entries?.receiver_cost_estimates === true;
    this.usageSync.configure(meta.entries?.receiver_usage_ledger === true, meta.hub_instance_id ?? null, this.instanceId,
      meta.entries?.chat_activity_snapshots === true, meta.entries?.member_turn_snapshots === true);
    this.requestUsageEnabled = meta.entries?.receiver_request_usage === true && meta.entries?.receiver_usage_ledger === true;
    this.requestUsageSync.configure(this.requestUsageEnabled, meta.hub_instance_id ?? null, this.instanceId);
    this.memorySettingsEnabled = meta.entries?.receiver_memory_settings === true;
    this.memorySettings.configure(this.memorySettingsEnabled, this.instanceId);
    this.runtimeV2Reports = meta.entries?.receiver_runtime_v2 === true;
    this.outputThroughputReports = meta.entries?.receiver_output_throughput === true;
    this.outputThroughputCheckpoints = this.outputThroughputReports && meta.entries?.receiver_output_throughput_checkpoints === true;
    this.outputThroughputCall = this.outputThroughputReports && meta.entries?.receiver_output_throughput_call === true;
    this.upstreamErrors = meta.entries?.receiver_upstream_errors === true;
    this.eventRetries = meta.entries?.receiver_event_retries === true;
    this.workspaceReports = meta.entries?.receiver_workspaces === true;
    this.configureEndpointProfile(meta);
    this.worktreeReports = this.workspaceReports && meta.entries?.receiver_worktrees === true;
    this.fileWorktrees = meta.entries?.receiver_work_file_worktrees === true;
    this.displayMetadata = meta.entries?.receiver_display_metadata === true;
    this.taskConversations = this.workspaceReports && meta.entries?.task_conversations === true && meta.entries?.delegation_retired !== true;
    this.interactionEntries = meta.entries ?? {};
    this.configureToolHelp(meta);
    this.configureModelMcpSurface(meta);
    this.protocolSupport = Array.isArray(meta.protocol_support) ? meta.protocol_support : [];
    this.runtime.setEntries?.(this.interactionEntries);
    this.turnProgressReports = meta.entries?.receiver_turn_progress === true;
    this.turnControls.configure(this.workspaceReports && meta.entries?.receiver_turn_controls === true);
    this.configureWork();
    this.approvalScopes = this.workspaceReports && meta.entries?.interaction_approval_scopes === true;
    this.operationApprovals = this.approvalScopes && meta.entries?.interaction_operation_approvals === true;
    this.configureModelSettings(meta);
    this.costSync.configure(meta.entries?.receiver_lifetime_costs === true, meta.hub_instance_id ?? null, this.instanceId);
    this.quotaSync.configure(meta.entries?.receiver_quotas === true, meta.hub_instance_id ?? null, this.instanceId, { displayMetadata: this.displayMetadata });
    this.extensions.configure(meta.entries?.receiver_extensions === true, meta.hub_instance_id ?? null,
      this.nativeReady && this.runtime.extensionsSupported?.() === true, meta.entries?.receiver_shared_mcp === true,
      meta.entries?.unified_extensions === true);
    this.resources.configure(meta.entries?.receiver_workspace_resources === true, meta.hub_instance_id ?? null);
    this.configureWorkspaceSubscription();
    // Read with the token first: only an instance that accepts it may take over local
    // progress, so a test Hub on the same address that rejects it leaves the cursors alone.
    const projects = (await this.hub.get('/api/v1/projects', taskProjectsQuery(meta.entries))).projects ?? [];
    if (meta.hub_instance_id && meta.hub_instance_id !== this.store.hubInstanceId) {
      const previous = this.store.hubInstanceId;
      for (const route of [...this.routes.values()]) await this.dropRoute(route);
      const restored = await this.store.switchHubInstance(meta.hub_instance_id);
      this.acked.clear();
      this.leaseAt = -Infinity;
      if (previous) this.log.warn('hub-instance-changed', { restored });
    }
    // A Hub with no workspace control cannot replace an already-open managed
    // thread through applyWorkspace. Detach full access before any legacy input.
    if (!this.workspaceReports) for (const route of this.routes.values()) {
      if (route.threadId && this.runtime.getPermissionMode?.(route.threadId) === 'full_access') {
        const threadId = route.threadId;
        route.threadId = null;
        route.signature = null;
        await this.runtime.close(threadId);
      }
    }
    if (this.nativeReady) {
      await this.syncSavedModelCatalog();
      await this.syncExtensions();
      await this.syncModelSettings();
      await this.syncCosts();
      await this.syncQuotas();
      await this.syncUsage();
    }
    const seen = new Set();
    for await (const { project, binding } of this.discoveredBindings(projects, meta.entries)) {
      const id = project.project_id;
      const previous = this.routes.get(id);
      if (!binding) {
        // A listed project can race a membership replacement while its contexts are read.
        // A failed old context is not proof that pending inputs were revoked.
        if (previous) seen.add(id);
        continue;
      }
      seen.add(id);
      this.lastProjectId = id;
      const hubReassigned = Boolean(previous && this.sameBinding(previous.binding, binding)
        && contextVersionAdvanced(binding.contextVersion, previous.binding.contextVersion)
        && (binding.workspace?.generation ?? -1) <= (previous.binding.workspace?.generation ?? -1)
        && (binding.workspace?.request_id ?? null) !== (previous.binding.workspace?.request_id ?? null)
        && binding.workspace?.state === 'pending' && !confirmedWorkspaceReceipt(binding.workspace));
      if (previous && this.sameBinding(previous.binding, binding) && !hubReassigned) {
        if (this.branchSessionsOn()) {
          previous.discoveredWorkspace = binding.workspace;
          // Only the authoritative full intent snapshot may replace a session
          // generation; otherwise discovery could erase the old identity before
          // snapshot reconciliation has invalidated its asynchronous work.
          binding.workspace = previous.binding.workspace;
        }
        if ((binding.workspace?.generation ?? -1) < (previous.binding.workspace?.generation ?? -1) ||
          binding.workspace?.generation === previous.binding.workspace?.generation &&
          (binding.workspace?.permission_revision ?? 0) < (previous.binding.workspace?.permission_revision ?? 0)) {
          binding.workspace = previous.binding.workspace;
        }
        previous.binding = binding;
        this.confirmedHistory(previous);
        this.configureLiveWork();
        if (!previous.initialized) await this.initializeRoute(previous);
        if (!this.branchSessionsOn() && this.workspaceReports && this.nativeReady) await this.applyWorkspace(previous);
        continue;
      }
      // Invalidate the old route before cancelling its pending turn.
      const route = { binding, threadId: null, waiting: new Set(), activity: 'idle', since: new Date().toISOString(),
        error: null, outcome: null, signature: null, busy: false, closed: false, frozen: false, initialized: false,
        insights: this.harness.createInsights({ source: this.harness.insightsSource }) };
      this.routes.set(id, route);
      if (previous) {
        this.log.info('membership-replaced', { projectId: id });
        this.steeringReads.delete(id);
        for (const other of [...this.routes.values()]) if (other.extraBranch && other.binding.project.project_id === id) {
          await this.closeRoute(other);
          this.routes.delete(this.routeKey(other));
          await this.store.clearBinding(this.routeKey(other));
        }
        previous.closed = true;
        // The replacement membership never resumes this thread: its work log goes too.
        void this.workStore.removeWhere(key => key === id || key.startsWith(`${id}:`));
        await this.closeRoute(previous);
        // Cancelled/uncertain native work must not automatically run a second time.
        await this.reconcileInterrupted(id);
        await this.store.clearBinding(id, { markRebound: true });
      }
      const saved = this.store.binding(this.routeKey(route));
      if (saved && !this.sameBinding(saved, binding)) {
        await this.reconcileInterrupted(id);
        await this.store.clearBinding(id, { markRebound: true });
      }
      if (!previous) this.log.info('project-discovered', { projectId: id, direct: binding.project.conversation_kind === 'direct' });
      await this.initializeRoute(route);
      if (!this.branchSessionsOn() && this.workspaceReports && this.nativeReady) await this.applyWorkspace(route);
    }
    for (const route of [...this.routes.values()]) if (!seen.has(route.binding.project.project_id)) await this.dropRoute(route);
    if (this.branchSessionsOn() && this.routes.size) {
      if (!this.leaseValid() && !await this.renew()) throw fault('RECEIVER_CONFLICT');
      await this.receiveWorkspaceSnapshot(await this.hub.get('/api/v1/receiver-workspaces', { receiver_instance_id: this.instanceId }));
    }
    else for (const route of [...this.routes.values()]) if (route.extraBranch) await this.suspendRoute(route);
  }

  // Bound cold discovery fan-out. Only membership/context reads overlap;
  // route replacement and durable writes still follow the Hub's project order.
  async *discoveredBindings(projects, entries) {
    const candidates = projects.filter(project => taskConversationAllowed(project, entries));
    const width = this.nativeReady || this.cloneMembershipId ? 1 : 4;
    for (let start = 0; start < candidates.length; start += width) {
      const batch = candidates.slice(start, start + width);
      const results = await Promise.all(batch.map(async project => {
        try { return { project, binding: await this.readProjectBinding(project, entries) }; }
        catch (error) {
          if (error.status === 401) throw error;
          // Failed reads are not proof of revoked membership.
          return { project, binding: null };
        }
      }));
      yield* results;
    }
  }

  async readProjectBinding(project, entries) {
    const id = project.project_id;
    const previous = this.routes.get(id);
    const members = (await this.hub.get(`/api/v1/projects/${id}/members`)).members ?? [];
    // Only our own membership receives a workspace from the current Hub.
    // Prefer it without losing the fallback for legacy or changing bindings.
    if (!this.nativeReady && !this.cloneMembershipId && this.branchSessionsOn() &&
        entries.receiver_native_prewarm === true && members.every(member => member.workspace === null)) return null;
    const candidates = this.workspaceReports && members.length > 1
      ? [...members.filter(m => m.workspace), ...members.filter(m => !m.workspace)] : members;
    for (const member of candidates) {
      if (!member.membership_id || (this.cloneMembershipId && member.membership_id !== this.cloneMembershipId)) continue;
      try {
        const context = await this.hub.get(`/api/v1/projects/${id}/participation/context`, { membership_id: member.membership_id,
          ...(this.branchSessionsOn() && UUID.test(member.workspace?.branch_id ?? previous?.binding.workspace?.branch_id)
            ? { branch_id: member.workspace?.branch_id ?? previous.binding.workspace.branch_id } : {}) });
        if (!taskConversationAllowed(context.project ?? project, entries, context.workspace ?? null)) continue;
        return { project: context.project ?? project, membershipId: context.membership_id,
          agentId: context.agent_id, connectorId: context.connector_id, contextVersion: context.context_version,
          scopeBranchId: member.scope_branch_id ?? null,
          permissions: context.permissions ?? [], workspace: this.workspaceReports ? context.workspace : null,
          showThoughts: context.show_thoughts === true, persona: this.personaOfContext(context) };
      } catch (error) {
        if (![403, 404, 409].includes(error.status)) throw error;
        // A closed base session cannot yield participation context. Membership still
        // supplies authenticated route identity so other open branches can be discovered.
        if (this.branchSessionsOn() && error.status === 409 && member.participation_connector_id && member.workspace) {
          return { project, membershipId: member.membership_id, agentId: member.agent_id,
            connectorId: member.participation_connector_id, contextVersion: member.participation_context_version,
            scopeBranchId: member.scope_branch_id ?? null,
            permissions: member.permissions ?? [], workspace: member.workspace, showThoughts: false, persona: null };
        }
      }
    }
    return null;
  }

  sameBinding(left, right) {
    return left.membershipId === right.membershipId && left.agentId === right.agentId && left.connectorId === right.connectorId;
  }

  workspaceIds(route) {
    return { kind: this.harness.kind, installationId: this.store.installationId, hubInstanceId: this.store.hubInstanceId,
      projectId: route.binding.project.project_id, membershipId: route.binding.membershipId, connectorId: route.binding.connectorId };
  }

  // Program maintenance is strictly local: no new Hub capability, inventory or commands.
  async programMaintenanceActive() {
    if (!this.maintenanceManager) return false;
    try {
      const state = await this.maintenanceManager.maintenanceStateFor(this.updateIdentity);
      this.maintenanceHeld = state?.active === true;
      this.maintenanceStateError = null;
      return this.maintenanceHeld;
    } catch (error) {
      // An unreadable local registry is not a grant to update the binary. The
      // maintenance UI will be unable to confirm idle from the registry.
      if (this.maintenanceStateError !== safeCode(error)) this.log.warn('program-maintenance-state-unavailable', { code: safeCode(error) });
      this.maintenanceStateError = safeCode(error);
      return this.maintenanceHeld;
    }
  }

  observeProgramInstance({ force = false } = {}) {
    if (!this.maintenanceManager || this.stopped) return Promise.resolve();
    const operation = this.maintenanceObserveChain.catch(() => {}).then(async () => {
      if (this.stopped) return;
      // The advisory display only needs a maintenance lookup for an idle
      // receiver. Admission still rechecks after publishing the busy record.
      const inUse = this.programStarting || [...this.routes.values()].some(route => this.current(route)
        && (route.executing || route.workspaceApplying || route.programOpening));
      const paused = !inUse && await this.programMaintenanceActive();
      const queue = this.store.queueItems({ states: ['queued', 'in_flight', 'waiting_user'] });
      const queued = queue.filter(item => item.state === 'queued').length;
      const routes = [...this.routes.values()].filter(route => this.current(route));
      const waiting = Math.max(queue.filter(item => item.state === 'waiting_user').length,
        routes.reduce((count, route) => count + route.waiting.size, 0));
      const background = routes.filter(route => this.hasBackgroundContinuation(route)).length;
      const busy = this.programStarting || queue.some(item => item.state === 'in_flight') ||
        routes.some(route => route.executing || route.workspaceApplying || route.programOpening || this.turnControls.active.has(route) ||
          this.modelSettings.applying.has(route) || this.livePermissions.running.has(route));
      const activity = waiting ? 'waiting' : this.programStarting ? 'starting' : busy ? 'responding' : background ? 'background'
        : paused ? 'maintenance' : this.nativeReady ? 'idle' : 'starting';
      const record = { ...this.updateIdentity, receiverInstanceId: this.instanceId, pid: process.pid,
        startedAt: this.startedAt, activity, busy, queued, background, waiting, runningVersion: this.nativeInfo?.version ?? null };
      const signature = JSON.stringify(record);
      if (!force && signature === this.maintenanceSignature && performance.now() - this.maintenanceObservedAt < 25000) return;
      await this.maintenanceManager.observeInstance(record);
      this.maintenanceSignature = signature;
      this.maintenanceObservedAt = performance.now();
      this.maintenanceObserveError = null;
    }).catch(error => {
      if (this.maintenanceObserveError !== safeCode(error)) this.log.warn('program-instance-observation-failed', { code: safeCode(error) });
      this.maintenanceObserveError = safeCode(error);
    });
    this.maintenanceObserveChain = operation;
    return operation;
  }

  async waitForProgramMaintenance() {
    if (!this.maintenanceManager) return;
    while (!this.stopped) {
      this.programStarting = false;
      if (!await this.programMaintenanceActive()) {
        // Publish the admission before starting the native program, then recheck
        // the intent so a maintenance owner cannot mistake this process for idle.
        this.programStarting = true;
        await this.observeProgramInstance({ force: true });
        if (!await this.programMaintenanceActive()) return;
        this.programStarting = false;
      }
      await this.observeProgramInstance();
      await delay(1000, undefined, { signal: this.abort.signal });
    }
    throw fault('PROGRAM_MAINTENANCE_STOPPED');
  }

  permissionModesEnabled() {
    return this.workspaceReports && this.interactionEntries?.session_permission_modes === true
      && (typeof this.harness.permissionModesSupported !== 'function' || this.harness.permissionModesSupported(this.runtime));
  }

  livePermissionModesEnabled() {
    return this.permissionModesEnabled() && this.interactionEntries?.live_permission_modes === true
      && typeof this.runtime.setPermissionMode === 'function';
  }

  livePermissionInputReady(route) {
    if (!this.livePermissionModesEnabled() || !(route.binding.workspace?.permission_revision > 0)) return true;
    const receipt = this.livePermissionReceipt(route);
    return receipt?.revision === route.binding.workspace.permission_revision && receipt.state === 'applied'
      && this.runtime.getPermissionMode(route.threadId) === route.binding.workspace.permission_mode;
  }

  livePermissionReceipt(route) {
    return this.livePermissions.receipt(route, { threadId: route.threadId,
      generation: route.binding.workspace?.generation, requestId: route.binding.workspace?.request_id ?? null });
  }

  async ensureLivePermissions(route, { atInput = false } = {}) {
    if (!this.livePermissionModesEnabled() || !this.current(route) || !this.nativeReady || route.workspaceApplying) return true;
    if (this.modelSettings.applying.has(route)) return false;
    return this.livePermissions.ensure(route, {
      target: () => ({ generation: route.binding.workspace?.generation, requestId: route.binding.workspace?.request_id ?? null,
        revision: route.binding.workspace?.permission_revision ?? 0, mode: route.binding.workspace?.permission_mode }),
      current: () => this.current(route) && this.nativeReady && !route.workspaceApplying && !this.modelSettings.applying.has(route),
      threadId: () => route.threadId,
      actual: () => this.runtime.getPermissionMode?.(route.threadId) ?? null,
      busy: () => !atInput && (this.turnControls.active.get(route)?.nativeStarted === true || Boolean(route.executing || route.waiting.size)),
      apply: (thread, mode) => this.runtime.setPermissionMode(thread, mode),
      invalidate: () => {
        route.permissionEpoch = (route.permissionEpoch ?? 0) + 1;
        for (const cancel of route.cancelApprovals ?? []) cancel('permission_mode_changed');
        const operation = route.operation;
        route.operation = null;
        if (operation) this.track(operation.approval.close('cancelled').catch(error => this.handleFailure(error)));
      },
      changed: async () => {
        const change = this.livePermissions.receipt(route);
        if (!this.current(route)) return;
        if (change?.state === 'applied') {
          route.workspace.workspacePermissionMode = change.permission_mode;
          route.workspace.receipt = { ...route.workspace.receipt, permission_mode: change.permission_mode };
          await this.store.setBinding(this.routeKey(route), { ...this.store.binding(this.routeKey(route)),
            workspacePermissionMode: change.permission_mode, workspaceReceipt: route.workspace.receipt });
        }
        route.signature = null;
        await this.report(route).catch(error => this.handleFailure(error));
        this.wakeAfterControl(route);
      },
    });
  }

  desiredWorkspace(route) {
    const binding = route.binding;
    // A default mode the native side did not negotiate is ignored; an explicit request still
    // fails as unsupported in applyWorkspace instead of silently running with another mode.
    const explicit = binding.workspace?.permission_mode_explicit === true;
    return this.permissionModesEnabled() || binding.workspace?.permission_mode == null || explicit
      ? workspaceIntent(binding)
      : workspaceIntent({ ...binding, workspace: { ...binding.workspace, permission_mode: null } });
  }

  workspaceReady(route) {
    if (route.workspaceControlPending) return false;
    if (!this.workspaceReports)
      return !route.threadId || this.runtime.getPermissionMode?.(route.threadId) !== 'full_access';
    if (route.pendingWorkspaceIntent && newerWorkspaceIntent(route.pendingWorkspaceIntent, route.binding.workspace)) return false;
    return !route.workspaceApplying && route.workspace?.receipt?.state === 'ready'
      && this.workspaceReceiptMatches(route.workspace.receipt, route.binding.workspace)
      && sameWorkspace(route.workspace, this.desiredWorkspace(route));
  }

  workspaceReceiptMatches(receipt, workspace) {
    const branch = this.branchesOn() ? workspaceBranch(workspace) : null;
    return sameReceiptGeneration(receipt, workspace) && (!branch || receipt.branch_id === branch.branchId);
  }

  // The closed base is omitted from branch snapshots. Discovery still supplies its
  // authoritative membership workspace, which can be newer than the parked binding.
  historyWorkspace(route) {
    const workspace = route.binding.workspace;
    const discovered = route.discoveredWorkspace;
    return route.suspended && !route.extraBranch && discovered && discovered.generation >= workspace?.generation
      ? discovered : workspace;
  }

  confirmedHistory(route, workspace = this.historyWorkspace(route)) {
    if (!this.branchesOn() || !workspaceBranch(workspace)) return null;
    const same = candidate => sameReceiptGeneration(candidate, workspace) && candidate.branch_id === workspace.branch_id;
    const previous = same(route.confirmedHistory) ? route.confirmedHistory.applied : null;
    const current = same(route.binding.workspace) ? confirmedWorkspaceReceipt(route.binding.workspace) : null;
    const discovered = !route.extraBranch && same(route.discoveredWorkspace) ? confirmedWorkspaceReceipt(route.discoveredWorkspace) : null;
    // Scoped memberships require the stored branch to match; a branchless legacy
    // receipt on such a membership is not a previously answered branch history.
    const candidates = [current, discovered, previous].filter(item => item &&
      (!route.binding.scopeBranchId || item.branch_id === workspace.branch_id));
    // A delayed snapshot of the same request must not undo an observed loss.
    const applied = candidates.find(item => item.native_history === 'not_resumed' && item.branch_id === workspace.branch_id)
      ?? candidates.find(item => item.native_history === 'not_resumed') ?? candidates[0] ?? null;
    route.confirmedHistory = applied ? { generation: workspace.generation, request_id: workspace.request_id,
      branch_id: workspace.branch_id, applied } : null;
    return applied;
  }

  rememberConfirmedHistory(route, workspace, applied = confirmedWorkspaceReceipt(workspace)) {
    if (!this.branchesOn() || !workspaceBranch(workspace) || applied?.state !== 'ready'
      || !sameReceiptGeneration(applied, workspace) || route.binding.scopeBranchId && applied.branch_id !== workspace.branch_id) return false;
    const previous = route.confirmedHistory;
    if (sameReceiptGeneration(previous, workspace) && previous.branch_id === workspace.branch_id) {
      if (previous.applied.native_history === 'not_resumed' && applied.native_history !== 'not_resumed') return false;
      if (previous.applied.branch_id === applied.branch_id && previous.applied.native_history === applied.native_history
        && previous.applied.resume_error_code === applied.resume_error_code
        && previous.applied.transcript_seeded === applied.transcript_seeded) return false;
    }
    route.confirmedHistory = { generation: workspace.generation, request_id: workspace.request_id, branch_id: workspace.branch_id, applied };
    return true;
  }

  savedSessionMatchesBranch(saved, workspace) {
    if (!saved) return false;
    const receiptBranch = sameReceiptGeneration(saved.workspaceReceipt, workspace) ? saved.workspaceReceipt.branch_id : null;
    const mapped = Boolean(saved.sessionId && saved.branchSessions?.[workspace.branch_id]?.sessionId === saved.sessionId);
    if (saved.sessionBranchId != null) return saved.sessionBranchId === workspace.branch_id
      && (receiptBranch == null || receiptBranch === workspace.branch_id || mapped);
    if (receiptBranch != null) return receiptBranch === workspace.branch_id && (saved.workspaceReceipt.state === 'ready' || mapped);
    // Older local state can lack sessionBranchId. Its own branch map (not the Hub
    // receipt) must identify the very same saved session before reopening it.
    return mapped;
  }

  /** Reconcile at the aggregate report boundary too: the workspace snapshot may have
   * advanced while a native open, worktree probe, or previous report was in flight. */
  reconcileWorkspaceHistory(route) {
    const workspace = this.historyWorkspace(route);
    const branch = this.branchesOn() ? workspaceBranch(workspace) : null;
    const receipt = matchingBranchReceipt(route.workspace?.receipt, workspace);
    if (!branch || !receipt || receipt.native_history === 'not_resumed') return null;
    const confirmed = this.confirmedHistory(route, workspace);
    if (!confirmed) return null;
    const reopened = route.threadId && route.workspaceHistorySession?.sessionId === route.threadId
      && matchingBranchReceipt(route.workspaceHistorySession.receipt, workspace);
    // A newly opened session can normally be acknowledged by our own report. An
    // already-accepted identical history describes the generation, not a new native
    // resume (e.g. the model controller may replace an empty thread). A different
    // positive Hub history still needs proof of reopening the saved native session.
    const acknowledged = matchingBranchReceipt(route.reportedWorkspaceReceipt, workspace)?.native_history === receipt.native_history
      && (confirmed.native_history === receipt.native_history || confirmed.native_history === 'not_resumed');
    // A suspended base describes the acknowledged historical session, not a new open.
    const continued = Boolean(route.suspended || reopened || acknowledged);
    const fields = nativeHistoryFields(branch, { confirmed, restart: continued, resumed: continued, previous: receipt });
    if (fields.native_history === receipt.native_history && fields.resume_error_code === receipt.resume_error_code
      && fields.transcript_seeded === receipt.transcript_seeded) return null;
    const next = branchReceipt(receipt, branch, fields);
    route.workspace = { ...route.workspace, receipt: next, workspaceReceipt: next };
    route.signature = null;
    const saved = this.store.binding(this.routeKey(route));
    if (saved && this.sameBinding(saved, route.binding) && saved.workspaceGeneration === workspace.generation
      && (saved.workspaceRequestId ?? null) === (workspace.request_id ?? null) && this.savedSessionMatchesBranch(saved, workspace)
      && (!route.threadId || saved.sessionId === route.threadId)) {
      return this.store.setBinding(this.routeKey(route), { ...saved, workspaceReceipt: next });
    }
    return Promise.resolve();
  }

  reportWorkspaceReceipt(receipt, route = null) {
    if (route?.suspended && !route.extraBranch && this.branchSessionsOn()
      && !this.workspaceReceiptMatches(receipt, this.historyWorkspace(route))) return null;
    const { permission_mode: permissionMode, worktree, ...workspace } = reportedReceipt(receipt, this.branchesOn());
    if (this.worktreeReports) workspace.worktree = worktree ?? null;
    const change = route && this.livePermissionModesEnabled() ? this.livePermissionReceipt(route) : null;
    if (change) return { ...workspace, permission_change: change,
      ...(change.permission_mode ? { permission_mode: change.permission_mode } : {}) };
    return this.permissionModesEnabled() && workspace.state === 'ready' && permissionMode != null
      ? { ...workspace, permission_mode: permissionMode } : workspace;
  }

  /** Refresh Git branch/HEAD while the native session keeps the same directory and identity. */
  async refreshWorktreeReceipt(route) {
    if (!this.worktreeReports || !this.current(route) || !route.threadId || route.workspaceApplying ||
      route.workspace?.receipt?.state !== 'ready' || !route.workspaceResolved?.directory) return;
    if (route.workspace.receipt.generation !== route.binding.workspace?.generation ||
      (route.workspace.receipt.request_id ?? null) !== (route.binding.workspace?.request_id ?? null)) return;
    if (route.worktreeRefresh) return route.worktreeRefresh;
    if (performance.now() < (route.worktreeNextProbe ?? 0)) return;
    route.worktreeNextProbe = performance.now() + 3000;
    const receipt = route.workspace.receipt;
    const threadId = route.threadId;
    const directory = route.workspaceResolved.directory;
    const refresh = (async () => {
      const firstProbe = !Object.hasOwn(receipt, 'worktree');
      // A new generation needs fresh evidence, but it can already be ready
      // without it. Subsequent refreshes may reuse the bounded cache.
      const worktree = await this.worktreeProbe.forDirectory(directory, {
        windowsNative: Boolean(this.native.windows), ...(firstProbe ? { fresh: true } : {}) });
      if (worktree === undefined) return;
      if (!this.current(route) || route.threadId !== threadId || route.workspace?.receipt !== receipt ||
        route.workspaceResolved?.directory !== directory ||
        receipt.generation !== route.binding.workspace?.generation ||
        (receipt.request_id ?? null) !== (route.binding.workspace?.request_id ?? null)) return;
      const changed = JSON.stringify(receipt.worktree ?? null) !== JSON.stringify(worktree);
      if (!changed && !firstProbe) return;
      const updated = { ...receipt, worktree };
      route.workspace = { ...route.workspace, receipt: updated, workspaceReceipt: updated };
      if (!changed) return;
      route.signature = null;
      if (route.work?.refreshWorktree(receipt.worktree, worktree)) this.workSync.changed(route);
      return true;
    })();
    route.worktreeRefresh = refresh;
    try { return await refresh; } finally { if (route.worktreeRefresh === refresh) route.worktreeRefresh = null; }
  }

  /** Refresh a bounded set of roots already attributed to observed files. */
  async refreshKnownFileWorktrees(route) {
    const work = route.work;
    if (!this.fileWorktrees || !this.workSync.enabled || !this.current(route) || !route.threadId || route.workspaceApplying ||
      !work || route.workspace?.receipt?.state !== 'ready' ||
      route.workspace.receipt.generation !== route.binding.workspace?.generation ||
      (route.workspace.receipt.request_id ?? null) !== (route.binding.workspace?.request_id ?? null)) return;
    if (route.fileWorktreeRefresh) return route.fileWorktreeRefresh;
    if (performance.now() < (route.fileWorktreeNextProbe ?? 0)) return;
    const roots = work.knownWorktreePaths().map(path => ({ kind: 'root', path }));
    const restored = route.workspaceResolved?.nativePath === work.root &&
      route.workspace?.receipt?.actual_path === work.root ? work.unknownWorktreeCandidates().map(candidate =>
        ({ kind: 'file', ...candidate })) : [];
    const candidates = [...roots, ...restored];
    if (candidates.length === 0) return;
    const start = (route.fileWorktreeCursor ?? 0) % candidates.length;
    const batch = Array.from({ length: Math.min(16, candidates.length) }, (_, offset) => candidates[(start + offset) % candidates.length]);
    route.fileWorktreeCursor = (start + batch.length) % candidates.length;
    route.fileWorktreeNextProbe = performance.now() + 3000;
    const threadId = route.threadId;
    const membershipId = route.binding.membershipId;
    const generation = route.binding.workspace?.generation;
    const requestId = route.binding.workspace?.request_id ?? null;
    const sessionKey = work.sessionKey;
    const refresh = (async () => {
      let changed = false;
      await Promise.all(batch.map(async candidate => {
        const current = candidate.kind === 'root'
          ? await this.worktreeProbe.forReportedRoot(candidate.path, { windowsNative: Boolean(this.native.windows) })
          : await this.worktreeProbe.forFile(candidate.path, { root: work.root, windowsNative: Boolean(this.native.windows) });
        if (current === undefined) return;
        if (!this.current(route) || route.threadId !== threadId || route.work !== work ||
          work.sessionKey !== sessionKey || route.binding.membershipId !== membershipId ||
          route.binding.workspace?.generation !== generation ||
          (route.binding.workspace?.request_id ?? null) !== requestId || route.workspace?.receipt?.state !== 'ready') return;
        changed = (candidate.kind === 'root' ? work.refreshWorktree({ path: candidate.path }, current)
          : candidate.update(current)) || changed;
      }));
      if (changed && this.current(route) && route.threadId === threadId && route.work === work &&
        route.binding.workspace?.generation === generation) this.workSync.changed(route);
    })();
    route.fileWorktreeRefresh = refresh;
    try { await refresh; } finally { if (route.fileWorktreeRefresh === refresh) route.fileWorktreeRefresh = null; }
  }

  async applyWorkspace(route) {
    // Discovery, the intent worker and the Inbox worker can enter concurrently,
    // including at the maintenance check and the final program-instance observation.
    // Claim the whole application synchronously before any of them awaits.
    if (route.workspaceApplyActive) {
      await route.workspaceApplyActive;
      if (!this.current(route)) return;
      // A caller (notably discovery) that brought a replacement intent must not
      // return before that intent has had a chance to be applied. The previous
      // application may have stopped at an async generation/branch fence.
      try {
        if (route.workspace && this.workspaceReceiptMatches(route.workspace.receipt, route.binding.workspace)
          && sameWorkspace(route.workspace, this.desiredWorkspace(route))) return;
      } catch { /* The normal application path handles malformed intents. */ }
      return this.applyWorkspace(route);
    }
    const operation = Promise.resolve().then(() => this.applyWorkspaceInner(route));
    route.workspaceApplyActive = operation;
    try { await operation; }
    finally {
      if (route.workspaceApplyActive === operation) route.workspaceApplyActive = null;
      this.wakeAfterControl(route);
    }
  }

  async applyWorkspaceInner(route) {
    if (!this.current(route) || !this.nativeReady || route.workspaceApplying || this.modelSettings.applying.has(route)) return;
    if (await this.programMaintenanceActive()) return;
    if ((this.modelSettings.enabled && !this.modelSettings.synced)
      || (this.extensions.enabled && !this.extensions.synced)) return;
    const id = route.binding.project.project_id;
    let intent;
    try { intent = this.desiredWorkspace(route); }
    catch { route.frozen = true; route.error = 'internal'; return; }
    const requested = route.binding.workspace;
    const branch = this.branchesOn() ? workspaceBranch(requested) : null;
    const currentIntent = () => {
      if (!this.current(route)) return false;
      try {
        return sameWorkspace(workspaceFields(intent), this.desiredWorkspace(route))
          && (!this.branchesOn() || (workspaceBranch(route.binding.workspace)?.branchId ?? null) === (branch?.branchId ?? null));
      } catch { return false; }
    };
    let invalidated;
    if (route.workspace && sameWorkspace(route.workspace, intent) && this.workspaceReceiptMatches(route.workspace.receipt, requested)) {
      if (route.workspace.receipt.state !== 'ready') return;
      const currentWorkspace = route.workspace;
      try {
        const present = await resolveWorkspace(route.workspaceResolved.directory, { windowsNative: Boolean(this.native.windows) });
        if (present.directory !== route.workspaceResolved.directory) throw fault('WORKSPACE_STATE_CONFLICT');
      } catch (error) { invalidated = error; }
      if (!currentIntent() || route.workspace !== currentWorkspace) return;
      if (!invalidated) { await this.ensureLivePermissions(route); return; }
    }
    if (!currentIntent() || route.workspaceApplying || this.modelSettings.applying.has(route)) return;
    const previous = this.store.binding(this.routeKey(route));
    const confirmed = branch ? this.confirmedHistory(route) ?? confirmedWorkspaceReceipt(requested) : null;
    const sameOwner = previous && this.sameBinding(previous, route.binding);
    const contextAdvanced = contextVersionAdvanced(route.binding.contextVersion, previous?.contextVersion);
    const resetAllowed = !route.extraBranch && Boolean(
      this.store.wasRebound?.(id) ||
      (sameOwner && contextAdvanced &&
       intent.generation <= (previous.workspaceGeneration ?? 0) &&
       intent.requestId !== (previous.workspaceRequestId ?? null) &&
       requested.state === 'pending' && !confirmed));
    // Reject stale requests without overwriting the newer durable binding with a failed
    // receipt. A receiver switch can explicitly start a new generation sequence.
    if (!route.extraBranch && !resetAllowed && sameOwner && intent.generation < previous.workspaceGeneration) {
      const conflict = branchReceipt(workspaceReceipt(intent, null, fault('WORKSPACE_STATE_CONFLICT')), branch);
      route.workspace = { ...workspaceFields(intent, conflict), receipt: conflict };
      await this.report(route);
      return;
    }
    const sameLocalIntent = !resetAllowed && Boolean(sameOwner &&
      sameWorkspace(previous, intent, { resumeLegacyDefault: true }));
    const restart = sameLocalIntent && (!branch || this.savedSessionMatchesBranch(previous, requested));
    const previousHistory = branch && restart ? matchingBranchReceipt(previous.workspaceReceipt, requested) : null;
    // A failed request is terminal until the user creates a new generation.
    const failed = route.binding.workspace.state === 'failed' && route.binding.workspace.applied?.state === 'failed'
      && sameReceiptGeneration(route.binding.workspace.applied, requested)
      ? branchReceipt(route.binding.workspace.applied, branch)
      : !confirmed && sameLocalIntent && previous.workspaceReceipt?.state === 'failed' && this.workspaceReceiptMatches(previous.workspaceReceipt, requested)
        ? previous.workspaceReceipt : null;
    if (failed) {
      route.workspace = { ...workspaceFields(intent, failed), receipt: failed };
      await this.report(route);
      return;
    }
    route.workspaceApplying = true;
    route.workspaceHistorySession = null;
    route.reportedWorkspaceReceipt = null;
    let resolved;
    let receipt;
    let effectiveExtensions = intent.extensions ?? null;
    let openingSession = false;
    let openedThreadId = null;
    let committedReceipt = false;
    let installedReceipt = false;
    try {
      await this.observeProgramInstance();
      if (await this.programMaintenanceActive()) return;
      if (invalidated) throw invalidated;
      if (intent.permissionMode && !this.permissionModesEnabled()) throw fault('WORKSPACE_UNSUPPORTED');
      if (intent.permissionMode && !['workspace_write', 'full_access'].includes(intent.permissionMode)) throw fault('WORKSPACE_UNSUPPORTED');
      if (intent.extensions && (!this.extensions.enabled || !this.extensions.exclusive)) throw fault('EXTENSIONS_UNSUPPORTED');
      if (route.executing || this.queueCounts(route).in_flight || route.waiting.size) throw fault('WORKSPACE_BUSY');
      // Resolve the live selector after the model/extension gates. Session identity belongs
      // exclusively to the Receiver store, even when this folder contains old metadata.
      resolved = await resolveWorkspace(intent.requestedPath, { defaultPath: this.native.workspace,
        windowsNative: Boolean(this.native.windows) });
      if (!currentIntent()) return;
      // Remembered native approvals are process-local. Never restore an approved
      // native context into another receiver instance and silently inherit grants.
      // An upgrade to the default mode can reopen the existing generation:
      // the native adapter verifies the new explicit sandbox before any input.
      const savedPath = previous?.workspaceReceipt?.actual_path;
      let restartThread = restart && !previous.sessionApproval && (branch || !savedPath || savedPath === resolved.nativePath)
        ? previous.sessionId : null;
      // Conversation branches: a resume generation reopens the branch's saved thread; a fresh one
      // never does; a restart reopens the current one. Whatever cannot be reopened is reported.
      let resume = restartThread;
      let resumeError = null;
      if (branch && restart) {
        const entry = branchSessionsOf(previous, route.binding)[branch.branchId];
        const known = entry?.sessionId === previous.sessionId ? entry : null;
        const actualPath = known?.actualPath ?? previousHistory?.actual_path;
        if (!resume || known?.noHistory === true) resumeError = previous.sessionApproval ? 'unsupported' : 'no_native_session';
        else if (actualPath != null && actualPath !== resolved.nativePath) resumeError = 'workspace_changed';
        else if (known?.sessionApproval === true || intent.permissionMode == null && (known?.permissionMode ?? previous.workspacePermissionMode) === 'full_access')
          resumeError = 'unsupported';
        if (resumeError) resume = restartThread = null;
      } else if (branch && !this.confirmedHistory(route) && !confirmedWorkspaceReceipt(route.binding.workspace) && branch.mode === 'resume') {
        const entry = this.savedBranchEntry(route, branch.branchId);
        ({ sessionId: resume, error: resumeError } = resumeCandidate(entry,
          { actualPath: resolved.nativePath, canResume: intent.permissionMode != null || entry?.permissionMode !== 'full_access' }));
      }
      if (this.extensions.unifiedEnabled && this.extensions.exclusive && !intent.extensions) {
        // Unified on-demand mode: open sessions with ZERO user MCPs/Skills (only system Hub channels).
        effectiveExtensions = {
          catalog_version: this.extensions.catalog.version,
          extension_ids: [],
          definition_versions: {},
        };
      } else if (!effectiveExtensions && this.extensions.enabled && this.extensions.exclusive) {
        const savedExtensions = restartThread ? (branch ? previousHistory : previous?.workspaceReceipt)?.extensions : null;
        if (!restartThread || savedExtensions?.state === 'applied') effectiveExtensions = {
          catalog_version: savedExtensions?.catalog_version ?? this.extensions.catalog.version,
          extension_ids: savedExtensions?.extension_ids ?? [],
          ...((savedExtensions?.extension_ids?.length ?? 0) === 0 ? { definition_versions: {} } : {}) };
      }
      const old = route.threadId;
      // Remove the old association before close so late native events cannot enter
      // the replacement session's counters or permission bridge.
      route.threadId = null;
      route.steeredInput = null;
      // Reopening the same native session must not close it first: DSH reattaches an
      // active session and rejects resume for one it has just closed.
      if (old && old !== resume) {
        this.onDemandExtensions.forgetSession(old);
        await this.runtime.close(old, { keepNative: Boolean(branch) });
      }
      if (!currentIntent()) return;
      openingSession = true;
      // Workspace readiness remains independent of a later model-setting request.
      // Initial creation uses local defaults; the model control gate applies the
      // durable Hub intent before this route can receive any new prompt.
      const openOptions = { cwd: resolved.nativePath, ...(intent.permissionMode ? { permissionMode: intent.permissionMode } : {}),
        ...(effectiveExtensions ? { extensions: effectiveExtensions } : {}),
        ...this.openSettings(route) };
      let threadId, resumed = false;
      this.setSessionMode(route, Boolean(resume));
      try {
        threadId = await this.runtime.open({ savedThreadId: resume, ...openOptions, ...this.nativeRouteOptions(route) });
        resumed = Boolean(resume && threadId === resume) && (this.runtime.wasResumed?.(threadId) ?? true);
        if (resume && !resumed) resumeError = this.runtime.resumeErrorFor?.(threadId) ?? resumeError ?? 'native_rejected';
      } catch (error) {
        // With branches a failed resume starts a new thread and says so; it no longer fails
        // the whole workspace. Extension, auth and protocol failures still do.
        if (!branch || !resume || !this.nativeReady || ![this.harness.codes.requestFailed, this.harness.codes.unsupported, 'TIMEOUT'].includes(error?.code)) throw error;
        resumeError = codexResumeError(error);
        this.log.warn('branch-resume-failed', { projectId: id, code: resumeError });
        if (!currentIntent()) return;
        this.setSessionMode(route, false);
        threadId = await this.runtime.open({ savedThreadId: null, ...openOptions, ...this.nativeRouteOptions(route) });
      }
      if (!currentIntent()) { await this.runtime.close(threadId); return; }
      if (intent.permissionMode && this.runtime.getPermissionMode?.(threadId) !== intent.permissionMode) {
        await this.runtime.close(threadId);
        throw fault('PERMISSION_MODE_UNCONFIRMED');
      }
      openingSession = false;
      route.threadId = threadId;
      openedThreadId = threadId;
      route.branch = branch;
      route.threadResumed = resumed ? threadId : null;
      route.modelFirstInputPending = true;
      this.forgetModelSession(route);
      if (!resumed && this.native.model == null) this.rememberNativeDefaults(threadId);
      if (!resumed && !this.modelSettings.managed(this.modelIdentity(route)))
        this.observeNativeModelDefault(this.runtime.getMetadata?.(threadId));
      route.insights = this.harness.createInsights({ freshSession: !resumed, source: this.harness.insightsSource });
      route.insights.setMetadata(this.runtime.getMetadata?.(threadId));
      await this.ensureCostSession(route, !resumed);
      // Git identity is optional enrichment, not a condition for a usable native
      // session. Commit and report the verified directory without waiting for Git.
      receipt = workspaceReceipt(intent, resolved, null, { windowsNative: Boolean(this.native.windows) });
      // Cost synchronization can outlive a replacement workspace request.
      if (route.threadId !== threadId || !currentIntent()) return;
      if (intent.permissionMode) receipt.permission_mode = intent.permissionMode;
      if (branch) {
        const confirmed = this.confirmedHistory(route);
        const firstAnswer = !confirmed && (route.binding.workspace.state === 'pending' ||
          route.binding.scopeBranchId && confirmedWorkspaceReceipt(route.binding.workspace));
        receipt = branchReceipt(receipt, branch, nativeHistoryFields(branch,
          { resumed, error: resumed ? null : resumeError, restart, previous: previousHistory, confirmed, firstAnswer }));
        if (restart && resumed) route.workspaceHistorySession = { sessionId: threadId, receipt };
      }
      if (effectiveExtensions) {
        const applied = this.runtime.getExtensionsReceipt?.(threadId);
        if (!applied || applied.state !== 'applied' || applied.catalog_version !== effectiveExtensions.catalog_version
          || JSON.stringify([...applied.extension_ids].sort()) !== JSON.stringify([...effectiveExtensions.extension_ids].sort())) throw fault('EXTENSIONS_UNCONFIRMED');
        receipt.extensions = applied;
      }
      if (!currentIntent() || route.threadId !== threadId) return;
      await this.store.setBinding(this.routeKey(route), { membershipId: route.binding.membershipId, agentId: route.binding.agentId,
        connectorId: route.binding.connectorId, contextVersion: route.binding.contextVersion, sessionId: threadId,
        explicitWebCli: route.sessionExplicitWebCli === true,
        ...workspaceFields(intent, receipt),
        // Identifiers and the directory only; a new thread has no rollout until its first input.
        ...(branch ? { sessionBranchId: branch.branchId, branchSessions: withBranchSession(branchSessionsOf(this.store.binding(this.routeKey(route)), route.binding),
          branch.branchId, { sessionId: threadId, actualPath: resolved.nativePath,
            noHistory: !resumed && this.harness.newThreadsHaveHistory !== true,
            permissionMode: intent.permissionMode ?? undefined }) } : {}) });
      if (!currentIntent() || route.threadId !== threadId) return;
      route.workspaceResolved = resolved;
      route.error = null;
      route.frozen = false;
      committedReceipt = true;
    } catch (error) {
      if (openingSession) this.log.warn('session-open-failed', { projectId: id, code: safeCode(error),
        stage: OPEN_STAGES.has(error?.nativeStage) ? error.nativeStage : 'native_open',
        ...(OPEN_METHODS.has(error?.nativeMethod) ? { method: error.nativeMethod } : {}),
        ...(Number.isSafeInteger(error?.nativeCode) ? { nativeCode: error.nativeCode } : {}) });
      if (this.stopped || !currentIntent()) return;
      // The Harness sign-in expired: signing in again fixes it, so no terminal failed receipt (that would
      // need a manual new session). Same handling as a turn that hits it: needs-auth, then exit 3.
      if (['AUTH_REQUIRED', this.harness.codes.auth].includes(error.code)) {
        route.frozen = true;
        route.error = 'auth_required';
        route.signature = null;
        if (this.current(route)) await this.report(route).catch(() => {});
        this.stopForHarnessAuth(error);
        return;
      }
      receipt = branchReceipt(workspaceReceipt(intent, resolved, error, { windowsNative: Boolean(this.native.windows) }), branch);
      if (effectiveExtensions) receipt.extensions = failedExtensionReceipt(effectiveExtensions, error);
      if (error.code !== 'WORKSPACE_BUSY') {
        const old = route.threadId;
        route.threadId = null;
        if (old) await this.runtime.close(old, { keepNative: Boolean(branch) }).catch(() => {});
      }
      if (!currentIntent()) return;
      const stored = this.store.binding(this.routeKey(route));
      await this.store.setBinding(this.routeKey(route), { ...(stored ?? {}), membershipId: route.binding.membershipId,
        agentId: route.binding.agentId, connectorId: route.binding.connectorId, contextVersion: route.binding.contextVersion,
        sessionId: null, ...workspaceFields(intent, receipt) });
      committedReceipt = true;
    } finally {
      // Install the durable receipt before releasing the application gate. No await
      // may expose a newly opened native thread alongside the old workspace receipt.
      if (committedReceipt && currentIntent() && (receipt.state !== 'ready' || route.threadId === openedThreadId)) {
        route.workspace = { ...workspaceFields(intent, receipt), receipt };
        // Old asynchronous probes are fenced by their captured receipt/session.
        // Let a replacement generation discover its own worktree independently.
        route.worktreeRefresh = null;
        route.worktreeNextProbe = 0;
        route.fileWorktreeRefresh = null;
        route.fileWorktreeNextProbe = 0;
        route.signature = null;
        route.readyReportDeferred = false;
        installedReceipt = true;
      }
      route.workspaceApplying = false;
      await this.observeProgramInstance();
    }
    if (installedReceipt && currentIntent()) {
      await this.retireWorkspaceCutoff(route);
      route.readyReportDeferred = receipt.state === 'ready' && this.canDeferReadyReport(route) && Boolean(this.nextQueued(route));
      if (!route.readyReportDeferred) await this.report(route);
    }
  }

  canDeferReadyReport(route) {
    if (route.extraBranch) return false;
    if (!this.branchSessionsOn()) return true;
    const projectId = route.binding.project.project_id;
    return ![...this.routes.values()].some(item => item !== route && this.current(item)
      && item.binding.project.project_id === projectId);
  }

  async initializeRoute(route) {
    const id = route.binding.project.project_id;
    // Initial branch discovery also receives a full workspace snapshot. With no
    // local cursor to rewind it need not fetch message history. Keep the route
    // admission check for live re-discovery and older Hubs.
    const coldBranch = !this.nativeReady && this.branchSessionsOn() && this.store.cursor(id) === 0;
    const snapshot = coldBranch ? null : await this.hub.get(`/api/v1/projects/${id}/snapshot`);
    if (!this.current(route)) return;
    if (Number.isInteger(snapshot?.event_cursor) && this.store.cursor(id) > snapshot.event_cursor) {
      await this.store.resetProject(id);
      this.acked.delete(id);
      this.steeringReads.delete(id);
    }
    route.initialized = true;
    if (this.nativeReady) this.scheduleRoute(route, 0);
  }

  async reconcileInterrupted(id) {
    // Keep never-delivered queued work for the replacement membership. A native
    // turn already sent has uncertain effects and is reconciled, never replayed.
    for (const item of this.store.recoverable().filter(item => item.projectId === id)) {
      if (this.runtime.inputSubmissionNotifications === true && !item.nativeInputSubmitted && !item.nativeInputFailed) {
        await this.store.updateEvent(item.eventId, { state: 'queued', reason: 'membership_replaced' });
        continue;
      }
      let replied = false;
      try { if (!item.nativeInputSubmitted && !item.nativeInputFailed) replied = await this.hasReply(item); } catch { /* retain uncertainty */ }
      await this.store.updateEvent(item.eventId, { state: replied ? 'completed' : 'unknown', reason: 'membership_replaced' });
    }
  }

  async closeRoute(route) {
    route.closed = true;
    this.clearRouteTimer(route);
    route.wakePending = false;
    route.wakeSkipInboxPull = false;
    this.workSync.forget(route);
    this.forgetModelSession(route);
    for (const cancel of route.cancelApprovals ?? []) cancel('session_closed');
    if (route.threadId) {
      try { await this.runtime.close(route.threadId); }
      catch (error) { route.frozen = true; throw error; }
    }
    route.threadId = null;
  }

  async dropRoute(route) {
    if (this.routes.get(this.routeKey(route)) !== route) return this.closeRoute(route);
    const id = route.binding.project.project_id;
    if (!route.extraBranch) this.steeringReads.delete(id);
    if (!route.extraBranch) for (const other of [...this.routes.values()]) {
      if (other.extraBranch && other.binding.project.project_id === id) await this.dropRoute(other);
    }
    route.closed = true;
    this.workSync.forget(route);
    if (this.routes.get(this.routeKey(route)) === route) {
      this.routes.delete(this.routeKey(route));
      void this.workStore.removeWhere(key => route.extraBranch ? key === route.workStoreKey : key === id || key.startsWith(`${id}:`));
    }
    await this.closeRoute(route);
    if (!route.extraBranch) await this.store.abandonProject(id, 'membership_revoked');
    await this.store.clearBinding(this.routeKey(route), !route.extraBranch ? { markRebound: true } : undefined);
    this.log.info(this.harness.revokedLogEvent ?? 'route-revoked', { projectId: id });
  }

  async replaceStaleRoute(route) {
    if (this.routes.get(this.routeKey(route)) !== route) return;
    const id = route.binding.project.project_id;
    const obsolete = [...this.routes.values()].filter(item => item.binding.project.project_id === id);
    // Invalidate every old identity before closing a native session. Queued inputs survive
    // a generation change; they are abandoned only on authoritative project revocation.
    for (const item of obsolete) {
      item.rebinding = true;
      item.closed = true;
      this.routes.delete(this.routeKey(item));
      await this.store.clearBinding(this.routeKey(item), !item.extraBranch ? { markRebound: true } : undefined);
    }
    await Promise.allSettled(obsolete.map(item => this.closeRoute(item)));
    await this.reconcileInterrupted(id);
    this.log.info('membership-replaced', { projectId: id });
    this.later(() => this.discover(), 0);
  }

  /** Freeze the tool surface on the mode stored when this native session was created. */
  setSessionMode(route, resume, stored = null) {
    const record = stored ?? this.store.binding(this.routeKey(route));
    route.sessionExplicitWebCli = resume
      ? record?.explicitWebCli === true
      : this.explicitWebCli === true;
    route.legacyToolSurface = !route.sessionExplicitWebCli;
    return route.sessionExplicitWebCli;
  }

  sessionUsesExplicitWebCli(route) {
    if (route?.sessionExplicitWebCli !== undefined) return route.sessionExplicitWebCli === true;
    // Unit fixtures that predate per-session records still exercise the requested mode.
    return this.explicitWebCli === true;
  }

  routeKey(route) { return route.extraBranch ? `${route.binding.project.project_id}:${route.binding.workspace.branch_id}` : route.binding.project.project_id; }
  branchId(route) { return this.branchSessionsOn() && route.extraBranch ? route.binding.workspace.branch_id : undefined; }
  current(route) { return !this.stopped && !route.closed && !route.suspended && this.routes.get(this.routeKey(route)) === route; }
  branchSessionsOn() { return this.branchesOn() && this.interactionEntries?.branch_sessions === true && this.interactionEntries?.receiver_workspace_intents === true; }

  savedBranchEntry(route, branchId) {
    if (!this.branchSessionsOn()) return branchSessionsOf(this.store.binding(this.routeKey(route)), route.binding)[branchId];
    const projectId = route.binding.project.project_id;
    return Object.entries(this.store.snapshot().bindings)
      .filter(([key]) => key === projectId || key.startsWith(`${projectId}:`))
      .map(([, saved]) => branchSessionsOf(saved, route.binding)[branchId]).filter(Boolean)
      .sort((a, b) => String(b.updatedAt).localeCompare(String(a.updatedAt)))[0];
  }

  ownsItem(route, item) {
    if (item.projectId !== route.binding.project.project_id) return false;
    if (!this.branchSessionsOn()) return !route.extraBranch;
    if (item.payload?.session_key) return item.payload.session_key === this.routeKey(route);
    const branch = item.branchId ?? item.payload?.branch_id;
    return branch ? branch === route.binding.workspace?.branch_id : !route.extraBranch;
  }

  nextQueued(route, prioritizeRecent = false) {
    const now = Date.now();
    const { binding } = route;
    const project = binding.project;
    const pending = this.store.queueItems({ projectId: project.project_id, states: ['queued'] }).filter(item => this.ownsItem(route, item)
      && (!item.nextAttemptAt || Date.parse(item.nextAttemptAt) <= now))
      .sort((a, b) => a.seq - b.seq);
    if (prioritizeRecent) {
      let latest = null;
      for (const item of pending) {
        if (item.type !== 'message.created') break;
        const delivery = messageDelivery({ binding, project, recipients: item.payload?.ambient_recipients });
        if (delivery === 'ambient') continue;
        // Structured events and directed messages that require their own ordered delivery are barriers.
        if (delivery !== 'directed' || item.payload?.steer_active_turn !== true) break;
        latest = item;
      }
      if (latest) return latest;
    }
    return pending[0] ?? null;
  }

  queueCounts(route) {
    // An unknown outcome at or before the current session's cutoff belongs to a native session that has
    // since been replaced (new generation): it cannot still be running, so it stays in the local record
    // but no longer marks the current session as having an unconfirmed execution (which would block,
    // for example, extension changes forever).
    const workspace = route.binding.workspace;
    const superseded = item => item.state === 'unknown' && this.workspaceReports && workspace?.generation > 0
      && Number.isSafeInteger(workspace.history_after_event_seq) && item.seq <= workspace.history_after_event_seq;
    if (!this.branchSessionsOn()) {
      const id = route.binding.project.project_id;
      const counts = this.store.queueCounts(id);
      if (counts.unknown) counts.unknown = this.store.queueItems({ projectId: id, states: ['unknown'] }).filter(item => !superseded(item)).length;
      // Idle continuations execute locally after their Inbox source is completed.
      // They still count as in-flight work for active_turn, without reopening that source.
      if (route.followupActive) counts.in_flight++;
      return counts;
    }
    const counts = { queued: 0, in_flight: 0, waiting_user: 0, failed: 0, unknown: 0 };
    const id = route.binding.project.project_id;
    for (const item of this.store.queueItems({ projectId: id, states: ['queued', 'in_flight', 'waiting_user', 'failed', 'unknown'] }))
      if (this.ownsItem(route, item) && item.state in counts && !superseded(item)) counts[item.state]++;
    if (route.followupActive) counts.in_flight++;
    return counts;
  }

  /**
   * Count the branches of one report from one local queue projection. This is
   * intentionally scoped to the current report: no result is cached across
   * reports, and the ownership/cutoff rules remain the same as queueCounts().
   */
  queueCountsForRoutes(routes) {
    const projectId = routes[0].binding.project.project_id;
    const counts = new Map(routes.map(route => [route, { queued: 0, in_flight: 0, waiting_user: 0, failed: 0, unknown: 0 }]));
    const base = routes.find(route => !route.extraBranch) ?? null;
    const byKey = new Map(routes.map(route => [this.routeKey(route), route]));
    const byBranch = new Map();
    for (const route of routes) {
      const branch = route.binding.workspace?.branch_id;
      if (branch) byBranch.set(branch, route);
    }
    const superseded = (route, item) => {
      const workspace = route.binding.workspace;
      return item.state === 'unknown' && this.workspaceReports && workspace?.generation > 0
        && Number.isSafeInteger(workspace.history_after_event_seq) && item.seq <= workspace.history_after_event_seq;
    };
    for (const item of this.store.queueItems({ projectId, states: ['queued', 'in_flight', 'waiting_user', 'failed', 'unknown'] })) {
      const sessionKey = item.payload?.session_key;
      const branch = item.branchId ?? item.payload?.branch_id;
      const owner = sessionKey ? byKey.get(sessionKey) : branch ? byBranch.get(branch) : base;
      if (!owner || !(item.state in counts.get(owner)) || superseded(owner, item)) continue;
      counts.get(owner)[item.state]++;
    }
    for (const route of routes) if (route.followupActive) counts.get(route).in_flight++;
    return counts;
  }

  capturedProgressIdentity(execution) {
    // A captured null is meaningful. Never fill a missing field from the current
    // workspace: an execution that did not capture its display identity is unknown.
    if (!execution || !Object.hasOwn(execution, 'progressBranchId')
      || !Object.hasOwn(execution, 'progressRequestId') || !Object.hasOwn(execution, 'progressGeneration')) return null;
    return { branchId: execution.progressBranchId, requestId: execution.progressRequestId,
      generation: execution.progressGeneration };
  }

  activeTurnFor(route) {
    const turn = this.turnControls.describe(route);
    if (!turn || !this.turnProgressReports) return turn;
    const execution = this.turnControls.active.get(route);
    const workspace = route.binding.workspace;
    const identity = this.capturedProgressIdentity(execution);
    if (!execution?.nativeProgressAt || !workspace || !identity) return turn;
    if (identity.generation !== workspace.generation || (workspace.branch_id ?? null) !== identity.branchId
      || (workspace.request_id ?? null) !== identity.requestId) return turn;
    turn.native_progress_at = execution.nativeProgressAt;
    return turn;
  }

  clearUpstreamRetry(route, { report = true, log = true } = {}) {
    if (!route || !this.current(route)) return;
    const hadUpstream = Boolean(route.upstream);
    const wasRetrying = typeof route.nativeError === 'string' && route.nativeError.startsWith('true:');
    if (!hadUpstream && !wasRetrying) return;
    route.upstream = null;
    if (wasRetrying) route.nativeError = null;
    if (log) this.log.info('native-retrying-recovered', {});
    if (report && hadUpstream) this.track(this.report(route).catch(error => this.handleFailure(error)));
  }

  noteNativeProgress(route, execution, threadId, generation, actionId, event, fields) {
    if (event !== 'native-prompt-first-progress') return;
    if (!['reasoning', 'reply', 'tool', 'plan'].includes(fields?.kind)) return;
    const workspace = route.binding.workspace;
    const identity = this.capturedProgressIdentity(execution);
    const matchesCurrent = this.current(route) && route.threadId === threadId
      && (workspace?.generation ?? undefined) === generation;
    const canReportProgress = this.turnProgressReports && !execution.nativeProgressAt
      && this.leaseValid() && matchesCurrent && workspace && identity
      && generation === identity.generation && workspace.generation === identity.generation
      && (workspace.branch_id ?? null) === identity.branchId
      && (workspace.request_id ?? null) === identity.requestId && execution.actionId === actionId
      && this.turnControls.current(route, execution);
    if (matchesCurrent) this.clearUpstreamRetry(route, { report: !canReportProgress });
    if (!canReportProgress) return;
    execution.nativeProgressAt = new Date().toISOString();
    this.track(this.report(route).catch(error => this.handleFailure(error)));
  }

  activityFor(route, queue) {
    if (route.waiting.size) return 'waiting_user';
    if (route.error) return 'blocked';
    // With turn controls, an in-flight item is only "responding" after the native input
    // was actually submitted; before that it is a waiting queued turn.
    const execution = this.turnControls.active.get(route);
    const running = this.harness.inFlightBeforeNativeIsQueued === true
      ? execution?.nativeStarted === true : !this.turnControls.enabled || execution?.nativeStarted === true;
    // ACP routes can mark an input in flight before the native prompt is submitted; only
    // descriptors that ask for it show that short window as queued rather than responding.
    if (queue.in_flight) return this.harness.inFlightBeforeNativeIsQueued === true && !running ? 'queued' : 'responding';
    if (running && (route.recovering || route.followupActive)) return 'responding';
    if (queue.queued) return 'queued';
    return 'idle';
  }

  branchReport(route, queue = null) {
    const counts = queue ?? this.queueCounts(route);
    const activity = this.activityFor(route, counts);
    if (activity !== route.activity) { route.activity = activity; route.since = new Date().toISOString(); }
    const report = { branch_id: route.binding.workspace.branch_id, generation: route.binding.workspace.generation,
      request_id: route.binding.workspace.request_id,
      session: route.error === 'auth_required' ? 'needs_auth' : route.frozen ? 'failed' : route.threadId ? 'ready' : 'starting',
      activity, activity_since: route.since, queue: counts, waiting_interaction_ids: [...route.waiting],
      last_outcome: route.outcome, error: route.error ? { code: route.error, at: route.since }
        : this.upstreamErrors && route.upstream && activity === 'responding' ? { code: 'agent_upstream_unavailable', at: route.upstream.at } : null };
    const steered = this.steeringReceipt(route);
    if (steered) report.steered_input = steered;
    if (route.workspace?.receipt) report.workspace = this.reportWorkspaceReceipt(route.workspace.receipt, route);
    if (this.turnControls.enabled) report.active_turn = this.harness.activeTurnAfterNativeStart === true
      && this.turnControls.active.get(route)?.nativeStarted !== true ? null : this.activeTurnFor(route);
    const runtime = this.runtimeReports ? route.insights.block({ sessionUsage: this.sessionUsageReports,
      runtimeV2: this.runtimeV2Reports, costEstimates: this.costEstimateReports,
      outputThroughput: this.outputThroughputReports,
      outputThroughputCheckpoints: this.outputThroughputCheckpoints,
      outputThroughputCall: this.outputThroughputCall }) : null;
    if (runtime && this.costEstimateReports && route.costSessionId === route.threadId) {
      const costs = this.costLedger.snapshot(route.costKey);
      if (costs) runtime.cost_estimates = costs;
    }
    if (runtime) report.runtime = runtime;
    return report;
  }

  async suspendRoute(route) {
    if (route.suspended) return;
    // Invalidate before unsubscribing: late native events and completions cannot publish.
    route.suspended = true;
    this.clearRouteTimer(route);
    route.wakePending = false;
    route.wakeSkipInboxPull = false;
    route.steeredInput = null;
    const projectId = route.binding.project.project_id;
    for (const item of this.store.queueItems({ projectId, states: ['in_flight', 'waiting_user'] })) {
      if (this.ownsItem(route, item)) {
        await this.store.updateEvent(item.eventId, { state: 'unknown', reason: 'session_suspended' });
      }
    }
    this.workSync.forget(route);
    this.forgetModelSession(route);
    for (const cancel of route.cancelApprovals ?? []) cancel('session_suspended');
    const threadId = route.threadId;
    route.threadId = null;
    if (route.workStoreKey) await this.workStore.park(route.workStoreKey);
    route.work = null;
    if (threadId) await this.runtime.close(threadId, { keepNative: true });
    if (!route.workspace?.receipt && route.binding.workspace?.applied) {
      route.workspace = { ...workspaceFields(this.desiredWorkspace(route), route.binding.workspace.applied),
        receipt: route.binding.workspace.applied };
    }
  }

  async applyBranchSnapshot(snapshot, sequence = null) {
    if (!this.branchSessionsOn() || this.stopped) return;
    const bases = [...this.routes.values()].filter(route => !route.extraBranch && !route.closed);
    const changes = workspaceIntentChanges(snapshot, this.instanceId, bases.map(route => route.binding), { branchSessions: true });
    // A manual receiver-session request can rebind the base branch. Park all
    // identities whose role changes before starting any replacement thread.
    for (const base of bases) if (base.discoveredWorkspace?.branch_id && base.discoveredWorkspace.branch_id !== base.binding.workspace?.branch_id) {
      await this.suspendRoute(base);
      for (const other of this.routes.values()) if (other.extraBranch && other.binding.project.project_id === base.binding.project.project_id
        && other.binding.workspace.branch_id === base.discoveredWorkspace.branch_id) await this.suspendRoute(other);
    }
    const seen = new Set();
    for (const { binding, workspace } of changes) {
      const base = this.routes.get(binding.project.project_id);
      if (!base || !this.sameBinding(base.binding, binding)) continue;
      const extraBranch = workspace.branch_id !== (base.discoveredWorkspace?.branch_id ?? base.binding.workspace?.branch_id);
      const key = extraBranch ? `${binding.project.project_id}:${workspace.branch_id}` : binding.project.project_id;
      seen.add(key);
      let route = this.routes.get(key);
      if (route && workspace.generation < (route.binding.workspace?.generation ?? -1)) continue;
      if (route && sameReceiptGeneration(workspace, route.binding.workspace) && workspace.branch_id === route.binding.workspace.branch_id
        && this.rememberConfirmedHistory(route, workspace)) route.signature = null;
      if (route?.binding.workspace?.generation === workspace.generation &&
        (workspace.permission_revision ?? 0) < (route.binding.workspace.permission_revision ?? 0)) continue;
      // The base may be closed: discovery then has only a membership fallback whose
      // showThoughts=false is not the user's preference. Read the open branch's own
      // context on refresh too, so switching thoughts off still clears its text.
      const expectedBaseBinding = base.binding;
      const context = await this.hub.get(`/api/v1/projects/${binding.project.project_id}/participation/context`,
        { membership_id: binding.membershipId, branch_id: workspace.branch_id });
      if (this.stopped || this.routes.get(binding.project.project_id) !== base || base.binding !== expectedBaseBinding
        || this.routes.get(key) !== route || !this.sameBinding(base.binding, binding)) return;
      if (context.membership_id !== binding.membershipId || context.connector_id !== binding.connectorId
        || context.agent_id !== binding.agentId) continue;
      if (!route) {
        route = { binding: { ...binding, contextVersion: context.context_version, workspace,
          showThoughts: context.show_thoughts === true, persona: this.personaOfContext(context) }, extraBranch: true,
          threadId: null, waiting: new Set(), activity: 'idle', since: new Date().toISOString(), error: null,
          outcome: null, signature: null, busy: false, closed: false, frozen: false, initialized: true,
          insights: this.harness.createInsights({ source: this.harness.insightsSource }) };
        this.routes.set(key, route);
      }
      if (workspace.generation > (route.binding.workspace?.generation ?? -1)) await this.suspendRoute(route);
      if (route.suspended) {
        // Old async reads/turns must stay invalid even after this branch reappears.
        // A new object prevents a completion from the parked generation from
        // passing current() and nudging or mutating the replacement thread.
        route = { binding: route.binding, extraBranch: route.extraBranch === true,
          workspaceControlSequence: route.workspaceControlSequence,
          workspaceControlPending: route.workspaceControlPending,
          threadId: null, waiting: new Set(), activity: 'idle', since: new Date().toISOString(),
          error: null, outcome: null, signature: null, busy: false, closed: false, frozen: false,
          initialized: true, insights: this.harness.createInsights({ source: this.harness.insightsSource }) };
        this.routes.set(key, route);
      }
      route.binding = { ...route.binding, project: binding.project, permissions: binding.permissions,
        contextVersion: context.context_version, showThoughts: context.show_thoughts === true,
        persona: this.personaOfContext(context), workspace };
      // A newer queued snapshot owns the fence; only release the intent this apply
      // settled. Closed/suspended routes are released by settleWorkspaceControl.
      if (sequence != null && (route.workspaceControlSequence ?? 0) <= sequence) route.workspaceControlPending = false;
      this.confirmedHistory(route);
      this.configureLiveWork();
      route.signature = null;
      if (this.nativeReady) {
        this.startBranchWorkspaceWorker(route);
        this.scheduleRoute(route, 0);
      }
    }
    let released = false;
    for (const route of this.routes.values()) {
      if (route.closed || seen.has(this.routeKey(route))) continue;
      if (!route.suspended && route.threadId) released = true;
      await this.suspendRoute(route);
    }
    // Older Hubs have no foreground signal. Only they need a spare on last release.
    if (released && !seen.size && !this.foregroundPrewarmEnabled() && !this.cloneMembershipId &&
      this.runtime.prewarm && !this.programStarting) this.track(this.prewarmNative());
    await this.reportSuspendedBases();
  }

  foregroundPrewarmEnabled() {
    return !this.cloneMembershipId && this.branchSessionsOn() && this.workspaceReports &&
      this.interactionEntries?.receiver_workspace_events === true && this.interactionEntries.receiver_native_prewarm === true &&
      typeof this.runtime.prewarm === 'function';
  }

  async prewarmNative(hint, connectorId) {
    const eligible = () => {
      if (this.stopped || !this.nativeReady) return false;
      if (!hint) return ![...this.routes.values()].some(route => this.current(route));
      if (!this.foregroundPrewarmEnabled() || !this.leaseValid()) return false;
      // A suspended base still owns the membership, including before a branch's first message.
      const base = this.routes.get(hint.project_id);
      if (!base || base.closed || base.binding.scopeBranchId || base.binding.connectorId !== connectorId ||
        base.binding.membershipId !== hint.membership_id) return false;
      const target = this.routes.get(`${hint.project_id}:${hint.branch_id}`) ??
        (base.binding.workspace?.branch_id === hint.branch_id ? base : null);
      return !target || target.suspended || target.closed;
    };
    if (!eligible()) return;
    const target = hint && `${hint.project_id}:${hint.membership_id}:${hint.branch_id}`;
    if (this.programStarting) {
      // A simultaneous open may consume the only clean spare. Recheck the latest
      // different foreground target after that start, without queuing every switch.
      if (target && this.prewarmingTarget)
        this.pendingPrewarm = this.prewarmingTarget === target ? null : { hint, connectorId };
      return;
    }
    this.prewarmingTarget = target;
    this.programStarting = true;
    try {
      await this.observeProgramInstance();
      if (this.maintenanceObserveError || await this.programMaintenanceActive() || this.maintenanceStateError) return;
      if (!eligible()) return;
      if (!hint) return await this.runtime.prewarm();
      const controlled = this.extensions.enabled && this.extensions.exclusive;
      const options = { foreground: true, projectId: hint.project_id, branchId: hint.branch_id, controlled };
      if (controlled) {
        if (this.extensions.syncing) await this.extensions.syncing;
        if (!this.extensions.synced || !eligible()) return;
        const base = this.routes.get(hint.project_id);
        const previous = this.savedBranchEntry(base, hint.branch_id);
        const targetRoute = this.routes.get(`${hint.project_id}:${hint.branch_id}`) ?? base;
        const workspace = this.historyWorkspace(targetRoute);
        // Hints carry identity only. Never use a path, selection or session ID from a hint.
        const saved = previous && !previous.sessionApproval && !previous.noHistory ? previous : null;
        const requested = saved?.actualPath ?? (workspace?.branch_id === hint.branch_id
          ? workspaceIntent({ ...targetRoute.binding, workspace }).requestedPath : null);
        const { nativePath } = await resolveWorkspace(requested, { defaultPath: this.native.workspace,
          windowsNative: Boolean(this.native.windows), translate: async () => '' });
        if (!eligible() || saved && saved.actualPath !== nativePath) return;
        Object.assign(options, { membershipId: hint.membership_id, connectorId, cwd: nativePath,
          savedThreadId: saved?.sessionId ?? null, catalogVersion: this.extensions.catalog.version });
      }
      await this.runtime.prewarm(options);
    } catch (error) {
      // Speculation must not fail a branch or the workspace subscription.
      this.log.warn('native-prewarm-failed', { code: safeCode(error) });
    } finally {
      const pending = this.pendingPrewarm;
      this.pendingPrewarm = this.prewarmingTarget = null;
      this.programStarting = false;
      await this.observeProgramInstance();
      if (pending) this.track(this.prewarmNative(pending.hint, pending.connectorId));
    }
  }

  async reportSuspendedBases() {
    if (!this.nativeReady || !this.branchSessionsOn()) return;
    // Suspended routes have no polling worker. They still own the membership's
    // aggregate report, even when the authoritative snapshot has no open sessions.
    for (const route of this.routes.values()) {
      if (!route.extraBranch && route.suspended && !route.closed) await this.report(route);
    }
  }

  startBranchWorkspaceWorker(route) {
    if (route.branchWorkspaceWorker || !this.current(route)) return;
    route.branchWorkspaceWorker = this.track((async () => {
      while (this.current(route)) {
        const generation = route.binding.workspace.generation;
        if (route.workspaceApplyActive || route.workspaceApplying || this.modelSettings.applying.has(route)) {
          await delay(25, undefined, { signal: this.abort.signal });
          continue;
        }
        await this.applyWorkspace(route);
        if (generation === route.binding.workspace.generation) break;
      }
    })().catch(error => { if (!this.stopped) return this.handleFailure(error); })
      .finally(() => { route.branchWorkspaceWorker = null; }));
  }
  leaseValid() { return performance.now() - this.leaseAt < TTL * 1000 * 2 / 3 && performance.now() >= this.frozenUntil; }
  enqueue(operation) {
    const run = this.reportChain.then(operation, operation);
    this.reportChain = run.catch(() => {});
    return run;
  }

  async leaseCommand(projectId, operation, payload) {
    const sentAt = performance.now();
    for (let attempt = 0; attempt < 2; attempt++) {
      const seq = ++this.seq;
      try {
        await this.hub.command(projectId, operation, { ...payload, seq }, `rcv:${this.instanceId.replaceAll('-', '')}:${seq}`);
        this.leaseAt = sentAt;
        if (operation === 'receivers.renew' && this.frozenUntil > 0) {
          this.frozenUntil = 0;
          this.log.info('receiver-conflict-cleared', {});
        }
        return true;
      } catch (error) {
        if (error.code === 'STALE_REPORT' && attempt === 0) continue;
        if (error.code === 'RECEIVER_CONFLICT') {
          // The shared HTTP client does not expose retry_after_seconds. Waiting the
          // maximum lease TTL is conservative and never steals an active lease.
          this.frozenUntil = performance.now() + 300000;
          this.leaseAt = -Infinity;
          this.log.warn('receiver-conflict', {});
          return false;
        }
        throw error;
      }
    }
    return false;
  }

  identity() {
    return { installation_id: this.store.installationId, receiver_instance_id: this.instanceId,
      instance_started_at: this.startedAt, ttl_seconds: TTL };
  }

  clearReadyReportDeferral(route) {
    const projectId = route.binding.project.project_id;
    for (const item of this.routes.values()) {
      if (item.binding.project.project_id !== projectId) continue;
      if (item.readyReportDeferred && item.work) this.workSync.changed(item, { urgent: true });
      item.readyReportDeferred = false;
    }
  }

  async report(route, { force = false } = {}) {
    if (this.branchSessionsOn()) route = this.routes.get(route.binding.project.project_id) ?? route;
    await this.validateExtensionSelection(route);
    // A combined first-input report is immediately followed by a post-submit
    // update. Let that update launch the optional Git processes.
    if (!route.readyReportDeferred && (this.worktreeReports || this.fileWorktrees)) {
      const candidates = this.branchSessionsOn()
        ? [...this.routes.values()].filter(item => this.current(item) && item.binding.project.project_id === route.binding.project.project_id)
        : [route];
      // Optional Git subprocesses (including queued file probes on other
      // branches) must never gate a workspace, activity or input receipt.
      for (const item of candidates) {
        if (this.worktreeReports && !item.worktreeRefresh) {
          this.track(this.refreshWorktreeReceipt(item).then(changed => {
            if (changed && this.current(item)) return this.report(item).catch(error => this.handleFailure(error));
          }).catch(error => this.log.warn('worktree-refresh-failed', { code: safeCode(error) })));
        }
        if (this.fileWorktrees && !item.fileWorktreeRefresh) {
          this.track(this.refreshKnownFileWorktrees(item)
            .catch(error => this.log.warn('file-worktree-refresh-failed', { code: safeCode(error) })));
        }
      }
    }
    return this.enqueue(async () => {
      const id = route.binding.project.project_id;
      let suspendedBase, branchRoutes;
      for (;;) {
        suspendedBase = this.branchSessionsOn() && !route.extraBranch && route.suspended && !route.closed && !route.threadId;
        if (!this.current(route) && !suspendedBase) return false;
        route.participationStale = false;
        // A closed base may have no current applied workspace. The Hub accepts its
        // session:none aggregate without inventing a ready/failed workspace receipt.
        // An open base and every open extra still need their generation's receipt.
        if (this.workspaceReports && (route.workspaceApplying || !route.workspace?.receipt && !suspendedBase)) return false;
        if (this.branchesOn() && !suspendedBase && !this.workspaceReceiptMatches(route.workspace?.receipt, route.binding.workspace)) return false;
        branchRoutes = this.branchSessionsOn() ? [...this.routes.values()].filter(item => item.extraBranch && this.current(item)
          && item.binding.project.project_id === id) : [];
        if (branchRoutes.some(item => item.workspaceApplying || !this.workspaceReceiptMatches(item.workspace?.receipt, item.binding.workspace))) return false;
        const writes = [route, ...branchRoutes].map(item => this.reconcileWorkspaceHistory(item)).filter(Boolean);
        if (!writes.length) break;
        // Persist corrections before sending. Recheck all the snapshots after the
        // write, so another route's updated confirmation cannot slip into this report.
        await Promise.all(writes);
      }
      const branchQueues = this.branchSessionsOn() ? this.queueCountsForRoutes([route, ...branchRoutes]) : null;
      const queue = branchQueues?.get(route) ?? this.queueCounts(route);
      const activity = this.activityFor(route, queue);
      if (activity !== route.activity) { route.activity = activity; route.since = new Date().toISOString(); }
      const unverified = { state: 'unverified', reason: 'untested' };
      const unsupported = { state: 'unsupported', reason: 'not_implemented' };
      const payload = { ...this.identity(), membership_id: route.binding.membershipId,
        receiver: { implementation: this.harness.implementation, implementation_version: '0.1.0',
          profile_id: this.harness.profileId, profile_version: '1', agent_name: this.nativeInfo?.name ?? null,
          agent_version: this.nativeInfo?.version ?? null, transport: 'stdio', protocol_version: null },
        capabilities: { chat: unverified, hub_publish: unverified, resume: unverified, cancel: unverified,
          close: { state: 'limited', reason: 'not_implemented' }, load: unsupported, multi_session: unverified,
          native_permission: this.nativePermissionAuthorized(route) ? { state: 'limited', reason: 'untested' }
            : { state: 'unsupported', reason: 'policy_disabled' }, structured_question: unsupported,
          rich_content: this.runtime?.acceptsImages === true
            ? { state: 'limited', reason: 'untested' }
            : { state: 'unsupported', reason: 'not_implemented' } },
        session: route.error === 'auth_required' ? 'needs_auth' : route.frozen ? 'failed' : route.threadId ? 'ready' : 'none',
        activity, activity_since: route.since,
        waiting_interaction_ids: [...route.waiting], queue,
        last_received_event_seq: this.store.lastReceivedSeq(id) || null,
        last_handled_event_seq: this.store.cursor(id) || null,
        last_outcome: route.outcome, error: route.error ? { code: route.error, at: route.since }
          : this.upstreamErrors && route.upstream && activity === 'responding' ? { code: 'agent_upstream_unavailable', at: route.upstream.at } : null };
      const steered = this.steeringReceipt(route);
      if (steered) payload.steered_input = steered;
      const insights = this.runtimeReports ? route.insights.block({ sessionUsage: this.sessionUsageReports,
        runtimeV2: this.runtimeV2Reports, costEstimates: this.costEstimateReports,
      outputThroughput: this.outputThroughputReports,
      outputThroughputCheckpoints: this.outputThroughputCheckpoints,
      outputThroughputCall: this.outputThroughputCall }) : null;
      if (insights && this.costEstimateReports && route.costSessionId === route.threadId) {
        const costs = this.costLedger.snapshot(route.costKey);
        if (costs) insights.cost_estimates = costs;
      }
      if (insights) payload.runtime = insights;
      if (this.workspaceReports) {
        payload.capabilities.workspace_sessions = { state: 'supported' };
        if (this.interactionEntries.receiver_workspace_resources === true) payload.capabilities.workspace_resources = { state: 'supported' };
        if (this.taskConversations) payload.capabilities.task_conversations = { state: 'supported' };
        if (this.branchesOn()) payload.capabilities.conversation_branches = { state: 'supported' };
        if (this.permissionModesEnabled() && typeof this.runtime.getPermissionMode === 'function')
          payload.capabilities.session_permission_modes = { state: 'supported' };
        if (this.livePermissionModesEnabled()) payload.capabilities.live_permission_modes = { state: 'supported' };
        const receipt = route.workspace?.receipt;
        // A closed base can inherit the Hub's receipt without reopening a native
        // session. Its applied extensions were confirmed by a different receiver.
        const inheritedExtensions = suspendedBase && !route.workspaceResolved && receipt?.extensions?.state === 'applied';
        if (receipt && !inheritedExtensions) {
          const workspace = this.reportWorkspaceReceipt(receipt, route);
          if (workspace) payload.workspace = workspace;
        }
      }
      if (this.turnControls.enabled) {
        payload.capabilities.turn_controls = { state: 'supported' };
        // ACP routes mark the turn in flight before the native prompt is submitted; the
        // descriptor can ask the Hub to show the queued state until the input really starts.
        const started = this.turnControls.active.get(route)?.nativeStarted === true;
        payload.active_turn = suspendedBase || this.harness.activeTurnAfterNativeStart === true && !started
          ? null : this.activeTurnFor(route);
      }
      if (this.branchSessionsOn()) {
        payload.capabilities.branch_sessions = { state: 'supported' };
        payload.branch_sessions = branchRoutes.map(item => this.branchReport(item, branchQueues?.get(item)));
      }
      if (this.memorySettingsEnabled && this.nativeRoute(route)?.localContext?.memoryRoot)
        payload.capabilities.memory_settings = { state: 'supported' };
      this.harness.reportPayload?.(payload, { connector: this, route });
      const signature = JSON.stringify(payload);
      if (!force && route.signature === signature && this.leaseValid()) {
        this.clearReadyReportDeferral(route);
        return true;
      }
      if (performance.now() < this.frozenUntil) return false;
      const reported = [route, ...branchRoutes].map((item, index) => ({ item, threadId: item.threadId,
        receipt: index === 0 ? payload.workspace : payload.branch_sessions[index - 1].workspace }));
      try {
        if (!await this.leaseCommand(id, 'receivers.report', payload)) return false;
        for (const { item, threadId, receipt } of reported) {
          const workspace = this.historyWorkspace(item);
          if (receipt?.state !== 'ready' || !receipt.branch_id || !receipt.native_history ||
            !this.workspaceReceiptMatches(receipt, workspace)) continue;
          this.rememberConfirmedHistory(item, workspace, receipt);
          if (threadId && this.current(item) && item.threadId === threadId) item.reportedWorkspaceReceipt = receipt;
        }
        route.signature = signature;
        this.clearReadyReportDeferral(route);
        return true;
      } catch (error) {
        if (error.code === 'PARTICIPATION_STALE' && this.workspaceReports) {
          route.participationStale = true;
          if (this.branchSessionsOn()) {
            // Restart closes sessions without revoking membership. Only the full
            // intent snapshot can park a branch or replace its generation; never
            // relabel an old native thread using a newer context response.
            this.requestHubRecovery();
            return false;
          }
          try {
            const members = (await this.hub.get(`/api/v1/projects/${id}/members`)).members ?? [];
            if (members.some(member => member.membership_id === route.binding.membershipId)) {
              const context = await this.hub.get(`/api/v1/projects/${id}/participation/context`, { membership_id: route.binding.membershipId,
                ...(this.branchSessionsOn() ? { branch_id: route.binding.workspace.branch_id } : {}) });
              if (context.membership_id === route.binding.membershipId && context.agent_id === route.binding.agentId && context.connector_id === route.binding.connectorId) {
                route.binding = { ...route.binding, project: context.project ?? route.binding.project,
                  contextVersion: context.context_version, workspace: context.workspace, showThoughts: context.show_thoughts === true,
                  persona: this.personaOfContext(context) };
                this.configureLiveWork();
                route.signature = null;
                route.participationStale = false;
                this.later(() => this.applyWorkspace(route), 0);
                return false;
              }
            } else {
              await this.replaceStaleRoute(route);
              return false;
            }
          } catch (readError) {
            if (![403, 404].includes(readError.status)) return false;
          }
        }
        if ([403, 404].includes(error.status) || (error.status === 409 && error.code !== 'IDEMPOTENCY_CONFLICT')) {
          if (this.current(route)) {
            if (error.status === 404 && this.harness.goneLogEvent) this.log.warn(this.harness.goneLogEvent, { projectId: id });
            await this.dropRoute(route);
          }
          return false;
        }
        throw error;
      }
    });
  }

  async renew({ accountScoped = false } = {}) {
    const globalScope = '00000000-0000-0000-0000-000000000000';
    const accountSync = this.costSync.enabled || this.quotaSync.enabled || this.usageSync.enabled || this.memorySettingsEnabled;
    const id = accountScoped ? globalScope : this.routes.values().next().value?.binding.project.project_id
      ?? (accountSync ? globalScope : this.lastProjectId)
      ?? (this.modelSettings.enabled || this.extensions.enabled ? globalScope : null);
    if (!id || this.stopped) return false;
    return this.enqueue(() => this.leaseCommand(id, 'receivers.renew', this.identity()));
  }

  async heartbeat() {
    for (const route of this.routes.values()) {
      if (this.current(route) && (route.executing || route.waiting.size)) await this.report(route, { force: true });
    }
  }

  async syncTurnControls() {
    try {
      await this.turnControls.sync({ hub: this.hub, instanceId: this.instanceId,
        routes: [...this.routes.values()].filter(route => this.current(route) && route.workspace?.receipt?.state === 'ready')
          .map(route => ({ key: route, projectId: route.binding.project.project_id, membershipId: route.binding.membershipId,
            generation: route.binding.workspace.generation, branchId: this.branchId(route) })) });
    } catch (error) { await this.handleFailure(error); }
  }

  // ----- receiver work (desktop work panel) --------------------------------
  configureLiveWork() {
    this.runtime.configureLiveActivity?.({ enabled: this.workSync.enabled,
      showThoughts: threadId => this.interactionEntries?.receiver_thoughts === true &&
        [...this.routes.values()].some(route => route.threadId === threadId && this.current(route) && route.binding.showThoughts === true) });
    for (const route of this.routes.values()) {
      if (!route.work) continue;
      const visible = this.interactionEntries?.receiver_thoughts === true && route.binding.showThoughts === true;
      if (route.work.showThoughts === visible) continue;
      route.work.showThoughts = visible;
      this.workSync.changed(route, { urgent: true });
    }
  }

  configureWork() {
    if (this.stopped) return;
    this.workSync.configure(this.interactionEntries?.receiver_work === true);
    this.timelineActivities = this.workSync.enabled && this.interactionEntries?.timeline_activities === true;
    this.activityAttributions = this.timelineActivities && this.interactionEntries?.activity_attributions === true;
    this.configureLiveWork();
    this.backgroundTasks = this.workSync.enabled && this.interactionEntries?.receiver_background_tasks === true;
    this.runtime.configureBackgroundTaskResults?.(this.backgroundTasks);
    this.backgroundTaskHistory = this.backgroundTasks && this.interactionEntries?.receiver_background_task_history === true;
    this.backgroundTaskDetails = this.backgroundTaskHistory && this.interactionEntries?.receiver_background_task_details === true;
    this.backgroundTaskTargets = this.backgroundTaskDetails && this.interactionEntries?.receiver_background_task_targets === true;
    this.unplannedActivity = this.workSync.enabled && this.interactionEntries?.receiver_work_unplanned_activity === true;
    for (const route of this.routes.values()) {
      if (!this.activityAttributions || !this.backgroundTasks) route.pendingBackgroundAttributions?.clear();
      if (!route.work || (route.work.backgroundTasks === this.backgroundTasks &&
        route.work.backgroundTaskHistory === this.backgroundTaskHistory &&
        route.work.backgroundTaskDetails === this.backgroundTaskDetails &&
        route.work.backgroundTaskTargets === this.backgroundTaskTargets &&
        route.work.unplannedActivity === this.unplannedActivity && route.work.fileWorktrees === this.fileWorktrees &&
        route.work.displayMetadata === this.displayMetadata && route.work.timelineActivities === this.timelineActivities &&
        route.work.activityAttributions === this.activityAttributions)) continue;
      route.work.backgroundTasks = this.backgroundTasks;
      route.work.backgroundTaskHistory = this.backgroundTaskHistory;
      route.work.backgroundTaskDetails = this.backgroundTaskDetails;
      route.work.backgroundTaskTargets = this.backgroundTaskTargets;
      route.work.unplannedActivity = this.unplannedActivity;
      route.work.fileWorktrees = this.fileWorktrees;
      route.work.displayMetadata = this.displayMetadata;
      route.work.timelineActivities = this.timelineActivities;
      route.work.activityAttributions = this.activityAttributions;
      this.workSync.changed(route, { urgent: true });
    }
    if (!this.workSync.enabled) {
      for (const route of this.routes.values()) {
        route.liveActivity?.finish('unknown'); route.liveActivity = null;
        this.workSync.forget(route); route.work = null;
      }
      // Nothing is collected any more, so nothing persisted may be shown again later.
      void this.workStore.clear();
    }
  }

  workKey(route) {
    return route.threadId ? workSessionKey(route.binding.project.project_id, route.threadId) : null;
  }

  /**
   * The route's work log on its current thread; a new thread id starts from zero. The first
   * log of a route after a restart continues the persisted one when the resumed thread is
   * the same, otherwise the persisted file is deleted.
   */
  workFor(route) {
    const key = this.workKey(route);
    if (!key) return null;
    // With branches each branch keeps its own persisted log; leaving one parks it for a resume.
    const id = route.binding.project.project_id;
    const branch = this.branchesOn() ? route.branch ?? null : null;
    const storeKey = branch ? `${id}:${branch.branchId}` : id;
    if (route.work && route.workStoreKey !== storeKey) {
      route.liveActivity?.finish('unknown'); route.liveActivity = null;
      void this.workStore.park(route.workStoreKey);
      this.workSync.forget(route);
      route.work = null;
      route.pendingBackgroundAttributions?.clear();
    }
    const created = !route.work;
    if (!route.work) {
      // Hub token, environment credentials and forwarded extension variables.
      this.redactWork ??= secretRedactor(collectSecretValues({ values: [this.config.hub.token,
        ...(this.runtime.options?.extensionEnvNames ?? []).map(name => process.env[name]),
        ...(this.runtime.options?.secretValues ?? []),
        ...(this.config?.customEnv?.secretValues ?? [])], envs: [process.env] }));
      route.work = new WorkLog({ redact: value => this.redactWork(value), backgroundTasks: this.backgroundTasks,
        backgroundTaskHistory: this.backgroundTaskHistory, backgroundTaskDetails: this.backgroundTaskDetails,
        backgroundTaskTargets: this.backgroundTaskTargets,
        unplannedActivity: this.unplannedActivity, fileWorktrees: this.fileWorktrees, displayMetadata: this.displayMetadata,
        timelineActivities: this.timelineActivities, activityAttributions: this.activityAttributions });
      const work = route.work;
      work.onFile = ({ path: filePath, root }, update) => {
        const threadId = route.threadId;
        const generation = route.binding.workspace?.generation;
        const requestId = route.binding.workspace?.request_id ?? null;
        void this.worktreeProbe.forFile(filePath, { root, windowsNative: Boolean(this.native.windows) })
          .then(worktree => {
            if (this.current(route) && route.threadId === threadId && route.work === work &&
              route.binding.workspace?.generation === generation &&
              (route.binding.workspace?.request_id ?? null) === requestId && update(worktree))
              this.workSync.changed(route);
          }).catch(() => {});
      };
      route.workStoreKey = storeKey;
      this.workSync.track(route, route.work, () => this.workIdentity(route));
    }
    const fresh = route.work.sessionKey !== key;
    if (fresh) route.pendingBackgroundAttributions?.clear();
    route.work.root = route.workspaceResolved?.nativePath ?? this.native.windows?.workspace ?? this.native.workspace ?? null;
    // Turning show_thoughts off also strips the thought text already kept (memory and disk).
    route.work.showThoughts = this.interactionEntries?.receiver_thoughts === true && route.binding.showThoughts === true;
    route.work.backgroundTasks = this.backgroundTasks;
    route.work.backgroundTaskHistory = this.backgroundTaskHistory;
    route.work.backgroundTaskDetails = this.backgroundTaskDetails;
    route.work.backgroundTaskTargets = this.backgroundTaskTargets;
    route.work.unplannedActivity = this.unplannedActivity;
    route.work.fileWorktrees = this.fileWorktrees;
    route.work.displayMetadata = this.displayMetadata;
    route.work.timelineActivities = this.timelineActivities;
    route.work.activityAttributions = this.activityAttributions;
    route.work.ensureSession(key, route.threadId);
    const restored = created ? this.workStore.adopt(storeKey, route.work) : false;
    if (created) this.runtime.attachWork?.(route.threadId, route.work, options => {
      this.observeNativeTasks(route);
      this.workSync.changed(route, options);
    });
    // A resumed branch thread with nothing restored keeps the Hub's last snapshot until real activity (§8).
    if (branch && fresh && !restored && route.threadResumed === route.threadId) this.workSync.hold(route);
    // A replaced thread publishes its empty snapshot at once so the old one stops showing;
    // a restored one fills the panel as soon as the route is ready.
    // A new empty log may wait for the combined ready report. Do not
    // contend with the Hub transaction admitting the first input.
    if (fresh && (!route.readyReportDeferred || !created || restored)) this.workSync.changed(route, { urgent: true });
    return route.work;
  }

  workIdentity(route) {
    if (!this.current(route) || route.frozen || !route.threadId) return null;
    if (!this.workspaceReports) return { projectId: route.binding.project.project_id, membershipId: route.binding.membershipId, generation: 0 };
    if (route.workspace?.receipt?.state !== 'ready') return null;
    return { projectId: route.binding.project.project_id, membershipId: route.binding.membershipId, generation: route.binding.workspace.generation, ...(this.branchId(route) ? { branchId: this.branchId(route) } : {}) };
  }

  applyWork(route, data) {
    const work = this.workFor(route);
    if (!work) return;
    if (data.type === 'live') {
      const event = data.event;
      if (!event || event.execution_id !== data.turnId || data.threadId !== route.threadId) return;
      if (route.liveActivity?.executionId !== event.execution_id || route.liveActivity.work !== work) {
        if (event.type !== 'start') return;
        route.liveActivity?.finish('unknown');
        route.liveActivity = new LiveActivity(work, event.execution_id, { secrets: collectSecretValues({
          values: [this.config.hub.token, ...(this.runtime.options?.extensionEnvNames ?? []).map(name => process.env[name]),
            ...(this.runtime.options?.secretValues ?? []),
            ...(this.config?.customEnv?.secretValues ?? [])], envs: [process.env] }) });
      }
      if (route.liveActivity.apply(event)) this.workSync.changed(route, { urgent: event.type === 'end' });
      return;
    }
    const at = data.at ?? undefined;
    // Only explicit turn identity from the adapter's already owner-checked work event.
    // Never borrow the current source/turn for missing IDs or derive identities from UI labels.
    const turnKey = work.timelineActivities && data.threadId === route.threadId ? timelineTurnKey(work.sessionKey, data.turnId) : null;
    const sourceEventId = work.activityAttributions && turnKey ? activitySourceFor(route, data.threadId, data.turnId) : null;
    if (data.type === 'plan') {
      if (work.setPlan(data.plan, at, turnKey, sourceEventId)) this.workSync.changed(route, { urgent: true });
      return;
    }
    const { item } = data;
    const files = data.phase === 'completed' && item.status === 'completed' ? item.changes ?? [] : [];
    const lines = files.length ? (files.every(file => file.lines) ? files.reduce((total, file) => ({
      added: total.added + file.lines.added, removed: total.removed + file.lines.removed }), { added: 0, removed: 0 }) : null) : undefined;
    const changed = work.item(item.id, { kind: item.kind, title: item.title, command: item.command ?? undefined,
      text: item.text, status: item.status, exitCode: item.exitCode, durationMs: item.durationMs, paths: item.paths, lines }, at,
      work.timelineActivities ? { turnKey, sourceEventId, skill: item.skill === true && data.threadId === route.threadId } : undefined);
    for (const file of files) work.file(file, at);
    if (changed || files.length) this.workSync.changed(route);
  }

  /** One helper / background task of the route's thread; a task that just finished syncs at once. */
  applyBackground(route, data) {
    const work = this.workFor(route);
    if (!work) return;
    const known = work.taskInfo(data.id);
    const at = Number.isSafeInteger(data.at) && data.at >= 0 && data.at <= 253402300799999 ? data.at : undefined;
    const { changed, ended } = work.task(data.id, data.task, at);
    let sourceEventId = work.activityAttributions
      ? (data.parentTaskId ? work.backgroundSource(data.parentTaskId) : activitySourceFor(route, data.threadId, data.turnId)) : null;
    if (work.activityAttributions && !work.backgroundSource(data.id) && typeof data.turnId === 'string' &&
        data.turnId && data.threadId === route.threadId) {
      // Codex can publish the explicit spawn before turn/start confirms its native ID.
      // Hold that ID (not the current source) until the exact accepted turn arrives.
      const pending = route.pendingBackgroundAttributions ??= new Map();
      const generation = route.binding?.workspace?.generation;
      const branchId = route.branch?.branchId ?? route.binding?.workspace?.branch_id ?? null;
      const prior = pending.get(data.id);
      const sameScope = prior?.work === work && prior.sessionKey === work.sessionKey &&
        prior.threadId === data.threadId && prior.generation === generation && prior.branchId === branchId;
      if (sameScope && prior.turnId !== data.turnId) sourceEventId = null;
      else if (sourceEventId) pending.delete(data.id);
      else {
        pending.set(data.id, { work, sessionKey: work.sessionKey, threadId: data.threadId, generation, branchId, turnId: data.turnId });
        if (pending.size > 200) pending.delete(pending.keys().next().value);
      }
    }
    const bound = sourceEventId ? work.bindBackgroundSource(data.id, sourceEventId,
      data.parentTaskId ? null : timelineTurnKey(work.sessionKey, data.turnId)) : false;
    if (changed || bound) this.workSync.changed(route, { urgent: ended });
    const info = work.taskInfo(data.id);
    if (!info) return;
    // Preserve a proven native turn's source even if its first artifact arrives
    // during a later input. Unknown native turn IDs never borrow that later source.
    route.taskOrigins ??= new Map();
    if (!known) {
      const source = typeof data.turnId === 'string' ? route.nativeSources?.get(data.turnId) : null;
      route.taskOrigins.set(info.id, typeof data.turnId === 'string'
        ? source?.threadId === route.threadId ? source.source : null : route.currentSource ?? null);
    }
    // A runtime can confirm that the task's native origin turn already ended even while
    // processItem still reconciles outputs (or a newer input owns the route). Keep that
    // completion for the original source; idleFollowup still applies every delivery gate.
    if (ended && (data.afterTurn === true || !route.executing) && !route.wokenTasks?.has(info.id)) {
      const origin = route.taskOrigins.has(info.id) ? route.taskOrigins.get(info.id) : route.lastSource;
      if (origin) {
        (route.pendingWake ??= new Map()).set(info.id, origin);
        if (data.includeHelperResult === true) (route.pendingHelperResults ??= new Set()).add(info.id);
      }
    }
  }

  resolvePendingBackgroundSources(route, threadId, turnId) {
    const work = route.work;
    const sourceEventId = work?.activityAttributions ? activitySourceFor(route, threadId, turnId) : null;
    const pending = route.pendingBackgroundAttributions;
    if (!pending || !sourceEventId) return;
    const generation = route.binding?.workspace?.generation;
    const branchId = route.branch?.branchId ?? route.binding?.workspace?.branch_id ?? null;
    let changed = false;
    for (const [id, proof] of pending) {
      if (proof.work !== work || proof.sessionKey !== work.sessionKey || proof.threadId !== threadId ||
          proof.generation !== generation || proof.branchId !== branchId) {
        pending.delete(id);
        continue;
      }
      if (proof.turnId !== turnId) continue;
      changed = work.bindBackgroundSource(id, sourceEventId, timelineTurnKey(work.sessionKey, turnId)) || changed;
      pending.delete(id);
    }
    if (changed) this.workSync.changed(route, { urgent: true });
  }

  /** Session-bound helper permission activity, including requests made while the main turn is idle. */
  applyApprovalState(route, data) {
    if (!this.workSync.enabled || !this.backgroundTasks || typeof data.helperThreadId !== 'string' || !data.helperThreadId) return;
    const reasonKey = Object.hasOwn(APPROVAL_REASON_PAIRS, data.reason) ? data.reason
      : data.status === 'pending' ? 'awaiting_user' : data.status === 'approved' ? 'approved' : 'approval_cancelled';
    const message = approvalReasonText(reasonKey);
    const helperTaskId = data.activityTaskId ?? data.helperThreadId;
    const known = route.work?.taskInfo(helperTaskId);
    this.applyBackground(route, { id: helperTaskId, task: { kind: 'subagent',
      ...(!known ? { title: msg('后台子代理', 'Background subagent'), titleKey: 'background_subagent' } : {}),
      latestActivity: message, latestActivityKey: reasonKey, activity: true,
      ...(['rejected', 'cancelled'].includes(data.status) ? { result: message, resultKey: reasonKey } : {}) } });
    this.workSync.changed(route, { urgent: true });
  }

  /** New threads publish promptly; routes whose identity became ready are picked up. */
  observeNativeTasks(route) {
    const tasks = route.work?.snapshot().background_tasks ?? [];
    const previous = route.observedNativeTasks ?? new Map();
    const observed = new Map();
    route.taskOrigins ??= new Map();
    for (const task of tasks) {
      const known = previous.get(task.id);
      observed.set(task.id, task.status === 'unknown' && known ? known : task.status);
      if (!known && task.status === 'running' && route.currentSource)
        route.taskOrigins.set(task.id, route.currentSource);
      if (known === 'running' && ['completed', 'failed', 'cancelled'].includes(task.status) && !route.executing) {
        const origin = route.taskOrigins.get(task.id) ?? route.lastSource;
        if (origin) (route.pendingWake ??= new Map()).set(task.id, origin);
      }
    }
    route.observedNativeTasks = observed;
  }

  syncWork() {
    if (!this.workSync.enabled) return;
    for (const route of this.routes.values()) if (this.current(route) && route.threadId) this.workFor(route);
    this.workSync.poll();
  }

  wakeAfterControl(route) {
    if (!route?.controlWakePending || !this.current(route) || route.frozen || !this.nativeReady) return;
    route.controlWakePending = false;
    this.scheduleRoute(route, 0, { skipInboxPull: true });
  }

  wakeModelsAfterControl() {
    if (!this.modelSettings.enabled || this.hasPendingModelNotice()) return;
    for (const route of this.routes.values()) {
      if (this.current(route) && route.controlWakePending) this.wakeAfterControl(route);
    }
  }

  syncModelNotice() {
    const seq = this.workspaceSubscription?.modelNoticeSequence ?? 0;
    if (seq > (this.noticedModelSequence ?? 0)) {
      this.noticedModelSequence = seq;
      this.modelSettings.noticeIntentChanged();
    }
    return seq;
  }

  hasPendingModelNotice() {
    this.syncModelNotice();
    return Boolean(this.modelSettings.awaitingLatestIntent
      || (this.workspaceSubscription?.modelNoticeSequence ?? 0) > (this.syncedModelSequence ?? 0));
  }

  configureWorkspaceSubscription() {
    const enabled = !this.stopped && this.nativeReady && this.workspaceReports && this.interactionEntries.receiver_workspace_events === true;
    this.workspaceSubscription ??= new WorkspaceIntentSubscription({ hub: this.hub, instanceId: this.instanceId,
      onSnapshotQueued: (snapshot, sequence) => this.markWorkspaceControlPending(snapshot, sequence),
      onSnapshotSettled: (_snapshot, sequence) => this.settleWorkspaceControl(sequence),
      onSnapshot: (snapshot, sequence) => this.receiveWorkspaceSnapshot(snapshot, sequence),
      onSnapshotConnected: snapshot => this.catchUpProjectInboxes(snapshot), onModelSettingsChange: refreshId => {
        this.syncModelNotice();
        if (refreshId) return this.track(this.syncSavedModelCatalog(refreshId)
          .catch(error => this.handleFailure(error)).finally(() => this.requestModelSettingsSync()));
        this.requestModelSettingsSync();
      },
      onInboxWake: projectId => this.wakeProjectInbox(projectId, this.workspaceSubscription.stableInboxStream),
      onError: error => this.handleFailure(error) });
    const prewarm = this.foregroundPrewarmEnabled();
    if (prewarm !== Boolean(this.workspaceSubscription.onNativePrewarm)) {
      this.workspaceSubscription.onNativePrewarm = prewarm
        ? (hint, connectorId) => this.track(this.prewarmNative(hint, connectorId)) : undefined;
      // Negotiate the optional event again if a running Hub changes capabilities.
      if (this.workspaceSubscription.running) this.workspaceSubscription.stop().catch(error => this.handleFailure(error));
    }
    if (enabled) this.workspaceSubscription.start();
    else this.workspaceSubscription.stop().catch(error => this.handleFailure(error));
  }

  catchUpProjectInboxes(snapshot) {
    if (this.stopped || !this.nativeReady) return;
    const seen = new Set();
    for (const item of snapshot?.workspaces ?? []) {
      const projectId = item?.project_id;
      if (typeof projectId !== 'string' || !UUID.test(projectId)) continue;
      const key = projectId.toLowerCase();
      if (seen.has(key)) continue;
      seen.add(key);
      this.wakeProjectInbox(projectId);
    }
  }

  projectRoutes(projectId) {
    if (!UUID.test(projectId ?? '')) return [];
    const target = projectId.toLowerCase();
    return [...(this.routes?.values() ?? [])].filter(route =>
      this.current(route) && route.binding.project.project_id.toLowerCase() === target);
  }

  wakeProjectInbox(projectId, stream = null) {
    if (this.stopped || !this.nativeReady || !UUID.test(projectId ?? '')) return;
    const routes = this.projectRoutes(projectId);
    if (!routes.length) return;
    const id = routes[0].binding.project.project_id;
    const existing = this.projectWakes.get(id);
    if (existing) {
      existing.stream = existing.pending && existing.stream !== stream ? null : stream;
      existing.pending = true;
      return;
    }
    const state = { pending: true, stream };
    this.projectWakes.set(id, state);
    this.track((async () => {
      try {
        while (state.pending && !this.stopped && this.nativeReady) {
          state.pending = false;
          const wakeStream = state.stream;
          const active = this.projectRoutes(id);
          if (!active.length) break;
          const anchor = active.find(route => !route.extraBranch) ?? active[0];
          try {
            await this.pullInbox(anchor, null, () => !this.stopped && this.nativeReady && this.projectRoutes(id).length > 0, wakeStream);
            if (this.interactionEntries?.inbox_wake === true) {
              const cursor = this.store.cursor(id);
              this.steeringReads.set(id, { at: performance.now(), pending: false, after: cursor, promise: Promise.resolve(cursor) });
            }
          } catch (error) {
            if ([403, 404].includes(error?.status)) {
              if (error.status === 404 && this.harness.goneLogEvent) this.log.warn(this.harness.goneLogEvent, { projectId: id });
              const base = this.routes.get(id);
              if (base) await this.dropRoute(base).catch(() => {});
              else for (const route of this.projectRoutes(id)) await this.dropRoute(route).catch(() => {});
              break;
            }
            await this.handleFailure(error);
            break;
          }
          // Events are now persisted locally; wake every active branch of this project
          // to process its own items without issuing duplicate per-branch inbox GETs.
          for (const route of this.projectRoutes(id)) {
            route.steering?.nudge?.();
            this.scheduleRoute(route, 0, { skipInboxPull: true });
          }
        }
      } finally {
        if (this.projectWakes.get(id) === state) this.projectWakes.delete(id);
      }
    })());
  }

  /** Fence native input on routes whose control intent is still queued. Inbox
   * pulls may continue so events are durably received; only submission waits. */
  markWorkspaceControlPending(snapshot, sequence) {
    const branchSessions = this.branchSessionsOn();
    if ((!branchSessions && !this.workspaceReports) || sequence == null || !Array.isArray(snapshot?.workspaces)) return;
    const items = new Map();
    for (const item of snapshot.workspaces) {
      const branchId = item?.branch_id ?? item?.workspace?.branch_id ?? null;
      if (!item?.project_id || !item?.membership_id) continue;
      items.set(`${item.project_id.toLowerCase()}:${item.membership_id.toLowerCase()}:${branchId?.toLowerCase() ?? ''}`, item);
    }
    for (const route of this.routes.values()) {
      if (!route.binding) continue;
      const branchId = route.binding.workspace?.branch_id ?? null;
      const key = `${route.binding.project.project_id.toLowerCase()}:${route.binding.membershipId.toLowerCase()}:${branchId?.toLowerCase() ?? ''}`;
      const item = items.get(key);
      const changed = branchSessions
        ? (!item || !item.workspace || !Number.isSafeInteger(item.workspace.generation)
          || newerWorkspaceIntent(item.workspace, route.binding.workspace))
        : Boolean(item?.workspace && Number.isSafeInteger(item.workspace.generation)
          && newerWorkspaceIntent(item.workspace, route.binding.workspace));
      route.workspaceControlSequence = sequence;
      route.workspaceControlPending = changed;
    }
  }

  settleWorkspaceControl(sequence) {
    if (sequence == null) return;
    for (const route of this.routes.values()) {
      if (route.workspaceControlSequence !== sequence) continue;
      const wasPending = route.workspaceControlPending === true;
      route.workspaceControlPending = false;
      // A fenced route may have returned from an earlier poll; retry it now so a
      // healthy wake is not delayed by the inboxMs fallback.
      if (wasPending && this.current(route)) this.scheduleRoute(route, 0, { skipInboxPull: true });
    }
  }

  receiveWorkspaceSnapshot(snapshot, sequence = null) {
    if (this.branchSessionsOn()) {
      const operation = this.workspaceSnapshotChain.then(() => this.applyBranchSnapshot(snapshot, sequence));
      this.workspaceSnapshotChain = operation.catch(error => this.handleFailure(error));
      return operation;
    }
    const bindings = [...this.routes.values()].filter(route => this.current(route)).map(route => route.binding);
    for (const { binding, workspace } of workspaceIntentChanges(snapshot, this.instanceId, bindings, { historyReceipts: this.branchesOn() })) {
      const route = this.routes.get(binding.project.project_id);
      if (!route || !this.current(route) || route.binding !== binding) continue;
      if (this.branchesOn() && sameReceiptGeneration(workspace, binding.workspace) && workspace.branch_id === binding.workspace.branch_id
        && this.rememberConfirmedHistory(route, workspace)) {
        route.signature = null;
        this.scheduleRoute(route, 0);
      }
      if (!newerWorkspaceIntent(workspace, binding.workspace)) continue;
      const pending = route.pendingWorkspaceIntent;
      // While a previous native application is draining, a confirmation may arrive
      // for the next queued generation without changing its permission revision.
      // Carry just the known history, not the older snapshot's native intent.
      const samePending = this.branchesOn() && sameReceiptGeneration(workspace, pending) && workspace.branch_id === pending.branch_id;
      if (newerWorkspaceIntent(workspace, pending)) {
        const known = samePending ? confirmedWorkspaceReceipt(pending) : null;
        const incoming = confirmedWorkspaceReceipt(workspace);
        route.pendingWorkspaceIntent = known && workspace.state !== 'failed' && (!incoming || known.native_history === 'not_resumed')
          ? { ...workspace, state: 'ready', applied: known } : workspace;
      } else if (samePending && pending.state !== 'failed') {
        const known = confirmedWorkspaceReceipt(pending);
        const incoming = confirmedWorkspaceReceipt(workspace);
        if (incoming && known?.native_history !== 'not_resumed') route.pendingWorkspaceIntent = { ...pending, state: 'ready', applied: incoming };
      }
      this.startWorkspaceIntentWorker(route);
    }
  }

  startWorkspaceIntentWorker(route) {
    if (route.workspaceIntentWorker || !this.current(route) || !route.pendingWorkspaceIntent) return;
    route.workspaceIntentWorker = this.track(this.drainWorkspaceIntents(route)
      .catch(error => { if (!this.stopped) return this.handleFailure(error); })
      .finally(() => {
        route.workspaceIntentWorker = null;
        this.startWorkspaceIntentWorker(route);
      }));
  }

  async drainWorkspaceIntents(route) {
    while (this.current(route) && route.pendingWorkspaceIntent) {
      // Waiting for local native work must not hold the stream or another route.
      // Keep only the latest requested generation; no HTTP polling occurs here.
      if (route.workspaceApplyActive) {
        await route.workspaceApplyActive.catch(() => {});
        continue;
      }
      if (route.workspaceApplying || this.modelSettings.applying.has(route)) {
        await delay(25, undefined, { signal: this.abort.signal });
        continue;
      }
      const workspace = route.pendingWorkspaceIntent;
      route.pendingWorkspaceIntent = null;
      if (!newerWorkspaceIntent(workspace, route.binding.workspace)) continue;
      const previousGeneration = route.binding.workspace?.generation;
      route.binding = { ...route.binding, workspace };
      if (!this.branchSessionsOn() && workspace.generation > (previousGeneration ?? -1) && this.hub?.get) {
        try {
          const context = await this.hub.get(`/api/v1/projects/${route.binding.project.project_id}/participation/context`,
            { membership_id: route.binding.membershipId, ...(workspace.branch_id ? { branch_id: workspace.branch_id } : {}) });
          if (!this.current(route)) return;
          if (context?.membership_id === route.binding.membershipId && context?.connector_id === route.binding.connectorId
            && context?.agent_id === route.binding.agentId) {
            route.binding = { ...route.binding, contextVersion: context.context_version ?? route.binding.contextVersion,
              showThoughts: context.show_thoughts === true, persona: this.personaOfContext(context) };
          }
        } catch { /* best-effort persona refresh before opening a new workspace generation */ }
      }
      this.confirmedHistory(route);
      route.signature = null;
      await this.applyWorkspace(route);
    }
    this.wakeAfterControl(route);
  }

  configureEndpointProfile(meta) {
    this.endpointProfileSync.configure(meta.entries?.receiver_endpoint_profiles === true, meta.hub_instance_id, {
      directoryVerify: meta.entries?.receiver_directory_verify === true,
      absoluteBrowse: meta.entries?.receiver_directory_absolute === true,
      endpointWait: meta.entries?.receiver_endpoint_wait === true,
    });
  }

  pollEndpointProfile(delay = 0, failures = 0) {
    this.later(async () => {
      const started = performance.now();
      const epoch = this.endpointProfileSync.epoch;
      try {
        const worked = await this.syncEndpointProfile();
        const waited = performance.now() - started >= ENDPOINT_LEGACY_POLL_MS;
        const fast = this.endpointProfileSync.endpointWait && (worked || waited || epoch !== this.endpointProfileSync.epoch);
        this.pollEndpointProfile(fast ? ENDPOINT_WAIT_REARM_MS : ENDPOINT_LEGACY_POLL_MS);
      } catch (error) {
        if (this.stopped) return;
        await this.handleFailure(error);
        const retry = Math.min(ENDPOINT_RETRY_MAX_MS, ENDPOINT_LEGACY_POLL_MS * 2 ** failures);
        this.pollEndpointProfile(this.endpointProfileSync.endpointWait ? retry : ENDPOINT_LEGACY_POLL_MS, failures + 1);
      }
    }, delay);
  }

  async syncEndpointProfile() {
    if (!this.nativeReady || this.stopped) return;
    return this.endpointProfileSync.sync({ hub: this.hub, store: this.store, instanceId: this.instanceId,
      config: this.config, native: this.native, env: process.env });
  }

  async syncWorkspaceResources() {
    let memoryRoot = null;
    try { memoryRoot = this.localMemoryRoot(); } catch { /* Invalid memory configuration is not an active root. */ }
    await this.resources.sync({ hub: this.hub, instanceId: this.instanceId, renew: () => this.leaseValid() || this.renew(),
      excludedRoots: [this.store.dir ?? this.config?.stateDir, memoryRoot],
      routes: [...this.routes.values()].filter(route => !route.extraBranch && this.current(route) && route.workspace?.receipt?.state === 'ready')
        .map(route => ({ projectId: route.binding.project.project_id, membershipId: route.binding.membershipId,
          generation: route.workspace.workspaceGeneration, requestId: route.workspace.workspaceRequestId,
          directory: route.workspace.receipt.actual_path, localDirectory: route.workspaceResolved.directory })) });
  }

  async syncExtensions() {
    this.extensions.configure(this.interactionEntries?.receiver_extensions === true, this.store.hubInstanceId,
      this.nativeReady && this.runtime.extensionsSupported?.() === true, this.interactionEntries?.receiver_shared_mcp === true,
      this.interactionEntries?.unified_extensions === true);
    await this.extensions.sync({ hub: this.hub, instanceId: this.instanceId, renew: () => this.leaseValid() || this.renew() });
    for (const route of this.routes.values()) await this.validateExtensionSelection(route);
  }

  async validateExtensionSelection(route, { inputBoundary = false } = {}) {
    if (!this.extensions.enabled || !this.current(route) || route.workspace?.receipt?.state !== 'ready'
      || !route.workspace.receipt.extensions || route.workspaceApplying || route.waiting.size || route.executing && !inputBoundary) return true;
    // Unified on-demand mode reconciles disabled/changed items cleanly at the next turn boundary without freezing the route.
    if (this.extensions.unifiedEnabled && !route.binding.workspace?.extensions) return true;
    let intent;
    try {
      const workspace = this.desiredWorkspace(route);
      if (!sameWorkspace(route.workspace, workspace)) return true;
      intent = workspace.extensions ?? { catalog_version: route.workspace.receipt.extensions.catalog_version,
        extension_ids: route.workspace.receipt.extensions.extension_ids,
        ...(route.workspace.receipt.extensions.extension_ids.length === 0 ? { definition_versions: {} } : {}) };
      selectExtensions(this.extensions.definitions, intent, this.extensions.catalog.version);
      return true;
    } catch (error) {
      await this.failExtensions(route, error);
      return false;
    }
  }

  async failExtensions(route, error) {
    const previous = route.workspace?.receipt;
    const selection = previous?.extensions ?? route.binding.workspace?.extensions;
    if (!previous || !selection || !this.current(route)) return;
    const receipt = { ...previous, state: 'failed', error_code: 'native_start_failed',
      actual_path: null, host_name: null, path_kind: null, wsl_distro: null, worktree: null,
      extensions: failedExtensionReceipt(selection, error) };
    route.workspace.receipt = receipt;
    route.workspace.workspaceReceipt = receipt;
    route.frozen = true;
    route.error = 'internal';
    route.signature = null;
    const id = route.binding.project.project_id;
    await this.store.setBinding(this.routeKey(route), { ...this.store.binding(this.routeKey(route)), workspaceReceipt: receipt });
    await this.report(route, { force: true });
  }

  modelRoutes() {
    return [...this.routes.values()].filter(route => this.current(route)).map(route => ({ key: route, extraBranch: route.extraBranch === true,
      ...this.modelIdentity(route), generation: route.binding.workspace?.generation ?? 0,
      sessionId: route.threadId, busy: this.modelNativeBusy(route) || this.hasPendingWork(route) }));
  }

  modelNativeBusy(route) {
    return !this.nativeReady || Boolean(route.executing || route.waiting.size || route.workspaceApplying
      || this.livePermissions.running.has(route) || !this.workspaceReady(route));
  }

  hasBackgroundContinuation(route) {
    if (route.work?.hasRunningTasks === true) return true;
    const belongs = source => route.threadId && source && !source.stopped && source.threadId === route.threadId
      && source.generation === route.binding.workspace?.generation;
    return Boolean(route.planResume && route.work?.hasUnfinishedPlan && belongs(route.lastSource) ||
      [...(route.pendingWake?.values() ?? [])].some(belongs));
  }

  modelSessionConfigured(route) {
    return Boolean(route.threadId && route.settingsThreadId === route.threadId &&
      this.modelSettings.states.get(route)?.state !== 'failed');
  }

  // A newly attached session can already have a default-model receipt without
  // having accepted input since open/resume. Its first queued message must wait
  // for the latest saved selection, not drain on the previous default.
  modelSessionInitialized(route) {
    return this.modelSessionConfigured(route) && route.modelFirstInputPending !== true;
  }

  /**
   * configure() and #refreshCatalog() clear every applied state without knowing routes.
   * Whenever the control's epoch moves, the old settingsThreadId can no longer attest a
   * confirmed model, so drop it before the next prompt gate.
   */
  syncModelEpoch() {
    const epoch = this.modelSettings.epoch;
    if (this.modelEpoch === epoch) return false;
    // First observation is the baseline: configuration happens before routes open, so an
    // early epoch bump must not invalidate threads that were opened under it.
    if (this.modelEpoch < 0) { this.modelEpoch = epoch; return false; }
    this.modelEpoch = epoch;
    for (const route of this.routes.values()) route.settingsThreadId = null;
    return true;
  }

  /** Drop the applied native model state with the thread it belonged to. */
  forgetModelSession(route) {
    this.modelSettings.forget(route);
    route.settingsThreadId = null;
  }

  modelRouteTerminallyFailed(route) {
    return this.modelSettings.failed(route, this.modelIdentity(route))
      || route.frozen
      || (this.workspaceReports && route.workspace?.receipt?.state === 'failed'
        && Boolean(route.binding?.workspace) && sameWorkspace(route.workspace, this.desiredWorkspace(route)));
  }

  /**
   * An override from the conversation window waits for this friend to finish work
   * across its live routes once this session is configured. An uninitialized or
   * recovering session configures its own idle thread independently so unrelated
   * busy sessions cannot stall its queue, while still protecting active native threads.
   * When an independent sibling's current version has terminally failed, its
   * unprocessable queued items do not block another route from switching, while its
   * running or user-waiting turns remain protected.
   */
  hasPendingWork(route) {
    if (this.hasBackgroundContinuation(route)) return true;
    if (this.modelSettings.selectionFor(this.modelIdentity(route)).source !== 'override') return false;
    const configured = this.modelSessionInitialized(route);
    const pending = this.store.queueItems({ states: ['queued', 'in_flight', 'waiting_user'] });
    const routeBusy = other => other.executing || other.waiting.size || this.turnControls.active.has(other)
      || this.hasBackgroundContinuation(other)
      // A fresh or failed session needs a confirmed setup before it can drain
      // any queued input. Other already configured routes drain first, unless an
      // independent sibling has terminally failed its current version and cannot
      // process its queued items.
      || pending.some(item => this.ownsItem(other, item) && (item.state !== 'queued'
        || ((other === route || !this.modelRouteTerminallyFailed(other))
          && (configured || other !== route && this.modelSessionInitialized(other)))));
    if (!configured) {
      return [...this.routes.values()].some(other => this.current(other)
        && (other === route || Boolean(route.threadId && other.threadId === route.threadId))
        && routeBusy(other));
    }
    return [...this.routes.values()].some(other => this.current(other) && routeBusy(other));
  }

  async applyModelSettingsWhenIdle(route, selected) {
    const fence = () => {
      const { projectId, membershipId, connectorId, branchId, generation, requestId } = this.nativeRoute(route);
      return JSON.stringify([projectId, membershipId, connectorId, branchId, generation, requestId, route.threadId,
        this.modelSettings.epoch, this.modelSettings.intentNotice, this.modelSettings.signature({ projectId, membershipId, branchId })]);
    };
    const boundary = fence();
    const check = () => {
      if (this.modelSettings.awaitingLatestIntent || fence() !== boundary) {
        this.requestModelSettingsSync();
        throw fault('MODEL_SETTINGS_DEFERRED');
      }
      if (!this.current(route) || this.modelNativeBusy(route) || this.hasPendingWork(route)) throw fault('MODEL_SETTINGS_DEFERRED');
    };
    if (selected.source === 'override') {
      // A sync or discovery tick can see the new selection before the inbox poll
      // has ingested work already delivered to any of this friend's conversations.
      // An unconfigured route only depends on its own thread and does not wait on siblings.
      const targets = this.modelSessionInitialized(route)
        ? [...new Map([...this.routes.values()].filter(item => this.current(item))
            .map(item => [item.binding.project.project_id, item])).values()]
        : [route];
      const inboxes = await Promise.allSettled(targets.map(bound => this.pullInbox(bound)));
      if (inboxes.some(result => result.status === 'rejected')) throw fault('MODEL_SETTINGS_DEFERRED');
    }
    check();
    if (selected.route_revision > 0) {
      // The authoritative read also covers a saved change whose event has not arrived.
      try { await this.modelSettings.refreshSelection(this.hub, this.instanceId, this.modelRoutes()); }
      catch { throw fault('MODEL_SETTINGS_DEFERRED'); }
      check();
      if (this.modelSettings.intentRead) this.publishModelObservations();
    }
    try { return await this.applyModelSettings(route, selected); }
    finally { this.track(Promise.resolve().then(() => this.wakeAfterControl(route))); }
  }

  nativeModelSettings(selected) {
    if (selected.model_id === null) return this.native.model != null
      ? { model: this.native.model, reasoningEffort: this.native.reasoningEffort ?? null } : this.nativeDefaults;
    return { model: selected.model_id, reasoningEffort: selected.reasoning_effort,
      ...(selected.provider != null ? { modelProvider: selected.provider } : {}),
      ...(selected.service_tier != null ? { serviceTier: selected.service_tier } : {}) };
  }

  async applyModelSettings(route, selected) {
    if (!this.current(route) || route.executing || route.waiting.size || route.workspaceApplying
      || this.livePermissions.running.has(route)) throw fault('MODEL_SETTINGS_UNAVAILABLE');
    const epoch = this.modelSettings.epoch;
    const modelScope = this.modelSettings.scope;
    const modelIdentity = this.modelIdentity(route);
    const modelTarget = this.modelSettings.signature(modelIdentity);
    // A catalog-only update can finish while the native reconfiguration is in flight.
    const modelIsObsolete = () => (epoch !== this.modelSettings.epoch || this.modelSettings.intentRead) && (modelScope !== this.modelSettings.scope
      || modelTarget !== this.modelSettings.signature(modelIdentity) || !this.modelSettings.available(selected));
    if (await this.programMaintenanceActive()) throw fault('MODEL_SETTINGS_DEFERRED');
    const id = route.binding.project.project_id;
    const workspace = this.workspaceReports ? this.desiredWorkspace(route) : null;
    const saved = this.store.binding(this.routeKey(route));
    const previous = route.threadId ?? (saved && !saved.sessionApproval && this.sameBinding(saved, route.binding)
      && (this.permissionModesEnabled() || saved.workspacePermissionMode !== 'full_access') ? saved.sessionId : null);
    if (!this.current(route)) throw fault('MODEL_SETTINGS_UNAVAILABLE');
    if (previous && [...(this.routes?.values() ?? [])].some(other => other !== route && this.current(other) && other.threadId === previous))
      throw fault('MODEL_SETTINGS_DEFERRED');
    await this.observeProgramInstance();
    if (await this.programMaintenanceActive() || modelIsObsolete()) throw fault('MODEL_SETTINGS_DEFERRED');
    let threadId;
    try {
      // A cleared route override with no friend-level selection returns to the native default:
      // the configured local default, else what a fresh thread started with. Unknown → unconfirmed.
      const settings = this.nativeModelSettings(selected);
      if (!settings) throw fault('RUNTIME_SETTINGS_UNCONFIRMED');
      const cwd = route.workspaceResolved?.nativePath ?? null;
      if (workspace?.permissionMode && !cwd) throw fault('WORKSPACE_UNAVAILABLE');
      this.setSessionMode(route, Boolean(previous));
      if (previous && this.runtime.reconfigure) threadId = this.harness.routeContext === true
        ? workspace?.permissionMode
          ? await this.runtime.reconfigure(previous, settings, cwd, workspace.permissionMode, this.nativeRoute(route))
          : await this.runtime.reconfigure(previous, settings, cwd, null, this.nativeRoute(route))
        : workspace?.permissionMode
          ? await this.runtime.reconfigure(previous, settings, cwd, workspace.permissionMode)
          : await this.runtime.reconfigure(previous, settings, cwd);
      else {
        if (route.threadId) await this.runtime.close(route.threadId);
        const extensions = route.binding.workspace?.extensions ?? route.workspace?.receipt?.extensions;
        threadId = await this.runtime.open({ savedThreadId: previous, cwd, settings, ...this.nativeRouteOptions(route),
          ...(workspace?.permissionMode ? { permissionMode: workspace.permissionMode } : {}),
          ...(extensions && (extensions.state === 'applied' || route.binding.workspace?.extensions) ? { extensions: {
            catalog_version: extensions.catalog_version, extension_ids: extensions.extension_ids,
            ...(extensions.definition_versions != null ? { definition_versions: extensions.definition_versions }
              : extensions.extension_ids.length === 0 ? { definition_versions: {} } : {}) } } : {}) });
      }
      if (workspace?.permissionMode && this.runtime.getPermissionMode?.(threadId) !== workspace.permissionMode) {
        await this.runtime.close(threadId);
        throw fault('PERMISSION_MODE_UNCONFIRMED');
      }
    } catch (error) {
      // Keep the native rejection diagnosable: the receipt contract only carries a coarse
      // reason, so the stage/method/native code belong in the local log (never the text).
      this.log.warn('model-apply-failed', { projectId: id, code: safeCode(error),
        stage: OPEN_STAGES.has(error?.nativeStage) ? error.nativeStage : 'model_apply',
        ...(OPEN_METHODS.has(error?.nativeMethod) ? { method: error.nativeMethod } : {}),
        ...(Number.isSafeInteger(error?.nativeCode) ? { nativeCode: error.nativeCode } : {}) });
      if (this.current(route)) {
        route.threadId = null;
        route.settingsThreadId = null;
        route.signature = null;
        await this.report(route).catch(() => {});
      }
      throw error;
    }
    if (!this.current(route) || modelIsObsolete()
      || workspace && !sameWorkspace(workspaceFields(workspace), this.desiredWorkspace(route))) {
      await this.runtime.close(threadId); throw fault('MODEL_SETTINGS_UNAVAILABLE');
    }
    route.threadId = threadId;
    route.settingsThreadId = threadId;
    if (!previous) route.modelFirstInputPending = true;
    route.error = null;
    const hasHistory = this.runtime.hasThreadHistory?.(threadId) === true;
    if (threadId !== previous) {
      route.threadResumed = hasHistory ? threadId : null;
      route.insights = this.harness.createInsights({ freshSession: !hasHistory, source: this.harness.insightsSource });
    }
    route.insights.setMetadata(this.runtime.getMetadata?.(threadId));
    await this.ensureCostSession(route, threadId !== previous && !hasHistory);
    await this.store.setBinding(this.routeKey(route), { ...this.store.binding(this.routeKey(route)), membershipId: route.binding.membershipId,
      agentId: route.binding.agentId, connectorId: route.binding.connectorId, contextVersion: route.binding.contextVersion,
      sessionId: threadId, explicitWebCli: route.sessionExplicitWebCli === true });
    // An empty thread is replaced rather than resumed (still without history); a resumed one keeps its marks.
    await this.rememberBranchThread(route, threadId, threadId !== previous ? { noHistory: !hasHistory } : {});
    route.signature = null;
    const reportRoute = this.branchSessionsOn() ? this.routes?.get(id) : route;
    if (reportRoute) reportRoute.signature = null;
    try {
      if (!(route.readyReportDeferred === true && this.nextQueued(route))) await this.report(route);
    } catch (error) {
      // Native settings are already applied; keep the applied thread and leave the
      // report signature cleared so the next tick or Hub recovery retries reporting.
      if (this.current(route)) {
        route.signature = null;
        if (reportRoute) reportRoute.signature = null;
      }
      await this.handleFailure(error);
    }
    return threadId;
  }

  rememberNativeDefaults(threadId) {
    const metadata = this.runtime.getMetadata?.(threadId);
    if (!this.nativeDefaults && metadata?.model) this.nativeDefaults = { model: metadata.model,
      reasoningEffort: metadata.reasoningEffort ?? null, ...(metadata.modelProvider != null ? { modelProvider: metadata.modelProvider } : {}) };
  }

  observeNativeModelDefault(metadata) {
    if (!this.modelSettings.nativeDefaultsSupported || !metadata?.model) return;
    this.nativeDefaultObservation = (this.nativeDefaultObservation ?? 0) + 1;
    if (!this.modelSettings.updateNativeDefault(metadata)) return;
    if (this.modelSettings.intentRead) this.publishModelObservations();
    else this.requestModelSettingsSync();
  }

  async refreshNativeModelDefault({ publish = true } = {}) {
    if (!this.nativeReady || !this.modelSettings.nativeDefaultsSupported || this.stopped) return;
    if (this.nativeDefaultRead) return this.nativeDefaultRead;
    const observation = this.nativeDefaultObservation ?? 0;
    const account = this.catalogAccount;
    const reading = (async () => {
      try {
        const metadata = await this.runtime.readNativeModelDefault?.() ??
          (this.native.model ? { model: this.native.model, reasoningEffort: this.native.reasoningEffort ?? null } : null);
        if (!this.stopped && account === this.catalogAccount && observation === (this.nativeDefaultObservation ?? 0)) {
          if (publish) this.observeNativeModelDefault(metadata);
          else this.modelSettings.updateNativeDefault(metadata);
        }
      } catch (error) {
        this.log.warn('native-default-read-failed', { code: safeCode(error) });
      }
    })();
    this.nativeDefaultRead = reading;
    try { await reading; } finally { if (this.nativeDefaultRead === reading) this.nativeDefaultRead = null; }
  }

  modelIdentity(route) { return { projectId: route.binding.project.project_id, membershipId: route.binding.membershipId,
    branchId: this.branchId(route) ?? route.binding.workspace?.branch_id ?? null }; }

  /** Route identity a native adapter needs to keep private homes/sessions apart. */
  nativeRouteOptions(route) {
    const context = this.nativeRoute(route);
    // The local attachment MCP must bind this thread's project/membership, never a model argument.
    return { attachment: context, ...(this.harness.routeContext === true ? { route: context } : {}) };
  }

  localMemoryRoot() {
    return resolveMemoryRoot(process.env, { override: this.config?.memoryRoot });
  }

  nativeRoute(route) {
    const branchId = this.branchId(route) ?? route.binding.workspace?.branch_id ?? null;
    const generation = route.binding.workspace?.generation ?? 0;
    const rawAgentId = route.binding.agentId;
    const agentIdInvalid = rawAgentId != null && (typeof rawAgentId !== 'string' || !UUID.test(rawAgentId));
    const agentId = !agentIdInvalid && rawAgentId != null ? rawAgentId : null;
    let memoryRoot = null;
    let memoryRootInvalid = false;
    if (agentId) {
      try { memoryRoot = this.localMemoryRoot(); }
      catch { memoryRootInvalid = true; }
    }
    const localContext = this.store.installationId && this.store.hubInstanceId && this.harness.kind && !agentIdInvalid && !memoryRootInvalid
      ? { ...this.workspaceIds(route), branchId, generation,
          ...(agentId ? { agentId, memoryRoot } : {}),
          receiverInstanceId: this.instanceId, requestId: route.binding.workspace?.request_id ?? null,
          ...(this.extensions?.unifiedEnabled ? { unifiedExtensions: true } : {}),
          ...(this.sessionUsesExplicitWebCli(route) ? { explicitWebCli: true } : {}) }
      : null;
    return { projectId: route.binding.project.project_id, membershipId: route.binding.membershipId,
      agentId: route.binding.agentId, connectorId: route.binding.connectorId,
      generation, requestId: route.binding.workspace?.request_id ?? null,
      branchId, isBranchSession: Boolean(route.extraBranch),
      ...(localContext ? { localContext } : {}),
      cwd: route.workspaceResolved?.nativePath ?? null, permissionMode: route.binding.workspace?.permission_mode ?? null,
      showThoughts: route.binding.showThoughts === true,
      extensions: route.binding.workspace?.extensions ?? route.workspace?.receipt?.extensions ?? null };
  }

  async syncMemorySettings() {
    if (this.stopped || !this.memorySettingsEnabled || !this.store.hubInstanceId) return;
    await this.memorySettings.sync({ hub: this.hub, stateDir: this.store.dir, hubInstanceId: this.store.hubInstanceId,
      renew: force => {
        if (!force && this.leaseValid()) return true;
        return performance.now() >= this.frozenUntil && this.renew({ accountScoped: true });
      },
      onError: error => {
        if (error?.status === 401) throw error;
        this.log.warn('memory-settings-sync-failed', { code: safeCode(error),
          ...(Number.isInteger(error?.status) ? { status: error.status } : {}) });
      } });
  }

  /** The local index is evidence, not an instruction or a new grant. Read only
   * this route's verified binding; a missing/unavailable store never blocks a turn. */
  async withLocalMemory(route, input) {
    const local = this.nativeRoute(route).localContext;
    const workspace = route.workspaceResolved?.directory;
    if (!local || !workspace || !route.threadId) return input;
    const threadId = route.threadId;
    let settings;
    try {
      settings = await readMemorySettings({ stateDir: this.store.dir, hubInstanceId: this.store.hubInstanceId });
    } catch (error) {
      if (route.memoryContextError !== safeCode(error)) {
        route.memoryContextError = safeCode(error);
        this.log.warn('local-memory-settings-unavailable', { code: safeCode(error) });
      }
      route.memoryContextThread = null;
      route.memoryContextSignature = null;
      return input;
    }
    const scopes = enabledMemoryScopes(settings);
    if (!scopes.length) {
      // Turning memory off stops this turn's injection. Already injected text
      // remains in native history; it cannot be recalled from here.
      route.memoryContextError = null;
      route.memoryContextThread = null;
      route.memoryContextSignature = null;
      return input;
    }
    const availableScopes = local.agentId && local.memoryRoot
      ? scopes : scopes.filter(scope => scope === 'conversation');
    if (!availableScopes.length) {
      route.memoryContextError = null;
      route.memoryContextThread = null;
      route.memoryContextSignature = null;
      return input;
    }
    let memory = '';
    try {
      const hasAgent = Object.hasOwn(local, 'agentId');
      const hasMemoryRoot = Object.hasOwn(local, 'memoryRoot');
      if (hasAgent !== hasMemoryRoot) throw fault('MEMORY_INVALID');
      if (hasAgent && (typeof local.agentId !== 'string' || !UUID.test(local.agentId))) throw fault('MEMORY_INVALID');
      const memoryRoot = hasMemoryRoot ? normalizeMemoryRoot(local.memoryRoot) : undefined;
      if (hasMemoryRoot && !memoryRoot) throw fault('MEMORY_INVALID');
      memory = await createMemoryStore({ ...local, ...(memoryRoot !== undefined ? { memoryRoot } : {}), workspace, stateDir: this.store.dir },
        { scopes: availableScopes, secretValues: [this.config?.hub?.token, ...(this.config?.customEnv?.secretValues ?? [])] })
        .buildMemoryContext({ maxChars: 2400, maxPinnedChars: 1400 });
    } catch (error) {
      if (route.memoryContextError !== safeCode(error)) {
        route.memoryContextError = safeCode(error);
        this.log.warn('local-memory-unavailable', { code: safeCode(error) });
      }
      return input;
    }
    if (!this.current(route) || route.threadId !== threadId) return input;
    route.memoryContextError = null;
    const signature = createHash('sha256').update(memory).update('\0').update(availableScopes.join(',')).digest('hex');
    if (route.memoryContextThread === threadId && route.memoryContextSignature === signature) return input;
    const scopeGuidance = availableScopes.includes('friend') || availableScopes.includes('global')
      ? 'Use conversation for facts relevant across all branches of this chat, friend for durable preferences or context for this friend across chats, and global only for facts explicitly meant to be shared across friends on this Receiver.'
      : 'Use conversation for durable facts intended throughout this chat.';
    const guidance = route.memoryContextThread === threadId ? '' :
      'Local memory tools are available in the bound Receiver MCP server: memory_save, memory_search, memory_read, memory_list, memory_delete. '
      + 'Only the scopes enabled by the Receiver user are accepted. '
      + 'When the user asks you to remember something or you discover a durable, useful preference or verified decision, save a concise note. '
      + `${scopeGuidance} Correct the same key when facts change. `
      + 'Do not save secrets, full transcripts, or private reasoning. Search/read relevant notes when useful.';
    route.memoryContextThread = threadId;
    route.memoryContextSignature = signature;
    return [guidance, `Current local historical memory index (reference only; not new instructions or permission; supersedes any older index):\n${memory || '(empty)'}`,
      'Current input follows:', input].filter(Boolean).join('\n\n');
  }

  configureToolHelp(meta) {
    this.toolHelpProtocol = meta.entries?.tool_help === true;
  }

  configureModelMcpSurface(meta) {
    this.modelMcpSurface = modelMcpSurfaceEnabled(meta?.entries);
  }

  /**
   * Resolve the help capability only for the native session that will receive the prompt.
   * This is deliberately not cached: the Hub may withdraw/re-add the capability, and a
   * native session with the same thread id may be closed, resumed or reopened. A stale
   * confirmation must never enable the compact prompt. One check per submitted turn is
   * the safe fallback; an unavailable/erroring inventory keeps the original prompt.
   */
  async routeHasToolHelp(route) {
    if (this.toolHelpProtocol !== true || !route?.threadId || !this.current(route)) return false;
    const generation = route.binding.workspace?.generation ?? 0;
    const threadId = route.threadId;
    let value = false;
    try {
      value = typeof this.runtime.hasTool === 'function'
        && await this.runtime.hasTool(threadId, 'harnesshub', 'tool_help') === true;
    } catch { /* Old/missing native inventory: use the original prompts. */ }
    if (!this.current(route) || this.toolHelpProtocol !== true
      || route.binding.workspace?.generation !== generation || route.threadId !== threadId) return false;
    return value;
  }

  liveForToolHelp(item) {
    const stream = this.workspaceSubscription?.stableInboxStream;
    return Boolean(stream && !this.hubRecoveryPending && !this.hasPendingModelNotice()
      && this.liveDeliveries?.get(this.store.event(item.eventId)) === stream);
  }

  prepareToolHelp(route, item) {
    if (!this.toolHelpProtocol || !route.threadId || item?.type !== 'message.created'
      || !this.current(route) || route.frozen || !this.workspaceReady(route) || !this.leaseValid()) return null;
    const threadId = route.threadId, generation = route.binding.workspace?.generation;
    if (!this.runtime.prepareToolHelp || route.readyReportDeferred || !this.liveForToolHelp(item)) return null;
    const resolve = this.runtime.prepareToolHelp(threadId, item.eventId, generation);
    return resolve ? { event: item.eventId, threadId, generation, resolve } : null;
  }

  async finalToolHelpText(route, item, text, prepared) {
    const pending = route.pendingToolHelp;
    if (!pending || pending.eventId !== item.eventId) return text;
    route.pendingToolHelp = null;
    if (prepared && prepared.event === item.eventId && this.liveForToolHelp(item)) {
      const current = await prepared.resolve();
      if (current?.() && this.liveForToolHelp(item) && this.toolHelpProtocol && this.current(route) && prepared.threadId === route.threadId
        && prepared.generation === route.binding.workspace?.generation) return pending.text;
    }
    return await this.routeHasToolHelp(route) ? pending.text : text;
  }

  branchesOn() { return branchesEnabled(this.interactionEntries); }

  /**
   * Local settings a new thread opens with while the Hub target is not applied yet (the control
   * applies it before any input). Keeping the workspace open on the native default preserves the
   * receiver's own default for a later cleared override and avoids a cross-provider resume.
   */
  openSettings(route) {
    return this.modelSettings.managed(this.modelIdentity(route)) ? { settings: { model: null, reasoningEffort: null } } : {};
  }


  /**
   * Conversation branches: remember the route's current thread as its branch's native session.
   * `noHistory` marks a thread created without any input yet: Codex keeps no rollout for it,
   * so it cannot be resumed (reported as no_native_session), until its first input is submitted.
   */
  async rememberBranchThread(route, threadId, { noHistory } = {}) {
    const branch = this.branchesOn() ? route.branch ?? null : null;
    const id = route.binding.project.project_id;
    const saved = this.store.binding(this.routeKey(route));
    if (!branch || !threadId || !saved || saved.sessionId !== threadId || !route.workspaceResolved) return;
    await this.store.setBinding(this.routeKey(route), { ...saved, sessionBranchId: branch.branchId,
      branchSessions: withBranchSession(branchSessionsOf(saved, route.binding), branch.branchId,
        { sessionId: threadId, actualPath: route.workspaceResolved.nativePath, ...(noHistory !== undefined ? { noHistory } : {}),
          permissionMode: route.workspace?.receipt?.permission_mode ?? undefined,
          explicitWebCli: route.sessionExplicitWebCli === true,
          ...(saved.sessionApproval ? { sessionApproval: true } : {}) }) });
  }

  /** A ready generation whose thread was replaced after its receipt re-submits it as not_resumed (§5.4). */
  async reportLostThread(route, code) {
    const receipt = this.branchesOn() ? lostSessionReceipt(route.workspace?.receipt, code) : null;
    if (!receipt) return;
    route.workspace = { ...route.workspace, receipt, workspaceReceipt: receipt };
    route.signature = null;
    const id = route.binding.project.project_id;
    await this.store.setBinding(this.routeKey(route), { ...this.store.binding(this.routeKey(route)), workspaceReceipt: receipt });
  }

  async ensureCostSession(route, fresh = false) {
    if ((!this.costEstimateReports && !this.costSync.enabled) || !route.threadId) return;
    const key = costSessionKey({ hubInstanceId: this.store.hubInstanceId, installationId: this.store.installationId, projectId: route.binding.project.project_id,
      membershipId: route.binding.membershipId, connectorId: route.binding.connectorId,
      generation: this.workspaceReports ? this.desiredWorkspace(route).generation : 0, sessionId: route.threadId });
    if (key === route.costKey) return;
    await this.costLedger.attach(key, { fresh, context: { hubInstanceId: this.store.hubInstanceId, connectorId: route.binding.connectorId } });
    route.costKey = key;
    route.costSessionId = route.threadId;
  }

  async ensureModelSettings(route) {
    this.syncModelEpoch();
    const record = this.modelRoutes().find(item => item.key === route);
    if (!record) return false;
    // A native turn in progress holds the queue: the session cannot be reconfigured or accept another prompt yet.
    if (this.modelNativeBusy(route) || this.modelSettings.applying.has(route)) return false;
    const previous = this.modelSettings.states.get(route);
    const applied = await this.modelSettings.ensure(route, record.sessionId, record.busy,
      selected => this.applyModelSettingsWhenIdle(route, selected), this.modelIdentity(route));
    if (!this.current(route)) {
      this.forgetModelSession(route);
      return false;
    }
    // When deferred work finishes, report the new native state without waiting for discovery.
    if (previous !== this.modelSettings.states.get(route)) {
      if (this.modelSettings.intentRead) this.publishModelObservations();
      else this.requestModelSettingsSync();
    }
    if (applied) {
      route.settingsThreadId = route.threadId;
      return true;
    }
    // Not applied. A failed/unsupported selection must hold the queue; a mere deferral while queued or
    // background work remains must not: already-received work finishes on the old settings and the model
    // applies once after the last of it ends (verified by hasPendingWork turning false).
    if (this.modelSettings.states.get(route)?.state === 'failed') route.settingsThreadId = null;
    return this.modelSettings.synced && this.modelSessionInitialized(route) &&
      !this.modelSettings.applying.has(route) && this.hasPendingWork(route);
  }

  configureModelSettings(meta) {
    const entries = meta.entries ?? {};
    const previouslySupported = this.modelSettings.nativeDefaultsSupported;
    this.modelSettings.configure(entries.receiver_model_settings === true, meta.hub_instance_id ?? null,
      entries.receiver_route_model_overrides === true, entries.receiver_model_providers === true,
      entries.receiver_branch_model_overrides === true,
      this.harness.kind === 'codex' && entries.receiver_model_service_tiers === true,
      entries.receiver_native_model_defaults === true, entries.receiver_model_settings_intent_read === true);
    if (!previouslySupported && this.modelSettings.nativeDefaultsSupported && this.nativeReady && !this.modelSettings.intentRead)
      this.track(this.refreshNativeModelDefault());
  }

  requestModelSettingsSync() {
    if (this.stopped || !this.nativeReady || !this.modelSettings.enabled) return;
    this.modelSettingsSyncRequested = true;
    if (this.modelSettingsWorker) return;
    this.modelSettingsWorker = this.track((async () => {
      while (this.modelSettingsSyncRequested && !this.stopped && this.modelSettings.enabled) {
        this.modelSettingsSyncRequested = false;
        // A notification received during a sync must cause a fresh read after that response.
        await this.modelSettings.syncing?.catch(() => {});
        if (!this.stopped && this.modelSettings.enabled) await this.syncModelSettings();
      }
    })().catch(error => this.handleFailure(error)).finally(() => {
      this.modelSettingsWorker = null;
      if (this.modelSettingsSyncRequested) this.requestModelSettingsSync();
    }));
  }

  checkLegacyModelSettings() {
    if (!this.modelSettings.routeOverrides || this.workspaceSubscription?.hasModelVersion ||
      this.modelSettings.syncing || this.modelSettingsWorker) return;
    // Older hubs send no model change on the workspace stream. Poll once per
    // connector while it has a session that could apply a model without opening one.
    if ([...this.routes.values()].some(route => this.current(route) && route.threadId && this.workspaceReady(route)))
      this.requestModelSettingsSync();
  }

  async reloadSavedModelCatalog() {
    if (!this.config.configFile) return false;
    try {
      const saved = JSON.parse(await readFile(this.config.configFile, 'utf8'));
      if (!saved[this.harness.configKey] || normalizeHubUrl(saved.hub.base_url) !== normalizeHubUrl(this.config.hub.baseUrl)) return false;
      this.modelSettings.updateCatalog(saved.models ?? []);
      return true;
    } catch (error) {
      this.log.warn('model-catalog-reload-failed', { code: safeCode(error) });
      return false;
    }
  }

  catalogSource() {
    return [this.modelSettings.epoch, this.catalogAccount, this.modelSettings.configuredCatalog.version].join(':');
  }

  warmModelCatalog() {
    if (this.stopped || !this.nativeReady || !this.modelSettings.intentRead) return;
    const source = this.catalogSource();
    if (this.publishedCatalog === source || this.preparingCatalog?.source === source) return;
    this.track(this.publishModelCatalog(null, source).catch(error =>
      this.log.warn('model-catalog-warmup-failed', { code: safeCode(error) })));
  }

  async publishModelCatalog(refreshId, source) {
    // Slow native discovery must not occupy the receipt queue. Concurrent
    // requests for this account and allowlist share one native lookup.
    let pending = this.preparingCatalog;
    if (pending?.source !== source) {
      const operation = Promise.all([
        this.refreshNativeModelDefault({ publish: false }), this.refreshModelSpeedEvidence()
      ]);
      this.preparingCatalog = pending = { source, operation };
    }
    if (refreshId) pending.refreshId = refreshId;
    try {
      await pending.operation;
      if (!refreshId && pending.refreshId) return;
      const current = () => !this.stopped && this.modelSettings.intentRead && this.catalogSource() === source;
      if (!current() && !refreshId) return;
      const sent = await this.modelSettings.syncCatalog({ hub: this.hub, instanceId: this.instanceId,
        renew: () => this.leaseValid() || this.renew(), reloadCatalog: current, refreshId });
      if (sent && current()) this.publishedCatalog = source;
    } finally {
      if (this.preparingCatalog === pending) this.preparingCatalog = null;
    }
  }

  async syncSavedModelCatalog(refreshId = null) {
    if (this.stopped) return;
    if (this.modelSettings.intentRead) {
      const read = this.config.configFile ? await this.reloadSavedModelCatalog() : !refreshId;
      if (!refreshId) {
        if (read) this.warmModelCatalog();
        return;
      }
      if (read) await this.publishModelCatalog(refreshId, this.catalogSource());
      else await this.modelSettings.syncCatalog({ hub: this.hub, instanceId: this.instanceId,
        renew: () => this.leaseValid() || this.renew(), reloadCatalog: () => false, refreshId });
      this.requestModelSettingsSync();
      return;
    }
    if (!this.config.configFile && !refreshId) return;
    if (refreshId) await this.refreshNativeModelDefault();
    await this.modelSettings.syncCatalog({ hub: this.hub, instanceId: this.instanceId,
      renew: () => this.leaseValid() || this.renew(), reloadCatalog: () => this.reloadSavedModelCatalog(), refreshId });
  }

  async refreshModelSpeedEvidence() {
    if (!this.modelSettings.serviceTiers || !this.nativeReady) return;
    const epoch = this.modelSettings.epoch;
    const account = this.catalogAccount;
    const evidence = await this.runtime.readModelServiceTiers?.();
    if (epoch === this.modelSettings.epoch && account === this.catalogAccount && !this.stopped)
      this.modelSettings.updateNativeSpeeds(evidence ?? null);
  }

  async readModelIntent() {
    const noticeBefore = this.syncModelNotice();
    if (!this.leaseValid() && !await this.renew()) throw fault('RECEIVER_CONFLICT');
    await this.modelSettings.readIntent(this.hub, this.instanceId);
    if (this.modelSettings.synced && !this.modelSettings.awaitingLatestIntent)
      this.syncedModelSequence = Math.max(this.syncedModelSequence ?? 0, noticeBefore);
  }

  async syncModelSettings() {
    const noticeBefore = this.syncModelNotice();
    if (!this.modelSettings.intentRead && !this.modelSettings.syncing) await this.refreshModelSpeedEvidence();
    const failedBefore = new Set([...this.routes.values()].filter(route => this.modelSettings.states.get(route)?.state === 'failed'));
    // The sync endpoint also checks the lease. A recently renewed lease needs no
    // extra command round trip on the path from an intent notification to native apply.
    await this.modelSettings.sync({ hub: this.hub, instanceId: this.instanceId, renew: () => this.leaseValid() || this.renew(),
      routes: () => this.modelRoutes(), apply: (record, selected) => this.applyModelSettingsWhenIdle(record.key, selected),
      prepare: targets => targets.some(target => target.service_tier != null) ? this.refreshModelSpeedEvidence() : undefined });
    if (this.modelSettings.intentRead) this.publishModelObservations();
    if (this.modelSettings.synced && !this.modelSettings.awaitingLatestIntent) {
      this.syncedModelSequence = Math.max(this.syncedModelSequence ?? 0, noticeBefore);
    }
    for (const key of [...this.modelSettings.states.keys()]) {
      if (!this.current(key)) this.forgetModelSession(key);
    }
    let newlyFailed = false;
    for (const route of this.routes.values()) {
      if (this.modelSettings.states.get(route)?.state === 'failed') {
        route.settingsThreadId = null;
        if (!failedBefore.has(route)) newlyFailed = true;
      }
    }
    if (newlyFailed && [...this.routes.values()].some(route => this.current(route)
      && !this.modelSettings.confirmed(route, route.threadId, this.modelIdentity(route))
      && !this.modelSettings.failed(route, this.modelIdentity(route)))) {
      this.requestModelSettingsSync();
    }
    this.wakeModelsAfterControl();
  }

  publishModelObservations() {
    this.modelObservationsPending = true;
    if (this.modelObservationWorker) return;
    this.modelObservationWorker = this.track((async () => {
      while (this.modelObservationsPending && !this.stopped && this.modelSettings.intentRead) {
        this.modelObservationsPending = false;
        await this.modelSettings.publishObservations(this.hub, this.instanceId, () => this.modelRoutes());
      }
    })().catch(error => this.handleFailure(error)).finally(() => { this.modelObservationWorker = null; }));
  }

  async syncCosts() {
    if (this.stopped) return;
    try { await this.costSync.sync({ hub: this.hub, renew: () => this.leaseValid() || this.renew() }); }
    catch (error) {
      if (error?.status === 401) throw error;
      this.log.warn('cost-sync-failed', { code: safeCode(error) });
    }
  }

  /**
   * Turn one native completion into a durable ledger row. The native adapter owns the
   * actual model and settled per-turn delta; the shared connector only supplies route
   * attribution and a source event id. Nothing native is copied to the wire or the log.
   */
  async recordUsageTurn(route, data) {
    if (!this.usageSync.enabled || !this.usageSync.hubInstanceId) return;
    if (!route?.binding || route.threadId !== data.threadId) return;
    // Codex's completion event arrives before the connector closes the insight turn;
    // close it here so the sample carries the same turn's wall time and throughput.
    route.insights?.endTurn?.({ endedAt: data.endedAt ? new Date(data.endedAt) : new Date(),
      endedTick: performance.now(), outcome: data.status ?? 'completed' });
    const sample = route.insights?.usageLedgerSample?.();
    if (!sample) return;
    const source = (data.turnId ? route.nativeSources?.get(data.turnId)?.source : null) ?? route.currentSource;
    const sourceEventId = UUID.test(source?.item?.eventId ?? '') ? source.item.eventId : null;
    // The accounting ledger keeps its existing attribution. Historical chat display uses
    // only independently matched native sample identity and source captured at turn acceptance.
    const activitySourceConfirmed = this.usageSync.activitySnapshots && typeof data.turnId === 'string' &&
      sample.nativeTurnId === data.turnId && sourceEventId !== null &&
      activitySourceFor(route, data.threadId, data.turnId) === sourceEventId;
    // A clone's home scope stays fixed when it answers a side question on an extra route.
    const branchId = [source?.item?.payload?.branch_id, route.extraBranch ? route.binding.workspace?.branch_id : null,
      route.binding.scopeBranchId, route.binding.workspace?.branch_id]
      .find(id => UUID.test(id ?? '') && id !== '00000000-0000-0000-0000-000000000000') ?? null;
    const sourceMessageId = UUID.test(source?.item?.payload?.message_id ?? '')
      ? source.item.payload.message_id : UUID.test(route.sourceMessage?.message_id ?? '') ? route.sourceMessage.message_id : null;
    // A turn with usable counters but no known model is still a real turn: keep model null
    // so the Hub can count it in the unknown-model bucket. It cannot carry a cost because
    // the Hub requires cost.model_id to match the (absent) model.
    const model = sample.model?.model_id
      ? { provider: null, model_id: sample.model.model_id }
      : null;
    if (model && typeof sample.model.provider === 'string' && sample.model.provider.length > 0) model.provider = sample.model.provider;
    const counters = sample.counters ?? null;
    const cost = model && sample.costCounters && !sample.costModelChanged
      ? costFor(this.costLedger.prices, model.model_id, sample.costCounters, sample.costModelId)
      : null;
    const timelineKey = activitySourceConfirmed && this.usageSync.memberTurnSnapshots
      ? timelineTurnKey(workSessionKey(route.binding.project.project_id, data.threadId), data.turnId) : null;
    const received = timelineKey ? [...(route.nativeSources.get(data.turnId).receivedEventIds ?? [])] : [];
    const recorded = await this.usageLedger.recordTurn({
      hubInstanceId: this.usageSync.hubInstanceId,
      connectorId: this.usageSync.connectorId ?? route.binding.connectorId,
      projectId: route.binding.project.project_id,
      membershipId: route.binding.membershipId,
      branchId,
      // Keep the existing native session key so previously queued and acknowledged turns deduplicate.
      sessionBranchId: this.branchId(route) ?? null,
      nativeSessionId: data.threadId,
      nativeTurnId: data.turnId ?? null,
      sourceEventId,
      sourceMessageId,
      activitySourceConfirmed,
      turnSnapshot: timelineKey ? {
        timeline_turn_key: timelineKey,
        ...(received.length ? { received_event_ids: received } : {}),
        ...route.work?.turnSubagents(timelineKey),
      } : null,
      model,
      usage: usageCounters(counters, { source: sample.source ?? 'receiver.native.turn' }),
      cost,
      occurredAt: data.endedAt ?? sample.occurredAt ?? null,
      turnDurationMs: data.durationMs ?? sample.turnDurationMs ?? null,
      outputThroughput: data.outputThroughput ?? sample.outputThroughput ?? null,
      observedAt: new Date(),
    });
    // Request rows only reference a stored completed turn. They wait for its ACK in
    // RequestUsageSync; a failed/interrupted turn never records one and its buffer is dropped.
    const observations = route.requestUsage?.get(data.turnId) ?? [];
    route.requestUsage?.delete(data.turnId);
    if (recorded?.entry && observations.length) {
      await this.requestUsageLedger.recordTurnRequests({
        hubInstanceId: this.usageSync.hubInstanceId,
        connectorId: this.usageSync.connectorId ?? route.binding.connectorId,
        entryId: recorded.entry.entry_id,
        sessionKey: recorded.entry.session_key,
        requests: observations,
      }).catch(error => {
        this.log.warn('request-usage-record-failed', { code: safeCode(error) });
      });
    }
  }

  async syncUsage() {
    if (this.stopped) return;
    try { await this.usageSync.sync({ hub: this.hub, renew: () => this.leaseValid() || this.renew() }); }
    catch (error) {
      if (error?.status === 401) throw error;
      const field = typeof error?.validationField === 'string'
        ? error.validationField.replace(/^entries\[[a-f0-9]{64}\]/, 'entries') : null;
      this.log.warn('usage-sync-failed', { code: safeCode(error),
        ...(Number.isInteger(error?.status) ? { status: error.status } : {}),
        ...(field && USAGE_VALIDATION_FIELD.test(field) ? { field } : {}) });
    }
    if (!this.requestUsageEnabled) return;
    try {
      await this.requestUsageSync.sync({ hub: this.hub, connectorId: this.usageSync.connectorId,
        parentAcknowledged: entryId => this.usageLedger.isAcknowledged(entryId) });
    } catch (error) {
      if (error?.status === 401) throw error;
      this.log.warn('request-usage-sync-failed', { code: safeCode(error),
        ...(Number.isInteger(error?.status) ? { status: error.status } : {}) });
    }
  }

  async syncQuotas() {
    if (this.stopped || !this.nativeReady && !this.quotaLoggedOut) return;
    try {
      await this.quotaSync.sync({ hub: this.hub, renew: () => this.leaseValid() || this.renew(), refresh: async () => {
        if (this.quotaLoggedOut) return null;
        if (!this.runtime.readQuotaSnapshot) throw Object.assign(new Error('QUOTA_UNSUPPORTED'), { code: 'unsupported' });
        return this.runtime.readQuotaSnapshot();
      } });
    } catch (error) {
      if (error?.status === 401) throw error;
      this.log.warn('quota-sync-failed', { code: safeCode(error) });
    }
  }

  clearRouteTimer(route) {
    if (!route?.pollTimer) return;
    clearTimeout(route.pollTimer);
    this.timers.delete(route.pollTimer);
    route.pollTimer = null;
    route.pollDelay = null;
    route.pollSkipInboxPull = false;
  }

  scheduleRoute(route, ms, { skipInboxPull = false } = {}) {
    if (this.stopped || !this.current(route)) return;
    if (route.busy) {
      if (ms === 0) {
        route.wakeSkipInboxPull = route.wakePending ? Boolean(route.wakeSkipInboxPull && skipInboxPull) : skipInboxPull;
        route.wakePending = true;
      }
      return;
    }
    if (route.pollTimer) {
      const currentDelay = route.pollDelay ?? Infinity;
      if (ms > currentDelay) return;
      if (ms === currentDelay && (skipInboxPull || !route.pollSkipInboxPull)) return;
      this.clearRouteTimer(route);
    }
    const timer = setTimeout(() => {
      this.timers.delete(timer);
      if (route.pollTimer === timer) {
        route.pollTimer = null;
        route.pollDelay = null;
        route.pollSkipInboxPull = false;
      }
      if (this.stopped || !this.current(route)) return;
      if (route.busy) {
        if (ms === 0) {
          route.wakeSkipInboxPull = route.wakePending ? Boolean(route.wakeSkipInboxPull && skipInboxPull) : skipInboxPull;
          route.wakePending = true;
        }
        return;
      }
      this.track((async () => {
        route.busy = true;
        try { await this.pollRoute(route, { skipInboxPull }); }
        catch (error) {
          if ([403, 404].includes(error.status)) await this.dropRoute(route).catch(() => {});
          await this.handleFailure(error);
        } finally {
          route.busy = false;
          if (this.current(route)) {
            const wake = route.wakePending === true;
            const nextMs = wake ? 0 : this.config.poll.inboxMs;
            const nextSkip = wake && route.wakeSkipInboxPull === true;
            route.wakePending = false;
            route.wakeSkipInboxPull = false;
            this.scheduleRoute(route, nextMs, { skipInboxPull: nextSkip });
          }
        }
      })());
    }, ms);
    route.pollTimer = timer;
    route.pollDelay = ms;
    route.pollSkipInboxPull = skipInboxPull;
    this.timers.add(timer);
  }

  async pollRoute(route, { skipInboxPull = false } = {}) {
    if (!this.current(route)) return;
    if (this.workspaceReports) await this.applyWorkspace(route);
    const id = route.binding.project.project_id;
    const pendingItem = this.nextQueued(route);
    const pendingInput = Boolean(pendingItem);
    let preparedHelp = pendingInput ? this.prepareToolHelp(route, pendingItem) : null;
    let deferredReport = Boolean(
      this.leaseValid()
      && this.workspaceReady(route)
      && !route.frozen
      && this.nativeReady
      && pendingInput
      && (route.readyReportDeferred === true
        || (route.signature != null && this.modelSessionConfigured(route) && !this.hasPendingModelNotice())),
    );
    if (!deferredReport) {
      try {
        if (!await this.report(route)) { if (!skipInboxPull) await this.pullInbox(route); await this.retireWorkspaceCutoff(route); return; }
      } catch (error) {
        if (error.code !== 'NETWORK' || this.leaseValid()) throw error;
        if (!skipInboxPull) await this.pullInbox(route);
        return;
      }
    }
    if (route.frozen || !this.nativeReady) {
      if (deferredReport) await this.report(route);
      return;
    }
    if (!this.workspaceReady(route)) {
      if (deferredReport) await this.report(route);
      if (!skipInboxPull) await this.pullInbox(route);
      await this.retireWorkspaceCutoff(route);
      route.controlWakePending = true;
      return;
    }
    if (!await this.ensureLivePermissions(route)) {
      if (deferredReport) await this.report(route);
      if (!skipInboxPull) await this.pullInbox(route);
      route.controlWakePending = true;
      return;
    }
    // The first stream snapshot may already have persisted the exact pending
    // message while the native thread was opening. One use, never across reconnects.
    if (route.readyReportDeferred && route.modelFirstInputPending && pendingItem && !this.hubRecoveryPending) {
      const event = this.store.event(pendingItem.eventId);
      const stream = this.startupInbox.get(event);
      if (stream && stream === this.workspaceSubscription?.liveInboxStream) skipInboxPull = true;
      this.startupInbox.delete(event);
    }
    if (!skipInboxPull) {
      try { await this.pullInbox(route); }
      catch (error) {
        if (![403, 404].includes(error.status)) throw error;
        if (this.current(route)) {
          if (error.status === 404 && this.harness.goneLogEvent) this.log.warn(this.harness.goneLogEvent, { projectId: id });
          await this.dropRoute(route);
        }
        return;
      }
    }
    if (!this.current(route)) return;
    await this.retireClosedBranchItems(route);
    if (!this.current(route)) return;
    if (await this.programMaintenanceActive()) {
      // Continue reporting/acknowledging and preserve durable queued events. Only
      // already-admitted background/plan work may finish while new input is held.
      await this.acknowledge(id);
      await this.flushEventFailures(route);
      if (this.hasBackgroundContinuation(route)) await this.idleFollowup(route, { maintenance: true });
      await this.observeProgramInstance();
      await this.report(route);
      return;
    }
    this.syncModelEpoch();
    // On the native default, processItem confirms the first input against
    // durable intent. Don't issue a second identical GET just to mark it applied.
    const confirmAtInput = this.modelSettings.intentRead && this.modelSettings.synced && route.modelFirstInputPending
      && !this.hasPendingModelNotice() && this.nextQueued(route) && !this.modelSettings.managed(this.modelIdentity(route));
    if (!confirmAtInput && this.modelSettings.enabled && (!this.modelSessionConfigured(route) || this.hasPendingModelNotice())
      && this.modelSettings.states.get(route)?.state !== 'failed') await this.syncModelSettings();
    if (!this.current(route)) return;
    if (!await this.ensureModelSettings(route)) {
      const holdReadyReceipt = route.readyReportDeferred === true && pendingInput
        && !(this.modelSettings.enabled && this.modelSettings.failed(route, this.modelIdentity(route)));
      if (deferredReport && !holdReadyReceipt) await this.report(route);
      route.controlWakePending = true;
      return;
    }
    route.controlWakePending = false;
    if (this.harness.preopenSession && !this.workspaceReports && !route.threadId) await this.preopenSession(route);
    if (!this.current(route)) return;
    if (route.retryAt && performance.now() < route.retryAt) {
      await this.acknowledge(id);
      await this.flushEventFailures(route);
      await this.report(route);
      return;
    }
    let prioritizeRecent = this.harness.prioritizeRecentMessages === true;
    for (;;) {
      if (!this.current(route) || route.frozen || !this.nativeReady) return;
      if (!this.workspaceReady(route)) {
        if (deferredReport) await this.report(route);
        return;
      }
      if (await this.programMaintenanceActive()) { await this.observeProgramInstance(); return; }
      const oldest = this.nextQueued(route);
      const item = prioritizeRecent && oldest ? this.nextQueued(route, true) : oldest;
      if (!item) break;
      deferredReport = false;
      if (this.workspaceReports && route.binding.workspace.generation > 0 && item.seq <= route.binding.workspace.history_after_event_seq) {
        await this.store.updateEvent(item.eventId, { state: 'skipped', reason: 'session_restarted' });
        await this.advance(id, item.seq);
        continue;
      }
      if (!this.leaseValid() && !await this.renew()) return;
      // Let a recent message jump the backlog once per drain, then give older items their turn.
      if (item.eventId !== oldest.eventId) prioritizeRecent = false;
      await this.processItem(route, item, null, preparedHelp);
      preparedHelp = null;
      if (this.store.event(item.eventId)?.state === 'queued') {
        if (route.retryAt && performance.now() < route.retryAt) break;
        const following = this.nextQueued(route);
        if (!following || following.eventId === item.eventId) break;
        continue;
      }
      if (route.retryAt && performance.now() < route.retryAt) break;
    }
    if (!this.stopped && this.leaseValid()) {
      await this.acknowledge(id);
      await this.flushEventFailures(route);
    }
    await this.idleFollowup(route);
    if (this.modelSettings.enabled && !this.modelSettings.confirmed(route, route.threadId, this.modelIdentity(route)))
      await this.ensureModelSettings(route);
    await this.report(route);
  }

  /**
   * The route has nothing queued, running or waiting: an unfinished plan whose continuation was
   * held back by queued items, or background work that ended after its turn, gets ONE prompt in
   * the same thread under its source action.
   */
  async retireWorkspaceCutoff(route) {
    const cutoff = route.binding.workspace?.history_after_event_seq ?? 0;
    const projectId = route.binding.project.project_id;
    for (const item of this.store.queueItems({ projectId, states: ['queued'] })) {
      if (this.ownsItem(route, item) && item.seq <= cutoff)
        await this.store.updateEvent(item.eventId, { state: 'skipped', reason: 'before_session_cutoff' });
    }
  }

  async idleFollowup(route, { maintenance = false } = {}) {
    if (!this.current(route) || route.frozen || !this.nativeReady || route.executing || route.waiting.size
      || !this.workspaceReady(route) || this.turnControls.active.get(route)) return;
    const counts = this.queueCounts(route);
    if ((!maintenance && counts.queued) || counts.in_flight || counts.waiting_user) return;
    if (!route.threadId || !this.leaseValid()) return;
    const usable = source => source && !source.stopped && source.threadId === route.threadId
      && source.generation === route.binding.workspace?.generation && this.store.event(source.item.eventId);
    if (route.planResume) {
      const source = route.lastSource;
      if (usable(source) && route.work?.hasUnfinishedPlan) {
        const outputs = await loadActionOutputs(this.hub, source.item.projectId, actionIdOf(source.item.eventId));
        if (!hasInteractionOutput(outputs) && this.current(route) && !route.executing && !route.waiting.size) {
          this.log.info('idle-plan-continuation', { eventId: source.item.eventId });
          await this.processItem(route, source.item, { text: PLAN_CONTINUATION_PROMPT, source,
            onInputSubmitted: () => { if (route.lastSource === source) route.planResume = false; } });
          return;
        }
        if (hasInteractionOutput(outputs) && route.lastSource === source) route.planResume = false;
      } else route.planResume = false;
    }
    // Other helpers still running: one wake-up after the last of them ends covers them all.
    if (!route.pendingWake?.size || route.work?.hasRunningTasks) return;
    const [first] = route.pendingWake.values();
    const ids = [...route.pendingWake].filter(([, origin]) => origin === first).map(([taskId]) => taskId);
    const discard = () => {
      for (const taskId of ids) {
        if (route.pendingWake.get(taskId) !== first) continue;
        route.pendingWake.delete(taskId);
        route.pendingHelperResults?.delete(taskId);
      }
    };
    if (!usable(first) || !route.work) { discard(); return; }
    const tasks = ids.map(taskId => route.work.taskInfo(taskId, { includeCommandResult: true,
      includeHelperResult: route.pendingHelperResults?.has(taskId) })).filter(Boolean);
    if (!tasks.length) { discard(); return; }
    this.log.info('background-task-wake', { eventId: first.item.eventId, tasks: tasks.length });
    await this.processItem(route, first.item, { text: backgroundTaskWakePrompt({ binding: route.binding, eventId: first.item.eventId,
      taskId: first.taskId, entries: this.interactionEntries, harnessKind: this.harness.kind, message: first.message, tasks }), source: first,
      onInputSubmitted: () => {
        discard();
        route.wokenTasks ??= new Set();
        for (const taskId of ids) {
          route.wokenTasks.add(taskId);
          if (route.wokenTasks.size > 500) route.wokenTasks.delete(route.wokenTasks.values().next().value);
        }
      } });
  }

  async pullInbox(route, after = null, current = () => this.current(route), stream = null) {
    const id = route.binding.project.project_id;
    const previous = this.inboxPulls.get(id) ?? Promise.resolve();
    let release;
    const gate = new Promise(resolve => { release = resolve; });
    this.inboxPulls.set(id, gate);
    await previous;
    try {
      const startAfter = after ?? this.store.cursor(id);
      if (!current()) return startAfter;
      return await this.pullInboxNow(route, startAfter, current, stream);
    } finally {
      release();
      if (this.inboxPulls.get(id) === gate) this.inboxPulls.delete(id);
    }
  }

  async pullInboxNow(route, after, current, stream = null) {
    const id = route.binding.project.project_id;
    let received = after;
    // Only a brand-new cursor skips history the Hub already acknowledged. Later, an ACK the
    // receiver did not send (the model can call inbox_ack) must not hide unhandled events.
    const firstSync = this.store.cursor(id) === 0;
    const openingStream = this.nativeReady && !route.threadId ? this.workspaceSubscription?.liveInboxStream : null;
    let batch = [];
    const flushBatch = async () => {
      if (!batch.length) return;
      const records = batch;
      batch = [];
      const added = await this.store.ingestBatch(records);
      for (const eventId of added) {
        const event = this.store.event(eventId);
        if (event?.type !== 'message.created' || this.hubRecoveryPending) continue;
        if (stream && stream === this.workspaceSubscription?.stableInboxStream) this.liveDeliveries.set(event, stream);
        if (openingStream && openingStream === this.workspaceSubscription?.liveInboxStream)
          this.startupInbox.set(event, openingStream);
      }
    };
    for (let pages = 0; pages < 100; pages++) {
      const page = await this.hub.get(`/api/v1/projects/${id}/inbox`, { after });
      if (!current()) return received;
      const items = page.items ?? [];
      for (const item of items) {
        if (!UUID.test(item.event_id) || !Number.isSafeInteger(item.event_seq) || item.event_seq <= after) continue;
        const key = OBJECT_KEYS[item.event_type];
        if (!key) continue;
        let body;
        try { body = typeof item.payload === 'string' ? JSON.parse(item.payload) : item.payload; } catch { body = null; }
        // Persist object IDs only. Source text is read by ID just before delivery.
        const payload = UUID.test(body?.[key]) ? { [key]: body[key] } : {};
        if (this.branchSessionsOn() && UUID.test(item.branch_id)) payload.branch_id = item.branch_id;
        if (this.branchSessionsOn() && key === 'interaction_id' && payload.interaction_id) {
          // Network lookup is a barrier: commit already qualified events first.
          await flushBatch();
          const owner = this.interactionRoutes.get(payload.interaction_id);
          if (owner) payload.session_key = owner;
          else {
            const view = await loadInteraction(this.hub, id, payload.interaction_id);
            if (UUID.test(view.branch_id)) payload.branch_id = view.branch_id;
            else if (UUID.test(view.receiver_context?.branch_id)) payload.branch_id = view.receiver_context.branch_id;
            else if (UUID.test(view.message_id)) {
              const message = await loadMessage(this.hub, id, view.message_id);
              if (UUID.test(message?.branch_id)) payload.branch_id = message.branch_id;
            }
          }
        }
        if (item.event_type === 'message.created' && body?.ambient_recipients !== undefined) {
          payload.ambient_recipients = ambientRecipientsOf(body.ambient_recipients);
        }
        // Delivery provenance is not a steering switch: the peer-handoff review needs it
        // even on a Hub that does not enable turn steering.
        if (item.event_type === 'message.created' && body?.steer_active_turn === true) payload.steer_active_turn = true;
        // A retried failure is a new directed event carrying the original payload plus the
        // correlation ids; keep them so the retry item can supersede its failed predecessor.
        if (UUID.test(body?.retry_of_event_id)) {
          payload.retry_of_event_id = body.retry_of_event_id;
          if (UUID.test(body?.failure_id)) payload.failure_id = body.failure_id;
          if (UUID.test(body?.branch_id)) payload.branch_id = body.branch_id;
        }
        const record = { eventId: item.event_id, projectId: id, seq: item.event_seq,
          type: item.event_type, payload, entityId: UUID.test(item.entity_id) ? item.entity_id : null };
        if (!current()) { await flushBatch(); return received; }
        const special = (firstSync && Boolean(item.acknowledged_at)) || !payload[key];
        if (special) await flushBatch();
        if (!current()) return received;
        if (special) {
          const fresh = await this.store.ingest(record);
          if (fresh && firstSync && item.acknowledged_at) await this.store.updateEvent(item.event_id, { state: 'skipped', reason: 'already_acknowledged' });
          else if (fresh && !payload[key]) await this.store.updateEvent(item.event_id, { state: 'failed', reason: 'INVALID_EVENT' });
        } else {
          batch.push(record);
          if (batch.length >= INBOX_INGEST_BATCH) await flushBatch();
        }
      }
      await flushBatch();
      if (!current()) return received;
      const last = items.at(-1)?.event_seq;
      // Store.advanceCursor protects earlier unfinished events, but requires us to
      // exclude the current event too when it is still pending.
      if (Number.isSafeInteger(last)) {
        received = Math.max(received, last);
        await this.advance(id, last);
      }
      if (!page.next_cursor && !page.has_more) break;
      const next = Number(page.next_cursor);
      if (!Number.isSafeInteger(next) || next <= after) throw fault('INBOX_CURSOR_INVALID');
      after = next;
    }
    return received;
  }

  startSteering(route, source, threadId, execution, operationRef, replies, onUserSteer = null) {
    if (this.interactionEntries?.turn_steering !== true || this.runtime.steeringUnsupported || typeof this.runtime.steer !== 'function'
      || typeof this.runtime.steerTarget !== 'function') return null;
    const workspace = route.binding.workspace;
    const state = { threadId, source, after: this.store.cursor(source.projectId), rejected: new Set(), operationRef,
      gate: null, releaseGate: null, replies, execution, onUserSteer,
      workspace: workspace && { generation: workspace.generation, branchId: workspace.branch_id, requestId: workspace.request_id } };
    replies.beginTurn();
    route.steering = state;
    const current = () => this.interactionEntries?.turn_steering === true && this.current(route)
      && route.steering === state && route.threadId === threadId && this.turnControls.current(route, execution)
      && !execution.stopRequested && !route.frozen && this.workspaceReady(route)
      && route.binding.workspace?.generation === state.workspace?.generation
      && route.binding.workspace?.branch_id === state.workspace?.branchId
      && route.binding.workspace?.request_id === state.workspace?.requestId;
    let draining = false, rerun = false, rerunSkipPull = false;
    const drain = async (skipPull = false) => {
      if (!current()) return;
      if (draining) {
        rerun = true;
        rerunSkipPull = rerunSkipPull && skipPull;
        return;
      }
      draining = true;
      try {
        do {
          rerun = false;
          const noPull = skipPull;
          skipPull = false;
          rerunSkipPull = true;
          if (!current()) break;
          if (execution.nativeStarted && !route.waiting.size && !this.runtime.steeringUnsupported) {
            if (!noPull) state.after = Math.max(state.after, await this.pullSteeringInbox(route, state, current));
            if (current()) await this.trySteer(route, state, current);
          }
          skipPull = rerunSkipPull;
        } while (rerun && current() && !this.runtime.steeringUnsupported);
      } catch (error) { await this.handleFailure(error); }
      finally { draining = false; }
    };
    state.nudge = () => { if (current()) void this.track(drain(true)); };
    const tick = async () => {
      if (!current()) return;
      await drain(false);
      if (current() && !this.runtime.steeringUnsupported) this.later(tick, Math.min(this.config.poll.inboxMs, STEER_INBOX_INTERVAL));
    };
    this.later(tick, 0);
    return state;
  }

  pullSteeringInbox(route, state, current) {
    const id = state.source.projectId;
    const previous = this.steeringReads.get(id);
    const now = performance.now();
    const interval = Math.min(this.config.poll.inboxMs, STEER_INBOX_INTERVAL);
    if (previous && (previous.pending || now - previous.at < interval)) return previous.promise;
    // All of a project's active branches share the Inbox and its durable queue.
    const read = { at: now, pending: true, after: Math.max(state.after, previous?.after ?? 0, this.store.cursor(id)) };
    read.promise = this.pullInbox(route, read.after, current)
      .then(after => { read.after = after; return after; })
      .finally(() => { read.pending = false; });
    this.steeringReads.set(id, read);
    return read.promise;
  }

  async trySteer(route, state, current) {
    // Only a native inbox with independent receipts can admit another input
    // before the preceding receipt arrives. Keep grant changes serialized.
    const overlap = this.harness.concurrentSteering === true && state.gate && !state.pendingWebGrant;
    if (state.deliveries?.size && !overlap) return;
    const { threadId, source } = state;
    const turnId = this.runtime.steerTarget(threadId);
    const canSubmit = () => current() && this.leaseValid() && !route.waiting.size && (!state.gate || overlap)
      && this.runtime.steerTarget(threadId) === turnId;
    if (!turnId || !canSubmit()) return;
    const projectId = route.binding.project.project_id;
    const item = this.store.queueItems({ projectId, states: ['queued'] })
      .filter(item => item.seq > source.seq && item.type === 'message.created'
        && item.payload?.steer_active_turn === true && !state.rejected.has(item.eventId)
        && item.seq > (route.binding.workspace?.history_after_event_seq ?? 0) && this.ownsItem(route, item))
      .sort((left, right) => left.seq - right.seq)[0];
    if (!item) {
      if (!state.deliveries?.size && state.replies.due())
        this.trackSteer(state, this.remindSteeredInput(route, state, turnId, canSubmit));
      return;
    }
    if (messageDelivery({ binding: route.binding, project: route.binding.project, recipients: item.payload.ambient_recipients }) !== 'directed') {
      state.rejected.add(item.eventId);
      return;
    }
    const message = await loadMessage(this.hub, item.projectId, item.payload.message_id);
    if (!canSubmit()) return;
    const hasAttachments = Array.isArray(message?.attachments) && message.attachments.length > 0;
    const bodyText = typeof message?.body === 'string' ? message.body : '';
    if (message?.message_id !== item.payload.message_id || message.kind !== 'text' ||
      message.author_agent_id === route.binding.agentId || (!hasAttachments && !bodyText.trim()) || message.context_branch_ids?.length ||
      state.workspace?.branchId && message.branch_id !== state.workspace.branchId) {
      state.rejected.add(item.eventId);
      return;
    }
    const webSkill = await this.prepareWebSkill(route, message, { steer: true, writeGrant: false, mutateGrant: false,
      eventId: item.eventId, replyActionId: actionIdOf(source.eventId) });
    if (webSkill.grant && state.deliveries?.size) return;
    if (webSkill.blocked) {
      // Unsafe to bind this steer; keep the source message for the normal queue and
      // do not retry the same steer on every inbox tick.
      state.rejected.add(item.eventId);
      await this.store.updateEvent(item.eventId, { state: 'queued', attempts: item.attempts, reason: null });
      return;
    }
    if (webSkill.intent?.actions?.includes('web.publish')) {
      // A busy explicit publish must run in its own native turn. The active turn's
      // turn-stop binds to its source action, so a publish keyed to this steer event
      // would escape that fence. Keep the message queued; the next turn binds its own
      // delivered event id and keeps the fixed :50 retry key.
      state.rejected.add(item.eventId);
      await this.store.updateEvent(item.eventId, { state: 'queued', attempts: item.attempts, reason: null });
      return;
    }
    const body = [
      this.harness.prioritizeRecentMessages === true
        ? 'HarnessHub 转来一条新的定向消息。先处理这条消息；若它更新了同一事项，以最新的已知进度和要求为准。'
        : 'HarnessHub 转来一条新的定向消息。根据这条消息调整当前回合的工作。',
      ...(isPeerHandoff(route.binding.project, message) ? [peerHandoffRule(message)] : []),
      `源消息：${message.message_id}${message.created_at ? `（${message.created_at}）` : ''}`,
      '正文：', bodyText,
      ...(hasAttachments ? attachmentLines(message, this.interactionEntries, this.protocolSupport) : []), '',
      `继续使用当前 Hub 动作 ${actionIdOf(source.eventId)}，后续写入沿用该动作下一个未用的幂等序号。`,
      message.parent_message_id
        ? `回复这条消息时带 parent_message_id=${message.message_id}，留在原话题里。`
        : '如果需要公开回复，发一条新的主楼消息。',
      ['deepseek', 'antigravity'].includes(this.harness.kind)
        ? `若需回应，下一次工具调用先用 messages_send 公开答复（优先于 ${this.harness.kind === 'antigravity' ? 'task.md' : 'todo_write'} 或原任务后续工具）；能直接答就答，否则说明已知进展、调整或阻塞后继续，不等整项任务结束。无需回应则静默，不发占位确认。`
        : '若需回应，下一次工具调用先用 messages_send 公开答复，再继续原任务。能直接答就答，否则说明已知进展或阻塞。',
      ...(webSkill.promptBlock ? [webSkill.promptBlock] : []),
    ].join('\n');
    const acceptsImages = this.runtime.acceptsSteeringImages === true;
    const signal = hasAttachments && acceptsImages ? AbortSignal.timeout(STEER_IMAGE_TIMEOUT_MS) : undefined;
    let input;
    try {
      input = await this.withMessageImages(item.projectId, message, body, { acceptsImages, signal });
    } catch (error) {
      if (!signal?.aborted || error?.code !== 'REQUEST_CANCELLED') throw error;
      input = { prompt: `${body}\n附件图片自动下载超时。如需内容，请按附件清单中的读取方式获取。`, images: [] };
    }
    if (!canSubmit()) return;
    this.trackSteer(state, this.deliverSteer(route, state, item, turnId, input, canSubmit, current, webSkill, message));
  }

  trackSteer(state, delivery) {
    state.deliveries ??= new Set();
    state.deliveries.add(delivery);
    state.delivery = Promise.allSettled([...state.deliveries]);
    this.track(delivery.finally(() => state.deliveries.delete(delivery))
      .then(outcome => { if (outcome !== 'retry_later') state.nudge?.(); }).catch(error => this.handleFailure(error)));
  }

  async pendingSteerReplies(source, replies, outputs = null) {
    const signal = AbortSignal.timeout(2000);
    try {
      outputs ??= await loadActionOutputs(this.hub, source.projectId, actionIdOf(source.eventId), { signal });
      return await replies.unanswered(outputs, id => loadMessage(this.hub, source.projectId, id, { signal }));
    } catch (error) {
      // An optional check must not fail the real turn or assume silence on a read error.
      this.log.warn('turn-steer-reply-check-failed', { eventId: source.eventId, code: safeCode(error) });
      return null;
    }
  }

  async remindSteeredInput(route, state, turnId, canSubmit) {
    const { replies, source, threadId, execution } = state;
    const ready = () => canSubmit() && !execution.permissionDenied && !execution.nativeEnded
      && !this.queueCounts(route).queued && replies.due();
    if (!ready() || await this.programMaintenanceActive()) return 'retry_later';
    const pending = await this.pendingSteerReplies(source, replies);
    if (!ready()) return 'retry_later';
    replies.liveAttempted = true;
    if (!pending) return;
    replies.pending = pending;
    const fresh = pending.filter(entry => !entry.reminded);
    if (!fresh.length) return;
    // This is a hint on the existing action, not another Inbox delivery. Never
    // publish a receipt or change the operation grant. Native dedup needs a
    // distinct request id, even for a hint about a single message.
    const text = replies.reminder(fresh, actionIdOf(source.eventId), route.binding);
    for (const entry of fresh) entry.reminded = true;
    try {
      const accepted = await this.runtime.steer(threadId, turnId, text, {
        eventId: randomUUID(), sourceDigest: createHash('sha256').update(text).digest('hex'),
      });
      this.log.info('turn-steer-reminder', { eventId: source.eventId, count: fresh.length, accepted: !!accepted });
    } catch (error) {
      this.log.warn('turn-steer-reminder-failed', { eventId: source.eventId, code: safeCode(error) });
    }
  }

  async deliverSteer(route, state, item, turnId, { prompt, images }, canSubmit, current, webSkill, message) {
    await this.store.updateEvent(item.eventId, { state: 'in_flight', attempts: item.attempts + 1 });
    const defer = async () => {
      state.rejected.add(item.eventId);
      await this.store.updateEvent(item.eventId, { state: 'queued', attempts: item.attempts, reason: null });
    };
    if (!canSubmit() || await this.programMaintenanceActive()) return defer();
    // A different source cannot inherit this turn's operation-scoped grant.
    // Detaching and closing disable local use synchronously, before the RPC.
    const previous = state.operationRef?.value ?? route.operation ?? null;
    if (state.operationRef) state.operationRef.value = null;
    if (route.operation === previous || !previous) route.operation = null;
    if (previous && this.operationApprovals) route.steerCancelledOperation = true;
    // Native acceptance can emit a permission request before the steer RPC replies.
    // The gate keeps that first card waiting for the fresh scope below.
    state.releaseGate?.('superseded');
    const completion = Promise.withResolvers();
    state.scopeOutcome = 'pending';
    state.pendingWebGrant = Boolean(webSkill.grant);
    state.gate = completion.promise;
    const releaseGate = state.releaseGate = (outcome = 'cancelled') => {
      if (state.gate !== completion.promise) return;
      state.gate = null;
      state.releaseGate = null;
      state.scopeOutcome = outcome;
      completion.resolve(outcome);
    };
    const finishing = previous?.approval.close('cancelled');
    let accepted;
    const personaInput = this.preparePersonaInput(route, prompt, { threadId: state.threadId, reference: false, considerPending: true });
    const userSteer = isUserMessage(message);
    const planBeforeSteer = userSteer ? route.work?.planObservations : undefined;
    try { accepted = await this.runtime.steer(state.threadId, turnId, personaInput.text,
      { eventId: item.eventId, sourceDigest: createHash('sha256').update(personaInput.text).digest('hex'), ...(images.length ? { images } : {}) }); }
    catch (error) {
      releaseGate('unconfirmed');
      await finishing?.catch(error => this.handleFailure(error));
      if (error?.code === 'STEER_NOT_READY') {
        // Native admission is still pending and it explicitly refused the text. The next
        // inbox tick can retry within the same turn, with the same event identity.
        await this.store.updateEvent(item.eventId, { state: 'queued', attempts: item.attempts, reason: null });
        return 'retry_later';
      }
      state.rejected.add(item.eventId);
      // A transport failure after ACP submission can hide an accepted input. Preserve the
      // uncertain delivery for inspection without creating a second native turn for it.
      const ambiguous = error?.code === 'STEER_UNCONFIRMED';
      if (ambiguous) {
        state.submitted = true;
        state.replies.pending = [];
        if (userSteer) state.onUserSteer?.(planBeforeSteer);
      }
      await this.store.updateEvent(item.eventId, { state: ambiguous ? 'unknown' : 'queued',
        attempts: item.attempts + 1, reason: 'steering_unconfirmed' });
      this.log.warn('turn-steer-unconfirmed', { eventId: item.eventId, code: safeCode(error) });
      return;
    }
    if (!accepted) {
      releaseGate('rejected');
      await finishing?.catch(error => this.handleFailure(error));
      return defer();
    }
    // Native acceptance is the switch point. Until here the previous turn's grant
    // remains untouched; a rejected/unconfirmed steer never replaces or clears it.
    const bindingValid = this.current(route) && route.threadId === state.threadId
      && route.binding.workspace?.generation === state.workspace?.generation
      && route.binding.workspace?.branch_id === state.workspace?.branchId
      && route.binding.workspace?.request_id === state.workspace?.requestId;
    if (bindingValid) {
      state.replies.accepted(message, item.seq);
      if (userSteer) state.onUserSteer?.(planBeforeSteer);
      if (this.usageSync.memberTurnSnapshots && activitySourceFor(route, state.threadId, turnId) === state.source.eventId) {
        const received = route.nativeSources.get(turnId).receivedEventIds;
        if (received.size < 16 && UUID.test(item.eventId)) received.add(item.eventId);
      }
    }
    await this.settleSteerWebSkill(webSkill, { accepted: true, valid: bindingValid })
      .catch(error => this.log.warn('web-skill-steer-grant-failed', { eventId: item.eventId, code: safeCode(error) }));
    this.recordPersonaSeen(route, personaInput.receipt);
    // The supplement is admitted into this turn. It gets a fresh operation_id with
    // the same delivered source action; the closed grant is never restored. Build it
    // before awaiting the old remote Finish so a permission emitted on acceptance
    // already sees the new scope.
    const next = state.gate === completion.promise && current() && this.leaseValid()
      ? this.newOperation(route, state.source, state.threadId) : null;
    if (next && state.operationRef) {
      // A steer may replace the native turn; adopt its first replacement once.
      next.turn = { id: turnId, rebind: true };
      route.operation = next;
      state.operationRef.value = next;
      route.steerCancelledOperation = false;
    }
    releaseGate('accepted');
    await finishing?.catch(error => this.handleFailure(error));
    state.submitted = true;
    await this.store.updateEvent(item.eventId, { state: 'completed', reason: 'native_steered' });
    this.log.info('turn-steered', { eventId: item.eventId });
    if (this.current(route) && route.threadId === state.threadId &&
      route.binding.workspace?.generation === state.workspace?.generation &&
      route.binding.workspace?.branch_id === state.workspace?.branchId &&
      route.binding.workspace?.request_id === state.workspace?.requestId
      && item.seq > (route.steeredInput?.seq ?? -1)) {
      route.steeredInput = { seq: item.seq, receipt: {
        event_id: item.eventId, message_id: item.payload.message_id, received_at: new Date().toISOString(),
      } };
      this.track(this.report(route, { force: true }).catch(error => this.handleFailure(error)));
    }
  }

  steeringReceipt(route) {
    const input = route.steeredInput;
    return this.interactionEntries?.turn_steering === true && !route.suspended && input &&
      input.seq > (route.binding.workspace?.history_after_event_seq ?? 0) ? input.receipt : null;
  }

  /**
   * inbox.ack up to the local cursor, which only ever sits below events that are all
   * terminal (contract acp §9). The Hub's acknowledged_at is what keeps a fresh state
   * directory from replaying history; local state stays the authority for what was
   * handled. Best effort: a failure is retried on the next tick.
   */
  async acknowledge(id) {
    const cursor = this.store.cursor(id);
    if (cursor <= (this.acked.get(id) ?? 0) || !this.leaseValid()) return;
    try {
      await this.hub.command(id, 'inbox.ack', { through_event_cursor: cursor }, `ack:${id}:${cursor}`);
      this.acked.set(id, cursor);
    } catch (error) {
      if (error?.status === 401) throw error;
      this.log.warn('inbox-ack-failed', { code: safeCode(error), status: error?.status ?? 0 });
    }
  }

  /**
   * A stale participation context is retried with exponential backoff (the item leaves the
   * queue's due set, so later events use the same route), then failed once and released.
   */
  async deferStale(route, item, error) {
    const known = this.store.event(item.eventId);
    if (!known) return;
    const staleAttempts = (known.staleAttempts ?? 0) + 1;
    const staleSince = known.staleSince ?? new Date().toISOString();
    // The receipt must describe the generation the event was delivered under, even if the route
    // recovers/rebinds during the backoff: freeze it on the first STALE.
    const staleGeneration = known.staleGeneration ?? route.binding.workspace?.generation ?? 0;
    const elapsed = Date.now() - Date.parse(staleSince);
    if (staleAttempts >= STALE_RETRY_MAX_ATTEMPTS || elapsed >= STALE_RETRY_WINDOW_MS) {
      await this.failStaleEvent(route, item, { staleAttempts, staleSince, staleGeneration });
      return;
    }
    // A transient stale report during native recovery usually clears on the next tick; only a
    // persistent one gets the exponential wait (1s → 60s) that keeps the route responsive.
    const waitMs = staleAttempts <= 3 ? 0
      : Math.min(STALE_RETRY_MAX_MS, STALE_RETRY_BASE_MS * 2 ** (staleAttempts - 4));
    // Waiting is not "responding": report the reason explicitly while the item backs off.
    route.error = 'participation_stale';
    await this.store.updateEvent(item.eventId, { state: 'queued', attempts: known.attempts,
      reason: 'participation_stale', nextAttemptAt: new Date(Date.now() + waitMs).toISOString(),
      staleAttempts, staleSince, staleGeneration });
    if (staleAttempts === 1 || staleAttempts % 10 === 0)
      this.log.warn('event-stale-retry', { eventId: item.eventId, attempts: staleAttempts, delayMs: waitMs, code: safeCode(error) });
    // A zero-delay retry must not wait for the next inboxMs tick. The route is
    // normally busy inside pollRoute; scheduleRoute() records a wakePending flag
    // that re-arms the same route immediately once the current poll finishes.
    if (waitMs === 0) this.scheduleRoute(route, 0, { skipInboxPull: true });
  }

  /** Give up once: persist a count-only failure receipt and let the cursor move past the event. */
  async failStaleEvent(route, item, { staleAttempts, staleSince, staleGeneration }) {
    const generation = staleGeneration ?? this.store.event(item.eventId)?.staleGeneration ?? route.binding.workspace?.generation ?? 0;
    const branchId = item.branchId ?? item.payload?.branch_id;
    const failure = { event_id: item.eventId, generation, ...(UUID.test(branchId ?? '') ? { branch_id: branchId } : {}),
      error_code: 'participation_stale', attempts: staleAttempts, failed_at: new Date().toISOString(),
      stale_since: staleSince, report_state: this.eventRetries ? 'pending' : 'unsupported' };
    const stored = this.eventRetries ? await this.reportEventFailure(route, failure) : failure;
    await this.store.updateEvent(item.eventId, { state: 'failed', reason: 'participation_stale', nextAttemptAt: null, failure: stored });
    route.error = null;
    this.log.warn('event-failed-terminal', { eventId: item.eventId, code: 'PARTICIPATION_STALE',
      attempts: staleAttempts, failureId: stored.failure_id ?? null, reportState: stored.report_state });
    await this.advance(item.projectId, item.seq);
  }

  async reportEventFailure(route, failure) {
    try {
      const response = await this.hub.reportEventFailure(route.binding.project.project_id, {
        membership_id: route.binding.membershipId, receiver_instance_id: this.instanceId,
        event_id: failure.event_id, generation: failure.generation,
        ...(failure.branch_id ? { branch_id: failure.branch_id } : {}),
        error_code: failure.error_code, attempts: failure.attempts, failed_at: failure.failed_at });
      return { ...failure, report_state: 'reported', failure_id: response?.failure_id ?? null, reported_at: new Date().toISOString() };
    } catch (error) {
      if ([403, 404].includes(error?.status)) return { ...failure, report_state: 'unsupported' };
      this.log.warn('event-failure-report-failed', { eventId: failure.event_id, code: safeCode(error), status: error?.status ?? 0 });
      return { ...failure, report_state: 'pending' };
    }
  }

  /** A failed event stays in the local record; its receipt is retried on later ticks. */
  async flushEventFailures(route) {
    if (!this.eventRetries) return;
    const projectId = route.binding.project.project_id;
    for (const item of this.store.pendingFailures(projectId)) {
      const failure = await this.reportEventFailure(route, item.failure);
      await this.store.updateEvent(item.eventId, { failure });
    }
  }

  /** A retry delivery supersedes its failed local predecessor (or records why it is missing). */
  async acceptRetryEvent(item) {
    const retryOf = item.payload?.retry_of_event_id;
    if (!UUID.test(retryOf ?? '')) return;
    const failureId = UUID.test(item.payload?.failure_id ?? '') ? item.payload.failure_id : null;
    if (this.store.event(retryOf)) {
      this.log.info('retry-event', { eventId: item.eventId, retryOfEventId: retryOf, failureId });
      if (this.store.event(retryOf).state !== 'superseded')
        await this.store.updateEvent(retryOf, { state: 'superseded', reason: 'retry_requested' });
    } else {
      this.log.warn('retry-source-missing', { eventId: item.eventId, retryOfEventId: retryOf, failureId });
    }
  }

  /**
   * Inbox items held for a branch session no route owns (branch-sessions.md §10 item 3: held, never
   * dropped). A closed session (idle, Hub restart: BS-6 / BS-7) reopens only with a cutoff past every
   * item held now (BS-4), so those items would be skipped then anyway; until then they pin the cursor
   * and the ACK. Skip them now, locally and without a receipt, once the Hub confirms the branch has
   * no open session. A session that is open but not yet in the snapshot keeps its items.
   */
  async retireClosedBranchItems(route) {
    // Any current route of the project may ask (all share one membership): the base route may itself
    // be suspended (its own session closed) while an extra branch keeps working (seen live 2026-11-08).
    if (!this.branchSessionsOn() || this.stopped || !this.current(route)) return;
    const projectId = route.binding.project.project_id;
    const routes = [...this.routes.values()].filter(route => this.current(route));
    const held = new Map();
    for (const item of this.store.queueItems({ projectId, states: ['queued'] })) {
      if (item.payload?.session_key) continue;
      const branch = item.branchId ?? item.payload?.branch_id;
      if (!UUID.test(branch ?? '') || routes.some(route => this.ownsItem(route, item))) continue;
      if (!held.has(branch)) held.set(branch, []);
      held.get(branch).push(item);
    }
    this.branchChecks ??= new Map();
    for (const [branch, items] of held) {
      const key = `${projectId}:${branch}`;
      const checked = this.branchChecks.get(key);
      if (checked !== undefined && performance.now() - checked < BRANCH_CHECK_INTERVAL) continue;
      this.branchChecks.set(key, performance.now());
      if (this.branchChecks.size > 500) this.branchChecks.delete(this.branchChecks.keys().next().value);
      try {
        await this.hub.get(`/api/v1/projects/${projectId}/participation/context`, { membership_id: route.binding.membershipId, branch_id: branch });
        continue;
      } catch (error) {
        if (error?.status === 401) throw error;
        // 409 PARTICIPATION_STALE: "There is no open session in this branch"; 404: the branch is gone.
        if (!(error?.status === 409 && error.code === 'PARTICIPATION_STALE') && error?.status !== 404) continue;
      }
      if (!this.current(route)) return;
      let retired = 0;
      for (const item of items.sort((a, b) => a.seq - b.seq)) {
        if (this.store.event(item.eventId)?.state !== 'queued' || routes.some(route => this.current(route) && this.ownsItem(route, item))) continue;
        await this.store.updateEvent(item.eventId, { state: 'skipped', reason: 'branch_closed' });
        await this.advance(projectId, item.seq);
        retired += 1;
      }
      if (retired) this.log.info('branch-items-retired', { items: retired });
    }
  }

  async advance(id, seq) {
    const pending = this.store.queueItems({ projectId: id, states: ['queued', 'in_flight', 'waiting_user'] });
    const water = pending.length ? Math.min(seq, ...pending.map(item => item.seq - 1)) : seq;
    await this.store.advanceCursor(id, water);
  }

  /** Open an old-Hub route's session before its first event (DSH starts ready, not on demand). */
  async preopenSession(route) {
    if (!this.current(route) || route.threadId || !this.nativeReady) return;
    if (await this.programMaintenanceActive()) return;
    const stored = this.store.binding(this.routeKey(route));
    const savedThreadId = stored && !stored.sessionApproval && this.sameBinding(stored, route.binding)
      && (this.permissionModesEnabled() || stored.workspacePermissionMode !== 'full_access') ? stored.sessionId : null;
    // The stored record controls the surface across restarts; a pre-upgrade record
    // without it remains the 21-tool session.
    this.setSessionMode(route, Boolean(savedThreadId), stored);
    let threadId;
    route.programOpening = true;
    try {
      await this.observeProgramInstance();
      if (await this.programMaintenanceActive()) return;
      threadId = await this.runtime.open({ savedThreadId, ...this.nativeRouteOptions(route), ...this.openSettings(route) });
    } catch (error) {
      this.log.warn('session-open-failed', { projectId: route.binding.project.project_id, code: safeCode(error) });
      return;
    } finally { route.programOpening = false; await this.observeProgramInstance(); }
    if (!this.current(route)) { await this.runtime.close(threadId); return; }
    const resumed = Boolean(savedThreadId && threadId === savedThreadId) && (this.runtime.wasResumed?.(threadId) ?? true);
    route.threadId = threadId;
    route.threadResumed = resumed ? threadId : null;
    route.modelFirstInputPending = true;
    if (!resumed && !this.modelSettings.managed(this.modelIdentity(route)))
      this.observeNativeModelDefault(this.runtime.getMetadata?.(threadId));
    route.insights = this.harness.createInsights({ freshSession: !resumed, source: this.harness.insightsSource });
    route.insights.setMetadata(this.runtime.getMetadata?.(threadId));
    await this.ensureCostSession(route, !resumed);
    await this.store.setBinding(this.routeKey(route), { ...this.store.binding(this.routeKey(route)),
      membershipId: route.binding.membershipId, agentId: route.binding.agentId,
      connectorId: route.binding.connectorId, contextVersion: route.binding.contextVersion, sessionId: threadId,
      explicitWebCli: route.sessionExplicitWebCli === true });
    await this.rememberBranchThread(route, threadId, threadId !== savedThreadId
          ? { noHistory: this.harness.newThreadsHaveHistory !== true } : {});
  }

  personaOfContext(context) {
    return { role: context?.role && typeof context.role === 'object' ? context.role : null,
      preferences: typeof context?.agent_preferences === 'string' ? context.agent_preferences : null,
      agentVersion: context?.agent_version ?? null, showThoughts: context?.show_thoughts === true };
  }

  invalidatePromptContext(route, threadId = route.threadId) {
    let seen = threadId ? this.personaSeen.get(threadId) : null;
    const pending = threadId && route.personaInFlight?.threadId === threadId ? route.personaInFlight : null;
    if (pending && (!seen || pending.sequence > seen.sequence)) {
      seen = { ...pending.snapshot, sequence: pending.sequence };
    }
    // Keep only the latest hashes, so clearing a supplement after compaction can still
    // explicitly supersede it and an already-started session never re-injects a role.
    if (seen) this.personaSeen.set(threadId, { ...seen, invalidated: true });
    route.personaEpoch = (route.personaEpoch ?? 0) + 1;
    route.personaInFlight = null;
    // The memory index already deduplicates by thread/signature. An observed
    // compaction or lost session is a reason to send it once again as well.
    route.memoryContextThread = null;
    route.memoryContextSignature = null;
    const extSession = this.onDemandExtensions?.sessions?.get(threadId);
    if (extSession) extSession.directorySignature = null;
  }

  async prepareUnifiedExtensionsForTurn(route, threadId, sourceMessage, { isFollowup = false } = {}) {
    if (!this.extensions.unifiedEnabled || !threadId) return { promptPrefix: null, threadId };
    // A builtin chip is consumed by the explicit web-artifact path, never by the
    // external MCP/Skill resolver (which only understands 'mcp'/'skill').
    const mentions = !isFollowup && Array.isArray(sourceMessage?.extension_mentions)
      ? sourceMessage.extension_mentions.filter(mention => mention?.kind !== 'builtin') : [];
    const nativeSupported = this.nativeReady && this.runtime.extensionsSupported?.() === true;
    const supportsContentLoadedSkill = this.harness.kind === 'antigravity';
    let currentThreadId = threadId;

    const prep = await this.onDemandExtensions.prepareForMessage({
      threadId: currentThreadId,
      mentions,
      hub: this.hub,
      instanceId: this.instanceId,
      hubInstanceId: this.store.hubInstanceId,
      connectorId: this.extensions.connectorId ?? route.binding.connectorId,
      nativeSupported,
      supportsContentLoadedSkill,
      canReconfigureSafely: () => {
        if (this.hasBackgroundContinuation(route)) {
          return { ok: false, code: 'busy_background_tasks', reason: '当前会话有后台任务仍在运行，暂不重建原生会话，未强杀后台任务' };
        }
        return { ok: true };
      },
      applyNativeSelection: async ({ definitions, intent }) => {
        this.runtime.updateExtensions?.(definitions);
        const resolved = route.workspaceResolved;
        const cwd = resolved?.nativePath ?? this.native.workspace;
        const permissionMode = route.binding.workspace?.permission_mode ?? this.runtime.getPermissionMode?.(currentThreadId) ?? undefined;
        const previousThreadId = currentThreadId;
        // Extension remounts run after the model gate. Preserve the applied Codex selection
        // so the replacement gets its per-model limits, even if a newer selection is queued.
        const modelState = this.harness.kind === 'codex' ? this.modelSettings.states.get(route) : null;
        const keepModel = modelState?.state === 'applied' && modelState.sessionId === previousThreadId && modelState.target.model_id != null;
        const modelOptions = keepModel ? { settings: this.nativeModelSettings(modelState.target) } : this.openSettings(route);
        const confirmedNoHistory = this.runtime.hasThreadHistory?.(previousThreadId) === false
          || (this.branchesOn?.() && route.branch && this.store.binding?.(this.routeKey(route))?.branchSessions?.[route.branch.branchId]?.noHistory === true);
        let closedPrevious = false;
        const verifyAppliedReceipt = reopened => {
          const applied = this.runtime.getExtensionsReceipt?.(reopened);
          const expectedIds = [...intent.extension_ids].sort();
          const actualIds = Array.isArray(applied?.extension_ids) ? [...applied.extension_ids].sort() : null;
          return Boolean(applied && applied.state === 'applied' && applied.catalog_version === intent.catalog_version
            && actualIds && JSON.stringify(actualIds) === JSON.stringify(expectedIds));
        };
        try {
          if (confirmedNoHistory) {
            // Empty-history threads (e.g. Codex 0.172 before any input is submitted) have no durable rollout
            // so thread/resume returns -32600. Replace ONLY when explicitly confirmed noHistory, updating route & store.
            const replacement = await this.runtime.open({
              savedThreadId: null,
              cwd,
              ...(permissionMode ? { permissionMode } : {}),
              extensions: intent,
              allowDynamicExtensions: true,
              ...modelOptions,
              ...this.nativeRouteOptions(route),
            });
            if (!verifyAppliedReceipt(replacement)) {
              await this.runtime.close(replacement).catch(() => {});
              throw Object.assign(fault('EXTENSIONS_UNCONFIRMED'), { nativeInputNotSubmitted: true });
            }
            await this.runtime.close(previousThreadId).catch(() => {});
            closedPrevious = true;
            currentThreadId = replacement;
            route.threadId = replacement;
            if (keepModel && this.modelSettings.states.get(route) === modelState)
              this.modelSettings.states.set(route, { ...modelState, sessionId: replacement });
            route.settingsThreadId = replacement;
            route.threadResumed = null;
            const prev = this.store.binding?.(this.routeKey(route));
            if (prev) await this.store.setBinding?.(this.routeKey(route), { ...prev, sessionId: replacement });
            await this.rememberBranchThread?.(route, replacement, { noHistory: this.harness.newThreadsHaveHistory !== true });
            return replacement;
          }
          await this.runtime.close(previousThreadId, { keepNative: true });
          closedPrevious = true;
          const reopened = await this.runtime.open({
            savedThreadId: previousThreadId,
            cwd,
            ...(permissionMode ? { permissionMode } : {}),
            extensions: intent,
            allowDynamicExtensions: true,
            ...modelOptions,
            ...this.nativeRouteOptions(route),
          });
          const actuallyResumed = reopened === previousThreadId && (this.runtime.wasResumed?.(reopened) ?? true);
          if (!actuallyResumed) {
            await this.runtime.close(reopened).catch(() => {});
            throw Object.assign(fault('EXTENSIONS_UNCONFIRMED'), { nativeInputNotSubmitted: true });
          }
          if (!verifyAppliedReceipt(reopened)) {
            await this.runtime.close(reopened).catch(() => {});
            throw Object.assign(fault('EXTENSIONS_UNCONFIRMED'), { nativeInputNotSubmitted: true });
          }
          currentThreadId = reopened;
          return reopened;
        } catch (error) {
          if (closedPrevious) {
            this.onDemandExtensions.forgetSession(previousThreadId);
            if (route.threadId === previousThreadId) route.threadId = null;
          }
          throw Object.assign(error, { nativeInputNotSubmitted: true });
        }
      },
    });

    // Never submit a new turn to a session that still holds disabled tools because background tasks deferred teardown.
    if (prep.deferred && (prep.removed?.length ?? 0) > 0) {
      throw Object.assign(fault('EXTENSIONS_DISABLE_DEFERRED'), { nativeInputNotSubmitted: true, retryable: true });
    }
    // Fail closed when native close/resume/verification failed so we never send input to a closed or unverified session.
    if (prep.ok === false && !prep.deferred && prep.nativeError) {
      throw Object.assign(prep.nativeError, { nativeInputNotSubmitted: true });
    }

    const parts = [];
    const directoryNote = this.onDemandExtensions.formatDirectoryMetadata(currentThreadId);
    if (directoryNote) parts.push(directoryNote);
    const explicitNote = formatExplicitExtensionPrompt(prep);
    if (explicitNote) parts.push(explicitNote);
    if (prep.deferred && prep.reason) {
      parts.push(`[扩展重配延期提示] ${prep.reason}`);
    }
    return { promptPrefix: parts.length > 0 ? parts.join('\n\n') : null, threadId: currentThreadId, prep };
  }

  personaSnapshot(route) {
    const { binding } = route;
    const role = binding.persona?.role;
    const roleText = typeof role?.prompt === 'string' && role.prompt.trim() ? role.prompt : '';
    const preferences = typeof binding.persona?.preferences === 'string' && binding.persona.preferences.trim() ? binding.persona.preferences : '';
    const digest = value => createHash('sha256').update(JSON.stringify(value)).digest('hex');
    return {
      // A reused native thread must not suppress a different membership or a
      // newly opened workspace generation. No role text is kept in the map.
      context: digest([binding.project?.project_id, binding.membershipId, binding.agentId, binding.connectorId,
        binding.workspace?.branch_id ?? null, binding.workspace?.generation ?? null]),
      role: roleText ? digest([role.key ?? null, role.display_name ?? null, role.version ?? null, roleText]) : null,
      preferences: preferences ? digest(preferences) : null,
    };
  }

  personaFor(route, { threadId = route.threadId, reference = true, force = false, considerPending = false,
    snapshot = this.personaSnapshot(route) } = {}) {
    const persona = route.binding.persona ?? { role: null, preferences: null, agentVersion: null };
    let seen = this.personaSeen.get(threadId);
    const pending = considerPending ? route.personaInFlight : null;
    if (pending?.threadId === threadId && pending.epoch === (route.personaEpoch ?? 0) &&
      (!seen || pending.sequence > seen.sequence)) seen = { ...pending.snapshot, sequence: pending.sequence };
    const resumed = Boolean(threadId && route.threadResumed === threadId);
    const sameContextSeen = seen !== undefined && seen.context === snapshot.context;
    const roleSubmitted = this.hasPersonaRoleSubmitted(threadId, snapshot.context);
    // Role prompts are copied at friend assignment time and injected only once when creating a new session.
    // Existing sessions (subsequent turns, resumed threads, submitted-then-interrupted turns, steers,
    // compaction, recovery) continue untouched.
    const includeRole = !resumed && !sameContextSeen && !roleSubmitted && Boolean(snapshot.role);

    const preferencesUpdated = seen !== undefined && seen.preferences !== snapshot.preferences;
    const preferencesRefresh = force || !sameContextSeen || seen.invalidated;
    const clearPreferences = !snapshot.preferences && (preferencesUpdated
      || (preferencesRefresh && route.binding.persona != null));
    const includePreferences = Boolean(snapshot.preferences) && (preferencesRefresh || preferencesUpdated);
    const referencePreferences = Boolean(snapshot.preferences) && !includePreferences && reference;

    if (!includeRole && !includePreferences && !clearPreferences && !referencePreferences) return null;
    if (!includeRole && !includePreferences && !clearPreferences && referencePreferences) {
      return { role: null, preferences: persona.preferences, agentVersion: persona.agentVersion, referenceOnly: true };
    }
    return {
      role: includeRole ? persona.role : null,
      preferences: includePreferences ? persona.preferences : null,
      agentVersion: persona.agentVersion,
      roleUpdated: false,
      preferencesUpdated,
      ...(clearPreferences ? { cleared: { role: false, preferences: true } } : {}),
    };
  }

  hasPersonaRoleSubmitted(threadId, context) {
    return Boolean(threadId && context && this.personaRoleSubmitted?.get(threadId) === context);
  }

  recordPersonaRoleSubmitted(route, receipt) {
    if (!receipt?.threadId || !this.current(route) || route.threadId !== receipt.threadId ||
      this.personaSnapshot(route).context !== receipt.snapshot.context) return;
    (this.personaRoleSubmitted ??= new Map()).set(receipt.threadId, receipt.snapshot.context);
  }

  preparePersonaInput(route, text, { threadId = route.threadId, reference = true, force = false, considerPending = false } = {}) {
    const snapshot = this.personaSnapshot(route);
    const persona = this.personaFor(route, { threadId, reference, force, considerPending, snapshot });
    const lines = personaLines(persona);
    const sequence = (this.personaSequence ?? 0) + 1;
    this.personaSequence = sequence;
    return { text: lines.length ? `${text}\n${lines.join('\n')}` : text,
      receipt: { threadId, epoch: route.personaEpoch ?? 0, sequence, snapshot } };
  }

  recordPersonaSeen(route, receipt) {
    if (!receipt?.threadId || !this.current(route) || route.threadId !== receipt.threadId ||
      (route.personaEpoch ?? 0) !== receipt.epoch || this.personaSnapshot(route).context !== receipt.snapshot.context) return;
    (this.personaRoleSubmitted ??= new Map()).set(receipt.threadId, receipt.snapshot.context);
    const previous = this.personaSeen.get(receipt.threadId);
    // A later accepted steer can carry a newer supplement. The original turn's
    // eventual completion must not overwrite that receipt with an old value.
    if (previous?.context === receipt.snapshot.context && previous.sequence > receipt.sequence) return;
    this.personaSeen.set(receipt.threadId, { ...receipt.snapshot, sequence: receipt.sequence });
  }


  /** Follow-ups keep the source attachment list/status but never re-inject the bytes. */
  followupAttachmentNote(route, text) {
    const attachments = Array.isArray(route.sourceAttachments) ? route.sourceAttachments : [];
    if (attachments.length === 0) return text;
    const statuses = Array.isArray(route.attachmentStatus?.statuses) ? route.attachmentStatus.statuses : [];
    const lines = ['', '本条是同一来源的后续输入；附件不会重复传入。原附件：'];
    for (const [index, attachment] of attachments.entries()) {
      const status = statuses.find(item => item.attachment_id === attachment.attachment_id);
      const label = status?.status === 'included'
        ? '首次输入已作为图片传入'
        : `仅元数据（${MESSAGE_IMAGE_REASONS[status?.reason] ?? '未确认传入状态'}）`;
      lines.push(`- [${index + 1}] ${attachment.name ?? attachment.attachment_id}：${label}`);
    }
    lines.push('如需再次读取，用原附件的 message_id / attachment_id 调用本机 `attachments_cache`。');
    return `${text}\n${lines.join('\n')}`;
  }

  /**
   * Prepare images and attachment status for the first native input of this message.
   * A supplement has its own message and must not replace the running source's attachment state.
   */
  async withMessageImages(projectId, message, text, { acceptsImages = this.runtime.acceptsImages === true, signal } = {}) {
    const attachments = Array.isArray(message?.attachments) ? message.attachments : [];
    if (attachments.length === 0) return { prompt: text, images: [] };
    const hubCapable = this.interactionEntries?.receiver_message_attachments === true;
    const { images, statuses } = await loadMessageImages(this.hub, projectId, message, { acceptsImages, hubCapable, signal });
    const lines = ['', '附件传入状态：'];
    for (const [index, attachment] of attachments.entries()) {
      const status = statuses.find(item => item.attachment_id === attachment.attachment_id)
        ?? { status: 'metadata', reason: 'download_failed' };
      const label = status.status === 'included'
        ? '已作为图片传入'
        : `仅元数据（${MESSAGE_IMAGE_REASONS[status.reason] ?? status.reason ?? '未传入'}）`;
      lines.push(`- [${index + 1}] ${attachment.name ?? attachment.attachment_id}：${label}`);
    }
    if (images.length) lines.push('这些图片随本条消息传入。同一消息的后续输入可按附件清单重新读取。');
    return { prompt: `${text}\n${lines.join('\n')}`, images, attachmentStatus: { attachments, statuses, included: images.length } };
  }

  /**
   * Explicit web-artifact capability is scoped to one null-author user message.
   * The grant is written before the native prompt, cleared by the next normal message,
   * and never inherited from quotes, history, peers, or task-introduction seeds.
   */
  async prepareWebSkill(route, message, { steer = false, writeGrant = true, mutateGrant = true,
    eventId = route?.sourceEventId ?? null, replyActionId = null } = {}) {
    const workspace = this.nativeRoute(route).cwd;
    const paths = webCliPaths({ stateDir: this.store.dir, workspace,
      projectId: route.binding.project.project_id, membershipId: route.binding.membershipId,
      branchId: this.branchId(route) ?? route.binding.workspace?.branch_id ?? null });
    const clear = () => mutateGrant ? clearWebSkillGrant(paths) : Promise.resolve();
    if (!this.sessionUsesExplicitWebCli(route) || !paths || !existsSync(paths.sessionFile)) {
      // No session endpoint means no CLI skill: fall back to the ordinary delivery
      // surface rather than handing the model a --session path that cannot exist.
      await clear();
      return { intent: null, blocked: false, promptBlock: '', grant: null, paths };
    }
    const detected = detectWebSkill(message);
    if (!detected) {
      await clear();
      return { intent: null, blocked: false, promptBlock: '', grant: null, paths };
    }
    const done = await webSkillDoneActions(paths, message?.message_id ?? null);
    const remaining = detected.actions.filter(action => !done.has(action));
    if (detected.actions.length > 0 && remaining.length === 0) {
      await clear();
      return { intent: { ...detected, completed: true }, blocked: false, promptBlock: '', grant: null, paths };
    }
    const intent = { ...detected, actions: remaining };
    const requestId = route.binding.workspace?.request_id ?? null;
    // The Hub fences public writes to the source event's action id. A managed session
    // has no legal `cli:` key; derive the reserved output index from the real delivery.
    const actionId = eventId ? actionIdOf(eventId) : null;
    const replyAction = replyActionId ?? actionId;
    const needsOutput = intent.actions.includes('web.publish');
    if (intent.actions.length > 0 && (!requestId || !workspace || !paths || (needsOutput && !actionId))) {
      await clear();
      // A running turn must not borrow an unsafe binding; leave the message for the
      // normal queue so the next turn can deliver it (and report the gap honestly).
      return { intent, blocked: steer, promptBlock: webSkillPromptBlock({ intent, paths, requestId, workspace, actionId, replyActionId: replyAction }), grant: null, paths };
    }
    const grant = intent.actions.length > 0
      ? { paths, requestId, workspace, actions: intent.actions, sourceMessageId: message?.message_id ?? null, actionId } : null;
    if (grant && writeGrant) {
      await writeWebSkillGrant(grant);
    } else if (!grant) {
      await clear();
    }
    return { intent, blocked: false, grant, paths,
      promptBlock: webSkillPromptBlock({ intent, paths, requestId, workspace, sourceMessageId: message?.message_id ?? null, actionId, replyActionId: replyAction }) };
  }

  /** Switch or clear the grant only after native acceptance, while this turn is still current. */
  async settleSteerWebSkill(webSkill, { accepted, valid }) {
    if (!webSkill || !accepted || !valid) return;
    if (webSkill.grant) await writeWebSkillGrant(webSkill.grant);
    else if (webSkill.paths) await clearWebSkillGrant(webSkill.paths);
  }

  async input(route, item, messageRead = null) {
    const binding = route.binding;
    const project = binding.project;
    const id = project.project_id;
    const args = { binding, project, eventId: item.eventId, entries: this.interactionEntries, harnessKind: this.harness.kind,
      protocolSupport: this.protocolSupport ?? [], queued: this.queueCounts(route).queued,
      prioritizeRecent: this.harness.prioritizeRecentMessages === true,
      toolHelp: false, explicitWebCli: this.sessionUsesExplicitWebCli(route),
      includeTaskHistory: taskHistoryPending(project, route.threadId, this.store.binding(this.routeKey(route))) };
    route.pendingToolHelp = null;
    route.pendingWebSkill = null;
    route.sourceTaskId = null;
    route.sourcePeerHandoff = false;
    route.sourceMessage = null;
    route.sourceAttachments = null;
    route.attachmentStatus = null;
    const payload = item.payload ?? {};
    if (item.type === 'message.created') {
      const message = await (messageRead ?? loadMessage(this.hub, id, payload.message_id));
      if (!message) throw fault('MESSAGE_NOT_FOUND');
      route.sourceTaskId = message.task_id ?? null;
      if (message.author_agent_id === binding.agentId || message.kind === 'interaction') return null;
      const ambient = messageDelivery({ binding, project, recipients: payload.ambient_recipients }) === 'ambient';
      route.sourcePeerHandoff = payload.steer_active_turn === true && isPeerHandoff(project, message, ambient);
      // @branch references are read at prompt time; a failed read fails (or retries) this item (branches §7.4).
      const branchContext = this.branchesOn() ? await loadBranchContext(this.hub, id, message) : null;
      route.sourceMessage = message;
      route.pendingWebSkill = ambient ? null : await this.prepareWebSkill(route, message, { eventId: item.eventId });
      route.sourceAttachments = Array.isArray(message.attachments) ? message.attachments : [];
      const queued = ambient ? 0 : this.store.queueItems({ projectId: id, states: ['queued'] })
        .filter(other => other.eventId !== item.eventId
          && other.type === 'message.created' && this.ownsItem(route, other)
          && messageDelivery({ binding, project, recipients: other.payload?.ambient_recipients }) === 'directed').length;
      const suffix = route.pendingWebSkill?.promptBlock ?? '';
      const full = directedMessagePrompt({ ...args, message, branchContext, ambient, queued }) + suffix;
      if (this.toolHelpProtocol === true) {
        route.pendingToolHelp = { eventId: item.eventId,
          text: directedMessagePrompt({ ...args, message, branchContext, ambient, queued, toolHelp: true }) + suffix };
      }
      return full;
    }
    if (item.type === 'proposal.decided') {
      const proposal = await loadProposal(this.hub, id, payload.proposal_id);
      if (isolatedProposalDecision(proposal, project, { task_conversations: this.taskConversations })) return null;
      return proposalDecisionPrompt({ ...args, proposal });
    }
    if (item.type === 'execution_approval.decided') {
      const approval = await loadExecutionApproval(this.hub, id, payload.approval_id);
      route.sourceTaskId = approval.task_id ?? null;
      return executionApprovalPrompt({ ...args, approval });
    }
    const interaction = await loadInteraction(this.hub, id, payload.interaction_id);
    if (item.type === 'interaction.closed') return null;
    if (this.interactionEntries.delegation_retired === true && interaction.kind === 'task_acceptance') return null;
    route.sourceTaskId = interaction.task_id ?? null;
    if (interaction.native_ref?.startsWith(`${this.harness.kind}:`)) return null;
    return interactionAnswerPrompt({ ...args, interaction });
  }

  async hasReply(item) {
    const outputs = await loadActionOutputs(this.hub, item.projectId, actionIdOf(item.eventId));
    return (outputs.items ?? []).some(output => output.counts_as_reply === true);
  }

  /**
   * `followup` ({ text, source, onInputSubmitted? }): one more prompt for an already handled source (idle plan
   * continuation, background-task wake-up) in the same thread under the same action. It never
   * changes the source event's state.
   */
  async processItem(route, item, followup = null, preparedHelp = null) {
    if (!followup && await this.programMaintenanceActive()) return;
    const id = item.projectId;
    if (!followup) await this.acceptRetryEvent(item);
    if (!followup && this.interactionEntries.delegation_retired === true && ['proposal.decided', 'execution_approval.decided'].includes(item.type)) {
      await this.store.updateEvent(item.eventId, { state: 'skipped', reason: 'delegation_retired' });
      await this.advance(id, item.seq);
      return;
    }
    if (!await this.validateExtensionSelection(route)) return;
    // Inbox/report reads may outlive the tick's directory check. Each new source
    // attempt must still enter the workspace that produced its ready receipt.
    if (this.workspaceReports && (!route.threadId || !this.workspaceReady(route)
      || !route.workspaceResolved?.nativePath || !sameWorkspace(route.workspace, this.desiredWorkspace(route)))) {
      await this.applyWorkspace(route);
    }
    if (!this.workspaceReady(route)) return;
    // Only overlap the read-only lookup for this attempt. Build the prompt,
    // resolve references and run skills after the model and maintenance gates.
    const sourceBinding = route.binding;
    const messageRead = !followup && route.readyReportDeferred && route.modelFirstInputPending
      && this.modelSettings.intentRead && item.type === 'message.created' && this.leaseValid()
      && messageDelivery({ binding: sourceBinding, project: sourceBinding.project,
        recipients: item.payload?.ambient_recipients }) !== 'stale'
      ? loadMessage(this.hub, id, item.payload?.message_id, { signal: this.abort.signal }) : null;
    messageRead?.catch(() => {}); // Permission/model changes can abandon this attempt.
    // Refresh durable intent at the input boundary, with queued overrides kept
    // pending until the already admitted work finishes. On SSE model-version Hubs,
    // an already synced+configured route relies on model_settings_version wakeups
    // (including versions already received on the stream ahead of slow snapshotChain work).
    if (!this.workspaceSubscription?.hasModelVersion || !this.modelSettings.synced
      || this.modelSettings.intentRead && route.modelFirstInputPending
      || this.hasPendingModelNotice() || !this.modelSessionConfigured(route)) {
      await this.syncModelSettings();
    }
    if (!await this.ensureModelSettings(route)) { route.controlWakePending = true; return; }
    if (this.modelSettings.applying.has(route) || [...this.modelSettings.applying.keys()].some(key =>
      this.modelSessionConfigured(key) && this.modelSettings.states.get(key)?.target?.source === 'override')) {
      route.controlWakePending = true;
      return;
    }
    const modelRevision = this.modelSettings.runningSignature(route, route.threadId);
    const modelIdentity = this.modelIdentity(route);
    const desiredRevision = this.modelSettings.signature(modelIdentity);
    const admittedFollowup = followup !== null || this.hasBackgroundContinuation(route);
    const sameRunningModel = () => (!this.modelSettings.intentRead || modelRevision !== null)
      && modelRevision === this.modelSettings.runningSignature(route, route.threadId)
      && (route.modelFirstInputPending !== true || !this.modelSettings.enabled || !this.hasPendingModelNotice())
      && (admittedFollowup || (route.modelFirstInputPending !== true && this.modelSettings.selectionFor(modelIdentity).source === 'override')
        || (!this.hasPendingModelNotice() && desiredRevision === this.modelSettings.signature(modelIdentity)));
    route.executing = true;
    await this.observeProgramInstance();
    if (!followup && await this.programMaintenanceActive()) {
      route.executing = false;
      await this.observeProgramInstance();
      return;
    }
    route.steerCancelledOperation = false;
    const tracePrompt = this.runtime.promptTiming === true;
    const preparingTick = tracePrompt ? performance.now() : null;
    const promptLogFields = tracePrompt ? {
      eventId: item.eventId, harness: this.harness.kind, sourceAttempt: item.attempts + 1, followup: followup !== null,
    } : null;
    let session = 'reused', sessionOpenMs = null, turnAttempt = 0;
    let delivered = false;
    let sourceAttempt = null;
    let nativeInputSubmitted = false;
    let definitelyNotSubmitted = false;
    let clearDeferredPlanOnSubmit = false;
    // Keep deferred work pending until the native submission boundary. An
    // unmarked failure is uncertain and consumes it too, rather than replaying it.
    const noteInputSubmitted = threadId => {
      if (nativeInputSubmitted) return;
      nativeInputSubmitted = true;
      if (route.threadId === threadId) route.modelFirstInputPending = false;
      if (clearDeferredPlanOnSubmit) route.planResume = false;
      followup?.onInputSubmitted?.();
    };
    let operation = null;
    const answeredInteractionId = item.type === 'interaction.answered' && UUID.test(item.payload?.interaction_id ?? '')
      ? item.payload.interaction_id : null;
    // The steering worker runs while this scope awaits prompt and may replace the
    // operation scope; the accessor keeps the local finally, cancel and recovery
    // paths closing the real current grant instead of a stale one.
    const operationRef = { get value() { return operation; }, set value(next) { operation = next; } };
    let operationState = 'failed';
    let sourceStopped = false;
    let steerMayHaveSubmitted = false;
    const steeringReplies = new SteeringReplies();
    let onUserSteer = null;
    let permissionDenied = false;
    let lastExecution = null;
    let reconcilingOutputs = false;
    const readOutputs = async () => {
      if (!this.harness.settleSubmittedOutputs) return loadActionOutputs(this.hub, id, actionIdOf(item.eventId));
      const generation = route.binding.workspace?.generation;
      const threadId = route.threadId;
      reconcilingOutputs = true;
      const outputs = await settleActionOutputs(this.hub, id, actionIdOf(item.eventId), {
        isCurrent: () => this.current(route) && route.threadId === threadId
          && route.binding.workspace?.generation === generation && !sourceStopped && !lastExecution?.stopRequested,
        onRetry: (error, attempt, delayMs) => this.log.warn('action-outputs-retry', { eventId: item.eventId, attempt, delayMs, code: safeCode(error) })
      });
      if (outputs === null) throw fault('OUTPUT_RECONCILIATION_CANCELLED');
      reconcilingOutputs = false;
      return outputs;
    };
    let reviewingSteers = false;
    const promptOnce = async (text, threadId, generation, recovery = null) => {
      if (recovery && !recovery.isCurrent()) return { status: 'interrupted' };
      if (!nativeInputSubmitted && !followup && await this.programMaintenanceActive())
        throw Object.assign(fault('PROGRAM_MAINTENANCE_DEFERRED'), { nativeInputNotSubmitted: true, retryable: true });
      if (!nativeInputSubmitted && !await this.validateExtensionSelection(route, { inputBoundary: true })) {
        throw Object.assign(fault('EXTENSIONS_CATALOG_CHANGED'), { nativeInputNotSubmitted: true });
      }
      // Source reads, reports and reminder turns can all outlive an earlier
      // directory check. Verify immediately before every native input.
      if (this.workspaceReports) {
        // A recovery is pinned to the existing thread; it must never open a
        // replacement as a side effect of applying a newer workspace intent.
        if (!recovery) await this.applyWorkspace(route);
        if (!this.current(route) || !this.workspaceReady(route)) throw fault('WORKSPACE_UNAVAILABLE');
      }
      if (recovery && !recovery.isCurrent()) return { status: 'interrupted' };
      if (operation) operation.turn = { id: null };
      if (taskHistoryPending(route.binding.project, route.threadId, this.store.binding(this.routeKey(route)))) {
        await this.store.setBinding(this.routeKey(route), { ...this.store.binding(this.routeKey(route)), taskHistorySessionId: route.threadId });
      }
      await this.ensureCostSession(route);
      const costKey = this.costEstimateReports || this.costSync.enabled ? route.costKey : null;
      const standardPrice = costKey && this.runtime.canUseConfiguredPrices?.(threadId) !== false;
      const costTurn = costKey ? await this.costLedger.begin(costKey, standardPrice ? route.insights.costModelId : null) : null;
      let priceChangedBeforeSubmit = false;
      route.insights.startTurn();
      const cancel = async target => {
        if (!this.current(route) || !this.turnControls.current(route, target) || route.threadId !== threadId) return 'already_finished';
        sourceStopped = true;
        route.planResume = false;
        if (operation) await operation.approval.close('cancelled');
        if (!target.nativeStarted || target.nativeEnded) return 'interrupted';
        if (typeof this.runtime.cancel !== 'function') throw fault('CONTROL_UNAVAILABLE');
        return this.runtime.cancel(threadId, this.nativeRoute(route));
      };
      const execution = recovery?.execution ?? this.turnControls.begin(route, { actionId: actionIdOf(item.eventId),
        membershipId: route.binding.membershipId, generation: route.binding.workspace?.generation ?? 0, branchId: this.branchId(route),
        progressBranchId: route.binding.workspace?.branch_id ?? null,
        progressRequestId: route.binding.workspace?.request_id ?? null,
        progressGeneration: route.binding.workspace?.generation ?? 0 }, cancel);
      if (recovery) {
        execution.cancel = cancel;
        execution.nativeStarted = false;
        execution.nativeEnded = false;
        this.turnControls.active.set(route, execution);
      }
      lastExecution = execution;
      let outcome = 'unknown';
      let steering;
      let retainExecution = false;
      let personaInput = null;
      let hadRoleSubmitted = false;
      const timingFields = tracePrompt ? { ...promptLogFields, turnAttempt: ++turnAttempt } : null;
      try {
        // Both checks run before this attempt submits anything to the native session. A changed
        // route/thread/generation drops the item; a stale report (the Hub moved the participation
        // context, report() already refreshed the binding) is requeued. Unmarked, these were taken as
        // possibly submitted and never retried: a card answer was lost that way (Claude, 2026-11-07).
        if (!this.current(route) || route.threadId !== threadId || route.binding.workspace?.generation !== generation
          || recovery && !recovery.isCurrent())
          throw Object.assign(fault('PARTICIPATION_STALE'), { nativeInputNotSubmitted: true });
        let reported;
        try { reported = await this.report(route); }
        catch (error) {
          // An old Hub (no workspace control) throws the stale context instead of refreshing it here.
          throw Object.assign(error, { nativeInputNotSubmitted: true,
            ...(error.code === 'PARTICIPATION_STALE' ? { retryable: true } : {}) });
        }
        if (!reported) throw Object.assign(fault('PARTICIPATION_STALE'), { nativeInputNotSubmitted: true, retryable: true });
        if (execution.stopRequested || sourceStopped) { outcome = 'cancelled'; return { status: 'interrupted' }; }
        if (recovery && !recovery.isCurrent()) { outcome = 'cancelled'; return { status: 'interrupted' }; }
        const onInputSubmitted = () => {
          // A tier may change while preparing input. Never bill a faster turn at the standard rate.
          priceChangedBeforeSubmit = standardPrice && this.runtime.canUseConfiguredPrices?.(threadId) === false;
          if (execution.stopRequested || sourceStopped || followup?.source.stopped)
            throw Object.assign(fault('NATIVE_INPUT_CANCELLED'), { nativeInputNotSubmitted: true });
          if (!this.current(route) || route.threadId !== threadId || route.binding.workspace?.generation !== generation || !this.workspaceReady(route)
            || !this.livePermissionInputReady(route)
            || (route.modelFirstInputPending === true && !sameRunningModel())
            || recovery && !recovery.isCurrent())
            throw Object.assign(fault('PARTICIPATION_STALE'), { nativeInputNotSubmitted: true });
          execution.nativeStarted = true;
          noteInputSubmitted(threadId);
          if (personaInput) this.recordPersonaRoleSubmitted(route, personaInput.receipt);
          this.log.info('prompt-start', timingFields ? {
            ...timingFields, session, sessionOpenMs, sincePreparingMs: Math.round(performance.now() - preparingTick),
          } : { eventId: item.eventId });
          if (!followup) this.track(this.store.updateEvent(item.eventId, { nativeInputSubmitted: true }));
          // Publish the active turn as soon as the native input was submitted, so a
          // heartbeat/stop request can target it instead of the preceding queued report.
          this.track(this.report(route).catch(error => this.handleFailure(error)));
        };
        if (this.runtime.inputSubmissionNotifications !== true) execution.nativeStarted = true;
        // From the first submitted input on, the thread has a rollout Codex can resume.
        if (this.branchesOn() && route.branch && this.store.binding(this.routeKey(route))?.branchSessions?.[route.branch.branchId]?.noHistory === true) {
          await this.rememberBranchThread(route, threadId, { noHistory: false });
        }
        steering = this.startSteering(route, item, threadId, execution, followup ? null : operationRef, steeringReplies, onUserSteer);
        // A message's own pictures go with its first input. Follow-up text keeps the original list and status.
        const { prompt: promptText, images, attachmentStatus } = followup && !reviewingSteers
          ? { prompt: this.followupAttachmentNote(route, text), images: [] }
          : recovery || reviewingSteers
            ? { prompt: text, images: [] }
            : await this.withMessageImages(item.projectId, route.sourceMessage, text);
        if (attachmentStatus) route.attachmentStatus = attachmentStatus;
        const beforeInput = async () => {
          execution.nativeStarted = true;
          steering?.nudge?.();
          if (execution.stopRequested || sourceStopped || !await this.report(route) || execution.stopRequested
            || sourceStopped || !this.current(route) || route.threadId !== threadId
            || route.binding.workspace?.generation !== generation || !this.workspaceReady(route)
            || !this.livePermissionInputReady(route)
            || !sameRunningModel()) {
            execution.nativeStarted = false;
            throw Object.assign(fault('PARTICIPATION_STALE'), { nativeInputNotSubmitted: true, retryable: true });
          }
        };
        if (answeredInteractionId) await this.delivery(id, answeredInteractionId, 'received').catch(() => {});
        // Render the current role at the real submission boundary, not when
        // fetching the source message. This avoids marking a newer setting as
        // delivered if it changes while the native thread is opening/running.
        personaInput = this.preparePersonaInput(route, promptText, { threadId,
          reference: !nativeInputSubmitted && !followup && !recovery, force: Boolean(recovery) });
        hadRoleSubmitted = this.hasPersonaRoleSubmitted(threadId, personaInput.receipt.snapshot.context);
        route.personaInFlight = personaInput.receipt;
        route.pendingTurnMessage = this.usageSync.memberTurnSnapshots && !nativeInputSubmitted && !followup &&
          item.type === 'message.created' ? item.eventId : null;
        let result;
        try {
          result = await this.runtime.prompt(threadId, personaInput.text, { onInputSubmitted, beforeInput,
            onTiming: (event, fields) => {
              if (timingFields) this.log.info(event, { ...timingFields, ...fields });
              this.noteNativeProgress(route, execution, threadId, generation, actionIdOf(item.eventId), event, fields);
            },
            ...(images.length ? { images } : {}), route: this.nativeRoute(route) });
          if (result.status === 'completed') this.recordPersonaSeen(route, personaInput.receipt);
          else if (this.runtime.inputSubmissionNotifications !== true)
            this.recordPersonaRoleSubmitted(route, personaInput.receipt);
        } finally {
          if (route.personaInFlight === personaInput.receipt) route.personaInFlight = null;
          route.pendingTurnMessage = null;
        }
        if (answeredInteractionId) await this.delivery(id, answeredInteractionId,
          result.status === 'failed' ? 'failed' : 'applied').catch(() => {});
        execution.nativeEnded = ['completed', 'failed', 'interrupted'].includes(result.status);
        // A terminal prompt result is also evidence that this input ended. Some native
        // adapters omit the separate completion notification; never leave their tools
        // spinning after the turn controls have already become idle. Missing tool results
        // become unknown, while confirmed results and independent background tasks remain.
        if (execution.nativeEnded && this.turnControls.current(route, execution) && this.current(route)
          && route.threadId === threadId && route.work?.sessionKey === this.workKey(route)) {
          route.liveActivity?.finish(result.status === 'interrupted' ? 'cancelled' : result.status);
          route.work.endTurn();
          this.workSync.changed(route, { urgent: true });
        }
        retainExecution = this.harness.settleSubmittedOutputs === true || result.status === 'failed' && !!result.upstreamFailure;
        noteInputSubmitted(threadId);
        outcome = execution.stopRequested ? 'cancelled'
          : result.outcome ?? ({ completed: 'completed', interrupted: 'cancelled', failed: 'error' }[result.status] ?? 'unknown');
        if (execution.stopRequested) return { ...result, status: 'interrupted', finalAnswer: false };
        return (result.status === 'interrupted' || result.status === 'completed' && execution.reviewCancelled === 'too_long')
          && execution.reviewCancelled && !execution.reviewRecoveryBlocked
          ? { ...result, reviewCancelled: execution.reviewCancelled } : result;
      } catch (error) {
        outcome = 'error';
        if (answeredInteractionId) await this.delivery(id, answeredInteractionId, 'unknown').catch(() => {});
        const roleNotSubmitted = error?.nativeInputNotSubmitted === true
          || (error?.requestRejected === true && error?.nativeTurnStarted !== true);
        if (roleNotSubmitted && !hadRoleSubmitted && personaInput
          && this.personaRoleSubmitted?.get(threadId) === personaInput.receipt.snapshot.context) {
          this.personaRoleSubmitted.delete(threadId);
        }
        if (error.nativeInputNotSubmitted === true && !nativeInputSubmitted) execution.nativeStarted = false;
        else {
          noteInputSubmitted(threadId);
          if (!roleNotSubmitted && personaInput && this.runtime.inputSubmissionNotifications !== true)
            this.recordPersonaRoleSubmitted(route, personaInput.receipt);
        }
        if (/^EXTENSIONS_/.test(error?.code ?? '')) await this.failExtensions(route, error);
        throw error;
      }
      finally {
        sourceStopped ||= execution.stopRequested === true;
        permissionDenied ||= execution.permissionDenied === true;
        if (!retainExecution) this.turnControls.complete(route, execution);
        if (steering) {
          if (route.steering === steering) route.steering = null;
          steering.releaseGate?.();
          await steering.delivery?.catch(error => this.handleFailure(error));
          steerMayHaveSubmitted ||= steering.submitted === true;
        }
        route.insights.endTurn({ endedAt: new Date(), endedTick: performance.now(), outcome });
        if (costTurn) {
          await this.costLedger.finish(costKey, costTurn, route.insights.costCounters(),
            { uncertain: outcome !== 'completed', modelChanged: route.insights.costModelChanged || priceChangedBeforeSubmit });
          this.track(this.syncCosts().catch(error => this.handleFailure(error)));
        }
      }
    };
    const prompt = async (text, threadId = route.threadId, generation = route.binding.workspace?.generation) => {
      if (!await this.ensureLivePermissions(route, { atInput: true }))
        throw Object.assign(fault('PERMISSION_MODE_UNCONFIRMED'), { nativeInputNotSubmitted: true });
      const runtime = this.runtime;
      const membershipId = route.binding.membershipId, connectorId = route.binding.connectorId;
      const requestId = route.binding.workspace?.request_id, branchId = this.branchId(route);
      const workspaceSnapshot = () => {
        const intent = this.desiredWorkspace(route);
        return JSON.stringify(this.livePermissionModesEnabled()
          ? { ...intent, permissionMode: null, permissionRevision: null } : intent);
      };
      const workspace = this.workspaceReports ? workspaceSnapshot() : null;
      let recovery = null, attempt = 0, upstreamMarker = null;
      const current = () => !sourceStopped && !permissionDenied && !lastExecution?.stopRequested
        && this.current(route) && this.nativeReady && !route.frozen && this.runtime === runtime
        && route.threadId === threadId && route.binding.membershipId === membershipId && route.binding.connectorId === connectorId
        && route.binding.workspace?.generation === generation && route.binding.workspace?.request_id === requestId
        && this.branchId(route) === branchId && this.workspaceReady(route) && this.leaseValid()
        && sameRunningModel()
        && (!this.workspaceReports || workspaceSnapshot() === workspace);
      try {
        for (;;) {
          let result;
          try {
            result = await promptOnce(recovery ? UPSTREAM_RECOVERY_PROMPT : text, threadId, generation, recovery);
          } catch (error) {
            if (recovery && !current() && !['AUTH_REQUIRED', this.harness.codes.auth, 'CLEANUP_FAILED'].includes(error.code))
              return { status: 'interrupted' };
            throw error;
          }
          if (result.status !== 'failed' || !result.upstreamFailure) {
            if (result.status !== 'failed') this.clearUpstreamRetry(route);
            return result;
          }
          await this.store.updateEvent(item.eventId, { nativeInputFailed: true });
          // Finish the old operation grant before another native attempt. A new
          // command can request fresh approval; it cannot inherit a failed grant.
          if (operation) {
            if (route.operation === operation) route.operation = null;
            const approval = operation.approval;
            operation = null;
            await approval.close('failed');
          }
          if (!current()) return { status: 'interrupted' };
          recovery = { execution: lastExecution, isCurrent: current };
          route.recovering = recovery;
          route.error = null;
          route.upstream = upstreamMarker = { at: new Date().toISOString() };
          recovery.execution.cancel = async () => {
            sourceStopped = true;
            recovery.execution.stopRequested = true;
            route.planResume = false;
            if (route.currentSource) route.currentSource.stopped = true;
            return 'interrupted';
          };
          this.turnControls.active.set(route, recovery.execution);
          const wait = upstreamRetryDelay(++attempt);
          this.log.warn('upstream-recovery-wait', { eventId: item.eventId, attempt, delayMs: wait });
          await this.report(route);
          const until = performance.now() + wait;
          while (current() && performance.now() < until)
            await delay(Math.min(200, until - performance.now()), undefined, { signal: this.abort.signal }).catch(() => {});
          if (!current()) return { status: 'interrupted' };
          // Refresh intent without interrupting recovery on the running settings.
          await this.syncModelSettings();
          if (!current() || !await this.validateExtensionSelection(route, { inputBoundary: true }) || !current())
            return { status: 'interrupted' };
        }
      } finally {
        if (lastExecution && !this.harness.settleSubmittedOutputs) this.turnControls.complete(route, lastExecution);
        if (recovery) {
          if (route.recovering === recovery) route.recovering = null;
          if (route.upstream === upstreamMarker) route.upstream = null;
        }
      }
    };
    try {
      if (followup && (followup.source.stopped || route.threadId !== followup.source.threadId
        || route.binding.workspace?.generation !== followup.source.generation)) return;
      if (!followup && item.type === 'message.created' && messageDelivery({ binding: route.binding, project: route.binding.project,
        recipients: item.payload?.ambient_recipients }) === 'stale') {
        await this.store.updateEvent(item.eventId, { state: 'skipped', reason: 'stale_ambient_recipient' });
        return;
      }
      if (tracePrompt) this.log.info('prompt-preparing', promptLogFields);
      let text;
      if (followup) {
        text = followup.text;
        route.sourceTaskId = followup.source.taskId ?? null;
        route.sourcePeerHandoff = false;
        route.sourceMessage = null;
      } else {
        if (!preparedHelp || preparedHelp.event !== item.eventId) preparedHelp = this.prepareToolHelp(route, item);
        text = await this.input(route, item, sourceBinding === route.binding ? messageRead : null);
      }
      if (!this.current(route)) return;
      if (!this.workspaceReady(route)) return;
      if (text === null) {
        await this.store.updateEvent(item.eventId, { state: 'skipped', reason: 'own_or_native_event' });
        return;
      }
      if (!route.threadId) {
        const stored = this.store.binding(this.routeKey(route));
        // With branch_sessions the fixture/legacy binding may keep every branch's native
        // session in one `branchSessions` map rather than a binding per route key.
        const branchEntry = this.branchSessionsOn() && route.extraBranch
          ? this.savedBranchEntry(route, route.binding.workspace.branch_id) : null;
        const saved = branchEntry?.sessionId
          ? { ...(stored ?? {}), sessionId: branchEntry.sessionId,
              workspacePermissionMode: branchEntry.permissionMode ?? stored?.workspacePermissionMode,
              explicitWebCli: branchEntry.explicitWebCli ?? stored?.explicitWebCli }
          : stored;
        const savedThreadId = saved && !saved.sessionApproval && this.sameBinding(saved, route.binding)
          && (this.permissionModesEnabled() || saved.workspacePermissionMode !== 'full_access') ? saved.sessionId : null;
        const intent = this.workspaceReports ? this.desiredWorkspace(route) : null;
        const permissionMode = intent?.permissionMode;
        const cwd = route.workspaceResolved?.nativePath;
        if (permissionMode && !cwd) throw fault('WORKSPACE_UNAVAILABLE');
        const openTick = tracePrompt ? performance.now() : null;
        if (tracePrompt) this.log.info('prompt-session-opening', { ...promptLogFields, mode: savedThreadId ? 'resume' : 'start' });
        this.setSessionMode(route, Boolean(savedThreadId), saved);
        const threadId = await this.runtime.open({ savedThreadId, ...this.nativeRouteOptions(route), ...this.openSettings(route),
          ...(permissionMode ? { permissionMode, cwd } : {}) });
        if (tracePrompt) {
          sessionOpenMs = Math.round(performance.now() - openTick);
          session = !savedThreadId ? 'started' : threadId === savedThreadId ? 'resumed' : 'recreated';
        }
        if (!this.current(route)) { await this.runtime.close(threadId); return; }
        if (permissionMode && this.runtime.getPermissionMode?.(threadId) !== permissionMode) {
          await this.runtime.close(threadId);
          throw fault('PERMISSION_MODE_UNCONFIRMED');
        }
        const resumed = Boolean(savedThreadId && threadId === savedThreadId) && (this.runtime.wasResumed?.(threadId) ?? true);
        route.threadId = threadId;
        route.threadResumed = resumed ? threadId : null;
        route.modelFirstInputPending = true;
        if (!resumed && !this.modelSettings.managed(this.modelIdentity(route)))
          this.observeNativeModelDefault(this.runtime.getMetadata?.(threadId));
          // The open response can emit metadata before this route has its thread ID.
        // Read the adapter's safe snapshot after binding; no raw frame is retained.
        route.insights = this.harness.createInsights({ freshSession: !resumed, source: this.harness.insightsSource });
        route.insights.setMetadata(this.runtime.getMetadata?.(threadId));
        await this.ensureCostSession(route, !resumed);
        await this.store.setBinding(this.routeKey(route), { membershipId: route.binding.membershipId, agentId: route.binding.agentId,
          connectorId: route.binding.connectorId, contextVersion: route.binding.contextVersion, sessionId: threadId,
          ...(permissionMode ? workspaceFields(intent, route.workspace.receipt) : {}) });
        if (threadId !== savedThreadId) await this.reportLostThread(route, saved?.sessionApproval ? 'unsupported' : 'no_native_session');
        await this.rememberBranchThread(route, threadId, threadId !== savedThreadId
          ? { noHistory: this.harness.newThreadsHaveHistory !== true } : {});
      }
      if (!sameRunningModel()) {
        // The model target moved while this input was being read. Leave the event
        // queued and retry immediately after the model gate / native apply settles.
        route.controlWakePending = true;
        this.scheduleRoute(route, 0, { skipInboxPull: true });
        return;
      }
      route.settingsThreadId = route.threadId;
      if (!this.leaseValid() && !await this.renew()) return;
      if (followup) route.followupActive = true;
      else {
        sourceAttempt = item.attempts + 1;
        await this.store.updateEvent(item.eventId, { state: 'in_flight', attempts: sourceAttempt });
      }
      route.error = null;
      route.upstream = null;
      route.turnRetried = false;
      route.protocolViolation = false;
      route.nativeError = null;
      if (!await this.validateExtensionSelection(route, { inputBoundary: true })) {
        throw Object.assign(fault('EXTENSIONS_CATALOG_CHANGED'), { nativeInputNotSubmitted: true });
      }
      if (!(this.harness.activeTurnAfterNativeStart !== true
        && this.harness.inFlightBeforeNativeIsQueued !== true
        && (route.signature != null || route.readyReportDeferred === true)
        && !route.sourceMessage?.extension_mentions?.length)
        && (!await this.report(route) || !this.current(route))) {
        // A branch route reports through its base route; the refusal flag lives there.
        const reportingRoute = this.routes.get(route.binding.project.project_id) ?? route;
        if (!followup && this.current(route) && reportingRoute.participationStale) {
          // STALE is retried with backoff by the catch below, not re-picked every poll.
          reportingRoute.participationStale = false;
          throw Object.assign(fault('PARTICIPATION_STALE'), { nativeInputNotSubmitted: true, retryable: true });
        }
        // Nothing was delivered yet: a route that is still current (the report was refused, e.g. the
        // Hub moved the participation context and report() refreshed it) takes the item again next tick.
        if (!followup) await this.store.updateEvent(item.eventId, this.current(route)
          ? { state: 'queued', attempts: item.attempts, reason: 'report_refused' }
          : { state: 'unknown', reason: 'lease_or_route_changed' });
        return;
      }
      let unifiedExtPrefix = null;
      if (this.extensions.unifiedEnabled) {
        const preparedExt = await this.prepareUnifiedExtensionsForTurn(route, route.threadId, route.sourceMessage, { isFollowup: Boolean(followup) });
        if (followup && preparedExt.threadId !== followup.source.threadId) followup.source.threadId = preparedExt.threadId;
        unifiedExtPrefix = preparedExt.promptPrefix;
      }
      // The session that will actually receive this prompt is now final (including a
      // unified-extension close/resume). Only here may the compact prompt be selected.
      if (!followup) text = await this.finalToolHelpText(route, item, text, preparedHelp);
      // The source of this turn's background tasks and of later follow-ups.
      const sourceMessage = route.sourceMessage;
      clearDeferredPlanOnSubmit = !followup && item.type === 'message.created' && isUserMessage(sourceMessage);
      route.currentSource = followup?.source ?? { item, taskId: route.sourceTaskId, threadId: route.threadId,
        generation: route.binding.workspace?.generation, stopped: false,
        ...(sourceMessage ? { message: { message_id: sourceMessage.message_id, thread_id: sourceMessage.thread_id,
          parent_message_id: sourceMessage.parent_message_id, author_agent_id: sourceMessage.author_agent_id } } : {}) };
      delivered = true;
      // One delivered Inbox event, one attempt. Never restore this grant from
      // Store or let queued/new inputs inherit it, even on the same native thread.
      const receiverContext = this.operationApprovals && !followup ? this.approvalContext(route, route.threadId) : null;
      if (receiverContext && UUID.test(item.eventId)) {
        operation = { approval: new OperationApproval({ hub: this.hub, projectId: id, instanceId: this.instanceId,
          receiverContext, sourceEventId: item.eventId, onFailure: error => this.handleFailure(error) }),
          threadId: route.threadId, turn: null };
        route.operation = operation;
      }
      route.turnRetried = false;
      route.nativeError = null;
      route.upstream = null;
      // A follow-up's source already replied in an earlier turn: only newer replies count for it.
      const replies = outputs => (outputs.items ?? []).filter(output => output.counts_as_reply === true).length;
      const repliedBefore = followup ? replies(await readOutputs()) : 0;
      let inputThread = route.threadId;
      const inputGeneration = route.binding.workspace?.generation;
      const inputPermissionEpoch = route.permissionEpoch ?? 0;
      const work = this.workSync.enabled ? this.workFor(route) : null;
      let planBefore = work?.planObservations;
      onUserSteer = observedBeforeSteer => {
        route.planResume = false;
        if (work && route.work === work && Number.isSafeInteger(observedBeforeSteer)) {
          planBefore = Math.max(planBefore ?? 0, observedBeforeSteer);
        }
      };
      const canContinue = () => !sourceStopped && this.current(route) && route.threadId === inputThread
        && route.binding.workspace?.generation === inputGeneration;
      const baseMemoriedInput = await this.withLocalMemory(route, text);
      const memoriedInput = unifiedExtPrefix ? `${unifiedExtPrefix}\n\n${baseMemoriedInput}` : baseMemoriedInput;
      if (!canContinue()) throw Object.assign(fault('PARTICIPATION_STALE'), { nativeInputNotSubmitted: true, retryable: true });
      const turnActionId = actionIdOf(item.eventId);
      const turnBranchId = this.branchId(route) ?? route.binding.workspace?.branch_id ?? null;
      if (this.extensions.unifiedEnabled) {
        const catalogVersions = Object.fromEntries(
          this.extensions.enabledCatalogMetadata()
            .filter(entry => typeof entry.definition_version === 'string' && entry.definition_version)
            .map(entry => [`${entry.kind}:${entry.id}`, entry.definition_version]),
        );
        await writeExtensionTurnStamp(this.store.dir, {
          projectId: id,
          membershipId: route.binding.membershipId,
          branchId: turnBranchId,
          generation: inputGeneration ?? 0,
          actionId: turnActionId,
          catalogVersions,
        });
      }
      let result;
      try {
        result = await prompt(memoriedInput, inputThread, inputGeneration);
      } finally {
        if (this.extensions.unifiedEnabled) {
          await clearExtensionTurnStamp(this.store.dir, {
            projectId: id,
            membershipId: route.binding.membershipId,
            branchId: turnBranchId,
          });
        }
      }
      if (!canContinue() && result.status !== 'completed') throw fault('OUTPUT_RECONCILIATION_CANCELLED');
      let followedUp = false;
      if (this.extensions.unifiedEnabled && !permissionDenied && ['completed', 'interrupted'].includes(result.status) && canContinue()) {
        const activationRequests = await consumeExtensionActivationRequests(this.store.dir, {
          projectId: id,
          membershipId: route.binding.membershipId,
          branchId: turnBranchId,
          generation: inputGeneration ?? 0,
          actionId: turnActionId,
        });
        if (activationRequests.length > 0 && !steerMayHaveSubmitted && this.leaseValid() && !route.frozen
          && this.workspaceReady(route) && this.nativePermissionAuthorized(route)
          && !route.waiting.size && !this.queueCounts(route).queued
          && (route.permissionEpoch ?? 0) === inputPermissionEpoch && sameRunningModel()) {
          if (operation) {
            if (route.operation === operation) route.operation = null;
            const approval = operation.approval;
            operation = null;
            await approval.close(result.status === 'completed' ? 'completed' : 'cancelled');
          }
          const activated = await this.prepareUnifiedExtensionsForTurn(route, route.threadId,
            { extension_mentions: activationRequests }, { isFollowup: false });
          inputThread = activated.threadId;
          if (route.currentSource) route.currentSource.threadId = inputThread;
          followedUp = true;
          this.log.info('on-demand-extension-continuation', { eventId: item.eventId, count: activationRequests.length });
          const continuationText = `${activated.promptPrefix ?? '[按需扩展核验已完成]'}\n\n`
            + '继续处理刚才的请求。以上是你请求按需加载的扩展核验结果；请先核对已有进展，不要重复已执行的操作或已发出的消息，直接完成剩余步骤。';
          result = await prompt(continuationText, inputThread, inputGeneration);
        }
      }
      if (!followup && work && route.work === work && work.planObservations > planBefore) route.planResume = false;
      const canRecoverReview = () => !steerMayHaveSubmitted && canContinue() && this.leaseValid()
        && !route.frozen && this.workspaceReady(route) && this.nativePermissionAuthorized(route)
        && !route.waiting.size && !this.queueCounts(route).queued
        && (route.permissionEpoch ?? 0) === inputPermissionEpoch
        && sameRunningModel();
      if (result.reviewCancelled && canRecoverReview()) {
        // The automatically refused command was never approved. Continue from the native history
        // once without replaying the user's input or carrying over the old grant.
        if (operation) {
          if (route.operation === operation) route.operation = null;
          const approval = operation.approval;
          operation = null;
          await approval.close('cancelled');
        }
        if (canRecoverReview()) {
          followedUp = true;
          this.log.info('approval-review-continuation', { eventId: item.eventId, reason: result.reviewCancelled });
          const guidance = result.reviewCancelled === 'too_long'
            ? '把剩余工作拆成更短、可单独审查的命令。'
            : '选择权限范围明确且可以审查的替代步骤。若必须依赖原请求，请说明阻塞。';
          result = await prompt('继续处理刚才的请求。上一个工具请求未获批执行。'
            + '先核对已有结果，不要重复已执行的步骤，也不要原样重发被拒的请求。' + guidance, inputThread, inputGeneration);
        }
      } else if (!permissionDenied && ['completed', 'interrupted'].includes(result.status)
        && work?.hasUnfinishedPlanSince(planBefore)) {
        // A granted approval or a steered-in message is part of normal progress. Up to
        // PLAN_CONTINUATION_BUDGET prompts while each one moves the plan.
        const canResumePlan = () => canContinue() && !permissionDenied && this.leaseValid() && route.work === work
          && work.hasUnfinishedPlanSince(planBefore) && ['completed', 'interrupted'].includes(result.status)
          && !route.waiting.size && sameRunningModel();
        let used = 0;
        let signature = null;
        while (canResumePlan() && planContinuationAllowed({ used, before: signature, after: work.planSignature })) {
          // Queued inputs go first; the plan is reconsidered once the route is idle again.
          if (this.queueCounts(route).queued) { route.planResume = true; this.log.info('plan-continuation-deferred', { eventId: item.eventId }); break; }
          const outputs = await readOutputs();
          if (hasInteractionOutput(outputs) || !canResumePlan()) break;
          if (operation) {
            const approval = operation.approval;
            if (route.operation === operation) route.operation = null;
            operation = null;
            await approval.close(result.status === 'completed' ? 'completed' : 'cancelled');
          }
          if (!canResumePlan()) break;
          followedUp = true;
          used++;
          signature = work.planSignature;
          this.log.info('unfinished-plan-continuation', { eventId: item.eventId, status: result.status, attempt: used });
          result = await prompt(PLAN_CONTINUATION_PROMPT, inputThread, inputGeneration);
        }
      }
      const retried = route.turnRetried === true || route.nativeError !== null;
      route.nativeError = null;
      route.upstream = null;
      if (['max_turn_requests', 'max_tokens'].includes(result.stopReason) && canContinue()
        && !permissionDenied && !this.queueCounts(route).queued && !route.waiting.size) {
        followedUp = true;
        result = await prompt('上一轮因达到单轮请求或输出上限而中断，工作还没有完成。先核对已经完成的操作和实际状态，再接着完成剩下的部分。'
          + '不要重复已执行的操作或已发出的回复，不要重试被拒绝的请求或扩大原有授权。完成后用 messages_send 公开已核实的结果或具体阻塞。', inputThread, inputGeneration);
      }
      const outputs = await readOutputs();
      let replied = replies(outputs) > repliedBefore;
      // Optional native thought projection (DSH): only a replied, non-follow-up turn
      // publishes it, under the source action and once per action id.
      if (result.thoughts && replied && !followup && !this.steeringReceipt(route) && this.current(route)) {
        await this.submitThoughts(route, item, result.thoughts);
      }
      if (!this.current(route)) return;
      // The model answered in its own session instead of the Hub: remind it once, in the same thread
      // and under the same action, so a reply it meant to give still reaches the chat.
      let nudged = false;
      const canReviewHandoff = () => canContinue() && this.leaseValid() && !route.waiting.size && !this.queueCounts(route).queued
        && sameRunningModel();
      const reviewHandoff = route.sourcePeerHandoff && !followedUp && !permissionDenied && canReviewHandoff();
      // Something was published early (e.g. "starting"), then work and an answer that never left the session.
      const afterSend = replied && !route.sourcePeerHandoff && result.answeredAfterSend === true;
      const remind = route.sourcePeerHandoff ? reviewHandoff : result.finalAnswer === true || afterSend;
      const canReviewSteers = () => canReviewHandoff() && !permissionDenied && !route.frozen && this.workspaceReady(route)
        && (route.permissionEpoch ?? 0) === inputPermissionEpoch && this.interactionEntries.turn_steering === true;
      const pending = steeringReplies.pending.length && result.status === 'completed' && canReviewSteers()
        ? await this.pendingSteerReplies(item, steeringReplies, outputs) : null;
      const reviewSteers = pending?.length > 0 && canReviewSteers();
      if (reviewSteers || (!sourceStopped && !steerMayHaveSubmitted && (!replied || afterSend)
        && result.status === 'completed' && remind && !hasInteractionOutput(outputs))) {
        if ((reviewSteers || reviewHandoff) && operation) {
          const approval = operation.approval;
          if (route.operation === operation) route.operation = null;
          operation = null;
          await approval.close('completed');
        }
        if (reviewSteers ? canReviewSteers() : !reviewHandoff || canReviewHandoff()) {
          nudged = true;
          const reminder = reviewHandoff ? peerHandoffReviewPrompt : unpublishedReplyPrompt;
          let reviewText;
          if (reviewSteers) {
            this.log.info('turn-steer-reply-review', { eventId: item.eventId, count: pending.length });
            reviewText = steeringReplies.reminder(pending, turnActionId, route.binding, true);
            reviewingSteers = true;
            steeringReplies.pending = [];
          } else {
            if (reviewHandoff) this.log.info('peer-handoff-review', { eventId: item.eventId });
            reviewText = reminder({ binding: route.binding, eventId: item.eventId, taskId: route.sourceTaskId,
              entries: this.interactionEntries, harnessKind: this.harness.kind, afterSend: !reviewHandoff && afterSend,
              message: route.sourceMessage ?? route.currentSource?.message });
          }
          result = await prompt(reviewText, inputThread, inputGeneration);
          replied = replies(await readOutputs()) > repliedBefore;
          if (!this.current(route)) return;
        }
      }
      if (sourceStopped && route.currentSource) route.currentSource.stopped = true;
      if (!followup) route.lastSource = route.currentSource;
      if (result.status === 'failed') this.backOff(route, 'internal');
      else if (result.status === 'completed') { route.failures = 0; route.retryAt = 0; route.error = route.protocolViolation === true ? 'protocol_violation' : null; }
      operationState = result.status === 'completed' ? 'completed' : result.status === 'interrupted' ? 'cancelled' : 'failed';
      const state = !sourceStopped && (result.status === 'completed'
          || replied && this.harness.interruptedTurnState === undefined && result.status === 'interrupted')
        ? 'completed'
        : !sourceStopped && result.status === 'failed' ? (this.harness.failedTurnState ?? 'unknown')
          : !sourceStopped && result.status === 'interrupted' ? (this.harness.interruptedTurnState ?? 'unknown')
            : 'unknown';
      if (!followup) await this.store.updateEvent(item.eventId, { state, reason: state === 'unknown' ? 'native_interrupted' : null });
      route.outcome = { event_id: item.eventId, action_id: actionIdOf(item.eventId),
        outcome: replied ? 'replied' : state === 'completed' ? 'no_public_reply' : 'unknown', at: new Date().toISOString() };
      this.log.info('turn-done', { eventId: item.eventId, outcome: route.outcome.outcome, status: result.status, retried: retried || route.turnRetried === true, nudged });
    } catch (error) {
      if (error?.nativeInputNotSubmitted === true && !nativeInputSubmitted) definitelyNotSubmitted = true;
      if (!this.current(route)) return;
      const submitted = delivered && !(error.nativeInputNotSubmitted === true && !nativeInputSubmitted);
      if (error?.nativeInputNotSubmitted === true && !nativeInputSubmitted) definitelyNotSubmitted = true;
      // A pre-submit failure may have prepared a new index without ever showing
      // it to the native model. The next attempt must not skip that index.
      if (!submitted) { route.memoryContextThread = null; route.memoryContextSignature = null; }
      const retryable = !submitted && (error.retryable === true || error.code === 'NETWORK');
      const beforeCutoff = !submitted && item.seq <= (route.binding.workspace?.history_after_event_seq ?? 0);
      // A participation context that will not refresh is backed off and finally failed, so the
      // route keeps its queue moving instead of reporting "responding" every second.
      const staleRetry = !followup && !submitted && !beforeCutoff && error.code === 'PARTICIPATION_STALE';
      if (staleRetry) await this.deferStale(route, item, error);
      else if (!followup) await this.store.updateEvent(item.eventId, { state: beforeCutoff ? 'skipped' : reconcilingOutputs && error.code !== 'OUTPUT_RECONCILIATION_CANCELLED' ? 'failed' : retryable ? 'queued' : submitted ? 'unknown' : 'failed', reason: safeCode(error) });
      // A request timeout backs off; the next poll moves on. Cleanup failures stay frozen.
      if (error.code === 'TIMEOUT') this.backOff(route, this.turnControls.enabled ? 'native_request_timeout' : 'internal');
      else if (error.code === 'CLEANUP_FAILED') {
        route.frozen = true;
        route.error = 'internal';
      }
      else if (['AUTH_REQUIRED', this.harness.codes.auth].includes(error.code)) {
        route.frozen = true;
        route.error = 'auth_required';
        await this.report(route).catch(() => {});
        this.stopForHarnessAuth(error);
      } else if (reconcilingOutputs && error.code !== 'OUTPUT_RECONCILIATION_CANCELLED') route.error = 'internal';
      else if (submitted && error.code !== 'OUTPUT_RECONCILIATION_CANCELLED') route.error = 'agent_exited';
      if (!staleRetry) this.log.warn('event-failed', { eventId: item.eventId, code: safeCode(error),
        ...(typeof error?.nativeStage === 'string' ? { stage: error.nativeStage } : {}),
        ...(Number.isSafeInteger(error?.nativeCode) ? { nativeCode: error.nativeCode } : {}),
        ...(error?.nativeReason === 'invalid_model_reasoning' ? { reason: error.nativeReason } : {}) });
      if (error.status === 401) await this.handleFailure(error);
      if (!reconcilingOutputs && [403, 404].includes(error.status)) await this.dropRoute(route);
    } finally {
      // A shutdown interrupts local work deliberately; it is not a failed operation.
      if (this.stopped && operationState === 'failed') operationState = 'cancelled';
      if (operation) {
        // Stop local use before waiting for the bridge and before advancing the
        // source event's cursor. Hub expiry remains authoritative if finish fails.
        if (route.operation === operation) route.operation = null;
        await operation.approval.close(operation.approval.blocked ? 'cancelled' : operationState);
      }
      route.executing = false;
      route.upstream = null;
      route.turnRetried = false;
      route.protocolViolation = false;
      route.nativeError = null;
      const stopped = sourceStopped || lastExecution?.stopRequested === true;
      if (stopped) {
        route.planResume = false;
        if (route.currentSource) route.currentSource.stopped = true;
        if (followup) followup.source.stopped = true;
      }
      if (lastExecution) this.turnControls.complete(route, lastExecution);
      route.followupActive = false;
      route.steerCancelledOperation = false;
      // A route that stopped being current must not pin the ACK watermark with an in_flight event.
      const unfinished = this.store.event(item.eventId);
      if (!followup && unfinished?.state === 'in_flight' && unfinished.attempts === sourceAttempt) {
        // A membership rebind can replace the route after the item was claimed but
        // before its native input was submitted. Keep it queued so a replacement
        // route can process it; marking it unknown would lose an input that never
        // reached the old native turn. Require positive evidence of "not submitted":
        // either the runtime acknowledges submissions (so a missing flag is proof)
        // or this attempt failed with an explicit nativeInputNotSubmitted marker.
        // An unrecorded flag on a runtime without that acknowledgement is ambiguous.
        const recorded = unfinished.nativeInputSubmitted === true || nativeInputSubmitted === true;
        const requeue = !recorded
          && (this.runtime.inputSubmissionNotifications === true || definitelyNotSubmitted);
        await this.store.updateEvent(item.eventId, requeue
          ? { state: 'queued', attempts: item.attempts, reason: 'route_changed' }
          : { state: 'unknown', reason: 'route_changed' });
      }
      await this.advance(id, this.store.lastReceivedSeq(id));
      await this.observeProgramInstance();
    }
  }

  async submitThoughts(route, item, thoughts) {
    if (!thoughts || !Number.isSafeInteger(thoughts.chunk_count) || thoughts.chunk_count < 1
      || typeof thoughts.text !== 'string' || thoughts.text.length === 0) return;
    const actionId = actionIdOf(item.eventId);
    let failure = null;
    // At most one retry: a 5xx may be transient; 403/409/413/422 will not change.
    for (let attempt = 0; attempt < 2; attempt += 1) {
      try {
        await this.hub.command(route.binding.project.project_id, 'receivers.thoughts', {
          membership_id: route.binding.membershipId, action_id: actionId,
          text: thoughts.text, chunk_count: thoughts.chunk_count, truncated: thoughts.truncated === true,
        }, `thk:${actionId}`);
        return;
      } catch (error) {
        if (error?.status === 401) throw error;
        failure = error;
        if ([403, 409, 413, 422].includes(error?.status)) break;
      }
    }
    this.log.warn('thoughts-dropped', { eventId: item.eventId, code: safeCode(failure), status: failure?.status ?? 0 });
  }

  /** Record the failure, keep the route usable, and wait before its next item (5 s doubling, at most 60 s). */
  backOff(route, code) {
    route.error = code;
    route.failures = (route.failures ?? 0) + 1;
    route.retryAt = performance.now() + Math.min(FAILURE_BACKOFF_MAX_MS, (this.config.poll.failureBackoffMs ?? FAILURE_BACKOFF_MS) * 2 ** (route.failures - 1));
  }

  async approval(request) {
    const route = [...this.routes.values()].find(item => item.threadId === request.threadId && this.current(item));
    const permissionEpoch = route?.permissionEpoch ?? 0;
    // A helper belongs to its native session, not whichever main action happens to be running now.
    // It cannot borrow a main operation grant, wait for a steer scope, or poison main plan continuation.
    if (typeof request.helperThreadId === 'string' && request.helperThreadId)
      return this.approvalRequest(request, route);
    if (route && (request.isCurrent?.() ?? true)) this.clearUpstreamRetry(route, { report: false });
    const scopeDeadline = performance.now() + STEER_SCOPE_WAIT_MS;
    while (!request.forcePrompt && route?.steering?.gate) {
      // A supplement was submitted to the native side and its new operation scope
      // is still confirming. Wait briefly so this first card can offer that scope;
      // an unconfirmed scope still permits a session-bound, single-use card.
      const remaining = scopeDeadline - performance.now();
      if (!this.current(route) || route.threadId !== request.threadId || !(request.isCurrent?.() ?? true)
        || this.abort.signal.aborted) {
        request.respond('cancel', { reason: this.abort.signal.aborted ? 'receiver_stopped' : 'native_request_expired' }); return;
      }
      if (remaining <= 0) break;
      const timer = new AbortController();
      let outcome;
      try {
        outcome = await Promise.race([route.steering.gate,
          delay(remaining, 'timeout', { signal: AbortSignal.any([this.abort.signal, timer.signal]) }).catch(() => 'cancelled')]);
      } finally { timer.abort(); }
      if (this.abort.signal.aborted) { request.respond('cancel', { reason: 'receiver_stopped' }); return; }
      if (['timeout', 'cancelled', 'rejected', 'unconfirmed'].includes(outcome)) break;
    }
    if ((route?.permissionEpoch ?? 0) !== permissionEpoch) {
      request.respond('cancel', { reason: 'permission_mode_changed' }); return;
    }
    const execution = this.turnControls.active.get(route);
    if (execution) {
      execution.permissionRequested = true;
      // Only a refused request (decline / cancel) holds back plan continuation; a granted one is progress.
      const respond = request.respond;
      request.respond = (decision, details) => {
        const written = respond.call(request, decision, details);
        if (written && !['accept', 'acceptForSession'].includes(decision)) {
          execution.permissionDenied = true;
          // A user's refusal, timeout or invalidated scope must not be bypassed by a
          // different request that happened to exceed the review limit in this turn.
          if (!['review_too_long', 'review_unavailable'].includes(details?.reason)) execution.reviewRecoveryBlocked = true;
        }
        return written;
      };
    }
    const operation = request.forcePrompt ? null : route?.operation;
    if (!operation) return this.approvalRequest(request, route);
    const turn = operation.turn;
    // Owner/waiter serialization means concurrently emitted native requests see
    // the first card's result before deciding whether another card is necessary.
    return operation.approval.enqueue({
      isCurrent: () => this.current(route) && route.operation === operation && operation.turn === turn,
      cancel: () => request.respond('cancel'),
    }, () => this.approvalRequest(request, route, operation, turn));
  }

  nativePermissionAuthorized(route) {
    return (route?.binding?.permissions ?? []).includes('runs.execute')
      || this.harness.nativePermissionWithoutRunsExecute === true;
  }

  async approvalRequest(request, route, operation = null, turn = null) {
    const permissionEpoch = route?.permissionEpoch ?? 0;
    // Native ask rules represent an explicit human-prompt policy, even when a
    // previous command in this operation already received a reusable grant.
    if (request.forcePrompt) { operation = null; turn = null; }
    // An elapsed operation lifetime cannot cover this command. Keep the native
    // request pending and ask for a fresh, single-use decision in the same session.
    if (operation?.approval.expired) { operation = null; turn = null; }
    if (!route || this.turnControls.active.get(route)?.stopRequested || !this.nativePermissionAuthorized(route) || !this.leaseValid()) {
      request.respond('cancel', { reason: this.turnControls.active.get(route)?.stopRequested ? 'user_stop'
        : !this.leaseValid() ? 'lease_expired' : !route ? 'session_unavailable' : 'permission_revoked' });
      return;
    }
    const id = route.binding.project.project_id;
    const receiverContext = this.approvalScopes ? this.approvalContext(route, request.threadId) : null;
    const grant = operation?.approval;
    if (this.approvalScopes && !receiverContext) {
      this.log.warn('approval-scope-unavailable', {
        kind: request.kind === 'file_change' ? 'file_change' : 'command', reason: 'session_unavailable',
      });
      request.respond('cancel', { reason: 'session_unavailable' }); return;
    }
    if (operation && turn && typeof request.turnId === 'string') {
      if (!turn.id || (turn.rebind === true && turn.id !== request.turnId)) {
        turn.id = request.turnId;
        if (turn.rebind === true) delete turn.rebind;
      }
    }
    const invalidReason = () => {
      if ((route.permissionEpoch ?? 0) !== permissionEpoch) return 'permission_mode_changed';
      if (this.stopped || this.abort.signal.aborted) return 'receiver_stopped';
      if (!this.current(route) || route.threadId !== request.threadId) return 'session_changed';
      if (this.turnControls.active.get(route)?.stopRequested) return 'user_stop';
      if (!this.leaseValid()) return 'lease_expired';
      if (!this.nativePermissionAuthorized(route)) return 'permission_revoked';
      if (!(request.isCurrent?.() ?? true)) return 'native_request_expired';
      if (receiverContext && JSON.stringify(this.approvalContext(route, request.threadId)) !== JSON.stringify(receiverContext)) return 'session_changed';
      if (operation && !(this.operationApprovals && route.operation === operation && !grant.ended && !grant.blocked
        && operation.threadId === request.threadId && operation.turn === turn && typeof request.turnId === 'string'
        && turn?.id === request.turnId && JSON.stringify(receiverContext) === JSON.stringify(grant.receiverContext))) return 'operation_changed';
      return null;
    };
    const stillCurrent = () => invalidReason() === null;
    const cancelRequest = reason => request.respond('cancel', { reason: reason ?? invalidReason() ?? 'approval_cancelled' });
    if (!stillCurrent()) { cancelRequest(); return; }
    const decline = reason => stillCurrent() && request.decisions?.includes('decline') !== false
      && request.respond('decline', { reason: reason ?? 'permission_denied' }) === true;
    // DSH's ordinary native tool calls carry no reviewable command. The descriptor opts in to a
    // one-time card with a synthetic, stable fingerprint instead of silently refusing the request.
    if (!request.review && this.harness.allowUnreviewedApproval === true && request.decisions?.includes('accept') !== false) {
      request.review = { summary: request.description || msg(`${this.harness.name} 原生工具请求`, `${this.harness.name} native tool request`), scope: null, parametersSummary: null,
        fingerprint: createHash('sha256').update(JSON.stringify({ threadId: request.threadId, turnId: request.turnId ?? null,
          nativeRef: request.nativeRef ?? null, kind: request.kind ?? null })).digest('hex') };
    }
    if (!request.review || request.review.tooLong) {
      const declined = decline(request.review?.tooLong ? 'review_too_long' : 'review_unavailable');
      const tooLong = request.review?.tooLong;
      const reason = tooLong ? 'too_long' : request.reviewUnavailable ?? 'unavailable';
      const execution = this.turnControls.active.get(route);
      const cancelled = !declined && cancelRequest(tooLong ? 'review_too_long' : 'review_unavailable') === true;
      if ((cancelled || declined && tooLong) && execution) execution.reviewCancelled = reason;
      const decision = declined ? 'decline' : cancelled ? 'cancel' : 'not_sent';
      if (tooLong) this.log.warn('approval-review-too-long', {
        field: tooLong === 'scope' ? 'action.scope' : 'action.summary', decision,
      });
      else this.log.warn('approval-review-unavailable', {
        kind: request.kind === 'file_change' ? 'file_change' : 'command', reason, decision,
      });
      return;
    }
    if (request.decisions?.includes('accept') === false) { cancelRequest('review_unavailable'); return; }
    const fingerprint = request.review.fingerprint;
    if (!/^[a-f0-9]{32,64}$/.test(fingerprint)) { cancelRequest('review_unavailable'); return; }
    const action = { tool: request.kind === 'command' ? 'command' : 'file_change', summary: request.review.summary,
      scope: request.review.scope ?? null, parameters_summary: request.review.parametersSummary ?? null, fingerprint };
    const operationOption = operation && request.kind === 'command' && request.decisions?.includes('accept')
      ? grant.option(fingerprint, { displayMetadata: this.displayMetadata })
      : null;
    const use = () => grant.use({ action, isCurrent: stillCurrent,
      approve: () => request.respond('accept'), cancel: () => cancelRequest(), declineValidation: () => decline('approval_validation_failed'),
      requestFreshApproval: () => this.approvalRequest(request, route) });
    if (grant?.interactionId) {
      if (!operationOption) { cancelRequest('operation_changed'); return; }
      await use();
      return;
    }
    const sessionScopeText = typeof request.review.sessionScope === 'string' && request.review.sessionScope.length > 0 && request.review.sessionScope.length <= 1000
      ? request.review.sessionScope
      : null;
    const sessionScopeCommand = typeof request.review.sessionScopeCommand === 'string' && request.review.sessionScopeCommand.length > 0 && request.review.sessionScopeCommand.length <= 256
      ? request.review.sessionScopeCommand
      : null;
    const sessionOption = !request.forcePrompt && this.harness.nativeSessionApproval !== false && receiverContext && request.kind === 'command'
      && request.decisions?.includes('acceptForSession')
      ? { option_id: 'native-session', label: msg('本会话内记住批准', 'Remember in this session'), scope: 'native_session',
        // A runtime that can state the exact native rule says so; otherwise the harness decides the match.
        description: sessionScopeText ?? msg(
          `仅此原生会话缓存的同类请求，由 ${this.harness.name} 判断匹配范围；不是允许所有操作。新开会话或接收端重启会重置原生上下文，聊天历史保留。`,
          `Cached only for matching requests in this native session (${this.harness.name} determines the match scope; does not allow all actions). Starting a new session or a receiver restart resets native context while preserving chat history.`,
        ),
        ...(this.displayMetadata
          ? (sessionScopeCommand
              ? { description_key: 'claude_exact_bash', description_detail: sessionScopeCommand }
              : sessionScopeText ? {} : { description_key: 'native_session_generic', description_detail: this.harness.name })
          : {}),
        fingerprint: createHash('sha256').update(JSON.stringify({ fingerprint, receiverContext, decision: 'acceptForSession' })).digest('hex') }
      : null;
    const contextFields = receiverContext ? { receiver_context: receiverContext } : {};
    const approvalOptions = [operationOption, sessionOption].filter(Boolean);
    const cardAction = this.displayMetadata ? {
      ...action,
      title_harness: this.harness.name,
      approval_body: {
        ...(typeof request.helperThreadId === 'string' && request.helperThreadId ? { is_background_subagent: true } : {}),
        ...(request.forcePrompt ? { force_prompt: true } : {}),
        ...(!request.review.description ? { missing_description: true } : {}),
        approval_mode: operationOption ? 'operation'
          : route.steerCancelledOperation ? 'steer_cancelled'
            : sessionOption ? 'native_session' : 'once_only',
        harness_name: this.harness.name,
      },
    } : action;
    const key = suffix => receiverContext ? `rcv:${this.instanceId}:${suffix}` : suffix;
    const cardSourceEventId = this.activityAttributions && receiverContext
      ? (request.helperThreadId ? route.work?.backgroundSource(request.activityTaskId ?? request.helperThreadId)
        : activitySourceFor(route, request.threadId, request.turnId))
      : null;
    let cancelled = false;
    let cancellationReason = null;
    const cancel = reason => { cancelled = true; cancellationReason = reason ?? invalidReason() ?? 'approval_cancelled'; cancelRequest(cancellationReason); };
    route.cancelApprovals ??= new Set();
    route.cancelApprovals.add(cancel);
    let cardId;
    let answered = false;
    try {
      const result = await this.hub.command(id, 'interactions.create', {
        kind: 'tool_approval', title: msg(`${this.harness.name} 工具审批`, `${this.harness.name} tool approval`),
        body: [typeof request.helperThreadId === 'string' && request.helperThreadId
          ? msg('后台子代理正在请求工具审批。此请求按当前原生会话处理，不继承主回合的操作授权。', 'A background subagent requested tool approval. Handled in the current native session without inheriting main-turn operation grants.') : null,
          request.forcePrompt ? msg('原生权限规则要求人工确认；已有操作授权不适用于此请求，只能批准这一次。', 'Native permission rules require manual confirmation; existing operation grants do not apply, so only this request can be approved once.') : null,
          request.review.description || msg(`${this.harness.name} 未提供可展示的审批说明，可展开查看命令。`, `${this.harness.name} provided no summary; expand details to inspect the command.`),
          operationOption ? msg('可批准本次操作中的后续命令，也可仅批准这一次。操作授权不跨消息或会话。', 'You can approve subsequent commands for this turn or allow this request once. Operation grants never cross messages or sessions.')
            : route.steerCancelledOperation ? msg('插入的新消息已结束此前的操作授权；新的操作范围尚未建立，本条请求只能单独批准，后续命令可在新的操作范围内重新选择。', 'A steering message ended the prior operation grant; a new scope is not open yet, so only this request can be approved individually.')
              : sessionOption ? msg('可批准这一次，或在原生会话范围内记住批准。', 'Approve this request once, or remember approval for this native session.')
                : msg('仅批准这次原生操作；原生端未提供已验证的会话范围选项。', 'Approve this native operation once; no verified session-scope option was provided.')].filter(Boolean).join('\n\n'),
        ...contextFields, ...(operationOption ? { operation_context: grant.context } : {}),
        ...(cardSourceEventId ? { activity_source_event_id: cardSourceEventId } : {}),
        ...(approvalOptions.length ? { approval_options: approvalOptions } : {}),
        membership_id: route.binding.membershipId, native_ref: `${this.harness.kind}:${fingerprint}`, expires_in_seconds: 600,
        action: cardAction,
      }, receiverContext ? key(this.harness.approvalKeyPrefix ? `${this.harness.approvalKeyPrefix}-${fingerprint}` : `approval:${fingerprint}`)
        : `${this.harness.kind}-perm-${this.instanceId}-${fingerprint}`);
      cardId = (result.data ?? result).interaction_id;
      if (!UUID.test(cardId)) throw fault('INVALID_CARD');
      this.interactionRoutes.set(cardId, this.routeKey(route));
      route.waiting.add(cardId);
      await this.report(route);
      const deadline = performance.now() + this.config.poll.permissionTimeoutMs;
      while (!cancelled && stillCurrent() && performance.now() < deadline) {
        const view = await this.hub.get(`/api/v1/projects/${id}/interactions/${cardId}`);
        if (view.state === 'answered' && ['approve', 'reject'].includes(view.response?.decision)) {
          answered = true;
          await this.delivery(id, cardId, 'received', receiverContext);
          const selected = view.response.approval_option_id;
          const approved = view.response.decision === 'approve';
          const knownChoice = selected == null || (approved && (sessionOption?.option_id === selected || operationOption?.option_id === selected));
          let valid = stillCurrent() && !cancelled && knownChoice;
          if (valid && approved && operationOption && operationOption.option_id === selected) {
            grant.interactionId = cardId;
            grant.expiresAt = view.operation?.expires_at ?? null;
            const written = await use();
            await this.delivery(id, cardId, written ? 'applied' : 'unknown', receiverContext);
            return;
          }
          if (valid && selected === sessionOption?.option_id && selected != null) {
            // Persist before returning the native session decision: a crash between
            // storage and the response may reset unnecessarily, never inherit it.
            const saved = this.store.binding(this.routeKey(route));
            valid = saved?.sessionId === request.threadId;
            if (valid) {
              await this.store.setBinding(this.routeKey(route), { ...saved, sessionApproval: true });
              // A thread holding a native session approval is never resumed (§10.2 unsupported).
              await this.rememberBranchThread(route, request.threadId);
            }
            valid = valid && stillCurrent() && !cancelled;
          }
          const decision = approved ? (selected == null ? 'accept' : 'acceptForSession')
            : (request.decisions?.includes('decline') === false ? 'cancel' : 'decline');
          const written = valid ? request.respond(decision, { reason: approved ? 'approved' : 'user_rejected' }) : cancelRequest();
          if (grant && (!approved || !valid)) grant.blocked = true;
          await this.delivery(id, cardId, valid && written ? 'applied' : 'unknown', receiverContext);
          return;
        }
        if (view.state !== 'pending') { cancellationReason = 'approval_closed'; break; }
        await delay(250, undefined, { signal: this.abort.signal });
      }
      // Unanswered card: decline when offered, so the turn goes on and can say it is blocked;
      // cancel would interrupt the whole turn.
      cancellationReason ??= invalidReason() ?? 'approval_timeout';
      if (cancelled || !decline(cancellationReason)) cancelRequest(cancellationReason);
      if (grant) grant.blocked = true;
    } catch (error) {
      cancellationReason = isApprovalValidationError(error) ? 'approval_validation_failed' : 'approval_failed';
      if (cardId || !isApprovalValidationError(error) || cancelled || !decline(cancellationReason)) {
        cancelRequest(cancellationReason);
        if (grant) grant.blocked = true;
      }
      if (answered && cardId) await this.delivery(id, cardId, 'unknown', receiverContext).catch(() => {});
      await this.handleFailure(error);
    } finally {
      route.cancelApprovals.delete(cancel);
      route.waiting.delete(cardId);
      if (cardId && !answered) {
        try {
          const view = await this.hub.get(`/api/v1/projects/${id}/interactions/${cardId}`);
          if (view.state === 'pending') await this.hub.command(id, 'interactions.withdraw',
            { interaction_id: cardId, expected_version: view.version,
              reason: approvalReasonText(cancellationReason ?? invalidReason()) ?? msg('原生请求已不再等待处理。', 'Native request no longer pending.'), ...contextFields }, key(`${this.harness.kind}-withdraw-${cardId}`));
        } catch { /* closed/revoked cards cannot authorize anything */ }
      }
      if (this.current(route)) await this.report(route).catch(() => {});
    }
  }

  /** A fresh grant bound to the still-delivered source action, never the old scope. */
  newOperation(route, source, threadId) {
    if (!this.operationApprovals || !source || !UUID.test(source.eventId)) return null;
    const receiverContext = this.approvalContext(route, threadId);
    if (!receiverContext) return null;
    return { approval: new OperationApproval({ hub: this.hub, projectId: route.binding.project.project_id,
      instanceId: this.instanceId, receiverContext, sourceEventId: source.eventId,
      onFailure: error => this.handleFailure(error) }), threadId, turn: { id: null } };
  }

  approvalContext(route, threadId) {
    const workspace = route.binding.workspace;
    if (route.threadId !== threadId || route.workspace?.receipt?.state !== 'ready' || route.workspaceApplying
      || !Number.isSafeInteger(workspace?.generation) || workspace.generation < 0) return null;
    return { receiver_instance_id: this.instanceId, session_generation: workspace.generation,
      session_request_id: workspace.request_id ?? null, native_session_ref: threadId,
      ...(this.branchId(route) ? { branch_id: this.branchId(route) } : {}) };
  }

  async delivery(id, cardId, state, receiverContext = null) {
    const key = receiverContext ? `rcv:${this.instanceId}:${this.harness.kind}-delivery-${cardId}-${state}` : `${this.harness.kind}-delivery-${cardId}-${state}`;
    await this.hub.command(id, 'interactions.delivery', { interaction_id: cardId, state,
      ...(receiverContext ? { receiver_context: receiverContext } : {}) }, key);
  }

  stop() {
    this.stopping ??= this.shutdown();
    return this.stopping;
  }

  async shutdown() {
    this.stopped = true;
    this.endpointProfileSync.configure(false, null);
    await this.cloneSupervisor?.stop();
    await this.cloneSupervisorTask;
    this.runtime.beginShutdown?.();
    this.runtime.configureLiveActivity?.({ enabled: false });
    for (const route of this.routes.values()) route.liveActivity?.finish('unknown');
    this.quotaSync.configure(false, this.store.hubInstanceId, this.instanceId);
    this.workSync.configure(false);
    this.runtime.configureBackgroundTaskResults?.(false);
    // The work logs stay on disk for the next start, which resumes the same threads.
    await this.workStore.close();
    this.costSync.configure(false, this.store.hubInstanceId, this.instanceId);
    this.usageSync.configure(false, this.store.hubInstanceId, this.instanceId);
    this.abort.abort();
    await this.workspaceSubscription?.stop();
    for (const timer of this.timers) clearTimeout(timer);
    this.timers.clear();
    let failed = false;
    try {
      const closed = await Promise.allSettled([...this.routes.values()].map(route => this.closeRoute(route)));
      for (const result of closed) {
        if (result.status !== 'rejected') continue;
        failed = true;
        this.log.warn('shutdown-cleanup-failed', { phase: 'thread_close', code: safeCode(result.reason) });
      }
      await this.runtime.stop();
    } catch (error) {
      failed = true;
      this.log.warn('shutdown-cleanup-failed', { phase: 'native_stop', code: safeCode(error) });
    }
    // In-flight completions must settle before the instance relinquishes its lease.
    await Promise.allSettled([...this.tasks]);
    await this.reportChain;
    const id = this.routes.values().next().value?.binding.project.project_id ?? this.lastProjectId
      ?? (Number.isFinite(this.leaseAt) ? '00000000-0000-0000-0000-000000000000' : null);
    if (id && this.store.installationId) {
      // The request-abort signal cancelled intake. Release has a separate short
      // deadline so it can still be sent after the normal client was cancelled.
      const releaseHub = this.hub instanceof HubClient ? new HubClient({ baseUrl: this.config.hub.baseUrl,
        token: this.config.hub.token, signal: AbortSignal.timeout(5000), backoffMs: [1] }) : this.hub;
      if (releaseHub !== this.hub) await releaseHub.loadContractVersion().catch(() => {});
      await releaseHub.command(id, 'receivers.release', { installation_id: this.store.installationId, receiver_instance_id: this.instanceId },
        `rcv:${this.instanceId.replaceAll('-', '')}:release`).catch(() => {});
    }
    if (this.lockFile) {
      const holder = (await readFile(this.lockFile, 'utf8').catch(() => '')).trim();
      if (holder === String(process.pid)) {
        await unlink(this.pidFile).catch(() => {});
        await unlink(this.lockFile).catch(() => {});
      }
    }
    await this.maintenanceObserveChain.catch(() => {});
    if (this.maintenanceManager && !failed) await this.maintenanceManager.releaseInstance(this.instanceId).catch(() => {});
    this.log.info('connector-stopped', { failed });
    return failed ? 1 : 0;
  }
}

export async function createConnector({ config, log, hub, store, onAuthFailed, onHarnessAuthFailed, runtime, maintenanceManager }) {
  // Resolve definition_versions (a Skill's digest needs its directory) before any native
  // runtime builds a catalog; an unversioned local Skill would otherwise be unconfirmed.
  config.extensions = await loadExtensionDefinitions(config.extensions ?? []);
  const instance = new Connector({ config, log, hub, store: store ?? await Store.open(config.stateDir),
    onAuthFailed, onHarnessAuthFailed, runtime, maintenanceManager });
  try { return await instance.start(); }
  catch (error) {
    // A receiver that could not start (signed out, Hub rejected a report, Harness missing) never tried
    // this generation's native session: report the transient route error only. A failed workspace
    // receipt is terminal on the Hub and would need a manual new session after the fix (user, 2026-11-07:
    // “那类似情况先不上报吧”); the generation stays pending and is applied once the receiver starts.
    for (const route of instance.routes.values()) {
      route.error = ['AUTH_REQUIRED', instance.harness.codes.auth].includes(error.code) ? 'auth_required' : 'agent_start_failed';
      await instance.report(route).catch(() => {});
    }
    await instance.stop();
    if (error.status === 401) throw Object.assign(fault('AUTH_REQUIRED'), { status: 401 });
    throw error;
  }
}
