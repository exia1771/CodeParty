// Read-only discovery of MCP/Skill definitions the user already configured in a followed
// native Harness home. Only connection metadata is returned: no env values, headers, tokens,
// or SKILL.md bodies are read or forwarded. Import is an explicit, user-triggered step.
import { readFile, readdir, stat } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import path from 'node:path';
import { resolveFollowedHome } from './native-home.mjs';

const HASH = name => createHash('sha256').update(name).digest('hex').slice(0, 16);
const CONTROL = /[\u0000-\u001f\u007f-\u009f]/;
const text = (value, max) => typeof value === 'string' && value.length > 0 && value.length <= max
  && value.isWellFormed() && !CONTROL.test(value);
const isObject = value => value && typeof value === 'object' && !Array.isArray(value);

function skillDirectories(home, workspace) {
  const roots = [
    path.join(home, 'skills'),
    ...(workspace ? [path.join(workspace, '.claude', 'skills'), path.join(workspace, '.codex', 'skills'),
      path.join(workspace, '.agents', 'skills')] : []),
  ];
  return [...new Set(roots.map(root => path.normalize(root)))];
}

async function discoverSkills(section, home, workspace, skipped) {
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
        extension_id: `native-${section}-skill-${HASH(path.join(root, entry.name))}`,
        kind: 'skill',
        display_name: entry.name,
        skill: { path: file },
      });
    }
  }
  if (definitions.length === 0) skipped.push({ section, kind: 'skill', reason: 'no_skill_directory' });
  return definitions;
}

/** Claude keeps per-user MCP servers in .claude.json; only servers without literal secrets are offered. */
async function discoverClaudeMcp(home, skipped) {
  let config;
  try { config = JSON.parse(await readFile(path.join(home, '.claude.json'), 'utf8')); }
  catch { return []; }
  if (!isObject(config?.mcpServers)) return [];
  const definitions = [];
  for (const name of Object.keys(config.mcpServers).sort()) {
    const server = config.mcpServers[name];
    if (!isObject(server)) continue;
    if ((isObject(server.env) && Object.keys(server.env).length > 0)
      || (isObject(server.headers) && Object.keys(server.headers).length > 0)
      || typeof server.bearer_token_env_var === 'string' || typeof server.headers_helper === 'string') {
      skipped.push({ section: 'claude', kind: 'mcp', name, reason: 'contains_literal_or_unsupported_secret_configuration' });
      continue;
    }
    const extension = { extension_id: `native-claude-mcp-${HASH(name)}`, kind: 'mcp', display_name: name };
    if (server.type === 'http' || server.type === 'sse' || (typeof server.url === 'string' && !server.command)) {
      if (!text(server.url, 4096)) { skipped.push({ section: 'claude', kind: 'mcp', name, reason: 'invalid_url' }); continue; }
      let url;
      try { url = new URL(server.url); } catch { skipped.push({ section: 'claude', kind: 'mcp', name, reason: 'invalid_url' }); continue; }
      if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash) {
        skipped.push({ section: 'claude', kind: 'mcp', name, reason: 'invalid_url' }); continue;
      }
      definitions.push({ ...extension, mcp: { transport: 'http', url: url.href.replace(/\/$/, ''), headers_env: {} } });
    } else if (typeof server.command === 'string' && server.command.length > 0) {
      if (!path.isAbsolute(server.command) && !path.win32.isAbsolute(server.command)) {
        skipped.push({ section: 'claude', kind: 'mcp', name, reason: 'relative_command' }); continue;
      }
      if (!Array.isArray(server.args ?? []) || (server.args ?? []).some(arg => typeof arg !== 'string')) {
        skipped.push({ section: 'claude', kind: 'mcp', name, reason: 'invalid_args' }); continue;
      }
      definitions.push({ ...extension, mcp: { transport: 'stdio', command: server.command, args: [...server.args ?? []], env: {} } });
    } else {
      skipped.push({ section: 'claude', kind: 'mcp', name, reason: 'unsupported_transport' });
    }
  }
  return definitions;
}

/**
 * @returns {{definitions: object[], skipped: object[]}} candidates from every followed native home.
 * Nothing here mutates configuration or starts a process.
 */
export async function discoverNativeExtensions({ config, workspace = null, env = process.env }) {
  const definitions = [];
  const skipped = [];
  for (const section of ['claude', 'codex']) {
    let home = null;
    try { home = await resolveFollowedHome(config, section); }
    catch { skipped.push({ section, kind: 'profile', reason: 'invalid_followed_home' }); continue; }
    if (!home) continue;
    definitions.push(...await discoverSkills(section, home, workspace, skipped));
    if (section === 'claude') definitions.push(...await discoverClaudeMcp(home, skipped));
    else skipped.push({ section, kind: 'mcp', reason: 'codex_config_toml_not_supported' });
  }
  // The followed home can be shared by both harnesses; report a Skill once, keyed by location.
  const seen = new Set();
  const unique = definitions.filter(item => {
    const key = item.kind === 'skill' ? `skill:${item.skill.path}` : `${item.kind}:${item.extension_id}`;
    if (seen.has(key)) return false;
    seen.add(key);
    return true;
  });
  return { definitions: unique, skipped };
}
