import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createRuntimeController } from '../runtime-control.mjs';
import { createActions } from '../../ui/server.mjs';
import { resolveSharedPaths, targetInstance } from '../runtime-config.mjs';

const FAKE_DSH = `#!/usr/bin/env node
import { createInterface } from 'node:readline';
import { appendFileSync } from 'node:fs';
const send = (id, result) => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\\n');
if (process.env.DSH_TRACE && process.env.DEEPSEEK_API_KEY) {
  appendFileSync(process.env.DSH_TRACE, process.env.DEEPSEEK_API_KEY + '\\n');
}
const model = { id: 'model', currentValue: '["synthetic","m1"]', options: [
  { value: '["synthetic","m1"]', name: 'M1' },
  { value: '["synthetic","m2"]', name: 'M2' },
] };
const effort = { id: 'reasoning_effort', currentValue: 'medium', options: [
  { value: 'low', name: 'Low' }, { value: 'high', name: 'High' },
] };
for await (const line of createInterface({ input: process.stdin })) {
  const { id, method } = JSON.parse(line);
  if (id === undefined) continue;
  if (method === 'initialize') send(id, { protocolVersion: 1, agentCapabilities: {}, agentInfo: { name: 'fake-dsh', version: '0.0.0' } });
  else if (method === 'session/new') send(id, { sessionId: 's1', configOptions: [model, effort] });
  else if (method === 'session/set_config_option') send(id, { configOptions: [model, effort] });
  else if (method === 'session/close') send(id, {});
  else send(id, {});
}
`;

async function instance(shared, target, executable, trace, key) {
  const item = targetInstance(shared, target);
  await mkdir(item.configDir, { recursive: true });
  await writeFile(item.configFile, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:5617' },
    dsh: { executable, home: path.join(item.dataDir, 'dsh-home'), workspace: path.join(item.dataDir, 'workspace'),
      api_key_env: 'DEEPSEEK_API_KEY', stdout_guard: 'off', extra_env: { DSH_TRACE: trace } },
    state_dir: path.join(item.dataDir, 'connector-state'),
  }));
  await writeFile(item.secretsFile, `DEEPSEEK_API_KEY=${key}\n`, { mode: 0o600 });
  await writeFile(trace, '');
  return item;
}

test('model import reaches a synthetic DSH with per-instance keys and updates after a key change', async t => {
  const root = await mkdtemp(path.join(tmpdir(), 'hh-dsh-models-ok-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const shared = resolveSharedPaths(process.env, { root });
  const executable = path.join(root, 'fake-dsh.mjs');
  await writeFile(executable, FAKE_DSH, { mode: 0o700 });
  const traceA = path.join(root, 'trace-a.txt');
  const traceB = path.join(root, 'trace-b.txt');
  await instance(shared, 'dsh-acp@a', executable, traceA, 'synthetic-key-a');
  await instance(shared, 'dsh-acp@b', executable, traceB, 'synthetic-key-b');

  const ctrl = createRuntimeController({ shared, env: { PATH: process.env.PATH } });
  const a = await ctrl.nativeModels('dsh-acp@a', { lang: 'en' });
  assert.deepEqual(a.models.map(item => item.model_id), ['["synthetic","m1"]', '["synthetic","m2"]']);
  assert.equal((await readFile(traceA, 'utf8')).trim(), 'synthetic-key-a');
  assert.equal((await readFile(traceB, 'utf8')).trim(), '', 'the second instance was not started');

  const b = await ctrl.nativeModels('dsh-acp@b', { lang: 'en' });
  assert.equal(b.models[0].model_id, '["synthetic","m1"]');
  assert.equal((await readFile(traceB, 'utf8')).trim(), 'synthetic-key-b');

  const itemA = targetInstance(shared, 'dsh-acp@a');
  await writeFile(itemA.secretsFile, 'DEEPSEEK_API_KEY=synthetic-key-a2\n', { mode: 0o600 });
  await ctrl.nativeModels('dsh-acp@a', { lang: 'en' });
  assert.equal((await readFile(traceA, 'utf8')).trim().split('\n').at(-1), 'synthetic-key-a2');

  // The management API uses the same controller. A storage-root layout is the Windows layout, so
  // this exercises the API -> controller -> native CLI path without a real SCM.
  const actions = createActions({ env: { ...process.env, HARNESSHUB_RECEIVER_HOME: root }, platform: 'win32' });
  const viaApi = await actions.nativeModels('dsh-acp@a');
  assert.equal(viaApi.ok, true, viaApi.output);
  assert.deepEqual(viaApi.models.map(item => item.model_id), ['["synthetic","m1"]', '["synthetic","m2"]']);
});
