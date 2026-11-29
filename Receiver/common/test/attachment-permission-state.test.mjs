import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, realpath, writeFile, rm, unlink } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createAttachmentPermissionState, setAttachmentPermissionMode } from '../local-attachments.mjs';
import { readAttachmentSource } from '../attachments-bridge.mjs';

test('the existing bridge loses full-host reads after a live downgrade; missing or malformed state cannot restore them', async t => {
  const root = await mkdtemp(path.join(await realpath(tmpdir()), 'hh-live-attachment-permissions-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const workspace = path.join(root, 'workspace'), stateDir = path.join(root, 'state');
  await mkdir(workspace); await mkdir(stateDir);
  const outside = path.join(root, 'outside.txt'); await writeFile(outside, 'Synthetic fixture.');
  const permissionStatePath = await createAttachmentPermissionState(stateDir, 'full_access');
  const config = { workspace, stateDir, cacheDir: path.join(stateDir, 'cache'), permissionMode: 'full_access',
    permissionStatePath, readRoots: [], harnessRoots: [], maxAttachmentBytes: 1024 };
  assert.equal((await readAttachmentSource(outside, config)).bytes.toString(), 'Synthetic fixture.');
  await setAttachmentPermissionMode(permissionStatePath, 'workspace_write');
  await assert.rejects(readAttachmentSource(outside, config), { code: 'ATTACHMENT_PATH_DENIED' });
  await writeFile(permissionStatePath, '{bad json');
  await assert.rejects(readAttachmentSource(outside, config), { code: 'ATTACHMENT_PATH_DENIED' });
  await unlink(permissionStatePath);
  await assert.rejects(readAttachmentSource(outside, config), { code: 'ATTACHMENT_PATH_DENIED' });
  const second = await createAttachmentPermissionState(stateDir, 'workspace_write');
  assert.notEqual(second, permissionStatePath, 'separate native sessions never share a permission state file');
  await setAttachmentPermissionMode(permissionStatePath, 'full_access');
  await assert.rejects(readAttachmentSource(outside, { ...config, permissionStatePath: second }), { code: 'ATTACHMENT_PATH_DENIED' });
});
