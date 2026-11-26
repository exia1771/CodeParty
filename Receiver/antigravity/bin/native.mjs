#!/usr/bin/env node
// Native adapter for bin/service.sh (INTEGRATION_NATIVE_ENTRY): `native.mjs models <config.json>`.
// Prints one JSON object in the shape of common/native-harness.mjs; never prints tokens or keys.
import { readFile } from 'node:fs/promises';
import { loadConfig } from '../src/config.mjs';
import { listAntigravityModels } from '../src/native/catalog.mjs';

const MESSAGES = {
  CONFIG_INVALID: '接收端配置无法读取或不完整。',
  ANTIGRAVITY_AUTH_REQUIRED: '这个实例的 Antigravity 还没有登录：先在“凭据与代理”里登录或配置 GEMINI_API_KEY。',
  ANTIGRAVITY_UNSUPPORTED: '这个 Antigravity 版本没有提供可用的模型目录。',
  PROCESS_EXIT: 'Antigravity 没有启动成功。',
  TIMEOUT: 'Antigravity 启动超时。',
};

const [action, file] = process.argv.slice(2);
try {
  if (action !== 'models') {
    process.stderr.write('用法：native.mjs models <config.json>\n');
    process.exitCode = 2;
  } else {
    const raw = JSON.parse(await readFile(file, 'utf8'));
    const tokenEnv = raw?.hub?.token_env ?? 'HARNESSHUB_TOKEN';
    const environment = { ...process.env };
    // The native adapter only needs to pass config validation; it never talks to the Hub.
    if (tokenEnv) environment[tokenEnv] = 'harnesshub-model-catalog';
    const config = await loadConfig(file, environment);
    process.stdout.write(JSON.stringify(await listAntigravityModels(config.antigravity, { hubUrl: config.hub.baseUrl })) + '\n');
  }
} catch (error) {
  const code = error.code ?? (error instanceof SyntaxError ? 'CONFIG_INVALID' : 'NATIVE_FAILED');
  process.stderr.write(`${MESSAGES[code] ?? `读取 Antigravity 模型目录失败（${code}）。`}\n`);
  process.exitCode = 1;
}
