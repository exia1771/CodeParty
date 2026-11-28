import { createHash } from 'node:crypto';
import { createRequire } from 'node:module';
import { readFile, realpath } from 'node:fs/promises';
import path from 'node:path';
import { msg } from '../../common/locale.mjs';

// Releases verified for both the controlled profile and operation-wide command
// approvals. A startup probe alone cannot establish command approval semantics.
export const KNOWN_DSH_VERSIONS = new Set(['0.2.1-rc.2', '0.2.2-rc.1', '0.2.2-rc.5']);
const KEYS = new Set(['description', 'command', 'workdir', 'timeoutMs', 'run_in_background', 'sandbox_permissions', 'justification']);
const sensitive = /(?:\b(?:bearer|authorization|password|passwd|api[_-]?key|access[_-]?token|secret|credential)\b|\bsk-[a-z0-9_-]{8,}|-----BEGIN [A-Z ]*PRIVATE KEY|(?:https?:\/\/)[^\s/@]+:[^\s/@]+@)/i;
const text = (value, max) => typeof value === 'string' && value.trim().length > 0 && value.length <= max &&
  !/[\x00-\x08\x0b-\x1f\x7f]/.test(value) && !sensitive.test(value);

/** Resolve one plugin from the installed DSH package tree, never from the receiver or profile. */
export async function resolveDshPlugin(executable, specifier) {
  try {
    let directory = path.dirname(await realpath(executable));
    for (let count = 0; count < 4; count += 1) {
      try {
        const manifest = JSON.parse(await readFile(path.join(directory, 'package.json'), 'utf8'));
        if (manifest.name === '@deepseek-ai/dsh') return createRequire(path.join(directory, 'package.json')).resolve(specifier);
      } catch (error) { if (error.code !== 'ENOENT') return null; }
      const parent = path.dirname(directory);
      if (parent === directory) return null;
      directory = parent;
    }
  } catch { /* Unknown executable: the caller keeps its current profile behaviour. */ }
  return null;
}

/** Read only the real executable's enclosing CLI package metadata, never the native home. */
export async function dshInstallationVersion(executable) {
  try {
    let directory = path.dirname(await realpath(executable));
    for (let count = 0; count < 4; count += 1) {
      try {
        const manifest = JSON.parse(await readFile(path.join(directory, 'package.json'), 'utf8'));
        // The first package boundary owns this executable; do not climb into another package.
        return manifest.name === '@deepseek-ai/dsh' && typeof manifest.version === 'string' &&
          /^\d+\.\d+\.\d+(?:-[\w.-]+)?(?:\+[\w.-]+)?$/.test(manifest.version) ? manifest.version : null;
      } catch (error) { if (error.code !== 'ENOENT') return null; }
      const parent = path.dirname(directory);
      if (parent === directory) return null;
      directory = parent;
    }
  } catch { /* Unknown executables keep the one-time permission path. */ }
  return null;
}

export async function knownDshInstallation(executable) {
  const version = await dshInstallationVersion(executable);
  return KNOWN_DSH_VERSIONS.has(version) ? version : null;
}

function isKnownCommand({ installationVersion, agentInfo, update }) {
  return KNOWN_DSH_VERSIONS.has(installationVersion) && agentInfo?.name === 'deepseek-harness-acp' && agentInfo?.version === '0.0.1'
    && update?.sessionUpdate === 'tool_call' && ['bash', 'pwsh'].includes(update.title) && update.kind === 'other';
}

export function commandApprovalDescription(context) {
  if (!isKnownCommand(context)) return null;
  const { update, secrets = [] } = context;
  const args = update.rawInput;
  const safe = value => text(value, 800) && !secrets.some(secret => secret && value.includes(secret));
  const details = [args?.description, args?.justification].filter(safe).map(value => value.trim());
  return [...new Set(details)].join('\n\n') || null;
}

/** Complete command projection for one verified DSH schema; unknown permission semantics fail closed. */
export function commandReview(context) {
  if (!isKnownCommand(context)) return null;
  const { update, cwd, secrets = [] } = context;
  const args = update.rawInput;
  if (!args || typeof args !== 'object' || Array.isArray(args) || Object.keys(args).some(key => !KEYS.has(key)) ||
      !text(args.command, 1400) || !text(args.description, 400) || !text(cwd, 1000)) return null;
  const inputs = [cwd, args.command, args.description, args.workdir, args.justification].filter(value => typeof value === 'string');
  if (secrets.some(secret => typeof secret === 'string' && secret.length > 0 && inputs.some(value => value.includes(secret)))) return null;
  if (args.timeoutMs !== undefined && (!Number.isFinite(args.timeoutMs) || args.timeoutMs <= 0 || args.timeoutMs > 86400000)) return null;
  if (args.run_in_background !== undefined && args.run_in_background !== false) return null;
  if (args.sandbox_permissions !== undefined && args.sandbox_permissions !== 'workspace-write') return null;
  if (args.sandbox_permissions === 'workspace-write' ? !text(args.justification, 800) : args.justification !== undefined) return null;
  const paths = cwd.startsWith('/') ? path.posix : path.win32;
  if (!paths.isAbsolute(cwd)) return null;
  // Native working_directory(cd) can change the session cwd without an ACP
  // notification. Only an explicit absolute path can be reviewed independently.
  if (!text(args.workdir, 1000) || /[$`~\r\n]/.test(args.workdir) || !paths.isAbsolute(args.workdir)) return null;
  const workdir = args.workdir;
  const normalized = { version: context.installationVersion, tool: update.title, command: args.command, description: args.description,
    workdir, timeoutMs: args.timeoutMs ?? null, run_in_background: false, sandbox_permissions: args.sandbox_permissions ?? 'native_default',
    justification: args.justification ?? null };
  const scope = msg(
    `${update.title}; 原生声明工作目录：${workdir}; 权限模式请求：${args.sandbox_permissions ?? '原生默认'}; 超时请求：${args.timeoutMs ?? '原生默认'}; 后台运行请求：否${args.justification ? '; 请求原因：' + args.justification : ''}`,
    `${update.title}; declared working dir: ${workdir}; permission request: ${args.sandbox_permissions ?? 'native default'}; timeout: ${args.timeoutMs ?? 'native default'}; background: no${args.justification ? '; reason: ' + args.justification : ''}`,
  );
  if (scope.length > 2000) return null;
  return { tool: 'command', summary: `${update.title}: ${args.command}`, scope, parameters_summary: null,
    fingerprint: createHash('sha256').update(JSON.stringify(normalized)).digest('hex') };
}
