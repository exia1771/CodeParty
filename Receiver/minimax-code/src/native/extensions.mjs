// Extension & MCP formatting helpers for MiniMax Code ACP sessions.
import path from 'node:path';
import { pathToFileURL } from 'node:url';

function toNameValuePairs(record) {
  if (!record || typeof record !== 'object' || Array.isArray(record)) return [];
  return Object.entries(record)
    .filter(([, value]) => value !== undefined && value !== null)
    .map(([name, value]) => ({ name, value: String(value) }));
}

export function extensionsSupported() {
  return false;
}

/** Formats an HTTP MCP entry for mcode's strict Zod header schema ([{ name, value }]). */
export function formatHttpMcpServer({ name, url, headers = {} }) {
  return {
    type: 'http',
    name,
    url,
    headers: Array.isArray(headers) ? headers : toNameValuePairs(headers),
  };
}

/** Formats a stdio MCP entry for mcode's Zod B$ schema (no type field, env array). */
export function formatStdioMcpServer({ name, command, args = [], env = {} }) {
  return {
    name,
    command,
    args: Array.isArray(args) ? args.map(String) : [],
    env: Array.isArray(env) ? env : toNameValuePairs(env),
  };
}

/** Converts normalized extension definitions (if explicitly supplied) into mcode mcpServers. */
export function formatConfiguredExtensionServers(definitions = []) {
  const servers = [];
  for (const def of definitions) {
    if (!def || def.kind !== 'mcp' || !def.id) continue;
    const name = `ext_${String(def.id).replace(/[^A-Za-z0-9_-]/g, '_').slice(0, 40)}`;
    if (def.transport === 'http' && def.url) {
      servers.push(formatHttpMcpServer({ name, url: def.url, headers: def.headers }));
    } else if (def.transport === 'stdio' && def.command) {
      servers.push(formatStdioMcpServer({ name, command: def.command, args: def.args ?? [], env: def.env }));
    }
  }
  return servers;
}

export function workspaceUri(cwd) {
  return cwd ? pathToFileURL(path.resolve(cwd)).href : null;
}
