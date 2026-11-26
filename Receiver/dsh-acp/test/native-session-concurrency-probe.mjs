// Opt-in installed DSH probe: isolated homes, fake keys and a loopback model.
// No production sessions, prompts, accounts or external model calls are used.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { randomUUID } from 'node:crypto';
import { AcpProcess } from '../src/acp/process.mjs';
import { knownDshInstallation } from '../src/command-review.mjs';
import { confirmNativeCompletion } from '../../common/turn-controls.mjs';

const executable = process.argv[2];
assert.ok(executable && path.isAbsolute(executable));
const root = await mkdtemp(path.join(os.tmpdir(), 'hh-native-concurrency-'));
const lanes = [], responses = new Map();
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const until = async check => {
  const deadline = Date.now() + 15000;
  while (!check()) { if (Date.now() > deadline) throw new Error('PROBE_TIMEOUT'); await sleep(25); }
};
const evidence = { isolatedHomes:true, realModelCalls:0, overlapping:false, cancellationIsolated:false, activityIsolated:false };
let calls = 0, stage = 'setup';
const chunk = (response, delta, finish_reason = null) => response.write(`data: ${JSON.stringify({
  id:'synthetic', object:'chat.completion.chunk', created:1, model:'deepseek-v4.1-flash',
  choices:[{index:0,delta,finish_reason}],
})}\n\n`);
const server = createServer(async (request, response) => {
  for await (const _ of request) { /* Drain without retaining or logging prompts. */ }
  if (!request.url.endsWith('/chat/completions')) { response.writeHead(404).end(); return; }
  calls++;
  const lane = request.url.split('/')[1];
  response.writeHead(200, {'content-type':'text/event-stream'});
  chunk(response, {role:'assistant', reasoning_content:`SYNTHETIC_${lane}`});
  responses.set(lane, response);
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
try {
  evidence.version = await knownDshInstallation(executable);
  const guard = path.join(root, 'network.cjs');
  await writeFile(guard, `const fetch0=globalThis.fetch;globalThis.fetch=(url,init)=>{if(new URL(typeof url==='string'?url:url.url??url).hostname!=='127.0.0.1')return Promise.reject(new Error('PROBE_REMOTE_NETWORK_DISABLED'));return fetch0(url,init)};`);
  for (const name of ['a','b']) {
    const home = path.join(root, name, 'home'), cwd = path.join(root, name, 'workspace');
    await mkdir(home, {recursive:true}); await mkdir(cwd);
    const patch = path.join(root, name, 'control.patch.json');
    const url = `http://127.0.0.1:${server.address().port}/${name}/v1`;
    await writeFile(patch, JSON.stringify([
      {id:'session-telemetry-otel',disabled:true},
      {id:'llm-pi-ai',config:{providers:{'opencode-go':{apiKeyEnv:'SYNTHETIC_MODEL_KEY',api:'openai-completions',baseURL:url,
        models:[{id:'deepseek-v4.1-flash',name:'Synthetic model',contextWindow:65536,maxTokens:1024,input:['text'],reasoningEfforts:{high:'high'}}]}}}},
      {insert:[{id:'harnesshub-extension-inventory',name:fileURLToPath(new URL('../src/acp/extension-inventory.mjs',import.meta.url))}]},
    ]));
    const native = new AcpProcess({executable,home,workspace:cwd,profile:'acp',permissionPatch:patch,
      apiKeyEnv:'DEEPSEEK_API_KEY',apiKey:'FIXED_FAKE_KEY',guard:'off',guardTags:[],extraEnv:{
        SYNTHETIC_MODEL_KEY:'FIXED_FAKE_KEY',DEEPSEEK_BASE_URL:url,DSH_TELEMETRY_DISABLED:'1',NODE_OPTIONS:`--require ${guard}`,
        HTTP_PROXY:'',HTTPS_PROXY:'',ALL_PROXY:'',NO_PROXY:'*',
      }});
    lanes.push({name,native,cwd,live:[],token:randomUUID(),done:false});
  }
  stage = 'initialize';
  await Promise.all(lanes.map(async lane => {
    await lane.native.start();
    lane.native.on('activity',frame=>lane.live.push(frame));
    await lane.native.initialize({clientName:'SyntheticConcurrencyProbe',clientVersion:'1'});
    lane.sessionId = (await lane.native.peer.request('session/new',{cwd:lane.cwd,mcpServers:[]},30000)).sessionId;
    await lane.native.peer.request('session/set_config_option',{sessionId:lane.sessionId,configId:'model',value:JSON.stringify(['opencode-go','deepseek-v4.1-flash'])},15000);
    assert.equal(await lane.native.subscribeActivity(lane.sessionId,lane.token,{showThoughts:true}),true);
  }));
  assert.notEqual(lanes[0].sessionId,lanes[1].sessionId);
  stage = 'overlap';
  for (const lane of lanes) {
    lane.prompt = confirmNativeCompletion(lane.native.peer.request('session/prompt',{sessionId:lane.sessionId,prompt:[{type:'text',text:'Synthetic concurrency probe.'}]}),20000)
      .then(result=>{lane.done=true;return result;});
    void lane.prompt.catch(()=>{});
  }
  await until(()=>responses.size===2 && lanes.every(lane=>lane.live.some(frame=>frame.update.phase==='reasoning')));
  assert.ok(lanes.every(lane=>!lane.done));
  evidence.overlapping=true;
  stage = 'cancel-one';
  lanes[0].native.peer.notify('session/cancel',{sessionId:lanes[0].sessionId});
  assert.equal((await lanes[0].prompt).stopReason,'cancelled');
  assert.equal(lanes[1].done,false);
  const response=responses.get('b');
  for(let i=0;i<3;i++) {chunk(response,{reasoning_content:' SYNTHETIC_b_CONTINUED'});await sleep(40);}
  chunk(response,{content:'Synthetic complete.'});chunk(response,{},'stop');response.end('data: [DONE]\n\n');
  assert.equal((await lanes[1].prompt).stopReason,'end_turn');
  evidence.cancellationIsolated=true;
  for (const lane of lanes) {
    assert.ok(lane.live.every(frame=>frame.sessionId===lane.sessionId && frame.token===lane.token));
    assert.ok(lane.live.some(frame=>frame.update.text?.includes(`SYNTHETIC_${lane.name}`)));
    assert.ok(lane.live.every(frame=>!frame.update.text?.includes(`SYNTHETIC_${lane.name==='a'?'b':'a'}`)));
  }
  evidence.activityIsolated=true; evidence.syntheticModelCalls=calls;
  assert.equal(calls,2);
  console.log(JSON.stringify(evidence));
} catch(error) {
  console.log(JSON.stringify({...evidence,stage,failed:error.code??error.name??'FAILED'}));
  process.exitCode=1;
} finally {
  await Promise.all(lanes.map(lane=>lane.native.stop().catch(()=>{})));
  for(const response of responses.values()) response.destroy();
  server.closeAllConnections();await new Promise(resolve=>server.close(resolve));
  await rm(root,{recursive:true,force:true});
}
