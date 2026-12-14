import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { mkdtemp, mkdir, rm, symlink } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { test } from 'node:test';
import { readContextGeneration, readGenerationProgress } from '../src/native/context-breakdown.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { defaultConfigOptions, FakeAcpPeer } from './fake-peer.mjs';
import { RouteInsights } from '../../codex-app-server/src/insights.mjs';

const concat = (...parts) => Buffer.concat(parts);
function varint(n) {
  const bytes = [];
  while (n >= 128) { bytes.push(128 + n % 128); n = Math.floor(n / 128); }
  return Buffer.from([...bytes, n]);
}
const number = (field, n) => concat(varint(field * 8), varint(n));
const message = (field, bytes) => concat(varint(field * 8 + 2), varint(bytes.length), bytes);
function generation(groups, output) {
  const usage = output ? message(4, number(3, output)) : Buffer.alloc(0);
  const entries = groups.map(([type, count]) => message(1, concat(number(2, type),
    ...(count ? [number(4, count)] : []), message(5, number(3, 999))))); // Children already counted.
  const metadata = message(9, message(10, message(3, concat(...entries))));
  return message(1, concat(usage, metadata));
}

async function fixture(t) {
  const home = await mkdtemp(path.join(tmpdir(), 'agy-context-'));
  const id = randomUUID(), dir = path.join(home, '.gemini', 'antigravity-cli', 'conversations');
  await mkdir(dir, { recursive: true });
  const db = new DatabaseSync(path.join(dir, id + '.db'));
  t.after(async () => { db.close(); await rm(home, { recursive: true, force: true }); });
  db.exec('CREATE TABLE gen_metadata (idx INTEGER PRIMARY KEY, data BLOB)');
  return { home, id, dir, insert: (idx, data) => db.prepare('INSERT INTO gen_metadata VALUES (?,?)').run(idx, data),
    read: index => readContextGeneration(home, id, index) };
}

test('fresh native generation groups project into the v2 report without double counting or changing usage', async t => {
  const f = await fixture(t), baseline = await f.read();
  assert.equal(baseline, -1);
  f.insert(0, generation([[1, 100], [2, 31], [3, 3], [4, 5], [5, 7], [6, 11], [7, 90],
    [8, 13], [9, 17], [10, 19], [0, 53], [80, 23]]));
  const breakdown = await f.read(baseline);
  const view = new RouteInsights({ source: 'antigravity' });
  view.startTurn();
  view.beginNativeTurn({ turnId: 'first' });
  const event = { turnId: 'first', tokenUsage: { last: { totalTokens: 900 }, modelContextWindow: 2000 } };
  view.setUsage({ ...event, contextBreakdown: breakdown });
  view.endTurn();
  const v2 = () => view.block({ runtimeV2: true }).context;
  assert.deepEqual(v2().breakdown, Object.fromEntries(Object.entries({ system_tokens: 170, tools_tokens: 36, message_tokens: 90 })
    .map(([key, value]) => [key, { value, quality: 'estimated', source: 'antigravity.gen_metadata.token_breakdown' }])));
  assert.equal(v2().used_tokens.value, 900);
  assert.equal(view.block().context.breakdown, undefined);
  view.startTurn();
  view.beginNativeTurn({ turnId: 'second' });
  view.setUsage({ ...event, contextBreakdown: breakdown }); // late prior-turn event
  assert.equal(v2().breakdown, undefined);
  assert.equal(await f.read(0), null);
  f.insert(1, generation([[1, 80], [2, 25], [7, 0]]));
  assert.equal((await f.read(0)).message_tokens.value, 0);
});

test('missing or incompatible generations never resurrect older counts', async t => {
  const f = await fixture(t);
  f.insert(0, generation([[1, 100], [2, 60], [7, 50]]));
  for (const [i, blob] of [generation([[7, 30]]), Buffer.from([10, 8, 1]), generation([[1, 2 ** 32], [2, 1], [7, 1]])].entries()) {
    f.insert(i + 1, blob);
    assert.equal(await f.read(0), null);
  }
  assert.equal(await readContextGeneration(f.home, '../another-session', -1), null);
  assert.equal(await readContextGeneration(f.home, randomUUID(), -1), null);
  assert.equal(await f.read(null), null);
});

test('runtime emits only this completed turn’s fresh breakdown with both Hub entries enabled', async t => {
  const f = await fixture(t);
  const peer = new FakeAcpPeer({ onResume: () => ({ sessionId: f.id, configOptions: defaultConfigOptions() }) });
  const runtime = new NativeRuntime({ home: f.home, workspace: f.home, peer });
  t.after(() => runtime.stop());
  await runtime.start();
  assert.equal(await runtime.open({ savedThreadId: f.id }), f.id);
  let seq = 0;
  const blob = generation([[1, 3], [2, 4], [7, 5]]);
  f.insert(seq++, blob); // History from before resume.
  const events = [];
  runtime.on('usage', event => events.push(event));
  async function run(v1, v2, write, stopReason = 'end_turn') {
    runtime.setEntries({ receiver_runtime: v1, receiver_runtime_v2: v2 });
    peer.onPrompt = async () => {
      peer.sendUpdate(f.id, { sessionUpdate: 'usage_update', used: 200, size: 800 });
      if (write) f.insert(seq++, blob);
      return { stopReason, usage: { inputTokens: 54, outputTokens: 2 } };
    };
    events.length = 0;
    await runtime.prompt(f.id, 'synthetic');
    const final = events.at(-1);
    assert.equal(final.tokenUsage.last.totalTokens, 200);
    assert.equal(final.turnUsage.outputTokens, 2);
    return final.contextBreakdown;
  }
  assert.equal(await run(true, true, false), undefined);
  assert.equal((await run(true, true, true)).tools_tokens.value, 4);
  assert.equal(await run(true, true, false), undefined);
  assert.equal(await run(true, false, true), undefined);
  assert.equal(await run(false, true, true), undefined);
  assert.equal(await run(true, true, true, 'cancelled'), undefined);
});

test('live generation counters refresh the card without settling ACP usage', { timeout: 8000 }, async t => {
  const f = await fixture(t);
  const peer = new FakeAcpPeer({ onResume: () => ({ sessionId: f.id, configOptions: defaultConfigOptions() }) });
  const runtime = new NativeRuntime({ home: f.home, workspace: f.home, peer });
  t.after(() => runtime.stop());
  await runtime.start();
  await runtime.open({ savedThreadId: f.id });
  runtime.setEntries({ receiver_runtime: true, receiver_runtime_v2: true,
    receiver_output_throughput: true, receiver_output_throughput_checkpoints: true });
  const view = new RouteInsights({ source: 'antigravity' });
  const options = { runtimeV2: true, outputThroughput: true, outputThroughputCheckpoints: true };
  const sample = n => generation([[1, 5], [2, n + 2], [7, 30]], n);
  f.insert(0, sample(500));
  const ready = Promise.withResolvers();
  runtime.on('native-turn-started', event => view.beginNativeTurn(event));
  runtime.on('usage', event => {
    view.setUsage(event);
    if (event.generationProgress) ready.resolve(view.block(options));
  });
  peer.onPrompt = async () => {
    peer.sendUpdate(f.id, { sessionUpdate: 'usage_update', used: 220, size: 800, usage: { inputTokens: 100 } });
    f.insert(1, message(1, message(4, number(3, 10)))); // compacted after the next request
    f.insert(2, sample(25));
    await ready.promise;
    return { stopReason: 'end_turn', usage: { inputTokens: 100, outputTokens: 42 } };
  };
  view.startTurn();
  await runtime.prompt(f.id, 'synthetic');
  const live = await ready.promise;
  assert.equal(live.context.breakdown.tools_tokens.value, 27);
  assert.equal(live.output_throughput.output_tokens.value, 35);
  assert.equal(live.output_throughput.timing_basis, 'turn_elapsed');
  assert.equal(live.usage.input_tokens.value, 100);
  assert.equal(live.usage.output_tokens.value, null);
  view.endTurn();
  assert.equal(view.block(options).usage.output_tokens.value, 42);
  assert.equal(view.block(options).output_throughput.timing_basis, 'turn_wall');
  assert.equal(await readGenerationProgress(f.home, f.id, 2), null);
  f.insert(4, sample(7));
  assert.equal((await readGenerationProgress(f.home, f.id, 2)).output, null);
});

const usageRow = (input, cached, written = 0) => message(1, message(4, concat(
  number(1, 1535), number(2, input), number(3, 20),
  ...(written ? [number(4, written)] : []), ...(cached ? [number(5, cached)] : []), number(9, 5))));

test('resumed session cache hits are visible before, during and after the first prompt without double counting',
  { timeout: 8000 }, async t => {
  const f = await fixture(t);
  f.insert(0, usageRow(100, 0));
  f.insert(1, usageRow(50, 800, 50));
  const peer = new FakeAcpPeer({ onResume: () => ({ sessionId: f.id, configOptions: defaultConfigOptions() }) });
  const runtime = new NativeRuntime({ home: f.home, workspace: f.home, peer });
  t.after(() => runtime.stop());
  await runtime.start();
  runtime.setEntries({ receiver_runtime: true, receiver_session_usage: true });
  await runtime.open({ savedThreadId: f.id });
  const view = new RouteInsights({ source: 'antigravity' });
  view.setMetadata(runtime.getMetadata(f.id));
  const session = () => view.block({ sessionUsage: true, costEstimates: true }).session_usage;
  assert.equal(session().input_tokens.value, 1000);
  assert.equal(session().cached_input_tokens.value, 800);
  assert.equal(session().cache_write_input_tokens.value, 50);
  assert.equal(view.block().session_usage, undefined);
  const ready = Promise.withResolvers();
  runtime.on('native-turn-started', event => view.beginNativeTurn(event));
  runtime.on('usage', event => {
    view.setUsage(event);
    if (event.generationProgress) ready.resolve();
  });
  peer.onPrompt = async () => {
    f.insert(2, usageRow(100, 900));
    await ready.promise;
    peer.sendUpdate(f.id, { sessionUpdate: 'usage_update', used: 500, size: 10000 });
    assert.equal(session().input_tokens.value, 2000);
    assert.equal(session().cached_input_tokens.value, 1700);
    assert.equal(view.costCounters().cached, 0);
    return { stopReason: 'end_turn', usage: { inputTokens: 300, cachedReadTokens: 1000,
      cachedWriteTokens: 0, outputTokens: 40, thoughtTokens: 8, totalTokens: 1340 } };
  };
  view.startTurn();
  await runtime.prompt(f.id, 'synthetic');
  view.endTurn();
  assert.equal(session().input_tokens.value, 2300);
  assert.equal(session().cached_input_tokens.value, 1800);
  assert.equal(view.block().usage.cached_input_tokens.value, 1000);
  assert.equal(view.costCounters().cached, 1000);
});

test('incomplete history cannot supply a session cache ratio', async t => {
  const f = await fixture(t);
  f.insert(1, usageRow(100, 700));
  assert.equal((await readGenerationProgress(f.home, f.id, -1)).total, null);
  f.insert(0, message(1, message(4, number(3, 10))));
  const partial = await readGenerationProgress(f.home, f.id, -1);
  assert.equal(partial.total, null);
  assert.equal(partial.output, 30);
});

test('a conversation directory linked to another home cannot supply another instance’s counts', async t => {
  const f = await fixture(t);
  f.insert(0, generation([[1, 100], [2, 60], [7, 50]]));
  const other = await mkdtemp(path.join(tmpdir(), 'agy-other-'));
  t.after(() => rm(other, { recursive: true, force: true }));
  const parent = path.join(other, '.gemini', 'antigravity-cli');
  await mkdir(parent, { recursive: true });
  await symlink(f.dir, path.join(parent, 'conversations'), process.platform === 'win32' ? 'junction' : 'dir');
  assert.equal(await readContextGeneration(other, f.id, -1), null);
});
