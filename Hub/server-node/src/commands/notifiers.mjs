import { normalizeGuidD } from '../tenant/data-directory.mjs';

/**
 * Reserved wake-up channel for receiver control metadata (`EventNotifier.ReceiverWorkspaceChannel`).
 * Never written as a persisted project event row.
 */
export const RECEIVER_WORKSPACE_CHANNEL = '00000000-0000-0000-0000-000000000000';
export const DEFAULT_EVENT_CHANNEL_CAPACITY = 256;
export const DEFAULT_INBOX_PENDING_CAPACITY = 256;

function safeInvokeCallback(fn, arg1, arg2, onError) {
  if (typeof fn !== 'function') return;
  try {
    fn(arg1, arg2);
  } catch (error) {
    if (typeof onError === 'function') {
      try {
        onError(error);
      } catch {
        // Error handler must never break post-commit isolation.
      }
    }
  }
}

/**
 * In-process bounded post-commit project event wake-up notifier matching
 * `HarnessHub.Application.Events.EventNotifier`:
 * - Per-subscriber bounded buffer (`capacity = 256`, `DropOldest` matching `BoundedChannelFullMode.DropOldest`)
 * - Subscriber callback errors are isolated per subscriber and never propagate back to `notify()`
 *
 * @param {{ capacity?: number, onError?: (error: unknown) => void }} [options]
 */
export function createEventNotifier(options = {}) {
  const defaultCapacity = Number.isInteger(options.capacity) && options.capacity > 0
    ? options.capacity
    : DEFAULT_EVENT_CHANNEL_CAPACITY;
  const onError = options.onError ?? null;

  /** @type {Map<string, Set<{ push: (sequence: number, key: string) => void }>>} */
  const groups = new Map();

  function keyOf(projectId) {
    if (projectId === RECEIVER_WORKSPACE_CHANNEL) return RECEIVER_WORKSPACE_CHANNEL;
    return normalizeGuidD(projectId) ?? RECEIVER_WORKSPACE_CHANNEL;
  }

  return Object.freeze({
    subscribe(projectId, listenerOrOptions = null, maybeOptions = {}) {
      let listener = null;
      let subOptions = maybeOptions;
      if (typeof listenerOrOptions === 'function') {
        listener = listenerOrOptions;
      } else if (listenerOrOptions && typeof listenerOrOptions === 'object') {
        subOptions = listenerOrOptions;
        listener = typeof subOptions.listener === 'function' ? subOptions.listener : null;
      } else if (listenerOrOptions !== null && listenerOrOptions !== undefined) {
        throw new TypeError('Event listener must be a function or options object.');
      }

      const capacity = Number.isInteger(subOptions?.capacity) && subOptions.capacity > 0
        ? subOptions.capacity
        : defaultCapacity;
      const key = keyOf(projectId);
      const buffer = [];
      let disposed = false;

      const entry = {
        push(sequence, targetKey) {
          if (disposed) return;
          if (buffer.length >= capacity) {
            buffer.shift();
          }
          buffer.push(sequence);
          if (listener) {
            safeInvokeCallback(listener, sequence, targetKey, onError);
          }
        },
      };

      let set = groups.get(key);
      if (!set) {
        set = new Set();
        groups.set(key, set);
      }
      set.add(entry);

      const dispose = () => {
        if (disposed) return;
        disposed = true;
        const current = groups.get(key);
        if (current) {
          current.delete(entry);
          if (current.size === 0) groups.delete(key);
        }
        buffer.length = 0;
      };

      dispose.dispose = dispose;
      dispose.drain = () => {
        const items = buffer.slice();
        buffer.length = 0;
        return items;
      };
      return dispose;
    },

    notify(projectId, sequence) {
      const key = keyOf(projectId);
      const set = groups.get(key);
      if (!set) return;
      for (const entry of Array.from(set)) {
        entry.push(sequence, key);
      }
    },

    subscriberCount(projectId) {
      const set = groups.get(keyOf(projectId));
      return set ? set.size : 0;
    },
  });
}

/**
 * In-process post-commit inbox wake-up notifier matching `HarnessHub.Application.Events.ReceiverInboxNotifier`:
 * - Deduplicates pending project IDs per subscriber up to bounded capacity (`256` by default)
 * - Suppresses duplicate wake notifications for already-queued projects until `drain()`
 * - Isolates per-subscriber wake callback exceptions so committed commands and peer subscribers succeed
 *
 * @param {{ capacity?: number, onError?: (error: unknown) => void }} [options]
 */
export function createReceiverInboxNotifier(options = {}) {
  const maxPendingProjects = Number.isInteger(options.capacity) && options.capacity > 0
    ? options.capacity
    : DEFAULT_INBOX_PENDING_CAPACITY;
  const onError = options.onError ?? null;

  /** @type {Map<string, Set<{ add: (projectId: string) => void }>>} */
  const subscribers = new Map();

  return Object.freeze({
    subscribe(connectorId, onWake = null) {
      const normConnector = normalizeGuidD(connectorId);
      if (!normConnector) {
        throw new Error('ReceiverInboxNotifier requires a valid connectorId.');
      }
      const pending = new Set();
      let disposed = false;

      const entry = {
        add(projectId) {
          if (disposed || pending.size >= maxPendingProjects || pending.has(projectId)) {
            return;
          }
          pending.add(projectId);
          if (onWake) {
            safeInvokeCallback(onWake, projectId, undefined, onError);
          }
        },
      };

      let group = subscribers.get(normConnector);
      if (!group) {
        group = new Set();
        subscribers.set(normConnector, group);
      }
      group.add(entry);

      return {
        drain() {
          const snapshot = Array.from(pending);
          pending.clear();
          return snapshot;
        },
        dispose() {
          if (disposed) return;
          disposed = true;
          const current = subscribers.get(normConnector);
          if (current) {
            current.delete(entry);
            if (current.size === 0) subscribers.delete(normConnector);
          }
          pending.clear();
        },
      };
    },

    notify(connectorId, projectId) {
      const normConnector = normalizeGuidD(connectorId);
      const normProject = normalizeGuidD(projectId);
      if (!normConnector || !normProject) return;
      const group = subscribers.get(normConnector);
      if (!group) return;
      for (const entry of Array.from(group)) {
        entry.add(normProject);
      }
    },
  });
}
