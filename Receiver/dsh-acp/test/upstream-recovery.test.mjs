import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, writeFile, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';
import { AcpProcess } from '../src/acp/process.mjs';

const ids = Array.from({ length: 12 }, (_, i) => `10000000-0000-4000-8000-${String(i).padStart(12, '0')}`);
const [projectId, agentId, membershipId, hubId, connectorId, eventId, messageId] = ids;
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const linux = { skip: process.platform !== 'linux' ? 'Synthetic ACP executable and fd3 run in WSL.' : false };

// The real receiver plugin, private fd3, ACP peer and connector all run. Only the
// native model side is synthetic; SOURCE is a single persistent side effect.
const AGENT = `#!${process.execPath}
import { createInterface } from 'node:readline';
import { appendFileSync, readFileSync, writeFileSync } from 'node:fs';
const send = (id,result) => process.stdout.write(JSON.stringify({jsonrpc:'2.0',id,result})+'\\n');
const update = (sessionId,update) => process.stdout.write(JSON.stringify({jsonrpc:'2.0',method:'session/update',params:{sessionId,update}})+'\\n');
const trace = value => appendFileSync(process.env.TRACE,JSON.stringify(value)+'\\n');
const agents = new Map(), listeners = new Map();
if(process.argv.includes('--patch')) {
 const { apply } = await import(process.env.PLUGIN);
 apply({agents, permissionPresets:{names:['workspace-write','danger-full-access']},
   on(event,fn){listeners.set(event,fn)},effect(){}});
}
let sessions=0, prompts=0;
const steps=JSON.parse(process.env.STEPS);
const event=(agent,type,data)=>{agent.session.seq++;listeners.get('session/event')?.(agent.session,{type,seq:agent.session.seq,time:Date.now(),data});};
const input=createInterface({input:process.stdin});
input.on('line',line=>{
 const f=JSON.parse(line),p=f.params;
 if(f.method!=='session/prompt')trace({method:f.method,sessionId:p?.sessionId});
 if(f.method==='initialize')send(f.id,{protocolVersion:1,agentInfo:{name:'deepseek-harness-acp',version:'0.0.1'},agentCapabilities:{mcpCapabilities:{http:true},sessionCapabilities:{resume:{},close:{}}}});
 else if(f.method==='session/new'){
  const id='native-'+(++sessions);const agent={session:{id,seq:0},turn:0};agents.set(id,agent);
  if(process.env.STALE){event(agent,'turn/start',{turn:++agent.turn});event(agent,'turn/end',{turn:agent.turn,reason:{kind:'error',error:{code:'SERVER',status:500}}});}
  send(f.id,{sessionId:id});
 } else if(f.method==='session/resume'||f.method==='session/close')send(f.id,{});
 else if(f.method==='session/prompt'){
  const text=p.prompt[0].text,kind=text.startsWith('上一轮模型服务暂时出错')?'recovery':text.startsWith('继续当前任务清单')?'plan':'source';
  const index=prompts++,agent=agents.get(p.sessionId),step=steps[index]??'ok';
  trace({method:f.method,sessionId:p.sessionId,kind,index});
  if(kind==='source'){let n=0;try{n=Number(readFileSync(process.env.EFFECT,'utf8'))}catch{}writeFileSync(process.env.EFFECT,String(n+1));}
  if(!process.env.STALE)event(agent,'turn/start',{turn:++agent.turn});
  if(step==='noise')process.stdout.write('SYNTHETIC_PROTOCOL_NOISE\\n');
  setTimeout(()=>{
   if(process.env.PLAN&&index===0){
    update(p.sessionId,{sessionUpdate:'tool_call',toolCallId:'todo',kind:'other',title:'todo_write',status:'in_progress',rawInput:{todos:[{content:'Synthetic pending work',status:'in_progress'}]}});
    update(p.sessionId,{sessionUpdate:'tool_call_update',toolCallId:'todo',status:'completed'});
   }
   if(!['ok','slow','noise'].includes(step)){
    if(!process.env.STALE)event(agent,'turn/end',{turn:agent.turn,reason:{kind:'error',error:{code:step,status:step==='SERVER'?500:undefined,message:'SYNTHETIC_PRIVATE'}}});
    process.stdout.write(JSON.stringify({jsonrpc:'2.0',id:f.id,error:{code:-32603,message:'SYNTHETIC_PRIVATE'}})+'\\n');
   }else{event(agent,'turn/end',{turn:agent.turn,reason:{kind:'completed'}});send(f.id,{stopReason:'end_turn'});}
  },step==='slow'?1000:25);
 }
});
input.on('close',()=>process.exit(0));
`;

async function setup(t, { steps = ['SERVER', 'STREAM_CLOSED', 'ok'], accelerate = true, stale = false, plan = false, runtime = false } = {}) {
  const root = await mkdtemp(path.join(tmpdir(), 'dsh-upstream-recovery-'));
  const executable = path.join(root, 'agent.mjs');
  await writeFile(executable, AGENT, { mode: 0o700 });
  await writeFile(path.join(root, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh', version: '0.2.1-rc.2' }));
  const state = { events: 0, visible: true, membership: membershipId, reports: [], logs: [], controls: [], offset: 0, outputReads: 0,
    workspace: { generation: 0, request_id: null, requested_path: null, history_after_event_seq: 0, state: 'pending' } };
  const realPerformanceNow = performance.now.bind(performance);
  t.mock.method(performance, 'now', () => realPerformanceNow() + state.offset);
  const record = (event, fields) => {
    state.logs.push([event, fields]);
    if (accelerate && event === 'upstream-recovery-wait') setTimeout(() => { state.offset += fields.delayMs; }, 80);
  };
  const log = { info: record, warn: record, error: record };
  const project = { project_id: projectId, name: 'Synthetic', conversation_kind: 'group' };
  const hub = {
    async loadContractVersion() { return '1.0'; },
    async meta() { return { hub_instance_id: hubId, entries: { receiver_work: true, receiver_workspaces: true,
      session_permission_modes: true, receiver_turn_controls: true, receiver_upstream_errors: true,
      ...(runtime ? { receiver_runtime: true, receiver_runtime_v2: true } : {}) } }; },
    async get(route, query = {}, options = {}) {
      if (route === '/api/v1/projects') return { projects: state.visible ? [project] : [] };
      if (route.endsWith('/members')) return { members: [{ membership_id: state.membership }] };
      if (route.endsWith('/participation/context')) return { project, membership_id: state.membership, agent_id: agentId,
        connector_id: connectorId, context_version: '1', permissions: ['messages.send'], workspace: structuredClone(state.workspace) };
      if (route.endsWith('/inbox')) return { items: [eventId, ids[7]].slice(0, state.events).map((id, index) => ({ event_id: id, event_seq: index + 1,
        event_type: 'message.created', entity_id: index ? id : messageId,
        payload: JSON.stringify({ message_id: index ? id : messageId, author_agent_id: null }) })).filter(item => item.event_seq > (query.after ?? 0)) };
      if (route.includes('/messages/')) return { message_id: route.split('/').at(-1), author_agent_id: null, body: 'SYNTHETIC_REQUEST', kind: 'text' };
      if (route.includes('/actions/')) {
        state.outputReads += 1;
        if (state.outputReader) return await state.outputReader(options, state.outputReads);
        return { items: [{ counts_as_reply: true }] };
      }
      if (route.endsWith('/snapshot')) return { event_cursor: 2 };
      throw new Error('Unexpected synthetic route ' + route);
    },
    async command(_id, operation, body) {
      if (operation === 'receivers.report') state.reports.push(structuredClone(body));
      return { data: {} };
    },
    async post(route, body) {
      if (route.endsWith('/receiver-turn-controls/sync')) {
        state.controls.push(structuredClone(body));
        return { stop_request: body.receipt ? null : state.stopRequest ?? null };
      }
      return { accepted: true, revision: body.revision };
    },
  };
  const config = { hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' }, stateDir: path.join(root, 'state'),
    dsh: { executable, profile: 'acp', home: path.join(root, 'home'), workspace: root, apiKeyEnv: 'SYNTHETIC_KEY',
      extraEnv: { SYNTHETIC_KEY: 'SYNTHETIC', PLUGIN: new URL('../src/acp/extension-inventory.mjs', import.meta.url).href,
        TRACE: path.join(root, 'trace'), EFFECT: path.join(root, 'effect'), STEPS: JSON.stringify(steps),
        ...(stale ? { STALE: '1' } : {}), ...(plan ? { PLAN: '1' } : {}) }, guard: 'off', guardTags: [] },
    poll: { inboxMs: 25, discoveryMs: 40, backoffMs: [1], promptTimeoutMs: 5000, permissionTimeoutMs: 2000 } };
  const store = await Store.open(config.stateDir);
  const connector = await createConnector({ config, store, log, hub });
  t.after(async () => { await connector.stop(); await rm(root, { recursive: true, force: true }); });
  const frames = async () => (await readFile(path.join(root, 'trace'), 'utf8')).trim().split('\n').filter(Boolean).map(JSON.parse);
  const until = async predicate => {
    const deadline = Date.now() + 6000;
    while (!await predicate()) { if (Date.now() > deadline) throw new Error('Synthetic condition timeout: ' + JSON.stringify(state.logs.slice(-8))); await sleep(15); }
  };
  return { root, config, connector, state, store, frames, until, prompts: async () => (await frames()).filter(frame => frame.method === 'session/prompt') };
}

test('DSH upstream recovery keeps the native session, event and execution after side effects', linux, async t => {
  const f = await setup(t);
  f.state.events = 1;
  await f.until(() => f.store.event(eventId)?.state === 'completed');
  assert.deepEqual((await f.prompts()).map(frame => frame.kind), ['source', 'recovery', 'recovery']);
  assert.equal(new Set((await f.prompts()).map(frame => frame.sessionId)).size, 1);
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/new').length, 1);
  assert.equal(await readFile(path.join(f.root, 'effect'), 'utf8'), '1');
  const waits = f.state.logs.filter(([event]) => event === 'upstream-recovery-wait').map(([, fields]) => fields);
  assert.deepEqual(waits.map(wait => wait.delayMs), [5000, 10000]);
  assert.ok(waits.every(wait => wait.eventId === eventId));
  assert.ok(f.state.reports.some(report => report.activity === 'responding' && report.error?.code === 'agent_upstream_unavailable'));
  await f.until(() => f.state.reports.at(-1)?.error === null);
  assert.equal(f.state.reports.at(-1).error, null);
  const active = f.state.reports.filter(report => report.active_turn).map(report => report.active_turn);
  assert.equal(new Set(active.map(turn => turn.execution_id)).size, 1);
  assert.equal(new Set(active.map(turn => turn.action_id)).size, 1);
});

test('DSH generic RPC errors and stale failure metadata do not authorize recovery', linux, async t => {
  for (const options of [{ steps: ['UNKNOWN'] }, { steps: ['SERVER'], stale: true }]) {
    const f = await setup(t, options);
    f.state.events = 1;
    await f.until(() => f.store.event(eventId)?.state === 'failed');
    assert.equal((await f.prompts()).length, 1);
    assert.ok(!f.state.logs.some(([event]) => event === 'upstream-recovery-wait'));
  }
});

test('DSH stopping the failed execution during backoff cancels every later recovery input', linux, async t => {
  const f = await setup(t, { accelerate: false });
  f.state.events = 1;
  await f.until(() => f.state.logs.some(([event]) => event === 'upstream-recovery-wait'));
  await f.connector.heartbeat();
  const report = f.state.reports.at(-1), active = report.active_turn;
  assert.ok(active?.execution_id);
  f.state.stopRequest = { request_id: ids[9], membership_id: membershipId, receiver_instance_id: report.receiver_instance_id,
    generation: 0, execution_id: active.execution_id, action_id: active.action_id, state: 'requested' };
  await f.connector.syncTurnControls();
  await f.until(() => f.store.event(eventId)?.state === 'unknown');
  f.state.offset += 100000;
  await sleep(250);
  assert.equal((await f.prompts()).length, 1);
  assert.ok(f.state.controls.some(body => body.receipt?.state === 'interrupted'));
});

test('DSH route removal during backoff does not recreate a session or replay the input', linux, async t => {
  const f = await setup(t, { accelerate: false });
  f.state.events = 1;
  await f.until(() => f.state.logs.some(([event]) => event === 'upstream-recovery-wait'));
  f.state.visible = false;
  await f.until(() => f.state.logs.some(([event]) => event === 'project-revoked'));
  f.state.offset += 100000;
  await sleep(300);
  assert.equal((await f.prompts()).length, 1);
  assert.equal((await f.frames()).filter(frame => frame.method === 'session/new').length, 1);
  assert.notEqual(f.store.event(eventId)?.state, 'queued');
});

test('DSH a failed plan followup recovers without resubmitting the successful source', linux, async t => {
  const f = await setup(t, { steps: ['ok', 'SERVER', 'ok'], plan: true });
  f.state.events = 1;
  await f.until(() => f.store.event(eventId)?.state === 'completed');
  assert.deepEqual((await f.prompts()).map(frame => frame.kind), ['source', 'plan', 'recovery']);
  assert.equal(await readFile(path.join(f.root, 'effect'), 'utf8'), '1');
});

test('DSH stop arriving while the failed prompt metadata is being read prevents recovery', linux, async t => {
  const readFailure = AcpProcess.prototype.turnFailure;
  let release, reading = false;
  const gate = new Promise(resolve => { release = resolve; });
  t.mock.method(AcpProcess.prototype, 'turnFailure', async function (sessionId) {
    const result = await readFailure.call(this, sessionId);
    if (result?.code === 'SERVER' && !reading) { reading = true; await gate; }
    return result;
  });
  const f = await setup(t);
  try {
    f.state.events = 1;
    await f.until(() => reading);
    await f.connector.heartbeat();
    const report = f.state.reports.at(-1), active = report.active_turn;
    assert.ok(active?.execution_id);
    f.state.stopRequest = { request_id: ids[9], membership_id: membershipId, receiver_instance_id: report.receiver_instance_id,
      generation: 0, execution_id: active.execution_id, action_id: active.action_id, state: 'requested' };
    await f.connector.syncTurnControls();
    release();
    await f.until(() => f.store.event(eventId)?.state === 'unknown');
    assert.equal((await f.prompts()).length, 1);
    assert.ok(!f.state.logs.some(([event]) => event === 'upstream-recovery-wait'));
    assert.ok(f.state.controls.some(body => body.receipt?.state === 'interrupted'));
  } finally { release(); }
});

test('DSH replacing the workspace during error classification never queues the submitted source again', linux, async t => {
  const readFailure = AcpProcess.prototype.turnFailure;
  let release, reading = false;
  const gate = new Promise(resolve => { release = resolve; });
  t.mock.method(AcpProcess.prototype, 'turnFailure', async function (sessionId) {
    const result = await readFailure.call(this, sessionId);
    if (result?.code === 'SERVER' && !reading) { reading = true; await gate; }
    return result;
  });
  const f = await setup(t);
  try {
    f.state.events = 1;
    await f.until(() => reading);
    f.state.workspace = { ...f.state.workspace, generation: 1, request_id: ids[10], requested_path: f.root, session_mode: 'fresh' };
    await f.until(() => f.state.reports.some(report => report.workspace?.generation === 1));
    release();
    await f.until(() => f.store.event(eventId)?.state === 'unknown');
    f.state.offset += 100000;
    await sleep(200);
    assert.equal((await f.prompts()).length, 1);
    assert.ok(!f.state.logs.some(([event]) => event === 'upstream-recovery-wait'));
    assert.equal(await readFile(path.join(f.root, 'effect'), 'utf8'), '1');
  } finally { release(); }
});

test('DSH membership replacement cannot requeue a source already submitted before a model failure', linux, async t => {
  for (const boundary of ['backoff', 'metadata-query']) {
    const readFailure = AcpProcess.prototype.turnFailure;
    let release, reading = false;
    const gate = new Promise(resolve => { release = resolve; });
    const mock = t.mock.method(AcpProcess.prototype, 'turnFailure', async function (sessionId) {
      const result = await readFailure.call(this, sessionId);
      if (boundary === 'metadata-query' && result?.code === 'SERVER' && !reading) { reading = true; await gate; }
      return result;
    });
    const f = await setup(t, { accelerate: false });
    try {
      f.state.events = 1;
      await f.until(() => boundary === 'metadata-query' ? reading
        : f.state.logs.some(([event]) => event === 'upstream-recovery-wait'));
      f.state.membership = ids[11];
      await f.until(() => f.store.binding(projectId)?.membershipId === ids[11]);
      assert.notEqual(f.store.event(eventId)?.state, 'queued', boundary + ': replacement requeued the submitted source');
      release();
      f.state.offset += 100000;
      await f.until(() => f.store.event(eventId)?.state === 'unknown');
      await sleep(300);
      assert.equal((await f.prompts()).length, 1, boundary + ': a new session received an already submitted source');
      assert.equal(await readFile(path.join(f.root, 'effect'), 'utf8'), '1', boundary);
      assert.notEqual(f.store.event(eventId)?.state, 'queued', boundary);
    } finally { release(); mock.mock.restore(); }
  }
});

const transientOutputError = () => Object.assign(new Error('Synthetic output query unavailable'), { code: 'NETWORK', retryable: true });
const hangingOutputs = state => ({ signal }) => new Promise((resolve, reject) => {
  state.outputQueryStarted = true;
  const abort = () => {
    state.outputQueryAborted = true;
    reject(Object.assign(new Error('Synthetic query cancelled'), { code: 'REQUEST_CANCELLED', retryable: false }));
  };
  if (signal?.aborted) abort();
  else signal?.addEventListener('abort', abort, { once: true });
});

test('DSH retries output reconciliation without resubmitting a completed native turn', linux, async t => {
  const f = await setup(t, { steps: ['ok'], runtime: true });
  f.state.outputReader = async (_options, reads) => {
    if (reads === 1) throw transientOutputError();
    return { items: [{ counts_as_reply: true }] };
  };
  f.state.events = 1;
  await f.until(() => f.store.event(eventId)?.state === 'completed');
  await f.connector.heartbeat();
  assert.equal(f.state.outputReads, 2);
  assert.equal((await f.prompts()).length, 1);
  assert.equal(await readFile(path.join(f.root, 'effect'), 'utf8'), '1');
  assert.equal(f.store.event(eventId).nativeInputSubmitted, true);
  assert.equal(f.state.reports.at(-1).runtime?.turn?.outcome, 'completed');
  assert.equal(f.state.reports.at(-1).error, null);
  assert.ok(f.state.logs.some(([event]) => event === 'action-outputs-retry'));
  assert.ok(!f.state.logs.some(([event]) => event === 'upstream-recovery-wait'));
});

test('DSH stopping output reconciliation aborts the read promptly and never starts another native turn', linux, async t => {
  const f = await setup(t, { steps: ['ok'] });
  f.state.outputReader = hangingOutputs(f.state);
  f.state.events = 1;
  await f.until(() => f.state.outputQueryStarted);
  await f.connector.heartbeat();
  const report = f.state.reports.at(-1), active = report.active_turn;
  assert.ok(active?.execution_id);
  f.state.stopRequest = { request_id: ids[9], membership_id: membershipId, receiver_instance_id: report.receiver_instance_id,
    generation: 0, execution_id: active.execution_id, action_id: active.action_id, state: 'requested' };
  const started = Date.now();
  await f.connector.syncTurnControls();
  await f.until(() => f.store.event(eventId)?.state === 'unknown');
  assert.ok(Date.now() - started < 2000, 'stopping must interrupt a pending Hub read');
  assert.equal(f.state.outputQueryAborted, true);
  assert.equal((await f.prompts()).length, 1);
  assert.equal(await readFile(path.join(f.root, 'effect'), 'utf8'), '1');
});

test('DSH membership replacement during output reconciliation never replays the completed input', linux, async t => {
  const f = await setup(t, { steps: ['ok'] });
  f.state.outputReader = hangingOutputs(f.state);
  f.state.events = 1;
  await f.until(() => f.state.outputQueryStarted);
  assert.equal(f.store.event(eventId).nativeInputSubmitted, true);
  f.state.membership = ids[11];
  await f.until(() => f.store.binding(projectId)?.membershipId === ids[11]);
  await f.until(() => f.state.outputQueryAborted);
  await f.until(() => f.store.event(eventId)?.state === 'unknown');
  await sleep(200);
  assert.equal((await f.prompts()).length, 1);
  assert.equal(await readFile(path.join(f.root, 'effect'), 'utf8'), '1');
  assert.equal(f.store.nextQueued(projectId), null);
});

test('DSH a permanent output query error preserves the successful native runtime outcome', linux, async t => {
  const f = await setup(t, { steps: ['ok'], runtime: true });
  f.state.outputReader = async () => { throw Object.assign(new Error('Synthetic forbidden read'), { status: 403, code: 'FORBIDDEN', retryable: false }); };
  f.state.events = 1;
  await f.until(() => f.store.event(eventId)?.state === 'failed');
  await f.until(() => f.state.reports.at(-1)?.error?.code === 'internal');
  assert.equal(f.state.outputReads, 1);
  assert.equal(f.state.reports.at(-1).runtime?.turn?.outcome, 'completed');
  assert.equal(f.store.event(eventId).nativeInputSubmitted, true);
  assert.equal((await f.prompts()).length, 1);
  assert.ok(!f.state.logs.some(([event]) => event === 'upstream-recovery-wait'));
});

test('DSH a new native turn clears the previous internal error while still running', linux, async t => {
  const f = await setup(t, { steps: ['UNKNOWN', 'slow'] });
  f.state.events = 1;
  await f.until(() => f.store.event(eventId)?.state === 'failed');
  await f.until(() => f.state.reports.at(-1)?.error?.code === 'internal');
  assert.equal(f.state.reports.at(-1).error?.code, 'internal');
  f.state.events = 2;
  await f.until(async () => (await f.prompts()).length === 2);
  await f.until(() => f.state.reports.at(-1)?.activity === 'responding' && f.state.reports.at(-1)?.error === null);
  assert.equal(f.store.event(ids[7]).state, 'in_flight');
  assert.equal(f.state.reports.at(-1).activity, 'responding');
  assert.equal(f.state.reports.at(-1).error, null);
  await f.until(() => f.store.event(ids[7])?.state === 'completed');
});

test('DSH successful completion preserves a protocol error raised during the current turn', linux, async t => {
  const f = await setup(t, { steps: ['noise'] });
  f.state.events = 1;
  await f.until(() => f.store.event(eventId)?.state === 'completed');
  await f.until(() => f.state.reports.at(-1)?.error?.code === 'protocol_violation');
  assert.equal(f.state.reports.at(-1).error?.code, 'protocol_violation');
  assert.equal((await f.prompts()).length, 1);
});
