// Receiver-owned, per-native-session permission for the existing attachment MCP
// process. Missing/unreadable state always removes full-host attachment access.
import { randomUUID } from 'node:crypto';
import { mkdir, open, rename, writeFile, unlink } from 'node:fs/promises';
import { constants } from 'node:fs';
import path from 'node:path';

export async function createAttachmentPermissionState(stateDir, mode) {
  if (!stateDir || !path.isAbsolute(stateDir)) return null;
  const dir = path.join(stateDir, 'attachment-permissions');
  await mkdir(dir, { recursive: true, mode: 0o700 });
  const file = path.join(dir, `${randomUUID()}.json`);
  await setAttachmentPermissionMode(file, mode);
  return file;
}

export async function setAttachmentPermissionMode(file, mode) {
  if (!file) return;
  const temporary = `${file}.${randomUUID()}.tmp`;
  try {
    await writeFile(temporary, JSON.stringify({ permission_mode: mode === 'full_access' ? mode : 'workspace_write' }),
      { mode: 0o600, flag: 'wx' });
    await rename(temporary, file);
  } finally { await unlink(temporary).catch(() => {}); }
}

export async function readAttachmentPermissionMode(file) {
  let handle;
  try {
    handle = await open(file, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0));
    const info = await handle.stat();
    if (!info.isFile() || info.size > 128) return 'workspace_write';
    const bytes = Buffer.alloc(129);
    const { bytesRead } = await handle.read(bytes, 0, bytes.length, 0);
    if (bytesRead > 128) return 'workspace_write';
    return JSON.parse(bytes.subarray(0, bytesRead).toString('utf8')).permission_mode === 'full_access'
      ? 'full_access' : 'workspace_write';
  } catch { return 'workspace_write'; }
  finally { await handle?.close().catch(() => {}); }
}
