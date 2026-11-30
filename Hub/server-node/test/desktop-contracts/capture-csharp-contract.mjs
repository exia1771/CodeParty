#!/usr/bin/env node
/**
 * Regenerate the Hub desktop RPC contract fixture from the versioned C# implementation.
 *
 * Copies `capture/CaptureDesktopContract.cs.txt` into the C# test project as a temporary xUnit
 * test, runs only that test against reflection, then removes the copied file. The C# project and
 * its tests are never modified.
 *
 * Usage:
 *   node Hub/server-node/test/desktop-contracts/capture-csharp-contract.mjs \
 *     [--source-commit <40-hex>] [--captured-at YYYY-MM-DD]
 */
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const testDirectory = path.dirname(fileURLToPath(import.meta.url));
const repositoryRoot = path.resolve(testDirectory, '../../../..');
const fixturesDirectory = path.join(testDirectory, 'fixtures');
const capturePath = path.join(fixturesDirectory, 'capture.json');
const fixturePath = path.join(fixturesDirectory, 'csharp-desktop-contract.json');
const templatePath = path.join(testDirectory, 'capture', 'CaptureDesktopContract.cs.txt');
const targetPath = path.join(
  repositoryRoot,
  'Hub/server/tests/HarnessHub.Server.Tests/TempDesktopContractDumpTests.cs',
);
const projectPath = path.join(
  repositoryRoot,
  'Hub/server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj',
);

const sourcePaths = [
  'Hub/shared/HarnessHub.Contracts/Desktop/DesktopProtocol.cs',
  'Hub/shared/HarnessHub.Contracts/Desktop/DesktopMessageReceipts.cs',
  'Hub/shared/HarnessHub.Contracts/Attachments/AttachmentUploads.cs',
  'Hub/shared/HarnessHub.Contracts/IMetaQuery.cs',
  'Hub/server/HarnessHub.Transports/Desktop/DesktopEndpointExtensions.cs',
  'Hub/shared/HarnessHub.Remote/RemoteServiceFactory.cs',
  'Hub/server/tests/HarnessHub.Server.Tests/DesktopTransportTests.cs',
];

const usage = `Usage: node ${path.relative(repositoryRoot, fileURLToPath(import.meta.url))} [--source-commit <40-hex>] [--captured-at YYYY-MM-DD]`;
if (process.argv.includes('--help') || process.argv.includes('-h')) {
  console.log(usage);
  process.exit(0);
}

function fail(message) {
  throw new Error(message);
}

function parseArguments(argv) {
  const options = { sourceCommit: null, capturedAt: null };
  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    if (argument === '--source-commit' || argument === '--captured-at') {
      const value = argv[index + 1];
      if (value === undefined || value.startsWith('--')) fail(`${argument} requires a value.`);
      if (argument === '--source-commit') {
        if (!/^[0-9a-f]{40}$/.test(value)) fail('--source-commit must be a full lowercase SHA-1.');
        options.sourceCommit = value;
      } else {
        if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) fail('--captured-at must use YYYY-MM-DD.');
        options.capturedAt = value;
      }
      index += 1;
      continue;
    }
    fail(`Unknown argument '${argument}'.`);
  }
  return options;
}

const options = parseArguments(process.argv.slice(2));
if (!fs.existsSync(templatePath)) fail(`Capture template is missing: ${templatePath}`);
if (fs.existsSync(targetPath)) fail(`Refusing to overwrite existing C# file: ${targetPath}`);

const dotnet = spawnSync('dotnet', ['--version'], { encoding: 'utf8' });
if (dotnet.error?.code === 'ENOENT') fail('dotnet is required to capture the desktop contract.');
if (dotnet.status !== 0) fail(`dotnet --version failed: ${dotnet.stderr || dotnet.stdout}`);

fs.mkdirSync(fixturesDirectory, { recursive: true });
fs.copyFileSync(templatePath, targetPath);
console.log(`Copied capture test to ${path.relative(repositoryRoot, targetPath)}.`);

let testStatus = 1;
try {
  const result = spawnSync(
    'dotnet',
    ['test', projectPath, '--filter', 'FullyQualifiedName~TempDesktopContractDumpTests', '-v', 'minimal'],
    {
      cwd: repositoryRoot,
      env: { ...process.env, HH_DESKTOP_CONTRACT_DIR: fixturesDirectory },
      stdio: 'inherit',
    },
  );
  testStatus = result.status ?? 1;
} finally {
  if (fs.existsSync(targetPath)) fs.rmSync(targetPath);
}

if (testStatus !== 0) fail(`C# desktop contract capture failed with exit code ${testStatus}.`);
if (!fs.existsSync(fixturePath)) fail('Capture did not produce csharp-desktop-contract.json.');

const snapshot = JSON.parse(fs.readFileSync(fixturePath, 'utf8'));
if (!Array.isArray(snapshot.services) || snapshot.services.length === 0) {
  fail('Captured snapshot has no desktop services.');
}
for (const service of snapshot.services) {
  if (!service.key || !Array.isArray(service.methods) || !Array.isArray(service.excluded_methods)) {
    fail(`Captured service '${service.key}' is missing methods or exclusions.`);
  }
  const keys = service.methods.map((method) => method.method_key);
  if (new Set(keys).size !== keys.length) fail(`Service '${service.key}' has duplicate method keys.`);
}

const previous = fs.existsSync(capturePath)
  ? JSON.parse(fs.readFileSync(capturePath, 'utf8'))
  : { source_repository: 'CodeParty', capture_method: null };
const bytes = fs.readFileSync(fixturePath);
const manifest = {
  ...previous,
  source_repository: 'CodeParty',
  source_paths: sourcePaths,
  capture_method:
    'Offline `capture-csharp-contract.mjs` copies `capture/CaptureDesktopContract.cs.txt` into the C# test project as a temporary xUnit test, runs only that test to reflect DesktopProtocol.Services/IsDesktopMethod/MethodKey and protocol constants, then removes the copied file.',
  captured_at: options.capturedAt ?? previous.captured_at ?? new Date().toISOString().slice(0, 10),
  source_commit: options.sourceCommit ?? previous.source_commit,
  fixtures: {
    'csharp-desktop-contract.json': {
      sha256: createHash('sha256').update(bytes).digest('hex'),
      bytes: bytes.length,
    },
  },
  counts: {
    services: snapshot.services.length,
    methods: snapshot.services.reduce((total, service) => total + service.methods.length, 0),
    excluded_methods: snapshot.services.reduce(
      (total, service) => total + service.excluded_methods.length,
      0,
    ),
    constants: Object.values(snapshot.protocol).reduce(
      (total, group) => total + group.constants.length,
      0,
    ),
  },
};
if (!/^[0-9a-f]{40}$/.test(manifest.source_commit ?? '')) {
  fail('capture.json source_commit is missing; pass --source-commit <40-hex>.');
}
fs.writeFileSync(capturePath, `${JSON.stringify(manifest, null, 2)}\n`);

console.log(
  `Captured ${manifest.counts.services} services / ${manifest.counts.methods} methods / ` +
    `${manifest.counts.excluded_methods} exclusions from ${manifest.source_commit}.`,
);
console.log('Next: node Hub/server-node/test/desktop-contracts/generate-desktop-contracts.mjs');
