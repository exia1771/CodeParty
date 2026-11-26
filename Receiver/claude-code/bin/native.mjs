#!/usr/bin/env node
// Native adapter for bin/service.sh (INTEGRATION_NATIVE_ENTRY): `native.mjs detect|models <config.json>`.
// Prints one JSON object in the shape of common/native-harness.mjs; never prints tokens or keys.
import { readFile } from 'node:fs/promises';
import { detectNativeHomeSources } from '../../common/native-home.mjs';
import { loadConfig } from '../src/config.mjs';
import { listClaudeModels } from '../src/native/catalog.mjs';

const MESSAGES = {
  CONFIG_INVALID: '接收端配置无法读取或不完整。',
  CLAUDE_AUTH_REQUIRED: '当前 Claude Code 配置的认证不可用。',
  CLAUDE_UNSUPPORTED: '这个 Claude Code 版本没有提供可用的模型目录。',
  PROCESS_EXIT: 'Claude Code 没有启动成功。',
  TIMEOUT: 'Claude Code 启动超时。',
};

const [action, file] = process.argv.slice(2);
try {
  if (action !== 'models' && action !== 'detect') {
    process.stderr.write('用法：native.mjs detect|models <config.json>\n');
    process.exitCode = 2;
  } else {
    const raw = JSON.parse(await readFile(file, 'utf8'));
    if (action === 'detect') {
      process.stdout.write(JSON.stringify(await detectNativeHomeSources(raw, 'claude')) + '\n');
    } else {
      // The Hub credential is irrelevant to listing models; satisfy the loader without reading it.
      const tokenEnv = raw?.hub?.token_env ?? 'HARNESSHUB_TOKEN';
      const config = await loadConfig(file, { ...process.env, [tokenEnv]: 'harnesshub-model-catalog' });
      process.stdout.write(JSON.stringify(await listClaudeModels(config.claude, { hubUrl: config.hub.baseUrl })) + '\n');
    }
  }
} catch (error) {
  const code = error.code ?? (error instanceof SyntaxError ? 'CONFIG_INVALID' : 'NATIVE_FAILED');
  const subject = action === 'detect' ? '本机配置' : '模型目录';
  process.stderr.write(`${MESSAGES[code] ?? `读取 Claude Code ${subject}失败（${code}）。`}\n`);
  process.exitCode = 1;
}
