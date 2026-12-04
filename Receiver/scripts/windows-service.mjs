#!/usr/bin/env node
import { execFile, spawn } from 'node:child_process';
import { mkdir, readdir, realpath, stat, unlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import { nativeCommand } from '../common/native-command.mjs';
import { msg, normalizeLang, parseCliLangArgs, runWithLang, withLangEnv } from '../common/locale.mjs';
import { receiverCredentialPattern } from '../common/receiver-credential.mjs';
import { extensionConfigVersion, normalizeExtensions, saveExtensions } from '../common/extensions.mjs';
import { configuredSettings, saveSettings, settingsVersion } from '../common/runtime-settings.mjs';
import { saveSharedBindings } from '../common/shared-mcp.mjs';
import { saveBrowseRoots } from '../common/browse-roots-cli.mjs';
import { globalCustomEnvConfigFile, readCustomEnvState, saveCustomEnv } from '../common/custom-env.mjs';
import { configuredBrowseRootsState } from '../common/endpoint-profile.mjs';
import { followOf, followVersion, normalizeNativeModels, normalizeSources, saveFollow } from '../common/native-harness.mjs';
import { antigravityEnvironment } from '../antigravity/src/native/environment.mjs';
import { antigravityGoogleSignInSource, antigravityLoginFiles, hasAntigravityWindowsSignIn } from '../antigravity/src/native/sign-in.mjs';
import { desktopExecutable } from '../codex-app-server/src/config.mjs';
import {
  candidates, changeConfig, credentialFile, credentialName, defaultHubUrl, environmentValue, exists, failure, hubUrl,
  initializeConfig, instanceEnvironment, integrationsOf, prepareCodexHome, readEnvironment, readJson,
  receiverEnvironment, receiverRoot, repo, resolveExecutable, scopedValue, secretNames, targetInstance, tokenName,
  stateDirectory, writeEnvironment,
} from './windows-service-config.mjs';
import { recentLogs, registerService, removeService, restart, serviceName, setAutostart, start, status, stop, supervise } from './windows-service-process.mjs';
import { consoleCommand, consolePort, consoleRunKey, consoleRunPath, consoleUpdateNeeded, parseConsoleCommand } from './windows-console.mjs';
import { probeConsole } from './console-handoff.mjs';

const run = promisify(execFile);
const write = message => process.stdout.write(String(message) + '\n');
const printJson = value => write(JSON.stringify(value));

const UI_SERVER = path.join(repo, 'ui', 'server.mjs');
const HANDOFF_SCRIPT = path.join(repo, 'scripts', 'windows-console-handoff.mjs');

async function isElevated() {
  // The page must keep requesting UAC for individual SCM actions. Starting it from an elevated
  // shell would hand its child process an elevated token and silently bypass that prompt.
  try { await run('net.exe', ['session'], { windowsHide: true }); return true; }
  catch { return false; }
}

async function runEntryValue() {
  try {
    const { stdout } = await run('reg.exe', ['query', consoleRunPath, '/v', consoleRunKey], { windowsHide: true });
    return /REG_SZ\s+(.*)$/m.exec(stdout)?.[1]?.trim() ?? null;
  } catch { return null; }
}

async function writeRunEntry(value) {
  await run('reg.exe', ['add', consoleRunPath, '/v', consoleRunKey, '/t', 'REG_SZ', '/d', value, '/f'], { windowsHide: true });
}

async function safeWriteRunEntry(value) {
  try { await writeRunEntry(value); return true; }
  catch { return false; }
}

async function removeRunEntry() {
  await run('reg.exe', ['delete', consoleRunPath, '/v', consoleRunKey, '/f'], { windowsHide: true }).catch(() => {});
}

function startHandoffWatcher(environment, port, hubUrl, lang) {
  // Only a normal-token process may create the background page; an elevated helper would hand the
  // UI an elevated token and bypass UAC. The watcher waits at most five minutes and exits on its
  // own if the port is taken by something else.
  const child = spawn(process.execPath, [
    HANDOFF_SCRIPT, '--port', String(port), '--server', UI_SERVER, '--node', process.execPath,
    ...(hubUrl ? ['--hub-url', hubUrl] : []), ...(lang ? ['--lang', lang] : []),
  ], { cwd: repo, detached: true, stdio: 'ignore', windowsHide: true, env: environment });
  child.unref();
}

function consoleSettings(environment, existing, fallbackHubUrl = null) {
  const saved = parseConsoleCommand(existing);
  return {
    port: consolePort(environmentValue(environment, 'UI_PORT') ?? saved?.port),
    hubUrl: environmentValue(environment, 'HUB_URL') ?? saved?.hubUrl ?? fallbackHubUrl ?? null,
    lang: environmentValue(environment, 'HARNESSHUB_LANG') ?? saved?.lang ?? null,
  };
}

async function isTemporaryCheckout() {
  // repo is Receiver/: a linked worktree has its .git file at the repository top (one level up),
  // or wherever `git rev-parse --show-toplevel` reports. A long-lived Run entry must not point at
  // any of those or at a temp path that will be deleted.
  const candidates = [repo, path.dirname(repo)];
  try {
    const { stdout } = await run('git', ['-C', repo, 'rev-parse', '--show-toplevel'], { windowsHide: true });
    if (stdout.trim()) candidates.push(stdout.trim());
  } catch { /* git is optional in a release checkout */ }
  for (const candidate of candidates) {
    if ((await stat(path.join(candidate, '.git')).catch(() => null))?.isFile()) return true;
  }
  const resolved = path.resolve(repo).toLowerCase();
  const temporary = path.resolve(os.tmpdir()).toLowerCase();
  return resolved === temporary || resolved.startsWith(temporary + path.sep);
}

async function ensureConsole(environment, { quiet = false, fallbackHubUrl = null } = {}) {
  if (environmentValue(environment, 'HARNESSHUB_RECEIVER_CONSOLE') === '0') return null;
  if (await isTemporaryCheckout() && environmentValue(environment, 'HARNESSHUB_RECEIVER_CONSOLE_ALLOW_WORKTREE') !== '1') {
    if (!quiet) write(msg('当前是临时检出或 Git worktree：不登记长期管理页登录项。用 "node scripts/windows-service.mjs ui" 前台打开，或从稳定检出安装。', 'This is a temporary checkout or Git worktree: no long-lived console sign-in entry was registered. Run "node scripts/windows-service.mjs ui" in the foreground, or install from a stable checkout.'));
    return 'temporary';
  }
  const existing = await runEntryValue();
  const settings = consoleSettings(environment, existing, fallbackHubUrl);
  const { port } = settings;
  let normalizedHub = null;
  if (settings.hubUrl) {
    try { normalizedHub = hubUrl(settings.hubUrl); }
    catch {
      write(msg('HUB_URL 无效：未写入管理页登录项。请使用不带账号、查询参数或片段的 HTTP/HTTPS 地址。', 'Invalid HUB_URL: the console sign-in entry was not written. Use an HTTP/HTTPS address without credentials, query parameters, or fragments.'));
      return 'invalid';
    }
  }
  const lang = normalizeLang(settings.lang);
  const command = consoleCommand({ node: process.execPath, server: UI_SERVER, port, hubUrl: normalizedHub, lang });
  const url = `http://127.0.0.1:${port}/`;
  if (await probeConsole(port) === 'ours') {
    if (consoleUpdateNeeded(existing, command) && !await safeWriteRunEntry(command)) {
      if (!quiet) write(msg(`管理页正在运行，但无法写入登录自启项；关闭页面后请重新执行 start/install。`, `The console is running, but its sign-in entry could not be written; run start/install again after closing it.`));
      return 'error';
    }
    if (await isElevated()) {
      if (!quiet) write(msg(`管理页正在运行：${url}。已登记登录自启；当前是管理员权限，未派生子进程。关闭该页面后，普通权限运行 "node scripts/windows-service.mjs <目标> start" 或重新登录即可由后台页接管（不会结束当前页面）。`, `The console is running: ${url}. The sign-in entry is registered; this shell is elevated, so no child process was started. After closing that page, run "node scripts/windows-service.mjs <target> start" as a normal user or sign in again and the background page takes over (the current page is not stopped).`));
      return 'running';
    }
    try {
      startHandoffWatcher(environment, port, normalizedHub, lang);
      if (!quiet) write(msg(`管理页正在运行：${url}。已登记登录自启，并启动有界接管：关闭该前台页面后，最多 5 分钟内由后台页接管；不会结束当前页面。`, `The console is running: ${url}. The sign-in entry is registered and a bounded hand-off was started: after you close that foreground page, a background page takes over within five minutes; the current page is not stopped.`));
      return 'handoff';
    } catch {
      if (!quiet) write(msg(`管理页正在运行：${url}。已登记登录自启；关闭页面后重新执行 start/install 或重新登录即可接管。`, `The console is running: ${url}. The sign-in entry is registered; after closing it, run start/install again or sign in again to take over.`));
      return 'running';
    }
  }
  // Never stop or replace whatever owns the port: it may be the user's own foreground page.
  if (await portOpen(port)) {
    if (!quiet) write(msg(`端口 ${port} 已被其他程序占用；未结束它，也没有另开管理页。可打开 ${url} 确认，或设置 UI_PORT 后重试。`, `Port ${port} is used by another program; it was left alone and no second console was opened. Open ${url} to check, or set UI_PORT and retry.`));
    return 'busy';
  }
  if (!await safeWriteRunEntry(command)) {
    if (!quiet) write(msg('无法写入管理页的登录自启项；接收端服务本身不受影响。', 'Could not write the console sign-in entry; the receiver service is unaffected.'));
    return 'error';
  }
  if (await isElevated()) {
    if (!quiet) write(msg(`已登记登录时启动管理页（${url}）；当前是管理员权限，没有直接启动它，以免网页越过 UAC。普通权限运行 "node scripts/windows-service.mjs ui"，或下次登录后打开。`, `Registered the console for sign-in (${url}); this shell is elevated, so it was not started here to keep the page from bypassing UAC. Run "node scripts/windows-service.mjs ui" as a normal user, or open it after the next sign-in.`));
    return 'elevated';
  }
  const child = spawn(process.execPath, [UI_SERVER, '--no-open', '--port', String(port), ...(hubUrl ? ['--hub-url', hubUrl] : []), ...(lang ? ['--lang', lang] : [])], {
    cwd: repo, detached: true, stdio: 'ignore', windowsHide: true, env: environment,
  });
  child.unref();
  if (!quiet) write(msg(`管理页已随接收端服务启动：${url}`, `Management console started with the receiver service: ${url}`));
  return 'started';
}

async function consoleState(environment) {
  const existing = await runEntryValue();
  const { port } = consoleSettings(environment, existing);
  return { port, running: await probeConsole(port) === 'ours', url: `http://127.0.0.1:${port}/` };
}

async function installedCount(root) {
  const entries = await readdir(root, { withFileTypes: true }).catch(error => {
    if (error.code === 'ENOENT') return [];
    throw error;
  });
  let count = 0;
  for (const entry of entries) {
    if (entry.isDirectory() && await exists(path.join(root, entry.name, 'config', 'installed.json'))) count += 1;
  }
  return count;
}

async function stdin() {
  if (process.stdin.isTTY) throw failure('CONFIG_INVALID', msg('请通过管理页填写，或在标准输入中提供所需内容。', 'Use the management page or provide input via stdin.'));
  process.stdin.setEncoding('utf8');
  let input = '';
  for await (const chunk of process.stdin) {
    input += chunk;
    if (Buffer.byteLength(input) > 256 * 1024) throw failure('CONFIG_INVALID', msg('输入内容过长。', 'Input is too long.'));
  }
  return input.trim();
}

async function secretInput() {
  const input = await stdin();
  if (input.length < 1 || input.length > 8192 || /[\u0000-\u001f\u007f]/.test(input)) {
    throw failure('CONFIG_INVALID', msg('凭据格式无效。', 'Invalid credential format.'));
  }
  return input;
}

async function requireInstalled(instance) {
  if (!await exists(instance.unitFile)) throw failure('CONFIG_INVALID', msg('该接收端尚未安装。', 'Receiver instance is not installed.'));
  const config = await readJson(instance.configFile);
  if (!config) throw failure('CONFIG_INVALID', msg('接收端配置文件不存在。', 'Receiver configuration file does not exist.'));
  return config;
}

async function installedInstances(root, integrations) {
  const directories = await readdir(root, { withFileTypes: true }).catch(error => {
    if (error.code === 'ENOENT') return [];
    throw error;
  });
  const instances = [];
  for (const entry of directories) {
    if (!entry.isDirectory()) continue;
    let instance;
    try { instance = targetInstance(root, integrations, entry.name); } catch { continue; }
    if (await exists(instance.unitFile)) instances.push(instance);
  }
  return instances;
}

async function describe(root, integrations, url) {
  write(['hub', url].join('\t'));
  write(['credential', credentialFile(root)].join('\t'));
  write('systemd\tno');
  write('manager\twindows');
  const instances = await installedInstances(root, integrations);
  for (const integration of integrations) {
    write(['integration', integration.name, integration.description, integration.secrets.join(' '),
      integration.login.join(' '), integration.binVar, integration.experimental, integration.native.join(' ')].join('\t'));
    for (const instance of instances.filter(item => item.integration === integration)) {
      write(['target', instance.target, serviceName(instance), instance.configDir, instance.dataDir, ''].join('\t'));
    }
  }
}

async function manageAll(root, integrations, action, environment) {
  if (action !== 'restart' && action !== 'status') throw failure('CONFIG_INVALID', msg('用法：node scripts/windows-service.mjs all restart|status', 'Usage: node scripts/windows-service.mjs all restart|status'));
  const instances = await installedInstances(root, integrations);
  if (!instances.length) throw failure('CONFIG_INVALID', msg('还没有安装任何接收端实例。', 'No receiver instances are installed yet.'));
  for (const instance of instances) {
    try {
      if (action === 'restart') {
        await requireInstalled(instance);
        await restart(instance);
      }
      printJson({ target: instance.target, service: serviceName(instance), ...await status(instance) });
    } catch (error) {
      process.exitCode = 1;
      process.stderr.write(`${instance.target} ${error.status === 400 ? error.message : msg('无法完成接收端操作。', 'Could not complete the receiver operation.')}\n`);
    }
  }
  if (action === 'restart') {
    const first = await readJson(instances[0].configFile).catch(() => null);
    await ensureConsole(environment, { quiet: true, fallbackHubUrl: first?.hub?.base_url ?? null });
  }
}

async function markRestart(instance, reason = 'config') {
  await mkdir(instance.configDir, { recursive: true, mode: 0o700 });
  await writeFile(instance.restartFile, JSON.stringify({ at: Date.now(), reason }) + '\n', { mode: 0o600 }).catch(() => {});
}

/** Applies a change now, or keeps the old process and records that a manual restart is needed. */
async function refreshRunning(instance, reason = 'config') {
  if ((await status(instance)).active !== 'active') return;
  if (process.env.HARNESSHUB_NO_RESTART === '1') {
    await markRestart(instance, process.env.HARNESSHUB_RESTART_REASON || reason);
    return;
  }
  await restart(instance);
}

async function saveToken(instance, token) {
  const config = await readJson(instance.configFile);
  // A first install may stage a token before the address has been selected. It cannot run until
  // install validates the final address and commits the scope.
  const provided = environmentValue(process.env, 'HUB_URL');
  const url = config ? hubUrl(config.hub.base_url) : provided ? hubUrl(provided) : null;
  await writeEnvironment(instance.tokenFile, scopedValue(tokenName, token, url));
  await refreshRunning(instance);
}

async function install(instance, flags, defaultUrl, environment) {
  const installed = await changeConfig(instance, async config => {
    if (config) {
      await receiverEnvironment(instance, config);
      return config;
    }
    if (instance.integration.experimental && !flags.includes('--accept-experimental')) {
      throw failure('CONFIG_INVALID', msg('安装之前请确认实验性接入说明。', 'Accept the experimental integration notice before installing.'));
    }
    const executable = await resolveExecutable(instance.integration, environmentValue(process.env, instance.integration.binVar));
    const next = await initializeConfig(instance, defaultUrl, executable);
    const token = await readEnvironment(instance.tokenFile);
    if (token[tokenName] && !token.HARNESSHUB_MANAGED_HUB_URL) {
      await writeEnvironment(instance.tokenFile, scopedValue(tokenName, token[tokenName], defaultUrl));
    }
    await receiverEnvironment(instance, next);
    return next;
  });
  await registerService(instance);
  if (flags.includes('--autostart')) await setAutostart(instance, true);
  await start(instance);
  write(msg('接收端已安装。可在管理页查看连接状态。', 'Receiver installed. Check connection status in the management UI.'));
  await ensureConsole(environment, { fallbackHubUrl: installed?.hub?.base_url ?? null });
}

async function setSecret(instance, name, value) {
  const config = await readJson(instance.configFile);
  const names = await secretNames(instance, config);
  if (!names.has(name)) throw failure('CONFIG_INVALID', msg('该接收端没有声明这个密钥。', 'This receiver does not declare that secret.'));
  // Keys are secret custom-env entries so the Keys and Environment sections edit one value.
  const state = await readCustomEnvState(instance.configFile, { declaredSecrets: [...names] });
  const entries = state.entries
    .filter(entry => entry.name !== name)
    .map(entry => (entry.secret
      ? { name: entry.name, secret: true, keep: true }
      : { name: entry.name, secret: false, value: entry.value }));
  if (value) entries.push({ name, secret: true, value });
  await saveCustomEnv(instance.configFile, state.version, { entries }, {
    declaredSecrets: [...names, ...(config?.hub?.token_env ? [config.hub.token_env] : []),
      ...(config?.hub?.credential_env ? [config.hub.credential_env] : []),
      ...(config?.dsh?.api_key_env ? [config.dsh.api_key_env] : []),
      ...(config?.minimax?.api_key_env ? [config.minimax.api_key_env] : [])],
  });
  const values = await readEnvironment(instance.secretsFile);
  if (Object.hasOwn(values, name)) {
    delete values[name];
    await writeEnvironment(instance.secretsFile, values);
  }
  await markRestart(instance, 'secret');
}

async function configureProxy(instance, action) {
  if (action === 'clear') {
    await removeFile(instance.proxyFile);
    await refreshRunning(instance);
    return write(msg('代理已清除。', 'Proxy cleared.'));
  }
  if (action !== 'set') throw failure('CONFIG_INVALID', msg('请选择设置或清除代理。', 'Specify set or clear for proxy configuration.'));
  const [raw, extra = '', ...rest] = (await stdin()).split(/\r?\n/);
  let url;
  try { url = new URL(raw); } catch { throw failure('CONFIG_INVALID', msg('代理地址格式无效。', 'Invalid proxy URL format.')); }
  if (rest.length || !['http:', 'https:', 'socks5:', 'socks5h:'].includes(url.protocol) || !url.hostname
      || !['/', ''].includes(url.pathname) || url.search || url.hash || !/^[a-z0-9.*,:_\[\]-]*$/i.test(extra)) {
    throw failure('CONFIG_INVALID', msg('代理地址或直连地址格式无效。', 'Invalid proxy URL or bypass address list.'));
  }
  const config = await requireInstalled(instance);
  const noProxy = [...new Set(['127.0.0.1', 'localhost', '::1', new URL(config.hub.base_url).hostname, ...extra.split(',').filter(Boolean)])];
  await writeEnvironment(instance.proxyFile, {
    HTTP_PROXY: url.href, HTTPS_PROXY: url.href, ALL_PROXY: url.href, NO_PROXY: noProxy.join(','),
    ...(['http:', 'https:'].includes(url.protocol) ? { NODE_USE_ENV_PROXY: '1' } : {}),
  });
  await refreshRunning(instance);
  write(msg('代理已保存。', 'Proxy saved.'));
}

async function dedicatedHome(instance, config) {
  const section = instance.integration.section;
  const expected = await realpath(path.join(instance.dataDir, section + '-home'));
  const actual = await realpath(config[section].home);
  if (actual.toLowerCase() !== expected.toLowerCase()) throw failure('CONFIG_INVALID', msg('登录需要接收端自己的专用目录。', 'Sign-in requires the receiver\'s dedicated home directory.'));
  return expected;
}

function authenticate(executable, args, env, input = null) {
  const command = nativeCommand(executable, args);
  return new Promise((resolve, reject) => {
    const child = spawn(command.file, command.args, { env, windowsHide: true,
      stdio: input === null ? 'inherit' : ['pipe', 'ignore', 'ignore'] });
    child.once('error', () => reject(failure('PROCESS_EXIT', msg('无法启动 Harness 登录程序。', 'Unable to launch the Harness sign-in program.'))));
    child.once('close', code => resolve(code === 0));
    if (input !== null) {
      child.stdin.on('error', () => {});
      child.stdin.end(input + '\n');
    }
  });
}

async function removeFile(file) {
  await unlink(file).catch(error => { if (error.code !== 'ENOENT') throw error; });
}

async function loginAction(instance, config, action, method) {
  const section = instance.integration.section;
  if (section === 'codex' && followOf(config)) {
    if (action === 'login-status') return write(msg('none\t跟随本机配置', 'none\tFollow native setup'));
    throw failure('CONFIG_INVALID', msg('当前使用本机 Codex 配置，请在 Codex 自身管理登录。', 'Using local Codex configuration; manage sign-in within Codex directly.'));
  }
  if (!instance.integration.login.length) {
    if (action === 'login-status') return write('none\t');
    throw failure('CONFIG_INVALID', msg('此 Harness 使用模型密钥。', 'This Harness uses a model API key.'));
  }
  const home = await dedicatedHome(instance, config);
  const env = await instanceEnvironment(instance, config);
  const executable = config[section].executable;
  if (section === 'minimax') {
    const apiKeyEnv = config.minimax?.api_key_env ?? 'MINIMAX_API_KEY';
    const region = config.minimax?.region ?? null;
    const { buildMcodeEnv, ensureIsolatedHome } = await import('../minimax-code/src/native/environment.mjs');
    const { readMinimaxAuthState, verifyAuthReady, writeEnvRefConfigYaml, clearApiKeyConfigYaml, clearIsolatedAuth } = await import('../minimax-code/src/native/sign-in.mjs');
    await ensureIsolatedHome(home);
    const mcodeEnv = buildMcodeEnv({ home, baseEnv: env, region, apiKeyEnv });
    if (action === 'login-status') {
      try {
        const readiness = await verifyAuthReady({ home, env: mcodeEnv, apiKeyEnv, region, executable });
        if (readiness.method === 'oauth:cn') return write(msg('signed_in	MiniMax 中国版账号', 'signed_in	MiniMax CN account'));
        if (readiness.method === 'oauth:en') return write(msg('signed_in	MiniMax Global 账号', 'signed_in	MiniMax Global account'));
        if (readiness.method === 'api_key' || readiness.method === 'api_key_env') return write('signed_in	API Key');
        if (readiness.method.startsWith('provider:')) return write(msg('signed_in	自定义模型来源', 'signed_in	Custom provider'));
        return write(msg('signed_in	已登录', 'signed_in	Signed in'));
      } catch {
        return write('signed_out	');
      }
    }
    if (action === 'logout') {
      const globalEnv = await readCustomEnvState(globalCustomEnvConfigFile(instance.root)).catch(() => ({ entries: [] }));
      if ((globalEnv.entries ?? []).some(entry => entry.name === apiKeyEnv)) {
        throw failure('SHARED_ENV_KEY', msg(
          `${apiKeyEnv} 仍由 Receiver 全局环境变量提供；请先在全局环境变量中删除，再退出此实例。`,
          `${apiKeyEnv} is still supplied by the receiver-wide environment; remove it from the global environment before signing out this instance.`,
        ));
      }
      await authenticate(executable, ['logout'], mcodeEnv).catch(() => false);
      await setSecret(instance, apiKeyEnv, '');
      await clearIsolatedAuth(home);
      const after = await readMinimaxAuthState(home, mcodeEnv);
      if (after.oauthRegions.length) {
        throw failure('AUTH_REQUIRED', msg('MiniMax 退出命令已返回，但隔离 home 中仍检测到账号授权；未确认退出，请重试。', 'The MiniMax sign-out command returned but account authorization is still present in the isolated home; sign-out is unconfirmed. Retry.'));
      }
    } else if (method === 'api_key') {
      const key = (await secretInput()).replace(/\s+/g, '');
      if (!key) throw failure('CONFIG_INVALID', msg('没有收到 MiniMax API Key。', 'No MiniMax API key received.'));
      await setSecret(instance, apiKeyEnv, key);
      const ready = await verifyAuthReady({ home, env: { ...mcodeEnv, [apiKeyEnv]: key, MINIMAX_API_KEY: key }, apiKeyEnv, region, executable }).catch(() => null);
      if (!ready) throw failure('AUTH_REQUIRED', msg('API Key 已保存，但隔离环境未通过认证校验；请检查 home 与密钥名。', 'The API key was saved but the isolated environment did not validate it; check the home and key name.'));
      await writeEnvRefConfigYaml(home, apiKeyEnv);
    } else {
      if (!await authenticate(executable, ['login', '--region', method === 'global' ? 'global' : 'cn'], mcodeEnv)) {
        throw failure('AUTH_REQUIRED', msg('MiniMax 登录操作未完成。', 'MiniMax sign-in did not complete.'));
      }
      const after = await readMinimaxAuthState(home, mcodeEnv);
      const wanted = method === 'global' ? 'en' : 'cn';
      if (!after.oauthRegions.includes(wanted)) {
        throw failure('AUTH_REQUIRED', msg('MiniMax 登录命令已返回，但隔离 home 中未检测到对应区域的新授权；未确认登录，请重试。', 'The MiniMax sign-in command returned but no authorization for the selected region was detected in the isolated home; sign-in is unconfirmed. Retry.'));
      }
      // Only a confirmed account switch replaces the previous API-key mode and
      // makes the selected region explicit for status and the next launch.
      // Re-read under the settings lock so a save made during the browser
      // sign-in is not overwritten.
      let previousRegion = null;
      try {
        await changeConfig(instance, async current => {
          if (current?.minimax?.home !== config.minimax?.home || current?.minimax?.executable !== config.minimax?.executable) {
            throw new Error(msg('登录期间实例 home 或程序已变更。', 'The instance home or program changed during sign-in.'));
          }
          previousRegion = current.minimax?.region ?? null;
          return { ...current, minimax: { ...current.minimax, region: method } };
        });
        try {
          await clearApiKeyConfigYaml(home);
        } catch (error) {
          await changeConfig(instance, async current => ({
            ...current, minimax: { ...current.minimax, region: previousRegion },
          })).catch(() => {});
          throw error;
        }
      } catch (error) {
        throw failure('AUTH_REQUIRED', msg(`MiniMax 授权已确认，但切换活动账号配置失败：${error.message}`, `MiniMax authorization was confirmed but switching the active account configuration failed: ${error.message}`));
      }
    }
  } else if (section === 'codex') {
    const file = (await desktopExecutable(executable)).executable;
    await prepareCodexHome(home);
    env.CODEX_HOME = home;
    if (action === 'login-status') {
      const command = nativeCommand(file, ['login', 'status']);
      const result = await run(command.file, command.args, { env, timeout: 8000, windowsHide: true }).catch(() => null);
      return write(result ? msg('signed_in\t已登录', 'signed_in\tSigned in') : 'signed_out\t');
    }
    const statusCommand = nativeCommand(file, ['login', 'status']);
    const signedIn = () => run(statusCommand.file, statusCommand.args, { env, timeout: 8000, windowsHide: true }).then(() => true).catch(() => false);
    const authFile = path.join(home, 'auth.json');
    const authBefore = await stat(authFile).catch(() => null);
    const args = action === 'logout' ? ['logout'] : ['login'];
    if (method === 'device') args.push('--device-auth');
    if (method === 'api_key') args.push('--with-api-key');
    const input = method === 'api_key' ? await secretInput() : null;
    if (!await authenticate(file, args, env, input)) throw failure('AUTH_REQUIRED', msg('Codex 登录操作未完成。', 'Codex sign-in did not complete.'));
    if (action === 'login') {
      const authAfter = await stat(authFile).catch(() => null);
      const changed = Boolean(authAfter) && (!authBefore || authAfter.mtimeMs !== authBefore.mtimeMs || authAfter.size !== authBefore.size);
      if (!await signedIn() || !changed) {
        throw failure('AUTH_REQUIRED', msg('登录命令已返回，但未确认 Codex 新凭据；请重试或检查 CODEX_HOME。', 'The sign-in command returned but the new Codex credential could not be confirmed; retry or check CODEX_HOME.'));
      }
    }
    if (action === 'logout' && await signedIn()) {
      throw failure('AUTH_REQUIRED', msg('退出命令已返回，但 Codex 仍显示已登录；未确认退出。', 'The sign-out command returned but Codex still reports signed in; sign-out is unconfirmed.'));
    }
  } else {
    const files = antigravityLoginFiles(home);
    if (action === 'login-status') {
      if (env.GEMINI_API_KEY || env.GOOGLE_API_KEY) return write('signed_in\tGemini API Key');
      const source = await antigravityGoogleSignInSource(home);
      if (source === 'windows_credential_manager') {
        return write(msg('signed_in\tGoogle 账号（Windows 凭据管理器）', 'signed_in\tGoogle account (Windows Credential Manager)'));
      }
      return write(source === 'profile' ? msg('signed_in\tGoogle 账号', 'signed_in\tGoogle account') : 'signed_out\t');
    }
    if (action === 'logout' && !env.GEMINI_API_KEY && !env.GOOGLE_API_KEY && await hasAntigravityWindowsSignIn()) {
      throw failure('SHARED_SIGN_IN', msg(
        '此 Google 登录由 Windows 凭据管理器共享。请在 Antigravity CLI 内运行 /logout。',
        'This Google sign-in is shared through Windows Credential Manager. Run /logout in the Antigravity CLI.',
      ));
    }
    if (action === 'logout') {
      const globalEnv = await readCustomEnvState(globalCustomEnvConfigFile(instance.root)).catch(() => ({ entries: [] }));
      if ((globalEnv.entries ?? []).some(entry => /^(GEMINI|GOOGLE)_API_KEY$/i.test(entry.name))) {
        throw failure('SHARED_ENV_KEY', msg(
          'GEMINI_API_KEY 仍由 Receiver 全局环境变量提供；请先在全局环境变量中删除，再退出此实例。',
          'GEMINI_API_KEY is still supplied by the receiver-wide environment; remove it from the global environment before signing out this instance.',
        ));
      }
    }
    if (action === 'login' && method === 'api_key') {
      await setSecret(instance, 'GEMINI_API_KEY', await secretInput());
      await setSecret(instance, 'GOOGLE_API_KEY', '');
    } else {
      if (action !== 'logout') {
        const globalEnv = await readCustomEnvState(globalCustomEnvConfigFile(instance.root)).catch(() => ({ entries: [] }));
        if ((globalEnv.entries ?? []).some(entry => /^(GEMINI|GOOGLE)_API_KEY$/i.test(entry.name))) {
          throw failure('SHARED_ENV_KEY', msg(
            'GEMINI_API_KEY 仍由 Receiver 全局环境变量提供；请先在全局环境变量中删除，再用 Google 账号登录。',
            'GEMINI_API_KEY is still supplied by the receiver-wide environment; remove it from the global environment before signing in with Google.',
          ));
        }
        delete env.GEMINI_API_KEY;
        delete env.GOOGLE_API_KEY;
        const args = ['acp', '--disable-telemetry', '--gemini-dir', path.join(home, '.gemini'), '--app-data-dir', 'antigravity-cli', '--login'];
        const before = await Promise.all(files.map(file => stat(file).catch(() => null)));
        if (!await authenticate(executable, args, antigravityEnvironment(home, env))) {
          throw failure('AUTH_REQUIRED', msg('Antigravity 登录操作未完成。', 'Antigravity sign-in did not complete.'));
        }
        const after = await Promise.all(files.map(file => stat(file).catch(() => null)));
        const fresh = after.some((info, index) => info?.isFile() && info.size > 0
          && (!before[index] || info.mtimeMs !== before[index].mtimeMs || info.size !== before[index].size));
        if (!fresh) {
          throw failure('AUTH_REQUIRED', msg(
            '登录命令已返回，但未确认写入新凭据；旧授权已保留，请重试或检查 Antigravity 登录状态。',
            'The sign-in command returned but a newly written credential could not be confirmed; the previous authorization was kept. Retry or check Antigravity sign-in status.',
          ));
        }
      }
      await setSecret(instance, 'GEMINI_API_KEY', '');
      await setSecret(instance, 'GOOGLE_API_KEY', '');
    }
    if (action === 'logout' || method === 'api_key') await Promise.all(files.map(removeFile));
  }
  if (action === 'login') await refreshRunning(instance, 'login');
  if (action === 'logout') await refreshRunning(instance, 'logout');
  write(action === 'logout' ? msg('已退出登录。', 'Signed out.') : msg('登录已完成。', 'Sign-in completed.'));
}

async function nativeInfo(instance, config, action) {
  const env = withLangEnv(await instanceEnvironment(instance, config));
  if (action === 'detect' && instance.integration.section === 'codex') {
    const configured = environmentValue(process.env, 'CODEX_HOME');
    if (configured) env.CODEX_HOME = configured;
  }
  const script = path.join(repo, instance.integration.name, instance.integration.nativeEntry);
  const { stdout } = await run(process.execPath, [script, action, instance.configFile], {
    env, windowsHide: true, timeout: 120_000, maxBuffer: 1024 * 1024,
  });
  return JSON.parse(stdout);
}

async function updateConnection(instance, expectedVersion, value) {
  const { connectionSettings, retainedAccessToken, validateConnectionUpdate } = await import('../common/connection-settings.mjs');
  let oldToken = null;
  let newToken = null;
  await changeConfig(instance, async current => {
    const section = instance.integration.section;
    if (connectionSettings(current, section)?.version !== expectedVersion) {
      throw failure('SETTINGS_CONFLICT', msg('连接设置已改变，请重新载入后保存。', 'Connection settings have changed; reload and save again.'));
    }
    let update;
    try { update = validateConnectionUpdate(current, section, expectedVersion, value); }
    catch (error) { throw failure('CONFIG_INVALID', error.message); }
    const executable = await resolveExecutable(instance.integration, update.executable);
    const saved = await readEnvironment(instance.tokenFile);
    const recordedUrl = saved.HARNESSHUB_MANAGED_HUB_URL;
    const token = update.token ?? retainedAccessToken(saved[tokenName], recordedUrl, update.hubUrl);
    if (token && (update.token || recordedUrl !== update.hubUrl)) {
      oldToken = saved;
      newToken = scopedValue(tokenName, token, update.hubUrl);
    }
    return { ...current, hub: { ...current.hub, base_url: update.hubUrl },
      [section]: { ...current[section], executable },
      ...(update.changedHub ? { state_dir: stateDirectory(instance, update.hubUrl) } : {}) };
  }, {
    beforeSave: async () => { if (newToken) await writeEnvironment(instance.tokenFile, newToken); },
    rollback: async () => {
      if (oldToken) {
        if (Object.keys(oldToken).length) await writeEnvironment(instance.tokenFile, oldToken);
        else await removeFile(instance.tokenFile);
      }
    },
  });
  write(msg('连接设置已保存。请重启接收端以应用。', 'Connection settings saved. Restart the receiver to apply changes.'));
}

async function targetCommand(instance, action, args, defaultUrl, environment) {
  const { integration } = instance;
  if (action === 'candidates') {
    const found = await candidates(integration);
    for (const file of found) write(file + '\tWindows ' + integration.program);
    return;
  }
  if (action === 'resolve-program') return write(await resolveExecutable(integration, args[0]));
  if (action === 'install') return install(instance, args, defaultUrl, environment);
  if (action === 'token') {
    await saveToken(instance, await secretInput());
    return write(msg('接入 Token 已保存。', 'Connector token saved.'));
  }
  if (action === 'secret') {
    await setSecret(instance, args[0], await secretInput());
    await refreshRunning(instance, 'secret');
    return write(msg('密钥已保存。', 'Secret saved.'));
  }
  if (action === 'run-service') {
    if (await exists(instance.unitFile)) await supervise(instance);
    return;
  }
  const config = await requireInstalled(instance);
  switch (action) {
    case 'status': return printJson(await status(instance));
    case 'logs': return write(await recentLogs(instance, args[0] === '--history' ? 400 : 200));
    case 'start':
      await start(instance);
      write(msg('已启动接收端。', 'Receiver started.'));
      await ensureConsole(environment, { quiet: true, fallbackHubUrl: config?.hub?.base_url ?? null });
      return;
    case 'stop': await stop(instance); return write(msg('已停止接收端。', 'Receiver stopped.'));
    case 'restart':
      await restart(instance);
      write(msg('已重启接收端。', 'Receiver restarted.'));
      await ensureConsole(environment, { quiet: true, fallbackHubUrl: config?.hub?.base_url ?? null });
      return;
    case 'autostart': {
      if (!['enable', 'disable'].includes(args[0])) throw failure('CONFIG_INVALID', msg('请选择开启或关闭开机自启动。', 'Specify enable or disable for autostart.'));
      await setAutostart(instance, args[0] === 'enable');
      return write(args[0] === 'enable' ? msg('已开启开机自启动。', 'Autostart enabled.') : msg('已关闭开机自启动。', 'Autostart disabled.'));
    }
    case 'uninstall': {
      await removeService(instance);
      await removeFile(instance.unitFile);
      if (args[0] === '--purge') await Promise.all([instance.configFile, instance.tokenFile, instance.secretsFile, instance.proxyFile, instance.customEnvFile, instance.customEnvDataFile].map(removeFile));
      if (await installedCount(instance.root) === 0) {
        await removeRunEntry();
        write(msg('已卸载接收端。管理页的登录自启也已移除（正在运行的页面不会被打断）。', 'Receiver uninstalled. The console sign-in entry was removed too (a running page is left untouched).'));
        return;
      }
      return write(msg('已卸载接收端。', 'Receiver uninstalled.'));
    }
    case 'discover': {
      const credentials = await readEnvironment(credentialFile(instance.root));
      if (credentials.HARNESSHUB_MANAGED_HUB_URL !== hubUrl(config.hub.base_url) || !credentials[credentialName]) {
        throw failure('AUTH_MISSING', msg('请先保存该 Hub 的接收端凭证。', 'Save a receiver credential for this Hub first.'));
      }
      await stop(instance);
      await removeFile(instance.tokenFile);
      await start(instance);
      return write(msg('已切换到发现模式。', 'Switched to discovery mode.'));
    }
    case 'proxy': return configureProxy(instance, args[0]);
    case 'env': {
      if (args[0] === 'set') {
        const declared = [
          ...await secretNames(instance, config),
          ...(config?.hub?.token_env ? [config.hub.token_env] : []),
          ...(config?.hub?.credential_env ? [config.hub.credential_env] : []),
          ...(config?.dsh?.api_key_env ? [config.dsh.api_key_env] : []),
          ...(integration.section === 'antigravity' ? ['GEMINI_API_KEY', 'GOOGLE_API_KEY'] : []),
        ];
        let payload;
        try { payload = JSON.parse(await stdin()); }
        catch { throw failure('CONFIG_INVALID', msg('环境变量格式无效。', 'Invalid custom environment JSON.')); }
        try {
          await saveCustomEnv(instance.configFile, args[1], payload, { declaredSecrets: declared });
        } catch (error) {
          if (error.code === 'SETTINGS_CONFLICT' || error.status === 409) throw failure('SETTINGS_CONFLICT', error.message);
          throw failure('CONFIG_INVALID', error.message);
        }
        await refreshRunning(instance);
        return write(msg('环境变量已保存。', 'Custom environment variables saved.'));
      }
      if (!args[0] || args[0] === 'show') return printJson(await readCustomEnvState(instance.configFile, { declaredSecrets: [...await secretNames(instance, config)] }));
      break;
    }
    case 'connection':
      if (args[0] === 'set') return updateConnection(instance, args[1], JSON.parse(await stdin()));
      break;
    case 'browse-roots':
      if (args[0] === 'set') {
        try {
          await saveBrowseRoots(instance.configFile, args[1], JSON.parse(await stdin()));
        } catch (error) {
          if (error.code === 'SETTINGS_CONFLICT') throw failure('SETTINGS_CONFLICT', error.message);
          throw failure('CONFIG_INVALID', error.message);
        }
        return write(msg('可浏览根目录已保存。请重启接收端以应用。', 'Browsable roots saved. Restart the receiver to apply changes.'));
      }
      return printJson(configuredBrowseRootsState(config));
    case 'login':
    case 'logout':
    case 'login-status': {
      const method = action === 'login' ? args[0] ?? integration.login[0] : null;
      if (action === 'login' && !integration.login.includes(method)) throw failure('CONFIG_INVALID', msg('不支持这种登录方式。', 'This sign-in method is not supported.'));
      return loginAction(instance, config, action, method);
    }
    case 'settings':
      if (args[0] === 'set') {
        await saveSettings(instance.configFile, integration.section, JSON.parse(await stdin()), args[1]);
        return write(msg('模型设置已保存。', 'Model settings saved.'));
      }
      return printJson({ ...configuredSettings(config, integration.section), version: settingsVersion(config, integration.section) });
    case 'extensions':
      if (args[0] === 'set') {
        await saveExtensions(instance.configFile, JSON.parse(await stdin()), args[1]);
        return write(msg('本地扩展已保存。', 'Local extensions saved.'));
      }
      if (args[0] === 'bindings-set') {
        await saveSharedBindings(instance.configFile, JSON.parse(await stdin()), args[1]);
        return write(msg('共享 MCP 本机绑定已保存。', 'Shared MCP local bindings saved.'));
      }
      return printJson({ definitions: normalizeExtensions(config.extensions ?? []), version: extensionConfigVersion(config.extensions ?? []) });
    case 'native-models':
      if (integration.native.includes('models')) return printJson(normalizeNativeModels(await nativeInfo(instance, config, 'models')));
      break;
    case 'follow': {
      if (!integration.native.includes('follow')) break;
      if (args[0] === 'set') {
        await saveFollow(instance.configFile, JSON.parse(await stdin()), args[1]);
        return write(msg('跟随本机设置已保存。', 'Follow local setup settings saved.'));
      }
      const follow = followOf(config);
      return printJson({ saved: { follow: follow ?? null, invalid: follow === undefined, version: followVersion(config) },
        detected: await nativeInfo(instance, config, 'detect').then(value => ({ sources: normalizeSources(value) }))
          .catch(() => ({ sources: [], failed: true })) });
    }
  }
  throw failure('CONFIG_INVALID', msg('此 Windows 接收端不支持该操作。', 'This Windows receiver does not support that operation.'));
}

async function main(rawArgs) {
  const parsedLang = parseCliLangArgs(rawArgs, process.env);
  if (parsedLang.invalid !== null) {
    throw failure('CONFIG_INVALID', msg(
      `--lang 参数无效：${parsedLang.invalid}（支持 auto、zh-CN、en）。`,
      `Invalid --lang value: ${parsedLang.invalid} (supported: auto, zh-CN, en).`,
    ));
  }
  let environment = parsedLang.lang ? withLangEnv(process.env, parsedLang.lang) : process.env;
  return runWithLang(parsedLang.lang, async () => {
    if (process.platform !== 'win32') throw failure('CONFIG_INVALID', msg('此入口适用于原生 Windows。', 'This entry point is for native Windows only.'));
    let args = parsedLang.args;
    if (args[0] === '--root' && args[1]) {
      environment = { ...environment, HARNESSHUB_RECEIVER_HOME: args[1] };
      args = args.slice(2);
    }
    const root = receiverRoot(environment);
    const [command = 'describe', action, ...rest] = args;
    if (command === 'ui') {
      const foreground = args.slice(1).includes('--foreground');
      if (!foreground) {
        const running = await consoleState(environment);
        if (running.running) {
          write(msg(`管理页已随接收端服务运行：${running.url}`, `The management console already runs with the receiver service: ${running.url}`));
          return;
        }
      }
      const passthrough = args.slice(1).filter(arg => arg !== '--foreground');
      const uiArgs = parsedLang.lang ? ['--lang', parsedLang.lang, ...passthrough] : passthrough;
      const child = spawn(process.execPath, [path.join(repo, 'ui', 'server.mjs'), ...uiArgs], { env: environment, stdio: 'inherit' });
      process.exitCode = await new Promise(resolve => {
        child.once('error', () => resolve(1));
        child.once('close', code => resolve(code ?? 1));
      });
      return;
    }
    const url = hubUrl(environmentValue(environment, 'HUB_URL') || defaultHubUrl);
    if (command === 'credential') {
      const credential = await secretInput();
      if (!receiverCredentialPattern.test(credential)) throw failure('CONFIG_INVALID', msg('请从 Hub 的「发现好友 → 接收端凭证」重新复制完整凭证。', 'Copy the full credential again from Hub "Discover Friends -> Receiver Credential".'));
      await writeEnvironment(credentialFile(root), scopedValue(credentialName, credential, url));
      return write(msg('已保存此 Hub 的接收端凭证。', 'Saved receiver credential for this Hub.'));
    }
    const integrations = await integrationsOf();
    if (command === 'describe') return describe(root, integrations, url);
    if (command === 'all') return manageAll(root, integrations, action, environment);
    return targetCommand(targetInstance(root, integrations, command), action, rest, url, environment);
  });
}

try {
  await main(process.argv.slice(2));
} catch (error) {
  if (error.status === 409) process.exitCode = 2;
  else process.exitCode = 1;
  process.stderr.write((error.status === 400 || error.status === 409 ? error.message : msg('无法完成接收端操作。', 'Could not complete the receiver operation.')) + '\n');
}
