#!/usr/bin/env node
/**
 * Rebuild `src/desktop/contracts/constants.mjs` and `methods.mjs` from the reflected C# fixture.
 *
 * Usage:
 *   node Hub/server-node/test/desktop-contracts/generate-desktop-contracts.mjs [--check]
 */
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const testDirectory = path.dirname(fileURLToPath(import.meta.url));
const fixturesDirectory = path.join(testDirectory, 'fixtures');
const metadataDirectory = path.resolve(testDirectory, '../../src/desktop/contracts');

function readJson(name) {
  return JSON.parse(fs.readFileSync(path.join(fixturesDirectory, name), 'utf8'));
}

function assert(condition, message) {
  if (!condition) throw new Error(message);
}

function constantsObject(entries) {
  return Object.fromEntries(
    entries.map((entry) => {
      const separator = entry.indexOf('\u0000');
      assert(separator > 0, 'Malformed reflected constant.');
      return [entry.slice(0, separator), entry.slice(separator + 1)];
    }),
  );
}

function buildMethods(snapshot) {
  return snapshot.services.map((service) => ({
    key: service.key,
    contract: service.contract,
    methods: service.methods.map((method) => {
      const parameters = method.parameters.map((parameter) => ({
        name: parameter.name,
        clrType: parameter.type,
        position: parameter.position,
        cancellation: parameter.is_cancellation,
        optional: parameter.is_optional,
        hasDefault: parameter.has_default,
        defaultValue: parameter.default_value,
        allowsNull: parameter.allows_null,
      }));
      const wireTypes = parameters
        .filter((parameter) => !parameter.cancellation)
        .map((parameter) => parameter.clrType);
      const expectedKey = `${method.name}(${wireTypes.join(',')})`;
      assert(
        method.method_key === expectedKey,
        `Reflected method key '${method.method_key}' does not match '${expectedKey}'.`,
      );
      return {
        name: method.name,
        methodKey: method.method_key,
        declaringType: method.declaring_type,
        returnType: method.return_type,
        isTask: method.is_task,
        isVoidTask: method.is_void_task,
        resultType: method.result_type,
        cachedSync: method.cached_sync,
        parameters,
      };
    }),
    excludedMethods: service.excluded_methods.map((method) => ({
      name: method.name,
      methodKey: method.method_key,
    })),
  }));
}

function renderConstantsModule(snapshot, sourceCommit) {
  const desktop = constantsObject(snapshot.protocol.desktop.constants);
  const receipts = constantsObject(snapshot.protocol.message_receipts.constants);
  const attachments = constantsObject(snapshot.protocol.attachment_upload.constants);
  return `/**
 * Frozen desktop protocol constants reflected from the real C# contracts at commit
 * ${sourceCommit.slice(0, 7)}. Names mirror the C# const fields; do not hand-edit values.
 */
import { deepFreeze } from './freeze.mjs';

export const CONTRACT_VERSION = ${JSON.stringify(snapshot.contract_version)};

export const DESKTOP_CONSTANTS = deepFreeze(${JSON.stringify(desktop, null, 2)});

export const MESSAGE_RECEIPT_CONSTANTS = deepFreeze(${JSON.stringify(receipts, null, 2)});

export const ATTACHMENT_UPLOAD_CONSTANTS = deepFreeze(${JSON.stringify(attachments, null, 2)});
`;
}

function renderMethodsModule(services, sourceCommit) {
  return `/**
 * Frozen desktop RPC service and method allowlist reflected from the real C# implementation at
 * commit ${sourceCommit.slice(0, 7)}. Method keys are CLR MethodKey strings; parameters retain
 * CLR types, optional/default/nullability metadata. Do not hand-edit entries.
 */
import { deepFreeze } from './freeze.mjs';

export const DESKTOP_SERVICES = deepFreeze(${JSON.stringify(services, null, 2)});
`;
}

/** Render both contract modules from the checked-in fixture. */
export function renderDesktopModules() {
  const capture = JSON.parse(fs.readFileSync(path.join(fixturesDirectory, 'capture.json'), 'utf8'));
  assert(/^[0-9a-f]{40}$/.test(capture.source_commit ?? ''), 'capture.json source_commit must be a full SHA-1.');
  const snapshot = readJson('csharp-desktop-contract.json');
  assert(snapshot.contract_version === '1.0', 'Unexpected contract version in reflected snapshot.');
  assert(snapshot.protocol.desktop.constants.length > 0, 'Reflected snapshot has no protocol constants.');

  const services = buildMethods(snapshot);
  for (const service of services) {
    const keys = service.methods.map((method) => method.methodKey);
    assert(new Set(keys).size === keys.length, `Service '${service.key}' contains duplicate method keys.`);
  }

  return {
    sourceCommit: capture.source_commit,
    snapshot,
    services,
    files: new Map([
      ['constants.mjs', renderConstantsModule(snapshot, capture.source_commit)],
      ['methods.mjs', renderMethodsModule(services, capture.source_commit)],
    ]),
  };
}

const invokedDirectly =
  process.argv[1] !== undefined &&
  pathToFileURL(path.resolve(process.argv[1])).href === import.meta.url;

if (invokedDirectly) {
  const arguments_ = process.argv.slice(2);
  if (arguments_.includes('--help') || arguments_.includes('-h')) {
    console.log('Usage: node Hub/server-node/test/desktop-contracts/generate-desktop-contracts.mjs [--check]');
    process.exit(0);
  }
  const unknown = arguments_.filter((argument) => argument !== '--check');
  if (unknown.length > 0) {
    console.error(`Unknown argument(s): ${unknown.join(', ')}; only --check is supported.`);
    process.exitCode = 2;
  } else {
    const checkOnly = arguments_.includes('--check');
    const { files, sourceCommit } = renderDesktopModules();
    let drift = false;
    for (const [name, content] of files) {
      const target = path.join(metadataDirectory, name);
      if (checkOnly) {
        if (fs.readFileSync(target, 'utf8') !== content) {
          drift = true;
          console.error(`Drift: src/desktop/contracts/${name} does not match the reflected fixture.`);
        }
      } else {
        fs.writeFileSync(target, content);
        console.log(`Wrote src/desktop/contracts/${name} from ${sourceCommit.slice(0, 7)}.`);
      }
    }
    if (checkOnly) {
      if (drift) {
        console.error('Run without --check to regenerate, then review the contract diff.');
        process.exitCode = 1;
      } else {
        console.log('Desktop contract modules match the reflected C# fixture.');
      }
    }
  }
}
