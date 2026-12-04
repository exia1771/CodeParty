import { createHash, randomUUID } from 'node:crypto';
import { lstat, mkdir, open, readFile, readdir, realpath, rename, stat, unlink } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { normalizeHubUrl } from '../common/hub-auth-scope.mjs';
import { msg } from '../common/locale.mjs';
import { CUSTOM_ENV_DATA_FILE, CUSTOM_ENV_META_FILE, RESTART_REQUIRED_FILE, globalCustomEnvConfigFile, readEffectiveCustomEnv } from '../common/custom-env.mjs';
import { programPathMismatch, programProviderForSettingsSection, providerResolvedExecutable } from '../common/program-providers.mjs';
import { combinedSecretNames } from '../common/shared-mcp.mjs';

export const repo = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
export const manager = path.join(repo, 'scripts', 'windows-service.mjs');
export const defaultHubUrl = 'http://127.0.0.1:5617';
export const credentialName = 'HARNESSHUB_RECEIVER_CREDENTIAL';
export const tokenName = 'HARNESSHUB_TOKEN';
const scopeName = 'HARNESSHUB_MANAGED_HUB_URL';
const targetPattern = /^[a-z0-9][a-z0-9-]*(?:@[a-z0-9][a-z0-9-]{0,63})?$/;
const envNamePattern = /^[A-Za-z_][A-Za-z0-9_]*$/;
const filePattern = /\.(?:exe|mjs|cjs|js)$/i;
const systemNames = new Set(['PATH', 'PATHEXT', 'SYSTEMROOT', 'SYSTEMDRIVE', 'COMSPEC', 'WINDIR', 'TEMP',
  'TMP', 'HOME', 'USERPROFILE', 'HOMEPATH', 'HOMEDRIVE', 'APPDATA', 'LOCALAPPDATA', 'PROGRAMFILES', 'PROGRAMFILES(X86)',
  'LANG', 'LC_ALL', 'LC_MESSAGES', 'NODE_EXTRA_CA_CERTS', 'NODE_USE_SYSTEM_CA', 'SSL_CERT_FILE', 'SSL_CERT_DIR',
  'USERNAME', 'USERDOMAIN', 'NUMBER_OF_PROCESSORS', 'PROCESSOR_ARCHITECTURE']);
const proxyNames = new Set(['HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY', 'NODE_USE_ENV_PROXY']);

export function failure(code, message) {
  return Object.assign(new Error(message), { code, status: code === 'SETTINGS_CONFLICT' ? 409 : 400 });
}

export function environmentValue(env, name) {
  return Object.entries(env).find(([key]) => key.toUpperCase() === name)?.[1];
}

export function hubUrl(value) {
  try { return normalizeHubUrl(value); }
  catch { throw failure('CONFIG_INVALID', msg('请输入不含账号、查询参数或片段的 HTTP/HTTPS Hub 地址。', 'Enter an HTTP/HTTPS Hub URL without credentials, query parameters, or fragments.')); }
}

export function receiverRoot(env = process.env) {
  const home = environmentValue(env, 'HARNESSHUB_RECEIVER_HOME')
    ?? path.join(environmentValue(env, 'LOCALAPPDATA') ?? path.join(os.homedir(), 'AppData', 'Local'), 'HarnessHub', 'Receivers');
  if (!path.isAbsolute(home)) throw failure('CONFIG_INVALID', msg('接收端数据目录必须是绝对路径。', 'Receiver data directory must be an absolute path.'));
  return path.resolve(home);
}

export function credentialFile(root) {
  return path.join(root, 'receiver-credential.env');
}

export function targetInstance(root, integrations, target) {
  if (typeof target !== 'string' || !targetPattern.test(target)) throw failure('CONFIG_INVALID', msg('接收端实例名称无效。', 'Invalid receiver instance name.'));
  const integration = integrations.find(item => item.name === target.split('@')[0]);
  if (!integration) throw failure('CONFIG_INVALID', msg('此程序没有该 Windows 接收端。', 'No Windows receiver integration exists for this program.'));
  const directory = path.join(root, target);
  const configDir = path.join(directory, 'config');
  const dataDir = path.join(directory, 'data');
  return { target, integration, directory, configDir, dataDir, root,
    unitFile: path.join(configDir, 'installed.json'),
    configFile: path.join(configDir, 'config.json'),
    tokenFile: path.join(configDir, 'token.env'),
    secretsFile: path.join(configDir, 'secrets.env'),
    proxyFile: path.join(configDir, 'proxy.env'),
    customEnvFile: path.join(configDir, CUSTOM_ENV_META_FILE),
    customEnvDataFile: path.join(configDir, CUSTOM_ENV_DATA_FILE),
    restartFile: path.join(configDir, RESTART_REQUIRED_FILE),
    controlFile: path.join(configDir, 'control.json'),
    exitFile: path.join(dataDir, 'exit.json'),
    logFile: path.join(dataDir, 'receiver.log') };
}

export async function integrationsOf() {
  const items = [
    { name: 'codex-app-server', program: 'codex', binVar: 'CODEX_BIN' },
    { name: 'dsh-acp', program: 'dsh', binVar: 'DSH_BIN' },
    { name: 'antigravity', program: 'agy', binVar: 'ANTIGRAVITY_BIN' },
    { name: 'minimax-code', program: 'mcode', binVar: 'MCODE_BIN' },
  ];
  return Promise.all(items.map(async item => {
    const conf = await readFile(path.join(repo, item.name, 'service.conf'), 'utf8');
    const values = Object.fromEntries([...conf.matchAll(/^INTEGRATION_([A-Z_]+)="([^"\r\n]*)"\s*$/gm)].map(([, name, value]) => [name, value]));
    return { ...item,
      description: msg(values.DESCRIPTION, values.DESCRIPTION_EN || values.DESCRIPTION),
      service: values.SERVICE, section: values.SETTINGS_SECTION,
      entry: path.join(repo, item.name, values.ENTRY),
      secrets: (values.SECRETS ?? '').split(' ').filter(Boolean), login: (values.LOGIN ?? '').split(' ').filter(Boolean),
      native: (values.NATIVE ?? '').split(' ').filter(Boolean), nativeEntry: values.NATIVE_ENTRY,
      experimental: msg(values.EXPERIMENTAL, values.EXPERIMENTAL_EN || values.EXPERIMENTAL) };
  }));
}

export async function exists(file) {
  return stat(file).then(info => info.isFile()).catch(error => {
    if (error.code === 'ENOENT') return false;
    throw error;
  });
}

export async function privateDirectory(directory) {
  await mkdir(directory, { recursive: true, mode: 0o700 });
  if (!(await lstat(directory)).isDirectory()) throw failure('CONFIG_INVALID', msg('接收端数据目录无效。', 'Invalid receiver data directory.'));
}

export async function writePrivate(file, content) {
  await privateDirectory(path.dirname(file));
  const temporary = file + '.' + randomUUID() + '.tmp';
  try {
    const handle = await open(temporary, 'wx', 0o600);
    try {
      await handle.writeFile(content);
      await handle.sync();
    } finally { await handle.close(); }
    await rename(temporary, file);
  } finally { await unlink(temporary).catch(() => {}); }
}

export async function readJson(file) {
  const text = await readFile(file, 'utf8').catch(error => {
    if (error.code === 'ENOENT') return null;
    throw error;
  });
  if (text === null) return null;
  try { return JSON.parse(text); }
  catch { throw failure('CONFIG_INVALID', msg('接收端配置文件无效。', 'Invalid receiver configuration file.')); }
}

export const writeJson = (file, value) => writePrivate(file, JSON.stringify(value, null, 2) + '\n');

export async function changeConfig(instance, change, { beforeSave, rollback } = {}) {
  const lockFile = instance.configFile + '.settings.lock';
  await privateDirectory(instance.configDir);
  const lock = await open(lockFile, 'wx', 0o600).catch(error => {
    if (error.code !== 'EEXIST') throw error;
    throw failure('SETTINGS_CONFLICT', msg('配置正在保存，请重试。', 'Configuration save is in progress; please retry.'));
  });
  try {
    const current = await readJson(instance.configFile);
    const next = await change(current);
    if (next !== current) {
      try {
        await beforeSave?.();
        await writeJson(instance.configFile, next);
      } catch (error) {
        await rollback?.();
        throw error;
      }
    }
    return next;
  } finally {
    await lock.close();
    await unlink(lockFile).catch(() => {});
  }
}

export async function readEnvironment(file) {
  const text = await readFile(file, 'utf8').catch(error => {
    if (error.code === 'ENOENT') return '';
    throw error;
  });
  const list = text.split(/\r?\n/).flatMap(line => {
    const match = /^([A-Za-z_][A-Za-z0-9_]*)=([^\u0000-\u001f\u007f]+)$/.exec(line);
    return match ? [[match[1], match[2]]] : [];
  });
  return Object.fromEntries(list);
}

export async function writeEnvironment(file, env) {
  const lines = Object.entries(env);
  if (lines.some(([name, value]) => !envNamePattern.test(name) || typeof value !== 'string'
    || !value || /[\u0000-\u001f\u007f]/.test(value))) throw failure('CONFIG_INVALID', msg('凭据或环境变量无效。', 'Invalid credential or environment variable value.'));
  await writePrivate(file, lines.map(([name, value]) => name + '=' + value).join('\n') + '\n');
}

export async function secretNames(instance, config) {
  const base = [...instance.integration.secrets];
  if (instance.integration.section === 'antigravity') base.push('GEMINI_API_KEY');
  if (instance.integration.section === 'minimax') base.push(config?.minimax?.api_key_env ?? 'MINIMAX_API_KEY');
  const additional = config ? await combinedSecretNames(config, { configFile: instance.configFile }) : [];
  return new Set([...base, ...additional].filter(name => !systemNames.has(name.toUpperCase())
    && !proxyNames.has(name.toUpperCase()) && !/^HARNESSHUB_|^NODE_OPTIONS$|^NODE_PATH$/i.test(name)));
}

export async function instanceEnvironment(instance, config, input = process.env) {
  const [secrets, proxy, allowed] = await Promise.all([
    readEnvironment(instance.secretsFile), readEnvironment(instance.proxyFile), secretNames(instance, config),
  ]);
  const declared = [
    ...allowed,
    ...(config?.hub?.token_env ? [config.hub.token_env] : []),
    ...(config?.hub?.credential_env ? [config.hub.credential_env] : []),
    ...(config?.dsh?.api_key_env ? [config.dsh.api_key_env] : []),
    ...(config?.minimax?.api_key_env ? [config.minimax.api_key_env] : []),
    ...(instance.integration.section === 'antigravity' ? ['GEMINI_API_KEY', 'GOOGLE_API_KEY'] : []),
  ];
  // custom-env.env is a plaintext runtime file protected by the instance directory's NTFS ACLs
  // (read-only to the instance's NT SERVICE\<name> SID); POSIX mode bits do not enforce Windows ACLs.
  const custom = await readEffectiveCustomEnv({
    instanceConfigFile: instance.configFile,
    globalConfigFile: globalCustomEnvConfigFile(instance.root),
    declaredSecrets: declared,
    sensitiveNames: [...instance.integration.secrets, 'GEMINI_API_KEY', 'GOOGLE_API_KEY',
      ...(config?.minimax?.api_key_env ? [config.minimax.api_key_env] : [])],
  });
  return { ...Object.fromEntries(Object.entries(input).filter(([name]) => systemNames.has(name.toUpperCase()))),
    ...custom.values,
    ...Object.fromEntries(Object.entries(secrets).filter(([name]) => allowed.has(name))),
    ...Object.fromEntries(Object.entries(proxy).filter(([name]) => proxyNames.has(name))) };
}

export async function receiverEnvironment(instance, config, input = process.env) {
  const url = hubUrl(config?.hub?.base_url);
  const env = await instanceEnvironment(instance, config, input);
  const token = await readEnvironment(instance.tokenFile);
  if (token[tokenName]) {
    if (token[scopeName] !== url) throw failure('AUTH_MISSING', msg('接入 Token 属于另一个 Hub 地址，请保存此 Hub 的新 Token。', 'Connector token belongs to a different Hub URL; save a new token for this Hub.'));
    env[tokenName] = token[tokenName];
  } else {
    const credential = await readEnvironment(credentialFile(instance.root));
    if (!credential[credentialName] || credential[scopeName] !== url) {
      throw failure('AUTH_MISSING', msg('请保存这个 Hub 的接入 Token 或接收端凭证。', 'Save a connector token or receiver credential for this Hub.'));
    }
    if (!samePath(config.state_dir, stateDirectory(instance, url))) {
      throw failure('CONFIG_INVALID', msg('请从管理页更新 Hub 连接配置。', 'Update the Hub connection configuration from the management UI.'));
    }
    env[credentialName] = credential[credentialName];
  }
  env[scopeName] = url;
  return env;
}

export function scopedValue(name, value, url) {
  return { [name]: value, ...(url ? { [scopeName]: url } : {}) };
}

const keyForPath = value => process.platform === 'win32' ? value.toLowerCase() : value;
const samePath = (left, right) => typeof left === 'string' && keyForPath(path.resolve(left)) === keyForPath(path.resolve(right));

function inside(base, file) {
  const relative = path.relative(base, file);
  return relative !== '..' && !relative.startsWith('..' + path.sep) && !path.isAbsolute(relative);
}

async function packageEntry(directory, program) {
  const manifest = await readJson(path.join(directory, 'package.json')).catch(() => null);
  const name = typeof manifest?.name === 'string' ? manifest.name.split('/').at(-1) : null;
  const configured = typeof manifest?.bin === 'string' && name === program ? manifest.bin : manifest?.bin?.[program];
  if (typeof configured !== 'string') return null;
  const file = path.resolve(directory, configured);
  if (!inside(directory, file) || !filePattern.test(file) || !await exists(file)) return null;
  return file;
}

// Resolve npm's generated cmd-shim to an entry declared by the actual npm package. Do not
// execute the .cmd or interpolate a user-supplied path into a shell command.
async function npmShim(file, program) {
  const info = await stat(file).catch(() => null);
  if (!info?.isFile() || info.size > 8192) return null;
  const shim = await readFile(file, 'utf8');
  const match = /"%dp0%[\\/]?([^"%\r\n]+)"\s+%[*]/i.exec(shim);
  if (!match || !/\bSET dp0=%~dp0\b/i.test(shim)) return null;
  const directory = path.dirname(file);
  const dependencyRoot = path.basename(directory) === '.bin' ? path.dirname(directory) : path.join(directory, 'node_modules');
  const entry = path.resolve(directory, match[1]);
  if (!inside(dependencyRoot, entry)) return null;
  const parts = path.relative(dependencyRoot, entry).split(path.sep);
  const packageName = parts.slice(0, parts[0].startsWith('@') ? 2 : 1);
  const declared = await packageEntry(path.join(dependencyRoot, ...packageName), program);
  return samePath(declared, entry) ? declared : null;
}

async function fromProgramPath(value, program) {
  if (!path.isAbsolute(value) || /[\u0000-\u001f\u007f]/.test(value)) return null;
  const info = await stat(value).catch(() => null);
  if (info?.isFile()) {
    if (filePattern.test(value)) return realpath(value);
    if (/\.cmd$/i.test(value)) return npmShim(value, program);
  }
  if (!info?.isDirectory()) return null;
  for (const suffix of ['.exe', '.cmd', '.mjs', '.cjs', '.js']) {
    const executable = await fromProgramPath(path.join(value, program + suffix), program);
    if (executable) return executable;
  }
  return packageEntry(value, program);
}

export async function candidates(integration, env = process.env) {
  const local = environmentValue(env, 'LOCALAPPDATA');
  const roaming = environmentValue(env, 'APPDATA');
  const directories = (environmentValue(env, 'PATH') ?? '').split(path.delimiter).filter(Boolean);
  if (roaming) directories.push(path.join(roaming, 'npm'));
  if (local) directories.push(path.join(local, 'Microsoft', 'WindowsApps'));
  if (local && integration.program === 'codex') {
    const bin = path.join(local, 'OpenAI', 'Codex', 'bin');
    const entries = await readdir(bin, { withFileTypes: true }).catch(() => []);
    const builds = await Promise.all(entries.filter(item => item.isDirectory()).map(async item => {
      const directory = path.join(bin, item.name);
      const info = await stat(path.join(directory, 'codex.exe')).catch(() => null);
      return info?.isFile() ? { directory, modified: info.mtimeMs } : null;
    }));
    directories.unshift(...builds.filter(Boolean).sort((left, right) => right.modified - left.modified).map(item => item.directory));
  }
  const official = integration.name === 'minimax-code'
    ? await providerResolvedExecutable('minimax-code', { [integration.section]: { executable: path.join(
      environmentValue(env, 'MCODE_INSTALL_DIR')?.trim()
        || path.join(environmentValue(env, 'USERPROFILE') ?? os.homedir(), '.minimax-code'), 'mcode.cmd') } }).catch(() => null)
    : null;
  const officialEntry = official && await exists(official) ? official : null;
  const resolved = await Promise.all([...new Set(directories)].map(directory => fromProgramPath(directory, integration.program)));
  const matching = [];
  for (const file of new Set([...(officialEntry ? [officialEntry] : []), ...resolved.filter(Boolean)])) {
    if (!await programPathMismatch(programProviderForSettingsSection(integration.section)?.harness ?? integration.section, file)) matching.push(file);
  }
  return matching;
}

export async function resolveExecutable(integration, supplied, env = process.env) {
  const providerTarget = supplied
    ? await providerResolvedExecutable(integration.name, { [integration.section]: { executable: path.resolve(supplied) } }).catch(() => null)
    : null;
  const providerEntry = providerTarget && await exists(providerTarget) ? providerTarget : null;
  const executable = providerEntry ?? (supplied ? await fromProgramPath(supplied, integration.program) : (await candidates(integration, env))[0]);
  if (!executable) throw failure('CONFIG_INVALID', msg('找不到可用的 Harness 程序，请选择 .exe、npm 程序或安装目录。', 'Could not find a valid Harness executable; select an .exe, npm shim, or installation directory.'));
  const mismatch = await programPathMismatch(programProviderForSettingsSection(integration.section)?.harness ?? integration.section, executable);
  if (mismatch) throw failure('CONFIG_INVALID', mismatch);
  return executable;
}

export function stateDirectory(instance, url) {
  const key = createHash('sha256').update(url).digest('hex').slice(0, 24);
  return path.join(instance.dataDir, 'connector-state', key);
}

export async function prepareCodexHome(home) {
  const config = path.join(home, 'config.toml');
  const current = await readFile(config, 'utf8').catch(error => {
    if (error.code === 'ENOENT') return '';
    throw error;
  });
  if (!/^cli_auth_credentials_store\s*=/m.test(current)) {
    await writePrivate(config, 'cli_auth_credentials_store = "file"\n' + current);
  }
}

export async function initializeConfig(instance, url, executable) {
  const section = instance.integration.section;
  const home = path.join(instance.dataDir, section + '-home');
  const workspace = path.join(instance.dataDir, 'workspace');
  await privateDirectory(home);
  await privateDirectory(workspace);
  const native = { executable, home, workspace, model: null, reasoning_effort: null };
  if (section === 'codex') {
    await prepareCodexHome(home);
    Object.assign(native, { sandbox: 'read-only', approval_policy: 'on-request' });
  }
  if (section === 'dsh') Object.assign(native, { profile: 'acp', api_key_source: 'env',
    api_key_env: 'DEEPSEEK_API_KEY', stdout_guard: 'tagged', guard_tags: ['[llm-deepseek-account]'] });
  if (section === 'minimax') Object.assign(native, { api_key_env: 'MINIMAX_API_KEY', region: null });
  // A new instance starts with the receiver's own configuration. Following a local Harness
  // setup remains an explicit user action, so an existing native_follow is never replaced here.
  return { hub: { base_url: url, token_env: tokenName, credential_env: credentialName }, [section]: native,
    state_dir: stateDirectory(instance, url), models: [],
    experimental: { note: instance.integration.experimental, accepted_at: new Date().toISOString() } };
}
