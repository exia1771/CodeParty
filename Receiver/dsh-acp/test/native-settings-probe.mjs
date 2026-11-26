// Opt-in native, no-prompt probe. All paths/data are temporary; the child cannot
// open a network socket and receives only a fixed fake model key.
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { AcpProcess } from '../src/acp/process.mjs';
import { applySessionSettings } from '../src/session-settings.mjs';

const executable = process.argv[2];
if (!executable || !path.isAbsolute(executable)) throw new Error('Pass an absolute DSH executable path.');
const root = await mkdtemp(path.join(os.tmpdir(), 'hh-dsh-settings-native-'));
const home = path.join(root, 'home'), workspace = path.join(root, 'workspace');
await mkdir(workspace);
const hook = path.join(root, 'offline.cjs');
await writeFile(hook, `
const net = require('node:net');
net.Socket.prototype.connect = function () { throw new Error('NATIVE_PROBE_NETWORK_DISABLED'); };
globalThis.fetch = async () => { throw new Error('NATIVE_PROBE_NETWORK_DISABLED'); };
`);
const config = { executable, home, workspace, profile: 'acp', apiKeyEnv: 'DEEPSEEK_API_KEY',
  guard: 'tagged', guardTags: [], extraEnv: { DEEPSEEK_API_KEY: 'SYNTHETIC_NATIVE_PROBE_KEY', NODE_OPTIONS: `--require ${hook}` } };
let sessionId;
let native;
const evidence = { native: 'DSH', noPrompt: true, networkDisabled: true, newConfigured: false, resumedConfigured: false, unsupportedRejected: false };
try {
  native = new AcpProcess(config);
  const { peer } = await native.start();
  const initialized = await native.initialize({ clientName: 'HarnessHubSettingsOfflineProbe', clientVersion: '0.1.0' });
  evidence.version = initialized.agentInfo?.version ?? null;
  const created = await peer.request('session/new', { cwd: workspace, mcpServers: [] }, 30000);
  sessionId = created.sessionId;
  const selected = created.configOptions.find(option => option.id === 'model')?.currentValue;
  const reasoning = created.configOptions.find(option => option.id === 'reasoning_effort');
  assert.equal(typeof selected, 'string');
  assert.ok(reasoning && reasoning.options.length > 0);
  const reasoningEffort = reasoning.options.find(option => option.value !== reasoning.currentValue)?.value ?? reasoning.currentValue;
  const pair = JSON.parse(selected);
  assert.ok(Array.isArray(pair) && pair.length === 2);
  const desired = { model: JSON.stringify(pair, null, 1), reasoningEffort };
  assert.notEqual(desired.model, selected);
  const applied = await applySessionSettings(peer, sessionId, created.configOptions, desired);
  assert.equal(applied.find(option => option.id === 'model')?.currentValue, selected);
  evidence.modelWhitespaceResolved = true;
  assert.equal(applied.find(option => option.id === 'reasoning_effort')?.currentValue, reasoningEffort);
  evidence.newConfigured = true;
  evidence.effortChanged = reasoningEffort !== reasoning.currentValue;
  await assert.rejects(applySessionSettings(peer, sessionId, applied, { model: 'SYNTHETIC_UNOFFERED_MODEL' }),
    error => error.code === 'RUNTIME_SETTINGS_INVALID');
  evidence.unsupportedRejected = true;
  await peer.request('session/close', { sessionId }, 15000);
  await native.stop();
  native = new AcpProcess(config);
  const second = await native.start();
  await native.initialize({ clientName: 'HarnessHubSettingsOfflineProbe', clientVersion: '0.1.0' });
  const resumed = await second.peer.request('session/resume', { sessionId, cwd: workspace, mcpServers: [] }, 30000);
  const restored = await applySessionSettings(second.peer, sessionId, resumed.configOptions, desired);
  assert.equal(restored.find(option => option.id === 'reasoning_effort')?.currentValue, reasoningEffort);
  evidence.resumedConfigured = true;
  await second.peer.request('session/close', { sessionId }, 15000);
  process.stdout.write(`${JSON.stringify(evidence)}\n`);
} catch (error) {
  // No native text or configuration values in probe output.
  process.stdout.write(`${JSON.stringify({ ...evidence, failed: error.code ?? error.name ?? 'FAILED' })}\n`);
  process.exitCode = 1;
} finally {
  await native?.stop().catch(() => {});
  await rm(root, { recursive: true, force: true });
}
