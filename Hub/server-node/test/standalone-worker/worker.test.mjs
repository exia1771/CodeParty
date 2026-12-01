/**
 * Real independent standalone tenant worker acceptance:
 * - boots `src/standalone/worker.mjs` as a child process on a dynamic loopback port with a
 *   protected tenant token, worker distribution key and pinned ECDSA certificate;
 * - seeds a NON-EMPTY synthetic tenant SQLite database before the worker starts;
 * - verifies probe/identity, sessions, all five migrated read-only RPC handlers, unsupported
 *   method errors, the bound `X-HarnessHub-Client-Id` middleware, and stdin-EOF shutdown;
 * - restarts the worker on the same data directory to prove the token identity and data survive
 *   and the tenant instance lock was released.
 */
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
import { DESKTOP_CONSTANTS, MESSAGE_RECEIPT_CONSTANTS } from '../../src/desktop/contracts/index.mjs';
import { WorkerStorageRuntime } from '../../src/storage/runtime/index.mjs';
import {
  createDesktopTenantToken,
  createEphemeralWorkerCertificate,
  createPinnedWorkerAgent,
  ensurePrivateDirectory,
  findAvailableLoopbackPort,
  pinnedWorkerGet,
  writeProtectedFile,
} from '../../src/tenant/index.mjs';
import {
  createTestStorageOptions,
  seedAgent,
  seedConnector,
  seedConversationBranch,
  seedMessage,
  seedProject,
  seedProjectMember,
  seedRun,
  seedTask,
  seedTeam,
  seedTeamRole,
} from '../project-queries/helpers.mjs';

const workerScript = fileURLToPath(new URL('../../src/standalone/worker.mjs', import.meta.url));
const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function pinnedRequest({ address, agent, internalKey, requestPath, method = 'GET', headers = {}, body }) {
  return new Promise((resolve, reject) => {
    const request = https.request(
      new URL(requestPath, address),
      {
        method,
        agent,
        timeout: 5000,
        headers: {
          [TENANT_PROTOCOL.workerHeader]: internalKey,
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

function rpcBody(method, args) {
  return JSON.stringify({ method, arguments: args });
}

const STDERR_SCAN_CHARS = 512;
const FAILURE_LINE = /standalone worker failed: code=([A-Z][A-Z0-9_]{0,63})/;

/**
 * Keep draining the child's stderr for its whole lifetime, but retain only a bounded scan window
 * needed to recover the entry's stable `code=` category. Raw stderr is never buffered unboundedly
 * and never becomes part of a failure message.
 */
function watchChildStderr(child) {
  let scan = '';
  let errorCode = null;
  let resolveSettled;
  const settled = new Promise((resolve) => {
    resolveSettled = resolve;
  });

  child.stderr.on('data', (chunk) => {
    if (errorCode !== null) return;
    scan = (scan + chunk.toString('utf8')).slice(-STDERR_SCAN_CHARS);
    const match = FAILURE_LINE.exec(scan);
    if (match !== null) {
      errorCode = match[1];
      resolveSettled();
    }
  });
  child.stderr.once('close', resolveSettled);
  child.stderr.once('end', resolveSettled);

  return {
    get errorCode() {
      return errorCode;
    },
    // Exit can be observed before the final stderr chunk is consumed; give the pipe a short,
    // bounded chance to settle so the report keeps the stable code when one was printed.
    whenSettled(timeoutMs = 500) {
      return Promise.race([settled, delay(timeoutMs)]);
    },
  };
}

/** Continuously drain a stream, retaining at most `limit` characters only for assertions. */
function collectBoundedText(stream, limit = 4096) {
  let text = '';
  stream.on('data', (chunk) => {
    if (text.length >= limit) return;
    text += chunk.toString('utf8').slice(0, limit - text.length);
  });
  return () => text;
}

function describeStartupFailure(child, stderrWatch) {
  const exit = child.exitCode === null ? 'none' : String(child.exitCode);
  const signal = child.signalCode ?? 'none';
  const code = stderrWatch.errorCode ?? 'UNKNOWN';
  return `worker startup failed (exit=${exit}, signal=${signal}, code=${code})`;
}

async function waitForReady(worker, child, stderrWatch) {
  const deadline = Date.now() + 30_000;
  while (Date.now() < deadline) {
    if (child.exitCode !== null || child.signalCode !== null) {
      await stderrWatch.whenSettled();
      throw new Error(describeStartupFailure(child, stderrWatch));
    }
    try {
      const result = await pinnedWorkerGet(worker, '/health/ready', 1000);
      if (result.statusCode === 200) return JSON.parse(result.bodyText);
    } catch {
      // Listener/certificate may not be ready yet.
    }
    await delay(100);
  }
  throw new Error(describeStartupFailure(child, stderrWatch));
}

function waitForExit(child, timeoutMs) {
  if (child.exitCode !== null || child.signalCode !== null) return Promise.resolve(child.exitCode);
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
  let code = await waitForExit(child, 5000);
  if (code !== null) return code;
  child.kill('SIGTERM');
  code = await waitForExit(child, 3000);
  if (code !== null) return code;
  child.kill('SIGKILL');
  return waitForExit(child, 2000);
}

async function seedTenantDatabase(runtime) {
  return runtime.withWrite((db) => {
    const teamId = seedTeam(db, { name: 'Blue Team', user_call_name: 'Captain' });
    seedTeamRole(db, {
      team_id: teamId,
      role_key: 'developer',
      display_name: '开发者',
      permissions: '["messages.send"]',
    });
    const agentId = seedAgent(db, {
      team_id: teamId,
      name: 'Alice',
      role: 'developer',
      show_thoughts: 0,
    });
    const secondAgentId = seedAgent(db, {
      team_id: teamId,
      name: 'Bob',
      role: 'developer',
      show_thoughts: 1,
    });
    const connectorId = seedConnector(db, {
      agent_id: agentId,
      harness_name: 'codex',
      last_seen_at: '2026-01-01T00:05:00.000Z',
    });
    db.prepare(
      'INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)',
    ).run(
      connectorId,
      'a'.repeat(64),
      agentId,
      1,
      JSON.stringify({
        amounts: [{ currency: 'USD', amount: '1.25' }],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
      }),
      '2026-01-01T00:04:00.000Z',
    );
    const installId = crypto.randomUUID();
    const receiverInstanceId = crypto.randomUUID();
    db.prepare(
      'INSERT INTO access_tokens (id, connector_id, token_digest, expires_at, revoked_at) VALUES (?, ?, ?, ?, ?)',
    ).run(crypto.randomUUID(), connectorId, 'c'.repeat(64), null, null);
    db.prepare(
      'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?)',
    ).run(
      connectorId,
      installId,
      receiverInstanceId,
      '2026-01-01T00:00:00.000Z',
      1,
      '2099-01-01T00:00:00.000Z',
      '2026-01-01T00:05:00.000Z',
    );
    db.prepare(
      'INSERT INTO receiver_endpoints (connector_id, installation_id, receiver_instance_id, display_name, default_workspace, path_kind, device_fingerprint, browse_roots_json) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      connectorId,
      installId,
      receiverInstanceId,
      'Alice Workstation',
      'D:\\Work\\Blue',
      'windows',
      'fp-blue-1',
      JSON.stringify(['D:\\Work']),
    );
    db.prepare(
      'INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)',
    ).run(
      connectorId,
      agentId,
      '2026-01-01T00:05:00.000Z',
      JSON.stringify({
        observed_at: '2026-01-01T00:05:00.000Z',
        meters: [
          {
            id: 'weekly',
            label: 'Weekly',
            kind: 'window',
            unit: 'percent',
            remaining: '80',
            quality: 'reported',
            label_key: 'weekly',
            label_subject: 'codex',
          },
        ],
      }),
      '2026-01-01T00:05:00.000Z',
    );

    const projectId = seedProject(db, {
      team_id: teamId,
      name: 'Blue Group',
      repository: '/repos/blue',
      default_branch: 'main',
      created_at: '2026-01-01T00:00:00.000Z',
      branch_revision: 1,
    });
    const branchId = seedConversationBranch(db, { project_id: projectId, ordinal: 1 });
    db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);
    const membershipId = seedProjectMember(db, {
      project_id: projectId,
      agent_id: agentId,
      participation_connector_id: connectorId,
    });
    const firstMessageId = seedMessage(db, {
      project_id: projectId,
      branch_id: branchId,
      body: 'first',
      created_at: '2026-01-01T00:01:00.000Z',
    });
    seedMessage(db, { project_id: projectId, branch_id: branchId, body: 'second' });
    seedMessage(db, {
      project_id: projectId,
      branch_id: branchId,
      parent_message_id: firstMessageId,
      reply_to_message_id: firstMessageId,
      body: 'reply',
      created_at: '2026-01-01T00:02:00.000Z',
    });
    const interactionId = crypto.randomUUID();
    const cardMessageId = seedMessage(db, {
      project_id: projectId,
      branch_id: branchId,
      kind: 'interaction',
      body: '',
      created_at: '2026-01-01T00:03:00.000Z',
    });
    db.prepare('UPDATE messages SET interaction_id = ? WHERE id = ?').run(interactionId, cardMessageId);
    db.prepare(
      'INSERT INTO message_attachments (id, message_id, project_id, ordinal, kind, name, media_type, byte_size, sha256, storage_ref, width, height, created_at) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      crypto.randomUUID(),
      firstMessageId,
      projectId,
      0,
      'file',
      'synthetic.bin',
      'application/octet-stream',
      9007199254740993n,
      'b'.repeat(64),
      `attachments/${'b'.repeat(64)}.bin`,
      null,
      null,
      '2026-01-01T00:01:00.000Z',
    );
    db.prepare(
      'INSERT INTO interactions (id, project_id, message_id, requester_agent_id, requester_connector_id, membership_id, '
      + 'kind, title, options_json, allow_text, native_ref, state, version, created_at, expires_at, '
      + 'response_option_ids_json, response_text, answered_by, answered_at, delivery_state, body_format, approval_options_json) '
      + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
    ).run(
      interactionId,
      projectId,
      cardMessageId,
      agentId,
      connectorId,
      membershipId,
      'text',
      'Synthetic question',
      '[]',
      0,
      'fixed-ref',
      'answered',
      7,
      '2026-01-01T00:03:00.000Z',
      '2026-01-01T00:13:00.000Z',
      '[]',
      'Fixed answer',
      'local_user',
      '2026-01-01T00:03:30.000Z',
      'received',
      'plain',
      '[]',
    );

    const archivedProjectId = seedProject(db, {
      team_id: teamId,
      name: 'Old Blue',
      created_at: '2025-12-01T00:00:00.000Z',
      archived_at: '2026-01-15T00:00:00.000Z',
    });
    seedProjectMember(db, { project_id: archivedProjectId, agent_id: agentId });

    const taskId = seedTask(db, {
      project_id: projectId,
      title: 'Blue Task',
      owner_agent_id: agentId,
      state: 'Running',
    });
    const runId = seedRun(db, {
      task_id: taskId,
      agent_id: agentId,
      reporter_connector_id: connectorId,
      execution_state: 'Running',
    });

    return {
      teamId,
      agentId,
      secondAgentId,
      connectorId,
      projectId,
      branchId,
      archivedProjectId,
      taskId,
      runId,
      firstMessageId,
      cardMessageId,
      interactionId,
    };
  });
}

test('worker entry prints only a fixed failure line with a controlled code and bounded startup report', { timeout: 30_000 }, async () => {
  const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-standalone-worker-fail-'));
  const dataDir = path.join(tempDir, 'tenant');
  const tenantId = crypto.randomUUID();
  const clientId = crypto.randomUUID();
  const workerKey = crypto.randomBytes(32).toString('hex');
  const cert = createEphemeralWorkerCertificate();
  const agent = createPinnedWorkerAgent(cert.sha256Digest, cert.certPem);
  let child = null;

  try {
    ensurePrivateDirectory(dataDir);

    // The credential file is intentionally absent, so the verified-token precondition fails after
    // the worker key/certificate are loaded but before any listener or storage lock is created.
    const port = await findAvailableLoopbackPort('127.0.0.1');
    const address = `https://127.0.0.1:${port}`;
    child = spawn(
      process.execPath,
      [
        workerScript,
        '--tenant-worker',
        '--tenant-id', tenantId,
        '--client-id', clientId,
        '--urls', address,
        '--data-dir', dataDir,
        '--desktop-token-file', path.join(tempDir, 'missing.token'),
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
    const stderrWatch = watchChildStderr(child);
    const readStderr = collectBoundedText(child.stderr);

    await assert.rejects(
      () => waitForReady({ address, internalKey: workerKey, agent }, child, stderrWatch),
      (error) => {
        assert.equal(
          error.message,
          'worker startup failed (exit=1, signal=none, code=DESKTOP_UNAUTHORIZED)',
        );
        assert.equal(error.message.includes(tempDir), false);
        assert.ok(error.message.length < 160, 'startup failure report must stay bounded');
        return true;
      },
    );

    const exit = await waitForExit(child, 5000);
    child = null;
    assert.equal(exit, 1);
    assert.equal(readStderr(), 'standalone worker failed: code=DESKTOP_UNAUTHORIZED\n');
    assert.equal(readStderr().includes(tempDir), false);
    assert.equal(readStderr().includes('credential'), false);
  } finally {
    agent.destroy();
    if (child !== null) await stopChild(child);
    fs.rmSync(tempDir, { recursive: true, force: true });
  }
});

test('worker entry collapses unknown startup errors to UNKNOWN without leaking the raw message', { timeout: 30_000 }, async () => {
  let child = null;
  try {
    child = spawn(
      process.execPath,
      [workerScript, '--tenant-worker'],
      {
        env: { ...process.env, NODE_OPTIONS: '' },
        stdio: ['pipe', 'pipe', 'pipe'],
      },
    );
    child.stdout.on('data', () => {});
    const readStderr = collectBoundedText(child.stderr);

    const exit = await waitForExit(child, 10_000);
    assert.equal(exit, 1);
    assert.equal(readStderr(), 'standalone worker failed: code=UNKNOWN\n');
    assert.equal(readStderr().includes('required tenant worker arguments'), false);
  } finally {
    if (child !== null && child.exitCode === null && child.signalCode === null) await stopChild(child);
    child = null;
  }
});

test('standalone worker reads seeded tenant data, enforces identity/sessions, rejects unsupported methods, and restarts cleanly', { timeout: 120_000 }, async () => {
  const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-standalone-worker-'));
  const dataDir = path.join(tempDir, 'tenant');
  const tokenFile = path.join(tempDir, 'desktop.token');
  const tenantId = crypto.randomUUID();
  const clientId = crypto.randomUUID();
  const workerKey = crypto.randomBytes(32).toString('hex');
  const cert = createEphemeralWorkerCertificate();
  const agent = createPinnedWorkerAgent(cert.sha256Digest, cert.certPem);

  let child = null;
  let stderrWatch = null;

  const spawnWorker = async () => {
    const port = await findAvailableLoopbackPort('127.0.0.1');
    const address = `https://127.0.0.1:${port}`;
    const spawned = spawn(
      process.execPath,
      [
        workerScript,
        '--tenant-worker',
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
    spawned.stdout.on('data', () => {});
    return {
      child: spawned,
      address,
      worker: { address, internalKey: workerKey, agent },
      stderrWatch: watchChildStderr(spawned),
    };
  };

  try {
    ensurePrivateDirectory(dataDir);

    // Seed a non-empty real tenant database, then always release its lock before spawning.
    let seeded;
    let firstInstanceId;
    {
      const runtime = new WorkerStorageRuntime({
        dataDir,
        tenantId,
        ...createTestStorageOptions(),
      });
      try {
        await runtime.start();
        seeded = await seedTenantDatabase(runtime);
        firstInstanceId = (await runtime.getReadiness({ probe: true })).hub_instance_id;
      } finally {
        await runtime.close();
      }
    }

    writeProtectedFile(tokenFile, createDesktopTenantToken(tenantId));
    if (process.platform !== 'win32') {
      assert.equal(fs.statSync(tokenFile).mode & 0o077, 0, 'tenant token must be private');
    }

    let worker;
    let address;
    let ready;
    ({ child, address, worker, stderrWatch } = await spawnWorker());
    ready = await waitForReady(worker, child, stderrWatch);
    assert.equal(ready.tenant_id, tenantId);
    assert.equal(ready.client_id, clientId);
    assert.equal(ready.mode, 'tenant_worker');
    assert.equal(ready.hub_instance_id, firstInstanceId);
    assert.equal(ready.lock_held, true);

    const desktopHeaders = {
      [DESKTOP_CONSTANTS.VersionHeader]: DESKTOP_CONSTANTS.Version,
      [DESKTOP_CONSTANTS.ClientIdHeader]: clientId,
    };

    // Missing / mismatched forwarded desktop client id is rejected before the adapter runs.
    const missingClient = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/connection',
      headers: { [DESKTOP_CONSTANTS.VersionHeader]: DESKTOP_CONSTANTS.Version },
    });
    assert.equal(missingClient.status, 401);
    assert.deepEqual(json(missingClient.text), { error: 'unauthorized' });

    const wrongClient = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/connection',
      headers: {
        [DESKTOP_CONSTANTS.VersionHeader]: DESKTOP_CONSTANTS.Version,
        [DESKTOP_CONSTANTS.ClientIdHeader]: crypto.randomUUID(),
      },
    });
    assert.equal(wrongClient.status, 401);

    // Real probe derived from worker storage readiness + the bound desktop identity.
    const probe = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/connection',
      headers: desktopHeaders,
    });
    assert.equal(probe.status, 200);
    const probeBody = json(probe.text);
    assert.equal(probeBody.tenant_id, tenantId);
    assert.equal(probeBody.meta.hub_instance_id, firstInstanceId);
    assert.equal(probeBody.meta.product_name, 'Code Party');
    assert.equal(probeBody.meta.contract_version, '1.0');
    assert.equal(probeBody.meta.limits.page_default, 50);
    assert.equal(probeBody.meta.limits.page_max, 100);
    assert.equal(probeBody.meta.entries.http, true);
    assert.equal(probeBody.meta.entries.delegation_retired, true);
    assert.equal(probeBody.meta.entries.mcp, false);
    assert.equal(probeBody.meta.entries.a2a, false);
    assert.equal(probeBody.meta.entries.event_stream, false);
    assert.equal(probeBody.meta.entries.tool_help, false);
    assert.equal(probeBody.meta.entries.updates, false);
    assert.equal(Number.isFinite(Date.parse(probeBody.meta.server_time)), true);
    assert.deepEqual(probeBody.application_info, { product_name: 'Code Party', contract_version: '1.0' });

    const sessionId = crypto.randomUUID();
    const sessionHeaders = { ...desktopHeaders, [DESKTOP_CONSTANTS.SessionHeader]: sessionId };
    const renewed = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/session/renew',
      method: 'POST',
      headers: sessionHeaders,
    });
    assert.equal(renewed.status, 200);
    assert.deepEqual(json(renewed.text), {});

    const postRpc = (service, method, args) => pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: `/desktop/v1/rpc/${service}`,
      method: 'POST',
      headers: { ...sessionHeaders, 'Content-Type': 'application/json' },
      body: rpcBody(method, args),
    });

    // 1. queries/GetProjectsAsync(System.Boolean) reads the seeded group project.
    const projects = await postRpc('queries', 'GetProjectsAsync(System.Boolean)', [true]);
    assert.equal(projects.status, 200);
    const projectsBody = json(projects.text);
    const group = projectsBody.projects.find((p) => p.project_id === seeded.projectId);
    assert.ok(group, 'seeded group project must be visible');
    assert.equal(group.name, 'Blue Group');
    assert.equal(group.team_id, seeded.teamId);
    assert.equal(group.user_call_name, 'Captain');
    assert.equal(group.repository, '/repos/blue');
    assert.equal(group.default_branch, 'main');
    // Two text roots, one reply and one interaction card are all project messages.
    assert.equal(group.message_count, 4);
    assert.equal(group.conversation_kind, 'group');
    assert.equal(group.active_branch_id, seeded.branchId);
    assert.equal(group.branch_revision, 1);

    // 2. queries/GetMembersAsync(System.Guid) reads the seeded member.
    const members = await postRpc('queries', 'GetMembersAsync(System.Guid)', [seeded.projectId]);
    assert.equal(members.status, 200);
    const membersBody = json(members.text);
    const alice = membersBody.members.find((m) => m.agent_id === seeded.agentId);
    assert.ok(alice, 'seeded member must be visible');
    assert.equal(alice.name, 'Alice');

    // 3. queries/GetMemberStatusAsync(System.Guid,System.Guid) reads the running run + task title.
    const status = await postRpc(
      'queries',
      'GetMemberStatusAsync(System.Guid,System.Guid)',
      [seeded.projectId, seeded.agentId],
    );
    assert.equal(status.status, 200);
    const statusBody = json(status.text);
    assert.equal(statusBody.agent_id, seeded.agentId);
    assert.equal(statusBody.active_run_count, 1);
    assert.equal(statusBody.runs[0].run_id, seeded.runId);
    assert.equal(statusBody.runs[0].task_id, seeded.taskId);
    assert.equal(statusBody.runs[0].task_title, 'Blue Task');
    assert.equal(statusBody.runs[0].execution_state, 'running');

    // 4. admin/GetTeamsAsync() reads the seeded team.
    const teams = await postRpc('admin', 'GetTeamsAsync()', []);
    assert.equal(teams.status, 200);
    const teamsBody = json(teams.text);
    const blueTeam = teamsBody.teams.find((t) => t.team_id === seeded.teamId || t.id === seeded.teamId);
    assert.ok(blueTeam, 'seeded team must be visible');
    assert.equal(blueTeam.name, 'Blue Team');
    assert.equal(blueTeam.user_call_name, 'Captain');

    // 5. admin/GetArchivedProjectsAsync(System.Guid) reads the archived project.
    const archived = await postRpc('admin', 'GetArchivedProjectsAsync(System.Guid)', [seeded.teamId]);
    assert.equal(archived.status, 200);
    const archivedBody = json(archived.text);
    const oldBlue = archivedBody.projects.find((p) => p.project_id === seeded.archivedProjectId);
    assert.ok(oldBlue, 'seeded archived project must be visible');
    assert.equal(oldBlue.name, 'Old Blue');
    assert.equal(oldBlue.archived_at, '2026-01-15T00:00:00.000Z');

    // 6. queries/GetMessagesAsync reads the current branch and the desktop history-card envelope.
    const messages = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/rpc/queries',
      method: 'POST',
      headers: {
        ...sessionHeaders,
        [MESSAGE_RECEIPT_CONSTANTS.Header]: MESSAGE_RECEIPT_CONSTANTS.Version,
        [MESSAGE_RECEIPT_CONSTANTS.HistoryCardsHeader]: MESSAGE_RECEIPT_CONSTANTS.Version,
        [DESKTOP_CONSTANTS.ConversationFeaturesHeader]: '1',
        'Content-Type': 'application/json',
      },
      body: rpcBody('GetMessagesAsync(System.Guid,System.String,System.Nullable`1[System.Guid])', [
        seeded.projectId,
        null,
        null,
      ]),
    });
    assert.equal(messages.status, 200);
    const messagesBody = json(messages.text);
    assert.equal(messagesBody.desktop_receipt_version, '1');
    assert.equal(Array.isArray(messagesBody.data.items), true);
    const firstRoot = messagesBody.data.items.find((item) => item.message_id === seeded.firstMessageId);
    assert.ok(firstRoot, 'seeded root must be readable through the worker');
    assert.equal(firstRoot.reply_count, 1);
    const cardItem = messagesBody.data.items.find((item) => item.message_id === seeded.cardMessageId);
    assert.ok(cardItem, 'seeded card message must be readable through the worker');
    assert.equal(cardItem.interaction_id, seeded.interactionId);
    assert.equal(messagesBody.history_cards[seeded.cardMessageId].version, 7);
    assert.equal(messagesBody.history_cards[seeded.cardMessageId].state, 'answered');
    assert.equal(messagesBody.history_cards[seeded.cardMessageId].response.text, 'Fixed answer');
    // C# emits the SQLite long as an exact JSON integer; the raw text must not be rounded.
    assert.equal(
      messages.text.includes('"byte_size":9007199254740993'),
      true,
      'large attachment byte_size must stay an exact JSON integer token',
    );

    // 7. admin/GetTeamAgentsAsync(System.Guid) reads the non-empty team friend list and enforces display metadata gating.
    const teamAgentsLegacy = await postRpc('admin', 'GetTeamAgentsAsync(System.Guid)', [seeded.teamId]);
    assert.equal(teamAgentsLegacy.status, 200);
    const teamAgentsLegacyBody = json(teamAgentsLegacy.text);
    assert.deepEqual(
      teamAgentsLegacyBody.agents.map((item) => item.name),
      ['Alice', 'Bob'],
    );
    const aliceTeamAgent = teamAgentsLegacyBody.agents[0];
    assert.equal(aliceTeamAgent.agent_id, seeded.agentId);
    assert.equal(aliceTeamAgent.team_id, seeded.teamId);
    assert.equal(aliceTeamAgent.role, 'developer');
    assert.equal(aliceTeamAgent.role_display_name, '开发者');
    assert.equal(aliceTeamAgent.show_thoughts, false);
    assert.equal(aliceTeamAgent.active_connector_count, 1);
    assert.equal(aliceTeamAgent.connector_last_seen_at, '2026-01-01T00:05:00.000Z');
    assert.deepEqual(aliceTeamAgent.lifetime_cost.estimate.amounts, [{ currency: 'USD', amount: '1.25' }]);
    assert.equal(aliceTeamAgent.quota.sources.length, 1);
    assert.equal(aliceTeamAgent.quota.sources[0].connector_id, seeded.connectorId);
    assert.equal(Object.hasOwn(aliceTeamAgent.quota.sources[0].snapshot.meters[0], 'label_key'), false);

    const teamAgentsModern = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/rpc/admin',
      method: 'POST',
      headers: {
        ...sessionHeaders,
        [DESKTOP_CONSTANTS.ReceiverDisplayMetadataHeader]: DESKTOP_CONSTANTS.Version,
        'Content-Type': 'application/json',
      },
      body: rpcBody('GetTeamAgentsAsync(System.Guid)', [seeded.teamId]),
    });
    assert.equal(teamAgentsModern.status, 200);
    const modernMeter = json(teamAgentsModern.text).agents[0].quota.sources[0].snapshot.meters[0];
    assert.equal(modernMeter.label_key, 'weekly');
    assert.equal(modernMeter.label_subject, 'codex');

    const missingTeam = await postRpc('admin', 'GetTeamAgentsAsync(System.Guid)', [crypto.randomUUID()]);
    assert.equal(missingTeam.status, 404);
    assert.equal(json(missingTeam.text).error.code, 'NOT_FOUND');

    // 8. admin/GetTeamConnectorsAsync(System.Guid) reads tokens, online lease, endpoint profile, and workflow gating.
    const teamConnectorsLegacy = await postRpc('admin', 'GetTeamConnectorsAsync(System.Guid)', [seeded.teamId]);
    assert.equal(teamConnectorsLegacy.status, 200);
    const legacyConnectors = json(teamConnectorsLegacy.text).connectors;
    assert.equal(legacyConnectors.length, 1);
    assert.equal(legacyConnectors[0].connector_id, seeded.connectorId);
    assert.equal(legacyConnectors[0].agent_id, seeded.agentId);
    assert.equal(legacyConnectors[0].agent_name, 'Alice');
    assert.equal(legacyConnectors[0].display_name, 'Alice Workstation');
    assert.equal(legacyConnectors[0].active_token_count, 1);
    assert.equal(legacyConnectors[0].is_receiver_online, true);
    assert.equal(Object.hasOwn(legacyConnectors[0], 'can_invite'), false);
    assert.equal(Object.hasOwn(legacyConnectors[0], 'receiver_pending'), false);

    const teamConnectorsWorkflow = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/rpc/admin',
      method: 'POST',
      headers: {
        ...sessionHeaders,
        [DESKTOP_CONSTANTS.ReceiverGroupWorkflowsHeader]: DESKTOP_CONSTANTS.Version,
        'Content-Type': 'application/json',
      },
      body: rpcBody('GetTeamConnectorsAsync(System.Guid)', [seeded.teamId]),
    });
    assert.equal(teamConnectorsWorkflow.status, 200);
    const workflowConnectors = json(teamConnectorsWorkflow.text).connectors;
    assert.equal(workflowConnectors[0].receiver_pending, false);
    assert.equal(workflowConnectors[0].can_invite, true);
    assert.equal(workflowConnectors[0].receiver_default_workspace, 'D:\\Work\\Blue');
    assert.equal(workflowConnectors[0].receiver_path_kind, 'windows');
    assert.deepEqual(workflowConnectors[0].receiver_browse_roots, ['D:\\Work']);
    assert.equal(workflowConnectors[0].receiver_device_fingerprint, 'fp-blue-1');

    const missingConnectorsTeam = await postRpc('admin', 'GetTeamConnectorsAsync(System.Guid)', [crypto.randomUUID()]);
    assert.equal(missingConnectorsTeam.status, 404);
    assert.equal(json(missingConnectorsTeam.text).error.code, 'NOT_FOUND');

    // 9. queries/GetSnapshotAsync(System.Guid) reads snapshot state, capability trims, and 404 for unknown project.
    const snapshotLegacy = await postRpc('queries', 'GetSnapshotAsync(System.Guid)', [seeded.projectId]);
    assert.equal(snapshotLegacy.status, 200);
    const snapshotLegacyBody = json(snapshotLegacy.text);
    assert.equal(snapshotLegacyBody.project.project_id, seeded.projectId);
    assert.equal(snapshotLegacyBody.project.name, 'Blue Group');
    assert.equal(Object.hasOwn(snapshotLegacyBody.project, 'receivers_locked'), false);
    assert.equal(
      snapshotLegacyBody.members.some((item) => item.agent_id === seeded.agentId && item.name === 'Alice'),
      true,
    );
    assert.equal(
      snapshotLegacyBody.tasks.some((item) => item.task_id === seeded.taskId && item.title === 'Blue Task'),
      true,
    );
    assert.equal(
      snapshotLegacyBody.recent_messages.some((item) => item.message_id === seeded.firstMessageId),
      true,
    );
    assert.equal(
      snapshotLegacy.text.includes('"byte_size":9007199254740993'),
      true,
      'snapshot recent attachment byte_size must preserve exact integer token',
    );
    assert.equal(
      Object.hasOwn(snapshotLegacyBody.members[0].quota.sources[0].snapshot.meters[0], 'label_key'),
      false,
    );
    assert.equal(Array.isArray(snapshotLegacyBody.active_runs), true);
    assert.equal(Array.isArray(snapshotLegacyBody.active_receiver_turns), true);
    assert.equal(snapshotLegacyBody.usage.scope, 'project');
    assert.equal(snapshotLegacyBody.usage.scope_id, seeded.projectId);
    assert.equal(typeof snapshotLegacyBody.event_cursor, 'number');

    const snapshotModern = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/rpc/queries',
      method: 'POST',
      headers: {
        ...sessionHeaders,
        [DESKTOP_CONSTANTS.ReceiverGroupWorkflowsHeader]: DESKTOP_CONSTANTS.Version,
        [DESKTOP_CONSTANTS.ConversationFeaturesHeader]: '1',
        [DESKTOP_CONSTANTS.ReceiverDisplayMetadataHeader]: DESKTOP_CONSTANTS.Version,
        'Content-Type': 'application/json',
      },
      body: rpcBody('GetSnapshotAsync(System.Guid)', [seeded.projectId]),
    });
    assert.equal(snapshotModern.status, 200);
    const snapshotModernBody = json(snapshotModern.text);
    assert.equal(
      snapshotModernBody.members[0].quota.sources[0].snapshot.meters[0].label_key,
      'weekly',
    );
    assert.equal(Object.hasOwn(snapshotModernBody.project, 'receivers_locked'), false);

    const missingSnapshot = await postRpc('queries', 'GetSnapshotAsync(System.Guid)', [crypto.randomUUID()]);
    assert.equal(missingSnapshot.status, 404);
    assert.equal(json(missingSnapshot.text).error.code, 'NOT_FOUND');

    // Allowlisted-but-unmigrated method stays explicitly unsupported (no silent handler).
    const unsupported = await postRpc(
      'queries',
      'GetBranchMembersAsync(System.Guid,System.Guid)',
      [seeded.projectId, crypto.randomUUID()],
    );
    assert.equal(unsupported.status, 422);
    assert.equal(json(unsupported.text).error.code, 'UNSUPPORTED_CAPABILITY');

    const released = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/session',
      method: 'DELETE',
      headers: sessionHeaders,
    });
    assert.equal(released.status, 200);
    assert.deepEqual(json(released.text), {});

    // Normal stdin-EOF shutdown must exit 0 and release the tenant instance lock.
    const firstExit = await stopChild(child);
    child = null;
    assert.equal(firstExit, 0, 'worker should exit normally after stdin EOF');

    // Restart on the same data dir + token: identity and seeded rows are reused, same instance.
    ({ child, address, worker, stderrWatch } = await spawnWorker());
    const secondReady = await waitForReady(worker, child, stderrWatch);
    assert.equal(secondReady.tenant_id, tenantId);
    assert.equal(secondReady.client_id, clientId);
    assert.equal(secondReady.hub_instance_id, firstInstanceId);

    const restartedHeaders = {
      [DESKTOP_CONSTANTS.VersionHeader]: DESKTOP_CONSTANTS.Version,
      [DESKTOP_CONSTANTS.ClientIdHeader]: clientId,
      [DESKTOP_CONSTANTS.SessionHeader]: crypto.randomUUID(),
    };
    const restartedProjects = await pinnedRequest({
      address,
      agent,
      internalKey: workerKey,
      requestPath: '/desktop/v1/rpc/queries',
      method: 'POST',
      headers: { ...restartedHeaders, 'Content-Type': 'application/json' },
      body: rpcBody('GetProjectsAsync(System.Boolean)', [true]),
    });
    assert.equal(restartedProjects.status, 200);
    assert.equal(
      json(restartedProjects.text).projects.some((p) => p.project_id === seeded.projectId),
      true,
      'seeded project must survive a worker restart',
    );

    const secondExit = await stopChild(child);
    child = null;
    assert.equal(secondExit, 0);
  } finally {
    agent.destroy();
    if (child !== null) await stopChild(child);
    fs.rmSync(tempDir, { recursive: true, force: true });
  }
});
