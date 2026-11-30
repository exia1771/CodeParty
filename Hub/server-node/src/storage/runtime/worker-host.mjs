import https from 'node:https';
import { TENANT_PROTOCOL } from '../../contracts/constants.mjs';
import {
  normalizeGuidD,
  readOrCreateDesktopToken,
  sha256Hex,
  timingSafeHashMatch,
  tryReadTenantToken,
} from '../../tenant/data-directory.mjs';
import { acquireInstanceLock } from '../../tenant/instance-lock.mjs';
import { watchParentStdinLifetime } from '../../tenant/tenant-workers.mjs';
import {
  takeWorkerCertificateFromEnv,
  takeWorkerKeyFromEnv,
} from '../../tenant/worker-transport.mjs';
import { WorkerStorageRuntime } from './worker-storage-runtime.mjs';

function readArgValue(argv, flag) {
  const index = argv.indexOf(flag);
  return index >= 0 && index + 1 < argv.length ? argv[index + 1] : null;
}

/**
 * Boot a real tenant worker host wired to `WorkerStorageRuntime`, private credentials,
 * OS `server-instance.lock`, pinned loopback HTTPS health/readiness endpoints, and clean
 * stdin-EOF / SIGTERM / lock-loss shutdown.
 *
 * Intentionally mounts ONLY `/health/live` and `/health/ready` (plus an optional caller-supplied
 * `onRequest` hook for future route slices or test instrumentation); no Hub business HTTP routes
 * are attached in this slice.
 *
 * @param {{
 *   argv?: string[],
 *   env?: Record<string, string | undefined>,
 *   extraStorageOptions?: Record<string, unknown>,
 *   onRequest?: (req: import('node:http').IncomingMessage, res: import('node:http').ServerResponse, ctx: {
 *     tenantId: string,
 *     clientId: string,
 *     dataDir: string,
 *     storage: WorkerStorageRuntime,
 *     instanceLock: Awaited<ReturnType<typeof acquireInstanceLock>>,
 *   }) => boolean | Promise<boolean>,
 *   exitOnShutdown?: boolean,
 *   watchStdin?: boolean,
 * }} [options]
 */
export async function startStorageWorkerHost(options = {}) {
  const argv = options.argv ?? process.argv.slice(2);
  const env = options.env ?? process.env;
  const exitOnShutdown = options.exitOnShutdown ?? true;
  const watchStdin = options.watchStdin ?? true;

  const tenantId = normalizeGuidD(readArgValue(argv, '--tenant-id'));
  const clientId = normalizeGuidD(readArgValue(argv, '--client-id'));
  const urlStr = readArgValue(argv, '--urls');
  const dataDir = readArgValue(argv, '--data-dir');
  const tokenFile = readArgValue(argv, '--desktop-token-file');

  if (!tenantId || !clientId || !urlStr || !dataDir || !tokenFile) {
    throw new Error('Missing required tenant worker arguments (--tenant-id, --client-id, --urls, --data-dir, --desktop-token-file).');
  }

  const uri = new URL(urlStr);
  if (uri.protocol !== 'https:' || uri.hostname !== '127.0.0.1') {
    throw new Error('Tenant worker requires a loopback https://127.0.0.1 listener URL.');
  }

  const workerKey = takeWorkerKeyFromEnv(env);
  const workerKeyHash = sha256Hex(workerKey);
  const { certPem, keyPem } = takeWorkerCertificateFromEnv(env);

  // Enforce private credential boundary (fails closed with WINDOWS_ACL_UNSUPPORTED on Windows without ACL backend).
  const token = readOrCreateDesktopToken(tokenFile);
  if (tryReadTenantToken(token, TENANT_PROTOCOL.desktopPrefix) !== tenantId) {
    throw new Error('The tenant worker credential file does not match its tenant identity.');
  }

  let shuttingDown = false;
  let server = null;
  let storage = null;
  let unwatchStdin = null;
  let shutdownPromise = null;
  let shutdown = null;

  const instanceLock = await acquireInstanceLock(dataDir, {
    role: 'tenant-worker',
    tenantId,
    onLost: () => {
      if (shutdown) {
        void shutdown(1, 'lock_lost');
      }
    },
  });

  try {
    storage = new WorkerStorageRuntime({
      dataDir,
      tenantId,
      instanceLock,
      acquireLock: false,
      ...(options.extraStorageOptions ?? {}),
    });

    server = new https.Server({ key: keyPem, cert: certPem }, async (req, res) => {
      res.on('finish', () => {
        if (shuttingDown) {
          server?.closeIdleConnections?.();
        }
      });

      const provided = req.headers[TENANT_PROTOCOL.workerHeader.toLowerCase()];
      if (typeof provided !== 'string' || !timingSafeHashMatch(provided, workerKeyHash)) {
        res.writeHead(401, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ error: 'unauthorized' }));
        return;
      }

      const urlPath = (req.url ?? '/').split('?', 1)[0];

      if (req.method === 'GET' && urlPath === '/health/live') {
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ status: 'alive', tenant_id: tenantId }));
        return;
      }

      if (req.method === 'GET' && urlPath === '/health/ready') {
        if (shuttingDown) {
          res.writeHead(503, { 'Content-Type': 'application/json' });
          res.end(JSON.stringify({ status: 'not_ready', reason: 'shutting_down', tenant_id: tenantId }));
          return;
        }

        const readiness = await storage.getReadiness({ probe: true });
        if (!readiness.ready || !instanceLock.isHeld()) {
          res.writeHead(503, { 'Content-Type': 'application/json' });
          res.end(JSON.stringify({
            status: 'not_ready',
            reason: readiness.reason ?? 'storage_unavailable',
            code: readiness.code ?? null,
            tenant_id: tenantId,
            lock_held: instanceLock.isHeld(),
          }));
          return;
        }

        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({
          status: 'ready',
          database: 'ready',
          contract_version: readiness.contract_version,
          mode: 'tenant_worker',
          tenant_id: tenantId,
          client_id: clientId,
          hub_instance_id: readiness.hub_instance_id,
          pid: process.pid,
          holder_pid: instanceLock.holderPid,
          lock_held: true,
        }));
        return;
      }

      if (typeof options.onRequest === 'function') {
        const handled = await options.onRequest(req, res, {
          tenantId,
          clientId,
          dataDir,
          storage,
          instanceLock,
        });
        if (handled) return;
      }

      res.writeHead(404, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify({ error: 'not_found' }));
    });

    shutdown = (exitCode = 0, reason = 'normal') => {
      if (shutdownPromise) return shutdownPromise;
      shuttingDown = true;
      shutdownPromise = (async () => {
        if (unwatchStdin) {
          unwatchStdin();
          unwatchStdin = null;
        }

        const serverClosed = server
          ? new Promise((resolve) => server.close(() => resolve()))
          : Promise.resolve();
        server?.closeIdleConnections?.();

        try {
          if (storage) {
            await storage.close({ forceAbort: reason === 'lock_lost' });
          }
        } catch {
          // Storage close/drain errors still require lock release attempt below.
        }

        // Allow active responses (e.g., 409 INSTANCE_LOCK_LOST) to flush briefly, then tear down
        // any lingering keep-alive client sockets so worker exit cannot hang waiting on agents.
        if (server) {
          server.closeIdleConnections?.();
          await Promise.race([
            serverClosed,
            new Promise((resolve) => setTimeout(resolve, reason === 'lock_lost' ? 200 : 1000)),
          ]);
          server.closeAllConnections?.();
          await serverClosed.catch(() => {});
        }

        try {
          await instanceLock.release();
        } catch (err) {
          if (reason !== 'lock_lost') {
            process.stderr.write(`lock release error: ${err?.code ?? err?.message}\n`);
            if (exitOnShutdown) process.exit(2);
            return;
          }
        }

        if (exitOnShutdown) {
          process.exit(exitCode);
        }
      })();
      return shutdownPromise;
    };

    if (watchStdin) {
      unwatchStdin = watchParentStdinLifetime({
        onParentClosed: () => {
          void shutdown(0, 'stdin_eof');
        },
      });
    }

    const onSigterm = () => {
      void shutdown(0, 'sigterm');
    };
    process.once('SIGTERM', onSigterm);

    await new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(Number(uri.port), '127.0.0.1', resolve);
    });

    // Initialize tenant database before `/health/ready` reports ready.
    await storage.start();

    return {
      tenantId,
      clientId,
      dataDir,
      address: urlStr,
      storage,
      instanceLock,
      server,
      shutdown,
    };
  } catch (error) {
    if (storage) {
      await storage.close({ forceAbort: true }).catch(() => {});
    }
    await instanceLock.release().catch(() => {});
    if (server) {
      await new Promise((resolve) => server.close(() => resolve())).catch(() => {});
    }
    throw error;
  }
}
