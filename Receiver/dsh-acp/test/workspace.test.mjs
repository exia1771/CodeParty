import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { mountedDrivePath, resolveWorkspace, windowsDrivePath, workspaceIntent, workspacePath, workspaceReceipt, writeWorkspaceSession } from '../src/workspace.mjs';

async function temporary(t) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  return dir;
}
const route = { kind: 'deepseek', installationId: 'installation-a', hubInstanceId: 'hub-a', projectId: 'project-a',
  membershipId: 'member-a', connectorId: 'connector-a', generation: 1, sessionId: 'native-1' };

test('an initial repository URL keeps the receiver default; explicit later paths are validated without fallback', () => {
  const binding = { project: { repository: 'https://example.invalid/project.git' },
    workspace: { generation: 0, request_id: null, requested_path: 'https://example.invalid/project.git', history_after_event_seq: 0 } };
  assert.equal(workspaceIntent(binding).requestedPath, null);
  binding.workspace.requested_path = '/absolute/local/root';
  assert.equal(workspaceIntent(binding).requestedPath, '/absolute/local/root');
  binding.workspace.generation = 1;
  binding.workspace.requested_path = 'https://example.invalid/project.git';
  assert.equal(workspaceIntent(binding).requestedPath, 'https://example.invalid/project.git');
});

test('a failed workspace receipt matches the strict Hub contract and carries no directory metadata', () => {
  const receipt = workspaceReceipt({ generation: 2, requestId: 'synthetic-request' },
    { nativePath: 'SYNTHETIC_PRIVATE_PATH', displayPath: '\\\\wsl.localhost\\Synthetic\\private' },
    { code: 'WORKSPACE_BUSY' }, { windowsNative: true, environment: { WSL_DISTRO_NAME: 'Synthetic' } });
  assert.deepEqual(receipt, { generation: 2, request_id: 'synthetic-request', state: 'failed', actual_path: null,
    host_name: null, path_kind: null, wsl_distro: null, error_code: 'busy' });
});

test('only Windows/WSL local paths are translated; foreign paths fail closed', () => {
  assert.equal(windowsDrivePath('/mnt/d/My Folder'), 'D:\\My Folder');
  assert.equal(mountedDrivePath('D:\\My Folder'), '/mnt/d/My Folder');
  assert.equal(workspacePath('D:\\My Folder', { platform: 'linux', wsl: true }), '/mnt/d/My Folder');
  assert.equal(workspacePath('/mnt/d/My Folder', { platform: 'win32' }), 'D:\\My Folder');
  for (const value of ['D:\\My Folder', '\\\\other-machine\\folder']) {
    assert.throws(() => workspacePath(value, { platform: 'linux', wsl: false }), { code: 'WORKSPACE_UNSUPPORTED' });
  }
  for (const value of ['', 'relative/path', 'C:relative', 'D:\\bad\npath']) {
    assert.throws(() => workspacePath(value, { platform: 'win32' }), { code: 'WORKSPACE_UNAVAILABLE' });
  }
  assert.equal(windowsDrivePath('/home/user'), null);
});

test('directory must exist, be a directory, and its actual path is returned', async t => {
  const dir = await temporary(t);
  const work = path.join(dir, 'My Workspace');
  await mkdir(work);
  const actual = await resolveWorkspace(null, { defaultPath: work, wsl: false });
  assert.equal(actual.directory, work);
  assert.equal(actual.nativePath, work);
  assert.equal(actual.displayPath, process.platform === 'win32' ? work : null);
  await writeFile(path.join(dir, 'file'), 'SYNTHETIC');
  for (const selected of [path.join(dir, 'missing'), path.join(dir, 'file')]) {
    await assert.rejects(resolveWorkspace(selected), { code: 'WORKSPACE_UNAVAILABLE' });
  }
});

test('project metadata isolates receiver, Hub, project, member and connector while persisting no extra fields', async t => {
  const dir = await temporary(t);
  const file = await writeWorkspaceSession(dir, { ...route, secret: 'SYNTHETIC_SECRET', prompt: 'SYNTHETIC_PROMPT' });
  assert.equal(file, path.join(dir, '.harness', 'deepseek', 'installation-a', 'hub-a', 'project-a', 'member-a', 'connector-a', 'session.json'));
  const first = JSON.parse(await readFile(file, 'utf8'));
  assert.deepEqual(first, { version: 1, installation_id: 'installation-a', hub_instance_id: 'hub-a', project_id: 'project-a',
    membership_id: 'member-a', connector_id: 'connector-a', generation: 1, native_session_id: 'native-1' });
  const other = await writeWorkspaceSession(dir, { ...route, installationId: 'installation-b', sessionId: 'other' });
  await writeWorkspaceSession(dir, { ...route, generation: 2, sessionId: 'native-2' });
  assert.equal(JSON.parse(await readFile(file, 'utf8')).generation, 2);
  assert.equal(JSON.parse(await readFile(other, 'utf8')).native_session_id, 'other');
  await assert.rejects(writeWorkspaceSession(dir, { ...route, membershipId: '../escape' }), { code: 'WORKSPACE_METADATA_INVALID' });
  await assert.rejects(writeWorkspaceSession(dir, { ...route, connectorId: '../escape' }), { code: 'WORKSPACE_METADATA_INVALID' });
});

test('a .harness symlink cannot redirect metadata writes outside the selected workspace', async t => {
  const dir = await temporary(t);
  const work = path.join(dir, 'work'), outside = path.join(dir, 'outside');
  await mkdir(work);
  await mkdir(outside);
  await symlink(outside, path.join(work, '.harness'), process.platform === 'win32' ? 'junction' : 'dir');
  await assert.rejects(writeWorkspaceSession(work, route), { code: 'WORKSPACE_UNAVAILABLE' });
});

test('different connectors are isolated in metadata while unknown metadata and generation rollback cannot be overwritten', async t => {
  const dir = await temporary(t);
  const file = await writeWorkspaceSession(dir, route);
  const otherFile = await writeWorkspaceSession(dir, { ...route, connectorId: 'connector-b', generation: 0, sessionId: 'native-b' });
  assert.equal(otherFile, path.join(dir, '.harness', 'deepseek', 'installation-a', 'hub-a', 'project-a', 'member-a', 'connector-b', 'session.json'));
  assert.equal(JSON.parse(await readFile(otherFile, 'utf8')).connector_id, 'connector-b');
  await assert.rejects(writeWorkspaceSession(dir, { ...route, generation: 0 }), { code: 'WORKSPACE_STATE_CONFLICT' });
  await writeFile(file, '{}');
  await assert.rejects(writeWorkspaceSession(dir, route), { code: 'WORKSPACE_STATE_CONFLICT' });
  assert.equal(await readFile(file, 'utf8'), '{}');
});

test('Git ignores receiver metadata and an already tracked .harness is rejected', async t => {
  const dir = await temporary(t);
  const exec = promisify(execFile);
  await exec('git', ['init', '--quiet'], { cwd: dir, windowsHide: true });
  const file = await writeWorkspaceSession(dir, route);
  await exec('git', ['check-ignore', '--quiet', path.relative(dir, file)], { cwd: dir, windowsHide: true });
  assert.equal((await exec('git', ['status', '--porcelain'], { cwd: dir, windowsHide: true })).stdout, '');
  await exec('git', ['add', '-f', path.relative(dir, file)], { cwd: dir, windowsHide: true });
  await assert.rejects(writeWorkspaceSession(dir, { ...route, generation: 2 }), { code: 'WORKSPACE_STATE_CONFLICT' });
});
