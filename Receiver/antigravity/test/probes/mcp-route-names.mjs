// Optional no-model probe: node mcp-route-names.mjs /absolute/path/to/agy.
// Uses a synthetic API key and temporary HOME; no Hub connection or tool execution.
import assert from 'node:assert/strict';
import { mkdtemp, readdir, realpath, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import { NativeRuntime } from '../../src/native/runtime.mjs';

if (process.argv[2] === '--serve') {
  const lines = createInterface({ input: process.stdin });
  lines.on('line', line => {
    const message = JSON.parse(line);
    let result;
    if (message.method === 'initialize') result = { protocolVersion: '2024-11-05', capabilities: { tools: {} },
      serverInfo: { name: 'synthetic-name-probe', version: '1' } };
    else if (message.method === 'tools/list') result = { tools: [{ name: 'attachments_send', description: 'Synthetic tool; never called.',
      inputSchema: { type: 'object', properties: {} } }] };
    else if (message.method === 'ping') result = {};
    else if (message.method === 'tools/call') throw new Error('Unexpected tool execution');
    else if (message.id !== undefined) process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: message.id,
      error: { code: -32601, message: 'Synthetic method unavailable' } }) + '\n');
    if (result) process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: message.id, result }) + '\n');
  });
} else {
  const home = await mkdtemp(path.join(os.tmpdir(), 'harnesshub-agy-mcp-names-'));
  const runtime = new NativeRuntime({ executable: process.argv[2], home, workspace: home,
    apiKey: 'synthetic-offline-key', writeMcpConfig: false });
  const sessions = [];
  try {
    await runtime.start();
    const script = fileURLToPath(import.meta.url);
    const exactNames = [`harnesshub_local_${Buffer.alloc(16, 0xaa).toString('base64url')}`,
      `harnesshub_local_${Buffer.alloc(16, 0xbb).toString('base64url')}`];
    for (const [name, variant] of [['harnesshub_local', 'a'], ['harnesshub_local', 'b'],
      ...exactNames.map((name, index) => [name, String(index)])]) {
      const result = await runtime.peer.request('session/new', { cwd: home, mcpServers: [
        { type: 'stdio', name, command: process.execPath, args: [script, '--serve', variant] }
      ] }, 30000);
      sessions.push(result.sessionId);
    }
    const cache = path.join(home, '.gemini', 'antigravity-cli', 'mcp');
    let names = [];
    for (let attempt = 0; attempt < 30; attempt++) {
      names = await readdir(cache).catch(() => []);
      if (exactNames.every(name => names.includes(name))) break;
      await delay(100);
    }
    for (const name of exactNames) assert.ok(names.includes(name), 'Unique configured name was changed');
    assert.ok(names.includes('harnesshub_local'));
    assert.ok(names.some(name => /^harnesshub_local_[0-9a-f]{8}$/.test(name)), 'Repeated server specs did not receive collision aliases');
    process.stdout.write(JSON.stringify({ nativeVersion: runtime.agentInfo?.version, promptCalls: 0, toolCalls: 0,
      exactUniqueNamesPreserved: true, repeatedNameCollisionObserved: true, cacheNames: names }) + '\n');
  } finally {
    for (const sessionId of sessions) await runtime.peer?.request('session/close', { sessionId }, 10000).catch(() => {});
    await runtime.stop();
    assert.equal(path.dirname(await realpath(home)), await realpath(os.tmpdir()));
    await rm(home, { recursive: true, force: true });
  }
}
