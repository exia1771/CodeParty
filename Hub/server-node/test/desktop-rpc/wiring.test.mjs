import assert from 'node:assert/strict';
import test from 'node:test';

import {
  createBinderRegistry,
  defineDto,
  stringBinder,
} from '../../src/desktop/rpc/index.mjs';
import { createSyntheticDesktopHarness, SYNTHETIC_IDS } from './synthetic-service.mjs';

const PROJECT = SYNTHETIC_IDS.PROJECT_ID;
const CTX = Object.freeze({ requestId: 'req-wiring' });

const ADD_RECEIVER_SKILL =
  'AddReceiverSkillAsync(System.Guid,HarnessHub.Contracts.Receivers.AddReceiverSkillCommand,HarnessHub.Contracts.Commands.CommandOptions)';

function dtoBinders() {
  const command = defineDto({
    name: 'HarnessHub.Contracts.Receivers.AddReceiverSkillCommand',
    fields: {
      path: { binder: stringBinder },
      display_name: { binder: stringBinder, required: false, allowsNull: true },
      description: { binder: stringBinder, required: false, allowsNull: true },
    },
  });
  const options = defineDto({
    name: 'HarnessHub.Contracts.Commands.CommandOptions',
    fields: { idempotency_key: { binder: stringBinder } },
  });
  return createBinderRegistry({
    'HarnessHub.Contracts.Receivers.AddReceiverSkillCommand': command,
    'HarnessHub.Contracts.Commands.CommandOptions': options,
  });
}

test('a synthetic DTO handler runs end to end with strict snake_case DTO binding', async () => {
  const received = [];
  const harness = createSyntheticDesktopHarness({
    binders: dtoBinders(),
    extraHandlers: [{
      service: 'admin',
      methodKey: ADD_RECEIVER_SKILL,
      handle(args) {
        received.push(args);
        return {
          skill_path: args[1].path,
          description: args[1].description,
          idempotency_key: args[2].idempotency_key,
        };
      },
    }],
  });

  const body = JSON.stringify({
    method: ADD_RECEIVER_SKILL,
    arguments: [
      PROJECT,
      { path: '/skills/synthetic', description: null },
      { idempotency_key: 'synthetic-key' },
    ],
  });
  const result = await harness.dispatcher.dispatchRaw('admin', body, CTX);

  assert.equal(result.status, 200);
  assert.deepEqual(result.body, {
    skill_path: '/skills/synthetic',
    description: null,
    idempotency_key: 'synthetic-key',
  });
  assert.equal(received.length, 1);
  assert.deepEqual(received[0][1], { path: '/skills/synthetic', description: null });
  assert.deepEqual(received[0][2], { idempotency_key: 'synthetic-key' });
  assert.equal(received[0][3].aborted, false);
});

test('unknown or mistyped DTO fields fail before the synthetic handler runs', async () => {
  let calls = 0;
  const harness = createSyntheticDesktopHarness({
    binders: dtoBinders(),
    extraHandlers: [{
      service: 'admin',
      methodKey: ADD_RECEIVER_SKILL,
      handle() {
        calls += 1;
        return { should_not_run: true };
      },
    }],
  });

  for (const argument of [
    { path: '/x', unknown: true },
    { path: 1 },
    { path: '/x', display_name: 2 },
    { path: '/x', description: null },
  ]) {
    const result = await harness.dispatcher.dispatch('admin', {
      method: ADD_RECEIVER_SKILL,
      arguments: [PROJECT, argument, { idempotency_key: 'k' }],
    }, CTX);
    if (argument.description === null) {
      assert.equal(result.status, 200);
    } else {
      assert.equal(result.status, 422);
      assert.equal(result.body.error.code, 'VALIDATION_ERROR');
    }
  }
  assert.equal(calls, 1);
});

test('dispatchRaw enforces raw JSON strictness before any handler', async () => {
  const harness = createSyntheticDesktopHarness();
  for (const raw of [
    '{"method":"GetProjectsAsync(System.Boolean)","arguments":[true],}',
    '{"method":"GetProjectsAsync(System.Boolean)","arguments":[true] /* comment */}',
    '{"method":"GetProjectsAsync(System.Boolean)","arguments":[true],"extra":1}',
  ]) {
    const result = await harness.dispatcher.dispatchRaw('queries', raw, CTX);
    assert.equal(result.status, 422);
    assert.equal(result.body.error.code, 'VALIDATION_ERROR');
  }
  assert.equal(harness.calls.length, 0);
});

test('listHandlers exposes only explicitly registered targets', () => {
  const harness = createSyntheticDesktopHarness();
  const handlers = harness.dispatcher.listHandlers();
  assert.equal(handlers.length, 6);
  assert.deepEqual(
    handlers.map((entry) => entry.methodKey).sort(),
    [
      'GetInboxAsync(System.Guid,System.Int64)',
      'GetMessageAsync(System.Guid,System.Guid)',
      'GetMessagesAsync(System.Guid,System.String,System.Nullable`1[System.Guid])',
      'GetMeta()',
      'GetProjectsAsync(System.Boolean)',
      'SetForegroundBranchesAsync(System.Guid,System.Collections.Generic.IReadOnlyList`1[System.Guid])',
    ],
  );
  assert.ok(Object.isFrozen(handlers));
});
