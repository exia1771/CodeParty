// A small control read includes failed routes, without re-discovering projects,
// loading messages, or depending on a native session being ready.
import { setTimeout as delay } from 'node:timers/promises';
import { confirmedWorkspaceReceipt, sameReceiptGeneration } from './branch-sessions.mjs';
import { applyBrowserSitesSnapshot } from './browser-preview.mjs';
const uuid = value => typeof value === 'string' && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(value);
const invalid = () => { throw Object.assign(new Error('Invalid workspace control response.'), { code: 'WORKSPACE_CONTROL_INVALID' }); };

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
  constructor({ hub, instanceId, onSnapshot, onModelSettingsChange, onInboxWake, onError,
    applyBrowserSites = applyBrowserSitesSnapshot, backoffMs = [1000, 2000, 5000, 10000, 30000] }) {
    Object.assign(this, { hub, instanceId, onSnapshot, onModelSettingsChange, onInboxWake, onError,
      applyBrowserSites, backoffMs });
    // Snapshot application is serialized independently from frame reads so a slow
    // native/browser apply cannot hold back a following inbox_wake frame.
    this.snapshotChain = Promise.resolve();
  }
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
    while (!signal.aborted) {
      // Abort only this connection when background snapshot work fails; the outer
      // signal still decides whether the subscription as a whole should stop.
      const connection = new AbortController();
      const abortConnection = () => connection.abort();
      signal.addEventListener('abort', abortConnection, { once: true });
      let snapshotError = null;
      try {
        let previousWorkspace;
        let previousModelVersion;
        let previousCatalogRefresh;
        const query = { receiver_instance_id: this.instanceId, ...(this.onInboxWake ? { inbox_wake: 'true' } : {}) };
        for await (const frame of this.hub.events('/api/v1/receiver-workspaces/events', query, { signal: connection.signal })) {
          if (signal.aborted) return;
          if (frame.event === 'inbox_wake') {
            let wake;
            try { wake = JSON.parse(frame.data); } catch { invalid(); }
            if (!wake || !uuid(wake.project_id)) invalid();
            attempt = 0;
            this.onInboxWake?.(wake.project_id);
            continue;
          }
          if (frame.event !== 'workspace_intents') continue;
          let snapshot;
          try { snapshot = JSON.parse(frame.data); } catch { invalid(); }
          if (snapshot?.receiver_instance_id !== this.instanceId || !uuid(snapshot.connector_id) || !Array.isArray(snapshot.workspaces)) invalid();
          const workspace = JSON.stringify([snapshot.connector_id, snapshot.workspaces]);
          if (workspace !== previousWorkspace) {
            previousWorkspace = workspace;
            this.snapshotChain = this.snapshotChain.then(async () => {
              await this.onSnapshot(snapshot);
              try { await this.applyBrowserSites?.(snapshot); } catch { /* previews stay usable */ }
            }).catch(error => {
              if (!snapshotError) {
                snapshotError = error;
                try { Promise.resolve(this.onError?.(error)).catch(() => {}); } catch { /* best-effort report */ }
              }
              connection.abort();
            });
          }
          const version = snapshot.model_settings_version;
          this.hasModelVersion = typeof version === 'string' && /^[a-f0-9]{64}$/i.test(version);
          const refresh = uuid(snapshot.model_catalog_refresh_id) ? snapshot.model_catalog_refresh_id : null;
          const requested = refresh && refresh !== previousCatalogRefresh ? refresh : null;
          if (requested || (this.hasModelVersion && version !== previousModelVersion))
            this.onModelSettingsChange?.(requested);
          previousModelVersion = version;
          previousCatalogRefresh = refresh;
          attempt = 0;
        }
      } catch (error) {
        if (signal.aborted) return;
        if (!snapshotError) await this.onError?.(error);
      } finally {
        signal.removeEventListener('abort', abortConnection);
        this.hasModelVersion = false;
      }
      if (signal.aborted) return;
      try { await delay(this.backoffMs[Math.min(attempt++, this.backoffMs.length - 1)], undefined, { signal }); }
      catch { if (signal.aborted) return; }
    }
  }
  async stop() {
    this.wanted = false;
    this.controller?.abort();
    await this.running;
    // Preserve shutdown ordering for work already queued; the chain never rejects.
    await this.snapshotChain;
  }
}
