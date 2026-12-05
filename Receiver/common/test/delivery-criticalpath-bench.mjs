// Segmented synthetic benchmark for Receiver delivery critical path (UX-04.02 & UX-04.03).
// Measures Cold / Resume / Warm / Busy across:
//   durable_ingest, route_admission, session_prepare, context_ext_attach, native_submit
// plus per-turn HTTP/RPC/FS/Store counters under 0ms in-proc and simulated local-IPC latency.
import { AsyncLocalStorage } from 'node:async_hooks';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, realpath, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { performance } from 'node:perf_hooks';
import { Connector, createConnector } from '../connector.mjs';
import { loadExtensionDefinitions, localExtensionMentionId } from '../extensions.mjs';
import { createMemoryStore } from '../memory-store.mjs';
import { Store } from '../store.mjs';
import { CodexExtensions } from '../../codex-app-server/src/native/extensions.mjs';

const ID = {
  project: '11111111-1111-4111-8111-111111111111',
  membership: '22222222-2222-4222-8222-222222222222',
  agent: '33333333-3333-4333-8333-333333333333',
  connector: '44444444-4444-4444-8444-444444444444',
  hub: '55555555-5555-4555-8555-555555555555',
  author: '66666666-6666-4666-8666-666666666666',
  request1: '77777777-7777-4777-8777-777777777771',
  attachment1: '88888888-8888-4888-8888-888888888881',
};

const uuidOf = (prefix, n) => `${prefix}-0000-4000-8000-${String(n).padStart(12, '0')}`;
const PNG_BYTES = Buffer.from([
  0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
  0x00, 0x00, 0x00, 0x0d, 0x49, 0x48, 0x44, 0x52,
  0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
]);

function parseArgs(argv) {
  const opts = { turns: 15, skills: 6, httpMs: 8, rpcMs: 4, json: false };
  for (const arg of argv) {
    if (arg.startsWith('--turns=')) opts.turns = Math.max(3, Number(arg.slice(8)));
    else if (arg.startsWith('--skills=')) opts.skills = Math.max(0, Number(arg.slice(9)));
    else if (arg.startsWith('--http-ms=')) opts.httpMs = Math.max(0, Number(arg.slice(10)));
    else if (arg.startsWith('--rpc-ms=')) opts.rpcMs = Math.max(0, Number(arg.slice(9)));
    else if (arg === '--json') opts.json = true;
  }
  return opts;
}

function pct(values, p) {
  if (!values.length) return 0;
  const sorted = [...values].sort((a, b) => a - b);
  const idx = Math.min(sorted.length - 1, Math.floor((sorted.length - 1) * p));
  return sorted[idx];
}

function stats(values) {
  if (!values.length) return { count: 0, mean: 0, p50: 0, p95: 0, p99: 0, min: 0, max: 0 };
  const sum = values.reduce((a, b) => a + b, 0);
  const sorted = [...values].sort((a, b) => a - b);
  return {
    count: values.length,
    mean: sum / values.length,
    p50: pct(sorted, 0.5),
    p95: pct(sorted, 0.95),
    p99: pct(sorted, 0.99),
    min: sorted[0],
    max: sorted[sorted.length - 1],
  };
}

function zeroCounters() {
  return {
    hub_get: 0,
    hub_post: 0,
    hub_command: 0,
    hub_report: 0,
    hub_model_sync: 0,
    hub_inbox_get: 0,
    hub_msg_get: 0,
    hub_ack: 0,
    hub_attachment_get: 0,
    store_ingest: 0,
    store_update: 0,
    store_advance: 0,
    store_snapshot: 0,
    store_set_binding: 0,
    apply_workspace: 0,
    validate_ext: 0,
    prepare_unified_ext: 0,
    with_local_memory: 0,
    has_tool_rpc: 0,
    native_open: 0,
    native_verify: 0,
    native_perm_set: 0,
    native_steer: 0,
  };
}

function zeroSegments() {
  return {
    durable_ingest: 0,
    route_admission: 0,
    session_prepare: 0,
    context_ext_attach: 0,
    native_submit: 0,
  };
}

function createCollector() {
  let active = null;
  const phaseStorage = new AsyncLocalStorage();
  let globalCounters = zeroCounters();

  const begin = (label) => {
    active = {
      label,
      startTick: performance.now(),
      ingestStartTick: null,
      ingestEndTick: null,
      ingestMs: 0,
      admissionStartTick: null,
      inputStartTick: null,
      sessionOpenMs: 0,
      submitPreReportTick: null,
      submitTick: null,
      subroutineMs: zeroCounters(),
      counters: zeroCounters(),
      postCounters: zeroCounters(),
    };
    return active;
  };
  const end = () => {
    const done = active;
    active = null;
    return done;
  };
  const count = (key, delta = 1) => {
    globalCounters[key] = (globalCounters[key] ?? 0) + delta;
    if (active) {
      if (active.submitTick === null) active.counters[key] = (active.counters[key] ?? 0) + delta;
      else active.postCounters[key] = (active.postCounters[key] ?? 0) + delta;
    }
  };
  const recordTime = (key, ms) => {
    if (active && active.submitTick === null) {
      active.subroutineMs[key] = (active.subroutineMs[key] ?? 0) + ms;
    }
  };
  const runSegment = async (segment, fn) => {
    const rec = active;
    if (!rec || rec.submitTick !== null) return fn();
    const stack = phaseStorage.getStore() ?? [];
    const t0 = performance.now();
    return phaseStorage.run([...stack, segment], async () => {
      try { return await fn(); }
      finally {
        const dt = Math.max(0, (rec.submitTick ?? performance.now()) - t0);
        if (segment !== 'durable_ingest' && segment !== 'route_admission' && segment !== 'context_ext_attach' && segment !== 'native_submit') {
          if (segment === 'session_prepare') rec.sessionOpenMs += dt;
        }
      }
    });
  };
  const current = () => active;
  const currentPhase = () => (phaseStorage.getStore() ?? []).at(-1) ?? null;
  const resetGlobal = () => { globalCounters = zeroCounters(); };
  const getGlobal = () => ({ ...globalCounters });
  return { begin, end, count, recordTime, runSegment, current, currentPhase, resetGlobal, getGlobal };
}

function installInstrumentation(collector) {
  const originals = [];
  const wrap = (proto, name, fn) => {
    const orig = proto[name];
    originals.push([proto, name, orig]);
    proto[name] = fn(orig);
  };

  wrap(Connector.prototype, 'pullInbox', orig => async function (...args) {
    const rec = collector.current();
    const t0 = performance.now();
    if (rec && rec.submitTick === null && rec.ingestStartTick === null) rec.ingestStartTick = t0;
    try { return await collector.runSegment('durable_ingest', () => orig.apply(this, args)); }
    finally {
      const now = performance.now();
      collector.recordTime('store_ingest', 0);
      if (rec) {
        const end = rec.submitTick ?? now;
        if (t0 < end) rec.ingestMs += Math.max(0, end - t0);
        if (rec.submitTick === null) rec.ingestEndTick = now;
      }
    }
  });
  wrap(Connector.prototype, 'pollRoute', orig => async function (...args) {
    const rec = collector.current();
    if (rec && rec.submitTick === null && rec.admissionStartTick === null) rec.admissionStartTick = performance.now();
    return collector.runSegment('route_admission', () => orig.apply(this, args));
  });
  wrap(Connector.prototype, 'applyWorkspace', orig => async function (...args) {
    collector.count('apply_workspace');
    const t0 = performance.now();
    try { return await orig.apply(this, args); }
    finally { collector.recordTime('apply_workspace', performance.now() - t0); }
  });
  wrap(Connector.prototype, 'syncModelSettings', orig => async function (...args) {
    const t0 = performance.now();
    try { return await orig.apply(this, args); }
    finally { collector.recordTime('hub_model_sync', performance.now() - t0); }
  });
  wrap(Connector.prototype, 'ensureModelSettings', orig => async function (...args) {
    return orig.apply(this, args);
  });
  wrap(Connector.prototype, 'validateExtensionSelection', orig => async function (...args) {
    collector.count('validate_ext');
    return orig.apply(this, args);
  });
  wrap(Connector.prototype, 'input', orig => async function (...args) {
    const rec = collector.current();
    if (rec && rec.submitTick === null && rec.inputStartTick === null) rec.inputStartTick = performance.now();
    const t0 = performance.now();
    try { return await collector.runSegment('context_ext_attach', () => orig.apply(this, args)); }
    finally {
      const now = performance.now();
      collector.recordTime('hub_msg_get', now - t0);
      if (rec && rec.submitTick === null) rec.submitPreReportTick = now;
    }
  });
  wrap(Connector.prototype, 'prepareUnifiedExtensionsForTurn', orig => async function (...args) {
    collector.count('prepare_unified_ext');
    const t0 = performance.now();
    try { return await orig.apply(this, args); }
    finally { collector.recordTime('prepare_unified_ext', performance.now() - t0); }
  });
  wrap(Connector.prototype, 'finalToolHelpText', orig => async function (...args) {
    const t0 = performance.now();
    try { return await orig.apply(this, args); }
    finally { collector.recordTime('final_tool_help', performance.now() - t0); }
  });
  wrap(Connector.prototype, 'withLocalMemory', orig => async function (...args) {
    collector.count('with_local_memory');
    const t0 = performance.now();
    try { return await orig.apply(this, args); }
    finally { collector.recordTime('with_local_memory', performance.now() - t0); }
  });
  wrap(Connector.prototype, 'withMessageImages', orig => async function (...args) {
    const t0 = performance.now();
    try { return await orig.apply(this, args); }
    finally { collector.recordTime('hub_attachment_get', performance.now() - t0); }
  });
  wrap(Connector.prototype, 'ensureCostSession', orig => async function (...args) {
    return orig.apply(this, args);
  });
  wrap(Connector.prototype, 'ensureLivePermissions', orig => async function (route, opts, ...rest) {
    return orig.call(this, route, opts, ...rest);
  });
  wrap(Connector.prototype, 'report', orig => async function (...args) {
    const t0 = performance.now();
    try { return await orig.apply(this, args); }
    finally { collector.recordTime('hub_report', performance.now() - t0); }
  });
  wrap(Store.prototype, 'ingest', orig => async function (...args) {
    collector.count('store_ingest');
    return orig.apply(this, args);
  });
  wrap(Store.prototype, 'updateEvent', orig => async function (...args) {
    collector.count('store_update');
    return orig.apply(this, args);
  });
  wrap(Store.prototype, 'advanceCursor', orig => async function (...args) {
    collector.count('store_advance');
    return orig.apply(this, args);
  });
  wrap(Store.prototype, 'snapshot', orig => function (...args) {
    collector.count('store_snapshot');
    return orig.apply(this, args);
  });
  wrap(Store.prototype, 'setBinding', orig => async function (...args) {
    collector.count('store_set_binding');
    return orig.apply(this, args);
  });

  return () => {
    for (let i = originals.length - 1; i >= 0; i--) {
      const [proto, name, orig] = originals[i];
      proto[name] = orig;
    }
  };
}

class BenchRuntime extends EventEmitter {
  constructor({ flavor = 'codex', rpcMs = 0, extensions = [], collector }) {
    super();
    this.flavor = flavor;
    this.rpcMs = rpcMs;
    this.collector = collector;
    this.nextThread = 0;
    this.threads = new Map();
    this.prompts = [];
    this.steers = [];
    this.heldPrompt = null;
    this.promptStartedResolve = null;
    this.allExtensions = extensions;
    this.codexExt = flavor === 'codex' ? new CodexExtensions(extensions) : null;
    this.promptTiming = true;
    this.inputSubmissionNotifications = true;
    this.sessionPermissionModes = true;
    this.acceptsImages = true;
    this.acceptsSteeringImages = true;
    this.entries = {};
  }

  setEntries(entries) { this.entries = entries ?? {}; }

  async rpcWait() { if (this.rpcMs > 0) await delay(this.rpcMs); }

  async start() {
    return this.flavor === 'codex'
      ? { name: 'codex-app-server', version: '0.172.0' }
      : { name: 'deepseek-harness-acp', version: '0.2.1-rc.2' };
  }

  async open(options) {
    return this.collector.runSegment('session_prepare', async () => {
      this.collector.count('native_open');
      await this.rpcWait();
      if (this.codexExt) {
        // Simulate real Codex open() RPCs: checkDefinitions + skills/list + config/read + mcpServerStatus/list
        await this.codexExt.checkDefinitions();
        await this.rpcWait(); // skills/list
        await this.rpcWait(); // config/read
        await this.rpcWait(); // mcpServerStatus/list
      } else {
        await this.rpcWait(); // dsh permission apply + inventory
      }
      const id = options.savedThreadId && options.savedThreadId.startsWith('thread-')
        ? options.savedThreadId
        : `thread-${++this.nextThread}`;
      const resumed = Boolean(options.savedThreadId && id === options.savedThreadId);
      const t = resumed ? this.threads.get(id) : null;
      const state = {
        id,
        cwd: options.cwd,
        permissionMode: options.permissionMode ?? 'workspace_write',
        extensions: options.extensions ?? null,
        resumed,
        model: options.model ?? null,
        reasoningEffort: options.reasoningEffort ?? null,
        hasTool: true,
        active: false,
      };
      if (t) {
        this.threads.set(id, {
          ...state,
          ...t,
          id,
          cwd: state.cwd,
          permissionMode: state.permissionMode,
          extensions: options.extensions ?? t.extensions,
          resumed: state.resumed,
          active: false,
        });
      } else {
        this.threads.set(id, state);
      }
      return id;
    });
  }

  wasResumed(threadId) { return this.threads.get(threadId)?.resumed === true; }
  getMetadata(threadId) { const t = this.threads.get(threadId); return t ? { model: t.model ?? 'gpt-5', reasoningEffort: t.reasoningEffort ?? 'medium' } : {}; }
  getPermissionMode(threadId) { return this.threads.get(threadId)?.permissionMode ?? null; }
  extensionsSupported() { return true; }
  modelSettingsSupported() { return true; }
  async setModelSettings(threadId, target) {
    await this.rpcWait();
    const t = this.threads.get(threadId);
    if (t) { t.model = target.model_id; t.reasoningEffort = target.reasoning_effort; }
    return true;
  }
  async reconfigure(threadId, settings, cwd, permissionMode) {
    return this.collector.runSegment('session_prepare', async () => {
      await this.rpcWait();
      const t = this.threads.get(threadId);
      if (!t || (cwd && t.cwd !== cwd)) return this.open({ savedThreadId: threadId, cwd, settings, permissionMode });
      t.model = settings?.model ?? null;
      t.reasoningEffort = settings?.reasoningEffort ?? null;
      if (permissionMode) t.permissionMode = permissionMode;
      return threadId;
    });
  }
  async setPermissionMode(threadId, mode) {
    this.collector.count('native_perm_set');
    await this.rpcWait();
    const t = this.threads.get(threadId);
    if (t) t.permissionMode = mode;
    this.emit('permission-mode-applied', { threadId, permissionMode: mode });
    return true;
  }
  getExtensionsReceipt(threadId) {
    const ext = this.threads.get(threadId)?.extensions;
    if (!ext) return null;
    return { catalog_version: ext.catalog_version, extension_ids: [...ext.extension_ids], state: 'applied' };
  }
  async hasTool(threadId, server, tool) {
    this.collector.count('has_tool_rpc');
    await this.rpcWait();
    return Boolean(this.threads.get(threadId)?.hasTool && server === 'harnesshub' && tool === 'tool_help');
  }
  steerTarget(threadId) {
    const t = this.threads.get(threadId);
    return t?.active ? 'turn-active' : null;
  }
  async steer(threadId, target, content) {
    this.collector.count('native_steer');
    await this.rpcWait();
    this.steers.push({ threadId, target, content });
    return { accepted: true };
  }

  async prompt(threadId, text, { onInputSubmitted, beforeInput, onTiming } = {}) {
    const t = this.threads.get(threadId);
    const rec = this.collector.current();
    if (rec && rec.submitTick === null) rec.nativePromptStartTick = performance.now();
    let submitRecorded = false;
    await this.collector.runSegment('native_submit', async () => {
      if (this.flavor === 'dsh') {
        if (t?.extensions) {
          this.collector.count('native_verify');
          const mounted = this.allExtensions.filter(e => t.extensions.extension_ids?.includes(e.extension_id));
          await loadExtensionDefinitions(mounted);
          await this.rpcWait(); // process.inventory
        }
        await beforeInput?.();
        if (t?.permissionMode) {
          await this.setPermissionMode(threadId, t.permissionMode);
        }
      } else {
        if (t?.extensions && this.codexExt) {
          this.collector.count('native_verify');
          // Exact FS checkDefinitions + simulated skills/list + mcpServerStatus/list
          await this.codexExt.checkDefinitions();
          await this.rpcWait(); // skills/list(forceReload: true)
          await this.rpcWait(); // mcpServerStatus/list
        }
      }
      if (t) t.active = true;
      onInputSubmitted?.();
      if (rec && rec.submitTick === null) rec.submitTick = performance.now();
      submitRecorded = true;
      onTiming?.('native-prompt-accepted', { elapsedMs: 0 });
    });

    if (this.heldPrompt) {
      const wait = this.heldPrompt;
      this.heldPrompt = null;
      this.promptStartedResolve?.();
      this.promptStartedResolve = null;
      await wait.promise;
    } else if (this.rpcMs > 0) {
      await delay(this.rpcMs); // turn/start or session/prompt send ack (excluded from pre-submit!)
    }

    if (t) t.active = false;
    this.prompts.push({ threadId, len: text.length, submitRecorded });
    return { status: 'completed', finalAnswer: false };
  }

  async close(threadId) { this.threads.delete(threadId); }
  async stop() {}
}

function createBenchHub({ workspaceDir, httpMs = 0, collector, modelCatalogVersion, extCatalog }) {
  const frames = [];
  let waitFrame = null;
  let seq = 0;
  let intentGen = 1;
  const inboxEvents = [];
  const messages = new Map();
  let modelVersion = createHash('sha256').update('v1').digest('hex');

  const emitFrame = frame => {
    frames.push(frame);
    const resolve = waitFrame;
    waitFrame = null;
    resolve?.();
  };

  const httpWait = async () => { if (httpMs > 0) await delay(httpMs); };

  const workspaceIntent = () => ({
    generation: intentGen,
    request_id: ID.request1,
    requested_path: workspaceDir,
    permission_mode: 'workspace_write',
    permission_revision: 1,
    history_after_event_seq: 0,
    state: 'pending',
  });

  const emitWorkspaceSnapshot = () => {
    emitFrame({
      event: 'workspace_intents',
      data: JSON.stringify({
        connector_id: ID.connector,
        receiver_instance_id: currentInstanceId,
        model_settings_version: modelVersion,
        workspaces: [{
          project_id: ID.project,
          membership_id: ID.membership,
          workspace: workspaceIntent(),
        }],
      }),
    });
  };

  let currentInstanceId = null;

  const hub = {
    async loadContractVersion() {},
    async meta() {
      await httpWait();
      return {
        hub_instance_id: ID.hub,
        entries: {
          receiver_reports: true,
          receiver_workspaces: true,
          receiver_workspace_events: true,
          receiver_turn_controls: true,
          receiver_model_settings: true,
          receiver_route_model_overrides: true,
          receiver_extensions: true,
          receiver_shared_mcp: false,
          receiver_shared_skills: false,
          unified_extensions: true,
          tool_help: true,
          turn_steering: true,
          action_outputs: true,
          message_lookup: true,
          receiver_message_attachments: true,
          delegation_retired: true,
          inbox_wake: true,
        },
      };
    },
    async *events(_url, query, { signal }) {
      currentInstanceId = query.receiver_instance_id;
      emitWorkspaceSnapshot();
      while (!signal.aborted) {
        while (frames.length) yield frames.shift();
        await new Promise(resolve => {
          waitFrame = resolve;
          signal.addEventListener('abort', () => { waitFrame = null; resolve(); }, { once: true });
        });
      }
    },
    async get(url, query = {}) {
      collector.count('hub_get');
      await httpWait();
      if (url === '/api/v1/projects') {
        return { projects: [{ project_id: ID.project, name: 'BenchProject', conversation_kind: 'direct', membership_id: ID.membership }] };
      }
      if (url.endsWith('/members')) return { members: [{ membership_id: ID.membership }] };
      if (url.endsWith('/participation/context')) {
        return {
          project: { project_id: ID.project, name: 'BenchProject', conversation_kind: 'direct', notify_unmentioned_members: true },
          membership_id: ID.membership,
          agent_id: ID.agent,
          connector_id: ID.connector,
          context_version: '1',
          permissions: ['messages.send', 'runs.execute'],
          workspace: workspaceIntent(),
          persona: { role: 'Developer bench persona' },
        };
      }
      if (url.endsWith('/snapshot')) return { event_cursor: seq };
      if (url.endsWith('/inbox')) {
        collector.count('hub_inbox_get');
        const after = Number(query.after ?? 0);
        return { items: inboxEvents.filter(item => item.event_seq > after) };
      }
      if (url.includes('/messages/')) {
        collector.count('hub_msg_get');
        return messages.get(url.split('/').at(-1));
      }
      if (url.includes('/actions/')) {
        return { items: [] };
      }
      console.error('HUB_UNEXPECTED_GET', url, query);
      throw new Error(`Unexpected GET ${url}`);
    },
    async getBytes(url) {
      collector.count('hub_get');
      collector.count('hub_attachment_get');
      await httpWait();
      assert.ok(url.includes('/attachments/'));
      return { bytes: PNG_BYTES };
    },
    async post(url, body) {
      collector.count('hub_post');
      await httpWait();
      if (url === '/api/v1/receiver-model-settings/sync') {
        collector.count('hub_model_sync');
        return {
          receiver_instance_id: body.receiver_instance_id,
          connector_id: ID.connector,
          revision: 1,
          desired: { revision: 1, model_id: 'gpt-5', reasoning_effort: 'medium' },
          route_overrides: [],
          catalog: body.catalog,
          online: true,
        };
      }
      if (url === '/api/v1/receiver-extensions/sync') {
        return {
          receiver_instance_id: body.receiver_instance_id,
          connector_id: ID.connector,
          catalog: body.catalog ?? extCatalog,
          shared_mcp: [],
          shared_skills: [],
          online: true,
        };
      }
      if (url.endsWith('/receiver-turn-controls/sync')) return { stop_request: null };
      if (url.endsWith('/receiver-event-failures')) return { recorded: 0 };
      console.error('HUB_UNEXPECTED_POST', url, body);
      throw new Error(`Unexpected POST ${url}`);
    },
    async command(_projectId, operation, payload, _key) {
      collector.count('hub_command');
      await httpWait();
      if (operation === 'receivers.report') {
        collector.count('hub_report');
        return { data: { lease: 'ok', seq: payload.seq } };
      }
      if (operation === 'inbox.ack') {
        collector.count('hub_ack');
        return { data: {} };
      }
      if (operation === 'receivers.renew' || operation === 'receivers.release') return { data: {} };
      console.error('HUB_UNEXPECTED_CMD', operation, payload);
      throw new Error(`Unexpected command ${operation}`);
    },
    commitMessage({ body = 'Synthetic directed prompt', attachments = [], steering = false, extension_mentions = [] } = {}) {
      const eventSeq = ++seq;
      const eventId = uuidOf('eeeeeeee', eventSeq);
      const messageId = uuidOf('ffffffff', eventSeq);
      messages.set(messageId, {
        message_id: messageId,
        thread_id: messageId,
        author_agent_id: ID.author,
        author_name: 'Sender',
        kind: 'text',
        body,
        attachments,
        extension_mentions,
        created_at: new Date().toISOString(),
      });
      inboxEvents.push({
        event_id: eventId,
        event_seq: eventSeq,
        event_type: 'message.created',
        entity_id: messageId,
        payload: JSON.stringify({
          message_id: messageId,
          ...(steering ? { steer_active_turn: true } : {}),
        }),
        acknowledged_at: null,
      });
      return { eventId, messageId, eventSeq };
    },
    wake() {
      emitFrame({ event: 'inbox_wake', data: JSON.stringify({ project_id: ID.project }) });
    },
  };
  return hub;
}

async function createTempEnv(skillsCount) {
  const root = await realpath(await mkdtemp(path.join(os.tmpdir(), 'hh-rcp-bench-')));
  const workDir = path.join(root, 'workspace');
  const stateDir = path.join(root, 'state');
  const memoryRoot = path.join(root, 'shared-memory');
  await mkdir(workDir, { recursive: true });
  await mkdir(stateDir, { recursive: true });

  const extDefs = [];
  for (let i = 0; i < skillsCount; i++) {
    const skillDir = path.join(root, 'skills', `skill-${i}`);
    await mkdir(path.join(skillDir, 'references'), { recursive: true });
    await writeFile(path.join(skillDir, 'SKILL.md'), `---\nname: skill-${i}\ndescription: Bench skill ${i}\n---\nDetails ${i}\n`);
    await writeFile(path.join(skillDir, 'references', 'doc.md'), `Reference doc for skill ${i}\n`);
    extDefs.push({
      extension_id: `bench.skill.${i}`,
      kind: 'skill',
      display_name: `Bench Skill ${i}`,
      skill: { path: path.join(skillDir, 'SKILL.md') },
    });
  }

  return { root, workDir, stateDir, memoryRoot, extDefs };
}

async function seedMemoryForConnector(env, kind, installationId) {
  const mem = createMemoryStore({
    kind,
    installationId,
    hubInstanceId: ID.hub,
    projectId: ID.project,
    membershipId: ID.membership,
    connectorId: ID.connector,
    agentId: ID.agent,
    memoryRoot: env.memoryRoot,
    workspace: env.workDir,
    generation: 1,
  });
  await mem.save({ scope: 'conversation', key: 'conv-k1', content: 'Project decision note one.', pinned: true });
  await mem.save({ scope: 'friend', key: 'friend-k1', content: 'Friend preference note two.', pinned: true });
  await mem.save({ scope: 'global', key: 'global-k1', content: 'Shared note three.', pinned: true });
}

async function until(check, timeoutMs = 8000) {
  const deadline = Date.now() + timeoutMs;
  while (!check()) {
    if (Date.now() > deadline) throw new Error('Benchmark timeout waiting for condition');
    await delay(2);
  }
}

async function runProfile({ flavor, httpMs, rpcMs, turns, skills }) {
  const env = await createTempEnv(skills);
  const collector = createCollector();
  const restore = installInstrumentation(collector);

  const dshCompatHarness = flavor === 'dsh'
    ? {
        kind: 'deepseek', name: 'DSH Bench', configKey: 'codex', implementation: 'dsh-bench', profileId: 'dsh-acp',
        insightsSource: 'dsh', activeTurnAfterNativeStart: true, inFlightBeforeNativeIsQueued: true,
        preopenSession: false, codes: { auth: 'AUTH_REQUIRED', requestFailed: 'ACP_REQUEST_FAILED', unsupported: 'ACP_UNSUPPORTED' },
        requiredHubEntries: ['receiver_reports', 'action_outputs', 'message_lookup'],
        createInsights: () => ({ startTurn() {}, endTurn() {}, block() { return null; }, costCounters() { return null; }, costModelChanged: false, costModelId: null, setMetadata() {} }),
      }
    : {
        kind: 'codex', name: 'Codex Bench', configKey: 'codex', implementation: 'codex-bench', profileId: 'codex-app-server',
        insightsSource: 'codex', codes: { auth: 'CODEX_AUTH_REQUIRED', requestFailed: 'CODEX_REQUEST_FAILED', unsupported: 'CODEX_UNSUPPORTED' },
        requiredHubEntries: ['receiver_reports', 'action_outputs', 'message_lookup'],
        createInsights: () => ({ startTurn() {}, endTurn() {}, block() { return null; }, costCounters() { return null; }, costModelChanged: false, costModelId: null, setMetadata() {} }),
      };

  const models = [{ model_id: 'gpt-5', reasoning_efforts: ['low', 'medium', 'high'] }];
  const loadedExts = await loadExtensionDefinitions(env.extDefs);
  const extCatalog = { version: createHash('sha256').update('ext').digest('hex'), entries: loadedExts.map(e => ({ extension_id: e.extension_id, kind: e.kind, display_name: e.display_name, definition_version: e.definition_version })) };
  const hub = createBenchHub({ workspaceDir: env.workDir, httpMs, collector, modelCatalogVersion: { version: 'c1', models }, extCatalog });

  const makeConfig = (stateDir) => ({
    hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_BENCH_TOKEN' },
    models,
    extensions: loadedExts,
    memoryRoot: env.memoryRoot,
    harness: dshCompatHarness,
    codex: { executable: process.execPath, home: path.join(env.root, 'home'), workspace: env.workDir },
    stateDir,
    poll: { inboxMs: 60000, discoveryMs: 60000, backoffMs: [1], promptTimeoutMs: 500, permissionTimeoutMs: 200, failureBackoffMs: 20 },
  });

  const errors = [];
  const noopLog = { info() {}, warn(ev, d) { errors.push(['warn', ev, d]); }, error(ev, d) { errors.push(['error', ev, d]); }, debug() {} };
  const results = {};

  try {
    // 1. COLD + WARM + BUSY on fresh Store
    const store1 = await Store.open(env.stateDir);
    const installId = await store1.ensureInstallationId(() => '99999999-9999-4999-8999-999999999999');
    await seedMemoryForConnector(env, dshCompatHarness.kind, installId);
    const runtime1 = new BenchRuntime({ flavor, rpcMs, extensions: loadedExts, collector });
    const connector1 = await createConnector({ config: makeConfig(env.stateDir), hub, runtime: runtime1, store: store1, log: noopLog });

    // Wait for SSE snapshot workspace and startup sync to settle cleanly before timed Cold turn.
    await until(() => {
      const route = connector1.routes.get(ID.project);
      return route && route.workspace?.receipt?.state === 'ready' && connector1.modelSettings.synced
        && connector1.extensions.synced
        && connector1.modelSettings.confirmed(route, route.threadId, connector1.modelIdentity(route))
        && !route.busy && !route.executing && !connector1.projectWakes.size;
    });

    // Reset startup thread so Cold measures unstarted thread open -> submit.
    const route1 = connector1.routes.get(ID.project);
    const oldTid = route1.threadId;
    if (oldTid) { await runtime1.close(oldTid); route1.threadId = null; }

    // --- COLD TURN (no attachment) ---
    const coldRec = collector.begin('cold');
    const c1 = hub.commitMessage({ body: 'Cold turn prompt' });
    hub.wake();
    await until(() => runtime1.prompts.length === 1 && !route1.busy && !route1.executing && store1.event(c1.eventId)?.state === 'completed');
    const coldDone = collector.end();
    results.cold = summarizeSingle(coldDone);
    await until(() => !route1.executing && !connector1.projectWakes.size);

    // --- COLD TURN WITH IMAGE ATTACHMENT ---
    if (route1.threadId) { await runtime1.close(route1.threadId); route1.threadId = null; }
    collector.begin('cold_attachment');
    const cAtt = hub.commitMessage({
      body: 'Cold turn with attachment',
      attachments: [{ attachment_id: ID.attachment1, kind: 'image', name: 'shot.png', media_type: 'image/png', byte_size: PNG_BYTES.length, width: 1, height: 1 }],
    });
    hub.wake();
    await until(() => runtime1.prompts.length === 2 && !route1.busy && !route1.executing && store1.event(cAtt.eventId)?.state === 'completed');
    results.cold_attachment = summarizeSingle(collector.end());
    await until(() => !route1.executing && !connector1.projectWakes.size);

    // --- WARM TURNS (N steady-state turns, unmounted extensions) ---
    const warmSamples = [];
    for (let i = 0; i < turns; i++) {
      const expectedPrompts = runtime1.prompts.length + 1;
      collector.begin(`warm-${i}`);
      const msg = hub.commitMessage({ body: `Warm message #${i}: routine follow-up question.` });
      hub.wake();
      await until(() => runtime1.prompts.length === expectedPrompts && !route1.busy && !route1.executing && store1.event(msg.eventId)?.state === 'completed');
      await until(() => !route1.executing && !connector1.projectWakes.size && !connector1.modelSettings.syncing);
      await delay(Math.max(2, httpMs + 2));
      warmSamples.push(collector.end());
    }
    results.warm = summarizeSamples(warmSamples);

    // --- WARM + MOUNTED SKILL TURNS (activate 1 skill cleanly first, then measure steady turns) ---
    const skill0 = loadedExts[0];
    const setupMsg = hub.commitMessage({
      body: 'Mount skill.0 for extension-verify benchmark',
      extension_mentions: [{
        kind: 'skill',
        id: localExtensionMentionId('skill', skill0.extension_id),
        display_name: skill0.display_name,
        version: 1,
        definition_version: skill0.definition_version,
      }],
    });
    hub.wake();
    const expectedAfterMount = runtime1.prompts.length + 1;
    await until(() => runtime1.prompts.length === expectedAfterMount && !route1.busy && !route1.executing && store1.event(setupMsg.eventId)?.state === 'completed');
    await until(() => !route1.executing && !connector1.projectWakes.size && !connector1.modelSettings.syncing);
    await delay(Math.max(2, httpMs + 2));
    const warmExtSamples = [];
    const extTurns = Math.max(3, Math.floor(turns / 2));
    for (let i = 0; i < extTurns; i++) {
      const expectedPrompts = runtime1.prompts.length + 1;
      collector.begin(`warm-ext-${i}`);
      const msg = hub.commitMessage({ body: `Warm+MountedExt #${i}: verify mounted skill turn.` });
      hub.wake();
      await until(() => runtime1.prompts.length === expectedPrompts && !route1.busy && !route1.executing && store1.event(msg.eventId)?.state === 'completed');
      await until(() => !route1.executing && !connector1.projectWakes.size && !connector1.modelSettings.syncing);
      await delay(Math.max(2, httpMs + 2));
      warmExtSamples.push(collector.end());
    }
    results.warm_ext = summarizeSamples(warmExtSamples);

    // --- BUSY QUEUED (non-steering) ---
    const held = {};
    held.promise = new Promise(r => { held.resolve = r; });
    let holdStarted = false;
    runtime1.promptStartedResolve = () => { holdStarted = true; };
    runtime1.heldPrompt = held;
    const t1Msg = hub.commitMessage({ body: 'Busy turn 1' });
    hub.wake();
    await until(() => holdStarted);

    // Turn 2 arrives while Turn 1 is holding the route busy!
    const t2Msg = hub.commitMessage({ body: 'Busy turn 2 queued' });
    hub.wake();
    await delay(Math.max(15, httpMs * 2)); // ensure Turn 2 was ingested and queued while Turn 1 held
    collector.begin('busy_queued');
    const t2Expected = runtime1.prompts.length + 2;
    held.resolve(); // Release Turn 1; clock starts as Turn 1 unwinds to Turn 2
    await until(() => runtime1.prompts.length === t2Expected && !route1.busy && store1.event(t2Msg.eventId)?.state === 'completed');
    results.busy_queued = summarizeSingle(collector.end());
    assert.ok(store1.event(t1Msg.eventId)?.state === 'completed');

    // --- BUSY STEERING (Codex turn_steering) ---
    if (flavor === 'codex') {
      const heldSteer = {};
      heldSteer.promise = new Promise(r => { heldSteer.resolve = r; });
      let steerHoldStarted = false;
      runtime1.promptStartedResolve = () => { steerHoldStarted = true; };
      runtime1.heldPrompt = heldSteer;
      hub.commitMessage({ body: 'Active turn before steer' });
      hub.wake();
      await until(() => steerHoldStarted);

      collector.begin('busy_steer');
      const steerCountBefore = runtime1.steers.length;
      const steerMsg = hub.commitMessage({ body: 'Urgent steer during active turn', steering: true });
      hub.wake();
      await until(() => runtime1.steers.length === steerCountBefore + 1, 5000);
      const rec = collector.current();
      if (rec && rec.submitTick === null) rec.submitTick = performance.now();
      results.busy_steer = summarizeSingle(collector.end());
      heldSteer.resolve();
      await until(() => !route1.busy && store1.event(steerMsg.eventId)?.state === 'completed');
    }

    const resumeThreadId = route1.threadId;
    await connector1.stop();

    // 2. RESUME on fresh Connector using persisted Store binding
    const store2 = await Store.open(env.stateDir);
    const runtime2 = new BenchRuntime({ flavor, rpcMs, extensions: loadedExts, collector });
    runtime2.threads.set(resumeThreadId, {
      id: resumeThreadId, cwd: env.workDir, permissionMode: 'workspace_write',
      extensions: { catalog_version: extCatalog.version, extension_ids: [] },
      resumed: true, model: 'gpt-5', reasoningEffort: 'medium', hasTool: true, active: false,
    });
    collector.begin('resume');
    const connector2 = await createConnector({ config: makeConfig(env.stateDir), hub, runtime: runtime2, store: store2, log: noopLog });
    await until(() => {
      const r2 = connector2.routes.get(ID.project);
      return r2 && r2.workspace?.receipt?.state === 'ready' && r2.threadId && connector2.modelSettings.synced;
    });
    const r2Msg = hub.commitMessage({ body: 'First turn after resume' });
    hub.wake();
    await until(() => runtime2.prompts.length === 1 && store2.event(r2Msg.eventId)?.state === 'completed');
    results.resume = summarizeSingle(collector.end());
    await connector2.stop();
  } finally {
    if (errors.length && !process.env.BENCH_QUIET_ERRORS) {
      // Only surface unexpected failures on abort/timeout
    }
    restore();
    await rm(env.root, { recursive: true, force: true });
  }

  return results;
}

function computeSegments(rec) {
  const submit = rec.submitTick ?? performance.now();
  const total = Math.max(0, submit - rec.startTick);
  const ingest = Math.min(total, rec.ingestMs ?? 0);
  const session = Math.min(Math.max(0, total - ingest), rec.sessionOpenMs ?? 0);
  // hub_msg_get already includes hub_attachment_get inside Connector.input(), so do not double-count attachment_get.
  const rawContext = (rec.subroutineMs.hub_msg_get ?? 0)
    + (rec.subroutineMs.prepare_unified_ext ?? 0)
    + (rec.subroutineMs.final_tool_help ?? 0)
    + (rec.subroutineMs.with_local_memory ?? 0);
  const clampedContext = Math.min(Math.max(0, total - ingest - session), Math.max(0, rawContext));
  const rawNativeSubmit = rec.nativePromptStartTick
    ? Math.max(0, submit - Math.max(rec.startTick, rec.nativePromptStartTick))
    : 0;
  const clampedSubmit = Math.min(Math.max(0, total - ingest - session - clampedContext), rawNativeSubmit);
  const clampedAdmission = Math.max(0, total - ingest - session - clampedContext - clampedSubmit);
  return {
    durable_ingest: Number(ingest.toFixed(2)),
    route_admission: Number(clampedAdmission.toFixed(2)),
    session_prepare: Number(session.toFixed(2)),
    context_ext_attach: Number(clampedContext.toFixed(2)),
    native_submit: Number(clampedSubmit.toFixed(2)),
  };
}

function summarizeSingle(rec) {
  const totalToSubmitMs = (rec.submitTick ?? performance.now()) - rec.startTick;
  return {
    total_to_submit_ms: Number(totalToSubmitMs.toFixed(2)),
    segments_ms: computeSegments(rec),
    counters: Object.fromEntries(Object.entries(rec.counters).filter(([, v]) => v > 0)),
    subroutine_ms: Object.fromEntries(Object.entries(rec.subroutineMs ?? {}).filter(([, v]) => v > 0).map(([k, v]) => [k, Number(v.toFixed(2))])),
  };
}

function summarizeSamples(list) {
  const totals = list.map(r => (r.submitTick ?? performance.now()) - r.startTick);
  const segList = list.map(computeSegments);
  const segKeys = Object.keys(zeroSegments());
  const segments = {};
  for (const key of segKeys) {
    const s = stats(segList.map(seg => seg[key]));
    segments[key] = { mean: Number(s.mean.toFixed(2)), p50: Number(s.p50.toFixed(2)), p95: Number(s.p95.toFixed(2)) };
  }
  const countKeys = Object.keys(zeroCounters());
  const meanCounters = {};
  for (const key of countKeys) {
    const vals = list.map(r => r.counters[key]);
    const mean = vals.reduce((a, b) => a + b, 0) / vals.length;
    if (mean > 0) meanCounters[key] = Number(mean.toFixed(2));
  }
  const meanSubMs = {};
  for (const key of countKeys) {
    const vals = list.map(r => r.subroutineMs?.[key] ?? 0);
    const mean = vals.reduce((a, b) => a + b, 0) / vals.length;
    if (mean > 0) meanSubMs[key] = Number(mean.toFixed(2));
  }
  const tStats = stats(totals);
  return {
    turns: list.length,
    total_to_submit_ms: {
      mean: Number(tStats.mean.toFixed(2)),
      p50: Number(tStats.p50.toFixed(2)),
      p95: Number(tStats.p95.toFixed(2)),
      p99: Number(tStats.p99.toFixed(2)),
    },
    segments_ms: segments,
    mean_counters_per_turn: meanCounters,
    mean_subroutine_ms: meanSubMs,
  };
}

function printHuman(label, res) {
  console.log(`\n=== ${label} ===`);
  console.log(`Cold (to_submit=${res.cold.total_to_submit_ms}ms): segments=${JSON.stringify(res.cold.segments_ms)} counters=${JSON.stringify(Object.fromEntries(Object.entries(res.cold.counters).filter(([, v]) => v > 0)))}`);
  console.log(`Cold+Attachment (to_submit=${res.cold_attachment.total_to_submit_ms}ms): segments=${JSON.stringify(res.cold_attachment.segments_ms)} attachment_get=${res.cold_attachment.counters.hub_attachment_get}`);
  console.log(`Resume (to_submit=${res.resume.total_to_submit_ms}ms): segments=${JSON.stringify(res.resume.segments_ms)} native_open=${res.resume.counters.native_open}`);
  console.log(`Warm (${res.warm.turns} turns): to_submit mean=${res.warm.total_to_submit_ms.mean}ms p50=${res.warm.total_to_submit_ms.p50}ms p95=${res.warm.total_to_submit_ms.p95}ms p99=${res.warm.total_to_submit_ms.p99}ms`);
  console.log(`  Warm segments (ms): ${JSON.stringify(res.warm.segments_ms)}`);
  console.log(`  Warm mean counters/turn: ${JSON.stringify(res.warm.mean_counters_per_turn)}`);
  if (res.warm_ext) {
    console.log(`Warm+Ext (${res.warm_ext.turns} turns): to_submit mean=${res.warm_ext.total_to_submit_ms.mean}ms p50=${res.warm_ext.total_to_submit_ms.p50}ms p95=${res.warm_ext.total_to_submit_ms.p95}ms`);
    console.log(`  Warm+Ext mean counters/turn: ${JSON.stringify(res.warm_ext.mean_counters_per_turn)}`);
  }
  console.log(`Busy Queued (turn1_end->turn2_submit=${res.busy_queued.total_to_submit_ms}ms): segments=${JSON.stringify(res.busy_queued.segments_ms)}`);
  if (res.busy_steer) {
    const steerHttp = (res.busy_steer.counters.hub_get ?? 0) + (res.busy_steer.counters.hub_post ?? 0) + (res.busy_steer.counters.hub_command ?? 0);
    console.log(`Busy Steer (wake->steer=${res.busy_steer.total_to_submit_ms}ms): steer_calls=${res.busy_steer.counters.native_steer} http=${steerHttp}`);
  }
}

const opts = parseArgs(process.argv.slice(2));
const regimes = [
  { name: 'codex-inproc-0ms', flavor: 'codex', httpMs: 0, rpcMs: 0 },
  { name: `codex-ipc-${opts.httpMs}ms/${opts.rpcMs}ms`, flavor: 'codex', httpMs: opts.httpMs, rpcMs: opts.rpcMs },
  { name: `dsh-ipc-${opts.httpMs}ms/${opts.rpcMs}ms`, flavor: 'dsh', httpMs: opts.httpMs, rpcMs: opts.rpcMs },
];

const report = {};
for (const regime of regimes) {
  report[regime.name] = await runProfile({ ...regime, turns: opts.turns, skills: opts.skills });
}

if (opts.json) {
  console.log(JSON.stringify(report, null, 2));
} else {
  for (const [name, res] of Object.entries(report)) printHuman(name, res);
}
