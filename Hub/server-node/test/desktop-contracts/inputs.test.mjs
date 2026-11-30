import assert from 'node:assert/strict';
import test from 'node:test';

import {
  buildMethodKey,
  getMethod,
  getMethodsByName,
  getService,
  isSupportedMethod,
  listMethods,
  listServices,
  wireParameters,
} from '../../src/desktop/contracts/index.mjs';

test('service lookup rejects every value outside the fixed six-service allowlist', () => {
  const invalid = [
    '',
    'Admin',
    'admin ',
    '/admin',
    'toString',
    '__proto__',
    'constructor',
    'hasOwnProperty',
    null,
    undefined,
    0,
    1,
    false,
    {},
    [],
    Symbol('admin'),
  ];
  const calls = [
    (service) => getService(service),
    (service) => listMethods(service),
    (service) => getMethod(service, 'GetMeta()'),
    (service) => getMethodsByName(service, 'GetMeta'),
    (service) => isSupportedMethod(service, 'GetMeta()'),
  ];

  for (const call of calls) {
    for (const service of invalid) {
      assert.throws(() => call(service), RangeError, `service ${String(service)} must be rejected`);
    }
  }
});

test('method key and name validation rejects non-strings and empty keys', () => {
  for (const key of [undefined, null, '', 0, 123, false, {}, [], Symbol('GetMeta()')]) {
    assert.throws(() => getMethod('admin', key), TypeError);
    assert.throws(() => isSupportedMethod('admin', key), TypeError);
  }
  for (const name of [undefined, null, '', 0, 123, false, {}, [], Symbol('GetMeta')]) {
    assert.throws(() => getMethodsByName('admin', name), TypeError);
  }

  assert.equal(getMethod('admin', 'NotARealMethod()'), null);
  assert.equal(getMethod('meta', 'GetMeta(System.Guid)'), null);
  assert.equal(isSupportedMethod('admin', 'NotARealMethod()'), false);
  assert.deepEqual(getMethodsByName('admin', 'NotARealMethod'), []);
});

test('buildMethodKey follows the CLR format and validates its inputs', () => {
  assert.equal(buildMethodKey('GetMeta', []), 'GetMeta()');
  assert.equal(
    buildMethodKey('GetProjectsAsync', ['System.Boolean']),
    'GetProjectsAsync(System.Boolean)',
  );
  assert.equal(
    buildMethodKey('CreateTeamAsync', [
      'HarnessHub.Contracts.Admin.CreateTeamCommand',
      'HarnessHub.Contracts.Commands.CommandOptions',
    ]),
    'CreateTeamAsync(HarnessHub.Contracts.Admin.CreateTeamCommand,HarnessHub.Contracts.Commands.CommandOptions)',
  );

  for (const name of ['', 'Get Meta', '1GetMeta', 'GetMeta()', null, undefined, 1]) {
    assert.throws(() => buildMethodKey(name, []), TypeError);
  }
  for (const types of [null, undefined, 'System.Guid', ['System.Guid', 1], [{}]]) {
    assert.throws(() => buildMethodKey('GetMeta', types), TypeError);
  }
});

test('wireParameters requires a descriptor and excludes only CancellationToken', () => {
  for (const value of [null, undefined, {}, { parameters: null }, 'GetMeta']) {
    assert.throws(() => wireParameters(value), TypeError);
  }

  const method = getMethod('queries', 'GetProjectsAsync(System.Boolean)');
  const wire = wireParameters(method);
  assert.deepEqual(wire.map((parameter) => parameter.name), ['includeTaskConversations']);
  assert.deepEqual(wireParameters(getMethod('meta', 'GetMeta()')), []);
  assert.ok(Object.isFrozen(wire));
});

test('repeated reads return the same frozen descriptors', () => {
  assert.equal(listServices(), listServices());
  assert.equal(getService('admin'), getService('admin'));
  assert.equal(listMethods('admin'), listMethods('admin'));
  const first = getMethod('commands', 'SendMessageAsync(System.Guid,HarnessHub.Contracts.Commands.SendMessageCommand,HarnessHub.Contracts.Commands.CommandOptions)');
  const second = getMethod('commands', 'SendMessageAsync(System.Guid,HarnessHub.Contracts.Commands.SendMessageCommand,HarnessHub.Contracts.Commands.CommandOptions)');
  assert.equal(first, second);
});
