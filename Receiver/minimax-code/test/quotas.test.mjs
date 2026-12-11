import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import os from 'node:os';
import { balanceMeters, fetchMiniMaxBalance, officialProviderRegion, resolvePaygRegion } from '../src/quotas.mjs';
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

test('runtime reads the selected OAuth account quota and picks up a refreshed native access token', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'minimax-oauth-quota-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const home = path.join(dir, 'home');
  const auth = path.join(home, 'auth', 'prod', 'en', 'mcode-public');
  await mkdir(auth, { recursive: true });
  await writeFile(path.join(auth, 'auth-state.json'), JSON.stringify({ status: 'authenticated' }));
  const saveToken = (accessToken, expiresAtMs = Date.now() + 60_000) => writeFile(path.join(auth, 'auth.json'), JSON.stringify({
    records: { 'com.minimax.mcode.oauth.prod.en': { accessToken, expiresAtMs } },
  }));
  await saveToken('synthetic-oauth-first');
  const reset = Date.now() + 60_000;
  const requested = [];
  let usePercentEndpoint = false;
  const runtime = new NativeRuntime({ home, workspace: dir, peer: new FakeMinimaxPeer(), verifyAuth: true, region: 'global',
    customEnvValues: { MINIMAX_API_KEY: 'sk-api-stale-fixture' },
    quotaFetchImpl: async (url, options) => {
      assert.equal(options.redirect, 'error');
      requested.push(options.headers.Authorization);
      if (url === 'https://api.minimax.io/backend/account/token_plan/remains_percent') {
        assert.ok(usePercentEndpoint);
        return Response.json({ model_remains: [{ model_name: 'general', current_interval_used_percent: '25%',
          current_interval_total_percent: '100%', current_interval_status: 1, current_weekly_status: 3 }] });
      }
      assert.equal(url, 'https://api.minimax.io/v1/api/openplatform/coding_plan/remains');
      if (usePercentEndpoint) return Response.json({ base_resp: { status_code: 1004 } });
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
  await saveToken('synthetic-oauth-renewed');
  usePercentEndpoint = true;
  const refreshed = normalizeQuotaSnapshot(await runtime.readQuotaSnapshot());
  assert.deepEqual(refreshed.meters.map(m => [m.kind, m.remaining]), [['window', '75']]);
  await saveToken('synthetic-oauth-expired', Date.now() - 1);
  await assert.rejects(runtime.readQuotaSnapshot(), { code: 'unauthorized' });
  assert.deepEqual(requested, ['Bearer synthetic-oauth-first', 'Bearer synthetic-oauth-renewed', 'Bearer synthetic-oauth-renewed']);
});
