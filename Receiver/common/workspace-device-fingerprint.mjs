import { execFile } from 'node:child_process';
import { createHash } from 'node:crypto';
import { promisify } from 'node:util';
import { Worker } from 'node:worker_threads';

const execFileAsync = promisify(execFile);
const workerEnvironment = ['PATH', 'SystemRoot', 'WINDIR', 'TEMP', 'TMP'];

export async function readWindowsDeviceFingerprint({ exec = execFileAsync, signal } = {}) {
  try {
    const result = await exec('reg.exe', ['query', 'HKLM\\SOFTWARE\\Microsoft\\Cryptography', '/v', 'MachineGuid'],
      { timeout: 5000, windowsHide: true, signal });
    const stdout = typeof result === 'string' ? result : result?.stdout ?? '';
    const guid = /^\s*MachineGuid\s+REG_SZ\s+(\S+)\s*$/im.exec(stdout)?.[1]?.trim().toLowerCase();
    return guid ? createHash('sha256').update('harnesshub-workspace-device-v1\n' + guid).digest('hex') : null;
  } catch {
    return null;
  }
}

/** Native Windows only. Starting reg.exe in a worker keeps process creation off the Receiver event loop. */
export async function workspaceDeviceFingerprint({ platform = process.platform, exec, signal } = {}) {
  if (platform !== 'win32' || signal?.aborted) return null;
  if (exec) return readWindowsDeviceFingerprint({ exec, signal });
  if (process.platform !== 'win32') return null;
  // A worker without inherited launch flags must not change Node's process permissions.
  if (process.permission) return readWindowsDeviceFingerprint({ signal });

  let worker;
  try {
    // Keep Receiver credentials and Node preload options out of the helper.
    const env = Object.fromEntries(workerEnvironment
      .filter(name => process.env[name] !== undefined)
      .map(name => [name, process.env[name]]));
    worker = new Worker(new URL('./workspace-device-fingerprint-worker.mjs', import.meta.url), { env, execArgv: [] });
  } catch {
    return null;
  }

  return new Promise(resolve => {
    let digest = null;
    const abort = () => worker.postMessage('abort');
    worker.once('message', value => { digest = value; });
    worker.once('error', () => { digest = null; });
    worker.once('exit', code => {
      signal?.removeEventListener('abort', abort);
      resolve(code === 0 && !signal?.aborted ? digest : null);
    });
    signal?.addEventListener('abort', abort, { once: true });
    if (signal?.aborted) abort();
  });
}
