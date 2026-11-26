// Manual installed-DSH probe: node test/native-permission-probe.mjs /absolute/path/to/dsh
// No session/prompt, model request, account/config copy or user-home write.
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { AcpProcess } from '../src/acp/process.mjs';
import { preparePermissionProfile } from '../src/acp/permission-profile.mjs';
import { knownDshInstallation } from '../src/command-review.mjs';

const executable = process.argv[2];
if (!executable || !path.isAbsolute(executable)) throw new Error('Pass an absolute installed DSH executable path.');
const root = await mkdtemp(path.join(os.tmpdir(), 'hh-dsh-permission-native-'));
let native, stage = 'setup';
const evidence = { native: 'DSH', temporaryHomes: true, noPrompt: true, realModelCalls: 0, networkDisabled: true, profiles: [] };
try {
  evidence.installationVersion = await knownDshInstallation(executable);
  const hook = path.join(root, 'offline.cjs');
  await writeFile(hook, `
const net = require('node:net');
net.Socket.prototype.connect = function () { throw new Error('NATIVE_PROBE_NETWORK_DISABLED'); };
globalThis.fetch = async () => { throw new Error('NATIVE_PROBE_NETWORK_DISABLED'); };
`);
  const patch = path.join(root, 'native-control.patch.yml');
  await writeFile(patch, JSON.stringify([
    { id: 'session-telemetry-otel', disabled: true },
    { insert: [{ id: 'harnesshub-extension-inventory', name: fileURLToPath(new URL('../src/acp/extension-inventory.mjs', import.meta.url)) }] },
  ]));
  for (const bootstrap of [true, false]) {
    const home = path.join(root, bootstrap ? 'bootstrap-home' : 'route-home');
    const workspace = path.join(home, 'workspace');
    await mkdir(workspace, { recursive: true });
    let sessionId;
    const result = { bootstrap, nativeAutoRegistered: false, initialModesConfirmed: false,
      repeatedAutoConfirmed: false, resumedAutoConfirmed: false, officialBundlePersisted: false };
    evidence.profiles.push(result);
    for (let boot = 0; boot < 2; boot++) {
      stage = `${bootstrap ? 'bootstrap' : 'route'}-${boot}-prepare`;
      const profile = await preparePermissionProfile(home, { bootstrap });
      const manifest = JSON.parse(await readFile(path.join(profile.dir, 'package.json'), 'utf8'));
      assert.equal(manifest.dsh.profile.bundles.filter(name => name === '@deepseek-ai/dsh-experimental-auto-review').length, 1);
      native = new AcpProcess({ executable, home, workspace, profile: profile.profile, permissionPatch: patch,
        apiKeyEnv: 'DEEPSEEK_API_KEY', apiKey: 'SYNTHETIC_NATIVE_PROBE_KEY', guard: 'tagged', guardTags: [], extraEnv: {
          NODE_OPTIONS: `--require ${JSON.stringify(hook)}`, DSH_TELEMETRY_DISABLED: '1',
          HTTP_PROXY: '', HTTPS_PROXY: '', ALL_PROXY: '', NO_PROXY: '*',
        } });
      await native.start();
      await native.initialize({ clientName: 'HarnessHubPermissionOfflineProbe', clientVersion: '0.1.0' });
      stage = `${bootstrap ? 'bootstrap' : 'route'}-${boot}-native-registration`;
      const capabilities = await native.permissionCapabilities();
      assert.deepEqual(capabilities.permission_modes, ['workspace_write', 'full_access']);
      result.nativeAutoRegistered = true;
      const answer = await native.peer.request(sessionId ? 'session/resume' : 'session/new',
        { ...(sessionId ? { sessionId } : {}), cwd: workspace, mcpServers: [] }, 30000);
      sessionId ??= answer.sessionId;
      assert.equal(typeof sessionId, 'string');
      stage = `${bootstrap ? 'bootstrap' : 'route'}-${boot}-native-mode-readback`;
      // Each confirmation runs native set()/autoAdmit, flush, current(), sandbox.resolve()
      // and effectivePolicy(). It does not test the reviewer's provider/model stream.
      for (const mode of ['workspace_write', 'workspace_write', 'full_access', 'workspace_write'])
        await native.applyPermissionMode(sessionId, workspace, mode);
      if (boot === 0) { result.initialModesConfirmed = true; result.repeatedAutoConfirmed = true; }
      else { result.resumedAutoConfirmed = true; result.officialBundlePersisted = true; }
      await native.stop(); native = null;
    }
  }
  process.stdout.write(`${JSON.stringify(evidence)}\n`);
} catch (error) {
  // Never return native messages, paths, settings or model/config content.
  process.stdout.write(`${JSON.stringify({ ...evidence, stage, failed: error.code ?? error.name ?? 'FAILED' })}\n`);
  process.exitCode = 1;
} finally {
  await native?.stop().catch(() => {});
  await rm(root, { recursive: true, force: true });
}
