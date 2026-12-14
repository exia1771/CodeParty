// Receiver-owned native control channel. Only the child process inherits fd 3.
// It registers no model tools. Controls use fd 3; armed live-display notifications
// share ACP stdout so native updates and their committed completion stay ordered.
import { Socket } from 'node:net';
import { createInterface } from 'node:readline';
import { realpath } from 'node:fs/promises';
import { realpathSync, readFileSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { createRequire } from 'node:module';
import { pathToFileURL } from 'node:url';
import { dirname, join } from 'node:path';
import { NativeLiveActivity } from './live-activity.mjs';
import { NativeBackgroundJobs, backgroundJobProjection, backgroundJobSnapshot, readCommandJobResult, restoreCommandJobResult } from './background-jobs.mjs';
import { NativeSubagents, catalogSubagent, readSubagentOperations, recoverSubagents } from './subagents.mjs';
import { supportsNativeBackgroundCommands, supportsNativeSubagents } from '../background-jobs.mjs';
import { PlanProgressTracker, supportsPlanProgress } from './plan-progress.mjs';
import { createPlanProgressHook } from './plan-progress-hook.mjs';

export const name = 'harnesshub-extension-inventory';
export const inject = ['agents', 'skills', 'tools', 'mcpResources', 'permissionPresets', 'sandboxPolicy', 'approval', 'sessions', 'sessionProjections'];

// DSH 0.3 exposes the agent's visible tool definitions through getAll(scope).
export function visibleMcpTools(registry, agent) {
  const names = typeof registry.view === 'function'
    ? [...registry.view(agent).visible.keys()]
    : registry.getAll(agent).map(tool => tool.name);
  return names.filter(name => name.startsWith('mcp__')).sort();
}

const modes = new Map([
  // Hub's existing automatic button selects DSH's native Auto, including its full
  // host execution scope. Auto is available only while the official reviewer is live.
  ['workspace_write', { preset: 'auto', sandboxMode: 'danger-full-access', approvalPolicy: 'ask' }],
  ['full_access', { preset: 'danger-full-access', sandboxMode: 'danger-full-access', approvalPolicy: 'never' }],
]);

/** Apply the native preset through its canonical setters, then independently verify every effective knob. */
export async function applySessionPermissionMode({ agent, presets, sandbox, approval, sessions, isCurrent = () => true }, request) {
  const mode = modes.get(request.mode);
  const live = () => isCurrent() && ['idle', 'running'].includes(agent?.status);
  if (!mode || typeof request.cwd !== 'string' || !live()) throw new Error();
  const { preset, sandboxMode, approvalPolicy } = mode;
  const session = agent.session;
  const expectedRoot = await realpath(request.cwd);
  const workspaceRoot = await realpath(sandbox.resolve({ session }).workspaceRoot);
  if (workspaceRoot !== expectedRoot || !live() || agent.session !== session || !presets.names.includes(preset)) throw new Error();
  // PermissionPresetService.set() updates each knob through its own setter even when
  // current() already returns the desired identity. Never skip that native repair path.
  presets.set(session, preset);
  await sessions.flush(session);
  const effective = sandbox.resolve({ session });
  const [effectiveRoot, requestedRoot] = await Promise.all([realpath(effective.workspaceRoot), realpath(request.cwd)]);
  const confirmed = sandbox.resolve({ session });
  // 0.2.2 exposes the canonical reader. Older verified adapters used this exact
  // override/config expression; do not infer a policy when neither reader exists.
  const policy = typeof approval.effectivePolicy === 'function' ? approval.effectivePolicy(session)
    : typeof approval.overrideOf === 'function' ? approval.overrideOf(session) ?? approval.config?.policy ?? 'ask' : null;
  if (!live() || agent.session !== session || !presets.names.includes(preset) || presets.current(session) !== preset ||
      confirmed.mode !== sandboxMode || policy !== approvalPolicy || confirmed.workspaceRoot !== effective.workspaceRoot ||
      effectiveRoot !== expectedRoot || requestedRoot !== expectedRoot) throw new Error();
  return { permission_mode: request.mode };
}

/** Read effective native state without changing or admitting a preset. */
export async function readSessionPermissionMode({ agent, presets, sandbox, approval, isCurrent = () => true }, request) {
  const session = agent?.session;
  const live = () => isCurrent() && agent?.session === session && ['idle', 'running'].includes(agent?.status);
  if (!live() || typeof request.cwd !== 'string') throw new Error();
  const expectedRoot = await realpath(request.cwd);
  const initial = sandbox.resolve({ session });
  const actualRoot = await realpath(initial.workspaceRoot);
  const confirmed = sandbox.resolve({ session });
  const policy = typeof approval.effectivePolicy === 'function' ? approval.effectivePolicy(session)
    : typeof approval.overrideOf === 'function' ? approval.overrideOf(session) ?? approval.config?.policy ?? 'ask' : null;
  if (!live() || actualRoot !== expectedRoot || confirmed.workspaceRoot !== initial.workspaceRoot) throw new Error();
  const preset = presets.current(session);
  const selected = [...modes].find(([, mode]) => presets.names.includes(mode.preset) && preset === mode.preset &&
    confirmed.mode === mode.sandboxMode && policy === mode.approvalPolicy);
  return { permission_mode: selected?.[0] ?? null };
}
const UUID = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i;
const STEERING_ID = /^89d3e060-[a-f0-9]{4}-8[a-f0-9]{3}-a[a-f0-9]{3}-[a-f0-9]{12}$/;
const TRANSIENT_FAILURES = new Set(['SERVER', 'STREAM_CLOSED', 'TRANSPORT', 'TIMEOUT', 'RATE_LIMIT', 'EMPTY_RESPONSE']);
const TRANSIENT_STATUSES = new Set([429, 500, 502, 503, 504]);
const count = value => Number.isSafeInteger(value) && value >= 0;

// Never retain the native error/message: only a bounded vocabulary crosses fd 3.
export class TurnFailureMetadata {
  #sessions = new WeakMap();

  observe(session, event) {
    if (!session || !count(event?.seq)) return;
    let state = this.#sessions.get(session);
    if (!state) { state = { cursor: 0, turn: null, failure: null }; this.#sessions.set(session, state); }
    if (event.seq <= state.cursor) return;
    state.cursor = event.seq;
    if (!['turn/start', 'turn/end'].includes(event.type) || !count(event.data?.turn)) return;
    state.turn = event.data.turn;
    state.failure = null;
    const reason = event.data?.reason;
    if (event.type !== 'turn/end' || reason?.kind !== 'error' || !count(event.time)) return;
    const error = reason.error;
    let code = TRANSIENT_FAILURES.has(error?.code) ? error.code : 'UNKNOWN';
    const status = TRANSIENT_STATUSES.has(error?.status) ? error.status : null;
    if (code === 'SERVER' && status === null) code = 'UNKNOWN';
    state.failure = { seq: event.seq, time: event.time, code, status: code === 'UNKNOWN' ? null : status };
  }

  snapshot(session) {
    const state = this.#sessions.get(session);
    return { sessionId: session.id, cursor: Math.max(state?.cursor ?? 0, count(session.seq) ? session.seq : 0),
      turn: state?.turn ?? null, seq: state?.failure?.seq ?? null, time: state?.failure?.time ?? null,
      code: state?.failure?.code ?? null, status: state?.failure?.status ?? null };
  }
}

function steeringMessageId(eventId) {
  const hash = createHash('sha256').update(eventId.toLowerCase()).digest('hex');
  return `89d3e060-${hash.slice(0, 4)}-8${hash.slice(4, 7)}-a${hash.slice(7, 10)}-${hash.slice(10, 22)}`;
}

/**
 * Where DSH's own `@deepseek-ai/dsh-llm` lives, seen from its entry script. DSH is normally started through npm's
 * `bin/dsh` symlink and Node keeps that path in `process.argv[1]`; resolving from the symlink's directory finds no
 * `node_modules`, so `turn_steering` was reported false and in-turn delivery silently never ran. Resolve from the real
 * file first, then from the path as given. Null when neither resolves.
 */
export function dshLlmEntry(entry = process.argv[1]) {
  let real = null;
  try { real = realpathSync(entry); } catch { /* keep the given path */ }
  for (const from of new Set([real, entry].filter(Boolean))) {
    try { return createRequire(from).resolve('@deepseek-ai/dsh-llm'); } catch { /* try the next */ }
  }
  return null;
}

/** The installed native Agent release, or null when it cannot be resolved. */
function nativeAgentRelease(entry = process.argv[1]) {
  let real = null;
  try { real = realpathSync(entry); } catch { /* try the launcher path */ }
  for (const from of new Set([real, entry].filter(Boolean))) {
    try {
      const agent = createRequire(from).resolve('@deepseek-ai/dsh-agent');
      const manifest = JSON.parse(readFileSync(join(dirname(agent), '..', 'package.json'), 'utf8'));
      if (manifest.name === '@deepseek-ai/dsh-agent') return manifest.version;
    } catch { /* unsupported native installations retain committed ACP activity */ }
  }
  return null;
}

/** This hook was source-checked and probed for this exact native Agent release. */
export function nativeLiveActivitySupported(entry = process.argv[1]) {
  return nativeAgentRelease(entry) === '0.2.2-rc.1';
}

/** `agent/pre-step` logged-message injection was source-checked for this same release. */
export function nativePlanProgressSupported(entry = process.argv[1]) {
  return supportsPlanProgress(nativeAgentRelease(entry));
}

export async function apply(ctx) {
  const agents = ctx.agents;
  const presets = ctx.permissionPresets;
  const sandbox = ctx.sandboxPolicy;
  const approval = ctx.approval;
  const sessions = ctx.sessions;
  const projections = ctx.sessionProjections;
  const steering = new WeakMap();
  const admitted = new WeakMap();
  const turnFailures = new TurnFailureMetadata();
  const planProgress = nativePlanProgressSupported() ? new PlanProgressTracker() : null;
  // Receiver-armed sessions only; an unarmed native session (other clients, a
  // controlled route whose connector did not arm this turn) must never see it.
  const planArms = new WeakMap();
  let liveActivity;
  let backgroundJobs;
  let subagents;
  let backgroundProjection = Promise.resolve(null);
  let activityDrain;
  const messageFactory = async () => {
    try {
      const module = dshLlmEntry();
      if (!module) return null;
      const { createUserMessage } = await import(pathToFileURL(module).href);
      return typeof createUserMessage === 'function' ? createUserMessage : null;
    } catch { return null; }
  };
  let createMessage;
  // DSH holds the restored inbox until these listeners settle. Remove only our
  // reserved message IDs, which may survive an abrupt receiver/native exit.
  ctx.on?.('agent/created', ({ agent }) => {
    for (const message of agent.inbox.nextStep) {
      if (STEERING_ID.test(message.id)) agent.inbox.remove(message.id);
    }
  });
  ctx.on?.('agent/disposed', ({ agent }) => {
    if (planArms.get(agent.session)?.agent === agent) planArms.delete(agent.session);
  }, { global: true });
  // Bounded long-turn progress check: only formal todo/write and tool/result
  // events feed it; the reminder is appended to the next step as a logged
  // user-role message from the receiver, never as a new prompt or Exia turn.
  if (planProgress) {
    ctx.on?.('agent/pre-step', createPlanProgressHook({
      agents, arms: planArms, tracker: planProgress,
      getCreateMessage: async () => {
        createMessage ??= await messageFactory();
        return createMessage;
      },
    }));
  }
  ctx.on?.('session/event', (session, event) => {
    planProgress?.observe(session, event);
    if (event.type === 'turn/end') planArms.delete(session);
    turnFailures.observe(session, event);
    liveActivity?.observeSession(session, event);
    backgroundJobs?.observeSession(session, event);
    if (!projections || !['user/message', 'turn/end'].includes(event.type)) return;
    const turn = event.type === 'user/message' ? projections.stateOf(session, 'turnBoundary')?.lastTurn : event.data.turn;
    // The receiver sends its identifying text before any image blocks.
    if (event.type === 'user/message' && event.data.source?.kind === 'user' &&
        event.data.content?.[0]?.type === 'text' && typeof event.data.content[0].text === 'string') {
      const previous = admitted.get(session);
      if (previous?.turn !== turn) admitted.set(session, { turn, digest: createHash('sha256').update(event.data.content[0].text).digest('hex') });
    }
    if (event.type === 'turn/end') admitted.delete(session);
    const pending = steering.get(session);
    if (!pending) return;
    for (const request of pending.values()) {
      if (request.state !== 'queued' || request.turn !== turn) continue;
      if (event.type === 'user/message' && request.messageId === event.data.id) request.state = 'accepted';
      else if (event.type === 'turn/end') {
        request.state = 'unknown';
        // A rejected pre-step or a late enqueue must never carry the input into another turn.
        if (agents.get(session.id)?.inbox.remove(request.messageId)) request.state = 'rejected';
      }
    }
  });
  const socket = new Socket({ fd: 3, readable: true, writable: true });
  socket.on('error', () => {});
  const release = nativeAgentRelease();
  const namedSubagents = release === '0.2.2-rc.5';
  const catalog = namedSubagents ? session => {
    try { return projections?.snapshot?.(session, ['subagentCatalog'])?.values?.subagentCatalog; }
    catch { return null; }
  } : null;
  const sendBackground = frame => process.stdout.write(JSON.stringify({
    jsonrpc: '2.0', method: '_harnesshub/background_job', params: frame,
  }) + '\n');
  if (supportsNativeBackgroundCommands(release) && typeof ctx.on === 'function') {
    backgroundJobs = new NativeBackgroundJobs({ send: sendBackground });
  }
  if (supportsNativeSubagents(release) && typeof ctx.on === 'function') {
    try {
      const carrierKeyOf = namedSubagents ? null
        : (await import(pathToFileURL(createRequire(dshLlmEntry()).resolve('@deepseek-ai/dsh-scope')).href)).carrierKeyOf;
      const sendOperation = frame => process.stdout.write(JSON.stringify({
        jsonrpc: '2.0', method: '_harnesshub/subagent_operation', params: frame,
      }) + '\n');
      subagents = new NativeSubagents({ send: sendBackground, sendOperation, agents, catalog });
      // rc.5 scopes callbacks to the tree root and carries the direct parent in the event.
      function parentOf(ctx, info) { return namedSubagents ? agents.get(info?.parentSessionId) : carrierKeyOf(ctx); }
      ctx.on('subagent/start', function(info) { subagents.observeStart(parentOf(this, info), info); }, { global: true });
      ctx.on('subagent/end', function(info) { subagents.observeEnd(parentOf(this, info), info); }, { global: true });
      ctx.on('session/event', (session, event) => subagents.observeSession(session, event), { global: true });
    } catch { /* Unverified native installations retain standard ACP handling. */ }
  }
  if ((backgroundJobs || subagents) && typeof projections?.register === 'function') {
    backgroundProjection = (async () => {
      const entry = dshLlmEntry();
      if (!entry) return null;
      const module = await import(pathToFileURL(createRequire(entry).resolve('zod')).href);
      return projections.register(backgroundJobProjection(module.z ?? module.default, { namedSubagents }));
    })().catch(() => null);
  }
  if (release === '0.2.2-rc.1' && typeof ctx.on === 'function') {
    liveActivity = new NativeLiveActivity({ send: frame => process.stdout.write(JSON.stringify({
      jsonrpc: '2.0', method: '_harnesshub/activity', params: frame,
    }) + '\n') });
    ctx.on('agent/assistant-stream', ({ agent, frame }) => liveActivity.observeStream(agent, frame), { global: true });
    ctx.on('agent/disposed', ({ agent }) => liveActivity.disposed(agent), { global: true });
    activityDrain = () => liveActivity.drain();
    process.stdout.on('drain', activityDrain);
  }
  socket.on('close', () => { liveActivity?.close(); backgroundJobs?.close(); subagents?.close(); });
  const lines = createInterface({ input: socket });
  lines.on('error', () => {});
  let tail = Promise.resolve();
  lines.on('line', line => {
    tail = tail.then(async () => {
      let request;
      try {
        if (line.length > 512 * 1024) throw new Error();
        request = JSON.parse(line);
        if (!Number.isSafeInteger(request.id)) throw new Error();
        const reply = result => socket.write(JSON.stringify({ id: request.id, result }) + '\n');
        if (request.operation === 'permission_capabilities') {
          createMessage ??= projections ? await messageFactory() : null;
          reply({ permission_modes: [...modes].filter(([, { preset }]) => presets.names.includes(preset)).map(([mode]) => mode),
            turn_steering: createMessage !== null });
          return;
        }
        if (typeof request.sessionId !== 'string') throw new Error();
        const agent = agents.get(request.sessionId);
        if (!agent) throw new Error();
        if (request.operation === 'background_job_snapshot') {
          const children = catalog?.(agent.session);
          const taskId = id => namedSubagents ? catalogSubagent(children, 'id', id)?.name : id;
          const snapshot = backgroundJobSnapshot(await backgroundProjection, agent.session, request.jobIds, taskId);
          if (!snapshot) throw new Error();
          const candidates = snapshot.jobs.filter(job => job.kind === 'subagent');
          if (candidates.length) {
            const recovered = await recoverSubagents({ query: ctx.get('sessionQuery'), agents, parent: agent, jobs: candidates,
              signal: AbortSignal.timeout(4000) });
            const visible = recovered.filter(job => !agents.get(job.jobId)).map(job => ({ ...job, jobId: taskId(job.jobId) }));
            snapshot.jobs = [...snapshot.jobs.filter(job => job.kind !== 'subagent'), ...visible];
          }
          if (agents.get(request.sessionId) !== agent) throw new Error();
          reply(snapshot);
          return;
        }
        if (request.operation === 'background_job_result') {
          if (!backgroundJobs || typeof request.restore !== 'boolean') throw new Error();
          let result = readCommandJobResult(ctx.get('jobs'), request.sessionId, request.jobId);
          if (!result && request.restore) {
            const snapshot = backgroundJobSnapshot(await backgroundProjection, agent.session, [request.jobId]);
            result = await restoreCommandJobResult({ query: ctx.get('sessionQuery'), job: snapshot?.jobs[0], signal: AbortSignal.timeout(4000) });
          }
          if (agents.get(request.sessionId) !== agent) throw new Error();
          reply(result);
          return;
        }
        if (request.operation === 'subagent_operation_snapshot') {
          if (!subagents) throw new Error();
          const childId = namedSubagents ? catalogSubagent(catalog(agent.session), 'name', request.childId)?.id : request.childId;
          const operations = await readSubagentOperations({ query: ctx.get('sessionQuery'), agents, parent: agent,
            childId, signal: AbortSignal.timeout(4000) });
          if (!operations || agents.get(request.sessionId) !== agent) throw new Error();
          reply({ sessionId: request.sessionId, childId: request.childId, operations });
          return;
        }
        if (request.operation === 'activity_subscribe') {
          if (!liveActivity?.subscribe(agent, { token: request.token, showThoughts: request.showThoughts })) throw new Error();
          reply({ live_activity: true });
          return;
        }
        if (request.operation === 'activity_unsubscribe') {
          liveActivity?.unsubscribe(request.sessionId, request.token);
          reply({ live_activity: liveActivity !== undefined });
          return;
        }
        if (request.operation === 'turn_failure') {
          reply(turnFailures.snapshot(agent.session));
          return;
        }
        if (request.operation === 'plan_progress_arm' || request.operation === 'plan_progress_disarm') {
          if (!planProgress) throw new Error();
          if (request.operation === 'plan_progress_disarm') {
            planArms.delete(agent.session);
            reply({ armed: false, sessionId: request.sessionId });
            return;
          }
          if (typeof request.token !== 'string' || request.token.length === 0 || request.token.length > 128) throw new Error();
          planArms.set(agent.session, { token: request.token, agent });
          reply({ armed: true, sessionId: request.sessionId });
          return;
        }
        if (request.operation === 'steer' || request.operation === 'steer_status') {
          if (!UUID.test(request.eventId)) throw new Error();
          const session = agent.session;
          let pending = steering.get(session);
          const existing = pending?.get(request.eventId);
          if (request.operation === 'steer_status') {
            if (request.release === true && existing) {
              if (existing.state === 'queued') existing.state = agent.inbox.remove(existing.messageId) ? 'rejected' : 'unknown';
              pending.delete(request.eventId);
            }
            reply({ state: existing?.state ?? 'unknown' });
            return;
          }
          createMessage ??= projections ? await messageFactory() : null;
          const boundary = projections?.stateOf(session, 'turnBoundary');
          const source = admitted.get(session);
          if (existing) { reply({ state: existing.state }); return; }
          if (!createMessage || !Number.isSafeInteger(boundary?.openTurnStartSeq) || agent.status !== 'running' ||
              !source || source.turn !== boundary.lastTurn || source.digest !== request.sourceDigest ||
              typeof request.text !== 'string' || !request.text.trim() || request.text.length > 65536 || (pending?.size ?? 0) >= 64) {
            reply({ state: 'rejected' });
            return;
          }
          if (!pending) { pending = new Map(); steering.set(session, pending); }
          const message = { ...createMessage({ content: [{ type: 'text', text: request.text }], source: { kind: 'user' } }),
            id: steeringMessageId(request.eventId) };
          pending.set(request.eventId, { turn: boundary.lastTurn, messageId: message.id, state: 'queued' });
          agent.inject(message);
          reply({ state: 'queued' });
          return;
        }
        if (request.operation === 'permission_mode') {
          reply(await applySessionPermissionMode({ agent, presets, sandbox, approval, sessions,
            isCurrent: () => agents.get(request.sessionId) === agent }, request));
          return;
        }
        if (request.operation === 'permission_mode_state') {
          reply(await readSessionPermissionMode({ agent, presets, sandbox, approval,
            isCurrent: () => agents.get(request.sessionId) === agent }, request));
          return;
        }
        if (request.operation !== undefined) throw new Error();
        const snapshot = await ctx.skills.snapshot({ scope: agent, cwd: agent.session.header.cwd });
        const servers = [...ctx.mcpResources.layers.merge(agent, layer => layer.servers).keys()].sort();
        const tools = visibleMcpTools(ctx.tools, agent);
        const skills = snapshot.skills.map(skill => ({ name: skill.name, path: skill.path, provider: skill.provider })).sort((a, b) => a.path < b.path ? -1 : 1);
        reply({ complete: snapshot.complete === true, servers, tools, skills });
      } catch {
        socket.write(JSON.stringify({ id: request?.id ?? null, error: 'EXTENSIONS_UNCONFIRMED' }) + '\n');
      }
    }).catch(() => {});
  });
  ctx.effect(() => () => {
    if (activityDrain) process.stdout.off('drain', activityDrain);
    liveActivity?.close(); backgroundJobs?.close(); subagents?.close(); lines.close(); socket.destroy();
    void backgroundProjection.then(handle => handle?.dispose()).catch(() => {});
  });
}
