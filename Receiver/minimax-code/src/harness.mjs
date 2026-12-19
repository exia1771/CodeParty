// MiniMax Code descriptor for the shared HarnessHub receiver connector.
import { execFile } from 'node:child_process';
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { availableCloneFiles, CloneSupervisor } from '../../common/clone-supervisor.mjs';
import { readMinimaxAuthState, resolveActiveOAuthRegion } from './native/sign-in.mjs';
import { extensionSecretNames } from '../../common/extensions.mjs';
import { MiniMaxInsights } from './context.mjs';
import { spawnCommand } from './native/peer.mjs';
import { NativeRuntime, parseMcodeModelValue } from './native/runtime.mjs';

const manifest = async () => JSON.parse(await readFile(new URL('../package.json', import.meta.url), 'utf8'));

function cleanProbeEnv(baseEnv = process.env) {
  const env = { ...baseEnv };
  for (const key of Object.keys(env)) {
    if (/^HARNESSHUB_/i.test(key)) delete env[key];
  }
  return env;
}

function probeVersion(executable) {
  return new Promise(resolve => {
    const cmd = spawnCommand(executable, ['--version']);
    execFile(cmd.file, cmd.args, { env: cleanProbeEnv(process.env), timeout: 8000, windowsHide: true }, (error, stdout) => {
      if (error) return resolve(null);
      const line = String(stdout ?? '').split(/\r?\n/).find(Boolean)?.trim() ?? '';
      resolve(line.match(/\d+\.\d+\S*/)?.[0] ?? null);
    });
  });
}

function capabilities(runtime, binding) {
  const caps = runtime?.capabilities ?? {};
  const sessions = caps.sessionCapabilities ?? {};
  const canApprove = (binding?.permissions ?? []).includes('runs.execute');
  return {
    chat: { state: 'unverified', reason: 'untested' },
    hub_publish: { state: 'unverified', reason: 'untested' },
    resume: sessions.resume ? { state: 'limited', reason: 'untested' } : { state: 'unsupported', reason: 'not_declared' },
    load: caps.loadSession ? { state: 'limited', reason: 'not_implemented' } : { state: 'unsupported', reason: 'not_declared' },
    close: sessions.close ? { state: 'limited', reason: 'untested' } : { state: 'unsupported', reason: 'not_declared' },
    cancel: { state: 'limited', reason: 'untested' },
    multi_session: { state: 'limited', reason: 'untested' },
    native_permission: canApprove ? { state: 'limited', reason: 'untested' } : { state: 'unsupported', reason: 'policy_disabled' },
    structured_question: { state: 'unsupported', reason: 'not_declared' },
    rich_content: caps.promptCapabilities?.image === true && runtime?.acceptsImages === true
      ? { state: 'limited', reason: 'untested' }
      : { state: 'unsupported', reason: 'not_implemented' },
  };
}

export const MINIMAX_HARNESS = Object.freeze({
  kind: 'minimax-code',
  name: 'MiniMax Code',
  configKey: 'minimax',
  implementation: 'harnesshub-minimax-code',
  profileId: 'minimax-code',
  insightsSource: 'minimax-code',
  routeContext: true,
  approvalKeyPrefix: 'mcode-perm',
  requiredHubEntries: Object.freeze(['receiver_reports', 'action_outputs', 'message_lookup']),
  inFlightBeforeNativeIsQueued: true,
  activeTurnAfterNativeStart: true,
  midTurnReport: true,
  prioritizeRecentMessages: true,
  nativeSessionApproval: false,
  allowUnreviewedApproval: true,
  // No project MCPs are bound by the process handshake or its private probe.
  sessionScopedExtensions: true,
  permissionModesSupported: runtime => runtime?.sessionPermissionModes === true,
  codes: Object.freeze({
    auth: 'MINIMAX_AUTH_REQUIRED',
    requestFailed: 'ACP_REQUEST_FAILED',
    unsupported: 'ACP_UNSUPPORTED',
  }),
  expandModel(model) {
    if (!model || typeof model.model_id !== 'string') return model;
    if (model.model_id.startsWith('m:')) {
      const parsed = parseMcodeModelValue(model.model_id);
      const id = parsed.variant ? `${parsed.modelId}@${parsed.variant}` : parsed.modelId;
      return { ...model, ...(parsed.provider ? { provider: parsed.provider } : {}), model_id: id };
    }
    if (model.provider === undefined && model.model_id.includes('/')) {
      const slash = model.model_id.indexOf('/');
      const provider = model.model_id.slice(0, slash);
      const rest = model.model_id.slice(slash + 1);
      if (provider && rest) return { ...model, provider, model_id: rest };
    }
    return model;
  },
  createRuntime: options => new NativeRuntime(options),
  async createCloneSupervisor({ config, instanceId }) {
    if (!config.hub.token || !config.configFile) return null;
    const { baseUrl, tokenEnv, credentialEnv, token } = config.hub;
    const { home, region } = config.minimax;
    const auth = await readMinimaxAuthState(home);
    const active = auth.modelSource !== 'minimax_api_key' && !auth.apiKeyEnvName && !auth.inlineKeyPresent
      && resolveActiveOAuthRegion(auth, region);
    const loginFiles = active ? await availableCloneFiles(home, [
      `auth/prod/${active}/mcode-public/auth-state.json`, `auth/prod/${active}/mcode-public/auth.json`,
    ]) : [];
    return new CloneSupervisor({
      hub: { base_url: baseUrl, token_env: tokenEnv, credential_env: credentialEnv },
      source_receiver_instance_id: instanceId,
      state_dir: path.join(config.stateDir, 'clone-supervisor'),
      launch: {
        command: process.execPath,
        args: [
          fileURLToPath(new URL('./connector-cli.mjs', import.meta.url)),
          '--config', '{config}',
          '--clone-source-config', config.configFile,
        ],
        config_template: config.configFile,
          copy_home_from: home,
          copy_home_files: loginFiles,
        passthrough_env: [
          config.minimax.apiKeyEnv,
          'HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY',
          'http_proxy', 'https_proxy', 'all_proxy', 'no_proxy',
          'NODE_USE_ENV_PROXY', 'NODE_EXTRA_CA_CERTS', 'NODE_USE_SYSTEM_CA',
          'SSL_CERT_FILE', 'SSL_CERT_DIR', 'HARNESSHUB_MANAGED_HUB_URL',
          'HARNESSHUB_MEMORY_STATE_DIR', 'HARNESSHUB_UPDATE_STATE_DIR',
          'XDG_STATE_HOME', 'LOCALAPPDATA',
          ...extensionSecretNames(config.extensions ?? [], [tokenEnv, credentialEnv].filter(Boolean)),
          ...(config.customEnv?.names ?? []),
        ].filter(Boolean),
        ready_timeout_ms: 120_000,
      },
    }, { sourceToken: token });
  },
  runtimeOptions: config => ({
    models: config.models,
    attachmentReadRoots: config.minimax.attachmentReadRoots,
    customEnvValues: config.customEnv?.values ?? {},
    scrubEnv: [config.hub?.tokenEnv, config.hub?.credentialEnv].filter(Boolean),
  }),
  createInsights: options => new MiniMaxInsights(options),
  reportPayload(payload, { connector, route }) {
    const runtime = connector.runtime;
    const rawAgentName = runtime?.agentInfo?.name;
    payload.receiver.agent_name = typeof rawAgentName === 'string' && /^[\x21-\x7e]{1,64}$/.test(rawAgentName)
      ? rawAgentName
      : 'minimax-code';
    const rawVersion = runtime?.agentInfo?.version;
    payload.receiver.agent_version = typeof rawVersion === 'string' && /^[\x21-\x7e]{1,64}$/.test(rawVersion)
      ? rawVersion
      : null;
    payload.receiver.protocol_version = runtime?.protocolVersion != null ? String(runtime.protocolVersion) : null;
    payload.capabilities = { ...capabilities(runtime, route?.binding), ...payload.capabilities };
    if (connector.interactionEntries?.session_permission_modes === true) {
      payload.capabilities.session_permission_modes = runtime?.sessionPermissionModes === true
        ? { state: 'supported' }
        : { state: 'unsupported', reason: 'not_declared' };
    }
  },
  describe: async config => ({
    harness: {
      name: 'MiniMax Code',
      version: config?.minimax?.executable ? await probeVersion(config.minimax.executable) : null,
    },
    receiver: { name: 'minimax-code', version: (await manifest()).version },
  }),
});
