// Opt-in actual SDK/CLI extension probe; from Receiver/claude-code run npm ci,
// then node test/native-unified-extensions-probe.mjs. The pinned SDK 0.3.319
// starts CLI 2.1.319 with a dedicated temporary home and loopback-only synthetic
// model/MCP server. No account, production Hub, or real model/tool calls.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { tmpdir } from 'node:os';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { loadExtensionDefinitions, nativeExtensionName } from '../../common/extensions.mjs';
const root = await mkdtemp(path.join(tmpdir(), 'hh-claude-unified-test-'));
const home = path.join(root, 'home'), workspace = path.join(root, 'workspace');
const stateDir = path.join(root, 'state'), cacheDir = path.join(root, 'cache');
const skillDir = path.join(root, 'skills', 'probe');
for (const dir of [home, workspace, stateDir, cacheDir, skillDir]) await mkdir(dir, { recursive: true });
await writeFile(path.join(skillDir, 'SKILL.md'), '---\nname: probe-unified\ndescription: Synthetic extension fixture.\n---\nFixed synthetic skill.\n');
const savedEnv = { ...process.env };
let runtime, stage = 'setup', syntheticCalls = 0, mcpList = 0, unexpectedMcpCalls = 0;
const evidence = { isolated: true, realModelCalls: 0 };
const server = createServer(async (req, res) => {
  let raw = '';
  for await (const chunk of req) {
    raw += chunk;
    if (raw.length > 4 * 1024 * 1024) { res.writeHead(413).end(); return; }
  }
  if (req.url === '/mcp' || req.url === '/probe-mcp') {
    if (req.method !== 'POST') { res.writeHead(req.method === 'GET' ? 405 : 200).end(); return; }
    let rpc; try { rpc = JSON.parse(raw); } catch { res.writeHead(400).end(); return; }
    if (rpc.id === undefined) { res.writeHead(202).end(); return; }
    if (req.url === '/probe-mcp' && rpc.method === 'tools/list') mcpList++;
    if (rpc.method === 'tools/call') {
      unexpectedMcpCalls++;
      res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ jsonrpc: '2.0', id: rpc.id,
        error: { code: -32601, message: 'Synthetic probe does not execute MCP tools' } }));
      return;
    }
    const result = rpc.method === 'initialize'
      ? { protocolVersion: rpc.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'synthetic', version: '1' } }
      : rpc.method === 'tools/list' ? { tools: [{ name: 'probe_tool', description: 'Synthetic no-op; never invoked.', inputSchema: { type: 'object', properties: {} } }] }
      : rpc.method === 'resources/list' ? { resources: [] }
      : rpc.method === 'resources/templates/list' ? { resourceTemplates: [] }
      : rpc.method === 'prompts/list' ? { prompts: [] } : {};
    res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ jsonrpc: '2.0', id: rpc.id, result }));
    return;
  }
  if (req.url?.includes('/messages/count_tokens')) {
    res.writeHead(200, { 'content-type': 'application/json' }).end('{"input_tokens":1}'); return;
  }
  if (!req.url?.startsWith('/v1/messages')) { res.writeHead(403).end(); return; }
  let body; try { body = JSON.parse(raw); } catch { res.writeHead(400).end(); return; }
  syntheticCalls++;
  const model = typeof body.model === 'string' ? body.model : 'claude-opus-5-5';
  const usage = { input_tokens: 1, output_tokens: 1, cache_creation_input_tokens: 0, cache_read_input_tokens: 0 };
  const message = { id: 'synthetic-message-' + syntheticCalls, type: 'message', role: 'assistant', model, stop_reason: 'end_turn', stop_sequence: null, usage, content: [{ type: 'text', text: 'Synthetic complete.' }] };
  if (body.stream !== true) { res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify(message)); return; }
  res.writeHead(200, { 'content-type': 'text/event-stream' });
  const emit = (event, data) => res.write('event: ' + event + '\ndata: ' + JSON.stringify({ type: event, ...data }) + '\n\n');
  emit('message_start', { message: { ...message, content: [], stop_reason: null, usage: { ...usage, output_tokens: 0 } } });
  emit('content_block_start', { index: 0, content_block: { type: 'text', text: '' } });
  emit('content_block_delta', { index: 0, delta: { type: 'text_delta', text: 'Synthetic complete.' } });
  emit('content_block_stop', { index: 0 });
  emit('message_delta', { delta: { stop_reason: 'end_turn', stop_sequence: null }, usage: { output_tokens: 1 } });
  emit('message_stop', {});
  res.end();
});
server.on('connect', (_req, socket) => socket.end('HTTP/1.1 403 Forbidden\r\n\r\n'));
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const url = 'http://127.0.0.1:' + server.address().port;
try {
  for (const key of Object.keys(process.env)) delete process.env[key];
  Object.assign(process.env, { PATH: savedEnv.PATH, HOME: home, USERPROFILE: home, TMPDIR: root,
    CLAUDE_CONFIG_DIR: home, XDG_CONFIG_HOME: path.join(home, '.config'),
    ANTHROPIC_API_KEY: 'FIXED_SYNTHETIC_API_KEY', ANTHROPIC_BASE_URL: url,
    CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC: '1', DISABLE_TELEMETRY: '1', DISABLE_ERROR_REPORTING: '1',
    DISABLE_AUTOUPDATER: '1', CLAUDE_CODE_DISABLE_AUTO_MEMORY: '1',
    HTTP_PROXY: url, HTTPS_PROXY: url, ALL_PROXY: url, NO_PROXY: '127.0.0.1,localhost',
    http_proxy: url, https_proxy: url, all_proxy: url, no_proxy: '127.0.0.1,localhost' });
  const sdk = await import('@anthropic-ai/claude-agent-sdk');
  runtime = new NativeRuntime({ home, workspace, stateDir, cacheDir, token: 'FIXED_SYNTHETIC_HUB_TOKEN', hubUrl: url, sdk });
  runtime.on('approval', approval => approval.respond('decline'));
  stage = 'runtime-start';
  await runtime.start();
  evidence.version = runtime.version;
  assert.equal(runtime.extensionsSupported(), true);
  const intent = ids => ({ catalog_version: runtime.extensions.catalog.version, extension_ids: ids,
    definition_versions: Object.fromEntries(runtime.extensions.catalog.entries.filter(x => ids.includes(x.extension_id)).map(x => [x.extension_id, x.definition_version])) });
  stage = 'empty-open';
  const empty = await runtime.open({extensions: intent([]), allowDynamicExtensions: true});
  assert.equal(runtime.getExtensionsReceipt(empty).state, 'applied');
  assert.equal(mcpList, 0);
  await runtime.close(empty);
  evidence.emptySelection = true;
  stage = 'selected-open';
  const defs = await loadExtensionDefinitions([
    { extension_id: 'probe-mcp', kind: 'mcp', display_name: 'Probe MCP', mcp: { transport: 'http', url: url + '/probe-mcp' } },
    { extension_id: 'probe-skill', kind: 'skill', display_name: 'Probe Skill', skill: { path: path.join(skillDir, 'SKILL.md') } },
  ]);
  runtime.updateExtensions(defs);
  const selected = defs.map(x => x.extension_id);
  const id = await runtime.open({extensions: intent(selected), allowDynamicExtensions: true});
  assert.deepEqual(runtime.getExtensionsReceipt(id).extension_ids, selected);
  assert.equal(runtime.getExtensionsReceipt(id).state, 'applied');
  const mcpName = nativeExtensionName('probe-mcp');
  assert.ok((await runtime.threads.get(id).query.mcpServerStatus()).some(x => x.name === mcpName && x.status === 'connected'));
  assert.ok(mcpList > 0);
  evidence.nativeSelectedMcpAndSkill = true;
  stage = 'synthetic-history';
  const outcome = await runtime.prompt(id, 'Fixed synthetic history; do not call tools.');
  assert.equal(outcome.status, 'completed');
  await runtime.close(id);
  stage = 'historical-unload';
  runtime.updateExtensions([]);
  const resumed = await runtime.open({savedThreadId: id, extensions: intent([]), allowDynamicExtensions: true});
  assert.equal(resumed, id);
  assert.deepEqual(runtime.getExtensionsReceipt(resumed).extension_ids, []);
  assert.ok(!(await runtime.threads.get(resumed).query.mcpServerStatus()).some(x => x.name === mcpName && x.status === 'connected'));
  evidence.historicalUnload = true;
  await runtime.close(resumed);
  assert.equal(unexpectedMcpCalls, 0);
  console.log(JSON.stringify({ ...evidence, syntheticCalls, unexpectedMcpCalls, result: 'passed' }));
} catch (error) {
  console.log(JSON.stringify({ ...evidence, stage, syntheticCalls, result: 'failed', code: error.code ?? error.name, nativeStage: error.nativeStage ?? null }));
  process.exitCode = 1;
} finally {
  await runtime?.stop().catch(() => {});
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
  await rm(root, { recursive: true, force: true });
}
