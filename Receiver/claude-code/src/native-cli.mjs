#!/usr/bin/env node
// Native adapter for scripts/service.sh (INTEGRATION_NATIVE_ENTRY): `native.mjs detect|models <config.json>`.
// Prints one JSON object in the shape of common/native-harness.mjs; never prints tokens or keys.
import { readFile } from 'node:fs/promises';
import { msg, parseCliLangArgs, runWithLang } from '../../common/locale.mjs';
import { detectNativeHomeSources } from '../../common/native-home.mjs';
import { loadConfig } from './config.mjs';
import { listClaudeModels } from './native/catalog.mjs';

const MESSAGES = {
  CONFIG_INVALID: () => msg('接收端配置无法读取或不完整。', 'Receiver configuration is unreadable or incomplete.'),
  CLAUDE_AUTH_REQUIRED: () => msg('当前 Claude Code 配置的认证不可用。', 'Authentication for the current Claude Code setup is unavailable.'),
  CLAUDE_UNSUPPORTED: () => msg('这个 Claude Code 版本没有提供可用的模型目录。', 'This Claude Code version does not expose an available model catalog.'),
  PROCESS_EXIT: () => msg('Claude Code 没有启动成功。', 'Claude Code failed to start.'),
  TIMEOUT: () => msg('Claude Code 启动超时。', 'Claude Code timed out while starting.'),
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
        process.stdout.write(JSON.stringify(await detectNativeHomeSources(raw, 'claude')) + '\n');
      } else {
        // The Hub credential is irrelevant to listing models; satisfy the loader without reading it.
        const authEnv = raw?.hub?.token_env === null
          ? raw.hub.credential_env ?? 'HARNESSHUB_RECEIVER_CREDENTIAL'
          : raw?.hub?.token_env ?? 'HARNESSHUB_TOKEN';
        const config = await loadConfig(file, { ...process.env, [authEnv]: 'harnesshub-model-catalog' });
        process.stdout.write(JSON.stringify(await listClaudeModels(config.claude, { hubUrl: config.hub.baseUrl })) + '\n');
      }
    }
  } catch (error) {
    const code = error.code ?? (error instanceof SyntaxError ? 'CONFIG_INVALID' : 'NATIVE_FAILED');
    const subject = action === 'detect' ? msg('本机配置', 'local setup') : msg('模型目录', 'model catalog');
    process.stderr.write(`${MESSAGES[code]?.() ?? msg(`读取 Claude Code ${subject}失败（${code}）。`, `Failed to read Claude Code ${subject} (${code}).`)}\n`);
    process.exitCode = 1;
  }
});
