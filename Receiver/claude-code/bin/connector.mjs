#!/usr/bin/env node
import process from 'node:process';
import { loadConfig } from '../src/config.mjs';
import { createLogger } from '../../dsh-acp/src/log.mjs';
import { createConnector } from '../../codex-app-server/src/connector.mjs';
import { DiscoveryReceiver } from '../../codex-app-server/src/discovery.mjs';

function usage() {
  process.stderr.write('Usage: claude-code-connector --config <file> [--log-level info|debug]\nHub credentials come from environment references. Sign in the dedicated CLAUDE_CONFIG_DIR separately (bin/service.sh claude-code login).\n');
}
function parseArgs(argv) {
  const options = { config: null, logLevel: 'info' };
  for (let index = 0; index < argv.length; index++) {
    const arg = argv[index];
    if (arg === '--help' || arg === '-h') return { help: true };
    if (arg === '--config' && argv[index + 1] && !argv[index + 1].startsWith('--')) options.config = argv[++index];
    else if (arg === '--log-level' && ['info', 'debug'].includes(argv[index + 1])) options.logLevel = argv[++index];
    else throw Object.assign(new Error('Invalid arguments.'), { code: 'CONFIG_INVALID' });
  }
  return options;
}
const PERMANENT = new Set(['CONFIG_INVALID', 'PROTOCOL_MISMATCH', 'CLAUDE_UNSUPPORTED', 'DISCOVERY_UNSUPPORTED', 'HUB_INCOMPATIBLE', 'CONTRACT_VERSION_MISSING']);
// DISCOVERY_CONFLICT: the Hub binds this machine to an access token it no longer has.
const AUTH = new Set(['AUTH_REQUIRED', 'AUTH_MISSING', 'CLAUDE_AUTH_REQUIRED', 'DISCOVERY_CONFLICT']);
const LOG_CODES = new Set([...PERMANENT, ...AUTH, 'INSTANCE_LOCKED', 'NETWORK', 'HTTP_ERROR', 'VALIDATION_ERROR', 'PROCESS_EXIT', 'TIMEOUT', 'ENOENT', 'EACCES', 'EPERM']);
const safeCode = code => LOG_CODES.has(code) ? code : 'UNKNOWN';
function startupExitCode(error) {
  if (AUTH.has(error.code) || error.status === 401) return 3;
  if (error.code === 'INSTANCE_LOCKED') return 4;
  return PERMANENT.has(error.code) ? 5 : 1;
}

let log = createLogger();
let connector = null, starting = null, stopping = false, shutdownPromise = null;
async function shutdown(signal) {
  if (shutdownPromise) return shutdownPromise;
  stopping = true;
  log.info('shutdown-requested', { signal });
  shutdownPromise = (async () => {
    try {
      if (starting) connector = await starting.catch(() => null);
      const code = await connector?.stop();
      process.exitCode = code ?? 0;
    } catch (error) {
      log.error('shutdown-failed', { code: safeCode(error.code) });
      process.exitCode = 1;
    }
  })();
  return shutdownPromise;
}
process.on('SIGINT', () => void shutdown('SIGINT'));
process.on('SIGTERM', () => void shutdown('SIGTERM'));

try {
  const options = parseArgs(process.argv.slice(2));
  log = createLogger({ level: options.logLevel });
  if (options.help) usage();
  else if (!options.config) { usage(); process.exitCode = 2; }
  else {
    const config = await loadConfig(options.config);
    // Not yet accepted end to end with a real model and the WPF desktop; say so on every start.
    log.warn('experimental-integration', { integration: 'claude-code', bundled_binary: config.claude.executable === null });
    if (!stopping) {
      if (config.hub.mode === 'token') {
        starting = createConnector({ config, log });
        try { connector = await starting; } finally { starting = null; }
        // A signal may have arrived between configuration loading and startup.
        if (stopping) await connector.stop();
      } else {
        log.info('discovery-mode', {});
        connector = new DiscoveryReceiver({ config, log });
        await connector.run();
      }
    }
  }
} catch (error) {
  // The auth code, not a guess from text: CLAUDE_AUTH_REQUIRED is what the management page shows as "登录".
  if (error.code === 'CLAUDE_AUTH_REQUIRED') log.error('CLAUDE_AUTH_REQUIRED', {});
  log.error('startup-failed', { code: safeCode(error.code) });
  process.exitCode = startupExitCode(error);
}
