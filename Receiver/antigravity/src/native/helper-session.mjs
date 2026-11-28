import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { readFile, realpath, unlink } from 'node:fs/promises';
import path from 'node:path';
import { AcpPeer } from './peer.mjs';
import { nativeCommand } from '../../../common/native-command.mjs';
import { msg } from '../../../common/locale.mjs';
import { antigravityEnvironment } from './environment.mjs';

export const HELPER_NATIVE_VERSION = '1.5.13';
export const HELPER_SETTINGS = { toolPermission: 'strict', allowNonWorkspaceAccess: false };

export const helperProfile = name => `---
name: ${name}
description: Read-only HarnessHub helper
mainAgent: true
subagent: false
hidden: true
inheritMcp: false
inheritCustomizations: false
commandExecutionPolicy: 'off'
tools: [view_file]
---

# System Prompt
Read and analyze the files needed for the assigned task. Return findings to the assigning agent.
`;

const RESULT_LIMIT = 32_000;
const SETUP_TIMEOUT = 30_000;
const option = (response, id) => response?.configOptions?.find(item => item.id === id);
const helperError = publicMessage => Object.assign(new Error(publicMessage), { publicMessage });

async function workspaceRead(call, workspace) {
  const requested = call?.rawInput?.Path;
  const reported = call?.locations?.[0]?.path;
  if (call?.name !== 'read_file' || call.kind !== 'read' || call.locations?.length !== 1
    || typeof requested !== 'string' || !path.isAbsolute(requested)
    || typeof reported !== 'string' || !path.isAbsolute(reported)) return false;
  const target = await realpath(requested);
  if (await realpath(reported) !== target) return false;
  const relative = path.relative(workspace, target);
  return relative !== '..' && !relative.startsWith(`..${path.sep}`) && !path.isAbsolute(relative);
}

export async function runHelperSession({ launch, profile, profileFile, settingsFile, geminiDir, directory, neutralCwd, cwd, input, signal, onOperation,
  redact, isNativeAuthWarning,
  spawnProcess = spawn }) {
  signal.throwIfAborted();
  if (await readFile(profileFile, 'utf8') !== helperProfile(profile)) throw helperError(msg('只读帮手配置不可用。', 'Read-only helper profile is unavailable.'));
  const settings = JSON.parse(await readFile(settingsFile, 'utf8'));
  const expectedProvider = launch.env.GEMINI_API_KEY ? 'gemini' : undefined;
  if (!Object.entries(HELPER_SETTINGS).every(([key, value]) => settings?.[key] === value)
    || settings.modelProvider !== expectedProvider) {
    throw helperError(msg('只读帮手权限配置不可用。', 'Read-only helper permission settings are unavailable.'));
  }
  const workspace = await realpath(cwd);
  signal.throwIfAborted();
  const logFile = path.join(directory, `${randomUUID()}.log`);
  const env = { ...antigravityEnvironment(directory, launch.env), XDG_CONFIG_HOME: path.join(directory, '.config'),
    XDG_DATA_HOME: path.join(directory, '.local', 'share'), XDG_CACHE_HOME: path.join(directory, '.cache') };
  for (const key of ['ANTIGRAVITY_APP_DATA_DIR', 'ANTIGRAVITY_CONFIG_REL_DIR', 'AGY_ACCOUNT']) delete env[key];
  const command = nativeCommand(launch.executable, ['acp', '--stdio', '--disable-telemetry',
    '--gemini-dir', geminiDir, '--app-data-dir', 'antigravity-cli', '--agent', profile,
    '--include-default-customizations=false', '--log-file', logFile]);
  const child = spawnProcess(command.file, command.args, {
    cwd: neutralCwd, env, stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true,
  });
  const exited = new Promise(resolve => child.once('close', resolve));
  const peer = new AcpPeer(child.stdout, child.stdin);
  child.stderr.resume();
  child.on('error', () => peer.close());
  child.on('exit', () => peer.close());
  const kill = () => {
    peer.close();
    child.kill('SIGKILL');
  };
  signal.addEventListener('abort', kill, { once: true });
  let sessionId;
  let text = '';
  let clipped = false;
  let permissionDenied = false;
  peer.on('request', async (frame, respond) => {
    if (frame.method !== 'session/request_permission') {
      respond(undefined, { code: -32601, message: 'Method not found' });
      return;
    }
    const permitted = frame.params?.sessionId === sessionId
      && await workspaceRead(frame.params?.toolCall, workspace).catch(() => false);
    const options = frame.params?.options;
    const choice = Array.isArray(options) && options.find(item => item?.kind === (permitted ? 'allow_once' : 'reject_once'));
    permissionDenied ||= !permitted || !choice;
    respond({ outcome: !signal.aborted && typeof choice?.optionId === 'string'
      ? { outcome: 'selected', optionId: choice.optionId } : { outcome: 'cancelled' } });
  });
  peer.on('notification', frame => {
    if (frame.method !== 'session/update' || !sessionId || frame.params?.sessionId !== sessionId) return;
    const update = frame.params?.update;
    if (update?.sessionUpdate === 'agent_message_chunk' && update.content?.type === 'text'
      && typeof update.content.text === 'string') {
      const room = RESULT_LIMIT - text.length;
      text += update.content.text.slice(0, room);
      clipped ||= update.content.text.length > room;
    } else if (update?.sessionUpdate === 'tool_call' && typeof update.toolCallId === 'string') {
      const label = { read: 'read_file', search: 'search' }[update.kind] ?? 'tool';
      onOperation({ id: update.toolCallId, tool: label, at: new Date().toISOString() });
    }
  });
  try {
    const init = await peer.request('initialize', { protocolVersion: 1,
      clientInfo: { name: 'harnesshub-antigravity-helper', version: '1' }, clientCapabilities: {} }, SETUP_TIMEOUT);
    if (init?.protocolVersion !== 1 || init.agentInfo?.version !== HELPER_NATIVE_VERSION) {
      throw helperError(msg('Antigravity 帮手 ACP 版本不兼容。', 'Antigravity helper ACP version is incompatible.'));
    }
    if (launch.env.GEMINI_API_KEY) {
      await peer.request('authenticate', { methodId: 'gemini-api-key',
        _meta: { apiKey: launch.env.GEMINI_API_KEY } }, SETUP_TIMEOUT);
    }
    const opened = await peer.request('session/new', { cwd: neutralCwd, mcpServers: [],
      _meta: { antigravity: { systemPrompt: { append: `Read project files using absolute paths under ${JSON.stringify(workspace)}.` } } },
    }, SETUP_TIMEOUT);
    sessionId = opened?.sessionId;
    if (!sessionId) throw helperError(msg('Antigravity 未返回帮手会话。', 'Antigravity did not return a helper session.'));
    const startupLog = await readFile(logFile, 'utf8');
    if (/falling back to default/i.test(startupLog)) throw helperError(msg('Antigravity 未加载只读帮手配置。', 'Antigravity did not load the read-only helper profile.'));
    let confirmed;
    try {
      await peer.request('session/set_config_option', { sessionId, configId: 'model', value: input.model_id }, SETUP_TIMEOUT);
      confirmed = await peer.request('session/set_config_option', {
        sessionId, configId: 'thought_level', value: input.thinking_level,
      }, SETUP_TIMEOUT);
    } catch {
      throw helperError(msg('Antigravity 拒绝了指定的模型 ID 或思考级别。', 'Antigravity rejected the requested model ID or thinking level.'));
    }
    if (option(confirmed, 'model')?.currentValue !== input.model_id
      || option(confirmed, 'thought_level')?.currentValue !== input.thinking_level) {
      throw helperError(msg('Antigravity 未确认指定的模型 ID 和思考级别。', 'Antigravity did not confirm the requested model ID and thinking level.'));
    }
    signal.throwIfAborted();
    const result = await peer.request('session/prompt', {
      sessionId, prompt: [{ type: 'text', text: input.prompt }],
    }, 0);
    if (isNativeAuthWarning(text.slice(0, 4096))) throw helperError(msg('Antigravity 帮手的登录已失效。', 'Antigravity helper sign-in has expired.'));
    if (result?.stopReason !== 'end_turn' || !text.trim()) {
      throw helperError(permissionDenied
        ? msg('帮手的工具操作未获授权。只允许读取当前工作区内的文件。', 'Helper tool call was not authorized. Only reading files inside the active workspace is allowed.')
        : msg('Antigravity 帮手未返回完整结果。', 'Antigravity helper did not return a complete result.'));
    }
    return { text: redact(text.trim()), clipped };
  } finally {
    if (sessionId && !peer.closed) await peer.request('session/close', { sessionId }, 2000).catch(() => {});
    signal.removeEventListener('abort', kill);
    kill();
    await exited;
    await unlink(logFile).catch(() => {});
  }
}
