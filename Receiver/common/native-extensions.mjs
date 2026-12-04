// Read-only discovery of MCP/Skill definitions the user already configured in the native
// Harness this receiver runs (the followed home when native_follow is active, otherwise the
// dedicated home). Only connection metadata leaves discovery: literal env values, header
// values, tokens, and SKILL.md bodies are never read out or forwarded.
import { execFile } from 'node:child_process';
import { readFile, readdir, stat } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import { statSync } from 'node:fs';
import { promisify } from 'node:util';
import path from 'node:path';
import { followOf } from './native-harness.mjs';
import { resolveFollowedHome } from './native-home.mjs';
import { loadExtensionDefinitions, normalizeExtensions } from './extensions.mjs';

const run = promisify(execFile);
const HASH = name => createHash('sha256').update(name).digest('hex').slice(0, 16);
const ORIGIN = home => createHash('sha256').update(`harnesshub:native-origin:v1:${home}`).digest('hex').slice(0, 16);
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/;
const text = (value, max) => typeof value === 'string' && value.length > 0 && value.length <= max
  && value.isWellFormed() && !CONTROL.test(value);
const isObject = value => value && typeof value === 'object' && !Array.isArray(value);

// Antigravity only reads a global ~/.gemini/antigravity/config/mcp_config.json and injects
// per-session servers via ACP; DSH declares MCP servers per ACP session and has no standalone
// user catalog. Both therefore report unsupported_harness instead of guessing a file.
const SECTION = { 'codex-app-server': 'codex', 'claude-code': 'claude' };
const PROJECT_SKILL_DIR = { codex: '.codex/skills', claude: '.claude/skills' };

function skillDirectories(section, home, workspace) {
  const roots = [path.join(home, 'skills')];
  if (workspace && PROJECT_SKILL_DIR[section]) roots.push(path.join(workspace, ...PROJECT_SKILL_DIR[section].split('/')));
  return [...new Set(roots.map(root => path.normalize(root)))];
}

async function discoverSkills(section, home, workspace) {
  const definitions = [];
  const skipped = [];
  let complete = true;
  for (const root of skillDirectories(section, home, workspace)) {
    let entries;
    try { entries = await readdir(root, { withFileTypes: true }); }
    catch (error) {
      // A missing root is a normal empty catalog; an unreadable one makes the scan incomplete.
      if (error?.code !== 'ENOENT') complete = false;
      continue;
    }
    for (const entry of entries.sort((a, b) => a.name < b.name ? -1 : a.name > b.name ? 1 : 0)) {
      if (!entry.isDirectory()) continue;
      const file = path.join(root, entry.name, 'SKILL.md');
      try {
        const info = await stat(file);
        if (!info.isFile() || info.size > 1024 * 1024) continue;
      } catch (error) {
        if (error?.code !== 'ENOENT') complete = false;
        continue;
      }
      let head;
      try { head = (await readFile(file, 'utf8')).slice(0, 8192); }
      catch (error) { if (error?.code !== 'ENOENT') complete = false; continue; }
      // Codex reports a Skill without YAML frontmatter as a skills/list error, which freezes
      // native extension verification. Skip it at discovery rather than importing a broken entry.
      const frontmatter = /^---\r?\n([\s\S]*?)\r?\n---/.exec(head);
      if (!frontmatter || !/^\s*name\s*:\s*\S/m.test(frontmatter[1])
        || !/^\s*description\s*:\s*\S/m.test(frontmatter[1])) {
        skipped.push({ kind: 'skill', name: entry.name,
          extension_id: `native-skill-${HASH(path.join(root, entry.name))}`, reason: 'missing_skill_frontmatter' });
        continue;
      }
      definitions.push({
        extension_id: `native-skill-${HASH(path.join(root, entry.name))}`,
        kind: 'skill',
        display_name: entry.name,
        skill: { path: file },
      });
    }
  }
  return { definitions, skipped, complete };
}

const serverName = (name, prefix) => `native-${prefix}-mcp-${HASH(name)}`;

function httpUrl(value) {
  if (!text(value, 4096)) return null;
  let url;
  try { url = new URL(value); } catch { return null; }
  if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash) return null;
  return url.href.replace(/\/$/, '');
}

/** Resolves bare runtime commands (node/npx/npm) to an executable this receiver already has. */
export function resolveRuntimeCommand(command, env = process.env) {
  if (!text(command, 4096)) return null;
  if (path.isAbsolute(command) || path.win32.isAbsolute(command)) return command;
  const base = path.basename(command.replaceAll('\\', '/')).replace(/\.(cmd|exe|bat)$/i, '');
  if (base === 'node') return process.execPath;
  if (!['npx', 'npm'].includes(base)) return null;
  const names = process.platform === 'win32' ? [`${base}.cmd`, `${base}.exe`, base] : [base];
  for (const directory of path.dirname(process.execPath).split(path.delimiter)) {
    for (const name of names) {
      const candidate = path.join(directory, name);
      try { if (statSync(candidate).isFile()) return candidate; } catch { /* try next */ }
    }
  }
  return null;
}

/**
 * Exported for tests: converts `codex mcp list --json` output into safe definitions.
 * A server carrying literal env/header values is skipped rather than uploaded. Skipped
 * entries keep their derived id so a later remove pass cannot treat them as deleted.
 */
export function normalizeCodexMcpServers(servers, { env = process.env } = {}) {
  const definitions = [];
  const skipped = [];
  if (!Array.isArray(servers)) return { definitions, skipped };
  for (const server of servers) {
    if (!isObject(server) || typeof server.name !== 'string' || !text(server.name, 200)) continue;
    const extensionId = serverName(server.name, 'codex');
    const transport = server.transport;
    if (!isObject(transport)) { skipped.push({ kind: 'mcp', name: server.name, extension_id: extensionId, reason: 'missing_transport' }); continue; }
    if (transport.type === 'stdio') {
      if (isObject(transport.env) && Object.keys(transport.env).length > 0) {
        skipped.push({ kind: 'mcp', name: server.name, extension_id: extensionId, reason: 'literal_env_values' });
        continue;
      }
      const command = resolveRuntimeCommand(transport.command, env);
      if (!command) {
        skipped.push({ kind: 'mcp', name: server.name, extension_id: extensionId, reason: 'unresolved_command' });
        continue;
      }
      if (!Array.isArray(transport.args ?? []) || (transport.args ?? []).some(arg => typeof arg !== 'string')) {
        skipped.push({ kind: 'mcp', name: server.name, extension_id: extensionId, reason: 'invalid_args' });
        continue;
      }
      // env_vars only names variables to forward; the value stays in the native process.
      const forwarded = Object.fromEntries((Array.isArray(transport.env_vars) ? transport.env_vars : [])
        .filter(name => typeof name === 'string' && /^[A-Za-z_][A-Za-z0-9_]{0,127}$/.test(name))
        .map(name => [name, name]));
      definitions.push({ extension_id: extensionId, kind: 'mcp', display_name: server.name,
        mcp: { transport: 'stdio', command, args: [...transport.args ?? []], env: forwarded } });
    } else if (transport.type === 'streamable_http' || transport.type === 'http') {
      if (isObject(transport.http_headers) && Object.keys(transport.http_headers).length > 0) {
        skipped.push({ kind: 'mcp', name: server.name, extension_id: extensionId, reason: 'literal_http_headers' });
        continue;
      }
      const url = httpUrl(transport.url);
      if (!url) { skipped.push({ kind: 'mcp', name: server.name, extension_id: extensionId, reason: 'invalid_url' }); continue; }
      const headers = {};
      if (isObject(transport.env_http_headers)) {
        for (const [header, variable] of Object.entries(transport.env_http_headers)) {
          if (text(header, 128) && typeof variable === 'string' && /^[A-Za-z_][A-Za-z0-9_]{0,127}$/.test(variable)) headers[header] = variable;
        }
      }
      const bearer = typeof transport.bearer_token_env_var === 'string' && /^[A-Za-z_][A-Za-z0-9_]{0,127}$/.test(transport.bearer_token_env_var)
        ? transport.bearer_token_env_var : null;
      definitions.push({ extension_id: extensionId, kind: 'mcp', display_name: server.name,
        mcp: { transport: 'http', url, headers_env: headers, ...(bearer ? { bearer_token_env: bearer } : {}) } });
    } else {
      skipped.push({ kind: 'mcp', name: server.name, extension_id: extensionId, reason: 'unsupported_transport' });
    }
  }
  return { definitions, skipped };
}

async function discoverCodexMcp(home, executable, runList) {
  if (!executable) return { definitions: [], skipped: [{ kind: 'mcp', reason: 'codex_executable_not_configured' }], complete: false };
  let stdout;
  try {
    // An isolated CODEX_HOME is honored by the Codex CLI; no model or tool call is made.
    ({ stdout } = await runList(executable, ['mcp', 'list', '--json'], {
      env: { ...process.env, CODEX_HOME: home }, timeout: 15_000, maxBuffer: 2 * 1024 * 1024,
    }));
  } catch (error) {
    return { definitions: [], skipped: [{ kind: 'mcp', reason: 'codex_mcp_list_failed', code: error?.code ?? 'UNKNOWN' }], complete: false };
  }
  let servers;
  try { servers = JSON.parse(stdout); }
  catch { return { definitions: [], skipped: [{ kind: 'mcp', reason: 'codex_mcp_list_invalid_json' }], complete: false }; }
  return { ...normalizeCodexMcpServers(servers), complete: true };
}

async function discoverClaudeMcp(home) {
  let config;
  try { config = JSON.parse(await readFile(path.join(home, '.claude.json'), 'utf8')); }
  catch (error) {
    // No user file is a normal empty catalog; an unreadable/corrupt one is an incomplete scan.
    if (error?.code === 'ENOENT') return { definitions: [], skipped: [], complete: true };
    return { definitions: [], skipped: [{ kind: 'mcp', reason: 'claude_config_unreadable' }], complete: false };
  }
  if (!isObject(config?.mcpServers)) return { definitions: [], skipped: [], complete: true };
  const definitions = [];
  const skipped = [];
  for (const name of Object.keys(config.mcpServers).sort()) {
    const server = config.mcpServers[name];
    if (!isObject(server)) continue;
    const extension_id = `native-claude-mcp-${HASH(name)}`;
    if ((isObject(server.env) && Object.keys(server.env).length > 0)
      || (isObject(server.headers) && Object.keys(server.headers).length > 0)) {
      skipped.push({ kind: 'mcp', name, extension_id, reason: 'literal_env_or_headers' });
      continue;
    }
    if (server.type === 'http' || server.type === 'sse' || (typeof server.url === 'string' && !server.command)) {
      const url = httpUrl(server.url);
      if (!url) { skipped.push({ kind: 'mcp', name, extension_id, reason: 'invalid_url' }); continue; }
      definitions.push({ extension_id, kind: 'mcp', display_name: name,
        mcp: { transport: 'http', url, headers_env: {} } });
    } else if (typeof server.command === 'string' && server.command.length > 0) {
      const command = resolveRuntimeCommand(server.command);
      if (!command) { skipped.push({ kind: 'mcp', name, extension_id, reason: 'unresolved_command' }); continue; }
      if (!Array.isArray(server.args ?? []) || (server.args ?? []).some(arg => typeof arg !== 'string')) {
        skipped.push({ kind: 'mcp', name, extension_id, reason: 'invalid_args' }); continue;
      }
      definitions.push({ extension_id, kind: 'mcp', display_name: name,
        mcp: { transport: 'stdio', command, args: [...server.args ?? []], env: {} } });
    } else {
      skipped.push({ kind: 'mcp', name, extension_id, reason: 'unsupported_transport' });
    }
  }
  return { definitions, skipped, complete: true };
}

/** The home the running receiver actually uses: an active follow wins over the dedicated home. */
async function resolveReceiverHome(config, section) {
  let follow;
  try { follow = followOf(config); } catch { follow = undefined; }
  if (follow === undefined) return { error: 'invalid_followed_home' };
  if (follow) {
    try {
      const home = await resolveFollowedHome(config, section);
      return home ? { home, followed: true } : { error: 'invalid_followed_home' };
    } catch { return { error: 'invalid_followed_home' }; }
  }
  const dedicated = config?.[section]?.home;
  if (typeof dedicated === 'string' && (path.isAbsolute(dedicated) || path.win32.isAbsolute(dedicated))) {
    return { home: dedicated, followed: false };
  }
  return { error: 'home_not_configured' };
}

/**
 * Candidates from the native Harness this receiver is configured for (never another harness).
 * `complete:false` means a remove pass must not trust the absence of an entry.
 * @returns {{definitions: object[], skipped: object[], complete: boolean, source: string|null, origin: string|null}}
 */
export async function discoverNativeExtensions({ config, workspace = null, executable = null, runList = run, env = process.env }) {
  const kind = config?.harness?.kind;
  const section = SECTION[kind] ?? (config?.claude ? 'claude' : config?.codex ? 'codex' : null);
  if (!section) {
    return { definitions: [], skipped: [{ kind: 'harness', reason: `unsupported_harness:${kind ?? 'unknown'}` }],
      complete: false, source: null, origin: null };
  }
  const resolved = await resolveReceiverHome(config, section);
  if (resolved.error) {
    return { definitions: [], skipped: [{ kind: 'profile', reason: resolved.error }], complete: false, source: section, origin: null };
  }
  const home = resolved.home;
  const origin = ORIGIN(home);
  const skills = await discoverSkills(section, home, workspace ?? config?.[section]?.workspace ?? null);
  const mcp = section === 'codex'
    ? await discoverCodexMcp(home, executable ?? config?.codex?.executable ?? 'codex', runList)
    : await discoverClaudeMcp(home);
  const seen = new Set();
  const unique = [...skills.definitions, ...mcp.definitions].filter(item => {
    const key = item.kind === 'skill' ? `skill:${item.skill.path}` : `${item.kind}:${item.extension_id}`;
    if (seen.has(key)) return false;
    seen.add(key);
    return true;
  });
  return { definitions: unique, skipped: [...skills.skipped, ...mcp.skipped],
    complete: skills.complete && mcp.complete !== false, source: section, origin };
}

/** Tags a loaded definition with local-only provenance (never uploaded in the catalog). */
export function asNativeCandidate(definition, origin) {
  return { ...definition, import_source: 'native', import_origin: origin,
    import_version: definition.definition_version };
}

const contentOf = item => {
  const base = normalizeExtensions([item])[0];
  // definition_version is the content digest and must distinguish an edited source;
  // only the local provenance fields are ignored.
  const { import_source, import_origin, import_version, ...content } = base;
  return JSON.stringify(content);
};

/**
 * Explicit import/refresh: selected discovered definitions are added or replaced only when the
 * user has not hand-edited the imported copy, and removal is limited to entries this receiver
 * imported, only after a complete scan, and never to entries skipped for credentials/format.
 */
export function reconcileNativeExtensions(current, discovered, { ids = [], removeMissing = false,
  complete = false, protectedIds = [], origin = null } = {}) {
  const wanted = new Set(ids);
  const protectedSet = new Set(protectedIds);
  const byId = new Map(current.map(item => [item.extension_id, item]));
  const found = new Map(discovered.map(item => [item.extension_id, item]));
  const result = { added: [], updated: [], removed: [], unchanged: [], conflicts: [] };
  const next = current.map(item => ({ ...item }));
  for (const candidate of discovered) {
    if (!wanted.has(candidate.extension_id)) continue;
    const existing = byId.get(candidate.extension_id);
    if (!existing) { next.push(candidate); result.added.push(candidate.extension_id); continue; }
    if (existing.import_source !== 'native') {
      result.conflicts.push({ extension_id: candidate.extension_id, reason: 'id_owned_by_user' });
      continue;
    }
    if (existing.import_origin && candidate.import_origin && existing.import_origin !== candidate.import_origin) {
      result.conflicts.push({ extension_id: candidate.extension_id, reason: 'source_changed' });
      continue;
    }
    if (existing.import_version && existing.definition_version && existing.definition_version !== existing.import_version) {
      result.conflicts.push({ extension_id: candidate.extension_id, reason: 'manually_edited' });
      continue;
    }
    if (contentOf(existing) === contentOf(candidate)) { result.unchanged.push(candidate.extension_id); continue; }
    const index = next.findIndex(item => item.extension_id === candidate.extension_id);
    if (index >= 0) next[index] = candidate;
    result.updated.push(candidate.extension_id);
  }
  if (removeMissing) {
    if (!complete) {
      result.removalBlocked = 'incomplete_scan';
    } else {
      for (const entry of current) {
        if (entry.import_source !== 'native' || found.has(entry.extension_id) || protectedSet.has(entry.extension_id)) continue;
        // A different source, a hand-edited copy, or an old import without a recorded digest
        // is not evidence of deletion; keep it and report why.
        if (!entry.import_origin) {
          result.conflicts.push({ extension_id: entry.extension_id, reason: 'missing_origin' });
          continue;
        }
        if (!origin || entry.import_origin !== origin) {
          result.conflicts.push({ extension_id: entry.extension_id, reason: 'source_changed' });
          continue;
        }
        if (!entry.import_version || !entry.definition_version) {
          result.conflicts.push({ extension_id: entry.extension_id, reason: 'unmanaged_import' });
          continue;
        }
        if (entry.definition_version !== entry.import_version) {
          result.conflicts.push({ extension_id: entry.extension_id, reason: 'manually_edited' });
          continue;
        }
        const index = next.findIndex(item => item.extension_id === entry.extension_id);
        if (index >= 0) { next.splice(index, 1); result.removed.push(entry.extension_id); }
      }
    }
  }
  return { definitions: next, result };
}


/**
 * Runs at the save boundary (management page or CLI) for a catalog that still carries import
 * provenance: recompute the real digest. If the user edited the definition, the import claim is
 * dropped (the item becomes a normal local extension and is never auto-removed); if it did not
 * change, the freshly computed definition_version is persisted.
 */
export async function settleImportedDefinitions(items) {
  const normalized = normalizeExtensions(items);
  const settled = [];
  for (const item of normalized) {
    if (item.import_source !== 'native') { settled.push(item); continue; }
    let loaded;
    try { [loaded] = await loadExtensionDefinitions([item]); }
    catch { settled.push(item); continue; }
    if (!item.import_version || loaded.definition_version !== item.import_version) {
      const { import_source, import_origin, import_version, ...rest } = item;
      settled.push({ ...rest, definition_version: loaded.definition_version });
    } else {
      settled.push({ ...item, definition_version: loaded.definition_version });
    }
  }
  return settled;
}
