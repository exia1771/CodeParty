#!/usr/bin/env node
import { CloneSupervisor } from './clone-supervisor.mjs';

const index = process.argv.indexOf('--config');
const file = index >= 0 ? process.argv[index + 1] : null;
if (!file) {
  process.stderr.write('usage: clone-supervisor.mjs --config <clone-supervisor.json>\n');
  process.exit(2);
}

const supervisor = await CloneSupervisor.fromFile(file).catch(error => {
  process.stderr.write(`${JSON.stringify({ event: 'config-failed', code: error?.code ?? 'CONFIG_INVALID' })}\n`);
  process.exit(2);
});

for (const signal of ['SIGTERM', 'SIGINT']) {
  process.on(signal, () => { void supervisor.stop(); });
}

try {
  await supervisor.start();
} catch (error) {
  process.stderr.write(`${JSON.stringify({
    event: 'supervisor-failed',
    code: error?.code ?? 'UNKNOWN',
    message: String(error?.message ?? error),
  })}\n`);
  process.exitCode = 1;
}
