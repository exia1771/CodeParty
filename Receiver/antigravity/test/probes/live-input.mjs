// Opt-in raw ACP probe: synthetic loopback API, disposable HOME, no real credentials or Hub.
// --inline-image runs the native adapter's busy image path with a synthetic PNG.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { spawn } from 'node:child_process';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { AcpPeer } from '../../src/native/peer.mjs';
import { NativeRuntime } from '../../src/native/runtime.mjs';

const executable = process.argv[2];
if (!executable) throw new Error('Expected agy executable');
const inlineImage = process.argv.includes('--inline-image');
const imageData = 'iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFElEQVR4nGP4z8DAAMIM////ZwAAHu8E/KPItPcAAAAASUVORK5CYII=';
const image = { mediaType: 'image/png', bytes: Buffer.from(imageData, 'base64') };
function containsSyntheticImage(value) {
  if (!value || typeof value !== 'object') return false;
  const inline = value.inlineData ?? value.inline_data;
  if ((inline?.mimeType ?? inline?.mime_type) === image.mediaType && inline.data === imageData) return true;
  return Object.values(value).some(containsSyntheticImage);
}
const home = await mkdtemp(path.join(tmpdir(), 'hh-agy-live-input-'));
const evidence = { realModelRequests: 0, credentialsCopied: false, stages: [] };
const shape = value => value === null ? 'null' : Array.isArray(value) ? value.map(shape).slice(0, 3)
  : typeof value === 'object' ? Object.fromEntries(Object.entries(value).map(([key, item]) => [key, shape(item)])) : typeof value;
let child, stage, peer, runtime, nextId = 0, buffer = '';
const pending = new Map();
const write = frame => child.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', ...frame })}\n`);
const rpc = (method, params = {}) => {
  const id = ++nextId;
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => { pending.delete(id); reject(new Error(`Probe timeout: ${method}`)); }, 15000);
    pending.set(id, { resolve, reject, timer, label: method === 'session/prompt' ? stage?.nextPromptLabel : null });
    write({ id, method, params });
  });
};
const until = async condition => {
  const deadline = Date.now() + 10000;
  while (!condition()) { if (Date.now() > deadline) throw new Error('Probe condition timeout'); await delay(10); }
};
const server = createServer(async (request, response) => {
  let bytes = '';
  for await (const chunk of request) bytes += chunk;
  if (request.method !== 'POST') { response.writeHead(200).end('{}'); return; }
  const body = JSON.parse(bytes);
  stage.requests++;
  const requestKind = request.url.includes('countTokens') ? 'countTokens'
    : request.url.includes('streamGenerateContent') ? 'streamGenerateContent'
      : request.url.includes('generateContent') ? 'generateContent' : 'other';
  stage.requestKinds ??= [];
  stage.requestKinds.push(requestKind);
  stage.modelInputFlags ??= [];
  const serializedBody = JSON.stringify(body);
  stage.modelInputFlags.push({ firstAdapterSupplement: serializedBody.includes('Synthetic adapter supplemental input one.'),
    secondAdapterSupplement: serializedBody.includes('Synthetic adapter supplemental input two.'),
    cancelPendingSupplement: serializedBody.includes('Synthetic adapter accepted before cancel.') });
  if (stage.name === 'adapter-live-image' && ['generateContent', 'streamGenerateContent'].includes(requestKind)) {
    stage.hasSupplementImage ||= stage.modelInputFlags.at(-1).firstAdapterSupplement && containsSyntheticImage(body);
  }
  if (requestKind === 'countTokens') {
    response.writeHead(200, { 'content-type': 'application/json' }); response.end('{"totalTokens":1}'); return;
  }
  stage.hasSteerInModelInput ||= JSON.stringify(body).includes('Synthetic supplemental input.');
  const send = () => {
    const payload = { candidates: [{ content: { role: 'model', parts: [{ text: 'Synthetic complete.' }] }, finishReason: 'STOP' }],
      usageMetadata: { promptTokenCount: 1, candidatesTokenCount: 1, totalTokenCount: 2 } };
    const stream = request.url.includes('streamGenerateContent');
    response.writeHead(200, { 'content-type': stream ? 'text/event-stream' : 'application/json' });
    response.end(stream ? `data: ${JSON.stringify(payload)}\n\n` : JSON.stringify(payload));
  };
  if (stage.hold) {
    stage.releases ??= [];
    stage.releases.push(send);
    stage.release ??= () => { stage.hold = false; for (const release of stage.releases.splice(0)) release(); };
  } else send();
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const base = `http://127.0.0.1:${server.address().port}`;
const spawnNative = () => spawn(executable, ['acp', '--stdio', '--disable-telemetry', '--gemini-dir', path.join(home, '.gemini'),
    '--app-data-dir', 'antigravity-cli', '--cloud_code_endpoint', base, '--log-file', path.join(home, 'agy.log')], {
    cwd: home, env: { HOME: home, PATH: process.env.PATH, AGY_CLI_DISABLE_AUTO_UPDATE: 'true', GEMINI_API_KEY: 'synthetic-loopback-key',
      GOOGLE_GEMINI_BASE_URL: base, NO_PROXY: '127.0.0.1,localhost', HTTP_PROXY: 'http://127.0.0.1:9', HTTPS_PROXY: 'http://127.0.0.1:9' },
    stdio: ['pipe', 'pipe', 'pipe'],
  });
async function probeRawText() {
  child = spawnNative();
  child.stderr.resume();
  child.stdout.setEncoding('utf8');
  child.stdout.on('data', chunk => {
    buffer += chunk;
    let index;
    while ((index = buffer.indexOf('\n')) >= 0) {
      const line = buffer.slice(0, index); buffer = buffer.slice(index + 1);
      if (!line.trim()) continue;
      const frame = JSON.parse(line);
      if (frame.method) {
        if (frame.id !== undefined) {
          if (stage && frame.method === 'session/request_permission') stage.wireOrder?.push('permission');
          write({ id: frame.id, result: { outcome: { outcome: 'cancelled' } } });
        }
        const update = frame.params?.update;
        if (stage && update) {
          stage.notifications[update.sessionUpdate] = (stage.notifications[update.sessionUpdate] ?? 0) + 1;
          if (update.sessionUpdate === 'user_message_chunk') {
            stage.userEchoShapes ??= []; stage.userEchoShapes.push(shape(update));
            stage.steerEcho ||= update.content?.text === 'Synthetic supplemental input.';
            if (update.content?.text === 'Synthetic supplemental input.') stage.wireOrder?.push('supplement-echo');
          }
        }
      } else {
        const waiter = pending.get(frame.id);
        if (!waiter) continue;
        pending.delete(frame.id); clearTimeout(waiter.timer);
        if (waiter.label) stage.wireOrder?.push(`${waiter.label}-${frame.error ? 'error' : 'result'}`);
        if (frame.error) waiter.reject(Object.assign(new Error('Native RPC rejected'), { nativeCode: frame.error.code }));
        else waiter.resolve(frame.result);
      }
    }
  });
  const init = await rpc('initialize', { protocolVersion: 1, clientInfo: { name: 'hh-live-input-probe', version: '1' }, clientCapabilities: {} });
  evidence.version = init.agentInfo?.version;
  await rpc('authenticate', { methodId: 'gemini-api-key', _meta: { apiKey: 'synthetic-loopback-key' } });
  const { sessionId } = await rpc('session/new', { cwd: home, mcpServers: [] });
  const prompt = (text, label = null) => { stage.nextPromptLabel = label; return rpc('session/prompt', { sessionId, prompt: [{ type: 'text', text }] }); };
  stage = { name: 'live-steer', hold: true, requests: 0, notifications: {}, order: [], wireOrder: [] };
  evidence.stages.push(stage);
  let mainFinished = false, steerFinished = false;
  const main = prompt('Synthetic initial input.', 'main').then(result => { mainFinished = true; stage.order.push('main'); stage.mainResult = shape(result); stage.mainResultValues = result; return result; });
  await until(() => stage.release);
  const steer = prompt('Synthetic supplemental input.', 'steer').then(result => { steerFinished = true; stage.order.push('steer'); stage.steerResult = shape(result); stage.steerResultValues = result; return result; });
  await delay(700);
  stage.mainFinishedWhileModelHeld = mainFinished;
  stage.steerFinishedWhileModelHeld = steerFinished;
  stage.steerEchoWhileModelHeld = stage.steerEcho === true;
  stage.echoBeforeMainResult = stage.wireOrder.indexOf('supplement-echo') < stage.wireOrder.indexOf('main-result');
  assert.equal(mainFinished, true);
  assert.equal(steerFinished, false);
  if (evidence.version === '1.5.29') {
    assert.equal(stage.hasSteerInModelInput, true);
    assert.deepEqual(stage.wireOrder, ['main-result']);
  } else assert.equal(stage.steerEchoWhileModelHeld, true);
  stage.release();
  await Promise.all([main, steer]);
  assert.equal(stage.mainResultValues.stopReason, 'end_turn');
  assert.equal(stage.mainResultValues.usage, undefined);
  assert.equal(stage.steerResultValues.stopReason, 'end_turn');
  assert.equal(stage.hasSteerInModelInput, true);
  stage = { name: 'subsequent-input', requests: 0, notifications: {} };
  evidence.stages.push(stage);
  stage.result = shape(await prompt('Synthetic subsequent input.'));
  assert.ok(stage.requests > 0);
  stage = { name: 'malformed-supplement-rejected', hold: true, requests: 0, notifications: {} };
  evidence.stages.push(stage);
  let validFinished = false;
  const validMain = prompt('Synthetic input before malformed supplement.').then(result => {
    validFinished = true; stage.mainStopReason = result.stopReason;
  });
  await until(() => stage.release);
  try { await rpc('session/prompt', { sessionId, prompt: [{ type: 'invalid-probe-content' }] }); }
  catch (error) { stage.rejectedCode = error.nativeCode; }
  assert.equal(typeof stage.rejectedCode, 'number');
  stage.mainFinishedAfterMalformedSupplement = validFinished;
  assert.equal(validFinished, false);
  stage.release();
  await validMain;
  stage = { name: 'cancel-active-with-steer', hold: true, requests: 0, notifications: {}, order: [], wireOrder: [] };
  evidence.stages.push(stage);
  const cancelMain = prompt('Synthetic cancellable input.', 'main').then(result => { stage.order.push('main'); stage.mainStopReason = result.stopReason; });
  await until(() => stage.release);
  const cancelSteer = prompt('Synthetic supplemental input.', 'steer').then(result => { stage.order.push('steer'); stage.steerStopReason = result.stopReason; });
  await delay(300);
  write({ method: 'session/cancel', params: { sessionId } });
  await Promise.all([cancelMain, cancelSteer]);
  assert.equal(stage.mainStopReason, 'end_turn');
  assert.equal(stage.steerStopReason, 'cancelled');
  stage.release();
  await rpc('session/close', { sessionId });
  // A fresh process prevents duplicate JSON-RPC IDs across the independent clients.
  assert.equal(pending.size, 0);
  child.kill();
  await new Promise(resolve => child.once('exit', resolve));
}

async function probeInlineImage(session, turns) {
  assert.equal(runtime.acceptsSteeringImages, true);
  stage = { name: 'adapter-live-image', hold: true, requests: 0, notifications: {} };
  evidence.stages.push(stage);
  const before = turns();
  const main = runtime.prompt(session, 'Synthetic adapter initial input.');
  await until(() => stage.release);
  const ownedTurn = runtime.steerTarget(session);
  assert.equal(typeof ownedTurn, 'string');
  const supplement = runtime.steer(session, ownedTurn, 'Synthetic adapter supplemental input one.', { images: [image] });
  const result = Promise.all([main, supplement]);
  result.catch(() => {});
  await delay(200);
  assert.equal(runtime.threads.get(session).active?.id, ownedTurn);
  stage.release();
  [stage.result, stage.firstAccepted] = await result;
  const after = turns();
  stage.turnsStarted = after.started - before.started;
  stage.turnsCompleted = after.completed - before.completed;
  assert.equal(stage.firstAccepted, true);
  assert.equal(stage.hasSupplementImage, true, 'the fake provider received the original PNG as inline image input');
  assert.equal(stage.result.status, 'completed');
  assert.equal(stage.turnsStarted, 1);
  assert.equal(stage.turnsCompleted, 1);
}

async function probeAdapter() {
  child = spawnNative();
  child.stderr.resume();
  let adapterWireBuffer = '';
  child.stdout.setEncoding('utf8');
  child.stdout.on('data', chunk => {
    adapterWireBuffer += chunk;
    let index;
    while ((index = adapterWireBuffer.indexOf('\n')) >= 0) {
      const line = adapterWireBuffer.slice(0, index); adapterWireBuffer = adapterWireBuffer.slice(index + 1);
      if (!line.trim()) continue;
      const frame = JSON.parse(line);
      if (frame.result?.usage) stage.finalNativeUsage = frame.result.usage;
    }
  });
  peer = new AcpPeer(child.stdout, child.stdin);
  child.on('exit', () => peer.close());
  runtime = new NativeRuntime({ peer, home, workspace: home, apiKey: 'synthetic-loopback-key', writeMcpConfig: false });
  let started = 0, completed = 0, lastUsage = null;
  runtime.on('native-turn-started', () => started++);
  runtime.on('native-turn-completed', () => completed++);
  runtime.on('usage', event => { if (event.turnUsage) lastUsage = event.turnUsage; });
  peer.on('notification', frame => {
    const kind = frame.params?.update?.sessionUpdate;
    if (kind && stage) stage.notifications[kind] = (stage.notifications[kind] ?? 0) + 1;
    if (kind === 'user_message_chunk') {
      const text = frame.params?.update?.content?.text ?? '';
      stage.adapterEchoFlags ??= [];
      stage.adapterEchoFlags.push({ equalsOne: text === 'Synthetic adapter supplemental input one.',
        equalsTwo: text === 'Synthetic adapter supplemental input two.', containsOne: text.includes('Synthetic adapter supplemental input one.'),
        containsTwo: text.includes('Synthetic adapter supplemental input two.'),
        equalsCancelledSupplement: text === 'Synthetic adapter accepted before cancel.', length: text.length });
    }
  });
  stage = { name: 'adapter-init', requests: 0, notifications: {} };
  await runtime.start();
  evidence.version ??= runtime.agentInfo?.version;
  const adapterSession = await runtime.open({ cwd: home });
  if (inlineImage) {
    await probeInlineImage(adapterSession, () => ({ started, completed }));
    await runtime.close(adapterSession);
    return;
  }
  stage = { name: 'adapter-live-multiple-steers', hold: true, requests: 0, notifications: {} };
  evidence.stages.push(stage);
  let adapterFinished = false;
  const adapterStart = started, adapterCompletion = completed;
  const adapterMain = runtime.prompt(adapterSession, 'Synthetic adapter initial input.').then(result => {
    adapterFinished = true; stage.result = result; return result;
  });
  await until(() => stage.release);
  const ownedTurn = runtime.steerTarget(adapterSession);
  assert.equal(typeof ownedTurn, 'string');
  let firstAccepted = null;
  const firstReceipt = runtime.steer(adapterSession, ownedTurn, 'Synthetic adapter supplemental input one.')
    .then(accepted => { firstAccepted = accepted; });
  await until(() => firstAccepted !== null);
  await firstReceipt;
  stage.firstAccepted = firstAccepted;
  assert.equal(stage.firstAccepted, true);
  assert.equal(adapterFinished, false);
  assert.equal(runtime.steerTarget(adapterSession), ownedTurn);
  await until(() => stage.requestKinds.filter(kind => kind === 'streamGenerateContent').length >= 2);
  await delay(100);
  let secondAccepted = null;
  const secondReceipt = runtime.steer(adapterSession, ownedTurn, 'Synthetic adapter supplemental input two.').then(accepted => {
    secondAccepted = accepted; stage.secondAccepted = accepted; return accepted;
  });
  stage.secondHoldMs = process.argv.includes('--long-hold') ? 11000 : 700;
  await delay(stage.secondHoldMs);
  stage.secondAcceptedWhileHeld = secondAccepted;
  assert.equal(secondAccepted, evidence.version === '1.5.29' ? true : null);
  assert.equal(adapterFinished, false);
  assert.equal(runtime.threads.get(adapterSession).active?.id, ownedTurn);
  stage.sameOwnedTurnWhileHeld = true;
  stage.runtimePromptPendingWhileHeld = !adapterFinished;
  stage.release();
  await Promise.all([adapterMain, secondReceipt]);
  assert.equal(stage.secondAccepted, true);
  assert.ok(stage.modelInputFlags.some(input => input.firstAdapterSupplement && input.secondAdapterSupplement));
  stage.turnsStarted = started - adapterStart;
  stage.turnsCompleted = completed - adapterCompletion;
  stage.finalUsage = lastUsage;
  assert.equal(stage.turnsStarted, 1);
  assert.equal(stage.turnsCompleted, 1);
  assert.equal(stage.result.status, 'completed');
  assert.equal(stage.finalUsage.inputTokens, stage.finalNativeUsage.inputTokens);
  assert.equal(stage.finalUsage.outputTokens, stage.finalNativeUsage.outputTokens);
  assert.equal(runtime.steerTarget(adapterSession), null);
  stage = { name: 'adapter-cancel-replacement', hold: true, requests: 0, notifications: {} };
  evidence.stages.push(stage);
  const adapterCancelled = runtime.prompt(adapterSession, 'Synthetic adapter cancellable input.');
  await until(() => stage.release);
  const cancelReceipt = runtime.steer(adapterSession, runtime.steerTarget(adapterSession), 'Synthetic adapter accepted before cancel.')
    .then(accepted => { stage.accepted = accepted; }, error => { stage.receiptError = error.code; });
  await delay(300);
  stage.cancelOutcome = await runtime.cancel(adapterSession);
  stage.result = await adapterCancelled;
  await cancelReceipt;
  assert.equal(stage.accepted, true);
  assert.equal(stage.cancelOutcome, 'interrupted');
  assert.equal(stage.result.status, 'interrupted');
  stage.release();
  stage = { name: 'adapter-after-cancel', requests: 0, notifications: {} };
  evidence.stages.push(stage);
  stage.result = await runtime.prompt(adapterSession, 'Synthetic adapter subsequent input.');
  assert.equal(stage.result.status, 'completed');
  assert.ok(stage.requests > 0);
  await runtime.close(adapterSession);
}

try {
  if (!inlineImage) await probeRawText();
  await probeAdapter();
  await runtime.stop();
  console.log(JSON.stringify(evidence, null, 2));
} catch (error) {
  console.error(JSON.stringify({ failedStage: stage?.name, code: error.code ?? error.name, version: evidence.version,
    notifications: stage?.notifications, requestKinds: stage?.requestKinds,
    modelInputFlags: stage?.modelInputFlags, adapterEchoFlags: stage?.adapterEchoFlags,
    firstAccepted: stage?.firstAccepted, secondAccepted: stage?.secondAccepted, hasSupplementImage: stage?.hasSupplementImage }));
  throw error;
} finally {
  for (const waiter of pending.values()) clearTimeout(waiter.timer);
  await runtime?.stop().catch(() => {});
  peer?.close();
  child?.kill();
  if (child && child.exitCode === null) {
    await Promise.race([new Promise(resolve => child.once('exit', resolve)), delay(1000)]);
    if (child.exitCode === null) { child.kill('SIGKILL'); await new Promise(resolve => child.once('exit', resolve)); }
  }
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
  await rm(home, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
}
