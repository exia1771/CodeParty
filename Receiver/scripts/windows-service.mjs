#!/usr/bin/env node
import { execFile, spawn } from 'node:child_process';
import { readdir, realpath, stat, unlink } from 'node:fs/promises';
import path from 'node:path';
import { promisify } from 'node:util';
import { nativeCommand } from '../common/native-command.mjs';
import { msg, parseCliLangArgs, runWithLang, withLangEnv } from '../common/locale.mjs';
import { receiverCredentialPattern } from '../common/receiver-credential.mjs';
import { extensionConfigVersion, normalizeExtensions, saveExtensions } from '../common/extensions.mjs';
import { configuredSettings, saveSettings, settingsVersion } from '../common/runtime-settings.mjs';
import { saveSharedBindings } from '../common/shared-mcp.mjs';
import { saveBrowseRoots } from '../common/browse-roots-cli.mjs';
import { configuredBrowseRootsState } from '../common/endpoint-profile.mjs';
import { followOf, followVersion, normalizeNativeModels, normalizeSources, saveFollow } from '../common/native-harness.mjs';
import { antigravityEnvironment } from '../antigravity/src/native/environment.mjs';
import { desktopExecutable } from '../codex-app-server/src/config.mjs';
import {
  candidates, changeConfig, credentialFile, credentialName, defaultHubUrl, environmentValue, exists, failure, hubUrl,
  initializeConfig, instanceEnvironment, integrationsOf, prepareCodexHome, readEnvironment, readJson,
  receiverEnvironment, receiverRoot, repo, resolveExecutable, scopedValue, secretNames, targetInstance, tokenName,
  stateDirectory, writeEnvironment,
} from './windows-service-config.mjs';
import { recentLogs, registerService, removeService, restart, serviceName, setAutostart, start, status, stop, supervise } from './windows-service-process.mjs';

const run = promisify(execFile);
const write = message => process.stdout.write(String(message) + '\n');
const printJson = value => write(JSON.stringify(value));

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

async function manageAll(root, integrations, action) {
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
}

async function refreshRunning(instance) {
  if ((await status(instance)).active === 'active') await restart(instance);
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

async function install(instance, flags, defaultUrl) {
  await changeConfig(instance, async config => {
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
}

async function setSecret(instance, name, value) {
  const config = await readJson(instance.configFile);
  const names = await secretNames(instance, config);
  if (!names.has(name)) throw failure('CONFIG_INVALID', msg('该接收端没有声明这个密钥。', 'This receiver does not declare that secret.'));
  const values = await readEnvironment(instance.secretsFile);
  await writeEnvironment(instance.secretsFile, { ...values, [name]: value });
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

async function nonempty(file) {
  const info = await stat(file).catch(() => null);
  return info?.isFile() && info.size > 0;
}

function agyLoginFiles(home) {
  return [path.join(home, '.gemini', 'antigravity-cli', 'antigravity-oauth-token'),
    path.join(home, '.config', 'antigravity', 'plugin-secrets.json')];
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
  if (section === 'codex') {
    const file = (await desktopExecutable(executable)).executable;
    await prepareCodexHome(home);
    env.CODEX_HOME = home;
    if (action === 'login-status') {
      const command = nativeCommand(file, ['login', 'status']);
      const result = await run(command.file, command.args, { env, timeout: 8000, windowsHide: true }).catch(() => null);
      return write(result ? msg('signed_in\t已登录', 'signed_in\tSigned in') : 'signed_out\t');
    }
    const args = action === 'logout' ? ['logout'] : ['login'];
    if (method === 'device') args.push('--device-auth');
    if (method === 'api_key') args.push('--with-api-key');
    const input = method === 'api_key' ? await secretInput() : null;
    if (!await authenticate(file, args, env, input)) throw failure('AUTH_REQUIRED', msg('Codex 登录操作未完成。', 'Codex sign-in did not complete.'));
  } else {
    const files = agyLoginFiles(home);
    const oauth = () => Promise.all(files.map(nonempty)).then(result => result.some(Boolean));
    if (action === 'login-status') {
      if (env.GEMINI_API_KEY) return write('signed_in\tGemini API Key');
      return write(await oauth() ? msg('signed_in\tGoogle 账号', 'signed_in\tGoogle account') : 'signed_out\t');
    }
    if (action === 'login' && method === 'api_key') {
      await setSecret(instance, 'GEMINI_API_KEY', await secretInput());
    } else {
      if (action !== 'logout') {
        delete env.GEMINI_API_KEY;
        const args = ['acp', '--disable-telemetry', '--gemini-dir', path.join(home, '.gemini'), '--app-data-dir', 'antigravity-cli', '--login'];
        if (!await authenticate(executable, args, antigravityEnvironment(home, env)) || !await oauth()) {
          throw failure('AUTH_REQUIRED', msg('Antigravity 登录操作未完成。', 'Antigravity sign-in did not complete.'));
        }
      }
      const values = await readEnvironment(instance.secretsFile);
      delete values.GEMINI_API_KEY;
      await writeEnvironment(instance.secretsFile, values);
    }
    if (action === 'logout' || method === 'api_key') await Promise.all(files.map(removeFile));
  }
  if (action === 'login') await restart(instance);
  if (action === 'logout') await refreshRunning(instance);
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

async function targetCommand(instance, action, args, defaultUrl) {
  const { integration } = instance;
  if (action === 'candidates') {
    const found = await candidates(integration);
    for (const file of found) write(file + '\tWindows ' + integration.program);
    return;
  }
  if (action === 'resolve-program') return write(await resolveExecutable(integration, args[0]));
  if (action === 'install') return install(instance, args, defaultUrl);
  if (action === 'token') {
    await saveToken(instance, await secretInput());
    return write(msg('接入 Token 已保存。', 'Connector token saved.'));
  }
  if (action === 'secret') {
    await setSecret(instance, args[0], await secretInput());
    await refreshRunning(instance);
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
    case 'start': await start(instance); return write(msg('已启动接收端。', 'Receiver started.'));
    case 'stop': await stop(instance); return write(msg('已停止接收端。', 'Receiver stopped.'));
    case 'restart': await restart(instance); return write(msg('已重启接收端。', 'Receiver restarted.'));
    case 'autostart': {
      if (!['enable', 'disable'].includes(args[0])) throw failure('CONFIG_INVALID', msg('请选择开启或关闭开机自启动。', 'Specify enable or disable for autostart.'));
      await setAutostart(instance, args[0] === 'enable');
      return write(args[0] === 'enable' ? msg('已开启开机自启动。', 'Autostart enabled.') : msg('已关闭开机自启动。', 'Autostart disabled.'));
    }
    case 'uninstall':
      await removeService(instance);
      await removeFile(instance.unitFile);
      if (args[0] === '--purge') await Promise.all([instance.configFile, instance.tokenFile, instance.secretsFile, instance.proxyFile].map(removeFile));
      return write(msg('已卸载接收端。', 'Receiver uninstalled.'));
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
      const uiArgs = parsedLang.lang ? ['--lang', parsedLang.lang, ...args.slice(1)] : args.slice(1);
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
    if (command === 'all') return manageAll(root, integrations, action);
    return targetCommand(targetInstance(root, integrations, command), action, rest, url);
  });
}

try {
  await main(process.argv.slice(2));
} catch (error) {
  if (error.status === 409) process.exitCode = 2;
  else process.exitCode = 1;
  process.stderr.write((error.status === 400 || error.status === 409 ? error.message : msg('无法完成接收端操作。', 'Could not complete the receiver operation.')) + '\n');
}
