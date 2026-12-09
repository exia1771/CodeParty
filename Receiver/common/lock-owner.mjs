import { readFile } from 'node:fs/promises';

export function isProcessAlive(pid) {
  const value = Number(pid);
  if (!Number.isSafeInteger(value) || value <= 0) return false;
  try {
    process.kill(value, 0);
    return true;
  } catch (error) {
    return error.code === 'EPERM';
  }
}

export async function isLockOwnerAlive(pid, mtimeMs) {
  if (!isProcessAlive(pid)) return false;
  if (process.platform !== 'linux') return true;

  // Linux can reuse a PID after reboot, including for processes owned by another user.
  const procStat = await readFile('/proc/stat', 'utf8').catch(() => '');
  const bootSeconds = /^btime (\d+)$/m.exec(procStat)?.[1];
  return !bootSeconds || mtimeMs >= Number(bootSeconds) * 1000;
}
