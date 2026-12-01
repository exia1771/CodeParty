/**
 * C# parity tests for `QueryService.GetMessagesAsync` / `ReadBranchMessages` against a real
 * `WorkerStorageRuntime` SQLite database: current active branch only, flattened threads, `before`
 * keyset paging with branch-bound cursors, cleared/deleted history, permissions, attachments,
 * author/reply projections and the desktop history-card envelope with exact numeric values.
 */
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import test from 'node:test';

import { createExecutionPrincipal, PRINCIPAL_KIND } from '../../src/commands/principal.mjs';
import { BUSINESS_ERROR_CODES } from '../../src/contracts/errors.mjs';
import { encodeCursor } from '../../src/contracts/json.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';
import {
  compareGuidD,
  createMessageQueryService,
  createMessagesDesktopHandler,
} from '../../src/queries/messages/index.mjs';
import {
  seedAgent,
  seedConnector,
  seedConversationBranch,
  seedMessage,
  seedProject,
  seedProjectMember,
  seedTeam,
  withStorageRuntime,
} from '../project-queries/helpers.mjs';

const CLOCK = Object.freeze({ utcNowMs: () => Date.parse('2026-02-01T10:00:00.000Z') });
const METHOD = 'GetMessagesAsync(System.Guid,System.String,System.Nullable`1[System.Guid])';

function adminPrincipal() {
  return createExecutionPrincipal({
    principalId: 'local-user',
    kind: PRINCIPAL_KIND.UserAdmin,
  });
}

function insertEvent(db, { seq, projectId, messageId, createdAt }) {
  db.prepare(
    'INSERT INTO events (seq, event_id, project_id, type, entity_id, payload_json, created_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?)',
  ).run(seq, crypto.randomUUID(), projectId, 'message.created', messageId, '{}', createdAt);
}

function seedConversation(db) {
  const teamId = seedTeam(db, { name: 'Message Team', user_call_name: 'Captain' });
  const agentId = seedAgent(db, { team_id: teamId, name: 'Alice' });
  const connectorId = seedConnector(db, { agent_id: agentId });

  const projectId = seedProject(db, {
    team_id: teamId,
    name: 'Message Group',
    created_at: '2026-01-01T00:00:00.000Z',
    branch_revision: 2,
  });
  const branchId = seedConversationBranch(db, {
    project_id: projectId,
    ordinal: 1,
    history_cleared_after_seq: 20,
  });
  const otherBranchId = seedConversationBranch(db, { project_id: projectId, ordinal: 2 });
  db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);
  seedProjectMember(db, {
    project_id: projectId,
    agent_id: agentId,
    participation_connector_id: connectorId,
  });

  const erased = seedMessage(db, {
    project_id: projectId,
    branch_id: branchId,
    body: 'synthetic erased root',
    created_at: '2026-01-01T00:00:00.500Z',
  });
  insertEvent(db, { seq: 10, projectId, messageId: erased, createdAt: '2026-01-01T00:00:00.500Z' });

  const rootA = seedMessage(db, {
    project_id: projectId,
    branch_id: branchId,
    body: 'synthetic root A',
    created_at: '2026-01-01T00:00:01.000Z',
  });
  insertEvent(db, { seq: 21, projectId, messageId: rootA, createdAt: '2026-01-01T00:00:01.000Z' });
  const rootB = seedMessage(db, {
    project_id: projectId,
    branch_id: branchId,
    body: 'synthetic root B',
    created_at: '2026-01-01T00:00:02.000Z',
  });
  insertEvent(db, { seq: 22, projectId, messageId: rootB, createdAt: '2026-01-01T00:00:02.000Z' });
  const replyB1 = seedMessage(db, {
    project_id: projectId,
    branch_id: branchId,
    parent_message_id: rootB,
    reply_to_message_id: rootB,
    body: 'synthetic reply B1',
    created_at: '2026-01-01T00:00:02.100Z',
  });
  insertEvent(db, { seq: 31, projectId, messageId: replyB1, createdAt: '2026-01-01T00:00:02.100Z' });
  const replyB2 = seedMessage(db, {
    project_id: projectId,
    branch_id: branchId,
    parent_message_id: rootB,
    reply_to_message_id: replyB1,
    body: 'synthetic reply B2',
    created_at: '2026-01-01T00:00:02.200Z',
  });
  insertEvent(db, { seq: 32, projectId, messageId: replyB2, createdAt: '2026-01-01T00:00:02.200Z' });

  const interactionId = crypto.randomUUID();
  const cardMessage = seedMessage(db, {
    project_id: projectId,
    branch_id: branchId,
    kind: 'interaction',
    body: '',
    created_at: '2026-01-01T00:00:03.000Z',
  });
  db.prepare('UPDATE messages SET interaction_id = ? WHERE id = ?').run(interactionId, cardMessage);
  insertEvent(db, { seq: 23, projectId, messageId: cardMessage, createdAt: '2026-01-01T00:00:03.000Z' });
  db.prepare(
    'INSERT INTO interactions ('
    + 'id, project_id, message_id, requester_agent_id, requester_connector_id, membership_id, kind, title, body, '
    + 'options_json, min_selections, max_selections, allow_text, action_json, native_ref, task_id, run_id, state, '
    + 'close_reason, close_detail, version, created_at, expires_at, closed_at, response_decision, '
    + 'response_option_ids_json, response_text, answered_by, answered_at, delivery_state, body_format, '
    + 'approval_options_json, receiver_context_json, steps_json, response_step_answers_json'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    interactionId,
    projectId,
    cardMessage,
    agentId,
    connectorId,
    db.prepare('SELECT membership_id FROM project_members WHERE project_id = ? AND agent_id = ?').get(projectId, agentId).membership_id,
    'text',
    'Synthetic question',
    null,
    '[]',
    null,
    null,
    0,
    null,
    'fixed-ref',
    null,
    null,
    'answered',
    null,
    null,
    7,
    '2026-01-01T00:00:03.000Z',
    '2026-01-01T00:10:03.000Z',
    null,
    null,
    '[]',
    'Fixed answer',
    'local_user',
    '2026-01-01T00:00:03.250Z',
    'received',
    'plain',
    '[]',
    null,
    null,
    null,
  );

  const rootC = seedMessage(db, {
    project_id: projectId,
    branch_id: branchId,
    author_principal_id: connectorId,
    author_agent_id: agentId,
    body: 'synthetic root C',
    created_at: '2026-01-01T00:00:04.000Z',
  });
  db.prepare('UPDATE messages SET author_connector_name = ? WHERE id = ?').run('codex', rootC);
  insertEvent(db, { seq: 24, projectId, messageId: rootC, createdAt: '2026-01-01T00:00:04.000Z' });

  db.prepare(
    'INSERT INTO message_attachments (id, message_id, project_id, ordinal, kind, name, media_type, byte_size, sha256, storage_ref, width, height, created_at) '
    + 'VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    crypto.randomUUID(),
    rootC,
    projectId,
    0,
    'image',
    'synthetic.png',
    'image/png',
    1_234_567_890_123,
    'a'.repeat(64),
    `attachments/${'a'.repeat(64)}.png`,
    640,
    480,
    '2026-01-01T00:00:04.000Z',
  );

  const otherBranchMessage = seedMessage(db, {
    project_id: projectId,
    branch_id: otherBranchId,
    body: 'synthetic other branch root',
    created_at: '2026-01-01T00:00:05.000Z',
  });
  insertEvent(db, { seq: 40, projectId, messageId: otherBranchMessage, createdAt: '2026-01-01T00:00:05.000Z' });

  return {
    teamId,
    agentId,
    connectorId,
    projectId,
    branchId,
    otherBranchId,
    erased,
    rootA,
    rootB,
    replyB1,
    replyB2,
    cardMessage,
    interactionId,
    rootC,
    otherBranchMessage,
  };
}

test('GetMessagesAsync matches C# current-branch roots, thread replies, before paging, cleared history, and card projection', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => seedConversation(db));
    const service = createMessageQueryService({ storage: runtime, clock: CLOCK, pageSize: 2 });
    const principal = adminPrincipal();

    const page1 = await service.getMessages(seeded.projectId, { principal });
    assert.deepEqual(
      page1.items.map((item) => item.message_id),
      [seeded.cardMessage, seeded.rootC],
      'newest page is returned oldest-first and excludes the erased/other-branch roots',
    );
    assert.notEqual(page1.nextCursor, null);
    assert.equal(page1.items[0].kind, 'interaction');
    assert.equal(page1.items[0].thread_id, seeded.cardMessage);
    assert.equal(page1.items[0].reply_count, 0);
    assert.equal(page1.clientMessageIds[seeded.rootC].length > 0, true);

    const card = page1.historyCards[seeded.cardMessage];
    assert.ok(card, 'admin top-level read must carry history cards');
    assert.equal(card.interaction_id, seeded.interactionId);
    assert.equal(card.message_id, seeded.cardMessage);
    assert.equal(card.kind, 'text');
    assert.equal(card.state, 'answered');
    assert.equal(card.version, 7);
    assert.equal(card.body_format, 'plain');
    assert.deepEqual(card.options, []);
    assert.deepEqual(card.approval_options, []);
    assert.equal(card.native_ref, null);
    assert.equal(card.response.text, 'Fixed answer');
    assert.equal(card.response.answered_by, 'local_user');
    assert.equal(card.response.option_ids.length, 0);
    assert.equal(card.expires_at, '2026-01-01T00:10:03.000Z');
    assert.equal(card.created_at, '2026-01-01T00:00:03.000Z');
    assert.equal(Object.hasOwn(card, 'steps'), false);

    const rootC = page1.items[1];
    assert.equal(rootC.author_name, 'Alice');
    assert.equal(rootC.author_connector_name, 'codex');
    assert.equal(rootC.attachments.length, 1);
    assert.equal(rootC.attachments[0].byte_size, 1_234_567_890_123);
    assert.equal(rootC.attachments[0].width, 640);
    assert.equal(rootC.attachments[0].height, 480);
    assert.equal(rootC.attachments[0].storage_ref, `attachments/${'a'.repeat(64)}.png`);

    const page2 = await service.getMessages(seeded.projectId, { before: page1.nextCursor, principal });
    assert.deepEqual(page2.items.map((item) => item.message_id), [seeded.rootA, seeded.rootB]);
    assert.equal(page2.nextCursor, null);
    assert.equal(page2.items[0].author_name, 'Captain');
    assert.equal(page2.items[1].reply_count, 2);
    assert.equal(page2.items[1].last_reply_at, '2026-01-01T00:00:02.200Z');
    assert.deepEqual(page2.historyCards, {}, 'no card on this page yields an empty map, not null');

    const fullPageService = createMessageQueryService({ storage: runtime, clock: CLOCK });
    const thread = await fullPageService.getMessages(seeded.projectId, { threadId: seeded.rootB, principal });
    assert.deepEqual(
      thread.items.map((item) => item.message_id),
      [seeded.rootB, seeded.replyB1, seeded.replyB2],
      'thread reads return the root plus exact replies in ascending order',
    );
    assert.equal(thread.nextCursor, null);
    assert.equal(thread.historyCards, null, 'thread reads do not load history cards');

    const erasedVisible = [page1, page2].some(
      (page) => page.items.some((item) => item.message_id === seeded.erased),
    );
    assert.equal(erasedVisible, false, 'cleared history must stay hidden');
    const otherBranchVisible = [page1, page2].some(
      (page) => page.items.some((item) => item.message_id === seeded.otherBranchMessage),
    );
    assert.equal(otherBranchVisible, false, 'inactive branches are not part of GetMessagesAsync');
  });
});

test('GetMessagesAsync enforces project permission, branch-bound cursors, thread conflicts, and tenant isolation', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => seedConversation(db));
    const service = createMessageQueryService({ storage: runtime, clock: CLOCK, pageSize: 2 });
    const principal = adminPrincipal();

    const member = createExecutionPrincipal({
      kind: PRINCIPAL_KIND.Connector,
      principalId: seeded.connectorId,
      teamId: seeded.teamId,
      agentId: seeded.agentId,
      connectorId: seeded.connectorId,
      allowedProjectIds: [seeded.projectId],
    });
    const memberPage = await service.getMessages(seeded.projectId, { principal: member });
    assert.equal(memberPage.items.length > 0, true);
    assert.equal(memberPage.historyCards, null, 'connector reads never load desktop cards');

    const outsider = createExecutionPrincipal({
      kind: PRINCIPAL_KIND.Connector,
      principalId: crypto.randomUUID(),
      agentId: crypto.randomUUID(),
      connectorId: crypto.randomUUID(),
      allowedProjectIds: [seeded.projectId],
    });
    await assert.rejects(
      () => service.getMessages(seeded.projectId, { principal: outsider }),
      (error) => error.code === BUSINESS_ERROR_CODES.NotFound,
    );

    await assert.rejects(
      () => service.getMessages(crypto.randomUUID(), { principal }),
      (error) => error.code === BUSINESS_ERROR_CODES.NotFound,
    );

    const otherBranchCursor = encodeCursor('2026-01-01T00:00:04.000Z', seeded.rootC, seeded.otherBranchId);
    await assert.rejects(
      () => service.getMessages(seeded.projectId, { before: otherBranchCursor, principal }),
      (error) => {
        assert.equal(error.code, BUSINESS_ERROR_CODES.BranchConflict);
        assert.equal(error.details.active_branch_id, seeded.branchId);
        return true;
      },
    );

    await assert.rejects(
      () => service.getMessages(seeded.projectId, { threadId: seeded.otherBranchMessage, principal }),
      (error) => error.code === BUSINESS_ERROR_CODES.BranchConflict,
    );

    await assert.rejects(
      () => service.getMessages(seeded.projectId, { before: 'not-a-cursor', principal }),
      (error) => error.code === BUSINESS_ERROR_CODES.InvalidCursor,
    );

    // Legacy two-part cursors remain accepted (the active branch is implied).
    const legacyCursor = encodeCursor('2026-01-01T00:00:04.000Z', seeded.rootC);
    const afterLegacyCursor = await service.getMessages(seeded.projectId, { before: legacyCursor, principal });
    assert.deepEqual(
      afterLegacyCursor.items.map((item) => item.message_id),
      [seeded.rootB, seeded.cardMessage],
    );

    const extra = await runtime.withWrite((db) => {
      const archived = seedProject(db, {
        team_id: seeded.teamId,
        name: 'Archived Message Group',
        archived_at: '2026-02-01T00:00:00.000Z',
      });
      const noBranch = seedProject(db, { team_id: seeded.teamId, name: 'No Branch Group' });
      return { archived, noBranch };
    });
    await assert.rejects(
      () => service.getMessages(extra.archived, { principal }),
      (error) => error.code === BUSINESS_ERROR_CODES.NotFound,
    );
    const noBranchPage = await service.getMessages(extra.noBranch, { principal });
    assert.deepEqual(noBranchPage.items, [], 'a project without an active branch reads as an empty page');

    // A second tenant database cannot answer for this project id.
    await withStorageRuntime(async ({ runtime: otherTenant }) => {
      await otherTenant.withWrite((db) => {
        const teamId = seedTeam(db, { name: 'Other Tenant Team' });
        const projectId = seedProject(db, { team_id: teamId, name: 'Other Tenant Group' });
        const branchId = seedConversationBranch(db, { project_id: projectId, ordinal: 1 });
        db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);
      });
      const otherService = createMessageQueryService({ storage: otherTenant, clock: CLOCK });
      await assert.rejects(
        () => otherService.getMessages(seeded.projectId, { principal }),
        (error) => error.code === BUSINESS_ERROR_CODES.NotFound,
      );
    });
  });
});

test('GetMessagesAsync desktop handler returns the PageResult and history_cards only under negotiated receipts', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => seedConversation(db));
    const service = createMessageQueryService({ storage: runtime, clock: CLOCK });
    const dispatcher = createDesktopRpcDispatcher({ handlers: [createMessagesDesktopHandler(service)] });
    const identity = {
      tenantId: '55555555-5555-4555-8555-555555555555',
      clientId: '11111111-1111-4111-8111-111111111111',
    };
    const body = JSON.stringify({ method: METHOD, arguments: [seeded.projectId, null, null] });

    const legacy = await dispatcher.dispatchRaw('queries', body, { identity });
    assert.equal(legacy.status, 200);
    assert.equal(Array.isArray(legacy.body.items), true);
    assert.equal(legacy.body.items.length, 4);
    assert.equal(Object.hasOwn(legacy.body, 'history_cards'), false);

    const receipts = await dispatcher.dispatchRaw('queries', body, {
      identity,
      capabilities: {
        message_receipts: true,
        history_cards: true,
        conversation_features: true,
      },
    });
    assert.equal(receipts.status, 200);
    assert.equal(receipts.body.desktop_receipt_version, '1');
    assert.equal(Array.isArray(receipts.body.data.items), true);
    assert.equal(receipts.body.data.items.length, 4);
    assert.equal(receipts.body.client_message_ids[seeded.rootC].length > 0, true);
    assert.equal(receipts.body.history_cards[seeded.cardMessage].version, 7);

    const threadRead = await dispatcher.dispatchRaw('queries', JSON.stringify({
      method: METHOD,
      arguments: [seeded.projectId, null, seeded.rootB],
    }), {
      identity,
      capabilities: {
        message_receipts: true,
        history_cards: true,
        conversation_features: true,
      },
    });
    assert.equal(threadRead.status, 200);
    assert.deepEqual(threadRead.body.history_cards, {}, 'thread reads carry an empty card map like C#');
  });
});

test('before paging resolves same-millisecond ties with the .NET Guid tie filter', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'Tie Team' });
      const projectId = seedProject(db, { team_id: teamId, name: 'Tie Group' });
      const branchId = seedConversationBranch(db, { project_id: projectId, ordinal: 1 });
      db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);
      // Lexical TEXT order and .NET Guid order agree for these values, so the SQL page
      // selection is deterministic; the tie filter still has to use Guid comparison.
      const lowest = '11111111-1111-4111-8111-111111111111';
      const middle = '22222222-2222-4222-8222-222222222222';
      const highest = '33333333-3333-4333-8333-333333333333';
      const createdAt = '2026-01-01T00:00:00.000Z';
      for (const id of [middle, highest, lowest]) {
        seedMessage(db, { id, project_id: projectId, branch_id: branchId, body: id, created_at: createdAt });
      }
      return { projectId, lowest, middle, highest };
    });

    const service = createMessageQueryService({ storage: runtime, clock: CLOCK, pageSize: 2 });
    const principal = adminPrincipal();
    const page1 = await service.getMessages(seeded.projectId, { principal });
    assert.deepEqual(page1.items.map((item) => item.message_id), [seeded.middle, seeded.highest]);
    assert.notEqual(page1.nextCursor, null);

    const page2 = await service.getMessages(seeded.projectId, { before: page1.nextCursor, principal });
    assert.deepEqual(page2.items.map((item) => item.message_id), [seeded.lowest]);
    assert.equal(page2.nextCursor, null);
  });
});

function seedCapabilityFixture(db) {
  const teamId = seedTeam(db, { name: 'Capability Team', user_call_name: 'Captain' });
  const agentId = seedAgent(db, { team_id: teamId, name: 'Alice' });
  const connectorId = seedConnector(db, { agent_id: agentId });
  const projectId = seedProject(db, { team_id: teamId, name: 'Capability Group' });
  const branchId = seedConversationBranch(db, { project_id: projectId, ordinal: 1 });
  db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);
  const membershipId = seedProjectMember(db, {
    project_id: projectId,
    agent_id: agentId,
    participation_connector_id: connectorId,
  });

  const withMeta = seedMessage(db, {
    project_id: projectId,
    branch_id: branchId,
    author_principal_id: connectorId,
    author_agent_id: agentId,
    body: 'synthetic connector-authored message',
    created_at: '2026-01-01T00:00:01.000Z',
  });
  db.prepare('UPDATE messages SET author_connector_name = ?, extension_mentions_json = ? WHERE id = ?').run(
    'codex',
    JSON.stringify([{ mention_id: 'synthetic-skill' }]),
    withMeta,
  );

  const withoutMeta = seedMessage(db, {
    project_id: projectId,
    branch_id: branchId,
    body: 'synthetic user-authored message',
    created_at: '2026-01-01T00:00:02.000Z',
  });

  const interactionId = crypto.randomUUID();
  const cardMessage = seedMessage(db, {
    project_id: projectId,
    branch_id: branchId,
    kind: 'interaction',
    body: '',
    created_at: '2026-01-01T00:00:03.000Z',
  });
  db.prepare('UPDATE messages SET interaction_id = ? WHERE id = ?').run(interactionId, cardMessage);
  const steps = [{
    step_id: 'choice',
    kind: 'single_choice',
    title: 'Choice',
    required: true,
    options: [{ option_id: 'a', label: 'A' }],
  }];
  db.prepare(
    'INSERT INTO interactions ('
    + 'id, project_id, message_id, requester_agent_id, requester_connector_id, membership_id, kind, title, '
    + 'options_json, allow_text, native_ref, state, version, created_at, expires_at, response_option_ids_json, '
    + 'steps_json, response_step_answers_json, answered_by, answered_at, body_format, approval_options_json'
    + ') VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)',
  ).run(
    interactionId,
    projectId,
    cardMessage,
    agentId,
    connectorId,
    membershipId,
    'multi_step',
    'Synthetic form',
    '[]',
    0,
    'fixed-ref',
    'answered',
    9,
    '2026-01-01T00:00:03.000Z',
    '2026-01-01T00:10:03.000Z',
    '[]',
    JSON.stringify(steps),
    JSON.stringify([{ step_id: 'choice', option_ids: ['a'] }]),
    'local_user',
    '2026-01-01T00:00:03.500Z',
    'plain',
    '[]',
  );

  return { teamId, agentId, connectorId, projectId, branchId, withMeta, withoutMeta, cardMessage, interactionId };
}

test('desktop projection trims connector metadata and legacy history cards per negotiated capability', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => seedCapabilityFixture(db));
    const service = createMessageQueryService({ storage: runtime, clock: CLOCK });
    const dispatcher = createDesktopRpcDispatcher({ handlers: [createMessagesDesktopHandler(service)] });
    const identity = {
      tenantId: '55555555-5555-4555-8555-555555555555',
      clientId: '11111111-1111-4111-8111-111111111111',
    };
    const body = JSON.stringify({ method: METHOD, arguments: [seeded.projectId, null, null] });
    const call = (capabilities) => dispatcher.dispatchRaw('queries', body, { identity, capabilities });

    const bare = await call({});
    assert.equal(bare.status, 200);
    assert.equal(bare.body.items.length, 3);
    for (const item of bare.body.items) {
      assert.equal(Object.hasOwn(item, 'author_connector_name'), false);
      assert.equal(Object.hasOwn(item, 'extension_mentions'), false);
    }

    const workflows = await call({ receiver_group_workflows: true });
    const withMeta = workflows.body.items.find((item) => item.message_id === seeded.withMeta);
    const withoutMeta = workflows.body.items.find((item) => item.message_id === seeded.withoutMeta);
    assert.equal(withMeta.author_connector_name, 'codex');
    assert.equal(Object.hasOwn(withoutMeta, 'author_connector_name'), false);
    assert.equal(Object.hasOwn(withMeta, 'extension_mentions'), false);

    const unified = await call({ unified_extensions: true });
    const unifiedWithMeta = unified.body.items.find((item) => item.message_id === seeded.withMeta);
    assert.deepEqual(unifiedWithMeta.extension_mentions, [{ mention_id: 'synthetic-skill' }]);
    assert.equal(Object.hasOwn(unifiedWithMeta, 'author_connector_name'), false);

    const receiptsOnly = await call({ message_receipts: true });
    assert.equal(receiptsOnly.body.desktop_receipt_version, '1');
    assert.equal(Object.hasOwn(receiptsOnly.body, 'history_cards'), false);

    const legacyCards = await call({ message_receipts: true, history_cards: true });
    const legacyCard = legacyCards.body.history_cards[seeded.cardMessage];
    assert.ok(legacyCard, 'history_cards must be present without conversation_features');
    assert.equal(Object.hasOwn(legacyCard, 'steps'), false);
    assert.equal(Object.hasOwn(legacyCard.response, 'step_answers'), false);
    assert.equal(legacyCard.version, 9);

    const modernCards = await call({
      message_receipts: true,
      history_cards: true,
      conversation_features: true,
    });
    const modernCard = modernCards.body.history_cards[seeded.cardMessage];
    assert.equal(modernCard.steps.length, 1);
    assert.deepEqual(modernCard.response.step_answers, [{ step_id: 'choice', option_ids: ['a'] }]);
    assert.equal(modernCard.version, 9);
  });
});

test('same-millisecond 121-root conversation pages 50/50/21 with stable cursors and no loss', async () => {
  await withStorageRuntime(async ({ runtime }) => {
    const seeded = await runtime.withWrite((db) => {
      const teamId = seedTeam(db, { name: 'Paging Team' });
      const projectId = seedProject(db, { team_id: teamId, name: 'Paging Group' });
      const branchId = seedConversationBranch(db, { project_id: projectId, ordinal: 1 });
      db.prepare('UPDATE projects SET active_branch_id = ? WHERE id = ?').run(branchId, projectId);
      const createdAt = '2026-01-01T00:00:00.000Z';
      const ids = [];
      for (let index = 1; index <= 121; index += 1) {
        // Lexical TEXT order equals Guid order for these fixed leading components.
        const id = `00000000-0000-4000-8000-${index.toString(16).padStart(12, '0')}`;
        ids.push(id);
        seedMessage(db, { id, project_id: projectId, branch_id: branchId, body: id, created_at: createdAt });
      }
      return { projectId, branchId, createdAt, ids };
    });

    const service = createMessageQueryService({ storage: runtime, clock: CLOCK });
    const principal = adminPrincipal();
    const expectedDesc = [...seeded.ids].sort((left, right) => compareGuidD(right, left));
    const pages = [];
    let before = null;
    for (let index = 0; index < 3; index += 1) {
      const page = await service.getMessages(seeded.projectId, { before, principal });
      pages.push(page);
      before = page.nextCursor;
    }

    assert.deepEqual(pages.map((page) => page.items.length), [50, 50, 21]);
    assert.notEqual(pages[0].nextCursor, null);
    assert.notEqual(pages[1].nextCursor, null);
    assert.equal(pages[2].nextCursor, null);
    assert.equal(
      pages[0].nextCursor,
      encodeCursor(seeded.createdAt, expectedDesc[49], seeded.branchId),
    );
    assert.equal(
      pages[1].nextCursor,
      encodeCursor(seeded.createdAt, expectedDesc[99], seeded.branchId),
    );

    const collected = pages.flatMap((page) => page.items.map((item) => item.message_id));
    assert.equal(collected.length, 121);
    assert.equal(new Set(collected).size, 121, 'continuous paging must not duplicate or drop roots');
    assert.deepEqual(collected, [
      ...expectedDesc.slice(0, 50).reverse(),
      ...expectedDesc.slice(50, 100).reverse(),
      ...expectedDesc.slice(100, 121).reverse(),
    ]);
    for (const page of pages) {
      for (let index = 1; index < page.items.length; index += 1) {
        assert.equal(
          compareGuidD(page.items[index - 1].message_id, page.items[index].message_id) < 0,
          true,
          'each page is ascending',
        );
      }
    }
  });
});
