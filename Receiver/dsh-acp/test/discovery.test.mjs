import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, stat, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createConnector } from '../src/connector.mjs';
import {
  ACCESS_TOKEN_FILE, DiscoveryReceiver, announceBody, announceFailure, loadAccessToken, replaceAccessToken,
} from '../src/discovery.mjs';
import { HubError } from '../src/hub/http.mjs';
import { Store } from '../src/store.mjs';

const CREDENTIAL = 'hhr_' + 'c'.repeat(43);
const SELF = {
  harness: { name: 'DeepSeek Harness', version: '0.2.1-rc.2' },
  receiver: { name: 'dsh-acp', version: '0.1.0' },
  host: 'WSL Synthetic @ HOST',
};

async function setup() {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-discovery-'));
  const stateDir = path.join(dir, 'state');
  const config = {
    hub: { baseUrl: 'http://synthetic.invalid', mode: 'discovery', token: null, credential: CREDENTIAL, suggestedName: 'Fish' },
    dsh: { executable: '/bin/true', profile: 'acp', home: path.join(dir, 'home'), workspace: path.join(dir, 'work'),
      apiKeyEnv: 'SYNTH_DSH_KEY', extraEnv: {}, guard: 'off', guardTags: [] },
    poll: { inboxMs: 50, discoveryMs: 10000, backoffMs: [1, 2], promptTimeoutMs: 500, permissionTimeoutMs: 500 },
    stateDir,
  };
  const lines = [];
  const log = Object.fromEntries(['info', 'warn', 'error', 'debug'].map(level => [level, (event, fields) => lines.push({ level, event, ...fields })]));
  return { dir, stateDir, config, log, lines, store: await Store.open(stateDir) };
}

/** An announce endpoint that answers from a script, one entry per call; the last entry repeats. */
function announceHub(script, { meta = { contract_version: '1.0', entries: { receiver_discovery: true } } } = {}) {
  const calls = [];
  return {
    calls,
    async meta() { return meta; },
    async post(route, body) {
      assert.equal(route, '/api/v1/receivers/announce');
      calls.push(structuredClone(body));
      const next = script[Math.min(calls.length - 1, script.length - 1)];
      if (next instanceof Error) throw next;
      return typeof next === 'function' ? next(body) : next;
    },
  };
}

const pending = { discovery_id: 'd1', status: 'pending', agent_id: null, connector_id: null, poll_after_ms: 1 };
const dismissed = { discovery_id: 'd1', status: 'dismissed', agent_id: null, connector_id: null, poll_after_ms: 1 };
const accepted = { discovery_id: 'd1', status: 'accepted', agent_id: 'a1', connector_id: 'c1', poll_after_ms: null };

function fakeConnector() {
  const started = [];
  let onAuthFailed = null;
  return {
    started,
    loseAuth: () => onAuthFailed(),
    create: async args => {
      started.push(args.config.hub.token);
      onAuthFailed = args.onAuthFailed;
      return { stopped: false, async stop() { this.stopped = true; return 0; } };
    },
  };
}

async function until(condition, ms = 3000) {
  const deadline = Date.now() + ms;
  while (!condition()) {
    if (Date.now() > deadline) throw new Error('timed out waiting');
    await new Promise(resolve => setTimeout(resolve, 5));
  }
}

test('the proposed token is 43 base64url characters in a 0600 file, stable, and never in state.json', async () => {
  const { stateDir, store } = await setup();
  await store.ensureInstallationId(() => '22222222-2222-4222-8222-222222222222');
  const token = await loadAccessToken(stateDir);
  assert.match(token, /^[A-Za-z0-9_-]{43}$/);
  // Windows stat exposes writable files as 0666; POSIX mode bits are not an ACL assertion.
  if (process.platform !== 'win32') assert.equal((await stat(path.join(stateDir, ACCESS_TOKEN_FILE))).mode & 0o777, 0o600);
  assert.equal(await loadAccessToken(stateDir), token);
  assert.equal((await readFile(path.join(stateDir, 'state.json'), 'utf8')).includes(token), false);
  const replaced = await replaceAccessToken(stateDir);
  assert.notEqual(replaced, token);
  assert.equal(await loadAccessToken(stateDir), replaced);
  // Windows stat exposes writable files as 0666; POSIX mode bits are not an ACL assertion.
  if (process.platform !== 'win32') assert.equal((await stat(path.join(stateDir, ACCESS_TOKEN_FILE))).mode & 0o777, 0o600);
});

test('a damaged token file is replaced rather than announced', async () => {
  const { stateDir } = await setup();
  await writeFile(path.join(stateDir, ACCESS_TOKEN_FILE), 'short\n', { mode: 0o600 });
  assert.match(await loadAccessToken(stateDir), /^[A-Za-z0-9_-]{43}$/);
});

test('the announce body follows contract §3 and leaves unknown values out', () => {
  const body = announceBody({ installationId: 'i1', token: 't'.repeat(43), self: SELF, suggestedName: 'Fish' });
  assert.deepEqual(body, {
    installation_id: 'i1',
    proposed_token: 't'.repeat(43),
    harness: { name: 'DeepSeek Harness', version: '0.2.1-rc.2' },
    receiver: { name: 'dsh-acp', version: '0.1.0' },
    entry_type: 'acp',
    host: 'WSL Synthetic @ HOST',
    suggested_name: 'Fish',
  });
  const bare = announceBody({ installationId: 'i1', token: 't'.repeat(43),
    self: { harness: { name: 'DeepSeek Harness', version: null }, receiver: { name: 'dsh-acp', version: null }, host: null }, suggestedName: null });
  assert.deepEqual(bare, { installation_id: 'i1', proposed_token: 't'.repeat(43), harness: { name: 'DeepSeek Harness' }, receiver: { name: 'dsh-acp' }, entry_type: 'acp' });
  assert.equal('capabilities' in body, false);
});

test('pending and dismissed keep announcing; accepted hands the proposed token to the connector', async () => {
  const { stateDir, config, log, lines, store } = await setup();
  const hub = announceHub([pending, pending, dismissed, accepted]);
  const connector = fakeConnector();
  const receiver = new DiscoveryReceiver({ config, log, hub, store, createConnector: connector.create, describe: async () => SELF });
  const running = receiver.run();
  await until(() => connector.started.length === 1);
  const token = (await readFile(path.join(stateDir, ACCESS_TOKEN_FILE), 'utf8')).trim();
  assert.equal(hub.calls.length, 4);
  assert.deepEqual(new Set(hub.calls.map(call => call.proposed_token)), new Set([token]));
  assert.deepEqual(new Set(hub.calls.map(call => call.installation_id)), new Set([store.installationId]));
  assert.equal(connector.started[0], token);
  // One line per status change, not per announce.
  assert.deepEqual(lines.filter(line => line.event.startsWith('discovery-')).map(line => line.event),
    ['discovery-pending', 'discovery-dismissed', 'discovery-accepted']);
  assert.equal(lines.find(line => line.event === 'discovery-accepted').discoveryId, 'd1');
  const logged = JSON.stringify(lines);
  assert.equal(logged.includes(token), false);
  assert.equal(logged.includes(CREDENTIAL), false);
  assert.equal(await receiver.stop(), 0);
  await running;
});

test('a rejected access token at runtime announces again with a new token', async () => {
  const { stateDir, config, log, lines, store } = await setup();
  const hub = announceHub([accepted, pending, accepted]);
  const connector = fakeConnector();
  const receiver = new DiscoveryReceiver({ config, log, hub, store, createConnector: connector.create, describe: async () => SELF });
  const running = receiver.run();
  await until(() => connector.started.length === 1);
  connector.loseAuth();
  await until(() => connector.started.length === 2);
  const [first, second] = connector.started;
  assert.notEqual(first, second);
  // The old token is offered once more; only "pending" (friend deleted) rotates it.
  assert.equal(hub.calls[1].proposed_token, first);
  assert.equal(hub.calls[2].proposed_token, second);
  assert.equal((await readFile(path.join(stateDir, ACCESS_TOKEN_FILE), 'utf8')).trim(), second);
  assert.ok(lines.some(line => line.event === 'discovery-restarted'));
  assert.ok(lines.some(line => line.event === 'discovery-token-replaced'));
  await receiver.stop();
  await running;
});

test('a 401 while the Hub still accepts the token keeps it (e.g. a Hub shutting down)', async () => {
  const { stateDir, config, log, lines, store } = await setup();
  const hub = announceHub([accepted, accepted]);
  const connector = fakeConnector();
  const receiver = new DiscoveryReceiver({ config, log, hub, store, createConnector: connector.create, describe: async () => SELF });
  const running = receiver.run();
  await until(() => connector.started.length === 1);
  connector.loseAuth();
  await until(() => connector.started.length === 2);
  assert.equal(connector.started[1], connector.started[0]);
  assert.equal(hub.calls[1].proposed_token, connector.started[0]);
  assert.equal((await readFile(path.join(stateDir, ACCESS_TOKEN_FILE), 'utf8')).trim(), connector.started[0]);
  assert.ok(lines.some(line => line.event === 'discovery-token-kept'));
  await receiver.stop();
  await running;
});

test('network errors and 5xx back off in process instead of exiting', async () => {
  const { config, log, lines, store } = await setup();
  const hub = announceHub([
    new HubError(0, 'NETWORK', 'connect ECONNREFUSED', true),
    new HubError(0, 'NETWORK', 'connect ECONNREFUSED', true),
    new HubError(503, 'UNAVAILABLE', 'starting', true),
    new HubError(429, 'RATE_LIMITED', 'too many', true),
    accepted,
  ]);
  const connector = fakeConnector();
  const receiver = new DiscoveryReceiver({ config, log, hub, store, createConnector: connector.create, describe: async () => SELF });
  const running = receiver.run();
  await until(() => connector.started.length === 1);
  // Repeated identical failures are logged once.
  assert.equal(lines.filter(line => line.event === 'discovery-retry').length, 3);
  await receiver.stop();
  await running;
});

for (const [name, error, code, pattern] of [
  ['an unknown credential', new HubError(401, 'UNAUTHENTICATED', 'no', false), 'AUTH_REQUIRED', /receiver credential/],
  ['a revoked credential', new HubError(401, 'TOKEN_REVOKED', 'no', false), 'AUTH_REQUIRED', /receiver credential/],
  ['a discovery conflict', new HubError(409, 'DISCOVERY_CONFLICT', 'no', false), 'AUTH_REQUIRED', /delete that friend or revoke its access/],
  ['a rejected field', new HubError(422, 'VALIDATION_ERROR', 'no', false), 'CONFIG_INVALID', /422/],
]) {
  test(`${name} stops discovery with ${code}`, async () => {
    const { stateDir, config, log, store } = await setup();
    const hub = announceHub([error]);
    const receiver = new DiscoveryReceiver({ config, log, hub, store, createConnector: fakeConnector().create, describe: async () => SELF });
    await assert.rejects(() => receiver.run(), caught => caught.code === code && pattern.test(caught.message));
    assert.equal(hub.calls.length, 1);
    // The lock is released so that a later start is not refused.
    await assert.rejects(() => readFile(path.join(stateDir, 'connector.lock'), 'utf8'), { code: 'ENOENT' });
  });
}

test('a Hub without receiver discovery is incompatible', async () => {
  const { config, log, store } = await setup();
  const hub = announceHub([pending], { meta: { contract_version: '1.0', entries: {} } });
  const receiver = new DiscoveryReceiver({ config, log, hub, store, createConnector: fakeConnector().create, describe: async () => SELF });
  await assert.rejects(() => receiver.run(), error => error.code === 'DISCOVERY_UNSUPPORTED');
  assert.equal(hub.calls.length, 0);
});

test('announce failures map to exit codes the service can act on', () => {
  assert.equal(announceFailure(new HubError(0, 'NETWORK', 'down', true)), null);
  assert.equal(announceFailure(new HubError(502, 'HTTP_ERROR', 'bad gateway', true)), null);
  assert.equal(announceFailure(new HubError(404, 'NOT_FOUND', 'missing', false)).code, 'DISCOVERY_UNSUPPORTED');
});

test('a second instance on the same state directory is refused while discovering', async () => {
  const { stateDir, config, log, store } = await setup();
  await writeFile(path.join(stateDir, 'connector.lock'), String(process.ppid), { mode: 0o600 });
  const receiver = new DiscoveryReceiver({ config, log, hub: announceHub([pending]), store, createConnector: fakeConnector().create, describe: async () => SELF });
  await assert.rejects(() => receiver.run(), error => error.code === 'INSTANCE_LOCKED');
});

// The real connector: an accepted token that the Hub later rejects sends it back to announcing.
test('the connector reports a rejected token to discovery mode instead of exiting', async () => {
  const { dir, config, log, lines, store } = await setup();
  const agent = path.join(dir, 'agent.mjs');
  await writeFile(agent, `#!${process.execPath}
import { createInterface } from 'node:readline';
const send = (id, result) => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\\n');
const lines = createInterface({ input: process.stdin });
lines.on('line', line => {
  const f = JSON.parse(line);
  if (f.method === 'initialize') send(f.id, { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true }, sessionCapabilities: {} }, agentInfo: { name: 'synthetic-agent', version: '1' } });
});
lines.on('close', () => process.exit(0));
`, { mode: 0o700 });
  config.dsh.executable = agent;
  config.poll.discoveryMs = 20;
  process.env.SYNTH_DSH_KEY = 'sk-synthetic';
  const revoked = new Set();
  const hubFor = token => ({
    async loadContractVersion() { return '1.0'; },
    async meta() { return { contract_version: '1.0', hub_instance_id: '44444444-4444-4444-8444-444444444444', entries: {} }; },
    async get(route) {
      assert.equal(route, '/api/v1/projects');
      if (revoked.has(token)) throw new HubError(401, 'TOKEN_REVOKED', 'revoked', false);
      return { projects: [] };
    },
    async command() { return { data: {} }; },
  });
  const tokens = [];
  // The synthetic agent is not an installable DSH. Keep the real connector but give it an inert
  // maintenance registry: a real HarnessUpdateManager would inspect the fixture executable (npm /
  // package probing) and delay connector-started past this test's 3s wait, without testing ACP.
  const maintenanceManager = {
    async maintenanceStateFor() { return { install_id: null, active: false, reason: null }; },
    async observeInstance() { return { ok: true }; },
    async releaseInstance() { return { ok: true, released: false }; },
  };
  const create = args => {
    tokens.push(args.config.hub.token);
    return createConnector({ ...args, hub: hubFor(args.config.hub.token), maintenanceManager });
  };
  const acceptRevoked = body => {
    revoked.add(body.proposed_token);
    return accepted;
  };
  const hub = announceHub([accepted, pending, accepted, acceptRevoked, pending]);
  const receiver = new DiscoveryReceiver({ config, log, hub, store, createConnector: create, describe: async () => SELF });
  const running = receiver.run();
  try {
    await until(() => lines.some(line => line.event === 'connector-started'));
    revoked.add(tokens[0]);
    await until(() => tokens.length === 2 && lines.filter(line => line.event === 'connector-started').length === 2);
    assert.notEqual(tokens[0], tokens[1]);
    assert.ok(lines.some(line => line.event === 'auth-required'));
    assert.equal(hub.calls[1].proposed_token, tokens[0], 'the refused token is offered once more first');
    assert.equal(hub.calls.at(-1).proposed_token, tokens[1]);
    // Starting with an already revoked token goes straight back to announcing as well: the same
    // token first (accepted again here), then, once the Hub answers pending, a new one.
    revoked.add(tokens[1]);
    await until(() => hub.calls.length >= 6);
    assert.equal(tokens.length, 3);
    assert.equal(tokens[2], tokens[1]);
    assert.equal(hub.calls[3].proposed_token, tokens[1]);
    assert.equal(hub.calls[4].proposed_token, tokens[1]);
    assert.notEqual(hub.calls[5].proposed_token, tokens[1]);
    assert.equal(lines.filter(line => line.event === 'connector-started').length, 2);
  } finally {
    await receiver.stop();
    await running;
    delete process.env.SYNTH_DSH_KEY;
  }
});
