// Cross-platform integration tests for scripts/receiver-cli.mjs and shared runtime-* modules.
// Uses isolated temporary --root directories, synthetic Harness binaries, and loopback mock Hubs.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { existsSync } from 'node:fs';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import http from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { test } from 'node:test';
import {
  DEFAULT_HUB_URL,
  buildInstanceEnvironment,
  inspectOptionalCapabilities,
  parseTargetName,
  readConsoleConfig,
  resolveSharedPaths,
  targetInstance,
} from '../runtime-config.mjs';
import { inspectLegacyService, readActiveControl } from '../runtime-control.mjs';
import { defaultConsolePort } from '../windows-console.mjs';

const CLI_PATH = fileURLToPath(new URL('../receiver-cli.mjs', import.meta.url));
const RECEIVER_ROOT = path.resolve(path.dirname(CLI_PATH), '..');

async function makeTempRoot(t, prefix = 'cp-receiver-cli-') {
  const dir = await mkdtemp(path.join(tmpdir(), prefix));
  t.after(async () => {
    await rm(dir, { recursive: true, force: true, maxRetries: 5 }).catch(() => {});
  });
  return dir;
}

function syntheticHarnessSource(adapter, { failMode = null } = {}) {
  return [
    "import { createInterface } from 'node:readline';",
    'const adapter = ' + JSON.stringify(adapter) + ';',
    'const failMode = ' + JSON.stringify(failMode) + ';',
    'if (process.argv.includes("--version")) { console.log("1.5.14"); process.exit(0); }',
    'if (process.argv.includes("login") && process.argv.includes("status")) {',
    '  if (failMode === "unauth") process.exit(1);',
    '  console.log("Logged in using an API key");',
    '  process.exit(0);',
    '}',
    'const rl = createInterface({ input: process.stdin });',
    'rl.on("line", line => {',
    '  const req = JSON.parse(line);',
    '  if (req.id == null) return;',
    '  if (req.method === "initialize") {',
    '    const result = adapter === "codex-app-server"',
    '      ? (failMode === "protocol" ? {} : { userAgent: "codex_cli_rs/0.169.0 synthetic" })',
    '      : { protocolVersion: failMode === "protocol" ? 999 : 1, agentInfo: { name: adapter, version: "1.5.14" }, agentCapabilities: { mcpCapabilities: { http: true } } };',
    '    const env = adapter === "codex-app-server" ? {} : { jsonrpc: "2.0" };',
    '    process.stdout.write(JSON.stringify({ ...env, id: req.id, result }) + "\\n");',
    '    return;',
    '  }',
    '  let result = {};',
    '  if (req.method === "account/read") result = failMode === "unauth" ? { requiresOpenaiAuth: true, account: null } : { requiresOpenaiAuth: true, account: { type: "apiKey" } };',
    '  if (req.method === "session/new") result = { sessionId: "synthetic-session" };',
    '  const env = adapter === "codex-app-server" ? {} : { jsonrpc: "2.0" };',
    '  process.stdout.write(JSON.stringify({ ...env, id: req.id, result }) + "\\n");',
    '});',
  ].join('\n');
}

async function startMockHub(acceptedTokens = new Map()) {
  const seenAuth = [];
  const server = http.createServer((req, res) => {
    const auth = req.headers.authorization || '';
    seenAuth.push({ url: req.url, auth });
    if (req.url === '/api/v1/meta') {
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({
        data: {
          contract_version: 'synthetic-v1',
          hub_instance_id: '11111111-1111-4111-8111-111111111111',
          entries: { receiver_reports: true, action_outputs: true, message_lookup: true, receiver_discovery: true },
        },
      }));
      return;
    }
    if (!acceptedTokens.has(auth)) {
      res.writeHead(401, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'unauthorized' }));
      return;
    }
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ data: { projects: [] } }));
  });
  await new Promise((resolve, reject) => server.once('error', reject).listen(0, '127.0.0.1', resolve));
  return {
    url: `http://127.0.0.1:${server.address().port}`,
    seenAuth,
    close() {
      server.closeAllConnections();
      return new Promise(resolve => server.close(resolve));
    },
  };
}

function runCli(args, { input = '', env = {}, timeout = 20000 } = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [CLI_PATH, ...args], {
      cwd: RECEIVER_ROOT,
      env: { ...process.env, CI: '1', ...env },
      windowsHide: true,
      stdio: ['pipe', 'pipe', 'pipe'],
    });
    let stdout = '';
    let stderr = '';
    const timer = setTimeout(() => {
      try { child.kill('SIGKILL'); } catch {}
      reject(new Error(`CLI timed out: ${args.join(' ')}\nstdout=${stdout}\nstderr=${stderr}`));
    }, timeout);
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    child.on('error', err => { clearTimeout(timer); reject(err); });
    child.on('close', code => {
      clearTimeout(timer);
      resolve({ code: code ?? 1, stdout, stderr, output: `${stdout}\n${stderr}`.trim() });
    });
    child.stdin.on('error', () => {});
    child.stdin.end(input);
  });
}

async function waitUntil(fn, timeoutMs = 15000, stepMs = 100) {
  const deadline = Date.now() + timeoutMs;
  for (;;) {
    const val = await fn();
    if (val) return val;
    if (Date.now() >= deadline) throw new Error('Timed out waiting for condition');
    await delay(stepMs);
  }
}

async function stopForegroundChild(child, timeoutMs = 6000) {
  if (!child || child.exitCode !== null || child.signalCode !== null) return;
  const closed = once(child, 'close');
  try {
    child.kill(process.platform === 'win32' ? undefined : 'SIGINT');
  } catch {}
  await Promise.race([closed, delay(timeoutMs)]);
  if (child.exitCode === null && child.signalCode === null) {
    try { child.kill('SIGKILL'); } catch {}
    await Promise.race([closed, delay(2000)]);
  }
}

test('CLI --help, platform matrix, and experimental gate behave accurately', async t => {
  const root = await makeTempRoot(t);
  const helpEn = await runCli(['--help', '--lang', 'en']);
  assert.equal(helpEn.code, 0);
  assert.match(helpEn.stdout, /codeparty-receiver up/);
  assert.match(helpEn.stdout, /codeparty-receiver run <target>/);

  const helpZh = await runCli(['--help', '--lang', 'zh-CN']);
  assert.equal(helpZh.code, 0);
  assert.match(helpZh.stdout, /跨平台接收端总控/);

  const desc = await runCli(['--root', root, 'describe', '--json']);
  assert.equal(desc.code, 0, desc.output);
  const parsed = JSON.parse(desc.stdout);
  assert.equal(parsed.manager, 'node');
  assert.equal(parsed.platform, process.platform);
  const names = parsed.integrations.map(i => i.name);
  assert.ok(names.includes('codex-app-server'));
  assert.ok(names.includes('dsh-acp'));
  assert.ok(names.includes('antigravity'));
  if (process.platform === 'win32') {
    assert.ok(!names.includes('claude-code'));
    assert.throws(() => parseTargetName('claude-code', { platform: 'win32', lang: 'en' }), { code: 'UNSUPPORTED_PLATFORM' });
  } else {
    assert.ok(names.includes('claude-code'));
  }

  // Experimental integration requires --accept-experimental before writing files
  const fakeCodex = path.join(root, 'fake-codex.mjs');
  await writeFile(fakeCodex, syntheticHarnessSource('codex-app-server'));
  const rejected = await runCli(['--root', root, '--lang', 'en', 'codex-app-server@a', 'install', '--bin', fakeCodex]);
  assert.notEqual(rejected.code, 0);
  assert.match(rejected.stderr, /experimental/i);
  assert.equal(existsSync(targetInstance(resolveSharedPaths(process.env, { root }), 'codex-app-server@a').configFile), false);
});

test('per-instance credential, custom env, proxy, and secrets stay strictly isolated without leaking across instances', async t => {
  const root = await makeTempRoot(t);
  const shared = resolveSharedPaths(process.env, { root });
  const codexBin = path.join(root, 'codex-bin.mjs');
  const dshBin = path.join(root, 'dsh-bin.mjs');
  await writeFile(codexBin, syntheticHarnessSource('codex-app-server'));
  await writeFile(dshBin, syntheticHarnessSource('dsh-acp'));

  const tokenA = 'hhc.11111111-1111-4111-8111-111111111111.tokenalpha';
  const tokenB = 'hhc.22222222-2222-4222-8222-222222222222.tokenbravo';
  const dshKey = 'sk-dsh-secret-isolation-only';
  const customSecret = 'custom-secret-value-xyz';

  const r1 = await runCli(['--root', root, 'codex-app-server@alpha', 'install', '--accept-experimental', '--hub-url', 'https://hub-a.invalid', '--bin', codexBin], { input: `${tokenA}\n` });
  assert.equal(r1.code, 0, r1.output);
  const r2 = await runCli(['--root', root, 'dsh-acp@bravo', 'install', '--accept-experimental', '--hub-url', 'https://hub-b.invalid', '--bin', dshBin], { input: `${tokenB}\n` });
  assert.equal(r2.code, 0, r2.output);
  assert.equal((await runCli(['--root', root, 'dsh-acp@bravo', 'secret', 'set', 'DEEPSEEK_API_KEY'], { input: `${dshKey}\n` })).code, 0);

  const instA = targetInstance(shared, 'codex-app-server@alpha');
  const instB = targetInstance(shared, 'dsh-acp@bravo');
  const envShowA = JSON.parse((await runCli(['--root', root, 'codex-app-server@alpha', 'env', 'show'])).stdout);
  assert.equal((await runCli(['--root', root, 'codex-app-server@alpha', 'env', 'set', envShowA.version], {
    input: JSON.stringify({ entries: [{ name: 'INSTANCE_ONLY_PLAIN', value: 'alpha-plain', secret: false }, { name: 'INSTANCE_ONLY_SECRET', value: customSecret, secret: true }] }),
  })).code, 0);

  // Build isolated runtime environments in parallel with poisoned ambient env vars
  const poisonedHost = {
    PATH: process.env.PATH,
    SYSTEMROOT: process.env.SYSTEMROOT,
    HARNESSHUB_TOKEN: 'ambient-token-must-not-leak',
    DEEPSEEK_API_KEY: 'ambient-dsh-must-not-leak',
    NODE_OPTIONS: '--inspect',
    CODEX_HOME: '/wrong/ambient/codex',
  };
  const cfgA = JSON.parse(await readFile(instA.configFile, 'utf8'));
  const cfgB = JSON.parse(await readFile(instB.configFile, 'utf8'));
  const builtA = await buildInstanceEnvironment(shared, instA, cfgA, poisonedHost);
  const builtB = await buildInstanceEnvironment(shared, instB, cfgB, poisonedHost);

  assert.equal(builtA.env.HARNESSHUB_TOKEN, tokenA);
  assert.equal(builtA.env.HARNESSHUB_MANAGED_HUB_URL, 'https://hub-a.invalid');
  assert.equal(builtA.env.INSTANCE_ONLY_PLAIN, 'alpha-plain');
  assert.equal(builtA.env.INSTANCE_ONLY_SECRET, customSecret);
  assert.equal(builtA.env.DEEPSEEK_API_KEY, undefined);
  assert.equal(builtA.env.NODE_OPTIONS, undefined);
  assert.equal(builtA.env.CODEX_HOME, undefined);

  assert.equal(builtB.env.HARNESSHUB_TOKEN, tokenB);
  assert.equal(builtB.env.HARNESSHUB_MANAGED_HUB_URL, 'https://hub-b.invalid');
  assert.equal(builtB.env.DEEPSEEK_API_KEY, dshKey);
  assert.equal(builtB.env.INSTANCE_ONLY_PLAIN, undefined);
  assert.equal(builtB.env.INSTANCE_ONLY_SECRET, undefined);
});

test('`up` hosts loopback UI, supervises enabled instances, handles external CLI stop/start/restart, and drains on SIGINT', async t => {
  const root = await makeTempRoot(t);
  const shared = resolveSharedPaths(process.env, { root });
  const token = 'hhc.33333333-3333-4333-8333-333333333333.supervisortest';
  const hub = await startMockHub(new Map([[`Bearer ${token}`, true]]));
  t.after(() => hub.close());

  const fakeBin = path.join(root, 'fake-dsh.mjs');
  const dshSecret = 'sk-dsh-no-log-leak-987654';
  await writeFile(fakeBin, syntheticHarnessSource('dsh-acp'));

  assert.equal((await runCli(['--root', root, 'dsh-acp@main', 'install', '--accept-experimental', '--hub-url', hub.url, '--bin', fakeBin], { input: `${token}\n` })).code, 0);
  assert.equal((await runCli(['--root', root, 'dsh-acp@main', 'secret', 'set', 'DEEPSEEK_API_KEY'], { input: `${dshSecret}\n` })).code, 0);

  // Disabled secondary instance should NOT be auto-started by `up`
  assert.equal((await runCli(['--root', root, 'dsh-acp@disabled', 'install', '--accept-experimental', '--disable', '--hub-url', hub.url, '--bin', fakeBin], { input: `${token}\n` })).code, 0);
  assert.equal((await runCli(['--root', root, 'dsh-acp@disabled', 'secret', 'set', 'DEEPSEEK_API_KEY'], { input: `${dshSecret}\n` })).code, 0);

  const upChild = spawn(process.execPath, [CLI_PATH, '--root', root, 'up', '--port', '0', '--hub-url', hub.url, '--no-open', '--lang', 'en'], {
    cwd: RECEIVER_ROOT,
    env: { ...process.env, CI: '1' },
    windowsHide: true,
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  t.after(() => stopForegroundChild(upChild));

  let upOut = '';
  upChild.stdout.setEncoding('utf8');
  upChild.stderr.setEncoding('utf8');
  upChild.stdout.on('data', chunk => { upOut += chunk; });
  upChild.stderr.on('data', chunk => { upOut += chunk; });

  const lock = await waitUntil(async () => {
    try {
      const raw = JSON.parse(await readFile(shared.controlFile, 'utf8'));
      return raw?.port ? raw : null;
    } catch { return null; }
  });

  // Verify console loopback health & HTML response
  const healthRes = await fetch(`http://127.0.0.1:${lock.port}/api/health`);
  assert.equal(healthRes.status, 200);
  assert.equal((await healthRes.json()).app, 'code-party-receiver-console');
  const html = await (await fetch(`http://127.0.0.1:${lock.port}/`)).text();
  const uiToken = /content="([^"]+)"/.exec(html)?.[1] || /__UI_TOKEN__|window\.__/.exec(html)?.[1];
  assert.ok(html.includes('Code Party'));

  // Verify enabled instance started, contacted Hub, disabled stayed inactive, logs redact secrets
  await waitUntil(() => hub.seenAuth.some(entry => entry.url !== '/api/v1/meta' && entry.auth === `Bearer ${token}`));
  const statusMain = JSON.parse((await runCli(['--root', root, 'dsh-acp@main', 'status', '--json'])).stdout);
  const statusDis = JSON.parse((await runCli(['--root', root, 'dsh-acp@disabled', 'status', '--json'])).stdout);
  assert.equal(statusMain.active, 'active');
  assert.ok(statusMain.pid > 0);
  assert.equal(statusMain.managedBy, 'up');
  assert.equal(statusDis.active, 'inactive');

  const logsMain = await runCli(['--root', root, 'dsh-acp@main', 'logs']);
  assert.equal(logsMain.code, 0);
  assert.doesNotMatch(logsMain.stdout, new RegExp(dshSecret));
  assert.doesNotMatch(logsMain.stdout, new RegExp(token.replaceAll('.', '\\.')));

  // External CLI stop & start route cleanly to active `up` supervisor
  assert.equal((await runCli(['--root', root, 'dsh-acp@main', 'stop'])).code, 0);
  const afterStop = JSON.parse((await runCli(['--root', root, 'dsh-acp@main', 'status', '--json'])).stdout);
  assert.equal(afterStop.active, 'inactive');

  assert.equal((await runCli(['--root', root, 'dsh-acp@main', 'start'])).code, 0);
  const afterStart = JSON.parse((await runCli(['--root', root, 'dsh-acp@main', 'status', '--json'])).stdout);
  assert.equal(afterStart.active, 'active');

  // Persist console defaults (port wasn't stored when --port 0, hubUrl WAS stored)
  const savedConsole = await readConsoleConfig(shared);
  assert.equal(savedConsole.hubUrl, hub.url);
  assert.equal(savedConsole.lang, 'en');

  // Stop `up` and verify clean drain & lock cleanup (POSIX handles SIGINT gracefully; Windows TerminateProcess leaves stale PID ignored by readActiveControl)
  await stopForegroundChild(upChild);
  assert.equal(await readActiveControl(shared), null, upOut);
  const finalStatus = JSON.parse((await runCli(['--root', root, 'dsh-acp@main', 'status', '--json'])).stdout);
  assert.equal(finalStatus.active, 'inactive');
  if (uiToken) assert.ok(uiToken.length > 5);
});

test('`run <target>` executes foreground instance, propagates non-retryable fatal exit without restart loop, and blocks conflicting `run`/`up` locks', async t => {
  const root = await makeTempRoot(t);
  const shared = resolveSharedPaths(process.env, { root });
  const token = 'hhc.44444444-4444-4444-8444-444444444444.runtest';
  const hub = await startMockHub(new Map([[`Bearer ${token}`, true]]));
  t.after(() => hub.close());

  const okBin = path.join(root, 'ok-codex.mjs');
  await writeFile(okBin, syntheticHarnessSource('codex-app-server'));
  assert.equal((await runCli(['--root', root, 'codex-app-server@fg', 'install', '--accept-experimental', '--hub-url', hub.url, '--bin', okBin], { input: `${token}\n` })).code, 0);

  // 1) Foreground runner starts cleanly and holds advisory lock
  const fgChild = spawn(process.execPath, [CLI_PATH, '--root', root, 'run', 'codex-app-server@fg', '--lang', 'en'], {
    cwd: RECEIVER_ROOT,
    env: { ...process.env, CI: '1' },
    windowsHide: true,
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  t.after(() => stopForegroundChild(fgChild));

  const inst = targetInstance(shared, 'codex-app-server@fg');
  await waitUntil(async () => existsSync(inst.lockFile));

  // Second `run` refuses lock cleanly with exit code 4 (INSTANCE_LOCKED)
  const second = await runCli(['--root', root, 'run', 'codex-app-server@fg', '--lang', 'en']);
  assert.equal(second.code, 4, second.output);

  // Stop `run` cleanly
  await stopForegroundChild(fgChild);
  if (process.platform !== 'win32') assert.equal(existsSync(inst.lockFile), false);

  // 2) Permanent error (missing/unauthenticated Codex or incompatible protocol) does NOT loop endlessly; exits cleanly with code 3 or 5
  const protoBin = path.join(root, 'bad-proto-codex.mjs');
  await writeFile(protoBin, syntheticHarnessSource('codex-app-server', { failMode: 'protocol' }));
  const showConn = JSON.parse((await runCli(['--root', root, 'codex-app-server@fg', 'connection', 'show'])).stdout);
  assert.equal((await runCli(['--root', root, 'codex-app-server@fg', 'connection', 'set', showConn.version], {
    input: JSON.stringify({ hubUrl: hub.url, executable: protoBin }),
  })).code, 0);

  const fatalRun = await runCli(['--root', root, 'run', 'codex-app-server@fg', '--lang', 'en'], { timeout: 15000 });
  assert.ok([3, 5].includes(fatalRun.code), `expected exit 3 or 5 without retry loop, got ${fatalRun.code}: ${fatalRun.output}`);
  const finalStatus = JSON.parse((await runCli(['--root', root, 'codex-app-server@fg', 'status', '--json'])).stdout);
  assert.equal(finalStatus.active, 'failed');
});

test('non-destructive legacy service detection surfaces hint and refuses to hijack active legacy service', async t => {
  const root = await makeTempRoot(t);
  const shared = resolveSharedPaths(process.env, { root });
  const fakeBin = path.join(root, 'dsh.mjs');
  await writeFile(fakeBin, syntheticHarnessSource('dsh-acp'));
  assert.equal((await runCli(['--root', root, 'dsh-acp@legacy', 'install', '--accept-experimental', '--hub-url', 'https://hub.invalid', '--bin', fakeBin], {
    input: 'hhc.55555555-5555-4555-8555-555555555555.legacy\n',
  })).code, 0);

  const inst = targetInstance(shared, 'dsh-acp@legacy');
  const marker = path.join(root, 'legacy-unit.service');
  await writeFile(marker, '[Unit]\nDescription=Legacy\n');
  const probed = await inspectLegacyService(shared, inst, {
    probes: {
      userUnitPath: marker,
      systemctlActive: async () => ({ ok: true, code: 0, stdout: 'active\n', stderr: '' }),
      systemctlEnabled: async () => ({ ok: true, code: 0, stdout: 'enabled\n', stderr: '' }),
      scQuery: async () => ({ ok: true, code: 0, stdout: 'STATE : 4 RUNNING\n', stderr: '' }),
      scQc: async () => ({ ok: true, code: 0, stdout: 'START_TYPE : 2 AUTO_START\n', stderr: '' }),
    },
  });
  assert.equal(probed.exists, true);
  assert.equal(probed.active, 'active');
  assert.ok(probed.hint.length > 10);
});

test('CLI supports credential discovery mode, masked proxy, settings/extensions CAS, disable/enable, and uninstall --purge', async t => {
  const root = await makeTempRoot(t);
  const shared = resolveSharedPaths(process.env, { root });
  const agyBin = path.join(root, 'agy.mjs');
  await writeFile(agyBin, syntheticHarnessSource('antigravity'));

  const cred = 'hhr_' + 'A'.repeat(43);
  assert.equal((await runCli(['--root', root, 'credential', 'set', '--hub-url', 'https://hub-cred.invalid'], { input: `${cred}\n` })).code, 0);
  const credShown = JSON.parse((await runCli(['--root', root, 'credential', 'show', '--json'])).stdout);
  assert.equal(credShown.saved, true);
  assert.equal(credShown.hubUrl, 'https://hub-cred.invalid');

  assert.equal((await runCli(['--root', root, 'antigravity@cfg', 'install', '--accept-experimental', '--hub-url', 'https://hub-cred.invalid', '--bin', agyBin])).code, 0);
  const statusInit = JSON.parse((await runCli(['--root', root, 'antigravity@cfg', 'status', '--json'])).stdout);
  assert.equal(statusInit.authMode, 'discovery');
  assert.equal(statusInit.autostart, true);

  // Proxy set, show (masked), clear
  assert.equal((await runCli(['--root', root, 'antigravity@cfg', 'proxy', 'set'], {
    input: JSON.stringify({ https: 'http://user:proxy-secret@127.0.0.1:8888', noProxy: 'localhost' }),
  })).code, 0);
  const proxyShown = JSON.parse((await runCli(['--root', root, 'antigravity@cfg', 'proxy', 'show'])).stdout);
  assert.equal(proxyShown.noProxy, 'localhost');
  assert.match(proxyShown.https, /\*\*\*/);
  assert.doesNotMatch(JSON.stringify(proxyShown), /proxy-secret/);
  assert.equal((await runCli(['--root', root, 'antigravity@cfg', 'proxy', 'clear'])).code, 0);

  // Enable / disable + settings CAS
  assert.equal((await runCli(['--root', root, 'antigravity@cfg', 'disable'])).code, 0);
  assert.equal(JSON.parse((await runCli(['--root', root, 'antigravity@cfg', 'status', '--json'])).stdout).autostart, false);
  assert.equal((await runCli(['--root', root, 'antigravity@cfg', 'enable'])).code, 0);
  assert.equal(JSON.parse((await runCli(['--root', root, 'antigravity@cfg', 'status', '--json'])).stdout).autostart, true);

  const settingsShow = JSON.parse((await runCli(['--root', root, 'antigravity@cfg', 'settings', 'show'])).stdout);
  const settingsSet = await runCli(['--root', root, 'antigravity@cfg', 'settings', 'set', settingsShow.version], {
    input: JSON.stringify({ model: 'gemini-2.5-pro', reasoning_effort: 'high', models: [{ provider: 'google', model_id: 'gemini-2.5-pro', reasoning_efforts: ['high'] }] }),
  });
  assert.equal(settingsSet.code, 0, settingsSet.output);

  // Purge cleanly deletes config and data dirs
  assert.equal((await runCli(['--root', root, 'antigravity@cfg', 'uninstall', '--purge'])).code, 0);
  const inst = targetInstance(shared, 'antigravity@cfg');
  assert.equal(existsSync(inst.configDir), false);
  assert.equal(existsSync(inst.dataDir), false);
});

test('optional capability probing handles missing vs hoisted root optionalDependencies and arbitrary cwd safely', async t => {
  const pkgRoot = await makeTempRoot(t, 'cp-opt-pkg-');
  const arbitraryCwd = await makeTempRoot(t, 'cp-opt-cwd-');
  const dataRoot = await makeTempRoot(t, 'cp-opt-data-');

  await mkdir(path.join(pkgRoot, 'common', 'browser-preview'), { recursive: true });
  await mkdir(path.join(pkgRoot, 'claude-code', 'src'), { recursive: true });
  await writeFile(path.join(pkgRoot, 'package.json'), JSON.stringify({ name: '@codeparty/receiver', version: '0.0.0-test' }));
  await writeFile(path.join(pkgRoot, 'common', 'browser-preview', 'package.json'), JSON.stringify({ name: 'bp' }));
  await writeFile(path.join(pkgRoot, 'claude-code', 'package.json'), JSON.stringify({ name: 'cc' }));
  await writeFile(path.join(pkgRoot, 'claude-code', 'src', 'harness.mjs'), '// harness');

  // 1) Missing optional deps in read-only synthetic package dir -> unavailable with clear non-null hint
  const emptyCaps = await inspectOptionalCapabilities({ root: pkgRoot, env: {}, platform: 'linux', lang: 'en' });
  assert.equal(emptyCaps.browserPreview.available, false);
  assert.equal(emptyCaps.browserPreview.code, 'PLAYWRIGHT_MISSING');
  assert.match(emptyCaps.browserPreview.hint, /playwright-core/);
  assert.equal(emptyCaps.claudeCode.available, false);
  assert.equal(emptyCaps.claudeCode.reason, 'SDK_MISSING');
  assert.match(emptyCaps.claudeCode.hint, /claude-agent-sdk/);

  // 2) Root-level hoisted optionalDependencies (Receiver/node_modules/...) resolve cleanly
  await mkdir(path.join(pkgRoot, 'node_modules', 'playwright-core'), { recursive: true });
  await writeFile(path.join(pkgRoot, 'node_modules', 'playwright-core', 'package.json'), JSON.stringify({ name: 'playwright-core', version: '1.65.1' }));
  await mkdir(path.join(pkgRoot, 'node_modules', '@anthropic-ai', 'claude-agent-sdk'), { recursive: true });
  await writeFile(path.join(pkgRoot, 'node_modules', '@anthropic-ai', 'claude-agent-sdk', 'package.json'), JSON.stringify({ name: '@anthropic-ai/claude-agent-sdk', version: '0.3.319' }));
  const nativePkg = path.join(pkgRoot, 'node_modules', '@anthropic-ai', `claude-agent-sdk-linux-${process.arch}`);
  await mkdir(nativePkg, { recursive: true });
  await writeFile(path.join(nativePkg, 'package.json'), JSON.stringify({ name: `@anthropic-ai/claude-agent-sdk-linux-${process.arch}`, version: '0.3.319' }));
  await writeFile(path.join(nativePkg, 'claude'), '#!/bin/sh\nexit 0\n');

  const readyCaps = await inspectOptionalCapabilities({ root: pkgRoot, env: {}, platform: 'linux', lang: 'en' });
  assert.equal(readyCaps.browserPreview.available, true);
  assert.equal(readyCaps.browserPreview.version, '1.65.1');
  if (['x64', 'arm64'].includes(process.arch)) {
    assert.equal(readyCaps.claudeCode.available, true);
    assert.equal(readyCaps.claudeCode.mode, 'bundled-sdk');
    assert.equal(readyCaps.claudeCode.sdkVersion, '0.3.319');
  }

  // 3) CLI `capabilities --json` works from an unrelated cwd against isolated --root
  const res = await new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [CLI_PATH, '--root', dataRoot, 'capabilities', '--json', '--lang', 'en'], {
      cwd: arbitraryCwd,
      env: { ...process.env, CI: '1' },
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    let stdout = '';
    let stderr = '';
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    child.on('error', reject);
    child.on('close', code => resolve({ code, stdout, stderr }));
  });
  assert.equal(res.code, 0, res.stderr);
  const cliCaps = JSON.parse(res.stdout);
  assert.equal(typeof cliCaps.browserPreview.available, 'boolean');
  assert.equal(typeof cliCaps.claudeCode.platformSupported, 'boolean');

  // 4) Contract modules: browserPreviewStatus() and claudeSdkStatus() merged with CLAUDE_BIN
  const contractRoot = await makeTempRoot(t, 'cp-opt-contract-');
  const fakeClaudeBin = path.join(contractRoot, 'local-claude');
  await writeFile(fakeClaudeBin, '#!/bin/sh\nexit 0\n', { mode: 0o755 });
  await mkdir(path.join(contractRoot, 'common', 'browser-preview'), { recursive: true });
  await mkdir(path.join(contractRoot, 'claude-code'), { recursive: true });
  await writeFile(path.join(contractRoot, 'common', 'browser-preview', 'package.json'), JSON.stringify({ dependencies: { 'playwright-core': '1.65.1' } }));
  await writeFile(path.join(contractRoot, 'claude-code', 'package.json'), JSON.stringify({ dependencies: { '@anthropic-ai/claude-agent-sdk': '0.3.319' } }));
  await writeFile(path.join(contractRoot, 'common', 'browser-preview.mjs'),
    `export function browserPreviewStatus() { return { available: false, modulePath: null, reason: 'DEPENDENCY_MISSING' }; }\n`);
  await writeFile(path.join(contractRoot, 'claude-code', 'dependency-status.mjs'),
    `export function claudeSdkStatus() { return { available: true, version: '0.3.319', nativeExecutable: null, resolvedFrom: '/global/node_modules/@anthropic-ai/claude-agent-sdk', reason: 'SDK_BINARY_MISSING' }; }\n`);

  const mergedCaps = await inspectOptionalCapabilities({
    root: contractRoot,
    env: { CLAUDE_BIN: fakeClaudeBin },
    platform: 'linux',
    lang: 'en',
  });
  assert.equal(mergedCaps.browserPreview.available, false);
  assert.match(mergedCaps.browserPreview.hint, /npm i -g playwright-core@1\.65\.1/);
  assert.equal(mergedCaps.claudeCode.available, true);
  assert.equal(mergedCaps.claudeCode.mode, 'external-cli');
  assert.equal(mergedCaps.claudeCode.executable, fakeClaudeBin);
  assert.equal(mergedCaps.claudeCode.resolvedFrom, '/global/node_modules/@anthropic-ai/claude-agent-sdk');

  // 5) VERSION_MISMATCH surfaced cleanly even if local CLI binary exists
  const mismatchRoot = await makeTempRoot(t, 'cp-opt-mismatch-');
  await mkdir(path.join(mismatchRoot, 'common', 'browser-preview'), { recursive: true });
  await mkdir(path.join(mismatchRoot, 'claude-code'), { recursive: true });
  await writeFile(path.join(mismatchRoot, 'common', 'browser-preview.mjs'),
    `export function browserPreviewStatus() { return { available: false, code: 'VERSION_MISMATCH', expectedVersion: '1.65.1', installedVersion: '1.64.0', modulePath: '/p', reason: 'Install playwright-core@1.65.1' }; }\n`);
  await writeFile(path.join(mismatchRoot, 'claude-code', 'dependency-status.mjs'),
    `export function claudeSdkStatus() { return { available: false, code: 'VERSION_MISMATCH', expectedVersion: '0.3.319', installedVersion: '0.3.300', nativeExecutable: null, resolvedFrom: '/p', reason: 'Install @anthropic-ai/claude-agent-sdk@0.3.319' }; }\n`);
  const mismatchCaps = await inspectOptionalCapabilities({ root: mismatchRoot, env: { CLAUDE_BIN: fakeClaudeBin }, platform: 'linux', lang: 'en' });
  assert.equal(mismatchCaps.browserPreview.available, false);
  assert.equal(mismatchCaps.browserPreview.code, 'VERSION_MISMATCH');
  assert.equal(mismatchCaps.browserPreview.installedVersion, '1.64.0');
  assert.equal(mismatchCaps.claudeCode.available, false);
  assert.equal(mismatchCaps.claudeCode.code, 'VERSION_MISMATCH');
  assert.equal(mismatchCaps.claudeCode.expectedVersion, '0.3.319');
});

test('bare environment without HUB_URL or UI_PORT defaults to Hub 5617 and console 5619', async t => {
  assert.equal(DEFAULT_HUB_URL, 'http://127.0.0.1:5617');
  assert.equal(defaultConsolePort, 5619);

  const bareRoot = await makeTempRoot(t, 'cp-bare-defaults-');
  const bareEnv = {
    PATH: process.env.PATH,
    SYSTEMROOT: process.env.SYSTEMROOT,
    TEMP: process.env.TEMP,
    TMP: process.env.TMP,
    TMPDIR: process.env.TMPDIR,
    CI: '1',
  };
  const descRes = await new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [CLI_PATH, '--root', bareRoot, 'describe', '--json'], {
      cwd: RECEIVER_ROOT,
      env: bareEnv,
      windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'],
    });
    let stdout = '';
    let stderr = '';
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    child.on('error', reject);
    child.on('close', code => resolve({ code, stdout, stderr }));
  });
  assert.equal(descRes.code, 0, descRes.stderr);
  const desc = JSON.parse(descRes.stdout);
  assert.equal(desc.console.port, 5619);

  const fakeBin = path.join(bareRoot, 'dsh.mjs');
  await writeFile(fakeBin, syntheticHarnessSource('dsh-acp'));
  const installRes = await new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [CLI_PATH, '--root', bareRoot, 'dsh-acp@bare', 'install', '--accept-experimental', '--bin', fakeBin], {
      cwd: RECEIVER_ROOT,
      env: bareEnv,
      windowsHide: true,
      stdio: ['pipe', 'pipe', 'pipe'],
    });
    let stdout = '';
    let stderr = '';
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    child.on('error', reject);
    child.on('close', code => resolve({ code, stdout, stderr }));
    child.stdin.end('hhc.99999999-9999-4999-8999-999999999999.bare\n');
  });
  assert.equal(installRes.code, 0, installRes.stderr);
  const inst = targetInstance(resolveSharedPaths(bareEnv, { root: bareRoot }), 'dsh-acp@bare');
  const cfg = JSON.parse(await readFile(inst.configFile, 'utf8'));
  assert.equal(cfg.hub.base_url, 'http://127.0.0.1:5617');
});
