import fs from 'node:fs';
import https from 'node:https';
import path from 'node:path';
import { TENANT_PROTOCOL } from '../../contracts/constants.mjs';
import {
  TenantRuntimeError,
  normalizeGuidD,
  sha256Hex,
  timingSafeHashMatch,
  tryReadTenantToken,
  validatePrivateFilePermissions,
} from '../../tenant/data-directory.mjs';
import { acquireInstanceLock } from '../../tenant/instance-lock.mjs';
import { watchParentStdinLifetime } from '../../tenant/tenant-workers.mjs';
import {
  takeWorkerCertificateFromEnv,
  takeWorkerKeyFromEnv,
} from '../../tenant/worker-transport.mjs';
import { assertNoSymlinkAncestors } from './paths.mjs';
import { WorkerStorageRuntime } from './worker-storage-runtime.mjs';

const MAX_TOKEN_FILE_BYTES = 260;
const ALLOWED_EXTRA_STORAGE_OPTION_KEYS = Object.freeze([
  'databaseFileName',
  'backupBeforeUpgrade',
  'backupPath',
  'alwaysBackup',
  'rollbackOnFailure',
  'targetMigrationId',
  'productVersion',
  'verifyForeignKeys',
  'busyTimeoutMs',
  'drainTimeoutMs',
  'checkpointOnClose',
  'now',
  'openDatabase',
]);
const FORBIDDEN_WORKER_OVERRIDE_KEYS = Object.freeze([
  'dataDir',
  'tenantId',
  'instanceLock',
  'acquireLock',
  'lockOptions',
  'registry',
  'platform',
  'securityBackend',
  'windowsBackendAvailable',
  'windowsOptions',
]);

function readArgValue(argv, flag) {
  const index = argv.indexOf(flag);
  return index >= 0 && index + 1 < argv.length ? argv[index + 1] : null;
}

/**
 * Enforce C# `Program.cs` worker credential precondition: an enrolled tenant worker MUST hold
 * an already-existing, protected, matching `hht.<tenantId:N>.<hex64>` token file and MUST NOT
 * create new credentials or initialize storage when missing/mismatched.
 */
function readExistingVerifiedTenantToken(tokenFile, expectedTenantId) {
  const resolvedTokenFile = path.resolve(tokenFile);
  assertNoSymlinkAncestors(resolvedTokenFile, 'file');

  if (!fs.existsSync(resolvedTokenFile)) {
    throw new TenantRuntimeError(401, 'DESKTOP_UNAUTHORIZED', 'The tenant credential file is missing.');
  }

  const stat = fs.lstatSync(resolvedTokenFile);
  if (stat.isSymbolicLink() || !stat.isFile() || stat.size > MAX_TOKEN_FILE_BYTES) {
    throw new TenantRuntimeError(401, 'DESKTOP_UNAUTHORIZED', 'The tenant credential file is invalid.');
  }

  validatePrivateFilePermissions(resolvedTokenFile);

  const existing = fs.readFileSync(resolvedTokenFile, 'utf8').trim();
  if (existing.length < 64 || existing.length > 256 || /\s/.test(existing)) {
    throw new TenantRuntimeError(401, 'DESKTOP_UNAUTHORIZED', 'The tenant credential file format is invalid.');
  }
  if (tryReadTenantToken(existing, TENANT_PROTOCOL.desktopPrefix) !== expectedTenantId) {
    throw new TenantRuntimeError(401, 'DESKTOP_UNAUTHORIZED', 'The worker credential does not match its tenant identity.');
  }
  return existing;
}

function sanitizeExtraStorageOptions(extraOptions) {
  if (extraOptions === undefined || extraOptions === null) {
    return {};
  }
  if (typeof extraOptions !== 'object' || Array.isArray(extraOptions)) {
    throw new TenantRuntimeError(422, 'VALIDATION_ERROR', 'extraStorageOptions must be a plain object.');
  }

  for (const key of FORBIDDEN_WORKER_OVERRIDE_KEYS) {
    if (Object.hasOwn(extraOptions, key) && extraOptions[key] !== undefined) {
      throw new TenantRuntimeError(
        422,
        'VALIDATION_ERROR',
        `extraStorageOptions cannot override bound worker property "${key}".`,
      );
    }
  }

  const safe = {};
  for (const key of ALLOWED_EXTRA_STORAGE_OPTION_KEYS) {
    if (Object.hasOwn(extraOptions, key) && extraOptions[key] !== undefined) {
      safe[key] = extraOptions[key];
    }
  }
  return safe;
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

  const resolvedDataDir = path.resolve(dataDir);
  assertNoSymlinkAncestors(resolvedDataDir, 'directory');

  // Verify pre-existing private credential BEFORE acquiring OS lock or initializing storage.
  // Fails closed on missing/mismatched credentials or unsupported Windows ACL without touching disk.
  readExistingVerifiedTenantToken(tokenFile, tenantId);
  const safeExtraStorageOptions = sanitizeExtraStorageOptions(options.extraStorageOptions);

  let shuttingDown = false;
  let server = null;
  let storage = null;
  let unwatchStdin = null;
  let shutdownPromise = null;
  let shutdown = null;

  const instanceLock = await acquireInstanceLock(resolvedDataDir, {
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
      ...safeExtraStorageOptions,
      dataDir: resolvedDataDir,
      tenantId,
      instanceLock,
      acquireLock: false,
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
          dataDir: resolvedDataDir,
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

        let storageCloseError = null;
        try {
          if (storage) {
            await storage.close({ forceAbort: reason === 'lock_lost' });
          }
        } catch (err) {
          storageCloseError = err;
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

        let lockReleaseError = null;
        try {
          await instanceLock.release();
        } catch (err) {
          lockReleaseError = err;
        }

        if (reason === 'lock_lost') {
          if (lockReleaseError && lockReleaseError.code !== 'INSTANCE_LOCK_LOST') {
            process.stderr.write(`lock release error: ${lockReleaseError?.code ?? lockReleaseError?.message}\n`);
            if (exitOnShutdown) process.exit(2);
            throw lockReleaseError;
          }
          if (exitOnShutdown) process.exit(exitCode);
          return;
        }

        // Normal shutdown paths must never swallow storage close or lock release failures.
        const failure = storageCloseError && lockReleaseError && storageCloseError !== lockReleaseError
          ? new AggregateError([storageCloseError, lockReleaseError], lockReleaseError.message)
          : (lockReleaseError ?? storageCloseError);
        if (failure) {
          process.stderr.write(`worker shutdown error: ${failure?.code ?? failure?.message}\n`);
          if (exitOnShutdown) process.exit(2);
          throw failure;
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
      dataDir: resolvedDataDir,
      address: urlStr,
      storage,
      instanceLock,
      server,
      shutdown,
    };
  } catch (error) {
    if (shutdownPromise) {
      await shutdownPromise;
      if (exitOnShutdown) {
        return null;
      }
      throw error;
    }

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
