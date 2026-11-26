// Offline native settings probe: no account, real Hub, or model turn is used.
// node codex-app-server/test/probes/runtime-settings.mjs <absolute-codex-executable> [model effort]
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../../src/native/runtime.mjs';

const executable = process.argv[2];
const requestedModel = process.argv[3] ?? null;
const requestedEffort = process.argv[4] ?? null;
if ((requestedModel === null) !== (requestedEffort === null)) throw new Error('Provide both model and effort.');
if (!executable || !path.isAbsolute(executable)) throw new Error('An absolute Codex executable is required.');
const directory = await mkdtemp(path.join(tmpdir(), 'hh-rc1-native-'));
const home = path.join(directory, 'home');
await mkdir(home);
await writeFile(path.join(home, 'config.toml'), [
  'model_provider = "rc1_offline"',
  '[model_providers.rc1_offline]',
  'name = "Offline RC1 probe"',
  'base_url = "http://127.0.0.1:1/v1"',
  'wire_api = "responses"',
  'requires_openai_auth = false',
  '',
].join('\n'));

// The receiver requires its MCP endpoint at thread creation. This endpoint only
// negotiates the protocol and advertises zero tools; it cannot invoke a model.
const mcp = createServer(async (request, response) => {
  if (request.method !== 'POST') { response.writeHead(405).end(); return; }
  try {
    let body = '';
    for await (const chunk of request) body += chunk;
    const frame = JSON.parse(body);
    if (!('id' in frame)) { response.writeHead(202).end(); return; }
    const result = frame.method === 'initialize'
      ? { protocolVersion: frame.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'rc1-offline-probe', version: '1.0' } }
      : { tools: [] };
    response.writeHead(200, { 'content-type': 'application/json' })
      .end(JSON.stringify({ jsonrpc: '2.0', id: frame.id, result }));
  } catch { response.writeHead(400).end(); }
});
await new Promise(resolve => mcp.listen(0, '127.0.0.1', resolve));
const runtime = new NativeRuntime({ executable, home, workspace: path.join(directory, 'workspace'),
  token: 'synthetic-probe-token', hubUrl: `http://127.0.0.1:${mcp.address().port}` });
try {
  const native = await runtime.start();
  const models = await runtime._modelCatalog();
  const selected = requestedModel ? models.find(model => model.model === requestedModel)
    : models.find(model => model.supportedReasoningEfforts?.length > 1);
  assert.ok(selected, 'The local catalog must provide a model with two effort choices.');
  runtime.options.model = selected.model;
  runtime.options.reasoningEffort = requestedEffort ?? selected.supportedReasoningEfforts[0].reasoningEffort;
  let id = await runtime.open();
  const created = runtime.getMetadata(id);
  const emptyThread = id;
  id = await runtime.reconfigure(id, { model: selected.model,
    reasoningEffort: requestedEffort ?? selected.supportedReasoningEfforts.at(-1).reasoningEffort });
  assert.notEqual(id, emptyThread);
  const emptyReconfigured = runtime.getMetadata(id);
  assert.equal(emptyReconfigured.model, selected.model);
  assert.equal(emptyReconfigured.reasoningEffort, requestedEffort ?? selected.supportedReasoningEfforts.at(-1).reasoningEffort);
  // Persist one fixed synthetic history item through the native history API.
  // This makes the thread resumable without ever starting a model turn.
  await runtime._request('thread/inject_items', { threadId: id, items: [
    { type: 'message', role: 'user', content: [{ type: 'input_text', text: 'Synthetic offline settings probe.' }] },
  ] });
  const persisted = id;
  id = await runtime.reconfigure(id, { model: selected.model,
    reasoningEffort: requestedEffort ?? selected.supportedReasoningEfforts.at(-1).reasoningEffort });
  assert.equal(id, persisted);
  const resumed = runtime.getMetadata(id);
  if (requestedEffort) {
    assert.equal(created.model, requestedModel);
    assert.equal(created.reasoningEffort, requestedEffort);
    assert.equal(resumed.reasoningEffort, requestedEffort);
  } else assert.notEqual(created.reasoningEffort, resumed.reasoningEffort);
  await runtime.close(id);
  console.log(JSON.stringify({ native, created, emptyThreadReconfigured: true, historyThreadIdPreserved: true,
    resumed, resumeBasis: 'synthetic_injected_history', modelTurns: 0 }));
} catch (error) {
  console.error(JSON.stringify({ code: error.code ?? 'PROBE_FAILED' }));
  process.exitCode = 1;
} finally {
  await runtime.stop().catch(() => {});
  await new Promise(resolve => mcp.close(resolve));
  await rm(directory, { recursive: true, force: true });
}
