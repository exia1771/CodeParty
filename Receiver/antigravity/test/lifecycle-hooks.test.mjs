import assert from 'node:assert/strict';
import { exec } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { startLifecycleHooks } from '../src/native/lifecycle-hooks.mjs';

const GROUP = 'harnesshub-receiver-lifecycle';
const data = { conversationId: randomUUID(), invocationNum: 0, initialNumSteps: 12 };
const idle = { executionNum: 0, fullyIdle: true, terminationReason: 'NO_TOOL_CALL' };
const anotherStop = { Stop: [{ command: 'test-command' }] };

async function fixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'agy-hook-test-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const configDir = path.join(root, 'config');
  await mkdir(configDir);
  const file = path.join(configDir, 'hooks.json');
  const events = [];
  return { root, file, configDir, events,
    read: async () => JSON.parse(await readFile(file, 'utf8')),
    async start() {
      const bridge = await startLifecycleHooks({ configDir, onEvent: event => events.push(event) });
      t.after(() => bridge.close());
      return bridge;
    },
  };
}

function invoke(command, env, data) {
  return new Promise((resolve, reject) => {
    const child = exec(command, { env: { ...process.env, ...env }, timeout: 4000 }, (error, stdout, stderr) => {
      if (error) reject(error);
      else resolve({ stdout, stderr });
    });
    child.stdin.end(JSON.stringify(data));
  });
}

test('installed hook commands send ordered and minimal lifecycle events, then remove only their group', async t => {
  const f = await fixture(t);
  await writeFile(f.file, JSON.stringify({ inactive: { enabled: false, ...anotherStop } }));
  const bridge = await f.start();
  const config = await f.read();
  const workspacePaths = [f.root];
  const payload = { ...data, workspacePaths, lastUserInput: 'synthetic sensitive input' };
  assert.deepEqual(await invoke(config[GROUP].PreInvocation[0].command, bridge.env, payload), { stdout: '{}\n', stderr: '' });
  await invoke(config[GROUP].PreInvocation[0].command, bridge.env, { ...payload, invocationNum: 2, initialNumSteps: 17 });
  await invoke(config[GROUP].Stop[0].command, bridge.env, { ...payload, ...idle, continuation_active: false });
  await invoke(config[GROUP].Stop[0].command, { ...bridge.env, HARNESSHUB_AGY_LIFECYCLE_TOKEN: 'wrong' }, { ...payload, ...idle });

  assert.deepEqual(f.events.map(({ at, ...event }) => {
    assert.ok(Number.isSafeInteger(at));
    return event;
  }), [
    { type: 'start', conversationId: data.conversationId, invocationNum: 0, initialNumSteps: 12, competingStop: false, sequence: 1 },
    { type: 'start', conversationId: data.conversationId, invocationNum: 2, initialNumSteps: 17, sequence: 2 },
    { type: 'stop', conversationId: data.conversationId, ...idle, competingStop: false, continuationActive: false, sequence: 3 },
  ]);

  config.editedDuringRun = { SessionStart: [] };
  await writeFile(f.file, JSON.stringify(config));
  await bridge.close();
  assert.deepEqual(await f.read(), { inactive: { enabled: false, ...anotherStop }, editedDuringRun: { SessionStart: [] } });
  assert.deepEqual(await invoke(config[GROUP].Stop[0].command, bridge.env, { ...payload, ...idle }), { stdout: '{}\n', stderr: '' });
});

test('competing global, workspace, and plugin Stop hooks are reported conservatively', async t => {
  const f = await fixture(t);
  const bridge = await f.start();
  const config = await f.read();
  const command = config[GROUP].Stop[0].command;
  const payload = { ...data, ...idle, workspacePaths: [f.root] };
  const customizations = path.join(f.root, '.agents');
  await mkdir(customizations);
  const workspaceConfig = path.join(customizations, 'hooks.json');
  const plugin = path.join(f.configDir, 'plugins', 'example');
  await mkdir(plugin, { recursive: true });

  await writeFile(f.file, JSON.stringify({ ...config, user: anotherStop }));
  await invoke(command, bridge.env, payload);
  await writeFile(f.file, JSON.stringify(config));
  await writeFile(workspaceConfig, JSON.stringify({ user: anotherStop }));
  await invoke(command, bridge.env, payload);
  await writeFile(workspaceConfig, 'broken config');
  await invoke(command, bridge.env, payload);
  await writeFile(workspaceConfig, '{}');
  await writeFile(path.join(plugin, 'hooks.json'), JSON.stringify({ plugin: anotherStop }));
  await invoke(command, bridge.env, payload);
  assert.deepEqual(f.events.map(event => event.competingStop), [true, true, true, true]);
});

test('invalid config and user-owned groups are left intact', async t => {
  const f = await fixture(t);
  for (const source of ['not json', JSON.stringify({ [GROUP]: anotherStop })]) {
    await writeFile(f.file, source);
    await assert.rejects(startLifecycleHooks({ configDir: f.configDir, onEvent() {} }));
    assert.equal(await readFile(f.file, 'utf8'), source);
  }
});

test('closing an older bridge leaves the newer hook registration in place', async t => {
  const f = await fixture(t);
  const first = await f.start();
  const second = await f.start();
  const config = await f.read();
  await first.close();
  assert.deepEqual(await f.read(), config);
  await invoke(config[GROUP].PreInvocation[0].command, second.env, { ...data, workspacePaths: [f.root] });
  assert.equal(f.events.length, 1);
  await second.close();
  assert.deepEqual(await f.read(), {});
});
