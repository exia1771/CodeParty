#!/usr/bin/env node
import { parseServerSettings, resolveCliLanguage } from './config/server-settings.mjs';
import { HARNESS_LANGUAGE } from './contracts/errors.mjs';

function pick(language, zhCn, en) {
  return language === HARNESS_LANGUAGE.zhCn ? zhCn : en;
}

function main() {
  const { remainingArgs, language } = resolveCliLanguage(process.argv.slice(2));

  if (remainingArgs.includes('--help')) {
    console.log(pick(
      language,
      '用法：codeparty-hub-server [--urls URL] [--data-dir 路径] [--desktop-token-file 路径] [--decision-secret-key-file 路径] [--key-vault-secret-key-file 路径] [--lang auto|zh-CN|en]',
      'Usage: codeparty-hub-server [--urls URL] [--data-dir PATH] [--desktop-token-file PATH] [--decision-secret-key-file PATH] [--key-vault-secret-key-file PATH] [--lang auto|zh-CN|en]',
    ));
    console.log(pick(
      language,
      '当前为第二阶段 S2.1 独立工程基础（尚未接管 C# HarnessHub.Service 入口）。',
      'Current build is Phase 2 S2.1 standalone engineering foundation (does not replace C# HarnessHub.Service entrypoints yet).',
    ));
    return 0;
  }

  // Validate settings strictly even in foundation mode, and refuse unimplemented runtime modes explicitly.
  const settings = parseServerSettings(remainingArgs);

  if (remainingArgs.includes('--bootstrap-demo')) {
    console.error(pick(
      language,
      '不能在多租户网关根实例初始化演示数据；请先注册独立的测试租户。',
      'Demo data cannot be initialized in a gateway root; use a separately enrolled test tenant.',
    ));
    return 1;
  }

  console.error(pick(
    language,
    `Hub Node.js 服务端目前处于 S2.1 工程基础阶段，HTTP 网关与租户工作进程将在后续切片（S2.2–S2.8）启用。已解析数据目录：${settings.dataDirectory}`,
    `Hub Node.js server is currently at the S2.1 engineering foundation stage; HTTP gateway and tenant workers will be enabled in slices S2.2–S2.8. Resolved data dir: ${settings.dataDirectory}`,
  ));
  return 2;
}

process.exitCode = main();
