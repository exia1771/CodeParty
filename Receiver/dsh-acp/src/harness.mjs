// The DeepSeek Harness descriptor for the shared receiver connector.
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { CloneSupervisor } from '../../common/clone-supervisor.mjs';
import { extensionSecretNames } from '../../common/extensions.mjs';
import { DshInsights, DshNativeRuntime } from './native/runtime.mjs';

const manifest = async () => JSON.parse(await readFile(new URL('../package.json', import.meta.url), 'utf8'));

/** DSH's native capabilities as the Hub understands them. */
function capabilities(runtime, binding) {
  const caps = runtime?.capabilities ?? {};
  const sessions = caps.sessionCapabilities ?? {};
  const canApprove = (binding?.permissions ?? []).includes('runs.execute');
  return {
    chat: { state: 'supported' },
    hub_publish: { state: 'supported' },
    resume: sessions.resume ? { state: 'supported' } : { state: 'unsupported', reason: 'not_declared' },
    load: { state: 'unsupported', reason: 'not_declared' },
    close: sessions.close ? { state: 'supported' } : { state: 'unsupported', reason: 'not_declared' },
    cancel: { state: 'supported' },
    multi_session: { state: 'supported' },
    native_permission: canApprove ? { state: 'supported' } : { state: 'unsupported', reason: 'policy_disabled' },
    structured_question: { state: 'unsupported', reason: 'not_declared' },
    rich_content: runtime?.acceptsImages === true
      ? { state: 'limited', reason: 'image_input_untested' }
      : { state: 'unsupported', reason: 'not_implemented' },
  };
}

export const DSH_HARNESS = Object.freeze({
  kind: 'deepseek', name: 'DeepSeek Harness', configKey: 'dsh', implementation: 'harnesshub-dsh-acp-connector',
  profileId: 'deepseek-harness-acp', insightsSource: 'dsh', routeContext: true, approvalKeyPrefix: 'dsh-perm', newThreadsHaveHistory: true,
  activeTurnAfterNativeStart: true, inFlightBeforeNativeIsQueued: true,
  // The private inbox identifies each admission by event id while an earlier
  // one is still queued. The most recent gate owns the next approval scope.
  concurrentSteering: true,
  codes: Object.freeze({ auth: 'AUTH_REQUIRED', requestFailed: 'ACP_REQUEST_FAILED', unsupported: 'ACP_UNSUPPORTED' }),
  // DSH's ordinary native tool requests have no command review; they still get a one-time card.
  allowUnreviewedApproval: true,
  // DSH's ACP request has no verified native session scope; never infer one.
  nativeSessionApproval: false,
  // DSH's native permission bridge is the policy boundary; messages.send is enough.
  nativePermissionWithoutRunsExecute: true,
  // DSH maps every non-completed ACP stop to a failed/unknown source, never a success.
  failedTurnState: 'failed',
  interruptedTurnState: 'failed',
  settleSubmittedOutputs: true,
  revokedLogEvent: 'project-revoked',
  // On pre-workspace Hubs membership is the only signal to report a ready session.
  preopenSession: true,
  goneLogEvent: 'project-gone',
  midTurnReport: true,
  // No project MCPs are bound by the process handshake or its private probe.
  sessionScopedExtensions: true,
  permissionModesSupported: runtime => runtime?.sessionPermissionModes === true,
  expandModel(model) {
    if (typeof model?.model_id !== 'string' || model.provider !== undefined) return model;
    try {
      const pair = JSON.parse(model.model_id);
      if (Array.isArray(pair) && typeof pair[0] === 'string' && typeof pair[1] === 'string') {
        return { ...model, provider: pair[0], model_id: pair[1] };
      }
    } catch { /* a plain model id is used as-is */ }
    return model;
  },
  createRuntime: options => new DshNativeRuntime(options),
  createCloneSupervisor({ config, instanceId }) {
    if (!config.hub.token || !config.configFile) return null;

    const { baseUrl, tokenEnv, credentialEnv, token } = config.hub;
    return new CloneSupervisor({
      hub: { base_url: baseUrl, token_env: tokenEnv, credential_env: credentialEnv },
      source_receiver_instance_id: instanceId,
      state_dir: path.join(config.stateDir, 'clone-supervisor'),
      launch: {
        command: process.execPath,
        args: [fileURLToPath(new URL('./connector-cli.mjs', import.meta.url)), '--config', '{config}',
          '--clone-source-config', config.configFile],
        config_template: config.configFile,
        passthrough_env: [config.dsh.apiKeyEnv, 'HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY',
          'http_proxy', 'https_proxy', 'all_proxy', 'no_proxy', 'NODE_USE_ENV_PROXY', 'NODE_EXTRA_CA_CERTS',
          'NODE_USE_SYSTEM_CA', 'SSL_CERT_FILE', 'SSL_CERT_DIR', 'HARNESSHUB_MANAGED_HUB_URL',
          'HARNESSHUB_MEMORY_STATE_DIR', 'HARNESSHUB_UPDATE_STATE_DIR', 'XDG_STATE_HOME', 'LOCALAPPDATA',
          ...extensionSecretNames(config.extensions ?? [], [tokenEnv, credentialEnv]),
          ...(config.customEnv?.names ?? [])],
        ready_timeout_ms: 120_000,
      },
    }, { sourceToken: token });
  },
  runtimeOptions: config => ({ models: config.models, quotaBalanceUrl: config.quotas?.balanceUrl,
    quotaStaleAfterSeconds: config.quotas?.staleAfterSeconds, quotasEnabled: config.quotas?.enabled !== false }),
  createInsights: options => new DshInsights(options),
  reportPayload(payload, { connector, route }) {
    const runtime = connector.runtime;
    payload.receiver.agent_name = runtime?.agentInfo?.name ?? null;
    payload.receiver.agent_version = runtime?.agentInfo?.version ?? null;
    payload.receiver.protocol_version = runtime?.protocolVersion != null ? String(runtime.protocolVersion) : null;
    payload.capabilities = { ...capabilities(runtime, route?.binding), ...payload.capabilities };
    if (connector.interactionEntries?.session_permission_modes === true) {
      payload.capabilities.session_permission_modes = runtime?.sessionPermissionModes
        ? { state: 'supported' } : { state: 'unsupported', reason: 'not_declared' };
    }
    if (connector.interactionEntries?.task_conversations === true && connector.interactionEntries.delegation_retired !== true) {
      payload.capabilities.task_conversations = runtime?.capabilities?.sessionCapabilities?.close !== undefined
        ? { state: 'supported' } : { state: 'unsupported', reason: 'not_declared' };
    }
  },
  describe: async () => ({
    harness: { name: 'DeepSeek Harness', version: null },
    receiver: { name: 'dsh-acp', version: (await manifest()).version },
  }),
});
