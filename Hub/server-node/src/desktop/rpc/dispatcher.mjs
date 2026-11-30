/**
 * Desktop RPC dispatcher: fixed service/MethodKey allowlist, strict call parsing, CLR-shaped
 * argument binding, cancellation-token injection, capability-aware projections and C#-shaped
 * success/error envelopes.
 *
 * Only explicitly registered handlers can run. There is no reflection, generic method lookup or
 * fallback execution: an allowlisted but unmigrated method returns `UNSUPPORTED_CAPABILITY`.
 * Authentication, sessions, tenant routing and request-body limits belong to the future gateway.
 */
import { BusinessError, BUSINESS_ERROR_CODES } from '../../contracts/errors.mjs';
import { getMethod, getService } from '../contracts/index.mjs';
import { bindArguments, createBinderRegistry } from './binding.mjs';
import { parseDesktopCall } from './call.mjs';
import { createRequestId, errorEnvelope, internalError, successEnvelope } from './errors.mjs';
import { RESPONSE_PROJECTIONS } from './projections.mjs';

const DEFAULT_CANCELLATION_TOKEN = new AbortController().signal;
const RESPONSE_NAMES = new Set(['json', 'meta', 'message', 'message_page']);

function normalizeContext(context) {
  if (context === undefined) context = {};
  if (context === null || typeof context !== 'object' || Array.isArray(context)) {
    throw new TypeError('Desktop RPC context must be an object.');
  }
  const capabilities = context.capabilities ?? {};
  if (capabilities === null || typeof capabilities !== 'object' || Array.isArray(capabilities)) {
    throw new TypeError('context.capabilities must be an effective-capability object.');
  }
  const cancellationToken = context.cancellationToken ?? DEFAULT_CANCELLATION_TOKEN;
  if (cancellationToken === null || typeof cancellationToken !== 'object' || typeof cancellationToken.aborted !== 'boolean') {
    throw new TypeError('context.cancellationToken must be an AbortSignal-like object.');
  }
  return {
    ...context,
    requestId:
      typeof context.requestId === 'string' && context.requestId.length > 0
        ? context.requestId
        : createRequestId(),
    capabilities,
    cancellationToken,
  };
}

function normalizeHandlers(handlers) {
  if (!Array.isArray(handlers)) throw new TypeError('handlers must be an array.');
  const registry = new Map();

  for (const handler of handlers) {
    if (handler === null || typeof handler !== 'object' || Array.isArray(handler)) {
      throw new TypeError('Each desktop handler must be an object.');
    }
    if (typeof handler.service !== 'string' || handler.service.length === 0) {
      throw new TypeError('Each desktop handler requires a service key.');
    }
    if (typeof handler.handle !== 'function') {
      throw new TypeError(`Desktop handler '${handler.service}' requires a handle function.`);
    }

    let service;
    let method;
    try {
      service = getService(handler.service);
      if (typeof handler.methodKey !== 'string' || handler.methodKey.length === 0) {
        throw new TypeError('Each desktop handler requires a MethodKey.');
      }
      method = getMethod(handler.service, handler.methodKey);
    } catch (error) {
      throw new RangeError(`Invalid desktop handler target '${handler.service}': ${error.message}`, { cause: error });
    }
    if (method === null) {
      throw new RangeError(`Desktop handler target '${handler.service}/${handler.methodKey}' is not allowlisted.`);
    }

    let response = handler.response ?? 'json';
    if (typeof response !== 'function' && (typeof response !== 'string' || !RESPONSE_NAMES.has(response))) {
      throw new TypeError(
        `Desktop handler '${handler.service}/${handler.methodKey}' has an unsupported response projection.`,
      );
    }

    const key = `${service.key}\u0000${method.methodKey}`;
    if (registry.has(key)) {
      throw new RangeError(`Duplicate desktop handler for '${service.key}/${method.methodKey}'.`);
    }
    registry.set(key, Object.freeze({ service: service.key, method, handle: handler.handle, response }));
  }

  return registry;
}

function isAbortError(error) {
  return error !== null && typeof error === 'object' && (error.name === 'AbortError' || error.code === 'ABORT_ERR');
}

function normalizeServiceError(serviceKey) {
  try {
    return getService(serviceKey);
  } catch {
    return null;
  }
}

/**
 * Create a dispatcher for a set of synthetic or migrated service handlers.
 *
 * @param {{
 *   handlers: Array<{
 *     service: string,
 *     methodKey: string,
 *     handle: (args: unknown[], context: object) => unknown | Promise<unknown>,
 *     response?: 'json' | 'meta' | 'message' | 'message_page' | ((result: unknown, context: object) => unknown)
 *   }>,
 *   binders?: ReturnType<typeof createBinderRegistry>,
 *   onInternalError?: (error: unknown, context: object) => void
 * }} options
 */
export function createDesktopRpcDispatcher({ handlers, binders = createBinderRegistry(), onInternalError = null } = {}) {
  if (binders === null || typeof binders !== 'object' || typeof binders.get !== 'function') {
    throw new TypeError('binders must be a binder registry.');
  }
  if (onInternalError !== null && typeof onInternalError !== 'function') {
    throw new TypeError('onInternalError must be a function or null.');
  }
  const registry = normalizeHandlers(handlers);

  async function dispatch(serviceKey, call, context = {}) {
    const requestContext = normalizeContext(context);

    try {
      const service = normalizeServiceError(serviceKey);
      if (service === null) {
        throw new BusinessError(BUSINESS_ERROR_CODES.NotFound, 'Desktop service not found.');
      }

      const parsedCall = parseDesktopCall(call);
      const method = getMethod(service.key, parsedCall.method);
      if (method === null) {
        throw new BusinessError(BUSINESS_ERROR_CODES.UnsupportedCapability, 'The desktop method is not supported.');
      }

      const handler = registry.get(`${service.key}\u0000${method.methodKey}`);
      if (handler === undefined) {
        throw new BusinessError(
          BUSINESS_ERROR_CODES.UnsupportedCapability,
          'The desktop method is not implemented by this Node RPC slice.',
        );
      }

      const boundArguments = bindArguments(method, parsedCall.arguments, {
        binders,
        cancellationToken: requestContext.cancellationToken,
      });

      const handlerContext = Object.freeze({
        ...requestContext,
        service: service.key,
        methodKey: method.methodKey,
        method,
      });

      let result = await handler.handle(boundArguments, handlerContext);
      if (method.isVoidTask) {
        // C# always returns an empty object for Task (void), regardless of the implementation's
        // return value; a nullable Task<T?> result of null is still a legitimate JSON null.
        result = {};
      } else if (result === undefined) {
        throw new Error('Desktop handler returned no result for a non-void method.');
      }

      if (typeof handler.response === 'function') {
        result = await handler.response(result, handlerContext);
      } else if (handler.response !== 'json') {
        result = RESPONSE_PROJECTIONS[handler.response](result, {
          capabilities: requestContext.capabilities,
          service: service.key,
          methodKey: method.methodKey,
        });
      }

      return successEnvelope(result);
    } catch (error) {
      if (error instanceof BusinessError) {
        return errorEnvelope(error, requestContext);
      }
      if (isAbortError(error)) throw error;
      if (onInternalError !== null) {
        try {
          onInternalError(error, requestContext);
        } catch {
          // A diagnostic hook must not replace the generic wire error.
        }
      }
      return errorEnvelope(internalError(), requestContext);
    }
  }

  async function dispatchRaw(serviceKey, rawBody, context = {}) {
    return dispatch(serviceKey, rawBody, context);
  }

  return Object.freeze({
    dispatch,
    dispatchRaw,
    listHandlers() {
      return Object.freeze(
        [...registry.values()].map((handler) => Object.freeze({ service: handler.service, methodKey: handler.method.methodKey })),
      );
    },
  });
}
