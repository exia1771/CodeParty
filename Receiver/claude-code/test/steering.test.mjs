import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { assistant, fakeSdk, result, system, toolResult } from './fake-sdk.mjs';

const tick = () => new Promise(resolve => setImmediate(resolve));
const lifecycle = (uuid, state) => ({ type: 'command_lifecycle', command_uuid: uuid, state, uuid: `l-${Math.random()}`, session_id: 's' });
const init = (capabilities = ['interrupt_receipt_v1', 'msg_lifecycle_v1']) => system('init', { model: 'claude-opus-5-5', capabilities });

/** A runtime whose native side is driven step by step by the test through `native`. */
async function steerable({ capabilities = ['interrupt_receipt_v1', 'msg_lifecycle_v1'], startPrompts = true } = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'claude-steer-'));
  const native = { inputs: [], q: null, waiters: [] };
  const frames = capabilities.includes('msg_lifecycle_v1');
  const sdk = fakeSdk({ onInput: async (q, message) => {
    native.q = q;
    native.inputs.push(message);
    // As 2.1.319: a prompt is queued and started at once; a steer is only queued until a tool boundary.
    if (frames) q.emit(lifecycle(message.uuid, 'queued'));
    if (frames && startPrompts && message.priority !== 'next') q.emit(lifecycle(message.uuid, 'started'));
    native.waiters.splice(0).forEach(wake => wake(message));
  } });
  const runtime = new NativeRuntime({ home: path.join(root, 'home'), workspace: path.join(root, 'ws'), token: 'hub-secret-token',
    hubUrl: 'http://127.0.0.1:5617/', log: () => {}, sdk });
  await runtime.start();
  // The connector's role: an approval stays open until the card is answered.
  runtime.on('approval', () => {});
  const id = await runtime.open();
  sdk.queries[1].emit(init(capabilities));
  await tick();
  native.next = () => new Promise(resolve => native.waiters.push(resolve));
  return { runtime, sdk, id, native };
}

test('Claude timing separates queued input from owned model progress', async t => {
  const { runtime, id, native } = await steerable({ startPrompts: false });
  t.after(() => runtime.stop());
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const events = [];
  const pending = runtime.prompt(id, 'PRIVATE_INPUT', { onTiming: (event, fields) => events.push({ event, ...fields }) });
  const first = await native.next();
  native.q.emit(assistant([{ type: 'text', text: 'PRIVATE_BACKGROUND' }], { user_message_uuids: ['other-input'] }));
  await tick();
  t.mock.timers.tick(15_000);
  assert.deepEqual(events.map(event => [event.event, event.stage]), [['native-prompt-waiting', 'turn_start_ack']]);

  native.q.emit(lifecycle(first.uuid, 'started'));
  native.q.emit({ type: 'stream_event', user_message_uuids: [first.uuid], event: { type: 'message_start' } });
  native.q.emit({ type: 'stream_event', parent_tool_use_id: 'helper',
    event: { type: 'content_block_delta', delta: { type: 'text_delta', text: 'PRIVATE_HELPER' } } });
  await tick();
  assert.deepEqual(events.map(event => event.event), ['native-prompt-waiting', 'native-prompt-accepted']);
  native.q.emit({ type: 'stream_event', user_message_uuids: [first.uuid],
    event: { type: 'content_block_delta', delta: { type: 'text_delta', text: '' } } });
  native.q.emit({ type: 'stream_event', user_message_uuids: [first.uuid],
    event: { type: 'content_block_delta', delta: { type: 'thinking_delta', thinking: '' } } });
  await tick();
  assert.equal(events.some(event => event.event === 'native-prompt-first-progress'), false,
    'empty Claude deltas are not meaningful E5');
  native.q.emit({ type: 'stream_event', user_message_uuids: [first.uuid],
    event: { type: 'content_block_delta', delta: { type: 'thinking_delta', thinking: 'PRIVATE_REASONING' } } });
  native.q.emit(assistant([{ type: 'text', text: 'PRIVATE_REPLY' }]));
  native.q.emit(result({ user_message_uuids: [first.uuid] }));
  assert.equal((await pending).status, 'completed');
  assert.deepEqual(events.map(event => event.event), [
    'native-prompt-waiting', 'native-prompt-accepted', 'native-prompt-first-progress', 'native-prompt-ended',
  ]);
  assert.equal(events[2].kind, 'reasoning');
  assert.equal(events[3].progressSeen, true);
  assert.doesNotMatch(JSON.stringify(events), /PRIVATE_/);
});

test('steering needs the command lifecycle capability and an owned running turn without pending approvals', async () => {
  const old = await steerable({ capabilities: ['interrupt_receipt_v1'] });
  const pending = old.runtime.prompt(old.id, 'go');
  await old.native.next();
  assert.equal(old.runtime.steeringUnsupported, false);
  assert.equal(old.runtime.steerTarget(old.id), null, 'no lifecycle frames: never steered');
  assert.equal(await old.runtime.steer(old.id, 'x', 'more'), false);
  old.native.q.emit(result({ user_message_uuids: [old.native.inputs[0].uuid] }));
  await pending;

  const { runtime, id, native } = await steerable();
  assert.equal(runtime.steerTarget(id), null, 'no turn yet');
  const running = runtime.prompt(id, 'go');
  const first = await native.next();
  assert.equal(runtime.steerTarget(id), first.uuid);
  const approval = native.q.options.canUseTool('Bash', { command: 'ls' }, { toolUseID: 'a' });
  await tick(); await tick();
  assert.equal(runtime.steerTarget(id), null, 'not while an approval card is open');
  runtime.approvals.get('a').respond('accept');
  await approval;
  assert.equal(runtime.steerTarget(id), first.uuid);
  native.q.emit(result({ user_message_uuids: [first.uuid] }));
  await running;
  assert.equal(runtime.steerTarget(id), null, 'not after the turn');
});

test('a steer taken in at the next tool boundary ends with the same turn', async () => {
  const { runtime, id, native } = await steerable();
  const completed = [];
  runtime.on('native-turn-completed', value => completed.push(value));
  const running = runtime.prompt(id, 'go');
  const first = await native.next();
  native.q.emit(assistant([{ type: 'tool_use', id: 'b1', name: 'Bash', input: { command: 'sleep 5' } }], { id: 'm1' }));
  const steered = runtime.steer(id, first.uuid, 'also touch a file');
  const steer = await native.next();
  assert.equal(await steered, true, 'confirmed once Claude has queued it');
  assert.deepEqual([steer.priority, steer.message.content, steer.parent_tool_use_id], ['next', 'also touch a file', null]);
  native.q.emit(toolResult('b1'));
  native.q.emit(lifecycle(steer.uuid, 'started'));
  native.q.emit(result({ user_message_uuids: [first.uuid, steer.uuid] }));
  assert.equal((await running).status, 'completed');
  assert.equal(completed.length, 1);
});

test('Claude queues a steering message with an image at the next tool boundary', async () => {
  const { runtime, id, native } = await steerable();
  const running = runtime.prompt(id, 'synthetic original');
  const first = await native.next();
  const data = 'iVBORw0KGgo=';
  assert.equal(runtime.acceptsSteeringImages, true);
  const steered = runtime.steer(id, first.uuid, 'synthetic supplement', { images: [{ mediaType: 'image/png', bytes: Buffer.from(data, 'base64') }] });
  const steer = await native.next();
  assert.equal(await steered, true);
  assert.equal(steer.priority, 'next');
  assert.deepEqual(steer.message.content, [
    { type: 'text', text: 'synthetic supplement' },
    { type: 'image', source: { type: 'base64', media_type: 'image/png', data } },
  ]);
  native.q.emit(lifecycle(steer.uuid, 'started'));
  native.q.emit(result({ user_message_uuids: [first.uuid, steer.uuid] }));
  assert.equal((await running).status, 'completed');
});

test('a steer queued too late runs as Claude\'s next turn and our turn goes on through it; a cancelled one releases it', async () => {
  const { runtime, id, native } = await steerable();
  let settled = false;
  const running = runtime.prompt(id, 'go').then(value => { settled = true; return value; });
  const first = await native.next();
  const steered = runtime.steer(id, first.uuid, 'reply again');
  const steer = await native.next();
  assert.equal(await steered, true);
  native.q.emit(result({ user_message_uuids: [first.uuid], queued_turn_count: 0 }));
  await tick();
  assert.equal(settled, false, 'the steer is still queued: the turn is not over');
  native.q.emit(lifecycle(steer.uuid, 'started'));
  native.q.emit(assistant([{ type: 'tool_use', id: 'b2', name: 'Bash', input: { command: 'ls' } }], { id: 'm2' }));
  const approval = native.q.options.canUseTool('Bash', { command: 'ls' }, { toolUseID: 'b2' });
  await tick(); await tick();
  assert.ok(runtime.approvals.has('b2'), 'the follow-on turn is still ours: its tools are reviewed, not denied');
  runtime.approvals.get('b2').respond('accept');
  assert.equal((await approval).behavior, 'allow');
  native.q.emit(toolResult('b2'));
  native.q.emit(result({ user_message_uuids: [steer.uuid] }));
  assert.equal((await running).status, 'completed');

  const again = runtime.prompt(id, 'go');
  const second = await native.next();
  const late = runtime.steer(id, second.uuid, 'never mind');
  const cancelled = await native.next();
  await late;
  native.q.emit(result({ user_message_uuids: [second.uuid] }));
  native.q.emit(lifecycle(cancelled.uuid, 'cancelled'));
  assert.equal((await again).status, 'completed');
});

test('our prompt queued behind Claude\'s own notification turn: that turn\'s frames, tools and echo-less result are not ours', async () => {
  // Claude's notification turn is running when our prompt arrives: our input is only queued.
  const { runtime, id, native } = await steerable({ startPrompts: false });
  const work = [];
  runtime.on('work', value => work.push(value));
  let settled = false;
  const running = runtime.prompt(id, 'wake').then(value => { settled = true; return value; });
  const ours = await native.next();
  const { canUseTool } = native.q.options;
  native.q.emit(assistant([{ type: 'tool_use', id: 'n1', name: 'mcp__harnesshub__messages_send', input: { body: 'x' } }], { id: 'notify' }));
  await tick();
  const denied = await canUseTool('mcp__harnesshub__messages_send', { body: 'x' }, { toolUseID: 'n1', mcpServer: { name: 'harnesshub' } });
  assert.deepEqual([denied.behavior, denied.interrupt], ['deny', undefined], 'no Hub write from a turn that is not ours');
  native.q.emit(result({ origin: { kind: 'task-notification' } }));
  await tick();
  assert.equal(settled, false, 'an echo-less notification result does not end our turn');
  assert.deepEqual(work.filter(item => item.type === 'item'), [], 'its frames never reach our work panel');
  native.q.emit(lifecycle(ours.uuid, 'started'));
  native.q.emit(assistant([{ type: 'tool_use', id: 'o1', name: 'mcp__harnesshub__messages_send', input: { body: 'y' } }], { id: 'ours' }));
  await tick();
  const allowed = await canUseTool('mcp__harnesshub__messages_send', { body: 'y' }, { toolUseID: 'o1', mcpServer: { name: 'harnesshub' } });
  assert.equal(allowed.behavior, 'allow');
  native.q.emit(toolResult('o1'));
  native.q.emit(result({ user_message_uuids: [ours.uuid] }));
  assert.equal((await running).status, 'completed');
  assert.deepEqual(work.filter(item => item.type === 'item').map(item => item.item.id), ['o1', 'o1']);
});

test('a held turn never hangs: close and cancel end it; a folded steer whose lifecycle arrives late does not hold it', async () => {
  const closing = await steerable();
  const held = closing.runtime.prompt(closing.id, 'go');
  const first = await closing.native.next();
  const steer = closing.runtime.steer(closing.id, first.uuid, 'more');
  await closing.native.next();
  assert.equal(await steer, true);
  closing.native.q.emit(result({ user_message_uuids: [first.uuid] }));
  await tick();
  await closing.runtime.close(closing.id);
  assert.deepEqual(await held, { status: 'interrupted' });

  const cancelling = await steerable();
  const held2 = cancelling.runtime.prompt(cancelling.id, 'go');
  const first2 = await cancelling.native.next();
  const steer2 = cancelling.runtime.steer(cancelling.id, first2.uuid, 'more');
  await cancelling.native.next();
  await steer2;
  cancelling.native.q.emit(result({ user_message_uuids: [first2.uuid] }));
  await tick();
  assert.equal(await cancelling.runtime.cancel(cancelling.id), 'interrupted');
  assert.equal((await held2).status, 'interrupted');

  const folded = await steerable();
  const run = folded.runtime.prompt(folded.id, 'go');
  const first3 = await folded.native.next();
  const steer3 = folded.runtime.steer(folded.id, first3.uuid, 'more');
  const s3 = await folded.native.next();
  await steer3;
  folded.native.q.emit(result({ user_message_uuids: [first3.uuid, s3.uuid] }));
  folded.native.q.emit(lifecycle(s3.uuid, 'started'));
  assert.equal((await run).status, 'completed');
});

test('a steer Claude cancels is reported as not submitted', async () => {
  const { runtime, id, native } = await steerable();
  const running = runtime.prompt(id, 'go');
  const first = await native.next();
  const steered = runtime.steer(id, first.uuid, 'more');
  const steer = await native.next();
  // The harness acked it as queued already; a cancelled-only ack is what this test needs.
  void steer;
  native.q.emit(result({ user_message_uuids: [first.uuid] }));
  assert.equal(await steered, true);
  native.q.emit(lifecycle(steer.uuid, 'cancelled'));
  assert.equal((await running).status, 'completed');

  const second = await steerable();
  const ack = new Map();
  second.runtime.threads.get(second.id).acks = { get: uuid => ack.get(uuid), set: (uuid, value) => ack.set(uuid, value), delete: uuid => ack.delete(uuid), values: () => ack.values(), clear: () => ack.clear() };
  const run2 = second.runtime.prompt(second.id, 'go');
  const first2 = await second.native.next();
  const pending = second.runtime.steer(second.id, first2.uuid, 'more');
  const [uuid] = [...ack.keys()];
  ack.get(uuid).resolve('cancelled');
  assert.equal(await pending, false);
  second.native.q.emit(result({ user_message_uuids: [first2.uuid] }));
  assert.equal((await run2).status, 'completed');
});
