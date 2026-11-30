/**
 * Desktop RPC handler definitions connecting S2.5 project/member/team read queries
 * to `createDesktopRpcDispatcher`, including CLR parameter alignment, tenant/storage
 * error mapping, and capability-aware response projections.
 */
import { createAdminPrincipal } from '../../commands/principal.mjs';
import { BUSINESS_ERROR_CODES, BusinessError } from '../../contracts/errors.mjs';
import { TenantRuntimeError } from '../../tenant/errors.mjs';
import { projectDesktopMembersResult, projectDesktopProjectsResult } from './views.mjs';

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
 * Create the allowlisted `queries/GetBranchMembersAsync(System.Guid,System.Guid)`
 * desktop RPC handler descriptor.
 *
 * @param {ReturnType<import('./service.mjs').createProjectQueryService>} service
 * @param {{
 *   principalAccessor?: { current: object | null },
 *   defaultPrincipal?: object,
 *   resolvePrincipal?: (context: object) => unknown,
 * }} [authOptions]
 */
export function createBranchMembersDesktopHandler(service, authOptions = {}) {
  return Object.freeze({
    service: 'queries',
    methodKey: 'GetBranchMembersAsync(System.Guid,System.Guid)',
    handle(args, context) {
      return runDesktopCall(context, authOptions, (principal, signal) => service.getBranchMembers(args[0], args[1], { principal, signal }));
    },
    response(result, context) {
      return projectDesktopMembersResult(result, context.capabilities);
    },
  });
}

/**
 * Create Desktop RPC handlers for the S2.5 project/member/team queries:
 * - `queries/GetProjectsAsync(System.Boolean)`
 * - `queries/GetMembersAsync(System.Guid)`
 * - `queries/GetMemberStatusAsync(System.Guid,System.Guid)`
 * - `admin/GetTeamsAsync()`
 * - `admin/GetArchivedProjectsAsync(System.Guid)`
 *
 * Pass `includeBranchMembers: true` to also include `queries/GetBranchMembersAsync(System.Guid,System.Guid)`.
 *
 * @param {{
 *   service: ReturnType<import('./service.mjs').createProjectQueryService>,
 *   principalAccessor?: { current: object | null },
 *   defaultPrincipal?: object,
 *   resolvePrincipal?: (context: object) => unknown,
 *   includeBranchMembers?: boolean,
 * }} config
 */
export function createProjectQueryDesktopHandlers({
  service,
  principalAccessor = null,
  defaultPrincipal = undefined,
  resolvePrincipal = null,
  includeBranchMembers = false,
} = {}) {
  if (!service || typeof service !== 'object') {
    throw new TypeError('createProjectQueryDesktopHandlers requires a project query service instance.');
  }

  const authOptions = { principalAccessor, defaultPrincipal, resolvePrincipal };

  const handlers = [
    Object.freeze({
      service: 'queries',
      methodKey: 'GetProjectsAsync(System.Boolean)',
      // CLR signature places CancellationToken at index 0 and includeTaskConversations at index 1.
      handle(args, context) {
        return runDesktopCall(context, authOptions, (principal, signal) => service.getProjects({
          includeTaskConversations: Boolean(args[1]),
          principal,
          signal,
        }));
      },
      response(result, context) {
        return projectDesktopProjectsResult(result, context.capabilities);
      },
    }),
    Object.freeze({
      service: 'queries',
      methodKey: 'GetMembersAsync(System.Guid)',
      handle(args, context) {
        return runDesktopCall(context, authOptions, (principal, signal) => service.getMembers(args[0], { principal, signal }));
      },
      response(result, context) {
        return projectDesktopMembersResult(result, context.capabilities);
      },
    }),
    Object.freeze({
      service: 'queries',
      methodKey: 'GetMemberStatusAsync(System.Guid,System.Guid)',
      handle(args, context) {
        return runDesktopCall(context, authOptions, (principal, signal) => service.getMemberStatus(args[0], args[1], { principal, signal }));
      },
      response: 'json',
    }),
    Object.freeze({
      service: 'admin',
      methodKey: 'GetTeamsAsync()',
      handle(_args, context) {
        return runDesktopCall(context, authOptions, (principal, signal) => service.getTeams({ principal, signal }));
      },
      response: 'json',
    }),
    Object.freeze({
      service: 'admin',
      methodKey: 'GetArchivedProjectsAsync(System.Guid)',
      handle(args, context) {
        return runDesktopCall(context, authOptions, (principal, signal) => service.getArchivedProjects(args[0], { principal, signal }));
      },
      response(result, context) {
        return projectDesktopProjectsResult(result, context.capabilities);
      },
    }),
  ];

  if (includeBranchMembers) {
    handlers.push(createBranchMembersDesktopHandler(service, authOptions));
  }

  return Object.freeze(handlers);
}
