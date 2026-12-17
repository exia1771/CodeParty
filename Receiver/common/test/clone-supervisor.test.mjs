import { test } from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { randomUUID } from 'node:crypto';
import { PassThrough } from 'node:stream';
import { access, chmod, mkdtemp, mkdir, readFile, rm, stat, symlink, writeFile } from 'node:fs/promises';
import { release, tmpdir } from 'node:os';
import path from 'node:path';
import { CloneSupervisor } from '../clone-supervisor.mjs';
import { windowsDrivePath } from '../workspace.mjs';

const agentId = '11111111-1111-4111-8111-111111111111';
const sourceInstance = '22222222-2222-4222-8222-222222222222';
const connectorId = '33333333-3333-4333-8333-333333333333';

function child() {
  const value = new EventEmitter();
  value.pid = 1234;
  value.stdout = new PassThrough();
  value.stderr = new PassThrough();
  value.killed = false;
  value.kill = signal => { value.killed = signal; value.emit('exit', 0, signal); };
  return value;
}

test('supervisor claims one pending clone, writes a 0600 clone config, and reports ready from the child', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const home = path.join(dir, 'source-home');
  await mkdir(home);
  await writeFile(path.join(home, 'auth.json'), '{"token":"local-only"}\n');
  await writeFile(path.join(home, 'session-history.json'), '{}\n');
  const template = path.join(dir, 'dsh.json');
  await writeFile(template, JSON.stringify({ hub: { base_url: 'http://old' }, dsh: { home: '/old/home', workspace: '/old/work' }, state_dir: '/old/state' }));
  const spawned = [];
  const reports = [];
  const calls = [];
  const fakeFetch = async (url, options = {}) => {
    calls.push({ url, options });
    if (url.endsWith('/receiver-launches/pending')) return { ok: true, json: async () => ({ data: [{ agent_id: agentId, project_id: '44444444-4444-4444-8444-444444444444', branch_id: '55555555-5555-4555-8555-555555555555', workspace: '/branch/work' }] }) };
    if (url.endsWith('/receiver-launches/claim')) return { ok: true, json: async () => ({ data: { connector_id: connectorId, access_token: 'clone-token' } }) };
    if (url.endsWith('/receiver-launches/state')) { reports.push(JSON.parse(options.body)); return { ok: true, json: async () => ({ data: { ok: true } }) }; }
    throw new Error(`unexpected ${url}`);
  };
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub', token_env: 'SUPERVISOR_TEST_TOKEN' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    host_key: 'host-a',
    launch: {
      command: 'node', args: ['connector.mjs', '--config', '{config}'], config_template: template,
      copy_home_from: home, copy_home_files: ['auth.json'], ready_timeout_ms: 5000,
      passthrough_env: ['SUPERVISOR_TEST_TOKEN'],
    },
  }, { fetchImpl: fakeFetch, spawnImpl: (command, args, options) => { const value = child(); spawned.push({ command, args, options, value }); return value; } });
  process.env.SUPERVISOR_TEST_TOKEN = 'source-token';
  t.after(() => { delete process.env.SUPERVISOR_TEST_TOKEN; });

  const [intent] = await supervisor.pending();
  await supervisor.launch(intent);
  assert.deepEqual(reports, []);
  assert.equal(spawned.length, 1);
  assert.equal(spawned[0].options.env.HARNESSHUB_TOKEN, 'clone-token');
  assert.equal(spawned[0].options.env.SUPERVISOR_TEST_TOKEN, undefined);
  const claim = calls.find(call => call.url.endsWith('/receiver-launches/claim'));
  const cloneInstance = JSON.parse(claim.options.body).clone_receiver_instance_id;
  assert.equal(spawned[0].options.env.HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID, cloneInstance);
  const configPath = spawned[0].args[2];
  if (process.platform !== 'win32') assert.equal((await stat(configPath)).mode & 0o777, 0o600);
  const config = JSON.parse(await readFile(configPath, 'utf8'));
  assert.equal(config.hub.base_url, 'http://hub');
  assert.equal(config.dsh.workspace, path.normalize('/branch/work'));
  assert.equal((await readFile(path.join(dir, 'state', 'clones', agentId, 'home', 'auth.json'), 'utf8')).includes('local-only'), true);
  await assert.rejects(access(path.join(dir, 'state', 'clones', agentId, 'home', 'session-history.json')), { code: 'ENOENT' });
  spawned[0].value.stdout.write('{"event":"connector-started"}\n');
  await new Promise(resolve => setTimeout(resolve, 20));
  assert.deepEqual(reports.map(item => item.state), ['ready']);
  assert.equal(reports[0].agent_id, agentId);
  assert.equal(reports[0].receiver_instance_id, cloneInstance);
  assert.notEqual(reports[0].receiver_instance_id, sourceInstance);
  await supervisor.stopChildren();
  assert.equal(reports.at(-1).detail, 'source_receiver_stopped');

  reports.length = 0;
  supervisor.config.launch.ready_timeout_ms = 20;
  await supervisor.launch(intent);
  await new Promise(resolve => setTimeout(resolve, 50));
  assert.deepEqual(reports.map(item => item.state), ['failed']);
  assert.equal(reports[0].detail, 'ready_timeout');
  assert.equal(spawned[1].value.killed, 'SIGTERM');
});

test('stopping the supervisor cancels an in-flight pending request', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-abort-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const pending = Promise.withResolvers();
  const supervisor = new CloneSupervisor({ hub: { base_url: 'http://hub' }, state_dir: path.join(dir, 'state') }, {
    sourceToken: 'synthetic-source', pollMs: 60_000,
    fetchImpl: async (_url, { signal }) => {
      pending.resolve();
      await new Promise((_, reject) => signal.addEventListener('abort', () => reject(signal.reason), { once: true }));
    },
  });
  const running = supervisor.start();
  await pending.promise;
  await supervisor.stop();
  await running;
});

test('a restarted source supervisor launches the same clone with its existing private state', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-restart-'));
  const template = await writeTemplate(dir);
  const membershipId = randomUUID();
  const intent = { agent_id: agentId, clone_membership_id: membershipId };
  const reports = [];
  const launches = [];
  const makeSupervisor = sourceId => new CloneSupervisor({
    hub: { base_url: 'http://hub' }, source_receiver_instance_id: sourceId,
    state_dir: path.join(dir, 'state'), launch: { command: 'node', args: ['{config}'], config_template: template },
  }, {
    sourceToken: 'synthetic', fetchImpl: fakeHub({ agents: [], reports, calls: [] }),
    spawnImpl: (_, [file], { env }) => {
      launches.push({ file, membershipId: env.HARNESSHUB_CLONE_MEMBERSHIP_ID, instanceId: env.HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID });
      return child();
    },
  });
  const before = makeSupervisor(sourceInstance);
  let after;
  t.after(async () => {
    await before.stopChildren();
    await after?.stopChildren();
    await rm(dir, { recursive: true, force: true });
  });
  await before.launch(intent);
  await before.markReady(before.children.get(agentId));
  const first = JSON.parse(await readFile(launches[0].file, 'utf8'));
  const stored = path.join(first.state_dir, 'synthetic-native-session');
  await writeFile(stored, 'clone-owned state');
  await before.stop();
  await before.stopChildren();

  after = makeSupervisor(randomUUID());
  await after.launch(intent);
  await after.markReady(after.children.get(agentId));
  const second = JSON.parse(await readFile(launches[1].file, 'utf8'));
  assert.deepEqual([second.state_dir, second.dsh.home, second.dsh.workspace], [first.state_dir, first.dsh.home, first.dsh.workspace]);
  assert.equal(await readFile(stored, 'utf8'), 'clone-owned state');
  assert.deepEqual(launches.map(launch => launch.membershipId), [membershipId, membershipId]);
  assert.notEqual(launches[0].instanceId, launches[1].instanceId);
  assert.deepEqual(reports.map(report => report.state), ['ready', 'failed', 'ready']);
});

const secondAgent = '77777777-7777-4777-8777-777777777777';

test('three live clones and a same-name replacement keep separate processes and identities', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-siblings-'));
  const template = await writeTemplate(dir);
  const reports = [];
  const spawned = [];
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub' }, source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    launch: { command: 'node', args: ['{config}'], config_template: template },
  }, {
    sourceToken: 'synthetic', fetchImpl: fakeHub({ agents: [], reports, calls: [] }),
    spawnImpl: (_, [file], { env }) => {
      const value = child();
      spawned.push({ file, value, membership: env.HARNESSHUB_CLONE_MEMBERSHIP_ID });
      return value;
    },
  });
  t.after(async () => { await supervisor.stopChildren(); await rm(dir, { recursive: true, force: true }); });
  const intents = [2, 3, 4, 3].map(number => ({
    agent_id: randomUUID(), clone_membership_id: randomUUID(), name: `Synthetic - ${number}`,
  }));
  for (const [index, intent] of intents.entries()) {
    if (index === 3) spawned[1].value.emit('exit', 3, null);
    await supervisor.launch(intent);
    await supervisor.markReady(supervisor.children.get(intent.agent_id));
  }
  assert.deepEqual(spawned.map(item => item.membership), intents.map(item => item.clone_membership_id));
  assert.equal(new Set(spawned.map(item => item.file)).size, 4);
  assert.equal(new Set(reports.filter(item => item.state === 'ready').map(item => item.receiver_instance_id)).size, 4);
  assert.deepEqual([...supervisor.children.keys()], [intents[0], intents[2], intents[3]].map(item => item.agent_id));
});

for (const kind of ['claude', 'minimax']) {
  test(`${kind} clone uses its own home and only the selected login files`, async t => {
    const { CLAUDE_HARNESS } = await import('../../claude-code/src/harness.mjs');
    const { MINIMAX_HARNESS } = await import('../../minimax-code/src/harness.mjs');
    const harness = kind === 'claude' ? CLAUDE_HARNESS : MINIMAX_HARNESS;
    const { loadConfig } = await import(`../../${kind}-code/src/config.mjs`);
    const dir = await mkdtemp(path.join(tmpdir(), 'clone-profile-'));
    t.after(() => rm(dir, { recursive: true, force: true }));
    const home = path.join(dir, 'home');
    const workspace = path.join(dir, 'work');
    const login = kind === 'claude' ? '.credentials.json' : 'auth/prod/cn/mcode-public/auth-state.json';
    await mkdir(path.dirname(path.join(home, login)), { recursive: true });
    await writeFile(path.join(home, login), '{"status":"authenticated"}');
    await writeFile(path.join(home, 'history.jsonl'), '');
    const template = cloneTemplate(dir);
    await writeFile(template, JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617' },
      [kind]: { home, workspace }, state_dir: path.join(dir, 'state') }));
    const config = await loadConfig(template, { HARNESSHUB_TOKEN: 'synthetic' });
    const supervisor = await harness.createCloneSupervisor({ config, instanceId: sourceInstance });
    supervisor.fetch = fakeHub({ agents: [], reports: [], calls: [] });
    let launch;
    supervisor.spawn = (_, args, options) => { launch = { args, options }; return child(); };
    try {
      await supervisor.launch({ agent_id: agentId, workspace });
      const file = launch.args[launch.args.indexOf('--config') + 1];
      const clone = await loadConfig(file, launch.options.env);
      assert.notEqual(clone[kind].home, home);
      assert.notEqual(clone.stateDir, config.stateDir);
      assert.equal(clone[kind].workspace, workspace);
      await access(path.join(clone[kind].home, login));
      await assert.rejects(access(path.join(clone[kind].home, 'history.jsonl')), { code: 'ENOENT' });
    } finally {
      await supervisor.stopChildren();
    }
  });
}

function cloneTemplate(dir) {
  return path.join(dir, 'clone-template.json');
}

async function writeTemplate(dir) {
  const template = cloneTemplate(dir);
  await writeFile(template, JSON.stringify({ hub: { base_url: 'http://old' }, dsh: { home: '/old/home', workspace: '/old/work' }, state_dir: '/old/state' }));
  return template;
}

function fakeHub({ agents, reports, calls }) {
  return async (url, options = {}) => {
    calls.push({ url, options, at: Date.now() });
    if (url.endsWith('/receiver-launches/pending')) {
      return { ok: true, json: async () => ({ data: agents.map(agent_id => ({ agent_id, project_id: '44444444-4444-4444-8444-444444444444', branch_id: '55555555-5555-4555-8555-555555555555', workspace: '/branch/work' })) }) };
    }
    if (url.endsWith('/receiver-launches/claim')) {
      const agentId = JSON.parse(options.body).agent_id;
      return { ok: true, json: async () => ({ data: { connector_id: connectorId, access_token: `clone-token-${agentId}` } }) };
    }
    if (url.endsWith('/receiver-launches/state')) {
      reports.push(JSON.parse(options.body));
      return { ok: true, json: async () => ({ data: { ok: true } }) };
    }
    throw new Error(`unexpected ${url}`);
  };
}

test('a reconnect can start while background clones restore one at a time', { timeout: 5000 }, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-priority-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const template = await writeTemplate(dir);
  const manual = randomUUID();
  const requestedAt = new Date(Date.now() + 60_000).toISOString();
  const agents = [agentId, secondAgent, manual];
  const queue = [Promise.withResolvers(), Promise.withResolvers(), Promise.withResolvers()];
  const spawned = [];
  const hub = fakeHub({ agents, reports: [], calls: [] });
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    launch: { command: 'node', args: ['{config}'], config_template: template },
  }, {
    sourceToken: 'synthetic-source', pollMs: 10,
    fetchImpl: async (url, options) => {
      const response = await hub(url, options);
      if (!url.endsWith('/pending')) return response;
      const { data } = await response.json();
      const requested = data.find(item => item.agent_id === manual);
      Object.assign(requested, { user_requested: true, expires_at: requestedAt });
      return { ok: true, json: async () => ({ data }) };
    },
    spawnImpl: (_, args) => {
      const value = child();
      spawned.push({ agent: path.basename(path.dirname(args[0])), value });
      queue[spawned.length - 1].resolve();
      return value;
    },
  });
  supervisor.retryAt.set(manual, Date.now() + 60_000);
  const running = supervisor.start();
  try {
    await queue[1].promise;
    assert.deepEqual(spawned.map(item => item.agent), [agentId, manual]);
    spawned[0].value.stdout.write('{"event":"clone-receiver-ready"}\n');
    spawned[1].value.stdout.write('{"event":"clone-receiver-ready"}\n');
    await queue[2].promise;
    assert.equal(spawned[2].agent, secondAgent);
  } finally {
    await supervisor.stop();
    await running;
  }
});

test('a started clone survives a failed Hub acknowledgement and retries the same report', { timeout: 5000 }, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-ready-retry-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const template = await writeTemplate(dir);
  const value = child();
  const reports = [];
  const recorded = Promise.withResolvers();
  const hub = fakeHub({ agents: [], reports, calls: [] });
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    launch: { command: 'node', args: ['{config}'], config_template: template, ready_timeout_ms: 30 },
  }, {
    sourceToken: 'synthetic-source', pollMs: 50, spawnImpl: () => value,
    fetchImpl: async (url, options) => {
      const response = await hub(url, options);
      if (!url.endsWith('/state')) return response;
      if (reports.length === 1) return { ok: false, status: 503, json: async () => ({}) };
      recorded.resolve();
      return response;
    },
  });
  try {
    await supervisor.launch({ agent_id: agentId });
    value.stdout.write('{"event":"clone-receiver-ready"}\n');
    // Keep the fixture alive until the supervisor's unref'd retry fires.
    await Promise.all([recorded.promise, new Promise(resolve => setTimeout(resolve, 90))]);
    assert.equal(value.killed, false);
    assert.deepEqual(reports.map(item => item.state), ['ready', 'ready']);
    assert.equal(reports[0].receiver_instance_id, reports[1].receiver_instance_id);
  } finally {
    await supervisor.stopChildren();
  }
});

test('a clone exit report retries transient network and 5xx failures and delivers the same failed state', { timeout: 5000 }, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-exit-retry-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const template = await writeTemplate(dir);
  const value = child();
  const reports = [];
  let failedAttempts = 0;
  const hub = fakeHub({ agents: [], reports, calls: [] });
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    launch: { command: 'node', args: ['{config}'], config_template: template, ready_timeout_ms: 5000 },
  }, {
    sourceToken: 'synthetic-source',
    failedReportRetryMs: [10, 20, 40],
    spawnImpl: () => value,
    fetchImpl: async (url, options) => {
      if (url.endsWith('/state')) {
        const body = JSON.parse(options.body);
        if (body.state === 'failed') {
          failedAttempts += 1;
          reports.push(body);
          if (failedAttempts === 1) throw Object.assign(new Error('socket reset'), { code: 'ECONNRESET' });
          if (failedAttempts === 2) return { ok: false, status: 503, json: async () => ({ error: { code: 'STORAGE_BUSY' } }) };
          return { ok: true, json: async () => ({ data: { ok: true } }) };
        }
      }
      return hub(url, options);
    },
  });
  await supervisor.launch({ agent_id: agentId });
  await supervisor.markReady(supervisor.children.get(agentId));
  value.emit('exit', 1, null);
  await supervisor.stopChildren();
  const failedReports = reports.filter(item => item.state === 'failed');
  assert.equal(failedReports.length, 3);
  assert.equal(new Set(failedReports.map(item => item.receiver_instance_id)).size, 1);
  assert.deepEqual(failedReports.map(item => item.detail), ['exit:1', 'exit:1', 'exit:1']);
  assert.equal(supervisor.pendingFailedReports.size, 0);
});

test('a clone exit report stops immediately on terminal 4xx responses and still retries prepare failures', { timeout: 5000 }, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-exit-terminal-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const template = await writeTemplate(dir);
  const value = child();
  const terminalReports = [];
  const hub = fakeHub({ agents: [], reports: [], calls: [] });
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    launch: { command: 'node', args: ['{config}'], config_template: template, ready_timeout_ms: 5000 },
  }, {
    sourceToken: 'synthetic-source',
    failedReportRetryMs: [10, 20, 40],
    spawnImpl: () => value,
    fetchImpl: async (url, options) => {
      if (url.endsWith('/state')) {
        const body = JSON.parse(options.body);
        if (body.state === 'failed') {
          terminalReports.push(body);
          return { ok: false, status: 401, json: async () => ({ error: { code: 'UNAUTHORIZED' } }) };
        }
      }
      return hub(url, options);
    },
  });
  await supervisor.launch({ agent_id: agentId });
  value.emit('exit', 1, null);
  await supervisor.stopChildren();
  assert.equal(terminalReports.length, 1);

  const prepareReports = [];
  const prepareSupervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state-prepare'),
    launch: { command: 'node', args: ['{config}'], config_template: template, ready_timeout_ms: 5000 },
  }, {
    sourceToken: 'synthetic-source',
    failedReportRetryMs: [10, 20],
    spawnImpl: () => { throw Object.assign(new Error('missing executable'), { code: 'ENOENT' }); },
    fetchImpl: async (url, options) => {
      if (url.endsWith('/state')) {
        const body = JSON.parse(options.body);
        prepareReports.push(body);
        if (prepareReports.length === 1) return { ok: false, status: 503, json: async () => ({}) };
        return { ok: true, json: async () => ({ data: { ok: true } }) };
      }
      return hub(url, options);
    },
  });
  await assert.rejects(prepareSupervisor.launch({ agent_id: agentId }), { code: 'ENOENT' });
  assert.equal(prepareReports.length, 2);
  assert.deepEqual(prepareReports.map(item => [item.state, item.detail]), [
    ['failed', 'prepare:ENOENT'],
    ['failed', 'prepare:ENOENT'],
  ]);
  assert.equal(prepareReports[0].receiver_instance_id, prepareReports[1].receiver_instance_id);
});

test('exhausted short retries on an exit report settle cleanly without blocking shutdown', { timeout: 5000 }, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-exit-exhausted-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const template = await writeTemplate(dir);
  const value = child();
  let attempts = 0;
  const hub = fakeHub({ agents: [], reports: [], calls: [] });
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    launch: { command: 'node', args: ['{config}'], config_template: template, ready_timeout_ms: 5000 },
  }, {
    sourceToken: 'synthetic-source',
    failedReportRetryMs: [5, 10],
    spawnImpl: () => value,
    fetchImpl: async (url, options) => {
      if (url.endsWith('/state')) {
        const body = JSON.parse(options.body);
        if (body.state === 'failed') {
          attempts += 1;
          return { ok: false, status: 503, json: async () => ({}) };
        }
      }
      return hub(url, options);
    },
  });
  await supervisor.launch({ agent_id: agentId });
  value.emit('exit', 2, null);
  await supervisor.stopChildren();
  assert.equal(attempts, 3);
  assert.equal(supervisor.pendingFailedReports.size, 0);
});

test('an unresponsive Hub on exit report settles stopChildren within the default 6s stop budget', { timeout: 8000 }, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-exit-hang-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const template = await writeTemplate(dir);
  const value = child();
  let attempts = 0;
  let aborted = 0;
  const hub = fakeHub({ agents: [], reports: [], calls: [] });
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    launch: { command: 'node', args: ['{config}'], config_template: template, ready_timeout_ms: 5000 },
  }, {
    sourceToken: 'synthetic-source',
    spawnImpl: () => value,
    fetchImpl: async (url, options) => {
      if (url.endsWith('/state')) {
        const body = JSON.parse(options.body);
        if (body.state === 'failed') {
          attempts += 1;
          await new Promise((_, reject) => {
            if (options.signal.aborted) {
              aborted += 1;
              reject(options.signal.reason);
              return;
            }
            options.signal.addEventListener('abort', () => {
              aborted += 1;
              reject(options.signal.reason);
            }, { once: true });
          });
        }
      }
      return hub(url, options);
    },
  });
  await supervisor.launch({ agent_id: agentId });
  await supervisor.markReady(supervisor.children.get(agentId));
  const started = Date.now();
  await supervisor.stopChildren();
  const elapsed = Date.now() - started;
  assert.ok(elapsed < 5500, `stopChildren took ${elapsed}ms, exceeding the 6s stop budget`);
  assert.ok(attempts >= 2 && attempts <= 4, `expected bounded retries, got ${attempts}`);
  assert.equal(aborted, attempts);
  assert.equal(supervisor.pendingFailedReports.size, 0);
});

test('normal Hub requests and ready reports keep their existing timeout separate from the short exit-report budget', { timeout: 5000 }, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-exit-budget-isolation-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const template = await writeTemplate(dir);
  const value = child();
  const hub = fakeHub({ agents: [agentId], reports: [], calls: [] });
  let failedAttempts = 0;
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    launch: { command: 'node', args: ['{config}'], config_template: template, ready_timeout_ms: 5000 },
  }, {
    sourceToken: 'synthetic-source',
    failedReportBudgetMs: 60,
    failedReportRetryMs: [10, 20],
    spawnImpl: () => value,
    fetchImpl: async (url, options) => {
      if (url.endsWith('/pending')) {
        await new Promise(resolve => setTimeout(resolve, 120));
        return hub(url, options);
      }
      if (url.endsWith('/state')) {
        const body = JSON.parse(options.body);
        if (body.state === 'ready') {
          await new Promise(resolve => setTimeout(resolve, 120));
          return hub(url, options);
        }
        if (body.state === 'failed') {
          failedAttempts += 1;
          await new Promise((_, reject) => options.signal.addEventListener('abort', () => reject(options.signal.reason), { once: true }));
        }
      }
      return hub(url, options);
    },
  });
  const pending = await supervisor.pending();
  assert.equal(pending.length, 1);
  await supervisor.launch(pending[0]);
  await supervisor.markReady(supervisor.children.get(agentId));
  assert.equal(supervisor.children.get(agentId).ready, true);

  const started = Date.now();
  value.emit('exit', 1, null);
  await supervisor.stopChildren();
  const elapsed = Date.now() - started;
  assert.ok(elapsed < 400, `exit report exceeded short budget: ${elapsed}ms`);
  assert.ok(failedAttempts >= 1 && failedAttempts <= 3, `unexpected failedAttempts: ${failedAttempts}`);
  assert.equal(supervisor.pendingFailedReports.size, 0);
});

test('a failing clone backs off independently and does not block a healthy clone', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-backoff-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const template = await writeTemplate(dir);
  const reports = [];
  const calls = [];
  const agents = [agentId, secondAgent];
  const spawned = [];
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub', token_env: 'SUPERVISOR_TEST_TOKEN_BACKOFF' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    poll_ms: 10,
    launch: {
      command: 'node', args: ['connector.mjs', '--config', '{config}'], config_template: template,
      copy_home_from: null, ready_timeout_ms: 5000,
    },
  }, {
    fetchImpl: fakeHub({ agents, reports, calls }),
    retryBaseMs: 20,
    retryMaxMs: 40,
    pollMs: 10,
    spawnImpl: (command, args, options) => {
      if (options.env.HARNESSHUB_TOKEN === `clone-token-${agentId}`) {
        throw Object.assign(new Error('missing executable'), { code: 'ENOENT' });
      }
      const value = child();
      spawned.push(value);
      setTimeout(() => { if (!value.killed) value.stdout.write('{"event":"connector-started"}\n'); }, 5);
      return value;
    },
  });
  process.env.SUPERVISOR_TEST_TOKEN_BACKOFF = 'source-token';
  t.after(() => { delete process.env.SUPERVISOR_TEST_TOKEN_BACKOFF; });

  const running = supervisor.start();
  try {
  await new Promise(resolve => setTimeout(resolve, 130));
  const claims = calls.filter(call => call.url.endsWith('/receiver-launches/claim'))
    .map(call => JSON.parse(call.options.body).agent_id);
  const badClaims = calls.filter(call => call.url.endsWith('/receiver-launches/claim')
    && JSON.parse(call.options.body).agent_id === agentId);
  assert.equal(claims.filter(id => id === secondAgent).length, 1);
  assert.ok(badClaims.length >= 2 && badClaims.length <= 5, `bad claims ${badClaims.length}`);
  assert.ok(badClaims[1].at - badClaims[0].at >= 15, 'first retry respects the backoff gate');
  assert.ok(reports.some(item => item.agent_id === secondAgent && item.state === 'ready'));
  assert.equal(spawned.length, 1);
  } finally {
    await supervisor.stop();
    await running;
  }
});

test('a clone that recovers after a failed launch clears its backoff', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-recover-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const template = await writeTemplate(dir);
  const reports = [];
  const calls = [];
  let attempts = 0;
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub', token_env: 'SUPERVISOR_TEST_TOKEN_RECOVER' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(dir, 'state'),
    poll_ms: 10,
    launch: {
      command: 'node', args: ['connector.mjs', '--config', '{config}'], config_template: template,
      copy_home_from: null, ready_timeout_ms: 5000,
    },
  }, {
    fetchImpl: fakeHub({ agents: [agentId], reports, calls }),
    retryBaseMs: 20,
    retryMaxMs: 40,
    pollMs: 10,
    spawnImpl: () => {
      attempts += 1;
      if (attempts === 1) throw Object.assign(new Error('missing executable'), { code: 'ENOENT' });
      const value = child();
      setTimeout(() => { if (!value.killed) value.stdout.write('{"event":"connector-started"}\n'); }, 5);
      return value;
    },
  });
  process.env.SUPERVISOR_TEST_TOKEN_RECOVER = 'source-token';
  t.after(() => { delete process.env.SUPERVISOR_TEST_TOKEN_RECOVER; });

  const running = supervisor.start();
  try {
    await new Promise(resolve => setTimeout(resolve, 90));
    assert.ok(reports.some(item => item.state === 'failed'));
    assert.ok(reports.some(item => item.state === 'ready'));
    assert.equal(attempts, 2);
    assert.equal(supervisor.failures.get(agentId), undefined);
    assert.equal(supervisor.retryAt.get(agentId), undefined);
  } finally {
    await supervisor.stop();
    await running;
  }
});

test('unsafe existing state directories are rejected without changing their permissions', async t => {
  if (process.platform === 'win32') return t.skip('POSIX mode and directory symlinks');
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-existing-state-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const shared = path.join(dir, 'existing');
  const privateDir = path.join(dir, 'private');
  const link = path.join(dir, 'linked');
  await mkdir(shared);
  await chmod(shared, 0o755);
  await mkdir(privateDir, { mode: 0o700 });
  await symlink(privateDir, link, 'dir');
  process.env.SUPERVISOR_TEST_TOKEN_EXISTING_STATE = 'source-token';
  t.after(() => { delete process.env.SUPERVISOR_TEST_TOKEN_EXISTING_STATE; });

  for (const stateDir of [shared, link]) {
    const supervisor = new CloneSupervisor({
      state_dir: stateDir,
      hub: { base_url: 'http://hub', token_env: 'SUPERVISOR_TEST_TOKEN_EXISTING_STATE' },
    }, {
      pollMs: 1,
      fetchImpl: async () => {
        await supervisor.stop();
        return { ok: true, json: async () => ({ data: [] }) };
      },
    });
    await assert.rejects(supervisor.start(), { code: 'STATE_DIR_PERMISSIONS' });
    assert.equal((await stat(shared)).mode & 0o777, 0o755);
    assert.equal((await stat(privateDir)).mode & 0o777, 0o700);
  }
});

test('a WSL /mnt state_dir is rejected before the child starts', async t => {
  if (process.platform !== 'linux' || !/microsoft/i.test(release())) return t.skip('WSL-only permission check');
  const dir = await mkdtemp(path.join(tmpdir(), 'clone-supervisor-mnt-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const template = await writeTemplate(dir);
  let spawned = false;
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub', token_env: 'SUPERVISOR_TEST_TOKEN_MNT' },
    source_receiver_instance_id: sourceInstance,
    state_dir: '/mnt/d/should-not-be-used',
    launch: {
      command: 'node', args: ['connector.mjs', '--config', '{config}'], config_template: template,
      copy_home_from: null, ready_timeout_ms: 5000,
    },
  }, {
    fetchImpl: fakeHub({ agents: [agentId], reports: [], calls: [] }),
    spawnImpl: () => { spawned = true; return child(); },
  });
  process.env.SUPERVISOR_TEST_TOKEN_MNT = 'source-token';
  t.after(() => { delete process.env.SUPERVISOR_TEST_TOKEN_MNT; });

  await assert.rejects(supervisor.launch({ agent_id: agentId, project_id: '44444444-4444-4444-8444-444444444444', branch_id: '55555555-5555-4555-8555-555555555555' }), error => {
    assert.equal(error.code, 'STATE_DIR_PERMISSIONS');
    assert.match(error.message, /Linux filesystem/);
    assert.match(error.message, /\/tmp/);
    return true;
  });
  assert.equal(spawned, false);
});

test('WSL Windows Codex gets a distinct Windows home and mapped branch directory while state stays private on Linux', async t => {
  const mountRoot = process.env.HARNESSHUB_TEST_WINDOWS_CLONE_DIR;
  if (process.platform !== 'linux' || !/microsoft/i.test(release()) || !mountRoot || !windowsDrivePath(mountRoot))
    return t.skip('requires a dedicated temporary Windows mount directory under WSL');
  const windowsRoot = await mkdtemp(path.join(mountRoot, 'codex-clone-'));
  const linuxRoot = await mkdtemp(path.join(tmpdir(), 'codex-clone-'));
  t.after(async () => {
    await rm(windowsRoot, { recursive: true, force: true });
    await rm(linuxRoot, { recursive: true, force: true });
  });
  const sourceHome = path.join(windowsRoot, 'source-home');
  const branchWorkspace = path.join(windowsRoot, 'branch-workspace');
  const template = path.join(linuxRoot, 'config.json');
  await mkdir(sourceHome);
  await mkdir(branchWorkspace);
  await writeFile(path.join(sourceHome, 'auth.json'), '{}');
  await writeFile(path.join(sourceHome, 'history.jsonl'), 'synthetic history');
  await writeFile(template, JSON.stringify({
    hub: { base_url: 'http://hub' },
    codex: { executable: path.join(windowsRoot, 'codex.exe'), home: sourceHome, workspace: branchWorkspace },
    native_follow: { home: sourceHome },
  }));
  let spawnedConfig;
  const reports = [];
  const fetchImpl = fakeHub({ agents: [agentId], reports, calls: [] });
  const supervisor = new CloneSupervisor({
    hub: { base_url: 'http://hub' },
    source_receiver_instance_id: sourceInstance,
    state_dir: path.join(linuxRoot, 'state'),
    launch: { command: 'node', args: ['{config}'], config_template: template, copy_home_from: sourceHome, copy_home_files: ['auth.json'] },
  }, { sourceToken: 'synthetic-source', fetchImpl, spawnImpl: (_command, [file]) => { spawnedConfig = file; return child(); } });
  try {
    await supervisor.launch({ agent_id: agentId, workspace: windowsDrivePath(branchWorkspace) });
    assert.ok(spawnedConfig);
    const config = JSON.parse(await readFile(spawnedConfig, 'utf8'));
    assert.equal(config.native_follow, undefined);
    assert.equal(config.codex.home, path.join(sourceHome, 'harnesshub-clones', agentId));
    assert.equal(config.codex.workspace, branchWorkspace);
    assert.equal(config.state_dir, path.join(linuxRoot, 'state', 'clones', agentId, 'state'));
    assert.equal((await stat(config.state_dir)).mode & 0o777, 0o700);
    assert.equal(await readFile(path.join(config.codex.home, 'auth.json'), 'utf8'), '{}');
    await assert.rejects(access(path.join(config.codex.home, 'history.jsonl')), { code: 'ENOENT' });
  } finally {
    await supervisor.stopChildren();
  }
});
