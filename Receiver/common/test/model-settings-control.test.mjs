import { test } from 'node:test';
import assert from 'node:assert/strict';
import { ModelSettingsControl } from '../model-settings-control.mjs';

const models = [{ model_id: 'fixed-model', reasoning_efforts: ['medium', 'high'] }, { model_id: 'fixed-no-effort', reasoning_efforts: [] }];
const instance = '00000000-0000-4000-8000-000000000001';
const connector = '00000000-0000-4000-8000-000000000002';

test('provider identities survive native application and both receipt scopes; gates hide incompatible entries', async () => {
  const entries = [{ provider: 'alpha', model_id: 'same', reasoning_efforts: ['high'] },
    { provider: 'beta', model_id: 'same', reasoning_efforts: ['high'] }, { model_id: 'same', reasoning_efforts: [] }];
  const control = new ModelSettingsControl(entries);
  control.configure(true, 'hub', true);
  assert.deepEqual(control.catalog.models, [{ model_id: 'same', reasoning_efforts: [] }]);
  control.configure(true, 'hub', true, true);
  const desired = { revision: 1, provider: 'alpha', model_id: 'same', reasoning_effort: 'high' };
  const override = { project_id: P1, membership_id: M1, revision: 1, provider: 'beta', model_id: 'same', reasoning_effort: 'high' };
  const view = { connector_id: connector, receiver_instance_id: instance, catalog: control.catalog, revision: 1,
    desired, route_overrides: [override] };
  control.accept(view, instance);
  assert.equal(control.selection(r1).provider, 'beta');
  assert.equal(control.selection(r2).provider, 'alpha');
  assert.equal(control.available({ model_id: 'same', reasoning_effort: 'high' }), false);
  assert.equal(control.available({ provider: 'missing', model_id: 'same', reasoning_effort: 'high' }), false);
  const applied = [];
  const routes = [{ ...r1, sessionId: 's1' }, { ...r2, sessionId: 's2' }];
  for (const route of routes) assert.equal(await control.ensure(route.key, route.sessionId, false,
    async selected => { applied.push(selected.provider); return route.sessionId; }, route), true);
  assert.deepEqual(applied, ['beta', 'alpha']);
  assert.equal(control.receipt(routes).provider, 'alpha');
  assert.equal(control.routeReceipt(routes[0]).provider, 'beta');
  assert.equal(control.routeReceipt(routes[1]).provider, 'alpha');
  assert.throws(() => control.accept({ ...view, desired: { ...desired, provider: 'beta' } }, instance));
  assert.throws(() => control.accept({ ...view, route_overrides: [{ ...override, provider: 'alpha' }] }, instance));
  assert.throws(() => control.accept({ ...view, route_overrides: [{ ...override, revision: 2, model_id: null }] }, instance));
  const signature = control.signature(r1);
  control.accept({ ...view, route_overrides: [{ ...override, revision: 2, provider: 'alpha' }] }, instance);
  assert.notEqual(control.signature(r1), signature);
  control.accept({ ...view, route_overrides: [{ ...override, revision: 3, model_id: null, reasoning_effort: null, provider: null }] }, instance);
  assert.equal(control.selection(r1).provider, 'alpha');
  control.configure(true, 'hub', true, false);
  assert.equal(control.synced, false);
  assert.equal(JSON.stringify(control.catalog).includes('provider'), false);
  const oldView = { ...view, catalog: control.catalog, desired: null, revision: 0, route_overrides: [] };
  control.accept(oldView, instance);
  assert.equal(control.routeReceipt(routes[0]).provider, undefined);
});

test('old Hub receives only provider-free catalog entries and no provider receipt fields', async () => {
  const control = new ModelSettingsControl([{ provider: 'alpha', model_id: 'same', reasoning_efforts: [] }]);
  control.configure(true, 'hub', true);
  await control.sync({ instanceId: instance, renew: async () => true, routes: () => [], apply: () => assert.fail(),
    hub: { post: async (_url, body) => {
      assert.equal(JSON.stringify(body).includes('provider'), false);
      assert.deepEqual(body.catalog.models, []);
      return { connector_id: connector, receiver_instance_id: instance, catalog: body.catalog, revision: 0, desired: null };
    } } });
});

test('native default is negotiated independently of selection and normalizes opaque provider values', async () => {
  const control = new ModelSettingsControl(models, { expandModel: candidate => {
    if (!candidate.model_id.startsWith('[')) return candidate;
    const [provider, model_id] = JSON.parse(candidate.model_id);
    return { ...candidate, provider, model_id };
  } });
  control.configure(true, 'hub', true, true);
  const version = control.catalog.version;
  assert.equal(control.updateNativeDefault({ model: '["alpha","default-model"]', reasoningEffort: '' }), true);
  const bodies = [];
  const sync = () => control.sync({ instanceId: instance, renew: async () => true, routes: () => [], apply: () => assert.fail(),
    hub: { post: async (_url, body) => {
      bodies.push(structuredClone(body));
      return { connector_id: connector, receiver_instance_id: instance, catalog: body.catalog, revision: 0, desired: null };
    } } });
  await sync();
  assert.equal(bodies.at(-1).catalog.native_default, undefined);
  control.configure(true, 'hub', true, true, false, false, true);
  await sync();
  assert.deepEqual(bodies.at(-1).catalog.native_default,
    { model_id: 'default-model', provider: 'alpha', reasoning_effort: '' });
  assert.equal(bodies.at(-1).catalog.version, version);
  assert.equal(control.selectionFor(r1).source, 'native_default');
  assert.equal(control.updateNativeDefault(null), false);
  assert.equal(control.updateNativeDefault({ model: '["alpha","default-model"]' }), false);
  assert.equal(control.nativeDefault.reasoning_effort, '');
  assert.equal(control.updateNativeDefault({ model: 'invalid\nmodel' }), false);
  assert.equal(control.nativeDefault.model_id, 'default-model');
});
function setup() {
  const control = new ModelSettingsControl(models);
  control.configure(true, 'fixed-hub');
  const desired = { revision: 1, model_id: 'fixed-model', reasoning_effort: 'high' };
  const view = (selection = desired) => ({ connector_id: connector, receiver_instance_id: instance,
    catalog: control.catalog, revision: selection?.revision ?? 0, desired: selection });
  control.accept(view(), instance);
  return { control, desired, view };
}

test('disabled or unselected control preserves old behavior; an enabled unsynced control cannot fall back', async () => {
  const control = new ModelSettingsControl([]);
  assert.equal(await control.ensure('route', 'session', false, () => assert.fail()), true);
  control.configure(true, 'hub');
  assert.throws(() => control.selection(), { code: 'MODEL_SETTINGS_UNAVAILABLE' });
  assert.equal(await control.ensure('route', 'session', false, () => assert.fail()), false);
  control.accept({ connector_id: connector, receiver_instance_id: instance, catalog: control.catalog, revision: 0, desired: null }, instance);
  assert.equal(control.selection(), null);
  assert.equal(await control.ensure('route', 'session', false, () => assert.fail()), true);
});

test('no native routes is pending; partial application and busy work are reported separately', async () => {
  const { control } = setup();
  assert.equal(control.receipt([]).state, 'pending');
  const routes = [{ key: 'a', sessionId: 's-a', busy: false }, { key: 'b', sessionId: 's-b', busy: true }];
  assert.equal(await control.ensure('a', 's-a', false, async () => 's-a'), true);
  assert.equal(await control.ensure('b', 's-b', true, () => assert.fail()), false);
  assert.deepEqual(control.receipt(routes), { ...control.desired, state: 'deferred', applied_routes: 1, pending_routes: 1 });
  routes[1].busy = false;
  await control.ensure('b', 's-b', false, async () => 's-b');
  assert.equal(control.receipt(routes).state, 'applied');
});

test('native rejection blocks new prompts and retries only after a new selection revision', async () => {
  const { control, desired, view } = setup();
  let calls = 0;
  assert.equal(await control.ensure('a', 's', false, async () => { calls++; throw { code: 'RUNTIME_SETTINGS_UNCONFIRMED' }; }), false);
  assert.equal(await control.ensure('a', null, false, () => { calls++; }), false);
  assert.equal(calls, 1);
  assert.equal(control.receipt([{ key: 'a', sessionId: null }]).error_code, 'unconfirmed');
  control.accept(view({ ...desired, revision: 2, reasoning_effort: 'medium' }), instance);
  assert.equal(await control.ensure('a', null, false, async () => { calls++; return 's'; }), true);
  assert.equal(calls, 2);
  assert.equal(control.receipt([{ key: 'a', sessionId: 's' }]).state, 'applied');
});

test('catalog withdrawal fails explicitly and never submits an unknown selection to native', async () => {
  const { control, view } = setup();
  control.updateCatalog([]);
  control.accept(view(), instance);
  assert.equal(await control.ensure('a', 's', false, () => assert.fail()), false);
  assert.equal(control.receipt([{ key: 'a', sessionId: 's' }]).error_code, 'catalog_changed');
});

test('different receiver or connector identities, stale versions, and same-revision mutation are rejected', () => {
  const { control, desired, view } = setup();
  for (const bad of [{ ...view(), receiver_instance_id: 'other' }, { ...view(), connector_id: 'other' },
    { ...view(), catalog: { version: 'other' } }, view({ ...desired, revision: 0 }),
    view({ ...desired, reasoning_effort: 'medium' })]) assert.throws(() => control.accept(bad, instance));
});

test('late native success after Hub replacement cannot mark a same-numbered new request applied', async () => {
  const { control, view } = setup();
  let finish;
  const work = control.ensure('route', 'same-session', false, () => new Promise(resolve => { finish = resolve; }));
  control.configure(true, 'new-hub');
  control.accept(view(), instance);
  finish('same-session');
  assert.equal(await work, false);
  assert.equal(control.states.size, 0);
  assert.equal(control.receipt([{ key: 'route', sessionId: 'same-session' }]).state, 'pending');
});

test('late native failure after a new revision cannot overwrite the new selection state', async () => {
  const { control, desired, view } = setup();
  let reject;
  const work = control.ensure('route', 'session', false, () => new Promise((_, fail) => { reject = fail; }));
  control.accept(view({ ...desired, revision: 2 }), instance);
  reject(new Error('fixed-private-error'));
  assert.equal(await work, false);
  assert.equal(control.receipt([{ key: 'route', sessionId: 'session' }]).state, 'pending');
  assert.equal(JSON.stringify(control.receipt([{ key: 'route', sessionId: 'session' }])).includes('fixed-private-error'), false);
});

test('concurrent route checks cannot interleave two native setting changes', async () => {
  const { control } = setup();
  let finish;
  const first = control.ensure('r', 's', false, () => new Promise(resolve => { finish = resolve; }));
  assert.equal(await control.ensure('r', 's', false, () => assert.fail()), false);
  finish('s');
  assert.equal(await first, true);
  assert.equal(await control.ensure('r', 's', false, () => assert.fail()), true);
});

test('synchronization renews even with no projects and publishes only confirmed route counts', async () => {
  const control = new ModelSettingsControl(models);
  control.configure(true, 'hub');
  const calls = [];
  await control.sync({ instanceId: instance, renew: async () => { calls.push('renew'); return true; }, routes: () => [],
    apply: () => assert.fail(), hub: { post: async (url, body) => {
      calls.push(structuredClone(body));
      assert.equal(url, '/api/v1/receiver-model-settings/sync');
      return { connector_id: connector, receiver_instance_id: instance, catalog: control.catalog, revision: 1,
        desired: { revision: 1, model_id: 'fixed-model', reasoning_effort: 'high' } };
    } } });
  assert.equal(calls[0], 'renew');
  assert.equal(calls[1].receipt, undefined);
  assert.equal(calls[2].receipt.state, 'pending');
  assert.equal(calls[2].receipt.applied_routes, 0);
});

test('an intent notification during synchronization fences an older in-flight response', async () => {
  const { control, desired, view } = setup();
  const started = Promise.withResolvers();
  const unblock = Promise.withResolvers();
  const newest = { ...desired, revision: 2, reasoning_effort: 'medium' };
  let posts = 0;
  const pending = control.sync({
    instanceId: instance, renew: async () => true, routes: () => [{ key: 'route', sessionId: 'thread' }],
    apply: () => assert.fail('A stale response reached native configuration'),
    hub: { post: async () => {
      if (++posts !== 1) return view(newest);
      started.resolve();
      await unblock.promise;
      return view(desired);
    } }
  });
  await started.promise;
  control.noticeIntentChanged();
  unblock.resolve();
  await pending;
  assert.equal(control.awaitingLatestIntent, false);
  assert.equal(await control.ensure('route', 'thread', false, async selection => {
    assert.equal(selection.revision, 2);
    return 'thread';
  }), true);
});

// ----- route (conversation) overrides: receiver-route-model-settings.md -------------------------
const P1 = '00000000-0000-4000-8000-0000000000a1', P2 = '00000000-0000-4000-8000-0000000000a2';
const M1 = '00000000-0000-4000-8000-0000000000b1', M2 = '00000000-0000-4000-8000-0000000000b2';
function routeSetup({ desired = { revision: 3, model_id: 'fixed-model', reasoning_effort: 'high' }, overrides = [], branchOverrides = false } = {}) {
  const control = new ModelSettingsControl(models);
  control.configure(true, 'fixed-hub', true, false, branchOverrides);
  const view = (selection = desired, list = overrides) => ({ connector_id: connector, receiver_instance_id: instance,
    catalog: control.catalog, revision: selection?.revision ?? 0, desired: selection, route_overrides: list });
  control.accept(view(), instance);
  return { control, view };
}
const r1 = { key: 'r1', projectId: P1, membershipId: M1 }, r2 = { key: 'r2', projectId: P2, membershipId: M2 };

test('publishing a display observation cannot replace a newer intent read', async () => {
  const control = new ModelSettingsControl(models);
  control.configure(true, 'hub', true, false, true, false, true, true);
  let desired = null;
  const identity = { connector_id: connector, receiver_instance_id: instance };
  const posting = Promise.withResolvers(), release = Promise.withResolvers();
  const hub = {
    get: async (url, query) => {
      assert.equal(url, '/api/v1/receiver-model-settings/intent');
      assert.deepEqual(query, { receiver_instance_id: instance, supports_branch_overrides: 'true' });
      return { ...identity, revision: desired?.revision ?? 0, desired, route_overrides: [] };
    },
    post: async (url, body) => {
      assert.equal(url, '/api/v1/receiver-model-settings/sync');
      assert.equal(Object.hasOwn(body, 'catalog'), false);
      assert.deepEqual(body.native_default, { model_id: 'fixed-model', reasoning_effort: 'medium' });
      posting.resolve();
      await release.promise;
      return { ...identity, revision: 0, desired: null, route_overrides: [] };
    },
  };
  await control.readIntent(hub, instance);
  control.updateNativeDefault({ model: 'fixed-model', reasoningEffort: 'medium' });
  const publication = control.publishObservations(hub, instance, () => []);
  try {
    await posting.promise;
    desired = { revision: 1, model_id: 'fixed-model', reasoning_effort: 'high' };
    control.noticeIntentChanged();
    await control.readIntent(hub, instance);
  } finally { release.resolve(); }
  await publication;
  assert.equal(control.awaitingLatestIntent, false);
  assert.deepEqual(control.desired, desired);
});

test('an explicit speed is checked before apply while catalog refreshes preserve applied native state', async () => {
  const control = new ModelSettingsControl(models);
  control.configure(true, 'hub', true, false, true, true, false, true);
  const route = { ...r1, branchId: '00000000-0000-4000-8000-0000000000c1', sessionId: 'session' };
  const override = { project_id: P1, membership_id: M1, branch_id: route.branchId, revision: 1,
    model_id: 'fixed-model', reasoning_effort: 'high', service_tier: 'fast' };
  const hub = { get: async () => ({ connector_id: connector, receiver_instance_id: instance, revision: 0,
    desired: null, route_overrides: [override] }) };
  const speedEvidence = { provider: 'openai', speed_billing: 'chatgpt_credits',
    models: [{ model_id: 'fixed-model', service_tiers: ['fast'] }] };
  const applied = [];
  await control.sync({ hub, instanceId: instance, renew: async () => true, routes: () => [route],
    prepare: targets => {
      assert.equal(targets[0].service_tier, 'fast');
      control.updateNativeSpeeds(speedEvidence);
    },
    apply: async (_route, selected) => { applied.push(selected.service_tier); return route.sessionId; } });
  assert.deepEqual(applied, ['fast']);
  control.updateCatalog([...models, { model_id: 'other-model', reasoning_efforts: [] }]);
  assert.equal(control.confirmed(route.key, route.sessionId, route), true);
  control.updateNativeSpeeds(null);
  assert.equal(control.confirmed(route.key, route.sessionId, route), false);
  assert.equal(control.routeReceipt(route).error_code, 'catalog_changed');
  assert.equal(control.runningSignature(route.key, route.sessionId), null);
  assert.equal(await control.ensure(route.key, route.sessionId, false, () => assert.fail(), route), false);
});

test('a rejected route batch remains unsent until a later publication succeeds', async () => {
  const control = new ModelSettingsControl(models);
  control.configure(true, 'hub', true, false, true, true, true, true);
  const route = { ...r1, branchId: '00000000-0000-4000-8000-0000000000c1', sessionId: 'session' };
  const override = { project_id: P1, membership_id: M1, branch_id: route.branchId, revision: 1,
    model_id: 'fixed-model', reasoning_effort: 'high', service_tier: 'default' };
  const identity = { connector_id: connector, receiver_instance_id: instance };
  const bodies = [];
  const hub = {
    get: async () => ({ ...identity, revision: 0, desired: null, route_overrides: [override] }),
    post: async (_url, body) => {
      bodies.push(structuredClone(body));
      if (bodies.length === 1) throw Object.assign(new Error('Rejected receipt'), { status: 422 });
      return identity;
    },
  };
  await control.readIntent(hub, instance);
  control.updateNativeSpeeds({ provider: 'openai', models: [{ model_id: 'fixed-model', service_tiers: ['fast'] }] });
  control.updateNativeDefault({ model: 'fixed-no-effort' });
  await control.ensure(route.key, route.sessionId, false, async () => route.sessionId, route);
  const publish = () => control.publishObservations(hub, instance, () => [route]);
  await publish();
  assert.equal(bodies[0].route_receipts[0].state, 'applied');
  assert.equal(bodies[1].route_receipts, undefined);
  await publish();
  assert.deepEqual(bodies[2]?.route_receipts, bodies[0].route_receipts);
  assert.equal(bodies[2].catalog.native_default.model_id, 'fixed-no-effort');
  assert.equal(Object.hasOwn(bodies[2], 'native_default'), false);
  await publish();
  assert.equal(bodies.length, 3, 'accepted observations are deduplicated');
});

test('a requested catalog refresh publishes options only if the saved model list could be read', async () => {
  const control = new ModelSettingsControl(models);
  control.configure(true, 'hub', true, false, true, false, false, true);
  const reports = [];
  const options = { instanceId: instance, renew: async () => true, hub: { post: async (_url, body) => {
    reports.push(body);
    return { connector_id: connector, receiver_instance_id: instance };
  } } };
  await control.syncCatalog({ ...options, refreshId: 'try-1', reloadCatalog: async () => false });
  await control.syncCatalog({ ...options, refreshId: 'try-2', reloadCatalog: async () => true });
  assert.deepEqual(reports[0].catalog_refresh, { request_id: 'try-1', success: false });
  assert.equal(Object.hasOwn(reports[0], 'catalog'), false);
  assert.deepEqual(reports[1].catalog_refresh, { request_id: 'try-2', success: true });
  assert.deepEqual(reports[1].catalog.models, control.catalog.models);
  assert.equal(control.synced, false, 'Publishing choices never supplies an effective selection');
});

test('returning to the running selection acknowledges the latest route revision without another switch', async () => {
  const intent = { project_id: P1, membership_id: M1, revision: 1, model_id: 'fixed-model', reasoning_effort: 'medium' };
  const { control, view } = routeSetup({ desired: null, overrides: [intent] });
  assert.equal(await control.ensure(r1.key, 'session', false, async () => 'session', r1), true);
  control.accept(view(null, [{ ...intent, revision: 3 }]), instance);
  assert.equal(await control.ensure(r1.key, 'session', false, () => assert.fail('Same native settings were applied twice'), r1), true);
  assert.equal(control.routeReceipt({ ...r1, sessionId: 'session' }).route_revision, 3);
});

test('busy pending switch cancels immediately when reverted to running model and uses latest model when overridden', async () => {
  const initial = { project_id: P1, membership_id: M1, revision: 1, model_id: 'fixed-model', reasoning_effort: 'medium' };
  const switchedB = { project_id: P1, membership_id: M1, revision: 2, model_id: 'fixed-no-effort', reasoning_effort: null };
  const revertedA = { project_id: P1, membership_id: M1, revision: 3, model_id: 'fixed-model', reasoning_effort: 'medium' };
  const switchedC = { project_id: P1, membership_id: M1, revision: 4, model_id: 'fixed-model', reasoning_effort: 'high' };
  const switchedD = { project_id: P1, membership_id: M1, revision: 5, model_id: 'fixed-no-effort', reasoning_effort: null };
  const { control, view } = routeSetup({ desired: null, overrides: [initial] });
  assert.equal(await control.ensure(r1.key, 'session', false, async () => 'session', r1), true);

  // While busy: switch A -> B becomes deferred.
  control.accept(view(null, [switchedB]), instance);
  assert.equal(await control.ensure(r1.key, 'session', true, () => assert.fail('Should not switch while busy'), r1), false);
  assert.deepEqual([control.routeReceipt({ ...r1, sessionId: 'session', busy: true }).state,
    control.routeReceipt({ ...r1, sessionId: 'session', busy: true }).route_revision], ['deferred', 2]);

  // While still busy: switch B -> A cancels the pending switch and confirms applied immediately.
  control.accept(view(null, [revertedA]), instance);
  assert.equal(await control.ensure(r1.key, 'session', true, () => assert.fail('Reverting to running model must not switch'), r1), true);
  assert.deepEqual([control.routeReceipt({ ...r1, sessionId: 'session', busy: true }).state,
    control.routeReceipt({ ...r1, sessionId: 'session', busy: true }).route_revision], ['applied', 3]);
  // Becoming idle afterwards still does not trigger any native switch.
  assert.equal(await control.ensure(r1.key, 'session', false, () => assert.fail('Canceled switch must not apply on idle'), r1), true);

  // While busy: switch A -> C -> D applies only D (the latest) once idle.
  control.accept(view(null, [switchedC]), instance);
  assert.equal(await control.ensure(r1.key, 'session', true, () => assert.fail('Should defer C while busy'), r1), false);
  control.accept(view(null, [switchedD]), instance);
  assert.equal(await control.ensure(r1.key, 'session', true, () => assert.fail('Should defer D while busy'), r1), false);
  assert.deepEqual([control.routeReceipt({ ...r1, sessionId: 'session', busy: true }).state,
    control.routeReceipt({ ...r1, sessionId: 'session', busy: true }).model_id,
    control.routeReceipt({ ...r1, sessionId: 'session', busy: true }).route_revision], ['deferred', 'fixed-no-effort', 5]);
  const applied = [];
  assert.equal(await control.ensure(r1.key, 'session', false, async selected => {
    applied.push({ model: selected.model_id, effort: selected.reasoning_effort, rev: selected.route_revision });
    return 'session';
  }, r1), true);
  assert.deepEqual(applied, [{ model: 'fixed-no-effort', effort: null, rev: 5 }]);
});

test('one member can select independent models in two branches', () => {
  const a = '00000000-0000-4000-8000-0000000000c1';
  const b = '00000000-0000-4000-8000-0000000000c2';
  const { control } = routeSetup({ desired: null, branchOverrides: true, overrides: [
    { project_id: P1, membership_id: M1, branch_id: a, revision: 1, model_id: 'fixed-model', reasoning_effort: 'high' },
    { project_id: P1, membership_id: M1, branch_id: b, revision: 1, model_id: 'fixed-no-effort', reasoning_effort: null }
  ] });
  const first = { ...r1, branchId: a, sessionId: 'first' };
  const second = { ...r1, key: 'second', branchId: b, sessionId: 'second', extraBranch: true };
  assert.equal(control.selectionFor(first).model_id, 'fixed-model');
  assert.equal(control.selectionFor(second).model_id, 'fixed-no-effort');
  const receipts = control.changedRouteReceipts([first, second]);
  assert.deepEqual(receipts.map(item => item.receipt.branch_id), [a, b]);
  assert.deepEqual(receipts.map(item => item.receipt.model_id), ['fixed-model', 'fixed-no-effort']);
});

test('a branch tier is deferred while busy, confirmed when idle, and failed when native support is withdrawn', async () => {
  const branchId = '00000000-0000-4000-8000-0000000000c1';
  const route = { ...r1, branchId, sessionId: 'session', busy: false };
  const control = new ModelSettingsControl(models);
  control.configure(true, 'fixed-hub', true, false, true, true);
  control.updateNativeSpeeds({ provider: 'openai', speed_billing: 'chatgpt',
    models: [{ model_id: 'fixed-model', service_tiers: ['fast'], default_service_tier: 'default' }] });
  const standard = { project_id: P1, membership_id: M1, branch_id: branchId, revision: 1,
    model_id: 'fixed-model', reasoning_effort: 'high', service_tier: 'default' };
  const fast = { ...standard, revision: 2, service_tier: 'fast' };
  const view = override => ({ connector_id: connector, receiver_instance_id: instance,
    catalog: control.catalog, revision: 0, desired: null, route_overrides: [override] });
  control.accept(view(standard), instance);
  assert.equal(await control.ensure(route.key, route.sessionId, false, async selected => {
    assert.equal(selected.service_tier, 'default');
    return route.sessionId;
  }, route), true);
  const oldSignature = control.runningSignature(route.key, route.sessionId);
  const wantedSignature = control.signature(route);
  control.accept(view(fast), instance);
  assert.throws(() => control.accept(view({ ...fast, service_tier: 'default' }), instance));
  assert.notEqual(control.signature(route), wantedSignature);
  route.busy = true;
  assert.equal(await control.ensure(route.key, route.sessionId, true, () => assert.fail(), route), false);
  assert.equal(control.runningSignature(route.key, route.sessionId), oldSignature);
  assert.deepEqual([control.routeReceipt(route).state, control.routeReceipt(route).service_tier], ['deferred', 'fast']);
  route.busy = false;
  assert.equal(await control.ensure(route.key, route.sessionId, false, async selected => {
    assert.equal(selected.service_tier, 'fast');
    return route.sessionId;
  }, route), true);
  assert.notEqual(control.runningSignature(route.key, route.sessionId), oldSignature);
  assert.deepEqual([control.routeReceipt(route).state, control.routeReceipt(route).service_tier], ['applied', 'fast']);
  control.updateNativeSpeeds(null);
  const posted = [];
  await control.sync({ instanceId: instance, renew: async () => true, routes: () => [route],
    apply: () => assert.fail(), hub: { post: async (_url, payload) => { posted.push(payload); return view(fast); } } });
  assert.ok(posted.every(payload => payload.supports_service_tiers === true));
  assert.equal(posted[0].catalog.speed_billing, undefined);
  assert.deepEqual([control.routeReceipt(route).state, control.routeReceipt(route).error_code,
    control.routeReceipt(route).service_tier], ['failed', 'catalog_changed', 'fast']);
  control.configure(true, 'fixed-hub', true, false, true);
  await control.sync({ instanceId: instance, renew: async () => true, routes: () => [], apply: () => assert.fail(),
    hub: { post: async (_url, payload) => {
      assert.equal(Object.hasOwn(payload, 'supports_service_tiers'), false);
      return { ...view(standard), route_overrides: [] };
    } } });
});

test('a Hub without branch model flag keeps one route key and legacy receipt shape', () => {
  const a = '00000000-0000-4000-8000-0000000000c1';
  const b = '00000000-0000-4000-8000-0000000000c2';
  const { control } = routeSetup({ desired: null, overrides: [
    { project_id: P1, membership_id: M1, revision: 1, model_id: 'fixed-model', reasoning_effort: 'high' }
  ] });
  const base = { ...r1, branchId: a, generation: 3, sessionId: 'base' };
  const extra = { ...r1, key: 'extra', branchId: b, generation: 4, sessionId: 'extra', extraBranch: true };
  assert.equal(control.selectionFor(base).model_id, 'fixed-model');
  assert.equal(control.selectionFor(extra).model_id, 'fixed-model');
  const receipt = control.changedRouteReceipts([base, extra])[0].receipt;
  assert.equal(Object.hasOwn(receipt, 'branch_id'), false);
  assert.equal(Object.hasOwn(receipt, 'session_generation'), false);
});

test('a route override wins over the friend-level selection, which wins over the native default', () => {
  const { control, view } = routeSetup({ overrides: [{ project_id: P1, membership_id: M1, revision: 2, model_id: 'fixed-no-effort', reasoning_effort: null }] });
  assert.equal(control.selectionFor(r1).source, 'override');
  assert.equal(control.selectionFor(r1).model_id, 'fixed-no-effort');
  assert.deepEqual([control.selectionFor(r2).source, control.selectionFor(r2).connector_revision], ['connector', 3]);
  // A cleared override (revision kept, model null) inherits again with its route revision.
  control.accept(view(undefined, [{ project_id: P1, membership_id: M1, revision: 3, model_id: null, reasoning_effort: null }]), instance);
  assert.deepEqual([control.selectionFor(r1).source, control.selectionFor(r1).route_revision], ['connector', 3]);
  const cleared = routeSetup({ desired: null, overrides: [{ project_id: P1, membership_id: M1, revision: 3, model_id: null, reasoning_effort: null }] });
  assert.equal(cleared.control.selectionFor(r1).source, 'native_default');
  // Malformed or same-revision mutated intents are rejected rather than guessed.
  assert.throws(() => control.accept(view(undefined, [{ project_id: P1, membership_id: M1, revision: 3, model_id: 'fixed-model', reasoning_effort: 'high' }]), instance));
  assert.throws(() => control.accept(view(undefined, [{ project_id: P1, membership_id: M1, revision: 4, model_id: null, reasoning_effort: 'high' }]), instance));
});

test('an older Hub keeps the exact old request; the new one declares support and sends only changed route receipts', async () => {
  for (const routeOverrides of [false, true]) {
    const control = new ModelSettingsControl(models);
    control.configure(true, 'hub', routeOverrides);
    const bodies = [];
    const hub = { post: async (url, body) => {
      bodies.push(structuredClone(body));
      return { connector_id: connector, receiver_instance_id: instance, catalog: control.catalog, revision: 1,
        desired: { revision: 1, model_id: 'fixed-model', reasoning_effort: 'high' },
        ...(routeOverrides ? { route_overrides: [{ project_id: P1, membership_id: M1, revision: 1, model_id: 'fixed-no-effort', reasoning_effort: null }] } : {}) };
    } };
    const routes = () => [{ ...r1, sessionId: 's1', busy: false }, { ...r2, sessionId: 's2', busy: false }];
    const applied = [];
    const sync = () => control.sync({ hub, instanceId: instance, renew: async () => true, routes,
      apply: async (route, selected) => { applied.push([route.key, selected.model_id]); return route.sessionId; } });
    await sync();
    if (!routeOverrides) {
      assert.ok(bodies.every(body => !('supports_route_overrides' in body) && !('route_receipts' in body)));
      assert.deepEqual(applied, [['r1', 'fixed-model'], ['r2', 'fixed-model']]);
      continue;
    }
    assert.deepEqual(applied, [['r1', 'fixed-no-effort'], ['r2', 'fixed-model']]);
    assert.equal(bodies[0].supports_route_overrides, true);
    assert.ok(bodies.every(body => !Object.hasOwn(body, 'supports_branch_overrides')));
    const receipts = bodies.at(-1).route_receipts;
    assert.deepEqual(receipts.find(item => item.membership_id === M1), { project_id: P1, membership_id: M1, route_revision: 1,
      connector_revision: null, state: 'applied', model_id: 'fixed-no-effort', reasoning_effort: null });
    assert.deepEqual(receipts.find(item => item.membership_id === M2), { project_id: P2, membership_id: M2, route_revision: 0,
      connector_revision: 1, state: 'applied', model_id: 'fixed-model', reasoning_effort: 'high' });
    // Friend-level counts only the inheriting route.
    assert.deepEqual([bodies.at(-1).receipt.applied_routes, bodies.at(-1).receipt.pending_routes], [1, 0]);
    const before = bodies.length;
    await sync();
    assert.equal(bodies.length, before + 1);
    assert.equal(bodies.at(-1).route_receipts, undefined);
  }
});

test('a busy route is deferred and a new native session (branch switch) is configured again before its prompt', async () => {
  const { control } = routeSetup({ overrides: [{ project_id: P1, membership_id: M1, revision: 1, model_id: 'fixed-model', reasoning_effort: 'medium' }] });
  let calls = 0;
  const apply = async () => { calls++; };
  assert.equal(await control.ensure('r1', 's1', true, apply, r1), false);
  assert.equal(control.routeReceipt({ ...r1, sessionId: 's1', busy: true }).state, 'deferred');
  assert.equal(await control.ensure('r1', 's1', false, apply, r1), true);
  assert.equal(control.confirmed('r1', 's1', r1), true);
  assert.equal(control.confirmed('r1', 's-resumed', r1), false);
  assert.equal(await control.ensure('r1', 's-resumed', false, apply, r1), true);
  assert.equal(calls, 2);
  assert.equal(control.routeReceipt({ ...r1, sessionId: null, busy: false }).state, 'pending');
});

test('additional branches inherit route models but only the base session publishes a route receipt', async () => {
  const control = new ModelSettingsControl(models);
  control.configure(true, 'hub', true);
  const branch = { ...r1, key: 'branch', extraBranch: true, sessionId: 'extra', busy: false };
  const base = { ...r1, sessionId: 'base', busy: false };
  const bodies = [], applied = [];
  let routes = [branch, base];
  const sync = () => control.sync({ instanceId: instance, renew: async () => true, routes: () => routes,
    apply: async (route, selected) => { applied.push([route.sessionId, selected.model_id]); return route.sessionId; },
    hub: { async post(_url, body) {
      bodies.push(structuredClone(body));
      return { connector_id: connector, receiver_instance_id: instance, catalog: control.catalog, revision: 0, desired: null,
        route_overrides: [{ project_id: P1, membership_id: M1, revision: 1, model_id: 'fixed-model', reasoning_effort: 'high' }] };
    } } });
  await sync();
  assert.deepEqual(applied, [['extra', 'fixed-model'], ['base', 'fixed-model']]);
  assert.equal(bodies.at(-1).route_receipts.length, 1);
  assert.equal(bodies.at(-1).route_receipts[0].state, 'applied');
  routes = [branch];
  const before = bodies.length;
  await sync();
  assert.ok(bodies.slice(before).every(body => !Object.hasOwn(body, 'route_receipts')));
  assert.deepEqual(control.changedRouteReceipts([branch]), []);
});

test('with only branches running, an unusable selection is still reported as failed instead of waiting silently', async () => {
  const control = new ModelSettingsControl(models);
  control.configure(true, 'hub', true);
  const branch = { ...r1, key: 'branch', extraBranch: true, sessionId: 'extra', busy: false };
  const bodies = [];
  let override = { project_id: P1, membership_id: M1, revision: 1, model_id: 'withdrawn-model', reasoning_effort: 'high' };
  const sync = () => control.sync({ instanceId: instance, renew: async () => true, routes: () => [branch],
    apply: async () => assert.fail('an unusable selection must never reach native'),
    hub: { async post(_url, body) {
      bodies.push(structuredClone(body));
      return { connector_id: connector, receiver_instance_id: instance, catalog: control.catalog, revision: 0, desired: null, route_overrides: [override] };
    } } });
  await sync();
  assert.equal(await control.ensure('branch', 'extra', false, () => assert.fail(), branch), false, 'the queue stays held');
  const sent = bodies.flatMap(body => body.route_receipts ?? []);
  assert.equal(sent.length, 1);
  assert.deepEqual({ state: sent[0].state, error_code: sent[0].error_code, model_id: sent[0].model_id, project_id: sent[0].project_id },
    { state: 'failed', error_code: 'catalog_changed', model_id: 'withdrawn-model', project_id: P1 }, 'echoes the override the Hub holds');
  // Once a usable model is chosen, a branch alone never claims "applied" for the base session.
  override = { ...override, revision: 2, model_id: 'fixed-model' };
  const before = bodies.length;
  await sync();
  assert.ok(bodies.slice(before).flatMap(body => body.route_receipts ?? []).every(receipt => receipt.state === 'failed') === true);
  assert.deepEqual(control.changedRouteReceipts([branch]), []);
});

test('an override outside the catalog fails as catalog_changed and never reaches native or falls back', async () => {
  const { control } = routeSetup({ overrides: [{ project_id: P1, membership_id: M1, revision: 1, model_id: 'withdrawn', reasoning_effort: null }] });
  assert.equal(await control.ensure('r1', 's1', false, () => assert.fail(), r1), false);
  assert.deepEqual([control.routeReceipt({ ...r1, sessionId: 's1' }).state, control.routeReceipt({ ...r1, sessionId: 's1' }).error_code],
    ['failed', 'catalog_changed']);
  assert.throws(() => control.selection(r1), { code: 'MODEL_SETTINGS_UNAVAILABLE' });
});

test('clearing an applied override with no friend-level selection reverts the same session to the native default', async () => {
  const { control, view } = routeSetup({ desired: null, overrides: [{ project_id: P1, membership_id: M1, revision: 1, model_id: 'fixed-model', reasoning_effort: 'high' }] });
  const applied = [];
  await control.ensure('r1', 's1', false, async selected => { applied.push(selected.model_id); }, r1);
  control.accept(view(null, [{ project_id: P1, membership_id: M1, revision: 2, model_id: null, reasoning_effort: null }]), instance);
  assert.equal(control.confirmed('r1', 's1', r1), false);
  assert.equal(await control.ensure('r1', 's1', false, async selected => { applied.push(selected.model_id); }, r1), true);
  assert.deepEqual(applied, ['fixed-model', null]);
  // A brand-new session already runs the native default: nothing to apply.
  assert.equal(await control.ensure('r1', 's2', false, () => assert.fail(), r1), true);
  assert.deepEqual(control.routeReceipt({ ...r1, sessionId: 's2' }), { project_id: P1, membership_id: M1, route_revision: 2,
    connector_revision: null, state: 'applied', model_id: null, reasoning_effort: null });
});

test('route receipts are bounded per sync and a rejected batch does not stall the friend-level channel', async () => {
  const control = new ModelSettingsControl(models);
  control.configure(true, 'hub', true);
  const many = Array.from({ length: 250 }, (_, index) => ({ key: `k${index}`, sessionId: null, busy: false,
    projectId: `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`, membershipId: M1 }));
  const bodies = [];
  let reject = true;
  const hub = { post: async (url, body) => {
    bodies.push(structuredClone(body));
    if (body.route_receipts && reject) { reject = false; throw Object.assign(new Error('fixed'), { status: 422 }); }
    return { connector_id: connector, receiver_instance_id: instance, catalog: control.catalog, revision: 0, desired: null };
  } };
  await control.sync({ hub, instanceId: instance, renew: async () => true, routes: () => many, apply: () => assert.fail() });
  assert.ok(bodies.every(body => (body.route_receipts?.length ?? 0) <= 200));
  assert.equal(control.synced, true);
});

test('local unavailability is not reported as a native refusal', async () => {
  const { control, view } = setup();
  const cases = [['MODEL_SETTINGS_UNAVAILABLE', 'unavailable'], ['TIMEOUT', 'unavailable'],
    ['PEER_CLOSED', 'unavailable'], ['PROCESS_EXIT', 'unavailable'], ['CODEX_AUTH_REQUIRED', 'unavailable'],
    ['CODEX_REQUEST_FAILED', 'native_rejected']];
  for (const [code, expected] of cases) {
    control.forget('a');
    control.accept(view(), instance);
    assert.equal(await control.ensure('a', 's', false, async () => { throw { code }; }), false);
    assert.equal(control.receipt([{ key: 'a', sessionId: 's' }]).error_code, expected, code);
  }
});
