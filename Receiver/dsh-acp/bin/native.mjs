#!/usr/bin/env node
// Native adapter for bin/service.sh (INTEGRATION_NATIVE_ENTRY): `native.mjs detect|models <config.json>`.
// Prints one JSON object in the shapes of common/native-harness.mjs; errors go to stderr as a code
// and a plain sentence. Never prints keys, prompts or native output.
import { readFile } from 'node:fs/promises';
import { dshSection } from '../src/config.mjs';
import { detectSources } from '../src/native-follow.mjs';
import { listNativeModels } from '../src/native-models.mjs';

const MESSAGES = {
  CONFIG_INVALID: '接收端配置无法读取或不完整。',
  NATIVE_FOLLOW_UNSUPPORTED: '这个 DSH 安装里找不到它的配置解析器，无法读取本机 DSH 配置。',
  NATIVE_FOLLOW_UNREADABLE: '跟随的 DSH 配置文件无法解析（cordis.patch.yml）。',
  NATIVE_FOLLOW_CREDENTIALS_INSECURE: '跟随的 DSH 的 .credentials.yaml 权限过宽，DSH 要求 0600：chmod 600 后重试。',
  NATIVE_MODELS_UNSUPPORTED: '这个 DSH 没有提供模型选项。',
  PROTOCOL_MISMATCH: 'DSH 的 ACP 协议版本不兼容。',
};

const [action, file] = process.argv.slice(2);
try {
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
    process.stderr.write('用法：native.mjs detect|models <config.json>\n');
    process.exitCode = 2;
  }
} catch (error) {
  const code = error.code ?? (error instanceof SyntaxError ? 'CONFIG_INVALID' : 'NATIVE_FAILED');
  process.stderr.write(`${MESSAGES[code] ?? `读取原生 DSH 信息失败（${code}）。`}\n`);
  process.exitCode = 1;
}
