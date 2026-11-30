import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { sha256Hex, timingSafeHashMatch, tryReadTenantToken } from '../crypto/secrets.mjs';
import { TenantRuntimeError } from './errors.mjs';
import { createWindowsSecurityBackend } from './windows-security.mjs';

const ZERO_UUID_D = '00000000-0000-0000-0000-000000000000';
const UUID_DASHED_RE = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
const MAX_TOKEN_FILE_BYTES = 260;

export { TenantRuntimeError, sha256Hex, timingSafeHashMatch, tryReadTenantToken };

/**
 * Runtime capability summary reported honestly by the current OS host.
 *
 * - `windowsCrossImplementationLockVerified`: Codex verified `acquireInstanceLock`
 *   interoperates bidirectionally with C# `FileStream(..., FileShare.None)` on both
 *   Windows and WSL.
 * - `supportsWindowsDacl`: Windows NTFS DACL creation, atomic protected writes, and
 *   read validation are implemented via `windows-security.mjs` (`DirectorySecurity` /
 *   `FileSecurity`, fail-closed whenever ACL verification fails or backend is disabled).
 * - `windowsDaclHostVerified`: Live Windows Node 24 NTFS execution/acceptance is owned by
 *   Windows CI / host verification (Linux/WSL runs cover unit & fail-closed checks).
 * - `supportsWin32JobTreeKill`: Child process tree termination on Windows remains unverified.
 */
export const PLATFORM_CAPABILITIES = Object.freeze({
  platform: process.platform,
  supportsUnixPrivateModes: process.platform !== 'win32',
  supportsCredentialPersistence: true,
  supportsWindowsDacl: true,
  windowsDaclHostVerified: false,
  instanceLockMechanism: process.platform === 'win32'
    ? 'win32-powershell-fileshare-none'
    : 'posix-flock-nofork',
  windowsCrossImplementationLockVerified: true,
  supportsWin32JobTreeKill: false,
});

function resolveForInput(targetPath) {
  if (process.platform === 'win32' || /^[A-Za-z]:[\\/]|^\\\\/.test(targetPath)) {
    return path.win32.resolve(targetPath);
  }
  return path.resolve(targetPath);
}

function dirnameForInput(resolvedPath) {
  if (process.platform === 'win32' || /^[A-Za-z]:[\\/]|^\\\\/.test(resolvedPath)) {
    return path.win32.dirname(resolvedPath);
  }
  return path.dirname(resolvedPath);
}

function windowsUnsupportedError() {
  return new TenantRuntimeError(
    500,
    'WINDOWS_ACL_UNSUPPORTED',
    'Windows NTFS DACL protection backend is disabled or unavailable; refusing to persist or trust unprotected private directories or credentials on disk.',
  );
}

/**
 * Native POSIX private-state security backend enforcing `0700` dirs, `O_CREAT | O_EXCL` `0600` files,
 * anti-symlink traversal checks, and `(mode & 0o066) === 0` verification.
 */
export const POSIX_SECURITY_BACKEND = Object.freeze({
  platform: 'posix',
  supported: true,

  ensurePrivateDirectory(dirPath) {
    const resolved = path.resolve(dirPath);
    ensureAncestorComponentsNotSymlinks(resolved);

    let stat = null;
    try {
      stat = fs.lstatSync(resolved);
    } catch (error) {
      if (error?.code !== 'ENOENT') throw error;
    }

    if (stat) {
      if (stat.isSymbolicLink() || !stat.isDirectory()) {
        throw new Error(`Private state directory path is invalid or a symbolic link: ${resolved}`);
      }
      return resolved;
    }

    fs.mkdirSync(resolved, { recursive: true, mode: 0o700 });
    const createdStat = fs.lstatSync(resolved);
    if (createdStat.isSymbolicLink() || !createdStat.isDirectory() || (createdStat.mode & 0o066) !== 0) {
      throw new TenantRuntimeError(
        500,
        'CREDENTIAL_PROTECTION_FAILED',
        `Created directory does not preserve private owner-only permissions: ${resolved}`,
      );
    }
    return resolved;
  },

  validatePrivateDirectoryPermissions(dirPath) {
    const resolved = path.resolve(dirPath);
    const stat = fs.lstatSync(resolved);
    if (stat.isSymbolicLink() || !stat.isDirectory()) {
      throw new Error('The private state directory must be a regular non-symlink directory.');
    }
    if ((stat.mode & 0o066) !== 0) {
      throw new Error('The private state directory must not be accessible by other users.');
    }
  },

  validatePrivateFilePermissions(filePath) {
    const stat = fs.lstatSync(filePath);
    if (stat.isSymbolicLink() || !stat.isFile()) {
      throw new Error('The protected state file must be a regular non-symlink file.');
    }
    if ((stat.mode & 0o066) !== 0) {
      throw new Error('The desktop credential file must not be readable by other users.');
    }
  },

  createExclusiveProtectedFile(filePath, contents) {
    const resolved = path.resolve(filePath);
    const fd = fs.openSync(
      resolved,
      fs.constants.O_WRONLY | fs.constants.O_CREAT | fs.constants.O_EXCL,
      0o600,
    );
    try {
      fs.writeFileSync(fd, contents, 'utf8');
      fs.fsyncSync(fd);
    } finally {
      fs.closeSync(fd);
    }
    try {
      POSIX_SECURITY_BACKEND.validatePrivateFilePermissions(resolved);
    } catch (error) {
      try {
        fs.unlinkSync(resolved);
      } catch {
        // Best-effort cleanup of unprotected file.
      }
      throw new TenantRuntimeError(
        500,
        'CREDENTIAL_PROTECTION_FAILED',
        error?.message ?? 'Created file failed private permission verification.',
        { cause: error },
      );
    }
  },
});

/**
 * Explicit fail-closed Windows security guard used when callers disable the NTFS DACL backend
 * (`windowsBackendAvailable: false`). Refuses directory creation or credential writes.
 */
export const UNSUPPORTED_WINDOWS_SECURITY_BACKEND = Object.freeze({
  platform: 'win32',
  supported: false,
  ensurePrivateDirectory() {
    throw windowsUnsupportedError();
  },
  validatePrivateDirectoryPermissions() {
    throw windowsUnsupportedError();
  },
  validatePrivateFilePermissions() {
    throw windowsUnsupportedError();
  },
  createExclusiveProtectedFile() {
    throw windowsUnsupportedError();
  },
  writeProtectedFile() {
    throw windowsUnsupportedError();
  },
});

/**
 * Resolve the active security backend (`POSIX_SECURITY_BACKEND` on POSIX; PowerShell/.NET NTFS
 * DACL backend via `createWindowsSecurityBackend` on `win32`; `UNSUPPORTED_WINDOWS_SECURITY_BACKEND`
 * when explicitly disabled). Never silently falls back to unprotected file operations on Windows.
 *
 * @param {{
 *   platform?: NodeJS.Platform,
 *   securityBackend?: typeof POSIX_SECURITY_BACKEND,
 *   windowsBackendAvailable?: boolean,
 *   windowsOptions?: Parameters<typeof createWindowsSecurityBackend>[0],
 * }} [options]
 */
export function resolveSecurityBackend(options = {}) {
  if (options?.securityBackend) {
    return options.securityBackend;
  }
  const targetPlatform = options?.platform ?? process.platform;
  if (targetPlatform === 'win32') {
    if (options?.windowsBackendAvailable === false) {
      return UNSUPPORTED_WINDOWS_SECURITY_BACKEND;
    }
    return createWindowsSecurityBackend(options?.windowsOptions);
  }
  return POSIX_SECURITY_BACKEND;
}

/**
 * Create a directory used solely for non-credential runtime lock files (`server-instance.lock`),
 * enforcing symlink checks across platforms (`0o700` on POSIX) without altering existing directories.
 * @param {string} dirPath
 * @returns {string}
 */
export function ensureLockDirectory(dirPath) {
  if (typeof dirPath !== 'string' || dirPath.trim().length === 0) {
    throw new Error('A directory path is required.');
  }
  const resolved = path.resolve(dirPath);
  ensureAncestorComponentsNotSymlinks(resolved);

  let stat = null;
  try {
    stat = fs.lstatSync(resolved);
  } catch (error) {
    if (error?.code !== 'ENOENT') throw error;
  }

  if (stat) {
    if (stat.isSymbolicLink() || !stat.isDirectory()) {
      throw new Error(`Lock directory path is invalid or a symbolic link: ${resolved}`);
    }
    return resolved;
  }

  if (process.platform === 'win32') {
    fs.mkdirSync(resolved, { recursive: true });
  } else {
    fs.mkdirSync(resolved, { recursive: true, mode: 0o700 });
  }
  return resolved;
}

/**
 * Validate and normalize a non-empty dashed UUID (`Guid:D` lowercase).
 * @param {unknown} value
 * @returns {string | null}
 */
export function normalizeGuidD(value) {
  if (typeof value !== 'string') return null;
  const trimmed = value.trim();
  if (!UUID_DASHED_RE.test(trimmed)) return null;
  const lower = trimmed.toLowerCase();
  return lower === ZERO_UUID_D ? null : lower;
}

/**
 * Format a non-empty UUID as lowercase 32-char hex (`Guid:N`).
 * @param {unknown} value
 * @returns {string}
 */
export function formatGuidN(value) {
  const normalized = normalizeGuidD(value);
  if (!normalized) {
    throw new Error('A non-empty UUID is required.');
  }
  return normalized.replaceAll('-', '');
}

/**
 * Create a private tenant state directory (`0700` on Unix, NTFS protected `DirectorySecurity` on Windows)
 * without silently changing permissions of an already-existing directory (`ServerDataDirectory.EnsureExists`).
 * Fails closed whenever Windows NTFS DACL security cannot be verified.
 * @param {string} dirPath
 * @param {Parameters<typeof resolveSecurityBackend>[0]} [options]
 * @returns {string}
 */
export function ensurePrivateDirectory(dirPath, options = {}) {
  if (typeof dirPath !== 'string' || dirPath.trim().length === 0) {
    throw new Error('A private state directory path is required.');
  }
  const backend = resolveSecurityBackend(options);
  return backend.ensurePrivateDirectory(resolveForInput(dirPath));
}

/**
 * Explicitly verify permissions on an existing private state directory (`0o066 === 0` on Unix;
 * no broad SID read/write/change permissions on Windows NTFS DACL).
 * @param {string} dirPath
 * @param {Parameters<typeof resolveSecurityBackend>[0]} [options]
 */
export function validatePrivateDirectoryPermissions(dirPath, options = {}) {
  const backend = resolveSecurityBackend(options);
  if (typeof backend.validatePrivateDirectoryPermissions !== 'function') {
    throw windowsUnsupportedError();
  }
  backend.validatePrivateDirectoryPermissions(resolveForInput(dirPath));
}

function ensureAncestorComponentsNotSymlinks(targetPath) {
  let cursor = path.dirname(targetPath);
  const root = path.parse(targetPath).root;
  while (cursor && cursor !== root) {
    try {
      const st = fs.lstatSync(cursor);
      if (st.isSymbolicLink()) {
        throw new Error(`Private state ancestor must not be a symbolic link: ${cursor}`);
      }
      if (!st.isDirectory()) {
        throw new Error(`Private state ancestor is not a directory: ${cursor}`);
      }
    } catch (error) {
      if (error?.code !== 'ENOENT') throw error;
    }
    const next = path.dirname(cursor);
    if (next === cursor) break;
    cursor = next;
  }
}

/**
 * Validate permissions of an existing credential or registry file (`DesktopTokenFile.ValidatePermissions`).
 * On Unix, rejects symlinks, non-regular files, and `0o066`. On Windows, validates NTFS DACL
 * rejecting `WorldSid`, `AuthenticatedUserSid`, and `BuiltinUsersSid` read/write/change access.
 * @param {string} filePath
 * @param {Parameters<typeof resolveSecurityBackend>[0]} [options]
 */
export function validatePrivateFilePermissions(filePath, options = {}) {
  const backend = resolveSecurityBackend(options);
  backend.validatePrivateFilePermissions(resolveForInput(filePath));
}

/**
 * Read an existing private token file (`64..256` chars, no whitespace, <= 260 bytes, `0600` / NTFS DACL)
 * or create it atomically with protected permissions matching `DesktopTokenFile.ReadOrCreate`.
 * Fails closed whenever Windows NTFS DACL security cannot be guaranteed.
 * @param {string} tokenFilePath
 * @param {(() => string) | null} [createToken]
 * @param {Parameters<typeof resolveSecurityBackend>[0]} [options]
 * @returns {string}
 */
export function readOrCreateDesktopToken(tokenFilePath, createToken = null, options = {}) {
  if (typeof tokenFilePath !== 'string' || tokenFilePath.trim().length === 0) {
    throw new Error('A desktop credential file path is required.');
  }
  const backend = resolveSecurityBackend(options);
  const resolved = resolveForInput(tokenFilePath);
  backend.ensurePrivateDirectory(dirnameForInput(resolved));

  if (!fs.existsSync(resolved)) {
    const token = createToken ? createToken() : crypto.randomBytes(32).toString('hex');
    validateTokenFormat(token);
    backend.createExclusiveProtectedFile(resolved, token);
    return token;
  }

  const stat = fs.lstatSync(resolved);
  if (stat.isSymbolicLink() || !stat.isFile() || stat.size > MAX_TOKEN_FILE_BYTES) {
    throw new Error('The desktop credential file is invalid.');
  }
  backend.validatePrivateFilePermissions(resolved);

  const existing = fs.readFileSync(resolved, 'utf8').trim();
  validateTokenFormat(existing);
  return existing;
}

function validateTokenFormat(token) {
  if (typeof token !== 'string' || token.length < 64 || token.length > 256 || /\s/.test(token)) {
    throw new Error(
      'The desktop credential file is invalid; it must contain a random token of at least 64 characters.',
    );
  }
}

/**
 * Atomically write a private file via protected temp file creation + ACL check + rename/replace
 * (`DesktopTokenFile.WriteProtectedAsync`). Fails closed whenever ACL enforcement fails.
 * @param {string} targetPath
 * @param {string} contents
 * @param {Parameters<typeof resolveSecurityBackend>[0]} [options]
 */
export function writeProtectedFile(targetPath, contents, options = {}) {
  const backend = resolveSecurityBackend(options);
  const resolved = resolveForInput(targetPath);
  const suffix = crypto.randomBytes(12).toString('hex');
  const tempPath = `${resolved}.${suffix}.tmp`;
  const backupPath = `${resolved}.${suffix}.bak`;

  if (typeof backend.writeProtectedFile === 'function') {
    backend.writeProtectedFile(resolved, contents, tempPath, backupPath);
    return;
  }

  backend.ensurePrivateDirectory(dirnameForInput(resolved));
  try {
    backend.createExclusiveProtectedFile(tempPath, contents);
    backend.validatePrivateFilePermissions(tempPath);
    fs.renameSync(tempPath, resolved);
    backend.validatePrivateFilePermissions(resolved);
  } finally {
    if (fs.existsSync(tempPath)) {
      try {
        fs.unlinkSync(tempPath);
      } catch {
        // Best-effort cleanup of temp file.
      }
    }
  }
}

/**
 * Generate a per-tenant desktop credential (`hht.<tenantId:N>.<hex64>`).
 * @param {string} tenantId
 * @returns {string}
 */
export function createDesktopTenantToken(tenantId) {
  return `hht.${formatGuidN(tenantId)}.${crypto.randomBytes(32).toString('hex')}`;
}

/**
 * Generate a per-tenant connector credential (`hhc.<tenantId:N>.<hex64>`).
 * @param {string} tenantId
 * @returns {string}
 */
export function createConnectorToken(tenantId) {
  return `hhc.${formatGuidN(tenantId)}.${crypto.randomBytes(32).toString('hex')}`;
}
