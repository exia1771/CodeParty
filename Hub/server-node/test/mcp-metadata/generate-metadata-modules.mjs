#!/usr/bin/env node
/**
 * Rebuild `src/mcp/metadata/tools.mjs` and `topics.mjs` from the captured C# fixtures.
 *
 * The C# `tool_help` payload does not expose alias names, so existing aliases are carried over
 * from the current `topics.mjs`. A newly added or removed canonical topic therefore fails loudly
 * instead of silently dropping aliases; update the alias table deliberately in that case.
 *
 * Usage:
 *   node Hub/server-node/test/mcp-metadata/generate-metadata-modules.mjs [--check]
 *
 * `--check` renders in memory, compares with the checked-in modules and exits non-zero on drift.
 */
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

import { HELP_TOPICS } from '../../src/mcp/metadata/topics.mjs';

const testDirectory = path.dirname(fileURLToPath(import.meta.url));
const fixturesDirectory = path.join(testDirectory, 'fixtures');
const metadataDirectory = path.resolve(testDirectory, '../../src/mcp/metadata');

function readJson(name) {
  return JSON.parse(fs.readFileSync(path.join(fixturesDirectory, name), 'utf8'));
}

function assert(condition, message) {
  if (!condition) {
    throw new Error(message);
  }
}

function renderToolsModule(tools, sourceCommit) {
  return `/**
 * Frozen Hub MCP tool metadata for the legacy \`/mcp\` surface.
 *
 * Captured from the real C# \`HarnessHub.Transports.Mcp\` \`tools/list\` response at commit
 * ${sourceCommit.slice(0, 7)} (legacy ${tools.length} tools), then checked in as \`test/mcp-metadata/fixtures/csharp-tools-legacy.json\`.
 * Names, descriptions and JSON input schemas are reproduced verbatim; do not hand-edit entries.
 * \`tool_help\` is the only Hub tool whose behavior depends on the surface.
 */
import { deepFreeze } from './freeze.mjs';

export const LEGACY_TOOLS = deepFreeze(${JSON.stringify(tools, null, 2)});
`;
}

function renderTopicsModule(topics, sourceCommit) {
  return `/**
 * Frozen \`tool_help\` catalog shared by both Hub MCP surfaces.
 *
 * Captured from the real C# \`McpToolHelpCatalog\` output at commit ${sourceCommit.slice(0, 7)} and checked in as
 * \`test/mcp-metadata/fixtures/csharp-tool-help-legacy.json\`. The canonical topics, titles,
 * summaries, tool lists, aliases, local-tool disclaimers, rules and fields are verbatim.
 *
 * Surface-specific visibility (for example the model surface hiding receiver control tools) is
 * applied by \`help.mjs\`; this file only stores the canonical legacy catalog.
 */
import { deepFreeze } from './freeze.mjs';

export const TOOL_HELP_VERSION = '1';

export const HELP_TOPICS = deepFreeze(${JSON.stringify(topics, null, 2)});
`;
}

/**
 * Render both metadata modules from the checked-in snapshots.
 *
 * @returns {{ sourceCommit: string, files: Map<string, string> }}
 */
export function renderMetadataModules() {
  const capture = JSON.parse(fs.readFileSync(path.join(fixturesDirectory, 'capture.json'), 'utf8'));
  assert(/^[0-9a-f]{40}$/.test(capture.source_commit), 'capture.json source_commit must be a full SHA-1.');

  const toolsSnapshot = readJson('csharp-tools-legacy.json');
  const helpSnapshot = readJson('csharp-tool-help-legacy.json');
  assert(toolsSnapshot.surface === 'legacy', 'tools snapshot is not the legacy surface.');
  assert(toolsSnapshot.tool_count === toolsSnapshot.tools.length, 'tools snapshot count mismatch.');

  const tools = toolsSnapshot.tools;
  const names = tools.map((tool) => tool.name);
  assert(new Set(names).size === names.length, 'tools snapshot contains duplicate names.');

  const index = helpSnapshot.responses.find((entry) => entry.request === null)?.response;
  assert(index?.kind === 'index', 'help snapshot has no index response.');
  assert(index.topics.length > 0, 'help snapshot index is empty.');

  const aliasesByTopic = new Map(HELP_TOPICS.map((entry) => [entry.topic, entry.aliases]));
  const nextTopics = index.topics.map((item) => item.topic);
  const newTopics = nextTopics.filter((topic) => !aliasesByTopic.has(topic));
  const removedTopics = [...aliasesByTopic.keys()].filter((topic) => !nextTopics.includes(topic));
  assert(
    newTopics.length === 0,
    `New help topic(s) ${newTopics.join(', ')} have no alias table; add aliases before regenerating.`,
  );
  assert(
    removedTopics.length === 0,
    `Removed help topic(s) ${removedTopics.join(', ')} still have aliases; review and delete them explicitly.`,
  );

  const topics = index.topics.map((item) => {
    const response = helpSnapshot.responses.find((entry) => entry.request === item.topic)?.response;
    assert(response?.kind === 'topic', `help snapshot is missing the '${item.topic}' topic response.`);
    assert(response.topic === item.topic, `help snapshot topic mismatch for '${item.topic}'.`);
    assert(
      JSON.stringify(response.tools) === JSON.stringify(item.tools),
      `help snapshot tools mismatch for '${item.topic}'.`,
    );
    assert(Array.isArray(response.rules) && response.rules.length > 0, `topic '${item.topic}' has no rules.`);
    assert(Array.isArray(response.fields) && response.fields.length > 0, `topic '${item.topic}' has no fields.`);

    return {
      topic: item.topic,
      title: response.title,
      summary: item.summary,
      aliases: aliasesByTopic.get(item.topic),
      tools: item.tools,
      localToolsNote: response.local_tools_note ?? null,
      rules: response.rules,
      fields: response.fields,
    };
  });

  return {
    sourceCommit: capture.source_commit,
    files: new Map([
      ['tools.mjs', renderToolsModule(tools, capture.source_commit)],
      ['topics.mjs', renderTopicsModule(topics, capture.source_commit)],
    ]),
  };
}

const invokedDirectly =
  process.argv[1] !== undefined &&
  pathToFileURL(path.resolve(process.argv[1])).href === import.meta.url;

if (invokedDirectly) {
  const arguments_ = process.argv.slice(2);
  if (arguments_.includes('--help') || arguments_.includes('-h')) {
    console.log('Usage: node Hub/server-node/test/mcp-metadata/generate-metadata-modules.mjs [--check]');
    process.exit(0);
  }
  const unknown = arguments_.filter((argument) => argument !== '--check');
  if (unknown.length > 0) {
    console.error(`Unknown argument(s): ${unknown.join(', ')}; only --check is supported.`);
    process.exitCode = 2;
  } else {
    const checkOnly = arguments_.includes('--check');
  const { files, sourceCommit } = renderMetadataModules();
  let drift = false;

  for (const [name, content] of files) {
    const target = path.join(metadataDirectory, name);
    if (checkOnly) {
      const current = fs.readFileSync(target, 'utf8');
      if (current !== content) {
        drift = true;
        console.error(`Drift: src/mcp/metadata/${name} does not match the captured C# fixtures.`);
      }
    } else {
      fs.writeFileSync(target, content);
      console.log(`Wrote src/mcp/metadata/${name} from ${sourceCommit.slice(0, 7)} snapshots.`);
    }
  }

    if (checkOnly) {
      if (drift) {
        console.error('Run without --check to regenerate, then review the metadata diff.');
        process.exitCode = 1;
      } else {
        console.log('Metadata modules match the captured C# fixtures.');
      }
    }
  }
}
