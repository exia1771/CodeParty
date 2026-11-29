import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';

const ids = Array.from({ length: 20 }, (_, index) => `10000000-0000-4000-8000-${String(index).padStart(12, '0')}`);
const [projectId, membershipId, agentId, connectorId, hubId] = ids;
async function until(predicate, ms = 7000) {
  const deadline = Date.now() + ms;
  while (!await predicate()) {
    if (Date.now() > deadline) throw new Error('Fixed fixture deadline exceeded');
    await new Promise(resolve => setTimeout(resolve, 10));
  }
}

const native = `#!${process.execPath}
import { createInterface } from 'node:readline';
import { appendFileSync } from 'node:fs';
const input = createInterface({input:process.stdin});
const emit = frame => process.stdout.write(JSON.stringify({jsonrpc:'2.0',...frame})+'\\n');
const trace = value => appendFileSync(process.env.FIXTURE_TRACE,JSON.stringify(value)+'\\n');
const mode=process.env.FIXTURE_MODE;
let round=0,prompt=null,received=0,total=0;
function permission(index) {
  const callId=mode==='oldcall' ? 'fixed-reused-call' : round+'-call-'+index;
  const args={description:'Fixed synthetic command',command:'printf FIXED_STEP_'+index,workdir:process.cwd()};
  if(mode==='unknown') args.extra_permissions={unverified:true};
  if(mode==='secret') args.command='printf '+process.env.FIXTURE_MODEL_KEY;
  if(mode==='inherited-secret') args.command='printf '+process.env.FIXTURE_INHERITED_TOKEN;
  emit({method:'session/update',params:{sessionId:'native-fixture',update:{sessionUpdate:'tool_call',toolCallId:callId,title:'bash',kind:'other',status:'in_progress',rawInput:args}}});
  const frame={id:round+'-rpc-'+index,method:'session/request_permission',params:{sessionId:'native-fixture',toolCall:{toolCallId:callId},options:[{optionId:'EXACT_ALLOW_ONCE',kind:'allow_once',name:'Allow once'},{optionId:'EXACT_REJECT_ONCE',kind:'reject_once',name:'Reject once'}]}};
  emit(frame);
  if(mode==='duplicate') emit(frame);
}
input.on('line',line=>{
 const frame=JSON.parse(line);
 if(!frame.method) {
   trace({round,rpc:frame.id,outcome:frame.result?.outcome});
   if(String(frame.id).includes('late')) return;
   received++;
   if(received===total) {
     const result={jsonrpc:'2.0',id:prompt,result:{stopReason:'end_turn'}};
     if(mode==='after-end') {
       const tool={jsonrpc:'2.0',method:'session/update',params:{sessionId:'native-fixture',update:{sessionUpdate:'tool_call',toolCallId:round+'-late-call',title:'bash',kind:'other',rawInput:{description:'Fixed late command',command:'printf FIXED_LATE',workdir:process.cwd()}}}};
       const late={jsonrpc:'2.0',id:round+'-late-rpc',method:'session/request_permission',params:{sessionId:'native-fixture',toolCall:{toolCallId:round+'-late-call'},options:[{optionId:'EXACT_ALLOW_ONCE',kind:'allow_once'},{optionId:'EXACT_REJECT_ONCE',kind:'reject_once'}]}};
       process.stdout.write([result,tool,late].map(JSON.stringify).join('\\n')+'\\n');
     } else emit(result);
     prompt=null;
   } else if(mode==='sequential') permission(received);
   return;
 }
 if(frame.method==='initialize') emit({id:frame.id,result:{protocolVersion:1,agentInfo:{name:'deepseek-harness-acp',version:'0.0.1'},agentCapabilities:{mcpCapabilities:{http:true},sessionCapabilities:{resume:{},close:{}}}}});
 else if(frame.method==='session/new') emit({id:frame.id,result:{sessionId:'native-fixture'}});
 else if(frame.method==='session/close'||frame.method==='session/resume') emit({id:frame.id,result:{}});
 else if(frame.method==='session/prompt') {
   round++;prompt=frame.id;received=0;total=['sequential','parallel'].includes(mode)?10:1;
   trace({round,prompt:true});
   if(mode==='sequential') permission(0);
   else for(let index=0;index<total;index++) permission(index);
 }
});
input.on('close',()=>process.exit(0));
`;

async function setup(t, mode, { operationEntry = true, knownVersion = true, useFailure = false, delayOutputs = 0, deferUse = false } = {}) {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-operation-connector-'));
  const traceFile = path.join(dir, 'trace.jsonl');
  const executable = path.join(dir, 'native.mjs');
  await mkdir(path.join(dir, 'work'));
  await writeFile(executable, native, { mode: 0o700 });
  await writeFile(path.join(dir, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh', version: knownVersion ? '0.2.1-rc.2' : 'unknown' }));
  const commands = [], logs = [], cards = new Map();
  const events = [];
  let acknowledgedThrough = 0;
  let releaseUse;
  const useGate = deferUse ? new Promise(resolve => { releaseUse = resolve; }) : Promise.resolve();
  const project = { project_id: projectId, name: 'Fixed fixture', conversation_kind: 'direct', repository: null };
  const workspace = { generation: 0, request_id: null, requested_path: null, history_after_event_seq: 0, state: 'pending' };
  const hub = {
    async loadContractVersion() {},
    async meta() { return { hub_instance_id: hubId, entries: { receiver_workspaces: true, interaction_approval_scopes: true,
      interaction_operation_approvals: operationEntry } }; },
    async get(url, query = {}) {
      if (url === '/api/v1/projects') return { projects: [project] };
      if (url.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (url.endsWith('/participation/context')) return { project, membership_id: membershipId, agent_id: agentId,
        connector_id: connectorId, context_version: 'fixed', permissions: ['messages.send', 'runs.execute'], workspace };
      if (url.endsWith('/snapshot')) return { event_cursor: 100 };
      if (url.endsWith('/inbox')) return { items: events.filter(item => item.event_seq > (query.after ?? 0)) };
      if (url.includes('/messages/')) return { message_id: ids[10], body: 'Fixed image generation input', author_agent_id: null, kind: 'text' };
      if (url.includes('/actions/')) { if (delayOutputs) await new Promise(resolve => setTimeout(resolve, delayOutputs)); return { items: [] }; }
      if (url.includes('/interactions/')) {
        const card = cards.get(url.split('/').at(-1));
        return { state: 'answered', response: { decision: 'approve', approval_option_id: card.approval_options?.[0]?.option_id ?? null } };
      }
      throw new Error('Unexpected fixed fixture route');
    },
    async command(id, operation, payload) {
      commands.push({ operation, payload: structuredClone(payload) });
      if (operation === 'inbox.ack') acknowledgedThrough = Math.max(acknowledgedThrough, payload.through_event_cursor);
      if (['interactions.create', 'interactions.approval_use', 'interactions.approval_finish'].includes(operation) && payload.operation_context) {
        const source = events.find(item => item.event_id === payload.operation_context.source_event_id);
        assert.ok(source.event_seq > acknowledgedThrough, 'operation source must not be acknowledged until Finish');
        assert.equal(store.event(source.event_id).state, 'in_flight');
      }
      if (operation === 'interactions.create') {
        const interaction_id = ids[6 + cards.size]; cards.set(interaction_id, payload);
        return { data: { interaction_id } };
      }
      if (operation === 'interactions.approval_use') {
        await useGate;
        if (useFailure) throw Object.assign(new Error('FIXED_REVOKED'), { code: 'INVALID_TRANSITION', status: 422 });
        return { data: { operation: { ...payload.operation_context, state: 'active' } } };
      }
      return { data: {} };
    },
  };
  const config = {
    hub: { baseUrl: 'http://fixture.invalid', token: 'FIXTURE_HUB_CREDENTIAL_VALUE' },
    dsh: { executable, profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'work'),
      apiKeyEnv: 'FIXTURE_MODEL_KEY', extraEnv: { FIXTURE_MODEL_KEY: 'FIXTURE_MODEL_CREDENTIAL_VALUE', FIXTURE_TRACE: traceFile, FIXTURE_MODE: mode }, guard: 'off', guardTags: [] },
    poll: { inboxMs: 20, discoveryMs: 1000, backoffMs: [1], promptTimeoutMs: 4000, permissionTimeoutMs: 500 },
    stateDir: path.join(dir, 'state'),
  };
  const store = await Store.open(config.stateDir);
  const log = Object.fromEntries(['info', 'warn', 'error'].map(level => [level, (event, fields) => logs.push({ event, fields })]));
  const connector = await createConnector({ config, hub, store, log });
  t.after(async () => { releaseUse?.(); await connector.stop(); await rm(dir, { recursive: true, force: true }); });
  const trace = async () => (await readFile(traceFile, 'utf8').catch(() => '')).trim().split('\n').filter(Boolean).map(JSON.parse);
  const push = seq => events.push({ event_id: ids[10 + seq], event_seq: seq, event_type: 'message.created', entity_id: ids[10],
    payload: JSON.stringify({ message_id: ids[10], author_agent_id: null }), acknowledged_at: null });
  const done = seq => until(() => store.event(ids[10 + seq])?.state === 'completed');
  return { commands, logs, cards, trace, push, done, store, connector, releaseUse };
}

for (const mode of ['sequential', 'parallel']) test(`DSH ${mode} ten commands share one operation card and Finish precedes ack`, async t => {
  const state = await setup(t, mode);
  state.push(1); await state.done(1);
  assert.equal(state.cards.size, 1);
  assert.ok(state.commands.find(item => item.operation === 'interactions.create').payload.body.startsWith('Fixed synthetic command\n\n'));
  assert.equal(state.commands.filter(item => item.operation === 'interactions.approval_use').length, 10);
  const replies = (await state.trace()).filter(item => item.rpc);
  assert.equal(replies.length, 10);
  assert.ok(replies.every(item => item.outcome.optionId === 'EXACT_ALLOW_ONCE'));
  await until(() => state.commands.some(item => item.operation === 'inbox.ack' && item.payload.through_event_cursor >= 1));
  // Event completion is visible before the asynchronous Finish/ACK sequence.
  // Inspect both indices only once ACK has arrived, preserving the ordering check.
  const finish = state.commands.findIndex(item => item.operation === 'interactions.approval_finish');
  const ack = state.commands.findIndex(item => item.operation === 'inbox.ack' && item.payload.through_event_cursor >= 1);
  assert.ok(finish >= 0 && finish < ack, JSON.stringify(state.commands.map(item => [item.operation, item.payload.through_event_cursor])));
  assert.equal(state.commands[finish].payload.state, 'completed');
});

test('a new source creates a new operation even in the same native session', async t => {
  const state = await setup(t, 'parallel');
  state.push(1); state.push(2); await state.done(2);
  assert.equal(state.cards.size, 2);
  const contexts = [...state.cards.values()].map(card => card.operation_context);
  assert.notEqual(contexts[0].operation_id, contexts[1].operation_id);
  assert.notEqual(contexts[0].source_event_id, contexts[1].source_event_id);
  const firstFinish = state.commands.findIndex(item => item.operation === 'interactions.approval_finish');
  const secondCreate = state.commands.findIndex(item => item.operation === 'interactions.create' && item.payload.operation_context?.source_event_id === contexts[1].source_event_id);
  assert.ok(firstFinish >= 0 && firstFinish < secondCreate, 'the next input cannot start its approval before the old operation finishes');
});

test('late RPC in the exact same chunk after prompt completion cannot borrow approval during outputs settling', async t => {
  const state = await setup(t, 'after-end', { delayOutputs: 150 });
  state.push(1); await state.done(1);
  const replies = (await state.trace()).filter(item => item.rpc);
  assert.equal(replies.length, 2);
  assert.equal(replies.find(item => item.rpc.includes('late')).outcome.outcome, 'cancelled');
  assert.equal(state.cards.size, 1);
  assert.equal(state.commands.filter(item => item.operation === 'interactions.approval_use').length, 1);
});

test('a previous prompt call id replayed during the next prompt is cancelled without a card', async t => {
  const state = await setup(t, 'oldcall');
  state.push(1); await state.done(1); state.push(2); await state.done(2);
  const replies = (await state.trace()).filter(item => item.rpc);
  assert.equal(replies[0].outcome.optionId, 'EXACT_ALLOW_ONCE');
  assert.equal(replies[1].outcome.outcome, 'cancelled');
  assert.equal(state.cards.size, 1);
});

test('duplicate native RPC frames receive only one selected response', async t => {
  const state = await setup(t, 'duplicate');
  state.push(1); await state.done(1);
  assert.equal((await state.trace()).filter(item => item.rpc).length, 1);
  assert.equal(state.commands.filter(item => item.operation === 'interactions.approval_use').length, 1);
});

test('Use denial cancels native approval and still closes the operation', async t => {
  const state = await setup(t, 'parallel', { useFailure: true });
  state.push(1); await state.done(1);
  assert.equal(state.cards.size, 1);
  assert.ok((await state.trace()).filter(item => item.rpc).every(item => item.outcome.outcome === 'cancelled'));
  assert.equal(state.commands.filter(item => item.operation === 'interactions.approval_finish').length, 1);
});

for (const [mode, options] of [['unknown', {}], ['secret', {}], ['duplicate', { knownVersion: false }], ['duplicate', { operationEntry: false }]])
  test(`unknown schema/version or older Hub retains once without operation: ${mode} ${JSON.stringify(options)}`, async t => {
    const state = await setup(t, mode, options);
    state.push(1); await state.done(1);
    const card = [...state.cards.values()][0];
    assert.equal(card.operation_context, undefined);
    assert.equal(card.approval_options, undefined);
    assert.equal(state.commands.filter(item => item.operation.startsWith('interactions.approval_')).length, 0);
    assert.equal((await state.trace()).find(item => item.rpc).outcome.optionId, 'EXACT_ALLOW_ONCE');
    assert.ok(!JSON.stringify([...state.cards.values()]).includes('FIXTURE_MODEL_CREDENTIAL_VALUE'));
    assert.ok(!JSON.stringify(state.logs).includes('FIXTURE_MODEL_CREDENTIAL_VALUE'));
  });

test('inherited environment secret literals are excluded from command cards', async t => {
  const previous = process.env.FIXTURE_INHERITED_TOKEN;
  process.env.FIXTURE_INHERITED_TOKEN = 'FIXTURE_OTHER_SERVICE_CREDENTIAL';
  t.after(() => { if (previous === undefined) delete process.env.FIXTURE_INHERITED_TOKEN; else process.env.FIXTURE_INHERITED_TOKEN = previous; });
  const state = await setup(t, 'inherited-secret');
  state.push(1); await state.done(1);
  const card = [...state.cards.values()][0];
  assert.equal(card.operation_context, undefined);
  assert.ok(!JSON.stringify(card).includes('FIXTURE_OTHER_SERVICE_CREDENTIAL'));
  assert.ok(!JSON.stringify(state.logs).includes('FIXTURE_OTHER_SERVICE_CREDENTIAL'));
});

test('stop cancels native waiters and awaits operation Finish before releasing the lease', async t => {
  const state = await setup(t, 'hold-use', { deferUse: true });
  state.push(1);
  await until(() => state.commands.some(item => item.operation === 'interactions.approval_use'));
  const stopping = state.connector.stop();
  await new Promise(resolve => setTimeout(resolve, 20));
  assert.equal(state.commands.some(item => item.operation === 'receivers.release'), false);
  state.releaseUse();
  await stopping;
  const finish = state.commands.findIndex(item => item.operation === 'interactions.approval_finish');
  const release = state.commands.findIndex(item => item.operation === 'receivers.release');
  assert.ok(finish >= 0 && finish < release);
  assert.equal(state.commands[finish].payload.state, 'cancelled');
  assert.equal((await state.trace()).find(item => item.rpc).outcome.outcome, 'cancelled');
});
