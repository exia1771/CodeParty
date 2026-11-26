import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { Store } from '../../dsh-acp/src/store.mjs';
import { CostLedger, costSessionKey } from '../cost-estimates.mjs';
import { CostSync } from '../cost-sync.mjs';

const connector = '00000000-0000-4000-8000-000000000001';
const other = '00000000-0000-4000-8000-000000000002';
const instance = '00000000-0000-4000-8000-000000000003';
const context = { hubInstanceId: 'hub-a', connectorId: connector };
const price = { model_id: 'synthetic', currency: 'USD', input_per_million: '1', output_per_million: '1', cache_read_per_million: '1', cache_write_per_million: '1' };
const tokens = { input: 1000, cached: 0, written: 0, output: 0 };
const deferred = () => { let resolve; const promise = new Promise(done => { resolve = done; }); return { promise, resolve }; };

async function setup(t, count = 1) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'receiver-cost-sync-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(dir), ledger = new CostLedger(store, [price]);
  const keys = [];
  for (let index = 0; index < count; index++) {
    const key = costSessionKey({ ...context, installationId: 'installation', projectId: `project-${index}`, sessionId: 'session' });
    keys.push(key);
    await ledger.attach(key, { context, fresh: true });
    await ledger.finish(key, await ledger.begin(key, price.model_id), tokens);
  }
  const sync = new CostSync(ledger);
  sync.configure(true, context.hubInstanceId, instance);
  const posts = [], hub = { post: async (url, body) => {
    assert.equal(url, '/api/v1/receiver-costs/sync'); posts.push(structuredClone(body));
    return { connector_id: connector, accepted: body.scopes.map(item => ({ scope_id: item.scope_id, revision: item.revision })) };
  } };
  const renew = async () => true;
  return { store, ledger, keys, sync, posts, hub, renew };
}

test('lifetime sync probes its authenticated connector, batches all historical scopes and only resends changes', async t => {
  const f = await setup(t, 65);
  await f.sync.sync(f);
  assert.deepEqual(f.posts.map(post => post.scopes.length), [0, 64, 1]);
  await f.sync.sync(f);
  assert.equal(f.posts.length, 3);
  await f.ledger.finish(f.keys[0], await f.ledger.begin(f.keys[0], price.model_id), tokens);
  await f.sync.sync(f);
  assert.equal(f.posts[3].scopes.length, 1);
  assert.equal(f.posts[3].scopes[0].estimate.amounts[0].amount, '0.002');
  const restarted = new CostSync(f.ledger);
  restarted.configure(true, context.hubInstanceId, '00000000-0000-4000-8000-000000000004');
  await restarted.sync(f);
  assert.deepEqual(f.posts.slice(-3).map(post => post.scopes.length), [0, 64, 1]);
});

test('a failed batch is retained, and ACK of an in-flight older snapshot cannot acknowledge a newer revision', async t => {
  const f = await setup(t), post = f.hub.post;
  let fail = true;
  f.hub.post = async (url, body) => {
    if (body.scopes.length && fail) { fail = false; throw new Error('synthetic failure'); }
    return post(url, body);
  };
  await assert.rejects(f.sync.sync(f));
  assert.equal(f.sync.accepted.size, 0);
  const entered = deferred(), response = deferred();
  f.hub.post = async (url, body) => { const result = await post(url, body); entered.resolve(); await response.promise; return result; };
  const pending = f.sync.sync(f);
  await entered.promise;
  await f.ledger.finish(f.keys[0], await f.ledger.begin(f.keys[0], price.model_id), tokens);
  response.resolve();
  await pending;
  assert.equal(f.sync.accepted.get(f.keys[0]), 2);
  f.hub.post = post;
  await f.sync.sync(f);
  assert.equal(f.posts.at(-1).scopes[0].revision, 3);
});

test('Hub or instance changes fence stale asynchronous replies and do not mix connector ownership', async t => {
  const f = await setup(t), entered = deferred(), response = deferred(), post = f.hub.post;
  f.hub.post = async (url, body) => { const result = await post(url, body); entered.resolve(); await response.promise; return result; };
  const old = f.sync.sync(f);
  await entered.promise;
  f.sync.configure(true, 'hub-b', instance);
  response.resolve();
  await assert.rejects(old);
  assert.equal(f.sync.accepted.size, 0);
  f.hub.post = async (url, body) => ({ connector_id: other, accepted: body.scopes.map(scope => ({ scope_id: scope.scope_id, revision: scope.revision })) });
  await f.sync.sync(f);
  assert.equal(f.sync.connectorId, other);
  assert.equal(f.sync.accepted.size, 0);
  assert.equal(f.ledger.scopes(context).length, 1);
});

test('wrong connector ACK and duplicate acceptance never discard pending scopes; disabled gate makes no requests', async t => {
  const f = await setup(t), post = f.hub.post;
  f.hub.post = async (url, body) => { const result = await post(url, body); if (body.scopes.length) result.connector_id = other; return result; };
  await assert.rejects(f.sync.sync(f));
  assert.equal(f.sync.accepted.size, 0);
  f.hub.post = post;
  await f.sync.sync(f);
  assert.equal(f.sync.accepted.size, 1);
  f.sync.configure(false, context.hubInstanceId, instance);
  const count = f.posts.length;
  await f.sync.sync({ ...f, renew: async () => { throw new Error('must not renew'); } });
  assert.equal(f.posts.length, count);
});
