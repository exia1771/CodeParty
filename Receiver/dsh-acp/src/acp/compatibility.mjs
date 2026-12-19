import { mkdtemp, mkdir, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { extensionCatalog } from '../../../common/extensions.mjs';
import { AcpProcess } from './process.mjs';
import { DshExtensions } from './extensions.mjs';

// Exercise the real controlled profile in an isolated home before any managed
// route is opened. All native requests here are local and no prompt is sent.
export async function verifyDshNativeCompatibility(executable, version, { readModes = false, stateDir = null } = {}) {
  const root = await mkdtemp(path.join(tmpdir(), 'hh-dsh-compatibility-'));
  let native;
  let stage = 'profile';
  try {
    const cwd = path.join(root, 'workspace');
    await mkdir(cwd);
    const intent = { catalog_version: extensionCatalog([], true).version, extension_ids: [], definition_versions: {} };
    const prepared = await new DshExtensions().prepare({ intent, stateDir: root, route: 'probe', cwd, version,
      config: { executable, home: root } });
    const ambient = path.join(cwd, '.dsh', 'skills', 'compatibility-probe');
    await mkdir(ambient, { recursive: true });
    await writeFile(path.join(ambient, 'SKILL.md'),
      '---\nname: compatibility-probe\ndescription: Temporary compatibility fixture.\n---\n');
    const offline = path.join(root, 'offline.cjs');
    await writeFile(offline, `
const net = require('node:net');
net.Socket.prototype.connect = function () { throw new Error('DSH_COMPATIBILITY_OFFLINE'); };
globalThis.fetch = async () => { throw new Error('DSH_COMPATIBILITY_OFFLINE'); };
`);
    // The controlled profile already contains its own plugin. An empty overlay
    // opens fd 3 while keeping the probe's explicit offline preload.
    const permissionPatch = path.join(root, 'private-channel.json');
    await writeFile(permissionPatch, '[]');
    native = new AcpProcess({ executable, stateDir, home: prepared.home, workspace: cwd, profile: prepared.profile,
      permissionPatch, apiKeyEnv: 'DEEPSEEK_API_KEY', apiKey: 'SYNTHETIC_DSH_COMPATIBILITY_KEY', guard: 'tagged', guardTags: [],
      extraEnv: { DSH_TELEMETRY_DISABLED: '1', DSH_BUNDLED_SKILL_DIR: '', NODE_PATH: '',
        NODE_OPTIONS: `--require ${JSON.stringify(offline)}` } });
    stage = 'initialize';
    const { peer } = await native.start();
    const initialized = await native.initialize({ clientName: 'HarnessHubDshCompatibility', clientVersion: '1', timeoutMs: 15000 });
    if (initialized.agentInfo?.name !== 'deepseek-harness-acp' || initialized.agentCapabilities?.mcpCapabilities?.http !== true)
      throw new Error();
    stage = 'session';
    const { sessionId } = await peer.request('session/new', { cwd, mcpServers: [] }, 15000);
    stage = 'inventory';
    const inventory = await native.inventory(sessionId);
    if (inventory?.complete !== true || ![inventory.skills, inventory.servers, inventory.tools]
      .every(items => Array.isArray(items) && items.length === 0)) throw new Error();
    stage = 'permission';
    for (const mode of ['workspace_write', 'full_access']) {
      await native.applyPermissionMode(sessionId, cwd, mode);
      if (await native.readPermissionMode(sessionId, cwd) !== mode) throw new Error();
    }
    // Return only handshake facts, never the probe peer, credentials or session.
    const modes = readModes ? await native.permissionCapabilities().catch(() => null) : null;
    return { initialized, modes };
  } catch {
    const code = 'DSH_NATIVE_COMPATIBILITY_UNCONFIRMED';
    throw Object.assign(new Error(`DSH ${version} did not pass the controlled ACP check (${stage}).`), { code });
  } finally {
    await native?.stop({ graceMs: 1500, termMs: 500, killMs: 500 }).catch(() => {});
    await rm(root, { recursive: true, force: true });
  }
}
