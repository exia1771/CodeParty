/**
 * Worker-side HTTPS adapter for the fixed Hub desktop RPC boundary.
 *
 * This module owns only the `/desktop/v1` request/response mechanics: bounded body reads, protocol
 * version and capability negotiation, session touch/renew/release, probe projection, and dispatch
 * into the existing fixed RPC dispatcher. Authentication and tenant identity are supplied by the
 * already-authenticated worker through `authorize(request)`; this adapter never reads a bearer
 * token, trusts a client header, or creates a fake identity.
 */
import { BUSINESS_LIMITS } from '../../contracts/constants.mjs';
import { BusinessError, BUSINESS_ERROR_CODES, Fail } from '../../contracts/errors.mjs';
import { stringifyJsonPreservingRawNumbers } from '../../contracts/json.mjs';
import { DESKTOP_CONSTANTS, negotiateDesktopHeaders } from '../contracts/index.mjs';
import { projectMetaCapabilities } from '../rpc/projections.mjs';
import { createRequestId, errorEnvelope, internalError } from '../rpc/errors.mjs';
import { readRequestBody } from './body.mjs';
import { createDesktopSessionRegistry, parseDesktopSessionId, tryParseGuid, EMPTY_GUID } from './session.mjs';

const DESKTOP_PATH = DESKTOP_CONSTANTS.Path;

function header(request, name) {
  const value = request.headers[name.toLowerCase()];
  return Array.isArray(value) ? value[0] : value;
}

function unauthorized() {
  return new BusinessError(
    BUSINESS_ERROR_CODES.DesktopUnauthorized,
    'The desktop administration token is missing or invalid.',
  );
}

function isDesktopPath(pathname) {
  return pathname === DESKTOP_PATH || pathname.startsWith(`${DESKTOP_PATH}/`);
}

function requireVersion(request) {
  if (header(request, DESKTOP_CONSTANTS.VersionHeader) !== DESKTOP_CONSTANTS.Version) {
    throw new BusinessError(
      BUSINESS_ERROR_CODES.UnsupportedContractVersion,
      'The desktop protocol version is incompatible.',
    );
  }
}

function writeJson(response, status, body, requestId) {
  if (response.writableEnded || response.destroyed) return;
  let payload;
  try {
    payload = Buffer.from(stringifyJsonPreservingRawNumbers(body ?? null), 'utf8');
  } catch {
    payload = Buffer.from(
      JSON.stringify({
        request_id: requestId,
        error: {
          code: BUSINESS_ERROR_CODES.InternalError,
          message: 'An unexpected server error occurred.',
          details: null,
          retryable: false,
        },
      }),
      'utf8',
    );
    status = 500;
  }
  response.statusCode = status;
  response.setHeader('Content-Type', 'application/json; charset=utf-8');
  response.setHeader('X-Request-Id', requestId);
  response.setHeader('Cache-Control', 'no-store');
  response.setHeader('X-Content-Type-Options', 'nosniff');
  response.setHeader('Content-Length', payload.length);
  response.end(payload);
}

function writeError(response, error, requestId) {
  const envelope = errorEnvelope(error, { requestId });
  writeJson(response, envelope.status, envelope.body, requestId);
}

function methodNotAllowed(response, allow) {
  if (response.writableEnded || response.destroyed) return;
  response.statusCode = 405;
  response.setHeader('Allow', allow);
  response.setHeader('Cache-Control', 'no-store');
  response.setHeader('X-Content-Type-Options', 'nosniff');
  response.end();
}

async function resolveIdentity(authorize, request, fallbackRequestId) {
  const identity = await authorize(request);
  if (identity === null || typeof identity !== 'object' || Array.isArray(identity)) throw unauthorized();

  // The trusted worker context carries `DesktopTenantContext.TenantId` and the installation
  // client id as non-empty GUIDs. Normalize exactly like C# Guid values; malformed/empty fails 401.
  const tenantId = tryParseGuid(identity.tenantId);
  const clientId = tryParseGuid(identity.clientId);
  if (tenantId === null || tenantId === EMPTY_GUID || clientId === null || clientId === EMPTY_GUID) {
    throw unauthorized();
  }

  const requestId =
    typeof identity.requestId === 'string' && identity.requestId.length > 0
      ? identity.requestId
      : fallbackRequestId;

  return Object.freeze({
    ...identity,
    tenantId,
    clientId,
    requestId,
  });
}

function isObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function invalidProbe(what) {
  return new BusinessError(
    BUSINESS_ERROR_CODES.InternalError,
    `The desktop probe provider returned an invalid ${what} result.`,
  );
}

function validateProbeMeta(meta) {
  if (
    !isObject(meta) ||
    typeof meta.product_name !== 'string' ||
    typeof meta.application_version !== 'string' ||
    typeof meta.contract_version !== 'string' ||
    typeof meta.server_time !== 'string' ||
    !isObject(meta.entries) ||
    !isObject(meta.limits)
  ) {
    throw invalidProbe('meta');
  }
  return meta;
}

function validateApplicationInfo(info) {
  if (!isObject(info) || typeof info.product_name !== 'string' || typeof info.contract_version !== 'string') {
    throw invalidProbe('application info');
  }
  return info;
}

function projectProbeMeta(meta, capabilities) {
  const projected = projectMetaCapabilities(meta, capabilities);
  // C# ResponseOptions removes these MetaEntriesView fields when receiver group workflows are not
  // negotiated; DesktopMeta does not clear them as ordinary false capabilities.
  if (
    projected.entries !== null &&
    typeof projected.entries === 'object' &&
    !Array.isArray(projected.entries) &&
    capabilities.receiver_group_workflows !== true
  ) {
    projected.entries = { ...projected.entries };
    delete projected.entries.receiver_endpoint_profiles;
    delete projected.entries.receiver_directory_verify;
  }
  return projected;
}

function requestContext(identity, sessionId, capabilities, requestId, cancellationToken) {
  return Object.freeze({
    requestId,
    identity,
    tenantId: identity.tenantId,
    clientId: identity.clientId,
    sessionId,
    capabilities,
    cancellationToken,
  });
}

/**
 * @param {{
 *   dispatcher: { dispatchRaw: (service: string, body: Buffer, context: object) => Promise<{status:number, body:unknown}> },
 *   authorize: (request: import('node:http').IncomingMessage) => object | null | Promise<object | null>,
 *   getMeta: (context: object) => unknown | Promise<unknown>,
 *   getApplicationInfo: (context: object) => unknown | Promise<unknown>,
 *   sessions?: ReturnType<typeof createDesktopSessionRegistry>,
 *   maxBodyBytes?: number,
 *   onInternalError?: (error: unknown, context: object) => void
 * }} options
 */
export function createDesktopHttpAdapter({
  dispatcher,
  authorize,
  getMeta,
  getApplicationInfo,
  sessions = createDesktopSessionRegistry(),
  maxBodyBytes = BUSINESS_LIMITS.commandBodyBytes,
  onInternalError = null,
} = {}) {
  if (dispatcher === null || typeof dispatcher !== 'object' || typeof dispatcher.dispatchRaw !== 'function') {
    throw new TypeError('dispatcher with dispatchRaw is required.');
  }
  if (typeof authorize !== 'function') throw new TypeError('authorize must be a function.');
  if (typeof getMeta !== 'function') throw new TypeError('getMeta must be a function.');
  if (typeof getApplicationInfo !== 'function') throw new TypeError('getApplicationInfo must be a function.');
  if (!Number.isSafeInteger(maxBodyBytes) || maxBodyBytes <= 0) throw new TypeError('maxBodyBytes must be a positive integer.');
  if (sessions === null || typeof sessions !== 'object' || typeof sessions.touch !== 'function' || typeof sessions.release !== 'function') {
    throw new TypeError('sessions must be a desktop session registry.');
  }
  if (onInternalError !== null && typeof onInternalError !== 'function') {
    throw new TypeError('onInternalError must be a function or null.');
  }

  async function handleRequest(request, response) {
    const controller = new AbortController();
    const abort = () => {
      if (!controller.signal.aborted) controller.abort();
    };
    request.on('aborted', abort);
    request.on('close', () => {
      if (!request.complete) abort();
    });
    response.on('close', () => {
      // A client can abort after the request body was fully read but before the response is
      // finished; `request.complete` is already true in that case.
      if (!response.writableFinished) abort();
    });

    let requestId = createRequestId();
    response.setHeader('X-Request-Id', requestId);
    response.setHeader('Cache-Control', 'no-store');
    response.setHeader('X-Content-Type-Options', 'nosniff');

    try {
      const pathname = new URL(request.url ?? '/', 'http://desktop.local').pathname;
      if (!isDesktopPath(pathname)) {
        throw new BusinessError(BUSINESS_ERROR_CODES.NotFound, 'The requested endpoint does not exist.');
      }

      const identity = await resolveIdentity(authorize, request, requestId);
      requestId = identity.requestId;
      response.setHeader('X-Request-Id', requestId);
      requireVersion(request);

      const body = await readRequestBody(request, maxBodyBytes);
      const sessionId = parseDesktopSessionId(header(request, DESKTOP_CONSTANTS.SessionHeader));
      if (sessionId !== null) sessions.touch(sessionId);

      const capabilities = negotiateDesktopHeaders(request.headers).effectiveCapabilities;
      const context = requestContext(identity, sessionId, capabilities, requestId, controller.signal);
      const method = request.method ?? 'GET';

      if (pathname === `${DESKTOP_PATH}/connection`) {
        if (method !== 'GET') return methodNotAllowed(response, 'GET');
        const [meta, applicationInfo] = await Promise.all([getMeta(context), getApplicationInfo(context)]);
        const projectedMeta = projectProbeMeta(validateProbeMeta(meta), capabilities);
        return writeJson(
          response,
          200,
          {
            meta: projectedMeta,
            application_info: validateApplicationInfo(applicationInfo),
            tenant_id: identity.tenantId,
          },
          requestId,
        );
      }

      if (pathname === `${DESKTOP_PATH}/session/renew`) {
        if (method !== 'POST') return methodNotAllowed(response, 'POST');
        if (sessionId === null) throw Fail.validation('A desktop connection session is required.', 'desktop_session');
        sessions.renew(sessionId);
        return writeJson(response, 200, {}, requestId);
      }

      if (pathname === `${DESKTOP_PATH}/session`) {
        if (method !== 'DELETE') return methodNotAllowed(response, 'DELETE');
        if (sessionId === null) throw Fail.validation('A desktop connection session is required.', 'desktop_session');
        sessions.release(sessionId);
        return writeJson(response, 200, {}, requestId);
      }

      if (pathname.startsWith(`${DESKTOP_PATH}/rpc/`)) {
        if (method !== 'POST') return methodNotAllowed(response, 'POST');
        let service;
        try {
          service = decodeURIComponent(pathname.slice(`${DESKTOP_PATH}/rpc/`.length));
        } catch {
          throw new BusinessError(BUSINESS_ERROR_CODES.NotFound, 'Desktop service not found.');
        }
        if (service.length === 0 || service.includes('/')) {
          throw new BusinessError(BUSINESS_ERROR_CODES.NotFound, 'Desktop service not found.');
        }
        const result = await dispatcher.dispatchRaw(service, body, context);
        return writeJson(response, result.status, result.body, requestId);
      }

      throw new BusinessError(BUSINESS_ERROR_CODES.NotFound, 'The requested endpoint does not exist.');
    } catch (error) {
      if (controller.signal.aborted || error?.name === 'AbortError' || error?.code === 'ECONNRESET') {
        if (!response.writableEnded) response.destroy();
        return;
      }
      if (error instanceof BusinessError) {
        if (error.code === BUSINESS_ERROR_CODES.PayloadTooLarge) {
          response.shouldKeepAlive = false;
          request.resume();
        }
        if (!response.writableEnded) writeError(response, error, requestId);
        return;
      }
      if (onInternalError !== null) {
        try {
          onInternalError(error, { requestId });
        } catch {
          // Diagnostics must not replace the generic response.
        }
      }
      if (!response.writableEnded) writeError(response, internalError(), requestId);
    }
  }

  return Object.freeze({
    handleRequest,
    sessions,
    maxBodyBytes,
  });
}
