#!/usr/bin/env node
// Interactive MiniMax sign-in supervisor for the management console.
//
// The console starts this process and only sees its exit code. Running the native
// `mcode login` directly would report success on exit 0 even when no authorization
// was written, so the supervisor verifies the isolated home before it exits 0 and
// keeps the previous API-key mode when an account switch is not confirmed.
import { spawn } from 'node:child_process';
import { chmod, mkdir, readFile, writeFile } from 'node:fs/promises';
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
  const state = await readMinimaxAuthState(section.home, process.env).catch(() => null);
  if (!state?.oauthRegions?.includes(wanted)) {
    fail('MiniMax 登录命令已返回，但隔离 home 中未检测到对应区域的新授权；未确认登录，请重试。',
      'The MiniMax sign-in command returned but no authorization for the selected region was detected in the isolated home; sign-in is unconfirmed. Retry.');
  }
  // Only a confirmed account switch replaces the previous API-key mode.
  await clearApiKeyConfigYaml(section.home).catch(() => {});
  const restartFile = path.join(path.dirname(configFile), 'restart-required.json');
  await mkdir(path.dirname(restartFile), { recursive: true, mode: 0o700 }).catch(() => {});
  await writeFile(restartFile, `${JSON.stringify({ at: Date.now(), reason: 'login' })}\n`, { mode: 0o600 }).catch(() => {});
  await chmod(restartFile, 0o600).catch(() => {});
  process.exit(0);
});
