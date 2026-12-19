// Per-native-session local CLI endpoint. The MCP stdio process owns the live draft
// state, so CLI commands must talk to it instead of starting a second browser.
import { createHash, randomBytes, timingSafeEqual } from 'node:crypto';
import { constants as fsConstants } from 'node:fs';
import { chmod, lstat, mkdir, open, readFile, rename, rm, stat, writeFile } from 'node:fs/promises';
import net from 'node:net';
import path from 'node:path';
import { cliPublishClientMessageId, recordWebSkillDone, webCliPaths } from './web-skill.mjs';

export const WEB_CLI_USAGE = `Code Party Receiver — 显式网页作品命令

用法：
  codeparty-receiver web help [--json]
  codeparty-receiver web publish --session <会话文件> --dir <工作区内相对目录> --entry <index.html> --title <标题>
  codeparty-receiver web receive --session <会话文件> --message-id <UUID> --attachment-id <UUID> [--destination <相对目录>]
  codeparty-receiver web draft open --session <会话文件> --dir <相对目录> --entry <index.html> --title <标题>
  codeparty-receiver web draft close --session <会话文件> --preview-id <UUID>

说明：
  只有当前用户消息明确要求发布、接收或打开/关闭网页草稿时才应调用；
  普通聊天、引用、否定、好友转述、裸网址和附件本身不构成调用依据。
  命令通过当前 Receiver 会话的本地端点执行，执行端会核对当前 request、工作区和授权；
  没有有效 grant 时返回 CLI_NOT_AUTHORIZED。发布重试沿用同一 client_message_id。
  本命令不读取或输出 Hub 凭据；原生 Shell 审批继续适用。`;

const MAX_REQUEST_BYTES = 64 * 1024;
const SESSION_TTL_MS = 24 * 60 * 60 * 1000;
const UNIX_PATH_MAX = 103;
const ACTION_TOOL = {
  publish: 'web_artifact_publish',
  receive: 'web_artifact_receive',
  'draft.open': 'web_draft_open',
  'draft.close': 'web_draft_close',
};
const ACTION_GRANT = {
  publish: 'web.publish',
  receive: 'web.receive',
  'draft.open': 'web.draft.open',
  'draft.close': 'web.draft.close',
};
const EXIT = { INVALID: 2, DENIED: 3, EXPIRED: 4, UNAVAILABLE: 5, BUSINESS: 6 };

function bindingOf(env = {}) {
  const stateDir = typeof env.HARNESSHUB_STATE_DIR === 'string' && path.isAbsolute(env.HARNESSHUB_STATE_DIR)
    ? path.normalize(env.HARNESSHUB_STATE_DIR) : null;
  const workspace = typeof env.HARNESSHUB_WORKSPACE === 'string' && path.isAbsolute(env.HARNESSHUB_WORKSPACE)
    ? path.normalize(env.HARNESSHUB_WORKSPACE) : null;
  const projectId = String(env.HARNESSHUB_PROJECT_ID ?? '').trim();
  const membershipId = String(env.HARNESSHUB_MEMBERSHIP_ID ?? '').trim();
  let local = null;
  try { local = JSON.parse(env.HARNESSHUB_LOCAL_CONTEXT ?? 'null'); } catch { local = null; }
  if (!stateDir || !workspace || !projectId || !membershipId || !local) return null;
  return { stateDir, workspace, projectId, membershipId, branchId: local.branchId ?? null, requestId: local.requestId ?? null,
    localContext: local };
}

function sameToken(left, right) {
  const a = Buffer.from(String(left ?? '')), b = Buffer.from(String(right ?? ''));
  return a.length === b.length && a.length > 0 && timingSafeEqual(a, b);
}

function inside(root, candidate) {
  const relative = path.relative(path.resolve(root), path.resolve(candidate));
  return relative === '' || (!relative.startsWith('..') && !path.isAbsolute(relative));
}

function validArgs(action, args) {
  if (!args || typeof args !== 'object' || Array.isArray(args)) return false;
  const keys = Object.keys(args);
  const allow = {
    publish: ['root', 'entry', 'title', 'artifact_id', 'parent_revision', 'client_message_id'],
    receive: ['message_id', 'attachment_id', 'destination'],
    'draft.open': ['root', 'entry', 'title'],
    'draft.close': ['preview_id'],
  }[action] ?? [];
  return keys.every(key => allow.includes(key));
}

function compact(action, value) {
  if (action === 'publish') {
    return { message_id: value.message_id ?? null, artifact_id: value.artifact_id ?? null,
      revision: value.revision ?? null, parent_revision: value.parent_revision ?? null,
      title: value.title ?? null, entry: value.entry ?? null,
      file_count: value.file_count ?? null, total_bytes: value.total_bytes ?? null,
      client_message_id: value.client_message_id ?? null, attachments: value.attachments ?? [] };
  }
  if (action === 'receive') {
    return { path: value.path ?? null, entry_path: value.entry_path ?? null,
      artifact_id: value.artifact_id ?? null, revision: value.revision ?? null,
      file_count: value.file_count ?? null, total_bytes: value.total_bytes ?? null };
  }
  return { preview_id: value.preview_id ?? null, action: value.action ?? null,
    sequence: value.sequence ?? null, rendered: value.rendered ?? null,
    render_error: value.render_error ?? null, title: value.title ?? null, entry: value.entry ?? null };
}

async function authorize({ descriptor, action, grantFile }) {
  const grant = JSON.parse(await readFile(grantFile, 'utf8').catch(() => 'null'));
  if (!grant || grant.version !== 1) return { ok: false, code: 'CLI_NOT_AUTHORIZED', exit: EXIT.DENIED };
  if (grant.request_id !== descriptor.request_id || grant.workspace !== descriptor.workspace)
    return { ok: false, code: 'CLI_NOT_AUTHORIZED', exit: EXIT.DENIED };
  if (!Array.isArray(grant.actions) || !grant.actions.includes(ACTION_GRANT[action]))
    return { ok: false, code: 'CLI_NOT_AUTHORIZED', exit: EXIT.DENIED };
  if (!Number.isFinite(grant.expires_at) || Date.now() > grant.expires_at)
    return { ok: false, code: 'CLI_GRANT_EXPIRED', exit: EXIT.EXPIRED };
  return { ok: true, grant };
}

async function dispatch({ action, args, descriptor, paths, callTool, createBridge }) {
  if (action === 'help') return { ok: true, result: { usage: WEB_CLI_USAGE, actions: Object.keys(ACTION_TOOL) } };
  if (!Object.hasOwn(ACTION_TOOL, action)) return { ok: false, code: 'CLI_INVALID_ACTION', exit: EXIT.INVALID };
  if (!validArgs(action, args)) return { ok: false, code: 'CLI_INVALID_ARGUMENT', exit: EXIT.INVALID };
  const auth = await authorize({ descriptor, action, grantFile: paths.grantFile });
  if (!auth.ok) return auth;
  const next = { ...args };
  if (action === 'publish') {
    // Managed sessions reject synthetic `cli:` keys. The grant carries the source
    // event's action id; reserve the last output index so same-turn replies keep 1..49.
    const key = cliPublishClientMessageId(auth.grant.action_id);
    if (!key) return { ok: false, code: 'CLI_OUTPUT_IDENTITY_MISSING', exit: EXIT.DENIED,
      message: '当前会话缺少可用的投递动作，无法发布网页作品。' };
    next.client_message_id = key;
  }
  let bridge;
  try { bridge = await createBridge(); }
  catch { return { ok: false, code: 'CLI_BRIDGE_UNAVAILABLE', exit: EXIT.UNAVAILABLE }; }
  try {
    const result = await callTool(bridge, ACTION_TOOL[action], next);
    await recordWebSkillDone(paths, { messageId: auth.grant.source_message_id, action: ACTION_GRANT[action] }).catch(() => {});
    return { ok: true, action, result: compact(action, result ?? {}) };
  } catch (error) {
    const code = typeof error?.code === 'string' ? error.code : 'CLI_OPERATION_FAILED';
    const message = typeof error?.message === 'string' ? error.message : '网页作品操作失败。';
    return { ok: false, code, message, exit: EXIT.BUSINESS };
  }
}

function readJsonLine(socket, limit) {
  return new Promise((resolve, reject) => {
    let buffer = '';
    const timer = setTimeout(() => { cleanup(); reject(Object.assign(new Error('CLI request timeout'), { code: 'CLI_TIMEOUT' })); }, 120_000);
    const cleanup = () => { clearTimeout(timer); socket.off('data', onData); socket.off('error', onError); socket.off('end', onEnd); };
    const finish = value => { cleanup(); resolve(value); };
    const onError = error => { cleanup(); reject(error); };
    const onEnd = () => { if (!buffer.trim()) { cleanup(); reject(Object.assign(new Error('empty CLI request'), { code: 'CLI_EMPTY' })); } };
    const onData = chunk => {
      buffer += chunk;
      if (buffer.length > limit) { cleanup(); reject(Object.assign(new Error('CLI request too large'), { code: 'CLI_TOO_LARGE' })); return; }
      const newline = buffer.indexOf('\n');
      if (newline < 0) return;
      const line = buffer.slice(0, newline);
      try { finish(JSON.parse(line)); } catch { cleanup(); reject(Object.assign(new Error('invalid CLI request'), { code: 'CLI_INVALID' })); }
    };
    socket.on('data', onData); socket.on('error', onError); socket.on('end', onEnd);
  });
}

export function cliEndpointAddress(paths, sessionId, platform = process.platform) {
  if (platform === 'win32') {
    return `\\\\.\\pipe\\hh-cli-${createHash('sha256').update(paths.key).digest('hex').slice(0, 20)}-${sessionId}`;
  }
  return path.join(paths.sessionDir, `${createHash('sha256').update(`${paths.key}:${sessionId}`).digest('hex').slice(0, 24)}.sock`);
}

export function validEndpointAddress(address, sessionDir, transport = null, platform = process.platform) {
  if (typeof address !== 'string' || !address || address.includes('\0')) return false;
  if (platform === 'win32') {
    return (transport == null || transport === 'pipe') && /^\\\\\.\\pipe\\hh-cli-[a-f0-9]{20}-[a-zA-Z0-9_-]+$/.test(address);
  }
  // The caller chooses a descriptor, never an arbitrary socket target from its contents.
  return (transport == null || transport === 'unix')
    && path.posix.isAbsolute(address)
    && path.posix.dirname(address) === sessionDir
    && /^[a-f0-9]{24}\.sock$/.test(path.posix.basename(address));
}

function checkPrivateMode(info, label) {
  if (process.platform === 'win32') return;
  if ((info.mode & 0o077) !== 0) {
    throw Object.assign(new Error(`${label} must be private (0700/0600).`), { code: 'CLI_UNSAFE_DIR' });
  }
  if (typeof process.getuid === 'function' && info.uid !== process.getuid()) {
    throw Object.assign(new Error(`${label} owner mismatch.`), { code: 'CLI_UNSAFE_DIR' });
  }
}

async function ensurePrivateDirectory(targetPath, { create = true } = {}) {
  const resolved = path.resolve(targetPath);
  const parent = await lstat(path.dirname(resolved));
  if (!parent.isDirectory() || (typeof process.getuid === 'function' && parent.uid !== process.getuid())) {
    throw Object.assign(new Error('CLI state directory is invalid.'), { code: 'CLI_UNSAFE_DIR' });
  }
  if (create) {
    await mkdir(resolved, { mode: 0o700 }).catch(error => {
      if (error?.code !== 'EEXIST') throw error;
    });
  }
  const info = await lstat(resolved);
  if (!info.isDirectory()) {
    throw Object.assign(new Error('CLI directory cannot be a symlink or file.'), { code: 'CLI_UNSAFE_DIR' });
  }
  checkPrivateMode(info, 'CLI directory');
  return resolved;
}

async function verifyPrivateSocket(socketPath) {
  const sockInfo = await lstat(socketPath);
  if (!sockInfo.isSocket()) {
    throw Object.assign(new Error('CLI endpoint is not a domain socket.'), { code: 'CLI_UNSAFE_DIR' });
  }
  checkPrivateMode(sockInfo, 'CLI socket');
}

async function withUnixSocketTarget(socketPath, operation) {
  if (process.platform === 'linux' && Buffer.byteLength(socketPath, 'utf8') > UNIX_PATH_MAX) {
    const dir = path.dirname(socketPath);
    const name = path.basename(socketPath);
    // Bind inside the private state directory without changing process.cwd() or
    // hitting Linux's sun_path limit on long or multi-byte UTF-8 state paths.
    const flags = fsConstants.O_RDONLY | (fsConstants.O_DIRECTORY ?? 0) | (fsConstants.O_NOFOLLOW ?? 0);
    const dirHandle = await open(dir, flags);
    try {
      return await operation(`/proc/self/fd/${dirHandle.fd}/${name}`);
    } finally {
      await dirHandle.close().catch(() => {});
    }
  }
  return await operation(socketPath);
}

export async function startCliSession({ env = process.env, callTool, createBridge } = {}) {
  const binding = bindingOf(env);
  const paths = binding ? webCliPaths({ stateDir: binding.stateDir, workspace: binding.workspace,
    projectId: binding.projectId, membershipId: binding.membershipId, branchId: binding.branchId }) : null;
  if (!binding || !paths) return null;
  if (typeof callTool !== 'function' || typeof createBridge !== 'function') return null;
  // A missing or invalid workspace must not cause MCP to withdraw the ordinary tools.
  if (!(await stat(binding.workspace)).isDirectory()) return null;
  await ensurePrivateDirectory(paths.sessionDir);
  const token = randomBytes(24).toString('hex');
  const sessionId = randomBytes(8).toString('hex');
  // Every endpoint is independent: tests or two Receivers may bind the same logical
  // session key in one process/host, so the random session id must be in the OS name.
  const address = cliEndpointAddress(paths, sessionId);
  if (process.platform !== 'win32') await rm(address, { force: true }).catch(() => {});
  const descriptor = { version: 1, session_id: sessionId, token, transport: process.platform === 'win32' ? 'pipe' : 'unix',
    address, project_id: binding.projectId, membership_id: binding.membershipId, branch_id: binding.branchId,
    request_id: binding.requestId, workspace: binding.workspace, created_at: new Date().toISOString(),
    expires_at: Date.now() + SESSION_TTL_MS };
  const server = net.createServer(socket => {
    socket.setNoDelay(true);
    void (async () => {
      try {
        const request = await readJsonLine(socket, MAX_REQUEST_BYTES);
        if (!request || !sameToken(request.token, token)) {
          socket.end(`${JSON.stringify({ ok: false, code: 'CLI_NOT_AUTHORIZED', exit: EXIT.DENIED })}\n`);
          return;
        }
        const response = await dispatch({ action: request.action, args: request.args ?? {}, descriptor, paths, callTool, createBridge });
        socket.end(`${JSON.stringify(response)}\n`);
      } catch (error) {
        socket.end(`${JSON.stringify({ ok: false, code: error?.code ?? 'CLI_PROTOCOL_ERROR', exit: EXIT.INVALID })}\n`);
      }
    })();
  });
  const temporary = `${paths.sessionFile}.${sessionId}.tmp`;
  try {
    await withUnixSocketTarget(address, target => new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(target, () => { server.off('error', reject); resolve(); });
    }));
    if (process.platform !== 'win32') await chmod(address, 0o600);
    // Publish a complete private descriptor, without following an old link.
    await writeFile(temporary, JSON.stringify(descriptor), { flag: 'wx', mode: 0o600 });
    await rename(temporary, paths.sessionFile);
  } catch (error) {
    await new Promise(resolve => { server.close(resolve); server.closeAllConnections?.(); }).catch(() => {});
    await rm(temporary, { force: true }).catch(() => {});
    if (process.platform !== 'win32') await rm(address, { force: true }).catch(() => {});
    throw error;
  }
  return {
    sessionFile: paths.sessionFile,
    address,
    close: async () => {
      await new Promise(resolve => { server.close(resolve); server.closeAllConnections?.(); });
      const current = JSON.parse(await readFile(paths.sessionFile, 'utf8').catch(() => 'null'));
      if (current?.session_id === sessionId) await rm(paths.sessionFile, { force: true }).catch(() => {});
      if (process.platform !== 'win32') await rm(address, { force: true }).catch(() => {});
    },
  };
}

/** CLI-side request. Reads the 0600 session descriptor, never Hub credentials. */
export async function requestCliSession({ sessionFile, action, args = {}, cwd = process.cwd(), timeoutMs = 120_000 } = {}) {
  let descriptor, sessionDir;
  try {
    const file = path.resolve(sessionFile);
    sessionDir = await ensurePrivateDirectory(path.dirname(file), { create: false });
    const info = await lstat(file);
    if (!info.isFile() || info.nlink !== 1) throw new Error('Invalid descriptor');
    checkPrivateMode(info, 'CLI descriptor');
    descriptor = JSON.parse(await readFile(file, 'utf8'));
  } catch (error) {
    if (error?.code === 'CLI_UNSAFE_DIR')
      return { ok: false, code: 'CLI_CONNECT_FAILED', exit: EXIT.UNAVAILABLE, message: '当前 Receiver 会话不可达。' };
    return { ok: false, code: 'CLI_SESSION_NOT_FOUND', exit: EXIT.UNAVAILABLE, message: '当前会话没有可用的 CLI 会话文件。' };
  }
  // A caller may still hold a descriptor from an older, running MCP process.
  // Accept it only in that workspace's original directory. Never create it there.
  if (!descriptor || descriptor.version !== 1 || typeof descriptor.token !== 'string' || !descriptor.token
    || typeof descriptor.workspace !== 'string' || !path.isAbsolute(descriptor.workspace)
    || (path.basename(sessionDir) !== 'cli-sessions' && sessionDir !== path.join(descriptor.workspace, '.harness', 'cli'))
    || !validEndpointAddress(descriptor.address, sessionDir, descriptor.transport ?? null))
    return { ok: false, code: 'CLI_SESSION_INVALID', exit: EXIT.UNAVAILABLE, message: 'CLI 会话文件格式无效。' };
  if (!Number.isFinite(descriptor.expires_at) || Date.now() > descriptor.expires_at)
    return { ok: false, code: 'CLI_SESSION_EXPIRED', exit: EXIT.EXPIRED, message: 'CLI 会话文件已过期；请重新打开会话。' };
  const resolvedCwd = path.resolve(cwd);
  if (!inside(descriptor.workspace, resolvedCwd))
    return { ok: false, code: 'CLI_WORKSPACE_MISMATCH', exit: EXIT.DENIED, message: '请在当前会话工作区内运行该命令。' };
  if (action !== 'help' && resolvedCwd !== path.resolve(descriptor.workspace))
    return { ok: false, code: 'CLI_WORKSPACE_ROOT_REQUIRED', exit: EXIT.DENIED, message: '请在当前会话工作区根目录运行该命令。' };
  return await new Promise(resolve => {
    let socket = null;
    let buffer = '';
    let settled = false;
    const finish = value => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      socket?.destroy();
      resolve(value);
    };
    const timer = setTimeout(() => finish({ ok: false, code: 'CLI_TIMEOUT', exit: EXIT.UNAVAILABLE, message: 'Receiver 会话未响应。' }), timeoutMs);
    const failConnect = error => finish({
      ok: false,
      code: error?.code === 'ENOENT' ? 'CLI_SESSION_UNAVAILABLE' : 'CLI_CONNECT_FAILED',
      exit: EXIT.UNAVAILABLE,
      message: '当前 Receiver 会话不可达。',
    });
    void (async () => {
      if (process.platform !== 'win32') await verifyPrivateSocket(descriptor.address);
      if (settled) return;
      const connected = await withUnixSocketTarget(descriptor.address, target => {
        if (settled) return null;
        return new Promise((resolveSocket, rejectSocket) => {
          const client = net.connect(target);
          socket = client;
          const cleanup = () => {
            client.off('connect', onConnect);
            client.off('error', onError);
            client.off('close', onClose);
          };
          const onConnect = () => { cleanup(); resolveSocket(client); };
          const onError = error => { cleanup(); client.destroy(); rejectSocket(error); };
          const onClose = () => { cleanup(); rejectSocket(Object.assign(new Error('CLI connection closed'), { code: 'CLI_CONNECT_FAILED' })); };
          client.once('connect', onConnect);
          client.once('error', onError);
          client.once('close', onClose);
        });
      });
      if (!connected || settled) { connected?.destroy(); return; }
      connected.on('data', chunk => {
        buffer += chunk;
        if (buffer.length > MAX_REQUEST_BYTES) return finish({ ok: false, code: 'CLI_RESPONSE_TOO_LARGE', exit: EXIT.UNAVAILABLE });
        const newline = buffer.indexOf('\n');
        if (newline < 0) return;
        try { finish(JSON.parse(buffer.slice(0, newline))); }
        catch { finish({ ok: false, code: 'CLI_PROTOCOL_ERROR', exit: EXIT.INVALID }); }
      });
      connected.on('error', failConnect);
      connected.on('end', () => finish({ ok: false, code: 'CLI_SESSION_UNAVAILABLE', exit: EXIT.UNAVAILABLE }));
      connected.write(`${JSON.stringify({ token: descriptor.token, action, args })}\n`);
    })().catch(failConnect);
  });
}

export function webCliUsage() { return WEB_CLI_USAGE; }
