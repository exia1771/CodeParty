import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { TenantRuntimeError } from './errors.mjs';
import {
  defaultPowerShellSpawner,
  defaultPowerShellSyncRunner,
  sanitizePowerShellErrorCategory,
} from './process-tree.mjs';
import { encodePowerShellUtf16Base64, resolveWindowsPowerShellExecutable } from './windows-security.mjs';

export const WINDOWS_STOP_EVENT_PREFIX = 'Local\\HarnessHub.Server.Stop.';
const DEFAULT_STOP_SIGNAL_TIMEOUT_MS = 15_000;
const STOP_SCRIPT_CACHE = new Map();

/**
 * Normalize a data directory string matching .NET `Path.GetFullPath(directory)` rules
 * for `ServerStopSignal.Name`: Windows paths resolve separators/relative segments cleanly and
 * preserve an explicit trailing directory backslash when supplied (except `.` / `..` segments).
 * @param {string} directory
 * @param {NodeJS.Platform} [platform]
 * @returns {string}
 */
export function normalizeStopSignalDirectory(directory, platform = process.platform) {
  if (typeof directory !== 'string' || directory.trim().length === 0) {
    throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'A valid data directory path is required.');
  }
  const trimmed = directory.trim();
  const isWin = platform === 'win32' || /^[A-Za-z]:[\\/]|^\\\\/.test(trimmed);
  if (!isWin) {
    return path.resolve(trimmed);
  }

  const resolved = path.win32.resolve(trimmed);
  const hadExplicitTrailingSep = /[\\/]+$/.test(trimmed) && !/[\\/]\.\.?[\\/]*$/.test(trimmed);
  if (hadExplicitTrailingSep && !resolved.endsWith('\\')) {
    return `${resolved}\\`;
  }
  return resolved;
}

/**
 * Compute exact Windows named kernel `EventWaitHandle` name matching `ServerStopSignal.cs:39-40`:
 * `Local\HarnessHub.Server.Stop.` + lowercase 24-hex SHA-256 of `Path.GetFullPath(directory).ToUpperInvariant()`.
 * @param {string} directory
 * @param {{ platform?: NodeJS.Platform }} [options]
 * @returns {string}
 */
export function formatWindowsStopEventName(directory, options = {}) {
  const fullPath = normalizeStopSignalDirectory(directory, options.platform ?? 'win32');
  const digest = crypto
    .createHash('sha256')
    .update(fullPath.toUpperCase(), 'utf8')
    .digest('hex')
    .slice(0, 24);
  return `${WINDOWS_STOP_EVENT_PREFIX}${digest}`;
}

/**
 * Build static, secret-free PowerShell script implementing C# `ServerStopSignal.cs`:
 * - `'listen'`: creates/waits on `EventWaitHandle(false, AutoReset, HH_STOP_EVENT_NAME)` AND parent stdin EOF
 *   without Runspace thread callbacks (works natively on Windows PowerShell 5.1 / .NET 4.8 and PS 7+).
 * - `'signal'`: opens existing `EventWaitHandle` via `OpenExisting` and calls `.Set()`, exiting `2` when absent.
 * @param {'listen' | 'signal'} operation
 * @returns {string}
 */
export function buildWindowsStopSignalScript(operation) {
  if (operation === 'listen') {
    return [
      "$ProgressPreference = 'SilentlyContinue'",
      "$ErrorActionPreference = 'Stop'",
      '$name = $env:HH_STOP_EVENT_NAME',
      'if ([string]::IsNullOrWhiteSpace($name)) { throw "WINSTOP_INVALID_NAME: Event name is required." }',
      "$requireExclusive = $env:HH_STOP_REQUIRE_EXCLUSIVE -eq '1'",
      '$createdNew = $false',
      '$ev = New-Object System.Threading.EventWaitHandle($false, [System.Threading.EventResetMode]::AutoReset, $name, [ref]$createdNew)',
      'try {',
      '  if ($requireExclusive -and (-not $createdNew)) {',
      '    throw "WINSTOP_ALREADY_OWNED: A stop signal listener already exists for this data directory."',
      '  }',
      '  $inStream = [Console]::OpenStandardInput()',
      '  $buf = New-Object byte[] 16',
      '  $ar = $inStream.BeginRead($buf, 0, $buf.Length, $null, $null)',
      '  [Console]::Out.WriteLine("READY")',
      '  [Console]::Out.Flush()',
      '  while (-not $ar.IsCompleted) {',
      '    $waitIdx = [System.Threading.WaitHandle]::WaitAny([System.Threading.WaitHandle[]]@($ev, $ar.AsyncWaitHandle), 5000)',
      '    if ($waitIdx -eq 0) {',
      '      [Console]::Out.WriteLine("SIGNALED")',
      '      [Console]::Out.Flush()',
      '      exit 0',
      '    }',
      '    if ($waitIdx -eq 1 -or $ar.IsCompleted) {',
      '      break',
      '    }',
      '  }',
      '  [Console]::Out.WriteLine("CLOSED")',
      '  [Console]::Out.Flush()',
      '  exit 0',
      '} finally {',
      '  if ($null -ne $ev) { $ev.Dispose() }',
      '}',
    ].join('\n');
  }

  if (operation === 'signal') {
    return [
      "$ProgressPreference = 'SilentlyContinue'",
      "$ErrorActionPreference = 'Stop'",
      '$name = $env:HH_STOP_EVENT_NAME',
      'if ([string]::IsNullOrWhiteSpace($name)) { throw "WINSTOP_INVALID_NAME: Event name is required." }',
      'try {',
      '  $ev = [System.Threading.EventWaitHandle]::OpenExisting($name)',
      '  try {',
      '    [void]$ev.Set()',
      '  } finally {',
      '    $ev.Dispose()',
      '  }',
      '  [Console]::Out.WriteLine("SIGNALED")',
      '  [Console]::Out.Flush()',
      '  exit 0',
      '} catch {',
      '  if ($_.Exception -is [System.Threading.WaitHandleCannotBeOpenedException] -or $_.Exception.InnerException -is [System.Threading.WaitHandleCannotBeOpenedException]) {',
      '    [Console]::Error.WriteLine("WINSTOP_NOT_FOUND")',
      '    exit 2',
      '  }',
      '  throw',
      '}',
    ].join('\n');
  }

  throw new Error(`Unsupported Windows stop signal operation: ${operation}`);
}

function getEncodedStopScript(operation) {
  let encoded = STOP_SCRIPT_CACHE.get(operation);
  if (!encoded) {
    encoded = encodePowerShellUtf16Base64(buildWindowsStopSignalScript(operation));
    STOP_SCRIPT_CACHE.set(operation, encoded);
  }
  return encoded;
}

/**
 * Send a graceful stop signal to a same-logon-session server owning `dataDirectory` on Windows,
 * matching `ServerStopSignal.RequestStop` and `Stop-Server.ps1` / `Update-Server.ps1`.
 * Throws `501 PLATFORM_NOT_SUPPORTED` on POSIX (`Use the platform service manager or SIGTERM.`).
 * Never contacts Windows SCM or terminates installed system services.
 *
 * @param {string} dataDirectory
 * @param {{
 *   platform?: NodeJS.Platform,
 *   windowsOptions?: {
 *     runner?: (exe: string, args: string[], opts: { env: NodeJS.ProcessEnv, timeoutMs: number }) => string,
 *     env?: NodeJS.ProcessEnv,
 *     existsSync?: (p: string) => boolean,
 *     timeoutMs?: number,
 *   },
 * }} [options]
 * @returns {{ ok: boolean, signaled: boolean, exitCode: number, eventName: string, code?: string, message?: string }}
 */
export function requestServerStop(dataDirectory, options = {}) {
  const platform = options.platform ?? process.platform;
  if (platform !== 'win32') {
    throw new TenantRuntimeError(
      501,
      'PLATFORM_NOT_SUPPORTED',
      'Use the platform service manager or SIGTERM.',
    );
  }

  const eventName = formatWindowsStopEventName(dataDirectory, { platform: 'win32' });
  const winOpts = options.windowsOptions ?? {};
  const baseEnv = winOpts.env ?? process.env;
  const existsFn = winOpts.existsSync ?? fs.existsSync;
  const runner = winOpts.runner ?? defaultPowerShellSyncRunner;
  const timeoutMs = winOpts.timeoutMs ?? DEFAULT_STOP_SIGNAL_TIMEOUT_MS;

  const exe = resolveWindowsPowerShellExecutable(baseEnv, existsFn);
  const args = [
    '-NoProfile',
    '-NonInteractive',
    '-NoLogo',
    '-ExecutionPolicy',
    'Bypass',
    '-EncodedCommand',
    getEncodedStopScript('signal'),
  ];

  let stdout;
  try {
    stdout = runner(exe, args, {
      timeoutMs,
      env: {
        ...baseEnv,
        HH_STOP_EVENT_NAME: eventName,
      },
    });
  } catch (error) {
    const category = sanitizePowerShellErrorCategory(error);
    if (error?.status === 2 || category === 'WINSTOP_NOT_FOUND') {
      return {
        ok: false,
        signaled: false,
        exitCode: 2,
        code: 'STOP_SIGNAL_NOT_FOUND',
        eventName,
        message: 'No server in this logon session owns that data directory. Installed Windows services must be stopped through the service manager.',
      };
    }
    throw new TenantRuntimeError(
      500,
      'STOP_SIGNAL_FAILED',
      `Failed to deliver Windows stop signal (${category}).`,
    );
  }

  if (typeof stdout !== 'string' || !stdout.includes('SIGNALED')) {
    throw new TenantRuntimeError(
      500,
      'STOP_SIGNAL_FAILED',
      'Windows stop signal helper exited without confirming delivery.',
    );
  }

  return {
    ok: true,
    signaled: true,
    exitCode: 0,
    eventName,
  };
}

/**
 * Create a scoped graceful-shutdown signal listener mirroring `ServerStopSignal.cs`:
 * - Windows (`win32`): listens on `Local\HarnessHub.Server.Stop.<24hex>` via PowerShell `.NET EventWaitHandle`.
 * - POSIX: listens for `SIGTERM` / `SIGINT` on the target signal emitter (or `process`) cleanly.
 *
 * Scoped strictly to caller callbacks (`onStop`); never signals SCM or other processes.
 *
 * @param {string} dataDirectory
 * @param {{
 *   platform?: NodeJS.Platform,
 *   onStop?: (reason: string) => Promise<void> | void,
 *   onError?: (error: Error) => void,
 *   watchPosixSignals?: boolean,
 *   processObj?: EventEmitter,
 *   windowsOptions?: {
 *     spawner?: (exe: string, args: string[], opts: { env: NodeJS.ProcessEnv }) => import('node:child_process').ChildProcess,
 *     env?: NodeJS.ProcessEnv,
 *     existsSync?: (p: string) => boolean,
 *     readyTimeoutMs?: number,
 *     stopTimeoutMs?: number,
 *     requireExclusive?: boolean,
 *   },
 * }} [options]
 */
export function createServerStopSignal(dataDirectory, options = {}) {
  const platform = options.platform ?? process.platform;
  const resolvedDir = normalizeStopSignalDirectory(dataDirectory, platform);
  const eventName = formatWindowsStopEventName(resolvedDir, { platform: 'win32' });
  const mode = platform === 'win32' ? 'windows-named-event' : 'posix-signal';

  let running = false;
  let signaled = false;
  let signalReason = null;
  let childProc = null;
  let childExitPromise = null;
  let posixCleanup = null;

  const fireStop = (reason) => {
    if (signaled) return;
    signaled = true;
    signalReason = reason;
    if (typeof options.onStop === 'function') {
      Promise.resolve()
        .then(() => options.onStop(reason))
        .catch((error) => {
          if (typeof options.onError === 'function') {
            options.onError(error);
          }
        });
    }
  };

  async function start() {
    if (running) return;
    signaled = false;
    signalReason = null;

    if (platform !== 'win32') {
      const watchPosix = options.watchPosixSignals ?? true;
      const emitter = options.processObj ?? process;
      if (watchPosix && emitter && typeof emitter.on === 'function') {
        const onSigTerm = () => fireStop('SIGTERM');
        const onSigInt = () => fireStop('SIGINT');
        emitter.on('SIGTERM', onSigTerm);
        emitter.on('SIGINT', onSigInt);
        posixCleanup = () => {
          emitter.off('SIGTERM', onSigTerm);
          emitter.off('SIGINT', onSigInt);
          posixCleanup = null;
        };
      }
      running = true;
      return;
    }

    const winOpts = options.windowsOptions ?? {};
    const baseEnv = winOpts.env ?? process.env;
    const existsFn = winOpts.existsSync ?? fs.existsSync;
    const spawner = winOpts.spawner ?? defaultPowerShellSpawner;
    const readyTimeoutMs = winOpts.readyTimeoutMs ?? DEFAULT_STOP_SIGNAL_TIMEOUT_MS;
    const exe = resolveWindowsPowerShellExecutable(baseEnv, existsFn);
    const args = [
      '-NoProfile',
      '-NonInteractive',
      '-NoLogo',
      '-ExecutionPolicy',
      'Bypass',
      '-EncodedCommand',
      getEncodedStopScript('listen'),
    ];

    const child = spawner(exe, args, {
      env: {
        ...baseEnv,
        HH_STOP_EVENT_NAME: eventName,
        HH_STOP_REQUIRE_EXCLUSIVE: winOpts.requireExclusive ? '1' : '0',
      },
    });
    childProc = child;

    await new Promise((resolve, reject) => {
      let settled = false;
      let stdoutBuf = '';
      let stderrBuf = '';

      const timer = setTimeout(() => {
        if (settled) return;
        settled = true;
        cleanupStartChild();
        reject(new TenantRuntimeError(500, 'STOP_SIGNAL_FAILED', 'Timed out starting Windows stop signal listener.'));
      }, readyTimeoutMs);

      function cleanupStartChild() {
        clearTimeout(timer);
        try {
          if (child.stdin && !child.stdin.destroyed) child.stdin.end();
        } catch {
          // Ignore broken pipe.
        }
        if (child.exitCode === null && child.signalCode === null) {
          try {
            child.kill('SIGKILL');
          } catch {
            // Ignore kill race.
          }
        }
        childProc = null;
      }

      childExitPromise = new Promise((resolveExit) => {
        child.once('close', (code, sig) => {
          running = false;
          if (!settled) {
            settled = true;
            clearTimeout(timer);
            const cat = sanitizePowerShellErrorCategory({ status: code, stderr: stderrBuf });
            childProc = null;
            reject(new TenantRuntimeError(500, 'STOP_SIGNAL_FAILED', `Windows stop signal listener failed to start (${cat}).`));
          } else if (code !== 0 && code !== null && !signaled && typeof options.onError === 'function') {
            const cat = sanitizePowerShellErrorCategory({ status: code, signal: sig, stderr: stderrBuf });
            options.onError(new TenantRuntimeError(500, 'STOP_SIGNAL_FAILED', `Windows stop signal listener exited (${cat}).`));
          }
          resolveExit();
        });
      });

      child.once('error', (error) => {
        if (settled) return;
        settled = true;
        cleanupStartChild();
        const cat = sanitizePowerShellErrorCategory(error);
        reject(new TenantRuntimeError(500, 'STOP_SIGNAL_FAILED', `Windows stop signal listener unavailable (${cat}).`));
      });

      child.stderr?.on('data', (chunk) => {
        if (stderrBuf.length < 4096) {
          stderrBuf += chunk.toString('utf8');
        }
      });

      child.stdout?.on('data', (chunk) => {
        stdoutBuf += chunk.toString('utf8');
        if (!settled && (stdoutBuf.includes('READY\n') || stdoutBuf.includes('READY\r\n'))) {
          settled = true;
          clearTimeout(timer);
          running = true;
          resolve();
        }
        if (stdoutBuf.includes('SIGNALED\n') || stdoutBuf.includes('SIGNALED\r\n')) {
          fireStop('windows-named-event');
        }
      });
    });
  }

  async function stop() {
    running = false;
    if (posixCleanup) {
      posixCleanup();
    }
    const proc = childProc;
    const exitP = childExitPromise;
    childProc = null;
    childExitPromise = null;
    if (!proc) return;

    const stopTimeoutMs = options.windowsOptions?.stopTimeoutMs ?? 5_000;
    try {
      if (proc.stdin && !proc.stdin.destroyed) {
        proc.stdin.end();
      }
    } catch {
      // Ignore concurrent exit.
    }

    if (exitP) {
      const exited = await waitTimeout(exitP, stopTimeoutMs);
      if (!exited && proc.exitCode === null && proc.signalCode === null) {
        try {
          proc.kill('SIGKILL');
        } catch {
          // Ignore kill race.
        }
        await waitTimeout(exitP, 2_000);
      }
    }
  }

  return Object.freeze({
    dataDirectory: resolvedDir,
    eventName,
    mode,
    start,
    stop,
    isRunning: () => running,
    wasSignaled: () => signaled,
    getSignalReason: () => signalReason,
  });
}

function waitTimeout(promise, ms) {
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve(false), ms);
    promise.then(
      () => {
        clearTimeout(timer);
        resolve(true);
      },
      () => {
        clearTimeout(timer);
        resolve(true);
      },
    );
  });
}
