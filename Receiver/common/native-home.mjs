import { execFile } from 'node:child_process';
import { access, readFile, realpath, stat, writeFile, rename, unlink } from 'node:fs/promises';
import { constants } from 'node:fs';
import { randomUUID } from 'node:crypto';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import { msg, parseCliLangArgs, runWithLang } from './locale.mjs';
import { followOf, normalizeFollow } from './native-harness.mjs';

const run = promisify(execFile);
const profiles = {
  codex: { variable: 'CODEX_HOME', directory: '.codex', files: ['config.toml', 'auth.json'] },
  claude: { variable: 'CLAUDE_CONFIG_DIR', directory: '.claude', files: ['settings.json', '.credentials.json', '.claude.json'] },
};
const isPath = value => typeof value === 'string' && path.isAbsolute(value) && !/[\u0000-\u001f\u007f]/.test(value);
const canonical = value => isPath(value) ? realpath(value).catch(() => null) : null;

function invalidHome(section) {
  return Object.assign(new Error(msg(
    `所跟随的 ${section} 配置目录必须是已存在且与接收端目录隔离的本机目录。`,
    `The followed ${section} configuration must be an existing local directory separate from the receiver home.`,
  )), { code: 'CONFIG_INVALID' });
}

async function localHome(value, receiverHome) {
  const [actual, owned] = await Promise.all([canonical(value), canonical(receiverHome)]);
  if (!actual || actual === owned || actual === path.parse(actual).root) return null;
  return (await stat(actual).catch(() => null))?.isDirectory() ? path.normalize(value) : null;
}

/** Let the Harness open the selected profile. The receiver never reads its provider or credential files. */
export async function resolveFollowedHome(raw, section) {
  let follow;
  try { follow = normalizeFollow(raw.native_follow); } catch { throw invalidHome(section); }
  if (!follow) return null;
  if (follow.profile !== null || !Object.hasOwn(profiles, section)) throw invalidHome(section);
  const home = await localHome(follow.home, raw[section]?.home);
  if (!home) throw invalidHome(section);
  return home;
}

function mountedWindowsPath(value) {
  if (typeof value !== 'string') return null;
  if (/^\/mnt\/[a-z](?:\/|$)/i.test(value)) return value;
  const drive = /^([a-z]):[\\/](.*)$/i.exec(value);
  return drive ? `/mnt/${drive[1].toLowerCase()}/${drive[2].replaceAll('\\', '/')}` : null;
}

async function windowsEnvironment(name) {
  // Only path variables are requested. /u makes output independent of the Windows code page.
  const { stdout } = await run('/mnt/c/Windows/System32/cmd.exe', ['/d', '/u', '/c', `set ${name}`],
    { encoding: 'utf16le', cwd: '/mnt/c', timeout: 3000, maxBuffer: 16384 }).catch(() => ({ stdout: '' }));
  const prefix = `${name}=`;
  return stdout.split(/\r?\n/).find(line => line.toUpperCase().startsWith(prefix))?.slice(prefix.length) || null;
}

async function defaultHome(native, section, env) {
  const profile = profiles[section];
  if (process.platform === 'linux' && section === 'codex' && /\.exe$/i.test(native?.executable ?? '')) {
    const configured = mountedWindowsPath(env.CODEX_HOME) ?? mountedWindowsPath(await windowsEnvironment('CODEX_HOME'));
    if (configured) return configured;
    const user = mountedWindowsPath(await windowsEnvironment('USERPROFILE'));
    return user ? path.join(user, profile.directory) : null;
  }
  const user = (process.platform === 'win32' ? env.USERPROFILE : env.HOME) || os.homedir();
  return env[profile.variable] || path.join(user, profile.directory);
}

/** Detect the current OS account's existing native setup by path and file presence only. */
export async function detectNativeHomeSources(raw, section, env = process.env) {
  if (!Object.hasOwn(profiles, section)) return { sources: [] };
  const native = raw[section];
  const home = await localHome(await defaultHome(native, section, env), native?.home);
  if (!home) return { sources: [] };
  const files = await Promise.all(profiles[section].files.map(name => stat(path.join(home, name)).catch(() => null)));
  if (!files.some(info => info?.isFile())) return { sources: [] };
  return { sources: [{ home, profile: null, label: home, providers: [], credentials: 'unknown' }] };
}

// Manual candidates are management-page preferences, not native_follow settings.
// Keep them beside config.json so older adapter config schemas remain valid.
const manualSourcesFile = configDir => path.join(configDir, 'native-follow-sources.json');

async function manualSource(raw, section, input) {
  if (!Object.hasOwn(profiles, section) || !isPath(input) || input.length > 4096) return null;
  if (process.platform === 'win32' && !/^(?:[a-z]:[\\/]|[\\/]{2})/i.test(input)) return null;
  const info = await stat(input).catch(() => null);
  const files = profiles[section].files;
  if (!info || (!info.isDirectory() && !(info.isFile() && files.includes(path.basename(input))))) return null;
  if (info.isFile() && !await access(input, constants.R_OK).then(() => true, () => false)) return null;
  const home = await localHome(info.isDirectory() ? input : path.dirname(input), raw[section]?.home);
  if (!home) return null;
  const actual = await realpath(home);
  // Same file-presence detection as the automatic scan, plus readability. Never parse or return credentials.
  const usable = await Promise.all(files.map(async name => {
    const file = path.join(actual, name);
    return (await stat(file).catch(() => null))?.isFile() && await access(file, constants.R_OK).then(() => true, () => false);
  }));
  return usable.some(Boolean) ? { home: actual, profile: null, label: actual, providers: [], credentials: 'unknown' } : null;
}

export async function readManualNativeSources(configDir, section) {
  if (!Object.hasOwn(profiles, section)) return [];
  const saved = await readFile(manualSourcesFile(configDir), 'utf8').then(JSON.parse, error => {
    if (error.code === 'ENOENT') return [];
    throw error;
  });
  if (!Array.isArray(saved) || !saved.length) return [];
  const raw = JSON.parse(await readFile(path.join(configDir, 'config.json'), 'utf8'));
  const sources = await Promise.all(saved.slice(0, 32).map(home => manualSource(raw, section, home)));
  return [...new Map(sources.filter(Boolean).map(source => [source.home, source])).values()];
}

/** Validate on the Receiver host, persist only the canonical directory (not the active follow choice). */
export async function addManualNativeSource(configDir, section, input) {
  const raw = JSON.parse(await readFile(path.join(configDir, 'config.json'), 'utf8'));
  const source = await manualSource(raw, section, input);
  if (!source) throw Object.assign(new Error(msg(
    '配置路径无效：请输入接收端主机上存在且可读的 Harness 配置文件或目录，不能使用接收端自己的配置目录。',
    'Invalid config path: enter an existing readable Harness config file or directory on the receiver host, separate from the receiver home.',
  )), { status: 400 });
  const existing = await readManualNativeSources(configDir, section);
  const homes = [...new Set([...existing.map(item => item.home), source.home])];
  if (homes.length > 32) throw Object.assign(new Error(msg('最多可添加 32 个配置目录。', 'At most 32 config directories can be added.')), { status: 400 });
  const file = manualSourcesFile(configDir);
  const temp = `${file}.${randomUUID()}.tmp`;
  try {
    await writeFile(temp, JSON.stringify(homes, null, 2) + '\n', { flag: 'wx', mode: 0o600 });
    await rename(temp, file);
  } finally { await unlink(temp).catch(() => {}); }
  return source;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const parsed = parseCliLangArgs(process.argv.slice(2));
  const [action, file] = parsed.args;
  await runWithLang(parsed.lang, async () => {
    try {
      if (parsed.invalid !== null) throw new Error('Unknown native profile operation.');
      const raw = JSON.parse(await readFile(file, 'utf8'));
      if (action === 'followed') {
        process.exitCode = followOf(raw) ? 0 : 1;
      } else throw new Error('Unknown native profile operation.');
    } catch {
      process.stderr.write(msg(
        '无法读取或保存接收端的原生配置目录。\n',
        'Could not read or save the receiver native configuration directory.\n',
      ));
      process.exitCode = 1;
    }
  });
}
