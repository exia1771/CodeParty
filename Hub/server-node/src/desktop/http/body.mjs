/**
 * Bounded request-body reader for the desktop HTTP adapter. It checks a declared Content-Length
 * before reading and aborts while streaming once the byte limit is crossed.
 */
import { BusinessError, BUSINESS_ERROR_CODES, Fail } from '../../contracts/errors.mjs';

export function payloadTooLarge(limit) {
  return new BusinessError(
    BUSINESS_ERROR_CODES.PayloadTooLarge,
    `The request body exceeds ${limit} bytes.`,
    { details: { limit_bytes: limit } },
  );
}

/**
 * Read the request body as a Buffer without exceeding `limit` bytes.
 *
 * @param {import('node:http').IncomingMessage} request
 * @param {number} limit
 * @returns {Promise<Buffer>}
 */
export async function readRequestBody(request, limit) {
  const declared = request.headers['content-length'];
  if (declared !== undefined) {
    const value = Array.isArray(declared) ? declared[0] : declared;
    if (!/^\d+$/.test(value ?? '')) throw Fail.validation('The Content-Length header is invalid.');
    if (Number(value) > limit) throw payloadTooLarge(limit);
  }

  const chunks = [];
  let total = 0;
  // Do not let a limit failure destroy the underlying request stream before the adapter can
  // flush the 413 response. Node's default async iterator uses destroyOnReturn: true.
  const stream = typeof request.iterator === 'function'
    ? request.iterator({ destroyOnReturn: false })
    : request;
  for await (const chunk of stream) {
    if (!Buffer.isBuffer(chunk)) throw Fail.validation('The request body is not valid contract JSON.');
    total += chunk.length;
    if (total > limit) throw payloadTooLarge(limit);
    chunks.push(chunk);
  }
  return Buffer.concat(chunks, total);
}
