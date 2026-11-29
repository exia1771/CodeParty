import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { mkdir, mkdtemp, readFile, realpath, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { test } from 'node:test';
import { initializeConfig, integrationsOf, manager, repo, receiverEnvironment, resolveExecutable, scopedValue,
  targetInstance, tokenName, writeEnvironment } from '../windows-service-config.mjs';
import { serviceName } from '../windows-service-process.mjs';
import { connectionSettings } from '../../common/connection-settings.mjs';
import { collectState, createActions } from '../../ui/server.mjs';

// These integration tests register machine services and require an elevated PowerShell.
const instanceSuffix = 'scm-test-' + randomUUID();
const scmSkip = process.platform !== 'win32' || process.env.HARNESSHUB_TEST_WINDOWS_SCM !== '1';

async function fixture(t) {
  const directory = await mkdtemp(path.join(repo, '.windows-service-test-'));
  t.after(async () => {
    const parent = await realpath(repo);
    const resolved = await realpath(directory);
    assert.equal(path.dirname(resolved), parent);
    assert.ok(path.basename(resolved).startsWith('.windows-service-test-'));
    await rm(directory, { force: true, recursive: true, maxRetries: 3 });
  });
  return directory;
}

test('Windows install uses the selected native file or resolves a generated npm shim to its declared package entry', async t => {
  const directory = await fixture(t);
  const dsh = (await integrationsOf()).find(item => item.program === 'dsh');
  const packageDir = path.join(directory, 'node_modules', '@deepseek-ai', 'dsh');
  const entry = path.join(packageDir, 'cli.mjs');
  const shim = path.join(directory, 'dsh.cmd');
  await mkdir(packageDir, { recursive: true });
  await writeFile(entry, '// Test CLI entry\n');
  await writeFile(path.join(packageDir, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh', bin: { dsh: 'cli.mjs' } }));
  const relative = path.join('node_modules', '@deepseek-ai', 'dsh', 'cli.mjs');
  await writeFile(shim, 'SET dp0=%~dp0\n"%_prog%" "%dp0%\\' + relative + '" %*\n');
  assert.equal(await resolveExecutable(dsh, directory), entry);
  assert.equal(await resolveExecutable(dsh, shim), entry);
  assert.equal(await resolveExecutable(dsh, packageDir), entry);
  const codex = (await integrationsOf()).find(item => item.program === 'codex');
  await assert.rejects(resolveExecutable(codex, entry), /DeepSeek Harness.*codex-app-server/);
  await writeFile(shim, '"%dp0%\\' + relative + '" %*\n');
  await assert.rejects(resolveExecutable(dsh, shim), { code: 'CONFIG_INVALID' });
});

test('saved credentials stay bound to the configured Hub and inherited credentials cannot replace them', async t => {
  const directory = await fixture(t);
  const instance = targetInstance(directory, await integrationsOf(), 'codex-app-server@work');
  const url = 'https://first.invalid/hub';
  const config = { hub: { base_url: url } };
  await writeEnvironment(instance.tokenFile, scopedValue(tokenName, 'synthetic-scoped-token', url));
  const env = await receiverEnvironment(instance, config, {
    HARNESSHUB_TOKEN: 'synthetic-ambient-token', CODEX_HOME: 'wrong-home',
    DEEPSEEK_API_KEY: 'synthetic-ambient-key', NODE_OPTIONS: '--inspect', PATH: 'sys',
  });
  assert.deepEqual(env, { PATH: 'sys', HARNESSHUB_TOKEN: 'synthetic-scoped-token', HARNESSHUB_MANAGED_HUB_URL: url });
  await assert.rejects(receiverEnvironment(instance, { hub: { base_url: 'https://first.invalid/other' } }), { code: 'AUTH_MISSING' });
  await assert.rejects(receiverEnvironment(instance, { hub: { base_url: 'https://second.invalid/hub' } }), { code: 'AUTH_MISSING' });
  assert.equal(serviceName(instance), 'harnesshub-codex-app-server-work');
});

function cli(directory, args, env = {}, input = '') {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [manager, '--root', directory, ...args], {
      env: { ...process.env, CODEX_HOME: path.join(directory, 'local-codex'), HARNESSHUB_RECEIVER_CONSOLE: '0', ...env },
      windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'],
    });
    let output = '';
    child.stdout.on('data', chunk => { output += chunk; });
    child.stderr.on('data', chunk => { output += chunk; });
    child.on('error', reject);
    child.on('close', code => code === 0 ? resolve(output.trim()) : reject(new Error('Windows manager failed: ' + output.trim())));
    child.stdin.on('error', () => {});
    child.stdin.end(input);
  });
}

async function until(action) {
  const deadline = Date.now() + 10_000;
  for (;;) {
    const result = await action();
    if (result) return result;
    if (Date.now() >= deadline) throw new Error('Windows receiver state did not converge.');
    await delay(100);
  }
}

function syntheticHarness(adapter, codexHome = null, allowOwnCodexHome = false) {
  return [
    "import { createInterface } from 'node:readline';",
    'const adapter = ' + JSON.stringify(adapter) + ';',
    'const expectedCodexHome = ' + JSON.stringify(codexHome) + ';',
    'if (process.argv.includes("--version")) { console.log("1.5.14"); process.exit(0); }',
    'if (process.argv.includes("login") && process.argv.includes("status")) { console.log("Logged in using an API key"); process.exit(0); }',
    'if (adapter === "antigravity" && process.env.USERPROFILE !== process.env.HOME) process.exit(5);',
    'if (adapter === "codex-app-server" && !((expectedCodexHome && process.env.CODEX_HOME === expectedCodexHome)',
    '    || (' + Boolean(allowOwnCodexHome) + ' && process.env.CODEX_HOME?.endsWith("codex-home"))',
    '    || (!expectedCodexHome && process.env.CODEX_HOME?.endsWith("codex-home")))) process.exit(5);',
    'if (adapter === "dsh-acp" && !process.env.DSH_HOME?.endsWith("dsh-home")) process.exit(5);',
    'const input = createInterface({ input: process.stdin });',
    'input.on("line", line => {',
    '  const request = JSON.parse(line);',
    '  if (request.id == null) return;',
    '  let result = {};',
    '  if (request.method === "initialize") result = adapter === "codex-app-server"',
    '    ? { userAgent: "codex_cli_rs/0.169.0 synthetic" }',
    '    : { protocolVersion: 1, agentInfo: { name: adapter, version: "1.5.14" }, agentCapabilities: { mcpCapabilities: { http: true } } };',
    '  if (request.method === "account/read") result = { requiresOpenaiAuth: true, account: { type: "apiKey" } };',
    '  if (request.method === "session/new") result = { sessionId: "synthetic" };',
    '  const envelope = adapter === "codex-app-server" ? {} : { jsonrpc: "2.0" };',
    '  process.stdout.write(JSON.stringify({ ...envelope, id: request.id, result }) + "\\n");',
    '});', '',
  ].join('\n');
}

async function loopbackHub(accepted) {
  let calls = 0;
  let rejected = 0;
  const server = createServer((request, response) => {
    const token = request.headers.authorization;
    if (!accepted.has(token)) {
      rejected += 1;
      return response.writeHead(401).end();
    }
    calls += 1;
    const entries = { receiver_reports: true, action_outputs: true, message_lookup: true };
    const payload = request.url === '/api/v1/meta'
      ? { contract_version: 'synthetic-v1', hub_instance_id: '11111111-1111-4111-8111-111111111111', entries }
      : { projects: [] };
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.end(JSON.stringify({ data: payload }));
  });
  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', resolve);
  });
  return {
    url: 'http://127.0.0.1:' + server.address().port,
    get calls() { return calls; },
    get rejected() { return rejected; },
    close() {
      server.closeAllConnections();
      return new Promise(resolve => server.close(resolve));
    },
  };
}

test('service host protocol announces readiness and drains the real receiver worker on stdin EOF',
  { skip: process.platform !== 'win32', timeout: 30000 }, async t => {
    const root = await fixture(t);
    const target = targetInstance(root, await integrationsOf(), 'codex-app-server@host-test');
    const token = 'synthetic-host-protocol';
    const hub = await loopbackHub(new Set(['Bearer ' + token]));
    const program = path.join(root, 'test-codex.mjs');
    await writeFile(program, syntheticHarness(target.integration.name));
    const config = await initializeConfig(target, hub.url, program);
    await writeEnvironment(target.tokenFile, scopedValue(tokenName, token, hub.url));
    await writeFile(target.configFile, JSON.stringify(config));
    await writeFile(target.unitFile, '{"version":2}');
    const child = spawn(process.execPath, [manager, '--root', root, target.target, 'run-service'],
      { windowsHide: true, stdio: ['pipe', 'pipe', 'inherit'] });
    const closed = once(child, 'close');
    try {
      const [line] = await once(child.stdout, 'data');
      assert.equal(line.toString().trim(), 'ready');
      await until(() => hub.calls > 0);
    } finally {
      child.stdin.end();
      await closed;
      await hub.close();
    }
    assert.equal(JSON.parse(await readFile(target.exitFile, 'utf8')).exitStatus, 0);
  });

test('Windows manager installs, starts and stops all three receiver processes on an authenticated loopback Hub',
  { skip: scmSkip, timeout: 180_000 }, async t => {
    const directory = await fixture(t);
    const adapters = await integrationsOf();
    const hub = await loopbackHub(new Set(adapters.map(item => 'Bearer synthetic-' + item.name)));
    const env = { HUB_URL: hub.url };
    try {
      for (const integration of adapters) {
        const target = integration.name + '@' + instanceSuffix;
        const executable = path.join(directory, integration.program + ' program.mjs');
        const previousCalls = hub.calls;
        await writeFile(executable, syntheticHarness(integration.name));
        await cli(directory, [target, 'token'], env, 'synthetic-' + integration.name + '\n');
        if (integration.program === 'dsh') await cli(directory, [target, 'secret', 'DEEPSEEK_API_KEY'], env, 'synthetic-dsh-key\n');
        await cli(directory, [target, 'install', '--accept-experimental'], { ...env, [integration.binVar]: executable });
        await until(async () => (await cli(directory, [target, 'logs'], env)).includes('"event":"connector-started"'));
        const status = JSON.parse(await cli(directory, [target, 'status', '--json'], env));
        assert.equal(status.active, 'active');
        assert.equal(status.autostart, true);
        const instance = targetInstance(directory, adapters, target);
        assert.equal(JSON.parse(await readFile(instance.configFile, 'utf8'))[integration.section].executable, executable);
        const logs = await cli(directory, [target, 'logs'], env);
        assert.doesNotMatch(logs, /synthetic-dsh-key|synthetic-codex-app-server|synthetic-antigravity/);
        assert.ok(hub.calls > previousCalls);
        await cli(directory, [target, 'stop'], env);
        assert.equal(JSON.parse(await cli(directory, [target, 'status', '--json'], env)).active, 'inactive');
      }
    } finally {
      await Promise.allSettled(adapters.map(item => cli(directory, [item.name + '@' + instanceSuffix, 'uninstall'], env)));
      await hub.close();
    }
  });

test('Windows connection settings reject a stale revision and restart with only the new Hub token and state',
  { skip: scmSkip, timeout: 120_000 }, async t => {
    const directory = await fixture(t);
    const firstToken = 'hhc.11111111-1111-4111-8111-111111111111.synthetic-first';
    const secondToken = 'hhc.22222222-2222-4222-8222-222222222222.synthetic-second';
    const first = await loopbackHub(new Set(['Bearer ' + firstToken]));
    const second = await loopbackHub(new Set(['Bearer ' + secondToken]));
    const adapter = 'codex-app-server';
    const targetName = adapter + '@' + instanceSuffix;
    const instance = targetInstance(directory, await integrationsOf(), targetName);
    const programDirectory = path.join(directory, 'new program');
    const firstProgram = path.join(directory, 'codex.mjs');
    const secondProgram = path.join(programDirectory, 'codex.mjs');
    const env = { HUB_URL: first.url, CODEX_BIN: firstProgram, CODEX_HOME: path.join(directory, 'local-codex') };
    const uiEnvironment = { ...process.env, ...env, HARNESSHUB_RECEIVER_HOME: directory, HARNESSHUB_RECEIVER_CONSOLE: '0' };
    const actions = createActions({ env: uiEnvironment });
    try {
      await mkdir(programDirectory);
      await Promise.all([firstProgram, secondProgram].map(file => writeFile(file, syntheticHarness(adapter))));
      const installed = await actions.install({ integration: adapter, instance: instanceSuffix, bin: firstProgram, hubUrl: first.url,
        token: firstToken, acceptExperimental: true });
      assert.equal(installed.ok, true, installed.output);
      await until(async () => (await cli(directory, [targetName, 'logs'], env)).includes('"event":"connector-started"'));
      assert.ok(first.calls > 0);
      const loadConfig = async () => JSON.parse(await readFile(instance.configFile, 'utf8'));
      const old = await loadConfig();
      const expected = connectionSettings(old, 'codex').version;
      const state = await collectState(uiEnvironment);
      assert.equal(state.manager, 'windows');
      const target = state.integrations.find(item => item.name === adapter).targets[0];
      assert.equal(target.connectionVersion, expected);
      assert.equal(target.active, 'active');
      const legacyTokenFile = `HARNESSHUB_TOKEN=${firstToken}\n`;
      for (const previous of [legacyTokenFile, `${legacyTokenFile}HARNESSHUB_MANAGED_HUB_URL=${first.url}/\n`]) {
        await writeFile(instance.tokenFile, previous);
        const retained = await actions.connection({ target: targetName, expectedVersion: expected,
          hubUrl: first.url + '/', executable: firstProgram });
        assert.equal(retained.ok, true, retained.output);
        assert.equal(await readFile(instance.tokenFile, 'utf8'), `${legacyTokenFile}HARNESSHUB_MANAGED_HUB_URL=${first.url}\n`);
        assert.deepEqual(await loadConfig(), old);
      }
      const update = { hubUrl: second.url, executable: programDirectory };
      const settings = { target: targetName, expectedVersion: expected, ...update };
      const missingToken = await actions.connection(settings);
      assert.equal(missingToken.ok, false);
      assert.match(missingToken.output, /Token/);
      assert.deepEqual(await loadConfig(), old);
      const saved = await actions.connection({ ...settings, token: secondToken });
      assert.equal(saved.ok, true, saved.output);
      const changed = await loadConfig();
      assert.equal(changed.hub.base_url, second.url);
      assert.equal(changed.codex.executable, secondProgram);
      assert.notEqual(changed.state_dir, old.state_dir);
      assert.equal(JSON.stringify(changed).includes(secondToken), false);
      assert.equal(second.calls, 0);
      assert.equal(JSON.parse(await cli(directory, [targetName, 'status', '--json'], env)).active, 'active');
      const stale = await actions.connection({ ...settings, token: secondToken });
      assert.equal(stale.ok, false);
      assert.match(stale.output, /重新载入|reload/i);
      await cli(directory, [targetName, 'restart'], env);
      await until(() => second.calls >= 2);
      assert.equal(second.rejected, 0);
    } finally {
      await cli(directory, [targetName, 'uninstall'], env).catch(() => {});
      await Promise.all([first.close(), second.close()]);
    }
  });

test('Windows managed install starts receiver-owned and preserves an explicit follow choice',
  { skip: scmSkip, timeout: 120_000 }, async t => {
    const directory = await fixture(t);
    const name = 'codex-app-server';
    const target = name + '@' + instanceSuffix;
    const hub = await loopbackHub(new Set(['Bearer synthetic-native-home-access']));
    const home = path.join(directory, 'already-configured');
    const binary = path.join(directory, 'test-codex.mjs');
    const nativeConfig = path.join(home, 'config.toml');
    const original = 'model = "existing-model"\n';
    const env = { HUB_URL: hub.url, CODEX_HOME: home };
    const uiEnvironment = { ...process.env, ...env, HARNESSHUB_RECEIVER_HOME: directory, HARNESSHUB_RECEIVER_CONSOLE: '0' };
    try {
      await mkdir(home);
      await writeFile(nativeConfig, original);
      await writeFile(binary, syntheticHarness(name, home, true));
      const actions = createActions({ env: uiEnvironment });
      const result = await actions.install({ integration: name, instance: instanceSuffix, bin: binary, hubUrl: hub.url,
        token: 'synthetic-native-home-access', acceptExperimental: true });
      assert.equal(result.ok, true, result.output);
      await until(async () => (await cli(directory, [target, 'logs'], env)).includes('"event":"connector-started"'));
      assert.ok(hub.calls > 0);
      const state = await collectState(uiEnvironment);
      const receiver = state.integrations.flatMap(item => item.targets).find(item => item.target === target);
      assert.equal(receiver.nativeFollow.follow, null);
      assert.equal(receiver.login?.state, 'signed_in');
      const detected = await actions.nativeFollowInfo(target);
      assert.equal(detected.ok, true, detected.output);
      assert.equal(detected.detected.sources[0]?.home, home);
      const followed = await actions.nativeFollow({ target, follow: { home, profile: null },
        expectedVersion: receiver.nativeFollow.version });
      assert.equal(followed.ok, true, followed.output);
      const after = await collectState(uiEnvironment);
      assert.deepEqual(after.integrations.flatMap(item => item.targets).find(item => item.target === target).nativeFollow.follow,
        { home, profile: null });
      const reinstalled = await actions.install({ integration: name, instance: instanceSuffix, bin: binary, hubUrl: hub.url,
        token: 'synthetic-native-home-access', acceptExperimental: true });
      assert.equal(reinstalled.ok, true, reinstalled.output);
      const preserved = await collectState(uiEnvironment);
      assert.deepEqual(preserved.integrations.flatMap(item => item.targets).find(item => item.target === target).nativeFollow.follow,
        { home, profile: null });
      await assert.rejects(cli(directory, [target, 'logout'], env), /Codex/);
      assert.equal(await readFile(nativeConfig, 'utf8'), original);
    } finally {
      await cli(directory, [target, 'uninstall'], env).catch(() => {});
      await hub.close();
    }
  });
