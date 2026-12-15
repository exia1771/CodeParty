import test, { after } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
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

function globalRoot(prefix) {
  return process.platform === 'win32' ? path.join(prefix, 'node_modules') : path.join(prefix, 'lib', 'node_modules');
}

function globalBin(prefix) {
  return process.platform === 'win32' ? path.join(prefix, 'codeparty-receiver.cmd') : path.join(prefix, 'bin', 'codeparty-receiver');
}

function installGlobal(prefix) {
  mkdirSync(prefix, { recursive: true });
  runNpm(['install', '-g', '--prefix', prefix, '--no-audit', '--no-fund', '--ignore-scripts', manifest.tarball], { cwd: temporary, env: cleanEnv });
  const installed = path.join(globalRoot(prefix), '@codeparty', 'receiver');
  assert.ok(existsSync(path.join(installed, 'package.json')), 'globally installed package.json is missing');
  return installed;
}

// cmd.exe /s strips the outer quote pair, so wrap the complete line once and quote each token
// inside it. This is the form that survives paths with spaces and keeps arguments separate.
function windowsCommandLine(executable, args) {
  const quote = value => (/[\s"&|<>^]/.test(value) ? `"${value.replaceAll('"', '""')}"` : value);
  return `"${[quote(executable), ...args.map(quote)].join(' ')}"`;
}

function runGlobalBin(args, options = {}) {
  if (process.platform !== 'win32') return spawnSync(globalBin(samePrefix), args, { cwd: temporary, encoding: 'utf8', env: cleanEnv, ...options });
  return spawnSync(process.env.ComSpec || 'cmd.exe', ['/d', '/s', '/c', windowsCommandLine(globalBin(samePrefix), args)], {
    cwd: temporary, encoding: 'utf8', env: cleanEnv, windowsVerbatimArguments: true, ...options,
  });
}

function spawnGlobalBin(args, env) {
  if (process.platform !== 'win32') {
    return spawn(globalBin(samePrefix), args, { cwd: temporary, env, stdio: ['ignore', 'pipe', 'pipe'] });
  }
  return spawn(process.env.ComSpec || 'cmd.exe', ['/d', '/s', '/c', windowsCommandLine(globalBin(samePrefix), args)], {
    cwd: temporary, env, stdio: ['ignore', 'pipe', 'pipe'], windowsVerbatimArguments: true,
  });
}

function assertHelpText(result, label) {
  assert.equal(result.status, 0, `${label}: ${result.stderr}`);
  const text = `${result.stdout}\n${result.stderr}`;
  assert.match(text, /(?:usage|用法|--help|codeparty-receiver|commands?|命令)/i, `${label} printed no help text`);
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
const installed = installGlobal(samePrefix);
const installedOther = installGlobal(otherPrefix);
const globalBase = path.dirname(globalRoot(samePrefix));
const installedBin = globalBin(samePrefix);

test('tarball keeps the runtime layout and drops non-runtime content', () => {
  for (const required of [
    'package.json', 'README.md', 'LICENSE',
    'common/connector.mjs', 'common/browser-preview.mjs', 'common/program-install.mjs',
    'antigravity/managed-install.mjs', 'antigravity/service.conf',
    'codex-app-server/service.conf', 'codex-app-server/src/connector-cli.mjs', 'codex-app-server/managed-install.mjs',
    'dsh-acp/service.conf', 'dsh-acp/src/connector-cli.mjs',
    'claude-code/service.conf', 'claude-code/src/connector-cli.mjs',
    'minimax-code/service.conf', 'minimax-code/src/connector-cli.mjs', 'minimax-code/program-management.mjs',
    'claude-code/dependency-status.mjs',
    'claude-code/package-lock.json', 'common/browser-preview/package-lock.json',
    'ui/server.mjs', 'ui/dist/index.html', 'scripts/minimax-login-session.mjs',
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

test('installed package has the public npm scope and trusted-publishing repository metadata', () => {
  const pkg = JSON.parse(readFileSync(path.join(installed, 'package.json'), 'utf8'));
  assert.equal(pkg.name, '@codeparty/receiver');
  assert.notEqual(pkg.private, true);
  assert.equal(pkg.repository.url, 'git+https://github.com/exia1771/CodeParty.git');
  assert.equal(pkg.repository.directory, 'Receiver');
  assert.deepEqual(pkg.publishConfig, { access: 'public', registry: 'https://registry.npmjs.org/' });
});

test('npm displays only the dedicated Receiver introduction', () => {
  const introduction = readFileSync(path.join(RECEIVER, 'packaging', 'npm-README.md'), 'utf8');
  assert.ok(introduction.trim().length > 0);
  assert.equal(readFileSync(path.join(installed, 'README.md'), 'utf8'), introduction);
  assert.ok(!entries.has('README.en.md'), 'the repository guide was included in the npm package');
  assert.doesNotMatch(introduction, /github\.com/i);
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
    'skills/web-artifacts/SKILL.md',
    'skills/other/SKILL.md',
    'claude-code/src/harness.mjs',
    'minimax-code/src/harness.mjs',
    'minimax-code/config.json',
    'claude-code/config.json',
    'claude-code/test/fixture.mjs',
    'ui/app/src/App.tsx',
    'ui/server.mjs',
  ];
  assert.deepEqual(selectRuntimeFiles(tracked), [
    'README.md',
    'claude-code/src/harness.mjs',
    'common/connector.mjs',
    'minimax-code/src/harness.mjs',
    'scripts/service.sh',
    'skills/web-artifacts/SKILL.md',
    'ui/server.mjs',
  ]);
  assert.equal(isRuntimeFile('common/token.env'), false);
  assert.equal(isRuntimeFile('common/config.backup.json'), false);
  assert.equal(isRuntimeFile('skills/other/SKILL.md'), false);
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

test('--release requires a fresh build in the same run', () => {
  const result = spawnSync(process.execPath, [PACK, '--release', '--json'], { cwd: RECEIVER, encoding: 'utf8', env: cleanEnv });
  assert.notEqual(result.status, 0);
  assert.match(result.stderr, /build-ui/);
});

test('installing the tarball produces a standalone Receiver tree', () => {
  assert.equal(JSON.parse(readFileSync(path.join(installed, 'package.json'), 'utf8')).name, '@codeparty/receiver');
  assert.equal(JSON.parse(readFileSync(path.join(installed, 'package.json'), 'utf8')).bin['codeparty-receiver'], ENTRY);
  for (const file of ['common/connector.mjs', 'common/web-skill.mjs', 'skills/web-artifacts/SKILL.md',
    'ui/server.mjs', 'ui/dist/index.html', 'claude-code/service.conf']) {
    assert.ok(existsSync(path.join(installed, file)), `installed package is missing ${file}`);
  }
  const skillPath = execFileSync(process.execPath, ['--input-type=module', '-e',
    `import { WEB_SKILL_PATH } from ${JSON.stringify(pathToFileURL(path.join(installed, 'common', 'web-skill.mjs')).href)}; console.log(WEB_SKILL_PATH)`],
  { cwd: temporary, encoding: 'utf8', env: cleanEnv });
  assert.equal(path.resolve(skillPath.trim()), path.resolve(installed, 'skills', 'web-artifacts', 'SKILL.md'));
  assert.ok(!existsSync(path.join(installed, 'ui', 'app')), 'frontend source must not be installed');
  // Every installed file must be a real copy inside the prefix, not a link back to the checkout.
  const stat = lstatSync(path.join(installed, 'common', 'connector.mjs'));
  assert.equal(stat.isSymbolicLink(), false);
  assert.ok(path.resolve(installed).startsWith(path.resolve(samePrefix)));
});

test('npm install -g uses the real global prefix layout', () => {
  assert.equal(path.resolve(path.dirname(path.dirname(installed))), path.resolve(globalRoot(samePrefix)));
  // On Windows the global root itself is <prefix>/node_modules, so it is indistinguishable from
  // a local prefix; only POSIX has a separate lib/node_modules layout to reject.
  if (process.platform !== 'win32') {
    assert.ok(!existsSync(path.join(samePrefix, 'node_modules', '@codeparty', 'receiver')), 'package used a local install layout');
  }
  if (existsSync(path.join(installed, ENTRY))) assert.ok(existsSync(installedBin), 'npm did not create the global command shim');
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
  const playwright = writePackage(globalBase, 'playwright-core', '1.65.1');
  writeFileSync(path.join(playwright, 'index.js'), '');
  writePackage(globalBase, '@anthropic-ai/claude-agent-sdk', '0.3.319', { claudeCodeVersion: '2.1.0' });
  const native = writePackage(globalBase, '@anthropic-ai/claude-agent-sdk-linux-x64', '0.3.319');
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
  const playwright = writePackage(globalBase, 'playwright-core', '1.64.0');
  writeFileSync(path.join(playwright, 'index.js'), '');
  writePackage(globalBase, '@anthropic-ai/claude-agent-sdk', '0.3.318', { claudeCodeVersion: '2.0.0' });
  const native = writePackage(globalBase, '@anthropic-ai/claude-agent-sdk-linux-x64', '0.3.318');
  writeFileSync(path.join(native, 'claude'), '#!/bin/sh\n');

  const status = probe(installed, temporary);
  assert.equal(status.browser.available, false);
  assert.equal(status.browser.code, 'VERSION_MISMATCH');
  assert.equal(status.claude.available, false);
  assert.equal(status.claude.code, 'VERSION_MISMATCH');
  assert.match(status.claude.reason, /0\.3\.319/);
});

test('the console entry loads from a read-only program directory', { skip: process.platform === 'win32' }, () => {
  // Snapshot exact modes, remove only write bits for the read-only phase, then restore the
  // snapshot. Never flatten modes to 0444/0644: npm's bin target needs its executable bit.
  const modes = new Map();
  const snapshot = root => {
    const info = statSync(root);
    modes.set(root, info.mode & 0o7777);
    if (info.isDirectory()) {
      for (const entry of readdirSync(root, { withFileTypes: true })) snapshot(path.join(root, entry.name));
    }
  };
  snapshot(installed);
  try {
    for (const [target, mode] of modes) chmodSync(target, mode & ~0o222);
    const status = probe(installed, temporary);
    assert.equal(typeof status.browser.available, 'boolean');
    assert.equal(typeof status.claude.available, 'boolean');
    assert.ok(existsSync(path.join(installed, 'ui', 'dist', 'index.html')));
    if (existsSync(installedBin)) {
      const home = path.join(temporary, 'readonly-home');
      mkdirSync(home, { recursive: true });
      const result = runGlobalBin(['--help'], {
        timeout: 15000,
        env: { ...cleanEnv, HOME: home, USERPROFILE: home, HARNESSHUB_LANG: 'en' },
      });
      assertHelpText(result, 'CLI in a read-only package');
    }
  } finally {
    for (const [target, mode] of modes) chmodSync(target, mode);
  }
  for (const [target, mode] of modes) {
    assert.equal(statSync(target).mode & 0o7777, mode, `mode changed after read-only cycle: ${target}`);
  }
});

test('the npm-generated CLI entry runs from an arbitrary cwd', { skip: !existsSync(installedBin) }, () => {
  const home = path.join(temporary, 'cli-home');
  mkdirSync(home, { recursive: true });
  const result = runGlobalBin(['--help'], {
    timeout: 15000,
    env: { ...cleanEnv, HOME: home, USERPROFILE: home, HARNESSHUB_LANG: 'en' },
  });
  assertHelpText(result, 'CLI --help');
});

test('the npm-generated CLI starts the loopback console and serves static assets', { skip: !existsSync(installedBin) }, async () => {
  const home = path.join(temporary, 'up home');
  mkdirSync(home, { recursive: true });
  const child = spawnGlobalBin(['up', '--root', home, '--port', '0', '--no-open'], {
    ...cleanEnv, HOME: home, USERPROFILE: home, LOCALAPPDATA: home, APPDATA: home,
    HUB_URL: 'http://127.0.0.1:5617', HARNESSHUB_LANG: 'en',
  });
  let stdout = '';
  let stderr = '';
  let failure = '';
  child.stdout.setEncoding('utf8').on('data', chunk => { stdout += chunk; });
  child.stderr.setEncoding('utf8').on('data', chunk => { stderr += chunk; });
  child.once('error', error => { failure = error.message; });
  child.once('close', (code, signal) => { failure ||= signal ?? `exit code ${code}`; });

  try {
    let url;
    let page = '';
    const deadline = Date.now() + 15000;
    while (!failure && Date.now() < deadline) {
      url ??= /^Code Party Receiver console: (http:\/\/127\.0\.0\.1:\d+\/)/m.exec(stdout)?.[1];
      if (url) {
        try {
          const response = await fetch(url, { signal: AbortSignal.timeout(1000) });
          if (response.ok) { page = await response.text(); break; }
        } catch { /* retry within the startup deadline */ }
      }
      await new Promise(resolve => setTimeout(resolve, 100));
    }
    const diagnostics = [failure, stderr.trim()].filter(Boolean).join('\n');
    assert.match(page, /<!doctype html>/i, `CLI up did not serve the console${diagnostics ? `\n${diagnostics}` : ''}`);
    const asset = /(?:src|href)="(\/assets\/[^"]+\.(?:js|css))"/.exec(page)?.[1];
    assert.ok(asset, 'console page did not reference a built asset');
    const assetResponse = await fetch(new URL(asset, url));
    assert.equal(assetResponse.status, 200);
    assert.ok((await assetResponse.text()).length > 0);
  } finally {
    if (process.platform === 'win32') spawnSync('taskkill', ['/pid', String(child.pid), '/T', '/F'], { stdio: 'ignore' });
    else child.kill('SIGTERM');
  }
});
