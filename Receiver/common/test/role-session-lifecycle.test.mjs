import { test } from 'node:test';
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { EventEmitter } from 'node:events';
import { mkdtemp, mkdir, rm } from 'node:fs/promises';
import { createConnector } from '../connector.mjs';
import { Store } from '../store.mjs';
import { CODEX_HARNESS } from '../../codex-app-server/src/connector.mjs';

const projectId = '11111111-1111-4111-8111-111111111111';
const membershipId = '22222222-2222-4222-8222-222222222222';
const agentId = '33333333-3333-4333-8333-333333333333';
const connectorId = '44444444-4444-4444-8444-444444444444';
const branchA = '55555555-5555-4555-8555-555555555555';
const branchB = '66666666-6666-4666-8666-666666666666';
const branchC = '77777777-7777-4777-8777-777777777777';
const branchD = '88888888-8888-4888-8888-888888888888';
const branchE = '99999999-9999-4999-8999-999999999990';
const branchF = '99999999-9999-4999-8999-999999999991';
const branchG = '99999999-9999-4999-8999-999999999992';
const branchH = '99999999-9999-4999-8999-999999999993';
const branchI = '99999999-9999-4999-8999-999999999994';
const branchJ = '99999999-9999-4999-8999-999999999995';
const branchK = '99999999-9999-4999-8999-999999999996';

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(check, label, ms = 4000) {
  const deadline = Date.now() + ms;
  while (Date.now() < deadline) {
    if (check()) return;
    await sleep(10);
  }
  assert.fail(`timed out waiting for ${typeof label === 'function' ? label() : label}`);
}

class FakeRuntime extends EventEmitter {
  constructor() {
    super();
    this.inputSubmissionNotifications = true;
    this.nextId = 1;
    this.opens = [];
    this.prompts = [];
    this.knownThreads = new Set();
    this.permissionModes = new Map();
    this.promptHandlers = new Map();
  }
  queuePromptBehavior(threadId, handler) {
    const queue = this.promptHandlers.get(threadId) ?? [];
    queue.push(handler);
    this.promptHandlers.set(threadId, queue);
  }
  async start() { return { name: 'Codex', version: 'synthetic' }; }
  async stop() {}
  async open({ savedThreadId = null, permissionMode = 'workspace_write' } = {}) {
    const resumed = Boolean(savedThreadId && this.knownThreads.has(savedThreadId));
    const threadId = resumed ? savedThreadId : `thread-${this.nextId++}`;
    this.knownThreads.add(threadId);
    this.permissionModes.set(threadId, permissionMode);
    this.opens.push({ savedThreadId, threadId, resumed });
    return threadId;
  }
  getPermissionMode(threadId) {
    return this.permissionModes.get(threadId) ?? 'workspace_write';
  }
  async setPermissionMode(threadId, mode) {
    this.permissionModes.set(threadId, mode);
    return mode;
  }
  wasResumed(threadId) {
    const last = [...this.opens].reverse().find(o => o.threadId === threadId);
    return last?.resumed === true;
  }
  async close() {}
  async prompt(threadId, text, { onInputSubmitted, beforeInput } = {}) {
    const queue = this.promptHandlers.get(threadId);
    const custom = queue?.length ? queue.shift() : null;
    if (custom) return custom({ threadId, text, onInputSubmitted, beforeInput, runtime: this });
    if (beforeInput) await beforeInput();
    if (onInputSubmitted) onInputSubmitted();
    this.prompts.push({ threadId, text });
    return { status: 'completed', finalAnswer: false };
  }
}

function createFakeHub(workspaceDir, baseBranch = branchA) {
  const roles = new Map();
  let agent = { role: '', roleDisplayName: null, rolePrompt: '', roleVersion: 0, preferences: '', version: 1 };
  const branches = new Map();
  const events = [];
  const messages = new Map();
  let nextSeq = 1;
  let nextEventNum = 1;

  const project = {
    project_id: projectId, name: 'Code Party', conversation_kind: 'group',
    active_branch_id: baseBranch, branch_revision: 1,
  };

  function openBranch(branchId, generation, mode = 'fresh') {
    const reqSuffix = String(generation).padStart(12, '0');
    branches.set(branchId, {
      branch_id: branchId,
      generation, request_id: `${branchId.slice(0, 24)}${reqSuffix}`,
      requested_path: workspaceDir, history_after_event_seq: nextSeq - 1,
      state: 'pending', session_mode: mode,
    });
  }

  function enqueueMessage(branchId, body) {
    const num = String(nextEventNum++).padStart(12, '0');
    const eventId = `aaaaaaaa-aaaa-4aaa-8aaa-${num}`;
    const messageId = `bbbbbbbb-bbbb-4bbb-8bbb-${num}`;
    messages.set(messageId, {
      message_id: messageId, thread_id: messageId, author_name: 'Exia',
      author_agent_id: null, body, created_at: new Date().toISOString(), branch_id: branchId,
    });
    events.push({
      event_id: eventId, event_seq: nextSeq++, event_type: 'message.created',
      entity_id: messageId, branch_id: branchId,
      payload: JSON.stringify({ message_id: messageId, branch_id: branchId }),
      acknowledged_at: null,
    });
    return { eventId, messageId };
  }

  function createRole(key, displayName, prompt) {
    roles.set(key, { key, displayName, prompt, version: 1 });
  }
  function assignRole(key) {
    if (!key) {
      agent = { ...agent, role: '', roleDisplayName: null, rolePrompt: '', roleVersion: 0, version: agent.version + 1 };
      return;
    }
    const role = roles.get(key);
    assert.ok(role, `unknown role ${key}`);
    agent = {
      ...agent, role: role.key, roleDisplayName: role.displayName,
      rolePrompt: role.prompt, roleVersion: role.version, version: agent.version + 1,
    };
  }
  function editRole(key, { displayName, prompt }) {
    const role = roles.get(key);
    assert.ok(role);
    roles.set(key, {
      ...role,
      displayName: displayName ?? role.displayName,
      prompt: prompt ?? role.prompt,
      version: role.version + 1,
    });
  }
  function deleteRole(key) {
    assert.ok(roles.delete(key));
  }
  function setPreferences(preferences) {
    agent = { ...agent, preferences: preferences ?? '', version: agent.version + 1 };
  }

  const hub = {
    async loadContractVersion() {},
    async meta() {
      return {
        hub_instance_id: '99999999-9999-4999-8999-999999999999',
        entries: {
          receiver_reports: true, action_outputs: true, message_lookup: true,
          receiver_workspaces: true, receiver_workspace_intents: true,
          conversation_branches: true, branch_sessions: true,
        },
      };
    },
    async get(url, query = {}) {
      if (url === '/api/v1/projects') return { projects: [project] };
      if (url === `/api/v1/projects/${projectId}/members`) {
        return {
          members: [{
            agent_id: agentId, membership_id: membershipId, participation_connector_id: connectorId,
            permissions: ['messages.send', 'runs.execute'], workspace: structuredClone(branches.get(baseBranch)),
          }],
        };
      }
      if (url === '/api/v1/receiver-workspaces') {
        return {
          connector_id: connectorId,
          receiver_instance_id: query.receiver_instance_id,
          workspaces: [...branches.entries()].map(([branch_id, workspace]) => ({
            project_id: projectId, membership_id: membershipId, branch_id, workspace: structuredClone(workspace),
          })),
        };
      }
      if (url.endsWith('/participation/context')) {
        const branchId = query.branch_id ?? baseBranch;
        const workspace = branches.get(branchId);
        if (!workspace) throw Object.assign(new Error('closed'), { status: 409, code: 'PARTICIPATION_STALE' });
        return {
          project, membership_id: membershipId, agent_id: agentId, connector_id: connectorId,
          context_version: `v-${agent.version}-${workspace.generation}`,
          permissions: ['messages.send', 'runs.execute'],
          workspace: structuredClone(workspace),
          role: agent.role ? {
            key: agent.role, display_name: agent.roleDisplayName,
            prompt: agent.rolePrompt, version: agent.roleVersion,
          } : null,
          agent_preferences: agent.preferences,
          agent_version: agent.version,
          show_thoughts: true,
        };
      }
      if (url.endsWith('/snapshot')) return { event_cursor: nextSeq - 1 };
      if (url.endsWith('/inbox')) return { items: events.filter(e => e.event_seq > (query.after ?? 0)) };
      if (url.includes('/messages/')) return structuredClone(messages.get(url.split('/').pop()));
      if (url.includes('/actions/')) return { items: [{ message_id: 'reply-1' }] };
      throw new Error(`unexpected GET ${url}`);
    },
    async command(pid, op, payload) {
      if (op === 'receivers.report') {
        for (const report of [payload, ...(payload.branch_sessions ?? [])]) {
          const bId = report.branch_id ?? report.workspace?.branch_id;
          const existing = branches.get(bId);
          if (existing && report.workspace?.state === 'ready') {
            existing.state = 'ready';
            existing.applied = report.workspace;
          }
        }
        return { data: {} };
      }
      if (op === 'inbox.ack') {
        for (const e of events) if (e.event_seq <= payload.through_seq) e.acknowledged_at = new Date().toISOString();
        return { data: {} };
      }
      return { data: {} };
    },
    async post() { return { ok: true }; },
  };

  return { hub, openBranch, enqueueMessage, createRole, assignRole, editRole, deleteRole, setPreferences };
}

test('copied role prompt is injected on new sessions after first assignment, role edit, and role delete, while existing sessions stay untouched', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-role-copy-lifecycle-'));
  const workspaceDir = path.join(dir, 'workspace');
  const stateDir = path.join(dir, 'state');
  await mkdir(workspaceDir);

  const world = createFakeHub(workspaceDir);
  // 1. Existing session (branch A) starts BEFORE any role is assigned.
  world.openBranch(branchA, 1, 'fresh');
  const runtime = new FakeRuntime();
  const store = await Store.open(stateDir);
  const config = {
    harness: CODEX_HARNESS,
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic-token' },
    stateDir,
    poll: { inboxMs: 15, discoveryMs: 50, backoffMs: [1] },
    codex: { workspace: workspaceDir, executable: process.execPath, home: path.join(dir, 'home') },
  };
  const logs = [];
  const log = {
    info(event, fields) { logs.push(['info', event, fields]); },
    warn(event, fields) { logs.push(['warn', event, fields]); },
    error(event, fields) { logs.push(['error', event, fields]); },
  };
  let restarted = null;
  const connector = await createConnector({ config, hub: world.hub, store, runtime, log });
  t.after(async () => {
    await restarted?.stop().catch(() => {});
    await connector.stop().catch(() => {});
    await rm(dir, { recursive: true, force: true });
  });

  await until(() => connector.routes.get(projectId)?.threadId, () => `branch A thread opened: ${JSON.stringify(logs.slice(-10))}`);
  const threadA = connector.routes.get(projectId).threadId;

  // Existing session turn 1 (before role assignment): no role prompt and no role clear notice.
  const m1 = world.enqueueMessage(branchA, 'turn 1 before role assignment');
  await until(() => store.event(m1.eventId)?.state === 'completed', () => `branch A turn 1: ${JSON.stringify(logs.slice(-15))}`);
  assert.equal(runtime.prompts.length, 1);
  assert.doesNotMatch(runtime.prompts[0].text, /角色提示词|旧角色/);

  // 2. Create role and assign it to the friend (copies prompt P1 onto the friend).
  const P1 = 'SYNTHETIC_ROLE_PROMPT_V1_COPY';
  const P2 = 'SYNTHETIC_ROLE_PROMPT_V2_EDITED';
  world.createRole('custom-11111111', '测试审查', P1);
  world.assignRole('custom-11111111');
  await sleep(90); // let discovery refresh persona in memory

  // Existing session (branch A) turn 2 after role assignment: MUST NOT back-inject P1!
  const m2 = world.enqueueMessage(branchA, 'turn 2 in existing session after role assignment');
  await until(() => store.event(m2.eventId)?.state === 'completed', 'branch A turn 2');
  assert.equal(runtime.prompts.length, 2);
  assert.equal(runtime.prompts[1].threadId, threadA);
  assert.ok(!runtime.prompts[1].text.includes(P1), 'existing session must not back-inject newly assigned role prompt');
  assert.doesNotMatch(runtime.prompts[1].text, /角色提示词|已更新|已清除/);

  // 3. First new session after role assignment (branch B): MUST inject P1 once!
  world.openBranch(branchB, 1, 'fresh');
  await until(() => connector.routes.get(`${projectId}:${branchB}`)?.threadId, 'branch B thread opened');
  const threadB = connector.routes.get(`${projectId}:${branchB}`).threadId;
  assert.notEqual(threadB, threadA);

  const m3 = world.enqueueMessage(branchB, 'first turn in new session after first assignment');
  await until(() => store.event(m3.eventId)?.state === 'completed', 'branch B turn 1');
  assert.equal(runtime.prompts.length, 3);
  assert.equal(runtime.prompts[2].threadId, threadB);
  assert.ok(runtime.prompts[2].text.includes(P1), 'new session after first assignment must inject copied role prompt P1');
  assert.doesNotMatch(runtime.prompts[2].text, /已更新|旧角色/);

  // Turn 2 in branch B: MUST NOT re-inject P1 or reference role.
  const m4 = world.enqueueMessage(branchB, 'second turn in branch B');
  await until(() => store.event(m4.eventId)?.state === 'completed', 'branch B turn 2');
  assert.equal(runtime.prompts.length, 4);
  assert.ok(!runtime.prompts[3].text.includes(P1), 'subsequent turn in same session must not re-inject role prompt');

  // 4. Edit role template (P1 -> P2): friend keeps copied P1. New session (branch C) MUST inject P1, NOT P2!
  world.editRole('custom-11111111', { displayName: '新版审查', prompt: P2 });
  world.openBranch(branchC, 1, 'fresh');
  await until(() => connector.routes.get(`${projectId}:${branchC}`)?.threadId, 'branch C thread opened');
  const m5 = world.enqueueMessage(branchC, 'first turn in new session after role edit');
  await until(() => store.event(m5.eventId)?.state === 'completed', 'branch C turn 1');
  assert.equal(runtime.prompts.length, 5);
  assert.ok(runtime.prompts[4].text.includes(P1), 'new session after editing role must still inject the friend copied prompt P1');
  assert.ok(!runtime.prompts[4].text.includes(P2), 'editing the role template must not affect already-assigned friend copies');

  // 5. Delete role template completely: friend keeps copied P1. New session (branch D) MUST inject P1!
  world.deleteRole('custom-11111111');
  world.openBranch(branchD, 1, 'fresh');
  await until(() => connector.routes.get(`${projectId}:${branchD}`)?.threadId, 'branch D thread opened');
  const m6 = world.enqueueMessage(branchD, 'first turn in new session after role delete');
  await until(() => store.event(m6.eventId)?.state === 'completed', 'branch D turn 1');
  assert.equal(runtime.prompts.length, 6);
  assert.ok(runtime.prompts[5].text.includes(P1), 'new session after deleting role must still inject the friend copied prompt P1');

  // 6. Restart Receiver and resume existing session branch A (which started BEFORE role assignment):
  //    Resuming branch A MUST NOT back-inject P1 even though personaSeen was reset on restart!
  await connector.stop();
  const restartedStore = await Store.open(stateDir);
  const beforeRestart = structuredClone(restartedStore.binding(projectId));
  restarted = await createConnector({
    config, hub: world.hub, store: restartedStore, runtime, log: { info() {}, warn() {}, error() {} },
  });
  await until(() => restarted.routes.get(projectId)?.threadId === threadA,
    () => `branch A resumed after restart (expected ${threadA}, actual ${restarted.routes.get(projectId)?.threadId}, beforeRestart=${JSON.stringify(beforeRestart)})`);

  const m7 = world.enqueueMessage(branchA, 'turn 3 in resumed existing session branch A');
  await until(() => restartedStore.event(m7.eventId)?.state === 'completed', 'branch A turn 3 after restart');
  assert.equal(runtime.prompts.length, 7);
  assert.equal(runtime.prompts[6].threadId, threadA);
  assert.ok(!runtime.prompts[6].text.includes(P1), 'resumed existing session must not back-inject role prompt after restart');

  // 7. Clear the friend's role: resumed existing session branch B continues untouched,
  //    while a brand-new session (branch E) has no role prompt injected.
  world.assignRole('');
  await sleep(90);
  const m8 = world.enqueueMessage(branchB, 'turn 3 in resumed branch B after clearing role');
  await until(() => restartedStore.event(m8.eventId)?.state === 'completed', 'branch B turn 3 after clearing role');
  assert.equal(runtime.prompts.length, 8);
  assert.equal(runtime.prompts[7].threadId, threadB);
  assert.ok(!runtime.prompts[7].text.includes(P1), 'resumed branch B must not inject role prompt');
  assert.doesNotMatch(runtime.prompts[7].text, /角色提示词|角色.*已更新|旧角色/);

  // Turn 4 in branch B: neither role nor supplement noise is repeated.
  const m8b = world.enqueueMessage(branchB, 'turn 4 in resumed branch B');
  await until(() => restartedStore.event(m8b.eventId)?.state === 'completed', 'branch B turn 4');
  assert.equal(runtime.prompts.length, 9);
  assert.doesNotMatch(runtime.prompts[8].text, /角色提示词|已更新|已清除/);

  world.openBranch(branchE, 1, 'fresh');
  await until(() => restarted.routes.get(`${projectId}:${branchE}`)?.threadId, 'branch E thread opened');
  const m9 = world.enqueueMessage(branchE, 'first turn in new session after clearing role');
  await until(() => restartedStore.event(m9.eventId)?.state === 'completed', 'branch E turn 1');
  assert.equal(runtime.prompts.length, 10);
  assert.ok(!runtime.prompts[9].text.includes(P1), 'new session after clearing role must not inject old role prompt');
  assert.doesNotMatch(runtime.prompts[9].text, /角色提示词|旧角色/);
  await restarted.stop();
});

test('submitted-then-interrupted first turn does not duplicate role prompt while keeping supplement receipt, unsubmitted first input retries with role, and in-flight supplement compaction still clears', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-role-submit-compact-'));
  const workspaceDir = path.join(dir, 'workspace');
  const stateDir = path.join(dir, 'state');
  await mkdir(workspaceDir);

  const world = createFakeHub(workspaceDir, branchF);
  const P1 = 'SYNTHETIC_ROLE_SUBMIT_GUARD_V1';
  const S1 = 'SYNTHETIC_SUPPLEMENT_S1';
  const SB = 'SYNTHETIC_SUPPLEMENT_B_COMPACT';
  world.createRole('custom-22222222', '审查', P1);
  world.assignRole('custom-22222222');
  world.setPreferences(S1);
  world.openBranch(branchF, 1, 'fresh');

  const runtime = new FakeRuntime();
  const store = await Store.open(stateDir);
  const config = {
    harness: CODEX_HARNESS,
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic-token' },
    stateDir,
    poll: { inboxMs: 15, discoveryMs: 50, backoffMs: [1] },
    codex: { workspace: workspaceDir, executable: process.execPath, home: path.join(dir, 'home') },
  };
  const logs2 = [];
  const connector = await createConnector({
    config, hub: world.hub, store, runtime,
    log: {
      info(e, f) { logs2.push(['info', e, f]); },
      warn(e, f) { logs2.push(['warn', e, f]); },
      error(e, f) { logs2.push(['error', e, f]); },
    },
  });
  t.after(async () => {
    await connector.stop().catch(() => {});
    await rm(dir, { recursive: true, force: true });
  });

  // 1. Repro: first turn submits via onInputSubmitted then returns interrupted.
  //    Next message on the same thread must NOT re-inject P1, while S1 keeps its original receipt rule.
  await until(() => connector.routes.get(projectId)?.threadId, 'branch F thread opened');
  const threadF = connector.routes.get(projectId).threadId;
  runtime.queuePromptBehavior(threadF, async ({ threadId, text, onInputSubmitted, beforeInput }) => {
    if (beforeInput) await beforeInput();
    if (onInputSubmitted) onInputSubmitted();
    runtime.prompts.push({ threadId, text, phase: 'interrupted-after-submit' });
    return { status: 'interrupted', finalAnswer: false };
  });

  const mf1 = world.enqueueMessage(branchF, 'turn 1 submitted then interrupted');
  await until(() => store.event(mf1.eventId)?.state === 'unknown', 'branch F turn 1 interrupted');
  assert.equal(runtime.prompts.length, 1);
  assert.equal(runtime.prompts[0].threadId, threadF);
  assert.ok(runtime.prompts[0].text.includes(P1), 'first turn must inject copied role prompt P1');
  assert.ok(runtime.prompts[0].text.includes(S1), 'first turn must include friend supplement S1');

  const mf2 = world.enqueueMessage(branchF, 'turn 2 on same thread after interrupted turn 1');
  await until(() => store.event(mf2.eventId)?.state === 'completed', 'branch F turn 2 completed');
  assert.equal(runtime.prompts.length, 2);
  assert.equal(runtime.prompts[1].threadId, threadF, 'second message continues on the same native thread');
  assert.ok(!runtime.prompts[1].text.includes(P1), 'must not re-inject role prompt after submitted-then-interrupted turn 1');
  assert.ok(runtime.prompts[1].text.includes(S1), 'friend supplement must still follow completed-receipt rule after interrupted turn 1');

  const mf3 = world.enqueueMessage(branchF, 'turn 3 after completed turn 2');
  await until(() => store.event(mf3.eventId)?.state === 'completed', 'branch F turn 3 completed');
  assert.equal(runtime.prompts.length, 3);
  assert.ok(!runtime.prompts[2].text.includes(P1) && !runtime.prompts[2].text.includes(S1));
  assert.match(runtime.prompts[2].text, /Hub 补充沿用当前版本/);

  // 2. Control: first turn fails BEFORE onInputSubmitted (unsubmitted first input).
  //    Retrying the same event on the same thread MUST still inject copied role prompt P1.
  world.setPreferences('');
  await sleep(90);
  world.openBranch(branchG, 1, 'fresh');
  await until(() => connector.routes.get(`${projectId}:${branchG}`)?.threadId, 'branch G thread opened');
  const threadG = connector.routes.get(`${projectId}:${branchG}`).threadId;
  let unsubmittedAttempts = 0;
  runtime.queuePromptBehavior(threadG, async () => {
    unsubmittedAttempts += 1;
    // Fail before onInputSubmitted is called.
    throw Object.assign(new Error('transient pre-submit failure'), {
      code: 'NETWORK', nativeInputNotSubmitted: true, retryable: true,
    });
  });

  const mg1 = world.enqueueMessage(branchG, 'turn 1 fails before submit then retries');
  await until(() => store.event(mg1.eventId)?.state === 'completed',
    () => `branch G turn 1 retried and completed: event=${JSON.stringify(store.event(mg1.eventId))}, attempts=${unsubmittedAttempts}, logs=${JSON.stringify(logs2.slice(-15))}`);
  assert.equal(unsubmittedAttempts, 1, 'first attempt failed before native submission');
  const gPrompts = runtime.prompts.filter(entry => entry.threadId === threadG);
  assert.equal(gPrompts.length, 1);
  assert.ok(gPrompts[0].text.includes(P1), 'retry after unsubmitted first input must still inject copied role prompt P1');

  const mg2 = world.enqueueMessage(branchG, 'turn 2 in branch G');
  await until(() => store.event(mg2.eventId)?.state === 'completed', 'branch G turn 2 completed');
  const gPromptsAfter = runtime.prompts.filter(entry => entry.threadId === threadG);
  assert.equal(gPromptsAfter.length, 2);
  assert.ok(!gPromptsAfter[1].text.includes(P1), 'turn 2 must not re-inject role prompt after retry succeeded');

  // 3. Supplement clear regression: Turn 1 has no supplement -> Turn 2 adds B and submits ->
  //    native compaction fires while Turn 2 is in-flight -> user clears B before Turn 3 ->
  //    Turn 3 MUST emit supplement clear without re-injecting role prompt.
  world.setPreferences('');
  await sleep(90);
  world.openBranch(branchH, 1, 'fresh');
  await until(() => connector.routes.get(`${projectId}:${branchH}`)?.threadId, 'branch H thread opened');
  const threadH = connector.routes.get(`${projectId}:${branchH}`).threadId;

  const mh1 = world.enqueueMessage(branchH, 'turn 1 with no supplement');
  await until(() => store.event(mh1.eventId)?.state === 'completed', 'branch H turn 1 completed');

  world.setPreferences(SB);
  await sleep(90); // let discovery refresh persona with B
  runtime.queuePromptBehavior(threadH, async ({ threadId, text, onInputSubmitted, beforeInput }) => {
    if (beforeInput) await beforeInput();
    if (onInputSubmitted) onInputSubmitted();
    runtime.prompts.push({ threadId, text, phase: 'compacted-in-flight' });
    // Emit native compaction while Turn 2 (with supplement B) is in-flight.
    runtime.emit('metric-item', { threadId, compaction: true, phase: 'completed' });
    return { status: 'completed', finalAnswer: false };
  });

  const mh2 = world.enqueueMessage(branchH, 'turn 2 adds supplement B and hits compaction in-flight');
  await until(() => store.event(mh2.eventId)?.state === 'completed', 'branch H turn 2 completed');
  const hPrompts2 = runtime.prompts.filter(entry => entry.threadId === threadH);
  assert.equal(hPrompts2.length, 2);
  assert.ok(hPrompts2[1].text.includes(SB), 'turn 2 must deliver supplement B');
  assert.ok(!hPrompts2[1].text.includes(P1), 'turn 2 must not re-inject role prompt');

  // Clear B before Turn 3.
  world.setPreferences('');
  await sleep(90);
  const mh3 = world.enqueueMessage(branchH, 'turn 3 after clearing supplement B post-compaction');
  await until(() => store.event(mh3.eventId)?.state === 'completed', 'branch H turn 3 completed');
  const hPrompts3 = runtime.prompts.filter(entry => entry.threadId === threadH);
  assert.equal(hPrompts3.length, 3);
  assert.match(hPrompts3[2].text, /已清除旧补充提示词/, 'turn 3 must clear supplement B after in-flight compaction');
  assert.ok(!hPrompts3[2].text.includes(P1), 'turn 3 must not re-inject role prompt after compaction');
  assert.doesNotMatch(hPrompts3[2].text, /旧角色提示词/);

  const mh4 = world.enqueueMessage(branchH, 'turn 4 after supplement clear confirmed');
  await until(() => store.event(mh4.eventId)?.state === 'completed', 'branch H turn 4 completed');
  const hPrompts4 = runtime.prompts.filter(entry => entry.threadId === threadH);
  assert.equal(hPrompts4.length, 4);
  assert.doesNotMatch(hPrompts4[3].text, /已清除旧补充提示词|角色提示词/);
  await connector.stop();
});

test('explicit turn/start rejection before turn creation rolls back role submission while timeout or post-turn failures preserve deduplication', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-role-reject-vs-timeout-'));
  const workspaceDir = path.join(dir, 'workspace');
  const stateDir = path.join(dir, 'state');
  await mkdir(workspaceDir);

  const world = createFakeHub(workspaceDir, branchI);
  const P1 = 'SYNTHETIC_ROLE_REJECT_ROLLBACK_V1';
  const S1 = 'SYNTHETIC_SUPPLEMENT_REJECT_S1';
  world.createRole('custom-33333333', '复核', P1);
  world.assignRole('custom-33333333');
  world.setPreferences(S1);
  world.openBranch(branchI, 1, 'fresh');

  const runtime = new FakeRuntime();
  const store = await Store.open(stateDir);
  const config = {
    harness: CODEX_HARNESS,
    hub: { baseUrl: 'http://synthetic.invalid', token: 'synthetic-token' },
    stateDir,
    poll: { inboxMs: 15, discoveryMs: 50, backoffMs: [1], failureBackoffMs: 10 },
    codex: { workspace: workspaceDir, executable: process.execPath, home: path.join(dir, 'home') },
  };
  const connector = await createConnector({
    config, hub: world.hub, store, runtime, log: { info() {}, warn() {}, error() {} },
  });
  t.after(async () => {
    await connector.stop().catch(() => {});
    await rm(dir, { recursive: true, force: true });
  });

  // 1. Explicit turn/start rejection (requestRejected: true, no turn started) after onInputSubmitted:
  //    must roll back role submission so the next accepted input on the same thread carries P1.
  await until(() => connector.routes.get(projectId)?.threadId, 'branch I thread opened');
  const threadI = connector.routes.get(projectId).threadId;
  runtime.queuePromptBehavior(threadI, async ({ threadId, text, onInputSubmitted, beforeInput }) => {
    if (beforeInput) await beforeInput();
    if (onInputSubmitted) onInputSubmitted();
    runtime.prompts.push({ threadId, text, phase: 'rejected-before-turn' });
    throw Object.assign(new Error('synthetic turn/start rejection before turn creation'), {
      code: 'CODEX_REQUEST_FAILED', requestRejected: true, nativeCode: -32602,
    });
  });

  const mi1 = world.enqueueMessage(branchI, 'turn 1 explicitly rejected before turn creation');
  await until(() => ['failed', 'unknown', 'completed'].includes(store.event(mi1.eventId)?.state), 'branch I turn 1 rejected');
  assert.equal(runtime.prompts.length, 1);
  assert.ok(runtime.prompts[0].text.includes(P1));

  const mi2 = world.enqueueMessage(branchI, 'turn 2 first accepted input on same thread');
  await until(() => store.event(mi2.eventId)?.state === 'completed', 'branch I turn 2 completed');
  const iPrompts = runtime.prompts.filter(entry => entry.threadId === threadI);
  assert.equal(iPrompts.length, 2);
  assert.ok(iPrompts[1].text.includes(P1), 'first accepted input after explicit turn/start rejection must still carry role prompt P1');
  assert.ok(iPrompts[1].text.includes(S1), 'supplement S1 must still be delivered until completed');

  // A subsequent explicit rejection on Turn 3 must NOT erase Turn 2's already-submitted role state.
  runtime.queuePromptBehavior(threadI, async ({ threadId, text, onInputSubmitted, beforeInput }) => {
    if (beforeInput) await beforeInput();
    if (onInputSubmitted) onInputSubmitted();
    runtime.prompts.push({ threadId, text, phase: 'later-rejected' });
    throw Object.assign(new Error('later turn/start rejection'), {
      code: 'CODEX_REQUEST_FAILED', requestRejected: true, nativeInputNotSubmitted: true, nativeCode: -32602,
    });
  });
  const mi3 = world.enqueueMessage(branchI, 'turn 3 later rejection');
  await until(() => ['failed', 'unknown', 'completed'].includes(store.event(mi3.eventId)?.state), 'branch I turn 3 rejected');
  const mi4 = world.enqueueMessage(branchI, 'turn 4 after later rejection');
  await until(() => store.event(mi4.eventId)?.state === 'completed', 'branch I turn 4 completed');
  const iPromptsFinal = runtime.prompts.filter(entry => entry.threadId === threadI);
  assert.equal(iPromptsFinal.length, 4);
  assert.ok(!iPromptsFinal[3].text.includes(P1), 'a later rejection must not roll back an earlier accepted session role submission');

  // 2. Timeout after onInputSubmitted (uncertain whether Codex started the turn):
  //    must KEEP role deduplication so the next message on the same thread does NOT duplicate P1.
  world.openBranch(branchJ, 1, 'fresh');
  await until(() => connector.routes.get(`${projectId}:${branchJ}`)?.threadId, 'branch J thread opened');
  const threadJ = connector.routes.get(`${projectId}:${branchJ}`).threadId;
  runtime.queuePromptBehavior(threadJ, async ({ threadId, text, onInputSubmitted, beforeInput }) => {
    if (beforeInput) await beforeInput();
    if (onInputSubmitted) onInputSubmitted();
    runtime.prompts.push({ threadId, text, phase: 'timeout-uncertain' });
    throw Object.assign(new Error('synthetic turn/start timeout'), { code: 'TIMEOUT' });
  });

  const mj1 = world.enqueueMessage(branchJ, 'turn 1 timed out after submit');
  await until(() => ['failed', 'unknown', 'completed'].includes(store.event(mj1.eventId)?.state), 'branch J turn 1 timed out');
  const mj2 = world.enqueueMessage(branchJ, 'turn 2 after uncertain timeout');
  await until(() => store.event(mj2.eventId)?.state === 'completed', 'branch J turn 2 completed');
  const jPrompts = runtime.prompts.filter(entry => entry.threadId === threadJ);
  assert.equal(jPrompts.length, 2);
  assert.ok(jPrompts[0].text.includes(P1));
  assert.ok(!jPrompts[1].text.includes(P1), 'timeout with uncertain delivery must preserve role deduplication');

  // 3. Rejection after a native turn was already started (nativeTurnStarted: true):
  //    must KEEP role deduplication.
  world.openBranch(branchK, 1, 'fresh');
  await until(() => connector.routes.get(`${projectId}:${branchK}`)?.threadId, 'branch K thread opened');
  const threadK = connector.routes.get(`${projectId}:${branchK}`).threadId;
  runtime.queuePromptBehavior(threadK, async ({ threadId, text, onInputSubmitted, beforeInput }) => {
    if (beforeInput) await beforeInput();
    if (onInputSubmitted) onInputSubmitted();
    runtime.prompts.push({ threadId, text, phase: 'rejected-after-turn-started' });
    throw Object.assign(new Error('rejection after turn already started'), {
      code: 'CODEX_REQUEST_FAILED', requestRejected: true, nativeTurnStarted: true,
    });
  });

  const mk1 = world.enqueueMessage(branchK, 'turn 1 error after native turn started');
  await until(() => ['failed', 'unknown', 'completed'].includes(store.event(mk1.eventId)?.state), 'branch K turn 1 failed');
  const mk2 = world.enqueueMessage(branchK, 'turn 2 after native turn started error');
  await until(() => store.event(mk2.eventId)?.state === 'completed', 'branch K turn 2 completed');
  const kPrompts = runtime.prompts.filter(entry => entry.threadId === threadK);
  assert.equal(kPrompts.length, 2);
  assert.ok(kPrompts[0].text.includes(P1));
  assert.ok(!kPrompts[1].text.includes(P1), 'rejection after nativeTurnStarted must preserve role deduplication');

  await connector.stop();
});
