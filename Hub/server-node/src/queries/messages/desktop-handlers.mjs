/**
 * Desktop RPC registration for `queries/GetMessagesAsync(System.Guid,System.String,System.Nullable`1[System.Guid])`.
 *
 * The handler resolves the already-authenticated desktop identity to the local administrator
 * principal (the desktop host's `UserAdmin`), returns the C# `PageResult<MessageView>` shape, and
 * leaves the optional message-receipt/history-card envelope to the shared `message_page`
 * projection. `historyCards` is always an object when receipts are negotiated, matching C#'s
 * empty-dictionary behavior for thread reads and non-admin callers.
 */
import { createAdminPrincipal } from '../../commands/principal.mjs';
import { BUSINESS_ERROR_CODES, BusinessError } from '../../contracts/errors.mjs';
import { TenantRuntimeError } from '../../tenant/errors.mjs';

function mapTenantRuntimeError(error) {
  if (!(error instanceof TenantRuntimeError)) return error;

  const retryable = error.statusCode === 503;
  let code = BUSINESS_ERROR_CODES.ServiceUnreachable;
  if (error.code === 'VALIDATION_ERROR') {
    code = BUSINESS_ERROR_CODES.ValidationError;
  } else if (error.code === BUSINESS_ERROR_CODES.StorageBusy) {
    code = BUSINESS_ERROR_CODES.StorageBusy;
  } else if (typeof error.code === 'string' && error.code.length > 0 && error.statusCode === 409) {
    code = error.code;
  }

  const mapped = new BusinessError(code, error.message, { retryable, cause: error });
  mapped.httpStatus = error.statusCode;
  return mapped;
}

function isPrincipalObject(value) {
  return value !== null
    && typeof value === 'object'
    && typeof value.isAdmin === 'boolean'
    && typeof value.canAccess === 'function';
}

function resolveDesktopPrincipal(handlerContext) {
  if (handlerContext?.principal !== undefined) {
    return handlerContext.principal;
  }
  if (handlerContext?.identity !== undefined) {
    const identity = handlerContext.identity;
    if (identity === null) {
      throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'Desktop authentication identity is missing.');
    }
    if (isPrincipalObject(identity)) return identity;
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
  throw new BusinessError(BUSINESS_ERROR_CODES.Unauthenticated, 'An authenticated principal is required.');
}

/**
 * @param {ReturnType<import('./service.mjs').createMessageQueryService>} service
 */
export function createMessagesDesktopHandler(service) {
  if (!service || typeof service.getMessages !== 'function') {
    throw new TypeError('createMessagesDesktopHandler requires a message query service instance.');
  }

  return Object.freeze({
    service: 'queries',
    methodKey: 'GetMessagesAsync(System.Guid,System.String,System.Nullable`1[System.Guid])',
    async handle(args, context) {
      try {
        const principal = resolveDesktopPrincipal(context);
        const result = await service.getMessages(args[0], {
          before: args[1] ?? null,
          threadId: args[2] ?? null,
          principal,
          signal: context.cancellationToken,
        });
        return {
          data: { items: result.items, next_cursor: result.nextCursor },
          clientMessageIds: result.clientMessageIds,
          historyCards: result.historyCards ?? {},
        };
      } catch (error) {
        throw mapTenantRuntimeError(error);
      }
    },
    response: 'message_page',
  });
}
