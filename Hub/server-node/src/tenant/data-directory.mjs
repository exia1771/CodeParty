import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { sha256Hex, timingSafeHashMatch, tryReadTenantToken } from '../crypto/secrets.mjs';

const ZERO_UUID_D = '00000000-0000-0000-0000-000000000000';
const UUID_DASHED_RE = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
const MAX_TOKEN_FILE_BYTES = 260;

export { sha256Hex, timingSafeHashMatch, tryReadTenantToken };

/**
 * Runtime capability summary reported honestly by the current OS host.
 * Windows NTFS DACL enforcement and Win32 FileShare.None / job-tree shutdown are
 * structurally mapped but remain unverified in Linux-only runs until Windows CI.
 */
export const PLATFORM_CAPABILITIES = Object.freeze({
  platform: process.platform,
  supportsUnixPrivateModes: process.platform !== 'win32',
  supportsWindowsDacl: false,
  instanceLockMechanism: process.platform === 'win32'
    ? 'win32-powershell-fileshare-none (unverified on Linux)'
    : 'posix-flock-nofork',
  supportsWin32JobTreeKill: false,
});

/**
 * Structured gateway / tenant-runtime failure carrying HTTP status and wire code,
 * matching `GatewayFailure` in `TenantRegistry.cs` / `TenantWorkers.cs`.
 */
export class TenantRuntimeError extends Error {
  /**
   * @param {number} statusCode
   * @param {string} code
   * @param {string} message
   * @param {{ cause?: unknown }} [options]
   */
  constructor(statusCode, code, message, options = {}) {
    super(message, options.cause !== undefined ? { cause: options.cause } : undefined);
    this.name = 'TenantRuntimeError';
    this.statusCode = statusCode;
    this.code = code;
  }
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
 * Create a private tenant state directory (`0700` on Unix) without silently changing
 * permissions of an already-existing directory (`ServerDataDirectory.EnsureExists`).
 * Rejects symlinks and non-directory targets.
 * @param {string} dirPath
 * @returns {string}
 */
export function ensurePrivateDirectory(dirPath) {
  if (typeof dirPath !== 'string' || dirPath.trim().length === 0) {
    throw new Error('A private state directory path is required.');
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
      throw new Error(`Private state directory path is invalid or a symbolic link: ${resolved}`);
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
 * On Unix, rejects symlinks, non-regular files, and any group/other read or write mode bits (`0o066`).
 * Windows NTFS DACL verification requires Windows host/CI execution.
 * @param {string} filePath
 */
export function validatePrivateFilePermissions(filePath) {
  const stat = fs.lstatSync(filePath);
  if (stat.isSymbolicLink() || !stat.isFile()) {
    throw new Error('The protected state file must be a regular non-symlink file.');
  }
  if (process.platform === 'win32') {
    return;
  }
  if ((stat.mode & 0o066) !== 0) {
    throw new Error('The desktop credential file must not be readable by other users.');
  }
}

/**
 * Read an existing private token file (`64..256` chars, no whitespace, <= 260 bytes, `0600`)
 * or create it atomically (`O_CREAT | O_EXCL`, `0600`) matching `DesktopTokenFile.ReadOrCreate`.
 * @param {string} tokenFilePath
 * @param {() => string} [createToken]
 * @returns {string}
 */
export function readOrCreateDesktopToken(tokenFilePath, createToken) {
  if (typeof tokenFilePath !== 'string' || tokenFilePath.trim().length === 0) {
    throw new Error('A desktop credential file path is required.');
  }
  const resolved = path.resolve(tokenFilePath);
  ensurePrivateDirectory(path.dirname(resolved));

  if (!fs.existsSync(resolved)) {
    const token = createToken ? createToken() : crypto.randomBytes(32).toString('hex');
    validateTokenFormat(token);

    const fd = fs.openSync(
      resolved,
      fs.constants.O_WRONLY | fs.constants.O_CREAT | fs.constants.O_EXCL,
      0o600,
    );
    try {
      fs.writeFileSync(fd, token, 'utf8');
      fs.fsyncSync(fd);
    } finally {
      fs.closeSync(fd);
    }
    return token;
  }

  const stat = fs.lstatSync(resolved);
  if (stat.isSymbolicLink() || !stat.isFile() || stat.size > MAX_TOKEN_FILE_BYTES) {
    throw new Error('The desktop credential file is invalid.');
  }
  validatePrivateFilePermissions(resolved);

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
 * Atomically write a private file via `0600` temp file + fsync + rename (`DesktopTokenFile.WriteProtectedAsync`).
 * @param {string} targetPath
 * @param {string} contents
 */
export function writeProtectedFile(targetPath, contents) {
  const resolved = path.resolve(targetPath);
  ensurePrivateDirectory(path.dirname(resolved));

  const tempPath = `${resolved}.${crypto.randomBytes(16).toString('hex')}.tmp`;
  try {
    const fd = fs.openSync(
      tempPath,
      fs.constants.O_WRONLY | fs.constants.O_CREAT | fs.constants.O_EXCL,
      0o600,
    );
    try {
      fs.writeFileSync(fd, contents, 'utf8');
      fs.fsyncSync(fd);
    } finally {
      fs.closeSync(fd);
    }
    fs.renameSync(tempPath, resolved);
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
