/**
 * Reusable Node metadata for the Hub desktop administration RPC boundary.
 *
 * Captured from the real C# contracts and `DesktopProtocol.Services`/`IsDesktopMethod`/
 * `MethodKey` at commit 99b367e. This module contains no authentication, routing, transport or
 * method execution: a future Node desktop endpoint must bind these descriptors to real services
 * with the same authorization, session and business behavior as the C# host.
 */
import { deepFreeze } from './freeze.mjs';
import { DESKTOP_SERVICES } from './methods.mjs';
import {
  ATTACHMENT_UPLOAD_CONSTANTS,
  CONTRACT_VERSION,
  CORE_HEADERS,
  DESKTOP_CONSTANTS,
  DESKTOP_PROTOCOL,
  DESKTOP_RPC_ENVELOPE,
  MESSAGE_RECEIPT_CONSTANTS,
  NEGOTIATED_HEADERS,
  negotiateDesktopHeaders,
} from './protocol.mjs';

export {
  ATTACHMENT_UPLOAD_CONSTANTS,
  CONTRACT_VERSION,
  CORE_HEADERS,
  DESKTOP_CONSTANTS,
  DESKTOP_PROTOCOL,
  DESKTOP_RPC_ENVELOPE,
  MESSAGE_RECEIPT_CONSTANTS,
  NEGOTIATED_HEADERS,
  negotiateDesktopHeaders,
};

/** Commit whose real C# reflection output this metadata reproduces. */
export const SOURCE_COMMIT = '99b367efe81064bfdb70133fc41de8940cf8b75f';

export const DESKTOP_SERVICE_KEYS = deepFreeze(DESKTOP_SERVICES.map((service) => service.key));

const servicesByKey = new Map(DESKTOP_SERVICES.map((service) => [service.key, service]));

if (servicesByKey.size !== DESKTOP_SERVICES.length) {
  throw new Error('Desktop service metadata contains duplicate service keys.');
}

for (const service of DESKTOP_SERVICES) {
  const methodKeys = service.methods.map((method) => method.methodKey);
  if (new Set(methodKeys).size !== methodKeys.length) {
    throw new Error(`Desktop service '${service.key}' contains duplicate method keys.`);
  }
}

function serviceOrThrow(serviceKey) {
  if (typeof serviceKey !== 'string' || !servicesByKey.has(serviceKey)) {
    const rendered = typeof serviceKey === 'string' ? `'${serviceKey}'` : String(serviceKey);
    throw new RangeError(
      `Unknown desktop service ${rendered}; expected one of ${DESKTOP_SERVICE_KEYS.join(', ')}.`,
    );
  }
  return servicesByKey.get(serviceKey);
}

function methodKeyOrThrow(methodKey) {
  if (typeof methodKey !== 'string' || methodKey.length === 0) {
    throw new TypeError('Desktop method key must be a non-empty string.');
  }
  return methodKey;
}

/** Frozen desktop service descriptors (`{ key, contract, methods, excludedMethods }`). */
export function listServices() {
  return DESKTOP_SERVICES;
}

/** One frozen service descriptor. */
export function getService(serviceKey) {
  return serviceOrThrow(serviceKey);
}

/** Frozen allowed method descriptors for one service. */
export function listMethods(serviceKey) {
  return serviceOrThrow(serviceKey).methods;
}

/** One allowed method descriptor, or `null` when the key is not on this service's allowlist. */
export function getMethod(serviceKey, methodKey) {
  const service = serviceOrThrow(serviceKey);
  const key = methodKeyOrThrow(methodKey);
  return service.methods.find((method) => method.methodKey === key) ?? null;
}

/** All overloads for a CLR method name, in reflected order. */
export function getMethodsByName(serviceKey, methodName) {
  const service = serviceOrThrow(serviceKey);
  if (typeof methodName !== 'string' || methodName.length === 0) {
    throw new TypeError('Desktop method name must be a non-empty string.');
  }
  return deepFreeze(service.methods.filter((method) => method.name === methodName));
}

/** `true` when the method key is on the service allowlist. */
export function isSupportedMethod(serviceKey, methodKey) {
  return getMethod(serviceKey, methodKey) !== null;
}

/**
 * Rebuild the CLR MethodKey format used by `DesktopProtocol.MethodKey`:
 * `Name(Type,Type,...)` over wire parameters (CancellationToken is excluded by the caller).
 */
export function buildMethodKey(methodName, parameterTypes) {
  if (typeof methodName !== 'string' || !/^[A-Za-z_][A-Za-z0-9_]*$/.test(methodName)) {
    throw new TypeError('Method name must be a CLR identifier.');
  }
  if (!Array.isArray(parameterTypes) || !parameterTypes.every((type) => typeof type === 'string')) {
    throw new TypeError('parameterTypes must be an array of CLR type strings.');
  }
  return `${methodName}(${parameterTypes.join(',')})`;
}

/** Wire parameters for a method descriptor, excluding CancellationToken. */
export function wireParameters(method) {
  if (method === null || typeof method !== 'object' || !Array.isArray(method.parameters)) {
    throw new TypeError('wireParameters requires a desktop method descriptor.');
  }
  return deepFreeze(method.parameters.filter((parameter) => !parameter.cancellation));
}
