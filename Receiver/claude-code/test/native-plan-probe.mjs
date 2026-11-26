// Opt-in installed-Claude integration probe. Uses production NativeRuntime,
// isolated home/workspace, fixed fake credentials, and loopback Anthropic/MCP.
// No account/model traffic or user messages, results, credentials, or thinking
// are emitted. Only native planning tools and read-only discovery execute.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { NativeRuntime } from '../src/native/runtime.mjs';

const sdkRoot = process.argv[2] ?? fileURLToPath(new URL('../node_modules/@anthropic-ai/claude-agent-sdk', import.meta.url));
const root = await mkdtemp(path.join(tmpdir(), 'hh-claude-native-plan-'));
const home = path.join(root, 'home'), workspace = path.join(root, 'workspace');
await mkdir(home); await mkdir(workspace);
const inheritedEnv = { ...process.env };
let runtime, stage = 'setup', requestCount = 0;
const plans = [], work = [], toolResults = new Map();
const evidence = { isolated: true, realModelCalls: 0, nativeRuntime: true, planningToolsExposed: false,
  twoTasksCreated: false, inProgressProjected: false, completedProjected: false,
  agentBackgroundParameter: false, bashBackgroundParameter: false, unexpectedApprovals: 0 };
const actions = [
  { name: 'ToolSearch', input: { query: 'select:TaskCreate,TaskUpdate,TaskList,TaskGet' } },
  { name: 'TaskCreate', input: { subject: 'Synthetic inspect', description: 'Inspect the fixed synthetic fixture.', activeForm: 'Inspecting synthetic fixture' } },
  { name: 'TaskCreate', input: { subject: 'Synthetic verify', description: 'Verify the fixed synthetic fixture.', activeForm: 'Verifying synthetic fixture' } },
  { name: 'TaskUpdate', input: { taskId: '1', status: 'in_progress' } },
  { name: 'TaskUpdate', input: { taskId: '1', status: 'completed' } },
  { name: 'TaskUpdate', input: { taskId: '2', status: 'in_progress' } },
  { name: 'TaskUpdate', input: { taskId: '2', status: 'completed' } },
  { name: 'TaskGet', input: { taskId: '1' } },
  { name: 'TaskList', input: {} },
];

const server = createServer(async (request, response) => {
  let raw = '';
  for await (const chunk of request) {
    raw += chunk;
    if (raw.length > 4 * 1024 * 1024) { response.writeHead(413).end(); return; }
  }
  if (request.url === '/mcp') {
    if (request.method !== 'POST') { response.writeHead(request.method === 'GET' ? 405 : 200).end(); return; }
    let rpc;
    try { rpc = JSON.parse(raw); } catch { response.writeHead(400).end(); return; }
    if (rpc.id === undefined) { response.writeHead(202).end(); return; }
    const result = rpc.method === 'initialize'
      ? { protocolVersion: rpc.params?.protocolVersion ?? '2025-03-26', capabilities: { tools: {} }, serverInfo: { name: 'synthetic-hub', version: '1' } }
      : rpc.method === 'tools/list' ? { tools: [] }
        : rpc.method === 'resources/list' ? { resources: [] }
          : rpc.method === 'prompts/list' ? { prompts: [] } : {};
    response.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ jsonrpc: '2.0', id: rpc.id, result }));
    return;
  }
  if (request.url?.includes('/messages/count_tokens')) {
    response.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ input_tokens: 1 })); return;
  }
  if (!request.url?.startsWith('/v1/messages')) { response.writeHead(403).end(); return; }
  let body;
  try { body = JSON.parse(raw); } catch { response.writeHead(400).end(); return; }
  requestCount++;
  const tools = Array.isArray(body.tools) ? body.tools : [];
  if (tools.some(tool => tool.name === 'TaskCreate')) {
    evidence.planningToolsExposed = ['TaskCreate', 'TaskUpdate', 'TaskList', 'TaskGet'].every(name => tools.some(tool => tool.name === name));
  }
  for (const [name, key] of [['Agent', 'agentBackgroundParameter'], ['Bash', 'bashBackgroundParameter']]) {
    const schema = tools.find(tool => tool.name === name)?.input_schema;
    evidence[key] ||= Object.hasOwn(schema?.properties ?? {}, 'run_in_background');
  }
  // Read only identities/error booleans from fixed synthetic tool results. The
  // result text itself stays private; no result is copied into output/evidence.
  for (const message of body.messages ?? []) for (const block of Array.isArray(message.content) ? message.content : []) {
    if (block.type === 'tool_result' && /^synthetic-plan-\d+$/.test(block.tool_use_id ?? '')) {
      toolResults.set(block.tool_use_id, block.is_error !== true);
    }
  }
  const action = actions[requestCount - 1];
  const content = action ? [{ type: 'tool_use', id: `synthetic-plan-${requestCount}`, name: action.name, input: action.input }]
    : [{ type: 'text', text: 'Synthetic complete.' }];
  const model = typeof body.model === 'string' ? body.model : 'claude-opus-5-5';
  const usage = { input_tokens: 1, output_tokens: 1, cache_creation_input_tokens: 0, cache_read_input_tokens: 0 };
  if (body.stream !== true) {
    response.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ id: `synthetic-message-${requestCount}`,
      type: 'message', role: 'assistant', content, model, stop_reason: action ? 'tool_use' : 'end_turn', stop_sequence: null, usage })); return;
  }
  response.writeHead(200, { 'content-type': 'text/event-stream' });
  const emit = (event, data) => response.write(`event: ${event}\ndata: ${JSON.stringify({ type: event, ...data })}\n\n`);
  emit('message_start', { message: { id: `synthetic-message-${requestCount}`, type: 'message', role: 'assistant', content: [],
    model, stop_reason: null, stop_sequence: null, usage: { ...usage, output_tokens: 0 } } });
  if (action) {
    emit('content_block_start', { index: 0, content_block: { type: 'tool_use', id: `synthetic-plan-${requestCount}`, name: action.name, input: {} } });
    emit('content_block_delta', { index: 0, delta: { type: 'input_json_delta', partial_json: JSON.stringify(action.input) } });
  } else {
    emit('content_block_start', { index: 0, content_block: { type: 'text', text: '' } });
    emit('content_block_delta', { index: 0, delta: { type: 'text_delta', text: 'Synthetic complete.' } });
  }
  emit('content_block_stop', { index: 0 });
  emit('message_delta', { delta: { stop_reason: action ? 'tool_use' : 'end_turn', stop_sequence: null }, usage: { output_tokens: 1 } });
  emit('message_stop', {});
  response.end();
});
server.on('connect', (request, socket) => socket.end('HTTP/1.1 403 Forbidden\r\n\r\n'));
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const url = `http://127.0.0.1:${server.address().port}`;
try {
  // NativeRuntime inherits its process environment. Replace it before loading
  // the real SDK so no real credential or native user/home config can leak in.
  for (const key of Object.keys(process.env)) delete process.env[key];
  Object.assign(process.env, { PATH: inheritedEnv.PATH, HOME: home, USERPROFILE: home, TMPDIR: root,
    CLAUDE_CONFIG_DIR: home, XDG_CONFIG_HOME: path.join(home, '.config'),
    ANTHROPIC_API_KEY: 'FIXED_SYNTHETIC_API_KEY', ANTHROPIC_BASE_URL: url,
    CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC: '1', DISABLE_TELEMETRY: '1', DISABLE_ERROR_REPORTING: '1',
    DISABLE_AUTOUPDATER: '1', CLAUDE_CODE_DISABLE_AUTO_MEMORY: '1',
    HTTP_PROXY: url, HTTPS_PROXY: url, ALL_PROXY: url, NO_PROXY: '127.0.0.1,localhost',
    http_proxy: url, https_proxy: url, all_proxy: url, no_proxy: '127.0.0.1,localhost' });
  const sdk = await import(pathToFileURL(path.join(sdkRoot, 'sdk.mjs')).href);
  evidence.sdkVersion = JSON.parse(await readFile(path.join(sdkRoot, 'package.json'), 'utf8')).version;
  runtime = new NativeRuntime({ home, workspace, model: 'claude-opus-5-5', token: 'FIXED_SYNTHETIC_HUB_TOKEN',
    hubUrl: url, sdk, log: () => {} });
  runtime.on('work', event => {
    work.push(event);
    if (event.type === 'plan') plans.push(event.plan);
  });
  runtime.on('approval', approval => { evidence.unexpectedApprovals++; approval.respond('decline'); });
  stage = 'runtime-start';
  await runtime.start();
  evidence.nativeVersion = runtime.version;
  stage = 'thread-open';
  const id = await runtime.open();
  stage = 'native-plan-tools';
  const outcome = await Promise.race([
    runtime.prompt(id, 'Use only the fixed synthetic planning sequence.'),
    new Promise((_, reject) => setTimeout(() => reject(new Error('PROBE_TIMEOUT')), 45000).unref()),
  ]);
  assert.equal(outcome.status, 'completed');
  assert.equal(evidence.planningToolsExposed, true);
  assert.equal(evidence.unexpectedApprovals, 0);
  assert.equal(toolResults.size, actions.length);
  assert.equal([...toolResults.values()].every(Boolean), true);
  const states = plans.map(plan => plan.map(item => item.status));
  const has = expected => states.some(actual => JSON.stringify(actual) === JSON.stringify(expected));
  evidence.twoTasksCreated = has(['pending', 'pending']);
  evidence.inProgressProjected = has(['in_progress', 'pending']) && has(['completed', 'in_progress']);
  evidence.completedProjected = has(['completed', 'completed']);
  assert.equal(evidence.twoTasksCreated, true);
  assert.equal(evidence.inProgressProjected, true);
  assert.equal(evidence.completedProjected, true);
  evidence.planEvents = plans.length;
  evidence.syntheticModelCalls = requestCount;
  evidence.successfulNativePlanningTools = actions.length;
  evidence.result = 'passed';
  console.log(JSON.stringify(evidence));
} catch (error) {
  console.log(JSON.stringify({ ...evidence, stage, syntheticModelCalls: requestCount, planEvents: plans.length,
    nativeToolResults: toolResults.size, result: 'failed', failure: error.code === 'ERR_ASSERTION' ? 'ASSERTION'
      : error.message === 'PROBE_TIMEOUT' ? 'TIMEOUT' : 'PROBE_FAILED' }));
  process.exitCode = 1;
} finally {
  await runtime?.stop().catch(() => {});
  await new Promise(resolve => server.close(resolve));
  await rm(root, { recursive: true, force: true });
  for (const key of Object.keys(process.env)) delete process.env[key];
  Object.assign(process.env, inheritedEnv);
}
