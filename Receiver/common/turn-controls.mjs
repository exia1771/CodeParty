// Manual stop is pinned to a single native input attempt. Polling is independent
// of the inbox loop which is intentionally awaiting that input without a deadline.
import { randomUUID } from 'node:crypto';

export async function confirmNativeCompletion(promise, timeoutMs = 30000) {
  let timer;
  try {
    return await Promise.race([promise, new Promise((_, reject) => {
      timer = setTimeout(() => reject(Object.assign(new Error('Native interruption was not confirmed.'), { code: 'INTERRUPT_UNCONFIRMED' })), timeoutMs);
    })]);
  } finally { clearTimeout(timer); }
}

export class TurnControls {
  constructor() { this.enabled = false; this.active = new Map(); this.receipts = new Map(); this.syncing = null; }
  configure(enabled) { this.enabled = enabled; }
  begin(key, info, cancel) {
    const execution = { ...info, executionId: randomUUID(), startedAt: new Date().toISOString(),
      stopRequested: false, nativeStarted: false, cancel };
    this.active.set(key, execution);
    return execution;
  }
  describe(key) {
    const current = this.active.get(key);
    return this.enabled && current ? { execution_id: current.executionId, action_id: current.actionId, started_at: current.startedAt } : null;
  }
  complete(key, execution) { if (this.active.get(key) === execution) this.active.delete(key); }
  current(key, execution) { return this.active.get(key) === execution; }
  async sync({ hub, instanceId, routes }) {
    if (!this.enabled) return;
    if (this.syncing) return this.syncing;
    const run = Promise.all(routes.map(route => this.syncRoute(hub, instanceId, route)));
    this.syncing = run;
    try { await run; } finally { if (this.syncing === run) this.syncing = null; }
  }
  async syncRoute(hub, instanceId, route) {
    const { key, projectId, membershipId, generation, branchId } = route;
    const branch = branchId ? { branch_id: branchId } : {};
    const sent = this.active.get(key), pending = this.receipts.get(key);
    const body = { membership_id: membershipId, receiver_instance_id: instanceId, generation,
      ...branch,
      ...(sent ? { execution_id: sent.executionId, action_id: sent.actionId } : {}),
      ...(pending && pending.membershipId === membershipId && pending.generation === generation ? { receipt: pending.receipt } : {}) };
    const reply = await hub.post(`/api/v1/projects/${projectId}/receiver-turn-controls/sync`, body);
    if (body.receipt && this.receipts.get(key) === pending) this.receipts.delete(key);
    const request = reply?.stop_request;
    if (!request || request.state !== 'requested' || request.receiver_instance_id !== instanceId
      || request.membership_id !== membershipId || request.generation !== generation
      || branchId && request.branch_id !== branchId) return;
    const receipt = { request_id: request.request_id, execution_id: request.execution_id, action_id: request.action_id,
      state: 'already_finished' };
    // The HTTP response can arrive after another native input has started. Match
    // the request against the actual local owner now, never the sent snapshot.
    const current = this.active.get(key);
    if (current && this.current(key, current) && current.executionId === request.execution_id && current.actionId === request.action_id) {
      // The synchronous flag invalidates approval callbacks and prevents a
      // publication reminder before the native cancellation roundtrip completes.
      current.stopRequested = true;
      try {
        if (current.stopRequestId !== request.request_id) {
          current.stopRequestId = request.request_id;
          current.stopping = Promise.resolve().then(() => current.cancel(current));
        }
        receipt.state = await current.stopping;
      }
      catch (error) { receipt.state = 'failed'; receipt.error_code = error?.code === 'CONTROL_UNAVAILABLE' ? 'control_unavailable' : 'interrupt_unconfirmed'; }
      if (!['interrupted', 'already_finished', 'failed'].includes(receipt.state)) {
        receipt.state = 'failed'; receipt.error_code = 'interrupt_unconfirmed';
      }
      if (receipt.state === 'failed' && !receipt.error_code) receipt.error_code = 'interrupt_unconfirmed';
    }
    const saved = { membershipId, generation, receipt };
    this.receipts.set(key, saved);
    // Flush promptly. If transport fails the exact receipt is retried unchanged.
    await hub.post(`/api/v1/projects/${projectId}/receiver-turn-controls/sync`, {
      membership_id: membershipId, receiver_instance_id: instanceId, generation, ...branch, receipt });
    if (this.receipts.get(key) === saved) this.receipts.delete(key);
  }
}
