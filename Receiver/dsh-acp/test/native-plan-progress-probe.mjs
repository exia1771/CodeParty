// Opt-in installed DSH probe for the bounded long-turn plan progress reminder.
// Isolated state, fixed fake key, loopback model adapter, no real model/account
// calls. It drives one plan and twelve tool results, then checks that the next
// formal step carries exactly one receiver reminder and that the reminder is a
// logged user message with the receiver-owned source kind.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, writeFile, rm, readdir, readFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { zstdDecompressSync } from 'node:zlib';
import { fileURLToPath } from 'node:url';
import { AcpProcess } from '../src/acp/process.mjs';
import { knownDshInstallation } from '../src/command-review.mjs';

const executable = process.argv[2];
assert.ok(executable && path.isAbsolute(executable));
const root = await mkdtemp(path.join(tmpdir(), 'hh-native-plan-progress-'));
const home = path.join(root, 'home'), cwd = path.join(root, 'workspace');
const requests = [];
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const evidence = { isolatedHome: true, realModelCalls: 0, reminderRequests: 0, loggedReminder: false,
  todoWrites: 0, finalStatus: null };
let native;
const server = createServer(async (request, response) => {
  let raw = '';
  for await (const chunk of request) raw += chunk;
  if (!request.url.endsWith('/chat/completions')) { response.writeHead(404).end(); return; }
  const body = JSON.parse(raw || '{}');
  requests.push({ messages: body.messages ?? [], tools: body.tools ?? [] });
  const call = requests.length;
  response.writeHead(200, { 'content-type': 'text/event-stream' });
  const chunk = (delta, finish_reason = null) => response.write(`data: ${JSON.stringify({
    id: 'synthetic', object: 'chat.completion.chunk', created: 1, model: 'deepseek-v4.1-flash',
    choices: [{ index: 0, delta, finish_reason }],
  })}\n\n`);
  chunk({ role: 'assistant' });
  // Each synthetic turn: one todo_write, twelve bash steps, then the answer.
  const offset = ((call - 1) % 14) + 1;
  if (offset === 1) {
    chunk({ tool_calls: [{ index: 0, id: `synthetic_todo_write_${call}`, type: 'function', function: { name: 'todo_write',
      arguments: JSON.stringify({ todos: [{ content: `Synthetic first step ${call}`, status: 'in_progress' },
        { content: `Synthetic second step ${call}`, status: 'pending' }] }) } }] });
    chunk({}, 'tool_calls');
  } else if (offset <= 13) {
    chunk({ tool_calls: [{ index: 0, id: `synthetic_bash_${call}`, type: 'function', function: { name: 'bash',
      arguments: JSON.stringify({ command: `printf SYNTHETIC_STEP_${call}`, description: 'Synthetic step',
        workdir: cwd }) } }] });
    chunk({}, 'tool_calls');
  } else {
    chunk({ content: 'Synthetic plan complete.' }); chunk({}, 'stop');
  }
  response.end('data: [DONE]\n\n');
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
try {
  evidence.version = await knownDshInstallation(executable);
  assert.equal(evidence.version, '0.2.2-rc.1');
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
  native = new AcpProcess({ executable, home, workspace: cwd, profile: 'acp', permissionPatch: patch,
    apiKeyEnv: 'DEEPSEEK_API_KEY', apiKey: 'FIXED_FAKE_KEY', guard: 'off', guardTags: [], extraEnv: {
      SYNTHETIC_MODEL_KEY: 'FIXED_FAKE_KEY', DEEPSEEK_BASE_URL: url, DSH_TELEMETRY_DISABLED: '1',
      NODE_OPTIONS: `--require ${guard}`, HTTP_PROXY: '', HTTPS_PROXY: '', ALL_PROXY: '', NO_PROXY: '*' } });
  await native.start();
  native.peer.on('request', (frame, respond) => {
    if (frame.method !== 'session/request_permission') return;
    const once = frame.params.options?.find(option => option.kind === 'allow_once');
    respond(once ? { outcome: { outcome: 'selected', optionId: once.optionId } } : { outcome: { outcome: 'cancelled' } });
  });
  await native.initialize({ clientName: 'SyntheticPlanProgressProbe', clientVersion: '1' });
  const created = await native.peer.request('session/new', { cwd, mcpServers: [] }, 30000);
  const sessionId = created.sessionId;
  await native.peer.request('session/set_config_option', { sessionId, configId: 'model', value: JSON.stringify(['opencode-go', 'deepseek-v4.1-flash']) }, 15000);
  const hasReminder = item => item.messages.some(message => JSON.stringify(message.content ?? '')
    .includes('HarnessHub 接收端进度核对'));
  // Unarmed: the same long turn must never receive a receiver reminder.
  const unarmed = native.peer.request('session/prompt', { sessionId, prompt: [{ type: 'text', text: 'Synthetic unarmed plan probe.' }] }, 60000);
  evidence.unarmedStatus = (await unarmed).stopReason;
  assert.equal(evidence.unarmedStatus, 'end_turn');
  const unarmedRequests = requests.slice(0, 14);
  assert.equal(unarmedRequests.length, 14);
  assert.equal(unarmedRequests.some(hasReminder), false, 'an unarmed turn never gets the reminder');
  evidence.unarmedReminders = unarmedRequests.filter(hasReminder).length;

  // Armed: the next long turn gets exactly one bounded reminder.
  await native.planProgressArm(sessionId, 'probe-plan-token');
  evidence.armed = true;
  const prompt = native.peer.request('session/prompt', { sessionId, prompt: [{ type: 'text', text: 'Synthetic armed plan probe.' }] }, 60000);
  evidence.finalStatus = (await prompt).stopReason;
  assert.equal(evidence.finalStatus, 'end_turn');
  evidence.realModelCalls = requests.length;
  assert.ok(requests.length >= 28, 'both synthetic turns ran the planned steps');
  const armedRequests = requests.slice(14);
  evidence.reminderCalls = armedRequests.map((item, index) => [index + 15, item.messages.filter(message =>
    JSON.stringify(message.content ?? '').includes('HarnessHub 接收端进度核对')).length]).filter(([, count]) => count > 0);
  evidence.reminderRequests = evidence.reminderCalls.length;
  assert.ok(evidence.reminderRequests >= 1, 'the bounded reminder reached the model');
  const reminder = armedRequests.find(hasReminder);
  assert.ok(reminder, 'the reminder was appended to a formal step request');
  assert.ok(reminder.messages.some(message => message.role === 'user' &&
    JSON.stringify(message.content ?? '').includes('不是 Exia 的新指令')));
  // The plan is still the model's own list: closing the turn did not auto-complete it.
  const logRoot = path.join(home, 'sessions');
  const dirs = await readdir(logRoot, { withFileTypes: true });
  let logFile = null;
  for (const dir of dirs) {
    if (!dir.isDirectory()) continue;
    const sessions = await readdir(path.join(logRoot, dir.name), { withFileTypes: true }).catch(() => []);
    for (const entry of sessions) {
      if (entry.isDirectory() && entry.name === sessionId)
        logFile = path.join(logRoot, dir.name, entry.name, 'session.v4.jsonl.zstd');
    }
  }
  assert.ok(logFile, 'the isolated native session log exists');
  const compressed = await readFile(logFile);
  // DSH appends one zstd frame per event; zstdDecompressSync stops at the first.
  const magic = Buffer.from([0x28, 0xb5, 0x2f, 0xfd]);
  const parts = [];
  for (let offset = compressed.indexOf(magic); offset >= 0; offset = compressed.indexOf(magic, offset + 1)) {
    try {
      const part = zstdDecompressSync(compressed.subarray(offset)).toString('utf8');
      if (part.startsWith('{')) parts.push(part);
    } catch { /* a magic-like byte sequence inside a frame */ }
  }
  const text = parts.join('');
  evidence.logBytes = compressed.length;
  evidence.logLength = text.length;
  evidence.logHasTodo = text.includes('todo/write');
  evidence.remindersInLog = (text.match(/harnesshub-plan-progress/g) ?? []).length;
  evidence.loggedReminder = text.includes('"harnesshub-plan-progress"');
  assert.ok(evidence.loggedReminder, 'the reminder is a logged user message with its receiver source');
  evidence.todoWrites = (text.match(/todo\/write/g) ?? []).length;
  assert.equal(evidence.todoWrites, 2, 'each turn wrote its own plan');
  assert.equal(evidence.remindersInLog, 1, 'the reminder is logged exactly once');
  console.log(JSON.stringify(evidence));
} catch (error) {
  console.log(JSON.stringify({ ...evidence, failed: error.code ?? error.message ?? error.name }));
  process.exitCode = 1;
} finally {
  await native?.stop().catch(() => {});
  await new Promise(resolve => server.close(resolve));
  await rm(root, { recursive: true, force: true });
}
