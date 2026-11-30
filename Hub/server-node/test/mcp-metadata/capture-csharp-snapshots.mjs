#!/usr/bin/env node
/**
 * Regenerate the Hub MCP metadata fixtures from the versioned C# implementation.
 *
 * The script copies `capture/CaptureMcpMetadataSnapshots.cs.txt` into the C# test project as a
 * temporary xUnit test, runs only that test against the isolated synthetic ServerTestFixture,
 * then removes the copied file. The original C# test project and its tests are never modified.
 *
 * Usage (from the repository root or any directory):
 *   node Hub/server-node/test/mcp-metadata/capture-csharp-snapshots.mjs \
 *     [--source-commit <40-hex C# commit>] [--captured-at YYYY-MM-DD]
 *
 * After a successful capture run the data-module generator:
 *   node Hub/server-node/test/mcp-metadata/generate-metadata-modules.mjs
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
const templatePath = path.join(testDirectory, 'capture', 'CaptureMcpMetadataSnapshots.cs.txt');
const targetPath = path.join(
  repositoryRoot,
  'Hub/server/tests/HarnessHub.Server.Tests/TempMcpMetadataDumpTests.cs',
);
const projectPath = path.join(
  repositoryRoot,
  'Hub/server/tests/HarnessHub.Server.Tests/HarnessHub.Server.Tests.csproj',
);

const usage = `Usage: node ${path.relative(repositoryRoot, fileURLToPath(import.meta.url))} [--source-commit <40-hex>] [--captured-at YYYY-MM-DD]`;

if (process.argv.includes('--help') || process.argv.includes('-h')) {
  console.log(usage);
  process.exit(0);
}

const fixtureNames = [
  'csharp-tools-legacy.json',
  'csharp-tools-model.json',
  'csharp-tool-help-legacy.json',
  'csharp-tool-help-model.json',
];

function fail(message) {
  throw new Error(message);
}

function parseArguments(argv) {
  const options = { sourceCommit: null, capturedAt: null };
  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    if (argument === '--source-commit' || argument === '--captured-at') {
      const value = argv[index + 1];
      if (value === undefined || value.startsWith('--')) {
        fail(`${argument} requires a value.`);
      }
      if (argument === '--source-commit') {
        if (!/^[0-9a-f]{40}$/.test(value)) {
          fail('--source-commit must be a full 40-character lowercase SHA-1.');
        }
        options.sourceCommit = value;
      } else {
        if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) {
          fail('--captured-at must use YYYY-MM-DD.');
        }
        options.capturedAt = value;
      }
      index += 1;
      continue;
    }
    fail(`Unknown argument '${argument}'.`);
  }
  return options;
}

function readJson(name) {
  return JSON.parse(fs.readFileSync(path.join(fixturesDirectory, name), 'utf8'));
}

function sha256(bytes) {
  return createHash('sha256').update(bytes).digest('hex');
}

const options = parseArguments(process.argv.slice(2));

if (!fs.existsSync(templatePath)) {
  fail(`Capture template is missing: ${templatePath}`);
}

if (fs.existsSync(targetPath)) {
  fail(`Refusing to overwrite existing C# file: ${targetPath}`);
}

const dotnet = spawnSync('dotnet', ['--version'], { encoding: 'utf8' });
if (dotnet.error?.code === 'ENOENT') {
  fail('dotnet is required to capture C# snapshots; install the .NET SDK first.');
}
if (dotnet.status !== 0) {
  fail(`dotnet --version failed: ${dotnet.stderr || dotnet.stdout}`);
}

fs.mkdirSync(fixturesDirectory, { recursive: true });
fs.copyFileSync(templatePath, targetPath);
console.log(`Copied capture test to ${path.relative(repositoryRoot, targetPath)}.`);

let testStatus = 1;
try {
  const result = spawnSync(
    'dotnet',
    [
      'test',
      projectPath,
      '--filter',
      'FullyQualifiedName~TempMcpMetadataDumpTests',
      '-v',
      'minimal',
    ],
    {
      cwd: repositoryRoot,
      env: { ...process.env, HH_MCP_SNAPSHOT_DIR: fixturesDirectory },
      stdio: 'inherit',
    },
  );
  testStatus = result.status ?? 1;
} finally {
  // The C# project must stay untouched in version control even when the test fails.
  if (fs.existsSync(targetPath)) {
    fs.rmSync(targetPath);
  }
}

if (testStatus !== 0) {
  fail(`C# snapshot capture failed with exit code ${testStatus}; snapshots may be incomplete.`);
}

for (const name of fixtureNames) {
  if (!fs.existsSync(path.join(fixturesDirectory, name))) {
    fail(`Capture did not produce ${name}.`);
  }
}

const legacyTools = readJson('csharp-tools-legacy.json');
const modelTools = readJson('csharp-tools-model.json');
const legacyHelp = readJson('csharp-tool-help-legacy.json');
const modelHelp = readJson('csharp-tool-help-model.json');

for (const snapshot of [legacyTools, modelTools]) {
  if (snapshot.tool_count !== snapshot.tools.length) {
    fail(`${snapshot.surface} tools snapshot count mismatch.`);
  }
  const names = snapshot.tools.map((tool) => tool.name);
  if (new Set(names).size !== names.length) {
    fail(`${snapshot.surface} tools snapshot contains duplicate names.`);
  }
}

if (legacyHelp.responses[0]?.request !== null || legacyHelp.responses[0]?.response?.kind !== 'index') {
  fail('Legacy help snapshot does not start with the index response.');
}
if (modelHelp.responses[0]?.request !== null || modelHelp.responses[0]?.response?.kind !== 'index') {
  fail('Model help snapshot does not start with the index response.');
}

const helpTopics = legacyHelp.responses[0].response.topics.length;
if (legacyHelp.responses.length !== helpTopics + 1 || modelHelp.responses.length !== helpTopics + 1) {
  fail('Help snapshots do not contain the index plus every canonical topic.');
}

const manifest = JSON.parse(fs.readFileSync(capturePath, 'utf8'));
manifest.fixtures = Object.fromEntries(
  fixtureNames.map((name) => {
    const bytes = fs.readFileSync(path.join(fixturesDirectory, name));
    return [name, { sha256: sha256(bytes), bytes: bytes.length }];
  }),
);
manifest.counts = {
  legacy_tools: legacyTools.tools.length,
  model_tools: modelTools.tools.length,
  help_topics: helpTopics,
};
if (options.sourceCommit !== null) {
  manifest.source_commit = options.sourceCommit;
}
if (options.capturedAt !== null) {
  manifest.captured_at = options.capturedAt;
}
fs.writeFileSync(capturePath, `${JSON.stringify(manifest, null, 2)}\n`);

console.log(
  `Captured legacy ${legacyTools.tools.length} / model ${modelTools.tools.length} tools and ` +
    `${helpTopics} help topics for source ${manifest.source_commit}.`,
);
console.log('Next: node Hub/server-node/test/mcp-metadata/generate-metadata-modules.mjs');
if (options.sourceCommit !== null) {
  console.log('Reminder: update SOURCE_COMMIT in src/mcp/metadata/index.mjs to the captured commit.');
}
