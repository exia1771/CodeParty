import path from 'node:path';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, readFile, writeFile, lstat, readdir, realpath, rename, unlink } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { extensionCatalog, selectExtensions, nativeExtensionName, extensionFault, loadExtensionDefinitions } from '../../../common/extensions.mjs';
import { resolveDshPlugin } from '../command-review.mjs';
import { preparePermissionProfile } from './permission-profile.mjs';

const INVENTORY_PLUGIN = fileURLToPath(new URL('./extension-inventory.mjs', import.meta.url));
const FLUSH_PLUGIN = fileURLToPath(new URL('./projection-flush.mjs', import.meta.url));
const SESSION_STATS_PLUGIN = '@deepseek-ai/dsh-session-stats';
const equal = (left, right) => JSON.stringify([...left].sort()) === JSON.stringify([...right].sort());
const digest = value => createHash('sha256').update(JSON.stringify(value)).digest('hex');

// Eligibility to try the controlled profile. The runtime probes new releases
// before advertising it, and verifies the actual inventory of every route.
export function supportsDshExtensions(version) {
  if (process.platform !== 'linux') return false;
  if (version === '0.2.1-rc.2') return true;
  const parts = /^(\d+)\.(\d+)\.(\d+)(?:[-+][\w.+-]+)?$/.exec(version ?? '');
  if (!parts) return false;
  const [major, minor, patch] = parts.slice(1).map(Number);
  return major > 0 || minor > 2 || minor === 2 && patch >= 2;
}

// Native persistence belongs to DSH_HOME, not to the Hub workspace generation.
// Older receiver state only saved the native ID. Locate that ID in our own private
// homes without opening a history file (or searching the user's ordinary DSH home).
export async function sessionExtensionHome(stateDir, sessionId) {
  if (!/^[a-f0-9-]{36}$/i.test(sessionId ?? '')) return null;
  const root = path.join(stateDir, 'extension-sessions');
  const dirs = await readdir(root, { withFileTypes: true }).catch(error => {
    if (error.code === 'ENOENT') return []; throw error;
  });
  let found = null;
  for (const dir of dirs) {
    if (!dir.isDirectory() || !/^[a-f0-9]{64}$/.test(dir.name)) continue;
    const home = path.join(root, dir.name);
    const projects = await readdir(path.join(home, 'sessions'), { withFileTypes: true }).catch(error => {
      if (error.code === 'ENOENT') return []; throw error;
    });
    for (const project of projects) {
      if (!project.isDirectory()) continue;
      const info = await lstat(path.join(home, 'sessions', project.name, sessionId)).catch(error => {
        if (error.code === 'ENOENT') return null; throw error;
      });
      if (!info?.isDirectory()) continue;
      if (found && found !== home) throw extensionFault('EXTENSIONS_UNCONFIRMED');
      found = home;
    }
  }
  return found;
}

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
  }
  else throw extensionFault('EXTENSIONS_UNAVAILABLE');
}

export class DshExtensions {
  constructor(definitions = []) { this.definitions = definitions; }
  async prepare({ intent, stateDir, route, config, version, cwd, resumeSessionId = null, requireExistingHome = false, environment = process.env, allowDynamicExtensions = false }) {
    if (!supportsDshExtensions(version)) throw extensionFault('EXTENSIONS_UNSUPPORTED');
    const selected = selectExtensions(this.definitions, intent, extensionCatalog(this.definitions, true).version);
    await this.checkSelected(selected);
    const previous = await sessionExtensionHome(stateDir, resumeSessionId);
    if (requireExistingHome && !previous) return null;
    const home = previous ?? path.join(stateDir, 'extension-sessions', digest(route));
    const snapshot = digest(selected.map(item => [item.extension_id, item.definition_version]).sort());
    let manifest;
    try { manifest = JSON.parse(await readFile(path.join(home, 'extensions.json'), 'utf8')); }
    catch (error) { if (error.code !== 'ENOENT') throw extensionFault('EXTENSIONS_UNCONFIRMED'); }
    const manifestMatches = manifest && manifest.snapshot === snapshot && typeof manifest.root === 'string'
      && /^imported-skills-[a-f0-9-]{36}$/.test(manifest.root) && Array.isArray(manifest.skills);
    if (requireExistingHome && !manifestMatches) return null;
    if (manifest && !manifestMatches) {
      if (!allowDynamicExtensions) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');
      manifest = null;
    }
    const skillRoot = path.join(home, manifest?.root ?? `imported-skills-${randomUUID()}`);
    const skills = [];
    if (!manifest) {
      await mkdir(skillRoot, { recursive: true, mode: 0o700 });
      for (const item of selected.filter(item => item.kind === 'skill')) {
        const target = path.join(skillRoot, nativeExtensionName(item.extension_id));
        await copyTree(path.dirname(item.skill.path), target);
        skills.push(await realpath(path.join(target, 'SKILL.md')));
      }
      await this.checkSelected(selected);
      const staged = await loadExtensionDefinitions(selected.filter(item => item.kind === 'skill').map((item, index) => ({
        ...item, skill: { path: skills[index] } })));
      manifest = { snapshot, root: path.basename(skillRoot), skills, staged };
      if (allowDynamicExtensions) {
        const tempManifest = path.join(home, `extensions.json.${randomUUID()}.tmp`);
        await writeFile(tempManifest, JSON.stringify(manifest), { mode: 0o600 });
        await rename(tempManifest, path.join(home, 'extensions.json'));
      } else {
        await writeFile(path.join(home, 'extensions.json'), JSON.stringify(manifest), { mode: 0o600, flag: 'wx' });
      }
    } else {
      for (const skill of manifest.skills) {
        if (typeof skill !== 'string' || path.relative(skillRoot, skill).startsWith('..') || !path.isAbsolute(skill)) throw extensionFault('EXTENSIONS_UNCONFIRMED');
        skills.push(await realpath(skill));
      }
      if (!Array.isArray(manifest.staged) || manifest.staged.length !== skills.length) throw extensionFault('EXTENSIONS_UNCONFIRMED');
      await this.checkSelected(manifest.staged);
    }
    // A route owns its home, profile and persistence; no global/plugin profile is inherited.
    const { dir: profile } = await preparePermissionProfile(home);
    // Resolve from the installed DSH tree: the profile itself has no node_modules.
    const statsPlugin = await resolveDshPlugin(config.executable, SESSION_STATS_PLUGIN) ?? SESSION_STATS_PLUGIN;
    const patch = [{ id: 'skill-filesystem', config: { includeDefaultRoots: false, customSkillDirs: [skillRoot], watch: false } },
      { id: 'session-telemetry-otel', disabled: true },
      { insert: [
        { id: 'harnesshub-extension-inventory', name: INVENTORY_PLUGIN },
        // sessionStats is DSH's own per-step decode fold; the flush bridge publishes it on
        // assistant/message instead of waiting for the cache's 5 s write-behind.
        { id: 'session-stats', name: statsPlugin },
        { id: 'harnesshub-projection-flush', name: FLUSH_PLUGIN },
      ] }];
    await writeFile(path.join(profile, 'cordis.patch.yml'), JSON.stringify(patch), { mode: 0o600 });
    // Preserve the instance's provider routes and locally stored native credentials.
    // These local files never enter a selection receipt, model tool or diagnostics.
    for (const file of ['settings.yaml', '.credentials.yaml']) {
      try { await writeFile(path.join(home, file), await readFile(path.join(config.home, file)), { mode: 0o600 }); }
      catch (error) {
        if (error.code !== 'ENOENT') throw extensionFault('EXTENSIONS_UNAVAILABLE');
        try { await unlink(path.join(home, file)); }
        catch (removed) { if (removed.code !== 'ENOENT') throw extensionFault('EXTENSIONS_UNAVAILABLE'); }
      }
    }
    const servers = [];
    for (const item of selected.filter(item => item.kind === 'mcp')) {
      const value = item.mcp;
      const variable = name => {
        if (!environment[name]) throw extensionFault('EXTENSIONS_UNAVAILABLE');
        return environment[name];
      };
      const name = nativeExtensionName(item.extension_id);
      if (value.transport === 'http') {
        const headers = Object.entries(value.headers_env ?? {}).map(([name, reference]) => ({ name, value: variable(reference) }));
        if (value.bearer_token_env) headers.push({ name: 'Authorization', value: `Bearer ${variable(value.bearer_token_env)}` });
        servers.push({ type: 'http', name, url: value.url, headers });
      } else {
        if (!value.command) throw extensionFault('EXTENSIONS_UNAVAILABLE');
        servers.push({ name, command: value.command, args: value.args, env: Object.entries(value.env ?? {}).map(([name, reference]) => ({ name, value: variable(reference) })) });
      }
    }
    return { home, profile: 'harnesshub', cwd, selected, staged: manifest.staged, servers, skills,
      intent: { catalog_version: intent.catalog_version, extension_ids: [...intent.extension_ids] },
      fingerprint: null };
  }
  async checkSelected(selected) {
    const current = await loadExtensionDefinitions(selected);
    if (current.some(item => item.definition_version !== selected.find(value => value.extension_id === item.extension_id)?.definition_version)) throw extensionFault('EXTENSIONS_CATALOG_CHANGED');
  }
  async verify(process, sessionId, state, intent = null, builtinServers = ['HarnessHub'], { prefetchedInventory = null } = {}) {
    if (intent) selectExtensions(this.definitions, intent, extensionCatalog(this.definitions, true).version);
    await this.checkSelected(state.selected);
    await this.checkSelected(state.staged);
    const inventory = prefetchedInventory ?? await process.inventory(sessionId);
    // Match the receiver-owned servers actually supplied at session open as well as
    // the selected extensions. The attachment bridge is a built-in MCP too.
    const names = [...builtinServers, ...state.servers.map(server => server.name)];
    if (inventory?.complete !== true || !Array.isArray(inventory.skills) || !Array.isArray(inventory.tools)
      || !Array.isArray(inventory.servers) || !equal(inventory.servers, names)
      || !equal(inventory.skills.map(skill => skill.path), state.skills)
      || inventory.skills.some(skill => skill.provider !== 'filesystem')
      || !inventory.tools.some(tool => tool.startsWith('mcp__HarnessHub__'))
      || inventory.tools.some(tool => !names.some(name => tool.startsWith(`mcp__${name}__`)))) throw extensionFault('EXTENSIONS_UNCONFIRMED');
    const fingerprint = digest(inventory);
    if (state.fingerprint && state.fingerprint !== fingerprint) throw extensionFault('EXTENSIONS_CHANGED');
    state.fingerprint = fingerprint;
    return { ...state.intent, state: 'applied' };
  }
}
