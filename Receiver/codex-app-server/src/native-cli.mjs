#!/usr/bin/env node
// Native adapter for scripts/service.sh (INTEGRATION_NATIVE_ENTRY): detect|models <config.json>.
// Prints one JSON object in the shape of common/native-harness.mjs; never prints tokens or keys.
import { readFile } from 'node:fs/promises';
import { msg, parseCliLangArgs, runWithLang } from '../../common/locale.mjs';
import { detectNativeHomeSources } from '../../common/native-home.mjs';
import { loadConfig } from './config.mjs';
import { listCodexModels } from './native/catalog.mjs';

const MESSAGES = {
  CONFIG_INVALID: () => msg('接收端配置无法读取或不完整。', 'Receiver configuration is unreadable or incomplete.'),
  CODEX_AUTH_REQUIRED: () => msg('这个实例的 Codex 还没有登录：先在“凭据与代理”里登录。', 'Codex is not signed in for this instance yet: sign in under "Credentials & Proxy" first.'),
  CODEX_UNSUPPORTED: () => msg('这个 Codex 版本没有提供可用的模型目录。', 'This Codex version does not expose an available model catalog.'),
  PROTOCOL_MISMATCH: () => msg('Codex app-server 协议不兼容。', 'Incompatible Codex app-server protocol version.'),
  PROCESS_EXIT: () => msg('Codex 没有启动成功。', 'Codex failed to start.'),
};

const parsedLang = parseCliLangArgs(process.argv.slice(2), process.env);
const [action, file] = parsedLang.args;
await runWithLang(parsedLang.lang, async () => {
  try {
    if (parsedLang.invalid !== null) {
      process.stderr.write(msg(`--lang 参数无效：${parsedLang.invalid}（支持 auto、zh-CN、en）。\n`, `Invalid --lang value: ${parsedLang.invalid} (supported: auto, zh-CN, en).\n`));
      process.exitCode = 2;
    } else if (action !== 'models' && action !== 'detect') {
      process.stderr.write(msg('用法：native-cli.mjs [--lang auto|zh-CN|en] detect|models <config.json>\n', 'Usage: native-cli.mjs [--lang auto|zh-CN|en] detect|models <config.json>\n'));
      process.exitCode = 2;
    } else {
      const raw = JSON.parse(await readFile(file, 'utf8'));
      if (action === 'detect') {
        process.stdout.write(JSON.stringify(await detectNativeHomeSources(raw, 'codex')) + '\n');
      } else {
        // Listing models does not contact Hub. Keep its real token out of this native process.
        const authEnv = raw?.hub?.token_env === null
          ? raw.hub.credential_env ?? 'HARNESSHUB_RECEIVER_CREDENTIAL'
          : raw?.hub?.token_env ?? 'HARNESSHUB_TOKEN';
        const environment = { ...process.env, [authEnv]: 'harnesshub-model-catalog' };
        const config = await loadConfig(file, environment);
        process.stdout.write(JSON.stringify(await listCodexModels(config.codex, { hubUrl: config.hub.baseUrl })) + '\n');
      }
    }
  } catch (error) {
    const code = error.code ?? (error instanceof SyntaxError ? 'CONFIG_INVALID' : 'NATIVE_FAILED');
    process.stderr.write(`${MESSAGES[code]?.() ?? msg(`读取 Codex 模型目录失败（${code}）。`, `Failed to read Codex model catalog (${code}).`)}\n`);
    process.exitCode = 1;
  }
});
