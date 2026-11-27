// Opt-in verification with the installed Agent SDK, synthetic credentials and loopback endpoints.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { loadConfig } from '../src/config.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';

const sdkRoot = process.argv[2];
if (!sdkRoot) throw new Error('Pass the path to the installed @anthropic-ai/claude-agent-sdk.');
const root = await mkdtemp(path.join(tmpdir(), 'hh-claude-follow-'));
const profile = path.join(root, 'profile'), home = path.join(root, 'receiver'), workspace = path.join(root, 'workspace');
const accountHome = path.join(root, 'account'), configFile = path.join(root, 'receiver.json');
const settingsFile = path.join(profile, 'settings.json');
const key = 'FIXED_SYNTHETIC_CLAUDE_PROFILE_KEY', hubToken = 'FIXED_SYNTHETIC_HUB_TOKEN';
const inherited = { ...process.env };
let runtime, stage = 'setup', expectation, modelRequests = 0;

const server = createServer(async (request, response) => {
  if (request.method !== 'POST') { response.writeHead(405).end(); return; }
  const chunks = [];
  for await (const chunk of request) chunks.push(chunk);
  let body;
  try { body = JSON.parse(Buffer.concat(chunks)); } catch { response.writeHead(400).end(); return; }
  if (request.url === '/mcp') {
    if (body.id === undefined) { response.writeHead(202).end(); return; }
    const result = body.method === 'initialize'
      ? { protocolVersion: body.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'synthetic-hub', version: '1' } }
      : body.method === 'tools/list' ? { tools: [] } : {};
    response.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ jsonrpc: '2.0', id: body.id, result }));
    return;
  }
  if (request.url?.startsWith('/anthropic/v1/messages/count_tokens')) {
    response.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ input_tokens: 1 })); return;
  }
  if (!request.url?.startsWith('/anthropic/v1/messages')) { response.writeHead(403).end(); return; }
  const authMatches = expectation.bearer
    ? request.headers.authorization === `Bearer ${key}` && request.headers['x-api-key'] === undefined
    : request.headers['x-api-key'] === key && request.headers.authorization === undefined;
  if (body.model !== expectation.model || !authMatches) {
    response.writeHead(401, { 'content-type': 'application/json' }).end(JSON.stringify({ type: 'error',
      error: { type: 'authentication_error', message: 'Synthetic profile did not match.' } })); return;
  }
  modelRequests++;
  const message = { id: `synthetic-${modelRequests}`, type: 'message', role: 'assistant', model: body.model,
    content: [], stop_reason: null, stop_sequence: null, usage: { input_tokens: 1, output_tokens: 0 } };
  const content = { type: 'text', text: 'Synthetic profile loaded.' };
  if (body.stream !== true) {
    response.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ ...message,
      content: [content], stop_reason: 'end_turn', usage: { input_tokens: 1, output_tokens: 1 } })); return;
  }
  response.writeHead(200, { 'content-type': 'text/event-stream' });
  const emit = (type, fields = {}) => response.write(`event: ${type}\ndata: ${JSON.stringify({ type, ...fields })}\n\n`);
  emit('message_start', { message });
  emit('content_block_start', { index: 0, content_block: { type: 'text', text: '' } });
  emit('content_block_delta', { index: 0, delta: { type: 'text_delta', text: content.text } });
  emit('content_block_stop', { index: 0 });
  emit('message_delta', { delta: { stop_reason: 'end_turn', stop_sequence: null }, usage: { output_tokens: 1 } });
  emit('message_stop');
  response.end();
});
server.on('connect', (_request, socket) => socket.end('HTTP/1.1 403 Forbidden\r\n\r\n'));
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const url = `http://127.0.0.1:${server.address().port}`;
try {
  await Promise.all([profile, workspace, accountHome].map(directory => mkdir(directory)));
  for (const name of Object.keys(process.env)) delete process.env[name];
  Object.assign(process.env, { PATH: inherited.PATH, HOME: accountHome, USERPROFILE: accountHome, TMPDIR: root,
    XDG_CONFIG_HOME: path.join(accountHome, '.config'), PROFILE_TEST_HUB_TOKEN: hubToken,
    CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC: '1', DISABLE_TELEMETRY: '1', DISABLE_ERROR_REPORTING: '1',
    DISABLE_AUTOUPDATER: '1', CLAUDE_CODE_DISABLE_AUTO_MEMORY: '1',
    HTTP_PROXY: url, HTTPS_PROXY: url, ALL_PROXY: url, NO_PROXY: '127.0.0.1,localhost',
    http_proxy: url, https_proxy: url, all_proxy: url, no_proxy: '127.0.0.1,localhost' });
  const sdk = await import(pathToFileURL(path.join(sdkRoot, 'sdk.mjs')).href);
  const receiver = JSON.stringify({ hub: { base_url: url, token_env: 'PROFILE_TEST_HUB_TOKEN' },
    claude: { home, workspace, model: 'sonnet', reasoning_effort: 'low' }, native_follow: { home: profile, profile: null } });
  await writeFile(configFile, receiver);
  for (const expected of [{ model: 'synthetic-profile-one', bearer: false }, { model: 'synthetic-profile-two', bearer: true }]) {
    expectation = expected;
    const settings = JSON.stringify({ env: { ANTHROPIC_BASE_URL: `${url}/anthropic`, ANTHROPIC_MODEL: expected.model,
      [expected.bearer ? 'ANTHROPIC_AUTH_TOKEN' : 'ANTHROPIC_API_KEY']: key } });
    await writeFile(settingsFile, settings);
    if (!expected.bearer) {
      stage = 'detect';
      const adapter = fileURLToPath(new URL('../src/native-cli.mjs', import.meta.url));
      const output = execFileSync(process.execPath, [adapter, 'detect', configFile], { encoding: 'utf8',
        env: { ...process.env, CLAUDE_CONFIG_DIR: profile } });
      assert.deepEqual(JSON.parse(output), { sources: [{ home: profile, profile: null, label: profile, providers: [], credentials: 'unknown' }] });
    }
    stage = expected.bearer ? 'restart' : 'start';
    const config = await loadConfig(configFile);
    runtime = new NativeRuntime({ ...config.claude, stateDir: config.stateDir, token: config.hub.token, hubUrl: config.hub.baseUrl,
      sdk, log: () => {} });
    await runtime.start();
    stage = expected.bearer ? 'reloaded-turn' : 'initial-turn';
    const before = modelRequests;
    const id = await runtime.open();
    const outcome = await Promise.race([runtime.prompt(id, 'Reply with the fixed synthetic text.'),
      new Promise((_, reject) => setTimeout(() => reject(new Error('PROBE_TIMEOUT')), 40000).unref())]);
    assert.equal(outcome.status, 'completed');
    assert.ok(modelRequests > before);
    await runtime.stop();
    assert.equal(await readFile(settingsFile, 'utf8'), settings);
    assert.equal(await readFile(configFile, 'utf8'), receiver);
  }
  console.log(JSON.stringify({ result: 'passed', version: runtime.version, nativeProfileStarts: 2, syntheticModelCalls: modelRequests }));
} catch (error) {
  console.log(JSON.stringify({ result: 'failed', stage, syntheticModelCalls: modelRequests,
    code: error.code ?? (error.message === 'PROBE_TIMEOUT' ? 'PROBE_TIMEOUT' : 'PROBE_FAILED') }));
  process.exitCode = 1;
} finally {
  await runtime?.stop().catch(() => {});
  await new Promise(resolve => server.close(resolve));
  await rm(root, { recursive: true, force: true });
  for (const name of Object.keys(process.env)) delete process.env[name];
  Object.assign(process.env, inherited);
}
