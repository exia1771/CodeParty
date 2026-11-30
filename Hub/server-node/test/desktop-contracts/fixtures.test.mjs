import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

import { DESKTOP_SERVICE_KEYS, SOURCE_COMMIT } from '../../src/desktop/contracts/index.mjs';
import { renderDesktopModules } from './generate-desktop-contracts.mjs';

const testDirectory = path.dirname(fileURLToPath(import.meta.url));
const fixturesDirectory = path.join(testDirectory, 'fixtures');
const contractsDirectory = path.resolve(testDirectory, '../../src/desktop/contracts');
const capture = JSON.parse(fs.readFileSync(path.join(fixturesDirectory, 'capture.json'), 'utf8'));
const snapshot = JSON.parse(
  fs.readFileSync(path.join(fixturesDirectory, 'csharp-desktop-contract.json'), 'utf8'),
);

test('the reflected fixture matches its recorded hash, size and source commit', () => {
  const bytes = fs.readFileSync(path.join(fixturesDirectory, 'csharp-desktop-contract.json'));
  assert.equal(bytes.length, capture.fixtures['csharp-desktop-contract.json'].bytes);
  assert.equal(
    createHash('sha256').update(bytes).digest('hex'),
    capture.fixtures['csharp-desktop-contract.json'].sha256,
  );
  assert.equal(capture.source_commit, SOURCE_COMMIT);
  assert.equal(capture.counts.services, 6);
  assert.equal(capture.counts.methods, 155);
  assert.equal(capture.counts.excluded_methods, 48);
  assert.equal(capture.counts.constants, 36);
  assert.equal(capture.source_paths.length, 7);
});

test('the fixture keeps the reflected service allowlist and exclusions internally consistent', () => {
  assert.deepEqual(snapshot.services.map((service) => service.key), DESKTOP_SERVICE_KEYS);
  for (const service of snapshot.services) {
    const keys = service.methods.map((method) => method.method_key);
    assert.equal(new Set(keys).size, keys.length);
    for (const method of service.methods) {
      const wireTypes = method.parameters
        .filter((parameter) => !parameter.is_cancellation)
        .map((parameter) => parameter.type);
      assert.equal(method.method_key, `${method.name}(${wireTypes.join(',')})`);
      assert.equal(method.parameters.length >= wireTypes.length, true);
      assert.equal(method.parameters.filter((parameter) => parameter.is_cancellation).length <= 1, true);
    }
  }
});

test('checked-in contract modules are exactly reproducible from the fixture', () => {
  const { files, sourceCommit } = renderDesktopModules();
  assert.equal(sourceCommit, SOURCE_COMMIT);
  assert.deepEqual([...files.keys()].sort(), ['constants.mjs', 'methods.mjs']);
  for (const [name, content] of files) {
    assert.equal(
      fs.readFileSync(path.join(contractsDirectory, name), 'utf8'),
      content,
      `${name} must be regenerated with generate-desktop-contracts.mjs`,
    );
  }
});

test('offline capture scaffold is present and points at the real C# project', () => {
  const template = fs.readFileSync(
    path.join(testDirectory, 'capture', 'CaptureDesktopContract.cs.txt'),
    'utf8',
  );
  const script = fs.readFileSync(path.join(testDirectory, 'capture-csharp-contract.mjs'), 'utf8');
  const generator = fs.readFileSync(path.join(testDirectory, 'generate-desktop-contracts.mjs'), 'utf8');

  assert.match(template, /HH_DESKTOP_CONTRACT_DIR/);
  assert.match(template, /DesktopProtocol\.Services/);
  assert.match(template, /DesktopProtocol\.MethodKey/);
  assert.match(template, /TempDesktopContractDumpTests/);
  assert.match(script, /TempDesktopContractDumpTests\.cs/);
  assert.match(script, /HarnessHub\.Server\.Tests\/HarnessHub\.Server\.Tests\.csproj/);
  assert.match(script, /HH_DESKTOP_CONTRACT_DIR/);
  assert.match(generator, /renderDesktopModules/);
  assert.equal(
    fs.existsSync(
      path.resolve(testDirectory, '../../../server/tests/HarnessHub.Server.Tests/TempDesktopContractDumpTests.cs'),
    ),
    false,
  );
});
