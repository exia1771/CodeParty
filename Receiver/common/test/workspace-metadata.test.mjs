// Workspace selection must not depend on writable project metadata or Git ignore rules.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { chmod, mkdir, mkdtemp, readdir, readFile, realpath, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import { resolveWorkspace } from '../workspace.mjs';
import { Store } from '../store.mjs';

const git = promisify(execFile);

async function fixture(t) {
  const root = await realpath(await mkdtemp(path.join(os.tmpdir(), 'hh-project-')));
  t.after(() => rm(root, { recursive: true, force: true }));
  const work = path.join(root, 'work');
  await mkdir(work);
  return { root, work };
}

test('an existing, tracked .harness is user data and is neither replaced nor extended', async t => {
  const { work } = await fixture(t);
  const file = path.join(work, '.harness');
  await writeFile(file, 'project file');
  await git('git', ['init', '--quiet'], { cwd: work, windowsHide: true });
  await git('git', ['add', '-f', '--', '.harness'], { cwd: work, windowsHide: true });
  assert.equal((await resolveWorkspace(work)).directory, work);
  assert.equal(await readFile(file, 'utf8'), 'project file');
  assert.deepEqual((await readdir(work)).sort(), ['.git', '.harness']);
});

test('workspace resolution ignores a legacy .harness link and leaves its target untouched', async t => {
  const { root, work } = await fixture(t);
  const outside = path.join(root, 'outside');
  await mkdir(outside);
  await symlink(outside, path.join(work, '.harness'), process.platform === 'win32' ? 'junction' : 'dir');
  assert.equal((await resolveWorkspace(work)).directory, work);
  assert.deepEqual(await readdir(outside), []);
});

test('private state survives restart on a read-only project and stays isolated by Hub and connector', async t => {
  const { root, work } = await fixture(t);
  const dir = path.join(root, 'state');
  if (process.platform !== 'win32') await chmod(work, 0o555);
  try {
    const store = await Store.open(dir);
    await store.switchHubInstance('hub-a');
    const route = { membershipId: 'member', connectorId: 'connector-a' };
    const entry = { sessionId: 'native-a', actualPath: (await resolveWorkspace(work)).nativePath };
    await store.setBinding('project', { ...route, sessionId: entry.sessionId, branchSessions: { first: entry } });
    const next = await Store.open(dir);
    assert.deepEqual(next.branchSessions('project', route), { first: entry });
    assert.deepEqual(next.branchSessions('project', { ...route, connectorId: 'connector-b' }), {});
    assert.deepEqual(next.branchSessions('project', { ...route, membershipId: 'other' }), {});
    await next.switchHubInstance('hub-b');
    assert.equal(next.binding('project'), null);
    assert.deepEqual(await readdir(work), []);
  } finally {
    if (process.platform !== 'win32') await chmod(work, 0o755);
  }
});
