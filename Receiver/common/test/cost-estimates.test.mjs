import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { normalizePrices, priceVersion, estimateCost, CostLedger, costSessionKey } from '../cost-estimates.mjs';
import { Store } from '../../dsh-acp/src/store.mjs';

const price = { model_id: 'synthetic-model', currency: 'USD', input_per_million: '2', output_per_million: '4',
  cache_read_per_million: '0.2', cache_write_per_million: '3' };
const tokens = { input: 1000, output: 20, cached: 900, written: 5 };
const key = costSessionKey({ hubInstanceId: 'hub', projectId: 'project', membershipId: 'membership', connectorId: 'connector', sessionId: 'session' });

test('prices canonicalize decimals with a stable version and reject invalid money or identities', () => {
  const normalized = normalizePrices([{ ...price, input_per_million: '002.000000' }]);
  assert.equal(normalized[0].input_per_million, '2');
  assert.equal(priceVersion(normalized[0]), priceVersion(price));
  for (const value of ['-1', '1e3', '', '0.0000001', '1234567890123456789', '1.2\n', '1.2\r\n', 2, NaN]) {
    assert.throws(() => normalizePrices([{ ...price, input_per_million: value }]));
  }
  assert.throws(() => normalizePrices([price, price]));
  assert.throws(() => normalizePrices([{ ...price, currency: 'usd' }]));
  assert.throws(() => normalizePrices([{ ...price, currency: ['USD'] }]));
  assert.throws(() => normalizePrices([{ ...price, currency: 'USD\n' }]));
  assert.throws(() => normalizePrices([{ ...price, currency: 'USD\r\n' }]));
  assert.throws(() => normalizePrices([{ ...price, model_id: 'bad\nmodel' }]));
});

test('input is split into three disjoint buckets and reasoning is already in output', () => {
  const result = estimateCost(price, { ...tokens, reasoning: 20 });
  assert.deepEqual(result.amounts, [{ currency: 'USD', amount: '0.000465' }]);
  assert.equal(result.completeness, 'complete');
  assert.equal(result.pricing_version, priceVersion(price));
  assert.equal(estimateCost({ ...price, input_per_million: '0.000001' }, { input: 1, cached: 0, written: 0, output: 0 }).amounts[0].amount, '0.000000000001');
});

test('missing counts and prices produce unknown or partial, while explicit zero remains estimated', () => {
  const partial = estimateCost(price, { ...tokens, written: null });
  assert.equal(partial.completeness, 'partial');
  assert.equal(partial.amounts[0].amount, '0.00026');
  assert.equal(estimateCost(null, tokens).quality, 'unknown');
  assert.equal(estimateCost({ ...price, input_per_million: null, output_per_million: null, cache_read_per_million: null,
    cache_write_per_million: null }, tokens).quality, 'unknown');
  assert.equal(estimateCost({ ...price, input_per_million: null, output_per_million: null, cache_read_per_million: null,
    cache_write_per_million: null }, { input: 0, output: 0, cached: 0, written: 0 }).quality, 'unknown');
  const free = estimateCost({ ...price, input_per_million: '0', output_per_million: '0', cache_read_per_million: '0', cache_write_per_million: '0' }, tokens);
  assert.deepEqual(free.amounts, [{ currency: 'USD', amount: '0' }]);
  assert.equal(free.completeness, 'complete');
  const invalid = estimateCost(price, { input: 1000, cached: 900, written: 101, output: 20 });
  assert.equal(invalid.completeness, 'partial');
  assert.equal(invalid.amounts[0].amount, '0.00008');
});

test('maximum safe token counts use exact fixed point; amount overflow never wraps', () => {
  const result = estimateCost(price, { input: Number.MAX_SAFE_INTEGER, cached: 0, written: 0, output: 0 });
  assert.equal(result.amounts[0].amount, '18014398509.481982');
  const overflow = estimateCost({ ...price, input_per_million: '999999999999999999' }, { input: Number.MAX_SAFE_INTEGER, cached: 0, written: 0, output: 0 });
  assert.equal(overflow.quality, 'unknown');
});

async function ledgerFixture(t, prices = [price]) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'receiver-cost-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(dir);
  const ledger = new CostLedger(store, prices);
  await ledger.attach(key, { fresh: true });
  return { dir, store, ledger };
}

test('durable completion deduplicates and restart never reprices historical turns', async t => {
  const f = await ledgerFixture(t);
  const turn = await f.ledger.begin(key, price.model_id);
  await f.ledger.finish(key, turn, tokens);
  await f.ledger.finish(key, turn, tokens);
  assert.equal(f.ledger.snapshot(key).session.amounts[0].amount, '0.000465');
  const ledger = new CostLedger(await Store.open(f.dir), [{ ...price, input_per_million: '4' }]);
  await ledger.attach(key);
  assert.equal(ledger.snapshot(key).session.amounts[0].amount, '0.000465');
  await ledger.finish(key, await ledger.begin(key, price.model_id), tokens);
  assert.equal(ledger.snapshot(key).session.amounts[0].amount, '0.00112');
  assert.equal(ledger.snapshot(key).session.completeness, 'complete');
  assert.equal(ledger.snapshot(key).session.pricing_version, undefined);
});

test('a crash pending turn and unobserved restored history remain coverage gaps', async t => {
  const f = await ledgerFixture(t);
  await f.ledger.finish(key, await f.ledger.begin(key, price.model_id), tokens);
  await f.ledger.begin(key, price.model_id); // written before the process disappears
  const ledger = new CostLedger(await Store.open(f.dir), [price]);
  await ledger.attach(key);
  assert.equal(ledger.snapshot(key).latest_turn.quality, 'unknown');
  assert.equal(ledger.snapshot(key).session.completeness, 'partial');
  await ledger.finish(key, await ledger.begin(key, price.model_id), tokens);
  assert.equal(ledger.snapshot(key).session.amounts[0].amount, '0.00093');
  assert.equal(ledger.snapshot(key).session.completeness, 'partial');
  await ledger.attach('unknown-history');
  await ledger.finish('unknown-history', await ledger.begin('unknown-history', price.model_id), tokens);
  assert.equal(ledger.snapshot('unknown-history').session.completeness, 'partial');
});

test('models, currencies and native generations remain separate; uncertain reroutes do not misprice', async t => {
  const other = { ...price, model_id: 'other-model', currency: 'CNY' };
  const f = await ledgerFixture(t, [price, other]);
  await f.ledger.finish(key, await f.ledger.begin(key, price.model_id), tokens);
  await f.ledger.finish(key, await f.ledger.begin(key, other.model_id), tokens);
  assert.deepEqual(f.ledger.snapshot(key).session.amounts, [{ currency: 'CNY', amount: '0.000465' }, { currency: 'USD', amount: '0.000465' }]);
  await f.ledger.finish(key, await f.ledger.begin(key, price.model_id), tokens, { modelChanged: true });
  assert.equal(f.ledger.snapshot(key).latest_turn.quality, 'unknown');
  assert.equal(f.ledger.snapshot(key).session.completeness, 'partial');
  const replacement = costSessionKey({ hubInstanceId: 'hub', projectId: 'project', membershipId: 'membership', connectorId: 'connector', generation: 1, sessionId: 'session' });
  assert.notEqual(replacement, key);
  await f.ledger.attach(replacement, { fresh: true });
  assert.equal(f.ledger.snapshot(replacement).session.quality, 'unknown');
});

test('lifetime scopes keep verified ownership, monotonic revisions and independent installation identities', async t => {
  const f = await ledgerFixture(t);
  const context = { hubInstanceId: 'hub', connectorId: 'connector' };
  const scope = costSessionKey({ ...context, installationId: 'installation-a', projectId: 'project', membershipId: 'member', sessionId: 'native' });
  assert.notEqual(scope, costSessionKey({ ...context, installationId: 'installation-b', projectId: 'project', membershipId: 'member', sessionId: 'native' }));
  await f.ledger.attach(scope, { fresh: true, context });
  assert.equal(f.ledger.scopes(context)[0].revision, 1);
  await f.ledger.attach(scope, { fresh: true, context });
  assert.equal(f.ledger.scopes(context)[0].revision, 1, 'unchanged attachment does not invent a new snapshot');
  await f.ledger.finish(scope, await f.ledger.begin(scope, price.model_id), tokens);
  assert.equal(f.ledger.scopes(context)[0].revision, 2);
  assert.equal(f.ledger.scopes(context)[0].estimate.amounts[0].amount, '0.000465');
  assert.equal(f.ledger.scopes({ ...context, connectorId: 'another' }).length, 0);
  assert.equal(f.ledger.scopes(context).some(item => item.scope_id === key), false, 'legacy context-free scopes are never attributed by guess');
  await f.ledger.finish(scope, await f.ledger.begin(scope, 'unpriced-model'), tokens);
  assert.equal(f.ledger.scopes(context)[0].estimate.amounts[0].amount, '0.000465');
  assert.equal(f.ledger.scopes(context)[0].estimate.completeness, 'partial');
});

test('lifetime export recovers crash pending even without a live route, but never interrupts this process pending', async t => {
  const f = await ledgerFixture(t), context = { hubInstanceId: 'hub', connectorId: 'connector' };
  const scope = costSessionKey({ ...context, installationId: 'installation', projectId: 'project', sessionId: 'native' });
  await f.ledger.attach(scope, { fresh: true, context });
  await f.ledger.finish(scope, await f.ledger.begin(scope, price.model_id), tokens);
  const active = await f.ledger.begin(scope, price.model_id);
  await f.ledger.recover(context);
  assert.equal(f.store.costState(scope).pending.id, active);
  const recovered = new CostLedger(await Store.open(f.dir), [price]);
  await recovered.recover(context);
  const snapshot = recovered.scopes(context)[0];
  assert.equal(snapshot.revision, 3);
  assert.equal(snapshot.estimate.completeness, 'partial');
  assert.equal(snapshot.estimate.amounts[0].amount, '0.000465');
  assert.equal(recovered.snapshot(scope).latest_turn.quality, 'unknown');
});

test('aggregate overflow preserves the already known subtotal and permanently marks it partial', async t => {
  const f = await ledgerFixture(t);
  const state = f.store.costState(key);
  const prior = '999999999999999999.999999999999';
  await f.store.setCostState(key, { ...state, session: { amounts: [{ currency: 'USD', amount: prior }],
    quality: 'estimated', completeness: 'complete', source: 'receiver.configured_prices' } });
  await f.ledger.finish(key, await f.ledger.begin(key, price.model_id), tokens);
  assert.equal(f.ledger.snapshot(key).session.amounts[0].amount, prior);
  assert.equal(f.ledger.snapshot(key).session.completeness, 'partial');
  await f.ledger.finish(key, await f.ledger.begin(key, price.model_id), { input: 0, cached: 0, written: 0, output: 0 });
  assert.equal(f.ledger.snapshot(key).session.completeness, 'partial');
});
