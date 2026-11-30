/**
 * In-memory desktop session presence for the worker-side `/desktop/v1` adapter.
 *
 * Mirrors the lease/renew/release portion of C# `DesktopSessionPresence`: a session is created or
 * refreshed by touch/renew, removed by release, and expires after 45 seconds without contact.
 * Foreground branch reporting remains business/RPC behavior; this registry only tracks presence.
 */
import { Fail } from '../../contracts/errors.mjs';

const GUID_D = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const GUID_N = /^[0-9a-f]{32}$/i;
const GUID_B = /^\{[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\}$/i;
const GUID_P = /^\([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\)$/i;
export const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';
export const DEFAULT_SESSION_LEASE_MS = 45_000;

/**
 * Parse a GUID string with the formats accepted by C# `Guid.TryParse` (D/N/B/P plus surrounding
 * whitespace) and return canonical lowercase D. Returns null for non-GUID input.
 */
export function tryParseGuid(value) {
  if (typeof value !== 'string') return null;
  const text = value.trim();
  let normalized = text;
  if (GUID_B.test(text) || GUID_P.test(text)) normalized = text.slice(1, -1);
  else if (GUID_N.test(text)) {
    normalized = `${text.slice(0, 8)}-${text.slice(8, 12)}-${text.slice(12, 16)}-${text.slice(16, 20)}-${text.slice(20)}`;
  }
  return GUID_D.test(normalized) ? normalized.toLowerCase() : null;
}

/**
 * Parse the `X-HarnessHub-Desktop-Session` header with `Guid.TryParse` semantics (including
 * whitespace and D/N/B/P forms). Absent is null; malformed or `Guid.Empty` is validation.
 * C# `RequireSession` supplies no `details.field`, so neither does this parser.
 */
export function parseDesktopSessionId(value) {
  if (value === undefined || value === null) return null;
  const text = Array.isArray(value) ? value[0] : value;
  const sessionId = tryParseGuid(text);
  if (sessionId === null || sessionId === EMPTY_GUID) {
    throw Fail.validation('A desktop connection session is required.');
  }
  return sessionId;
}

/**
 * @param {{ leaseMs?: number, now?: () => number }} [options]
 */
export function createDesktopSessionRegistry({ leaseMs = DEFAULT_SESSION_LEASE_MS, now = Date.now } = {}) {
  if (!Number.isSafeInteger(leaseMs) || leaseMs <= 0) throw new TypeError('leaseMs must be a positive integer.');
  if (typeof now !== 'function') throw new TypeError('now must be a function.');

  const sessions = new Map();

  function expire() {
    const current = now();
    for (const [id, touchedAt] of sessions) {
      if (current - touchedAt >= leaseMs) sessions.delete(id);
    }
  }

  return Object.freeze({
    touch(sessionId) {
      expire();
      sessions.set(sessionId, now());
    },
    renew(sessionId) {
      expire();
      sessions.set(sessionId, now());
    },
    release(sessionId) {
      sessions.delete(sessionId);
    },
    isActive(sessionId) {
      expire();
      return sessions.has(sessionId);
    },
    expire,
    size() {
      expire();
      return sessions.size;
    },
    leaseMs,
  });
}
