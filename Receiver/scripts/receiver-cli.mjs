#!/usr/bin/env node
// Unified cross-platform CLI entry for the npm-distributed Code Party Receiver.
// Exposes foreground console supervision (`up`), single-instance runner (`run`),
// standalone console (`ui`), and full instance lifecycle & configuration commands.
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { realpathSync, watch } from 'node:fs';
import { readFile, rm } from 'node:fs/promises';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { msg, normalizeLang, parseCliLangArgs, runWithLang } from '../common/locale.mjs';
import { extensionConfigVersion, loadExtensionDefinitions, saveExtensions } from '../common/extensions.mjs';
import { asNativeCandidate, discoverNativeExtensions, reconcileNativeExtensions } from '../common/native-extensions.mjs';
import { startConsoleHost } from '../ui/server.mjs';
import { probeConsole } from './console-handoff.mjs';
import {
  CREDENTIAL_ENV_NAME,
  RECEIVER_ROOT,
  discoverTargets,
  initializeInstanceConfig,
  inspectOptionalCapabilities,
  integrationByName,
  listIntegrations,
  parseTargetName,
  readConsoleConfig,
  readEnvFile,
  readInstanceLogs,
  readJsonSafe,
  resolveSharedPaths,
  runtimeFault,
  saveConsoleConfig,
  targetInstance,
  validateHubUrl,
  writePrivateFileAtomic,
} from './runtime-config.mjs';
import {
  createRuntimeController,
  createSupervisor,
  inspectLegacyService,
  inspectTargetStatus,
  runSingleInstanceForeground,
} from './runtime-control.mjs';
import { consolePort, defaultConsolePort } from './windows-console.mjs';
import { requestCliSession, webCliUsage } from '../common/cli-session.mjs';

const CLI_PATH = fileURLToPath(import.meta.url);

const VALUE_FLAGS = new Set([
  'root', 'port', 'hub-url', 'bin', 'lines', 'http', 'https', 'all', 'no-proxy', 'key',
  'session', 'dir', 'entry', 'title', 'artifact-id', 'parent-revision', 'client-message-id',
  'message-id', 'attachment-id', 'destination', 'preview-id',
]);

const BOOLEAN_FLAGS = new Set([
  'help', 'h', 'json', 'no-open', 'accept-experimental', 'no-start', 'disable', 'purge',
  'no-restart', 'follow', 'f', 'clear', 'token-stdin',
]);

export function parseCliArgs(argv) {
  const options = {};
  const flags = new Set();
  const positionals = [];
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === '--') {
      positionals.push(...argv.slice(i + 1));
      break;
    }
    if (arg === '-h' || arg === '--help') {
      flags.add('help');
      continue;
    }
    if (arg === '-f') {
      flags.add('follow');
      continue;
    }
    if (arg.startsWith('--')) {
      const eq = arg.indexOf('=');
      const rawName = eq >= 0 ? arg.slice(2, eq) : arg.slice(2);
      const inlineVal = eq >= 0 ? arg.slice(eq + 1) : null;
      if (VALUE_FLAGS.has(rawName)) {
        if (inlineVal !== null) {
          options[rawName] = inlineVal;
        } else if (i + 1 < argv.length) {
          options[rawName] = argv[++i];
        } else {
          throw runtimeFault('INVALID_ARGUMENT', `Missing value for --${rawName}`);
        }
        continue;
      }
      if (BOOLEAN_FLAGS.has(rawName) && inlineVal === null) {
        flags.add(rawName);
        continue;
      }
      throw runtimeFault('INVALID_ARGUMENT', `Unknown option: --${rawName}`);
    }
    positionals.push(arg);
  }
  return { options, flags, positionals };
}

async function readAllStdin() {
  if (process.stdin.isTTY) {
    process.stderr.write(msg('请输入内容后按 Ctrl+D（Windows 按 Ctrl+Z 回车）：\n', 'Enter value then EOF (Ctrl+D / Ctrl+Z):\n'));
  }
  return new Promise((resolve, reject) => {
    let text = '';
    process.stdin.setEncoding('utf8');
    process.stdin.on('data', chunk => { text += chunk; });
    process.stdin.on('end', () => resolve(text));
    process.stdin.on('error', reject);
  });
}

async function readJsonFromStdin(lang) {
  const raw = await readAllStdin();
  try {
    return JSON.parse(raw);
  } catch {
    throw runtimeFault('INVALID_ARGUMENT', msg('标准输入不是合法 JSON。', 'Stdin must contain valid JSON.', lang));
  }
}

function webCliError(code, message, exit = 6) {
  return { ok: false, code, message, exit };
}

/** Explicit, model-facing web-artifact commands. They only talk to the current
 * Receiver session endpoint and never read a Hub token from argv. */
async function handleWebCommand(rest, parsed, lang) {
  const sub = rest[0] ?? 'help';
  const asJson = parsed.flags.has('json');
  if (sub === 'help' || sub === '--help') {
    if (asJson) process.stdout.write(`${JSON.stringify({ ok: true, usage: webCliUsage() }, null, 2)}\n`);
    else process.stdout.write(`${webCliUsage()}\n`);
    return 0;
  }
  const sessionFile = parsed.options.session ?? process.env.HARNESSHUB_CLI_SESSION_FILE;
  const arg = name => parsed.options[name];
  const requireArgs = names => names.find(name => typeof arg(name) !== 'string' || !arg(name).trim());
  let action, args, missing;
  if (sub === 'publish') {
    missing = requireArgs(['dir', 'entry', 'title']);
    action = 'publish';
    args = { root: arg('dir'), entry: arg('entry'), title: arg('title'),
      ...(arg('artifact-id') ? { artifact_id: arg('artifact-id') } : {}),
      ...(arg('parent-revision') ? { parent_revision: arg('parent-revision') } : {}),
      ...(arg('client-message-id') ? { client_message_id: arg('client-message-id') } : {}) };
  } else if (sub === 'receive') {
    missing = requireArgs(['message-id', 'attachment-id']);
    action = 'receive';
    args = { message_id: arg('message-id'), attachment_id: arg('attachment-id'),
      ...(arg('destination') ? { destination: arg('destination') } : {}) };
  } else if (sub === 'draft') {
    const draft = rest[1];
    if (!['open', 'close'].includes(draft)) {
      process.stdout.write(`${JSON.stringify(webCliError('CLI_INVALID_ACTION', 'web draft 只支持 open 或 close。', 2))}\n`);
      return 2;
    }
    if (draft === 'open') {
      missing = requireArgs(['dir', 'entry', 'title']);
      action = 'draft.open';
      args = { root: arg('dir'), entry: arg('entry'), title: arg('title') };
    } else {
      missing = requireArgs(['preview-id']);
      action = 'draft.close';
      args = { preview_id: arg('preview-id') };
    }
  } else {
    process.stdout.write(`${JSON.stringify(webCliError('CLI_INVALID_ACTION', `未知 web 子命令：${sub}`, 2))}\n`);
    return 2;
  }
  if (!sessionFile) {
    process.stdout.write(`${JSON.stringify(webCliError('CLI_SESSION_NOT_FOUND', '缺少 --session 或 HARNESSHUB_CLI_SESSION_FILE。', 5))}\n`);
    return 5;
  }
  if (missing) {
    process.stdout.write(`${JSON.stringify(webCliError('CLI_INVALID_ARGUMENT', `缺少 --${missing}。`, 2))}\n`);
    return 2;
  }
  const response = await requestCliSession({ sessionFile, action, args, cwd: process.cwd() });
  process.stdout.write(`${JSON.stringify(response)}\n`);
  return response.ok ? 0 : (Number.isInteger(response.exit) ? response.exit : 6);
}

function helpText(lang = null) {
  return msg(
    `Code Party Receiver — 跨平台接收端总控 CLI

用法：
  codeparty-receiver up [--port <端口>] [--hub-url <URL>] [--no-open] [--root <目录>]
  codeparty-receiver run <目标> [--root <目录>]
  codeparty-receiver ui [--port <端口>] [--hub-url <URL>] [--no-open] [--root <目录>]
  codeparty-receiver list [--json]
  codeparty-receiver describe [--json]
  codeparty-receiver capabilities [--json]
  codeparty-receiver credential [show|set|clear] [--hub-url <URL>] [--no-restart]
  codeparty-receiver candidates <类型> [--json]
  codeparty-receiver resolve-program <类型> <路径或命令>
  codeparty-receiver all <status|start|stop|restart|enable|disable|logs|upgrade>
  codeparty-receiver <目标> <子命令> [参数...]
  codeparty-receiver program <参数...>
  codeparty-receiver web <help|publish|receive|draft> [参数...]

常用实例子命令（<目标> 格式：<类型>[@<实例名>]）：
  install | add [--hub-url <URL>] [--bin <路径>] [--accept-experimental] [--no-start] [--disable]
  uninstall [--purge]
  start | stop | restart | enable | disable | upgrade
  status [--json] | logs [--lines <N>] [--follow|-f]
  token [set|clear] | discover | secret [set <KEY>|clear <KEY>|status]
  proxy [show|set|clear] | env [show|set <版本>]
  settings [show|set <版本>] | extensions [show|set <版本>|set-shared <版本>|secret ...]
  follow [show|detect|set <版本>] | native-models | connection [show|set <版本>]
  browse-roots [show|set <版本>] | login [方式] | logout | login-status

通用参数：
  --root <目录>      隔离配置与数据目录（等同 HARNESSHUB_RECEIVER_HOME）
  --lang <值>        显示语言：auto | zh-CN | en
  --json             以 JSON 格式输出支持查询命令的结果
  --help, -h         显示本帮助说明
`,
    `Code Party Receiver — cross-platform Node runtime & control CLI

Usage:
  codeparty-receiver up [--port <port>] [--hub-url <url>] [--no-open] [--root <dir>]
  codeparty-receiver run <target> [--root <dir>]
  codeparty-receiver ui [--port <port>] [--hub-url <url>] [--no-open] [--root <dir>]
  codeparty-receiver list [--json]
  codeparty-receiver describe [--json]
  codeparty-receiver capabilities [--json]
  codeparty-receiver credential [show|set|clear] [--hub-url <url>] [--no-restart]
  codeparty-receiver candidates <integration> [--json]
  codeparty-receiver resolve-program <integration> <path-or-cmd>
  codeparty-receiver all <status|start|stop|restart|enable|disable|logs|upgrade>
  codeparty-receiver <target> <subcommand> [args...]
  codeparty-receiver program <args...>
  codeparty-receiver web <help|publish|receive|draft> [args...]

Target subcommands (<target> = <integration>[@<instance>]):
  install | add [--hub-url <url>] [--bin <path>] [--accept-experimental] [--no-start] [--disable]
  uninstall [--purge]
  start | stop | restart | enable | disable | upgrade
  status [--json] | logs [--lines <n>] [--follow|-f]
  token [set|clear] | discover | secret [set <KEY>|clear <KEY>|status]
  proxy [show|set|clear] | env [show|set <version>]
  settings [show|set <version>] | extensions [show|set <version>|set-shared <version>|secret ...]
  follow [show|detect|set <version>] | native-models | connection [show|set <version>]
  browse-roots [show|set <version>] | login [method] | logout | login-status

Global options:
  --root <dir>       Isolate state/config under directory (HARNESSHUB_RECEIVER_HOME)
  --lang <value>     Language: auto | zh-CN | en
  --json             Emit structured JSON where supported
  --help, -h         Show this help
`,
    lang,
  );
}

function formatStatusLine(st, lang) {
  const stateLabel = st.active === 'active'
    ? msg('运行中', 'running', lang)
    : st.active === 'failed'
      ? msg('异常退出', 'failed', lang)
      : msg('已停止', 'stopped', lang);
  const autoLabel = st.autostart ? msg('随总控自启', 'auto-start', lang) : msg('手动', 'manual', lang);
  const pidText = st.pid ? ` pid=${st.pid}` : '';
  const legacyText = st.legacyService
    ? msg(` [旧版服务:${st.legacyService.manager}/${st.legacyService.active}]`, ` [legacy:${st.legacyService.manager}/${st.legacyService.active}]`, lang)
    : st.externalManaged
      ? msg(` [外部托管:${st.managedBy ?? 'external'}/只读]`, ` [external:${st.managedBy ?? 'external'}/read-only]`, lang)
      : '';
  return `${st.target}\t${stateLabel}${pidText}\t${autoLabel}\tauth=${st.authMode}\thub=${st.hubUrl ?? '-'}${legacyText}`;
}

async function resolveConsoleStartupOptions(shared, parsed, lang, env) {
  const saved = await readConsoleConfig(shared);
  let port = saved.port ?? defaultConsolePort;
  let persistPort = undefined;
  if (parsed.options.port !== undefined) {
    const raw = String(parsed.options.port).trim();
    const numeric = Number(raw);
    if (numeric === 0) {
      port = 0;
    } else {
      const checked = consolePort(numeric, -1);
      if (checked < 1) {
        throw runtimeFault('INVALID_ARGUMENT', msg(`端口无效：${raw}`, `Invalid port: ${raw}`, lang));
      }
      port = checked;
      persistPort = checked;
    }
  } else if (env.UI_PORT?.trim()) {
    const numeric = Number(env.UI_PORT.trim());
    port = numeric === 0 ? 0 : consolePort(numeric, port);
  }

  let hubUrl = saved.hubUrl ?? null;
  let persistHub = undefined;
  if (parsed.options['hub-url'] !== undefined) {
    hubUrl = validateHubUrl(parsed.options['hub-url'], lang);
    persistHub = hubUrl;
  } else if (env.HUB_URL?.trim()) {
    hubUrl = validateHubUrl(env.HUB_URL, lang);
  }

  const persistLang = lang !== null ? lang : undefined;
  return {
    port,
    hubUrl,
    lang: lang ?? saved.lang ?? null,
    noOpen: parsed.flags.has('no-open') || Boolean(env.CI),
    persist: {
      ...(persistPort !== undefined ? { port: persistPort } : {}),
      ...(persistHub !== undefined ? { hubUrl: persistHub } : {}),
      ...(persistLang !== undefined ? { lang: persistLang } : {}),
    },
  };
}

async function handleConsoleCommand(mode, shared, parsed, lang, env) {
  const startup = await resolveConsoleStartupOptions(shared, parsed, lang, env);

  if (startup.port > 0) {
    const existing = await probeConsole(startup.port);
    if (existing === 'ours') {
      const url = `http://127.0.0.1:${startup.port}/`;
      if (mode === 'ui') {
        process.stdout.write(msg(
          `管理页已在运行：${url}\n`,
          `Management console is already running: ${url}\n`,
          startup.lang,
        ));
        return 0;
      }
      throw runtimeFault('PORT_IN_USE', msg(
        `端口 ${startup.port} 上已有 Code Party 管理页在运行（${url}）。请直接打开或使用 --port 指定其他端口。`,
        `A Code Party console is already running on port ${startup.port} (${url}). Open it directly or pass --port.`,
        startup.lang,
      ), 409);
    }
    if (existing === 'foreign') {
      throw runtimeFault('PORT_IN_USE', msg(
        `端口 ${startup.port} 已被其他程序占用，请通过 --port 指定其他端口。`,
        `Port ${startup.port} is already in use by another process; pass --port to choose another.`,
        startup.lang,
      ), 409);
    }
  }

  const supervisor = createSupervisor({ shared, mode, env, lang: startup.lang });
  const controller = createRuntimeController({ shared, env, supervisor });
  const controlToken = randomBytes(24).toString('hex');
  const activeEnv = {
    ...env,
    ...(shared.storageRoot ? { HARNESSHUB_RECEIVER_HOME: shared.storageRoot } : {}),
    ...(startup.hubUrl ? { HUB_URL: startup.hubUrl } : {}),
    ...(startup.lang ? { HARNESSHUB_LANG: startup.lang } : {}),
  };

  const host = await startConsoleHost({
    port: startup.port,
    hubUrl: startup.hubUrl,
    lang: startup.lang,
    env: activeEnv,
    noOpen: startup.noOpen,
    shared,
    supervisor,
    controller,
    controlToken,
  });

  if (Object.keys(startup.persist).length) {
    await saveConsoleConfig(shared, startup.persist);
  }

  await writePrivateFileAtomic(shared.controlFile, `${JSON.stringify({
    pid: process.pid,
    mode,
    port: host.port,
    url: host.url,
    controlToken,
    startedAt: new Date().toISOString(),
  }, null, 2)}\n`, 0o600);

  let report = [];
  if (mode === 'up') {
    report = await supervisor.startAllEnabled();
    for (const item of report) {
      if (item.action === 'started') {
        process.stdout.write(msg(`已启动实例：${item.target}\n`, `Started instance: ${item.target}\n`, startup.lang));
      } else if (item.reason === 'legacy-active') {
        process.stderr.write(`${item.hint}\n`);
      } else if (item.reason === 'externally-locked') {
        process.stderr.write(msg(
          `跳过实例 ${item.target}：已由外部进程（PID ${item.pid}，模式 ${item.mode}）运行中，未抢占。\n`,
          `Skipped ${item.target}: already running externally (PID ${item.pid}, mode ${item.mode}).\n`,
          startup.lang,
        ));
      } else if (item.action === 'failed') {
        process.stderr.write(msg(
          `启动实例 ${item.target} 失败：${item.message}\n`,
          `Failed to start ${item.target}: ${item.message}\n`,
          startup.lang,
        ));
      }
    }
    if (!report.length) {
      process.stdout.write(msg(
        '当前没有启用的接收端实例；可在管理页点击“添加接收端”或通过 CLI 安装实例。\n',
        'No enabled receiver instances found yet; add one from the console or CLI.\n',
        startup.lang,
      ));
    }
    const caps = await inspectOptionalCapabilities({ env, platform: shared.platform, lang: startup.lang });
    if (!caps.browserPreview.available) {
      process.stderr.write(msg(
        `[可选能力] 浏览器预览不可用：${caps.browserPreview.hint}\n`,
        `[Optional capability] browser preview unavailable: ${caps.browserPreview.hint}\n`,
        startup.lang,
      ));
    }
    if (shared.platform === 'linux' && !caps.claudeCode.available) {
      process.stderr.write(msg(
        `[可选能力] Claude Code 不可用：${caps.claudeCode.hint}\n`,
        `[Optional capability] Claude Code unavailable: ${caps.claudeCode.hint}\n`,
        startup.lang,
      ));
    }
  }

  let shuttingDown = false;
  const shutdown = () => {
    if (shuttingDown) return;
    shuttingDown = true;
    void (async () => {
      await supervisor.shutdown().catch(() => {});
      await host.close().catch(() => {});
      const lock = await readJsonSafe(shared.controlFile, null);
      if (lock?.pid === process.pid) await rm(shared.controlFile, { force: true }).catch(() => {});
      process.exit(0);
    })();
  };
  process.once('SIGINT', shutdown);
  process.once('SIGTERM', shutdown);

  // Keep process open until SIGINT/SIGTERM closes host and supervisor.
  await new Promise(resolve => {
    host.server.once('close', resolve);
  });
  return 0;
}

async function handleLogs(ctrl, target, parsed) {
  const lines = Number(parsed.options.lines ?? 200) || 200;
  const text = await ctrl.logs(target, { lines });
  if (parsed.flags.has('json')) {
    const entries = text.split(/\r?\n/).filter(Boolean).map(line => {
      try { return JSON.parse(line); } catch { return { message: line }; }
    });
    process.stdout.write(`${JSON.stringify(entries, null, 2)}\n`);
  } else if (text) {
    process.stdout.write(`${text}\n`);
  }
  if (!parsed.flags.has('follow')) return 0;

  const instance = targetInstance(ctrl.shared, target, { allowUnsupported: true });
  let offset = (await readFile(instance.logFile, 'utf8').catch(() => '')).length;
  let stopped = false;
  const stopFollow = () => { stopped = true; };
  process.once('SIGINT', stopFollow);
  process.once('SIGTERM', stopFollow);

  const poll = async () => {
    const content = await readFile(instance.logFile, 'utf8').catch(() => '');
    if (content.length < offset) offset = 0; // log rotated
    if (content.length > offset) {
      const slice = content.slice(offset);
      offset = content.length;
      process.stdout.write(slice.endsWith('\n') ? slice : `${slice}\n`);
    }
  };
  let watcher = null;
  try {
    watcher = watch(path.dirname(instance.logFile), () => { void poll(); });
  } catch { /* fallback to polling below */ }
  while (!stopped) {
    await delay(500);
    await poll();
  }
  watcher?.close();
  process.off('SIGINT', stopFollow);
  process.off('SIGTERM', stopFollow);
  return 0;
}

async function handleTargetCommand(ctrl, rawTarget, action, args, parsed, lang) {
  const target = parseTargetName(rawTarget, { platform: ctrl.shared.platform, allowUnsupported: action === 'uninstall' || action === 'status' || action === 'logs' || action === 'stop' }).target;
  const asJson = parsed.flags.has('json');

  switch (action) {
    case 'install':
    case 'add': {
      let token = null;
      if (parsed.flags.has('token-stdin') || !process.stdin.isTTY) {
        const raw = await readAllStdin();
        if (raw.trim()) token = raw.trim();
      }
      const res = await ctrl.install(target, {
        hubUrl: parsed.options['hub-url'] ?? null,
        bin: parsed.options.bin ?? null,
        token,
        acceptExperimental: parsed.flags.has('accept-experimental'),
        enable: !parsed.flags.has('disable'),
        startNow: !parsed.flags.has('no-start'),
        lang,
      });
      if (asJson) {
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
      } else {
        process.stdout.write(msg(
          `已配置实例 ${res.target}（Hub：${res.hubUrl}，可执行文件：${res.executable ?? '默认'}）。${res.started ? '已通知总控启动。' : res.enabled ? '已设为随 codeparty-receiver up 自动启动；请运行 codeparty-receiver up 或 codeparty-receiver run ' + res.target + '。' : ''}\n`,
          `Configured ${res.target} (Hub: ${res.hubUrl}, executable: ${res.executable ?? 'default'}). ${res.started ? 'Started by running console.' : res.enabled ? 'Enabled for codeparty-receiver up; run codeparty-receiver up or codeparty-receiver run ' + res.target + '.' : ''}\n`,
          lang,
        ));
      }
      return 0;
    }

    case 'uninstall': {
      const res = await ctrl.uninstall(target, { purge: parsed.flags.has('purge'), lang });
      if (asJson) process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
      else process.stdout.write(msg(`已卸载 ${res.target}${res.purged ? '（并清理配置与数据目录）' : ''}。\n`, `Uninstalled ${res.target}${res.purged ? ' (purged config & data)' : ''}.\n`, lang));
      return 0;
    }

    case 'start': {
      const res = await ctrl.start(target, { lang });
      if (asJson) process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
      else process.stdout.write(msg(`已启动 ${target}（pid=${res.pid ?? '-'}）。\n`, `Started ${target} (pid=${res.pid ?? '-'}).\n`, lang));
      return 0;
    }

    case 'stop': {
      const res = await ctrl.stop(target, { lang });
      if (asJson) process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
      else process.stdout.write(res?.alreadyStopped || res?.stopped === false
        ? msg(`${target} 未在运行（已处于停止状态）。\n`, `${target} is already stopped.\n`, lang)
        : msg(`已停止 ${target}。\n`, `Stopped ${target}.\n`, lang));
      return 0;
    }

    case 'restart': {
      const res = await ctrl.restart(target, { lang });
      if (asJson) process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
      else process.stdout.write(msg(`已重启 ${target}（pid=${res.pid ?? '-'}）。\n`, `Restarted ${target} (pid=${res.pid ?? '-'}).\n`, lang));
      return 0;
    }

    case 'enable':
    case 'disable': {
      const enable = action === 'enable';
      const res = await ctrl.setAutostart(target, enable, { lang });
      if (asJson) process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
      else process.stdout.write(msg(
        enable ? `${target} 已开启随总控自动启动。\n` : `${target} 已关闭自动启动。\n`,
        enable ? `Enabled auto-start under up for ${target}.\n` : `Disabled auto-start under up for ${target}.\n`,
        lang,
      ));
      return 0;
    }

    case 'upgrade': {
      const inst = targetInstance(ctrl.shared, target);
      const { config } = await initializeInstanceConfig(ctrl.shared, inst, {
        hubUrl: parsed.options['hub-url'] ?? null,
        bin: parsed.options.bin ?? null,
        env: ctrl.env,
        lang,
      });
      if (asJson) process.stdout.write(`${JSON.stringify({ ok: true, target, executable: config[inst.integration.section]?.executable ?? null }, null, 2)}\n`);
      else process.stdout.write(msg(`已刷新并升级配置：${target}\n`, `Upgraded configuration for ${target}\n`, lang));
      return 0;
    }

    case 'status': {
      const st = await ctrl.status(target, { lang });
      if (asJson) {
        process.stdout.write(`${JSON.stringify(st, null, 2)}\n`);
      } else {
        process.stdout.write(`${formatStatusLine(st, lang)}\n`);
        const hint = st.managementHint || st.legacyService?.hint;
        if (hint) process.stderr.write(`${hint}\n`);
      }
      return st.active === 'active' ? 0 : st.active === 'failed' ? 1 : 0;
    }

    case 'logs':
      return handleLogs(ctrl, target, parsed);

    case 'token': {
      const sub = args[0] || 'set';
      if (sub === 'clear') {
        await ctrl.discover(target, { lang });
        process.stdout.write(msg(`已清除 ${target} 的独立 Token，改用接收端凭据发现模式。\n`, `Cleared token for ${target}; switched to discovery credential.\n`, lang));
        return 0;
      }
      const raw = await readAllStdin();
      const res = await ctrl.setToken(target, raw, { lang });
      process.stdout.write(msg(`已保存 ${target} 的访问 Token（作用域：${res.hubUrl}）。\n`, `Saved access token for ${target} (scope: ${res.hubUrl}).\n`, lang));
      return 0;
    }

    case 'discover': {
      await ctrl.discover(target, { lang });
      process.stdout.write(msg(`已将 ${target} 切换为发现模式（使用共享接收端凭据）。\n`, `Switched ${target} to discovery mode.\n`, lang));
      return 0;
    }

    case 'secret': {
      const [subOrKey, maybeKey] = args;
      if (subOrKey === 'status') {
        const res = await ctrl.secretStatus(target);
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      if (subOrKey === 'clear') {
        if (!maybeKey) throw runtimeFault('INVALID_ARGUMENT', 'Usage: secret clear <KEY>');
        await ctrl.setSecret(target, maybeKey, '', { lang });
        process.stdout.write(msg(`已清除 ${target} 的 ${maybeKey}。\n`, `Cleared ${maybeKey} for ${target}.\n`, lang));
        return 0;
      }
      const key = subOrKey === 'set' ? maybeKey : subOrKey;
      if (!key) throw runtimeFault('INVALID_ARGUMENT', 'Usage: secret [set|clear] <KEY>');
      const raw = await readAllStdin();
      await ctrl.setSecret(target, key, raw, { lang });
      process.stdout.write(msg(`已保存 ${target} 的 ${key}。\n`, `Saved ${key} for ${target}.\n`, lang));
      return 0;
    }

    case 'proxy': {
      const sub = args[0] || 'show';
      if (sub === 'show') {
        const res = await ctrl.showProxy(target);
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      if (sub === 'clear') {
        const res = await ctrl.setProxy(target, { clear: true }, { lang });
        process.stdout.write(asJson ? `${JSON.stringify(res, null, 2)}\n` : msg(`已清除 ${target} 的代理设置。\n`, `Cleared proxy for ${target}.\n`, lang));
        return 0;
      }
      if (sub === 'set') {
        const hasFlags = parsed.options.http || parsed.options.https || parsed.options.all || parsed.options['no-proxy'];
        const input = hasFlags
          ? {
            http: parsed.options.http,
            https: parsed.options.https,
            all: parsed.options.all,
            noProxy: parsed.options['no-proxy'],
          }
          : await readJsonFromStdin(lang);
        const res = await ctrl.setProxy(target, input, { lang });
        process.stdout.write(asJson ? `${JSON.stringify(res, null, 2)}\n` : msg(`已保存 ${target} 的代理设置。\n`, `Saved proxy for ${target}.\n`, lang));
        return 0;
      }
      throw runtimeFault('INVALID_ARGUMENT', `Unknown proxy action: ${sub}`);
    }

    case 'env': {
      const sub = args[0] || 'show';
      if (sub === 'show') {
        const res = await ctrl.showCustomEnv(target);
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      if (sub === 'set') {
        const expectedVersion = args[1];
        if (!expectedVersion) throw runtimeFault('INVALID_ARGUMENT', 'Usage: env set <expectedVersion>');
        const input = await readJsonFromStdin(lang);
        const res = await ctrl.setCustomEnv(target, expectedVersion, input, { lang });
        process.stdout.write(asJson ? `${JSON.stringify(res, null, 2)}\n` : msg('自定义环境变量已保存。\n', 'Custom environment variables saved.\n', lang));
        return 0;
      }
      throw runtimeFault('INVALID_ARGUMENT', `Unknown env action: ${sub}`);
    }

    case 'settings': {
      const sub = args[0] || 'show';
      if (sub === 'show') {
        const res = await ctrl.showSettings(target);
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      if (sub === 'set') {
        const expectedVersion = args[1];
        if (!expectedVersion) throw runtimeFault('INVALID_ARGUMENT', 'Usage: settings set <expectedVersion>');
        const input = await readJsonFromStdin(lang);
        const res = await ctrl.setSettings(target, expectedVersion, input);
        process.stdout.write(asJson ? `${JSON.stringify(res, null, 2)}\n` : msg('模型设置已保存。\n', 'Model settings saved.\n', lang));
        return 0;
      }
      throw runtimeFault('INVALID_ARGUMENT', `Unknown settings action: ${sub}`);
    }

    case 'extensions': {
      const sub = args[0] || 'show';
      if (sub === 'show') {
        const res = await ctrl.showExtensions(target);
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      if (sub === 'set') {
        const expectedVersion = args[1];
        if (!expectedVersion) throw runtimeFault('INVALID_ARGUMENT', 'Usage: extensions set <expectedVersion>');
        const input = await readJsonFromStdin(lang);
        const res = await ctrl.setExtensions(target, expectedVersion, input);
        process.stdout.write(asJson ? `${JSON.stringify(res, null, 2)}\n` : msg('扩展配置已保存。\n', 'Extensions saved.\n', lang));
        return 0;
      }
      if (sub === 'discover') {
        const instance = targetInstance(ctrl.shared, target);
        const config = JSON.parse(await readFile(instance.configFile, 'utf8'));
        const res = await discoverNativeExtensions({ config, executable: config.codex?.executable ?? null,
          workspace: typeof instance.workspace === 'string' ? instance.workspace : null });
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      if (sub === 'import') {
        const instance = targetInstance(ctrl.shared, target);
        const input = await readJsonFromStdin(lang);
        const ids = Array.isArray(input) ? input : input?.ids;
        if (!Array.isArray(ids) || ids.length === 0 || ids.length > 128 || ids.some(item => typeof item !== 'string')) {
          throw runtimeFault('INVALID_ARGUMENT', 'Usage: extensions import < { ids, remove_missing?, expectedVersion? }');
        }
        const config = JSON.parse(await readFile(instance.configFile, 'utf8'));
        const discovered = await discoverNativeExtensions({ config, executable: config.codex?.executable ?? null,
          workspace: typeof instance.workspace === 'string' ? instance.workspace : null });
        const loaded = [];
        const skipped = [...discovered.skipped];
        for (const item of discovered.definitions) {
          try { loaded.push(asNativeCandidate((await loadExtensionDefinitions([item]))[0], discovered.origin)); }
          catch (error) { skipped.push({ kind: item.kind, name: item.display_name, extension_id: item.extension_id,
            reason: error?.code ?? 'unavailable' }); }
        }
        const protectedIds = skipped.map(item => item.extension_id).filter(Boolean);
        const { definitions, result } = reconcileNativeExtensions(config.extensions ?? [], loaded, { ids,
          removeMissing: input?.remove_missing === true, complete: discovered.complete, protectedIds, origin: discovered.origin });
        const expectedVersion = input?.expectedVersion ?? extensionConfigVersion(config.extensions ?? []);
        const saved = await saveExtensions(instance.configFile, definitions, expectedVersion);
        process.stdout.write(`${JSON.stringify({ ok: true, target, ...result, skipped, pending: true,
          definitions: saved.map(item => item.extension_id) })}\n`);
        return 0;
      }
      if (sub === 'set-shared') {
        const expectedVersion = args[1];
        if (!expectedVersion) throw runtimeFault('INVALID_ARGUMENT', 'Usage: extensions set-shared <expectedVersion>');
        const input = await readJsonFromStdin(lang);
        const res = await ctrl.setSharedBindings(target, expectedVersion, input);
        process.stdout.write(asJson ? `${JSON.stringify(res, null, 2)}\n` : msg('共享 MCP 绑定已保存。\n', 'Shared MCP bindings saved.\n', lang));
        return 0;
      }
      if (sub === 'secret') {
        const [, op, name] = args;
        if (!name || !['set', 'clear'].includes(op)) throw runtimeFault('INVALID_ARGUMENT', 'Usage: extensions secret set|clear <NAME>');
        const val = op === 'clear' ? '' : await readAllStdin();
        await ctrl.setExtensionSecret(target, name, val, { lang });
        process.stdout.write(msg(`扩展密钥 ${name} 已更新。\n`, `Updated extension secret ${name}.\n`, lang));
        return 0;
      }
      throw runtimeFault('INVALID_ARGUMENT', `Unknown extensions action: ${sub}`);
    }

    case 'follow': {
      const sub = args[0] || 'show';
      if (sub === 'show') {
        const res = await ctrl.followShow(target);
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      if (sub === 'detect') {
        const res = await ctrl.followDetect(target, { lang });
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      if (sub === 'set') {
        const expectedVersion = args[1];
        if (!expectedVersion) throw runtimeFault('INVALID_ARGUMENT', 'Usage: follow set <expectedVersion>');
        const input = await readJsonFromStdin(lang);
        const res = await ctrl.followSet(target, expectedVersion, input);
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      throw runtimeFault('INVALID_ARGUMENT', `Unknown follow action: ${sub}`);
    }

    case 'native-models': {
      const res = await ctrl.nativeModels(target, { lang });
      process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
      return 0;
    }

    case 'connection': {
      const sub = args[0] || 'show';
      if (sub === 'show') {
        const st = await ctrl.status(target, { lang });
        process.stdout.write(`${JSON.stringify(st.connection, null, 2)}\n`);
        return 0;
      }
      if (sub === 'set') {
        const expectedVersion = args[1];
        if (!expectedVersion) throw runtimeFault('INVALID_ARGUMENT', 'Usage: connection set <expectedVersion>');
        const input = await readJsonFromStdin(lang);
        const res = await ctrl.connectionSet(target, expectedVersion, input, { lang });
        process.stdout.write(asJson ? `${JSON.stringify(res, null, 2)}\n` : msg('连接配置已保存。\n', 'Connection settings saved.\n', lang));
        return 0;
      }
      throw runtimeFault('INVALID_ARGUMENT', `Unknown connection action: ${sub}`);
    }

    case 'browse-roots': {
      const sub = args[0] || 'show';
      if (sub === 'show') {
        const res = await ctrl.browseRootsShow(target);
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      if (sub === 'set') {
        const expectedVersion = args[1];
        if (!expectedVersion) throw runtimeFault('INVALID_ARGUMENT', 'Usage: browse-roots set <expectedVersion>');
        const input = await readJsonFromStdin(lang);
        const res = await ctrl.browseRootsSet(target, expectedVersion, input);
        process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        return 0;
      }
      throw runtimeFault('INVALID_ARGUMENT', `Unknown browse-roots action: ${sub}`);
    }

    case 'login': {
      const method = args[0] || null;
      const inheritStdio = process.stdin.isTTY && method !== 'api_key';
      const stdinText = inheritStdio ? '' : await readAllStdin();
      const res = await ctrl.login(target, method, { stdinText, inheritStdio, lang });
      if (res.output) process.stdout.write(`${res.output}\n`);
      return 0;
    }

    case 'logout': {
      await ctrl.logout(target, { lang });
      process.stdout.write(msg(`已退出 ${target} 的本机登录状态。\n`, `Signed out ${target}.\n`, lang));
      return 0;
    }

    case 'login-status': {
      const res = await ctrl.loginStatus(target, { lang });
      if (asJson) process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
      else process.stdout.write(`${res.label}\n`);
      return res.state === 'signed_in' ? 0 : 1;
    }

    default:
      throw runtimeFault('INVALID_ARGUMENT', msg(`未知实例子命令：${action}`, `Unknown target subcommand: ${action}`, lang));
  }
}

async function main() {
  const parsedLang = parseCliLangArgs(process.argv.slice(2), process.env);
  if (parsedLang.invalid !== null) {
    process.stderr.write(msg(
      `--lang 参数无效：${parsedLang.invalid}（支持 auto、zh-CN、en）。\n`,
      `Invalid --lang value: ${parsedLang.invalid} (supported: auto, zh-CN, en).\n`,
    ));
    return 2;
  }

  return await runWithLang(parsedLang.lang, async () => {
    const lang = parsedLang.lang;
    const parsed = parseCliArgs(parsedLang.args);
    const [cmd, ...rest] = parsed.positionals;

    if (parsed.flags.has('help') || !cmd || cmd === 'help') {
      process.stdout.write(helpText(lang));
      return 0;
    }

    if (cmd === 'web') return await handleWebCommand(rest, parsed, lang);

    const shared = resolveSharedPaths(process.env, { root: parsed.options.root ?? null });
    const ctrl = createRuntimeController({ shared, env: process.env });

    if (cmd === 'up' || cmd === 'ui') {
      return handleConsoleCommand(cmd, shared, parsed, lang, process.env);
    }

    if (cmd === 'run') {
      const target = rest[0];
      if (!target) throw runtimeFault('INVALID_ARGUMENT', msg('用法：codeparty-receiver run <目标>', 'Usage: codeparty-receiver run <target>', lang));
      return await runSingleInstanceForeground(shared, target, { env: process.env, lang });
    }

    if (cmd === 'list') {
      const targets = await discoverTargets(shared, { allPlatforms: true });
      const items = await Promise.all(targets.map(item => inspectTargetStatus(shared, item, { env: process.env, lang })));
      if (parsed.flags.has('json')) {
        process.stdout.write(`${JSON.stringify(items, null, 2)}\n`);
      } else if (!items.length) {
        process.stdout.write(msg('当前没有已配置的接收端实例。\n', 'No receiver instances configured.\n', lang));
      } else {
        for (const item of items) process.stdout.write(`${formatStatusLine(item, lang)}\n`);
      }
      return 0;
    }

    if (cmd === 'capabilities') {
      const caps = await ctrl.capabilities({ lang });
      if (parsed.flags.has('json')) {
        process.stdout.write(`${JSON.stringify(caps, null, 2)}\n`);
      } else {
        const bp = caps.browserPreview;
        const cc = caps.claudeCode;
        process.stdout.write(`browser-preview\t${bp.available ? 'available' : 'unavailable'}\t${bp.version ?? '-'}\t${bp.hint ?? ''}\n`);
        process.stdout.write(`claude-code\t${cc.available ? 'available' : 'unavailable'}\t${cc.sdkVersion ?? '-'}\t${cc.hint ?? cc.mode}\n`);
      }
      return 0;
    }

    if (cmd === 'describe') {
      const desc = await ctrl.describe({ lang });
      if (parsed.flags.has('json')) {
        process.stdout.write(`${JSON.stringify(desc, null, 2)}\n`);
      } else {
        process.stdout.write(`manager\t${desc.manager}\n`);
        process.stdout.write(`platform\t${desc.platform}\n`);
        process.stdout.write(`credential_saved\t${desc.credentialSaved ? 'yes' : 'no'}\n`);
        if (desc.capabilities) {
          const { browserPreview: bp, claudeCode: cc } = desc.capabilities;
          process.stdout.write(`capability\tbrowser-preview\t${bp.available ? 'available' : 'unavailable'}\t${bp.version ?? '-'}\t${bp.reason ?? ''}\n`);
          process.stdout.write(`capability\tclaude-code\t${cc.available ? 'available' : 'unavailable'}\t${cc.sdkVersion ?? '-'}\t${cc.reason ?? ''}\n`);
        }
        for (const intg of desc.integrations) {
          process.stdout.write(`integration\t${intg.name}\t${intg.service}\t${intg.dirname}\t${intg.description}\n`);
        }
        for (const t of desc.targets) {
          process.stdout.write(`target\t${t.target}\t${t.serviceName}\t${t.configFile}\t${t.dataDir}\n`);
        }
      }
      return 0;
    }

    if (cmd === 'credential') {
      const sub = rest[0] || 'show';
      if (sub === 'show') {
        const res = await ctrl.showCredential();
        if (parsed.flags.has('json')) process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        else process.stdout.write(res.saved
          ? msg(`已保存接收端凭据（作用域：${res.hubUrl ?? '全局'}）。\n`, `Saved receiver credential (scope: ${res.hubUrl ?? 'unscoped'}).\n`, lang)
          : msg('尚未保存接收端凭据。\n', 'No receiver credential saved.\n', lang));
        return 0;
      }
      if (sub === 'clear') {
        await ctrl.clearCredential();
        process.stdout.write(msg('已清除接收端凭据。\n', 'Cleared receiver credential.\n', lang));
        return 0;
      }
      if (sub === 'set') {
        const raw = await readAllStdin();
        const res = await ctrl.setCredential(raw, {
          hubUrl: parsed.options['hub-url'] ?? null,
          noRestart: parsed.flags.has('no-restart'),
          lang,
        });
        if (parsed.flags.has('json')) process.stdout.write(`${JSON.stringify(res, null, 2)}\n`);
        else process.stdout.write(msg(`已保存接收端凭据（Hub：${res.hubUrl}）。\n`, `Saved receiver credential (Hub: ${res.hubUrl}).\n`, lang));
        return 0;
      }
      throw runtimeFault('INVALID_ARGUMENT', `Unknown credential action: ${sub}`);
    }

    if (cmd === 'candidates') {
      const integrationName = rest[0];
      if (!integrationName) throw runtimeFault('INVALID_ARGUMENT', 'Usage: candidates <integration>');
      const list = await ctrl.candidates(integrationName, { lang });
      if (parsed.flags.has('json')) process.stdout.write(`${JSON.stringify(list, null, 2)}\n`);
      else for (const item of list) process.stdout.write(`${item.path}\t${item.label}\n`);
      return 0;
    }

    if (cmd === 'resolve-program') {
      const [integrationName, candidate] = rest;
      if (!integrationName || !candidate) throw runtimeFault('INVALID_ARGUMENT', 'Usage: resolve-program <integration> <path-or-cmd>');
      const resolved = await ctrl.resolveProgram(integrationName, candidate, { lang });
      process.stdout.write(`${resolved}\n`);
      return 0;
    }

    if (cmd === 'all') {
      const sub = rest[0] || 'status';
      const targets = await discoverTargets(shared);
      for (const item of targets) {
        const code = await handleTargetCommand(ctrl, item.target, sub, rest.slice(1), parsed, lang).catch(err => {
          process.stderr.write(`${item.target}: ${err.message}\n`);
          return 1;
        });
        if (code !== 0 && sub !== 'status') return code;
      }
      return 0;
    }

    if (cmd === 'program') {
      const updatesCli = path.join(RECEIVER_ROOT, 'scripts', 'harness-updates-cli.mjs');
      const forwardArgs = [...rest];
      if (lang) forwardArgs.unshift('--lang', lang);
      const child = spawn(process.execPath, [updatesCli, ...forwardArgs], {
        cwd: RECEIVER_ROOT,
        env: { ...process.env, ...(shared.storageRoot ? { HARNESSHUB_RECEIVER_HOME: shared.storageRoot } : {}) },
        stdio: 'inherit',
        windowsHide: true,
      });
      return new Promise(resolve => child.on('close', code => resolve(code ?? 1)));
    }

    // Target-specific command: `<target> <action> [args...]`
    const action = rest[0];
    if (!action) {
      throw runtimeFault('INVALID_ARGUMENT', msg(
        `请指定对 ${cmd} 执行的子命令（如 install、status、logs；加 --help 查看全部）。`,
        `Missing subcommand for ${cmd} (try install, status, logs, or --help).`,
        lang,
      ));
    }
    return await handleTargetCommand(ctrl, cmd, action, rest.slice(1), parsed, lang);
  });
}

function resolveEntryRealpath(target) {
  try {
    return realpathSync(target);
  } catch {
    return path.resolve(target);
  }
}

if (process.argv[1] && resolveEntryRealpath(process.argv[1]) === resolveEntryRealpath(CLI_PATH)) {
  try {
    const code = await main();
    if (typeof code === 'number' && code !== 0) process.exitCode = code;
  } catch (error) {
    const msgText = error?.message || String(error);
    process.stderr.write(`${msgText}\n`);
    process.exitCode = error?.code === 'INVALID_ARGUMENT' ? 2
      : error?.code === 'AUTH_MISSING' ? 3
        : error?.code === 'INSTANCE_LOCKED' || error?.code === 'LEGACY_SERVICE_ACTIVE' ? 4
          : error?.code === 'CONFIG_INVALID' ? 5
            : 1;
  }
}
