#!/usr/bin/env node
// Shared native Harness capability adapter for scripts/service.sh (`models <config.json>`).
// Prints JSON in common/native-harness.mjs shape; errors go to stderr without secrets or prompts.
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { globalCustomEnvConfigFileForInstance, readEffectiveCustomEnv } from '../../common/custom-env.mjs';
import { msg, parseCliLangArgs, runWithLang } from '../../common/locale.mjs';
import { normalizeNativeModels } from '../../common/native-harness.mjs';
import { minimaxSection } from './config.mjs';
import { listMinimaxModels } from './native/catalog.mjs';

const MESSAGES = {
  CONFIG_INVALID: () => msg('接收端配置无法读取或不完整。', 'Receiver configuration is unreadable or incomplete.'),
  MINIMAX_HOME_UNSAFE: () => msg('minimax.home 必须使用隔离目录，不能指向用户原生配置目录。', 'minimax.home must use an isolated directory, not a user native config directory.'),
  HOME_HARDLINK_UNSUPPORTED: () => msg('minimax.home 所在文件系统不支持硬链接，mcode 无法启动。', 'The filesystem for minimax.home does not support hard links required by mcode.'),
  MINIMAX_AUTH_REQUIRED: () => msg('MiniMax Code 尚未登录或缺少 MINIMAX_API_KEY。', 'MiniMax Code is not signed in or MINIMAX_API_KEY is missing.'),
  PROTOCOL_MISMATCH: () => msg('MiniMax Code 的 ACP 协议版本不兼容。', 'Incompatible MiniMax Code ACP protocol version.'),
  MCP_HTTP_UNSUPPORTED: () => msg('当前 MiniMax Code 未声明 HTTP MCP 支持。', 'Current MiniMax Code build does not advertise HTTP MCP support.'),
};

export async function runNativeModelsCli(argv = process.argv.slice(2), { runtimeOptions = {} } = {}) {
  const parsedLang = parseCliLangArgs(argv, process.env);
  const [action, file] = parsedLang.args;
  return runWithLang(parsedLang.lang, async () => {
    try {
      if (parsedLang.invalid !== null) {
        process.stderr.write(msg(`--lang 参数无效：${parsedLang.invalid}（支持 auto、zh-CN、en）。\n`, `Invalid --lang value: ${parsedLang.invalid} (supported: auto, zh-CN, en).\n`));
        return 2;
      }
      if (action !== 'models' || !file) {
        process.stderr.write(msg('用法：native-cli.mjs [--lang auto|zh-CN|en] models <config.json>\n', 'Usage: native-cli.mjs [--lang auto|zh-CN|en] models <config.json>\n'));
        return 2;
      }
      const raw = JSON.parse(await readFile(file, 'utf8'));
      const keyName = raw?.minimax?.api_key_env ?? 'MINIMAX_API_KEY';
      const scrubEnv = [raw?.hub?.token_env, raw?.hub?.credential_env]
        .filter(name => typeof name === 'string' && name.trim());
      const customEnv = await readEffectiveCustomEnv({
        instanceConfigFile: file,
        globalConfigFile: globalCustomEnvConfigFileForInstance(file, process.env),
        declaredSecrets: [...scrubEnv, ...(keyName ? [keyName] : [])],
        sensitiveNames: [...scrubEnv, ...(keyName ? [keyName] : ['MINIMAX_API_KEY'])],
        env: process.env,
      });
      const { minimax } = minimaxSection(raw, { ...process.env, ...(customEnv.values ?? {}) });
      const result = await listMinimaxModels(minimax, {
        hubUrl: raw?.hub?.base_url ?? 'http://127.0.0.1:5617',
        runtimeOptions: {
          customEnvValues: customEnv.values ?? {},
          scrubEnv,
          ...runtimeOptions,
        },
      });
      const normalized = normalizeNativeModels(result);
      process.stdout.write(`${JSON.stringify(normalized)}\n`);
      return 0;
    } catch (error) {
      const code = error?.code ?? (error instanceof SyntaxError ? 'CONFIG_INVALID' : 'NATIVE_FAILED');
      process.stderr.write(`${MESSAGES[code]?.() ?? msg(`读取 MiniMax Code 模型列表失败（${code}）。`, `Failed to read MiniMax Code model catalog (${code}).`)}\n`);
      return 1;
    }
  });
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  process.exitCode = await runNativeModelsCli(process.argv.slice(2));
}
