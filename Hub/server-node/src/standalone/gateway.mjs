#!/usr/bin/env node
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  parseServerSettings,
  resolveCliLanguage,
} from '../config/server-settings.mjs';
import { HARNESS_LANGUAGE } from '../contracts/errors.mjs';
import { startTenantGateway } from '../gateway/index.mjs';
import { TenantRuntimeError, requestServerStop } from '../tenant/index.mjs';

export const DEFAULT_WORKER_ENTRY_PATH = fileURLToPath(new URL('./worker.mjs', import.meta.url));
export const DEFAULT_STANDALONE_SERVER_URL = 'http://127.0.0.1:0';

const BOOLEAN_FLAGS = new Set([
  '--help',
  '--stop',
  '--bootstrap-demo',
  '--tenant-worker',
]);

const VALUE_FLAGS = new Set([
  '--urls',
  '--data-dir',
  '--desktop-token-file',
  '--decision-secret-key-file',
  '--key-vault-secret-key-file',
  '--allowed-hosts',
  '--worker-entry',
]);

const CONTROLLED_ERROR_CODE_RE = /^[A-Z0-9_]{1,64}$/;
const KNOWN_SYSTEM_ERROR_CODES = new Set(['EPERM', 'ENOENT', 'EEXIST', 'ENOTDIR', 'EBUSY', 'EIO']);

const CLI_MESSAGES = Object.freeze({
  UNSUPPORTED_ARGUMENT: Object.freeze({
    zhCn: '存在不受支持的命令行参数。请运行 --help 查看支持的选项。',
    en: 'Unsupported command-line argument. Run with --help to view supported options.',
  }),
  MISSING_ARGUMENT_VALUE: Object.freeze({
    zhCn: '命令行选项缺少有效参数值。请运行 --help 查看用法。',
    en: 'A required command-line option value is missing. Run with --help for usage.',
  }),
  MISSING_DATA_DIRECTORY: Object.freeze({
    zhCn: '独立网关入口必须显式指定隔离数据目录（--data-dir 或 HARNESSHUB_DATA_DIR）。',
    en: 'An explicit isolated data directory (--data-dir or HARNESSHUB_DATA_DIR) is required.',
  }),
  INVALID_LISTENER_URL: Object.freeze({
    zhCn: '监听地址无效；请配置单一绝对 http:// 或 https:// 回环地址（路径为 /，例如 http://127.0.0.1:0）。',
    en: 'Invalid listener URL; configure one absolute loopback http:// or https:// URL with path / (for example http://127.0.0.1:0).',
  }),
  NON_LOOPBACK_HTTP_FORBIDDEN: Object.freeze({
    zhCn: '非回环监听地址必须启用 HTTPS 与服务端证书配置。',
    en: 'Non-loopback listeners require HTTPS and a configured server certificate.',
  }),
  HTTPS_OPTIONS_REQUIRED: Object.freeze({
    zhCn: '独立 CLI 网关目前仅支持回环 http:// 监听地址；HTTPS 需通过编程接口传入证书配置。',
    en: 'Standalone CLI gateway currently requires a loopback http:// listener URL unless HTTPS certificate options are provided programmatically.',
  }),
  INVALID_WORKER_ENTRY: Object.freeze({
    zhCn: '必须为 --worker-entry 提供非空脚本路径（省略时默认使用同目录 worker.mjs）。',
    en: 'A non-empty file path is required for --worker-entry (omit to default to sibling worker.mjs).',
  }),
  INVALID_CONFIGURATION: Object.freeze({
    zhCn: '命令行配置校验失败。请运行 --help 核对参数格式后重试。',
    en: 'Invalid gateway configuration. Run with --help and verify your options.',
  }),
  WORKER_ENTRY_MISSING: Object.freeze({
    zhCn: '未找到约定的租户工作进程脚本（worker.mjs 或 --worker-entry）。请确认独立服务端文件完整。',
    en: 'The standalone tenant worker script (worker.mjs or --worker-entry) was not found or is not a regular file.',
  }),
  INSTANCE_LOCKED: Object.freeze({
    zhCn: '该隔离数据目录已被另一运行中的网关或维护进程锁定。请先停机或改用新的 --data-dir。',
    en: 'Another active gateway or maintenance process already holds the lock for this data directory. Stop it or use a different --data-dir.',
  }),
  INSTANCE_LOCK_TIMEOUT: Object.freeze({
    zhCn: '获取隔离数据目录独占实例锁超时。请检查残留进程或稍后重试。',
    en: 'Timed out acquiring the exclusive instance lock for this data directory. Check running processes or retry.',
  }),
  LOCK_BACKEND_UNAVAILABLE: Object.freeze({
    zhCn: '操作系统独占实例锁后端不可用。请检查运行环境（POSIX flock 或 Windows PowerShell）。',
    en: 'The OS exclusive instance lock backend is unavailable. Verify the host environment (POSIX flock or Windows PowerShell).',
  }),
  EADDRINUSE: Object.freeze({
    zhCn: '指定的监听端口已被占用。请改用空闲端口或动态回环端口 http://127.0.0.1:0。',
    en: 'The configured listener port is already in use. Choose another port or dynamic loopback http://127.0.0.1:0.',
  }),
  EACCES: Object.freeze({
    zhCn: '监听端口或隔离数据目录权限不足，无法启动独立网关。请检查权限配置。',
    en: 'Permission denied binding the listener port or accessing the private data directory.',
  }),
  EADDRNOTAVAIL: Object.freeze({
    zhCn: '无法绑定指定的监听地址。请确认回环地址配置有效。',
    en: 'The configured listener address is not available. Verify the loopback host configuration.',
  }),
  PLATFORM_NOT_SUPPORTED: Object.freeze({
    zhCn: '请使用系统服务管理器或发送 SIGTERM 停止服务。',
    en: 'Use the platform service manager or SIGTERM.',
  }),
  STOP_SIGNAL_NOT_FOUND: Object.freeze({
    zhCn: '当前登录会话中没有负责该数据目录的服务进程。已安装的 Windows 服务必须通过系统服务管理器停止。',
    en: 'No server in this logon session owns that data directory. Installed Windows services must be stopped through the service manager.',
  }),
  STOP_SIGNAL_FAILED: Object.freeze({
    zhCn: '向独立网关发送停机信号失败。请确认隔离数据目录与当前登录会话权限。',
    en: 'Failed to deliver the standalone gateway stop signal. Verify data directory access and same-session permissions.',
  }),
  WORKER_STOP_FAILED: Object.freeze({
    zhCn: '部分租户工作进程未能按时停机，根实例锁已保留。请排查残留进程后重试停机。',
    en: 'One or more tenant workers failed to stop cleanly; root instance lock remains held. Inspect active processes and retry.',
  }),
  LOCK_RELEASE_FAILED: Object.freeze({
    zhCn: '释放根实例独占锁超时。请确认持锁进程已退出后重试。',
    en: 'Timed out waiting to release the root exclusive instance lock. Verify the lock holder exited and retry.',
  }),
  GATEWAY_STOP_FAILED: Object.freeze({
    zhCn: '独立网关停机未完全收敛。请检查工作进程与根实例锁状态后重试。',
    en: 'Standalone gateway shutdown did not converge cleanly. Check active workers and root instance lock state.',
  }),
  GATEWAY_START_FAILED: Object.freeze({
    zhCn: '独立网关启动失败。请检查监听配置（--urls）、隔离数据目录权限（--data-dir）及 worker.mjs 可用性。',
    en: 'Standalone gateway failed to start. Check listener configuration (--urls), private data directory access (--data-dir), and worker availability.',
  }),
});

class StandaloneCliError extends Error {
  constructor(code, message) {
    super(message);
    this.name = 'StandaloneCliError';
    this.code = code;
  }
}

function pick(language, zhCn, en) {
  return language === HARNESS_LANGUAGE.zhCn ? zhCn : en;
}

function getControlledMessage(code, language, fallbackCode) {
  const entry = CLI_MESSAGES[code] ?? CLI_MESSAGES[fallbackCode];
  return pick(language, entry.zhCn, entry.en);
}

function resolveControlledErrorCode(error, fallbackCode) {
  const rawCode = error?.code;
  if (typeof rawCode !== 'string' || !CONTROLLED_ERROR_CODE_RE.test(rawCode)) {
    return fallbackCode;
  }
  if (rawCode === 'EPERM') return 'EACCES';
  if (
    error instanceof TenantRuntimeError
    || error instanceof StandaloneCliError
    || Object.hasOwn(CLI_MESSAGES, rawCode)
    || KNOWN_SYSTEM_ERROR_CODES.has(rawCode)
  ) {
    return rawCode;
  }
  return fallbackCode;
}

function classifySettingsErrorCode(error) {
  if (error instanceof StandaloneCliError) {
    return error.code;
  }
  const msg = typeof error?.message === 'string' ? error.message : '';
  if (msg.startsWith('A value is required for ')) {
    return 'MISSING_ARGUMENT_VALUE';
  }
  if (msg === 'Configure one absolute HTTP(S) listener URL.') {
    return 'INVALID_LISTENER_URL';
  }
  if (msg === 'Non-loopback listeners require HTTPS and a configured server certificate.') {
    return 'NON_LOOPBACK_HTTP_FORBIDDEN';
  }
  return 'INVALID_CONFIGURATION';
}

function classifyStartErrorCode(error) {
  const rawCode = resolveControlledErrorCode(error, '');
  if (rawCode && Object.hasOwn(CLI_MESSAGES, rawCode)) {
    return rawCode;
  }
  const msg = typeof error?.message === 'string' ? error.message : '';
  if (msg === 'HTTPS gateway listeners require httpsOptions with certificate/key configuration.') {
    return 'HTTPS_OPTIONS_REQUIRED';
  }
  if (msg === 'Configure one absolute HTTP(S) listener URL.') {
    return 'INVALID_LISTENER_URL';
  }
  if (msg === 'Non-loopback listeners require HTTPS and a configured server certificate.') {
    return 'NON_LOOPBACK_HTTP_FORBIDDEN';
  }
  return rawCode || 'GATEWAY_START_FAILED';
}

function formatControlledCliError(code, language, fallbackCode) {
  const safeCode = CONTROLLED_ERROR_CODE_RE.test(code) ? code : fallbackCode;
  const message = getControlledMessage(safeCode, language, fallbackCode);
  return `[${safeCode}] ${message}`;
}

function assertRegularFileExists(filePath) {
  let stat;
  try {
    stat = fs.statSync(filePath);
  } catch (error) {
    throw new TenantRuntimeError(
      503,
      'WORKER_ENTRY_MISSING',
      'Standalone worker script was not found.',
      { cause: error },
    );
  }
  if (!stat.isFile()) {
    throw new TenantRuntimeError(
      503,
      'WORKER_ENTRY_MISSING',
      'Standalone worker script is not a regular file.',
    );
  }
}

function formatCliHelp(language) {
  return [
    pick(
      language,
      '用法：node src/standalone/gateway.mjs --data-dir <隔离目录> [--urls <URL>] [--desktop-token-file <路径>] [--allowed-hosts <主机列表>] [--worker-entry <路径>] [--lang auto|zh-CN|en]',
      'Usage: node src/standalone/gateway.mjs --data-dir <ISOLATED_DIR> [--urls <URL>] [--desktop-token-file <PATH>] [--allowed-hosts <HOSTS>] [--worker-entry <PATH>] [--lang auto|zh-CN|en]',
    ),
    pick(
      language,
      '可重复隔离启动示例：node src/standalone/gateway.mjs --data-dir /tmp/hub-gw --urls http://127.0.0.1:0',
      'Repeatable isolated start: node src/standalone/gateway.mjs --data-dir /tmp/hub-gw --urls http://127.0.0.1:0',
    ),
    pick(
      language,
      '默认启用动态回环端口 http://127.0.0.1:0 并懒启动同目录 worker.mjs；可用 --stop --data-dir <隔离目录>（Windows）或 SIGTERM（POSIX）停机。',
      'Defaults to dynamic loopback http://127.0.0.1:0 and lazy-spawns sibling worker.mjs; stop with --stop --data-dir <ISOLATED_DIR> (Windows) or SIGTERM (POSIX).',
    ),
  ].join('\n');
}

/**
 * Parse and validate standalone root gateway CLI arguments without echoing untrusted user tokens
 * into error messages. Enforces an explicit isolated `--data-dir` / `HARNESSHUB_DATA_DIR`,
 * defaults `--urls` to `http://127.0.0.1:0`, and defaults `--worker-entry` to `./worker.mjs`.
 *
 * @param {string[]} [args]
 * @param {{ env?: NodeJS.ProcessEnv, platform?: NodeJS.Platform }} [runtime]
 */
export function parseStandaloneGatewayArgs(args = [], runtime = {}) {
  const env = runtime.env ?? process.env;
  const platform = runtime.platform ?? process.platform;
  const { remainingArgs, language } = resolveCliLanguage(args, env);

  let help = false;
  let stop = false;
  let bootstrapDemo = false;
  let tenantWorker = false;
  let hasUrlsFlag = false;
  let workerEntry = null;
  const settingsArgs = [];

  for (let i = 0; i < remainingArgs.length; i += 1) {
    const arg = remainingArgs[i];
    if (arg === '--lang') {
      throw new StandaloneCliError(
        'MISSING_ARGUMENT_VALUE',
        getControlledMessage('MISSING_ARGUMENT_VALUE', language, 'MISSING_ARGUMENT_VALUE'),
      );
    }
    if (BOOLEAN_FLAGS.has(arg)) {
      if (arg === '--help') help = true;
      else if (arg === '--stop') stop = true;
      else if (arg === '--bootstrap-demo') bootstrapDemo = true;
      else if (arg === '--tenant-worker') tenantWorker = true;
      continue;
    }
    if (VALUE_FLAGS.has(arg)) {
      if (i + 1 >= remainingArgs.length || remainingArgs[i + 1].startsWith('--')) {
        throw new StandaloneCliError(
          'MISSING_ARGUMENT_VALUE',
          getControlledMessage('MISSING_ARGUMENT_VALUE', language, 'MISSING_ARGUMENT_VALUE'),
        );
      }
      const value = remainingArgs[++i];
      if (arg === '--worker-entry') {
        workerEntry = value;
      } else {
        if (arg === '--urls') hasUrlsFlag = true;
        settingsArgs.push(arg, value);
      }
      continue;
    }
    throw new StandaloneCliError(
      'UNSUPPORTED_ARGUMENT',
      getControlledMessage('UNSUPPORTED_ARGUMENT', language, 'UNSUPPORTED_ARGUMENT'),
    );
  }

  if (help) {
    return Object.freeze({
      mode: 'help',
      language,
      settings: null,
      workerEntryPath: DEFAULT_WORKER_ENTRY_PATH,
    });
  }

  if (bootstrapDemo) {
    return Object.freeze({
      mode: 'bootstrap-demo-rejected',
      language,
      settings: null,
      workerEntryPath: DEFAULT_WORKER_ENTRY_PATH,
    });
  }

  if (tenantWorker) {
    return Object.freeze({
      mode: 'tenant-worker-rejected',
      language,
      settings: null,
      workerEntryPath: DEFAULT_WORKER_ENTRY_PATH,
    });
  }

  const effectiveSettingsArgs = hasUrlsFlag || env.HARNESSHUB_SERVER_URL !== undefined
    ? settingsArgs
    : [...settingsArgs, '--urls', DEFAULT_STANDALONE_SERVER_URL];

  let settings;
  try {
    settings = parseServerSettings(effectiveSettingsArgs, { env, platform });
  } catch (error) {
    const code = classifySettingsErrorCode(error);
    throw new StandaloneCliError(code, getControlledMessage(code, language, 'INVALID_CONFIGURATION'));
  }

  if (!settings.hasExplicitDataDirectory) {
    throw new StandaloneCliError(
      'MISSING_DATA_DIRECTORY',
      getControlledMessage('MISSING_DATA_DIRECTORY', language, 'MISSING_DATA_DIRECTORY'),
    );
  }

  if (workerEntry !== null && workerEntry.trim().length === 0) {
    throw new StandaloneCliError(
      'INVALID_WORKER_ENTRY',
      getControlledMessage('INVALID_WORKER_ENTRY', language, 'INVALID_WORKER_ENTRY'),
    );
  }
  const workerEntryPath = workerEntry !== null
    ? path.resolve(workerEntry.trim())
    : DEFAULT_WORKER_ENTRY_PATH;

  return Object.freeze({
    mode: stop ? 'stop' : 'start',
    language,
    settings,
    workerEntryPath,
  });
}

/**
 * Start the standalone multi-tenant root gateway by composing `startTenantGateway`
 * with the default sibling `src/standalone/worker.mjs` entry (unless overridden).
 * Refuses to default to live user directories; callers must supply an explicit `dataDirectory`.
 *
 * @param {Record<string, unknown>} [options]
 */
export async function startStandaloneGateway(options = {}) {
  if (options === null || typeof options !== 'object' || Array.isArray(options)) {
    throw new TypeError('startStandaloneGateway requires an options object.');
  }
  if (typeof options.dataDirectory !== 'string' || options.dataDirectory.trim().length === 0) {
    throw new TenantRuntimeError(422, 'MISSING_DATA_DIRECTORY', 'startStandaloneGateway requires an explicit isolated dataDirectory.');
  }

  let workerEntryPath = DEFAULT_WORKER_ENTRY_PATH;
  if (options.workerEntryPath !== undefined) {
    if (typeof options.workerEntryPath !== 'string' || options.workerEntryPath.trim().length === 0) {
      throw new TenantRuntimeError(422, 'INVALID_WORKER_ENTRY', 'workerEntryPath must be a non-empty file path.');
    }
    workerEntryPath = path.resolve(options.workerEntryPath.trim());
  }

  assertRegularFileExists(workerEntryPath);

  const serverUrl = typeof options.serverUrl === 'string' && options.serverUrl.trim().length > 0
    ? options.serverUrl.trim()
    : DEFAULT_STANDALONE_SERVER_URL;

  const gateway = await startTenantGateway({
    ...options,
    dataDirectory: options.dataDirectory,
    serverUrl,
    workerEntryPath,
  });

  return Object.freeze({
    ...gateway,
    workerEntryPath,
  });
}

function waitForGatewayShutdown(gateway, { platform, processObj, getStopError }) {
  return new Promise((resolve) => {
    let settled = false;
    let unexpectedLockLoss = false;
    let winSignalTriggered = false;
    let pollTimer = null;

    const cleanup = () => {
      if (pollTimer) {
        clearInterval(pollTimer);
        pollTimer = null;
      }
      gateway.gatewayLock?.signal?.removeEventListener('abort', onLockAbort);
      if (platform === 'win32' && processObj) {
        processObj.off?.('SIGINT', onWinSignal);
        processObj.off?.('SIGTERM', onWinSignal);
      }
    };

    const finish = (code) => {
      if (settled) return;
      settled = true;
      cleanup();
      resolve(code);
    };

    const onLockAbort = () => {
      if (!winSignalTriggered && !gateway.stopSignal?.wasSignaled()) {
        unexpectedLockLoss = true;
      }
    };

    const onWinSignal = () => {
      winSignalTriggered = true;
      void gateway.stop().catch(() => {});
    };

    if (gateway.gatewayLock?.signal) {
      if (gateway.gatewayLock.signal.aborted) {
        onLockAbort();
      } else {
        gateway.gatewayLock.signal.addEventListener('abort', onLockAbort, { once: true });
      }
    }

    if (platform === 'win32' && processObj && typeof processObj.on === 'function') {
      processObj.on('SIGINT', onWinSignal);
      processObj.on('SIGTERM', onWinSignal);
    }

    const check = () => {
      if (gateway.isStopped()) {
        const hasError = Boolean(getStopError()) || unexpectedLockLoss;
        finish(hasError ? 1 : 0);
      }
    };

    pollTimer = setInterval(check, 25);
    check();
  });
}

/**
 * Execute the standalone gateway CLI lifecycle.
 * Uses controlled error codes and fixed actionable prompts on `stderr` rather than
 * echoing raw user input or arbitrary `error.message` strings.
 *
 * @param {string[]} [argv]
 * @param {{
 *   env?: NodeJS.ProcessEnv,
 *   platform?: NodeJS.Platform,
 *   stdout?: { write: (chunk: string) => unknown },
 *   stderr?: { write: (chunk: string) => unknown },
 *   processObj?: NodeJS.EventEmitter,
 *   windowsOptions?: Record<string, unknown>,
 *   stopSignal?: unknown,
 *   onDiagnostic?: (tenantId: string, diag: Record<string, unknown>) => void,
 *   onStopError?: (err: Error) => void,
 *   onReady?: (gateway: Awaited<ReturnType<typeof startStandaloneGateway>>) => void,
 *   startGateway?: typeof startStandaloneGateway,
 *   requestStop?: typeof requestServerStop,
 *   waitForExit?: boolean,
 * }} [runtime]
 * @returns {Promise<number>}
 */
export async function runStandaloneGatewayCli(argv = process.argv.slice(2), runtime = {}) {
  const env = runtime.env ?? process.env;
  const platform = runtime.platform ?? process.platform;
  const stdout = runtime.stdout ?? process.stdout;
  const stderr = runtime.stderr ?? process.stderr;
  const startGateway = runtime.startGateway ?? startStandaloneGateway;
  const requestStop = runtime.requestStop ?? requestServerStop;

  let parsed;
  try {
    parsed = parseStandaloneGatewayArgs(argv, { env, platform });
  } catch (error) {
    const { language } = resolveCliLanguage(argv, env);
    const code = classifySettingsErrorCode(error);
    stderr.write(`${formatControlledCliError(code, language, 'INVALID_CONFIGURATION')}\n`);
    return 2;
  }

  if (parsed.mode === 'help') {
    stdout.write(`${formatCliHelp(parsed.language)}\n`);
    return 0;
  }

  if (parsed.mode === 'bootstrap-demo-rejected') {
    stderr.write(`${pick(
      parsed.language,
      '不能在多租户网关根实例初始化演示数据；请先注册独立的测试租户。',
      'Demo data cannot be initialized in a gateway root; use a separately enrolled test tenant.',
    )}\n`);
    return 1;
  }

  if (parsed.mode === 'tenant-worker-rejected') {
    stderr.write(`${pick(
      parsed.language,
      'gateway.mjs 仅作为多租户根网关入口；请直接启动 worker.mjs 运行租户工作进程。',
      'gateway.mjs is the multi-tenant root gateway entrypoint; use worker.mjs for tenant workers.',
    )}\n`);
    return 2;
  }

  if (parsed.mode === 'stop') {
    try {
      const stopRes = requestStop(parsed.settings.dataDirectory, {
        platform,
        windowsOptions: runtime.windowsOptions,
      });
      if (stopRes.ok) {
        stdout.write(`${pick(
          parsed.language,
          '已向该隔离数据目录对应的独立网关发送停机信号。',
          'Signaled standalone gateway shutdown for the configured data directory.',
        )}\n`);
        return 0;
      }
      const notFoundCode = resolveControlledErrorCode(stopRes, 'STOP_SIGNAL_NOT_FOUND');
      stderr.write(`${formatControlledCliError(notFoundCode, parsed.language, 'STOP_SIGNAL_NOT_FOUND')}\n`);
      return Number.isInteger(stopRes.exitCode) ? stopRes.exitCode : 2;
    } catch (error) {
      const stopErrCode = resolveControlledErrorCode(error, 'STOP_SIGNAL_FAILED');
      stderr.write(`${formatControlledCliError(stopErrCode, parsed.language, 'STOP_SIGNAL_FAILED')}\n`);
      return 1;
    }
  }

  let stopError = null;
  let gateway;
  try {
    gateway = await startGateway({
      dataDirectory: parsed.settings.dataDirectory,
      serverUrl: parsed.settings.serverUrl,
      tokenFile: parsed.settings.tokenFile,
      allowedHosts: parsed.settings.allowedHosts,
      workerEntryPath: parsed.workerEntryPath,
      platform,
      windowsOptions: runtime.windowsOptions,
      stopSignal: runtime.stopSignal,
      onDiagnostic: runtime.onDiagnostic,
      onStopError: (err) => {
        stopError = err;
        runtime.onStopError?.(err);
        const code = resolveControlledErrorCode(err, 'GATEWAY_STOP_FAILED');
        stderr.write(`${formatControlledCliError(code, parsed.language, 'GATEWAY_STOP_FAILED')}\n`);
      },
    });
  } catch (error) {
    const startErrCode = classifyStartErrorCode(error);
    stderr.write(`${formatControlledCliError(startErrCode, parsed.language, 'GATEWAY_START_FAILED')}\n`);
    return 1;
  }

  stdout.write(`${JSON.stringify({
    status: 'ready',
    mode: 'tenant_gateway',
    url: gateway.url,
    port: gateway.port,
    pid: process.pid,
    data_directory: gateway.dataDirectory,
    token_file: gateway.tokenFile,
    worker_entry_path: gateway.workerEntryPath,
  })}\n`);

  runtime.onReady?.(gateway);

  if (runtime.waitForExit === false) {
    return 0;
  }

  return waitForGatewayShutdown(gateway, {
    platform,
    processObj: runtime.processObj ?? process,
    getStopError: () => stopError,
  });
}

function isMainEntrypoint() {
  const invokedPath = process.argv[1];
  if (!invokedPath) return false;
  try {
    return fs.realpathSync(invokedPath) === fs.realpathSync(fileURLToPath(import.meta.url));
  } catch {
    return path.resolve(invokedPath) === path.resolve(fileURLToPath(import.meta.url));
  }
}

if (isMainEntrypoint()) {
  process.exitCode = await runStandaloneGatewayCli();
}
