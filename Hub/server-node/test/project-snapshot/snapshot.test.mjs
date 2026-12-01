/**
 * Unit and SQLite integration tests for `src/queries/snapshot/`:
 * single read transaction, non-empty DTO coverage, active-branch top-50 recent
 * messages, cleared/deleted branch visibility, task scopes, Int64 event cursors,
 * fixed clock, runtime injection, Desktop RPC/HTTP capability headers, historical DBs,
 * and cross-tenant / auth failure behavior.
 */
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import test from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';

import {
  createAdminPrincipal,
  createExecutionPrincipal,
  createReceiverCredentialPrincipal,
  PRINCIPAL_KIND,
} from '../../src/commands/principal.mjs';
import { DESKTOP_PROTOCOL } from '../../src/contracts/constants.mjs';
import { BUSINESS_ERROR_CODES } from '../../src/contracts/errors.mjs';
import { RawJsonNumber, parseContractJsonRaw } from '../../src/contracts/json.mjs';
import { createDesktopHttpAdapter, createDesktopSessionRegistry } from '../../src/desktop/http/index.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';
import {
  createEmptyUsageSummary,
  createSnapshotDesktopHandler,
  createSnapshotDesktopHandlers,
  createSnapshotQueryService,
  EMPTY_GUID,
} from '../../src/queries/snapshot/index.mjs';
import { TenantRuntimeError } from '../../src/tenant/errors.mjs';
import {
  seedAgent,
  seedAttachment,
  seedConnector,
  seedConversationBranch,
  seedEvent,
  seedMessage,
  seedProject,
  seedProjectMember,
  seedRun,
  seedTask,
  seedTeam,
  seedTeamRole,
  withHistoricalStorageRuntime,
  withStorageRuntime,
} from './helpers.mjs';

const ADMIN = createAdminPrincipal({ principalId: 'desktop-admin' });
const IDENTITY = Object.freeze({
  tenantId: '55555555-5555-5555-5555-555555555555',
  clientId: '11111111-1111-1111-1111-111111111111',
});

async function httpRequestRaw(server, method, urlPath, { headers = {}, body = undefined } = {}) {
  const address = server.address();
  const payload = body === undefined ? undefined : JSON.stringify(body);
  return new Promise((resolve, reject) => {
    const req = http.request(
      {
        host: '127.0.0.1',
        port: address.port,
        path: urlPath,
        method,
        headers: {
          connection: 'close',
          ...headers,
          ...(payload !== undefined
            ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(payload) }
            : {}),
        },
      },
      (res) => {
        const chunks = [];
        res.on('data', (chunk) => chunks.push(chunk));
        res.on('end', () => {
          const text = Buffer.concat(chunks).toString('utf8');
          resolve({
            status: res.statusCode,
            rawText: text,
            body: text ? JSON.parse(text) : null,
          });
        });
      },
    );
    req.on('error', reject);
    if (payload !== undefined) req.write(payload);
    req.end();
  });
}

const HERE = path.dirname(fileURLToPath(import.meta.url));
const RUNTIME_MODULE_PATH = path.resolve(HERE, '../../src/queries/snapshot/runtime/index.mjs');
const HAS_REAL_RUNTIME = fs.existsSync(RUNTIME_MODULE_PATH);

function createParityStubRuntimeBuilder() {
  return (_db, { project }) => ({
    active_runs: [],
    usage: createEmptyUsageSummary(project.id),
    active_receiver_turns: [],
  });
}

function createTestSnapshotService(options) {
  return createSnapshotQueryService({
    ...(HAS_REAL_RUNTIME ? {} : { runtimeBuilder: createParityStubRuntimeBuilder() }),
    ...options,
  });
}

test('single withRead transaction, fixed clock, explicit runtime failure checks, and async non-empty runtime/receiver injection', async () => {
  const teamId = crypto.randomUUID();
  const projectId = crypto.randomUUID();
  const branchId = crypto.randomUUID();
  const agentId = crypto.randomUUID();
  const connId = crypto.randomUUID();

  let readCount = 0;
  let writeCount = 0;
  let capturedRuntimeArgs = null;

  await withStorageRuntime(async ({ runtime }) => {
    await runtime.withWrite((db) => {
      seedTeam(db, { id: teamId, name: 'Team One', user_call_name: 'Exia' });
      seedAgent(db, { id: agentId, team_id: teamId, name: 'Codex' });
      seedConnector(db, { id: connId, agent_id: agentId, last_seen_at: '2026-03-01T09:59:00.000Z' });
      seedProject(db, {
        id: projectId,
        team_id: teamId,
        name: 'Snapshot Repo',
        repository: '/repo/snapshot',
        active_branch_id: branchId,
        branch_revision: 3,
      });
      seedConversationBranch(db, { branch_id: branchId, project_id: projectId, ordinal: 1 });
      seedProjectMember(db, { project_id: projectId, agent_id: agentId, participation_connector_id: connId });
      seedEvent(db, { project_id: projectId, type: 'project.created', entity_id: projectId });
    });

    const spyStorage = {
      async withRead(fn, opts) {
        readCount += 1;
        return runtime.withRead(fn, opts);
      },
      async withWrite() {
        writeCount += 1;
        throw new Error('withWrite must not be called by snapshot query');
      },
    };

    const fixedNowIso = '2026-03-01T10:15:30.250Z';
    const fixedClock = { utcNow: () => fixedNowIso };
    const telemetry = { telemetryStaleSeconds: 15, telemetryUnavailableSeconds: 45 };

    // 1. Missing, broken, or invalid runtime builders must fail explicitly (no empty fallback)
    if (!HAS_REAL_RUNTIME) {
      const defaultMissingService = createSnapshotQueryService({
        storage: spyStorage,
        clock: fixedClock,
        telemetry,
        principalAccessor: { current: ADMIN },
      });
      await assert.rejects(
        () => defaultMissingService.getSnapshot(projectId),
        (err) => err instanceof Error && /runtime|missing|cannot find/i.test(err.message),
      );
    }

    const nonexistentModuleService = createSnapshotQueryService({
      storage: spyStorage,
      clock: fixedClock,
      telemetry,
      principalAccessor: { current: ADMIN },
      runtimeModuleUrl: pathToFileURL(path.join(HERE, '__nonexistent_snapshot_runtime__.mjs')).href,
    });
    await assert.rejects(
      () => nonexistentModuleService.getSnapshot(projectId),
      (err) => err instanceof Error && /runtime|missing|cannot find|enoent/i.test(err.message),
    );

    const brokenRuntimeDir = fs.mkdtempSync(path.join(os.tmpdir(), 'snapshot-broken-runtime-'));
    try {
      const throwModulePath = path.join(brokenRuntimeDir, 'throw-on-import.mjs');
      fs.writeFileSync(throwModulePath, "throw new Error('broken runtime init');\n", 'utf8');
      const throwModuleService = createSnapshotQueryService({
        storage: spyStorage,
        clock: fixedClock,
        telemetry,
        principalAccessor: { current: ADMIN },
        runtimeModuleUrl: pathToFileURL(throwModulePath).href,
      });
      await assert.rejects(
        () => throwModuleService.getSnapshot(projectId),
        /broken runtime init/,
      );

      const missingExportPath = path.join(brokenRuntimeDir, 'missing-export.mjs');
      fs.writeFileSync(missingExportPath, 'export const otherExport = () => ({});\n', 'utf8');
      const missingExportService = createSnapshotQueryService({
        storage: spyStorage,
        clock: fixedClock,
        telemetry,
        principalAccessor: { current: ADMIN },
        runtimeModuleUrl: pathToFileURL(missingExportPath).href,
      });
      await assert.rejects(
        () => missingExportService.getSnapshot(projectId),
        (err) => err instanceof Error && /buildSnapshotRuntime/i.test(err.message),
      );
    } finally {
      fs.rmSync(brokenRuntimeDir, { recursive: true, force: true });
    }

    for (const invalidResult of [
      null,
      { usage: createEmptyUsageSummary(projectId), active_receiver_turns: [] },
      { active_runs: [], active_receiver_turns: [] },
      { active_runs: [], usage: createEmptyUsageSummary(projectId), active_receiver_turns: null },
    ]) {
      const invalidBuilderService = createSnapshotQueryService({
        storage: spyStorage,
        clock: fixedClock,
        principalAccessor: { current: ADMIN },
        runtimeBuilder: async () => invalidResult,
      });
      await assert.rejects(
        () => invalidBuilderService.getSnapshot(projectId),
        (err) => err instanceof TypeError,
      );
    }

    // 2. Async runtimeBuilder shares exact DB handle & arguments in the single read txn with non-empty outputs
    const injectedUsage = {
      input_tokens: { value: 120, quality: 'reported', completeness: 'complete' },
      output_tokens: { value: 45, quality: 'reported', completeness: 'complete' },
      total_tokens: { value: 165, quality: 'reported', completeness: 'complete' },
      cost_by_currency: [{ currency: 'USD', amount: '0.012500000000', quality: 'reported', completeness: 'complete' }],
      context: '42%',
      scope: 'project',
      scope_id: projectId,
      as_of: '2026-03-01T10:10:00.000Z',
    };
    const injectedRuns = [{
      run_id: crypto.randomUUID(),
      kind: 'turn',
      title: 'Fix snapshot parity',
      agent_id: agentId,
      agent_name: 'Codex',
      harness_id: 'codex',
      status: 'running',
      execution_state: 'running',
      started_at: '2026-03-01T10:12:00.000Z',
      ended_at: null,
      latest: {
        seq: 12,
        phase: 'running',
        ts: '2026-03-01T10:15:20.000Z',
        activity: { kind: 'tool', label: 'Running check', summary: null },
        context: { used_tokens: 12000, context_window_tokens: 200000, compaction_count: null },
        usage: {
          input_tokens: { value: 120, quality: 'reported', completeness: 'complete' },
          output_tokens: { value: 45, quality: 'reported', completeness: 'complete' },
          total_tokens: { value: 165, quality: 'reported', completeness: 'complete' },
          cost_by_currency: [{ currency: 'USD', amount: '0.012500000000', quality: 'reported', completeness: 'complete' }],
        },
      },
      children: [{
        node_id: crypto.randomUUID(),
        kind: 'sub_agent',
        title: 'Inspect queries',
        status: 'running',
        execution_state: 'running',
        started_at: '2026-03-01T10:13:00.000Z',
        ended_at: null,
        children: [],
      }],
    }];
    const injectedReceiverTurns = [{
      project_id: projectId,
      agent_id: agentId,
      agent_name: 'Codex',
      role: 'dev',
      connector_id: connId,
      connector_name: 'Desktop-CLI',
      state: 'running',
      active_execution_id: 'exec-1',
      can_stop: true,
      active_turn: {
        execution_id: 'exec-1',
        started_at: '2026-03-01T10:12:00.000Z',
        harness: 'codex',
      },
      turn_stop: {
        execution_id: 'exec-1',
        requested_at: null,
        state: 'idle',
      },
    }];

    const readsBeforeInjected = readCount;
    const injectedService = createSnapshotQueryService({
      storage: spyStorage,
      clock: { utcNowMs: () => Date.parse(fixedNowIso) },
      telemetry,
      async runtimeBuilder(db, ctx) {
        // Verify async runtimeBuilder (like buildSnapshotRuntime) keeps using the open SQLite read transaction on the same db.
        assert.equal(db.isTransaction, true);
        await Promise.resolve();
        assert.equal(db.isTransaction, true);
        const count = db.prepare('SELECT COUNT(*) AS c FROM events WHERE project_id = ?').get(ctx.project.id).c;
        assert.equal(count, 1);
        assert.throws(() => db.prepare('DELETE FROM teams').run());
        capturedRuntimeArgs = {
          projectId: ctx.project.id,
          projectName: ctx.project.name,
          teamId: ctx.project.team_id,
          conversationKind: ctx.project.conversation_kind,
          nowMs: ctx.nowMs,
          principal: ctx.principal,
          telemetry: ctx.telemetry,
          envKeys: Object.keys(ctx.env).sort(),
        };
        return {
          active_runs: injectedRuns,
          usage: injectedUsage,
          active_receiver_turns: injectedReceiverTurns,
        };
      },
    });
    const injected = await injectedService.getSnapshot(projectId, { principal: ADMIN });
    assert.equal(readCount - readsBeforeInjected, 1);
    assert.equal(writeCount, 0);
    assert.equal(injected.generated_at, fixedNowIso);
    assert.equal(injected.event_cursor, 1);
    assert.equal(capturedRuntimeArgs.projectId, projectId);
    assert.equal(capturedRuntimeArgs.projectName, 'Snapshot Repo');
    assert.equal(capturedRuntimeArgs.teamId, teamId);
    assert.equal(capturedRuntimeArgs.conversationKind, 'group');
    assert.equal(capturedRuntimeArgs.nowMs, Date.parse(fixedNowIso));
    assert.equal(capturedRuntimeArgs.principal, ADMIN);
    assert.deepEqual(capturedRuntimeArgs.telemetry, telemetry);
    assert.deepEqual(capturedRuntimeArgs.envKeys, ['hostName', 'localDirectoryMissing', 'pathExists', 'platform']);
    assert.equal(injected.active_runs.length, 1);
    assert.equal(injected.active_runs[0].children.length, 1);
    assert.deepEqual(injected.active_runs, injectedRuns);
    assert.deepEqual(injected.usage, injectedUsage);
    assert.equal(injected.active_receiver_turns.length, 1);
    assert.deepEqual(injected.active_receiver_turns, injectedReceiverTurns);
  });
});

test('async read transaction keeps snapshot isolation across external WAL commit during await, and next snapshot observes new data', async () => {
  await withStorageRuntime(async ({ dir, runtime }) => {
    const ids = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'WAL Isolation Team' });
      const projectId = seedProject(db, { team_id: teamId, name: 'before' });
      const branchId = seedConversationBranch(db, { project_id: projectId, ordinal: 1 });
      db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);
      const msg1 = seedMessage(db, {
        project_id: projectId,
        branch_id: branchId,
        body: 'message-1',
        created_at: '2026-03-01T10:00:00.000Z',
      });
      seedEvent(db, { seq: 1, project_id: projectId, entity_id: msg1, created_at: '2026-03-01T10:00:00.000Z' });
      return { projectId, branchId };
    });

    let stage = 0;
    const realRuntime = HAS_REAL_RUNTIME ? await import(pathToFileURL(RUNTIME_MODULE_PATH).href) : null;
    const service = createSnapshotQueryService({
      storage: runtime,
      principalAccessor: { current: ADMIN },
      clock: { utcNowMs: () => Date.parse('2026-03-01T10:05:00.000Z') },
      async runtimeBuilder(db, ctx) {
        assert.equal(db.isTransaction, true);
        if (stage === 0) {
          const writer = new DatabaseSync(path.join(dir, 'harnesshub.db'));
          try {
            writer.exec('PRAGMA foreign_keys = ON; BEGIN IMMEDIATE');
            writer.prepare("UPDATE projects SET name = 'after' WHERE id = ?").run(ids.projectId);
            const msg2 = seedMessage(writer, {
              project_id: ids.projectId,
              branch_id: ids.branchId,
              body: 'message-2',
              created_at: '2026-03-01T10:02:00.000Z',
            });
            seedEvent(writer, { seq: 2, project_id: ids.projectId, entity_id: msg2, created_at: '2026-03-01T10:02:00.000Z' });
            writer.exec('COMMIT');
          } finally {
            writer.close();
          }
          await new Promise((resolve) => setTimeout(resolve, 10));
          assert.equal(db.isTransaction, true);
          assert.equal(db.prepare('SELECT name FROM projects WHERE id = ?').get(ids.projectId).name, 'before');
          stage = 1;
        }
        return realRuntime
          ? await realRuntime.buildSnapshotRuntime(db, ctx)
          : createParityStubRuntimeBuilder()(db, ctx);
      },
    });

    const first = await service.getSnapshot(ids.projectId);
    assert.equal(stage, 1);
    assert.equal(first.project.name, 'before');
    assert.equal(first.recent_messages.length, 1);
    assert.equal(first.recent_messages[0].body, 'message-1');
    assert.equal(first.event_cursor, 1);

    const second = await service.getSnapshot(ids.projectId);
    assert.equal(second.project.name, 'after');
    assert.equal(second.recent_messages.length, 2);
    assert.equal(second.recent_messages[1].body, 'message-2');
    assert.equal(second.event_cursor, 2);
  });
});

test('non-empty DTO fields: recent_messages top-50/branches/clear, tasks/child conversations, members, active_task_conversation_count', async () => {
  const nowIso = '2026-03-10T12:00:00.000Z';
  const nowMs = Date.parse(nowIso);

  await withStorageRuntime(async ({ runtime }) => {
    const ids = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'Core Team', user_call_name: 'Exia' });
      seedTeamRole(db, { team_id: teamId, role_key: 'architect', display_name: '架构师' });

      const alphaId = seedAgent(db, { team_id: teamId, name: 'Alpha', role: 'architect', show_thoughts: 0 });
      const betaId = seedAgent(db, { team_id: teamId, name: 'Beta', role: 'reviewer' });
      const cloneId = seedAgent(db, { team_id: teamId, name: 'Alpha-clone', role: 'architect' });

      const connAlpha = seedConnector(db, { id: crypto.randomUUID(), agent_id: alphaId, harness_name: 'codex', last_seen_at: '2026-03-10T11:55:00.000Z' });
      const connBeta = seedConnector(db, { id: crypto.randomUUID(), agent_id: betaId, harness_name: 'claude', last_seen_at: '2026-03-10T11:52:00.000Z' });
      const connRevoked = seedConnector(db, { agent_id: alphaId, revoked_at: '2026-03-10T01:00:00.000Z' });
      const connClone = seedConnector(db, { agent_id: cloneId, last_seen_at: '2026-03-10T11:50:00.000Z' });
      assert.ok(connBeta && connRevoked);

      const groupId = seedProject(db, {
        team_id: teamId,
        name: 'Main Group',
        repository: '/repo/main',
        receivers_locked: 1,
        task_history: 'Handed off to secondary branch.',
      });
      const b1 = seedConversationBranch(db, { branch_id: crypto.randomUUID(), project_id: groupId, ordinal: 1, title: '主分支' });
      const b2 = seedConversationBranch(db, { branch_id: crypto.randomUUID(), project_id: groupId, ordinal: 2, title: 'Active Secondary' });
      const bDeleted = seedConversationBranch(db, { branch_id: crypto.randomUUID(), project_id: groupId, ordinal: 3, title: 'Deleted', deleted_at: '2026-03-10T05:00:00.000Z' });
      db.prepare('UPDATE projects SET active_branch_id = ?, branch_revision = 2 WHERE id = ?').run(b2, groupId);

      // Update connectors' allowlist so non-admin connector principal tests work on the same DB.
      db.prepare('UPDATE connectors SET project_allowlist_json = ? WHERE id = ?').run(JSON.stringify([groupId]), connAlpha);

      const reqId = crypto.randomUUID();
      const midAlpha = seedProjectMember(db, {
        project_id: groupId,
        agent_id: alphaId,
        participation_connector_id: connAlpha,
        session_generation: 3,
        session_request_id: reqId,
        session_branch_id: b2,
      });
      const midBeta = seedProjectMember(db, { project_id: groupId, agent_id: betaId });
      const midClone = seedProjectMember(db, { project_id: groupId, agent_id: cloneId, participation_connector_id: connClone, scope_branch_id: b2 });
      assert.ok(midBeta);

      db.prepare(
        'INSERT INTO participation_receipts (id, project_id, agent_id, membership_id, connector_id, state, context_version, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(crypto.randomUUID(), groupId, alphaId, midAlpha, connAlpha, 'ready', 'proj:1;evt:10;br:2', '2026-03-10T11:00:00.000Z');

      db.prepare(
        'INSERT INTO friend_clones (agent_id, team_id, project_id, branch_id, source_agent_id, source_connector_id, source_membership_id, clone_connector_id, clone_membership_id, created_by_membership_id, created_by_agent_id, created_at, start_state, start_detail, launch_expires_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(cloneId, teamId, groupId, b2, alphaId, connAlpha, midAlpha, connClone, midClone, midAlpha, alphaId, '2026-03-10T09:00:00.000Z', 'started', null, '2026-03-10T13:00:00.000Z');

      db.prepare(
        'INSERT INTO receiver_runtime_snapshots (project_id, membership_id, branch_id, connector_id, generation, session_key, observed_at, runtime_json) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(
        groupId,
        midAlpha,
        b2,
        connAlpha,
        3,
        reqId.replaceAll('-', ''),
        '2026-03-10T11:58:00.000Z',
        JSON.stringify({
          observed_at: '2026-03-10T11:58:00.000Z',
          model: { provider: 'openai', id: 'gpt-5', display_name: 'GPT-5', basis: 'effective', source: 'reported' },
        }),
      );

      db.prepare(
        'INSERT INTO receiver_cost_scopes (connector_id, scope_id, agent_id, revision, estimate_json, updated_at) VALUES (?, ?, ?, ?, ?, ?)',
      ).run(
        connAlpha,
        '1'.repeat(64),
        alphaId,
        1,
        JSON.stringify({
          amounts: [{ currency: 'USD', amount: '1.250000000000' }],
          quality: 'estimated',
          completeness: 'partial',
          source: 'receiver.configured_prices',
        }),
        '2026-03-10T11:59:00.000Z',
      );

      db.prepare(
        'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?)',
      ).run(connAlpha, crypto.randomUUID(), crypto.randomUUID(), '2026-03-10T09:00:00.000Z', 10, '2026-03-10T12:10:00.000Z', '2026-03-10T11:55:00.000Z');

      db.prepare(
        'INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)',
      ).run(
        connAlpha,
        alphaId,
        '2026-03-10T11:50:00.000Z',
        JSON.stringify({
          observed_at: '2026-03-10T11:50:00.000Z',
          meters: [{ id: '5h', label: '5h', kind: 'window', unit: 'percent', remaining: '80', quality: 'reported', label_key: 'quota.5h', label_subject: 'Codex' }],
        }),
        '2026-03-10T11:50:05.000Z',
      );

      // Seed 54 root messages on active branch b2 plus 2 older cleared messages & 1 deleted-branch message
      const msgIds = [];
      for (let i = 0; i < 54; i += 1) {
        const sec = String(i % 60).padStart(2, '0');
        const msgId = seedMessage(db, {
          project_id: groupId,
          branch_id: b2,
          author_agent_id: i % 2 === 0 ? alphaId : null,
          author_connector_name: i === 53 ? 'MacBook-Pro' : null,
          extension_mentions_json: i === 53
            ? JSON.stringify([{
                kind: 'skill',
                id: '22222222-2222-4222-8222-222222222222',
                version: 1,
                definition_version: 'b'.repeat(64),
                extension_id: 'check',
                display_name: 'Check',
              }])
            : null,
          body: `root-${i}`,
          created_at: `2026-03-10T10:00:${sec}.000Z`,
        });
        msgIds.push(msgId);
        seedEvent(db, { project_id: groupId, type: 'message.created', entity_id: msgId, created_at: `2026-03-10T10:00:${sec}.000Z` });
      }

      // Cleared cutoff hides message 0 (seq=1) while keeping message 1..53
      const clearSeq = db.prepare('SELECT seq FROM events WHERE entity_id = ?').get(msgIds[0]).seq;
      db.prepare('UPDATE conversation_branches SET history_cleared_after_seq = ? WHERE branch_id = ?').run(clearSeq, b2);

      // Visible reply on newest message 53 (with message.created seq > clearSeq)
      const newestMsgId = msgIds[53];
      const replyId = seedMessage(db, {
        project_id: groupId,
        branch_id: b2,
        parent_message_id: newestMsgId,
        reply_to_message_id: newestMsgId,
        author_agent_id: betaId,
        body: 'reply-1',
        created_at: '2026-03-10T10:05:00.000Z',
      });
      seedEvent(db, { project_id: groupId, type: 'message.created', entity_id: replyId, created_at: '2026-03-10T10:05:00.000Z' });
      seedMessage(db, {
        project_id: groupId,
        branch_id: b1,
        body: 'other-branch-msg',
        created_at: '2026-03-10T11:00:00.000Z',
      });
      seedMessage(db, {
        project_id: groupId,
        branch_id: bDeleted,
        body: 'deleted-branch-msg',
        created_at: '2026-03-10T11:00:00.000Z',
      });
      seedAttachment(db, {
        message_id: newestMsgId,
        kind: 'image',
        name: 'arch.png',
        media_type: 'image/png',
        byte_size: 4096,
        width: 800,
        height: 600,
        ordinal: 0,
      });

      // Child task conversations & tasks:
      // - taskConvVisible: nonterminal root + Running run => counted (1) & visible root task
      // - taskConvReadyOnly: Ready root, no running run => NOT counted in active_task_conversation_count, still listed in tasks!
      // - taskConvArchivedTask: task_archived_at set => NOT counted, fallback archived_at populated on TaskSummaryView!
      // - taskConvHiddenToAlpha: Beta only (Alpha not member) => excluded for Alpha connector, visible for Admin!
      const rootTaskGroup = seedTask(db, {
        project_id: groupId,
        title: 'Group Root Task',
        owner_agent_id: alphaId,
        state: 'InReview',
        created_at: '2026-03-10T01:00:00.000Z',
      });
      seedTask(db, {
        project_id: groupId,
        parent_task_id: rootTaskGroup,
        root_task_id: rootTaskGroup,
        title: 'Group Subtask',
        owner_agent_id: null,
        state: 'Ready',
        created_at: '2026-03-10T01:10:00.000Z',
      });

      const taskConvVisible = crypto.randomUUID();
      const childRootRunning = crypto.randomUUID();
      seedProject(db, {
        id: taskConvVisible,
        team_id: teamId,
        name: 'Delegation 1',
        conversation_kind: 'task',
        group_project_id: groupId,
        root_task_id: childRootRunning,
        active_branch_id: crypto.randomUUID(),
      });
      seedProjectMember(db, { project_id: taskConvVisible, agent_id: alphaId, participation_connector_id: connAlpha });
      seedTask(db, {
        id: childRootRunning,
        project_id: taskConvVisible,
        root_task_id: childRootRunning,
        title: 'Delegated Running Root',
        owner_agent_id: alphaId,
        state: 'Running',
        created_at: '2026-03-10T02:00:00.000Z',
      });
      seedTask(db, {
        project_id: taskConvVisible,
        parent_task_id: childRootRunning,
        root_task_id: childRootRunning,
        title: 'Delegated Child Subtask (Excluded From Parent Snapshot)',
        state: 'Pending',
        created_at: '2026-03-10T02:05:00.000Z',
      });
      seedRun(db, { task_id: childRootRunning, agent_id: alphaId, execution_state: 'Running' });
      db.prepare('UPDATE connectors SET project_allowlist_json = ? WHERE id = ?').run(JSON.stringify([groupId, taskConvVisible]), connAlpha);

      const taskConvReady = crypto.randomUUID();
      const childRootReady = crypto.randomUUID();
      seedProject(db, {
        id: taskConvReady,
        team_id: teamId,
        name: 'Delegation Ready',
        conversation_kind: 'task',
        group_project_id: groupId,
        root_task_id: childRootReady,
        task_archived_at: '2026-03-10T08:00:00.000Z',
        active_branch_id: crypto.randomUUID(),
      });
      seedProjectMember(db, { project_id: taskConvReady, agent_id: alphaId, participation_connector_id: connAlpha });
      seedTask(db, {
        id: childRootReady,
        project_id: taskConvReady,
        root_task_id: childRootReady,
        title: 'Delegated Archived Root',
        owner_agent_id: betaId,
        state: 'Ready',
        archived_at: null,
        created_at: '2026-03-10T03:00:00.000Z',
      });
      seedRun(db, { task_id: childRootReady, agent_id: betaId, execution_state: 'Running' }); // excluded by task_archived_at

      const taskConvSecret = crypto.randomUUID();
      const childRootSecret = crypto.randomUUID();
      seedProject(db, {
        id: taskConvSecret,
        team_id: teamId,
        name: 'Secret Delegation',
        conversation_kind: 'task',
        group_project_id: groupId,
        root_task_id: childRootSecret,
        active_branch_id: crypto.randomUUID(),
      });
      seedProjectMember(db, { project_id: taskConvSecret, agent_id: betaId });
      seedTask(db, {
        id: childRootSecret,
        project_id: taskConvSecret,
        root_task_id: childRootSecret,
        title: 'Secret Root Task',
        owner_agent_id: betaId,
        state: 'Ready',
        created_at: '2026-03-10T04:00:00.000Z',
      });

      return { teamId, groupId, b2, alphaId, connAlpha, newestMsgId, msgIds, taskConvVisible, taskConvReady, taskConvSecret };
    });

    const service = createTestSnapshotService({
      storage: runtime,
      clock: { utcNowMs: () => nowMs },
    });

    // Admin view
    const adminSnap = await service.getSnapshot(ids.groupId, { principal: ADMIN });
    assert.equal(adminSnap.generated_at, nowIso);
    assert.equal(adminSnap.project.project_id, ids.groupId);
    assert.equal(adminSnap.project.user_call_name, 'Exia');
    // 54 on b2 + 1 reply on b2 + 1 on b1 + 1 on bDeleted = 57 total across all branches
    assert.equal(adminSnap.project.message_count, 57);
    assert.equal(adminSnap.project.active_task_conversation_count, 1);
    assert.equal(adminSnap.project.receivers_locked, true);
    assert.equal(adminSnap.project.repository, '/repo/main');
    assert.equal(adminSnap.project.task_history, 'Handed off to secondary branch.');

    // Members sorted ordinally: Alpha, Alpha-clone, Beta
    assert.deepEqual(adminSnap.members.map((m) => m.name), ['Alpha', 'Alpha-clone', 'Beta']);
    assert.equal(adminSnap.members[0].role_display_name, '架构师');
    assert.equal(adminSnap.members[0].active_connector_count, 1);
    assert.equal(adminSnap.members[0].lifetime_cost.estimate.amounts[0].amount, '1.25');
    assert.equal(adminSnap.members[0].quota.sources[0].snapshot.meters[0].label_key, 'quota.5h');
    assert.equal(adminSnap.members[1].scope_branch_id, ids.b2);
    assert.equal(adminSnap.members[1].clone_start_state, 'started');

    // Recent messages: active branch b2 roots only, oldest cleared hidden, 53 visible -> newest 50 ascending
    assert.equal(adminSnap.recent_messages.length, 50);
    assert.equal(adminSnap.recent_messages[0].body, 'root-4');
    assert.equal(adminSnap.recent_messages[49].body, 'root-53');
    const latest = adminSnap.recent_messages[49];
    assert.equal(latest.author_name, 'Exia');
    assert.equal(adminSnap.recent_messages[48].author_name, 'Alpha');
    assert.equal(latest.author_connector_name, 'MacBook-Pro');
    assert.deepEqual(latest.extension_mentions, [{
      kind: 'skill',
      id: '22222222-2222-4222-8222-222222222222',
      version: 1,
      definition_version: 'b'.repeat(64),
      extension_id: 'check',
      display_name: 'Check',
    }]);
    assert.equal(latest.reply_count, 1);
    assert.equal(latest.last_reply_at, '2026-03-10T10:05:00.000Z');
    assert.equal(latest.attachments.length, 1);
    assert.equal(latest.attachments[0].width, 800);

    // Tasks for Admin: Group Root + Group Subtask + 3 child roots (NO child subtask)
    assert.equal(adminSnap.tasks.length, 5);
    assert.equal(adminSnap.tasks[0].title, 'Group Root Task');
    assert.equal(adminSnap.tasks[0].conversation_project_id, null);
    assert.equal(adminSnap.tasks[1].title, 'Group Subtask');
    assert.equal(adminSnap.tasks[2].conversation_project_id, ids.taskConvVisible);
    assert.equal(adminSnap.tasks[3].conversation_project_id, ids.taskConvReady);
    assert.equal(adminSnap.tasks[3].archived_at, '2026-03-10T08:00:00.000Z'); // inherited from task_archived_at
    assert.equal(adminSnap.tasks[4].title, 'Secret Root Task');

    assert.equal(adminSnap.event_cursor, 55);

    // Non-admin connector view: redactions & task visibility
    const connectorPrincipal = createExecutionPrincipal({
      principalId: `conn-${ids.connAlpha}`,
      kind: PRINCIPAL_KIND.Connector,
      teamId: ids.teamId,
      agentId: ids.alphaId,
      connectorId: ids.connAlpha,
      allowedProjectIds: [ids.groupId, ids.taskConvVisible],
    });
    const connSnap = await service.getSnapshot(ids.groupId, { principal: connectorPrincipal });
    assert.equal(connSnap.project.repository, null); // receivers_locked === true
    assert.equal(connSnap.project.task_history, null); // ordinal 2 !== 1
    assert.equal(connSnap.members[0].lifetime_cost, null);
    assert.equal(connSnap.members[0].quota, null);
    assert.equal(Object.hasOwn(connSnap.members[0], 'historical_runtime'), false);
    // Secret Delegation excluded because connector doesn't allow/belong to taskConvSecret;
    // taskConvReady NOT in connector allowlist either -> excluded too! Only Group Root + Group Subtask + Delegated Running Root!
    assert.deepEqual(connSnap.tasks.map((t) => t.title), ['Group Root Task', 'Group Subtask', 'Delegated Running Root']);
  });
});

test('Desktop RPC + HTTP adapter: WPF capabilities, MessageReceipts non-wrap, Int64 event_cursor, auth & error mapping', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const ids = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'RPC Team', user_call_name: 'Owner' });
      const agentId = seedAgent(db, { team_id: teamId, name: 'Worker' });
      const cloneId = seedAgent(db, { team_id: teamId, name: 'Worker-clone' });
      const connId = seedConnector(db, { agent_id: agentId, harness_name: 'codex' });
      const cloneConn = seedConnector(db, { agent_id: cloneId });
      const projectId = seedProject(db, { team_id: teamId, name: 'HTTP Group', receivers_locked: 1 });
      const branchId = seedConversationBranch(db, { project_id: projectId, ordinal: 1 });
      db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);
      const reqId = crypto.randomUUID();
      const mid = seedProjectMember(db, {
        project_id: projectId,
        agent_id: agentId,
        participation_connector_id: connId,
        session_generation: 2,
        session_request_id: reqId,
      });
      const midClone = seedProjectMember(db, { project_id: projectId, agent_id: cloneId, participation_connector_id: cloneConn, scope_branch_id: branchId });
      db.prepare(
        'INSERT INTO friend_clones (agent_id, team_id, project_id, branch_id, source_agent_id, source_connector_id, source_membership_id, clone_connector_id, clone_membership_id, created_by_membership_id, created_by_agent_id, created_at, start_state, start_detail, launch_expires_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(cloneId, teamId, projectId, branchId, agentId, connId, mid, cloneConn, midClone, mid, agentId, '2026-03-01T00:00:00.000Z', 'ready', 'ok', '2026-03-02T00:00:00.000Z');
      db.prepare(
        'INSERT INTO receiver_runtime_snapshots (project_id, membership_id, branch_id, connector_id, generation, session_key, observed_at, runtime_json) VALUES (?, ?, ?, ?, ?, ?, ?, ?)',
      ).run(
        projectId,
        mid,
        branchId,
        connId,
        2,
        reqId.replaceAll('-', ''),
        '2026-03-01T09:50:00.000Z',
        JSON.stringify({
          observed_at: '2026-03-01T09:50:00.000Z',
          model: { provider: 'openai', id: 'gpt-5', display_name: 'GPT-5', basis: 'effective', source: 'reported' },
        }),
      );
      db.prepare(
        'INSERT INTO receiver_leases (connector_id, installation_id, receiver_instance_id, instance_started_at, max_seq, lease_expires_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?)',
      ).run(connId, crypto.randomUUID(), crypto.randomUUID(), '2026-03-01T09:00:00.000Z', 1, '2026-03-01T12:00:00.000Z', '2026-03-01T09:50:00.000Z');
      db.prepare(
        'INSERT INTO receiver_quota_states (connector_id, agent_id, observed_at, snapshot_json, received_at) VALUES (?, ?, ?, ?, ?)',
      ).run(connId, agentId, '2026-03-01T09:55:00.000Z', JSON.stringify({ observed_at: '2026-03-01T09:55:00.000Z', meters: [{ id: 'daily', label: 'Daily', kind: 'window', unit: 'requests', remaining: '50', quality: 'reported', label_key: 'k', label_subject: 'S' }] }), '2026-03-01T09:56:00.000Z');

      const msgId = seedMessage(db, {
        project_id: projectId,
        branch_id: branchId,
        author_agent_id: agentId,
        author_connector_name: 'Desktop-CLI',
        extension_mentions_json: JSON.stringify([{
          kind: 'mcp',
          id: '33333333-3333-4333-8333-333333333333',
          version: 1,
          definition_version: 'c'.repeat(64),
          extension_id: 'git',
          display_name: 'Git',
        }]),
        body: 'hi',
        created_at: '2026-03-01T09:00:00.000Z',
      });
      seedAttachment(db, { message_id: msgId, byte_size: '9007199254740995' });
      seedEvent(db, { seq: 9007199254740993n, project_id: projectId, entity_id: msgId, created_at: '2026-03-01T09:00:00.000Z' });
      return { projectId };
    });

    const service = createTestSnapshotService({
      storage: runtime,
      clock: { utcNowMs: () => Date.parse('2026-03-01T10:00:00.000Z') },
    });
    const dispatcher = createDesktopRpcDispatcher({
      handlers: createSnapshotDesktopHandlers({ service }),
    });
    const adapter = createDesktopHttpAdapter({
      dispatcher,
      sessions: createDesktopSessionRegistry(),
      authorize: (req) => (req.headers.authorization === 'Bearer ok' ? IDENTITY : null),
      getMeta: () => ({}),
      getApplicationInfo: () => ({}),
    });

    const server = http.createServer(adapter.handleRequest);
    await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
    try {
      const rpcUrl = `${DESKTOP_PROTOCOL.path}/rpc/queries`;
      const callBody = { method: 'GetSnapshotAsync(System.Guid)', arguments: [ids.projectId] };
      const baseHeaders = {
        authorization: 'Bearer ok',
        [DESKTOP_PROTOCOL.headers.version]: DESKTOP_PROTOCOL.version,
      };

      // 1. Legacy headers: suppress all negotiated optional fields & preserve Int64 cursor/attachment raw tokens
      const legacyRes = await httpRequestRaw(server, 'POST', rpcUrl, { headers: baseHeaders, body: callBody });
      assert.equal(legacyRes.status, 200);
      assert.ok(legacyRes.rawText.includes('"event_cursor":9007199254740993'));
      assert.ok(legacyRes.rawText.includes('"byte_size":9007199254740995'));
      const legacyExact = parseContractJsonRaw(legacyRes.rawText, { preserveRawNumbers: true });
      assert.ok(legacyExact.event_cursor instanceof RawJsonNumber);
      assert.equal(Object.hasOwn(legacyRes.body.project, 'receivers_locked'), false);
      assert.equal(Object.hasOwn(legacyRes.body.members[0], 'historical_runtime'), false);
      assert.equal(Object.hasOwn(legacyRes.body.members[1], 'scope_branch_id'), false);
      assert.equal(Object.hasOwn(legacyRes.body.members[0].quota.sources[0].snapshot.meters[0], 'label_key'), false);
      assert.equal(Object.hasOwn(legacyRes.body.recent_messages[0], 'author_connector_name'), false);
      assert.equal(Object.hasOwn(legacyRes.body.recent_messages[0], 'extension_mentions'), false);

      // 2. Full WPF capability headers + Message-Receipts (must NOT wrap ProjectSnapshotView)
      const fullRes = await httpRequestRaw(server, 'POST', rpcUrl, {
        headers: {
          ...baseHeaders,
          [DESKTOP_PROTOCOL.headers.receiverGroupWorkflows]: '1',
          [DESKTOP_PROTOCOL.headers.unifiedExtensions]: '1',
          [DESKTOP_PROTOCOL.headers.conversationFeatures]: '1',
          [DESKTOP_PROTOCOL.headers.receiverDisplayMetadata]: '1',
          [DESKTOP_PROTOCOL.headers.messageReceipts]: '1',
          [DESKTOP_PROTOCOL.headers.historyCards]: '1',
        },
        body: callBody,
      });
      assert.equal(fullRes.status, 200);
      assert.equal(Object.hasOwn(fullRes.body, 'data'), false);
      assert.equal(Object.hasOwn(fullRes.body, 'recent_messages'), true);
      assert.equal(fullRes.body.project.receivers_locked, true);
      assert.ok(fullRes.body.members[0].historical_runtime);
      assert.ok(fullRes.body.members[1].scope_branch_id);
      assert.equal(fullRes.body.members[0].quota.sources[0].snapshot.meters[0].label_key, 'k');
      assert.equal(fullRes.body.recent_messages[0].author_connector_name, 'Desktop-CLI');
      assert.deepEqual(fullRes.body.recent_messages[0].extension_mentions, [{
        kind: 'mcp',
        id: '33333333-3333-4333-8333-333333333333',
        version: 1,
        definition_version: 'c'.repeat(64),
        extension_id: 'git',
        display_name: 'Git',
      }]);

      // 2b. Single WPF headers unlock only their own capability projection
      const workflowsOnly = await httpRequestRaw(server, 'POST', rpcUrl, {
        headers: { ...baseHeaders, [DESKTOP_PROTOCOL.headers.receiverGroupWorkflows]: '1' },
        body: callBody,
      });
      assert.equal(workflowsOnly.status, 200);
      assert.equal(workflowsOnly.body.project.receivers_locked, true);
      assert.ok(workflowsOnly.body.members[0].historical_runtime);
      assert.equal(workflowsOnly.body.recent_messages[0].author_connector_name, 'Desktop-CLI');
      assert.equal(Object.hasOwn(workflowsOnly.body.recent_messages[0], 'extension_mentions'), false);
      assert.equal(Object.hasOwn(workflowsOnly.body.members[1], 'scope_branch_id'), false);
      assert.equal(Object.hasOwn(workflowsOnly.body.members[0].quota.sources[0].snapshot.meters[0], 'label_key'), false);

      const extensionsOnly = await httpRequestRaw(server, 'POST', rpcUrl, {
        headers: { ...baseHeaders, [DESKTOP_PROTOCOL.headers.unifiedExtensions]: '1' },
        body: callBody,
      });
      assert.equal(extensionsOnly.status, 200);
      assert.equal(Object.hasOwn(extensionsOnly.body.project, 'receivers_locked'), false);
      assert.equal(Object.hasOwn(extensionsOnly.body.recent_messages[0], 'author_connector_name'), false);
      assert.equal(Array.isArray(extensionsOnly.body.recent_messages[0].extension_mentions), true);

      const convOnly = await httpRequestRaw(server, 'POST', rpcUrl, {
        headers: { ...baseHeaders, [DESKTOP_PROTOCOL.headers.conversationFeatures]: '1' },
        body: callBody,
      });
      assert.equal(convOnly.status, 200);
      assert.ok(convOnly.body.members[1].scope_branch_id);
      assert.equal(Object.hasOwn(convOnly.body.members[0], 'historical_runtime'), false);
      assert.equal(Object.hasOwn(convOnly.body.members[0].quota.sources[0].snapshot.meters[0], 'label_key'), false);

      const displayOnly = await httpRequestRaw(server, 'POST', rpcUrl, {
        headers: { ...baseHeaders, [DESKTOP_PROTOCOL.headers.receiverDisplayMetadata]: '1' },
        body: callBody,
      });
      assert.equal(displayOnly.status, 200);
      assert.equal(displayOnly.body.members[0].quota.sources[0].snapshot.meters[0].label_key, 'k');
      assert.equal(Object.hasOwn(displayOnly.body.members[1], 'scope_branch_id'), false);

      // 3. Unauthorized & protocol version check
      const badAuth = await httpRequestRaw(server, 'POST', rpcUrl, {
        headers: { [DESKTOP_PROTOCOL.headers.version]: DESKTOP_PROTOCOL.version },
        body: callBody,
      });
      assert.equal(badAuth.status, 401);
      const badVersion = await httpRequestRaw(server, 'POST', rpcUrl, {
        headers: { authorization: 'Bearer ok', [DESKTOP_PROTOCOL.headers.version]: '999' },
        body: callBody,
      });
      assert.equal(badVersion.status, 400);
      assert.equal(badVersion.body.error.code, BUSINESS_ERROR_CODES.UnsupportedContractVersion);
    } finally {
      server.closeAllConnections?.();
      await new Promise((resolve) => server.close(resolve));
    }
  });

  // TenantRuntimeError & unauthenticated desktop handler checks
  const busyHandler = createSnapshotDesktopHandler({
    async getSnapshot() {
      throw new TenantRuntimeError(409, BUSINESS_ERROR_CODES.StorageBusy, 'SQLite lock busy');
    },
  });
  const unauthDispatcher = createDesktopRpcDispatcher({ handlers: [busyHandler] });
  const unauthRes = await unauthDispatcher.dispatch('queries', {
    method: 'GetSnapshotAsync(System.Guid)',
    arguments: [crypto.randomUUID()],
  });
  assert.equal(unauthRes.status, 401);

  const busyRes = await unauthDispatcher.dispatch(
    'queries',
    { method: 'GetSnapshotAsync(System.Guid)', arguments: [crypto.randomUUID()] },
    { identity: IDENTITY },
  );
  assert.equal(busyRes.status, 409);
  assert.equal(busyRes.body.error.code, BUSINESS_ERROR_CODES.StorageBusy);
});

test('authorization, cross-tenant isolation, archived parent group 404, and historical SQLite compatibility (001 & 011)', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const ids = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'Auth Team' });
      const agentId = seedAgent(db, { team_id: teamId, name: 'Member' });
      const archivedAgentId = seedAgent(db, { team_id: teamId, name: 'OldMember', archived: 1 });
      const liveGroup = seedProject(db, { team_id: teamId, name: 'Live Group' });
      const archivedGroup = seedProject(db, { team_id: teamId, name: 'Archived Group', archived_at: '2026-01-02T00:00:00.000Z' });
      const orphanTask = seedProject(db, {
        team_id: teamId,
        name: 'Task On Archived Group',
        conversation_kind: 'task',
        group_project_id: archivedGroup,
      });
      const liveTaskOnLiveGroup = seedProject(db, {
        team_id: teamId,
        name: 'Task On Live Group',
        conversation_kind: 'task',
        group_project_id: liveGroup,
      });
      seedProjectMember(db, { project_id: liveTaskOnLiveGroup, agent_id: agentId });
      return { agentId, archivedAgentId, liveGroup, archivedGroup, orphanTask, liveTaskOnLiveGroup };
    });

    const service = createTestSnapshotService({ storage: runtime });

    await assert.rejects(() => service.getSnapshot(ids.liveGroup), (e) => e.code === BUSINESS_ERROR_CODES.Unauthenticated);
    await assert.rejects(() => service.getSnapshot(EMPTY_GUID, { principal: ADMIN }), (e) => e.code === BUSINESS_ERROR_CODES.NotFound);
    await assert.rejects(() => service.getSnapshot('not-a-guid', { principal: ADMIN }), (e) => e.code === BUSINESS_ERROR_CODES.NotFound);
    await assert.rejects(() => service.getSnapshot(ids.archivedGroup, { principal: ADMIN }), (e) => e.code === BUSINESS_ERROR_CODES.NotFound);
    await assert.rejects(() => service.getSnapshot(ids.orphanTask, { principal: ADMIN }), (e) => e.code === BUSINESS_ERROR_CODES.NotFound);

    const cred = createReceiverCredentialPrincipal('cred-1');
    await assert.rejects(() => service.getSnapshot(ids.liveGroup, { principal: cred }), (e) => e.code === BUSINESS_ERROR_CODES.NotFound);

    const connWithoutGroupMembership = createExecutionPrincipal({
      principalId: 'conn-no-group',
      kind: PRINCIPAL_KIND.Connector,
      agentId: ids.agentId,
      allowedProjectIds: [ids.liveTaskOnLiveGroup, ids.liveGroup],
    });
    await assert.rejects(
      () => service.getSnapshot(ids.liveTaskOnLiveGroup, { principal: connWithoutGroupMembership }),
      (e) => e.code === BUSINESS_ERROR_CODES.NotFound,
    );

    const connOutOfTenantAllowlist = createExecutionPrincipal({
      principalId: 'conn-out-allowlist',
      kind: PRINCIPAL_KIND.Connector,
      agentId: ids.agentId,
      allowedProjectIds: [],
    });
    await assert.rejects(
      () => service.getSnapshot(ids.liveGroup, { principal: connOutOfTenantAllowlist }),
      (e) => e.code === BUSINESS_ERROR_CODES.NotFound,
    );
  });

  // Historical 001_InitialCreate (un-upgraded & upgraded)
  const teamId001 = crypto.randomUUID();
  const projectId001 = crypto.randomUUID();
  const taskId001 = crypto.randomUUID();
  await withHistoricalStorageRuntime(
    '20261021115849_InitialCreate',
    (db) => {
      db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(teamId001, 'T1', '2026-01-01T00:00:00.000Z');
      db.prepare('INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at) VALUES (?, ?, ?, 0, 1, ?)').run(projectId001, teamId001, 'P001', '2026-01-01T00:00:00.000Z');
      db.prepare(
        'INSERT INTO tasks (id, project_id, root_task_id, title, description, acceptance_json, state, version, required_checks_json, created_by, created_at) '
        + 'VALUES (?, ?, ?, ?, ?, ?, ?, 1, ?, ?, ?)',
      ).run(taskId001, projectId001, taskId001, 'Old Task', '', '[]', 'Pending', '[]', 'admin', '2026-01-01T00:01:00.000Z');
    },
    async ({ unupgradedStorage, openUpgradedRuntime }) => {
      const legacySvc = createTestSnapshotService({
        storage: unupgradedStorage,
        clock: { utcNowMs: () => Date.parse('2026-01-01T01:00:00.000Z') },
      });
      const legacySnap = await legacySvc.getSnapshot(projectId001, { principal: ADMIN });
      assert.equal(legacySnap.project.project_id, projectId001);
      assert.deepEqual(legacySnap.members, []);
      assert.deepEqual(legacySnap.recent_messages, []);
      assert.equal(legacySnap.tasks.length, 1);
      assert.equal(legacySnap.tasks[0].task_id, taskId001);
      assert.equal(legacySnap.tasks[0].state, 'pending');
      assert.equal(legacySnap.event_cursor, 0);

      const upgradedRuntime = await openUpgradedRuntime();
      try {
        const upSvc = createTestSnapshotService({ storage: upgradedRuntime });
        const upSnap = await upSvc.getSnapshot(projectId001, { principal: ADMIN });
        assert.equal(upSnap.project.project_id, projectId001);
        assert.equal(upSnap.tasks.length, 1);
      } finally {
        await upgradedRuntime.close();
      }
    },
  );

  // Historical 011_AddTeamRoles (un-upgraded)
  const teamId011 = crypto.randomUUID();
  const projectId011 = crypto.randomUUID();
  const agentId011 = crypto.randomUUID();
  await withHistoricalStorageRuntime(
    '20261024053558_AddTeamRoles',
    (db) => {
      db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?)').run(teamId011, 'T11', '2026-01-01T00:00:00.000Z');
      db.prepare(
        'INSERT INTO team_roles (team_id, role_key, display_name, prompt, permission_preset, built_in, version, created_at, updated_at) '
        + 'VALUES (?, ?, ?, ?, ?, 0, 1, ?, ?)',
      ).run(teamId011, 'dev', '开发者', 'Code cleanly.', 'standard', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
      db.prepare('INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version) VALUES (?, ?, ?, ?, ?, ?, 0, 1)').run(agentId011, teamId011, 'LegacyDev', 'dev', 'Code', '[]');
      db.prepare('INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at) VALUES (?, ?, ?, 0, 1, ?)').run(projectId011, teamId011, 'P011', '2026-01-01T00:00:00.000Z');
      db.prepare('INSERT INTO project_members (project_id, agent_id, joined_at, added_by_principal_id, membership_id) VALUES (?, ?, ?, ?, ?)').run(projectId011, agentId011, '2026-01-01T00:00:00.000Z', 'admin', crypto.randomUUID());
    },
    async ({ unupgradedStorage }) => {
      const svc011 = createTestSnapshotService({ storage: unupgradedStorage });
      const snap = await svc011.getSnapshot(projectId011, { principal: ADMIN });
      assert.equal(snap.members.length, 1);
      assert.equal(snap.members[0].role_display_name, '开发者');
      assert.deepEqual(snap.recent_messages, []);
    },
  );
});
