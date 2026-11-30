import fs from 'node:fs';
import https from 'node:https';
import path from 'node:path';
import {
  acquireInstanceLock,
  normalizeGuidD,
  readOrCreateDesktopToken,
  sha256Hex,
  takeWorkerCertificateFromEnv,
  takeWorkerKeyFromEnv,
  timingSafeHashMatch,
  tryReadTenantToken,
  watchParentStdinLifetime,
} from '../../src/tenant/index.mjs';
import { TENANT_PROTOCOL } from '../../src/contracts/constants.mjs';

function readArg(flag) {
  const idx = process.argv.indexOf(flag);
  return idx >= 0 && idx + 1 < process.argv.length ? process.argv[idx + 1] : null;
}

const mode = readArg('--mode') ?? 'normal';
const delayReadyMs = Number(readArg('--ready-delay-ms') ?? '0');

async function main() {
  const tenantId = normalizeGuidD(readArg('--tenant-id'));
  const clientId = normalizeGuidD(readArg('--client-id'));
  const urlStr = readArg('--urls');
  const dataDir = readArg('--data-dir');
  const tokenFile = readArg('--desktop-token-file');

  if (mode === 'fail-early') {
    process.stderr.write('Simulated early crash before binding listener\n');
    process.exit(17);
  }

  if (!tenantId || !clientId || !urlStr || !dataDir || !tokenFile) {
    throw new Error('Missing required worker arguments.');
  }

  const uri = new URL(urlStr);
  if (uri.protocol !== 'https:' || uri.hostname !== '127.0.0.1') {
    throw new Error('Worker requires loopback HTTPS URL.');
  }

  const workerKey = takeWorkerKeyFromEnv(process.env);
  const workerKeyHash = sha256Hex(workerKey);
  const { certPem, keyPem } = takeWorkerCertificateFromEnv(process.env);

  const forbiddenInherited = [
    'HARNESSHUB_SERVER_URL',
    'HARNESSHUB_DESKTOP_TOKEN_FILE',
    'HARNESSHUB_ALLOWED_HOSTS',
    'HARNESSHUB_DECISION_SECRET_KEY_FILE',
    'HARNESSHUB_KEY_VAULT_SECRET_KEY_FILE',
  ].filter((name) => Object.hasOwn(process.env, name));

  const token = readOrCreateDesktopToken(tokenFile);
  if (tryReadTenantToken(token, 'hht') !== tenantId) {
    throw new Error('Tenant token mismatch.');
  }

  let shuttingDown = false;
  let writable = true;
  let lockLostError = null;
  let server = null;

  const instanceLock = await acquireInstanceLock(dataDir, {
    role: 'tenant-worker',
    tenantId,
    onLost: (err) => {
      // Unexpected lock loss must immediately block writes and stop this worker runtime.
      writable = false;
      lockLostError = err;
      void shutdown(1, 'lock_lost');
    },
  });

  if (mode === 'emit-diag') {
    process.stdout.write('PLAIN_SECRET_TOKEN=must_never_leak_to_gateway\n');
    process.stdout.write(`HARNESSHUB_DIAG/v1 ${'x'.repeat(4200)}\n`);
    process.stdout.write(
      `HARNESSHUB_DIAG/v1 ${JSON.stringify({
        kind: 'request',
        request_id: 'req-synth-1',
        method: 'GET',
        route: '/health/ready',
        status: 200,
        elapsed_ms: 1.5,
        open_ms: 0.2,
        begin_ms: 0.1,
        save_ms: 0,
        commit_ms: 0,
        busy: 0,
        locked: 0,
        stream: false,
        aborted: false,
      })}\n`,
    );
    process.stderr.write('UNALLOWLISTED_STDERR_NOISE\n');
  }

  if (mode === 'ignore-sigterm') {
    process.on('SIGTERM', () => {
      // Intentionally ignore SIGTERM to verify SIGTERM->SIGKILL escalation.
    });
  }

  server = new https.Server({ key: keyPem, cert: certPem }, (req, res) => {
    const provided = req.headers[TENANT_PROTOCOL.workerHeader.toLowerCase()];
    if (typeof provided !== 'string' || !timingSafeHashMatch(provided, workerKeyHash)) {
      res.writeHead(401, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'unauthorized' }));
      return;
    }

    if (req.url === '/probe-write') {
      try {
        if (!writable || shuttingDown) {
          throw lockLostError ?? new Error('Worker is shutting down.');
        }
        instanceLock.assertHeld();
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ wrote: true, holder_pid: instanceLock.holderPid }));
      } catch (err) {
        res.writeHead(409, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ wrote: false, code: err?.code ?? 'INSTANCE_LOCK_LOST', error: err?.message ?? 'lost' }));
      }
      return;
    }

    if (req.url === '/health/ready') {
      if (mode === 'slow-hang') {
        res.writeHead(503, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ status: 'starting' }));
        return;
      }

      if (!writable || !instanceLock.isHeld()) {
        res.writeHead(503, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ status: 'lock_lost', code: lockLostError?.code ?? 'INSTANCE_LOCK_LOST' }));
        return;
      }

      const reportedTenant = mode === 'wrong-tenant'
        ? '99999999-9999-4999-8999-999999999999'
        : tenantId;

      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({
        status: 'ready',
        mode: 'tenant_worker',
        tenant_id: reportedTenant,
        client_id: clientId,
        pid: process.pid,
        holder_pid: instanceLock.holderPid,
        forbidden_inherited: forbiddenInherited,
        worker_env_scrubbed:
          !Object.hasOwn(process.env, TENANT_PROTOCOL.workerKeyEnv) &&
          !Object.hasOwn(process.env, TENANT_PROTOCOL.workerCertificateEnv),
        lock_held: instanceLock.isHeld(),
        lock_path: instanceLock.lockPath,
      }));
      return;
    }

    res.writeHead(404, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ error: 'not_found' }));
  });

  if (delayReadyMs > 0) {
    await new Promise((resolve) => setTimeout(resolve, delayReadyMs));
  }

  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(Number(uri.port), '127.0.0.1', resolve);
  });

  async function shutdown(exitCode = 0, reason = 'normal') {
    if (shuttingDown) return;
    shuttingDown = true;
    writable = false;
    try {
      if (server) {
        await new Promise((resolve) => server.close(() => resolve()));
      }
    } catch {
      // Ignore server close race.
    }
    try {
      await instanceLock.release();
    } catch (err) {
      if (reason !== 'lock_lost') {
        process.stderr.write(`lock release error: ${err?.code ?? err?.message}\n`);
        process.exit(2);
      }
    }
    process.exit(exitCode);
  }

  if (mode !== 'ignore-sigterm') {
    watchParentStdinLifetime({
      onParentClosed: () => {
        void shutdown(0, 'stdin_eof');
      },
    });
    process.on('SIGTERM', () => {
      void shutdown(0, 'sigterm');
    });
  } else {
    process.stdin.resume();
  }

  const markerFile = readArg('--pid-marker-file');
  if (markerFile) {
    fs.writeFileSync(path.resolve(markerFile), String(process.pid), 'utf8');
  }
}

main().catch((err) => {
  process.stderr.write(`worker startup error: ${err?.message ?? err}\n`);
  process.exit(1);
});
