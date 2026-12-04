#!/usr/bin/env node
// minimax-code-connector — HarnessHub ACP bridge for MiniMax Code (`mcode acp`).
import process from 'node:process';
import { createConnector } from '../../common/connector.mjs';
import { DiscoveryReceiver } from '../../common/discovery.mjs';
import { createLogger } from '../../common/log.mjs';
import { collectSecretValues, secretRedactor } from '../../common/secret-redaction.mjs';
import { loadConfig } from './config.mjs';
import { MINIMAX_HARNESS } from './harness.mjs';

function usage() {
  process.stderr.write([
    'Usage: minimax-code-connector --config <file> [--log-level info|debug]',
    '',
    'Secrets stay out of config.json: hub.token_env / hub.credential_env and',
    'minimax.api_key_env (or isolated `mcode login` OAuth inside minimax.home).',
    '',
  ].join('\n'));
}

function parseArgs(argv) {
  const options = { config: null, logLevel: 'info', cloneSourceConfig: null };
  for (let index = 0; index < argv.length; index += 1) {
    const arg = argv[index];
    if (arg === '--config') options.config = argv[++index];
    else if (arg === '--clone-source-config' && process.env.HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID) {
      options.cloneSourceConfig = argv[++index];
    } else if (arg === '--log-level') options.logLevel = argv[++index];
    else if (arg === '--help' || arg === '-h') {
      usage();
      process.exit(0);
    } else {
      throw Object.assign(new Error(`Unknown argument: ${arg}`), { code: 'CONFIG_INVALID' });
    }
  }
  return options;
}

const PERMANENT = new Set([
  'CONFIG_INVALID',
  'PROTOCOL_MISMATCH',
  'MCP_HTTP_UNSUPPORTED',
  'DISCOVERY_UNSUPPORTED',
  'ACP_UNSUPPORTED',
  'MINIMAX_HOME_UNSAFE',
  'HOME_HARDLINK_UNSUPPORTED',
]);

function startupExitCode(code) {
  if (code === 'AUTH_REQUIRED' || code === 'AUTH_MISSING' || code === 'MINIMAX_AUTH_REQUIRED') return 3;
  if (code === 'INSTANCE_LOCKED') return 4;
  if (PERMANENT.has(code)) return 5;
  return 1;
}

const log = createLogger({ level: process.argv.includes('--log-level') ? 'info' : 'info' });
let active = null;
let stopping = false;

function redactErrorText(error) {
  const redactor = secretRedactor(collectSecretValues({ envs: [process.env] }));
  return redactor(String(error?.message ?? 'Operation failed'));
}

async function shutdown(signal) {
  if (stopping) return;
  stopping = true;
  log.info('shutdown-requested', { signal });
  try {
    const code = await active?.stop();
    process.exit(code ?? 0);
  } catch (error) {
    log.error('shutdown-failed', { code: error.code ?? 'UNKNOWN', message: redactErrorText(error) });
    process.exit(1);
  }
}

process.on('SIGINT', () => void shutdown('SIGINT'));
process.on('SIGTERM', () => void shutdown('SIGTERM'));

try {
  const options = parseArgs(process.argv.slice(2));
  if (!options.config) {
    usage();
    process.exit(2);
  }
  const activeLog = createLogger({ level: options.logLevel });
  const config = await loadConfig(options.config, process.env, { cloneSourceConfig: options.cloneSourceConfig });
  activeLog.warn('experimental-integration', { integration: 'minimax-code', pinned: '@minimax-ai/code@0.8.2' });
  const harnessConfig = { ...config, harness: MINIMAX_HARNESS };
  if (config.hub.mode === 'token') {
    active = await createConnector({
      config: harnessConfig,
      log: activeLog,
      onAuthFailed: () => process.exit(3),
    });
  } else {
    activeLog.info('discovery-mode', {});
    active = new DiscoveryReceiver({ config: harnessConfig, log: activeLog });
    await active.run();
  }
} catch (error) {
  log.error('startup-failed', { code: error.code ?? 'UNKNOWN', message: redactErrorText(error) });
  process.exit(startupExitCode(error.code));
}
