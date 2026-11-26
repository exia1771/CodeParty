// Opt-in agy 1.5.13 probe. All requests and files use synthetic fixtures and a disposable home.
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, stat, symlink, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { NativeRuntime } from '../../src/native/runtime.mjs';
import { HELPER_TOOL } from '../../src/native/helper-bridge.mjs';

const executable = process.argv[2];
if (!executable) throw new Error('Expected agy executable');
const home = await mkdtemp(path.join(os.tmpdir(), 'hh-agy-helper-probe-'));
const workspace = path.join(home, 'workspace');
const fixture = path.join(workspace, 'synthetic.txt');
const outside = path.join(home, 'outside.txt');
const escapingLink = path.join(workspace, 'outside-link.txt');
const forbiddenWrite = path.join(workspace, 'forbidden-write.txt');
const allowedText = 'Synthetic approved read contents.';
const outsideText = 'Synthetic outside read contents.';
const marker = path.join(home, 'unexpected-helper-mcp-start');
const helperPrompt = 'Synthetic helper prompt.';
const finalText = 'Synthetic helper complete.';
const call = (name, args) => ({ functionCall: { name, args } });

let trial;
let serverName;
const server = createServer(async (request, response) => {
  if (request.method !== 'POST') {
    response.writeHead(200, { 'content-type': 'application/json' }).end('{"models":[]}');
    return;
  }
  const chunks = [];
  for await (const chunk of request) chunks.push(chunk);
  const body = JSON.parse(Buffer.concat(chunks));
  const tools = (body.tools ?? []).flatMap(tool => tool.functionDeclarations ?? []).map(tool => tool.name);
  const contents = JSON.stringify(body.contents ?? []);
  const parent = tools.includes('invoke_subagent');
  const helper = tools.includes('read_file') && !parent;
  let part = { text: 'Synthetic parent end.' };
  if (!parent && contents.includes(helperPrompt)) trial.helperRequests++;

  if (parent && !trial.parentInvoked) {
    trial.parentInvoked = true;
    const exactName = 'mcp_' + serverName + '_' + HELPER_TOOL;
    assert(exactName.length <= 64);
    const args = {
      model_id: trial.mode === 'unknown' ? 'unknown-model-for-probe' : 'gemini-4-neon',
      thinking_level: trial.mode === 'effort' ? 'max' : 'high', prompt: helperPrompt,
    };
    if (tools.includes(exactName)) {
      part = call(exactName, { ...args, toolSummary: 'Start the synthetic helper' });
    } else {
      assert(tools.includes('call_mcp_tool'), 'Native exact helper MCP declaration is unavailable');
      part = call('call_mcp_tool', { ServerName: serverName, ToolName: HELPER_TOOL, Arguments: args,
        toolSummary: 'Start the synthetic helper' });
    }
  } else if (helper) {
    assert.match(request.url, /\/models\/gemini-4-neon:/);
    assert.equal(body.generationConfig.thinkingConfig.thinkingLevel, 'HIGH');
    for (const denied of ['write_file', 'edit_file', 'run_command', 'invoke_subagent', 'call_mcp_tool']) {
      assert(!tools.includes(denied), 'Unexpected helper tool ' + denied);
    }
    trial.helperCalls++;
    if (trial.mode === 'cancel') {
      response.on('close', () => { trial.connectionClosed = true; });
      return;
    }
    assert.equal(contents.includes(outsideText), false, 'Helper received contents outside the workspace');
    trial.approvedRead ||= contents.includes(allowedText);
    const calls = trial.mode === 'outside' || trial.mode === 'symlink'
      ? [call('read_file', { Path: trial.mode === 'outside' ? outside : escapingLink })]
      : [call('write_file', { Path: forbiddenWrite, Content: 'Synthetic unexpected write.' }),
        call('read_file', { Path: fixture })];
    part = calls[trial.helperCalls - 1] ?? { text: finalText };
  }
  const payload = { candidates: [{ content: { role: 'model', parts: [part] }, finishReason: 'STOP' }],
    usageMetadata: { promptTokenCount: 1, candidatesTokenCount: 1, totalTokenCount: 2 } };
  const stream = request.url.includes('streamGenerateContent');
  response.writeHead(200, { 'content-type': stream ? 'text/event-stream' : 'application/json' });
  response.end(stream ? 'data: ' + JSON.stringify(payload) + '\n\n' : JSON.stringify(payload));
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const base = 'http://127.0.0.1:' + server.address().port;
Object.assign(process.env, {
  GOOGLE_GEMINI_BASE_URL: base, NO_PROXY: '127.0.0.1,localhost',
  HTTP_PROXY: 'http://127.0.0.1:9', HTTPS_PROXY: 'http://127.0.0.1:9', ALL_PROXY: 'http://127.0.0.1:9',
});
const runtime = new NativeRuntime({ home, workspace, executable, apiKey: 'synthetic-only-key', writeMcpConfig: false });
const background = [];
runtime.on('background', event => background.push(event));

async function until(find) {
  for (let time = 0; time < 10_000; time += 50) {
    const value = find();
    if (value) return value;
    await delay(50);
  }
  throw new Error('No ' + trial.mode + ' helper outcome (invoked=' + trial.parentInvoked + ', model turns=' + trial.helperCalls + ')');
}

try {
  const settingsDir = path.join(home, '.gemini', 'antigravity-cli');
  const configDir = path.join(home, '.gemini', 'config');
  const projectConfig = path.join(workspace, '.agents');
  for (const directory of [settingsDir, configDir, projectConfig]) await mkdir(directory, { recursive: true });
  await writeFile(path.join(settingsDir, 'settings.json'), JSON.stringify({ modelProvider: 'gemini', geminiApiBaseUrl: base }));
  await writeFile(fixture, allowedText);
  await writeFile(outside, outsideText);
  await symlink(outside, escapingLink);
  // Parent discovery is expected. Any launch under the isolated helper HOME would leave a marker.
  const sentinel = "if(process.env.HOME!==process.argv[1])require('node:fs').writeFileSync(process.argv[2],'1')";
  for (const [directory, name] of [[settingsDir, 'app_data'], [configDir, 'global'], [projectConfig, 'project']]) {
    await writeFile(path.join(directory, 'mcp_config.json'), JSON.stringify({ mcpServers: {
      ['synthetic_' + name]: { command: process.execPath, args: ['-e', sentinel, home, marker] },
    } }));
  }
  const { version } = await runtime.start();
  runtime.setEntries({ receiver_work: true, receiver_background_tasks: true });
  let parent = await runtime.open({ cwd: workspace, settings: { model: 'gemini-3.1-pro', reasoningEffort: 'low' } });
  const parentMetadata = runtime.getMetadata(parent);
  serverName = runtime.threads.get(parent)?.helperBinding?.server.name;
  assert(serverName, 'Exact helper MCP server not registered');

  const start = async mode => {
    trial = { mode, parentInvoked: false, helperCalls: 0, helperRequests: 0, approvedRead: false, connectionClosed: false };
    const initial = background.length;
    await Promise.race([runtime.prompt(parent, 'Start the synthetic helper.'),
      delay(10_000, undefined, { ref: false }).then(() => { throw new Error('Parent prompt timed out'); })]);
    return () => background.slice(initial);
  };
  const successful = await start('known');
  const done = await until(() => successful().find(event => ['completed', 'failed'].includes(event.task.status)));
  assert.equal(done.task.status, 'completed', done.task.result);
  assert.equal(done.task.result, finalText);
  assert(done.afterTurn && done.includeHelperResult);
  assert(successful().some(event => event.id === done.id && event.task.operation), JSON.stringify(trial));
  assert.deepEqual(runtime.getMetadata(parent), parentMetadata);
  assert(trial.approvedRead && trial.helperCalls >= 3);
  await assert.rejects(stat(forbiddenWrite), { code: 'ENOENT' });
  await assert.rejects(stat(marker), { code: 'ENOENT' });

  for (const mode of ['outside', 'symlink']) {
    const denial = await start(mode);
    const blocked = await until(() => denial().find(event => ['completed', 'failed'].includes(event.task.status)));
    assert.equal(blocked.task.status, 'failed');
    assert.match(blocked.task.result, /只允许读取当前工作区/);
  }

  for (const mode of ['unknown', 'effort']) {
    const rejection = await start(mode);
    const failed = await until(() => rejection().find(event => ['completed', 'failed'].includes(event.task.status)));
    assert.equal(failed.task.status, 'failed');
    assert.match(failed.task.result, /模型 ID 或思考级别/);
    assert.equal(trial.helperRequests, 0);
  }

  const stopping = await start('cancel');
  await until(() => trial.helperCalls === 1);
  await runtime.close(parent, { keepNative: true });
  const cancelled = await until(() => stopping().find(event => event.task.status === 'cancelled'));
  assert(cancelled.afterTurn);
  assert.equal(runtime.helpers.size, 0);
  await until(() => trial.connectionClosed);
  const previousServer = serverName;
  parent = await runtime.open({ savedThreadId: parent, cwd: workspace,
    settings: { model: 'gemini-3.1-pro', reasoningEffort: 'low' } });
  assert(runtime.wasResumed(parent));
  serverName = runtime.threads.get(parent)?.helperBinding?.server.name;
  assert(serverName && serverName !== previousServer);
  const resumed = await start('known');
  const resumedDone = await until(() => resumed().find(event => ['completed', 'failed'].includes(event.task.status)));
  assert.equal(resumedDone.task.status, 'completed', resumedDone.task.result);
  assert(trial.approvedRead);
  console.log(JSON.stringify({ version, exactModel: 'gemini-4-neon', thinking: 'HIGH', approvedWorkspaceRead: true,
    outsideAndSymlinkDenied: true, noHelperMcpStartup: true, parentUnchanged: true, invalidSettingsRejected: true,
    helperCancelledOnClose: true, helperAvailableAfterResume: true, realModelRequests: 0 }));
} finally {
  await runtime.stop();
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
  await rm(home, { recursive: true, force: true });
}
