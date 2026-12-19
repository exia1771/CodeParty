// Claude Code session extensions (Hub docs/contracts/receiver-extensions.md). Probed on Claude Code
// 2.1.319 without model calls, plus one model probe for subagents (2026-11-08):
// - strictMcpConfig loads only the given mcpServers; ${VAR} expands in stdio env / args and in headers;
// - the `skills` allowlist matches a local plugin's skill as `<plugin>:<directory>`, while Claude lists and
//   invokes it under its frontmatter name (`<plugin>:<name>`); `skills: []` admits none, and
//   getContextUsage lists exactly the admitted ones with their SKILL.md path;
// - the allowlist binds the main session only: a built-in subagent ran an unlisted project skill, so a
//   PreToolUse hook on Skill (it also fires inside subagents) refuses every unselected skill;
// - disableBundledSkills / syncClaudeAiSkills:false remove Claude's own and claude.ai-synced skills.
import { createHash, randomUUID } from 'node:crypto';
import { lstat, mkdir, readFile, readdir, rename, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { normalizeExtensions, extensionCatalog, selectExtensions, nativeExtensionName, extensionFault,
  loadExtensionDefinitions } from '../../../common/extensions.mjs';
import { LOCAL_SERVER_NAME } from '../../../common/local-attachments.mjs';

const KNOWN_VERSIONS = new Set(['2.1.319']);
const HUB_SERVER = 'harnesshub';
const STATUS_TIMEOUT = 15_000;
const digest = value => createHash('sha256').update(typeof value === 'string' ? value : JSON.stringify(value)).digest('hex');
const fault = (code, nativeStage) => Object.assign(extensionFault(code), nativeStage ? { nativeStage } : {});
const sorted = values => [...values].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
const referencesOf = mcp => [mcp.bearer_token_env, ...Object.values(mcp.headers_env ?? {}), ...Object.values(mcp.env ?? {})].filter(Boolean);
const SKILL_REFUSED = 'HarnessHub 没有为这个会话导入这个 Skill。';
const MCP_REFUSED = 'HarnessHub 已停用或未为这个会话启用该 MCP 服务。';

/** An immutable copy of one skill directory: no links, at most 2048 entries / 32 MiB (as common/extensions.mjs hashes). */
async function copyTree(source, target, budget = { count: 0, bytes: 0 }, depth = 0) {
  if (++budget.count > 2048 || depth > 64) throw extensionFault('EXTENSIONS_UNAVAILABLE');
  const info = await lstat(source);
  if (info.isSymbolicLink()) throw extensionFault('EXTENSIONS_UNAVAILABLE');
  if (info.isDirectory()) {
    await mkdir(target, { recursive: true, mode: 0o700 });
    for (const entry of await readdir(source)) await copyTree(path.join(source, entry), path.join(target, entry), budget, depth + 1);
  } else if (info.isFile()) {
    budget.bytes += info.size;
    if (budget.bytes > 32 * 1024 * 1024) throw extensionFault('EXTENSIONS_UNAVAILABLE');
    const bytes = await readFile(source);
    if (bytes.length !== info.size) throw extensionFault('EXTENSIONS_UNAVAILABLE');
    await writeFile(target, bytes, { mode: 0o600 });
  } else throw extensionFault('EXTENSIONS_UNAVAILABLE');
}

/** The skills Claude admitted into the main session's context, as { name, source, plugin, path }, or null when unreadable. */
export function admittedSkills(usage) {
  const skills = usage?.skills;
  if (skills === undefined || skills === null) return [];
  const rows = Array.isArray(skills) ? skills : Array.isArray(skills.skillFrontmatter) ? skills.skillFrontmatter : null;
  if (!rows) return null;
  return rows.map(row => ({ name: row?.name, source: row?.source, plugin: row?.pluginName ?? row?.plugin_name ?? null, path: row?.path ?? null }));
}

export class ClaudeExtensions {
  constructor(definitions = []) {
    this.definitions = normalizeExtensions(definitions);
    // Local skills get their definition_version from ExtensionControl (onChange → updateExtensions);
    // until then no catalog exists and nothing can be applied.
    try { this.catalog = extensionCatalog(this.definitions, true); } catch { this.catalog = null; }
  }

  supported(version) { return KNOWN_VERSIONS.has(version); }

  /** Environment variable names the definitions reference (secret values come from the receiver's environment). */
  get envNames() {
    return [...new Set(this.definitions.filter(item => item.kind === 'mcp').flatMap(item => referencesOf(item.mcp)))];
  }

  async checkDefinitions() {
    if (!this.catalog) throw extensionFault('EXTENSIONS_UNCONFIRMED');
    const current = await loadExtensionDefinitions(this.definitions);
    if (current.some((item, index) => item.definition_version !== this.catalog.entries[index].definition_version)) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');
  }

  /**
   * One session's selection: a private immutable plugin holding the selected skills (reused when the
   * same session resumes with the same selection), the selected MCP servers beside the Hub, and the
   * options that keep everything else out. `env` is the environment Claude Code will expand ${VAR} from.
   */
  async prepare({ intent, version, root, sessionId, env, allowDynamicExtensions = false }) {
    if (!this.supported(version)) throw extensionFault('EXTENSIONS_UNSUPPORTED');
    if (!this.catalog) throw extensionFault('EXTENSIONS_UNCONFIRMED');
    const selected = selectExtensions(this.definitions, intent, this.catalog.version);
    await this.checkDefinitions();
    const versionOf = id => this.catalog.entries.find(entry => entry.extension_id === id).definition_version;
    const snapshot = digest(sorted(selected.map(item => `${item.extension_id}\n${versionOf(item.extension_id)}`)));
    const key = digest(`claude-session\n${sessionId}`);
    // In unified on-demand mode, each snapshot gets its own immutable plugin directory so a
    // safe turn-boundary resume of the same sessionId can add/remove extensions cleanly.
    const plugin = allowDynamicExtensions ? `hhx-${key.slice(0, 10)}-${snapshot.slice(0, 6)}` : `hhx-${key.slice(0, 16)}`;
    const sessionDir = allowDynamicExtensions
      ? path.join(root, `${key.slice(0, 24)}-${snapshot.slice(0, 12)}`)
      : path.join(root, key.slice(0, 32));
    const skills = selected.filter(item => item.kind === 'skill');
    let manifest = null;
    try { manifest = JSON.parse(await readFile(path.join(sessionDir, 'extensions.json'), 'utf8')); }
    catch (error) { if (error.code !== 'ENOENT') throw fault('EXTENSIONS_UNCONFIRMED', 'extensions_prepare'); }
    // A resumed session keeps the skills it was opened with; another selection needs a new session
    // unless unified dynamic extensions explicitly requested a safe turn-boundary snapshot.
    if (manifest && (manifest.snapshot !== snapshot || manifest.plugin !== plugin || typeof manifest.staged !== 'object')) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');
    const pluginPath = path.join(sessionDir, 'plugin');
    if (!manifest) {
      const staging = path.join(root, `.staging-${randomUUID()}`);
      try {
        await mkdir(path.join(staging, 'plugin', '.claude-plugin'), { recursive: true, mode: 0o700 });
        await writeFile(path.join(staging, 'plugin', '.claude-plugin', 'plugin.json'), JSON.stringify({ name: plugin, version: '1.0.0',
          description: 'Skills HarnessHub imported for one session.' }) + '\n', { mode: 0o600 });
        for (const item of skills) await copyTree(path.dirname(item.skill.path), path.join(staging, 'plugin', 'skills', nativeExtensionName(item.extension_id)));
        await this.checkDefinitions();
        await mkdir(path.dirname(sessionDir), { recursive: true, mode: 0o700 });
        await rename(staging, sessionDir);
      } catch (error) {
        await rm(staging, { recursive: true, force: true }).catch(() => {});
        throw error.code?.startsWith?.('EXTENSIONS_') ? error : extensionFault('EXTENSIONS_UNAVAILABLE');
      }
      manifest = { snapshot, plugin, staged: await this._stagedVersions(pluginPath, skills) };
      await writeFile(path.join(sessionDir, 'extensions.json'), JSON.stringify(manifest) + '\n', { mode: 0o600 });
    }
    const mcpServers = {};
    const names = [HUB_SERVER, LOCAL_SERVER_NAME];
    for (const item of selected.filter(entry => entry.kind === 'mcp')) {
      const name = nativeExtensionName(item.extension_id);
      const mcp = item.mcp;
      // Claude expands ${VAR} from its own environment: a reference it cannot resolve is unavailable here.
      if (referencesOf(mcp).some(ref => typeof env?.[ref] !== 'string' || !env[ref])) throw extensionFault('EXTENSIONS_UNAVAILABLE');
      if (mcp.transport === 'http') {
        const headers = Object.fromEntries(Object.entries(mcp.headers_env ?? {}).map(([header, ref]) => [header, `\${${ref}}`]));
        if (mcp.bearer_token_env) {
          if (Object.keys(headers).some(header => header.toLowerCase() === 'authorization')) throw extensionFault('EXTENSIONS_UNSUPPORTED');
          headers.Authorization = `Bearer \${${mcp.bearer_token_env}}`;
        }
        mcpServers[name] = { type: 'http', url: mcp.url, ...(Object.keys(headers).length ? { headers } : {}) };
      } else {
        if (!mcp.command) throw extensionFault('EXTENSIONS_UNAVAILABLE');
        mcpServers[name] = { type: 'stdio', command: mcp.command, args: [...mcp.args],
          env: Object.fromEntries(Object.entries(mcp.env ?? {}).map(([target, ref]) => [target, `\${${ref}}`])) };
      }
      names.push(name);
    }
    const directories = skills.map(item => nativeExtensionName(item.extension_id));
    return { intent: { catalog_version: intent.catalog_version, extension_ids: sorted(intent.extension_ids),
      ...(intent.definition_versions != null ? { definition_versions: { ...intent.definition_versions } } : {}) },
    mcpServers, names, allowedMcpServers: new Set(names), plugin, pluginPath: skills.length ? pluginPath : null, directories,
    skillNames: directories.map(name => `${plugin}:${name}`), staged: manifest.staged, skillItems: skills,
    // Names the Skill guard lets through; verify adds the names Claude itself lists for the admitted skills.
    allowed: new Set([...directories.map(name => `${plugin}:${name}`), ...directories]) };
  }

  async _stagedVersions(pluginPath, skills) {
    const staged = await loadExtensionDefinitions(skills.map(item => ({ ...item, definition_version: undefined,
      skill: { path: path.join(pluginPath, 'skills', nativeExtensionName(item.extension_id), 'SKILL.md') } })));
    return Object.fromEntries(staged.map(item => [nativeExtensionName(item.extension_id), item.definition_version]));
  }

  /** SDK query options for a prepared selection (merged over the session's own options). */
  options(state) {
    const skillGuard = async input => {
      const skill = input?.tool_input?.skill;
      return typeof skill === 'string' && state.allowed.has(skill) ? {}
        : { hookSpecificOutput: { hookEventName: 'PreToolUse', permissionDecision: 'deny', permissionDecisionReason: SKILL_REFUSED } };
    };
    const mcpGuard = async input => {
      const serverName = input?.mcp_server?.name
        ?? (/^mcp__([^_]+(?:_[^_]+)*)__/.exec(input?.tool_name ?? '')?.[1] ?? null);
      if (!serverName || !serverName.startsWith('hhx_')) return {};
      return state.allowedMcpServers?.has(serverName) ? {}
        : { hookSpecificOutput: { hookEventName: 'PreToolUse', permissionDecision: 'deny', permissionDecisionReason: MCP_REFUSED } };
    };
    return {
      mcpServers: { ...state.mcpServers },
      skills: [...state.skillNames],
      settings: { syncClaudeAiSkills: false, disableBundledSkills: true },
      hooks: { PreToolUse: [
        { matcher: 'Skill', hooks: [skillGuard] },
        { matcher: '^mcp__hhx_', hooks: [mcpGuard] },
      ] },
      ...(state.pluginPath ? { plugins: [{ type: 'local', path: state.pluginPath, skipMcpDiscovery: true }], pluginDelivery: 'initialize' } : {}),
    };
  }

  /**
   * The running session loads exactly the selection: unchanged definitions and snapshot, the plugin
   * applied, the Hub plus each selected MCP server connected and nothing else with tools, and exactly
   * the selected skills admitted. Returns the receipt.
   */
  async verify(query, init, state, { now = () => Date.now(), sleep = ms => new Promise(resolve => setTimeout(resolve, ms)) } = {}) {
    await this.checkDefinitions();
    if (state.pluginPath) {
      const staged = await this._stagedVersions(state.pluginPath, state.skillItems).catch(() => null);
      if (!staged || JSON.stringify(staged) !== JSON.stringify(state.staged)) throw extensionFault('EXTENSIONS_CHANGED');
      if (init?.plugins_applied !== true) throw fault('EXTENSIONS_UNCONFIRMED', 'plugins');
    }
    if (typeof query?.mcpServerStatus !== 'function' || typeof query.getContextUsage !== 'function') throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
    const deadline = now() + STATUS_TIMEOUT;
    // Local MCP servers often connect just after the first inventory read.
    // Recheck early, then use the normal cadence for slower servers.
    let pollMs = 25;
    let servers;
    for (;;) {
      try { servers = await query.mcpServerStatus(); } catch { throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory'); }
      if (!Array.isArray(servers)) throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
      if (!servers.some(server => server?.status === 'pending')) break;
      const remaining = deadline - now();
      if (remaining <= 0) throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
      await sleep(Math.min(pollMs, remaining));
      pollMs = Math.min(pollMs * 2, 250);
    }
    const seen = new Set();
    for (const server of servers) {
      const name = server?.name;
      const tools = Array.isArray(server?.tools) ? server.tools.length : 0;
      if (typeof name !== 'string' || seen.has(name)) throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
      seen.add(name);
      if (!state.names.includes(name)) {
        if (tools || server.status === 'connected') throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
        continue;
      }
      if (server.status !== 'connected' || (name === HUB_SERVER && !tools)) throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
    }
    if (state.names.some(name => !seen.has(name))) throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
    let usage;
    try { usage = await query.getContextUsage({ detail: 'summary' }); } catch { throw fault('EXTENSIONS_UNCONFIRMED', 'skills_inventory'); }
    const admitted = admittedSkills(usage);
    // Identified by where each admitted skill lives: <snapshot>/skills/<selected directory>/SKILL.md.
    const directoryOf = item => {
      if (typeof item.path !== 'string' || !state.pluginPath || typeof item.name !== 'string') return null;
      const relative = path.relative(path.join(state.pluginPath, 'skills'), path.resolve(item.path)).split(path.sep);
      return relative.length === 2 && relative[1] === 'SKILL.md' ? relative[0] : null;
    };
    if (!admitted || admitted.some(item => item.source !== 'plugin' || item.plugin !== state.plugin || !directoryOf(item))
      || JSON.stringify(sorted(admitted.map(directoryOf))) !== JSON.stringify(sorted(state.directories))) {
      throw fault('EXTENSIONS_UNCONFIRMED', 'skills_inventory');
    }
    for (const item of admitted) state.allowed.add(item.name);
    return { catalog_version: state.intent.catalog_version, extension_ids: [...state.intent.extension_ids], state: 'applied' };
  }
}
