import { execFileSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { TenantRuntimeError } from './errors.mjs';

export const WINDOWS_FORBIDDEN_SIDS = Object.freeze({
  WorldSid: 'S-1-1-0',
  AuthenticatedUserSid: 'S-1-5-11',
  BuiltinUsersSid: 'S-1-5-32-545',
});

export const WINDOWS_ALLOWED_WELL_KNOWN_SIDS = Object.freeze({
  LocalSystemSid: 'S-1-5-18',
  BuiltinAdministratorsSid: 'S-1-5-32-544',
});

// ReadData (0x1) | WriteData (0x2) | ChangePermissions (0x40000) matching DesktopTokenFile.cs:79
export const WINDOWS_SENSITIVE_RIGHTS_MASK = 0x1 | 0x2 | 0x40000;
const DEFAULT_POWERSHELL_TIMEOUT_MS = 15_000;

function resolveHostOrWin32Path(targetPath) {
  if (process.platform === 'win32' || /^[A-Za-z]:[\\/]|^\\\\/.test(targetPath)) {
    return path.win32.resolve(targetPath);
  }
  return path.resolve(targetPath);
}

/**
 * Extract only a concise, safe failure category from a child PowerShell / Node execution error.
 * Never returns raw command lines, `-EncodedCommand` Base64 blobs, paths, or secret payloads.
 * @param {unknown} error
 * @returns {string}
 */
function classifyWindowsAclErrorDetail(error) {
  if (!error || typeof error !== 'object') {
    return 'EXECUTION_FAILED';
  }
  const errCode = typeof error.code === 'string' && error.code.length > 0 ? error.code : null;
  if (errCode === 'ENOENT' || errCode === 'ETIMEDOUT' || error.killed) {
    return errCode ?? 'TIMEOUT';
  }

  const stderr = typeof error.stderr === 'string' ? error.stderr : '';
  const rawMessage = typeof error.message === 'string' ? error.message : '';
  // Look for our structured WINSEC_* error marker first (stderr preferred; safe even if appended to error.message).
  const winsecTag = stderr.match(/\b(WINSEC_[A-Z0-9_]+)\b/)?.[1]
    ?? rawMessage.match(/\b(WINSEC_[A-Z0-9_]+)\b/)?.[1];
  if (winsecTag) {
    return winsecTag;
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

/**
 * Create a structured security error without echoing command invocations or secrets.
 */
function makeAclError(code, message) {
  return new TenantRuntimeError(500, code, message);
}

/**
 * Encode a PowerShell script as UTF-16LE Base64 for `-EncodedCommand` so no paths or shell syntax
 * ever enter a command-line string parser.
 * @param {string} script
 * @returns {string}
 */
export function encodePowerShellUtf16Base64(script) {
  return Buffer.from(script, 'utf16le').toString('base64');
}

/**
 * Resolve built-in Windows PowerShell executable path (`%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe`)
 * to prevent current-directory / PATH hijacking on Windows.
 * @param {NodeJS.ProcessEnv} [env]
 * @param {(p: string) => boolean} [existsFn]
 * @returns {string}
 */
export function resolveWindowsPowerShellExecutable(env = process.env, existsFn = fs.existsSync) {
  const sysRoot = env.SystemRoot?.trim() || env.WINDIR?.trim();
  if (sysRoot) {
    const systemExe = path.win32.join(sysRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');
    if (existsFn(systemExe)) {
      return systemExe;
    }
  }
  const fallback = 'powershell.exe';
  return fallback;
}

/**
 * Build static, secret-free PowerShell script implementing C# `ServerDataDirectory.cs`,
 * `DesktopTokenFile.cs`, and `PrivateFileAesGcmKeyStore.cs` Windows NTFS DACL creation & validation.
 * Secrets arrive solely on child stdin bytes; paths arrive solely in `HH_WINSEC_*` env vars.
 *
 * Compatible with both Windows PowerShell 5.1 (.NET Framework 4.8) and PowerShell 7+ (.NET 8/10).
 *
 * @param {'ensure-dir' | 'validate-dir' | 'validate-file' | 'validate-files-batch' | 'create-file' | 'write-atomic'} operation
 * @returns {string}
 */
export function buildWindowsSecurityCommandScript(operation) {
  const preamble = [
    "$ProgressPreference = 'SilentlyContinue'",
    "$ErrorActionPreference = 'Stop'",
    "$aclExt = 'System.IO.FileSystemAclExtensions' -as [type]",
    "$RightsMask = [System.Security.AccessControl.FileSystemRights]::ReadData -bor [System.Security.AccessControl.FileSystemRights]::WriteData -bor [System.Security.AccessControl.FileSystemRights]::ChangePermissions",
    'function Assert-NotReparse([string]$p) {',
    '  if ([System.IO.File]::Exists($p) -or [System.IO.Directory]::Exists($p)) {',
    '    $attr = [System.IO.File]::GetAttributes($p)',
    '    if (($attr -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {',
    '      throw "WINSEC_REPARSE: Protected target must not be a symbolic link or reparse point."',
    '    }',
    '  }',
    '}',
    'function Assert-AncestorsNotReparse([string]$p) {',
    '  $root = [System.IO.Path]::GetPathRoot($p)',
    '  $cur = [System.IO.Path]::GetDirectoryName($p)',
    '  while ($cur -and ($cur -ne $root)) {',
    '    if ([System.IO.File]::Exists($cur) -or [System.IO.Directory]::Exists($cur)) {',
    '      $attr = [System.IO.File]::GetAttributes($cur)',
    '      if (($attr -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {',
    '        throw "WINSEC_REPARSE: Protected ancestor must not be a symbolic link or reparse point."',
    '      }',
    '    }',
    '    $next = [System.IO.Path]::GetDirectoryName($cur)',
    '    if ($next -eq $cur) { break }',
    '    $cur = $next',
    '  }',
    '}',
    'function Get-AclCompat([string]$p, [bool]$isDir) {',
    '  if ($isDir) {',
    '    if ($null -ne $aclExt) { return $aclExt::GetAccessControl([System.IO.DirectoryInfo]$p) }',
    '    return [System.IO.Directory]::GetAccessControl($p)',
    '  }',
    '  if ($null -ne $aclExt) { return $aclExt::GetAccessControl([System.IO.FileInfo]$p) }',
    '  return [System.IO.File]::GetAccessControl($p)',
    '}',
    'function Set-FileAclCompat([string]$p, [System.Security.AccessControl.FileSecurity]$sec) {',
    '  if ($null -ne $aclExt) { $aclExt::SetAccessControl([System.IO.FileInfo]$p, $sec); return }',
    '  [System.IO.File]::SetAccessControl($p, $sec)',
    '}',
    'function Assert-SafeAcl([string]$p, [bool]$isDir, [bool]$requireProtected) {',
    '  Assert-NotReparse $p',
    '  $sec = Get-AclCompat $p $isDir',
    '  if ($requireProtected -and (-not $sec.AreAccessRulesProtected)) {',
    '    throw "WINSEC_UNSUPPORTED_ACL: NTFS DACL inheritance protection is not active."',
    '  }',
    '  $rules = $sec.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier])',
    '  foreach ($rule in $rules) {',
    '    if ($rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) { continue }',
    '    if (($rule.FileSystemRights -band $RightsMask) -eq 0) { continue }',
    '    $sid = [System.Security.Principal.SecurityIdentifier]$rule.IdentityReference',
    '    if ($sid.IsWellKnown([System.Security.Principal.WellKnownSidType]::WorldSid) -or',
    '        $sid.IsWellKnown([System.Security.Principal.WellKnownSidType]::AuthenticatedUserSid) -or',
    '        $sid.IsWellKnown([System.Security.Principal.WellKnownSidType]::BuiltinUsersSid)) {',
    '      throw "WINSEC_BROAD_ACL: The protected credential or directory must not be accessible by broad users."',
    '    }',
    '  }',
    '}',
    'function New-ProtectedDirectorySecurity {',
    '  $id = [System.Security.Principal.WindowsIdentity]::GetCurrent()',
    '  if ($null -eq $id -or $null -eq $id.User) { throw "WINSEC_NO_IDENTITY: No current Windows user SID." }',
    '  $ds = New-Object System.Security.AccessControl.DirectorySecurity',
    '  $ds.SetAccessRuleProtection($true, $false)',
    '  $inh = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit',
    '  $prop = [System.Security.AccessControl.PropagationFlags]::None',
    '  foreach ($sid in @(',
    '    $id.User,',
    '    (New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)),',
    '    (New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null))',
    '  )) {',
    '    $ds.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sid, [System.Security.AccessControl.FileSystemRights]::FullControl, $inh, $prop, [System.Security.AccessControl.AccessControlType]::Allow)))',
    '  }',
    '  return $ds',
    '}',
    'function New-ProtectedFileSecurity {',
    '  $id = [System.Security.Principal.WindowsIdentity]::GetCurrent()',
    '  if ($null -eq $id -or $null -eq $id.User) { throw "WINSEC_NO_IDENTITY: No current Windows user SID." }',
    '  $fs = New-Object System.Security.AccessControl.FileSecurity',
    '  $fs.SetAccessRuleProtection($true, $false)',
    '  foreach ($sid in @(',
    '    $id.User,',
    '    (New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)),',
    '    (New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null))',
    '  )) {',
    '    $fs.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sid, [System.Security.AccessControl.FileSystemRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow)))',
    '  }',
    '  return $fs',
    '}',
    'function Ensure-ProtectedDir([string]$dirPath) {',
    '  Assert-AncestorsNotReparse $dirPath',
    '  if ([System.IO.File]::Exists($dirPath)) { throw "WINSEC_INVALID_TYPE: Path exists as a file." }',
    '  if ([System.IO.Directory]::Exists($dirPath)) {',
    '    Assert-NotReparse $dirPath',
    '    return',
    '  }',
    '  $missing = New-Object System.Collections.Generic.List[string]',
    '  $cur = $dirPath',
    '  $root = [System.IO.Path]::GetPathRoot($dirPath)',
    '  while ($cur -and ($cur -ne $root) -and (-not [System.IO.Directory]::Exists($cur))) {',
    '    if ([System.IO.File]::Exists($cur)) { throw "WINSEC_INVALID_TYPE: Ancestor exists as a file." }',
    '    $missing.Add($cur)',
    '    $next = [System.IO.Path]::GetDirectoryName($cur)',
    '    if ($next -eq $cur) { break }',
    '    $cur = $next',
    '  }',
    '  $ds = New-ProtectedDirectorySecurity',
    '  $created = New-Object System.Collections.Generic.List[string]',
    '  try {',
    '    for ($i = $missing.Count - 1; $i -ge 0; $i--) {',
    '      $seg = $missing[$i]',
    '      if ($null -ne $aclExt -and ($aclExt.GetMethod("CreateDirectory", [type[]]@([System.IO.DirectoryInfo], [System.Security.AccessControl.DirectorySecurity])))) {',
    '        [void]$aclExt::CreateDirectory([System.IO.DirectoryInfo]$seg, $ds)',
    '      } else {',
    '        [void][System.IO.Directory]::CreateDirectory($seg, $ds)',
    '      }',
    '      $created.Add($seg)',
    '      Assert-SafeAcl $seg $true $true',
    '    }',
    '  } catch {',
    '    for ($j = $created.Count - 1; $j -ge 0; $j--) {',
    '      try { [System.IO.Directory]::Delete($created[$j], $false) } catch { }',
    '    }',
    '    throw',
    '  }',
    '}',
    'function Read-StdinBytes {',
    '  $inStream = [Console]::OpenStandardInput()',
    '  $ms = New-Object System.IO.MemoryStream',
    '  $buf = New-Object byte[] 4096',
    '  while (($n = $inStream.Read($buf, 0, $buf.Length)) -gt 0) { $ms.Write($buf, 0, $n) }',
    '  return ,$ms.ToArray()',
    '}',
    'function Create-ProtectedFileBytes([string]$filePath, [byte[]]$data, [System.Security.AccessControl.FileSecurity]$fs) {',
    '  $stream = $null',
    '  try {',
    '    if ($null -ne $aclExt -and ($aclExt.GetMethod("Create", [type[]]@([System.IO.FileInfo], [System.IO.FileMode], [System.Security.AccessControl.FileSystemRights], [System.IO.FileShare], [int], [System.IO.FileOptions], [System.Security.AccessControl.FileSecurity])))) {',
    '      $stream = $aclExt::Create([System.IO.FileInfo]$filePath, [System.IO.FileMode]::CreateNew, [System.Security.AccessControl.FileSystemRights]::FullControl, [System.IO.FileShare]::None, 4096, [System.IO.FileOptions]::None, $fs)',
    '    } else {',
    '      $stream = New-Object System.IO.FileStream($filePath, [System.IO.FileMode]::CreateNew, [System.Security.AccessControl.FileSystemRights]::FullControl, [System.IO.FileShare]::None, 4096, [System.IO.FileOptions]::None, $fs)',
    '    }',
    '    if ($data.Length -gt 0) { $stream.Write($data, 0, $data.Length) }',
    '    $stream.Flush($true)',
    '  } finally {',
    '    if ($null -ne $stream) { $stream.Dispose() }',
    '  }',
    '  try {',
    '    Assert-SafeAcl $filePath $false $true',
    '  } catch {',
    '    try { [System.IO.File]::Delete($filePath) } catch { }',
    '    throw',
    '  }',
    '}',
  ];

  let body;
  switch (operation) {
    case 'ensure-dir':
      body = [
        '$p = [System.IO.Path]::GetFullPath($env:HH_WINSEC_PATH)',
        'Ensure-ProtectedDir $p',
        'Write-Output "OK"',
      ];
      break;
    case 'validate-dir':
      body = [
        '$p = [System.IO.Path]::GetFullPath($env:HH_WINSEC_PATH)',
        'if (-not [System.IO.Directory]::Exists($p)) { throw "WINSEC_NOT_FOUND: Private directory does not exist." }',
        'Assert-SafeAcl $p $true $false',
        'Write-Output "OK"',
      ];
      break;
    case 'validate-file':
      body = [
        '$p = [System.IO.Path]::GetFullPath($env:HH_WINSEC_PATH)',
        'if ([System.IO.Directory]::Exists($p) -or (-not [System.IO.File]::Exists($p))) { throw "WINSEC_NOT_FOUND: Protected file does not exist." }',
        'Assert-SafeAcl $p $false $false',
        'Write-Output "OK"',
      ];
      break;
    case 'validate-files-batch':
      body = [
        '$raw = [System.Text.Encoding]::UTF8.GetString((Read-StdinBytes))',
        'foreach ($line in ($raw -split "`r?`n")) {',
        '  if ([string]::IsNullOrWhiteSpace($line)) { continue }',
        '  $p = [System.IO.Path]::GetFullPath($line.Trim())',
        '  if ([System.IO.Directory]::Exists($p) -or (-not [System.IO.File]::Exists($p))) { throw "WINSEC_NOT_FOUND: Protected file does not exist." }',
        '  Assert-SafeAcl $p $false $false',
        '}',
        'Write-Output "OK"',
      ];
      break;
    case 'create-file':
      body = [
        '$p = [System.IO.Path]::GetFullPath($env:HH_WINSEC_PATH)',
        '$parent = [System.IO.Path]::GetDirectoryName($p)',
        'if ([string]::IsNullOrEmpty($parent)) { throw "WINSEC_INVALID_PATH: Parent directory required." }',
        'Ensure-ProtectedDir $parent',
        'Assert-NotReparse $p',
        '$data = Read-StdinBytes',
        '$fs = New-ProtectedFileSecurity',
        'Create-ProtectedFileBytes $p $data $fs',
        'Write-Output "OK"',
      ];
      break;
    case 'write-atomic':
      body = [
        '$target = [System.IO.Path]::GetFullPath($env:HH_WINSEC_PATH)',
        '$temp = [System.IO.Path]::GetFullPath($env:HH_WINSEC_TEMP_PATH)',
        '$backup = if ($env:HH_WINSEC_BACKUP_PATH) { [System.IO.Path]::GetFullPath($env:HH_WINSEC_BACKUP_PATH) } else { "$target." + [System.Guid]::NewGuid().ToString("N") + ".bak" }',
        '$rollback = "$backup.rbk"',
        '$parent = [System.IO.Path]::GetDirectoryName($target)',
        'if ([string]::IsNullOrEmpty($parent)) { throw "WINSEC_INVALID_PATH: Parent directory required." }',
        'Ensure-ProtectedDir $parent',
        'Assert-NotReparse $target',
        'if ([System.IO.Directory]::Exists($target)) { throw "WINSEC_INVALID_TYPE: Target exists as directory." }',
        '$data = Read-StdinBytes',
        '$fs = New-ProtectedFileSecurity',
        '$createdTarget = $false',
        '$replacedExisting = $false',
        'try {',
        '  Create-ProtectedFileBytes $temp $data $fs',
        '  if ([System.IO.File]::Exists($target)) {',
        '    [System.IO.File]::Replace($temp, $target, $backup, $true)',
        '    $replacedExisting = $true',
        '    Set-FileAclCompat $target $fs',
        '  } else {',
        '    [System.IO.File]::Move($temp, $target)',
        '    $createdTarget = $true',
        '  }',
        '  Assert-SafeAcl $target $false $true',
        '} catch {',
        '  if ($replacedExisting -and [System.IO.File]::Exists($backup)) {',
        '    try {',
        '      if ([System.IO.File]::Exists($target)) {',
        '        [System.IO.File]::Replace($backup, $target, $rollback, $true)',
        '      } else {',
        '        [System.IO.File]::Move($backup, $target)',
        '      }',
        '    } catch { }',
        '  } elseif ($createdTarget -and [System.IO.File]::Exists($target)) {',
        '    try { [System.IO.File]::Delete($target) } catch { }',
        '  }',
        '  throw',
        '} finally {',
        '  foreach ($cleanup in @($temp, $backup, $rollback)) {',
        '    if ([System.IO.File]::Exists($cleanup)) {',
        '      try { [System.IO.File]::Delete($cleanup) } catch { }',
        '    }',
        '  }',
        '}',
        'Write-Output "OK"',
      ];
      break;
    default:
      throw new Error(`Unsupported Windows security operation: ${operation}`);
  }

  return preamble.concat(body).join('\n');
}

/**
 * Map a failed Windows PowerShell ACL backend call into a deterministic fail-closed error
 * containing only the safe failure category (never `-EncodedCommand` scripts, paths, or secrets).
 * @param {unknown} error
 * @param {string} operation
 */
export function parseWindowsAclFailure(error, operation) {
  const errCode = error && typeof error === 'object' ? error.code : undefined;
  const category = classifyWindowsAclErrorDetail(error);

  if (errCode === 'ENOENT' || errCode === 'ETIMEDOUT' || error?.killed) {
    return makeAclError(
      'WINDOWS_ACL_UNSUPPORTED',
      `Windows NTFS DACL backend could not verify safety for '${operation}' (${category}); refusing to proceed with unprotected credentials.`,
    );
  }

  if (category === 'WINSEC_BROAD_ACL') {
    return makeAclError(
      'CREDENTIAL_PROTECTION_FAILED',
      `The desktop credential file must not be readable or writable by broad user groups (${category}).`,
    );
  }

  if (category === 'WINSEC_REPARSE' || category === 'WINSEC_INVALID_TYPE') {
    return makeAclError(
      'CREDENTIAL_PROTECTION_FAILED',
      `The protected state path must be a regular non-symlink directory/file (${category}).`,
    );
  }

  if (category === 'WINSEC_UNSUPPORTED_ACL' || category === 'WINSEC_NO_IDENTITY') {
    return makeAclError(
      'WINDOWS_ACL_UNSUPPORTED',
      `Target Windows volume or identity does not support required NTFS DACL protection for '${operation}' (${category}).`,
    );
  }

  return makeAclError(
    'CREDENTIAL_PROTECTION_FAILED',
    `Windows NTFS DACL enforcement failed during '${operation}' (${category}); refusing unprotected persistence.`,
  );
}

const SCRIPT_CACHE = new Map();

function getEncodedScript(operation) {
  let encoded = SCRIPT_CACHE.get(operation);
  if (!encoded) {
    encoded = encodePowerShellUtf16Base64(buildWindowsSecurityCommandScript(operation));
    SCRIPT_CACHE.set(operation, encoded);
  }
  return encoded;
}

function defaultWindowsRunner(executable, args, options) {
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

/**
 * Create a Windows NTFS DACL security backend matching `ServerDataDirectory.cs`,
 * `DesktopTokenFile.cs`, and `PrivateFileAesGcmKeyStore.cs`.
 *
 * Uses built-in PowerShell/.NET ACL APIs (`SetAccessRuleProtection(true, false)` + CurrentUser,
 * LocalSystem, Administrators `FullControl`) and fails closed whenever the ACL backend is
 * missing, times out, fails verification, or encounters a permissive/non-NTFS volume.
 *
 * @param {{
 *   runner?: (executable: string, args: string[], options: { input?: string, env: NodeJS.ProcessEnv, timeoutMs: number }) => string,
 *   env?: NodeJS.ProcessEnv,
 *   existsSync?: (p: string) => boolean,
 *   timeoutMs?: number,
 * }} [options]
 */
export function createWindowsSecurityBackend(options = {}) {
  const baseEnv = options.env ?? process.env;
  const existsFn = options.existsSync ?? fs.existsSync;
  const runner = options.runner ?? defaultWindowsRunner;
  const timeoutMs = options.timeoutMs ?? DEFAULT_POWERSHELL_TIMEOUT_MS;

  const invoke = (operation, extraEnv, input = undefined) => {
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

    let stdout;
    try {
      stdout = runner(exe, args, {
        input,
        timeoutMs,
        env: {
          ...baseEnv,
          ...extraEnv,
        },
      });
    } catch (error) {
      throw parseWindowsAclFailure(error, operation);
    }

    if (typeof stdout !== 'string' || stdout.trim() !== 'OK') {
      throw makeAclError(
        'WINDOWS_ACL_UNSUPPORTED',
        `Windows NTFS DACL verification did not confirm protection for '${operation}'.`,
      );
    }
  };

  return Object.freeze({
    platform: 'win32',
    supported: true,

    ensurePrivateDirectory(dirPath) {
      const resolved = resolveHostOrWin32Path(dirPath);
      // Fast-path only when directory already exists as a non-reparse directory (ServerDataDirectory.cs:21).
      try {
        const st = fs.lstatSync(resolved);
        if (!st.isSymbolicLink() && st.isDirectory()) {
          return resolved;
        }
      } catch (error) {
        if (error?.code !== 'ENOENT') throw error;
      }
      invoke('ensure-dir', { HH_WINSEC_PATH: resolved });
      return resolved;
    },

    validatePrivateDirectoryPermissions(dirPath) {
      const resolved = resolveHostOrWin32Path(dirPath);
      invoke('validate-dir', { HH_WINSEC_PATH: resolved });
    },

    validatePrivateFilePermissions(filePath) {
      const resolved = resolveHostOrWin32Path(filePath);
      invoke('validate-file', { HH_WINSEC_PATH: resolved });
    },

    validatePrivateFilesBatch(filePaths) {
      if (!Array.isArray(filePaths) || filePaths.length === 0) return;
      const resolvedList = filePaths.map((p) => resolveHostOrWin32Path(p));
      invoke('validate-files-batch', {}, resolvedList.join('\n'));
    },

    createExclusiveProtectedFile(filePath, contents) {
      const resolved = resolveHostOrWin32Path(filePath);
      invoke('create-file', { HH_WINSEC_PATH: resolved }, contents);
    },

    writeProtectedFile(targetPath, contents, tempPath, backupPath) {
      const resolvedTarget = resolveHostOrWin32Path(targetPath);
      const suffix = tempPath && backupPath ? null : crypto.randomBytes(12).toString('hex');
      const resolvedTemp = tempPath
        ? resolveHostOrWin32Path(tempPath)
        : `${resolvedTarget}.${suffix}.tmp`;
      const resolvedBackup = backupPath
        ? resolveHostOrWin32Path(backupPath)
        : `${resolvedTarget}.${suffix}.bak`;
      invoke('write-atomic', {
        HH_WINSEC_PATH: resolvedTarget,
        HH_WINSEC_TEMP_PATH: resolvedTemp,
        HH_WINSEC_BACKUP_PATH: resolvedBackup,
      }, contents);
    },
  });
}
