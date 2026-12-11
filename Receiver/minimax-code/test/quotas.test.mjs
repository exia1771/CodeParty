import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import os from 'node:os';
import { balanceMeters, fetchMiniMaxBalance, fetchMiniMaxCodingPlan, officialProviderRegion, resolvePaygRegion } from '../src/quotas.mjs';
import { normalizeQuotaSnapshot } from '../../common/quota-sync.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { FakeMinimaxPeer } from './fake-peer.mjs';

const config = host => `minimaxModelSource: minimax_api_key\nminimax_api:\n  apiKey: \${MINIMAX_API_KEY}\nprovider:\n  minimax:\n    models:\n      fixture:\n        options:\n          baseURL: https://unrelated.example\n    options:\n      baseURL: https://${host}/anthropic\n`;
const result = amount => ({ base_resp: { status_code: 0 }, available_amount: amount });

test('only the official active MiniMax provider URL resolves the region', async t => {
  assert.equal(officialProviderRegion(config('agent.minimaxi.com')), 'cn');
  assert.equal(officialProviderRegion(config('api.minimax.io')), 'en');
  assert.equal(officialProviderRegion(config('not-minimax.example')), null);
  assert.equal(officialProviderRegion('custom_provider:\n  local:\n    options:\n      baseURL: https://agent.minimaxi.com\n'), null);
  const home = await mkdtemp(path.join(os.tmpdir(), 'minimax-quota-region-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  await writeFile(path.join(home, 'config.yaml'), config('agent.minimaxi.com'));
  assert.equal(await resolvePaygRegion(home), 'cn');
  assert.equal(await resolvePaygRegion(home, 'en'), null);
});

test('balance meters preserve provider decimal strings, including zero and debt', () => {
  for (const remaining of ['0', '12.3456', '-0.03']) {
    const [meter] = balanceMeters(result(remaining), 'cn');
    assert.equal(meter.remaining, remaining);
    assert.equal(meter.currency, 'CNY');
    assert.equal(meter.quality, 'reported');
    assert.equal(meter.kind, 'balance');
    assert.equal('limit' in meter, false);
  }
  for (const value of [null, '', 'not-a-balance', '1e99', 0])
    assert.throws(() => balanceMeters(result(value), 'cn'), { code: 'unavailable' });
  assert.throws(() => balanceMeters({ base_resp: { status_code: 1004 } }, 'cn'), { code: 'unauthorized' });
});

test('fetch uses one fixed regional endpoint, no redirect and no non-PAYG key', async () => {
  let calls = 0;
  const fetchImpl = async (url, options) => {
    calls++;
    assert.equal(url, 'https://api.minimaxi.com/account/query_balance');
    assert.equal(options.redirect, 'error');
    assert.equal(options.method, 'GET');
    assert.equal(options.headers.Authorization, 'Bearer sk-api-fixture');
    return new Response(JSON.stringify(result('12.34')), { status: 200 });
  };
  assert.equal((await fetchMiniMaxBalance({ region: 'cn', apiKey: 'sk-api-fixture', fetchImpl }))[0].remaining, '12.34');
  await assert.rejects(fetchMiniMaxBalance({ region: 'cn', apiKey: 'sk-cp-fixture', fetchImpl }), { code: 'unsupported' });
  await assert.rejects(fetchMiniMaxBalance({ region: null, apiKey: 'sk-api-fixture', fetchImpl }), { code: 'unsupported' });
  assert.equal(calls, 1);
  await assert.rejects(fetchMiniMaxBalance({ region: 'cn', apiKey: 'sk-api-fixture', fetchImpl: async () => new Response('', { status: 403 }) }), { code: 'unauthorized' });
});

test('runtime exposes the same configured API key balance through the shared quota interface', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'minimax-quota-runtime-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const home = path.join(dir, 'home');
  await mkdir(home);
  await writeFile(path.join(home, 'config.yaml'), config('agent.minimaxi.com'));
  const runtime = new NativeRuntime({ home, workspace: dir, peer: new FakeMinimaxPeer(), verifyAuth: true,
    apiKeyEnv: 'FIXTURE_KEY', customEnvValues: { FIXTURE_KEY: 'sk-api-local-fixture' },
    quotaFetchImpl: async (url, options) => {
      assert.equal(url, 'https://api.minimaxi.com/account/query_balance');
      assert.equal(options.headers.Authorization, 'Bearer sk-api-local-fixture');
      return new Response(JSON.stringify(result('0.00')), { status: 200 });
    } });
  try {
    await runtime.start();
    const snapshot = await runtime.readQuotaSnapshot();
    assert.equal(snapshot.stale_after_seconds, 900);
    assert.equal(snapshot.meters[0].remaining, '0.00');
    assert.ok(Number.isFinite(Date.parse(snapshot.observed_at)));
  } finally { await runtime.stop(); }
  await assert.rejects(runtime.readQuotaSnapshot(), { code: 'unsupported' });
});

test('runtime reads the signed-in personal workspace quota and picks up a refreshed native access token', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'minimax-oauth-quota-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const home = path.join(dir, 'home');
  const authHome = path.join(home, 'auth');
  const auth = path.join(authHome, 'prod', 'en', 'mcode-public');
  const service = 'com.minimax.mcode.oauth.prod.en';
  const namespace = createHash('sha256').update(`${authHome}\0mcode-public`).digest('base64url');
  await mkdir(auth, { recursive: true });
  let generation = 0;
  const saveToken = async (accessToken, { expiresAtMs = Date.now() + 60_000, recordGeneration, active = true } = {}) => {
    generation++;
    await writeFile(path.join(auth, 'auth-state.json'), JSON.stringify({ status: 'authenticated', generation }));
    await writeFile(path.join(auth, 'auth.json'), JSON.stringify({ schemaVersion: 1, records: {
      [`${service}\0other-directory`]: { accessToken: 'other-instance-token', expiresAtMs: Date.now() + 120_000, generation },
      ...(active ? { [`${service}\0${namespace}`]: { accessToken, expiresAtMs, generation: recordGeneration ?? generation } } : {}),
    } }));
  };
  await saveToken('synthetic-oauth-first');
  const reset = Date.now() + 60_000;
  const requested = [];
  const warnings = [];
  let reply = 'percent';
  const runtime = new NativeRuntime({ home, workspace: dir, peer: new FakeMinimaxPeer(), verifyAuth: true, region: 'global',
    customEnvValues: { MINIMAX_API_KEY: 'sk-api-stale-fixture' },
    log: { info() {}, warn(event, fields) { warnings.push({ event, ...fields }); } },
    quotaFetchImpl: async (url, options) => {
      assert.equal(options.redirect, 'error');
      const target = new URL(url);
      requested.push([target.pathname, options.headers.Authorization]);
      if (target.pathname === '/v1/api/user/info') {
        assert.equal(target.origin, 'https://agent.minimax.io');
        assert.equal(target.searchParams.get('user_id'), '0');
        assert.equal(options.method, 'GET');
        return Response.json({ data: { userInfo: { realUserID: 'synthetic-user' } } });
      }
      if (target.pathname === '/matrix/api/v1/user/get_user_extra_info') {
        assert.equal(target.origin, 'https://agent.minimax.io');
        assert.equal(target.searchParams.get('user_id'), 'synthetic-user');
        assert.equal(options.method, 'POST');
        assert.equal(options.body, '{}');
        assert.match(options.headers['x-signature'], /^[a-f0-9]{32}$/);
        return Response.json({ workspaces: [{ workspace_type: 1, op_group_id: 'team-fixture' },
          { workspace_type: 0, op_group_id: 'personal-fixture' }] });
      }
      assert.equal(url, 'https://platform.minimax.io/v1/api/openplatform/coding_plan/remains');
      assert.equal(options.headers['X-Group-Id'], 'personal-fixture');
      if (reply === 'denied') return new Response(null, { status: 403 });
      if (reply === 'inactive') return Response.json({ base_resp: { status_code: 2062 } });
      if (reply === 'counts') return Response.json({ model_remains: [{ model_name: 'general', current_interval_usage_count: 75,
        current_interval_total_count: 100, current_weekly_status: 3 }] });
      return Response.json({ base_resp: { status_code: 0 }, model_remains: [
        { model_name: 'general', current_interval_remaining_percent: 0, end_time: reset, current_weekly_remaining_percent: 62.5 },
        { model_name: 'video', current_interval_remaining_percent: 100 },
      ] });
    } });
  t.after(() => runtime.stop());
  await runtime.start();
  const snapshot = normalizeQuotaSnapshot(await runtime.readQuotaSnapshot());
  assert.deepEqual(snapshot.meters.map(m => [m.kind, m.remaining, m.window_seconds]), [
    ['window', '0', 18000], ['period', '62.5', 604800],
  ]);
  assert.equal(snapshot.meters[0].resets_at, new Date(reset).toISOString());
  assert.doesNotMatch(JSON.stringify(snapshot), /synthetic-user|personal-fixture|synthetic-oauth/);
  await saveToken('synthetic-oauth-renewed');
  reply = 'counts';
  const refreshed = normalizeQuotaSnapshot(await runtime.readQuotaSnapshot());
  assert.deepEqual(refreshed.meters.map(m => [m.kind, m.remaining]), [['window', '75']]);
  assert.deepEqual(requested.slice(0, 6).map(([, bearer]) => bearer), [
    ...Array(3).fill('Bearer synthetic-oauth-first'), ...Array(3).fill('Bearer synthetic-oauth-renewed'),
  ]);
  reply = 'inactive';
  assert.deepEqual((await runtime.readQuotaSnapshot()).meters, []);
  reply = 'denied';
  await assert.rejects(runtime.readQuotaSnapshot(), { code: 'unauthorized', quotaStage: 'subscription' });
  await assert.rejects(runtime.readQuotaSnapshot(), { code: 'unauthorized', quotaStage: 'subscription' });
  const fetched = requested.length;
  await saveToken('synthetic-oauth-expired', { expiresAtMs: Date.now() - 1 });
  await assert.rejects(runtime.readQuotaSnapshot(), { code: 'unauthorized', quotaStage: 'oauth_store', quotaReason: 'token_expired' });
  await saveToken('synthetic-oauth-stale', { recordGeneration: 0 });
  await assert.rejects(runtime.readQuotaSnapshot(), { code: 'unavailable', quotaStage: 'oauth_store', quotaReason: 'generation_mismatch' });
  await saveToken('synthetic-oauth-absent', { active: false });
  await assert.rejects(runtime.readQuotaSnapshot(), { code: 'unauthorized', quotaStage: 'oauth_store', quotaReason: 'record_missing' });
  assert.equal(requested.length, fetched);
  assert.deepEqual(warnings.filter(warning => warning.event === 'minimax-quota-refresh-failed'), [
    { event: 'minimax-quota-refresh-failed', stage: 'subscription', code: 'unauthorized' },
    { event: 'minimax-quota-refresh-failed', stage: 'oauth_store', code: 'unauthorized', reason: 'token_expired' },
    { event: 'minimax-quota-refresh-failed', stage: 'oauth_store', code: 'unavailable', reason: 'generation_mismatch' },
    { event: 'minimax-quota-refresh-failed', stage: 'oauth_store', code: 'unauthorized', reason: 'record_missing' },
  ]);
});

test('China OAuth uses regional account and platform hosts and requires a personal group', async t => {
  const home = await mkdtemp(path.join(os.tmpdir(), 'minimax-cn-quota-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  const auth = path.join(home, 'auth', 'prod', 'cn', 'mcode-public');
  await mkdir(auth, { recursive: true });
  await writeFile(path.join(auth, 'auth-state.json'), JSON.stringify({ status: 'authenticated' }));
  await writeFile(path.join(auth, 'auth.json'), JSON.stringify({ records: {
    'com.minimax.mcode.oauth.prod.cn': { accessToken: 'synthetic-cn-oauth', expiresAtMs: Date.now() + 60_000 },
  } }));
  let hasPersonalGroup = false;
  let quotaCalls = 0;
  const readQuota = () => fetchMiniMaxCodingPlan({ region: 'cn', home, fetchImpl: async (url, options) => {
    const target = new URL(url);
    if (target.pathname === '/v1/api/openplatform/coding_plan/remains') {
      quotaCalls++;
      assert.equal(target.origin, 'https://www.minimaxi.com');
      assert.equal(options.headers['X-Group-Id'], 'account-fixture');
      return Response.json({ model_remains: [{ model_name: 'general', current_interval_remaining_percent: 84 }] });
    }
    assert.equal(target.origin, 'https://agent.minimaxi.com');
    assert.equal(target.searchParams.get('lang'), 'zh');
    if (target.pathname === '/v1/api/user/info') return Response.json({ data: { user_info: { real_user_id: 'fixture' } } });
    return Response.json({ data: { workspaces: [{ workspace_type: hasPersonalGroup ? 0 : 1, op_group_id: 'account-fixture' }] } });
  } });
  await assert.rejects(readQuota(), { code: 'unavailable', quotaStage: 'workspace' });
  assert.equal(quotaCalls, 0);
  hasPersonalGroup = true;
  assert.equal((await readQuota())[0].remaining, '84');
  assert.equal(quotaCalls, 1);
});
