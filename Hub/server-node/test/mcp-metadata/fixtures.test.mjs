import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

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
