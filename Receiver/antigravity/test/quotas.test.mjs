import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { antigravityQuotaSnapshot, readAntigravityQuotaSnapshot, supportsQuotaCommand } from '../src/quotas.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { hasAntigravityWindowsSignIn } from '../src/native/sign-in.mjs';
import { FakeAcpPeer } from './fake-peer.mjs';
import { normalizeQuotaSnapshot, QuotaSync } from '../../common/quota-sync.mjs';
import { msg, runWithLang } from '../../common/locale.mjs';

const NOW = '2026-11-12T15:00:00.000Z';
const envelope = (name, data) => ({ status: 'SUCCESS', num_turns: 0, command: { name, data } });
// Native agy 1.5.5 print-mode shape; all values below are synthetic.
const usage = () => envelope('usage', { description: 'not forwarded', groups: [
  { name: 'Gemini Models', description: 'not forwarded', buckets: [
    { id: 'gemini-weekly', name: 'not forwarded', window: 'weekly', remaining_fraction: 0.375, reset_time: '2026-11-19T15:00:00Z' },
    { id: 'gemini-5h', window: '5h', remaining_fraction: 0, reset_time: '2026-11-12T20:00:00Z' },
  ] },
  { name: 'Claude and GPT models', buckets: [
    { id: '3p-weekly', window: 'weekly', remaining_fraction: 1 },
    { id: '3p-5h', window: '5h', remaining_fraction: null },
  ] },
] });
const credits = (remaining_credits = 0) => envelope('credits', { remaining_credits, upgrade_uri: 'https://example.invalid/private' });

test('native groups/windows and AI credits map to contract meters without unrelated or private fields', () => {
  const input = { ...usage(), response: 'not forwarded', account: 'not forwarded', usage: { input_tokens: 123 } };
  const result = antigravityQuotaSnapshot(input, credits(), NOW);
  assert.deepEqual(result.meters.map(m => [m.label, m.remaining, m.window_seconds]), [
    [msg('Gemini · 本周', 'Gemini · Weekly'), '37.5', 604800], [msg('Gemini · 5 小时', 'Gemini · 5h'), '0', 18000],
    [msg('Claude/GPT · 本周', 'Claude/GPT · Weekly'), '100', 604800], [msg('Claude/GPT · 5 小时', 'Claude/GPT · 5h'), undefined, 18000],
    [msg('AI 积分', 'AI Credits'), '0', undefined],
  ]);
  const enResult = runWithLang('en', () => antigravityQuotaSnapshot(input, credits(), NOW));
  assert.deepEqual(enResult.meters.map(m => m.label), ['Gemini · Weekly', 'Gemini · 5h', 'Claude/GPT · Weekly', 'Claude/GPT · 5h', 'AI Credits']);
  assert.equal(result.meters[0].resets_at, '2026-11-19T15:00:00.000Z');
  assert.equal(result.meters[0].kind, 'period');
  assert.equal(result.meters[1].kind, 'window');
  assert.deepEqual(normalizeQuotaSnapshot(result), result);
  assert.ok(result.meters.every(m => m.quality === 'reported'));
  assert.equal(/not forwarded|private|response|account|upgrade_uri|input_tokens/.test(JSON.stringify(result)), false);
  assert.equal(result.meters[3].remaining, undefined, 'unknown must not become zero');
  const reordered = usage();
  reordered.command.data.groups.reverse();
  assert.equal(antigravityQuotaSnapshot(reordered, undefined, NOW).meters[2].id, result.meters[0].id);
});

test('unknown groups are anonymous, disabled buckets are omitted, IDs are stable and output is bounded', () => {
  const buckets = Array.from({ length: 20 }, (_, i) => ({ id: `future-${i}`, window: 'weekly', remaining_fraction: 0.5 }));
  buckets.unshift({ id: 'disabled', window: 'weekly', disabled: true, remaining_fraction: 0 });
  const result = antigravityQuotaSnapshot(envelope('usage', { groups: [{ name: 'private@example.invalid', buckets }] }), credits('12.125'), NOW);
  assert.equal(result.meters.length, 16);
  assert.equal(result.meters.at(-1).remaining, '12.125');
  assert.ok(result.meters.slice(0, -1).every(m => m.label === msg('模型额度 · 本周', 'Model quota · Weekly')));
  assert.equal(JSON.stringify(result).includes('private'), false);
  assert.deepEqual(normalizeQuotaSnapshot(result), result);
  assert.equal(antigravityQuotaSnapshot(envelope('usage', { groups: [] }), undefined, NOW).meters.length, 0);
});

test('invalid/changed schemas and model-produced replies never become quota snapshots', () => {
  for (const fraction of [-0.1, 1.1, '0.5', false, NaN, Infinity]) {
    const input = usage();
    input.command.data.groups[0].buckets[0].remaining_fraction = fraction;
    assert.throws(() => antigravityQuotaSnapshot(input), { code: 'unavailable' });
  }
  for (const input of [null, {}, { ...usage(), status: 'ERROR' }, { ...usage(), num_turns: 1 },
    { ...usage(), num_turns: undefined }, envelope('other', { groups: [] }), envelope('usage', {}),
    envelope('usage', { groups: [{ buckets: null }] }), envelope('usage', { groups: [], stale: true }),
    envelope('usage', { groups: [], error: 'private raw error' }),
  ]) assert.throws(() => antigravityQuotaSnapshot(input), { message: 'QUOTA_REFRESH_FAILED' });
  const duplicate = usage();
  duplicate.command.data.groups[0].buckets.push({ ...duplicate.command.data.groups[0].buckets[0] });
  assert.throws(() => antigravityQuotaSnapshot(duplicate), { code: 'unavailable' });
  const badTime = usage();
  badTime.command.data.groups[0].buckets[0].reset_time = 'tomorrow';
  assert.throws(() => antigravityQuotaSnapshot(badTime), { code: 'unavailable' });
  const badWindow = usage();
  badWindow.command.data.groups[0].buckets[0].window = ['weekly'];
  assert.throws(() => antigravityQuotaSnapshot(badWindow), { code: 'unavailable' });
  assert.throws(() => antigravityQuotaSnapshot(envelope('usage', { groups: [{ buckets: [{ id: 'future', window: 'monthly' }] }] })),
    { code: 'unsupported' });
  assert.throws(() => antigravityQuotaSnapshot(usage(), credits('not a number')), { code: 'unavailable' });
});

async function profile(t) {
  const home = await mkdtemp(path.join(os.tmpdir(), 'agy-quota-test-'));
  t.after(() => rm(home, { recursive: true, force: true }));
  const authDir = path.join(home, '.gemini', 'antigravity-cli');
  await mkdir(authDir, { recursive: true });
  await writeFile(path.join(authDir, 'antigravity-oauth-token'), 'synthetic-not-a-real-token', { mode: 0o600 });
  return home;
}

test('Windows Antigravity sign-in requires the credential target in the result, not in the command heading', async () => {
  const run = stdout => async (executable, args) => {
    assert.equal(path.win32.basename(executable).toLowerCase(), 'cmdkey.exe');
    assert.deepEqual(args, ['/list:gemini:antigravity']);
    return { stdout };
  };
  const heading = 'Currently stored credentials for gemini:antigravity:\r\n\r\n';
  assert.equal(await hasAntigravityWindowsSignIn({ platform: 'win32', run: run(heading + '* NONE *\r\n') }), false);
  assert.equal(await hasAntigravityWindowsSignIn({ platform: 'win32', run: run(heading + '    Target: gemini:antigravity-old\r\n') }), false);
  assert.equal(await hasAntigravityWindowsSignIn({ platform: 'win32', run: run(heading + '    Target: gemini:antigravity\r\n') }), true);
  assert.equal(await hasAntigravityWindowsSignIn({ platform: 'win32', run: run('    目标：gemini:antigravity\r\n') }), true);
  assert.equal(await hasAntigravityWindowsSignIn({ platform: 'linux', run: () => assert.fail('Windows only') }), false);
});

test('quota command is gated before execution for old versions, missing login, and API keys', async t => {
  for (const version of ['1.1.10', '1.0.99', '0.99.99', '', undefined, '1.5.5-preview', 'invalid']) assert.equal(supportsQuotaCommand(version), false);
  for (const version of ['1.1.11', '1.5.5', '2.0.0']) assert.equal(supportsQuotaCommand(version), true);
  const run = () => assert.fail('must not launch CLI or login flow');
  const home = await profile(t);
  await assert.rejects(readAntigravityQuotaSnapshot({ home, version: '1.1.10' }, run), { code: 'unsupported' });
  await assert.rejects(readAntigravityQuotaSnapshot({ home: path.join(home, 'missing'), version: '1.5.5' }, run), { code: 'unauthorized' });
  assert.equal(await readAntigravityQuotaSnapshot({ home, apiKey: 'synthetic-api-key', version: '1.5.5' }, run), null);
});

test('readQuotaSnapshot runs only the two fixed commands in the dedicated home with sanitized environment', async t => {
  const home = await profile(t);
  const calls = [];
  let ended = 0;
  const run = (executable, args, options, done) => {
    calls.push({ executable, args, options });
    queueMicrotask(() => done(null, JSON.stringify(args[1] === '/usage' ? usage() : credits()), ''));
    return { stdin: { end() { ended++; } } };
  };
  const runtime = new NativeRuntime({ home, workspace: home, executable: '/synthetic/agy', peer: new FakeAcpPeer(),
    quotaExecFile: run, scrubEnv: ['PATH'] });
  t.after(() => runtime.stop());
  await runtime.start();
  const snapshot = await runtime.readQuotaSnapshot();
  assert.equal(snapshot.meters.length, 5);
  assert.equal(ended, 2);
  assert.deepEqual(calls.map(call => call.args.slice(0, 4)), [['--print', '/usage', '--output-format', 'json'], ['--print', '/credits', '--output-format', 'json']]);
  for (const call of calls) {
    assert.equal(call.executable, '/synthetic/agy');
    assert.equal(call.options.cwd, home);
    assert.equal(call.options.env.HOME, home);
    for (const key of ['GEMINI_API_KEY', 'GOOGLE_API_KEY', 'PATH', 'ANTIGRAVITY_GEMINI_DIR',
      'ANTIGRAVITY_APP_DATA_DIR', 'ANTIGRAVITY_CONFIG_REL_DIR', 'AGY_ACCOUNT']) assert.equal(Object.hasOwn(call.options.env, key), false);
    assert.equal(call.options.timeout, 30_000);
    assert.equal(call.options.maxBuffer, 1024 * 1024);
    assert.equal(call.options.killSignal, 'SIGKILL');
    assert.equal(call.args.includes('synthetic-not-a-real-token'), false);
    assert.equal(call.options.signal, runtime.quotaAbort.signal);
    assert.deepEqual(call.args, ['--print', call.args[1], '--output-format', 'json', '--log-file', os.devNull],
      'ACP-only flags must not be passed to the root print command');
  }
  runtime.beginShutdown();
  assert.equal(calls[0].options.signal.aborted, true);
  await assert.rejects(runtime.readQuotaSnapshot(), { code: 'unavailable' });
});

test('bounded subprocess output is parsed; malformed output, timeout and cancellation carry no raw text', async t => {
  const home = await profile(t);
  const file = path.join(home, 'synthetic-cli.mjs');
  await writeFile(file, `
    if (process.env.FIXTURE_MODE === 'wait') setTimeout(() => {}, 10000);
    else if (process.env.FIXTURE_MODE === 'large') process.stdout.write('x'.repeat(2 * 1024 * 1024));
    else if (process.env.FIXTURE_MODE === 'bad') process.stdout.write('private raw output');
    else console.log(JSON.stringify(process.argv[3] === '/usage' ? ${JSON.stringify(usage())} : ${JSON.stringify(credits())}));
  `);
  const options = { home, version: '1.5.5' };
  const run = mode => (_executable, args, settings, done) => execFile(process.execPath, [file, ...args],
    { ...settings, env: { ...settings.env, FIXTURE_MODE: mode }, ...(mode === 'wait' ? { timeout: 60 } : {}) }, done);
  assert.equal((await readAntigravityQuotaSnapshot(options, run('ok'))).meters.length, 5);
  for (const mode of ['bad', 'wait', 'large']) await assert.rejects(readAntigravityQuotaSnapshot(options, run(mode)),
    { message: 'QUOTA_REFRESH_FAILED', code: 'unavailable' });
  const controller = new AbortController();
  const pending = readAntigravityQuotaSnapshot({ ...options, signal: controller.signal }, run('wait'));
  controller.abort();
  await assert.rejects(pending, { message: 'QUOTA_REFRESH_FAILED', code: 'unavailable' });
});

test('native auth, throttling and unsupported errors are reduced to quota codes', async t => {
  const home = await profile(t);
  for (const [stderr, expected] of [['403 Forbidden private-account', 'unauthorized'], ['not logged in private-account', 'unauthorized'],
    ['429 Too many requests private-account', 'rate_limited'], ['unknown flag private-account', 'unsupported'], ['other private-account', 'unavailable']]) {
    const run = (_exe, _args, _options, done) => {
      queueMicrotask(() => done(new Error('secret native error'), '', stderr));
      return { stdin: { end() {} } };
    };
    await assert.rejects(readAntigravityQuotaSnapshot({ home, version: '1.5.5' }, run), { code: expected, message: 'QUOTA_REFRESH_FAILED' });
  }
});

test('QuotaSync publishes the native snapshot, preserves it on failure and clears API-key snapshots', async t => {
  const home = await profile(t);
  let failingCommand = null;
  const run = (_exe, args, _options, done) => {
    const fail = args[1] === failingCommand;
    queueMicrotask(() => done(fail ? new Error('private raw error') : null, fail ? '' : JSON.stringify(args[1] === '/usage' ? usage() : credits()), ''));
    return { stdin: { end() {} } };
  };
  const runtime = new NativeRuntime({ home, workspace: home, peer: new FakeAcpPeer(), quotaExecFile: run });
  t.after(() => runtime.stop());
  await runtime.start();
  let now = Date.now();
  const sync = new QuotaSync({ now: () => now });
  const id = '00000000-0000-4000-8000-000000000001';
  sync.configure(true, id, id);
  const requests = [];
  const settings = { renew: async () => true, refresh: () => runtime.readQuotaSnapshot(), hub: {
    post: async (url, body) => {
      assert.equal(url, '/api/v1/receiver-quotas/sync');
      requests.push(structuredClone(body));
      return { connector_id: id, accepted_observed_at: body.snapshot?.observed_at ?? null };
    },
  } };
  await sync.sync(settings);
  assert.equal(requests[0].snapshot.meters.length, 5);
  now += 30_001;
  failingCommand = '/credits';
  sync.changed();
  await sync.sync(settings);
  assert.deepEqual(requests[1].snapshot.meters, requests[0].snapshot.meters);
  assert.equal(requests[1].snapshot.observed_at, requests[0].snapshot.observed_at);
  assert.equal(requests[1].snapshot.error.code, 'unavailable');
  now += 30_001;
  runtime.options.apiKey = 'synthetic-api-key';
  sync.changed();
  await sync.sync(settings);
  assert.equal(requests[2].snapshot, null);
});
