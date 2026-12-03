import test from 'node:test';
import assert from 'node:assert/strict';
import { appendFile, chmod, lstat, mkdir, mkdtemp, readFile, readdir, rename, rm, symlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { readProgramProxy, setProgramProxy, programTransferEnv, trackTransferProgress } from '../program-transfer.mjs';

async function fixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-program-transfer-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  return { root, state: path.join(root, 'state'), cache: path.join(root, 'cache') };
}

const invalid = error => error?.code === 'INVALID_ARGUMENT' && error?.status === 400;

test('default inherits a clone of the environment and masks inherited authentication', async t => {
  const f = await fixture(t);
  const placeholder = 'fixture-auth-value';
  const inherited = {
    PATH: 'fixture-path', HTTPS_PROXY: `https://synthetic:${placeholder}@proxy.example:8443`,
    NO_PROXY: 'localhost,127.0.0.1', npm_config_registry: 'https://registry.example',
  };
  const view = await readProgramProxy(f.state, inherited);
  assert.deepEqual(view, { mode: 'inherit', url: 'https://***@proxy.example:8443', editable_url: null, no_proxy: inherited.NO_PROXY });
  assert.equal(JSON.stringify(view).includes(placeholder), false);
  const child = await programTransferEnv(f.state, inherited);
  assert.notEqual(child, inherited);
  assert.equal(child.HTTPS_PROXY === inherited.HTTPS_PROXY && child.NO_PROXY === inherited.NO_PROXY, true);
  child.PATH = 'another-child';
  assert.equal(inherited.PATH, 'fixture-path');
  await assert.rejects(lstat(f.state), { code: 'ENOENT' });
});

test('explicit, direct and inherit modes override only program child proxies with private persisted settings', async t => {
  const f = await fixture(t);
  const secret = 'fixture-auth-value';
  const url = `http://synthetic:${secret}@proxy.example:8080`;
  const original = { HTTP_PROXY: 'http://old.example:3128', https_proxy: 'http://old.example:3128',
    AlL_PrOxY: 'http://another.example', NPM_CONFIG_PROXY: 'http://old-npm.example', NO_PROXY: 'old.example',
    npm_config_no_proxy: 'old.example', PATH: 'unchanged', npm_config_registry: 'https://registry.example' };
  const before = { ...original };
  const saved = await setProgramProxy(f.state, { mode: 'proxy', url, no_proxy: 'localhost, [::1],*.example' }, original);
  assert.deepEqual(saved, { mode: 'proxy', url: 'http://***@proxy.example:8080', editable_url: null, no_proxy: 'localhost,[::1],*.example' });
  assert.deepEqual(await readProgramProxy(f.state, original), saved);
  assert.equal(JSON.stringify(saved).includes(secret), false);
  const filename = path.join(f.state, 'program-proxy.env');
  if (process.platform !== 'win32') assert.equal((await lstat(filename)).mode & 0o777, 0o600);
  assert.deepEqual(await readdir(f.state), ['program-proxy.env']);
  const child = await programTransferEnv(f.state, original);
  for (const key of ['HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'http_proxy', 'https_proxy', 'all_proxy', 'npm_config_proxy', 'npm_config_https_proxy']) {
    assert.equal(child[key] === url, true, `${key} is set only for the child`);
  }
  for (const key of ['NO_PROXY', 'no_proxy', 'npm_config_noproxy']) assert.equal(child[key], saved.no_proxy);
  assert.equal(Object.hasOwn(child, 'AlL_PrOxY'), false);
  assert.equal(Object.hasOwn(child, 'NPM_CONFIG_PROXY'), false);
  assert.equal(Object.hasOwn(child, 'npm_config_no_proxy'), false);
  assert.equal(child.PATH, original.PATH);
  assert.equal(child.npm_config_registry, original.npm_config_registry);
  assert.deepEqual(original, before);

  // Omit the URL to keep an existing private authenticated proxy while editing
  // its bypass list; a masked URL must not be submitted as a new password.
  const retained = await setProgramProxy(f.state, { mode: 'proxy', no_proxy: 'example.org' }, original);
  assert.equal(retained.editable_url, null);
  assert.equal((await programTransferEnv(f.state, original)).HTTPS_PROXY === url, true);
  assert.equal((await programTransferEnv(f.state, original)).NO_PROXY, 'example.org');

  assert.deepEqual(await setProgramProxy(f.state, { mode: 'direct' }, original), { mode: 'direct', url: null, editable_url: null, no_proxy: '*' });
  const direct = await programTransferEnv(f.state, original);
  assert.equal(Object.hasOwn(direct, 'HTTP_PROXY'), false);
  assert.equal(Object.hasOwn(direct, 'https_proxy'), false);
  assert.equal(Object.hasOwn(direct, 'AlL_PrOxY'), false);
  assert.equal(direct.NO_PROXY, '*');
  assert.equal(direct.npm_config_noproxy, '*');
  assert.equal(direct.npm_config_proxy, '');
  assert.equal(direct.npm_config_https_proxy, '');
  assert.equal((await readFile(filename, 'utf8')).includes(secret), false);
  assert.deepEqual(original, before);

  const publicAddress = 'socks5h://[::1]:1080';
  const publicView = await setProgramProxy(f.state, { mode: 'proxy', url: publicAddress }, original);
  assert.equal(publicView.editable_url, publicAddress);
  assert.equal(publicView.url, publicAddress);
  await setProgramProxy(f.state, { mode: 'inherit' }, original);
  assert.deepEqual(await programTransferEnv(f.state, original), original);
});

test('proxy validation rejects invalid protocols, URL fragments and controls without reflecting input', async t => {
  const f = await fixture(t);
  await assert.rejects(setProgramProxy(f.state, { mode: 'proxy' }), invalid);
  await assert.rejects(setProgramProxy(f.state, { mode: 'unexpected' }), invalid);
  for (const url of ['file:///tmp/example', 'ftp://proxy.example', 'http://', 'http://host:65536',
    'http://proxy.example/service', 'http://proxy.example/a/..', 'http://proxy.example?x=1', 'http://proxy.example#part',
    'http://proxy.example\nHEADER=bad', 'http://proxy.example\\path', 'socks5://host%2Fpath',
    'http://name:fixture-auth-value@proxy.example/path']) {
    await assert.rejects(setProgramProxy(f.state, { mode: 'proxy', url }), error => invalid(error) && !error.message.includes('fixture-auth-value'));
  }
  for (const no_proxy of ['localhost\nBAD=xyz', 'https://example.com', 'invalid entry', 42]) {
    await assert.rejects(setProgramProxy(f.state, { mode: 'proxy', url: 'https://proxy.example', no_proxy }), invalid);
  }
  await assert.rejects(lstat(f.state), { code: 'ENOENT' });
});

test('malformed private proxy configuration is not silently inherited and can be replaced', async t => {
  const f = await fixture(t);
  await mkdir(f.state);
  const file = path.join(f.state, 'program-proxy.env');
  await writeFile(file, 'PROGRAM_PROXY_MODE=proxy\nPROGRAM_PROXY_URL=invalid-fixture-auth-value\n', { mode: 0o600 });
  const readFailure = error => error?.code === 'PROGRAM_PROXY_READ_FAILED' && !error.message.includes('fixture-auth-value');
  await assert.rejects(readProgramProxy(f.state, {}), readFailure);
  await assert.rejects(programTransferEnv(f.state, {}), readFailure);
  const saved = await setProgramProxy(f.state, { mode: 'proxy', url: 'https://proxy.example:8443' }, {});
  assert.equal(saved.editable_url, 'https://proxy.example:8443');
  if (process.platform !== 'win32') {
    await chmod(file, 0o644);
    await assert.rejects(readProgramProxy(f.state, {}), readFailure);
    await setProgramProxy(f.state, { mode: 'direct' }, {});
    assert.equal((await lstat(file)).mode & 0o777, 0o600);
  }
});

async function waitUntil(predicate) {
  const deadline = Date.now() + 5000;
  while (!predicate()) {
    if (Date.now() > deadline) throw new Error('Expected synthetic progress sample was not reported');
    await sleep(5);
  }
}

test('progress measures only new cache content/tmp bytes and reports a nonnegative rate, not a made-up total', async t => {
  const f = await fixture(t);
  const root = path.join(f.cache, '_cacache');
  const content = path.join(root, 'content-v2', 'sha512');
  const temporary = path.join(root, 'tmp');
  await mkdir(content, { recursive: true });
  await mkdir(temporary);
  await mkdir(path.join(root, 'index-v5'));
  await writeFile(path.join(content, 'old-content'), Buffer.alloc(1024));
  const reports = [];
  const result = await trackTransferProgress(f.cache, {
    phase: 'staging', intervalMs: 15,
    onProgress: async progress => { reports.push(progress); await sleep(2); },
  }, async () => {
    await writeFile(path.join(temporary, 'partial'), Buffer.alloc(1536));
    await waitUntil(() => reports.some(progress => progress.bytes_received === 1536));
    await rename(path.join(temporary, 'partial'), path.join(content, 'downloaded'));
    await appendFile(path.join(content, 'downloaded'), Buffer.alloc(512));
    await writeFile(path.join(root, 'index-v5', 'ignored'), Buffer.alloc(8192));
    await writeFile(path.join(f.cache, 'ignored-log'), Buffer.alloc(8192));
    await waitUntil(() => reports.some(progress => progress.bytes_received === 2048));
    return 'transfer-result';
  });
  assert.equal(result, 'transfer-result');
  assert.equal(reports[0].bytes_received, 0);
  assert.equal(reports[0].bytes_per_second, null);
  assert.equal(reports.at(-1).bytes_received, 2048);
  assert.equal(reports.some(progress => Number.isFinite(progress.bytes_per_second) && progress.bytes_per_second > 0), true);
  assert.ok(reports.every((progress, index) => progress.metric === 'npm_cache_bytes' && progress.phase === 'staging' &&
    progress.total_bytes === null && Number.isFinite(Date.parse(progress.observed_at)) &&
    (progress.bytes_per_second === null || progress.bytes_per_second >= 0) &&
    (index === 0 || progress.bytes_received >= reports[index - 1].bytes_received)));
});

test('progress never walks directory links outside the cache', async t => {
  const f = await fixture(t);
  const external = path.join(f.root, 'outside');
  await mkdir(external);
  await writeFile(path.join(external, 'unrelated'), Buffer.alloc(4096));
  const root = path.join(f.cache, '_cacache');
  const content = path.join(root, 'content-v2');
  await mkdir(content, { recursive: true });
  try { await symlink(external, path.join(root, 'tmp'), process.platform === 'win32' ? 'junction' : 'dir'); }
  catch (error) {
    if (['EACCES', 'EPERM'].includes(error.code)) { t.skip('No local link creation privilege'); return; }
    throw error;
  }
  const reports = [];
  await trackTransferProgress(f.cache, { phase: 'download', onProgress: value => reports.push(value) }, async () => {
    await appendFile(path.join(external, 'unrelated'), Buffer.alloc(4096));
    await writeFile(path.join(content, 'real-data'), Buffer.alloc(256));
  });
  assert.equal(reports.at(-1).bytes_received, 256);
});

test('observer failures are harmless, sampling does not overlap, and no observer outlives a failed transfer', async t => {
  const f = await fixture(t);
  let calls = 0;
  let active = 0;
  let maxActive = 0;
  const failure = new Error('synthetic transfer failure');
  const options = { phase: 'download', intervalMs: 5, onProgress: async () => {
    calls++;
    active++;
    maxActive = Math.max(maxActive, active);
    await sleep(18);
    active--;
    throw new Error('synthetic observer failure');
  } };
  await assert.rejects(trackTransferProgress(f.cache, options, async () => {
    await waitUntil(() => calls >= 2);
    throw failure;
  }), error => error === failure);
  assert.ok(calls >= 3); // initial, in-flight and final samples
  assert.equal(active, 0);
  assert.equal(maxActive, 1);
  const count = calls;
  await sleep(30);
  assert.equal(calls, count);
  assert.equal(await trackTransferProgress(f.cache, options, async () => 'success'), 'success');
  assert.equal(active, 0);
});

test('a first custom proxy persists loopback bypass defaults while existing custom lists and old files are kept', async t => {
  const f = await fixture(t);
  const url = 'https://proxy.example:8443';
  const first = await setProgramProxy(f.state, { mode: 'proxy', url }, {});
  assert.equal(first.no_proxy, '127.0.0.1,localhost,::1');
  const file = path.join(f.state, 'program-proxy.env');
  assert.match(await readFile(file, 'utf8'), /^PROGRAM_NO_PROXY=127\.0\.0\.1,localhost,::1$/m);
  // Case variants in the parent environment are replaced for this child only.
  const child = await programTransferEnv(f.state, { NO_PROXY: 'old.example', no_proxy: 'old.example', PATH: 'unchanged' });
  assert.equal(child.NO_PROXY, '127.0.0.1,localhost,::1');
  assert.equal(child.no_proxy, '127.0.0.1,localhost,::1');
  assert.equal(child.npm_config_noproxy, '127.0.0.1,localhost,::1');

  const custom = await setProgramProxy(f.state, { mode: 'proxy', url, no_proxy: 'corp.internal,10.0.0.0' }, {});
  assert.equal(custom.no_proxy, 'corp.internal,10.0.0.0');
  const kept = await setProgramProxy(f.state, { mode: 'proxy', no_proxy: '' }, {});
  assert.equal(kept.no_proxy, 'corp.internal,10.0.0.0', 'an empty edit must not overwrite the stored list');

  // A file written before the default existed is not rewritten by reading it,
  // but the child environment still bypasses loopback.
  await writeFile(file, `PROGRAM_PROXY_MODE=proxy\nPROGRAM_PROXY_URL=${url}\nPROGRAM_NO_PROXY=\n`, { mode: 0o600 });
  assert.equal((await readProgramProxy(f.state, {})).no_proxy, '');
  assert.equal((await programTransferEnv(f.state, {})).NO_PROXY, '127.0.0.1,localhost,::1');
});
