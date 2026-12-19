import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, rm, symlink, writeFile, stat } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';

import { HarnessUpdateManager } from '../harness-updates.mjs';

async function fixture(t, {
  version = '1.2.3', packageName = '@anthropic-ai/claude-code',
  layout = process.platform === 'win32' ? 'windows' : 'posix',
} = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'harness-updates-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const base = layout === 'windows' ? 'node_modules' : path.join('lib', 'node_modules');
  const packageRoot = path.join(root, base, ...packageName.split('/'));
  await mkdir(path.join(packageRoot, 'bin'), { recursive: true });
  await writeFile(path.join(packageRoot, 'package.json'), JSON.stringify({
    name: packageName, version, bin: { fake: 'bin/fake.js' },
  }));
  const executable = path.join(packageRoot, 'bin', 'fake.js');
  await writeFile(executable, '#!/usr/bin/env node\nconsole.log("' + version + '")\n', { mode: 0o755 });
  const npmBin = path.join(root, base, 'npm', 'bin');
  await mkdir(npmBin, { recursive: true });
  await writeFile(path.join(npmBin, 'npm-cli.js'), 'console.log("10.0.0")\n');
  return { root, base, layout, packageName, version, packageRoot, executable, stateDir: path.join(root, 'state') };
}

// Synthetic installer: only writes the isolated fixture prefix handed to the
// runner. No real npm, registry, service, or user's program is invoked.
async function writeFixtureInstall(f, info, { relativeEntry = 'bin/fake.js', cliVersion = info.version,
  manifestVersion = info.version, bindLauncher = true } = {}) {
  const root = path.join(info.npmPrefix, f.base, ...info.packageName.split('/'));
  const executable = path.join(root, relativeEntry);
  await mkdir(path.dirname(executable), { recursive: true });
  const source = cliVersion == null ? 'process.exit(1)' : 'console.log(' + JSON.stringify(cliVersion) + ')';
  await writeFile(executable, '#!/usr/bin/env node\n' + source + '\n', { mode: 0o755 });
  await writeFile(path.join(root, 'package.json'), JSON.stringify({
    name: info.packageName, version: manifestVersion, bin: { dsh: relativeEntry.replaceAll('\\', '/') },
  }));
  if (bindLauncher && info.launchEntry && path.resolve(info.launchEntry) !== path.resolve(executable)) {
    await mkdir(path.dirname(info.launchEntry), { recursive: true });
    await rm(info.launchEntry, { force: true }).catch(() => {});
    await symlink(executable, info.launchEntry, 'file');
  }
  return executable;
}

function manager(f, options = {}) {
  const { runner, probeVersion, ...rest } = options;
  return new HarnessUpdateManager({
    stateDir: f.stateDir,
    npmPrefix: f.root,
    idlePollMs: 5,
    ...rest,
    ...(probeVersion ? {
      probeVersion: async (entry, env) => {
        if (path.relative(f.stateDir, entry).startsWith('staging' + path.sep)) {
          const content = await readFile(entry, 'utf8').catch(() => '');
          return /console\.log\("([^"]+)"\)/.exec(content)?.[1] ?? null;
        }
        return probeVersion(entry, env);
      },
    } : {}),
    ...(runner ? {
      runner: async info => {
        if (info.operation === 'stage') {
          await writeFixtureInstall(f, info);
          return { ok: true };
        }
        const result = await runner(info);
        if (result?.ok !== false && info.operation === 'install') await writeFixtureInstall(f, info);
        return result;
      },
    } : {}),
  });
}

test('identifies a per-user npm global install and keeps the physical install id stable', async t => {
  const f = await fixture(t);
  const m = manager(f, { probeVersion: async () => '1.2.3' });
  const first = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root });
  const second = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root });
  assert.equal(first.source, 'npm-global');
  assert.equal(first.package_name, '@anthropic-ai/claude-code');
  assert.equal(first.installed_version, '1.2.3');
  assert.equal(first.update.supported, true);
  assert.equal(first.update.adapter, 'npm');
  assert.equal(first.install_id, second.install_id);
});

test('list deduplicates entries that resolve to the same physical install', async t => {
  const f = await fixture(t);
  const m = manager(f, { probeVersion: async () => '1.2.3' });
  const listed = await m.list({
    entries: [
      { harness: 'claude', executable: f.executable },
      { harness: 'claude', executable: f.executable },
    ],
  });
  assert.equal(listed.installs.length, 1);
});

test('check refreshes the candidate without creating a job; list wraps active and recent jobs', async t => {
  const f = await fixture(t);
  const m = manager(f, { probeVersion: async () => '1.2.3', npmView: async () => '1.4.0' });
  const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root });
  const checked = await m.check({ installId: install.install_id });
  assert.equal(checked.install.candidate_version, '1.4.0');
  assert.equal(checked.install.update.state, 'available');
  assert.ok(checked.install.candidate_checked_at);
  const listed = await m.list({ entries: [{ harness: 'claude', executable: f.executable }] });
  assert.equal(listed.installs[0].candidate_version, '1.4.0');
  assert.ok(Array.isArray(listed.jobs.active));
  assert.ok(Array.isArray(listed.jobs.recent));
  assert.equal(listed.jobs.active.length, 0);
  assert.equal(listed.installs[0].jobs.length, 0);
});

test('dry-run is blocked and never reported as a successful upgrade', async t => {
  const f = await fixture(t);
  const m = manager(f, { probeVersion: async () => '1.2.3' });
  const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root, candidateVersion: '1.3.0' });
  const result = await m.request({
    installId: install.install_id, toVersion: '1.3.0', requestId: 'dry-run',
    expectedInstalledVersion: '1.2.3', execute: false, wait: true,
  });
  assert.equal(result.job.state, 'blocked');
  assert.equal(result.job.error.code, 'EXECUTION_DISABLED');
  assert.equal(result.job.receipt, null);
  assert.equal((await m.maintenanceState(install.install_id)).active, false);
});

test('busy install is rejected unless waitForIdle is requested', async t => {
  const f = await fixture(t);
  let version = '1.2.3';
  let polls = 0;
  const m = manager(f, {
    probeVersion: async () => version,
    runner: async () => { version = '1.3.0'; return { ok: true }; },
  });
  const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root, candidateVersion: '1.3.0' });
  await assert.rejects(
    m.request({ installId: install.install_id, toVersion: '1.3.0', execute: true, running: { busy: true, instances: 1 } }),
    error => error.code === 'INSTALL_BUSY_RUNNING',
  );
  const result = await m.request({
    installId: install.install_id, toVersion: '1.3.0', requestId: 'wait-idle', execute: true,
    running: { busy: true, instances: 1 }, waitForIdle: true, wait: true,
    runningProvider: async () => {
      polls++;
      return polls < 3 ? { busy: true, instances: 1 } : { busy: false, instances: 0 };
    },
  });
  assert.equal(result.job.state, 'succeeded');
  assert.equal(result.job.receipt.installed_version, '1.3.0');
  assert.ok(polls >= 3, `expected at least 3 idle polls, got ${polls}`);
});

test('rejects a stale expected version and replays the same request id idempotently', async t => {
  const f = await fixture(t);
  let calls = 0;
  let version = '1.2.3';
  const m = manager(f, {
    probeVersion: async () => version,
    runner: async () => { calls++; version = '1.3.0'; return { ok: true }; },
  });
  const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root, candidateVersion: '1.3.0' });
  await assert.rejects(
    m.request({ installId: install.install_id, toVersion: '1.3.0', expectedInstalledVersion: '1.0.0', execute: true }),
    error => error.code === 'VERSION_CONFLICT',
  );
  const first = await m.request({
    installId: install.install_id, toVersion: '1.3.0', expectedInstalledVersion: '1.2.3',
    requestId: 'once', execute: true, wait: true,
  });
  const replay = await m.request({
    installId: install.install_id, toVersion: '1.3.0', requestId: 'once', execute: true, wait: true,
  });
  assert.equal(first.job.state, 'succeeded');
  assert.equal(replay.replay, true);
  assert.equal(replay.job.job_id, first.job.job_id);
  assert.equal(calls, 1);
});

test('desktop-app and SDK copies stay read-only', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'harness-updates-desktop-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const bin = path.join(root, 'OpenAI', 'Codex', 'bin', 'abc123');
  await mkdir(bin, { recursive: true });
  const desktop = path.join(bin, 'codex.exe');
  await writeFile(desktop, 'fake exe');
  const m = new HarnessUpdateManager({ stateDir: path.join(root, 'state'), probeVersion: async () => '1.0.0' });
  const app = await m.inspect({ harness: 'codex', executable: desktop });
  assert.equal(app.source, 'desktop-app');
  assert.equal(app.update.supported, false);
  assert.equal(app.update.reason, 'managed_by_desktop_app');

  const standalone = path.join(root, 'claude');
  await writeFile(standalone, 'fake binary');
  const cli = await m.inspect({ harness: 'claude', executable: standalone });
  assert.equal(cli.source, 'standalone');
  assert.equal(cli.update.supported, false);
  assert.equal(cli.update.reason, 'no_verified_updater');
});

test('first heartbeat registers one shared install without probing and keeps public inspection independent', async t => {
  const f = await fixture(t);
  let probes = 0;
  const options = { probeVersion: async () => { probes++; return '1.2.3'; } };
  const first = manager(f, options), second = manager(f, options);
  const target = { harness: 'claude', executable: f.executable };
  const a = await first.observeInstance({ ...target, receiverInstanceId: 'starting-0', activity: 'starting', busy: true });
  const b = await second.observeInstance({ ...target, receiverInstanceId: 'starting-1', activity: 'starting', busy: true });
  assert.ok(a.install_id);
  assert.equal(b.install_id, a.install_id);
  assert.equal(a.running_version, null);
  assert.equal((await first.instances({ installId: a.install_id })).alive, 2);
  await first.maintenance({ installId: a.install_id, active: true, reason: 'update:test' });
  assert.equal((await second.maintenanceStateFor(target)).active, true);
  await second.observeInstance({ ...target, receiverInstanceId: 'starting-1', activity: 'maintenance', runningVersion: '1.2.2' });
  assert.equal(probes, 0);

  const view = await first.inspect(target);
  assert.equal(probes, 1);
  assert.equal(view.install_id, a.install_id);
  assert.equal(view.probed_version, '1.2.3');
  assert.equal(view.running_version, '1.2.2');
});

test('instance heartbeats aggregate per physical install; stale is never confirmed idle', async t => {
  const f = await fixture(t);
  const m = manager(f, { probeVersion: async () => '1.2.3' });
  const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root });
  await m.observeInstance({
    harness: 'claude', executable: f.executable, receiverInstanceId: 'instance-1',
    pid: 123, startedAt: new Date().toISOString(), activity: 'idle', busy: false, queued: 0, background: 0, waiting: 0,
  });
  let aggregate = await m.instances({ installId: install.install_id });
  assert.equal(aggregate.alive, 1);
  assert.equal(aggregate.confirmed_idle, true);

  await m.observeInstance({
    harness: 'claude', executable: f.executable, receiverInstanceId: 'instance-1',
    pid: 123, startedAt: new Date().toISOString(), activity: 'responding', busy: true, queued: 2, background: 1, waiting: 0,
  });
  aggregate = await m.instances({ installId: install.install_id });
  assert.equal(aggregate.confirmed_idle, false);
  assert.equal(aggregate.queued, 2);

  await m.releaseInstance('instance-1');
  aggregate = await m.instances({ installId: install.install_id });
  assert.equal(aggregate.alive, 0);
  assert.equal(aggregate.confirmed_idle, false);
  aggregate = await m.instances({ installId: install.install_id, serviceStopped: true });
  assert.equal(aggregate.confirmed_idle, true);
});

test('maintenanceStateFor resolves a recorded executable without spawning a probe', async t => {
  const f = await fixture(t);
  const m = manager(f, { probeVersion: async () => '1.2.3' });
  const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root });
  await m.maintenance({ installId: install.install_id, active: true, reason: 'update:test' });
  const state = await m.maintenanceStateFor({ harness: 'claude', executable: f.executable });
  assert.equal(state.install_id, install.install_id);
  assert.equal(state.active, true);
  assert.match(state.reason, /update:test/);
});

test('a second manager cannot start a concurrent job for the same install', async t => {
  const f = await fixture(t);
  let version = '1.2.3';
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  const slow = manager(f, {
    probeVersion: async () => version,
    runner: async () => { await gate; version = '1.3.0'; return { ok: true }; },
  });
  const install = await slow.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root, candidateVersion: '1.3.0' });
  const first = await slow.request({
    installId: install.install_id, toVersion: '1.3.0', requestId: 'first', execute: true, wait: false,
  });
  const other = manager(f, { probeVersion: async () => '1.2.3' });
  // Give the first worker a moment to persist its active job (Windows fs visibility).
  await new Promise(resolve => setTimeout(resolve, 50));
  await assert.rejects(
    other.request({ installId: install.install_id, toVersion: '1.3.0', requestId: 'second', execute: true }),
    error => ['INSTALL_BUSY', 'INSTALL_BUSY_RUNNING'].includes(error.code),
  );
  release();
  assert.equal((await slow.waitFor(first.job.job_id)).state, 'succeeded');
});

test('a connector-confirmed maintenance pause may keep a durable queue', async t => {
  const f = await fixture(t);
  const m = manager(f, { probeVersion: async () => '1.2.3' });
  const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root });
  await m.observeInstance({
    harness: 'claude', executable: f.executable, receiverInstanceId: 'maintenance-1',
    pid: 321, startedAt: new Date().toISOString(), activity: 'maintenance',
    busy: false, queued: 3, background: 0, waiting: 0, runningVersion: '1.2.3',
  });
  const aggregate = await m.instances({ installId: install.install_id });
  assert.equal(aggregate.confirmed_idle, true);
  assert.equal(aggregate.queue_held, true);
  assert.equal(aggregate.running_version, '1.2.3');
  const inspected = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root });
  assert.equal(inspected.running_version, '1.2.3');

  await m.observeInstance({
    harness: 'claude', executable: f.executable, receiverInstanceId: 'maintenance-1',
    pid: 321, startedAt: new Date().toISOString(), activity: 'idle',
    busy: false, queued: 3, background: 0, waiting: 0,
  });
  assert.equal((await m.instances({ installId: install.install_id })).confirmed_idle, false);
});

test('waitForIdle accepts confirmed_idle even when the maintenance instance still exists', async t => {
  const f = await fixture(t);
  let version = '1.2.3';
  const m = manager(f, {
    probeVersion: async () => version,
    runner: async () => { version = '1.3.0'; return { ok: true }; },
  });
  const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root, candidateVersion: '1.3.0' });
  const result = await m.request({
    installId: install.install_id, toVersion: '1.3.0', requestId: 'maintenance-queue', execute: true,
    running: { busy: true, instances: 1 }, waitForIdle: true, wait: true,
    runningProvider: async () => ({
      busy: false, instances: 1, queued: 4, background: 0, waiting: 0, confirmed_idle: true,
    }),
  });
  assert.equal(result.job.state, 'succeeded');
  assert.equal(result.job.receipt.installed_version, '1.3.0');
});

test('uses the npm entry and --prefix of the selected physical install, not PATH', async t => {
  const one = await fixture(t);
  const two = await fixture(t);
  let oneVersion = '1.2.3';
  let twoVersion = '1.2.3';
  const calls = [];
  const first = manager(one, {
    probeVersion: async () => oneVersion,
    runner: async (info) => { calls.push(info); oneVersion = '1.3.0'; return { ok: true }; },
  });
  const second = manager(two, {
    probeVersion: async () => twoVersion,
    runner: async (info) => { calls.push(info); twoVersion = '1.3.0'; return { ok: true }; },
  });
  for (const [m, f, getVersion] of [[first, one, () => oneVersion], [second, two, () => twoVersion]]) {
    const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root, candidateVersion: '1.3.0' });
    const result = await m.request({ installId: install.install_id, toVersion: '1.3.0', requestId: `prefix-${f.root}`, execute: true, wait: true });
    assert.equal(result.job.state, 'succeeded');
    assert.equal(getVersion(), '1.3.0');
  }
  assert.equal(calls.length, 2);
  assert.equal(calls[0].file, process.execPath);
  assert.equal(calls[0].npmPrefix, one.root);
  assert.ok(calls[0].npmEntry.startsWith(one.root));
  assert.ok(calls[0].args.includes('--prefix'));
  assert.ok(calls[0].args.includes(one.root));
  assert.equal(calls[1].npmPrefix, two.root);
  assert.ok(calls[1].npmEntry.startsWith(two.root));
  assert.ok(calls[1].args.includes(two.root));
});

test('rejects a package root that does not belong to the selected npm prefix', async t => {
  const one = await fixture(t);
  const two = await fixture(t);
  const m = manager(one, { probeVersion: async () => '1.2.3' });
  const install = await m.inspect({ harness: 'claude', executable: one.executable, npmPrefix: two.root });
  assert.equal(install.source, 'npm-global');
  assert.equal(install.update.supported, false);
  assert.equal(install.update.reason, 'prefix_mismatch');
  await assert.rejects(
    m.request({ installId: install.install_id, toVersion: '1.3.0', execute: true }),
    error => error.code === 'UNSUPPORTED_SOURCE',
  );
});

test('an unofficial npm package name stays read-only', async t => {
  const f = await fixture(t, { packageName: '@scope/fake-cli' });
  const m = manager(f, { probeVersion: async () => '1.2.3' });
  const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root });
  assert.equal(install.update.supported, false);
  assert.equal(install.update.reason, 'package_not_official');
});

test('execution rechecks the installed version after waiting instead of trusting the old record', async t => {
  const f = await fixture(t);
  let version = '1.2.3';
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  const m = manager(f, {
    probeVersion: async () => version,
    runner: async () => ({ ok: true }),
  });
  const install = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root, candidateVersion: '1.3.0' });
  const result = await m.request({
    installId: install.install_id, toVersion: '1.3.0', requestId: 'manual-change', execute: true,
    running: { busy: true, instances: 1 }, waitForIdle: true, wait: false,
    runningProvider: async () => {
      await gate;
      return { busy: false, instances: 0, confirmed_idle: true };
    },
  });
  version = '1.2.4';
  release();
  const job = await m.waitFor(result.job.job_id);
  assert.equal(job.state, 'blocked');
  assert.equal(job.error.code, 'VERSION_CONFLICT');
  assert.equal(job.receipt, null);
});

test('available is strictly newer than installed and independent of running state', async t => {
  const f = await fixture(t);
  const m = manager(f, { probeVersion: async () => '1.2.3' });
  const newer = await m.inspect({
    harness: 'claude', executable: f.executable, npmPrefix: f.root,
    candidateVersion: '1.3.0', running: { busy: true, instances: 1 },
  });
  assert.equal(newer.update.available, true);
  assert.equal(newer.update.state, 'blocked');

  const same = await m.inspect({
    harness: 'claude', executable: f.executable, npmPrefix: f.root, candidateVersion: '1.2.3',
  });
  assert.equal(same.update.available, false);
  assert.equal(same.update.state, 'up_to_date');

  const older = await m.inspect({
    harness: 'claude', executable: f.executable, npmPrefix: f.root, candidateVersion: '1.2.0',
  });
  assert.equal(older.update.available, false);

  const unknown = await m.inspect({ harness: 'claude', executable: f.executable, npmPrefix: f.root });
  assert.equal(unknown.update.available, false);
});


test('win32 layout uses prefix/node_modules and the prefix npm-cli entry', {
  skip: process.platform !== 'win32',
}, async t => {
  const f = await fixture(t, { layout: 'windows', packageName: '@openai/codex' });
  assert.equal(f.base, 'node_modules');
  assert.ok(f.packageRoot.includes(`${path.sep}node_modules${path.sep}@openai${path.sep}codex`));
  const m = manager(f, { probeVersion: async () => '1.2.3' });
  const install = await m.inspect({ harness: 'codex', executable: f.executable, npmPrefix: f.root });
  assert.equal(install.source, 'npm-global');
  assert.equal(install.update.supported, true);
  assert.equal(install.npm_entry, path.join(f.root, 'node_modules', 'npm', 'bin', 'npm-cli.js'));
});

test('a bundled Claude Agent SDK binary is detected and stays read-only', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'harness-updates-sdk-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const sdk = path.join(root, 'node_modules', '@anthropic-ai', 'claude-agent-sdk-linux-x64');
  await mkdir(sdk, { recursive: true });
  const executable = path.join(sdk, 'claude');
  await writeFile(executable, 'fake sdk binary');
  const m = new HarnessUpdateManager({ stateDir: path.join(root, 'state'), probeVersion: async () => '2.0.0' });
  const install = await m.inspect({ harness: 'claude', executable });
  assert.equal(install.source, 'sdk');
  assert.equal(install.update.supported, false);
  assert.equal(install.update.reason, 'bundled_with_host');
  assert.equal(install.installed_version, '2.0.0');
});

test('staging with a mismatched CLI version leaves the live npm prefix untouched', async t => {
  const f = await fixture(t, { packageName: '@deepseek-ai/dsh', version: '0.2.2-rc.1' });
  const calls = [];
  const m = new HarnessUpdateManager({ stateDir: f.stateDir, runner: async info => {
    calls.push(info);
    assert.equal(info.operation, 'stage', 'the real prefix must never be touched');
    assert.notEqual(info.npmPrefix, f.root);
    assert.equal(info.liveNpmPrefix, f.root);
    await writeFixtureInstall(f, info, { cliVersion: '0.1.1-rc.2' });
    return { ok: true };
  } });
  const install = await m.inspect({ harness: 'dsh', executable: f.executable, npmPrefix: f.root });
  const result = await m.request({ installId: install.install_id, toVersion: '0.2.2-rc.5', execute: true, wait: true });
  assert.equal(result.job.state, 'failed');
  assert.equal(result.job.error.code, 'VERSION_MISMATCH');
  assert.equal(result.job.recovery.safe_to_restore, true);
  assert.equal(result.job.recovery.installed_version, f.version);
  assert.equal(result.job.live_mutation_started, undefined);
  assert.equal(result.job.receipt, null);
  assert.equal((await m.maintenanceState(install.install_id)).active, false);
  assert.equal(JSON.parse(await readFile(path.join(f.packageRoot, 'package.json'), 'utf8')).version, f.version);
  assert.match(await readFile(f.executable, 'utf8'), /0\.2\.2-rc\.1/);
  assert.equal(calls.length, 1);
  assert.equal(await stat(calls[0].npmPrefix).then(() => true, () => false), false);
});

test('an npm bin layout change revalidates the same configured launcher and uses the staged cache offline', {
  skip: process.platform === 'win32',
}, async t => {
  const f = await fixture(t, { packageName: '@deepseek-ai/dsh', version: '0.2.2-rc.1' });
  const launcher = path.join(f.root, 'bin', 'dsh');
  await mkdir(path.dirname(launcher));
  await symlink(f.executable, launcher);
  const calls = [];
  const m = new HarnessUpdateManager({ stateDir: f.stateDir, runner: async info => {
    calls.push(info);
    const actual = await writeFixtureInstall(f, info, { relativeEntry: 'dist/dsh.js' });
    if (info.operation === 'install') await rm(f.executable);
    return { ok: true };
  } });
  const original = await m.inspect({ harness: 'dsh', executable: launcher, npmPrefix: f.root, candidateVersion: '0.2.2-rc.5' });
  assert.equal(original.launch_entry, launcher);
  assert.equal(original.entry_point, f.executable);
  const result = await m.request({ installId: original.install_id, toVersion: '0.2.2-rc.5', execute: true, wait: true,
    restoreTargets: ['dsh-acp'] });
  const job = result.job;
  assert.equal(job.state, 'succeeded');
  assert.equal(job.launch_entry, launcher);
  assert.equal(job.staging_receipt.verified_version, '0.2.2-rc.5');
  assert.equal(job.recovery.safe_to_restore, true);
  assert.equal(job.recovery.probed_version, '0.2.2-rc.5');
  assert.equal(job.restore_managed, true);
  assert.deepEqual(job.restore_targets, ['dsh-acp']);
  assert.equal(job.restoration.state, 'pending');
  assert.deepEqual(calls.map(info => info.operation), ['stage', 'install']);
  assert.equal(calls[0].args.includes('--offline'), false);
  assert.equal(calls[1].args.includes('--offline'), true);
  assert.equal(calls[1].npmPrefix, f.root);
  assert.equal(calls[0].cacheDir, calls[1].cacheDir);
  assert.ok(calls.every(info => info.args.includes('@deepseek-ai/dsh@0.2.2-rc.5')));
  const refreshed = await m.inspect({ harness: 'dsh', executable: launcher, npmPrefix: f.root, freshProbe: true });
  assert.equal(refreshed.install_id, original.install_id);
  assert.equal(refreshed.launch_entry, launcher);
  assert.equal(refreshed.entry_point, path.join(f.packageRoot, 'dist', 'dsh.js'));
  assert.equal(refreshed.probed_version, '0.2.2-rc.5');
  assert.equal(refreshed.manifest_version, '0.2.2-rc.5');
  assert.equal(refreshed.update.state, 'restoring');
  assert.equal(refreshed.active_job.job_id, job.job_id);
  assert.equal((await m.list()).jobs.active[0].job_id, job.job_id);
  await assert.rejects(m.request({ installId: original.install_id, toVersion: '0.2.2-rc.6', execute: true }),
    error => error.code === 'INSTALL_BUSY');
  await m.setRestoration(job.job_id, { state: 'restoring' });
  const restored = await m.setRestoration(job.job_id, { state: 'succeeded', targets: [{ target: 'dsh-acp', state: 'started' }] });
  const same = await m.setRestoration(job.job_id, { state: 'succeeded' });
  assert.equal(restored.restoration.state, 'succeeded');
  assert.deepEqual(same.receipt, job.receipt);
  assert.deepEqual(same.recovery, job.recovery);
  assert.equal((await m.list()).jobs.active.length, 0);
});

test('while the real npm entry is missing mid-install inventory and check remain tied to the active job', async t => {
  const f = await fixture(t, { packageName: '@deepseek-ai/dsh', version: '0.2.2-rc.1' });
  let release, removed;
  const gate = new Promise(resolve => { release = resolve; });
  const missing = new Promise(resolve => { removed = resolve; });
  let probeCalls = 0;
  const m = new HarnessUpdateManager({ stateDir: f.stateDir, probeVersion: async entry => {
    probeCalls++;
    const contents = await readFile(entry, 'utf8').catch(() => '');
    return /console\.log\("([^"]+)"\)/.exec(contents)?.[1] ?? null;
  }, npmView: () => { throw Error('checking an active job must not consult npm'); },
  runner: async info => {
    if (info.operation === 'install') {
      await rm(f.executable);
      removed();
      await gate;
    }
    await writeFixtureInstall(f, info);
    return { ok: true };
  } });
  const install = await m.inspect({ harness: 'dsh', executable: f.executable, npmPrefix: f.root });
  const started = await m.request({ installId: install.install_id, toVersion: '0.2.2-rc.5', execute: true });
  try {
    await missing;
    const before = probeCalls;
    const active = await m.inspect({ harness: 'dsh', executable: f.executable, freshProbe: true });
    assert.equal(active.install_id, install.install_id);
    assert.equal(active.active_job.job_id, started.job.job_id);
    assert.equal(active.active_job.state, 'installing');
    assert.equal(active.update.state, 'updating');
    assert.equal(active.update.available, false);
    assert.equal(active.error_code, null);
    assert.equal(active.installed_version, null);
    const checks = await m.checkAll({ entries: [{ target: 'dsh-acp', harness: 'dsh', executable: f.executable }] });
    assert.equal(checks.ok, true);
    assert.equal(checks.results[0].target, 'dsh-acp');
    assert.equal(checks.results[0].harness, 'dsh');
    assert.equal(checks.results[0].skipped, true);
    assert.equal(checks.results[0].reason, 'update_in_progress');
    assert.equal(probeCalls, before);
    assert.equal((await m.maintenanceState(install.install_id)).active, true);
    const other = new HarnessUpdateManager({ stateDir: f.stateDir });
    assert.equal((await other.reconcile({ staleMs: -1 })).failed, 0);
  } finally {
    release();
  }
  const done = await m.waitFor(started.job.job_id);
  assert.equal(done.state, 'succeeded');
  assert.equal(done.recovery.safe_to_restore, true);
});

test('a matching npm manifest without a working CLI is not a successful installation or safe recovery', async t => {
  const f = await fixture(t, { packageName: '@deepseek-ai/dsh', version: '0.2.2-rc.1' });
  const m = new HarnessUpdateManager({ stateDir: f.stateDir, runner: async info => {
    await writeFixtureInstall(f, info, { cliVersion: info.operation === 'stage' ? info.version : null });
    return { ok: true };
  } });
  const install = await m.inspect({ harness: 'dsh', executable: f.executable, npmPrefix: f.root });
  const result = await m.request({ installId: install.install_id, toVersion: '0.2.2-rc.5', execute: true, wait: true });
  assert.equal(result.job.state, 'failed');
  assert.equal(result.job.error.code, 'VERSION_MISMATCH');
  assert.equal(result.job.receipt, null);
  assert.equal(result.job.recovery.safe_to_restore, false);
  assert.equal(result.job.recovery.installed_version, null);
  assert.equal(result.job.recovery.manifest_version, '0.2.2-rc.5');
  assert.equal((await m.maintenanceState(install.install_id)).active, true);
});

test('staging publishes observed private-cache progress and cancellation waits for isolated transfer completion', {
  timeout: 10000,
}, async t => {
  const f = await fixture(t, { packageName: '@deepseek-ai/dsh', version: '0.2.2-rc.1' });
  let release, stageReady;
  const gate = new Promise(resolve => { release = resolve; });
  const ready = new Promise(resolve => { stageReady = resolve; });
  const operations = [];
  const m = new HarnessUpdateManager({
    stateDir: f.stateDir, npmPrefix: f.root, transferProgressIntervalMs: 20,
    runner: async info => {
      operations.push(info.operation);
      assert.equal(info.operation, 'stage');
      const tmpCache = path.join(info.cacheDir, '_cacache', 'tmp');
      await mkdir(tmpCache, { recursive: true });
      await writeFile(path.join(tmpCache, 'synthetic-transfer'), Buffer.alloc(8192));
      stageReady();
      await gate;
      await writeFixtureInstall(f, info);
      return { ok: true };
    },
  });
  const install = await m.inspect({ harness: 'dsh', executable: f.executable, npmPrefix: f.root });
  const started = await m.request({ installId: install.install_id, toVersion: '0.2.2-rc.5', execute: true,
    restoreTargets: [] });
  try {
    await ready;
    let job;
    const deadline = Date.now() + 3000;
    while (Date.now() < deadline) {
      job = (await m.status({ jobId: started.job.job_id })).job;
      if (job.progress?.bytes_received >= 8192) break;
      await new Promise(resolve => setTimeout(resolve, 20));
    }
    assert.equal(job.state, 'staging');
    assert.equal(job.progress.phase, 'staging');
    assert.equal(job.progress.metric, 'npm_cache_bytes');
    assert.ok(job.progress.bytes_received >= 8192);
    assert.equal(job.progress.total_bytes, null);
    const cancelled = await m.cancel({ jobId: job.job_id });
    assert.equal(cancelled.job.cancel_requested, true);
    assert.equal((await m.status({ jobId: job.job_id })).job.state, 'staging');
    assert.equal((await m.maintenanceState(install.install_id)).active, true);
    const other = new HarnessUpdateManager({ stateDir: f.stateDir, npmPrefix: f.root });
    assert.equal((await other.reconcile({ staleMs: -1 })).failed, 0);
  } finally {
    release();
  }
  const finished = await m.waitFor(started.job.job_id);
  assert.equal(finished.state, 'cancelled');
  assert.equal(finished.recovery.safe_to_restore, true);
  assert.equal(finished.recovery.installed_version, f.version);
  assert.equal(finished.restore_managed, true);
  assert.deepEqual(finished.restore_targets, []);
  assert.equal(finished.restoration.state, 'skipped');
  assert.deepEqual(operations, ['stage']);
  assert.equal((await m.maintenanceState(install.install_id)).active, false);
  assert.equal((await m.list()).jobs.active.length, 0);
});

test('failed live update with missing CLI preserves the recorded identity and terminal failure for inventory', async t => {
  const f = await fixture(t, { packageName: '@deepseek-ai/dsh', version: '0.2.2-rc.1' });
  const m = new HarnessUpdateManager({ stateDir: f.stateDir, npmPrefix: f.root, runner: async info => {
    if (info.operation === 'stage') {
      await writeFixtureInstall(f, info);
      return { ok: true };
    }
    await rm(f.executable);
    return { ok: false };
  } });
  const original = await m.inspect({ harness: 'dsh', executable: f.executable, npmPrefix: f.root });
  const { job } = await m.request({ installId: original.install_id, toVersion: '0.2.2-rc.5', execute: true, wait: true });
  assert.equal(job.state, 'failed');
  assert.equal(job.recovery.safe_to_restore, false);
  const after = await m.inspect({ harness: 'dsh', executable: f.executable });
  assert.equal(after.install_id, original.install_id);
  assert.equal(after.launch_entry, f.executable);
  assert.equal(after.installed_version, null);
  assert.equal(after.error_code, 'ENTRY_MISSING');
  assert.equal(after.update.available, false);
  assert.equal((await m.jobsForInstall(original.install_id))[0].job_id, job.job_id);
  const checked = await m.checkAll({ entries: [{ target: 'dsh-acp', harness: 'dsh', executable: f.executable }] });
  assert.equal(checked.ok, false);
  assert.equal(checked.results[0].target, 'dsh-acp');
  assert.equal(checked.results[0].error.code, 'ENTRY_MISSING');
});

test('terminal managed restoration reconciles only its own abandoned maintenance after strictly reverifying the CLI', async t => {
  const f = await fixture(t, { packageName: '@deepseek-ai/dsh', version: '0.2.2-rc.1' });
  const m = new HarnessUpdateManager({ stateDir: f.stateDir, npmPrefix: f.root, runner: async info => {
    await writeFixtureInstall(f, info);
    return { ok: true };
  } });
  const install = await m.inspect({ harness: 'dsh', executable: f.executable, npmPrefix: f.root });
  const { job } = await m.request({ installId: install.install_id, toVersion: '0.2.2-rc.5', execute: true, wait: true,
    restoreTargets: ['dsh-acp'] });
  assert.equal(job.recovery.safe_to_restore, true);
  assert.equal(job.restoration.state, 'pending');
  const reason = `update:${job.job_id}`;
  await m.maintenance({ installId: install.install_id, active: true, reason });
  await m.maintenance({ installId: 'hi_other-fixture', active: true, reason: 'ui:other-fixture' });
  // The terminal file may be visible before the worker has left finally.
  const installLock = path.join(f.stateDir, 'locks', install.install_id + '.lock');
  await writeFile(installLock, JSON.stringify({ owner: process.pid, token: 'fixture-live-owner' }));
  const restarted = new HarnessUpdateManager({ stateDir: f.stateDir, npmPrefix: f.root });
  assert.equal((await restarted.reconcile({ staleMs: -1 })).maintenance_cleared, 0);
  assert.equal((await restarted.maintenanceState(install.install_id)).reason, reason);
  await rm(installLock);
  // Crash after a safe terminal receipt but before finally removed its flag.
  const recovered = await restarted.reconcile({ staleMs: -1 });
  assert.equal(recovered.recovery_reverified, 1);
  assert.equal(recovered.maintenance_cleared, 1);
  assert.equal((await restarted.maintenanceState(install.install_id)).active, false);
  assert.equal((await restarted.maintenanceState('hi_other-fixture')).reason, 'ui:other-fixture');
  assert.equal((await restarted.status({ jobId: job.job_id })).job.restoration.state, 'pending');
  // A same-install flag owned by somebody else is not ours to clear.
  await restarted.maintenance({ installId: install.install_id, active: true, reason: 'ui:another-request' });
  assert.equal((await restarted.reconcile({ staleMs: -1 })).recovery_reverified, 0);
  assert.equal((await restarted.maintenanceState(install.install_id)).reason, 'ui:another-request');
  // Never trust an old safe receipt after a crash if the actual CLI has since broken.
  await restarted.maintenance({ installId: install.install_id, active: true, reason });
  await writeFile(f.executable, 'process.exit(1)\n');
  const unsafe = await restarted.reconcile({ staleMs: -1 });
  assert.equal(unsafe.recovery_reverified, 1);
  assert.equal(unsafe.maintenance_cleared, 0);
  assert.equal((await restarted.maintenanceState(install.install_id)).reason, reason);
  const current = (await restarted.status({ jobId: job.job_id })).job;
  assert.equal(current.recovery.safe_to_restore, false);
  assert.equal(current.recovery.manifest_version, '0.2.2-rc.5');
  assert.equal(current.restoration.state, 'pending');
});

test('real child timeout waits for delayed rollback and close before terminal recovery or unlocking', {
  skip: process.platform === 'win32', timeout: 10000,
}, async t => {
  const f = await fixture(t, { packageName: '@deepseek-ai/dsh', version: '0.2.2-rc.1' });
  const signalFile = path.join(f.root, 'signal-observed');
  const npmEntry = path.join(f.root, f.base, 'npm', 'bin', 'npm-cli.js');
  // This is a local JavaScript fixture, not npm. Its offline phase holds the
  // original install missing for a period after SIGTERM, then rolls it back.
  const script = [
    "const fs = require('node:fs'), path = require('node:path');",
    "const args = process.argv.slice(2), prefix = args[args.indexOf('--prefix')+1];",
    "const root = path.join(prefix, 'lib', 'node_modules', '@deepseek-ai', 'dsh');",
    "const file = path.join(root, 'bin', 'fake.js');",
    "if (!args.includes('--offline')) {",
    "  fs.mkdirSync(path.dirname(file), {recursive:true});",
    "  fs.writeFileSync(path.join(root, 'package.json'), JSON.stringify({name:'@deepseek-ai/dsh',version:'0.2.2-rc.5',bin:{dsh:'bin/fake.js'}}));",
    "  fs.writeFileSync(file, 'console.log(\"0.2.2-rc.5\")\\n');",
    "} else {",
    `  process.on('SIGTERM', () => { fs.writeFileSync(${JSON.stringify(signalFile)}, 'received'); setTimeout(() => { fs.writeFileSync(file, 'console.log("0.2.2-rc.1")\\n'); process.exit(1); }, 900); });`,
    "  fs.unlinkSync(file);",
    "  setInterval(() => {}, 50);",
    "}",
  ].join('\n');
  await writeFile(npmEntry, script);
  const m = new HarnessUpdateManager({
    stateDir: f.stateDir, npmPrefix: f.root, stageTimeoutMs: 3000, installTimeoutMs: 650,
    transferProgressIntervalMs: 50,
  });
  const install = await m.inspect({ harness: 'dsh', executable: f.executable, npmPrefix: f.root });
  const started = await m.request({ installId: install.install_id, toVersion: '0.2.2-rc.5', execute: true });
  const deadline = Date.now() + 5000;
  while (!(await stat(signalFile).then(() => true, () => false)) && Date.now() < deadline)
    await new Promise(resolve => setTimeout(resolve, 25));
  assert.equal(await stat(signalFile).then(() => true, () => false), true);
  const duringRollback = (await m.status({ jobId: started.job.job_id })).job;
  assert.equal(duringRollback.state, 'installing');
  assert.ok(duringRollback.npm_process.pid > 0);
  assert.equal((await m.maintenanceState(install.install_id)).active, true);
  const another = new HarnessUpdateManager({ stateDir: f.stateDir, npmPrefix: f.root });
  assert.equal((await another.reconcile({ staleMs: -1 })).failed, 0);
  await assert.rejects(another.request({ installId: install.install_id, toVersion: '0.2.2-rc.6', execute: true }),
    error => error.code === 'INSTALL_BUSY');
  const after = await m.waitFor(started.job.job_id);
  assert.equal(after.state, 'failed');
  assert.equal(after.error.code, 'RUNNER_TIMEOUT');
  assert.equal(after.npm_process, null);
  assert.equal(after.recovery.safe_to_restore, true);
  assert.equal(after.recovery.installed_version, f.version);
  assert.equal((await m.maintenanceState(install.install_id)).active, false);
  assert.match(await readFile(f.executable, 'utf8'), /0\.2\.2-rc\.1/);
});
