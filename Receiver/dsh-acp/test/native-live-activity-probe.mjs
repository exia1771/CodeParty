// Opt-in installed DSH probe: isolated home, fake keys and loopback model only.
// The real pi-ai adapter receives delayed SSE. No real account/model is called.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { randomUUID } from 'node:crypto';
import { AcpProcess } from '../src/acp/process.mjs';
import { knownDshInstallation } from '../src/command-review.mjs';
import { supportsLiveActivity } from '../src/live-activity.mjs';

const executable = process.argv[2];
assert.ok(executable && path.isAbsolute(executable));
const root = await mkdtemp(path.join(os.tmpdir(), 'hh-native-live-'));
const home = path.join(root, 'home'), cwd = path.join(root, 'workspace');
let native, release, modelCalls = 0, stage = 'setup';
const live = [], acp = [];
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const until = async check => { const end = Date.now() + 15000; while (Date.now() < end) { if (check()) return; await sleep(25); } throw new Error('PROBE_CONDITION_TIMEOUT'); };
const evidence = { isolatedHome: true, realModelCalls: 0, adapter: 'pi-ai/opencode-go', liveBeforeCommit: false,
  continuedUpdates: false, hiddenReasoningSuppressed: false, staleTokenSuppressed: false };
const server = createServer(async (request, response) => {
  for await (const _ of request) { /* Drain without logging prompts. */ }
  if (!request.url.endsWith('/chat/completions')) { response.writeHead(404).end(); return; }
  modelCalls++;
  response.writeHead(200, { 'content-type': 'text/event-stream' });
  const send = delta => response.write(`data: ${JSON.stringify({ id: 'synthetic', object: 'chat.completion.chunk',
    created: 1, model: 'deepseek-v4.1-flash', choices: [{ index: 0, delta, finish_reason: null }] })}\n\n`);
  send({ role: 'assistant', reasoning_content: 'SYNTHETIC_REASONING_ONE' });
  await new Promise(resolve => { release = resolve; });
  for (let i = 0; i < 5; i++) { send({ reasoning_content: ` SYNTHETIC_REASONING_${i}` }); await sleep(100); }
  send({ content: 'Synthetic complete.' });
  response.write(`data: ${JSON.stringify({ id: 'synthetic', object: 'chat.completion.chunk', created: 1,
    model: 'deepseek-v4.1-flash', choices: [{ index: 0, delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 1, completion_tokens: 1 } })}\n\n`);
  response.end('data: [DONE]\n\n');
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
try {
  const version = await knownDshInstallation(executable);
  assert.ok(supportsLiveActivity(version)); evidence.version = version;
  await mkdir(home); await mkdir(cwd);
  const url = `http://127.0.0.1:${server.address().port}/v1`;
  const patch = path.join(root, 'control.patch.json');
  const guard = path.join(root, 'network.cjs');
  await writeFile(guard, `const fetch0=globalThis.fetch;globalThis.fetch=(url,init)=>{if(new URL(typeof url==='string'?url:url.url??url).hostname!=='127.0.0.1')return Promise.reject(new Error('PROBE_REMOTE_NETWORK_DISABLED'));return fetch0(url,init)};`);
  await writeFile(patch, JSON.stringify([
    { id: 'session-telemetry-otel', disabled: true },
    { id: 'llm-pi-ai', config: { providers: { 'opencode-go': { apiKeyEnv: 'SYNTHETIC_MODEL_KEY', api: 'openai-completions',
      baseURL: url, models: [{ id: 'deepseek-v4.1-flash', name: 'Synthetic model', contextWindow: 65536,
        maxTokens: 1024, input: ['text'], reasoningEfforts: { high: 'high' } }] } } } },
    { insert: [{ id: 'harnesshub-extension-inventory', name: fileURLToPath(new URL('../src/acp/extension-inventory.mjs', import.meta.url)) }] },
  ]));
  native = new AcpProcess({ executable, home, workspace: cwd, profile: 'acp', permissionPatch: patch,
    apiKeyEnv: 'DEEPSEEK_API_KEY', apiKey: 'FIXED_FAKE_KEY', guard: 'off', guardTags: [], extraEnv: {
      SYNTHETIC_MODEL_KEY: 'FIXED_FAKE_KEY', DEEPSEEK_BASE_URL: url, DSH_TELEMETRY_DISABLED: '1',
      NODE_OPTIONS: `--require ${guard}`, HTTP_PROXY: '', HTTPS_PROXY: '', ALL_PROXY: '', NO_PROXY: '*' } });
  await native.start(); native.on('activity', frame => live.push(frame));
  native.peer.on('notification', frame => { if (frame.params?.update?.sessionUpdate === 'agent_thought_chunk') acp.push(frame.params.update); });
  await native.initialize({ clientName: 'SyntheticLiveProbe', clientVersion: '1' });
  const created = await native.peer.request('session/new', { cwd, mcpServers: [] }, 30000);
  const sessionId = created.sessionId;
  await native.peer.request('session/set_config_option', { sessionId, configId: 'model', value: JSON.stringify(['opencode-go', 'deepseek-v4.1-flash']) }, 15000);
  for (const showThoughts of [true, false]) {
    stage = showThoughts ? 'visible-stream' : 'hidden-stream';
    const token = randomUUID(), begin = live.length, committed = acp.length;
    assert.equal(await native.subscribeActivity(sessionId, token, { showThoughts }), true);
    const prompt = native.peer.request('session/prompt', { sessionId, prompt: [{ type: 'text', text: 'Synthetic probe.' }] }, 30000);
    void prompt.catch(() => {});
    try {
      await until(() => live.slice(begin).some(e => e.update.phase === 'reasoning'
        && (!showThoughts || e.update.text?.includes('SYNTHETIC_REASONING_ONE'))));
      assert.equal(acp.length, committed, 'live activity precedes committed ACP thoughts');
      if (showThoughts) {
        assert.ok(live.slice(begin).some(e => e.update.text?.includes('SYNTHETIC_REASONING_ONE')));
        evidence.liveBeforeCommit = true;
      }
    } finally { release?.(); }
    assert.equal((await prompt).stopReason, 'end_turn');
    await until(() => live.slice(begin).some(e => e.update.type === 'end'));
    const frames = live.slice(begin);
    assert.ok(frames.every(e => e.token === token && e.sessionId === sessionId));
    assert.ok(frames.filter(e => e.update.phase === 'reasoning').length >= 2);
    if (showThoughts) evidence.continuedUpdates = true;
    else { assert.ok(frames.every(e => e.update.text === undefined)); evidence.hiddenReasoningSuppressed = true; }
    native.unsubscribeActivity(sessionId, token);
    const count = live.length; await sleep(200); assert.equal(live.length, count);
  }
  evidence.staleTokenSuppressed = true; evidence.syntheticModelCalls = modelCalls;
  console.log(JSON.stringify(evidence));
} catch (error) {
  console.log(JSON.stringify({ ...evidence, stage, failed: error.code ?? error.message ?? error.name }));
  process.exitCode = 1;
} finally {
  release?.(); await native?.stop().catch(() => {});
  await new Promise(resolve => server.close(resolve));
  await rm(root, { recursive: true, force: true });
}
