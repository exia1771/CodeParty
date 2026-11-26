// Route-independent cumulative snapshots. An ACK is a watermark, never a monetary delta.
const fault = () => Object.assign(new Error('COST_SYNC_UNAVAILABLE'), { code: 'COST_SYNC_UNAVAILABLE' });
const connectorId = value => typeof value === 'string' && /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i.test(value) && value.length === 36;

export class CostSync {
  constructor(ledger) { this.ledger = ledger; this.enabled = false; this.epoch = 0; this.hubInstanceId = null; this.instanceId = null;
    this.connectorId = null; this.accepted = new Map(); this.syncing = null; }
  configure(enabled, hubInstanceId, instanceId) {
    if (enabled !== this.enabled || hubInstanceId !== this.hubInstanceId || instanceId !== this.instanceId) {
      this.epoch++;
      this.connectorId = null;
      this.accepted.clear();
      this.syncing = null;
    }
    this.enabled = enabled;
    this.hubInstanceId = hubInstanceId;
    this.instanceId = instanceId;
  }
  async sync({ hub, renew }) {
    if (!this.enabled || !this.hubInstanceId || !this.instanceId) return;
    if (this.syncing) return this.syncing;
    const epoch = this.epoch, hubInstanceId = this.hubInstanceId, instanceId = this.instanceId;
    const current = () => this.enabled && this.epoch === epoch && this.hubInstanceId === hubInstanceId && this.instanceId === instanceId;
    const operation = (async () => {
      if (!await renew() || !current()) throw fault();
      if (!this.connectorId) {
        const probe = await hub.post('/api/v1/receiver-costs/sync', { receiver_instance_id: instanceId, scopes: [] });
        if (!current() || !connectorId(probe?.connector_id) || !Array.isArray(probe.accepted) || probe.accepted.length) throw fault();
        this.connectorId = probe.connector_id;
      }
      const authenticatedConnector = this.connectorId;
      const context = { hubInstanceId, connectorId: authenticatedConnector };
      await this.ledger.recover(context);
      const pending = this.ledger.scopes(context).filter(scope => scope.revision > (this.accepted.get(scope.scope_id) ?? 0));
      for (let index = 0; index < pending.length; index += 64) {
        if (!current() || this.connectorId !== authenticatedConnector) throw fault();
        const scopes = pending.slice(index, index + 64);
        const result = await hub.post('/api/v1/receiver-costs/sync', { receiver_instance_id: instanceId, scopes });
        if (!current() || result?.connector_id !== authenticatedConnector || this.connectorId !== authenticatedConnector
          || !Array.isArray(result.accepted) || result.accepted.length !== scopes.length) throw fault();
        const requested = new Map(scopes.map(scope => [scope.scope_id, scope.revision])), acknowledgements = new Map();
        for (const item of result.accepted) {
          const revision = requested.get(item?.scope_id);
          if (revision === undefined || acknowledgements.has(item.scope_id) || !Number.isSafeInteger(item.revision) || item.revision < revision) throw fault();
          acknowledgements.set(item.scope_id, revision); // never acknowledge a newer local snapshot than the one actually sent
        }
        for (const [key, revision] of acknowledgements) this.accepted.set(key, Math.max(this.accepted.get(key) ?? 0, revision));
      }
    })();
    this.syncing = operation;
    try { await operation; }
    finally { if (this.syncing === operation) this.syncing = null; }
  }
}
