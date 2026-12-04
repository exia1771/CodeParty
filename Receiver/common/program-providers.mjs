// The registry contains only implemented Receiver integrations. A new Receiver
// supplies its own versioned program-management.mjs and registers that module;
// the generic manager needs no new list of Harness names or official packages.
import { realpath } from 'node:fs/promises';
import { msg, normalizeLang } from './locale.mjs';
import codex from '../codex-app-server/program-management.mjs';
import dsh from '../dsh-acp/program-management.mjs';
import claude from '../claude-code/program-management.mjs';
import antigravity from '../antigravity/program-management.mjs';
import minimax from '../minimax-code/program-management.mjs';

const providers = [];
const byIntegration = new Map();
const byHarness = new Map();
const bySettingsSection = new Map();
const PACKAGE_NAME = /^(?:@[a-z0-9][a-z0-9._-]*\/)?[a-z0-9][a-z0-9._-]*$/;
const KEY = /^[a-z0-9][a-z0-9-]{0,79}$/;
const EXACT_VERSION = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$/;

const validKey = value => typeof value === 'string' && value === value.trim() && KEY.test(value);
const validPackage = value => typeof value === 'string' && value === value.trim() && value.length <= 214 && PACKAGE_NAME.test(value);
const validLabel = value => typeof value === 'string' && value.trim().length > 0 && value.length <= 160 && !/[\u0000-\u001f\u007f]/.test(value);

export function isProgramDownloadVersion(value) {
  return typeof value === 'string' && value === value.trim() && value.length <= 128 && EXACT_VERSION.test(value);
}

function validOfficialUrl(value) {
  if (typeof value !== 'string' || value !== value.trim() || !/^https:\/\//i.test(value) || /[\s\u0000-\u001f\u007f]/.test(value)) return false;
  try {
    const url = new URL(value);
    return url.protocol === 'https:' && !!url.hostname && !url.username && !url.password;
  } catch { return false; }
}

// Sources in one component are alternatives; distinct components can be fetched
// separately. A pin applies to a download only, not to the update allowlist.
function normalizeDownload(source, displayName) {
  if (!source || typeof source !== 'object' || !validKey(source.id) || !validLabel(source.label)) return null;
  const component_id = source.component_id === undefined ? 'program' : source.component_id;
  const component_label = source.component_label === undefined ? displayName : source.component_label;
  const component_optional = source.component_optional === undefined ? false : source.component_optional;
  if (!validKey(component_id) || !validLabel(component_label) || typeof component_optional !== 'boolean') return null;
  const normalized = { id: source.id, label: source.label.trim(), kind: source.kind,
    component_id, component_label: component_label.trim(), component_optional };
  if (source.kind === 'npm-package' && validPackage(source.package_name) && source.url == null &&
      (source.version === undefined || isProgramDownloadVersion(source.version))) {
    normalized.package_name = source.package_name;
    if (source.version !== undefined) normalized.version = source.version;
  } else if (source.kind === 'official-page' && validOfficialUrl(source.url) && source.package_name == null && source.version === undefined) {
    normalized.url = source.url;
  } else return null;
  return normalized;
}

/** Validate before exposing fixed sources. Registry errors fail fast; projections omit ambiguous groups/sources. */
export function normalizeProgramDownloads(value, displayName, { strict = false } = {}) {
  const normalized = [];
  const ids = new Set(), duplicates = new Set();
  const groups = new Map(), conflicts = new Set();
  for (const item of Array.isArray(value) ? value : []) {
    const source = normalizeDownload(item, displayName);
    if (!source) {
      if (strict) throw new Error('Invalid Receiver download source.');
      continue;
    }
    if (ids.has(source.id)) duplicates.add(source.id);
    ids.add(source.id);
    const group = groups.get(source.component_id);
    if (group && (group.component_label !== source.component_label || group.component_optional !== source.component_optional))
      conflicts.add(source.component_id);
    else groups.set(source.component_id, source);
    normalized.push(source);
  }
  if (strict && (duplicates.size || conflicts.size)) throw new Error('Ambiguous Receiver download sources or components.');
  return normalized.filter(source => !duplicates.has(source.id) && !conflicts.has(source.component_id));
}

for (const declared of [codex, dsh, claude, antigravity, minimax]) {
  const provider = { ...declared };
  if (provider.version !== 1 || typeof provider.integration !== 'string' || !KEY.test(provider.integration) ||
      typeof provider.harness !== 'string' || !KEY.test(provider.harness) ||
      !validLabel(provider.display_name) ||
      (provider.settings_section !== undefined && (typeof provider.settings_section !== 'string' || !KEY.test(provider.settings_section))) ||
      !Array.isArray(provider.platforms) || !provider.platforms.length ||
      (provider.resolve_executable !== undefined && typeof provider.resolve_executable !== 'function') ||
      !Array.isArray(provider.downloads) || !Array.isArray(provider.update_sources) ||
      byIntegration.has(provider.integration) || byHarness.has(provider.harness) ||
      bySettingsSection.has(provider.settings_section ?? provider.harness)) throw new Error('Invalid Receiver program provider v1.');
  provider.downloads = Object.freeze(normalizeProgramDownloads(provider.downloads, provider.display_name, { strict: true }).map(source => Object.freeze(source)));
  for (const update of provider.update_sources) {
    // Adapter metadata is versioned with each Receiver; v1 currently knows npm.
    if (update.source !== 'npm-global' || update.adapter !== 'npm' || typeof update.package_name !== 'string' || !PACKAGE_NAME.test(update.package_name) ||
        !provider.downloads.some(download => download.kind === 'npm-package' && download.package_name === update.package_name))
      throw new Error('Invalid Receiver update source.');
  }
  providers.push(Object.freeze(provider));
  byIntegration.set(provider.integration, provider);
  byHarness.set(provider.harness, provider);
  bySettingsSection.set(provider.settings_section ?? provider.harness, provider);
}

export function programProviderForHarness(harness) { return byHarness.get(harness) ?? null; }

/** Provider whose settings/config section is `section` (equal to harness unless declared). */
export function programProviderForSettingsSection(section) { return bySettingsSection.get(section) ?? null; }

// npm entry points can be named simply bin.js, and a PATH launcher may be a symlink.
// Leave unrecognized local wrappers available for explicit configuration.
const EN_DOWNLOAD_LABELS = {
  npm: 'NPM package',
  'agent-sdk': 'NPM SDK package',
  cli: 'Official CLI setup',
  'codex-app-server:official': 'Official releases',
  'dsh-acp:official': 'Official releases',
  'claude-code:official': 'Official setup guide',
  'antigravity:official': 'Official downloads',
  'minimax-code:official': 'Official repository and setup',
};

function localizedDownload(integration, source, lang) {
  const copy = { ...source };
  if (normalizeLang(lang) === 'en') {
    copy.label = EN_DOWNLOAD_LABELS[`${integration}:${source.id}`] ?? EN_DOWNLOAD_LABELS[source.id] ?? copy.label;
  }
  return copy;
}

export async function programPathMismatch(harness, file, { lang = null } = {}) {
  const expected = byHarness.get(harness);
  if (!expected) return null;
  const resolved = await realpath(file).catch(() => file);
  for (const entry of new Set([resolved, file])) {
    const normalized = entry.replaceAll('\\', '/').toLowerCase();
    const command = normalized.split('/').at(-1).replace(/\.(?:exe|cmd|m?js|cjs|ps1)$/, '');
    const owner = providers.find(provider => provider !== expected && (
      command === (provider.harness === 'antigravity' ? 'agy' : provider.harness) ||
      provider.downloads.some(source => source.package_name && normalized.includes('/node_modules/' + source.package_name + '/'))
    ));
    if (owner) {
      return msg(
        `所选路径属于 ${owner.display_name}，请为 ${expected.integration} 选择 ${expected.display_name} 的程序路径。`,
        `The selected path belongs to ${owner.display_name}; choose the ${expected.display_name} program path for ${expected.integration}.`,
        lang,
      );
    }
  }
  return null;
}
export function programProviderForIntegration(integration, { platform = process.platform } = {}) {
  const provider = byIntegration.get(integration);
  return provider?.platforms.includes(platform) ? provider : null;
}
export function allProgramIntegrationNames(platform = process.platform) {
  return providers.filter(provider => provider.platforms.includes(platform)).map(provider => provider.integration);
}

/** Provider-owned read-only resolution only; never falls back to the configured string. */
export async function providerResolvedExecutable(integration, config, options) {
  const provider = programProviderForIntegration(integration, options);
  if (!provider) return null;
  const section = config?.[provider.settings_section ?? provider.harness];
  return await provider.resolve_executable?.(section) ?? null;
}

/** The Receiver owns any special fallback for its native program. No app names in the UI. */
export async function resolveProgramExecutable(integration, config, options) {
  const provider = programProviderForIntegration(integration, options);
  if (!provider) return null;
  const section = config?.[provider.settings_section ?? provider.harness];
  const configured = typeof section?.executable === 'string' && section.executable ? section.executable : null;
  // Receiver-specific resolution must also be able to resolve a moved configured
  // entry, not only supply a fallback when the configuration is empty.
  return await provider.resolve_executable?.(section) ?? configured;
}

/** UI passes its actual describe().integrations; an empty/unknown set offers nothing. */
export function listProgramProviders(integrationNames, { platform = process.platform, lang = null } = {}) {
  if (!Array.isArray(integrationNames)) return [];
  const allowed = new Set(integrationNames);
  return providers.filter(provider => allowed.has(provider.integration) && provider.platforms.includes(platform))
    .map(({ integration, harness, display_name, downloads, update_sources }) => ({ integration, harness, display_name,
      downloads: downloads.map(source => localizedDownload(integration, source, lang)),
      update_sources: update_sources.map(source => ({ ...source })) }));
}

export function officialNpmUpdatePackage(harness, packageName) {
  return programProviderForHarness(harness)?.update_sources.some(source => source.source === 'npm-global' &&
    source.adapter === 'npm' && source.package_name === packageName) === true;
}
