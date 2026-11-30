/**
 * Reusable Hub MCP metadata for the legacy `/mcp` and model `/mcp/model` surfaces.
 *
 * This module is data plus pure lookup helpers captured from the real C# MCP implementation at
 * commit 4d5588c. It deliberately contains no authorization, transport, routing, tool execution
 * or fallback success paths: the future Hub Node.js server must wire these descriptors to real
 * business services, exactly like the C# host does today.
 */
import { deepFreeze } from './freeze.mjs';
import { HELP_TOPIC_IDS, TOOL_HELP_VERSION, buildToolHelpIndex, resolveToolHelp } from './help.mjs';
import {
  MACHINE_CONTROL_TOOLS,
  MCP_LEGACY_PATH,
  MCP_MODEL_PATH,
  MODEL_ALLOWLIST,
  isModelSurface,
} from './surfaces.mjs';
import { LEGACY_TOOLS } from './tools.mjs';

export {
  HELP_TOPIC_IDS,
  MACHINE_CONTROL_TOOLS,
  MCP_LEGACY_PATH,
  MCP_MODEL_PATH,
  MODEL_ALLOWLIST,
  TOOL_HELP_VERSION,
  isModelSurface,
};

/** Commit whose real C# `tools/list` and `tool_help` output this metadata reproduces. */
export const SOURCE_COMMIT = '4d5588ce870114a32c95102ecbde3caa98122312';

export const LEGACY_TOOL_NAMES = deepFreeze(LEGACY_TOOLS.map((tool) => tool.name));
const LEGACY_TOOLS_BY_NAME = new Map(LEGACY_TOOLS.map((tool) => [tool.name, tool]));

if (LEGACY_TOOLS_BY_NAME.size !== LEGACY_TOOLS.length) {
  throw new Error('Legacy MCP tool metadata contains duplicate tool names.');
}

const modelAllowlist = new Set(MODEL_ALLOWLIST);
const machineControlTools = new Set(MACHINE_CONTROL_TOOLS);

for (const name of MODEL_ALLOWLIST) {
  if (!LEGACY_TOOLS_BY_NAME.has(name)) {
    throw new Error(`ModelAllowlist contains unregistered MCP tool '${name}'.`);
  }
}

for (const name of MACHINE_CONTROL_TOOLS) {
  if (!LEGACY_TOOLS_BY_NAME.has(name)) {
    throw new Error(`MachineControlTools contains unregistered MCP tool '${name}'.`);
  }
}

for (const name of LEGACY_TOOL_NAMES) {
  if (!modelAllowlist.has(name) && !machineControlTools.has(name)) {
    throw new Error(`Unclassified MCP tool '${name}' must be assigned to ModelAllowlist or MachineControlTools.`);
  }
}

const MODEL_TOOLS = deepFreeze(LEGACY_TOOLS.filter((tool) => modelAllowlist.has(tool.name)));
export const MODEL_TOOL_NAMES = deepFreeze(MODEL_TOOLS.map((tool) => tool.name));
const MODEL_TOOLS_BY_NAME = new Map(MODEL_TOOLS.map((tool) => [tool.name, tool]));

export const LEGACY_TOOL_COUNT = LEGACY_TOOL_NAMES.length;
export const MODEL_TOOL_COUNT = MODEL_TOOL_NAMES.length;

const surfaceDefinitions = Object.create(null);
surfaceDefinitions.legacy = {
  id: 'legacy',
  path: MCP_LEGACY_PATH,
  toolNames: LEGACY_TOOL_NAMES,
  tools: LEGACY_TOOLS,
};

surfaceDefinitions.model = {
  id: 'model',
  path: MCP_MODEL_PATH,
  toolNames: MODEL_TOOL_NAMES,
  tools: MODEL_TOOLS,
};

/** Frozen surface registry with a null prototype, so only `legacy` and `model` resolve. */
export const SURFACES = deepFreeze(surfaceDefinitions);

function surfaceOrThrow(surface) {
  if (typeof surface !== 'string' || (surface !== 'legacy' && surface !== 'model')) {
    const rendered = typeof surface === 'string' ? `'${surface}'` : String(surface);
    throw new RangeError(`Unknown Hub MCP surface ${rendered}; expected 'legacy' or 'model'.`);
  }
  return SURFACES[surface];
}

function toolNameOrThrow(name) {
  if (typeof name !== 'string' || name.length === 0) {
    throw new TypeError('Tool name must be a non-empty string.');
  }
  return name;
}

/** Frozen tool descriptors (`{ name, description, inputSchema }`) for one surface. */
export function listTools(surface) {
  return surfaceOrThrow(surface).tools;
}

/** Frozen tool names for one surface. */
export function listToolNames(surface) {
  return surfaceOrThrow(surface).toolNames;
}

/** One frozen tool descriptor, or `null` when the surface does not expose it. */
export function getTool(surface, name) {
  surfaceOrThrow(surface);
  const toolsByName = surface === 'model' ? MODEL_TOOLS_BY_NAME : LEGACY_TOOLS_BY_NAME;
  return toolsByName.get(toolNameOrThrow(name)) ?? null;
}

/** Frozen `tool_help` index/topic/unknown response for the given surface. */
export function getToolHelp(surface, topic = null) {
  return resolveToolHelp(topic, surfaceOrThrow(surface).toolNames);
}

/** Frozen `tool_help` index for the given surface. */
export function getToolHelpIndex(surface) {
  return buildToolHelpIndex(surfaceOrThrow(surface).toolNames);
}
