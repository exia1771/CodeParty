#!/usr/bin/env node
// dsh-acp-connector — long-running bridge between HarnessHub and one local DSH
// ACP profile. Configuration never carries secrets: it only names environment
// variables. With a receiver credential instead of an access token it first
// announces itself until it is added as a friend (discovery mode).
import process from 'node:process';
import { loadConfig } from './config.mjs';
import { createLogger } from './log.mjs';
import { createConnector } from './connector.mjs';
import { DiscoveryReceiver } from './discovery.mjs';

function usage() {
  process.stderr.write([
    'Usage: dsh-acp-connector --config <file> [--log-level info|debug]',
    '',
    'Secrets come from the environment only: hub.token_env (access token) or, without one,',
    'hub.credential_env (receiver credential, discovery mode), and dsh.api_key_env (model key).',
    '',
  ].join('\n'));
}

function parseArgs(argv) {
  const options = { config: null, logLevel: 'info', cloneSourceConfig: null };
  for (let index = 0; index < argv.length; index += 1) {
    const arg = argv[index];
    if (arg === '--config') options.config = argv[++index];
    else if (arg === '--clone-source-config' && process.env.HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID)
      options.cloneSourceConfig = argv[++index];
    else if (arg === '--log-level') options.logLevel = argv[++index];
    else if (arg === '--help' || arg === '-h') {
      usage();
      process.exit(0);
    } else throw new Error(`Unknown argument ${arg}.`);
  }
  return options;
}

// Exit codes a supervisor (scripts/service.sh at the repository root) can act on: 1 = transient (Hub not up
// yet, network; retry), 3 = the credential needs the user (same as a token revoked at runtime),
// 4 = another instance owns the data directory, 5 = the configuration, Hub or Harness cannot work
// as is.
// A followed DSH setup that cannot be read needs the user (fix it or stop following), not a retry loop.
const PERMANENT = new Set(['CONFIG_INVALID', 'PROTOCOL_MISMATCH', 'MCP_HTTP_UNSUPPORTED', 'DISCOVERY_UNSUPPORTED',
  'DSH_NATIVE_COMPATIBILITY_UNCONFIRMED',
  'NATIVE_FOLLOW_UNSUPPORTED', 'NATIVE_FOLLOW_UNREADABLE', 'NATIVE_FOLLOW_CREDENTIALS_INSECURE']);
function startupExitCode(code) {
  if (code === 'AUTH_REQUIRED' || code === 'AUTH_MISSING') return 3;
  if (code === 'INSTANCE_LOCKED') return 4;
  if (PERMANENT.has(code)) return 5;
  return 1;
}

const options = parseArgs(process.argv.slice(2));
if (!options.config) {
  usage();
  process.exit(2);
}
const log = createLogger({ level: options.logLevel });

let connector = null;
let stopping = false;

async function shutdown(signal) {
  if (stopping) return;
  stopping = true;
  log.info('shutdown-requested', { signal });
  try {
    const code = await connector?.stop();
    process.exit(code ?? 0);
  } catch (error) {
    log.error('shutdown-failed', { code: error.code ?? 'UNKNOWN' });
    process.exit(1);
  }
}

process.on('SIGINT', () => void shutdown('SIGINT'));
process.on('SIGTERM', () => void shutdown('SIGTERM'));

try {
  const config = await loadConfig(options.config, process.env, { cloneSourceConfig: options.cloneSourceConfig });
  log.warn('experimental-integration', { integration: 'dsh-acp', feature: 'native-auto-review' });
  if (config.hub.mode === 'token') {
    connector = await createConnector({ config, log });
  } else {
    log.info('discovery-mode', {});
    connector = new DiscoveryReceiver({ config, log });
    // Returns once a signal stopped it; shutdown() exits the process.
    await connector.run();
  }
} catch (error) {
  log.error('startup-failed', { code: error.code ?? 'UNKNOWN', message: error.message });
  process.exit(startupExitCode(error.code));
}
