import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { once, EventEmitter } from 'node:events';
import { NativeLiveActivity } from '../src/acp/live-activity.mjs';
import { nativeLiveActivitySupported } from '../src/acp/extension-inventory.mjs';

const sid = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
const token = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';
const otherToken = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc';
// Windows sandbox permits temporary writes but may deny Node's realpath walk of
// AppData. Keep resolvable native-package fixtures in a disposable workspace dir.
const fixtureTemp = process.platform === 'win32' ? import.meta.dirname : os.tmpdir();
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
function harness(options = {}) {
  const frames = [];
  const agent = { session: { id: sid, seq: 20 } };
  const bridge = new NativeLiveActivity({ send: frame => { frames.push(structuredClone(frame)); return options.send?.(frame) ?? true; }, intervalMs: 10,
    ...options, ...(options.send ? { send: frame => { frames.push(structuredClone(frame)); return options.send(frame); } } : {}) });
  const start = (revision = 1, attempt = 1, turn = 7) => bridge.observeStream(agent,
    { type: 'start', attemptId: `${sid}:${attempt}`, revision, turn, step: 2 });
  const chunk = (revision, index, value, attempt = 1) => bridge.observeStream(agent,
    { type: 'chunk', attemptId: `${sid}:${attempt}`, revision, index, time: Date.now(), chunk: value });
  const end = (revision, index, attempt = 1, kind = 'committed') => bridge.observeStream(agent,
    { type: 'end', attemptId: `${sid}:${attempt}`, revision, index, outcome: { kind, eventType: 'assistant/message', seq: 22 } });
  const arm = (showThoughts = false) => {
    assert.equal(bridge.subscribe(agent, { token, showThoughts }), true);
    bridge.observeSession(agent.session, { seq: 20, type: 'turn/start', data: { turn: 7 } });
  };
  return { frames, agent, bridge, start, chunk, end, arm };
}

test('live subscription waits for the next durable turn and rejects stale, child and replacement agents', t => {
  const h = harness(); t.after(() => h.bridge.close());
  assert.equal(h.bridge.subscribe(h.agent, { token, showThoughts: false }), true);
  h.start();
  h.bridge.observeSession(h.agent.session, { seq: 19, type: 'turn/start', data: { turn: 6 } });
  h.start(2, 1, 6);
  assert.equal(h.frames.length, 0);
  h.bridge.observeSession(h.agent.session, { seq: 20, type: 'turn/start', data: { turn: 7 } });
  h.start(3, 1, 6);
  h.bridge.observeStream({ session: h.agent.session }, { type: 'start', attemptId: `${sid}:1`, revision: 3, turn: 7, step: 2 });
  h.bridge.observeStream({ session: { id: 'child', seq: 0 } }, { type: 'start', attemptId: 'child:1', revision: 3, turn: 7, step: 2 });
  assert.equal(h.frames.length, 0);
  h.start(4);
  assert.deepEqual(h.frames[0], { event: 'activity', sessionId: sid, token,
    update: { type: 'start', attemptId: `${sid}:1`, revision: 4, turn: 7, step: 2 } });
});

test('native activity sends phases and optional reasoning only, never reply text, tool arguments or terminal internals', async t => {
  const h = harness(); t.after(() => h.bridge.close()); h.arm(true); h.start();
  h.chunk(2, 0, { type: 'block-start', index: 0, blockType: 'reasoning' });
  h.chunk(3, 1, { type: 'reasoning-delta', index: 0, text: 'synthetic reasoning' });
  h.chunk(4, 2, { type: 'text-delta', index: 1, text: 'PRIVATE_REPLY_FIXTURE' });
  h.chunk(5, 3, { type: 'tool-call-delta', index: 2, id: 'not-forwarded', name: 'mcp__fixture__read', argumentsDelta: 'PRIVATE_ARGUMENTS_FIXTURE' });
  h.chunk(6, 4, { type: 'usage', get usage() { throw new Error('usage must not be read'); } });
  h.chunk(7, 5, { type: 'finish', get reason() { throw new Error('reason must not be read'); }, get replayState() { throw new Error('replay must not be read'); } });
  h.end(8, 6);
  const updates = h.frames.map(frame => frame.update);
  assert.deepEqual(updates.map(item => [item.type, item.phase]), [['start', undefined], ['delta', 'reasoning'],
    ['delta', 'reasoning'], ['delta', 'text'], ['delta', 'tool'], ['end', undefined]]);
  assert.equal(updates[2].text, 'synthetic reasoning');
  assert.equal(updates[4].toolName, 'mcp__fixture__read');
  assert.equal(updates.at(-1).outcome, 'committed');
  assert.doesNotMatch(JSON.stringify(h.frames), /PRIVATE_|not-forwarded|replayState|usage/);
});

test('hidden thoughts are never read and invalid tool names remain preparation without a name', t => {
  const h = harness(); t.after(() => h.bridge.close()); h.arm(false); h.start();
  h.chunk(2, 0, { type: 'reasoning-delta', get text() { throw new Error('hidden reasoning must not be read'); } });
  h.chunk(3, 1, { type: 'tool-call-delta', name: 'unsafe\nname', get argumentsDelta() { throw new Error('arguments must not be read'); } });
  h.end(4, 2);
  assert.ok(h.frames.some(frame => frame.update.phase === 'reasoning'));
  assert.ok(h.frames.some(frame => frame.update.phase === 'tool'));
  assert.ok(h.frames.every(frame => !('text' in frame.update) && !('toolName' in frame.update)));
  assert.doesNotMatch(JSON.stringify(h.frames), /running|execute|command/);
});

test('same-phase deltas coalesce with increasing revisions and a bounded well-formed tail', async t => {
  const h = harness({ maxReasoning: 8 }); t.after(() => h.bridge.close()); h.arm(true); h.start();
  h.chunk(2, 0, { type: 'block-start', blockType: 'reasoning' });
  for (let index = 1; index <= 20; index++) h.chunk(index + 2, index, { type: 'reasoning-delta', text: String(index % 10) });
  assert.equal(h.frames.length, 2);
  await sleep(25);
  assert.equal(h.frames.length, 3);
  assert.equal(h.frames[2].update.text, '34567890');
  assert.equal(h.frames[2].update.revision, 22);
  h.chunk(23, 21, { type: 'reasoning-delta', text: '1234567😀' });
  h.end(24, 22);
  assert.equal(h.frames.at(-2).update.text.isWellFormed(), true);
  assert.ok(h.frames.at(-2).update.text.length <= 8);
  assert.ok(h.frames.every((frame, index) => index === 0 || frame.update.revision > h.frames[index - 1].update.revision));
});

test('gaps abandon only the transient attempt and recover at the next start; stale frames never reopen it', t => {
  const h = harness(); t.after(() => h.bridge.close()); h.arm(); h.start();
  h.chunk(2, 0, { type: 'text-delta', text: 'ignored' });
  h.chunk(4, 1, { type: 'reasoning-delta', text: 'gap' });
  assert.equal(h.frames.at(-1).update.outcome, 'abandoned');
  h.chunk(5, 2, { type: 'reasoning-delta', text: 'stale' });
  h.end(6, 3);
  h.start(7, 2);
  h.chunk(8, 0, { type: 'text-delta' }, 1);
  h.chunk(8, 0, { type: 'text-delta' }, 2);
  h.end(9, 1, 2);
  assert.deepEqual(h.frames.map(frame => frame.update.type), ['start', 'delta', 'end', 'start', 'delta', 'end']);
  assert.ok(h.frames.every((frame, index) => index === 0 || frame.update.revision > h.frames[index - 1].update.revision));
});

test('turn end and disposal close even empty generations and disarm later frames', t => {
  for (const finish of ['turn', 'dispose']) {
    const h = harness(); t.after(() => h.bridge.close()); h.arm(); h.start();
    if (finish === 'turn') h.bridge.observeSession(h.agent.session, { seq: 23, type: 'turn/end', data: { turn: 7 } });
    else h.bridge.disposed(h.agent);
    assert.deepEqual(h.frames.map(frame => [frame.update.type, frame.update.outcome]), [['start', undefined], ['end', 'abandoned']]);
    h.start(3, 2);
    assert.equal(h.frames.length, 2);
  }
});

test('an empty native attempt still publishes its end once and rejects duplicate positions', t => {
  const h = harness(); t.after(() => h.bridge.close()); h.arm(); h.start(); h.end(2, 0);
  h.end(2, 0);
  assert.deepEqual(h.frames.map(frame => frame.update.type), ['start', 'end']);
  h.start(3, 2);
  h.chunk(4, 1, { type: 'reasoning-delta', text: 'bad first index' }, 2);
  assert.equal(h.frames.at(-1).update.outcome, 'abandoned');
  h.chunk(5, 0, { type: 'text-delta' }, 2);
  assert.equal(h.frames.length, 4);
});

test('subscription tokens fence unsubscribe and replacement; invalid or excessive subscriptions fail closed', t => {
  const h = harness({ maxSubscriptions: 1 }); t.after(() => h.bridge.close());
  assert.equal(h.bridge.subscribe(h.agent, { token: 'invalid' }), false);
  h.arm();
  assert.equal(h.bridge.subscribe({ session: { id: 'other', seq: 0 } }, { token }), false);
  assert.equal(h.bridge.unsubscribe(sid, otherToken), false);
  h.start();
  assert.equal(h.bridge.subscribe(h.agent, { token: otherToken, showThoughts: false }), true);
  h.chunk(2, 0, { type: 'text-delta' });
  assert.equal(h.frames.length, 1);
  assert.equal(h.bridge.unsubscribe(sid, token), false);
  assert.equal(h.bridge.unsubscribe(sid, otherToken), true);
  h.bridge.observeSession(h.agent.session, { seq: 21, type: 'turn/start', data: { turn: 8 } });
  h.start(3, 2, 8);
  assert.equal(h.frames.length, 1);
});

test('backpressure bounds pending deltas and flushes the terminal tail before the protocol result', t => {
  let blocked = true;
  const h = harness({ send: () => !blocked, maxReasoning: 16 }); t.after(() => h.bridge.close()); h.arm(true); h.start();
  let revision = 2;
  for (let index = 0; index < 500; index++) h.chunk(revision++, index, { type: 'reasoning-delta', text: 'bounded synthetic fixture' });
  assert.equal(h.frames.length, 1);
  h.end(revision++, 500);
  const protocolResultAt = h.frames.length;
  assert.deepEqual(h.frames.map(frame => frame.update.type), ['start', 'delta', 'end']);
  assert.equal(h.frames.at(-1).update.type, 'end');
  blocked = false; h.bridge.drain();
  assert.equal(h.frames.length, protocolResultAt, 'the terminal boundary left no delayed frames behind the protocol result');
  assert.ok(h.frames.every(frame => (frame.update.text?.length ?? 0) <= 16));
});

test('committed end reconciles canonical reasoning only for its exact bound turn, step and seq', t => {
  const h = harness({ maxReasoning: 12 }); t.after(() => h.bridge.close()); h.arm(true); h.start();
  h.chunk(2, 0, { type: 'reasoning-delta', text: 'partial' });
  h.bridge.observeSession(h.agent.session, { seq: 22, type: 'assistant/message', data: { turn: 7, step: 2, message: { content: [
    { type: 'reasoning', text: 'prefix canonical ' },
    { type: 'text', get text() { throw new Error('reply must not be read'); } },
    { type: 'tool-call', get arguments() { throw new Error('arguments must not be read'); } },
    { type: 'reasoning', text: 'reasoning😀' },
  ] } } });
  h.end(3, 1);
  assert.equal(h.frames.at(-1).update.text, ' reasoning😀');
  assert.equal(h.frames.at(-1).update.eventType, 'assistant/message');
  assert.ok(h.frames.at(-1).update.text.length <= 12);
  assert.ok(h.frames.at(-1).update.text.isWellFormed());
  for (const mismatch of ['seq', 'turn', 'step']) {
    const other = harness(); t.after(() => other.bridge.close()); other.arm(true); other.start();
    other.bridge.observeSession(other.agent.session, { seq: mismatch === 'seq' ? 21 : 22, type: 'assistant/message',
      data: { turn: mismatch === 'turn' ? 6 : 7, step: mismatch === 'step' ? 3 : 2,
        message: { content: [{ type: 'reasoning', text: 'must not reconcile' }] } } });
    other.end(2, 0);
    assert.equal(other.frames.at(-1).update.text, undefined);
  }
});

test('canonical end omits hidden and failed-attempt content and authoritatively clears absent reasoning', t => {
  const hidden = harness(); t.after(() => hidden.bridge.close()); hidden.arm(false); hidden.start();
  hidden.bridge.observeSession(hidden.agent.session, { seq: 22, type: 'assistant/message', data: {
    turn: 7, step: 2, get message() { throw new Error('hidden content must not be read'); },
  } });
  hidden.end(2, 0);
  assert.equal(hidden.frames.at(-1).update.text, undefined);
  const failed = harness(); t.after(() => failed.bridge.close()); failed.arm(true); failed.start();
  failed.bridge.observeSession(failed.agent.session, { seq: 22, type: 'assistant/attempt', data: {
    turn: 7, step: 2, get message() { throw new Error('failed content must not be read'); },
  } });
  failed.bridge.observeStream(failed.agent, { type: 'end', attemptId: `${sid}:1`, revision: 2, index: 0,
    outcome: { kind: 'committed', eventType: 'assistant/attempt', seq: 22 } });
  assert.equal(failed.frames.at(-1).update.eventType, 'assistant/attempt');
  assert.equal(failed.frames.at(-1).update.text, undefined);
  const empty = harness(); t.after(() => empty.bridge.close()); empty.arm(true); empty.start();
  empty.bridge.observeSession(empty.agent.session, { seq: 22, type: 'assistant/message', data: { turn: 7, step: 2,
    message: { content: [{ type: 'text', get text() { throw new Error('reply must not be read'); } }] } } });
  empty.end(2, 0);
  assert.equal(empty.frames.at(-1).update.text, '');
});

async function fixtureInstallation(dir, version = '0.2.2-rc.1') {
  const root = path.join(dir, 'node_modules', '@deepseek-ai', 'dsh-agent');
  await mkdir(path.join(root, 'lib'), { recursive: true });
  await writeFile(path.join(root, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh-agent', version, main: './lib/index.js' }));
  await writeFile(path.join(root, 'lib', 'index.js'), '// Synthetic native package fixture.');
  const launcher = path.join(dir, 'launcher.mjs');
  await writeFile(launcher, '// Synthetic native launcher fixture.');
  return launcher;
}

test('live hook capability requires the exact verified native package version', async t => {
  const dir = await mkdtemp(path.join(fixtureTemp, '.dsh-live-version-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const launcher = await fixtureInstallation(dir);
  assert.equal(nativeLiveActivitySupported(launcher), true);
  await fixtureInstallation(dir, '0.2.1-rc.2');
  assert.equal(nativeLiveActivitySupported(launcher), false);
  assert.equal(nativeLiveActivitySupported(path.join(os.tmpdir(), 'absent-dsh-fixture', 'launcher.mjs')), false);
});

test('private fd3 controls relay the Web hook on ordered ACP stdout while preserving request replies and token fences',
  { skip: process.platform === 'win32' ? 'DSH runs in WSL; the native Socket(fd3) duplex fixture requires Unix pipes.' : false }, async t => {
  const dir = await mkdtemp(path.join(fixtureTemp, '.dsh-live-fd3-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const launcher = await fixtureInstallation(dir);
  const source = pathToFileURL(path.resolve(import.meta.dirname, '../src/acp/extension-inventory.mjs')).href;
  const script = `
    import { apply } from ${JSON.stringify(source)};
    import { createInterface } from 'node:readline';
    process.argv[1] = ${JSON.stringify(launcher)};
    const session = { id: ${JSON.stringify(sid)}, seq: 20 };
    const agent = { session };
    const hooks = new Map(); let cleanup;
    const ctx = { agents: new Map([[session.id, agent]]),
      on(name, fn, options) { const all = hooks.get(name) ?? []; all.push(fn); hooks.set(name, all); return () => {}; },
      effect(fn) { cleanup = fn(); } };
    apply(ctx);
    const lines = createInterface({ input: process.stdin });
    lines.on('line', line => {
      const command = JSON.parse(line);
      if (command.event) for (const fn of hooks.get(command.event) ?? []) {
        if (command.event === 'session/event') fn(session, command.value);
        else fn({ agent, frame: command.value });
      }
      if (command.protocolResult) process.stdout.write(JSON.stringify({jsonrpc:'2.0',id:999,result:{stopReason:'end_turn'}})+'\\n');
      process.stdout.write('ack\\n');
    });
    lines.on('close', () => { cleanup(); });
    process.stdout.write('ready\\n');
  `;
  const child = spawn(process.execPath, ['--input-type=module', '-e', script], { stdio: ['pipe', 'pipe', 'pipe', 'pipe'] });
  t.after(() => { child.kill(); });
  const output = createInterface({ input: child.stdio[3] });
  const frames = []; const errors = [];
  const controls = [];
  output.on('line', line => { const frame = JSON.parse(line); controls.push(frame); frames.push(frame); });
  child.stderr.on('data', data => errors.push(data.toString()));
  const stdout = createInterface({ input: child.stdout });
  const status = new EventEmitter();
  const wire = [];
  stdout.on('line', line => {
    if (!line.startsWith('{')) { status.emit('line', line); return; }
    const frame = JSON.parse(line);
    wire.push(frame);
    if (frame.jsonrpc === '2.0' && frame.method === '_harnesshub/activity') frames.push(frame.params);
  });
  assert.equal((await once(status, 'line'))[0], 'ready');
  const until = async predicate => {
    for (let index = 0; index < 100; index++) { if (predicate()) return; await sleep(10); }
    assert.fail('private native fixture did not settle: ' + JSON.stringify(frames.map(frame =>
      ({ id: frame.id, error: frame.error, event: frame.event, type: frame.update?.type }))) + errors.join(''));
  };
  const request = frame => child.stdio[3].write(JSON.stringify(frame) + '\n');
  const emit = async (event, value, protocolResult = false) => {
    const done = once(status, 'line');
    child.stdin.write(JSON.stringify({ event, value, protocolResult }) + '\n');
    await done;
  };
  request({ id: 1, operation: 'activity_subscribe', sessionId: sid, token, showThoughts: true });
  await until(() => frames.some(frame => frame.id === 1));
  assert.deepEqual(frames.find(frame => frame.id === 1).result, { live_activity: true });
  await emit('session/event', { seq: 20, type: 'turn/start', data: { turn: 7 } });
  await emit('agent/assistant-stream', { type: 'start', attemptId: `${sid}:1`, revision: 1, turn: 7, step: 0 });
  await emit('agent/assistant-stream', { type: 'chunk', attemptId: `${sid}:1`, revision: 2, index: 0,
    chunk: { type: 'reasoning-delta', text: 'synthetic streamed fixture' } });
  request({ id: 2, operation: 'turn_failure', sessionId: sid });
  await until(() => frames.some(frame => frame.id === 2) && frames.filter(frame => frame.event === 'activity').length >= 2);
  assert.equal(frames.find(frame => frame.id === 2).result.sessionId, sid);
  assert.equal(frames.filter(frame => frame.event === 'activity')[1].update.text, 'synthetic streamed fixture');
  await emit('agent/assistant-stream', { type: 'chunk', attemptId: `${sid}:1`, revision: 3, index: 1,
    chunk: { type: 'reasoning-delta', text: ' unflushed' } });
  await emit('session/event', { seq: 21, type: 'assistant/message', data: { turn: 7, step: 0,
    message: { content: [{ type: 'reasoning', text: 'synthetic streamed fixture unflushed' }] } } });
  await emit('agent/assistant-stream', { type: 'end', attemptId: `${sid}:1`, revision: 4, index: 2,
    outcome: { kind: 'committed', eventType: 'assistant/message', seq: 21 } }, true);
  await until(() => wire.some(frame => frame.id === 999));
  const resultIndex = wire.findIndex(frame => frame.id === 999);
  assert.equal(wire[resultIndex - 1].params.update.type, 'end');
  assert.equal(wire[resultIndex - 1].params.update.text, 'synthetic streamed fixture unflushed');
  request({ id: 3, operation: 'activity_unsubscribe', sessionId: sid, token });
  await until(() => frames.some(frame => frame.id === 3));
  await emit('agent/assistant-stream', { type: 'start', attemptId: `${sid}:2`, revision: 5, turn: 7, step: 1 });
  await sleep(20);
  assert.equal(frames.filter(frame => frame.event === 'activity').length, 4);
  assert.ok(controls.every(frame => frame.id !== undefined && frame.event === undefined));
  assert.ok(wire.every(frame => frame.jsonrpc === '2.0' && (frame.method === '_harnesshub/activity' || frame.id === 999)));
  child.stdin.end();
  await once(child, 'exit');
  assert.deepEqual(errors, []);
});
