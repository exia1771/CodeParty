// Transient, user-initiated Memory directory access (Hub contract: receiver-memory-management.md).
//
// The Receiver owns the local roots and never accepts a path or owner from the Hub. Only a
// verified live route may answer a short-lived request; a directory answer carries metadata,
// while note bodies stay unavailable until the local user explicitly enables View.
const SCOPES = new Set(['conversation', 'friend', 'global']);
const CODE = error => {
  const code = typeof error?.code === 'string' ? error.code : '';
  if (code === 'MEMORY_CORRUPT' || code === 'MEMORY_LIMIT') return 'corrupt';
  if (code === 'MEMORY_SENSITIVE_CONTENT' || code === 'MEMORY_FORBIDDEN' || code === 'MEMORY_CONFLICT') return 'forbidden';
  if (code === 'MEMORY_NOT_FOUND') return 'not_found';
  if (code === 'MEMORY_STALE') return 'stale';
  if (code === 'MEMORY_TOO_LARGE') return 'too_large';
  if (code === 'MEMORY_BUSY') return 'busy';
  if (code === 'MEMORY_UNSUPPORTED') return 'unsupported';
  return 'unavailable';
};
const sameId = (left, right) => String(left ?? '').toLowerCase() === String(right ?? '').toLowerCase();

export class MemoryManagement {
  #storeFor;
  #now;

  constructor({ storeFor, now = () => Date.now() } = {}) {
    this.#storeFor = storeFor;
    this.#now = now;
    this.enabled = false;
    this.instanceId = null;
    this.pending = new Map();
  }

  configure(enabled, instanceId) {
    const next = enabled === true;
    if (next !== this.enabled || instanceId !== this.instanceId) this.pending.clear();
    this.enabled = next;
    this.instanceId = instanceId ?? null;
  }

  /** Sends the previous receipt (if any) and executes at most one new request per route. */
  async sync({ hub, routes = [], onError = () => {} }) {
    if (!this.enabled || !this.instanceId) return;
    // Drop expired receipts and identities that no current route owns; otherwise a
    // replaced generation would keep directory metadata in memory forever.
    const active = new Set(routes.map(route => this.#identity(route)));
    for (const [identity, pending] of this.pending) {
      if (pending.expiresAt <= this.#now() || !active.has(identity)) this.pending.delete(identity);
    }
    for (const route of routes) {
      if (this.#now() >= (route.expiresAt ?? Infinity)) continue;
      try { await this.#syncRoute(hub, route); }
      catch (error) { onError(route, error); }
    }
  }

  #identity(route) {
    return [route.projectId, route.membershipId, route.generation,
      route.workspaceRequestId ?? '', this.instanceId].join('\0');
  }

  async #syncRoute(hub, route) {
    // A receipt is bound to the exact generation/request/instance; a replaced route
    // must never deliver an old directory answer to its successor.
    const identity = this.#identity(route);
    const pending = this.pending.get(identity);
    let receipt = null;
    if (pending) {
      if (pending.expiresAt <= this.#now()) this.pending.delete(identity);
      else receipt = pending.result;
    }
    const response = await hub.post(`/api/v1/projects/${route.projectId}/receiver-memory/sync`, {
      membership_id: route.membershipId,
      receiver_instance_id: this.instanceId,
      generation: route.generation,
      workspace_request_id: route.workspaceRequestId ?? null,
      ...(receipt ? { receipt } : {}),
    });
    if (receipt) this.pending.delete(identity);
    const request = response?.request;
    if (!request || this.#now() >= Date.parse(request.expires_at ?? '')) return;
    const result = await this.#execute(route, request);
    if (result) this.pending.set(identity, { result, expiresAt: Date.parse(request.expires_at) });
  }

  async #execute(route, request) {
    const base = { request_id: request.request_id };
    const failed = code => ({ ...base, state: 'failed', error_code: code });
    if (!SCOPES.has(request?.scope)) return failed('unsupported');
    if (!sameId(request.membership_id, route.membershipId)
      || !sameId(request.receiver_instance_id, this.instanceId)
      || request.generation !== route.generation
      || (request.workspace_request_id ?? null) !== (route.workspaceRequestId ?? null)) return failed('stale');
    let store;
    try { store = await this.#storeFor(route.actual ?? route); }
    catch { return failed('unavailable'); }
    if (!store) return failed('unavailable');
    try {
      if (request.operation === 'list') {
        // A list request never carries an entry identity.
        if (request.key != null || request.expected_revision != null || request.root_id != null) return failed('forbidden');
        const value = await store.list(request.scope);
        return { ...base, state: 'ready', scope: value.scope, root_id: value.root_id,
          entries: value.entries.slice(0, 128), partial: value.partial === true };
      }
      if (request.operation === 'read') {
        const value = await store.read({ scope: request.scope, key: request.key,
          expected_revision: request.expected_revision, root_id: request.root_id });
        return { ...base, state: 'ready', scope: value.scope, root_id: value.root_id,
          key: value.key, revision: value.revision, content: value.content };
      }
      return failed('unsupported');
    } catch (error) {
      return failed(CODE(error));
    }
  }
}
