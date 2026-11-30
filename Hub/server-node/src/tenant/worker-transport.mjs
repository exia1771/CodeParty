import crypto from 'node:crypto';
import https from 'node:https';
import net from 'node:net';
import { TENANT_PROTOCOL } from '../contracts/constants.mjs';

export const DIAGNOSTIC_PREFIX = 'HARNESSHUB_DIAG/v1 ';
export const MAX_DIAGNOSTIC_LINE_LENGTH = 4096;
const MAX_CERT_ENV_CHARS = 16_384;
const MAX_MS = 7 * 24 * 60 * 60 * 1000;
const MAX_COUNT = 1_000_000_000;

function derLength(len) {
  if (len < 0x80) return Buffer.from([len]);
  const bytes = [];
  let n = len;
  while (n > 0) {
    bytes.unshift(n & 0xff);
    n >>= 8;
  }
  return Buffer.from([0x80 | bytes.length, ...bytes]);
}

function derTlv(tag, ...parts) {
  const body = Buffer.concat(parts);
  return Buffer.concat([Buffer.from([tag]), derLength(body.length), body]);
}

function derSeq(...parts) {
  return derTlv(0x30, ...parts);
}

function derSet(...parts) {
  return derTlv(0x31, ...parts);
}

function derOid(bytes) {
  return derTlv(0x06, Buffer.from(bytes));
}

function derOctet(buf) {
  return derTlv(0x04, buf);
}

function derBitString(buf, unusedBits = 0) {
  return derTlv(0x03, Buffer.from([unusedBits]), buf);
}

function derInt(buf) {
  let b = buf;
  while (b.length > 1 && b[0] === 0 && (b[1] & 0x80) === 0) {
    b = b.subarray(1);
  }
  if (b[0] & 0x80) {
    b = Buffer.concat([Buffer.from([0x00]), b]);
  }
  return derTlv(0x02, b);
}

function derTime(date) {
  const iso = date.toISOString();
  const year = date.getUTCFullYear();
  const stamp = iso.slice(0, 4) + iso.slice(5, 7) + iso.slice(8, 10)
    + iso.slice(11, 13) + iso.slice(14, 16) + iso.slice(17, 19) + 'Z';
  return year >= 1950 && year < 2050
    ? derTlv(0x17, Buffer.from(stamp.slice(2), 'ascii'))
    : derTlv(0x18, Buffer.from(stamp, 'ascii'));
}

/**
 * Generate an ephemeral in-memory ECDSA P-256 self-signed X.509 v3 certificate matching
 * `WorkerTransport.CreateCertificate` (`CN=HarnessHub private tenant worker`, `SAN=127.0.0.1, localhost`,
 * `BasicConstraints CA=false`, `KeyUsage=digitalSignature`, `EKU=serverAuth`).
 * Never writes private key or certificate bytes to disk.
 *
 * @returns {{ certPem: string, keyPem: string, sha256Digest: Buffer, encodedEnvValue: string }}
 */
export function createEphemeralWorkerCertificate() {
  const { privateKey, publicKey } = crypto.generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  const spki = publicKey.export({ type: 'spki', format: 'der' });
  // OID 1.2.840.10045.4.3.2 (ecdsa-with-SHA256)
  const sigAlg = derSeq(derOid([0x2a, 0x86, 0x48, 0xce, 0x3d, 0x04, 0x03, 0x02]));

  const serial = crypto.randomBytes(16);
  serial[0] = (serial[0] & 0x7f) | 0x01;

  // CN=HarnessHub private tenant worker
  const subject = derSeq(derSet(derSeq(
    derOid([0x55, 0x04, 0x03]),
    derTlv(0x0c, Buffer.from('HarnessHub private tenant worker', 'utf8')),
  )));

  const now = Date.now();
  const validity = derSeq(
    derTime(new Date(now - 5 * 60_000)),
    derTime(new Date(now + 365 * 24 * 60 * 60_000)),
  );

  // Critical BasicConstraints (cA=false), Critical KeyUsage (digitalSignature), EKU (serverAuth), SAN
  const extBasic = derSeq(derOid([0x55, 0x1d, 0x13]), Buffer.from([0x01, 0x01, 0xff]), derOctet(derSeq()));
  const extUsage = derSeq(derOid([0x55, 0x1d, 0x0f]), Buffer.from([0x01, 0x01, 0xff]), derOctet(derBitString(Buffer.from([0x80]), 7)));
  const extEku = derSeq(derOid([0x55, 0x1d, 0x25]), derOctet(derSeq(derOid([0x2b, 0x06, 0x01, 0x05, 0x05, 0x07, 0x03, 0x01]))));
  const extSan = derSeq(
    derOid([0x55, 0x1d, 0x11]),
    derOctet(derSeq(derTlv(0x87, Buffer.from([127, 0, 0, 1])), derTlv(0x82, Buffer.from('localhost', 'ascii')))),
  );

  const tbs = derSeq(
    derTlv(0xa0, derInt(Buffer.from([2]))), // X.509 v3
    derInt(serial),
    sigAlg,
    subject,
    validity,
    subject,
    spki,
    derTlv(0xa3, derSeq(extBasic, extUsage, extEku, extSan)),
  );

  const signature = crypto.sign('sha256', tbs, privateKey);
  const certDer = derSeq(tbs, sigAlg, derBitString(signature, 0));
  const certPem = `-----BEGIN CERTIFICATE-----\n${certDer.toString('base64').match(/.{1,64}/g).join('\n')}\n-----END CERTIFICATE-----\n`;
  const keyPem = privateKey.export({ type: 'pkcs8', format: 'pem' }).toString('utf8');

  const x509 = new crypto.X509Certificate(certPem);
  const sha256Digest = crypto.createHash('sha256').update(x509.raw).digest();
  const encodedEnvValue = Buffer.from(JSON.stringify({ cert: certPem, key: keyPem }), 'utf8').toString('base64');

  return { certPem, keyPem, sha256Digest, encodedEnvValue };
}

/**
 * Consume and immediately remove `HARNESSHUB_WORKER_CERTIFICATE` from process environment
 * (`WorkerTransport.TakeFromEnvironment`).
 * @param {Record<string, string | undefined>} [env]
 * @returns {{ certPem: string, keyPem: string, sha256Digest: Buffer }}
 */
export function takeWorkerCertificateFromEnv(env = process.env) {
  const encoded = env[TENANT_PROTOCOL.workerCertificateEnv];
  delete env[TENANT_PROTOCOL.workerCertificateEnv];
  if (typeof encoded !== 'string' || encoded.length === 0 || encoded.length > MAX_CERT_ENV_CHARS) {
    throw new Error('The private worker certificate is missing or invalid.');
  }

  let parsed;
  try {
    parsed = JSON.parse(Buffer.from(encoded, 'base64').toString('utf8'));
  } catch (error) {
    throw new Error('The private worker certificate is missing or invalid.', { cause: error });
  }

  if (typeof parsed?.cert !== 'string' || typeof parsed?.key !== 'string') {
    throw new Error('The worker certificate has no private key.');
  }

  const x509 = new crypto.X509Certificate(parsed.cert);
  const privateKey = crypto.createPrivateKey(parsed.key);
  if (!x509.checkPrivateKey(privateKey)) {
    throw new Error('The worker certificate private key does not match.');
  }
  const sha256Digest = crypto.createHash('sha256').update(x509.raw).digest();
  return { certPem: parsed.cert, keyPem: parsed.key, sha256Digest };
}

/**
 * Consume and scrub `HARNESSHUB_WORKER_KEY` (64-hex shared key) from process environment.
 * @param {Record<string, string | undefined>} [env]
 * @returns {string}
 */
export function takeWorkerKeyFromEnv(env = process.env) {
  const key = env[TENANT_PROTOCOL.workerKeyEnv];
  delete env[TENANT_PROTOCOL.workerKeyEnv];
  if (typeof key !== 'string' || !/^[0-9a-fA-F]{64}$/.test(key)) {
    throw new Error('A tenant worker must be launched by its gateway.');
  }
  return key.toLowerCase();
}

/**
 * Create a certificate-pinned HTTPS agent matching `WorkerTransport.CreatePinnedClient`:
 * validates the raw DER certificate SHA-256 hash using `crypto.timingSafeEqual`.
 * @param {Buffer} expectedSha256Digest
 * @param {string} certPem
 * @returns {https.Agent}
 */
export function createPinnedWorkerAgent(expectedSha256Digest, certPem) {
  const fingerprint = Buffer.from(expectedSha256Digest);
  return new https.Agent({
    keepAlive: true,
    ca: [certPem],
    rejectUnauthorized: true,
    checkServerIdentity: (_host, peerCertificate) => {
      if (!peerCertificate?.raw) {
        return new Error('Worker certificate is missing raw DER payload.');
      }
      const actual = crypto.createHash('sha256').update(peerCertificate.raw).digest();
      if (actual.length !== fingerprint.length || !crypto.timingSafeEqual(actual, fingerprint)) {
        return new Error('Worker certificate SHA-256 fingerprint mismatch.');
      }
      return undefined;
    },
  });
}

/**
 * Probe an available loopback TCP port on `127.0.0.1` (`TenantWorkers.AvailablePort`).
 * @param {string} [host]
 * @returns {Promise<number>}
 */
export function findAvailableLoopbackPort(host = '127.0.0.1') {
  return new Promise((resolve, reject) => {
    const probe = new net.Server();
    probe.unref();
    probe.once('error', reject);
    probe.listen(0, host, () => {
      const addr = probe.address();
      const port = typeof addr === 'object' && addr ? addr.port : 0;
      probe.close((closeErr) => {
        if (closeErr) reject(closeErr);
        else if (!port) reject(new Error('Could not determine ephemeral loopback port.'));
        else resolve(port);
      });
    });
  });
}

/**
 * Perform a single pinned HTTPS GET request to a tenant worker endpoint.
 * @param {{ address: string, internalKey: string, agent: https.Agent }} worker
 * @param {string} requestPath
 * @param {number} timeoutMs
 * @returns {Promise<{ statusCode: number, bodyText: string }>}
 */
export function pinnedWorkerGet(worker, requestPath, timeoutMs = 2000) {
  return new Promise((resolve, reject) => {
    const target = new URL(requestPath, worker.address);
    const req = https.request(
      target,
      {
        method: 'GET',
        agent: worker.agent,
        timeout: timeoutMs,
        headers: {
          [TENANT_PROTOCOL.workerHeader]: worker.internalKey,
          Accept: 'application/json',
        },
      },
      (res) => {
        const chunks = [];
        let total = 0;
        res.on('data', (chunk) => {
          total += chunk.length;
          if (total <= 65_536) chunks.push(chunk);
        });
        res.on('end', () => {
          resolve({
            statusCode: res.statusCode ?? 0,
            bodyText: Buffer.concat(chunks).toString('utf8'),
          });
        });
      },
    );

    req.on('timeout', () => {
      req.destroy(new Error('Pinned worker request timed out.'));
    });
    req.on('error', reject);
    req.end();
  });
}

/**
 * Parse and validate an allowlisted `HARNESSHUB_DIAG/v1 <json>` worker diagnostic line
 * matching `WorkerDiagnosticProtocol.TryParse`. Arbitrary output, overflow lines, and
 * non-allowlisted fields are rejected cleanly so payloads/credentials never leak.
 * @param {string} line
 * @returns {Record<string, unknown> | null}
 */
export function parseWorkerDiagnosticLine(line) {
  if (
    typeof line !== 'string' ||
    line.length <= DIAGNOSTIC_PREFIX.length ||
    line.length > MAX_DIAGNOSTIC_LINE_LENGTH ||
    !line.startsWith(DIAGNOSTIC_PREFIX)
  ) {
    return null;
  }

  let parsed;
  try {
    parsed = JSON.parse(line.slice(DIAGNOSTIC_PREFIX.length));
  } catch {
    return null;
  }
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return null;

  const msg = parsed;
  if (msg.kind === 'sqlite_busy') {
    if (
      !['open', 'begin', 'save', 'commit'].includes(msg.phase) ||
      !(msg.code === 5 || msg.code === 6) ||
      !isOptionalSafeAscii(msg.request_id, 64) ||
      !isBoundedInt(msg.busy_total) ||
      !isBoundedInt(msg.locked_total)
    ) {
      return null;
    }
    return msg;
  }

  if (msg.kind !== 'request' && msg.kind !== 'stream') return null;

  const isStream = msg.kind === 'stream';
  if (
    !isSafeAscii(msg.request_id, 64) ||
    !isSafeAscii(msg.method, 16) ||
    !isSafeAscii(msg.route, 256) ||
    !isOptionalSafeAscii(msg.service, 64) ||
    !isOptionalSafeAscii(msg.operation, 64) ||
    !Number.isInteger(msg.status) || msg.status < 100 || msg.status > 599 ||
    !isOptionalSafeAscii(msg.result_code, 64) ||
    !isValidMilliseconds(msg.elapsed_ms) ||
    !isBoundedInt(msg.busy) ||
    !isBoundedInt(msg.locked) ||
    typeof msg.stream !== 'boolean' ||
    msg.stream !== isStream ||
    typeof msg.aborted !== 'boolean'
  ) {
    return null;
  }

  const timingCheck = isStream ? isOptionalMilliseconds : isValidMilliseconds;
  if (
    !timingCheck(msg.open_ms) ||
    !timingCheck(msg.begin_ms) ||
    !timingCheck(msg.save_ms) ||
    !timingCheck(msg.commit_ms)
  ) {
    return null;
  }
  return msg;
}

/**
 * Drain a worker stdout/stderr stream discarding non-diagnostic lines and oversized lines > 4096 chars
 * (`TenantWorkers.DrainAsync`), forwarding only allowlisted `HARNESSHUB_DIAG/v1` messages.
 * @param {import('node:stream').Readable} stream
 * @param {(diag: Record<string, unknown>) => void} [onDiagnostic]
 * @returns {Promise<void>}
 */
export function createDiagnosticDrain(stream, onDiagnostic) {
  if (!stream) {
    return Promise.resolve();
  }
  return new Promise((resolve) => {
    let settled = false;
    let line = '';
    let overflow = false;

    const cleanup = () => {
      stream.off?.('data', onData);
      stream.off?.('end', onEnd);
      stream.off?.('close', onClose);
      stream.off?.('error', onError);
    };

    const finish = (flush) => {
      if (settled) return;
      settled = true;
      cleanup();
      if (flush && !overflow && line.length > 0 && onDiagnostic) {
        const parsed = parseWorkerDiagnosticLine(line);
        if (parsed) onDiagnostic(parsed);
      }
      line = '';
      overflow = false;
      resolve();
    };

    const onData = (chunk) => {
      for (let i = 0; i < chunk.length; i += 1) {
        const ch = chunk[i];
        if (ch === '\n') {
          if (!overflow && line.length > 0 && onDiagnostic) {
            const parsed = parseWorkerDiagnosticLine(line);
            if (parsed) onDiagnostic(parsed);
          }
          line = '';
          overflow = false;
        } else if (ch !== '\r') {
          if (line.length >= MAX_DIAGNOSTIC_LINE_LENGTH) {
            line = '';
            overflow = true;
          } else if (!overflow) {
            line += ch;
          }
        }
      }
    };

    const onEnd = () => finish(true);
    const onClose = () => finish(false);
    const onError = () => finish(false);

    if (stream.destroyed || stream.readableEnded) {
      finish(false);
      return;
    }

    stream.setEncoding?.('utf8');
    stream.on('data', onData);
    stream.once('end', onEnd);
    stream.once('close', onClose);
    stream.once('error', onError);
  });
}

function isSafeAscii(val, maxLength) {
  if (typeof val !== 'string' || val.length === 0 || val.length > maxLength) return false;
  for (let i = 0; i < val.length; i += 1) {
    const c = val.charCodeAt(i);
    if (c < 0x20 || c > 0x7e) return false;
  }
  return true;
}

function isOptionalSafeAscii(val, maxLength) {
  return val === undefined || val === null || isSafeAscii(val, maxLength);
}

function isValidMilliseconds(val) {
  return typeof val === 'number' && Number.isFinite(val) && val >= 0 && val <= MAX_MS;
}

function isOptionalMilliseconds(val) {
  return val === undefined || val === null || isValidMilliseconds(val);
}

function isBoundedInt(val) {
  return typeof val === 'number' && Number.isSafeInteger(val) && val >= 0 && val <= MAX_COUNT;
}
