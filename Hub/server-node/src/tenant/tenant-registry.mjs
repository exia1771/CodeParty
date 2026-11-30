import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { formatUtcTimestamp, parseUtcTimestamp, strictParseJson } from '../contracts/json.mjs';
import {
  TenantRuntimeError,
  createDesktopTenantToken,
  formatGuidN,
  normalizeGuidD,
  readOrCreateDesktopToken,
  resolveSecurityBackend,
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
 * orphaned un-enrolled directories, and fails closed if the OS security backend cannot
 * guarantee private ACL protection on credentials or registry files.
 */
export class TenantRegistry {
  #root;
  #rootTokenHash;
  #securityOptions;
  #securityBackend;
  #tenants = new Map();
  #gate = Promise.resolve();

  /**
   * @param {{
   *   dataDirectory: string,
   *   rootToken: string,
   *   platform?: NodeJS.Platform,
   *   securityBackend?: ReturnType<typeof resolveSecurityBackend>,
   *   windowsBackendAvailable?: boolean,
   *   windowsOptions?: Parameters<typeof resolveSecurityBackend>[0]['windowsOptions'],
   * }} options
   */
  constructor(options) {
    if (!options || typeof options.dataDirectory !== 'string' || options.dataDirectory.trim().length === 0) {
      throw new Error('TenantRegistry requires a dataDirectory.');
    }
    if (typeof options.rootToken !== 'string' || options.rootToken.length === 0) {
      throw new Error('TenantRegistry requires a root enrollment token.');
    }

    this.#securityOptions = Object.freeze({
      platform: options.platform,
      securityBackend: options.securityBackend,
      windowsBackendAvailable: options.windowsBackendAvailable,
      windowsOptions: options.windowsOptions,
    });
    this.#securityBackend = resolveSecurityBackend(this.#securityOptions);
    if (!this.#securityBackend.supported) {
      // Trigger the backend's structured unsupported-platform error immediately before trusting or writing disk state.
      this.#securityBackend.validatePrivateFilePermissions(path.resolve(options.dataDirectory, 'tenants.json'));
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

  isEnrollmentToken(token) {
    return typeof token === 'string' && timingSafeHashMatch(token, this.#rootTokenHash);
  }

  find(tenantId) {
    const normalized = normalizeGuidD(tenantId);
    if (!normalized) return null;
    return this.#tenants.get(normalized) ?? null;
  }

  snapshot() {
    return Array.from(this.#tenants.values());
  }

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

  directoryFor(tenant) {
    return path.join(this.#root, 'tenants', formatGuidN(tenant.tenant_id));
  }

  tokenFileFor(tenant) {
    return path.join(this.directoryFor(tenant), 'desktop-access-token');
  }

  readToken(tenant) {
    const tokenPath = this.tokenFileFor(tenant);
    if (!fs.existsSync(tokenPath)) {
      throw new Error('A tenant credential file is missing.');
    }
    const token = readOrCreateDesktopToken(tokenPath, null, this.#securityOptions);
    const tokenTenant = tryReadTenantToken(token, 'hht');
    if (tokenTenant !== tenant.tenant_id || !timingSafeHashMatch(token, tenant.token_hash)) {
      throw new Error('A tenant credential file does not match its registry entry.');
    }
    return token;
  }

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

      this.#securityBackend.ensurePrivateDirectory(path.join(this.#root, 'tenants'));
      this.#securityBackend.ensurePrivateDirectory(this.directoryFor(tenant));
      writeProtectedFile(this.tokenFileFor(tenant), token, this.#securityOptions);

      // Publish durable registry before exposing tenant in memory so interrupted
      // enrollments never attach orphaned directories to future requests.
      const records = Array.from(this.#tenants.values())
        .concat(tenant)
        .sort((a, b) => parseUtcTimestamp(a.created_at) - parseUtcTimestamp(b.created_at));
      const filePayload = JSON.stringify({ version: 1, tenants: records });
      writeProtectedFile(this.registryFilePath, filePayload, this.#securityOptions);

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

    this.#securityBackend.validatePrivateFilePermissions(filePath);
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

    const candidates = [];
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
        candidates.some((c) => c.tenant_id === tenantId) ||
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

      const normalizedCreatedAt = formatUtcTimestamp(parseUtcTimestamp(createdAt));
      seenClients.add(clientId);

      candidates.push(Object.freeze({
        tenant_id: tenantId,
        client_id: clientId,
        name,
        token_hash: tokenHash.toLowerCase(),
        enrollment_key_hash: enrollmentKeyHash.toLowerCase(),
        created_at: normalizedCreatedAt,
      }));
    }

    for (const tenant of candidates) {
      if (!fs.existsSync(this.tokenFileFor(tenant))) {
        throw new Error('A tenant credential file is missing.');
      }
    }

    if (typeof this.#securityBackend.validatePrivateFilesBatch === 'function') {
      this.#securityBackend.validatePrivateFilesBatch(candidates.map((t) => this.tokenFileFor(t)));
    }

    for (const tenant of candidates) {
      if (typeof this.#securityBackend.validatePrivateFilesBatch === 'function') {
        this.#readVerifiedTokenContent(tenant);
      } else {
        this.readToken(tenant);
      }
      this.#tenants.set(tenant.tenant_id, tenant);
    }
  }

  #readVerifiedTokenContent(tenant) {
    const tokenPath = this.tokenFileFor(tenant);
    const stat = fs.lstatSync(tokenPath);
    if (stat.isSymbolicLink() || !stat.isFile() || stat.size > 260) {
      throw new Error('The desktop credential file is invalid.');
    }
    const token = fs.readFileSync(tokenPath, 'utf8').trim();
    if (token.length < 64 || token.length > 256 || /\s/.test(token)) {
      throw new Error('A tenant credential file does not match its registry entry.');
    }
    const tokenTenant = tryReadTenantToken(token, 'hht');
    if (tokenTenant !== tenant.tenant_id || !timingSafeHashMatch(token, tenant.token_hash)) {
      throw new Error('A tenant credential file does not match its registry entry.');
    }
    return token;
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
