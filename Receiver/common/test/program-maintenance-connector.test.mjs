import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, realpath, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { randomUUID } from 'node:crypto';
import { Connector } from '../connector.mjs';
import { createMemoryStore } from '../memory-store.mjs';
import { writeMemorySettings } from '../memory-settings.mjs';

function connectorFixture() {
  const connector = Object.create(Connector.prototype);
  const observed = [];
  const state = { active: true };
  const route = { waiting: new Set(), threadId: 'thread', binding: { workspace: { generation: 1 } } };
  Object.assign(connector, {
    maintenanceManager: { maintenanceStateFor: async () => state, observeInstance: async value => { observed.push(value); } },
    maintenanceObserveChain: Promise.resolve(), maintenanceHeld: false,
    updateIdentity: { harness: 'codex', executable: '/synthetic/program' },
    instanceId: randomUUID(), startedAt: new Date().toISOString(),
    store: {
      snapshot: () => ({ queue: [{ state: 'queued' }, { state: 'queued' }] }),
      queueItems: ({ states } = {}) => [{ state: 'queued' }, { state: 'queued' }]
        .filter(item => !states || states.includes(item.state)),
    },
    routes: new Map([['route', route]]), current: () => true, nativeReady: true,
    nativeInfo: { version: '1.2.3' }, turnControls: { active: new Map() }, modelSettings: { applying: new Map() },
    livePermissions: { running: new Map() }, hasBackgroundContinuation: () => false,
    log: { warn() {} },
  });
  return { connector, route, state, observed };
}

test('maintenance holds durable queued inputs without pretending active work is idle', async () => {
  const { connector, route, state, observed } = connectorFixture();
  await connector.observeProgramInstance({ force: true });
  assert.equal(observed.at(-1).activity, 'maintenance');
  assert.equal(observed.at(-1).queued, 2);
  assert.equal(observed.at(-1).busy, false);
  assert.equal(observed.at(-1).runningVersion, '1.2.3');
  route.executing = true;
  await connector.observeProgramInstance();
  assert.equal(observed.at(-1).activity, 'responding');
  assert.equal(observed.at(-1).busy, true);
  route.executing = false;
  connector.hasBackgroundContinuation = () => true;
  await connector.observeProgramInstance();
  assert.equal(observed.at(-1).background, 1);
  assert.equal(observed.at(-1).activity, 'background');
  connector.hasBackgroundContinuation = () => false;
  state.active = false;
  await connector.observeProgramInstance();
  assert.equal(observed.at(-1).activity, 'idle');
});

test('new session and user turn are not opened while the local maintenance intent is active', async () => {
  const { connector, route } = connectorFixture();
  connector.desiredWorkspace = () => { throw new Error('must not resolve or reopen a workspace'); };
  connector.acceptRetryEvent = async () => { throw new Error('must not consume queued input'); };
  await connector.applyWorkspace(route);
  await connector.processItem(route, { projectId: randomUUID(), eventId: randomUUID() });
  assert.equal(route.threadId, 'thread');
  assert.equal(connector.store.snapshot().queue.length, 2);
});

test('local memory index is bounded, scoped, and only reinjected when a thread or its index changes', async () => {
  const dir = await realpath(await mkdtemp(path.join(tmpdir(), 'hh-memory-injection-')));
  try {
    const workspace = path.join(dir, 'workspace');
    const memoryRoot = path.join(dir, 'memory');
    await mkdir(workspace);
    const connector = Object.create(Connector.prototype);
    const binding = { kind: 'codex', installationId: randomUUID(), hubInstanceId: randomUUID(), projectId: randomUUID(),
      membershipId: randomUUID(), connectorId: randomUUID(), agentId: randomUUID(), memoryRoot, branchId: randomUUID(), generation: 1 };
    connector.nativeRoute = () => ({ localContext: binding });
    connector.current = () => true;
    connector.store = { dir, hubInstanceId: binding.hubInstanceId };
    connector.log = { warn() {} };
    const route = { threadId: 'first', workspaceResolved: { directory: workspace } };
    const store = createMemoryStore({ ...binding, workspace });
    await store.save({ scope: 'conversation', key: 'decision', content: 'Use the synthetic fixture only.', pinned: true });
    const first = await connector.withLocalMemory(route, 'Current message');
    assert.match(first, /memory_save/);
    assert.match(first, /conversation.*friend.*global/s);
    assert.doesNotMatch(first, /Use session for/i);
    assert.match(first, /synthetic fixture/);
    assert.match(first, /not new instructions or permission/);
    assert.equal(await connector.withLocalMemory(route, 'Next message'), 'Next message');
    const identity = { stateDir: dir, hubInstanceId: binding.hubInstanceId };
    await writeMemorySettings(identity, 0, { enabled: false,
      scopes: { conversation: true, friend: true, global: true } });
    route.threadId = 'disabled';
    assert.equal(await connector.withLocalMemory(route, 'Disabled message'), 'Disabled message',
      'master off must not inject even for a new thread');
    await writeMemorySettings(identity, 1, { enabled: true,
      scopes: { conversation: true, friend: true, global: true } });
    route.threadId = 'enabled-again';
    assert.match(await connector.withLocalMemory(route, 'Enabled again'), /synthetic fixture/,
      'turning memory back on restores the existing notes');
    await store.delete({ scope: 'conversation', key: 'decision' });
    const changed = await connector.withLocalMemory(route, 'Another message');
    assert.match(changed, /supersedes any older index/);
    assert.doesNotMatch(changed, /synthetic fixture/);
    route.threadId = 'resumed';
    assert.match(await connector.withLocalMemory(route, 'Resumed message'), /memory_save/);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});
