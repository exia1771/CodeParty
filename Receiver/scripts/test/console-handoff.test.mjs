// Detection and bounded hand-off logic for the management console. The registry/process side is
// exercised only on Windows; this file runs everywhere.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import { CONSOLE_APP_ID, portOpen, probeConsole, waitForHandoff } from '../console-handoff.mjs';
import { HEALTH_APP } from '../../ui/server.mjs';

function tick(step = 100) {
  let value = 0;
  return () => (value += step);
}

test('the health marker is one fixed application id shared with the page server', () => {
  assert.equal(CONSOLE_APP_ID, HEALTH_APP);
  assert.equal(CONSOLE_APP_ID, 'code-party-receiver-console');
});

test('probeConsole distinguishes our page, an unrelated service and a closed port', async t => {
  const ours = http.createServer((request, response) => {
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.end(JSON.stringify({ app: CONSOLE_APP_ID }));
  });
  await new Promise(resolve => ours.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => ours.close(resolve)));
  assert.equal(await probeConsole(ours.address().port), 'ours');

  const foreign = http.createServer((request, response) => {
    response.writeHead(200, { 'Content-Type': 'text/html' });
    response.end('<title>something else</title>');
  });
  await new Promise(resolve => foreign.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => foreign.close(resolve)));
  assert.equal(await probeConsole(foreign.address().port), 'foreign');

  const port = await new Promise(resolve => {
    const server = http.createServer();
    server.listen(0, '127.0.0.1', () => { const value = server.address().port; server.close(() => resolve(value)); });
  });
  assert.equal(await probeConsole(port), 'closed');
  assert.equal(await portOpen(port), false);
});

test('the handoff waits for our own page to exit, then starts exactly once', async () => {
  const states = ['ours', 'ours', 'closed'];
  const result = await waitForHandoff({
    port: 5619, timeoutMs: 1000, pollMs: 10,
    probe: async () => states.shift() ?? 'closed', open: async () => false,
    sleep: async () => {}, now: tick(100),
  });
  assert.deepEqual(result, { result: 'ready' });
});

test('an unrelated service taking the port aborts the handoff', async () => {
  const result = await waitForHandoff({
    port: 5619, timeoutMs: 1000, pollMs: 10,
    probe: async () => 'foreign', open: async () => true,
    sleep: async () => {}, now: tick(100),
  });
  assert.deepEqual(result, { result: 'foreign' });
});

test('a bounded wait expires instead of holding the port forever', async () => {
  const result = await waitForHandoff({
    port: 5619, timeoutMs: 250, pollMs: 10,
    probe: async () => 'ours', open: async () => true,
    sleep: async () => {}, now: tick(50),
  });
  assert.deepEqual(result, { result: 'timeout' });
});

test('a closed probe with something still listening keeps waiting, not starting twice', async () => {
  const result = await waitForHandoff({
    port: 5619, timeoutMs: 300, pollMs: 10,
    probe: async () => 'closed', open: async () => true,
    sleep: async () => {}, now: tick(100),
  });
  assert.deepEqual(result, { result: 'timeout' });
});

test('a stalled response is cut off by the total deadline instead of waiting for end', async t => {
  const server = http.createServer((request, response) => {
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.write('{"app":"code-party-'); // deliberately never end
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => { server.closeAllConnections(); return new Promise(resolve => server.close(resolve)); });
  const started = Date.now();
  const state = await probeConsole(server.address().port, { timeoutMs: 120 });
  assert.notEqual(state, 'ours');
  assert.ok(Date.now() - started < 1500, 'the probe is bounded by its own deadline');
});

test('a body over the limit is rejected without waiting for end', async t => {
  const server = http.createServer((request, response) => {
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.write(JSON.stringify({ app: CONSOLE_APP_ID, padding: 'x'.repeat(8192) }));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => { server.closeAllConnections(); return new Promise(resolve => server.close(resolve)); });
  assert.equal(await probeConsole(server.address().port, { timeoutMs: 500, maxBytes: 64 }), 'foreign');
});

test('an aborted response is not mistaken for our page', async t => {
  const server = http.createServer((request, response) => {
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.write('{"app":"');
    response.destroy();
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => { server.closeAllConnections(); return new Promise(resolve => server.close(resolve)); });
  assert.notEqual(await probeConsole(server.address().port, { timeoutMs: 500 }), 'ours');
});
