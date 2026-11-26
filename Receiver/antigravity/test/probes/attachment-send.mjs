// Opt-in isolated agy probe. The model and Hub both use loopback fixtures.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../../src/native/runtime.mjs';

const executable = process.argv[2];
if (!executable) throw new Error('Expected agy executable');
const home = await mkdtemp(path.join(os.tmpdir(), 'hh-agy-attachment-probe-'));
const workspace = path.join(home, 'work');
const stateDir = path.join(home, 'state');
const shot = path.join(workspace, 'synthetic.png');
const projectId = '00000000-0000-4000-8000-000000000001';
const membershipId = '00000000-0000-4000-8000-000000000002';
const messageId = '00000000-0000-4000-8000-000000000003';
const image = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jhCIAAAAASUVORK5CYII=';
const key = 'act:synthetic-attachment-proof:1';
const writes = [];
let sendName, cacheName, invoked = false, cacheAdvertised = false;
const server = createServer(async (request, response) => {
  const json = data => response.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify(data));
  if (request.url === '/api/v1/meta') {
    json({ data: { contract_version: '1.0', limits: {} } });
    return;
  }
  if (request.method !== 'POST') { json({ models: [] }); return; }
  const chunks = [];
  for await (const chunk of request) chunks.push(chunk);
  const body = JSON.parse(Buffer.concat(chunks));
  if (request.url === `/api/v1/projects/${projectId}/commands`) {
    writes.push({ operation: body.operation, payload: body.payload, key: request.headers['idempotency-key'] });
    json({ data: { message_id: messageId } });
    return;
  }
  const names = (body.tools ?? []).flatMap(tool => tool.functionDeclarations ?? []).map(tool => tool.name);
  cacheAdvertised ||= names.includes(cacheName);
  let part = { text: 'Synthetic complete.' };
  if (!invoked && names.includes(sendName)) {
    invoked = true;
    part = { functionCall: { name: sendName,
      args: { paths: [shot], client_message_id: key, toolSummary: 'Send synthetic image' } } };
  }
  const payload = { candidates: [{ content: { role: 'model', parts: [part] }, finishReason: 'STOP' }],
    usageMetadata: { promptTokenCount: 1, candidatesTokenCount: 1, totalTokenCount: 2 } };
  if (!request.url.includes('streamGenerateContent')) { json(payload); return; }
  response.writeHead(200, { 'content-type': 'text/event-stream' });
  response.end(`data: ${JSON.stringify(payload)}\n\n`);
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const base = `http://127.0.0.1:${server.address().port}`;
Object.assign(process.env, { GOOGLE_GEMINI_BASE_URL: base, NO_PROXY: '127.0.0.1,localhost',
  HTTP_PROXY: 'http://127.0.0.1:9', HTTPS_PROXY: 'http://127.0.0.1:9', ALL_PROXY: 'http://127.0.0.1:9' });
const runtime = new NativeRuntime({ executable, home, workspace, stateDir, writeMcpConfig: false,
  apiKey: 'synthetic-attachment-model-key', token: 'synthetic-attachment-hub-token', hubUrl: base });
const approvals = [];
runtime.on('approval', approval => { approvals.push(approval); approval.respond('decline'); });
try {
  await mkdir(workspace);
  await writeFile(shot, Buffer.from(image, 'base64'));
  const settingsDir = path.join(home, '.gemini', 'antigravity-cli');
  await mkdir(settingsDir, { recursive: true });
  await writeFile(path.join(settingsDir, 'settings.json'), JSON.stringify({ modelProvider: 'gemini', geminiApiBaseUrl: base }));
  const { version } = await runtime.start();
  const id = await runtime.open({ cwd: workspace, permissionMode: 'workspace_write', attachment: { projectId, membershipId } });
  const name = runtime.threads.get(id).attachmentServerName;
  sendName = `mcp_${name}_attachments_send`;
  cacheName = `mcp_${name}_attachments_cache`;
  assert(sendName.length <= 64 && cacheName.length <= 64);
  await runtime.prompt(id, 'Send the fixed synthetic image.');
  assert(invoked, 'Native model did not see the registered send tool');
  assert(cacheAdvertised, 'Native model did not see the registered cache tool');
  assert.equal(approvals.length, 0);
  assert.equal(writes.length, 1, 'One attachment message must reach the bound Hub route');
  assert.equal(writes[0].operation, 'messages.send');
  assert.equal(writes[0].key, key);
  assert.equal(writes[0].payload.membership_id, membershipId);
  assert.equal(writes[0].payload.attachments[0].media_type, 'image/png');
  assert.equal(writes[0].payload.attachments[0].data_base64, image);
  assert.equal(runtime.threads.get(id).output.sends, 1);
  console.log(JSON.stringify({ version, sendNameLength: sendName.length, cacheNameLength: cacheName.length,
    syntheticImagesSent: writes.length, realModelCalls: 0 }));
} finally {
  await runtime.stop();
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
  await rm(home, { recursive: true, force: true });
}
