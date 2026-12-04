import { createHash, randomUUID } from 'node:crypto';
import { constants } from 'node:fs';
import { access, open, readFile, rename, stat, unlink, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { retainedAccessToken, validateConnectionUpdate } from './connection-settings.mjs';
import { normalizeHubUrl } from './hub-auth-scope.mjs';
import { msg, parseCliLangArgs, runWithLang } from './locale.mjs';
import { programPathMismatch, programProviderForSettingsSection, providerResolvedExecutable } from './program-providers.mjs';

const programNames = { codex: ['codex', 'codex.exe'], dsh: ['dsh', 'dsh.mjs', 'dsh.cjs'], antigravity: ['agy'], claude: ['claude'], minimax: ['mcode', 'mcode.cmd'] };

async function isProgram(file, section) {
  try {
    if (!(await stat(file)).isFile()) return false;
    const script = /\.(?:mjs|cjs|js)$/i.test(file);
    if (section === 'antigravity' && /\.exe$/i.test(file)) return false;
    await access(file, script ? constants.R_OK : constants.X_OK);
    return true;
  } catch { return false; }
}

async function resolveProgram(section, value) {
  const names = programNames[section];
  if (!names || !path.isAbsolute(value) || /[\u0000-\u001f\u007f]/.test(value)) {
    throw new Error(msg('请输入 Harness 程序或所在目录的绝对路径。', 'Enter an absolute path to the Harness program or its directory.'));
  }
  const file = path.resolve(value);
  // An official installer directory/launcher can resolve to a real entry that is
  // not named after the program (MiniMax Code releases), so ask the provider first.
  const provider = programProviderForSettingsSection(section);
  if (provider) {
    const resolved = await providerResolvedExecutable(provider.integration, { [section]: { executable: file } }).catch(() => null);
    if (resolved && await isProgram(resolved, section)) {
      const mismatch = await programPathMismatch(provider.harness, resolved);
      if (mismatch) throw new Error(mismatch);
      return resolved;
    }
  }
  for (const candidate of [file, ...names.map(name => path.join(file, name))]) {
    if (await isProgram(candidate, section)) {
      const mismatch = await programPathMismatch(provider?.harness ?? section, candidate);
      if (mismatch) throw new Error(mismatch);
      return candidate;
    }
  }
  throw new Error(msg('指定位置没有找到可运行的 Harness 程序。', 'No runnable Harness executable was found at that location.'));
}

async function savePrivate(file, data) {
  const temp = `${file}.${randomUUID()}.tmp`;
  try {
    await writeFile(temp, data, { flag: 'wx', mode: 0o600 });
    await rename(temp, file);
  } finally { await unlink(temp).catch(() => {}); }
}

async function saveConnection(configFile, tokenFile, section, revision, tokenEnv, dataDir, input) {
  const lockFile = `${configFile}.settings.lock`;
  const lock = await open(lockFile, 'wx', 0o600).catch(error => {
    if (error.code === 'EEXIST') throw new Error(msg('配置正在保存，请重试。', 'Settings are being saved; try again.'));
    throw error;
  });
  try {
    const current = JSON.parse(await readFile(configFile, 'utf8'));
    const next = validateConnectionUpdate(current, section, revision, input);
    const executable = next.executable ? await resolveProgram(section, next.executable) : null;
    if (section === 'codex' && executable && Boolean(/\.exe$/i.test(current.codex?.executable ?? '')) !== /\.exe$/i.test(executable)) {
      throw new Error(msg(
        'WSL 和 Windows 的 Codex 登录与配置目录不同。请为另一种运行方式添加实例。',
        'WSL and Windows use different Codex logins and config directories. Add a separate instance for the other runtime.',
      ));
    }
    current.hub.base_url = next.hubUrl;
    current[section].executable = executable;
    if (next.changedHub) {
      const hubKey = createHash('sha256').update(next.hubUrl).digest('hex').slice(0, 24);
      current.state_dir = path.join(dataDir, `connector-state-${hubKey}`);
    }
    const effectiveTokenEnv = current.hub.token_env ?? tokenEnv;
    if (!/^[A-Za-z_][A-Za-z0-9_]*$/.test(effectiveTokenEnv)) throw new Error(msg('配置中的 Token 变量无效。', 'Invalid Token environment variable name in configuration.'));
    const previousToken = await readFile(tokenFile).catch(error => {
      if (error.code !== 'ENOENT') throw error;
      return null;
    });
    const saved = Object.fromEntries((previousToken?.toString('utf8') ?? '').split(/\r?\n/)
      .map(line => /^([A-Za-z_][A-Za-z0-9_]*)=(.*)$/.exec(line)).filter(Boolean).map(match => [match[1], match[2]]));
    const recordedUrl = saved.HARNESSHUB_MANAGED_HUB_URL;
    const token = next.token ?? retainedAccessToken(saved[effectiveTokenEnv], recordedUrl, next.hubUrl);
    const updateToken = token && (next.token || recordedUrl !== next.hubUrl);
    if (updateToken) {
      await savePrivate(tokenFile, `${effectiveTokenEnv}=${token}\nHARNESSHUB_MANAGED_HUB_URL=${next.hubUrl}\n`);
    }
    try {
      await savePrivate(configFile, JSON.stringify(current, null, 2) + '\n');
    } catch (error) {
      if (updateToken && previousToken !== null) await savePrivate(tokenFile, previousToken);
      else if (updateToken) await unlink(tokenFile);
      throw error;
    }
    process.stdout.write(msg('连接设置已保存。重新启动接收端后生效。\n', 'Connection settings saved. Restart the receiver to apply.\n'));
  } finally {
    await lock.close();
    await unlink(lockFile).catch(() => {});
  }
}

const parsed = parseCliLangArgs(process.argv.slice(2));
await runWithLang(parsed.lang, async () => {
  try {
    if (parsed.invalid !== null) throw new Error(msg('未知的连接设置操作。', 'Unknown connection settings action.'));
    const [action, ...args] = parsed.args;
    if (action === 'resolve') process.stdout.write(await resolveProgram(args[0], args[1]) + '\n');
    else if (action === 'hub-url') {
      const config = args[0] ? JSON.parse(await readFile(args[0], 'utf8')) : null;
      process.stdout.write(normalizeHubUrl(config?.hub?.base_url ?? args[1]) + '\n');
    } else if (action === 'set') {
      let pending = '';
      process.stdin.setEncoding('utf8');
      for await (const chunk of process.stdin) {
        pending += chunk;
        if (pending.length > 32768) throw new Error(msg('连接设置过长。', 'Connection settings payload is too large.'));
      }
      let input;
      try { input = JSON.parse(pending); } catch { throw new Error(msg('连接设置格式无效。', 'Invalid connection settings JSON.')); }
      await saveConnection(...args, input);
    } else throw new Error(msg('未知的连接设置操作。', 'Unknown connection settings action.'));
  } catch (error) {
    process.stderr.write((error.code && error.code !== 'CONFIG_INVALID'
      ? msg('无法读写连接配置。', 'Could not read or write connection settings.')
      : error.message) + '\n');
    process.exitCode = 1;
  }
});
