// Reusable fixture for real Codex app-server extension probes. Isolated temp HOME/state,
// synthetic offline model provider, local synthetic HTTP/stdio MCP. No model turn, no Hub,
// no real credentials.
import { createServer } from 'node:http';
import { mkdtemp, mkdir, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { NativeRuntime } from '../../src/native/runtime.mjs';

export async function createCodexFixture(t) {
  const executable = process.env.CODEX_BIN;
  if (!executable || !path.isAbsolute(executable)) {
    throw new Error('Set CODEX_BIN to the absolute installed codex executable.');
  }
  const root = await mkdtemp(path.join(tmpdir(), 'hhx-codex-fixture-'));
  const home = path.join(root, 'home');
  const workspace = path.join(root, 'workspace');
  const skillsRoot = path.join(root, 'skills');
  await mkdir(home); await mkdir(workspace); await mkdir(skillsRoot);
  await writeFile(path.join(home, 'config.toml'), [
    'model_provider = "probe_fixture"', 'model = "synthetic-model"',
    '[model_providers.probe_fixture]', 'name = "Offline extension fixture"',
    'base_url = "http://127.0.0.1:1/v1"', 'wire_api = "responses"', 'requires_openai_auth = false', '',
  ].join('\n'));
  const stdioScript = path.join(root, 'stdio-mcp.mjs');
  await writeFile(stdioScript, `import { createInterface } from 'node:readline';
const send = (id, result) => process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\\n');
createInterface({ input: process.stdin }).on('line', line => {
  const m = JSON.parse(line);
  if (m.method === 'initialize') send(m.id, { protocolVersion: m.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'probe-stdio', version: '1' } });
  else if (m.method === 'tools/list') send(m.id, { tools: [{ name: 'stdio_tool', description: 'Synthetic.', inputSchema: { type: 'object', properties: {} } }] });
  else if (m.method === 'resources/list') send(m.id, { resources: [] });
  else if (m.method === 'resources/templates/list') send(m.id, { resourceTemplates: [] });
  else if (m.id !== undefined) send(m.id, {});
});
`);
  const mcpCalls = [];
  const server = createServer(async (request, response) => {
    if (request.method !== 'POST') { response.writeHead(405).end(); return; }
    let raw = ''; for await (const chunk of request) raw += chunk;
    const frame = JSON.parse(raw); mcpCalls.push(frame.method);
    if (!('id' in frame)) { response.writeHead(202).end(); return; }
    const result = frame.method === 'initialize'
      ? { protocolVersion: frame.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'probe-mcp', version: '1' } }
      : frame.method === 'resources/list' ? { resources: [] }
      : frame.method === 'resources/templates/list' ? { resourceTemplates: [] }
      : { tools: [{ name: 'probe_tool', description: 'Synthetic no-op tool; never called.',
        inputSchema: { type: 'object', properties: {} } }] };
    response.writeHead(200, { 'content-type': 'application/json' })
      .end(JSON.stringify({ jsonrpc: '2.0', id: frame.id, result }));
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const url = `http://127.0.0.1:${server.address().port}`;
  const runtime = new NativeRuntime({ executable, home, workspace, token: 'synthetic-token',
    hubUrl: url, sandbox: 'read-only', approvalPolicy: 'never' });
  await runtime.start();
  t.after(async () => {
    await runtime.stop().catch(() => {});
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve)).catch(() => {});
    const real = path.resolve(root);
    if (path.dirname(real) === path.resolve(tmpdir()) && path.basename(real).startsWith('hhx-codex-fixture-')) {
      await rm(real, { recursive: true, force: true });
    }
  });
  const req = (method, params) => runtime._request(method, params);
  const statusOf = async threadId => (await req('mcpServerStatus/list', { threadId, limit: 100 })).data ?? [];
  const waitRow = async (threadId, name, predicate = () => true) => {
    for (let attempt = 0; attempt < 50; attempt++) {
      const row = (await statusOf(threadId)).find(item => item.name === name);
      if (row && predicate(row)) return row;
      await delay(100);
    }
    return (await statusOf(threadId)).find(item => item.name === name) ?? null;
  };
  const skillIn = async (root, name) => {
    const dir = path.join(root, name);
    await mkdir(dir, { recursive: true });
    const file = path.join(dir, 'SKILL.md');
    await writeFile(file, `---\nname: ${name}\ndescription: Synthetic probe skill; never invoked.\n---\nSynthetic instructions.\n`);
    return file;
  };
  const skill = name => skillIn(skillsRoot, name);
  const config = (mcpEnabled, skillPaths = []) => ({
    features: { apps: false },
    mcp_servers: mcpEnabled
      ? { probe_mcp: { enabled: true, required: true, url },
        probe_stdio: { enabled: true, required: true, command: process.execPath, args: [stdioScript] } }
      : { probe_mcp: { enabled: false, url },
        probe_stdio: { enabled: false, command: process.execPath, args: [stdioScript] } },
    skills: { config: skillPaths.map(item => ({ path: item.path, enabled: item.enabled })) },
  });
  return { root, home, workspace, skillsRoot, stdioScript, url, runtime, req, statusOf, waitRow, skill, skillIn, config,
    mcpCalls, executable };
}
