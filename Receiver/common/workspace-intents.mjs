// A small control read includes failed routes, without re-discovering projects,
// loading messages, or depending on a native session being ready.
import { setTimeout as delay } from 'node:timers/promises';
import { confirmedWorkspaceReceipt, sameReceiptGeneration } from './branch-sessions.mjs';
import { applyBrowserSitesSnapshot } from './browser-preview.mjs';
const uuid = value => typeof value === 'string' && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(value);
const invalid = () => { throw Object.assign(new Error('Invalid workspace control response.'), { code: 'WORKSPACE_CONTROL_INVALID' }); };
// A stream that stayed readable this long is healthy; only its first reconnect
// attempt is immediate, so repeated failures still enter the backoff schedule.
const STABLE_CONNECTION_MS = 1000;

export const newerWorkspaceIntent = (left, right) => left.generation > (right?.generation ?? -1)
  || left.generation === right?.generation && (left.permission_revision ?? 0) > (right.permission_revision ?? 0);

export async function loadWorkspaceIntents(hub, instanceId, bindings, enabled = true, options = {}) {
  if (!enabled || !bindings.length) return [];
  const response = await hub.get('/api/v1/receiver-workspaces', { receiver_instance_id: instanceId });
  return workspaceIntentChanges(response, instanceId, bindings, options);
}

// In branch-session mode this is the complete validated set, including unchanged
// generations. Callers reconcile disappearance only after validation succeeds.
export function workspaceIntentChanges(response, instanceId, bindings, { branchSessions = false, historyReceipts = false } = {}) {
  if (!bindings.length) return [];
  const connectorId = bindings[0].connectorId;
  if (!uuid(instanceId) || !uuid(connectorId) || bindings.some(binding => binding.connectorId !== connectorId)) invalid();
  if (response?.connector_id !== connectorId || response.receiver_instance_id !== instanceId || !Array.isArray(response.workspaces)) invalid();
  const seen = new Set();
  const changes = [];
  for (const item of response.workspaces) {
    const workspace = item?.workspace;
    const branchId = workspace?.branch_id;
    if (!uuid(item?.project_id) || !uuid(item?.membership_id)
      || branchId != null && !uuid(branchId) || branchSessions && !uuid(branchId)
      || item?.branch_id != null && item.branch_id !== branchId
      || !workspace || !Number.isSafeInteger(workspace.generation) || workspace.generation < 0
      || !Number.isSafeInteger(workspace.history_after_event_seq) || workspace.history_after_event_seq < 0
      || workspace.generation > 0 && !uuid(workspace.request_id)
      || workspace.permission_revision != null && (!Number.isSafeInteger(workspace.permission_revision) || workspace.permission_revision < 0)) invalid();
    const key = `${item.project_id.toLowerCase()}:${item.membership_id.toLowerCase()}:${branchId?.toLowerCase() ?? ''}`;
    if (seen.has(key)) invalid();
    seen.add(key);
    const matches = bindings.filter(value => value.project.project_id === item.project_id && value.membershipId === item.membership_id);
    const binding = matches.find(value => value.workspace?.branch_id === branchId) ?? matches[0];
    // A matching ready receipt is a history constraint, not a newer workspace or
    // permission intent. Legacy branch controls still need these confirmations.
    const history = historyReceipts && branchId && binding?.workspace?.branch_id === branchId
      && sameReceiptGeneration(workspace, binding.workspace) && confirmedWorkspaceReceipt(workspace);
    if (!branchSessions && binding?.workspace?.generation === workspace.generation &&
      (workspace.permission_revision ?? 0) < (binding.workspace.permission_revision ?? 0) && !history) continue;
    // Discovery remains responsible for membership changes. Never roll a newer
    // local intent back when a slower control response arrives out of order.
    if (binding && (branchSessions || history || newerWorkspaceIntent(workspace, binding.workspace))) changes.push({ binding, workspace });
  }
  return changes;
}

/** One authenticated stream per receiver. The Hub sends a complete snapshot on
 * connect/reconnect, so no durable cursor or periodic workspace read is needed.
 * onSnapshot only validates/queues work; native application runs independently.
 */
export class WorkspaceIntentSubscription {
  constructor({ hub, instanceId, onSnapshot, onSnapshotQueued, onSnapshotSettled, onSnapshotConnected, onModelSettingsChange,
    onInboxWake, onNativePrewarm, onError, applyBrowserSites = applyBrowserSitesSnapshot,
    backoffMs = [1000, 2000, 5000, 10000, 30000] }) {
    Object.assign(this, { hub, instanceId, onSnapshot, onSnapshotQueued, onSnapshotSettled, onSnapshotConnected,
      onModelSettingsChange, onInboxWake, onNativePrewarm, onError, applyBrowserSites, backoffMs });
    // Snapshot application is serialized independently from frame reads so a slow
    // native/browser apply cannot hold back a following inbox_wake frame.
    this.snapshotChain = Promise.resolve();
    this.controlSequence = 0;
    this.stopEpoch = 0;
    this.modelNoticeSequence = 0;
    this.pendingModelTokens = new Set();
  }
  // Only explicit inbox wakes after the initial snapshot can admit a read-ahead.
  // The token is local to this stream and is never serialized.
  get stableInboxStream() {
    return this.liveInboxStream && this.hasModelVersion && this.wanted
      && performance.now() - this.liveInboxStream.since >= STABLE_CONNECTION_MS
      ? this.liveInboxStream : null;
  }

  get hasPendingModelVersion() { return this.pendingModelTokens.size > 0; }
  start() {
    this.wanted = true;
    if (this.running) {
      if (this.controller?.signal.aborted) this.running.finally(() => { if (this.wanted) this.start(); });
      return;
    }
    const controller = new AbortController();
    this.controller = controller;
    this.running = this.run(controller.signal).finally(() => {
      if (this.controller === controller) { this.controller = null; this.running = null; }
    });
  }
  async run(signal) {
    let attempt = 0;
    let immediateAttempt = false;
    while (!signal.aborted) {
      // Abort only this connection when background snapshot work fails; the outer
      // signal still decides whether the subscription as a whole should stop.
      const connection = new AbortController();
      const abortConnection = () => connection.abort();
      signal.addEventListener('abort', abortConnection, { once: true });
      // A connection's queued control work becomes invalid when any of it fails.
      // The next full snapshot is authoritative; stale frames must not apply.
      const token = { stale: false };
      const stopEpoch = this.stopEpoch;
      let snapshotError = null;
      let announcedSnapshot = false;
      let receivedFrame = false;
      let firstFrameAt = null;
      const noteFrame = () => {
        receivedFrame = true;
        if (firstFrameAt === null) firstFrameAt = performance.now();
      };
      try {
        let previousWorkspace;
        let previousModelVersion;
        let previousCatalogRefresh;
        const query = { receiver_instance_id: this.instanceId, ...(this.onInboxWake ? { inbox_wake: 'true' } : {}) };
        if (this.onNativePrewarm) query.native_prewarm = 'true';
        let snapshotConnector;
        for await (const frame of this.hub.events('/api/v1/receiver-workspaces/events', query, { signal: connection.signal })) {
          if (signal.aborted) return;
          if (frame.event === 'native_prewarm') {
            // Optional, lossy hint. It cannot replace a snapshot or block inbox reads.
            if (!query.native_prewarm || !announcedSnapshot || token.stale) continue;
            let hint;
            try { hint = JSON.parse(frame.data); } catch { continue; }
            if (uuid(hint?.project_id) && uuid(hint.membership_id) && uuid(hint.branch_id))
              this.onNativePrewarm?.(hint, snapshotConnector);
            continue;
          }
          if (frame.event === 'inbox_wake') {
            let wake;
            try { wake = JSON.parse(frame.data); } catch { invalid(); }
            if (!wake || !uuid(wake.project_id)) invalid();
            noteFrame();
            this.onInboxWake?.(wake.project_id);
            continue;
          }
          if (frame.event !== 'workspace_intents') continue;
          let snapshot;
          try { snapshot = JSON.parse(frame.data); } catch { invalid(); }
          if (snapshot?.receiver_instance_id !== this.instanceId || !uuid(snapshot.connector_id) || !Array.isArray(snapshot.workspaces)) invalid();
          noteFrame();
          snapshotConnector = snapshot.connector_id;
          const workspace = JSON.stringify([snapshot.connector_id, snapshot.workspaces]);
          const applySnapshot = workspace !== previousWorkspace;
          let sequence = null;
          if (applySnapshot) {
            previousWorkspace = workspace;
            sequence = ++this.controlSequence;
            // Fast, synchronous fence before the slow application starts: a wake
            // may ingest immediately but must not submit in a route whose control
            // snapshot is still pending.
            this.onSnapshotQueued?.(snapshot, sequence);
          }
          const version = snapshot.model_settings_version;
          this.hasModelVersion = typeof version === 'string' && /^[a-f0-9]{64}$/i.test(version);
          const refresh = uuid(snapshot.model_catalog_refresh_id) ? snapshot.model_catalog_refresh_id : null;
          const requested = refresh && refresh !== previousCatalogRefresh ? refresh : null;
          const modelChanged = Boolean(requested || (this.hasModelVersion && version !== previousModelVersion));
          previousModelVersion = version;
          previousCatalogRefresh = refresh;
          // Every new connection (initial or reconnect) sends a fresh authoritative
          // snapshot without replaying missed inbox_wake notifications. Let the owner
          // trigger one durable Inbox catch-up per project as soon as validation passed.
          // Delivery gates (workspace / model confirmation) remain authoritative.
          if (!announcedSnapshot) {
            announcedSnapshot = true;
            this.liveInboxStream = { since: performance.now() };
            this.onSnapshotConnected?.(snapshot);
          }
          if (applySnapshot || modelChanged) {
            const modelToken = modelChanged ? ++this.modelNoticeSequence : null;
            if (modelToken !== null) this.pendingModelTokens.add(modelToken);
            this.snapshotChain = this.snapshotChain.then(async () => {
              try {
                if (token.stale || stopEpoch !== this.stopEpoch) return;
                if (applySnapshot) {
                  await this.onSnapshot(snapshot, sequence);
                  // Control intents are applied; release the native-input fence before
                  // optional preview synchronization, which cannot invalidate a route.
                  this.onSnapshotSettled?.(snapshot, sequence);
                  try { await this.applyBrowserSites?.(snapshot); } catch { /* previews stay usable */ }
                }
                // Model settings follow their control snapshot, preserving the old
                // frame order instead of notifying ahead of a slow/failed apply.
                if (modelChanged) this.onModelSettingsChange?.(requested);
              } finally {
                if (modelToken !== null) this.pendingModelTokens.delete(modelToken);
              }
            }).catch(error => {
              token.stale = true;
              this.pendingModelTokens.clear();
              if (!snapshotError) {
                snapshotError = error;
                try { Promise.resolve(this.onError?.(error)).catch(() => {}); } catch { /* best-effort report */ }
              }
              connection.abort();
            });
          }
        }
      } catch (error) {
        token.stale = true;
        this.liveInboxStream = null;
        if (signal.aborted) return;
        if (!snapshotError) await this.onError?.(error);
      } finally {
        this.liveInboxStream = null;
        signal.removeEventListener('abort', abortConnection);
        this.hasModelVersion = false;
        this.pendingModelTokens.clear();
      }
      if (signal.aborted) return;
      const stable = receivedFrame && firstFrameAt !== null
        && performance.now() - firstFrameAt >= STABLE_CONNECTION_MS;
      // Try the first reconnect immediately after an established stream ends.
      // Once that one-shot retry also fails, keep the configured backoff schedule.
      if (stable || (attempt === 0 && receivedFrame && !immediateAttempt)) {
        attempt = 0;
        immediateAttempt = true;
        continue;
      }
      immediateAttempt = false;
      try { await delay(this.backoffMs[Math.min(attempt++, this.backoffMs.length - 1)], undefined, { signal }); }
      catch { if (signal.aborted) return; }
    }
  }
  async stop() {
    this.wanted = false;
    // Invalidate queued control work before draining: a stopped subscription must
    // not apply a snapshot after shutdown began.
    this.stopEpoch++;
    this.pendingModelTokens.clear();
    this.hasModelVersion = false;
    this.controller?.abort();
    await this.running;
    // Preserve shutdown ordering for work already queued; the chain never rejects.
    await this.snapshotChain;
  }
}
