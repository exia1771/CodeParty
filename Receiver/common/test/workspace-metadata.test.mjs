// Metadata protection inside prepareWorkspaceSession: only a real Git repository
// triggers tracked/ignored checks; an empty .git placeholder must not block a folder.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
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
