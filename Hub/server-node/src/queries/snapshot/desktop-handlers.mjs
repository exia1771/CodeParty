/**
 * Desktop RPC handler registration for `queries/GetSnapshotAsync(System.Guid)`,
 * including administrator/custom principal resolution, tenant storage error mapping,
 * and WPF capability-aware response projection.
 */
import { createAdminPrincipal } from '../../commands/principal.mjs';
import { BUSINESS_ERROR_CODES, BusinessError } from '../../contracts/errors.mjs';
import { TenantRuntimeError } from '../../tenant/errors.mjs';
import { projectDesktopSnapshotResult } from './views.mjs';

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

function resolveDesktopPrincipal(
  handlerContext,
  { principalAccessor = null, defaultPrincipal = undefined, resolvePrincipal = null } = {},
) {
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

/**
 * Create the allowlisted `queries/GetSnapshotAsync(System.Guid)` Desktop RPC handler.
 *
 * @param {ReturnType<import('./service.mjs').createSnapshotQueryService>} service
 * @param {{
 *   principalAccessor?: { current: object | null } | null,
 *   defaultPrincipal?: object,
 *   resolvePrincipal?: (context: object) => unknown,
 * }} [authOptions]
 */
export function createSnapshotDesktopHandler(service, authOptions = {}) {
  if (!service || typeof service.getSnapshot !== 'function') {
    throw new TypeError('createSnapshotDesktopHandler requires a snapshot query service instance.');
  }

  return Object.freeze({
    service: 'queries',
    methodKey: 'GetSnapshotAsync(System.Guid)',
    async handle(args, context) {
      try {
        const principal = await resolveDesktopPrincipal(context, authOptions);
        if (!principal) {
          throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'An authenticated principal is required.');
        }
        return await service.getSnapshot(args[0], {
          principal,
          signal: context.cancellationToken,
        });
      } catch (error) {
        throw mapTenantRuntimeError(error);
      }
    },
    response(result, context) {
      return projectDesktopSnapshotResult(result, context.capabilities);
    },
  });
}

/**
 * Convenience wrapper returning `[createSnapshotDesktopHandler(...)]`.
 * Accepts either a service instance or `{ service, principalAccessor, defaultPrincipal, resolvePrincipal }`.
 */
export function createSnapshotDesktopHandlers(serviceOrConfig, authOptions = {}) {
  if (serviceOrConfig && typeof serviceOrConfig.getSnapshot === 'function') {
    return Object.freeze([createSnapshotDesktopHandler(serviceOrConfig, authOptions)]);
  }
  if (!serviceOrConfig || typeof serviceOrConfig !== 'object' || !serviceOrConfig.service) {
    throw new TypeError('createSnapshotDesktopHandlers requires a snapshot query service or { service }.');
  }
  const { service, ...rest } = serviceOrConfig;
  return Object.freeze([createSnapshotDesktopHandler(service, rest)]);
}
