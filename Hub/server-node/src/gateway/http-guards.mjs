import path from 'node:path';
import {
  BUSINESS_LIMITS,
  CONTRACT_INFO,
  DESKTOP_PROTOCOL,
  TENANT_PROTOCOL,
} from '../contracts/constants.mjs';
import { formatUtcTimestamp } from '../contracts/json.mjs';
import { isLoopbackHostname, resolveDataDirectory } from '../config/server-settings.mjs';
import { TenantRuntimeError, normalizeGuidD } from '../tenant/index.mjs';

export const GATEWAY_BODY_LIMIT_BYTES = BUSINESS_LIMITS.commandBodyBytes; // 64 MiB
export const ENROLLMENT_BODY_LIMIT_BYTES = 4096;

/**
 * Hop-by-hop and internal headers excluded from forwarding in either direction (`TenantGateway.HopHeaders`).
 */
export const HOP_HEADERS = new Set([
  'connection',
  'keep-alive',
  'proxy-authenticate',
  'proxy-authorization',
  'te',
  'trailer',
  'transfer-encoding',
  'upgrade',
  'host',
  'content-length',
  TENANT_PROTOCOL.workerHeader.toLowerCase(),
  'forwarded',
  'x-forwarded-for',
  'x-forwarded-host',
  'x-forwarded-proto',
]);

function normalizeAllowedHostEntry(entry) {
  const lower = entry.trim().toLowerCase();
  if (!lower) return [];
  if (lower === '[::1]' || lower === '::1') return ['[::1]', '::1'];
  return [lower];
}

/**
 * Validate and normalize root gateway configuration matching `ServerSettings.Parse`.
 * Refuses insecure non-loopback `http://` listeners BEFORE creating data directories or locks.
 * @param {Record<string, unknown>} [options]
 */
export function normalizeGatewayConfig(options = {}) {
  const rawUrl = typeof options.serverUrl === 'string' && options.serverUrl.trim().length > 0
    ? options.serverUrl.trim()
    : 'http://127.0.0.1:0';

  let parsedUrl;
  try {
    parsedUrl = new URL(rawUrl);
  } catch {
    throw new Error('Configure one absolute HTTP(S) listener URL.');
  }

  if (
    (parsedUrl.protocol !== 'http:' && parsedUrl.protocol !== 'https:')
    || parsedUrl.username !== ''
    || parsedUrl.password !== ''
    || parsedUrl.pathname !== '/'
    || parsedUrl.search !== ''
    || parsedUrl.hash !== ''
  ) {
    throw new Error('Configure one absolute HTTP(S) listener URL.');
  }

  if (parsedUrl.protocol === 'http:' && !isLoopbackHostname(parsedUrl)) {
    throw new Error('Non-loopback listeners require HTTPS and a configured server certificate.');
  }

  if (parsedUrl.protocol === 'https:' && !options.httpsOptions) {
    throw new Error('HTTPS gateway listeners require httpsOptions with certificate/key configuration.');
  }

  const dataDirectory = resolveDataDirectory(
    typeof options.dataDirectory === 'string' ? options.dataDirectory : null,
    { platform: options.platform },
  );

  const tokenFile = path.resolve(
    typeof options.tokenFile === 'string' && options.tokenFile.trim().length > 0
      ? options.tokenFile.trim()
      : path.join(dataDirectory, 'desktop-access-token'),
  );

  const rawHosts = Array.isArray(options.allowedHosts)
    ? options.allowedHosts
    : ['127.0.0.1', 'localhost', '[::1]', parsedUrl.hostname];

  const allowedHosts = new Set();
  for (const item of rawHosts) {
    if (typeof item !== 'string') continue;
    for (const norm of normalizeAllowedHostEntry(item)) {
      allowedHosts.add(norm);
    }
  }

  const listenHost = parsedUrl.hostname.startsWith('[') && parsedUrl.hostname.endsWith(']')
    ? parsedUrl.hostname.slice(1, -1)
    : parsedUrl.hostname;
  const listenPort = parsedUrl.port ? Number(parsedUrl.port) : (parsedUrl.protocol === 'https:' ? 443 : 80);

  return Object.freeze({
    protocol: parsedUrl.protocol,
    serverUrl: rawUrl.replace(/\/+$/, ''),
    listenHost,
    listenPort,
    dataDirectory,
    tokenFile,
    allowedHosts,
  });
}

/**
 * Validate `Host` header hostname against allowlist and reject any non-empty `Origin` header
 * (`TenantGateway.ValidateHostAndOrigin`).
 * @param {import('node:http').IncomingMessage} req
 * @param {ReadonlySet<string>} allowedHosts
 */
export function validateHostAndOrigin(req, allowedHosts) {
  const originHeader = req.headers?.origin;
  if (typeof originHeader === 'string' && originHeader.length > 0) {
    throw new TenantRuntimeError(403, 'FORBIDDEN', 'The request Host or browser Origin is not allowed.');
  }
  if (Array.isArray(originHeader) && originHeader.some((v) => v.length > 0)) {
    throw new TenantRuntimeError(403, 'FORBIDDEN', 'The request Host or browser Origin is not allowed.');
  }

  const rawHost = req.headers?.host;
  if (typeof rawHost !== 'string' || rawHost.trim().length === 0 || /\s/.test(rawHost)) {
    throw new TenantRuntimeError(403, 'FORBIDDEN', 'The request Host or browser Origin is not allowed.');
  }

  let hostUrl;
  try {
    hostUrl = new URL(`http://${rawHost.trim()}`);
  } catch {
    throw new TenantRuntimeError(403, 'FORBIDDEN', 'The request Host or browser Origin is not allowed.');
  }

  if (
    hostUrl.username !== ''
    || hostUrl.password !== ''
    || hostUrl.pathname !== '/'
    || hostUrl.search !== ''
    || hostUrl.hash !== ''
  ) {
    throw new TenantRuntimeError(403, 'FORBIDDEN', 'The request Host or browser Origin is not allowed.');
  }

  const hostname = hostUrl.hostname.toLowerCase();
  if (!allowedHosts.has(hostname)) {
    throw new TenantRuntimeError(403, 'FORBIDDEN', 'The request Host or browser Origin is not allowed.');
  }
}

/**
 * Parse `Authorization: Bearer <token>` header matching `TenantGateway.Bearer`.
 * Rejects missing, non-Bearer, whitespace-containing, or >512 char values.
 * @param {import('node:http').IncomingMessage} req
 * @param {string} [missingCode]
 * @returns {string}
 */
export function parseBearerToken(req, missingCode = 'DESKTOP_UNAUTHORIZED') {
  const header = req.headers?.authorization;
  if (typeof header !== 'string' || header.trim().length === 0) {
    throw new TenantRuntimeError(401, missingCode, 'A bearer credential is required.');
  }
  const match = /^Bearer\s+(\S+)$/i.exec(header.trim());
  if (!match || match[1].length === 0 || match[1].length > 512) {
    throw new TenantRuntimeError(401, missingCode, 'A bearer credential is required.');
  }
  return match[1];
}

/**
 * Enforce `X-HarnessHub-Desktop-Version: 1` (`TenantGateway.RequireVersion`, HTTP 409).
 * @param {import('node:http').IncomingMessage} req
 */
export function requireDesktopVersion(req) {
  const actual = req.headers?.[DESKTOP_PROTOCOL.headers.version.toLowerCase()];
  if (actual !== DESKTOP_PROTOCOL.version) {
    throw new TenantRuntimeError(409, 'UNSUPPORTED_CONTRACT_VERSION', 'Desktop protocol version 1 is required.');
  }
}

/**
 * Parse mandatory `X-HarnessHub-Client-Id` non-empty UUID header (`TenantGateway.ClientId`).
 * @param {import('node:http').IncomingMessage} req
 * @returns {string}
 */
export function requireDesktopClientId(req) {
  const raw = req.headers?.[DESKTOP_PROTOCOL.headers.clientId.toLowerCase()];
  const normalized = normalizeGuidD(raw);
  if (!normalized) {
    throw new TenantRuntimeError(401, 'DESKTOP_UNAUTHORIZED', 'A stable client installation identity is required.');
  }
  return normalized;
}

/**
 * Parse Content-Length header when present; throws `422` if non-numeric/negative or `413` over `limitBytes`.
 * @param {import('node:http').IncomingMessage} req
 * @param {number} limitBytes
 * @param {string} limitMessage
 * @returns {number | null}
 */
export function validateContentLengthHeader(req, limitBytes, limitMessage) {
  const raw = req.headers?.['content-length'];
  if (raw === undefined) return null;
  const text = Array.isArray(raw) ? raw.join(',') : String(raw).trim();
  if (!/^\d+$/.test(text)) {
    throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'The request body could not be read.');
  }
  const length = Number(text);
  if (!Number.isSafeInteger(length)) {
    throw new TenantRuntimeError(413, 'PAYLOAD_TOO_LARGE', limitMessage);
  }
  if (length > limitBytes) {
    throw new TenantRuntimeError(413, 'PAYLOAD_TOO_LARGE', limitMessage);
  }
  return length;
}

/**
 * Read raw UTF-8 request body up to `maxBytes` strictly, aborting before exceeding budget.
 * @param {import('node:http').IncomingMessage} req
 * @param {number} maxBytes
 * @param {string} limitMessage
 * @returns {Promise<Buffer>}
 */
export function readBoundedBody(req, maxBytes, limitMessage) {
  validateContentLengthHeader(req, maxBytes, limitMessage);

  return new Promise((resolve, reject) => {
    const chunks = [];
    let total = 0;
    let settled = false;

    const cleanup = () => {
      req.off('data', onData);
      req.off('end', onEnd);
      req.off('error', onError);
      req.off('aborted', onAborted);
    };

    const fail = (err) => {
      if (settled) return;
      settled = true;
      cleanup();
      reject(err);
    };

    const onData = (chunk) => {
      total += chunk.length;
      if (total > maxBytes) {
        fail(new TenantRuntimeError(413, 'PAYLOAD_TOO_LARGE', limitMessage));
        return;
      }
      chunks.push(chunk);
    };

    const onEnd = () => {
      if (settled) return;
      settled = true;
      cleanup();
      resolve(Buffer.concat(chunks, total));
    };

    const onError = (err) => {
      if (err instanceof TenantRuntimeError) fail(err);
      else fail(new TenantRuntimeError(422, 'VALIDATION_ERROR', 'The request body could not be read.', { cause: err }));
    };

    const onAborted = () => {
      fail(new TenantRuntimeError(422, 'VALIDATION_ERROR', 'The request body could not be read.'));
    };

    req.on('data', onData);
    req.on('end', onEnd);
    req.on('error', onError);
    req.on('aborted', onAborted);
  });
}

function collectConnectionNamedHeaders(headers) {
  const extra = new Set();
  const rawConn = headers?.connection;
  const values = Array.isArray(rawConn) ? rawConn : typeof rawConn === 'string' ? [rawConn] : [];
  for (const val of values) {
    for (const token of val.split(',')) {
      const trimmed = token.trim().toLowerCase();
      if (trimmed) extra.add(trimmed);
    }
  }
  return extra;
}

/**
 * Filter hop-by-hop & forwarded headers from an inbound request and inject `X-HarnessHub-Worker-Key`.
 * Ensures a caller cannot smuggle or preserve a client-supplied worker key header.
 * @param {import('node:http').IncomingHttpHeaders} rawHeaders
 * @param {string} workerInternalKey
 * @param {number | null} contentLength
 * @returns {Record<string, string | string[]>}
 */
export function buildProxiedRequestHeaders(rawHeaders, workerInternalKey, contentLength = null) {
  const connectionNamed = collectConnectionNamedHeaders(rawHeaders);
  const out = {};
  for (const [key, value] of Object.entries(rawHeaders ?? {})) {
    const lower = key.toLowerCase();
    if (HOP_HEADERS.has(lower) || connectionNamed.has(lower)) continue;
    if (value !== undefined) {
      out[key] = value;
    }
  }
  if (contentLength !== null) {
    out['content-length'] = String(contentLength);
  }
  out[TENANT_PROTOCOL.workerHeader] = workerInternalKey;
  return out;
}

/**
 * Filter hop-by-hop headers from a worker response before writing downstream.
 * @param {import('node:http').IncomingHttpHeaders} rawHeaders
 * @returns {Record<string, string | string[]>}
 */
export function buildProxiedResponseHeaders(rawHeaders) {
  const connectionNamed = collectConnectionNamedHeaders(rawHeaders);
  const out = {};
  for (const [key, value] of Object.entries(rawHeaders ?? {})) {
    const lower = key.toLowerCase();
    if (HOP_HEADERS.has(lower) || connectionNamed.has(lower)) continue;
    if (value !== undefined) {
      out[key] = value;
    }
  }
  out['Cache-Control'] = 'no-store';
  return out;
}

/**
 * Build public root `MetaView` (`GET /api/v1/meta` without Authorization) aligned with `TenantGateway.PublicMeta`.
 * Unimplemented transport/update entries remain honestly disabled (`updates` omitted, `http/mcp/event_stream: false`)
 * until those Node server slices are delivered.
 * @param {{ updatesEnabled?: boolean, httpEnabled?: boolean, mcpEnabled?: boolean, eventStreamEnabled?: boolean }} [options]
 */
export function buildPublicMeta(options = {}) {
  const entries = {
    http: Boolean(options.httpEnabled ?? false),
    mcp: Boolean(options.mcpEnabled ?? false),
    a2a: false,
    event_stream: Boolean(options.eventStreamEnabled ?? false),
    delegation_retired: true,
  };
  if (options.updatesEnabled) {
    entries.updates = true;
  }

  return {
    product_name: CONTRACT_INFO.productName,
    application_version: CONTRACT_INFO.applicationVersion,
    contract_version: CONTRACT_INFO.version,
    hub_instance_id: null,
    server_time: formatUtcTimestamp(Date.now()),
    entries,
    limits: {
      page_default: BUSINESS_LIMITS.defaultPageSize,
      page_max: BUSINESS_LIMITS.maxPageSize,
      team_members: BUSINESS_LIMITS.teamMembers,
      active_runs_per_project: BUSINESS_LIMITS.activeRunsPerProject,
      root_task_descendants: BUSINESS_LIMITS.rootTaskDescendants,
      span_depth: BUSINESS_LIMITS.spanDepth,
      spans_per_run: BUSINESS_LIMITS.spansPerRun,
      command_body_bytes: BUSINESS_LIMITS.commandBodyBytes,
      attachment_bytes: BUSINESS_LIMITS.maxAttachmentBytes,
      inline_attachment_bytes: BUSINESS_LIMITS.maxInlineAttachmentBytes,
      attachments_per_message: BUSINESS_LIMITS.maxAttachmentsPerMessage,
      context_branches_per_message: 3,
      branch_context_chars: 32_000,
    },
    ui_capabilities: [],
    protocol_support: ['desktop/1', 'tenant-gateway/1'],
  };
}

/**
 * Parse and validate an origin-relative HTTP request target (rejects scheme/host smuggling and CRLF).
 * @param {string | undefined} rawUrl
 * @param {number} [errorStatus]
 * @param {string} [errorCode]
 * @returns {URL}
 */
export function parseRelativeRequestUrl(rawUrl, errorStatus = 404, errorCode = 'NOT_FOUND') {
  if (
    typeof rawUrl !== 'string'
    || !rawUrl.startsWith('/')
    || rawUrl.startsWith('//')
    || rawUrl.startsWith('/\\')
    || rawUrl.includes('\\')
    || /[\r\n\0]/.test(rawUrl)
  ) {
    throw new TenantRuntimeError(errorStatus, errorCode, 'The requested endpoint does not exist.');
  }
  try {
    const parsed = new URL(rawUrl, 'http://gateway.invalid');
    if (parsed.origin !== 'http://gateway.invalid') {
      throw new Error('Cross-origin path rejected.');
    }
    return parsed;
  } catch {
    throw new TenantRuntimeError(errorStatus, errorCode, 'The requested endpoint does not exist.');
  }
}
