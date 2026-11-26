// Isolated native startup probe: synthetic credentials/MCP, no real model turns.
// node test/probes/session-start.mjs <absolute-codex-executable> --synthetic-apps
// Optional live read-only MCP check: --hub-url=<url> --hub-token-file=<path>.
// --proxy-env=<path>, --inspect-cwd=<path> and --configured-model mirror an installation.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, writeFile, readFile, readdir, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../../src/native/runtime.mjs';

const executable = process.argv[2];
const option = name => process.argv.find(arg => arg.startsWith(`--${name}=`))?.slice(name.length + 3);
if (!executable || !path.isAbsolute(executable)) throw new Error('Provide an absolute executable path.');
if (option('proxy-env')) {
  const content = await readFile(option('proxy-env'), 'utf8');
  for (const line of content.split('\n')) {
    const match = /^(HTTP_PROXY|HTTPS_PROXY|ALL_PROXY|NO_PROXY|http_proxy|https_proxy|all_proxy|no_proxy|NODE_USE_ENV_PROXY)=(.*)$/.exec(line);
    if (match) process.env[match[1]] = match[2];
  }
}
const windows = process.platform === 'linux' && /\.exe$/i.test(executable);
const directory = await mkdtemp(path.join(windows ? process.cwd() : tmpdir(), 'hh-session-start-'));
const home = path.join(directory, 'home'), workspace = path.join(directory, 'workspace');
await mkdir(home); await mkdir(workspace);
await writeFile(path.join(home, 'config.toml'), [
  'model_provider = "startup_fixture"', 'model = "synthetic-model"',
  '[model_providers.startup_fixture]', 'name = "Offline startup probe"',
  'base_url = "http://127.0.0.1:1/v1"', 'wire_api = "responses"', 'requires_openai_auth = false', '',
].join('\n'));
const calls = [];
const server = createServer(async (request, response) => {
  if (request.method !== 'POST') { response.writeHead(405).end(); return; }
  let raw = ''; for await (const chunk of request) raw += chunk;
  const frame = JSON.parse(raw); calls.push(frame.method);
  if (!('id' in frame)) { response.writeHead(202).end(); return; }
  const result = frame.method === 'initialize'
    ? { protocolVersion: frame.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'startup-fixture', version: '1' } }
    : frame.method === 'resources/list' ? { resources: [] }
    : frame.method === 'resources/templates/list' ? { resourceTemplates: [] }
    : { tools: [{ name: 'fixture_tool', description: 'Synthetic tool.', inputSchema: { type: 'object', properties: {} } }] };
  response.writeHead(200, { 'content-type': 'application/json' })
    .end(JSON.stringify({ jsonrpc: '2.0', id: frame.id, result }));
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
if (process.argv.includes('--synthetic-apps')) {
  const jwt = [Buffer.from(JSON.stringify({ alg: 'none' })).toString('base64url'), Buffer.from(JSON.stringify({
    sub: 'synthetic-probe-user', email: 'probe@example.invalid',
    'https://api.openai.com/auth': { chatgpt_account_id: 'synthetic-probe-account', chatgpt_plan_type: 'plus' },
  })).toString('base64url'), 'synthetic'].join('.');
  await writeFile(path.join(home, 'auth.json'), JSON.stringify({ auth_mode: 'chatgpt', tokens: {
    id_token: jwt, access_token: 'synthetic-offline-access', refresh_token: 'synthetic-offline-refresh', account_id: 'synthetic-probe-account',
  }, last_refresh: new Date().toISOString() }));
  // Keep all account-shaped traffic on the local synthetic server.
  const config = await readFile(path.join(home, 'config.toml'), 'utf8');
  await writeFile(path.join(home, 'config.toml'), `chatgpt_base_url = "http://127.0.0.1:${server.address().port}"\n` + config + '\n[features]\napps = true\n');
}
const toWindows = value => value.replace(/^\/mnt\/([a-z])\//i, (_, drive) => `${drive.toUpperCase()}:\\`).replaceAll('/', '\\');
const liveHub = option('hub-url');
if (Boolean(liveHub) !== Boolean(option('hub-token-file'))) throw new Error('Provide both live Hub URL and token file.');
const runtime = new NativeRuntime({ executable, home, workspace,
  ...(process.argv.includes('--configured-model') ? { model: 'gpt-6.1-sol', reasoningEffort: 'high' } : {}),
  ...(windows ? { windows: { home: toWindows(home), workspace: toWindows(workspace) } } : {}),
  token: liveHub ? (await readFile(option('hub-token-file'), 'utf8')).trim() : 'synthetic-startup-token',
  hubUrl: liveHub ?? `http://127.0.0.1:${server.address().port}` });
const request = runtime._request.bind(runtime);
runtime._request = async (method, ...args) => {
  try { const result = await request(method, ...args); console.log(JSON.stringify({ method, ok: true })); return result; }
  catch (error) { console.log(JSON.stringify({ method, code: error.code })); throw error; }
};
try {
  console.log(JSON.stringify({ native: await runtime.start(), realModelCalls: 0 }));
  const inspected = option('inspect-cwd');
  const actualCwd = inspected && windows ? toWindows(inspected) : inspected;
  if (actualCwd) {
    const result = await runtime._request('skills/list', { cwds: [actualCwd], forceReload: true });
    console.log(JSON.stringify({ workspaceInventory: result?.data?.map(item => ({ skills: item.skills?.length, errors: item.errors?.length })) }));
  }
  const plain = await runtime.open();
  console.log(JSON.stringify({ plain: true }));
  if (process.argv.includes('--synthetic-apps')) {
    const prepare = runtime.extensions.prepare.bind(runtime.extensions);
    runtime.extensions.prepare = async (...args) => {
      const state = await prepare(...args);
      delete state.config.features; // Reproduce the previous implementation.
      return state;
    };
    try {
      await assert.rejects(runtime.open({ extensions: { catalog_version: runtime.extensions.catalog.version,
        extension_ids: [], definition_versions: {} } }), { code: 'EXTENSIONS_UNCONFIRMED' });
      console.log(JSON.stringify({ ambientAppsBaselineRejected: true }));
    } finally { runtime.extensions.prepare = prepare; }
  }
  const managed = await runtime.open({ ...(actualCwd ? { cwd: actualCwd } : {}), extensions: { catalog_version: runtime.extensions.catalog.version,
    extension_ids: [], definition_versions: {} } });
  console.log(JSON.stringify({ managed: runtime.getExtensionsReceipt(managed)?.state === 'applied' }));
  const another = await runtime.open({ extensions: { catalog_version: runtime.extensions.catalog.version, extension_ids: [], definition_versions: {} } });
  console.log(JSON.stringify({ concurrentManaged: runtime.getExtensionsReceipt(another)?.state === 'applied' }));
  await runtime.verifyExtensions(managed);
  await runtime._request('thread/inject_items', { threadId: managed, items: [
    { type: 'message', role: 'user', content: [{ type: 'input_text', text: 'Synthetic offline branch history.' }] },
  ] });
  await runtime.close(managed);
  const resumed = await runtime.open({ savedThreadId: managed, ...(actualCwd ? { cwd: actualCwd } : {}),
    extensions: { catalog_version: runtime.extensions.catalog.version, extension_ids: [], definition_versions: {} } });
  assert.equal(resumed, managed);
  const history = await runtime._request('thread/read', { threadId: resumed, includeTurns: true });
  assert.equal(history.thread.id, managed);
  // Injected ResponseItems do not create model turn boundaries, so thread/read's
  // UI turn projection omits them. Inspect ONLY this fresh probe's rollout to
  // prove the native thread still owns the fixed synthetic history after resume.
  const rollouts = (await readdir(path.join(home, 'sessions'), { recursive: true, withFileTypes: true }))
    .filter(entry => entry.isFile() && entry.name.includes(managed) && entry.name.endsWith('.jsonl'));
  assert.equal(rollouts.length, 1);
  const rollout = path.resolve(rollouts[0].parentPath, rollouts[0].name);
  const relativeRollout = path.relative(path.resolve(home, 'sessions'), rollout);
  assert.ok(relativeRollout && !relativeRollout.startsWith('..') && !path.isAbsolute(relativeRollout));
  assert.ok((await readFile(rollout, 'utf8')).includes('Synthetic offline branch history.'), 'The synthetic rollout item must survive native resume');
  console.log(JSON.stringify({ nativeHistoryPreserved: true, historyBasis: 'synthetic_injected_rollout' }));
  await runtime.close(another);
  await runtime.close(plain);
  await runtime.close(managed);
} catch (error) {
  console.log(JSON.stringify({ failure: error.code ?? 'PROBE_FAILED' })); process.exitCode = 1;
} finally {
  await runtime.stop().catch(() => {});
  server.closeAllConnections(); await new Promise(resolve => server.close(resolve));
  // Only this probe's freshly created temporary directory is removed.
  const expectedRoot = path.resolve(windows ? process.cwd() : tmpdir());
  const cleanupTarget = path.resolve(directory);
  if (path.dirname(cleanupTarget) !== expectedRoot || !path.basename(cleanupTarget).startsWith('hh-session-start-')) throw new Error('Unexpected probe cleanup target');
  await rm(cleanupTarget, { recursive: true, force: true });
  console.log(JSON.stringify({ mcpMethods: calls, realModelCalls: 0 }));
}
