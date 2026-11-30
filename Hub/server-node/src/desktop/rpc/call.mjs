/**
 * Strict `DesktopCall` parser for `POST /desktop/v1/rpc/{service}`.
 *
 * Mirrors the C# DTO shape (`HarnessJson`): a JSON object with only `method` and `arguments`.
 * Extra properties, missing members, comments and trailing commas are rejected. Duplicate JSON
 * keys follow C# `JsonSerializer` behavior (last value wins) rather than being invented as errors.
 */
import { parseContractJsonRaw, requireStrictObject } from '../../contracts/json.mjs';
import { Fail } from '../../contracts/errors.mjs';

const CALL_FIELDS = new Set(['method', 'arguments']);
const INVALID_BODY = 'The request body is not valid contract JSON.';

/**
 * Parse and validate a desktop call from raw JSON text or an already parsed object.
 *
 * @param {string | Uint8Array | Record<string, unknown> | null | undefined} input
 * @returns {{ method: string, arguments: unknown[] }}
 */
export function parseDesktopCall(input) {
  let parsed = input;

  if (typeof input === 'string' || input instanceof Uint8Array) {
    try {
      const text = typeof input === 'string' ? input : new TextDecoder('utf-8', { fatal: true }).decode(input);
      parsed = parseContractJsonRaw(text, { preserveRawNumbers: true });
    } catch {
      throw Fail.validation(INVALID_BODY);
    }
  }

  if (parsed === null || parsed === undefined) {
    throw Fail.validation('A desktop call is required.');
  }

  let call;
  try {
    call = requireStrictObject(parsed, CALL_FIELDS, 'desktop call');
  } catch {
    throw Fail.validation(INVALID_BODY);
  }

  if (typeof call.method !== 'string' || call.method.length === 0 || !Array.isArray(call.arguments)) {
    throw Fail.validation(INVALID_BODY);
  }

  return { method: call.method, arguments: call.arguments };
}
