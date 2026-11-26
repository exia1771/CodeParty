import test from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { mkdtemp, mkdir, realpath, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import { branchReceipt, reportedReceipt } from '../branch-sessions.mjs';
import { GitWorktreeProbe, gitWorktree, isWsl, workspaceReceipt } from '../workspace.mjs';
import { Connector } from '../connector.mjs';
import { WorkLog } from '../work-log.mjs';

const git = promisify(execFile);
const reportedPath = async directory => {
  const absolute = await realpath(directory);
  return isWsl() ? path.win32.normalize((await git('wslpath', ['-w', absolute])).stdout.trim()) : absolute;
};

test('workspace receipt identifies the linked worktree containing the actual directory', async t => {
  const temporary = await mkdtemp(path.join(os.tmpdir(), 'harnesshub-worktree-'));
  t.after(() => rm(temporary, { recursive: true, force: true }));
  const repository = path.join(temporary, 'repository');
  const linked = path.join(temporary, 'linked');
  await git('git', ['init', '-q', repository]);
  await git('git', ['-C', repository, '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
    '-c', 'commit.gpgsign=false', 'commit', '-q', '--allow-empty', '-m', 'fixture']);
  await git('git', ['-C', repository, 'worktree', 'add', '-q', '-b', 'feature/worktree', linked]);
  const nested = path.join(linked, 'nested');
  await mkdir(nested);

  const metadata = await gitWorktree(nested);
  const expectedHead = (await git('git', ['-C', linked, 'rev-parse', 'HEAD'])).stdout.trim();
  assert.deepEqual(metadata, { path: await reportedPath(linked), branch: 'feature/worktree', head: expectedHead });
  assert.deepEqual(await gitWorktree(nested, { environment: { ...process.env,
    GIT_DIR: path.join(repository, '.git'), GIT_WORK_TREE: repository } }), metadata,
  'inherited Git environment cannot redirect the probe to another repository');
  if (process.platform === 'win32') {
    assert.deepEqual(await gitWorktree(nested, { windowsNative: true }), metadata);
  }
  const receipt = workspaceReceipt({ generation: 1, requestId: null }, { nativePath: nested }, null,
    { worktree: metadata });
  assert.deepEqual(receipt.worktree, metadata);
  const probe = new GitWorktreeProbe({ ttlMs: 0 });
  assert.deepEqual(await probe.forFile(path.join(nested, 'deleted.txt'), { root: temporary }), metadata,
    'a deleted file still belongs to the nearest existing linked worktree');
  assert.equal(await probe.forFile('deleted.txt'), null, 'a relative path without a native cwd is not guessed');
  assert.equal(await probe.forDirectory(temporary), null, 'the bound parent workspace itself is not Git');

  const route = { threadId: 'native-1', binding: { workspace: { generation: 1, request_id: null } },
    workspaceResolved: { directory: nested },
    workspace: { receipt: { state: 'ready', generation: 1, request_id: null, worktree: metadata } }, signature: 'old' };
  const connector = { worktreeReports: true, current: item => item === route, worktreeProbe: probe, native: {} };
  await Connector.prototype.refreshWorktreeReceipt.call(connector, route);

  await git('git', ['-C', linked, 'checkout', '-q', '--detach']);
  assert.deepEqual(await gitWorktree(nested), { ...metadata, branch: null });
  assert.deepEqual(await probe.forDirectory(nested), { ...metadata, branch: null });
  route.worktreeNextProbe = 0;
  await Connector.prototype.refreshWorktreeReceipt.call(connector, route);
  assert.deepEqual(route.workspace.receipt.worktree, { ...metadata, branch: null });
  assert.equal(route.signature, null);
  assert.equal(route.threadId, 'native-1', 'a metadata refresh does not reopen the session');
});

test('non-Git directories and failed workspaces have null worktree metadata', async t => {
  const directory = await mkdtemp(path.join(os.tmpdir(), 'harnesshub-no-git-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  assert.equal(await gitWorktree(directory), null);
  const receipt = workspaceReceipt({ generation: 1, requestId: null }, { nativePath: directory },
    { code: 'WORKSPACE_UNAVAILABLE' }, { worktree: { path: directory, branch: 'stale', head: '0'.repeat(40) } });
  assert.equal(receipt.worktree, null);
});

test('an unborn Git branch reports its root and branch with an unknown HEAD', async t => {
  const directory = await mkdtemp(path.join(os.tmpdir(), 'harnesshub-unborn-'));
  t.after(() => rm(directory, { recursive: true, force: true }));
  await git('git', ['init', '-q', directory]);
  const branch = (await git('git', ['-C', directory, 'branch', '--show-current'])).stdout.trim();
  assert.deepEqual(await gitWorktree(directory), { path: await reportedPath(directory), branch, head: null });
});

test('branch receipt and legacy report conversion preserve worktree identity', () => {
  const worktree = { path: 'D:\\project\\linked', branch: 'feature/worktree', head: 'a'.repeat(40) };
  const base = workspaceReceipt({ generation: 2, requestId: null }, { nativePath: '/mnt/d/project/linked' }, null,
    { worktree });
  const branch = branchReceipt(base, { branchId: '00000000-0000-4000-8000-000000000001' },
    { native_history: 'new' });
  assert.deepEqual(branch.worktree, worktree);
  assert.deepEqual(reportedReceipt(branch, false).worktree, worktree);
  assert.deepEqual(reportedReceipt(branch, true).worktree, worktree);
});

test('workspace reports omit new metadata unless the Hub negotiated worktree support', () => {
  const worktree = { path: 'D:\\project', branch: 'synthetic', head: 'a'.repeat(40) };
  const base = workspaceReceipt({ generation: 0, requestId: null }, { nativePath: 'D:\\project' });
  assert.equal(Object.hasOwn(base, 'worktree'), false);
  const settings = { branchesOn: () => false, permissionModesEnabled: () => false, worktreeReports: false };
  assert.equal(Object.hasOwn(Connector.prototype.reportWorkspaceReceipt.call(settings, { ...base, worktree }), 'worktree'), false);
  settings.worktreeReports = true;
  assert.deepEqual(Connector.prototype.reportWorkspaceReceipt.call(settings, { ...base, worktree }).worktree, worktree);
});

test('file worktree metadata is additive, fenced to the observed entry, and absent with the gate off', () => {
  const worktree = { path: 'D:\\linked', branch: 'synthetic', head: 'a'.repeat(40) };
  const work = new WorkLog({ root: 'D:\\parent', fileWorktrees: true });
  work.ensureSession('session');
  const updates = [];
  work.onFile = (_, update) => { updates.push(update); };
  work.file({ path: 'D:\\parent\\linked\\a.txt', change: 'modified', lines: { added: 2, removed: 1 } });
  const before = work.snapshot().files[0];
  assert.equal(before.path, 'linked/a.txt');
  assert.equal(before.worktree, null);
  assert.equal(updates[0](worktree), true);
  assert.equal(updates[0](worktree), false);
  const enriched = work.snapshot().files[0];
  assert.deepEqual(enriched.worktree, worktree);
  assert.deepEqual([enriched.added_lines, enriched.removed_lines], [2, 1], 'metadata does not recount a change');
  const saved = work.persisted();
  assert.deepEqual(saved.files[0].worktree, worktree);
  const resumed = new WorkLog({ root: 'D:\\parent', fileWorktrees: true });
  resumed.ensureSession('session');
  assert.equal(resumed.restore(saved), true);
  assert.deepEqual(resumed.snapshot().files[0].worktree, worktree);
  const legacy = new WorkLog({ root: 'D:\\parent' });
  legacy.ensureSession('session');
  assert.equal(legacy.restore(saved), true);
  assert.equal(Object.hasOwn(legacy.snapshot().files[0], 'worktree'), false);
  assert.equal(Object.hasOwn(legacy.persisted().files[0], 'worktree'), false);
  const switched = { ...worktree, branch: 'next' };
  assert.equal(work.refreshWorktree(worktree, switched), true);
  assert.deepEqual(work.snapshot().files[0].worktree, switched);
  assert.deepEqual([work.snapshot().files[0].added_lines, work.snapshot().files[0].removed_lines], [2, 1]);

  work.file({ path: 'D:\\parent\\linked\\a.txt', change: 'modified', lines: { added: 1, removed: 0 } });
  assert.equal(updates[0](null), false, 'an older asynchronous probe cannot overwrite a newer file entry');
  assert.deepEqual([work.snapshot().files[0].added_lines, work.snapshot().files[0].removed_lines], [3, 1]);
  work.fileWorktrees = false;
  assert.equal(Object.hasOwn(work.snapshot().files[0], 'worktree'), false);
  assert.equal(Object.hasOwn(work.persisted().files[0], 'worktree'), false);
  work.ensureSession('next-session');
  assert.equal(updates[1](worktree), false, 'the previous session cannot be enriched');
});

test('an in-flight receipt probe cannot relabel a replacement native session', async () => {
  let resolve;
  const probe = new Promise(done => { resolve = done; });
  const initial = { state: 'ready', generation: 1, request_id: null, worktree: null };
  const route = { threadId: 'old', binding: { workspace: { generation: 1, request_id: null } },
    workspaceResolved: { directory: 'D:\\fixed' },
    workspace: { receipt: initial }, signature: 'stable' };
  const connector = { worktreeReports: true, current: item => item === route,
    worktreeProbe: { forDirectory: () => probe }, native: {} };
  const pending = Connector.prototype.refreshWorktreeReceipt.call(connector, route);
  route.threadId = 'new';
  resolve({ path: 'D:\\fixed', branch: 'new', head: null });
  await pending;
  assert.equal(route.workspace.receipt, initial);
  assert.equal(route.signature, 'stable');

  let resolveGeneration;
  connector.worktreeProbe.forDirectory = () => new Promise(done => { resolveGeneration = done; });
  route.threadId = 'old';
  route.worktreeNextProbe = 0;
  const generationProbe = Connector.prototype.refreshWorktreeReceipt.call(connector, route);
  route.binding.workspace.generation = 2;
  resolveGeneration({ path: 'D:\\fixed', branch: 'new', head: null });
  await generationProbe;
  assert.equal(route.workspace.receipt, initial, 'a new generation fences the old receipt');
});

test('a non-Git parent refreshes an observed nested worktree after checkout without another file event', async t => {
  const parent = await mkdtemp(path.join(os.tmpdir(), 'harnesshub-nested-refresh-'));
  t.after(() => rm(parent, { recursive: true, force: true }));
  const repository = path.join(parent, 'repository');
  const linked = path.join(parent, 'linked');
  await git('git', ['init', '-q', repository]);
  await git('git', ['-C', repository, '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
    '-c', 'commit.gpgsign=false', 'commit', '-q', '--allow-empty', '-m', 'fixture']);
  await git('git', ['-C', repository, 'worktree', 'add', '-q', '-b', 'feature/one', linked]);
  const probe = new GitWorktreeProbe({ ttlMs: 0 });
  assert.equal(await probe.forDirectory(parent), null);
  const work = new WorkLog({ root: parent, fileWorktrees: true });
  work.ensureSession('native-1');
  let observed = 0, pending;
  work.onFile = ({ path: filePath, root }, update) => {
    observed++;
    pending = probe.forFile(filePath, { root }).then(update);
  };
  work.file({ path: path.join(linked, 'deleted.txt'), change: 'deleted', lines: { added: 0, removed: 2 } });
  await pending;
  const before = work.snapshot();
  assert.equal(before.files[0].worktree.branch, 'feature/one');
  assert.equal(before.files[0].path, path.relative(parent, path.join(linked, 'deleted.txt')).replaceAll('\\', '/'));
  let synced = 0;
  const route = { threadId: 'native-1', binding: { membershipId: 'member', workspace: { generation: 1, request_id: null } },
    workspace: { receipt: { state: 'ready', generation: 1, request_id: null, worktree: null } }, work };
  const connector = { fileWorktrees: true, workSync: { enabled: true, changed: () => { synced++; } },
    current: item => item === route, worktreeProbe: probe, native: {} };
  await git('git', ['-C', linked, 'checkout', '-q', '-b', 'feature/two']);
  await git('git', ['-C', linked, '-c', 'user.name=Test', '-c', 'user.email=test@example.invalid',
    '-c', 'commit.gpgsign=false', 'commit', '-q', '--allow-empty', '-m', 'new-head']);
  await Connector.prototype.refreshKnownFileWorktrees.call(connector, route);
  const after = work.snapshot();
  assert.equal(observed, 1, 'refresh did not invent another file event');
  assert.equal(synced, 1);
  assert.equal(after.files[0].worktree.branch, 'feature/two');
  assert.notEqual(after.files[0].worktree.head, before.files[0].worktree.head);
  assert.deepEqual([after.files[0].added_lines, after.files[0].removed_lines], [0, 2]);
  assert.equal(after.files[0].updated_at, before.files[0].updated_at);
  assert.equal(after.updated_at, before.updated_at);
  assert.equal(route.threadId, 'native-1');

  const legacyState = work.persisted();
  delete legacyState.files[0].worktree;
  const restored = new WorkLog({ root: parent, fileWorktrees: true });
  restored.ensureSession('native-1');
  assert.equal(restored.restore(legacyState), true);
  const restoredBefore = restored.snapshot();
  assert.equal(restoredBefore.files[0].worktree, null);
  route.work = restored;
  route.workspaceResolved = { nativePath: parent };
  route.workspace.receipt.actual_path = parent;
  route.fileWorktreeNextProbe = 0;
  await Connector.prototype.refreshKnownFileWorktrees.call(connector, route);
  assert.deepEqual(restored.snapshot().files[0].worktree, after.files[0].worktree,
    'a saved file under the verified session root gains its actual nested worktree');
  assert.equal(restored.snapshot().files[0].updated_at, restoredBefore.files[0].updated_at);
  assert.equal(restored.snapshot().updated_at, restoredBefore.updated_at);
  route.workspace.receipt.actual_path = path.join(parent, 'different');
  restored.fileWorktrees = false;
  restored.fileWorktrees = true;
  route.fileWorktreeNextProbe = 0;
  await Connector.prototype.refreshKnownFileWorktrees.call(connector, route);
  assert.equal(restored.snapshot().files[0].worktree, null,
    'a persisted relative file is not assigned from a different workspace root');
});

test('queued Git probes never exceed the concurrency limit when new calls race released slots', async () => {
  let active = 0, peak = 0;
  const releases = [];
  const probe = new GitWorktreeProbe({ ttlMs: 0, maxConcurrent: 2, probe: async () => {
    active++;
    peak = Math.max(peak, active);
    await new Promise(resolve => releases.push(resolve));
    active--;
    return null;
  } });
  const pending = Array.from({ length: 6 }, (_, index) => probe.forDirectory(`/fixed/${index}`));
  assert.equal(active, 2);
  let racing;
  for (let index = 0; index < 7; index++) {
    while (releases.length === 0) await new Promise(resolve => setImmediate(resolve));
    releases.shift()();
    if (index === 0) racing = probe.forDirectory('/fixed/race');
    await new Promise(resolve => setImmediate(resolve));
  }
  await Promise.all([...pending, racing]);
  assert.ok(peak <= 2, `peak concurrent probes: ${peak}`);
});

test('saturated Git probes preserve previously attributed metadata', async () => {
  let release;
  const blocked = new Promise(resolve => { release = resolve; });
  const probe = new GitWorktreeProbe({ maxConcurrent: 1, maxQueued: 0,
    probe: async directory => directory === '/blocked' ? blocked : null });
  const first = probe.forDirectory('/blocked');
  assert.equal(await probe.forDirectory('/other'), undefined);
  release(null);
  await first;
  const old = { path: 'D:\\linked', branch: 'before', head: 'a'.repeat(40) };
  const work = new WorkLog({ fileWorktrees: true });
  work.ensureSession('native-1');
  work.onFile = (_, update) => update(old);
  work.file({ path: 'D:\\linked\\a.txt', change: 'modified' });
  assert.equal(work.refreshWorktree(old, undefined), false);
  assert.deepEqual(work.snapshot().files[0].worktree, old);
});

test('nested file metadata refresh is fenced by route generation and native session', async () => {
  const old = { path: 'D:\\linked', branch: 'before', head: 'a'.repeat(40) };
  const next = { ...old, branch: 'after', head: 'b'.repeat(40) };
  const work = new WorkLog({ root: 'D:\\parent', fileWorktrees: true });
  work.ensureSession('native-1');
  work.onFile = (_, update) => update(old);
  work.file({ path: 'D:\\parent\\linked\\a.txt', change: 'modified', lines: { added: 1, removed: 1 } });
  const route = { threadId: 'native-1', binding: { membershipId: 'member', workspace: { generation: 1, request_id: null } },
    workspace: { receipt: { state: 'ready', generation: 1, request_id: null } }, work };
  let resolve, synced = 0;
  const connector = { fileWorktrees: true, workSync: { enabled: true, changed: () => { synced++; } },
    current: item => item === route, native: {}, worktreeProbe: {
      forReportedRoot: () => new Promise(done => { resolve = done; }),
    } };
  const generationProbe = Connector.prototype.refreshKnownFileWorktrees.call(connector, route);
  route.binding.workspace.generation = 2;
  resolve(next);
  await generationProbe;
  assert.deepEqual(work.snapshot().files[0].worktree, old);
  route.binding.workspace.generation = 1;
  route.fileWorktreeNextProbe = 0;
  const sessionProbe = Connector.prototype.refreshKnownFileWorktrees.call(connector, route);
  route.threadId = 'native-2';
  resolve(next);
  await sessionProbe;
  assert.deepEqual(work.snapshot().files[0].worktree, old);
  assert.equal(synced, 0);
});
