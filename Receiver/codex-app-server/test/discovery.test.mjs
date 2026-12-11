import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, rm, stat, unlink, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createServer } from 'node:http';
import { ACCESS_TOKEN_FILE, DiscoveryReceiver, announceBody, announceFailure, harnessVersion, loadAccessToken, replaceAccessToken } from '../src/discovery.mjs';
import { acquireStateLock } from '../src/connector.mjs';
import { HubError } from '../../dsh-acp/src/hub/http.mjs';
import { Store } from '../../dsh-acp/src/store.mjs';

const CREDENTIAL = 'hhr_' + 'c'.repeat(43);
const SELF = { harness: { name: 'Codex', version: '0.163.0-alpha.11.2' }, receiver: { name: 'codex-app-server', version: '0.1.0' }, host: 'Synthetic @ HOST' };
const pending = { discovery_id: 'd1', status: 'pending', poll_after_ms: 1 };
const dismissed = { discovery_id: 'd1', status: 'dismissed', poll_after_ms: 1 };
const accepted = { discovery_id: 'd1', status: 'accepted', agent_id: 'a1', connector_id: 'c1' };

test('stop aborts a stalled discovery HTTP request before releasing the state lock', async t => {
  const f = await fixture(t);
  let requested = false;
  const server = createServer(() => { requested = true; });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(async () => {
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
  });
  f.config.hub.baseUrl = `http://127.0.0.1:${server.address().port}`;
  const receiver = f.receiver(undefined, fakeConnector().create);
  const running = f.run(receiver);
  await until(() => requested);
  const start = performance.now();
  await receiver.stop();
  await running;
  assert.ok(performance.now() - start < 1000, 'Stop must cancel discovery network work');
  await assert.rejects(readFile(path.join(f.stateDir, 'connector.lock')), { code: 'ENOENT' });
});

async function fixture(t) {
  const dir = await mkdtemp(path.join(tmpdir(), 'codex-discovery-'));
  const stateDir = path.join(dir, 'state');
  const store = await Store.open(stateDir);
  const receivers = [], running = [], lines = [];
  t.after(async () => {
    for (const receiver of receivers) await receiver.stop();
    await Promise.allSettled(running);
    await rm(dir, { recursive: true, force: true });
  });
  const log = Object.fromEntries(['info', 'warn', 'error', 'debug'].map(level => [level, (event, fields) => lines.push({ level, event, ...fields })]));
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', mode: 'discovery', token: null, credential: CREDENTIAL, suggestedName: 'Codex' },
    codex: { executable: process.execPath, home: path.join(dir, 'home'), workspace: path.join(dir, 'work'), model: null, sandbox: 'read-only', approvalPolicy: 'on-request' },
    poll: { inboxMs: 10, discoveryMs: 10, backoffMs: [1, 2], promptTimeoutMs: 500, permissionTimeoutMs: 500 },
    stateDir,
  };
  return {
    dir, stateDir, store, log, config, lines,
    receiver(hub, createConnector, describe = async () => SELF) {
      const receiver = new DiscoveryReceiver({ config, log, hub, store, createConnector, describe });
      receivers.push(receiver);
      return receiver;
    },
    run(receiver) { const promise = receiver.run(); running.push(promise); return promise; },
  };
}

function announceHub(script, meta = { entries: { receiver_discovery: true } }) {
  const calls = [];
  return {
    calls,
    async meta() { return meta; },
    async post(route, body) {
      assert.equal(route, '/api/v1/receivers/announce');
      calls.push(structuredClone(body));
      const result = script[Math.min(calls.length - 1, script.length - 1)];
      if (result instanceof Error) throw result;
      return result;
    },
  };
}

function fakeConnector() {
  const started = [], stopped = [];
  let onAuthFailed;
  return {
    started, stopped,
    loseAuth() { onAuthFailed(); },
    async create(args) {
      const token = args.config.hub.token;
      started.push(token);
      onAuthFailed = args.onAuthFailed;
      let didStop = false;
      return { async stop() {
        if (!didStop) {
          didStop = true;
          stopped.push(token);
          await unlink(path.join(args.store.dir, 'connector.lock')).catch(() => {});
          await unlink(path.join(args.store.dir, 'connector.pid')).catch(() => {});
        }
        return 0;
      } };
    },
  };
}

async function until(condition) {
  const deadline = Date.now() + 3000;
  while (!condition()) {
    if (Date.now() > deadline) throw new Error('Timed out waiting for discovery state.');
    await new Promise(resolve => setTimeout(resolve, 5));
  }
}

test('proposed token persists separately from state and rotates explicitly', async t => {
  const { stateDir, store } = await fixture(t);
  await acquireStateLock(stateDir);
  await store.ensureInstallationId(() => '22222222-2222-4222-8222-222222222222');
  const token = await loadAccessToken(stateDir);
  assert.match(token, /^[A-Za-z0-9_-]{43}$/);
  assert.equal(await loadAccessToken(stateDir), token);
  assert.equal((await readFile(path.join(stateDir, 'state.json'), 'utf8')).includes(token), false);
  if (process.platform !== 'win32') assert.equal((await stat(path.join(stateDir, ACCESS_TOKEN_FILE))).mode & 0o777, 0o600);
  const replaced = await replaceAccessToken(stateDir);
  assert.notEqual(replaced, token);
  assert.equal(await loadAccessToken(stateDir), replaced);
});

test('malformed saved token is replaced before announcement', async t => {
  const { stateDir } = await fixture(t);
  await acquireStateLock(stateDir);
  await writeFile(path.join(stateDir, ACCESS_TOKEN_FILE), 'broken');
  assert.match(await loadAccessToken(stateDir), /^[A-Za-z0-9_-]{43}$/);
});

test('announcement identifies Codex app-server and omits unknown optional metadata', () => {
  const body = announceBody({ installationId: 'i1', token: 't'.repeat(43), self: SELF, suggestedName: 'Codex' });
  assert.equal(body.entry_type, 'codex-app-server');
  assert.deepEqual(body.harness, SELF.harness);
  assert.deepEqual(body.receiver, SELF.receiver);
  const bare = announceBody({ installationId: 'i1', token: 't'.repeat(43), self: { harness: { name: 'Codex' }, receiver: { name: 'codex-app-server' } } });
  assert.deepEqual(bare, { installation_id: 'i1', proposed_token: 't'.repeat(43), harness: { name: 'Codex' }, receiver: { name: 'codex-app-server' }, entry_type: 'codex-app-server' });
});

test('default Codex descriptor announces successfully without a mocked description', async t => {
  const f = await fixture(t);
  f.config.codex.executable = path.join(f.dir, 'unavailable-synthetic-codex');
  const hub = announceHub([accepted]);
  const connector = fakeConnector();
  const receiver = f.receiver(hub, connector.create, null);
  const running = f.run(receiver);
  await until(() => connector.started.length === 1);
  const manifest = JSON.parse(await readFile(new URL('../package.json', import.meta.url), 'utf8'));
  assert.deepEqual(hub.calls[0].harness, { name: 'Codex' });
  assert.deepEqual(hub.calls[0].receiver, { name: 'codex-app-server', version: manifest.version });
  assert.equal(hub.calls[0].entry_type, 'codex-app-server');
  assert.equal(f.lines.some(line => line.event === 'discovery-retry'), false);
  await receiver.stop();
  await running;
});

test('an invalid local descriptor fails instead of retrying as a Hub connection error', async t => {
  const f = await fixture(t);
  f.config.harness = { profileId: 'synthetic' };
  const hub = announceHub([accepted]);
  const receiver = f.receiver(hub, fakeConnector().create, null);
  await assert.rejects(Promise.race([
    f.run(receiver),
    new Promise((_, reject) => {
      const timer = setTimeout(() => reject(new Error('Local descriptor errors must fail promptly')), 1000);
      timer.unref();
    }),
  ]), { code: 'CONFIG_INVALID' });
  assert.equal(hub.calls.length, 0);
  assert.equal(f.lines.some(line => line.event === 'discovery-retry'), false);
  await assert.rejects(readFile(path.join(f.stateDir, 'connector.lock')), { code: 'ENOENT' });
});

test('pending and dismissed poll until accepted, handing the saved token to the connector', async t => {
  const f = await fixture(t);
  const hub = announceHub([pending, pending, dismissed, accepted]);
  const connector = fakeConnector();
  const receiver = f.receiver(hub, connector.create);
  const running = f.run(receiver);
  await until(() => connector.started.length === 1);
  assert.equal(hub.calls.length, 4);
  assert.equal(hub.calls[0].proposed_token, connector.started[0]);
  assert.equal(new Set(hub.calls.map(call => call.installation_id)).size, 1);
  assert.deepEqual(f.lines.map(line => line.event), ['discovery-pending', 'discovery-dismissed', 'discovery-accepted']);
  assert.equal(JSON.stringify(f.lines).includes(connector.started[0]), false);
  assert.equal(JSON.stringify(f.lines).includes(CREDENTIAL), false);
  await receiver.stop();
  await running;
  assert.deepEqual(connector.stopped, connector.started);
  await assert.rejects(() => readFile(path.join(f.stateDir, 'connector.lock')), { code: 'ENOENT' });
});

test('runtime 401 stops the old connector before rotating token and announcing again', async t => {
  const f = await fixture(t);
  const hub = announceHub([accepted, pending, accepted]);
  const connector = fakeConnector();
  const receiver = f.receiver(hub, connector.create);
  const running = f.run(receiver);
  await until(() => connector.started.length === 1);
  connector.loseAuth();
  await until(() => connector.started.length === 2);
  assert.deepEqual(connector.stopped, [connector.started[0]]);
  assert.notEqual(connector.started[0], connector.started[1]);
  // The old token is offered once more; only "pending" (friend deleted) rotates it.
  assert.equal(hub.calls[1].proposed_token, connector.started[0]);
  assert.equal(hub.calls[2].proposed_token, connector.started[1]);
  assert.equal((await readFile(path.join(f.stateDir, ACCESS_TOKEN_FILE), 'utf8')).trim(), connector.started[1]);
  assert.ok(f.lines.some(line => line.event === 'discovery-token-replaced'));
  await receiver.stop();
  await running;
});

test('a 401 while the Hub still accepts the token keeps it (e.g. a Hub shutting down)', async t => {
  const f = await fixture(t);
  const hub = announceHub([accepted, accepted]);
  const connector = fakeConnector();
  const receiver = f.receiver(hub, connector.create);
  const running = f.run(receiver);
  await until(() => connector.started.length === 1);
  connector.loseAuth();
  await until(() => connector.started.length === 2);
  assert.equal(connector.started[1], connector.started[0]);
  assert.equal(hub.calls[1].proposed_token, connector.started[0]);
  assert.equal((await readFile(path.join(f.stateDir, ACCESS_TOKEN_FILE), 'utf8')).trim(), connector.started[0]);
  assert.ok(f.lines.some(line => line.event === 'discovery-token-kept'));
  await receiver.stop();
  await running;
});

test('native sign-in failure stops discovery without reannouncing or rotating the Hub token', async t => {
  const f = await fixture(t);
  const hub = announceHub([accepted]);
  let connector;
  const receiver = f.receiver(hub, async args => {
    connector = args;
    return { stop: () => unlink(path.join(f.stateDir, 'connector.lock')) };
  });
  const running = f.run(receiver);
  const stopped = assert.rejects(running, { code: 'MINIMAX_AUTH_REQUIRED' });
  await until(() => connector);
  connector.onHarnessAuthFailed(Object.assign(new Error('Native sign-in required'), { code: 'MINIMAX_AUTH_REQUIRED' }));
  await stopped;
  assert.equal(hub.calls.length, 1);
  assert.equal((await readFile(path.join(f.stateDir, ACCESS_TOKEN_FILE), 'utf8')).trim(), connector.config.hub.token);
  await assert.rejects(readFile(path.join(f.stateDir, 'connector.lock')), { code: 'ENOENT' });
});

test('accepted but immediately revoked token also rotates and returns to discovery', async t => {
  const f = await fixture(t);
  const connector = fakeConnector();
  let attempts = 0;
  const receiver = f.receiver(announceHub([accepted]), async args => {
    if (++attempts === 1) throw new HubError(401, 'TOKEN_REVOKED', 'synthetic-secret', false);
    return connector.create(args);
  });
  const running = f.run(receiver);
  await until(() => connector.started.length === 1);
  assert.equal(attempts, 2);
  assert.equal(f.lines.some(line => line.event === 'discovery-restarted'), true);
  assert.equal(JSON.stringify(f.lines).includes('synthetic-secret'), false);
  await receiver.stop();
  await running;
});

for (const phase of ['runtime', 'startup']) {
  test(`${phase} 401 cannot overwrite a competing receiver token after losing the lock`, async t => {
    const f = await fixture(t);
    const hub = announceHub([accepted]);
    const connector = fakeConnector();
    const competitorToken = 'q'.repeat(43);
    const takeover = async () => {
      await writeFile(path.join(f.stateDir, 'connector.lock'), String(process.ppid));
      await writeFile(path.join(f.stateDir, ACCESS_TOKEN_FILE), `${competitorToken}\n`);
    };
    const receiver = f.receiver(hub, async args => {
      if (phase === 'startup') {
        await unlink(path.join(f.stateDir, 'connector.lock'));
        await takeover();
        throw new HubError(401, 'TOKEN_REVOKED', 'synthetic', false);
      }
      const instance = await connector.create(args);
      return { async stop() { await instance.stop(); await takeover(); return 0; } };
    });
    const running = receiver.run();
    // Attach the rejection handler before triggering the handoff.
    const rejected = assert.rejects(running, { code: 'INSTANCE_LOCKED' });
    if (phase === 'runtime') {
      await until(() => connector.started.length === 1);
      connector.loseAuth();
    }
    await rejected;
    assert.equal(hub.calls.length, 1);
    assert.equal((await readFile(path.join(f.stateDir, ACCESS_TOKEN_FILE), 'utf8')).trim(), competitorToken);
    assert.equal((await readFile(path.join(f.stateDir, 'connector.lock'), 'utf8')).trim(), String(process.ppid));
    assert.equal(f.lines.some(line => line.event === 'discovery-restarted'), false);
  });
}

test('token creation and rotation require this process to own the state lock', async t => {
  const { stateDir } = await fixture(t);
  await assert.rejects(() => loadAccessToken(stateDir), { code: 'INSTANCE_LOCKED' });
  await assert.rejects(() => replaceAccessToken(stateDir), { code: 'INSTANCE_LOCKED' });
  await assert.rejects(() => readFile(path.join(stateDir, ACCESS_TOKEN_FILE)), { code: 'ENOENT' });
  const token = 'z'.repeat(43);
  await writeFile(path.join(stateDir, ACCESS_TOKEN_FILE), `${token}\n`);
  await writeFile(path.join(stateDir, 'connector.lock'), String(process.ppid));
  await assert.rejects(() => replaceAccessToken(stateDir), { code: 'INSTANCE_LOCKED' });
  assert.equal((await readFile(path.join(stateDir, ACCESS_TOKEN_FILE), 'utf8')).trim(), token);
});

test('network and 5xx failures retry in process with bounded safe diagnostics', async t => {
  const f = await fixture(t);
  const connector = fakeConnector();
  const hub = announceHub([
    new HubError(0, 'NETWORK', 'synthetic-secret', true),
    new HubError(0, 'NETWORK', 'synthetic-secret', true),
    new HubError(503, 'SYNTHETIC_SECRET', 'synthetic-secret', true),
    new HubError(429, 'RATE_LIMITED', 'synthetic-secret', true),
    accepted,
  ]);
  const receiver = f.receiver(hub, connector.create);
  const running = f.run(receiver);
  await until(() => connector.started.length === 1);
  assert.equal(f.lines.filter(line => line.event === 'discovery-retry').length, 3);
  assert.equal(JSON.stringify(f.lines).includes('synthetic-secret'), false);
  assert.equal(JSON.stringify(f.lines).includes('SYNTHETIC_SECRET'), false);
  await receiver.stop();
  await running;
});

for (const [status, code, expected] of [
  [401, 'UNAUTHENTICATED', 'AUTH_REQUIRED'],
  [409, 'DISCOVERY_CONFLICT', 'DISCOVERY_CONFLICT'],
  [404, 'NOT_FOUND', 'DISCOVERY_UNSUPPORTED'],
  [422, 'VALIDATION_ERROR', 'CONFIG_INVALID'],
]) {
  test(`announce ${status} ${code} stops with ${expected} and releases the lock`, async t => {
    const f = await fixture(t);
    const receiver = f.receiver(announceHub([new HubError(status, code, 'synthetic-secret', false)]), fakeConnector().create);
    await assert.rejects(() => receiver.run(), error => error.code === expected && !error.message.includes('synthetic-secret'));
    await assert.rejects(() => readFile(path.join(f.stateDir, 'connector.lock')), { code: 'ENOENT' });
  });
}

test('Hub without discovery is rejected before sending an announcement', async t => {
  const f = await fixture(t);
  const hub = announceHub([pending], { entries: {} });
  await assert.rejects(() => f.receiver(hub, fakeConnector().create).run(), { code: 'DISCOVERY_UNSUPPORTED' });
  assert.equal(hub.calls.length, 0);
});

test('unknown announcement status is a protocol failure', async t => {
  const f = await fixture(t);
  await assert.rejects(() => f.receiver(announceHub([{ status: 'synthetic-secret' }]), fakeConnector().create).run(), { code: 'PROTOCOL_MISMATCH' });
  assert.equal(JSON.stringify(f.lines).includes('synthetic-secret'), false);
});

test('second live process cannot reuse the state directory during discovery', async t => {
  const f = await fixture(t);
  await writeFile(path.join(f.stateDir, 'connector.lock'), String(process.ppid));
  await assert.rejects(() => f.receiver(announceHub([pending]), fakeConnector().create).run(), { code: 'INSTANCE_LOCKED' });
  assert.equal((await readFile(path.join(f.stateDir, 'connector.lock'), 'utf8')).trim(), String(process.ppid));
});

test('stop interrupts a pending discovery wait and releases its pid lock', async t => {
  const f = await fixture(t);
  const hub = announceHub([{ ...pending, poll_after_ms: 60000 }]);
  const receiver = f.receiver(hub, fakeConnector().create);
  const running = f.run(receiver);
  await until(() => hub.calls.length === 1);
  assert.equal(await receiver.stop(), 0);
  await running;
  await assert.rejects(() => readFile(path.join(f.stateDir, 'connector.pid')), { code: 'ENOENT' });
});

test('stop retains the discovery lock until pending state and token initialization finish', async t => {
  const f = await fixture(t);
  const entered = Promise.withResolvers();
  const finish = Promise.withResolvers();
  const ensureInstallationId = f.store.ensureInstallationId.bind(f.store);
  f.store.ensureInstallationId = async generate => {
    entered.resolve();
    await finish.promise;
    assert.equal((await readFile(path.join(f.stateDir, 'connector.lock'), 'utf8')).trim(), String(process.pid));
    return ensureInstallationId(generate);
  };
  const hub = announceHub([pending]);
  const receiver = f.receiver(hub, fakeConnector().create);
  const running = f.run(receiver);
  await entered.promise;
  let stopped = false;
  const stopping = receiver.stop().then(() => { stopped = true; });
  await new Promise(resolve => setTimeout(resolve, 5));
  assert.equal(stopped, false);
  assert.equal((await readFile(path.join(f.stateDir, 'connector.lock'), 'utf8')).trim(), String(process.pid));
  finish.resolve();
  await stopping;
  await running;
  assert.equal(hub.calls.length, 0);
  assert.match((await readFile(path.join(f.stateDir, ACCESS_TOKEN_FILE), 'utf8')).trim(), /^[A-Za-z0-9_-]{43}$/);
  await assert.rejects(() => readFile(path.join(f.stateDir, 'connector.lock')), { code: 'ENOENT' });
});

test('stop during connector startup waits for ownership transfer before cleanup', async t => {
  const f = await fixture(t);
  const connector = fakeConnector();
  let finish;
  const receiver = f.receiver(announceHub([accepted]), args => new Promise(resolve => {
    finish = async () => resolve(await connector.create(args));
  }));
  const running = f.run(receiver);
  await until(() => !!finish);
  let stopped = false;
  const stopping = receiver.stop().then(() => { stopped = true; });
  await new Promise(resolve => setTimeout(resolve, 5));
  assert.equal(stopped, false);
  await finish();
  await stopping;
  await running;
  assert.deepEqual(connector.stopped, connector.started);
  await assert.rejects(() => readFile(path.join(f.stateDir, 'connector.lock')), { code: 'ENOENT' });
});

test('failed executable version probe is unknown without returning raw diagnostics', async () => {
  assert.equal(await harnessVersion(path.join(tmpdir(), 'nonexistent-codex-binary-synthetic')), null);
});

test('only retryable failures remain transient', () => {
  assert.equal(announceFailure(new HubError(0, 'NETWORK', 'synthetic', true)), null);
  assert.equal(announceFailure(new HubError(503, 'HTTP_ERROR', 'synthetic', true)), null);
});
