// Local extension definitions contain environment-variable references, never credentials.
import { createHash, randomUUID } from 'node:crypto';
import { open, readFile, rename, unlink, readdir, lstat } from 'node:fs/promises';
import path from 'node:path';

export const extensionFault = (code = 'EXTENSIONS_INVALID') => Object.assign(new Error(code), { code, status: 400 });
const plain = value => value && typeof value === 'object' && !Array.isArray(value);
const keys = (value, allowed) => plain(value) && Object.keys(value).every(key => allowed.includes(key));
const text = (value, max, empty = false) => typeof value === 'string' && value.length <= max && (empty || value.trim().length > 0)
  && value.isWellFormed() && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
const envName = value => text(value, 128) && /^[A-Za-z_][A-Za-z0-9_]{0,127}$/.test(value);
const absolute = value => text(value, 4096) && (path.isAbsolute(value) || path.win32.isAbsolute(value));
// Accept either the SKILL.md file (old configs) or its directory; both normalize to the file.
const skillFile = value => {
  // A receiver can only read its own OS path shape: reject a foreign Windows path on POSIX.
  if (!(process.platform === 'win32' ? path.win32.isAbsolute(value ?? '') : path.isAbsolute(value ?? ''))) return null;
  const slashed = value.replaceAll('\\', '/');
  if (path.posix.basename(slashed) === 'SKILL.md') return value;
  // path.win32.isAbsolute('/x') is true, so only drive/UNC forms use the Windows join.
  const joined = /^[A-Za-z]:[\\/]/.test(value) || value.startsWith('\\\\')
    ? path.win32.join(value, 'SKILL.md') : path.posix.join(slashed, 'SKILL.md');
  return joined;
};
const invalid = () => { throw extensionFault(); };
const reservedReferences = new Set(['HARNESSHUB_TOKEN', 'HARNESSHUB_RECEIVER_CREDENTIAL', 'HARNESSHUB_CODEX_TOKEN',
  'HARNESSHUB_CLAUDE_TOKEN', 'CLAUDE_CONFIG_DIR', 'CLAUDE_CODE_OAUTH_TOKEN', 'CODEX_HOME', 'DSH_HOME', 'WSLENV', 'PATH', 'HOME', 'USERPROFILE', 'NODE_OPTIONS', 'NODE_PATH', 'SHELL', 'COMSPEC', 'SYSTEMROOT']);
const referencesOf = item => item.kind === 'mcp' ? [item.mcp.bearer_token_env,
  ...Object.values(item.mcp.headers_env ?? {}), ...Object.values(item.mcp.env ?? {})].filter(Boolean) : [];

function references(value = {}) {
  if (!plain(value) || Object.keys(value).length > 64) invalid();
  const result = {};
  for (const key of Object.keys(value).sort()) {
    if (!envName(key) || !envName(value[key])) invalid();
    result[key] = value[key];
  }
  return result;
}

export function normalizeExtensions(items = []) {
  if (!Array.isArray(items) || items.length > 128) invalid();
  const seen = new Set();
  return items.map(item => {
    if (!keys(item, ['extension_id', 'kind', 'display_name', 'description', 'mcp', 'skill', 'definition_version', 'shared_mcp_id', 'shared_team_id', 'shared_version', 'import_source', 'import_origin', 'import_version'])
      || !text(item.extension_id, 128) || !/^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$/.test(item.extension_id) || /^(harnesshub|hub)$/i.test(item.extension_id) || seen.has(item.extension_id)
      || !['mcp', 'skill'].includes(item.kind) || !text(item.display_name, 200)
      || item.description != null && !text(item.description, 1000, true)) invalid();
    seen.add(item.extension_id);
    // Import provenance is local-only bookkeeping: never part of the Hub catalog.
    if (item.import_source !== undefined && item.import_source !== 'native') invalid();
    if (item.import_origin !== undefined && (typeof item.import_origin !== 'string' || !/^[a-f0-9]{16}$/.test(item.import_origin))) invalid();
    if (item.import_version !== undefined && (typeof item.import_version !== 'string' || !/^[a-f0-9]{64}$/.test(item.import_version))) invalid();
    const result = { extension_id: item.extension_id, kind: item.kind, display_name: item.display_name,
      ...(item.description ? { description: item.description } : {}),
      ...(item.definition_version ? { definition_version: item.definition_version } : {}),
      ...(item.import_source === 'native' ? { import_source: 'native',
        ...(item.import_origin ? { import_origin: item.import_origin } : {}),
        ...(item.import_version ? { import_version: item.import_version } : {}) } : {}) };
    if (item.definition_version !== undefined && (!text(item.definition_version, 64) || !/^[a-f0-9]{64}$/.test(item.definition_version))) invalid();
    if (item.shared_mcp_id !== undefined) {
      if (item.kind !== 'mcp' || !text(item.shared_mcp_id, 36) || !/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(item.shared_mcp_id)
        || !text(item.shared_team_id, 36) || !/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i.test(item.shared_team_id)
        || !Number.isSafeInteger(item.shared_version) || item.shared_version < 1
        || item.extension_id !== `shared-mcp-${item.shared_mcp_id.replaceAll('-', '').toLowerCase()}-v${item.shared_version}`) invalid();
      Object.assign(result, { shared_mcp_id: item.shared_mcp_id.toLowerCase(), shared_team_id: item.shared_team_id.toLowerCase(), shared_version: item.shared_version });
    } else if (item.shared_team_id !== undefined || item.shared_version !== undefined || /^shared-mcp-/i.test(item.extension_id)) invalid();
    if (item.kind === 'skill') {
      const skillPath = item.skill && keys(item.skill, ['path']) ? skillFile(item.skill.path) : null;
      if (item.mcp !== undefined || !skillPath) invalid();
      result.skill = { path: skillPath };
    } else {
      if (item.skill !== undefined || !keys(item.mcp, ['transport', 'url', 'bearer_token_env', 'headers_env', 'command', 'args', 'env'])) invalid();
      const mcp = item.mcp;
      if (mcp.transport === 'http') {
        if (mcp.command !== undefined || mcp.args !== undefined || mcp.env !== undefined || !text(mcp.url, 4096)) invalid();
        let url;
        try { url = new URL(mcp.url); } catch { invalid(); }
        if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash
          || mcp.bearer_token_env != null && !envName(mcp.bearer_token_env)) invalid();
        const headers = mcp.headers_env ?? {};
        if (!plain(headers) || Object.keys(headers).length > 32) invalid();
        const normalized = {};
        for (const key of Object.keys(headers).sort()) {
          if (!text(key, 128) || !/^[!#$%&'*+.^_`|~0-9A-Za-z-]{1,128}$/.test(key) || !envName(headers[key])) invalid();
          normalized[key] = headers[key];
        }
        result.mcp = { transport: 'http', url: url.href.replace(/\/$/, ''),
          ...(mcp.bearer_token_env ? { bearer_token_env: mcp.bearer_token_env } : {}), headers_env: normalized };
      } else if (mcp.transport === 'stdio') {
        if (mcp.url !== undefined || mcp.bearer_token_env !== undefined || mcp.headers_env !== undefined
          || !(absolute(mcp.command) || item.shared_mcp_id && mcp.command === null) || !Array.isArray(mcp.args ?? []) || (mcp.args ?? []).length > 64
          || !(mcp.args ?? []).every(arg => text(arg, 4096, true))) invalid();
        result.mcp = { transport: 'stdio', command: mcp.command, args: [...mcp.args ?? []], env: references(mcp.env) };
      } else invalid();
      if (referencesOf(result).some(name => reservedReferences.has(name.toUpperCase()))
        || Object.keys(result.mcp.env ?? {}).some(name => reservedReferences.has(name.toUpperCase()))) invalid();
    }
    return result;
  }).sort((a, b) => a.extension_id < b.extension_id ? -1 : a.extension_id > b.extension_id ? 1 : 0);
}

export function extensionSecretNames(items, protectedNames = []) {
  const names = [...new Set(normalizeExtensions(items).flatMap(referencesOf))].sort();
  const reserved = new Set(protectedNames.filter(Boolean).map(name => name.toUpperCase()));
  if (names.some(name => reserved.has(name.toUpperCase()))) invalid();
  return names;
}

export function publicExtensionEntries(items) {
  return normalizeExtensions(items).map(({ extension_id, kind, display_name, description, definition_version, mcp }) => {
    const version = definition_version ?? (kind === 'mcp' ? createHash('sha256').update(JSON.stringify(mcp)).digest('hex') : null);
    if (!version) throw extensionFault('EXTENSIONS_UNCONFIRMED');
    return { extension_id, kind, definition_version: version, display_name, ...(description ? { description } : {}) };
  });
}

export async function loadExtensionDefinitions(items, { localOnly = false } = {}) {
  const definitions = normalizeExtensions(items);
  if (localOnly && definitions.some(item => item.shared_mcp_id)) invalid();
  for (const definition of definitions) {
    const hash = createHash('sha256');
    if (definition.kind === 'mcp') hash.update(JSON.stringify(definition.mcp));
    else {
      const directory = path.dirname(definition.skill.path);
      hash.update(definition.skill.path);
      let count = 0, bytes = 0;
      const walk = async (folder, relative = '') => {
        const info = await lstat(folder);
        if (!info.isDirectory() || info.isSymbolicLink()) throw extensionFault('EXTENSIONS_UNAVAILABLE');
        const entries = (await readdir(folder, { withFileTypes: true })).sort((a, b) => a.name < b.name ? -1 : a.name > b.name ? 1 : 0);
        for (const entry of entries) {
          if (++count > 2048 || entry.isSymbolicLink()) throw extensionFault('EXTENSIONS_UNAVAILABLE');
          const target = path.join(folder, entry.name), name = `${relative}${entry.name}`;
          if (entry.isDirectory()) await walk(target, `${name}/`);
          else if (entry.isFile()) {
            const info = await lstat(target);
            bytes += info.size;
            if (info.isSymbolicLink() || bytes > 32 * 1024 * 1024) throw extensionFault('EXTENSIONS_UNAVAILABLE');
            const content = await readFile(target);
            hash.update(`${Buffer.byteLength(name)}:${name}${content.length}:`).update(content);
          } else throw extensionFault('EXTENSIONS_UNAVAILABLE');
        }
      };
      try { await walk(directory); }
      catch { throw extensionFault('EXTENSIONS_UNAVAILABLE'); }
    }
    definition.definition_version = hash.digest('hex');
  }
  return definitions;
}

// This configuration fingerprint includes only definitions and reference names.
export function extensionConfigVersion(items) {
  return createHash('sha256').update(JSON.stringify(normalizeExtensions(items))).digest('hex');
}

export function extensionCatalog(items, exclusiveSelection = false) {
  const entries = publicExtensionEntries(items);
  const part = value => `${Buffer.byteLength(value, 'utf8')}:${value}`;
  let canonical = `receiver-extensions-v1\n${exclusiveSelection ? '1' : '0'}:${entries.length}:`;
  for (const entry of entries) canonical += [entry.extension_id, entry.kind, entry.definition_version, entry.display_name, entry.description ?? ''].map(part).join('');
  return { version: createHash('sha256').update(canonical).digest('hex'), entries, exclusive_selection: exclusiveSelection };
}

export function nativeExtensionName(id) {
  return `hhx_${createHash('sha256').update(id).digest('hex').slice(0, 24)}`;
}

/**
 * Deterministic chat-mention identity for a locally installed MCP/Skill, shared with Hub:
 * SHA-256("harnesshub:local-extension:v1:<kind>:<extension_id>"), first 16 bytes with RFC 4122
 * version 5 / variant bits set, big-endian. No local path or definition content is derivable.
 */
export function localExtensionMentionId(kind, extensionId) {
  const bytes = Buffer.from(createHash('sha256')
    .update(`harnesshub:local-extension:v1:${kind}:${extensionId}`).digest().subarray(0, 16));
  bytes[6] = (bytes[6] & 0x0f) | 0x50;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = bytes.toString('hex');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

export function selectExtensions(items, intent, version) {
  const normalized = normalizeExtensions(items);
  if (!plain(intent) || typeof intent.catalog_version !== 'string' || intent.catalog_version.length !== 64 || !/^[a-f0-9]{64}$/.test(intent.catalog_version)
    || !Array.isArray(intent.extension_ids)
    || intent.extension_ids.length > 128 || new Set(intent.extension_ids).size !== intent.extension_ids.length
    || intent.extension_ids.some(id => typeof id !== 'string')) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');
  const selected = intent.extension_ids.map(id => normalized.find(item => item.extension_id === id) ?? (() => { throw extensionFault('EXTENSIONS_CATALOG_CHANGED'); })());
  if (intent.definition_versions != null) {
    if (!plain(intent.definition_versions) || Object.keys(intent.definition_versions).length !== selected.length
      || publicExtensionEntries(selected).some(item => intent.definition_versions[item.extension_id] !== item.definition_version)) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');
  } else if (intent.catalog_version !== version) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');
  return selected;
}

export async function saveExtensions(file, items, expectedVersion) {
  const normalized = normalizeExtensions(items);
  if (normalized.some(item => item.shared_mcp_id)) invalid();
  if (typeof expectedVersion !== 'string' || expectedVersion.length !== 64 || !/^[a-f0-9]{64}$/.test(expectedVersion)) invalid();
  // Share the model-settings lock so two independent panels cannot lose edits.
  const lockFile = `${file}.settings.lock`;
  let lock;
  try { lock = await open(lockFile, 'wx', 0o600); }
  catch (error) {
    if (error.code !== 'EEXIST') throw extensionFault('EXTENSIONS_SAVE_FAILED');
    throw Object.assign(extensionFault('EXTENSIONS_CONFLICT'), { status: 409 });
  }
  const temporary = `${file}.${randomUUID()}.tmp`;
  try {
    const config = JSON.parse(await readFile(file, 'utf8'));
    extensionSecretNames(normalized, [config.hub?.token_env, config.hub?.credential_env]);
    if (extensionConfigVersion(config.extensions ?? []) !== expectedVersion) throw Object.assign(extensionFault('EXTENSIONS_CONFLICT'), { status: 409 });
    config.extensions = normalized;
    const handle = await open(temporary, 'wx', 0o600);
    try { await handle.writeFile(JSON.stringify(config, null, 2) + '\n'); await handle.sync(); }
    finally { await handle.close(); }
    await rename(temporary, file);
  } finally {
    await unlink(temporary).catch(() => {});
    await lock.close();
    await unlink(lockFile).catch(() => {});
  }
  return normalized;
}
