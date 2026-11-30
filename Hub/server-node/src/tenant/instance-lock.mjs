import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { formatUtcTimestamp } from '../contracts/json.mjs';
import { TenantRuntimeError, ensureLockDirectory } from './data-directory.mjs';

export const INSTANCE_LOCK_FILE = 'server-instance.lock';

/**
 * In-process registry of held lock paths (`Map<resolvedLockPath, record>`).
 * Entries are removed ONLY once the underlying OS holder process is confirmed exited.
 */
const activeProcessLocks = new Map();

function isProcessExited(proc) {
  return proc.exitCode !== null || proc.signalCode !== null;
}

/**
 * Acquire and hold a genuine OS-enforced exclusive instance lock (`server-instance.lock`)
 * for the entire active lifetime of a gateway, tenant worker, or offline storage maintenance
 * session (mirroring `new FileStream(..., FileShare.None)` in `Program.cs:44`).
 *
 * Lifecycle invariants:
 * - Exposes `signal` (`AbortSignal`), `holderPid`, `assertHeld()`, `getLossError()`, and `onLost`
 *   so any unexpected exit of the OS lock-holder process immediately cancels active work and
 *   causes subsequent writes to fail closed (`409 INSTANCE_LOCK_LOST`).
 * - `release()` confirms the OS lock holder actually terminated before completing and clearing
 *   in-process ownership; if termination fails within deadline, `release()` throws
 *   `503 LOCK_RELEASE_FAILED` rather than silently reporting success.
 * - Never unlinks `server-instance.lock` on normal release, unexpected loss, or error cleanup,
 *   avoiding Unix inode races.
 *
 * @param {string} dataDirectory
 * @param {{
 *   role?: 'gateway' | 'tenant-worker' | 'maintenance',
 *   tenantId?: string | null,
 *   acquireTimeoutMs?: number,
 *   releaseTimeoutMs?: number,
 *   onLost?: (error: TenantRuntimeError) => void,
 *   _spawnHolder?: (lockPath: string, timeoutMs: number) => Promise<{ process: import('node:child_process').ChildProcess, mechanism: string }>,
 * }} [options]
 * @returns {Promise<{
 *   lockPath: string,
 *   mechanism: string,
 *   holderPid: number | null,
 *   signal: AbortSignal,
 *   metadata: { pid: number, role: string, tenant_id: string | null, acquired_at: string },
 *   isHeld: () => boolean,
 *   getLossError: () => TenantRuntimeError | null,
 *   assertHeld: () => void,
 *   release: () => Promise<void>,
 * }>}
 */
export async function acquireInstanceLock(dataDirectory, options = {}) {
  const resolvedDir = ensureLockDirectory(dataDirectory);
  const lockPath = path.join(resolvedDir, INSTANCE_LOCK_FILE);
  const role = options.role ?? 'gateway';
  const tenantId = options.tenantId ?? null;
  const acquireTimeoutMs = options.acquireTimeoutMs ?? 5000;
  const releaseTimeoutMs = options.releaseTimeoutMs ?? 2000;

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
      'Another active server or maintenance session already owns or is tearing down this instance directory.',
    );
  }

  // Ensure the lock file exists with private mode without truncating or unlinking an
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

  const reservation = { pending: true };
  activeProcessLocks.set(lockPath, reservation);

  let holder = null;
  try {
    holder = options._spawnHolder
      ? await options._spawnHolder(lockPath, acquireTimeoutMs)
      : process.platform === 'win32'
        ? await spawnWindowsLockHolder(lockPath, acquireTimeoutMs)
        : await spawnPosixFlockHolder(lockPath, acquireTimeoutMs);

    try {
      const fd = fs.openSync(lockPath, fs.constants.O_WRONLY | fs.constants.O_TRUNC, 0o600);
      try {
        fs.writeFileSync(fd, JSON.stringify(metadata) + '\n', 'utf8');
      } finally {
        fs.closeSync(fd);
      }
    } catch {
      // Exclusivity relies strictly on the OS kernel lock descriptor, never file contents.
    }

    const lossController = new AbortController();
    let releasing = false;
    let released = false;
    let releasePromise = null;
    let releaseError = null;
    let lostError = null;

    const clearReservationIfExited = () => {
      if (isProcessExited(holder.process) && activeProcessLocks.get(lockPath) === reservation) {
        activeProcessLocks.delete(lockPath);
      }
    };

    const recordUnexpectedLoss = (code, signal) => {
      clearReservationIfExited();
      if (releasing || released || lostError !== null) return;
      lostError = new TenantRuntimeError(
        409,
        'INSTANCE_LOCK_LOST',
        `Exclusive instance lock at ${lockPath} was lost unexpectedly (holder exited code=${code ?? 'null'}, signal=${signal ?? 'null'}).`,
      );
      if (!lossController.signal.aborted) {
        lossController.abort(lostError);
      }
      if (typeof options.onLost === 'function') {
        try {
          options.onLost(lostError);
        } catch {
          // Do not mask lock loss state if user listener throws.
        }
      }
    };

    const exitPromise = new Promise((resolve) => {
      if (isProcessExited(holder.process)) {
        clearReservationIfExited();
        resolve({ code: holder.process.exitCode, signal: holder.process.signalCode });
        return;
      }
      holder.process.once('exit', (code, signal) => {
        recordUnexpectedLoss(code, signal);
      });
      holder.process.once('close', (code, signal) => {
        recordUnexpectedLoss(code, signal);
        resolve({ code, signal });
      });
    });

    const isHeld = () =>
      !releasing &&
      !released &&
      lostError === null &&
      !isProcessExited(holder.process);

    const assertHeld = () => {
      if (isProcessExited(holder.process)) {
        recordUnexpectedLoss(holder.process.exitCode, holder.process.signalCode);
      }
      if (lostError) {
        throw lostError;
      }
      if (releasing || released) {
        throw new TenantRuntimeError(
          409,
          'INSTANCE_LOCK_RELEASED',
          `Instance lock at ${lockPath} has already been released.`,
        );
      }
    };

    const performRelease = async () => {
      // Check synchronously whether holder already died unexpectedly before release began.
      if (isProcessExited(holder.process) && !releasing && !released) {
        recordUnexpectedLoss(holder.process.exitCode, holder.process.signalCode);
      }

      releasing = true;

      if (!isProcessExited(holder.process)) {
        try {
          if (holder.process.stdin && !holder.process.stdin.destroyed) {
            holder.process.stdin.end();
          }
        } catch {
          // Ignore broken pipe if child exited concurrently.
        }

        const stoppedGracefully = await waitWithTimeout(exitPromise, releaseTimeoutMs);
        if (!stoppedGracefully && !isProcessExited(holder.process)) {
          try {
            holder.process.kill('SIGKILL');
          } catch {
            // Ignore race if child exited concurrently.
          }
          await waitWithTimeout(exitPromise, releaseTimeoutMs);
        }
      }

      if (!isProcessExited(holder.process)) {
        // Never clear activeProcessLocks or report success while the OS holder is still alive.
        void exitPromise.then(() => {
          clearReservationIfExited();
        });
        releaseError = new TenantRuntimeError(
          503,
          'LOCK_RELEASE_FAILED',
          `Timed out waiting for instance lock holder at ${lockPath} to exit and release OS lock.`,
        );
        throw releaseError;
      }

      await exitPromise;
      clearReservationIfExited();
      released = true;

      if (lostError) {
        throw lostError;
      }
    };

    const release = () => {
      if (!releasePromise) {
        releasePromise = performRelease();
      }
      return releasePromise;
    };

    reservation.pending = false;
    return Object.freeze({
      lockPath,
      mechanism: holder.mechanism,
      holderPid: holder.process.pid ?? null,
      signal: lossController.signal,
      metadata,
      isHeld,
      getLossError: () => lostError,
      assertHeld,
      release,
    });
  } catch (error) {
    if (!holder || isProcessExited(holder.process)) {
      if (activeProcessLocks.get(lockPath) === reservation) {
        activeProcessLocks.delete(lockPath);
      }
    }
    throw error;
  }
}

/**
 * Run an exclusive operation (such as offline storage restore or maintenance) while genuinely
 * holding `server-instance.lock` for the full duration.
 *
 * Completion semantics:
 * - If the lock holder exits unexpectedly mid-operation, `lock.signal` aborts immediately and
 *   `withInstanceLock` rejects with `409 INSTANCE_LOCK_LOST` even if `fn` otherwise finished.
 * - If `release()` cannot confirm OS lock release, `withInstanceLock` rejects with
 *   `503 LOCK_RELEASE_FAILED` rather than silently succeeding.
 *
 * @template T
 * @param {string} dataDirectory
 * @param {Parameters<typeof acquireInstanceLock>[1]} options
 * @param {(lock: Awaited<ReturnType<typeof acquireInstanceLock>>) => Promise<T> | T} fn
 * @returns {Promise<T>}
 */
export async function withInstanceLock(dataDirectory, options, fn) {
  const lock = await acquireInstanceLock(dataDirectory, options);
  let primaryError = null;
  let result;
  try {
    result = await fn(lock);
    lock.assertHeld();
  } catch (error) {
    primaryError = error;
  }

  let releaseError = null;
  try {
    await lock.release();
  } catch (error) {
    releaseError = error;
  }

  if (primaryError !== null) {
    if (releaseError !== null && releaseError !== primaryError && primaryError !== lock.getLossError()) {
      throw new TenantRuntimeError(
        releaseError.statusCode ?? 503,
        releaseError.code ?? 'LOCK_RELEASE_FAILED',
        `Operation failed (${primaryError.message}) and instance lock cleanup reported ${releaseError.code ?? 'error'}: ${releaseError.message}`,
        { cause: new AggregateError([primaryError, releaseError], releaseError.message) },
      );
    }
    throw primaryError;
  }

  if (releaseError !== null) {
    throw releaseError;
  }

  return result;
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
      if (!isProcessExited(child)) {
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
