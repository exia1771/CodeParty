import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { formatUtcTimestamp } from '../contracts/json.mjs';
import { TenantRuntimeError, ensurePrivateDirectory } from './data-directory.mjs';

export const INSTANCE_LOCK_FILE = 'server-instance.lock';

/**
 * In-process registry of actively held lock paths (`Map<resolvedLockPath, releaseRecord>`)
 * so duplicate acquisitions inside the same Node process reject immediately alongside the
 * kernel-level cross-process exclusive file lock.
 */
const activeProcessLocks = new Map();

/**
 * Acquire and hold a genuine OS-enforced exclusive instance lock (`server-instance.lock`)
 * for the entire active lifetime of a gateway, tenant worker, or offline storage maintenance
 * session (mirroring `new FileStream(..., FileShare.None)` in `Program.cs:44`).
 *
 * Unlike liveness or PID probes, this returns a live handle whose underlying OS lock descriptor
 * remains locked until `release()` completes or the owning OS process terminates (at which
 * point stdin pipe EOF / OS handle closure forces kernel release automatically).
 *
 * Note: the lock file is intentionally never unlinked during release to avoid Unix inode races.
 *
 * @param {string} dataDirectory
 * @param {{
 *   role?: 'gateway' | 'tenant-worker' | 'maintenance',
 *   tenantId?: string | null,
 *   acquireTimeoutMs?: number,
 * }} [options]
 * @returns {Promise<{
 *   lockPath: string,
 *   mechanism: string,
 *   metadata: { pid: number, role: string, tenant_id: string | null, acquired_at: string },
 *   isHeld: () => boolean,
 *   release: () => Promise<void>,
 * }>}
 */
export async function acquireInstanceLock(dataDirectory, options = {}) {
  const resolvedDir = ensurePrivateDirectory(dataDirectory);
  const lockPath = path.join(resolvedDir, INSTANCE_LOCK_FILE);
  const role = options.role ?? 'gateway';
  const tenantId = options.tenantId ?? null;
  const acquireTimeoutMs = options.acquireTimeoutMs ?? 5000;

  let existingStat = null;
  try {
    existingStat = fs.lstatSync(lockPath);
  } catch (error) {
    if (error?.code !== 'ENOENT') throw error;
  }
  if (existingStat && (existingStat.isSymbolicLink() || !existingStat.isFile())) {
    throw new TenantRuntimeError(
      409,
      'INSTANCE_LOCKED',
      `Invalid instance lock path (symlink or non-file): ${lockPath}`,
    );
  }

  if (activeProcessLocks.has(lockPath)) {
    throw new TenantRuntimeError(
      409,
      'INSTANCE_LOCKED',
      'Another active server or maintenance session already owns this instance directory.',
    );
  }

  // Ensure the lock file exists with private permissions without truncating or unlinking an
  // existing inode that another active process may currently hold.
  if (!existingStat) {
    try {
      const fd = fs.openSync(
        lockPath,
        fs.constants.O_RDWR | fs.constants.O_CREAT | fs.constants.O_EXCL,
        0o600,
      );
      fs.closeSync(fd);
    } catch (error) {
      if (error?.code !== 'EEXIST') throw error;
    }
  }

  const metadata = Object.freeze({
    pid: process.pid,
    role,
    tenant_id: tenantId,
    acquired_at: formatUtcTimestamp(Date.now()),
  });

  // Reserve in-process entry eagerly across the async lock spawn so two same-process callers
  // cannot race before the OS lock holder finishes startup.
  const reservation = { pending: true };
  activeProcessLocks.set(lockPath, reservation);

  let holder = null;
  try {
    holder = process.platform === 'win32'
      ? await spawnWindowsLockHolder(lockPath, acquireTimeoutMs)
      : await spawnPosixFlockHolder(lockPath, acquireTimeoutMs);

    // Safe to update non-sensitive lock metadata only AFTER OS exclusive lock is held.
    try {
      const fd = fs.openSync(lockPath, fs.constants.O_WRONLY | fs.constants.O_TRUNC, 0o600);
      try {
        fs.writeFileSync(fd, JSON.stringify(metadata) + '\n', 'utf8');
      } finally {
        fs.closeSync(fd);
      }
    } catch {
      // Lock exclusivity rests strictly on the OS kernel lock descriptor, not file bytes.
    }

    let released = false;
    const exitPromise = new Promise((resolve) => {
      if (holder.process.exitCode !== null || holder.process.signalCode !== null) {
        resolve();
        return;
      }
      holder.process.once('close', () => resolve());
    });

    const release = async () => {
      if (released) {
        await exitPromise;
        return;
      }
      released = true;
      try {
        try {
          if (holder.process.stdin && !holder.process.stdin.destroyed) {
            holder.process.stdin.end();
          }
        } catch {
          // Ignore broken pipe if child already terminated.
        }

        const exitedCleanly = await waitWithTimeout(exitPromise, 2000);
        if (!exitedCleanly && holder.process.exitCode === null) {
          try {
            holder.process.kill('SIGKILL');
          } catch {
            // Ignore race if child already exited.
          }
          await waitWithTimeout(exitPromise, 2000);
        }
      } finally {
        if (activeProcessLocks.get(lockPath) === reservation) {
          activeProcessLocks.delete(lockPath);
        }
      }
    };

    holder.process.once('exit', () => {
      if (activeProcessLocks.get(lockPath) === reservation) {
        activeProcessLocks.delete(lockPath);
      }
    });

    const lockHandle = Object.freeze({
      lockPath,
      mechanism: holder.mechanism,
      metadata,
      isHeld: () => !released && holder.process.exitCode === null && holder.process.signalCode === null,
      release,
    });
    reservation.pending = false;
    return lockHandle;
  } catch (error) {
    if (activeProcessLocks.get(lockPath) === reservation) {
      activeProcessLocks.delete(lockPath);
    }
    throw error;
  }
}

/**
 * Run an asynchronous exclusive operation (such as future offline storage restore or maintenance)
 * while genuinely holding `server-instance.lock` for the full operation duration.
 *
 * @template T
 * @param {string} dataDirectory
 * @param {{ role?: 'gateway' | 'tenant-worker' | 'maintenance', tenantId?: string | null, acquireTimeoutMs?: number }} options
 * @param {(lock: Awaited<ReturnType<typeof acquireInstanceLock>>) => Promise<T> | T} fn
 * @returns {Promise<T>}
 */
export async function withInstanceLock(dataDirectory, options, fn) {
  const lock = await acquireInstanceLock(dataDirectory, options);
  try {
    return await fn(lock);
  } finally {
    await lock.release();
  }
}

function spawnPosixFlockHolder(lockPath, timeoutMs) {
  // `-n` (non-blocking fail immediately if locked) + `-F` (--no-fork execs `sh` directly so only
  // ONE process holds the locked descriptor and exits immediately when parent's stdin closes).
  const script = 'printf "LOCKED\\n"; IFS= read -r _ || true';
  const child = spawn('flock', ['-nF', lockPath, 'sh', '-c', script], {
    stdio: ['pipe', 'pipe', 'pipe'],
  });
  return awaitLockHolderReady(child, 'posix-flock-nofork', lockPath, timeoutMs);
}

function spawnWindowsLockHolder(lockPath, timeoutMs) {
  // Structural parity with FileStream(..., FileShare.None); unverified on Linux host until Windows CI.
  const psScript = [
    '$ErrorActionPreference = "Stop"',
    '$fs = [System.IO.File]::Open($env:HH_LOCK_PATH, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)',
    'try {',
    '  [Console]::Out.WriteLine("LOCKED")',
    '  [Console]::Out.Flush()',
    '  while ([Console]::In.Read() -ge 0) { }',
    '} finally {',
    '  $fs.Dispose()',
    '}',
  ].join('; ');

  const child = spawn(
    'powershell.exe',
    ['-NoProfile', '-NonInteractive', '-Command', psScript],
    {
      stdio: ['pipe', 'pipe', 'pipe'],
      windowsHide: true,
      env: {
        ...process.env,
        HH_LOCK_PATH: lockPath,
      },
    },
  );
  return awaitLockHolderReady(child, 'win32-powershell-fileshare-none', lockPath, timeoutMs);
}

function awaitLockHolderReady(child, mechanism, lockPath, timeoutMs) {
  return new Promise((resolve, reject) => {
    let settled = false;
    let stdoutBuf = '';
    let stderrBuf = '';

    const timer = setTimeout(() => {
      if (settled) return;
      settled = true;
      cleanupFailedHolder();
      reject(new TenantRuntimeError(
        503,
        'INSTANCE_LOCK_TIMEOUT',
        `Timed out waiting to acquire exclusive instance lock at ${lockPath}.`,
      ));
    }, timeoutMs);

    function cleanupFailedHolder() {
      clearTimeout(timer);
      try {
        if (child.stdin && !child.stdin.destroyed) child.stdin.end();
      } catch {
        // Ignore cleanup failure.
      }
      if (child.exitCode === null) {
        try {
          child.kill('SIGKILL');
        } catch {
          // Ignore kill failure.
        }
      }
    }

    child.once('error', (error) => {
      if (settled) return;
      settled = true;
      cleanupFailedHolder();
      reject(new TenantRuntimeError(
        503,
        'LOCK_BACKEND_UNAVAILABLE',
        `Unable to acquire OS instance lock via ${mechanism}: ${error.code ?? error.message}`,
        { cause: error },
      ));
    });

    child.stdout.on('data', (chunk) => {
      if (settled) return;
      stdoutBuf += chunk.toString('utf8');
      if (stdoutBuf.includes('LOCKED\n') || stdoutBuf.includes('LOCKED\r\n')) {
        settled = true;
        clearTimeout(timer);
        resolve({ process: child, mechanism });
      }
    });

    child.stderr.on('data', (chunk) => {
      if (stderrBuf.length < 512) {
        stderrBuf += chunk.toString('utf8');
      }
    });

    child.once('exit', (code) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      reject(new TenantRuntimeError(
        409,
        'INSTANCE_LOCKED',
        `Instance lock at ${lockPath} is held by another active process (exit=${code}).`,
      ));
    });
  });
}

function waitWithTimeout(promise, ms) {
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve(false), ms);
    promise.then(() => {
      clearTimeout(timer);
      resolve(true);
    }, () => {
      clearTimeout(timer);
      resolve(true);
    });
  });
}
