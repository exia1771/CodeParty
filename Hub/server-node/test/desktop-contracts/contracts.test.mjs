import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

import {
  DESKTOP_CONSTANTS,
  DESKTOP_SERVICE_KEYS,
  buildMethodKey,
  getMethod,
  getMethodsByName,
  getService,
  listMethods,
  listServices,
  wireParameters,
} from '../../src/desktop/contracts/index.mjs';
import { verifyDesktopContracts } from './verify-desktop-contracts.mjs';

const testDirectory = path.dirname(fileURLToPath(import.meta.url));

function fixture(name) {
  return JSON.parse(fs.readFileSync(path.join(testDirectory, 'fixtures', name), 'utf8'));
}

test('the reflected C# fixture and Node module pass the repeatable verifier', () => {
  const { errors, summary } = verifyDesktopContracts();
  assert.deepEqual(errors, []);
  assert.deepEqual(summary, {
    services: 6,
    methods: 155,
    excludedMethods: 48,
    negotiatedHeaders: 24,
    coreHeaders: 3,
    metaEntries: 77,
  });
});

test('the service allowlist and counts mirror DesktopProtocol.Services exactly', () => {
  const snapshot = fixture('csharp-desktop-contract.json');
  assert.deepEqual(DESKTOP_SERVICE_KEYS, snapshot.services.map((service) => service.key));
  assert.deepEqual(
    listServices().map((service) => [service.key, service.contract, service.methods.length, service.excludedMethods.length]),
    [
      ['admin', 'HarnessHub.Contracts.IAdminService', 120, 6],
      ['queries', 'HarnessHub.Contracts.IQueryService', 29, 0],
      ['commands', 'HarnessHub.Contracts.ICommandService', 3, 41],
      ['meta', 'HarnessHub.Contracts.IMetaQuery', 1, 0],
      ['application', 'HarnessHub.Contracts.IApplicationInfoQuery', 1, 0],
      ['resources', 'HarnessHub.Contracts.IReceiverResourceService', 1, 1],
    ],
  );
});

test('MethodKey disambiguates overloads and excludes CancellationToken', () => {
  const overloads = getMethodsByName('queries', 'GetParticipationContextAsync');
  assert.equal(overloads.length, 2);
  assert.deepEqual(
    overloads.map((method) => method.methodKey),
    [
      'GetParticipationContextAsync(System.Guid,System.Guid)',
      'GetParticipationContextAsync(System.Guid,System.Guid,System.Nullable`1[System.Guid])',
    ],
  );

  const withBranch = getMethod('queries', overloads[1].methodKey);
  assert.deepEqual(wireParameters(withBranch).map((parameter) => parameter.name), ['projectId', 'membershipId', 'branchId']);
  assert.equal(withBranch.parameters.at(-1).cancellation, true);
  assert.equal(withBranch.parameters[2].allowsNull, true);

  const multi = getMethod('queries', 'GetProjectsAsync(System.Boolean)');
  const includeTaskConversations = wireParameters(multi)[0];
  assert.equal(includeTaskConversations.name, 'includeTaskConversations');
  assert.equal(includeTaskConversations.hasDefault, true);
  assert.equal(includeTaskConversations.defaultValue, 'false');
  assert.equal(includeTaskConversations.allowsNull, false);
  // CancellationToken stays first in CLR reflection order but is excluded from wire arguments.
  assert.equal(multi.parameters[0].cancellation, true);
  assert.equal(multi.parameters[0].position, 0);

  for (const service of listServices()) {
    for (const method of service.methods) {
      assert.equal(buildMethodKey(method.name, wireParameters(method).map((parameter) => parameter.clrType)), method.methodKey);
      assert.ok(method.parameters.filter((parameter) => parameter.cancellation).length <= 1);
    }
  }
});

test('command, cached metadata and resource methods keep their exact return shapes', () => {
  assert.deepEqual(
    listMethods('commands').map((method) => method.name),
    ['RespondInteractionAsync', 'RevokeInteractionApprovalAsync', 'SendMessageAsync'],
  );
  for (const method of listMethods('commands')) {
    assert.equal(method.isTask, true);
    assert.equal(method.resultType.startsWith('HarnessHub.Contracts.Commands.CommandResult`1['), true);
    assert.equal(wireParameters(method).at(-1).clrType, 'HarnessHub.Contracts.Commands.CommandOptions');
  }

  for (const [service, contract] of [['meta', 'HarnessHub.Contracts.MetaView'], ['application', 'HarnessHub.Contracts.ApplicationInfo']]) {
    const method = listMethods(service)[0];
    assert.equal(method.methodKey, service === 'meta' ? 'GetMeta()' : 'GetApplicationInfo()');
    assert.equal(method.cachedSync, true);
    assert.equal(method.isTask, false);
    assert.equal(method.returnType, contract);
    assert.deepEqual(wireParameters(method), []);
  }

  const allMethods = listServices().flatMap((service) => service.methods);
  assert.deepEqual(
    allMethods.filter((method) => method.isVoidTask).map((method) => method.methodKey),
    ['SetForegroundBranchesAsync(System.Guid,System.Collections.Generic.IReadOnlyList`1[System.Guid])'],
  );
  assert.deepEqual(
    allMethods.filter((method) => method.cachedSync).map((method) => `${method.declaringType}.${method.name}`),
    ['HarnessHub.Contracts.IMetaQuery.GetMeta', 'HarnessHub.Contracts.IApplicationInfoQuery.GetApplicationInfo'],
  );

  const resource = listMethods('resources')[0];
  assert.equal(resource.methodKey, 'BrowseAsync(System.Guid,HarnessHub.Contracts.Receivers.ReceiverResourceQuery)');
  assert.equal(resource.resultType, 'HarnessHub.Contracts.Receivers.ReceiverResourceResult');
});

test('the desktop denylist covers retired admin, command and resource methods', () => {
  const admin = getService('admin');
  assert.deepEqual(
    admin.excludedMethods.map((method) => method.name).sort(),
    [
      'ArchiveTaskConversationAsync',
      'CloseBranchSessionsForRestartAsync',
      'MarkTaskDirectoryUnavailableAsync',
      'OpenTaskConversationAsync',
      'RestoreTaskConversationAsync',
      'SweepBranchSessionsAsync',
    ],
  );
  assert.deepEqual(getService('resources').excludedMethods.map((method) => method.name), ['SyncAsync']);
  assert.equal(getService('commands').excludedMethods.length, 41);
  assert.equal(getService('commands').excludedMethods.some((method) => method.name === 'AcknowledgeInboxAsync'), true);
});

test('service and method descriptors are frozen metadata without handlers or endpoints', () => {
  for (const service of listServices()) {
    assert.deepEqual(Object.keys(service).sort(), ['contract', 'excludedMethods', 'key', 'methods']);
    assert.ok(Object.isFrozen(service));
    assert.ok(Object.isFrozen(service.methods));
    assert.ok(Object.isFrozen(service.excludedMethods));
    for (const method of service.methods) {
      assert.deepEqual(
        Object.keys(method).sort(),
        [
          'cachedSync',
          'declaringType',
          'isTask',
          'isVoidTask',
          'methodKey',
          'name',
          'parameters',
          'resultType',
          'returnType',
        ],
      );
      assert.equal(method.methodKey.startsWith(`${method.name}(`), true);
      assert.ok(Object.isFrozen(method));
      assert.ok(Object.isFrozen(method.parameters));
      for (const forbidden of ['handler', 'execute', 'route', 'endpoint', 'authorization', 'invoke']) {
        assert.equal(Object.hasOwn(method, forbidden), false, `${method.methodKey} exposes ${forbidden}`);
      }
    }
  }
});

test('frozen descriptors reject mutation', () => {
  assert.throws(() => {
    listServices()[0].key = 'mutated';
  }, TypeError);
  assert.throws(() => {
    listMethods('admin')[0].parameters[0].name = 'mutated';
  }, TypeError);
  assert.throws(() => {
    getService('admin').methods.push({});
  }, TypeError);
});

test('desktop constants are the reflected values', () => {
  assert.equal(DESKTOP_CONSTANTS.Path, '/desktop/v1');
  assert.equal(DESKTOP_CONSTANTS.VersionHeader, 'X-HarnessHub-Desktop-Version');
  assert.equal(DESKTOP_CONSTANTS.SessionHeader, 'X-HarnessHub-Desktop-Session');
  assert.equal(DESKTOP_CONSTANTS.ClientIdHeader, 'X-HarnessHub-Client-Id');
});
