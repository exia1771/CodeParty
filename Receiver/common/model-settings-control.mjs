// Connector-scoped model intent, plus per-route (conversation) overrides when the Hub declares
// receiver_route_model_overrides (Hub docs/contracts/receiver-route-model-settings.md).
// Contains settings metadata only, never prompts or native errors.
import { catalogOf, selectableServiceTier } from './runtime-settings.mjs';

const fault = () => Object.assign(new Error('MODEL_SETTINGS_UNAVAILABLE'), { code: 'MODEL_SETTINGS_UNAVAILABLE' });
const same = (left, right) => left?.revision === right?.revision && left?.model_id === right?.model_id
  && left?.reasoning_effort === right?.reasoning_effort && (left?.provider ?? null) === (right?.provider ?? null);
const sameNativeSettings = (left, right) => left != null && left.model_id === right.model_id
  && left.reasoning_effort === right.reasoning_effort && (left.provider ?? null) === (right.provider ?? null)
  && (left.service_tier ?? null) === (right.service_tier ?? null);
const providerField = value => value?.provider != null ? { provider: value.provider } : {};
const tierField = value => value?.service_tier != null ? { service_tier: value.service_tier } : {};
const validProvider = value => value == null || typeof value === 'string' && value.length <= 128 && value.trim().length > 0
  && !/[\u0000-\u001f\u007f-\u009f]/.test(value) && value.isWellFormed();
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
/** At most this many route receipts per sync (receiver-route-model-settings §3). */
export const ROUTE_RECEIPT_LIMIT = 200;
const routeKeyOf = (identity, branchOverrides = false) => identity && typeof identity.projectId === 'string' && typeof identity.membershipId === 'string'
  ? `${identity.projectId.toLowerCase()}:${identity.membershipId.toLowerCase()}`
    + (branchOverrides ? `:${identity.branchId?.toLowerCase() ?? ''}` : '') : null;
/** What a native session must run: the route revision and the connector revision it inherits are both part of it. */
export const targetSignature = target => JSON.stringify([target.source, target.route_revision, target.connector_revision,
  target.model_id, target.reasoning_effort, target.provider ?? null, target.service_tier ?? null]);

export class ModelSettingsControl {
  constructor(models = [], { expandModel = null, trySetTurnSpeed = null } = {}) {
    this.trySetTurnSpeed = trySetTurnSpeed;
    this.expandModel = typeof expandModel === 'function' ? expandModel : null;
    this.providerCatalog = catalogOf(this.expandModel ? models.map(this.expandModel) : models);
    this.configuredCatalog = catalogOf(models);
    this.providers = false;
    this.catalog = catalogOf(this.configuredCatalog.models.filter(item => item.provider === undefined));
    this.enabled = false;
    this.synced = false;
    this.desired = null;
    this.states = new Map();
    this.applying = new Map();
    this.syncing = null;
    this.exchangeChain = Promise.resolve();
    this.intentChain = Promise.resolve();
    this.intentRead = false;
    this.sentObservation = null;
    this.scope = null;
    this.epoch = 0;
    this.intentNotice = 0;
    this.readIntentNotice = 0;
    this.connectorId = null;
    // Route overrides (only while the Hub declares the entry): routeKey → { revision, model_id, reasoning_effort }.
    this.routeOverrides = false;
    this.branchOverrides = false;
    this.serviceTiers = false;
    // undefined until the first probe, null when the probe found no speed support.
    this.nativeSpeeds = undefined;
    this.nativeDefaultsSupported = false;
    this.nativeDefault = null;
    this.overrides = new Map();
    this.identities = new Map();
    this.sentRoutes = new Map();
  }

  configure(enabled, scope = this.scope, routeOverrides = this.routeOverrides, providers = false, branchOverrides = false,
    serviceTiers = false, nativeDefaults = false, intentRead = false) {
    routeOverrides = enabled && routeOverrides === true;
    providers = enabled && providers === true;
    branchOverrides = routeOverrides && branchOverrides === true;
    serviceTiers = branchOverrides && serviceTiers === true;
    intentRead = enabled && intentRead === true;
    if (scope !== this.scope || !serviceTiers) this.nativeSpeeds = undefined;
    if (scope !== this.scope || enabled !== this.enabled || routeOverrides !== this.routeOverrides || providers !== this.providers
      || branchOverrides !== this.branchOverrides || serviceTiers !== this.serviceTiers || intentRead !== this.intentRead) {
      this.epoch++;
      this.synced = false;
      this.readIntentNotice = this.intentNotice;
      this.desired = null;
      this.states.clear();
      this.connectorId = null;
      this.overrides.clear();
      this.sentRoutes.clear();
      this.sentObservation = null;
    }
    this.enabled = enabled;
    this.scope = scope;
    this.routeOverrides = routeOverrides;
    this.branchOverrides = branchOverrides;
    this.providers = providers;
    this.serviceTiers = serviceTiers;
    this.intentRead = intentRead;
    this.nativeDefaultsSupported = enabled && nativeDefaults === true;
    this.catalog = this.#currentCatalog();
  }

  /** Positive receiver-default evidence only. Unknown never overwrites a cached default. */
  updateNativeDefault(metadata) {
    if (!metadata || typeof metadata.model !== 'string') return false;
    const candidate = { model_id: metadata.model, ...(metadata.modelProvider != null ? { provider: metadata.modelProvider } : {}) };
    const expanded = this.expandModel ? this.expandModel(candidate) : candidate;
    const validText = (value, maximum, empty = false) => typeof value === 'string' && value.length <= maximum
      && (empty || value.trim().length > 0) && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
    if (!validText(expanded.model_id, 512) || !validProvider(expanded.provider)) return false;
    const previousEffort = this.nativeDefault?.model_id === expanded.model_id
      && (this.nativeDefault?.provider ?? null) === (expanded.provider ?? null)
      ? this.nativeDefault.reasoning_effort : null;
    const next = { model_id: expanded.model_id, ...providerField(expanded),
      reasoning_effort: validText(metadata.reasoningEffort, 64, true) ? metadata.reasoningEffort : previousEffort };
    if (JSON.stringify(next) === JSON.stringify(this.nativeDefault)) return false;
    this.nativeDefault = next;
    return true;
  }

  get awaitingLatestIntent() { return this.readIntentNotice !== this.intentNotice; }

  noticeIntentChanged() { this.intentNotice++; }

  updateCatalog(models) {
    const configured = catalogOf(models);
    if (configured.version === this.configuredCatalog.version) return;
    const expanded = this.expandModel ? catalogOf(models.map(this.expandModel)) : configured;
    this.configuredCatalog = configured;
    this.providerCatalog = expanded;
    this.#refreshCatalog();
  }

  updateNativeSpeeds(capabilities = null) {
    if (!this.serviceTiers) return;
    this.nativeSpeeds = capabilities;
    this.#refreshCatalog();
  }

  #currentCatalog() {
    const base = this.providers ? this.providerCatalog : catalogOf(this.configuredCatalog.models.filter(item => item.provider === undefined));
    return this.serviceTiers && this.nativeSpeeds ? catalogOf(base.models, this.nativeSpeeds) : base;
  }

  #refreshCatalog() {
    const next = this.#currentCatalog();
    if (next.version === this.catalog.version) return;
    this.catalog = next;
    this.sentRoutes.clear();
    if (this.intentRead) {
      // Display catalog refreshes do not change the active selection or the native
      // settings already applied to a session. Retry targets that become available.
      for (const [key, state] of this.states) {
        if (state.error === 'catalog_changed' && this.available(state.target)) this.states.delete(key);
      }
      return;
    }
    this.epoch++;
    this.synced = false;
    this.states.clear();
  }

  available(selection = this.desired) {
    if (!selection || selection.model_id === null) return true;
    const model = this.catalog.models.find(item => item.model_id === selection.model_id && (item.provider ?? null) === (selection.provider ?? null));
    const tier = selection.service_tier;
    return Boolean(model && (model.reasoning_efforts.length
      ? model.reasoning_efforts.includes(selection.reasoning_effort) : selection.reasoning_effort === null)
      && (tier == null || this.serviceTiers && model.service_tiers?.length &&
        (tier === 'default' || model.service_tiers.includes(tier))));
  }

  #acceptOverrides(list) {
    if (list === undefined || list === null) list = [];
    if (!Array.isArray(list) || list.length > 10000) throw fault();
    const next = new Map();
    for (const item of list) {
      if (!item || typeof item.project_id !== 'string' || !UUID.test(item.project_id) || typeof item.membership_id !== 'string'
        || !UUID.test(item.membership_id) || this.branchOverrides && !UUID.test(item.branch_id)
        || !Number.isSafeInteger(item.revision) || item.revision <= 0) throw fault();
      const model = item.model_id ?? null, effort = item.reasoning_effort ?? null;
      if (!(model === null || typeof model === 'string' && model.length > 0 && model.length <= 512)
        || !(effort === null || typeof effort === 'string' && effort.length <= 64) || model === null && effort !== null
        || !validProvider(item.provider) || !this.providers && item.provider != null || model === null && item.provider != null
        || (item.service_tier != null && (!this.serviceTiers || model === null || !selectableServiceTier(item.service_tier)))) throw fault();
      const key = routeKeyOf({ projectId: item.project_id, membershipId: item.membership_id, branchId: item.branch_id }, this.branchOverrides);
      if (next.has(key)) throw fault();
      const known = this.overrides.get(key);
      // A view never moves a route backwards; the same revision must keep its value.
      if (known && known.revision > item.revision) { next.set(key, known); continue; }
      if (known && known.revision === item.revision && (known.model_id !== model || known.reasoning_effort !== effort
        || (known.provider ?? null) !== (item.provider ?? null) ||
        (known.service_tier ?? null) !== (item.service_tier ?? null))) throw fault();
      next.set(key, { revision: item.revision, model_id: model, reasoning_effort: effort, ...providerField(item), ...tierField(item) });
    }
    return next;
  }

  accept(view, instanceId) {
    if (view?.catalog?.version !== this.catalog.version) throw fault();
    this.#acceptIntent(view, instanceId);
  }

  #checkInstance(view, instanceId) {
    if (!view || view.receiver_instance_id !== instanceId || typeof view.connector_id !== 'string' || !view.connector_id
      || this.connectorId && view.connector_id !== this.connectorId) throw fault();
  }

  #acceptIntent(view, instanceId) {
    this.#checkInstance(view, instanceId);
    if (!Number.isSafeInteger(view.revision) || view.revision < 0) throw fault();
    const desired = view.desired ?? null;
    if (desired && (desired.revision !== view.revision || !Number.isSafeInteger(desired.revision) || desired.revision <= 0
      || typeof desired.model_id !== 'string' || !desired.model_id || desired.model_id.length > 512
      || !validProvider(desired.provider) || !this.providers && desired.provider != null
      || !(desired.reasoning_effort === null || typeof desired.reasoning_effort === 'string' && desired.reasoning_effort.length <= 64))) throw fault();
    if (this.synced && (view.revision < (this.desired?.revision ?? 0)
      || view.revision === this.desired?.revision && !same(desired, this.desired))) throw fault();
    const overrides = this.routeOverrides ? this.#acceptOverrides(view.route_overrides) : new Map();
    this.desired = desired ? { revision: desired.revision, model_id: desired.model_id, reasoning_effort: desired.reasoning_effort, ...providerField(desired) } : null;
    this.overrides = overrides;
    this.connectorId = view.connector_id;
    this.synced = true;
  }

  /**
   * The route's effective target (receiver-route-model-settings RO-1): its own override, else the
   * friend-level desired selection, else the native default. Without route overrides every route
   * inherits, exactly as before.
   */
  selectionFor(identity) {
    const override = this.routeOverrides ? this.overrides.get(routeKeyOf(identity, this.branchOverrides)) : null;
    const routeRevision = override?.revision ?? 0;
    if (override?.model_id) return { source: 'override', route_revision: routeRevision, connector_revision: null,
      revision: this.desired?.revision ?? 0, model_id: override.model_id, reasoning_effort: override.reasoning_effort,
      ...providerField(override), ...tierField(override) };
    if (this.desired) return { source: 'connector', route_revision: routeRevision, connector_revision: this.desired.revision,
      revision: this.desired.revision, model_id: this.desired.model_id, reasoning_effort: this.desired.reasoning_effort, ...providerField(this.desired) };
    return { source: 'native_default', route_revision: routeRevision, connector_revision: null, revision: 0,
      model_id: null, reasoning_effort: null };
  }

  /** Friend-level desired (old callers), or with an identity the route's effective target (null = native default). */
  selection(identity) {
    if (!this.enabled) return null;
    if (identity === undefined) {
      if (!this.synced || !this.available()) throw fault();
      return this.desired ? { ...this.desired } : null;
    }
    if (!this.synced) throw fault();
    const target = this.selectionFor(identity);
    if (!this.available(target)) throw fault();
    return target.source === 'native_default' ? null : target;
  }

  /** True while new sessions of this route must not take local defaults: the control applies the Hub's target first. */
  managed(identity) {
    if (!this.enabled) return false;
    if (identity === undefined) return Boolean(this.desired);
    return this.selectionFor(identity).source !== 'native_default';
  }

  /** Signature of the route's current target, to detect a change between the check and the prompt. */
  signature(identity) {
    if (!this.enabled) return null;
    return targetSignature(this.selectionFor(identity ?? null));
  }

  /** An accepted intent is not an applied setting. Fence existing input by actual native state. */
  runningSignature(key, sessionId) {
    if (!this.enabled) return null;
    const state = this.states.get(key);
    const running = state?.state === 'applied' && state.sessionId === sessionId ? state.target : null;
    if (this.intentRead && !this.available(running)) return null;
    // A per-turn override must not invalidate the active turn's continuation or recovery.
    const session = running && (state.sessionTarget ?? running);
    return JSON.stringify([this.epoch, session?.model_id ?? null, session?.reasoning_effort ?? null,
      session?.provider ?? null, session?.service_tier ?? null]);
  }

  /** The route's current session runs its current target (or needs nothing). */
  confirmed(key, sessionId, identity = this.identities.get(key)) {
    if (!this.enabled) return true;
    if (!this.synced) return false;
    const target = this.selectionFor(identity);
    const state = this.states.get(key);
    if (target.source === 'native_default') return !this.#needsRevert(state, sessionId);
    return state?.sessionId === sessionId && state.sig === targetSignature(target) && state.state === 'applied'
      && (!this.intentRead || this.available(target));
  }

  /** True when this route's current target revision has terminally failed and cannot drain queued work. */
  failed(key, identity = this.identities.get(key)) {
    if (!this.enabled || !this.synced) return false;
    const target = this.selectionFor(identity);
    if (!this.available(target)) return true;
    const state = this.states.get(key);
    return state?.state === 'failed' && state.sig === targetSignature(target);
  }

  mark(key, sessionId, selection) {
    if (selection) this.states.set(key, { sessionId, revision: selection.revision, sig: targetSignature(selection.source
      ? selection : { source: 'connector', route_revision: 0, connector_revision: selection.revision, ...selection }),
    target: selection, state: 'applied' });
  }

  forget(key) { this.states.delete(key); }

  /** A session that this control moved off the native default needs the default re-applied. */
  #needsRevert(state, sessionId) {
    return this.routeOverrides && Boolean(sessionId) && state?.sessionId === sessionId && state.target
      && state.target.source !== 'native_default' && state.state !== 'pending';
  }

  async ensure(key, sessionId, busy, apply, identity) {
    if (!this.enabled) return true;
    if (!this.synced || this.awaitingLatestIntent) return false;
    if (identity) this.identities.set(key, identity);
    else identity = this.identities.get(key);
    const target = this.selectionFor(identity);
    const sig = targetSignature(target);
    const previous = this.states.get(key);
    if (target.source === 'native_default') {
      if (!this.routeOverrides) return true;
      if (!this.#needsRevert(previous, sessionId)) {
        if (sessionId && !this.applying.has(key)
          && !(previous?.sessionId === sessionId && previous.state === 'applied' && previous.revision === 0 && previous.sig === sig)) {
          this.states.set(key, { sessionId, revision: 0, sig, target, state: 'applied' });
        }
        return !this.applying.has(key);
      }
    }
    if (sessionId && !this.applying.has(key) && this.available(target)
      && previous?.sessionId === sessionId && previous.state === 'applied' && sameNativeSettings(previous.target, target)) {
      // Preserve object identity when nothing changed so Connector doesn't treat the readback as a state transition.
      if (previous.revision === target.revision && previous.sig === sig && same(previous.target, target)) return true;
      this.states.set(key, { ...previous, revision: target.revision, sig, target });
      return true;
    }
    // The adapter checks the actual loaded model, including an inherited native default.
    // Commit synchronously so that a racing intent cannot publish an obsolete selection.
    if (this.serviceTiers && sessionId && !this.applying.has(key) && this.available(target)
      && (target.service_tier != null || previous?.target?.service_tier != null)
      && this.trySetTurnSpeed?.(key, sessionId, target)) {
      const sessionTarget = previous?.sessionId === sessionId && previous.state === 'applied'
        ? previous.sessionTarget ?? previous.target : target;
      this.states.set(key, { sessionId, revision: target.revision, sig, target, sessionTarget, state: 'applied' });
      return true;
    }
    if (busy) return previous?.state === 'applied' && previous.sessionId === sessionId && previous.sig === sig;
    if (!this.available(target)) {
      this.states.set(key, { sessionId, revision: target.revision, sig, target, state: 'failed', error: 'catalog_changed' });
      return false;
    }
    if (previous?.sig === sig && previous.state === 'failed') return false;
    if (previous?.sessionId === sessionId && previous.sig === sig) return previous.state === 'applied';
    if (this.applying.has(key)) return false;
    const epoch = this.epoch;
    const current = () => this.enabled && epoch === this.epoch && targetSignature(this.selectionFor(identity)) === sig;
    const operation = (async () => {
      this.states.set(key, { sessionId, revision: target.revision, sig, target, state: 'applying' });
      try {
        const confirmedId = await apply(target.source === 'connector' && !this.routeOverrides ? { ...this.desired } : { ...target });
        if (this.enabled && epoch === this.epoch)
          this.states.set(key, { sessionId: confirmedId ?? sessionId, revision: target.revision, sig, target, state: 'applied' });
      } catch (error) {
        const code = error?.code;
        if (code === 'MODEL_SETTINGS_DEFERRED') {
          if (this.enabled && epoch === this.epoch) {
            if (previous) this.states.set(key, previous);
            else this.states.delete(key);
          }
          return;
        }
        // Contract reasons only; local causes must not masquerade as a native refusal.
        // MODEL_SETTINGS_UNAVAILABLE (route changed/busy), workspace state changes and timeouts
        // are "unavailable"; a native RPC rejection (CODEX_REQUEST_FAILED and friends) is the
        // only native_rejected. The connector logs stage/method/nativeCode for diagnosis.
        const reason = ['RUNTIME_SETTINGS_INVALID', 'RUNTIME_SETTINGS_UNSUPPORTED', 'CODEX_UNSUPPORTED',
          'CLAUDE_UNSUPPORTED', 'ANTIGRAVITY_UNSUPPORTED', 'ACP_UNSUPPORTED'].includes(code) ? 'unsupported'
          : ['RUNTIME_SETTINGS_UNCONFIRMED', 'PROTOCOL_MISMATCH'].includes(code) ? 'unconfirmed'
          : ['MODEL_SETTINGS_UNAVAILABLE', 'WORKSPACE_UNAVAILABLE', 'WORKSPACE_STATE_CONFLICT', 'WORKSPACE_BUSY', 'TIMEOUT',
            'PEER_CLOSED', 'PROCESS_EXIT', 'CODEX_AUTH_REQUIRED', 'AUTH_REQUIRED', 'CLEANUP_FAILED'].includes(code) ? 'unavailable'
          : 'native_rejected';
        if (current()) this.states.set(key, { sessionId, revision: target.revision, sig, target, state: 'failed', error: reason });
      }
    })();
    this.applying.set(key, operation);
    try { await operation; }
    finally { if (this.applying.get(key) === operation) this.applying.delete(key); }
    const confirmed = this.states.get(key);
    return current() && confirmed?.sig === sig && confirmed.state === 'applied';
  }

  #identity(route) {
    if (route.projectId && route.membershipId) return { projectId: route.projectId, membershipId: route.membershipId, branchId: route.branchId };
    return this.identities.get(route.key);
  }

  /** Friend-level receipt: with route overrides only routes that inherit count (§3.2). */
  receipt(routes) {
    if (!this.synced || !this.desired) return null;
    let applied = 0, pending = 0, applying = false, deferred = false, error = this.available() ? null : 'catalog_changed';
    for (const route of routes) {
      const identity = this.#identity(route);
      const target = this.selectionFor(identity);
      if (target.source !== 'connector') continue;
      const sig = targetSignature(target);
      const state = this.states.get(route.key);
      const matches = (state?.sig === sig || !this.routeOverrides && state?.revision === this.desired.revision)
        && (state.state === 'failed' || state.sessionId === route.sessionId);
      if (matches && state.state === 'applied') applied++;
      else {
        pending++;
        if (matches && state.state === 'failed') error ??= state.error;
        if (matches && state.state === 'applying') applying = true;
        if (route.busy) deferred = true;
      }
    }
    return { ...this.desired, state: error ? 'failed' : applying ? 'applying' : deferred ? 'deferred'
      : applied > 0 && pending === 0 ? 'applied' : 'pending', applied_routes: applied, pending_routes: pending,
    ...(error ? { error_code: error } : {}) };
  }

  /** Per-route receipt (§3.1): what the route's current session runs against its current target. */
  routeReceipt(route) {
    const identity = this.#identity(route);
    if (!routeKeyOf(identity, this.branchOverrides)) return null;
    const target = this.selectionFor(identity);
    // Startup observations can run before the on-demand speed probe finishes.
    if (this.intentRead && target.service_tier != null && this.nativeSpeeds === undefined) return null;
    const sig = targetSignature(target);
    const state = this.states.get(route.key);
    let value = 'pending', error = null;
    if (!this.available(target)) { value = 'failed'; error = 'catalog_changed'; }
    else if (state?.sig === sig && state.state === 'failed') { value = 'failed'; error = state.error; }
    else if (state?.sig === sig && state.state === 'applying') value = 'applying';
    else if (route.sessionId && state?.sig === sig && state.sessionId === route.sessionId && state.state === 'applied') value = 'applied';
    else if (route.sessionId && route.busy) value = 'deferred';
    return { project_id: identity.projectId, membership_id: identity.membershipId,
      ...(this.branchOverrides ? { branch_id: identity.branchId, session_generation: route.generation ?? 0 } : {}),
      route_revision: target.route_revision,
      connector_revision: target.source === 'connector' ? target.connector_revision : null, state: value,
      model_id: target.model_id, reasoning_effort: target.reasoning_effort, ...providerField(target), ...tierField(target),
      ...(error ? { error_code: error } : {}) };
  }

  /** Route receipts that changed since the last successful sync, at most ROUTE_RECEIPT_LIMIT. */
  changedRouteReceipts(routes) {
    if (!this.routeOverrides || !this.synced) return [];
    const changed = [];
    const seen = new Set();
    const add = (route, onlyFailed) => {
      const receipt = this.routeReceipt(route);
      if (!receipt || (onlyFailed && receipt.state !== 'failed')) return;
      if (this.intentRead && receipt.route_revision === 0 && receipt.connector_revision === null) return;
      const key = routeKeyOf({ projectId: receipt.project_id, membershipId: receipt.membership_id, branchId: receipt.branch_id }, this.branchOverrides);
      if (seen.has(key)) return;
      seen.add(key);
      const text = JSON.stringify(receipt);
      if (this.sentRoutes.get(key) !== text) changed.push({ key, text, receipt });
    };
    if (this.branchOverrides) for (const route of routes) add(route, false);
    else {
      for (const route of routes) if (!route.extraBranch) add(route, false);
      for (const route of routes) if (route.extraBranch) add(route, true);
    }
    for (const key of [...this.sentRoutes.keys()]) if (!seen.has(key)) this.sentRoutes.delete(key);
    return changed.slice(0, ROUTE_RECEIPT_LIMIT);
  }

  /** Check the revision just before applying native settings. */
  async refreshSelection(hub, instanceId, routes) {
    if (this.intentRead) return this.readIntent(hub, instanceId);
    await this.#exchange(hub, instanceId, routes, this.epoch);
  }

  readIntent(hub, instanceId) {
    const epoch = this.epoch;
    const operation = this.intentChain.then(async () => {
      if (epoch !== this.epoch || !this.intentRead) throw fault();
      const notice = this.intentNotice;
      const view = await hub.get('/api/v1/receiver-model-settings/intent', {
        receiver_instance_id: instanceId,
        ...(this.branchOverrides ? { supports_branch_overrides: 'true' } : {}),
        ...(this.serviceTiers ? { supports_service_tiers: 'true' } : {}),
      });
      if (epoch !== this.epoch || !this.intentRead) throw fault();
      this.#acceptIntent(view, instanceId);
      this.readIntentNotice = notice;
    });
    this.intentChain = operation.catch(() => {});
    return operation;
  }

  publishObservations(hub, instanceId, routes) {
    const epoch = this.epoch;
    return this.#queueExchange(async () => {
      if (epoch !== this.epoch || !this.intentRead || !this.synced) return;
      await this.#exchangeNow(hub, instanceId, routes(), epoch, null, true);
    });
  }

  #queueExchange(exchange) {
    const operation = this.exchangeChain.then(exchange);
    this.exchangeChain = operation.catch(() => {});
    return operation;
  }

  #exchange(hub, instanceId, routes, epoch) {
    return this.#queueExchange(() => this.#exchangeNow(hub, instanceId, routes, epoch));
  }

  async syncCatalog({ hub, instanceId, renew, reloadCatalog, refreshId }) {
    if (!this.enabled) return;
    const scope = this.scope;
    if (!await renew()) throw fault();
    // Serialize file reads and publications with regular exchanges. Native
    // session work can still be running while the saved catalog is acknowledged.
    await this.#queueExchange(async () => {
      const read = await reloadCatalog();
      if (!this.enabled || scope !== this.scope || (!refreshId && this.synced)) return;
      await this.#exchangeNow(hub, instanceId, null, this.epoch,
        refreshId ? { request_id: refreshId, success: read } : null, this.intentRead && !read);
    });
  }

  async #exchangeNow(hub, instanceId, routes, epoch, catalogRefresh, preserveCatalog = false) {
    if (epoch !== this.epoch || !this.enabled) throw fault();
    const notice = this.intentNotice;
    const receipt = routes ? this.receipt(routes) : null;
    const changed = routes ? this.changedRouteReceipts(routes) : [];
    const nativeDefault = this.nativeDefaultsSupported ? this.nativeDefault : null;
    const catalog = nativeDefault ? { ...this.catalog, native_default: nativeDefault } : this.catalog;
    const observation = receipt || nativeDefault ? JSON.stringify([receipt, nativeDefault]) : null;
    if (preserveCatalog && !catalogRefresh && !changed.length && observation === this.sentObservation) return receipt;
    // A new connector (including a clone) may have no published catalog yet.
    // Hub validates an applied tier against the catalog in this same exchange.
    const confirmsTier = changed.some(({ receipt }) => receipt.state === 'applied' && receipt.service_tier != null);
    const catalogFields = preserveCatalog && !confirmsTier ? { native_default: nativeDefault ?? undefined } : { catalog };
    const body = { receiver_instance_id: instanceId, ...catalogFields, ...(receipt ? { receipt } : {}),
      ...(catalogRefresh ? { catalog_refresh: catalogRefresh } : {}),
      ...(this.routeOverrides ? { supports_route_overrides: true } : {}),
      ...(this.branchOverrides ? { supports_branch_overrides: true } : {}),
      ...(this.serviceTiers ? { supports_service_tiers: true } : {}),
      ...(changed.length ? { route_receipts: changed.map(item => item.receipt) } : {}) };
    let view;
    try { view = await hub.post('/api/v1/receiver-model-settings/sync', body); }
    catch (error) {
      // A route receipt rejected by the Hub cannot block reading the latest target.
      if (error?.status !== 422 || !changed.length) throw error;
      delete body.route_receipts;
      view = await hub.post('/api/v1/receiver-model-settings/sync', body);
    }
    if (epoch !== this.epoch || !this.enabled) throw fault();
    if (this.intentRead) {
      // A publication can finish after a newer intent read. Its response must not
      // replace the selection or acknowledge a notification handled by that read.
      this.#checkInstance(view, instanceId);
      if (preserveCatalog) this.sentObservation = observation;
    } else {
      this.accept(view, instanceId);
      this.readIntentNotice = notice;
    }
    // The fallback request did not deliver any route receipts.
    if (body.route_receipts) {
      for (const item of changed) this.sentRoutes.set(item.key, item.text);
    }
    return receipt;
  }

  async sync({ hub, instanceId, renew, routes, apply, prepare }) {
    if (!this.enabled) return;
    // A caller at an input boundary can arrive while a periodic exchange is in flight. That
    // exchange may predate the saved intent, so wait for it and read again instead of
    // returning its stale view (one merged follow-up batch, not an unbounded queue).
    if (this.syncing) await this.syncing.catch(() => {});
    if (!this.enabled) return;
    if (this.syncing) return this.syncing;
    const operation = (async () => {
      const epoch = this.epoch;
      if (!await renew()) throw fault();
      if (epoch !== this.epoch) throw fault();
      const post = () => this.#exchange(hub, instanceId, routes(), epoch);
      let sentReceipt;
      if (this.intentRead) {
        await this.readIntent(hub, instanceId);
        await prepare?.(routes().map(route => this.selectionFor(this.#identity(route))));
      } else sentReceipt = await post();
      for (const route of routes()) {
        if (epoch !== this.epoch) return;
        await this.ensure(route.key, route.sessionId, route.busy, selected => apply(route, selected), this.#identity(route));
      }
      if (epoch !== this.epoch || this.intentRead) return;
      // Publish only native-confirmed route counts. A newer intent returned here is
      // left pending, and every prompt rechecks it before delivery.
      const currentRoutes = routes();
      if (this.awaitingLatestIntent || JSON.stringify(this.receipt(currentRoutes)) !== JSON.stringify(sentReceipt) ||
        this.changedRouteReceipts(currentRoutes).length) await post();
    })();
    this.syncing = operation;
    try { await operation; }
    finally { if (this.syncing === operation) this.syncing = null; }
  }
}
