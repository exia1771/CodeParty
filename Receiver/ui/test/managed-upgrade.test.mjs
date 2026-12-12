import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, writeFile, rm } from 'node:fs/promises';
import path from 'node:path';
import os from 'node:os';
import { agyBinary } from '../../antigravity/managed-install.mjs';
import { HarnessUpdateManager } from '../../common/harness-updates.mjs';
import { connectionSettings, validateConnectionUpdate } from '../../common/connection-settings.mjs';
import { programProviderForIntegration } from '../../common/program-providers.mjs';
import { programRows } from '../app/src/lib/program-list.ts';
import { createActions } from '../server.mjs';

async function fixture(t, integration = 'minimax-code', { installed = true, failRestart = false, reported = '1.1.0' } = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'receiver-switch-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const provider = programProviderForIntegration(integration);
  const { harness, settings_section: section = harness } = provider;
  const source = provider.downloads.find(source => source.id === (integration === 'antigravity' ? 'cli' : 'npm'));
  const manager = new HarnessUpdateManager({ stateDir: root, npmPrefix: path.join(root, 'global'),
    probeVersion: async entry => (await readFile(entry, 'utf8')).trim() });
  const install = async version => {
    const directory = path.join(root, 'programs', integration, version);
    const pkg = source.package_name && path.join(directory, 'node_modules', source.package_name);
    await mkdir(pkg || directory, { recursive: true });
    if (pkg) await writeFile(path.join(pkg, 'package.json'), JSON.stringify({
      name: source.package_name, version, bin: { [harness]: 'cli.js' },
    }));
    const entry = pkg ? path.join(pkg, 'cli.js') : path.join(directory, agyBinary);
    await writeFile(entry, version);
    return entry;
  };
  const from = await install('1.0.0');
  const to = installed ? await install('1.1.0') : null;
  const initial = await manager.inspect({ harness, executable: from });
  const trace = [];
  const describe = ['manager\tnode', 'integration\t' + integration + '\tTest\t\t\tTEST_BIN\t\t'];
  const settings = name => path.join(root, name, 'config.json');
  const read = async name => JSON.parse(await readFile(settings(name), 'utf8'));
  const set = async (name, executable) => {
    await writeFile(settings(name), JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617' }, [section]: { executable, model: 'kept' } }));
  };
  const targets = [];
  const names = [integration, integration + '@stopped', integration + '@custom'];
  const customPath = path.join(root, 'custom');
  for (const name of names) {
    const directory = path.dirname(settings(name));
    await mkdir(directory);
    describe.push(['target', name, 'service', directory, directory, ''].join('\t'));
    await set(name, name === names[2] ? customPath : from);
    const current = connectionSettings(await read(name), section);
    targets.push({ target: name, executable: current.executable, connectionVersion: current.version,
      updates: name === names[2] ? null : initial });
  }
  const observe = background => manager.observeInstance({ harness, executable: from, receiverInstanceId: 'active',
    pid: 200, activity: background ? 'background' : 'idle', background });
  await observe(0);
  let pid = 200;
  const run = async ([target, action, verb, version], input) => {
    if (target === 'describe') return { ok: true, output: describe.join('\n') };
    if (action === 'status') return { ok: true, output: JSON.stringify(target === integration
      ? { active: 'active', pid } : { active: 'inactive' }) };
    if (action === 'logs') return { ok: true, output: '' };
    if (action === 'connection') {
      assert.equal(verb, 'set');
      const config = await read(target);
      const update = validateConnectionUpdate(config, section, version, JSON.parse(input));
      assert.equal(update.changedHub, false);
      trace.push(['save', target, update.executable]);
      await set(target, update.executable);
      return { ok: true, output: '' };
    }
    assert.equal(action, 'restart');
    assert.equal(target, integration);
    const executable = (await read(target))[section].executable;
    trace.push(['restart', target, executable]);
    if (failRestart && executable !== from) return { ok: false, output: '' };
    pid++;
    await manager.observeInstance({ receiverInstanceId: 'active', pid, harness, executable,
      activity: 'idle', runningVersion: executable === from ? '1.0.0' : reported });
    return { ok: true, output: '' };
  };
  const actions = createActions({ run, updateManager: () => manager, programDownloader: async () => {
    trace.push(['download']);
    return { ok: true, kind: 'npm-package', version: '1.1.0', file_path: path.join(root, 'test.tgz') };
  } });
  manager.installProgram = async ({ version }) => {
    trace.push(['install', version]);
    await install(version);
    return version;
  };
  const managed = await manager.managedPrograms(integration);
  if (!installed) managed[0].candidate_version = '1.1.0';
  const [row] = programRows([{ ...provider, managed_installs: managed }], [{ name: integration, targets }]);
  assert.equal(row.action, 'update');
  assert.equal(row.upgrade.toVersion, '1.1.0');
  const request = { integration, sourceId: source.id, execute: true, autoInstall: true, requestId: 'upgrade', upgrade: row.upgrade };
  return { actions, request, trace, from, to, names, set, read, section, observe, manager, customPath, installId: initial.install_id };
}

for (const integration of ['codex-app-server', 'dsh-acp', 'claude-code', 'antigravity', 'minimax-code']) {
  test(integration + ' switches a shared console install, preserves custom paths and restarts only active instances',
    { skip: !programProviderForIntegration(integration) }, async t => {
      const f = await fixture(t, integration);
      const result = await f.actions.harnessProgramDownload(f.request);
      assert.equal(result.kind, 'switched');
      assert.deepEqual(await f.actions.harnessProgramDownload(f.request), result);
      assert.deepEqual(f.trace, [['save', integration, f.to], ['restart', integration, f.to], ['save', f.names[1], f.to]]);
      for (const name of f.names.slice(0, 2)) assert.deepEqual((await f.read(name))[f.section], { executable: f.to, model: 'kept' });
      assert.equal((await f.read(f.names[2]))[f.section].executable, f.customPath);
      assert.equal((await f.manager.maintenanceState(f.installId)).active, false);
      const replay = await f.actions.harnessProgramDownload({ ...f.request, upgrade: { ...f.request.upgrade, toVersion: '2.0.0' } });
      assert.equal(replay.code, 'REQUEST_ID_CONFLICT');
    });
}

test('fresh download installs then waits for background work before switching', async t => {
  const f = await fixture(t, 'minimax-code', { installed: false });
  await f.observe(1);
  const instances = f.manager.instances.bind(f.manager);
  let checked = false;
  f.manager.instances = async options => {
    const snapshot = await instances(options);
    if (options.installId === f.installId && (await f.manager.maintenanceState(f.installId)).active && !checked) {
      checked = true;
      assert.equal(snapshot.confirmed_idle, false);
      assert.deepEqual(f.trace, [['download'], ['install', '1.1.0']]);
      await f.observe(0);
    }
    return snapshot;
  };
  assert.equal((await f.actions.harnessProgramDownload(f.request)).kind, 'switched');
  assert.equal(checked, true);
  assert.deepEqual(f.trace.map(item => item[0]), ['download', 'install', 'save', 'restart', 'save']);
  assert.match((await f.read(f.names[0]))[f.section].executable, /1\.1\.0/);
});

test('a changed connection, a version mismatch or another maintenance owner prevents switching', async t => {
  const f = await fixture(t);
  await f.set(f.names[1], f.customPath);
  await assert.rejects(f.actions.harnessProgramDownload(f.request), { code: 'PROGRAM_SWITCH_FAILED' });
  assert.equal(f.actions.programDownloadProgress(f.request.requestId).download.state, 'failed');
  await f.set(f.names[1], f.from);
  await writeFile(f.to, '1.0.0');
  await assert.rejects(f.actions.harnessProgramDownload({ ...f.request, requestId: 'wrong-version' }), { code: 'PROGRAM_SWITCH_FAILED' });
  await writeFile(f.to, '1.1.0');
  await f.manager.maintenance({ installId: f.installId, active: true, reason: 'other' });
  await assert.rejects(f.actions.harnessProgramDownload({ ...f.request, requestId: 'busy' }), { code: 'INSTALL_BUSY' });
  assert.equal((await f.manager.maintenanceState(f.installId)).reason, 'other');
  assert.deepEqual(f.trace, []);
});

test('failed service restart restores the original path and reports failure', async t => {
  const f = await fixture(t, 'minimax-code', { failRestart: true });
  await assert.rejects(f.actions.harnessProgramDownload(f.request), { code: 'PROGRAM_SWITCH_FAILED' });
  assert.deepEqual(f.trace.map(([action, , entry]) => [action, entry]), [
    ['save', f.to], ['restart', f.to], ['save', f.from], ['restart', f.from],
  ]);
  assert.equal((await f.read(f.names[0]))[f.section].executable, f.from);
  assert.equal((await f.manager.maintenanceState(f.installId)).active, false);
});

test('a live worker reporting the wrong version cannot produce a switched receipt', async t => {
  const f = await fixture(t, 'minimax-code', { reported: '1.0.0' });
  await assert.rejects(f.actions.harnessProgramDownload(f.request), { code: 'PROGRAM_SWITCH_FAILED' });
  assert.equal(f.actions.programDownloadProgress(f.request.requestId).download.state, 'failed');
  assert.deepEqual(f.trace.map(([action]) => action), ['save', 'restart']);
  assert.equal((await f.manager.maintenanceState(f.installId)).active, false);
});

test('a switch requires explicit auto-install, a newer version and targets from the selected integration', async t => {
  const f = await fixture(t);
  const { upgrade } = f.request;
  await assert.rejects(f.actions.harnessProgramDownload({ ...f.request, autoInstall: false }), { status: 400 });
  await assert.rejects(f.actions.harnessProgramDownload({ ...f.request, requestId: 'downgrade',
    upgrade: { ...upgrade, fromVersion: '1.1.0', toVersion: '1.0.0' } }), { code: 'PROGRAM_SWITCH_FAILED' });
  await assert.rejects(f.actions.harnessProgramDownload({ ...f.request, requestId: 'foreign',
    upgrade: { ...upgrade, targets: [{ target: 'dsh-acp', connectionVersion: 'a'.repeat(64) }] } }), { code: 'PROGRAM_SWITCH_FAILED' });
  assert.deepEqual(f.trace, []);
});
