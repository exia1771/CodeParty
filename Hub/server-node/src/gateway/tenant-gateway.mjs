import crypto from 'node:crypto';
import http from 'node:http';
import https from 'node:https';
import { requireStrictObject, strictParseJson } from '../contracts/json.mjs';
import {
  TenantRegistry,
  TenantRuntimeError,
  TenantWorkers,
  acquireInstanceLock,
  createServerStopSignal,
  ensurePrivateDirectory,
  normalizeGuidD,
  readOrCreateDesktopToken,
} from '../tenant/index.mjs';
import { writeGatewayError, writeGatewayJson } from './errors.mjs';
import {
  ENROLLMENT_BODY_LIMIT_BYTES,
  GATEWAY_BODY_LIMIT_BYTES,
  buildPublicMeta,
  normalizeGatewayConfig,
  parseBearerToken,
  parseRelativeRequestUrl,
  readBoundedBody,
  requireDesktopClientId,
  requireDesktopVersion,
  validateContentLengthHeader,
  validateHostAndOrigin,
} from './http-guards.mjs';
import { proxyToWorker } from './worker-proxy.mjs';

const ENROLLMENT_ALLOWED_KEYS = new Set(['client_id', 'client_name', 'enrollment_key']);

function pathMatchesSegment(pathname, prefix) {
  return pathname === prefix || pathname.startsWith(`${prefix}/`);
}

function rejectUpgrade(socket, statusCode, statusText) {
  if (socket.destroyed) return;
  try {
    socket.end(
      `HTTP/1.1 ${statusCode} ${statusText}\r\n`
      + 'Connection: close\r\n'
      + 'Cache-Control: no-store\r\n'
      + 'Content-Length: 0\r\n\r\n',
    );
  } catch {
    socket.destroy();
  }
}

function createHostStopSignal(rawStopSignal, defaultDataDir, defaultWindowsOptions, onStop, onError) {
  if (rawStopSignal === false) {
    return null;
  }
  const signalOpts = rawStopSignal && typeof rawStopSignal === 'object' ? rawStopSignal : {};
  if (signalOpts.enabled === false) {
    return null;
  }
  const targetDir = signalOpts.dataDirectory ?? defaultDataDir;
  return createServerStopSignal(targetDir, {
    platform: signalOpts.platform,
    watchPosixSignals: signalOpts.watchPosixSignals,
    processObj: signalOpts.processObj,
    windowsOptions: signalOpts.windowsOptions ?? defaultWindowsOptions,
    onError: (err) => {
      signalOpts.onError?.(err);
      onError?.(err);
    },
    onStop,
  });
}

/**
 * Boot and bind a multi-tenant Node.js root gateway matching `TenantGateway.cs` and root host
 * composition in `Program.cs`:
 * - Private root state directory + exclusive OS `server-instance.lock` + protected `desktop-access-token`
 * - Never opens or modifies legacy `<dataDir>/harnesshub.db` or tenant SQLite databases directly
 * - Health probes, unauthenticated `/api/v1/meta`, `/desktop/v1/tenants/bootstrap`,
 *   `/desktop/v1/tenants/enroll`
 * - Desktop route authentication + lazy per-tenant worker hosting + pinned HTTPS forwarding +
 *   `/desktop/v1/connection` `tenant_id` verification
 * - Explicit `501 NOT_IMPLEMENTED` / `401 UNAUTHENTICATED` on deferred `/updates/*`, `/api/v1/*`,
 *   `/mcp*`, and WebSocket upgrade routes (never fakes capability or spawns workers prematurely)
 * - Host-owned `stopSignal` + lock-loss + explicit `stop()` lifecycle: rejects new writes once stopping,
 *   drains in-flight enrollments, confirms worker + listener + signal teardown before releasing held root
 *   OS lock, and retains retryable non-stopped state on cleanup failures
 *
 * @param {Record<string, unknown>} options
 */
export async function startTenantGateway(options = {}) {
  const config = normalizeGatewayConfig(options);
  if (typeof options.workerEntryPath !== 'string' || options.workerEntryPath.trim().length === 0) {
    throw new Error('startTenantGateway requires a workerEntryPath script.');
  }

  const securityOptions = Object.freeze({
    platform: options.platform,
    securityBackend: options.securityBackend,
    windowsBackendAvailable: options.windowsBackendAvailable,
    windowsOptions: options.windowsOptions,
  });

  // Fail closed on private data directory before writing tokens or holding locks.
  ensurePrivateDirectory(config.dataDirectory, securityOptions);

  const acquireLockFn = options._acquireInstanceLock ?? acquireInstanceLock;
  const gatewayLock = await acquireLockFn(config.dataDirectory, {
    role: 'gateway',
    timeoutMs: options.gatewayLockTimeoutMs,
  });

  let workers = null;
  let stopSignal = null;
  let server = null;
  let stopPromise = null;
  let stopping = false;
  let stopped = false;
  let workersStopped = false;
  let serverClosed = false;
  let stopSignalStopped = false;
  let lockReleased = false;
  const inFlightEnrollments = new Set();
  const shutdownAbortController = new AbortController();

  const stop = async () => {
    if (stopped) return;
    if (stopPromise) return stopPromise;

    const runStop = async () => {
      if (stopped) return;
      stopping = true;
      shutdownAbortController.abort(new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.'));

      // Converge any already-accepted enrollment writes + responses before tearing down listener/lock.
      if (inFlightEnrollments.size > 0) {
        await Promise.allSettled(Array.from(inFlightEnrollments));
      }

      const errors = [];

      if (!workersStopped) {
        if (!workers) {
          workersStopped = true;
        } else {
          try {
            await workers.stopAll();
            workersStopped = true;
          } catch (err) {
            errors.push(err);
          }
        }
      }

      if (!serverClosed) {
        if (!server) {
          serverClosed = true;
        } else {
          try {
            await closeHttpServerBounded(server);
            serverClosed = true;
          } catch (err) {
            errors.push(err);
          }
        }
      }

      if (!stopSignalStopped) {
        if (!stopSignal) {
          stopSignalStopped = true;
        } else {
          try {
            await stopSignal.stop();
            stopSignalStopped = true;
          } catch (err) {
            errors.push(err);
          }
        }
      }

      // Only release a still-held root lock once workers, HTTP listener, and stop signal are confirmed down;
      // if cleanup failed, keep the root lock held and `stopped=false` so callers can retry safely.
      if (workersStopped && serverClosed && stopSignalStopped && !lockReleased) {
        try {
          await gatewayLock.release();
          lockReleased = true;
        } catch (err) {
          if (err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST') {
            // OS root lock already lost (e.g., holder died externally); report stopped once runtime stopped cleanly.
            lockReleased = !gatewayLock.isHeld();
          } else {
            errors.push(err);
          }
        }
      }

      if (workersStopped && serverClosed && stopSignalStopped && lockReleased && errors.length === 0) {
        stopped = true;
        return;
      }

      if (errors.length === 1) {
        throw errors[0];
      }
      if (errors.length > 1) {
        throw new TenantRuntimeError(
          503,
          'GATEWAY_STOP_FAILED',
          `Tenant gateway shutdown failed (${errors[0]?.message ?? 'unknown error'}).`,
          { cause: new AggregateError(errors, 'Multiple gateway shutdown errors.') },
        );
      }
      throw new TenantRuntimeError(
        503,
        'GATEWAY_STOP_FAILED',
        'Tenant gateway shutdown did not converge all runtime resources cleanly.',
      );
    };

    const pending = runStop().catch((err) => {
      if (stopPromise === pending) {
        stopPromise = null;
      }
      throw err;
    });
    stopPromise = pending;
    return pending;
  };

  try {
    const rootToken = readOrCreateDesktopToken(config.tokenFile, null, securityOptions);
    const registry = new TenantRegistry({
      dataDirectory: config.dataDirectory,
      rootToken,
      ...securityOptions,
    });

    workers = new TenantWorkers({
      registry,
      workerEntryPath: options.workerEntryPath,
      execPath: options.execPath,
      gatewayLock,
      maxConcurrentStarts: options.maxConcurrentStarts,
      readyTimeoutMs: options.readyTimeoutMs,
      readyPollMs: options.readyPollMs,
      readyRequestTimeoutMs: options.readyRequestTimeoutMs,
      gracefulStopMs: options.gracefulStopMs,
      finalKillMs: options.finalKillMs,
      diagnosticDrainTimeoutMs: options.diagnosticDrainTimeoutMs,
      forceExitWaitMs: options.forceExitWaitMs,
      reapWaitMs: options.reapWaitMs,
      alwaysSweepDescendants: options.alwaysSweepDescendants,
      windowsOptions: options.windowsOptions,
      killFn: options.killFn,
      stopSignal: false,
      onDiagnostic: options.onDiagnostic,
      onStopError: options.onStopError,
      _spawnProcess: options._spawnProcess,
      _terminateProcessTree: options._terminateProcessTree,
    });

    stopSignal = createHostStopSignal(
      options.stopSignal,
      config.dataDirectory,
      options.windowsOptions,
      () => stop(),
      options.onStopError,
    );

    const assertGatewayActive = () => {
      if (stopping || stopped || workers.isStopping) {
        throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.');
      }
      if (!gatewayLock.isHeld()) {
        throw gatewayLock.getLossError()
          ?? new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.');
      }
    };

    const handleRequest = async (req, res) => {
      res.setHeader('Cache-Control', 'no-store');
      try {
        validateHostAndOrigin(req, config.allowedHosts);
        validateContentLengthHeader(
          req,
          GATEWAY_BODY_LIMIT_BYTES,
          'The request exceeds the gateway body limit.',
        );
        assertGatewayActive();

        const parsedUrl = parseRelativeRequestUrl(req.url ?? '/');
        const pathname = parsedUrl.pathname;
        const lowerPath = pathname.toLowerCase();
        const method = (req.method ?? 'GET').toUpperCase();
        const isGetOrHead = method === 'GET' || method === 'HEAD';

        if (isGetOrHead && lowerPath === '/health/live') {
          writeGatewayJson(res, 200, { status: 'alive', mode: 'tenant_gateway' }, method);
          return;
        }

        if (isGetOrHead && lowerPath === '/health/ready') {
          writeGatewayJson(
            res,
            200,
            { status: 'ready', mode: 'tenant_gateway', database: 'not_applicable' },
            method,
          );
          return;
        }

        if (isGetOrHead && lowerPath === '/api/v1/meta' && req.headers.authorization === undefined) {
          writeGatewayJson(
            res,
            200,
            {
              request_id: `req-${crypto.randomUUID().replaceAll('-', '')}`,
              data: buildPublicMeta({ updatesEnabled: false }),
            },
            method,
          );
          return;
        }

        if (
          isGetOrHead
          && (lowerPath === '/updates/latest.json'
            || lowerPath === '/updates/portable/latest.json'
            || lowerPath.startsWith('/updates/packages/'))
        ) {
          throw new TenantRuntimeError(
            501,
            'NOT_IMPLEMENTED',
            'Update package endpoints are not implemented in S2.3 Node gateway.',
          );
        }

        if (isGetOrHead && lowerPath === '/desktop/v1/tenants/bootstrap') {
          requireDesktopVersion(req);
          const token = parseBearerToken(req, 'DESKTOP_UNAUTHORIZED');
          if (!registry.isEnrollmentToken(token)) {
            throw new TenantRuntimeError(401, 'DESKTOP_UNAUTHORIZED', 'A server enrollment credential is required.');
          }
          writeGatewayJson(res, 200, { valid: true, mode: 'tenant_gateway' }, method);
          return;
        }

        if (method === 'POST' && lowerPath === '/desktop/v1/tenants/enroll') {
          requireDesktopVersion(req);
          const rawBytes = await readBoundedBody(
            req,
            ENROLLMENT_BODY_LIMIT_BYTES,
            'The enrollment request exceeds 4 KiB.',
          );
          assertGatewayActive();
          const parsedBody = strictParseJson(rawBytes.toString('utf8'), { rejectDuplicateKeys: true });
          const enrollmentBody = requireStrictObject(parsedBody, ENROLLMENT_ALLOWED_KEYS, 'enrollment request');

          const hasClientHeader = Object.hasOwn(req.headers, 'x-harnesshub-client-id');
          if (hasClientHeader) {
            const headerClientId = requireDesktopClientId(req);
            const bodyClientId = normalizeGuidD(enrollmentBody.client_id);
            if (bodyClientId && headerClientId !== bodyClientId) {
              throw new TenantRuntimeError(403, 'FORBIDDEN', 'The enrollment header and client identity do not match.');
            }
          }

          const token = parseBearerToken(req, 'DESKTOP_UNAUTHORIZED');
          assertGatewayActive();
          const enrollOp = (async () => {
            const enrolled = await registry.enroll(enrollmentBody, token);
            writeGatewayJson(res, 200, enrolled, method);
          })();
          inFlightEnrollments.add(enrollOp);
          try {
            await enrollOp;
          } finally {
            inFlightEnrollments.delete(enrollOp);
          }
          return;
        }

        const isDesktop = pathMatchesSegment(lowerPath, '/desktop/v1');
        const isNative = pathMatchesSegment(lowerPath, '/api/v1') || pathMatchesSegment(lowerPath, '/mcp');

        if (!isDesktop && !isNative) {
          throw new TenantRuntimeError(404, 'NOT_FOUND', 'The requested endpoint does not exist.');
        }

        if (isNative) {
          const token = parseBearerToken(req, 'UNAUTHENTICATED');
          if (registry.isEnrollmentToken(token) || token.startsWith('hht.')) {
            throw new TenantRuntimeError(401, 'UNAUTHENTICATED', 'The credential does not authorize this tenant route.');
          }
          throw new TenantRuntimeError(
            501,
            'NOT_IMPLEMENTED',
            'Native Connector, Receiver, and MCP routing require S2.4+ credential resolution and endpoints.',
          );
        }

        // Desktop route forwarding (`/desktop/v1/*`)
        const token = parseBearerToken(req, 'DESKTOP_UNAUTHORIZED');
        requireDesktopVersion(req);
        const clientId = requireDesktopClientId(req);
        const tenant = registry.authenticateDesktop(token, clientId);
        if (!tenant) {
          throw new TenantRuntimeError(401, 'DESKTOP_UNAUTHORIZED', 'The credential does not authorize this tenant route.');
        }

        assertGatewayActive();
        const reqAbortController = new AbortController();
        const abortOnClose = () => reqAbortController.abort();
        const abortOnStop = () => reqAbortController.abort(shutdownAbortController.signal.reason);
        req.once('aborted', abortOnClose);
        if (shutdownAbortController.signal.aborted) {
          abortOnStop();
        } else {
          shutdownAbortController.signal.addEventListener('abort', abortOnStop, { once: true });
        }

        let worker;
        try {
          worker = await workers.getWorker(tenant, {
            signal: reqAbortController.signal,
            extraWorkerArgs: options.extraWorkerArgs,
          });
        } finally {
          req.off('aborted', abortOnClose);
          shutdownAbortController.signal.removeEventListener('abort', abortOnStop);
        }

        await proxyToWorker(req, res, worker, tenant, {
          requestTimeoutMs: options.proxyRequestTimeoutMs,
          abortSignal: shutdownAbortController.signal,
        });
      } catch (err) {
        writeGatewayError(req, res, err);
      }
    };

    const handleUpgrade = (req, socket) => {
      try {
        validateHostAndOrigin(req, config.allowedHosts);
        if (stopping || stopped || workers.isStopping || !gatewayLock.isHeld()) {
          rejectUpgrade(socket, 503, 'Service Unavailable');
          return;
        }
        const parsed = parseRelativeRequestUrl(req.url ?? '/');
        const lowerPath = parsed.pathname.toLowerCase();
        const isDesktop = pathMatchesSegment(lowerPath, '/desktop/v1');
        const isNative = pathMatchesSegment(lowerPath, '/api/v1') || pathMatchesSegment(lowerPath, '/mcp');
        if (!isDesktop && !isNative) {
          rejectUpgrade(socket, 404, 'Not Found');
          return;
        }
        const token = parseBearerToken(req, isDesktop ? 'DESKTOP_UNAUTHORIZED' : 'UNAUTHENTICATED');
        if (isDesktop) {
          requireDesktopVersion(req);
          const clientId = requireDesktopClientId(req);
          if (!registry.authenticateDesktop(token, clientId)) {
            rejectUpgrade(socket, 401, 'Unauthorized');
            return;
          }
        } else if (registry.isEnrollmentToken(token) || token.startsWith('hht.')) {
          rejectUpgrade(socket, 401, 'Unauthorized');
          return;
        }
        rejectUpgrade(socket, 501, 'Not Implemented');
      } catch (err) {
        const status = err instanceof TenantRuntimeError && Number.isInteger(err.statusCode) ? err.statusCode : 400;
        const text = status === 401 ? 'Unauthorized'
          : status === 403 ? 'Forbidden'
          : status === 409 ? 'Conflict'
          : status === 503 ? 'Service Unavailable'
          : 'Bad Request';
        rejectUpgrade(socket, status, text);
      }
    };

    server = config.protocol === 'https:'
      ? new https.Server(options.httpsOptions, handleRequest)
      : new http.Server(handleRequest);
    server.on('upgrade', handleUpgrade);
    server.maxHeadersCount = 128;

    await new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(config.listenPort, config.listenHost, () => {
        server.off('error', reject);
        resolve();
      });
    });

    if (stopSignal) {
      await stopSignal.start();
    }

    const boundAddress = server.address();
    const boundPort = typeof boundAddress === 'object' && boundAddress ? boundAddress.port : config.listenPort;
    const formattedHost = config.listenHost.includes(':') && !config.listenHost.startsWith('[')
      ? `[${config.listenHost}]`
      : config.listenHost;
    const url = `${config.protocol}//${formattedHost}:${boundPort}`;

    // Automatically shut down full host (workers + listener + stopSignal) if root lock is lost externally.
    if (gatewayLock.signal) {
      if (gatewayLock.signal.aborted) {
        void stop().catch((err) => options.onStopError?.(err));
      } else {
        gatewayLock.signal.addEventListener(
          'abort',
          () => {
            void stop().catch((err) => options.onStopError?.(err));
          },
          { once: true },
        );
      }
    }

    return Object.freeze({
      url,
      port: boundPort,
      dataDirectory: config.dataDirectory,
      tokenFile: config.tokenFile,
      allowedHosts: Array.from(config.allowedHosts),
      registry,
      workers,
      stopSignal,
      gatewayLock,
      stop,
      isStopping: () => stopping || workers.isStopping,
      isStopped: () => stopped,
    });
  } catch (startupError) {
    try {
      await stop();
    } catch (cleanupError) {
      throw new TenantRuntimeError(
        startupError instanceof TenantRuntimeError ? startupError.statusCode : 503,
        startupError instanceof TenantRuntimeError
          ? startupError.code
          : (typeof startupError?.code === 'string' ? startupError.code : 'GATEWAY_START_FAILED'),
        `${startupError?.message ?? String(startupError)} (Rollback cleanup failed: ${cleanupError?.message ?? cleanupError})`,
        { cause: new AggregateError([startupError, cleanupError], 'Gateway start and rollback cleanup failed.') },
      );
    }
    throw startupError;
  }
}

async function closeHttpServerBounded(server) {
  if (!server || !server.listening) return;
  let isClosed = false;
  let closeError = null;
  const closed = new Promise((resolve) => {
    server.close((err) => {
      if (err && err.code !== 'ERR_SERVER_NOT_RUNNING') {
        closeError = err;
      } else {
        isClosed = true;
      }
      resolve();
    });
  });

  server.closeIdleConnections?.();
  await Promise.race([closed, new Promise((resolve) => setTimeout(resolve, 1_000))]);
  if (!isClosed && !closeError) {
    server.closeAllConnections?.();
    await Promise.race([closed, new Promise((resolve) => setTimeout(resolve, 1_500))]);
  }
  if (closeError) {
    throw closeError;
  }
  if (!isClosed || server.listening) {
    throw new TenantRuntimeError(503, 'GATEWAY_STOP_FAILED', 'Gateway HTTP listener did not close cleanly within budget.');
  }
}
