import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import {
  isLoopbackHostname,
  parseServerSettings,
  readCliArgument,
  resolveCliLanguage,
  resolveDataDirectory,
  resolveDecisionSecretKeyPath,
  resolveKeyVaultSecretKeyPath,
} from '../src/config/server-settings.mjs';

test('readCliArgument extracts values and rejects missing flag arguments', () => {
  assert.equal(readCliArgument(['--urls', 'http://127.0.0.1:5617'], '--urls'), 'http://127.0.0.1:5617');
  assert.equal(readCliArgument(['--help'], '--urls'), null);
  assert.throws(() => readCliArgument(['--urls'], '--urls'), /A value is required/);
  assert.throws(() => readCliArgument(['--urls', '--data-dir', '/tmp/data'], '--urls'), /A value is required/);
});

test('resolveCliLanguage strips --lang flag forms and honors explicit/env priority', () => {
  const spaceForm = resolveCliLanguage(['--lang', 'zh-CN', '--help'], { LANG: 'en_US.UTF-8' });
  assert.equal(spaceForm.language, 'zh-CN');
  assert.deepEqual(spaceForm.remainingArgs, ['--help']);

  const equalsForm = resolveCliLanguage(['--lang=en', '--data-dir', '/tmp/d'], { HARNESSHUB_LANG: 'zh-CN' });
  assert.equal(equalsForm.language, 'en');
  assert.deepEqual(equalsForm.remainingArgs, ['--data-dir', '/tmp/d']);

  const autoFallback = resolveCliLanguage(['--lang=auto', '--help'], { HARNESSHUB_LANG: 'zh-Hans' });
  assert.equal(autoFallback.language, 'zh-CN');
  assert.deepEqual(autoFallback.remainingArgs, ['--help']);
});

test('resolveDataDirectory matches Windows and Linux Hub defaults', () => {
  assert.equal(
    resolveDataDirectory('/tmp/custom-hub', { platform: 'linux', env: {} }),
    path.resolve('/tmp/custom-hub'),
  );
  assert.equal(
    resolveDataDirectory(null, { platform: 'linux', env: { XDG_DATA_HOME: '/opt/xdg' } }),
    path.join('/opt/xdg', 'HarnessHub'),
  );
  assert.equal(
    resolveDataDirectory(null, { platform: 'linux', env: { HOME: '/home/tester' } }),
    path.join('/home/tester', '.local', 'share', 'HarnessHub'),
  );
  assert.equal(
    resolveDataDirectory(null, { platform: 'win32', env: { LOCALAPPDATA: 'C:\\Users\\Exia\\AppData\\Local' } }),
    path.join('C:\\Users\\Exia\\AppData\\Local', 'HarnessHub'),
  );
});

test('parseServerSettings validates listener URLs, loopback rule, hosts, and worker flag', () => {
  const defaults = parseServerSettings([], { platform: 'linux', env: { HOME: '/home/tester' } });
  assert.equal(defaults.serverUrl, 'http://127.0.0.1:5617');
  assert.equal(defaults.hasExplicitDataDirectory, false);
  assert.equal(defaults.isWorker, false);
  assert.deepEqual(defaults.allowedHosts, ['127.0.0.1', 'localhost', '[::1]']);

  const worker = parseServerSettings(
    ['--urls', 'http://127.0.0.2:6001/', '--data-dir', '/tmp/tenant-a', '--tenant-worker', '--allowed-hosts', 'localhost;127.0.0.2;LOCALHOST'],
    { platform: 'linux', env: {} },
  );
  assert.equal(worker.serverUrl, 'http://127.0.0.2:6001');
  assert.equal(worker.hasExplicitDataDirectory, true);
  assert.equal(worker.isWorker, true);
  assert.deepEqual(worker.allowedHosts, ['localhost', '127.0.0.2']);

  assert.equal(isLoopbackHostname(new URL('http://127.0.0.99:5000')), true);
  assert.equal(isLoopbackHostname(new URL('http://[::1]:5000')), true);
  assert.equal(isLoopbackHostname(new URL('http://192.168.1.50:5000')), false);

  assert.throws(
    () => parseServerSettings(['--urls', 'http://192.168.1.50:5617'], { env: {} }),
    /Non-loopback listeners require HTTPS/,
  );
  assert.throws(
    () => parseServerSettings(['--urls', 'http://127.0.0.1:5617/subpath'], { env: {} }),
    /absolute HTTP\(S\) listener URL/,
  );
  assert.throws(
    () => parseServerSettings(['--urls', 'ws://127.0.0.1:5617'], { env: {} }),
    /absolute HTTP\(S\) listener URL/,
  );

  const httpsRemote = parseServerSettings(['--urls', 'https://hub.example.test:8443'], { env: {} });
  assert.equal(httpsRemote.serverUrl, 'https://hub.example.test:8443');
});

test('secret key paths default outside tenant data dir and forbid overlap', () => {
  const tenantDir = path.resolve('/tmp/hub-tenants/tenant-01');
  const decisionPath = resolveDecisionSecretKeyPath(tenantDir, null, 'linux');
  const kvPath = resolveKeyVaultSecretKeyPath(tenantDir, null, null, 'linux');

  assert.equal(decisionPath, path.resolve('/tmp/hub-tenants/harnesshub-decision-keys/tenant-01.key'));
  assert.equal(kvPath, path.resolve('/tmp/hub-tenants/harnesshub-key-vault-keys/tenant-01.key'));

  assert.throws(
    () => resolveDecisionSecretKeyPath(tenantDir, path.join(tenantDir, 'decision.key'), 'linux'),
    /outside the tenant data directory/,
  );
  assert.throws(
    () => resolveKeyVaultSecretKeyPath(tenantDir, path.join(tenantDir, 'kv.key'), null, 'linux'),
    /outside the tenant data directory/,
  );
  assert.throws(
    () => resolveKeyVaultSecretKeyPath(tenantDir, path.resolve('/tmp/hub-tenants/harnesshub-decision-keys/kv.key'), null, 'linux'),
    /separate from Decision credential keys/,
  );

  const sharedKey = path.resolve('/tmp/shared-keys/secret.key');
  assert.throws(
    () => resolveKeyVaultSecretKeyPath(tenantDir, sharedKey, sharedKey, 'linux'),
    /must not share a file/,
  );
});
