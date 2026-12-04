import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { dshSection, loadConfig } from '../src/config.mjs';

async function configFile(hub = {}, extra = {}) {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-config-'));
  const file = path.join(dir, 'config.json');
  await writeFile(file, JSON.stringify({
    hub: { base_url: 'http://127.0.0.1:1', ...hub },
    dsh: { executable: '/bin/true', home: dir },
    state_dir: dir,
    ...extra,
  }));
  return file;
}

const KEY = { DEEPSEEK_API_KEY: 'sk-synthetic' };

test('experimental integration metadata survives the service installer and rejects malformed values', async () => {
  const environment = { ...KEY, HARNESSHUB_TOKEN: 'synthetic-token' };
  const file = await configFile({}, { experimental: { note: 'Native Auto review', accepted_at: '2026-11-10T00:00:00Z' } });
  assert.deepEqual((await loadConfig(file, environment)).experimental,
    { note: 'Native Auto review', acceptedAt: '2026-11-10T00:00:00Z' });
  for (const value of [false, [], { note: 'SYNTHETIC_PRIVATE\n' }, { secret: 'SYNTHETIC_PRIVATE' }]) {
    const invalid = await configFile({}, { experimental: value });
    await assert.rejects(loadConfig(invalid, environment), error => error.code === 'CONFIG_INVALID' && !error.message.includes('SYNTHETIC_PRIVATE'));
  }
});

test('an access token starts the existing mode', async () => {
  const config = await loadConfig(await configFile(), { ...KEY, HARNESSHUB_TOKEN: 'synthetic-token' });
  assert.equal(config.hub.mode, 'token');
  assert.equal(config.hub.token, 'synthetic-token');
  assert.equal(config.hub.credential, null);
});

test('an access token wins over a receiver credential', async () => {
  const config = await loadConfig(await configFile(), {
    ...KEY, HARNESSHUB_TOKEN: 'synthetic-token', HARNESSHUB_RECEIVER_CREDENTIAL: 'hhr_synthetic',
  });
  assert.equal(config.hub.mode, 'token');
  assert.equal(config.hub.credential, null);
});

test('only a receiver credential starts discovery mode', async () => {
  const config = await loadConfig(await configFile({ suggested_name: '  Fish  ' }), { ...KEY, HARNESSHUB_RECEIVER_CREDENTIAL: 'hhr_synthetic' });
  assert.equal(config.hub.mode, 'discovery');
  assert.equal(config.hub.token, null);
  assert.equal(config.hub.credential, 'hhr_synthetic');
  assert.equal(config.hub.credentialEnv, 'HARNESSHUB_RECEIVER_CREDENTIAL');
  assert.equal(config.hub.suggestedName, 'Fish');
});

test('the credential variable name is configurable', async () => {
  const config = await loadConfig(await configFile({ credential_env: 'MY_CREDENTIAL' }), { ...KEY, MY_CREDENTIAL: 'hhr_synthetic' });
  assert.equal(config.hub.mode, 'discovery');
});

test('neither credential is a credential problem (exit 3), not a configuration one', async () => {
  await assert.rejects(async () => loadConfig(await configFile(), { ...KEY }), error => error.code === 'AUTH_MISSING');
});

test('a broken file still reports CONFIG_INVALID without any credential', async () => {
  await assert.rejects(async () => loadConfig(await configFile({ credential_env: 'not a name' }), { ...KEY }),
    error => error.code === 'CONFIG_INVALID');
});

test('suggested_name is bounded', async () => {
  await assert.rejects(async () => loadConfig(await configFile({ suggested_name: 'x'.repeat(65) }), { ...KEY, HARNESSHUB_RECEIVER_CREDENTIAL: 'hhr_synthetic' }),
    error => error.code === 'CONFIG_INVALID');
});

test('a missing model key is reported as a credential problem, not a generic configuration error', async () => {
  const file = await configFile();
  const raw = JSON.parse(await readFile(file, 'utf8'));
  assert.throws(
    () => dshSection(raw, { HARNESSHUB_TOKEN: 'synthetic-token' }),
    error => error.code === 'AUTH_MISSING' && /DEEPSEEK_API_KEY/.test(error.message),
  );
  raw.native_follow = { home: '/tmp/synthetic-dsh-home', profile: 'web' };
  assert.doesNotThrow(() => dshSection(raw, { HARNESSHUB_TOKEN: 'synthetic-token' }));
  raw.native_follow = null;
  assert.doesNotThrow(() => dshSection(raw, { HARNESSHUB_TOKEN: 'synthetic-token', DEEPSEEK_API_KEY: 'sk-synthetic' }));
});

test('DSH native model and effort preserve value IDs, empty effort means provider default', async () => {
  const file = await configFile();
  const raw = JSON.parse(await readFile(file, 'utf8'));
  assert.equal((await loadConfig(file, { ...KEY, HARNESSHUB_TOKEN: 'synthetic-token' })).dsh.model, null);
  raw.dsh.model = JSON.stringify(['synthetic-provider', 'synthetic-model']);
  raw.dsh.reasoning_effort = '';
  await writeFile(file, JSON.stringify(raw));
  const loaded = await loadConfig(file, { ...KEY, HARNESSHUB_TOKEN: 'synthetic-token' });
  assert.equal(loaded.dsh.model, raw.dsh.model);
  assert.equal(loaded.dsh.reasoningEffort, '');
  raw.dsh.model = null;
  raw.dsh.reasoning_effort = null;
  await writeFile(file, JSON.stringify(raw));
  const inherited = await loadConfig(file, { ...KEY, HARNESSHUB_TOKEN: 'synthetic-token' });
  assert.equal(inherited.dsh.model, null);
  assert.equal(inherited.dsh.reasoningEffort, null);
});

for (const [field, values] of Object.entries({ model: ['', ' ', 2, {}, 'x'.repeat(513), 'SYNTHETIC_PRIVATE\n', '\ud800'],
  reasoning_effort: [false, {}, 'x'.repeat(129), 'SYNTHETIC_PRIVATE\n', '\ud800'] })) {
  for (const [index, value] of values.entries()) test(`DSH rejects malformed ${field} value ${index} without reflecting it`, async () => {
    const file = await configFile();
    const raw = JSON.parse(await readFile(file, 'utf8'));
    raw.dsh[field] = value;
    await writeFile(file, JSON.stringify(raw));
    await assert.rejects(loadConfig(file, { ...KEY, HARNESSHUB_TOKEN: 'synthetic-token' }), error =>
      error.code === 'CONFIG_INVALID' && !error.message.includes('SYNTHETIC_PRIVATE'));
  });
}


test('DSH loads per-model prices independently from allowed model choices and rejects malformed prices', async () => {
  const file = await configFile();
  const raw = JSON.parse(await readFile(file, 'utf8'));
  const price = { model_id: '["synthetic-provider","synthetic-model"]', currency: 'CNY', input_per_million: '1.250000', output_per_million: '2', cache_read_per_million: '0', cache_write_per_million: null };
  raw.prices = [price];
  await writeFile(file, JSON.stringify(raw));
  const config = await loadConfig(file, { ...KEY, HARNESSHUB_TOKEN: 'synthetic-token' });
  assert.deepEqual(config.models, []);
  assert.deepEqual(config.prices, [{ ...price, input_per_million: '1.25' }]);
  raw.prices[0].currency = 'synthetic-private';
  await writeFile(file, JSON.stringify(raw));
  await assert.rejects(loadConfig(file, { ...KEY, HARNESSHUB_TOKEN: 'synthetic-token' }), error => error.code === 'CONFIG_INVALID' && !error.message.includes('synthetic-private'));
});

test('quota balance endpoint is HTTPS except loopback, bounded and never carries credentials', async () => {
  const file = await configFile();
  const raw = JSON.parse(await readFile(file, 'utf8'));
  const load = () => loadConfig(file, { ...KEY, HARNESSHUB_TOKEN: 'synthetic-token' });
  assert.deepEqual((await load()).quotas, { enabled: true, balanceUrl: 'https://api.deepseek.com/user/balance', staleAfterSeconds: 900 });
  raw.quotas = { enabled: false, balance_url: 'http://127.0.0.1:9000/user/balance', stale_after_seconds: 60 };
  await writeFile(file, JSON.stringify(raw));
  const local = await load();
  assert.equal(local.quotas.enabled, false);
  assert.equal(local.quotas.balanceUrl, 'http://127.0.0.1:9000/user/balance');
  assert.equal(local.quotas.staleAfterSeconds, 60);
  for (const quotas of [
    { balance_url: 'http://example.invalid/user/balance' },
    { balance_url: 'https://user:secret@example.invalid/user/balance' },
    { balance_url: 'https://example.invalid/user/balance?key=1' },
    { balance_url: 'not a url' },
    { stale_after_seconds: 59 }, { stale_after_seconds: 86401 }, { stale_after_seconds: 1.5 },
    { enabled: 'yes' },
  ]) {
    raw.quotas = quotas;
    await writeFile(file, JSON.stringify(raw));
    await assert.rejects(load, { code: 'CONFIG_INVALID' });
  }
});

test('attachment_read_roots reaches the DSH runtime and relative roots are refused', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'dsh-roots-'));
  const file = await configFile({}, { attachment_read_roots: [path.join(dir, 'extra')] });
  assert.deepEqual((await loadConfig(file, { ...KEY, HARNESSHUB_TOKEN: 't' })).dsh.attachmentReadRoots, [path.join(dir, 'extra')]);
  const bad = await configFile({}, { attachment_read_roots: ['relative/root'] });
  await assert.rejects(loadConfig(bad, { ...KEY, HARNESSHUB_TOKEN: 't' }), { code: 'CONFIG_INVALID' });
});
