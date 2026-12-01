#!/usr/bin/env node
// Native adapter for scripts/service.sh (INTEGRATION_NATIVE_ENTRY): `native.mjs models <config.json>`.
// Prints one JSON object in the shape of common/native-harness.mjs; never prints tokens or keys.
import { readFile } from 'node:fs/promises';
import { msg, parseCliLangArgs, runWithLang } from '../../common/locale.mjs';
import { loadConfig } from './config.mjs';
import { listAntigravityModels } from './native/catalog.mjs';

const MESSAGES = {
  CONFIG_INVALID: () => msg('接收端配置无法读取或不完整。', 'Receiver configuration is unreadable or incomplete.'),
  ANTIGRAVITY_AUTH_REQUIRED: () => msg('这个实例的 Antigravity 还没有登录：先在“凭据与代理”里登录或配置 GEMINI_API_KEY。', 'Antigravity is not signed in for this instance yet: sign in or configure GEMINI_API_KEY under "Credentials & Proxy" first.'),
  ANTIGRAVITY_UNSUPPORTED: () => msg('这个 Antigravity 版本没有提供可用的模型目录。', 'This Antigravity version does not expose an available model catalog.'),
  PROCESS_EXIT: () => msg('Antigravity 没有启动成功。', 'Antigravity failed to start.'),
  TIMEOUT: () => msg('Antigravity 启动超时。', 'Antigravity timed out while starting.'),
};

const parsedLang = parseCliLangArgs(process.argv.slice(2), process.env);
const [action, file] = parsedLang.args;
await runWithLang(parsedLang.lang, async () => {
  try {
    if (parsedLang.invalid !== null) {
      process.stderr.write(msg(`--lang 参数无效：${parsedLang.invalid}（支持 auto、zh-CN、en）。\n`, `Invalid --lang value: ${parsedLang.invalid} (supported: auto, zh-CN, en).\n`));
      process.exitCode = 2;
    } else if (action !== 'models') {
      process.stderr.write(msg('用法：native-cli.mjs [--lang auto|zh-CN|en] models <config.json>\n', 'Usage: native-cli.mjs [--lang auto|zh-CN|en] models <config.json>\n'));
      process.exitCode = 2;
    } else {
      const raw = JSON.parse(await readFile(file, 'utf8'));
      // Listing models does not contact Hub. The placeholder only satisfies config validation.
      const authEnv = raw?.hub?.token_env === null
        ? raw.hub.credential_env ?? 'HARNESSHUB_RECEIVER_CREDENTIAL'
        : raw?.hub?.token_env ?? 'HARNESSHUB_TOKEN';
      const environment = { ...process.env, [authEnv]: 'harnesshub-model-catalog' };
      const config = await loadConfig(file, environment);
      process.stdout.write(JSON.stringify(await listAntigravityModels(config.antigravity, { hubUrl: config.hub.baseUrl })) + '\n');
    }
  } catch (error) {
    const code = error.code ?? (error instanceof SyntaxError ? 'CONFIG_INVALID' : 'NATIVE_FAILED');
    process.stderr.write(`${MESSAGES[code]?.() ?? msg(`读取 Antigravity 模型目录失败（${code}）。`, `Failed to read Antigravity model catalog (${code}).`)}\n`);
    process.exitCode = 1;
  }
});
