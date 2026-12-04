import { readFile, unlink } from 'node:fs/promises';
import { extensionCatalog, extensionFault, extensionConfigVersion, loadExtensionDefinitions, extensionSecretNames,
  localExtensionMentionId } from './extensions.mjs';
import { normalizeSharedMcp, sharedDefinitions, writeSharedMcpCache, readSharedMcpAuthStamp, sharedCacheFile } from './shared-mcp.mjs';
import { normalizeSharedSkills } from './shared-skills.mjs';

export class ExtensionControl {
  constructor(definitions = [], options = {}) {
    this.localDefinitions = definitions;
    this.definitions = definitions;
    this.options = options;
    this.sharedEnabled = false;
    this.unifiedEnabled = false;
    this.skillRequestsSupported = options.skillRequestsSupported === true;
    this.sharedMcp = [];
    this.sharedSkills = [];
    this.bindings = options.bindings ?? {};
    this.protectedNames = options.protectedNames ?? [];
    this.connectorId = null;
    this.sharedTeamId = null;
    this.enabled = false;
    this.scope = null;
    this.exclusive = false;
    this.synced = false;
    this.epoch = 0;
    this.syncing = null;
    this.hydrated = false;
  }
  get catalog() { return extensionCatalog(this.definitions, this.exclusive); }
  /**
   * Local definitions are stored without a definition_version, but a Skill's version can only be
   * derived by reading its directory. Do that once before the first catalog upload; otherwise a
   * locally added Skill can never leave EXTENSIONS_UNCONFIRMED.
   */
  async hydrateLocalDefinitions() {
    if (this.hydrated) return;
    this.localDefinitions = await loadExtensionDefinitions(this.localDefinitions);
    if (!this.sharedMcp.length) this.definitions = this.localDefinitions;
    this.hydrated = true;
    this.options.onChange?.(this.definitions);
  }
  /** A locally installed definition is addressable only under the new (non-shared) Hub semantics. */
  localTarget(kind, id, { version = null, definitionVersion = null } = {}) {
    if (!this.unifiedEnabled || this.sharedEnabled || typeof id !== 'string') return null;
    const normalized = id.toLowerCase();
    const item = this.localDefinitions.find(entry => entry.kind === kind
      && localExtensionMentionId(entry.kind, entry.extension_id) === normalized);
    if (!item) return null;
    // A local @ is only consumable with an exact definition snapshot. A missing digest is
    // unconfirmed (never "assume current"); a version other than 1 is a protocol mismatch.
    if (version != null && version !== 1) return { ok: false, code: 'version_mismatch', item };
    if (typeof definitionVersion !== 'string' || !/^[a-f0-9]{64}$/.test(definitionVersion)) {
      return { ok: false, code: 'unconfirmed', item };
    }
    if (!item.definition_version) return { ok: false, code: 'unconfirmed', item };
    if (item.definition_version !== definitionVersion) {
      return { ok: false, code: 'version_mismatch', item };
    }
    return {
      ok: true,
      kind,
      local: true,
      item: { ...item, id: normalized, version: 1,
        ...(kind === 'mcp' ? { mcp_id: normalized } : { skill_id: normalized }) },
      definition: item,
    };
  }
  /**
   * A locally discovered definition (for example a Skill request saved to config) replaces the
   * same extension_id and becomes the next catalog revision. Shared-MCP definitions stay intact.
   */
  addLocalDefinition(definition) {
    const replace = items => {
      const index = items.findIndex(item => item.extension_id === definition.extension_id);
      const next = index < 0 ? [...items, definition]
        : items.map((item, position) => position === index ? definition : item);
      return next.sort((left, right) => left.extension_id < right.extension_id ? -1
        : left.extension_id > right.extension_id ? 1 : 0);
    };
    this.localDefinitions = replace(this.localDefinitions);
    if (this.enabled) this.definitions = replace(this.definitions);
    this.epoch++;
    this.synced = false;
    this.options.onChange?.(this.definitions);
    return this.definitions;
  }
  configure(enabled, scope, exclusive = false, sharedEnabled = false, unifiedEnabled = false) {
    if (this.enabled !== enabled || this.scope !== scope || this.exclusive !== exclusive
      || this.sharedEnabled !== sharedEnabled || this.unifiedEnabled !== unifiedEnabled) {
      if (this.scope !== scope || this.sharedEnabled && !sharedEnabled || this.unifiedEnabled && !unifiedEnabled) {
        this.sharedMcp = [];
        this.sharedSkills = [];
        this.connectorId = null;
        this.sharedTeamId = null;
        this.definitions = this.localDefinitions;
        this.options.onChange?.(this.definitions);
      }
      this.enabled = enabled; this.scope = scope; this.exclusive = exclusive;
      this.sharedEnabled = sharedEnabled;
      this.unifiedEnabled = unifiedEnabled;
      this.synced = false; this.epoch++;
    }
  }
  /** Lightweight metadata only for model discovery (no connection defs, no paths, no secrets, no SKILL.md bodies). */
  enabledCatalogMetadata() {
    if (!this.unifiedEnabled) return [];
    const mcps = this.sharedMcp.filter(item => item.enabled !== false).map(item => ({
      kind: 'mcp',
      id: item.mcp_id,
      version: item.version,
      extension_id: item.extension_id,
      definition_version: item.definition_version ?? null,
      display_name: item.display_name,
      ...(item.description ? { description: item.description } : {}),
    }));
    const skills = this.sharedSkills.filter(item => item.enabled === true).map(item => ({
      kind: 'skill',
      id: item.skill_id,
      version: item.version,
      extension_id: item.extension_id,
      definition_version: item.definition_version,
      display_name: item.display_name,
      ...(item.description ? { description: item.description } : {}),
    }));
    // Locally installed extensions use a deterministic mention id so Hub/desktop can address
    // them without uploading paths, commands, or definition content.
    const locals = this.unifiedEnabled && !this.sharedEnabled
      ? this.localDefinitions.filter(item => item.definition_version).map(item => ({
        kind: item.kind,
        id: localExtensionMentionId(item.kind, item.extension_id),
        version: 1,
        extension_id: item.extension_id,
        definition_version: item.definition_version,
        display_name: item.display_name,
        ...(item.description ? { description: item.description } : {}),
        local: true,
      }))
      : [];
    return [...mcps, ...skills, ...locals];
  }
  /** Resolves one unified MCP/Skill target by stable id + optional version/definition_version; refuses disabled/stale items. */
  resolveUnifiedTarget(kind, id, { version = null, definitionVersion = null } = {}) {
    if (!this.unifiedEnabled || typeof id !== 'string') return { ok: false, code: 'unsupported' };
    const local = this.localTarget(kind, id, { version, definitionVersion });
    if (local) return local;
    const normalizedId = id.toLowerCase();
    if (kind === 'mcp') {
      const item = this.sharedMcp.find(entry => entry.mcp_id === normalizedId);
      if (!item) return { ok: false, code: 'unavailable' };
      if (item.enabled === false) return { ok: false, code: 'disabled', item };
      if (version != null && item.version !== version) return { ok: false, code: 'version_mismatch', item };
      if (definitionVersion && item.definition_version && item.definition_version !== definitionVersion) {
        return { ok: false, code: 'version_mismatch', item };
      }
      const [definition] = sharedDefinitions([item], this.bindings, {
        windowsNative: this.options.windowsNative,
        protectedNames: this.protectedNames,
      });
      return { ok: true, kind: 'mcp', item, definition };
    }
    if (kind === 'skill') {
      const item = this.sharedSkills.find(entry => entry.skill_id === normalizedId);
      if (!item) return { ok: false, code: 'unavailable' };
      if (item.enabled !== true) return { ok: false, code: 'disabled', item };
      if (version != null && item.version !== version) return { ok: false, code: 'version_mismatch', item };
      if (definitionVersion && item.definition_version !== definitionVersion) return { ok: false, code: 'version_mismatch', item };
      return { ok: true, kind: 'skill', item };
    }
    return { ok: false, code: 'unsupported' };
  }
  async sync({ hub, instanceId, renew }) {
    if (!this.sharedEnabled && this.options.stateDir) await unlink(sharedCacheFile(this.options.stateDir)).catch(() => {});
    if (!this.enabled) return;
    await this.hydrateLocalDefinitions();
    if (this.syncing) return this.syncing;
    const epoch = this.epoch;
    const operation = (async () => {
      if (this.authenticationStamp === undefined && this.options.stateDir) this.authenticationStamp = await readSharedMcpAuthStamp({
        stateDir: this.options.stateDir, configFile: this.options.configFile, authReferences: this.options.authReferences });
      if (!await renew()) throw extensionFault('EXTENSIONS_UNCONFIRMED');
      this.synced = false;
      for (let round = 0; round < 3; round++) {
        const catalog = this.catalog;
        const result = await hub.post('/api/v1/receiver-extensions/sync', { receiver_instance_id: instanceId, catalog,
          ...(this.skillRequestsSupported ? { skill_requests_supported: true } : {}),
          ...(this.sharedEnabled ? { include_shared_mcp: true } : {}),
          ...(this.unifiedEnabled ? { include_unified_extensions: true } : {}) });
        if (this.epoch !== epoch || result?.receiver_instance_id !== instanceId || result?.catalog?.version !== catalog.version
          || result.catalog.exclusive_selection !== catalog.exclusive_selection || typeof result.connector_id !== 'string'
          || result.connector_id.length !== 36 || !/^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i.test(result.connector_id) || result.online !== true
          || this.connectorId && this.connectorId !== result.connector_id) throw extensionFault('EXTENSIONS_UNCONFIRMED');
        this.connectorId = result.connector_id;
        if (this.sharedEnabled || this.unifiedEnabled) {
          let bindings = this.options.bindings ?? {}, protectedNames = this.options.protectedNames ?? [];
          if (this.options.configFile) {
            const config = JSON.parse(await readFile(this.options.configFile, 'utf8'));
            bindings = config.shared_mcp_bindings ?? {};
            protectedNames = [...this.options.protectedNames ?? [], config.hub?.token_env, config.hub?.credential_env];
          }
          this.bindings = bindings;
          this.protectedNames = protectedNames;
          if (!Array.isArray(result.shared_mcp)) throw extensionFault('EXTENSIONS_UNCONFIRMED');
          const shared = normalizeSharedMcp(result.shared_mcp, { teamId: this.sharedTeamId });
          const allowed = shared.filter(item => { try { normalizeSharedMcp([item], { protectedNames }); return true; } catch { return false; } });
          const enabledShared = allowed.filter(item => item.enabled !== false);
          const skills = this.unifiedEnabled && Array.isArray(result.shared_skills)
            ? normalizeSharedSkills(result.shared_skills, { teamId: this.sharedTeamId ?? shared[0]?.team_id ?? null })
            : [];
          const next = await loadExtensionDefinitions([...this.localDefinitions,
            ...sharedDefinitions(enabledShared, bindings, { windowsNative: this.options.windowsNative, protectedNames })]);
          extensionSecretNames(next, protectedNames);
          if (this.epoch !== epoch) throw extensionFault('EXTENSIONS_UNCONFIRMED');
          this.sharedMcp = shared;
          this.sharedSkills = skills;
          this.sharedTeamId ??= shared[0]?.team_id ?? skills[0]?.team_id ?? null;
          if (extensionConfigVersion(next) !== extensionConfigVersion(this.definitions)) {
            this.definitions = next;
            this.options.onChange?.(next);
          }
          if (this.options.stateDir && this.options.hubUrl) await writeSharedMcpCache({ stateDir: this.options.stateDir,
            hubUrl: this.options.hubUrl, hubInstanceId: this.scope, connectorId: this.connectorId, sharedMcp: allowed,
            configFile: this.options.configFile, authStamp: this.authenticationStamp });
          if (this.epoch !== epoch) throw extensionFault('EXTENSIONS_UNCONFIRMED');
          if (this.catalog.version !== catalog.version) continue;
        }
        this.synced = true;
        return;
      }
      throw extensionFault('EXTENSIONS_UNCONFIRMED');
    })();
    this.syncing = operation;
    try { await operation; }
    finally {
      if (this.syncing === operation) this.syncing = null;
      if (!this.sharedEnabled && this.options.stateDir) await unlink(sharedCacheFile(this.options.stateDir)).catch(() => {});
    }
  }
}

export function failedExtensionReceipt(intent, error) {
  const errorCode = ['EXTENSIONS_CATALOG_CHANGED', 'EXTENSIONS_CHANGED'].includes(error?.code) ? 'catalog_changed'
    : error?.code === 'EXTENSIONS_UNSUPPORTED' ? 'unsupported' : error?.code === 'EXTENSIONS_UNAVAILABLE' ? 'unavailable' : 'unconfirmed';
  return { catalog_version: intent.catalog_version, extension_ids: [...intent.extension_ids], state: 'failed', error_code: errorCode };
}
