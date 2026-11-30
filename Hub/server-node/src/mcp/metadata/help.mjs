/**
 * Static `tool_help` catalog resolution mirrored from
 * `HarnessHubMcpTools.Help.cs` / `McpToolHelpCatalog` at commit 4d5588c.
 *
 * The catalog itself is data (`topics.mjs`). This module only applies the read-only lookup,
 * alias and per-surface visibility rules; it never calls a tool or touches user data.
 */
import { deepFreeze } from './freeze.mjs';
import { HELP_TOPICS, TOOL_HELP_VERSION } from './topics.mjs';

const MAX_TOPIC_LENGTH = 128;

const INDEX_ALIASES = new Set(['index', 'list', 'topics', 'help', 'tool_help']);

/** Tools that belong to the bound local Receiver MCP server rather than Hub. */
const LOCAL_TOOLS = new Set([
  'attachments_send',
  'attachments_cache',
  'web_draft_open',
  'web_draft_close',
  'web_artifact_publish',
  'web_artifact_receive',
  'browser_open',
  'browser_snapshot',
  'browser_click',
  'browser_fill',
  'browser_scroll',
  'browser_reload',
  'browser_close',
  'memory_save',
  'memory_list',
  'memory_search',
  'memory_read',
  'memory_delete',
  'extension_activate',
]);

const INDEX_NOTE =
  'Static read-only guidance. Call the real Hub or bound local tool directly after reading; ' +
  'local tools require active binding and negotiated capability.';

const UNKNOWN_MESSAGE =
  'Unknown help topic or tool name. Choose one of available_topics or pass an existing Hub/local tool name.';

export const HELP_TOPIC_IDS = deepFreeze(HELP_TOPICS.map((entry) => entry.topic));
export const LOCAL_TOOL_NAMES = deepFreeze([...LOCAL_TOOLS]);
export { MAX_TOPIC_LENGTH, TOOL_HELP_VERSION };

const LOOKUP = new Map();
for (const entry of HELP_TOPICS) {
  LOOKUP.set(entry.topic, entry);
  for (const alias of entry.aliases) {
    LOOKUP.set(alias, entry);
  }
}

function normalizeAvailableTools(availableTools) {
  if (availableTools == null) {
    return null;
  }

  if (availableTools instanceof Set) {
    return availableTools;
  }

  if (typeof availableTools[Symbol.iterator] === 'function') {
    return new Set(availableTools);
  }

  throw new TypeError('availableTools must be null, a Set, or an iterable of tool names.');
}

function isCallable(toolName, availableTools) {
  return LOCAL_TOOLS.has(toolName) || availableTools === null || availableTools.has(toolName);
}

function visibleTools(entry, availableTools) {
  return entry.tools.filter((toolName) => isCallable(toolName, availableTools));
}

function hiddenHubTools(entry, availableTools) {
  return entry.tools.filter((toolName) => !LOCAL_TOOLS.has(toolName) && !isCallable(toolName, availableTools));
}

function buildIndexItem(entry, availableTools) {
  const tools = visibleTools(entry, availableTools);
  const hidden = hiddenHubTools(entry, availableTools);
  if (hidden.length === 0) {
    return { topic: entry.topic, summary: entry.summary, tools };
  }

  const summary =
    tools.length === 0
      ? `Compatibility control / receiver-internal flow operations (${hidden.join(', ')}); ` +
        'not callable MCP tools on this model endpoint.'
      : `${entry.summary} (Compatibility/receiver-internal controls not callable here: ${hidden.join(', ')}.)`;

  return { topic: entry.topic, summary, tools };
}

function buildTopicResponse(entry, matchedAlias, tools, rules, fields) {
  const response = {
    help_version: TOOL_HELP_VERSION,
    kind: 'topic',
    found: true,
    read_only: true,
    topic: entry.topic,
  };

  if (matchedAlias !== null) {
    response.matched_alias = matchedAlias;
  }

  response.title = entry.title;
  response.tools = tools;
  if (entry.localToolsNote !== null) {
    response.local_tools_note = entry.localToolsNote;
  }
  response.rules = rules;
  response.fields = fields;
  return response;
}

function fieldDocumentsOnlyHiddenTools(fieldLine, hiddenTools) {
  const colon = fieldLine.indexOf(':');
  if (colon <= 0) {
    return false;
  }

  const names = fieldLine
    .slice(0, colon)
    .split('/')
    .map((name) => name.trim())
    .filter((name) => name.length > 0);

  return names.length > 0 && names.every((name) => hiddenTools.has(name));
}

function unknownResponse() {
  return deepFreeze({
    help_version: TOOL_HELP_VERSION,
    kind: 'unknown',
    found: false,
    read_only: true,
    message: UNKNOWN_MESSAGE,
    available_topics: [...HELP_TOPIC_IDS],
  });
}

/** Build the versioned topic index for a surface's callable tool set. */
export function buildToolHelpIndex(availableTools = null) {
  const tools = normalizeAvailableTools(availableTools);
  return deepFreeze({
    help_version: TOOL_HELP_VERSION,
    kind: 'index',
    found: true,
    read_only: true,
    note: INDEX_NOTE,
    topics: HELP_TOPICS.map((entry) => buildIndexItem(entry, tools)),
  });
}

/**
 * Resolve one `tool_help` request exactly like the C# catalog.
 *
 * @param {string | null | undefined} rawTopic omitted/blank/`index` aliases return the index.
 * @param {Iterable<string> | null} [availableTools] callable Hub tools on the active surface;
 *   `null` means no filtering (legacy behavior). Local Receiver tools stay callable regardless.
 */
export function resolveToolHelp(rawTopic = null, availableTools = null) {
  const tools = normalizeAvailableTools(availableTools);

  if (rawTopic == null) {
    return buildToolHelpIndex(tools);
  }

  if (typeof rawTopic !== 'string') {
    return unknownResponse();
  }

  const trimmed = rawTopic.trim();
  if (trimmed.length === 0) {
    return buildToolHelpIndex(tools);
  }

  if (trimmed.length > MAX_TOPIC_LENGTH) {
    return unknownResponse();
  }

  const normalized = trimmed.toLowerCase();
  if (INDEX_ALIASES.has(normalized)) {
    return buildToolHelpIndex(tools);
  }

  const entry = LOOKUP.get(normalized);
  if (entry === undefined) {
    return unknownResponse();
  }

  const matchedAlias = normalized === entry.topic ? null : normalized;
  const visible = visibleTools(entry, tools);
  const hidden = hiddenHubTools(entry, tools);

  if (hidden.length === 0) {
    return deepFreeze(buildTopicResponse(entry, matchedAlias, visible, entry.rules, entry.fields));
  }

  const hiddenSet = new Set(hidden);
  if (visible.length === 0) {
    return deepFreeze(
      buildTopicResponse(
        entry,
        matchedAlias,
        [],
        [
          `Compatibility control capabilities and receiver-internal flow operations (${hidden.join(', ')}) ` +
            'are not callable MCP tools on this model endpoint.',
          'Never reply in chat to receipts, heartbeats, or delivery status events.',
        ],
        [
          'Not callable as MCP tools on this model endpoint (compatibility/receiver-internal controls): ' +
            `${hidden.join(', ')}.`,
        ],
      ),
    );
  }

  const rules = [
    ...entry.rules,
    'Not callable on this MCP endpoint (compatibility control capability / receiver-internal flow: ' +
      `${hidden.join(', ')}).`,
  ];
  let fields = entry.fields.filter((line) => !fieldDocumentsOnlyHiddenTools(line, hiddenSet));
  if (fields.length === 0) {
    fields = [`Callable tools on this endpoint: ${visible.join(', ')}.`];
  }

  return deepFreeze(buildTopicResponse(entry, matchedAlias, visible, rules, fields));
}
