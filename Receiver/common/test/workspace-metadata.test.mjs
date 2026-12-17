// Metadata protection inside prepareWorkspaceSession: only a real Git repository
// triggers tracked/ignored checks; an empty .git placeholder must not block a folder.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { chmod, mkdir, mkdtemp, open, readFile, rm, stat, symlink, unlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import { prepareWorkspaceSession, writeWorkspaceSession } from '../workspace.mjs';

const git = promisify(execFile);
const ids = {
  kind: 'codex', installationId: '00000000-0000-4000-8000-000000000001',
  hubInstanceId: '00000000-0000-4000-8000-000000000002',
  projectId: '00000000-0000-4000-8000-000000000003',
  membershipId: '00000000-0000-4000-8000-000000000004',
  connectorId: '00000000-0000-4000-8000-000000000005',
};
const session = directory => prepareWorkspaceSession(directory, ids);
const code = expected => error => error?.code === expected;

test('a plain folder and empty .git placeholders are valid workspaces', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-metadata-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const plain = path.join(root, 'plain'), gitFile = path.join(root, 'git-file'), gitDirectory = path.join(root, 'git-directory');
  await mkdir(plain); await mkdir(gitFile); await mkdir(gitDirectory);
  await writeFile(path.join(gitFile, '.git'), '');
  await mkdir(path.join(gitDirectory, '.git'));
  for (const workspace of [plain, gitFile, gitDirectory]) await session(workspace);
});

test('a real repository still refuses tracked .harness metadata and accepts ignored metadata', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-git-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  await git('git', ['init', '-q', root]);
  await git('git', ['-C', root, 'config', 'user.name', 'Test']);
  await git('git', ['-C', root, 'config', 'user.email', 'test@example.invalid']);
  await session(root);
  assert.equal(await git('git', ['-C', root, 'check-ignore', '-q', '.harness/codex/session.json']).then(() => true, () => false), true);
  await writeFile(path.join(root, '.harness', 'tracked.txt'), 'fixed\n');
  await git('git', ['-C', root, 'add', '--force', '.harness/tracked.txt']);
  await assert.rejects(session(root), code('WORKSPACE_STATE_CONFLICT'));
});

test('a real linked worktree (.git file) keeps the tracked metadata check', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-worktree-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const repository = path.join(root, 'repository'), linked = path.join(root, 'linked');
  await git('git', ['init', '-q', repository]);
  await git('git', ['-C', repository, 'config', 'user.name', 'Test']);
  await git('git', ['-C', repository, 'config', 'user.email', 'test@example.invalid']);
  await writeFile(path.join(repository, 'README.md'), 'fixed\n');
  await git('git', ['-C', repository, 'add', 'README.md']);
  await git('git', ['-C', repository, 'commit', '-q', '-m', 'fixed']);
  await git('git', ['-C', repository, 'worktree', 'add', '-q', '-b', 'feature/one', linked]);
  await session(linked);
  await mkdir(path.join(linked, '.harness'), { recursive: true });
  await writeFile(path.join(linked, '.harness', 'tracked.txt'), 'fixed\n');
  await git('git', ['-C', linked, 'add', '--force', '.harness/tracked.txt']);
  await assert.rejects(session(linked), code('WORKSPACE_STATE_CONFLICT'));
});

test('a broken .git placeholder does not bypass a parent repository tracking .harness', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-parent-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  await git('git', ['init', '-q', root]);
  await git('git', ['-C', root, 'config', 'user.name', 'Test']);
  await git('git', ['-C', root, 'config', 'user.email', 'test@example.invalid']);
  const nested = path.join(root, 'nested');
  await mkdir(path.join(nested, '.harness'), { recursive: true });
  await writeFile(path.join(nested, '.harness', 'tracked.txt'), 'fixed\n');
  await git('git', ['-C', root, 'add', '--force', 'nested/.harness/tracked.txt']);
  await writeFile(path.join(nested, '.git'), '');
  await assert.rejects(session(nested), code('WORKSPACE_STATE_CONFLICT'));
});

test('session metadata isolates multiple connectors sharing the same installation, Hub, project, membership and folder', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-connectors-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const otherConnector = '00000000-0000-4000-8000-000000000099';
  const file1 = await writeWorkspaceSession(root, { ...ids, generation: 1, sessionId: 'thread-c1' });
  const file2 = await writeWorkspaceSession(root, { ...ids, connectorId: otherConnector, generation: 0, sessionId: 'thread-c2' });
  assert.notEqual(file1, file2);
  assert.equal(file1, path.join(root, '.harness', ids.kind, ids.installationId, ids.hubInstanceId, ids.projectId, ids.membershipId, ids.connectorId, 'session.json'));
  assert.equal(file2, path.join(root, '.harness', ids.kind, ids.installationId, ids.hubInstanceId, ids.projectId, ids.membershipId, otherConnector, 'session.json'));
  const saved1 = JSON.parse(await readFile(file1, 'utf8'));
  const saved2 = JSON.parse(await readFile(file2, 'utf8'));
  assert.deepEqual(Object.keys(saved1).sort(), ['connector_id', 'generation', 'hub_instance_id', 'installation_id', 'membership_id', 'native_session_id', 'project_id', 'version']);
  assert.equal(saved1.connector_id, ids.connectorId);
  assert.equal(saved1.native_session_id, 'thread-c1');
  assert.equal(saved2.connector_id, otherConnector);
  assert.equal(saved2.native_session_id, 'thread-c2');
});

test('legacy membership metadata stays untouched and enforces same-connector rollback without blocking other connectors', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-legacy-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const otherConnector = '00000000-0000-4000-8000-000000000099';
  const legacyDir = path.join(root, '.harness', ids.kind, ids.installationId, ids.hubInstanceId, ids.projectId, ids.membershipId);
  await mkdir(legacyDir, { recursive: true });
  const legacyFile = path.join(legacyDir, 'session.json');
  const legacyPayload = JSON.stringify({
    version: 1, installation_id: ids.installationId, hub_instance_id: ids.hubInstanceId,
    project_id: ids.projectId, membership_id: ids.membershipId, connector_id: ids.connectorId,
    generation: 2, native_session_id: 'legacy-thread',
  });
  await writeFile(legacyFile, legacyPayload);
  await writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'c1-current' });
  await assert.rejects(writeWorkspaceSession(root, { ...ids, generation: 1, sessionId: 'c1-rollback' }), code('WORKSPACE_STATE_CONFLICT'));
  const otherFile = await writeWorkspaceSession(root, { ...ids, connectorId: otherConnector, generation: 0, sessionId: 'c2-fresh' });
  assert.equal(JSON.parse(await readFile(otherFile, 'utf8')).native_session_id, 'c2-fresh');
  assert.equal(await readFile(legacyFile, 'utf8'), legacyPayload);
});

test('explicit generation reset overrides local session floor only when requested', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-reset-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  await writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'thread-2' });
  await assert.rejects(writeWorkspaceSession(root, { ...ids, generation: 0, sessionId: 'thread-reset' }), code('WORKSPACE_STATE_CONFLICT'));
  const file = await writeWorkspaceSession(root, { ...ids, generation: 0, sessionId: 'thread-reset', allowGenerationReset: true });
  const saved = JSON.parse(await readFile(file, 'utf8'));
  assert.equal(saved.generation, 0);
  assert.equal(saved.native_session_id, 'thread-reset');
});

async function withGitCallCounter(t) {
  if (process.platform === 'win32') return null;
  const binDir = await mkdtemp(path.join(os.tmpdir(), 'hh-git-counter-'));
  const logFile = path.join(binDir, 'git-calls.log');
  const realGit = (await git('which', ['git'])).stdout.trim();
  const shim = path.join(binDir, 'git');
  await writeFile(shim, `#!/bin/sh\nprintf '%s\\n' "$*" >> "${logFile}"\nexec "${realGit}" "$@"\n`, { mode: 0o700 });
  const previousPath = process.env.PATH ?? '';
  process.env.PATH = `${binDir}:${previousPath}`;
  t.after(async () => {
    process.env.PATH = previousPath;
    await rm(binDir, { recursive: true, force: true });
  });
  return {
    async count() {
      const content = await readFile(logFile, 'utf8').catch(error => (error.code === 'ENOENT' ? '' : Promise.reject(error)));
      return content ? content.trim().split('\n').filter(Boolean).length : 0;
    },
    async reset() {
      await writeFile(logFile, '');
    },
  };
}

test('same-directory resumed session with matching prepared metadata skips duplicate prepare, Git checks, and rewrite', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-fastpath-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  await git('git', ['init', '-q', root]);
  await git('git', ['-C', root, 'config', 'user.name', 'Test']);
  await git('git', ['-C', root, 'config', 'user.email', 'test@example.invalid']);
  const initialFile = await writeWorkspaceSession(root, { ...ids, generation: 1, sessionId: 'thread-1' });
  assert.equal(await prepareWorkspaceSession(root, ids), initialFile);

  const counter = await withGitCallCounter(t);
  const prepared = await prepareWorkspaceSession(root, ids, { returnPrepared: true });
  assert.equal(prepared.file, initialFile);
  assert.equal(Object.isFrozen(prepared), true);
  assert.deepEqual(Object.keys(prepared), ['file']);
  assert.deepEqual(Object.getOwnPropertySymbols(prepared), []);
  const gitAfterPrepare = counter ? await counter.count() : 0;
  if (counter) assert.ok(gitAfterPrepare >= 3, `expected Git protection checks during prepare, got ${gitAfterPrepare}`);

  const beforeStat = await stat(prepared.file);
  const folder = path.dirname(prepared.file);
  const readOnlyCheck = process.platform !== 'win32' && process.getuid?.() !== 0;
  if (readOnlyCheck) await chmod(folder, 0o500);
  try {
    const reusedFile = await writeWorkspaceSession(root, {
      ...ids, generation: 1, sessionId: 'thread-1', resumed: true, prepared,
    });
    assert.equal(reusedFile, prepared.file);
  } finally {
    if (readOnlyCheck) await chmod(folder, 0o700);
  }
  const afterStat = await stat(prepared.file);
  if (process.platform !== 'win32') assert.equal(afterStat.ino, beforeStat.ino);
  assert.equal(afterStat.mtimeMs, beforeStat.mtimeMs);
  if (counter) assert.equal(await counter.count(), gitAfterPrepare, 'fast path must not rerun Git checks');
  assert.equal(JSON.parse(await readFile(prepared.file, 'utf8')).native_session_id, 'thread-1');
});

async function tryFileSymlink(target, linkPath) {
  try {
    await symlink(target, linkPath, 'file');
    return true;
  } catch (error) {
    if (process.platform === 'win32' && error?.code === 'EPERM') return false;
    throw error;
  }
}

async function assertRewritten(file, action) {
  if (process.platform === 'win32') {
    await action();
    return;
  }
  const beforeIno = (await stat(file)).ino;
  const pin = await open(file, 'r');
  try {
    await action();
    assert.notEqual((await stat(file)).ino, beforeIno);
  } finally {
    await pin.close();
  }
}

test('fast path re-checks marker integrity and falls back to full validation and write if deleted, altered, or symlinked', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-tamper-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  await git('git', ['init', '-q', root]);
  await git('git', ['-C', root, 'config', 'user.name', 'Test']);
  await git('git', ['-C', root, 'config', 'user.email', 'test@example.invalid']);
  const file = await writeWorkspaceSession(root, { ...ids, generation: 1, sessionId: 'thread-1' });
  const counter = await withGitCallCounter(t);

  // 1. Deleted during runtime.open(): falls back to full Git check + rewrite and recreates session.json.
  let prepared = await prepareWorkspaceSession(root, ids, { returnPrepared: true });
  await unlink(file);
  const gitBeforeDeleteFallback = counter ? await counter.count() : 0;
  await writeWorkspaceSession(root, { ...ids, generation: 1, sessionId: 'thread-1', resumed: true, prepared });
  if (counter) assert.ok(await counter.count() > gitBeforeDeleteFallback);
  assert.equal(JSON.parse(await readFile(file, 'utf8')).native_session_id, 'thread-1');

  // 2. Overwritten with corrupt JSON during runtime.open(): falls back and rejects without overwriting.
  prepared = await prepareWorkspaceSession(root, ids, { returnPrepared: true });
  await writeFile(file, '{}\n');
  await assert.rejects(
    writeWorkspaceSession(root, { ...ids, generation: 1, sessionId: 'thread-1', resumed: true, prepared }),
    code('WORKSPACE_STATE_CONFLICT'),
  );
  assert.equal(await readFile(file, 'utf8'), '{}\n');
  await unlink(file);
  await writeWorkspaceSession(root, { ...ids, generation: 1, sessionId: 'thread-1' });

  // 3. Overwritten with a higher generation during runtime.open(): falls back and rejects rollback.
  prepared = await prepareWorkspaceSession(root, ids, { returnPrepared: true });
  await writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'thread-2' });
  await assert.rejects(
    writeWorkspaceSession(root, { ...ids, generation: 1, sessionId: 'thread-1', resumed: true, prepared }),
    code('WORKSPACE_STATE_CONFLICT'),
  );

  // 4. Replaced with a file symlink during runtime.open(): skip only when Windows disallows file symlinks (EPERM).
  await writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'thread-2' });
  prepared = await prepareWorkspaceSession(root, ids, { returnPrepared: true });
  const external = path.join(root, 'external-session.json');
  await writeFile(external, await readFile(file, 'utf8'));
  await unlink(file);
  if (await tryFileSymlink(external, file)) {
    await assert.rejects(
      writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'thread-2', resumed: true, prepared }),
      code('WORKSPACE_UNAVAILABLE'),
    );
    await unlink(file);
  }
  await writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'thread-2' });

  // 5. .harness replaced with a directory symlink / junction during runtime.open(): always falls back and rejects.
  const outside = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-outside-'));
  t.after(() => rm(outside, { recursive: true, force: true }));
  prepared = await prepareWorkspaceSession(root, ids, { returnPrepared: true });
  await rm(path.join(root, '.harness'), { recursive: true, force: true });
  await symlink(outside, path.join(root, '.harness'), process.platform === 'win32' ? 'junction' : 'dir');
  await assert.rejects(
    writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'thread-2', resumed: true, prepared }),
    code('WORKSPACE_UNAVAILABLE'),
  );

  // 6. .harness/.gitignore deleted (always covered) or replaced with a file symlink (guarded by EPERM on Windows).
  await rm(path.join(root, '.harness'), { recursive: true, force: true });
  await writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'thread-2' });
  prepared = await prepareWorkspaceSession(root, ids, { returnPrepared: true });
  const ignoreFile = path.join(root, '.harness', '.gitignore');
  await unlink(ignoreFile);
  await writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'thread-2', resumed: true, prepared });
  assert.equal(await readFile(ignoreFile, 'utf8'), '*\n');

  prepared = await prepareWorkspaceSession(root, ids, { returnPrepared: true });
  const externalIgnore = path.join(root, 'external-ignore');
  await writeFile(externalIgnore, '*\n');
  await unlink(ignoreFile);
  if (await tryFileSymlink(externalIgnore, ignoreFile)) {
    await assert.rejects(
      writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'thread-2', resumed: true, prepared }),
      code('WORKSPACE_UNAVAILABLE'),
    );
  }
});

test('fast path falls back to full write on fresh open, resume failure, generation/directory/owner change, reset, or forged handle', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-fallback-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const repoA = path.join(root, 'repo-a');
  const repoB = path.join(root, 'repo-b');
  await mkdir(repoA);
  await mkdir(repoB);
  await git('git', ['init', '-q', repoA]);
  await git('git', ['-C', repoA, 'config', 'user.name', 'Test']);
  await git('git', ['-C', repoA, 'config', 'user.email', 'test@example.invalid']);
  await writeWorkspaceSession(repoA, { ...ids, generation: 1, sessionId: 'thread-1' });
  const counter = await withGitCallCounter(t);

  // Fresh open (resumed: false) must rerun Git check and rewrite.
  let prepared = await prepareWorkspaceSession(repoA, ids, { returnPrepared: true });
  let beforeGit = counter ? await counter.count() : 0;
  await assertRewritten(prepared.file, () =>
    writeWorkspaceSession(repoA, { ...ids, generation: 1, sessionId: 'thread-1', resumed: false, prepared }));
  if (counter) assert.ok(await counter.count() > beforeGit);

  // Resume failure / new native thread (different sessionId) must rewrite.
  prepared = await prepareWorkspaceSession(repoA, ids, { returnPrepared: true });
  beforeGit = counter ? await counter.count() : 0;
  await writeWorkspaceSession(repoA, { ...ids, generation: 1, sessionId: 'thread-new', resumed: true, prepared });
  assert.equal(JSON.parse(await readFile(prepared.file, 'utf8')).native_session_id, 'thread-new');
  if (counter) assert.ok(await counter.count() > beforeGit);

  // Generation change must rewrite.
  prepared = await prepareWorkspaceSession(repoA, ids, { returnPrepared: true });
  beforeGit = counter ? await counter.count() : 0;
  await writeWorkspaceSession(repoA, { ...ids, generation: 2, sessionId: 'thread-new', resumed: true, prepared });
  assert.equal(JSON.parse(await readFile(prepared.file, 'utf8')).generation, 2);
  if (counter) assert.ok(await counter.count() > beforeGit);

  // Explicit allowGenerationReset must bypass fast path and rewrite.
  prepared = await prepareWorkspaceSession(repoA, ids, { returnPrepared: true });
  beforeGit = counter ? await counter.count() : 0;
  await assertRewritten(prepared.file, () =>
    writeWorkspaceSession(repoA, { ...ids, generation: 2, sessionId: 'thread-new', allowGenerationReset: true, resumed: true, prepared }));
  if (counter) assert.ok(await counter.count() > beforeGit);

  // Forged plain object or plain file string must bypass fast path and rewrite.
  prepared = await prepareWorkspaceSession(repoA, ids, { returnPrepared: true });
  for (const fake of [{ ...prepared }, prepared.file]) {
    beforeGit = counter ? await counter.count() : 0;
    await assertRewritten(prepared.file, () =>
      writeWorkspaceSession(repoA, { ...ids, generation: 2, sessionId: 'thread-new', resumed: true, prepared: fake }));
    if (counter) assert.ok(await counter.count() > beforeGit);
  }

  // Different directory must bypass fast path and write into the new directory.
  prepared = await prepareWorkspaceSession(repoA, ids, { returnPrepared: true });
  const fileB = await writeWorkspaceSession(repoB, { ...ids, generation: 2, sessionId: 'thread-new', resumed: true, prepared });
  assert.notEqual(fileB, prepared.file);
  assert.equal(JSON.parse(await readFile(fileB, 'utf8')).native_session_id, 'thread-new');

  // Different ownership field must bypass fast path and write to the new owner path.
  const otherConnector = '00000000-0000-4000-8000-000000000088';
  const otherFile = await writeWorkspaceSession(repoA, {
    ...ids, connectorId: otherConnector, generation: 2, sessionId: 'thread-new', resumed: true, prepared,
  });
  assert.notEqual(otherFile, prepared.file);
  assert.equal(JSON.parse(await readFile(otherFile, 'utf8')).connector_id, otherConnector);

  // Invalid metadata inputs still fail closed even when prepared + resumed are passed.
  await assert.rejects(
    writeWorkspaceSession(repoA, { ...ids, membershipId: '../escape', generation: 2, sessionId: 'thread-new', resumed: true, prepared }),
    code('WORKSPACE_METADATA_INVALID'),
  );
  await assert.rejects(
    writeWorkspaceSession(repoA, { ...ids, generation: 2, sessionId: '', resumed: true, prepared }),
    code('WORKSPACE_METADATA_INVALID'),
  );
});

test('fast path preserves legacy metadata, symlink, and Git-tracked protections', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-legacy-fastpath-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const legacyDir = path.join(root, '.harness', ids.kind, ids.installationId, ids.hubInstanceId, ids.projectId, ids.membershipId);
  await mkdir(legacyDir, { recursive: true });
  const legacyFile = path.join(legacyDir, 'session.json');
  const legacyPayload = JSON.stringify({
    version: 1, installation_id: ids.installationId, hub_instance_id: ids.hubInstanceId,
    project_id: ids.projectId, membership_id: ids.membershipId, connector_id: ids.connectorId,
    generation: 2, native_session_id: 'legacy-thread',
  });
  await writeFile(legacyFile, legacyPayload);

  // Legacy-only metadata must NOT satisfy the per-connector fast path; it creates the per-connector file
  // while keeping legacy untouched and enforcing the legacy generation floor.
  const prepared = await prepareWorkspaceSession(root, ids, { returnPrepared: true });
  await assert.rejects(stat(prepared.file), code('ENOENT'));
  await assert.rejects(
    writeWorkspaceSession(root, { ...ids, generation: 1, sessionId: 'legacy-thread', resumed: true, prepared }),
    code('WORKSPACE_STATE_CONFLICT'),
  );
  const perConnector = await writeWorkspaceSession(root, { ...ids, generation: 2, sessionId: 'legacy-thread', resumed: true, prepared });
  assert.equal(perConnector, prepared.file);
  assert.equal(JSON.parse(await readFile(perConnector, 'utf8')).native_session_id, 'legacy-thread');
  assert.equal(await readFile(legacyFile, 'utf8'), legacyPayload);

  // Corrupt legacy metadata is still rejected by prepareWorkspaceSession({ returnPrepared: true }).
  const corruptRoot = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-corrupt-legacy-'));
  t.after(() => rm(corruptRoot, { recursive: true, force: true }));
  const corruptLegacyDir = path.join(corruptRoot, '.harness', ids.kind, ids.installationId, ids.hubInstanceId, ids.projectId, ids.membershipId);
  await mkdir(corruptLegacyDir, { recursive: true });
  await writeFile(path.join(corruptLegacyDir, 'session.json'), '{}');
  await assert.rejects(prepareWorkspaceSession(corruptRoot, ids, { returnPrepared: true }), code('WORKSPACE_STATE_CONFLICT'));

  // Tracked .harness in Git is still rejected by prepareWorkspaceSession({ returnPrepared: true }).
  const trackedRoot = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-tracked-fastpath-'));
  t.after(() => rm(trackedRoot, { recursive: true, force: true }));
  await git('git', ['init', '-q', trackedRoot]);
  await git('git', ['-C', trackedRoot, 'config', 'user.name', 'Test']);
  await git('git', ['-C', trackedRoot, 'config', 'user.email', 'test@example.invalid']);
  await mkdir(path.join(trackedRoot, '.harness'), { recursive: true });
  await writeFile(path.join(trackedRoot, '.harness', 'tracked.txt'), 'fixed\n');
  await git('git', ['-C', trackedRoot, 'add', '--force', '.harness/tracked.txt']);
  await assert.rejects(prepareWorkspaceSession(trackedRoot, ids, { returnPrepared: true }), code('WORKSPACE_STATE_CONFLICT'));
});
