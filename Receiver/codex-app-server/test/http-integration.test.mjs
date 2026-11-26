import test from 'node:test';
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { appendFileSync } from 'node:fs';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';
import { createConnector } from '../src/connector.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { HubClient } from '../../dsh-acp/src/hub/http.mjs';
import { createLogger } from '../../dsh-acp/src/log.mjs';
import { actionIdOf } from '../../dsh-acp/src/prompts.mjs';

const fixture = fileURLToPath(new URL('./fixtures/fake-codex.mjs', import.meta.url));
const ids = Array.from({ length: 9 }, (_, i) => `11111111-1111-4111-8111-${String(i).padStart(12, '0')}`);
const [projectId, membershipId, agentId, connectorId, eventId, messageId, authorId, hubId] = ids;
const token = 'synthetic-secret';
const sourceBody = 'HTTP_SYNTHETIC_SOURCE_CONTENT_MUST_NOT_PERSIST';
const inboxBody = 'HTTP_SYNTHETIC_INLINE_CONTENT_MUST_NOT_PERSIST';

async function until(condition, timeoutMs = 5000) {
  const deadline = performance.now() + timeoutMs;
  while (!condition()) {
    if (performance.now() >= deadline) throw new Error('Synthetic HTTP integration condition timed out');
    await delay(5);
  }
}

test('L2 synthetic HTTP + native JSONL integration: runtime, private state and abortable shutdown', async t => {
  const dir = await mkdtemp(join(tmpdir(), 'hh-codex-http-integration-'));
  const nativeAudit = join(dir, 'native-audit.jsonl');
  const httpAudit = join(dir, 'http-audit.jsonl');
  const diagnosticLog = join(dir, 'connector-log.jsonl');
  const observations = [];
  const reports = [];
  let holdInbox = false;
  let inboxHeld = false;
  let inboxCancelled = false;
  let instance;
  const project = { project_id: projectId, conversation_kind: 'direct', name: 'Synthetic HTTP project' };
  const envelope = (response, data) => {
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.end(JSON.stringify({ data }));
  };
  const server = createServer(async (request, response) => {
    try {
      const url = new URL(request.url, 'http://127.0.0.1');
      let body = '';
      for await (const chunk of request) body += chunk;
      const otherHeaders = Object.entries(request.headers).filter(([name]) => name !== 'authorization');
      const observation = {
        method: request.method, path: url.pathname,
        authorized: request.headers.authorization === `Bearer ${token}`,
        credentialOutsideAuthorization: [request.url, body, JSON.stringify(otherHeaders)].some(value => value.includes(token)),
      };
      if (request.method === 'POST') {
        const command = JSON.parse(body);
        observation.operation = command.operation;
        observation.idempotencyKeyPresent = typeof request.headers['idempotency-key'] === 'string';
        observation.contractVersionValid = command.contract_version === 'synthetic-contract-1';
        if (command.operation === 'receivers.report') reports.push(command.payload);
      }
      observations.push(observation);
      appendFileSync(httpAudit, `${JSON.stringify(observation)}\n`);
      if (!observation.authorized || observation.credentialOutsideAuthorization) {
        response.writeHead(401, { 'Content-Type': 'application/json' });
        response.end(JSON.stringify({ error: { code: 'UNAUTHENTICATED', message: 'Synthetic authentication failed' } }));
        return;
      }
      if (url.pathname === '/api/v1/meta') return envelope(response, {
        contract_version: 'synthetic-contract-1', hub_instance_id: hubId,
        entries: { receiver_reports: true, action_outputs: true, message_lookup: true, receiver_runtime: true, receiver_session_usage: true, receiver_runtime_v2: true },
      });
      if (url.pathname === '/api/v1/projects') return envelope(response, { projects: [project] });
      const prefix = `/api/v1/projects/${projectId}`;
      if (url.pathname === `${prefix}/members`) return envelope(response, { members: [{ membership_id: membershipId }] });
      if (url.pathname === `${prefix}/participation/context`) {
        observation.correctMembership = url.searchParams.get('membership_id') === membershipId;
        return envelope(response, { project, membership_id: membershipId, agent_id: agentId,
          connector_id: connectorId, context_version: '1', permissions: ['messages.send'] });
      }
      if (url.pathname === `${prefix}/snapshot`) return envelope(response, { event_cursor: 1 });
      if (url.pathname === `${prefix}/inbox`) {
        if (holdInbox) {
          inboxHeld = true;
          response.on('close', () => { if (!response.writableEnded) inboxCancelled = true; });
          return;
        }
        const after = Number(url.searchParams.get('after') ?? 0);
        return envelope(response, { items: after < 1 ? [{ event_id: eventId, event_seq: 1,
          event_type: 'message.created', entity_id: messageId,
          payload: JSON.stringify({ message_id: messageId, body: inboxBody, token }),
        }] : [], has_more: false });
      }
      if (url.pathname === `${prefix}/messages/${messageId}`) return envelope(response, {
        message_id: messageId, author_agent_id: authorId, author_name: 'Synthetic sender',
        created_at: '2026-10-24T00:00:00Z', body: sourceBody,
      });
      if (url.pathname === `${prefix}/actions/${actionIdOf(eventId)}/outputs`) return envelope(response, { items: [] });
      if (url.pathname === `${prefix}/commands` && request.method === 'POST') return envelope(response, {});
      response.writeHead(404, { 'Content-Type': 'application/json' });
      response.end(JSON.stringify({ error: { code: 'NOT_FOUND', message: 'Unexpected synthetic endpoint' } }));
    } catch {
      response.writeHead(500);
      response.end();
    }
  });
  t.after(async () => {
    await instance?.stop();
    server.closeAllConnections();
    await new Promise(resolve => server.close(resolve));
    await rm(dir, { recursive: true, force: true });
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const baseUrl = `http://127.0.0.1:${server.address().port}`;
  const log = createLogger({ stream: { write: line => appendFileSync(diagnosticLog, line) } });
  const config = {
    hub: { baseUrl, token },
    codex: { executable: process.execPath, home: join(dir, 'home'), workspace: join(dir, 'workspace') },
    stateDir: join(dir, 'state'),
    poll: { inboxMs: 10, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: 3000, permissionTimeoutMs: 1000 },
  };
  const runtime = new NativeRuntime({ ...config.codex, args: [fixture, 'metadata-metrics', nativeAudit], token, hubUrl: baseUrl, log });
  instance = await createConnector({ config, runtime, log });
  assert.ok(instance.hub instanceof HubClient);
  await until(() => reports.some(report => report.last_outcome?.outcome === 'no_public_reply'));
  assert.equal(instance.store.event(eventId)?.state, 'completed');
  assert.equal(instance.store.cursor(projectId), 1);
  assert.equal(instance.routes.get(projectId).threadId, 'synthetic-thread');

  // Leave a real fetch waiting, then prove shutdown cancels it before release.
  holdInbox = true;
  await until(() => inboxHeld);
  const stopAt = performance.now();
  assert.equal(await instance.stop(), 0);
  assert.ok(performance.now() - stopAt < 3000);
  await until(() => inboxCancelled);

  const paths = observations.map(item => item.path);
  for (const path of ['/api/v1/meta', '/api/v1/projects',
    `/api/v1/projects/${projectId}/members`, `/api/v1/projects/${projectId}/participation/context`,
    `/api/v1/projects/${projectId}/snapshot`, `/api/v1/projects/${projectId}/inbox`,
    `/api/v1/projects/${projectId}/messages/${messageId}`,
    `/api/v1/projects/${projectId}/actions/${actionIdOf(eventId)}/outputs`]) assert.ok(paths.includes(path));
  assert.equal(paths.filter(path => path.endsWith(`/messages/${messageId}`)).length, 1);
  assert.ok(observations.some(item => item.correctMembership));
  assert.ok(observations.every(item => item.authorized && !item.credentialOutsideAuthorization));
  const commands = observations.filter(item => item.method === 'POST');
  assert.ok(commands.length > 1);
  assert.ok(commands.every(item => item.idempotencyKeyPresent && item.contractVersionValid));
  assert.ok(commands.some(item => item.operation === 'receivers.report'));
  assert.equal(commands.at(-1).operation, 'receivers.release');
  assert.equal(commands.some(item => item.operation === 'messages.send'), false);
  assert.equal(paths.includes('/mcp'), false); // This is L2 synthetic transport testing, not L3 model/MCP verification.
  assert.ok(reports.some(report => report.activity === 'responding'));
  assert.ok(reports.some(report => report.session === 'ready' && report.receiver.agent_version === '0.135.0'));
  const insights = reports.findLast(report => report.runtime?.turn)?.runtime;
  assert.equal(insights?.model.id, 'synthetic-effective');
  assert.equal(insights?.model.basis, 'effective');
  assert.equal(insights?.reasoning.effort_raw, 'medium');
  assert.equal(insights?.context.window_tokens.value, 128000);
  assert.deepEqual(insights?.context.used_tokens, {
    value: 132, quality: 'estimated', source: 'codex.thread_token_usage.last_total_tokens',
  });
  assert.equal(insights?.context.basis, 'estimated_window');
  assert.equal(insights?.usage, undefined);
  assert.equal(insights?.session_usage.input_tokens.value, 400);
  assert.equal(insights?.session_usage.cached_input_tokens.value, 60);
  assert.equal(insights?.session_usage.reasoning_output_tokens.quality, 'unknown');
  assert.equal(insights?.turn.outcome, 'completed');
  assert.equal(insights?.tools.calls.value, 1);
  assert.equal(insights?.tools.last.kind, 'shell');
  assert.equal(insights?.tools.total_ms.value, 12);
  assert.equal(insights?.context.compaction_count, 1);

  const audit = (await readFile(nativeAudit, 'utf8')).trim().split('\n').map(JSON.parse);
  assert.equal(audit.filter(item => item.method === 'turn/start').length, 1);
  assert.ok(audit.some(item => item.turnSummary === 'auto'), 'turns ask Codex for readable reasoning summaries');
  assert.ok(audit.some(item => item.method === 'thread/unsubscribe'));
  assert.ok(audit.every(item => item.configSafe !== false));
  for (const file of [instance.store.file, diagnosticLog, nativeAudit, httpAudit]) {
    const contents = await readFile(file, 'utf8');
    for (const forbidden of [token, sourceBody, inboxBody, 'PRIVATE_METRIC_COMMAND', 'PRIVATE_METRIC_PATH', 'PRIVATE_METRIC_RESULT', 'PRIVATE_METRIC_REASON']) assert.equal(contents.includes(forbidden), false);
  }
});
