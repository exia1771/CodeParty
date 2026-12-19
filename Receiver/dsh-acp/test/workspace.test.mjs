import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { mountedDrivePath, resolveWorkspace, windowsDrivePath, workspaceIntent, workspacePath, workspaceReceipt } from '../src/workspace.mjs';

async function temporary(t) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-workspace-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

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
