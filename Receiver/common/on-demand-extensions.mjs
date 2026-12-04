// On-demand extension activation & lifecycle manager for Receiver.
// Strictly separates:
// 1) Local installation/bundle cache (idempotent per (hubInstanceId, connectorId, kind, id, definition_version))
// 2) Per-native-session registration state (every new native session must genuinely register & verify)
// Zero MCPs are installed, configured, or connected on create/toggle/sync/start/reconnect/session-open.
import { createHash } from 'node:crypto';
import { extensionCatalog, loadExtensionDefinitions, nativeExtensionName } from './extensions.mjs';
import { readContentLoadedSkill, stageSharedSkillBundle, verifyStagedSkillCache, skillCacheEntryDir, skillCacheScopeDir } from './shared-skills.mjs';

const mcpReferencesOf = mcp => [mcp.bearer_token_env, ...Object.values(mcp.headers_env ?? {}), ...Object.values(mcp.env ?? {})].filter(Boolean);

/** Checks whether a resolved MCP definition has usable local command binding and local secret env references. */
export function checkMcpLocalPrerequisites(definition, env = process.env) {
  const mcp = definition?.mcp;
  if (!mcp) return { ok: false, code: 'unavailable', reason: 'MCP 定义缺失' };
  if (mcp.transport === 'stdio' && !mcp.command) {
    return { ok: false, code: 'missing_binding', reason: '本机尚未绑定该 stdio MCP 的可执行程序路径' };
  }
  const refs = mcpReferencesOf(mcp);
  const missing = refs.filter(name => typeof env?.[name] !== 'string' || !env[name]);
  if (missing.length > 0) {
    return { ok: false, code: 'missing_secret', reason: `本机缺少必需的环境变量凭据（共 ${missing.length} 项）` };
  }
  return { ok: true };
}

export class OnDemandExtensionManager {
  constructor({ extensions, stateDir = null, env = () => process.env } = {}) {
    this.extensions = extensions;
    this.stateDir = stateDir;
    this.getEnv = typeof env === 'function' ? env : () => env;
    /** Idempotent machine-level cache keys: `${scope}:${kind}:${id}:${definition_version}` -> prepared record */
    this.preparedCache = new Map();
    /** Per-native-session registration state: threadId -> { mcps: Map<id, entry>, skills: Map<id, entry>, directorySignature: string|null } */
    this.sessions = new Map();
  }

  sessionOf(threadId) {
    if (!threadId) return null;
    let state = this.sessions.get(threadId);
    if (!state) {
      state = { mcps: new Map(), skills: new Map(), directorySignature: null };
      this.sessions.set(threadId, state);
    }
    return state;
  }

  forgetSession(threadId) {
    if (threadId) this.sessions.delete(threadId);
  }

  /** Lightweight model-facing catalog metadata only (no secrets, no connection defs, no SKILL.md bodies). */
  formatDirectoryMetadata(threadId) {
    const entries = this.extensions.enabledCatalogMetadata();
    const signature = createHash('sha256').update(JSON.stringify(entries)).digest('hex');
    const session = this.sessionOf(threadId);
    if (session && session.directorySignature === signature) return null;
    if (session) session.directorySignature = signature;
    if (entries.length === 0) return null;
    const lines = ['[可用扩展目录（仅元数据，按需加载；未显式 @ 时不会预装或启动 MCP；若任务确需使用，可调用本地 extension_activate(kind, id, definition_version) 登记在回合边界挂载）]'];
    for (const item of entries) {
      const desc = item.description ? ` — ${item.description}` : '';
      const def = item.definition_version ? `, def=${item.definition_version}` : '';
      lines.push(`- [${item.kind.toUpperCase()}] ${item.display_name} (id=${item.id}, v${item.version}${def})${desc}`);
    }
    return lines.join('\n');
  }

  /**
   * Idempotently prepares an MCP definition locally on first actual demand (never called on sync/startup/toggle).
   * Reuses the prepared machine cache whenever (hubInstanceId, connectorId, mcp_id, definition_version) matches,
   * even if toggling enabled/disabled bumped row version / extension_id. Per-session registration is still verified separately.
   */
  prepareMcpLocally({ hubInstanceId, connectorId, target }) {
    const defVersion = target.item.definition_version ?? createHash('sha256').update(JSON.stringify(target.definition.mcp)).digest('hex');
    const cacheKey = `${hubInstanceId ?? ''}:${connectorId ?? ''}:mcp:${target.item.mcp_id}:${defVersion}`;
    const prereq = checkMcpLocalPrerequisites(target.definition, this.getEnv());
    if (!prereq.ok) return prereq;
    const cached = this.preparedCache.get(cacheKey);
    if (cached) {
      return {
        ok: true,
        reusedCache: true,
        kind: 'mcp',
        id: target.item.mcp_id,
        version: target.item.version,
        extension_id: target.item.extension_id,
        definitionVersion: defVersion,
        definition: target.definition,
        nativeName: nativeExtensionName(target.item.extension_id),
      };
    }
    const prepared = {
      kind: 'mcp',
      id: target.item.mcp_id,
      version: target.item.version,
      extension_id: target.item.extension_id,
      definitionVersion: defVersion,
      definition: target.definition,
      nativeName: nativeExtensionName(target.item.extension_id),
    };
    this.preparedCache.set(cacheKey, prepared);
    return { ok: true, reusedCache: false, ...prepared };
  }

  /**
   * Idempotently fetches (on demand) and stages a Hub-managed Skill bundle locally, verifying SHA-256 and path safety.
   */
  async prepareSkillLocally({ hub, instanceId, hubInstanceId, connectorId, target }) {
    if (!this.stateDir) return { ok: false, code: 'unavailable', reason: '接收端未配置本地缓存目录' };
    const { skill_id: skillId, version, definition_version: defVersion, extension_id: extensionId } = target.item;
    const cacheRoot = skillCacheScopeDir({ stateDir: this.stateDir, hubInstanceId, connectorId });
    const entryDir = skillCacheEntryDir({ stateDir: this.stateDir, hubInstanceId, connectorId, skillId, definitionVersion: defVersion });
    const cachedDisk = await verifyStagedSkillCache(entryDir, defVersion, { cacheRoot });
    if (cachedDisk) {
      return {
        ok: true,
        reusedCache: true,
        kind: 'skill',
        id: skillId,
        version,
        extension_id: extensionId,
        definitionVersion: defVersion,
        staged: { ...cachedDisk, skill: target.item },
        definition: {
          extension_id: extensionId,
          kind: 'skill',
          display_name: target.item.display_name,
          ...(target.item.description ? { description: target.item.description } : {}),
          skill: { path: cachedDisk.skillMdPath },
        },
      };
    }
    let bundle;
    try {
      bundle = await hub.get(`/api/v1/receiver-shared-skills/${skillId}/bundle?version=${version}&receiver_instance_id=${encodeURIComponent(instanceId)}`);
    } catch (error) {
      return { ok: false, code: error?.status === 404 ? 'disabled' : error?.status === 409 ? 'version_mismatch' : 'unavailable', reason: '无法从 Hub 获取该 Skill 包' };
    }
    try {
      const staged = await stageSharedSkillBundle({
        stateDir: this.stateDir,
        hubInstanceId,
        connectorId,
        bundle,
        expectedSkillId: skillId,
        expectedVersion: version,
        expectedDefinitionVersion: defVersion,
      });
      return {
        ok: true,
        reusedCache: staged.reused === true,
        kind: 'skill',
        id: skillId,
        version,
        extension_id: extensionId,
        definitionVersion: defVersion,
        staged,
        definition: {
          extension_id: extensionId,
          kind: 'skill',
          display_name: target.item.display_name,
          ...(target.item.description ? { description: target.item.description } : {}),
          skill: { path: staged.skillMdPath },
        },
      };
    } catch (error) {
      return { ok: false, code: error?.code ?? 'unconfirmed', reason: 'Skill 包校验或安全落盘失败' };
    }
  }

  /**
   * Computes which mounted extensions in a native session are now disabled, deleted, or changed version
   * so they are blocked/removed BEFORE the next new turn (while in-flight turns wind down safely).
   */
  findStaleMounted(threadId) {
    const session = this.sessions.get(threadId);
    if (!session) return { changed: false, keepMcps: [], keepSkills: [], removed: [] };
    const keepMcps = [];
    const keepSkills = [];
    const removed = [];
    for (const [id, entry] of session.mcps.entries()) {
      const resolved = this.extensions.resolveUnifiedTarget('mcp', id, { definitionVersion: entry.definitionVersion });
      if (resolved.ok) keepMcps.push(entry);
      else removed.push({ kind: 'mcp', id, reason: resolved.code, entry });
    }
    for (const [id, entry] of session.skills.entries()) {
      const resolved = this.extensions.resolveUnifiedTarget('skill', id, { definitionVersion: entry.definitionVersion });
      if (resolved.ok) keepSkills.push(entry);
      else removed.push({ kind: 'skill', id, reason: resolved.code, entry });
    }
    return { changed: removed.length > 0, keepMcps, keepSkills, removed };
  }

  /**
   * Returns the deduplicated union of the base catalog definitions plus every active session's mounted
   * definitions and the pending target session's entries, so updating a shared runtime for Route A never
   * drops definitions still in use by Route B.
   */
  managedUnionDefinitions(extraEntries = []) {
    const byId = new Map();
    for (const def of this.extensions?.definitions ?? []) {
      if (def?.extension_id) byId.set(def.extension_id, def);
    }
    for (const session of this.sessions.values()) {
      for (const entry of session.mcps.values()) {
        if (entry?.definition?.extension_id) byId.set(entry.definition.extension_id, entry.definition);
      }
      for (const entry of session.skills.values()) {
        if (entry?.mode === 'native' && entry?.definition?.extension_id) byId.set(entry.definition.extension_id, entry.definition);
      }
    }
    for (const entry of extraEntries) {
      if (entry?.definition?.extension_id) byId.set(entry.definition.extension_id, entry.definition);
    }
    return [...byId.values()];
  }

  /**
   * Builds a verified native extension intent (strictly scoped to `mountedEntries`) alongside the
   * managed union of definitions across all active sessions so shared runtimes remain multi-session safe.
   */
  async buildNativeSelection(mountedEntries) {
    const unionRaw = this.managedUnionDefinitions(mountedEntries);
    const definitions = await loadExtensionDefinitions(unionRaw);
    const catalog = extensionCatalog(definitions, true);
    const entryById = new Map(catalog.entries.map(item => [item.extension_id, item]));
    const extension_ids = [...new Set(mountedEntries.map(entry => entry.definition.extension_id))].sort();
    const definition_versions = Object.fromEntries(
      extension_ids.map(id => [id, entryById.get(id)?.definition_version]).filter(([, v]) => Boolean(v)),
    );
    return {
      definitions,
      intent: { catalog_version: catalog.version, extension_ids, definition_versions },
    };
  }

  /**
   * Prepares explicit `@mcp` / `@skill` message mentions before submitting a native turn.
   * Calls `applyNativeSelection({ definitions, intent, mountedEntries })` only when the native session's
   * registered set actually needs to change (idempotent when already registered in this threadId!).
   */
  async prepareForMessage({
    threadId,
    mentions = [],
    hub,
    instanceId,
    hubInstanceId,
    connectorId,
    nativeSupported = false,
    supportsContentLoadedSkill = false,
    applyNativeSelection = null,
    canReconfigureSafely = () => ({ ok: true }),
  }) {
    const session = this.sessionOf(threadId);
    const stale = this.findStaleMounted(threadId);
    const results = [];
    const contentLoadedSkills = [];
    let needsNativeUpdate = stale.changed;

    // Start from still-valid mounted entries in this session.
    const nextMcps = new Map(stale.keepMcps.map(entry => [entry.id, entry]));
    const nextSkills = new Map(stale.keepSkills.map(entry => [entry.id, entry]));

    for (const mention of mentions ?? []) {
      const kind = mention?.kind;
      const id = mention?.id?.toLowerCase?.();
      const version = mention?.version;
      const defVersion = mention?.definition_version ?? null;
      const target = this.extensions.resolveUnifiedTarget(kind, id, { version, definitionVersion: defVersion });
      if (!target.ok) {
        results.push({ kind, id, display_name: mention?.display_name ?? id, status: 'unavailable', code: target.code });
        continue;
      }

      if (kind === 'mcp') {
        const prepared = this.prepareMcpLocally({ hubInstanceId, connectorId, target });
        if (!prepared.ok) {
          results.push({ kind, id, display_name: target.item.display_name, status: 'failed', code: prepared.code, reason: prepared.reason });
          continue;
        }
        const existing = nextMcps.get(id);
        if (existing && existing.definitionVersion === prepared.definitionVersion && existing.extension_id === prepared.extension_id) {
          results.push({ kind, id, display_name: target.item.display_name, status: 'registered', reusedSession: true, reusedCache: true, nativeName: existing.nativeName });
          continue;
        }
        if (!nativeSupported || !applyNativeSelection) {
          results.push({ kind, id, display_name: target.item.display_name, status: 'unsupported', code: 'unsupported', reason: '当前 Harness 不支持该 MCP 的原生注册或隔离验证' });
          continue;
        }
        nextMcps.set(id, prepared);
        needsNativeUpdate = true;
        results.push({ kind, id, display_name: target.item.display_name, status: 'pending_mount', reusedCache: prepared.reusedCache, nativeName: prepared.nativeName });
      } else if (kind === 'skill') {
        if (target.local) {
          // A locally installed Skill already lives on this machine; nothing to fetch or stage.
          const localId = target.item.skill_id;
          const existing = nextSkills.get(localId);
          if (nativeSupported && applyNativeSelection) {
            if (existing && existing.definitionVersion === target.item.definition_version && existing.mode === 'native') {
              results.push({ kind, id, display_name: target.item.display_name, status: 'registered', mode: 'native', reusedSession: true });
              continue;
            }
            nextSkills.set(localId, { kind: 'skill', id: localId, version: 1, extension_id: target.item.extension_id,
              definitionVersion: target.item.definition_version, definition: target.definition, local: true, mode: 'native' });
            needsNativeUpdate = true;
            results.push({ kind, id, display_name: target.item.display_name, status: 'pending_mount', mode: 'native', local: true });
          } else {
            results.push({ kind, id, display_name: target.item.display_name, status: 'unsupported', code: 'unsupported',
              reason: '当前 Harness 不支持该本地 Skill 的原生注册' });
          }
          continue;
        }
        const prepared = await this.prepareSkillLocally({ hub, instanceId, hubInstanceId, connectorId, target });
        if (!prepared.ok) {
          results.push({ kind, id, display_name: target.item.display_name, status: 'failed', code: prepared.code, reason: prepared.reason });
          continue;
        }
        const existing = nextSkills.get(id);
        if (nativeSupported && applyNativeSelection) {
          if (existing && existing.definitionVersion === prepared.definitionVersion && existing.mode === 'native') {
            results.push({ kind, id, display_name: target.item.display_name, status: 'registered', mode: 'native', reusedSession: true, reusedCache: true });
            continue;
          }
          nextSkills.set(id, { ...prepared, mode: 'native' });
          needsNativeUpdate = true;
          results.push({ kind, id, display_name: target.item.display_name, status: 'pending_mount', mode: 'native', reusedCache: prepared.reusedCache });
        } else if (supportsContentLoadedSkill) {
          const loaded = await readContentLoadedSkill(prepared.staged);
          nextSkills.set(id, { ...prepared, mode: 'content_loaded' });
          contentLoadedSkills.push({ item: target.item, ...loaded });
          results.push({
            kind, id, display_name: target.item.display_name,
            status: 'content_loaded', mode: 'content_loaded', nativeRegistered: false,
            reusedCache: prepared.reusedCache,
          });
        } else {
          results.push({ kind, id, display_name: target.item.display_name, status: 'unsupported', code: 'unsupported', reason: '当前 Harness 不支持该 Skill 加载' });
        }
      }
    }

    if (needsNativeUpdate && applyNativeSelection) {
      const safe = canReconfigureSafely();
      if (!safe?.ok) {
        return {
          ok: false,
          deferred: true,
          code: safe?.code ?? 'busy',
          reason: safe?.reason ?? '当前会话存在未完成后台任务或不可安全重配状态，已延期未强杀',
          results,
          contentLoadedSkills,
          removed: stale.removed,
        };
      }
      const nativeEntries = [
        ...nextMcps.values(),
        ...[...nextSkills.values()].filter(entry => entry.mode === 'native'),
      ];
      try {
        const selection = await this.buildNativeSelection(nativeEntries);
        const appliedThreadId = await applyNativeSelection({ ...selection, mountedEntries: nativeEntries });
        const targetThreadId = typeof appliedThreadId === 'string' && appliedThreadId ? appliedThreadId : threadId;
        if (targetThreadId !== threadId) this.forgetSession(threadId);
        const targetSession = this.sessionOf(targetThreadId);
        if (targetSession) {
          targetSession.mcps = nextMcps;
          targetSession.skills = nextSkills;
        }
        for (const item of results) {
          if (item.status === 'pending_mount') item.status = 'registered';
        }
      } catch (error) {
        for (const item of results) {
          if (item.status === 'pending_mount') {
            item.status = 'failed';
            item.code = error?.code ?? 'native_rejected';
            item.reason = '原生会话注册或清单验证失败';
          }
        }
        return { ok: false, code: error?.code ?? 'native_rejected', nativeError: error, results, contentLoadedSkills, removed: stale.removed };
      }
    } else if (session) {
      session.mcps = nextMcps;
      session.skills = nextSkills;
    }

    return { ok: true, results, contentLoadedSkills, removed: stale.removed, nativeUpdated: needsNativeUpdate };
  }
}

/** Formats explicit @extension preparation results (and any content-loaded Skills for Antigravity) for the turn prompt. */
export function formatExplicitExtensionPrompt({ results = [], contentLoadedSkills = [] }) {
  const blocks = [];
  if (results.length > 0) {
    const lines = ['[本条消息显式 @ 的扩展状态（由接收端真实核验，禁止伪称未注册项已就绪）]'];
    for (const item of results) {
      if (item.status === 'registered') {
        lines.push(`- [${item.kind.toUpperCase()}] ${item.display_name}: 已原生注册并验证可用${item.nativeName ? `（native=${item.nativeName}）` : ''}`);
      } else if (item.status === 'content_loaded') {
        lines.push(`- [SKILL] ${item.display_name}: 已按需校验中央包并加载正文内容（非原生注册；相对资源路径见下方）`);
      } else {
        lines.push(`- [${item.kind.toUpperCase()}] ${item.display_name}: 不可用（status=${item.status}, code=${item.code ?? 'unavailable'}${item.reason ? `，${item.reason}` : ''}）`);
      }
    }
    blocks.push(lines.join('\n'));
  }
  for (const loaded of contentLoadedSkills) {
    const resourceNote = loaded.relativeFiles.length > 0
      ? `\n已校验相对资源目录：${loaded.filesRoot}\n相对文件：${loaded.relativeFiles.join(', ')}`
      : '';
    blocks.push(`[按需内容加载 Skill（非原生注册）：${loaded.item.display_name} · v${loaded.item.version}]${resourceNote}\n\n${loaded.body}`);
  }
  return blocks.length > 0 ? blocks.join('\n\n') : null;
}
