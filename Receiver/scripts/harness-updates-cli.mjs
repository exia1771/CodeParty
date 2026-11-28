#!/usr/bin/env node
// JSON-only local maintenance surface for Harness program installations.
//
// The Connector and service.sh should call this instead of importing private Connector state.
// It deliberately has no interactive output: every command writes one JSON object to stdout.
//
// Examples:
//   node scripts/harness-updates-cli.mjs list --entries '[{"harness":"codex","executable":"/path"}]'
//   node scripts/harness-updates-cli.mjs check --install hi_...
//   node scripts/harness-updates-cli.mjs request --install hi_... --to 1.2.3 --wait
//   node scripts/harness-updates-cli.mjs status --request-id <uuid>
//   node scripts/harness-updates-cli.mjs maintenance --install hi_... --active --reason update
//   node scripts/harness-updates-cli.mjs allow-execute --on

import { HarnessUpdateManager, compareVersions } from '../common/harness-updates.mjs';
import { msg, parseCliLangArgs, runWithLang } from '../common/locale.mjs';
import { allProgramIntegrationNames, listProgramProviders } from '../common/program-providers.mjs';

const BOOLEAN = new Set([
  'busy', 'wait', 'execute', 'dry-run', 'resume', 'active', 'clear', 'on', 'off', 'check', 'json', 'help', 'all', 'service-stopped', 'once',
]);

function parseArgs(argv) {
  const values = new Map();
  const lists = new Map();
  const booleans = new Set();
  const extras = [];
  for (let index = 0; index < argv.length; index++) {
    const item = argv[index];
    if (!item.startsWith('--')) { extras.push(item); continue; }
    const name = item.slice(2);
    const next = argv[index + 1];
    if (BOOLEAN.has(name) || next === undefined || next.startsWith('--')) {
      booleans.add(name);
      continue;
    }
    index++;
    if (name === 'entry') {
      lists.set(name, [...(lists.get(name) ?? []), next]);
    } else {
      values.set(name, next);
    }
  }
  return { values, lists, booleans, extras };
}

function parseEntries(parsed) {
  const entries = [];
  const raw = parsed.values.get('entries');
  if (raw) {
    let value;
    try {
      value = JSON.parse(raw);
    } catch {
      throw Object.assign(new Error(msg('--entries 不是合法 JSON。', '--entries must be valid JSON.')), { code: 'INVALID_ARGUMENT', status: 400 });
    }
    if (!Array.isArray(value)) throw Object.assign(new Error(msg('--entries 必须是数组。', '--entries must be a JSON array.')), { code: 'INVALID_ARGUMENT', status: 400 });
    entries.push(...value);
  }
  for (const item of parsed.lists.get('entry') ?? []) {
    const separator = item.indexOf(':');
    if (separator <= 0 || separator === item.length - 1) {
      throw Object.assign(new Error(msg('--entry 必须是 harness:绝对路径。', '--entry must use harness:<absolute_path>.')), { code: 'INVALID_ARGUMENT', status: 400 });
    }
    entries.push({ harness: item.slice(0, separator), executable: item.slice(separator + 1) });
  }
  return entries;
}

function runningFrom(parsed) {
  const instances = Number.parseInt(parsed.values.get('instances') ?? '', 10);
  const busy = parsed.booleans.has('busy') || (Number.isSafeInteger(instances) && instances > 0);
  return {
    instances: Number.isSafeInteger(instances) && instances > 0 ? instances : busy ? 1 : 0,
    busy,
    version: parsed.values.get('running-version') ?? null,
    receiverInstanceId: parsed.values.get('receiver-instance') ?? null,
  };
}

function required(parsed, name) {
  const value = parsed.values.get(name);
  if (!value) throw Object.assign(new Error(msg(`缺少 --${name}。`, `Missing --${name}.`)), { code: 'INVALID_ARGUMENT', status: 400 });
  return value;
}

function write(value) {
  process.stdout.write(`${JSON.stringify(value, null, 2)}\n`);
}

function fixedDownloadOptions(parsed, values, flags) {
  if (parsed.extras.length || parsed.lists.size || [...parsed.values.keys()].some(key => !values.includes(key)) ||
      [...parsed.booleans].some(key => !flags.includes(key)))
    throw Object.assign(new Error(msg(
      '下载只接受已实现 Receiver、固定来源及单次确认参数。',
      'Download only accepts implemented Receiver integrations, fixed sources, and explicit execution flags.',
    )), { code: 'INVALID_ARGUMENT', status: 400 });
}

function help() {
  return {
    ok: true,
    commands: [
      'downloads [--integration <integration>] | [--all]',
      'download --integration <integration> --source <source_id> --execute',
      'list --entries <json> | --entry <harness:path> [--check]',
      'inspect --harness <kind> --executable <path> [--candidate <version>] [--check]',
      'check --install <install_id> | --harness <kind> --executable <path> | --all --entries <json>',
      'request --install <install_id> --to <version> [--expected <version>] [--request-id <id>] [--execute|--dry-run] [--wait]',
      'maintain --all --entries <json> [--to <version>] [--wait] [--execute|--dry-run]',
      'status --job <job_id> | --request-id <request_id>',
      'cancel --job <job_id>',
      'wait --job <job_id>',
      'maintenance --install <install_id> --active|--clear [--reason <text>]',
      'maintenance-state --install <install_id>',
      'allow-execute --on|--off',
      'list-jobs',
      'reconcile [--resume]',
      msg('worker [--once]   # 接管未完成 job；默认只处理一次', 'worker [--once]   # Resume unfinished jobs; runs once by default'),
      'state-dir',
      msg('[全局参数] [--lang auto|zh-CN|en]', '[global flag] [--lang auto|zh-CN|en]'),
    ],
  };
}

async function main(parsedLang) {
  if (parsedLang.invalid !== null) {
    throw Object.assign(new Error(msg(
      `--lang 参数无效：${parsedLang.invalid}（支持 auto、zh-CN、en）。`,
      `Invalid --lang value: ${parsedLang.invalid} (supported: auto, zh-CN, en).`,
    )), { code: 'INVALID_ARGUMENT', status: 400 });
  }
  const argv = parsedLang.args;
  const command = argv[0] ?? 'help';
  const parsed = parseArgs(argv.slice(1));
  if (command === 'help' || parsed.booleans.has('help')) return help();

  const manager = new HarnessUpdateManager({
    stateDir: parsed.values.get('state-dir') ?? process.env.HARNESSHUB_UPDATE_STATE_DIR,
    env: process.env,
    enforcePlatform: true,
  });

  switch (command) {
    case 'downloads': {
      fixedDownloadOptions(parsed, ['integration', 'state-dir'], ['all']);
      const integration = parsed.values.get('integration');
      if (integration && parsed.booleans.has('all'))
        throw Object.assign(new Error(msg('只能选择一个 integration 或全部已支持 Receiver。', 'Specify either a single --integration or --all.')), { code: 'INVALID_ARGUMENT', status: 400 });
      const providers = listProgramProviders(integration ? [integration] : allProgramIntegrationNames());
      if (integration && !providers.length)
        throw Object.assign(new Error(msg('当前平台没有这个已实现的 Receiver。', 'This integration is not available on the current platform.')), { code: 'UNSUPPORTED_INTEGRATION', status: 400 });
      return { ok: true, providers };
    }
    case 'download':
      fixedDownloadOptions(parsed, ['integration', 'source', 'state-dir'], ['execute']);
      return manager.downloadProgram({ integration: required(parsed, 'integration'), sourceId: required(parsed, 'source'),
        execute: parsed.booleans.has('execute') });
    case 'list': {
      const entries = parseEntries(parsed);
      const result = await manager.list({ entries, serviceStopped: parsed.booleans.has('service-stopped') });
      if (!parsed.booleans.has('check')) return result;
      for (const install of result.installs) {
        if (!install.install_id) continue;
        try {
          const checked = await manager.check({ installId: install.install_id });
          Object.assign(install, checked.install, { jobs: install.jobs });
        } catch (error) {
          install.check_error = { code: error.code ?? 'CHECK_FAILED', message: error.message };
        }
      }
      return result;
    }
    case 'inspect': {
      const install = await manager.inspect({
        harness: required(parsed, 'harness'),
        executable: required(parsed, 'executable'),
        running: runningFrom(parsed),
        candidateVersion: parsed.values.get('candidate') ?? null,
        checkCandidate: parsed.booleans.has('check'),
        receiverInstanceId: parsed.values.get('receiver-instance') ?? null,
        npmPrefix: parsed.values.get('npm-prefix') ?? null,
      });
      return { ok: true, install, checked_at: install.checked_at };
    }
    case 'check': {
      if (parsed.booleans.has('all')) {
        return manager.checkAll({ entries: parseEntries(parsed), npmPrefix: parsed.values.get('npm-prefix') ?? null });
      }
      return manager.check({
        installId: parsed.values.get('install') ?? null,
        harness: parsed.values.get('harness') ?? null,
        executable: parsed.values.get('executable') ?? null,
        running: runningFrom(parsed),
        receiverInstanceId: parsed.values.get('receiver-instance') ?? null,
        npmPrefix: parsed.values.get('npm-prefix') ?? null,
      });
    }
    case 'maintain': {
      if (!parsed.booleans.has('all')) {
        return manager.request({
          installId: required(parsed, 'install'),
          toVersion: required(parsed, 'to'),
          expectedInstalledVersion: parsed.values.get('expected') ?? null,
          requestId: parsed.values.get('request-id') ?? null,
          execute: parsed.booleans.has('execute') ? true : parsed.booleans.has('dry-run') ? false : undefined,
          running: runningFrom(parsed),
          wait: parsed.booleans.has('wait'),
        });
      }
      const entries = parseEntries(parsed);
      const listed = await manager.list({ entries, serviceStopped: parsed.booleans.has('service-stopped') });
      const allow = await manager.allowExecute();
      if (!allow) {
        return {
          ok: false,
          error: { code: 'EXECUTION_DISABLED', message: msg('实际维护未启用；没有检查或执行任何更新。', 'Live maintenance is disabled; no updates were checked or applied.') },
          results: [],
        };
      }
      const targets = parsed.values.get('to');
      const results = [];
      const items = [];
      // Deduplicate by physical install id. The CLI does not own service lifecycle: it only
      // requests installs that already have no live instance. The UI is the path that stops and
      // restarts services around the same request.
      for (const install of listed.installs) {
        if (!install.install_id || !install.update?.supported) continue;
        if (!targets && install.update?.available !== true) {
          results.push({
            install_id: install.install_id, ok: false, skipped: true,
            error: { code: install.update?.state === 'up_to_date' ? 'UP_TO_DATE' : 'NO_UPDATE',
              message: msg('候选版本不高于当前安装，未进入维护。', 'Candidate version is not newer than installed version; skipped.') },
          });
          continue;
        }
        const toVersion = targets ?? install.candidate_version;
        if (!toVersion) continue;
        const order = compareVersions(toVersion, install.installed_version);
        if (order !== null && order <= 0) {
          results.push({
            install_id: install.install_id, ok: false, skipped: true,
            error: { code: 'UP_TO_DATE', message: msg('目标版本不高于当前安装，未进入维护。', 'Target version is not newer than installed version; skipped.') },
          });
          continue;
        }
        if ((install.instances?.alive ?? 0) > 0) {
          results.push({
            install_id: install.install_id, ok: false, skipped: true,
            error: { code: 'INSTALL_BUSY_RUNNING', message: msg('CLI 不停止服务；请先停止接收端，或在管理页执行完整维护流程。', 'The CLI does not stop services; stop the receiver first or run full maintenance in the management UI.') },
          });
          continue;
        }
        items.push({
          installId: install.install_id,
          toVersion,
          expectedInstalledVersion: install.installed_version,
        });
      }
      const requested = await manager.requestAll({
        items,
        wait: parsed.booleans.has('wait'),
        execute: parsed.booleans.has('execute') ? true : parsed.booleans.has('dry-run') ? false : undefined,
      });
      return { ok: requested.ok && results.every(item => item.ok), results: [...results, ...requested.results] };
    }
    case 'request': {
      const result = await manager.request({
        installId: required(parsed, 'install'),
        toVersion: required(parsed, 'to'),
        expectedInstalledVersion: parsed.values.get('expected') ?? null,
        requestId: parsed.values.get('request-id') ?? null,
        execute: parsed.booleans.has('execute') ? true : parsed.booleans.has('dry-run') ? false : undefined,
        running: runningFrom(parsed),
        receiverInstanceId: parsed.values.get('receiver-instance') ?? null,
        wait: parsed.booleans.has('wait'),
      });
      return result;
    }
    case 'status':
      return manager.status({
        jobId: parsed.values.get('job') ?? null,
        requestId: parsed.values.get('request-id') ?? null,
      });
    case 'cancel':
      return manager.cancel({ jobId: required(parsed, 'job') });
    case 'wait': {
      const job = await manager.waitFor(required(parsed, 'job'));
      return job ? { ok: true, job } : { ok: false, code: 'JOB_NOT_FOUND' };
    }
    case 'maintenance': {
      if (parsed.booleans.has('active') === parsed.booleans.has('clear')) {
        throw Object.assign(new Error(msg('maintenance 需要 --active 或 --clear 之一。', 'maintenance requires either --active or --clear.')), { code: 'INVALID_ARGUMENT', status: 400 });
      }
      return manager.maintenance({
        installId: required(parsed, 'install'),
        active: parsed.booleans.has('active'),
        reason: parsed.values.get('reason') ?? null,
        receiverInstanceId: parsed.values.get('receiver-instance') ?? null,
      });
    }
    case 'maintenance-state':
      if (parsed.values.get('install')) return manager.maintenanceState(parsed.values.get('install'));
      return manager.maintenanceStateFor({
        harness: parsed.values.get('harness') ?? null,
        executable: required(parsed, 'executable'),
      });
    case 'allow-execute': {
      if (parsed.booleans.has('on') === parsed.booleans.has('off')) {
        throw Object.assign(new Error(msg('allow-execute 需要 --on 或 --off 之一。', 'allow-execute requires either --on or --off.')), { code: 'INVALID_ARGUMENT', status: 400 });
      }
      return manager.setAllowExecute(parsed.booleans.has('on'), { actor: 'cli' });
    }
    case 'list-jobs': {
      const result = await manager.list({ entries: [] });
      return { ok: true, jobs: result.jobs };
    }
    case 'reconcile':
      return { ok: true, ...(await manager.reconcile({ resume: parsed.booleans.has('resume') })) };
    case 'worker':
      return { ok: true, ...(await manager.reconcile({ resume: true })) };
    case 'state-dir':
      return { ok: true, state_dir: manager.stateDir };
    default:
      throw Object.assign(new Error(msg(`未知命令：${command}`, `Unknown command: ${command}`)), { code: 'INVALID_ARGUMENT', status: 400 });
  }
}

const parsedLang = parseCliLangArgs(process.argv.slice(2), process.env);
runWithLang(parsedLang.lang, async () => {
  try {
    write(await main(parsedLang));
  } catch (error) {
    write({
      ok: false,
      code: error?.code ?? 'UPDATE_FAILED',
      message: error?.message ?? msg('更新操作失败。', 'Update failed.'),
      details: error?.details ?? null,
    });
    process.exitCode = 1;
  }
});
