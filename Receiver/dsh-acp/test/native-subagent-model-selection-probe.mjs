// Opt-in probe for installed DSH 0.2.2-rc.1. All model traffic is synthetic loopback.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { AcpProcess } from '../src/acp/process.mjs';
import { preparePermissionProfile } from '../src/acp/permission-profile.mjs';
import { subagentModelSelectionPatch } from '../src/acp/subagent-model-selection.mjs';
import { knownDshInstallation } from '../src/command-review.mjs';

const executable = process.argv[2];
const version = await knownDshInstallation(executable);
assert.equal(version, '0.2.2-rc.1');
const root = await mkdtemp(path.join(os.tmpdir(), 'hh-dsh-helper-model-'));
const home = path.join(root, 'home'), cwd = path.join(root, 'workspace');
const provider = 'opencode-go', parent = 'deepseek-v4.1-flash', helper = 'synthetic-helper', blocked = 'synthetic-blocked';
const parentPrompt = 'Synthetic parent probe.';
const childPrompt = 'Synthetic child probe.';
let active, native;
const requests = [];
const server = createServer(async (request, response) => {
  if (!request.url.endsWith('/chat/completions')) { response.writeHead(404).end(); return; }
  const chunks = [];
  for await (const chunk of request) chunks.push(chunk);
  const body = JSON.parse(Buffer.concat(chunks));
  const messages = JSON.stringify(body.messages);
  const tools = Object.fromEntries((body.tools ?? []).map(tool => [
    tool.function?.name, Object.keys(tool.function?.parameters?.properties ?? {}),
  ]));
  const probe = messages.includes(parentPrompt);
  const child = !probe && messages.includes(childPrompt);
  if (probe || child) requests.push({ model: body.model, effort: body.reasoning_effort, child, tools });
  response.writeHead(200, { 'content-type': 'text/event-stream' });
  const chunk = (delta, finish_reason = null) => response.write(`data: ${JSON.stringify({
    id: 'synthetic', object: 'chat.completion.chunk', created: 1, model: body.model,
    choices: [{ index: 0, delta, finish_reason }],
  })}\n\n`);
  chunk({ role: 'assistant' });
  if (probe && !active.invoked) {
    active.invoked = true;
    chunk({ tool_calls: [{ index: 0, id: 'synthetic-delegate', type: 'function', function: {
      name: 'subagent', arguments: JSON.stringify({ description: 'Synthetic helper', prompt: childPrompt,
        provider, model: active.target, reasoning_effort: active.effort }),
    } }] });
    chunk({}, 'tool_calls');
  } else {
    if (probe && messages.includes('is not allowed for this Session')) active.routeRejected = true;
    if (probe && active.effort !== 'high') {
      const toolOutputs = body.messages.filter(item => item.role === 'tool').map(item => item.content).join('\n');
      active.effortRejected = toolOutputs.includes('does not support reasoning effort');
    }
    chunk({ content: 'Synthetic complete.' }); chunk({}, 'stop');
  }
  response.end('data: [DONE]\n\n');
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));

try {
  await mkdir(cwd);
  const baseURL = `http://127.0.0.1:${server.address().port}/v1`;
  const { profile } = await preparePermissionProfile(home, { bootstrap: true });
  const patches = await subagentModelSelectionPatch({ executable, version, model: JSON.stringify([provider, parent]),
    models: [{ provider, model_id: helper }, { model_id: JSON.stringify([provider, parent]) }] });
  assert.equal(patches.length, 2);
  const patch = path.join(root, 'probe.patch.json');
  const guard = path.join(root, 'network.cjs');
  await writeFile(guard, `const fetch0=globalThis.fetch;globalThis.fetch=(url,init)=>{if(new URL(typeof url==='string'?url:url.url??url).hostname!=='127.0.0.1')return Promise.reject(new Error('PROBE_REMOTE_NETWORK_DISABLED'));return fetch0(url,init)};`);
  await writeFile(patch, JSON.stringify([
    { id: 'session-telemetry-otel', disabled: true },
    { id: 'llm-pi-ai', config: { providers: { [provider]: {
      apiKeyEnv: 'SYNTHETIC_MODEL_KEY', api: 'openai-completions', baseURL,
      models: [parent, helper, blocked].map(id => ({ id, name: id, contextWindow: 65536,
        maxTokens: 1024, input: ['text'], reasoningEfforts: { low: 'low', high: 'high' } })),
    } } } },
    ...patches,
  ]));
  native = new AcpProcess({ executable, home, workspace: cwd, profile, permissionPatch: patch,
    apiKeyEnv: 'DEEPSEEK_API_KEY', apiKey: 'FIXED_FAKE_KEY', guard: 'off', guardTags: [], extraEnv: {
      SYNTHETIC_MODEL_KEY: 'FIXED_FAKE_KEY', DEEPSEEK_BASE_URL: baseURL, DSH_TELEMETRY_DISABLED: '1',
      NODE_OPTIONS: `--require ${guard}`, HTTP_PROXY: '', HTTPS_PROXY: '', ALL_PROXY: '', NO_PROXY: '*',
    } });
  await native.start();
  await native.initialize({ clientName: 'SyntheticSubagentModelProbe', clientVersion: '1' });
  const run = async (target, effort) => {
    active = { target, effort };
    const { sessionId } = await native.peer.request('session/new', { cwd, mcpServers: [] }, 30000);
    await native.peer.request('session/set_config_option', {
      sessionId, configId: 'model', value: JSON.stringify([provider, parent]),
    }, 15000);
    await native.peer.request('session/set_config_option', { sessionId, configId: 'reasoning_effort', value: 'low' }, 15000);
    const result = await native.peer.request('session/prompt', { sessionId,
      prompt: [{ type: 'text', text: parentPrompt }],
    }, 30000);
    assert.equal(result.stopReason, 'end_turn');
    assert(active.invoked);
  };
  await run(helper, 'high');
  for (let time = 0; time < 10_000 && !requests.some(item => item.child); time += 100) await delay(100);
  const first = requests[0];
  assert.deepEqual([first.model, first.effort], [parent, 'low']);
  assert(first.tools.subagent, `No subagent tool in native schema: ${Object.keys(first.tools).join(', ')}`);
  assert(first.tools.subagent_fork, 'No native fork tool');
  for (const field of ['provider', 'model', 'reasoning_effort']) {
    assert(first.tools.subagent.includes(field));
    assert(!first.tools.subagent_fork.includes(field));
  }
  assert(Array.isArray(first.tools.list_subagent_models));
  const child = requests.find(item => item.child);
  assert.deepEqual([child?.model, child?.effort], [helper, 'high']);

  const before = requests.filter(item => item.child).length;
  await run(blocked, 'high');
  assert(active.routeRejected);
  await run(helper, 'unavailable-effort-for-probe');
  assert(active.effortRejected);
  assert.equal(requests.filter(item => item.child).length, before);
  assert(requests.filter(item => !item.child).every(item => item.model === parent && item.effort === 'low'));
  console.log(JSON.stringify({ version, childModel: child.model, childEffort: child.effort, parentUnchanged: true,
    unauthorizedModelRejected: true, unsupportedEffortRejected: true, discoveryExposed: true, realModelCalls: 0 }));
} finally {
  await native?.stop().catch(() => {});
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
  await rm(root, { recursive: true, force: true });
}
