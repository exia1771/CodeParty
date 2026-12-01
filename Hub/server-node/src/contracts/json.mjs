import crypto from 'node:crypto';
import { CONTRACT_INFO } from './constants.mjs';
import { Fail } from './errors.mjs';

// .NET DateTimeOffset UTC tick bounds:
//   MinValue: 0001-01-01T00:00:00.0000000Z = 0 ticks        (-62_135_596_800_000 epoch ms)
//   MaxValue: 9999-12-31T23:59:59.9999999Z = 3_155_378_975_999_999_999 ticks (253_402_300_799_999 epoch ms)
export const DOTNET_MIN_TICKS = 0n;
export const DOTNET_MAX_TICKS = 3_155_378_975_999_999_999n;
const DOTNET_UNIX_EPOCH_DIFF_MS = 62_135_596_800_000n;
const TICKS_PER_MILLISECOND = 10_000n;
const DOTNET_MIN_EPOCH_MS = -62_135_596_800_000;
const DOTNET_MAX_EPOCH_MS = 253_402_300_799_999;
const MAX_JSON_DEPTH = 64;
const UUID_RE = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;
const RFC3339_RE = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?(Z|([+-])(\d{2}):(\d{2}))$/;
const BASE64_CURSOR_RE = /^(?:[A-Za-z0-9+/_-]{4})*(?:[A-Za-z0-9+/_-]{2}(?:==)?|[A-Za-z0-9+/_-]{3}=?)?$/;
const HTML_SENSITIVE_ASCII = new Set([0x22, 0x26, 0x27, 0x2B, 0x3C, 0x3E, 0x60]);
const utf8FatalDecoder = new TextDecoder('utf-8', { fatal: true });

/**
 * Preserves an exact raw JSON numeric token (`1.0`, `-0`, `2.50`, `1e21`) during canonicalization,
 * matching .NET `CanonicalJson.Serialize(JsonNode.Parse(raw))`.
 *
 * Boundary note vs C# typed DTOs: when C# calls `CanonicalJson.HashRequest` on an HTTP JSON body
 * parsed as `JsonElement`/`JsonNode`, raw JSON numeric tokens survive; when C# calls it on a typed
 * `record`/`decimal`, `DefaultIgnoreCondition.Never` also materializes omitted nullable fields and
 * `decimal` preserves its explicit scale (`1.0m` -> `1.0`). Typed JS DTO canonicalizers in S2.4–S2.7
 * should emit explicit `RawJsonNumber` values where C# `decimal` scale matters.
 */
export class RawJsonNumber {
  /** @param {string} lexeme */
  constructor(lexeme) {
    if (typeof lexeme !== 'string' || !/^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?$/.test(lexeme)) {
      throw Fail.validation('Invalid JSON number token.');
    }
    this.lexeme = lexeme;
  }

  toJSON() {
    return Number(this.lexeme);
  }

  toString() {
    return this.lexeme;
  }
}

/**
 * Standard (non-canonical) JSON serialization that preserves `RawJsonNumber` lexemes as raw
 * numeric tokens. Used by the desktop HTTP writer where C# emits `long`/`decimal` values that
 * exceed IEEE-754's exact integer range; ordinary values are delegated to `JSON.stringify`.
 * @param {unknown} value
 * @returns {string}
 */
export function stringifyJsonPreservingRawNumbers(value) {
  const raw = [];
  const prefix = `__harnesshub_raw_${crypto.randomUUID().replaceAll('-', '')}_`;
  const walk = (node) => {
    if (node instanceof RawJsonNumber) {
      const token = `${prefix}${raw.length}__`;
      raw.push(node.lexeme);
      return token;
    }
    if (Array.isArray(node)) return node.map(walk);
    if (node !== null && typeof node === 'object') {
      const prototype = Object.getPrototypeOf(node);
      if (prototype === Object.prototype || prototype === null) {
        const out = {};
        for (const key of Object.keys(node)) {
          if (node[key] !== undefined) out[key] = walk(node[key]);
        }
        return out;
      }
    }
    return node;
  };
  let text = JSON.stringify(walk(value));
  for (let index = 0; index < raw.length; index += 1) {
    text = text.replace(`"${prefix}${index}__"`, raw[index]);
  }
  return text;
}

function isLeapYear(year) {
  return (year % 4 === 0 && year % 100 !== 0) || year % 400 === 0;
}

function daysInMonth(year, month) {
  switch (month) {
    case 1: case 3: case 5: case 7: case 8: case 10: case 12:
      return 31;
    case 4: case 6: case 9: case 11:
      return 30;
    case 2:
      return isLeapYear(year) ? 29 : 28;
    default:
      return 0;
  }
}

/**
 * Parse an RFC 3339 timestamp string into exact .NET `DateTimeOffset.UtcTicks` (`bigint`),
 * enforcing `.NET DateTimeOffset` range (`0001..9999`), calendar month/day validity, explicit
 * timezone offset (`Z` or `±14:00`), and up to 7 fractional sub-second digits.
 * @param {unknown} text
 * @returns {bigint}
 */
export function parseUtcTimestampToTicks(text) {
  if (typeof text !== 'string' || text.trim().length === 0) {
    throw Fail.validation('Expected an RFC 3339 timestamp string.');
  }
  const match = RFC3339_RE.exec(text);
  if (!match) {
    throw Fail.validation('Expected an RFC 3339 timestamp.');
  }

  const year = Number(match[1]);
  const month = Number(match[2]);
  const day = Number(match[3]);
  const hour = Number(match[4]);
  const minute = Number(match[5]);
  const second = Number(match[6]);
  const fracRaw = match[7] ?? '';
  const tzSign = match[9];
  const tzHours = tzSign ? Number(match[10]) : 0;
  const tzMinutes = tzSign ? Number(match[11]) : 0;

  if (year < 1 || year > 9999 || month < 1 || month > 12 || day < 1 || day > daysInMonth(year, month)) {
    throw Fail.validation('Expected a valid RFC 3339 calendar date.');
  }
  if (hour > 23 || minute > 59 || second > 59) {
    throw Fail.validation('Expected a valid RFC 3339 time of day.');
  }
  const totalOffsetMinutes = tzHours * 60 + tzMinutes;
  if (tzSign && (tzMinutes > 59 || totalOffsetMinutes > 14 * 60)) {
    throw Fail.validation('Expected a valid RFC 3339 timezone offset.');
  }

  const d = new Date(0);
  d.setUTCFullYear(year, month - 1, day);
  d.setUTCHours(hour, minute, second, 0);
  const localMs = BigInt(Math.trunc(d.getTime()));
  const fracTicks = BigInt(fracRaw.padEnd(7, '0'));
  const offsetDeltaMs = tzSign === '+'
    ? -BigInt(totalOffsetMinutes) * 60_000n
    : tzSign === '-'
      ? BigInt(totalOffsetMinutes) * 60_000n
      : 0n;

  const utcTicks = (localMs + offsetDeltaMs + DOTNET_UNIX_EPOCH_DIFF_MS) * TICKS_PER_MILLISECOND + fracTicks;
  if (utcTicks < DOTNET_MIN_TICKS || utcTicks > DOTNET_MAX_TICKS) {
    throw Fail.validation('Timestamp is outside the .NET DateTimeOffset range.');
  }
  return utcTicks;
}

/**
 * Format epoch milliseconds, `Date`, or `.NET UtcTicks` (`bigint`) as contract UTC RFC 3339
 * (`yyyy-MM-ddTHH:mm:ss.fffZ`) within `.NET DateTimeOffset` bounds (`0001..9999`).
 * @param {number | Date | bigint} value
 * @returns {string}
 */
export function formatUtcTimestamp(value) {
  let ms;
  if (typeof value === 'bigint') {
    if (value < DOTNET_MIN_TICKS || value > DOTNET_MAX_TICKS) {
      throw Fail.validation('Timestamp ticks exceed the .NET DateTimeOffset range.');
    }
    const msTicks = value - (value % TICKS_PER_MILLISECOND);
    ms = Number(msTicks / TICKS_PER_MILLISECOND - DOTNET_UNIX_EPOCH_DIFF_MS);
  } else {
    const rawMs = value instanceof Date ? value.getTime() : value;
    if (typeof rawMs !== 'number' || !Number.isFinite(rawMs)) {
      throw Fail.validation('Invalid UTC timestamp.');
    }
    ms = Math.trunc(rawMs);
  }

  if (ms < DOTNET_MIN_EPOCH_MS || ms > DOTNET_MAX_EPOCH_MS) {
    throw Fail.validation('Timestamp is outside the .NET DateTimeOffset range.');
  }
  return new Date(ms).toISOString();
}

/**
 * Parse an RFC 3339 timestamp string into UTC epoch milliseconds (truncated to ms precision,
 * matching `DateTimeOffset.ToUnixTimeMilliseconds()`).
 * Unsupported inputs include local timestamps without timezone offsets and date-only strings.
 * @param {unknown} text
 * @returns {number}
 */
export function parseUtcTimestamp(text) {
  const ticks = parseUtcTimestampToTicks(text);
  const msTicks = ticks - (ticks % TICKS_PER_MILLISECOND);
  return Number(msTicks / TICKS_PER_MILLISECOND - DOTNET_UNIX_EPOCH_DIFF_MS);
}

function compareOrdinal(a, b) {
  return a < b ? -1 : a > b ? 1 : 0;
}

/**
 * Encode a JSON string matching `.NET System.Text.Encodings.Web.JavaScriptEncoder.Default`:
 * - `\b`, `\t`, `\n`, `\f`, `\r`, `\\`
 * - `"` -> `\u0022`, `&` -> `\u0026`, `'` -> `\u0027`, `+` -> `\u002B`, `<` -> `\u003C`, `>` -> `\u003E`, `` ` `` -> `\u0060`
 * - Control chars (`< 0x20`, `0x7F`) and all UTF-16 code units `>= 0x80` (including surrogates) -> uppercase `\uXXXX`
 * @param {string} str
 * @returns {string}
 */
export function encodeDotNetJsonString(str) {
  let out = '"';
  for (let i = 0; i < str.length; i += 1) {
    const code = str.charCodeAt(i);
    switch (code) {
      case 0x08: out += '\\b'; break;
      case 0x09: out += '\\t'; break;
      case 0x0A: out += '\\n'; break;
      case 0x0C: out += '\\f'; break;
      case 0x0D: out += '\\r'; break;
      case 0x5C: out += '\\\\'; break;
      default:
        if (code >= 0x20 && code <= 0x7E && !HTML_SENSITIVE_ASCII.has(code)) {
          out += str[i];
        } else {
          out += '\\u' + code.toString(16).toUpperCase().padStart(4, '0');
        }
        break;
    }
  }
  return out + '"';
}

function serializeCanonicalNode(value) {
  if (value === null || value === undefined) return 'null';
  if (typeof value === 'boolean') return value ? 'true' : 'false';
  if (typeof value === 'number') {
    if (!Number.isFinite(value)) {
      throw Fail.validation('Canonical JSON does not permit non-finite numbers.');
    }
    return Object.is(value, -0) ? '0' : String(value);
  }
  if (value instanceof RawJsonNumber) {
    return value.lexeme;
  }
  if (typeof value === 'string') {
    return encodeDotNetJsonString(value);
  }
  if (Array.isArray(value)) {
    let out = '[';
    for (let i = 0; i < value.length; i += 1) {
      if (i > 0) out += ',';
      out += serializeCanonicalNode(value[i]);
    }
    return out + ']';
  }
  if (value instanceof Map) {
    const entries = [];
    for (const [k, v] of value.entries()) {
      if (v !== undefined) entries.push([String(k), v]);
    }
    entries.sort((a, b) => compareOrdinal(a[0], b[0]));
    return serializeSortedEntries(entries);
  }
  if (typeof value === 'object') {
    if (typeof value.toJSON === 'function') {
      return serializeCanonicalNode(value.toJSON());
    }
    const entries = [];
    for (const key of Object.keys(value)) {
      if (value[key] !== undefined) {
        entries.push([key, value[key]]);
      }
    }
    // Sort ALL property names (including numeric strings like "10" vs "2") in pure UTF-16 ordinal
    // order, avoiding ECMA-262 [[OwnPropertyKeys]] integer-index promotion in JSON.stringify.
    entries.sort((a, b) => compareOrdinal(a[0], b[0]));
    return serializeSortedEntries(entries);
  }
  throw Fail.validation(`Unsupported value type '${typeof value}' for canonical JSON.`);
}

function serializeSortedEntries(entries) {
  let out = '{';
  for (let i = 0; i < entries.length; i += 1) {
    if (i > 0) out += ',';
    out += encodeDotNetJsonString(entries[i][0]) + ':' + serializeCanonicalNode(entries[i][1]);
  }
  return out + '}';
}

/**
 * Recursively produce a `Map`-backed key-sorted tree preserving true UTF-16 ordinal key order
 * even for array-index strings (`"10"` before `"2"`). Prefer `canonicalSerialize` for wire output.
 * @param {unknown} value
 * @returns {unknown}
 */
export function sortJsonKeys(value) {
  if (value === null || value === undefined) return null;
  if (value instanceof RawJsonNumber) return value;
  if (Array.isArray(value)) return value.map((item) => sortJsonKeys(item));
  if (value instanceof Map) {
    const entries = Array.from(value.entries())
      .filter(([, v]) => v !== undefined)
      .sort((a, b) => compareOrdinal(String(a[0]), String(b[0])));
    return new Map(entries.map(([k, v]) => [String(k), sortJsonKeys(v)]));
  }
  if (typeof value === 'object') {
    const keys = Object.keys(value)
      .filter((key) => value[key] !== undefined)
      .sort(compareOrdinal);
    const sorted = new Map();
    for (const key of keys) {
      sorted.set(key, sortJsonKeys(value[key]));
    }
    return sorted;
  }
  return value;
}

/**
 * Deterministic canonical JSON string matching C# `CanonicalJson.Serialize`:
 * UTF-16 ordinal key sorting (`"10"` before `"2"`) and `.NET JavaScriptEncoder.Default` escaping.
 * @param {unknown} value
 * @returns {string}
 */
export function canonicalSerialize(value) {
  return serializeCanonicalNode(value);
}

/**
 * Parse raw RFC 8259 JSON and serialize canonically while preserving exact raw number lexemes
 * (`1.0`, `-0`, `2.50`, `1e21`), matching `CanonicalJson.Serialize(JsonNode.Parse(raw))`.
 * @param {string} rawText
 * @returns {string}
 */
export function canonicalSerializeJson(rawText) {
  const ast = parseContractJsonRaw(rawText, { preserveRawNumbers: true, rejectDuplicateKeys: false });
  return serializeCanonicalNode(ast);
}

/**
 * Compute lowercase SHA-256 request hash matching `CanonicalJson.HashRequest`.
 * @param {string | null} projectId
 * @param {string} contractVersion
 * @param {string} operation
 * @param {unknown} payload
 * @returns {string}
 */
export function hashCanonicalRequest(projectId, contractVersion, operation, payload) {
  const envelope = new Map([
    ['project_id', projectId ? projectId.toLowerCase() : null],
    ['contract_version', contractVersion ?? CONTRACT_INFO.version],
    ['operation', operation],
    ['payload', payload],
  ]);
  const canonical = serializeCanonicalNode(envelope);
  return crypto.createHash('sha256').update(canonical, 'utf8').digest('hex');
}

/**
 * Compute lowercase SHA-256 request hash directly from a raw JSON payload string so raw numeric
 * lexemes (`1.0`, `2.50`, `-0`) match `CanonicalJson.HashRequest(..., JsonNode.Parse(rawPayload))`.
 * @param {string | null} projectId
 * @param {string} contractVersion
 * @param {string} operation
 * @param {string} rawPayloadJson
 * @returns {string}
 */
export function hashCanonicalRequestJson(projectId, contractVersion, operation, rawPayloadJson) {
  const ast = parseContractJsonRaw(rawPayloadJson, { preserveRawNumbers: true, rejectDuplicateKeys: false });
  return hashCanonicalRequest(projectId, contractVersion, operation, ast);
}

function resolveTimestampToTicks(value) {
  if (typeof value === 'bigint') {
    if (value < DOTNET_MIN_TICKS || value > DOTNET_MAX_TICKS) {
      throw Fail.validation('Cursor timestamp is outside the .NET DateTimeOffset range.');
    }
    return value;
  }
  if (typeof value === 'string') {
    return parseUtcTimestampToTicks(value);
  }
  const rawMs = value instanceof Date ? value.getTime() : value;
  if (typeof rawMs !== 'number' || !Number.isFinite(rawMs)) {
    throw Fail.validation('Invalid cursor timestamp.');
  }
  const ms = Math.trunc(rawMs);
  if (ms < DOTNET_MIN_EPOCH_MS || ms > DOTNET_MAX_EPOCH_MS) {
    throw Fail.validation('Cursor timestamp is outside the .NET DateTimeOffset range.');
  }
  return (BigInt(ms) + DOTNET_UNIX_EPOCH_DIFF_MS) * TICKS_PER_MILLISECOND;
}

/**
 * Encode a stable pagination cursor matching `CursorCodec.Encode` (.NET `UtcTicks` truncated to ms).
 * @param {number | Date | bigint | string} createdAt
 * @param {string} id
 * @param {string | null} [branchId]
 * @returns {string}
 */
export function encodeCursor(createdAt, id, branchId = null) {
  const rawTicks = resolveTimestampToTicks(createdAt);
  const ticks = rawTicks - (rawTicks % TICKS_PER_MILLISECOND);
  if (typeof id !== 'string' || !UUID_RE.test(id)) {
    throw Fail.validation('Invalid cursor identifier.');
  }
  const normalizedId = id.toLowerCase();
  const raw = branchId
    ? (() => {
        if (typeof branchId !== 'string' || !UUID_RE.test(branchId)) {
          throw Fail.validation('Invalid cursor branch identifier.');
        }
        return `${ticks.toString()}:${normalizedId}:${branchId.toLowerCase()}`;
      })()
    : `${ticks.toString()}:${normalizedId}`;

  return Buffer.from(raw, 'utf8').toString('base64url');
}

function decodeCursorBase64(cursor) {
  if (!BASE64_CURSOR_RE.test(cursor) || cursor.length === 0) {
    return null;
  }
  const std = cursor.replaceAll('-', '+').replaceAll('_', '/');
  const rem = std.length % 4;
  if (rem === 1) return null;
  const padded = rem === 0 ? std : std + '='.repeat(4 - rem);

  const bytes = Buffer.from(padded, 'base64');
  // Re-verify canonical base64 padding bits match .NET Convert.FromBase64String length expectation.
  const expectedByteLen = Math.floor((padded.length * 3) / 4) - (padded.endsWith('==') ? 2 : padded.endsWith('=') ? 1 : 0);
  if (bytes.length !== expectedByteLen) {
    return null;
  }
  try {
    return utf8FatalDecoder.decode(bytes);
  } catch {
    return null;
  }
}

/**
 * Decode a `CursorCodec` cursor back into `.NET DateTimeOffset` range `[0, 3155378975999999999]`
 * ticks + metadata, or return `null` on invalid input.
 * Accepts 2-part legacy and 3-part branch-bound forms as well as unpadded/padded Base64(Url).
 * @param {string | null | undefined} cursor
 * @returns {{ ticks: bigint, createdAtMs: number, utcTimestamp: string, id: string, branchId: string | null } | null}
 */
export function tryDecodeCursor(cursor) {
  if (typeof cursor !== 'string' || cursor.trim().length === 0) return null;

  const raw = decodeCursorBase64(cursor);
  if (raw === null) return null;

  const parts = raw.split(':');
  if (parts.length !== 2 && parts.length !== 3) return null;
  if (!/^\d+$/.test(parts[0])) return null;
  if (!UUID_RE.test(parts[1])) return null;
  if (parts.length === 3 && !UUID_RE.test(parts[2])) return null;

  const ticks = BigInt(parts[0]);
  if (ticks < DOTNET_MIN_TICKS || ticks > DOTNET_MAX_TICKS) {
    return null;
  }

  const flooredMsTicks = ticks - (ticks % TICKS_PER_MILLISECOND);
  const createdAtMs = Number(flooredMsTicks / TICKS_PER_MILLISECOND - DOTNET_UNIX_EPOCH_DIFF_MS);
  const utcTimestamp = formatUtcTimestamp(flooredMsTicks);

  return {
    ticks,
    createdAtMs,
    utcTimestamp,
    id: parts[1].toLowerCase(),
    branchId: parts.length === 3 ? parts[2].toLowerCase() : null,
  };
}

/**
 * Strict RFC 8259 recursive-descent JSON parser matching `HarnessJson.Options`:
 * disallows comments, trailing commas, depth > 64, and optionally rejects duplicate object keys
 * (`ExactKeyMapConverter` / `ExactStringMapConverter`) or preserves exact numeric tokens (`RawJsonNumber`).
 * @param {string} text
 * @param {{ rejectDuplicateKeys?: boolean, preserveRawNumbers?: boolean, maxDepth?: number }} [options]
 * @returns {unknown}
 */
export function parseContractJsonRaw(text, options = {}) {
  if (typeof text !== 'string' || text.length === 0) {
    throw Fail.validation('The request body is not valid contract JSON.');
  }
  const rejectDuplicateKeys = options.rejectDuplicateKeys === true;
  const preserveRawNumbers = options.preserveRawNumbers === true;
  const maxDepth = options.maxDepth ?? MAX_JSON_DEPTH;

  let pos = 0;
  const len = text.length;

  function skipWs() {
    while (pos < len) {
      const ch = text.charCodeAt(pos);
      if (ch === 0x20 || ch === 0x09 || ch === 0x0A || ch === 0x0D) {
        pos += 1;
      } else {
        break;
      }
    }
  }

  function invalid() {
    return Fail.validation('The request body is not valid contract JSON.');
  }

  function readString() {
    if (text.charCodeAt(pos) !== 0x22) throw invalid();
    pos += 1;
    let out = '';
    while (pos < len) {
      const code = text.charCodeAt(pos);
      if (code === 0x22) {
        pos += 1;
        return out;
      }
      if (code < 0x20) throw invalid();
      if (code === 0x5C) {
        pos += 1;
        if (pos >= len) throw invalid();
        const esc = text[pos];
        pos += 1;
        switch (esc) {
          case '"': out += '"'; break;
          case '\\': out += '\\'; break;
          case '/': out += '/'; break;
          case 'b': out += '\b'; break;
          case 'f': out += '\f'; break;
          case 'n': out += '\n'; break;
          case 'r': out += '\r'; break;
          case 't': out += '\t'; break;
          case 'u': {
            if (pos + 4 > len) throw invalid();
            const hex = text.slice(pos, pos + 4);
            if (!/^[0-9a-fA-F]{4}$/.test(hex)) throw invalid();
            out += String.fromCharCode(Number.parseInt(hex, 16));
            pos += 4;
            break;
          }
          default:
            throw invalid();
        }
      } else {
        out += text[pos];
        pos += 1;
      }
    }
    throw invalid();
  }

  function readNumber() {
    const start = pos;
    if (text[pos] === '-') pos += 1;
    if (pos >= len) throw invalid();
    if (text[pos] === '0') {
      pos += 1;
      if (pos < len && text[pos] >= '0' && text[pos] <= '9') throw invalid();
    } else if (text[pos] >= '1' && text[pos] <= '9') {
      while (pos < len && text[pos] >= '0' && text[pos] <= '9') pos += 1;
    } else {
      throw invalid();
    }
    if (pos < len && text[pos] === '.') {
      pos += 1;
      if (pos >= len || text[pos] < '0' || text[pos] > '9') throw invalid();
      while (pos < len && text[pos] >= '0' && text[pos] <= '9') pos += 1;
    }
    if (pos < len && (text[pos] === 'e' || text[pos] === 'E')) {
      pos += 1;
      if (pos < len && (text[pos] === '+' || text[pos] === '-')) pos += 1;
      if (pos >= len || text[pos] < '0' || text[pos] > '9') throw invalid();
      while (pos < len && text[pos] >= '0' && text[pos] <= '9') pos += 1;
    }
    const lexeme = text.slice(start, pos);
    if (preserveRawNumbers) {
      return new RawJsonNumber(lexeme);
    }
    const parsed = Number(lexeme);
    if (!Number.isFinite(parsed)) throw invalid();
    return parsed;
  }

  function readValue(depth) {
    if (depth > maxDepth) {
      throw Fail.validation(`JSON nesting exceeds maximum depth (${maxDepth}).`);
    }
    skipWs();
    if (pos >= len) throw invalid();
    const ch = text[pos];
    if (ch === '{') {
      pos += 1;
      skipWs();
      const obj = Object.create(null);
      const seen = rejectDuplicateKeys ? new Set() : null;
      if (pos < len && text[pos] === '}') {
        pos += 1;
        return obj;
      }
      while (true) {
        skipWs();
        if (pos >= len || text[pos] !== '"') throw invalid();
        const key = readString();
        if (seen) {
          if (seen.has(key)) {
            throw Fail.validation(`Duplicate JSON property key '${key}'.`, key);
          }
          seen.add(key);
        }
        skipWs();
        if (pos >= len || text[pos] !== ':') throw invalid();
        pos += 1;
        const val = readValue(depth + 1);
        Object.defineProperty(obj, key, {
          value: val,
          enumerable: true,
          writable: true,
          configurable: true,
        });
        skipWs();
        if (pos < len && text[pos] === ',') {
          pos += 1;
          continue;
        }
        if (pos < len && text[pos] === '}') {
          pos += 1;
          return obj;
        }
        throw invalid();
      }
    }
    if (ch === '[') {
      pos += 1;
      skipWs();
      const arr = [];
      if (pos < len && text[pos] === ']') {
        pos += 1;
        return arr;
      }
      while (true) {
        arr.push(readValue(depth + 1));
        skipWs();
        if (pos < len && text[pos] === ',') {
          pos += 1;
          continue;
        }
        if (pos < len && text[pos] === ']') {
          pos += 1;
          return arr;
        }
        throw invalid();
      }
    }
    if (ch === '"') return readString();
    if (ch === 't' && text.startsWith('true', pos)) { pos += 4; return true; }
    if (ch === 'f' && text.startsWith('false', pos)) { pos += 5; return false; }
    if (ch === 'n' && text.startsWith('null', pos)) { pos += 4; return null; }
    if (ch === '-' || (ch >= '0' && ch <= '9')) return readNumber();
    throw invalid();
  }

  const root = readValue(0);
  skipWs();
  if (pos !== len) throw invalid();
  return root;
}

/**
 * Parse a contract JSON payload strictly (`JSON.parse` / RFC 8259 without comments or trailing commas).
 * Pass `{ rejectDuplicateKeys: true }` to fail on any repeated JSON object key.
 * @param {string} text
 * @param {{ rejectDuplicateKeys?: boolean }} [options]
 * @returns {unknown}
 */
export function strictParseJson(text, options = {}) {
  if (options.rejectDuplicateKeys) {
    return parseContractJsonRaw(text, { rejectDuplicateKeys: true, preserveRawNumbers: false });
  }
  if (typeof text !== 'string' || text.length === 0) {
    throw Fail.validation('The request body is not valid contract JSON.');
  }
  try {
    return JSON.parse(text);
  } catch {
    throw Fail.validation('The request body is not valid contract JSON.');
  }
}

/**
 * Enforce `JsonNumberHandling.Strict`: reject strings or booleans masquerading as numbers.
 * @param {unknown} value
 * @param {string} field
 * @param {{ integer?: boolean, min?: number, max?: number }} [bounds]
 * @returns {number}
 */
export function requireStrictNumber(value, field, bounds = {}) {
  if (typeof value !== 'number' || !Number.isFinite(value)) {
    throw Fail.validation(`${field} must be a strict JSON number.`, field);
  }
  if (bounds.integer && !Number.isSafeInteger(value)) {
    throw Fail.validation(`${field} must be an integer.`, field);
  }
  if (bounds.min !== undefined && value < bounds.min) {
    throw Fail.validation(`${field} is below the minimum (${bounds.min}).`, field);
  }
  if (bounds.max !== undefined && value > bounds.max) {
    throw Fail.validation(`${field} exceeds the maximum (${bounds.max}).`, field);
  }
  return value;
}

/**
 * Reject any property outside the contract's allowed field set (`UnmappedMemberHandling.Disallow`).
 * @param {unknown} obj
 * @param {ReadonlySet<string>} allowedKeys
 * @param {string} [contextName]
 * @returns {Record<string, unknown>}
 */
export function requireStrictObject(obj, allowedKeys, contextName = 'payload') {
  if (obj === null || typeof obj !== 'object' || Array.isArray(obj)) {
    throw Fail.validation(`${contextName} must be a JSON object.`);
  }
  const record = /** @type {Record<string, unknown>} */ (obj);
  for (const key of Object.keys(record)) {
    if (!allowedKeys.has(key)) {
      throw Fail.validation(`Unknown property '${key}' on ${contextName}.`, key);
    }
  }
  return record;
}

/**
 * Validate an already-parsed map preserving exact key casing (`ExactKeyMapConverter<T>`):
 * max 1024 entries, non-empty key <= 512 chars, non-null values.
 * Use `parseExactKeyMapJson` when parsing raw JSON text so duplicate JSON keys are also rejected.
 * @param {unknown} obj
 * @param {string} [field]
 * @returns {Record<string, unknown>}
 */
export function parseExactKeyMap(obj, field = 'map') {
  if (obj === null || typeof obj !== 'object' || Array.isArray(obj)) {
    throw Fail.validation(`Expected an object for ${field}.`, field);
  }
  const keys = Object.keys(obj);
  if (keys.length > 1024) {
    throw Fail.validation(`Map ${field} exceeds 1024 entries.`, field);
  }
  const result = Object.create(null);
  for (const key of keys) {
    const value = obj[key];
    if (key.length === 0 || key.length > 512 || value === null || value === undefined) {
      throw Fail.validation(`Invalid key or null value in ${field}.`, field);
    }
    Object.defineProperty(result, key, {
      value,
      enumerable: true,
      writable: true,
      configurable: true,
    });
  }
  return result;
}

/**
 * Parse raw JSON into an `ExactKeyMap` with duplicate-key rejection matching `ExactKeyMapConverter<T>`.
 * @param {string} rawText
 * @param {string} [field]
 * @returns {Record<string, unknown>}
 */
export function parseExactKeyMapJson(rawText, field = 'map') {
  const parsed = parseContractJsonRaw(rawText, { rejectDuplicateKeys: true, preserveRawNumbers: false });
  return parseExactKeyMap(parsed, field);
}

/**
 * Validate an already-parsed string map (`ExactStringMapConverter`): max 128 entries,
 * key 1..128 chars, string value <= 4096 chars.
 * Use `parseExactStringMapJson` when parsing raw JSON text so duplicate JSON keys are also rejected.
 * @param {unknown} obj
 * @param {string} [field]
 * @returns {Record<string, string>}
 */
export function parseExactStringMap(obj, field = 'map') {
  if (obj === null || typeof obj !== 'object' || Array.isArray(obj)) {
    throw Fail.validation(`Expected an object of strings for ${field}.`, field);
  }
  const keys = Object.keys(obj);
  if (keys.length > 128) {
    throw Fail.validation(`Map ${field} exceeds 128 entries.`, field);
  }
  const result = Object.create(null);
  for (const key of keys) {
    const value = obj[key];
    if (key.length < 1 || key.length > 128 || typeof value !== 'string' || value.length > 4096) {
      throw Fail.validation(`Invalid entry in ${field}.`, field);
    }
    Object.defineProperty(result, key, {
      value,
      enumerable: true,
      writable: true,
      configurable: true,
    });
  }
  return result;
}

/**
 * Parse raw JSON into an `ExactStringMap` with duplicate-key rejection matching `ExactStringMapConverter`.
 * @param {string} rawText
 * @param {string} [field]
 * @returns {Record<string, string>}
 */
export function parseExactStringMapJson(rawText, field = 'map') {
  const parsed = parseContractJsonRaw(rawText, { rejectDuplicateKeys: true, preserveRawNumbers: false });
  return parseExactStringMap(parsed, field);
}
