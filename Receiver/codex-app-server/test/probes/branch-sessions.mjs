// Native branch lifecycle only; no real credentials or model requests.
// node test/probes/branch-sessions.mjs <absolute-codex-executable>
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, writeFile, readFile, readdir, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../../src/native/runtime.mjs';

const executable = process.argv[2];
if (!executable || !path.isAbsolute(executable)) throw new Error('Provide an absolute executable path.');
const windows = process.platform === 'linux' && /\.exe$/i.test(executable);
const root = path.resolve(windows ? process.cwd() : tmpdir());
const directory = await mkdtemp(path.join(root, 'hh-branch-lifecycle-'));
const home = path.join(directory, 'home'), workspace = path.join(directory, 'workspace');
await mkdir(home); await mkdir(workspace);
await writeFile(path.join(home, 'config.toml'), [
  'model_provider = "branch_fixture"', 'model = "synthetic-model"',
  '[model_providers.branch_fixture]', 'name = "Offline branch fixture"',
  'base_url = "http://127.0.0.1:1/v1"', 'wire_api = "responses"', 'requires_openai_auth = false', '',
].join('\n'));
const toWindows = value => value.replace(/^\/mnt\/([a-z])\//i, (_, drive) => `${drive.toUpperCase()}:\\`).replaceAll('/', '\\');
const server = createServer(async (request, response) => {
  if (request.method !== 'POST') { response.writeHead(405).end(); return; }
  let raw = ''; for await (const chunk of request) raw += chunk;
  const frame = JSON.parse(raw);
  if (!('id' in frame)) { response.writeHead(202).end(); return; }
  const result = frame.method === 'initialize'
    ? { protocolVersion: frame.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'branch-fixture', version: '1' } }
    : frame.method === 'resources/list' ? { resources: [] }
    : frame.method === 'resources/templates/list' ? { resourceTemplates: [] }
    : { tools: [{ name: 'fixture_tool', description: 'Synthetic tool.', inputSchema: { type: 'object', properties: {} } }] };
  response.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ jsonrpc: '2.0', id: frame.id, result }));
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const runtime = new NativeRuntime({ executable, home, workspace,
  ...(windows ? { windows: { home: toWindows(home), workspace: toWindows(workspace) } } : {}),
  token: 'synthetic-branch-token', hubUrl: `http://127.0.0.1:${server.address().port}` });
try {
  const native = await runtime.start();
  const first = await runtime.open(), second = await runtime.open();
  assert.notEqual(first, second);
  for (const [threadId, label] of [[first, 'A'], [second, 'B']]) {
    await runtime._request('thread/inject_items', { threadId, items: [
      { type: 'message', role: 'user', content: [{ type: 'input_text', text: `Synthetic branch ${label} history.` }] },
    ] });
  }
  await runtime.close(first); // thread/unsubscribe, while the other remains active.
  assert.equal((await runtime._request('thread/read', { threadId: second, includeTurns: true })).thread.id, second);
  assert.equal(await runtime.open({ savedThreadId: first }), first);
  assert.equal((await runtime._request('thread/read', { threadId: first, includeTurns: true })).thread.id, first);
  const sessionsRoot = path.resolve(home, 'sessions');
  const files = await readdir(sessionsRoot, { recursive: true, withFileTypes: true });
  for (const [threadId, label] of [[first, 'A'], [second, 'B']]) {
    const rollouts = files.filter(entry => entry.isFile() && entry.name.includes(threadId) && entry.name.endsWith('.jsonl'));
    assert.equal(rollouts.length, 1);
    const file = path.resolve(rollouts[0].parentPath, rollouts[0].name), relative = path.relative(sessionsRoot, file);
    assert.ok(relative && !relative.startsWith('..') && !path.isAbsolute(relative));
    const body = await readFile(file, 'utf8');
    assert.ok(body.includes(`Synthetic branch ${label} history.`));
    assert.ok(!body.includes(`Synthetic branch ${label === 'A' ? 'B' : 'A'} history.`));
  }
  console.log(JSON.stringify({ native, concurrentThreads: true, unsubscribeAndResume: true,
    isolatedSyntheticHistory: true, realModelCalls: 0 }));
} catch (error) {
  console.log(JSON.stringify({ failure: error.code ?? 'PROBE_FAILED', method: error.nativeMethod,
    nativeCode: error.nativeCode, stage: error.nativeStage, realModelCalls: 0 }));
  process.exitCode = 1;
} finally {
  await runtime.stop().catch(() => {});
  server.closeAllConnections(); await new Promise(resolve => server.close(resolve));
  const target = path.resolve(directory);
  if (path.dirname(target) !== root || !path.basename(target).startsWith('hh-branch-lifecycle-')) throw new Error('Unexpected cleanup target.');
  await rm(target, { recursive: true, force: true });
}
