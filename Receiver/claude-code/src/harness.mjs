// The Claude Code descriptor for the shared receiver connector (CODEX_HARNESS in
// ../../codex-app-server/src/connector.mjs describes the fields).
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { availableCloneFiles, CloneSupervisor } from '../../common/clone-supervisor.mjs';
import { extensionSecretNames } from '../../common/extensions.mjs';
import { harnessVersion } from '../../codex-app-server/src/discovery.mjs';
import { NativeRuntime } from './native/runtime.mjs';
import { RouteInsights } from '../../codex-app-server/src/insights.mjs';
import { resolveClaudeSdk } from './sdk-package.mjs';

const manifest = async url => JSON.parse(await readFile(new URL(url, import.meta.url), 'utf8'));

/** The configured binary's version, or the Claude Code version the Agent SDK bundles. */
export async function claudeVersion(executable) {
  if (executable) return harnessVersion(executable);
  return resolveClaudeSdk()?.claudeCodeVersion ?? null;
}

export const CLAUDE_HARNESS = Object.freeze({
  kind: 'claude-code', name: 'Claude Code', configKey: 'claude', implementation: 'harnesshub-claude-code', profileId: 'claude-code',
  codes: Object.freeze({ auth: 'CLAUDE_AUTH_REQUIRED', requestFailed: 'CLAUDE_REQUEST_FAILED', unsupported: 'CLAUDE_UNSUPPORTED' }),
  insightsSource: 'claude',
  requiredHubEntries: Object.freeze(['receiver_reports', 'action_outputs', 'message_lookup']),
  createRuntime: options => new NativeRuntime(options),
  async createCloneSupervisor({ config, instanceId }) {
    const { baseUrl, tokenEnv, credentialEnv, token } = config.hub;
    if (!token || !config.configFile) return null;
    const home = config.claude.followedHome ?? config.claude.home;
    return new CloneSupervisor({
      hub: { base_url: baseUrl, token_env: tokenEnv, credential_env: credentialEnv },
      source_receiver_instance_id: instanceId,
      state_dir: path.join(config.stateDir, 'clone-supervisor'),
      launch: {
        command: process.execPath,
        args: [fileURLToPath(new URL('./connector-cli.mjs', import.meta.url)), '--config', '{config}'],
        config_template: config.configFile,
        copy_home_from: home,
        // Keep project history, sessions and local trust decisions out of the new profile.
        copy_home_files: await availableCloneFiles(home, ['settings.json', '.credentials.json']),
        passthrough_env: ['HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY',
          'http_proxy', 'https_proxy', 'all_proxy', 'no_proxy', 'NODE_USE_ENV_PROXY', 'NODE_EXTRA_CA_CERTS',
          'NODE_USE_SYSTEM_CA', 'SSL_CERT_FILE', 'SSL_CERT_DIR', 'HARNESSHUB_MANAGED_HUB_URL',
          'HARNESSHUB_MEMORY_STATE_DIR', 'HARNESSHUB_UPDATE_STATE_DIR', 'XDG_STATE_HOME',
          ...extensionSecretNames(config.extensions ?? [], [tokenEnv, credentialEnv]),
          ...(config.customEnv?.names ?? [])],
        ready_timeout_ms: 120_000,
      },
    }, { sourceToken: token });
  },
  // Whole-turn average: the main-loop output of our own native results (result.usage, subagents
  // and helper calls excluded; background notification turns never counted) over the receiver's
  // whole-turn wall clock, tools and approval waits included. duration_api_ms still has no
  // same-scope proof against retries, subagents and cumulative history, so no api_elapsed sample.
  createInsights: options => new RouteInsights({ ...options, throughputTokenBasis: 'main_loop_output',
    throughputTiming: 'turn_wall', throughputTurnTokens: 'result' }),
  describe: async config => ({
    harness: { name: 'Claude Code', version: await claudeVersion(config.claude.executable) },
    receiver: { name: 'claude-code', version: (await manifest('../package.json')).version },
  }),
});
