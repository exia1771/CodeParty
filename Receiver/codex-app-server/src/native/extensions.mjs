import path from 'node:path';
import { createHash } from 'node:crypto';
import { normalizeExtensions, extensionCatalog, selectExtensions, nativeExtensionName, extensionFault, loadExtensionDefinitions } from '../../../common/extensions.mjs';
import { LOCAL_SERVER_NAME } from '../../../common/local-attachments.mjs';

const knownVersions = new Set(['0.166.0-alpha.5.1', '0.172.0']);
const fault = (code, nativeStage) => Object.assign(extensionFault(code), { nativeStage });
const samePath = (left, right) => process.platform === 'win32' || /^[a-z]:/i.test(left)
  ? left.replaceAll('\\', '/').toLowerCase() === right.replaceAll('\\', '/').toLowerCase() : left === right;
const nativePath = (value, windows) => {
  if (!windows) return value;
  const match = /^\/mnt\/([a-z])(?:\/(.*))?$/i.exec(value);
  if (match) return `${match[1].toUpperCase()}:\\${(match[2] ?? '').replaceAll('/', '\\')}`;
  if (path.win32.isAbsolute(value)) return value;
  throw extensionFault('EXTENSIONS_UNSUPPORTED');
};
const parent = value => /^[a-z]:/i.test(value) ? path.win32.dirname(path.win32.dirname(value)) : path.dirname(path.dirname(value));

// A selection is applied to thread config, never to the instance's config.toml.
export class CodexExtensions {
  constructor(definitions = [], windows = false, mountedSkills = null) {
    this.definitions = normalizeExtensions(definitions);
    this.windows = windows;
    this.catalog = extensionCatalog(definitions, true);
    this.appliedExtraRootsKey = null;
    this.rootOperation = null;
    // threadId -> selected SKILL.md paths. extraRoots is process-global and this map is
    // owned by NativeRuntime, so rebuilding the manager for another thread keeps mounts.
    this.mountedSkills = mountedSkills instanceof Map ? mountedSkills : new Map();
  }
  noteMounted(threadId, skillPaths) {
    if (typeof threadId === 'string' && threadId) this.mountedSkills.set(threadId, new Set(skillPaths ?? []));
  }
  forgetMounted(threadId) { this.mountedSkills.delete(threadId); }
  mountedSkillPathsExcept(threadId) {
    const paths = [];
    for (const [id, set] of this.mountedSkills) if (id !== threadId) paths.push(...set);
    return paths;
  }
  supported(version) { return knownVersions.has(version); }
  async inventory(request, cwd) {
    const response = await request('skills/list', { cwds: [cwd], forceReload: true });
    if (!Array.isArray(response?.data) || response.data.length !== 1 || !Array.isArray(response.data[0].skills)
      || !Array.isArray(response.data[0].errors) || response.data[0].errors.length) throw fault('EXTENSIONS_UNCONFIRMED', 'skills_inventory');
    const skills = response.data[0].skills;
    if (skills.some(item => typeof item.path !== 'string' || typeof item.name !== 'string')) throw fault('EXTENSIONS_UNCONFIRMED', 'skills_inventory');
    const identity = skills.map(item => ({ path: item.path, name: item.name, description: item.description ?? '' }))
      .sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
    return { skills, fingerprint: createHash('sha256').update(JSON.stringify(identity)).digest('hex') };
  }
  async prepare(request, cwd, intent, version, { allowDynamicExtensions = false, mountedSkillPaths = [] } = {}) {
    if (!this.supported(version)) throw extensionFault('EXTENSIONS_UNSUPPORTED');
    const selected = selectExtensions(this.definitions, intent, this.catalog.version);
    await this.checkDefinitions();
    const selectedSkills = selected.filter(item => item.kind === 'skill');
    // Codex's skills/extraRoots/set is process-global across threads: keep the roots of the
    // currently selected skills plus roots already mounted by other live threads. Unselected
    // local definitions must not leak into a session (a shallow /tmp root would scan unrelated
    // directories and freeze skills_inventory).
    const rootSource = [...new Set([
      ...selectedSkills.map(item => item.skill.path),
      ...(allowDynamicExtensions ? mountedSkillPaths : []),
    ])];
    const desiredExtraRoots = [...new Set(rootSource.map(value => parent(nativePath(value, this.windows))))].sort();
    for (const root of desiredExtraRoots) {
      // Refuse OS-level shallow roots such as /, /tmp, /home, or a drive root: scanning them
      // is neither scoped nor safe, and Codex reports unrelated directory errors.
      const depth = root.split(/[\\/]+/).filter(Boolean).length;
      if (depth < 2) throw extensionFault('EXTENSIONS_UNSUPPORTED');
    }
    const rootsKey = JSON.stringify(desiredExtraRoots);
    if (this.appliedExtraRootsKey !== rootsKey) {
      const op = request('skills/extraRoots/set', { extraRoots: desiredExtraRoots })
        .then(() => { this.appliedExtraRootsKey = rootsKey; })
        .finally(() => { if (this.rootOperation === op) this.rootOperation = null; });
      this.rootOperation = op;
      await op;
    }
    const inventory = await this.inventory(request, cwd);
    const selectedSkillPaths = selectedSkills.map(item => nativePath(item.skill.path, this.windows));
    for (const selectedPath of selectedSkillPaths) if (!inventory.skills.some(skill => samePath(skill.path, selectedPath))) {
      throw extensionFault('EXTENSIONS_UNAVAILABLE');
    }
    const skills = { config: inventory.skills.map(skill => ({ path: skill.path,
      enabled: selectedSkills.some(item => samePath(skill.path, nativePath(item.skill.path, this.windows))) })) };
    const config = await request('config/read', { cwd, includeLayers: false });
    if (!config?.config || typeof config.config !== 'object') throw fault('EXTENSIONS_UNCONFIRMED', 'extensions_config');
    const servers = {};
    for (const name of Object.keys(config.config.mcp_servers ?? {})) servers[name] = { enabled: false };
    const names = ['harnesshub', LOCAL_SERVER_NAME];
    for (const item of selected.filter(item => item.kind === 'mcp')) {
      const name = nativeExtensionName(item.extension_id);
      const definition = item.mcp;
      const references = [definition.bearer_token_env, ...Object.values(definition.headers_env ?? {}), ...Object.values(definition.env ?? {})].filter(Boolean);
      if (references.some(name => !process.env[name])) throw extensionFault('EXTENSIONS_UNAVAILABLE');
      names.push(name);
      if (definition.transport === 'http') servers[name] = { enabled: true, required: true, url: definition.url,
        ...(definition.bearer_token_env ? { bearer_token_env_var: definition.bearer_token_env } : {}), env_http_headers: definition.headers_env };
      else {
        if (!definition.command) throw extensionFault('EXTENSIONS_UNAVAILABLE');
        // Config env_vars forwards references without materializing secret values.
        // Renamed variables cannot be expressed by Codex's reference-only config.
        if (Object.entries(definition.env).some(([key, value]) => key !== value)) throw extensionFault('EXTENSIONS_UNSUPPORTED');
        servers[name] = { enabled: true, required: true, command: nativePath(definition.command, this.windows),
          args: definition.args, env_vars: Object.keys(definition.env) };
      }
    }
    // ChatGPT accounts add the built-in codex_apps server independently of
    // mcp_servers. Managed selections contain only explicit local imports, so
    // disable automatic Apps for this thread before checking its tool catalog.
    return { config: { mcp_servers: servers, skills, features: { apps: false } }, cwd, intent: { catalog_version: intent.catalog_version,
      extension_ids: [...intent.extension_ids].sort(),
      ...(intent.definition_versions != null ? { definition_versions: { ...intent.definition_versions } } : {}) }, names,
      fingerprint: inventory.fingerprint, dynamic: allowDynamicExtensions === true, selectedSkillPaths };
  }
  async checkDefinitions(selectedIds = null) {
    const subset = selectedIds
      ? this.definitions.filter(item => selectedIds.has(item.extension_id))
      : this.definitions;
    if (!subset.length) return;
    const current = await loadExtensionDefinitions(subset);
    const byId = new Map(this.catalog.entries.map(entry => [entry.extension_id, entry.definition_version]));
    if (current.some(item => item.definition_version !== byId.get(item.extension_id))) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');
  }
  async verify(request, threadId, state, { checkInventory = true, prefetchedStatusPages = null, onStatusPages = null } = {}) {
    const selectedIds = state?.intent?.definition_versions != null || state?.dynamic === true
      ? new Set(state.intent?.extension_ids ?? []) : null;
    await this.checkDefinitions(selectedIds);
    if (checkInventory) {
      const currentInventory = await this.inventory(request, state.cwd);
      if (state.dynamic === true) {
        for (const requiredPath of state.selectedSkillPaths ?? []) {
          if (!currentInventory.skills.some(skill => samePath(skill.path, requiredPath))) {
            throw extensionFault('EXTENSIONS_CHANGED');
          }
        }
      } else if (currentInventory.fingerprint !== state.fingerprint) {
        throw extensionFault('EXTENSIONS_CHANGED');
      }
    }
    let cursor = null;
    const seen = new Set();
    const pages = [];
    let hubToolsConfirmed = false;
    for (let page = 0; page < 20; page++) {
      const status = Array.isArray(prefetchedStatusPages) && page < prefetchedStatusPages.length
        ? prefetchedStatusPages[page]
        : await request('mcpServerStatus/list', { threadId, limit: 100, ...(cursor ? { cursor } : {}) });
      if (!Array.isArray(status?.data)) throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
      pages.push(status);
      for (const server of status.data) {
        if (typeof server.name !== 'string' || seen.has(server.name)) throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
        seen.add(server.name);
        if (server.name === 'harnesshub' && Object.keys(server.tools ?? {}).length > 0) hubToolsConfirmed = true;
        if (!state.names.includes(server.name) && (Object.keys(server.tools ?? {}).length
          || (server.resources?.length ?? 0) || (server.resourceTemplates?.length ?? 0))) throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
      }
      if (status.nextCursor == null) {
        if (!hubToolsConfirmed || state.names.some(name => !seen.has(name))) throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
        onStatusPages?.(pages);
        return { catalog_version: state.intent.catalog_version, extension_ids: [...state.intent.extension_ids], state: 'applied' };
      }
      if (typeof status.nextCursor !== 'string' || !status.nextCursor || status.nextCursor === cursor) throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
      cursor = status.nextCursor;
    }
    throw fault('EXTENSIONS_UNCONFIRMED', 'mcp_inventory');
  }
}
