#!/usr/bin/env node
/**
 * Repeatable verifier for the Node desktop RPC contract metadata.
 *
 * Compares every exported descriptor against the reflected C# fixture, rebuilds CLR MethodKeys,
 * checks the fixed service/method allowlist, validates protocol constants and the opt-in header
 * table, and confirms the generated modules are reproducible. It never starts a server.
 *
 * Usage:
 *   node Hub/server-node/test/desktop-contracts/verify-desktop-contracts.mjs
 */
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

import * as contracts from '../../src/desktop/contracts/index.mjs';
import { renderDesktopModules } from './generate-desktop-contracts.mjs';

const testDirectory = path.dirname(fileURLToPath(import.meta.url));
const fixturesDirectory = path.join(testDirectory, 'fixtures');
const contractsDirectory = path.resolve(testDirectory, '../../src/desktop/contracts');

function readJson(name) {
  return JSON.parse(fs.readFileSync(path.join(fixturesDirectory, name), 'utf8'));
}

function constantsFrom(entries) {
  return Object.fromEntries(
    entries.map((entry) => {
      const separator = entry.indexOf('\u0000');
      return [entry.slice(0, separator), entry.slice(separator + 1)];
    }),
  );
}

function cloneWithoutNullability(parameter) {
  return {
    name: parameter.name,
    clrType: parameter.type,
    position: parameter.position,
    cancellation: parameter.is_cancellation,
    optional: parameter.is_optional,
    hasDefault: parameter.has_default,
    defaultValue: parameter.default_value,
    allowsNull: parameter.allows_null,
  };
}

function cloneMethod(method) {
  return {
    name: method.name,
    methodKey: method.method_key,
    declaringType: method.declaring_type,
    returnType: method.return_type,
    isTask: method.is_task,
    isVoidTask: method.is_void_task,
    resultType: method.result_type,
    cachedSync: method.cached_sync,
    parameters: method.parameters.map(cloneWithoutNullability),
  };
}

function equalJson(left, right) {
  return JSON.stringify(left) === JSON.stringify(right);
}

/**
 * @returns {{ errors: string[], summary: object }}
 */
export function verifyDesktopContracts({ checkGenerated = true } = {}) {
  const errors = [];
  const snapshot = readJson('csharp-desktop-contract.json');
  const capture = readJson('capture.json');

  const fail = (message) => errors.push(message);

  if (capture.source_commit !== contracts.SOURCE_COMMIT) {
    fail(`capture.json source_commit ${capture.source_commit} !== SOURCE_COMMIT ${contracts.SOURCE_COMMIT}.`);
  }
  if (snapshot.contract_version !== contracts.CONTRACT_VERSION) {
    fail(`contract version ${snapshot.contract_version} !== ${contracts.CONTRACT_VERSION}.`);
  }

  const constantGroups = [
    ['desktop', contracts.DESKTOP_CONSTANTS, snapshot.protocol.desktop],
    ['message_receipts', contracts.MESSAGE_RECEIPT_CONSTANTS, snapshot.protocol.message_receipts],
    ['attachment_upload', contracts.ATTACHMENT_UPLOAD_CONSTANTS, snapshot.protocol.attachment_upload],
  ];
  for (const [name, exported, reflected] of constantGroups) {
    const expected = constantsFrom(reflected.constants);
    const exportedKeys = Object.keys(exported).sort();
    const expectedKeys = Object.keys(expected).sort();
    if (!equalJson(exportedKeys, expectedKeys)) {
      fail(`${name} constant keys differ from the reflected C# constants.`);
    }
    for (const key of expectedKeys) {
      if (exported[key] !== expected[key]) {
        fail(`${name}.${key} is ${JSON.stringify(exported[key])}, expected ${JSON.stringify(expected[key])}.`);
      }
    }
  }

  const reflectedServices = snapshot.services;
  const reflectedKeys = reflectedServices.map((service) => service.key);
  if (!equalJson(contracts.DESKTOP_SERVICE_KEYS, reflectedKeys)) {
    fail(`Service keys ${JSON.stringify(contracts.DESKTOP_SERVICE_KEYS)} differ from ${JSON.stringify(reflectedKeys)}.`);
  }

  let methodCount = 0;
  let excludedCount = 0;
  for (const [index, reflected] of reflectedServices.entries()) {
    const service = contracts.listServices()[index];
    if (service?.key !== reflected.key || service?.contract !== reflected.contract) {
      fail(`Service at index ${index} does not match reflected '${reflected.key}'.`);
      continue;
    }
    if (!equalJson(service.methods, reflected.methods.map(cloneMethod))) {
      fail(`Service '${reflected.key}' methods differ from the reflected allowlist.`);
    }
    if (!equalJson(service.excludedMethods, reflected.excluded_methods.map((method) => ({ name: method.name, methodKey: method.method_key })))) {
      fail(`Service '${reflected.key}' exclusions differ from the reflected methods.`);
    }

    const keys = new Set();
    for (const method of service.methods) {
      methodCount += 1;
      if (keys.has(method.methodKey)) fail(`Service '${service.key}' has duplicate method key '${method.methodKey}'.`);
      keys.add(method.methodKey);

      const wireTypes = method.parameters
        .filter((parameter) => !parameter.cancellation)
        .map((parameter) => parameter.clrType);
      const rebuilt = contracts.buildMethodKey(method.name, wireTypes);
      if (rebuilt !== method.methodKey) {
        fail(`Method key '${method.methodKey}' rebuilds as '${rebuilt}'.`);
      }
      if (contracts.getMethod(service.key, method.methodKey) !== method) {
        fail(`getMethod('${service.key}', '${method.methodKey}') did not return the descriptor.`);
      }
      if (method.isTask === method.cachedSync) {
        fail(`Method '${method.methodKey}' must be either Task-based or cached sync.`);
      }
      if (method.isVoidTask !== (method.returnType === 'System.Threading.Tasks.Task')) {
        fail(`Method '${method.methodKey}' Task/void flags are inconsistent.`);
      }
    }
    excludedCount += service.excludedMethods.length;
  }

  for (const service of contracts.listServices()) {
    if (service !== contracts.getService(service.key)) {
      fail(`getService('${service.key}') did not return the frozen descriptor.`);
    }
  }

  const headerConstantNames = (entries) => entries
    .map((entry) => entry.slice(0, entry.indexOf('\u0000')))
    .filter((name) => name.endsWith('Header'));
  const allHeaders = [
    ...headerConstantNames(snapshot.protocol.desktop.constants),
    ...headerConstantNames(snapshot.protocol.message_receipts.constants),
    ...headerConstantNames(snapshot.protocol.attachment_upload.constants),
  ];

  const headerNames = new Set();
  const addHeader = (group, constant, expectedValue, label) => {
    const exported = group === 'desktop'
      ? contracts.DESKTOP_CONSTANTS
      : group === 'receipts'
        ? contracts.MESSAGE_RECEIPT_CONSTANTS
        : contracts.ATTACHMENT_UPLOAD_CONSTANTS;
    if (exported[constant] !== expectedValue) {
      fail(`${label} header constant ${constant} is not ${JSON.stringify(expectedValue)}.`);
    }
    if (headerNames.has(expectedValue)) fail(`Header ${expectedValue} is mapped more than once.`);
    headerNames.add(expectedValue);
  };

  for (const core of contracts.CORE_HEADERS) {
    addHeader(core.group, core.headerConstant, core.header, `core:${core.id}`);
    if (core.requirement !== 'required' && core.requirement !== 'optional') {
      fail(`core:${core.id} has invalid requirement '${core.requirement}'.`);
    }
    for (const methodReference of core.requiredForMethods) {
      const separator = methodReference.indexOf(':');
      const serviceKey = separator > 0 ? methodReference.slice(0, separator) : '';
      const methodKey = separator > 0 ? methodReference.slice(separator + 1) : '';
      if (separator <= 0 || contracts.getMethod(serviceKey, methodKey) === null) {
        fail(`core:${core.id} references unknown method '${methodReference}'.`);
      }
    }
  }

  const metaEntryNames = new Set(snapshot.meta_entries.map((entry) => entry.json_name));
  const negotiationIds = new Set();
  for (const entry of contracts.NEGOTIATED_HEADERS) {
    if (negotiationIds.has(entry.id)) fail(`Duplicate negotiation id '${entry.id}'.`);
    negotiationIds.add(entry.id);
    addHeader(entry.group, entry.headerConstant, entry.header, `negotiation:${entry.id}`);

    const constants = entry.group === 'desktop'
      ? contracts.DESKTOP_CONSTANTS
      : entry.group === 'receipts'
        ? contracts.MESSAGE_RECEIPT_CONSTANTS
        : contracts.ATTACHMENT_UPLOAD_CONSTANTS;
    if (constants[entry.versionConstant] !== entry.version) {
      fail(`negotiation:${entry.id} version constant ${entry.versionConstant} does not match '${entry.version}'.`);
    }
    for (const metaEntry of entry.metaEntries) {
      if (!metaEntryNames.has(metaEntry)) {
        fail(`negotiation:${entry.id} references unknown meta entry '${metaEntry}'.`);
      }
    }
    for (const requirement of entry.requires) {
      if (!negotiationIds.has(requirement) && !contracts.NEGOTIATED_HEADERS.some((item) => item.id === requirement)) {
        fail(`negotiation:${entry.id} requires unknown header '${requirement}'.`);
      }
    }
  }

  const negotiatedHeaderNames = new Set([
    ...contracts.CORE_HEADERS.map((entry) => entry.header),
    ...contracts.NEGOTIATED_HEADERS.map((entry) => entry.header),
  ]);
  for (const name of allHeaders) {
    const value = [
      contracts.DESKTOP_CONSTANTS[name],
      contracts.MESSAGE_RECEIPT_CONSTANTS[name],
      contracts.ATTACHMENT_UPLOAD_CONSTANTS[name],
    ].find((candidate) => typeof candidate === 'string');
    if (!negotiatedHeaderNames.has(value)) {
      fail(`Reflected header constant '${name}' is not mapped by CORE_HEADERS or NEGOTIATED_HEADERS.`);
    }
  }

  if (checkGenerated) {
    const { files, sourceCommit } = renderDesktopModules();
    if (sourceCommit !== contracts.SOURCE_COMMIT) {
      fail(`Generator source commit ${sourceCommit} !== SOURCE_COMMIT ${contracts.SOURCE_COMMIT}.`);
    }
    for (const [name, content] of files) {
      const current = fs.readFileSync(path.join(contractsDirectory, name), 'utf8');
      if (current !== content) {
        fail(`src/desktop/contracts/${name} is not reproducible from the fixture.`);
      }
    }
  }

  return {
    errors,
    summary: {
      services: contracts.DESKTOP_SERVICE_KEYS.length,
      methods: methodCount,
      excludedMethods: excludedCount,
      negotiatedHeaders: contracts.NEGOTIATED_HEADERS.length,
      coreHeaders: contracts.CORE_HEADERS.length,
      metaEntries: metaEntryNames.size,
    },
  };
}

const invokedDirectly =
  process.argv[1] !== undefined &&
  pathToFileURL(path.resolve(process.argv[1])).href === import.meta.url;

if (invokedDirectly) {
  const { errors, summary } = verifyDesktopContracts();
  if (errors.length > 0) {
    for (const error of errors) console.error(`- ${error}`);
    console.error(`Desktop contract verification failed with ${errors.length} error(s).`);
    process.exitCode = 1;
  } else {
    console.log(
      `Desktop contract verified: ${summary.services} services, ${summary.methods} methods, ` +
        `${summary.excludedMethods} exclusions, ${summary.coreHeaders}+${summary.negotiatedHeaders} headers, ` +
        `${summary.metaEntries} meta entries.`,
    );
  }
}
