import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { formatUtcTimestamp, parseUtcTimestamp, strictParseJson } from '../contracts/json.mjs';
import {
  TenantRuntimeError,
  createDesktopTenantToken,
  ensurePrivateDirectory,
  formatGuidN,
  normalizeGuidD,
  readOrCreateDesktopToken,
  sha256Hex,
  timingSafeHashMatch,
  tryReadTenantToken,
  writeProtectedFile,
} from './data-directory.mjs';

export const MAX_TENANTS = 32;
const MAX_REGISTRY_BYTES = 1024 * 1024;
const HEX64_RE = /^[0-9a-fA-F]{64}$/;

/**
 * Private registry of enrolled client installations (`tenants.json` v1),
 * matching `TenantRegistry.cs`. Never opens or scans tenant SQLite databases or
 * orphaned un-enrolled directories.
 */
export class TenantRegistry {
  #root;
  #rootTokenHash;
  #tenants = new Map();
  #gate = Promise.resolve();

  /**
   * @param {{ dataDirectory: string, rootToken: string }} options
   */
  constructor(options) {
    if (!options || typeof options.dataDirectory !== 'string' || options.dataDirectory.trim().length === 0) {
      throw new Error('TenantRegistry requires a dataDirectory.');
    }
    if (typeof options.rootToken !== 'string' || options.rootToken.length === 0) {
      throw new Error('TenantRegistry requires a root enrollment token.');
    }

    this.#root = path.resolve(options.dataDirectory);
    this.#rootTokenHash = sha256Hex(options.rootToken);
    this.#loadFromDisk();
  }

  get dataDirectory() {
    return this.#root;
  }

  get registryFilePath() {
    return path.join(this.#root, 'tenants.json');
  }

  /**
   * Determine whether `token` matches the root gateway enrollment credential.
   * @param {string} token
   * @returns {boolean}
   */
  isEnrollmentToken(token) {
    return typeof token === 'string' && timingSafeHashMatch(token, this.#rootTokenHash);
  }

  /**
   * Find an enrolled tenant record by `tenantId`.
   * @param {string} tenantId
   * @returns {{ tenant_id: string, client_id: string, name: string, token_hash: string, enrollment_key_hash: string, created_at: string } | null}
   */
  find(tenantId) {
    const normalized = normalizeGuidD(tenantId);
    if (!normalized) return null;
    return this.#tenants.get(normalized) ?? null;
  }

  /**
   * Return an immutable snapshot array of enrolled tenants.
   * @returns {Array<{ tenant_id: string, client_id: string, name: string, token_hash: string, enrollment_key_hash: string, created_at: string }>}
   */
  snapshot() {
    return Array.from(this.#tenants.values());
  }

  /**
   * Authenticate a desktop `hht.<tenantId:N>.<secret>` token against both its client ID and
   * its SHA-256 hash stored in `tenants.json`.
   * @param {string} token
   * @param {string} clientId
   */
  authenticateDesktop(token, clientId) {
    const normalizedClientId = normalizeGuidD(clientId);
    if (!normalizedClientId || typeof token !== 'string') return null;

    const tenantId = tryReadTenantToken(token, 'hht');
    if (!tenantId) return null;

    const tenant = this.find(tenantId);
    if (!tenant || tenant.client_id !== normalizedClientId) return null;
    if (!timingSafeHashMatch(token, tenant.token_hash)) return null;
    return tenant;
  }

  /**
   * Compute isolated state directory `<root>/tenants/<tenantId:N>`.
   * @param {{ tenant_id: string }} tenant
   * @returns {string}
   */
  directoryFor(tenant) {
    return path.join(this.#root, 'tenants', formatGuidN(tenant.tenant_id));
  }

  /**
   * Compute isolated credential file `<root>/tenants/<tenantId:N>/desktop-access-token`.
   * @param {{ tenant_id: string }} tenant
   * @returns {string}
   */
  tokenFileFor(tenant) {
    return path.join(this.directoryFor(tenant), 'desktop-access-token');
  }

  /**
   * Read and validate a tenant's desktop access token file against registry metadata.
   * @param {{ tenant_id: string, token_hash: string }} tenant
   * @returns {string}
   */
  readToken(tenant) {
    const tokenPath = this.tokenFileFor(tenant);
    if (!fs.existsSync(tokenPath)) {
      throw new Error('A tenant credential file is missing.');
    }
    const token = readOrCreateDesktopToken(tokenPath);
    const tokenTenant = tryReadTenantToken(token, 'hht');
    if (tokenTenant !== tenant.tenant_id || !timingSafeHashMatch(token, tenant.token_hash)) {
      throw new Error('A tenant credential file does not match its registry entry.');
    }
    return token;
  }

  /**
   * Enroll a new tenant or idempotently recover credentials for an existing `client_id`
   * matching `TenantRegistry.EnrollAsync`.
   *
   * @param {{ client_id?: unknown, client_name?: unknown, enrollment_key?: unknown }} request
   * @param {string} credential
   * @returns {Promise<{ tenant_id: string, client_id: string, access_token: string, name: string }>}
   */
  async enroll(request, credential) {
    const clientId = normalizeGuidD(request?.client_id);
    const rawName = typeof request?.client_name === 'string' ? request.client_name.trim() : '';
    if (!clientId || rawName.length === 0 || rawName.length > 80 || hasControlChars(rawName)) {
      throw new TenantRuntimeError(
        422,
        'VALIDATION_ERROR',
        'A stable client ID and a name of 1–80 characters are required.',
      );
    }

    const enrollmentKey = request?.enrollment_key;
    if (
      typeof enrollmentKey !== 'string' ||
      enrollmentKey.length < 32 ||
      enrollmentKey.length > 256 ||
      /\s/.test(enrollmentKey)
    ) {
      throw new TenantRuntimeError(
        422,
        'VALIDATION_ERROR',
        'A private enrollment key of at least 32 characters is required.',
      );
    }

    return this.#withGate(async () => {
      const rootCredential = this.isEnrollmentToken(credential);
      const authorizedTenant = this.authenticateDesktop(credential, clientId);
      if (!rootCredential && !authorizedTenant) {
        throw new TenantRuntimeError(
          401,
          'DESKTOP_UNAUTHORIZED',
          'The enrollment credential does not authorize this client installation.',
        );
      }

      let existing = null;
      for (const candidate of this.#tenants.values()) {
        if (candidate.client_id === clientId) {
          existing = candidate;
          break;
        }
      }

      if (existing) {
        if (!timingSafeHashMatch(enrollmentKey, existing.enrollment_key_hash)) {
          throw new TenantRuntimeError(
            403,
            'DESKTOP_UNAUTHORIZED',
            'This client installation does not hold the original enrollment proof.',
          );
        }
        return {
          tenant_id: existing.tenant_id,
          client_id: existing.client_id,
          access_token: this.readToken(existing),
          name: existing.name,
        };
      }

      if (!rootCredential) {
        throw new TenantRuntimeError(
          403,
          'FORBIDDEN',
          'This credential cannot create another client tenant.',
        );
      }

      if (this.#tenants.size >= MAX_TENANTS) {
        throw new TenantRuntimeError(
          429,
          'TENANT_LIMIT_REACHED',
          'The server has reached its configured tenant capacity.',
        );
      }

      const tenantId = crypto.randomUUID().toLowerCase();
      const token = createDesktopTenantToken(tenantId);
      const tenant = Object.freeze({
        tenant_id: tenantId,
        client_id: clientId,
        name: rawName,
        token_hash: sha256Hex(token),
        enrollment_key_hash: sha256Hex(enrollmentKey),
        created_at: formatUtcTimestamp(Date.now()),
      });

      ensurePrivateDirectory(path.join(this.#root, 'tenants'));
      ensurePrivateDirectory(this.directoryFor(tenant));
      writeProtectedFile(this.tokenFileFor(tenant), token);

      // Publish durable registry before exposing tenant in memory so interrupted
      // enrollments never attach orphaned directories to future requests.
      const records = Array.from(this.#tenants.values())
        .concat(tenant)
        .sort((a, b) => parseUtcTimestamp(a.created_at) - parseUtcTimestamp(b.created_at));
      const filePayload = JSON.stringify({ version: 1, tenants: records });
      writeProtectedFile(this.registryFilePath, filePayload);

      this.#tenants.set(tenantId, tenant);
      return {
        tenant_id: tenant.tenant_id,
        client_id: tenant.client_id,
        access_token: token,
        name: tenant.name,
      };
    });
  }

  #loadFromDisk() {
    const filePath = this.registryFilePath;
    if (!fs.existsSync(filePath)) return;

    const stat = fs.lstatSync(filePath);
    if (stat.isSymbolicLink() || !stat.isFile() || stat.size > MAX_REGISTRY_BYTES) {
      throw new Error('Tenant registry is invalid.');
    }

    const raw = fs.readFileSync(filePath, 'utf8');
    let parsed;
    try {
      parsed = strictParseJson(raw);
    } catch (error) {
      throw new Error('Tenant registry is invalid.', { cause: error });
    }

    if (
      !parsed ||
      typeof parsed !== 'object' ||
      parsed.version !== 1 ||
      !Array.isArray(parsed.tenants) ||
      parsed.tenants.length > MAX_TENANTS
    ) {
      throw new Error('Tenant registry version or size is invalid.');
    }

    const seenClients = new Set();
    for (const rawRecord of parsed.tenants) {
      const tenantId = normalizeGuidD(rawRecord?.tenant_id);
      const clientId = normalizeGuidD(rawRecord?.client_id);
      const name = typeof rawRecord?.name === 'string' ? rawRecord.name.trim() : '';
      const tokenHash = rawRecord?.token_hash;
      const enrollmentKeyHash = rawRecord?.enrollment_key_hash;
      const createdAt = rawRecord?.created_at;

      if (
        !tenantId ||
        !clientId ||
        seenClients.has(clientId) ||
        this.#tenants.has(tenantId) ||
        name.length === 0 ||
        name.length > 80 ||
        hasControlChars(name) ||
        typeof tokenHash !== 'string' ||
        !HEX64_RE.test(tokenHash) ||
        typeof enrollmentKeyHash !== 'string' ||
        !HEX64_RE.test(enrollmentKeyHash) ||
        typeof createdAt !== 'string'
      ) {
        throw new Error('Tenant registry contains invalid or duplicate identities.');
      }

      // Enforce valid contract timestamp format.
      const normalizedCreatedAt = formatUtcTimestamp(parseUtcTimestamp(createdAt));
      seenClients.add(clientId);

      const tenant = Object.freeze({
        tenant_id: tenantId,
        client_id: clientId,
        name,
        token_hash: tokenHash.toLowerCase(),
        enrollment_key_hash: enrollmentKeyHash.toLowerCase(),
        created_at: normalizedCreatedAt,
      });

      this.readToken(tenant);
      this.#tenants.set(tenantId, tenant);
    }
  }

  async #withGate(fn) {
    let release;
    const gateAcquired = new Promise((resolve) => {
      release = resolve;
    });
    const prior = this.#gate;
    this.#gate = gateAcquired;
    await prior;
    try {
      return await fn();
    } finally {
      release();
    }
  }
}

function hasControlChars(text) {
  for (let i = 0; i < text.length; i += 1) {
    const code = text.charCodeAt(i);
    if (code <= 0x1f || code === 0x7f) return true;
  }
  return false;
}
