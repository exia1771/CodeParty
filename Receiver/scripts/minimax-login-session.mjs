#!/usr/bin/env node
// Interactive MiniMax sign-in supervisor for the management console.
//
// The console starts this process and only sees its exit code. Running the native
// `mcode login` directly would report success on exit 0 even when no authorization
// was written, so the supervisor verifies the isolated home before it exits 0 and
// keeps the previous API-key mode when an account switch is not confirmed.
import { spawn } from 'node:child_process';
import { chmod, mkdir, open, readFile, rename, unlink, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { msg, normalizeLang } from '../common/locale.mjs';
import { nativeCommand } from '../common/native-command.mjs';

const [configFile, requested] = process.argv.slice(2);
const method = requested === 'global' ? 'global' : 'cn';
const wanted = method === 'global' ? 'en' : 'cn';

const fail = (zh, en, code = 3) => {
  process.stderr.write(`${msg(zh, en, normalizeLang(process.env.HARNESSHUB_LANG))}\n`);
  process.exit(code);
};

let config;
try {
  config = JSON.parse(await readFile(configFile, 'utf8'));
} catch {
  fail('无法读取接收端配置。', 'Could not read the receiver configuration.', 2);
}
const section = config?.minimax ?? {};
if (!section.home || !section.executable) fail('MiniMax 配置缺少 home 或 executable。', 'MiniMax configuration is missing home or executable.', 2);

const { readMinimaxAuthState, clearApiKeyConfigYaml } = await import('../minimax-code/src/native/sign-in.mjs');
// This process already runs inside the isolated MiniMax environment. Auth helpers
// must validate the instance home against the real user home, not against this
// process's own isolated HOME/MINIMAX_DATA_DIR, or a valid instance looks unsafe.
const realHome = os.userInfo().homedir;
const helperEnv = { ...process.env };
for (const name of ['MINIMAX_DATA_DIR', 'HOME', 'USERPROFILE', 'XDG_DATA_HOME', 'XDG_CONFIG_HOME']) delete helperEnv[name];
// os.homedir() still reads this supervisor's isolated HOME, so temporarily expose
// the real user home while the helper validates the instance directory.
const withUserHome = async fn => {
  const saved = { HOME: process.env.HOME, USERPROFILE: process.env.USERPROFILE };
  process.env.HOME = realHome;
  process.env.USERPROFILE = realHome;
  try { return await fn(); }
  finally {
    if (saved.HOME === undefined) delete process.env.HOME; else process.env.HOME = saved.HOME;
    if (saved.USERPROFILE === undefined) delete process.env.USERPROFILE; else process.env.USERPROFILE = saved.USERPROFILE;
  }
};
const before = await withUserHome(() => readMinimaxAuthState(section.home, helperEnv)).catch(() => ({ oauthRegions: [] }));
const command = nativeCommand(section.executable, ['login', '--region', method]);
const batch = process.platform === 'win32' && /\.(?:cmd|bat)$/i.test(command.file);
const child = spawn(command.file, command.args, {
  env: process.env, stdio: 'inherit', windowsHide: true, shell: batch,
});
let stopping = false;
const stop = signal => {
  stopping = true;
  try { child.kill(signal); } catch { /* already gone */ }
  setTimeout(() => process.exit(143), 3000).unref?.();
};
process.on('SIGTERM', () => stop('SIGTERM'));
process.on('SIGINT', () => stop('SIGINT'));
child.on('error', () => fail('无法启动 MiniMax 登录程序。', 'Unable to launch the MiniMax sign-in program.', 1));
child.on('close', async code => {
  if (stopping) return;
  if (code !== 0) process.exit(code ?? 1);
  const state = await withUserHome(() => readMinimaxAuthState(section.home, helperEnv)).catch(() => null);
  if (!state?.oauthRegions?.includes(wanted)) {
    fail('MiniMax 登录命令已返回，但隔离 home 中未检测到对应区域的新授权；未确认登录，请重试。',
      'The MiniMax sign-in command returned but no authorization for the selected region was detected in the isolated home; sign-in is unconfirmed. Retry.');
  }
  // Only a confirmed account switch replaces the previous API-key mode and the
  // active region. Re-read under the shared settings lock so a model/connection
  // save made while the browser sign-in was open is never overwritten.
  const restartFile = path.join(path.dirname(configFile), 'restart-required.json');
  const lockFile = `${configFile}.settings.lock`;
  let lock;
  let switchError = null;
  try {
    lock = await open(lockFile, 'wx', 0o600);
  } catch (error) {
    fail(error.code === 'EEXIST'
      ? '配置正在保存，未切换活动账号；请稍后重试。'
      : '无法锁定配置，未切换活动账号。',
    error.code === 'EEXIST'
      ? 'Configuration is being saved; the active account was not switched. Retry later.'
      : 'Could not lock the configuration; the active account was not switched.', 4);
  }
  try {
    const current = JSON.parse(await readFile(configFile, 'utf8'));
    if (current?.minimax?.home !== section.home || current?.minimax?.executable !== section.executable) {
      throw new Error(msg('登录期间实例 home 或程序已变更。', 'The instance home or program changed during sign-in.', normalizeLang(process.env.HARNESSHUB_LANG)));
    }
    const previous = current.minimax?.region ?? null;
    const writeRegion = async value => {
      const next = { ...current, minimax: { ...current.minimax, region: value } };
      const temporary = `${configFile}.${process.pid}.tmp`;
      await writeFile(temporary, `${JSON.stringify(next, null, 2)}\n`, { mode: 0o600 });
      await chmod(temporary, 0o600).catch(() => {});
      await rename(temporary, configFile);
    };
    await writeRegion(method);
    try {
      await withUserHome(() => clearApiKeyConfigYaml(section.home, helperEnv));
    } catch (error) {
      await writeRegion(previous).catch(() => {});
      throw error;
    }
    await mkdir(path.dirname(restartFile), { recursive: true, mode: 0o700 });
    await writeFile(restartFile, `${JSON.stringify({ at: Date.now(), reason: 'login' })}\n`, { mode: 0o600 });
    await chmod(restartFile, 0o600).catch(() => {});
  } catch (error) {
    switchError = error.message;
  } finally {
    await lock.close().catch(() => {});
    await unlink(lockFile).catch(() => {});
  }
  if (switchError) {
    fail(`登录已确认，但切换活动账号配置失败：${switchError}`, `Sign-in was confirmed but switching the active account configuration failed: ${switchError}`, 4);
  }
  if (!before.oauthRegions?.includes(wanted)) {
    // New authorization for the selected region.
  } else {
    process.stdout.write(`${msg('该区域已有授权，未检测到新的登录；已设为当前账号。', 'This region was already authorized; no new sign-in was observed. It is now the active account.', normalizeLang(process.env.HARNESSHUB_LANG))}\n`);
  }
  process.exit(0);
});
