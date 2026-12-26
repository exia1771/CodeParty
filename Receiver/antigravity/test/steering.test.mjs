import { test } from 'node:test';
import assert from 'node:assert/strict';
import { PassThrough } from 'node:stream';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { AcpPeer } from '../src/native/peer.mjs';
import { NativeRuntime, CHANNEL_INSTRUCTIONS } from '../src/native/runtime.mjs';
import { FakeAcpPeer } from './fake-peer.mjs';

function transport(t) {
  const input = new PassThrough(), output = new PassThrough();
  const peer = new AcpPeer(input, output), sent = [];
  output.on('data', bytes => sent.push(...bytes.toString().trim().split('\n').map(JSON.parse)));
  t.after(() => peer.close());
  const receive = frame => input.write(JSON.stringify({ jsonrpc: '2.0', ...frame }) + '\n');
  return { peer, sent, receive, reply: (id, result = { stopReason: 'end_turn' }) => receive({ id, result }) };
}

test('supplement receipt preserves the main prompt and permission ownership', async t => {
  const f = transport(t);
  const main = f.peer.request('session/prompt', { sessionId: 's1' }, 0);
  const token = f.peer.activePrompt('s1');
  const ended = [];
  f.peer.on('prompt-ended', event => ended.push(event));
  let pending, respond;
  f.peer.on('request', (_frame, reply, meta) => { pending = meta; respond = reply; });
  f.receive({ id: 'permission', method: 'session/request_permission', params: { sessionId: 's1' } });
  const supplement = f.peer.steerPrompt('s1', [{ type: 'text', text: 'Synthetic supplement' }], token);
  f.reply(f.sent.at(-1).id);
  await supplement;
  assert.equal(f.peer.activePrompt('s1'), token);
  assert.equal(pending.isPending(), true);
  assert.equal(ended.length, 0);
  assert.equal(respond({ outcome: { outcome: 'selected', optionId: 'allow-once' } }), true);
  f.reply(f.sent[0].id);
  await main;
  assert.equal(ended.length, 1);
});

for (const boundary of ['result', 'cancel', 'close', 'disconnect']) {
  test(`pending supplement is bounded by its original prompt: ${boundary}`, async t => {
    const f = transport(t);
    const main = f.peer.request('session/prompt', { sessionId: 's1' }, 0).catch(error => error.code);
    const token = f.peer.activePrompt('s1');
    const supplement = f.peer.steerPrompt('s1', [{ type: 'text', text: 'Synthetic supplement' }], token);
    const settled = supplement.then(result => result, error => ({ error: error.code }));
    const supplementId = f.sent.at(-1).id;
    if (boundary === 'result') f.reply(f.sent[0].id);
    if (boundary === 'cancel') { f.peer.notify('session/cancel', { sessionId: 's1' }); f.reply(f.sent[0].id, { stopReason: 'cancelled' }); }
    if (boundary === 'close') {
      const close = f.peer.request('session/close', { sessionId: 's1' });
      f.reply(f.sent.at(-1).id, {});
      await close;
      f.reply(f.sent[0].id, { stopReason: 'cancelled' });
    }
    if (boundary === 'disconnect') f.peer.close();
    if (boundary !== 'disconnect') {
      if (boundary === 'result') assert.equal(f.peer.activePrompt('s1'), token);
      else assert.equal(f.peer.activePrompt('s1'), null);
      f.reply(supplementId, { stopReason: boundary === 'result' ? 'end_turn' : 'cancelled' });
    }
    assert.deepEqual(await settled, boundary === 'disconnect' ? { error: 'PEER_CLOSED' }
      : { stopReason: boundary === 'result' ? 'end_turn' : 'cancelled' });
    await main;
    assert.equal(f.peer.activePrompt('s1'), null);
    if (boundary !== 'disconnect' && boundary !== 'close') {
      const next = f.peer.request('session/prompt', { sessionId: 's1' }, 0);
      const nextToken = f.peer.activePrompt('s1');
      await assert.rejects(f.peer.steerPrompt('s1', [], token), { code: 'STEER_TARGET_CHANGED' });
      // A stale token cannot inject input into the next turn.
      assert.equal(f.peer.activePrompt('s1'), nextToken);
      assert.equal(f.peer.noiseCount, 0);
      f.reply(f.sent.at(-1).id);
      await next;
    }
  });
}

for (const failure of ['rejected', 'timeout']) {
  test(`supplement ${failure} leaves the main prompt running`, async t => {
    const f = transport(t);
    const main = f.peer.request('session/prompt', { sessionId: 's1' }, 0);
    const token = f.peer.activePrompt('s1');
    const supplement = f.peer.steerPrompt('s1', [], token, failure === 'timeout' ? 10 : 1000);
    const rejected = assert.rejects(supplement, { code: failure === 'timeout' ? 'TIMEOUT' : -32602 });
    if (failure === 'rejected') f.receive({ id: f.sent.at(-1).id, error: { code: -32602, message: 'Synthetic rejection' } });
    await rejected;
    assert.equal(f.peer.activePrompt('s1'), token);
    assert.equal(token.active, true);
    f.reply(f.sent[0].id);
    await main;
  });
}

async function runtimeFixture(t, version) {
  const home = await mkdtemp(path.join(os.tmpdir(), 'agy-steering-'));
  const fake = new FakeAcpPeer({ version });
  const runtime = new NativeRuntime({ home, workspace: home, peer: fake });
  t.after(async () => { await runtime.stop(); await rm(home, { recursive: true, force: true }); });
  await runtime.start();
  const threadId = await runtime.open({ cwd: home });
  const f = transport(t);
  runtime.peer = f.peer;
  runtime._wirePeer();
  fake.removeAllListeners();
  fake.close();
  return { ...f, runtime, threadId };
}

async function until(condition) {
  const deadline = Date.now() + 1000;
  while (!condition()) {
    if (Date.now() > deadline) throw new Error('Synthetic steering condition timed out');
    await new Promise(resolve => setImmediate(resolve));
  }
}

const echo = (f, text = 'Synthetic supplement') => f.receive({ method: 'session/update', params: {
  sessionId: f.threadId, update: { sessionUpdate: 'user_message_chunk', content: { type: 'text', text } },
} });

test('runtime accepts a supplement in the owned turn without an extra turn or usage reset', async t => {
  const f = await runtimeFixture(t), events = [];
  f.runtime.on('native-turn-started', event => events.push(['start', event.turnId]));
  f.runtime.on('native-turn-completed', event => events.push(['end', event.turnId]));
  const main = f.runtime.prompt(f.threadId, 'Synthetic main');
  await until(() => f.runtime.steerTarget(f.threadId));
  const id = f.runtime.steerTarget(f.threadId), turn = f.runtime.threads.get(f.threadId).active;
  assert.equal(await f.runtime.steer(f.threadId, 'stale', 'Synthetic stale'), false);
  const supplement = f.runtime.steer(f.threadId, id, 'Synthetic supplement');
  assert.equal(f.runtime.steerTarget(f.threadId), null); // serialize uncertain receipts
  const supplementId = f.sent.at(-1).id;
  f.reply(f.sent[0].id); // native ends the old RPC before echoing the new input
  echo(f);
  assert.equal(await supplement, true);
  assert.equal(f.runtime.steerTarget(f.threadId), id);
  assert.equal(f.runtime.threads.get(f.threadId).active, turn);
  assert.deepEqual(events, [['start', id]]);
  f.reply(supplementId);
  assert.equal((await main).status, 'completed');
  assert.deepEqual(events, [['start', id], ['end', id]]);
  assert.equal(f.runtime.steerTarget(f.threadId), null);
  assert.match(CHANNEL_INSTRUCTIONS, /回复优先于 task.md/);
});

test('runtime diagnoses first progress in the owned prompt across an ACP replacement', async t => {
  const f = await runtimeFixture(t);
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const logs = [];
  const main = f.runtime.prompt(f.threadId, 'Synthetic private input', {
    onTiming: (event, fields) => logs.push({ event, ...fields }),
  });
  await until(() => f.runtime.steerTarget(f.threadId));
  const notify = update => f.receive({ method: 'session/update', params: { sessionId: f.threadId, update } });
  echo(f, 'Synthetic private input');
  notify({ sessionUpdate: 'usage_update', used: 0, size: 10 });
  notify({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: '' } });
  t.mock.timers.tick(15_000);
  assert.deepEqual(logs.map(({ event, stage }) => ({ event, stage })), [
    { event: 'native-prompt-waiting', stage: 'first_progress' },
  ]);

  const supplement = f.runtime.steer(f.threadId, f.runtime.steerTarget(f.threadId), 'Synthetic supplement');
  const supplementId = f.sent.at(-1).id;
  f.reply(f.sent[0].id);
  echo(f);
  assert.equal(await supplement, true);
  notify({ sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: 'Synthetic private thought' } });
  notify({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Synthetic private reply' } });
  f.reply(supplementId);
  assert.equal((await main).status, 'completed');
  t.mock.timers.tick(15_000);
  assert.deepEqual(logs.map(({ event }) => event), [
    'native-prompt-waiting', 'native-prompt-first-progress', 'native-prompt-ended',
  ]);
  assert.equal(logs[1].kind, 'reasoning');
  assert.equal(logs[2].status, 'completed');
  assert.equal(logs[2].progressSeen, true);
  assert.doesNotMatch(JSON.stringify(logs), /Synthetic private|Synthetic supplement/);
  t.mock.timers.reset();
});

test('runtime sends a supplemental image in the replacement ACP prompt', async t => {
  const f = await runtimeFixture(t);
  const main = f.runtime.prompt(f.threadId, 'Synthetic main');
  await until(() => f.runtime.steerTarget(f.threadId));
  const turnId = f.runtime.steerTarget(f.threadId), data = 'iVBORw0KGgo=';
  assert.equal(f.runtime.acceptsSteeringImages, true);
  const supplement = f.runtime.steer(f.threadId, turnId, 'Synthetic supplement', { images: [{ mediaType: 'image/png', bytes: Buffer.from(data, 'base64') }] });
  const request = f.sent.at(-1);
  assert.equal(request.method, 'session/prompt');
  assert.deepEqual(request.params, { sessionId: f.threadId, prompt: [
    { type: 'text', text: 'Synthetic supplement' },
    { type: 'image', data, mimeType: 'image/png' },
  ] });
  f.reply(f.sent[0].id);
  echo(f);
  assert.equal(await supplement, true);
  assert.equal(f.runtime.steerTarget(f.threadId), turnId);
  f.reply(request.id);
  assert.equal((await main).status, 'completed');
});

test('runtime rejects steering during approval, and stop cancels unconfirmed steering', async t => {
  const f = await runtimeFixture(t);
  const main = f.runtime.prompt(f.threadId, 'Synthetic main');
  await until(() => f.runtime.steerTarget(f.threadId));
  const id = f.runtime.steerTarget(f.threadId);
  f.runtime.approvals.set('synthetic', { threadId: f.threadId });
  assert.equal(f.runtime.steerTarget(f.threadId), null);
  f.runtime.approvals.delete('synthetic');
  const supplement = f.runtime.steer(f.threadId, id, 'Synthetic supplement');
  const replacementId = f.sent.at(-1).id;
  const cancel = f.runtime.cancel(f.threadId);
  f.reply(f.sent[0].id, { stopReason: 'cancelled' });
  f.reply(replacementId, { stopReason: 'cancelled' });
  assert.equal(await supplement, true); // native received it; stopping must not replay it
  assert.equal(await cancel, 'interrupted');
  assert.equal((await main).status, 'interrupted');
});

test('stop follows a rejected supplement back to the still-running main request', async t => {
  const f = await runtimeFixture(t);
  const main = f.runtime.prompt(f.threadId, 'Synthetic main');
  await until(() => f.runtime.steerTarget(f.threadId));
  const supplement = f.runtime.steer(f.threadId, f.runtime.steerTarget(f.threadId), 'Synthetic supplement');
  const replacementId = f.sent.at(-1).id;
  let stopped = false;
  const cancel = f.runtime.cancel(f.threadId).then(value => { stopped = true; return value; });
  f.receive({ id: replacementId, error: { code: -32602, message: 'Synthetic rejection' } });
  assert.equal(await supplement, false);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(stopped, false);
  f.reply(f.sent[0].id, { stopReason: 'cancelled' });
  assert.equal(await cancel, 'interrupted');
  assert.equal((await main).status, 'interrupted');
});

test('two supplemental inputs keep one logical turn through the last native result', async t => {
  const f = await runtimeFixture(t);
  let completed = 0, usage;
  f.runtime.on('native-turn-completed', () => completed++);
  f.runtime.on('usage', event => { if (event.turnUsage) usage = event.turnUsage; });
  const main = f.runtime.prompt(f.threadId, 'Synthetic main');
  await until(() => f.runtime.steerTarget(f.threadId));
  const turnId = f.runtime.steerTarget(f.threadId);
  let priorId = f.sent[0].id;
  for (const text of ['Synthetic first', 'Synthetic second']) {
    const supplement = f.runtime.steer(f.threadId, turnId, text);
    const nextId = f.sent.at(-1).id;
    f.reply(priorId);
    echo(f, text);
    assert.equal(await supplement, true);
    assert.equal(completed, 0);
    assert.equal(f.runtime.steerTarget(f.threadId), turnId);
    priorId = nextId;
  }
  f.reply(priorId, { stopReason: 'end_turn', usage: { inputTokens: 17, outputTokens: 3 } });
  assert.equal((await main).status, 'completed');
  assert.equal(completed, 1);
  assert.equal(usage.inputTokens, 17);
});

for (const version of ['1.5.14', '1.5.29', '1.6.4']) {
  test(`agy ${version} releases successive steers on displaced RPCs without a user echo`, async t => {
    const f = await runtimeFixture(t, version);
    const main = f.runtime.prompt(f.threadId, 'Synthetic main');
    await until(() => f.runtime.steerTarget(f.threadId));
    const turnId = f.runtime.steerTarget(f.threadId);
    for (const text of ['one', 'two', 'three']) {
      const prior = f.sent.at(-1).id;
      const accepted = f.runtime.steer(f.threadId, turnId, text);
      f.reply(prior, { stopReason: 'end_turn' });
      await until(() => f.runtime.steerTarget(f.threadId) === turnId);
      assert.equal(await accepted, true);
    }
    f.reply(f.sent.at(-1).id, { stopReason: 'end_turn', usage: { inputTokens: 17, outputTokens: 3 } });
    assert.equal((await main).status, 'completed');
  });
}

test('agy 1.5.9 waits for the matching echo even after the previous RPC ends', async t => {
  const f = await runtimeFixture(t, '1.5.9');
  const main = f.runtime.prompt(f.threadId, 'Synthetic main');
  await until(() => f.runtime.steerTarget(f.threadId));
  const turnId = f.runtime.steerTarget(f.threadId);
  const accepted = f.runtime.steer(f.threadId, turnId, 'one');
  f.reply(f.sent[0].id, { stopReason: 'end_turn' });
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(f.runtime.steerTarget(f.threadId), null);
  echo(f, 'one');
  assert.equal(await accepted, true);
  f.reply(f.sent.at(-1).id);
  assert.equal((await main).status, 'completed');
});

test('agy 1.5.29 normal completion with usage cannot acknowledge a rejected steer', async t => {
  const f = await runtimeFixture(t, '1.5.29');
  const main = f.runtime.prompt(f.threadId, 'Synthetic main');
  await until(() => f.runtime.steerTarget(f.threadId));
  const accepted = f.runtime.steer(f.threadId, f.runtime.steerTarget(f.threadId), 'one');
  f.reply(f.sent[0].id, { stopReason: 'end_turn', usage: { inputTokens: 17, outputTokens: 3 } });
  await new Promise(resolve => setImmediate(resolve));
  f.receive({ id: f.sent.at(-1).id, error: { code: -32602, message: 'Synthetic rejection' } });
  assert.equal(await accepted, false);
  assert.equal((await main).status, 'completed');
});

test('a rejected supplement restores the original prompt and can be tried as a later input', async t => {
  const f = await runtimeFixture(t);
  const main = f.runtime.prompt(f.threadId, 'Synthetic main');
  await until(() => f.runtime.steerTarget(f.threadId));
  const id = f.runtime.steerTarget(f.threadId);
  const supplement = f.runtime.steer(f.threadId, id, 'Synthetic supplement');
  f.receive({ id: f.sent.at(-1).id, error: { code: -32602, message: 'Synthetic rejection' } });
  assert.equal(await supplement, false);
  assert.equal(f.runtime.steerTarget(f.threadId), id);
  f.reply(f.sent[0].id);
  assert.equal((await main).status, 'completed');
});

test('unrelated echo cannot confirm steering; delayed receipt remains owned until native completion', async t => {
  const f = await runtimeFixture(t);
  const main = f.runtime.prompt(f.threadId, 'Synthetic main');
  await until(() => f.runtime.steerTarget(f.threadId));
  const supplement = f.runtime.steer(f.threadId, f.runtime.steerTarget(f.threadId), 'Synthetic supplement');
  let confirmed = false;
  supplement.then(value => { confirmed = value; });
  const replacementId = f.sent.at(-1).id;
  f.reply(f.sent[0].id);
  echo(f, 'Unrelated synthetic input');
  await new Promise(resolve => setTimeout(resolve, 30));
  assert.equal(confirmed, false);
  assert.ok(f.runtime.threads.get(f.threadId).active);
  f.reply(replacementId);
  assert.equal(await supplement, true); // its own final result is also authoritative
  assert.equal((await main).status, 'completed');
});

test('disconnect settles an unconfirmed supplement and fails the owned task', async t => {
  const f = await runtimeFixture(t);
  const main = f.runtime.prompt(f.threadId, 'Synthetic main');
  const failed = assert.rejects(main, { code: 'PEER_CLOSED' });
  await until(() => f.runtime.steerTarget(f.threadId));
  const supplement = f.runtime.steer(f.threadId, f.runtime.steerTarget(f.threadId), 'Synthetic supplement');
  f.peer.close();
  assert.equal(await supplement, false);
  await failed;
  assert.equal(f.runtime.steerTarget(f.threadId), null);
});
