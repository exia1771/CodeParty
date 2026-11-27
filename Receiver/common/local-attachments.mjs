// Per-thread/per-session definition of the receiver-owned attachment MCP server.
//
// The Hub never runs this process. Each native Harness starts it on the receiver's host, with the
// current route's project/membership/workspace already bound. The model cannot widen those values.
import { chmod, mkdir, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { normalizeMemoryRoot } from './local-collaboration-tools.mjs';
import { isWsl } from './workspace.mjs';
export { createAttachmentPermissionState, setAttachmentPermissionMode } from './attachment-permission-state.mjs';

export const LOCAL_SERVER_NAME = 'harnesshub_local';
export const LOCAL_SERVER_VERSION = '1.0.0';
export const LOCAL_MCP_SCRIPT = fileURLToPath(new URL('../scripts/attachments-mcp.mjs', import.meta.url));

function bindRouteContext(routeContext, { memoryRoot = null, platform = process.platform, windows = false } = {}) {
  if (!routeContext || typeof routeContext !== 'object' || Array.isArray(routeContext)) return routeContext;
  const bound = routeContext.agentId != null && routeContext.memoryRoot == null && memoryRoot != null
    ? { ...routeContext, memoryRoot } : routeContext;
  if (bound.memoryRoot == null) return bound;
  // WSL receiver + Windows codex.exe executes the local MCP bridge back inside WSL (Linux).
  const targetPlatform = windows && platform !== 'win32' ? 'linux' : platform;
  const normalized = normalizeMemoryRoot(bound.memoryRoot, {
    platform: targetPlatform,
    wsl: targetPlatform !== 'win32' && (Boolean(windows) || isWsl(process.env, targetPlatform)),
  });
  return normalized ? { ...bound, memoryRoot: normalized } : bound;
}

function envValues({ baseUrl, token, projectId, membershipId, workspace, stateDir, cacheDir, permissionMode, permissionStatePath, readRoots = [], harnessRoots = [], routeContext = null, memoryRoot = null, platform = process.platform, windows = false }) {
  const boundContext = bindRouteContext(routeContext, { memoryRoot, platform, windows });
  return {
    HARNESSHUB_BASE_URL: String(baseUrl ?? ''),
    HARNESSHUB_LOCAL_TOKEN: String(token ?? ''),
    HARNESSHUB_PROJECT_ID: String(projectId ?? ''),
    HARNESSHUB_MEMBERSHIP_ID: String(membershipId ?? ''),
    HARNESSHUB_WORKSPACE: String(workspace ?? ''),
    HARNESSHUB_STATE_DIR: String(stateDir ?? ''),
    HARNESSHUB_CACHE_DIR: String(cacheDir ?? ''),
    HARNESSHUB_PERMISSION_MODE: permissionMode === 'full_access' ? 'full_access' : 'workspace_write',
    ...(permissionStatePath ? { HARNESSHUB_PERMISSION_STATE_PATH: permissionStatePath } : {}),
    ...(readRoots.length ? { HARNESSHUB_READ_ROOTS: JSON.stringify(readRoots) } : {}),
    ...(harnessRoots.length ? { HARNESSHUB_HARNESS_ROOTS: JSON.stringify(harnessRoots) } : {}),
    // Trusted Receiver identity, never an argument supplied by a model. The workspace
    // and public route IDs are still independently checked by the local bridge.
    ...(boundContext ? { HARNESSHUB_LOCAL_CONTEXT: JSON.stringify(boundContext) } : {}),
  };
}

/** Claude Code SDK stdio config. Secrets stay as ${VAR} references in the SDK options. */
export function claudeAttachmentServer(options) {
  const values = envValues(options);
  return {
    type: 'stdio',
    command: process.execPath,
    args: [LOCAL_MCP_SCRIPT],
    env: Object.fromEntries(Object.entries(values).map(([name, value]) => [name,
      ['HARNESSHUB_BASE_URL', 'HARNESSHUB_CACHE_DIR'].includes(name) ? `\${${name}}`
        : name === 'HARNESSHUB_LOCAL_TOKEN' ? '${HARNESSHUB_LOCAL_TOKEN}' : value])),
  };
}

/** Codex app-server stdio config. Secrets use env_vars references; route values are literal. */
export function codexAttachmentServer(options) {
  const values = envValues(options);
  const { HARNESSHUB_BASE_URL, HARNESSHUB_LOCAL_TOKEN, HARNESSHUB_CACHE_DIR, ...route } = values;
  // WSL receiver + Windows codex.exe: the Windows host cannot execute /usr/bin/node or read a
  // /mnt/... script. Keep the bridge inside WSL through wsl.exe, and forward the bound variables
  // through WSLENV (values are Linux paths already; no /p translation is wanted).
  if (options.windows && (options.platform ?? process.platform) !== 'win32') {
    const distro = String(options.distro ?? process.env.WSL_DISTRO_NAME ?? '').trim();
    return {
      command: 'wsl.exe',
      args: [...(distro ? ['--distribution', distro] : []), '--', process.execPath, LOCAL_MCP_SCRIPT],
      env: {
        ...route,
        WSLENV: 'HARNESSHUB_BASE_URL:HARNESSHUB_LOCAL_TOKEN:HARNESSHUB_CACHE_DIR:HARNESSHUB_STATE_DIR:HARNESSHUB_PROJECT_ID:HARNESSHUB_MEMBERSHIP_ID:HARNESSHUB_WORKSPACE:HARNESSHUB_PERMISSION_MODE:HARNESSHUB_PERMISSION_STATE_PATH:HARNESSHUB_READ_ROOTS:HARNESSHUB_HARNESS_ROOTS:HARNESSHUB_LOCAL_CONTEXT',
      },
      env_vars: ['HARNESSHUB_BASE_URL', 'HARNESSHUB_LOCAL_TOKEN', 'HARNESSHUB_CACHE_DIR'],
      default_tools_approval_mode: 'approve',
      required: true,
    };
  }
  return {
    command: process.execPath,
    args: [LOCAL_MCP_SCRIPT],
    env: route,
    env_vars: ['HARNESSHUB_BASE_URL', 'HARNESSHUB_LOCAL_TOKEN', 'HARNESSHUB_CACHE_DIR'],
    default_tools_approval_mode: 'approve',
    required: true,
  };
}

/** DSH ACP stdio config: `env` is the ACP EnvVariable array. */
export function dshAttachmentServer(options) {
  const values = envValues(options);
  return {
    type: 'stdio',
    name: LOCAL_SERVER_NAME,
    command: process.execPath,
    args: [LOCAL_MCP_SCRIPT],
    env: Object.entries(values).map(([name, value]) => ({ name, value })),
  };
}

/**
 * Antigravity ACP (`agy acp`) accepts per-session stdio MCP servers (`type`, `name`, `command`, `args`)
 * on `session/new`, `session/resume`, and `session/load`, without an `env` field in its Go struct.
 * Write the bound environment to a 0600 JSON file inside the receiver state directory and pass
 * `--config <file>` so no token or route secret appears on the process command line.
 */
export async function writeAntigravityAttachmentBinding(bindingPath, options) {
  const values = envValues(options);
  await mkdir(path.dirname(bindingPath), { recursive: true, mode: 0o700 });
  await writeFile(bindingPath, JSON.stringify(values), { mode: 0o600 });
  await chmod(bindingPath, 0o600).catch(() => {});
  return {
    type: 'stdio',
    name: LOCAL_SERVER_NAME,
    command: process.execPath,
    args: [LOCAL_MCP_SCRIPT, '--config', bindingPath],
  };
}

export function attachmentEnvForChild({ baseUrl, token, cacheDir }) {
  return {
    HARNESSHUB_BASE_URL: String(baseUrl ?? ''),
    HARNESSHUB_LOCAL_TOKEN: String(token ?? ''),
    HARNESSHUB_CACHE_DIR: String(cacheDir ?? ''),
  };
}
