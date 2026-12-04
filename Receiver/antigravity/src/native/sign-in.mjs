import { execFile } from 'node:child_process';
import { stat } from 'node:fs/promises';
import path from 'node:path';
import { promisify } from 'node:util';

const execFileAsync = promisify(execFile);
const credentialTarget = 'gemini:antigravity';

export function antigravityLoginFiles(home) {
  return [path.join(home, '.gemini', 'antigravity-cli', 'antigravity-oauth-token'),
    path.join(home, '.config', 'antigravity', 'plugin-secrets.json')];
}

export async function hasAntigravityWindowsSignIn({ platform = process.platform, run = execFileAsync } = {}) {
  if (platform !== 'win32') return false;
  const cmdkey = path.win32.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'cmdkey.exe');
  try {
    const { stdout } = await run(cmdkey, [`/list:${credentialTarget}`], {
      windowsHide: true, timeout: 3000, maxBuffer: 16 * 1024,
    });
    // The field label is localized. The credential target is stable and carries no secret.
    return /^[ \t]+[^:\r\n：]+[:：][ \t]*gemini:antigravity[ \t]*$/im.test(stdout);
  } catch {
    return false;
  }
}

export async function antigravityLoginFilesSnapshot(home) {
  const files = await Promise.all(antigravityLoginFiles(home).map(async file => {
    const info = await stat(file).catch(() => null);
    return { file, exists: Boolean(info?.isFile() && info.size > 0), mtimeMs: info?.mtimeMs ?? 0, size: info?.size ?? 0 };
  }));
  return { source: await antigravityGoogleSignInSource(home), files };
}

export async function antigravityGoogleSignInSource(home) {
  const files = await Promise.all(antigravityLoginFiles(home).map(file => stat(file).catch(() => null)));
  if (files.some(info => info?.isFile() && info.size > 0)) return 'profile';
  if (!(await stat(home).catch(() => null))?.isDirectory()) return null;
  return await hasAntigravityWindowsSignIn() ? 'windows_credential_manager' : null;
}
