#!/usr/bin/env node
// Local web page over scripts/service.sh: store the receiver credential, install receivers, set
// their keys, sign their Harness in, set their proxy, migrate old installs, start / stop them and
// read their logs, without typing commands. Every change still goes through service.sh, so the
// page and the CLI never disagree.
//
// It listens on loopback only, answers only requests whose Host is loopback (no DNS rebinding)
// and API calls carrying the per-run token embedded in the page (no cross-site requests).
// Secrets reach service.sh on stdin and are never logged, stored here or sent back.
import { execFile, spawn } from 'node:child_process';
import { createHash, randomBytes, timingSafeEqual } from 'node:crypto';
import { access, readFile } from 'node:fs/promises';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { configuredSettings, settingsVersion, validateSettings } from '../common/runtime-settings.mjs';
import { loadExtensionDefinitions, normalizeExtensions, extensionConfigVersion, extensionSecretNames, saveExtensions } from '../common/extensions.mjs';
import { asNativeCandidate, discoverNativeExtensions, reconcileNativeExtensions, settleImportedDefinitions } from '../common/native-extensions.mjs';
import { readSharedMcpCache, sharedDefinitions, normalizeSharedBindings, sharedBindingsVersion, stateDirOf } from '../common/shared-mcp.mjs';
import { followOf, followVersion, normalizeFollow } from '../common/native-harness.mjs';
import { addManualNativeSource, readManualNativeSources } from '../common/native-home.mjs';
import { accessToken, connectionSettings } from '../common/connection-settings.mjs';
import { globalCustomEnvConfigFile, readCustomEnvState, saveCustomEnv, validateCustomEnvInput } from '../common/custom-env.mjs';
import { configuredBrowseRootsState, inspectBrowseRoots, normalizeConfiguredBrowseRoots, PROFILE_ROOTS_MAX, readEndpointProfileSnapshot } from '../common/endpoint-profile.mjs';
import { normalizeHubUrl } from '../common/hub-auth-scope.mjs';
import { HarnessUpdateManager } from '../common/harness-updates.mjs';
import { installedPrograms } from '../common/program-install.mjs';
import { prepareUpgrade, switchUpgrade } from './managed-upgrade.mjs';
import { SudoPrompts, withPageAuthorization } from './sudo-prompts.mjs';
import { readProgramProxy, setProgramProxy } from '../common/program-transfer.mjs';
import { listProgramProviders, normalizeProgramDownloads, programPathMismatch, programProviderForIntegration, resolveProgramExecutable } from '../common/program-providers.mjs';
import { currentLang, getRequestLang, msg, normalizeAcceptLanguage, normalizeLang, parseCliLangArgs, runWithLang } from '../common/locale.mjs';
import {
  DEFAULT_HUB_URL,
  inspectOptionalCapabilities,
  integrationByName,
  markRestartRequired,
  processStartedAtIso,
  readEnvFile,
  readRestartRequired,
  restartRequiredFor,
  resolveSharedPaths,
  targetInstance,
  writeEnvFile,
} from '../scripts/runtime-config.mjs';
import {
  createRuntimeController,
  spawnLoginProcess,
} from '../scripts/runtime-control.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SERVICE = path.resolve(HERE, '..', 'scripts', 'service.sh');
const WINDOWS_SERVICE = path.resolve(HERE, '..', 'scripts', 'windows-service.mjs');
const TARGET = /^[a-z0-9][a-z0-9-]*(@[a-z0-9][a-z0-9-]*)?$/;
const serviceIsStopped = (active, mainPid) => (active === 'inactive' || active === 'failed')
  && !(Number.isSafeInteger(mainPid) && mainPid > 0);
const useLegacyManager = env => env?.HARNESSHUB_RECEIVER_MANAGER === 'legacy' || env?.HARNESSHUB_TEST_WINDOWS_SCM === '1';

function createNodeRuntimeBridge({ shared = null, supervisor = null, env = process.env, platform = process.platform } = {}) {
  const effectivePlatform = env?.HARNESSHUB_TEST_PLATFORM || platform;

  const run = async (args, input = '', { env: callEnv = env } = {}) => {
    const reqLang = getRequestLang() ?? normalizeLang(callEnv?.HARNESSHUB_LANG) ?? currentLang(null, callEnv);
    const activeShared = callEnv === env && shared ? shared : resolveSharedPaths(callEnv, { platform: effectivePlatform });
    const ctrl = createRuntimeController({ shared: activeShared, env: callEnv, supervisor });
    const [head, second, third, fourth] = args;
    try {
      if (head === 'describe') {
        const desc = await ctrl.describe({ lang: reqLang });
        const consoleCfg = await ctrl.consoleConfig().catch(() => null);
        const hubUrl = callEnv?.HUB_URL || consoleCfg?.hubUrl || desc.targets[0]?.hubUrl || DEFAULT_HUB_URL;
        const lines = [
          `hub\t${hubUrl}`,
          `credential\t${activeShared.credentialFile}\t${desc.credentialHubUrl ?? ''}`,
          `systemd\tno`,
          `manager\tnode`,
          `platform\t${desc.platform}`,
        ];
        for (const intg of desc.integrations) {
          lines.push([
            'integration',
            intg.name,
            intg.description,
            intg.secrets.join(' '),
            intg.login.join(' '),
            intg.binVar ?? '',
            intg.experimental ?? '',
            intg.native.join(' '),
          ].join('\t'));
          for (const t of intg.targets) {
            const inst = targetInstance(activeShared, t.target, { allowUnsupported: true });
            lines.push(['target', t.target, inst.serviceName, inst.configDir, inst.dataDir, ''].join('\t'));
          }
        }
        return { ok: true, code: 0, output: lines.join('\n') };
      }

      if (head === 'credential') {
        const res = await ctrl.setCredential(input, { noRestart: true, hubUrl: callEnv?.HUB_URL ?? null, lang: reqLang });
        return { ok: true, code: 0, output: msg(`已保存接收端凭据（Hub：${res.hubUrl}）。`, `Saved receiver credential (Hub: ${res.hubUrl}).`, reqLang) };
      }

      if (second === 'candidates') {
        const items = await ctrl.candidates(head, { lang: reqLang });
        return { ok: true, code: 0, output: items.map(item => `${item.path}\t${item.label}`).join('\n') };
      }

      if (second === 'resolve-program') {
        const resolved = await ctrl.resolveProgram(head, third, { lang: reqLang });
        return { ok: true, code: 0, output: resolved };
      }

      const target = head;
      const integration = integrationByName(target.split('@')[0]);
      if (second === 'status' && third === '--json') {
        const st = await ctrl.status(target, { lang: reqLang });
        return {
          ok: true,
          code: 0,
          output: JSON.stringify({
            active: st.active,
            sub: st.substate,
            exitStatus: st.exitRecord?.exitStatus != null ? String(st.exitRecord.exitStatus) : null,
            autostart: st.autostart,
            pid: st.pid,
            since: st.since ?? null,
            managedBy: st.managedBy,
            externalManaged: Boolean(st.externalManaged),
            controllable: st.controllable !== false,
            managementHint: st.managementHint ?? null,
            legacyService: st.legacyService,
          }),
        };
      }
      if (second === 'logs') {
        return { ok: true, code: 0, output: await ctrl.logs(target) };
      }
      if (second === 'token') {
        const res = await ctrl.setToken(target, input, { lang: reqLang, hubUrl: callEnv?.HUB_URL ?? null });
        return { ok: true, code: 0, output: msg(`已保存 ${target} 的访问 Token（${res.hubUrl}）。`, `Saved access token for ${target} (${res.hubUrl}).`, reqLang) };
      }
      if (second === 'secret') {
        await ctrl.setSecret(target, third, input, { lang: reqLang });
        return { ok: true, code: 0, output: msg(`已保存密钥 ${third}。`, `Saved secret ${third}.`, reqLang) };
      }
      if (second === 'install') {
        const bin = integration?.binVar ? (callEnv?.[integration.binVar] ?? null) : null;
        const res = await ctrl.install(target, {
          hubUrl: callEnv?.HUB_URL ?? null,
          bin,
          acceptExperimental: args.includes('--accept-experimental'),
          enable: true,
          startNow: true,
          lang: reqLang,
        });
        return {
          ok: true,
          code: 0,
          output: msg(
            `已配置 ${res.target}${res.started ? ' 并已启动' : ''}。`,
            `Configured ${res.target}${res.started ? ' and started' : ''}.`,
            reqLang,
          ),
        };
      }
      if (second === 'uninstall') {
        await ctrl.uninstall(target, { purge: args.includes('--purge'), lang: reqLang });
        return { ok: true, code: 0, output: msg(`已卸载 ${target}。`, `Uninstalled ${target}.`, reqLang) };
      }
      if (second === 'start') {
        await ctrl.start(target, { lang: reqLang });
        return { ok: true, code: 0, output: msg(`已启动 ${target}。`, `Started ${target}.`, reqLang) };
      }
      if (second === 'stop') {
        const res = await ctrl.stop(target, { lang: reqLang });
        return {
          ok: true,
          code: 0,
          output: res?.alreadyStopped || res?.stopped === false
            ? msg(`${target} 未在运行（已处于停止状态）。`, `${target} is already stopped.`, reqLang)
            : msg(`已停止 ${target}。`, `Stopped ${target}.`, reqLang),
        };
      }
      if (second === 'restart') {
        await ctrl.restart(target, { lang: reqLang });
        return { ok: true, code: 0, output: msg(`已重启 ${target}。`, `Restarted ${target}.`, reqLang) };
      }
      if (second === 'discover') {
        await ctrl.discover(target, { lang: reqLang });
        return { ok: true, code: 0, output: msg(`已切换到发现模式。`, `Switched to discovery mode.`, reqLang) };
      }
      if (second === 'autostart') {
        const en = third === 'enable';
        await ctrl.setAutostart(target, en, { lang: reqLang });
        return { ok: true, code: 0, output: msg(en ? '已启用自动启动。' : '已关闭自动启动。', en ? 'Auto-start enabled.' : 'Auto-start disabled.', reqLang) };
      }
      if (second === 'connection' && third === 'set') {
        await ctrl.connectionSet(target, fourth, JSON.parse(input), { lang: reqLang });
        return { ok: true, code: 0, output: msg('连接配置已保存。', 'Connection settings saved.', reqLang) };
      }
      if (second === 'browse-roots' && third === 'set') {
        await ctrl.browseRootsSet(target, fourth, JSON.parse(input));
        return { ok: true, code: 0, output: msg('可浏览目录已保存。', 'Browsable roots saved.', reqLang) };
      }
      if (second === 'settings' && third === 'set') {
        await ctrl.setSettings(target, fourth, JSON.parse(input));
        return { ok: true, code: 0, output: msg('模型设置已保存。', 'Model settings saved.', reqLang) };
      }
      if (second === 'extensions' && third === 'set') {
        await ctrl.setExtensions(target, fourth, JSON.parse(input));
        return { ok: true, code: 0, output: msg('扩展目录已保存。', 'Extensions saved.', reqLang) };
      }
      if (second === 'extensions' && third === 'bindings-set') {
        await ctrl.setSharedBindings(target, fourth, JSON.parse(input));
        return { ok: true, code: 0, output: msg('共享 MCP 绑定已保存。', 'Shared MCP bindings saved.', reqLang) };
      }
      if (second === 'proxy' && third === 'clear') {
        await ctrl.setProxy(target, { clear: true }, { lang: reqLang });
        return { ok: true, code: 0, output: msg('代理设置已清除。', 'Proxy cleared.', reqLang) };
      }
      if (second === 'proxy' && third === 'set') {
        const [url = '', noProxy = ''] = String(input).split(/\r?\n/);
        await ctrl.setProxy(target, { http: url, https: url, all: url, noProxy }, { lang: reqLang });
        return { ok: true, code: 0, output: msg('代理设置已保存。', 'Proxy saved.', reqLang) };
      }
      if (second === 'env' && third === 'set') {
        await ctrl.setCustomEnv(target, fourth, JSON.parse(input), { lang: reqLang });
        return { ok: true, code: 0, output: msg('环境变量已保存。', 'Custom environment variables saved.', reqLang) };
      }
      if (second === 'login' && third === 'api_key') {
        const res = await ctrl.login(target, 'api_key', { stdinText: input, lang: reqLang });
        return { ok: true, code: 0, output: res.output ?? '' };
      }
      if (second === 'login-status') {
        const res = await ctrl.loginStatus(target, { lang: reqLang });
        return { ok: res.state === 'signed_in', code: res.state === 'signed_in' ? 0 : 1, output: `${res.state}\t${res.label}` };
      }
      if (second === 'logout') {
        await ctrl.logout(target, { lang: reqLang });
        return { ok: true, code: 0, output: msg('已退出登录。', 'Signed out.', reqLang) };
      }
      if (second === 'native-models') {
        const res = await ctrl.nativeModels(target, { lang: reqLang });
        return { ok: true, code: 0, output: JSON.stringify(res) };
      }
      if (second === 'follow' && third === 'show') {
        const saved = await ctrl.followShow(target);
        let detected = { sources: [] };
        try { detected = await ctrl.followDetect(target, { lang: reqLang }); } catch (err) {
          detected = { sources: [], error: err.message };
        }
        return { ok: true, code: 0, output: JSON.stringify({ ...saved, detected }) };
      }
      if (second === 'follow' && third === 'set') {
        await ctrl.followSet(target, fourth, JSON.parse(input));
        return { ok: true, code: 0, output: msg('跟随配置已保存。', 'Follow settings saved.', reqLang) };
      }
      return { ok: false, code: 2, output: `Unsupported node runtime action: ${args.join(' ')}` };
    } catch (error) {
      return { ok: false, code: typeof error.code === 'number' ? error.code : 1, output: error?.message ?? String(error) };
    }
  };

  const start = async (args, callEnv = env) => {
    const reqLang = getRequestLang() ?? normalizeLang(callEnv?.HARNESSHUB_LANG) ?? currentLang(null, callEnv);
    const activeShared = callEnv === env && shared ? shared : resolveSharedPaths(callEnv, { platform: effectivePlatform });
    const [target, action, method] = args;
    if (action !== 'login') throw badRequest(`Unsupported interactive operation: ${args.join(' ')}`);
    const instance = targetInstance(activeShared, target);
    const configText = await readFile(instance.configFile, 'utf8').catch(() => '');
    const config = configText ? JSON.parse(configText) : null;
    if (!config) throw badRequest(msg(`实例 ${target} 尚未配置。`, `Instance ${target} is not configured.`, reqLang));
    return await spawnLoginProcess(activeShared, instance, config, method, callEnv, { lang: reqLang });
  };

  return { run, start };
}
const updateManagers = new Map();
function harnessUpdates(env = process.env, platform = process.platform) {
  const key = `${env.HARNESSHUB_UPDATE_STATE_DIR ?? ''}\0${platform}`;
  if (!updateManagers.has(key)) updateManagers.set(key, new HarnessUpdateManager({ env, enforcePlatform: true, platform }));
  return updateManagers.get(key);
}

/** Only the fixed sources declared by the current Receiver set are accepted. */
export function normalizeProgramProviders(value, integrationNames = null) {
  const allowed = integrationNames ? new Set(integrationNames) : null;
  const list = Array.isArray(value) ? value : Array.isArray(value?.programs) ? value.programs : [];
  const byIntegration = new Map();
  for (const item of list) {
    if (!item || typeof item.integration !== 'string' || !item.integration) continue;
    if (allowed && !allowed.has(item.integration)) continue;
    const display_name = typeof item.display_name === 'string' && item.display_name.trim()
      ? item.display_name.trim() : item.integration;
    const downloads = normalizeProgramDownloads(item.downloads, display_name);
    if (!downloads.length) continue;
    byIntegration.set(item.integration, {
      integration: item.integration,
      harness: typeof item.harness === 'string' ? item.harness : '',
      display_name,
      downloads,
      update_sources: item.update_sources ?? null,
    });
  }
  return [...byIntegration.values()];
}

export function findProgramDownload(providers, integration, sourceId) {
  const provider = (providers ?? []).find(item => item.integration === integration);
  const source = provider?.downloads?.find(item => item.id === sourceId);
  return provider && source ? { provider, source } : null;
}

async function loadProgramProviders(integrationNames, platform = process.platform) {
  return normalizeProgramProviders(listProgramProviders(integrationNames, { platform, lang: currentLang() }), integrationNames);
}
const INSTANCE = /^[a-z0-9][a-z0-9-]*$/;
const SECRET_NAME = /^[A-Za-z_][A-Za-z0-9_]*$/;
const SETTINGS_SECTION = { 'codex-app-server': 'codex', 'dsh-acp': 'dsh', 'claude-code': 'claude', 'antigravity': 'antigravity' };
// The runtime-config registration owns the config section. The map above only
// covers describe output from an older CLI that predates that metadata.
function settingsSectionOf(name) {
  return integrationByName(name)?.section ?? SETTINGS_SECTION[name] ?? null;
}
const ACTIONS = { start: ['start'], stop: ['stop'], restart: ['restart'], discover: ['discover'], uninstall: ['uninstall'], purge: ['uninstall', '--purge'], logout: ['logout'] };
const MAX_BODY = 256 * 1024;
// A device code is valid for 15 minutes; give up on a sign-in a little after that.
const LOGIN_TIMEOUT_MS = 16 * 60 * 1000;
const LOGIN_OUTPUT_MAX = 32 * 1024;
const LOGIN_STATUS_TTL_MS = 30 * 1000;
// Build the page from ui/app into ui/dist before starting: see ui/app/README.md.
const DIST = path.join(HERE, 'dist');
const ASSET = /^\/assets\/([A-Za-z0-9][A-Za-z0-9._-]*\.(js|css|woff2|svg))$/;
const ASSET_TYPES = { js: 'text/javascript; charset=utf-8', css: 'text/css; charset=utf-8', woff2: 'font/woff2', svg: 'image/svg+xml' };
const ANSI = /\u001b\[[0-9;?]*[ -\/]*[@-~]|\u001b\][^\u0007]*\u0007/g;

function launchService(args, env, script, detached = false) {
  const nativeWindows = process.platform === 'win32' && script === SERVICE;
  const program = nativeWindows ? process.execPath : 'bash';
  const entry = nativeWindows ? WINDOWS_SERVICE : script;
  const reqLang = getRequestLang();
  const childEnv = reqLang ? { ...env, HARNESSHUB_LANG: reqLang } : env;
  return withPageAuthorization(args, (askpass, proof) => spawn(program, [entry, ...args], {
    env: askpass ? { ...childEnv, HARNESSHUB_UI_ASKPASS: askpass, HARNESSHUB_UI_SUDO_PROOF: proof } : childEnv,
    stdio: ['pipe', 'pipe', 'pipe'], detached, windowsHide: true,
  }));
}

/** Runs the local receiver manager with input on stdin. */
export async function runService(args, input = '', { env = process.env, timeoutMs = 120000, script = SERVICE } = {}) {
  const reqLang = getRequestLang();
  const child = await launchService(args, env, script);
  return new Promise(resolve => {
    let output = '';
    child.stdout.on('data', chunk => { output += chunk; });
    child.stderr.on('data', chunk => { output += chunk; });
    const timer = setTimeout(() => child.kill('SIGTERM'), timeoutMs);
    child.on('error', () => {
      clearTimeout(timer);
      resolve({ ok: false, code: null, output: msg('无法启动接收端管理程序。', 'Failed to start the receiver manager.', reqLang, env) });
    });
    child.on('close', code => {
      clearTimeout(timer);
      resolve({ ok: code === 0, code, output: output.trim() });
    });
    child.stdin.on('error', () => {});
    child.stdin.end(input);
  });
}

function capture(file, args) {
  return new Promise(resolve => {
    execFile(file, args, { timeout: 10000, maxBuffer: 4 * 1024 * 1024 }, (error, stdout) => resolve(error && !stdout ? '' : String(stdout)));
  });
}

export function parseDescribe(text) {
  const state = { hubUrl: null, credentialFile: null, credentialHubUrl: null, systemd: false, platform: null, integrations: [] };
  for (const line of text.split('\n')) {
    const [kind, ...fields] = line.split('\t');
    if (kind === 'hub') state.hubUrl = fields[0];
    else if (kind === 'credential') {
      state.credentialFile = fields[0];
      if (fields[1]) state.credentialHubUrl = fields[1];
    }
    else if (kind === 'systemd') state.systemd = fields[0] === 'yes';
    else if (kind === 'manager' && (fields[0] === 'windows' || fields[0] === 'node')) state.manager = fields[0];
    else if (kind === 'platform') state.platform = fields[0] || null;
    else if (kind === 'integration') {
      state.integrations.push({
        name: fields[0], description: fields[1], secrets: (fields[2] ?? '').split(' ').filter(Boolean),
        login: (fields[3] ?? '').split(' ').filter(Boolean), binVar: fields[4] || null, experimental: fields[5] || null,
        native: (fields[6] ?? '').split(' ').filter(Boolean), targets: [],
      });
    } else if (kind === 'target') {
      const [target, service, configDir, dataDir, unitFile] = fields;
      state.integrations.at(-1)?.targets.push({ target, service, configDir, dataDir, unitFile });
    }
  }
  return state;
}

// ----- status ----------------------------------------------------------------
const TRACKED = new Set([
  'connector-started', 'discovery-mode', 'discovery-pending', 'discovery-dismissed', 'discovery-accepted',
  'discovery-retry', 'discovery-restarted', 'auth-required', 'startup-failed', 'shutdown-requested',
  // A turn's own trouble, so a long "thinking" in the Hub can be explained here.
  'native-retrying', 'native-error', 'codex-request-unsupported', 'turn-done',
  'session-settings-failed', 'harness-auth-required',
]);

// The bounded journal may no longer contain connector-started. These events
// prove an authenticated Hub exchange; use them only when no status is known or
// when startup/discovery still claims to be waiting. Do not hide turn warnings.
const HUB_CONNECTED = new Set(['context-refreshed', 'project-discovered', 'session-ready', 'prompt-start', 'prompt-done']);
const CONNECTING = new Set(['discovery-mode', 'discovery-pending', 'discovery-dismissed', 'discovery-accepted',
  'discovery-retry', 'discovery-restarted', 'auth-required']);

/** The last receiver event worth showing and the last startup failure since the last start. */
export function summarizeJournal(text) {
  let last = null;
  let failure = null;
  for (const line of text.split('\n')) {
    const start = line.indexOf('{"ts"');
    if (start < 0) continue;
    let entry;
    try {
      entry = JSON.parse(line.slice(start));
    } catch {
      continue;
    }
    if (last?.event === 'native-retrying') {
      // Mid-turn recovery or turn completion clears the retry warning immediately.
      if (entry.event === 'native-retrying-recovered'
        || (entry.event === 'native-prompt-ended' && ['completed', 'interrupted'].includes(entry.status))) {
        last = { event: 'native-retry-ended', at: entry.ts };
        continue;
      }
      if (entry.event === 'event-failed' || (entry.event === 'turn-done' && entry.status === 'failed')) {
        last = { event: 'native-error', at: entry.ts, kind: last.kind };
        continue;
      }
    }
    if (!TRACKED.has(entry.event)) {
      if (HUB_CONNECTED.has(entry.event) && (!last || CONNECTING.has(last.event)))
        last = { event: 'hub-connected', at: entry.ts };
      continue;
    }
    if (entry.event === 'startup-failed' || entry.event === 'harness-auth-required')
      failure = { code: entry.code ?? 'UNKNOWN', message: entry.message ?? '', at: entry.ts };
    if (entry.event === 'connector-started' || entry.event === 'discovery-mode') failure = null;
    last = { event: entry.event, at: entry.ts };
    for (const field of ['kind', 'outcome', 'method']) if (typeof entry[field] === 'string') last[field] = entry[field];
  }
  return { last, failure };
}

/** A plain-language hint for a startup failure the receiver logged. */
export function failureHint(failure, followingNativeHome = false, explicitLang = null) {
  if (!failure) return null;
  const { code, message } = failure;
  if (code === 'MINIMAX_AUTH_REQUIRED' || (code === 'AUTH_REQUIRED' && /^MiniMax Code (?:authentication required|is not signed in)/.test(message)))
    return msg('MiniMax 登录不可用。请在“凭据与代理”检查账号，登录后重启该接收端。',
      'MiniMax sign-in is unavailable. Check the account under Credentials & Proxy, then restart this receiver after signing in.', explicitLang);
  if (/^[A-Z0-9]+_AUTH_REQUIRED$/.test(code)) {
    return followingNativeHome
      ? msg('本机 Harness 配置认证失败。请在 Harness 自身检查配置，然后重启接收端。', 'Authentication failed for the local Harness setup. Check it in the Harness itself, then restart the receiver.', explicitLang)
      : msg('还没有登录 Harness 自己的账号：到“凭据与代理”里登录。', 'Not signed in to the Harness account yet: sign in under Credentials & Proxy.', explicitLang);
  }
  if (code === 'DISCOVERY_CONFLICT') return msg(
    'Hub 里这位好友还绑着接收端已经换掉的旧 Token：在 Hub 删除这位好友（或撤销它的接入）后点“启动”，再从「发现好友」里加回来；Harness 自己的登录不受影响。',
    'This friend on Hub still uses a replaced receiver token: delete the friend (or revoke access) on Hub, click Start, and pair again from Discover Friends. Your Harness sign-in is unaffected.',
    explicitLang,
  );
  if (code === 'AUTH_MISSING') return msg('没有接收端凭证，也没有接入 Token：先在左下角保存接收端凭证。', 'Neither a receiver credential nor an access token is configured: save the receiver credential at the bottom-left first.', explicitLang);
  if (code === 'AUTH_REQUIRED' && /receiver credential/.test(message)) return msg(
    '接收端凭证无效或已撤销：在 Hub 重新生成接收端凭证，再在左下角“接收端凭证”里保存。',
    'The receiver credential is invalid or revoked: regenerate it on Hub and save it under Receiver Credential at the bottom-left.',
    explicitLang,
  );
  if (code === 'AUTH_REQUIRED' && /different access token/.test(message)) return msg(
    '这台机器已经是某位好友，但它的 Token 丢了：在 Hub 删除这位好友或撤销接入后点“启动”。',
    'This machine is already paired as a friend on Hub, but its token was lost: delete the friend or revoke access on Hub, then click Start.',
    explicitLang,
  );
  if (code === 'AUTH_REQUIRED' && /is not set/.test(message)) return msg(
    '模型 Key 没有设置：到“凭据与代理”的密钥里填写。',
    'Model API key is not set: fill it in under Keys in Credentials & Proxy.',
    explicitLang,
  );
  if (code === 'AUTH_REQUIRED') return msg(
    '接入 Token 被 Hub 拒绝：点“改用发现好友”重新加为好友，或换一个 Token。',
    'Hub rejected the access token: click Switch to Friend Discovery to re-pair, or enter another token.',
    explicitLang,
  );
  if (code === 'DISCOVERY_UNSUPPORTED') return msg('这个 Hub 还不支持发现好友：升级 Hub 后点“启动”。', 'This Hub does not support Friend Discovery yet: upgrade Hub and click Start.', explicitLang);
  if (code === 'CONFIG_INVALID' && /api_key_source/.test(message)) return msg(
    '需要迁移：模型 Key 改由本机保存，用概览里的“一键迁移”。',
    'Migration required: model keys are now stored locally; use One-Click Migrate in Overview.',
    explicitLang,
  );
  if (code === 'INSTANCE_LOCKED') return msg('另一个实例占用了这个数据目录。', 'Another instance is using this data directory.', explicitLang);
  if (code === 'NATIVE_FOLLOW_CREDENTIALS_INSECURE') return msg(
    '跟随的本机配置里 .credentials.yaml 权限过宽（需 0600）：chmod 600 后点“启动”。',
    'Permissions on .credentials.yaml in the followed local setup are too broad (0600 required): run chmod 600 and click Start.',
    explicitLang,
  );
  if (code === 'NATIVE_FOLLOW_UNREADABLE' || code === 'NATIVE_FOLLOW_UNSUPPORTED') return msg(
    '跟随的本机 Harness 配置读不了：到“凭据与代理”检查或停止跟随后点“启动”。',
    'Cannot read the followed local Harness setup: inspect or stop following under Credentials & Proxy, then click Start.',
    explicitLang,
  );
  if (code === 'NETWORK') return msg('Hub 没开，服务会自动重试。', 'Hub is unreachable; the service will retry automatically.', explicitLang);
  return null;
}

function retryingText(kind, explicitLang = null) {
  switch (kind) {
    case 'network': return msg('Harness 连不上自己的服务（模型接口），正在重试：检查“凭据与代理”里的代理端口是否正确', 'Harness cannot reach its model endpoint, retrying: check the proxy port under Credentials & Proxy', explicitLang);
    case 'limited': return msg('Harness 的服务限流或额度用尽，正在重试', 'Harness rate limit or quota reached, retrying', explicitLang);
    case 'auth': return msg('Harness 的登录失效了，正在重试：需要时重新登录', 'Harness sign-in expired, retrying: sign in again if needed', explicitLang);
    case 'context': return msg('Harness 的上下文超长，正在重试', 'Harness context length exceeded, retrying', explicitLang);
    default: return msg('Harness 这一轮出错，正在重试', 'Harness hit an error on this turn, retrying', explicitLang);
  }
}

function exitHint(exitStatus, explicitLang = null) {
  switch (String(exitStatus)) {
    case '3': return msg('凭据需要处理', 'Credential action required', explicitLang);
    case '4': return msg('另一个实例占用了数据目录', 'Another instance is using this data directory', explicitLang);
    case '5': return msg('配置、Hub 或 Harness 不兼容', 'Incompatible configuration, Hub, or Harness', explicitLang);
    default: return null;
  }
}

/** One line a person can act on, from the systemd state plus the receiver's own log. */
export function describeStatus({ active, sub, exitStatus, journal, mode, followingNativeHome, minimaxLoginPending }, explicitLang = null) {
  const { last, failure } = journal;
  if (minimaxLoginPending) return { tone: 'warn', text: msg('MiniMax 登录已保存，重启该接收端后生效。',
    'MiniMax sign-in was saved. Restart this receiver to apply it.', explicitLang) };
  const hint = failureHint(failure, followingNativeHome, explicitLang);
  if (active === 'active') {
    switch (last?.event) {
      case 'hub-connected':
      case 'native-retry-ended':
      case 'connector-started': return { tone: 'ok', text: msg('工作中', 'Working', explicitLang) };
      case 'turn-done': return {
        tone: 'ok',
        text: last.outcome === 'no_public_reply'
          ? msg('工作中（上一轮没有在 Hub 发言）', 'Working (no public reply on last turn)', explicitLang)
          : msg('工作中', 'Working', explicitLang),
      };
      case 'native-retrying': return { tone: 'warn', text: retryingText(last.kind, explicitLang) };
      case 'native-error': return {
        tone: 'warn',
        text: msg(`上一轮 Harness 出错（${last.kind ?? 'other'}），没有完成`, `Previous Harness turn failed (${last.kind ?? 'other'})`, explicitLang),
      };
      case 'codex-request-unsupported': return {
        tone: 'warn',
        text: msg(
          `Harness 发来接收端还不支持的请求（${last.method ?? '未知'}），这一轮可能发不出回复`,
          `Harness sent an unsupported request (${last.method ?? 'unknown'}); this turn may not reply`,
          explicitLang,
        ),
      };
      case 'session-settings-failed': return {
        tone: 'warn',
        text: msg(
          '会话模型设置未能应用：修正模型设置并重启，再在 Hub 对受影响的聊天新开会话（保留聊天历史，重建原生上下文）',
          'Failed to apply session model settings: fix model settings, restart, then start a New Session in the affected Hub chat (preserves chat history, resets native context)',
          explicitLang,
        ),
      };
      case 'discovery-pending': return { tone: 'wait', text: msg('等你在 Hub 的「发现好友」里把它加为好友', 'Waiting to be added in Hub Discover Friends', explicitLang) };
      case 'discovery-dismissed': return { tone: 'warn', text: msg('在 Hub 里被忽略了；仍可在「发现好友」里加为好友', 'Dismissed on Hub; you can still add it in Discover Friends', explicitLang) };
      case 'discovery-accepted': return { tone: 'wait', text: msg('已加为好友，正在连接', 'Paired as friend, connecting', explicitLang) };
      case 'discovery-retry': return { tone: 'warn', text: msg('连不上 Hub；Hub 打开后会自动报到', 'Cannot reach Hub; will register once Hub is online', explicitLang) };
      case 'auth-required':
      case 'discovery-restarted': return { tone: 'wait', text: msg('好友被删除或接入被撤销，正在重新报到', 'Friend removed or access revoked, re-announcing', explicitLang) };
      case 'discovery-mode': return { tone: 'wait', text: msg('正在向 Hub 报到', 'Announcing to Hub', explicitLang) };
      default: return {
        tone: 'wait',
        text: mode === 'token' ? msg('正在连接 Hub', 'Connecting to Hub', explicitLang) : msg('启动中', 'Starting', explicitLang),
      };
    }
  }
  if (active === 'activating' || sub === 'auto-restart') {
    return { tone: 'warn', text: hint ?? msg('Hub 没开或暂时出错，稍后自动重试', 'Hub is offline or errored; retrying automatically', explicitLang), detail: failure?.message ?? null };
  }
  if (active === 'failed' || (active === 'inactive' && exitStatus && exitStatus !== '0')) {
    const reason = exitHint(exitStatus, explicitLang) ?? msg(`退出码 ${exitStatus}`, `exit code ${exitStatus}`, explicitLang);
    return { tone: 'error', text: hint ?? msg(`已停止：${reason}`, `Stopped: ${reason}`, explicitLang), detail: failure?.message ?? null };
  }
  return { tone: 'off', text: msg('已停止', 'Stopped', explicitLang) };
}

async function exists(file) {
  try {
    await access(file);
    return true;
  } catch {
    return false;
  }
}

/** service.sh login-status: `signed_in|signed_out|none<TAB>summary`. */
export function parseLoginStatus(text) {
  const [state, summary = ''] = String(text).trim().split('\n').at(-1).split('\t');
  return ['signed_in', 'signed_out'].includes(state) ? { state, summary } : { state: 'unknown', summary: '' };
}

/** A proxy URL with its whole user-info hidden (user:password@ or a bare token@). */
export function maskProxy(url) {
  return url.replace(/^([a-z0-9]+:\/\/)[^@/]*@/i, '$1***@');
}

/**
 * The proxy of the terminal running this page, offered as a suggestion: services do not inherit it.
 * A URL with user-info is only shown masked and never handed back to the page.
 */
export function terminalProxyOf(env) {
  const url = env.HTTPS_PROXY || env.https_proxy || env.HTTP_PROXY || env.http_proxy || env.ALL_PROXY || env.all_proxy;
  if (!url || /[\s"'\\$`]/.test(url)) return null;
  return { url: maskProxy(url), fill: url.includes('@') ? null : url };
}

/** proxy.env as the page shows it: the masked URL and the bypass list, never a password. */
export function proxyOf(text) {
  const values = Object.fromEntries(text.split('\n').map(line => line.split(/=(.*)/s)).filter(([key]) => key));
  return values.HTTPS_PROXY ? { url: maskProxy(values.HTTPS_PROXY), noProxy: values.NO_PROXY ?? '' } : null;
}

/** Names present in an env file, never the values. */
export function envNames(text) {
  return new Set(text.split('\n').map(line => line.match(/^([A-Za-z_][A-Za-z0-9_]*)=./)?.[1]).filter(Boolean));
}

export function settingsOf(config, preferredSection = null) {
  const section = preferredSection && config?.[preferredSection] ? preferredSection
    : config?.codex ? 'codex' : config?.dsh ? 'dsh' : config?.claude ? 'claude' : config?.antigravity ? 'antigravity' : null;
  if (!section) return null;
  const version = settingsVersion(config, section);
  try { return { section, ...configuredSettings(config, section), version }; }
  catch { return { section, invalid: true, version }; }
}

export function extensionsOf(config) {
  if (!config?.codex && !config?.dsh && !config?.claude && !config?.antigravity && !config?.minimax) return null;
  try { return { definitions: normalizeExtensions(config.extensions ?? []), version: extensionConfigVersion(config.extensions ?? []),
    // Align UI exclusive indicator with actual adapter capabilities (DSH supported on Linux; Antigravity has no exclusive native registry).
    exclusive: Boolean(config.codex || config.claude || (config.dsh && process.platform === 'linux')) }; }
  catch { return { invalid: true }; }
}

export function extensionSecretsOf(config, sharedMcp = []) {
  try { return extensionSecretNames([...(config?.extensions ?? []), ...sharedDefinitions(sharedMcp, config?.shared_mcp_bindings ?? {})], [config?.hub?.token_env, config?.hub?.credential_env]); }
  catch { return []; }
}

const BROWSE_DIAGNOSTICS_TTL_MS = 30 * 1000;
const browseDiagnosticsCache = new Map();

export function forgetBrowseDiagnostics(targetKey = null) {
  if (!targetKey) { browseDiagnosticsCache.clear(); return; }
  for (const key of browseDiagnosticsCache.keys()) {
    if (key.startsWith(`${targetKey}\0`)) browseDiagnosticsCache.delete(key);
  }
}

function browseDiagnosticsCacheKey(targetKey, configuredVersion, workspace, attachmentRoots, env) {
  return `${targetKey ?? ''}\0${JSON.stringify([
    configuredVersion,
    workspace ?? null,
    Array.isArray(attachmentRoots) ? attachmentRoots : null,
    env?.HARNESSHUB_BROWSE_ROOTS ?? null,
  ])}`;
}

function startBrowseDiagnosticsRefresh(key, params, inspect = inspectBrowseRoots) {
  const existing = browseDiagnosticsCache.get(key) ?? { value: null, checkedAt: 0, inFlight: null };
  if (existing.inFlight) return existing.inFlight;
  const pending = Promise.resolve()
    .then(() => inspect(params))
    .then(inspected => {
      const checkedAt = Date.now();
      browseDiagnosticsCache.set(key, {
        value: {
          defaultWorkspace: inspected.defaultWorkspace,
          pathKind: inspected.pathKind,
          effective: inspected.published,
          entries: inspected.entries,
          limit: inspected.limit,
        },
        checkedAt,
        inFlight: null,
      });
      return browseDiagnosticsCache.get(key).value;
    })
    .catch(() => {
      const current = browseDiagnosticsCache.get(key);
      if (current) current.inFlight = null;
      return current?.value ?? null;
    });
  browseDiagnosticsCache.set(key, { ...existing, inFlight: pending });
  return pending;
}

export async function browseRootsOf(config, section, env = process.env, {
  targetKey = null,
  active = null,
  mainPid = null,
  waitDiagnostics = false,
  forceRefresh = false,
  inspect = inspectBrowseRoots,
} = {}) {
  if (!config || typeof config !== 'object') return null;
  const configured = configuredBrowseRootsState(config);
  const nativeSection = section && config[section] && typeof config[section] === 'object' ? config[section] : {};
  const snapshot = await readEndpointProfileSnapshot(stateDirOf(config));
  const key = browseDiagnosticsCacheKey(targetKey, configured.version, nativeSection.workspace, config.attachment_read_roots, env);
  const params = {
    config: { hub: { browseRoots: configured.roots }, attachment_read_roots: config.attachment_read_roots },
    native: { workspace: nativeSection.workspace, attachmentReadRoots: config.attachment_read_roots },
    env,
  };

  let entry = browseDiagnosticsCache.get(key);
  const fresh = Boolean(entry?.value && !forceRefresh && Date.now() - entry.checkedAt < BROWSE_DIAGNOSTICS_TTL_MS);
  if (!fresh) {
    const refresh = startBrowseDiagnosticsRefresh(key, params, inspect);
    if (waitDiagnostics) await refresh;
    entry = browseDiagnosticsCache.get(key);
  }

  const diagValue = entry?.value ?? null;
  const diagState = diagValue ? (entry?.inFlight ? 'refreshing' : 'ready') : 'pending';
  const defaultPathKind = snapshot?.pathKind ?? diagValue?.pathKind ?? (process.platform === 'win32' ? 'windows' : 'posix');
  const isCurrent = Boolean(
    snapshot
    && active === 'active'
    && (mainPid == null || snapshot.pid == null || snapshot.pid === mainPid)
  );

  return {
    configured: configured.roots,
    version: configured.version,
    invalid: configured.invalid,
    limit: diagValue?.limit ?? PROFILE_ROOTS_MAX,
    pathKind: defaultPathKind,
    defaultWorkspace: diagValue?.defaultWorkspace ?? snapshot?.defaultWorkspace ?? (typeof nativeSection.workspace === 'string' ? nativeSection.workspace : null),
    effective: diagValue?.effective ?? null,
    entries: diagValue?.entries ?? [],
    diagnostics: {
      state: diagState,
      checkedAt: entry?.checkedAt ? new Date(entry.checkedAt).toISOString() : null,
    },
    live: snapshot ? {
      browseRoots: snapshot.browseRoots,
      defaultWorkspace: snapshot.defaultWorkspace,
      syncedAt: snapshot.syncedAt,
      instanceId: snapshot.instanceId,
      isCurrent,
    } : null,
  };
}

// Asking the Harness whether it is signed in starts it once; cache the answer between refreshes.
const loginStatusCache = new Map();
// Version/install inspection is expensive and briefly takes the installation
// lock. Once an install identity is known, state polling reuses that snapshot;
// only explicit checks, path changes, and completed downloads/updates refresh
// it. Jobs and running state are still appended on every poll.
const updateInspectCache = new Map();
const TERMINAL_JOB_STATES = new Set(['succeeded', 'failed', 'blocked', 'cancelled']);
function updateJobInProgress(job) {
  if (!job) return false;
  if (!TERMINAL_JOB_STATES.has(job.state)) return true;
  const restoration = job.restoration?.state;
  return restoration === 'pending' || restoration === 'restoring'
    || (job.restore_managed === true && Array.isArray(job.restore_targets) && job.restore_targets.length > 0
      && !['succeeded', 'failed', 'skipped'].includes(restoration ?? ''));
}
function updateInspectKey(env, target, executable) {
  return `${env.HARNESSHUB_UPDATE_STATE_DIR ?? ''}\0${target.target}\0${executable}`;
}
function rememberUpdateInspect(env, target, executable, install) {
  if (!install?.install_id) return;
  updateInspectCache.set(updateInspectKey(env, { target }, executable),
    { at: Date.now(), install: structuredClone(install) });
}
export function forgetUpdateInspect(target = null) {
  if (target === null) { updateInspectCache.clear(); return; }
  for (const key of updateInspectCache.keys()) {
    if (key.includes(`\0${target}\0`)) updateInspectCache.delete(key);
  }
}
export function forgetLoginStatus(target) {
  loginStatusCache.delete(target);
  for (const key of loginStatusCache.keys()) {
    if (key.startsWith(`${target}\0`)) loginStatusCache.delete(key);
  }
}

async function loginStatusOf(target, env, serviceRunner = runService) {
  const lang = currentLang(null, env);
  const key = `${target}\0${lang}`;
  const cached = loginStatusCache.get(key);
  if (cached && Date.now() - cached.at < LOGIN_STATUS_TTL_MS) return cached.value;
  const value = parseLoginStatus((await serviceRunner([target, 'login-status'], '', { env, timeoutMs: 30000 })).output);
  loginStatusCache.set(key, { at: Date.now(), value });
  return value;
}

async function managerStatus(target, manager, env, serviceRunner = runService) {
  if (manager === 'windows' || manager === 'node') {
    const [status, log] = await Promise.all([
      serviceRunner([target.target, 'status', '--json'], '', { env, timeoutMs: 10000 }),
      serviceRunner([target.target, 'logs'], '', { env, timeoutMs: 10000 }),
    ]);
    let value = {};
    if (status.ok) {
      try { value = JSON.parse(status.output); } catch { /* keep status unknown */ }
    }
    const mainPid = Number.isSafeInteger(value.pid) && value.pid > 0 ? value.pid : null;
    return {
      active: value.active,
      sub: value.sub,
      exitStatus: value.exitStatus,
      autostart: value.autostart,
      mainPid,
      since: value.startedAt ?? value.since ?? null,
      unit: '',
      journalText: log.ok ? log.output : '',
      managedBy: value.managedBy ?? null,
      externalManaged: Boolean(value.externalManaged),
      managementHint: value.managementHint ?? null,
      legacyService: value.legacyService ?? null,
    };
  }
  const [show, journalText, unit] = await Promise.all([
    capture('systemctl', ['show', `${target.service}.service`, '-p', 'ActiveState', '-p', 'SubState', '-p', 'ExecMainStatus', '-p', 'MainPID', '-p', 'ActiveEnterTimestamp']),
    capture('journalctl', ['-u', `${target.service}.service`, '-n', '400', '--no-pager', '-o', 'cat']),
    readFile(target.unitFile, 'utf8').catch(() => ''),
  ]);
  const props = Object.fromEntries(show.split('\n').filter(Boolean).map(line => line.split(/=(.*)/s).slice(0, 2)));
  const parsedPid = Number.parseInt(props.MainPID ?? '', 10);
  const mainPid = Number.isSafeInteger(parsedPid) && parsedPid > 0 ? parsedPid : null;
  const sinceMs = Date.parse(props.ActiveEnterTimestamp ?? '');
  const procSince = await processStartedAtIso(mainPid);
  return { active: props.ActiveState, sub: props.SubState, exitStatus: props.ExecMainStatus, mainPid,
    since: procSince ?? (Number.isFinite(sinceMs) ? new Date(sinceMs).toISOString() : null),
    unit, journalText, managedBy: 'systemd', legacyService: null };
}

async function inspectTarget(target, integration, credentialSaved, env, manager, serviceRunner = runService, platform = process.platform, updatesFor = harnessUpdates) {
  const [managed, hasToken, secretsText, configText, proxyText] = await Promise.all([
    managerStatus(target, manager, env, serviceRunner),
    exists(path.join(target.configDir, 'token.env')),
    readFile(path.join(target.configDir, 'secrets.env'), 'utf8').catch(() => ''),
    readFile(path.join(target.configDir, 'config.json'), 'utf8').catch(() => ''),
    readFile(path.join(target.configDir, 'proxy.env'), 'utf8').catch(() => ''),
  ]);
  const { active, sub, exitStatus, autostart, mainPid, unit, journalText, managedBy, externalManaged, managementHint, legacyService } = managed;
  const procSince = await processStartedAtIso(mainPid);
  const since = manager === 'systemd' ? (procSince ?? managed.since ?? null) : (managed.since ?? procSince ?? null);
  let config = null;
  try {
    config = JSON.parse(configText);
  } catch { /* missing or hand-edited */ }
  const supportsFollow = config && integration.native.includes('follow');
  const follow = supportsFollow ? followOf(config) : null;
  const followingNativeHome = Boolean(follow && ['codex-app-server', 'claude-code'].includes(integration.name));
  const section = settingsSectionOf(integration.name);
  const names = envNames(secretsText);
  const configFile = path.join(target.configDir, 'config.json');
  const [sharedMcp, login, browseRoots] = await Promise.all([
    config ? readSharedMcpCache(config, { configFile }) : [],
    integration.login.length && !followingNativeHome ? loginStatusOf(target.target, env, serviceRunner) : null,
    config ? browseRootsOf(config, section, env, { targetKey: target.target, active, mainPid, waitDiagnostics: false }) : null,
  ]);
  const extensionSecrets = extensionSecretsOf(config, sharedMcp);
  const declaredSecrets = [...new Set([
    ...integration.secrets,
    ...extensionSecrets,
    ...(config?.hub?.token_env ? [config.hub.token_env] : []),
    ...(config?.hub?.credential_env ? [config.hub.credential_env] : []),
    ...(config?.[section]?.api_key_env ? [config[section].api_key_env] : []),
    ...(integration.name === 'antigravity' ? ['GEMINI_API_KEY', 'GOOGLE_API_KEY'] : []),
  ])];
  const customEnv = await readCustomEnvState(configFile, { declaredSecrets });
  const envSecretNames = new Set((customEnv?.entries ?? []).filter(entry => entry.secret).map(entry => entry.name));
  const secretNames = [...new Set([...integration.secrets, ...extensionSecrets])];
  const restart = await readRestartRequired(path.join(target.configDir, 'restart-required.json'));
  const mode = hasToken ? 'token' : credentialSaved ? 'discovery' : 'none';
  const journal = summarizeJournal(journalText);
  const restartRequired = restartRequiredFor(restart, since, active);
  const minimaxLoginPending = integration.name === 'minimax-code' && restart?.reason === 'login'
    && login?.state === 'signed_in' && (restartRequired || (active === 'failed'
      && journal.failure?.code === 'MINIMAX_AUTH_REQUIRED' && restart.at >= Date.parse(journal.failure.at)));
  const status = describeStatus({ active, sub, exitStatus, journal, mode, followingNativeHome, minimaxLoginPending });
  const connection = connectionSettings(config, section);
  const provider = programProviderForIntegration(integration.name);
  const executable = await resolveProgramExecutable(integration.name, config);
  let updates = null;
  if (provider && executable) {
    const manager = updatesFor(env, platform);
    const key = updateInspectKey(env, target, executable);
    const cached = updateInspectCache.get(key);
    if (cached) {
      updates = structuredClone(cached.install);
    } else {
      try {
        updates = await manager.inspect({
          harness: provider.harness, executable,
          running: { instances: active === 'active' ? 1 : 0, busy: active === 'active' },
        });
        if (updates?.install_id) rememberUpdateInspect(env, target.target, executable, updates);
      } catch (error) {
        // A real inspection failure without a cached install stays visible.
        updates = { install_id: null, error_code: error?.code ?? 'INSPECT_FAILED' };
      }
    }
    if (updates?.install_id) {
      const [jobs, instances, maintenance] = await Promise.all([
        manager.jobsForInstall(updates.install_id).catch(() => []),
        manager.instances({ installId: updates.install_id, serviceStopped: serviceIsStopped(active, mainPid) }).catch(() => null),
        manager.maintenanceState(updates.install_id).catch(() => ({ active: false, reason: null })),
      ]);
      updates.jobs = jobs;
      updates.instances = instances;
      // Version/install identity is cached, but maintenance, active-job and
      // running fields are dynamic. Refresh them from the lightweight local
      // records on every poll so releasing maintenance or finishing a job does
      // not leave the page permanently blocked.
      const activeJob = (jobs ?? []).find(updateJobInProgress) ?? null;
      updates.active_job = activeJob;
      updates.running = {
        ...(updates.running ?? {}),
        instances: active === 'active'
          ? Math.max(1, Number.isSafeInteger(instances?.alive) ? instances.alive : 0)
          : (Number.isSafeInteger(instances?.alive) ? instances.alive : 0),
        busy: active === 'active' || Boolean(instances?.busy || instances?.queued || instances?.background || instances?.waiting),
        maintenance: maintenance?.active === true,
        maintenance_reason: maintenance?.reason ?? null,
      };
      if (instances) {
        updates.running_version = instances.running_version ?? null;
        updates.running.version = instances.running_version ?? null;
      }
      if (activeJob) {
        const restoring = ['pending', 'restoring'].includes(activeJob.restoration?.state);
        updates.update = { ...(updates.update ?? {}), state: restoring ? 'restoring' : 'updating' };
      } else if (updates.update && ['updating', 'restoring', 'maintenance'].includes(updates.update.state)) {
        updates.update = {
          ...updates.update,
          state: updates.update.available ? 'available'
            : updates.installed_version && updates.candidate_version ? 'up_to_date' : 'unknown',
        };
      }
      // A completed update/download changes the installed entry. Drop the
      // stable snapshot so the next poll recognizes it; never drop it while a
      // job is still active.
      if (cached && (jobs ?? []).some(job =>
        !updateJobInProgress(job)
        && job.install_id === cached.install.install_id
        && Date.parse(job.updated_at ?? '') >= cached.at)) updateInspectCache.delete(key);
    }
  }
  return {
    target: target.target,
    service: target.service,
    instance: target.target.includes('@') ? target.target.split('@')[1] : null,
    active: active ?? 'unknown',
    mainPid: mainPid ?? null,
    autostart,
    mode,
    secrets: Object.fromEntries(secretNames.map(name => [name, names.has(name) || envSecretNames.has(name)])),
    extensionSecrets,
    configDir: target.configDir,
    dataDir: target.dataDir,
    restartRequired: restartRequired || minimaxLoginPending,
    restartReason: restartRequired || minimaxLoginPending ? restart.reason : null,
    // Installs from before 2026-10-24: the model key came from the Hub and the unit only read token.env.
    needsMigration: config?.dsh?.api_key_source === 'hub' || (unit !== '' && !unit.includes('service-env.sh') && !unit.includes('EnvironmentFile=-')),
    login,
    proxy: proxyOf(proxyText),
    // Units written before proxy.env existed; saving a proxy rewrites them.
    proxyReady: unit === '' || unit.includes('proxy.env'),
    customEnv,
    experimental: config?.experimental?.note ? (integration.experimental || config.experimental.note) : null,
    executable,
    workspace: config?.[section]?.workspace ?? null,
    hubUrl: typeof config?.hub?.base_url === 'string' ? config.hub.base_url : null,
    connectionVersion: connection?.version ?? null,
    browseRoots,
    settings: settingsOf(config, section),
    // The shared native_follow section (common/native-harness.mjs); detection runs on request only.
    nativeFollow: supportsFollow ? { follow: follow ?? null, invalid: follow === undefined, version: followVersion(config) } : null,
    extensions: extensionsOf(config),
    sharedMcp: { entries: sharedMcp, bindings: normalizeSharedBindings(config?.shared_mcp_bindings ?? {}), version: sharedBindingsVersion(config?.shared_mcp_bindings ?? {}) },
    status,
    updates,
    managedBy: managedBy ?? null,
    externalManaged: Boolean(externalManaged),
    managementHint: managementHint ?? null,
    legacyService: legacyService ?? null,
    lastEventAt: journal.last?.at ?? null,
  };
}

async function hubStatus(url) {
  try {
    const response = await fetch(`${url}/api/v1/meta`, { signal: AbortSignal.timeout(2000) });
    const body = await response.json();
    const meta = body.data ?? body;
    return { reachable: true, discovery: meta?.entries?.receiver_discovery === true, version: meta?.contract_version ?? null };
  } catch {
    return { reachable: false, discovery: false, version: null };
  }
}

export async function collectState(env = process.env, { supervisor = null, run = null, platform = process.platform, updatesFor = harnessUpdates } = {}) {
  return runWithLang(currentLang(null, env), async () => {
    const serviceRunner = run ?? (useLegacyManager(env) ? runService : createNodeRuntimeBridge({ supervisor, env, platform }).run);
    const described = parseDescribe((await serviceRunner(['describe'], '', { env, timeoutMs: 20000 })).output);
    const credentialSaved = described.credentialFile ? await exists(described.credentialFile) : false;
    const effectivePlatform = described.platform ?? platform;
    // The program registry carries the user-facing name; fall back to the stable
    // integration id so an adapter without a provider entry still shows up.
    const catalog = await loadProgramProviders(described.integrations.map(item => item.name), effectivePlatform);
    const displayNames = new Map(catalog.map(provider => [provider.integration, provider.display_name]));
    const [hub, integrations] = await Promise.all([
      hubStatus(described.hubUrl),
      Promise.all(described.integrations.map(async integration => ({
        name: integration.name,
        displayName: displayNames.get(integration.name) ?? null,
        description: integration.description,
        secrets: integration.secrets,
        login: integration.login,
        binVar: integration.binVar,
        experimental: integration.experimental,
        native: integration.native,
        targets: await Promise.all(integration.targets.map(target => inspectTarget(target, integration, credentialSaved, env, described.manager, serviceRunner, effectivePlatform, updatesFor))),
      }))),
    ]);
    const updateListing = await updatesFor(env, effectivePlatform).list({ entries: [] }).catch(() => null);
    const programs = await Promise.all(catalog.map(async provider => ({
      ...provider, managed_installs: await updatesFor(env, effectivePlatform).managedPrograms(provider.integration),
    })));
    const capabilities = described.manager === 'node'
      ? await inspectOptionalCapabilities({ env, platform: effectivePlatform })
      : null;
    const sharedPaths = resolveSharedPaths(env, { platform: effectivePlatform });
    const globalDeclared = [...new Set(integrations.flatMap(item => item.targets.flatMap(target => [
      ...Object.keys(target.secrets ?? {}),
      ...(target.extensionSecrets ?? []),
    ])))];
    const globalEnv = await readCustomEnvState(globalCustomEnvConfigFile(sharedPaths.sharedConfigDir), { declaredSecrets: globalDeclared });
    return {
      hub: { url: described.hubUrl, ...hub }, credentialSaved, systemd: described.systemd, manager: described.manager,
      platform: effectivePlatform, runtimeMode: supervisor?.mode ?? null, globalEnv,
      ...(capabilities ? { capabilities } : {}),
      terminalProxy: terminalProxyOf(env), integrations,
      updates: updateListing
        ? { allow_execute: updateListing.allow_execute, state_dir: updateListing.state_dir, jobs: updateListing.jobs, programs }
        : { allow_execute: false, jobs: { active: [], recent: [] }, programs },
    };
  });
}

// ----- actions -----------------------------------------------------------------
function badRequest(message) {
  return Object.assign(new Error(message), { status: 400 });
}

function oneLine(value, field) {
  if (typeof value !== 'string') throw badRequest(msg(`${field} 必须是文本。`, `${field} must be text.`));
  const text = value.trim();
  if (!text || /[\r\n]/.test(text)) throw badRequest(msg(`${field} 不能为空，也不能换行。`, `${field} cannot be empty or multi-line.`));
  return text;
}

/** Starts a long service.sh command (a sign-in) whose output the page follows. */
export function spawnService(args, env, script = SERVICE) {
  // stdin stays open: a sign-in that prints a link may read the authorization code back (Claude Code).
  return launchService(args, env, script, true);
}

export function createActions(options = {}) {
  const {
    env = process.env, platform = process.platform, supervisor = null,
    loginTimeoutMs = LOGIN_TIMEOUT_MS, providers = loadProgramProviders,
    programDownloader = (manager, request) => manager.downloadProgram(request), updateManager = harnessUpdates,
  } = options;
  const hasCustomRun = Object.prototype.hasOwnProperty.call(options, 'run') && options.run !== undefined;
  const hasCustomStart = Object.prototype.hasOwnProperty.call(options, 'start') && options.start !== undefined;
  const bridge = (!hasCustomRun && !useLegacyManager(env))
    ? createNodeRuntimeBridge({ supervisor, env, platform })
    : null;
  const run = hasCustomRun ? options.run : (bridge ? bridge.run : runService);
  const start = hasCustomStart ? options.start : (bridge ? bridge.start : spawnService);
  let chain = Promise.resolve();
  // One service.sh change at a time: two installs must not interleave their systemctl calls.
  const serial = operation => {
    const result = chain.then(operation, operation);
    chain = result.then(() => {}, () => {});
    return result;
  };
  const exec = (args, input, extra) => run(args, input, { env: extra ? { ...env, ...extra } : env });
  const sharedPaths = resolveSharedPaths(env, { platform });
  // Sign-ins in progress, one per target. Their output (a sign-in link and one-time code) lives
  // here only, for the page that started it; it is never logged or written anywhere.
  const logins = new Map();
  const updateRestorations = new Map();
  const programDownloads = new Map();
  let removingProgram = null;
  const terminalUpdate = state => ['succeeded', 'failed', 'blocked', 'cancelled'].includes(state);
  const pendingRestoration = job => job?.restore_managed === true &&
    Array.isArray(job.restore_targets) && job.restore_targets.length > 0 &&
    ['pending', 'restoring'].includes(job.restoration?.state);
  const rejectedBeforeJob = (code, output) => ({ ok: false, code, output, job_submitted: false });

  async function integrationOf(name) {
    const state = parseDescribe((await exec(['describe'], '')).output);
    const integration = state.integrations.find(item => item.name === name);
    if (!integration) throw badRequest(msg(`没有这个接入：${name}`, `Unknown integration: ${name}`));
    return { state, integration };
  }

  async function installedTarget(target) {
    if (typeof target !== 'string' || !TARGET.test(target)) throw badRequest(msg('目标名无效。', 'Invalid target name.'));
    const { integration } = await integrationOf(target.split('@')[0]);
    if (!integration.targets.some(item => item.target === target)) throw badRequest(msg(`${target} 还没有安装。`, `${target} is not installed yet.`));
    return integration;
  }

  // Both explicit removal and post-upgrade cleanup re-read the current
  // connections inside the same queue as installs and connection edits.
  async function removeProgram(integration, version, ownDownload = null) {
    const provider = programProviderForIntegration(integration, { platform });
    if (!provider) throw badRequest(msg('当前环境没有接入这个应用。', 'This integration is not available in the current environment.'));
    const { integration: current } = await integrationOf(integration);
    if ([...programDownloads.values()].some(item => item !== ownDownload && item.integration === integration && item.state === 'downloading'))
      throw badRequest(msg('程序正在下载或切换，请稍后重试。', 'Download or switch in progress. Try again later.'));
    removingProgram = integration;
    try {
      const references = [];
      for (const { target, configDir } of current.targets) {
        let config;
        try { config = JSON.parse(await readFile(path.join(configDir, 'config.json'), 'utf8')); }
        catch { throw badRequest(msg(`无法核实 ${target} 的程序位置，未删除。`, `Could not verify the program for ${target}. Nothing removed.`)); }
        const configured = config?.[provider.settings_section ?? provider.harness]?.executable;
        const resolved = await resolveProgramExecutable(integration, config);
        references.push({ target, executable: configured });
        if (resolved !== configured) references.push({ target, executable: resolved });
      }
      await updateManager(env, platform).removeManagedProgram({ integration, version, references });
      forgetUpdateInspect();
      const label = provider.display_name + ' ' + version;
      return { ok: true, output: msg(`已删除 ${label}。`, `Removed ${label}.`) };
    } finally {
      removingProgram = null;
    }
  }

  async function candidatesOf(name) {
    const text = (await exec([name, 'candidates'], '')).output;
    const found = text.split('\n').map(line => line.split('\t')).filter(([file]) => file &&
      (path.win32.isAbsolute(file) || path.posix.isAbsolute(file))).map(([file, label]) => ({ path: file, label: label ?? file }));
    const managed = programProviderForIntegration(name) ? await installedPrograms(updateManager(env, platform).stateDir, name) : [];
    const choices = new Map();
    for (const item of [...managed, ...found]) {
      if (!choices.has(item.path) && !await programPathMismatch(programProviderForIntegration(name)?.harness ?? name, item.path)) choices.set(item.path, item);
    }
    return [...choices.values()];
  }

  async function startLogin(target, method) {
    const activeLang = currentLang(null, env);
    const id = randomBytes(12).toString('base64url');
    const child = await start([target, 'login', method], { ...env, HARNESSHUB_NO_RESTART: '1', HARNESSHUB_RESTART_REASON: 'login' });
    const job = { id, target, done: false, closed: false, ok: false, output: '', child };
    child.stdin?.on('error', () => {});
    const append = chunk => {
      job.output = (job.output + String(chunk).replace(ANSI, '').replaceAll('\r', '')).slice(-LOGIN_OUTPUT_MAX);
    };
    const finish = (ok, note) => {
      if (job.done) return;
      clearTimeout(timer);
      job.done = true;
      job.ok = ok;
      try { child.stdin?.end(); } catch { /* already closed */ }
      if (note) append(`\n${note}\n`);
      forgetLoginStatus(target);
      // Keep the result around long enough for the page to read it, then forget it.
      setTimeout(() => logins.delete(id), 10 * 60 * 1000).unref();
    };
    const signal = name => {
      // The sign-in runs in its own process group: stop service.sh and the Harness it started.
      try { process.kill(-child.pid, name); } catch { try { child.kill(name); } catch { /* gone */ } }
    };
    job.stop = note => {
      signal('SIGTERM');
      // Anything still alive a few seconds later is killed; the job stays "running" until then.
      setTimeout(() => { if (!job.closed) signal('SIGKILL'); }, 5000).unref?.();
      finish(false, note);
    };
    const timer = setTimeout(() => runWithLang(activeLang, () => job.stop(msg('登录超时，已停止。', 'Sign-in timed out and stopped.', activeLang))), loginTimeoutMs);
    timer.unref?.();
    child.stdout.on('data', append);
    child.stderr.on('data', append);
    child.on('error', () => runWithLang(activeLang, () => finish(false, msg('无法启动登录。', 'Failed to start sign-in.', activeLang))));
    child.on('close', code => { job.closed = true; finish(code === 0); });
    logins.set(id, job);
    return job;
  }

  /** Runs steps in order and stops at the first failure; the outputs are joined for the page. */
  async function steps(list) {
    const outputs = [];
    for (const [args, input, extra] of list) {
      const result = await exec(args, input, extra);
      if (result.output) outputs.push(result.output);
      if (!result.ok) return { ok: false, output: outputs.join('\n') };
    }
    return { ok: true, output: outputs.join('\n') };
  }

  /** All key names this instance may edit, including extension references. */
  async function declaredSecretNamesFor(target, integration) {
    const configFile = path.join(target.configDir, 'config.json');
    let config = null;
    try { config = JSON.parse(await readFile(configFile, 'utf8')); } catch { /* defaults */ }
    const shared = config ? await readSharedMcpCache(config, { configFile }) : [];
    return [
      ...new Set([
        ...integration.secrets,
        ...extensionSecretsOf(config, shared),
        ...(config?.hub?.token_env ? [config.hub.token_env] : []),
        ...(config?.hub?.credential_env ? [config.hub.credential_env] : []),
        ...(config?.dsh?.api_key_env ? [config.dsh.api_key_env] : []),
        ...(integration.name === 'antigravity' ? ['GEMINI_API_KEY', 'GOOGLE_API_KEY'] : []),
      ]),
    ];
  }

  /**
   * Keys and secret environment entries share one editable source. Saving a key from the Keys
   * section updates the instance's secret custom-env entries and removes the legacy secrets.env
   * copy, so a stale duplicate can never shadow the value the page just showed as saved.
   */
  async function saveInstanceKey(target, integration, name, value) {
    const allowed = new Set([...integration.secrets, ...await declaredSecretNamesFor(target, integration)]);
    if (!allowed.has(name)) {
      throw badRequest(msg(`${integration.name} 没有声明密钥 ${name}。`, `${integration.name} does not declare key ${name}.`));
    }
    const configFile = path.join(target.configDir, 'config.json');
    const state = await readCustomEnvState(configFile);
    const entries = state.entries
      .filter(entry => entry.name !== name)
      .map(entry => (entry.secret
        ? { name: entry.name, secret: true, keep: true }
        : { name: entry.name, secret: false, value: entry.value }));
    if (value) entries.push({ name, secret: true, value });
    const declaredSecrets = await declaredSecretNamesFor(target, integration);
    await saveCustomEnv(configFile, state.version, { entries }, { declaredSecrets });
    const secretsFile = path.join(target.configDir, 'secrets.env');
    const secretsMap = await readEnvFile(secretsFile);
    if (Object.hasOwn(secretsMap, name)) {
      delete secretsMap[name];
      await writeEnvFile(secretsFile, secretsMap, 0o600);
    }
    await markRestartRequired(path.join(target.configDir, 'restart-required.json'), 'secret');
    return { ok: true, target: target.target, key: name, saved: Boolean(value) };
  }

  function secretSteps(target, integration, secrets) {
    const list = [];
    for (const [name, value] of Object.entries(secrets ?? {})) {
      if (value === undefined || value === null || value === '') continue;
      if (!SECRET_NAME.test(name) || !integration.secrets.includes(name)) throw badRequest(msg(`${integration.name} 没有声明密钥 ${name}。`, `${integration.name} does not declare key ${name}.`));
      list.push([[target, 'secret', name], `${oneLine(value, name)}\n`]);
    }
    return list;
  }

  async function updateContext(targetName, candidateVersion = null, { freshProbe = false } = {}) {
    if (typeof targetName !== 'string' || !TARGET.test(targetName)) throw badRequest(msg('目标名无效。', 'Invalid target name.'));
    const { state, integration } = await integrationOf(targetName.split('@')[0]);
    const target = integration.targets.find(item => item.target === targetName);
    if (!target) throw badRequest(msg(`${targetName} 还没有安装。`, `${targetName} is not installed yet.`));
    const configText = await readFile(path.join(target.configDir, 'config.json'), 'utf8').catch(() => '');
    let config = null;
    try { config = JSON.parse(configText); } catch { /* missing or hand-edited */ }
    const provider = programProviderForIntegration(integration.name);
    if (!provider) throw badRequest(msg('当前接入没有可用的程序更新实现。', 'No program updater is available for this integration.'));
    const executable = await resolveProgramExecutable(integration.name, config);
    if (!executable) throw badRequest(msg('这个实例还没有选择 Harness 程序。', 'No Harness executable is configured for this instance.'));
    const manager = updateManager(env, platform);
    const managed = await managerStatus(target, state.manager, env, exec);
    const install = await manager.inspect({
      harness: provider.harness, executable,
      running: { instances: managed.active === 'active' ? 1 : 0, busy: managed.active === 'active' },
      candidateVersion, freshProbe,
    });
    if (!install.install_id) throw badRequest(msg('无法识别这个安装入口。', 'Unable to identify this installation entry point.'));
    return { state, integration, target, harness: provider.harness, executable, manager, managed, install };
  }

  async function programUpdateOwnsTarget(targetName, integration) {
    const target = integration.targets.find(item => item.target === targetName);
    const provider = programProviderForIntegration(integration.name);
    if (!target || !provider) return false;
    const text = await readFile(path.join(target.configDir, 'config.json'), 'utf8').catch(() => '');
    let config;
    try { config = JSON.parse(text); } catch { return false; }
    const executable = await resolveProgramExecutable(integration.name, config);
    if (!executable) return false;
    const manager = updateManager(env, platform);
    const maintenance = await manager.maintenanceStateFor({ harness: provider.harness, executable });
    if (maintenance.active && String(maintenance.reason ?? '').startsWith('update:')) return true;
    if (!maintenance.install_id) return false;
    const listing = await manager.list({ entries: [] });
    return (listing.jobs?.active ?? []).some(job => job.install_id === maintenance.install_id);
  }

  // The browser may reload or lose its response while a long npm job is running.
  // Restoring the previously running service(s) belongs to the local server, not
  // the lifetime of the page that confirmed the update.
  function scheduleUpdateRestoration(manager, job) {
    if (!pendingRestoration(job) || updateRestorations.has(job.job_id)) return;
    const activeLang = currentLang(null, env);
    const id = job.job_id;
    const work = runWithLang(activeLang, async () => {
      const final = await manager.waitFor(id);
      if (!terminalUpdate(final?.state) || !pendingRestoration(final)) return;
      const version = final.recovery?.installed_version;
      if (final.recovery?.safe_to_restore !== true || typeof version !== 'string' ||
        ![final.from_version, final.to_version].includes(version)) {
        await manager.setRestoration(id, { state: 'skipped', message: msg('安装入口和版本尚未验证，不启动接收端。', 'Install entry and version unverified; receivers not restarted.', activeLang),
          targets: final.restore_targets.map(target => ({ target, state: 'skipped', code: 'INSTALL_UNVERIFIED' })) });
        return;
      }
      await manager.setRestoration(id, { state: 'restoring' });
      const targets = await serial(async () => {
        const results = [];
        for (const target of final.restore_targets) {
          try {
            const context = await updateContext(target, null, { freshProbe: true });
            const active = context.install.active_job;
            const maintenance = await manager.maintenanceState(final.install_id);
            if (context.install.install_id !== final.install_id || context.install.probed_version !== version ||
              (context.install.source === 'npm-global' && context.install.manifest_version !== version) ||
              maintenance.active || (active && (active.job_id !== id || !terminalUpdate(active.state)))) {
              results.push({ target, state: 'failed', code: 'INSTALL_UNVERIFIED' }); continue;
            }
            if (context.managed.active === 'active') {
              results.push({ target, state: 'succeeded' }); continue;
            }
            if (!serviceIsStopped(context.managed.active, context.managed.mainPid)) {
              results.push({ target, state: 'failed', code: 'SERVICE_STATE_UNCONFIRMED' }); continue;
            }
            const started = await exec([target, 'start'], '');
            if (!started.ok) {
              results.push({ target, state: 'failed', code: 'SERVICE_START_FAILED' }); continue;
            }
            const deadline = Date.now() + 30000;
            let activeStatus = false;
            do {
              const fresh = await managerStatus(context.target, context.state.manager, env, exec);
              if (fresh.active === 'active') { activeStatus = true; break; }
              if (fresh.active === 'failed') break;
              if (Date.now() < deadline) await new Promise(resolve => setTimeout(resolve, 500));
            } while (Date.now() < deadline);
            results.push(activeStatus ? { target, state: 'succeeded' } : { target, state: 'failed', code: 'SERVICE_START_UNCONFIRMED' });
          } catch {
            results.push({ target, state: 'failed', code: 'RESTORE_CHECK_FAILED' });
          }
        }
        return results;
      });
      const succeeded = targets.every(target => target.state === 'succeeded');
      await manager.setRestoration(id, {
        state: succeeded ? 'succeeded' : 'failed', targets,
        message: succeeded
          ? msg('原运行接收端已恢复。', 'Previously running receivers restored.', activeLang)
          : msg('部分接收端未能安全恢复，请查看各目标状态。', 'Some receivers could not be safely restored; check target status.', activeLang),
      });
    }).catch(async () => {
      await manager.setRestoration(id, { state: 'failed', message: msg('恢复接收端的回执未确认。', 'Receiver restoration receipt unconfirmed.', activeLang) }).catch(() => {});
    }).finally(() => updateRestorations.delete(id));
    updateRestorations.set(id, work);
  }

  // Also recover a persisted terminal restore plan when the management server
  // is opened again. A still-running installation is never restarted here.
  let restorationScan = null;
  let restorationScannedAt = 0;
  function resumeUpdateRestorations() {
    if (restorationScan || Date.now() - restorationScannedAt < 3000) return restorationScan;
    const manager = updateManager(env, platform);
    restorationScan = (async () => {
      // Reconcile only abandoned workers. A persisted/live npm process or an
      // owned install lock must remain active; never resume an install merely
      // because a page reconnects.
      if (typeof manager.reconcile === 'function') await manager.reconcile({ resume: false, staleMs: 2000 });
      const listing = await manager.list({ entries: [] });
      const jobs = [...(listing.jobs?.active ?? []), ...(listing.jobs?.recent ?? [])];
      for (const job of jobs) if (terminalUpdate(job.state)) scheduleUpdateRestoration(manager, job);
    })().catch(() => {}).finally(() => {
      restorationScannedAt = Date.now();
      restorationScan = null;
    });
    return restorationScan;
  }

  return {
    resumeUpdateRestorations,
    harnessUpdateCheck: async body => {
      const context = await updateContext(body.target);
      const checked = await context.manager.check({
        installId: context.install.install_id,
        harness: context.harness,
        executable: context.executable,
        running: { instances: context.managed.active === 'active' ? 1 : 0, busy: context.managed.active === 'active' },
      });
      rememberUpdateInspect(env, context.target.target, context.executable, checked.install);
      return checked;
    },

    harnessUpdateCheckAll: async () => {
      const described = parseDescribe((await exec(['describe'], '')).output);
      const entries = [];
      for (const integration of described.integrations) {
        for (const target of integration.targets) {
          const configText = await readFile(path.join(target.configDir, 'config.json'), 'utf8').catch(() => '');
          let config = null;
          try { config = JSON.parse(configText); } catch { /* invalid */ }
          const provider = programProviderForIntegration(integration.name);
          const executable = await resolveProgramExecutable(integration.name, config);
          if (!provider || !executable) continue;
          const managed = await managerStatus(target, described.manager, env, exec);
          entries.push({
            target: target.target, harness: provider.harness, executable,
            running: { instances: managed.active === 'active' ? 1 : 0, busy: managed.active === 'active' },
          });
        }
      }
      const manager = updateManager(env, platform);
      const checked = await manager.checkAll({ entries });
      const managed = await Promise.all(described.integrations.filter(item => programProviderForIntegration(item.name)).map(async item => {
        try {
          await manager.managedPrograms(item.name, { check: true });
          return null;
        } catch (error) {
          return { target: item.name, ok: false, error: { code: error.code ?? 'CHECK_FAILED', message: msg('无法检查管理页安装的 CLI 版本。', 'Failed to check CLI version installed via console.') } };
        }
      }));
      const failures = managed.filter(Boolean);
      forgetUpdateInspect();
      const byTarget = new Map(entries.map(entry => [entry.target, entry]));
      for (const result of checked.results) {
        if (!result.ok || !result.install?.install_id) continue;
        const entry = byTarget.get(result.target);
        if (entry) rememberUpdateInspect(env, entry.target, entry.executable, result.install);
      }
      return { ...checked, ok: checked.ok && !failures.length, results: [...checked.results, ...failures] };
    },

    harnessUpdateAllow: async body => {
      if (typeof body.allow !== 'boolean') throw badRequest(msg('allow 必须是布尔值。', 'allow must be a boolean.'));
      return updateManager(env, platform).setAllowExecute(body.allow, { actor: 'ui' });
    },

    harnessUpdateMaintenance: async body => {
      if (typeof body.active !== 'boolean') throw badRequest(msg('active 必须是布尔值。', 'active must be a boolean.'));
      const context = await updateContext(body.target);
      const active = body.active;
      const reason = body.reason != null ? oneLine(body.reason, msg('维护原因', 'Maintenance reason')) : active ? 'ui:maintenance' : null;
      const marked = await context.manager.maintenanceState(context.install.install_id);
      // A different page, or a stale finally block, must not clear or overwrite the
      // accepted installation's maintenance flag (including an unverified recovery).
      if (context.install.active_job || marked.active && (
        String(marked.reason ?? '').startsWith('update:') ||
        reason != null && marked.reason !== reason
      )) return rejectedBeforeJob('INSTALL_BUSY', msg('这份安装已有另一项维护或恢复任务，未变更维护状态。', 'This installation already has another maintenance or restoration task; maintenance state unchanged.'));
      const maintenance = await context.manager.maintenance({
        installId: context.install.install_id,
        active,
        reason: active ? reason : null,
      });
      // The UI gates the idle/stop phase on an explicit successful API receipt.
      // A persisted maintenance state by itself has no `ok` field.
      return { ok: true, ...maintenance };
    },

    harnessUpdateRequest: async body => {
      if (body.execute !== true) {
        return rejectedBeforeJob('EXPLICIT_AUTHORIZATION_REQUIRED', msg('本次更新没有明确的确认授权，未提交。', 'Explicit update confirmation is required; request not submitted.'));
      }
      let context, toVersion, restoreTargets, checkedTargets, runningProvider;
      // Only errors before calling manager.request can affirm that no job was
      // submitted. After submission a lost response remains a requestId query.
      try {
        toVersion = oneLine(body.toVersion, msg('目标版本', 'Target version'));
        context = await updateContext(body.target, toVersion);
        if (body.requestId && typeof context.manager.status === 'function') {
          const previous = await context.manager.status({ requestId: body.requestId }).catch(error => {
            if (error?.code === 'JOB_NOT_FOUND') return null;
            throw error;
          });
          if (previous?.job) {
            const job = previous.job;
            if (job.install_id !== context.install.install_id || job.to_version !== toVersion)
              return rejectedBeforeJob('REQUEST_ID_CONFLICT', msg('此前的更新请求不属于这份安装或目标版本。', 'Prior update request does not match this install or target version.'));
            scheduleUpdateRestoration(context.manager, job);
            return { ok: true, replay: true, job, restore_managed: job.restore_managed === true };
          }
        }
        if (context.install.active_job) return rejectedBeforeJob('INSTALL_BUSY', msg('这份安装仍在更新或恢复中，未重复提交。', 'This installation is still updating or restoring; duplicate request skipped.'));
        if (context.install.update?.available !== true)
          return rejectedBeforeJob('UP_TO_DATE', msg('候选版本不高于当前安装或安装不可更新，未提交更新。', 'Candidate version is not newer or installation is not updatable; request not submitted.'));
        const maintenance = await context.manager.maintenanceState(context.install.install_id);
        if (maintenance.active && (String(maintenance.reason ?? '').startsWith('update:') ||
          body.requestId && maintenance.reason !== `ui:${body.requestId}`))
          return rejectedBeforeJob('INSTALL_BUSY', msg('这份安装由另一项维护任务占用，未提交更新。', 'This installation is held by another maintenance task; request not submitted.'));
        if (body.restoreTargets !== undefined) {
          if (!Array.isArray(body.restoreTargets) || body.restoreTargets.some(target => typeof target !== 'string' || !TARGET.test(target)))
            return rejectedBeforeJob('INVALID_RESTORE_TARGETS', msg('原运行接收端列表无效，未提交更新。', 'Invalid restore targets list; request not submitted.'));
          restoreTargets = [...new Set(body.restoreTargets)];
        }
        const targets = new Map([[context.target.target, context]]);
        for (const target of restoreTargets ?? []) {
          if (targets.has(target)) continue;
          const other = await updateContext(target);
          if (other.install.install_id !== context.install.install_id)
            return rejectedBeforeJob('RESTORE_TARGET_MISMATCH', msg('原运行接收端不属于选定的同一物理安装，未提交更新。', 'Restore target does not belong to the selected installation; request not submitted.'));
          targets.set(target, other);
        }
        checkedTargets = [...targets.values()];
        runningProvider = async () => {
          const statuses = await Promise.all(checkedTargets.map(item => managerStatus(item.target, item.state.manager, env, exec)));
          const stopped = statuses.every(item => serviceIsStopped(item.active, item.mainPid));
          const instances = await context.manager.instances({ installId: context.install.install_id, serviceStopped: stopped });
          return {
            busy: !stopped || instances.busy, instances: instances.alive, queued: instances.queued,
            background: instances.background, waiting: instances.waiting,
            confirmed_idle: stopped && instances.confirmed_idle,
          };
        };
        const running = await runningProvider();
        if (running.busy || !running.confirmed_idle || running.instances > 0)
          return rejectedBeforeJob('SERVICE_STOP_REQUIRED', msg('服务或实例未确认停止（只接受 inactive/failed 且 alive=0），未提交更新。', 'Service or instances not confirmed stopped (requires inactive/failed and alive=0); request not submitted.'));
      } catch (error) {
        return rejectedBeforeJob(error?.code ?? 'UPDATE_PREFLIGHT_FAILED', error?.status ? error.message : msg('更新前置核验失败，未提交更新任务。', 'Update preflight verification failed; request not submitted.'));
      }
      let result;
      try { result = await context.manager.request({
        installId: context.install.install_id,
        executable: context.executable,
        toVersion,
        expectedInstalledVersion: body.expectedInstalledVersion ?? context.install.installed_version,
        requestId: body.requestId,
        ...(restoreTargets !== undefined ? { restoreTargets } : {}),
        execute: true,
        waitForIdle: true,
        running: { instances: 0, busy: false },
        runningProvider,
        idleTimeoutMs: 10 * 60 * 1000,
      }); } catch (error) {
        // A lock/version conflict can race the preflight. Recover a persisted
        // request before deciding that this failure happened before submission.
        const beforeSubmission = new Set(['INVALID_ARGUMENT','UNKNOWN_INSTALL','INSTALL_CHANGED','UNSUPPORTED_SOURCE',
          'INSTALL_BUSY','INSTALL_BUSY_RUNNING','VERSION_CONFLICT','ENTRY_MISSING','INVALID_EXECUTABLE','INSTALL_UNVERIFIED']);
        let knownAbsent = !body.requestId;
        if (body.requestId) {
          try {
            const recovered = await context.manager.status({ requestId: body.requestId });
            if (recovered?.job?.install_id === context.install.install_id && recovered.job.to_version === toVersion) {
              scheduleUpdateRestoration(context.manager, recovered.job);
              return { ok: true, replay: true, job: recovered.job, restore_managed: recovered.job.restore_managed === true };
            }
          } catch (lookup) { knownAbsent = lookup?.code === 'JOB_NOT_FOUND'; }
        }
        if (knownAbsent && beforeSubmission.has(error?.code))
          return rejectedBeforeJob(error.code, error.message);
        throw error;
      }
      scheduleUpdateRestoration(context.manager, result.job);
      return { ok: true, ...result, restore_managed: result.job?.restore_managed === true };
    },

    harnessUpdateCancel: async body => {
      const jobId = oneLine(body.jobId, msg('任务 ID', 'Job ID'));
      return updateManager(env, platform).cancel({ jobId });
    },

    programProxy: async () => ({ ok: true, ...await readProgramProxy(updateManager(env, platform).stateDir, env) }),

    setProgramProxy: async body => ({ ok: true, ...await setProgramProxy(updateManager(env, platform).stateDir, body, env) }),

    programDownloads: () => [...programDownloads.values()].map(({ result, ...download }) => ({ ...download })),

    programDownloadProgress: requestId => {
      const entry = programDownloads.get(requestId);
      if (!entry) return { ok: false, code: 'DOWNLOAD_NOT_FOUND', output: msg('没有这次下载的进度记录。', 'No progress record found for this download.') };
      const { result, ...download } = entry;
      return { ok: true, download: { ...download } };
    },

    harnessProgramRemove: body => serial(async () => {
      if (body.execute !== true) throw badRequest(msg('请明确确认删除此版本。', 'Confirm removal of this version.'));
      return removeProgram(body.integration, body.version);
    }),

    harnessProgramDownload: async body => {
      const activeLang = currentLang(null, env);
      // Windows uses the same fixed official sources and verified install
      // pipeline as Linux/WSL (npm tarball or the Antigravity Windows release).
      const integration = oneLine(body.integration, msg('接入', 'Integration', activeLang));
      const sourceId = oneLine(body.sourceId, msg('下载来源', 'Download source', activeLang));
      const autoInstall = body.autoInstall === true;
      if (body.execute !== true) {
        return { ok: false, code: 'EXPLICIT_AUTHORIZATION_REQUIRED', output: msg('本次下载没有明确的确认授权，未执行。', 'Explicit confirmation required; download skipped.', activeLang) };
      }
      const described = parseDescribe((await exec(['describe'], '')).output);
      if (!described.integrations.some(item => item.name === integration)) {
        throw badRequest(msg('当前环境没有接入这个应用。', 'This integration is not available in the current environment.', activeLang));
      }
      const available = await providers(described.integrations.map(item => item.name), platform);
      const match = findProgramDownload(available, integration, sourceId);
      if (!match) {
        return { ok: false, code: 'PROGRAM_SOURCE_NOT_FOUND', output: msg('这个下载来源不在当前接入的固定来源里。', 'This download source is not in the fixed catalog for this integration.', activeLang) };
      }
      const manager = updateManager(env, platform);
      if (removingProgram === integration) throw badRequest(msg('程序正在删除，请稍后重试。', 'Removal in progress. Try again later.'));
      const upgrade = body.upgrade ?? null;
      const nativeCli = (integration === 'antigravity' && sourceId === 'cli')
        || (upgrade && programProviderForIntegration(integration)?.standalone?.sourceId === sourceId);
      if (upgrade !== null && (!autoInstall || typeof upgrade !== 'object'))
        throw badRequest(msg('切换版本需要确认安装主程序。', 'Version switching requires confirmed program installation.'));
      const upgradeKey = upgrade && createHash('sha256').update(JSON.stringify(upgrade)).digest('hex');
      if (autoInstall && (!body.requestId || !(nativeCli || (match.source.kind === 'npm-package' && match.source.component_id === 'program'))))
        throw badRequest(msg('自动安装需要下载请求 ID 和当前接入的 CLI 来源。', 'Auto-install requires a request ID and the integration CLI source.', activeLang));
      // Old callers can still use the simple request/response contract. The current
      // UI supplies a per-download ID so read-only progress survives a page reload.
      if (body.requestId === undefined) return programDownloader(manager, { integration, sourceId, execute: true });
      const requestId = oneLine(body.requestId, msg('下载请求 ID', 'Download request ID', activeLang));
      if (!/^[a-zA-Z0-9_-]{1,100}$/.test(requestId)) throw badRequest(msg('下载请求 ID 无效。', 'Invalid download request ID.', activeLang));
      const previous = programDownloads.get(requestId);
      if (previous) {
        if (previous.integration !== integration || previous.source_id !== sourceId || previous.autoInstall !== autoInstall
          || previous.upgradeKey !== upgradeKey)
          return { ok: false, code: 'REQUEST_ID_CONFLICT', output: msg('下载请求 ID 与原操作不一致。', 'Download request ID does not match the original operation.', activeLang) };
        if (previous.state === 'downloading') return { ok: false, code: 'DOWNLOAD_IN_PROGRESS', output: msg('这次下载仍在进行，请查看进度。', 'Download still in progress; check progress.', activeLang) };
        return previous.result ?? { ok: false, output: msg('这次下载没有完成。', 'This download did not finish.', activeLang) };
      }
      if ([...programDownloads.values()].some(item => item.state === 'downloading' && item.integration === integration && item.source_id === sourceId))
        return { ok: false, code: 'DOWNLOAD_IN_PROGRESS', output: msg('已有同一来源的下载正在进行，请查看进度。', 'A download for this source is already in progress; check progress.', activeLang) };
      const now = () => new Date().toISOString();
      const entry = { request_id: requestId, integration, source_id: sourceId, autoInstall, state: 'downloading', updated_at: now(), progress: null };
      Object.defineProperty(entry, 'upgradeKey', { value: upgradeKey });
      programDownloads.set(requestId, entry);
      const reportProgress = progress => {
        entry.progress = progress;
        entry.phase = progress.phase;
        if (progress.bytes_per_second > 0) entry.last_transfer = progress;
        entry.updated_at = now();
      };
      const finished = [...programDownloads.values()].filter(item => item.state !== 'downloading');
      for (const old of finished.slice(0, Math.max(0, finished.length - 40))) programDownloads.delete(old.request_id);
      try {
        const plan = upgrade ? await prepareUpgrade(manager, described.integrations.find(item => item.name === integration), upgrade, sourceId) : null;
        if (plan) entry.from_version = plan.from.version;
        if (plan?.standalone) {
          const file = await manager.installStandalone(plan, reportProgress);
          plan.installed = { path: file, version: plan.toVersion };
        }
        let result = autoInstall && (nativeCli || plan?.installed) ? { ok: true } : await programDownloader(manager, { integration, sourceId, execute: true,
          onProgress: reportProgress });
        if (autoInstall && result?.ok) {
          let archive;
          if (!nativeCli && !plan?.installed) {
            if (result.kind !== 'npm-package' || !result.file_path || !result.version) throw badRequest(msg('下载回执缺少程序包位置或版本。', 'Download receipt missing package path or version.', activeLang));
            if (plan && result.version !== plan.toVersion) throw badRequest(msg('候选版本已变化，请重新检查更新。', 'Candidate changed. Check for updates again.'));
            archive = { id: path.basename(path.dirname(result.file_path)), version: result.version };
            entry.file_path = result.file_path;
            entry.phase = 'installing';
          }
          entry.updated_at = now();
          const version = plan?.installed?.version ?? await manager.installProgram({ integration, ...archive, onProgress: reportProgress });
          if (plan) {
            if (version !== plan.toVersion) throw badRequest(msg('安装版本与确认版本不同，未切换。', 'Installed version differs from confirmation. No switch made.'));
            entry.version = version;
            const status = instance => managerStatus(instance, described.manager, env, exec);
            const { restarted, installId } = await switchUpgrade(plan, {
              manager, requestId, exec, serial, status, nodeSupervisor: described.manager === 'node',
              phase: phase => { entry.phase = phase; entry.progress = null; entry.updated_at = now(); },
            });
            result = { ok: true, kind: 'switched', version, output: msg(
              `已将 ${plan.receivers.length} 个接收端切换到 ${version}。`,
              `Switched ${plan.receivers.length} receiver(s) to ${version}.`, activeLang) };
            if (!plan.standalone && restarted.length) {
              // Switching succeeded. Cleanup failure must not trigger rollback
              // or turn this into a failed download.
              try {
                const cleanup = await serial(async () => {
                  const services = await Promise.all(restarted.map(status));
                  const { instances } = await manager.instances({ installId });
                  if (!services.every(service => service.active === 'active' && service.mainPid &&
                    instances.some(worker => !worker.stale && worker.pid === service.mainPid &&
                      worker.activity !== 'starting' && worker.running_version === version))) {
                    return { output: msg('未确认新版运行版本，已保留旧版。', 'Running version unconfirmed. Previous version retained.', activeLang) };
                  }
                  return removeProgram(integration, plan.from.version, entry);
                });
                result.output += ' ' + cleanup.output;
              } catch (error) {
                result.output += ' ' + (error.status ? error.message : msg('旧版清理未完成。', 'Previous version cleanup incomplete.', activeLang));
              }
            }
          } else {
            result = { ok: true, kind: 'installed', version, output: msg(`${match.provider.display_name} ${version} 已安装，可在「添加接收端」中选择。`, `${match.provider.display_name} ${version} installed; selectable under Add Receiver.`, activeLang) };
          }
        }
        entry.result = result;
        entry.state = result?.ok === true ? 'succeeded' : 'failed';
        if (entry.state === 'succeeded') forgetUpdateInspect();
        if (entry.state === 'succeeded') {
          for (const key of ['kind','file_path','version','size_bytes','url']) if (result[key] !== undefined) entry[key] = result[key];
        } else entry.error = { code: result?.code ?? 'DOWNLOAD_FAILED', message: msg('下载没有完成。', 'Download did not finish.', activeLang) };
        entry.updated_at = now();
        return result;
      } catch (error) {
        entry.state = 'failed';
        entry.updated_at = now();
        if (entry.version) forgetUpdateInspect();
        entry.error = { code: error?.code ?? 'DOWNLOAD_FAILED', message: error.status ? error.message
          : upgrade ? msg('更新或切换未完成，请检查实例状态。', 'Update or switch incomplete. Check receiver status.', activeLang)
            : msg('下载或安装未完成。', 'Download or installation did not finish.', activeLang) };
        throw error;
      }
    },

    credential: body => serial(async () => {
      const credential = oneLine(body.credential, msg('接收端凭证', 'Receiver credential'));
      const saved = await exec(['credential'], `${credential}\n`);
      if (!saved.ok) return saved;
      // Instances without a token announce with the credential. Keep running processes on the old
      // value and mark them for a manual restart so the page never claims the new credential is live.
      const state = parseDescribe((await exec(['describe'], '')).output);
      const outputs = [saved.output];
      for (const integration of state.integrations) {
        for (const target of integration.targets) {
          if (await exists(path.join(target.configDir, 'token.env'))) continue;
          await markRestartRequired(path.join(target.configDir, 'restart-required.json'), 'credential');
          outputs.push(msg(`${target.target} 已标记为待重启。`, `${target.target} marked for restart.`));
        }
      }
      return { ok: true, output: outputs.filter(Boolean).join('\n') };
    }),

    install: body => serial(async () => {
      const { integration, state } = await integrationOf(body.integration);
      let target = integration.name;
      if (body.instance) {
        if (typeof body.instance !== 'string' || !INSTANCE.test(body.instance)) throw badRequest(msg('实例名只能用小写字母、数字和 -。', 'Instance name may only contain lowercase letters, digits, and -.'));
        target = `${integration.name}@${body.instance}`;
      }
      if (integration.experimental && body.acceptExperimental !== true) throw badRequest(msg(`${integration.name} 是实验性接入，需要先确认。`, `${integration.name} is an experimental integration and requires confirmation.`));
      let hubUrl;
      try { hubUrl = normalizeHubUrl(body.hubUrl?.trim() || state.hubUrl); }
      catch { throw badRequest(msg('请输入有效的 HTTP 或 HTTPS Hub 地址。', 'Enter a valid HTTP or HTTPS Hub URL.')); }
      const customHub = hubUrl !== normalizeHubUrl(state.hubUrl);
      if (customHub && !body.token) throw badRequest(msg('请填写这个 Hub 签发的接入 Token。', 'Enter the access token issued by this Hub.'));
      const extra = { HUB_URL: hubUrl };
      if (!body.bin && integration.binVar && programProviderForIntegration(integration.name)) {
        const managed = await installedPrograms(updateManager(env, platform).stateDir, integration.name);
        if (managed.length === 1) extra[integration.binVar] = managed[0].path;
      }
      if (body.bin) {
        if (!integration.binVar) throw badRequest(msg(`${integration.name} 不能选择 Harness 程序。`, `${integration.name} does not support choosing a Harness executable.`));
        const program = oneLine(body.bin, msg('Harness 程序位置', 'Harness executable path'));
        const candidates = await candidatesOf(integration.name);
        if (candidates.some(item => item.path === program)) extra[integration.binVar] = program;
        else {
          const resolved = await exec([integration.name, 'resolve-program', program], '');
          if (!resolved.ok) throw badRequest(resolved.output || msg('指定位置没有找到可运行的 Harness 程序。', 'No runnable Harness executable found at the specified location.'));
          const executable = resolved.output.trim();
          if (!path.win32.isAbsolute(executable) && !path.posix.isAbsolute(executable)) {
            throw badRequest(msg('无法解析 Harness 程序的绝对路径。', 'Unable to resolve the absolute path of the Harness executable.'));
          }
          extra[integration.binVar] = executable;
        }
      }
      const list = [];
      if (body.token) {
        let token;
        try { token = accessToken(body.token); } catch (error) { throw badRequest(error.message); }
        list.push([[target, 'token'], `${token}\n`, extra]);
      }
      list.push(...secretSteps(target, integration, body.secrets));
      list.push([[target, 'install', ...(integration.experimental ? ['--accept-experimental'] : [])], '', extra]);
      forgetLoginStatus(target);
      return steps(list);
    }),

    connection: body => serial(async () => {
      await installedTarget(body.target);
      if (typeof body.expectedVersion !== 'string' || !/^[a-f0-9]{64}$/.test(body.expectedVersion)) {
        throw badRequest(msg('请重新载入连接设置后保存。', 'Reload connection settings before saving.'));
      }
      const settings = { hubUrl: body.hubUrl, executable: body.executable ?? null, token: body.token };
      return steps([[[body.target, 'connection', 'set', body.expectedVersion], JSON.stringify(settings) + '\n']]);
    }),

    browseRoots: body => serial(async () => {
      await installedTarget(body.target);
      if (typeof body.expectedVersion !== 'string' || !/^[a-f0-9]{64}$/.test(body.expectedVersion)) {
        throw badRequest(msg('请重新载入可浏览根目录设置后保存。', 'Reload browsable roots settings before saving.'));
      }
      let roots;
      try { roots = normalizeConfiguredBrowseRoots(body.roots); }
      catch (error) { throw badRequest(error.message); }
      forgetBrowseDiagnostics(body.target);
      return steps([[[body.target, 'browse-roots', 'set', body.expectedVersion], JSON.stringify({ roots }) + '\n']]);
    }),

    browseRootsDiagnostics: async target => {
      const described = parseDescribe((await exec(['describe'], '')).output);
      let matched = null;
      let integrationName = null;
      for (const integration of described.integrations) {
        const found = integration.targets.find(item => item.target === target);
        if (found) { matched = found; integrationName = integration.name; break; }
      }
      if (!matched || !integrationName) throw badRequest(msg('未找到该接收端实例。', 'Receiver instance not found.'));
      const configText = await readFile(path.join(matched.configDir, 'config.json'), 'utf8').catch(() => '');
      let config = null;
      try { config = JSON.parse(configText); } catch { /* invalid */ }
      if (!config) return { ok: false, output: msg('无法读取配置文件。', 'Unable to read config file.') };
      const managed = await managerStatus(matched, described.manager, env);
      const info = await browseRootsOf(config, settingsSectionOf(integrationName), env, {
        targetKey: matched.target,
        active: managed.active,
        mainPid: managed.mainPid,
        waitDiagnostics: true,
        forceRefresh: true,
      });
      return { ok: true, browseRoots: info };
    },

    candidates: async name => {
      const { integration } = await integrationOf(name);
      return integration.binVar ? candidatesOf(integration.name) : [];
    },

    settings: body => serial(async () => {
      const integration = await installedTarget(body.target);
      const section = settingsSectionOf(integration.name);
      if (!section) throw badRequest(msg('这个接入还不支持模型设置。', 'This integration does not support model settings yet.'));
      const settings = validateSettings(body.settings, section);
      if (body.expectedVersion !== undefined && (typeof body.expectedVersion !== 'string' || !/^[a-f0-9]{64}$/.test(body.expectedVersion))) throw badRequest(msg('模型设置版本无效，请重新载入。', 'Invalid model settings version; reload and try again.'));
      return steps([[[body.target, 'settings', 'set', ...(body.expectedVersion === undefined ? [] : [body.expectedVersion])], JSON.stringify(settings) + '\n']]);
    }),

    extensions: body => serial(async () => {
      const integration = await installedTarget(body.target);
      if (!['codex-app-server', 'dsh-acp', 'claude-code'].includes(integration.name)) throw badRequest(msg('这个接入还不支持扩展目录。', 'This integration does not support an extension catalog yet.'));
      const normalized = normalizeExtensions(body.definitions);
      if (typeof body.expectedVersion !== 'string' || body.expectedVersion.length !== 64 || !/^[a-f0-9]{64}$/.test(body.expectedVersion)) throw badRequest(msg('请重新载入扩展目录后保存。', 'Reload extension catalog before saving.'));
      // Editing an imported row drops its import claim; an unchanged row gets its digest rewritten.
      const instance = integration.targets.find(item => item.target === body.target);
      const definitions = await settleImportedDefinitions(normalized);
      const result = await steps([[[body.target, 'extensions', 'set', body.expectedVersion], JSON.stringify(definitions) + '\n']]);
      if (result.ok !== false) {
        await markRestartRequired(path.join(instance.configDir, 'restart-required.json'), 'extension');
      }
      return result;
    }),

    extensionsDiscover: body => serial(async () => {
      const integration = await installedTarget(body.target);
      if (!['codex-app-server', 'claude-code', 'dsh-acp'].includes(integration.name)) {
        throw badRequest(msg('这个接入还不支持扩展发现。', 'This integration does not support extension discovery yet.'));
      }
      const instance = integration.targets.find(item => item.target === body.target);
      const configFile = path.join(instance.configDir, 'config.json');
      const config = JSON.parse(await readFile(configFile, 'utf8'));
      const section = settingsSectionOf(integration.name);
      const discovered = await discoverNativeExtensions({ config, executable: config.codex?.executable ?? null,
        workspace: config?.[section]?.workspace ?? null });
      return { ok: true, target: body.target, ...discovered };
    }),

    extensionsImport: body => serial(async () => {
      const integration = await installedTarget(body.target);
      if (!['codex-app-server', 'claude-code', 'dsh-acp'].includes(integration.name)) {
        throw badRequest(msg('这个接入还不支持扩展导入。', 'This integration does not support extension import yet.'));
      }
      if (!Array.isArray(body.ids) || body.ids.length === 0 || body.ids.length > 128
        || body.ids.some(id => typeof id !== 'string')) throw badRequest(msg('导入项无效。', 'Invalid import selection.'));
      if (typeof body.expectedVersion !== 'string' || !/^[a-f0-9]{64}$/.test(body.expectedVersion)) {
        throw badRequest(msg('请重新载入扩展目录后导入。', 'Reload the extension catalog before importing.'));
      }
      const instance = integration.targets.find(item => item.target === body.target);
      const configFile = path.join(instance.configDir, 'config.json');
      const config = JSON.parse(await readFile(configFile, 'utf8'));
      const section = settingsSectionOf(integration.name);
      const discovered = await discoverNativeExtensions({ config, executable: config.codex?.executable ?? null,
        workspace: config?.[section]?.workspace ?? null });
      const loaded = [];
      const skipped = [...discovered.skipped];
      for (const item of discovered.definitions) {
        try { loaded.push(asNativeCandidate((await loadExtensionDefinitions([item]))[0], discovered.origin)); }
        catch (error) { skipped.push({ kind: item.kind, name: item.display_name, extension_id: item.extension_id,
          reason: error?.code ?? 'unavailable' }); }
      }
      const protectedIds = skipped.map(item => item.extension_id).filter(Boolean);
      const { definitions, result } = reconcileNativeExtensions(config.extensions ?? [], loaded,
        { ids: body.ids, removeMissing: body.remove_missing === true, complete: discovered.complete, protectedIds, origin: discovered.origin });
      let saved;
      try { saved = await saveExtensions(configFile, definitions, body.expectedVersion); }
      catch (error) {
        if (error?.code === 'EXTENSIONS_CONFLICT') {
          throw Object.assign(new Error(msg('扩展目录已在别处更新，请重新载入后再导入。',
            'The extension catalog changed elsewhere; reload before importing.')), { status: 409 });
        }
        throw error;
      }
      // Imports take effect after a receiver restart; never restart from the page.
      await markRestartRequired(path.join(instance.configDir, 'restart-required.json'), 'extension');
      return { ok: true, target: body.target, ...result, skipped, pending: true,
        definitions: saved.map(item => item.extension_id) };
    }),

    sharedBindings: body => serial(async () => {
      await installedTarget(body.target);
      const bindings = normalizeSharedBindings(body.bindings);
      if (typeof body.expectedVersion !== 'string' || body.expectedVersion.length !== 64 || !/^[a-f0-9]{64}$/.test(body.expectedVersion)) throw badRequest(msg('请重新载入本机绑定后保存。', 'Reload local bindings before saving.'));
      return steps([[[body.target, 'extensions', 'bindings-set', body.expectedVersion], JSON.stringify(bindings) + '\n']]);
    }),

    proxy: body => serial(async () => {
      await installedTarget(body.target);
      const extra = { HARNESSHUB_NO_RESTART: '1', HARNESSHUB_RESTART_REASON: 'proxy' };
      if (body.clear === true) return steps([[[body.target, 'proxy', 'clear'], '', extra]]);
      const url = oneLine(body.url, msg('代理地址', 'Proxy URL'));
      const noProxy = body.noProxy === undefined || body.noProxy === null || body.noProxy === '' ? '' : oneLine(body.noProxy, msg('不走代理的地址', 'Bypass proxy addresses'));
      return steps([[[body.target, 'proxy', 'set'], `${url}\n${noProxy}\n`, extra]]);
    }),

    customEnv: body => serial(async () => {
      const integration = await installedTarget(body.target);
      if (typeof body.expectedVersion !== 'string' || !/^[a-f0-9]{64}$/.test(body.expectedVersion)) {
        throw badRequest(msg('请重新载入环境变量配置后保存。', 'Reload custom environment variables before saving.'));
      }
      const target = integration.targets.find(item => item.target === body.target);
      let declaredSecrets = await declaredSecretNamesFor(target, integration);
      let described = null;
      if (body.scope === 'global') {
        described = parseDescribe((await exec(['describe'], '', { HARNESSHUB_LANG: currentLang(null, env) })).output);
        const all = [];
        for (const item of described.integrations) {
          for (const t of item.targets) all.push(...await declaredSecretNamesFor(t, item));
        }
        declaredSecrets = [...new Set(all)];
      }
      let entries;
      try {
        entries = validateCustomEnvInput({ entries: body.entries }, { declaredSecrets });
      } catch (error) {
        throw badRequest(error.message);
      }
      if (body.scope === 'global') {
        await saveCustomEnv(globalCustomEnvConfigFile(sharedPaths.sharedConfigDir), body.expectedVersion, { entries }, { declaredSecrets });
        for (const item of described.integrations) {
          for (const t of item.targets) await markRestartRequired(path.join(t.configDir, 'restart-required.json'), 'env');
        }
        return { ok: true, output: msg('已保存全局环境变量；各接收端手动重启后生效。', 'Global environment saved; each receiver applies it after a manual restart.') };
      }
      const configFile = path.join(target.configDir, 'config.json');
      await saveCustomEnv(configFile, body.expectedVersion, { entries }, { declaredSecrets });
      // Remove same-name legacy key entries so the environment page is the single source.
      const secretsFile = path.join(target.configDir, 'secrets.env');
      const secretsMap = await readEnvFile(secretsFile);
      let changed = false;
      const names = new Set(entries.map(entry => entry.name));
      for (const name of Object.keys(secretsMap)) {
        if (names.has(name)) { delete secretsMap[name]; changed = true; }
      }
      if (changed) await writeEnvFile(secretsFile, secretsMap, 0o600);
      await markRestartRequired(path.join(target.configDir, 'restart-required.json'), 'env');
      return { ok: true, output: msg('已保存环境变量；手动重启后生效。', 'Environment saved; effective after a manual restart.') };
    }),

    /** api_key runs to completion; device and browser start a sign-in the page follows. */
    login: async body => {
      const integration = await installedTarget(body.target);
      if (!integration.login.includes(body.method)) throw badRequest(msg(`${integration.name} 不支持这种登录方式。`, `${integration.name} does not support this sign-in method.`));
      if (await programUpdateOwnsTarget(body.target, integration))
        return { ok: false, code: 'PROGRAM_UPDATE_ACTIVE', output: msg('这份程序正在更新或恢复中，暂不启动原生登录。', 'This program is currently updating or restoring; sign-in unavailable.') };
      forgetLoginStatus(body.target);
      // A cancelled sign-in counts until its processes are gone.
      const running = [...logins.values()].find(job => job.target === body.target && !job.closed);
      if (running && body.method === 'api_key') throw badRequest(msg('这个实例正在登录，先取消或等它结束。', 'This instance is currently signing in; cancel or wait for it to finish.'));
      if (body.method === 'api_key') {
        const key = oneLine(body.key, 'API Key');
        return serial(() => steps([[[body.target, 'login', 'api_key'], `${key}\n`,
          { HARNESSHUB_NO_RESTART: '1', HARNESSHUB_RESTART_REASON: 'login' }]]));
      }
      if (running) return { ok: true, job: running.id, output: msg('这个实例已经在登录中。', 'This instance is already signing in.') };
      return { ok: true, job: (await startLogin(body.target, body.method)).id, output: '' };
    },

    loginProgress: id => {
      const job = logins.get(id);
      if (!job) throw badRequest(msg('没有这个登录任务（可能已结束很久）。', 'Sign-in job not found (it may have ended already).'));
      return { done: job.done, ok: job.ok, output: job.output };
    },

    /** Stops every sign-in still running, e.g. when the page server shuts down. */
    stopLogins: () => {
      for (const job of logins.values()) if (!job.closed) job.stop(msg('管理页面已关闭，登录已停止。', 'Management console closed; sign-in stopped.'));
    },

    /** The authorization code (or redirect URL) a sign-in page showed, written once to that sign-in's stdin; never stored or echoed. */
    loginCode: body => {
      const job = logins.get(body.job);
      if (!job) throw badRequest(msg('没有这个登录任务。', 'Sign-in job not found.'));
      if (job.done || !job.child?.stdin || job.child.stdin.destroyed) throw badRequest(msg('登录已经结束。', 'Sign-in has already ended.'));
      const code = oneLine(body.code, msg('授权码', 'Authorization code'));
      if (code.length > 2048 || /\s/.test(code)) throw badRequest(msg('授权码格式不对。', 'Invalid authorization code format.'));
      job.child.stdin.write(`${code}\n`);
      return { ok: true, output: msg('已提交授权码，正在完成登录…', 'Authorization code submitted; completing sign-in…') };
    },

    loginCancel: body => {
      const job = logins.get(body.job);
      if (!job) throw badRequest(msg('没有这个登录任务。', 'Sign-in job not found.'));
      if (!job.done) job.stop(msg('已取消登录。', 'Sign-in cancelled.'));
      return { ok: true, output: msg('已取消登录。', 'Sign-in cancelled.') };
    },

    migrate: body => serial(async () => {
      const integration = await installedTarget(body.target);
      return steps([...secretSteps(body.target, integration, body.secrets), [[body.target, 'install'], '']]);
    }),

    secret: body => serial(async () => {
      const integration = await installedTarget(body.target);
      const target = integration.targets.find(item => item.target === body.target);
      const name = oneLine(body.name, msg('密钥名称', 'Key name'));
      if (typeof body.value !== 'string') throw badRequest(msg('没有收到密钥。', 'No key provided.'));
      const value = body.value.trim();
      const saved = await saveInstanceKey(target, integration, name, value);
      return { ok: true, output: saved.saved ? msg(`已保存密钥 ${name}；重启后生效。`, `Saved key ${name}; effective after restart.`) : msg(`已删除密钥 ${name}。`, `Removed key ${name}.`) };
    }),

    token: body => serial(async () => {
      await installedTarget(body.target);
      return steps([[[body.target, 'token'], `${oneLine(body.token, msg('接入 Token', 'Access Token'))}\n`,
        { HARNESSHUB_NO_RESTART: '1', HARNESSHUB_RESTART_REASON: 'token' }]]);
    }),

    action: body => serial(async () => {
      const integration = await installedTarget(body.target);
      if (['start', 'restart', 'discover', 'logout', 'autostart-enable'].includes(body.action) && await programUpdateOwnsTarget(body.target, integration))
        return { ok: false, code: 'PROGRAM_UPDATE_ACTIVE', output: msg('这份程序正在更新、恢复或尚未确认可用，未启动接收端。', 'Program is updating, restoring, or unverified; receiver not started.') };
      if (body.action === 'autostart-enable' || body.action === 'autostart-disable') {
        const { state } = await integrationOf(body.target.split('@')[0]);
        if (state.manager !== 'windows' && state.manager !== 'node') throw badRequest(msg('此运行方式由系统服务管理。', 'Managed by system service.'));
        return steps([[[body.target, 'autostart', body.action === 'autostart-enable' ? 'enable' : 'disable'], '']]);
      }
      const args = ACTIONS[body.action];
      if (!args) throw badRequest(msg('不支持的操作。', 'Unsupported action.'));
      if (body.action === 'logout') forgetLoginStatus(body.target);
      const extra = ['logout', 'discover'].includes(body.action)
        ? { HARNESSHUB_NO_RESTART: '1', HARNESSHUB_RESTART_REASON: body.action }
        : undefined;
      const result = await steps([[[body.target, ...args], '', extra]]);
      if (result.ok && body.action === 'discover') {
        const target = integration.targets.find(item => item.target === body.target);
        await markRestartRequired(path.join(target.configDir, 'restart-required.json'), 'credential');
      }
      return result;
    }),

    /** What the Harness offers (service.sh native-models): starts it briefly, may take a while. */
    nativeModels: async target => {
      const integration = await installedTarget(target);
      if (!integration.native.includes('models')) throw badRequest(msg(`${integration.name} 不能列出原生模型。`, `${integration.name} does not support listing native models.`));
      if (await programUpdateOwnsTarget(target, integration))
        return { ok: false, code: 'PROGRAM_UPDATE_ACTIVE', output: msg('这份程序正在更新或恢复中，暂不启动原生模型探测。', 'Program is updating or restoring; native model probe unavailable.') };
      const result = await run([target, 'native-models'], '', { env, timeoutMs: 150000 });
      if (!result.ok) return { ok: false, output: result.output || msg('读取原生模型失败。', 'Failed to read native models.') };
      try { return { ok: true, ...JSON.parse(result.output.split('\n').at(-1)) }; }
      catch { return { ok: false, output: msg('原生模型列表格式无效。', 'Invalid native models payload format.') }; }
    },

    /** The saved follow setting plus the local setups that could be followed. */
    nativeFollowInfo: async target => {
      const integration = await installedTarget(target);
      if (!integration.native.includes('follow')) throw badRequest(msg(`${integration.name} 不支持跟随本机配置。`, `${integration.name} does not support following a local setup.`));
      const result = await run([target, 'follow', 'show'], '', { env, timeoutMs: 60000 });
      if (!result.ok) return { ok: false, output: result.output || msg('读取跟随设置失败。', 'Failed to read local follow settings.') };
      try {
        const payload = JSON.parse(result.output.split('\n').at(-1));
        const section = integrationByName(integration.name)?.section;
        const instance = integration.targets.find(item => item.target === target);
        const manual = await readManualNativeSources(instance.configDir, section);
        if (manual.length) {
          const sources = payload.detected?.sources ?? [];
          payload.detected = { ...payload.detected, sources: [...sources, ...manual.filter(item => !sources.some(source => source.home === item.home && source.profile === item.profile))] };
        }
        return { ok: true, ...payload };
      }
      catch { return { ok: false, output: msg('跟随设置格式无效。', 'Invalid local follow settings payload.') }; }
    },

    nativeFollowAddSource: body => serial(async () => {
      const integration = await installedTarget(body.target);
      const section = integrationByName(integration.name)?.section;
      if (!integration.native.includes('follow') || !['codex', 'claude'].includes(section)) {
        throw badRequest(msg('此接入不支持手动添加配置目录。', 'This integration does not support manually adding config directories.'));
      }
      const instance = integration.targets.find(item => item.target === body.target);
      const source = await addManualNativeSource(instance.configDir, section, body.path);
      return { ok: true, source };
    }),

    nativeFollow: body => serial(async () => {
      const integration = await installedTarget(body.target);
      if (!integration.native.includes('follow')) throw badRequest(msg(`${integration.name} 不支持跟随本机配置。`, `${integration.name} does not support following a local setup.`));
      let follow;
      try { follow = normalizeFollow(body.follow); } catch { throw badRequest(msg('跟随设置无效：需要绝对路径和简单的 profile 名。', 'Invalid follow setting: absolute home path and simple profile name required.')); }
      if (typeof body.expectedVersion !== 'string' || !/^[a-f0-9]{64}$/.test(body.expectedVersion)) throw badRequest(msg('请重新载入跟随设置后保存。', 'Reload local follow settings before saving.'));
      const result = await steps([[[body.target, 'follow', 'set', body.expectedVersion], JSON.stringify(follow) + '\n']]);
      if (result.ok) {
        const target = integration.targets.find(item => item.target === body.target);
        await markRestartRequired(path.join(target.configDir, 'restart-required.json'), 'follow');
      }
      return result;
    }),

    logs: async target => {
      await installedTarget(target);
      const { state } = await integrationOf(target.split('@')[0]);
      if (state.manager === 'windows' || state.manager === 'node') return (await exec([target, 'logs'], '')).output;
      const service = state.integrations.flatMap(item => item.targets).find(item => item.target === target).service;
      return capture('journalctl', ['-u', `${service}.service`, '-n', '200', '--no-pager', '-o', 'short-iso']);
    },
  };
}

// ----- HTTP ------------------------------------------------------------------------
// Scripts, styles and fonts only from this server's own /assets; no inline code at all.
export const CSP = "default-src 'none'; script-src 'self'; style-src 'self'; font-src 'self'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
// Fixed, non-secret application marker used by the service lifecycle to recognise its own page
// (never a page title). It still passes the loopback Host check and exposes no configuration.
export const HEALTH_APP = 'code-party-receiver-console';
export function createServer({
  port,
  token = randomBytes(24).toString('base64url'),
  lang = null,
  env = process.env,
  actions = createActions({ env }),
  state = () => collectState(env),
  supervisor = null,
  controlToken = null,
}) {
  const sudo = new SudoPrompts();
  const hosts = new Set([`127.0.0.1:${port}`, `localhost:${port}`, `[::1]:${port}`]);
  const expected = Buffer.from(token);
  const expectedControl = controlToken ? Buffer.from(String(controlToken)) : null;
  // Read per request: a rebuild of ui/dist takes effect without restarting the page server.
  const page = () => readFile(path.join(DIST, 'index.html'), 'utf8').catch(() => null);

  const send = (response, status, body, type = 'application/json; charset=utf-8', extra = {}) => {
    response.writeHead(status, { 'Content-Type': type, 'Cache-Control': 'no-store', 'X-Content-Type-Options': 'nosniff', 'X-Frame-Options': 'DENY', 'Referrer-Policy': 'no-referrer', ...extra });
    response.end(typeof body === 'string' ? body : JSON.stringify(body));
  };

  const readBody = request => new Promise((resolve, reject) => {
    let size = 0;
    const chunks = [];
    request.on('data', chunk => {
      size += chunk.length;
      if (size > MAX_BODY) {
        reject(badRequest(msg('请求太大。', 'Request payload too large.')));
        request.destroy();
      } else chunks.push(chunk);
    });
    request.on('end', () => {
      try {
        const body = Buffer.concat(chunks);
        resolve(JSON.parse(body.toString('utf8') || '{}'));
      } catch {
        reject(badRequest(msg('请求不是 JSON。', 'Request body is not valid JSON.')));
      }
    });
    request.on('error', reject);
  });

  const server = http.createServer((request, response) => {
    const requestLang = normalizeLang(request.headers['x-ui-lang'])
      ?? normalizeAcceptLanguage(request.headers['accept-language'])
      ?? normalizeLang(lang)
      ?? currentLang(null, env);
    void runWithLang(requestLang, async () => {
      try {
        // DNS rebinding: a page on another name that resolves to 127.0.0.1 still sends its own Host.
        if (!hosts.has(request.headers.host ?? '')) return send(response, 403, { error: 'forbidden host' });
        const url = new URL(request.url, `http://${request.headers.host}`);
        if (request.method === 'GET' && url.pathname === '/api/health') return send(response, 200, { app: HEALTH_APP });
        if (request.method === 'GET' && url.pathname === '/') {
          const html = await page();
          if (html === null) return send(response, 500, msg('管理页还没有构建：运行 npm --prefix ui/app ci && npm --prefix ui/app run build。', 'Management UI is not built yet: run npm --prefix ui/app ci && npm --prefix ui/app run build.'), 'text/plain; charset=utf-8');
          return send(response, 200, html.replaceAll('__UI_TOKEN__', token), 'text/html; charset=utf-8', { 'Content-Security-Policy': CSP });
        }
        // Built scripts, styles and fonts: fixed names under ui/dist/assets only, no secrets inside.
        const asset = request.method === 'GET' ? url.pathname.match(ASSET) : null;
        if (asset) {
          const body = await readFile(path.join(DIST, 'assets', asset[1])).catch(() => null);
          if (!body) return send(response, 404, { error: 'not found' });
          response.writeHead(200, { 'Content-Type': ASSET_TYPES[asset[2]], 'Cache-Control': 'public, max-age=31536000, immutable',
            'X-Content-Type-Options': 'nosniff', 'Cross-Origin-Resource-Policy': 'same-origin' });
          return response.end(body);
        }
        if (!url.pathname.startsWith('/api/')) return send(response, 404, { error: 'not found' });
        if (request.method === 'POST' && url.pathname === '/api/internal/supervisor' && expectedControl && supervisor) {
          const ctrlGiven = Buffer.from(String(request.headers['x-control-token'] ?? ''));
          if (ctrlGiven.length !== expectedControl.length || !timingSafeEqual(ctrlGiven, expectedControl)) {
            return send(response, 403, { error: 'forbidden' });
          }
          const body = await readBody(request);
          const actionName = body?.action;
          if (!['start', 'stop', 'restart', 'status'].includes(actionName) || typeof body?.target !== 'string') {
            return send(response, 400, { ok: false, error: 'invalid supervisor command' });
          }
          try {
            if (actionName === 'start') return send(response, 200, { ok: true, supervisorPid: process.pid, controlMode: supervisor.mode, ...(await supervisor.start(body.target)) });
            if (actionName === 'stop') return send(response, 200, { ok: true, supervisorPid: process.pid, controlMode: supervisor.mode, ...(await supervisor.stop(body.target)) });
            if (actionName === 'restart') return send(response, 200, { ok: true, supervisorPid: process.pid, controlMode: supervisor.mode, ...(await supervisor.restart(body.target)) });
            return send(response, 200, {
              ok: true,
              supervisorPid: process.pid,
              controlMode: supervisor.mode,
              ...(supervisor.getStatus(body.target) ?? { target: body.target, active: 'inactive', pid: null, managedBy: supervisor.mode, startedAt: null }),
            });
          } catch (err) {
            return send(response, err.status ?? 500, { ok: false, code: err.code || 'CONTROL_ERROR', error: err.message });
          }
        }
        const given = Buffer.from(String(request.headers['x-ui-token'] ?? ''));
        if (given.length !== expected.length || !timingSafeEqual(given, expected)) return send(response, 403, { error: 'forbidden' });

        const client = request.headers['x-ui-client'];
        if (request.method === 'GET' && url.pathname === '/api/sudo-prompt')
          return send(response, 200, { prompt: sudo.current(client) });
        if (request.method === 'GET' && url.pathname === '/api/state') {
          void actions.resumeUpdateRestorations?.();
          const value = await state();
          const downloads = actions.programDownloads?.();
          return send(response, 200, downloads ? { ...value, program_downloads: downloads } : value);
        }
        if (request.method === 'GET' && url.pathname === '/api/harness-program-proxy') return send(response, 200, await actions.programProxy());
        if (request.method === 'GET' && url.pathname === '/api/harness-program-download-progress')
          return send(response, 200, actions.programDownloadProgress(url.searchParams.get('requestId')));
        if (request.method === 'GET' && url.pathname === '/api/logs') {
          return send(response, 200, await actions.logs(url.searchParams.get('target')), 'text/plain; charset=utf-8');
        }
        if (request.method === 'GET' && url.pathname === '/api/candidates') return send(response, 200, await actions.candidates(url.searchParams.get('integration')));
        if (request.method === 'GET' && url.pathname === '/api/login') return send(response, 200, actions.loginProgress(url.searchParams.get('job')));
        if (request.method === 'GET' && url.pathname === '/api/native-models') return send(response, 200, await actions.nativeModels(url.searchParams.get('target')));
        if (request.method === 'GET' && url.pathname === '/api/extensions/discover') return send(response, 200, await actions.extensionsDiscover({ target: url.searchParams.get('target') }));
        if (request.method === 'GET' && url.pathname === '/api/native-follow') return send(response, 200, await actions.nativeFollowInfo(url.searchParams.get('target')));
        if (request.method === 'GET' && url.pathname === '/api/browse-roots-diagnostics') return send(response, 200, await actions.browseRootsDiagnostics(url.searchParams.get('target')));
        if (request.method === 'POST') {
          const name = url.pathname.slice('/api/'.length);
          const posts = {
            credential: 'credential', install: 'install', connection: 'connection', 'browse-roots': 'browseRoots',
            migrate: 'migrate', secret: 'secret', token: 'token', action: 'action', proxy: 'proxy', 'custom-env': 'customEnv',
            settings: 'settings', extensions: 'extensions', 'shared-bindings': 'sharedBindings',
            'extensions/discover': 'extensionsDiscover', 'extensions/import': 'extensionsImport',
            login: 'login', 'login-code': 'loginCode', 'login-cancel': 'loginCancel', 'native-follow': 'nativeFollow',
            'native-follow/add-source': 'nativeFollowAddSource',
            'harness-update-check': 'harnessUpdateCheck', 'harness-update-check-all': 'harnessUpdateCheckAll',
            'harness-update-allow': 'harnessUpdateAllow', 'harness-update-maintenance': 'harnessUpdateMaintenance',
            'harness-update-request': 'harnessUpdateRequest', 'harness-update-cancel': 'harnessUpdateCancel',
            'harness-program-download': 'harnessProgramDownload', 'harness-program-proxy': 'setProgramProxy',
            'harness-program-remove': 'harnessProgramRemove',
          };
          if (!Object.hasOwn(posts, name) && name !== 'sudo-prompt') return send(response, 404, { error: 'not found' });
          if (!String(request.headers['content-type'] ?? '').startsWith('application/json')) throw badRequest(msg('需要 JSON。', 'JSON required.'));
          const body = await readBody(request);
          if (name === 'sudo-prompt') return send(response, 200, sudo.answer(client, body));
          const disconnected = new AbortController();
          response.once('close', () => { if (!response.writableEnded) disconnected.abort(); });
          return send(response, 200, await sudo.run(client, disconnected.signal, () => actions[posts[name]](body)));
        }
        return send(response, 405, { error: 'method not allowed' });
      } catch (error) {
        // Messages are ours (validation) or service.sh output; neither carries a secret.
        return send(response, error.status ?? 500, { ok: false, output: error.status ? error.message : msg('内部错误。', 'Internal error.') });
      }
    });
  });
  server.once('listening', () => {
    const addr = server.address();
    if (addr && typeof addr === 'object' && addr.port) {
      hosts.add(`127.0.0.1:${addr.port}`);
      hosts.add(`localhost:${addr.port}`);
      hosts.add(`[::1]:${addr.port}`);
    }
  });
  return { server, token };
}

export async function startConsoleHost({
  port = 5619,
  hubUrl = null,
  lang = null,
  env = process.env,
  noOpen = false,
  supervisor = null,
  controlToken = null,
} = {}) {
  let activeEnv = lang ? { ...env, HARNESSHUB_LANG: lang } : { ...env };
  if (hubUrl) activeEnv = { ...activeEnv, HUB_URL: hubUrl };
  const actions = createActions({ env: activeEnv, supervisor });
  const { server, token } = createServer({
    port,
    lang,
    env: activeEnv,
    actions,
    state: () => collectState(activeEnv, { supervisor }),
    supervisor,
    controlToken,
  });

  await new Promise((resolve, reject) => {
    const onError = error => reject(error);
    server.once('error', onError);
    server.listen(port, '127.0.0.1', () => {
      server.removeListener('error', onError);
      resolve();
    });
  });

  const addr = server.address();
  const actualPort = addr && typeof addr === 'object' ? addr.port : port;
  const url = `http://127.0.0.1:${actualPort}/`;
  void actions.resumeUpdateRestorations?.();
  runWithLang(lang, () => {
    process.stdout.write(msg(
      `Code Party 接收端管理页：${url}\n只在本机可用；按 Ctrl+C 停止总控与管理页。\n`,
      `Code Party Receiver console: ${url}\nAvailable on localhost only; press Ctrl+C to stop.\n`,
    ));
    if (!noOpen) openBrowser(url);
  });

  const close = () => new Promise(resolve => {
    actions.stopLogins();
    server.closeAllConnections?.();
    server.close(() => resolve());
  });
  return { server, port: actualPort, url, actions, token, close };
}

function openBrowser(url) {
  // WSL: the Windows default browser; elsewhere xdg-open. Best effort only.
  for (const [file, args] of [['explorer.exe', [url]], ['wslview', [url]], ['xdg-open', [url]]]) {
    const child = spawn(file, args, { stdio: 'ignore', detached: true });
    child.on('error', () => {});
    child.unref();
    if (child.pid) return;
  }
}

/**
 * Page CLI: `--port <n>` and `--hub-url <url>` persist the two settings the service console needs
 * (the Windows per-user autostart entry cannot carry environment variables), and `--no-open` keeps
 * the old no-browser behaviour. Returns `{ error }` for unusable values.
 */
export function resolveUiOptions(args = [], env = process.env) {
  let port = env.UI_PORT ?? 5619;
  let hubUrl = null;
  let noOpen = env.UI_NO_OPEN === '1';
  const rest = [];
  for (let index = 0; index < args.length; index += 1) {
    const arg = args[index];
    if (arg === '--port') {
      if (index + 1 >= args.length) return { error: 'port-missing' };
      port = args[index + 1];
      index += 1;
    } else if (arg.startsWith('--port=')) {
      port = arg.slice('--port='.length);
    } else if (arg === '--hub-url') {
      if (index + 1 >= args.length) return { error: 'hub-missing' };
      hubUrl = args[index + 1];
      index += 1;
    } else if (arg.startsWith('--hub-url=')) {
      hubUrl = arg.slice('--hub-url='.length);
    } else if (arg === '--no-open') {
      noOpen = true;
    } else {
      rest.push(arg);
    }
  }
  const value = Number(port);
  if (!Number.isInteger(value) || value < 1 || value > 65535) return { error: 'port', value: String(port ?? '') };
  if (hubUrl !== null) {
    try { hubUrl = normalizeHubUrl(hubUrl); }
    catch { return { error: 'hub', value: hubUrl }; }
  }
  return { port: value, hubUrl, noOpen, args: rest };
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const parsedLang = parseCliLangArgs(process.argv.slice(2), process.env);
  if (parsedLang.invalid !== null) {
    process.stderr.write(msg(
      `--lang 参数无效（${parsedLang.invalid}），请使用 auto、zh-CN 或 en。\n`,
      `Invalid --lang value (${parsedLang.invalid}); use auto, zh-CN, or en.\n`,
    ));
    process.exit(2);
  }
  const options = resolveUiOptions(parsedLang.args, process.env);
  if (options.error) {
    const invalidHub = options.error === 'hub' || options.error === 'hub-missing';
    process.stderr.write(invalidHub
      ? msg(
        `Hub 地址无效（${options.value || '缺少值'}），请使用不带账号、查询参数或片段的 HTTP/HTTPS 地址。\n`,
        `Invalid Hub URL (${options.value || 'missing value'}); use an HTTP/HTTPS address without credentials, query parameters, or fragments.\n`,
        parsedLang.lang,
      )
      : msg(
        `端口无效（${options.value || '缺少值'}），请使用 1-65535 之间的整数。\n`,
        `Invalid port (${options.value || 'missing value'}); use an integer between 1 and 65535.\n`,
        parsedLang.lang,
      ));
    process.exit(2);
  }
  const { port, hubUrl, noOpen } = options;
  let activeEnv = parsedLang.lang ? { ...process.env, HARNESSHUB_LANG: parsedLang.lang } : process.env;
  if (hubUrl) activeEnv = { ...activeEnv, HUB_URL: hubUrl };
  const actions = createActions({ env: activeEnv });
  const { server } = createServer({ port, lang: parsedLang.lang, env: activeEnv, actions });
  server.on('error', error => runWithLang(parsedLang.lang, () => {
    process.stderr.write(error.code === 'EADDRINUSE'
      ? msg(
        `端口 ${port} 已被占用：可能已经开着一个，直接打开 http://127.0.0.1:${port}/ ，或用 UI_PORT=<端口> 换一个。\n`,
        `Port ${port} is already in use: another console may be open. Open http://127.0.0.1:${port}/ directly, or set UI_PORT=<port>.\n`,
      )
      : msg(`无法启动：${error.message}\n`, `Failed to start: ${error.message}\n`));
    process.exit(1);
  }));
  server.listen(port, '127.0.0.1', () => runWithLang(parsedLang.lang, () => {
    void actions.resumeUpdateRestorations?.();
    const url = `http://127.0.0.1:${port}/`;
    process.stdout.write(msg(
      `HarnessHub 接收端管理页：${url}\n只在本机可用；关掉这个终端（Ctrl+C）页面就停了。\n`,
      `HarnessHub Receiver console: ${url}\nAvailable on localhost only; close this terminal (Ctrl+C) to stop it.\n`,
    ));
    if (!noOpen) openBrowser(url);
  }));
  const quit = () => {
    actions.stopLogins();
    server.close(() => process.exit(0));
  };
  process.on('SIGINT', quit);
  process.on('SIGTERM', quit);
}
