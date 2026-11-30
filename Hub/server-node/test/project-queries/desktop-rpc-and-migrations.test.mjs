/**
 * Desktop RPC dispatcher + HTTP adapter integration tests (CLR signature binding,
 * capability projections, error mapping) and synthetic historical SQLite database tests.
 */
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import http from 'node:http';
import test from 'node:test';

import { createAdminPrincipal, createExecutionPrincipal, PRINCIPAL_KIND } from '../../src/commands/principal.mjs';
import { DESKTOP_PROTOCOL } from '../../src/contracts/constants.mjs';
import { BUSINESS_ERROR_CODES } from '../../src/contracts/errors.mjs';
import { createDesktopHttpAdapter, createDesktopSessionRegistry } from '../../src/desktop/http/index.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';
import { createProjectQueryDesktopHandlers, createProjectQueryService } from '../../src/queries/projects/index.mjs';
import { EMPTY_GUID } from '../../src/storage/migrations/index.mjs';
import { TenantRuntimeError } from '../../src/tenant/errors.mjs';
import {
  seedAgent,
  seedConnector,
  seedConversationBranch,
  seedProject,
  seedProjectMember,
  seedTeam,
  withHistoricalStorageRuntime,
  withStorageRuntime,
} from './helpers.mjs';

const ADMIN = createAdminPrincipal({ principalId: 'desktop-admin' });

const IDENTITY = Object.freeze({
  tenantId: '55555555-5555-5555-5555-555555555555',
  clientId: '11111111-1111-1111-1111-111111111111',
});

async function httpJson(server, method, path, { headers = {}, body = undefined } = {}) {
  const address = server.address();
  const payload = body === undefined ? undefined : JSON.stringify(body);
  return new Promise((resolve, reject) => {
    const req = http.request(
      {
        host: '127.0.0.1',
        port: address.port,
        path,
        method,
        headers: {
          connection: 'close',
          ...headers,
          ...(payload !== undefined ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(payload) } : {}),
        },
      },
      (res) => {
        const chunks = [];
        res.on('data', (c) => chunks.push(c));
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

test('Desktop RPC dispatcher and HTTP adapter enforce capability projections, CLR param order, and auth', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const nowMs = Date.parse('2026-02-01T10:00:00.000Z');
    const seeded = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'RPC Team', user_call_name: 'Owner' });
      const agent = seedAgent(db, { team_id: teamId, name: 'Worker' });
      const conn = seedConnector(db, { agent_id: agent, harness_name: 'codex' });
      const proj = seedProject(db, { team_id: teamId, name: 'Locked RPC Group', receivers_locked: 1 });
      const branch = seedConversationBranch(db, { project_id: proj, ordinal: 1 });
      db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 1 WHERE id = ?').run(branch, proj);
      const cloneAgent = seedAgent(db, { team_id: teamId, name: 'Worker-clone' });
      const reqId = crypto.randomUUID();
      const mid = seedProjectMember(db, {
        project_id: proj,
        agent_id: agent,
        participation_connector_id: conn,
        session_generation: 2,
        session_request_id: reqId,
      });
      const midClone = seedProjectMember(db, { project_id: proj, agent_id: cloneAgent, scope_branch_id: branch });
      const connClone = seedConnector(db, { agent_id: cloneAgent });

      db.prepare(
        'INSERT INTO friend_clones (agent_id, team_id, project_id, branch_id, source_agent_id, source_connector_id, source_membership_id, clone_connector_id, clone_membership_id, created_by_membership_id, created_by_agent_id, created_at, start_state, start_detail, launch_expires_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(cloneAgent, teamId, proj, branch, agent, conn, mid, connClone, midClone, mid, agent, '2026-02-01T09:00:00.000Z', 'ready', 'ok', '2026-02-01T12:00:00.000Z');

      db.prepare(
        'INSERT INTO receiver_runtime_snapshots (project_id, membership_id, branch_id, connector_id, generation, session_key, observed_at, runtime_json) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(proj, mid, branch, conn, 2, reqId.replaceAll('-', ''), '2026-02-01T09:50:00.000Z', JSON.stringify({ observed_at: '2026-02-01T09:50:00.000Z' }));

      db.prepare(
        'INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)',
      ).run(
        conn,
        agent,
        '2026-02-01T09:50:00.000Z',
        JSON.stringify({
          observed_at: '2026-02-01T09:50:00.000Z',
          meters: [{ id: 'bal', label: 'Balance', kind: 'balance', unit: 'credits', remaining: '10', quality: 'reported', label_key: 'balance', label_subject: 'USD' }],
        }),
        '2026-02-01T09:51:00.000Z',
      );

      const taskProj = seedProject(db, {
        team_id: teamId,
        name: 'Task RPC Scope',
        conversation_kind: 'task',
        group_project_id: proj,
        root_task_id: crypto.randomUUID(),
      });
      return { teamId, agent, proj, taskProj };
    });

    const service = createProjectQueryService({ storage: runtime, clock: { utcNowMs: () => nowMs } });
    const handlers = createProjectQueryDesktopHandlers({ service, includeBranchMembers: true });
    const dispatcher = createDesktopRpcDispatcher({ handlers });

    // 1. Direct dispatch without identity/principal fails closed with 401 UNAUTHENTICATED
    const unauth = await dispatcher.dispatchRaw(
      'admin',
      JSON.stringify({ method: 'GetTeamsAsync()', arguments: [] }),
      { requestId: 'req-unauth' },
    );
    assert.equal(unauth.status, 401);
    assert.equal(unauth.body.error.code, BUSINESS_ERROR_CODES.Unauthenticated);

    // 2. Connector principal cannot call admin GetTeamsAsync -> 403 FORBIDDEN
    const connector = createExecutionPrincipal({
      kind: PRINCIPAL_KIND.Connector,
      principalId: crypto.randomUUID(),
      agentId: seeded.agent,
      connectorId: crypto.randomUUID(),
      allowedProjectIds: [seeded.proj],
    });
    const forbidden = await dispatcher.dispatchRaw(
      'admin',
      JSON.stringify({ method: 'GetTeamsAsync()', arguments: [] }),
      { requestId: 'req-forbid', principal: connector },
    );
    assert.equal(forbidden.status, 403);
    assert.equal(forbidden.body.error.code, BUSINESS_ERROR_CODES.Forbidden);

    // 3. HTTP adapter end-to-end with old vs negotiated headers
    const sessions = createDesktopSessionRegistry();
    const adapter = createDesktopHttpAdapter({
      dispatcher,
      sessions,
      authorize: () => IDENTITY,
      getMeta: () => ({ product_name: 'Code Party', application_version: '0.2.0', contract_version: '1.0', server_time: '2026-02-01T10:00:00Z', entries: {}, limits: {} }),
      getApplicationInfo: () => ({ product_name: 'Code Party', contract_version: '1.0' }),
    });
    const server = http.createServer(adapter.handleRequest);
    await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
    try {
      const baseHeaders = {
        [DESKTOP_PROTOCOL.headers.version]: DESKTOP_PROTOCOL.version,
        [DESKTOP_PROTOCOL.headers.sessionId]: 'sess-1',
      };

      // Legacy desktop client (omits optional capability headers):
      const legacyProjects = await httpJson(server, 'POST', '/desktop/v1/rpc/queries', {
        headers: baseHeaders,
        body: { method: 'GetProjectsAsync(System.Boolean)', arguments: [true] },
      });
      assert.equal(legacyProjects.status, 200);
      assert.equal(legacyProjects.body.projects.length, 2);
      assert.equal(Object.hasOwn(legacyProjects.body.projects[0], 'receivers_locked'), false);

      const legacyMembers = await httpJson(server, 'POST', '/desktop/v1/rpc/queries', {
        headers: baseHeaders,
        body: { method: 'GetMembersAsync(System.Guid)', arguments: [seeded.proj] },
      });
      assert.equal(legacyMembers.status, 200);
      const workerLegacy = legacyMembers.body.members.find((m) => m.name === 'Worker');
      const cloneLegacy = legacyMembers.body.members.find((m) => m.name === 'Worker-clone');
      assert.equal(Object.hasOwn(workerLegacy, 'historical_runtime'), false);
      assert.equal(Object.hasOwn(cloneLegacy, 'scope_branch_id'), false);
      assert.equal(Object.hasOwn(cloneLegacy, 'clone_start_state'), false);
      assert.equal(Object.hasOwn(workerLegacy.quota.sources[0].snapshot.meters[0], 'label_key'), false);

      // Modern desktop client (all headers enabled):
      const modernHeaders = {
        ...baseHeaders,
        [DESKTOP_PROTOCOL.headers.receiverGroupWorkflows]: DESKTOP_PROTOCOL.version,
        [DESKTOP_PROTOCOL.headers.conversationFeatures]: DESKTOP_PROTOCOL.version,
        [DESKTOP_PROTOCOL.headers.receiverDisplayMetadata]: DESKTOP_PROTOCOL.version,
      };
      const modernProjects = await httpJson(server, 'POST', '/desktop/v1/rpc/queries', {
        headers: modernHeaders,
        body: { method: 'GetProjectsAsync(System.Boolean)', arguments: [false] },
      });
      assert.equal(modernProjects.status, 200);
      assert.equal(modernProjects.body.projects.length, 1);
      assert.equal(modernProjects.body.projects[0].receivers_locked, true);

      const modernMembers = await httpJson(server, 'POST', '/desktop/v1/rpc/queries', {
        headers: modernHeaders,
        body: { method: 'GetMembersAsync(System.Guid)', arguments: [seeded.proj] },
      });
      assert.equal(modernMembers.status, 200);
      const workerModern = modernMembers.body.members.find((m) => m.name === 'Worker');
      const cloneModern = modernMembers.body.members.find((m) => m.name === 'Worker-clone');
      assert.equal(workerModern.historical_runtime.generation, 2);
      assert.equal(cloneModern.clone_start_state, 'ready');
      assert.equal(workerModern.quota.sources[0].snapshot.meters[0].label_key, 'balance');
      assert.equal(workerModern.quota.sources[0].snapshot.meters[0].label_subject, 'USD');

      const teamsRes = await httpJson(server, 'POST', '/desktop/v1/rpc/admin', {
        headers: modernHeaders,
        body: { method: 'GetTeamsAsync()', arguments: [] },
      });
      assert.equal(teamsRes.status, 200);
      assert.equal(teamsRes.body.teams[0].user_call_name, 'Owner');
    } finally {
      server.closeAllConnections?.();
      await new Promise((resolve) => server.close(resolve));
    }
  });
});

test('Desktop handler maps TenantRuntimeError 409 lock-loss cleanly instead of masking as 500', async () => {
  const lockLostStorage = {
    async withRead() {
      throw new TenantRuntimeError(409, 'INSTANCE_LOCK_LOST', 'Storage instance lock was lost.');
    },
  };
  const service = createProjectQueryService({ storage: lockLostStorage });
  const dispatcher = createDesktopRpcDispatcher({
    handlers: createProjectQueryDesktopHandlers({
      service,
      defaultPrincipal: createAdminPrincipal(),
    }),
  });
  const res = await dispatcher.dispatchRaw(
    'admin',
    JSON.stringify({ method: 'GetTeamsAsync()', arguments: [] }),
    { requestId: 'req-lock' },
  );
  assert.equal(res.status, 409);
  assert.equal(res.body.error.code, 'INSTANCE_LOCK_LOST');
  assert.equal(res.body.error.retryable, false);
});

test('Historical SQLite checkpoints (001 InitialCreate & 011 TeamRoles) work un-upgraded and upgraded cleanly', async () => {
  // 1. Pre-project-members, pre-archive, pre-branches schema (20261021115849_InitialCreate)
  await withHistoricalStorageRuntime(
    '20261021115849_InitialCreate',
    (db) => {
      const tid = crypto.randomUUID();
      db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(
        tid,
        'Legacy V1 Team',
        '2026-01-01T00:00:00.000Z',
      );
      // Insert with explicit SQL matching InitialCreate columns
      const aid = crypto.randomUUID();
      db.prepare('INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, 0, 1)')
        .run(aid, tid, 'Legacy Agent', '', 'Assist', '["messages.send"]');
      const pid = crypto.randomUUID();
      db.prepare('INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at) VALUES (?, ?, ?, 0, 1, ?)')
        .run(pid, tid, 'Legacy Project V1', '2026-01-01T00:00:00.000Z');
    },
    async ({ unupgradedStorage, openUpgradedRuntime }) => {
      const legacyQueries = createProjectQueryService({ storage: unupgradedStorage });
      const teams = await legacyQueries.getTeams({ principal: ADMIN });
      assert.equal(teams.teams.length, 1);
      assert.equal(teams.teams[0].user_call_name, null);

      const projects = await legacyQueries.getProjects({ principal: ADMIN });
      assert.equal(projects.projects.length, 1);
      assert.equal(projects.projects[0].conversation_kind, 'group');
      assert.equal(projects.projects[0].review_policy, 'flexible');
      assert.equal(Object.hasOwn(projects.projects[0], 'active_branch_id'), false);
      assert.equal(Object.hasOwn(projects.projects[0], 'receivers_locked'), false);

      const archived = await legacyQueries.getArchivedProjects(teams.teams[0].team_id, { principal: ADMIN });
      assert.deepEqual(archived, { projects: [] });

      // Now upgrade that exact historical file to Migration 055 and re-query
      const runtime = await openUpgradedRuntime();
      try {
        const upgradedQueries = createProjectQueryService({ storage: runtime });
        const upgradedProjects = await upgradedQueries.getProjects({ principal: ADMIN });
        assert.equal(upgradedProjects.projects.length, 1);
        assert.ok(upgradedProjects.projects[0].active_branch_id);
        assert.equal(upgradedProjects.projects[0].branch_revision, 1);
      } finally {
        await runtime.close();
      }
    },
  );

  // 2. Mid-history checkpoint (20261024053558_AddTeamRoles): has project_members, archive, roles, but NO branches/clones/quotas
  await withHistoricalStorageRuntime(
    '20261024053558_AddTeamRoles',
    (db) => {
      const tid = crypto.randomUUID();
      db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(
        tid,
        'Legacy V11 Team',
        '2026-01-01T00:00:00.000Z',
      );
      const roleKey = 'reviewer';
      db.prepare('INSERT INTO team_roles (team_id, role_key, created_at, display_name, prompt, permission_preset, built_in, updated_at, version) VALUES (?, ?, ?, ?, ?, ?, 0, ?, 1)')
        .run(tid, roleKey, '2026-01-01T00:00:00.000Z', 'Reviewer', 'Review carefully', 'standard', '2026-01-01T00:00:00.000Z');
      const aid = crypto.randomUUID();
      db.prepare('INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, 0, 1)')
        .run(aid, tid, 'Old Reviewer', roleKey, 'Review', '["reviews.submit"]');
      const pid = crypto.randomUUID();
      db.prepare('INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, execution_approval, review_policy) VALUES (?, ?, ?, 0, 1, ?, ?, ?, ?)')
        .run(pid, tid, 'Mid Project', '2026-01-02T00:00:00.000Z', 'group', 'not_required', 'independent');
      db.prepare('INSERT INTO project_members (project_id, agent_id, joined_at, added_by_principal_id) VALUES (?, ?, ?, ?)')
        .run(pid, aid, '2026-01-02T00:00:00.000Z', 'local-user');
    },
    async ({ unupgradedStorage, openUpgradedRuntime }) => {
      const legacyQueries = createProjectQueryService({ storage: unupgradedStorage });
      const { projects } = await legacyQueries.getProjects({ principal: ADMIN });
      assert.equal(projects.length, 1);
      assert.equal(projects[0].review_policy, 'independent');

      const members = await legacyQueries.getMembers(projects[0].project_id, { principal: ADMIN });
      assert.equal(members.members.length, 1);
      assert.equal(members.members[0].membership_id, EMPTY_GUID);
      assert.equal(members.members[0].role_display_name, 'Reviewer');
      assert.equal(members.members[0].workspace, null);

      const status = await legacyQueries.getMemberStatus(projects[0].project_id, members.members[0].agent_id, { principal: ADMIN });
      assert.equal(status.active_run_count, 0);

      const runtime = await openUpgradedRuntime();
      try {
        const upgradedQueries = createProjectQueryService({ storage: runtime });
        const postUpgradeMembers = await upgradedQueries.getMembers(projects[0].project_id, { principal: ADMIN });
        assert.notEqual(postUpgradeMembers.members[0].membership_id, EMPTY_GUID);
        const postProjects = await upgradedQueries.getProjects({ principal: ADMIN });
        assert.ok(postProjects.projects[0].active_branch_id);
      } finally {
        await runtime.close();
      }
    },
  );
});
