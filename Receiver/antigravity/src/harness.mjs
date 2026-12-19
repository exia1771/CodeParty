// The Antigravity descriptor for the shared receiver connector.
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { availableCloneFiles, CloneSupervisor } from '../../common/clone-supervisor.mjs';
import { harnessVersion } from '../../common/discovery.mjs';
import { NativeRuntime } from './native/runtime.mjs';
import { RouteInsights } from '../../codex-app-server/src/insights.mjs';

const manifest = async () => JSON.parse(await readFile(new URL('../package.json', import.meta.url), 'utf8'));
const GOOGLE_LOGIN_FILES = ['.gemini/antigravity-cli/antigravity-oauth-token', '.config/antigravity/plugin-secrets.json'];

/** Hub `CommandValidation.VisibleAscii` accepts 1-64 chars in `\x21-\x7e` (no spaces). */
function visibleAsciiToken(value) {
  if (typeof value !== 'string') return null;
  const normalized = value.trim().replace(/\s+/g, '-');
  return /^[\x21-\x7e]{1,64}$/.test(normalized) ? normalized : null;
}

/** The configured binary's version extracted via `--version`, or null when unknown. */
export async function antigravityVersion(executable) {
  if (!executable) return null;
  return harnessVersion(executable);
}

/**
 * Antigravity's native capabilities mapped honestly to the Hub's closed-world
 * capability/reason contract (Hub ReceiverDtos.cs).
 */
function capabilities(runtime, connector, route) {
  const caps = runtime?.capabilities ?? {};
  const sessions = caps.sessionCapabilities ?? {};
  const canResume = sessions.resume !== undefined || caps.loadSession === true || sessions.load !== undefined;
  const canLoad = caps.loadSession === true || sessions.load !== undefined;
  const canClose = sessions.close !== undefined;
  const canApprove = connector.nativePermissionAuthorized(route);
  return {
    chat: { state: 'supported' },
    hub_publish: { state: 'supported' },
    resume: canResume ? { state: 'supported' } : { state: 'unsupported', reason: 'not_declared' },
    load: canLoad ? { state: 'supported' } : { state: 'unsupported', reason: 'not_declared' },
    close: canClose ? { state: 'supported' } : { state: 'unsupported', reason: 'not_declared' },
    cancel: { state: 'supported' },
    multi_session: { state: 'supported' },
    native_permission: canApprove ? { state: 'supported' } : { state: 'unsupported', reason: 'policy_disabled' },
    structured_question: { state: 'unsupported', reason: 'not_declared' },
    rich_content: runtime?.acceptsImages === true
      ? { state: 'limited', reason: 'untested' }
      : { state: 'unsupported', reason: 'not_implemented' },
  };
}

export const ANTIGRAVITY_HARNESS = Object.freeze({
  prioritizeRecentMessages: true,
  kind: 'antigravity',
  name: 'Antigravity',
  configKey: 'antigravity',
  implementation: 'harnesshub-antigravity',
  profileId: 'antigravity',
  routeContext: true,
  // The process only installs the fixed Hub transport. Project MCPs are bound on
  // open(), so discovery and shared extension sync can overlap ACP initialization.
  sessionScopedExtensions: true,
  inFlightBeforeNativeIsQueued: true,
  activeTurnAfterNativeStart: true,
  midTurnReport: true,
  // Antigravity ACP permission options have no verified session-scoped rule boundary;
  // only allow_once / reject_once are mapped, never allow_always.
  nativeSessionApproval: false,
  permissionModesSupported: runtime => runtime?.sessionPermissionModes === true,
  codes: Object.freeze({
    auth: 'ANTIGRAVITY_AUTH_REQUIRED',
    requestFailed: 'ANTIGRAVITY_REQUEST_FAILED',
    unsupported: 'ANTIGRAVITY_UNSUPPORTED',
  }),
  insightsSource: 'antigravity',
  requiredHubEntries: Object.freeze(['receiver_reports', 'action_outputs', 'message_lookup']),
  createRuntime: options => new NativeRuntime(options),
  async createCloneSupervisor({ config, instanceId }) {
    if (!config.hub.token || !config.configFile) return null;

    const { home, apiKey } = config.antigravity;
    const copyHomeFiles = await availableCloneFiles(home, apiKey ? [] : GOOGLE_LOGIN_FILES);

    return new CloneSupervisor({
      hub: { base_url: config.hub.baseUrl, token_env: config.hub.tokenEnv, credential_env: config.hub.credentialEnv },
      source_receiver_instance_id: instanceId,
      state_dir: path.join(config.stateDir, 'clone-supervisor'),
      launch: {
        command: process.execPath,
        args: [fileURLToPath(new URL('../src/connector-cli.mjs', import.meta.url)), '--config', '{config}'],
        config_template: config.configFile,
        copy_home_from: home,
        copy_home_files: copyHomeFiles,
        passthrough_env: ['GEMINI_API_KEY', 'HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY',
          'http_proxy', 'https_proxy', 'all_proxy', 'no_proxy', 'NODE_USE_ENV_PROXY', 'NODE_EXTRA_CA_CERTS',
          'NODE_USE_SYSTEM_CA', 'SSL_CERT_FILE', 'SSL_CERT_DIR', 'HARNESSHUB_MANAGED_HUB_URL',
          'HARNESSHUB_MEMORY_STATE_DIR', 'XDG_STATE_HOME', 'LOCALAPPDATA',
          ...(config.customEnv?.names ?? [])],
        ready_timeout_ms: 120_000,
      },
    }, { sourceToken: config.hub.token });
  },
  runtimeOptions: config => ({
    promptTimeoutMs: config.poll?.promptTimeoutMs ?? null,
    permissionTimeoutMs: config.poll?.permissionTimeoutMs ?? 600000,
  }),
  createInsights: options => new RouteInsights(options),
  reportPayload(payload, { connector, route }) {
    const runtime = connector.runtime;
    payload.receiver.agent_name = visibleAsciiToken(runtime?.agentInfo?.name) ?? visibleAsciiToken(payload.receiver.agent_name) ?? 'antigravity';
    payload.receiver.agent_version = visibleAsciiToken(runtime?.agentInfo?.version) ?? visibleAsciiToken(payload.receiver.agent_version);
    payload.receiver.protocol_version = runtime?.protocolVersion != null ? visibleAsciiToken(String(runtime.protocolVersion)) : null;
    payload.capabilities = { ...payload.capabilities, ...capabilities(runtime, connector, route) };
    if (connector.interactionEntries?.session_permission_modes === true) {
      payload.capabilities.session_permission_modes = runtime?.sessionPermissionModes === true
        ? { state: 'supported' }
        : { state: 'unsupported', reason: 'not_declared' };
    }
    if (connector.interactionEntries?.task_conversations === true && connector.interactionEntries.delegation_retired !== true) {
      payload.capabilities.task_conversations = runtime?.capabilities?.sessionCapabilities?.close !== undefined
        ? { state: 'supported' }
        : { state: 'unsupported', reason: 'not_declared' };
    }
  },
  describe: async config => ({
    harness: { name: 'Antigravity', version: await antigravityVersion(config.antigravity?.executable) },
    receiver: { name: 'antigravity', version: (await manifest()).version },
  }),
});
