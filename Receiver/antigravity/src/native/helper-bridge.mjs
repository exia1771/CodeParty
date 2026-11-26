import { randomUUID } from 'node:crypto';
import { lstat, mkdtemp, mkdir, rm, symlink, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { helperProfile, HELPER_SETTINGS } from './helper-session.mjs';

export const HELPER_TOOL = 'invoke_subagent_with_model';
const SCRIPT = fileURLToPath(new URL('./helper-mcp.mjs', import.meta.url));
const MAX_BODY_BYTES = 80_000;
export const HELPER_INPUT_SCHEMA = {
  type: 'object', additionalProperties: false,
  required: ['model_id', 'thinking_level', 'prompt'],
  properties: {
    model_id: { type: 'string', minLength: 1, maxLength: 128 },
    thinking_level: { type: 'string', enum: ['low', 'medium', 'high', 'xhigh', 'max'] },
    prompt: { type: 'string', minLength: 1, maxLength: 16000 },
  },
};

function validInput(value) {
  return value && Object.keys(value).length === 3
    && typeof value.model_id === 'string' && /^[a-z0-9][a-z0-9._-]{0,127}$/i.test(value.model_id)
    && HELPER_INPUT_SCHEMA.properties.thinking_level.enum.includes(value.thinking_level)
    && typeof value.prompt === 'string' && value.prompt.length <= 16000 && Boolean(value.prompt.trim());
}

export function helperToolArguments(value) {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return null;
  // Antigravity adds a toolSummary field when it exposes a direct MCP declaration.
  const { toolSummary, ...input } = value;
  if (toolSummary !== undefined && typeof toolSummary !== 'string') return null;
  return validInput(input) ? input : null;
}

export async function startHelperBridge(lookupThread, invoke, { home, apiKey }) {
  // Google OAuth is read by agy from its own native cache. Share only that one
  // file path, with separate settings, logs, project roots, and MCP directories.
  const sourceToken = path.join(home, '.gemini', 'antigravity-cli', 'antigravity-oauth-token');
  if (!apiKey) {
    const token = await lstat(sourceToken).catch(error => {
      if (error.code === 'ENOENT') return null;
      throw error;
    });
    if (!token?.isFile() || !token.size) return null;
  }
  const directory = await mkdtemp(path.join(os.tmpdir(), 'hh-agy-'));
  const socket = path.join(directory, 'helper.sock');
  const geminiDir = path.join(directory, 'gemini');
  const neutralCwd = path.join(directory, 'workspace');
  const profile = `harnesshub-helper-${randomUUID()}`;
  const profileFile = path.join(geminiDir, 'config', 'agents', `${profile}.md`);
  const settingsFile = path.join(geminiDir, 'antigravity-cli', 'settings.json');
  const bindings = new Map();
  const reply = (res, status, data) => {
    res.writeHead(status, { 'content-type': 'application/json' });
    res.end(JSON.stringify(data));
  };
  const server = createServer({ requestTimeout: 5000 }, async (req, res) => {
    const session = bindings.get(req.url);
    if (req.method !== 'POST' || !session) {
      reply(res, 404, { error: '当前帮手绑定已关闭。' });
      return;
    }
    try {
      const chunks = [];
      let size = 0;
      for await (const chunk of req) {
        size += chunk.length;
        if (size > MAX_BODY_BYTES) {
          reply(res, 413, { error: '帮手请求太长。' });
          return;
        }
        chunks.push(chunk);
      }
      const input = JSON.parse(Buffer.concat(chunks));
      if (!validInput(input)) {
        reply(res, 400, { error: '需要模型 ID、思考级别和任务说明。' });
        return;
      }
      const thread = bindings.get(req.url) === session && lookupThread(session.threadId);
      const result = thread && invoke(thread, input, { profile, profileFile, settingsFile, geminiDir, directory, neutralCwd });
      reply(res, result?.id ? 200 : 409, result || { error: '当前会话无法启动帮手。' });
    } catch {
      if (!res.headersSent) reply(res, 400, { error: '帮手请求无法处理。' });
    }
  });
  try {
    await mkdir(path.dirname(profileFile), { recursive: true, mode: 0o700 });
    await writeFile(profileFile, helperProfile(profile), { flag: 'wx', mode: 0o600 });
    await mkdir(path.dirname(settingsFile), { recursive: true, mode: 0o700 });
    const settings = { ...HELPER_SETTINGS, ...(apiKey ? { modelProvider: 'gemini' } : {}) };
    await writeFile(settingsFile, JSON.stringify(settings), { flag: 'wx', mode: 0o600 });
    if (!apiKey) await symlink(sourceToken, path.join(path.dirname(settingsFile), path.basename(sourceToken)));
    await mkdir(neutralCwd, { mode: 0o700 });
    await new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(socket, resolve);
    });
  } catch (error) {
    await rm(directory, { recursive: true, force: true }).catch(() => {});
    throw error;
  }
  return {
    bind() {
      const key = `/${randomUUID()}`;
      // Antigravity assembles mcp_<server name>_<tool name>, with a 64-character cap.
      const name = `hh_helper_${Buffer.from(key.slice(1).replaceAll('-', ''), 'hex').toString('base64url')}`;
      const binding = { threadId: null, toolName: `mcp_${name}_${HELPER_TOOL}`,
        server: { name, type: 'stdio', command: process.execPath, args: [SCRIPT, socket, key] },
        close: () => bindings.delete(key) };
      bindings.set(key, binding);
      return binding;
    },
    async close() {
      bindings.clear();
      await new Promise(resolve => {
        server.close(resolve);
        server.closeAllConnections();
      });
      await rm(directory, { recursive: true, force: true }).catch(() => {});
    },
  };
}
