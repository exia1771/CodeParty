import test from 'node:test';
import assert from 'node:assert/strict';
import { lstat, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';

const ids = Array.from({ length: 16 }, (_, i) => `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`);
const [projectId, membershipId, agentId, connectorId, eventId, messageId] = ids;
const log = { info() {}, warn() {}, error() {} };
async function until(condition, ms = 5000) {
  const deadline = Date.now() + ms;
  while (!await condition()) {
    if (Date.now() > deadline) throw new Error('Condition timeout');
    await new Promise(resolve => setTimeout(resolve, 10));
  }
}

const source = `#!${process.execPath}
import { createInterface } from 'node:readline';
import { appendFileSync, existsSync, writeFileSync } from 'node:fs';
// A version probe has no ACP input stream. Report no version immediately.
if (process.argv.includes('--version')) process.exit(0);
const input = createInterface({ input: process.stdin });
let sessions = 0;
let pendingPermission = null;
const pendingPrompts = new Map();
let configuredModel = 'before';
let configuredEffort = '';
const configOptions = () => [{ id:'model', type:'select', currentValue:configuredModel,
  options:[{group:'synthetic',options:[{value:'before',name:'Before'},{value:'after',name:'After'}]}]},
  {id:'reasoning_effort',type:'select',currentValue:configuredEffort,
  options:(configuredModel==='after'?['','high']:['','low']).map(value=>({value,name:value||'Default'}))}];
const send = (id, result) => process.stdout.write(JSON.stringify({ jsonrpc:'2.0', id, result })+'\\n');
input.on('line', line => {
  const frame = JSON.parse(line);
  appendFileSync(process.env.SYNTHETIC_TRACE, JSON.stringify({ method:frame.method, cwd:frame.params?.cwd, sessionId:frame.params?.sessionId,
    configId:frame.params?.configId, value:frame.params?.value,
    prompt: process.env.SYNTHETIC_GROUP ? frame.params?.prompt?.[0]?.text : undefined,
    permissionOutcome: frame.id === 'perm-1' ? frame.result?.outcome : undefined })+'\\n');
  if (!frame.method && frame.id === 'perm-1' && pendingPermission) { send(pendingPermission, {stopReason:'end_turn'}); pendingPermission = null; return; }
  if (frame.method==='initialize') send(frame.id, { protocolVersion:1, agentInfo:{name:'synthetic',version:'1'}, agentCapabilities:{mcpCapabilities:{http:true},sessionCapabilities:{resume:{},...(process.env.SYNTHETIC_NO_CLOSE?{}:{close:{}})}} });
  else if (frame.method==='session/new') send(frame.id,{sessionId:'native-'+(++sessions),
    ...(process.env.SYNTHETIC_SETTINGS ? {configOptions:configOptions()} : {})});
  else if (frame.method==='session/resume') {
    sessions = Math.max(sessions, Number(frame.params.sessionId.replace('native-','')) || 0);
    send(frame.id,process.env.SYNTHETIC_SETTINGS?{configOptions:configOptions()}:{});
  }
  else if (frame.method==='session/close') send(frame.id,{});
  else if (frame.method==='session/cancel' && process.env.SYNTHETIC_TURN_CONTROL) {
    const pending = pendingPrompts.get(frame.params.sessionId);
    if (pending) { clearTimeout(pending.timer); pendingPrompts.delete(frame.params.sessionId); send(pending.id,{stopReason:'cancelled'}); }
  }
  else if (frame.method==='session/set_config_option') {
    if (process.env.SYNTHETIC_SETTINGS==='effort-error' && frame.params.configId==='reasoning_effort') {
      process.stdout.write(JSON.stringify({jsonrpc:'2.0',id:frame.id,error:{code:-32602,message:'SYNTHETIC_PRIVATE'}})+'\\n'); return;
    }
    if (frame.params.configId==='model') { configuredModel=frame.params.value; configuredEffort=''; }
    else configuredEffort=frame.params.value;
    send(frame.id,{configOptions:configOptions()});
  }
  else if (frame.method==='session/prompt') {
    if (process.env.SYNTHETIC_PERMISSION) {
      pendingPermission = frame.id;
      process.stdout.write(JSON.stringify({jsonrpc:'2.0',method:'session/update',params:{sessionId:frame.params.sessionId,
        update:{sessionUpdate:'tool_call',toolCallId:'synthetic-call',title:'Synthetic tool',kind:'execute',rawInput:{command:'SYNTHETIC_PRIVATE_ARGUMENT'}}}})+'\\n');
      process.stdout.write(JSON.stringify({jsonrpc:'2.0',id:'perm-1',method:'session/request_permission',params:{sessionId:frame.params.sessionId,
        toolCall:{toolCallId:'synthetic-call'},options:[{optionId:'allow-once',name:'Allow once',kind:'allow_once'},
          {optionId:'allow-always',name:'Always',kind:'allow_always'},{optionId:'reject-once',name:'Reject',kind:'reject_once'}]}})+'\\n');
      return;
    }
    if (process.env.SYNTHETIC_CRASH && !existsSync(process.env.SYNTHETIC_CRASH)) { writeFileSync(process.env.SYNTHETIC_CRASH,'1'); process.exit(0); }
    const timer = setTimeout(()=>{ pendingPrompts.delete(frame.params.sessionId); send(frame.id,{stopReason:'end_turn'}); },Number(process.env.SYNTHETIC_DELAY));
    pendingPrompts.set(frame.params.sessionId,{id:frame.id,timer});
  }
});
input.on('close',()=>process.exit(0));
`;

async function setup(t, { delay = 0, repository = false, secondProject = false, crashOnce = false, permission = false, group = false,
  settings = null, desiredSettings = {}, modelControl = false, modelSelection = { revision: 1, model_id: 'after', reasoning_effort: 'high' },
  noProjects = false, task = false, taskSupport = false, noClose = false, history = false, turnControls = false, interactionEntries = {} } = {}) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-dsh-workspace-'));
  // Register this synthetic executable only in the disposable fixture, including restarts.
  t.mock.property(process, 'env', { ...process.env, HARNESSHUB_UPDATE_STATE_DIR: path.join(dir, 'updates') });
  const work = path.join(dir, 'work'), second = path.join(dir, 'second'), trace = path.join(dir, 'trace.jsonl');
  await mkdir(work); await mkdir(second);
  const agent = path.join(dir, 'agent.mjs');
  await writeFile(agent, source, { mode: 0o700 });
  const hub = {
    reports: [], events: [], commands: [], notifyUnmentioned: false, messageAuthor: null, modelSyncs: [], projectQueries: [], taskArchived: false, visible: true, controls: [],
    modelSelection,
    workspace: { generation: 0, request_id: null, requested_path: null, history_after_event_seq: 0, state: 'pending' },
    workspace2: { generation: 0, request_id: null, requested_path: null, history_after_event_seq: 0, state: 'pending' },
    async loadContractVersion() {},
    async meta() { return { hub_instance_id: ids[15], entries: { receiver_workspaces: true,
      ...(task || taskSupport ? { task_conversations: true } : {}),
      ...(turnControls ? { receiver_turn_controls: true } : {}),
      ...(modelControl ? { receiver_model_settings: true } : {}), ...(permission ? { interaction_approval_scopes: true } : {}), ...interactionEntries } }; },
    async post(url, body) {
      if (url.endsWith('/receiver-turn-controls/sync')) {
        this.controls.push(structuredClone(body));
        return { stop_request: body.receipt ? null : this.stopRequest ?? null };
      }
      assert.equal(url, '/api/v1/receiver-model-settings/sync');
      this.modelSyncs.push(structuredClone(body));
      return { connector_id: connectorId, receiver_instance_id: body.receiver_instance_id, catalog: body.catalog,
        revision: this.modelSelection?.revision ?? 0, desired: structuredClone(this.modelSelection) };
    },
    async get(url, query = {}) {
      if (url === '/api/v1/receiver-model-settings/intent') {
        assert.equal(interactionEntries.receiver_model_settings_intent_read, true);
        return { connector_id: connectorId, receiver_instance_id: query.receiver_instance_id,
          revision: this.modelSelection?.revision ?? 0, desired: structuredClone(this.modelSelection) };
      }
      const selected = secondProject && url.includes(ids[12]) ? ids[12] : projectId;
      const project = { project_id: selected, name: 'Synthetic', conversation_kind: group ? 'group' : 'direct',
        notify_unmentioned_members: this.notifyUnmentioned, repository: repository ? second : null,
        ...(task ? { conversation_kind: 'task', group_project_id: ids[11], root_task_id: selected === projectId ? ids[13] : ids[14], task_description: 'SYNTHETIC_TASK_ONLY',
          repository: work, task_archived_at: this.taskArchived ? '2026-11-01T00:00:00Z' : null } : {}) };
      if (task && history) project.task_history = 'SYNTHETIC_SELECTED_TASK_HISTORY';
      if (url === '/api/v1/projects') {
        this.projectQueries.push(query);
        return { projects: noProjects || !this.visible ? [] : secondProject ? [project, { ...project, project_id: ids[12], ...(task ? { root_task_id: ids[14] } : {}) }] : [project] };
      }
      if (url.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (url.endsWith('/participation/context')) return { project, membership_id: membershipId, agent_id: agentId,
        connector_id: connectorId, context_version: '1', permissions: ['messages.send', 'runs.execute'], workspace: structuredClone(selected === projectId ? this.workspace : this.workspace2),
        messages: [{ body: 'MUST_NOT_PRELOAD' }] };
      if (url.endsWith('/snapshot')) return { event_cursor: 100 };
      if (url.endsWith('/inbox')) return { items: secondProject && selected !== ids[12] ? []
        : this.events.filter(item => item.event_seq > (query.after ?? 0)) };
      if (url.includes('/messages/')) return { message_id: messageId, body: 'SYNTHETIC_MESSAGE', author_agent_id: this.messageAuthor, kind: 'text' };
      if (url.includes('/actions/')) return { items: [] };
      if (url.includes('/proposals/')) return { state: 'confirmed', task_id: ids[13], conversation_project_id: ids[12] };
      if (url.includes('/interactions/')) return this.interaction ?? { state: 'answered', response: { decision: 'approve' } };
      throw new Error('Unexpected synthetic request');
    },
    async command(id, operation, payload, key) {
      this.commands.push({ id, operation, payload: structuredClone(payload), key });
      const desired = id === projectId ? this.workspace : this.workspace2;
      if (operation === 'receivers.report' && desired.generation > 0 && payload.workspace?.generation !== desired.generation) {
        throw Object.assign(new Error('SYNTHETIC_STALE_WORKSPACE'), { status: 409, code: 'PARTICIPATION_STALE' });
      }
      if (operation === 'receivers.report') this.reports.push(structuredClone(payload));
      if (operation === 'interactions.create') return { data: { interaction_id: ids[9] } };
      return { data: {} };
    },
    message(seq = 1, ambientRecipients) {
      this.events.push({ event_id: ids[seq + 3], event_seq: seq, event_type: 'message.created',
        payload: JSON.stringify({ message_id: messageId, ambient_recipients: ambientRecipients }), entity_id: messageId });
    },
  };
  if (task) {
    hub.workspace.requested_path = work;
    hub.workspace2.requested_path = work;
  }
  if (secondProject && !task) hub.workspace = { generation: 1, request_id: ids[10], requested_path: path.join(dir, 'missing'), history_after_event_seq: 0, state: 'pending' };
  const config = { hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' }, stateDir: path.join(dir, 'state'),
    ...(modelControl ? { models: [{ model_id: 'after', reasoning_efforts: ['high'] }, { model_id: 'before', reasoning_efforts: [] }] } : {}),
    dsh: { executable: agent, home: path.join(dir, 'home'), workspace: work, profile: 'acp', apiKeyEnv: 'SYNTHETIC_KEY',
      ...desiredSettings,
      extraEnv: { SYNTHETIC_KEY: 'SYNTHETIC_KEY_VALUE', SYNTHETIC_TRACE: trace, SYNTHETIC_DELAY: String(delay),
        ...(group ? { SYNTHETIC_GROUP: '1' } : {}),
        ...(noClose ? { SYNTHETIC_NO_CLOSE: '1' } : {}),
        ...(turnControls ? { SYNTHETIC_TURN_CONTROL: '1' } : {}),
        ...(settings ? { SYNTHETIC_SETTINGS: settings } : {}),
        ...(permission ? { SYNTHETIC_PERMISSION: '1' } : {}),
        ...(crashOnce ? { SYNTHETIC_CRASH: path.join(dir, 'crashed-once') } : {}) }, guard: 'off', guardTags: [] },
    poll: { inboxMs: 20, discoveryMs: 30, backoffMs: [1], promptTimeoutMs: 2000, permissionTimeoutMs: 2000 } };
  const store = await Store.open(config.stateDir);
  const connector = await createConnector({ config, store, hub, log });
  t.after(async () => { await connector.stop(); await rm(dir, { recursive: true, force: true }); });
  return { dir, work, second, hub, store, connector, config,
    frames: async () => (await readFile(trace, 'utf8')).trim().split('\n').filter(Boolean).map(JSON.parse) };
}

const options = { skip: process.platform === 'win32' ? 'ACP synthetic executable uses a POSIX shebang; run this suite under WSL.' : false };

test('DSH uses the retired delegation policy for directed group work', options, async t => {
  const f = await setup(t, { group: true, interactionEntries: { delegation_retired: true } });
  const get = f.hub.get.bind(f.hub);
  f.hub.get = async (url, query) => {
    assert.doesNotMatch(url, /proposals|execution-approvals/);
    return get(url, query);
  };
  f.hub.message();
  f.hub.interaction = { kind: 'task_acceptance', state: 'answered', response: { decision: 'reject' } };
  for (const [index, type] of ['proposal.decided', 'execution_approval.decided', 'interaction.answered'].entries()) {
    f.hub.events.push({ event_id: ids[10 + index], event_seq: index + 2, event_type: type,
      payload: JSON.stringify({ proposal_id: ids[13], approval_id: ids[13], interaction_id: ids[13] }) });
  }
  await until(() => f.store.event(eventId)?.state === 'completed');
  await until(() => ids.slice(10, 13).every(id => f.store.event(id)?.state === 'skipped'));
  const prompt = (await f.frames()).find(frame => frame.method === 'session/prompt').prompt;
  assert.match(prompt, /在当前会话和已确认工作目录中按授权范围开展/);
  assert.doesNotMatch(prompt, /proposals_create|本群原生会话只讨论/);
});

for (const enabled of [false, true]) test(`DSH task acceptance keeps its session and never grants tools (new metadata ${enabled})`, options, async t => {
  const f = await setup(t, { task: true, group: true,
    interactionEntries: enabled ? { task_acceptance_cards: true, interaction_markdown: true } : {} });
  const sessionId = f.store.binding(projectId).sessionId;
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  const initial = (await f.frames()).find(frame => frame.method === 'session/prompt').prompt;
  assert.equal(initial.includes('kind="task_acceptance"'), enabled);
  assert.equal(initial.includes('body_format="markdown"'), enabled);
  assert.match(initial, /payload.mentions 必须填写真实 Agent ID/);
  const card = { interaction_id: ids[10], kind: 'task_acceptance', state: 'answered', task_id: ids[13],
    title: 'SYNTHETIC_ACCEPTANCE', body: 'SYNTHETIC_DELIVERY', native_ref: 'delivery:synthetic',
    acceptance: { task_id: ids[13], task_version: 7, artifact_id: ids[14] } };
  for (const [index, decision] of ['reject', 'approve'].entries()) {
    f.hub.interaction = { ...card, response: { decision, text: decision === 'reject' ? 'SYNTHETIC_REQUEST_CHANGES' : null } };
    const event = ids[5 + index];
    f.hub.events.push({ event_id: event, event_seq: index + 2, event_type: 'interaction.answered',
      payload: JSON.stringify({ interaction_id: ids[10] }) });
    await until(() => f.store.event(event)?.state === 'completed');
    const prompt = (await f.frames()).filter(frame => frame.method === 'session/prompt').at(-1);
    assert.equal(prompt.sessionId, sessionId);
    assert.match(prompt.prompt, /不授予任何原生工具执行权限/);
    assert.doesNotMatch(prompt.prompt, /MUST_NOT_PRELOAD/);
    if (decision === 'approve') {
      assert.match(prompt.prompt, /Hub 已将绑定任务完成/);
      assert.match(prompt.prompt, /不要自动再次执行原任务/);
    } else {
      assert.match(prompt.prompt, /任务保持未完成/);
      assert.match(prompt.prompt, /SYNTHETIC_REQUEST_CHANGES/);
    }
  }
  f.hub.message(4);
  await until(() => f.store.event(ids[7])?.state === 'completed');
  const frames = await f.frames();
  assert.equal(frames.filter(frame => frame.method === 'session/new').length, 1);
  assert.equal(frames.filter(frame => frame.method === 'session/prompt').length, 4);
  assert.ok(frames.filter(frame => frame.method === 'session/prompt').every(frame => frame.sessionId === sessionId));
  assert.ok(!f.hub.commands.some(command => ['interactions.approval_use', 'interactions.approval_finish', 'tasks.complete'].includes(command.operation)));
});

test('DSH discovers two isolated task sessions without group history and cancels archived task routes', options, async t => {
  const f = await setup(t, { task: true, secondProject: true, group: true });
  assert.ok(f.hub.projectQueries.some(query => query.include_task_conversations === true));
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/new').length, 2);
  assert.notEqual(f.store.binding(projectId).sessionId, f.store.binding(ids[12]).sessionId);
  assert.equal(f.hub.reports.at(-1).capabilities.task_conversations.state, 'supported');
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  const delivered = (await f.frames()).filter(frame => frame.method === 'session/prompt');
  assert.equal(delivered.length, 1);
  assert.equal(delivered[0].sessionId, f.store.binding(ids[12]).sessionId);
  assert.match(delivered[0].prompt, /SYNTHETIC_TASK_ONLY/);
  assert.match(delivered[0].prompt, new RegExp(`task_id=${ids[14]}`));
  assert.doesNotMatch(delivered[0].prompt, /MUST_NOT_PRELOAD/);
  f.hub.taskArchived = true;
  await until(() => f.store.binding(projectId) === null && f.store.binding(ids[12]) === null);
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/close').length, 2);
  assert.equal(f.store.event(eventId).state, 'completed');
});

test('DSH freezes task directory loss and requires a new generation even after the folder returns', options, async t => {
  const f = await setup(t, { task: true });
  await rm(f.work, { recursive: true, force: true });
  await until(() => f.hub.reports.at(-1)?.workspace?.error_code === 'directory_unavailable');
  await mkdir(f.work);
  f.hub.message();
  await new Promise(resolve => setTimeout(resolve, 120));
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/prompt').length, 0);
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/new').length, 1);
  f.hub.workspace = { ...f.hub.workspace, generation: 1, request_id: ids[10], history_after_event_seq: 1 };
  await until(() => f.hub.reports.at(-1)?.workspace?.generation === 1 && f.hub.reports.at(-1)?.workspace?.state === 'ready');
  await until(() => f.store.event(eventId)?.state === 'skipped');
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/prompt').length, 0);
  f.hub.message(2);
  await until(() => f.store.event(ids[5])?.state === 'completed');
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/prompt').length, 1);
});

test('DSH acknowledges isolated proposal confirmation without executing it in the parent group session', options, async t => {
  const f = await setup(t, { taskSupport: true, group: true });
  f.hub.events.push({ event_id: eventId, event_seq: 1, event_type: 'proposal.decided',
    payload: JSON.stringify({ proposal_id: ids[9] }), entity_id: ids[9] });
  await until(() => f.store.event(eventId)?.state === 'skipped');
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/prompt').length, 0);
});

test('DSH task archive cancels the active native prompt and fences later queued input', options, async t => {
  const f = await setup(t, { task: true, group: true, delay: 400 });
  f.hub.message();
  await until(async () => (await f.frames()).some(frame => frame.method === 'session/prompt'));
  f.hub.message(2);
  f.hub.taskArchived = true;
  await until(async () => (await f.frames()).some(frame => frame.method === 'session/cancel'));
  await until(() => f.store.binding(projectId) === null);
  await new Promise(resolve => setTimeout(resolve, 450));
  const frames = await f.frames();
  assert.equal(frames.filter(frame => frame.method === 'session/prompt').length, 1);
  assert.equal(frames.filter(frame => frame.method === 'session/close').length, 1);
  assert.equal(f.store.event(eventId).state, 'unknown');
});

test('DSH without native close refuses task capability but still sends cancel when a regular route is removed', options, async t => {
  const f = await setup(t, { taskSupport: true, noClose: true, group: true, delay: 400 });
  assert.equal(f.hub.reports.at(-1).capabilities.task_conversations.state, 'unsupported');
  f.hub.message();
  await until(async () => (await f.frames()).some(frame => frame.method === 'session/prompt'));
  f.hub.visible = false;
  await until(async () => (await f.frames()).some(frame => frame.method === 'session/cancel'));
  assert.equal((await f.frames()).some(frame => frame.method === 'session/close'), false);
});

test('DSH imports explicitly selected task history once per native session, preserves that fact on resume, and never persists its text', options, async t => {
  const f = await setup(t, { task: true, group: true, history: true });
  for (const seq of [1, 2]) {
    f.hub.message(seq);
    await until(() => f.store.event(ids[seq + 3])?.state === 'completed');
  }
  assert.equal((await f.frames()).filter(frame => frame.prompt?.includes('SYNTHETIC_SELECTED_TASK_HISTORY')).length, 1);
  assert.equal((await readFile(f.store.file, 'utf8')).includes('SYNTHETIC_SELECTED_TASK_HISTORY'), false);
  await f.connector.stop();
  const restarted = await createConnector({ config: f.config, hub: f.hub, store: await Store.open(f.store.dir), log });
  try {
    f.hub.message(3);
    await until(async () => (await Store.open(f.store.dir)).event(ids[6])?.state === 'completed');
    assert.equal((await f.frames()).filter(frame => frame.prompt?.includes('SYNTHETIC_SELECTED_TASK_HISTORY')).length, 1);
    f.hub.workspace = { ...f.hub.workspace, generation: 1, request_id: ids[10], history_after_event_seq: 3 };
    await until(() => f.hub.reports.at(-1)?.workspace?.generation === 1 && f.hub.reports.at(-1)?.workspace?.state === 'ready');
    f.hub.message(4);
    await until(async () => (await Store.open(f.store.dir)).event(ids[7])?.state === 'completed');
    assert.equal((await f.frames()).filter(frame => frame.prompt?.includes('SYNTHETIC_SELECTED_TASK_HISTORY')).length, 2);
  } finally { await restarted.stop(); }
});

test('DSH manual stop confirms native completion without closing the session or stopping the next queued input', options, async t => {
  const f = await setup(t, { turnControls: true, delay: 350 });
  f.hub.message();
  await until(async () => (await f.frames()).some(frame => frame.method === 'session/prompt'));
  const report = f.hub.reports.at(-1), active = report.active_turn;
  assert.ok(active.execution_id);
  assert.equal(report.capabilities.turn_controls.state, 'supported');
  const sessionId = f.store.binding(projectId).sessionId;
  const count = f.hub.reports.length;
  await f.connector.heartbeat();
  assert.ok(f.hub.reports.length > count);
  assert.equal(f.hub.reports.at(-1).active_turn.execution_id, active.execution_id);
  f.hub.message(2);
  f.hub.stopRequest = { request_id: ids[9], membership_id: membershipId, receiver_instance_id: report.receiver_instance_id,
    generation: 0, execution_id: active.execution_id, action_id: active.action_id, state: 'requested' };
  await f.connector.syncTurnControls();
  await until(async () => (await f.frames()).filter(frame => frame.method === 'session/prompt').length === 2);
  assert.equal(f.store.event(eventId).state, 'unknown');
  assert.equal(f.store.binding(projectId).sessionId, sessionId);
  assert.equal((await f.frames()).some(frame => frame.method === 'session/close'), false);
  assert.ok(f.hub.controls.some(body => body.receipt?.state === 'interrupted'));
  await f.connector.syncTurnControls(); // an old stop cannot cancel the successor
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/cancel').length, 1);
  await until(() => f.store.event(ids[5])?.state === 'completed');
});

test('DSH configures both new and resumed native sessions before reporting workspace ready', options, async t => {
  const f = await setup(t, { settings: 'normal', desiredSettings: { model: 'after', reasoningEffort: 'high' } });
  assert.equal(f.store.binding(projectId).workspaceReceipt.state, 'ready');
  assert.deepEqual((await f.frames()).filter(frame => frame.method === 'session/set_config_option')
    .map(frame => [frame.configId, frame.value]), [['model', 'after'], ['reasoning_effort', 'high']]);
  await f.connector.stop();
  const restarted = await createConnector({ config: f.config, hub: f.hub, store: await Store.open(f.store.dir), log });
  try {
    const frames = await f.frames();
    assert.ok(frames.some(frame => frame.method === 'session/resume'));
    assert.deepEqual(frames.filter(frame => frame.method === 'session/set_config_option')
      .map(frame => [frame.configId, frame.value]), [['model', 'after'], ['reasoning_effort', 'high'], ['model', 'after'], ['reasoning_effort', 'high']]);
  } finally { await restarted.stop(); }
});

test('DSH closes a partially configured native session and never prompts or reports ready', options, async t => {
  const f = await setup(t, { settings: 'effort-error', desiredSettings: { model: 'after', reasoningEffort: 'high' } });
  assert.equal(f.store.binding(projectId).sessionId, null);
  assert.equal(f.store.binding(projectId).workspaceReceipt.state, 'failed');
  const frames = await f.frames();
  assert.deepEqual(frames.filter(frame => frame.method === 'session/set_config_option')
    .map(frame => [frame.configId, frame.value]), [['model', 'after'], ['reasoning_effort', 'high']]);
  assert.ok(frames.some(frame => frame.method === 'session/close'));
  f.hub.message();
  await new Promise(resolve => setTimeout(resolve, 100));
  assert.equal((await f.frames()).some(frame => frame.method === 'session/prompt'), false);
  assert.equal(f.hub.reports.some(report => report.workspace?.state === 'ready'), false);
  assert.equal((await readFile(f.store.file, 'utf8')).includes('SYNTHETIC_PRIVATE'), false);
});

test('DSH publishes its model catalog and pending intent even before joining any conversation', options, async t => {
  const f = await setup(t, { modelControl: true, noProjects: true, settings: 'normal' });
  assert.ok(f.hub.commands.some(item => item.operation === 'receivers.renew' && item.id === '00000000-0000-0000-0000-000000000000'));
  assert.equal(f.hub.modelSyncs.at(-1).receipt.state, 'pending');
  assert.equal(f.hub.modelSyncs.at(-1).receipt.applied_routes, 0);
  assert.equal((await f.frames()).some(frame => frame.method === 'session/new'), false);
});

test('DSH reports the first real session default without opening a separate catalog probe', options, async t => {
  const f = await setup(t, { modelControl: true, modelSelection: null, settings: 'normal',
    interactionEntries: { receiver_model_settings_intent_read: true, receiver_native_model_defaults: true } });
  f.hub.message();
  await until(async () => (await f.frames()).some(frame => frame.method === 'session/prompt')
    && f.hub.modelSyncs.some(body => body.native_default?.model_id === 'before'));
  const frames = await f.frames();
  assert.equal(frames.filter(frame => frame.method === 'initialize').length, 1);
  assert.equal(frames.filter(frame => frame.method === 'session/new').length, 1);
  assert.equal(frames.filter(frame => frame.method === 'session/prompt').length, 1);
  assert.equal(frames.some(frame => frame.method === 'session/set_config_option'), false);
  assert.ok(f.hub.modelSyncs.every(body => !Object.hasOwn(body, 'catalog')));
});

test('DSH model failures do not fail the workspace, and a corrected revision reuses native history', options, async t => {
  const f = await setup(t, { modelControl: true, settings: 'effort-error' });
  assert.equal(f.store.binding(projectId).workspaceReceipt.state, 'ready');
  assert.equal(f.hub.modelSyncs.at(-1).receipt.state, 'failed');
  f.hub.message();
  await new Promise(resolve => setTimeout(resolve, 80));
  assert.equal((await f.frames()).some(frame => frame.method === 'session/prompt'), false);
  f.hub.modelSelection = { revision: 2, model_id: 'before', reasoning_effort: null };
  await until(() => f.hub.modelSyncs.some(item => item.receipt?.revision === 2 && item.receipt.state === 'applied'));
  await until(async () => (await f.frames()).some(frame => frame.method === 'session/prompt'));
  const frames = await f.frames();
  assert.equal(frames.filter(frame => frame.method === 'session/new').length, 1);
  assert.equal(frames.some(frame => frame.method === 'session/close'), false);
});

test('DSH defers a model switch until the running prompt ends and applies before the next prompt', options, async t => {
  const f = await setup(t, { modelControl: true, settings: 'normal', delay: 180 });
  f.hub.message();
  await until(async () => (await f.frames()).some(frame => frame.method === 'session/prompt'));
  f.hub.modelSelection = { revision: 2, model_id: 'before', reasoning_effort: null };
  f.hub.message(2);
  await until(() => f.hub.modelSyncs.some(item => item.receipt?.revision === 2 && item.receipt.state === 'deferred'));
  await until(async () => (await f.frames()).filter(frame => frame.method === 'session/prompt').length === 2);
  const frames = await f.frames();
  const first = frames.findIndex(frame => frame.method === 'session/prompt');
  const changed = frames.findIndex(frame => frame.method === 'session/set_config_option' && frame.value === 'before');
  const second = frames.findIndex((frame, index) => index > first && frame.method === 'session/prompt');
  assert.ok(first < changed && changed < second);
  assert.equal(frames.filter(frame => frame.method === 'session/new').length, 1);
});

test('DSH optional group notifications complete silently and ACK once across replay and restart', options, async t => {
  const f = await setup(t, { group: true });
  f.hub.message(1, [{ agent_id: agentId, membership_id: membershipId, connector_id: connectorId }]);
  await until(() => f.hub.reports.at(-1)?.last_outcome?.outcome === 'no_public_reply');
  await until(() => f.hub.commands.some(command => command.operation === 'inbox.ack' && command.payload.through_event_cursor === 1));
  const prompts = (await f.frames()).filter(frame => frame.method === 'session/prompt');
  assert.equal(prompts.length, 1);
  assert.match(prompts[0].prompt, /未定向提及你的用户群消息/);
  assert.match(prompts[0].prompt, /静默处理后正常结束/);
  assert.equal(f.store.event(eventId).state, 'completed');
  assert.equal(f.hub.commands.some(command => command.operation === 'messages.send'), false);
  await f.connector.stop();
  const restarted = await createConnector({ config: f.config, hub: f.hub, store: await Store.open(f.store.dir), log });
  try {
    await until(() => f.hub.commands.filter(command => command.operation === 'inbox.ack').length >= 2);
    assert.equal((await f.frames()).filter(frame => frame.method === 'session/prompt').length, 1);
  } finally { await restarted.stop(); }
});

test('DSH skips stale memberships, replacement connectors and malformed ambient snapshots without prompting', options, async t => {
  const f = await setup(t, { group: true });
  for (const [index, recipients] of [
    [{ agent_id: agentId, membership_id: ids[10], connector_id: connectorId }],
    [{ agent_id: agentId, membership_id: membershipId, connector_id: ids[10] }],
    'SYNTHETIC_PRIVATE_MALFORMED',
  ].entries()) {
    const seq = index + 1;
    f.hub.message(seq, recipients);
    await until(() => f.store.event(ids[seq + 3])?.state === 'skipped');
    assert.equal(f.store.event(ids[seq + 3]).reason, 'stale_ambient_recipient');
  }
  await until(() => f.hub.commands.some(command => command.operation === 'inbox.ack' && command.payload.through_event_cursor === 3));
  assert.equal((await f.frames()).some(frame => frame.method === 'session/prompt'), false);
  assert.equal((await readFile(f.store.file, 'utf8')).includes('SYNTHETIC_PRIVATE_MALFORMED'), false);
});

test('DSH preserves directed invitations for mixed recipients, Harness messages and legacy events', options, async t => {
  const f = await setup(t, { group: true });
  for (const [index, recipients] of [
    [{ agent_id: ids[9], membership_id: ids[10], connector_id: ids[11] }],
    [],
    undefined,
  ].entries()) {
    f.hub.messageAuthor = index === 0 ? null : ids[9];
    f.hub.message(index + 1, recipients);
    await until(() => f.store.event(ids[index + 4])?.state === 'completed');
    const prompts = (await f.frames()).filter(frame => frame.method === 'session/prompt');
    assert.match(prompts[index].prompt, /需要你回应的定向消息/);
    assert.doesNotMatch(prompts[index].prompt, /未定向提及/);
  }
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/prompt').length, 3);
});

test('DSH native control approvals preserve a nonzero session context and never select always', options, async t => {
  const f = await setup(t, { permission: true });
  f.hub.workspace = { generation: 1, request_id: ids[10], requested_path: f.work, history_after_event_seq: 0, state: 'pending' };
  await until(() => f.hub.reports.at(-1)?.workspace?.generation === 1);
  f.hub.message(1);
  await until(() => f.store.event(eventId)?.state === 'completed');
  const card = f.hub.commands.find(item => item.operation === 'interactions.create');
  assert.ok(card);
  assert.equal(card.payload.receiver_context.session_generation, 1);
  assert.equal(card.payload.receiver_context.session_request_id, ids[10]);
  assert.equal(card.payload.receiver_context.native_session_ref, 'native-2');
  assert.match(card.key, /^rcv:[0-9a-f-]{36}:dsh-perm-/);
  assert.equal(card.payload.approval_options, undefined);
  assert.equal(JSON.stringify(card).includes('SYNTHETIC_PRIVATE_ARGUMENT'), false);
  const deliveries = f.hub.commands.filter(item => item.operation === 'interactions.delivery');
  assert.deepEqual(deliveries.map(item => item.payload.state), ['received', 'applied']);
  for (const item of deliveries) assert.deepEqual(item.payload.receiver_context, card.payload.receiver_context);
  const response = (await f.frames()).find(item => item.permissionOutcome);
  assert.deepEqual(response.permissionOutcome, { outcome: 'selected', optionId: 'allow-once' });
});

test('DSH binds a project repository to the actual native cwd and persists the private binding before ready', options, async t => {
  const f = await setup(t, { repository: true });
  const frames = await f.frames();
  assert.equal(frames.find(frame => frame.method === 'session/new').cwd, f.second);
  assert.equal(frames.some(frame => frame.method === 'session/prompt'), false);
  assert.equal(f.hub.reports.at(-1).workspace.actual_path, f.second);
  assert.equal((await Store.open(f.store.dir)).binding(projectId).sessionId, 'native-1');
  await assert.rejects(lstat(path.join(f.second, '.harness')), { code: 'ENOENT' });
  assert.equal(f.store.binding(projectId).workspaceReceipt.state, 'ready');
});

test('DSH switches directories and manually restarts exactly once without delivering pre-cutoff messages', options, async t => {
  const f = await setup(t);
  f.hub.workspace = { generation: 1, request_id: ids[10], requested_path: f.second, history_after_event_seq: 1, state: 'pending' };
  await until(() => f.hub.reports.at(-1)?.workspace?.generation === 1);
  f.hub.message(1);
  await until(() => f.store.event(eventId)?.state === 'skipped');
  f.hub.message(2);
  await until(() => f.store.event(ids[5])?.state === 'completed');
  const frames = await f.frames();
  assert.equal(frames.filter(frame => frame.method === 'session/new').length, 2);
  assert.equal(frames.findLast(frame => frame.method === 'session/new').cwd, f.second);
  assert.equal(frames.filter(frame => frame.method === 'session/prompt').length, 1);
  f.hub.workspace = { ...f.hub.workspace, generation: 2, request_id: ids[11], history_after_event_seq: 2 };
  await until(() => f.hub.reports.at(-1)?.workspace?.generation === 2);
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/new').length, 3);
  assert.equal((await f.frames()).some(frame => frame.method === 'session/resume'), false);
});

test('DSH reports busy without cancelling the in-flight turn and blocks subsequent input', options, async t => {
  const f = await setup(t, { delay: 400 });
  f.hub.message();
  await until(async () => (await f.frames()).some(frame => frame.method === 'session/prompt'));
  f.hub.workspace = { generation: 1, request_id: ids[10], requested_path: f.second, history_after_event_seq: 1, state: 'pending' };
  await until(() => f.hub.reports.at(-1)?.workspace?.error_code === 'busy');
  assert.equal((await f.frames()).some(frame => frame.method === 'session/close'), false);
  await until(() => f.store.event(eventId)?.state === 'completed');
  f.hub.message(2);
  await new Promise(resolve => setTimeout(resolve, 120));
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/prompt').length, 1);
  assert.equal(f.hub.reports.at(-1).workspace.state, 'failed');
  await until(() => f.store.event(ids[5])?.state === 'queued');
  f.hub.workspace = { ...f.hub.workspace, generation: 2, request_id: ids[11], history_after_event_seq: 2 };
  await until(() => f.hub.reports.at(-1)?.workspace?.generation === 2);
  await until(() => f.store.event(ids[5])?.state === 'skipped');
  f.hub.message(3);
  await until(() => f.store.event(ids[6])?.state === 'completed');
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/prompt').length, 2);
});

test('DSH detects deletion of a previously bound directory before the next native turn', options, async t => {
  const f = await setup(t);
  await rm(f.work, { recursive: true, force: true });
  f.hub.message();
  await until(() => f.hub.reports.at(-1)?.workspace?.error_code === 'directory_unavailable');
  assert.equal((await f.frames()).some(frame => frame.method === 'session/prompt'), false);
});

test('DSH restarts the receiver by resuming only the persisted matching workspace generation', options, async t => {
  const f = await setup(t);
  await f.connector.stop();
  const resumed = await createConnector({ config: f.config, store: await Store.open(f.store.dir), hub: f.hub, log });
  try {
    assert.equal((await f.frames()).filter(frame => frame.method === 'session/new').length, 1);
    assert.equal((await f.frames()).filter(frame => frame.method === 'session/resume').length, 1);
    assert.equal(f.hub.reports.at(-1).workspace.state, 'ready');
    assert.equal(f.hub.reports.at(-1).workspace.generation, 0);
  } finally { await resumed.stop(); }
});

test('a failed DSH workspace does not restart the shared process repeatedly or prevent a healthy route from resuming', options, async t => {
  const f = await setup(t, { secondProject: true, crashOnce: true });
  assert.equal(f.store.binding(projectId).workspaceReceipt.state, 'failed');
  assert.equal(f.store.binding(ids[12]).workspaceReceipt.state, 'ready');
  f.hub.message(1);
  await until(async () => (await f.frames()).filter(frame => frame.method === 'initialize').length === 2, 6000);
  await until(async () => (await f.frames()).some(frame => frame.method === 'session/resume'));
  f.hub.message(2);
  await until(() => f.store.event(ids[5])?.state === 'completed');
  assert.equal((await f.frames()).filter(frame => frame.method === 'initialize').length, 2);
  assert.equal(f.store.binding(projectId).workspaceReceipt.state, 'failed');
  assert.equal(f.store.binding(ids[12]).workspaceReceipt.state, 'ready');
});

test('a delayed DSH metadata flush never emits an incomplete report for the requested generation', options, async t => {
  const f = await setup(t);
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  const save = f.store.setBinding.bind(f.store);
  let delayed = false;
  f.store.setBinding = async (id, binding) => {
    if (!delayed && binding.workspaceGeneration === 1) { delayed = true; await new Promise(resolve => setTimeout(resolve, 350)); }
    return save(id, binding);
  };
  f.hub.workspace = { generation: 1, request_id: ids[10], requested_path: f.second, history_after_event_seq: 1, state: 'pending' };
  await until(() => f.hub.reports.at(-1)?.workspace?.generation === 1);
  assert.equal(f.hub.reports.at(-1).workspace.state, 'ready');
  assert.equal(f.store.binding(projectId).sessionId, 'native-2');
  assert.equal(f.store.binding(projectId).membershipId, membershipId);
});

test('a DSH busy report rejected by a newer workspace generation refreshes without dropping the membership or starting the stale prompt', options, async t => {
  const f = await setup(t);
  const command = f.hub.command.bind(f.hub);
  let replaced = false;
  f.hub.command = async (id, operation, payload, key) => {
    if (!replaced && operation === 'receivers.report' && payload.activity === 'responding') {
      replaced = true;
      f.hub.workspace = { generation: 1, request_id: ids[10], requested_path: f.second, history_after_event_seq: 1, state: 'pending' };
    }
    return command(id, operation, payload, key);
  };
  f.hub.message();
  await until(() => f.hub.reports.at(-1)?.workspace?.generation === 1);
  assert.equal((await f.frames()).some(frame => frame.method === 'session/prompt'), false);
  assert.equal(f.store.binding(projectId).membershipId, membershipId);
  assert.equal(f.store.event(eventId).state, 'skipped');
});
