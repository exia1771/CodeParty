import { test } from 'node:test';
import assert from 'node:assert/strict';
import { once } from 'node:events';
import { request as httpRequest } from 'node:http';
import { setTimeout as delay } from 'node:timers/promises';
import { mkdtemp, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';

import { collectState, createActions, createServer, forgetUpdateInspect } from '../server.mjs';
import { installStatus, installWriteBlocked } from '../app/src/lib/maintenance.ts';

async function fixture(t, { harness = 'codex' } = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'harness-updates-api-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const layout = process.platform === 'win32' ? 'windows' : 'posix';
  const base = layout === 'windows' ? 'node_modules' : path.join('lib', 'node_modules');
  const target = harness === 'dsh' ? 'dsh-acp' : 'codex-app-server';
  const packageName = harness === 'dsh' ? '@deepseek-ai/dsh' : '@openai/codex';
  const version = harness === 'dsh' ? '0.2.2-rc.1' : '1.2.3';
  const packageRoot = path.join(root, base, ...packageName.split('/'));
  await mkdir(path.join(packageRoot, 'bin'), { recursive: true });
  await writeFile(path.join(packageRoot, 'package.json'), JSON.stringify({
    name: packageName, version, bin: { [harness]: 'bin/fake.js' },
  }));
  const executable = path.join(packageRoot, 'bin', 'fake.js');
  await writeFile(executable, '#!/usr/bin/env node\nconsole.log(' + JSON.stringify(version) + ')\n');
  const npmBin = path.join(root, base, 'npm', 'bin');
  await mkdir(npmBin, { recursive: true });
  await writeFile(path.join(npmBin, 'npm-cli.js'), 'console.log("10.0.0")\n');
  const configDir = path.join(root, 'config');
  await mkdir(configDir, { recursive: true });
  await writeFile(path.join(configDir, 'config.json'), JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:5617/' },
    [harness]: { executable, home: path.join(root, 'home'), workspace: path.join(root, 'workspace') },
  }));
  const describe = [
    'hub\thttp://127.0.0.1:5617',
    `credential\t${path.join(root, 'credential.env')}`,
    'systemd\tno',
    `manager\twindows`,
    `integration\t${target}\tSynthetic Harness receiver\t\t\tHARNESS_BIN\t\tfollow models`,
    `target\t${target}\tsvc\t${configDir}\t${path.join(root, 'data')}\t${path.join(root, 'svc.service')}`,
    '',
  ].join('\n');
  const calls = [];
  const run = async (args, input, options) => {
    calls.push([...args]);
    if (args[0] === 'describe') return { ok: true, code: 0, output: describe };
    if (args[0] === target && args[1] === 'status') {
      return { ok: true, code: 0, output: JSON.stringify({ active: 'inactive', sub: 'dead', exitStatus: 0, pid: null }) };
    }
    return { ok: true, code: 0, output: '' };
  };
  return { root, executable, target, stateDir: path.join(root, 'state'), run, calls };
}

test('local maintenance action resolves the recorded install and writes the flag', async t => {
  const f = await fixture(t);
  const previous = process.env.HARNESSHUB_UPDATE_STATE_DIR;
  const previousPrefix = process.env.HARNESSHUB_NPM_PREFIX;
  process.env.HARNESSHUB_UPDATE_STATE_DIR = f.stateDir;
  process.env.HARNESSHUB_NPM_PREFIX = f.root;
  t.after(() => {
    if (previous === undefined) delete process.env.HARNESSHUB_UPDATE_STATE_DIR;
    else process.env.HARNESSHUB_UPDATE_STATE_DIR = previous;
    if (previousPrefix === undefined) delete process.env.HARNESSHUB_NPM_PREFIX;
    else process.env.HARNESSHUB_NPM_PREFIX = previousPrefix;
  });
  const actions = createActions({ env: process.env, run: f.run });
  const marked = await actions.harnessUpdateMaintenance({ target: 'codex-app-server', active: true, reason: 'ui:test' });
  assert.equal(marked.ok, true);
  assert.equal(marked.active, true);
  assert.equal(marked.reason, 'ui:test');
  const cleared = await actions.harnessUpdateMaintenance({ target: 'codex-app-server', active: false });
  assert.equal(cleared.ok, true);
  assert.equal(cleared.active, false);
});

test('DSH maintenance POST explicitly acknowledges success after persisting the mark and clear', async t => {
  const f = await fixture(t, { harness: 'dsh' });
  const env = { ...process.env, HARNESSHUB_UPDATE_STATE_DIR: f.stateDir, HARNESSHUB_NPM_PREFIX: f.root };
  const actions = createActions({ env, run: f.run });
  const { server, token } = createServer({ port: 0, env, actions, state: async () => ({}) });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => new Promise(resolve => server.close(resolve)));
  const post = value => new Promise((resolve, reject) => {
    const body = JSON.stringify({ target: f.target, ...value });
    const req = httpRequest({
      host: '127.0.0.1', port: server.address().port, path: '/api/harness-update-maintenance', method: 'POST',
      headers: { Host: '127.0.0.1:0', 'X-UI-Token': token, 'Content-Type': 'application/json',
        'Content-Length': Buffer.byteLength(body) },
    }, res => {
      let data = '';
      res.on('data', chunk => { data += chunk; });
      res.on('end', () => resolve({ status: res.statusCode, result: JSON.parse(data) }));
    });
    req.on('error', reject);
    req.end(body);
  });
  const maintenance = async () => JSON.parse(await readFile(path.join(f.stateDir, 'maintenance.json'), 'utf8')).installs;
  const marked = await post({ active: true, reason: 'ui:fixture-update' });
  assert.equal(marked.status, 200);
  assert.equal(marked.result.active, true);
  assert.equal(marked.result.reason, 'ui:fixture-update');
  const entries = Object.values(await maintenance());
  assert.equal(entries.length, 1);
  assert.equal(entries[0].active, true);
  assert.equal(marked.result.ok, true, 'the UI requires an affirmative success receipt');
  // A malformed request must not implicitly clear an existing maintenance mark.
  const invalid = await post({ active: 'false' });
  assert.equal(invalid.status, 400);
  assert.equal(invalid.result.ok, false);
  assert.deepEqual(Object.values(await maintenance()), entries);
  const otherOwner = await post({ active: false, reason: 'ui:other-update' });
  assert.equal(otherOwner.result.code, 'INSTALL_BUSY');
  assert.deepEqual(Object.values(await maintenance()), entries);
  const cleared = await post({ active: false });
  assert.equal(cleared.status, 200);
  assert.equal(cleared.result.ok, true);
  assert.equal(cleared.result.active, false);
  assert.deepEqual(await maintenance(), {});
  assert.ok(f.calls.every(args => args[0] === 'describe' || ['status', 'logs'].includes(args[1])),
    'marking maintenance must not stop or update the native program');
});

test('a request without explicit confirmation is rejected before any job', async t => {
  const f = await fixture(t);
  const previous = process.env.HARNESSHUB_UPDATE_STATE_DIR;
  const previousPrefix = process.env.HARNESSHUB_NPM_PREFIX;
  process.env.HARNESSHUB_UPDATE_STATE_DIR = f.stateDir;
  process.env.HARNESSHUB_NPM_PREFIX = f.root;
  t.after(() => {
    if (previous === undefined) delete process.env.HARNESSHUB_UPDATE_STATE_DIR;
    else process.env.HARNESSHUB_UPDATE_STATE_DIR = previous;
    if (previousPrefix === undefined) delete process.env.HARNESSHUB_NPM_PREFIX;
    else process.env.HARNESSHUB_NPM_PREFIX = previousPrefix;
  });
  const actions = createActions({ env: process.env, run: f.run });
  const result = await actions.harnessUpdateRequest({
    target: 'codex-app-server', toVersion: '1.3.0', expectedInstalledVersion: '1.2.3', requestId: 'ui-no-confirm',
  });
  assert.equal(result.ok, false);
  assert.equal(result.code, 'EXPLICIT_AUTHORIZATION_REQUIRED');
  assert.equal(result.job_submitted, false);
  assert.equal(result.job, undefined);
});


test('the actual-maintenance switch is explicit and persisted', async t => {
  const f = await fixture(t);
  const previous = process.env.HARNESSHUB_UPDATE_STATE_DIR;
  const previousPrefix = process.env.HARNESSHUB_NPM_PREFIX;
  process.env.HARNESSHUB_UPDATE_STATE_DIR = f.stateDir;
  process.env.HARNESSHUB_NPM_PREFIX = f.root;
  t.after(() => {
    if (previous === undefined) delete process.env.HARNESSHUB_UPDATE_STATE_DIR;
    else process.env.HARNESSHUB_UPDATE_STATE_DIR = previous;
    if (previousPrefix === undefined) delete process.env.HARNESSHUB_NPM_PREFIX;
    else process.env.HARNESSHUB_NPM_PREFIX = previousPrefix;
  });
  const actions = createActions({ env: process.env, run: f.run });
  assert.equal((await actions.harnessUpdateAllow({ allow: true })).allow_execute, true);
  assert.equal((await actions.harnessUpdateAllow({ allow: false })).allow_execute, false);
});

test('server refuses to submit while a stopped service still reports a PID', async t => {
  const f = await fixture(t);
  const previous = process.env.HARNESSHUB_UPDATE_STATE_DIR;
  const previousPrefix = process.env.HARNESSHUB_NPM_PREFIX;
  process.env.HARNESSHUB_UPDATE_STATE_DIR = f.stateDir;
  process.env.HARNESSHUB_NPM_PREFIX = f.root;
  t.after(() => {
    if (previous === undefined) delete process.env.HARNESSHUB_UPDATE_STATE_DIR;
    else process.env.HARNESSHUB_UPDATE_STATE_DIR = previous;
    if (previousPrefix === undefined) delete process.env.HARNESSHUB_NPM_PREFIX;
    else process.env.HARNESSHUB_NPM_PREFIX = previousPrefix;
  });
  const run = async (args, input, options) => {
    if (args[0] === 'codex-app-server' && args[1] === 'status') {
      return { ok: true, code: 0, output: JSON.stringify({ active: 'inactive', sub: 'dead', exitStatus: 0, pid: 123 }) };
    }
    return f.run(args, input, options);
  };
  const actions = createActions({ env: process.env, run });
  await actions.harnessUpdateAllow({ allow: true });
  const result = await actions.harnessUpdateRequest({
    target: 'codex-app-server', toVersion: '1.3.0', expectedInstalledVersion: '1.2.3', requestId: 'pid-guard', execute: true,
  });
  assert.equal(result.ok, false);
  assert.equal(result.code, 'SERVICE_STOP_REQUIRED');
  assert.equal(result.job_submitted, false);
  assert.equal(result.job, undefined);
});

test('server refuses a candidate that is not newer than the installed version', async t => {
  const f = await fixture(t);
  const previous = process.env.HARNESSHUB_UPDATE_STATE_DIR;
  const previousPrefix = process.env.HARNESSHUB_NPM_PREFIX;
  process.env.HARNESSHUB_UPDATE_STATE_DIR = f.stateDir;
  process.env.HARNESSHUB_NPM_PREFIX = f.root;
  t.after(() => {
    if (previous === undefined) delete process.env.HARNESSHUB_UPDATE_STATE_DIR;
    else process.env.HARNESSHUB_UPDATE_STATE_DIR = previous;
    if (previousPrefix === undefined) delete process.env.HARNESSHUB_NPM_PREFIX;
    else process.env.HARNESSHUB_NPM_PREFIX = previousPrefix;
  });
  const actions = createActions({ env: process.env, run: f.run });
  await actions.harnessUpdateAllow({ allow: true });
  const result = await actions.harnessUpdateRequest({
    target: 'codex-app-server', toVersion: '1.2.3', expectedInstalledVersion: '1.2.3', requestId: 'latest-guard', execute: true,
  });
  assert.equal(result.ok, false);
  assert.equal(result.code, 'UP_TO_DATE');
  assert.equal(result.job_submitted, false);
  assert.equal(result.job, undefined);
});

async function eventually(predicate) {
  const deadline = Date.now() + 3000;
  while (!predicate() && Date.now() < deadline) await delay(10);
  assert.ok(predicate(), 'the server-owned restoration should settle without another browser request');
}

function controlledUpdate(f) {
  const installId = 'hi_synthetic_install';
  let job = null, active = false, version = '0.2.2-rc.1', probed = version, release;
  const done = new Promise(resolve => { release = resolve; });
  const requests = [], starts = [], restorationStates = [], maintenanceWrites = [];
  const busy = () => job && (!['succeeded','failed','blocked','cancelled'].includes(job.state)
    || ['pending','restoring'].includes(job.restoration?.state));
  const unsafe = () => job && (job.state === 'installing' || job.recovery?.safe_to_restore === false);
  const manager = {
    stateDir: f.stateDir,
    async inspect() {
      return { install_id: installId, source: 'npm-global', installed_version: version, manifest_version: version,
        probed_version: probed, active_job: busy() ? structuredClone(job) : null,
        update: { supported: true, available: !busy(), state: busy() ? 'updating' : 'available' } };
    },
    async maintenanceState() { return { active: Boolean(unsafe()), reason: unsafe() ? 'update:synthetic' : null }; },
    async maintenanceStateFor() { return { install_id: installId, ...await this.maintenanceState() }; },
    async maintenance(value) { maintenanceWrites.push(value); return value; },
    async instances() { return { confirmed_idle: !active, alive: active ? 1 : 0, busy: false, queued: 0, waiting: 0, background: 0 }; },
    async status({ requestId }) {
      if (job?.request_id === requestId) return { ok: true, job: structuredClone(job) };
      throw Object.assign(new Error('missing synthetic request'), { code: 'JOB_NOT_FOUND' });
    },
    async request(options) {
      requests.push(options);
      job = { job_id: 'upd_synthetic', request_id: options.requestId, install_id: installId,
        from_version: version, to_version: options.toVersion, state: 'installing',
        restore_managed: Array.isArray(options.restoreTargets), restore_targets: options.restoreTargets,
        restoration: { state: 'pending' } };
      return { ok: true, job: structuredClone(job) };
    },
    async waitFor() { await done; return structuredClone(job); },
    async setRestoration(_id, update) {
      job.restoration = { ...job.restoration, ...update };
      restorationStates.push(update.state);
      return structuredClone(job);
    },
    async list() { return { jobs: { active: busy() ? [structuredClone(job)] : [], recent: job && !busy() ? [structuredClone(job)] : [] } }; },
  };
  const run = async (args, input, options) => {
    if (args[0] === f.target && args[1] === 'status')
      return { ok: true, code: 0, output: JSON.stringify({ active: active ? 'active' : 'inactive', pid: active ? 777 : null }) };
    if (args[0] === f.target && args[1] === 'start') {
      starts.push(args[0]); active = true; return { ok: true, code: 0, output: '' };
    }
    return f.run(args, input, options);
  };
  return { manager, run, requests, starts, restorationStates, maintenanceWrites,
    job: () => job,
    finish({ safe, actual = version, probe = actual, state = 'failed' }) {
      version = actual; probed = probe;
      job = { ...job, state, recovery: { safe_to_restore: safe, installed_version: actual } };
      release();
    },
  };
}

for (const scenario of [
  { label: 'verified rollback', safe: true, actual: '0.2.2-rc.1', expected: 'succeeded', starts: 1 },
  { label: 'verified target', safe: true, actual: '0.2.2-rc.5', state: 'succeeded', expected: 'succeeded', starts: 1 },
  { label: 'unverified installation', safe: false, actual: null, expected: 'skipped', starts: 0 },
  { label: 'a changed probe after recovery', safe: true, actual: '0.2.2-rc.1', probe: '0.1.1-rc.2', expected: 'failed', starts: 0 },
]) test(`server owns the original receiver restoration after ${scenario.label}`, async t => {
  const f = await fixture(t, { harness: 'dsh' });
  const fake = controlledUpdate(f);
  const env = { ...process.env, HARNESSHUB_UPDATE_STATE_DIR: f.stateDir, HARNESSHUB_NPM_PREFIX: f.root };
  const actions = createActions({ env, run: fake.run, updateManager: () => fake.manager });
  const body = { target: f.target, toVersion: '0.2.2-rc.5', expectedInstalledVersion: '0.2.2-rc.1',
    requestId: 'synthetic-update', execute: true, restoreTargets: [f.target] };
  const accepted = await actions.harnessUpdateRequest(body);
  assert.equal(accepted.ok, true);
  assert.equal(accepted.restore_managed, true);
  assert.deepEqual(accepted.job.restore_targets, [f.target]);
  assert.equal(fake.requests[0].executable, f.executable);
  assert.equal(fake.starts.length, 0);
  assert.equal((await actions.action({ target: f.target, action: 'start' })).code, 'PROGRAM_UPDATE_ACTIVE');
  assert.equal((await actions.harnessUpdateMaintenance({ target: f.target, active: false, reason: 'ui:other' })).code, 'INSTALL_BUSY');
  assert.equal(fake.maintenanceWrites.length, 0);
  // The client has already received the job and may reload; no polling or restore
  // command from it is required to finish the original service lifecycle.
  fake.finish(scenario);
  await eventually(() => fake.job().restoration.state === scenario.expected);
  assert.equal(fake.starts.length, scenario.starts);
  const replay = await actions.harnessUpdateRequest(body);
  assert.equal(replay.replay, true);
  assert.equal(replay.restore_managed, true);
  assert.equal(fake.requests.length, 1);
  assert.equal(fake.starts.length, scenario.starts);
});

test('invalid restoration targets are explicitly rejected before submitting an installation', async t => {
  const f = await fixture(t, { harness: 'dsh' });
  const fake = controlledUpdate(f);
  const actions = createActions({ run: fake.run, updateManager: () => fake.manager });
  const result = await actions.harnessUpdateRequest({ target: f.target, toVersion: '0.2.2-rc.5',
    requestId: 'wrong-restore-target', execute: true, restoreTargets: ['dsh-acp@missing'] });
  assert.equal(result.ok, false);
  assert.equal(result.job_submitted, false);
  assert.equal(fake.requests.length, 0);
  assert.equal(fake.starts.length, 0);
});

test('a reopened management process resumes a persisted terminal restoration plan', async t => {
  const f = await fixture(t, { harness: 'dsh' });
  const fake = controlledUpdate(f);
  await fake.manager.request({ requestId: 'previous-page', toVersion: '0.2.2-rc.5', restoreTargets: [f.target] });
  fake.finish({ safe: true, actual: '0.2.2-rc.1' });
  const actions = createActions({ run: fake.run, updateManager: () => fake.manager });
  await actions.resumeUpdateRestorations();
  await eventually(() => fake.job().restoration.state === 'succeeded');
  assert.deepEqual(fake.starts, [f.target]);
});


test('install inspection stays cached across polls until an explicit check or a real error', async t => {
  const f = await fixture(t);
  const previous = process.env.HARNESSHUB_UPDATE_STATE_DIR;
  process.env.HARNESSHUB_UPDATE_STATE_DIR = f.stateDir;
  t.after(() => {
    if (previous === undefined) delete process.env.HARNESSHUB_UPDATE_STATE_DIR;
    else process.env.HARNESSHUB_UPDATE_STATE_DIR = previous;
    forgetUpdateInspect();
  });
  let version = '1.2.3';
  let failure = null;
  let terminalJob = null;
  const install = () => ({
    install_id: 'hi_cached', harness: 'codex', installed_version: version, candidate_version: version,
    update: { state: 'up_to_date', available: false, supported: true, adapter: 'npm' },
    running: { instances: 0, busy: false },
  });
  const manager = {
    stateDir: f.stateDir,
    inspectCalls: 0,
    async inspect() {
      this.inspectCalls++;
      if (failure) throw Object.assign(new Error('synthetic inspect failure'), { code: failure });
      return install();
    },
    async check() { version = '1.2.4'; return { ok: true, install: install() }; },
    async jobsForInstall() { return terminalJob ? [terminalJob] : []; },
    async maintenanceState() { return { active: false, reason: null }; },
    async instances() { return { confirmed_idle: true, alive: 0, busy: false }; },
    async list() { return { allow_execute: false, state_dir: f.stateDir, jobs: { active: [], recent: [] } }; },
    async managedPrograms() { return []; },
  };
  const env = { ...process.env, HARNESSHUB_UPDATE_STATE_DIR: f.stateDir };
  const actions = createActions({ env, run: f.run, updateManager: () => manager });
  const collect = () => collectState(env, { run: f.run, platform: 'win32', updatesFor: () => manager });
  const updatesOf = state => state.integrations.find(item => item.name === 'codex-app-server')?.targets[0]?.updates;
  assert.equal(updatesOf(await collect()).installed_version, '1.2.3');
  const realNow = Date.now;
  try {
    Date.now = () => realNow() + 10 * 60 * 1000;
    await collect();
    await collect();
  } finally { Date.now = realNow; }
  assert.equal(manager.inspectCalls, 1, 'polls beyond the old TTL must not take the install lock again');
  assert.equal(updatesOf(await collect()).installed_version, '1.2.3');
  assert.equal((await actions.harnessUpdateCheck({ target: 'codex-app-server' })).ok, true);
  assert.equal(updatesOf(await collect()).installed_version, '1.2.4', 'an explicit check refreshes the cached version');
  assert.equal(manager.inspectCalls, 2);
  version = '1.2.5';
  terminalJob = { job_id: 'done', install_id: 'hi_cached', state: 'succeeded', to_version: '1.2.5',
    updated_at: new Date(Date.now() + 1000).toISOString() };
  assert.equal(updatesOf(await collect()).installed_version, '1.2.4', 'a completed job keeps the old snapshot for the current response');
  assert.equal(updatesOf(await collect()).installed_version, '1.2.5', 'the next poll re-inspects after an actual completed update');
  assert.equal(manager.inspectCalls, 3);
  forgetUpdateInspect();
  failure = 'ENTRY_MISSING';
  assert.equal(updatesOf(await collect()).error_code, 'ENTRY_MISSING', 'a real error without a cache remains visible');
  assert.equal(manager.inspectCalls, 4);
});

test('cached install refreshes maintenance and active-job state without re-probing versions', async t => {
  const f = await fixture(t);
  const previous = process.env.HARNESSHUB_UPDATE_STATE_DIR;
  process.env.HARNESSHUB_UPDATE_STATE_DIR = f.stateDir;
  t.after(() => {
    if (previous === undefined) delete process.env.HARNESSHUB_UPDATE_STATE_DIR;
    else process.env.HARNESSHUB_UPDATE_STATE_DIR = previous;
    forgetUpdateInspect();
  });
  let version = '1.2.3';
  let maintenance = { active: false, reason: null };
  let jobs = [];
  const install = () => ({
    install_id: 'hi_dynamic', harness: 'codex', installed_version: version, candidate_version: version,
    update: { state: 'up_to_date', available: false, supported: true, adapter: 'npm' },
    running: { instances: 0, busy: false, maintenance: false, maintenance_reason: null },
  });
  const manager = {
    stateDir: f.stateDir,
    inspectCalls: 0,
    async inspect() { this.inspectCalls++; return install(); },
    async jobsForInstall() { return jobs; },
    async maintenanceState() { return maintenance; },
    async instances() { return { alive: 0, busy: false, queued: 0, background: 0, waiting: 0, confirmed_idle: true }; },
    async list() { return { allow_execute: false, state_dir: f.stateDir, jobs: { active: [], recent: [] } }; },
    async managedPrograms() { return []; },
  };
  const env = { ...process.env, HARNESSHUB_UPDATE_STATE_DIR: f.stateDir };
  const collect = () => collectState(env, { run: f.run, platform: 'win32', updatesFor: () => manager });
  const updatesOf = state => state.integrations.find(item => item.name === 'codex-app-server')?.targets[0]?.updates;
  assert.equal(updatesOf(await collect()).running.maintenance, false);
  maintenance = { active: true, reason: 'ui:test' };
  const maintained = updatesOf(await collect());
  assert.equal(maintained.running.maintenance, true);
  assert.equal(installWriteBlocked(maintained), true);
  maintenance = { active: false, reason: null };
  const released = updatesOf(await collect());
  assert.equal(released.running.maintenance, false, 'releasing maintenance must not stay blocked');
  assert.equal(released.running.maintenance_reason, null);
  assert.equal(installWriteBlocked(released), false, 'UI write blocking must release with maintenance');
  jobs = [{ job_id: 'active-job', install_id: 'hi_dynamic', state: 'installing', updated_at: new Date().toISOString() }];
  const active = updatesOf(await collect());
  assert.equal(active.active_job?.job_id, 'active-job');
  assert.equal(active.update.state, 'updating');
  assert.equal(installWriteBlocked(active), true);
  version = '1.2.4';
  jobs = [{ job_id: 'active-job', install_id: 'hi_dynamic', state: 'succeeded', updated_at: new Date(Date.now() + 1000).toISOString(),
    recovery: { installed_version: '1.2.4', safe_to_restore: true } }];
  const completed = updatesOf(await collect());
  assert.equal(completed.active_job, null, 'a terminal job must not remain active');
  assert.notEqual(completed.update.state, 'updating');
  assert.equal(installWriteBlocked(completed), false, 'a completed job must not keep the UI blocked');
  assert.notEqual(installStatus(completed).kind, 'updating');
  assert.equal(manager.inspectCalls, 1, 'the current poll must not re-probe');
  assert.equal(updatesOf(await collect()).installed_version, '1.2.4');
  assert.equal(manager.inspectCalls, 2, 'the next poll verifies the completed install');
});

test('terminal install with unconfirmed restoration stays active until restoration finishes', async t => {
  const f = await fixture(t);
  const previous = process.env.HARNESSHUB_UPDATE_STATE_DIR;
  process.env.HARNESSHUB_UPDATE_STATE_DIR = f.stateDir;
  t.after(() => {
    if (previous === undefined) delete process.env.HARNESSHUB_UPDATE_STATE_DIR;
    else process.env.HARNESSHUB_UPDATE_STATE_DIR = previous;
    forgetUpdateInspect();
  });
  let version = '1.2.3';
  let runningVersion = '1.2.3';
  let jobs = [];
  const install = () => ({
    install_id: 'hi_restore', harness: 'codex', installed_version: version, candidate_version: version,
    running_version: runningVersion,
    update: { state: 'up_to_date', available: false, supported: true, adapter: 'npm' },
    running: { instances: 0, busy: false, version: runningVersion, maintenance: false, maintenance_reason: null },
  });
  const manager = {
    stateDir: f.stateDir,
    inspectCalls: 0,
    async inspect() { this.inspectCalls++; return install(); },
    async jobsForInstall() { return jobs; },
    async maintenanceState() { return { active: false, reason: null }; },
    async instances() {
      return { alive: 1, busy: false, queued: 0, background: 0, waiting: 0, confirmed_idle: false, running_version: runningVersion };
    },
    async list() { return { allow_execute: false, state_dir: f.stateDir, jobs: { active: [], recent: [] } }; },
    async managedPrograms() { return []; },
  };
  const env = { ...process.env, HARNESSHUB_UPDATE_STATE_DIR: f.stateDir };
  const collect = () => collectState(env, { run: f.run, platform: 'win32', updatesFor: () => manager });
  const updatesOf = state => state.integrations.find(item => item.name === 'codex-app-server')?.targets[0]?.updates;
  await collect();
  runningVersion = '1.2.4';
  jobs = [{ job_id: 'restore-job', install_id: 'hi_restore', state: 'installing', updated_at: new Date().toISOString() }];
  const dynamicVersion = updatesOf(await collect());
  assert.equal(dynamicVersion.running_version, '1.2.4');
  assert.equal(dynamicVersion.running.version, '1.2.4');
  const updatedAt = new Date(Date.now() + 1000).toISOString();
  jobs = [{ job_id: 'restore-job', install_id: 'hi_restore', state: 'succeeded', restore_managed: true,
    restore_targets: ['codex-app-server'], updated_at: updatedAt }];
  const unconfirmed = updatesOf(await collect());
  assert.equal(unconfirmed.active_job?.job_id, 'restore-job', 'a terminal install without a restoration receipt is still active');
  assert.equal(installWriteBlocked(unconfirmed), true);
  assert.equal(manager.inspectCalls, 1, 'unconfirmed restoration must not invalidate the stable cache');
  jobs = [{ ...jobs[0], restoration: { state: 'pending' } }];
  assert.equal(updatesOf(await collect()).active_job?.job_id, 'restore-job');
  jobs = [{ ...jobs[0], restoration: { state: 'restoring' } }];
  assert.equal(updatesOf(await collect()).active_job?.job_id, 'restore-job');
  version = '1.2.5';
  jobs = [{ ...jobs[0], restoration: { state: 'succeeded' } }];
  const restored = updatesOf(await collect());
  assert.equal(restored.active_job, null, 'a final restoration receipt releases the active marker');
  assert.equal(installWriteBlocked(restored), false);
  assert.equal(updatesOf(await collect()).installed_version, '1.2.5', 'the next poll verifies the completed install');
  assert.equal(manager.inspectCalls, 2);
});
