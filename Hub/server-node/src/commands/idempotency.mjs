import { CONTRACT_INFO } from '../contracts/constants.mjs';
import { BUSINESS_ERROR_CODES, BusinessError, Fail } from '../contracts/errors.mjs';
import {
  RawJsonNumber,
  hashCanonicalRequest,
  hashCanonicalRequestJson,
  parseContractJsonRaw,
  parseUtcTimestampToTicks,
} from '../contracts/json.mjs';
import { normalizeGuidD } from '../tenant/data-directory.mjs';

const INTEGER_LEXEME_RE = /^-?(?:0|[1-9]\d*)$/;
const UUID_ANY_RE = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
const MAX_SAFE_INT_BIG = BigInt(Number.MAX_SAFE_INTEGER);
const MIN_SAFE_INT_BIG = BigInt(Number.MIN_SAFE_INTEGER);

function unreadableReplayError(cause = undefined) {
  return new BusinessError(
    BUSINESS_ERROR_CODES.InternalError,
    'The stored command result is unreadable.',
    cause !== undefined ? { cause } : {},
  );
}

/**
 * Convert raw JSON AST (`RawJsonNumber` / null-prototype objects) into standard JS objects while
 * rejecting non-finite numbers and integer lexemes outside JS safe-integer range so numeric precision
 * errors never pass silently.
 */
function materializeLosslessReplayValue(value) {
  if (value instanceof RawJsonNumber) {
    const lexeme = value.lexeme;
    if (INTEGER_LEXEME_RE.test(lexeme)) {
      const big = BigInt(lexeme);
      if (big < MIN_SAFE_INT_BIG || big > MAX_SAFE_INT_BIG) {
        throw unreadableReplayError();
      }
      return Number(lexeme);
    }
    const parsed = Number(lexeme);
    if (!Number.isFinite(parsed)) {
      throw unreadableReplayError();
    }
    return parsed;
  }
  if (Array.isArray(value)) {
    return value.map((item) => materializeLosslessReplayValue(item));
  }
  if (value !== null && typeof value === 'object') {
    const out = {};
    for (const key of Object.keys(value)) {
      const materialized = materializeLosslessReplayValue(value[key]);
      if (key === '__proto__') {
        Object.defineProperty(out, key, {
          value: materialized,
          enumerable: true,
          writable: true,
          configurable: true,
        });
      } else {
        out[key] = materialized;
      }
    }
    return out;
  }
  return value;
}

function parseExactSafeNonNegativeInt(rawValue) {
  if (rawValue instanceof RawJsonNumber) {
    if (!INTEGER_LEXEME_RE.test(rawValue.lexeme)) {
      throw unreadableReplayError();
    }
    const big = BigInt(rawValue.lexeme);
    if (big < 0n || big > MAX_SAFE_INT_BIG) {
      throw unreadableReplayError();
    }
    return Number(rawValue.lexeme);
  }
  if (typeof rawValue === 'number' && Number.isSafeInteger(rawValue) && rawValue >= 0) {
    return rawValue;
  }
  throw unreadableReplayError();
}

function validateReplayFieldValue(value, spec, fieldName) {
  if (value === null || value === undefined) {
    if (spec?.nullable) return value;
    throw new Error(`Malformed nullable field '${fieldName}'.`);
  }

  const expectedType = typeof spec === 'string' ? spec : spec?.type;
  switch (expectedType) {
    case 'string':
      if (typeof value !== 'string') throw new Error(`Field '${fieldName}' must be a string.`);
      return value;
    case 'guid': {
      const normalized = normalizeGuidD(value);
      if (!normalized) throw new Error(`Field '${fieldName}' must be a non-empty UUID.`);
      return normalized;
    }
    case 'boolean':
      if (typeof value !== 'boolean') throw new Error(`Field '${fieldName}' must be a boolean.`);
      return value;
    case 'safe_int':
      if (typeof value !== 'number' || !Number.isSafeInteger(value)) {
        throw new Error(`Field '${fieldName}' must be a safe integer.`);
      }
      if (spec?.min !== undefined && value < spec.min) throw new Error(`Field '${fieldName}' below minimum.`);
      return value;
    case 'number':
      if (typeof value !== 'number' || !Number.isFinite(value)) {
        throw new Error(`Field '${fieldName}' must be a finite number.`);
      }
      return value;
    case 'timestamp':
      if (typeof value !== 'string') throw new Error(`Field '${fieldName}' must be an RFC 3339 timestamp.`);
      parseUtcTimestampToTicks(value);
      return value;
    case 'array':
      if (!Array.isArray(value)) throw new Error(`Field '${fieldName}' must be an array.`);
      return value;
    case 'object':
      if (typeof value !== 'object' || Array.isArray(value)) {
        throw new Error(`Field '${fieldName}' must be an object.`);
      }
      return value;
    default:
      return value;
  }
}

/**
 * Materialize explicit `null` or fixed defaults for omitted optional DTO fields before canonical hashing
 * so Node matches .NET `HarnessJson.Options` (`DefaultIgnoreCondition.Never`) when serializing records.
 *
 * @template {Record<string, unknown>} T
 * @param {Record<string, unknown>} payload
 * @param {T} defaults
 * @returns {T}
 */
export function normalizeDtoPayload(payload, defaults) {
  if (!payload || typeof payload !== 'object' || Array.isArray(payload)) {
    throw Fail.validation('payload must be a JSON object.', 'payload');
  }
  const normalized = Object.create(null);
  const defaultKeys = Object.keys(defaults);
  for (const key of defaultKeys) {
    const val = Object.hasOwn(payload, key) && payload[key] !== undefined ? payload[key] : defaults[key];
    Object.defineProperty(normalized, key, {
      value: val,
      enumerable: true,
      writable: true,
      configurable: true,
    });
  }
  for (const key of Object.keys(payload)) {
    if (!Object.hasOwn(defaults, key) && payload[key] !== undefined) {
      Object.defineProperty(normalized, key, {
        value: payload[key],
        enumerable: true,
        writable: true,
        configurable: true,
      });
    }
  }
  return /** @type {T} */ (normalized);
}

/**
 * Compute deterministic SHA-256 request hash matching `CanonicalJson.HashRequest`
 * (`project_id`, `contract_version`, `operation`, `payload`), supporting both object payloads
 * (including `requestIdentity` overrides and `RawJsonNumber`) and raw JSON string bodies.
 *
 * @param {{
 *   projectId?: string | null,
 *   contractVersion?: string,
 *   operation: string,
 *   payload?: unknown,
 *   requestIdentity?: unknown,
 *   rawPayloadJson?: string | null,
 * }} input
 * @returns {string}
 */
export function computeCommandRequestHash(input) {
  const normalizedProject = input.projectId ? normalizeGuidD(input.projectId) : null;
  if (input.projectId !== null && input.projectId !== undefined && !normalizedProject) {
    throw Fail.validation('Invalid project_id.', 'project_id');
  }
  const version = input.contractVersion ?? CONTRACT_INFO.version;
  if (input.requestIdentity !== undefined && input.requestIdentity !== null) {
    return hashCanonicalRequest(normalizedProject, version, input.operation, input.requestIdentity);
  }
  if (typeof input.rawPayloadJson === 'string') {
    return hashCanonicalRequestJson(normalizedProject, version, input.operation, input.rawPayloadJson);
  }
  return hashCanonicalRequest(normalizedProject, version, input.operation, input.payload ?? null);
}

/**
 * Deserialize persisted `commands.response_json` using schema-evolution replay rules aligned with
 * `CommandExecutor.ReplayJsonOptions`:
 * - Outer `CommandResult` fields (`request_id`, `command_id`, non-null object `data`, optional missing `event_cursor`)
 *   are strictly checked: present invalid/null/imprecise values fail cleanly with `500 INTERNAL_ERROR`
 *   (never silently coerced to `0`).
 * - Inside `data`, unknown extra fields dropped in newer builds are tolerated and missing newly-added fields
 *   keep caller `defaults`, whereas any present field failing `fields` schema validation rejects clearly.
 *
 * @template [T=Record<string, unknown>]
 * @param {string} responseJson
 * @param {{
 *   defaults?: Record<string, unknown>,
 *   fields?: Record<string, string | { type: string, nullable?: boolean, min?: number }>,
 *   normalizeData?: (rawData: Record<string, unknown>) => T,
 *   skipUnknownFields?: boolean,
 * } | ((rawData: Record<string, unknown>) => T) | null} [optionsOrNormalize]
 * @returns {{ request_id: string, command_id: string, data: T, event_cursor: number }}
 */
export function parseStoredCommandReplay(responseJson, optionsOrNormalize = null) {
  const options = typeof optionsOrNormalize === 'function'
    ? { normalizeData: optionsOrNormalize }
    : (optionsOrNormalize ?? {});

  let ast;
  try {
    ast = parseContractJsonRaw(responseJson, { rejectDuplicateKeys: false, preserveRawNumbers: true });
  } catch (error) {
    throw unreadableReplayError(error);
  }

  if (!ast || typeof ast !== 'object' || Array.isArray(ast)) {
    throw unreadableReplayError();
  }

  // RequestId must be a non-empty string if present (or non-empty matching stored envelope).
  if (!Object.hasOwn(ast, 'request_id') || typeof ast.request_id !== 'string' || ast.request_id.length === 0) {
    throw unreadableReplayError();
  }

  // CommandId must be a valid UUID string (Guid in C# rejects null/empty/malformed).
  if (
    !Object.hasOwn(ast, 'command_id') ||
    typeof ast.command_id !== 'string' ||
    !UUID_ANY_RE.test(ast.command_id)
  ) {
    throw unreadableReplayError();
  }

  // EventCursor: omitted -> default 0 (CLR long default under IsRequired=false);
  // present -> MUST be exact non-negative safe integer (never coerced on malformed/imprecise input).
  let eventCursor = 0;
  if (Object.hasOwn(ast, 'event_cursor')) {
    eventCursor = parseExactSafeNonNegativeInt(ast.event_cursor);
  }

  // Data: required non-null JSON object (DTO records in C# never persist primitives/arrays/null).
  if (
    !Object.hasOwn(ast, 'data') ||
    ast.data === null ||
    ast.data === undefined ||
    typeof ast.data !== 'object' ||
    Array.isArray(ast.data) ||
    ast.data instanceof RawJsonNumber
  ) {
    throw unreadableReplayError();
  }

  const rawData = materializeLosslessReplayValue(ast.data);
  if (!rawData || typeof rawData !== 'object' || Array.isArray(rawData)) {
    throw unreadableReplayError();
  }

  let resultData = rawData;
  if (options.fields || options.defaults) {
    const out = {};
    const fields = options.fields ?? {};
    const defaults = options.defaults ?? {};
    const skipUnknown = options.skipUnknownFields === true;

    for (const [key, spec] of Object.entries(fields)) {
      if (Object.hasOwn(rawData, key) && rawData[key] !== undefined) {
        try {
          out[key] = validateReplayFieldValue(rawData[key], spec, key);
        } catch (err) {
          throw unreadableReplayError(err);
        }
      } else if (Object.hasOwn(defaults, key)) {
        out[key] = defaults[key];
      }
    }

    for (const [key, val] of Object.entries(defaults)) {
      if (!Object.hasOwn(fields, key) && (!Object.hasOwn(rawData, key) || rawData[key] === undefined)) {
        out[key] = val;
      }
    }

    if (!skipUnknown) {
      for (const [key, val] of Object.entries(rawData)) {
        if (!Object.hasOwn(out, key)) {
          out[key] = val;
        }
      }
    }

    resultData = out;
  }

  const finalData = typeof options.normalizeData === 'function'
    ? options.normalizeData(resultData)
    : /** @type {T} */ (resultData);
  if (finalData === null || finalData === undefined || typeof finalData !== 'object' || Array.isArray(finalData)) {
    throw unreadableReplayError();
  }

  return {
    request_id: ast.request_id,
    command_id: ast.command_id.toLowerCase(),
    data: finalData,
    event_cursor: eventCursor,
  };
}

/**
 * Look up an existing idempotency record scoped by `(principal_id, idempotency_key)` inside
 * an active SQLite transaction (`IX_commands_principal_id_idempotency_key`).
 *
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {string} principalId
 * @param {string} idempotencyKey
 */
export function findCommandRecord(db, principalId, idempotencyKey) {
  const row = db
    .prepare(
      `SELECT id, principal_id, operation, idempotency_key, request_hash, response_json,
              event_cursor, created_at, project_id, entity_kind, entity_id
         FROM commands
        WHERE principal_id = ? AND idempotency_key = ?;`,
    )
    .get(principalId, idempotencyKey);

  if (!row) {
    return null;
  }

  return {
    id: String(row.id),
    principalId: String(row.principal_id),
    operation: String(row.operation),
    idempotencyKey: String(row.idempotency_key),
    requestHash: String(row.request_hash),
    responseJson: String(row.response_json),
    eventCursor: Number(row.event_cursor),
    createdAt: String(row.created_at),
    projectId: row.project_id === null || row.project_id === undefined ? null : String(row.project_id),
    entityKind: row.entity_kind === null || row.entity_kind === undefined ? null : String(row.entity_kind),
    entityId: row.entity_id === null || row.entity_id === undefined ? null : String(row.entity_id),
  };
}

/**
 * Persist a newly completed command result & canonical request hash inside the active `BEGIN IMMEDIATE`
 * write transaction matching `CommandRecord.Create`.
 *
 * @param {import('node:sqlite').DatabaseSync} db
 * @param {{
 *   id: string,
 *   principalId: string,
 *   operation: string,
 *   idempotencyKey: string,
 *   requestHash: string,
 *   responseJson: string,
 *   eventCursor: number,
 *   createdAt: string,
 *   projectId?: string | null,
 *   entityKind?: string | null,
 *   entityId?: string | null,
 * }} record
 */
export function insertCommandRecord(db, record) {
  db.prepare(
    `INSERT INTO commands (
       id, principal_id, operation, idempotency_key, request_hash,
       response_json, event_cursor, created_at, project_id, entity_kind, entity_id
     ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);`,
  ).run(
    record.id,
    record.principalId,
    record.operation,
    record.idempotencyKey,
    record.requestHash,
    record.responseJson,
    record.eventCursor,
    record.createdAt,
    record.projectId ?? null,
    record.entityKind ?? null,
    record.entityId ?? null,
  );
}
