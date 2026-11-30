import { execFileSync, spawn } from 'node:child_process';
import fs from 'node:fs';
import { TenantRuntimeError } from './errors.mjs';
import { encodePowerShellUtf16Base64, resolveWindowsPowerShellExecutable } from './windows-security.mjs';

export const WORKER_INSTANCE_ENV = 'HARNESSHUB_WORKER_INSTANCE_ID';
const DEFAULT_WINPROC_TIMEOUT_MS = 15_000;
const PROC_REAP_POLL_MS = 25;
const PROC_REAP_TIMEOUT_MS = 1_500;

const SCRIPT_CACHE = new Map();

/**
 * Extract a concise, safe error category from a PowerShell child-process error.
 * Never returns raw command lines, `spawnargs`, `-EncodedCommand` Base64 payloads, or secrets.
 * @param {unknown} error
 * @returns {string}
 */
export function sanitizePowerShellErrorCategory(error) {
  if (!error || typeof error !== 'object') {
    return 'EXECUTION_FAILED';
  }
  const errCode = typeof error.code === 'string' && error.code.length > 0 ? error.code : null;
  if (errCode === 'ENOENT' || errCode === 'ETIMEDOUT' || error.killed) {
    return errCode ?? 'TIMEOUT';
  }
  const stderr = typeof error.stderr === 'string' ? error.stderr : '';
  const rawMessage = typeof error.message === 'string' ? error.message : '';
  const marker = stderr.match(/\b(WIN[A-Z0-9_]+)\b/)?.[1]
    ?? rawMessage.match(/\b(WIN[A-Z0-9_]+)\b/)?.[1];
  if (marker) {
    return marker;
  }
  const exceptionType = stderr.match(/\b([A-Za-z0-9_.]+Exception)\b/)?.[1]
    ?? (!rawMessage.includes('-EncodedCommand')
      ? rawMessage.match(/\b([A-Za-z0-9_.]+Exception)\b/)?.[1]
      : null);
  if (exceptionType) {
    return exceptionType;
  }
  if (Number.isInteger(error.status) && error.status !== 0) {
    return errCode ? `${errCode};exit=${error.status}` : `exit=${error.status}`;
  }
  return errCode ?? 'EXECUTION_FAILED';
}

function defaultPowerShellSyncRunner(executable, args, options) {
  return execFileSync(executable, args, {
    encoding: 'utf8',
    timeout: options.timeoutMs,
    windowsHide: true,
    shell: false,
    input: options.input,
    env: options.env,
    stdio: ['pipe', 'pipe', 'pipe'],
  });
}

function defaultPowerShellSpawner(executable, args, options) {
  return spawn(executable, args, {
    stdio: ['pipe', 'pipe', 'pipe'],
    windowsHide: true,
    shell: false,
    env: options.env,
  });
}

/**
 * Parse a Linux `/proc/<pid>/stat` line safely, accounting for spaces/parentheses inside `comm`.
 * Field offsets after the final `')'`: `[0]=state`, `[1]=ppid`, `[2]=pgrp`, `[19]=starttime`.
 * @param {string} raw
 * @returns {{ pid: number, state: string, ppid: number, pgid: number, startTimeTicks: string } | null}
 */
export function parseLinuxProcStat(raw) {
  if (typeof raw !== 'string') return null;
  const openIdx = raw.indexOf('(');
  const closeIdx = raw.lastIndexOf(')');
  if (openIdx <= 0 || closeIdx <= openIdx) return null;

  const pid = Number(raw.slice(0, openIdx).trim());
  const tail = raw.slice(closeIdx + 1).trim().split(/\s+/);
  if (!Number.isInteger(pid) || pid <= 0 || tail.length <= 19) return null;

  const state = tail[0];
  const ppid = Number(tail[1]);
  const pgid = Number(tail[2]);
  const startTimeTicks = tail[19];
  if (!state || !Number.isInteger(ppid) || !Number.isInteger(pgid) || !/^\d+$/.test(startTimeTicks)) {
    return null;
  }

  return { pid, state, ppid, pgid, startTimeTicks };
}

function readLinuxProcStat(pid, procRoot = '/proc') {
  try {
    const raw = fs.readFileSync(`${procRoot}/${pid}/stat`, 'utf8');
    return parseLinuxProcStat(raw);
  } catch {
    return null;
  }
}

function readLinuxProcEnvValue(pid, key, procRoot = '/proc') {
  try {
    const raw = fs.readFileSync(`${procRoot}/${pid}/environ`, 'utf8');
    const prefix = `${key}=`;
    for (const entry of raw.split('\0')) {
      if (entry.startsWith(prefix)) {
        return entry.slice(prefix.length);
      }
    }
    return null;
  } catch {
    return null;
  }
}

/**
 * Read live Linux process entries from `/proc`, skipping zombies and malformed entries.
 * @param {string} [procRoot]
 * @returns {Map<number, { pid: number, state: string, ppid: number, pgid: number, startTimeTicks: string }>}
 */
export function readLinuxProcessTable(procRoot = '/proc') {
  const table = new Map();
  let entries;
  try {
    entries = fs.readdirSync(procRoot, { withFileTypes: true });
  } catch {
    return table;
  }

  for (const entry of entries) {
    if (!entry.isDirectory() || !/^\d+$/.test(entry.name)) continue;
    const pid = Number(entry.name);
    if (!Number.isInteger(pid) || pid <= 1) continue;
    const stat = readLinuxProcStat(pid, procRoot);
    if (!stat || stat.state === 'Z') continue;
    table.set(pid, stat);
  }
  return table;
}

/**
 * Capture process-identity tracking state at worker launch so termination strictly targets
 * this spawned worker and its verified descendants (never existing Hub services or reused PIDs).
 * @param {{ pid?: number | null }} proc
 * @param {{ workerInstanceId?: string | null, platform?: NodeJS.Platform, procRoot?: string }} [options]
 */
export function captureWorkerTreeTracker(proc, options = {}) {
  const platform = options.platform ?? process.platform;
  const procRoot = options.procRoot ?? '/proc';
  const rootPid = Number.isInteger(proc?.pid) && proc.pid > 1 ? proc.pid : null;
  const spawnedAtMs = Date.now();
  const rootStat = platform === 'linux' && rootPid !== null ? readLinuxProcStat(rootPid, procRoot) : null;

  return {
    platform,
    procRoot,
    rootPid,
    workerInstanceId: options.workerInstanceId ?? null,
    spawnedAtMs,
    exitedAtMs: null,
    detachedGroup: platform !== 'win32' && rootPid !== null,
    rootStartTimeTicks: rootStat?.startTimeTicks ?? null,
    knownDescendants: new Map(), // Map<pid, startTimeTicks>
  };
}

/**
 * Record root worker exit timestamp on its tracker to bound future PID-reuse checks.
 * @param {ReturnType<typeof captureWorkerTreeTracker> | null | undefined} tracker
 */
export function markWorkerRootExited(tracker) {
  if (tracker && tracker.exitedAtMs === null) {
    tracker.exitedAtMs = Date.now();
  }
}

/**
 * Collect verified live Linux PIDs belonging strictly to `tracker`, ordered post-order
 * (children before root). Excludes PID <= 1, self PID, parent PID, and any reused root PID.
 * @param {ReturnType<typeof captureWorkerTreeTracker>} tracker
 * @param {{
 *   table?: Map<number, { pid: number, state: string, ppid: number, pgid: number, startTimeTicks: string }>,
 *   envLookup?: (pid: number, key: string) => string | null,
 *   selfPid?: number,
 *   selfPpid?: number,
 * }} [options]
 * @returns {Array<{ pid: number, ppid: number, pgid: number, startTimeTicks: string }>}
 */
export function collectVerifiedLinuxTree(tracker, options = {}) {
  if (!tracker?.rootPid || tracker.rootPid <= 1) return [];

  const procRoot = tracker.procRoot ?? '/proc';
  const table = options.table ?? readLinuxProcessTable(procRoot);
  const envLookup = options.envLookup ?? ((pid, key) => readLinuxProcEnvValue(pid, key, procRoot));
  const unsafePids = new Set([0, 1, options.selfPid ?? process.pid, options.selfPpid ?? process.ppid].filter((p) => Number.isInteger(p) && p > 0));

  const childrenMap = new Map();
  for (const proc of table.values()) {
    if (!childrenMap.has(proc.ppid)) childrenMap.set(proc.ppid, []);
    childrenMap.get(proc.ppid).push(proc);
  }

  const rootEntry = table.get(tracker.rootPid) ?? null;
  const rootStartTicks = tracker.rootStartTimeTicks;
  const rootIdentityIntact = !rootEntry
    || !rootStartTicks
    || rootEntry.startTimeTicks === rootStartTicks;

  const collected = [];
  const visited = new Set();

  const tryAddPostOrder = (startNode, minStartTicksBigInt) => {
    const stack = [{ node: startNode, expanded: false, minTicks: minStartTicksBigInt }];
    while (stack.length > 0) {
      const top = stack.pop();
      const { node, expanded, minTicks } = top;
      if (unsafePids.has(node.pid) || node.pid <= 1) continue;
      if (!expanded) {
        if (visited.has(node.pid)) continue;
        visited.add(node.pid);
        stack.push({ node, expanded: true, minTicks });
        const kids = childrenMap.get(node.pid) ?? [];
        const parentTicks = BigInt(node.startTimeTicks);
        for (const kid of kids) {
          if (BigInt(kid.startTimeTicks) >= parentTicks && !visited.has(kid.pid)) {
            stack.push({ node: kid, expanded: false, minTicks: parentTicks });
          }
        }
      } else {
        if (node.pid !== tracker.rootPid) {
          tracker.knownDescendants.set(node.pid, node.startTimeTicks);
        }
        collected.push(node);
      }
    }
  };

  if (rootIdentityIntact && rootEntry) {
    if (!tracker.rootStartTimeTicks) {
      tracker.rootStartTimeTicks = rootEntry.startTimeTicks;
    }
    tryAddPostOrder(rootEntry, BigInt(rootEntry.startTimeTicks));
  }

  const minTicks = tracker.rootStartTimeTicks ? BigInt(tracker.rootStartTimeTicks) : 0n;

  // Catch any orphaned grandchildren that survived root exit via known descendant records, pgid, or launch token.
  for (const proc of table.values()) {
    if (visited.has(proc.pid) || unsafePids.has(proc.pid) || proc.pid <= 1) continue;
    const procTicks = BigInt(proc.startTimeTicks);
    if (rootIdentityIntact && tracker.knownDescendants.get(proc.pid) === proc.startTimeTicks) {
      tryAddPostOrder(proc, procTicks);
      continue;
    }
    if (rootIdentityIntact && tracker.rootStartTimeTicks && proc.pgid === tracker.rootPid && procTicks >= minTicks) {
      tryAddPostOrder(proc, procTicks);
      continue;
    }
    if (
      tracker.workerInstanceId
      && procTicks >= minTicks
      && envLookup(proc.pid, WORKER_INSTANCE_ENV) === tracker.workerInstanceId
    ) {
      tryAddPostOrder(proc, procTicks);
    }
  }

  return collected;
}

/**
 * Build static, secret-free PowerShell script to inspect or terminate ONLY the verified
 * Windows descendant process tree rooted at `HH_WINPROC_ROOT_PID` within the recorded
 * `CreationDate` launch window (avoiding PID reuse races and unrelated system services).
 * Compatible with Windows PowerShell 5.1 (.NET Framework 4.8) and PowerShell 7+ (.NET 8/10).
 * @param {'list-tree' | 'kill-tree'} operation
 * @returns {string}
 */
export function buildWindowsProcessTreeScript(operation) {
  if (operation !== 'list-tree' && operation !== 'kill-tree') {
    throw new Error(`Unsupported Windows process tree operation: ${operation}`);
  }

  const lines = [
    "$ProgressPreference = 'SilentlyContinue'",
    "$ErrorActionPreference = 'Stop'",
    '$rootPid = [int]$env:HH_WINPROC_ROOT_PID',
    '$selfPid = [int]$env:HH_WINPROC_SELF_PID',
    '$currentPsPid = $PID',
    'if ($rootPid -le 4 -or $rootPid -eq $selfPid -or $rootPid -eq $currentPsPid) { throw "WINPROC_INVALID_PID: Unsafe target PID." }',
    '$minCreatedUtc = [DateTimeOffset]::FromUnixTimeMilliseconds([long]$env:HH_WINPROC_MIN_CREATED_MS).UtcDateTime',
    '$maxRootCreatedUtc = [DateTimeOffset]::FromUnixTimeMilliseconds([long]$env:HH_WINPROC_MAX_ROOT_CREATED_MS).UtcDateTime',
    '$maxChildCreatedUtc = [DateTimeOffset]::FromUnixTimeMilliseconds([long]$env:HH_WINPROC_MAX_CHILD_CREATED_MS).UtcDateTime',
    '$all = @(Get-CimInstance Win32_Process -Property ProcessId, ParentProcessId, CreationDate)',
    '$byPid = @{}',
    '$childrenMap = @{}',
    'foreach ($p in $all) {',
    '  $id = [int]$p.ProcessId',
    '  $ppid = [int]$p.ParentProcessId',
    '  $byPid[$id] = $p',
    '  if (-not $childrenMap.ContainsKey($ppid)) {',
    '    $childrenMap[$ppid] = New-Object System.Collections.Generic.List[int]',
    '  }',
    '  $childrenMap[$ppid].Add($id)',
    '}',
    '$rootAlive = $byPid.ContainsKey($rootPid)',
    'if ($rootAlive -and $null -ne $byPid[$rootPid].CreationDate) {',
    '  $rootCreated = $byPid[$rootPid].CreationDate.ToUniversalTime()',
    '  if ($rootCreated -lt $minCreatedUtc -or $rootCreated -gt $maxRootCreatedUtc) {',
    "    [Console]::Out.WriteLine('{\"pids\":[],\"terminated\":[],\"skipped_reused_root\":true}')",
    '    exit 0',
    '  }',
    '  $anchorUtc = $rootCreated',
    '} else {',
    '  $anchorUtc = $minCreatedUtc',
    '}',
    "$visited = New-Object 'System.Collections.Generic.HashSet[int]'",
    '$postOrder = New-Object System.Collections.Generic.List[int]',
    "$stack = New-Object 'System.Collections.Generic.List[object]'",
    '$stack.Add(@{ id = $rootPid; parentUtc = $anchorUtc; expanded = $false })',
    'while ($stack.Count -gt 0) {',
    '  $last = $stack.Count - 1',
    '  $frame = $stack[$last]',
    '  $stack.RemoveAt($last)',
    '  $curPid = [int]$frame.id',
    '  if ($curPid -le 4 -or $curPid -eq $selfPid -or $curPid -eq $currentPsPid) { continue }',
    '  if (-not [bool]$frame.expanded) {',
    '    if (-not $visited.Add($curPid)) { continue }',
    '    $stack.Add(@{ id = $curPid; parentUtc = $frame.parentUtc; expanded = $true })',
    '    if ($childrenMap.ContainsKey($curPid)) {',
    '      $parentUtc = [DateTime]$frame.parentUtc',
    '      foreach ($cid in $childrenMap[$curPid]) {',
    '        if ($cid -le 4 -or $cid -eq $selfPid -or $cid -eq $currentPsPid -or $visited.Contains($cid)) { continue }',
    '        $cProc = $byPid[$cid]',
    '        if ($null -eq $cProc -or $null -eq $cProc.CreationDate) { continue }',
    '        $cUtc = $cProc.CreationDate.ToUniversalTime()',
    '        if ($cUtc -lt $parentUtc.AddSeconds(-2) -or $cUtc -gt $maxChildCreatedUtc) { continue }',
    '        $stack.Add(@{ id = $cid; parentUtc = $cUtc; expanded = $false })',
    '      }',
    '    }',
    '  } elseif ($byPid.ContainsKey($curPid)) {',
    '    $postOrder.Add($curPid)',
    '  }',
    '}',
  ];

  if (operation === 'list-tree') {
    lines.push(
      '[Console]::Out.WriteLine((@{ pids = @($postOrder.ToArray()); terminated = @(); skipped_reused_root = $false } | ConvertTo-Json -Compress))',
    );
  } else {
    lines.push(
      '$killed = New-Object System.Collections.Generic.List[int]',
      '$remaining = New-Object System.Collections.Generic.List[int]',
      'foreach ($targetId in $postOrder) {',
      '  if ($targetId -le 4 -or $targetId -eq $selfPid -or $targetId -eq $currentPsPid) { continue }',
      '  $proc = $null',
      '  try {',
      '    $proc = [System.Diagnostics.Process]::GetProcessById($targetId)',
      '    if ($null -ne $proc -and (-not $proc.HasExited)) {',
      '      $procStart = $proc.StartTime.ToUniversalTime()',
      '      if ($targetId -eq $rootPid) {',
      '        if ($procStart -lt $minCreatedUtc -or $procStart -gt $maxRootCreatedUtc) { continue }',
      '      } else {',
      '        if ($procStart -lt $minCreatedUtc -or $procStart -gt $maxChildCreatedUtc) { continue }',
      '      }',
      '      $proc.Kill()',
      '      if ($proc.WaitForExit(3000) -and $proc.HasExited) {',
      '        $killed.Add($targetId)',
      '      } else {',
      '        $remaining.Add($targetId)',
      '      }',
      '    }',
      '  } catch [System.ArgumentException] {',
      '  } catch [System.InvalidOperationException] {',
      '  } catch {',
      '    $remaining.Add($targetId)',
      '    throw',
      '  } finally {',
      '    if ($null -ne $proc) { $proc.Dispose(); $proc = $null }',
      '  }',
      '}',
      '[Console]::Out.WriteLine((@{ pids = @($postOrder.ToArray()); terminated = @($killed.ToArray()); remaining = @($remaining.ToArray()); skipped_reused_root = $false } | ConvertTo-Json -Compress))',
    );
  }

  return lines.join('\n');
}

function getEncodedScript(operation) {
  let encoded = SCRIPT_CACHE.get(operation);
  if (!encoded) {
    encoded = encodePowerShellUtf16Base64(buildWindowsProcessTreeScript(operation));
    SCRIPT_CACHE.set(operation, encoded);
  }
  return encoded;
}

/**
 * Parse compact JSON output from `buildWindowsProcessTreeScript`, handling PS 5.1 edge shapes.
 * @param {string} stdout
 */
export function parseWindowsTreeResult(stdout) {
  if (typeof stdout !== 'string' || stdout.trim().length === 0) {
    throw new TenantRuntimeError(500, 'PROCESS_TREE_OP_FAILED', 'Windows process tree helper produced empty output.');
  }
  const lines = stdout.trim().split(/\r?\n/).filter(Boolean);
  const raw = JSON.parse(lines[lines.length - 1]);
  const toArray = (val) => (Array.isArray(val) ? val : val == null ? [] : [val]).filter((n) => Number.isInteger(n));
  const parsed = {
    pids: toArray(raw?.pids),
    terminated: toArray(raw?.terminated),
    skippedReusedRoot: Boolean(raw?.skipped_reused_root),
  };
  if (raw && Object.hasOwn(raw, 'remaining')) {
    parsed.remaining = toArray(raw.remaining);
  }
  return parsed;
}

function runWindowsTreeOperation(tracker, operation, windowsOptions = {}) {
  const baseEnv = windowsOptions.env ?? process.env;
  const existsFn = windowsOptions.existsSync ?? fs.existsSync;
  const runner = windowsOptions.runner ?? defaultPowerShellSyncRunner;
  const timeoutMs = windowsOptions.timeoutMs ?? DEFAULT_WINPROC_TIMEOUT_MS;
  const exe = resolveWindowsPowerShellExecutable(baseEnv, existsFn);
  const args = [
    '-NoProfile',
    '-NonInteractive',
    '-NoLogo',
    '-ExecutionPolicy',
    'Bypass',
    '-EncodedCommand',
    getEncodedScript(operation),
  ];

  const env = {
    ...baseEnv,
    HH_WINPROC_ROOT_PID: String(tracker.rootPid),
    HH_WINPROC_SELF_PID: String(process.pid),
    HH_WINPROC_MIN_CREATED_MS: String(tracker.spawnedAtMs - 5000),
    HH_WINPROC_MAX_ROOT_CREATED_MS: String(tracker.spawnedAtMs + 15000),
    HH_WINPROC_MAX_CHILD_CREATED_MS: String((tracker.exitedAtMs ?? Date.now()) + 2000),
  };

  let stdout;
  try {
    stdout = runner(exe, args, { env, timeoutMs });
  } catch (error) {
    const category = sanitizePowerShellErrorCategory(error);
    throw new TenantRuntimeError(
      500,
      'PROCESS_TREE_OP_FAILED',
      `Windows process tree operation '${operation}' failed (${category}).`,
    );
  }

  return parseWindowsTreeResult(stdout);
}

/**
 * Inspect verified live PIDs in a tracked worker's process tree without terminating them.
 * @param {ReturnType<typeof captureWorkerTreeTracker> | null | undefined} tracker
 * @param {{ windowsOptions?: Parameters<typeof runWindowsTreeOperation>[2] }} [options]
 * @returns {number[]}
 */
export function collectProcessTreeSnapshot(tracker, options = {}) {
  if (!tracker?.rootPid || tracker.rootPid <= 1) return [];
  if (tracker.platform === 'linux') {
    return collectVerifiedLinuxTree(tracker).map((node) => node.pid);
  }
  if (tracker.platform === 'win32') {
    const res = runWindowsTreeOperation(tracker, 'list-tree', options.windowsOptions);
    return res.pids;
  }
  return [];
}

/**
 * Signal or force-kill a verified worker process tree (`SIGTERM` graceful escalation or `SIGKILL`/Windows tree kill).
 * Ensures only verified descendants belonging strictly to `tracker` are signaled.
 * @param {ReturnType<typeof captureWorkerTreeTracker> | null | undefined} tracker
 * @param {{
 *   signal?: NodeJS.Signals,
 *   force?: boolean,
 *   waitMs?: number,
 *   killFn?: (pid: number, signal: NodeJS.Signals) => void,
 *   windowsOptions?: Parameters<typeof runWindowsTreeOperation>[2],
 *   collectLinuxTree?: () => Array<{ pid: number }>,
 * }} [options]
 * @returns {Promise<{ platform: string, signaledPids: number[], remainingPids: number[] }>}
 */
export async function terminateProcessTree(tracker, options = {}) {
  if (!tracker?.rootPid || tracker.rootPid <= 1) {
    return { platform: tracker?.platform ?? process.platform, signaledPids: [], remainingPids: [] };
  }

  const platform = tracker.platform ?? process.platform;
  const signal = options.force ? 'SIGKILL' : (options.signal ?? 'SIGTERM');

  if (platform === 'win32') {
    if (options.force || signal === 'SIGKILL') {
      const res = runWindowsTreeOperation(tracker, 'kill-tree', options.windowsOptions);
      return {
        platform: 'win32',
        signaledPids: res.terminated,
        remainingPids: res.remaining ?? [],
      };
    }
    return { platform: 'win32', signaledPids: [], remainingPids: [] };
  }

  if (platform !== 'linux') {
    const killFn = options.killFn ?? ((pid, sig) => process.kill(pid, sig));
    if (tracker.rootPid !== process.pid && tracker.rootPid !== process.ppid) {
      try {
        killFn(tracker.rootPid, signal);
      } catch (error) {
        if (error?.code === 'ESRCH') {
          return { platform, signaledPids: [], remainingPids: [] };
        }
        throw new TenantRuntimeError(
          500,
          'PROCESS_TREE_OP_FAILED',
          `POSIX process signal failed for PID ${tracker.rootPid} (${error?.code ?? 'KILL_FAILED'}).`,
          { cause: error },
        );
      }

      const waitMs = options.waitMs ?? (options.force ? PROC_REAP_TIMEOUT_MS : 0);
      if (options.force && waitMs > 0) {
        const deadline = Date.now() + waitMs;
        while (Date.now() < deadline) {
          try {
            killFn(tracker.rootPid, 0);
          } catch (error) {
            if (error?.code === 'ESRCH') {
              return { platform, signaledPids: [tracker.rootPid], remainingPids: [] };
            }
            break;
          }
          await delayMs(Math.min(PROC_REAP_POLL_MS, Math.max(5, deadline - Date.now())));
        }
        try {
          killFn(tracker.rootPid, 0);
          return { platform, signaledPids: [tracker.rootPid], remainingPids: [tracker.rootPid] };
        } catch (error) {
          if (error?.code === 'ESRCH') {
            return { platform, signaledPids: [tracker.rootPid], remainingPids: [] };
          }
        }
      }

      return { platform, signaledPids: [tracker.rootPid], remainingPids: [] };
    }
    return { platform, signaledPids: [], remainingPids: [] };
  }

  const killFn = options.killFn ?? ((pid, sig) => process.kill(pid, sig));
  const collectTree = options.collectLinuxTree ?? (() => collectVerifiedLinuxTree(tracker));
  const signaledSet = new Set();
  const killErrors = [];

  // Two passes catch newly spawned descendants that forked during signal delivery.
  for (let pass = 0; pass < 2; pass += 1) {
    const nodes = collectTree();
    if (nodes.length === 0) break;
    let signaledInPass = 0;
    for (const node of nodes) {
      try {
        killFn(node.pid, signal);
        signaledSet.add(node.pid);
        signaledInPass += 1;
      } catch (error) {
        if (error?.code !== 'ESRCH') {
          killErrors.push({ pid: node.pid, error });
        }
      }
    }
    if (signaledInPass === 0 || pass === 1) break;
    await delayMs(10);
  }

  const waitMs = options.waitMs ?? (options.force ? PROC_REAP_TIMEOUT_MS : 0);
  if (waitMs > 0) {
    const deadline = Date.now() + waitMs;
    while (Date.now() < deadline) {
      const remaining = collectTree();
      if (remaining.length === 0) {
        return { platform, signaledPids: Array.from(signaledSet), remainingPids: [] };
      }
      if (options.force) {
        for (const node of remaining) {
          try {
            killFn(node.pid, 'SIGKILL');
            signaledSet.add(node.pid);
          } catch (error) {
            if (error?.code !== 'ESRCH') {
              killErrors.push({ pid: node.pid, error });
            }
          }
        }
      }
      await delayMs(Math.min(PROC_REAP_POLL_MS, Math.max(5, deadline - Date.now())));
    }
  }

  const remainingPids = collectTree().map((node) => node.pid);
  if (killErrors.length > 0 && remainingPids.length > 0) {
    const first = killErrors[0];
    throw new TenantRuntimeError(
      500,
      'PROCESS_TREE_OP_FAILED',
      `Failed to terminate verified Linux process ${first.pid} (${first.error?.code ?? 'KILL_FAILED'}).`,
      { cause: first.error },
    );
  }
  return {
    platform,
    signaledPids: Array.from(signaledSet),
    remainingPids,
  };
}

export { defaultPowerShellSpawner, defaultPowerShellSyncRunner };

function delayMs(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}
