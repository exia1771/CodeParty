// Configured-price estimates only. No prompts, native frames, or billing credentials.
import { createHash, randomUUID } from 'node:crypto';
import { msg } from './locale.mjs';

const SOURCE = 'receiver.configured_prices';
const PRICE_FIELDS = ['input_per_million', 'output_per_million', 'cache_read_per_million', 'cache_write_per_million'];
const SCALE = 1000000000000n;
const LIMIT = 1000000000000000000n * SCALE;
const unknown = () => ({ amounts: [], quality: 'unknown', completeness: 'unknown', source: SOURCE });
const count = value => Number.isSafeInteger(value) && value >= 0 ? value : null;
function invalid() { throw Object.assign(new Error(msg('费用单价设置无效。', 'Invalid pricing configuration.')), { status: 400 }); }

export function normalizePrices(prices = []) {
  if (!Array.isArray(prices) || prices.length > 32) invalid();
  const seen = new Set();
  return prices.map(price => {
    if (!price || typeof price !== 'object' || Array.isArray(price)
      || Object.keys(price).some(key => !['model_id', 'currency', ...PRICE_FIELDS].includes(key))
      || typeof price.model_id !== 'string' || !price.model_id.trim() || price.model_id !== price.model_id.trim()
      || price.model_id.length > 512 || !price.model_id.isWellFormed() || /[\u0000-\u001f\u007f-\u009f]/.test(price.model_id)
      || seen.has(price.model_id) || typeof price.currency !== 'string' || price.currency.length !== 3 || !/^[A-Z]{3}$/.test(price.currency)) invalid();
    seen.add(price.model_id);
    const result = { model_id: price.model_id, currency: price.currency };
    for (const field of PRICE_FIELDS) {
      const value = price[field];
      if (value == null) { result[field] = null; continue; }
      if (typeof value !== 'string' || value !== value.trim() || !/^\d{1,18}(?:\.\d{1,6})?$/.test(value)) invalid();
      const [whole, fraction = ''] = value.split('.');
      const suffix = fraction.replace(/0+$/, '');
      result[field] = BigInt(whole).toString() + (suffix ? `.${suffix}` : '');
    }
    return result;
  }).sort((a, b) => a.model_id < b.model_id ? -1 : a.model_id > b.model_id ? 1 : 0);
}

export const priceVersion = price => createHash('sha256').update(JSON.stringify(normalizePrices([price])[0])).digest('hex');
const units = value => {
  const [whole, fraction = ''] = value.split('.');
  return BigInt(whole) * 1000000n + BigInt(fraction.padEnd(6, '0'));
};
const amountUnits = value => {
  const [whole, fraction = ''] = value.split('.');
  return BigInt(whole) * SCALE + BigInt(fraction.padEnd(12, '0'));
};
const amountText = value => `${value / SCALE}.${(value % SCALE).toString().padStart(12, '0')}`.replace(/\.?0+$/, '');

/** All input buckets are disjoint. Missing cache counts never mean a zero cache. */
export function estimateCost(price, counters) {
  if (!price) return unknown();
  const normalized = normalizePrices([price])[0];
  const input = count(counters?.input), read = count(counters?.cached), write = count(counters?.written), output = count(counters?.output);
  const validInput = input !== null && read !== null && write !== null && read <= input && write <= input - read;
  const buckets = [validInput ? input - read - write : null, output,
    read !== null && (input === null || read <= input) && !(input !== null && write !== null && write > input - read) ? read : null,
    write !== null && (input === null || write <= input) && !(input !== null && read !== null && read > input - write) ? write : null];
  let total = 0n, known = false, complete = true;
  for (let index = 0; index < PRICE_FIELDS.length; index++) {
    const tokens = buckets[index], rate = normalized[PRICE_FIELDS[index]];
    if (tokens === null || rate === null) { complete = false; continue; }
    known = true;
    total += BigInt(tokens) * units(rate);
  }
  if (!known || total >= LIMIT) return unknown();
  return { amounts: [{ currency: normalized.currency, amount: amountText(total) }], quality: 'estimated',
    completeness: complete ? 'complete' : 'partial', source: SOURCE,
    model_id: normalized.model_id, pricing_version: priceVersion(normalized) };
}

const aggregate = (current, contribution, gap) => {
  const amounts = new Map(current.amounts.map(item => [item.currency, amountUnits(item.amount)]));
  for (const item of contribution.amounts) {
    const next = (amounts.get(item.currency) ?? 0n) + amountUnits(item.amount);
    // Overflow is an uncounted contribution, never permission to erase a known subtotal.
    if (next >= LIMIT || !amounts.has(item.currency) && amounts.size >= 32) { gap = true; continue; }
    amounts.set(item.currency, next);
  }
  if (!amounts.size) return unknown();
  return { amounts: [...amounts].sort(([a], [b]) => a.localeCompare(b)).map(([currency, amount]) => ({ currency, amount: amountText(amount) })),
    quality: 'estimated', completeness: gap || contribution.completeness !== 'complete' ? 'partial' : 'complete', source: SOURCE };
};

export function costSessionKey({ hubInstanceId, installationId, projectId, membershipId, connectorId, generation = 0, sessionId }) {
  return createHash('sha256').update(JSON.stringify([hubInstanceId, installationId, projectId, membershipId, connectorId, generation, sessionId])).digest('hex');
}

const sameContext = (left, right) => Boolean(left && right && left.hubInstanceId === right.hubInstanceId && left.connectorId === right.connectorId);
const nextRevision = state => {
  const revision = (state.revision ?? 0) + 1;
  if (!Number.isSafeInteger(revision) || revision <= 0) throw new Error('COST_REVISION_EXHAUSTED');
  return revision;
};

/** Writes pending before native side effects, then publishes totals and clears pending atomically.
 * A pending turn found after a crash is a permanent coverage gap, never replayed or repriced.
 */
export class CostLedger {
  constructor(store, prices = []) { this.store = store; this.prices = normalizePrices(prices); this.ownedPending = new Set(); }
  async attach(key, { fresh = false, context } = {}) {
    let state = this.store.costState(key);
    const before = state && JSON.stringify(state);
    if (!state) state = { session: unknown(), latest: null, gap: !fresh, pending: null, completed: null,
      ...(context ? { context: { hubInstanceId: context.hubInstanceId, connectorId: context.connectorId } } : {}) };
    // Unpublished legacy state without context is never assigned to a guessed Hub/Connector.
    if (state.context && context && !sameContext(state.context, context)) throw new Error('COST_CONTEXT_CONFLICT');
    if (state.pending && !this.ownedPending.has(state.pending.id)) { state = { ...state, latest: unknown(), gap: true, pending: null }; }
    if (state.gap && state.session.amounts.length) state.session = { ...state.session, completeness: 'partial' };
    if (JSON.stringify(state) !== before) await this.store.setCostState(key, { ...state, revision: nextRevision(state) });
    return key;
  }
  scopes(context) {
    return Object.entries(this.store.costStates()).filter(([key, state]) => /^[a-f0-9]{64}$/.test(key)
      && sameContext(state.context, context) && Number.isSafeInteger(state.revision) && state.revision > 0)
      .map(([scope_id, state]) => ({ scope_id, revision: state.revision, estimate: state.session }));
  }
  async recover(context) {
    for (const [key, state] of Object.entries(this.store.costStates())) {
      if (sameContext(state.context, context) && state.pending && !this.ownedPending.has(state.pending.id)) {
        await this.attach(key, { context });
      }
    }
  }
  snapshot(key) {
    const state = key && this.store.costState(key);
    return state ? { ...(state.latest ? { latest_turn: state.latest } : {}), session: state.session } : null;
  }
  async begin(key, modelId) {
    const state = this.store.costState(key);
    if (!state) throw new Error('COST_STATE_UNAVAILABLE');
    const pending = { id: randomUUID(), price: this.prices.find(price => price.model_id === modelId) ?? null };
    const gap = state.gap || Boolean(state.pending);
    nextRevision(state); // fail before native delivery if the durable revision space is exhausted
    const session = gap && state.session.amounts.length ? { ...state.session, completeness: 'partial' } : state.session;
    this.ownedPending.add(pending.id);
    try {
      await this.store.setCostState(key, { ...state, gap, session, pending,
        ...(JSON.stringify(session) !== JSON.stringify(state.session) ? { revision: nextRevision(state) } : {}) });
    } catch (error) { this.ownedPending.delete(pending.id); throw error; }
    return pending.id;
  }
  async finish(key, id, counters, { uncertain = false, modelChanged = false } = {}) {
    const state = this.store.costState(key);
    if (!state || state.completed === id || state.pending?.id !== id) return;
    const latest = modelChanged ? unknown() : estimateCost(state.pending.price, counters);
    if (uncertain && latest.amounts.length) latest.completeness = 'partial';
    const gap = state.gap || uncertain || latest.completeness !== 'complete';
    const session = aggregate(state.session, latest, gap);
    await this.store.setCostState(key, { ...state, session, latest,
      gap: gap || session.quality === 'unknown' || session.completeness === 'partial', pending: null, completed: id, revision: nextRevision(state) });
    this.ownedPending.delete(id);
  }
}
