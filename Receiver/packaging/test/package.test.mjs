import test, { after } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { runNpm } from '../run.mjs';
import { isRuntimeFile, selectRuntimeFiles } from '../files.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const RECEIVER = path.resolve(HERE, '..', '..');
const PACK = path.join(RECEIVER, 'packaging', 'pack.mjs');
const ENTRY = 'scripts/receiver-cli.mjs';

const cleanEnv = { ...process.env };
delete cleanEnv.NODE_OPTIONS;

const temporary = mkdtempSync(path.join(tmpdir(), 'receiver-pack-'));
after(() => rmSync(temporary, { recursive: true, force: true }));

const packed = execFileSync(process.execPath, [PACK, '--json'], { cwd: RECEIVER, encoding: 'utf8', env: cleanEnv });
const manifest = JSON.parse(packed);
const entries = new Set(manifest.files);

function installInto(prefix) {
  mkdirSync(prefix, { recursive: true });
  runNpm(['install', '--prefix', prefix, '--no-audit', '--no-fund', '--ignore-scripts', manifest.tarball], { cwd: temporary, env: cleanEnv });
  const installed = path.join(prefix, 'node_modules', '@codeparty', 'receiver');
  assert.ok(existsSync(path.join(installed, 'package.json')), 'installed package.json is missing');
  return installed;
}

function writePackage(root, name, version, extra = {}) {
  const directory = path.join(root, 'node_modules', ...name.split('/'));
  mkdirSync(directory, { recursive: true });
  writeFileSync(path.join(directory, 'package.json'), JSON.stringify({ name, version, ...extra }));
  return directory;
}

function probe(installed, cwd) {
  const script = [
    "import { pathToFileURL } from 'node:url';",
    "import path from 'node:path';",
    "const root = pathToFileURL(path.join(process.argv[2], path.sep));",
    "const browser = await import(new URL('common/browser-preview.mjs', root));",
    "const sdk = await import(new URL('claude-code/src/sdk-package.mjs', root));",
    "console.log(JSON.stringify({",
    "  browser: browser.browserPreviewStatus(),",
    "  claude: sdk.claudeSdkStatus({ platform: 'linux', arch: 'x64', glibc: true }),",
    "}));",
  ].join('\n');
  const file = path.join(temporary, `probe-${Math.random().toString(36).slice(2)}.mjs`);
  writeFileSync(file, script);
  const output = execFileSync(process.execPath, [file, installed], {
    cwd,
    encoding: 'utf8',
    env: { ...cleanEnv, HOME: path.join(temporary, 'home'), USERPROFILE: path.join(temporary, 'home'), XDG_CONFIG_HOME: '', XDG_DATA_HOME: '' },
  });
  return JSON.parse(output);
}

const samePrefix = path.join(temporary, 'prefix-shared');
const otherPrefix = path.join(temporary, 'prefix-other');
const installed = installInto(samePrefix);
const installedOther = installInto(otherPrefix);

test('tarball keeps the runtime layout and drops non-runtime content', () => {
  for (const required of [
    'package.json', 'README.md', 'README.en.md', 'LICENSE',
    'common/connector.mjs', 'common/browser-preview.mjs', 'common/program-install.mjs',
    'antigravity/managed-install.mjs', 'antigravity/service.conf',
    'codex-app-server/service.conf', 'codex-app-server/src/connector-cli.mjs',
    'dsh-acp/service.conf', 'dsh-acp/src/connector-cli.mjs',
    'claude-code/service.conf', 'claude-code/src/connector-cli.mjs',
    'claude-code/package-lock.json', 'common/browser-preview/package-lock.json',
    'ui/server.mjs', 'ui/dist/index.html',
  ]) assert.ok(entries.has(required), `missing ${required}`);

  for (const entry of entries) {
    assert.ok(!/(^|\/)(test|e2e|node_modules)\//.test(entry), `unexpected test/e2e/node_modules entry: ${entry}`);
    assert.ok(!entry.startsWith('ui/app/'), `frontend source leaked: ${entry}`);
    assert.ok(!['AGENTS.md', 'package-lock.json', 'docs/'].some(prefix => entry === prefix || entry.startsWith(`${prefix}/`)), `non-runtime entry leaked: ${entry}`);
    assert.ok(!/(^|\/)config\.json$/.test(entry), `instance config leaked: ${entry}`);
    assert.ok(!entry.startsWith('packaging/'), `packaging output leaked: ${entry}`);
  }
  assert.equal(manifest.cliEntry.packaged, entries.has(ENTRY));
  assert.equal(manifest.publishable, false);
  assert.ok(manifest.size < 5 * 1024 * 1024, `tarball unexpectedly large: ${manifest.size}`);
});

test('the positive allowlist rejects local secrets and extra files by construction', () => {
  const tracked = [
    'README.md',
    'common/connector.mjs',
    'common/token.env',
    'common/secrets.env',
    'common/proxy.env',
    'common/config.backup.json',
    'scripts/service.sh',
    'scripts/secrets.env',
    'claude-code/src/harness.mjs',
    'claude-code/config.json',
    'claude-code/test/fixture.mjs',
    'ui/app/src/App.tsx',
    'ui/server.mjs',
  ];
  assert.deepEqual(selectRuntimeFiles(tracked), [
    'README.md',
    'claude-code/src/harness.mjs',
    'common/connector.mjs',
    'scripts/service.sh',
    'ui/server.mjs',
  ]);
  assert.equal(isRuntimeFile('common/token.env'), false);
  assert.equal(isRuntimeFile('common/config.backup.json'), false);
  assert.deepEqual(
    selectRuntimeFiles([], ['ui/dist/index.html', 'ui/dist/assets/app.js', 'ui/dist/assets/app.js.map', 'ui/dist/token.env']),
    ['ui/dist/assets/app.js', 'ui/dist/index.html'],
  );
});

test('files dropped into runtime directories by hand never enter the tarball', () => {
  const decoys = ['common/token.env', 'scripts/secrets.env', 'common/proxy.env', 'common/config.backup.json'];
  for (const relative of decoys) writeFileSync(path.join(RECEIVER, ...relative.split('/')), 'decoy');
  try {
    const output = execFileSync(process.execPath, [PACK, '--json'], { cwd: RECEIVER, encoding: 'utf8', env: cleanEnv });
    const fresh = JSON.parse(output);
    for (const relative of decoys) assert.ok(!fresh.files.includes(relative), `local file entered the tarball: ${relative}`);
    assert.ok(!fresh.files.some(file => /(?:token|secrets|proxy)\.env$/.test(file)));
  } finally {
    for (const relative of decoys) rmSync(path.join(RECEIVER, ...relative.split('/')), { force: true });
  }
});

test('a direct npm pack from the source tree is refused', () => {
  const target = path.join(temporary, 'direct-pack');
  mkdirSync(target, { recursive: true });
  assert.throws(
    () => runNpm(['pack', '--json', '--pack-destination', target], { cwd: RECEIVER, env: cleanEnv }),
    /packaging\/pack\.mjs|Refusing/,
  );
});

test('--release refuses a private package before it can be published', () => {
  const result = spawnSync(process.execPath, [PACK, '--release', '--json'], { cwd: RECEIVER, encoding: 'utf8', env: cleanEnv });
  assert.notEqual(result.status, 0);
  assert.match(result.stderr, /private/);
});

test('installing the tarball produces a standalone Receiver tree', () => {
  assert.equal(JSON.parse(readFileSync(path.join(installed, 'package.json'), 'utf8')).name, '@codeparty/receiver');
  assert.equal(JSON.parse(readFileSync(path.join(installed, 'package.json'), 'utf8')).bin['codeparty-receiver'], ENTRY);
  for (const file of ['common/connector.mjs', 'ui/server.mjs', 'ui/dist/index.html', 'claude-code/service.conf']) {
    assert.ok(existsSync(path.join(installed, file)), `installed package is missing ${file}`);
  }
  assert.ok(!existsSync(path.join(installed, 'ui', 'app')), 'frontend source must not be installed');
  // Every installed file must be a real copy inside the prefix, not a link back to the checkout.
  const stat = lstatSync(path.join(installed, 'common', 'connector.mjs'));
  assert.equal(stat.isSymbolicLink(), false);
  assert.ok(path.resolve(installed).startsWith(path.resolve(samePrefix)));
});

test('the installed console serves its page from an arbitrary working directory', async () => {
  const port = 5700 + Math.floor(Math.random() * 200);
  const home = path.join(temporary, 'console-home');
  mkdirSync(home, { recursive: true });
  const child = spawn(process.execPath, [path.join(installed, 'ui', 'server.mjs'), '--no-open', '--port', String(port)], {
    cwd: temporary,
    env: { ...cleanEnv, HOME: home, USERPROFILE: home, HUB_URL: 'http://127.0.0.1:5617' },
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  try {
    let body = '';
    for (let attempt = 0; attempt < 100; attempt += 1) {
      try {
        const response = await fetch(`http://127.0.0.1:${port}/`);
        if (response.ok) { body = await response.text(); break; }
      } catch { /* not listening yet */ }
      await new Promise(resolve => setTimeout(resolve, 100));
    }
    assert.match(body, /<!doctype html>/i, 'installed console did not serve its built page');
    assert.ok(body.includes('<div id="app"'), 'built page is missing its app mount');
  } finally {
    child.kill();
  }
});

test('the installed package resolves optional dependencies from the same npm prefix', () => {
  const playwright = writePackage(samePrefix, 'playwright-core', '1.65.1');
  writeFileSync(path.join(playwright, 'index.js'), '');
  writePackage(samePrefix, '@anthropic-ai/claude-agent-sdk', '0.3.319', { claudeCodeVersion: '2.1.0' });
  const native = writePackage(samePrefix, '@anthropic-ai/claude-agent-sdk-linux-x64', '0.3.319');
  writeFileSync(path.join(native, 'claude'), '#!/bin/sh\n');

  const status = probe(installed, temporary);
  assert.equal(status.browser.available, true);
  assert.equal(status.browser.installedVersion, '1.65.1');
  assert.equal(status.claude.available, true);
  assert.equal(status.claude.version, '0.3.319');
  assert.match(status.claude.nativeExecutable, /claude$/);
});

test('a different prefix is not mistaken for an installed optional dependency', () => {
  const status = probe(installedOther, temporary);
  assert.equal(status.browser.available, false);
  assert.equal(status.browser.code, 'PLAYWRIGHT_MISSING');
  assert.equal(status.claude.available, false);
  assert.equal(status.claude.code, 'SDK_MISSING');
  assert.match(status.claude.reason, /npm install -g/);
});

test('version mismatches are reported instead of being accepted', () => {
  const playwright = writePackage(samePrefix, 'playwright-core', '1.64.0');
  writeFileSync(path.join(playwright, 'index.js'), '');
  writePackage(samePrefix, '@anthropic-ai/claude-agent-sdk', '0.3.318', { claudeCodeVersion: '2.0.0' });
  const native = writePackage(samePrefix, '@anthropic-ai/claude-agent-sdk-linux-x64', '0.3.318');
  writeFileSync(path.join(native, 'claude'), '#!/bin/sh\n');

  const status = probe(installed, temporary);
  assert.equal(status.browser.available, false);
  assert.equal(status.browser.code, 'VERSION_MISMATCH');
  assert.equal(status.claude.available, false);
  assert.equal(status.claude.code, 'VERSION_MISMATCH');
  assert.match(status.claude.reason, /0\.3\.319/);
});

test('the console entry loads from a read-only program directory', { skip: process.platform === 'win32' }, () => {
  const makeReadOnly = root => {
    for (const entry of readdirSync(root, { withFileTypes: true })) {
      const target = path.join(root, entry.name);
      if (entry.isDirectory()) makeReadOnly(target);
      else chmodSync(target, 0o444);
    }
    chmodSync(root, 0o555);
  };
  makeReadOnly(installed);
  try {
    const status = probe(installed, temporary);
    assert.equal(typeof status.browser.available, 'boolean');
    assert.equal(typeof status.claude.available, 'boolean');
    assert.ok(existsSync(path.join(installed, 'ui', 'dist', 'index.html')));
  } finally {
    const makeWritable = root => {
      chmodSync(root, 0o755);
      for (const entry of readdirSync(root, { withFileTypes: true })) {
        const target = path.join(root, entry.name);
        if (entry.isDirectory()) makeWritable(target);
        else chmodSync(target, 0o644);
      }
    };
    makeWritable(installed);
  }
});

test('the CLI entry is smoke-tested once the runtime branch provides it', { skip: !existsSync(path.join(installed, ENTRY)) }, () => {
  const home = path.join(temporary, 'cli-home');
  mkdirSync(home, { recursive: true });
  const output = execFileSync(process.execPath, [path.join(installed, ENTRY), '--help'], {
    cwd: temporary,
    encoding: 'utf8',
    timeout: 15000,
    env: { ...cleanEnv, HOME: home, USERPROFILE: home, HARNESSHUB_LANG: 'en' },
  });
  assert.ok(output.trim().length > 0, 'CLI --help produced no output');
});
