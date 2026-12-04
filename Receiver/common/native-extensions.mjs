// Read-only discovery of MCP/Skill definitions the user already configured in the native
// Harness this receiver follows. Only connection metadata is returned: literal env values,
// header values, tokens, and SKILL.md bodies are never read out or forwarded. Import is an
// explicit, user-triggered step; discovery never mutates the native configuration.
import { execFile } from 'node:child_process';
import { readFile, readdir, stat } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import { promisify } from 'node:util';
import path from 'node:path';
import { resolveFollowedHome } from './native-home.mjs';
import { normalizeExtensions } from './extensions.mjs';

const run = promisify(execFile);
const HASH = name => createHash('sha256').update(name).digest('hex').slice(0, 16);
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/;
const text = (value, max) => typeof value === 'string' && value.length > 0 && value.length <= max
  && value.isWellFormed() && !CONTROL.test(value);
const isObject = value => value && typeof value === 'object' && !Array.isArray(value);

const SECTION = {
  'codex-app-server': 'codex',
  'claude-code': 'claude',
};

function skillDirectories(home, workspace) {
  const roots = [path.join(home, 'skills')];
  for (const relative of ['.claude/skills', '.codex/skills', '.agents/skills']) {
    if (workspace) roots.push(path.join(workspace, ...relative.split('/')));
  }
  return [...new Set(roots.map(root => path.normalize(root)))];
}

async function discoverSkills(home, workspace) {
  const definitions = [];
  for (const root of skillDirectories(home, workspace)) {
    let entries;
    try { entries = await readdir(root, { withFileTypes: true }); }
    catch { continue; }
    for (const entry of entries.sort((a, b) => a.name < b.name ? -1 : a.name > b.name ? 1 : 0)) {
      if (!entry.isDirectory()) continue;
      const file = path.join(root, entry.name, 'SKILL.md');
      try {
        const info = await stat(file);
        if (!info.isFile() || info.size > 1024 * 1024) continue;
      } catch { continue; }
      definitions.push({
        extension_id: `native-skill-${HASH(path.join(root, entry.name))}`,
        kind: 'skill',
        display_name: entry.name,
        skill: { path: file },
      });
    }
  }
  return definitions;
}

/** The controllable URL/command shape, with any literal secret-bearing field dropped. */
const serverName = (name, prefix) => `native-${prefix}-mcp-${HASH(name)}`;

function httpUrl(value) {
  if (!text(value, 4096)) return null;
  let url;
  try { url = new URL(value); } catch { return null; }
  if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash) return null;
  return url.href.replace(/\/$/, '');
}

/**
 * Exported for tests: converts `codex mcp list --json` output into safe definitions.
 * A server carrying literal env/header values is skipped rather than uploaded.
 */
export function normalizeCodexMcpServers(servers) {
  const definitions = [];
  const skipped = [];
  if (!Array.isArray(servers)) return { definitions, skipped };
  for (const server of servers) {
    if (!isObject(server) || typeof server.name !== 'string' || !text(server.name, 200)) continue;
    const transport = server.transport;
    if (!isObject(transport)) { skipped.push({ kind: 'mcp', name: server.name, reason: 'missing_transport' }); continue; }
    if (transport.type === 'stdio') {
      if (isObject(transport.env) && Object.keys(transport.env).length > 0) {
        skipped.push({ kind: 'mcp', name: server.name, reason: 'literal_env_values' });
        continue;
      }
      if (!path.isAbsolute(transport.command ?? '') && !path.win32.isAbsolute(transport.command ?? '')) {
        skipped.push({ kind: 'mcp', name: server.name, reason: 'relative_command' });
        continue;
      }
      if (!Array.isArray(transport.args ?? []) || (transport.args ?? []).some(arg => typeof arg !== 'string')) {
        skipped.push({ kind: 'mcp', name: server.name, reason: 'invalid_args' });
        continue;
      }
      // env_vars only names variables to forward; the value stays in the native process.
      const env = Object.fromEntries((Array.isArray(transport.env_vars) ? transport.env_vars : [])
        .filter(name => typeof name === 'string' && /^[A-Za-z_][A-Za-z0-9_]{0,127}$/.test(name))
        .map(name => [name, name]));
      definitions.push({ extension_id: serverName(server.name, 'codex'), kind: 'mcp', display_name: server.name,
        mcp: { transport: 'stdio', command: transport.command, args: [...transport.args ?? []], env } });
    } else if (transport.type === 'streamable_http' || transport.type === 'http') {
      if (isObject(transport.http_headers) && Object.keys(transport.http_headers).length > 0) {
        skipped.push({ kind: 'mcp', name: server.name, reason: 'literal_http_headers' });
        continue;
      }
      const url = httpUrl(transport.url);
      if (!url) { skipped.push({ kind: 'mcp', name: server.name, reason: 'invalid_url' }); continue; }
      const headers = {};
      if (isObject(transport.env_http_headers)) {
        for (const [header, variable] of Object.entries(transport.env_http_headers)) {
          if (text(header, 128) && typeof variable === 'string' && /^[A-Za-z_][A-Za-z0-9_]{0,127}$/.test(variable)) headers[header] = variable;
        }
      }
      const bearer = typeof transport.bearer_token_env_var === 'string' && /^[A-Za-z_][A-Za-z0-9_]{0,127}$/.test(transport.bearer_token_env_var)
        ? transport.bearer_token_env_var : null;
      definitions.push({ extension_id: serverName(server.name, 'codex'), kind: 'mcp', display_name: server.name,
        mcp: { transport: 'http', url, headers_env: headers, ...(bearer ? { bearer_token_env: bearer } : {}) } });
    } else {
      skipped.push({ kind: 'mcp', name: server.name, reason: 'unsupported_transport' });
    }
  }
  return { definitions, skipped };
}

async function discoverCodexMcp(home, executable) {
  if (!executable) return { definitions: [], skipped: [{ kind: 'mcp', reason: 'codex_executable_not_configured' }] };
  let stdout;
  try {
    // An isolated CODEX_HOME is honored by the Codex CLI; no model or tool call is made.
    ({ stdout } = await run(executable, ['mcp', 'list', '--json'], {
      env: { ...process.env, CODEX_HOME: home }, timeout: 15_000, maxBuffer: 2 * 1024 * 1024,
    }));
  } catch (error) {
    return { definitions: [], skipped: [{ kind: 'mcp', reason: 'codex_mcp_list_failed', code: error?.code ?? 'UNKNOWN' }] };
  }
  let servers;
  try { servers = JSON.parse(stdout); }
  catch { return { definitions: [], skipped: [{ kind: 'mcp', reason: 'codex_mcp_list_invalid_json' }] }; }
  return normalizeCodexMcpServers(servers);
}

async function discoverClaudeMcp(home) {
  let config;
  try { config = JSON.parse(await readFile(path.join(home, '.claude.json'), 'utf8')); }
  catch { return { definitions: [], skipped: [] }; }
  if (!isObject(config?.mcpServers)) return { definitions: [], skipped: [] };
  const definitions = [];
  const skipped = [];
  for (const name of Object.keys(config.mcpServers).sort()) {
    const server = config.mcpServers[name];
    if (!isObject(server)) continue;
    if ((isObject(server.env) && Object.keys(server.env).length > 0)
      || (isObject(server.headers) && Object.keys(server.headers).length > 0)) {
      skipped.push({ kind: 'mcp', name, reason: 'literal_env_or_headers' });
      continue;
    }
    const extension_id = `native-claude-mcp-${HASH(name)}`;
    if (server.type === 'http' || server.type === 'sse' || (typeof server.url === 'string' && !server.command)) {
      const url = httpUrl(server.url);
      if (!url) { skipped.push({ kind: 'mcp', name, reason: 'invalid_url' }); continue; }
      definitions.push({ extension_id, kind: 'mcp', display_name: name,
        mcp: { transport: 'http', url, headers_env: {} } });
    } else if (typeof server.command === 'string' && server.command.length > 0) {
      if (!path.isAbsolute(server.command) && !path.win32.isAbsolute(server.command)) {
        skipped.push({ kind: 'mcp', name, reason: 'relative_command' }); continue;
      }
      if (!Array.isArray(server.args ?? []) || (server.args ?? []).some(arg => typeof arg !== 'string')) {
        skipped.push({ kind: 'mcp', name, reason: 'invalid_args' }); continue;
      }
      definitions.push({ extension_id, kind: 'mcp', display_name: name,
        mcp: { transport: 'stdio', command: server.command, args: [...server.args ?? []], env: {} } });
    } else {
      skipped.push({ kind: 'mcp', name, reason: 'unsupported_transport' });
    }
  }
  return { definitions, skipped };
}

/**
 * Candidates from the native Harness this receiver is configured for (never another harness).
 * @returns {{definitions: object[], skipped: object[], source: string|null}}
 */
export async function discoverNativeExtensions({ config, workspace = null, executable = null }) {
  const kind = config?.harness?.kind;
  const section = SECTION[kind] ?? (config?.claude ? 'claude' : config?.codex ? 'codex' : null);
  if (!section) return { definitions: [], skipped: [{ kind: 'harness', reason: `unsupported_harness:${kind ?? 'unknown'}` }], source: null };
  let home = null;
  try { home = await resolveFollowedHome(config, section); }
  catch { return { definitions: [], skipped: [{ kind: 'profile', reason: 'invalid_followed_home' }], source: null }; }
  if (!home) return { definitions: [], skipped: [{ kind: 'profile', reason: 'followed_home_not_configured' }], source: null };

  const definitions = await discoverSkills(home, workspace);
  const mcp = section === 'codex'
    ? await discoverCodexMcp(home, executable ?? config?.codex?.executable ?? 'codex')
    : await discoverClaudeMcp(home);
  const seen = new Set();
  const unique = [...definitions, ...mcp.definitions].filter(item => {
    const key = item.kind === 'skill' ? `skill:${item.skill.path}` : `${item.kind}:${item.extension_id}`;
    if (seen.has(key)) return false;
    seen.add(key);
    return true;
  });
  return { definitions: unique, skipped: mcp.skipped, source: section };
}

// definition_version must participate: it is the content digest that tells an edited Skill
// from an unchanged one. Every imported candidate was loaded, so it always has one.
const comparable = item => JSON.stringify(normalizeExtensions([item])[0]);

/**
 * Explicit import/refresh, not append-only: selected discovered definitions are added or replaced
 * when their content changed, and opt-in `removeMissing` drops previously imported native entries
 * whose source disappeared. Hand-written entries are never overwritten or removed.
 */
export function reconcileNativeExtensions(current, discovered, { ids = [], removeMissing = false } = {}) {
  const wanted = new Set(ids);
  const byId = new Map(current.map(item => [item.extension_id, item]));
  const found = new Map(discovered.map(item => [item.extension_id, item]));
  const result = { added: [], updated: [], removed: [], unchanged: [], conflicts: [] };
  const next = current.map(item => ({ ...item }));
  const replace = (id, item) => {
    const index = next.findIndex(entry => entry.extension_id === id);
    if (index >= 0) next[index] = item;
  };
  for (const candidate of discovered) {
    if (!wanted.has(candidate.extension_id)) continue;
    const existing = byId.get(candidate.extension_id);
    if (!existing) { next.push(candidate); result.added.push(candidate.extension_id); continue; }
    if (!existing.extension_id.startsWith('native-')) {
      result.conflicts.push({ extension_id: candidate.extension_id, reason: 'id_owned_by_user' });
      continue;
    }
    if (comparable(existing) === comparable(candidate)) { result.unchanged.push(candidate.extension_id); continue; }
    replace(candidate.extension_id, candidate);
    result.updated.push(candidate.extension_id);
  }
  if (removeMissing) {
    for (const entry of current) {
      if (!entry.extension_id.startsWith('native-') || found.has(entry.extension_id)) continue;
      const index = next.findIndex(item => item.extension_id === entry.extension_id);
      if (index >= 0) { next.splice(index, 1); result.removed.push(entry.extension_id); }
    }
  }
  return { definitions: next, result };
}
