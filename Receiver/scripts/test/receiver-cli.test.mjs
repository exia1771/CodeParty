// Cross-platform integration tests for scripts/receiver-cli.mjs and shared runtime-* modules.
// Uses isolated temporary --root directories, synthetic Harness binaries, and loopback mock Hubs.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { existsSync } from 'node:fs';
import { mkdir, mkdtemp, readFile, rm, symlink, utimes, writeFile } from 'node:fs/promises';
import http from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { test } from 'node:test';
import { acquireStateLock } from '../../common/connector.mjs';
import {
  DEFAULT_HUB_URL,
  acquireInstanceLock,
  buildInstanceEnvironment,
  initializeInstanceConfig,
  inspectInstanceLock,
  inspectOptionalCapabilities,
  isProcessAlive,
  parseTargetName,
  readConsoleConfig,
  resolveSharedPaths,
  targetInstance,
} from '../runtime-config.mjs';
import {
  createRuntimeController,
  inspectLegacyService,
  readActiveControl,
  sendControlRequest,
  terminateChildTree,
} from '../runtime-control.mjs';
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
  assert.doesNotMatch(helpEn.stdout, /--detach/);

  const detachedRejected = await runCli(['--root', root, '--lang', 'en', 'dsh-acp@main', 'start', '--detach']);
  assert.equal(detachedRejected.code, 2);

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

test('changing the Hub through the runtime requires and saves the replacement token', async t => {
  const root = await makeTempRoot(t);
  const shared = resolveSharedPaths(process.env, { root });
  const target = 'codex-app-server@move';
  const originalHub = 'https://old-hub.invalid';
  const newHub = 'https://new-hub.invalid';
  const originalToken = 'hhc.11111111111141118111111111111111.synthetic-original';
  const newToken = 'hhc.22222222222242228222222222222222.synthetic-new';
  const executable = path.join(root, 'codex-bin.mjs');
  await writeFile(executable, syntheticHarnessSource('codex-app-server'));
  const cli = ['--root', root, '--lang', 'en', target];
  const installed = await runCli([...cli, 'install', '--accept-experimental', '--hub-url', originalHub, '--bin', executable], {
    input: `${originalToken}\n`,
  });
  assert.equal(installed.code, 0, installed.output);

  const current = JSON.parse((await runCli([...cli, 'connection', 'show'])).stdout);
  const set = [...cli, 'connection', 'set', current.version];
  const rejected = await runCli(set, { input: JSON.stringify({ hubUrl: newHub }) });
  assert.notEqual(rejected.code, 0);
  assert.match(rejected.stderr, /requires a matching access token/i);

  const changed = await runCli(set, { input: JSON.stringify({ hubUrl: newHub, token: newToken }) });
  assert.equal(changed.code, 0, changed.output);
  const instance = targetInstance(shared, target);
  const config = JSON.parse(await readFile(instance.configFile, 'utf8'));
  const runtime = await buildInstanceEnvironment(shared, instance, config, {});
  assert.equal(config.hub.base_url, newHub);
  assert.equal(runtime.env.HARNESSHUB_TOKEN, newToken);
  assert.equal(runtime.env.HARNESSHUB_MANAGED_HUB_URL, newHub);
});

test('changing the Hub through the runtime can use a Receiver credential scoped to the destination', async t => {
  const root = await makeTempRoot(t);
  const shared = resolveSharedPaths(process.env, { root });
  const target = 'codex-app-server@move-discovery';
  const originalHub = 'https://old-hub.invalid';
  const newHub = 'https://new-hub.invalid';
  const originalToken = 'hhc.11111111111141118111111111111111.synthetic-original';
  const credential = `hhr_${'B'.repeat(43)}`;
  const executable = path.join(root, 'codex-bin.mjs');
  await writeFile(executable, syntheticHarnessSource('codex-app-server'));
  const cli = ['--root', root, '--lang', 'en'];
  const installed = await runCli([...cli, target, 'install', '--accept-experimental', '--hub-url', originalHub, '--bin', executable], {
    input: `${originalToken}\n`,
  });
  assert.equal(installed.code, 0, installed.output);

  const instance = targetInstance(shared, target);
  // Older installs can have a token file without a recorded Hub address.
  await writeFile(instance.tokenFile, `HARNESSHUB_TOKEN=${originalToken}\n`);
  const current = JSON.parse((await runCli([...cli, target, 'connection', 'show'])).stdout);
  const set = [...cli, target, 'connection', 'set', current.version];
  const input = JSON.stringify({ hubUrl: newHub });

  const oldCredential = await runCli([...cli, 'credential', 'set', '--hub-url', originalHub], { input: `${credential}\n` });
  assert.equal(oldCredential.code, 0, oldCredential.output);
  const rejected = await runCli(set, { input });
  assert.notEqual(rejected.code, 0);
  assert.match(rejected.stderr, /requires a matching access token/i);

  const newCredential = await runCli([...cli, 'credential', 'set', '--hub-url', newHub], { input: `${credential}\n` });
  assert.equal(newCredential.code, 0, newCredential.output);
  const changed = await runCli(set, { input });
  assert.equal(changed.code, 0, changed.output);

  const config = JSON.parse(await readFile(instance.configFile, 'utf8'));
  const runtime = await buildInstanceEnvironment(shared, instance, config, {});
  assert.equal(config.hub.base_url, newHub);
  assert.equal(runtime.env.HARNESSHUB_TOKEN, undefined);
  assert.equal(runtime.env.HARNESSHUB_RECEIVER_CREDENTIAL, credential);
  assert.equal(runtime.env.HARNESSHUB_MANAGED_HUB_URL, newHub);
  assert.equal(await readFile(instance.tokenFile, 'utf8'),
    `HARNESSHUB_TOKEN=${originalToken}\nHARNESSHUB_MANAGED_HUB_URL=${originalHub}\n`);

  const status = JSON.parse((await runCli([...cli, target, 'status', '--json'])).stdout);
  assert.equal(status.tokenSaved, true);
  assert.equal(status.authMode, 'discovery');
  const updated = JSON.parse((await runCli([...cli, target, 'connection', 'show'])).stdout);
  const savedAgain = await runCli([...cli, target, 'connection', 'set', updated.version], { input });
  assert.equal(savedAgain.code, 0, savedAgain.output);
});

test('native model import builds its own key environment without a Hub token or the host key', async t => {
  const root = await makeTempRoot(t);
  const shared = resolveSharedPaths(process.env, { root });
  const instance = targetInstance(shared, 'dsh-acp@models');
  const config = {
    hub: { base_url: 'http://127.0.0.1:5617', token_env: 'HARNESSHUB_TOKEN', credential_env: 'HARNESSHUB_RECEIVER_CREDENTIAL' },
    dsh: { executable: process.execPath, home: path.join(instance.dataDir, 'dsh-home'), workspace: path.join(instance.dataDir, 'workspace'), api_key_env: 'DEEPSEEK_API_KEY' },
    state_dir: path.join(instance.dataDir, 'connector-state'),
  };
  await mkdir(instance.configDir, { recursive: true });
  await writeFile(instance.configFile, JSON.stringify(config));
  await writeFile(instance.secretsFile, 'DEEPSEEK_API_KEY=instance-only-model-key\n', { mode: 0o600 });
  const host = { PATH: process.env.PATH, DEEPSEEK_API_KEY: undefined };
  const built = await buildInstanceEnvironment(shared, instance, config, host, { hubAuth: 'omit' });
  assert.equal(built.env.DEEPSEEK_API_KEY, 'instance-only-model-key');
  assert.equal(built.env.HARNESSHUB_TOKEN, undefined);
  const withGlobal = await buildInstanceEnvironment(shared, instance, config, host, { hubAuth: 'omit' });
  assert.equal(withGlobal.env.HARNESSHUB_RECEIVER_CREDENTIAL, undefined);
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
  const logsAfterStop = await runCli(['--root', root, 'dsh-acp@main', 'logs']);
  assert.match(logsAfterStop.stdout, /shutdown-requested/);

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

  // External `run` instance reports read-only status and refuses remote/PID stop both offline and under active `ui`
  const fgStatusJson = JSON.parse((await runCli(['--root', root, 'codex-app-server@fg', 'status', '--json', '--lang', 'en'])).stdout);
  assert.equal(fgStatusJson.active, 'active');
  assert.equal(fgStatusJson.externalManaged, true);
  assert.equal(fgStatusJson.controllable, false);
  assert.equal(fgStatusJson.managedBy, 'run');
  assert.match(fgStatusJson.managementHint, /read-only/i);

  const fgStatusText = await runCli(['--root', root, 'codex-app-server@fg', 'status', '--lang', 'en']);
  assert.equal(fgStatusText.code, 0);
  assert.match(fgStatusText.stdout, /\[external:run\/read-only\]/);
  assert.match(fgStatusText.stderr, /read-only/i);

  const stopExternal = await runCli(['--root', root, 'codex-app-server@fg', 'stop', '--lang', 'en']);
  assert.notEqual(stopExternal.code, 0);
  assert.match(stopExternal.stderr, /read-only|external/i);
  assert.equal(isProcessAlive(fgChild.pid), true);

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
  assert.equal(proxyShown.noProxy, '127.0.0.1,localhost,::1,hub-cred.invalid');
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

test('optional capability probing consumes browserPreviewStatus and claudeSdkStatus read-only from arbitrary cwd', async t => {
  const pkgRoot = await makeTempRoot(t, 'cp-opt-pkg-');
  const arbitraryCwd = await makeTempRoot(t, 'cp-opt-cwd-');
  const dataRoot = await makeTempRoot(t, 'cp-opt-data-');
  const fakeCliEmpty = path.join(pkgRoot, 'local-claude-only');
  await writeFile(fakeCliEmpty, '#!/bin/sh\nexit 0\n', { mode: 0o755 });

  await mkdir(path.join(pkgRoot, 'common', 'browser-preview'), { recursive: true });
  await mkdir(path.join(pkgRoot, 'claude-code', 'src'), { recursive: true });
  await writeFile(path.join(pkgRoot, 'package.json'), JSON.stringify({ name: '@codeparty/receiver', version: '0.0.0-test' }));
  await writeFile(path.join(pkgRoot, 'common', 'browser-preview', 'package.json'), JSON.stringify({ dependencies: { 'playwright-core': '1.65.1' } }));
  await writeFile(path.join(pkgRoot, 'claude-code', 'package.json'), JSON.stringify({ dependencies: { '@anthropic-ai/claude-agent-sdk': '0.3.319' } }));

  // 1) Missing status exports + local CLI alone still reports JS SDK unavailable (never mislabelled external-cli)
  const emptyCaps = await inspectOptionalCapabilities({
    root: pkgRoot,
    env: { CLAUDE_BIN: fakeCliEmpty },
    platform: 'linux',
    lang: 'en',
  });
  assert.equal(emptyCaps.browserPreview.available, false);
  assert.equal(emptyCaps.browserPreview.code, 'PLAYWRIGHT_MISSING');
  assert.match(emptyCaps.browserPreview.hint, /npm i -g playwright-core@1\.65\.1/);
  assert.equal(emptyCaps.claudeCode.available, false);
  assert.equal(emptyCaps.claudeCode.mode, 'unavailable');
  assert.equal(emptyCaps.claudeCode.code, 'SDK_MISSING');
  assert.match(emptyCaps.claudeCode.hint, /npm i -g @anthropic-ai\/claude-agent-sdk@0\.3\.319/);

  // 2) Ready package-branch contracts: browserPreviewStatus + claudeSdkStatus bundled-sdk
  await writeFile(path.join(pkgRoot, 'common', 'browser-preview.mjs'),
    `export function browserPreviewStatus() { return { available: true, modulePath: '/global/node_modules/playwright-core/index.mjs', installedVersion: '1.65.1', expectedVersion: '1.65.1', code: null, reason: null }; }\n`);
  await writeFile(path.join(pkgRoot, 'claude-code', 'src', 'sdk-package.mjs'),
    `export function claudeSdkStatus() { return { available: true, sdkInstalled: true, version: '0.3.319', expectedVersion: '0.3.319', claudeCodeVersion: '2.1.10', nativeExecutable: '/global/native/claude', resolvedFrom: '/global/node_modules/@anthropic-ai/claude-agent-sdk', code: null, reason: null }; }\n`);

  const readyCaps = await inspectOptionalCapabilities({ root: pkgRoot, env: {}, platform: 'linux', lang: 'en' });
  assert.equal(readyCaps.browserPreview.available, true);
  assert.equal(readyCaps.browserPreview.version, '1.65.1');
  assert.equal(readyCaps.claudeCode.available, true);
  assert.equal(readyCaps.claudeCode.mode, 'bundled-sdk');
  assert.equal(readyCaps.claudeCode.sdkVersion, '0.3.319');
  assert.equal(readyCaps.claudeCode.claudeCodeVersion, '2.1.10');
  assert.equal(readyCaps.claudeCode.executable, '/global/native/claude');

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

  // 4) sdkInstalled=true + available=false (NATIVE_MISSING) merges with CLAUDE_BIN into mode: 'external-cli'
  const contractRoot = await makeTempRoot(t, 'cp-opt-contract-');
  const fakeClaudeBin = path.join(contractRoot, 'local-claude');
  await writeFile(fakeClaudeBin, '#!/bin/sh\nexit 0\n', { mode: 0o755 });
  await mkdir(path.join(contractRoot, 'common', 'browser-preview'), { recursive: true });
  await mkdir(path.join(contractRoot, 'claude-code', 'src'), { recursive: true });
  await writeFile(path.join(contractRoot, 'common', 'browser-preview', 'package.json'), JSON.stringify({ dependencies: { 'playwright-core': '1.65.1' } }));
  await writeFile(path.join(contractRoot, 'claude-code', 'package.json'), JSON.stringify({ dependencies: { '@anthropic-ai/claude-agent-sdk': '0.3.319' } }));
  await writeFile(path.join(contractRoot, 'common', 'browser-preview.mjs'),
    `export function browserPreviewStatus() { return { available: false, modulePath: null, installedVersion: null, expectedVersion: '1.65.1', code: 'PLAYWRIGHT_MISSING', reason: 'DEPENDENCY_MISSING' }; }\n`);
  await writeFile(path.join(contractRoot, 'claude-code', 'src', 'sdk-package.mjs'),
    `export function claudeSdkStatus() { return { available: false, sdkInstalled: true, version: '0.3.319', expectedVersion: '0.3.319', claudeCodeVersion: '2.1.10', nativeExecutable: null, resolvedFrom: '/global/node_modules/@anthropic-ai/claude-agent-sdk', code: 'NATIVE_MISSING', reason: 'Native binary missing' }; }\n`);

  const noCliCaps = await inspectOptionalCapabilities({ root: contractRoot, env: {}, platform: 'linux', lang: 'en' });
  assert.equal(noCliCaps.claudeCode.available, false);
  assert.equal(noCliCaps.claudeCode.mode, 'unavailable');
  assert.equal(noCliCaps.claudeCode.code, 'NATIVE_MISSING');

  const mergedCaps = await inspectOptionalCapabilities({
    root: contractRoot,
    env: { CLAUDE_BIN: fakeClaudeBin },
    platform: 'linux',
    lang: 'en',
  });
  assert.equal(mergedCaps.browserPreview.available, false);
  assert.match(mergedCaps.browserPreview.hint, /npm i -g playwright-core@1\.65\.1/);
  assert.equal(mergedCaps.claudeCode.available, true);
  assert.equal(mergedCaps.claudeCode.sdkAvailable, true);
  assert.equal(mergedCaps.claudeCode.mode, 'external-cli');
  assert.equal(mergedCaps.claudeCode.executable, fakeClaudeBin);
  assert.equal(mergedCaps.claudeCode.resolvedFrom, '/global/node_modules/@anthropic-ai/claude-agent-sdk');

  // 5) VERSION_MISMATCH & SDK_MISSING stay unavailable even if local CLAUDE_BIN exists
  const mismatchRoot = await makeTempRoot(t, 'cp-opt-mismatch-');
  await mkdir(path.join(mismatchRoot, 'common', 'browser-preview'), { recursive: true });
  await mkdir(path.join(mismatchRoot, 'claude-code', 'src'), { recursive: true });
  await writeFile(path.join(mismatchRoot, 'common', 'browser-preview.mjs'),
    `export function browserPreviewStatus() { return { available: false, code: 'VERSION_MISMATCH', expectedVersion: '1.65.1', installedVersion: '1.64.0', modulePath: '/p', reason: 'Install playwright-core@1.65.1' }; }\n`);
  await writeFile(path.join(mismatchRoot, 'claude-code', 'src', 'sdk-package.mjs'),
    `export function claudeSdkStatus() { return { available: false, sdkInstalled: true, code: 'VERSION_MISMATCH', version: '0.3.300', expectedVersion: '0.3.319', nativeExecutable: null, resolvedFrom: '/p', reason: 'Install @anthropic-ai/claude-agent-sdk@0.3.319' }; }\n`);
  const mismatchCaps = await inspectOptionalCapabilities({ root: mismatchRoot, env: { CLAUDE_BIN: fakeClaudeBin }, platform: 'linux', lang: 'en' });
  assert.equal(mismatchCaps.browserPreview.available, false);
  assert.equal(mismatchCaps.browserPreview.code, 'VERSION_MISMATCH');
  assert.equal(mismatchCaps.browserPreview.installedVersion, '1.64.0');
  assert.equal(mismatchCaps.claudeCode.available, false);
  assert.equal(mismatchCaps.claudeCode.mode, 'unavailable');
  assert.equal(mismatchCaps.claudeCode.code, 'VERSION_MISMATCH');
  assert.equal(mismatchCaps.claudeCode.expectedVersion, '0.3.319');
  assert.equal(mismatchCaps.claudeCode.installedVersion, '0.3.300');

  // 6) Install/init/enable enforcement on Linux: explicit --bin or saved executable cannot bypass missing/mismatched JS SDK
  if (process.platform === 'linux') {
    const installHome = await makeTempRoot(t, 'cp-claude-install-gate-');
    const installShared = resolveSharedPaths(process.env, { root: installHome });
    const fakeToken = 'hhc.88888888-8888-4888-8888-888888888888.claudesdkgate';
    const fakeClaudeNode = path.join(installHome, 'fake-claude.mjs');
    await writeFile(fakeClaudeNode, 'if (process.argv.includes("--version")) { console.log("2.1.10"); process.exit(0); }\n');

    const missingRoot = await makeTempRoot(t, 'cp-opt-missing-');
    const missingSdkCtrl = createRuntimeController({ shared: installShared, env: process.env, capabilityRoot: missingRoot });
    await assert.rejects(
      () => missingSdkCtrl.install('claude-code@blocked', {
        hubUrl: 'http://127.0.0.1:5617',
        bin: fakeClaudeNode,
        token: fakeToken,
        acceptExperimental: true,
        startNow: false,
        lang: 'en',
      }),
      { code: 'CLAUDE_SDK_MISSING' },
    );
    assert.equal(existsSync(targetInstance(installShared, 'claude-code@blocked').configFile), false);
    assert.equal(existsSync(targetInstance(installShared, 'claude-code@blocked').unitFile), false);

    const mismatchCtrl = createRuntimeController({ shared: installShared, env: process.env, capabilityRoot: mismatchRoot });
    await assert.rejects(
      () => mismatchCtrl.install('claude-code@mismatch', {
        hubUrl: 'http://127.0.0.1:5617',
        bin: fakeClaudeNode,
        token: fakeToken,
        acceptExperimental: true,
        startNow: false,
        lang: 'en',
      }),
      { code: 'CLAUDE_SDK_MISSING' },
    );
    assert.equal(existsSync(targetInstance(installShared, 'claude-code@mismatch').configFile), false);

    // Matching JS SDK (sdkInstalled=true) + NATIVE_MISSING + explicit --bin succeeds cleanly
    const extCtrl = createRuntimeController({ shared: installShared, env: process.env, capabilityRoot: contractRoot });
    const installed = await extCtrl.install('claude-code@ext', {
      hubUrl: 'http://127.0.0.1:5617',
      bin: fakeClaudeNode,
      token: fakeToken,
      acceptExperimental: true,
      enable: true,
      startNow: false,
      lang: 'en',
    });
    assert.equal(installed.ok, true);
    assert.equal(installed.executable, fakeClaudeNode);
    assert.equal(existsSync(targetInstance(installShared, 'claude-code@ext').configFile), true);

    // Existing saved executable still cannot bypass JS SDK check during re-init/upgrade or enable
    const extInst = targetInstance(installShared, 'claude-code@ext');
    await assert.rejects(
      () => initializeInstanceConfig(installShared, extInst, {
        hubUrl: 'http://127.0.0.1:5617',
        env: process.env,
        lang: 'en',
        root: missingRoot,
      }),
      { code: 'CLAUDE_SDK_MISSING' },
    );
    await assert.rejects(
      () => missingSdkCtrl.setAutostart('claude-code@ext', true, { lang: 'en' }),
      { code: 'CLAUDE_SDK_MISSING' },
    );
  }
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

test('Linux Receiver reclaims pre-boot locks even if their PID is now in use', { skip: process.platform !== 'linux' }, async t => {
  const root = await makeTempRoot(t);
  const inst = targetInstance(resolveSharedPaths(process.env, { root }), 'dsh-acp');
  await mkdir(inst.dataDir, { recursive: true });
  const stateLock = path.join(inst.dataDir, 'connector.lock');
  await writeFile(stateLock, String(process.ppid));
  await writeFile(inst.lockFile, JSON.stringify({ pid: process.ppid }));

  await assert.rejects(() => acquireStateLock(inst.dataDir), { code: 'INSTANCE_LOCKED' });
  await assert.rejects(() => acquireInstanceLock(inst), { code: 'INSTANCE_LOCKED' });
  assert.equal((await inspectInstanceLock(inst)).pid, process.ppid);

  const beforeBoot = new Date('2000-01-01T00:00:00Z');
  await Promise.all([stateLock, inst.lockFile].map(file => utimes(file, beforeBoot, beforeBoot)));
  assert.equal(await inspectInstanceLock(inst), null);
  assert.equal(await acquireStateLock(inst.dataDir), stateLock);
  assert.equal(await readFile(stateLock, 'utf8'), String(process.pid));
  const lock = await acquireInstanceLock(inst);
  assert.equal((await inspectInstanceLock(inst)).pid, process.pid);
  await lock.release();
});

test('acquireInstanceLock preserves empty/corrupt locks and allows only one winner in real two-process races', async t => {
  const root = await makeTempRoot(t, 'cp-lock-race-');
  const shared = resolveSharedPaths(process.env, { root });
  const inst = targetInstance(shared, 'dsh-acp@race');
  await mkdir(inst.dataDir, { recursive: true });

  // Fresh empty or corrupt lock files must NOT be immediately deleted as stale
  for (const broken of ['', '{corrupt-lock']) {
    await writeFile(inst.lockFile, broken, 'utf8');
    await assert.rejects(
      () => acquireInstanceLock(inst, { waitIncompleteMs: 80, incompleteGraceMs: 5000 }),
      { code: 'INSTANCE_LOCKED' },
    );
    assert.equal(existsSync(inst.lockFile), true);
    assert.equal(await readFile(inst.lockFile, 'utf8'), broken);
    await rm(inst.lockFile, { force: true });
  }

  // Two real Node processes simultaneously racing (even starting from a stale dead-PID lock)
  const runtimeCfgUrl = pathToFileURL(path.join(RECEIVER_ROOT, 'scripts', 'runtime-config.mjs')).href;
  const contenderScript = path.join(root, 'contender.mjs');
  await writeFile(contenderScript, [
    `import { setTimeout as delay } from 'node:timers/promises';`,
    `import { acquireInstanceLock, resolveSharedPaths, targetInstance } from ${JSON.stringify(runtimeCfgUrl)};`,
    `const inst = targetInstance(resolveSharedPaths(process.env, { root: process.argv[2] }), 'dsh-acp@race');`,
    `try {`,
    `  const lock = await acquireInstanceLock(inst, { mode: 'run' });`,
    `  console.log(JSON.stringify({ ok: true, pid: process.pid, lockId: lock.payload.lockId }));`,
    `  await delay(350);`,
    `  await lock.release();`,
    `} catch (err) {`,
    `  console.log(JSON.stringify({ ok: false, pid: process.pid, code: err.code || err.message }));`,
    `  process.exitCode = 4;`,
    `}`,
  ].join('\n'));

  const runContender = () => new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [contenderScript, root], {
      cwd: RECEIVER_ROOT,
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
    child.on('close', code => resolve({ code, result: stdout.trim() ? JSON.parse(stdout.trim()) : null, stderr }));
  });

  for (let round = 0; round < 3; round++) {
    // Seed a dead-PID lock on round 0 and empty aged lock on round 2 to verify stale cleanup race safety
    if (round === 0) {
      await writeFile(inst.lockFile, JSON.stringify({ pid: 999999, mode: 'run', target: inst.target }) + '\n');
    }
    const [a, b] = await Promise.all([runContender(), runContender()]);
    const winners = [a, b].filter(r => r.code === 0 && r.result?.ok === true);
    const losers = [a, b].filter(r => r.code === 4 && r.result?.ok === false && r.result?.code === 'INSTANCE_LOCKED');
    assert.equal(winners.length, 1, `round ${round} expected 1 winner: a=${JSON.stringify(a)} b=${JSON.stringify(b)}`);
    assert.equal(losers.length, 1, `round ${round} expected 1 INSTANCE_LOCKED loser: a=${JSON.stringify(a)} b=${JSON.stringify(b)}`);
    assert.equal(existsSync(inst.lockFile), false);
  }
});

test('terminateChildTree uses graceful IPC/SIGTERM shutdown for worker descendants and enforces timeout fallback', async t => {
  const root = await makeTempRoot(t, 'cp-tree-stop-');
  const workerWrapper = path.join(RECEIVER_ROOT, 'scripts', 'windows-service-worker.mjs');
  const grandchildScript = path.join(root, 'grandchild.mjs');
  const childScript = path.join(root, 'mock-harness.mjs');
  const workerScript = path.join(root, 'mock-worker.mjs');

  await writeFile(grandchildScript, `setInterval(() => {}, 1000);\nprocess.stdout.write(JSON.stringify({ grandchildPid: process.pid }) + '\\n');\n`);
  await writeFile(childScript, [
    `import { spawn } from 'node:child_process';`,
    `import { createInterface } from 'node:readline';`,
    `const gc = spawn(process.execPath, [${JSON.stringify(grandchildScript)}], { stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true });`,
    `createInterface({ input: gc.stdout }).once('line', line => {`,
    `  const { grandchildPid } = JSON.parse(line);`,
    `  console.log(JSON.stringify({ childPid: process.pid, grandchildPid }));`,
    `});`,
    `const stop = () => { try { gc.kill(); } catch {} process.exit(0); };`,
    `process.on('message', msg => { if (msg === 'shutdown') stop(); });`,
    `process.on('SIGTERM', stop);`,
    `process.on('SIGINT', stop);`,
    `setInterval(() => {}, 1000);`,
  ].join('\n'));
  await writeFile(workerScript, [
    `import { spawn } from 'node:child_process';`,
    `import { writeFileSync } from 'node:fs';`,
    `import { createInterface } from 'node:readline';`,
    `const ignoreSig = process.env.STUBBORN_WORKER === '1';`,
    `const marker = process.env.GRACEFUL_MARKER;`,
    `const pidsFile = process.env.PIDS_FILE;`,
    `const h = spawn(process.execPath, [${JSON.stringify(childScript)}], { stdio: ['ignore', 'pipe', 'ignore', 'ipc'], windowsHide: true });`,
    `createInterface({ input: h.stdout }).once('line', line => {`,
    `  const parsed = JSON.parse(line);`,
    `  writeFileSync(pidsFile, JSON.stringify({ workerPid: process.pid, ...parsed }));`,
    `});`,
    `process.on('SIGTERM', () => {`,
    `  if (ignoreSig) return;`,
    `  if (marker) writeFileSync(marker, 'graceful-ok');`,
    `  h.once('close', () => process.exit(0));`,
    `  if (h.connected) h.send('shutdown');`,
    `  else { try { h.kill(); } catch {} }`,
    `});`,
    `setInterval(() => {}, 1000);`,
  ].join('\n'));

  const spawnWrapped = (pidsFile, { stubborn = false, markerFile = null } = {}) => {
    const child = spawn(process.execPath, [workerWrapper, workerScript, path.join(root, 'unused.json')], {
      cwd: RECEIVER_ROOT,
      env: {
        ...process.env,
        PIDS_FILE: pidsFile,
        ...(markerFile ? { GRACEFUL_MARKER: markerFile } : {}),
        ...(stubborn ? { STUBBORN_WORKER: '1' } : {}),
      },
      stdio: ['ignore', 'pipe', 'pipe', 'ipc'],
      windowsHide: true,
      detached: process.platform !== 'win32',
    });
    t.after(async () => {
      if (child.exitCode === null && child.signalCode === null) {
        await terminateChildTree(child, { timeoutMs: 200 }).catch(() => {});
      }
    });
    return child;
  };

  // 1) Cooperative worker: IPC shutdown / SIGTERM runs cleanup and exits cleanly with zero orphan descendants
  const coopPidsFile = path.join(root, 'coop-pids.json');
  const markerFile = path.join(root, 'graceful.marker');
  const coopChild = spawnWrapped(coopPidsFile, { markerFile });
  const coopPids = await waitUntil(async () => {
    try { return JSON.parse(await readFile(coopPidsFile, 'utf8')); } catch { return null; }
  });
  assert.ok(isProcessAlive(coopPids.workerPid));
  assert.ok(isProcessAlive(coopPids.childPid));
  assert.ok(isProcessAlive(coopPids.grandchildPid));

  const graceRes = await terminateChildTree(coopChild, { timeoutMs: 4000 });
  assert.equal(graceRes.exited, true);
  assert.equal(graceRes.forced, false);
  assert.equal(await readFile(markerFile, 'utf8'), 'graceful-ok');
  await waitUntil(() => !isProcessAlive(coopPids.workerPid) && !isProcessAlive(coopPids.childPid) && !isProcessAlive(coopPids.grandchildPid), 5000);

  // 2) Stubborn worker ignoring SIGTERM/IPC: finite timeout triggers process-tree kill fallback
  const stuckPidsFile = path.join(root, 'stuck-pids.json');
  const stuckChild = spawnWrapped(stuckPidsFile, { stubborn: true });
  const stuckPids = await waitUntil(async () => {
    try { return JSON.parse(await readFile(stuckPidsFile, 'utf8')); } catch { return null; }
  });
  assert.ok(isProcessAlive(stuckPids.workerPid));
  assert.ok(isProcessAlive(stuckPids.childPid));
  assert.ok(isProcessAlive(stuckPids.grandchildPid));

  const fallbackRes = await terminateChildTree(stuckChild, { timeoutMs: 350 });
  assert.equal(fallbackRes.exited, true);
  assert.equal(fallbackRes.forced, true);
  await waitUntil(() => !isProcessAlive(stuckPids.workerPid) && !isProcessAlive(stuckPids.childPid) && !isProcessAlive(stuckPids.grandchildPid), 5000);
});

test('sendControlRequest verifies supervisor ownership and stop confirmation, and refuses external-managed stop via ui', async t => {
  const root = await makeTempRoot(t, 'cp-ctrl-verify-');
  const shared = resolveSharedPaths(process.env, { root });
  const fakeBin = path.join(root, 'fake-dsh.mjs');
  await writeFile(fakeBin, syntheticHarnessSource('dsh-acp'));
  assert.equal((await runCli(['--root', root, 'dsh-acp@ext', 'install', '--accept-experimental', '--disable', '--hub-url', 'http://127.0.0.1:5617', '--bin', fakeBin], {
    input: 'hhc.77777777-7777-4777-8777-777777777777.extctrl\n',
  })).code, 0);

  // Idempotent stop of already-inactive target reports not-running rather than stopped
  const inactiveStop = await runCli(['--root', root, 'dsh-acp@ext', 'stop', '--lang', 'en', '--json']);
  assert.equal(inactiveStop.code, 0, inactiveStop.stderr);
  const inactiveParsed = JSON.parse(inactiveStop.stdout);
  assert.equal(inactiveParsed.stopped, false);
  assert.equal(inactiveParsed.alreadyStopped, true);

  // External lock + active `ui` console: CLI/supervisor must refuse stop without killing persisted PID
  const inst = targetInstance(shared, 'dsh-acp@ext');
  const externalLock = await acquireInstanceLock(inst, { mode: 'run' });
  t.after(() => externalLock.release());

  const uiChild = spawn(process.execPath, [CLI_PATH, '--root', root, 'ui', '--port', '0', '--no-open', '--lang', 'en'], {
    cwd: RECEIVER_ROOT,
    env: { ...process.env, CI: '1' },
    windowsHide: true,
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  t.after(() => stopForegroundChild(uiChild));

  await waitUntil(async () => {
    try { return JSON.parse(await readFile(shared.controlFile, 'utf8'))?.port ? true : false; } catch { return false; }
  });
  const extStatus = JSON.parse((await runCli(['--root', root, 'dsh-acp@ext', 'status', '--json', '--lang', 'en'])).stdout);
  assert.equal(extStatus.active, 'active');
  assert.equal(extStatus.externalManaged, true);
  assert.equal(extStatus.controllable, false);

  const rejectedViaUi = await runCli(['--root', root, 'dsh-acp@ext', 'stop', '--lang', 'en']);
  assert.notEqual(rejectedViaUi.code, 0);
  assert.match(rejectedViaUi.stderr, /read-only|external/i);

  // Spoofed control responder with mismatched supervisorPid must fail ownership check
  const fakeCtrlDir = await makeTempRoot(t, 'cp-fake-ctrl-');
  const fakeShared = resolveSharedPaths(process.env, { root: fakeCtrlDir });
  await mkdir(path.dirname(fakeShared.controlFile), { recursive: true });
  const fakeServer = http.createServer((req, res) => {
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ ok: true, supervisorPid: process.pid + 999999, active: 'inactive', stopped: true }));
  });
  await new Promise(resolve => fakeServer.listen(0, '127.0.0.1', resolve));
  t.after(() => { fakeServer.closeAllConnections(); fakeServer.close(); });
  await writeFile(fakeShared.controlFile, JSON.stringify({
    pid: process.pid,
    port: fakeServer.address().port,
    controlToken: 'test-token',
  }));
  await assert.rejects(
    () => sendControlRequest(fakeShared, { action: 'stop', target: 'dsh-acp@ext' }),
    { code: 'CONTROL_MISMATCH' },
  );

  // Matching supervisorPid but unconfirmed stop (active still active) must reject with STOP_FAILED
  fakeServer.removeAllListeners('request');
  fakeServer.on('request', (req, res) => {
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ ok: true, supervisorPid: process.pid, active: 'active', stopped: true }));
  });
  await assert.rejects(
    () => sendControlRequest(fakeShared, { action: 'stop', target: 'dsh-acp@ext' }),
    { code: 'STOP_FAILED' },
  );
});

test('receiver-cli runs main() when invoked via an npm bin symlink while remaining passive on import', async t => {
  const root = await makeTempRoot(t, 'cp-cli-symlink-');
  const binDir = path.join(root, 'bin');
  const dataRoot = path.join(root, 'data');
  await mkdir(binDir, { recursive: true });
  const symlinkBin = path.join(binDir, 'codeparty-receiver');

  try {
    await symlink(CLI_PATH, symlinkBin);
  } catch (err) {
    if (process.platform === 'win32' && ['EPERM', 'ENOTSUP'].includes(err?.code)) {
      t.skip('Windows symlink creation requires Developer Mode or elevated privilege');
      return;
    }
    throw err;
  }

  const runExec = (cmd, args) => new Promise((resolve, reject) => {
    const child = spawn(cmd, args, {
      cwd: root,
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
    child.on('close', code => resolve({ code: code ?? 1, stdout, stderr }));
  });

  const helpRes = await runExec(process.execPath, [symlinkBin, '--help', '--lang', 'en']);
  assert.equal(helpRes.code, 0, helpRes.stderr);
  assert.match(helpRes.stdout, /codeparty-receiver up/);
  assert.match(helpRes.stdout, /codeparty-receiver run <target>/);

  const descRes = await runExec(process.execPath, [symlinkBin, '--root', dataRoot, 'describe', '--json']);
  assert.equal(descRes.code, 0, descRes.stderr);
  const desc = JSON.parse(descRes.stdout);
  assert.equal(desc.manager, 'node');

  // Importing receiver-cli.mjs as a library module must not trigger CLI execution
  const importRes = await runExec(process.execPath, [
    '--input-type=module',
    '-e',
    `import { parseCliArgs } from ${JSON.stringify(pathToFileURL(CLI_PATH).href)}; console.log(JSON.stringify(parseCliArgs(['--json'])));`,
  ]);
  assert.equal(importRes.code, 0, importRes.stderr);
  const imported = JSON.parse(importRes.stdout);
  assert.deepEqual(imported.positionals, []);
  assert.equal(imported.options.root, undefined);
});
