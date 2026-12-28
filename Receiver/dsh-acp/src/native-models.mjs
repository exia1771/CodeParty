// DSH adapter for the shared "models" capability (common/native-harness.mjs): asks DSH itself which
// model values its ACP `model` option offers, and which `reasoning_effort` values each model allows.
//
// It runs a short-lived DSH in a temporary home that mirrors the instance — the instance's own profile
// and home patch, the followed setup's overlay — so listing never adds a session to the real home.
// No prompt is sent and no model is called; the temporary home is removed afterwards.
import { copyFile, mkdir, mkdtemp, readdir, rm, symlink } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { AcpProcess } from './acp/process.mjs';

const fault = code => Object.assign(new Error(code), { code });

async function mirrorProfile(from, to) {
  await mkdir(to, { recursive: true });
  let entries = [];
  try { entries = await readdir(from, { withFileTypes: true }); } catch { return; /* DSH initializes the template */ }
  for (const entry of entries) {
    const source = path.join(from, entry.name), target = path.join(to, entry.name);
    // Out-of-tree plugins stay where pnpm installed them.
    if (entry.name === 'node_modules' && entry.isDirectory()) await symlink(source, target, process.platform === 'win32' ? 'junction' : 'dir');
    else if (entry.isFile()) await copyFile(source, target);
  }
}

function flatten(option) {
  const values = [];
  for (const entry of option?.options ?? []) {
    for (const item of 'options' in entry ? entry.options : [entry]) if (typeof item?.value === 'string') values.push({ value: item.value, name: item.name ?? null });
  }
  return values;
}

/** DSH encodes a model value as JSON ["provider","model"]; anything else keeps its raw value. */
function providerOf(value) {
  try {
    const parsed = JSON.parse(value);
    return Array.isArray(parsed) && typeof parsed[0] === 'string' ? parsed[0] : null;
  } catch { return null; }
}

export async function listNativeModels(dsh, { timeoutMs = 90000, defaultsOnly = false } = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-dsh-models-'));
  const home = path.join(root, 'home'), workspace = path.join(root, 'workspace');
  let native;
  let timedOut = false;
  const timer = setTimeout(() => {
    timedOut = true;
    native?.stop({ graceMs: 0, termMs: 1000, killMs: 1000 }).catch(() => {});
  }, timeoutMs);
  try {
    await mkdir(workspace, { recursive: true });
    await mirrorProfile(path.join(dsh.home, 'profiles', dsh.profile), path.join(home, 'profiles', dsh.profile));
    // The instance's own store too: a followed store, when present, is pointed to by the overlay instead.
    for (const file of ['cordis.patch.yml', '.credentials.yaml']) {
      await copyFile(path.join(dsh.home, file), path.join(home, file)).catch(error => { if (error.code !== 'ENOENT') throw error; });
    }
    native = new AcpProcess({ ...dsh, home, workspace, followDir: root, apiKeyOptional: true, permissionPatch: undefined, extensionInventory: false });
    const { peer } = await native.start();
    await native.initialize({ clientName: 'HarnessHubModelCatalog', clientVersion: '0.1.0' });
    const created = await peer.request('session/new', { cwd: workspace, mcpServers: [] }, 60000);
    const model = created?.configOptions?.find(option => option.id === 'model');
    if (!model) throw fault('NATIVE_MODELS_UNSUPPORTED');
    if (defaultsOnly) {
      const effort = created.configOptions.find(option => option.id === 'reasoning_effort');
      await peer.request('session/close', { sessionId: created.sessionId }, 15000).catch(() => {});
      return { model: model.currentValue, reasoningEffort: effort?.currentValue ?? null };
    }
    const models = [];
    for (const { value, name } of flatten(model)) {
      const changed = value === model.currentValue ? created : await peer.request(
        'session/set_config_option', { sessionId: created.sessionId, configId: 'model', value }, 30000);
      const effort = changed?.configOptions?.find(option => option.id === 'reasoning_effort');
      models.push({ model_id: value, display_name: name ?? value, provider: providerOf(value),
        reasoning_efforts: flatten(effort).map(item => item.value), current: value === model.currentValue });
    }
    await peer.request('session/close', { sessionId: created.sessionId }, 15000).catch(() => {});
    return { models };
  } catch (error) {
    if (timedOut || error.code === 'TIMEOUT') throw fault('NATIVE_MODELS_TIMEOUT');
    throw error;
  } finally {
    clearTimeout(timer);
    await native?.stop().catch(() => {});
    await rm(root, { recursive: true, force: true });
  }
}
