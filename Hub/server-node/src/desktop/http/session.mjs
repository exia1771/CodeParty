/**
 * In-memory desktop session presence for the worker-side `/desktop/v1` adapter.
 *
 * Mirrors the lease/renew/release portion of C# `DesktopSessionPresence`: a session is created or
 * refreshed by touch/renew, removed by release, and expires after 45 seconds without contact.
 * Foreground branch reporting remains business/RPC behavior; this registry only tracks presence.
 */
import { Fail } from '../../contracts/errors.mjs';

const SESSION_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const EMPTY_GUID = '00000000-0000-0000-0000-000000000000';
export const DEFAULT_SESSION_LEASE_MS = 45_000;

/** Parse the `X-HarnessHub-Desktop-Session` value; null/undefined is absent, invalid is validation. */
export function parseDesktopSessionId(value) {
  if (value === undefined || value === null) return null;
  const text = Array.isArray(value) ? value[0] : value;
  if (typeof text !== 'string' || !SESSION_RE.test(text) || text.toLowerCase() === EMPTY_GUID) {
    throw Fail.validation('A desktop connection session is required.', 'desktop_session');
  }
  return text.toLowerCase();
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
