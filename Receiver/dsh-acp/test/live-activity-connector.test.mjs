import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, writeFile, readFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import { Store } from '../src/store.mjs';

const id = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const projectId = id(1), membershipId = id(2), agentId = id(3), connectorId = id(4), eventId = id(5);
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const items = snapshot => (snapshot?.steps ?? []).flatMap(s => s.items).concat(snapshot?.unplanned_activity?.items ?? []);

const fixture = `
import { createInterface } from 'node:readline';
import { Socket } from 'node:net';
const socket = new Socket({fd:3,readable:true,writable:true});
let token, revision=0;
const out = value => process.stdout.write(JSON.stringify({jsonrpc:'2.0',...value})+'\\n');
const update = value => out({method:'session/update',params:{sessionId:'synthetic',update:value}});
const live = (value, stale=false) => out({method:'_harnesshub/activity',params:{event:'activity',sessionId:'synthetic',
 token:stale?'00000000-0000-4000-8000-000000000099':token,update:{attemptId:'synthetic:1',revision:++revision,...value}}});
createInterface({input:socket}).on('line',line=>{
 const q=JSON.parse(line); if(q.operation==='activity_subscribe') token=q.token;
 const result=q.operation==='activity_subscribe'?{live_activity:process.env.UNSUPPORTED!=='1'}:
 q.operation==='turn_failure'?{sessionId:'synthetic',cursor:0,turn:null,seq:null,time:null,code:null,status:null}:{};
 socket.write(JSON.stringify({id:q.id,result})+'\\n');
});
createInterface({input:process.stdin}).on('line',line=>{
 const q=JSON.parse(line), reply=result=>out({id:q.id,result});
 if(q.method==='initialize') reply({protocolVersion:1,agentInfo:{name:'deepseek-harness-acp',version:'0.0.1'},agentCapabilities:{mcpCapabilities:{http:true}}});
 else if(q.method==='session/new') reply({sessionId:'synthetic'});
 else if(q.method==='session/close') reply({});
 else if(q.method==='session/prompt') {
  update({sessionUpdate:'plan',entries:[{content:'Synthetic step',status:'in_progress'}]});
  setTimeout(()=>live({type:'start',turn:1,step:1}),30);
  setTimeout(()=>live({type:'delta',phase:'reasoning',text:'SYNTHETIC_LIVE_REASONING'}),80);
  setTimeout(()=>live({type:'delta',phase:'reasoning',text:'STALE_PRIVATE'},true),120);
  setTimeout(()=>live({type:'delta',phase:'reasoning',text:' continues'}),1200);
  setTimeout(()=>{
   live({type:'end',outcome:'committed',eventType:'assistant/message',text:'SYNTHETIC_LIVE_REASONING continues'});
   update({sessionUpdate:'agent_thought_chunk',content:{type:'text',text:'SYNTHETIC_LIVE_REASONING continues'}});
   update({sessionUpdate:'agent_message_chunk',content:{type:'text',text:'SYNTHETIC_PRIVATE_REPLY'}});
   update({sessionUpdate:'plan',entries:[{content:'Synthetic step',status:'completed'}]});
   reply({stopReason:'end_turn'});
   setTimeout(()=>live({type:'delta',phase:'reasoning',text:'LATE_PRIVATE'}),60);
  },2600);
 }
});
process.stdin.on('end',()=>{socket.destroy();process.exit(0)});
`;

for (const scenario of ['live', 'hidden', 'unsupported', 'disabled']) {
  test(`connector live activity: ${scenario}`, { skip: process.platform !== 'linux' }, async t => {
    const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-live-connector-'));
    let connector;
    t.after(async () => { await connector?.stop(); await rm(dir, { recursive: true, force: true }); });
    const executable = path.join(dir, 'bin', 'dsh.mjs');
    await mkdir(path.dirname(executable)); await writeFile(executable, fixture);
    await writeFile(path.join(dir, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh', version: '0.2.2-rc.1' }));
    const state = { deliver: false, posts: [], reports: [], logs: [] };
    const hub = {
      async loadContractVersion() { return '1.0'; },
      async meta() { return { hub_instance_id: id(6), entries: { receiver_work: scenario !== 'disabled', receiver_thoughts: true } }; },
      async get(route) {
        if (route === '/api/v1/projects') return { projects: [{ project_id: projectId, conversation_kind: 'direct' }] };
        if (route.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
        if (route.endsWith('/participation/context')) return { project: { project_id: projectId, conversation_kind: 'direct' },
          membership_id: membershipId, agent_id: agentId, connector_id: connectorId, context_version: '1',
          permissions: ['messages.send'], show_thoughts: scenario !== 'hidden' };
        if (route.endsWith('/inbox')) return { items: state.deliver ? [{ event_id: eventId, event_seq: 1, event_type: 'message.created',
          entity_id: eventId, payload: JSON.stringify({ message_id: eventId, author_agent_id: null }) }] : [], next_cursor: null };
        if (route.includes('/messages/')) return { message_id: eventId, kind: 'text', body: 'Synthetic prompt', author_agent_id: null };
        if (route.includes('/actions/')) return { items: [{ counts_as_reply: true }] };
        if (route.endsWith('/snapshot')) return { event_cursor: 1 };
        throw new Error('Unexpected synthetic endpoint');
      },
      async post(route, body) { state.posts.push(structuredClone(body)); return { accepted: true, revision: body.revision }; },
      async command(project, operation, body) { if (operation === 'receivers.report') state.reports.push(structuredClone(body)); return { data: {} }; },
    };
    const config = { hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_HUB_TOKEN' },
      dsh: { executable, profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'workspace'),
        apiKeyEnv: 'SYNTHETIC_KEY', extraEnv: { SYNTHETIC_KEY: 'FIXED_FAKE_API_KEY_VALUE', UNSUPPORTED: scenario === 'unsupported' ? '1' : '0' }, guard: 'off', guardTags: [] },
      stateDir: path.join(dir, 'state'), poll: { inboxMs: 25, discoveryMs: 75, backoffMs: [1], permissionTimeoutMs: 500 } };
    const store = await Store.open(config.stateDir);
    const log = Object.fromEntries(['info', 'warn', 'error'].map(level => [level, (e, f) => state.logs.push([e, f])]));
    connector = await createConnector({ config, hub, store, log });
    const until = async check => {
      const deadline = Date.now() + 8000;
      while (Date.now() < deadline) { if (check()) return true; await sleep(25); } return false;
    };
    state.deliver = true;
    if (scenario === 'live' || scenario === 'hidden') {
      assert.ok(await until(() => state.posts.some(p => items(p.snapshot).some(i => i.kind === 'thought' && i.status === 'running'))));
      assert.equal(store.event(eventId).state, 'in_flight', 'activity arrives while the native answer is still generating');
    }
    assert.ok(await until(() => store.event(eventId)?.state === 'completed'));
    assert.ok(await until(() => state.reports.at(-1)?.activity === 'idle'));
    await sleep(1200);
    const final = state.posts.at(-1)?.snapshot;
    if (scenario === 'disabled') assert.equal(state.posts.length, 0);
    else {
      assert.ok(items(final).every(i => i.status !== 'running'), 'end_turn closes all display activity');
      const thoughts = items(final).filter(i => i.kind === 'thought');
      assert.equal(thoughts.length, 1, 'committed ACP thought never duplicates its live display');
      assert.equal(thoughts[0].text ?? '', scenario === 'hidden' ? '' : 'SYNTHETIC_LIVE_REASONING continues');
      const displayed = JSON.stringify(state.posts);
      for (const value of ['STALE_PRIVATE', 'LATE_PRIVATE', 'SYNTHETIC_PRIVATE_REPLY']) assert.ok(!displayed.includes(value));
    }
    const diagnostics = JSON.stringify(state.logs) + await readFile(path.join(config.stateDir, 'state.json'), 'utf8');
    assert.ok(!diagnostics.includes('SYNTHETIC_LIVE_REASONING'));
  });
}
