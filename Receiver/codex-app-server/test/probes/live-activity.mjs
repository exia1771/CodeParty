// Installed Codex experiment: temporary home/workspace, no account, no real
// model calls. The only model and MCP endpoints are local synthetic fixtures.
// Output is restricted to booleans/counts/version, never native frames or text.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { NativeRuntime } from '../../src/native/runtime.mjs';
import { LiveActivity } from '../../../common/live-activity.mjs';
import { WorkLog } from '../../../common/work-log.mjs';

const executable = process.argv[2];
if (!executable || !path.isAbsolute(executable)) throw new Error('An absolute installed Codex executable is required.');
const root = await mkdtemp(path.join(tmpdir(), 'hh-codex-live-native-'));
const home = path.join(root, 'home'), workspace = path.join(root, 'workspace');
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const until = async predicate => {
  const deadline = Date.now() + 15000;
  while (Date.now() < deadline) { if (predicate()) return; await sleep(25); }
  throw Object.assign(new Error('Probe condition timeout'), { code: 'PROBE_CONDITION_TIMEOUT' });
};
let release, requestCount = 0, stage = 'setup';
const logs = [], events = [], completeEvents = [];
const evidence = { realModelCalls: 0, isolatedHome: true, syntheticRequests: 0, version: null,
  summaryBeforeCompletion: false, multipleSummaryUpdates: false, canonicalSummaryAligned: false, streamedSummaryRetained: false,
  lateSummaryRetained: false, replyAndRawReasoningOmitted: false, hiddenSummaryOmitted: false, activityEnded: false };
const server = createServer(async (request, response) => {
  let body = '';
  for await (const chunk of request) body += chunk;
  if (request.url.startsWith('/mcp')) {
    if (request.method !== 'POST') { response.writeHead(405).end(); return; }
    const frame = JSON.parse(body);
    if (!('id' in frame)) { response.writeHead(202).end(); return; }
    const result = frame.method === 'initialize' ? { protocolVersion: frame.params.protocolVersion,
      capabilities: { tools: {} }, serverInfo: { name: 'synthetic-live-probe', version: '1' } } : { tools: [] };
    response.writeHead(200, { 'content-type': 'application/json' })
      .end(JSON.stringify({ jsonrpc: '2.0', id: frame.id, result }));
    return;
  }
  if (request.url !== '/v1/responses') { response.writeHead(404).end(); return; }
  const call = ++requestCount;
  response.writeHead(200, { 'content-type': 'text/event-stream' });
  const send = (type, fields = {}) => response.write(`event: ${type}\ndata: ${JSON.stringify({ type, ...fields })}\n\n`);
  const reasonId = `rs_synthetic_${call}`, messageId = `msg_synthetic_${call}`;
  const reasoning = { id: reasonId, type: 'reasoning', summary: [{ type: 'summary_text', text: 'SYNTHETIC_CANONICAL_SUMMARY' }],
    content: [{ type: 'reasoning_text', text: 'SYNTHETIC_PRIVATE_RAW_REASONING' }] };
  const message = { id: messageId, type: 'message', role: 'assistant', status: 'completed', phase: 'final_answer',
    content: [{ type: 'output_text', text: 'SYNTHETIC_PRIVATE_REPLY', annotations: [] }] };
  const result = { id: `resp_synthetic_${call}`, object: 'response', created_at: 1, model: 'gpt-5.1-codex',
    status: 'completed', output: [reasoning, message], usage: { input_tokens: 1, output_tokens: 3, total_tokens: 4 } };
  send('response.created', { response: { ...result, status: 'in_progress', output: [] } });
  send('response.output_item.added', { output_index: 0, item: { ...reasoning, summary: [], content: [] } });
  const startReply = () => {
    send('response.output_item.done', { output_index: 0, item: reasoning });
    send('response.output_item.added', { output_index: 1, item: { ...message, status: 'in_progress', content: [] } });
  };
  if (stage === 'late' || stage === 'stream-only') reasoning.summary = [];
  if (stage === 'late') startReply();
  send('response.reasoning_summary_part.added', { item_id: reasonId, output_index: 0, summary_index: 0,
    part: { type: 'summary_text', text: '' } });
  send('response.reasoning_summary_text.delta', { item_id: reasonId, output_index: 0, summary_index: 0, delta: 'SYNTHETIC_PARTIAL_SUMMARY ' + stage });
  await new Promise(resolve => { release = resolve; });
  for (let index = 0; index < 4; index++) {
    send('response.reasoning_summary_text.delta', { item_id: reasonId, output_index: 0, summary_index: 0, delta: ` part${index}` });
    await sleep(100);
  }
  if (reasoning.summary.length) {
    send('response.reasoning_summary_text.done', { item_id: reasonId, output_index: 0, summary_index: 0, text: 'SYNTHETIC_CANONICAL_SUMMARY' });
    send('response.reasoning_summary_part.done', { item_id: reasonId, output_index: 0, summary_index: 0, part: reasoning.summary[0] });
  }
  if (stage !== 'late') startReply();
  send('response.content_part.added', { output_index: 1, item_id: messageId, content_index: 0, part: { type: 'output_text', text: '', annotations: [] } });
  send('response.output_text.delta', { output_index: 1, item_id: messageId, content_index: 0, delta: 'SYNTHETIC_PRIVATE_REPLY' });
  send('response.output_text.done', { output_index: 1, item_id: messageId, content_index: 0, text: 'SYNTHETIC_PRIVATE_REPLY' });
  send('response.content_part.done', { output_index: 1, item_id: messageId, content_index: 0, part: message.content[0] });
  send('response.output_item.done', { output_index: 1, item: message });
  response.end(`event: response.completed\ndata: ${JSON.stringify({ type: 'response.completed', response: result })}\n\n`);
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const url = `http://127.0.0.1:${server.address().port}`;
let runtime;
try {
  await mkdir(home); await mkdir(workspace);
  await writeFile(path.join(home, 'config.toml'), [
    'model_provider = "synthetic_live"', 'model = "gpt-5.1-codex"', 'model_supports_reasoning_summaries = true',
    'model_reasoning_summary = "auto"', '[model_providers.synthetic_live]', 'name = "Loopback-only live probe"',
    `base_url = "${url}/v1"`, 'wire_api = "responses"', 'requires_openai_auth = false', 'supports_websockets = false',
    '[analytics]', 'enabled = false', '[feedback]', 'enabled = false', '[otel]', 'exporter = "none"',
    '',
  ].join('\n'));
  runtime = new NativeRuntime({ executable, home, workspace, token: 'FIXED_FAKE_PROBE_TOKEN', hubUrl: url,
    concurrentReasoningSummaries: true, args: ['-c', 'features.apps=false'], log: (...value) => logs.push(value) });
  evidence.version = (await runtime.start()).version;
  const threadId = await runtime.open();
  let visible = true;
  runtime.configureLiveActivity({ enabled: true, showThoughts: () => visible });
  const work = new WorkLog({ showThoughts: true, unplannedActivity: true });
  work.ensureSession('synthetic-session', threadId);
  work.setPlan([{ text: 'Synthetic activity probe', status: 'in_progress' }]);
  let live;
  runtime.on('work', frame => {
    if (frame.type !== 'live') return;
    events.push(frame.event);
    if (frame.event.type === 'start' && live?.executionId !== frame.event.execution_id)
      live = new LiveActivity(work, frame.event.execution_id);
    live?.apply(frame.event);
  });
  runtime.on('native-turn-completed', event => completeEvents.push(event));
  for (const variant of ['visible', 'stream-only', 'late', 'hidden']) {
    stage = variant;
    const show = stage !== 'hidden';
    visible = show; work.showThoughts = show;
    const offset = events.length, completed = completeEvents.length;
    const prompt = runtime.prompt(threadId, 'Synthetic offline live-activity experiment.');
    void prompt.catch(() => {});
    try {
      await until(() => events.slice(offset).some(event => event.type === 'update' &&
        (!show || event.text?.includes('SYNTHETIC_PARTIAL_SUMMARY'))));
      assert.equal(completeEvents.length, completed, 'Streaming activity must precede native completion');
      if (show) evidence.summaryBeforeCompletion = true;
    } finally { release?.(); }
    const result = await prompt;
    assert.equal(result.status, 'completed');
    const turnEvents = events.slice(offset);
    const snapshot = work.snapshot();
    const all = [...snapshot.steps.flatMap(step => step.items), ...(snapshot.unplanned_activity?.items ?? [])];
    if (show) {
      assert.ok(turnEvents.filter(event => event.type === 'update' && event.text).length > 1);
      evidence.multipleSummaryUpdates = true;
      const expected = stage === 'visible' ? 'SYNTHETIC_CANONICAL_SUMMARY' : `SYNTHETIC_PARTIAL_SUMMARY ${stage} part0 part1 part2 part3`;
      assert.ok(turnEvents.some(event => event.type === 'complete' && event.text === expected));
      assert.equal(all.filter(item => item.kind === 'thought' && item.status === 'completed' && item.text === expected).length, 1);
      if (stage === 'stream-only') evidence.streamedSummaryRetained = true;
      else if (stage === 'late') evidence.lateSummaryRetained = true;
      else evidence.canonicalSummaryAligned = true;
    } else {
      assert.ok(turnEvents.every(event => event.text === undefined));
      evidence.hiddenSummaryOmitted = true;
    }
    assert.ok(all.every(item => item.status !== 'running'));
    assert.equal(live.closed, true);
  }
  evidence.activityEnded = true;
  const display = JSON.stringify(events) + JSON.stringify(work.persisted()) + JSON.stringify(logs);
  assert.ok(!display.includes('SYNTHETIC_PRIVATE_REPLY') && !display.includes('SYNTHETIC_PRIVATE_RAW_REASONING'));
  evidence.replyAndRawReasoningOmitted = true;
  evidence.syntheticRequests = requestCount;
  console.log(JSON.stringify(evidence));
} catch (error) {
  console.log(JSON.stringify({ ...evidence, stage, failed: error.code ?? error.name ?? 'PROBE_FAILED' }));
  process.exitCode = 1;
} finally {
  release?.();
  await runtime?.stop().catch(() => {});
  server.closeAllConnections();
  await new Promise(resolve => server.close(resolve));
  await rm(root, { recursive: true, force: true });
}
