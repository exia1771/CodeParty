#!/usr/bin/env node
// Native adapter for bin/service.sh (INTEGRATION_NATIVE_ENTRY): detect|models <config.json>.
// Prints one JSON object in the shape of common/native-harness.mjs; never prints tokens or keys.
import { readFile } from 'node:fs/promises';
import { detectNativeHomeSources } from '../../common/native-home.mjs';
import { loadConfig } from '../src/config.mjs';
import { listCodexModels } from '../src/native/catalog.mjs';

const MESSAGES = {
  CONFIG_INVALID: '接收端配置无法读取或不完整。',
  CODEX_AUTH_REQUIRED: '这个实例的 Codex 还没有登录：先在“凭据与代理”里登录。',
  CODEX_UNSUPPORTED: '这个 Codex 版本没有提供可用的模型目录。',
  PROTOCOL_MISMATCH: 'Codex app-server 协议不兼容。',
  PROCESS_EXIT: 'Codex 没有启动成功。',
};

const [action, file] = process.argv.slice(2);
try {
  if (action !== 'models' && action !== 'detect') {
    process.stderr.write('用法：native.mjs detect|models <config.json>\n');
    process.exitCode = 2;
  } else {
    const raw = JSON.parse(await readFile(file, 'utf8'));
    if (action === 'detect') {
      process.stdout.write(JSON.stringify(await detectNativeHomeSources(raw, 'codex')) + '\n');
    } else {
      // Listing models does not contact Hub. Keep its real token out of this native process.
      const tokenEnv = raw?.hub?.token_env ?? 'HARNESSHUB_TOKEN';
      const environment = { ...process.env, [tokenEnv]: 'harnesshub-model-catalog' };
      const config = await loadConfig(file, environment);
      process.stdout.write(JSON.stringify(await listCodexModels(config.codex, { hubUrl: config.hub.baseUrl })) + '\n');
    }
  }
} catch (error) {
  const code = error.code ?? (error instanceof SyntaxError ? 'CONFIG_INVALID' : 'NATIVE_FAILED');
  process.stderr.write(`${MESSAGES[code] ?? `读取 Codex 模型目录失败（${code}）。`}\n`);
  process.exitCode = 1;
}
