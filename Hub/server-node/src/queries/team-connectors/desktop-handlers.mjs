/**
 * Desktop RPC handler definition connecting `admin/GetTeamConnectorsAsync(System.Guid)`
 * to `createDesktopRpcDispatcher`, including tenant/storage error mapping and
 * capability-aware `ReceiverGroupWorkflows` projection.
 */
import { createAdminPrincipal } from '../../commands/principal.mjs';
import { BUSINESS_ERROR_CODES, BusinessError } from '../../contracts/errors.mjs';
import { TenantRuntimeError } from '../../tenant/errors.mjs';
import { projectDesktopConnectorsResult } from './views.mjs';

function mapTenantRuntimeError(error) {
  if (!(error instanceof TenantRuntimeError)) {
    return error;
  }

  const retryable = error.statusCode === 503;
  let code = BUSINESS_ERROR_CODES.ServiceUnreachable;
  if (error.code === 'VALIDATION_ERROR') {
    code = BUSINESS_ERROR_CODES.ValidationError;
  } else if (error.code === BUSINESS_ERROR_CODES.StorageBusy) {
    code = BUSINESS_ERROR_CODES.StorageBusy;
  } else if (typeof error.code === 'string' && error.code.length > 0 && error.statusCode === 409) {
    code = error.code;
  }

  const mapped = new BusinessError(code, error.message, {
    retryable,
    cause: error,
  });
  mapped.httpStatus = error.statusCode;
  return mapped;
}

function isPrincipalObject(value) {
  return value !== null
    && typeof value === 'object'
    && typeof value.isAdmin === 'boolean'
    && typeof value.canAccess === 'function';
}

function resolveDesktopPrincipal(handlerContext, { principalAccessor = null, defaultPrincipal = undefined, resolvePrincipal = null } = {}) {
  if (typeof resolvePrincipal === 'function') {
    return resolvePrincipal(handlerContext);
  }
  if (handlerContext?.principal !== undefined) {
    return handlerContext.principal;
  }
  if (handlerContext?.identity !== undefined) {
    const identity = handlerContext.identity;
    if (identity === null) {
      throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'Desktop authentication identity is missing.');
    }
    if (isPrincipalObject(identity)) {
      return identity;
    }
    if (typeof identity === 'object' && identity.tenantId && identity.clientId) {
      return createAdminPrincipal({
        principalId: typeof identity.principalId === 'string' && identity.principalId.length > 0
          ? identity.principalId
          : 'local-user',
        teamId: typeof identity.teamId === 'string' ? identity.teamId : null,
      });
    }
    throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'Desktop authentication identity is invalid.');
  }
  if (principalAccessor?.current) {
    return principalAccessor.current;
  }
  if (defaultPrincipal !== undefined) {
    return defaultPrincipal;
  }
  throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'An authenticated principal is required.');
}

async function runDesktopCall(handlerContext, authOptions, invoke) {
  try {
    const principal = await resolveDesktopPrincipal(handlerContext, authOptions);
    if (!principal) {
      throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'An authenticated principal is required.');
    }
    return await invoke(principal, handlerContext.cancellationToken);
  } catch (error) {
    throw mapTenantRuntimeError(error);
  }
}

/**
 * Create the allowlisted `admin/GetTeamConnectorsAsync(System.Guid)` desktop RPC handler descriptor.
 *
 * @param {ReturnType<import('./service.mjs').createTeamConnectorsQueryService>} service
 * @param {{
 *   principalAccessor?: { current: object | null } | null,
 *   defaultPrincipal?: object,
 *   resolvePrincipal?: (context: object) => unknown,
 * }} [authOptions]
 */
export function createTeamConnectorsDesktopHandler(service, authOptions = {}) {
  if (!service || typeof service !== 'object') {
    throw new TypeError('createTeamConnectorsDesktopHandler requires a team-connectors query service instance.');
  }

  return Object.freeze({
    service: 'admin',
    methodKey: 'GetTeamConnectorsAsync(System.Guid)',
    handle(args, context) {
      return runDesktopCall(context, authOptions, (principal, signal) => service.getTeamConnectors(args[0], { principal, signal }));
    },
    response(result, context) {
      return projectDesktopConnectorsResult(result, context.capabilities);
    },
  });
}

/**
 * Create Desktop RPC handlers for team-connectors queries (`admin/GetTeamConnectorsAsync(System.Guid)`).
 *
 * @param {{
 *   service: ReturnType<import('./service.mjs').createTeamConnectorsQueryService>,
 *   principalAccessor?: { current: object | null } | null,
 *   defaultPrincipal?: object,
 *   resolvePrincipal?: (context: object) => unknown,
 * }} config
 */
export function createTeamConnectorsDesktopHandlers({
  service,
  principalAccessor = null,
  defaultPrincipal = undefined,
  resolvePrincipal = null,
} = {}) {
  if (!service || typeof service !== 'object') {
    throw new TypeError('createTeamConnectorsDesktopHandlers requires a team-connectors query service instance.');
  }

  const authOptions = { principalAccessor, defaultPrincipal, resolvePrincipal };
  return Object.freeze([createTeamConnectorsDesktopHandler(service, authOptions)]);
}
