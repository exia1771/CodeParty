import { randomUUID } from 'node:crypto';
import { open, readFile, rename, unlink, writeFile } from 'node:fs/promises';
import { configuredBrowseRootsState, normalizeConfiguredBrowseRoots } from './endpoint-profile.mjs';
import { msg, parseCliLangArgs, runWithLang } from './locale.mjs';

async function savePrivate(file, data) {
  const temp = `${file}.${randomUUID()}.tmp`;
  try {
    await writeFile(temp, data, { flag: 'wx', mode: 0o600 });
    await rename(temp, file);
  } finally { await unlink(temp).catch(() => {}); }
}

export async function saveBrowseRoots(configFile, expectedVersion, input) {
  if (typeof expectedVersion !== 'string' || !/^[a-f0-9]{64}$/.test(expectedVersion)) {
    throw Object.assign(new Error(msg(
      '可浏览根目录配置版本无效，请重新载入后保存。',
      'Invalid browsable roots settings version; reload before saving.',
    )), { code: 'CONFIG_INVALID' });
  }
  const roots = (() => {
    try {
      return normalizeConfiguredBrowseRoots(input?.roots);
    } catch (error) {
      throw Object.assign(new Error(error.message), { code: 'CONFIG_INVALID' });
    }
  })();
  const lockFile = `${configFile}.settings.lock`;
  const lock = await open(lockFile, 'wx', 0o600).catch(error => {
    if (error.code === 'EEXIST') throw Object.assign(new Error(msg('配置正在保存，请重试。', 'Settings are being saved; try again.')), { code: 'CONFIG_INVALID' });
    throw error;
  });
  try {
    const current = JSON.parse(await readFile(configFile, 'utf8'));
    const existing = configuredBrowseRootsState(current);
    if (existing.version !== expectedVersion) {
      throw Object.assign(new Error(msg(
        '可浏览根目录设置已有变化，请重新载入后保存。',
        'Browsable roots settings changed; reload before saving.',
      )), { code: 'SETTINGS_CONFLICT' });
    }
    const nextHub = { ...(current.hub ?? {}) };
    if (roots.length > 0) nextHub.browse_roots = roots;
    else delete nextHub.browse_roots;
    const next = { ...current, hub: nextHub };
    await savePrivate(configFile, JSON.stringify(next, null, 2) + '\n');
  } finally {
    await lock.close();
    await unlink(lockFile).catch(() => {});
  }
}

if (process.argv[1] && process.argv[1].endsWith('browse-roots-cli.mjs')) {
  const parsed = parseCliLangArgs(process.argv.slice(2));
  await runWithLang(parsed.lang, async () => {
    try {
      if (parsed.invalid !== null) throw Object.assign(new Error(msg('用法：browse-roots set <version>', 'Usage: browse-roots set <version>')), { code: 'CONFIG_INVALID' });
      const [action, configFile, expectedVersion] = parsed.args;
      if (action !== 'set' || !configFile) throw Object.assign(new Error(msg('用法：browse-roots set <version>', 'Usage: browse-roots set <version>')), { code: 'CONFIG_INVALID' });
      let pending = '';
      process.stdin.setEncoding('utf8');
      for await (const chunk of process.stdin) {
        pending += chunk;
        if (pending.length > 32768) throw Object.assign(new Error(msg('可浏览根目录配置过长。', 'Browsable roots payload is too large.')), { code: 'CONFIG_INVALID' });
      }
      let input;
      try { input = JSON.parse(pending); } catch { throw Object.assign(new Error(msg('可浏览根目录格式无效。', 'Invalid browsable roots JSON.')), { code: 'CONFIG_INVALID' }); }
      await saveBrowseRoots(configFile, expectedVersion, input);
      process.stdout.write(msg('可浏览根目录已保存。重新启动接收端后生效。\n', 'Browsable roots saved. Restart the receiver to apply.\n'));
    } catch (error) {
      if (error.code === 'SETTINGS_CONFLICT') {
        process.stderr.write(error.message + '\n');
        process.exitCode = 2;
      } else {
        process.stderr.write((error.code === 'CONFIG_INVALID' ? error.message : msg('无法保存可浏览根目录配置。', 'Could not save browsable roots settings.')) + '\n');
        process.exitCode = 1;
      }
    }
  });
}
