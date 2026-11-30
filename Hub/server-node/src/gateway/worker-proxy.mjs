import https from 'node:https';
import { strictParseJson } from '../contracts/json.mjs';
import { TenantRuntimeError, normalizeGuidD } from '../tenant/index.mjs';
import { writeGatewayError } from './errors.mjs';
import {
  GATEWAY_BODY_LIMIT_BYTES,
  buildProxiedRequestHeaders,
  buildProxiedResponseHeaders,
  parseRelativeRequestUrl,
  validateContentLengthHeader,
} from './http-guards.mjs';

const MAX_CONNECTION_PROBE_BYTES = 1024 * 1024;
const DEFAULT_PROXY_REQUEST_TIMEOUT_MS = 60_000;

/**
 * Forward an authenticated HTTP request strictly over the tenant's pinned loopback HTTPS agent,
 * injecting only gateway-owned `X-HarnessHub-Worker-Key`, enforcing response identity matching on
 * `GET /desktop/v1/connection`, and streaming all other responses cleanly.
 *
 * @param {import('node:http').IncomingMessage} req
 * @param {import('node:http').ServerResponse} res
 * @param {Awaited<ReturnType<import('../tenant/index.mjs').TenantWorkers['getWorker']>>} worker
 * @param {{ tenant_id: string, client_id: string }} tenant
 * @param {{ requestTimeoutMs?: number, abortSignal?: AbortSignal }} [options]
 */
export async function proxyToWorker(req, res, worker, tenant, options = {}) {
  const parsedPath = parseRelativeRequestUrl(req.url ?? '/', 422, 'VALIDATION_ERROR');

  const normalizedPath = `${parsedPath.pathname}${parsedPath.search}`;
  const targetUrl = new URL(normalizedPath, worker.address);
  const contentLength = validateContentLengthHeader(
    req,
    GATEWAY_BODY_LIMIT_BYTES,
    'The request exceeds the gateway body limit.',
  );

  const method = (req.method ?? 'GET').toUpperCase();
  const hasRequestBody = contentLength !== null && contentLength > 0
    || req.headers['transfer-encoding'] !== undefined
    || method === 'POST'
    || method === 'PUT'
    || method === 'PATCH';

  const forwardHeaders = buildProxiedRequestHeaders(
    req.headers,
    worker.internalKey,
    contentLength,
  );

  const isConnectionHandshake = method === 'GET'
    && parsedPath.pathname.toLowerCase() === '/desktop/v1/connection';

  const timeoutMs = options.requestTimeoutMs ?? DEFAULT_PROXY_REQUEST_TIMEOUT_MS;

  await new Promise((resolve) => {
    let settled = false;
    let upstreamResRef = null;

    const cleanup = () => {
      req.off('aborted', onDownstreamAbort);
      res.off('close', onDownstreamClose);
      options.abortSignal?.removeEventListener('abort', onGatewayShutdown);
    };

    const finish = () => {
      if (settled) return;
      settled = true;
      cleanup();
      resolve();
    };

    const failUpstream = (err) => {
      if (settled) return;
      settled = true;
      cleanup();
      upstreamResRef?.destroy();
      if (!res.headersSent && !res.writableEnded) {
        if (err instanceof TenantRuntimeError) {
          writeGatewayError(req, res, err);
        } else {
          writeGatewayError(
            req,
            res,
            new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant service is unavailable; retry shortly.', { cause: err }),
          );
        }
      } else if (!res.writableEnded) {
        res.destroy();
      }
      resolve();
    };

    const upstreamReq = https.request(
      targetUrl,
      {
        method,
        agent: worker.agent,
        headers: forwardHeaders,
        timeout: timeoutMs,
      },
      (upstreamRes) => {
        upstreamResRef = upstreamRes;
        const statusCode = upstreamRes.statusCode ?? 502;
        const outHeaders = buildProxiedResponseHeaders(upstreamRes.headers);

        if (isConnectionHandshake && statusCode >= 200 && statusCode < 300) {
          const chunks = [];
          let total = 0;

          upstreamRes.on('data', (chunk) => {
            total += chunk.length;
            if (total > MAX_CONNECTION_PROBE_BYTES) {
              upstreamReq.destroy();
              failUpstream(new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant handshake response exceeded size limits.'));
              return;
            }
            chunks.push(chunk);
          });

          upstreamRes.on('end', () => {
            if (settled) return;
            let probe;
            try {
              const rawText = Buffer.concat(chunks, total).toString('utf8');
              probe = strictParseJson(rawText);
            } catch (err) {
              failUpstream(new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant worker identity did not match its route.', { cause: err }));
              return;
            }

            const probeTenantId = normalizeGuidD(probe?.tenant_id);
            if (!probe || typeof probe !== 'object' || probeTenantId !== tenant.tenant_id) {
              failUpstream(new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant worker identity did not match its route.'));
              return;
            }

            if (!res.headersSent && !res.writableEnded) {
              res.writeHead(statusCode, outHeaders);
              res.end(Buffer.concat(chunks, total));
            }
            finish();
          });

          upstreamRes.on('error', failUpstream);
          upstreamRes.once('aborted', () => {
            if (!settled) failUpstream(new Error('Upstream handshake stream aborted.'));
          });
          return;
        }

        if (!res.headersSent && !res.writableEnded) {
          res.writeHead(statusCode, outHeaders);
        }

        upstreamRes.on('data', (chunk) => {
          if (!res.writableEnded && !res.destroyed) {
            const ok = res.write(chunk);
            if (!ok) {
              upstreamRes.pause();
            }
          }
        });
        const onDrain = () => {
          if (!upstreamRes.destroyed) {
            upstreamRes.resume();
          }
        };
        res.on('drain', onDrain);

        upstreamRes.on('end', () => {
          res.off('drain', onDrain);
          if (!res.writableEnded && !res.destroyed) {
            res.end();
          }
          finish();
        });
        upstreamRes.once('aborted', () => {
          res.off('drain', onDrain);
          if (!settled) failUpstream(new Error('Upstream response aborted.'));
        });
        upstreamRes.on('error', (err) => {
          res.off('drain', onDrain);
          failUpstream(err);
        });
      },
    );

    const onDownstreamAbort = () => {
      upstreamReq.destroy();
      finish();
    };
    const onDownstreamClose = () => {
      if (!res.writableFinished) {
        upstreamReq.destroy();
        finish();
      }
    };
    const onGatewayShutdown = () => {
      upstreamReq.destroy(new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant gateway is stopping.'));
    };

    req.once('aborted', onDownstreamAbort);
    res.once('close', onDownstreamClose);
    if (options.abortSignal) {
      if (options.abortSignal.aborted) {
        onGatewayShutdown();
        return;
      }
      options.abortSignal.addEventListener('abort', onGatewayShutdown, { once: true });
    }

    upstreamReq.on('timeout', () => {
      upstreamReq.destroy(new TenantRuntimeError(503, 'SERVICE_UNREACHABLE', 'The tenant service is unavailable; retry shortly.'));
    });
    upstreamReq.on('error', failUpstream);

    if (!hasRequestBody) {
      upstreamReq.end();
      return;
    }

    let streamedBytes = 0;
    const onReqData = (chunk) => {
      streamedBytes += chunk.length;
      if (streamedBytes > GATEWAY_BODY_LIMIT_BYTES) {
        req.off('data', onReqData);
        upstreamReq.destroy();
        failUpstream(new TenantRuntimeError(413, 'PAYLOAD_TOO_LARGE', 'The request exceeds the gateway body limit.'));
        return;
      }
      if (!upstreamReq.destroyed && !upstreamReq.writableEnded) {
        const ok = upstreamReq.write(chunk);
        if (!ok) {
          req.pause();
        }
      }
    };
    const onUpstreamDrain = () => {
      if (!req.destroyed) req.resume();
    };
    upstreamReq.on('drain', onUpstreamDrain);
    req.on('data', onReqData);
    req.once('end', () => {
      req.off('data', onReqData);
      upstreamReq.off('drain', onUpstreamDrain);
      if (!upstreamReq.destroyed && !upstreamReq.writableEnded) {
        upstreamReq.end();
      }
    });
    req.once('error', (err) => {
      req.off('data', onReqData);
      upstreamReq.off('drain', onUpstreamDrain);
      upstreamReq.destroy(err);
    });
  });
}
