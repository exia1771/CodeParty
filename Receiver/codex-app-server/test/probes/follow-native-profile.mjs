// Test an installed Codex with temporary, preexisting native profiles and a loopback model.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { loadConfig } from '../../src/config.mjs';
import { NativeRuntime } from '../../src/native/runtime.mjs';

const executable = process.argv[2];
if (!executable || !path.isAbsolute(executable)) throw new Error('Provide the installed Codex executable path.');
const windowsThroughWsl = process.platform === 'linux' && /\.exe$/i.test(executable);
const temporary = windowsThroughWsl ? process.argv[3] : os.tmpdir();
if (windowsThroughWsl && !/^\/mnt\/[a-z](?:\/|$)/i.test(temporary ?? '')) {
  throw new Error('Provide a temporary directory on a mounted Windows drive.');
}
const root = await mkdtemp(path.join(temporary, 'hh-codex-follow-probe-'));
const hubToken = 'synthetic-follow-hub-token';
const observations = [];
const profiles = [
  { id: 'cc_switch_fixture', model: 'file-backed-profile-model', key: 'synthetic-profile-api-key', nativeApiLogin: true },
  { id: 'standalone_fixture', model: 'native-standalone-model', key: 'synthetic-standalone-model-key', nativeApiLogin: false },
];
// No credentials from this test process can shadow the two fixture profiles.
for (const name of Object.keys(process.env)) {
  if (/^(OPENAI_|CODEX_API_KEY$|CODEX_OSS_BASE_URL$)/i.test(name)) delete process.env[name];
}
const server = createServer(async (request, response) => {
  try {
    let body = '';
    for await (const chunk of request) body += chunk;
    if (request.url === '/mcp') {
      observations.push({ type: 'hub', authorized: request.headers.authorization === 'Bearer ' + hubToken });
      if (request.method !== 'POST') return response.writeHead(405).end();
      const frame = JSON.parse(body);
      if (!('id' in frame)) return response.writeHead(202).end();
      const result = frame.method === 'initialize' ? { protocolVersion: frame.params.protocolVersion,
        capabilities: { tools: {} }, serverInfo: { name: 'loopback-profile-probe', version: '1' } } : { tools: [] };
      return response.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ jsonrpc: '2.0', id: frame.id, result }));
    }
    const profile = profiles.find(item => request.url === '/' + item.id + '/v1/responses');
    if (!profile || request.method !== 'POST') return response.writeHead(404).end();
    const authorized = request.headers.authorization === 'Bearer ' + profile.key;
    const model = JSON.parse(body).model === profile.model;
    observations.push({ type: 'model', profile: profile.id, authorized, model,
      cleanBody: ![hubToken, ...profiles.map(item => item.key)].some(secret => body.includes(secret)) });
    if (!authorized || !model) return response.writeHead(401).end();
    const item = { id: 'msg_fixture', type: 'message', role: 'assistant', status: 'completed', phase: 'final_answer',
      content: [{ type: 'output_text', text: 'Synthetic native follow reply', annotations: [] }] };
    const result = { id: 'resp_fixture', object: 'response', created_at: 1, model: profile.model,
      status: 'completed', output: [item], usage: { input_tokens: 4, output_tokens: 3, total_tokens: 7 } };
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    const send = (type, fields) => response.write('event: ' + type + '\ndata: ' + JSON.stringify({ type, ...fields }) + '\n\n');
    send('response.created', { response: { ...result, status: 'in_progress', output: [] } });
    send('response.output_item.added', { output_index: 0, item: { ...item, status: 'in_progress', content: [] } });
    send('response.output_item.done', { output_index: 0, item });
    send('response.completed', { response: result });
    response.end();
  } catch { response.writeHead(500).end(); }
});
await new Promise((resolve, reject) => {
  server.once('error', reject);
  server.listen(0, '127.0.0.1', resolve);
});
const url = 'http://127.0.0.1:' + server.address().port;
const configFile = path.join(root, 'receiver.json');
const privateHome = path.join(root, 'receiver-home'), workspace = path.join(root, 'workspace');
let runtime, version;
try {
  await mkdir(privateHome); await mkdir(workspace);
  for (const profile of profiles) {
    const home = path.join(root, profile.id);
    await mkdir(home);
    const nativeFile = path.join(home, 'config.toml');
    const authFile = path.join(home, 'auth.json');
    const auth = profile.nativeApiLogin ? JSON.stringify({ OPENAI_API_KEY: profile.key }) : null;
    const native = [
      'model = ' + JSON.stringify(profile.model), 'model_provider = ' + JSON.stringify(profile.id),
      'cli_auth_credentials_store = "file"',
      '[model_providers.' + profile.id + ']',
      'name = "Synthetic external profile"',
      'base_url = ' + JSON.stringify(url + '/' + profile.id + '/v1'),
      'wire_api = "responses"', 'supports_websockets = false',
      'requires_openai_auth = ' + profile.nativeApiLogin,
      ...(auth === null ? ['experimental_bearer_token = ' + JSON.stringify(profile.key)] : []),
      '[analytics]', 'enabled = false', '[feedback]', 'enabled = false', '[otel]', 'exporter = "none"', '',
    ].join('\n');
    await writeFile(nativeFile, native, { mode: 0o600 });
    if (auth !== null) await writeFile(authFile, auth, { mode: 0o600 });
    const raw = { hub: { base_url: url }, native_follow: { home, profile: null },
      codex: { executable, home: privateHome, workspace, model: 'old-receiver-model', reasoning_effort: 'high', default_speed: 'fast' } };
    await writeFile(configFile, JSON.stringify(raw));
    const config = await loadConfig(configFile, { HARNESSHUB_TOKEN: hubToken });
    assert.equal(config.codex.home, home);
    assert.equal(config.stateDir, path.join(privateHome, 'connector-state'));
    runtime = new NativeRuntime({ ...config.codex, hubUrl: url, token: hubToken, stateDir: config.stateDir });
    version = (await runtime.start()).version;
    const thread = await runtime.open();
    assert.equal(runtime.getMetadata(thread).model, profile.model);
    assert.equal(runtime.getMetadata(thread).modelProvider, profile.id);
    assert.equal((await runtime.prompt(thread, 'Synthetic loopback profile verification.')).status, 'completed');
    await runtime.stop();
    assert.equal(await readFile(nativeFile, 'utf8'), native);
    if (auth !== null) assert.equal(await readFile(authFile, 'utf8'), auth);
    assert.ok(!JSON.stringify(config).includes(profile.key));
    runtime = null;
  }
  const calls = observations.filter(item => item.type === 'model');
  assert.deepEqual(calls.map(item => item.profile), profiles.map(item => item.id));
  assert.ok(calls.every(item => item.authorized && item.model && item.cleanBody));
  assert.ok(observations.some(item => item.type === 'hub'));
  assert.ok(observations.filter(item => item.type === 'hub').every(item => item.authorized));
  console.log(JSON.stringify({ version, followedProfiles: calls.length, nativeModel: true, fileBackedAuthentication: true,
    separateHubState: true, originalsPreserved: true }));
} catch (error) {
  console.error(JSON.stringify({ version: version ?? null, failed: error.code ?? error.name, observations }));
  process.exitCode = 1;
} finally {
  await runtime?.stop().catch(() => {});
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
  const resolved = await realpath(root);
  assert.equal(path.dirname(resolved), await realpath(temporary));
  assert.match(path.basename(resolved), /^hh-codex-follow-probe-/);
  await rm(resolved, { recursive: true, force: true, maxRetries: 3 });
}
