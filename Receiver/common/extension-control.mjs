import { readFile, unlink } from 'node:fs/promises';
import { extensionCatalog, extensionFault, extensionConfigVersion, loadExtensionDefinitions, extensionSecretNames } from './extensions.mjs';
import { normalizeSharedMcp, sharedDefinitions, writeSharedMcpCache, readSharedMcpAuthStamp, sharedCacheFile } from './shared-mcp.mjs';

export class ExtensionControl {
  constructor(definitions = [], options = {}) {
    this.localDefinitions = definitions;
    this.definitions = definitions;
    this.options = options;
    this.sharedEnabled = false;
    this.skillRequestsSupported = options.skillRequestsSupported === true;
    this.sharedMcp = [];
    this.connectorId = null;
    this.sharedTeamId = null;
    this.enabled = false;
    this.scope = null;
    this.exclusive = false;
    this.synced = false;
    this.epoch = 0;
    this.syncing = null;
  }
  get catalog() { return extensionCatalog(this.definitions, this.exclusive); }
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
  configure(enabled, scope, exclusive = false, sharedEnabled = false) {
    if (this.enabled !== enabled || this.scope !== scope || this.exclusive !== exclusive || this.sharedEnabled !== sharedEnabled) {
      if (this.scope !== scope || this.sharedEnabled && !sharedEnabled) {
        this.sharedMcp = [];
        this.connectorId = null;
        this.sharedTeamId = null;
        this.definitions = this.localDefinitions;
        this.options.onChange?.(this.definitions);
      }
      this.enabled = enabled; this.scope = scope; this.exclusive = exclusive;
      this.sharedEnabled = sharedEnabled;
      this.synced = false; this.epoch++;
    }
  }
  async sync({ hub, instanceId, renew }) {
    if (!this.sharedEnabled && this.options.stateDir) await unlink(sharedCacheFile(this.options.stateDir)).catch(() => {});
    if (!this.enabled) return;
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
          ...(this.sharedEnabled ? { include_shared_mcp: true } : {}) });
        if (this.epoch !== epoch || result?.receiver_instance_id !== instanceId || result?.catalog?.version !== catalog.version
          || result.catalog.exclusive_selection !== catalog.exclusive_selection || typeof result.connector_id !== 'string'
          || result.connector_id.length !== 36 || !/^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i.test(result.connector_id) || result.online !== true
          || this.connectorId && this.connectorId !== result.connector_id) throw extensionFault('EXTENSIONS_UNCONFIRMED');
        this.connectorId = result.connector_id;
        if (this.sharedEnabled) {
          let bindings = this.options.bindings ?? {}, protectedNames = this.options.protectedNames ?? [];
          if (this.options.configFile) {
            const config = JSON.parse(await readFile(this.options.configFile, 'utf8'));
            bindings = config.shared_mcp_bindings ?? {};
            protectedNames = [...this.options.protectedNames ?? [], config.hub?.token_env, config.hub?.credential_env];
          }
          if (!Array.isArray(result.shared_mcp)) throw extensionFault('EXTENSIONS_UNCONFIRMED');
          const shared = normalizeSharedMcp(result.shared_mcp, { teamId: this.sharedTeamId });
          const allowed = shared.filter(item => { try { normalizeSharedMcp([item], { protectedNames }); return true; } catch { return false; } });
          const next = await loadExtensionDefinitions([...this.localDefinitions,
            ...sharedDefinitions(allowed, bindings, { windowsNative: this.options.windowsNative, protectedNames })]);
          extensionSecretNames(next, protectedNames);
          if (this.epoch !== epoch) throw extensionFault('EXTENSIONS_UNCONFIRMED');
          this.sharedMcp = shared;
          this.sharedTeamId ??= shared[0]?.team_id ?? null;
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
