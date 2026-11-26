// No prompts, real credentials or Hub connections: inspect ACP options in disposable HOME.
import { spawn } from 'node:child_process';
import { mkdtemp, realpath, rm, writeFile } from 'node:fs/promises';
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { AcpPeer } from '../../src/native/peer.mjs';
import { NativeRuntime } from '../../src/native/runtime.mjs';

const [executable, evidenceFile] = process.argv.slice(2);
if (!executable) throw new Error('Expected agy executable');
const home = await mkdtemp(path.join(os.tmpdir(), 'hh-agy-model-levels-'));
let child, peer;
const options = result => result?.configOptions?.filter(option => ['model', 'thought_level'].includes(option.id));
try {
  child = spawn(executable, ['acp', '--stdio', '--disable-telemetry', '--gemini-dir', path.join(home, '.gemini'),
    '--app-data-dir', 'antigravity-cli', '--cloud_code_endpoint', 'http://127.0.0.1:9', '--log-file', path.join(home, 'agy.log')], {
    cwd: home, env: { HOME: home, PATH: process.env.PATH, GEMINI_API_KEY: 'synthetic-catalog-key',
      GOOGLE_GEMINI_BASE_URL: 'http://127.0.0.1:9', HTTP_PROXY: 'http://127.0.0.1:9', HTTPS_PROXY: 'http://127.0.0.1:9' },
    stdio: ['pipe', 'pipe', 'pipe'],
  });
  child.stderr.resume();
  peer = new AcpPeer(child.stdout, child.stdin);
  child.on('exit', () => peer.close());
  peer.on('request', (_frame, respond) => respond({ outcome: { outcome: 'cancelled' } }));
  const init = await peer.request('initialize', { protocolVersion: 1, clientInfo: { name: 'hh-model-levels', version: '1' }, clientCapabilities: {} }, 10000);
  await peer.request('authenticate', { methodId: 'gemini-api-key', _meta: { apiKey: 'synthetic-catalog-key' } }, 10000);
  const session = await peer.request('session/new', { cwd: home, mcpServers: [] }, 10000);
  const evidence = { version: init.agentInfo?.version, modelRequests: 0,
    models: session.models, initialOptions: options(session) };
  const runtime = new NativeRuntime({});
  runtime.catalog = session.models.availableModels;
  runtime.configOptions = session.configOptions;
  evidence.importedHydrogen = runtime.modelCatalog().find(model => /hydrogen/i.test(model.model_id));
  assert.deepEqual(evidence.importedHydrogen.reasoning_efforts, ['low', 'medium', 'high', 'xhigh']);
  const hydrogen = session.configOptions?.find(option => option.id === 'model')?.options?.find(option => /hydrogen/i.test(option.value))?.value;
  if (hydrogen) {
    const switched = await peer.request('session/set_config_option', { sessionId: session.sessionId, configId: 'model', value: hydrogen }, 10000);
    evidence.hydrogenOptions = options(switched);
    const xhigh = await peer.request('session/set_config_option', { sessionId: session.sessionId, configId: 'thought_level', value: 'xhigh' }, 10000);
    evidence.xhighOptions = options(xhigh);
    assert.equal(evidence.xhighOptions.find(option => option.id === 'thought_level').currentValue, 'xhigh');
    try {
      const extra = await peer.request('session/set_config_option', { sessionId: session.sessionId, configId: 'thought_level', value: 'extra' }, 10000);
      evidence.extraOptions = options(extra);
    } catch (error) { evidence.extraErrorCode = error.code; }
  }
  assert.equal(evidence.extraErrorCode, -32602);
  if (evidenceFile) await writeFile(evidenceFile, JSON.stringify(evidence, null, 2) + '\n');
  console.log(JSON.stringify({ version: evidence.version, modelRequests: 0,
    importedHydrogen: evidence.importedHydrogen, xhighAccepted: true, literalExtraRejected: true }));
  await peer.request('session/close', { sessionId: session.sessionId }, 5000);
} finally {
  peer?.close();
  child?.kill('SIGTERM');
  if (path.dirname(await realpath(home)) !== await realpath(os.tmpdir())) throw new Error('Unexpected temporary boundary');
  await rm(home, { recursive: true, force: true });
}
