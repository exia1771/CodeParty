// Native ACP probe: disposable HOME, synthetic loopback API, no user data or real credentials.
import { createServer } from 'node:http';
import { spawn } from 'node:child_process';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { AcpPeer } from '../../src/native/peer.mjs';
import { NativeRuntime } from '../../src/native/runtime.mjs';
import { RouteInsights } from '../../../codex-app-server/src/insights.mjs';
import assert from 'node:assert/strict';

const executable = process.argv[2];
const checkBreakdown = process.argv.includes('--breakdown');
if (!executable) throw new Error('Expected agy executable');
const home = await mkdtemp(path.join(tmpdir(), 'hh-agy-usage-'));
await writeFile(path.join(home, 'synthetic.txt'), 'Synthetic read fixture.\n');
const evidence = { realModelRequests: 0, credentialsCopied: false, requests: 0, stages: [] };
const shape = value => value === null ? null : Array.isArray(value) ? value.map(shape).slice(0, 5)
  : typeof value === 'object' ? Object.fromEntries(Object.entries(value).map(([key, item]) => [key, shape(item)]))
    : typeof value === 'number' ? value : typeof value;
let stage, child, peer;
const server = createServer(async (request, response) => {
  for await (const chunk of request) { /* discard synthetic input */ }
  evidence.requests++;
  const payload = { candidates: [{ content: { role: 'model', parts: [{ text: 'Synthetic complete.' }] }, finishReason: 'STOP' }],
    usageMetadata: { promptTokenCount: 1000, candidatesTokenCount: 100, cachedContentTokenCount: 700,
      thoughtsTokenCount: 20, totalTokenCount: 1120 } };
  if (stage?.name === 'multi' && !stage.functionSent) {
    stage.functionSent = true;
    payload.candidates[0].content.parts = [{ functionCall: { name: 'read_file', args: { FilePath: path.join(home, 'synthetic.txt') } } }];
  }
  const stream = request.url.includes('streamGenerateContent');
  response.writeHead(200, { 'content-type': stream ? 'text/event-stream' : 'application/json' });
  response.end(stream ? `data: ${JSON.stringify(payload)}\n\n` : JSON.stringify(payload));
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const base = `http://127.0.0.1:${server.address().port}`;
try {
  child = spawn(executable, ['acp', '--stdio', '--disable-telemetry', '--gemini-dir', path.join(home, '.gemini'),
    '--app-data-dir', 'antigravity-cli', '--cloud_code_endpoint', base, '--log-file', path.join(home, 'agy.log')], {
    cwd: home, env: { HOME: home, PATH: process.env.PATH, AGY_CLI_DISABLE_AUTO_UPDATE: 'true', GEMINI_API_KEY: 'synthetic-loopback-key',
      GOOGLE_GEMINI_BASE_URL: base, NO_PROXY: '127.0.0.1,localhost', HTTP_PROXY: 'http://127.0.0.1:9', HTTPS_PROXY: 'http://127.0.0.1:9' },
    stdio: ['pipe', 'pipe', 'pipe'],
  });
  child.stderr.resume();
  peer = new AcpPeer(child.stdout, child.stdin);
  child.on('exit', () => peer.close());
  peer.on('notification', frame => {
    if (!stage) return;
    const update = frame.params?.update;
    if (update?.sessionUpdate === 'usage_update') stage.usage.push(shape(update));
    else stage.kinds[update?.sessionUpdate ?? frame.method] = (stage.kinds[update?.sessionUpdate ?? frame.method] ?? 0) + 1;
  });
  peer.on('request', (frame, respond) => respond({ outcome: { outcome: 'cancelled' } }));
  const init = await peer.request('initialize', { protocolVersion: 1, clientInfo: { name: 'hh-usage-probe', version: '1' }, clientCapabilities: {} }, 10000);
  evidence.version = init.agentInfo?.version;
  evidence.capabilities = shape(init.agentCapabilities);
  await peer.request('authenticate', { methodId: 'gemini-api-key', _meta: { apiKey: 'synthetic-loopback-key' } }, 10000);
  const session = await peer.request('session/new', { cwd: home, mcpServers: [] }, 10000);
  evidence.newSessionKeys = Object.keys(session);
  for (const name of ['first', 'second', 'multi', 'load', 'context-command']) {
    stage = { name, usage: [], kinds: {} };
    evidence.stages.push(stage);
    const result = await peer.request(name === 'load' ? 'session/load' : 'session/prompt', {
      sessionId: session.sessionId, ...(name === 'load' ? { cwd: home, mcpServers: [] }
        : { prompt: [{ type: 'text', text: name === 'context-command' ? '/context' : 'Synthetic usage probe.' }] }),
    }, 20000);
    stage.result = { keys: Object.keys(result), ...(result.usage ? { usage: shape(result.usage) } : {}) };
    if (name === 'multi') {
      assert.equal(result.usage.inputTokens, 600);
      assert.equal(result.usage.cachedReadTokens, 1400);
      assert.equal(result.usage.totalTokens, 2240);
    }
  }
  const runtime = new NativeRuntime({ peer, home, workspace: home, apiKey: 'synthetic-loopback-key', writeMcpConfig: false });
  if (checkBreakdown) runtime.setEntries({ receiver_runtime: true, receiver_runtime_v2: true });
  const views = new Map();
  const view = id => {
    if (!views.has(id)) views.set(id, new RouteInsights({ source: 'antigravity', freshSession: !runtime.wasResumed(id) }));
    return views.get(id);
  };
  runtime.on('usage', event => view(event.threadId).setUsage(event));
  runtime.on('native-turn-started', event => view(event.threadId).beginNativeTurn(event));
  await runtime.start();
  let id = await runtime.open({ cwd: home });
  evidence.adapter = [];
  for (const name of ['fresh', 'restored']) {
    if (name === 'restored') {
      await runtime.close(id, { keepNative: true });
      id = await runtime.open({ savedThreadId: id, cwd: home });
    }
    view(id).startTurn();
    await runtime.prompt(id, 'Synthetic adapter usage probe.');
    view(id).endTurn();
    const block = view(id).block({ sessionUsage: true, runtimeV2: checkBreakdown });
    assert.equal(block.usage.input_tokens.value, 1000);
    assert.equal(block.usage.cached_input_tokens.value, 700);
    if (name === 'restored') assert.equal(block.session_usage, undefined);
    else assert.equal(block.session_usage.input_tokens.value, 1000);
    if (checkBreakdown) {
      for (const key of ['system_tokens', 'tools_tokens', 'message_tokens']) assert.ok(block.context.breakdown?.[key].value > 0, key);
      assert.equal(view(id).block().context.breakdown, undefined);
    }
    evidence.adapter.push({ name, usage: block.usage, sessionUsage: block.session_usage ?? null, breakdown: block.context.breakdown });
  }
  await runtime.stop();
  console.log(JSON.stringify(evidence, null, 2));
} finally {
  peer?.close();
  if (child && child.exitCode === null && child.signalCode === null) {
    const exited = new Promise(resolve => child.once('exit', resolve));
    child.kill();
    await exited;
  }
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
  await rm(home, { recursive: true, force: true });
}
