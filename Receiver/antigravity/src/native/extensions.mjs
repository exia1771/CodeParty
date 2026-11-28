// Antigravity extension capability boundaries (verified against ACP spec & codebase records).
// Rules:
// - NEVER mutate global ~/.gemini/antigravity/mcp_config.json for user extensions.
// - Antigravity has NO native Skill registration API: Hub-managed Skills are verified locally
//   and content-loaded on demand with explicit "non-native content-loaded" labeling.
// - Antigravity ACP accepts per-session stdio MCP servers (`type`, `name`, `command`, `args`)
//   without an `env` field; HTTP MCP, env/header secrets, and safe dynamic unload/re-verification
//   remain unsupported unless empirically verified with a real `agy` binary.
import { nativeExtensionName } from '../../../common/extensions.mjs';

const MAX_TOOL_PREFIX_LEN = 48;

export const ANTIGRAVITY_EXTENSION_CAPABILITIES = Object.freeze({
  exclusiveSelection: false,
  nativeSkillRegistration: false,
  contentLoadedSkills: true,
  perSessionStdioMcpNoEnv: 'unverified_without_binary',
  httpMcp: false,
  mcpEnvInjection: false,
  dynamicMcpUnload: false,
  mutatesGlobalMcpConfig: false,
});

/**
 * Classifies whether a normalized MCP extension definition fits Antigravity's minimal ACP
 * per-session stdio subset (`type: 'stdio'`, local `command`, no `env`/`headers_env`/`bearer_token_env`).
 * Never claims native registration or dynamic unload without real binary verification.
 */
export function classifyAntigravityMcpDefinition(definition) {
  const mcp = definition?.mcp;
  if (!mcp || definition?.kind !== 'mcp') {
    return { supported: false, code: 'unsupported', reason: '非 MCP 定义' };
  }
  if (mcp.transport !== 'stdio') {
    return { supported: false, code: 'unsupported', reason: 'Antigravity ACP 每会话 MCP 不支持 HTTP 传输，且不修改全局 mcp_config.json' };
  }
  if (!mcp.command) {
    return { supported: false, code: 'missing_binding', reason: '本机尚未绑定该 stdio MCP 的可执行程序路径' };
  }
  const hasEnv = Object.keys(mcp.env ?? {}).length > 0
    || Object.keys(mcp.headers_env ?? {}).length > 0
    || Boolean(mcp.bearer_token_env);
  if (hasEnv) {
    return { supported: false, code: 'unsupported', reason: 'Antigravity ACP 每会话 stdio 结构体不支持 env/header 凭据注入' };
  }
  const serverName = nativeExtensionName(definition.extension_id);
  if (`mcp_${serverName}_`.length > MAX_TOOL_PREFIX_LEN) {
    return { supported: false, code: 'unsupported', reason: '生成的 Antigravity MCP 工具名前缀超出安全长度上限' };
  }
  return {
    supported: false,
    fitsStdioSubsetShape: true,
    code: 'unsupported',
    reason: '符合 Antigravity 每会话无 env 的 stdio 形状，但当前环境缺少真实 agy 二进制对工具可用性与安全卸载的实测证据，按规则报 unsupported',
    candidateServer: {
      type: 'stdio',
      name: serverName,
      command: mcp.command,
      args: [...(mcp.args ?? [])],
    },
  };
}
