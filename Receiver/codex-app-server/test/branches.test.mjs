// Conversation branches (Hub conversation-branches.md) and route model overrides
// (receiver-route-model-settings.md) for the Codex receiver, with an in-process fake runtime.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { lstat, mkdir, mkdtemp, readFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../../dsh-acp/src/store.mjs';

const ids = Array.from({ length: 16 }, (_, i) => `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`);
const [projectId, membershipId, agentId, connectorId, , messageId] = ids;
const A = '00000000-0000-4000-8000-00000000000a', B = '00000000-0000-4000-8000-00000000000b', C = '00000000-0000-4000-8000-00000000000c';
const handled = () => {};
const log = { info: handled, warn: handled, error: handled, debug: handled };
const rejected = extra => Object.assign(new Error('synthetic'), { code: 'CODEX_REQUEST_FAILED', requestRejected: true, ...extra });

async function until(condition, ms = 4000) {
  const start = performance.now();
  while (!await condition()) {
    if (performance.now() - start > ms) throw new Error('Condition timeout');
    await new Promise(resolve => setTimeout(resolve, 5));
  }
}

/** Threads with submitted input have a rollout (`persisted`) and can be resumed; empty ones cannot. */
class BranchNative extends EventEmitter {
  constructor(persisted = new Set()) {
    super();
    this.opened = []; this.prompts = []; this.closed = []; this.reconfigured = [];
    this.persisted = persisted; this.count = 0; this.resumeError = null; this.metadata = new Map();
  }
  async start() { return { name: 'Codex', version: 'synthetic' }; }
  async open(options) {
    this.opened.push(structuredClone(options));
    let id = options.savedThreadId;
    if (id) {
      if (this.resumeError) throw this.resumeError;
      if (!this.persisted.has(id)) throw rejected({ notFound: true });
    } else id = `thread-${++this.count}`;
    this.metadata.set(id, { model: options.settings?.model ?? 'synthetic-default', reasoningEffort: options.settings?.reasoningEffort ?? null });
    return id;
  }
  async reconfigure(threadId, settings) {
    this.reconfigured.push({ threadId, settings: structuredClone(settings) });
    this.metadata.set(threadId, { model: settings.model, reasoningEffort: settings.reasoningEffort });
    return threadId;
  }
  getMetadata(id) { return this.metadata.get(id) ?? null; }
  async prompt(thread, text) { this.prompts.push({ thread, text }); this.persisted.add(thread); return { status: 'completed' }; }
  async close(id) { this.closed.push(id); }
  async stop() {}
}

function branchHub({ branches = true, work = false, models = false, routeOverrides = false } = {}) {
  return {
    reports: [], commands: [], inboxEvents: [], workPosts: [], modelSyncs: [], branchReads: [], contextFails: false,
    eventWaiters: new Set(), eventConnections: 0, workspaceReads: 0,
    entries: { receiver_reports: true, action_outputs: true, message_lookup: true, receiver_workspaces: true,
      ...(branches ? { conversation_branches: true } : {}), ...(work ? { receiver_work: true } : {}),
      ...(models ? { receiver_model_settings: true } : {}), ...(routeOverrides ? { receiver_route_model_overrides: true } : {}) },
    workspace: { generation: 0, request_id: null, requested_path: null, history_after_event_seq: 0, state: 'pending', branch_id: A, session_mode: null },
    message: { message_id: messageId, author_agent_id: ids[9], body: 'SYNTHETIC_MESSAGE', kind: 'text' },
    desired: { revision: 1, model_id: 'synthetic-model', reasoning_effort: 'high' },
    overrides: [],
    async loadContractVersion() {},
    async meta() { return { hub_instance_id: ids[15], entries: { ...this.entries } }; },
    async get(url, query = {}) {
      const project = { project_id: projectId, conversation_kind: 'direct', name: 'Synthetic' };
      if (url === '/api/v1/receiver-workspaces') { this.workspaceReads++; return { connector_id: connectorId, receiver_instance_id: query.receiver_instance_id,
        workspaces: [{ project_id: projectId, membership_id: membershipId, workspace: structuredClone(this.workspace) }] }; }
      if (url === '/api/v1/projects') return { projects: [project] };
      if (url.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (url.endsWith('/participation/context')) return { project, membership_id: membershipId, agent_id: agentId,
        connector_id: connectorId, context_version: '1', permissions: ['messages.send'], workspace: structuredClone(this.workspace) };
      if (url.endsWith('/snapshot')) return { event_cursor: 100 };
      if (url.endsWith('/inbox')) return { items: this.inboxEvents.filter(item => item.event_seq > (query.after ?? 0)) };
      if (url.endsWith('/branch-context')) {
        this.branchReads.push(url);
        if (this.contextFails) throw Object.assign(new Error('synthetic'), { status: 404, code: 'NOT_FOUND' });
        return { items: this.message.context_branch_ids.map(branchId => ({ branch_id: branchId, title: 'SYNTHETIC_TITLE',
          transcript: `SYNTHETIC_TRANSCRIPT_${branchId.at(-1)}`, message_count: 3, included_message_count: 2, truncated: true })) };
      }
      if (url.includes('/messages/')) return structuredClone(this.message);
      if (url.includes('/actions/')) return { items: [] };
      throw new Error('Unexpected fake Hub read');
    },
    async post(url, body) {
      if (url.endsWith('/receiver-work/sync')) { this.workPosts.push(structuredClone(body)); return { accepted: true, revision: body.revision }; }
      assert.equal(url, '/api/v1/receiver-model-settings/sync');
      this.modelSyncs.push(structuredClone(body));
      return { connector_id: connectorId, receiver_instance_id: body.receiver_instance_id, catalog: body.catalog,
        revision: this.desired.revision, desired: structuredClone(this.desired),
        ...(body.supports_route_overrides ? { route_overrides: structuredClone(this.overrides) } : {}) };
    },
    async *events(url, query, { signal }) {
      assert.equal(url, '/api/v1/receiver-workspaces/events');
      this.eventConnections++;
      while (!signal.aborted) {
        yield { event: 'workspace_intents', data: JSON.stringify({ connector_id: connectorId, receiver_instance_id: query.receiver_instance_id,
          workspaces: [{ project_id: projectId, membership_id: membershipId, workspace: this.workspace }] }) };
        await new Promise(resolve => {
          const wake = () => { this.eventWaiters.delete(wake); signal.removeEventListener('abort', wake); resolve(); };
          this.eventWaiters.add(wake);
          signal.addEventListener('abort', wake, { once: true });
          if (signal.aborted) wake();
        });
      }
    },
    async command(project, operation, payload, key) {
      this.commands.push({ operation, payload: structuredClone(payload), key });
      // Hub WorkspaceBindings permits an omitted receipt for a closed base,
      // including a nonzero generation which never got an applied receipt.
      const closedBaseWithoutReceipt = this.entries.branch_sessions === true && Array.isArray(this.workspaces)
        && !this.workspaces.some(workspace => workspace.branch_id === this.workspace.branch_id) && payload.workspace == null;
      if (operation === 'receivers.report' && this.workspace.generation > 0 &&
          payload.workspace?.generation !== this.workspace.generation && !closedBaseWithoutReceipt) {
        throw Object.assign(new Error('synthetic'), { status: 409, code: 'PARTICIPATION_STALE' });
      }
      if (operation === 'receivers.report') {
        for (const report of [payload, ...(payload.branch_sessions ?? [])]) if (report.active_turn) {
          assert.ok(['responding', 'waiting_user'].includes(report.activity));
          assert.ok(report.queue.in_flight > 0, 'active_turn requires current in-flight work');
        }
        this.reports.push(structuredClone(payload));
      }
      return { data: {} };
    },
    send(seq) {
      this.inboxEvents.push({ event_id: ids[seq + 3], event_seq: seq, event_type: 'message.created', payload: JSON.stringify({ message_id: messageId }) });
    },
    request(generation, fields) {
      this.workspace = { ...this.workspace, generation, request_id: ids[9 + generation], history_after_event_seq: 0, state: 'pending', ...fields };
      for (const wake of this.eventWaiters) wake();
    },
  };
}

async function setup(t, { hub = branchHub(), runtime = new BranchNative(), models, logger = log } = {}) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-codex-branches-'));
  await mkdir(path.join(dir, 'work'));
  await mkdir(path.join(dir, 'second'));
  const config = { hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' }, ...(models ? { models } : {}),
    codex: { executable: process.execPath, home: path.join(dir, 'home'), workspace: path.join(dir, 'work') },
    stateDir: path.join(dir, 'state'), poll: { inboxMs: 15, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: 50, permissionTimeoutMs: 30 } };
  let instance = await createConnector({ config, hub, runtime, store: await Store.open(config.stateDir), log: logger });
  t.after(async () => { await instance?.stop(); await rm(dir, { recursive: true, force: true }); });
  const f = { dir, hub, config,
    get instance() { return instance; }, get runtime() { return instance.runtime; }, get store() { return instance.store; },
    receipt: () => f.hub.reports.at(-1)?.workspace,
    async switchTo(generation, fields) {
      f.hub.request(generation, fields);
      await instance.discover();
      await until(() => f.receipt()?.generation === generation);
      return f.receipt();
    },
    async deliver(seq) {
      f.hub.send(seq);
      await until(() => ['completed', 'failed'].includes(f.store.event(ids[seq + 3])?.state));
      await until(() => !instance.routes.get(projectId).executing);
    },
    async restart(nextRuntime) {
      await instance.stop();
      f.hub.reports.length = 0;
      instance = await createConnector({ config, hub, runtime: nextRuntime, store: await Store.open(config.stateDir), log });
    },
  };
  return f;
}

test('a late worktree probe cannot relabel a replacement workspace or delay its receipt', async t => {
  const hub = branchHub();
  hub.entries.receiver_worktrees = true;
  const f = await setup(t, { hub });
  await until(() => f.receipt()?.generation === 0 && f.receipt()?.state === 'ready');
  const reached = Promise.withResolvers(), blocked = Promise.withResolvers();
  const oldTree = { path: path.join(f.dir, 'second'), branch: 'old', head: 'a'.repeat(40) };
  const newTree = { path: path.join(f.dir, 'work'), branch: 'new', head: 'b'.repeat(40) };
  f.instance.worktreeProbe.forDirectory = directory => {
    if (directory === oldTree.path) { reached.resolve(); return blocked.promise; }
    return Promise.resolve(newTree);
  };
  try {
    hub.request(1, { branch_id: B, session_mode: 'fresh', requested_path: oldTree.path });
    await f.instance.discover();
    await reached.promise;
    await until(() => f.receipt()?.generation === 1 && f.receipt()?.state === 'ready');
    const route = f.instance.routes.get(projectId);
    const oldProbe = route.worktreeRefresh;
    hub.request(2, { branch_id: C, session_mode: 'fresh', requested_path: newTree.path });
    await f.instance.discover();
    await until(() => f.receipt()?.generation === 2 && f.receipt()?.state === 'ready'
      && f.receipt()?.worktree?.branch === 'new');
    blocked.resolve(oldTree);
    await oldProbe;
    await f.instance.report(route);
    assert.equal(f.store.binding(projectId).workspaceGeneration, 2);
    assert.equal(f.receipt().worktree.branch, 'new');
    assert.equal(hub.reports.some(report => report.workspace?.generation === 2 && report.workspace?.worktree?.branch === 'old'), false);
  } finally {
    blocked.resolve(null);
  }
});

test('workspace ready and input do not wait for optional Git worktree discovery', async t => {
  const hub = branchHub();
  hub.entries.receiver_worktrees = true;
  const f = await setup(t, { hub });
  await until(() => f.receipt()?.generation === 0 && f.receipt()?.state === 'ready');
  const reached = Promise.withResolvers();
  const blocked = Promise.withResolvers();
  const worktree = { path: path.join(f.dir, 'second'), branch: 'synthetic-feature', head: 'a'.repeat(40) };
  f.instance.worktreeProbe.forDirectory = () => { reached.resolve(); return blocked.promise; };
  try {
    hub.request(1, { branch_id: B, session_mode: 'fresh', requested_path: path.join(f.dir, 'second') });
    const discovering = f.instance.discover();
    await reached.promise;
    await until(() => f.receipt()?.generation === 1 && f.receipt()?.state === 'ready');
    assert.equal(f.receipt().worktree, null);
    assert.equal(f.store.binding(projectId).workspaceGeneration, 1);
    await discovering;
    await f.deliver(1);
    assert.equal(f.store.event(ids[4])?.state, 'completed');
    blocked.resolve(worktree);
    await until(() => f.receipt()?.worktree?.branch === worktree.branch);
    assert.equal(f.runtime.opened.length, 2, 'metadata enrichment must not reopen the native session');
  } finally {
    blocked.resolve(null);
  }
});

test('Codex observes workspace events without polling or discovery, including recovery from a failed route', async t => {
  const hub = branchHub();
  hub.entries.receiver_workspace_events = true;
  const warnings = [];
  const f = await setup(t, { hub, logger: { ...log, warn: (name, fields) => warnings.push({ name, ...fields }) } });
  const open = f.runtime.open.bind(f.runtime);
  f.runtime.open = async () => { throw Object.assign(new Error('Synthetic private native text'), { code: 'EXTENSIONS_UNCONFIRMED', nativeStage: 'mcp_inventory' }); };
  hub.request(1, { branch_id: B, session_mode: 'fresh' });
  await until(() => f.receipt()?.generation === 1, 3000);
  assert.equal(f.receipt().state, 'failed');
  assert.deepEqual(warnings.find(item => item.name === 'session-open-failed'), {
    name: 'session-open-failed', projectId, code: 'EXTENSIONS_UNCONFIRMED', stage: 'mcp_inventory' });
  assert.equal(JSON.stringify(warnings).includes('Synthetic private native text'), false);
  f.runtime.open = open;
  hub.request(2, { branch_id: C, session_mode: 'fresh' });
  await until(() => f.receipt()?.generation === 2, 3000);
  assert.equal(f.receipt().state, 'ready');
  assert.equal(hub.eventConnections, 1);
  assert.equal(hub.workspaceReads, 0);
});

test('Codex reopens a branch thread on switch-back and reports a never-used thread as no_native_session', async t => {
  const f = await setup(t);
  assert.deepEqual([f.receipt().branch_id, f.receipt().native_history], [A, 'new']);
  assert.deepEqual(f.hub.reports.at(-1).capabilities.conversation_branches, { state: 'supported' });
  await f.deliver(1);
  assert.equal(f.runtime.prompts[0].thread, 'thread-1');
  let receipt = await f.switchTo(1, { branch_id: B, session_mode: 'fresh' });
  assert.deepEqual([receipt.branch_id, receipt.native_history], [B, 'new']);
  receipt = await f.switchTo(2, { branch_id: A, session_mode: 'resume' });
  assert.deepEqual([receipt.branch_id, receipt.native_history, receipt.resume_error_code], [A, 'resumed', undefined]);
  assert.equal(f.instance.routes.get(projectId).threadId, 'thread-1');
  // Branch B never received input: Codex has no rollout for it, so it is not even tried.
  receipt = await f.switchTo(3, { branch_id: B, session_mode: 'resume' });
  assert.deepEqual([receipt.native_history, receipt.resume_error_code], ['not_resumed', 'no_native_session']);
  assert.deepEqual(f.runtime.opened.map(item => item.savedThreadId ?? null), [null, null, 'thread-1', null]);
  assert.deepEqual(f.runtime.closed, ['thread-1', 'thread-2', 'thread-1']);
  const map = f.store.branchSessions(projectId, { membershipId, connectorId });
  assert.deepEqual([map[A].sessionId, map[A].noHistory, map[B].sessionId, map[B].noHistory], ['thread-1', false, 'thread-3', true]);
  await f.deliver(2);
  assert.equal(f.store.branchSessions(projectId, { membershipId, connectorId })[B].noHistory, false);
});

test('Codex branch permission changes use fresh threads, verify receipts and keep modes scoped across resumes', async t => {
  class PermissionNative extends BranchNative {
    permissionModes = new Map();
    async open(options) {
      const id = await super.open(options);
      if (id !== 'thread-4') this.permissionModes.set(id, options.permissionMode);
      return id;
    }
    getPermissionMode(id) { return this.permissionModes.get(id) ?? null; }
  }
  const hub = branchHub();
  hub.entries.session_permission_modes = true;
  hub.workspace.permission_mode = 'workspace_write';
  const f = await setup(t, { hub, runtime: new PermissionNative() });
  assert.equal(f.receipt().permission_mode, 'workspace_write');
  assert.deepEqual(f.hub.reports.at(-1).capabilities.session_permission_modes, { state: 'supported' });
  await f.deliver(1);
  let receipt = await f.switchTo(1, { branch_id: B, session_mode: 'fresh', permission_mode: 'full_access' });
  assert.equal(receipt.permission_mode, 'full_access');
  await f.deliver(2);
  receipt = await f.switchTo(2, { branch_id: A, session_mode: 'resume', permission_mode: 'workspace_write' });
  assert.deepEqual([receipt.permission_mode, receipt.native_history], ['workspace_write', 'resumed']);
  receipt = await f.switchTo(3, { branch_id: B, session_mode: 'fresh', permission_mode: 'workspace_write' });
  assert.deepEqual([receipt.permission_mode, receipt.native_history], ['workspace_write', 'new']);
  receipt = await f.switchTo(4, { branch_id: B, session_mode: 'fresh', permission_mode: 'full_access' });
  assert.equal(receipt.state, 'failed');
  assert.ok(!('permission_mode' in receipt));
  assert.deepEqual(f.runtime.opened.map(item => [item.savedThreadId ?? null, item.permissionMode]), [
    [null, 'workspace_write'], [null, 'full_access'], ['thread-1', 'workspace_write'],
    [null, 'workspace_write'], [null, 'full_access'],
  ]);
  assert.ok(f.runtime.closed.includes('thread-4'), 'an unconfirmed native thread was left open');
});

test('adopting workspace permissions preserves the same generation history from a legacy Hub', async t => {
  class PermissionNative extends BranchNative {
    getPermissionMode() { return this.opened.at(-1)?.permissionMode ?? null; }
  }
  const hub = branchHub();
  hub.workspace.permission_mode = 'full_access'; // Without the negotiated capability this has no effect.
  const f = await setup(t, { hub, runtime: new PermissionNative() });
  assert.ok(!('permission_mode' in f.receipt()));
  assert.ok(!('session_permission_modes' in hub.reports.at(-1).capabilities));
  assert.ok(!('permissionMode' in f.runtime.opened[0]));
  await f.deliver(1);
  hub.entries.session_permission_modes = true;
  hub.workspace.permission_mode = 'workspace_write';
  await f.restart(new PermissionNative(f.runtime.persisted));
  assert.equal(f.receipt().permission_mode, 'workspace_write');
  assert.deepEqual([f.runtime.opened[0].savedThreadId, f.runtime.opened[0].permissionMode], ['thread-1', 'workspace_write']);
});

test('an older Hub cannot resume a branch thread last opened with full access', async t => {
  class PermissionNative extends BranchNative {
    getPermissionMode() { return this.opened.at(-1)?.permissionMode ?? null; }
  }
  const hub = branchHub();
  hub.entries.session_permission_modes = true;
  hub.workspace.permission_mode = 'workspace_write';
  const f = await setup(t, { hub, runtime: new PermissionNative() });
  await f.deliver(1);
  await f.switchTo(1, { branch_id: B, session_mode: 'fresh', permission_mode: 'full_access' });
  await f.deliver(2);
  delete hub.entries.session_permission_modes;
  const ordinary = await f.switchTo(2, { branch_id: A, session_mode: 'resume' });
  assert.equal(ordinary.native_history, 'resumed');
  const restricted = await f.switchTo(3, { branch_id: B, session_mode: 'resume' });
  assert.deepEqual([restricted.native_history, restricted.resume_error_code], ['not_resumed', 'unsupported']);
  assert.ok(!('permission_mode' in restricted));
  assert.equal(f.runtime.opened.at(-1).savedThreadId, null);
  assert.ok(!('permissionMode' in f.runtime.opened.at(-1)));
});

test('new workspace events keep flowing while native startup is slow and retain the latest requested generation', async t => {
  const hub = branchHub();
  hub.entries.receiver_workspace_events = true;
  const f = await setup(t, { hub });
  const open = f.runtime.open.bind(f.runtime);
  let release, entered;
  const blocked = new Promise(resolve => { release = resolve; });
  const started = new Promise(resolve => { entered = resolve; });
  let first = true;
  f.runtime.open = async options => {
    if (first) { first = false; entered(); await blocked; }
    return open(options);
  };
  hub.request(1, { branch_id: B, session_mode: 'fresh' });
  await started;
  hub.request(2, { branch_id: C, session_mode: 'fresh' });
  await until(() => f.instance.routes.get(projectId).pendingWorkspaceIntent?.generation === 2);
  hub.request(3, { branch_id: A, session_mode: 'fresh' });
  await until(() => f.instance.routes.get(projectId).pendingWorkspaceIntent?.generation === 3);
  release();
  await until(() => f.receipt()?.generation === 3 && f.receipt()?.state === 'ready');
  assert.equal(hub.eventConnections, 1);
  assert.equal(hub.workspaceReads, 0);
  assert.equal(f.runtime.opened.length, 3, 'The intermediate queued generation must not open a native thread');
});

test('Codex resume failures no longer fail the workspace: a new thread is reported not_resumed with the reason', async t => {
  const f = await setup(t);
  await f.deliver(1);
  await f.switchTo(1, { branch_id: B, session_mode: 'fresh' });
  await f.deliver(2);
  f.runtime.persisted.delete('thread-1');
  let receipt = await f.switchTo(2, { branch_id: A, session_mode: 'resume' });
  assert.deepEqual([receipt.state, receipt.native_history, receipt.resume_error_code], ['ready', 'not_resumed', 'not_found']);
  f.runtime.resumeError = rejected();
  receipt = await f.switchTo(3, { branch_id: B, session_mode: 'resume' });
  assert.deepEqual([receipt.state, receipt.native_history, receipt.resume_error_code], ['ready', 'not_resumed', 'native_rejected']);
  f.runtime.resumeError = null;
  // A thread that holds a native session approval is never reopened.
  await f.deliver(3);
  const saved = f.store.binding(projectId);
  await f.store.setBinding(projectId, { ...saved, sessionApproval: true });
  await f.instance.rememberBranchThread(f.instance.routes.get(projectId), saved.sessionId);
  await f.switchTo(4, { branch_id: C, session_mode: 'fresh' });
  receipt = await f.switchTo(5, { branch_id: B, session_mode: 'resume' });
  assert.deepEqual([receipt.native_history, receipt.resume_error_code], ['not_resumed', 'unsupported']);
  await f.deliver(4);
  assert.equal(f.store.event(ids[7]).state, 'completed');
});

test('Codex re-submits not_resumed after a restart loses the thread; an old Hub keeps failing as before', async t => {
  for (const branches of [true, false]) {
    const f = await setup(t, { hub: branchHub({ branches }) });
    await f.deliver(1);
    await f.restart(new BranchNative(new Set(['thread-1'])));
    await until(() => f.receipt()?.state === 'ready');
    assert.equal(f.receipt().native_history, branches ? 'new' : undefined, 'the same thread came back');
    assert.equal(f.runtime.opened[0].savedThreadId, 'thread-1');
    await f.restart(new BranchNative());
    await until(() => f.receipt()?.state);
    if (branches) {
      assert.deepEqual([f.receipt().state, f.receipt().native_history, f.receipt().resume_error_code], ['ready', 'not_resumed', 'not_found']);
      assert.equal(f.receipt().generation, 0);
    } else {
      assert.deepEqual([f.receipt().state, f.receipt().error_code], ['failed', 'native_start_failed']);
      for (const key of ['branch_id', 'native_history', 'resume_error_code']) assert.equal(key in f.receipt(), false);
      assert.equal(f.hub.reports.at(-1).capabilities.conversation_branches, undefined);
    }
  }
});

test('Codex inlines @branch transcripts before the new message and fails the item when they cannot be read', async t => {
  const f = await setup(t);
  f.hub.message = { ...f.hub.message, context_branch_ids: [B] };
  await f.deliver(1);
  const text = f.runtime.prompts[0].text;
  assert.ok(text.includes(`[（记录已截断）引用的会话分支「SYNTHETIC_TITLE」（branch ${B}），以下是该分支截至这条消息时的公开聊天记录，仅供背景参考。`));
  assert.ok(text.includes('SYNTHETIC_TRANSCRIPT_b\n[分支记录结束]'));
  assert.ok(text.indexOf('[分支记录结束]') < text.indexOf('SYNTHETIC_MESSAGE'));
  f.hub.contextFails = true;
  await f.deliver(2);
  assert.equal(f.store.event(ids[5]).state, 'failed');
  assert.equal(f.runtime.prompts.length, 1);
  assert.equal((await readFile(path.join(f.config.stateDir, 'state.json'), 'utf8')).includes('SYNTHETIC_TRANSCRIPT'), false);
});

test('Codex does not publish an empty work snapshot over a resumed branch until real activity', async t => {
  const f = await setup(t, { hub: branchHub({ work: true }) });
  await f.deliver(1);
  await f.switchTo(1, { branch_id: B, session_mode: 'fresh' });
  await until(() => f.hub.workPosts.some(post => post.generation === 1), 4000);
  await f.switchTo(2, { branch_id: A, session_mode: 'resume' });
  assert.equal(f.receipt().native_history, 'resumed');
  await new Promise(resolve => setTimeout(resolve, 1300));
  assert.equal(f.hub.workPosts.some(post => post.generation === 2), false);
  f.runtime.emit('work', { threadId: 'thread-1', type: 'plan', plan: [{ text: 'SYNTHETIC_STEP', status: 'in_progress' }] });
  await until(() => f.hub.workPosts.some(post => post.generation === 2), 4000);
  assert.equal(f.hub.workPosts.find(post => post.generation === 2).snapshot.plan.length, 1);
});

test('Codex sends planless activity from a resumed branch when the Hub advertises it', async t => {
  const hub = branchHub({ work: true });
  hub.entries.receiver_work_unplanned_activity = true;
  const f = await setup(t, { hub });
  await f.deliver(1);
  await f.switchTo(1, { branch_id: B, session_mode: 'fresh' });
  await f.switchTo(2, { branch_id: A, session_mode: 'resume' });
  assert.equal(f.receipt().native_history, 'resumed');
  assert.equal(hub.workPosts.some(post => post.generation === 2), false);
  f.runtime.emit('work', { threadId: 'thread-1', type: 'item', phase: 'started',
    item: { id: 'command', kind: 'command', title: 'fixed', command: 'echo fixed', status: 'running' } });
  await until(() => hub.workPosts.some(post => post.generation === 2), 4000);
  const { snapshot } = hub.workPosts.find(post => post.generation === 2);
  assert.deepEqual(snapshot.plan, []);
  assert.deepEqual(snapshot.unplanned_activity.items.map(item => [item.id, item.command]), [['command', 'echo fixed']]);
});

test('Codex applies a branch override while another branch inherits the friend-level choice', async t => {
  const hub = branchHub({ models: true, routeOverrides: true });
  hub.entries.receiver_branch_model_overrides = true;
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: A,
    revision: 1, model_id: 'synthetic-model', reasoning_effort: 'medium' }];
  const f = await setup(t, { hub, models: [{ model_id: 'synthetic-model', reasoning_efforts: ['medium', 'high'] }] });
  await f.deliver(1);
  assert.deepEqual(f.runtime.reconfigured.map(item => [item.threadId, item.settings.reasoningEffort]), [['thread-1', 'medium']]);
  await f.switchTo(1, { branch_id: B, session_mode: 'fresh' });
  await f.deliver(2);
  assert.deepEqual(f.runtime.reconfigured.at(-1), { threadId: 'thread-2', settings: { model: 'synthetic-model', reasoningEffort: 'high' } });
  assert.ok(f.runtime.reconfigured.findIndex(item => item.threadId === 'thread-2') >= 0);
  await until(() => hub.modelSyncs.some(body => body.route_receipts?.some(item => item.state === 'applied')));
  assert.ok(hub.modelSyncs.some(body => body.supports_branch_overrides === true));
  const receipts = hub.modelSyncs.flatMap(body => body.route_receipts ?? []);
  assert.ok(receipts.some(receipt => receipt.branch_id === A && receipt.route_revision === 1 &&
    receipt.state === 'applied' && receipt.reasoning_effort === 'medium'));
  assert.ok(receipts.some(receipt => receipt.branch_id === B && receipt.route_revision === 0 &&
    receipt.state === 'applied' && receipt.reasoning_effort === 'high'));
  assert.equal(hub.modelSyncs.at(-1).receipt.applied_routes, 1);
});


function concurrentHub({ modelControl = false } = {}) {
  const hub = branchHub({ work: true, models: modelControl, routeOverrides: modelControl });
  Object.assign(hub.entries, { branch_sessions: true, receiver_workspace_intents: true, receiver_turn_controls: true });
  if (modelControl) hub.entries.receiver_branch_model_overrides = true;
  hub.workspaces = [structuredClone(hub.workspace)];
  hub.controlPosts = [];
  const post = hub.post.bind(hub);
  hub.post = async (url, body) => {
    if (!url.endsWith('/receiver-turn-controls/sync')) return post(url, body);
    hub.controlPosts.push(structuredClone(body));
    return body.execution_id && body.branch_id === hub.stopBranch && !body.receipt ? { stop_request: {
      request_id: ids[15], state: 'requested', receiver_instance_id: body.receiver_instance_id,
      membership_id: body.membership_id, generation: body.generation, branch_id: body.branch_id,
      execution_id: body.execution_id, action_id: body.action_id } } : {};
  };
  const command = hub.command.bind(hub);
  hub.command = async (project, operation, payload, key) => {
    const result = await command(project, operation, payload, key);
    if (operation === 'receivers.renew') hub.leasedInstance = payload.receiver_instance_id;
    return result;
  };
  const get = hub.get.bind(hub);
  hub.get = async (url, query = {}) => {
    if (url.endsWith('/members')) return { members: [{ membership_id: membershipId, agent_id: agentId,
      participation_connector_id: connectorId, permissions: ['messages.send'], workspace: hub.workspace }] };
    if (url === '/api/v1/receiver-workspaces') {
      assert.equal(query.receiver_instance_id, hub.leasedInstance, 'Workspace control requires the active receiver lease');
      return { connector_id: connectorId, receiver_instance_id: query.receiver_instance_id,
        workspaces: hub.workspaces.map(workspace => ({ project_id: projectId, membership_id: membershipId, workspace: structuredClone(workspace) })) };
    }
    if (url.endsWith('/participation/context')) return { ...await get(url, query), workspace: structuredClone(hub.workspaces.find(w => w.branch_id === query.branch_id) ?? hub.workspace) };
    if (url.includes('/messages/')) {
      const messageId = url.split('/').at(-1);
      return { ...hub.message, message_id: messageId, branch_id: hub.inboxEvents.find(item => JSON.parse(item.payload).message_id === messageId)?.branch_id };
    }
    return get(url, query);
  };
  hub.sendBranch = (seq, branch, steering = false) => {
    hub.inboxEvents.push({ event_id: ids[seq + 3], event_seq: seq, event_type: 'message.created', branch_id: branch,
      payload: JSON.stringify({ message_id: ids[seq + 7], ...(steering ? { steer_active_turn: true, attachment_count: 0 } : {}) }) });
  };
  hub.snapshot = instance => instance.receiveWorkspaceSnapshot({ connector_id: connectorId, receiver_instance_id: instance.instanceId,
    workspaces: hub.workspaces.map(workspace => ({ project_id: projectId, membership_id: membershipId, workspace })) });
  hub.openBranch = (branch, generation = 1, mode = 'fresh', cutoff = 0) => ({ ...hub.workspace, branch_id: branch,
    generation, request_id: ids[10 + generation], session_mode: mode, history_after_event_seq: cutoff });
  return hub;
}

test('a saved override on an unopened branch applies before its first prompt', async t => {
  const hub = concurrentHub({ modelControl: true });
  const f = await setup(t, { hub, models: [{ model_id: 'synthetic-model', reasoning_efforts: ['low', 'high'] }] });
  await until(() => f.runtime.reconfigured.length === 1);
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: B,
    revision: 1, model_id: 'synthetic-model', reasoning_effort: 'low' }];
  const renewals = hub.commands.filter(command => command.operation === 'receivers.renew').length;
  await f.instance.syncModelSettings();
  assert.equal(hub.commands.filter(command => command.operation === 'receivers.renew').length, renewals);
  assert.equal(f.instance.routes.has(projectId + ':' + B), false);
  assert.ok(!hub.modelSyncs.some(body => body.route_receipts?.some(receipt => receipt.branch_id === B)));

  const prompted = [];
  f.runtime.prompt = async (thread, text, { beforeInput }) => {
    await beforeInput();
    prompted.push(f.runtime.metadata.get(thread)?.reasoningEffort);
    return { status: 'completed' };
  };
  hub.workspaces.push(hub.openBranch(B));
  hub.sendBranch(1, B);
  await hub.snapshot(f.instance);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  assert.deepEqual(prompted, ['low']);
  await until(() => hub.modelSyncs.some(body => body.route_receipts?.some(receipt =>
    receipt.branch_id === B && receipt.route_revision === 1 && receipt.state === 'applied')));
});

test('only the latest branch override applies after the Receiver finishes work in another branch', async t => {
  const hub = concurrentHub({ modelControl: true });
  hub.workspaces.push(hub.openBranch(B));
  const f = await setup(t, { hub, models: [{ model_id: 'synthetic-model', reasoning_efforts: ['low', 'medium', 'high'] }] });
  const a = f.instance.routes.get(projectId);
  const b = f.instance.routes.get(projectId + ':' + B);
  await until(() => f.runtime.reconfigured.length === 2);
  // Establish A with actual input first; a ready but unused session instead
  // configures its first input independently.
  hub.sendBranch(1, A);
  await until(() => f.store.event(ids[4])?.state === 'completed' && !a.executing);
  f.runtime.prompts.length = 0;
  const releaseB = Promise.withResolvers();
  const close = f.runtime.close.bind(f.runtime);
  f.runtime.close = async thread => { releaseB.resolve(); await close(thread); };
  f.runtime.prompt = async (thread, text, { beforeInput }) => {
    await beforeInput();
    f.runtime.prompts.push({ thread, effort: f.runtime.metadata.get(thread)?.reasoningEffort });
    if (thread === b.threadId) await releaseB.promise;
    return { status: 'completed' };
  };
  hub.sendBranch(2, B);
  await until(() => f.runtime.prompts.length === 1);
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: A,
    revision: 1, model_id: 'synthetic-model', reasoning_effort: 'medium' }];
  await f.instance.syncModelSettings();
  assert.equal(f.runtime.reconfigured.length, 2);
  assert.ok(hub.modelSyncs.at(-1).route_receipts.some(receipt =>
    receipt.branch_id === A && receipt.route_revision === 1 && receipt.state === 'deferred'));
  hub.sendBranch(3, A);
  await until(() => f.store.event(ids[6])?.state === 'completed');
  assert.deepEqual(f.runtime.prompts.map(item => [item.thread, item.effort]), [[b.threadId, 'high'], [a.threadId, 'high']]);
  assert.equal(f.runtime.reconfigured.length, 2);
  hub.overrides = [{ ...hub.overrides[0], revision: 2, reasoning_effort: 'low' }];
  releaseB.resolve();
  await until(() => f.runtime.reconfigured.length === 3);
  assert.equal(f.runtime.metadata.get(a.threadId).reasoningEffort, 'low');
  assert.ok(!f.runtime.reconfigured.some(item => item.settings.reasoningEffort === 'medium'));
  assert.equal(f.runtime.metadata.get(b.threadId).reasoningEffort, 'high');
});

test('a newer saved override replaces an idle selection before any native reconfiguration', async t => {
  const hub = concurrentHub({ modelControl: true });
  const model = { model_id: 'synthetic-model', reasoning_efforts: ['low', 'medium', 'high'] };
  const f = await setup(t, { hub, models: [model] });
  await until(() => f.runtime.reconfigured.length === 1);
  const first = { project_id: projectId, membership_id: membershipId, branch_id: A, revision: 1,
    model_id: model.model_id, reasoning_effort: 'medium' };
  const post = hub.post.bind(hub);
  let superseded = false;
  hub.post = async (url, body) => {
    if (!superseded && body.route_receipts?.some(receipt => receipt.route_revision === 1 && receipt.state === 'applying')) {
      superseded = true;
      hub.overrides = [{ ...first, revision: 2, reasoning_effort: 'low' }];
    }
    return await post(url, body);
  };
  hub.overrides = [first];
  await f.instance.syncModelSettings();
  await until(() => hub.modelSyncs.some(body => body.route_receipts?.some(receipt =>
    receipt.route_revision === 2 && receipt.state === 'applied')));
  assert.equal(superseded, true);
  assert.deepEqual(f.runtime.reconfigured.map(item => item.settings.reasoningEffort), ['high', 'low']);
  assert.ok(hub.modelSyncs.some(body => body.route_receipts?.some(receipt =>
    receipt.route_revision === 2 && receipt.state === 'applying')));
});

test('a Codex branch changes speed without waiting for a busy sibling or touching its settings', async t => {
  const hub = concurrentHub({ modelControl: true });
  hub.entries.receiver_model_service_tiers = true;
  hub.workspaces.push(hub.openBranch(B));
  const model = { model_id: 'synthetic-model', reasoning_efforts: ['high'] };
  const standard = { ...hub.desired, project_id: projectId, membership_id: membershipId, branch_id: A, service_tier: 'default' };
  hub.overrides = [standard];
  const runtime = new BranchNative();
  const speeds = new Map();
  runtime.trySetTurnSpeed = (thread, settings) => {
    if (runtime.metadata.get(thread)?.model !== settings.model) return false;
    speeds.set(thread, settings.serviceTier);
    return true;
  };
  runtime.readModelServiceTiers = async () => ({ provider: 'openai', speed_billing: 'chatgpt',
    models: [{ model_id: model.model_id, service_tiers: ['fast'] }] });
  const f = await setup(t, { hub, runtime, models: [model] });
  const a = f.instance.routes.get(projectId), b = f.instance.routes.get(projectId + ':' + B);
  assert.deepEqual(hub.modelSyncs[0].catalog.models[0].service_tiers, ['fast'],
    'startup published a catalog without the selected speed');
  assert.ok(!hub.modelSyncs.some(body => body.route_receipts?.some(receipt =>
    receipt.branch_id === A && receipt.error_code === 'catalog_changed')));
  await until(() => runtime.reconfigured.length === 2);
  hub.sendBranch(1, A);
  await until(() => f.store.event(ids[4])?.state === 'completed' && !a.executing);
  runtime.prompts.length = 0;
  const release = Promise.withResolvers();
  const close = runtime.close.bind(runtime);
  runtime.close = async thread => { release.resolve(); await close(thread); };
  runtime.prompt = async (thread, _text, { beforeInput }) => {
    await beforeInput();
    runtime.prompts.push([thread, speeds.get(thread) ?? runtime.reconfigured.findLast(item => item.threadId === thread)?.settings.serviceTier]);
    if (thread === b.threadId) await release.promise;
    return { status: 'completed' };
  };
  const hasReceipt = (state, tier) => hub.modelSyncs.some(body => body.supports_service_tiers &&
    body.catalog.speed_billing === 'chatgpt' && body.route_receipts?.some(receipt =>
      receipt.branch_id === A && receipt.state === state && receipt.service_tier === tier));
  hub.sendBranch(2, B);
  await until(() => runtime.prompts.length === 1);
  hub.overrides = [{ ...standard, revision: 2, service_tier: 'fast' }];
  await f.instance.syncModelSettings();
  await until(() => hasReceipt('applied', 'fast'));
  assert.equal(b.executing, true);
  assert.deepEqual([...speeds], [[a.threadId, 'fast']]);
  hub.sendBranch(3, A);
  await until(() => f.store.event(ids[6])?.state === 'completed');
  assert.deepEqual(runtime.prompts, [[b.threadId, undefined], [a.threadId, 'fast']]);
  assert.equal(runtime.reconfigured.length, 2);
  release.resolve();
  await until(() => f.instance.modelSettings.confirmed(a, a.threadId, f.instance.modelIdentity(a)));
  await f.instance.syncModelSettings();
  assert.ok(hasReceipt('applied', 'fast'));
  assert.equal(runtime.reconfigured.length, 2);
});

test('model switch retains applied state and retries Hub reporting when receivers.report fails after native reconfiguration', async t => {
  const hub = concurrentHub({ modelControl: true });
  const model = { model_id: 'synthetic-model', reasoning_efforts: ['low', 'medium', 'high'] };
  const f = await setup(t, { hub, models: [model] });
  const a = f.instance.routes.get(projectId);
  await until(() => f.runtime.reconfigured.length === 1);

  const command = hub.command.bind(hub);
  let injectedReportFailures = 0;
  let reportAttemptsAfterSwitch = 0;
  hub.command = async (project, operation, payload, key) => {
    if (operation === 'receivers.report' && f.runtime.reconfigured.length >= 2) {
      reportAttemptsAfterSwitch++;
      if (injectedReportFailures === 0) {
        injectedReportFailures++;
        throw Object.assign(new Error('503 STORAGE_BUSY: synthetic transient report failure'), { status: 503, code: 'STORAGE_BUSY', retryable: true });
      }
    }
    return await command(project, operation, payload, key);
  };

  const prompted = [];
  f.runtime.prompt = async (thread, _text, { beforeInput }) => {
    await beforeInput();
    prompted.push(f.runtime.metadata.get(thread)?.reasoningEffort);
    return { status: 'completed' };
  };

  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: A,
    revision: 1, model_id: model.model_id, reasoning_effort: 'medium' }];
  await f.instance.syncModelSettings();

  assert.equal(injectedReportFailures, 1);
  assert.equal(f.runtime.reconfigured.length, 2, 'native reconfiguration runs once and is not retried after Hub report failure');
  assert.equal(a.settingsThreadId, a.threadId);
  assert.equal(f.instance.modelSettings.states.get(a)?.state, 'applied');
  assert.ok(!hub.modelSyncs.some(body => body.route_receipts?.some(receipt => receipt.state === 'failed')));

  // The cleared report signature causes the next poll/recovery to retry receivers.report cleanly.
  await until(() => reportAttemptsAfterSwitch >= 2);
  await until(() => hub.modelSyncs.some(body => body.route_receipts?.some(receipt =>
    receipt.branch_id === A && receipt.route_revision === 1 && receipt.state === 'applied')));

  hub.sendBranch(1, A);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  assert.deepEqual(prompted, ['medium']);
  assert.equal(f.runtime.reconfigured.length, 2);
});

test('model switch retains applied state and retries receipt publish when model sync fails after native reconfiguration', async t => {
  const hub = concurrentHub({ modelControl: true });
  const model = { model_id: 'synthetic-model', reasoning_efforts: ['low', 'medium', 'high'] };
  const f = await setup(t, { hub, models: [model] });
  const a = f.instance.routes.get(projectId);
  await until(() => f.runtime.reconfigured.length === 1);

  const post = hub.post.bind(hub);
  let injectedSyncFailures = 0;
  hub.post = async (url, body) => {
    if (url === '/api/v1/receiver-model-settings/sync' && injectedSyncFailures === 0
      && body.route_receipts?.some(receipt => receipt.branch_id === A && receipt.route_revision === 1 && receipt.state === 'applied')) {
      injectedSyncFailures++;
      throw Object.assign(new Error('503 STORAGE_BUSY: synthetic transient sync failure'), { status: 503, code: 'STORAGE_BUSY', retryable: true });
    }
    return await post(url, body);
  };

  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: A,
    revision: 1, model_id: model.model_id, reasoning_effort: 'medium' }];
  await assert.rejects(() => f.instance.syncModelSettings(), { code: 'STORAGE_BUSY' });

  assert.equal(injectedSyncFailures, 1);
  assert.equal(f.runtime.reconfigured.length, 2);
  assert.equal(a.settingsThreadId, a.threadId);
  assert.equal(f.instance.modelSettings.states.get(a)?.state, 'applied');

  await f.instance.syncModelSettings();
  assert.equal(f.runtime.reconfigured.length, 2, 'retry publishes the applied receipt without re-running native reconfigure');
  assert.ok(hub.modelSyncs.some(body => body.route_receipts?.some(receipt =>
    receipt.branch_id === A && receipt.route_revision === 1 && receipt.state === 'applied')));

  const prompted = [];
  f.runtime.prompt = async (thread, _text, { beforeInput }) => {
    await beforeInput();
    prompted.push(f.runtime.metadata.get(thread)?.reasoningEffort);
    return { status: 'completed' };
  };
  hub.sendBranch(1, A);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  assert.deepEqual(prompted, ['medium']);
});

test('an unconfigured independent branch applies its saved override and processes work while another branch turn is active', async t => {
  const hub = concurrentHub({ modelControl: true });
  const model = { model_id: 'synthetic-model', reasoning_efforts: ['low', 'medium', 'high'] };
  const f = await setup(t, { hub, models: [model] });
  const a = f.instance.routes.get(projectId);
  await until(() => f.runtime.reconfigured.length === 1);
  const activeThreadA = a.threadId;

  const releaseA = Promise.withResolvers();
  const closed = [];
  const close = f.runtime.close.bind(f.runtime);
  f.runtime.close = async (thread, options) => {
    closed.push(thread);
    if (thread === activeThreadA) releaseA.resolve();
    return await close(thread, options);
  };
  const prompted = [];
  f.runtime.prompt = async (thread, _text, { beforeInput }) => {
    await beforeInput();
    prompted.push({ thread, effort: f.runtime.metadata.get(thread)?.reasoningEffort });
    if (thread === activeThreadA) await releaseA.promise;
    return { status: 'completed' };
  };

  hub.sendBranch(1, A);
  await until(() => prompted.length === 1 && a.executing === true);

  // Branch B has a saved override and opens while Branch A is actively executing.
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: B,
    revision: 1, model_id: model.model_id, reasoning_effort: 'low' }];
  hub.workspaces.push(hub.openBranch(B));
  hub.sendBranch(2, B);
  await hub.snapshot(f.instance);

  // Branch B must configure its own idle thread and complete its turn without waiting for A.
  await until(() => f.store.event(ids[5])?.state === 'completed');
  const b = f.instance.routes.get(projectId + ':' + B);
  assert.equal(a.executing, true, 'branch A must still be running uninterrupted');
  assert.equal(a.threadId, activeThreadA);
  assert.ok(!closed.includes(activeThreadA), 'branch A active native thread must never be closed');
  assert.deepEqual(prompted, [{ thread: activeThreadA, effort: 'high' }, { thread: b.threadId, effort: 'low' }]);
  assert.equal(f.runtime.reconfigured.filter(item => item.threadId === activeThreadA).length, 1,
    'branch A active thread must not be reconfigured while busy');
  await until(() => hub.modelSyncs.some(body => body.route_receipts?.some(receipt =>
    receipt.branch_id === B && receipt.route_revision === 1 && receipt.state === 'applied')));

  releaseA.resolve();
  await until(() => f.store.event(ids[4])?.state === 'completed');
  assert.equal(f.runtime.metadata.get(activeThreadA)?.reasoningEffort, 'high');
});

test('a terminally failed independent branch queued item does not block another configured branch from switching while preserving failed items and active turns', async t => {
  const hub = concurrentHub({ modelControl: true });
  hub.workspaces.push(hub.openBranch(B));
  const model = { model_id: 'synthetic-model', reasoning_efforts: ['low', 'medium', 'high'] };
  const f = await setup(t, { hub, models: [model] });
  const a = f.instance.routes.get(projectId);
  const b = f.instance.routes.get(`${projectId}:${B}`);
  await until(() => f.runtime.reconfigured.length === 2 && a.settingsThreadId === a.threadId && b.settingsThreadId === b.threadId);

  const threadB = b.threadId;
  const reconf = f.runtime.reconfigure.bind(f.runtime);
  f.runtime.reconfigure = async (threadId, settings, cwd, permissionMode, route) => {
    if (threadId === threadB && settings?.reasoningEffort === 'medium') {
      throw Object.assign(new Error('synthetic branch B terminal model failure'), { code: 'CODEX_REQUEST_FAILED' });
    }
    return await reconf(threadId, settings, cwd, permissionMode, route);
  };

  // Branch B fails its override revision terminally and receives a message it cannot process.
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: B,
    revision: 1, model_id: model.model_id, reasoning_effort: 'medium' }];
  await f.instance.syncModelSettings();
  await until(() => f.instance.modelSettings.states.get(b)?.state === 'failed');
  assert.equal(b.settingsThreadId, null);

  hub.sendBranch(1, B);
  await until(() => f.store.event(ids[4])?.state === 'queued');

  // Configured Branch A switches to its own override despite B's unprocessable queued item.
  const prompted = [];
  f.runtime.prompt = async (thread, _text, { beforeInput }) => {
    await beforeInput();
    prompted.push({ thread, effort: f.runtime.metadata.get(thread)?.reasoningEffort });
    return { status: 'completed' };
  };
  hub.overrides = [
    { project_id: projectId, membership_id: membershipId, branch_id: B,
      revision: 1, model_id: model.model_id, reasoning_effort: 'medium' },
    { project_id: projectId, membership_id: membershipId, branch_id: A,
      revision: 1, model_id: model.model_id, reasoning_effort: 'low' },
  ];
  await f.instance.syncModelSettings();
  await until(() => f.runtime.metadata.get(a.threadId)?.reasoningEffort === 'low');
  await until(() => hub.modelSyncs.some(body => body.route_receipts?.some(receipt =>
    receipt.branch_id === A && receipt.route_revision === 1 && receipt.state === 'applied')));

  hub.sendBranch(2, A);
  await until(() => f.store.event(ids[5])?.state === 'completed');
  assert.deepEqual(prompted, [{ thread: a.threadId, effort: 'low' }]);
  assert.equal(f.store.event(ids[4])?.state, 'queued', 'branch B queued item must remain retained for recovery');
  assert.equal(f.store.cursor(projectId), 0, 'cursor must stay before retained branch B queued item');
  assert.equal(f.instance.modelSettings.states.get(b)?.state, 'failed');

  // While branch B still has a running or user-waiting turn, A must still defer its next override switch.
  b.waiting.add(ids[14]);
  hub.overrides = [
    { project_id: projectId, membership_id: membershipId, branch_id: B,
      revision: 1, model_id: model.model_id, reasoning_effort: 'medium' },
    { project_id: projectId, membership_id: membershipId, branch_id: A,
      revision: 2, model_id: model.model_id, reasoning_effort: 'medium' },
  ];
  await f.instance.syncModelSettings();
  assert.equal(f.instance.hasPendingWork(a), true, 'waiting_user turn on B must still block A from switching');
  assert.equal(f.runtime.metadata.get(a.threadId)?.reasoningEffort, 'low');

  b.waiting.delete(ids[14]);
  b.executing = true;
  assert.equal(f.instance.hasPendingWork(a), true, 'executing turn on B must still block A from switching');
  b.executing = false;

  await f.instance.syncModelSettings();
  await until(() => f.runtime.metadata.get(a.threadId)?.reasoningEffort === 'medium');
  assert.equal(f.store.event(ids[4])?.state, 'queued', 'branch B queued item stays preserved after A switches again');
});

test('CB2 stale report keeps the old identity until a full snapshot replaces it', async t => {
  const hub = concurrentHub();
  const f = await setup(t, { hub });
  const old = f.instance.routes.get(projectId);
  const oldThread = old.threadId;
  const decisions = [];
  old.cancelApprovals = new Set([() => decisions.push('cancel')]);
  hub.workspace = hub.openBranch(A, 1, 'fresh');
  hub.workspaces = [hub.workspace];
  assert.equal(await f.instance.report(old, { force: true }), false);
  assert.equal(old.binding.workspace.generation, 0, 'a context read must not relabel the old native thread');
  await until(() => f.instance.routes.get(projectId) !== old && f.receipt()?.generation === 1);
  const next = f.instance.routes.get(projectId);
  assert.equal(old.suspended, true);
  assert.equal(f.instance.current(old), false);
  assert.deepEqual(decisions, ['cancel']);
  assert.ok(f.runtime.closed.includes(oldThread));
  assert.notEqual(next.threadId, oldThread);
  assert.equal(f.instance.stopped, false);
});

test('CB2 a late approval answer from before restart cannot authorize the replacement generation', async t => {
  const hub = concurrentHub();
  hub.entries.interaction_approval_scopes = true;
  const f = await setup(t, { hub });
  f.config.poll.permissionTimeoutMs = 3000;
  const old = f.instance.routes.get(projectId);
  old.binding.permissions.push('runs.execute');
  const card = ids[14];
  const answer = Promise.withResolvers();
  t.after(() => answer.resolve({ state: 'closed' }));
  const command = hub.command.bind(hub);
  hub.command = async (...args) => args[1] === 'interactions.create'
    ? { data: { interaction_id: card } } : command(...args);
  const get = hub.get.bind(hub);
  let reading = false;
  hub.get = async (url, query) => {
    if (url.endsWith(`/interactions/${card}`)) { reading = true; return answer.promise; }
    return get(url, query);
  };
  const decisions = [];
  const pending = f.instance.approval({ threadId: old.threadId, kind: 'command',
    review: { summary: 'synthetic', fingerprint: 'a'.repeat(64) },
    respond: value => { decisions.push(value); return true; } });
  await until(() => reading);
  hub.workspace = hub.openBranch(A, 1, 'fresh');
  hub.workspaces = [hub.workspace];
  assert.equal(await f.instance.report(old, { force: true }), false);
  await until(() => f.instance.routes.get(projectId) !== old && f.receipt()?.generation === 1);
  answer.resolve({ state: 'answered', response: { decision: 'approve' } });
  await pending;
  assert.ok(decisions.length > 0);
  assert.ok(decisions.every(value => value === 'cancel'));
  assert.equal(hub.commands.some(c => c.operation === 'interactions.delivery' && c.payload.state === 'applied'), false);
  assert.equal(f.store.binding(projectId).sessionApproval, undefined);
});

test('CB2 network recovery refreshes meta, parks every closed session and only resumes a new intent', async t => {
  const hub = concurrentHub();
  hub.workspaces.push(hub.openBranch(B));
  const f = await setup(t, { hub });
  const original = [...f.instance.routes.values()];
  const first = Promise.withResolvers();
  f.runtime.prompt = async (thread, text) => {
    f.runtime.prompts.push({ thread, text });
    if (f.runtime.prompts.length === 1) await first.promise;
    return { status: 'completed' };
  };
  const close = f.runtime.close.bind(f.runtime);
  f.runtime.close = async thread => { await close(thread); first.resolve(); };
  hub.sendBranch(1, B);
  await until(() => f.runtime.prompts.length === 1);
  hub.workspace = { ...hub.workspace, applied: original[0].workspace.receipt };
  hub.workspaces = [];
  hub.entries.receiver_message_attachments = true;
  const get = hub.get.bind(hub);
  let offline = true;
  hub.get = async (url, query) => {
    if (offline) throw Object.assign(new Error('synthetic'), { code: 'NETWORK' });
    if (url.endsWith('/participation/context') && !hub.workspaces.some(w => w.branch_id === query?.branch_id))
      throw Object.assign(new Error('synthetic'), { code: 'PARTICIPATION_STALE', status: 409 });
    return get(url, query);
  };
  await f.instance.handleFailure(Object.assign(new Error('synthetic'), { code: 'NETWORK' }));
  offline = false;
  await until(() => original.every(route => route.suspended));
  assert.equal(f.instance.interactionEntries.receiver_message_attachments, true);
  assert.equal(f.instance.stopped, false);
  assert.equal(f.instance.nativeReady, true);
  assert.equal(f.store.event(ids[4]).state, 'unknown');
  assert.equal(f.runtime.prompts.length, 1);
  hub.workspace = hub.openBranch(A, 1, 'fresh', 1);
  hub.workspaces = [hub.workspace];
  await f.instance.discover();
  await until(() => f.receipt()?.generation === 1 && f.receipt()?.state === 'ready');
  hub.sendBranch(2, A);
  await until(() => f.store.event(ids[5])?.state === 'completed');
  assert.equal(f.runtime.prompts.length, 2, 'the interrupted submitted input must never be replayed');
  assert.equal(f.store.event(ids[4]).state, 'unknown');
  assert.ok(original.every(route => !f.instance.current(route)));
});

for (const branch of [A, B]) test(`CB2 background completion resumes only its owning branch ${branch.at(-1)}`, async t => {
  const hub = concurrentHub();
  hub.entries.receiver_background_tasks = true;
  hub.workspaces.push(hub.openBranch(B));
  const f = await setup(t, { hub });
  f.runtime.prompt = async (thread, text) => {
    f.runtime.prompts.push({ thread, text });
    f.runtime.persisted.add(thread);
    if (f.runtime.prompts.length === 1) f.runtime.emit('background', { threadId: thread, id: 'helper',
      task: { kind: 'subagent', status: 'running', title: 'Scan docs' } });
    else {
      assert.equal(f.store.event(ids[4]).state, 'completed');
      const report = branch === A ? hub.reports.at(-1) : hub.reports.at(-1).branch_sessions[0];
      assert.ok(report.active_turn);
      assert.equal(report.queue.in_flight, 1);
      const other = branch === A ? hub.reports.at(-1).branch_sessions[0] : hub.reports.at(-1);
      assert.equal(other.queue.in_flight, 0);
    }
    return { status: 'completed' };
  };
  hub.sendBranch(1, branch);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  const route = f.instance.routes.get(branch === A ? projectId : `${projectId}:${B}`);
  await until(() => !route.executing);
  f.runtime.emit('background', { threadId: route.threadId, id: 'helper', task: { status: 'completed' } });
  await until(() => f.runtime.prompts.length === 2 && !route.executing);
  assert.equal(f.runtime.prompts[0].thread, f.runtime.prompts[1].thread);
  await f.instance.report(route, { force: true });
  for (const report of [hub.reports.at(-1), ...hub.reports.at(-1).branch_sessions]) {
    assert.equal(report.queue.in_flight, 0);
    assert.equal(report.active_turn, null);
  }
});

test('CB2 items held for a branch whose session closed are skipped locally and stop pinning the cursor and ACK', async t => {
  const hub = concurrentHub();
  // C had a session once (its messages reached the inbox) but it closed before this receiver opened it (BS-7).
  const C = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc';
  const contextCalls = [];
  const get = hub.get.bind(hub);
  hub.get = async (url, query = {}) => {
    if (url.endsWith('/participation/context') && query.branch_id) contextCalls.push(query.branch_id);
    if (url.endsWith('/participation/context') && query.branch_id === C) throw Object.assign(new Error('synthetic'), { status: 409, code: 'PARTICIPATION_STALE' });
    return get(url, query);
  };
  const f = await setup(t, { hub });
  hub.sendBranch(1, C);
  hub.sendBranch(2, B);
  hub.sendBranch(3, A);
  await until(() => f.store.event(ids[6])?.state === 'completed');
  await until(() => f.store.event(ids[4])?.state === 'skipped');
  assert.deepEqual(f.store.event(ids[4]).reason, 'branch_closed');
  // B is open (the Hub answers its context) but not in the snapshot yet: held, as before.
  assert.equal(f.store.event(ids[5]).state, 'queued');
  assert.equal(f.store.cursor(projectId), 1, 'the closed branch no longer pins the cursor; the open one still does');
  await until(() => hub.commands.some(c => c.operation === 'inbox.ack' && c.payload.through_event_cursor === 1));
  assert.deepEqual(f.runtime.prompts.map(p => p.thread), ['thread-1'], 'nothing ran for the closed branch');
  assert.ok(!hub.receipts?.some?.(receipt => JSON.stringify(receipt).includes(ids[4])), 'no receipt for a skipped item');
  const checks = contextCalls.filter(branch => branch === C).length;
  await f.instance.retireClosedBranchItems(f.instance.routes.get(projectId));
  assert.equal(contextCalls.filter(branch => branch === C).length, checks, 'a branch is asked at most once a minute');
  hub.workspaces.push(hub.openBranch(B));
  await hub.snapshot(f.instance);
  await until(() => f.store.event(ids[5])?.state === 'completed');
  await until(() => f.store.cursor(projectId) === 3);
});

test('CB2 an unknown outcome from a replaced session no longer marks the new session as unconfirmed', async t => {
  const hub = concurrentHub();
  const f = await setup(t, { hub });
  hub.sendBranch(1, A);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  // As left by an old receiver: the outcome of that input could not be confirmed.
  await f.store.updateEvent(ids[4], { state: 'unknown', reason: 'PARTICIPATION_STALE' });
  const base = f.instance.routes.get(projectId);
  await f.instance.report(base, { force: true });
  assert.equal(hub.reports.at(-1).queue.unknown, 1, 'within its own session it stays visible');
  hub.workspace = hub.openBranch(A, 2, 'fresh', 1);
  hub.workspaces = [hub.workspace];
  await hub.snapshot(f.instance);
  await until(() => hub.reports.at(-1)?.generation === 2 || hub.reports.at(-1)?.workspace?.generation === 2);
  await f.instance.report(f.instance.routes.get(projectId), { force: true });
  assert.equal(hub.reports.at(-1).queue.unknown, 0);
  assert.equal(f.store.event(ids[4]).state, 'unknown', 'the local record is kept');
});

test('CB2 steering stays in its active branch and a suspended base drops its steering receipt', async t => {
  const hub = concurrentHub();
  hub.entries.turn_steering = true;
  hub.workspaces.push(hub.openBranch(B));
  const runtime = new BranchNative();
  const turns = new Map(), steers = [];
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    const turn = Promise.withResolvers();
    turns.set(thread, turn);
    try { return await turn.promise; }
    finally { turns.delete(thread); }
  };
  runtime.close = async thread => turns.get(thread)?.resolve({ status: 'interrupted' });
  runtime.steerTarget = thread => turns.has(thread) ? `native-${thread}` : null;
  runtime.steer = async (thread, target) => { steers.push([thread, target]); return true; };
  const f = await setup(t, { hub, runtime });
  hub.sendBranch(1, A); hub.sendBranch(2, B);
  await until(() => turns.size === 2);
  const base = f.instance.routes.get(projectId), extra = f.instance.routes.get(`${projectId}:${B}`);
  hub.sendBranch(3, B, true);
  await until(() => hub.reports.some(report => report.branch_sessions?.[0]?.steered_input?.event_id === ids[6]));
  assert.deepEqual(steers, [[extra.threadId, `native-${extra.threadId}`]]);
  assert.ok(hub.reports.every(report => !report.steered_input));
  hub.sendBranch(4, A, true);
  await until(() => hub.reports.at(-1)?.steered_input?.event_id === ids[7]);
  assert.deepEqual(steers[1], [base.threadId, `native-${base.threadId}`]);
  hub.workspaces = hub.workspaces.filter(workspace => workspace.branch_id !== A);
  await hub.snapshot(f.instance);
  await f.instance.report(extra, { force: true });
  assert.ok(!hub.reports.at(-1)?.steered_input);
  assert.equal(hub.reports.at(-1)?.branch_sessions?.[0]?.steered_input?.event_id, ids[6]);
  turns.get(extra.threadId)?.resolve({ status: 'completed' });
  await until(() => f.store.cursor(projectId) === 4);
});

test('CB2 routes concurrent branch turns independently and ACK waits for an unopened branch', async t => {
  const hub = concurrentHub();
  const f = await setup(t, { hub });
  hub.sendBranch(1, B);
  hub.sendBranch(2, A);
  await until(() => f.store.event(ids[5])?.state === 'completed');
  assert.equal(f.store.event(ids[4]).state, 'queued');
  assert.equal(f.store.cursor(projectId), 0);
  assert.equal(hub.commands.some(c => c.operation === 'inbox.ack' && c.payload.through_event_cursor > 0), false);
  hub.workspaces.push(hub.openBranch(B));
  await hub.snapshot(f.instance);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  await until(() => f.store.cursor(projectId) === 2);
  assert.deepEqual(f.runtime.prompts.map(p => p.thread), ['thread-1', 'thread-2']);
  await until(() => hub.reports.at(-1)?.branch_sessions?.length === 1);
  const report = hub.reports.at(-1);
  assert.equal(report.capabilities.branch_sessions.state, 'supported');
  assert.deepEqual([report.workspace.branch_id, report.branch_sessions[0].workspace.branch_id], [A, B]);
  const releases = new Map();
  f.runtime.prompt = async (thread, text) => {
    f.runtime.prompts.push({ thread, text }); f.runtime.persisted.add(thread);
    return new Promise(resolve => releases.set(thread, () => resolve({ status: 'completed' })));
  };
  hub.sendBranch(3, A); hub.sendBranch(4, B);
  await until(() => releases.size === 2);
  const base = f.instance.routes.get(projectId), other = f.instance.routes.get(`${projectId}:${B}`);
  assert.equal(base.executing, true); assert.equal(other.executing, true);
  const context = f.instance.approvalContext(other, other.threadId);
  assert.equal(context.branch_id, B);
  assert.equal(f.instance.approvalContext(base, base.threadId).branch_id, undefined);
  assert.equal(f.store.binding(projectId).sessionId, base.threadId);
  assert.equal(f.store.binding(`${projectId}:${B}`).sessionId, other.threadId);
  await assert.rejects(lstat(path.join(f.dir, 'work', '.harness')), { code: 'ENOENT' });
  f.runtime.emit('work', { threadId: other.threadId, type: 'plan', plan: [{ text: 'SYNTHETIC_B_STEP', status: 'in_progress' }] });
  f.instance.syncWork();
  await until(() => hub.workPosts.some(post => post.branch_id === B && post.snapshot.plan?.length));
  assert.equal(hub.workPosts.findLast(post => post.branch_id === B).generation, 1);
  f.runtime.cancel = async thread => { releases.get(thread)(); return 'interrupted'; };
  hub.stopBranch = B;
  await f.instance.syncTurnControls();
  await until(() => !other.executing);
  assert.equal(base.executing, true, 'Stopping B leaves the native turn in A running');
  assert.equal(hub.controlPosts.some(post => !post.branch_id && post.generation === 0), true);
  assert.equal(hub.controlPosts.findLast(post => post.branch_id === B && post.receipt).receipt.state, 'interrupted');
  releases.get('thread-1')();
  await until(() => f.store.cursor(projectId) === 4);
});

test('CB2 suspension parks history, fences late output and resumes only that branch with a new generation', async t => {
  const hub = concurrentHub();
  hub.workspaces.push(hub.openBranch(B));
  const f = await setup(t, { hub });
  hub.sendBranch(1, B);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  const branchKey = `${projectId}:${B}`;
  const oldThread = f.instance.routes.get(branchKey).threadId;
  let finish;
  f.runtime.prompt = async () => new Promise(resolve => { finish = () => resolve({ status: 'completed', finalAnswer: true }); });
  hub.sendBranch(2, B);
  await until(() => typeof finish === 'function');
  hub.workspaces = [hub.workspaces[0]];
  await hub.snapshot(f.instance);
  assert.equal(f.instance.routes.get(branchKey).suspended, true);
  assert.equal(f.store.event(ids[5]).state, 'unknown');
  assert.equal(f.runtime.closed.includes(oldThread), true);
  const calls = hub.commands.length;
  finish();
  await until(() => !f.instance.routes.get(branchKey).executing);
  assert.equal(hub.commands.slice(calls).some(c => c.operation === 'messages.send'), false);
  hub.workspaces.push(hub.openBranch(B, 2, 'resume', 2));
  await hub.snapshot(f.instance);
  await until(() => f.instance.routes.get(branchKey).workspace?.receipt?.generation === 2);
  const route = f.instance.routes.get(branchKey);
  assert.equal(route.threadId, oldThread);
  assert.equal(route.workspace.receipt.native_history, 'resumed');
  assert.equal(f.instance.routes.get(projectId).threadId, 'thread-1');
  assert.equal(f.store.cursor(projectId), 2);
});

test('CB2 card answers without branch restore ownership from their message and closed cards never become native input', async t => {
  const hub = concurrentHub();
  hub.workspaces.push(hub.openBranch(B));
  const get = hub.get.bind(hub);
  hub.get = async (url, query) => url.includes('/interactions/') ? { interaction_id: ids[6], message_id: ids[7], kind: 'text',
    state: 'answered', response: { text: 'SYNTHETIC_ANSWER' } } : url.endsWith(`/messages/${ids[7]}`)
      ? { ...hub.message, branch_id: B } : get(url, query);
  const f = await setup(t, { hub });
  hub.inboxEvents.push({ event_id: ids[4], event_seq: 1, event_type: 'interaction.answered', payload: JSON.stringify({ interaction_id: ids[6] }) });
  await until(() => f.store.event(ids[4])?.state === 'completed');
  assert.equal(f.runtime.prompts[0].thread, 'thread-2');
  hub.inboxEvents.push({ event_id: ids[5], event_seq: 2, event_type: 'interaction.closed', payload: JSON.stringify({ interaction_id: ids[6] }) });
  await until(() => f.store.event(ids[5])?.state === 'skipped');
  assert.equal(f.runtime.prompts.length, 1);
});


test('CB2 a suspended base still reports and executes other branches, including receiver restart', async t => {
  const hub = concurrentHub();
  hub.workspaces.push(hub.openBranch(B));
  const f = await setup(t, { hub });
  hub.sendBranch(1, B);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  hub.workspaces = [hub.workspaces[1]];
  await hub.snapshot(f.instance);
  hub.sendBranch(2, B);
  await until(() => f.store.event(ids[5])?.state === 'completed');
  await until(() => hub.reports.at(-1)?.session === 'none');
  assert.equal(hub.reports.at(-1).branch_sessions[0].session, 'ready');
  const get = hub.get.bind(hub);
  hub.get = async (url, query = {}) => {
    if (url.endsWith('/members')) return { members: [{ membership_id: membershipId, agent_id: agentId,
      participation_connector_id: connectorId, permissions: ['messages.send'], workspace: hub.workspace }] };
    if (url.endsWith('/participation/context') && query.branch_id === A) throw Object.assign(new Error('synthetic'), { status: 409, code: 'PARTICIPATION_STALE' });
    return get(url, query);
  };
  await f.restart(new BranchNative(new Set(['thread-2'])));
  await until(() => hub.reports.at(-1)?.branch_sessions?.[0]?.session === 'ready');
  assert.equal(f.instance.routes.get(projectId).suspended, true);
  assert.equal(f.instance.routes.get(`${projectId}:${B}`).threadId, 'thread-2');
  assert.equal(hub.reports.at(-1).workspace, undefined, 'a closed base without an applied receipt never fabricates a ready workspace');
  assert.equal(hub.reports.at(-1).receiver_instance_id, f.instance.instanceId);
  assert.equal(f.instance.routes.get(projectId).workspace?.receipt, undefined);
});

test('CB2 an all-closed startup and restart reports the new instance capabilities without opening a native session', async t => {
  const hub = concurrentHub();
  Object.assign(hub.entries, { session_permission_modes: true, live_permission_modes: true });
  hub.workspace = hub.openBranch(A, 2, 'resume', 7);
  hub.workspaces = [];
  const original = JSON.stringify(hub.workspace);
  const get = hub.get.bind(hub);
  hub.get = async (url, query = {}) => {
    if (url.endsWith('/participation/context') && query.branch_id === A)
      throw Object.assign(new Error('synthetic'), { status: 409, code: 'PARTICIPATION_STALE' });
    return get(url, query);
  };
  const idleNative = () => {
    const native = new BranchNative();
    native.getPermissionMode = () => null;
    native.setPermissionMode = async () => { throw new Error('A closed session cannot receive a permission change'); };
    return native;
  };
  const f = await setup(t, { hub, runtime: idleNative() });
  const assertIdleReport = () => {
    const report = hub.reports.at(-1);
    assert.ok(report, 'a new receiver must replace its predecessor report even with zero open sessions');
    assert.equal(report.receiver_instance_id, f.instance.instanceId);
    assert.equal(report.session, 'none');
    assert.equal(report.active_turn, null);
    assert.deepEqual(report.branch_sessions, []);
    assert.equal(report.workspace, undefined);
    assert.deepEqual(report.capabilities.live_permission_modes, { state: 'supported' });
    assert.equal(f.instance.routes.get(projectId).suspended, true);
    assert.equal(f.instance.routes.get(projectId).threadId, null);
    assert.deepEqual(f.runtime.opened, []);
    assert.deepEqual(f.runtime.closed, []);
    assert.deepEqual(f.runtime.prompts, []);
    assert.equal(JSON.stringify(hub.workspace), original, 'closed generation and history cutoff stay unchanged');
  };
  assertIdleReport();
  const firstInstance = f.instance.instanceId;
  await f.restart(idleNative());
  assert.notEqual(f.instance.instanceId, firstInstance);
  assertIdleReport();
  hub.reports.length = 0;
  f.instance.routes.get(projectId).signature = null;
  await hub.snapshot(f.instance);
  assertIdleReport();
});

test('CB2 an open base still cannot report a missing generation receipt', async t => {
  const hub = concurrentHub();
  hub.workspace = hub.openBranch(A, 1, 'fresh');
  hub.workspaces = [hub.workspace];
  const f = await setup(t, { hub });
  const base = f.instance.routes.get(projectId);
  const previous = base.workspace;
  base.busy = true;
  base.workspace = null;
  const reports = hub.reports.length;
  try {
    assert.equal(await f.instance.report(base, { force: true }), false);
    assert.equal(hub.reports.length, reports);
    assert.equal(base.suspended, undefined);
    assert.equal(f.runtime.opened.length, 1);
  } finally {
    base.workspace = previous;
    base.busy = false;
  }
});

test('CB2 an open branch keeps its thought preference when the base is closed and refreshes changes', async t => {
  const hub = concurrentHub();
  Object.assign(hub.entries, { receiver_thoughts: true, receiver_work: true });
  hub.workspaces = [hub.openBranch(B)];
  let showThoughts = true;
  const get = hub.get.bind(hub);
  hub.get = async (url, query = {}) => {
    if (url.endsWith('/members')) return { members: [{ membership_id: membershipId, agent_id: agentId,
      participation_connector_id: connectorId, permissions: ['messages.send'], workspace: hub.workspace }] };
    if (url.endsWith('/participation/context')) {
      if (query.branch_id === A) throw Object.assign(new Error('synthetic'), { status: 409, code: 'PARTICIPATION_STALE' });
      return { ...await get(url, query), show_thoughts: showThoughts };
    }
    return get(url, query);
  };
  const runtime = new BranchNative();
  runtime.configureLiveActivity = options => { runtime.live = options; };
  const f = await setup(t, { hub, runtime });
  const key = `${projectId}:${B}`;
  await until(() => f.instance.routes.get(key)?.workspace?.receipt?.state === 'ready');
  const route = f.instance.routes.get(key);
  assert.equal(f.instance.routes.get(projectId).suspended, true);
  assert.equal(runtime.live.showThoughts(route.threadId), true);
  runtime.emit('work', { threadId: route.threadId, type: 'plan', plan: [{ text: 'Synthetic step', status: 'in_progress' }] });
  runtime.emit('work', { threadId: route.threadId, type: 'item', phase: 'completed',
    item: { id: 'thought-branch', kind: 'thought', status: 'completed', text: 'SYNTHETIC_BRANCH_SUMMARY' } });
  assert.equal(route.work.snapshot().steps[0].items[0].text, 'SYNTHETIC_BRANCH_SUMMARY');
  f.instance.workSync.changed(route, { urgent: true });
  await until(() => hub.workPosts.some(body => body.branch_id === B &&
    body.snapshot.steps.some(step => step.items.some(item => item.text === 'SYNTHETIC_BRANCH_SUMMARY'))));
  await f.instance.discover();
  assert.equal(route.work.showThoughts, true, 're-discovery cannot propagate the closed base fallback');
  showThoughts = false;
  await hub.snapshot(f.instance);
  assert.equal(runtime.live.showThoughts(route.threadId), false);
  assert.equal(route.work.showThoughts, false);
  assert.equal(route.work.snapshot().steps[0].items[0].text, undefined);
  assert.ok(!JSON.stringify(route.work.persisted()).includes('SYNTHETIC_BRANCH_SUMMARY'));
  showThoughts = true;
  await hub.snapshot(f.instance);
  assert.equal(runtime.live.showThoughts(route.threadId), true);
  assert.equal(route.work.snapshot().steps[0].items[0].text, undefined, 're-enabling cannot restore discarded text');

  const entered = Promise.withResolvers(), release = Promise.withResolvers();
  t.after(() => release.resolve());
  const currentGet = hub.get.bind(hub);
  hub.get = async (url, query = {}) => {
    const response = await currentGet(url, query);
    if (url.endsWith('/participation/context') && query.branch_id === B) {
      entered.resolve();
      await release.promise;
    }
    return response;
  };
  const refreshing = hub.snapshot(f.instance);
  await entered.promise;
  const base = f.instance.routes.get(projectId);
  // A concurrent discovery has received newer context for the same identity.
  base.binding = { ...base.binding, showThoughts: false, contextVersion: '2' };
  route.binding = { ...route.binding, showThoughts: false, contextVersion: '2' };
  f.instance.configureLiveWork();
  release.resolve();
  await refreshing;
  assert.equal(runtime.live.showThoughts(route.threadId), false, 'a stale context cannot reopen summary collection');
  assert.equal(route.binding.contextVersion, '2');
});

test('CB2 a suspended base does not keep a closed branch\'s items: an extra branch route retires them', async t => {
  // As found live 2026-11-08: the base session closed (suspended), only an extra branch is open.
  const hub = concurrentHub();
  const C = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc';
  hub.workspaces.push(hub.openBranch(B));
  const f = await setup(t, { hub });
  hub.workspace = { ...hub.workspace, applied: f.instance.routes.get(projectId).workspace.receipt };
  hub.workspaces = [hub.workspaces[1]];
  const get = hub.get.bind(hub);
  hub.get = async (url, query = {}) => {
    if (url.endsWith('/participation/context') && [A, C].includes(query.branch_id)) throw Object.assign(new Error('synthetic'), { status: 409, code: 'PARTICIPATION_STALE' });
    return get(url, query);
  };
  await hub.snapshot(f.instance);
  await until(() => f.instance.routes.get(projectId).suspended === true);
  hub.sendBranch(1, C);
  hub.sendBranch(2, B);
  await until(() => f.store.event(ids[5])?.state === 'completed');
  await until(() => f.store.event(ids[4])?.state === 'skipped');
  assert.equal(f.store.event(ids[4]).reason, 'branch_closed');
  await until(() => f.store.cursor(projectId) === 2);
  await until(() => hub.commands.some(c => c.operation === 'inbox.ack' && c.payload.through_event_cursor === 2));
});

test('CB2 replaced membership invalidates every old branch native session and private binding', async t => {
  const hub = concurrentHub();
  hub.workspaces.push(hub.openBranch(B));
  const f = await setup(t, { hub });
  const oldBase = f.instance.routes.get(projectId), oldOther = f.instance.routes.get(`${projectId}:${B}`);
  const previousThreads = [oldBase.threadId, oldOther.threadId];
  const get = hub.get.bind(hub);
  const nextMembership = ids[14];
  hub.get = async (url, query = {}) => {
    if (url.endsWith('/members')) return { members: [{ membership_id: nextMembership }] };
    if (url.endsWith('/participation/context')) return { ...await get(url, query), membership_id: nextMembership };
    if (url === '/api/v1/receiver-workspaces') return { ...await get(url, query), workspaces: hub.workspaces.map(workspace => ({
      project_id: projectId, membership_id: nextMembership, workspace })) };
    return get(url, query);
  };
  await f.instance.discover();
  await until(() => f.instance.routes.get(`${projectId}:${B}`)?.threadId);
  const other = f.instance.routes.get(`${projectId}:${B}`);
  assert.notEqual(other, oldOther);
  assert.equal(oldOther.closed, true);
  assert.equal(other.binding.membershipId, nextMembership);
  assert.equal(previousThreads.every(thread => f.runtime.closed.includes(thread)), true);
  assert.equal(previousThreads.includes(other.threadId), false);
  await until(() => f.store.binding(`${projectId}:${B}`)?.membershipId === nextMembership);
  assert.equal(f.store.binding(`${projectId}:${B}`).membershipId, nextMembership);
});


test('CB2 late action-output reads cannot revive a parked generation after its branch resumes', async t => {
  const hub = concurrentHub();
  hub.workspaces.push(hub.openBranch(B));
  const f = await setup(t, { hub });
  let finishRead;
  const get = hub.get.bind(hub);
  hub.get = (url, query) => url.includes('/actions/')
    ? new Promise(resolve => { finishRead = () => resolve({ items: [] }); })
    : get(url, query);
  f.runtime.prompt = async (thread, text) => {
    f.runtime.prompts.push({ thread, text }); f.runtime.persisted.add(thread);
    return { status: 'completed', finalAnswer: true };
  };
  hub.sendBranch(1, B);
  await until(() => typeof finishRead === 'function');
  const key = `${projectId}:${B}`, old = f.instance.routes.get(key);
  hub.workspaces = [hub.workspaces[0]];
  await hub.snapshot(f.instance);
  hub.workspaces.push(hub.openBranch(B, 2, 'resume', 1));
  await hub.snapshot(f.instance);
  await until(() => f.instance.routes.get(key).workspace?.receipt?.generation === 2);
  const replacement = f.instance.routes.get(key);
  assert.notEqual(replacement, old);
  assert.equal(f.instance.current(old), false);
  finishRead();
  await until(() => old.executing === false);
  assert.equal(f.store.event(ids[4]).state, 'unknown');
  assert.equal(replacement.outcome, null);
  assert.equal(f.runtime.prompts.length, 1, 'No publication reminder may enter the replacement generation');
});


test('CB2 discovery keeps the old generation fenced and safely reassigns the base branch', async t => {
  const hub = concurrentHub();
  hub.workspaces.push(hub.openBranch(B));
  const f = await setup(t, { hub });
  hub.sendBranch(1, A); hub.sendBranch(2, B);
  await until(() => f.store.cursor(projectId) === 2);
  const oldA = f.instance.routes.get(projectId), oldB = f.instance.routes.get(`${projectId}:${B}`);
  const threadA = oldA.threadId, threadB = oldB.threadId;
  hub.workspace = hub.openBranch(B, 2, 'fresh', 2);
  hub.workspaces = [hub.workspace, hub.openBranch(A, 3, 'resume', 2)];
  await f.instance.discover();
  await until(() => f.instance.routes.get(projectId).workspace?.receipt?.generation === 2
    && f.instance.routes.get(`${projectId}:${A}`)?.workspace?.receipt?.generation === 3);
  const base = f.instance.routes.get(projectId), branch = f.instance.routes.get(`${projectId}:${A}`);
  assert.notEqual(base, oldA);
  assert.equal(f.instance.current(oldA), false);
  assert.equal(f.instance.current(oldB), false);
  assert.equal(f.runtime.closed.includes(threadB), true);
  assert.equal(base.binding.workspace.branch_id, B);
  assert.equal(branch.threadId, threadA, 'Former base history remains available when it becomes an extra branch');
  assert.equal(branch.workspace.receipt.native_history, 'resumed');
  await until(() => hub.reports.at(-1)?.workspace?.branch_id === B);
  assert.deepEqual(hub.reports.at(-1).branch_sessions.map(item => item.branch_id), [A]);
});

test('a saved override on a never-prompted base branch is confirmed before its first prompt', async t => {
  const hub = concurrentHub({ modelControl: true });
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: A,
    revision: 1, model_id: 'synthetic-astra', reasoning_effort: 'high' }];
  const f = await setup(t, { hub, models: [
    { model_id: 'synthetic-sol', reasoning_efforts: ['low', 'high'] },
    { model_id: 'synthetic-astra', reasoning_efforts: ['high'] },
  ] });
  const atPrompt = [];
  const prompt = f.runtime.prompt.bind(f.runtime);
  f.runtime.prompt = async (thread, text, options) => {
    atPrompt.push(f.runtime.metadata.get(thread));
    return prompt(thread, text, options);
  };
  hub.sendBranch(1, A);
  await hub.snapshot(f.instance);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  assert.equal(atPrompt[0]?.model, 'synthetic-astra');
  assert.equal(atPrompt[0]?.reasoningEffort, 'high');
});

test('a forgotten model state cannot let the first prompt reuse the reopened default', async t => {
  const hub = concurrentHub({ modelControl: true });
  const f = await setup(t, { hub, models: [
    { model_id: 'synthetic-sol', reasoning_efforts: ['low', 'high'] },
    { model_id: 'synthetic-astra', reasoning_efforts: ['high'] },
  ] });
  await until(() => f.receipt()?.state === 'ready');
  const route = f.instance.routes.get(projectId);
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: A,
    revision: 1, model_id: 'synthetic-astra', reasoning_effort: 'high' }];
  await f.instance.syncModelSettings();
  await until(() => f.instance.modelSessionConfigured(route));
  // A workspace reopen/resume can keep the thread id while clearing the applied state and
  // dropping back to the native default; the stale settingsThreadId must not count as configured.
  f.instance.forgetModelSession(route);
  f.runtime.metadata.set(route.threadId, { model: 'synthetic-sol', reasoningEffort: null });
  const atPrompt = [];
  const prompt = f.runtime.prompt.bind(f.runtime);
  f.runtime.prompt = async (thread, text, options) => {
    atPrompt.push(f.runtime.metadata.get(thread));
    return prompt(thread, text, options);
  };
  hub.sendBranch(1, A);
  await hub.snapshot(f.instance);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  assert.equal(atPrompt[0]?.model, 'synthetic-astra');
});

test('a ready but never-prompted session applies a new override before its queued first input', async t => {
  const hub = concurrentHub({ modelControl: true });
  hub.desired = { revision: 1, model_id: 'synthetic-sol', reasoning_effort: 'low' };
  const f = await setup(t, { hub, models: [
    { model_id: 'synthetic-sol', reasoning_efforts: ['low', 'high'] },
    { model_id: 'synthetic-astra', reasoning_efforts: ['high'] },
  ] });
  const route = f.instance.routes.get(projectId);
  await until(() => f.instance.modelSessionConfigured(route));
  const atPrompt = [];
  const prompt = f.runtime.prompt.bind(f.runtime);
  f.runtime.prompt = async (thread, text, options) => {
    atPrompt.push(f.runtime.metadata.get(thread));
    return prompt(thread, text, options);
  };
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: A,
    revision: 1, model_id: 'synthetic-astra', reasoning_effort: 'high' }];
  hub.sendBranch(1, A);
  await hub.snapshot(f.instance);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  assert.equal(atPrompt[0]?.model, 'synthetic-astra');
  assert.equal(atPrompt[0]?.reasoningEffort, 'high');
});

test('a ready resumed session applies a new override before its first input after reattach', async t => {
  const hub = concurrentHub({ modelControl: true });
  hub.desired = { revision: 1, model_id: 'synthetic-sol', reasoning_effort: 'low' };
  const f = await setup(t, { hub, models: [
    { model_id: 'synthetic-sol', reasoning_efforts: ['low', 'high'] },
    { model_id: 'synthetic-astra', reasoning_efforts: ['high'] },
  ] });
  hub.sendBranch(1, A);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  const oldThread = f.instance.routes.get(projectId).threadId;
  await f.restart(new BranchNative(f.runtime.persisted));
  await until(() => f.instance.routes.get(projectId)?.threadId === oldThread
    && f.instance.modelSessionConfigured(f.instance.routes.get(projectId)));
  const atPrompt = [];
  const prompt = f.runtime.prompt.bind(f.runtime);
  f.runtime.prompt = async (thread, text, options) => {
    atPrompt.push(f.runtime.metadata.get(thread));
    return prompt(thread, text, options);
  };
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: A,
    revision: 1, model_id: 'synthetic-astra', reasoning_effort: 'high' }];
  hub.sendBranch(2, A);
  await hub.snapshot(f.instance);
  await until(() => f.store.event(ids[5])?.state === 'completed');
  assert.equal(atPrompt[0]?.model, 'synthetic-astra');
  assert.equal(atPrompt[0]?.reasoningEffort, 'high');
});

test('a connector whose new session already has history still applies the first input target', async t => {
  // DSH reports hasThreadHistory=true as soon as its ACP session exists; that must not be
  // mistaken for "input was already submitted" before the first prompt.
  const hub = concurrentHub({ modelControl: true });
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: A,
    revision: 1, model_id: 'synthetic-astra', reasoning_effort: 'high' }];
  const f = await setup(t, { hub, models: [
    { model_id: 'synthetic-sol', reasoning_efforts: ['low', 'high'] },
    { model_id: 'synthetic-astra', reasoning_efforts: ['high'] },
  ] });
  f.runtime.hasThreadHistory = () => true;
  const atPrompt = [];
  const prompt = f.runtime.prompt.bind(f.runtime);
  f.runtime.prompt = async (thread, text, options) => {
    atPrompt.push(f.runtime.metadata.get(thread));
    return prompt(thread, text, options);
  };
  hub.sendBranch(1, A);
  await hub.snapshot(f.instance);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  assert.equal(atPrompt[0]?.model, 'synthetic-astra');
});

test('a control reset without an applied state cannot keep the reopened default', async t => {
  const hub = concurrentHub({ modelControl: true });
  const f = await setup(t, { hub, models: [
    { model_id: 'synthetic-sol', reasoning_efforts: ['low', 'high'] },
    { model_id: 'synthetic-astra', reasoning_efforts: ['high'] },
  ] });
  await until(() => f.receipt()?.state === 'ready');
  const route = f.instance.routes.get(projectId);
  hub.overrides = [{ project_id: projectId, membership_id: membershipId, branch_id: A,
    revision: 1, model_id: 'synthetic-astra', reasoning_effort: 'high' }];
  await f.instance.syncModelSettings();
  await until(() => f.instance.modelSessionConfigured(route));
  // configure()/#refreshCatalog clear states and bump epoch without clearing route.settingsThreadId.
  f.instance.modelSettings.epoch += 1;
  f.instance.modelSettings.states.clear();
  f.runtime.metadata.set(route.threadId, { model: 'synthetic-sol', reasoningEffort: null });
  const atPrompt = [];
  const prompt = f.runtime.prompt.bind(f.runtime);
  f.runtime.prompt = async (thread, text, options) => {
    atPrompt.push(f.runtime.metadata.get(thread));
    return prompt(thread, text, options);
  };
  hub.sendBranch(1, A);
  await hub.snapshot(f.instance);
  await until(() => f.store.event(ids[4])?.state === 'completed');
  assert.equal(atPrompt[0]?.model, 'synthetic-astra');
});
