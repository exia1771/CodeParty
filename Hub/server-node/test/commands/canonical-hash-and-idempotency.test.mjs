import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import test from 'node:test';
import {
  COMMAND_OPERATIONS,
  ConnectorAuthenticator,
  PRINCIPAL_KIND,
  computeCommandRequestHash,
  createAdminPrincipal,
  createEventNotifier,
  createReceiverCredentialPrincipal,
  createReceiverInboxNotifier,
  describeActionOutput,
  normalizeDtoPayload,
  parseActionOutputIndex,
  parseStoredCommandReplay,
  requireSupportedCommandOperation,
  requireSupportedPublicCommandRequest,
  validateIdempotencyKey,
} from '../../src/commands/index.mjs';
import { BUSINESS_ERROR_CODES, BusinessError } from '../../src/contracts/errors.mjs';
import { RawJsonNumber, canonicalSerialize } from '../../src/contracts/json.mjs';
import { sha256Hex } from '../../src/crypto/secrets.mjs';
import { initializeStorageDatabase } from '../../src/storage/migrations/index.mjs';
import { SqliteSessionManager } from '../../src/storage/sqlite-session.mjs';

async function withTempDbSession(fn) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'hub-cmd-unit-'));
  const dbPath = path.join(dir, 'harnesshub.db');
  const sessions = new SqliteSessionManager(dbPath);
  try {
    await sessions.withWrite((db) => {
      initializeStorageDatabase(db);
    });
    return await fn({ dir, dbPath, sessions });
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

function seedAuthWorld(db, nowIso = '2026-12-01T00:00:00.000Z') {
  const teamId = crypto.randomUUID();
  const agentId = crypto.randomUUID();
  const groupProjectId = crypto.randomUUID();
  const archivedProjectId = crypto.randomUUID();
  const taskProjectId = crypto.randomUUID();
  const unmemberedGroupId = crypto.randomUUID();
  const orphanedTaskProjectId = crypto.randomUUID();
  const connectorId = crypto.randomUUID();
  const tokenId = crypto.randomUUID();
  const plainToken = `hhc.secret.${crypto.randomBytes(24).toString('hex')}`;
  const digest = sha256Hex(plainToken);

  db.prepare('INSERT INTO teams (id, name, created_at) VALUES (?, ?, ?);').run(teamId, 'Team One', nowIso);
  db.prepare(
    'INSERT INTO agents (id, team_id, name, role, responsibilities, permissions_json, archived, version, show_thoughts) VALUES (?, ?, ?, ?, ?, ?, 0, 1, 1);',
  ).run(agentId, teamId, 'HarnessA', 'developer', 'Code', JSON.stringify(['messages.send', 'runs.execute']));

  db.prepare(
    `INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind)
     VALUES (?, ?, 'Group Active', 0, 1, ?, 'group');`,
  ).run(groupProjectId, teamId, nowIso);
  db.prepare(
    `INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, archived_at)
     VALUES (?, ?, 'Group Archived', 0, 1, ?, 'group', ?);`,
  ).run(archivedProjectId, teamId, nowIso, nowIso);
  db.prepare(
    `INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, group_project_id, root_task_id)
     VALUES (?, ?, 'Task Membered', 0, 1, ?, 'task', ?, ?);`,
  ).run(taskProjectId, teamId, nowIso, groupProjectId, crypto.randomUUID());
  db.prepare(
    `INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind)
     VALUES (?, ?, 'Other Group', 0, 1, ?, 'group');`,
  ).run(unmemberedGroupId, teamId, nowIso);
  db.prepare(
    `INSERT INTO projects (id, team_id, name, dispatch_paused, version, created_at, conversation_kind, group_project_id, root_task_id)
     VALUES (?, ?, 'Task Unmembered', 0, 1, ?, 'task', ?, ?);`,
  ).run(orphanedTaskProjectId, teamId, nowIso, unmemberedGroupId, crypto.randomUUID());

  db.prepare(
    `INSERT INTO project_members (project_id, agent_id, joined_at, added_by_principal_id, membership_id)
     VALUES (?, ?, ?, 'local-user', ?);`,
  ).run(groupProjectId, agentId, nowIso, crypto.randomUUID());

  const allowlist = [groupProjectId, archivedProjectId, taskProjectId, orphanedTaskProjectId, unmemberedGroupId];
  db.prepare(
    `INSERT INTO connectors (id, agent_id, project_allowlist_json, entry_type, capabilities_json)
     VALUES (?, ?, ?, 'http', '[]');`,
  ).run(connectorId, agentId, JSON.stringify(allowlist));
  db.prepare(
    `INSERT INTO access_tokens (id, connector_id, token_digest, expires_at, revoked_at)
     VALUES (?, ?, ?, ?, NULL);`,
  ).run(tokenId, connectorId, digest, '2026-12-31T00:00:00.000Z');

  return {
    teamId,
    agentId,
    groupProjectId,
    archivedProjectId,
    taskProjectId,
    unmemberedGroupId,
    orphanedTaskProjectId,
    connectorId,
    tokenId,
    plainToken,
  };
}

test('validateIdempotencyKey, parseActionOutputIndex, describeActionOutput, and requireSupportedCommandOperation match C# rules', () => {
  assert.equal(validateIdempotencyKey('act:e0123:1'), 'act:e0123:1');
  assert.equal(validateIdempotencyKey('!~_max-128' + 'a'.repeat(118)), '!~_max-128' + 'a'.repeat(118));

  for (const bad of ['', null, undefined, 123, 'has space', 'has\nnewline', 'non\x7fascii', 'ütf8', 'a'.repeat(129)]) {
    assert.throws(
      () => validateIdempotencyKey(bad),
      (err) => err instanceof BusinessError &&
        err.code === BUSINESS_ERROR_CODES.ValidationError &&
        err.details?.field === 'idempotency_key',
    );
  }

  assert.equal(parseActionOutputIndex('act:eabc:1', 'act:eabc:'), 1);
  assert.equal(parseActionOutputIndex('act:eabc:50', 'act:eabc:'), 50);
  for (const nonIndex of ['act:eabc:0', 'act:eabc:01', 'act:eabc:51', 'act:eabc:1a', 'act:other:1', 'random']) {
    assert.equal(parseActionOutputIndex(nonIndex, 'act:eabc:'), null);
  }

  const msgId = crypto.randomUUID().toUpperCase();
  const intId = crypto.randomUUID();
  assert.deepEqual(
    describeActionOutput(COMMAND_OPERATIONS.MessagesSend, { message_id: msgId }),
    { kind: 'message', id: msgId.toLowerCase() },
  );
  assert.deepEqual(
    describeActionOutput(COMMAND_OPERATIONS.InteractionsCreate, { interaction_id: intId }),
    { kind: 'interaction', id: intId },
  );
  assert.deepEqual(
    describeActionOutput(COMMAND_OPERATIONS.InteractionsWithdraw, { interaction_id: intId }),
    { kind: 'interaction', id: intId },
  );
  assert.equal(describeActionOutput(COMMAND_OPERATIONS.InboxAck, { acknowledged_count: 2 }), null);
  assert.equal(describeActionOutput(COMMAND_OPERATIONS.ReceiversReport, { state: 'ready' }), null);
  assert.equal(describeActionOutput(COMMAND_OPERATIONS.MessagesSend, { message_id: 'not-a-guid' }), null);

  for (const retired of ['tasks.claim', 'proposals.create', 'executions.request', 'handoffs.propose', 'artifacts.submit', 'reviews.submit']) {
    assert.throws(
      () => requireSupportedCommandOperation(retired),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.UnsupportedCapability,
    );
  }
  requireSupportedCommandOperation(COMMAND_OPERATIONS.MessagesSend);
  requireSupportedCommandOperation(COMMAND_OPERATIONS.InteractionsCreate);
});

test('computeCommandRequestHash & normalizeDtoPayload produce C# CanonicalJson.HashRequest parity', () => {
  const projectId = 'A1B2C3D4-E5F6-4789-ABCD-0123456789EF';
  const expectedEnvelope =
    '{"contract_version":"1.0","operation":"messages.send","payload":{"10":"ten","2":"two","body":"a\\u003Cb\\u003E\\u0026\\u0027c+\\u0060\\u4E2D","parent_message_id":null,"scale":1.0},"project_id":"a1b2c3d4-e5f6-4789-abcd-0123456789ef"}';
  const expectedEnvelopeFixedPlus = expectedEnvelope.replace('+', '\\u002B');
  const expectedHash = crypto.createHash('sha256').update(expectedEnvelopeFixedPlus, 'utf8').digest('hex');

  const normalizedA = normalizeDtoPayload(
    {
      body: 'a<b>&\'c+`中',
      2: 'two',
      10: 'ten',
      scale: new RawJsonNumber('1.0'),
    },
    { body: '', parent_message_id: null },
  );
  const normalizedB = normalizeDtoPayload(
    {
      scale: new RawJsonNumber('1.0'),
      parent_message_id: null,
      10: 'ten',
      body: 'a<b>&\'c+`中',
      2: 'two',
    },
    { body: '', parent_message_id: null },
  );

  const hashA = computeCommandRequestHash({
    projectId,
    operation: COMMAND_OPERATIONS.MessagesSend,
    payload: normalizedA,
  });
  const hashB = computeCommandRequestHash({
    projectId: projectId.toLowerCase(),
    operation: COMMAND_OPERATIONS.MessagesSend,
    payload: normalizedB,
  });
  const rawHash = computeCommandRequestHash({
    projectId,
    operation: COMMAND_OPERATIONS.MessagesSend,
    rawPayloadJson: '{"2":"two","10":"ten","parent_message_id":null,"body":"a<b>&\'c+`中","scale":1.0}',
  });

  assert.equal(hashA, expectedHash);
  assert.equal(hashB, expectedHash);
  assert.equal(rawHash, expectedHash);

  // Scope fields (`projectId`, `operation`, `contractVersion`, `requestIdentity`) all affect hash.
  assert.notEqual(
    computeCommandRequestHash({ projectId: null, operation: COMMAND_OPERATIONS.MessagesSend, payload: normalizedA }),
    expectedHash,
  );
  assert.notEqual(
    computeCommandRequestHash({ projectId, operation: COMMAND_OPERATIONS.InboxAck, payload: normalizedA }),
    expectedHash,
  );
  assert.notEqual(
    computeCommandRequestHash({
      projectId,
      operation: COMMAND_OPERATIONS.MessagesSend,
      payload: normalizedA,
      requestIdentity: { upload_id: 'abc', request: normalizedA },
    }),
    expectedHash,
  );
  assert.equal(
    canonicalSerialize({ z: 1, a: null }),
    '{"a":null,"z":1}',
  );
});

test('parseStoredCommandReplay handles legacy schema evolution and rejects unreadable payloads', () => {
  const mutatedStored = JSON.stringify({
    request_id: 'req-001',
    command_id: '11111111-1111-4111-8111-111111111111',
    event_cursor: 7,
    data: {
      agent_id: '22222222-2222-4222-8222-222222222222',
      field_from_a_newer_build: true,
    },
  });

  const replayed = parseStoredCommandReplay(mutatedStored);
  assert.equal(replayed.request_id, 'req-001');
  assert.equal(replayed.event_cursor, 7);
  assert.equal(replayed.data.agent_id, '22222222-2222-4222-8222-222222222222');
  assert.equal(replayed.data.field_from_a_newer_build, true);

  for (const corrupt of ['', 'not-json', '{}', '{"request_id":"r","command_id":"c","data":null}']) {
    assert.throws(
      () => parseStoredCommandReplay(corrupt),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.InternalError,
    );
  }
});

test('ConnectorAuthenticator authenticates, throttles 60s last_seen_at writes, scopes projects, and fails closed on revocation', async () => {
  await withTempDbSession(async ({ dbPath, sessions }) => {
    let seeded;
    await sessions.withWrite((db) => {
      seeded = seedAuthWorld(db, '2026-12-01T00:00:00.000Z');
    });

    let nowMs = Date.parse('2026-12-01T00:01:00.000Z');
    const auth = new ConnectorAuthenticator(sessions, { clock: () => new Date(nowMs) });

    // 1. Authenticate valid bearer token -> populates allowlist excluding archived & unmembered task scope.
    const principal1 = await auth.authenticate(seeded.plainToken);
    assert.equal(principal1.kind, PRINCIPAL_KIND.Connector);
    assert.equal(principal1.principalId, seeded.connectorId);
    assert.equal(principal1.agentId, seeded.agentId);
    assert.equal(principal1.canAccess(seeded.groupProjectId), true);
    assert.equal(principal1.canAccess(seeded.taskProjectId), true);
    assert.equal(principal1.canAccess(seeded.archivedProjectId), false);
    assert.equal(principal1.canAccess(seeded.orphanedTaskProjectId), false);
    assert.equal(principal1.hasPermission('messages.send'), true);

    await sessions.withRead((db) => {
      const row = db.prepare('SELECT last_seen_at FROM connectors WHERE id = ?;').get(seeded.connectorId);
      assert.equal(row.last_seen_at, '2026-12-01T00:01:00.000Z');
    });

    // 2. Within 60s window -> last_seen_at is NOT rewritten.
    nowMs += 30_000;
    await auth.authenticate(seeded.plainToken);
    await sessions.withRead((db) => {
      const row = db.prepare('SELECT last_seen_at FROM connectors WHERE id = ?;').get(seeded.connectorId);
      assert.equal(row.last_seen_at, '2026-12-01T00:01:00.000Z');
    });

    // 3. Past 60s window with STORAGE_BUSY during touch -> authentication still succeeds.
    nowMs += 40_000; // +70s since last write
    let failBusyWrite = false;
    const busySessions = new SqliteSessionManager(dbPath, {
      openDatabase: (target, opts) => {
        if (failBusyWrite && !opts?.readOnly) {
          throw Object.assign(new Error('SQLITE_BUSY'), { errcode: 5 });
        }
        return new DatabaseSync(target, opts);
      },
    });
    busySessions.ensureInitialized();
    failBusyWrite = true;
    const busyAuth = new ConnectorAuthenticator(busySessions, { clock: () => new Date(nowMs) });
    const principalDuringBusy = await busyAuth.authenticate(seeded.plainToken);
    assert.equal(principalDuringBusy.connectorId, seeded.connectorId);

    // 4. Unknown/empty tokens -> 401 UNAUTHENTICATED; expired/revoked -> 401 TOKEN_REVOKED.
    await assert.rejects(
      () => auth.authenticate('   '),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.Unauthenticated,
    );
    await assert.rejects(
      () => auth.authenticate('hhc.unknown.000000000000000000000000000000000000000000000000'),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.Unauthenticated,
    );

    // Admin & receiver credentials work as expected.
    const admin = createAdminPrincipal();
    assert.equal((await auth.revalidate(admin)).isAdmin, true);
    const receiverCred = createReceiverCredentialPrincipal('rcv-1');
    assert.equal(receiverCred.canAccess(seeded.groupProjectId), false);
    assert.equal(receiverCred.hasPermission('messages.send'), false);

    // Revoking token prevents both authenticate() and revalidate().
    await sessions.withWrite((db) => {
      db.prepare('UPDATE access_tokens SET revoked_at = ? WHERE id = ?;').run('2026-12-01T00:03:00.000Z', seeded.tokenId);
    });
    await assert.rejects(
      () => auth.revalidate(principal1),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.TokenRevoked,
    );
    await assert.rejects(
      () => auth.authenticate(seeded.plainToken),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.TokenRevoked,
    );
  });
});

test('parseStoredCommandReplay distinguishes missing fields from malformed/imprecise values and never coerces invalid event_cursor to 0', () => {
  const validAgentId = crypto.randomUUID().toUpperCase();
  const validCommandId = crypto.randomUUID();

  // Omitted event_cursor keeps CLR default 0; missing new field takes default; unknown removed field skips cleanly.
  const missingCursorAndField = JSON.stringify({
    request_id: 'req-legacy',
    command_id: validCommandId.toUpperCase(),
    data: {
      agent_id: validAgentId,
      field_from_a_newer_build: true,
    },
  });
  const evolved = parseStoredCommandReplay(missingCursorAndField, {
    defaults: { responsibilities: '' },
    fields: { agent_id: 'guid', responsibilities: 'string' },
    skipUnknownFields: true,
  });
  assert.equal(evolved.event_cursor, 0);
  assert.equal(evolved.command_id, validCommandId);
  assert.deepEqual(evolved.data, { agent_id: validAgentId.toLowerCase(), responsibilities: '' });

  // Present malformed or imprecise event_cursor / command_id / request_id / data numbers must fail explicitly.
  const invalidPayloads = [
    `{"request_id":"req-1","command_id":"${validCommandId}","event_cursor":null,"data":{"ok":true}}`,
    `{"request_id":"req-1","command_id":"${validCommandId}","event_cursor":-1,"data":{"ok":true}}`,
    `{"request_id":"req-1","command_id":"${validCommandId}","event_cursor":1.5,"data":{"ok":true}}`,
    `{"request_id":"req-1","command_id":"${validCommandId}","event_cursor":"7","data":{"ok":true}}`,
    `{"request_id":"req-1","command_id":"${validCommandId}","event_cursor":9007199254740993,"data":{"ok":true}}`,
    `{"request_id":"req-1","command_id":"${validCommandId}","event_cursor":1e309,"data":{"ok":true}}`,
    `{"request_id":"req-1","command_id":"not-a-uuid","event_cursor":1,"data":{"ok":true}}`,
    `{"request_id":"","command_id":"${validCommandId}","event_cursor":1,"data":{"ok":true}}`,
    `{"request_id":"req-1","command_id":"${validCommandId}","event_cursor":1,"data":["array-not-dto"]}`,
    `{"request_id":"req-1","command_id":"${validCommandId}","event_cursor":1,"data":{"count":9007199254740993}}`,
    `{"request_id":"req-1","command_id":"${validCommandId}","event_cursor":1,"data":{"overflow":1e309}}`,
  ];
  for (const raw of invalidPayloads) {
    assert.throws(
      () => parseStoredCommandReplay(raw),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.InternalError,
    );
  }

  // Typed schema fields reject malformed present values rather than coercing/ignoring them.
  const malformedFieldRows = [
    `{"request_id":"r","command_id":"${validCommandId}","event_cursor":1,"data":{"agent_id":"not-a-uuid"}}`,
    `{"request_id":"r","command_id":"${validCommandId}","event_cursor":1,"data":{"agent_id":"${validAgentId}","version":"not-int"}}`,
    `{"request_id":"r","command_id":"${validCommandId}","event_cursor":1,"data":{"agent_id":"${validAgentId}","created_at":"bad-time"}}`,
  ];
  for (const raw of malformedFieldRows) {
    assert.throws(
      () => parseStoredCommandReplay(raw, {
        defaults: { responsibilities: '' },
        fields: { agent_id: 'guid', version: 'safe_int', created_at: 'timestamp', responsibilities: 'string' },
      }),
      (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.InternalError,
    );
  }
});

test('createEventNotifier & createReceiverInboxNotifier isolate subscriber errors, enforce bounded capacity, and deduplicate inbox wakes', () => {
  const capturedErrors = [];
  const notifier = createEventNotifier({ capacity: 3, onError: (err) => capturedErrors.push(err) });
  const inboxNotifier = createReceiverInboxNotifier({ capacity: 3, onError: (err) => capturedErrors.push(err) });
  const projectId = crypto.randomUUID();
  const connectorId = crypto.randomUUID();

  const healthyEvents = [];
  const unsubBad = notifier.subscribe(projectId, () => {
    throw new Error('subscriber-1 exploded');
  });
  const subGood = notifier.subscribe(projectId, (seq) => {
    healthyEvents.push(seq);
  });

  // Pushing 5 sequences must never throw despite subscriber #1 failing, and keeps bounded DropOldest [3, 4, 5].
  for (const seq of [1, 2, 3, 4, 5]) {
    notifier.notify(projectId, seq);
  }
  assert.deepEqual(healthyEvents, [1, 2, 3, 4, 5]);
  assert.deepEqual(subGood.drain(), [3, 4, 5]);
  assert.equal(capturedErrors.length, 5);
  unsubBad.dispose();
  subGood.dispose();

  // ReceiverInboxNotifier deduplicates identical project wakes until drained and isolates callback failures.
  const badWakes = [];
  const goodWakes = [];
  const inboxBad = inboxNotifier.subscribe(connectorId, (pid) => {
    badWakes.push(pid);
    throw new Error('inbox wake failed');
  });
  const inboxGood = inboxNotifier.subscribe(connectorId, (pid) => {
    goodWakes.push(pid);
  });

  const p1 = crypto.randomUUID();
  const p2 = crypto.randomUUID();
  const p3 = crypto.randomUUID();
  const p4Overflow = crypto.randomUUID();
  inboxNotifier.notify(connectorId, p1);
  inboxNotifier.notify(connectorId, p1); // duplicate before drain -> deduplicated & no second wake
  inboxNotifier.notify(connectorId, p2);
  inboxNotifier.notify(connectorId, p3);
  inboxNotifier.notify(connectorId, p4Overflow); // exceeds capacity=3 -> ignored cleanly until drained

  assert.deepEqual(badWakes, [p1, p2, p3]);
  assert.deepEqual(goodWakes, [p1, p2, p3]);
  assert.deepEqual(inboxGood.drain(), [p1, p2, p3]);
  assert.deepEqual(inboxBad.drain(), [p1, p2, p3]);

  // After drain, new project fits again.
  inboxNotifier.notify(connectorId, p4Overflow);
  assert.deepEqual(inboxGood.drain(), [p4Overflow]);
  inboxBad.dispose();
  inboxGood.dispose();

  // Public retirement contract includes task_acceptance interaction kind check.
  assert.throws(
    () => requireSupportedPublicCommandRequest(COMMAND_OPERATIONS.InteractionsCreate, { kind: 'task_acceptance' }),
    (err) => err instanceof BusinessError && err.code === BUSINESS_ERROR_CODES.UnsupportedCapability,
  );
  requireSupportedPublicCommandRequest(COMMAND_OPERATIONS.InteractionsCreate, { kind: 'confirm' });
});
