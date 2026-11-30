import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { startTenantGateway } from '../../src/gateway/index.mjs';

function readArg(flag) {
  const idx = process.argv.indexOf(flag);
  return idx >= 0 && idx + 1 < process.argv.length ? process.argv[idx + 1] : null;
}

const dataDirectory = readArg('--data-dir');
const serverUrl = readArg('--urls') ?? 'http://127.0.0.1:0';
const workerEntryPath = fileURLToPath(new URL('./synthetic-gateway-worker.mjs', import.meta.url));

if (!dataDirectory) {
  process.stderr.write('--data-dir is required.\n');
  process.exit(2);
}

async function main() {
  const gateway = await startTenantGateway({
    dataDirectory: path.resolve(dataDirectory),
    serverUrl,
    workerEntryPath,
    onStopError: (err) => {
      process.stderr.write(`gateway stop error: ${err?.code ?? err?.message}\n`);
      process.exitCode = 1;
    },
  });

  process.stdout.write(`${JSON.stringify({ url: gateway.url, port: gateway.port, pid: process.pid })}\n`);

  // Keep event loop alive until host stopSignal closes HTTP listener and releases root lock.
  const keepAlive = setInterval(() => {
    if (gateway.isStopped()) {
      clearInterval(keepAlive);
    }
  }, 50);
}

main().catch((err) => {
  process.stderr.write(`gateway runner error: ${err?.code ?? err?.message}\n`);
  process.exit(1);
});
