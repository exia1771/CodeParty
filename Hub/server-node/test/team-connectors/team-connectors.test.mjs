/**
 * Standalone RPC & SQLite unit/integration tests for `src/queries/team-connectors/`
 * (`admin/GetTeamConnectorsAsync(System.Guid)`), covering authorization, team existence,
 * branch-clone exclusion, UTF-8 BINARY (agent.name, connector.entry_type) sorting,
 * active access token counting, receiver leases, receiver endpoint profiles, 90-second
 * legacy presence fallback, `ReceiverGroupWorkflows` capability projection, tenant error
 * mapping, and historical SQLite schema compatibility.
 */
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import test from 'node:test';

import { createAdminPrincipal, createExecutionPrincipal, PRINCIPAL_KIND } from '../../src/commands/principal.mjs';
import { DESKTOP_PROTOCOL } from '../../src/contracts/constants.mjs';
import { BUSINESS_ERROR_CODES } from '../../src/contracts/errors.mjs';
import { createDesktopHttpAdapter, createDesktopSessionRegistry } from '../../src/desktop/http/index.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';
import {
  createTeamConnectorsDesktopHandlers,
  createTeamConnectorsQueryService,
} from '../../src/queries/team-connectors/index.mjs';
import { EMPTY_GUID, applyMigrations } from '../../src/storage/migrations/index.mjs';
import { WorkerStorageRuntime } from '../../src/storage/runtime/index.mjs';
import { resolveSecurityBackend, TenantRuntimeError } from '../../src/tenant/index.mjs';

const hostSecuritySupported = Boolean(resolveSecurityBackend()?.supported);

const ADMIN = createAdminPrincipal({ principalId: 'desktop-admin' });

const DESKTOP_IDENTITY = Object.freeze({
  tenantId: '55555555-5555-5555-5555-555555555555',
  clientId: '11111111-1111-1111-1111-111111111111',
});

function createStorageOptions(extra = {}) {
  return {
    acquireLock: hostSecuritySupported,
    ...(hostSecuritySupported ? {} : { windowsBackendAvailable: false }),
    ...extra,
  };
}

async function withIsolatedRuntime(fn, runtimeOptions = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-team-conns-'));
  const runtime = new WorkerStorageRuntime({
    dataDir: dir,
    tenantId: crypto.randomUUID(),
    ...createStorageOptions(runtimeOptions),
  });
  try {
    await runtime.start();
    return await fn({ dir, runtime });
  } finally {
    await runtime.close();
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

async function withHistoricalRuntime(targetMigrationId, seedFn, fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-team-conns-hist-'));
  const dbPath = path.join(dir, 'harnesshub.db');

  const rawDb = new DatabaseSync(dbPath);
  try {
    rawDb.exec('PRAGMA foreign_keys = ON;');
    applyMigrations(rawDb, { targetMigrationId });
    seedFn(rawDb);
  } finally {
    rawDb.close();
  }

  async function withUnupgradedRead(readFn) {
    const db = new DatabaseSync(dbPath, { readOnly: true });
    try {
      return await readFn(db, { signal: new AbortController().signal, assertReadable() {} });
    } finally {
      db.close();
    }
  }

  try {
    return await fn({
      unupgradedStorage: { withRead: withUnupgradedRead },
      async openUpgradedRuntime() {
        const runtime = new WorkerStorageRuntime({
          dataDir: dir,
          tenantId: crypto.randomUUID(),
          ...createStorageOptions({ backupBeforeUpgrade: false }),
        });
        await runtime.start();
        return runtime;
      },
    });
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

function seedTeam(db, {
  id = crypto.randomUUID(),
  name = 'Synthetic Team',
  created_at = '2026-01-01T00:00:00.000Z',
  user_call_name = null,
} = {}) {
  db.prepare('INSERT INTO teams (id, name, created_at, user_call_name) VALUES (?, ?, ?, ?)').run(
    id,
    name,
    created_at,
    user_call_name,
  );
  return id;
}

function seedAgent(db, {
  id = crypto.randomUUID(),
  team_id,
  name = 'Agent',
  role = 'developer',
  responsibilities = 'Ship reliably',
  avatar_ref = null,
  permissions = ['messages.send'],
  archived = 0,
  show_thoughts = 1,
  version = 1,
} = {}) {
  db.prepare(
    'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, show_thoughts, version) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(id, team_id, name, role, responsibilities, avatar_ref, JSON.stringify(permissions), archived, show_thoughts, version);
  return id;
}

function seedConnector(db, {
  id = crypto.randomUUID(),
  agent_id,
  project_allowlist = [],
  entry_type = 'cli',
  capabilities = ['chat'],
  harness_name = 'codex',
  harness_version = '1.2.3',
  display_name = null,
  local_workspace_root = null,
  last_seen_at = null,
  revoked_at = null,
} = {}) {
  db.prepare(
    'INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, harness_version, display_name, local_workspace_root, last_seen_at, revoked_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    id,
    agent_id,
    JSON.stringify(project_allowlist),
    entry_type,
    JSON.stringify(capabilities),
    harness_name,
    harness_version,
    display_name,
    local_workspace_root,
    last_seen_at,
    revoked_at,
  );
  return id;
}

function seedAccessToken(db, {
  id = crypto.randomUUID(),
  connector_id,
  token_digest = crypto.randomBytes(32).toString('hex'),
  expires_at = null,
  revoked_at = null,
} = {}) {
  db.prepare(
    'INSERT INTO access_tokens (id, connector_id, token_digest, expires_at, revoked_at) VALUES (?, ?, ?, ?, ?)',
  ).run(id, connector_id, token_digest, expires_at, revoked_at);
  return id;
}

function seedLease(db, {
  connector_id,
  installation_id = crypto.randomUUID(),
  receiver_instance_id = crypto.randomUUID(),
  lease_expires_at,
  instance_started_at = '2026-02-01T09:00:00.000Z',
  max_seq = 1,
  updated_at = '2026-02-01T09:30:00.000Z',
} = {}) {
  db.prepare(
    'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?)',
  ).run(connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at);
}

function seedEndpoint(db, {
  connector_id,
  installation_id = null,
  receiver_instance_id = null,
  display_name = null,
  default_workspace = null,
  path_kind = null,
  device_fingerprint = null,
  browse_roots = [],
} = {}) {
  db.prepare(
    'INSERT INTO receiver_endpoints (connector_id, installation_id, receiver_instance_id, display_name, default_workspace, path_kind, device_fingerprint, browse_roots_json) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    connector_id,
    installation_id,
    receiver_instance_id,
    display_name,
    default_workspace,
    path_kind,
    device_fingerprint,
    JSON.stringify(browse_roots),
  );
}

async function httpJson(server, method, requestPath, { headers = {}, body = undefined } = {}) {
  const address = server.address();
  const payload = body === undefined ? undefined : JSON.stringify(body);
  return new Promise((resolve, reject) => {
    const req = http.request(
      {
        host: '127.0.0.1',
        port: address.port,
        path: requestPath,
        method,
        headers: {
          connection: 'close',
          ...headers,
          ...(payload !== undefined ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(payload) } : {}),
        },
      },
      (res) => {
        const chunks = [];
        res.on('data', (chunk) => chunks.push(chunk));
        res.on('end', () => {
          const text = Buffer.concat(chunks).toString('utf8');
          resolve({ status: res.statusCode, body: text ? JSON.parse(text) : null });
        });
      },
    );
    req.on('error', reject);
    if (payload !== undefined) req.write(payload);
    req.end();
  });
}

test('getTeamConnectors enforces desktop admin authorization and validates team existence', async () => {
  await withIsolatedRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => {
      const emptyTeamId = seedTeam(db, { name: 'Empty Team' });
      const populatedTeamId = seedTeam(db, { name: 'Populated Team' });
      const agentId = seedAgent(db, { team_id: populatedTeamId, name: 'ConnectorOwner' });
      const connectorId = seedConnector(db, { agent_id: agentId });
      return { emptyTeamId, populatedTeamId, agentId, connectorId };
    });

    const service = createTeamConnectorsQueryService({ storage: runtime });

    await assert.rejects(
      () => service.getTeamConnectors(seeded.populatedTeamId),
      (err) => err.code === BUSINESS_ERROR_CODES.Unauthenticated && err.httpStatus === 401,
    );

    const connectorPrincipal = createExecutionPrincipal({
      kind: PRINCIPAL_KIND.Connector,
      principalId: crypto.randomUUID(),
      agentId: seeded.agentId,
      connectorId: seeded.connectorId,
    });
    await assert.rejects(
      () => service.getTeamConnectors(seeded.populatedTeamId, { principal: connectorPrincipal }),
      (err) => err.code === BUSINESS_ERROR_CODES.Forbidden
        && err.httpStatus === 403
        && err.message === 'Administration is available only inside the desktop host.',
    );

    const receiverCred = createExecutionPrincipal({
      kind: PRINCIPAL_KIND.ReceiverCredential,
      principalId: crypto.randomUUID(),
    });
    await assert.rejects(
      () => service.getTeamConnectors(seeded.populatedTeamId, { principal: receiverCred }),
      (err) => err.code === BUSINESS_ERROR_CODES.Forbidden && err.httpStatus === 403,
    );

    for (const badTeamId of [crypto.randomUUID(), EMPTY_GUID, 'not-a-guid']) {
      await assert.rejects(
        () => service.getTeamConnectors(badTeamId, { principal: ADMIN }),
        (err) => err.code === BUSINESS_ERROR_CODES.NotFound && err.httpStatus === 404,
      );
    }

    const emptyResult = await service.getTeamConnectors(seeded.emptyTeamId, { principal: ADMIN });
    assert.deepStrictEqual(emptyResult, { connectors: [] });
  });
});

test('getTeamConnectors excludes branch clones, sorts (agent.name, entry_type) in UTF-8 order, and computes tokens, leases, legacy presence, and endpoint profiles', async () => {
  await withIsolatedRuntime(async ({ runtime }) => {
    const nowIso = '2026-02-01T10:00:00.000Z';
    const nowMs = Date.parse(nowIso);

    const ids = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'Main Team' });
      const otherTeamId = seedTeam(db, { name: 'Foreign Team' });
      const projectA = crypto.randomUUID();
      const projectB = crypto.randomUUID();

      const alphaAgent = seedAgent(db, { team_id: teamId, name: 'Alpha' });
      const lowerAgent = seedAgent(db, { team_id: teamId, name: 'alpha' });
      const emojiAgent = seedAgent(db, { team_id: teamId, name: '😀-test' });
      const fullwidthAgent = seedAgent(db, { team_id: teamId, name: 'Ａ-test' });
      const cloneAgent = seedAgent(db, { team_id: teamId, name: 'Alpha-clone' });
      const foreignAgent = seedAgent(db, { team_id: otherTeamId, name: 'Outsider' });

      // 1. Alpha / entry_type='zeta' -> paired receiver_endpoint + matching live lease + 2 valid tokens (+08:00 expiry)
      const alphaZetaInstall = crypto.randomUUID();
      const alphaZetaInst = crypto.randomUUID();
      const alphaZeta = seedConnector(db, {
        agent_id: alphaAgent,
        entry_type: 'zeta',
        project_allowlist: [projectB, projectA],
        capabilities: ['chat', 'files'],
        harness_name: 'codex',
        harness_version: '2.0.0',
        display_name: null, // fallback to endpoint.display_name
        local_workspace_root: 'D:\\Repos\\Alpha',
        last_seen_at: '2026-02-01T17:58:00.000+08:00', // 09:58:00.000Z
      });
      seedEndpoint(db, {
        connector_id: alphaZeta,
        installation_id: alphaZetaInstall,
        receiver_instance_id: alphaZetaInst,
        display_name: 'Workstation Alpha',
        default_workspace: 'D:\\Repos\\Alpha',
        path_kind: 'windows',
        device_fingerprint: 'fp-alpha-1',
        browse_roots: ['D:\\Repos', 'C:\\Shared'],
      });
      seedLease(db, {
        connector_id: alphaZeta,
        installation_id: alphaZetaInstall,
        receiver_instance_id: alphaZetaInst,
        lease_expires_at: '2026-02-01T10:02:00.000Z',
      });
      seedAccessToken(db, { connector_id: alphaZeta, expires_at: null });
      seedAccessToken(db, { connector_id: alphaZeta, expires_at: '2026-02-01T18:05:00.000+08:00' }); // valid
      seedAccessToken(db, { connector_id: alphaZeta, expires_at: nowIso }); // exact boundary -> expired
      seedAccessToken(db, { connector_id: alphaZeta, expires_at: '2026-02-01T09:59:59.000Z' }); // past
      seedAccessToken(db, { connector_id: alphaZeta, expires_at: null, revoked_at: '2026-02-01T09:00:00.000Z' }); // revoked

      // 2. Alpha / entry_type='alpha' -> sorts BEFORE 'zeta'; no endpoint, live lease, 0 active tokens => online=true, can_invite=false
      const alphaAlpha = seedConnector(db, {
        agent_id: alphaAgent,
        entry_type: 'alpha',
        harness_name: 'claude',
        display_name: 'Custom Alpha Display',
        last_seen_at: '2026-02-01T09:50:00.000Z',
      });
      seedLease(db, {
        connector_id: alphaAlpha,
        lease_expires_at: '2026-02-01T10:03:00.000Z',
      });
      seedAccessToken(db, { connector_id: alphaAlpha, expires_at: nowIso }); // exact boundary -> 0 valid tokens

      // 3. lowerAgent ('alpha') / 'legacy-90s' -> no endpoint, no lease, seen 30s ago (<90s), 1 valid token => online=false, can_invite=true
      const lowerLegacyOk = seedConnector(db, {
        agent_id: lowerAgent,
        entry_type: 'legacy-90s',
        last_seen_at: '2026-02-01T09:59:30.000Z',
      });
      seedAccessToken(db, { connector_id: lowerLegacyOk, expires_at: '2026-02-01T10:10:00.000Z' });

      // 4. lowerAgent ('alpha') / 'legacy-boundary' -> no endpoint, no lease, seen exact 90s ago, 1 valid token => online=false, can_invite=false
      const lowerLegacyBoundary = seedConnector(db, {
        agent_id: lowerAgent,
        entry_type: 'legacy-boundary',
        last_seen_at: '2026-02-01T09:58:30.000Z',
      });
      seedAccessToken(db, { connector_id: lowerLegacyBoundary, expires_at: null });

      // 5. lowerAgent ('alpha') / 'pending-ep' -> endpoint with installation_id=null => receiver_pending=true, online=false, can_invite=false
      const lowerPending = seedConnector(db, {
        agent_id: lowerAgent,
        entry_type: 'pending-ep',
        display_name: 'Explicit Name',
      });
      seedEndpoint(db, {
        connector_id: lowerPending,
        installation_id: null,
        receiver_instance_id: null,
        display_name: 'Ignored Endpoint Display',
        default_workspace: '/srv/work',
        path_kind: 'linux',
        browse_roots: ['/srv'],
      });
      seedLease(db, { connector_id: lowerPending, lease_expires_at: '2026-02-01T10:05:00.000Z' });
      seedAccessToken(db, { connector_id: lowerPending });

      // 6. fullwidthAgent ('Ａ-test') / 'mismatch-revoked' -> endpoint instance mismatch OR revoked => online=false, can_invite=false, active_token_count still counted
      const fullwidthMismatch = seedConnector(db, {
        agent_id: fullwidthAgent,
        entry_type: 'mismatch-ep',
        revoked_at: '2026-02-01T09:59:00.000Z',
      });
      seedEndpoint(db, {
        connector_id: fullwidthMismatch,
        installation_id: crypto.randomUUID(),
        receiver_instance_id: crypto.randomUUID(),
        device_fingerprint: 'fp-mismatch',
      });
      seedLease(db, {
        connector_id: fullwidthMismatch,
        installation_id: crypto.randomUUID(),
        receiver_instance_id: crypto.randomUUID(),
        lease_expires_at: '2026-02-01T10:05:00.000Z',
      });
      seedAccessToken(db, { connector_id: fullwidthMismatch, expires_at: null });

      // 7. emojiAgent ('😀-test') -> must sort AFTER Ａ-test in SQLite UTF-8 BINARY order
      const emojiConn = seedConnector(db, {
        agent_id: emojiAgent,
        entry_type: 'cli',
      });
      seedLease(db, {
        connector_id: emojiConn,
        lease_expires_at: nowIso, // exact lease boundary -> online=false
      });
      seedAccessToken(db, { connector_id: emojiConn, expires_at: null });

      // Clone & foreign connectors must NOT appear
      const projId = crypto.randomUUID();
      const branchId = crypto.randomUUID();
      const midSource = crypto.randomUUID();
      const midClone = crypto.randomUUID();
      const cloneConn = seedConnector(db, { agent_id: cloneAgent, entry_type: 'clone' });
      const foreignConn = seedConnector(db, { agent_id: foreignAgent, entry_type: 'foreign' });

      db.prepare(
        'INSERT INTO projects (id, team_id, name, conversation_kind, dispatch_paused, execution_approval, review_policy, version, created_at, active_branch_id, branch_revision) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(projId, teamId, 'Clone Group', 'group', 0, 'not_required', 'flexible', 1, '2026-02-01T00:00:00.000Z', branchId, 0);
      db.prepare(
        'INSERT INTO friend_clones (agent_id, team_id, project_id, branch_id, source_agent_id, source_connector_id, source_membership_id, clone_connector_id, clone_membership_id, created_by_membership_id, created_by_agent_id, created_at, start_state, start_detail, launch_expires_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(cloneAgent, teamId, projId, branchId, alphaAgent, alphaZeta, midSource, cloneConn, midClone, midSource, alphaAgent, '2026-02-01T09:00:00.000Z', 'ready', 'ok', '2026-02-01T12:00:00.000Z');

      return {
        teamId,
        alphaAgent,
        lowerAgent,
        fullwidthAgent,
        emojiAgent,
        alphaAlpha,
        alphaZeta,
        lowerLegacyBoundary,
        lowerLegacyOk,
        lowerPending,
        fullwidthMismatch,
        emojiConn,
        cloneConn,
        foreignConn,
        projectA,
        projectB,
      };
    });

    const service = createTeamConnectorsQueryService({ storage: runtime, clock: { utcNowMs: () => nowMs } });
    const result = await service.getTeamConnectors(ids.teamId, { principal: ADMIN });

    assert.deepStrictEqual(
      result.connectors.map((c) => `${c.agent_name}:${c.entry_type}`),
      [
        'Alpha:alpha',
        'Alpha:zeta',
        'alpha:legacy-90s',
        'alpha:legacy-boundary',
        'alpha:pending-ep',
        'Ａ-test:mismatch-ep',
        '😀-test:cli',
      ],
    );
    assert.equal(
      result.connectors.some((c) => c.connector_id === ids.cloneConn || c.connector_id === ids.foreignConn),
      false,
    );

    const [cAlphaAlpha, cAlphaZeta, cLegacy90, cLegacyBound, cPending, cMismatch, cEmoji] = result.connectors;

    assert.deepStrictEqual(cAlphaAlpha, {
      connector_id: ids.alphaAlpha,
      agent_id: ids.alphaAgent,
      entry_type: 'alpha',
      project_allowlist: [],
      capabilities: ['chat'],
      revoked_at: null,
      last_seen_at: '2026-02-01T09:50:00.000Z',
      active_token_count: 0,
      agent_name: 'Alpha',
      harness_name: 'claude',
      harness_version: '1.2.3',
      display_name: 'Custom Alpha Display',
      local_workspace_root: null,
      is_receiver_online: true,
      receiver_pending: false,
      can_invite: false,
      receiver_default_workspace: null,
      receiver_path_kind: null,
      receiver_browse_roots: [],
      receiver_device_fingerprint: null,
    });

    assert.deepStrictEqual(cAlphaZeta, {
      connector_id: ids.alphaZeta,
      agent_id: ids.alphaAgent,
      entry_type: 'zeta',
      project_allowlist: [ids.projectB, ids.projectA],
      capabilities: ['chat', 'files'],
      revoked_at: null,
      last_seen_at: '2026-02-01T09:58:00.000Z',
      active_token_count: 2,
      agent_name: 'Alpha',
      harness_name: 'codex',
      harness_version: '2.0.0',
      display_name: 'Workstation Alpha',
      local_workspace_root: 'D:\\Repos\\Alpha',
      is_receiver_online: true,
      receiver_pending: false,
      can_invite: true,
      receiver_default_workspace: 'D:\\Repos\\Alpha',
      receiver_path_kind: 'windows',
      receiver_browse_roots: ['D:\\Repos', 'C:\\Shared'],
      receiver_device_fingerprint: 'fp-alpha-1',
    });

    assert.equal(cLegacy90.is_receiver_online, false);
    assert.equal(cLegacy90.can_invite, true);
    assert.equal(cLegacyBound.is_receiver_online, false);
    assert.equal(cLegacyBound.can_invite, false);

    assert.equal(cPending.display_name, 'Explicit Name');
    assert.equal(cPending.receiver_pending, true);
    assert.equal(cPending.is_receiver_online, false);
    assert.equal(cPending.can_invite, false);
    assert.deepStrictEqual(cPending.receiver_browse_roots, ['/srv']);

    assert.equal(cMismatch.revoked_at, '2026-02-01T09:59:00.000Z');
    assert.equal(cMismatch.active_token_count, 1);
    assert.equal(cMismatch.is_receiver_online, false);
    assert.equal(cMismatch.can_invite, false);
    assert.equal(cMismatch.receiver_device_fingerprint, 'fp-mismatch');

    assert.equal(cEmoji.is_receiver_online, false);
    assert.equal(cEmoji.can_invite, false);
  });
});

test('Desktop RPC dispatcher & HTTP adapter enforce ReceiverGroupWorkflows projection, error codes, and TenantRuntimeError mapping', async () => {
  await withIsolatedRuntime(async ({ runtime }) => {
    const nowMs = Date.parse('2026-02-01T10:00:00.000Z');
    const seeded = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'HTTP Team' });
      const agentId = seedAgent(db, { team_id: teamId, name: 'Worker' });
      const installId = crypto.randomUUID();
      const instanceId = crypto.randomUUID();
      const connectorId = seedConnector(db, {
        agent_id: agentId,
        harness_name: 'codex',
        display_name: 'Desktop Node',
        local_workspace_root: 'D:\\Work',
      });
      seedAccessToken(db, { connector_id: connectorId });
      seedLease(db, {
        connector_id: connectorId,
        installation_id: installId,
        receiver_instance_id: instanceId,
        lease_expires_at: '2026-02-01T10:05:00.000Z',
      });
      seedEndpoint(db, {
        connector_id: connectorId,
        installation_id: installId,
        receiver_instance_id: instanceId,
        default_workspace: 'D:\\Work',
        path_kind: 'windows',
        device_fingerprint: 'fp-http-1',
        browse_roots: ['D:\\'],
      });
      return { teamId, agentId, connectorId };
    });

    const service = createTeamConnectorsQueryService({ storage: runtime, clock: { utcNowMs: () => nowMs } });
    const handlers = createTeamConnectorsDesktopHandlers({ service });
    const dispatcher = createDesktopRpcDispatcher({ handlers });

    const unauth = await dispatcher.dispatchRaw(
      'admin',
      JSON.stringify({ method: 'GetTeamConnectorsAsync(System.Guid)', arguments: [seeded.teamId] }),
      { requestId: 'req-unauth' },
    );
    assert.equal(unauth.status, 401);
    assert.equal(unauth.body.error.code, BUSINESS_ERROR_CODES.Unauthenticated);

    const connectorPrincipal = createExecutionPrincipal({
      kind: PRINCIPAL_KIND.Connector,
      principalId: crypto.randomUUID(),
      agentId: seeded.agentId,
      connectorId: seeded.connectorId,
    });
    const forbidden = await dispatcher.dispatchRaw(
      'admin',
      JSON.stringify({ method: 'GetTeamConnectorsAsync(System.Guid)', arguments: [seeded.teamId] }),
      { requestId: 'req-forbidden', principal: connectorPrincipal },
    );
    assert.equal(forbidden.status, 403);
    assert.equal(forbidden.body.error.code, BUSINESS_ERROR_CODES.Forbidden);

    const badGuid = await dispatcher.dispatchRaw(
      'admin',
      JSON.stringify({ method: 'GetTeamConnectorsAsync(System.Guid)', arguments: ['not-a-guid'] }),
      { requestId: 'req-bad-guid', identity: DESKTOP_IDENTITY },
    );
    assert.equal(badGuid.status, 422);
    assert.equal(badGuid.body.error.code, BUSINESS_ERROR_CODES.ValidationError);

    const missingTeam = await dispatcher.dispatchRaw(
      'admin',
      JSON.stringify({ method: 'GetTeamConnectorsAsync(System.Guid)', arguments: [crypto.randomUUID()] }),
      { requestId: 'req-missing-team', identity: DESKTOP_IDENTITY },
    );
    assert.equal(missingTeam.status, 404);
    assert.equal(missingTeam.body.error.code, BUSINESS_ERROR_CODES.NotFound);

    const adapter = createDesktopHttpAdapter({
      dispatcher,
      sessions: createDesktopSessionRegistry(),
      authorize: () => DESKTOP_IDENTITY,
      getMeta: () => ({
        product_name: 'Code Party',
        application_version: '0.2.0',
        contract_version: '1.0',
        server_time: '2026-02-01T10:00:00.000Z',
        entries: {},
        limits: {},
      }),
      getApplicationInfo: () => ({ product_name: 'Code Party', contract_version: '1.0' }),
    });
    const server = http.createServer(adapter.handleRequest);
    await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));

    const workflowFields = [
      'receiver_pending',
      'can_invite',
      'receiver_default_workspace',
      'receiver_path_kind',
      'receiver_browse_roots',
      'receiver_device_fingerprint',
    ];

    try {
      const baseHeaders = {
        [DESKTOP_PROTOCOL.headers.version]: DESKTOP_PROTOCOL.version,
        [DESKTOP_PROTOCOL.headers.session]: crypto.randomUUID(),
      };

      const legacyRes = await httpJson(server, 'POST', '/desktop/v1/rpc/admin', {
        headers: baseHeaders,
        body: { method: 'GetTeamConnectorsAsync(System.Guid)', arguments: [seeded.teamId] },
      });
      assert.equal(legacyRes.status, 200);
      assert.equal(legacyRes.body.connectors.length, 1);
      const legacyConn = legacyRes.body.connectors[0];
      assert.equal(legacyConn.is_receiver_online, true);
      assert.equal(legacyConn.active_token_count, 1);
      for (const field of workflowFields) {
        assert.equal(Object.hasOwn(legacyConn, field), false, `${field} must be omitted without ReceiverGroupWorkflows`);
      }

      const modernRes = await httpJson(server, 'POST', '/desktop/v1/rpc/admin', {
        headers: {
          ...baseHeaders,
          [DESKTOP_PROTOCOL.headers.receiverGroupWorkflows]: DESKTOP_PROTOCOL.version,
        },
        body: { method: 'GetTeamConnectorsAsync(System.Guid)', arguments: [seeded.teamId] },
      });
      assert.equal(modernRes.status, 200);
      const modernConn = modernRes.body.connectors[0];
      assert.equal(modernConn.receiver_pending, false);
      assert.equal(modernConn.can_invite, true);
      assert.equal(modernConn.receiver_default_workspace, 'D:\\Work');
      assert.equal(modernConn.receiver_path_kind, 'windows');
      assert.deepStrictEqual(modernConn.receiver_browse_roots, ['D:\\']);
      assert.equal(modernConn.receiver_device_fingerprint, 'fp-http-1');
    } finally {
      await new Promise((resolve) => server.close(resolve));
    }

    const failingDispatcher = createDesktopRpcDispatcher({
      handlers: createTeamConnectorsDesktopHandlers({
        service: createTeamConnectorsQueryService({
          storage: {
            async withRead() {
              throw new TenantRuntimeError(409, 'TENANT_LOCK_LOST', 'Tenant lock lost.');
            },
          },
        }),
      }),
    });
    const lockLost = await failingDispatcher.dispatchRaw(
      'admin',
      JSON.stringify({ method: 'GetTeamConnectorsAsync(System.Guid)', arguments: [seeded.teamId] }),
      { requestId: 'req-lock-lost', identity: DESKTOP_IDENTITY },
    );
    assert.equal(lockLost.status, 409);
    assert.equal(lockLost.body.error.code, 'TENANT_LOCK_LOST');
  });
});

test('getTeamConnectors supports un-upgraded historical SQLite schema (InitialCreate) and upgraded runtime', async () => {
  const teamId = crypto.randomUUID();
  const agentId = crypto.randomUUID();
  const connectorId = crypto.randomUUID();

  await withHistoricalRuntime(
    '20261021115849_InitialCreate',
    (db) => {
      db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(
        teamId,
        'Legacy Team',
        '2026-01-01T00:00:00.000Z',
      );
      db.prepare(
        'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(agentId, teamId, 'LegacyAgent', 'dev', 'Old schema support', null, '["messages.send"]', 0, 1);
      db.prepare(
        'INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, harness_version, last_seen_at, revoked_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(connectorId, agentId, '[]', 'cli', '["chat"]', 'codex', '0.9.0', '2026-02-01T09:59:30.000Z', null);
      db.prepare(
        'INSERT INTO access_tokens (id, connector_id, token_digest, expires_at, revoked_at) VALUES (?, ?, ?, ?, ?)',
      ).run(crypto.randomUUID(), connectorId, 'a'.repeat(64), null, null);
    },
    async ({ unupgradedStorage, openUpgradedRuntime }) => {
      const fixedNowMs = Date.parse('2026-02-01T10:00:00.000Z');
      const legacyService = createTeamConnectorsQueryService({
        storage: unupgradedStorage,
        clock: { utcNowMs: () => fixedNowMs },
      });
      const beforeUpgrade = await legacyService.getTeamConnectors(teamId, { principal: ADMIN });
      assert.deepStrictEqual(beforeUpgrade.connectors, [
        {
          connector_id: connectorId,
          agent_id: agentId,
          entry_type: 'cli',
          project_allowlist: [],
          capabilities: ['chat'],
          revoked_at: null,
          last_seen_at: '2026-02-01T09:59:30.000Z',
          active_token_count: 1,
          agent_name: 'LegacyAgent',
          harness_name: 'codex',
          harness_version: '0.9.0',
          display_name: null,
          local_workspace_root: null,
          is_receiver_online: false,
          receiver_pending: false,
          can_invite: true,
          receiver_default_workspace: null,
          receiver_path_kind: null,
          receiver_browse_roots: [],
          receiver_device_fingerprint: null,
        },
      ]);

      const upgraded = await openUpgradedRuntime();
      try {
        const upgradedService = createTeamConnectorsQueryService({
          storage: upgraded,
          clock: { utcNowMs: () => fixedNowMs },
        });
        const afterUpgrade = await upgradedService.getTeamConnectors(teamId, { principal: ADMIN });
        assert.deepStrictEqual(afterUpgrade, beforeUpgrade);
      } finally {
        await upgraded.close();
      }
    },
  );
});
