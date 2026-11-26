// Opt-in installed DSH probe. Isolated state, fixed fake keys, loopback model
// adapter, and a single fixed background command; no real model/account calls.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { createRequire } from 'node:module';
import { AcpProcess } from '../src/acp/process.mjs';
import { knownDshInstallation } from '../src/command-review.mjs';
import { dshLlmEntry } from '../src/acp/extension-inventory.mjs';
import { backgroundJobProjection } from '../src/acp/background-jobs.mjs';

const executable = process.argv[2];
assert.ok(executable && path.isAbsolute(executable));
const root = await mkdtemp(path.join(os.tmpdir(), 'hh-native-background-'));
const home = path.join(root, 'home'), cwd = path.join(root, 'workspace');
let native, calls = 0, stage = 'setup';
const frames = [], updates = [];
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const until = async check => { const end = Date.now() + 15000; while (Date.now() < end) { if (check()) return; await sleep(25); } throw new Error('PROBE_CONDITION_TIMEOUT'); };
const evidence = { isolatedHome: true, realModelCalls: 0, terminalForwarded: false, acpCompletionNotice: false,
  restoredTerminalRecovered: false };
const server = createServer(async (request, response) => {
  for await (const _ of request) { /* No prompts or arguments enter output. */ }
  if (!request.url.endsWith('/chat/completions')) { response.writeHead(404).end(); return; }
  calls++;
  response.writeHead(200, { 'content-type': 'text/event-stream' });
  const chunk = (delta, finish_reason = null) => response.write(`data: ${JSON.stringify({
    id: 'synthetic', object: 'chat.completion.chunk', created: 1, model: 'deepseek-v4.1-flash',
    choices: [{ index: 0, delta, finish_reason }],
  })}\n\n`);
  chunk({ role: 'assistant' });
  if (calls === 1) {
    chunk({ tool_calls: [{ index: 0, id: 'synthetic_bash_call', type: 'function', function: { name: 'bash',
      arguments: JSON.stringify({ command: 'sleep 0.1; printf SYNTHETIC', description: 'Synthetic background probe', run_in_background: true }) } }] });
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
  stage = 'projection-preflight';
  const zod = await import(pathToFileURL(createRequire(dshLlmEntry(executable)).resolve('zod')).href);
  assert.ok(backgroundJobProjection(zod.z ?? zod.default).stateSchema);
  await mkdir(home); await mkdir(cwd);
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
    if (frame.method === '_harnesshub/background_job') frames.push(frame.params);
    if (frame.method === 'session/update') updates.push(frame.params);
  });
  native.peer.on('request', (frame, respond) => {
    if (frame.method === 'session/request_permission') {
      const once = frame.params.options?.find(option => option.kind === 'allow_once');
      respond(once ? { outcome: { outcome: 'selected', optionId: once.optionId } } : { outcome: { outcome: 'cancelled' } });
    }
  });
  await native.initialize({ clientName: 'SyntheticBackgroundProbe', clientVersion: '1' });
  const created = await native.peer.request('session/new', { cwd, mcpServers: [] }, 30000);
  const sessionId = created.sessionId;
  await native.peer.request('session/set_config_option', { sessionId, configId: 'model', value: JSON.stringify(['opencode-go', 'deepseek-v4.1-flash']) }, 15000);
  stage = 'background-command';
  const prompt = native.peer.request('session/prompt', { sessionId, prompt: [{ type: 'text', text: 'Synthetic background probe.' }] }, 30000);
  assert.equal((await prompt).stopReason, 'end_turn');
  await until(() => frames.some(frame => frame.kind === 'bash' && frame.status === 'completed'));
  const terminal = frames.find(frame => frame.kind === 'bash' && frame.status === 'completed');
  assert.equal(terminal.sessionId, sessionId);
  assert.equal(terminal.exitCode, 0);
  const strings = updates.flatMap(frame => {
    const u = frame.update;
    if (typeof u?.content?.text === 'string') return [u.content.text];
    return Array.isArray(u?.content) ? u.content.map(block => block.content?.text ?? '') : [];
  });
  assert.ok(strings.some(text => text.includes('started background job ' + terminal.jobId)), 'terminal job matches acknowledged background command');
  evidence.terminalForwarded = true;
  evidence.acpCompletionNotice = strings.some(text => text.includes('background job ' + terminal.jobId) && text.includes('finished [status:'));
  assert.equal(evidence.acpCompletionNotice, false);
  assert.ok(Object.keys(terminal).every(key => ['sessionId', 'jobId', 'kind', 'status', 'label', 'startedAt', 'finishedAt', 'exitCode'].includes(key)));
  stage = 'read-native-output';
  await sleep(100);
  const readCalls = calls;
  const direct = await native.backgroundCommandResult(sessionId, terminal.jobId);
  evidence.readShape = { present: direct !== null, exactResult: direct?.result === 'SYNTHETIC',
    hasFixtureText: direct?.result.includes('SYNTHETIC') === true, chars: direct?.result.length ?? null,
    truncated: direct?.resultTruncated ?? null, modelCallsChanged: calls !== readCalls };
  assert.deepEqual(direct, { sessionId, jobId: terminal.jobId, result: 'SYNTHETIC', resultTruncated: false });
  assert.equal(await native.backgroundCommandResult(sessionId, 'bash-unrelated'), null);
  assert.equal(calls, readCalls, 'reading existing output never calls the model');
  evidence.directOutputRead = true;

  // Consume the recorded native notice with an isolated synthetic turn. This is
  // fixture setup for the cold-read probe, not part of production output reads.
  assert.equal((await native.peer.request('session/prompt', { sessionId,
    prompt: [{ type: 'text', text: 'Persist the native completion notice.' }] }, 30000)).stopReason, 'end_turn');
  stage = 'restore-terminal';
  await native.peer.request('session/close', { sessionId }, 15000);
  await native.stop();
  const completedCalls = calls;
  native = new AcpProcess(nativeConfig);
  await native.start();
  await native.initialize({ clientName: 'SyntheticBackgroundProbe', clientVersion: '1' });
  await native.peer.request('session/resume', { sessionId, cwd, mcpServers: [] }, 30000);
  const recovered = await native.backgroundJobs(sessionId, [terminal.jobId, 'bash-unrelated']);
  evidence.recoveredCount = Array.isArray(recovered) ? recovered.length : null;
  assert.ok(Array.isArray(recovered), 'recovery returns bounded metadata frames');
  assert.deepEqual(recovered.map(job => [job.sessionId, job.jobId, job.status, job.exitCode]),
    [[sessionId, terminal.jobId, 'completed', 0]]);
  assert.equal(await native.backgroundCommandResult(sessionId, terminal.jobId), null, 'the output ring is process-local');
  stage = 'restore-native-output';
  assert.deepEqual(await native.backgroundCommandResult(sessionId, terminal.jobId, { restore: true }),
    { ...direct, resultTruncated: true });
  evidence.restoredOutputRead = true;
  assert.equal(calls, completedCalls, 'recovering metadata never calls the model');
  evidence.restoredTerminalRecovered = true;
  evidence.syntheticModelCalls = calls;
  console.log(JSON.stringify(evidence));
} catch (error) {
  console.log(JSON.stringify({ ...evidence, stage, failed: error.code ?? error.message ?? error.name }));
  process.exitCode = 1;
} finally {
  await native?.stop().catch(() => {});
  await new Promise(resolve => server.close(resolve));
  await rm(root, { recursive: true, force: true });
}
