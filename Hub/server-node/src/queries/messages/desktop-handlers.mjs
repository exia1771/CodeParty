/**
 * Desktop RPC registration for `queries/GetMessagesAsync(System.Guid,System.String,System.Nullable`1[System.Guid])`.
 *
 * The handler resolves the already-authenticated desktop identity to the local administrator
 * principal (the desktop host's `UserAdmin`) and owns the desktop response projection itself:
 * - `author_connector_name` is omitted unless `receiver_group_workflows` is negotiated;
 * - `extension_mentions` is omitted unless `unified_extensions` is negotiated;
 * - `message_receipts` wraps the page, `history_cards` adds the card map even when empty, and
 *   without `conversation_features` each card loses `steps` and `response.step_answers`
 *   (C# `DesktopEndpointExtensions.WithoutConversationFeatures`).
 *
 * This deliberately mirrors C# per-response trimming instead of the shared projections helper,
 * which omits the whole card map when `conversation_features` is absent.
 */
import { createAdminPrincipal } from '../../commands/principal.mjs';
import { BUSINESS_ERROR_CODES, BusinessError } from '../../contracts/errors.mjs';
import { MESSAGE_RECEIPT_CONSTANTS } from '../../desktop/contracts/index.mjs';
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

function projectMessageItems(items, capabilities) {
  const stripConnectorName = capabilities.receiver_group_workflows !== true;
  const stripExtensionMentions = capabilities.unified_extensions !== true;
  if (!stripConnectorName && !stripExtensionMentions) return items;
  return items.map((item) => {
    const projected = { ...item };
    if (stripConnectorName) delete projected.author_connector_name;
    if (stripExtensionMentions) delete projected.extension_mentions;
    return projected;
  });
}

function projectHistoryCards(cards, capabilities) {
  if (capabilities.conversation_features === true) return cards;
  const projected = {};
  for (const [messageId, card] of Object.entries(cards)) {
    const copy = { ...card };
    delete copy.steps;
    if (copy.response !== null && typeof copy.response === 'object') {
      copy.response = { ...copy.response };
      delete copy.response.step_answers;
    }
    projected[messageId] = copy;
  }
  return projected;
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
    response(result, context) {
      const capabilities = context.capabilities ?? {};
      const page = {
        items: projectMessageItems(result.data.items, capabilities),
        next_cursor: result.data.next_cursor,
      };
      if (capabilities.message_receipts !== true) return page;
      const envelope = {
        [MESSAGE_RECEIPT_CONSTANTS.VersionProperty]: MESSAGE_RECEIPT_CONSTANTS.Version,
        data: page,
        client_message_ids: result.clientMessageIds ?? {},
      };
      if (capabilities.history_cards === true) {
        envelope.history_cards = projectHistoryCards(result.historyCards ?? {}, capabilities);
      }
      return envelope;
    },
  });
}
