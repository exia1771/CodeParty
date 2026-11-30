import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

import * as metadataModule from '../../src/mcp/metadata/index.mjs';
import { resolveToolHelp } from '../../src/mcp/metadata/help.mjs';
import {
  HELP_TOPIC_IDS,
  TOOL_HELP_VERSION,
  getTool,
  getToolHelp,
  getToolHelpIndex,
} from '../../src/mcp/metadata/index.mjs';

const testDirectory = path.dirname(fileURLToPath(import.meta.url));

function fixture(name) {
  return JSON.parse(fs.readFileSync(path.join(testDirectory, 'fixtures', name), 'utf8'));
}

const EXPECTED_TOPICS = [
  'messages_send',
  'attachments',
  'cards',
  'web',
  'browser',
  'decision',
  'friends_clone',
  'branch_context',
  'plan',
  'memory',
  'extensions',
  'runtime',
];

const ALIASES = {
  messages_send: ['messages', 'mentions', 'send', 'team_list_members'],
  attachments: ['attachment', 'messages_get', 'attachments_get', 'attachments_send', 'attachments_cache'],
  cards: [
    'interactions',
    'interaction',
    'card',
    'interactions_create',
    'interactions_list',
    'interactions_get',
    'interactions_withdraw',
    'interactions_report_delivery',
  ],
  web: ['web_draft', 'web_artifact', 'hhweb', 'html', 'web_draft_open', 'web_draft_close', 'web_artifact_publish', 'web_artifact_receive'],
  browser: [
    'browser_use',
    'preview',
    'browser_open',
    'browser_snapshot',
    'browser_click',
    'browser_fill',
    'browser_scroll',
    'browser_reload',
    'browser_close',
  ],
  decision: ['decisions', 'route', 'evaluate', 'decision_evaluate', 'decision_route'],
  friends_clone: ['clone', 'friend_clone', 'friends_clone_preview'],
  branch_context: ['branches', 'branch', 'context', 'messages_branch_context', 'participation_context', 'projects_list'],
  plan: ['session_tasks', 'session_tasks_set', 'task', 'tasks', 'todo'],
  memory: ['memories', 'notes', 'memory_save', 'memory_list', 'memory_search', 'memory_read', 'memory_delete'],
  extensions: ['extension', 'extension_activate', 'mcp', 'skill', 'skills'],
  runtime: [
    'telemetry',
    'inbox',
    'runs',
    'spans',
    'heartbeat',
    'participation_receipt',
    'inbox_read',
    'inbox_ack',
    'runs_started',
    'runs_finish',
    'spans_create',
    'telemetry_report',
    'connections_heartbeat',
  ],
};

const LOCAL_TOPICS = ['messages_send', 'attachments', 'web', 'browser', 'plan', 'memory', 'extensions'];

test('legacy tool_help index and every canonical topic reproduce the captured C# payload', () => {
  const captured = fixture('csharp-tool-help-legacy.json');
  assert.equal(captured.help_version, TOOL_HELP_VERSION);
  assert.equal(captured.responses.length, 13);

  for (const { request, response } of captured.responses) {
    assert.deepEqual(getToolHelp('legacy', request), response, `legacy tool_help(${request}) drift`);
  }
});

test('model tool_help index and every canonical topic reproduce the captured C# payload', () => {
  const captured = fixture('csharp-tool-help-model.json');
  assert.equal(captured.help_version, TOOL_HELP_VERSION);
  assert.equal(captured.responses.length, 13);

  for (const { request, response } of captured.responses) {
    assert.deepEqual(getToolHelp('model', request), response, `model tool_help(${request}) drift`);
  }
});

test('the index lists the twelve canonical topics in contract order', () => {
  assert.deepEqual(HELP_TOPIC_IDS, EXPECTED_TOPICS);

  for (const surface of ['legacy', 'model']) {
    const index = getToolHelpIndex(surface);
    assert.equal(index.kind, 'index');
    assert.equal(index.found, true);
    assert.equal(index.read_only, true);
    assert.equal(index.help_version, TOOL_HELP_VERSION);
    assert.deepEqual(index.topics.map((item) => item.topic), EXPECTED_TOPICS);
    assert.match(index.note, /Static read-only guidance/);
  }
});

test('omitted, blank, and index aliases all return the same versioned index', () => {
  for (const surface of ['legacy', 'model']) {
    const index = getToolHelpIndex(surface);
    for (const topic of [undefined, null, '', '   ', '\t\n', 'index', 'list', 'topics', 'help', 'tool_help', 'TOOL_HELP']) {
      assert.deepEqual(getToolHelp(surface, topic), index, `${surface} tool_help(${JSON.stringify(topic)})`);
    }
  }
});

test('canonical topics win over aliases and aliases report the normalized matched_alias', () => {
  for (const topic of EXPECTED_TOPICS) {
    const canonical = getToolHelp('legacy', topic);
    assert.equal(canonical.topic, topic);
    assert.equal(Object.hasOwn(canonical, 'matched_alias'), false);

    for (const alias of ALIASES[topic]) {
      const aliased = getToolHelp('legacy', alias);
      assert.equal(aliased.topic, topic);
      assert.equal(aliased.matched_alias, alias);
      const { matched_alias: _ignored, ...withoutAlias } = aliased;
      assert.deepEqual(withoutAlias, canonical, `alias ${alias}`);
    }
  }

  // Case is normalized before matching, so a canonical name in different casing is not an alias.
  const uppercase = getToolHelp('legacy', 'Messages_Send');
  assert.equal(uppercase.topic, 'messages_send');
  assert.equal(Object.hasOwn(uppercase, 'matched_alias'), false);
});

test('model surface hides only receiver control tools in cards and runtime help', () => {
  const modelCards = getToolHelp('model', 'cards');
  assert.deepEqual(modelCards.tools, [
    'interactions_create',
    'interactions_list',
    'interactions_get',
    'interactions_withdraw',
  ]);
  assert.equal(modelCards.fields.some((line) => line.startsWith('interactions_report_delivery:')), false);
  assert.ok(
    modelCards.rules.some((rule) => rule.includes('interactions_report_delivery') && /not callable/i.test(rule)),
  );

  const modelRuntime = getToolHelp('model', 'runtime');
  assert.deepEqual(modelRuntime.tools, []);
  assert.ok(modelRuntime.rules.some((rule) => /not callable/i.test(rule)));
  assert.ok(modelRuntime.fields.every((line) => !line.includes('inbox_read:')));

  const modelIndex = getToolHelpIndex('model');
  const cards = modelIndex.topics.find((item) => item.topic === 'cards');
  const runtime = modelIndex.topics.find((item) => item.topic === 'runtime');
  assert.deepEqual(cards.tools, modelCards.tools);
  assert.match(cards.summary, /not callable here: interactions_report_delivery/);
  assert.deepEqual(runtime.tools, []);
  assert.match(runtime.summary, /^Compatibility control \/ receiver-internal flow operations/);

  const legacyRuntime = getToolHelp('legacy', 'runtime');
  assert.equal(legacyRuntime.tools.length, 8);
  assert.ok(legacyRuntime.tools.includes('connections_heartbeat'));
  assert.equal(getToolHelp('legacy', 'cards').tools.length, 5);
});

test('topics that only reference callable or local tools are identical across surfaces', () => {
  for (const topic of [
    'messages_send',
    'attachments',
    'web',
    'browser',
    'decision',
    'friends_clone',
    'branch_context',
    'plan',
    'memory',
    'extensions',
  ]) {
    assert.deepEqual(getToolHelp('model', topic), getToolHelp('legacy', topic), topic);
  }
});

test('local-tool topics keep their binding and capability disclaimers on both surfaces', () => {
  for (const topic of LOCAL_TOPICS) {
    for (const surface of ['legacy', 'model']) {
      const response = getToolHelp(surface, topic);
      assert.equal(typeof response.local_tools_note, 'string');
      assert.ok(response.local_tools_note.length > 0);
      assert.match(response.local_tools_note, /(Receiver-local|host harness|availability|negotiated|local MCP)/i);
    }
  }

  assert.match(getToolHelp('legacy', 'attachments').local_tools_note, /Receiver-local tools/);
  assert.match(getToolHelp('legacy', 'extensions').local_tools_note, /Receiver-local control tool/);
});

test('unknown topics return the fixed contract response without echoing untrusted input', () => {
  for (const topic of ['does_not_exist', 'x'.repeat(129), '<script>alert(1)</script>', 'messages:send']) {
    const response = getToolHelp('legacy', topic);
    assert.equal(response.kind, 'unknown');
    assert.equal(response.found, false);
    assert.equal(response.read_only, true);
    assert.equal(response.help_version, TOOL_HELP_VERSION);
    assert.deepEqual(response.available_topics, EXPECTED_TOPICS);
    assert.match(response.message, /Unknown help topic or tool name/);
    assert.equal(JSON.stringify(response).includes(topic), false);
  }

  assert.equal(getToolHelp('legacy', 'x'.repeat(128)).kind, 'unknown');
});

test('tool_help schema is identical on both surfaces and exposes no surface switch', () => {
  const legacy = getTool('legacy', 'tool_help');
  const model = getTool('model', 'tool_help');
  assert.deepEqual(model, legacy);
  assert.deepEqual(Object.keys(legacy.inputSchema.properties), ['topic']);
  assert.equal(legacy.inputSchema.properties.topic.type.includes('null'), true);
  assert.equal(legacy.inputSchema.properties.topic.default, null);
});

test('help responses are deeply frozen read-only data', () => {
  const index = getToolHelpIndex('legacy');
  const topic = getToolHelp('legacy', 'messages_send');
  const unknown = getToolHelp('legacy', 'nope');

  for (const value of [index, index.topics, index.topics[0], index.topics[0].tools, topic, topic.rules, unknown]) {
    assert.ok(Object.isFrozen(value));
  }

  assert.throws(() => {
    topic.rules.push('mutated');
  }, TypeError);
  assert.throws(() => {
    index.topics[0].tools[0] = 'mutated';
  }, TypeError);
  assert.throws(() => {
    topic.tools = [];
  }, TypeError);
});

test('resolveToolHelp is imported from help.mjs and stays a low-level entry point', () => {
  assert.equal(Object.hasOwn(metadataModule, 'resolveToolHelp'), false);
  assert.equal(typeof resolveToolHelp, 'function');
  assert.equal(resolveToolHelp('index', ['projects_list']).kind, 'index');
  assert.equal(resolveToolHelp('cards', ['interactions_create']).tools.length, 1);
  assert.throws(() => resolveToolHelp('index', 42), TypeError);
});
