/**
 * Desktop RPC error and success envelopes matching the C# `ApiResults` shape for `/desktop/v1/rpc`.
 *
 * A successful RPC returns the business DTO directly (HTTP 200). Failures return
 * `{ request_id, error: { code, message, details, retryable } }` with the status from
 * `BusinessErrorStatus`. This module does not authenticate, log or translate messages.
 */
import crypto from 'node:crypto';

import { BusinessError, BUSINESS_ERROR_CODES, getHttpStatus } from '../../contracts/errors.mjs';

const REQUEST_ID_PREFIX = 'req-';

/** Create a request id in the same shape as `ApiResults.RequestId`. */
export function createRequestId() {
  return REQUEST_ID_PREFIX + crypto.randomUUID().replaceAll('-', '');
}

function requestIdFor(context) {
  return typeof context?.requestId === 'string' && context.requestId.length > 0
    ? context.requestId
    : createRequestId();
}

/** Build a successful desktop RPC result with the direct business body. */
export function successEnvelope(body) {
  return { status: 200, body };
}

/**
 * Build a C#-shaped error envelope. Unexpected errors must already be converted to a generic
 * `BusinessError` by the dispatcher so implementation details never reach the wire.
 */
export function errorEnvelope(error, context = {}) {
  const businessError = error instanceof BusinessError
    ? error
    : new BusinessError(BUSINESS_ERROR_CODES.InternalError, 'An unexpected server error occurred.');
  const status = businessError.httpStatus ?? getHttpStatus(businessError.code);

  return {
    status,
    body: {
      request_id: requestIdFor(context),
      error: {
        code: businessError.code,
        message: businessError.message,
        details: businessError.details ?? null,
        retryable: businessError.retryable === true,
      },
    },
  };
}

/** Generic internal error body used for unexpected handler failures. */
export function internalError() {
  return new BusinessError(BUSINESS_ERROR_CODES.InternalError, 'An unexpected server error occurred.');
}
