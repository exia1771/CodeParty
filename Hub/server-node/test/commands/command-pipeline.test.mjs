import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import test from 'node:test';
import {
  COMMAND_OPERATIONS,
  CommandExecutor,
  ConnectorAuthenticator,
  RECEIVER_WORKSPACE_CHANNEL,
  computeCommandRequestHash,
  createAdminPrincipal,
  createEventNotifier,
  createPrincipalAccessor,
  createReceiverCredentialPrincipal,
  createReceiverInboxNotifier,
} from '../../src/commands/index.mjs';
import { BUSINESS_ERROR_CODES, BusinessError } from '../../src/contracts/errors.mjs';
import { sha256Hex } from '../../src/crypto/secrets.mjs';
import { initializeStorageDatabase } from '../../src/storage/migrations/index.mjs';
import { WorkerStorageRuntime } from '../../src/storage/runtime/index.mjs';
import { SqliteSessionManager } from '../../src/storage/sqlite-session.mjs';
import {
  INSTANCE_LOCK_FILE,
  TenantRuntimeError,
  acquireInstanceLock,
} from '../../src/tenant/index.mjs';

async function withTempRuntime(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-cmd-pipeline-'));
  const tenantDir = path.join(dir, 'tenant');
  const tenantId = crypto.randomUUID();
  const runtime = new WorkerStorageRuntime({
    dataDir: tenantDir,
    tenantId,
    acquireLock: true,
    checkpointOnClose: false,
  });
  try {
    await runtime.start();
    return await fn({ dir, tenantDir, tenantId, runtime });
  } finally {
    await runtime.close({ forceAbort: true }).catch(() => {});
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

function createControllableLock(dataDir, role = 'tenant-worker', tenantId = null) {
  fs.mkdirSync(dataDir, { recursive: true });
  const lockPath = path.join(dataDir, INSTANCE_LOCK_FILE);
  if (!fs.existsSync(lockPath)) fs.writeFileSync(lockPath, '', 'utf8');
  let fakeProc = null;

  class ControlledHolder extends EventEmitter {
    constructor() {
      super();
      this.pid = 737373;
      this.exitCode = null;
      this.signalCode = null;
      this.stdin = {
        destroyed: false,
        end: () => {
          this.exitCode = 0;
          this.emit('exit', 0, null);
          this.emit('close', 0, null);
        },
      };
    }
    kill(sig = 'SIGKILL') {
      this.signalCode = sig;
      this.emit('exit', null, sig);
      this.emit('close', null, sig);
      return true;
    }
    simulateLoss() {
      this.exitCode = 137;
      this.emit('exit', 137, 'SIGKILL');
      this.emit('close', 137, 'SIGKILL');
    }
  }

  return acquireInstanceLock(dataDir, {
    role,
    tenantId,
    _spawnHolder: async () => {
      fakeProc = new ControlledHolder();
      return { process: fakeProc, mechanism: 'controlled-command-test-holder' };
    },
  }).then((lock) => ({
    lock,
    simulateLoss: () => fakeProc.simulateLoss(),
  }));
}

function seedWorld(db, nowIso = '2026-12-01T00:00:00.000Z') {
  const teamId = crypto.randomUUID();
  const agentLeadId = crypto.randomUUID();
  const agentDevId = crypto.randomUUID();
  const projectId = crypto.randomUUID();
  const directProjectId = crypto.randomUUID();
  const archivedProjectId = crypto.randomUUID();
  const taskProjectId = crypto.randomUUID();
  const branchId = crypto.randomUUID();

  const connectorLeadId = crypto.randomUUID();
  const tokenLeadId = crypto.randomUUID();
  const plainTokenLead = `hhc.lead.${crypto.randomBytes(24).toString('hex')}`;

  const connectorDevId = crypto.randomUUID();
  const tokenDevId = crypto.randomUUID();
  const plainTokenDev = `hhc.dev.${crypto.randomBytes(24).toString('hex')}`;

  db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);').run(teamId, 'Pipeline Team', nowIso);
  db.prepare(
    'INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version, show_thoughts) VALUES (?, ?, ?, ?, ?, ?, 0, 1, 1);',
  ).run(agentLeadId, teamId, 'Lead', 'lead', 'Coordinate', JSON.stringify(['messages.send', 'runs.execute']));
  db.prepare(
    'INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version, show_thoughts) VALUES (?, ?, ?, ?, ?, ?, 0, 1, 1);',
  ).run(agentDevId, teamId, 'Dev', 'developer', 'Build', JSON.stringify(['messages.send']));

  db.prepare(
    `INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, active_branch_id)
     VALUES (?, ?, 'Group', 0, 1, ?, 'group', ?);`,
  ).run(projectId, teamId, nowIso, branchId);
  db.prepare(
    `INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, direct_agent_id)
     VALUES (?, ?, 'Direct', 0, 1, ?, 'direct', ?);`,
  ).run(directProjectId, teamId, nowIso, agentDevId);
  db.prepare(
    `INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, archived_at)
     VALUES (?, ?, 'Archived', 0, 1, ?, 'group', ?);`,
  ).run(archivedProjectId, teamId, nowIso, nowIso);
  db.prepare(
    `INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, group_project_id, root_task_id)
     VALUES (?, ?, 'TaskScope', 0, 1, ?, 'task', ?, ?);`,
  ).run(taskProjectId, teamId, nowIso, projectId, crypto.randomUUID());

  db.prepare(
    `INSERT INTO project_members (project_id, agent_id, joined_at, added_by_principal_id, membership_id, participation_connector_id)
     VALUES (?, ?, ?, 'local-user', ?, ?);`,
  ).run(projectId, agentLeadId, nowIso, crypto.randomUUID(), connectorLeadId);
  db.prepare(
    `INSERT INTO project_members (project_id, agent_id, joined_at, added_by_principal_id, membership_id, participation_connector_id)
     VALUES (?, ?, ?, 'local-user', ?, ?);`,
  ).run(projectId, agentDevId, nowIso, crypto.randomUUID(), connectorDevId);

  const allowlist = [projectId, directProjectId, archivedProjectId, taskProjectId];
  db.prepare(
    `INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json)
     VALUES (?, ?, ?, 'http', '[]');`,
  ).run(connectorLeadId, agentLeadId, JSON.stringify(allowlist));
  db.prepare(
    `INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json)
     VALUES (?, ?, ?, 'http', '[]');`,
  ).run(connectorDevId, agentDevId, JSON.stringify(allowlist));

  db.prepare(
    'INSERT INTO access_tokens (id, connector_id, token_digest, expires_at, revoked_at) VALUES (?, ?, ?, ?, NULL);',
  ).run(tokenLeadId, connectorLeadId, sha256Hex(plainTokenLead), '2026-12-31T00:00:00.000Z');
  db.prepare(
    'INSERT INTO access_tokens (id, connector_id, token_digest, expires_at, revoked_at) VALUES (?, ?, ?, ?, NULL);',
  ).run(tokenDevId, connectorDevId, sha256Hex(plainTokenDev), '2026-12-31T00:00:00.000Z');

  return {
    teamId,
    agentLeadId,
    agentDevId,
    projectId,
    directProjectId,
    archivedProjectId,
    taskProjectId,
    branchId,
    connectorLeadId,
    tokenLeadId,
    plainTokenLead,
    connectorDevId,
    tokenDevId,
    plainTokenDev,
  };
}

test('CommandExecutor enforces idempotency replay, savepoint rollback on replay, conflict, scoping, events/inbox, and storageTransform', async () => {
  await withTempRuntime(async ({ runtime }) => {
    let world;
    await runtime.withWrite((db) => {
      world = seedWorld(db);
    });

    const notifier = createEventNotifier();
    const inboxNotifier = createReceiverInboxNotifier();
    const authenticator = new ConnectorAuthenticator(runtime, { clock: () => new Date('2026-12-01T00:05:00.000Z') });
    const executor = new CommandExecutor({
      storage: runtime,
      authenticator,
      notifier,
      inboxNotifier,
      clock: () => new Date('2026-12-01T00:05:00.000Z'),
    });

    const leadPrincipal = await authenticator.authenticate(world.plainTokenLead);
    const devPrincipal = await authenticator.authenticate(world.plainTokenDev);

    const projectNotifications = [];
    const workspaceNotifications = [];
    const devInboxSub = inboxNotifier.subscribe(world.connectorDevId);
    const unsubProj = notifier.subscribe(world.projectId, (seq) => projectNotifications.push(seq));
    const unsubWs = notifier.subscribe(RECEIVER_WORKSPACE_CHANNEL, (seq) => workspaceNotifications.push(seq));

    try {
      let handlerCalls = 0;
      const key = `act:e${crypto.randomUUID().replaceAll('-', '')}:1`;
      const payload = { body: 'Synthetic message', client_message_id: key };
      const messageId = crypto.randomUUID();
      const ambientConnectorId = crypto.randomUUID();
      const ambientMembershipId = crypto.randomUUID();

      const first = await executor.execute({
        principal: leadPrincipal,
        operation: COMMAND_OPERATIONS.MessagesSend,
        projectId: world.projectId,
        idempotencyKey: key,
        payload,
        authorize: (ctx) => {
          // Tentative DB write inside pre-replay authorize hook; must only commit on non-replay path.
          ctx.db.prepare('UPDATE teams SET name = ? WHERE id = ?;').run(`Touch-${handlerCalls}`, world.teamId);
        },
        action: async (ctx) => {
          handlerCalls += 1;
          ctx.db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
            .run(crypto.randomUUID(), 'SyntheticCommittedRow', ctx.nowIso);
          const ev = ctx.emit(
            'message.created',
            messageId,
            1,
            { message_id: messageId, body: payload.body },
            world.agentDevId,
            world.agentDevId, // duplicate recipient should deduplicate in inbox
          );
          ctx.deliverInBranch(ev, world.branchId);
          ctx.notifyAmbient(ev, world.agentLeadId, ambientMembershipId, ambientConnectorId);

          // Subscriber notifications MUST NOT fire prior to transaction COMMIT!
          assert.equal(projectNotifications.length, 0);
          return {
            message_id: messageId,
            thread_id: world.projectId,
            created_at: ctx.nowIso,
          };
        },
      });

      assert.equal(handlerCalls, 1);
      assert.equal(first.data.message_id, messageId);
      assert.equal(first.event_cursor, 1);
      assert.deepEqual(projectNotifications, [1]);
      assert.deepEqual(workspaceNotifications, []); // ordinary chat never wakes ReceiverWorkspaceChannel
      assert.deepEqual(devInboxSub.drain(), [world.projectId]);

      // Replay with exact same key & payload -> returns identical cached result, discards authorize tentative write via SAVEPOINT,
      // writes zero additional events, and does not re-notify subscribers.
      let replayAuthorizeRan = 0;
      const replay = await executor.execute({
        principal: leadPrincipal,
        operation: COMMAND_OPERATIONS.MessagesSend,
        projectId: world.projectId,
        idempotencyKey: key,
        payload,
        authorize: (ctx) => {
          replayAuthorizeRan += 1;
          ctx.db.prepare('UPDATE teams SET name = ? WHERE id = ?;').run('SHOULD_ROLLBACK_ON_REPLAY', world.teamId);
        },
        action: () => {
          handlerCalls += 1;
          throw new Error('Handler must not re-run on idempotent replay');
        },
      });

      assert.equal(replayAuthorizeRan, 1);
      assert.equal(handlerCalls, 1);
      assert.equal(replay.command_id, first.command_id);
      assert.equal(replay.event_cursor, first.event_cursor);
      assert.equal(replay.request_id, first.request_id);
      assert.deepEqual(replay.data, first.data);
      assert.deepEqual(projectNotifications, [1]);

      await runtime.withRead((db) => {
        const teamRow = db.prepare('SELECT name FROM teams WHERE id = ?;').get(world.teamId);
        assert.equal(teamRow.name, 'Touch-0');
        const cmdRow = db
          .prepare('SELECT entity_kind, entity_id, project_id FROM commands WHERE id = ?;')
          .get(first.command_id);
        assert.equal(cmdRow.entity_kind, 'message');
        assert.equal(cmdRow.entity_id, messageId);
        assert.equal(cmdRow.project_id, world.projectId);
        const eventCount = db
          .prepare('SELECT COUNT(*) AS c FROM events WHERE caused_by_command_id = ?;')
          .get(first.command_id).c;
        assert.equal(eventCount, 1);
        const inboxRows = db.prepare('SELECT recipient_agent_id, branch_id FROM inbox WHERE event_seq = ? ORDER BY recipient_agent_id;').all(1);
        assert.equal(inboxRows.length, 2);
        assert.ok(inboxRows.every((r) => r.branch_id === world.branchId));
      });

      // Reusing same key for same principal with different payload, projectId, or operation -> 409 IDEMPOTENCY_CONFLICT.
      await assert.rejects(
        () => executor.execute({
          principal: leadPrincipal,
          operation: COMMAND_OPERATIONS.MessagesSend,
          projectId: world.projectId,
          idempotencyKey: key,
          payload: { body: 'Mutated body', client_message_id: key },
          action: () => ({}),
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.IdempotencyConflict,
      );
      await assert.rejects(
        () => executor.execute({
          principal: leadPrincipal,
          operation: COMMAND_OPERATIONS.MessagesSend,
          projectId: world.directProjectId,
          idempotencyKey: key,
          payload,
          action: () => ({}),
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.IdempotencyConflict,
      );
      await assert.rejects(
        () => executor.execute({
          principal: leadPrincipal,
          operation: COMMAND_OPERATIONS.InboxAck,
          projectId: world.projectId,
          idempotencyKey: key,
          payload,
          action: () => ({}),
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.IdempotencyConflict,
      );

      // Different principal reusing the EXACT same idempotency_key succeeds independently.
      const devMessageId = crypto.randomUUID();
      const devResult = await executor.execute({
        principal: devPrincipal,
        operation: COMMAND_OPERATIONS.MessagesSend,
        projectId: world.projectId,
        idempotencyKey: key,
        payload,
        action: () => ({ message_id: devMessageId, thread_id: world.projectId, created_at: '2026-12-01T00:05:00.000Z' }),
      });
      assert.notEqual(devResult.command_id, first.command_id);
      assert.equal(devResult.data.message_id, devMessageId);

      // Admin command with storageTransform strips transient secrets from commands.response_json.
      const admin = createAdminPrincipal();
      const adminKey = `admin-secret-${crypto.randomUUID()}`;
      const issued = await executor.executeAdmin({
        principal: admin,
        operation: 'admin.connectors.create',
        idempotencyKey: adminKey,
        payload: { agent_id: world.agentDevId },
        storageTransform: (data) => ({ ...data, token: null }),
        action: (ctx) => {
          ctx.emitFor(world.projectId, 'receiver.session_requested', world.agentDevId, 1, {});
          return { connector_id: world.connectorDevId, token: 'hhc.plaintext.once-only' };
        },
      });
      assert.equal(issued.data.token, 'hhc.plaintext.once-only');
      assert.equal(workspaceNotifications.length, 1);

      const issuedReplay = await executor.executeAdmin({
        principal: admin,
        operation: 'admin.connectors.create',
        idempotencyKey: adminKey,
        payload: { agent_id: world.agentDevId },
        action: () => {
          throw new Error('Should replay stored masked result');
        },
      });
      assert.equal(issuedReplay.data.connector_id, world.connectorDevId);
      assert.equal(issuedReplay.data.token, null);
    } finally {
      unsubProj();
      unsubWs();
      devInboxSub.dispose();
    }
  });
});

test('CommandExecutor mirrors C# security/permission/scope precedence, schema evolution replay, and business rollback', async () => {
  await withTempRuntime(async ({ runtime }) => {
    let world;
    await runtime.withWrite((db) => {
      world = seedWorld(db);
    });

    const notifier = createEventNotifier();
    const authenticator = new ConnectorAuthenticator(runtime, { clock: () => new Date('2026-12-01T00:10:00.000Z') });
    const principalAccessor = createPrincipalAccessor();
    const executor = new CommandExecutor({
      storage: runtime,
      authenticator,
      principalAccessor,
      notifier,
      clock: () => new Date('2026-12-01T00:10:00.000Z'),
    });

    const devPrincipal = await authenticator.authenticate(world.plainTokenDev);
    const adminPrincipal = createAdminPrincipal();
    const notifications = [];
    const unsub = notifier.subscribe(world.projectId, (seq) => notifications.push(seq));

    try {
      // 1. Direct conversation allows chat (`messages.send`) and blocks non-direct operations (`422 INVALID_TRANSITION`).
      const directRes = await principalAccessor.run(devPrincipal, () =>
        executor.execute({
          operation: COMMAND_OPERATIONS.MessagesSend,
          projectId: world.directProjectId,
          idempotencyKey: 'direct-chat-1',
          payload: { body: 'hi direct' },
          action: () => ({ message_id: crypto.randomUUID(), thread_id: world.directProjectId, created_at: '2026-12-01T00:10:00.000Z' }),
        }),
      );
      assert.ok(directRes.data.message_id);

      await assert.rejects(
        () => executor.execute({
          principal: devPrincipal,
          operation: COMMAND_OPERATIONS.RunsStarted,
          projectId: world.directProjectId,
          idempotencyKey: 'direct-disallowed-1',
          payload: {},
          action: () => ({}),
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.InvalidTransition,
      );

      // 2. Archived project invisible to non-archive operations (`404 NOT_FOUND`), visible to admin.projects.archive.
      await assert.rejects(
        () => executor.execute({
          principal: devPrincipal,
          operation: COMMAND_OPERATIONS.MessagesSend,
          projectId: world.archivedProjectId,
          idempotencyKey: 'arch-1',
          payload: {},
          action: () => ({}),
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.NotFound,
      );
      const archRes = await executor.executeAdmin({
        principal: adminPrincipal,
        projectId: world.archivedProjectId,
        operation: COMMAND_OPERATIONS.AdminProjectsArchive,
        idempotencyKey: 'arch-ok-1',
        payload: { project_id: world.archivedProjectId },
        action: () => ({ archived: true }),
      });
      assert.equal(archRes.data.archived, true);

      // 3. Task conversation propagates `task.conversation_updated` into parent group ONLY on commit.
      const taskMsgRes = await executor.execute({
        principal: devPrincipal,
        operation: COMMAND_OPERATIONS.MessagesSend,
        projectId: world.taskProjectId,
        idempotencyKey: 'task-scope-msg-1',
        payload: { body: 'Inside task' },
        action: (ctx) => {
          const msgId = crypto.randomUUID();
          ctx.emit('message.created', msgId, 1, { message_id: msgId });
          return { message_id: msgId, thread_id: world.taskProjectId, created_at: ctx.nowIso };
        },
      });
      assert.ok(taskMsgRes.event_cursor > 0);
      assert.equal(notifications.length, 1);

      // 4. Handler BusinessError rolls back BOTH SQLite mutations and events/commands; retrying SAME key succeeds!
      const retryKey = 'rollback-then-succeed-1';
      await assert.rejects(
        () => executor.execute({
          principal: devPrincipal,
          operation: COMMAND_OPERATIONS.MessagesSend,
          projectId: world.projectId,
          idempotencyKey: retryKey,
          payload: { body: 'attempt' },
          action: (ctx) => {
            ctx.db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
              .run(crypto.randomUUID(), 'RolledBackTeam', ctx.nowIso);
            ctx.emit('message.created', crypto.randomUUID(), 1, {});
            throw new BusinessError(BUSINESS_ERROR_CODES.VersionConflict, 'Expected version mismatch.');
          },
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.VersionConflict,
      );

      await runtime.withRead((db) => {
        assert.equal(db.prepare("SELECT COUNT(*) AS c FROM teams WHERE name = 'RolledBackTeam';").get().c, 0);
        assert.equal(db.prepare('SELECT COUNT(*) AS c FROM commands WHERE idempotency_key = ?;').get(retryKey).c, 0);
      });
      assert.equal(notifications.length, 1);

      const retriedOk = await executor.execute({
        principal: devPrincipal,
        operation: COMMAND_OPERATIONS.MessagesSend,
        projectId: world.projectId,
        idempotencyKey: retryKey,
        payload: { body: 'attempt' },
        action: () => ({ message_id: crypto.randomUUID(), thread_id: world.projectId, created_at: '2026-12-01T00:10:00.000Z' }),
      });
      assert.ok(retriedOk.data.message_id);

      // 5. Downgraded connector permission blocks EVEN replaying the previously successful command (`403 FORBIDDEN`).
      await runtime.withWrite((db) => {
        db.prepare('UPDATE agents SET permissions_json = ? WHERE id = ?;').run('[]', world.agentDevId);
      });
      await assert.rejects(
        () => executor.execute({
          principal: devPrincipal,
          operation: COMMAND_OPERATIONS.MessagesSend,
          projectId: world.projectId,
          idempotencyKey: retryKey,
          payload: { body: 'attempt' },
          action: () => ({}),
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.Forbidden,
      );

      // 6. IdempotencyReplayTests parity: mutating stored `commands.response_json` in SQLite (removing/adding fields) still replays.
      const replayKey = `admin-evolution-${crypto.randomUUID()}`;
      const createdAgentId = crypto.randomUUID();
      await executor.executeAdmin({
        principal: adminPrincipal,
        operation: 'admin.agents.create',
        idempotencyKey: replayKey,
        payload: { name: 'EvoAgent', role: 'lead', responsibilities: 'initial' },
        action: () => ({ agent_id: createdAgentId, name: 'EvoAgent', responsibilities: 'initial' }),
      });
      await runtime.withWrite((db) => {
        const stored = JSON.parse(
          db.prepare('SELECT response_json FROM commands WHERE idempotency_key = ?;').get(replayKey).response_json,
        );
        delete stored.data.responsibilities;
        stored.data.field_from_a_newer_build = true;
        db.prepare('UPDATE commands SET response_json = ? WHERE idempotency_key = ?;')
          .run(JSON.stringify(stored), replayKey);
      });
      const evolvedReplay = await executor.executeAdmin({
        principal: adminPrincipal,
        operation: 'admin.agents.create',
        idempotencyKey: replayKey,
        payload: { name: 'EvoAgent', role: 'lead', responsibilities: 'initial' },
        action: () => {
          throw new Error('Should replay evolved JSON row');
        },
      });
      assert.equal(evolvedReplay.data.agent_id, createdAgentId);
      assert.equal(evolvedReplay.data.field_from_a_newer_build, true);

      // 7. executeSystem writes events & wakes ReceiverWorkspaceChannel without writing a `commands` ledger row.
      const preCommandsCount = await runtime.withRead((db) => db.prepare('SELECT COUNT(*) AS c FROM commands;').get().c);
      const sysNotifications = [];
      const unsubSys = notifier.subscribe(RECEIVER_WORKSPACE_CHANNEL, (seq) => sysNotifications.push(seq));
      try {
        await assert.rejects(
          () => executor.executeSystem({ principal: devPrincipal, action: () => {} }),
          (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.Forbidden,
        );
        const sysCursor = await executor.executeSystem({
          principal: adminPrincipal,
          action: (ctx) => {
            ctx.emitFor(world.projectId, 'receiver.session_closed', world.agentLeadId, null, { reason: 'idle' });
          },
        });
        assert.ok(sysCursor > 0);
        assert.deepEqual(sysNotifications, [sysCursor]);
      } finally {
        unsubSys();
      }
      await runtime.withRead((db) => {
        const postCommandsCount = db.prepare('SELECT COUNT(*) AS c FROM commands;').get().c;
        assert.equal(postCommandsCount, preCommandsCount);
        const sysEvent = db
          .prepare("SELECT caused_by_command_id FROM events WHERE type = 'receiver.session_closed';")
          .get();
        assert.equal(sysEvent.caused_by_command_id, null);
      });
    } finally {
      unsub();
    }
  });
});

test('CommandExecutor guarantees serialized optimistic concurrency, AbortSignal cancellation, BUSY mapping, and OS lock-loss rollback', async () => {
  await withTempRuntime(async ({ runtime }) => {
    let world;
    await runtime.withWrite((db) => {
      world = seedWorld(db);
    });

    const notifier = createEventNotifier();
    const authenticator = new ConnectorAuthenticator(runtime, { clock: () => new Date('2026-12-01T00:15:00.000Z') });
    const executor = new CommandExecutor({
      storage: runtime,
      authenticator,
      notifier,
      clock: () => new Date('2026-12-01T00:15:00.000Z'),
    });
    const leadPrincipal = await authenticator.authenticate(world.plainTokenLead);
    const adminPrincipal = createAdminPrincipal();
    const eventSeqs = [];
    const unsub = notifier.subscribe(world.projectId, (seq) => eventSeqs.push(seq));

    try {
      // 1. Two concurrent optimistic-version claims with distinct keys: at most one wins (`VERSION_CONFLICT` for loser).
      const runClaim = (key) => executor.execute({
        principal: leadPrincipal,
        operation: COMMAND_OPERATIONS.MessagesSend,
        projectId: world.projectId,
        idempotencyKey: key,
        payload: { expected_version: 1, key },
        action: async (ctx) => {
          const team = ctx.db.prepare('SELECT name FROM teams WHERE id = ?;').get(world.teamId);
          // Compare-and-swap via synthetic version suffix inside existing `teams` table (no schema changes).
          if (team.name === 'ClaimedOnce') {
            throw new BusinessError(BUSINESS_ERROR_CODES.VersionConflict, 'Already claimed.');
          }
          await new Promise((r) => setTimeout(r, 15));
          ctx.db.prepare('UPDATE teams SET name = ? WHERE id = ?;').run('ClaimedOnce', world.teamId);
          const msgId = crypto.randomUUID();
          ctx.emit('synthetic.claimed', msgId, 2, {});
          return { message_id: msgId, thread_id: world.projectId, created_at: ctx.nowIso };
        },
      });

      const outcomes = await Promise.allSettled([runClaim('race-claim-a'), runClaim('race-claim-b')]);
      const fulfilled = outcomes.filter((o) => o.status === 'fulfilled');
      const rejected = outcomes.filter((o) => o.status === 'rejected');
      assert.equal(fulfilled.length, 1);
      assert.equal(rejected.length, 1);
      assert.equal(rejected[0].reason.code, BUSINESS_ERROR_CODES.VersionConflict);
      assert.equal(eventSeqs.length, 1);

      // 2. Two concurrent identical-key commands coalesce safely cleanly via serialization: 1 handler run, 1 event.
      let concurrentExecCount = 0;
      const runSameKey = () => executor.execute({
        principal: leadPrincipal,
        operation: COMMAND_OPERATIONS.InboxAck,
        projectId: world.projectId,
        idempotencyKey: 'concurrent-same-key-1',
        payload: { through_seq: 1 },
        action: async (ctx) => {
          concurrentExecCount += 1;
          await new Promise((r) => setTimeout(r, 15));
          ctx.emit('synthetic.acked', crypto.randomUUID(), null, {});
          return { through_event_cursor: 1, acknowledged_count: 1 };
        },
      });
      const [c1, c2] = await Promise.all([runSameKey(), runSameKey()]);
      assert.equal(concurrentExecCount, 1);
      assert.equal(c1.command_id, c2.command_id);
      assert.equal(eventSeqs.length, 2);

      // 3. AbortSignal cancellation before and mid-handler rolls back partial writes and never wakes notifiers.
      const preAborted = new AbortController();
      preAborted.abort(new Error('pre-cancelled'));
      await assert.rejects(
        () => executor.execute({
          principal: leadPrincipal,
          operation: COMMAND_OPERATIONS.InboxAck,
          projectId: world.projectId,
          idempotencyKey: 'cancel-pre-1',
          payload: {},
          signal: preAborted.signal,
          action: () => {
            throw new Error('Must not execute');
          },
        }),
        /pre-cancelled/,
      );

      const midController = new AbortController();
      await assert.rejects(
        () => executor.execute({
          principal: leadPrincipal,
          operation: COMMAND_OPERATIONS.MessagesSend,
          projectId: world.projectId,
          idempotencyKey: 'cancel-mid-1',
          payload: { body: 'cancelled mid-flight' },
          signal: midController.signal,
          action: async (ctx) => {
            ctx.db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
              .run(crypto.randomUUID(), 'CancelledTeamGhost', ctx.nowIso);
            ctx.emit('message.created', crypto.randomUUID(), 1, {});
            midController.abort(new Error('client disconnected'));
            await new Promise((r) => setTimeout(r, 5));
            return { message_id: crypto.randomUUID(), thread_id: world.projectId, created_at: ctx.nowIso };
          },
        }),
        /client disconnected/,
      );

      await runtime.withRead((db) => {
        assert.equal(db.prepare("SELECT COUNT(*) AS c FROM teams WHERE name = 'CancelledTeamGhost';").get().c, 0);
        assert.equal(db.prepare("SELECT COUNT(*) AS c FROM commands WHERE idempotency_key = 'cancel-mid-1';").get().c, 0);
      });
      assert.equal(eventSeqs.length, 2);

      // 4. Execute still runs normally on admin & connector after cancellation.
      const globalHeartbeat = await executor.executeGlobal({
        principal: leadPrincipal,
        operation: COMMAND_OPERATIONS.ConnectionsHeartbeat,
        idempotencyKey: 'hb-1',
        payload: {},
        action: (ctx) => ({ server_time: ctx.nowIso, connector_id: world.connectorLeadId }),
      });
      assert.equal(globalHeartbeat.data.connector_id, world.connectorLeadId);
      assert.ok(adminPrincipal.isAdmin);
    } finally {
      unsub();
    }
  });

  // 5. OS server-instance.lock loss during command action forces ROLLBACK in WorkerStorageRuntime.
  const lockTempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-cmd-lockloss-'));
  try {
    const lockTenantId = crypto.randomUUID();
    const { lock, simulateLoss } = await createControllableLock(lockTempDir, 'tenant-worker', lockTenantId);
    const lockRuntime = new WorkerStorageRuntime({
      dataDir: lockTempDir,
      tenantId: lockTenantId,
      instanceLock: lock,
      acquireLock: false,
      checkpointOnClose: false,
    });
    const notifier = createEventNotifier();
    const executor = new CommandExecutor({
      storage: lockRuntime,
      notifier,
      clock: () => new Date('2026-12-01T00:20:00.000Z'),
    });

    let projectId;
    try {
      await lockRuntime.start();
      let world;
      await lockRuntime.withWrite((db) => {
        world = seedWorld(db);
        projectId = world.projectId;
      });
      const eventsFired = [];
      const unsub = notifier.subscribe(projectId, (seq) => eventsFired.push(seq));

      try {
        await assert.rejects(
          () => executor.execute({
            principal: createAdminPrincipal(),
            operation: COMMAND_OPERATIONS.MessagesSend,
            projectId,
            idempotencyKey: 'lock-loss-abort-1',
            payload: { body: 'should rollback on lock loss' },
            action: (ctx) => {
              ctx.db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
                .run(crypto.randomUUID(), 'LockLossGhost', ctx.nowIso);
              ctx.emit('message.created', crypto.randomUUID(), 1, {});
              simulateLoss();
              // Deliberately return without manually checking assertWritable(): WorkerStorageRuntime must still roll back!
              return { message_id: crypto.randomUUID(), thread_id: projectId, created_at: ctx.nowIso };
            },
          }),
          (err) => err instanceof TenantRuntimeError && err.code === 'INSTANCE_LOCK_LOST',
        );
        assert.deepEqual(eventsFired, []);
      } finally {
        unsub();
      }

      const verifyDb = new DatabaseSync(lockRuntime.databasePath, { readOnly: true });
      try {
        assert.equal(verifyDb.prepare("SELECT COUNT(*) AS c FROM teams WHERE name = 'LockLossGhost';").get().c, 0);
        assert.equal(verifyDb.prepare("SELECT COUNT(*) AS c FROM commands WHERE idempotency_key = 'lock-loss-abort-1';").get().c, 0);
        assert.equal(verifyDb.prepare('SELECT COUNT(*) AS c FROM events;').get().c, 0);
      } finally {
        verifyDb.close();
      }
    } finally {
      await lockRuntime.close({ forceAbort: true }).catch(() => {});
      await lock.release().catch(() => {});
    }
  } finally {
    fs.rmSync(lockTempDir, { recursive: true, force: true });
  }

  // 6. SQLite SQLITE_BUSY mapping propagates retryable STORAGE_BUSY and recovers cleanly.
  const busyDir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-cmd-busy-'));
  try {
    const dbPath = path.join(busyDir, 'busy.db');
    let failNextWrite = false;
    const busySessions = new SqliteSessionManager(dbPath, {
      openDatabase: (target, opts) => {
        if (failNextWrite && !opts?.readOnly) {
          throw Object.assign(new Error('SQLITE_BUSY: locked'), { errcode: 5 });
        }
        return new DatabaseSync(target, opts);
      },
    });
    await busySessions.withWrite((db) => {
      initializeStorageDatabase(db);
    });
    const busyExecutor = new CommandExecutor({ storage: busySessions });
    const admin = createAdminPrincipal();

    failNextWrite = true;
    await assert.rejects(
      () => busyExecutor.executeAdmin({
        principal: admin,
        operation: 'admin.test.busy',
        idempotencyKey: 'busy-1',
        payload: {},
        action: () => ({ ok: true }),
      }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.StorageBusy && err.retryable === true,
    );

    failNextWrite = false;
    const recovered = await busyExecutor.executeAdmin({
      principal: admin,
      operation: 'admin.test.busy',
      idempotencyKey: 'busy-1',
      payload: {},
      action: () => ({ ok: true }),
    });
    assert.equal(recovered.data.ok, true);
  } finally {
    fs.rmSync(busyDir, { recursive: true, force: true });
  }
});

test('CommandExecutor isolates post-commit subscriber faults and protects storageTransform/replay integrity', async () => {
  await withTempRuntime(async ({ runtime }) => {
    let world;
    await runtime.withWrite((db) => {
      world = seedWorld(db);
    });

    const capturedErrors = [];
    const notifier = createEventNotifier({ onError: (err) => capturedErrors.push(err) });
    const inboxNotifier = createReceiverInboxNotifier({ onError: (err) => capturedErrors.push(err) });
    const executor = new CommandExecutor({
      storage: runtime,
      notifier,
      inboxNotifier,
      clock: () => new Date('2026-12-01T00:30:00.000Z'),
    });
    const leadPrincipal = await new ConnectorAuthenticator(runtime).authenticate(world.plainTokenLead);

    const healthyProjectEvents = [];
    const healthyInboxWakes = [];
    const badProjSub = notifier.subscribe(world.projectId, () => {
      throw new Error('broken project SSE sink');
    });
    const goodProjSub = notifier.subscribe(world.projectId, (seq) => {
      healthyProjectEvents.push(seq);
    });
    const badInboxSub = inboxNotifier.subscribe(world.connectorDevId, () => {
      throw new Error('broken inbox wake hook');
    });
    const goodInboxSub = inboxNotifier.subscribe(world.connectorDevId, (pid) => {
      healthyInboxWakes.push(pid);
    });

    try {
      // 1. Committed command succeeds and notifies healthy subscribers even when faulted subscribers throw.
      const msgId = crypto.randomUUID();
      const committed = await executor.execute({
        principal: leadPrincipal,
        operation: COMMAND_OPERATIONS.MessagesSend,
        projectId: world.projectId,
        idempotencyKey: 'post-commit-isolation-1',
        payload: { body: 'durable despite bad listener' },
        action: (ctx) => {
          ctx.emit('message.created', msgId, 1, { message_id: msgId }, world.agentDevId);
          return { message_id: msgId, thread_id: world.projectId, created_at: ctx.nowIso };
        },
      });
      assert.equal(committed.data.message_id, msgId);
      assert.deepEqual(healthyProjectEvents, [committed.event_cursor]);
      assert.deepEqual(healthyInboxWakes, [world.projectId]);
      assert.equal(capturedErrors.length, 2);

      // Even an external faulty notifier injected directly into CommandExecutor cannot fail committed execute / executeSystem.
      const faultyNotifierExecutor = new CommandExecutor({
        storage: runtime,
        notifier: { notify() { throw new Error('external notifier crashed'); } },
        inboxNotifier: { notify() { throw new Error('external inbox notifier crashed'); } },
      });
      const admin = createAdminPrincipal();
      const sysCursor = await faultyNotifierExecutor.executeSystem({
        principal: admin,
        action: (ctx) => {
          ctx.emitFor(world.projectId, 'receiver.session_closed', world.agentDevId, null, {});
        },
      });
      assert.ok(sysCursor > committed.event_cursor);

      // 2. storageTransform returning invalid/null/unserializable output rejects BEFORE persisting & rolls back!
      const badTransforms = [
        () => null,
        () => undefined,
        () => ['not-an-object'],
        () => {
          const circular = {};
          circular.self = circular;
          return circular;
        },
      ];
      for (let i = 0; i < badTransforms.length; i += 1) {
        const key = `bad-transform-${i}`;
        const teamName = `ShouldRollbackTransform-${i}`;
        await assert.rejects(
          () => executor.execute({
            principal: leadPrincipal,
            operation: COMMAND_OPERATIONS.MessagesSend,
            projectId: world.projectId,
            idempotencyKey: key,
            payload: { step: i },
            storageTransform: badTransforms[i],
            action: (ctx) => {
              ctx.db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);')
                .run(crypto.randomUUID(), teamName, ctx.nowIso);
              ctx.emit('message.created', crypto.randomUUID(), 1, {});
              return { message_id: crypto.randomUUID(), thread_id: world.projectId, created_at: ctx.nowIso };
            },
          }),
          (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.InternalError,
        );
        await runtime.withRead((db) => {
          assert.equal(db.prepare('SELECT COUNT(*) AS c FROM teams WHERE name = ?;').get(teamName).c, 0);
          assert.equal(db.prepare('SELECT COUNT(*) AS c FROM commands WHERE idempotency_key = ?;').get(key).c, 0);
        });
      }

      // 3. Stored replay with malformed or imprecise `event_cursor` rejects rather than coercing to 0,
      //    while replaySchema fills missing defaults cleanly and rejects malformed present typed fields.
      const schemaKey = `schema-check-${crypto.randomUUID()}`;
      const createdId = crypto.randomUUID();
      await executor.executeAdmin({
        principal: admin,
        operation: 'admin.agents.create',
        idempotencyKey: schemaKey,
        payload: { name: 'SchemaAgent' },
        action: () => ({ agent_id: createdId, name: 'SchemaAgent', responsibilities: 'initial' }),
      });

      // Missing newly-added `responsibilities` succeeds with default; extra removed field tolerated.
      await runtime.withWrite((db) => {
        const raw = JSON.parse(db.prepare('SELECT response_json FROM commands WHERE idempotency_key = ?;').get(schemaKey).response_json);
        delete raw.data.responsibilities;
        raw.data.old_removed_field = 'legacy';
        db.prepare('UPDATE commands SET response_json = ? WHERE idempotency_key = ?;').run(JSON.stringify(raw), schemaKey);
      });
      const evolvedOk = await executor.executeAdmin({
        principal: admin,
        operation: 'admin.agents.create',
        idempotencyKey: schemaKey,
        payload: { name: 'SchemaAgent' },
        replaySchema: {
          defaults: { responsibilities: 'default-resp' },
          fields: { agent_id: 'guid', name: 'string', responsibilities: 'string' },
          skipUnknownFields: true,
        },
        action: () => { throw new Error('Should replay'); },
      });
      assert.deepEqual(evolvedOk.data, { agent_id: createdId, name: 'SchemaAgent', responsibilities: 'default-resp' });

      // Corrupt present `agent_id` in data -> fails loudly!
      await runtime.withWrite((db) => {
        const raw = JSON.parse(db.prepare('SELECT response_json FROM commands WHERE idempotency_key = ?;').get(schemaKey).response_json);
        raw.data.agent_id = 'corrupt-non-guid';
        db.prepare('UPDATE commands SET response_json = ? WHERE idempotency_key = ?;').run(JSON.stringify(raw), schemaKey);
      });
      await assert.rejects(
        () => executor.executeAdmin({
          principal: admin,
          operation: 'admin.agents.create',
          idempotencyKey: schemaKey,
          payload: { name: 'SchemaAgent' },
          replaySchema: {
            defaults: { responsibilities: 'default-resp' },
            fields: { agent_id: 'guid', name: 'string', responsibilities: 'string' },
          },
          action: () => ({}),
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.InternalError,
      );

      // Imprecise `event_cursor` (> MAX_SAFE_INTEGER) in raw stored JSON -> fails loudly instead of returning 0!
      await runtime.withWrite((db) => {
        db.prepare('UPDATE commands SET response_json = ? WHERE idempotency_key = ?;').run(
          `{"request_id":"req-1","command_id":"${crypto.randomUUID()}","data":{"agent_id":"${createdId}","name":"SchemaAgent"},"event_cursor":9007199254740993}`,
          schemaKey,
        );
      });
      await assert.rejects(
        () => executor.executeAdmin({
          principal: admin,
          operation: 'admin.agents.create',
          idempotencyKey: schemaKey,
          payload: { name: 'SchemaAgent' },
          action: () => ({}),
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.InternalError,
      );
    } finally {
      badProjSub.dispose();
      goodProjSub.dispose();
      badInboxSub.dispose();
      goodInboxSub.dispose();
    }
  });
});

test('CommandExecutor enforces non-admin revalidation contract and clarifies internal vs public retirement boundary', async () => {
  await withTempRuntime(async ({ runtime }) => {
    let world;
    await runtime.withWrite((db) => {
      world = seedWorld(db);
    });

    // 1. Default omitted `authenticator` automatically creates DB-backed ConnectorAuthenticator and revalidates.
    const defaultAuthExecutor = new CommandExecutor({ storage: runtime });
    const leadPrincipal = await new ConnectorAuthenticator(runtime).authenticate(world.plainTokenLead);
    const devPrincipal = await new ConnectorAuthenticator(runtime).authenticate(world.plainTokenDev);

    // Explicitly passing `authenticator: null` must STILL fail closed on any non-admin call (admin remains allowed).
    const noAuthExecutor = new CommandExecutor({ storage: runtime, authenticator: null });
    await assert.rejects(
      () => noAuthExecutor.execute({
        principal: leadPrincipal,
        operation: COMMAND_OPERATIONS.MessagesSend,
        projectId: world.projectId,
        idempotencyKey: 'no-auth-fail-1',
        payload: { body: 'blocked' },
        action: () => ({ message_id: crypto.randomUUID(), thread_id: world.projectId, created_at: '2026-12-01T00:00:00.000Z' }),
      }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.Unauthenticated,
    );
    const adminOk = await noAuthExecutor.executeAdmin({
      principal: createAdminPrincipal(),
      operation: 'admin.teams.list_probe',
      idempotencyKey: 'no-auth-admin-ok',
      payload: {},
      action: () => ({ ok: true }),
    });
    assert.equal(adminOk.data.ok, true);

    // ReceiverCredential non-admin principal is rejected cleanly (`401 UNAUTHENTICATED`).
    await assert.rejects(
      () => defaultAuthExecutor.execute({
        principal: createReceiverCredentialPrincipal('rcv-cred-1'),
        operation: COMMAND_OPERATIONS.InboxAck,
        projectId: world.projectId,
        idempotencyKey: 'rcv-cred-reject-1',
        payload: {},
        action: () => ({}),
      }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.Unauthenticated,
    );

    // 2. Internal/historical executor allows legacy operations (permission-checked, output-indexed, replayable),
    //    while public entrypoints (`executePublic` / `enforcePublicRetirement: true`) reject them with `422 UNSUPPORTED_CAPABILITY`.
    const taskId = crypto.randomUUID();
    const runId = crypto.randomUUID();
    const legacyKey = 'legacy-internal-claim-1';

    // Dev connector lacks `runs.execute` -> internal `tasks.claim` rejects with `403 FORBIDDEN`.
    await assert.rejects(
      () => defaultAuthExecutor.execute({
        principal: devPrincipal,
        operation: COMMAND_OPERATIONS.TasksClaim,
        projectId: world.projectId,
        idempotencyKey: legacyKey,
        payload: { task_id: taskId, expected_version: 1 },
        action: () => ({}),
      }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.Forbidden,
    );

    // Lead connector holds `runs.execute` -> internal historical path executes & persists `entity_kind = 'task'`.
    const internalClaim = await defaultAuthExecutor.execute({
      principal: leadPrincipal,
      operation: COMMAND_OPERATIONS.TasksClaim,
      projectId: world.projectId,
      idempotencyKey: legacyKey,
      payload: { task_id: taskId, expected_version: 1 },
      action: (ctx) => {
        ctx.emit('task.claimed', taskId, 2, { run_id: runId });
        return { task_id: taskId, run_id: runId, task_state: 'running', version: 2 };
      },
    });
    assert.equal(internalClaim.data.task_id, taskId);
    await runtime.withRead((db) => {
      const row = db.prepare('SELECT entity_kind, entity_id FROM commands WHERE id = ?;').get(internalClaim.command_id);
      assert.equal(row.entity_kind, 'task');
      assert.equal(row.entity_id, taskId);
    });

    // Public boundary rejects retired prefixes AND `interactions.create` with `task_acceptance` BEFORE entering executor/DB.
    const publicExecutor = new CommandExecutor({ storage: runtime, enforcePublicRetirement: true });
    for (const retiredReq of [
      { operation: COMMAND_OPERATIONS.TasksClaim, payload: { task_id: taskId, expected_version: 1 } },
      { operation: COMMAND_OPERATIONS.ProposalsCreate, payload: {} },
      { operation: COMMAND_OPERATIONS.ExecutionsRequest, payload: {} },
      { operation: COMMAND_OPERATIONS.HandoffsPropose, payload: {} },
      { operation: COMMAND_OPERATIONS.ArtifactsSubmit, payload: {} },
      { operation: COMMAND_OPERATIONS.ReviewsSubmit, payload: {} },
      { operation: COMMAND_OPERATIONS.InteractionsCreate, payload: { kind: 'task_acceptance' } },
    ]) {
      await assert.rejects(
        () => defaultAuthExecutor.executePublic({
          principal: leadPrincipal,
          projectId: world.projectId,
          idempotencyKey: 'retired-public-reject-1',
          operation: retiredReq.operation,
          payload: retiredReq.payload,
          action: () => { throw new Error('Public retired request must not reach handler'); },
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.UnsupportedCapability,
      );
      await assert.rejects(
        () => publicExecutor.execute({
          principal: leadPrincipal,
          projectId: world.projectId,
          idempotencyKey: 'retired-public-reject-2',
          operation: retiredReq.operation,
          payload: retiredReq.payload,
          action: () => { throw new Error('Enforced executor must reject retired request'); },
        }),
        (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.UnsupportedCapability,
      );
    }

    // Valid open public command succeeds cleanly through `executePublic`.
    const intId = crypto.randomUUID();
    const openPublicOk = await defaultAuthExecutor.executePublic({
      principal: leadPrincipal,
      projectId: world.projectId,
      idempotencyKey: 'open-public-interaction-1',
      operation: COMMAND_OPERATIONS.InteractionsCreate,
      payload: { kind: 'confirm', title: 'Proceed?' },
      action: () => ({ interaction_id: intId, state: 'pending' }),
    });
    assert.equal(openPublicOk.data.interaction_id, intId);
  });
});
