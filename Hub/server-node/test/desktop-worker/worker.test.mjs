import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import https from 'node:https';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import test from 'node:test';

import { TENANT_PROTOCOL } from '../../src/contracts/constants.mjs';
import { DESKTOP_CONSTANTS } from '../../src/desktop/contracts/index.mjs';
import {
  createDesktopTenantToken,
  createEphemeralWorkerCertificate,
  createPinnedWorkerAgent,
  ensurePrivateDirectory,
  findAvailableLoopbackPort,
  pinnedWorkerGet,
  writeProtectedFile,
} from '../../src/tenant/index.mjs';

const workerScript = fileURLToPath(new URL('./worker-process.mjs', import.meta.url));
const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function pinnedRequest({ address, agent, internalKey, requestPath, method = 'GET', headers = {}, body, omitWorkerKey = false }) {
  return new Promise((resolve, reject) => {
    const url = new URL(requestPath, address);
    const request = https.request(
      url,
      {
        method,
        agent,
        timeout: 5000,
        headers: {
          ...(omitWorkerKey ? {} : { [TENANT_PROTOCOL.workerHeader]: internalKey }),
          Accept: 'application/json',
          ...headers,
        },
      },
      (response) => {
        const chunks = [];
        response.on('data', (chunk) => chunks.push(chunk));
        response.on('end', () => resolve({
          status: response.statusCode ?? 0,
          headers: response.headers,
          text: Buffer.concat(chunks).toString('utf8'),
        }));
      },
    );
    request.on('timeout', () => request.destroy(new Error('request timeout')));
    request.on('error', reject);
    if (body !== undefined) request.write(body);
    request.end();
  });
}

function json(text) {
  return text.length === 0 ? null : JSON.parse(text);
}

async function waitForReady(worker, child, stderr) {
  const deadline = Date.now() + 20_000;
  while (Date.now() < deadline) {
    if (child.exitCode !== null) {
      throw new Error(`worker exited before ready (${child.exitCode}): ${stderr()}`);
    }
    try {
      const result = await pinnedWorkerGet(worker, '/health/ready', 1000);
      if (result.statusCode === 200) return JSON.parse(result.bodyText);
    } catch {
      // Listener/certificate may not be ready yet.
    }
    await delay(100);
  }
  throw new Error(`worker did not become ready: ${stderr()}`);
}

function waitForExit(child, timeoutMs) {
  if (child.exitCode !== null) return Promise.resolve(child.exitCode);
  return new Promise((resolve) => {
    let settled = false;
    const finish = (code) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      child.off('exit', onExit);
      resolve(code);
    };
    const onExit = (code) => finish(code);
    const timer = setTimeout(() => finish(null), timeoutMs);
    child.on('exit', onExit);
  });
}

/** Prefer stdin EOF (normal worker lifetime), then bounded SIGTERM/SIGKILL fallbacks. */
async function stopChild(child) {
  if (child.exitCode !== null) return child.exitCode;
  child.stdin?.end();
  let code = await waitForExit(child, 3000);
  if (code !== null) return code;
  child.kill('SIGTERM');
  code = await waitForExit(child, 2000);
  if (code !== null) return code;
  child.kill('SIGKILL');
  return waitForExit(child, 2000);
}

test('an independent worker probes real storage/identity over pinned HTTPS and serves desktop sessions/RPC', { timeout: 60_000 }, async () => {
  const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-desktop-worker-'));
  const dataDir = path.join(tempDir, 'data');
  const tokenFile = path.join(tempDir, 'desktop.token');
  const tenantId = crypto.randomUUID();
  const clientId = crypto.randomUUID();
  const workerKey = crypto.randomBytes(32).toString('hex');
  const cert = createEphemeralWorkerCertificate();
  const wrongCert = createEphemeralWorkerCertificate();
  const agent = createPinnedWorkerAgent(cert.sha256Digest, cert.certPem);
  const wrongAgent = createPinnedWorkerAgent(wrongCert.sha256Digest, wrongCert.certPem);
  let child = null;
  let stderrText = '';

  try {
    ensurePrivateDirectory(dataDir);
    writeProtectedFile(tokenFile, createDesktopTenantToken(tenantId));
    if (process.platform !== 'win32') {
      assert.equal(fs.statSync(tokenFile).mode & 0o077, 0, 'synthetic tenant token must be private');
    }
    const port = await findAvailableLoopbackPort('127.0.0.1');
    const address = `https://127.0.0.1:${port}`;

    child = spawn(
      process.execPath,
      [
        workerScript,
        '--tenant-id', tenantId,
        '--client-id', clientId,
        '--urls', address,
        '--data-dir', dataDir,
        '--desktop-token-file', tokenFile,
      ],
      {
        env: {
          ...process.env,
          NODE_OPTIONS: '',
          [TENANT_PROTOCOL.workerKeyEnv]: workerKey,
          [TENANT_PROTOCOL.workerCertificateEnv]: cert.encodedEnvValue,
        },
        stdio: ['pipe', 'pipe', 'pipe'],
      },
    );
    child.stdout.on('data', () => {});
    child.stderr.on('data', (chunk) => {
      stderrText += chunk.toString('utf8');
    });

    const worker = { address, internalKey: workerKey, agent };
    const ready = await waitForReady(worker, child, () => stderrText);
    assert.equal(ready.tenant_id, tenantId);
    assert.equal(ready.client_id, clientId);

    // The worker distribution key is required before the desktop adapter runs.
    const unauthorized = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/health/ready',
      omitWorkerKey: true,
    });
    assert.equal(unauthorized.status, 401);

    // Pinning the worker certificate rejects a different certificate even with a valid key.
    await assert.rejects(() => pinnedWorkerGet({ address, internalKey: workerKey, agent: wrongAgent }, '/health/ready'));

    const missingVersion = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/connection',
    });
    assert.equal(missingVersion.status, 400);
    assert.equal(json(missingVersion.text).error.code, 'UNSUPPORTED_CONTRACT_VERSION');

    const probe = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/connection',
      headers: {
        [DESKTOP_CONSTANTS.VersionHeader]: DESKTOP_CONSTANTS.Version,
        'X-HarnessHub-Tool-Help': '1',
        'X-HarnessHub-Updates': '1',
      },
    });
    assert.equal(probe.status, 200);
    const probeBody = json(probe.text);
    assert.equal(probeBody.tenant_id, tenantId);
    assert.equal(probeBody.meta.product_name, 'Code Party');
    assert.equal(probeBody.meta.application_version, '0.2.0');
    assert.equal(probeBody.meta.contract_version, '1.0');
    assert.equal(probeBody.meta.hub_instance_id, ready.hub_instance_id);
    assert.equal(Number.isFinite(Date.parse(probeBody.meta.server_time)), true);
    assert.equal(Math.abs(Date.now() - Date.parse(probeBody.meta.server_time)) < 60_000, true);
    assert.equal(probeBody.meta.limits.page_default, 50);
    assert.equal(probeBody.meta.limits.page_max, 100);
    assert.equal(probeBody.meta.limits.command_body_bytes, 4096);
    assert.equal(probeBody.meta.limits.attachment_bytes, 0);
    assert.equal(probeBody.meta.entries.http, true);
    assert.equal(probeBody.meta.entries.mcp, false);
    assert.equal(probeBody.meta.entries.a2a, false);
    assert.equal(probeBody.meta.entries.event_stream, false);
    assert.equal(probeBody.meta.entries.tool_help, false);
    assert.equal(probeBody.meta.entries.attachment_staging, false);
    assert.equal(probeBody.meta.entries.updates, false);
    assert.deepEqual(probeBody.application_info, { product_name: 'Code Party', contract_version: '1.0' });

    const session = crypto.randomUUID();
    const desktopHeaders = {
      [DESKTOP_CONSTANTS.VersionHeader]: DESKTOP_CONSTANTS.Version,
      [DESKTOP_CONSTANTS.SessionHeader]: session,
    };
    const renewed = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/session/renew',
      method: 'POST',
      headers: desktopHeaders,
    });
    assert.equal(renewed.status, 200);
    assert.deepEqual(json(renewed.text), {});

    const rpc = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/rpc/queries',
      method: 'POST',
      headers: { ...desktopHeaders, 'Content-Type': 'application/json' },
      body: JSON.stringify({ method: 'GetProjectsAsync(System.Boolean)', arguments: [true] }),
    });
    assert.equal(rpc.status, 200);
    assert.deepEqual(json(rpc.text), {
      include_task_conversations: true,
      tenant_id: tenantId,
      client_id: clientId,
      session_id: session,
    });

    const released = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/session',
      method: 'DELETE',
      headers: desktopHeaders,
    });
    assert.equal(released.status, 200);
    assert.deepEqual(json(released.text), {});

    const exitCode = await stopChild(child);
    child = null;
    assert.equal(exitCode, 0, 'worker should exit normally after stdin EOF');
  } finally {
    agent.destroy();
    wrongAgent.destroy();
    if (child !== null) await stopChild(child);
    fs.rmSync(tempDir, { recursive: true, force: true });
  }
});
