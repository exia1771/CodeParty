import { test } from 'node:test';
import assert from 'node:assert/strict';
import { PassThrough, Writable } from 'node:stream';
import { AcpPeer } from '../src/native/peer.mjs';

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
  return { peer, inbound, lines };
}

const frame = value => `${JSON.stringify(value)}\n`;

function backpressuredHarness(t) {
  const inbound = new PassThrough();
  const lines = [];
  const callbacks = [];
  const outbound = new Writable({
    highWaterMark: 1,
    write(chunk, _encoding, done) {
      lines.push(JSON.parse(chunk));
      callbacks.push(done);
    },
  });
  const peer = new AcpPeer(inbound, outbound);
  t.after(() => peer.close());
  const flush = () => { while (callbacks.length) callbacks.shift()(); };
  return { peer, inbound, outbound, lines, callbacks, flush };
}

test('large session/load history survives split UTF-8 and the next RPC in the same chunk', async () => {
  const { peer, inbound, lines } = harness();
  const restoring = peer.request('session/load', { sessionId: 'old' }, 10000);
  const other = peer.request('session/new', {}, 10000);
  const prefix = Buffer.from(`{"jsonrpc":"2.0","id":${lines[0].id},"result":{"history":"`);
  inbound.write(prefix);
  const block = Buffer.from('长' + 'x'.repeat(1024 * 1024 - 3));
  for (let i = 0; i < 18; i++) {
    inbound.write(block.subarray(0, 1));
    inbound.write(block.subarray(1));
  }
  inbound.write('"}}\n' + frame({ jsonrpc: '2.0', id: lines[1].id, result: { ok: true } }));
  const { history } = await restoring;
  assert.equal(history.length, 18 * (1024 * 1024 - 2));
  assert.equal(history[0], '长');
  assert.equal((await other).ok, true);
  assert.equal(peer.noiseCount, 0);
});

test('AcpPeer keeps a backpressured prompt pending through permission and result frames', async t => {
  const { peer, inbound, outbound, lines, flush } = backpressuredHarness(t);
  const prompt = peer.request('session/prompt', {
    sessionId: 's1', prompt: [{ type: 'text', text: 'synthetic input '.repeat(8192) }],
  }, 0);
  // Attach immediately so a regression is an assertion failure, not an unhandled rejection.
  const result = prompt.then(value => ({ value }), error => ({ error: error.code }));
  assert.equal(outbound.writableNeedDrain, true);
  assert.equal(peer.closed, false);
  assert.equal(peer.activePrompt('s1')?.active, true);
  await assert.rejects(peer.request('session/prompt', { sessionId: 's1' }), { code: 'PROMPT_ACTIVE' });
  let permissionPending;
  peer.on('request', (_request, respond, meta) => {
    permissionPending = meta.isPending();
    assert.equal(respond({ outcome: { outcome: 'selected', optionId: 'allow-once' } }), true);
  });
  inbound.write(frame({ jsonrpc: '2.0', id: 'perm-1', method: 'session/request_permission', params: { sessionId: 's1' } }));
  assert.equal(permissionPending, true);
  flush();
  inbound.write(frame({ jsonrpc: '2.0', id: lines[0].id, result: { stopReason: 'end_turn' } }));
  assert.deepEqual(await result, { value: { stopReason: 'end_turn' } });
  assert.equal(peer.activePrompt('s1'), null);
  assert.equal(peer.noiseCount, 0);
  assert.equal(lines.filter(line => line.method === 'session/prompt').length, 1);
  const next = peer.request('session/prompt', { sessionId: 's1' }, 0);
  flush();
  inbound.write(frame({ jsonrpc: '2.0', id: lines.at(-1).id, result: { stopReason: 'end_turn' } }));
  await next;
  assert.equal(peer.noiseCount, 0);
});

test('AcpPeer accepts notifications and single-use responses once under backpressure', t => {
  const { peer, inbound, outbound, lines, flush } = backpressuredHarness(t);
  assert.equal(peer.notify('custom/ping', { synthetic: true }), true);
  assert.equal(outbound.writableNeedDrain, true);
  peer.on('request', (_request, respond) => {
    assert.equal(respond({ ok: true }), true);
    assert.equal(respond({ ok: true }), false);
  });
  inbound.write(frame({ jsonrpc: '2.0', id: 'rpc-1', method: 'custom/ping' }));
  flush();
  assert.deepEqual(lines, [
    { jsonrpc: '2.0', method: 'custom/ping', params: { synthetic: true } },
    { jsonrpc: '2.0', id: 'rpc-1', result: { ok: true } },
  ]);
});

for (const failure of ['write-error', 'close', 'throw', 'ended']) {
  test(`AcpPeer terminates pending requests on a real output failure: ${failure}`, async t => {
    const { peer, outbound, callbacks } = backpressuredHarness(t);
    const first = peer.request('session/prompt', { sessionId: 's1' }, 0);
    const second = peer.request('session/new', {}, 0);
    const rejected = Promise.all([
      assert.rejects(first, { code: 'PROCESS_IO_FAILED' }),
      assert.rejects(second, { code: 'PROCESS_IO_FAILED' }),
    ]);
    if (failure === 'write-error') callbacks.shift()(new Error('synthetic write failure'));
    if (failure === 'close') outbound.destroy();
    if (failure === 'throw') {
      outbound.write = () => { throw new Error('synthetic write failure'); };
      assert.equal(peer.notify('custom/ping'), false);
    }
    if (failure === 'ended') {
      outbound.end();
      assert.equal(peer.notify('custom/ping'), false);
    }
    await rejected;
    assert.equal(peer.closed, true);
    assert.equal(peer.activePrompt('s1'), null);
    assert.equal(peer.notify('custom/ping'), false);
    await assert.rejects(peer.request('session/new'), { code: 'PEER_CLOSED' });
  });
}

test('AcpPeer resolves requests by id and preserves RPC error codes and messages', async () => {
  const { peer, inbound, lines } = harness();
  const pending = peer.request('session/new', { cwd: '/tmp' }, 1000);
  await new Promise(resolve => setImmediate(resolve));
  inbound.write(frame({ jsonrpc: '2.0', id: lines.at(-1).id, result: { sessionId: 's1' } }));
  assert.deepEqual(await pending, { sessionId: 's1' });

  const failing = peer.request('session/resume', { sessionId: 'missing' }, 1000);
  await new Promise(resolve => setImmediate(resolve));
  inbound.write(frame({ jsonrpc: '2.0', id: lines.at(-1).id, error: { code: -32002, message: 'Session not found' } }));
  await assert.rejects(failing, error => error.code === -32002 && /Session not found/.test(error.message));
  peer.close();
});

test('AcpPeer emits metadata-only noise events and never leaks raw stdout content', () => {
  const { peer, inbound } = harness();
  const noise = [];
  peer.on('noise', info => noise.push(info));

  inbound.write('SECRET_TOKEN_12345 raw stdout noise\n');
  inbound.write(frame([{ jsonrpc: '2.0', id: 1, result: {} }]));
  inbound.write(frame({ jsonrpc: '1.0', id: 2, result: {} }));
  inbound.write(frame({ jsonrpc: '2.0', result: {} }));
  inbound.write(frame({ jsonrpc: '2.0', id: 3 }));
  inbound.write(frame({ jsonrpc: '2.0', id: 4, result: {}, error: { code: -1 } }));
  inbound.write(frame({ jsonrpc: '2.0', id: 999, result: {} }));

  assert.equal(peer.noiseCount, 7);
  assert.deepEqual(noise.map(item => item.reason), [
    'invalid-json',
    'invalid-frame',
    'invalid-frame',
    'unroutable-frame',
    'invalid-response-frame',
    'invalid-response-frame',
    'unknown-response-id',
  ]);
  assert.equal(JSON.stringify(noise).includes('SECRET_TOKEN_12345'), false);
  for (const entry of noise) {
    assert.deepEqual(Object.keys(entry).sort(), ['length', 'reason']);
    assert.equal(typeof entry.length, 'number');
  }
  peer.close();
});

test('AcpPeer absorbs late replies to timed-out requests via tombstones without emitting noise', async () => {
  const { peer, inbound, lines } = harness();
  const noise = [];
  peer.on('noise', info => noise.push(info));
  await assert.rejects(() => peer.request('session/new', {}, 15), { code: 'TIMEOUT' });
  const id = lines.at(-1).id;
  inbound.write(frame({ jsonrpc: '2.0', id, result: { sessionId: 'late' } }));
  assert.equal(noise.length, 0);
  peer.close();
});

test('AcpPeer enforces single-use respond and rejects duplicate incoming request IDs', () => {
  const { peer, inbound, lines } = harness();
  const noise = [];
  peer.on('noise', info => noise.push(info));
  let count = 0;
  let responder;
  peer.on('request', (_frame, respond) => {
    count += 1;
    responder = respond;
  });

  const rpc = { jsonrpc: '2.0', id: 'perm-1', method: 'custom/ping', params: {} };
  inbound.write(frame(rpc));
  assert.equal(responder({ ok: true }), true);
  assert.equal(responder({ ok: true }), false);
  inbound.write(frame(rpc));
  assert.equal(count, 1);
  assert.equal(noise.at(-1)?.reason, 'duplicate-request-id');
  assert.equal(lines.filter(item => item.id === 'perm-1').length, 1);
  peer.close();
});

test('AcpPeer invalidates pending permission RPC synchronously before the next frame in the same stdout chunk', async () => {
  const { peer, inbound, lines } = harness();
  const prompt = peer.request('session/prompt', { sessionId: 's1' }, 0);
  const promptId = lines.at(-1).id;
  let capturedMeta;
  let capturedRespond;
  peer.on('request', (_frame, respond, meta) => {
    capturedMeta = meta;
    capturedRespond = respond;
  });

  inbound.write(frame({ jsonrpc: '2.0', id: 'perm-old', method: 'session/request_permission', params: { sessionId: 's1' } }));
  assert.equal(capturedMeta.isPending(), true);

  inbound.write(
    frame({ jsonrpc: '2.0', id: promptId, result: { stopReason: 'end_turn' } })
    + frame({ jsonrpc: '2.0', id: 'perm-late', method: 'session/request_permission', params: { sessionId: 's1' } }),
  );

  assert.equal(capturedMeta.isPending(), false, 'late permission arriving after prompt result in same chunk is not pending');
  assert.equal(capturedRespond({ outcome: { outcome: 'selected', optionId: 'allow-once' } }), false);
  assert.equal(lines.find(item => item.id === 'perm-old')?.result?.outcome?.outcome, 'cancelled');
  await prompt;
  peer.close();
});

test('AcpPeer reports truncated trailing frame on EOF and rejects pending requests with PROCESS_EXIT', async () => {
  const { peer, inbound } = harness();
  const noise = [];
  peer.on('noise', info => noise.push(info));
  const pending = peer.request('session/prompt', { sessionId: 's1' }, 0);
  inbound.write('{"jsonrpc":"2.0","id":99');
  inbound.end();
  await assert.rejects(pending, { code: 'PROCESS_EXIT' });
  assert.equal(noise.at(-1)?.reason, 'truncated-frame');
  assert.equal(peer.closed, true);
});
