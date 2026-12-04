// Local Skill / MCP catalog and shared-MCP bindings as editable forms, and back.
import type { ExtensionDefinition, Extensions, SharedMcp } from '../types.ts';
import type { DraftKind } from './draft.ts';
import { langMsg, type Lang } from './i18n.ts';
import { rowKey } from './settings.ts';

export interface Pair { key: string; name: string; value: string }
export interface ExtensionRow {
  key: string;
  extension_id: string; display_name: string; description: string;
  kind: 'mcp' | 'skill';
  transport: 'http' | 'stdio';
  url: string; bearer_token_env: string; headers: Pair[];
  command: string; args: string[]; env: Pair[];
  skillPath: string;
  // Local-only import provenance, preserved so editing another row does not drop the claim.
  importSource: 'native' | '';
  importOrigin: string;
  importVersion: string;
}
export type ImportedDefinition = ExtensionDefinition & {
  import_source?: 'native'; import_origin?: string; import_version?: string;
};
export interface ExtensionsForm { rows: ExtensionRow[] }

const pairs = (record: Record<string, string> | undefined): Pair[] =>
  Object.entries(record ?? {}).map(([name, value]) => ({ key: rowKey(), name, value }));
const record = (list: Pair[]) => Object.fromEntries(list.filter(pair => pair.name.trim()).map(pair => [pair.name.trim(), pair.value.trim()]));

export function newExtensionRow(kind: 'mcp' | 'skill' = 'skill'): ExtensionRow {
  return { key: rowKey(), extension_id: '', display_name: '', description: '', kind, transport: 'http',
    url: '', bearer_token_env: '', headers: [], command: '', args: [], env: [], skillPath: '',
    importSource: '', importOrigin: '', importVersion: '' };
}

export function definitionToRow(definition: ImportedDefinition): ExtensionRow {
  const row = newExtensionRow(definition.kind);
  row.extension_id = definition.extension_id;
  row.display_name = definition.display_name;
  row.description = definition.description ?? '';
  row.importSource = definition.import_source === 'native' ? 'native' : '';
  row.importOrigin = definition.import_origin ?? '';
  row.importVersion = definition.import_version ?? '';
  if (definition.kind === 'skill') row.skillPath = definition.skill?.path ?? '';
  const mcp = definition.mcp;
  if (mcp?.transport === 'http') {
    row.transport = 'http';
    row.url = mcp.url;
    row.bearer_token_env = mcp.bearer_token_env ?? '';
    row.headers = pairs(mcp.headers_env);
  } else if (mcp?.transport === 'stdio') {
    row.transport = 'stdio';
    row.command = mcp.command ?? '';
    row.args = [...mcp.args ?? []];
    row.env = pairs(mcp.env);
  }
  return row;
}

export function rowToDefinition(row: ExtensionRow): ImportedDefinition {
  const base: ImportedDefinition = {
    extension_id: row.extension_id.trim(), display_name: row.display_name.trim(), kind: row.kind,
    ...(row.description.trim() ? { description: row.description.trim() } : {}),
    ...(row.importSource === 'native' ? { import_source: 'native' as const,
      ...(row.importOrigin ? { import_origin: row.importOrigin } : {}),
      ...(row.importVersion ? { import_version: row.importVersion } : {}) } : {}),
  };
  if (row.kind === 'skill') return { ...base, skill: { path: row.skillPath.trim() } };
  if (row.transport === 'http') {
    return { ...base, mcp: { transport: 'http', url: row.url.trim(),
      ...(row.bearer_token_env.trim() ? { bearer_token_env: row.bearer_token_env.trim() } : {}), headers_env: record(row.headers) } };
  }
  return { ...base, mcp: { transport: 'stdio', command: row.command.trim(), args: [...row.args], env: record(row.env) } };
}

export const extensionsToForm = (config: Extensions | null): ExtensionsForm => ({ rows: (config?.definitions ?? []).map(definitionToRow) });
export const formToDefinitions = (form: ExtensionsForm) => form.rows.map(rowToDefinition);

export const extensionsKind: DraftKind<Extensions | null, ExtensionsForm> = {
  version: config => config?.version ?? null,
  toForm: extensionsToForm,
};

const ENV = /^[A-Za-z_][A-Za-z0-9_]{0,127}$/;
const HEADER = /^[!#$%&'*+.^_`|~0-9A-Za-z-]{1,128}$/;
const ID = /^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$/;
const absolute = (value: string) => value.startsWith('/') || /^[A-Za-z]:[\\/]/.test(value) || value.startsWith('\\\\');

/** Problems per row key, so each row can point at its own mistakes. */
export function extensionProblems(form: ExtensionsForm, lang: Lang = 'zh-CN'): Map<string, string[]> {
  const result = new Map<string, string[]>();
  const seen = new Set<string>();
  for (const row of form.rows) {
    const list: string[] = [];
    const id = row.extension_id.trim();
    if (!ID.test(id)) list.push(langMsg('ID 用字母或数字开头，只含字母、数字、. _ -', 'ID must start with a letter or digit and only contain letters, digits, ., _, -', lang));
    else if (/^(harnesshub|hub)$/i.test(id) || /^shared-mcp-/i.test(id)) list.push(langMsg('这个 ID 是保留名', 'This ID is reserved', lang));
    else if (seen.has(id)) list.push(langMsg('ID 重复', 'Duplicate ID', lang));
    seen.add(id);
    if (!row.display_name.trim()) list.push(langMsg('名称不能为空', 'Name cannot be empty', lang));
    if (row.kind === 'skill') {
      if (!absolute(row.skillPath.trim())) list.push(langMsg('Skill 目录或 SKILL.md 要写绝对路径', 'Skill directory or SKILL.md must be an absolute path', lang));
    } else if (row.transport === 'http') {
      try {
        const url = new URL(row.url.trim());
        if (!['http:', 'https:'].includes(url.protocol)) list.push(langMsg('服务地址只能是 http(s)', 'Endpoint URL must use http or https', lang));
        if (url.username || url.password || url.search || url.hash) list.push(langMsg('服务地址不能带账号、查询串或 #', 'Endpoint URL cannot contain credentials, query strings, or #', lang));
      } catch { list.push(langMsg('服务地址不是有效网址', 'Endpoint URL is invalid', lang)); }
      if (row.bearer_token_env.trim() && !ENV.test(row.bearer_token_env.trim())) list.push(langMsg('凭据变量名只能含字母、数字、_', 'Credential variable name must match [A-Za-z_][A-Za-z0-9_]*', lang));
      for (const pair of row.headers) {
        if (!pair.name.trim()) continue;
        if (!HEADER.test(pair.name.trim())) list.push(langMsg(`请求头名 ${pair.name} 无效`, `Invalid header name ${pair.name}`, lang));
        if (!ENV.test(pair.value.trim())) list.push(langMsg(`请求头 ${pair.name} 要填环境变量名，不是值`, `Header ${pair.name} expects an env variable name, not a value`, lang));
      }
    } else {
      if (!absolute(row.command.trim())) list.push(langMsg('程序要写绝对路径', 'Program path must be absolute', lang));
      for (const pair of row.env) {
        if (!pair.name.trim()) continue;
        if (!ENV.test(pair.name.trim()) || !ENV.test(pair.value.trim())) list.push(langMsg(`环境变量 ${pair.name} 两边都要是变量名`, `Env mapping ${pair.name} must use variable names on both sides`, lang));
      }
    }
    if (list.length) result.set(row.key, list);
  }
  return result;
}

export function jsonToExtensionsForm(text: string, lang: Lang = 'zh-CN'): { form?: ExtensionsForm; error?: string } {
  let value: unknown;
  try { value = JSON.parse(text); } catch (error) { return { error: langMsg(`JSON 格式有误：${(error as Error).message}`, `Invalid JSON: ${(error as Error).message}`, lang) }; }
  if (!Array.isArray(value)) return { error: langMsg('顶层应是数组：[{ "extension_id", "display_name", "kind", … }]', 'Top-level value must be an array: [{ "extension_id", "display_name", "kind", … }]', lang) };
  if (!value.every(item => item && typeof item === 'object' && ['mcp', 'skill'].includes(item.kind))) return { error: langMsg('每一项都要有 kind："skill" 或 "mcp"', 'Each entry must set kind: "skill" or "mcp"', lang) };
  return { form: { rows: (value as ExtensionDefinition[]).map(definitionToRow) } };
}

// ----- shared MCP bindings ---------------------------------------------------------------------
export interface BindingsForm { bindings: Record<string, string> }

/** Shared entries can change without the bindings version changing; compare the whole thing. */
export const bindingsKind: DraftKind<SharedMcp | null, BindingsForm> = {
  version: shared => shared ? JSON.stringify(shared) : null,
  toForm: shared => ({ bindings: { ...shared?.bindings ?? {} } }),
};

/** Bindings to save: untouched originals stay, emptied fields are removed. */
export function bindingsToSave(shared: SharedMcp, form: BindingsForm): Record<string, string> {
  const result: Record<string, string> = { ...shared.bindings };
  for (const entry of shared.entries) {
    if (entry.mcp.transport !== 'stdio') continue;
    const value = (form.bindings[entry.mcp_id] ?? '').trim();
    if (value) result[entry.mcp_id] = value; else delete result[entry.mcp_id];
  }
  return result;
}
