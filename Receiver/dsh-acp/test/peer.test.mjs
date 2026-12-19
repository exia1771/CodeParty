import { test } from 'node:test';
import assert from 'node:assert/strict';
import { PassThrough } from 'node:stream';
import { AcpPeer } from '../src/acp/peer.mjs';

function harness() {
  const inbound = new PassThrough();
  const outbound = new PassThrough();
  const peer = new AcpPeer(inbound, outbound);
  const lines = [];
  let buffer = '';
  outbound.on('data', chunk => {
    buffer += chunk;
    let newline;
    while ((newline = buffer.indexOf('\n')) >= 0) {
      lines.push(JSON.parse(buffer.slice(0, newline)));
      buffer = buffer.slice(newline + 1);
    }
  });
  return { peer, inbound, outbound, lines };
}

const frame = value => `${JSON.stringify(value)}\n`;

test('resolves a request by id', async () => {
  const { peer, inbound, lines } = harness();
  const pending = peer.request('session/new', { cwd: '/tmp' }, 1000);
  await new Promise(resolve => setImmediate(resolve));
  inbound.write(frame({ jsonrpc: '2.0', id: lines.at(-1).id, result: { sessionId: 's1' } }));
  assert.deepEqual(await pending, { sessionId: 's1' });
});

test('a broken child stdin rejects initialization through the normal ACP shutdown path', async () => {
  const { peer, outbound } = harness();
  const pending = peer.request('initialize', {}, 1000);
  outbound.emit('error', Object.assign(new Error('write EPIPE'), { code: 'EPIPE' }));
  await assert.rejects(pending, { code: 'PROCESS_IO_FAILED' });
  assert.equal(peer.closed, true);
});

test('noise never carries raw line content', () => {
  const { peer, inbound } = harness();
  const noise = [];
  peer.on('noise', info => noise.push(info));
  inbound.write('SECRET-MARKER text that must not be logged\n');
  assert.equal(peer.noiseCount, 1);
  assert.equal(noise[0].reason, 'invalid-json');
  assert.equal(noise[0].prefix, undefined);
  assert.equal(noise[0].text, undefined);
  assert.equal(typeof noise[0].length, 'number');
});

test('answers a server request through the respond callback', async () => {
  const { peer, inbound, lines } = harness();
  peer.on('request', (request, respond) => respond({ outcome: { outcome: 'cancelled' } }));
  inbound.write(frame({ jsonrpc: '2.0', id: 41, method: 'session/request_permission', params: {} }));
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(lines.at(-1), { jsonrpc: '2.0', id: 41, result: { outcome: { outcome: 'cancelled' } } });
});

test('a response without result or error is invalid', () => {
  const { peer, inbound } = harness();
  const noise = [];
  peer.on('noise', info => noise.push(info));
  inbound.write(frame({ jsonrpc: '2.0', id: 1 }));
  assert.equal(noise[0].reason, 'invalid-response-frame');
});

test('a late answer to a timed-out request is not noise', async () => {
  const { peer, inbound, lines } = harness();
  const noise = [];
  peer.on('noise', info => noise.push(info));
  await assert.rejects(() => peer.request('session/new', {}, 10), error => error.code === 'TIMEOUT');
  const id = lines.at(-1).id;
  inbound.write(frame({ jsonrpc: '2.0', id, result: {} }));
  assert.equal(noise.length, 0);
});

test('native prompt completion has no deadline even when a legacy caller passes one', async () => {
  const { peer, inbound, lines } = harness();
  let finished = false;
  const result = peer.request('session/prompt', { sessionId: 'long-session' }, 10).then(value => { finished = true; return value; });
  await new Promise(resolve => setTimeout(resolve, 60));
  assert.equal(finished, false);
  inbound.write(frame({ jsonrpc: '2.0', id: lines.at(-1).id, result: { stopReason: 'end_turn' } }));
  assert.deepEqual(await result, { stopReason: 'end_turn' });
});

test('EOF closes the peer and fails fast afterwards', async () => {
  const { peer, inbound } = harness();
  const pending = peer.request('session/prompt', {}, 5000);
  inbound.end();
  await assert.rejects(pending, error => error.code === 'PROCESS_EXIT');
  assert.equal(peer.closed, true);
  await assert.rejects(() => peer.request('session/prompt', {}, 100), error => error.code === 'PEER_CLOSED');
});

test('a trailing frame without newline is reported, not executed', async () => {
  const { peer, inbound } = harness();
  const noise = [];
  peer.on('noise', info => noise.push(info));
  inbound.write('{"jsonrpc":"2.0","id":9,"result":{}}');
  inbound.end();
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(noise[0].reason, 'truncated-frame');
});

test('incoming RPC responds once and duplicate ids are ignored', () => {
  const { peer, inbound, lines } = harness();
  let answer, count = 0;
  peer.on('request', (_, respond) => { count++; answer = respond; });
  const rpc = { jsonrpc: '2.0', id: 'fixed-rpc', method: 'session/request_permission', params: { sessionId: 's1' } };
  inbound.write(frame(rpc));
  assert.equal(answer({ outcome: { outcome: 'cancelled' } }), true);
  assert.equal(answer({ outcome: { outcome: 'cancelled' } }), false);
  inbound.write(frame(rpc));
  assert.equal(count, 1);
  assert.equal(lines.filter(item => item.id === 'fixed-rpc').length, 1);
  peer.close();
});

test('prompt completion invalidates permission RPC synchronously before the next stdout frame', async () => {
  const { peer, inbound, lines } = harness();
  const prompt = peer.request('session/prompt', { sessionId: 's1' }, 1000);
  const promptId = lines.at(-1).id;
  let request, reply;
  peer.on('request', (_, respond, current) => { request = current; reply = respond; });
  inbound.write(frame({ jsonrpc: '2.0', id: 'old', method: 'session/request_permission', params: { sessionId: 's1' } }));
  const token = request.promptToken;
  let ended = false;
  peer.on('prompt-ended', () => { ended = true; });
  inbound.write(frame({ jsonrpc: '2.0', id: promptId, result: { stopReason: 'end_turn' } }) +
    frame({ jsonrpc: '2.0', id: 'late', method: 'session/request_permission', params: { sessionId: 's1' } }));
  assert.equal(ended, true);
  assert.equal(token.active, false);
  assert.equal(peer.activePrompt('s1'), null);
  assert.equal(request.promptToken, null);
  assert.equal(reply({ outcome: { outcome: 'selected', optionId: 'allow-once' } }), false);
  assert.equal(lines.filter(item => item.id === 'old').length, 1);
  assert.equal(lines.find(item => item.id === 'old').result.outcome.outcome, 'cancelled');
  await prompt;
  peer.close();
});

test('a resumed session can approve a new prompt but cannot revive pre-close callbacks', async () => {
  const { peer, inbound, lines } = harness();
  const requests = [];
  peer.on('request', (_, respond, current) => requests.push({ respond, current }));
  const request = id => frame({ jsonrpc: '2.0', id, method: 'session/request_permission', params: { sessionId: 's1' } });
  const result = () => frame({ jsonrpc: '2.0', id: lines.at(-1).id, result: {} });
  inbound.write(request('old'));
  const close = peer.request('session/close', { sessionId: 's1' }, 1000);
  inbound.write(result());
  await close;
  assert.equal(requests[0].current.isPending(), false);
  const resume = peer.request('session/resume', { sessionId: 's1' }, 1000);
  inbound.write(result());
  await resume;
  const prompt = peer.request('session/prompt', { sessionId: 's1' }, 1000);
  const complete = result();
  inbound.write(request('new'));
  assert.equal(requests[0].respond({ outcome: { outcome: 'cancelled' } }), false);
  assert.equal(requests[1].respond({ outcome: { outcome: 'selected', optionId: 'allow-once' } }), true);
  assert.equal(lines.at(-1).id, 'new');
  inbound.write(complete);
  await prompt;
  peer.close();
});

for (const boundary of ['cancel', 'close', 'error', 'exit']) test(`pending native approvals stop at ${boundary}`, async () => {
  const { peer, inbound, lines } = harness();
  const prompt = peer.request('session/prompt', { sessionId: 's1' }, 1000).catch(() => {});
  const promptId = lines.at(-1).id;
  let reply, request;
  peer.on('request', (_, respond, current) => { reply = respond; request = current; });
  inbound.write(frame({ jsonrpc: '2.0', id: 'permission', method: 'session/request_permission', params: { sessionId: 's1' } }));
  if (boundary === 'cancel') peer.notify('session/cancel', { sessionId: 's1' });
  if (boundary === 'close') {
    const close = peer.request('session/close', { sessionId: 's1' }, 1000);
    inbound.write(frame({ jsonrpc: '2.0', id: lines.at(-1).id, result: {} }));
    await close;
  }
  if (boundary === 'error') inbound.write(frame({ jsonrpc: '2.0', id: promptId, error: { code: -1 } }));
  if (boundary === 'exit') { inbound.end(); await prompt; }
  assert.equal(request.isPending(), false);
  assert.equal(reply({ outcome: { outcome: 'selected', optionId: 'allow-once' } }), false);
  peer.close();
  await prompt;
});
