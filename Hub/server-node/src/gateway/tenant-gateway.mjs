import crypto from 'node:crypto';
import http from 'node:http';
import https from 'node:https';
import { requireStrictObject, strictParseJson } from '../contracts/json.mjs';
import {
  TenantRegistry,
  TenantRuntimeError,
  TenantWorkers,
  acquireInstanceLock,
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
 * - Clean lifecycle shutdown stopping all tenant workers, listener, stop signal, and root OS lock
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

  const gatewayLock = await acquireInstanceLock(config.dataDirectory, {
    role: 'gateway',
    timeoutMs: options.gatewayLockTimeoutMs,
  });

  let workers = null;
  let server = null;
  let stopPromise = null;
  let stopped = false;
  let shutdownAbortController = new AbortController();

  const stop = async () => {
    if (stopPromise) return stopPromise;

    const runStop = async () => {
      if (stopped) return;
      shutdownAbortController.abort(new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.'));

      const errors = [];
      if (workers) {
        try {
          await workers.stopAll();
        } catch (err) {
          errors.push(err);
        }
      }

      if (server) {
        try {
          await closeHttpServerBounded(server);
        } catch (err) {
          errors.push(err);
        }
      }

      try {
        await gatewayLock.release();
      } catch (err) {
        if (!(err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST')) {
          errors.push(err);
        }
      }

      stopped = true;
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

    const stopSignalConfig = options.stopSignal === false
      ? null
      : (options.stopSignal ?? { enabled: true, dataDirectory: config.dataDirectory });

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
      alwaysSweepDescendants: options.alwaysSweepDescendants,
      windowsOptions: options.windowsOptions,
      stopSignal: stopSignalConfig,
      onDiagnostic: options.onDiagnostic,
      onStopError: options.onStopError,
    });

    const handleRequest = async (req, res) => {
      res.setHeader('Cache-Control', 'no-store');
      try {
        validateHostAndOrigin(req, config.allowedHosts);
        validateContentLengthHeader(
          req,
          GATEWAY_BODY_LIMIT_BYTES,
          'The request exceeds the gateway body limit.',
        );

        const parsedUrl = parseRelativeRequestUrl(req.url ?? '/');
        const pathname = parsedUrl.pathname;
        const lowerPath = pathname.toLowerCase();
        const method = (req.method ?? 'GET').toUpperCase();
        const isGetOrHead = method === 'GET' || method === 'HEAD';

        if (isGetOrHead && lowerPath === '/health/live') {
          if (workers.isStopping || !gatewayLock.isHeld()) {
            throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.');
          }
          writeGatewayJson(res, 200, { status: 'alive', mode: 'tenant_gateway' }, method);
          return;
        }

        if (isGetOrHead && lowerPath === '/health/ready') {
          if (workers.isStopping || !gatewayLock.isHeld()) {
            throw new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.');
          }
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
          const enrolled = await registry.enroll(enrollmentBody, token);
          writeGatewayJson(res, 200, enrolled, method);
          return;
        }

        const isDesktop = pathMatchesSegment(lowerPath, '/desktop/v1');
        const isNative = pathMatchesSegment(lowerPath, '/api/v1') || pathMatchesSegment(lowerPath, '/mcp');

        if (!isDesktop && !isNative) {
          throw new TenantRuntimeError(404, 'NOT_FOUND', 'The requested endpoint does not exist.');
        }

        if (isNative) {
          // Enforce fail-closed auth separation before refusing unimplemented Connector/MCP routing:
          // anonymous callers, root enrollment credentials, and `hht.` desktop tokens are strictly 401.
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

        // Desktop route forwarding (`/desktop/v1/*`): authenticate device + token strictly, then lazily
        // start/reuse isolated tenant worker and proxy via ephemeral certificate-pinned loopback HTTPS.
        const token = parseBearerToken(req, 'DESKTOP_UNAUTHORIZED');
        requireDesktopVersion(req);
        const clientId = requireDesktopClientId(req);
        const tenant = registry.authenticateDesktop(token, clientId);
        if (!tenant) {
          throw new TenantRuntimeError(401, 'DESKTOP_UNAUTHORIZED', 'The credential does not authorize this tenant route.');
        }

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
        const text = status === 401 ? 'Unauthorized' : status === 403 ? 'Forbidden' : status === 409 ? 'Conflict' : 'Bad Request';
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

    if (workers.stopSignal) {
      await workers.startStopSignal();
    }

    const boundAddress = server.address();
    const boundPort = typeof boundAddress === 'object' && boundAddress ? boundAddress.port : config.listenPort;
    const formattedHost = config.listenHost.includes(':') && !config.listenHost.startsWith('[')
      ? `[${config.listenHost}]`
      : config.listenHost;
    const url = `${config.protocol}//${formattedHost}:${boundPort}`;

    // Automatically drain listener and lock if stop signal or lock loss triggers background stopAll().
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
      gatewayLock,
      stop,
      isStopping: () => workers.isStopping,
      isStopped: () => stopped,
    });
  } catch (error) {
    await stop().catch(() => {});
    throw error;
  }
}

async function closeHttpServerBounded(server) {
  const closed = new Promise((resolve) => {
    server.close(() => resolve());
  });
  server.closeIdleConnections?.();
  await Promise.race([
    closed,
    new Promise((resolve) => setTimeout(resolve, 1_000)),
  ]);
  server.closeAllConnections?.();
  await closed.catch(() => {});
}
