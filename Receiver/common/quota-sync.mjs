// Account-level display snapshots only. Never persist account identity or native error text.
const codes = new Set(['unavailable', 'unauthorized', 'rate_limited', 'unsupported']);
const uuid = value => typeof value === 'string' && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(value);
const fault = () => Object.assign(new Error('QUOTA_SYNC_UNAVAILABLE'), { code: 'QUOTA_SYNC_UNAVAILABLE' });
const invalid = () => { throw fault(); };
const object = value => value && typeof value === 'object' && !Array.isArray(value);
const keys = (value, allowed) => { if (!object(value) || Object.keys(value).some(key => !allowed.includes(key))) invalid(); };
const text = (value, maximum) => typeof value === 'string' && value.trim().length > 0 && value.length <= maximum
  && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
const timestamp = value => typeof value === 'string' && /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|[+-]\d\d:\d\d)$/.test(value) && Number.isFinite(Date.parse(value));
const decimal = value => typeof value === 'string' && /^-?\d{1,18}(?:\.\d{1,12})?$/.test(value);

/** Validate and copy the contract's allowlist, keeping native objects out of HTTP bodies. */
export function normalizeQuotaSnapshot(value, now = Date.now()) {
  if (value === null) return null;
  keys(value, ['observed_at', 'plan', 'stale_after_seconds', 'meters', 'error']);
  if (!timestamp(value.observed_at) || Date.parse(value.observed_at) > now + 300_000
    || !Array.isArray(value.meters) || value.meters.length > 16) invalid();
  if (value.plan != null && !text(value.plan, 32)) invalid();
  if (value.stale_after_seconds != null && (!Number.isInteger(value.stale_after_seconds)
    || value.stale_after_seconds < 60 || value.stale_after_seconds > 86400)) invalid();
  const ids = new Set();
  for (const meter of value.meters) {
    keys(meter, ['id', 'label', 'label_key', 'label_subject', 'kind', 'unit', 'currency', 'unit_label', 'remaining', 'limit', 'resets_at',
      'window_seconds', 'level', 'quality', 'observed_at']);
    if (typeof meter.id !== 'string' || !/^[a-z0-9][a-z0-9_.-]{0,63}$/.test(meter.id) || ids.has(meter.id)
      || !text(meter.label, 24)
      || (meter.label_key != null && !text(meter.label_key, 64))
      || (meter.label_subject != null && !text(meter.label_subject, 64))
      || !['window', 'period', 'balance', 'credits', 'other'].includes(meter.kind)
      || !['percent', 'currency', 'tokens', 'requests', 'credits'].includes(meter.unit)
      || !['reported', 'estimated'].includes(meter.quality)) invalid();
    ids.add(meter.id);
    if (meter.unit === 'currency' ? typeof meter.currency !== 'string' || !/^[A-Z]{3}$/.test(meter.currency) : meter.currency != null) invalid();
    if (meter.unit_label != null && (meter.unit !== 'credits' || !text(meter.unit_label, 8))) invalid();
    if (meter.remaining != null && !decimal(meter.remaining)) invalid();
    if (meter.limit != null && (!decimal(meter.limit) || meter.limit.startsWith('-'))) invalid();
    if (meter.unit === 'percent' && (meter.limit != null || meter.remaining != null
      && (Number(meter.remaining) < 0 || Number(meter.remaining) > 100))) invalid();
    if (meter.resets_at != null && !timestamp(meter.resets_at)) invalid();
    if (meter.observed_at != null && (!timestamp(meter.observed_at) || Date.parse(meter.observed_at) > Date.parse(value.observed_at))) invalid();
    if (meter.window_seconds != null && (!Number.isInteger(meter.window_seconds) || meter.window_seconds < 1 || meter.window_seconds > 31622400)) invalid();
    if (meter.level != null && !['normal', 'low', 'critical', 'exhausted'].includes(meter.level)) invalid();
  }
  if (value.error != null) {
    keys(value.error, ['code', 'at']);
    if (!codes.has(value.error.code) || !timestamp(value.error.at) || Date.parse(value.error.at) > now + 300_000) invalid();
  }
  return structuredClone(value);
}

const errorCode = error => codes.has(error?.code) ? error.code
  : [401, 403].includes(error?.status) ? 'unauthorized' : error?.status === 429 ? 'rate_limited' : 'unavailable';
const contents = snapshot => snapshot === null ? 'null' : JSON.stringify({ ...snapshot, observed_at: undefined,
  meters: snapshot.meters.map(meter => ({ ...meter, observed_at: undefined })) });

export class QuotaSync {
  constructor({ now = Date.now } = {}) {
    this.now = now;
    this.enabled = false;
    this.displayMetadata = false;
    this.epoch = 0;
    this.revision = 0;
    this.lastAttempt = -Infinity;
    this.reset();
  }
  reset(preserveSnapshot = false) {
    if (!preserveSnapshot) this.snapshot = null;
    this.lastRefresh = -Infinity;
    this.lastPublished = -Infinity;
    this.acknowledged = undefined;
    this.connectorId = null;
    this.dirty = true;
    this.syncing = null;
  }
  configure(enabled, hubInstanceId, instanceId, { displayMetadata = false } = {}) {
    const nextDisplayMetadata = displayMetadata === true;
    if (enabled !== this.enabled || hubInstanceId !== this.hubInstanceId || instanceId !== this.instanceId) {
      this.epoch++;
      this.reset(hubInstanceId === this.hubInstanceId && instanceId === this.instanceId);
    } else if (nextDisplayMetadata !== this.displayMetadata && enabled === true) {
      this.dirty = true;
    }
    this.enabled = enabled === true;
    this.displayMetadata = nextDisplayMetadata;
    this.hubInstanceId = hubInstanceId;
    this.instanceId = instanceId;
  }
  changed() { this.revision++; this.dirty = true; }
  async sync({ hub, renew, refresh }) {
    if (!this.enabled || !this.hubInstanceId || !this.instanceId) return false;
    if (this.syncing) return this.syncing;
    const now = this.now();
    const interval = Math.max(30_000, (this.snapshot?.stale_after_seconds ?? 900) * 500);
    const periodic = now - this.lastPublished >= interval;
    if (now - this.lastAttempt < 30_000 || !this.dirty && !periodic) return false;
    const epoch = this.epoch, revision = this.revision, instanceId = this.instanceId, displayMetadata = this.displayMetadata;
    const current = () => this.enabled && this.epoch === epoch;
    this.lastAttempt = now; // Failed HTTP calls are throttled too.
    const operation = (async () => {
      if (!await renew() || !current()) throw fault();
      let snapshot;
      try { snapshot = normalizeQuotaSnapshot(await refresh(), this.now()); }
      catch (error) {
        snapshot = { ...(this.snapshot ?? { observed_at: new Date(this.now()).toISOString(), meters: [] }),
          error: { code: errorCode(error), at: new Date(this.now()).toISOString() } };
      }
      if (!current()) throw fault();
      const wireSnapshot = !displayMetadata && snapshot
        ? { ...snapshot, meters: snapshot.meters.map(({ label_key: _k, label_subject: _s, ...rest }) => rest) }
        : snapshot;
      this.snapshot = snapshot;
      this.lastRefresh = this.now();
      // A turn-end poll with unchanged values needn't renew the display's observation age.
      if (!periodic && this.acknowledged === contents(wireSnapshot)) {
        if (revision === this.revision) this.dirty = false;
        return false;
      }
      const result = await hub.post('/api/v1/receiver-quotas/sync', { receiver_instance_id: instanceId, snapshot: wireSnapshot });
      if (!current() || !uuid(result?.connector_id) || this.connectorId && result.connector_id !== this.connectorId
        || !Object.hasOwn(result, 'accepted_observed_at')
        || (snapshot === null ? result.accepted_observed_at !== null : !timestamp(result.accepted_observed_at)
          || Date.parse(result.accepted_observed_at) < Date.parse(snapshot.observed_at))) throw fault();
      this.connectorId = result.connector_id;
      this.acknowledged = contents(wireSnapshot);
      this.lastPublished = this.now();
      if (revision === this.revision) this.dirty = false;
      return true;
    })();
    this.syncing = operation;
    try { return await operation; }
    finally { if (this.syncing === operation) this.syncing = null; }
  }
}
