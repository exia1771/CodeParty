import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

import { renderMetadataModules } from './generate-metadata-modules.mjs';
import {
  HELP_TOPIC_IDS,
  LEGACY_TOOL_COUNT,
  MODEL_TOOL_COUNT,
  SOURCE_COMMIT,
  TOOL_HELP_VERSION,
  listToolNames,
} from '../../src/mcp/metadata/index.mjs';

const testDirectory = path.dirname(fileURLToPath(import.meta.url));
const fixtureDirectory = path.join(testDirectory, 'fixtures');
const capture = JSON.parse(fs.readFileSync(path.join(fixtureDirectory, 'capture.json'), 'utf8'));

function readFixture(name) {
  return fs.readFileSync(path.join(fixtureDirectory, name));
}

test('captured fixtures retain their recorded SHA-256 hashes and byte sizes', () => {
  for (const [name, recorded] of Object.entries(capture.fixtures)) {
    const bytes = readFixture(name);
    assert.equal(bytes.length, recorded.bytes, `${name} byte size`);
    assert.equal(createHash('sha256').update(bytes).digest('hex'), recorded.sha256, `${name} checksum`);
  }
});

test('capture manifest names the exact C# source commit and expected counts', () => {
  assert.equal(capture.source_commit, SOURCE_COMMIT);
  assert.equal(capture.counts.legacy_tools, LEGACY_TOOL_COUNT);
  assert.equal(capture.counts.model_tools, MODEL_TOOL_COUNT);
  assert.equal(capture.counts.help_topics, HELP_TOPIC_IDS.length);
  assert.equal(capture.counts.legacy_tools, 26);
  assert.equal(capture.counts.model_tools, 17);
  assert.equal(capture.counts.help_topics, 12);
  assert.equal(capture.source_paths.length, 5);
  assert.match(capture.capture_method, /ModelContextProtocol client/);
});

test('the fixture directory contains exactly the recorded C# snapshots', () => {
  const recorded = new Set([...Object.keys(capture.fixtures), 'capture.json']);
  const actual = new Set(
    fs.readdirSync(fixtureDirectory).filter((name) => name.endsWith('.json')),
  );
  assert.deepEqual(actual, recorded);
});

test('captured tool snapshots are sorted, unique, and consistent across surfaces', () => {
  const legacy = JSON.parse(readFixture('csharp-tools-legacy.json'));
  const model = JSON.parse(readFixture('csharp-tools-model.json'));

  for (const snapshot of [legacy, model]) {
    const names = snapshot.tools.map((tool) => tool.name);
    assert.deepEqual(names, [...names].sort());
    assert.equal(new Set(names).size, names.length);
    assert.equal(snapshot.tools.length, snapshot.tool_count);
    for (const tool of snapshot.tools) {
      assert.deepEqual(Object.keys(tool).sort(), ['description', 'inputSchema', 'name']);
    }
  }

  assert.deepEqual(listToolNames('legacy'), legacy.tools.map((tool) => tool.name));
  assert.deepEqual(listToolNames('model'), model.tools.map((tool) => tool.name));
});

test('captured help snapshots cover the index plus all twelve canonical topics', () => {
  for (const surface of ['legacy', 'model']) {
    const snapshot = JSON.parse(readFixture(`csharp-tool-help-${surface}.json`));
    assert.equal(snapshot.help_version, TOOL_HELP_VERSION);
    assert.equal(snapshot.topic_count, HELP_TOPIC_IDS.length);
    assert.equal(snapshot.responses[0].request, null);
    assert.equal(snapshot.responses[0].response.kind, 'index');
    assert.deepEqual(
      snapshot.responses.slice(1).map((entry) => entry.request),
      HELP_TOPIC_IDS,
    );

    for (const { request, response } of snapshot.responses) {
      assert.equal(response.help_version, TOOL_HELP_VERSION);
      assert.equal(response.found, true);
      assert.equal(response.read_only, true);
      assert.equal(response.kind, request === null ? 'index' : 'topic');
    }
  }
});

test('checked-in metadata modules are exactly reproducible from the fixtures', () => {
  const metadataDirectory = path.resolve(testDirectory, '../../src/mcp/metadata');
  const { files, sourceCommit } = renderMetadataModules();

  assert.equal(sourceCommit, SOURCE_COMMIT);
  assert.deepEqual([...files.keys()].sort(), ['tools.mjs', 'topics.mjs']);
  for (const [name, content] of files) {
    assert.equal(
      fs.readFileSync(path.join(metadataDirectory, name), 'utf8'),
      content,
      `${name} must be regenerated with generate-metadata-modules.mjs`,
    );
  }
});

test('offline C# capture template and scripts support regenerating the fixtures', () => {
  const template = fs.readFileSync(
    path.join(testDirectory, 'capture', 'CaptureMcpMetadataSnapshots.cs.txt'),
    'utf8',
  );
  const captureScript = fs.readFileSync(path.join(testDirectory, 'capture-csharp-snapshots.mjs'), 'utf8');
  const generator = fs.readFileSync(path.join(testDirectory, 'generate-metadata-modules.mjs'), 'utf8');

  assert.match(template, /HH_MCP_SNAPSHOT_DIR/);
  assert.match(template, /ListToolsAsync/);
  assert.match(template, /tool_help/);
  assert.match(template, /TempMcpMetadataDumpTests/);
  assert.match(captureScript, /TempMcpMetadataDumpTests\.cs/);
  assert.match(captureScript, /HarnessHub\.Server\.Tests\/HarnessHub\.Server\.Tests\.csproj/);
  assert.match(captureScript, /HH_MCP_SNAPSHOT_DIR/);
  assert.match(generator, /renderMetadataModules/);
  assert.doesNotThrow(() => renderMetadataModules());
});
