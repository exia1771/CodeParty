// Shared cross-platform configuration, path resolution, environment isolation, and
// redacted JSON logging core for the npm-distributed Receiver runtime.
import { createHash, randomBytes } from 'node:crypto';
import { execFile } from 'node:child_process';
import { accessSync, constants as fsConstants, existsSync, readFileSync, statSync } from 'node:fs';
import { chmod, link, lstat, mkdir, open, readdir, readFile, realpath, rename, rm, stat, unlink, writeFile } from 'node:fs/promises';
import { homedir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { promisify } from 'node:util';
import { antigravityEnvironment } from '../antigravity/src/native/environment.mjs';
import {
  CUSTOM_ENV_DATA_FILE, CUSTOM_ENV_META_FILE, RESTART_REQUIRED_FILE,
  globalCustomEnvConfigFile, readEffectiveCustomEnv,
} from '../common/custom-env.mjs';
import { normalizeHubUrl } from '../common/hub-auth-scope.mjs';
import { isLockOwnerAlive } from '../common/lock-owner.mjs';
import { msg, normalizeLang } from '../common/locale.mjs';
import { installedPrograms } from '../common/program-install.mjs';
import { programPathMismatch, providerResolvedExecutable, resolveProgramExecutable } from '../common/program-providers.mjs';
import { receiverCredentialPattern } from '../common/receiver-credential.mjs';
import { collectSecretValues, secretRedactor } from '../common/secret-redaction.mjs';
import { combinedSecretNames } from '../common/shared-mcp.mjs';
import { consolePort, defaultConsolePort } from './windows-console.mjs';

const execFileAsync = promisify(execFile);

export const RECEIVER_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
export const DEFAULT_HUB_URL = 'http://127.0.0.1:5617';
export const TOKEN_ENV_NAME = 'HARNESSHUB_TOKEN';
export const CREDENTIAL_ENV_NAME = 'HARNESSHUB_RECEIVER_CREDENTIAL';
export const MANAGED_HUB_URL_ENV = 'HARNESSHUB_MANAGED_HUB_URL';
export const NON_RESTART_EXIT_CODES = new Set([0, 2, 3, 4, 5]);
export const MAX_LOG_BYTES = 1024 * 1024;

const TARGET_SEGMENT = /^[A-Za-z0-9._-]+$/;
const SIMPLE_ENV_KEY = /^[A-Za-z_][A-Za-z0-9_]*$/;
const SAFE_ENV_VALUE = /^[^\r\n\u0000]*$/;

const BASE_HOST_ENV_KEYS = [
  'PATH', 'PATHEXT', 'SYSTEMROOT', 'SYSTEMDRIVE', 'COMSPEC', 'WINDIR',
  'TEMP', 'TMP', 'TMPDIR', 'HOME', 'USERPROFILE', 'HOMEPATH', 'HOMEDRIVE',
  'APPDATA', 'LOCALAPPDATA', 'PROGRAMFILES', 'PROGRAMFILES(X86)', 'COMMONPROGRAMFILES',
  'XDG_CONFIG_HOME', 'XDG_DATA_HOME', 'XDG_CACHE_HOME', 'XDG_RUNTIME_DIR',
  'DISPLAY', 'WAYLAND_DISPLAY', 'DBUS_SESSION_BUS_ADDRESS', 'SSH_AUTH_SOCK',
  'LANG', 'LC_ALL', 'LC_MESSAGES', 'LANGUAGE',
  'NUMBER_OF_PROCESSORS', 'PROCESSOR_ARCHITECTURE',
  'WSL_DISTRO_NAME', 'WSL_INTEROP', 'WSLENV',
  'NODE_EXTRA_CA_CERTS', 'NODE_USE_SYSTEM_CA', 'SSL_CERT_FILE', 'SSL_CERT_DIR',
];

const INTEGRATIONS = Object.freeze([
  Object.freeze({
    name: 'codex-app-server',
    platforms: Object.freeze(['linux', 'win32']),
    serviceBase: 'harnesshub-codex-app-server',
    dirname: 'harnesshub-codex-app-server',
    winServiceBase: 'HarnessHubCodexAppServer',
    program: 'codex',
    section: 'codex',
    descriptionZh: 'HarnessHub Codex app-server 接收端',
    descriptionEn: 'HarnessHub Codex app-server receiver',
    entry: 'codex-app-server/src/connector-cli.mjs',
    nativeEntry: 'codex-app-server/src/native-cli.mjs',
    binVar: 'CODEX_BIN',
    tokenVar: TOKEN_ENV_NAME,
    credentialVar: CREDENTIAL_ENV_NAME,
    secrets: Object.freeze([]),
    secretLabels: Object.freeze({}),
    login: Object.freeze(['device', 'browser', 'api_key']),
    native: Object.freeze(['follow', 'models']),
    experimentalZh: 'Codex app-server 及会话内权限切换 thread/settings/update 使用实验性接口；首次连接需 experimentalApi 协商，协议可能随版本变化，真实模型与桌面联合验收尚未完成。',
    experimentalEn: 'Codex app-server and session permission switching (thread/settings/update) use experimental APIs requiring experimentalApi negotiation; protocol details may change and end-to-end verification is still in progress.',
  }),
  Object.freeze({
    name: 'dsh-acp',
    platforms: Object.freeze(['linux', 'win32']),
    serviceBase: 'harnesshub-dsh-connector',
    dirname: 'harnesshub-dsh',
    winServiceBase: 'HarnessHubDshAcp',
    program: 'dsh',
    section: 'dsh',
    descriptionZh: 'HarnessHub DSH ACP 接收端',
    descriptionEn: 'HarnessHub DSH ACP receiver',
    entry: 'dsh-acp/src/connector-cli.mjs',
    nativeEntry: 'dsh-acp/src/native-cli.mjs',
    binVar: 'DSH_BIN',
    tokenVar: TOKEN_ENV_NAME,
    credentialVar: CREDENTIAL_ENV_NAME,
    secrets: Object.freeze(['DEEPSEEK_API_KEY']),
    secretLabels: Object.freeze({ DEEPSEEK_API_KEY: 'DeepSeek API key' }),
    login: Object.freeze([]),
    native: Object.freeze(['follow', 'models']),
    experimentalZh: '原生自动审批使用 DSH experimental-auto-review；审批行为取决于原生模型。',
    experimentalEn: 'Native Auto uses DSH experimental-auto-review; reviewer behavior depends on the native model.',
  }),
  Object.freeze({
    name: 'antigravity',
    platforms: Object.freeze(['linux', 'win32']),
    serviceBase: 'harnesshub-antigravity',
    dirname: 'harnesshub-antigravity',
    winServiceBase: 'HarnessHubAntigravity',
    program: 'agy',
    section: 'antigravity',
    descriptionZh: 'HarnessHub Antigravity 接收端',
    descriptionEn: 'HarnessHub Antigravity receiver',
    entry: 'antigravity/src/connector-cli.mjs',
    nativeEntry: 'antigravity/src/native-cli.mjs',
    binVar: 'ANTIGRAVITY_BIN',
    tokenVar: TOKEN_ENV_NAME,
    credentialVar: CREDENTIAL_ENV_NAME,
    secrets: Object.freeze([]),
    optionalApiKeyEnv: 'GEMINI_API_KEY',
    secretLabels: Object.freeze({ GEMINI_API_KEY: 'Gemini API key' }),
    login: Object.freeze(['google', 'api_key']),
    native: Object.freeze(['models']),
    experimentalZh: 'Antigravity 通过 agy acp 接入，支持 Google 登录或 GEMINI_API_KEY、独立会话、模型与思考级别选择、工作区和 MCP。Google 账号额度依赖 CLI JSON（agy >=1.1.11，已验证 1.5.5）。上下文分类只读本实例会话库中的计数（已验证 1.5.29）。两种格式均可能随上游版本变化。',
    experimentalEn: 'Antigravity connects via agy acp and supports Google sign-in or GEMINI_API_KEY, isolated sessions, model and effort selection, workspaces, and MCP. Google account quotas use CLI JSON (agy >=1.1.11, verified on 1.5.5). Context categories use a read-only view of this instance’s conversation database (verified on 1.5.29). Both formats may change with upstream releases.',
  }),
  Object.freeze({
    name: 'minimax-code',
    platforms: Object.freeze(['linux', 'win32']),
    serviceBase: 'harnesshub-minimax-code',
    dirname: 'harnesshub-minimax-code',
    winServiceBase: 'HarnessHubMiniMaxCode',
    program: 'mcode',
    section: 'minimax',
    descriptionZh: 'MiniMax Code ACP 接收端（实验性）',
    descriptionEn: 'MiniMax Code ACP receiver (experimental)',
    entry: 'minimax-code/src/connector-cli.mjs',
    nativeEntry: 'minimax-code/src/native-cli.mjs',
    binVar: 'MCODE_BIN',
    tokenVar: TOKEN_ENV_NAME,
    credentialVar: CREDENTIAL_ENV_NAME,
    secrets: Object.freeze([]),
    secretLabels: Object.freeze({}),
    login: Object.freeze(['cn', 'global', 'api_key']),
    native: Object.freeze(['models']),
    experimentalZh: 'MiniMax Code ACP 接收端处于实验阶段：仅固定 @minimax-ai/code@0.8.2 完成协议实测，尚未完成真实账号与 Windows 全链路实机验证；请使用隔离 home 与测试工作区。',
    experimentalEn: 'MiniMax Code ACP receiver is experimental: protocol checks ran against @minimax-ai/code@0.8.2 without live account or Windows host end-to-end runs; use an isolated home and test workspace.',
  }),
  Object.freeze({
    name: 'claude-code',
    platforms: Object.freeze(['linux']),
    serviceBase: 'harnesshub-claude-code',
    dirname: 'harnesshub-claude-code',
    winServiceBase: null,
    program: 'claude',
    section: 'claude',
    descriptionZh: 'HarnessHub Claude Code 接收端',
    descriptionEn: 'HarnessHub Claude Code receiver',
    entry: 'claude-code/src/connector-cli.mjs',
    nativeEntry: 'claude-code/src/native-cli.mjs',
    binVar: 'CLAUDE_BIN',
    tokenVar: TOKEN_ENV_NAME,
    credentialVar: CREDENTIAL_ENV_NAME,
    secrets: Object.freeze([]),
    optionalApiKeyEnv: 'ANTHROPIC_API_KEY',
    secretLabels: Object.freeze({ ANTHROPIC_API_KEY: 'Anthropic API key' }),
    login: Object.freeze(['claudeai', 'console', 'api_key']),
    native: Object.freeze(['follow', 'models']),
    experimentalZh: 'Claude Code 通过 Claude Agent SDK 接入；额度读取使用 SDK 实验性 usage 请求，中断纠偏依赖 SDK 命令生命周期帧；实时动态、后台任务、运行中纠偏、差异编辑卡与会话级权限已在 Hub 验证，专属共享 MCP/Skill 加载按已验证的 Claude Code 版本受控开放。',
    experimentalEn: 'Claude Code connects via the Claude Agent SDK; quota reads use the SDK experimental usage request and steer confirmation relies on SDK command lifecycle frames; live activity, background tasks, steering, edit cards, and session-scoped approvals are verified with Hub; exclusive shared MCP/Skill loading is gated to verified Claude Code versions.',
  }),
]);

export function runtimeFault(code, message, status = 400, extra = {}) {
  return Object.assign(new Error(message), { code, status, ...extra });
}

export function integrationByName(name) {
  return INTEGRATIONS.find(item => item.name === name) ?? null;
}

export function listIntegrations({ platform = process.platform, allPlatforms = false } = {}) {
  return allPlatforms
    ? INTEGRATIONS.slice()
    : INTEGRATIONS.filter(item => item.platforms.includes(platform));
}

export function isPlatformSupported(integration, platform = process.platform) {
  return Boolean(integration && integration.platforms.includes(platform));
}

export function experimentalReason(integration, lang = null) {
  if (!integration) return null;
  const zh = integration.experimentalZh ?? null;
  const en = integration.experimentalEn ?? zh;
  if (!zh && !en) return null;
  return msg(zh, en, lang);
}

export function integrationDescription(integration, lang = null) {
  if (!integration) return '';
  return msg(integration.descriptionZh, integration.descriptionEn, lang);
}

export function validateHubUrl(value, lang = null) {
  const raw = String(value ?? '').trim();
  let parsed;
  try { parsed = new URL(raw); } catch {
    throw runtimeFault('CONFIG_INVALID', msg(`Hub 地址格式无效：${raw}`, `Invalid Hub URL: ${raw}`, lang));
  }
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    throw runtimeFault('CONFIG_INVALID', msg(`Hub 地址只支持 http 或 https：${raw}`, `Hub URL must use http or https: ${raw}`, lang));
  }
  if (!parsed.hostname || parsed.username || parsed.password || parsed.search || parsed.hash) {
    throw runtimeFault('CONFIG_INVALID', msg(`Hub 地址不能包含认证信息、查询参数或片段：${raw}`, `Hub URL must not contain credentials, query string, or fragment: ${raw}`, lang));
  }
  return raw.replace(/\/+$/, '');
}

export function validateTokenValue(value, lang = null) {
  const token = String(value ?? '').replace(/[\r\n]/g, '').trim();
  if (!token) throw runtimeFault('INVALID_ARGUMENT', msg('访问 Token 不能为空。', 'Access token must not be empty.', lang));
  if (/[\s\u0000-\u001f\u007f]/.test(token) || token.length > 512) {
    throw runtimeFault('INVALID_ARGUMENT', msg('访问 Token 含有非法字符或长度过长。', 'Access token contains invalid characters or exceeds length limits.', lang));
  }
  return token;
}

export function validateReceiverCredentialValue(value, lang = null) {
  const credential = String(value ?? '').replace(/[\r\n]/g, '').trim();
  if (!receiverCredentialPattern.test(credential)) {
    throw runtimeFault('INVALID_ARGUMENT', msg(
      '接收端凭据格式无效，应为 hhr_ 开头的新格式凭据。',
      'Invalid receiver credential format (expected hhr_...).',
      lang,
    ));
  }
  return credential;
}

export function resolveSharedPaths(env = process.env, { root = null, platform = process.platform } = {}) {
  const home = env.HOME || env.USERPROFILE || homedir();
  const explicitRoot = root || env.HARNESSHUB_RECEIVER_HOME || null;
  const xdgConfig = env.XDG_CONFIG_HOME || path.join(home, '.config');
  const xdgData = env.XDG_DATA_HOME || path.join(home, '.local', 'share');
  let storageRoot = null;
  if (explicitRoot) {
    storageRoot = path.resolve(explicitRoot);
  } else if (platform === 'win32') {
    const localAppData = env.LOCALAPPDATA || path.join(env.USERPROFILE || home, 'AppData', 'Local');
    storageRoot = path.join(localAppData, 'HarnessHub', 'Receivers');
  }
  const sharedConfigDir = storageRoot || path.join(xdgConfig, 'harnesshub');
  return {
    platform,
    storageRoot,
    explicitRoot: Boolean(explicitRoot),
    xdgConfig,
    xdgData,
    sharedConfigDir,
    credentialFile: env.CREDENTIAL_FILE || path.join(sharedConfigDir, 'receiver-credential.env'),
    consoleConfigFile: path.join(sharedConfigDir, 'console.json'),
    controlFile: path.join(sharedConfigDir, 'console.lock.json'),
    legacyInstalledFile: path.join(sharedConfigDir, 'installed.json'),
  };
}

export function parseTargetName(rawTarget, { platform = process.platform, allowUnsupported = false, lang = null } = {}) {
  const target = String(rawTarget ?? '').trim();
  if (!target) throw runtimeFault('INVALID_ARGUMENT', msg('缺少目标名称。', 'Missing receiver target name.', lang));
  const at = target.indexOf('@');
  const integrationName = at >= 0 ? target.slice(0, at) : target;
  const instance = at >= 0 ? target.slice(at + 1) : null;
  const integration = integrationByName(integrationName);
  if (!integration) {
    throw runtimeFault('INVALID_ARGUMENT', msg(`未知的接收端类型：${integrationName}`, `Unknown receiver integration: ${integrationName}`, lang));
  }
  if (!allowUnsupported && !isPlatformSupported(integration, platform)) {
    throw runtimeFault('UNSUPPORTED_PLATFORM', msg(
      `${integration.name} 不支持在当前平台（${platform}）运行。`,
      `${integration.name} is not supported on this platform (${platform}).`,
      lang,
    ), 400);
  }
  if (at >= 0 && (!instance || !TARGET_SEGMENT.test(instance))) {
    throw runtimeFault('INVALID_ARGUMENT', msg(
      `实例名称不合法（仅允许字母、数字、.、_、-）：${target}`,
      `Invalid instance name (allowed: letters, digits, ., _, -): ${target}`,
      lang,
    ));
  }
  return { integration, instance, target: instance ? `${integration.name}@${instance}` : integration.name };
}

export function targetInstance(shared, rawTarget, options = {}) {
  const { integration, instance, target } = parseTargetName(rawTarget, { platform: shared.platform, ...options });
  const slug = `${integration.dirname}${instance ? `-${instance}` : ''}`;
  const serviceName = `${integration.serviceBase}${instance ? `-${instance}` : ''}`;
  const winServiceName = integration.winServiceBase
    ? `${integration.winServiceBase}${instance ? `-${instance}` : ''}`
    : null;

  let configDir;
  let dataDir;
  if (shared.storageRoot) {
    const baseDir = path.join(shared.storageRoot, target);
    configDir = path.join(baseDir, 'config');
    dataDir = path.join(baseDir, 'data');
  } else {
    configDir = path.join(shared.xdgConfig, slug);
    dataDir = path.join(shared.xdgData, slug);
  }

  return {
    target,
    integration,
    instance,
    slug,
    serviceName,
    winServiceName,
    configDir,
    dataDir,
    configFile: path.join(configDir, 'config.json'),
    tokenFile: path.join(configDir, 'token.env'),
    secretsFile: path.join(configDir, 'secrets.env'),
    proxyFile: path.join(configDir, 'proxy.env'),
    customEnvMetaFile: path.join(configDir, CUSTOM_ENV_META_FILE),
    customEnvDataFile: path.join(configDir, CUSTOM_ENV_DATA_FILE),
    restartFile: path.join(configDir, RESTART_REQUIRED_FILE),
    unitFile: path.join(configDir, 'service-unit.json'),
    logFile: path.join(dataDir, 'receiver.log'),
    previousLogFile: path.join(dataDir, 'receiver.log.previous'),
    exitFile: path.join(dataDir, 'exit.json'),
    lockFile: path.join(dataDir, 'runtime.lock.json'),
  };
}

export async function discoverTargets(shared, { allPlatforms = false } = {}) {
  const found = new Map();
  const addTarget = async rawTarget => {
    try {
      const item = targetInstance(shared, rawTarget, { allowUnsupported: allPlatforms });
      if (found.has(item.target)) return;
      const hasConfig = await existsRegularFile(item.configFile);
      const hasUnit = await existsRegularFile(item.unitFile);
      if (hasConfig || hasUnit) found.set(item.target, item);
    } catch { /* ignore foreign/invalid directory names */ }
  };

  if (shared.storageRoot) {
    const entries = await readdir(shared.storageRoot, { withFileTypes: true }).catch(() => []);
    for (const entry of entries) {
      if (entry.isDirectory()) await addTarget(entry.name);
    }
  } else {
    const entries = await readdir(shared.xdgConfig, { withFileTypes: true }).catch(() => []);
    for (const entry of entries) {
      if (!entry.isDirectory()) continue;
      for (const integration of listIntegrations({ platform: shared.platform, allPlatforms })) {
        if (entry.name === integration.dirname) {
          await addTarget(integration.name);
        } else if (entry.name.startsWith(`${integration.dirname}-`)) {
          const suffix = entry.name.slice(integration.dirname.length + 1);
          if (suffix) await addTarget(`${integration.name}@${suffix}`);
        }
      }
    }
  }

  return [...found.values()].sort((a, b) => a.target.localeCompare(b.target));
}

export async function existsRegularFile(file) {
  try {
    const info = await lstat(file);
    return info.isFile() || info.isSymbolicLink();
  } catch {
    return false;
  }
}

export async function readJsonSafe(file, fallback = null) {
  try {
    return JSON.parse(await readFile(file, 'utf8'));
  } catch {
    return fallback;
  }
}

/**
 * Record that a saved change needs a manual restart. The running process keeps serving with the
 * previous environment; the page derives `restartRequired` by comparing this timestamp with the
 * process start time, so a real restart clears it without deleting anything.
 */
export async function markRestartRequired(instanceOrFile, reason = 'config') {
  const file = typeof instanceOrFile === 'string' ? instanceOrFile : instanceOrFile?.restartFile;
  if (!file) return;
  await writePrivateFileAtomic(file, `${JSON.stringify({ at: Date.now(), reason })}\n`, 0o600).catch(() => {});
}

export async function readRestartRequired(instanceOrFile) {
  const file = typeof instanceOrFile === 'string' ? instanceOrFile : instanceOrFile?.restartFile;
  if (!file) return null;
  const record = await readJsonSafe(file, null);
  return record && Number.isFinite(Number(record.at))
    ? { at: Number(record.at), reason: typeof record.reason === 'string' ? record.reason : 'config' }
    : null;
}

/** Best-effort process start time from /proc; Windows/SCM supplies its own value instead. */
export async function processStartedAtIso(pid) {
  if (!Number.isSafeInteger(pid) || pid <= 0) return null;
  return stat(`/proc/${pid}`).then(info => info.mtime.toISOString()).catch(() => null);
}

/**
 * A saved-but-not-yet-live marker is pending until the current process actually started after it.
 * There is deliberately no grace window: an immediate save after start must still show the banner.
 * If no start time can be established, an active marker is treated as pending rather than hidden.
 */
export function restartRequiredFor(restart, since, active) {
  if ((active !== 'active' && active !== 'activating') || !restart) return false;
  const startedAtMs = since ? Date.parse(since) : NaN;
  return !Number.isFinite(startedAtMs) || Number(restart.at) > startedAtMs;
}

export async function ensurePrivateDir(dir, mode = 0o700) {
  await mkdir(dir, { recursive: true, mode });
  if (process.platform !== 'win32') await chmod(dir, mode).catch(() => {});
}

export async function writePrivateFileAtomic(file, content, mode = 0o600) {
  await ensurePrivateDir(path.dirname(file), 0o700);
  const tmp = `${file}.tmp.${process.pid}.${randomBytes(4).toString('hex')}`;
  try {
    await writeFile(tmp, content, { mode });
    if (process.platform !== 'win32') await chmod(tmp, mode).catch(() => {});
    await rename(tmp, file);
  } catch (error) {
    await unlink(tmp).catch(() => {});
    throw error;
  }
}

export async function readUnitMetadata(instance) {
  const raw = await readJsonSafe(instance.unitFile, null);
  if (!raw || typeof raw !== 'object') return null;
  return {
    version: raw.version ?? 2,
    managedBy: typeof raw.managedBy === 'string' ? raw.managedBy : 'node',
    enabled: raw.enabled !== false,
    acceptedExperimental: Boolean(raw.acceptedExperimental),
    updatedAt: typeof raw.updatedAt === 'string' ? raw.updatedAt : null,
  };
}

export async function writeUnitMetadata(instance, { enabled = true, acceptedExperimental = true } = {}) {
  const existing = await readJsonSafe(instance.unitFile, {}) ?? {};
  const next = {
    ...existing,
    version: 3,
    managedBy: 'node',
    enabled: Boolean(enabled),
    acceptedExperimental: Boolean(acceptedExperimental || existing.acceptedExperimental),
    updatedAt: new Date().toISOString(),
  };
  await writePrivateFileAtomic(instance.unitFile, `${JSON.stringify(next, null, 2)}\n`, 0o600);
  return next;
}

export function parseEnvText(text) {
  const map = {};
  for (const rawLine of String(text ?? '').split(/\r?\n/)) {
    const line = rawLine.trim();
    if (!line || line.startsWith('#')) continue;
    const eq = line.indexOf('=');
    if (eq <= 0) continue;
    const key = line.slice(0, eq).trim();
    let value = line.slice(eq + 1);
    if ((value.startsWith('"') && value.endsWith('"')) || (value.startsWith("'") && value.endsWith("'"))) {
      value = value.slice(1, -1);
    }
    if (SIMPLE_ENV_KEY.test(key)) map[key] = value;
  }
  return map;
}

export async function readEnvFile(file) {
  try {
    const info = await lstat(file);
    if (info.isSymbolicLink() || !info.isFile()) return {};
    return parseEnvText(await readFile(file, 'utf8'));
  } catch {
    return {};
  }
}

export async function writeEnvFile(file, entries, mode = 0o600) {
  const lines = [];
  for (const [key, value] of Object.entries(entries)) {
    if (value == null || value === '') continue;
    if (!SIMPLE_ENV_KEY.test(key) || !SAFE_ENV_VALUE.test(String(value))) {
      throw runtimeFault('INVALID_ARGUMENT', `Unsafe environment entry: ${key}`);
    }
    lines.push(`${key}=${value}`);
  }
  if (!lines.length) {
    await rm(file, { force: true });
    return;
  }
  await writePrivateFileAtomic(file, `${lines.join('\n')}\n`, mode);
}

export function scopedValue(name, secret, managedHubUrl) {
  const cleanUrl = validateHubUrl(managedHubUrl);
  return { [name]: secret, [MANAGED_HUB_URL_ENV]: cleanUrl };
}

export async function readScopedEnvValue(file, name, expectedHubUrl, { requireScopeOnMismatch = true } = {}) {
  const map = await readEnvFile(file);
  const value = map[name];
  if (!value) return { value: null, managedHubUrl: null, validScope: false };
  const recordedUrl = map[MANAGED_HUB_URL_ENV] ? normalizeHubUrl(map[MANAGED_HUB_URL_ENV]) : null;
  const expectedNormalized = expectedHubUrl ? normalizeHubUrl(expectedHubUrl) : null;
  if (recordedUrl && expectedNormalized && recordedUrl !== expectedNormalized && requireScopeOnMismatch) {
    return { value: null, managedHubUrl: recordedUrl, validScope: false, mismatch: true };
  }
  return { value, managedHubUrl: recordedUrl, validScope: !recordedUrl || !expectedNormalized || recordedUrl === expectedNormalized, mismatch: false };
}

export async function readConsoleConfig(shared) {
  const saved = await readJsonSafe(shared.consoleConfigFile, {}) ?? {};
  const port = consolePort(saved.port, defaultConsolePort);
  let hubUrl = null;
  if (typeof saved.hubUrl === 'string' && saved.hubUrl.trim()) {
    try { hubUrl = validateHubUrl(saved.hubUrl); } catch { hubUrl = null; }
  }
  const lang = typeof saved.lang === 'string' ? normalizeLang(saved.lang) : null;
  return { port, hubUrl, lang };
}

export async function saveConsoleConfig(shared, { port, hubUrl, lang } = {}) {
  const current = await readConsoleConfig(shared);
  const next = {
    port: port !== undefined && port !== null ? consolePort(port, current.port) : current.port,
    hubUrl: hubUrl !== undefined ? (hubUrl ? validateHubUrl(hubUrl) : null) : current.hubUrl,
    lang: lang !== undefined ? normalizeLang(lang) : current.lang,
  };
  await writePrivateFileAtomic(shared.consoleConfigFile, `${JSON.stringify(next, null, 2)}\n`, 0o600);
  return next;
}

export async function inferHubUrl(shared, preferred = null, env = process.env) {
  if (preferred) return validateHubUrl(preferred);
  if (env.HUB_URL?.trim()) return validateHubUrl(env.HUB_URL);
  const saved = await readConsoleConfig(shared);
  if (saved.hubUrl) return saved.hubUrl;
  for (const target of await discoverTargets(shared)) {
    const cfg = await readJsonSafe(target.configFile, null);
    const url = cfg?.hub?.base_url;
    if (typeof url === 'string' && url.trim()) {
      try { return validateHubUrl(url); } catch { /* ignore broken config */ }
    }
  }
  return DEFAULT_HUB_URL;
}

function isExecutableFileSync(file) {
  try {
    if (!statSync(file).isFile()) return false;
    accessSync(file, process.platform === 'win32' ? fsConstants.F_OK : fsConstants.X_OK);
    return true;
  } catch {
    return false;
  }
}

export function findOnPath(command, env = process.env, platform = process.platform) {
  const pathValue = env.PATH || env.Path || '';
  if (!pathValue) return null;
  const exts = platform === 'win32'
    ? String(env.PATHEXT || '.COM;.EXE;.BAT;.CMD').split(';').filter(Boolean)
    : [''];
  for (const dir of pathValue.split(path.delimiter)) {
    if (!dir) continue;
    for (const ext of exts) {
      const candidate = path.join(dir, `${command}${ext}`);
      if (existsSync(candidate) && isExecutableFileSync(candidate)) {
        return candidate;
      }
    }
  }
  return null;
}

async function resolveNpmShimEntry(shimPath) {
  const ext = path.extname(shimPath).toLowerCase();
  if (ext !== '.cmd' && ext !== '.bat' && ext !== '.ps1') return null;
  const content = await readFile(shimPath, 'utf8').catch(() => null);
  if (!content) return null;
  const dir = path.dirname(shimPath);
  // Standard npm .cmd shim: `"%_prog%"  "%dp0%\node_modules\pkg\bin.js" %*`
  const match = /"%_prog%"\s+"%dp0%\\([^"\r\n]+)"/i.exec(content)
    || /"\$basedir\/([^"\r\n]+)"/i.exec(content);
  if (!match) {
    throw runtimeFault('CONFIG_INVALID', msg(
      `无法从 npm 启动脚本解析真正的 Node 入口：${shimPath}`,
      `Cannot resolve Node entrypoint from npm shim: ${shimPath}`,
    ));
  }
  const resolved = path.resolve(dir, match[1].replaceAll('\\', path.sep));
  if (!existsSync(resolved)) {
    throw runtimeFault('CONFIG_INVALID', msg(`入口文件不存在：${resolved}`, `Resolved entrypoint does not exist: ${resolved}`));
  }
  return resolved;
}

async function resolvePackageDirEntry(dir, programName) {
  const pkgPath = path.join(dir, 'package.json');
  const pkg = await readJsonSafe(pkgPath, null);
  if (pkg && pkg.bin) {
    const rel = typeof pkg.bin === 'string' ? pkg.bin : pkg.bin[programName] ?? Object.values(pkg.bin)[0];
    if (typeof rel === 'string') {
      const candidate = path.resolve(dir, rel);
      if (existsSync(candidate)) return candidate;
    }
  }
  const scopedDirs = [
    path.join(dir, 'node_modules'),
    dir,
  ];
  for (const base of scopedDirs) {
    const entries = await readdir(base, { withFileTypes: true }).catch(() => []);
    for (const entry of entries) {
      if (entry.isDirectory() && entry.name.startsWith('@')) {
        const sub = await readdir(path.join(base, entry.name), { withFileTypes: true }).catch(() => []);
        for (const inner of sub) {
          if (inner.isDirectory()) {
            const innerPkg = await readJsonSafe(path.join(base, entry.name, inner.name, 'package.json'), null);
            const rel = typeof innerPkg?.bin === 'string' ? innerPkg.bin : innerPkg?.bin?.[programName];
            if (typeof rel === 'string') {
              const target = path.resolve(base, entry.name, inner.name, rel);
              if (existsSync(target)) return target;
            }
          }
        }
      }
    }
  }
  return null;
}

export async function resolveExecutable(integration, candidate, { env = process.env, platform = process.platform, lang = null } = {}) {
  const raw = String(candidate ?? '').trim();
  let target = raw;
  if (!target) {
    target = env[integration.binVar]?.trim() || findOnPath(integration.program, env, platform) || '';
  }
  if (!target) {
    throw runtimeFault('EXECUTABLE_NOT_FOUND', msg(
      `找不到 ${integration.program}，可通过 ${integration.binVar} 或选择程序路径指定。`,
      `Could not find ${integration.program}; set ${integration.binVar} or pass --bin.`,
      lang,
    ));
  }
  if (!path.isAbsolute(target) && !target.includes('/') && !target.includes('\\')) {
    const onPath = findOnPath(target, env, platform);
    if (onPath) target = onPath;
  }
  const abs = path.resolve(target);
  const info = await stat(abs).catch(() => null);
  if (!info) {
    throw runtimeFault('EXECUTABLE_NOT_FOUND', msg(`找不到程序路径：${abs}`, `Program path does not exist: ${abs}`, lang));
  }

  // A provider may own the native launcher layout (Codex desktop builds, MiniMax
  // Code's official installer). Ask for that resolution before falling back to the
  // generic file/directory conventions; only a real file from the provider counts.
  const providerTarget = await providerResolvedExecutable(integration.name, { [integration.section]: { executable: abs } }, { platform })
    .catch(() => null);
  const providerEntry = providerTarget && await existsRegularFile(providerTarget) ? providerTarget : null;

  let resolved = abs;
  if (info.isDirectory()) {
    const found = providerEntry ?? await resolvePackageDirEntry(abs, integration.program);
    if (!found) {
      throw runtimeFault('CONFIG_INVALID', msg(`目录里没有 ${integration.program} 的可执行入口：${abs}`, `Directory has no ${integration.program} entrypoint: ${abs}`, lang));
    }
    resolved = found;
  } else if (providerEntry) {
    resolved = await realpath(providerEntry).catch(() => providerEntry);
  } else {
    const shimTarget = await resolveNpmShimEntry(abs);
    if (shimTarget) resolved = shimTarget;
    else resolved = await realpath(abs).catch(() => abs);
  }

  const mismatch = await programPathMismatch(integration.program, resolved, { lang });
  if (mismatch) throw runtimeFault('CONFIG_INVALID', mismatch);

  if (integration.name === 'claude-code' && resolved.toLowerCase().endsWith('.exe')) {
    throw runtimeFault('CONFIG_INVALID', msg(
      '不支持 Windows 版 claude.exe，请使用 WSL/Linux 中的 Claude Code。',
      'Windows claude.exe is not supported; use Claude Code inside Linux/WSL.',
      lang,
    ));
  }
  return resolved;
}

async function detectWslWindowsProfile() {
  if (process.platform !== 'linux' || !existsSync('/mnt/c/Windows/System32/cmd.exe')) return null;
  try {
    const { stdout } = await execFileAsync('/mnt/c/Windows/System32/cmd.exe', ['/c', 'echo %USERPROFILE%'], { timeout: 2500 });
    const winProfile = stdout.trim();
    if (!winProfile || winProfile.includes('%')) return null;
    const { stdout: wsl } = await execFileAsync('wslpath', ['-u', winProfile], { timeout: 2500 });
    return wsl.trim() || null;
  } catch {
    return null;
  }
}

async function newestWindowsCodexExe(localAppDataRoot) {
  const binDir = path.join(localAppDataRoot, 'OpenAI', 'Codex', 'bin');
  const entries = await readdir(binDir, { withFileTypes: true }).catch(() => []);
  const builds = [];
  for (const entry of entries) {
    if (!entry.isDirectory()) continue;
    const exe = path.join(binDir, entry.name, 'codex.exe');
    const info = await stat(exe).catch(() => null);
    if (info?.isFile()) builds.push({ exe, mtimeMs: info.mtimeMs });
  }
  builds.sort((a, b) => b.mtimeMs - a.mtimeMs);
  return builds[0]?.exe ?? null;
}

async function readVersionSafe(file) {
  if (!file) return null;
  try {
    const ext = path.extname(file).toLowerCase();
    const cmd = ext === '.mjs' || ext === '.js' ? process.execPath : file;
    const args = ext === '.mjs' || ext === '.js' ? [file, '--version'] : ['--version'];
    const { stdout } = await execFileAsync(cmd, args, { timeout: 3000 });
    return stdout.replace(/\r/g, '').trim().split('\n').at(-1) || null;
  } catch {
    return null;
  }
}

export async function listCandidates(shared, integrationName, { env = process.env, lang = null } = {}) {
  const integration = integrationByName(integrationName);
  if (!integration || !isPlatformSupported(integration, shared.platform)) return [];
  const results = [];
  const seen = new Set();
  const push = async (rawPath, label) => {
    if (!rawPath) return;
    try {
      const resolved = await resolveExecutable(integration, rawPath, { env, platform: shared.platform, lang });
      if (seen.has(resolved)) return;
      seen.add(resolved);
      results.push({ path: resolved, label });
    } catch { /* skip unusable candidate */ }
  };

  if (integration.name === 'claude-code') {
    const bundled = await resolveProgramExecutable('claude-code', {}, { platform: shared.platform });
    if (bundled) {
      const ver = await readVersionSafe(bundled);
      await push(bundled, msg(
        `Agent SDK 自带的 Claude Code（${ver ?? '版本未知'}，推荐）`,
        `Claude Code bundled with Agent SDK (${ver ?? 'unknown version'}, recommended)`,
        lang,
      ));
    }
  }

  const fromEnv = env[integration.binVar]?.trim();
  if (fromEnv) await push(fromEnv, `${integration.binVar}`);

  const fromPath = findOnPath(integration.program, env, shared.platform);
  if (fromPath) {
    const ver = await readVersionSafe(fromPath);
    const scopeLabel = shared.platform === 'win32'
      ? msg(`系统 PATH 中的 ${integration.program}（${ver ?? '版本未知'}）`, `${integration.program} on PATH (${ver ?? 'unknown version'})`, lang)
      : msg(`当前环境里的 ${integration.program}（${ver ?? '版本未知'}）`, `${integration.program} in current environment (${ver ?? 'unknown version'})`, lang);
    await push(fromPath, scopeLabel);
  }

  if (integration.name === 'antigravity' && shared.platform === 'linux') {
    const home = env.HOME || homedir();
    const localAgy = path.join(home, '.local', 'bin', 'agy');
    if (existsSync(localAgy)) await push(localAgy, msg('本地 ~/.local/bin/agy', 'Local ~/.local/bin/agy', lang));
  }

  if (integration.name === 'minimax-code') {
    const home = env.HOME || env.USERPROFILE || homedir();
    const root = env.MCODE_INSTALL_DIR?.trim() || path.join(home, '.minimax-code');
    const launcher = shared.platform === 'win32' ? path.join(root, 'mcode.cmd') : path.join(root, 'bin', 'mcode');
    if (existsSync(launcher)) await push(launcher, msg('MiniMax Code 官方安装器默认位置', 'MiniMax Code official installer location', lang));
  }

  if (integration.name === 'codex-app-server') {
    if (shared.platform === 'win32') {
      const localAppData = env.LOCALAPPDATA || path.join(env.USERPROFILE || homedir(), 'AppData', 'Local');
      const desktopExe = await newestWindowsCodexExe(localAppData);
      if (desktopExe) await push(desktopExe, msg('Codex 桌面端自带构建', 'Codex Desktop built-in binary', lang));
    } else {
      const wslProfile = await detectWslWindowsProfile();
      if (wslProfile) {
        const desktopExe = await newestWindowsCodexExe(path.join(wslProfile, 'AppData', 'Local'));
        if (desktopExe) await push(desktopExe, msg('Windows 桌面端的 Codex', 'Codex from Windows desktop', lang));
      }
    }
  }

  const managedRoot = shared.storageRoot || path.join(shared.xdgData, 'harnesshub');
  for (const item of await installedPrograms(managedRoot, integration.name, { lang }).catch(() => [])) {
    await push(item.path, item.label);
  }

  return results;
}

export async function codexPrepareHome(homeDir) {
  await ensurePrivateDir(homeDir, 0o700);
  const tomlPath = path.join(homeDir, 'config.toml');
  const existing = await readFile(tomlPath, 'utf8').catch(() => null);
  if (existing && /^cli_auth_credentials_store\b/m.test(existing)) return;
  const next = `cli_auth_credentials_store = "file"\n${existing ?? ''}`;
  await writePrivateFileAtomic(tomlPath, next, 0o600);
}

export function wslCodexDataRoot(instance, executable, env = process.env, lang = null) {
  if (process.platform !== 'linux' || !String(executable).toLowerCase().endsWith('.exe')) {
    return instance.dataDir;
  }
  const explicit = env.CODEX_WINDOWS_DIR?.trim();
  if (explicit) return explicit;
  const match = /^(\/mnt\/[a-zA-Z]\/Users\/[^/]+)\/AppData\/Local\//.exec(executable);
  if (!match) {
    throw runtimeFault('CONFIG_INVALID', msg(
      'Windows 版 Codex 的专用目录必须在 Windows 盘上：请通过 CODEX_WINDOWS_DIR=/mnt/<盘符>/... 指定。',
      'Dedicated home for Windows codex.exe must live on a Windows drive: set CODEX_WINDOWS_DIR=/mnt/<drive>/....',
      lang,
    ));
  }
  return path.join(match[1], 'AppData', 'Local', 'HarnessHub', instance.slug);
}

function declaredDependencyVersion(pkgJsonPath, depName, fallback = '') {
  try {
    const pkg = JSON.parse(readFileSync(pkgJsonPath, 'utf8'));
    const raw = pkg?.dependencies?.[depName] ?? pkg?.optionalDependencies?.[depName];
    return typeof raw === 'string' && raw.trim() ? raw.replace(/^[^0-9]*/, '') : fallback;
  } catch {
    return fallback;
  }
}

async function probeBrowserPreviewModule(root) {
  const entry = path.join(root, 'common', 'browser-preview.mjs');
  if (existsSync(entry)) {
    try {
      const mod = await import(pathToFileURL(entry).href);
      if (typeof mod.browserPreviewStatus === 'function') {
        const res = await mod.browserPreviewStatus();
        if (res && typeof res === 'object') {
          return {
            available: Boolean(res.available),
            version: res.installedVersion ?? null,
            modulePath: res.modulePath ?? null,
            packagePath: res.modulePath ?? null,
            code: res.code ?? (res.available ? null : 'PLAYWRIGHT_MISSING'),
            expectedVersion: res.expectedVersion ?? null,
            installedVersion: res.installedVersion ?? null,
            reason: res.reason ?? null,
          };
        }
      }
    } catch { /* probe unavailable */ }
  }
  return {
    available: false,
    version: null,
    modulePath: null,
    packagePath: null,
    code: 'PLAYWRIGHT_MISSING',
    expectedVersion: null,
    installedVersion: null,
    reason: null,
  };
}

async function probeClaudeSdkModule(root) {
  const statusEntry = path.join(root, 'claude-code', 'src', 'sdk-package.mjs');
  if (existsSync(statusEntry)) {
    try {
      const mod = await import(pathToFileURL(statusEntry).href);
      if (typeof mod.claudeSdkStatus === 'function') {
        const res = await mod.claudeSdkStatus();
        if (res && typeof res === 'object') {
          const mismatch = res.code === 'VERSION_MISMATCH';
          const sdkInstalled = !mismatch && (
            typeof res.sdkInstalled === 'boolean'
              ? res.sdkInstalled
              : Boolean(res.available || ((res.version || res.resolvedFrom) && res.code !== 'SDK_MISSING'))
          );
          return {
            sdkAvailable: sdkInstalled,
            sdkVersion: res.version ?? res.installedVersion ?? null,
            bundledBinary: res.nativeExecutable ?? null,
            resolvedFrom: res.resolvedFrom ?? null,
            contractCode: res.code ?? null,
            expectedVersion: res.expectedVersion ?? null,
            installedVersion: res.installedVersion ?? res.version ?? null,
            claudeCodeVersion: res.claudeCodeVersion ?? null,
            contractReason: res.reason ?? null,
          };
        }
      }
    } catch { /* probe unavailable */ }
  }
  return {
    sdkAvailable: false,
    sdkVersion: null,
    bundledBinary: null,
    resolvedFrom: null,
    contractCode: 'SDK_MISSING',
    expectedVersion: null,
    installedVersion: null,
    claudeCodeVersion: null,
    contractReason: null,
  };
}

export async function inspectOptionalCapabilities({
  env = process.env,
  platform = process.platform,
  lang = null,
  root = RECEIVER_ROOT,
} = {}) {
  const browserAnchor = path.join(root, 'common', 'browser-preview', 'package.json');
  const pwVer = declaredDependencyVersion(browserAnchor, 'playwright-core', '1.65.1');
  const isReadableReason = value => typeof value === 'string' && value.trim().length > 0 && !/^[A-Z0-9_]+$/.test(value.trim());
  const bpStatus = await probeBrowserPreviewModule(root);
  const bpExpected = bpStatus.expectedVersion ?? (pwVer || null);
  const pwSpec = bpExpected ? `playwright-core@${bpExpected}` : 'playwright-core';
  const browserPreview = bpStatus.available
    ? {
      available: true,
      version: bpStatus.version,
      modulePath: bpStatus.modulePath,
      packagePath: bpStatus.packagePath,
      code: null,
      expectedVersion: bpExpected,
      installedVersion: bpStatus.installedVersion ?? bpStatus.version,
      reason: null,
      hint: null,
    }
    : {
      available: false,
      version: bpStatus.installedVersion ?? null,
      modulePath: bpStatus.modulePath ?? null,
      packagePath: bpStatus.packagePath ?? null,
      code: bpStatus.code || 'PLAYWRIGHT_MISSING',
      expectedVersion: bpExpected,
      installedVersion: bpStatus.installedVersion ?? null,
      reason: bpStatus.code || 'DEPENDENCY_MISSING',
      hint: (isReadableReason(bpStatus.reason) ? bpStatus.reason.trim() : null) || msg(
        `未检测到 playwright-core：隔离浏览器预览（browser_open/draft）不可用，其他接收端与核心功能正常。如需启用，可在同一 npm 前缀执行 npm i -g ${pwSpec}（勿写入只读程序目录）。`,
        `playwright-core is not installed: isolated browser preview (browser_open/draft) is unavailable while core receiver features work normally. Install with npm i -g ${pwSpec} in the same global prefix to enable it.`,
        lang,
      ),
    };

  if (platform !== 'linux') {
    return {
      browserPreview,
      claudeCode: {
        platformSupported: false,
        available: false,
        sdkAvailable: false,
        bundledBinaryAvailable: false,
        cliAvailable: false,
        mode: 'unsupported',
        sdkVersion: null,
        expectedVersion: null,
        installedVersion: null,
        claudeCodeVersion: null,
        executable: null,
        resolvedFrom: null,
        code: 'UNSUPPORTED_PLATFORM',
        reason: 'UNSUPPORTED_PLATFORM',
        hint: msg(
          'Claude Code 接收端仅支持 Linux / WSL2，当前平台不启用。',
          'Claude Code receiver is supported on Linux / WSL2 only.',
          lang,
        ),
      },
    };
  }

  const claudePkgAnchor = path.join(root, 'claude-code', 'package.json');
  const sdkPin = declaredDependencyVersion(claudePkgAnchor, '@anthropic-ai/claude-agent-sdk', '0.3.319');
  const {
    sdkAvailable, sdkVersion, bundledBinary, resolvedFrom, contractCode, expectedVersion: ccExpected, installedVersion: ccInstalled, claudeCodeVersion, contractReason,
  } = await probeClaudeSdkModule(root);
  const ccEffectiveExpected = ccExpected ?? (sdkPin || null);
  const sdkSpec = ccEffectiveExpected ? `@anthropic-ai/claude-agent-sdk@${ccEffectiveExpected}` : '@anthropic-ai/claude-agent-sdk';
  const bundledBinaryAvailable = Boolean(bundledBinary);

  const configuredBin = env.CLAUDE_BIN?.trim() || null;
  let externalCli = null;
  if (configuredBin && existsSync(configuredBin) && isExecutableFileSync(configuredBin) && !configuredBin.toLowerCase().endsWith('.exe')) {
    externalCli = configuredBin;
  } else {
    const onPath = findOnPath('claude', env, 'linux');
    if (onPath && !onPath.toLowerCase().endsWith('.exe')) externalCli = onPath;
  }
  const cliAvailable = Boolean(externalCli);
  const mismatch = contractCode === 'VERSION_MISMATCH';
  const available = !mismatch && sdkAvailable && (bundledBinaryAvailable || cliAvailable);
  const mode = mismatch || !sdkAvailable
    ? 'unavailable'
    : bundledBinaryAvailable
      ? 'bundled-sdk'
      : cliAvailable
        ? 'external-cli'
        : 'unavailable';

  let code = null;
  let reason = null;
  let hint = null;
  if (mismatch || !sdkAvailable) {
    code = contractCode || 'SDK_MISSING';
    reason = code;
    hint = (isReadableReason(contractReason) ? contractReason.trim() : null) || (cliAvailable
      ? msg(
        `检测到本机 claude (${externalCli})，但缺少匹配版本的 @anthropic-ai/claude-agent-sdk；Claude Code 接收端不可用（其他接收端不受影响）。可按需在同 npm 前缀执行：npm i -g ${sdkSpec}`,
        `Found local claude (${externalCli}), but matching @anthropic-ai/claude-agent-sdk is missing; Claude Code receiver is unavailable (other receivers are unaffected). Enable via: npm i -g ${sdkSpec}`,
        lang,
      )
      : msg(
        `未检测到匹配版本的 @anthropic-ai/claude-agent-sdk，Claude Code 接收端不可用（其他接收端不受影响）；如需启用请在同 npm 前缀执行：npm i -g ${sdkSpec}`,
        `Matching @anthropic-ai/claude-agent-sdk is not installed; Claude Code receiver is unavailable (other receivers are unaffected). Enable via: npm i -g ${sdkSpec}`,
        lang,
      ));
  } else if (!bundledBinaryAvailable && !cliAvailable) {
    code = contractCode || 'NATIVE_MISSING';
    reason = 'SDK_BINARY_MISSING';
    hint = (isReadableReason(contractReason) ? contractReason.trim() : null) || msg(
      '已安装 @anthropic-ai/claude-agent-sdk JS 包但未检测到内置平台二进制文件，也未找到本机 claude；请安装本机 claude 并通过 --bin / CLAUDE_BIN 指定。',
      '@anthropic-ai/claude-agent-sdk JS package is present without a bundled native binary and no claude CLI was found; pass --bin / CLAUDE_BIN.',
      lang,
    );
  } else if (!bundledBinaryAvailable && cliAvailable) {
    code = contractCode || 'NATIVE_MISSING';
    reason = 'SDK_BINARY_MISSING';
    hint = msg(
      `Agent SDK 未附带内置二进制，将使用本机 claude（${externalCli}）。`,
      `Agent SDK has no bundled binary; using local claude (${externalCli}).`,
      lang,
    );
  }

  return {
    browserPreview,
    claudeCode: {
      platformSupported: true,
      available,
      sdkAvailable: !mismatch && sdkAvailable,
      bundledBinaryAvailable,
      cliAvailable,
      mode,
      sdkVersion,
      expectedVersion: ccEffectiveExpected,
      installedVersion: ccInstalled ?? sdkVersion,
      claudeCodeVersion: claudeCodeVersion ?? null,
      executable: bundledBinary ?? externalCli ?? null,
      resolvedFrom,
      code,
      reason,
      hint,
    },
  };
}

export async function ensureClaudeDependencies({ env = process.env, lang = null, bin = null, root = RECEIVER_ROOT } = {}) {
  const { claudeCode } = await inspectOptionalCapabilities({ env, platform: 'linux', lang, root });
  if (!claudeCode.sdkAvailable) {
    throw runtimeFault('CLAUDE_SDK_MISSING', claudeCode.hint, 400);
  }
  if (bin || claudeCode.bundledBinaryAvailable || claudeCode.cliAvailable) {
    return claudeCode.executable;
  }
  throw runtimeFault('EXECUTABLE_NOT_FOUND', claudeCode.hint || msg(
    '找不到 Claude Code 可执行文件，请通过 --bin 或 CLAUDE_BIN 指定本机 claude 路径。',
    'Could not locate Claude Code executable; pass --bin or set CLAUDE_BIN.',
    lang,
  ), 400);
}

export async function initializeInstanceConfig(shared, instance, {
  hubUrl: rawHubUrl,
  bin = null,
  env = process.env,
  lang = null,
  root = RECEIVER_ROOT,
} = {}) {
  const cleanHubUrl = validateHubUrl(rawHubUrl || await inferHubUrl(shared, null, env), lang);
  const existing = await readJsonSafe(instance.configFile, null);
  const existingExecutable = existing?.[instance.integration.section]?.executable ?? null;

  let executable = null;
  if (instance.integration.name === 'claude-code') {
    const explicitOrEnv = bin || env[instance.integration.binVar]?.trim() || null;
    const requestedBin = explicitOrEnv || existingExecutable || null;
    await ensureClaudeDependencies({ env, lang, bin: requestedBin, root });
    if (explicitOrEnv) {
      executable = await resolveExecutable(instance.integration, explicitOrEnv, { env, platform: shared.platform, lang });
    } else if (existingExecutable) {
      executable = await resolveExecutable(instance.integration, existingExecutable, { env, platform: shared.platform, lang });
    } else {
      executable = null; // bundled Agent SDK resolved dynamically
    }
  } else {
    const candidate = bin || env[instance.integration.binVar]?.trim() || existingExecutable || null;
    if (candidate) {
      executable = await resolveExecutable(instance.integration, candidate, { env, platform: shared.platform, lang });
    } else {
      const candidates = await listCandidates(shared, instance.integration.name, { env, lang });
      if (!candidates.length) {
        throw runtimeFault('EXECUTABLE_NOT_FOUND', msg(
          `找不到 ${instance.integration.program} 可执行文件，请先安装或通过 --bin / ${instance.integration.binVar} 指定路径。`,
          `Could not locate ${instance.integration.program}; install it or pass --bin / ${instance.integration.binVar}.`,
          lang,
        ));
      }
      executable = candidates[0].path;
    }
  }

  await ensurePrivateDir(instance.configDir, 0o700);
  await ensurePrivateDir(instance.dataDir, 0o700);

  let dataRoot = instance.dataDir;
  if (instance.integration.name === 'codex-app-server' && executable) {
    dataRoot = wslCodexDataRoot(instance, executable, env, lang);
  }
  const section = instance.integration.section;
  const homeSubdir = section === 'dsh' ? 'dsh-home' : `${section}-home`;
  const homePath = path.join(dataRoot, homeSubdir);
  const workspacePath = path.join(dataRoot, 'workspace');
  const stateDir = existing?.state_dir || path.join(instance.dataDir, 'connector-state');

  if (instance.integration.name === 'codex-app-server') {
    await codexPrepareHome(homePath);
  } else {
    await ensurePrivateDir(homePath, 0o700);
  }
  await ensurePrivateDir(workspacePath, 0o700);
  await ensurePrivateDir(stateDir, 0o700);

  let nextConfig;
  if (existing && typeof existing === 'object') {
    nextConfig = structuredClone(existing);
    nextConfig.hub = {
      ...(nextConfig.hub ?? {}),
      base_url: cleanHubUrl,
      token_env: nextConfig.hub?.token_env ?? instance.integration.tokenVar,
      credential_env: nextConfig.hub?.credential_env ?? instance.integration.credentialVar,
    };
    nextConfig[section] = {
      ...(nextConfig[section] ?? {}),
      executable,
      home: nextConfig[section]?.home ?? homePath,
      workspace: nextConfig[section]?.workspace ?? workspacePath,
    };
    if (section === 'minimax' && nextConfig.minimax) {
      nextConfig.minimax.api_key_env ??= 'MINIMAX_API_KEY';
    }
    if (section === 'dsh') {
      if (nextConfig.dsh.api_key_source === 'hub' || !nextConfig.dsh.api_key_source) {
        nextConfig.dsh.api_key_source = 'env';
        nextConfig.dsh.api_key_env ??= 'DEEPSEEK_API_KEY';
      }
    }
    nextConfig.state_dir = stateDir;
  } else {
    const baseSection = {
      executable,
      home: homePath,
      workspace: workspacePath,
      model: null,
    };
    if (section === 'codex') {
      Object.assign(baseSection, { sandbox: 'read-only', approval_policy: 'on-request' });
    } else if (section === 'antigravity' || section === 'claude' || section === 'minimax') {
      baseSection.reasoning_effort = null;
      if (section === 'minimax') Object.assign(baseSection, { api_key_env: 'MINIMAX_API_KEY', region: null });
    } else if (section === 'dsh') {
      Object.assign(baseSection, {
        profile: 'acp',
        api_key_source: 'env',
        api_key_env: 'DEEPSEEK_API_KEY',
        stdout_guard: 'tagged',
        guard_tags: ['[llm-deepseek-account]'],
      });
    }
    nextConfig = {
      hub: {
        base_url: cleanHubUrl,
        token_env: instance.integration.tokenVar,
        credential_env: instance.integration.credentialVar,
      },
      [section]: baseSection,
      state_dir: stateDir,
      models: [],
      ...(section === 'dsh' ? { quotas: { enabled: true, balance_url: 'https://api.deepseek.com/user/balance', stale_after_seconds: 900 } } : {}),
      poll: {
        inbox_ms: 2000,
        discovery_ms: 10000,
        backoff_ms: [1000, 2000, 5000, 10000, 30000],
        permission_timeout_ms: 600000,
        ...(section === 'dsh' ? { message_lookup_pages: 20 } : {}),
      },
    };
  }

  await writePrivateFileAtomic(instance.configFile, `${JSON.stringify(nextConfig, null, 2)}\n`, 0o600);
  return { config: nextConfig, upgraded: Boolean(existing) };
}

export async function declaredSecretsFor(instance, config = null) {
  const cfg = config ?? await readJsonSafe(instance.configFile, null);
  const extra = [...(instance.integration.secrets ?? [])];
  if (cfg?.hub?.token_env) extra.push(cfg.hub.token_env);
  if (cfg?.hub?.credential_env) extra.push(cfg.hub.credential_env);
  if (cfg?.dsh?.api_key_env) extra.push(cfg.dsh.api_key_env);
  if (cfg?.minimax?.api_key_env) extra.push(cfg.minimax.api_key_env);
  if (cfg?.antigravity) extra.push('GEMINI_API_KEY', 'GOOGLE_API_KEY');
  if (cfg?.claude) extra.push('ANTHROPIC_API_KEY', 'CLAUDE_CODE_OAUTH_TOKEN');
  const fromExtensions = cfg ? await combinedSecretNames(cfg, { configFile: instance.configFile }).catch(() => []) : [];
  return [...new Set([...extra, ...fromExtensions])];
}

export async function collectInstanceSecrets(shared, instance, hostEnv = process.env) {
  const tokenMap = await readEnvFile(instance.tokenFile);
  const secretsMap = await readEnvFile(instance.secretsFile);
  const proxyMap = await readEnvFile(instance.proxyFile);
  const credMap = await readEnvFile(shared.credentialFile);
  const declaredSecrets = await declaredSecretsFor(instance);
  const customEnv = await readEffectiveCustomEnv({
    instanceConfigFile: instance.configFile,
    globalConfigFile: globalCustomEnvConfigFile(shared.sharedConfigDir),
    declaredSecrets,
    sensitiveNames: [...(instance.integration.secrets ?? []), 'GEMINI_API_KEY', 'GOOGLE_API_KEY',
      ...(instance.integration.section === 'minimax' ? ['MINIMAX_API_KEY'] : [])],
    env: hostEnv,
  }).catch(() => ({ secretValues: [] }));
  return collectSecretValues({
    values: [
      ...(customEnv.secretValues ?? []),
      tokenMap[TOKEN_ENV_NAME],
      credMap[CREDENTIAL_ENV_NAME],
      ...Object.values(secretsMap),
      ...Object.values(proxyMap),
    ],
    envs: [hostEnv],
  });
}

function minimalBaseEnv(hostEnv = process.env) {
  const out = {};
  const hostByUpper = new Map();
  for (const [k, v] of Object.entries(hostEnv)) {
    if (v !== undefined) hostByUpper.set(k.toUpperCase(), [k, v]);
  }
  for (const name of BASE_HOST_ENV_KEYS) {
    const match = hostByUpper.get(name.toUpperCase());
    if (match) out[match[0]] = match[1];
  }
  return out;
}

export async function buildInstanceEnvironment(shared, instance, config, hostEnv = process.env, {
  hubAuth = 'required',
  lang = null,
} = {}) {
  const env = minimalBaseEnv(hostEnv);
  const effectiveLang = normalizeLang(lang) || normalizeLang(hostEnv.HARNESSHUB_LANG);
  if (effectiveLang) env.HARNESSHUB_LANG = effectiveLang;

  // Custom per-instance env (validated fail-closed): receiver-wide defaults first, then the
  // instance's overrides. Declared secret names are allowed here and are scoped per instance.
  const declaredSecrets = await declaredSecretsFor(instance, config);
  const custom = await readEffectiveCustomEnv({
    instanceConfigFile: instance.configFile,
    globalConfigFile: globalCustomEnvConfigFile(shared.sharedConfigDir),
    declaredSecrets,
    sensitiveNames: [
      ...(instance.integration.secrets ?? []),
      ...(instance.integration.optionalApiKeyEnv ? [instance.integration.optionalApiKeyEnv] : []),
      'GEMINI_API_KEY', 'GOOGLE_API_KEY',
    ],
  });
  const customNames = [...(custom.names ?? [])];
  for (const [key, value] of Object.entries(custom.values ?? {})) {
    env[key] = value;
  }

  const hubBaseUrl = config?.hub?.base_url;
  const tokenVar = config?.hub?.token_env || instance.integration.tokenVar;
  const credentialVar = config?.hub?.credential_env || instance.integration.credentialVar;

  const tokenScoped = hubAuth === 'omit' ? {} : await readScopedEnvValue(instance.tokenFile, tokenVar, hubBaseUrl, { requireScopeOnMismatch: true });
  const credScoped = hubAuth === 'omit' ? {} : await readScopedEnvValue(shared.credentialFile, credentialVar, hubBaseUrl, { requireScopeOnMismatch: false });
  const credMatches = credScoped.value && (!credScoped.managedHubUrl || !hubBaseUrl || credScoped.managedHubUrl === normalizeHubUrl(hubBaseUrl));

  if (tokenScoped.value) {
    env[tokenVar] = tokenScoped.value;
    if (tokenScoped.managedHubUrl) env[MANAGED_HUB_URL_ENV] = tokenScoped.managedHubUrl;
  } else if (credMatches) {
    env[credentialVar] = credScoped.value;
    if (credScoped.managedHubUrl) env[MANAGED_HUB_URL_ENV] = credScoped.managedHubUrl;
  } else if (hubAuth !== 'optional' && hubAuth !== 'omit') {
    throw runtimeFault('AUTH_MISSING', msg(
      `实例 ${instance.target} 缺少适用于 ${hubBaseUrl ?? '当前 Hub'} 的认证 Token 或接收端凭据。`,
      `Instance ${instance.target} lacks a matching access token or receiver credential for ${hubBaseUrl ?? 'this Hub'}.`,
      lang,
    ), 401);
  }

  const secretsMap = await readEnvFile(instance.secretsFile);
  for (const [k, v] of Object.entries(secretsMap)) env[k] = v;

  const proxyMap = await readEnvFile(instance.proxyFile);
  const proxyKeys = ['HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY'];
  let hasProxy = false;
  for (const key of proxyKeys) {
    if (proxyMap[key]) {
      env[key] = proxyMap[key];
      hasProxy = true;
    }
  }
  if (hasProxy || proxyMap.NODE_USE_ENV_PROXY === '1') {
    env.NODE_USE_ENV_PROXY = '1';
  }

  return {
    env,
    customNames,
    authMode: tokenScoped.value ? 'token' : credMatches ? 'discovery' : 'none',
    tokenPresent: Boolean(tokenScoped.value),
    credentialPresent: Boolean(credMatches),
  };
}

export async function buildNativeCommandEnvironment(shared, instance, config, hostEnv = process.env, { lang = null } = {}) {
  const { env, customNames } = await buildInstanceEnvironment(shared, instance, config, hostEnv, {
    hubAuth: 'optional',
    lang,
  });
  const section = config?.[instance.integration.section] ?? {};
  const home = section.home;

  if (instance.integration.name === 'antigravity' && home) {
    await ensurePrivateDir(home, 0o700);
    const agyEnv = antigravityEnvironment(home, env);
    delete agyEnv.GEMINI_API_KEY;
    delete agyEnv.GOOGLE_API_KEY;
    return { env: agyEnv, home, executable: section.executable };
  }

  if (instance.integration.name === 'codex-app-server' && home) {
    await codexPrepareHome(home);
    env.CODEX_HOME = home;
    if (shared.platform === 'linux' && String(section.executable || '').toLowerCase().endsWith('.exe')) {
      const sharedWsl = ['CODEX_HOME/p'];
      for (const key of ['HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY']) {
        if (env[key]) sharedWsl.push(key);
      }
      for (const key of customNames) {
        if (env[key] && !sharedWsl.includes(key)) sharedWsl.push(key);
      }
      env.WSLENV = env.WSLENV ? `${env.WSLENV}:${sharedWsl.join(':')}` : sharedWsl.join(':');
    }
    return { env, home, executable: section.executable };
  }

  if (instance.integration.name === 'claude-code' && home) {
    await ensurePrivateDir(home, 0o700);
    delete env.ANTHROPIC_API_KEY;
    delete env.CLAUDE_CODE_OAUTH_TOKEN;
    env.CLAUDE_CONFIG_DIR = home;
    env.DISABLE_AUTOUPDATER = '1';
    return { env, home, executable: section.executable };
  }

  if (instance.integration.name === 'minimax-code' && home) {
    await ensurePrivateDir(home, 0o700);
    // The adapter owns the isolated MiniMax environment; the manager only invokes it.
    const { buildMcodeEnv } = await import('../minimax-code/src/native/environment.mjs');
    const apiKeyEnv = section.api_key_env ?? 'MINIMAX_API_KEY';
    return {
      env: buildMcodeEnv({ home, baseEnv: env, region: section.region ?? null, apiKeyEnv }),
      home,
      executable: section.executable,
      apiKeyEnv,
    };
  }

  return { env, home, executable: section.executable };
}

export async function appendInstanceLog(instance, level, event, fields = {}, redactFn = s => s) {
  await ensurePrivateDir(instance.dataDir, 0o700);
  try {
    const info = await stat(instance.logFile);
    if (info.size >= MAX_LOG_BYTES) {
      await rename(instance.logFile, instance.previousLogFile).catch(() => {});
    }
  } catch { /* log file does not exist yet */ }
  const entry = { ts: new Date().toISOString(), level, event, ...fields };
  const line = `${redactFn(JSON.stringify(entry))}\n`;
  await writeFile(instance.logFile, line, { flag: 'a', mode: 0o600 });
}

export async function readInstanceLogs(instance, { lines = 200 } = {}) {
  const maxLines = Math.max(1, Math.min(Number(lines) || 200, 5000));
  const chunks = [];
  for (const file of [instance.previousLogFile, instance.logFile]) {
    const text = await readFile(file, 'utf8').catch(() => '');
    if (text) chunks.push(text);
  }
  const all = chunks.join('').split(/\r?\n/).filter(Boolean);
  return all.slice(-maxLines).join('\n');
}

export async function recordExit(instance, payload) {
  await writePrivateFileAtomic(instance.exitFile, `${JSON.stringify({
    timestamp: new Date().toISOString(),
    ...payload,
  }, null, 2)}\n`, 0o600);
}

export async function readExitRecord(instance) {
  return readJsonSafe(instance.exitFile, null);
}

export function hashObject(value) {
  return createHash('sha256').update(JSON.stringify(value)).digest('hex');
}

export const DEFAULT_INSTANCE_NO_PROXY = '127.0.0.1,localhost,::1';

export function normalizeProxyInput(rawInput, lang = null, { hubUrl = null } = {}) {
  const input = rawInput && typeof rawInput === 'object' ? rawInput : {};
  const clear = Boolean(input.clear);
  if (clear) return { entries: {}, empty: true };
  const urlKeys = ['http', 'https', 'all'];
  const envKeys = { http: 'HTTP_PROXY', https: 'HTTPS_PROXY', all: 'ALL_PROXY' };
  const entries = {};
  for (const k of urlKeys) {
    const val = String(input[k] ?? '').trim();
    if (!val) continue;
    let parsed;
    try { parsed = new URL(val); } catch {
      throw runtimeFault('INVALID_ARGUMENT', msg(`代理地址格式无效：${k}`, `Invalid proxy URL for ${k}`, lang));
    }
    if (!['http:', 'https:', 'socks5:', 'socks5h:', 'socks4:'].includes(parsed.protocol)) {
      throw runtimeFault('INVALID_ARGUMENT', msg(`不支持的代理协议：${parsed.protocol}`, `Unsupported proxy protocol: ${parsed.protocol}`, lang));
    }
    entries[envKeys[k]] = val;
  }
  const customNoProxy = String(input.noProxy ?? input.no_proxy ?? '').trim();
  if (customNoProxy && !SAFE_ENV_VALUE.test(customNoProxy)) {
    throw runtimeFault('INVALID_ARGUMENT', msg('NO_PROXY 含有非法字符。', 'NO_PROXY contains invalid characters.', lang));
  }
  const empty = !entries.HTTP_PROXY && !entries.HTTPS_PROXY && !entries.ALL_PROXY;
  if (!empty) {
    // Match the service scripts: a configured instance proxy always bypasses
    // loopback and the Hub host, while keeping a user-supplied list intact.
    const bypass = DEFAULT_INSTANCE_NO_PROXY.split(',');
    try {
      const host = hubUrl ? new URL(hubUrl).hostname : '';
      if (host) bypass.push(host);
    } catch { /* an invalid configured Hub URL is reported elsewhere */ }
    if (customNoProxy) bypass.push(...customNoProxy.split(',').map(item => item.trim()).filter(Boolean));
    const seen = new Set();
    entries.NO_PROXY = bypass.filter(item => {
      const key = item.toLowerCase();
      if (seen.has(key)) return false;
      seen.add(key);
      return true;
    }).join(',');
    entries.NODE_USE_ENV_PROXY = '1';
  }
  return { entries: empty ? {} : entries, empty };
}

export function redactProxyEntries(proxyMap) {
  const maskUrl = value => {
    if (!value) return null;
    try {
      const parsed = new URL(value);
      if (parsed.password) parsed.password = '***';
      return parsed.toString();
    } catch {
      return String(value);
    }
  };
  return {
    http: maskUrl(proxyMap.HTTP_PROXY || proxyMap.http_proxy || null),
    https: maskUrl(proxyMap.HTTPS_PROXY || proxyMap.https_proxy || null),
    all: maskUrl(proxyMap.ALL_PROXY || proxyMap.all_proxy || null),
    noProxy: proxyMap.NO_PROXY || proxyMap.no_proxy || null,
  };
}

export { isProcessAlive } from '../common/lock-owner.mjs';

const INCOMPLETE_LOCK_GRACE_MS = 5000;
const INCOMPLETE_LOCK_WAIT_MS = 400;

async function readLockSnapshot(lockFile) {
  let raw = '';
  let mtimeMs = 0;
  let handle;
  try {
    handle = await open(lockFile, 'r');
    raw = await handle.readFile('utf8');
    ({ mtimeMs } = await handle.stat());
  } catch (error) {
    if (error?.code === 'ENOENT') return { missing: true, raw: '', parsed: null, mtimeMs: 0 };
    throw error;
  } finally {
    await handle?.close();
  }
  let parsed = null;
  try {
    const candidate = JSON.parse(raw);
    if (candidate && typeof candidate === 'object') parsed = candidate;
  } catch { /* incomplete or corrupt JSON */ }
  return { missing: false, raw, parsed, mtimeMs };
}

async function waitForReadableLock(lockFile, { waitMs = INCOMPLETE_LOCK_WAIT_MS, incompleteGraceMs = INCOMPLETE_LOCK_GRACE_MS } = {}) {
  let snap = await readLockSnapshot(lockFile);
  const deadline = Date.now() + Math.max(0, waitMs);
  while (!snap.missing && !snap.parsed?.pid && Date.now() < deadline) {
    if (Math.max(0, Date.now() - snap.mtimeMs) >= incompleteGraceMs) break;
    await delay(25);
    snap = await readLockSnapshot(lockFile);
  }
  return snap;
}

async function tryAtomicLinkLock(lockFile, content) {
  const tempFile = `${lockFile}.tmp-${process.pid}-${randomBytes(6).toString('hex')}`;
  await writeFile(tempFile, content, { encoding: 'utf8', mode: 0o600, flag: 'wx' });
  try {
    await link(tempFile, lockFile);
    return { ok: true };
  } catch (error) {
    if (error?.code === 'EEXIST') return { ok: false, exists: true };
    if (['EPERM', 'ENOTSUP', 'ENOSYS', 'EXDEV', 'EACCES'].includes(error?.code)) {
      return { ok: false, unsupported: true };
    }
    throw error;
  } finally {
    await rm(tempFile, { force: true }).catch(() => {});
  }
}

export async function acquireInstanceLock(instance, {
  mode = 'run',
  extra = {},
  waitIncompleteMs = INCOMPLETE_LOCK_WAIT_MS,
  incompleteGraceMs = INCOMPLETE_LOCK_GRACE_MS,
} = {}) {
  await ensurePrivateDir(instance.dataDir, 0o700);
  const payload = {
    pid: process.pid,
    lockId: randomBytes(12).toString('hex'),
    mode,
    target: instance.target,
    startedAt: new Date().toISOString(),
    ...extra,
  };
  const content = `${JSON.stringify(payload, null, 2)}\n`;
  const cleanupFile = `${instance.lockFile}.cleanup`;

  for (let attempt = 0; attempt < 8; attempt++) {
    let created = false;
    const linked = await tryAtomicLinkLock(instance.lockFile, content);
    if (linked.ok) {
      created = true;
    } else if (linked.unsupported) {
      try {
        const handle = await open(instance.lockFile, 'wx', 0o600);
        try {
          await handle.writeFile(content, 'utf8');
        } finally {
          await handle.close();
        }
        created = true;
      } catch (error) {
        if (error?.code !== 'EEXIST') throw error;
      }
    }

    if (created) {
      return {
        payload,
        release: async () => {
          const current = await readJsonSafe(instance.lockFile, null);
          if (current?.pid === process.pid && current?.lockId === payload.lockId) {
            await rm(instance.lockFile, { force: true }).catch(() => {});
          }
        },
      };
    }

    const snap = await waitForReadableLock(instance.lockFile, { waitMs: waitIncompleteMs, incompleteGraceMs });
    if (snap.missing) continue;
    if (snap.parsed?.pid && await isLockOwnerAlive(snap.parsed.pid, snap.mtimeMs)) {
      throw runtimeFault('INSTANCE_LOCKED', `Instance ${instance.target} is already running (pid ${snap.parsed.pid}, mode ${snap.parsed.mode || 'unknown'}).`, 409, {
        lock: snap.parsed,
      });
    }
    if (!snap.parsed?.pid && Math.max(0, Date.now() - snap.mtimeMs) < incompleteGraceMs) {
      throw runtimeFault('INSTANCE_LOCKED', `Instance ${instance.target} lock file is incomplete or being written.`, 409);
    }

    // Reclaim only a confirmed stale lock (dead PID or aged incomplete lock) under an exclusive cleanup guard
    // so concurrent waiters never delete a winner's newly acquired lock.
    let guardHandle = null;
    try {
      guardHandle = await open(cleanupFile, 'wx', 0o600);
    } catch (error) {
      if (error?.code === 'EEXIST') {
        const guardSnap = await readLockSnapshot(cleanupFile);
        const staleGuard = guardSnap.parsed?.pid
          ? !(await isLockOwnerAlive(guardSnap.parsed.pid, guardSnap.mtimeMs))
          : Date.now() - guardSnap.mtimeMs >= incompleteGraceMs;
        if (!guardSnap.missing && staleGuard) {
          await rm(cleanupFile, { force: true }).catch(() => {});
        } else {
          await delay(30);
        }
        continue;
      }
      throw error;
    }

    try {
      await guardHandle.writeFile(JSON.stringify({ pid: process.pid, at: Date.now() }), 'utf8');
      const recheck = await waitForReadableLock(instance.lockFile, { waitMs: 50, incompleteGraceMs });
      if (!recheck.missing) {
        if (recheck.parsed?.pid && await isLockOwnerAlive(recheck.parsed.pid, recheck.mtimeMs)) {
          throw runtimeFault('INSTANCE_LOCKED', `Instance ${instance.target} is already running (pid ${recheck.parsed.pid}, mode ${recheck.parsed.mode || 'unknown'}).`, 409, {
            lock: recheck.parsed,
          });
        }
        if (!recheck.parsed?.pid && Math.max(0, Date.now() - recheck.mtimeMs) < incompleteGraceMs) {
          throw runtimeFault('INSTANCE_LOCKED', `Instance ${instance.target} lock file is incomplete or being written.`, 409);
        }
        await rm(instance.lockFile, { force: true }).catch(() => {});
      }
    } finally {
      await guardHandle.close().catch(() => {});
      await rm(cleanupFile, { force: true }).catch(() => {});
    }
  }
  throw runtimeFault('INSTANCE_LOCKED', `Unable to lock instance ${instance.target}.`, 409);
}

export async function inspectInstanceLock(instance, { waitMs = 150, incompleteGraceMs = INCOMPLETE_LOCK_GRACE_MS } = {}) {
  const snap = await waitForReadableLock(instance.lockFile, { waitMs, incompleteGraceMs });
  if (snap.missing || !snap.parsed?.pid) return null;
  if (!(await isLockOwnerAlive(snap.parsed.pid, snap.mtimeMs))) return null;
  return snap.parsed;
}
