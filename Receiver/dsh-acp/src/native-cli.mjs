#!/usr/bin/env node
// Native adapter for scripts/service.sh (INTEGRATION_NATIVE_ENTRY): `native.mjs detect|models <config.json>`.
// Prints one JSON object in the shapes of common/native-harness.mjs; errors go to stderr as a code
// and a plain sentence. Never prints keys, prompts or native output.
import { readFile } from 'node:fs/promises';
import { msg, parseCliLangArgs, runWithLang } from '../../common/locale.mjs';
import { dshSection } from './config.mjs';
import { detectSources } from './native-follow.mjs';
import { listNativeModels } from './native-models.mjs';

const MESSAGES = {
  CONFIG_INVALID: () => msg('接收端配置无法读取或不完整。', 'Receiver configuration is unreadable or incomplete.'),
  AUTH_MISSING: () => msg('没有可用的 DEEPSEEK_API_KEY：请在「环境变量」或「密钥」中填写 Key，或启用在跟随的本机 DSH 配置里保存 Key。', 'No usable DEEPSEEK_API_KEY: set it under Environment Variables or Keys, or save it in the local DSH setup you follow.'),
  NATIVE_FOLLOW_UNSUPPORTED: () => msg('这个 DSH 安装里找不到它的配置解析器，无法读取本机 DSH 配置。', 'This DSH installation does not expose its config parser; unable to read local DSH settings.'),
  NATIVE_FOLLOW_UNREADABLE: () => msg('跟随的 DSH 配置文件无法解析（cordis.patch.yml）。', 'Followed DSH configuration file could not be parsed (cordis.patch.yml).'),
  NATIVE_FOLLOW_CREDENTIALS_INSECURE: () => msg('跟随的 DSH 的 .credentials.yaml 权限过宽，DSH 要求 0600：chmod 600 后重试。', 'Followed DSH .credentials.yaml permissions are too open; DSH requires 0600 (chmod 600 and retry).'),
  NATIVE_MODELS_UNSUPPORTED: () => msg('这个 DSH 没有提供模型选项。', 'This DSH version does not expose model options.'),
  NATIVE_MODELS_TIMEOUT: () => msg('读取 DSH 模型超时，请检查 DSH 能否正常启动。', 'Reading DSH models timed out. Check that DSH starts correctly.'),
  PROTOCOL_MISMATCH: () => msg('DSH 的 ACP 协议版本不兼容。', 'Incompatible DSH ACP protocol version.'),
};

const parsedLang = parseCliLangArgs(process.argv.slice(2), process.env);
const [action, file] = parsedLang.args;
await runWithLang(parsedLang.lang, async () => {
  try {
    if (parsedLang.invalid !== null) {
      process.stderr.write(msg(`--lang 参数无效：${parsedLang.invalid}（支持 auto、zh-CN、en）。\n`, `Invalid --lang value: ${parsedLang.invalid} (supported: auto, zh-CN, en).\n`));
      process.exitCode = 2;
      return;
    }
    const raw = JSON.parse(await readFile(file, 'utf8'));
    // Detection only reads paths: an instance without a key yet is exactly the one looking for a setup to follow.
    const keyName = raw?.dsh?.api_key_env ?? 'DEEPSEEK_API_KEY';
    // An invalid stored native_follow must not hide the sources the page offers to repair it.
    const { dsh } = action === 'detect'
      ? dshSection({ ...raw, native_follow: null }, { ...process.env, [keyName]: process.env[keyName] || 'unused-for-detection' })
      : dshSection(raw, process.env);
    if (action === 'detect') {
      process.stdout.write(JSON.stringify({ sources: await detectSources({ executable: dsh.executable, receiverHome: dsh.home }) }) + '\n');
    } else if (action === 'models') {
      process.stdout.write(JSON.stringify(await listNativeModels(dsh)) + '\n');
    } else {
      process.stderr.write(msg('用法：native-cli.mjs [--lang auto|zh-CN|en] detect|models <config.json>\n', 'Usage: native-cli.mjs [--lang auto|zh-CN|en] detect|models <config.json>\n'));
      process.exitCode = 2;
    }
  } catch (error) {
    const code = error.code ?? (error instanceof SyntaxError ? 'CONFIG_INVALID' : 'NATIVE_FAILED');
    process.stderr.write(`${MESSAGES[code]?.() ?? msg(`读取原生 DSH 信息失败（${code}）。`, `Failed to read native DSH information (${code}).`)}\n`);
    process.exitCode = 1;
  }
});
