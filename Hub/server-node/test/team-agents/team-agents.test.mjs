/**
 * Standalone RPC & SQLite unit/integration tests for `src/queries/team-agents/`
 * (`admin/GetTeamAgentsAsync(System.Guid)`), covering authorization, team existence,
 * branch-clone exclusion, ordering, role display names, connector presence,
 * 10^12 lifetime cost arithmetic, quota sources & live leases, capability metadata
 * gating, tenant error mapping, and historical SQLite schema compatibility.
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
  createTeamAgentsDesktopHandlers,
  createTeamAgentsQueryService,
} from '../../src/queries/team-agents/index.mjs';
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
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-team-agents-'));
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
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-team-agents-hist-'));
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

function seedTeamRole(db, {
  team_id,
  role_key,
  display_name,
  prompt = 'Follow team conventions.',
  permissions = [],
  version = 1,
  created_at = '2026-01-01T00:00:00.000Z',
  updated_at = '2026-01-01T00:00:00.000Z',
} = {}) {
  db.prepare(
    'INSERT INTO team_roles (team_id, role_key, display_name, prompt, permissions, version, created_at, updated_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(team_id, role_key, display_name, prompt, JSON.stringify(permissions), version, created_at, updated_at);
}

function seedAgent(db, {
  id = crypto.randomUUID(),
  team_id,
  name = 'Agent',
  role = 'developer',
  responsibilities = 'Implement tasks cleanly',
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
  harness_name = 'codex',
  last_seen_at = null,
  revoked_at = null,
} = {}) {
  db.prepare(
    'INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, last_seen_at, revoked_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(id, agent_id, '[]', 'cli', '[]', harness_name, last_seen_at, revoked_at);
  return id;
}

function seedLease(db, {
  connector_id,
  lease_expires_at,
  installation_id = crypto.randomUUID(),
  receiver_instance_id = crypto.randomUUID(),
  instance_started_at = '2026-02-01T09:00:00.000Z',
  max_seq = 0,
  updated_at = '2026-02-01T09:30:00.000Z',
} = {}) {
  db.prepare(
    'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?)',
  ).run(connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at);
}

function seedCostScope(db, {
  connector_id,
  scope_id,
  agent_id,
  revision = 1,
  amounts = [],
  updated_at = '2026-02-01T09:40:00.000Z',
} = {}) {
  const estimate = {
    amounts,
    quality: amounts.length > 0 ? 'estimated' : 'unknown',
    completeness: amounts.length > 0 ? 'partial' : 'unknown',
    source: 'receiver.configured_prices',
  };
  db.prepare(
    'INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?)',
  ).run(connector_id, scope_id, agent_id, revision, JSON.stringify(estimate), updated_at);
}

function seedQuotaState(db, {
  connector_id,
  agent_id,
  observed_at,
  received_at,
  snapshot,
} = {}) {
  db.prepare(
    'INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) '
    + 'VALUES (?, ?, ?, ?, ?)',
  ).run(connector_id, agent_id, observed_at, JSON.stringify(snapshot), received_at);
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

test('getTeamAgents enforces desktop admin authorization and validates team existence', async () => {
  await withIsolatedRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => {
      const emptyTeamId = seedTeam(db, { name: 'Empty Team' });
      const populatedTeamId = seedTeam(db, { name: 'Populated Team' });
      const agentId = seedAgent(db, { team_id: populatedTeamId, name: 'ConnectorOwner' });
      const connectorId = seedConnector(db, { agent_id: agentId });
      return { emptyTeamId, populatedTeamId, agentId, connectorId };
    });

    const service = createTeamAgentsQueryService({ storage: runtime });

    await assert.rejects(
      () => service.getTeamAgents(seeded.populatedTeamId),
      (err) => err.code === BUSINESS_ERROR_CODES.Unauthenticated && err.httpStatus === 401,
    );

    const connectorPrincipal = createExecutionPrincipal({
      kind: PRINCIPAL_KIND.Connector,
      principalId: crypto.randomUUID(),
      agentId: seeded.agentId,
      connectorId: seeded.connectorId,
    });
    await assert.rejects(
      () => service.getTeamAgents(seeded.populatedTeamId, { principal: connectorPrincipal }),
      (err) => err.code === BUSINESS_ERROR_CODES.Forbidden
        && err.httpStatus === 403
        && err.message === 'Administration is available only inside the desktop host.',
    );

    const receiverCred = createExecutionPrincipal({
      kind: PRINCIPAL_KIND.ReceiverCredential,
      principalId: crypto.randomUUID(),
    });
    await assert.rejects(
      () => service.getTeamAgents(seeded.populatedTeamId, { principal: receiverCred }),
      (err) => err.code === BUSINESS_ERROR_CODES.Forbidden && err.httpStatus === 403,
    );

    for (const badTeamId of [crypto.randomUUID(), EMPTY_GUID, 'not-a-guid']) {
      await assert.rejects(
        () => service.getTeamAgents(badTeamId, { principal: ADMIN }),
        (err) => err.code === BUSINESS_ERROR_CODES.NotFound && err.httpStatus === 404,
      );
    }

    const emptyResult = await service.getTeamAgents(seeded.emptyTeamId, { principal: ADMIN });
    assert.deepStrictEqual(emptyResult, { agents: [] });
  });
});

test('getTeamAgents excludes branch clones, sorts ordinally, and shapes roles, presence, 10^12 lifetime cost, and quotas', async () => {
  await withIsolatedRuntime(async ({ runtime }) => {
    const nowIso = '2026-02-01T10:00:00.000Z';
    const nowMs = Date.parse(nowIso);

    const ids = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'Alpha Squad' });
      const otherTeamId = seedTeam(db, { name: 'Other Squad' });

      seedTeamRole(db, { team_id: teamId, role_key: 'architect', display_name: '架构师' });
      seedTeamRole(db, { team_id: otherTeamId, role_key: 'other_only', display_name: 'Foreign Role' });

      // SQLite BINARY (UTF-8 byte) order expected: 'Alpha', 'Zed', 'alpha', '测试好友', 'Ａ-test', '😀-test'
      const alphaId = seedAgent(db, {
        team_id: teamId,
        name: 'Alpha',
        role: 'architect',
        responsibilities: 'Design architecture',
        avatar_ref: 'avatar://alpha',
        permissions: ['tasks.assign', 'messages.send'],
        show_thoughts: 0,
        version: 3,
      });
      const zedId = seedAgent(db, {
        team_id: teamId,
        name: 'Zed',
        role: 'deleted_role',
        responsibilities: 'Verify release',
        permissions: [],
        archived: 1,
        show_thoughts: 1,
        version: 2,
      });
      const lowerAlphaId = seedAgent(db, {
        team_id: teamId,
        name: 'alpha',
        role: 'other_only',
        responsibilities: 'Lowercase test',
        permissions: ['messages.send'],
        show_thoughts: 1,
        version: 1,
      });
      const cjkId = seedAgent(db, {
        team_id: teamId,
        name: '测试好友',
        role: 'architect',
        responsibilities: 'CJK sort check',
        permissions: ['interactions.create'],
        show_thoughts: 1,
        version: 1,
      });
      // Seed supplementary emoji before fullwidth A so passing requires UTF-8 BINARY order rather than UTF-16/insertion order
      const emojiId = seedAgent(db, {
        team_id: teamId,
        name: '😀-test',
        role: 'deleted_role',
        responsibilities: 'Supplementary plane sort check',
        permissions: [],
        show_thoughts: 1,
        version: 1,
      });
      const fullwidthAId = seedAgent(db, {
        team_id: teamId,
        name: 'Ａ-test',
        role: 'deleted_role',
        responsibilities: 'Fullwidth BMP sort check',
        permissions: [],
        show_thoughts: 1,
        version: 1,
      });
      const cloneAgentId = seedAgent(db, {
        team_id: teamId,
        name: 'Alpha-branch-clone',
        role: 'architect',
      });
      const foreignAgentId = seedAgent(db, {
        team_id: otherTeamId,
        name: 'ForeignAgent',
        role: 'other_only',
      });

      // Connectors & presence for Alpha: 2 active (+08:00 newer than UTC older), 1 revoked (newest overall, must be ignored)
      const alphaConnOld = seedConnector(db, {
        agent_id: alphaId,
        harness_name: 'claude',
        last_seen_at: '2026-02-01T09:50:00.000Z',
      });
      const alphaConnNew = seedConnector(db, {
        agent_id: alphaId,
        harness_name: 'codex',
        last_seen_at: '2026-02-01T17:58:30.500+08:00', // 09:58:30.500Z
      });
      const alphaConnRevoked = seedConnector(db, {
        agent_id: alphaId,
        harness_name: 'revoked-cli',
        last_seen_at: '2026-02-01T09:59:59.000Z',
        revoked_at: '2026-02-01T09:59:59.000Z',
      });

      // Leases: alphaConnNew live (expires after now), alphaConnOld expired, exact boundary must be false
      seedLease(db, { connector_id: alphaConnNew, lease_expires_at: '2026-02-01T10:05:00.000Z' });
      seedLease(db, { connector_id: alphaConnOld, lease_expires_at: '2026-02-01T09:59:59.000Z' });

      // Lifetime costs for Alpha: multiple scopes + multiple currencies + 10^12 precision
      seedCostScope(db, {
        connector_id: alphaConnOld,
        scope_id: 'a'.repeat(64),
        agent_id: alphaId,
        revision: 1,
        amounts: [
          { currency: 'USD', amount: '12.000000000001' },
          { currency: 'CNY', amount: '1.500000000000' },
        ],
        updated_at: '2026-02-01T09:40:00.000Z',
      });
      seedCostScope(db, {
        connector_id: alphaConnNew,
        scope_id: 'b'.repeat(64),
        agent_id: alphaId,
        revision: 2,
        amounts: [
          { currency: 'USD', amount: '0.000000000002' },
          { currency: 'EUR', amount: '999999999999999999.123456789012' },
        ],
        updated_at: '2026-02-01T17:55:00.000+08:00', // 09:55:00.000Z
      });

      // Quotas for Alpha: newest received first; revoked connector's newer quota excluded
      seedQuotaState(db, {
        connector_id: alphaConnOld,
        agent_id: alphaId,
        observed_at: '2026-02-01T09:50:00.000Z',
        received_at: '2026-02-01T09:51:00.000Z',
        snapshot: {
          observed_at: '2026-02-01T09:50:00.000Z',
          plan: 'Max',
          stale_after_seconds: 300,
          meters: [
            {
              id: 'weekly',
              label: 'Weekly',
              kind: 'window',
              unit: 'percent',
              remaining: null,
              quality: 'reported',
              label_key: 'weekly',
            },
          ],
        },
      });
      seedQuotaState(db, {
        connector_id: alphaConnNew,
        agent_id: alphaId,
        observed_at: '2026-02-01T09:55:00.000Z',
        received_at: '2026-02-01T09:56:00.000Z',
        snapshot: {
          observed_at: '2026-02-01T09:55:00.000Z',
          meters: [
            {
              id: 'balance',
              label: 'Balance',
              kind: 'balance',
              unit: 'currency',
              currency: 'USD',
              remaining: '18.25',
              limit: '100',
              window_seconds: 3600,
              level: 'normal',
              quality: 'estimated',
              observed_at: '2026-02-01T09:54:00.000Z',
              label_key: 'balance',
              label_subject: 'USD',
            },
          ],
          error: {
            code: 'rate_limited',
            at: '2026-02-01T09:55:00.000Z',
          },
        },
      });
      seedQuotaState(db, {
        connector_id: alphaConnRevoked,
        agent_id: alphaId,
        observed_at: '2026-02-01T09:59:00.000Z',
        received_at: '2026-02-01T09:59:10.000Z',
        snapshot: {
          observed_at: '2026-02-01T09:59:00.000Z',
          meters: [{ id: 'revoked_m', label: 'Revoked', kind: 'other', unit: 'requests', remaining: '1', quality: 'reported' }],
        },
      });

      // Archived Zed has active connector, frozen cost, AND a quota row in DB that must be hidden as { sources: [] }
      const zedConn = seedConnector(db, {
        agent_id: zedId,
        harness_name: 'gemini',
        last_seen_at: '2026-02-01T08:00:00.000Z',
      });
      seedLease(db, { connector_id: zedConn, lease_expires_at: '2026-02-01T12:00:00.000Z' });
      seedCostScope(db, {
        connector_id: zedConn,
        scope_id: 'c'.repeat(64),
        agent_id: zedId,
        revision: 1,
        amounts: [{ currency: 'USD', amount: '5.5' }],
        updated_at: '2026-02-01T08:00:00.000Z',
      });
      seedQuotaState(db, {
        connector_id: zedConn,
        agent_id: zedId,
        observed_at: '2026-02-01T08:00:00.000Z',
        received_at: '2026-02-01T08:01:00.000Z',
        snapshot: {
          observed_at: '2026-02-01T08:00:00.000Z',
          meters: [{ id: 'hidden', label: 'Hidden', kind: 'other', unit: 'tokens', remaining: '42', quality: 'reported' }],
        },
      });

      // Exact lease boundary equals nowMs on lowerAlphaId => live must be false
      const lowerConn = seedConnector(db, { agent_id: lowerAlphaId, harness_name: null, last_seen_at: null });
      seedLease(db, { connector_id: lowerConn, lease_expires_at: nowIso });
      seedQuotaState(db, {
        connector_id: lowerConn,
        agent_id: lowerAlphaId,
        observed_at: '2026-02-01T09:00:00.000Z',
        received_at: '2026-02-01T09:00:00.000Z',
        snapshot: {
          observed_at: '2026-02-01T09:00:00.000Z',
          meters: [],
        },
      });

      // Branch clone registration excluding cloneAgentId from teamId
      const projId = crypto.randomUUID();
      const branchId = crypto.randomUUID();
      const midSource = crypto.randomUUID();
      const midClone = crypto.randomUUID();
      const cloneConn = seedConnector(db, { agent_id: cloneAgentId, harness_name: 'codex' });
      db.prepare(
        'INSERT INTO projects (id, team_id, name, conversation_kind, dispatch_paused, execution_approval, review_policy, version, created_at, active_branch_id, branch_revision) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(projId, teamId, 'Clone Group', 'group', 0, 'not_required', 'flexible', 1, '2026-02-01T00:00:00.000Z', branchId, 0);
      db.prepare(
        'INSERT INTO friend_clones (agent_id, team_id, project_id, branch_id, source_agent_id, source_connector_id, source_membership_id, clone_connector_id, clone_membership_id, created_by_membership_id, created_by_agent_id, created_at, start_state, start_detail, launch_expires_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(cloneAgentId, teamId, projId, branchId, alphaId, alphaConnNew, midSource, cloneConn, midClone, midSource, alphaId, '2026-02-01T09:00:00.000Z', 'ready', 'ok', '2026-02-01T12:00:00.000Z');

      return {
        teamId,
        alphaId,
        zedId,
        lowerAlphaId,
        cjkId,
        emojiId,
        fullwidthAId,
        cloneAgentId,
        foreignAgentId,
        alphaConnNew,
        alphaConnOld,
        lowerConn,
      };
    });

    const service = createTeamAgentsQueryService({ storage: runtime, clock: { utcNowMs: () => nowMs } });
    const result = await service.getTeamAgents(ids.teamId, { principal: ADMIN });

    assert.deepStrictEqual(
      result.agents.map((a) => a.name),
      ['Alpha', 'Zed', 'alpha', '测试好友', 'Ａ-test', '😀-test'],
    );
    assert.equal(result.agents.some((a) => a.agent_id === ids.cloneAgentId || a.agent_id === ids.foreignAgentId), false);

    const [alpha, zed, lowerAlpha, cjk, fullwidthA, emoji] = result.agents;
    assert.equal(fullwidthA.agent_id, ids.fullwidthAId);
    assert.equal(emoji.agent_id, ids.emojiId);

    assert.deepStrictEqual(alpha, {
      agent_id: ids.alphaId,
      team_id: ids.teamId,
      name: 'Alpha',
      role: 'architect',
      responsibilities: 'Design architecture',
      avatar_ref: 'avatar://alpha',
      permissions: ['tasks.assign', 'messages.send'],
      archived: false,
      version: 3,
      connector_last_seen_at: '2026-02-01T09:58:30.500Z',
      active_connector_count: 2,
      role_display_name: '架构师',
      show_thoughts: false,
      lifetime_cost: {
        estimate: {
          amounts: [
            { currency: 'CNY', amount: '1.5' },
            { currency: 'EUR', amount: '999999999999999999.123456789012' },
            { currency: 'USD', amount: '12.000000000003' },
          ],
          quality: 'estimated',
          completeness: 'partial',
          source: 'receiver.configured_prices',
          model_id: null,
          pricing_version: null,
        },
        updated_at: '2026-02-01T09:55:00.000Z',
        is_frozen: false,
      },
      quota: {
        sources: [
          {
            connector_id: ids.alphaConnNew,
            harness_name: 'codex',
            live: true,
            received_at: '2026-02-01T09:56:00.000Z',
            snapshot: {
              observed_at: '2026-02-01T09:55:00.000Z',
              meters: [
                {
                  id: 'balance',
                  label: 'Balance',
                  kind: 'balance',
                  unit: 'currency',
                  currency: 'USD',
                  remaining: '18.25',
                  limit: '100',
                  window_seconds: 3600,
                  level: 'normal',
                  quality: 'estimated',
                  observed_at: '2026-02-01T09:54:00.000Z',
                  label_key: 'balance',
                  label_subject: 'USD',
                },
              ],
              error: {
                code: 'rate_limited',
                at: '2026-02-01T09:55:00.000Z',
              },
            },
          },
          {
            connector_id: ids.alphaConnOld,
            harness_name: 'claude',
            live: false,
            received_at: '2026-02-01T09:51:00.000Z',
            snapshot: {
              observed_at: '2026-02-01T09:50:00.000Z',
              plan: 'Max',
              stale_after_seconds: 300,
              meters: [
                {
                  id: 'weekly',
                  label: 'Weekly',
                  kind: 'window',
                  unit: 'percent',
                  remaining: null,
                  quality: 'reported',
                  label_key: 'weekly',
                },
              ],
            },
          },
        ],
      },
    });

    assert.equal(zed.archived, true);
    assert.equal(zed.role_display_name, null);
    assert.equal(zed.active_connector_count, 1);
    assert.equal(zed.connector_last_seen_at, '2026-02-01T08:00:00.000Z');
    assert.deepStrictEqual(zed.lifetime_cost, {
      estimate: {
        amounts: [{ currency: 'USD', amount: '5.5' }],
        quality: 'estimated',
        completeness: 'partial',
        source: 'receiver.configured_prices',
        model_id: null,
        pricing_version: null,
      },
      updated_at: '2026-02-01T08:00:00.000Z',
      is_frozen: true,
    });
    assert.deepStrictEqual(zed.quota, { sources: [] });

    // Role key from foreign team does not match target team
    assert.equal(lowerAlpha.role_display_name, null);
    assert.equal(lowerAlpha.quota.sources.length, 1);
    assert.equal(lowerAlpha.quota.sources[0].live, false);

    // No connectors or costs -> empty views
    assert.equal(cjk.role_display_name, '架构师');
    assert.equal(cjk.active_connector_count, 0);
    assert.equal(cjk.connector_last_seen_at, null);
    assert.deepStrictEqual(cjk.lifetime_cost, {
      estimate: {
        amounts: [],
        quality: 'unknown',
        completeness: 'unknown',
        source: 'receiver.configured_prices',
        model_id: null,
        pricing_version: null,
      },
      updated_at: null,
      is_frozen: false,
    });
    assert.deepStrictEqual(cjk.quota, { sources: [] });
  });
});

test('Desktop RPC dispatcher & HTTP adapter enforce capability metadata gating, error codes, and TenantRuntimeError mapping', async () => {
  await withIsolatedRuntime(async ({ runtime }) => {
    const nowMs = Date.parse('2026-02-01T10:00:00.000Z');
    const seeded = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'HTTP Team' });
      const agentId = seedAgent(db, { team_id: teamId, name: 'Worker' });
      const connectorId = seedConnector(db, { agent_id: agentId, harness_name: 'codex' });
      seedQuotaState(db, {
        connector_id: connectorId,
        agent_id: agentId,
        observed_at: '2026-02-01T09:50:00.000Z',
        received_at: '2026-02-01T09:51:00.000Z',
        snapshot: {
          observed_at: '2026-02-01T09:50:00.000Z',
          meters: [
            {
              id: 'bal',
              label: 'Balance',
              kind: 'balance',
              unit: 'credits',
              remaining: '10',
              quality: 'reported',
              label_key: 'balance',
              label_subject: 'CREDITS',
            },
          ],
        },
      });
      return { teamId, agentId, connectorId };
    });

    const service = createTeamAgentsQueryService({ storage: runtime, clock: { utcNowMs: () => nowMs } });
    const handlers = createTeamAgentsDesktopHandlers({ service });
    const dispatcher = createDesktopRpcDispatcher({ handlers });

    const unauth = await dispatcher.dispatchRaw(
      'admin',
      JSON.stringify({ method: 'GetTeamAgentsAsync(System.Guid)', arguments: [seeded.teamId] }),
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
      JSON.stringify({ method: 'GetTeamAgentsAsync(System.Guid)', arguments: [seeded.teamId] }),
      { requestId: 'req-forbidden', principal: connectorPrincipal },
    );
    assert.equal(forbidden.status, 403);
    assert.equal(forbidden.body.error.code, BUSINESS_ERROR_CODES.Forbidden);

    const badGuid = await dispatcher.dispatchRaw(
      'admin',
      JSON.stringify({ method: 'GetTeamAgentsAsync(System.Guid)', arguments: ['not-a-guid'] }),
      { requestId: 'req-bad-guid', identity: DESKTOP_IDENTITY },
    );
    assert.equal(badGuid.status, 422);
    assert.equal(badGuid.body.error.code, BUSINESS_ERROR_CODES.ValidationError);

    const missingTeam = await dispatcher.dispatchRaw(
      'admin',
      JSON.stringify({ method: 'GetTeamAgentsAsync(System.Guid)', arguments: [crypto.randomUUID()] }),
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

    try {
      const baseHeaders = {
        [DESKTOP_PROTOCOL.headers.version]: DESKTOP_PROTOCOL.version,
        [DESKTOP_PROTOCOL.headers.sessionId]: 'sess-team-agents-1',
      };

      const legacyRes = await httpJson(server, 'POST', '/desktop/v1/rpc/admin', {
        headers: baseHeaders,
        body: { method: 'GetTeamAgentsAsync(System.Guid)', arguments: [seeded.teamId] },
      });
      assert.equal(legacyRes.status, 200);
      assert.equal(legacyRes.body.agents.length, 1);
      const legacyMeter = legacyRes.body.agents[0].quota.sources[0].snapshot.meters[0];
      assert.equal(Object.hasOwn(legacyMeter, 'label_key'), false);
      assert.equal(Object.hasOwn(legacyMeter, 'label_subject'), false);

      const modernRes = await httpJson(server, 'POST', '/desktop/v1/rpc/admin', {
        headers: {
          ...baseHeaders,
          [DESKTOP_PROTOCOL.headers.receiverDisplayMetadata]: DESKTOP_PROTOCOL.version,
        },
        body: { method: 'GetTeamAgentsAsync(System.Guid)', arguments: [seeded.teamId] },
      });
      assert.equal(modernRes.status, 200);
      const modernMeter = modernRes.body.agents[0].quota.sources[0].snapshot.meters[0];
      assert.equal(modernMeter.label_key, 'balance');
      assert.equal(modernMeter.label_subject, 'CREDITS');
    } finally {
      await new Promise((resolve) => server.close(resolve));
    }

    const failingDispatcher = createDesktopRpcDispatcher({
      handlers: createTeamAgentsDesktopHandlers({
        service: createTeamAgentsQueryService({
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
      JSON.stringify({ method: 'GetTeamAgentsAsync(System.Guid)', arguments: [seeded.teamId] }),
      { requestId: 'req-lock-lost', identity: DESKTOP_IDENTITY },
    );
    assert.equal(lockLost.status, 409);
    assert.equal(lockLost.body.error.code, 'TENANT_LOCK_LOST');
  });
});

test('getTeamAgents supports un-upgraded historical SQLite schemas (InitialCreate and AddTeamRoles) and upgraded runtime', async () => {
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
        'INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json, harness_name, last_seen_at, revoked_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(connectorId, agentId, '[]', 'cli', '[]', 'codex', '2026-01-02T03:04:05.000Z', null);
    },
    async ({ unupgradedStorage, openUpgradedRuntime }) => {
      const legacyService = createTeamAgentsQueryService({ storage: unupgradedStorage });
      const beforeUpgrade = await legacyService.getTeamAgents(teamId, { principal: ADMIN });
      assert.deepStrictEqual(beforeUpgrade.agents, [
        {
          agent_id: agentId,
          team_id: teamId,
          name: 'LegacyAgent',
          role: 'dev',
          responsibilities: 'Old schema support',
          avatar_ref: null,
          permissions: ['messages.send'],
          archived: false,
          version: 1,
          connector_last_seen_at: '2026-01-02T03:04:05.000Z',
          active_connector_count: 1,
          role_display_name: null,
          show_thoughts: true,
          lifetime_cost: {
            estimate: {
              amounts: [],
              quality: 'unknown',
              completeness: 'unknown',
              source: 'receiver.configured_prices',
              model_id: null,
              pricing_version: null,
            },
            updated_at: null,
            is_frozen: false,
          },
          quota: { sources: [] },
        },
      ]);

      const upgraded = await openUpgradedRuntime();
      try {
        const upgradedService = createTeamAgentsQueryService({ storage: upgraded });
        const afterUpgrade = await upgradedService.getTeamAgents(teamId, { principal: ADMIN });
        assert.deepStrictEqual(afterUpgrade, beforeUpgrade);
      } finally {
        await upgraded.close();
      }
    },
  );

  const rolesTeamId = crypto.randomUUID();
  const rolesAgentId = crypto.randomUUID();
  await withHistoricalRuntime(
    '20261024053558_AddTeamRoles',
    (db) => {
      db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(
        rolesTeamId,
        'Roles Era Team',
        '2026-01-01T00:00:00.000Z',
      );
      db.prepare(
        'INSERT INTO team_roles (team_id, role_key, display_name, prompt, permission_preset, built_in, version, created_at, updated_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(rolesTeamId, 'reviewer', '代码审查者', 'Review thoroughly.', 'collaborate', 1, 1, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
      db.prepare(
        'INSERT INTO agents (id, team_id, name, role, responsibilities, avatar_ref, permissions_json, archived, version) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(rolesAgentId, rolesTeamId, 'ReviewerAgent', 'reviewer', 'Review PRs', null, '[]', 0, 1);
    },
    async ({ unupgradedStorage }) => {
      const legacyService = createTeamAgentsQueryService({ storage: unupgradedStorage });
      const res = await legacyService.getTeamAgents(rolesTeamId, { principal: ADMIN });
      assert.equal(res.agents.length, 1);
      assert.equal(res.agents[0].role_display_name, '代码审查者');
      assert.equal(res.agents[0].show_thoughts, true);
      assert.deepStrictEqual(res.agents[0].quota, { sources: [] });
    },
  );
});
