import { test } from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { AcpPeer, spawnCommand } from '../src/native/peer.mjs';
import { secretRedactor } from '../../common/secret-redaction.mjs';

const fixture = fileURLToPath(new URL('./mock-acp-process.mjs', import.meta.url));

test('AcpPeer handles handshake, protocol noise without leaking payload, and stderr bounding with redaction', async t => {
  const peer = new AcpPeer({
    executable: fixture,
    args: [],
    cwd: path.dirname(fixture),
    redactor: secretRedactor(['sk-secret-stderr-777']),
  });
  t.after(() => peer.shutdown());

  const noise = [];
  peer.on('protocol-noise', evt => noise.push(evt));

  const init = await peer.request('initialize', { protocolVersion: 1 });
  assert.equal(init.agentInfo.name, 'minimax-code');
  assert.ok(noise.some(n => n.reason === 'non_json_line'));
  assert.ok(noise.some(n => n.reason === 'malformed_jsonrpc'));
  assert.ok(noise.some(n => n.reason === 'unknown_response_id'));
  assert.equal(JSON.stringify(noise).includes('sk-secret-should-not-matter'), false);

  const res = await peer.request('echo/stderr', { value: 'hello' });
  assert.equal(res.echoed, 'hello');
  const deadline = performance.now() + 500;
  while (!peer.recentStderr.some(line => line.includes('diagnostic stderr line 1')) && performance.now() < deadline) {
    await new Promise(resolve => setTimeout(resolve, 10));
  }
  assert.ok(peer.recentStderr.some(line => line.includes('diagnostic stderr line 1')));
  assert.equal(peer.recentStderr.join('\n').includes('sk-secret-stderr-777'), false);
});

test('AcpPeer records timeout tombstones so late responses emit protocol-noise cleanly', async t => {
  const peer = new AcpPeer({ executable: fixture, args: [], cwd: path.dirname(fixture) });
  t.after(() => peer.shutdown());

  const noise = [];
  peer.on('protocol-noise', evt => noise.push(evt));
  await peer.request('initialize', { protocolVersion: 1 });

  await assert.rejects(
    peer.request('slow/timeout', { delayMs: 90 }, { timeoutMs: 25 }),
    err => err.code === 'TIMEOUT',
  );
  await new Promise(resolve => setTimeout(resolve, 130));
  assert.ok(noise.some(n => n.reason === 'late_response_after_timeout'));
});

test('AcpPeer accepts large history only for the pending resume', async t => {
  const peer = new AcpPeer({ executable: fixture, args: [], cwd: path.dirname(fixture) });
  t.after(() => peer.shutdown());
  const result = await peer.request('session/resume', { sessionId: 'old' }, { timeoutMs: 10000 });
  assert.equal(result.sessionId, 'old');
  assert.equal(result.history.length, 17 * 1024 * 1024);
  assert.equal((await peer.request('echo/stderr', { value: 'ok' })).echoed, 'ok');
});

test('AcpPeer survives >16 MiB oversized stdout line without losing subsequent RPC frames', async t => {
  const peer = new AcpPeer({ executable: fixture, args: [], cwd: path.dirname(fixture) });
  t.after(() => peer.shutdown());

  const noise = [];
  peer.on('protocol-noise', evt => noise.push(evt));
  await peer.request('initialize', { protocolVersion: 1 });

  const res = await peer.request('test/oversized', { bytes: 16 * 1024 * 1024 + 512 }, { timeoutMs: 10_000 });
  assert.equal(res.survived, true);
  assert.ok(noise.some(n => n.reason === 'oversized_line' && n.bytes > 16 * 1024 * 1024));
});

test('AcpPeer delivers bidirectional incoming requests once and handles handler errors', async t => {
  const peer = new AcpPeer({
    executable: fixture,
    args: [],
    cwd: path.dirname(fixture),
    onRequest: async method => {
      if (method === 'session/request_permission') return { outcome: { outcome: 'selected', optionId: 'allow_once' } };
      throw Object.assign(new Error('handler exploded'), { rpcCode: -32050 });
    },
  });
  t.after(() => peer.shutdown());

  await peer.request('initialize', { protocolVersion: 1 });
  const perm = await peer.request('trigger/permission', { sessionId: 's1' });
  assert.deepEqual(perm.clientResponse, { outcome: { outcome: 'selected', optionId: 'allow_once' } });

  const boom = await peer.request('throw/handler', {});
  assert.equal(boom.error.code, -32050);
  assert.equal(boom.error.message, 'handler exploded');
});

test('spawnCommand launches js files with node and handles native executables', () => {
  const jsCmd = spawnCommand('/opt/mcode/cli.js', ['acp']);
  assert.equal(jsCmd.file, process.execPath);
  assert.deepEqual(jsCmd.args, ['/opt/mcode/cli.js', 'acp']);

  const binCmd = spawnCommand('mcode', ['acp']);
  assert.equal(binCmd.file, 'mcode');
  assert.deepEqual(binCmd.args, ['acp']);
});
