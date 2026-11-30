import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { BUSINESS_ERROR_CODES, BusinessError } from '../contracts/errors.mjs';

const PREFIX = 'v1.';
const KEY_BYTES = 32;
const NONCE_BYTES = 12;
const TAG_BYTES = 16;
const MAX_CIPHERTEXT_CHARS = 64 * 1024;
const STRICT_BASE64_RE = /^(?:[A-Za-z0-9+/]{4})*(?:[A-Za-z0-9+/]{2}==|[A-Za-z0-9+/]{3}=)?$/;
const HEX64_RE = /^[0-9a-fA-F]{64}$/;
const UUID32_RE = /^[0-9a-fA-F]{32}$/;
const TOKEN_SECRET_RE = /^[A-Za-z0-9_-]{32,128}$/;
const utf8Decoder = new TextDecoder('utf-8', { fatal: true });

/**
 * Compute lowercase SHA-256 hex digest of a UTF-8 string (`TenantCredential.Hash` / `Sha256TokenHasher`).
 * @param {string} value
 * @returns {string}
 */
export function sha256Hex(value) {
  return crypto.createHash('sha256').update(value, 'utf8').digest('hex');
}

/**
 * Constant-time comparison of a plaintext token against a stored SHA-256 hex digest.
 * @param {string} token
 * @param {string} expectedHexDigest
 * @returns {boolean}
 */
export function timingSafeHashMatch(token, expectedHexDigest) {
  if (typeof token !== 'string' || token.length > 512) return false;
  if (typeof expectedHexDigest !== 'string' || !HEX64_RE.test(expectedHexDigest)) return false;

  const computed = crypto.createHash('sha256').update(token, 'utf8').digest();
  const expected = Buffer.from(expectedHexDigest, 'hex');
  return crypto.timingSafeEqual(computed, expected);
}

/**
 * Parse a prefixed tenant token (`hht.<tenantId:N>.<secret>` or `hhc.<tenantId:N>.<secret>`).
 * Returns normalized lowercase dashed GUID or `null`.
 * @param {string | null | undefined} token
 * @param {'hht' | 'hhc'} prefix
 * @returns {string | null}
 */
export function tryReadTenantToken(token, prefix) {
  if (typeof token !== 'string' || token.length > 512) return null;
  const parts = token.split('.');
  if (parts.length !== 3 || parts[0] !== prefix) return null;
  if (!UUID32_RE.test(parts[1]) || parts[1] === '00000000000000000000000000000000') return null;
  if (!TOKEN_SECRET_RE.test(parts[2])) return null;

  const hex = parts[1].toLowerCase();
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

/**
 * Build UTF-8 AAD matching `DecisionSecretProtector.BuildAssociatedData`.
 * @param {string} providerId Dashed or N-format UUID
 * @param {string} fieldKey
 * @returns {Buffer}
 */
export function buildDecisionAad(providerId, fieldKey) {
  const normalizedId = normalizeUuidN(providerId, 'providerId');
  validateFieldKey(fieldKey, 128);
  return Buffer.from(`harnesshub.decision.credential.v1\n${normalizedId}\n${fieldKey}`, 'utf8');
}

/**
 * Build UTF-8 AAD matching `KeyVaultSecretProtector.BuildAssociatedData`.
 * @param {string} entryId Dashed or N-format UUID
 * @param {number} secretVersion Positive integer >= 1
 * @param {string} fieldKey
 * @returns {Buffer}
 */
export function buildKeyVaultAad(entryId, secretVersion, fieldKey) {
  const normalizedId = normalizeUuidN(entryId, 'entryId');
  if (!Number.isSafeInteger(secretVersion) || secretVersion < 1) {
    throw new RangeError('Secret version must be a positive integer.');
  }
  validateFieldKey(fieldKey, 64);
  return Buffer.from(`harnesshub.key-vault.secret.v1\n${normalizedId}\n${secretVersion}\n${fieldKey}`, 'utf8');
}

function normalizeUuidN(value, name) {
  if (typeof value !== 'string') {
    throw new TypeError(`${name} must be a UUID string.`);
  }
  const stripped = value.replaceAll('-', '').toLowerCase();
  if (!UUID32_RE.test(stripped) || stripped === '00000000000000000000000000000000') {
    throw new RangeError(`${name} must be a non-empty UUID.`);
  }
  return stripped;
}

function validateFieldKey(fieldKey, maxLen) {
  if (typeof fieldKey !== 'string' || fieldKey.length === 0 || fieldKey.length > maxLen) {
    throw new RangeError('A valid credential field key is required.');
  }
  for (let i = 0; i < fieldKey.length; i += 1) {
    const code = fieldKey.charCodeAt(i);
    if (code <= 0x1f || code === 0x7f) {
      throw new RangeError('Field key must not contain control characters.');
    }
  }
}

/**
 * Authenticated AES-256-GCM encryption backed by a private 32-byte (64-hex) key file outside the
 * tenant database directory. Wire-compatible with `PrivateFileAesGcmKeyStore.cs` (`v1.` format).
 */
export class PrivateFileAesGcmKeyStore {
  #keyFilePath;
  #missingKeyError;
  #invalidKeyFileError;
  #unreadableError;
  #cachedKey = null;

  /**
   * @param {string} keyFilePath
   * @param {{
   *   missingKeyError?: () => Error,
   *   invalidKeyFileError?: () => Error,
   *   unreadableError?: () => Error,
   * }} [errors]
   */
  constructor(keyFilePath, errors = {}) {
    if (typeof keyFilePath !== 'string' || keyFilePath.trim().length === 0) {
      throw new Error('A private key file path is required.');
    }
    this.#keyFilePath = path.resolve(keyFilePath);
    this.#missingKeyError = errors.missingKeyError ?? (() => new BusinessError(
      BUSINESS_ERROR_CODES.DecisionProviderConfigError,
      'The protection key is unavailable.',
    ));
    this.#invalidKeyFileError = errors.invalidKeyFileError ?? (() => new BusinessError(
      BUSINESS_ERROR_CODES.DecisionProviderConfigError,
      'The protection key file is missing, invalid or accessible by other users.',
    ));
    this.#unreadableError = errors.unreadableError ?? (() => new BusinessError(
      BUSINESS_ERROR_CODES.DecisionProviderConfigError,
      'The stored credential is unreadable with the current protection key.',
    ));
  }

  /**
   * Encrypt `plaintext` under `associatedData` (`Buffer`), returning a `v1.<base64>` envelope.
   * Creates the key file atomically with `0700`/`0600` permissions if absent.
   * @param {Buffer} associatedData
   * @param {string} plaintext
   * @returns {string}
   */
  protect(associatedData, plaintext) {
    if (typeof plaintext !== 'string') {
      throw new TypeError('plaintext must be a string.');
    }
    const encryptionKey = this.#getKey(true);
    const plain = Buffer.from(plaintext, 'utf8');
    const nonce = crypto.randomBytes(NONCE_BYTES);

    try {
      const cipher = crypto.createCipheriv('aes-256-gcm', encryptionKey, nonce, {
        authTagLength: TAG_BYTES,
      });
      cipher.setAAD(associatedData);
      const encrypted = Buffer.concat([cipher.update(plain), cipher.final()]);
      const tag = cipher.getAuthTag();
      const payload = Buffer.concat([nonce, tag, encrypted]);
      return PREFIX + payload.toString('base64');
    } finally {
      plain.fill(0);
      encryptionKey.fill(0);
      associatedData.fill(0);
    }
  }

  /**
   * Decrypt a `v1.<base64>` ciphertext under `associatedData` (`Buffer`).
   * Fails closed if the key file does not exist or permissions/tag fail validation.
   * @param {Buffer} associatedData
   * @param {string} ciphertext
   * @returns {string}
   */
  unprotect(associatedData, ciphertext) {
    if (
      typeof ciphertext !== 'string' ||
      ciphertext.length === 0 ||
      ciphertext.length > MAX_CIPHERTEXT_CHARS ||
      !ciphertext.startsWith(PREFIX)
    ) {
      associatedData.fill(0);
      throw this.#unreadableError();
    }

    const b64 = ciphertext.slice(PREFIX.length);
    if (b64.length % 4 !== 0 || !STRICT_BASE64_RE.test(b64)) {
      associatedData.fill(0);
      throw this.#unreadableError();
    }

    const payload = Buffer.from(b64, 'base64');
    if (payload.length < NONCE_BYTES + TAG_BYTES || payload.length - NONCE_BYTES - TAG_BYTES > MAX_CIPHERTEXT_CHARS) {
      associatedData.fill(0);
      throw this.#unreadableError();
    }

    const nonce = payload.subarray(0, NONCE_BYTES);
    const tag = payload.subarray(NONCE_BYTES, NONCE_BYTES + TAG_BYTES);
    const encrypted = payload.subarray(NONCE_BYTES + TAG_BYTES);

    let encryptionKey;
    try {
      encryptionKey = this.#getKey(false);
    } catch (error) {
      associatedData.fill(0);
      throw error;
    }

    let plain = Buffer.alloc(0);
    try {
      const decipher = crypto.createDecipheriv('aes-256-gcm', encryptionKey, nonce, {
        authTagLength: TAG_BYTES,
      });
      decipher.setAAD(associatedData);
      decipher.setAuthTag(tag);
      plain = Buffer.concat([decipher.update(encrypted), decipher.final()]);
      return utf8Decoder.decode(plain);
    } catch {
      throw this.#unreadableError();
    } finally {
      plain.fill(0);
      encryptionKey.fill(0);
      associatedData.fill(0);
    }
  }

  #getKey(create) {
    if (this.#cachedKey !== null) {
      return Buffer.from(this.#cachedKey);
    }

    if (fs.existsSync(this.#keyFilePath)) {
      this.#cachedKey = this.#readKeyFile();
      return Buffer.from(this.#cachedKey);
    }

    if (!create) {
      throw this.#missingKeyError();
    }

    this.#cachedKey = this.#createKeyFile();
    return Buffer.from(this.#cachedKey);
  }

  #readKeyFile() {
    this.#validatePermissions(this.#keyFilePath);
    let stat;
    let raw;
    try {
      stat = fs.lstatSync(this.#keyFilePath);
      if (stat.isSymbolicLink() || !stat.isFile()) {
        throw this.#invalidKeyFileError();
      }
      if (stat.size < KEY_BYTES * 2 || stat.size > KEY_BYTES * 2 + 8) {
        throw this.#invalidKeyFileError();
      }
      raw = fs.readFileSync(this.#keyFilePath, 'utf8').trim();
    } catch (error) {
      if (error instanceof BusinessError) throw error;
      throw this.#invalidKeyFileError();
    }

    if (raw.length !== KEY_BYTES * 2 || !HEX64_RE.test(raw)) {
      throw this.#invalidKeyFileError();
    }

    const bytes = Buffer.from(raw, 'hex');
    if (bytes.length !== KEY_BYTES) {
      bytes.fill(0);
      throw this.#invalidKeyFileError();
    }
    return bytes;
  }

  #createKeyFile() {
    const dir = path.dirname(this.#keyFilePath);
    if (!dir) throw this.#invalidKeyFileError();

    if (process.platform === 'win32') {
      fs.mkdirSync(dir, { recursive: true });
    } else {
      fs.mkdirSync(dir, { recursive: true, mode: 0o700 });
    }

    const generated = crypto.randomBytes(KEY_BYTES);
    const hexText = generated.toString('hex');
    const tempPath = `${this.#keyFilePath}.${crypto.randomBytes(16).toString('hex')}.tmp`;

    try {
      const fd = fs.openSync(
        tempPath,
        fs.constants.O_WRONLY | fs.constants.O_CREAT | fs.constants.O_EXCL,
        0o600,
      );
      try {
        fs.writeFileSync(fd, hexText, 'ascii');
        fs.fsyncSync(fd);
      } finally {
        fs.closeSync(fd);
      }

      try {
        // Hard-link without overwrite preserves existing key on concurrent first write.
        fs.linkSync(tempPath, this.#keyFilePath);
      } catch (error) {
        if (error && error.code === 'EEXIST') {
          generated.fill(0);
          return this.#readKeyFile();
        }
        // Fallback when filesystem does not support hard links (e.g., certain Windows mounts).
        if (!fs.existsSync(this.#keyFilePath)) {
          fs.renameSync(tempPath, this.#keyFilePath);
          return generated;
        }
        generated.fill(0);
        return this.#readKeyFile();
      }

      return generated;
    } finally {
      if (fs.existsSync(tempPath)) {
        try {
          fs.unlinkSync(tempPath);
        } catch {
          // Best-effort cleanup of temp key file.
        }
      }
    }
  }

  #validatePermissions(filePath) {
    if (process.platform === 'win32') {
      // Windows NTFS DACL check parity requires explicit ACL helper (planned in S2.2/S2.3).
      return;
    }
    let stat;
    try {
      stat = fs.lstatSync(filePath);
    } catch {
      throw this.#invalidKeyFileError();
    }
    if ((stat.mode & 0o066) !== 0) {
      throw this.#invalidKeyFileError();
    }
  }
}
