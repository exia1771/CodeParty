import assert from 'node:assert/strict';
import test from 'node:test';

import { RawJsonNumber } from '../../src/contracts/json.mjs';
import {
  arrayOf,
  bindArguments,
  booleanBinder,
  createBinderRegistry,
  defineDto,
  enumOf,
  int32Binder,
  int64Binder,
  nullable,
  numberBinder,
  stringBinder,
  SUPPORTED_PARAMETER_TYPES,
  timestampBinder,
  uuidBinder,
} from '../../src/desktop/rpc/index.mjs';

const TOKEN = new AbortController().signal;

function assertBusinessError(fn, code, field = null) {
  assert.throws(fn, (error) => {
    assert.equal(error.code, code);
    if (field !== null) assert.equal(error.details?.field, field);
    return true;
  });
}

test('primitive binders enforce strict JSON types and ranges', () => {
  assert.equal(uuidBinder('AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE', 'id'), 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee');
  // System.Text.Json Guid accepts only the D format; N/B/P are intentionally rejected.
  for (const value of [
    'aaaaaaaabbbbccccddddeeeeeeeeeeee',
    '{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}',
    '(aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee)',
    'not-a-uuid',
  ]) {
    assert.throws(() => uuidBinder(value, 'id'), /UUID/);
  }

  assert.equal(stringBinder('', 's'), '');
  assert.throws(() => stringBinder(1, 's'));
  assert.equal(booleanBinder(false, 'b'), false);
  assert.throws(() => booleanBinder('false', 'b'));

  assert.equal(int32Binder(-2_147_483_648, 'n'), -2_147_483_648);
  assert.throws(() => int32Binder(2_147_483_648, 'n'));
  assert.equal(int64Binder(Number.MAX_SAFE_INTEGER, 'n'), Number.MAX_SAFE_INTEGER);
  assert.throws(() => int64Binder(Number.MAX_SAFE_INTEGER + 1, 'n'));
  assert.equal(numberBinder(1.5, 'n'), 1.5);
  assert.throws(() => numberBinder('1.5', 'n'));
  assert.throws(() => numberBinder(Number.NaN, 'n'));
  assert.equal(timestampBinder('2026-01-01T00:00:00Z', 't'), '2026-01-01T00:00:00Z');
  assert.throws(() => timestampBinder('2026-01-01', 't'));
  assert.equal(numberBinder(new RawJsonNumber('1.5'), 'n'), 1.5);
  assert.throws(() => numberBinder(new RawJsonNumber('1e309'), 'n'));
});

test('array, nullable and enum binders compose', () => {
  const uuids = arrayOf(uuidBinder);
  assert.deepEqual(uuids(['AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA'], 'ids'), [
    'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
  ]);
  assert.throws(() => uuids('not-array', 'ids'));
  assert.throws(() => arrayOf(uuidBinder, { maxLength: 1 })(['a', 'b'], 'ids'));

  const optionalString = nullable(stringBinder);
  assert.equal(optionalString(null, 's'), null);
  assert.equal(optionalString('x', 's'), 'x');
  assert.throws(() => optionalString(1, 's'));

  const kind = enumOf(['binary', 'choice']);
  assert.equal(kind('choice', 'kind'), 'choice');
  assert.throws(() => kind('other', 'kind'));
});

test('defineDto rejects unknown, missing, null and mistyped fields while allowing optional omission', () => {
  const child = defineDto({
    name: 'Test.Child',
    fields: { value: { binder: stringBinder } },
  });
  const command = defineDto({
    name: 'Test.Command',
    fields: {
      name: { binder: stringBinder },
      count: { binder: int64Binder, required: false },
      child: { binder: child, required: false },
      note: { binder: stringBinder, required: false, allowsNull: true },
    },
  });

  assert.deepEqual(
    command.bind({ name: 'synthetic', count: 2, child: { value: 'nested' }, note: null }, 'command'),
    { name: 'synthetic', count: 2, child: { value: 'nested' }, note: null },
  );
  assert.deepEqual(command.bind({ name: 'only-required' }, 'command'), { name: 'only-required' });
  assertBusinessError(() => command.bind({}, 'command'), 'VALIDATION_ERROR', 'command.name');
  assertBusinessError(() => command.bind({ name: null }, 'command'), 'VALIDATION_ERROR', 'command.name');
  assertBusinessError(() => command.bind({ name: 'x', unknown: 1 }, 'command'), 'VALIDATION_ERROR', 'unknown');
  assertBusinessError(() => command.bind({ name: 'x', count: '2' }, 'command'), 'VALIDATION_ERROR', 'command.count');
  assertBusinessError(() => command.bind({ name: 'x', child: { value: 2 } }, 'command'), 'VALIDATION_ERROR', 'command.child.value');
  assertBusinessError(() => command.bind([], 'command'), 'VALIDATION_ERROR');
});

test('the binder registry is read-only, rejects duplicates and lists supported types', () => {
  const command = defineDto({
    name: 'Test.Command',
    fields: { name: { binder: stringBinder } },
  });
  const binders = createBinderRegistry({ 'Test.Command': command });
  assert.equal(typeof binders.get('Test.Command'), 'function');
  assert.deepEqual(binders.get('Test.Command')({ name: 'x' }, 'command'), { name: 'x' });
  assert.equal(binders.has('Test.Command'), true);
  assert.equal(binders.get('Test.Unknown'), null);
  assert.ok(Object.isFrozen(binders));
  assert.ok(Object.isFrozen(binders.types));
  assert.ok(binders.types.includes('System.Guid'));
  assert.throws(() => createBinderRegistry({ 'System.Guid': stringBinder }), RangeError);
  assert.throws(() => createBinderRegistry({ '': stringBinder }), TypeError);
});

test('bindArguments injects CancellationToken at reflected positions and enforces exact arity', () => {
  const method = {
    name: 'SyntheticAsync',
    parameters: [
      { name: 'cancellationToken', clrType: 'System.Threading.CancellationToken', cancellation: true, allowsNull: false, position: 0 },
      { name: 'projectId', clrType: 'System.Guid', cancellation: false, allowsNull: false, position: 1 },
      { name: 'include', clrType: 'System.Boolean', cancellation: false, allowsNull: false, position: 2 },
    ],
  };
  const binders = createBinderRegistry();
  const bound = bindArguments(method, ['AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA', true], {
    binders,
    cancellationToken: TOKEN,
  });
  assert.equal(bound.length, 3);
  assert.equal(bound[0], TOKEN);
  assert.equal(bound[1], 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa');
  assert.equal(bound[2], true);

  assertBusinessError(
    () => bindArguments(method, ['AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA'], { binders, cancellationToken: TOKEN }),
    'VALIDATION_ERROR',
  );
  assertBusinessError(
    () => bindArguments(method, [null, true], { binders, cancellationToken: TOKEN }),
    'VALIDATION_ERROR',
    'projectId',
  );
  assertBusinessError(
    () => bindArguments(method, ['not-a-uuid', true], { binders, cancellationToken: TOKEN }),
    'VALIDATION_ERROR',
    'projectId',
  );
});

test('nullable parameters and unsupported DTO types are explicit', () => {
  const nullableMethod = {
    name: 'SyntheticNullable',
    parameters: [
      { name: 'before', clrType: 'System.String', cancellation: false, allowsNull: true, position: 0 },
      { name: 'cancellationToken', clrType: 'System.Threading.CancellationToken', cancellation: true, allowsNull: false, position: 1 },
    ],
  };
  assert.equal(
    bindArguments(nullableMethod, [null], { binders: createBinderRegistry(), cancellationToken: TOKEN })[0],
    null,
  );

  const dtoMethod = {
    name: 'SyntheticDto',
    parameters: [
      {
        name: 'command',
        clrType: 'HarnessHub.Contracts.Commands.SendMessageCommand',
        cancellation: false,
        allowsNull: false,
        position: 0,
      },
      { name: 'cancellationToken', clrType: 'System.Threading.CancellationToken', cancellation: true, allowsNull: false, position: 1 },
    ],
  };
  assert.throws(
    () => bindArguments(dtoMethod, [{}], { binders: createBinderRegistry(), cancellationToken: TOKEN }),
    (error) => {
      assert.equal(error.code, 'UNSUPPORTED_CAPABILITY');
      assert.equal(error.details.field, 'command');
      assert.equal(error.details.type, 'HarnessHub.Contracts.Commands.SendMessageCommand');
      return true;
    },
  );
});

test('the supported primitive list includes every non-DTO desktop parameter type used today', () => {
  assert.ok(SUPPORTED_PARAMETER_TYPES.includes('System.Guid'));
  assert.ok(SUPPORTED_PARAMETER_TYPES.includes('System.String'));
  assert.ok(SUPPORTED_PARAMETER_TYPES.includes('System.Boolean'));
  assert.ok(SUPPORTED_PARAMETER_TYPES.includes('System.Int64'));
  assert.ok(SUPPORTED_PARAMETER_TYPES.includes('System.Nullable`1[System.Guid]'));
  assert.ok(SUPPORTED_PARAMETER_TYPES.includes('System.Collections.Generic.IReadOnlyList`1[System.Guid]'));
  assert.equal(SUPPORTED_PARAMETER_TYPES.includes('System.Decimal'), false);
  assert.equal(SUPPORTED_PARAMETER_TYPES.includes('System.Text.Json.JsonElement'), false);
});

test('unsafe numeric types are rejected instead of being silently materialized', () => {
  for (const type of ['System.Decimal', 'System.Text.Json.JsonElement']) {
    const method = {
      name: 'SyntheticUnsupported',
      parameters: [
        { name: 'value', clrType: type, cancellation: false, allowsNull: false, position: 0 },
        { name: 'cancellationToken', clrType: 'System.Threading.CancellationToken', cancellation: true, allowsNull: false, position: 1 },
      ],
    };
    assert.throws(
      () => bindArguments(method, [1], { binders: createBinderRegistry(), cancellationToken: TOKEN }),
      (error) => error.code === 'UNSUPPORTED_CAPABILITY' && error.details.type === type,
    );
  }
});
