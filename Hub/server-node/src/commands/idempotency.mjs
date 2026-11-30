import { CONTRACT_INFO } from '../contracts/constants.mjs';
import { BUSINESS_ERROR_CODES, BusinessError, Fail } from '../contracts/errors.mjs';
import {
  hashCanonicalRequest,
  hashCanonicalRequestJson,
  strictParseJson,
} from '../contracts/json.mjs';
import { normalizeGuidD } from '../tenant/data-directory.mjs';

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
 * Deserialize persisted `commands.response_json` using lenient schema-evolution replay rules
 * matching `CommandExecutor.ReplayJsonOptions`: tolerates extra unknown fields removed in newer builds
 * and missing members added in newer builds, while rejecting null/unreadable stored records cleanly.
 *
 * @template [T=unknown]
 * @param {string} responseJson
 * @param {(rawData: Record<string, unknown>) => T} [normalizeData]
 * @returns {{ request_id: string, command_id: string, data: T, event_cursor: number }}
 */
export function parseStoredCommandReplay(responseJson, normalizeData = null) {
  let parsed;
  try {
    parsed = strictParseJson(responseJson);
  } catch (error) {
    throw new BusinessError(
      BUSINESS_ERROR_CODES.InternalError,
      'The stored command result is unreadable.',
      { cause: error },
    );
  }

  if (
    !parsed ||
    typeof parsed !== 'object' ||
    Array.isArray(parsed) ||
    typeof parsed.request_id !== 'string' ||
    typeof parsed.command_id !== 'string' ||
    parsed.data === null ||
    parsed.data === undefined
  ) {
    throw new BusinessError(BUSINESS_ERROR_CODES.InternalError, 'The stored command result is unreadable.');
  }

  const cursor = Number.isSafeInteger(parsed.event_cursor) ? parsed.event_cursor : 0;
  const data = typeof normalizeData === 'function' ? normalizeData(parsed.data) : /** @type {T} */ (parsed.data);
  if (data === null || data === undefined) {
    throw new BusinessError(BUSINESS_ERROR_CODES.InternalError, 'The stored command result is unreadable.');
  }

  return {
    request_id: parsed.request_id,
    command_id: parsed.command_id,
    data,
    event_cursor: cursor,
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
