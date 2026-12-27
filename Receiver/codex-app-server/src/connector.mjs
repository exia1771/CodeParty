// Codex app-server adapter: the Hub orchestration core is shared by every receiver
// (../../common/connector.mjs); this module only supplies Codex's native descriptor.
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { availableCloneFiles, CloneSupervisor } from '../../common/clone-supervisor.mjs';
import { Connector as SharedConnector, acquireStateLock,
  createConnector as createSharedConnector } from '../../common/connector.mjs';
import { harnessVersion } from '../../common/discovery.mjs';
import { NativeRuntime } from './native/runtime.mjs';
import { CodexCloneCache } from './clone-cache.mjs';
import { RouteInsights } from './insights.mjs';

export { acquireStateLock };

/** The harness descriptor consumed by the shared connector factory. */
export const CODEX_HARNESS = Object.freeze({
  kind: 'codex', name: 'Codex', configKey: 'codex', implementation: 'harnesshub-codex-app-server', profileId: 'codex-app-server',
  codes: Object.freeze({ auth: 'CODEX_AUTH_REQUIRED', requestFailed: 'CODEX_REQUEST_FAILED', unsupported: 'CODEX_UNSUPPORTED' }),
  insightsSource: 'codex',
  requiredHubEntries: Object.freeze(['receiver_reports', 'action_outputs', 'message_lookup']),
  runtimeOptions: config => ({ models: config.models }),
  createRuntime: options => new NativeRuntime(options),
  createInsights: options => new RouteInsights(options),
  async createCloneSupervisor(instance) {
    const { config, instanceId } = instance;
    if (!config.hub.token || !config.configFile) return null;

    // Use only the chosen profile's native login files. Session history stays in the source home.
    const copyHomeFiles = await availableCloneFiles(config.codex.home, ['auth.json', 'config.toml']);
    const stateDir = path.join(config.stateDir, 'clone-supervisor');
    return new CloneSupervisor({
      hub: { base_url: config.hub.baseUrl, token_env: config.hub.tokenEnv, credential_env: config.hub.credentialEnv },
      source_receiver_instance_id: instanceId,
      state_dir: stateDir,
      launch: {
        command: process.execPath,
        args: [fileURLToPath(new URL('../src/connector-cli.mjs', import.meta.url)), '--config', '{config}'],
        config_template: config.configFile,
        copy_home_from: config.codex.home,
        copy_home_files: copyHomeFiles,
        passthrough_env: ['HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'NO_PROXY',
          'http_proxy', 'https_proxy', 'all_proxy', 'no_proxy', 'NODE_USE_ENV_PROXY',
          'HARNESSHUB_MEMORY_STATE_DIR', 'XDG_STATE_HOME', 'LOCALAPPDATA',
          ...(config.customEnv?.names ?? [])],
        ready_timeout_ms: 120_000,
      },
    }, {
      sourceToken: config.hub.token,
      cloneCache: new CodexCloneCache(stateDir, config.codex.windows ? config.privateHome : null),
    });
  },
  describe: async config => ({
    harness: { name: 'Codex', version: await harnessVersion(config.codex.executable) },
    receiver: { name: 'codex-app-server', version: JSON.parse(await readFile(new URL('../package.json', import.meta.url), 'utf8')).version },
  }),
});

const withCodex = config => ({ ...config, harness: config.harness ?? CODEX_HARNESS });

function reportModelUsage(instance) {
  if (instance.harness.kind !== 'codex') return;
  // The shared connector records usage but only schedules mid-turn reports for
  // item events. Codex publishes a usage snapshot after each model response.
  // Register after the shared listener so every report sees the new snapshot.
  instance.runtime.on('usage', ({ threadId }) => {
    // Context and cache counters also change on Hubs without speed checkpoints.
    if (!instance.runtimeReports) return;
    const route = [...instance.routes.values()].find(item => item.threadId === threadId);
    if (route && instance.current(route))
      void instance.report(route).catch(error => instance.handleFailure(error));
  });
}

export class Connector extends SharedConnector {
  constructor(args) {
    super({ ...args, config: withCodex(args.config) });
    reportModelUsage(this);
  }
}

export async function createConnector(args) {
  const instance = await createSharedConnector({ ...args, config: withCodex(args.config) });
  reportModelUsage(instance);
  return instance;
}
