import assert from 'node:assert/strict';
import test from 'node:test';

import { BusinessError, BUSINESS_ERROR_CODES } from '../../src/contracts/errors.mjs';
import { createDesktopRpcDispatcher } from '../../src/desktop/rpc/index.mjs';
import { createSyntheticDesktopHarness, SYNTHETIC_IDS } from './synthetic-service.mjs';

const PROJECT = SYNTHETIC_IDS.PROJECT_ID;
const MESSAGE = SYNTHETIC_IDS.MESSAGE_ID;
const PAGE_MESSAGE = SYNTHETIC_IDS.PAGE_MESSAGE_ID;
const CTX = Object.freeze({ requestId: 'req-synthetic' });
const RECEIPTS = Object.freeze({
  message_receipts: true,
  history_cards: true,
  conversation_features: true,
});

function call(method, args = []) {
  return { method, arguments: args };
}

function errorBody(result) {
  assert.notEqual(result.status, 200);
  assert.equal(result.body.request_id, CTX.requestId);
  assert.equal(typeof result.body.error.code, 'string');
  return result.body.error;
}

test('handler registration is limited to the fixed service/MethodKey allowlist', () => {
  assert.throws(
    () => createDesktopRpcDispatcher({ handlers: [{ service: 'nope', methodKey: 'GetMeta()', handle() {} }] }),
    RangeError,
  );
  assert.throws(
    () => createDesktopRpcDispatcher({
      handlers: [{ service: 'queries', methodKey: 'NotARealMethod()', handle() {} }],
    }),
    RangeError,
  );
  assert.throws(
    () => createDesktopRpcDispatcher({ handlers: [{ service: 'meta', methodKey: 'GetMeta()' }] }),
    TypeError,
  );
  assert.throws(
    () => createDesktopRpcDispatcher({
      handlers: [{ service: 'meta', methodKey: 'GetMeta()', handle() {}, response: 'invented' }],
    }),
    TypeError,
  );
  assert.throws(
    () => createDesktopRpcDispatcher({
      handlers: [
        { service: 'meta', methodKey: 'GetMeta()', handle() {} },
        { service: 'meta', methodKey: 'GetMeta()', handle() {} },
      ],
    }),
    RangeError,
  );
});

test('a registered primitive method dispatches with strict binding and request context', async () => {
  const harness = createSyntheticDesktopHarness();
  const result = await harness.dispatcher.dispatch(
    'queries',
    call('GetProjectsAsync(System.Boolean)', [true]),
    CTX,
  );

  assert.equal(result.status, 200);
  assert.deepEqual(result.body, {
    projects: [],
    include_task_conversations: true,
    request_id: 'req-synthetic',
  });

  const recorded = harness.calls.find((entry) => entry.method === 'GetProjectsAsync');
  assert.equal(recorded.args.length, 2);
  assert.equal(recorded.args[0].aborted, false);
  assert.equal(recorded.args[1], true);
  assert.equal(harness.calls.length, 1);
});

test('raw integer tokens are bound strictly: 1 is accepted, 1.0/1e0/"1" are rejected', async () => {
  const harness = createSyntheticDesktopHarness();
  const method = 'GetInboxAsync(System.Guid,System.Int64)';

  for (const [literal, expectedStatus] of [['1', 200], ['1.0', 422], ['1e0', 422], ['"1"', 422], ['9223372036854775807', 422]]) {
    const result = await harness.dispatcher.dispatchRaw(
      'queries',
      `{"method":"${method}","arguments":["${PROJECT}",${literal}]}`,
      CTX,
    );
    assert.equal(result.status, expectedStatus, literal);
    if (expectedStatus === 422) {
      assert.equal(result.body.error.code, 'VALIDATION_ERROR');
      assert.equal(result.body.error.details.field, 'after');
    } else {
      assert.deepEqual(result.body, { after: 1 });
    }
  }
});

test('message results are wrapped only for effective receipt capabilities', async () => {
  const harness = createSyntheticDesktopHarness();
  const messageCall = call('GetMessageAsync(System.Guid,System.Guid)', [PROJECT, MESSAGE]);

  const plain = await harness.dispatcher.dispatch('queries', messageCall, { ...CTX, capabilities: {} });
  assert.equal(plain.status, 200);
  assert.equal(plain.body.message_id, MESSAGE);
  assert.equal(plain.body.desktop_receipt_version, undefined);

  const wrapped = await harness.dispatcher.dispatch('queries', messageCall, {
    ...CTX,
    capabilities: { message_receipts: true },
  });
  assert.equal(wrapped.status, 200);
  assert.equal(wrapped.body.desktop_receipt_version, '1');
  assert.equal(wrapped.body.data.message_id, MESSAGE);
  assert.deepEqual(wrapped.body.client_message_ids, { [MESSAGE]: 'client-synthetic' });
  assert.equal(Object.hasOwn(wrapped.body, 'history_cards'), false);
});

test('message pages include history cards only when receipts and history cards are effective', async () => {
  const harness = createSyntheticDesktopHarness();
  const pageCall = call('GetMessagesAsync(System.Guid,System.String,System.Nullable`1[System.Guid])', [
    PROJECT,
    null,
    null,
  ]);

  const full = await harness.dispatcher.dispatch('queries', pageCall, { ...CTX, capabilities: RECEIPTS });
  assert.equal(full.status, 200);
  assert.equal(full.body.desktop_receipt_version, '1');
  assert.deepEqual(full.body.history_cards, { [PAGE_MESSAGE]: { card: 'synthetic' } });
  assert.deepEqual(full.body.client_message_ids, { [PAGE_MESSAGE]: 'client-page' });

  const receiptsOnly = await harness.dispatcher.dispatch('queries', pageCall, {
    ...CTX,
    capabilities: { message_receipts: true },
  });
  assert.equal(receiptsOnly.body.desktop_receipt_version, '1');
  assert.equal(Object.hasOwn(receiptsOnly.body, 'history_cards'), false);

  const withoutConversationFeatures = await harness.dispatcher.dispatch('queries', pageCall, {
    ...CTX,
    capabilities: { message_receipts: true, history_cards: true },
  });
  assert.equal(Object.hasOwn(withoutConversationFeatures.body, 'history_cards'), false);

  const withoutReceipts = await harness.dispatcher.dispatch('queries', pageCall, { ...CTX, capabilities: {} });
  assert.equal(withoutReceipts.body.items[0].message_id, PAGE_MESSAGE);
  assert.equal(withoutReceipts.body.desktop_receipt_version, undefined);
});

test('meta results clear capability fields and attachment limits by effective capabilities', async () => {
  const harness = createSyntheticDesktopHarness();
  const result = await harness.dispatcher.dispatch(
    'meta',
    call('GetMeta()'),
    { ...CTX, capabilities: { updates: true, tool_help: false, attachment_staging: false } },
  );

  assert.equal(result.status, 200);
  assert.equal(result.body.entries.updates, true);
  assert.equal(result.body.entries.tool_help, false);
  assert.equal(result.body.entries.model_mcp_surface, false);
  assert.equal(result.body.entries.receiver_model_service_tiers, false);
  assert.equal(result.body.entries.attachment_staging, false);
  assert.equal(result.body.limits.staged_attachments_per_message, 0);
  assert.equal(result.body.limits.staged_total_bytes, 0);
  assert.equal(result.body.limits.page_max, 50);
  assert.equal(harness.metaView().entries.tool_help, true);
});

test('CancellationToken is injected at the reflected position and void tasks return {}', async () => {
  const harness = createSyntheticDesktopHarness();
  const result = await harness.dispatcher.dispatch(
    'admin',
    call('SetForegroundBranchesAsync(System.Guid,System.Collections.Generic.IReadOnlyList`1[System.Guid])', [
      PROJECT,
      ['AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA'],
    ]),
    CTX,
  );

  assert.equal(result.status, 200);
  assert.deepEqual(result.body, {});
  const recorded = harness.calls.find((entry) => entry.method === 'SetForegroundBranchesAsync');
  assert.equal(recorded.args[0], PROJECT);
  assert.deepEqual(recorded.args[1], ['aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa']);
  assert.equal(recorded.args[2].aborted, false);
});

test('unknown services, unsupported methods and unmigrated methods are explicit errors', async () => {
  const harness = createSyntheticDesktopHarness();

  const noService = await harness.dispatcher.dispatch('unknown', call('GetMeta()'), CTX);
  assert.equal(noService.status, 404);
  assert.equal(errorBody(noService).code, BUSINESS_ERROR_CODES.NotFound);

  const noMethod = await harness.dispatcher.dispatch('queries', call('NotARealMethod()'), CTX);
  assert.equal(noMethod.status, 422);
  assert.equal(errorBody(noMethod).code, BUSINESS_ERROR_CODES.UnsupportedCapability);
  assert.equal(errorBody(noMethod).message, 'The desktop method is not supported.');

  const allowedButUnmigrated = await harness.dispatcher.dispatch(
    'queries',
    call('SearchMessagesAsync(System.Guid,System.String,System.String)', [PROJECT, 'q', 'cursor']),
    CTX,
  );
  assert.equal(allowedButUnmigrated.status, 422);
  assert.equal(errorBody(allowedButUnmigrated).code, BUSINESS_ERROR_CODES.UnsupportedCapability);
  assert.match(errorBody(allowedButUnmigrated).message, /not implemented/);
  assert.equal(harness.calls.length, 0);
});

test('call shape, arity, nullability and UUID errors are rejected before handlers run', async () => {
  const harness = createSyntheticDesktopHarness();

  for (const [body, expectedMessage] of [
    [{ method: 'GetMessageAsync(System.Guid,System.Guid)', arguments: [] }, 'argument count'],
    [{ method: 'GetMessageAsync(System.Guid,System.Guid)', arguments: [PROJECT, MESSAGE], extra: true }, 'not valid contract JSON'],
    [{ method: 'GetMessageAsync(System.Guid,System.Guid)', arguments: 'nope' }, 'not valid contract JSON'],
    [{ method: '', arguments: [] }, 'not valid contract JSON'],
    [null, 'A desktop call is required'],
    ['{"method":"GetMessageAsync(System.Guid,System.Guid)","arguments":[', 'not valid contract JSON'],
    ['{"method":"GetMessageAsync(System.Guid,System.Guid)","arguments":[],}', 'not valid contract JSON'],
  ]) {
    const result = await harness.dispatcher.dispatch('queries', body, CTX);
    assert.equal(result.status, 422);
    assert.equal(errorBody(result).code, BUSINESS_ERROR_CODES.ValidationError);
    assert.match(errorBody(result).message, new RegExp(expectedMessage, 'i'));
  }

  const nullRequired = await harness.dispatcher.dispatch(
    'queries',
    call('GetMessageAsync(System.Guid,System.Guid)', [null, MESSAGE]),
    CTX,
  );
  assert.equal(nullRequired.status, 422);
  assert.equal(errorBody(nullRequired).details.field, 'projectId');

  const badUuid = await harness.dispatcher.dispatch(
    'queries',
    call('GetMessageAsync(System.Guid,System.Guid)', ['not-a-uuid', MESSAGE]),
    CTX,
  );
  assert.equal(badUuid.status, 422);
  assert.equal(errorBody(badUuid).details.field, 'projectId');
  assert.equal(harness.calls.length, 0);
});

test('registered handlers for DTO methods fail explicitly until DTO binders are supplied', async () => {
  let called = 0;
  const harness = createSyntheticDesktopHarness({
    extraHandlers: [{
      service: 'commands',
      methodKey: 'SendMessageAsync(System.Guid,HarnessHub.Contracts.Commands.SendMessageCommand,HarnessHub.Contracts.Commands.CommandOptions)',
      handle() {
        called += 1;
        return { should_not_run: true };
      },
    }],
  });

  const result = await harness.dispatcher.dispatch(
    'commands',
    call('SendMessageAsync(System.Guid,HarnessHub.Contracts.Commands.SendMessageCommand,HarnessHub.Contracts.Commands.CommandOptions)', [
      PROJECT,
      { body: 'x', client_message_id: 'm' },
      { idempotency_key: 'k' },
    ]),
    CTX,
  );

  assert.equal(result.status, 422);
  assert.equal(errorBody(result).code, BUSINESS_ERROR_CODES.UnsupportedCapability);
  assert.equal(errorBody(result).details.type, 'HarnessHub.Contracts.Commands.SendMessageCommand');
  assert.equal(called, 0);
});

test('custom response projections receive effective capabilities and handler context', async () => {
  const harness = createSyntheticDesktopHarness({
    extraHandlers: [{
      service: 'queries',
      methodKey: 'SearchMessagesAsync(System.Guid,System.String,System.String)',
      response(result, context) {
        return { effective_tool_help: context.capabilities.tool_help === true, result };
      },
      handle() {
        return { hit: true };
      },
    }],
  });
  const result = await harness.dispatcher.dispatch(
    'queries',
    call('SearchMessagesAsync(System.Guid,System.String,System.String)', [PROJECT, 'q', 'cursor']),
    { ...CTX, capabilities: { tool_help: true } },
  );
  assert.equal(result.status, 200);
  assert.deepEqual(result.body, { effective_tool_help: true, result: { hit: true } });
});

test('non-void undefined fails, legal null succeeds, and void Task always returns {}', async () => {
  const undefinedResult = await createDesktopRpcDispatcher({
    handlers: [{
      service: 'queries',
      methodKey: 'GetProjectsAsync(System.Boolean)',
      handle() {
        return undefined;
      },
    }],
  }).dispatch('queries', call('GetProjectsAsync(System.Boolean)', [false]), CTX);
  assert.equal(undefinedResult.status, 500);
  assert.equal(undefinedResult.body.error.code, 'INTERNAL_ERROR');
  assert.equal(undefinedResult.body.error.message, 'An unexpected server error occurred.');

  const nullResult = await createDesktopRpcDispatcher({
    handlers: [{
      service: 'queries',
      methodKey: 'GetProjectsAsync(System.Boolean)',
      handle() {
        return null;
      },
    }],
  }).dispatch('queries', call('GetProjectsAsync(System.Boolean)', [false]), CTX);
  assert.equal(nullResult.status, 200);
  assert.equal(nullResult.body, null);

  const voidResult = await createDesktopRpcDispatcher({
    handlers: [{
      service: 'admin',
      methodKey: 'SetForegroundBranchesAsync(System.Guid,System.Collections.Generic.IReadOnlyList`1[System.Guid])',
      handle() {
        return { ignored: true };
      },
    }],
  }).dispatch(
    'admin',
    call('SetForegroundBranchesAsync(System.Guid,System.Collections.Generic.IReadOnlyList`1[System.Guid])', [PROJECT, []]),
    CTX,
  );
  assert.equal(voidResult.status, 200);
  assert.deepEqual(voidResult.body, {});
});

test('business errors keep code/details/status and unexpected errors become a generic 500', async () => {
  const business = createSyntheticDesktopHarness({
    extraHandlers: [{
      service: 'queries',
      methodKey: 'SearchMessagesAsync(System.Guid,System.String,System.String)',
      handle() {
        throw new BusinessError(BUSINESS_ERROR_CODES.NotFound, 'Synthetic missing.', { details: { kind: 'test' } });
      },
    }],
  });
  const businessResult = await business.dispatcher.dispatch(
    'queries',
    call('SearchMessagesAsync(System.Guid,System.String,System.String)', [PROJECT, 'q', 'cursor']),
    CTX,
  );
  assert.equal(businessResult.status, 404);
  assert.equal(errorBody(businessResult).code, BUSINESS_ERROR_CODES.NotFound);
  assert.equal(errorBody(businessResult).message, 'Synthetic missing.');
  assert.deepEqual(errorBody(businessResult).details, { kind: 'test' });

  const internalErrors = [];
  const internal = createDesktopRpcDispatcher({
    handlers: [{
      service: 'queries',
      methodKey: 'GetProjectsAsync(System.Boolean)',
      handle() {
        throw new Error('secret internal detail');
      },
    }],
    onInternalError(error) {
      internalErrors.push(error);
    },
  });
  const internalResult = await internal.dispatch('queries', call('GetProjectsAsync(System.Boolean)', [false]), CTX);
  assert.equal(internalResult.status, 500);
  assert.equal(errorBody(internalResult).code, BUSINESS_ERROR_CODES.InternalError);
  assert.equal(errorBody(internalResult).message, 'An unexpected server error occurred.');
  assert.equal(JSON.stringify(internalResult.body).includes('secret internal detail'), false);
  assert.equal(internalErrors.length, 1);
});

test('cancellation is rethrown for the gateway instead of being turned into a success', async () => {
  const dispatcher = createDesktopRpcDispatcher({
    handlers: [{
      service: 'queries',
      methodKey: 'GetProjectsAsync(System.Boolean)',
      handle() {
        const error = new Error('cancelled');
        error.name = 'AbortError';
        throw error;
      },
    }],
  });
  await assert.rejects(dispatcher.dispatch('queries', call('GetProjectsAsync(System.Boolean)', [false]), CTX), {
    name: 'AbortError',
  });
});

test('invalid dispatcher context is a programmer error', async () => {
  const harness = createSyntheticDesktopHarness();
  await assert.rejects(
    harness.dispatcher.dispatch('queries', call('GetProjectsAsync(System.Boolean)', [false]), {
      capabilities: [],
    }),
    TypeError,
  );
  await assert.rejects(
    harness.dispatcher.dispatch('queries', call('GetProjectsAsync(System.Boolean)', [false]), {
      cancellationToken: 'not-a-token',
    }),
    TypeError,
  );
});
