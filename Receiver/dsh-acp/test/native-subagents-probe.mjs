// Opt-in installed DSH probe: isolated state, loopback model, and fixed fake keys.
// Never emits prompts, native message/result bodies, or model/account credentials.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { AcpProcess } from '../src/acp/process.mjs';
import { knownDshInstallation } from '../src/command-review.mjs';
import { AcpWorkAdapter } from '../src/work-activity.mjs';
import { WorkLog } from '../../common/work-log.mjs';

const executable = process.argv[2];
assert.ok(executable && path.isAbsolute(executable));
const root = await mkdtemp(path.join(os.tmpdir(), 'hh-native-subagents-'));
const home = path.join(root, 'home'), cwd = path.join(root, 'workspace');
let native, adapter, sessionId, calls = 0, stage = 'setup';
const frames = [], updates = [], operations = [];
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const until = async check => {
  const end = Date.now() + 20000;
  while (Date.now() < end) { if (await check()) return; await sleep(25); }
  throw new Error('PROBE_CONDITION_TIMEOUT');
};
const evidence = { isolatedHome: true, realModelCalls: 0, startForwarded: false,
  terminalForwarded: false, exactParentAndChild: false, restoredTerminalRecovered: false };
const helpers = [
  { name: 'synthetic-first', prompt: 'Read the first synthetic fixture.', reads: 1 },
  { name: 'synthetic-second', prompt: 'Read the second synthetic fixture.', reads: 2 },
];
let selected = [];
const server = createServer(async (request, response) => {
  let body = '';
  for await (const chunk of request) body += chunk;
  if (!request.url.endsWith('/chat/completions')) { response.writeHead(404).end(); return; }
  calls++;
  response.writeHead(200, { 'content-type': 'text/event-stream' });
  const chunk = (delta, finish_reason = null) => response.write(`data: ${JSON.stringify({
    id: 'synthetic', object: 'chat.completion.chunk', created: 1, model: 'deepseek-v4.1-flash',
    choices: [{ index: 0, delta, finish_reason }],
  })}\n\n`);
  chunk({ role: 'assistant' });
  const child = selected.find(helper => !helper.started && body.includes(helper.prompt) && !body.includes('Synthetic parent probe.'));
  if (calls === 1) {
    chunk({ tool_calls: selected.map((helper, index) => ({ index, id: `synthetic_subagent_${index}`, type: 'function', function: {
      name: 'subagent', arguments: JSON.stringify({ description: helper.prompt, prompt: helper.prompt,
        ...(evidence.version === '0.2.2-rc.5' ? { name: helper.name } : {}) }),
    } })) });
    chunk({}, 'tool_calls');
  } else if (child) {
    child.started = true;
    chunk({ tool_calls: Array.from({ length: child.reads }, (_, index) => ({ index,
      id: `synthetic_child_${child.name}_${index}`, type: 'function', function: {
        name: 'read', arguments: JSON.stringify({ file_path: path.join(cwd, 'fixture.txt') }),
      } })) });
    chunk({}, 'tool_calls');
  } else {
    chunk({ content: 'Synthetic complete.' }); chunk({}, 'stop');
  }
  response.end('data: [DONE]\n\n');
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
try {
  evidence.version = await knownDshInstallation(executable);
  assert.ok(['0.2.2-rc.1', '0.2.2-rc.5'].includes(evidence.version));
  selected = helpers.slice(0, evidence.version === '0.2.2-rc.5' ? 2 : 1);
  await mkdir(home); await mkdir(cwd);
  await writeFile(path.join(cwd, 'fixture.txt'), 'Fixed synthetic input');
  const url = `http://127.0.0.1:${server.address().port}/v1`;
  const patch = path.join(root, 'control.patch.json'), guard = path.join(root, 'network.cjs');
  await writeFile(guard, `const fetch0=globalThis.fetch;globalThis.fetch=(url,init)=>{if(new URL(typeof url==='string'?url:url.url??url).hostname!=='127.0.0.1')return Promise.reject(new Error('PROBE_REMOTE_NETWORK_DISABLED'));return fetch0(url,init)};`);
  await writeFile(patch, JSON.stringify([
    { id: 'session-telemetry-otel', disabled: true },
    { id: 'llm-pi-ai', config: { providers: { 'opencode-go': { apiKeyEnv: 'SYNTHETIC_MODEL_KEY', api: 'openai-completions',
      baseURL: url, models: [{ id: 'deepseek-v4.1-flash', name: 'Synthetic model', contextWindow: 65536,
        maxTokens: 1024, input: ['text'], reasoningEfforts: { high: 'high' } }] } } } },
    { insert: [{ id: 'harnesshub-extension-inventory', name: fileURLToPath(new URL('../src/acp/extension-inventory.mjs', import.meta.url)) }] },
  ]));
  const nativeConfig = { executable, home, workspace: cwd, profile: 'acp', permissionPatch: patch,
    apiKeyEnv: 'DEEPSEEK_API_KEY', apiKey: 'FIXED_FAKE_KEY', guard: 'off', guardTags: [], extraEnv: {
      SYNTHETIC_MODEL_KEY: 'FIXED_FAKE_KEY', DEEPSEEK_BASE_URL: url, DSH_TELEMETRY_DISABLED: '1',
      NODE_OPTIONS: `--require ${guard}`, HTTP_PROXY: '', HTTPS_PROXY: '', ALL_PROXY: '', NO_PROXY: '*' } };
  native = new AcpProcess(nativeConfig);
  await native.start();
  native.peer.on('notification', frame => {
    if (frame.params?.sessionId !== sessionId || !adapter) return;
    if (frame.method === '_harnesshub/background_job') {
      frames.push(frame.params);
      adapter.applyBackgroundJob(frame.params);
    } else if (frame.method === '_harnesshub/subagent_operation') {
      operations.push(frame.params);
      adapter.applySubagentOperation(frame.params);
    } else if (frame.method === 'session/update') {
      updates.push(frame.params);
      adapter.apply(frame.params.update);
    }
  });
  native.peer.on('request', (frame, respond) => {
    if (frame.method !== 'session/request_permission') return;
    const once = frame.params.options?.find(option => option.kind === 'allow_once');
    respond(once ? { outcome: { outcome: 'selected', optionId: once.optionId } } : { outcome: { outcome: 'cancelled' } });
  });
  await native.initialize({ clientName: 'SyntheticSubagentProbe', clientVersion: '1' });
  const created = await native.peer.request('session/new', { cwd, mcpServers: [] }, 30000);
  sessionId = created.sessionId;
  const work = new WorkLog({ backgroundTasks: true, backgroundTaskHistory: true });
  work.ensureSession('probe', sessionId);
  adapter = new AcpWorkAdapter(work, { dsh: true, nativeHelperOperations: true });
  await native.peer.request('session/set_config_option', { sessionId, configId: 'model', value: JSON.stringify(['opencode-go', 'deepseek-v4.1-flash']) }, 15000);
  stage = 'subagent-lifecycle';
  assert.equal((await native.peer.request('session/prompt', { sessionId,
    prompt: [{ type: 'text', text: 'Synthetic parent probe.' }] }, 30000)).stopReason, 'end_turn');
  const terminals = () => frames.filter(frame => frame.kind === 'subagent' && frame.status === 'completed');
  await until(() => terminals().length === selected.length);
  const ended = terminals();
  assert.equal(new Set(ended.map(frame => frame.jobId)).size, selected.length);
  const strings = updates.flatMap(frame => {
    const update = frame.update;
    if (typeof update?.content?.text === 'string') return [update.content.text];
    return Array.isArray(update?.content) ? update.content.map(block => block.content?.text ?? '') : [];
  });
  for (const helper of selected) {
    const terminal = ended.find(frame => evidence.version === '0.2.2-rc.1' || frame.jobId === helper.name);
    assert.ok(terminal, 'terminal matches the named child');
    const started = frames.find(frame => frame.kind === 'subagent' && frame.status === 'running' && frame.jobId === terminal.jobId);
    assert.equal(started?.runId, terminal.runId);
    assert.ok(Object.keys(terminal).every(key => ['sessionId', 'jobId', 'kind', 'status', 'runId', 'startedAt', 'finishedAt'].includes(key)));
    assert.ok(strings.some(text => text.includes('started subagent ' + terminal.jobId)), 'terminal matches the ACP tool receipt');
    const observed = operations.filter(frame => frame.jobId === terminal.jobId);
    assert.equal(observed.length, helper.reads);
    assert.ok(observed.every(frame => frame.runId === terminal.runId && frame.operation.tool === 'read'));
    const task = work.snapshot().background_tasks.find(job => job.id === terminal.jobId);
    assert.deepEqual([task?.status, task?.activity_count], ['completed', helper.reads]);
  }
  evidence.helpers = selected.length;
  evidence.operationForwarded = true;
  evidence.startForwarded = true;
  evidence.terminalForwarded = true;
  evidence.exactParentAndChild = true;
  stage = 'persist-settlement';
  // Completion notices may remain queued until the parent's next ordinary step.
  // A fixed synthetic follow-up consumes that native inbox and persists its source.
  assert.equal((await native.peer.request('session/prompt', { sessionId,
    prompt: [{ type: 'text', text: 'Synthetic persist settlement probe.' }] }, 30000)).stopReason, 'end_turn');
  stage = 'restore-terminal';
  await native.peer.request('session/close', { sessionId }, 15000);
  await native.stop();
  const completedCalls = calls;
  native = new AcpProcess(nativeConfig);
  await native.start();
  await native.initialize({ clientName: 'SyntheticSubagentProbe', clientVersion: '1' });
  await native.peer.request('session/resume', { sessionId, cwd, mcpServers: [] }, 30000);
  const ids = ended.map(frame => frame.jobId).sort();
  const recovered = await native.backgroundJobs(sessionId, [...ids, 'synthetic-unrelated']);
  evidence.recoveredCount = Array.isArray(recovered) ? recovered.length : null;
  assert.ok(Array.isArray(recovered), 'recovery returns bounded metadata frames');
  assert.deepEqual(recovered.map(job => [job.sessionId, job.jobId, job.kind, job.status]).sort(),
    ids.map(id => [sessionId, id, 'subagent', 'completed']));
  for (const id of ids) {
    const restored = await native.subagentOperations(sessionId, id);
    assert.deepEqual(restored, operations.filter(frame => frame.jobId === id).map(frame => frame.operation));
    for (const operation of restored) assert.equal(adapter.applyKnownSubagentOperation(id, operation), false, 'replay deduplicates');
  }
  assert.equal(await native.subagentOperations(sessionId, 'unrelated-child'), null);
  assert.equal(calls, completedCalls, 'metadata recovery never calls a model');
  evidence.restoredTerminalRecovered = true;
  evidence.restoredOperationRecovered = true;
  evidence.syntheticModelCalls = calls;
  console.log(JSON.stringify(evidence));
} catch (error) {
  // Only allowlisted diagnostics; native error messages can contain private output.
  console.log(JSON.stringify({ ...evidence, stage, failed: error.code === 'ERR_ASSERTION' ? 'ASSERTION'
    : error.message === 'PROBE_CONDITION_TIMEOUT' ? 'PROBE_CONDITION_TIMEOUT' : 'PROBE_FAILED' }));
  process.exitCode = 1;
} finally {
  await native?.stop().catch(() => {});
  await new Promise(resolve => server.close(resolve));
  await rm(root, { recursive: true, force: true });
}
