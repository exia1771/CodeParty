import { normalizeGuidD } from '../tenant/data-directory.mjs';

/**
 * Reserved wake-up channel for receiver control metadata (`EventNotifier.ReceiverWorkspaceChannel`).
 * Never written as a persisted project event row.
 */
export const RECEIVER_WORKSPACE_CHANNEL = '00000000-0000-0000-0000-000000000000';

/**
 * In-process post-commit project event wake-up notifier matching `HarnessHub.Application.Events.EventNotifier`.
 */
export function createEventNotifier() {
  /** @type {Map<string, Set<(sequence: number, projectId: string) => void>>} */
  const groups = new Map();

  function keyOf(projectId) {
    if (projectId === RECEIVER_WORKSPACE_CHANNEL) return RECEIVER_WORKSPACE_CHANNEL;
    return normalizeGuidD(projectId) ?? RECEIVER_WORKSPACE_CHANNEL;
  }

  return Object.freeze({
    subscribe(projectId, listener) {
      if (typeof listener !== 'function') {
        throw new TypeError('Event listener must be a function.');
      }
      const key = keyOf(projectId);
      let set = groups.get(key);
      if (!set) {
        set = new Set();
        groups.set(key, set);
      }
      set.add(listener);
      return () => {
        const current = groups.get(key);
        if (current) {
          current.delete(listener);
          if (current.size === 0) groups.delete(key);
        }
      };
    },

    notify(projectId, sequence) {
      const key = keyOf(projectId);
      const set = groups.get(key);
      if (!set) return;
      for (const listener of Array.from(set)) {
        listener(sequence, key);
      }
    },

    subscriberCount(projectId) {
      const set = groups.get(keyOf(projectId));
      return set ? set.size : 0;
    },
  });
}

/**
 * In-process post-commit inbox wake-up notifier matching `HarnessHub.Application.Events.ReceiverInboxNotifier`.
 */
export function createReceiverInboxNotifier() {
  const MAX_PENDING_PROJECTS = 256;
  /** @type {Map<string, Set<{ add: (projectId: string) => void }>>} */
  const subscribers = new Map();

  return Object.freeze({
    subscribe(connectorId, onWake = null) {
      const normConnector = normalizeGuidD(connectorId);
      if (!normConnector) {
        throw new Error('ReceiverInboxNotifier requires a valid connectorId.');
      }
      const pending = new Set();
      const entry = {
        add(projectId) {
          if (pending.size < MAX_PENDING_PROJECTS && pending.add(projectId) && typeof onWake === 'function') {
            onWake(projectId);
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
      for (const entry of group) {
        entry.add(normProject);
      }
    },
  });
}
