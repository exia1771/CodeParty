import { request } from 'node:http';
import { createInterface } from 'node:readline';
import { HELPER_INPUT_SCHEMA, HELPER_TOOL, helperToolArguments } from './helper-bridge.mjs';

const [socketPath, routePath] = process.argv.slice(2);
const lines = createInterface({ input: process.stdin, crlfDelay: Infinity });
const pending = new Map();
let closed = false;
const write = frame => {
  if (!closed) process.stdout.write(`${JSON.stringify({ jsonrpc: '2.0', ...frame })}\n`);
};

lines.on('line', async line => {
  let message;
  try { message = JSON.parse(line); } catch { return; }
  const { id, method, params } = message ?? {};
  if (method === 'notifications/cancelled') pending.get(params?.requestId)?.abort();
  if (id === undefined || pending.has(id)) return;
  const reply = result => write({ id, result });
  if (method === 'initialize') {
    reply({ protocolVersion: params?.protocolVersion ?? '2024-11-05',
      capabilities: { tools: {} }, serverInfo: { name: 'harnesshub_helper', version: '1' } });
  } else if (method === 'ping') {
    reply({});
  } else if (method === 'tools/list') {
    reply({ tools: [{ name: HELPER_TOOL, description: '启动独立的只读后台帮手，精确指定 ACP 模型 ID 和思考级别。结果由 HarnessHub 交付。',
      inputSchema: HELPER_INPUT_SCHEMA }] });
  } else if (method === 'tools/call' && params?.name === HELPER_TOOL) {
    const input = helperToolArguments(params.arguments);
    if (!input) {
      reply({ content: [{ type: 'text', text: '需要模型 ID、思考级别和任务说明。' }], isError: true });
      return;
    }
    const controller = new AbortController();
    pending.set(id, controller);
    const body = JSON.stringify(input);
    try {
      const payload = await new Promise((resolve, reject) => {
        const req = request({ socketPath, path: routePath, method: 'POST', signal: controller.signal,
          headers: { 'content-length': Buffer.byteLength(body) } }, async res => {
          try {
            const chunks = [];
            for await (const chunk of res) chunks.push(chunk);
            resolve(JSON.parse(Buffer.concat(chunks)));
          } catch (error) { reject(error); }
        });
        req.on('error', reject);
        req.setTimeout(5000, () => req.destroy());
        req.end(body);
      });
      reply({ content: [{ type: 'text', text: JSON.stringify(payload) }], isError: typeof payload.error === 'string' });
    } catch {
      reply({ content: [{ type: 'text', text: '当前会话无法联系帮手接收端。' }], isError: true });
    } finally {
      pending.delete(id);
    }
  } else {
    write({ id, error: { code: -32601, message: 'Method not found' } });
  }
});
lines.on('close', () => {
  closed = true;
  for (const controller of pending.values()) controller.abort();
});
