/**
 * Strict desktop RPC argument binding.
 *
 * Supported CLR types are listed explicitly below. Complex contract DTOs are not guessed: callers
 * must register a `defineDto` binder for each actual DTO type they implement. An unregistered type
 * fails with `UNSUPPORTED_CAPABILITY` instead of accepting arbitrary objects.
 */
import { BusinessError, BUSINESS_ERROR_CODES, Fail } from '../../contracts/errors.mjs';
import { RawJsonNumber, requireStrictObject, parseUtcTimestampToTicks } from '../../contracts/json.mjs';

const GUID_D = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function typeError(expected, path) {
  return Fail.validation(`Desktop argument '${path}' must be ${expected}.`, path);
}

/** Bind a JSON string to a canonical lowercase `D` GUID. */
export function uuidBinder(value, path) {
  if (typeof value !== 'string' || !GUID_D.test(value)) throw typeError('a UUID string', path);
  return value.toLowerCase();
}

/** Bind a JSON string. */
export function stringBinder(value, path) {
  if (typeof value !== 'string') throw typeError('a string', path);
  return value;
}

/** Bind a JSON boolean without coercing strings or numbers. */
export function booleanBinder(value, path) {
  if (typeof value !== 'boolean') throw typeError('a boolean', path);
  return value;
}

function rawLexeme(value) {
  return value instanceof RawJsonNumber ? value.lexeme : null;
}

function strictInteger(value, path, min, max) {
  const lexeme = rawLexeme(value);
  let number;
  if (lexeme !== null) {
    if (!/^-?(?:0|[1-9]\d*)$/.test(lexeme)) throw typeError('an integer', path);
    number = Number(lexeme);
    if (!Number.isSafeInteger(number)) {
      throw Fail.validation(`Desktop argument '${path}' is outside the safe JavaScript integer range.`, path);
    }
  } else {
    if (typeof value !== 'number' || !Number.isSafeInteger(value)) throw typeError('an integer', path);
    number = value;
  }
  if (number < min || number > max) {
    throw Fail.validation(`Desktop argument '${path}' is outside the allowed range.`, path);
  }
  return number;
}

/** Bind a strict 32-bit integer. */
export function int32Binder(value, path) {
  return strictInteger(value, path, -2_147_483_648, 2_147_483_647);
}

/**
 * Bind a strict integer that remains a safe JavaScript number. The C# contracts use `long`;
 * values beyond 2^53 are rejected here rather than silently losing precision.
 */
export function int64Binder(value, path) {
  return strictInteger(value, path, Number.MIN_SAFE_INTEGER, Number.MAX_SAFE_INTEGER);
}

/** Bind a finite JSON number (C# `double`/`decimal` source values are not coerced from strings). */
export function numberBinder(value, path) {
  const lexeme = rawLexeme(value);
  const number = lexeme === null ? value : Number(lexeme);
  if (typeof number !== 'number' || !Number.isFinite(number)) {
    throw typeError('a strict JSON number', path);
  }
  return number;
}

/** Validate an RFC 3339 timestamp string and preserve it. */
export function timestampBinder(value, path) {
  if (typeof value !== 'string') throw typeError('an RFC 3339 timestamp string', path);
  parseUtcTimestampToTicks(value);
  return value;
}

function materializeJson(value) {
  if (value instanceof RawJsonNumber) {
    const number = Number(value.lexeme);
    if (!Number.isFinite(number)) throw new Error('JSON number is not finite.');
    return number;
  }
  if (Array.isArray(value)) return value.map(materializeJson);
  if (value !== null && typeof value === 'object') {
    return Object.fromEntries(Object.entries(value).map(([key, child]) => [key, materializeJson(child)]));
  }
  return value;
}

/** Bind any JSON value, rejecting JavaScript `undefined`. Raw number tokens become numbers. */
export function jsonBinder(value, path) {
  if (value === undefined) throw typeError('valid JSON', path);
  return materializeJson(value);
}

/** Build an array binder; `maxLength` mirrors bounded contract lists when specified. */
export function arrayOf(itemBinder, { maxLength = null } = {}) {
  const bindItem = toBinder(itemBinder);
  return (value, path) => {
    if (!Array.isArray(value)) throw typeError('an array', path);
    if (maxLength !== null && value.length > maxLength) {
      throw Fail.validation(`Desktop argument '${path}' exceeds ${maxLength} items.`, path);
    }
    return value.map((item, index) => bindItem(item, `${path}[${index}]`));
  };
}

/** Wrap a binder so JSON null is accepted (for nullable DTO fields). */
export function nullable(binder) {
  const bind = toBinder(binder);
  return (value, path) => (value === null ? null : bind(value, path));
}

/** Bind one of an exact set of strings. */
export function enumOf(values) {
  if (!Array.isArray(values) || values.length === 0 || !values.every((value) => typeof value === 'string')) {
    throw new TypeError('enumOf requires a non-empty array of strings.');
  }
  const allowed = new Set(values);
  return (value, path) => {
    if (typeof value !== 'string' || !allowed.has(value)) {
      throw Fail.validation(`Desktop argument '${path}' is not one of: ${values.join(', ')}.`, path);
    }
    return value;
  };
}

function toBinder(value) {
  if (typeof value === 'function') return value;
  if (value !== null && typeof value === 'object' && typeof value.bind === 'function') {
    return (input, path) => value.bind(input, path);
  }
  throw new TypeError('A binder must be a function or an object with bind(value, path).');
}

/**
 * Define a strict contract DTO binder.
 *
 * Fields use wire (snake_case) names. Unknown properties and missing required fields are rejected;
 * nullable fields require `allowsNull: true`. Optional fields are omitted when absent.
 *
 * @param {{ name: string, fields: Record<string, { binder: unknown, required?: boolean, allowsNull?: boolean }> }} definition
 */
export function defineDto({ name, fields }) {
  if (typeof name !== 'string' || name.length === 0) throw new TypeError('DTO name must be a non-empty CLR type string.');
  if (fields === null || typeof fields !== 'object' || Array.isArray(fields)) {
    throw new TypeError('DTO fields must be an object.');
  }

  const entries = Object.entries(fields).map(([field, definition]) => {
    if (definition === null || typeof definition !== 'object') throw new TypeError(`DTO field '${field}' is invalid.`);
    return {
      field,
      binder: toBinder(definition.binder),
      required: definition.required !== false,
      allowsNull: definition.allowsNull === true,
    };
  });
  const allowed = new Set(entries.map((entry) => entry.field));

  return Object.freeze({
    clrType: name,
    bind(value, path = name) {
      const record = requireStrictObject(value, allowed, path);
      const result = {};
      for (const entry of entries) {
        if (!Object.hasOwn(record, entry.field)) {
          if (entry.required) {
            throw Fail.validation(`Desktop argument '${path}.${entry.field}' is required.`, `${path}.${entry.field}`);
          }
          continue;
        }
        const raw = record[entry.field];
        const fieldPath = `${path}.${entry.field}`;
        if (raw === null) {
          if (!entry.allowsNull) throw Fail.validation('A required desktop argument is null.', fieldPath);
          result[entry.field] = null;
          continue;
        }
        result[entry.field] = entry.binder(raw, fieldPath);
      }
      return result;
    },
  });
}

const BASE_BINDERS = Object.freeze({
  'System.Guid': uuidBinder,
  'System.String': stringBinder,
  'System.Boolean': booleanBinder,
  'System.Int32': int32Binder,
  'System.Int64': int64Binder,
  'System.Double': numberBinder,
  'System.Decimal': numberBinder,
  'System.Text.Json.JsonElement': jsonBinder,
  'System.Collections.Generic.IReadOnlyList`1[System.Guid]': arrayOf(uuidBinder),
  'System.Collections.Generic.IReadOnlyList`1[System.String]': arrayOf(stringBinder),
  'System.Nullable`1[System.Guid]': uuidBinder,
  'System.Nullable`1[System.Int64]': int64Binder,
  'System.Nullable`1[System.Boolean]': booleanBinder,
});

/** CLR types bound without caller-provided DTO definitions. */
export const SUPPORTED_PARAMETER_TYPES = Object.freeze(Object.keys(BASE_BINDERS).sort());

/**
 * Create a read-only binder registry. Base primitive types cannot be silently overridden;
 * custom binders are for contract DTOs.
 *
 * @param {Record<string, unknown> | Map<string, unknown>} [customBinders]
 */
export function createBinderRegistry(customBinders = {}) {
  const binders = new Map(Object.entries(BASE_BINDERS));
  const entries = customBinders instanceof Map ? customBinders.entries() : Object.entries(customBinders);
  for (const [type, binder] of entries) {
    if (typeof type !== 'string' || type.length === 0) throw new TypeError('Binder type must be a non-empty CLR type string.');
    if (binders.has(type)) throw new RangeError(`A binder for '${type}' is already registered.`);
    binders.set(type, toBinder(binder));
  }

  return Object.freeze({
    get(type) {
      return binders.get(type) ?? null;
    },
    has(type) {
      return binders.has(type);
    },
    types: Object.freeze([...binders.keys()].sort()),
  });
}

function bindParameter(parameter, value, binders) {
  if (value === null) {
    if (parameter.allowsNull !== true) {
      throw Fail.validation('A required desktop argument is null.', parameter.name);
    }
    return null;
  }

  const binder = binders.get(parameter.clrType);
  if (binder === null) {
    throw new BusinessError(
      BUSINESS_ERROR_CODES.UnsupportedCapability,
      `Desktop parameter type '${parameter.clrType}' is not supported by this Node RPC slice.`,
      { details: { field: parameter.name, type: parameter.clrType } },
    );
  }
  return binder(value, parameter.name);
}

/**
 * Bind wire arguments to the full CLR parameter list, injecting the cancellation token at its
 * reflected position. The argument count must match exactly (C# does not apply defaults on wire).
 *
 * @param {{ parameters: Array<{ name: string, clrType: string, cancellation: boolean, allowsNull: boolean, position: number }> }} method
 * @param {unknown[]} arguments_
 * @param {{ binders: ReturnType<typeof createBinderRegistry>, cancellationToken: object }} options
 */
export function bindArguments(method, arguments_, { binders, cancellationToken }) {
  if (method === null || typeof method !== 'object' || !Array.isArray(method.parameters)) {
    throw new TypeError('bindArguments requires a desktop method descriptor.');
  }
  if (!Array.isArray(arguments_)) throw new TypeError('Wire arguments must be an array.');
  if (cancellationToken === null || typeof cancellationToken !== 'object' || typeof cancellationToken.aborted !== 'boolean') {
    throw new TypeError('A cancellation token (AbortSignal-like object) is required.');
  }

  const wireParameters = method.parameters.filter((parameter) => parameter.cancellation !== true);
  if (arguments_.length !== wireParameters.length) {
    throw Fail.validation('The desktop argument count is invalid.');
  }

  const bound = new Array(method.parameters.length);
  let wireIndex = 0;
  for (const parameter of method.parameters) {
    if (parameter.cancellation === true) {
      bound[parameter.position] = cancellationToken;
      continue;
    }
    bound[parameter.position] = bindParameter(parameter, arguments_[wireIndex], binders);
    wireIndex += 1;
  }
  return bound;
}
