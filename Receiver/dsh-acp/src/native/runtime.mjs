// DeepSeek Harness native adapter for the shared Hub connector.
import { dshInventoryHasTool } from '../../../common/tool-help.mjs';
import { dshInventoryMatchesModelSurface, modelMcpSurfaceEnabled, resolveHubMcpUrl } from '../../../common/hub-mcp.mjs';
//
// Hub orchestration (discovery, leases, inbox/ACK, queue, reports, action outputs and the
// approval card lifecycle) lives in ../../../common/connector.mjs. This file owns only native
// ACP state: a private process/home per controlled route, sessions, prompts, cancellation,
// permission RPCs, work/usage projections and plan progress.
import { createHash, randomUUID } from 'node:crypto';
import { NATIVE_STANDBY_MS } from '../../../common/native-command.mjs';
import { EventEmitter } from 'node:events';
import { realpath, rm, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { performance } from 'node:perf_hooks';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { AcpProcess } from '../acp/process.mjs';
import { DshExtensions, supportsDshExtensions, sessionExtensionHome } from '../acp/extensions.mjs';
import { verifyDshNativeCompatibility } from '../acp/compatibility.mjs';
import { preparePermissionProfile } from '../acp/permission-profile.mjs';
import { subagentModelSelectionPatch } from '../acp/subagent-model-selection.mjs';
import { supportsPlanProgress } from '../acp/plan-progress.mjs';
import { parseBackgroundJob, supportsNativeBackgroundCommands, supportsNativeSubagents } from '../background-jobs.mjs';
import { commandApprovalDescription, commandReview, dshInstallationVersion, KNOWN_DSH_VERSIONS, resolveDshPlugin } from '../command-review.mjs';
import { applySessionSettings } from '../session-settings.mjs';
import { cacheCoversTurn, costCounters, readProjectionCache, sessionCounters, statsDelta, turnCostCounters, turnCounters } from '../session-cache.mjs';
import { fetchDeepSeekBalance } from '../quotas.mjs';
import { parseNativeModelValue } from '../model-provider.mjs';
import { listNativeModels } from '../native-models.mjs';
import { RouteRuntime, ThoughtBuffer, runtimeBlock, turnOutcome } from '../runtime.mjs';
import { recoverableTurnFailure } from '../upstream-recovery.mjs';
import { AcpWorkAdapter } from '../work-activity.mjs';
import { LiveWorkActivity, supportsLiveActivity } from '../live-activity.mjs';
import { ToolActivity } from '../tool-activity.mjs';
import { createAttachmentPermissionState, dshAttachmentServer, setAttachmentPermissionMode } from '../../../common/local-attachments.mjs';
import { acpResumeError } from '../../../common/branch-sessions.mjs';
import { confirmNativeCompletion } from '../../../common/turn-controls.mjs';
import { collectSecretValues } from '../../../common/secret-redaction.mjs';
import { acpPromptProgressKind, startPromptTiming, turnCheckpoint } from '../../../common/prompt-timing.mjs';

const CLIENT = { clientName: 'harnesshub-dsh-acp-connector', clientVersion: '0.3.0' };
const SLEEP = ms => new Promise(resolve => setTimeout(resolve, ms));
const USAGE_SETTLE_ATTEMPTS = 6;
const USAGE_SETTLE_MS = 40;
const fault = (code, message = code) => Object.assign(new Error(message), { code });
const extensionSignature = intent => JSON.stringify([intent?.catalog_version ?? null,
  [...(intent?.extension_ids ?? [])].sort().map(id => [id, intent.definition_versions?.[id] ?? null])]);

/**
 * peer.closed and proc.exited can both describe one native process exit. Run the
 * cleanup for that process instance exactly once, regardless of notification order.
 */
export function closeProcessOnce(proc, operation) {
  if (proc.closedHandled === true) return false;
  proc.closedHandled = true;
  operation();
  return true;
}

/** Shape of one turn's native output for the unpublished-reply reminder. */
function noteTurnOutput(turn, update) {
  const output = turn.output ??= { sends: 0, toolsAfterSend: 0, textAfterTool: false };
  if (update?.sessionUpdate === 'tool_call') {
    output.textAfterTool = false;
    if (/messages_send/.test(typeof update.title === 'string' ? update.title : '')) {
      output.sends += 1;
      output.toolsAfterSend = 0;
    } else if (output.sends > 0) output.toolsAfterSend += 1;
  } else if (update?.sessionUpdate === 'agent_message_chunk' && update.content?.type === 'text'
    && typeof update.content.text === 'string' && update.content.text.trim()) output.textAfterTool = true;
}

/** Native projection facts for the shared report, using DSH's own quality/source contract. */
export class DshInsights {
  #runtime = new RouteRuntime();
  #tools = new ToolActivity();
  #startedAt = new Date();
  #startedTick = performance.now();
  #outcome = 'unknown';
  #metadata = { model: null, modelProvider: null, reasoningEffort: null };
  #effectiveModel = null;
  #costUsage = null;
  #ledgerUsage = null;
  #nativeTurnId = null;
  #sampleId = null;
  #checkpoint = null;
  #fresh = false;

  constructor(options = {}) {
    this.#fresh = options.freshSession === true;
    if (this.#fresh) this.#tools.beginTurn();
  }

  setMetadata(data) {
    if (!data || typeof data !== 'object') return;
    if (data.initialUsage) this.setUsage(data.initialUsage);
    for (const key of ['model', 'modelProvider', 'reasoningEffort']) {
      if (data[key] !== undefined) this.#metadata[key] = data[key];
    }
    if (!Array.isArray(data.configOptions)) return;
    // ACP confirms these options on session/new, before the first turn. Report
    // them as configured immediately, without inventing turn or usage metrics.
    this.#runtime.applyConfigOptions(data.configOptions);
  }

  startTurn() {
    this.#checkpoint = null;
    this.#startedAt = new Date();
    this.#startedTick = performance.now();
    this.#outcome = 'unknown';
    this.#effectiveModel = null;
    this.#costUsage = null;
    this.#ledgerUsage = null;
    this.#nativeTurnId = null;
    this.#sampleId = randomUUID();
    this.#runtime.beginTurn();
    this.#runtime.markObserved();
  }

  setUsage(data = {}) {
    // A cache flush can advance tokenSeq without new output. Keep the original
    // sample and its clock until a new decode or a usable checkpoint replaces it.
    if (data.callSample) this.setCallThroughput(data.callSample);
    if (data.liveOutput != null && data.liveOutput > (this.#checkpoint?.output_tokens.value ?? -1)) {
      const checkpoint = turnCheckpoint(this.#startedTick, { value: data.liveOutput, quality: 'reported',
        source: 'dsh.session_projcache.tokenUsage.turn' }, 'main_loop_output', data.receivedTick);
      if (checkpoint) {
        this.#checkpoint = checkpoint;
        if (!data.callSample) this.setCallThroughput(null);
      }
    }
    if (data.usage !== undefined) this.#runtime.applyUsage(data.usage);
    if (data.sessionUsage !== undefined) this.#runtime.applySessionUsage(data.sessionUsage);
    if (data.turnUsage !== undefined) this.#runtime.applyTurnUsage(data.turnUsage);
    if (data.pressure !== undefined) this.#runtime.applyPressure(data.pressure);
    if (data.breakdown !== undefined) this.#runtime.applyContextBreakdown(data.breakdown);
    if (data.costUsage !== undefined) {
      this.#costUsage = data.costUsage;
      this.#runtime.turnCostUsage = data.costUsage;
    }
    if (data.sessionCostUsage !== undefined) this.#runtime.sessionCostUsage = data.sessionCostUsage;
    if (data.ledgerUsage !== undefined) this.#ledgerUsage = data.ledgerUsage;
    if (data.outcome !== undefined) this.#outcome = data.outcome;
    this.#runtime.markObserved();
  }

  setItem(data = {}) {
    if (data.tool) this.#tools.note(data.tool);
    else if (data.note) this.#tools.note(data.note);
    this.#runtime.markObserved();
  }

  beginNativeTurn({ turnId } = {}) {
    this.#nativeTurnId = typeof turnId === 'string' && turnId ? turnId : null;
    this.#tools.beginTurn();
    if (this.#fresh) {
      this.#runtime.markObserved();
      this.#fresh = false;
    }
  }
  finishNativeTurn(data = {}) {
    if (data.status) this.#outcome = data.status === 'interrupted' ? 'cancelled' : data.status;
    this.#tools.finishTurn();
  }
  invalidateMetrics() { this.#tools = new ToolActivity(); this.#runtime.clearTurnUsage(); this.#checkpoint = null; }
  resetSession() { this.#tools.reset(); this.#runtime.resetSession(); this.#costUsage = null; this.#ledgerUsage = null; this.#nativeTurnId = null; this.#sampleId = null; this.#effectiveModel = null; this.#checkpoint = null; }
  setRoutedModel(data = {}) { if (data.model) this.#effectiveModel = data.model; }

  endTurn({ outcome, sampleId } = {}) {
    this.#checkpoint = null;
    if (outcome) this.#outcome = outcome;
    // The shared connector also closes the turn; keep the opaque id the native turn set first.
    const id = sampleId ?? this.#sampleId ?? this.#runtime.turn?.sampleId ?? null;
    this.#runtime.recordTurn(this.#startedAt, new Date(), performance.now() - this.#startedTick, this.#outcome, id);
    this.#tools.finishTurn?.();
  }

  get costModelId() { return this.#effectiveModel ?? this.#metadata.model; }
  get costModelChanged() { return this.#effectiveModel !== null; }
  costCounters() {
    if (this.#costUsage) return this.#costUsage;
    const turn = this.#runtime.turnUsage;
    return turn ? { input: turn.input, output: turn.output, cached: turn.cached, written: turn.written ?? null }
      : { input: null, output: null, cached: null, written: null };
  }

  /**
   * The completed-turn sample for the Hub usage ledger. The model is the one this turn ran
   * with (a rerouted model keeps its id and has no provider); counters are the settled
   * per-turn delta, never the session total. `null` means the native cache could not prove
   * this turn's counters, and the shared layer records them as unknown rather than zero.
   */
  usageLedgerSample() {
    const model = this.#effectiveModel
      ? { provider: null, model_id: this.#effectiveModel }
      : this.#runtime.model?.id
        ? { provider: this.#runtime.model.provider ?? null, model_id: this.#runtime.model.id }
        : null;
    return {
      model,
      nativeTurnId: this.#nativeTurnId,
      occurredAt: this.#runtime.turn?.endedAt ?? null,
      turnDurationMs: this.#runtime.turn?.durationMs ?? null,
      outputThroughput: this.#runtime.turn?.sampleId && this.#runtime.turnUsage
        && Number.isSafeInteger(this.#runtime.turnUsage.output) && this.#runtime.turnUsage.output >= 0
        && Number.isSafeInteger(this.#runtime.turn.durationMs) && this.#runtime.turn.durationMs > 0
        ? { sample_id: this.#runtime.turn.sampleId, timing_basis: 'turn_wall', scope: 'turn',
            token_basis: 'main_loop_output',
            output_tokens: { value: this.#runtime.turnUsage.output, quality: 'reported', source: this.#runtime.turnUsage.source ?? 'dsh.session_projcache.tokenUsage.turn' },
            elapsed_ms: { value: this.#runtime.turn.durationMs, quality: 'reported', source: 'receiver.turn_wall' } }
        : null,
      counters: this.#ledgerUsage ? { ...this.#ledgerUsage } : null,
      costCounters: this.#ledgerUsage ? { ...this.#ledgerUsage } : null,
      costModelId: this.costModelId,
      costModelChanged: this.costModelChanged,
      source: 'dsh.session_projcache.tokenUsage.turn',
    };
  }

  setCallThroughput(sample) { this.#runtime.applyCallThroughput(sample); }

  block({ sessionUsage = false, runtimeV2 = false, costEstimates = false, outputThroughput = false, outputThroughputCall = false,
    outputThroughputCheckpoints = false } = {}) {
    const value = runtimeBlock(this.#runtime, { sessionUsage, runtimeV2,
      tools: runtimeV2 ? this.#tools.snapshot() : null, costEstimates, outputThroughput, outputThroughputCall });
    if (value && outputThroughput && outputThroughputCheckpoints && this.#checkpoint && !value.output_throughput)
      value.output_throughput = { ...this.#checkpoint };
    if (value && this.#effectiveModel) {
      value.model = { provider: null, id: this.#effectiveModel, display_name: this.#effectiveModel,
        basis: 'effective', source: 'dsh.model_rerouted' };
    }
    return value;
  }
}

/** ACP PromptCapabilities.image is an object, null/absent, or a tolerated boolean. */
export function acceptsImageCapability(value) {
  return value === true || (value !== null && value !== false && typeof value === 'object' && !Array.isArray(value));
}

export class DshNativeRuntime extends EventEmitter {
  constructor(options) {
    super();
    this.config = options;
    this.native = options;
    this.log = options.log ?? { info() {}, warn() {}, error() {} };
    this.options = { extensionEnvNames: Object.keys(options.extraEnv ?? {}), secretValues: Object.values(options.extraEnv ?? {}) };
    this.store = null;
    this.entries = {};
    this.globalProcess = null;
    this.globalPeer = null;
    this.agentInfo = null;
    this.protocolVersion = null;
    this.capabilities = null;
    this.acceptsImages = false;
    this.installationVersion = null;
    this.extensionsCompatible = false;
    this.scoped = new Map();
    this.standby = null;
    this.scopedRecoveries = new Map();
    this.idleTimers = new Map();
    this.retiring = new Map();
    this.opening = new Map();
    this.sessions = new Map();
    this.active = new Map();
    this.idle = new Map();
    this.promptTails = new Map();
    this.turns = new Map();
    this.work = new Map();
    this.toolActivity = new Map();
    this.insights = new Map();
    this.toolTitles = new Map();
    this.toolFingerprints = new Map();
    this.seenToolCalls = new Map();
    this.followedSecrets = new Set();
    this.stopped = false;
    this.recoveryAbort = new AbortController();
    this.globalRecovery = null;
    this.globalOpening = null;
    this.globalDead = [];
    this.restartAttempts = 0;
    this.connectedAt = 0;
    this.apiKey = null;
    // The shared core learns that an input started only from onInputSubmitted().
    this.inputSubmissionNotifications = true;
    this.promptTiming = true;
  }

  setStore(store) { this.store = store; }

  configureLiveActivity(options = {}) { this.live = { enabled: options.enabled === true, showThoughts: options.showThoughts ?? (() => false) }; }
  setEntries(entries) { this.entries = entries ?? {}; }

  attachWork(threadId, work, changed) {
    const session = this.sessions.get(threadId);
    if (!session) return;
    const entry = { log: work, changed, commandResults: new Set() };
    entry.adapter = new AcpWorkAdapter(work, { dsh: this.agentInfo?.name === 'deepseek-harness-acp',
      nativeHelperOperations: supportsNativeSubagents(this.installationVersion),
      onCommandSettled: id => this.#readBackgroundCommandResult(threadId, session, entry, id) });
    this.work.set(threadId, entry);
    // A resumed native session may have finished helpers while this receiver was gone.
    if (session.resumed) {
      const timer = setTimeout(() => void this.#restoreBackgroundJobs(threadId, entry), 50);
      timer.unref?.();
    }
  }

  async #restoreBackgroundJobs(threadId, entry) {
    if (!this.#backgroundWanted() || this.stopped) return;
    const session = this.sessions.get(threadId);
    if (!session) return;
    const current = () => !this.stopped && this.#backgroundWanted() && this.work.get(threadId) === entry && this.sessions.get(threadId) === session;
    const tasks = entry.log.snapshot().background_tasks ?? [];
    const ids = tasks.filter(task => ['running', 'unknown'].includes(task.status)).map(task => task.id);
    const jobs = ids.length ? await session.process.backgroundJobs(threadId, ids) : null;
    if (!current()) return;
    let changed = false;
    for (const job of jobs ?? []) changed = entry.adapter.applyBackgroundJob(job).changed || changed;
    if (changed) entry.changed?.({ urgent: true });
    for (const task of tasks) {
      if (!current()) return;
      if (task.kind === 'command') {
        const latest = entry.log.taskInfo(task.id, { includeCommandResult: true });
        if (['completed', 'failed', 'cancelled'].includes(latest?.status) && !latest.result) {
          await this.#readBackgroundCommandResult(threadId, session, entry, task.id);
        }
        continue;
      }
      if (task.kind !== 'subagent' || !entry.adapter.nativeHelperOperations || typeof session.process.subagentOperations !== 'function') continue;
      const operations = await session.process.subagentOperations(threadId, task.id);
      if (!current()) return;
      changed = false;
      for (const operation of operations ?? []) changed = entry.adapter.applyKnownSubagentOperation(task.id, operation) || changed;
      if (changed) entry.changed?.({});
    }
  }

  #readBackgroundCommandResult(threadId, session, entry, id) {
    const current = () => !this.stopped && this.#backgroundWanted() && this.work.get(threadId) === entry && this.sessions.get(threadId) === session;
    if (!current() || !supportsNativeBackgroundCommands(this.installationVersion) || typeof session.process.backgroundCommandResult !== 'function'
      || entry.commandResults.has(id)) return null;
    entry.commandResults.add(id);
    return Promise.resolve().then(() => session.process.backgroundCommandResult(threadId, id, { restore: session.resumed === true }))
      .catch(() => null).then(result => {
        if (!current()) return;
        if (entry.adapter.applyBackgroundCommandResult(result).changed) entry.changed?.({});
      }).finally(() => entry.commandResults.delete(id));
  }

  #secretValues() {
    return collectSecretValues({ values: [this.config.token, this.apiKey, ...this.followedSecrets, ...(this.config.customSecretValues ?? [])],
      envs: [process.env, this.config.extraEnv ?? {}] });
  }

  #resolveApiKey() {
    const value = this.config.extraEnv?.[this.config.apiKeyEnv] ?? process.env[this.config.apiKeyEnv];
    if (!value && this.config.apiKeyOptional) return undefined;
    if (!value) throw fault('AUTH_REQUIRED', `${this.config.apiKeyEnv} is not set.`);
    return value;
  }

  #mcpServers(route = {}, cwd = null, permissionMode = null, attachmentPermissionState = null, mcpSurface = 'legacy') {
    return [
      { type: 'http', name: 'HarnessHub', url: resolveHubMcpUrl(this.config.hubUrl, mcpSurface),
        headers: [{ name: 'Authorization', value: `Bearer ${this.config.token}` }] },
      dshAttachmentServer({
        baseUrl: this.config.hubUrl, token: this.config.token,
        projectId: route?.projectId, membershipId: route?.membershipId,
        workspace: cwd ?? this.config.workspace, stateDir: this.config.stateDir, cacheDir: this.config.cacheDir, permissionMode,
        permissionStatePath: attachmentPermissionState,
        routeContext: route?.localContext,
        readRoots: this.config.attachmentReadRoots ?? [],
        harnessRoots: [path.join(this.config.home, 'attachments')],
      }),
    ];
  }

  #cloneSessionExtensions(prepared, fingerprint = null) {
    return prepared ? { ...prepared, fingerprint, receipt: null } : null;
  }

  #canVerifyModelSurface(proc) {
    return this.extensionsSupported() && typeof proc?.inventory === 'function';
  }

  async #verifyModelSurface(proc, sessionId) {
    if (!proc || typeof proc.inventory !== 'function') return false;
    try {
      const inventory = await proc.inventory(sessionId);
      return dshInventoryMatchesModelSurface(inventory, 'HarnessHub');
    } catch (error) {
      if (error?.code === 'EXTENSIONS_UNCONFIRMED' || error?.code === 'PROCESS_IO_FAILED') return false;
      throw error;
    }
  }

  async start() {
    this.stopped = false;
    this.shuttingDown = false;
    if (this.recoveryAbort.signal.aborted) this.recoveryAbort = new AbortController();
    this.installationVersion = await dshInstallationVersion(this.config.executable);
    // Only this Windows package has been verified for close -> resume on the same ACP peer.
    // This is independent of the approval and controlled-extension version allowlists.
    this.keepSharedProcess = process.platform === 'win32' && this.installationVersion === '0.3.0-rc.4'
      && !process.env.HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID;
    this.apiKey = this.#resolveApiKey();
    this.extensionsCompatible = false;
    const eligible = Boolean(this.store) && supportsDshExtensions(this.installationVersion);
    // New DSH builds already initialize a real isolated ACP peer in the
    // compatibility probe. Controlled workspaces will open their own peer;
    // reserve the shared one for legacy sessions. A followed profile still
    // requires its startup credential/configuration check.
    const controlled = this.entries.receiver_extensions === true && this.entries.receiver_workspaces === true
      && !this.config.follow;
    let verified;
    if (eligible && !KNOWN_DSH_VERSIONS.has(this.installationVersion)) {
      verified = await verifyDshNativeCompatibility(this.config.executable, this.installationVersion,
        { readModes: controlled && this.#wantsModes(), stateDir: this.config.stateDir });
      this.log.info('dsh-native-compatibility-confirmed', { version: this.installationVersion });
    }
    if (this.stopped) throw fault('CONNECTOR_STOPPED');
    this.extensionsCompatible = eligible;
    this.permissionPatch = eligible ? await this.#preparePermissions() : null;
    if (this.stopped) throw fault('CONNECTOR_STOPPED');
    if (controlled && verified) this.#acceptInitialization(verified.initialized, verified.modes);
    else {
      await this.#connect();
      this.#scheduleIdle(null);
    }
    return { name: this.agentInfo?.name ?? 'DeepSeek Harness', version: this.agentInfo?.version ?? this.installationVersion };
  }

  async readNativeModelDefault() {
    if (this.config.model != null && this.config.reasoningEffort != null)
      return { model: this.config.model, reasoningEffort: this.config.reasoningEffort };
    // ACP exposes its current option only at session creation. Probe an isolated
    // temporary home (no real conversation, no native prompt or model invocation).
    const observed = await listNativeModels(this.config, { defaultsOnly: true, timeoutMs: 30000 }).catch(() => null);
    const model = this.config.model ?? observed?.model;
    return model ? { model, reasoningEffort: this.config.reasoningEffort ??
      (model === observed?.model ? observed?.reasoningEffort : null) ?? null } : null;
  }

  #wantsModes() {
    return this.entries.session_permission_modes === true || this.entries.turn_steering === true;
  }

  async #preparePermissions() {
    const permissionPatch = path.join(this.store.dir, 'native-permission.patch.yml');
    const plugin = fileURLToPath(new URL('../acp/extension-inventory.mjs', import.meta.url));
    const flush = fileURLToPath(new URL('../acp/projection-flush.mjs', import.meta.url));
    const stats = await resolveDshPlugin(this.config.executable, '@deepseek-ai/dsh-session-stats');
    const helperSelection = await subagentModelSelectionPatch({ executable: this.config.executable,
      version: this.installationVersion, models: this.config.models, model: this.config.model });
    // ACP constructs and resolves an Agent before the receiver can set a session
    // option. Seed the configured local default so a fresh session does not first
    // bootstrap the bundled provider. Native resume still owns the recorded selection.
    const model = this.installationVersion === '0.2.2-rc.5' ? parseNativeModelValue(this.config.model) : null;
    const acpDefaults = model ? [{ id: 'acp', config: { provider: model.provider, model: model.model_id } }] : [];
    await writeFile(permissionPatch, JSON.stringify([...helperSelection, ...acpDefaults, { insert: [
      { id: 'harnesshub-extension-inventory', name: plugin },
      { id: 'session-stats', name: stats ?? '@deepseek-ai/dsh-session-stats' },
      { id: 'harnesshub-projection-flush', name: flush },
    ] }]), { mode: 0o600 });
    return permissionPatch;
  }

  async #connect() {
    const permissionPatch = this.permissionPatch;
    const bootstrap = permissionPatch ? await preparePermissionProfile(this.config.home, { bootstrap: true }) : null;
    if (this.stopped || this.shuttingDown) throw fault('CONNECTOR_STOPPED');
    const proc = new AcpProcess({ ...this.config, ...(bootstrap ? { profile: bootstrap.profile } : {}), permissionPatch });
    try {
      const { peer } = await proc.start();
      this.globalProcess = proc;
      if (this.stopped || this.shuttingDown) throw fault('CONNECTOR_STOPPED');
      this.#learnSecrets(proc);
      const initialized = await proc.initialize(CLIENT);
      const modes = permissionPatch && this.#wantsModes() && initialized.agentInfo?.name === 'deepseek-harness-acp'
        && initialized.agentInfo?.version === '0.0.1' ? await proc.permissionCapabilities().catch(() => null) : null;
      if (this.stopped || this.shuttingDown) throw fault('CONNECTOR_STOPPED');
      this.#acceptInitialization(initialized, modes);
      this.globalPeer = peer;
      this.#watch(proc, peer, null);
      this.connectedAt = performance.now();
    } catch (error) {
      await proc.stop({ graceMs: 1000, termMs: 500, killMs: 500 }).catch(() => {});
      this.globalProcess = null;
      throw error;
    }
  }

  #acceptInitialization(initialized, modes) {
    if (initialized.agentCapabilities?.mcpCapabilities?.http !== true) throw fault('MCP_HTTP_UNSUPPORTED');
    this.capabilities = initialized.agentCapabilities;
    // ACP PromptCapabilities.image is an object ({}) or null/absent; tolerate an explicit
    // true/false too. `false` must stay unsupported, and null/absent is the documented "no".
    this.acceptsImages = acceptsImageCapability(this.capabilities?.promptCapabilities?.image);
    this.agentInfo = initialized.agentInfo ?? null;
    this.protocolVersion = initialized.protocolVersion ?? null;
    this.sessionPermissionModes = false;
    this.nativeTurnSteering = false;
    if (modes && this.agentInfo?.name === 'deepseek-harness-acp' && this.agentInfo?.version === '0.0.1') {
      this.sessionPermissionModes = Array.isArray(modes?.permission_modes)
        && ['workspace_write', 'full_access'].every(mode => modes.permission_modes.includes(mode));
      this.nativeTurnSteering = modes?.turn_steering === true;
    }
    this.log.info('acp-initialized', { protocolVersion: this.protocolVersion, agent: this.agentInfo,
      nativeTurnSteering: this.nativeTurnSteering, sessionPermissionModes: this.sessionPermissionModes });
  }

  #learnSecrets(proc) {
    const before = this.followedSecrets.size;
    for (const value of proc.followedSecrets ?? []) this.followedSecrets.add(value);
    if (this.followedSecrets.size !== before) this.log.debug?.('followed-secrets-updated', {});
  }

  #watch(proc, peer, projectId) {
    proc.on('activity', frame => this.#onLiveActivity(proc, frame));
    peer.on('noise', () => this.emit('protocol-noise', { projectId }));
    peer.on('notification', frame => this.#onNotification(frame, peer));
    peer.on('request', (frame, respond, request) => this.#onRequest(frame, respond, request, peer));
    peer.on('prompt-ended', ({ token, sessionId, reason }) => {
      const turn = this.#turnOf(sessionId);
      if (turn?.promptToken === token) this.#finishTurn(turn,
        reason === 'end_turn' ? 'completed' : reason === 'cancelled' ? 'interrupted' : 'failed');
    });
    const closed = () => this.#onClosed(proc, peer, projectId);
    peer.on('closed', closed);
    proc.exited.then(closed);
    return closed;
  }

  #onClosed(proc, peer, projectId) {
    // An idle shutdown has already detached this process. Late close events
    // must not schedule recovery or affect a replacement peer.
    if (this.stopped || this.shuttingDown || (projectId ? this.scoped.get(projectId)?.process !== proc
      : proc !== this.globalProcess)) return;
    // peer.closed and proc.exited can both fire for the same process; handle it once.
    if (!closeProcessOnce(proc, () => {})) return;
    const dead = [...this.sessions.values()].filter(session => session.peer === peer);
    this.#forgetIdlePeer(proc);
    for (const { sessionId } of dead) {
      this.sessions.delete(sessionId);
      this.active.delete(sessionId);
    }
    for (const { sessionId } of dead) {
      const entry = this.work.get(sessionId);
      if (entry?.log.markBackgroundUnconfirmed()) entry.changed?.({ urgent: true });
    }
    for (const turn of this.turns.values()) if (turn.peer === peer) this.#finishTurn(turn, 'failed');
    if (projectId) {
      const scoped = this.scoped.get(projectId);
      if (scoped && scoped.peer === peer) {
        scoped.restarting = true;
        if (!scoped.dead) scoped.dead = dead;
        scoped.route ??= dead[0]?.route ?? null;
        this.emit('scoped-closed', { projectId });
        const recovery = delay(1000, undefined, { signal: this.recoveryAbort.signal })
          .then(() => this.#recoverScoped(projectId, scoped))
          .catch(error => {
            if (this.stopped) return;
            this.log.warn('scoped-session-resume-failed', { projectId, code: error?.code ?? 'UNKNOWN' });
            for (const session of dead) if (!this.sessions.has(session.sessionId))
              this.emit('session-lost', { threadId: session.sessionId, projectId, code: acpResumeError(error) });
          })
          .finally(() => {
            for (const session of dead) if (this.scopedRecoveries.get(session.sessionId) === recovery)
              this.scopedRecoveries.delete(session.sessionId);
          });
        for (const session of dead) this.scopedRecoveries.set(session.sessionId, recovery);
        return;
      }
      return; // A removed scoped process was intentionally stopped or replaced.
    }
    if (!dead.length && !this.globalDead.length && !this.opening.has(null) && !this.globalRecovery) {
      this.#cancelIdle(null);
      this.#retire(null, proc);
      return;
    }
    this.globalDead.push(...dead);
    if (!this.globalRecovery) this.globalRecovery = this.#recoverGlobal().finally(() => {
      this.globalRecovery = null;
      this.#scheduleIdle(null);
    });
  }

  async #recoverGlobal() {
    if (this.connectedAt && performance.now() - this.connectedAt > 60000) this.restartAttempts = 0;
    this.emit('recovering', { threadIds: this.globalDead.map(session => session.sessionId) });
    while (!this.stopped) {
      const wait = Math.min(60000, 1000 * 2 ** Math.min(this.restartAttempts++, 16));
      this.log.warn('acp-restarting', { delayMs: wait });
      try { await delay(wait, undefined, { signal: this.recoveryAbort.signal }); }
      catch { return; }
      if (this.stopped) return;
      await this.globalProcess?.stop({ graceMs: 500, termMs: 500, killMs: 500 }).catch(() => {});
      try { await this.#connect(); }
      catch (error) {
        if (this.stopped) return;
        this.log.warn('acp-restart-failed', { code: error?.code ?? 'UNKNOWN' });
        continue;
      }
      if (this.globalPeer.closed) continue;
      const dead = this.globalDead.splice(0);
      for (const session of dead) {
        if (this.stopped) return;
        try {
          await setAttachmentPermissionMode(session.attachmentPermissionState, 'workspace_write');
          const surface = session.hubMcpSurface ?? 'legacy';
          const answer = await this.globalPeer.request('session/resume',
            { sessionId: session.sessionId, cwd: session.cwd,
              mcpServers: this.#mcpServers(session.route, session.cwd, session.permissionMode, session.attachmentPermissionState, surface) }, 120000);
          if (surface === 'model') {
            const verified = await this.#verifyModelSurface(this.globalProcess, session.sessionId);
            if (!verified) {
              await this.globalPeer.request('session/close', { sessionId: session.sessionId }, 5000).catch(() => {});
              throw fault('MODEL_MCP_SURFACE_UNCONFIRMED');
            }
          }
          const configOptions = await this.#restoreSettings(this.globalPeer, this.globalProcess, session, answer?.configOptions);
          const restored = { ...session, peer: this.globalPeer, process: this.globalProcess,
            configOptions, resumed: true, hubMcpSurface: surface };
          this.sessions.set(session.sessionId, restored);
          this.active.set(session.sessionId, restored);
          const work = this.work.get(session.sessionId);
          if (work) this.attachWork(session.sessionId, work.log, work.changed);
        } catch (error) {
          this.log.warn('session-resume-failed', { projectId: session.projectId, code: error?.code ?? 'UNKNOWN' });
          this.emit('session-lost', { threadId: session.sessionId, projectId: session.projectId, code: acpResumeError(error) });
        }
      }
      this.emit('recovered', { threadIds: dead.map(session => session.sessionId) });
      return;
    }
  }

  async #recoverScoped(projectId, previous) {
    if (this.stopped || this.scoped.get(projectId) !== previous) return;
    const active = [...this.turns.values()].some(turn => turn.projectId === projectId && turn.active);
    if (active) {
      await delay(100, undefined, { signal: this.recoveryAbort.signal });
      return this.#recoverScoped(projectId, previous);
    }
    const dead = previous.dead ?? [];
    const route = previous.route ?? dead[0]?.route ?? null;
    await this.#stopScoped(projectId);
    if (dead.length && route) {
      try {
        const target = await this.#scopedProcess({ ...route, savedThreadId: dead[0].sessionId }, previous.intent, null, previous.allowDynamicExtensions === true);
        for (const session of dead) {
          await setAttachmentPermissionMode(session.attachmentPermissionState, 'workspace_write');
          const surface = session.hubMcpSurface ?? 'legacy';
          const builtinServers = this.#mcpServers(session.route, session.cwd, session.permissionMode, session.attachmentPermissionState, surface);
          const servers = [...builtinServers, ...(target.extensions?.servers ?? [])];
          const answer = await target.peer.request('session/resume',
            { sessionId: session.sessionId, cwd: session.cwd, mcpServers: servers }, 120000);
          if (surface === 'model') {
            const verified = await this.#verifyModelSurface(target.process, session.sessionId);
            if (!verified) {
              await target.peer.request('session/close', { sessionId: session.sessionId }, 5000).catch(() => {});
              throw fault('MODEL_MCP_SURFACE_UNCONFIRMED');
            }
          }
          const configOptions = await this.#restoreSettings(target.peer, target.process, session, answer?.configOptions);
          const builtinServerNames = builtinServers.map(server => server.name);
          const sessionExtensions = this.#cloneSessionExtensions(target.extensions, session.extensions?.fingerprint ?? null);
          if (sessionExtensions && previous.intent) {
            sessionExtensions.receipt = await new DshExtensions(this.config.extensions ?? []).verify(
              target.process, session.sessionId, sessionExtensions, previous.intent, builtinServerNames);
          }
          this.sessions.set(session.sessionId, { ...session, peer: target.peer, process: target.process,
            configOptions, resumed: true, extensions: sessionExtensions, builtinServerNames, hubMcpSurface: surface });
          const work = this.work.get(session.sessionId);
          if (work) this.attachWork(session.sessionId, work.log, work.changed);
        }
      } catch (error) {
        this.log.warn('scoped-session-resume-failed', { projectId, code: error?.code ?? 'UNKNOWN' });
        for (const session of dead) if (!this.sessions.has(session.sessionId))
          this.emit('session-lost', { threadId: session.sessionId, projectId, code: acpResumeError(error) });
      }
    }
    this.#scheduleIdle(projectId);
    this.emit('scoped-recovered', { projectId });
  }

  async #stopScoped(projectId) {
    const scoped = this.scoped.get(projectId);
    if (!scoped) return;
    this.#cancelIdle(projectId);
    this.scoped.delete(projectId);
    this.#forgetIdlePeer(scoped.process);
    await scoped.process.stop({ graceMs: 1000, termMs: 500, killMs: 500 }).catch(() => {});
  }

  async #restoreSettings(peer, proc, session, configOptions) {
    const model = session.configOptions?.find(option => option?.id === 'model')?.currentValue;
    const reasoningEffort = session.configOptions?.find(option => option?.id === 'reasoning_effort')?.currentValue;
    const settings = { ...(model !== undefined ? { model } : {}),
      ...(reasoningEffort !== undefined ? { reasoningEffort } : {}) };
    const restored = await applySessionSettings(peer, session.sessionId, configOptions ?? session.configOptions, settings);
    if (session.permissionMode) {
      session.permissionModeConfirmed = false;
      await proc.applyPermissionMode(session.sessionId, session.cwd, session.permissionMode);
      await setAttachmentPermissionMode(session.attachmentPermissionState, session.permissionMode);
      session.permissionModeConfirmed = true;
    }
    return restored;
  }

  #sessionFor(threadId) {
    const session = this.sessions.get(threadId);
    if (!session) throw fault('UNKNOWN_SESSION');
    return session;
  }

  #projectIdOf(sessionId) { return this.sessions.get(sessionId)?.projectId ?? null; }

  #turnOf(sessionId) {
    const projectId = this.#projectIdOf(sessionId);
    return projectId ? this.turns.get(projectId) : null;
  }

  #runtimeOf(projectId) {
    let runtime = this.insights.get(projectId);
    if (!runtime) { runtime = new DshInsights(); this.insights.set(projectId, runtime); }
    return runtime;
  }

  #toolActivityOf(projectId) {
    let activity = this.toolActivity.get(projectId);
    if (!activity) { activity = new ToolActivity(); this.toolActivity.set(projectId, activity); }
    return activity;
  }

  #sessionUsageEnabled() { return this.entries.receiver_runtime === true && this.entries.receiver_session_usage === true; }
  #ledgerUsageEnabled() { return this.entries.receiver_usage_ledger === true; }
  #outputThroughputCallEnabled() {
    return this.#sessionUsageEnabled() && this.entries.receiver_output_throughput === true
      && this.entries.receiver_output_throughput_call === true;
  }
  #runtimeV2Enabled() { return this.entries.receiver_runtime === true && this.entries.receiver_runtime_v2 === true; }
  #costEnabled() { return this.entries.receiver_runtime === true && this.entries.receiver_cost_estimates === true; }
  #backgroundWanted() { return this.entries.receiver_work === true && this.entries.receiver_background_tasks === true; }

  #routeKey(route) {
    return route.isBranchSession && route.branchId ? `${route.projectId}:${route.branchId}` : route.projectId;
  }

  async #scopedProcess(route, extensions, checkpoint, allowDynamicExtensions = false) {
    const projectId = this.#routeKey(route);
    let scoped = this.scoped.get(projectId);
    // Speculation is never a workspace grant. Bind the peer only after the real
    // open has resolved the route and checked membership, history and catalog.
    const spare = this.standby;
    if (spare && spare.projectId === route.projectId && spare.branchId === route.branchId) {
      const match = !scoped && spare.membershipId === route.membershipId &&
        spare.connectorId === route.connectorId && spare.hub === this.store.hubInstanceId &&
        spare.installation === this.store.installationId && spare.cwd === route.cwd &&
        spare.savedThreadId === (route.savedThreadId ?? null) &&
        extensionSignature(spare.intent) === extensionSignature(extensions);
      if (match) await spare.ready.catch(() => this.#discardStandby(spare));
      if (match && spare.prepared && (!spare.savedThreadId ||
          await sessionExtensionHome(this.store.dir, spare.savedThreadId) === spare.prepared.home) &&
          this.standby === spare && !spare.stopping && !this.shuttingDown && !this.stopped &&
          spare.peer && !spare.peer.closed && spare.process.exitCode == null) {
        clearTimeout(spare.timer);
        this.standby = null;
        scoped = { process: spare.process, peer: spare.peer, extensions: spare.prepared,
          intent: extensions, allowDynamicExtensions, route, restarting: false };
        this.scoped.set(projectId, scoped);
        this.#watch(spare.process, spare.peer, projectId);
        return scoped;
      }
      await this.#discardStandby(spare);
    }
    let prepared = null;
    if (extensions) {
      if (!this.extensionsSupported()) throw fault('EXTENSIONS_UNSUPPORTED');
      prepared = await new DshExtensions(this.config.extensions ?? []).prepare({ intent: extensions,
        stateDir: this.store.dir, route: { projectId, membershipId: route.membershipId, hubInstanceId: this.store.hubInstanceId,
          installationId: this.store.installationId, connectorId: route.connectorId,
          generation: route.generation, requestId: route.requestId },
        config: { ...this.config, apiKey: this.apiKey }, version: this.installationVersion,
        cwd: route.cwd ?? this.config.workspace, resumeSessionId: route.savedThreadId ?? null,
        environment: { ...process.env, ...this.config.extraEnv }, allowDynamicExtensions });
    }
    checkpoint?.('profileMs');
    if (scoped && !scoped.peer.closed && scoped.extensions?.home === prepared?.home
      && scoped.extensions?.cwd === prepared?.cwd
      && extensionSignature(scoped.intent) === extensionSignature(extensions)) return scoped;
    if (scoped) await this.#stopScoped(projectId);
    checkpoint?.('previousProcessStopMs');
    if (this.stopped || this.shuttingDown) throw fault('CONNECTOR_STOPPED');
    const nativeProcess = new AcpProcess({ ...this.config, permissionPatch: this.permissionPatch,
      ...(prepared ? { home: prepared.home, profile: prepared.profile, workspace: prepared.cwd, extensionInventory: true } : {}) });
    const { peer } = await nativeProcess.start();
    if (this.stopped || this.shuttingDown) {
      await nativeProcess.stop({ graceMs: 1000, termMs: 500, killMs: 500 });
      throw fault('CONNECTOR_STOPPED');
    }
    checkpoint?.('processStartMs');
    this.#learnSecrets(nativeProcess);
    scoped = { process: nativeProcess, peer, extensions: prepared, intent: extensions, allowDynamicExtensions, route, restarting: false };
    this.scoped.set(projectId, scoped);
    this.#watch(nativeProcess, peer, projectId);
    let info;
    try { info = await nativeProcess.initialize(CLIENT); }
    catch (error) {
      if (this.scoped.get(projectId) === scoped) await this.#stopScoped(projectId);
      throw error;
    }
    if (this.stopped || this.shuttingDown || this.scoped.get(projectId) !== scoped) throw fault('CONNECTOR_STOPPED');
    checkpoint?.('acpInitializeMs');
    if (info.agentInfo?.name !== this.agentInfo?.name || info.agentInfo?.version !== this.agentInfo?.version
      || info.agentCapabilities?.mcpCapabilities?.http !== true) {
      await this.#stopScoped(projectId);
      throw fault('EXTENSIONS_UNSUPPORTED');
    }
    return scoped;
  }

  #nativeSettings(settings) {
    if (!settings || typeof settings.model !== 'string' || settings.model.startsWith('[')) return settings ?? {};
    const provider = settings.modelProvider ?? this.config.modelProvider ?? this.#nativeModelProvider();
    return { ...settings, ...(provider ? { model: JSON.stringify([provider, settings.model]) } : {}) };
  }

  #nativeModelProvider() {
    try {
      const pair = JSON.parse(this.config.model ?? '');
      return Array.isArray(pair) && typeof pair[0] === 'string' ? pair[0] : null;
    } catch { return null; }
  }

  #forgetIdlePeer(proc) {
    for (const [id, session] of this.idle) {
      if (session.process !== proc) continue;
      clearTimeout(session.idleTimer);
      // Keep only the evidence needed to verify the same controlled surface
      // after resume. Never retain a retired peer or its MCP definitions.
      if (session.extensions?.fingerprint) {
        this.idle.set(id, { sessionId: id, projectId: session.projectId,
          hubMcpSurface: session.hubMcpSurface, extensions: { fingerprint: session.extensions.fingerprint },
          extensionIntent: session.extensionIntent });
      } else this.idle.delete(id);
    }
  }

  #retire(key, proc) {
    // Detach before closing stdin. Preserve durable IDs and avoid session/close
    // so a later branch activation can resume in the same native home.
    if (key === null) this.globalProcess = this.globalPeer = null;
    else this.scoped.delete(key);
    this.#forgetIdlePeer(proc);
    const retirement = proc.stop({ graceMs: 1000, termMs: 500, killMs: 500 })
      .then(() => { this.retiring.delete(key); }, error => {
        // Refuse a second writer until the original process really exits.
        this.log.warn('dsh-idle-stop-failed', { code: error?.code ?? 'UNKNOWN' });
        proc.exited.then(() => this.retiring.delete(key));
        return error;
      });
    this.retiring.set(key, retirement);
  }

  #cancelIdle(key) {
    clearTimeout(this.idleTimers.get(key));
    this.idleTimers.delete(key);
  }

  #resident() {
    const caps = this.capabilities?.sessionCapabilities;
    return this.keepSharedProcess && caps?.close != null && caps.resume != null;
  }

  #parkSession(session) {
    const { sessionId, peer } = session;
    clearTimeout(session.idleTimer);
    session.idleTimer = setTimeout(() => {
      if (this.stopped || this.shuttingDown || this.globalPeer !== peer || peer.closed ||
        this.idle.get(sessionId) !== session || this.sessions.has(sessionId)) return;
      const turn = this.turns.get(session.projectId);
      if (peer.activePrompt?.(sessionId) || (turn?.sessionId === sessionId && turn.active)) return this.#parkSession(session);
      // Keep the promise on the exact parked record so a racing open waits for
      // this close, without stalling any other conversation on the same peer.
      session.closing = this.#releaseParkedSession(session);
    }, this.config.nativeIdleMs ?? NATIVE_STANDBY_MS);
    session.idleTimer.unref();
  }

  async #releaseParkedSession(session) {
    const { sessionId, peer, projectId } = session;
    try {
      await peer.request('session/close', { sessionId }, 15000);
    } catch (error) {
      if (this.idle.get(sessionId) !== session || this.stopped || this.shuttingDown) return;
      // A timeout can mean the native side already closed it. Never reattach
      // that handle. Recycle the peer only once its last active owner leaves.
      session.closeFailed = true;
      this.log.warn('dsh-session-close-failed', { code: error?.code ?? 'UNKNOWN' });
      this.#scheduleIdle(null);
      return;
    }
    if (this.idle.get(sessionId) !== session) return;
    this.idle.delete(sessionId);
    this.seenToolCalls.delete(sessionId);
    if (![...this.sessions.values(), ...this.idle.values()].some(s => s.projectId === projectId)) {
      this.insights.delete(projectId);
      this.toolActivity.delete(projectId);
    }
    if (session.attachmentPermissionState) await unlink(session.attachmentPermissionState).catch(() => {});
  }

  // null denotes the shared ACP process. Controlled processes belong to a
  // single project/branch. Never stop a peer leased by even one open session.
  #scheduleIdle(key) {
    this.#cancelIdle(key);
    const proc = key === null ? this.globalProcess : this.scoped.get(key)?.process;
    if (!proc || this.stopped || this.shuttingDown || this.opening.has(key)
      || [...this.sessions.values()].some(session => session.process === proc)) return;
    if (key === null && this.#resident()) {
      if ([...this.idle.values()].some(s => s.process === proc && s.closeFailed) &&
        !this.globalRecovery && !this.promptTails.has(this.globalPeer)) this.#retire(null, proc);
      return;
    }
    const timer = setTimeout(() => {
      this.idleTimers.delete(key);
      const scoped = key === null ? null : this.scoped.get(key);
      if (this.stopped || this.shuttingDown || this.opening.has(key)
        || (key === null ? this.globalProcess !== proc || this.globalRecovery : scoped?.process !== proc || scoped.restarting)
        || [...this.sessions.values()].some(session => session.process === proc)) return;
      const peer = scoped?.peer ?? this.globalPeer;
      if (this.promptTails.has(peer) || [...this.turns.values()].some(turn => turn.peer === peer && turn.active))
        return this.#scheduleIdle(key);

      this.#retire(key, proc);
    }, this.config.nativeIdleMs ?? NATIVE_STANDBY_MS);
    timer.unref();
    this.idleTimers.set(key, timer);
  }

  // Only one unclaimed process per receiver. It has no project session, MCP
  // transport or approval state. A quick switch can keep an existing peer alive.
  async #prewarmBranch({ projectId, branchId, membershipId, connectorId, cwd, savedThreadId = null, catalogVersion }) {
    const key = `${projectId}:${branchId}`;
    for (const [id, scoped] of this.scoped) {
      if (scoped.route.projectId === projectId && scoped.route.branchId === branchId) {
        this.#scheduleIdle(id);
        return;
      }
    }
    if (!membershipId || !connectorId || !catalogVersion || !cwd || !this.store) return;
    const existing = this.standby;
    if (existing) {
      if (!existing.stopping && !existing.peer?.closed && existing.process?.exitCode == null &&
          existing.cwd === cwd && existing.projectId === projectId && existing.branchId === branchId &&
          existing.membershipId === membershipId && existing.connectorId === connectorId &&
          existing.savedThreadId === savedThreadId && existing.intent.catalog_version === catalogVersion &&
          existing.hub === this.store.hubInstanceId && existing.installation === this.store.installationId) {
        existing.timer?.refresh();
        return existing.ready;
      }
      await this.#discardStandby(existing);
    }
    for (const id of [key, projectId]) {
      if (this.retiring.has(id) && await this.retiring.get(id)) return;
    }
    if (this.standby || this.opening.has(key) || this.opening.has(projectId) || this.stopped || this.shuttingDown ||
        this.scoped.has(key) || this.scoped.get(projectId)?.route.branchId === branchId) return;
    const spare = { projectId, branchId, membershipId, connectorId, savedThreadId, cwd,
      hub: this.store.hubInstanceId, installation: this.store.installationId,
      intent: { catalog_version: catalogVersion, extension_ids: [], definition_versions: {} } };
    this.standby = spare;
    spare.ready = this.#initializeStandby(spare);
    try {
      await spare.ready;
      if (!spare.prepared) return await this.#discardStandby(spare);
      if (!spare.stopping && this.standby === spare) {
        spare.timer = setTimeout(() => this.#discardStandby(spare).catch(() =>
          this.log.warn('dsh-idle-stop-failed', {})), this.config.nativeIdleMs ?? NATIVE_STANDBY_MS);
        spare.timer.unref();
      }
    } catch (error) {
      await this.#discardStandby(spare);
      throw error;
    }
  }

  async #initializeStandby(spare) {
    // Missing/replaced directories are never created by a foreground hint.
    if (!path.isAbsolute(spare.cwd) || await realpath(spare.cwd) !== spare.cwd) return;
    const prepared = await new DshExtensions(this.config.extensions ?? []).prepare({
      stateDir: this.store.dir, config: this.config, version: this.installationVersion, cwd: spare.cwd,
      intent: spare.intent, resumeSessionId: spare.savedThreadId, requireExistingHome: !!spare.savedThreadId,
      route: { projectId: spare.projectId, branchId: spare.branchId, reservation: randomUUID() } });
    if (!prepared) return;
    spare.prepared = prepared;
    if (spare.stopping || this.shuttingDown || this.stopped) return;
    const proc = new AcpProcess({ ...this.config, permissionPatch: this.permissionPatch,
      home: prepared.home, profile: prepared.profile, workspace: prepared.cwd, existingWorkspace: true, extensionInventory: true });
    spare.process = proc;
    const { peer } = await proc.start();
    spare.peer = peer;
    if (spare.stopping || this.stopped || this.shuttingDown) return;
    this.#learnSecrets(proc);
    const info = await proc.initialize({ ...CLIENT, timeoutMs: 8000 });
    if (info.agentInfo?.name !== this.agentInfo?.name || info.agentInfo?.version !== this.agentInfo?.version ||
        info.agentCapabilities?.mcpCapabilities?.http !== true) throw fault('EXTENSIONS_UNSUPPORTED');
  }

  #discardStandby(spare) {
    if (this.standby !== spare) return Promise.resolve();
    clearTimeout(spare.timer);
    spare.stopping ??= (async () => {
      // During shutdown close stdin immediately if the child already started.
      if (!spare.peer) await spare.ready.catch(() => {});
      if (spare.process) {
        try { await spare.process.stop({ graceMs: 1000, termMs: 500, killMs: 500 }); }
        catch (error) {
          // A failed stop cannot permit a second writer to the saved home.
          spare.process.exited.then(() => { if (this.standby === spare) this.standby = null; });
          throw error;
        }
      }
      if (this.standby === spare) this.standby = null;
      // Only an unclaimed fresh reservation can be removed. A resume always
      // points to durable history, including when initialization failed.
      if (!spare.savedThreadId && spare.prepared)
        await rm(spare.prepared.home, { recursive: true, force: true });
    })();
    return spare.stopping;
  }

  async prewarm(options = {}) {
    const { foreground, controlled } = options;
    if (!foreground || this.stopped || this.shuttingDown) return;
    if (controlled && this.extensionsCompatible) return this.#prewarmBranch(options);
    const retirement = this.retiring.get(null);
    if (retirement && await retirement) return;
    if (this.stopped || this.shuttingDown || this.globalRecovery || this.opening.has(null)) return;
    if (this.globalPeer) return this.#scheduleIdle(null);
    this.globalWarmup ??= this.#connect().finally(() => {
      this.globalWarmup = null;
      this.#scheduleIdle(null);
    });
    return this.globalWarmup;
  }

  async open(options = {}) {
    const key = options.extensions ? this.#routeKey(options.route ?? {}) : null;
    const parked = options.savedThreadId && this.idle.get(options.savedThreadId);
    if (parked) {
      clearTimeout(parked.idleTimer);
      if (parked.closing) await parked.closing;
      if (parked.closeFailed && this.globalPeer === parked.peer) throw fault('ACP_SESSION_CLOSE_UNCONFIRMED');
    }
    this.#cancelIdle(key);
    this.opening.set(key, (this.opening.get(key) ?? 0) + 1);
    try {
      // The previous process may still be flushing the same native home.
      const retirement = this.retiring.get(key);
      const error = retirement && await retirement;
      if (error) throw error;
      if (this.shuttingDown) throw fault('CONNECTOR_STOPPED');
      return await this.#openSession(options);
    } finally {
      const count = this.opening.get(key) - 1;
      if (count) this.opening.set(key, count);
      else {
        this.opening.delete(key);
        if (parked && this.idle.get(parked.sessionId) === parked && !parked.closing &&
          this.#resident() && parked.peer === this.globalPeer && !this.shuttingDown) this.#parkSession(parked);
        this.#scheduleIdle(key);
      }
    }
  }

  async #openSession({ savedThreadId = null, cwd = null, settings = null, extensions = null, allowDynamicExtensions = false, permissionMode = null, route = {} } = {}) {
    if (this.stopped) throw fault('CONNECTOR_STOPPED');
    const started = performance.now();
    let checkpointAt = started;
    const timings = {};
    const checkpoint = phase => {
      const now = performance.now();
      timings[phase] = Math.round(now - checkpointAt);
      checkpointAt = now;
    };
    if (!extensions) {
      // Join a foreground start, with one ordinary open attempt if speculation failed.
      if (this.globalWarmup) await this.globalWarmup.catch(() => {});
      if (this.shuttingDown) throw fault('CONNECTOR_STOPPED');
      if (this.globalRecovery) await this.globalRecovery;
      if (!this.globalPeer && !this.stopped) {
        // Multiple legacy routes can open concurrently after a Hub capability change.
        this.globalOpening ??= this.#connect().finally(() => { this.globalOpening = null; });
        await this.globalOpening;
      }
    }
    checkpoint('recoveryMs');
    if (this.stopped) throw fault('CONNECTOR_STOPPED');
    const projectId = this.#routeKey(route);
    if (!projectId) throw fault('CONFIG_INVALID', 'route.projectId is required');
    // The connector publishes workspaceResolved only after a successful open.
    // Use the new verified directory, never a previous generation's cwd.
    if (cwd) route = { ...route, cwd };
    // Controlled extensions need a private process/home for each route. Legacy
    // ACP sessions without that capability keep their shared peer and FIFO.
    let target = extensions
      ? await this.#scopedProcess({ ...route, savedThreadId }, extensions, checkpoint, allowDynamicExtensions)
      : { peer: this.globalPeer, process: this.globalProcess, extensions: null };
    let peer = target.peer;
    const effectiveCwd = cwd ?? this.config.workspace;
    const saved = savedThreadId ? this.sessions.get(savedThreadId) ?? this.idle.get(savedThreadId) : null;
    let attachmentPermissionState = saved?.attachmentPermissionState ?? await createAttachmentPermissionState(this.config.stateDir, 'workspace_write');
    await setAttachmentPermissionMode(attachmentPermissionState, 'workspace_write');
    let sessionSurface = 'legacy';
    let sessionExtensions = null;
    let builtinServers = this.#mcpServers(route, effectiveCwd, permissionMode, attachmentPermissionState, sessionSurface);
    let mcpServers = [...builtinServers, ...(target.extensions?.servers ?? [])];
    checkpoint('attachmentBindingMs');
    let sessionId = savedThreadId;
    let configOptions = null;
    let resumed = false;
    let resumeError = null;
    let reattached = false;
    if (saved && saved.peer === peer && !peer.closed) {
      this.idle.delete(savedThreadId);
      this.active.set(savedThreadId, saved);
      this.sessions.set(savedThreadId, saved);
      configOptions = saved.configOptions;
      resumed = true;
      reattached = true;
      sessionSurface = saved.hubMcpSurface ?? 'legacy';
      sessionExtensions = saved.extensions ?? this.#cloneSessionExtensions(target.extensions, null);
      builtinServers = this.#mcpServers(route, effectiveCwd, permissionMode, attachmentPermissionState, sessionSurface);
    } else if (savedThreadId && this.capabilities?.sessionCapabilities?.resume !== undefined) {
      // Only preserve a proven in-memory model surface on a dedicated unshared scoped process;
      // unknown cold resumes, legacy sessions, and shared peers stay on legacy /mcp.
      const hasOtherSessionsOnPeer = candidatePeer => [...this.sessions.values(), ...this.idle.values()]
        .some(s => s.peer === candidatePeer && s.sessionId !== savedThreadId);
      let resumeSurface = saved?.hubMcpSurface === 'model'
        && Boolean(extensions)
        && !hasOtherSessionsOnPeer(peer)
        && modelMcpSurfaceEnabled(this.entries)
        && this.#canVerifyModelSurface(target.process)
        ? 'model'
        : 'legacy';
      for (;;) {
        builtinServers = this.#mcpServers(route, effectiveCwd, permissionMode, attachmentPermissionState, resumeSurface);
        mcpServers = [...builtinServers, ...(target.extensions?.servers ?? [])];
        try {
          const answer = await peer.request('session/resume', { sessionId: savedThreadId, cwd: effectiveCwd, mcpServers }, 120000);
          if (resumeSurface === 'model') {
            const verified = await this.#verifyModelSurface(target.process, savedThreadId);
            if (!verified) {
              if (hasOtherSessionsOnPeer(peer)) {
                await peer.request('session/close', { sessionId: savedThreadId }, 5000).catch(() => {});
                throw fault('MODEL_MCP_SURFACE_UNCONFIRMED');
              }
              this.log.warn('dsh-mcp-model-fallback', { projectId, reason: 'MODEL_MCP_SURFACE_UNCONFIRMED', stage: 'session_resume' });
              // Avoid DSH -32603 close poisoning on the same peer by restarting the dedicated unshared scoped process.
              await this.#stopScoped(projectId);
              target = await this.#scopedProcess({ ...route, savedThreadId }, extensions, null, allowDynamicExtensions);
              peer = target.peer;
              resumeSurface = 'legacy';
              continue;
            }
          }
          configOptions = answer?.configOptions ?? null;
          resumed = true;
          sessionSurface = resumeSurface;
          const keepFingerprint = Boolean(saved?.extensions?.fingerprint)
            && resumeSurface === saved.hubMcpSurface
            && extensionSignature(saved.extensionIntent ?? null) === extensionSignature(extensions ?? null);
          sessionExtensions = this.#cloneSessionExtensions(target.extensions, keepFingerprint ? saved.extensions.fingerprint : null);
          break;
        } catch (error) {
          if (error?.code === 'MODEL_MCP_SURFACE_UNCONFIRMED') throw error;
          resumeError = acpResumeError(error);
          sessionId = null;
          break;
        }
      }
    } else if (savedThreadId) { resumeError = 'unsupported'; sessionId = null; }
    if (savedThreadId) checkpoint('sessionResumeMs');
    if (!sessionId) {
      if (saved?.attachmentPermissionState === attachmentPermissionState) {
        attachmentPermissionState = await createAttachmentPermissionState(this.config.stateDir, 'workspace_write');
      }
      let newSurface = modelMcpSurfaceEnabled(this.entries) && this.#canVerifyModelSurface(target.process)
        ? 'model'
        : 'legacy';
      for (;;) {
        builtinServers = this.#mcpServers(route, effectiveCwd, permissionMode, attachmentPermissionState, newSurface);
        mcpServers = [...builtinServers, ...(target.extensions?.servers ?? [])];
        const created = await peer.request('session/new', { cwd: effectiveCwd, mcpServers }, 120000);
        sessionId = created.sessionId;
        configOptions = created.configOptions ?? null;
        if (newSurface === 'model') {
          let verified;
          try { verified = await this.#verifyModelSurface(target.process, sessionId); }
          catch (error) {
            await peer.request('session/close', { sessionId }, 5000).catch(() => {});
            throw error;
          }
          if (!verified) {
            await peer.request('session/close', { sessionId }, 5000).catch(() => {});
            this.log.warn('dsh-mcp-model-fallback', { projectId, reason: 'MODEL_MCP_SURFACE_UNCONFIRMED', stage: 'inventory' });
            sessionId = null;
            configOptions = null;
            newSurface = 'legacy';
            continue;
          }
        }
        sessionSurface = newSurface;
        sessionExtensions = this.#cloneSessionExtensions(target.extensions, null);
        break;
      }
      checkpoint('sessionNewMs');
    }
    const builtinServerNames = reattached && Array.isArray(saved?.builtinServerNames)
      ? saved.builtinServerNames
      : builtinServers.map(server => server.name);
    try {
      // Native configuration defaults (dsh.model / dsh.reasoningEffort) are the open-time
      // target; a route/Hub selection overrides them before the route is reported ready.
      const openSettings = { ...(this.config.model != null ? { model: this.config.model } : {}),
        ...(this.config.reasoningEffort != null ? { reasoningEffort: this.config.reasoningEffort } : {}),
        ...(this.#nativeSettings(settings) ?? {}) };
      configOptions = await applySessionSettings(peer, sessionId, configOptions, openSettings);
      checkpoint('settingsMs');
      if (sessionExtensions && extensions) {
        sessionExtensions.receipt = await new DshExtensions(this.config.extensions ?? []).verify(
          target.process, sessionId, sessionExtensions, extensions, builtinServerNames);
      }
      checkpoint('inventoryMs');
      if (permissionMode) await target.process.applyPermissionMode(sessionId, effectiveCwd, permissionMode);
      await setAttachmentPermissionMode(attachmentPermissionState, permissionMode === 'full_access' ? 'full_access' : 'workspace_write');
      checkpoint('permissionMs');
    } catch (error) {
      await peer.request('session/close', { sessionId }, 5000).catch(() => {});
      throw error;
    }
    const session = { sessionId, projectId, peer, process: target.process, configOptions,
      permissionMode, attachmentPermissionState, resumed, resumeError, home: target.extensions?.home ?? this.config.home,
      extensions: sessionExtensions, extensionIntent: extensions ?? null, builtinServerNames, hubMcpSurface: sessionSurface, route, cwd: effectiveCwd };
    if (this.stopped || this.shuttingDown || peer.closed) throw fault('CONNECTOR_STOPPED');
    if (savedThreadId) this.idle.delete(savedThreadId);
    this.sessions.set(sessionId, session);
    this.active.set(sessionId, session);
    const model = configOptions?.find(option => option?.id === 'model')?.currentValue ?? null;
    const reasoningEffort = configOptions?.find(option => option?.id === 'reasoning_effort')?.currentValue ?? null;
    if (!resumed) this.insights.set(projectId, new DshInsights({ freshSession: true }));
    this.#runtimeOf(projectId).setMetadata({ configOptions, model, reasoningEffort });
    if (this.#sessionUsageEnabled() || this.#runtimeV2Enabled() || this.#costEnabled())
      session.initialUsage = await this.#primeUsage(projectId, sessionId);
    this.emit('metadata', { threadId: sessionId, configOptions, model, reasoningEffort });
    this.log.info('session-ready', { projectId, resumed, elapsedMs: Math.round(performance.now() - started), ...timings });
    return sessionId;
  }

  getMetadata(threadId) {
    const session = this.sessions.get(threadId);
    const configOptions = session?.configOptions;
    return { configOptions, ...(session?.initialUsage ? { initialUsage: session.initialUsage } : {}),
      model: configOptions?.find(option => option?.id === 'model')?.currentValue ?? null,
      modelProvider: null,
      reasoningEffort: configOptions?.find(option => option?.id === 'reasoning_effort')?.currentValue ?? null };
  }

  hasThreadHistory(threadId) { return this.sessions.has(threadId) || this.idle.has(threadId); }
  wasResumed(threadId) { return (this.sessions.get(threadId) ?? this.idle.get(threadId))?.resumed === true; }
  resumeErrorFor(threadId) { return (this.sessions.get(threadId) ?? this.idle.get(threadId))?.resumeError ?? null; }
  getPermissionMode(threadId) {
    const session = this.sessions.get(threadId);
    return session?.permissionModeConfirmed === false ? null : session?.permissionMode ?? null;
  }

  async setPermissionMode(threadId, permissionMode) {
    const session = this.sessions.get(threadId);
    const unavailable = actualPermissionMode => Object.assign(fault('PERMISSION_MODE_UNCONFIRMED'), { actualPermissionMode });
    if (!session || !['workspace_write', 'full_access'].includes(permissionMode)) throw unavailable(null);
    const previous = session.permissionTail ?? Promise.resolve();
    const operation = previous.catch(() => {}).then(async () => {
      const peer = session.peer, proc = session.process;
      const current = () => !this.stopped && this.sessions.get(threadId) === session &&
        session.peer === peer && session.process === proc && !peer.closed;
      if (!current()) throw unavailable(null);
      session.permissionChanging = true;
      session.permissionEpoch = (session.permissionEpoch ?? 0) + 1;
      // Invalidate only requests borrowed under the previous policy. Never stop
      // the turn or close/reopen its process to change a session permission knob.
      try {
        // Revoke attachment-wide reads before any policy transition. Full reads
        // return only after the exact native session confirms full access.
        await setAttachmentPermissionMode(session.attachmentPermissionState, 'workspace_write');
        const turn = this.#turnOf(threadId);
        if (turn?.sessionId === threadId)
          for (const call of turn.calls.values()) if (call.pending) call.cancel?.('permission_mode_changed');
        await proc.applyPermissionMode(threadId, session.cwd, permissionMode);
        if (!current()) throw unavailable(null);
        session.permissionMode = permissionMode;
        await setAttachmentPermissionMode(session.attachmentPermissionState, permissionMode);
        if (!current()) {
          await setAttachmentPermissionMode(session.attachmentPermissionState, 'workspace_write');
          throw unavailable(null);
        }
        session.permissionModeConfirmed = true;
      } catch {
        let actual = null;
        if (current()) actual = await proc.readPermissionMode?.(threadId, session.cwd).catch(() => null) ?? null;
        if (!current()) actual = null;
        else {
          if (actual) session.permissionMode = actual;
          session.permissionModeConfirmed = actual !== null;
        }
        throw unavailable(actual);
      } finally {
        session.permissionChanging = false;
      }
      this.emit('permission-mode-applied', { threadId, permissionMode });
      return { state: 'applied', permissionMode };
    });
    session.permissionTail = operation;
    try { return await operation; }
    finally { if (session.permissionTail === operation) delete session.permissionTail; }
  }
  getExtensionsReceipt(threadId) { return this.sessions.get(threadId)?.extensions?.receipt ?? null; }
  extensionsSupported() { return this.extensionsCompatible; }
  updateExtensions(definitions) {
    for (const session of this.sessions.values()) session.lastInventory = null;
    this.config.extensions = definitions;
  }

  /** Read-only check of the live native inventory; never mutates the active tool list. */
  async hasTool(threadId, serverName, toolName) {
    if (typeof threadId !== 'string' || typeof serverName !== 'string' || typeof toolName !== 'string') return false;
    const session = this.#sessionFor(threadId);
    // Windows and older launchers have no private inventory channel.
    if (!this.#canVerifyModelSurface(session?.process)) return false;
    session.lastInventory = null;
    const inventory = await session.process.inventory(threadId);
    const has = dshInventoryHasTool(inventory, serverName, toolName);
    if (has && session.extensions) {
      session.lastInventory = { process: session.process, inventory, extensions: session.extensions, at: performance.now() };
    }
    return has;
  }

  async reconfigure(threadId, settings, cwd = null, permissionMode = null) {
    await this.#waitForRecovery(threadId);
    const session = this.#sessionFor(threadId);
    session.lastInventory = null;
    const options = await applySessionSettings(session.peer, threadId, session.configOptions, this.#nativeSettings(settings),
      { skipUnchanged: true });
    if (permissionMode) {
      await this.setPermissionMode(threadId, permissionMode);
    }
    session.configOptions = options;
    session.permissionMode = permissionMode ?? session.permissionMode;
    const model = options?.find(option => option?.id === 'model')?.currentValue ?? null;
    const reasoningEffort = options?.find(option => option?.id === 'reasoning_effort')?.currentValue ?? null;
    this.#runtimeOf(session.projectId).setMetadata({ configOptions: options, model, reasoningEffort });
    this.emit('metadata', { threadId, configOptions: options, model, reasoningEffort });
    return threadId;
  }

  async #waitForRecovery(threadId) {
    if (this.globalRecovery) await this.globalRecovery;
    // Wait before taking the native FIFO/active turn. Scoped recovery itself waits
    // for active turns, and a short inbox poll must not repeatedly attempt a dead peer.
    let recovery;
    while ((recovery = this.scopedRecoveries.get(threadId))) await recovery;
    if (this.stopped) throw fault('CONNECTOR_STOPPED');
  }

  async prompt(threadId, text, { onInputSubmitted = () => {}, beforeInput = async () => {}, route = {}, images = [], onTiming } = {}) {
    await this.#waitForRecovery(threadId);
    const session = this.sessions.get(threadId);
    if (!session) throw Object.assign(fault('PARTICIPATION_STALE'), { nativeInputNotSubmitted: true });
    const key = session.peer;
    const previous = this.promptTails.get(key) ?? Promise.resolve();
    let release;
    const tail = new Promise(resolve => { release = resolve; });
    this.promptTails.set(key, tail);
    await previous;
    try {
      if (this.stopped || this.sessions.get(threadId) !== session || session.peer.closed)
        throw Object.assign(fault('PARTICIPATION_STALE'), { nativeInputNotSubmitted: true,
          retryable: !this.stopped && session.peer.closed });
      return await this.#promptOnce(threadId, session, text, { onInputSubmitted, route, beforeInput, images, onTiming });
    } finally {
      release();
      if (this.promptTails.get(key) === tail) this.promptTails.delete(key);
    }
  }

  async #promptOnce(threadId, session, text, { onInputSubmitted, route, beforeInput, images, onTiming }) {
    const projectId = session.projectId;
    const peer = session.peer;
    const insights = this.#runtimeOf(projectId);
    const turn = { sessionId: threadId, projectId, peer, process: session.process, insights, active: false, calls: new Map(),
      startedAt: new Date(), promptToken: null, ended: false, output: null, turnId: randomUUID(), statsLast: null, statsSampling: false,
      sourceDigest: createHash('sha256').update(String(text)).digest('hex'),
      thoughts: this.entries.receiver_thoughts === true && route.showThoughts === true ? new ThoughtBuffer() : null };
    this.turns.set(projectId, turn);
    turn.active = true;
    insights.beginNativeTurn({ turnId: turn.turnId });
    this.emit('native-turn-started', { threadId, turnId: turn.turnId });
    const baseline = await readProjectionCache(session.home, threadId);
    const started = performance.now();
    // Read before the prompt is submitted; the catch path needs the same baseline.
    let failureBaseline = null;
    try {
      await this.#primeUsage(projectId, threadId).catch(() => {});
      insights.startTurn();
      session.initialUsage = null;
      turn.baseline = baseline;
      turn.lastSnapshot = baseline;
      turn.statsLast = baseline?.stats ? baseline : null;
      const liveEntry = this.work.get(threadId);
      if (this.live?.enabled && liveEntry?.log && this.agentInfo?.name === 'deepseek-harness-acp'
        && supportsLiveActivity(this.installationVersion)) {
        turn.activityToken = randomUUID();
        turn.liveWork = new LiveWorkActivity(liveEntry.log, turn.activityToken, { secrets: this.#secretValues() });
        const subscribed = await session.process.subscribeActivity(threadId, turn.activityToken,
          { showThoughts: this.live.showThoughts(threadId) === true });
        if (!subscribed || turn.ended) {
          const token = turn.activityToken;
          turn.liveWork = null;
          turn.activityToken = null;
          if (subscribed) session.process.unsubscribeActivity(threadId, token);
        }
      }
      failureBaseline = await session.process.turnFailure(threadId).catch(() => null);
      if (session.extensions && typeof session.process?.inventory === 'function') {
        const snap = session.lastInventory;
        session.lastInventory = null;
        const prefetchedInventory = snap && snap.process === session.process
          && snap.extensions === session.extensions
          && performance.now() - snap.at <= 250
          ? snap.inventory : null;
        try {
          session.extensions.receipt = await new DshExtensions(this.config.extensions ?? []).verify(
            session.process, threadId, session.extensions, null, session.builtinServerNames ?? ['HarnessHub'],
            prefetchedInventory ? { prefetchedInventory } : undefined);
        } catch (error) {
          throw Object.assign(error, { nativeInputNotSubmitted: true });
        }
      }
      await beforeInput();
      // A queued live switch owns the newest intent; do not reapply an old
      // cached mode while it is still being confirmed.
      while (session.permissionTail) await session.permissionTail.catch(() => {});
      // Auto's native plugin can be disposed between turns, which resets its
      // preset to danger-full-access. Re-enter native admission and readback for
      // every input; a cached requested mode must never authorize that fallback.
      if (session.permissionMode) {
        try {
          await this.setPermissionMode(threadId, session.permissionMode);
        } catch (error) {
          throw Object.assign(fault('PERMISSION_MODE_UNCONFIRMED'), {
            nativeInputNotSubmitted: true, actualPermissionMode: error.actualPermissionMode ?? null });
        }
      }
      if (this.stopped || this.sessions.get(threadId) !== session || peer.closed)
        throw Object.assign(fault('PARTICIPATION_STALE'), { nativeInputNotSubmitted: true,
          retryable: !this.stopped && peer.closed });
      // The connector's synchronous fence can reject a stop/rebind before any RPC bytes are written.
      onInputSubmitted();
      const content = [{ type: 'text', text }];
      if (this.acceptsImages) {
        for (const image of images) {
          if (!Buffer.isBuffer(image?.bytes) || !image.bytes.length || typeof image.mediaType !== 'string') continue;
          content.push({ type: 'image', data: image.bytes.toString('base64'), mimeType: image.mediaType });
        }
      }
      // ACP responds to session/prompt when the turn finishes. Session updates
      // are the earliest evidence of native work before that response.
      turn.timing = startPromptTiming(onTiming);
      const prompt = peer.request('session/prompt', { sessionId: threadId, prompt: content });
      turn.promptPromise = prompt;
      turn.promptToken = peer.activePrompt(threadId);
      // Native projection flushes can land without a matching ACP usage_update.
      if (this.#sessionUsageEnabled() && (this.#runtimeV2Enabled() || this.entries.receiver_output_throughput === true)) {
        turn.progressTimer = setInterval(() => void this.#sampleProgress(projectId, threadId, turn, 1), 1000);
        turn.progressTimer.unref();
      }
      if (supportsPlanProgress(this.installationVersion) && typeof session.process.planProgressArm === 'function') {
        turn.planArm = randomUUID();
        void session.process.planProgressArm(threadId, turn.planArm).catch(() => {});
      }
      const result = await prompt;
      const nativeEndedAt = new Date();
      const interrupted = result?.stopReason === 'cancelled';
      turn.timing?.finish(interrupted ? 'interrupted' : 'completed');
      const thoughts = turn.thoughts?.chunkCount > 0 ? turn.thoughts.take() : null;
      // DSH's per-turn limits and refusals are settled stops with their own outcome,
      // not transport failures that should back the whole route off.
      const completed = !interrupted;
      const outcome = completed ? turnOutcome(result?.stopReason) : 'cancelled';
      insights.finishNativeTurn({ turnId: turn.turnId, status: interrupted ? 'interrupted' : completed ? 'completed' : 'failed' });
      insights.endTurn({ outcome, sampleId: turn.turnId });
      this.#finishTurn(turn, interrupted ? 'interrupted' : completed ? 'completed' : 'failed');
      await this.#settleUsage(projectId, threadId, baseline, outcome);
      insights.recordTurn?.(turn.startedAt, new Date(), performance.now() - started, outcome);
      this.emit('native-turn-completed', { threadId, turnId: turn.turnId,
        status: outcome === 'cancelled' ? 'interrupted' : outcome, endedAt: nativeEndedAt.toISOString() });
      return { status: completed ? 'completed' : interrupted ? 'interrupted' : 'failed',
        outcome: turnOutcome(result?.stopReason),
        finalAnswer: completed && turn.output?.textAfterTool === true && (turn.output?.toolsAfterSend ?? 0) === 0,
        answeredAfterSend: completed && turn.output?.textAfterTool === true && (turn.output?.toolsAfterSend ?? 0) > 0,
        ...(completed && thoughts ? { thoughts } : {}),
        stopReason: result?.stopReason ?? null };
    } catch (error) {
      const peerFailed = ['PROCESS_EXIT', 'PEER_CLOSED', 'PROCESS_IO_FAILED'].includes(error?.code);
      turn.timing?.finish(this.stopped && peerFailed ? 'interrupted' : 'failed');
      this.#finishTurn(turn, 'failed');
      if (error.nativeInputNotSubmitted) throw error;
      await this.#settleUsage(projectId, threadId, baseline, 'error').catch(() => {});
      // A connector stop closes the peer under an active prompt: that is our own
      // cancellation, not an agent crash, and the source turn is interrupted.
      if (this.stopped && peerFailed) {
        return { status: 'interrupted', stopReason: 'cancelled', finalAnswer: false, answeredAfterSend: false };
      }
      // Only native metadata can authorize an upstream retry; the RPC error alone cannot.
      if (!['PROCESS_EXIT', 'PEER_CLOSED', 'TIMEOUT', 'CLEANUP_FAILED', 'AUTH_REQUIRED'].includes(error?.code)) {
        const failure = await session.process.turnFailure(threadId).catch(() => null);
        if (recoverableTurnFailure(failureBaseline, failure, threadId)) {
          this.emit('native-turn-completed', { threadId, turnId: turn.turnId, status: 'failed', endedAt: new Date().toISOString() });
          return { status: 'failed', upstreamFailure: { code: failure.code, httpStatusCode: failure.status ?? null },
            finalAnswer: false, answeredAfterSend: false, stopReason: null };
        }
        // A native prompt RPC failure ends this turn; it is not a dead process.
        // Process/transport/cleanup/timeout errors stay fatal so the shared core can recover.
        this.emit('native-turn-completed', { threadId, turnId: turn.turnId, status: 'failed', endedAt: new Date().toISOString() });
        return { status: 'failed', finalAnswer: false, answeredAfterSend: false, stopReason: null };
      }
      error.sourceSubmitted = true;
      throw error;
    } finally {
      turn.timing?.close();
      if (this.turns.get(projectId) === turn) this.turns.delete(projectId);
    }
  }

  #finishTurn(turn, state) {
    if (turn.ended) return;
    clearInterval(turn.progressTimer);
    turn.ended = true;
    turn.active = false;
    if (turn.planArm) {
      turn.planArm = null;
      void turn.process?.planProgressDisarm?.(turn.sessionId).catch(() => {});
    }
    this.work.get(turn.sessionId)?.log?.endTurn?.();
    this.work.get(turn.sessionId)?.changed?.({ urgent: true });
    turn.liveWork?.finish(state === 'completed' ? 'completed' : state === 'cancelled' || state === 'interrupted' ? 'cancelled' : 'unknown');
    turn.liveWork = null;
    if (turn.activityToken) {
      turn.process?.unsubscribeActivity?.(turn.sessionId, turn.activityToken);
      turn.activityToken = null;
    }
    turn.insights.finishNativeTurn({ turnId: turn.turnId, status: state });
    this.emit('native-turn-finished', { threadId: turn.sessionId });
  }

  async #primeUsage(projectId, threadId) {
    const session = this.#sessionFor(threadId);
    const insights = this.#runtimeOf(projectId);
    const snapshot = await readProjectionCache(session.home, threadId);
    if (!snapshot || this.sessions.get(threadId) !== session || this.insights.get(projectId) !== insights) return;
    const usage = { sessionUsage: this.#sessionUsageEnabled() ? sessionCounters(snapshot.totals) : undefined,
      pressure: snapshot.pressure, breakdown: this.#runtimeV2Enabled() ? snapshot.breakdown : undefined,
      sessionCostUsage: this.#costEnabled() ? costCounters(snapshot.totals) : undefined };
    insights.setUsage(usage);
    this.emit('usage', { threadId, ...usage });
    return usage;
  }

  /**
   * The profile flushes on assistant/message. Read live counters on the ACP signal;
   * only settlement after the prompt may turn them into billable turn counters.
   */
  async #sampleProgress(projectId, threadId, turn, attempts = 5) {
    if (!this.#sessionUsageEnabled() || turn.statsSampling || !turn.active) return;
    const decode = this.#outputThroughputCallEnabled();
    const session = this.sessions.get(threadId);
    if (!session) return;
    turn.statsSampling = true;
    try {
      let snapshot = null;
      for (let attempt = 0; attempt < attempts; attempt += 1) {
        snapshot = await readProjectionCache(session.home, threadId);
        if (this.sessions.get(threadId) !== session || this.turns.get(projectId) !== turn || !turn.active) return;
        if (snapshot && (snapshot.tokenSeq != null && snapshot.tokenSeq > (turn.lastSnapshot?.tokenSeq ?? -1)
          || decode && snapshot.stats && (!turn.statsLast || snapshot.stats.ttftSteps > turn.statsLast.stats.ttftSteps))) break;
        if (attempt + 1 < attempts) await SLEEP(40);
      }
      if (!snapshot || turn.lastSnapshot && snapshot.createdAt !== turn.lastSnapshot.createdAt) return;
      const advanced = snapshot.totals && snapshot.tokenSeq > (turn.lastSnapshot?.tokenSeq ?? -1);
      const delta = decode && snapshot.stats ? statsDelta(turn.statsLast, snapshot) : null;
      if (snapshot.stats) turn.statsLast = snapshot;
      if (!advanced && !delta) return;
      const elapsed = Math.round(delta?.ms ?? 0);
      const usage = {
        callSample: elapsed > 0 ? {
          sample_id: randomUUID(), timing_basis: 'decode', scope: 'call', token_basis: 'main_loop_output',
          output_tokens: { value: delta.tokens, quality: 'reported', source: 'dsh.session_stats.decode_tokens' },
          elapsed_ms: { value: elapsed, quality: 'reported', source: 'dsh.session_stats.decode_ms' },
        } : null,
      };
      if (advanced) {
        turn.lastSnapshot = snapshot;
        usage.sessionUsage = sessionCounters(snapshot.totals);
        usage.sessionCostUsage = this.#costEnabled() ? costCounters(snapshot.totals) : undefined;
        usage.pressure = snapshot.pressure;
        usage.breakdown = this.#runtimeV2Enabled() ? snapshot.breakdown : undefined;
        if (this.entries.receiver_output_throughput_checkpoints === true) {
          usage.liveOutput = turnCounters(turn.baseline, snapshot)?.output ?? null;
          usage.receivedTick = performance.now();
        }
      }
      // The connector owns a different DshInsights instance from the native adapter.
      turn.insights.setUsage(usage);
      this.emit('usage', { threadId, ...usage, runtimeRefresh: true });
    } finally {
      turn.statsSampling = false;
    }
  }

  async #settleUsage(projectId, threadId, baseline, outcome) {
    const session = this.sessions.get(threadId);
    if (!session) return;
    const insights = this.#runtimeOf(projectId);
    let covered = null, settled = null, freshBreakdown = null;
    for (let attempt = 0; attempt < USAGE_SETTLE_ATTEMPTS; attempt += 1) {
      const snapshot = await readProjectionCache(session.home, threadId);
      if (this.sessions.get(threadId) !== session || this.insights.get(projectId) !== insights) return;
      if (snapshot) {
        if (baseline && snapshot.createdAt !== baseline.createdAt) break;
        if (snapshot.boundary?.openTurnStartSeq === null) settled = snapshot;
        if (this.#sessionUsageEnabled() || this.#costEnabled() || this.#ledgerUsageEnabled()) {
          if (cacheCoversTurn(baseline, snapshot)) { covered = snapshot; break; }
        }
        if (!this.#sessionUsageEnabled() && !this.#costEnabled() && !this.#ledgerUsageEnabled() && this.#runtimeV2Enabled() && snapshot.breakdown) {
          const advanced = !baseline || (Number.isSafeInteger(snapshot.seq) && Number.isSafeInteger(baseline.seq) && snapshot.seq > baseline.seq);
          if (advanced) { freshBreakdown = snapshot; break; }
        }
      }
      if (attempt < USAGE_SETTLE_ATTEMPTS - 1) await SLEEP(USAGE_SETTLE_MS);
    }
    const known = covered ?? settled;
    const usage = {
      sessionUsage: this.#sessionUsageEnabled() ? (known ? sessionCounters(known.totals) : undefined) : undefined,
      turnUsage: this.#sessionUsageEnabled() ? (covered ? turnCounters(baseline, covered) : null) : undefined,
      pressure: covered?.pressure,
      breakdown: this.#runtimeV2Enabled() ? (this.#sessionUsageEnabled() ? (covered ?? settled)?.breakdown : freshBreakdown?.breakdown) : undefined,
      costUsage: this.#costEnabled() ? (covered ? turnCostCounters(baseline, covered) : null) : undefined,
      sessionCostUsage: this.#costEnabled() ? (known ? costCounters(known.totals) : undefined) : undefined,
      ledgerUsage: this.#ledgerUsageEnabled() ? (covered ? turnCostCounters(baseline, covered) : null) : undefined,
      outcome,
    };
    if (this.sessions.get(threadId) !== session || this.insights.get(projectId) !== insights) return;
    insights.setUsage(usage);
    this.emit('usage', { threadId, ...usage });
  }

  get steeringUnsupported() { return this.nativeTurnSteering !== true; }

  steerTarget(threadId) {
    if (!this.nativeTurnSteering) return null;
    const turn = this.turnForThread(threadId);
    return turn?.active && turn.promptToken ? turn.turnId : null;
  }

  turnForThread(threadId) {
    return this.#turnOf(threadId);
  }

  async steer(threadId, expectedTurn, text, { eventId = null, sourceDigest = null } = {}) {
    if (!this.nativeTurnSteering) throw fault('STEERING_UNSUPPORTED');
    const session = this.#sessionFor(threadId);
    const turn = this.turnForThread(threadId);
    if (!turn?.active || turn.turnId !== expectedTurn || !turn.promptToken) return false;
    // The native bridge pins acceptance to the delivered prompt's digest, not the supplement's.
    const digest = turn.sourceDigest ?? sourceDigest;
    const settle = async current => {
      if (current === 'accepted') return true;
      if (current === 'rejected') return false;
      // 'queued' / 'unknown': ask by eventId rather than resending blind.
      for (let attempt = 0; attempt < 5; attempt += 1) {
        await delay(40);
        const status = await session.process.steeringStatus(threadId, eventId, {}).catch(() => null);
        if (status === 'accepted') return true;
        if (status === 'rejected') return false;
        if (!turn.active) break;
      }
      throw fault('STEERING_UNCONFIRMED');
    };
    try {
      return await settle(await session.process.steer(threadId, eventId, digest, text));
    } catch (error) {
      if (error?.code !== 'STEERING_UNCONFIRMED' || !eventId) throw error;
      // The native side may accept just after the lost reply: confirm by eventId.
      for (let attempt = 0; attempt < 12; attempt += 1) {
        const status = await session.process.steeringStatus(threadId, eventId, {}).catch(() => null);
        if (status === 'accepted') return true;
        if (status === 'rejected') return false;
        if (!turn.active) break;
        await delay(40);
      }
      throw error;
    }
  }

  async steeringStatus(threadId, eventId, options = {}) {
    const session = this.#sessionFor(threadId);
    return session.process.steeringStatus(threadId, eventId, options);
  }

  async cancel(threadId) {
    const session = this.sessions.get(threadId);
    if (!session || session.peer.closed) throw fault('CONTROL_UNAVAILABLE');
    const turn = this.#turnOf(threadId);
    const pending = turn?.promptPromise;
    session.peer.notify('session/cancel', { sessionId: threadId });
    if (!pending) return turn ? 'interrupted' : 'already_finished';
    try {
      const result = await confirmNativeCompletion(pending, 5000);
      return result?.stopReason === 'cancelled' ? 'interrupted' : 'already_finished';
    } catch (error) {
      // A native RPC error already ended this prompt while its failure metadata
      // is still settling. Stopping here prevents recovery of that finished turn.
      if (error?.code !== 'INTERRUPT_UNCONFIRMED' && !session.peer.closed) return 'interrupted';
      // A sent notification is not a native completion. Reclaim an unresponsive
      // managed peer so its unresolved prompt cannot pin the route's queue forever,
      // but keep the stop receipt unconfirmed and never replay the submitted input.
      if (error?.code === 'INTERRUPT_UNCONFIRMED')
        await session.process.stop({ graceMs: 1000, termMs: 500, killMs: 500 });
      throw fault('INTERRUPT_UNCONFIRMED');
    }
  }

  beginShutdown() {
    this.shuttingDown = true;
    for (const timer of this.idleTimers.values()) clearTimeout(timer);
    this.idleTimers.clear();
    for (const session of this.idle.values()) clearTimeout(session.idleTimer);
  }

  async close(threadId, { keepNative = false } = {}) {
    this.globalDead = this.globalDead.filter(session => session.sessionId !== threadId);
    const session = this.sessions.get(threadId) ?? this.idle.get(threadId);
    if (!session) return;
    if (!session.peer) { this.idle.delete(threadId); return; }
    if (session.closing) return session.closing;
    clearTimeout(session.idleTimer);
    const turn = this.#turnOf(threadId);
    if (turn?.active && !session.peer.closed) {
      try { session.peer.notify('session/cancel', { sessionId: threadId }); } catch { /* already gone */ }
    }
    this.sessions.delete(threadId);
    if (this.active.get(threadId) === session) this.active.delete(threadId);
    this.work.delete(threadId);
    // The process is about to stop: do not spend one close-RPC timeout per session.
    if (this.shuttingDown) return;
    // A suspended branch keeps its native session open so switching back reattaches it:
    // DSH rejects session/resume for a session that is already active on this peer.
    if (keepNative) {
      this.idle.set(threadId, session);
      if (this.#resident() && session.peer === this.globalPeer) this.#parkSession(session);
    } else {
      this.idle.delete(threadId);
      if (!session.peer.closed && this.capabilities?.sessionCapabilities?.close !== undefined)
        await session.peer.request('session/close', { sessionId: threadId }, 15000).catch(() => {});
    }
    const key = session.process === this.globalProcess ? null : session.projectId;
    this.#scheduleIdle(key);
  }

  async stop() {
    // Shutdown owns the native processes: do not wait for per-session close RPCs first.
    // A wedged peer would otherwise hold the connector for one timeout per session.
    this.stopped = true;
    this.beginShutdown();
    this.recoveryAbort.abort();
    const pending = [...this.retiring.values()];
    if (this.standby) pending.push(this.#discardStandby(this.standby));
    await Promise.allSettled(pending);
    const closing = [...this.idle.values()].map(session => session.closing).filter(Boolean);
    this.sessions.clear();
    this.active.clear();
    this.idle.clear();
    await Promise.allSettled([...this.scoped.keys()].map(projectId => this.#stopScoped(projectId)));
    await this.globalProcess?.stop({ graceMs: 1000, termMs: 500, killMs: 500 }).catch(() => {});
    await this.globalWarmup?.catch(() => {});
    await Promise.allSettled(closing);
    this.globalPeer = null;
    this.globalProcess = null;
  }

  async readQuotaSnapshot() {
    if (this.config.quotasEnabled === false) return null;
    if (!this.apiKey) throw fault('QUOTA_UNSUPPORTED');
    const meters = await fetchDeepSeekBalance({ url: this.config.quotaBalanceUrl, apiKey: this.apiKey });
    return { observed_at: new Date().toISOString(), stale_after_seconds: this.config.quotaStaleAfterSeconds ?? 900, meters };
  }

  #onLiveActivity(proc, frame) {
    const projectId = this.#projectIdOf(frame?.sessionId);
    const turn = projectId ? this.turns.get(projectId) : null;
    const entry = turn ? this.work.get(turn.sessionId) : null;
    if (!this.live?.enabled || this.stopped || !turn?.active || turn.ended || !turn.liveWork
      || turn.process !== proc || turn.activityToken !== frame.token || turn.sessionId !== frame.sessionId
      || this.sessions.get(frame.sessionId)?.peer !== proc.peer || !frame.update) return;
    if (turn.liveWork.apply(frame.update)) entry?.changed?.({});
  }

  #onNotification(frame, peer) {
    if (frame.method === '_harnesshub/subagent_operation') {
      const sessionId = frame.params?.sessionId;
      if (this.stopped || !this.#backgroundWanted() || this.sessions.get(sessionId)?.peer !== peer) return;
      const entry = this.work.get(sessionId);
      if (entry?.adapter.applySubagentOperation(frame.params)) entry.changed?.({});
      return;
    }
    if (frame.method === '_harnesshub/background_job') {
      const job = parseBackgroundJob(frame.params);
      const projectId = job ? this.#projectIdOf(job.sessionId) : null;
      if (!projectId || this.sessions.get(job.sessionId)?.peer !== peer || !this.#backgroundWanted()) return;
      const entry = this.work.get(job.sessionId);
      if (entry?.adapter) {
        const result = entry.adapter.applyBackgroundJob(job);
        if (result.changed) entry.changed?.({ urgent: result.urgent });
      }
      return;
    }
    if (frame.method !== 'session/update') return;
    const update = frame.params?.update;
    const sessionId = frame.params?.sessionId;
    const projectId = this.#projectIdOf(sessionId);
    if (projectId === undefined || !update) return;
    const session = this.sessions.get(sessionId);
    if (!session || session.peer !== peer) return;
    const turn = this.turns.get(projectId);
    if (turn?.active && turn.sessionId === sessionId) {
      if (turn.timing && !turn.timing.progressSeen && turn.promptToken && peer.activePrompt(sessionId) === turn.promptToken) {
        const kind = acpPromptProgressKind(update);
        if (kind && (kind !== 'tool' || !this.seenToolCalls.get(sessionId)?.has(update.toolCallId))) turn.timing.progress(kind);
      }
      noteTurnOutput(turn, update);
      if (update.sessionUpdate === 'agent_thought_chunk' && turn.thoughts) turn.thoughts.append(update.content?.text);
    }
    if (update.sessionUpdate === 'usage_update') {
      this.#runtimeOf(projectId).setUsage({ usage: update });
      this.emit('usage', { threadId: sessionId, usage: update, runtimeRefresh: true });
      if (turn?.active && turn.sessionId === sessionId) void this.#sampleProgress(projectId, sessionId, turn);
    }
    if (typeof update.toolCallId === 'string' && update.toolCallId.length > 0 && update.toolCallId.length <= 256 && !/[\x00-\x1f\x7f]/.test(update.toolCallId)) {
      if (update.sessionUpdate === 'tool_call') {
        let seen = this.seenToolCalls.get(sessionId);
        if (!seen) { seen = new Set(); this.seenToolCalls.set(sessionId, seen); }
        const replay = seen.has(update.toolCallId);
        if (seen.size < 10000) seen.add(update.toolCallId);
        const existing = turn?.calls.get(update.toolCallId);
        if (existing) existing.valid = false;
        else if (turn?.active && !replay) {
          const context = { installationVersion: this.installationVersion, agentInfo: this.agentInfo, update,
            secrets: this.#secretValues(), cwd: session.cwd };
          turn.calls.set(update.toolCallId, { valid: true, claimed: false, review: commandReview(context),
            description: commandApprovalDescription(context) });
        }
      } else if (update.sessionUpdate === 'tool_call_update') {
        const call = turn?.calls.get(update.toolCallId);
        if (call && (['title', 'kind', 'locations', 'rawInput'].some(key => key in update) || ['completed', 'failed'].includes(update.status))) call.valid = false;
      }
    }
    if (['tool_call', 'tool_call_update'].includes(update.sessionUpdate) && typeof update.toolCallId === 'string') {
      if ('title' in update) this.toolTitles.set(`${sessionId}:${update.toolCallId}`, update.title ?? null);
      if (update.sessionUpdate === 'tool_call' || ['kind', 'locations', 'rawInput'].some(key => key in update)) {
        this.toolFingerprints.set(`${sessionId}:${update.toolCallId}`, createHash('sha256').update(JSON.stringify({
          kind: update.kind, locations: update.locations, rawInput: update.rawInput })).digest('hex'));
      }
      if (this.toolTitles.size > 500) this.toolTitles.delete(this.toolTitles.keys().next().value);
      if (this.toolFingerprints.size > 500) this.toolFingerprints.delete(this.toolFingerprints.keys().next().value);
    }
    const entry = this.work.get(sessionId);
    // Live display is the single source for thought text while its stream is subscribed:
    // the committed ACP chunk still feeds the Hub's ThoughtBuffer, never the panel twice.
    const liveThought = update.sessionUpdate === 'agent_thought_chunk'
      && (turn?.liveWork || !turn?.active || turn.sessionId !== sessionId);
    if (entry?.adapter && this.entries.receiver_work === true && !liveThought) {
      const result = entry.adapter.apply(update);
      if (result.changed) entry.changed?.({ urgent: result.urgent });
    }
    if (update.sessionUpdate === 'tool_call' || update.sessionUpdate === 'tool_call_update') {
      this.#toolActivityOf(projectId).note({ toolCallId: update.toolCallId, kind: update.kind, status: update.status });
      this.emit('metric-item', { threadId: sessionId, turnId: turn?.turnId, itemId: update.toolCallId,
        phase: ['completed', 'failed', 'cancelled'].includes(update.status) ? 'completed' : 'started',
        tool: { toolCallId: update.toolCallId, kind: update.kind, status: update.status } });
    } else if (update.sessionUpdate === 'config_option_update') {
      if (session) session.configOptions = update.configOptions;
      const metadata = { configOptions: update.configOptions,
        model: update.configOptions?.find(option => option?.id === 'model')?.currentValue ?? null,
        reasoningEffort: update.configOptions?.find(option => option?.id === 'reasoning_effort')?.currentValue ?? null };
      this.#runtimeOf(projectId).setMetadata(metadata);
      this.emit('metadata', { threadId: sessionId, ...metadata });
    }
  }

  #onRequest(frame, respond, request, peer) {
    if (frame.method !== 'session/request_permission') {
      respond(undefined, { code: -32601, message: 'Unsupported client method' });
      return;
    }
    const sessionId = frame.params?.sessionId;
    const session = this.sessions.get(sessionId);
    const permissionEpoch = session?.permissionEpoch ?? 0;
    const projectId = this.#projectIdOf(sessionId);
    const turn = projectId ? this.turns.get(projectId) : null;
    const toolCallId = frame.params?.toolCall?.toolCallId;
    const call = turn?.calls.get(toolCallId);
    if (!projectId || !turn?.active || turn.sessionId !== sessionId || !session || session.peer !== peer || session.permissionChanging ||
      !call?.valid || call.claimed || !request?.isPending()
      || request.promptToken !== turn.promptToken) {
      respond({ outcome: { outcome: 'cancelled' } });
      return;
    }
    call.claimed = true;
    call.pending = true;
    const options = Array.isArray(frame.params?.options) ? frame.params.options : [];
    const allow = options.find(option => option?.kind === 'allow_once');
    const reject = options.find(option => option?.kind === 'reject_once');
    const reply = decision => {
      if (!call.pending || !request.isPending()) return false;
      const current = this.sessions.get(sessionId) === session && !session.permissionChanging &&
        (session.permissionEpoch ?? 0) === permissionEpoch && this.turns.get(projectId) === turn && turn.active;
      let result;
      if (decision === 'accept' || decision === 'acceptForSession') result = allow && current
        ? { outcome: { outcome: 'selected', optionId: allow.optionId } } : { outcome: { outcome: 'cancelled' } };
      else if (decision === 'decline' && reject) result = { outcome: { outcome: 'selected', optionId: reject.optionId } };
      else result = { outcome: { outcome: 'cancelled' } };
      const written = respond(result);
      call.pending = false;
      if (decision !== 'accept' && decision !== 'acceptForSession') turn.permissionDenied = true;
      return written;
    };
    call.cancel = () => reply('cancel');
    const requestView = {
      threadId: sessionId, turnId: turn.turnId,
      kind: call.review?.tool === 'command' ? 'command' : 'tool',
      review: call.review ? { ...call.review, description: call.description ?? call.review.description ?? null } : null,
      reviewUnavailable: call.review ? null : 'unavailable',
      description: call.description, decisions: ['accept', 'acceptForSession', 'decline'],
      isCurrent: () => this.turns.get(projectId) === turn && turn.active && call.pending && request.isPending() &&
        this.sessions.get(sessionId) === session && !session.permissionChanging && (session.permissionEpoch ?? 0) === permissionEpoch,
      respond: reply,
      nativeRef: `acp:${toolCallId}`,
      options,
    };
    this.emit('approval', requestView);
  }
}
