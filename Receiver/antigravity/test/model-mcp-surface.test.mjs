import assert from 'node:assert/strict';
import { chmod, mkdtemp, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { Connector } from '../../common/connector.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';

const FAKE_AGY = `#!/usr/bin/env node
import { createInterface } from 'node:readline';
const rl = createInterface({ input: process.stdin });
rl.on('line', line => {
  if (!line.trim()) return;
  const frame = JSON.parse(line);
  if (frame.method === 'initialize') {
    process.stdout.write(JSON.stringify({
      jsonrpc: '2.0',
      id: frame.id,
      result: { protocolVersion: 1, agentInfo: { name: 'antigravity', version: '1.5.19' }, agentCapabilities: {} },
    }) + '\\n');
    return;
  }
  if (frame.method === 'session/new') {
    process.stdout.write(JSON.stringify({
      jsonrpc: '2.0',
      id: frame.id,
      result: { sessionId: 'agy-s1', configOptions: [] },
    }) + '\\n');
    return;
  }
  if ('id' in frame) {
    process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: frame.id, result: {} }) + '\\n');
  }
});
`;

test('Antigravity keeps conservative A2 legacy /mcp registration, never hot-rewrites mcp_config.json, and keeps Stage A full prompt fallback', async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'hh-agy-a2-'));
  const home = path.join(dir, 'agy-home');
  const workspace = path.join(dir, 'workspace');
  const fakeBin = path.join(dir, 'fake-agy.mjs');
  await writeFile(fakeBin, FAKE_AGY, { mode: 0o755 });
  await chmod(fakeBin, 0o755);

  const runtime = new NativeRuntime({
    executable: fakeBin,
    home,
    workspace,
    token: 'synthetic-token',
    hubUrl: 'http://127.0.0.1:5617/',
    log: { info() {}, warn() {}, error() {}, debug() {} },
  });
  t.after(async () => {
    await runtime.stop().catch(() => {});
    await rm(dir, { recursive: true, force: true });
  });

  // Hub advertises both model_mcp_surface and tool_help before start().
  runtime.setEntries({ model_mcp_surface: true, tool_help: true });
  await runtime.start();
  const initialPid = runtime.child?.pid;
  assert.ok(initialPid, 'real child process must start');

  const mcpFile = path.join(home, '.gemini', 'config', 'mcp_config.json');
  const firstRaw = await readFile(mcpFile, 'utf8');
  const firstConfig = JSON.parse(firstRaw);
  const firstStat = await stat(mcpFile);
  assert.equal(firstConfig.mcpServers.harnesshub.url, 'http://127.0.0.1:5617/mcp', 'Antigravity A2 must stay on legacy /mcp');
  assert.equal(firstConfig.mcpServers.harnesshub.headers.Authorization, 'Bearer synthetic-token');
  if (process.platform !== 'win32') {
    assert.equal(firstStat.mode & 0o777, 0o600);
  }

  // Flipping entries after start() must never modify mcp_config.json or restart agy.
  runtime.setEntries({ model_mcp_surface: false, tool_help: false });
  runtime.setEntries({ model_mcp_surface: true, tool_help: true });
  assert.equal(runtime.child?.pid, initialPid);
  assert.equal(await readFile(mcpFile, 'utf8'), firstRaw);
  assert.equal((await stat(mcpFile)).mtimeMs, firstStat.mtimeMs);

  // Stage A full prompt fallback remains intact (no fake hasTool confirmation).
  assert.notEqual(typeof runtime.hasTool, 'function');
  const self = { toolHelpProtocol: true, current: () => true, runtime };
  assert.equal(await Connector.prototype.routeHasToolHelp.call(self, {
    threadId: 'agy-s1',
    binding: { workspace: { generation: 1 } },
  }), false);
});
