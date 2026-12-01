/**
 * Live C# <-> Node parity tests for the five read queries:
 * - GetProjectsAsync
 * - GetMembersAsync (plus GetBranchMembersAsync)
 * - GetMemberStatusAsync
 * - GetTeamsAsync
 * - GetArchivedProjectsAsync
 */
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';

import { BUSINESS_ERROR_CODES, BusinessError } from '../../src/contracts/errors.mjs';
import { createAdminPrincipal } from '../../src/commands/principal.mjs';
import { createProjectQueryService } from '../../src/queries/projects/index.mjs';
import { withHistoricalStorageRuntime } from '../project-queries/helpers.mjs';
import {
  assertParityCallMatch,
  CsharpParityHarnessError,
  runCsharpBatch,
  runNodeScenario,
} from './parity-harness.mjs';
import {
  createCoreProjectsScenario,
  createCsharpInitializedSeededScenario,
  createEdgeCasesScenario,
  createHistoricalUpgradedScenario,
  createLegacyRowControlScenario,
  createMembersAndStatusScenario,
} from './parity-scenarios.mjs';

test('C# and Node produce identical outputs across all 5 queries, principals, capability headers, cost precision, sorting, and cross-engine SQLite DBs', async (t) => {
  const tempRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-query-parity-'));
  try {
    const coreScenario = await createCoreProjectsScenario(tempRoot);
    const membersScenario = await createMembersAndStatusScenario(tempRoot);
    const edgeScenario = await createEdgeCasesScenario(tempRoot);
    const legacyRowsScenario = await createLegacyRowControlScenario(tempRoot);
    const csharpInitScenario = createCsharpInitializedSeededScenario(tempRoot, (initSpec) => runCsharpBatch([initSpec]));
    const histUpgradedScenario = await createHistoricalUpgradedScenario(tempRoot);

    const scenarios = [coreScenario, membersScenario, edgeScenario, legacyRowsScenario, csharpInitScenario, histUpgradedScenario];
    const csBatch = runCsharpBatch(scenarios);
    const csByScenario = new Map(csBatch.scenarios.map((s) => [s.id, s]));

    for (const scenario of scenarios) {
      const csScenario = csByScenario.get(scenario.id);
      const nodeScenario = await runNodeScenario(scenario);
      const csByCall = new Map(csScenario.calls.map((c) => [c.id, c]));
      const nodeByCall = new Map(nodeScenario.calls.map((c) => [c.id, c]));

      for (const callSpec of scenario.calls) {
        await t.test(`${scenario.id} :: ${callSpec.id}`, () => {
          assertParityCallMatch(callSpec, csByCall.get(callSpec.id), nodeByCall.get(callSpec.id));
        });
      }

      if (scenario.id === 'scenario-legacy-rows') {
        await t.test('scenario-legacy-rows :: extra revision/updated_at return 422 VALIDATION_ERROR on Desktop RPC while direct service throws C# JsonException vs Node BusinessError, and missing installation_id minimizes Receiver cleanly', async () => {
          for (const failId of ['legacy.ext_revision.desktop_modern', 'legacy.ext_revision.branch_desktop', 'legacy.ext_updated_at.desktop_modern']) {
            assert.equal(nodeByCall.get(failId).status, 422);
            assert.equal(nodeByCall.get(failId).error_code, 'VALIDATION_ERROR');
            assert.equal(csByCall.get(failId).status, 422);
            assert.equal(csByCall.get(failId).error_code, 'VALIDATION_ERROR');
          }

          const missingAlice = nodeByCall.get('legacy.missing_installation_id.desktop_modern').body.members[0];
          assert.equal(Object.hasOwn(missingAlice.workspace.extensions, 'revision'), false);
          assert.deepEqual(missingAlice.workspace.extensions.definition_versions, { 'mcp.git': '1'.repeat(64) });
          assert.equal(missingAlice.receiver.installation_id, null);
          assert.equal(missingAlice.receiver.session, 'ready');
          assert.equal(missingAlice.receiver.queue, null);
          assert.equal(missingAlice.receiver.turn_stop.can_resume, false);

          const serviceOnlyScenario = {
            id: 'scenario-legacy-rows-service-err',
            db_path: legacyRowsScenario.db_path,
            now_iso: legacyRowsScenario.now_iso,
            admin_principal_id: legacyRowsScenario.admin_principal_id,
            initialize_csharp_db: false,
            calls: [{
              id: 'legacy.ext_revision.direct_service',
              mode: 'service_call',
              service: 'queries',
              method: 'GetMembersAsync(System.Guid)',
              arguments: [legacyRowsScenario.meta.projRev],
              principal: { kind: 'admin' },
            }],
          };
          assert.throws(
            () => runCsharpBatch([serviceOnlyScenario]),
            (err) => err instanceof CsharpParityHarnessError
              && err.category === 'runner_execution'
              && err.details?.exceptionType === 'System.Text.Json.JsonException',
          );
          const nodeDirect = await runNodeScenario(serviceOnlyScenario);
          assert.equal(nodeDirect.calls[0].status, 422);
          assert.equal(nodeDirect.calls[0].error_code, 'VALIDATION_ERROR');
        });
      }

      if (scenario.id === 'scenario-edge-cases') {
        await t.test('scenario-edge-cases :: negative can_resume, requested_path, and corrupt state invariants hold on both runtimes', () => {
          const edgeMembers = nodeByCall.get('edge.members.locked_admin').body.members;
          const byName = new Map(edgeMembers.map((m) => [m.name, m]));
          assert.equal(byName.get('01_ResumeWithMsg').receiver.turn_stop.can_resume, false);
          assert.ok(byName.get('01_ResumeWithMsg').receiver.turn_stop.resume_message_id);
          assert.equal(byName.get('01_ResumeWithMsg').workspace.requested_path, '/srv/override');
          assert.equal(byName.get('02_StateWsMismatch').receiver.turn_stop.can_resume, false);
          assert.equal(byName.get('03_NewerInboxMsg').receiver.turn_stop.can_resume, false);
          assert.equal(byName.get('04_OutcomeTzRuntime').receiver.turn_stop.can_resume, false);
          assert.equal(byName.get('05_TerminalTaskStop').receiver.turn_stop.can_resume, false);
          assert.equal(byName.get('06_CorruptReportWithStop').receiver.installation_id, null);
          assert.ok(byName.get('06_CorruptReportWithStop').receiver.turn_stop);
          assert.equal(byName.get('07_UrlRepoPath').workspace.requested_path, '/srv/locked-init');
          const partialMember = byName.get('09_PartialStateNoEnvelope');
          assert.equal(partialMember.receiver.installation_id, null);
          assert.equal(partialMember.receiver.active_turn, null);
          assert.equal(partialMember.receiver.turn_stop.can_resume, false);
          assert.equal(Object.hasOwn(partialMember.receiver, 'steered_input'), false);

          const corruptSelfMembers = nodeByCall.get('edge.members.corrupt_self_conn').body.members;
          const corruptSelfView = corruptSelfMembers.find((m) => m.name === '06_CorruptReportWithStop');
          assert.ok(corruptSelfView.receiver.turn_stop);
          assert.equal(corruptSelfView.receiver.installation_id, null);

          const otherConnMembers = nodeByCall.get('edge.members.other_conn').body.members;
          const corruptForeignView = otherConnMembers.find((m) => m.name === '06_CorruptReportWithStop');
          assert.equal(corruptForeignView.receiver.turn_stop, null);

          const urlMembers = nodeByCall.get('edge.members.url_unlocked').body.members;
          assert.equal(urlMembers[0].workspace.requested_path, null);
        });
      }
    }
  } finally {
    fs.rmSync(tempRoot, { recursive: true, force: true });
  }
});

test('Node query service degrades cleanly on un-upgraded 001_InitialCreate and 011_AddTeamRoles SQLite schemas', async (t) => {
  const admin = createAdminPrincipal({ principalId: 'desktop-admin' });

  await t.test('001_InitialCreate without optional newer tables', async () => {
    const teamId = crypto.randomUUID();
    const projId = crypto.randomUUID();
    const agentId = crypto.randomUUID();
    await withHistoricalStorageRuntime(
      '20261021115849_InitialCreate',
      (db) => {
        db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(teamId, 'V1 Team', '2026-01-01T00:00:00.000Z');
        db.prepare('INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, 0, 1)')
          .run(agentId, teamId, 'V1 Agent', 'dev', 'Build', '[]');
        db.prepare('INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at) VALUES (?, ?, ?, 0, 1, ?)')
          .run(projId, teamId, 'V1 Group', '2026-01-01T00:00:00.000Z');
      },
      async ({ unupgradedStorage }) => {
        const queries = createProjectQueryService({
          storage: unupgradedStorage,
          clock: { utcNowMs: () => Date.parse('2026-02-01T10:00:00.000Z') },
        });
        const teams = await queries.getTeams({ principal: admin });
        const projects = await queries.getProjects({ includeTaskConversations: true, principal: admin });
        const members = await queries.getMembers(projId, { principal: admin });
        const archived = await queries.getArchivedProjects(teamId, { principal: admin });

        assert.equal(teams.teams.length, 1);
        assert.equal(teams.teams[0].user_call_name, null);
        assert.equal(projects.projects.length, 1);
        assert.equal(Object.hasOwn(projects.projects[0], 'active_branch_id'), false);
        assert.equal(Object.hasOwn(projects.projects[0], 'active_branch_ordinal'), false);
        assert.equal(members.members.length, 0);
        assert.equal(archived.projects.length, 0);
        const status = await queries.getMemberStatus(projId, agentId, { principal: admin });
        assert.equal(status.agent_id, agentId);
        assert.equal(status.active_run_count, 0);
      },
    );
  });

  await t.test('011_AddTeamRoles without archived_at / branches / cost / quota tables', async () => {
    const teamId = crypto.randomUUID();
    const projId = crypto.randomUUID();
    const agentId = crypto.randomUUID();
    await withHistoricalStorageRuntime(
      '20261024053558_AddTeamRoles',
      (db) => {
        db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(teamId, 'V11 Team', '2026-01-01T00:00:00.000Z');
        db.prepare('INSERT INTO team_roles (team_id, role_key, created_at, display_name, prompt, permission_preset, built_in, updated_at, version) VALUES (?, ?, ?, ?, ?, ?, 0, ?, 1)')
          .run(teamId, 'dev', '2026-01-01T00:00:00.000Z', 'Dev Role', 'Code carefully', 'standard', '2026-01-01T00:00:00.000Z');
        db.prepare('INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, 0, 1)')
          .run(agentId, teamId, 'V11 Agent', 'dev', 'Build', '[]');
        db.prepare('INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, execution_approval, review_policy) VALUES (?, ?, ?, 0, 1, ?, ?, ?, ?)')
          .run(projId, teamId, 'V11 Group', '2026-01-01T00:00:00.000Z', 'group', 'not_required', 'independent');
        db.prepare('INSERT INTO project_members (project_id, agent_id, joined_at, added_by_principal_id) VALUES (?, ?, ?, ?)')
          .run(projId, agentId, '2026-01-01T00:00:00.000Z', 'local-user');
      },
      async ({ unupgradedStorage }) => {
        const queries = createProjectQueryService({
          storage: unupgradedStorage,
          clock: { utcNowMs: () => Date.parse('2026-02-01T10:00:00.000Z') },
        });
        const members = await queries.getMembers(projId, { principal: admin });
        assert.equal(members.members.length, 1);
        assert.equal(members.members[0].role_display_name, 'Dev Role');
        assert.equal(members.members[0].show_thoughts, true);
      },
    );
  });
});

test('Parity harness failures report structured stage/scenario/path metadata without echoing stdout/stderr or sensitive values', () => {
  const tempRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-parity-sanitize-'));
  try {
    assert.throws(
      () => runCsharpBatch([{
        id: 'sanitized-exec-err',
        db_path: path.join(tempRoot, 'SECRET_PATH_DO_NOT_ECHO.db'),
        now_iso: 'SECRET_PROMPT_DO_NOT_ECHO',
        initialize_csharp_db: false,
        calls: [],
      }]),
      (err) => {
        assert.ok(err instanceof CsharpParityHarnessError);
        assert.equal(err.category, 'runner_execution');
        assert.equal(err.code, 'CSHARP_RUNNER_EXEC_FAILED');
        assert.equal(err.scenarioId, 'sanitized-exec-err');
        assert.equal(err.exitCode, 3);
        assert.equal(err.message.includes('SECRET_PROMPT_DO_NOT_ECHO'), false);
        assert.equal(err.message.includes('SECRET_PATH_DO_NOT_ECHO'), false);
        return true;
      },
    );

    assert.throws(
      () => assertParityCallMatch(
        { id: 'sanitize.diff', mode: 'service_call' },
        { status: 200, error_code: null, body: { members: [{ body: 'SECRET_CSHARP_BODY' }] } },
        { status: 200, error_code: null, body: { members: [{ body: 'SECRET_NODE_BODY_LONGER' }] } },
      ),
      (err) => {
        assert.ok(err.message.includes('$.members[0].body'));
        assert.equal(err.message.includes('SECRET_CSHARP_BODY'), false);
        assert.equal(err.message.includes('SECRET_NODE_BODY_LONGER'), false);
        return true;
      },
    );
  } finally {
    fs.rmSync(tempRoot, { recursive: true, force: true });
  }
});
