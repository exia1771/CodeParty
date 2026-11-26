// Native ACP probe. Uses a disposable home and a synthetic loopback model.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { NativeRuntime } from '../../src/native/runtime.mjs';
import { readBackgroundArtifacts } from '../../src/native/background-artifacts.mjs';

const executable = process.argv[2];
if (!executable) throw new Error('Expected the agy executable.');
const home = await mkdtemp(path.join(tmpdir(), 'hh-agy-stop-hook-'));
let parent;
let childId;
let parentAction = 'spawn';
let childRequests = 0;
let requests = 0;
const first = Promise.withResolvers();
const second = Promise.withResolvers();
const events = [];
const turns = [];
const operations = [];
const tool = (name, args) => ({ functionCall: { name, args } });
const reply = { text: 'Synthetic final response.' };
const server = createServer(async (request, response) => {
  if (request.method !== 'POST') {
    response.writeHead(200, { 'content-type': 'application/json' }).end('{"models":[]}');
    return;
  }
  let input = '';
  for await (const part of request) input += part;
  const body = JSON.parse(input);
  const names = (body.tools ?? []).flatMap(spec => spec.functionDeclarations ?? spec.function_declarations ?? [])
    .map(item => item.name);
  let result = reply;
  requests++;
  if (names.includes('invoke_subagent')) {
    if (parentAction === 'spawn') {
      parentAction = null;
      result = tool('invoke_subagent', { TypeName: 'research', Role: 'Synthetic Researcher',
        Model: 'inherit', Workspace: 'inherit', Prompt: 'Synthetic isolated work.' });
    } else if (parentAction === 'wake') {
      parentAction = null;
      result = tool('send_message', { Recipient: childId, Message: 'Synthetic second assignment.' });
    }
  } else if (names.includes('send_message')) {
    childRequests++;
    if (childRequests === 1 || childRequests === 3) {
      result = tool('send_message', { Recipient: parent, Message: 'Synthetic child result.' });
    } else if (childRequests === 2) {
      await first.promise;
    } else if (childRequests === 4) {
      await second.promise;
    }
  }
  const stream = request.url.includes('streamGenerateContent');
  response.writeHead(200, { 'content-type': stream ? 'text/event-stream' : 'application/json' });
  const json = JSON.stringify({ candidates: [{ content: { role: 'model', parts: [result] }, finishReason: 'STOP' }],
    usageMetadata: { promptTokenCount: 1, candidatesTokenCount: 1, totalTokenCount: 2 } });
  response.end(stream ? 'data: ' + json + '\n\n' : json);
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const base = 'http://127.0.0.1:' + server.address().port;
const shellQuote = value => "'" + value.replaceAll("'", "'\\''") + "'";
const wrapper = path.join(home, 'agy-loopback');
await writeFile(wrapper, '#!/bin/sh\nexec ' + shellQuote(executable) + ' "$@" --cloud_code_endpoint ' + shellQuote(base) + '\n', { mode: 0o700 });
Object.assign(process.env, { GOOGLE_GEMINI_BASE_URL: base, NO_PROXY: '127.0.0.1,localhost',
  HTTP_PROXY: 'http://127.0.0.1:9', HTTPS_PROXY: 'http://127.0.0.1:9', ALL_PROXY: 'http://127.0.0.1:9',
  no_proxy: '127.0.0.1,localhost', http_proxy: 'http://127.0.0.1:9', https_proxy: 'http://127.0.0.1:9',
  all_proxy: 'http://127.0.0.1:9' });
const runtime = new NativeRuntime({ home, workspace: home, executable: wrapper, apiKey: 'synthetic-loopback-key',
  writeMcpConfig: false, backgroundPollMs: 100, promptTimeoutMs: 15_000 });
runtime.setEntries({ receiver_work: true, receiver_background_tasks: true });
runtime.on('background', event => {
  if (event.task.status) events.push(event);
  if (event.task.operation) operations.push(event);
});
runtime.on('native-turn-started', event => turns.push(event.turnId));
const waitFor = async (predicate, message) => {
  const end = Date.now() + 12_000;
  while (Date.now() < end) {
    const result = await predicate();
    if (result) return result;
    await delay(50);
  }
  throw new Error(message + ' ' + JSON.stringify({ childRequests, events: events.map(event => event.task.status) }));
};
const nativeMessages = async () => {
  const folder = path.join(home, '.gemini', 'antigravity-cli', 'brain', parent, '.system_generated', 'messages');
  const items = await readdir(folder).catch(() => []);
  return Promise.all(items.filter(file => file !== 'read.json' && file.endsWith('.json')).map(async file =>
    JSON.parse(await readFile(path.join(folder, file), 'utf8'))));
};
let parentPrompt;
try {
  const info = await runtime.start();
  assert.ok(runtime.lifecycleHooks);
  parent = await runtime.open({ cwd: home });
  parentPrompt = runtime.prompt(parent, 'Synthetic spawn.'); parentPrompt.catch(() => {});
  const firstRun = await waitFor(() => events.find(event => event.task.status === 'running'), 'First run not observed.');
  childId = firstRun.id;
  await waitFor(async () => childRequests >= 2 && (await nativeMessages()).some(message => message.sender === childId),
    'Child result not delivered before first Stop.');
  assert.deepEqual(events.map(event => event.task.status), ['running']);
  first.resolve();
  await parentPrompt;
  await waitFor(() => events.some(event => event.id === childId && event.task.status === 'completed'), 'First run not completed.');
  parentAction = 'wake';
  parentPrompt = runtime.prompt(parent, 'Synthetic wake.'); parentPrompt.catch(() => {});
  const secondRun = await waitFor(() => events.find(event => event.task.status === 'running' && event.id !== childId),
    'Second run not observed.');
  assert.ok(secondRun.id.startsWith(childId + '/run-'));
  assert.equal(secondRun.turnId, turns[1], 'Wake receipt must associate the second run with its actual parent turn.');
  await waitFor(async () => childRequests >= 4 && (await nativeMessages()).filter(message => message.sender === childId).length === 2,
    'Child result not delivered before second Stop.');
  assert.deepEqual(events.map(event => event.task.status), ['running', 'completed', 'running']);
  second.resolve();
  await parentPrompt;
  await waitFor(() => events.some(event => event.id === secondRun.id && event.task.status === 'completed'), 'Second run not completed.');
  const snapshot = await readBackgroundArtifacts({ home, sessionId: parent });
  assert.equal(snapshot.messages.filter(message => message.kind === 'subagent').length, 0);
  assert.deepEqual(events.map(event => event.task.status), ['running', 'completed', 'running', 'completed']);
  assert.deepEqual(operations.filter(event => event.task.operation.tool === 'send_message').map(event => event.id), [childId, secondRun.id]);
  console.log(JSON.stringify({ version: info.version, isolated: true, realModelRequests: 0, requests,
    sameNativeChild: true, distinctRuns: true, exactWakeSource: true, idleNotices: 0, statuses: events.map(event => event.task.status) }));
} finally {
  first.resolve();
  second.resolve();
  await runtime.stop();
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
  await rm(home, { recursive: true, force: true });
}
