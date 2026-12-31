import { test } from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { createHash } from 'node:crypto';
import { lstat, mkdir, mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { CODEX_HARNESS, createConnector } from '../src/connector.mjs';
import { Store } from '../../dsh-acp/src/store.mjs';
import { actionIdOf } from '../../dsh-acp/src/prompts.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { UsageLedger } from '../../common/usage-ledger.mjs';
import { createLogger } from '../../common/log.mjs';
import { currentLang, msg } from '../../common/locale.mjs';
import { fileURLToPath } from 'node:url';

const ids = Array.from({ length: 16 }, (_, i) => `00000000-0000-4000-8000-${String(i).padStart(12, '0')}`);
const [projectId, membershipId, agentId, connectorId, eventId, messageId, cardId] = ids;
const error = (code, status) => Object.assign(new Error('synthetic'), { code, status });
const handled = () => {};
const log = { info: handled, warn: handled, error: handled, debug: handled };

async function until(condition, ms = 3000) {
  const start = performance.now();
  while (!condition()) {
    if (performance.now() - start > ms) throw new Error('Condition timeout');
    await new Promise(resolve => setTimeout(resolve, 5));
  }
}

class Native extends EventEmitter {
  constructor() { super(); this.opened = []; this.prompts = []; this.closed = []; }
  async start() { return { name: 'Codex', version: 'synthetic' }; }
  async open(options) { this.opened.push(options); return `thread-${this.opened.length}`; }
  async prompt(thread, text) { this.prompts.push({ thread, text }); return { status: 'completed' }; }
  async close(id) { this.closed.push(id); }
  async stop() {}
}

function fakeHub() {
  const hub = {
    reports: [], commands: [], events: [], messages: new Map(), outputs: new Map(), visible: true, membership: membershipId,
    conversationKind: 'direct', notifyUnmentioned: false, usagePosts: [], usageAccepted: [], usageFailure: false,
    async loadContractVersion() {},
    async meta() { return { hub_instance_id: ids[15], entries: { receiver_reports: true, action_outputs: true, message_lookup: true } }; },
    async post(url, body) {
      if (url !== '/api/v1/receiver-usage/sync') throw new Error('Unexpected fake Hub post');
      this.usagePosts.push(structuredClone(body));
      if (this.usageFailure && body.entries.length) throw error('INTERNAL', 503);
      const accepted = body.entries.map(entry => ({ entry_id: entry.entry_id }));
      this.usageAccepted.push(...accepted.map(item => item.entry_id));
      return { connector_id: connectorId, accepted };
    },
    async get(url, query = {}) {
      if (url === '/api/v1/projects') return { projects: this.visible ? [{ project_id: projectId, conversation_kind: this.conversationKind, name: 'Synthetic' }] : [] };
      if (url.endsWith('/members')) return { members: [{ membership_id: this.membership }] };
      if (url.endsWith('/participation/context')) return { project: { project_id: projectId, conversation_kind: this.conversationKind,
        notify_unmentioned_members: this.notifyUnmentioned },
        membership_id: this.membership, agent_id: agentId, connector_id: connectorId, context_version: '1', permissions: ['messages.send', 'runs.execute'] };
      if (url.endsWith('/snapshot')) return { event_cursor: 100 };
      if (url.endsWith('/inbox')) return { items: this.events.filter(item => item.event_seq > (query.after ?? 0)) };
      if (url.includes('/messages/')) return this.messages.get(url.split('/').at(-1));
      if (url.includes('/actions/')) return { items: this.outputs.get(url.split('/').at(-2)) ?? [] };
      throw new Error('Unexpected fake Hub read');
    },
    async command(project, operation, payload, key) {
      this.commands.push({ project, operation, payload: structuredClone(payload), key });
      if (operation === 'receivers.report') {
        // Hub ReceiverCapabilityReasons is a closed contract, including for rich_content.
        const reasons = new Set(['not_declared', 'version_unsupported', 'not_implemented', 'policy_disabled', 'failed_check', 'untested']);
        for (const [key, capability] of Object.entries(payload.capabilities)) {
          assert.ok(capability.reason == null || capability.state !== 'supported' && reasons.has(capability.reason),
            `capabilities.${key}.reason must be accepted by Hub`);
        }
        assert.ok(['none', 'starting', 'ready', 'needs_auth', 'needs_new_session', 'failed', 'closed'].includes(payload.session));
        assert.ok(payload.activity !== 'blocked' || payload.error);
        // ReceiverTurnControls.ValidateActive also applies to locally resumed turns.
        for (const report of [payload, ...(payload.branch_sessions ?? [])]) if (report.active_turn) {
          assert.ok(['responding', 'waiting_user'].includes(report.activity));
          assert.ok(report.queue.in_flight > 0, 'active_turn requires current in-flight work');
        }
        this.reports.push(structuredClone(payload));
      }
      return { data: {} };
    },
    message({ event = eventId, source = messageId, seq = 1, author = ids[9], acknowledged = null, body = 'SYNTHETIC_BODY',
      ambientRecipients, steering, attachments = [] } = {}) {
      this.messages.set(source, { message_id: source, author_agent_id: author, body, kind: 'text', attachments, created_at: new Date().toISOString() });
      this.events.push({ event_id: event, event_seq: seq, event_type: 'message.created',
        payload: JSON.stringify({ message_id: source, body: 'MUST_NOT_PERSIST', token: 'SYNTHETIC_SECRET',
          attachment_count: attachments.length, ...(steering === undefined ? {} : { steer_active_turn: steering }),
          ambient_recipients: ambientRecipients }), acknowledged_at: acknowledged });
    },
  };
  return hub;
}

async function setup(t, { hub = fakeHub(), runtime = new Native(), before, onAuthFailed, logger = log, models, prices, extensions, harness,
  permissionTimeoutMs = 30 } = {}) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-codex-connector-'));
  const store = await Store.open(path.join(dir, 'state'));
  await before?.(store);
  const config = { hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' },
    ...(models ? { models } : {}),
    ...(prices ? { prices } : {}),
    ...(extensions ? { extensions } : {}),
    ...(harness ? { harness } : {}),
    codex: { executable: process.execPath, home: path.join(dir, 'home'), workspace: path.join(dir, 'work') },
    stateDir: store.dir, poll: { inboxMs: 15, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: 50, permissionTimeoutMs, failureBackoffMs: 20 } };
  let instance;
  t.after(async () => { await instance?.stop(); await rm(dir, { recursive: true, force: true }); });
  instance = await createConnector({ config, hub, runtime, store, log: logger, onAuthFailed });
  return { instance, store, hub, runtime, dir, config };
}

test('a Codex clone binds only its claimed membership and receives input even after name reuse', async t => {
  const hub = fakeHub();
  const get = hub.get.bind(hub);
  const probed = [];
  hub.get = async (url, query) => {
    if (url.endsWith('/members')) return { members: [ids[7], ids[8], ids[9], membershipId]
      .map(id => ({ membership_id: id, name: 'Synthetic' })) };
    if (url.endsWith('/participation/context')) probed.push(query.membership_id);
    return get(url, query);
  };
  t.mock.property(process, 'env', { ...process.env, HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID: ids[10],
    HARNESSHUB_CLONE_MEMBERSHIP_ID: membershipId });
  hub.message();
  const { runtime } = await setup(t, { hub });
  await until(() => runtime.prompts.length === 1);
  assert.deepEqual([...new Set(probed)], [membershipId]);
  assert.ok(hub.reports.some(item => item.membership_id === membershipId && item.receiver_instance_id === ids[10]));

  hub.visible = false;
  await assert.rejects(setup(t, { hub }), { code: 'PARTICIPATION_STALE' });
});

test('Codex starts the clone supervisor for the current source lease and drains it on shutdown', async t => {
  const hub = fakeHub();
  const baseMeta = hub.meta;
  hub.meta = async () => {
    const meta = await baseMeta();
    return { ...meta, entries: { ...meta.entries, friend_clones: true } };
  };
  const launch = Promise.withResolvers();
  const stopped = Promise.withResolvers();
  let source;
  const { instance } = await setup(t, { hub, harness: { ...CODEX_HARNESS, async createCloneSupervisor(candidate) {
    source = candidate;
    return { start: async () => { launch.resolve(); await stopped.promise; }, stop: async () => stopped.resolve() };
  } } });
  await launch.promise;
  assert.equal(source, instance);
  await instance.stop();
  await stopped.promise;
});

for (const acceptsImages of [true, false]) {
  test(`startup reports contract-valid rich content with image input ${acceptsImages}`, async t => {
    const runtime = new Native();
    runtime.acceptsImages = acceptsImages;
    const { hub } = await setup(t, { runtime });
    assert.deepEqual(hub.reports[0].capabilities.rich_content, acceptsImages
      ? { state: 'limited', reason: 'untested' }
      : { state: 'unsupported', reason: 'not_implemented' });
  });
}

for (const scenario of ['accepted', 'rejected', 'unconfirmed', 'old Hub']) {
  test(`active Inbox steering: ${scenario} follows native admission without replay`, async t => {
    const hub = fakeHub();
    const meta = hub.meta.bind(hub);
    hub.meta = async () => { const result = await meta(); result.entries.turn_steering = scenario !== 'old Hub'; return result; };
    const runtime = new Native();
    const first = Promise.withResolvers();
    let active;
    runtime.prompt = async (thread, text) => {
      runtime.prompts.push({ thread, text });
      if (runtime.prompts.length !== 1) return { status: 'completed' };
      active = thread;
      await first.promise;
      active = null;
      return { status: 'completed', finalAnswer: ['accepted', 'unconfirmed'].includes(scenario) };
    };
    runtime.close = async () => first.resolve();
    runtime.steerTarget = thread => thread === active ? 'synthetic-steer-target' : null;
    const f = await setup(t, { hub, runtime });
    const steers = [], steeringDecisions = [], steeringCards = [];
    if (scenario === 'unconfirmed') {
      // Give the fallback path a real card to answer so the test observes decisions,
      // not only the failed Create call.
      const command = hub.command.bind(hub), get = hub.get.bind(hub);
      hub.command = async (...args) => {
        if (args[1] !== 'interactions.create') return command(...args);
        steeringCards.push(structuredClone(args[2]));
        return { data: { interaction_id: cardId } };
      };
      hub.get = async (url, query) => url.includes('/interactions/')
        ? { state: 'answered', response: { decision: 'approve' } } : get(url, query);
    }
    let pendingSteerApproval;
    const steerPermission = threadId => ({ threadId, turnId: 'synthetic-steer-target', kind: 'command',
      review: { summary: 'synthetic command', fingerprint: 'a'.repeat(64) },
      respond: decision => { steeringDecisions.push(decision); return true; } });
    let grantClosed = false, finishDone = false, releaseFinish;
    const finishGate = new Promise(resolve => { releaseFinish = () => { finishDone = true; resolve(); }; });
    runtime.steer = async (thread, target, text) => {
      assert.equal(f.store.event(ids[8]).state, 'in_flight', 'delivery must be journaled before native submission');
      assert.equal(f.instance.routes.get(projectId).operation, null, 'a steer inherited an operation-scoped grant');
      steers.push({ thread, target, text });
      if (scenario === 'unconfirmed') {
        pendingSteerApproval = f.instance.approval(steerPermission(thread));
        throw error('TIMEOUT');
      }
      return scenario === 'accepted';
    };
    hub.message();
    await until(() => active);
    if (scenario === 'accepted') {
      f.instance.routes.get(projectId).operation = { approval: { close(state) {
        grantClosed = state === 'cancelled';
        return finishGate;
      } } };
      // The real operation entry is Hub-negotiated; expose the same shape so the
      // accepted supplement must establish a fresh scope instead of reusing it.
      f.instance.operationApprovals = true;
      f.instance.approvalScopes = true;
      f.instance.approvalContext = () => ({ receiver_instance_id: connectorId, session_generation: 0,
        session_request_id: null, native_session_ref: 'synthetic-steer-target' });
    }
    hub.message({ event: ids[8], source: ids[10], seq: 2, author: scenario === 'accepted' ? ids[9] : null,
      steering: true, body: 'SYNTHETIC_STEER_BODY' });
    if (scenario === 'accepted') {
      // The fresh scope is created before the old remote Finish settles, so the
      // first permission emitted on acceptance already has an operation choice.
      await until(() => steers.length === 1);
      await until(() => f.instance.routes.get(projectId).operation !== null);
      assert.equal(finishDone, false, 'the new scope does not wait for the old Finish');
      releaseFinish();
      await until(() => hub.reports.some(report => report.steered_input?.event_id === ids[8]));
      assert.ok(grantClosed);
      const admitted = hub.reports.find(report => report.steered_input).steered_input;
      assert.deepEqual(Object.keys(admitted).sort(), ['event_id', 'message_id', 'received_at']);
      assert.equal(admitted.message_id, ids[10]);
      assert.equal(f.store.event(ids[8]).state, 'completed');
      assert.equal(f.store.cursor(projectId), 0, 'steered input cannot ACK past the original running input');
      assert.doesNotMatch(await readFile(path.join(f.store.dir, 'state.json'), 'utf8'), /SYNTHETIC_STEER_BODY/);
      const operation = f.instance.routes.get(projectId).operation;
      assert.ok(operation, 'the admitted supplement has a fresh operation scope');
      assert.equal(operation.approval.context.source_event_id, eventId, 'the scope keeps the delivered source action');
      assert.equal(operation.turn.id, 'synthetic-steer-target');
      assert.notEqual(operation.approval.context.operation_id, undefined);
    } else if (scenario === 'rejected') {
      await until(() => steers.length === 1 && f.store.event(ids[8])?.state === 'queued');
      await new Promise(resolve => setTimeout(resolve, 55));
      assert.equal(steers.length, 1, 'a rejection must not retry into the same turn');
    } else if (scenario === 'unconfirmed') {
      // Not confirmed by Codex: requeued and delivered as its own turn after the current one.
      await until(() => steers.length === 1 && f.store.event(ids[8])?.state === 'queued');
      await pendingSteerApproval;
      await f.instance.approval(steerPermission(active));
      assert.deepEqual(steeringDecisions, ['accept', 'accept'],
        'each request without a confirmed scope gets its own single-use card');
      assert.equal(steeringCards.length, 2);
      assert.ok(steeringCards.every(card => card.operation_context === undefined
        && card.approval_options === undefined), 'unknown admission cannot offer an operation scope');
      assert.ok(hub.reports.every(report => !report.steered_input));
    } else {
      await new Promise(resolve => setTimeout(resolve, 55));
      assert.equal(steers.length, 0);
    }
    first.resolve();
    await until(() => f.store.cursor(projectId) === 2);
    // Unconfirmed: the first turn's unsent final answer is reminded once, then the requeued input runs.
    assert.equal(runtime.prompts.length, { accepted: 1, unconfirmed: 3 }[scenario] ?? 2);
    if (scenario === 'unconfirmed') assert.match(runtime.prompts[2].text, /SYNTHETIC_STEER_BODY/);
    if (scenario !== 'old Hub') {
      assert.equal(steers.length, 1);
      assert.deepEqual([steers[0].thread, steers[0].target], [runtime.prompts[0].thread, 'synthetic-steer-target']);
      assert.match(steers[0].text, new RegExp(actionIdOf(eventId)));
      assert.doesNotMatch(steers[0].text, new RegExp(actionIdOf(ids[8])));
    }
  });
}

for (const scenario of ['inline image', 'files and image metadata', 'native rejection', 'turn ends during download', 'download timeout']) {
  test(`attachment-only steering: ${scenario}`, async t => {
    const hub = fakeHub();
    const meta = hub.meta.bind(hub);
    hub.meta = async () => {
      const result = await meta();
      Object.assign(result.entries, { turn_steering: true, receiver_message_attachments: true });
      return result;
    };
    const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/mtoAAAAASUVORK5CYII=', 'base64');
    const image = { attachment_id: ids[6], name: 'synthetic.png', kind: 'image', media_type: 'image/png', byte_size: png.length };
    const file = { attachment_id: ids[7], name: 'synthetic.txt', kind: 'file', media_type: 'text/plain', byte_size: 5 };
    const original = { ...file, attachment_id: ids[5], name: 'source.txt' };
    const endDuringDownload = scenario === 'turn ends during download';
    const downloadTimesOut = scenario === 'download timeout';
    const downloadStarted = Promise.withResolvers(), finishDownload = Promise.withResolvers();
    let downloads = 0;
    hub.getBytes = async (url, { signal }) => {
      assert.equal(url, `/api/v1/projects/${projectId}/messages/${ids[10]}/attachments/${image.attachment_id}`);
      if (downloadTimesOut) {
        await new Promise((_, reject) => signal.addEventListener('abort', () => reject(error('REQUEST_CANCELLED')), { once: true }));
      }
      if (++downloads === 1 && endDuringDownload) {
        downloadStarted.resolve();
        await finishDownload.promise;
      }
      return { bytes: png };
    };
    const runtime = new Native();
    runtime.acceptsImages = true;
    runtime.acceptsSteeringImages = scenario !== 'files and image metadata';
    const first = Promise.withResolvers();
    let active = false;
    runtime.prompt = async (thread, text, { images } = {}) => {
      runtime.prompts.push({ thread, text, images });
      if (runtime.prompts.length === 1) {
        active = true;
        await first.promise;
        active = false;
      }
      return { status: 'completed' };
    };
    runtime.close = async () => { first.resolve(); finishDownload.resolve(); };
    runtime.steerTarget = () => active ? 'held-turn' : null;
    const steers = [];
    runtime.steer = async (thread, target, text, { images }) => {
      steers.push({ thread, target, text, images });
      return scenario !== 'native rejection';
    };
    const f = await setup(t, { hub, runtime });
    hub.message({ attachments: [original] });
    await until(() => active);
    hub.message({ event: ids[8], source: ids[10], seq: 2, author: null, body: '', steering: true, attachments: [image, file] });

    if (endDuringDownload) {
      await downloadStarted.promise;
    } else {
      await until(() => steers.length > 0, downloadTimesOut ? 8000 : undefined);
      const [steered] = steers;
      assert.equal(steered.target, 'held-turn');
      assert.match(steered.text, new RegExp(`attachment_id=${image.attachment_id}`));
      assert.match(steered.text, new RegExp(`attachment_id=${file.attachment_id}`));
      assert.match(steered.text, /attachments_cache/);
      if (downloadTimesOut) {
        assert.equal(steered.images, undefined);
        assert.match(steered.text, /附件图片自动下载超时/);
      } else if (runtime.acceptsSteeringImages) {
        assert.deepEqual(steered.images, [{ bytes: png, mediaType: 'image/png', name: image.name }]);
        assert.match(steered.text, /已作为图片传入/);
      } else {
        assert.equal(steered.images, undefined);
        assert.match(steered.text, /仅元数据/);
        assert.equal(downloads, 0);
      }
      if (scenario === 'native rejection') {
        await until(() => f.store.event(ids[8])?.state === 'queued');
      } else {
        await until(() => hub.reports.some(report => report.steered_input?.message_id === ids[10]));
        assert.equal(f.store.event(ids[8]).state, 'completed');
      }
    }
    assert.deepEqual(f.instance.routes.get(projectId).attachmentStatus.attachments, [original]);
    first.resolve();
    if (endDuringDownload) {
      await until(() => !f.instance.routes.get(projectId).steering);
      finishDownload.resolve();
    }
    await until(() => f.store.cursor(projectId) === 2);
    if (scenario === 'native rejection' || endDuringDownload) {
      assert.equal(runtime.prompts.length, 2);
      assert.deepEqual(runtime.prompts[1].images?.[0]?.bytes, png);
      assert.equal(steers.length, endDuringDownload ? 0 : 1);
    } else {
      assert.equal(runtime.prompts.length, 1);
      assert.equal(steers.length, 1);
    }
    assert.doesNotMatch(await readFile(path.join(f.store.dir, 'state.json'), 'utf8'), /synthetic\.png|iVBORw0KGgo/);
  });
}

test('steering requires the exact marker and refuses ambient, self-authored and contextual deliveries', async t => {
  const hub = fakeHub();
  hub.conversationKind = 'group';
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const result = await meta(); result.entries.turn_steering = true; return result; };
  const runtime = new Native();
  const first = Promise.withResolvers();
  let active;
  let steers = 0;
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    if (runtime.prompts.length === 1) { active = thread; await first.promise; active = null; }
    return { status: 'completed' };
  };
  runtime.close = async () => first.resolve();
  runtime.steerTarget = thread => thread === active ? 'synthetic-target' : null;
  runtime.steer = async () => { steers++; return true; };
  const f = await setup(t, { hub, runtime });
  hub.message();
  await until(() => active);
  hub.message({ event: ids[6], source: ids[10], seq: 2, steering: 'true' });
  hub.message({ event: ids[7], source: ids[11], seq: 3, steering: true, ambientRecipients: [
    { agent_id: agentId, membership_id: membershipId, connector_id: connectorId },
  ] });
  hub.message({ event: ids[8], source: ids[12], seq: 4, steering: true, author: agentId });
  hub.message({ event: ids[9], source: ids[13], seq: 5, steering: true });
  hub.messages.get(ids[13]).context_branch_ids = [ids[14]];
  await until(() => f.instance.routes.get(projectId).steering?.rejected.size === 3);
  assert.equal(steers, 0);
  assert.ok([ids[6], ids[7], ids[8], ids[9]].every(id => f.store.event(id)?.state === 'queued'));
  first.resolve();
  await until(() => f.store.cursor(projectId) === 5);
});

test('retired delegation skips old decisions and permits directed group work', async t => {
  const hub = fakeHub();
  hub.conversationKind = 'group';
  hub.meta = async () => ({ hub_instance_id: ids[15], entries: {
    receiver_reports: true, action_outputs: true, message_lookup: true, delegation_retired: true,
  } });
  const get = hub.get.bind(hub);
  hub.get = async (url, query) => url.includes('/interactions/')
    ? { kind: 'task_acceptance', state: 'answered', response: { decision: 'reject' } } : get(url, query);
  const f = await setup(t, { hub });
  for (const [index, type] of ['proposal.decided', 'execution_approval.decided', 'interaction.answered'].entries()) {
    hub.events.push({ event_id: ids[10 + index], event_seq: index + 1, event_type: type,
      payload: JSON.stringify({ proposal_id: ids[13], approval_id: ids[13], interaction_id: ids[13] }) });
  }
  hub.message({ seq: 4 });
  await until(() => f.store.event(eventId)?.state === 'completed');
  for (const id of ids.slice(10, 13)) assert.equal(f.store.event(id)?.state, 'skipped');
  assert.match(f.runtime.prompts[0].text, /在当前会话和已确认工作目录中按授权范围开展/);
  assert.doesNotMatch(f.runtime.prompts.map(item => item.text).join('\n'), /proposals_create|本群原生会话只讨论|历史验收结果/);
});

test('configured costs count both original and reminder native turns exactly once and obey the old Hub gate', async t => {
  for (const mode of ['standard', 'accelerated', 'legacy']) {
    const enabled = mode !== 'legacy';
    const hub = fakeHub();
    const costPosts = [];
    hub.post = async (url, body) => {
      assert.equal(url, '/api/v1/receiver-costs/sync');
      costPosts.push(structuredClone(body));
      return { connector_id: connectorId, accepted: body.scopes.map(scope => ({ scope_id: scope.scope_id, revision: scope.revision })) };
    };
    hub.meta = async () => ({ hub_instance_id: ids[15], entries: { receiver_reports: true, action_outputs: true,
      message_lookup: true, receiver_runtime: true, receiver_session_usage: true, receiver_cost_estimates: enabled, receiver_lifetime_costs: enabled } });
    const runtime = new Native();
    runtime.getMetadata = () => ({ model: 'synthetic-cost-model' });
    if (mode === 'accelerated') runtime.canUseConfiguredPrices = () => false;
    runtime.prompt = async (threadId, text) => {
      runtime.prompts.push({ threadId, text });
      const n = runtime.prompts.length, turnId = `native-cost-${n}`;
      runtime.emit('native-turn-started', { threadId, turnId });
      const data = { threadId, turnId, tokenUsage: { total: { inputTokens: 1000 * n, outputTokens: 20 * n,
        cachedInputTokens: 900 * n, cacheWriteInputTokens: 5 * n, reasoningOutputTokens: 0 } } };
      runtime.emit('usage', data);
      runtime.emit('usage', data); // duplicate absolute snapshot must not double charge
      runtime.emit('native-turn-completed', { threadId, turnId, status: 'completed' });
      return { status: 'completed', finalAnswer: n === 1 };
    };
    const f = await setup(t, { hub, runtime, prices: [{ model_id: 'synthetic-cost-model', currency: 'USD',
      input_per_million: '2', output_per_million: '4', cache_read_per_million: '0.2', cache_write_per_million: '3' }] });
    hub.message();
    await until(() => f.store.event(eventId)?.state === 'completed');
    await until(() => hub.reports.at(-1)?.queue?.in_flight === 0);
    assert.equal(runtime.prompts.length, 2);
    const block = hub.reports.at(-1).runtime;
    if (mode === 'accelerated') {
      assert.equal(block.cost_estimates.latest_turn.quality, 'unknown');
      assert.deepEqual(block.cost_estimates.session.amounts, []);
      assert.equal(block.session_usage.cache_write_input_tokens.value, 10);
    } else if (enabled) {
      assert.equal(block.cost_estimates.latest_turn.amounts[0].amount, '0.000465');
      assert.equal(block.cost_estimates.session.amounts[0].amount, '0.00093');
      assert.equal(block.cost_estimates.session.completeness, 'complete');
      assert.equal(block.usage.cache_write_input_tokens.value, 5);
      assert.equal(block.session_usage.cache_write_input_tokens.value, 10);
      await f.instance.pollRoute(f.instance.routes.get(projectId));
      assert.equal(f.instance.costLedger.snapshot(f.instance.routes.get(projectId).costKey).session.amounts[0].amount, '0.00093');
      await f.instance.syncCosts();
      assert.equal(costPosts.filter(post => post.scopes.length).at(-1).scopes[0].estimate.amounts[0].amount, '0.00093');
      await f.instance.stop();
      hub.visible = false;
      const beforeRestart = costPosts.length;
      const restarted = await createConnector({ config: f.config, hub, runtime: new Native(), store: await Store.open(f.store.dir), log });
      try {
        assert.equal(restarted.routes.size, 0);
        assert.deepEqual(costPosts.slice(beforeRestart).map(post => post.scopes.length), [0, 1]);
        assert.equal(costPosts.at(-1).scopes[0].estimate.amounts[0].amount, '0.00093');
        assert.ok(hub.commands.some(command => command.operation === 'receivers.renew' && command.project === '00000000-0000-0000-0000-000000000000'));
      } finally { await restarted.stop(); }
    } else {
      assert.equal(block.cost_estimates, undefined);
      assert.equal(block.usage.cache_write_input_tokens, undefined);
      assert.equal(block.session_usage.cache_write_input_tokens, undefined);
      assert.equal(f.store.snapshot().costStates, undefined);
      assert.equal(costPosts.length, 0);
    }
    await f.instance.stop();
  }
});

test('lifetime-only negotiation synchronizes owned history with zero routes and without model or runtime gates', async t => {
  const hub = fakeHub();
  hub.visible = false;
  hub.meta = async () => ({ hub_instance_id: ids[15], entries: { receiver_reports: true, action_outputs: true,
    message_lookup: true, receiver_lifetime_costs: true } });
  const posts = [];
  hub.post = async (url, body) => { posts.push(structuredClone(body)); return { connector_id: connectorId,
    accepted: body.scopes.map(scope => ({ scope_id: scope.scope_id, revision: scope.revision })) }; };
  const f = await setup(t, { hub, before: async store => {
    await store.setCostState('a'.repeat(64), { context: { hubInstanceId: ids[15], connectorId }, revision: 4,
      session: { amounts: [{ currency: 'USD', amount: '0.123' }], quality: 'estimated', completeness: 'partial', source: 'receiver.configured_prices' } });
    await store.setCostState('b'.repeat(64), { context: { hubInstanceId: ids[15], connectorId: ids[14] }, revision: 4,
      session: { amounts: [{ currency: 'USD', amount: '999' }], quality: 'estimated', completeness: 'partial', source: 'receiver.configured_prices' } });
  } });
  assert.deepEqual(posts.map(post => post.scopes.length), [0, 1]);
  assert.equal(posts[1].scopes[0].scope_id, 'a'.repeat(64));
  assert.equal(f.runtime.prompts.length, 0);
  assert.equal(hub.commands.some(command => command.operation === 'receivers.renew' && command.project === '00000000-0000-0000-0000-000000000000'), true);
});

const modelRegistry = [{ model_id: 'synthetic-model', reasoning_efforts: ['medium', 'high'] }];

test('account quotas synchronize without routes, require the gate, retain failed values and clear logout', async t => {
  const hub = fakeHub(), runtime = new Native();
  hub.visible = false;
  let enabled = true;
  hub.meta = async () => ({ hub_instance_id: ids[15], entries: { receiver_reports: true, action_outputs: true,
    message_lookup: true, receiver_quotas: enabled } });
  const posts = [];
  hub.post = async (url, body) => {
    assert.equal(url, '/api/v1/receiver-quotas/sync');
    posts.push(structuredClone(body));
    assert.ok(hub.commands.some(item => item.operation === 'receivers.renew'));
    return { connector_id: connectorId, accepted_observed_at: body.snapshot?.observed_at ?? null };
  };
  let snapshot = { observed_at: new Date().toISOString(), meters: [{ id: 'five_hour', label: '5 小时',
    kind: 'window', unit: 'percent', remaining: '37', quality: 'reported' }] };
  runtime.readQuotaSnapshot = async () => structuredClone(snapshot);
  const f = await setup(t, { hub, runtime });
  assert.equal(f.instance.routes.size, 0);
  assert.equal(posts.length, 1);
  assert.ok(hub.commands.some(item => item.operation === 'receivers.renew' && item.project === '00000000-0000-0000-0000-000000000000'));
  let now = Date.now();
  f.instance.quotaSync.now = () => now;
  runtime.emit('native-turn-completed', {});
  await f.instance.syncQuotas();
  assert.equal(posts.length, 1, 'turn completion respects the 30-second minimum');
  now += 31000;
  runtime.readQuotaSnapshot = async () => { throw Object.assign(new Error('PRIVATE_NATIVE_ERROR'), { code: 'rate_limited' }); };
  await f.instance.syncQuotas();
  assert.equal(posts.at(-1).snapshot.meters[0].remaining, '37');
  assert.equal(posts.at(-1).snapshot.observed_at, snapshot.observed_at);
  assert.equal(posts.at(-1).snapshot.error.code, 'rate_limited');
  assert.ok(!JSON.stringify(posts).includes('PRIVATE_NATIVE_ERROR'));
  now += 31000;
  runtime.readQuotaSnapshot = async () => null;
  f.instance.quotaSync.changed();
  await f.instance.syncQuotas();
  assert.equal(posts.at(-1).snapshot, null);
  enabled = false;
  await f.instance.discover();
  now += 900000;
  f.instance.quotaSync.changed();
  const before = posts.length;
  await f.instance.syncQuotas();
  assert.equal(posts.length, before, 'old Hub receives no new endpoint calls');
  assert.ok(!JSON.stringify(f.store.snapshot()).includes('five_hour'), 'account snapshot is not written into route state');
});

test('shutdown fences an in-flight account refresh before releasing its lease', async t => {
  const hub = fakeHub(), runtime = new Native();
  hub.visible = false;
  hub.meta = async () => ({ hub_instance_id: ids[15], entries: { receiver_reports: true, action_outputs: true,
    message_lookup: true, receiver_quotas: true } });
  const posts = [];
  hub.post = async (url, body) => { posts.push(structuredClone(body)); return {
    connector_id: connectorId, accepted_observed_at: body.snapshot?.observed_at ?? null }; };
  runtime.readQuotaSnapshot = async () => null;
  const f = await setup(t, { hub, runtime });
  f.instance.quotaSync.now = () => Date.now() + 31000;
  let finish, reading = false;
  runtime.readQuotaSnapshot = () => { reading = true; return new Promise(resolve => { finish = resolve; }); };
  f.instance.quotaSync.changed();
  const pending = f.instance.syncQuotas();
  await until(() => reading);
  const before = posts.length;
  await f.instance.stop();
  finish(null);
  await pending;
  assert.equal(posts.length, before);
});

test('a logged-out native startup clears the previous quota even without routes', async t => {
  const hub = fakeHub(), runtime = new Native();
  hub.visible = false;
  hub.meta = async () => ({ hub_instance_id: ids[15], entries: { receiver_reports: true, action_outputs: true,
    message_lookup: true, receiver_quotas: true } });
  const posts = [];
  hub.post = async (url, body) => { posts.push(structuredClone(body)); return { connector_id: connectorId, accepted_observed_at: null }; };
  runtime.start = async () => { throw error('CODEX_AUTH_REQUIRED'); };
  await assert.rejects(setup(t, { hub, runtime }), { code: 'CODEX_AUTH_REQUIRED' });
  assert.equal(posts.length, 1);
  assert.equal(posts[0].snapshot, null);
  assert.ok(hub.commands.some(item => item.operation === 'receivers.renew'));
  assert.ok(hub.commands.some(item => item.operation === 'receivers.release'));
});

test('a receiver that cannot start never leaves a terminal failed workspace receipt on the Hub', async t => {
  // User 2026-11-07: a signed-out start (or a refused report) left the Hub session failed until a manual
  // new session. A workspace Hub only takes reports that carry a receipt, so nothing is reported and the
  // generation stays pending; an old Hub still gets the transient route error.
  for (const code of ['CODEX_AUTH_REQUIRED', 'PROCESS_EXIT']) {
    const hub = workspaceHub(), runtime = new Native();
    runtime.start = async () => { throw error(code); };
    await assert.rejects(workspaceSetup(t, { hub, runtime }), { code });
    assert.ok(hub.reports.every(item => item.workspace?.state !== 'failed'), `${code}: no failed workspace receipt`);
    assert.ok(hub.commands.some(item => item.operation === 'receivers.release'), `${code}: the lease is released`);

    const legacy = fakeHub(), legacyRuntime = new Native();
    legacyRuntime.start = async () => { throw error(code); };
    await assert.rejects(setup(t, { hub: legacy, runtime: legacyRuntime }), { code });
    assert.equal(legacy.reports.filter(item => item.error).at(-1)?.error.code, code === 'CODEX_AUTH_REQUIRED' ? 'auth_required' : 'agent_start_failed');
  }
});

test('a session that cannot open because the Harness sign-in expired stops for sign-in without a failed receipt', async t => {
  const exitCode = process.exitCode;
  t.after(() => { process.exitCode = exitCode; });
  const hub = workspaceHub(), runtime = new Native();
  runtime.open = async options => { runtime.opened.push(options); throw error('CODEX_AUTH_REQUIRED'); };
  const f = await workspaceSetup(t, { hub, runtime });
  await until(() => f.instance.stopped);
  await f.instance.stop();
  assert.ok(runtime.opened.length >= 1, 'a session open was attempted');
  assert.ok(hub.reports.every(item => item.workspace?.state !== 'failed'), 'no terminal failed receipt');
  assert.equal(f.store.binding(projectId)?.workspaceReceipt?.state ?? null, null, 'no failed receipt was stored either');
});

function controlledHub() {
  const hub = fakeHub();
  const meta = hub.meta;
  hub.modelSyncs = [];
  hub.modelSelection = { revision: 1, model_id: 'synthetic-model', reasoning_effort: 'high' };
  hub.meta = async () => { const result = await meta(); result.entries.receiver_model_settings = true; return result; };
  hub.post = async (url, body) => {
    assert.equal(url, '/api/v1/receiver-model-settings/sync');
    hub.modelSyncs.push(structuredClone(body));
    return { connector_id: connectorId, receiver_instance_id: body.receiver_instance_id, catalog: body.catalog,
      revision: hub.modelSelection.revision, desired: structuredClone(hub.modelSelection) };
  };
  return hub;
}
class SettingsNative extends Native {
  constructor() { super(); this.metadata = new Map(); }
  async open(options) {
    this.opened.push(structuredClone(options));
    if (this.rejectHigh && options.settings?.reasoningEffort === 'high') throw error('CODEX_UNSUPPORTED');
    const id = options.savedThreadId ?? `thread-${this.opened.length}`;
    this.metadata.set(id, { model: options.settings?.model, reasoningEffort: options.settings?.reasoningEffort });
    return id;
  }
  getMetadata(id) { return this.metadata.get(id); }
}

test('Codex synchronizes a pending model selection with no conversation and uses the global renewal path', async t => {
  const hub = controlledHub();
  hub.visible = false;
  const f = await setup(t, { hub, models: modelRegistry });
  assert.ok(hub.commands.some(item => item.operation === 'receivers.renew' && item.project === '00000000-0000-0000-0000-000000000000'));
  assert.equal(hub.modelSyncs.at(-1).receipt.state, 'pending');
  assert.equal(f.runtime.opened.length, 0);
});

test('receiver default is fetched without a conversation and refreshed without changing selectable catalog or route intent', async t => {
  const hub = controlledHub();
  hub.visible = false;
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const value = await meta(); value.entries.receiver_native_model_defaults = true; return value; };
  const runtime = new SettingsNative();
  let observed = { model: 'synthetic-default', modelProvider: 'openai', reasoningEffort: 'high' };
  runtime.readNativeModelDefault = async () => observed;
  const f = await setup(t, { hub, runtime, models: modelRegistry });
  await until(() => hub.modelSyncs.some(body => body.catalog.native_default?.model_id === 'synthetic-default'));
  const catalogVersion = hub.modelSyncs.at(-1).catalog.version;
  assert.equal(runtime.opened.length, 0);
  observed = { model: 'another-default', modelProvider: 'openai', reasoningEffort: 'low' };
  await f.instance.refreshNativeModelDefault();
  await until(() => hub.modelSyncs.at(-1)?.catalog.native_default?.model_id === 'another-default');
  assert.equal(hub.modelSyncs.at(-1).catalog.version, catalogVersion);
  assert.equal(hub.modelSyncs.at(-1).catalog.native_default.reasoning_effort, 'low');
  assert.equal(hub.modelSyncs.at(-1).receipt.state, 'pending');
  assert.equal(runtime.opened.length, 0);
  observed = null;
  await f.instance.refreshNativeModelDefault();
  assert.equal(f.instance.modelSettings.nativeDefault.model_id, 'another-default');
});

function catalogHub() {
  const hub = controlledHub();
  hub.visible = false;
  const meta = hub.meta;
  hub.meta = async () => {
    const value = await meta();
    Object.assign(value.entries, { receiver_native_model_defaults: true, receiver_model_settings_intent_read: true,
      receiver_route_model_overrides: true, receiver_branch_model_overrides: true, receiver_model_service_tiers: true });
    return value;
  };
  const get = hub.get.bind(hub);
  hub.get = async (url, query) => url.endsWith('/receiver-model-settings/intent')
    ? { connector_id: connectorId, receiver_instance_id: query.receiver_instance_id, revision: 0, route_overrides: [] }
    : get(url, query);
  return hub;
}

test('first connection warms one catalog without a conversation, then republishes only on changes', async t => {
  const hub = catalogHub();
  const runtime = new SettingsNative();
  let reads = 0;
  runtime.readNativeModelDefault = async () => ({ model: 'synthetic-model', reasoningEffort: 'high' });
  runtime.readModelServiceTiers = async () => ({ provider: 'openai', speed_billing: 'chatgpt',
    models: [{ model_id: 'synthetic-model', service_tiers: [++reads === 1 ? 'fast' : 'ultrafast'] }] });
  const { instance, dir } = await setup(t, { hub, runtime, models: modelRegistry });
  const catalogs = () => hub.modelSyncs.filter(body => body.catalog);
  await until(() => catalogs().length === 1);
  assert.equal(catalogs()[0].catalog_refresh, undefined);
  assert.equal(catalogs()[0].catalog.native_default.reasoning_effort, 'high');
  assert.deepEqual(catalogs()[0].catalog.models[0].service_tiers, ['fast']);
  await instance.discover();
  assert.equal(reads, 1);
  runtime.emit('service-tiers-changed');
  await until(() => catalogs().length === 2);
  assert.deepEqual(catalogs()[1].catalog.models[0].service_tiers, ['ultrafast']);
  instance.config.configFile = path.join(dir, 'config.json');
  await writeFile(instance.config.configFile, JSON.stringify({ hub: { base_url: instance.config.hub.baseUrl },
    codex: {}, models: [] }));
  await instance.discover();
  await until(() => catalogs().length === 3);
  assert.deepEqual(catalogs()[2].catalog.models, []);
  await instance.discover();
  assert.equal(reads, 3);
  assert.equal(runtime.opened.length, 0);
});

test('an account change during catalog discovery discards late speed and default evidence', async t => {
  const hub = catalogHub();
  const runtime = new SettingsNative();
  const old = Promise.withResolvers();
  const speed = tier => ({ provider: 'openai', speed_billing: 'chatgpt',
    models: [{ model_id: 'synthetic-model', service_tiers: [tier] }] });
  runtime.readNativeModelDefault = () => old.promise.then(() => ({ model: 'old-model', reasoningEffort: 'low' }));
  runtime.readModelServiceTiers = () => old.promise.then(() => speed('fast'));
  const { instance } = await setup(t, { hub, runtime, models: modelRegistry });
  try {
    await until(() => instance.preparingCatalog);
    runtime.readNativeModelDefault = async () => ({ model: 'synthetic-model', reasoningEffort: 'high' });
    runtime.readModelServiceTiers = async () => speed('ultrafast');
    runtime.emit('service-tiers-changed');
    await until(() => hub.modelSyncs.some(body => body.catalog));
  } finally { old.resolve(); }
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(hub.modelSyncs.filter(body => body.catalog).length, 1);
  assert.equal(instance.modelSettings.nativeDefault.model_id, 'synthetic-model');
  assert.deepEqual(instance.modelSettings.catalog.models[0].service_tiers, ['ultrafast']);
});

test('friend profile refresh joins background discovery and publishes native effort and speed together', async t => {
  const hub = catalogHub();
  const runtime = new SettingsNative();
  const observed = Promise.withResolvers();
  let reads = 0;
  runtime.readNativeModelDefault = () => { reads++; return observed.promise; };
  runtime.readModelServiceTiers = async () => ({ provider: 'openai', speed_billing: 'chatgpt',
    models: [{ model_id: 'synthetic-model', service_tiers: ['ultrafast'] }] });
  const { instance, dir } = await setup(t, { hub, runtime, models: modelRegistry });
  await until(() => reads === 1);
  instance.config.configFile = path.join(dir, 'config.json');
  await writeFile(instance.config.configFile, JSON.stringify({ hub: { base_url: instance.config.hub.baseUrl },
    codex: {}, models: modelRegistry }));
  const refresh = instance.syncSavedModelCatalog(ids[8]);
  await new Promise(resolve => setTimeout(resolve, 25));
  observed.resolve({ model: 'synthetic-model', modelProvider: 'openai', reasoningEffort: 'high' });
  await refresh;
  const report = hub.modelSyncs.find(body => body.catalog_refresh?.request_id === ids[8]);
  assert.equal(hub.modelSyncs.filter(body => body.catalog).length, 1);
  assert.equal(reads, 1);
  assert.equal(report?.catalog_refresh.success, true);
  assert.equal(report.supports_service_tiers, true);
  assert.deepEqual(report.catalog.models[0].service_tiers, ['ultrafast']);
  assert.equal(report.catalog.native_default?.reasoning_effort, 'high');
  assert.equal(runtime.opened.length, 0);
});

test('Codex provider selections reach native settings and both receipt scopes without identity loss', async t => {
  const hub = controlledHub(), runtime = new SettingsNative();
  const registry = ['provider-a', 'provider-b'].map(provider => ({ provider, model_id: 'synthetic-model', reasoning_efforts: ['high'] }));
  const meta = hub.meta.bind(hub), post = hub.post.bind(hub);
  let override = null;
  hub.meta = async () => { const value = await meta(); Object.assign(value.entries,
    { receiver_model_providers: true, receiver_route_model_overrides: true }); return value; };
  hub.modelSelection.provider = 'provider-a';
  hub.post = async (url, body) => ({ ...await post(url, body), route_overrides: override ? [override] : [] });
  const f = await setup(t, { hub, runtime, models: registry });
  assert.equal(runtime.opened.at(-1).settings.modelProvider, 'provider-a');
  assert.equal(hub.modelSyncs.at(-1).receipt.provider, 'provider-a');
  override = { project_id: projectId, membership_id: membershipId, revision: 1,
    provider: 'provider-b', model_id: 'synthetic-model', reasoning_effort: 'high' };
  await f.instance.syncModelSettings();
  assert.equal(runtime.opened.at(-1).settings.modelProvider, 'provider-b');
  const routeReceipt = hub.modelSyncs.flatMap(item => item.route_receipts ?? []).find(item => item.route_revision === 1 && item.state === 'applied');
  assert.equal(routeReceipt.provider, 'provider-b');
  override = { ...override, revision: 2, model_id: null, reasoning_effort: null };
  delete override.provider;
  await f.instance.syncModelSettings();
  assert.equal(runtime.opened.at(-1).settings.modelProvider, 'provider-a');
});

test('Codex keeps a running turn on its original settings and resumes its history before the next input', async t => {
  const hub = controlledHub(), runtime = new SettingsNative();
  const f = await setup(t, { hub, runtime, models: modelRegistry });
  const original = f.instance.routes.get(projectId).threadId;
  let finish;
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    if (runtime.prompts.length === 1) return new Promise(resolve => { finish = resolve; });
    return { status: 'completed' };
  };
  hub.message();
  await until(() => runtime.prompts.length === 1);
  hub.modelSelection = { revision: 2, model_id: 'synthetic-model', reasoning_effort: 'medium' };
  await f.instance.syncModelSettings();
  assert.equal(hub.modelSyncs.at(-1).receipt.state, 'deferred');
  assert.equal(runtime.opened.length, 1);
  finish({ status: 'completed' });
  await until(() => !f.instance.routes.get(projectId).executing);
  hub.message({ event: ids[7], source: ids[8], seq: 2 });
  await until(() => runtime.prompts.length === 2);
  assert.equal(runtime.opened.at(-1).savedThreadId, original);
  assert.deepEqual(runtime.opened.at(-1).settings, { model: 'synthetic-model', reasoningEffort: 'medium' });
  assert.equal(runtime.prompts[1].thread, original);
});

for (const ingested of [false, true]) test(`Codex drains a queued input on the running settings while a route override is deferred (ingested: ${ingested})`, async t => {
  const hub = controlledHub(), runtime = new SettingsNative();
  const meta = hub.meta.bind(hub), post = hub.post.bind(hub);
  let override;
  hub.meta = async () => {
    const result = await meta();
    result.entries.receiver_route_model_overrides = true;
    return result;
  };
  hub.post = async (...args) => ({ ...await post(...args), route_overrides: override ? [override] : [] });
  const f = await setup(t, { hub, runtime, models: modelRegistry });
  const release = Promise.withResolvers();
  const close = runtime.close.bind(runtime);
  runtime.close = async thread => { release.resolve(); await close(thread); };
  runtime.prompt = async (thread, text, { beforeInput }) => {
    if (runtime.prompts.length === 1) {
      override = { ...override, revision: 2 };
      await f.instance.syncModelSettings();
    }
    await beforeInput();
    runtime.prompts.push({ thread, effort: runtime.metadata.get(thread).reasoningEffort });
    if (runtime.prompts.length === 1) await release.promise;
    return { status: 'completed' };
  };
  hub.message();
  await until(() => runtime.prompts.length === 1);
  hub.message({ event: ids[7], source: ids[8], seq: 2 });
  if (ingested) await f.instance.pullInbox(f.instance.routes.get(projectId));
  override = { project_id: projectId, membership_id: membershipId, revision: 1,
    model_id: 'synthetic-model', reasoning_effort: 'medium' };
  await f.instance.syncModelSettings();
  assert.ok(hub.modelSyncs.at(-1).route_receipts.some(receipt => receipt.state === 'deferred'));
  assert.equal(runtime.opened.length, 1);
  release.resolve();
  await until(() => f.store.event(ids[7])?.state === 'completed');
  assert.deepEqual(runtime.prompts.map(input => input.effort), ['high', 'high']);
  await until(() => runtime.opened.length === 2);
  assert.equal(runtime.opened.at(-1).settings.reasoningEffort, 'medium');
});

test('Codex model-setting rejection blocks queued input until a corrected Hub revision is confirmed', async t => {
  const hub = controlledHub(), runtime = new SettingsNative();
  runtime.rejectHigh = true;
  const f = await setup(t, { hub, runtime, models: modelRegistry });
  assert.equal(hub.modelSyncs.at(-1).receipt.state, 'failed');
  hub.message();
  await new Promise(resolve => setTimeout(resolve, 40));
  assert.equal(runtime.prompts.length, 0);
  hub.modelSelection = { revision: 2, model_id: 'synthetic-model', reasoning_effort: 'medium' };
  await f.instance.syncModelSettings();
  assert.equal(hub.modelSyncs.at(-1).receipt.state, 'applied');
  await until(() => runtime.prompts.length === 1);
});

test('an optional group notification completes silently, acknowledges and never replays after restart', async t => {
  const hub = fakeHub();
  hub.conversationKind = 'group';
  // The current setting may be off already: the event freezes why it was delivered.
  const f = await setup(t, { hub });
  hub.message({ author: null, ambientRecipients: [{ agent_id: agentId, membership_id: membershipId, connector_id: connectorId }] });
  await until(() => hub.reports.at(-1)?.last_outcome?.outcome === 'no_public_reply');
  await until(() => hub.commands.some(command => command.operation === 'inbox.ack' && command.payload.through_event_cursor === 1));
  assert.equal(f.runtime.prompts.length, 1);
  assert.match(f.runtime.prompts[0].text, /未定向提及你的用户群消息/);
  assert.match(f.runtime.prompts[0].text, /静默处理后正常结束/);
  assert.equal(f.store.event(eventId).state, 'completed');
  assert.equal(hub.commands.some(command => command.operation === 'messages.send'), false);
  await f.instance.pollRoute(f.instance.routes.get(projectId));
  assert.equal(f.runtime.prompts.length, 1);
  await f.instance.stop();
  const runtime = new Native();
  const restarted = await createConnector({ config: f.config, hub, runtime, store: await Store.open(f.store.dir), log });
  try {
    await restarted.pollRoute(restarted.routes.get(projectId));
    assert.equal(runtime.prompts.length, 0);
  } finally { await restarted.stop(); }
});

test('stale and malformed optional recipients are skipped and acknowledged without a Codex prompt', async t => {
  const hub = fakeHub();
  hub.conversationKind = 'group';
  const f = await setup(t, { hub });
  for (const [index, ambientRecipients] of [
    [{ agent_id: agentId, membership_id: ids[10], connector_id: connectorId }],
    [{ agent_id: agentId, membership_id: membershipId, connector_id: ids[10] }],
    'SYNTHETIC_PRIVATE_MALFORMED',
  ].entries()) {
    const seq = index + 1;
    hub.message({ event: ids[7 + index], seq, author: null, ambientRecipients });
    await until(() => f.store.event(ids[7 + index])?.state === 'skipped');
    assert.equal(f.store.event(ids[7 + index]).reason, 'stale_ambient_recipient');
  }
  await until(() => hub.commands.some(command => command.operation === 'inbox.ack' && command.payload.through_event_cursor === 3));
  assert.equal(f.runtime.prompts.length, 0);
  assert.equal((await readFile(f.store.file, 'utf8')).includes('SYNTHETIC_PRIVATE_MALFORMED'), false);
});

test('a directed member keeps its invitation when peers receive ambient notices, with empty and old-Hub payload compatibility', async t => {
  const hub = fakeHub();
  hub.conversationKind = 'group';
  const f = await setup(t, { hub });
  for (const [index, ambientRecipients] of [
    [{ agent_id: ids[9], membership_id: ids[10], connector_id: ids[11] }],
    [],
    undefined,
  ].entries()) {
    const event = ids[7 + index];
    hub.message({ event, seq: index + 1, author: index === 0 ? null : ids[9], ambientRecipients });
    await until(() => f.store.event(event)?.state === 'completed');
    assert.match(f.runtime.prompts[index].text, /需要你回应的定向消息/);
    assert.doesNotMatch(f.runtime.prompts[index].text, /未定向提及/);
  }
  assert.equal(f.runtime.prompts.length, 3);
});

test('a message is leased before delivery, output is queried, and only IDs persist', async t => {
  const f = await setup(t);
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  assert.equal(f.runtime.prompts.length, 1);
  assert.match(f.runtime.prompts[0].text, new RegExp(actionIdOf(eventId)));
  assert.ok(f.hub.reports.some(report => report.activity === 'responding'));
  await until(() => f.hub.reports.at(-1).activity === 'idle');
  assert.equal(f.hub.reports.at(-1).last_outcome.outcome, 'no_public_reply');
  const persisted = await readFile(f.store.file, 'utf8');
  for (const secret of ['SYNTHETIC_BODY', 'MUST_NOT_PERSIST', 'SYNTHETIC_SECRET', 'SYNTHETIC_TOKEN']) assert.equal(persisted.includes(secret), false);
  assert.equal(f.hub.commands.filter(command => command.operation === 'messages.send').length, 0);
  assert.equal(f.store.cursor(projectId), 1);
});

function workspaceHub() {
  const hub = fakeHub();
  hub.workspace = { generation: 0, request_id: null, requested_path: null, history_after_event_seq: 0, state: 'pending', applied: null };
  const meta = hub.meta.bind(hub), get = hub.get.bind(hub), command = hub.command.bind(hub);
  hub.meta = async () => { const result = await meta(); result.entries.receiver_workspaces = true; return result; };
  hub.get = async (url, query) => {
    const result = await get(url, query);
    if (url.endsWith('/participation/context')) result.workspace = structuredClone(hub.workspace);
    return result;
  };
  hub.command = async (id, operation, payload, key) => {
    if (operation === 'receivers.report' && hub.workspace.generation > 0 && !payload.workspace) throw error('PARTICIPATION_STALE', 409);
    return command(id, operation, payload, key);
  };
  return hub;
}

async function workspaceSetup(t, extra = {}) {
  const hub = extra.hub ?? workspaceHub();
  return setup(t, { ...extra, hub, before: async store => {
    await mkdir(path.join(path.dirname(store.dir), 'work'));
    await extra.before?.(store);
  } });
}

test('extension imports default empty only for fresh native sessions and apply exact selected generation', async t => {
  const hub = workspaceHub(), runtime = new Native(), posts = [];
  const originalMeta = hub.meta.bind(hub);
  hub.meta = async () => { const meta = await originalMeta(); meta.entries.receiver_extensions = true; return meta; };
  hub.post = async (url, body) => {
    assert.equal(url, '/api/v1/receiver-extensions/sync'); posts.push(structuredClone(body));
    return { connector_id: connectorId, receiver_instance_id: body.receiver_instance_id, catalog: body.catalog, online: true };
  };
  runtime.extensionsSupported = () => true;
  runtime.getExtensionsReceipt = id => {
    const intent = runtime.opened[Number(id.split('-').at(-1)) - 1]?.extensions;
    return intent ? { catalog_version: intent.catalog_version, extension_ids: [...intent.extension_ids], state: 'applied' } : null;
  };
  const f = await workspaceSetup(t, { hub, runtime, extensions: [{ extension_id: 'fixture-docs', kind: 'mcp', display_name: 'Fixed docs',
    mcp: { transport: 'http', url: 'https://example.invalid/mcp' } }] });
  assert.equal(posts[0].catalog.exclusive_selection, true);
  assert.deepEqual(runtime.opened[0].extensions.extension_ids, []);
  assert.equal(hub.reports.at(-1).workspace.extensions.state, 'applied');
  hub.workspace = { ...hub.workspace, generation: 1, request_id: ids[9], extensions: {
    catalog_version: posts[0].catalog.version, extension_ids: ['fixture-docs'] } };
  await f.instance.discover();
  assert.deepEqual(runtime.opened.at(-1).extensions, hub.workspace.extensions);
  assert.deepEqual(hub.reports.at(-1).workspace.extensions.extension_ids, ['fixture-docs']);
  runtime.prompt = async () => { throw Object.assign(error('EXTENSIONS_CHANGED'), { nativeInputNotSubmitted: true }); };
  hub.message({ seq: 101 });
  await until(() => hub.reports.some(report => report.workspace?.extensions?.state === 'failed'));
  const failed = hub.reports.findLast(report => report.workspace?.extensions?.state === 'failed').workspace;
  assert.equal(failed.state, 'failed');
  assert.equal(failed.extensions.error_code, 'catalog_changed');
  assert.deepEqual(failed.extensions.extension_ids, ['fixture-docs']);
  assert.equal(f.store.binding(projectId).workspaceReceipt.extensions.state, 'failed');
  assert.equal(f.instance.routes.get(projectId).frozen, true);
  await until(() => f.store.event(eventId)?.state === 'failed');
  await until(() => !f.instance.routes.get(projectId).executing);
  assert.equal(f.store.queueCounts(projectId).unknown, 0);
  hub.workspace = { ...hub.workspace, generation: 2, request_id: ids[10], extensions: {
    catalog_version: posts[0].catalog.version, extension_ids: [], definition_versions: {} } };
  runtime.prompt = async (thread, text) => { runtime.prompts.push({ thread, text }); return { status: 'completed' }; };
  await f.instance.discover();
  assert.equal(hub.reports.at(-1).workspace.state, 'ready');
  hub.message({ event: ids[12], source: ids[13], seq: 102 });
  await until(() => f.store.event(ids[12])?.state === 'completed');
  assert.equal(f.store.queueCounts(projectId).unknown, 0);
});

test('extension support preserves existing legacy native sessions and never sends new fields to an old Hub', async t => {
  const hub = workspaceHub(), runtime = new Native(), posts = [];
  const originalMeta = hub.meta.bind(hub);
  hub.meta = async () => { const meta = await originalMeta(); meta.entries.receiver_extensions = true; return meta; };
  hub.post = async (url, body) => { posts.push(body); return { connector_id: connectorId, receiver_instance_id: body.receiver_instance_id, catalog: body.catalog, online: true }; };
  runtime.extensionsSupported = () => true;
  const f = await workspaceSetup(t, { hub, runtime, before: store => store.setBinding(projectId, { membershipId, agentId, connectorId,
    sessionId: 'saved-legacy', workspaceGeneration: 0, workspaceRequestId: null, workspaceRequestedPath: null }) });
  assert.equal(runtime.opened[0].savedThreadId, 'saved-legacy');
  assert.equal(runtime.opened[0].extensions, undefined);
  assert.equal(hub.reports.at(-1).workspace.extensions, undefined);
  await f.instance.stop();
  const old = await workspaceSetup(t);
  assert.equal(old.runtime.opened[0].extensions, undefined);
  assert.equal(old.hub.reports.at(-1).workspace.extensions, undefined);
});

test('shared selected updates freeze idle readiness before a stale ready report can block the input loop', async t => {
  const { sharedExtensionId } = await import('../../common/shared-mcp.mjs');
  const hub = workspaceHub(), runtime = new Native();
  const mcpId = ids[10], teamId = ids[11];
  const source = (id, version) => ({ mcp_id: id, team_id: teamId, version, extension_id: sharedExtensionId(id, version), display_name: 'Fixed shared',
    mcp: { transport: 'http', url: 'https://example.invalid/mcp', command: null, bearer_token_env: null, args: [], env: {}, headers_env: {} } });
  hub.shared = [source(mcpId, 1)];
  const meta = hub.meta.bind(hub), command = hub.command.bind(hub);
  hub.meta = async () => { const value = await meta(); Object.assign(value.entries, { receiver_extensions: true, receiver_shared_mcp: true }); return value; };
  hub.post = async (url, body) => ({ connector_id: connectorId, receiver_instance_id: body.receiver_instance_id, catalog: body.catalog, online: true,
    ...(body.include_shared_mcp ? { shared_mcp: hub.shared } : {}) });
  let staleReadyReports = 0;
  hub.command = async (project, operation, payload, key) => {
    if (operation === 'receivers.report' && payload.workspace?.state === 'ready' && payload.workspace.extensions?.extension_ids
      .some(id => id === sharedExtensionId(mcpId, 1) && !hub.shared.some(item => item.extension_id === id))) {
      staleReadyReports++; throw error('VALIDATION_ERROR', 422);
    }
    return command(project, operation, payload, key);
  };
  runtime.extensionsSupported = () => true;
  runtime.updateExtensions = definitions => { runtime.definitions = definitions; };
  runtime.getExtensionsReceipt = id => {
    const intent = runtime.opened[Number(id.split('-').at(-1)) - 1]?.extensions;
    return intent ? { catalog_version: intent.catalog_version, extension_ids: [...intent.extension_ids], state: 'applied' } : null;
  };
  const f = await workspaceSetup(t, { hub, runtime });
  const catalog = f.instance.extensions.catalog, entry = catalog.entries[0];
  hub.workspace = { ...hub.workspace, generation: 1, request_id: ids[9], extensions: { catalog_version: catalog.version,
    extension_ids: [entry.extension_id], definition_versions: { [entry.extension_id]: entry.definition_version } } };
  await f.instance.discover();
  const route = f.instance.routes.get(projectId);
  hub.shared.push(source(ids[12], 1));
  await f.instance.syncExtensions();
  assert.equal(route.workspace.receipt.state, 'ready');
  hub.shared[0] = source(mcpId, 2);
  await f.instance.syncExtensions();
  assert.equal(route.workspace.receipt.state, 'failed');
  assert.equal(route.workspace.receipt.extensions.error_code, 'catalog_changed');
  assert.equal(route.frozen, true);
  assert.equal(staleReadyReports, 0);
  assert.equal(runtime.prompts.length, 0);
  assert.equal(f.store.queueCounts(projectId).unknown, 0);
});

function taskHub() {
  const hub = workspaceHub();
  hub.taskArchived = false;
  hub.projectQueries = [];
  const get = hub.get.bind(hub), meta = hub.meta.bind(hub);
  hub.meta = async () => { const data = await meta(); data.entries.task_conversations = true; return data; };
  hub.get = async (url, query) => {
    const result = await get(url, query);
    const selected = url.includes(ids[12]) ? ids[12] : projectId;
    const scope = { project_id: selected, conversation_kind: 'task', group_project_id: ids[11],
      root_task_id: selected === projectId ? ids[13] : ids[14], task_description: 'SYNTHETIC_TASK_DESCRIPTION',
      task_history: hub.taskHistory ?? null,
      repository: hub.fixedPath, task_archived_at: hub.taskArchived ? '2026-11-01T00:00:00Z' : null };
    if (url === '/api/v1/projects') {
      hub.projectQueries.push(query);
      result.projects = [scope, { ...scope, project_id: ids[12], root_task_id: ids[14] }];
    }
    if (url.endsWith('/participation/context')) {
      result.project = scope;
      result.workspace.requested_path = hub.fixedPath;
      result.messages = [{ body: 'MUST_NOT_PRELOAD_GROUP_HISTORY' }];
    }
    if (url.endsWith('/inbox') && selected !== ids[12]) result.items = [];
    return result;
  };
  return hub;
}

for (const enabled of [false, true]) test(`task acceptance uses the current thread without native grants (new metadata ${enabled})`, async t => {
  const hub = taskHub();
  const get = hub.get.bind(hub), meta = hub.meta.bind(hub);
  let interaction;
  hub.meta = async () => { const result = await meta();
    if (enabled) Object.assign(result.entries, { task_acceptance_cards: true, interaction_markdown: true });
    return result;
  };
  hub.get = async (url, query) => url.includes('/interactions/') ? interaction : get(url, query);
  const f = await workspaceSetup(t, { hub, before: async store => { hub.fixedPath = path.join(path.dirname(store.dir), 'work'); } });
  const threadId = f.store.binding(ids[12]).sessionId;
  hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  assert.equal(f.runtime.prompts[0].text.includes('kind="task_acceptance"'), enabled);
  assert.equal(f.runtime.prompts[0].text.includes('body_format="markdown"'), enabled);
  assert.match(f.runtime.prompts[0].text, /payload.mentions 必须填写真实 Agent ID/);
  const card = { interaction_id: cardId, kind: 'task_acceptance', state: 'answered', task_id: ids[14],
    title: 'SYNTHETIC_ACCEPTANCE', body: 'SYNTHETIC_DELIVERY', native_ref: 'delivery:synthetic',
    acceptance: { task_id: ids[14], task_version: 7, artifact_id: ids[13] } };
  for (const [index, decision] of ['reject', 'approve'].entries()) {
    interaction = { ...card, response: { decision, text: decision === 'reject' ? 'SYNTHETIC_REQUEST_CHANGES' : null } };
    const event = ids[7 + index];
    hub.events.push({ event_id: event, event_seq: index + 2, event_type: 'interaction.answered',
      payload: JSON.stringify({ interaction_id: cardId }) });
    await until(() => f.store.event(event)?.state === 'completed');
    const prompt = f.runtime.prompts.at(-1);
    assert.equal(prompt.thread, threadId);
    assert.match(prompt.text, /不授予任何原生工具执行权限/);
    assert.doesNotMatch(prompt.text, /MUST_NOT_PRELOAD_GROUP_HISTORY/);
    if (decision === 'approve') {
      assert.match(prompt.text, /Hub 已将绑定任务完成/);
      assert.match(prompt.text, /不要自动再次执行原任务/);
    } else {
      assert.match(prompt.text, /任务保持未完成/);
      assert.match(prompt.text, /SYNTHETIC_REQUEST_CHANGES/);
    }
  }
  hub.message({ event: ids[9], source: ids[10], seq: 4 });
  await until(() => f.store.event(ids[9])?.state === 'completed');
  assert.equal(f.runtime.opened.length, 2);
  assert.equal(f.runtime.prompts.length, 4);
  assert.ok(f.runtime.prompts.every(prompt => prompt.thread === threadId));
  assert.ok(!hub.commands.some(command => ['interactions.approval_use', 'interactions.approval_finish', 'tasks.complete'].includes(command.operation)));
});

test('task scopes opt in, get distinct native contexts and archive without erasing completed events', async t => {
  const hub = taskHub();
  const f = await workspaceSetup(t, { hub, before: async store => { hub.fixedPath = path.join(path.dirname(store.dir), 'work'); } });
  assert.deepEqual(hub.projectQueries[0], { include_task_conversations: true });
  assert.equal(f.runtime.opened.length, 2);
  assert.equal(hub.reports.at(-1).capabilities.task_conversations.state, 'supported');
  assert.notEqual(f.store.binding(projectId).sessionId, f.store.binding(ids[12]).sessionId);
  const taskThread = f.store.binding(ids[12]).sessionId;
  hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  assert.equal(f.runtime.prompts.length, 1);
  assert.equal(f.runtime.prompts[0].thread, taskThread);
  assert.match(f.runtime.prompts[0].text, new RegExp(`task_id=${ids[14]}`));
  assert.match(f.runtime.prompts[0].text, /SYNTHETIC_TASK_DESCRIPTION/);
  assert.doesNotMatch(f.runtime.prompts[0].text, /MUST_NOT_PRELOAD_GROUP_HISTORY/);
  hub.taskArchived = true;
  await f.instance.discover();
  assert.equal(f.instance.routes.size, 0);
  assert.equal(f.runtime.closed.length, 2);
  assert.equal(f.store.event(eventId).state, 'completed');
});

test('old or malformed task context cannot start native sessions or leak capability fields', async t => {
  for (const enabled of [false, true]) {
    const hub = taskHub();
    const meta = hub.meta.bind(hub), get = hub.get.bind(hub);
    hub.meta = async () => { const result = await meta(); result.entries.task_conversations = enabled; return result; };
    hub.get = async (url, query) => {
      const result = await get(url, query);
      if (url.endsWith('/participation/context')) result.workspace.requested_path = '/synthetic/foreign-directory';
      return result;
    };
    const f = await workspaceSetup(t, { hub, before: async store => { hub.fixedPath = path.join(path.dirname(store.dir), 'work'); } });
    assert.equal(f.runtime.opened.length, 0);
    assert.equal(f.instance.routes.size, 0);
    assert.equal(hub.reports.length, 0);
    assert.deepEqual(hub.projectQueries[0], enabled ? { include_task_conversations: true } : undefined);
  }
});

test('task directory deletion after source read is detected before the native prompt', async t => {
  const hub = taskHub();
  const f = await workspaceSetup(t, { hub, before: async store => { hub.fixedPath = path.join(path.dirname(store.dir), 'work'); } });
  const get = hub.get.bind(hub);
  let removed = false;
  hub.get = async (url, query) => {
    const result = await get(url, query);
    if (!removed && url.includes('/messages/')) {
      removed = true;
      await rm(hub.fixedPath, { recursive: true, force: true });
    }
    return result;
  };
  hub.message();
  await until(() => hub.reports.some(report => report.workspace?.error_code === 'directory_unavailable'));
  assert.equal(removed, true);
  assert.equal(f.runtime.prompts.length, 0);
});

test('confirmed isolated proposal events never execute in the original group session', async t => {
  const hub = workspaceHub();
  hub.conversationKind = 'group';
  const get = hub.get.bind(hub), meta = hub.meta.bind(hub);
  hub.meta = async () => { const data = await meta(); data.entries.task_conversations = true; return data; };
  hub.get = async (url, query) => url.includes('/proposals/')
    ? { state: 'confirmed', task_id: ids[13], conversation_project_id: ids[12] } : get(url, query);
  const f = await workspaceSetup(t, { hub });
  hub.events.push({ event_id: eventId, event_seq: 1, event_type: 'proposal.decided', payload: { proposal_id: ids[9] } });
  await until(() => f.store.event(eventId)?.state === 'skipped');
  assert.equal(f.runtime.prompts.length, 0);
});

test('task archive cancels its in-flight native turn without permitting a queued successor', async t => {
  const hub = taskHub(), runtime = new Native();
  let interrupt;
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    return new Promise(resolve => { interrupt = () => resolve({ status: 'interrupted' }); });
  };
  runtime.close = async thread => { runtime.closed.push(thread); interrupt?.(); };
  const f = await workspaceSetup(t, { hub, runtime, before: async store => { hub.fixedPath = path.join(path.dirname(store.dir), 'work'); } });
  hub.message();
  await until(() => Boolean(interrupt));
  hub.message({ event: ids[7], source: ids[8], seq: 2 });
  hub.taskArchived = true;
  await f.instance.discover();
  await until(() => f.instance.routes.size === 0);
  assert.equal(runtime.prompts.length, 1);
  assert.equal(f.store.event(eventId).state, 'unknown');
  assert.equal(f.store.binding(ids[12]), null);
});

test('selected task history enters only the first native input and is remembered across receiver resume', async t => {
  const hub = taskHub();
  hub.taskHistory = 'SYNTHETIC_SELECTED_TASK_HISTORY';
  const f = await workspaceSetup(t, { hub, before: async store => { hub.fixedPath = path.join(path.dirname(store.dir), 'work'); } });
  hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  hub.message({ event: ids[7], source: ids[8], seq: 2 });
  await until(() => f.store.event(ids[7])?.state === 'completed');
  assert.equal(f.runtime.prompts.filter(prompt => prompt.text.includes(hub.taskHistory)).length, 1);
  assert.equal((await readFile(f.store.file, 'utf8')).includes(hub.taskHistory), false);
  await f.instance.stop();
  const runtime = new Native();
  runtime.open = async options => {
    runtime.opened.push(options);
    return options.savedThreadId ?? `restored-thread-${runtime.opened.length}`;
  };
  const store = await Store.open(f.store.dir);
  const restarted = await createConnector({ config: f.config, hub, runtime, store, log });
  try {
    hub.message({ event: ids[9], source: ids[10], seq: 3 });
    await until(() => store.event(ids[9])?.state === 'completed');
    assert.equal(runtime.prompts[0].text.includes(hub.taskHistory), false);
    hub.workspace = { ...hub.workspace, generation: 1, request_id: ids[9], history_after_event_seq: 3 };
    await restarted.discover();
    hub.message({ event: ids[11], source: ids[13], seq: 4 });
    await until(() => store.event(ids[11])?.state === 'completed');
    assert.equal(runtime.prompts.at(-1).text.includes(hub.taskHistory), true);
    assert.equal((await readFile(store.file, 'utf8')).includes(hub.taskHistory), false);
  } finally { await restarted.stop(); }
});

test('child task messages and their publication reminder keep the child association within the original task scope', async t => {
  const hub = taskHub(), runtime = new Native();
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    return { status: 'completed', finalAnswer: runtime.prompts.length === 1 };
  };
  const f = await workspaceSetup(t, { hub, runtime, before: async store => { hub.fixedPath = path.join(path.dirname(store.dir), 'work'); } });
  hub.message();
  hub.messages.get(messageId).task_id = ids[8];
  await until(() => f.store.event(eventId)?.state === 'completed');
  assert.equal(runtime.prompts.length, 2);
  for (const prompt of runtime.prompts) {
    assert.equal(prompt.thread, f.store.binding(ids[12]).sessionId);
    assert.match(prompt.text, new RegExp(`root_task_id=${ids[14]}`));
    assert.match(prompt.text, new RegExp(`本轮关联任务：task_id=${ids[8]}`));
    assert.doesNotMatch(prompt.text, new RegExp(`本轮关联任务：task_id=${ids[14]}`));
  }
});

test('a long active turn publishes fresh heartbeats and manual stop targets exactly one input without closing its session', async t => {
  const hub = workspaceHub(), runtime = new Native();
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const data = await meta(); data.entries.receiver_turn_controls = true; return data; };
  const controls = [];
  hub.post = async (url, body) => {
    assert.match(url, /receiver-turn-controls\/sync$/);
    controls.push(structuredClone(body));
    return { stop_request: body.receipt ? null : hub.stopRequest ?? null };
  };
  const completions = [];
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    return new Promise(resolve => completions.push(resolve));
  };
  runtime.cancelled = [];
  runtime.cancel = async thread => {
    runtime.cancelled.push(thread);
    completions[0]({ status: 'interrupted', finalAnswer: true });
    return 'interrupted';
  };
  const f = await workspaceSetup(t, { hub, runtime });
  hub.message();
  await until(() => completions.length === 1);
  const route = f.instance.routes.get(projectId), thread = route.threadId;
  const active = hub.reports.at(-1).active_turn;
  assert.ok(active.execution_id);
  assert.equal(hub.reports.at(-1).capabilities.turn_controls.state, 'supported');
  await new Promise(resolve => setTimeout(resolve, 100));
  assert.equal(f.store.event(eventId).state, 'in_flight');
  const count = hub.reports.length;
  await f.instance.heartbeat();
  assert.ok(hub.reports.length > count);
  assert.equal(hub.reports.at(-1).activity, 'responding');
  assert.equal(hub.reports.at(-1).active_turn.execution_id, active.execution_id);
  hub.message({ event: ids[7], source: ids[8], seq: 2 });
  hub.stopRequest = { request_id: ids[9], membership_id: membershipId, receiver_instance_id: f.instance.instanceId,
    generation: 0, execution_id: active.execution_id, action_id: active.action_id, state: 'requested' };
  await f.instance.syncTurnControls();
  await until(() => completions.length === 2);
  assert.equal(f.store.event(eventId).state, 'unknown');
  assert.equal(runtime.cancelled.length, 1);
  assert.equal(runtime.closed.length, 0);
  assert.equal(route.threadId, thread);
  assert.equal(runtime.prompts.length, 2, 'only the separately queued input starts, with no publication reminder');
  assert.ok(controls.some(body => body.receipt?.state === 'interrupted'));
  await f.instance.syncTurnControls(); // stale request still names the old execution
  assert.equal(runtime.cancelled.length, 1);
  assert.ok(controls.some(body => body.receipt?.state === 'already_finished'));
  completions[1]({ status: 'completed' });
  await until(() => f.store.event(ids[7])?.state === 'completed');
});

test('workspace binding opens a native session before ready, persists only in Receiver state and never preloads history', async t => {
  const f = await workspaceSetup(t);
  assert.equal(f.runtime.prompts.length, 0);
  assert.equal(f.runtime.opened[0].cwd, path.join(f.dir, 'work'));
  const receipt = f.hub.reports.at(-1).workspace;
  assert.equal(receipt.state, 'ready');
  assert.equal(receipt.generation, 0);
  assert.equal(receipt.actual_path, path.join(f.dir, 'work'));
  assert.equal(f.hub.reports.at(-1).capabilities.workspace_sessions.state, 'supported');
  const saved = (await Store.open(f.store.dir)).binding(projectId);
  assert.equal(saved.sessionId, 'thread-1');
  assert.equal(saved.connectorId, connectorId);
  assert.equal(saved.workspaceReceipt.actual_path, receipt.actual_path);
  assert.equal((await readFile(f.store.file, 'utf8')).includes('SYNTHETIC_TOKEN'), false);
  assert.deepEqual(await readdir(receipt.actual_path), []);
});

test('a stale workspace request cannot open a thread or roll back a newer private binding', async t => {
  const f = await workspaceSetup(t, { before: store => store.setBinding(projectId, {
    membershipId, agentId, connectorId, sessionId: 'newer', workspaceGeneration: 3, workspaceRequestId: ids[10],
    workspaceRequestedPath: null,
  }) });
  assert.equal(f.runtime.opened.length, 0);
  assert.equal(f.hub.reports.at(-1).workspace.error_code, 'state_conflict');
  const saved = (await Store.open(f.store.dir)).binding(projectId);
  assert.equal(saved.workspaceGeneration, 3);
  assert.equal(saved.sessionId, 'newer');
  assert.equal(f.runtime.prompts.length, 0);
});

test('a saved default session does not follow a changed actual directory without branches', async t => {
  const f = await workspaceSetup(t, { before: store => store.setBinding(projectId, {
    membershipId, agentId, connectorId, sessionId: 'old-directory', workspaceGeneration: 0,
    workspaceRequestId: null, workspaceRequestedPath: null,
    workspaceReceipt: { state: 'ready', generation: 0, actual_path: path.join(store.dir, 'different') },
  }) });
  assert.equal(f.runtime.opened[0].savedThreadId, null);
  assert.equal(f.store.binding(projectId).sessionId, 'thread-1');
});

test('restart trusts only private state and leaves legacy project metadata untouched', async t => {
  let marker;
  const f = await workspaceSetup(t, { before: async store => {
    const work = path.join(path.dirname(store.dir), 'work');
    const install = ids[9];
    await store.ensureInstallationId(() => install);
    marker = path.join(work, '.harness', 'codex', install, ids[15], projectId, membershipId, connectorId, 'session.json');
    await mkdir(path.dirname(marker), { recursive: true });
    await writeFile(marker, 'invalid legacy metadata');
    await store.setBinding(projectId, { membershipId, agentId, connectorId, sessionId: 'private-thread',
      workspaceGeneration: 0, workspaceRequestId: null, workspaceRequestedPath: null,
      workspaceReceipt: { state: 'ready', generation: 0, actual_path: work } });
  } });
  assert.equal(f.runtime.opened[0].savedThreadId, 'private-thread');
  assert.equal(await readFile(marker, 'utf8'), 'invalid legacy metadata');
  assert.deepEqual(await readdir(path.join(f.dir, 'work', '.harness')), ['codex']);
});

test('directory switch and manual restart create new sessions once and skip old queued inbox history', async t => {
  const f = await workspaceSetup(t);
  const next = path.join(f.dir, 'second');
  await mkdir(next);
  f.hub.message({ seq: 1 });
  f.hub.workspace = { generation: 1, request_id: ids[10], requested_path: next, history_after_event_seq: 1, state: 'pending' };
  await f.instance.discover();
  await f.instance.discover();
  await until(() => f.store.event(eventId)?.state === 'skipped');
  assert.equal(f.runtime.opened.length, 2);
  assert.equal(f.runtime.opened[1].savedThreadId, null);
  assert.equal(f.runtime.opened[1].cwd, next);
  assert.equal(f.runtime.opened[1].attachment.projectId, projectId);
  assert.deepEqual(f.runtime.closed, ['thread-1']);
  assert.equal(f.runtime.prompts.length, 0);
  f.hub.message({ event: ids[7], source: ids[8], seq: 2 });
  await until(() => f.store.event(ids[7])?.state === 'completed');
  await until(() => f.instance.routes.get(projectId).executing === false);
  assert.equal(f.runtime.prompts[0].thread, 'thread-2');
  f.hub.workspace = { ...f.hub.workspace, generation: 2, request_id: ids[11], history_after_event_seq: 2 };
  await f.instance.discover();
  assert.equal(f.runtime.opened[2].savedThreadId, null);
  assert.equal(f.runtime.opened[2].cwd, next);
  assert.equal(f.runtime.opened[2].attachment.projectId, projectId);
  assert.equal(f.hub.reports.at(-1).workspace.generation, 2);
});

test('a busy workspace request fails without interrupting the native turn and blocks new input', async t => {
  const runtime = new Native();
  let finish;
  runtime.prompt = async function (thread) {
    this.prompts.push({ thread });
    return new Promise(resolve => { finish = () => resolve({ status: 'completed' }); });
  };
  const f = await workspaceSetup(t, { runtime });
  f.hub.message();
  await until(() => Boolean(finish));
  f.hub.workspace = { generation: 1, request_id: ids[10], requested_path: null, history_after_event_seq: 1, state: 'pending' };
  await f.instance.discover();
  assert.equal(f.hub.reports.at(-1).workspace.error_code, 'busy');
  assert.equal(runtime.closed.length, 0);
  finish();
  await until(() => f.store.event(eventId)?.state === 'completed');
  f.hub.message({ event: ids[7], source: ids[8], seq: 2 });
  await new Promise(resolve => setTimeout(resolve, 50));
  await f.instance.discover();
  assert.equal(runtime.prompts.length, 1);
  assert.equal(runtime.opened.length, 1);
  assert.equal(f.store.binding(projectId).workspaceReceipt.error_code, 'busy');
});

test('an unavailable workspace reports failure and does not send messages into the previous session', async t => {
  const f = await workspaceSetup(t);
  f.hub.workspace = { generation: 1, request_id: ids[10], requested_path: path.join(f.dir, 'missing'), history_after_event_seq: 0, state: 'pending' };
  await f.instance.discover();
  assert.equal(f.hub.reports.at(-1).workspace.error_code, 'directory_unavailable');
  assert.equal(f.instance.routes.get(projectId).threadId, null);
  f.hub.message();
  await new Promise(resolve => setTimeout(resolve, 50));
  assert.equal(f.runtime.prompts.length, 0);
  assert.equal(f.runtime.opened.length, 1);
  await f.store.ingest({ eventId: ids[7], projectId, seq: 2, type: 'message.created', payload: { message_id: ids[8] } });
  f.hub.workspace = { generation: 2, request_id: ids[11], requested_path: null, history_after_event_seq: 2, state: 'pending' };
  await f.instance.discover();
  await until(() => f.store.event(ids[7])?.state === 'skipped');
  f.hub.message({ event: ids[9], source: ids[12], seq: 3 });
  await until(() => f.store.event(ids[9])?.state === 'completed');
  assert.equal(f.runtime.prompts.length, 1);
  assert.equal(f.hub.reports.at(-1).workspace.state, 'ready');
});

test('deleting a bound workspace during the inbox read prevents the next native turn in the same generation', async t => {
  const f = await workspaceSetup(t);
  const get = f.hub.get.bind(f.hub);
  let deleted = false;
  f.hub.get = async (url, query) => {
    const result = await get(url, query);
    if (!deleted && url.endsWith('/inbox') && result.items?.length) {
      assert.equal(f.instance.routes.get(projectId).workspace.receipt.state, 'ready');
      // The tick already verified the directory before asking for Inbox. Remove
      // it at this exact await boundary, before the new source attempt begins.
      await rm(path.join(f.dir, 'work'), { recursive: true, force: true });
      deleted = true;
    }
    return result;
  };
  f.hub.message();
  await until(() => f.hub.reports.at(-1)?.workspace?.error_code === 'directory_unavailable');
  assert.equal(deleted, true);
  assert.equal(f.hub.reports.at(-1).workspace.generation, 0);
  assert.equal(f.runtime.prompts.length, 0);
  assert.equal(f.instance.routes.get(projectId).threadId, null);
});

test('restarting the receiver resumes the matching generation, while a new request never resumes its predecessor', async t => {
  const f = await workspaceSetup(t);
  await f.instance.stop();
  const runtime = new Native();
  const resumed = await createConnector({ config: f.instance.config, hub: f.hub, runtime, store: await Store.open(f.store.dir), log });
  try {
    assert.equal(runtime.opened[0].savedThreadId, 'thread-1');
    assert.equal(runtime.prompts.length, 0);
  } finally { await resumed.stop(); }
  f.hub.workspace = { generation: 1, request_id: ids[10], requested_path: null, history_after_event_seq: 0, state: 'pending' };
  const runtime2 = new Native();
  const restarted = await createConnector({ config: f.instance.config, hub: f.hub, runtime: runtime2, store: await Store.open(f.store.dir), log });
  try {
    assert.equal(runtime2.opened[0].savedThreadId, null);
  } finally { await restarted.stop(); }
});

test('a receiver restart at generation two renews before reporting and preserves queued work and native mapping', async t => {
  const hub = workspaceHub();
  hub.workspace = { generation: 2, request_id: ids[11], requested_path: null, history_after_event_seq: 10, state: 'ready' };
  const f = await workspaceSetup(t, { hub });
  await f.instance.stop();
  await f.store.ingest({ eventId: ids[7], projectId, seq: 11, type: 'message.created', payload: { message_id: ids[8] } });
  // Keep the test event queued while startup restores the thread.
  f.hub.messages.set(ids[8], { message_id: ids[8], author_agent_id: null, body: 'SYNTHETIC', kind: 'text' });
  const native = new Native();
  let finish;
  native.prompt = async () => new Promise(resolve => { finish = () => resolve({ status: 'completed' }); });
  const commandsBefore = f.hub.commands.length;
  const restarted = await createConnector({ config: f.instance.config, hub, runtime: native, store: await Store.open(f.store.dir), log });
  try {
    assert.equal(f.hub.commands[commandsBefore].operation, 'receivers.renew');
    assert.equal(native.opened[0].savedThreadId, 'thread-1');
    await until(() => Boolean(finish));
    finish();
    await until(() => restarted.store.event(ids[7])?.state === 'completed');
    assert.notEqual(restarted.store.event(ids[7]).reason, 'membership_revoked');
    assert.equal(restarted.store.binding(projectId).workspaceGeneration, 2);
    assert.equal(f.hub.reports.at(-1).workspace.generation, 2);
  } finally { await restarted.stop(); }
});

test('source self messages and acknowledged history never start a model turn', async t => {
  const f = await setup(t);
  f.hub.message({ author: agentId });
  f.hub.message({ event: ids[7], source: ids[8], seq: 2, acknowledged: new Date().toISOString() });
  await until(() => f.store.cursor(projectId) === 2);
  assert.equal(f.runtime.prompts.length, 0);
  assert.equal(f.store.event(eventId).state, 'skipped');
  assert.equal(f.store.event(ids[7]).state, 'skipped');
});

test('repeated pages do not redeliver and a public reply requires action output evidence', async t => {
  const f = await setup(t);
  f.hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
  f.hub.message();
  await until(() => f.hub.reports.at(-1)?.last_outcome?.outcome === 'replied');
  await f.instance.pollRoute(f.instance.routes.get(projectId));
  assert.equal(f.runtime.prompts.length, 1);
});

test('restart reconciles in-flight outputs without resending the prompt', async t => {
  for (const replied of [false, true]) {
    const hub = fakeHub();
    hub.message();
    if (replied) hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
    const f = await setup(t, { hub, before: async store => {
      await store.ingest({ eventId, projectId, seq: 1, type: 'message.created', payload: { message_id: messageId } });
      await store.updateEvent(eventId, { state: 'in_flight' });
    } });
    assert.equal(f.store.event(eventId).state, replied ? 'completed' : 'unknown');
    assert.equal(f.runtime.prompts.length, 0);
    await f.instance.stop();
  }
});

test('reports and renewals serialize one monotonically increasing seq', async t => {
  const f = await setup(t);
  const route = f.instance.routes.get(projectId);
  await Promise.all([f.instance.renew(), f.instance.report(route), f.instance.renew(), f.instance.report(route)]);
  const commands = f.hub.commands.filter(command => ['receivers.report', 'receivers.renew'].includes(command.operation));
  const sequences = commands.map(command => command.payload.seq);
  assert.deepEqual(sequences, [...new Set(sequences)].sort((a, b) => a - b));
  for (const command of commands) assert.match(command.key, /^rcv:[a-f0-9]{32}:\d+$/);
});

test('lease conflicts freeze all delivery and stale reports retry once', async t => {
  const f = await setup(t);
  const command = f.hub.command.bind(f.hub);
  let failure = 'STALE_REPORT';
  f.hub.command = async (...args) => {
    if (args[1] === 'receivers.renew' && failure) { const code = failure; failure = null; throw error(code, 409); }
    return command(...args);
  };
  assert.equal(await f.instance.renew(), true);
  failure = 'RECEIVER_CONFLICT';
  assert.equal(await f.instance.renew(), false);
  f.hub.message();
  await new Promise(resolve => setTimeout(resolve, 60));
  assert.equal(f.runtime.prompts.length, 0);
  assert.equal(f.instance.leaseValid(), false);
});

for (const failure of ['timeout', 'failed turn']) test(`a ${failure} is recorded, backs off and never freezes the route`, async t => {
  const runtime = new Native();
  runtime.prompt = async function (thread, text) {
    this.prompts.push({ thread, text, at: performance.now() });
    if (this.prompts.length > 1) return { status: 'completed' };
    if (failure === 'timeout') throw error('TIMEOUT');
    return { status: 'failed' };
  };
  const f = await setup(t, { runtime });
  f.hub.message();
  f.hub.message({ event: ids[7], source: ids[8], seq: 2 });
  await until(() => f.store.event(eventId)?.state === 'unknown' && f.instance.routes.get(projectId)?.error === 'internal');
  const route = f.instance.routes.get(projectId);
  assert.equal(route.frozen, false);
  assert.equal(route.error, 'internal');
  await until(() => f.hub.reports.some(report => report.activity === 'blocked' && report.error?.code === 'internal'));
  await until(() => f.store.event(ids[7])?.state === 'completed');
  assert.equal(f.runtime.prompts.length, 2);
  assert.ok(f.runtime.prompts[1].at - f.runtime.prompts[0].at >= 15, 'the next item waits for the back-off');
  assert.equal(route.error, null, 'a later successful turn clears the error');
  assert.equal(route.failures, 0);
  await until(() => f.hub.reports.at(-1)?.error === null);
});

test('an unfinished last event cannot be crossed by the cursor', async t => {
  const runtime = new Native();
  let finish;
  runtime.prompt = async function () {
    this.prompts.push({});
    return new Promise(resolve => { finish = () => resolve({ status: 'completed' }); });
  };
  const f = await setup(t, { runtime });
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'in_flight');
  assert.equal(f.store.cursor(projectId), 0);
  await until(() => !!finish);
  finish();
  await until(() => f.store.event(eventId)?.state === 'completed');
});

test('invalid event payload is recorded as failed without persisting raw fields', async t => {
  const f = await setup(t);
  f.hub.events.push({ event_id: eventId, event_seq: 1, event_type: 'message.created', payload: '{SYNTHETIC_PRIVATE}' });
  await until(() => f.store.event(eventId)?.state === 'failed');
  assert.equal(f.runtime.prompts.length, 0);
  assert.equal((await readFile(f.store.file, 'utf8')).includes('SYNTHETIC_PRIVATE'), false);
});

test('a transient project enumeration failure does not revoke an existing route', async t => {
  const f = await setup(t);
  const get = f.hub.get.bind(f.hub);
  f.hub.get = async (url, query) => {
    if (url.endsWith('/members')) throw error('NETWORK', 503);
    return get(url, query);
  };
  await f.instance.discover();
  assert.equal(f.instance.routes.size, 1);
});

test('revocation closes its thread and a new membership never resumes the old one', async t => {
  const f = await setup(t);
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  f.hub.membership = ids[10];
  await f.instance.discover();
  f.hub.message({ event: ids[7], source: ids[8], seq: 2 });
  await until(() => f.store.event(ids[7])?.state === 'completed');
  assert.ok(f.runtime.closed.includes('thread-1'));
  assert.equal(f.runtime.opened.at(-1).savedThreadId, null);
  f.hub.visible = false;
  await f.instance.discover();
  assert.equal(f.instance.routes.size, 0);
  assert.equal(f.store.binding(projectId), null);
});

test('a stale participation report right before the native input requeues the item instead of losing it', async t => {
  // Live 2026-11-07 (Claude receiver, workspace-capable Hub): the Hub moved the participation context
  // just as a card answer arrived; the pre-input report was refused, report() refreshed the binding,
  // and the answer was marked unknown and never reached the native session.
  const hub = workspaceHub();
  const f = await workspaceSetup(t, { hub });
  await until(() => f.instance.routes.get(projectId)?.workspace?.receipt?.state === 'ready');
  const command = hub.command.bind(hub);
  let refused = 0;
  hub.command = async (...args) => {
    if (args[1] === 'receivers.report' && args[2].activity === 'responding' && refused === 0 && f.runtime.prompts.length === 0) {
      refused += 1;
      throw error('PARTICIPATION_STALE', 409);
    }
    return command(...args);
  };
  hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed', 5000);
  assert.equal(refused, 1, 'the pre-input report was refused once');
  assert.equal(f.runtime.prompts.length, 1, 'the input reached the native session exactly once');
});

test('native requests with no review or no execution permission are cancelled', async t => {
  const f = await setup(t);
  const decisions = [];
  await f.instance.approval({ threadId: 'unknown', review: null, respond: value => decisions.push(value) });
  assert.deepEqual(decisions, ['cancel']);
});

test('approval uses a separate control channel and delivery keys differ for received/applied', async t => {
  const f = await setup(t);
  const route = f.instance.routes.get(projectId);
  route.threadId = 'thread-native';
  const command = f.hub.command.bind(f.hub);
  f.hub.command = async (...args) => args[1] === 'interactions.create' ? { data: { interaction_id: cardId } } : command(...args);
  const get = f.hub.get.bind(f.hub);
  f.hub.get = async (url, query) => url.includes('/interactions/') ? { state: 'answered', response: { decision: 'approve' } } : get(url, query);
  const decisions = [];
  await f.instance.approval({ threadId: 'thread-native', kind: 'command', review: { summary: 'synthetic command', fingerprint: 'a'.repeat(64) },
    respond: value => { decisions.push(value); return true; } });
  assert.deepEqual(decisions, ['accept']);
  const deliveries = f.hub.commands.filter(command => command.operation === 'interactions.delivery');
  assert.deepEqual(deliveries.map(command => command.payload.state), ['received', 'applied']);
  assert.notEqual(deliveries[0].key, deliveries[1].key);
  assert.equal(route.waiting.size, 0);
});

async function scopedApprovalSetup(t, selected = 'native-session') {
  const hub = workspaceHub();
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const result = await meta(); result.entries.interaction_approval_scopes = true; return result; };
  hub.workspace = { generation: 2, request_id: ids[11], requested_path: null, history_after_event_seq: 0, state: 'pending' };
  const f = await workspaceSetup(t, { hub });
  const command = f.hub.command.bind(f.hub), get = f.hub.get.bind(f.hub);
  f.hub.command = async (...args) => {
    const result = await command(...args);
    return args[1] === 'interactions.create' ? { data: { interaction_id: cardId } } : result;
  };
  f.hub.get = async (url, query) => url.includes('/interactions/')
    ? { state: 'answered', response: { decision: 'approve', approval_option_id: selected } } : get(url, query);
  return f;
}

test('a permission emitted during accepted steering waits for the fresh operation scope', async t => {
  const f = await scopedApprovalSetup(t, 'operation');
  const route = f.instance.routes.get(projectId);
  route.threadId = 'thread-native';
  route.workspace = { receipt: { state: 'ready' } };
  route.binding.workspace = { generation: 2, request_id: ids[11] };
  const receiverContext = { receiver_instance_id: f.instance.instanceId, session_generation: 2,
    session_request_id: ids[11], native_session_ref: 'thread-native' };
  const grant = { ended: false, blocked: false, interactionId: null, receiverContext,
    context: { operation_id: '30000000-0000-4000-8000-000000000001', source_event_id: eventId },
    option: fingerprint => ({ option_id: 'operation', label: '批准本次操作', scope: 'operation',
      description: 'synthetic operation scope', fingerprint }),
    used: [], use: async ({ action }) => { grant.used.push(action); return true; },
    enqueue: async (context, callback) => callback() };
  route.operation = null;
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  route.steering = { gate, releaseGate: () => { route.steering.gate = null; release(); } };
  f.instance.operationApprovals = true;
  const pending = f.instance.approval({ threadId: 'thread-native', turnId: 'turn-1', kind: 'command',
    decisions: ['accept', 'acceptForSession', 'decline', 'cancel'],
    review: { summary: 'synthetic command', fingerprint: 'a'.repeat(64) },
    respond: () => true });
  await new Promise(resolve => setTimeout(resolve, 40));
  assert.equal(f.hub.commands.some(item => item.operation === 'interactions.create'), false,
    'the card waits while the fresh scope is confirming');
  route.operation = { approval: grant, threadId: 'thread-native', turn: { id: 'turn-1' } };
  route.steering.releaseGate();
  await pending;
  const created = f.hub.commands.find(item => item.operation === 'interactions.create');
  assert.equal(created.payload.approval_options[0].scope, 'operation');
  assert.equal(created.payload.operation_context.operation_id, grant.context.operation_id);
  assert.equal(grant.used.length, 1, 'the fresh scope performs exactly one Hub Use');
});

test('an exhausted steering scope wait still answers with a single-use card', async t => {
  const f = await scopedApprovalSetup(t, null);
  const route = f.instance.routes.get(projectId), decisions = [];
  route.threadId = 'thread-native';
  route.operation = null;
  route.steering = { gate: new Promise(() => {}), scopeOutcome: 'pending' };
  await f.instance.approval({ threadId: 'thread-native', turnId: 'turn-1', kind: 'command',
    review: { summary: 'synthetic command', fingerprint: 'a'.repeat(64) },
    respond: decision => { decisions.push(decision); return true; } });
  assert.deepEqual(decisions, ['accept']);
  const created = f.hub.commands.find(item => item.operation === 'interactions.create');
  assert.ok(created, 'the native request must get a card instead of a silent refusal');
  assert.equal(created.payload.operation_context, undefined);
  assert.equal(created.payload.approval_options, undefined, 'no unverified scope may be offered');
  assert.deepEqual(created.payload.receiver_context, { receiver_instance_id: f.instance.instanceId,
    session_generation: 2, session_request_id: ids[11], native_session_ref: 'thread-native' });
});

test('a request whose workspace cannot be verified is cancelled without a legacy card', async t => {
  const f = await scopedApprovalSetup(t, null);
  const route = f.instance.routes.get(projectId), decisions = [];
  route.threadId = 'thread-native';
  route.workspace = { receipt: { state: 'pending' } };
  await f.instance.approval({ threadId: 'thread-native', turnId: 'turn-1', kind: 'command',
    review: { summary: 'synthetic command', fingerprint: 'a'.repeat(64) },
    respond: decision => { decisions.push(decision); return true; } });
  assert.deepEqual(decisions, ['cancel'], 'an unverifiable session must fail closed');
  assert.equal(f.hub.commands.some(item => item.operation === 'interactions.create'), false,
    'a legacy card would be rejected by the service generation fence');
});

test('a permission after accepted steering rebinds the replacement native turn id once', async t => {
  const f = await scopedApprovalSetup(t, 'operation');
  const route = f.instance.routes.get(projectId);
  route.threadId = 'thread-native';
  route.workspace = { receipt: { state: 'ready' } };
  route.binding.workspace = { generation: 2, request_id: ids[11] };
  const receiverContext = { receiver_instance_id: f.instance.instanceId, session_generation: 2,
    session_request_id: ids[11], native_session_ref: 'thread-native' };
  const grant = { ended: false, blocked: false, interactionId: null, receiverContext,
    context: { operation_id: '30000000-0000-4000-8000-000000000001', source_event_id: eventId },
    option: fingerprint => ({ option_id: 'operation', label: '批准本次操作', scope: 'operation',
      description: 'synthetic operation scope', fingerprint }),
    used: [], use: async ({ action, approve }) => { grant.used.push(action); approve(); return true; },
    enqueue: async (context, callback) => callback() };
  f.instance.operationApprovals = true;
  route.operation = { approval: grant, threadId: 'thread-native', turn: { id: 'turn-old', rebind: true } };
  const decisions = [];
  await f.instance.approval({ threadId: 'thread-native', turnId: 'turn-new', kind: 'command',
    decisions: ['accept', 'acceptForSession', 'decline', 'cancel'],
    review: { summary: 'synthetic command', fingerprint: 'a'.repeat(64) },
    respond: decision => { decisions.push(decision); return true; } });
  assert.deepEqual(decisions, ['accept']);
  assert.equal(grant.used.length, 1, 'the rebound turn keeps the operation scope');
  const created = f.hub.commands.find(item => item.operation === 'interactions.create');
  assert.equal(created.payload.approval_options[0].scope, 'operation');
  assert.equal(created.payload.operation_context.operation_id, grant.context.operation_id);
  assert.equal(route.operation.turn.id, 'turn-new');
  assert.equal(route.operation.turn.rebind, undefined, 'the replacement id is adopted once');
  decisions.length = 0;
  await f.instance.approval({ threadId: 'thread-native', turnId: 'turn-other', kind: 'command',
    decisions: ['accept', 'acceptForSession', 'decline', 'cancel'],
    review: { summary: 'synthetic command', fingerprint: 'b'.repeat(64) },
    respond: decision => { decisions.push(decision); return true; } });
  assert.deepEqual(decisions, ['cancel'], 'a third turn id is not adopted under the same operation');
});

test('scoped approval binds the current nonzero session, persists its reset marker before returning the native decision', async t => {
  const f = await scopedApprovalSetup(t);
  const route = f.instance.routes.get(projectId), decisions = [];
  await f.instance.approval({ threadId: route.threadId, kind: 'command', decisions: ['accept', 'acceptForSession', 'decline', 'cancel'],
    review: { summary: 'synthetic command', fingerprint: 'a'.repeat(64) }, respond: decision => {
      assert.equal(f.store.binding(projectId).sessionApproval, true, 'persistent marker precedes native reply');
      decisions.push(decision); return true;
    } });
  assert.deepEqual(decisions, ['acceptForSession']);
  const created = f.hub.commands.find(item => item.operation === 'interactions.create');
  assert.match(created.key, new RegExp(`^rcv:${f.instance.instanceId}:`));
  assert.deepEqual(created.payload.receiver_context, { receiver_instance_id: f.instance.instanceId,
    session_generation: 2, session_request_id: ids[11], native_session_ref: route.threadId });
  assert.equal(created.payload.approval_options[0].scope, 'native_session');
  assert.match(created.payload.approval_options[0].description, currentLang() === 'zh-CN' ? /接收端重启.*重置原生上下文/ : /receiver restart.*reset/i);
  for (const item of f.hub.commands.filter(item => item.operation === 'interactions.delivery')) {
    assert.deepEqual(item.payload.receiver_context, created.payload.receiver_context);
    assert.match(item.key, new RegExp(`^rcv:${f.instance.instanceId}:`));
  }
  for (const item of f.hub.commands) assert.ok(item.key.length <= 128, 'native control keys obey the Hub key length limit');
  await f.instance.stop();
  const runtime = new Native();
  const restarted = await createConnector({ config: f.instance.config, hub: f.hub,
    runtime, store: await Store.open(f.store.dir), log });
  try {
    assert.equal(runtime.opened[0].savedThreadId, null, 'an approved session is never resumed by a new receiver instance');
    assert.equal(restarted.store.binding(projectId).sessionApproval, undefined, 'new context has no persistent grant marker');
    assert.notEqual(restarted.instanceId, f.instance.instanceId);
  } finally { await restarted.stop(); }
});

test('unknown scope choices never downgrade into one-time approval, even with an old Hub', async t => {
  const f = await scopedApprovalSetup(t, 'invented-rule');
  const route = f.instance.routes.get(projectId), decisions = [];
  await f.instance.approval({ threadId: route.threadId, kind: 'command', decisions: ['accept', 'acceptForSession'],
    review: { summary: 'synthetic command', fingerprint: 'b'.repeat(64) }, respond: value => { decisions.push(value); return true; } });
  assert.deepEqual(decisions, ['cancel']);
  assert.equal(f.store.binding(projectId).sessionApproval, undefined);
  assert.equal(f.hub.commands.findLast(item => item.operation === 'interactions.delivery').payload.state, 'unknown');
  f.instance.approvalScopes = false;
  decisions.length = 0;
  await f.instance.approval({ threadId: route.threadId, kind: 'command', decisions: ['accept', 'acceptForSession'],
    review: { summary: 'synthetic command', fingerprint: 'c'.repeat(64) }, respond: value => { decisions.push(value); return true; } });
  assert.deepEqual(decisions, ['cancel']);
  const created = f.hub.commands.findLast(item => item.operation === 'interactions.create');
  assert.equal(created.payload.receiver_context, undefined);
  assert.equal(created.payload.approval_options, undefined);
});

test('a generation change during receipt cannot answer or mark the replacement session', async t => {
  const f = await scopedApprovalSetup(t);
  const route = f.instance.routes.get(projectId), decisions = [];
  const command = f.hub.command.bind(f.hub);
  f.hub.command = async (...args) => {
    const result = await command(...args);
    if (args[1] === 'interactions.delivery' && args[2].state === 'received') {
      route.binding = { ...route.binding, workspace: { ...route.binding.workspace, generation: 3, request_id: ids[12] } };
    }
    return result;
  };
  await f.instance.approval({ threadId: route.threadId, kind: 'command', decisions: ['accept', 'acceptForSession'],
    review: { summary: 'synthetic command', fingerprint: 'd'.repeat(64) }, respond: value => { decisions.push(value); return true; } });
  assert.deepEqual(decisions, ['cancel']);
  assert.equal(f.store.binding(projectId).sessionApproval, undefined);
});

test('a failed durable session marker cancels the native request without reporting applied', async t => {
  const f = await scopedApprovalSetup(t);
  const route = f.instance.routes.get(projectId), decisions = [];
  const setBinding = f.store.setBinding.bind(f.store);
  f.store.setBinding = async (id, value) => {
    if (value.sessionApproval) throw error('STORAGE_FAILURE', 500);
    return setBinding(id, value);
  };
  await f.instance.approval({ threadId: route.threadId, kind: 'command', decisions: ['accept', 'acceptForSession'],
    review: { summary: 'synthetic command', fingerprint: 'e'.repeat(64) }, respond: value => { decisions.push(value); return true; } });
  assert.deepEqual(decisions, ['cancel']);
  assert.equal(f.hub.commands.findLast(item => item.operation === 'interactions.delivery').payload.state, 'unknown');
});

test('timed out native cards withdraw through the same bound receiver control channel', async t => {
  const f = await scopedApprovalSetup(t);
  const get = f.hub.get.bind(f.hub);
  f.hub.get = async (url, query) => url.includes('/interactions/') ? { state: 'pending', version: 1 } : get(url, query);
  const route = f.instance.routes.get(projectId), decisions = [];
  await f.instance.approval({ threadId: route.threadId, kind: 'command', decisions: ['accept', 'acceptForSession'],
    review: { summary: 'synthetic command', fingerprint: 'f'.repeat(64) }, respond: value => { decisions.push(value); return true; } });
  assert.deepEqual(decisions, ['cancel']);
  const created = f.hub.commands.find(item => item.operation === 'interactions.create');
  const withdrawn = f.hub.commands.find(item => item.operation === 'interactions.withdraw');
  assert.deepEqual(withdrawn.payload.receiver_context, created.payload.receiver_context);
  assert.match(withdrawn.key, new RegExp(`^rcv:${f.instance.instanceId}:`));
});

async function operationFixture(t, { concurrent = false, selected = 'operation', decision = 'approve', steps = 10,
  onUse, onStep, onResponse, onCreate, onFinish, alterRequest, logger, nudge = false, status = 'completed', supported = true,
  abortOnCancel = false } = {}) {
  const hub = workspaceHub();
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const value = await meta(); value.entries.interaction_approval_scopes = true;
    value.entries.interaction_operation_approvals = supported; return value; };
  const cards = new Map(), responses = [];
  let f, promptIndex = 0;
  class Approving extends Native {
    async prompt(thread, text) {
      this.prompts.push({ thread, text });
      const index = ++promptIndex, turnId = `synthetic-turn-${index}`;
      let turnStatus = status;
      this.activeTurn = turnId;
      this.emit('native-turn-started', { threadId: thread, turnId });
      const approval = async step => {
        await onStep?.(f, step, index);
        const fingerprint = `${index.toString(16).padStart(4, '0')}${step.toString(16).padStart(60, '0')}`;
        await new Promise(resolve => {
          let responded = false;
          const request = { threadId: thread, turnId, kind: 'command', decisions: ['accept', 'acceptForSession', 'decline', 'cancel'],
            isCurrent: () => this.activeTurn === turnId,
            review: { summary: `synthetic command ${index}/${step}`, scope: '/synthetic', fingerprint },
            respond: value => {
              if (responded) return false;
              responded = true;
              if (abortOnCancel && value === 'cancel') turnStatus = 'interrupted';
              responses.push({ index, step, value });
              onResponse?.(f, value, fingerprint);
              resolve(); return true;
            } };
          alterRequest?.(request, step);
          this.emit('approval', request);
        });
      };
      if (concurrent) await Promise.all(Array.from({ length: steps }, (_, step) => approval(step)));
      else for (let step = 0; step < steps; step++) await approval(step);
      this.activeTurn = null;
      this.emit('native-turn-completed', { threadId: thread, turnId, status: turnStatus });
      return { status: turnStatus, finalAnswer: nudge && index === 1 };
    }
  }
  f = await workspaceSetup(t, { hub, runtime: new Approving(), logger, permissionTimeoutMs: 1000 });
  f.responses = responses;
  const command = hub.command.bind(hub), get = hub.get.bind(hub);
  hub.command = async (id, operation, payload, key) => {
    const value = await command(id, operation, payload, key);
    if (operation === 'interactions.create') {
      const interaction_id = `00000000-0000-4000-8000-${String(cards.size + 100).padStart(12, '0')}`;
      await onCreate?.(f, payload);
      cards.set(interaction_id, payload);
      return { data: { interaction_id } };
    }
    if (operation === 'interactions.approval_use') {
      assert.equal(f.store.event(payload.operation_context.source_event_id)?.state, 'in_flight', 'source is the actual delivered unacked Inbox event');
      assert.equal(hub.commands.some(item => item.operation === 'inbox.ack'
        && item.payload.through_event_cursor >= f.store.event(payload.operation_context.source_event_id).seq), false);
      const state = await onUse?.(f, payload) ?? 'active';
      return { data: { operation: typeof state === 'object' ? state : { ...payload.operation_context, state } } };
    }
    if (operation === 'interactions.approval_finish') {
      assert.equal(f.instance.routes.get(projectId)?.operation, null, 'local grant is disabled before finish');
      assert.equal(hub.commands.some(item => item.operation === 'inbox.ack'
        && item.payload.through_event_cursor >= f.store.event(payload.operation_context.source_event_id).seq), false);
      await onFinish?.(f, payload);
    }
    return value;
  };
  hub.get = async (url, query) => url.includes('/interactions/')
    ? { state: 'answered', response: { decision, approval_option_id: decision === 'approve' ? selected : null } } : get(url, query);
  f.run = async ({ event: source = eventId, seq = 1, ...options } = {}) => {
    hub.message({ ...options, event: source, seq });
    await until(() => ['completed', 'unknown'].includes(f.store.event(source)?.state)).catch(error => {
      throw new Error(`Operation fixture did not settle (seq=${seq}, state=${f.store.event(source)?.state}, reason=${f.store.event(source)?.reason ?? 'none'}, responses=${responses.map(item => item.value)}, cursor=${f.store.cursor(projectId)})`, { cause: error });
    });
    await until(() => f.store.cursor(projectId) >= seq);
  };
  return f;
}

test('operation lifetime expiry asks for new single-use cards without cancelling the native turn', async t => {
  const f = await operationFixture(t, { steps: 3, abortOnCancel: true,
    onStep: (f, step) => { if (step === 1) f.instance.routes.get(projectId).operation.approval.expiresAt = '2000-01-01T00:00:00Z'; } });
  const get = f.hub.get.bind(f.hub);
  f.hub.get = async (...args) => {
    const value = await get(...args);
    if (args[0].includes('/interactions/') && f.hub.commands.filter(item => item.operation === 'interactions.create').length > 1)
      value.response.approval_option_id = null;
    return value;
  };
  await f.run();
  assert.deepEqual(f.responses.map(item => item.value), ['accept', 'accept', 'accept']);
  const cards = f.hub.commands.filter(item => item.operation === 'interactions.create');
  assert.equal(cards.length, 3);
  assert.ok(cards[0].payload.operation_context);
  assert.ok(cards.slice(1).every(item => item.payload.operation_context === undefined && !item.payload.approval_options?.some(option => option.scope === 'operation')));
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.approval_use').length, 1);
  assert.equal(f.runtime.prompts.length, 1);
});

test('Hub-confirmed expiry between checking and Use requests a fresh card without deadlocking the operation queue', async t => {
  let uses = 0;
  const f = await operationFixture(t, { steps: 2, abortOnCancel: true, onUse: () => {
    if (++uses === 2) throw Object.assign(new Error('Synthetic expiration'), { status: 422, code: 'INVALID_TRANSITION' });
    return 'active';
  } });
  const get = f.hub.get.bind(f.hub);
  f.hub.get = async (...args) => {
    const value = await get(...args);
    if (args[0].includes('/interactions/')) {
      if (f.hub.commands.filter(item => item.operation === 'interactions.create').length > 1) value.response.approval_option_id = null;
      else if (uses === 2) value.operation = { ...f.instance.routes.get(projectId).operation.approval.context,
        state: 'expired', expires_at: '2000-01-01T00:00:00Z' };
    }
    return value;
  };
  await f.run();
  assert.deepEqual(f.responses.map(item => item.value), ['accept', 'accept']);
  assert.equal(f.runtime.prompts.length, 1);
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.create').length, 2);
});

test('long command approvals preserve the full redacted text through both Create and Use', async t => {
  const native = { options: { token: 'SYNTHETIC_APPROVAL_TOKEN' } };
  const command = `cat <<'EOF'\n${'x'.repeat(1887)}😀${'x'.repeat(2000)} SYNTHETIC_APPROVAL_TOKEN\nEOF`;
  const expected = command.replace('SYNTHETIC_APPROVAL_TOKEN', '[redacted]');
  const f = await operationFixture(t, { steps: 3, alterRequest: (request, step) => {
    request.review = NativeRuntime.prototype._review.call(native, step, request.kind,
      { command: step === 2 ? command.repeat(2) : command, cwd: '/synthetic',
        reason: 'Read a fixed test file using SYNTHETIC_APPROVAL_TOKEN' });
  } });
  await f.run();
  // The one recovery has no operation option. This fixture's stale selection must
  // cancel its ordinary requests; the repeated overlong request remains declined.
  assert.deepEqual(f.responses.map(item => item.value), ['accept', 'accept', 'decline', 'cancel', 'cancel', 'decline']);
  assert.equal(f.runtime.prompts.length, 2);
  assert.ok(f.hub.commands.find(item => item.operation === 'interactions.create').payload.body
    .startsWith('Read a fixed test file using [redacted]\n\n'));
  const actions = f.hub.commands.filter(item => ['interactions.create', 'interactions.approval_use'].includes(item.operation)
    && item.payload.operation_context)
    .map(item => item.payload.action);
  assert.equal(actions.length, 3);
  assert.equal(new Set(actions.map(action => action.fingerprint)).size, 2);
  for (const action of actions) {
    assert.ok(action.summary.length <= 2000 && action.summary.isWellFormed());
    assert.match(action.summary, currentLang() === 'zh-CN' ? /完整命令见参数摘要/ : /full command in parameters summary/i);
    assert.ok(!action.summary.includes('SYNTHETIC_APPROVAL_TOKEN'));
    assert.equal(action.parameters_summary, expected);
  }
});

test('commands above the parameter limit fit without hiding their middle', () => {
  const native = { options: { token: 'SYNTHETIC_APPROVAL_TOKEN' } };
  const command = 'x'.repeat(1899) + '😀' + 'y'.repeat(3980);
  const review = NativeRuntime.prototype._review.call(native, 1, 'command', { command, cwd: '/synthetic' });
  const marker = msg('\n…（剩余命令见参数摘要）', '\n… (remainder in parameters summary)');
  assert.ok(review.summary.endsWith(marker) && review.summary.length <= 2000 && review.parametersSummary.length <= 4000);
  assert.ok(review.summary.isWellFormed() && review.parametersSummary.isWellFormed());
  assert.equal(review.summary.slice(0, -marker.length) + review.parametersSummary, command);
});

for (const [issue, repeat] of [['too_long', false], ['too_long', true], ['inline_credentials', false], ['inline_credentials', true]])
test(`a ${issue} request with no decline resumes once (repeated: ${repeat})`, async t => {
  const f = await operationFixture(t, { steps: 1, selected: null, abortOnCancel: true, alterRequest: request => {
    if (repeat || request.turnId === 'synthetic-turn-1') {
      request.review = issue === 'too_long' ? { tooLong: 'command' } : null;
      request.reviewUnavailable = request.review ? undefined : issue;
      request.decisions = request.review ? ['accept', 'cancel'] : ['cancel'];
    }
  } });
  await f.run();
  assert.deepEqual(f.responses.map(item => item.value), ['cancel', repeat ? 'cancel' : 'accept']);
  assert.equal(f.runtime.prompts.length, 2);
  assert.equal(f.runtime.prompts[0].thread, f.runtime.prompts[1].thread);
  assert.match(f.runtime.prompts[1].text, /不要重复已执行的步骤/);
  assert.match(f.runtime.prompts[1].text, issue === 'too_long' ? /更短、可单独审查/ : /若必须依赖原请求，请说明阻塞/);
  const cards = f.hub.commands.filter(item => item.operation === 'interactions.create');
  assert.equal(cards.length, repeat ? 0 : 1);
  assert.ok(cards.every(item => item.payload.operation_context === undefined), 'the continuation cannot inherit a batch grant');
});

for (const repeat of [false, true]) test(`a completed turn with an automatically declined overlong request resumes once (repeated: ${repeat})`, async t => {
  const f = await operationFixture(t, { steps: 1, selected: null, alterRequest: request => {
    if (repeat || request.turnId === 'synthetic-turn-1') request.review = { tooLong: 'command' };
  } });
  await f.run();
  assert.deepEqual(f.responses.map(item => item.value), ['decline', repeat ? 'decline' : 'accept']);
  assert.equal(f.runtime.prompts.length, 2);
  assert.equal(f.runtime.prompts[0].thread, f.runtime.prompts[1].thread);
  assert.match(f.runtime.prompts[1].text, /更短、可单独审查/);
  assert.match(f.runtime.prompts[1].text, /不要原样重发被拒的请求/);
  assert.ok(f.hub.commands.filter(item => item.operation === 'interactions.create')
    .every(item => item.payload.operation_context === undefined), 'no operation grant survives the recovery');
});

test('a real user rejection after an automatic overlong decline prevents recovery', async t => {
  const f = await operationFixture(t, { steps: 2, selected: null, decision: 'reject', alterRequest: (request, step) => {
    if (step === 0) request.review = { tooLong: 'command' };
  } });
  await f.run();
  assert.deepEqual(f.responses.map(item => item.value), ['decline', 'decline']);
  assert.equal(f.runtime.prompts.length, 1);
});

for (const invalidate of ['stop', 'permission', 'permission-epoch', 'generation', 'lease'])
test(`an automatic overlong decline cannot recover after ${invalidate}`, async t => {
  const f = await operationFixture(t, { steps: 1, selected: null,
    alterRequest: request => { request.review = { tooLong: 'command' }; },
    onResponse: f => {
      const route = f.instance.routes.get(projectId);
      if (invalidate === 'stop') f.instance.turnControls.active.get(route).stopRequested = true;
      if (invalidate === 'permission') route.binding.permissions = [];
      if (invalidate === 'permission-epoch') route.permissionEpoch = (route.permissionEpoch ?? 0) + 1;
      if (invalidate === 'generation') route.binding.workspace = { ...route.binding.workspace, generation: 9 };
      if (invalidate === 'lease') f.instance.leaseAt = -Infinity;
    },
  });
  await f.run();
  assert.equal(f.runtime.prompts.length, 1);
});

for (const operation of ['interactions.create', 'interactions.approval_use']) {
  test(`${operation} validation rejection declines one command and lets the next request be checked`, async t => {
    const warnings = [];
    const logger = { ...log, warn: (event, fields) => warnings.push({ event, ...fields }) };
    let calls = 0;
    const rejectFirst = () => {
      if (++calls === 1) throw Object.assign(error('VALIDATION_ERROR', 422), { operation, validationField: 'action.summary' });
    };
    const f = await operationFixture(t, { steps: 2, logger,
      ...(operation === 'interactions.create' ? { onCreate: rejectFirst } : { onUse: rejectFirst }) });
    await f.run();
    assert.deepEqual(f.responses.map(item => item.value), ['decline', 'accept']);
    assert.ok(warnings.some(item => item.event === 'receiver-operation-failed' && item.operation === operation
      && item.code === 'VALIDATION_ERROR' && item.status === 422 && item.field === 'action.summary'));
  });
}

for (const concurrent of [false, true]) test(`one operation aggregates ten distinct ${concurrent ? 'concurrent' : 'sequential'} native commands and never grants the next input`, async t => {
  const f = await operationFixture(t, { concurrent, onResponse: (f, value, fingerprint) => {
    assert.equal(value, 'accept');
    assert.ok(f.hub.commands.some(item => item.operation === 'interactions.approval_use' && item.payload.action.fingerprint === fingerprint),
      'every original RPC, including the first, follows its own authoritative Hub Use');
  } });
  await f.run();
  const commands = name => f.hub.commands.filter(item => item.operation === name);
  assert.equal(commands('interactions.create').length, 1);
  assert.equal(commands('interactions.approval_use').length, 10);
  assert.equal(new Set(commands('interactions.approval_use').map(item => item.payload.action.fingerprint)).size, 10);
  assert.deepEqual(f.responses.map(item => item.value), Array(10).fill('accept'));
  const first = commands('interactions.create')[0].payload;
  assert.equal(first.operation_context.source_event_id, eventId);
  assert.equal(first.approval_options[0].scope, 'operation');
  assert.match(first.approval_options[0].description, currentLang() === 'zh-CN' ? /不跨消息或会话/ : /never spans messages or sessions/i);
  assert.deepEqual(commands('interactions.approval_finish')[0].payload, { interaction_id: commands('interactions.approval_use')[0].payload.interaction_id,
    receiver_context: first.receiver_context, operation_context: first.operation_context, state: 'completed' });
  assert.equal(f.store.binding(projectId).sessionApproval, undefined);
  await f.run({ event: ids[7], source: ids[8], seq: 2 });
  assert.equal(commands('interactions.create').length, 2);
  assert.equal(commands('interactions.approval_use').length, 20);
  assert.notEqual(commands('interactions.create')[1].payload.operation_context.operation_id, first.operation_context.operation_id);
  assert.equal(commands('interactions.create')[1].payload.operation_context.source_event_id, ids[7]);
  for (const item of f.hub.commands) assert.ok(item.key.length <= 128);
  // On Windows reading state.json while the live connector replaces it can block
  // the atomic rename. Inspect the persisted state once polling and writes stop.
  await f.instance.stop();
  const persisted = await readFile(f.store.file, 'utf8');
  for (const card of commands('interactions.create')) {
    assert.equal(persisted.includes(card.payload.operation_context.operation_id), false, 'operation grants are never persisted/recovered');
  }
});

test('one explicit operation grant spans only its publication reminder and is finished afterwards', async t => {
  const f = await operationFixture(t, { steps: 2, nudge: true });
  await f.run();
  assert.equal(f.runtime.prompts.length, 2);
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.create').length, 1);
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.approval_use').length, 4);
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.approval_finish').length, 1);
});

for (const terminal of ['revoked', 'expired', 'unavailable', 'completed', 'not_granted']) test(`${terminal} operation Use cancels remaining commands without creating more cards`, async t => {
  let uses = 0;
  const f = await operationFixture(t, { concurrent: true, onUse: () => ++uses === 1 ? 'active' : terminal });
  await f.run();
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.create').length, 1);
  assert.equal(uses, 2);
  assert.deepEqual(f.responses.map(item => item.value), ['accept', ...Array(9).fill('cancel')]);
  assert.equal(f.hub.commands.find(item => item.operation === 'interactions.approval_finish').payload.state, 'cancelled');
});

for (const invalidate of ['network', 'generation', 'lease', 'permission', 'native-turn']) test(`${invalidate} invalidation is rechecked after Hub Use before native acceptance`, async t => {
  const f = await operationFixture(t, { concurrent: true, onUse: f => {
    const route = f.instance.routes.get(projectId);
    if (invalidate === 'network') throw error('NETWORK', 503);
    if (invalidate === 'generation') route.binding.workspace = { ...route.binding.workspace, generation: 1, request_id: ids[12] };
    if (invalidate === 'lease') f.instance.leaseAt = -Infinity;
    if (invalidate === 'permission') route.binding.permissions = [];
    if (invalidate === 'native-turn') f.runtime.activeTurn = 'different-turn';
    return 'active';
  } });
  await f.run();
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.create').length, 1);
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.approval_use').length, 1);
  assert.deepEqual(f.responses.map(item => item.value), Array(10).fill('cancel'));
});

test('rejecting the first operation card cancels concurrent waiters without a grant or repeated cards', async t => {
  const f = await operationFixture(t, { concurrent: true, decision: 'reject' });
  await f.run();
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.create').length, 1);
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.approval_use').length, 0);
  assert.deepEqual(f.responses.map(item => item.value), ['decline', ...Array(9).fill('cancel')]);
});

test('choosing once remains once; an older Hub never receives operation fields or commands', async t => {
  for (const supported of [true, false]) {
    const f = await operationFixture(t, { steps: 2, selected: null, supported });
    await f.run();
    const created = f.hub.commands.filter(item => item.operation === 'interactions.create');
    assert.equal(created.length, 2);
    assert.deepEqual(f.responses.map(item => item.value), ['accept', 'accept']);
    assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.approval_use').length, 0);
    if (!supported) for (const item of created) {
      assert.equal(item.payload.operation_context, undefined);
      assert.equal(item.payload.approval_options.some(option => option.scope === 'operation'), false);
    }
  }
});

test('operation option without an active source attempt is unknown and cannot broaden native approval', async t => {
  const f = await operationFixture(t);
  const route = f.instance.routes.get(projectId), decisions = [];
  await f.instance.approval({ threadId: route.threadId, turnId: 'not-owned', kind: 'command', decisions: ['accept'],
    review: { summary: 'synthetic command', fingerprint: 'a'.repeat(64) }, respond: value => { decisions.push(value); return true; } });
  assert.deepEqual(decisions, ['cancel']);
  assert.equal(f.hub.commands.find(item => item.operation === 'interactions.create').payload.operation_context, undefined);
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.approval_use').length, 0);
});

for (const unsafe of ['no-review', 'unreviewable-file', 'no-decline', 'no-accept', 'file', 'old-turn']) test(`an active operation does not approve ${unsafe} requests`, async t => {
  const warnings = [];
  const f = await operationFixture(t, { steps: 3, logger: { ...log, warn: (event, fields) => warnings.push({ event, ...fields }) },
    alterRequest: (request, step) => {
      if (step !== 1) return;
      if (['no-review', 'unreviewable-file', 'no-decline'].includes(unsafe)) request.review = null;
      if (unsafe === 'no-decline') request.decisions = ['accept', 'cancel'];
      if (unsafe === 'no-accept') request.decisions = ['cancel'];
      if (unsafe === 'file' || unsafe === 'unreviewable-file') request.kind = 'file_change';
      if (unsafe === 'old-turn') request.turnId = 'old-turn';
    } });
  await f.run();
  const rejected = unsafe === 'no-review' || unsafe === 'unreviewable-file' ? 'decline' : 'cancel';
  assert.deepEqual(f.responses.map(item => item.value), ['accept', rejected, 'accept']);
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.create').length, 1);
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.approval_use').length, 2);
  if (unsafe === 'unreviewable-file')
    assert.deepEqual(warnings.find(item => item.event === 'approval-review-unavailable'),
      { event: 'approval-review-unavailable', kind: 'file_change', reason: 'unavailable', decision: 'decline' });
});

for (const wrong of ['operation_id', 'source_event_id']) test(`an active Use response for another ${wrong} cannot authorize the original RPC`, async t => {
  const f = await operationFixture(t, { onUse: (f, payload) => ({ ...payload.operation_context, [wrong]: ids[14], state: 'active' }) });
  await f.run();
  assert.deepEqual(f.responses.map(item => item.value), Array(10).fill('cancel'));
  assert.equal(f.hub.commands.filter(item => item.operation === 'interactions.approval_use').length, 1);
});

for (const status of ['interrupted', 'failed']) test(`${status} native processing finishes its operation with the corresponding terminal state`, async t => {
  const f = await operationFixture(t, { steps: 1, status });
  await f.run();
  assert.equal(f.hub.commands.find(item => item.operation === 'interactions.approval_finish').payload.state,
    status === 'interrupted' ? 'cancelled' : 'failed');
});

test('a failed finish cannot preserve local authorization or authorize a later request', async t => {
  const f = await operationFixture(t, { steps: 1, onFinish: () => { throw error('NETWORK', 503); } });
  await f.run();
  assert.equal(f.instance.routes.get(projectId).operation, null);
  await f.run({ event: ids[7], source: ids[8], seq: 2 });
  const created = f.hub.commands.filter(item => item.operation === 'interactions.create');
  assert.equal(created.length, 2);
  assert.notEqual(created[0].payload.operation_context.operation_id, created[1].payload.operation_context.operation_id);
});

test('a new input arriving during processing waits for the old operation to finish and receives its own grant', async t => {
  let queued = false;
  const f = await operationFixture(t, { steps: 3, onResponse: f => {
    if (queued) return;
    queued = true;
    f.hub.message({ event: ids[7], source: ids[8], seq: 2 });
  } });
  await f.run();
  await until(() => f.store.event(ids[7])?.state === 'completed');
  await until(() => !f.instance.routes.get(projectId).executing);
  const operations = f.hub.commands.filter(item => ['interactions.create', 'interactions.approval_finish'].includes(item.operation));
  assert.deepEqual(operations.map(item => item.operation), ['interactions.create', 'interactions.approval_finish', 'interactions.create', 'interactions.approval_finish']);
  assert.equal(operations[0].payload.operation_context.source_event_id, eventId);
  assert.equal(operations[2].payload.operation_context.source_event_id, ids[7]);
  assert.deepEqual(f.responses.map(item => item.value), Array(6).fill('accept'), 'arrival queues new input; it does not interrupt the old turn');
});

test('stop releases the lease and removes only its own instance files', async t => {
  const f = await setup(t);
  assert.equal(await f.instance.stop(), 0);
  assert.equal(await f.instance.stop(), 0);
  assert.ok(f.hub.commands.some(command => command.operation === 'receivers.release'));
  await assert.rejects(readFile(path.join(f.store.dir, 'connector.lock')), { code: 'ENOENT' });
});

test('a new route retries its snapshot after a transient failure and starts receiving', async t => {
  const hub = fakeHub();
  hub.visible = false;
  const f = await setup(t, { hub });
  hub.visible = true;
  const get = hub.get.bind(hub);
  let fail = true;
  hub.get = async (url, query) => {
    if (url.endsWith('/snapshot') && fail) { fail = false; throw error('NETWORK', 503); }
    return get(url, query);
  };
  await assert.rejects(f.instance.discover(), { code: 'NETWORK' });
  assert.equal(f.instance.routes.get(projectId).initialized, false);
  await f.instance.discover();
  hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  assert.equal(f.runtime.prompts.length, 1);
});

test('native exit reports failure before stopping and releasing its lease', async t => {
  const f = await setup(t);
  const previousExit = process.exitCode;
  t.after(() => { process.exitCode = previousExit; });
  f.runtime.emit('closed', { code: 7 });
  await until(() => f.instance.stopped);
  await f.instance.stop();
  assert.ok(f.hub.reports.some(report => report.session === 'failed' && report.error?.code === 'agent_exited'));
  assert.ok(f.hub.commands.some(command => command.operation === 'receivers.release'));
});

test('a native close failure makes stop fail instead of returning false success', async t => {
  const f = await setup(t);
  f.instance.routes.get(projectId).threadId = 'thread-owned';
  f.runtime.close = async () => { throw error('CLEANUP_FAILED'); };
  assert.equal(await f.instance.stop(), 1);
});

test('membership replacement preserves never-delivered queued work', async t => {
  const f = await setup(t);
  // Freeze intake temporarily, enqueue an ID-only event, then rebind.
  f.instance.routes.get(projectId).frozen = true;
  f.hub.message();
  await f.store.ingest({ eventId, projectId, seq: 1, type: 'message.created', payload: { message_id: messageId } });
  f.hub.membership = ids[10];
  await f.instance.discover();
  await until(() => f.store.event(eventId)?.state === 'completed');
  assert.equal(f.runtime.prompts.length, 1);
});

test('a turn the Harness keeps retrying is logged once per kind, and every turn logs its outcome', async t => {
  class Retrying extends Native {
    async prompt(thread, text) {
      this.prompts.push({ thread, text });
      for (const kind of ['network', 'network', 'limited']) this.emit('turn-error', { threadId: thread, willRetry: true, kind });
      this.emit('unsupported-request', { method: 'mcpServer/elicitation/request' });
      return { status: 'completed' };
    }
  }
  const lines = [];
  const logger = { info: (event, fields) => lines.push([event, fields]), warn: (event, fields) => lines.push([event, fields]), error: handled, debug: handled };
  const { hub, store } = await setup(t, { runtime: new Retrying(), logger });
  hub.message();
  await until(() => store.event(eventId)?.state === 'completed');
  await until(() => lines.some(([event]) => event === 'turn-done'));
  assert.deepEqual(lines.filter(([event]) => event === 'native-retrying'), [['native-retrying', { kind: 'network' }], ['native-retrying', { kind: 'limited' }]]);
  assert.deepEqual(lines.find(([event]) => event === 'codex-request-unsupported'), ['codex-request-unsupported', { method: 'mcpServer/elicitation/request' }]);
  assert.deepEqual(lines.find(([event]) => event === 'turn-done')[1], { eventId, outcome: 'no_public_reply', status: 'completed', retried: true, nudged: false });
});

test('Codex writes correlated turn timing to the structured service log', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-codex-turn-timing-'));
  const runtime = new NativeRuntime({ executable: process.execPath,
    args: [fileURLToPath(new URL('./fixtures/fake-codex.mjs', import.meta.url)), 'live-work', path.join(dir, 'audit.jsonl')],
    home: path.join(dir, 'home'), workspace: path.join(dir, 'work'), token: 'synthetic-secret', hubUrl: 'http://127.0.0.1:65500' });
  const lines = [];
  const logger = createLogger({ stream: { write: line => lines.push(JSON.parse(line)) } });
  const { hub } = await setup(t, { runtime, logger });
  t.after(() => rm(dir, { recursive: true, force: true }));
  hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
  hub.message();
  await until(() => lines.some(line => line.event === 'turn-done'));
  const milestones = lines.filter(line => line.eventId === eventId);
  assert.deepEqual(milestones.map(line => line.event), [
    'prompt-preparing', 'prompt-session-opening', 'prompt-start', 'native-prompt-accepted',
    'native-prompt-first-progress', 'native-prompt-ended', 'turn-done',
  ]);
  const [, opening, start, accepted, progress, ended, done] = milestones;
  assert.equal(opening.mode, 'start');
  assert.equal(start.session, 'started');
  assert.ok(start.sincePreparingMs >= start.sessionOpenMs);
  assert.ok([start, accepted, progress, ended].every(line => line.sourceAttempt === 1 && line.turnAttempt === 1));
  assert.equal(progress.kind, 'plan');
  assert.ok(progress.elapsedMs <= accepted.elapsedMs, 'early progress retains its receipt time');
  assert.ok(ended.elapsedMs >= accepted.elapsedMs);
  assert.equal(ended.progressSeen, true);
  assert.equal(done.outcome, 'replied');
  assert.doesNotMatch(JSON.stringify(lines), /PRIVATE_|Synthetic streaming step|synthetic-secret|SYNTHETIC_BODY/);
});

test('while the Harness retries its model service the report says so, if the Hub accepts it', async t => {
  for (const supported of [true, false]) {
    let release;
    const gate = new Promise(resolve => { release = resolve; });
    class Retrying extends Native {
      async prompt(thread, text) {
        this.prompts.push({ thread, text });
        this.emit('turn-error', { threadId: thread, willRetry: true, kind: 'network' });
        await gate;
        return { status: 'completed' };
      }
    }
    const hub = fakeHub();
    const meta = hub.meta.bind(hub);
    hub.meta = async () => { const value = await meta(); value.entries.receiver_upstream_errors = supported; return value; };
    const { store } = await setup(t, { hub, runtime: new Retrying() });
    hub.message();
    await until(() => hub.reports.some(report => report.activity === 'responding'));
    if (supported) {
      await until(() => hub.reports.some(report => report.error?.code === 'agent_upstream_unavailable'));
      const retrying = hub.reports.find(report => report.error?.code === 'agent_upstream_unavailable');
      assert.equal(retrying.activity, 'responding');
    } else {
      await new Promise(resolve => setTimeout(resolve, 60));
      assert.ok(hub.reports.every(report => report.error === null), 'an older Hub never sees the code');
    }
    release();
    await until(() => store.event(eventId)?.state === 'completed');
    await until(() => hub.reports.at(-1).activity !== 'responding');
    assert.equal(hub.reports.at(-1).error, null, 'cleared once the turn is over');
  }
});

test('mid-turn upstream recovery clears agent_upstream_unavailable before turn completion and re-reports later disconnects', async t => {
  let step1, step2, step3, finish;
  const g1 = new Promise(resolve => { step1 = resolve; });
  const g2 = new Promise(resolve => { step2 = resolve; });
  const g3 = new Promise(resolve => { step3 = resolve; });
  const g4 = new Promise(resolve => { finish = resolve; });
  class ControlledDisconnect extends Native {
    async prompt(thread, text) {
      this.prompts.push({ thread, text });
      // 1. Working normally -> 2. Brief disconnect
      await g1;
      this.emit('turn-error', { threadId: thread, willRetry: true, kind: 'network' });
      // 3. Reconnected mid-turn (still working!)
      await g2;
      this.emit('turn-recovered', { threadId: thread, turnId: 'turn-1', kind: 'reasoning' });
      // 4. Second disconnect in same turn -> must be reported again (not swallowed by dedupe)
      await g3;
      this.emit('turn-error', { threadId: thread, willRetry: true, kind: 'network' });
      // 5. Recover via live work item started -> then finish
      await g4;
      this.emit('work', { threadId: thread, turnId: 'turn-1', type: 'item', phase: 'started', item: { id: 'cmd-1', kind: 'command', title: 'test', status: 'running' } });
      return { status: 'completed' };
    }
  }
  const lines = [];
  const logger = { info: (event, fields) => lines.push([event, fields]), warn: (event, fields) => lines.push([event, fields]), error: handled, debug: handled };
  const hub = fakeHub();
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const value = await meta(); value.entries.receiver_upstream_errors = true; return value; };
  const { store } = await setup(t, { hub, runtime: new ControlledDisconnect(), logger });
  hub.message();
  await until(() => hub.reports.at(-1)?.activity === 'responding' && hub.reports.at(-1)?.error === null);

  step1();
  await until(() => hub.reports.at(-1)?.activity === 'responding' && hub.reports.at(-1)?.error?.code === 'agent_upstream_unavailable');

  step2();
  await until(() => hub.reports.at(-1)?.activity === 'responding' && hub.reports.at(-1)?.error === null);
  assert.equal(store.event(eventId)?.state, 'in_flight', 'recovered mid-turn while still working');
  assert.ok(lines.some(([event]) => event === 'native-retrying-recovered'));

  step3();
  await until(() => hub.reports.at(-1)?.activity === 'responding' && hub.reports.at(-1)?.error?.code === 'agent_upstream_unavailable');

  finish();
  await until(() => store.event(eventId)?.state === 'completed');
  await until(() => hub.reports.at(-1)?.activity === 'idle' && hub.reports.at(-1)?.error === null);
  assert.equal(lines.find(([event]) => event === 'turn-done')[1].retried, true);
});

test('protocol noise belongs only to the turn where it occurred and does not leak to the next clean turn', async t => {
  class NoisyThenClean extends Native {
    async prompt(thread, text) {
      this.prompts.push({ thread, text });
      if (this.prompts.length === 1) {
        this.emit('protocol-noise', { projectId });
      } else if (this.prompts.length === 3) {
        this.emit('protocol-noise', { projectId });
        this.emit('turn-error', { threadId: thread, willRetry: true, kind: 'network' });
        this.emit('turn-recovered', { threadId: thread, turnId: 'turn-3', kind: 'reasoning' });
      }
      return { status: 'completed' };
    }
  }
  const hub = fakeHub();
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const value = await meta(); value.entries.receiver_upstream_errors = true; return value; };
  const { store, instance, runtime } = await setup(t, { hub, runtime: new NoisyThenClean() });

  hub.message();
  await until(() => store.event(eventId)?.state === 'completed');
  await until(() => !instance.routes.get(projectId).executing);
  assert.equal(hub.reports.at(-1)?.error?.code, 'protocol_violation');

  hub.message({ event: ids[8], source: ids[10], seq: 2 });
  await until(() => store.event(ids[8])?.state === 'completed');
  await until(() => !instance.routes.get(projectId).executing);
  assert.equal(runtime.prompts.length, 2);
  assert.equal(hub.reports.at(-1)?.error, null);

  hub.message({ event: ids[11], source: ids[12], seq: 3 });
  await until(() => store.event(ids[11])?.state === 'completed');
  await until(() => !instance.routes.get(projectId).executing);
  assert.equal(hub.reports.at(-1)?.error?.code, 'protocol_violation');

  hub.message({ event: ids[13], source: ids[14], seq: 4 });
  await until(() => store.event(ids[13])?.state === 'completed');
  await until(() => !instance.routes.get(projectId).executing);
  assert.equal(runtime.prompts.length, 4);
  assert.equal(hub.reports.at(-1)?.error, null);
});

test('helper approval events do not clear a main-turn upstream outage', async t => {
  let end;
  const waiting = new Promise(resolve => { end = resolve; });
  class Disconnected extends Native {
    async prompt(thread, text) {
      this.prompts.push({ thread, text });
      this.emit('turn-error', { threadId: thread, willRetry: true, kind: 'network' });
      await waiting;
      return { status: 'completed' };
    }
  }
  const hub = fakeHub();
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const value = await meta(); value.entries.receiver_upstream_errors = true; return value; };
  const { instance, runtime, store } = await setup(t, { hub, runtime: new Disconnected() });
  hub.message();
  try {
    await until(() => hub.reports.at(-1)?.error?.code === 'agent_upstream_unavailable');
    const route = instance.routes.get(projectId);
    const outage = route.upstream;
    runtime.emit('approval', { threadId: route.threadId, helperThreadId: 'prior-helper', respond: handled });
    assert.strictEqual(route.upstream, outage);
    assert.equal(hub.reports.at(-1)?.error?.code, 'agent_upstream_unavailable');

    // A non-helper current main-turn approval still counts as recovery for the main turn.
    runtime.emit('approval', { threadId: route.threadId, respond: handled });
    assert.equal(route.upstream, null);
  } finally {
    end();
    await until(() => store.event(eventId)?.state === 'completed');
  }
});

test('an answer left in the native session gets one reminder to publish it', async t => {
  const lines = [];
  const logger = { info: (event, fields) => lines.push([event, fields]), warn: handled, error: handled, debug: handled };
  const hub = fakeHub();
  class Answering extends Native {
    async prompt(thread, text) {
      this.prompts.push({ thread, text });
      // First turn: an answer only in Codex. The reminder: published under the same action.
      if (this.prompts.length === 1) return { status: 'completed', finalAnswer: true };
      hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
      return { status: 'completed' };
    }
  }
  const runtime = new Answering();
  const { store } = await setup(t, { hub, runtime, logger });
  hub.message();
  await until(() => store.event(eventId)?.state === 'completed');
  await until(() => lines.some(([event]) => event === 'turn-done'));
  assert.equal(runtime.prompts.length, 2);
  assert.match(runtime.prompts[1].text, /只留在本机会话里/);
  assert.match(runtime.prompts[1].text, new RegExp(`act:${actionIdOf(eventId)}:1`));
  assert.deepEqual(lines.find(([event]) => event === 'turn-done')[1], { eventId, outcome: 'replied', status: 'completed', retried: false, nudged: true });
});

test('no reminder when the turn replied or wrote no final answer', async t => {
  const hub = fakeHub();
  const runtime = new Native();
  const { store } = await setup(t, { hub, runtime });
  hub.message();
  await until(() => store.event(eventId)?.state === 'completed');
  assert.equal(runtime.prompts.length, 1);
});

test('an acknowledgement the receiver did not send does not hide later work', async t => {
  const f = await setup(t);
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed' && f.store.cursor(projectId) === 1);
  // The model can call inbox_ack itself; only a brand-new cursor trusts acknowledged_at.
  f.hub.message({ event: ids[7], source: ids[8], seq: 2, acknowledged: new Date().toISOString() });
  await until(() => f.store.event(ids[7])?.state === 'completed');
  assert.equal(f.runtime.prompts.length, 2);
});

test('the inbox is acknowledged through the cursor once events are terminal', async t => {
  const f = await setup(t);
  f.hub.message();
  const acks = () => f.hub.commands.filter(command => command.operation === 'inbox.ack');
  await until(() => acks().length === 1);
  assert.deepEqual(acks()[0].payload, { through_event_cursor: 1 });
  assert.equal(acks()[0].key, `ack:${projectId}:1`);
  await f.instance.pollRoute(f.instance.routes.get(projectId));
  assert.equal(acks().length, 1, 'an unchanged cursor is not acknowledged again');
});

test('a Hub that rejects the token leaves the progress of the current instance alone', async t => {
  const hub = fakeHub();
  hub.get = async () => { throw error('UNAUTHENTICATED', 401); };
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-codex-connector-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const store = await Store.open(path.join(dir, 'state'));
  await store.switchHubInstance(ids[14]);
  await store.ingest({ eventId, projectId, seq: 5, type: 'message.created', payload: { message_id: messageId } });
  await store.updateEvent(eventId, { state: 'completed' });
  await store.advanceCursor(projectId, 5);
  const config = { hub: { baseUrl: 'http://synthetic.invalid', token: 'SYNTHETIC_TOKEN' },
    codex: { executable: process.execPath, home: path.join(dir, 'home'), workspace: path.join(dir, 'work') },
    stateDir: store.dir, poll: { inboxMs: 15, discoveryMs: 10000, backoffMs: [1], promptTimeoutMs: 50, permissionTimeoutMs: 30 } };
  await assert.rejects(createConnector({ config, hub, runtime: new Native(), store, log }));
  const reopened = await Store.open(store.dir);
  assert.equal(reopened.hubInstanceId, ids[14]);
  assert.equal(reopened.cursor(projectId), 5);
  assert.equal(reopened.event(eventId).state, 'completed');
});

test('returning to a Hub instance resumes its cursor instead of replaying history', async t => {
  const hub = fakeHub();
  hub.message();
  hub.message({ event: ids[7], source: ids[8], seq: 2 });
  const f = await setup(t, { hub, before: async store => {
    await store.switchHubInstance(ids[15]);
    await store.ingest({ eventId, projectId, seq: 1, type: 'message.created', payload: { message_id: messageId } });
    await store.updateEvent(eventId, { state: 'completed' });
    await store.advanceCursor(projectId, 1);
    // A test Hub answered on the same address in between.
    await store.switchHubInstance(ids[14]);
  } });
  await until(() => f.store.event(ids[7])?.state === 'completed');
  assert.equal(f.store.hubInstanceId, ids[15]);
  assert.equal(f.runtime.prompts.length, 1, 'only the message that arrived after the last handled one');
  assert.match(f.runtime.prompts[0].text, new RegExp(actionIdOf(ids[7])));
});

test('runtime reports native model/effort, known window and action deltas without persisting metadata', async t => {
  const hub = fakeHub();
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const value = await meta(); value.entries.receiver_runtime = true; return value; };
  class ObservedNative extends Native {
    getMetadata() { return { model: 'synthetic-model', modelProvider: 'synthetic-provider', reasoningEffort: 'high' }; }
    async open(options) {
      const threadId = await super.open(options);
      this.emit('metadata', { threadId, ...this.getMetadata() }); // emitted before route binding
      return threadId;
    }
    async prompt(threadId, text) {
      this.prompts.push({ threadId, text });
      const second = this.prompts.length > 1;
      this.emit('usage', { threadId, turnId: `native-turn-${this.prompts.length}`, tokenUsage: {
        modelContextWindow: 128000,
        total: { inputTokens: second ? 160 : 100, outputTokens: second ? 42 : 20,
          cachedInputTokens: second ? 25 : 10, reasoningOutputTokens: second ? 9 : 5 },
      } });
      return { status: 'completed' };
    }
  }
  const f = await setup(t, { hub, runtime: new ObservedNative() });
  hub.message();
  await until(() => hub.reports.at(-1)?.runtime?.turn != null);
  const first = hub.reports.at(-1).runtime;
  assert.equal(first.model.id, 'synthetic-model');
  assert.equal(first.model.basis, 'configured');
  assert.equal(first.reasoning.effort_raw, 'high');
  assert.equal(first.context.window_tokens.value, 128000);
  assert.equal(first.context.used_tokens.quality, 'unknown');
  assert.equal(first.usage, undefined, 'no baseline is missing data, not unsupported usage');
  hub.message({ event: ids[7], source: ids[8], seq: 2 });
  await until(() => hub.reports.at(-1)?.runtime?.usage?.input_tokens.value === 60 && hub.reports.at(-1)?.runtime?.turn);
  const second = hub.reports.at(-1).runtime;
  assert.equal(second.usage.output_tokens.value, 22);
  assert.equal(second.usage.cached_input_tokens.value, 15);
  assert.equal(second.usage.reasoning_output_tokens.value, 4);
  assert.ok(second.turn.duration_ms >= 0);
  const persisted = await readFile(f.store.file, 'utf8');
  assert.equal(persisted.includes('synthetic-model'), false);
  assert.equal(persisted.includes('reasoningEffort'), false);
});

test('an old Hub receives no runtime fields even when Codex provides metadata', async t => {
  const runtime = new Native();
  runtime.getMetadata = () => ({ model: 'synthetic-model', reasoningEffort: 'high' });
  const f = await setup(t, { runtime });
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  assert.ok(f.hub.reports.every(report => !Object.hasOwn(report, 'runtime')));
});

test('unexpected native unsubscribe returns 1 and logs only safe cleanup codes', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'hh-codex-cleanup-'));
  const runtime = new NativeRuntime({ executable: process.execPath,
    args: [fileURLToPath(new URL('./fixtures/fake-codex.mjs', import.meta.url)), 'unsubscribe-unexpected', path.join(dir, 'audit.jsonl')],
    home: path.join(dir, 'home'), workspace: path.join(dir, 'work'), token: 'synthetic-secret', hubUrl: 'http://127.0.0.1:65500' });
  t.after(async () => { await runtime.stop().catch(() => {}); await rm(dir, { recursive: true, force: true }); });
  const lines = [];
  const logger = Object.fromEntries(['info', 'warn', 'error', 'debug'].map(level => [level, (event, fields) => lines.push({ level, event, ...fields })]));
  const f = await setup(t, { runtime, logger });
  const route = f.instance.routes.get(projectId);
  route.threadId = await runtime.open();
  assert.equal(await f.instance.stop(), 1);
  assert.ok(lines.some(line => line.event === 'shutdown-cleanup-failed' && line.level === 'warn' && line.code === 'CLEANUP_FAILED'));
  assert.ok(lines.some(line => line.event === 'connector-stopped' && line.failed === true));
  assert.equal(JSON.stringify(lines).includes('unexpected-synthetic-status'), false);
  assert.equal(JSON.stringify(lines).includes('synthetic-secret'), false);
});

test('shutdown logs an untrusted cleanup error as UNKNOWN and still returns 1', async t => {
  const runtime = new Native();
  runtime.stop = async () => { throw Object.assign(new Error('SYNTHETIC_PRIVATE'), { code: 'SYNTHETIC_PRIVATE' }); };
  const lines = [];
  const logger = { ...log, warn: (event, fields) => lines.push({ event, ...fields }) };
  const f = await setup(t, { runtime, logger });
  assert.equal(await f.instance.stop(), 1);
  assert.deepEqual(lines, [{ event: 'shutdown-cleanup-failed', phase: 'native_stop', code: 'UNKNOWN' }]);
});

test('new metric capabilities gate independently and tool facts never persist in state or logs', async t => {
  for (const [session, v2] of [[false, false], [true, false], [false, true], [true, true]]) {
    const hub = fakeHub();
    const meta = hub.meta.bind(hub);
    hub.meta = async () => { const value = await meta(); Object.assign(value.entries, {
      receiver_runtime: true, receiver_session_usage: session, receiver_runtime_v2: v2,
    }); return value; };
    class MetricsNative extends Native {
      getMetadata() { return { model: 'synthetic-model' }; }
      async prompt(threadId, text) {
        this.prompts.push({ threadId, text });
        const turnId = `metric-turn-${this.prompts.length}`;
        this.emit('native-turn-started', { threadId, turnId });
        this.emit('metric-item', { threadId, turnId, itemId: 'c', phase: 'completed', compaction: true });
        this.emit('metric-item', { threadId, turnId, itemId: 'tool', phase: 'started', kind: 'hub' });
        this.emit('metric-item', { threadId, turnId, itemId: 'tool', phase: 'completed', kind: 'hub', status: 'failed', durationMs: 7 });
        this.emit('usage', { threadId, turnId, tokenUsage: { total: { inputTokens: 500, outputTokens: 40, cachedInputTokens: 200, reasoningOutputTokens: 10 } } });
        this.emit('native-turn-completed', { threadId, turnId, status: 'completed' });
        return { status: 'completed' };
      }
    }
    const lines = [];
    const logger = Object.fromEntries(['info', 'warn', 'error', 'debug'].map(level => [level, (event, fields) => lines.push({ event, ...fields })]));
    const f = await setup(t, { hub, runtime: new MetricsNative(), logger });
    hub.message();
    await until(() => hub.reports.at(-1)?.runtime?.turn);
    const block = hub.reports.at(-1).runtime;
    assert.equal(Object.hasOwn(block, 'session_usage'), session);
    assert.equal(Object.hasOwn(block, 'tools'), v2);
    assert.equal(block.turn.outcome, v2 ? 'completed' : undefined);
    assert.equal(block.usage, undefined);
    assert.equal(block.context.compaction_count, 1);
    if (session) assert.equal(block.session_usage.reasoning_output_tokens.value, 10);
    if (v2) {
      assert.equal(block.tools.calls.value, 1);
      assert.equal(block.tools.failed.value, 1);
      assert.equal(block.tools.total_ms.value, 7);
      assert.equal(block.tools.active, null);
    }
    const persisted = await readFile(f.store.file, 'utf8');
    assert.equal(persisted.includes('metric-turn'), false);
    assert.equal(persisted.includes('synthetic-model'), false);
    assert.equal(JSON.stringify(lines).includes('synthetic-model'), false);
    await f.instance.stop();
  }
});

test('reminder prompt owns its outcome, usage and tools while session usage includes both turns', async t => {
  const hub = fakeHub();
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const value = await meta(); Object.assign(value.entries, {
    receiver_runtime: true, receiver_session_usage: true, receiver_runtime_v2: true,
  }); return value; };
  class NudgeMetrics extends Native {
    async prompt(threadId, text) {
      this.prompts.push({ threadId, text });
      const second = this.prompts.length === 2, turnId = second ? 'reminder' : 'first';
      this.emit('native-turn-started', { threadId, turnId });
      if (!second) {
        this.emit('metric-item', { threadId, turnId, itemId: 'tool', phase: 'started', kind: 'shell' });
        this.emit('metric-item', { threadId, turnId, itemId: 'tool', phase: 'completed', kind: 'shell', status: 'completed', durationMs: 12 });
      }
      this.emit('usage', { threadId, turnId, tokenUsage: { total: {
        inputTokens: second ? 150 : 100, outputTokens: second ? 30 : 20,
        cachedInputTokens: second ? 40 : 20, reasoningOutputTokens: second ? 8 : 5,
      } } });
      const status = second ? 'interrupted' : 'completed';
      this.emit('native-turn-completed', { threadId, turnId, status });
      return { status, ...(!second ? { finalAnswer: true } : {}) };
    }
  }
  const f = await setup(t, { hub, runtime: new NudgeMetrics() });
  hub.message();
  await until(() => hub.reports.at(-1)?.runtime?.turn?.outcome === 'cancelled');
  const block = hub.reports.at(-1).runtime;
  assert.equal(block.usage.input_tokens.value, 50);
  assert.equal(block.session_usage.input_tokens.value, 150);
  assert.equal(block.tools.calls.value, 0);
  assert.equal(f.runtime.prompts.length, 2);
});

test('model usage checkpoints refresh before prompt completion, require their own gate and adopt it without restart', async t => {
  const hub = fakeHub();
  const meta = hub.meta.bind(hub);
  let checkpoints = false, finish, emitMore;
  hub.meta = async () => {
    const value = await meta();
    Object.assign(value.entries, { receiver_runtime: true, receiver_session_usage: true, receiver_output_throughput: true,
      receiver_output_throughput_checkpoints: checkpoints });
    return value;
  };
  class CheckpointNative extends Native {
    async prompt(threadId, text) {
      this.prompts.push({ threadId, text });
      const turnId = `checkpoint-${this.prompts.length}`;
      this.emit('native-turn-started', { threadId, turnId });
      await new Promise(resolve => setTimeout(resolve, 8));
      const emitUsage = outputTokens => this.emit('usage', { threadId, turnId,
        tokenUsage: { last: { totalTokens: 1200 }, modelContextWindow: 10000,
          total: { inputTokens: 1000, outputTokens, cachedInputTokens: 400, reasoningOutputTokens: 0 } } });
      emitUsage(this.prompts.length === 1 ? 100 : 300);
      if (this.prompts.length === 1) {
        await new Promise(resolve => { finish = resolve; });
      } else {
        emitMore = () => emitUsage(500);
        await new Promise(resolve => { finish = resolve; });
      }
      this.emit('native-turn-completed', { threadId, turnId, status: 'completed' });
      return { status: 'completed' };
    }
  }
  t.after(() => finish?.());
  const f = await setup(t, { hub, runtime: new CheckpointNative() });
  hub.message();
  await until(() => hub.reports.at(-1)?.runtime?.session_usage?.cached_input_tokens?.value === 400);
  assert.equal(hub.reports.at(-1).runtime.context.used_tokens.value, 1200);
  assert.equal(hub.reports.at(-1).runtime.output_throughput, undefined);
  finish();
  await until(() => hub.reports.at(-1)?.runtime?.turn);
  assert.equal(f.instance.outputThroughputCheckpoints, false);
  checkpoints = true;
  await f.instance.discoverNow();
  assert.equal(f.instance.outputThroughputCheckpoints, true);
  hub.message({ event: ids[7], source: ids[8], seq: 2 });
  await until(() => hub.reports.at(-1)?.runtime?.output_throughput?.timing_basis === 'turn_elapsed');
  const live = hub.reports.at(-1);
  assert.equal(live.activity, 'responding');
  assert.equal(live.runtime.turn, null);
  assert.equal(live.runtime.output_throughput.output_tokens.value, 200);
  assert.equal(live.runtime.output_throughput.scope, 'turn');
  assert.equal(live.runtime.tools, undefined, 'checkpoint reporting must not depend on runtime_v2');
  const sampleId = live.runtime.output_throughput.sample_id;
  emitMore();
  await until(() => hub.reports.at(-1)?.runtime?.output_throughput?.output_tokens?.value === 400);
  assert.notEqual(hub.reports.at(-1).runtime.output_throughput.sample_id, sampleId);
  checkpoints = false;
  await f.instance.discoverNow();
  const route = f.instance.routes.get(projectId);
  await f.instance.report(route);
  assert.equal(hub.reports.at(-1).runtime.output_throughput, undefined, 'old Hub cannot receive the new timing enum');
  finish();
  await until(() => hub.reports.at(-1)?.runtime?.output_throughput?.timing_basis === 'turn_wall');
  const persisted = await readFile(f.store.file, 'utf8');
  assert.equal(persisted.includes('turn_elapsed'), false, 'samples are runtime-only');
});

test('tool activity is coalesced into live reports and cleared after native completion', async t => {
  const hub = fakeHub();
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const value = await meta(); Object.assign(value.entries, { receiver_runtime: true, receiver_runtime_v2: true }); return value; };
  let finish;
  class LiveTool extends Native {
    async prompt(threadId, text) {
      this.prompts.push({ threadId, text });
      const turnId = 'live';
      this.emit('native-turn-started', { threadId, turnId });
      this.emit('metric-item', { threadId, turnId, itemId: 'a', phase: 'started', kind: 'hub' });
      await new Promise(resolve => { finish = resolve; });
      this.emit('metric-item', { threadId, turnId, itemId: 'a', phase: 'completed', kind: 'hub', status: 'completed', durationMs: 300 });
      this.emit('native-turn-completed', { threadId, turnId, status: 'completed' });
      return { status: 'completed' };
    }
  }
  const f = await setup(t, { hub, runtime: new LiveTool() });
  t.after(() => finish?.());
  hub.message();
  await until(() => hub.reports.at(-1)?.runtime?.tools?.active?.kind === 'hub');
  assert.equal(hub.reports.at(-1).activity, 'responding');
  finish();
  await until(() => hub.reports.at(-1)?.runtime?.turn?.outcome === 'completed');
  assert.equal(hub.reports.at(-1).runtime.tools.active, null);
});

function workHub({ receiverWork = true, showThoughts = true, background = false,
  history = false, details = false, targets = false, workspace = false } = {}) {
  const hub = workspace ? workspaceHub() : fakeHub();
  hub.posts = [];
  hub.post = async (url, body) => { hub.posts.push({ url, body: structuredClone(body) }); return { accepted: true, revision: body.revision }; };
  hub.meta = async () => ({ hub_instance_id: ids[15], entries: { receiver_reports: true, action_outputs: true, message_lookup: true,
    receiver_thoughts: true, ...(receiverWork ? { receiver_work: true } : {}),
    ...(workspace ? { receiver_workspaces: true } : {}),
    ...(background ? { receiver_background_tasks: true } : {}),
    ...(history ? { receiver_background_task_history: true } : {}),
    ...(details ? { receiver_background_task_details: true } : {}),
    ...(targets ? { receiver_background_task_targets: true } : {}) } });
  const get = hub.get;
  hub.get = async function (url, query) {
    const value = await get.call(this, url, query);
    return url.endsWith('/participation/context') ? { ...value, show_thoughts: showThoughts } : value;
  };
  hub.work = () => hub.posts.filter(post => post.url === `/api/v1/projects/${projectId}/receiver-work/sync`);
  return hub;
}

for (const scenario of ['visible', 'hidden', 'revoked', 'disabled']) test(`live.work.v1 Codex connector experiment: ${scenario}`, async t => {
  const hub = workHub({ receiverWork: scenario !== 'disabled', showThoughts: scenario !== 'hidden' });
  const runtime = new Native();
  runtime.configureLiveActivity = options => { runtime.liveOptions = options; };
  let finish;
  t.after(() => finish?.());
  runtime.prompt = async (threadId, text) => {
    runtime.prompts.push({ threadId, text });
    const turnId = 'synthetic-live-execution';
    let sequence = 0;
    const emit = (type, fields = {}) => runtime.emit('work', { threadId, turnId, type: 'live', event: {
      version: 1, execution_id: turnId, sequence: ++sequence, type, ...fields } });
    runtime.emit('native-turn-started', { threadId, turnId });
    runtime.emit('work', { threadId, turnId, type: 'plan', plan: [{ text: 'Synthetic live step', status: 'in_progress' }] });
    if (runtime.liveOptions.enabled) {
      emit('start', { activity_id: 'summary-live', kind: 'thought' });
      emit('update', { activity_id: 'summary-live', ...(runtime.liveOptions.showThoughts(threadId) ? { text: 'Visible summary SYNTHETIC_TOK' } : {}) });
      emit('start', { activity_id: 'reply-live', kind: 'reply' });
      emit('update', { activity_id: 'reply-live' });
    }
    await new Promise(resolve => { finish = resolve; });
    if (runtime.liveOptions.enabled) {
      emit('complete', { activity_id: 'summary-live', status: 'completed',
        ...(runtime.liveOptions.showThoughts(threadId) ? { text: 'Canonical summary with SYNTHETIC_TOKEN hidden.' } : {}) });
      emit('complete', { activity_id: 'reply-live', status: 'completed' });
      emit('end', { status: 'completed' });
      emit('update', { activity_id: 'summary-live', text: 'LATE_PRIVATE_TEXT' });
    }
    runtime.emit('work', { threadId, turnId, type: 'plan', plan: [{ text: 'Synthetic live step', status: 'completed' }] });
    runtime.emit('native-turn-completed', { threadId, turnId, status: 'completed' });
    return { status: 'completed' };
  };
  const f = await setup(t, { hub, runtime });
  hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
  hub.message();
  await until(() => !!finish);
  assert.equal(runtime.liveOptions.enabled, scenario !== 'disabled');
  if (scenario !== 'disabled') {
    await until(() => hub.work().some(post => post.body.snapshot.steps.some(step => step.items.some(item => item.kind === 'thought' && item.status === 'running'))));
    assert.equal(f.store.event(eventId).state, 'in_flight', 'Hub receives real activity before the turn completes');
    const liveItems = hub.work().at(-1).body.snapshot.steps.flatMap(step => step.items);
    assert.ok(liveItems.some(item => item.title === msg('生成回复', 'Generating reply')));
    assert.ok(!JSON.stringify(hub.work()).includes('SYNTHETIC_TOK'), 'split credential prefix is not published');
    if (scenario === 'revoked') {
      const route = f.instance.routes.get(projectId);
      route.binding.showThoughts = false;
      f.instance.configureLiveWork();
      await until(() => !JSON.stringify(hub.work().at(-1).body.snapshot).includes('Visible summary'));
      assert.equal(route.work.showThoughts, false, 'revocation strips stored text without waiting for another native delta');
    }
  }
  finish();
  await until(() => f.store.event(eventId)?.state === 'completed');
  if (scenario === 'disabled') assert.equal(hub.work().length, 0);
  else {
    await until(() => hub.work().at(-1).body.snapshot.plan.every(step => step.status === 'completed'));
    const finalItems = hub.work().at(-1).body.snapshot.steps.flatMap(step => step.items);
    const summary = finalItems.filter(item => item.kind === 'thought');
    assert.equal(summary.length, 1);
    assert.equal(summary[0].status, 'completed');
    assert.equal(summary[0].text ?? '', ['hidden', 'revoked'].includes(scenario) ? '' : 'Canonical summary with [REDACTED] hidden.');
    assert.ok(finalItems.every(item => item.status !== 'running'));
    assert.ok(!JSON.stringify(hub.work()).includes('LATE_PRIVATE_TEXT'));
  }
  const state = await readFile(path.join(f.store.dir, 'state.json'), 'utf8');
  assert.ok(!state.includes('Canonical summary'));
});

for (const scenario of ['silent', 'replied', 'interaction', 'human']) {
  test(`Codex peer handoff review: ${scenario}`, async t => {
    const hub = fakeHub();
    hub.conversationKind = 'group';
    const meta = hub.meta;
    hub.meta = async () => {
      const result = await meta();
      result.entries.turn_steering = true;
      return result;
    };
    const f = await setup(t, { hub });
    if (scenario === 'replied') hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
    if (scenario === 'interaction') hub.outputs.set(actionIdOf(eventId), [{ interaction_id: cardId }]);
    hub.message({ steering: true, author: scenario === 'human' ? null : ids[9] });
    await until(() => f.store.event(eventId)?.state === 'completed');
    assert.equal(f.runtime.prompts.length, scenario === 'silent' ? 2 : 1);
    if (scenario === 'silent') {
      assert.match(f.runtime.prompts[0].text, /另一位 Harness（agent_id=[^）]+）定向交给你/);
      assert.match(f.runtime.prompts[0].text, new RegExp(`mentions:\\["${ids[9]}"\\]`));
      assert.match(f.runtime.prompts[1].text, /没有产生公开回复/);
      assert.match(f.runtime.prompts[1].text, new RegExp(`mentions:\\["${ids[9]}"\\]`));
      assert.match(f.runtime.prompts[1].text, new RegExp(`parent_message_id=${messageId}`));
      assert.doesNotMatch(f.runtime.prompts[1].text, /不填 mentions/);
      assert.equal(f.runtime.prompts[0].thread, f.runtime.prompts[1].thread);
    }
  });
}

for (const scenario of ['completed', 'interrupted', 'user stop', 'interaction', 'finished plan', 'no plan']) {
  test(`Codex unfinished plan continuation: ${scenario}`, async t => {
    const hub = workHub();
    const f = await setup(t, { hub });
    f.runtime.prompt = async (thread, text) => {
      f.runtime.prompts.push({ thread, text });
      if (scenario !== 'no plan') f.runtime.emit('work', { threadId: thread, type: 'plan',
        plan: [{ text: 'FIXED_STEP', status: scenario === 'finished plan' ? 'completed' : 'in_progress' }] });
      if (scenario === 'user stop') f.instance.turnControls.active.get(f.instance.routes.get(projectId)).stopRequested = true;
      return { status: ['interrupted', 'user stop'].includes(scenario) ? 'interrupted' : 'completed' };
    };
    hub.outputs.set(actionIdOf(eventId), [scenario === 'interaction' ? { interaction_id: cardId } : { counts_as_reply: true }]);
    hub.message();
    await until(() => f.store.event(eventId)?.state === (scenario === 'user stop' ? 'unknown' : 'completed'));
    const continues = ['completed', 'interrupted'].includes(scenario);
    assert.equal(f.runtime.prompts.length, continues ? 2 : 1);
    if (continues) {
      assert.equal(f.runtime.prompts[1].thread, f.runtime.prompts[0].thread);
      assert.match(f.runtime.prompts[1].text, /尚未完成/);
      assert.ok(!f.runtime.prompts[1].text.includes('SYNTHETIC_BODY'));
    }
  });
}

async function workFiles(store) {
  try { return await readdir(path.join(store.dir, 'work')); } catch (error) { if (error.code === 'ENOENT') return []; throw error; }
}

async function eventually(check, ms = 4000) {
  const start = performance.now();
  while (!await check()) {
    if (performance.now() - start > ms) throw new Error('Condition timeout');
    await new Promise(resolve => setTimeout(resolve, 10));
  }
}

function installWork(runtime, workspace) {
  runtime.prompt = async threadId => {
    runtime.prompts.push({ threadId });
    if (runtime.prompts.length > 1) return { status: 'completed' };
    const emit = event => runtime.emit('work', { threadId, turnId: 'native-turn', ...event });
    emit({ type: 'item', phase: 'completed', item: { id: 'early', kind: 'command', status: 'completed', command: 'echo early-before-plan' } });
    emit({ type: 'plan', plan: [{ text: 'Inspect', status: 'in_progress' }, { text: 'Patch', status: 'pending' }] });
    emit({ type: 'item', phase: 'started', item: { id: 'cmd', kind: 'command', status: 'running', command: 'echo SYNTHETIC_TOKEN', paths: [] } });
    emit({ type: 'item', phase: 'completed', item: { id: 'cmd', kind: 'command', status: 'failed', command: 'echo SYNTHETIC_TOKEN', exitCode: 2, durationMs: 42, paths: [] } });
    emit({ type: 'item', phase: 'completed', item: { id: 'think', kind: 'thought', status: 'completed', text: 'FAKE-SUMMARY' } });
    emit({ type: 'plan', plan: [{ text: 'Inspect', status: 'completed' }, { text: 'Patch', status: 'in_progress' }] });
    emit({ type: 'item', phase: 'completed', item: { id: 'patch', kind: 'edit', status: 'completed', paths: [path.join(workspace, 'src/a.js'), 'renamed.txt'],
      changes: [{ path: path.join(workspace, 'src/a.js'), change: 'modified', lines: { added: 2, removed: 1 } },
        { path: 'renamed.txt', previousPath: 'old.txt', change: 'renamed', lines: { added: 0, removed: 0 } }] } });
    emit({ type: 'item', phase: 'completed', item: { id: 'declined', kind: 'edit', status: 'cancelled', paths: ['nope.txt'],
      changes: [{ path: 'nope.txt', change: 'added', lines: { added: 9, removed: 0 } }] } });
    runtime.emit('work', { threadId: 'foreign-thread', turnId: 'x', type: 'plan', plan: [{ text: 'Foreign', status: 'pending' }] });
    runtime.emit('native-turn-completed', { threadId, turnId: 'native-turn', status: 'completed' });
    return { status: 'completed' };
  };
}

test('Codex work snapshots follow the plan, attribute items, count changes and start over on a replaced route', async t => {
  const hub = workHub();
  const f = await setup(t, { hub });
  installWork(f.runtime, f.config.codex.workspace);
  hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  await until(() => hub.work().at(-1)?.body.snapshot.files.length === 2, 4000);
  const { body } = hub.work().at(-1);
  assert.equal(body.membership_id, membershipId);
  assert.equal(body.generation, 0);
  const { snapshot } = body;
  assert.deepEqual(snapshot.plan.map(entry => [entry.text, entry.status]), [['Inspect', 'completed'], ['Patch', 'in_progress']]);
  assert.deepEqual(snapshot.steps.map(step => [step.plan_entry_id, step.items.map(item => [item.id, item.kind, item.status])]), [
    ['0', [['cmd', 'command', 'failed'], ['think', 'thought', 'completed']]],
    ['1', [['patch', 'edit', 'completed'], ['declined', 'edit', 'cancelled']]],
  ]);
  const [cmd, think] = snapshot.steps[0].items;
  assert.deepEqual([cmd.command, cmd.exit_code, cmd.duration_ms], ['echo [REDACTED]', 2, 42]);
  assert.equal(think.text, 'FAKE-SUMMARY');
  assert.deepEqual([snapshot.steps[1].items[0].added_lines, snapshot.steps[1].items[0].removed_lines], [2, 1]);
  assert.deepEqual(snapshot.files.map(file => [file.path, file.change, file.previous_path ?? null, file.added_lines, file.removed_lines]),
    [['renamed.txt', 'renamed', 'old.txt', 0, 0], ['src/a.js', 'modified', null, 2, 1]]);
  const all = JSON.stringify(hub.work());
  assert.ok(!all.includes('early-before-plan') && !all.includes('Foreign') && !all.includes('SYNTHETIC_TOKEN'));
  assert.ok(hub.work().every(post => post.body.snapshot.files.every(file => file.path !== 'nope.txt')), 'a declined change changed no file');
  // A replaced membership is a new route and native thread: a new key, revision 1, empty.
  hub.membership = ids[10];
  await f.instance.discover();
  hub.message({ event: ids[11], source: ids[12], seq: 101 });
  await until(() => hub.work().some(post => post.body.membership_id === ids[10]), 4000);
  const fresh = hub.work().find(post => post.body.membership_id === ids[10]).body;
  assert.notEqual(fresh.session_key, body.session_key);
  assert.equal(fresh.revision, 1);
  assert.deepEqual([fresh.snapshot.files, fresh.snapshot.plan, fresh.snapshot.steps], [[], [], []]);
  await eventually(async () => (await workFiles(f.store)).length === 0);
});

test('Codex work survives a receiver restart on the same thread and a Hub session reset deletes it', async t => {
  const hub = workspaceHub();
  hub.posts = [];
  hub.post = async (url, body) => { hub.posts.push({ url, body: structuredClone(body) }); return { accepted: true, revision: body.revision }; };
  const meta = hub.meta, get = hub.get;
  hub.meta = async () => { const result = await meta(); Object.assign(result.entries, { receiver_work: true, receiver_thoughts: true }); return result; };
  hub.get = async (url, query) => {
    const value = await get(url, query);
    return url.endsWith('/participation/context') ? { ...value, show_thoughts: true } : value;
  };
  hub.work = () => hub.posts.filter(post => post.url === `/api/v1/projects/${projectId}/receiver-work/sync`);
  // Like the app-server: resuming a saved thread answers with that same thread id.
  class Resuming extends Native { async open(options) { this.opened.push(options); return options.savedThreadId ?? `thread-${this.opened.length}`; } }
  const f = await workspaceSetup(t, { hub, runtime: new Resuming() });
  installWork(f.runtime, path.join(f.dir, 'work'));
  hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  await until(() => hub.work().at(-1)?.body.snapshot.files.length === 2, 4000);
  await f.instance.stop();
  const last = hub.work().at(-1).body;
  const [file, ...others] = await workFiles(f.store);
  assert.deepEqual(others, []);
  const persisted = await readFile(path.join(f.store.dir, 'work', file), 'utf8');
  assert.ok(persisted.includes('Inspect') && persisted.includes('FAKE-SUMMARY') && persisted.includes('echo [REDACTED]'));
  assert.ok(!persisted.includes('SYNTHETIC_TOKEN') && !persisted.includes('early-before-plan'));

  const sent = hub.work().length;
  const runtime = new Resuming();
  const resumed = await createConnector({ config: f.instance.config, hub, runtime, store: await Store.open(f.store.dir), log });
  t.after(() => resumed.stop());
  assert.equal(runtime.opened[0].savedThreadId, 'thread-1');
  // The restored snapshot is synced once the route is ready, before any new input.
  await until(() => hub.work().length > sent, 4000);
  const restored = hub.work()[sent].body;
  assert.equal(restored.session_key, last.session_key, 'the resumed thread keeps its key');
  assert.notEqual(restored.receiver_instance_id, last.receiver_instance_id);
  assert.ok(restored.revision > last.revision);
  assert.deepEqual([restored.snapshot.files, restored.snapshot.plan, restored.snapshot.steps], [last.snapshot.files, last.snapshot.plan, last.snapshot.steps]);
  assert.equal(runtime.prompts.length, 0);

  // A Hub-side session reset is a new generation and a new native thread: the persisted work goes.
  hub.workspace = { generation: 1, request_id: ids[10], requested_path: null, history_after_event_seq: 1, state: 'pending' };
  await resumed.discover();
  await until(() => hub.work().some(post => post.body.generation === 1), 4000);
  const reset = hub.work().find(post => post.body.generation === 1).body;
  assert.notEqual(reset.session_key, last.session_key);
  assert.equal(reset.revision, 1);
  assert.deepEqual([reset.snapshot.files, reset.snapshot.plan, reset.snapshot.steps], [[], [], []]);
  await eventually(async () => (await workFiles(f.store)).length === 0);
  await resumed.stop();
});

test('Codex background tasks, operation history, details and targets negotiate separate Hub capabilities', async t => {
  const profiles = [[false, false, false, false], [true, false, true, true], [true, true, false, true],
    [true, true, true, false], [true, true, true, true]];
  for (const [background, history, details, targets] of profiles) {
    const hub = workHub({ background, history, details, targets });
    const f = await setup(t, { hub });
    f.runtime.prompt = async threadId => {
      f.runtime.prompts.push({ threadId });
      const task = (id, value) => f.runtime.emit('background', { threadId, id, task: value });
      // Before any plan, and running across the turn end.
      task('helper-a', { kind: 'subagent', title: 'FAKE helper', detail: 'FAKE-PROMPT with SYNTHETIC_TOKEN', model: 'fake-mini' });
      task('helper-a', { kind: 'subagent', operation: { id: 'op-a', tool: 'commandExecution', at: '2026-11-20T10:00:00Z',
        summary: 'Shell command', status: 'running' },
        latestActivity: 'git status' });
      task('helper-a', { kind: 'subagent', operation: { id: 'op-a', tool: 'commandExecution', at: '2026-11-20T10:00:02Z',
        summary: 'Shell command \u00b7 Read \u00d71', status: 'completed', duration_ms: 2000, exit_code: 0,
        files: [{ path: 'src/input.txt', kind: 'read' }], output: 'PRIVATE_TEST_STDOUT' } });
      task('helper-b', { kind: 'subagent', status: 'failed', result: 'FAKE-ERROR' });
      f.runtime.emit('background', { threadId: 'foreign-thread', id: 'foreign', task: { kind: 'subagent' } });
      f.runtime.emit('native-turn-completed', { threadId, turnId: 'native-turn', status: 'completed' });
      return { status: 'completed' };
    };
    hub.message();
    await until(() => f.store.event(eventId)?.state === 'completed');
    if (background) {
      await until(() => hub.work().at(-1)?.body.snapshot.background_tasks?.length === 2, 4000);
      const tasks = hub.work().at(-1).body.snapshot.background_tasks;
      assert.deepEqual(tasks.map(task => [task.id, task.kind, task.status, task.activity_count]),
        [['helper-a', 'subagent', 'running', 1], ['helper-b', 'subagent', 'failed', null]]);
      assert.equal(tasks[0].detail, 'FAKE-PROMPT with [REDACTED]');
      assert.equal(tasks[0].latest_activity, 'git status');
      assert.deepEqual(tasks[0].operations, history ? [{ id: 'op-a', tool: 'commandExecution', at: '2026-11-20T10:00:00.000Z',
        ...(details ? { summary: 'Shell command \u00b7 Read \u00d71', status: 'completed', duration_ms: 2000, exit_code: 0 } : {}),
        ...(details && targets ? { files: [{ path: 'src/input.txt', kind: 'read' }] } : {}) }] : undefined);
      assert.ok(!JSON.stringify(hub.work()).includes('SYNTHETIC_TOKEN') && !JSON.stringify(hub.work()).includes('foreign'));
      assert.ok(!JSON.stringify(hub.work()).includes('PRIVATE_TEST_STDOUT'));
      // A later finish of the helper is sent at once, without a new turn.
      f.runtime.emit('background', { threadId: f.runtime.prompts[0].threadId, id: 'helper-a', task: { status: 'completed', result: 'FAKE-ANSWER' } });
      await until(() => hub.work().at(-1)?.body.snapshot.background_tasks[0].status === 'completed', 4000);
      assert.equal(hub.work().at(-1).body.snapshot.background_tasks[0].result, 'FAKE-ANSWER');
    } else {
      await new Promise(resolve => setTimeout(resolve, 1300));
      assert.ok(hub.work().length > 0);
      assert.ok(hub.work().every(post => !('background_tasks' in post.body.snapshot)), 'an older Hub gets the same snapshot as before');
    }
    await f.instance.stop();
  }
});

test('Codex work omits thought text without show_thoughts and sends nothing to a Hub without receiver_work', async t => {
  for (const [receiverWork, showThoughts] of [[true, false], [false, true]]) {
    const hub = workHub({ receiverWork, showThoughts });
    const f = await setup(t, { hub });
    installWork(f.runtime, f.config.codex.workspace);
    hub.message();
    await until(() => f.store.event(eventId)?.state === 'completed');
    if (receiverWork) {
      await until(() => hub.work().at(-1)?.body.snapshot.files.length === 2, 4000);
      const think = hub.work().at(-1).body.snapshot.steps[0].items.find(item => item.id === 'think');
      assert.ok(think && !('text' in think));
      assert.ok(!JSON.stringify(hub.work()).includes('FAKE-SUMMARY'));
    } else {
      await new Promise(resolve => setTimeout(resolve, 1300));
      assert.deepEqual(hub.posts, []);
    }
    await f.instance.stop();
  }
});

for (const scenario of ['progress', 'stalled', 'granted', 'denied']) {
  test(`Codex plan continuation budget: ${scenario}`, async t => {
    const hub = workHub();
    const f = await setup(t, { hub });
    f.runtime.prompt = async (thread, text) => {
      f.runtime.prompts.push({ thread, text });
      const n = f.runtime.prompts.length;
      // 'progress' completes one more of five steps on every turn; the others never move.
      const done = scenario === 'progress' ? n : 0;
      f.runtime.emit('work', { threadId: thread, type: 'plan',
        plan: Array.from({ length: 5 }, (_, index) => ({ text: `FIXED_STEP_${index}`, status: index < done ? 'completed' : 'pending' })) });
      const execution = f.instance.turnControls.active.get(f.instance.routes.get(projectId));
      if (n === 1 && scenario === 'granted') execution.permissionRequested = true;
      if (n === 1 && scenario === 'denied') { execution.permissionRequested = true; execution.permissionDenied = true; }
      return { status: 'completed' };
    };
    hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
    hub.message();
    await until(() => f.store.event(eventId)?.state === 'completed');
    await new Promise(resolve => setTimeout(resolve, 60));
    assert.equal(f.runtime.prompts.length, { progress: 4, stalled: 2, granted: 2, denied: 1 }[scenario]);
    assert.ok(f.runtime.prompts.slice(1).every(prompt => /尚未完成/.test(prompt.text) && prompt.thread === f.runtime.prompts[0].thread));
  });
}

for (const [scenario, author, newPlan, expected] of [
  ['peer', ids[9], false, 3],
  ['user', null, false, 2],
  ['user with new plan', null, true, 3],
  ['peer with new plan', ids[9], true, 3],
  ['manual stop during peer input', ids[9], false, 2],
]) test(`Codex deferred plan after queued input: ${scenario}`, async t => {
  const hub = recoveryHub(workHub({ workspace: true }));
  const runtime = new Native(), stopped = scenario === 'manual stop during peer input';
  const second = Promise.withResolvers();
  runtime.cancel = async () => { second.resolve({ status: 'interrupted' }); return 'interrupted'; };
  runtime.close = async () => second.resolve({ status: 'interrupted' });
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    if (runtime.prompts.length === 1) runtime.emit('work', { threadId: thread, type: 'plan',
      plan: [{ text: 'FIXED_STEP_A', status: 'completed' }, { text: 'FIXED_STEP_B', status: 'pending' }] });
    if (runtime.prompts.length === 2) {
      if (stopped) return second.promise;
      if (newPlan) runtime.emit('work', { threadId: thread, type: 'plan', plan: [{ text: 'NEW_STEP', status: 'pending' }] });
    }
    return { status: 'completed' };
  };
  const f = await workspaceSetup(t, { hub, runtime });
  hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
  if (!stopped) hub.outputs.set(actionIdOf(ids[7]), [{ counts_as_reply: true }]);
  hub.message();
  hub.message({ event: ids[7], source: ids[8], seq: 2, author });
  if (author === null) hub.messages.get(ids[8]).author_kind = 'user';
  const route = f.instance.routes.get(projectId);
  if (stopped) {
    await until(() => runtime.prompts.length === 2);
    assert.equal(route.planResume, true);
    const active = f.instance.turnControls.active.get(route);
    hub.stopRequest = { request_id: ids[10], membership_id: membershipId, receiver_instance_id: f.instance.instanceId,
      generation: 0, execution_id: active.executionId, action_id: active.actionId, state: 'requested' };
    await f.instance.syncTurnControls();
    assert.ok(hub.controls.some(body => body.receipt?.state === 'interrupted'));
  }
  await until(() => f.store.cursor(projectId) === 2 && !route.busy);
  assert.equal(f.store.event(eventId).state, 'completed');
  assert.equal(f.store.event(ids[7]).state, stopped ? 'unknown' : 'completed');
  assert.match(runtime.prompts[0].text, /另有 1 条发给你的较新事项已在排队/);
  assert.match(runtime.prompts[1].text, /SYNTHETIC_BODY/);
  assert.equal(runtime.prompts.length, expected);
  if (expected === 3) {
    assert.match(runtime.prompts[2].text, /尚未完成/);
    assert.equal(runtime.prompts[2].thread, runtime.prompts[0].thread);
  }
  assert.equal(route.planResume, false);
});

for (const scenario of ['user', 'user with new plan', 'peer']) test(`Codex plan after steering: ${scenario}`, async t => {
  const hub = workHub(), runtime = new Native();
  const meta = hub.meta;
  hub.meta = async () => { const result = await meta(); result.entries.turn_steering = true; return result; };
  const held = Promise.withResolvers();
  const plan = (threadId, text) => runtime.emit('work', { threadId, type: 'plan', plan: [{ text, status: 'pending' }] });
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    if (runtime.prompts.length === 1) plan(thread, 'DEFERRED_STEP');
    if (runtime.prompts.length === 2) {
      plan(thread, 'BEFORE_STEER');
      await held.promise;
    }
    return { status: 'completed' };
  };
  runtime.close = async () => held.resolve();
  runtime.steerTarget = () => runtime.prompts.length === 2 ? 'held-turn' : null;
  runtime.steer = async thread => {
    if (scenario === 'user with new plan') plan(thread, 'AFTER_STEER');
    return true;
  };
  const f = await setup(t, { hub, runtime });
  hub.message();
  hub.message({ event: ids[7], source: ids[8], seq: 2 });
  await until(() => runtime.prompts.length === 2);
  const route = f.instance.routes.get(projectId);
  assert.equal(route.planResume, true);
  hub.message({ event: ids[10], source: ids[11], seq: 3, author: scenario === 'peer' ? ids[9] : null, steering: true });
  await until(() => hub.reports.some(report => report.steered_input?.event_id === ids[10]));
  if (scenario !== 'peer') assert.equal(route.planResume, false);
  hub.messages.set(ids[12], { message_id: ids[12], parent_message_id: ids[11] });
  hub.outputs.set(actionIdOf(ids[7]), [{ counts_as_reply: true, entity_kind: 'message', entity_id: ids[12], created_at: new Date().toISOString() }]);
  held.resolve();
  await until(() => f.store.cursor(projectId) === 3 && !route.busy);
  assert.equal(runtime.prompts.length, scenario === 'user' ? 2 : 3);
  if (scenario !== 'user') assert.match(runtime.prompts[2].text, /尚未完成/);
});

test('a background helper ending after its turn wakes the idle route once under the source action', async t => {
  const hub = recoveryHub(workHub({ background: true, workspace: true }));
  const f = await workspaceSetup(t, { hub });
  f.runtime.prompt = async (thread, text) => {
    f.runtime.prompts.push({ thread, text });
    if (f.runtime.prompts.length === 1) f.runtime.emit('background', { threadId: thread, id: 'helper-thread',
      task: { kind: 'subagent', title: 'FAKE_HELPER_TITLE' } });
    // The wake-up turn answers only natively: the source's earlier reply does not count for it.
    return { status: 'completed', ...(f.runtime.prompts.length === 2 ? { finalAnswer: true } : {}) };
  };
  hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
  hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  await new Promise(resolve => setTimeout(resolve, 40));
  assert.equal(f.runtime.prompts.length, 1, 'a running helper does not wake the route');
  const thread = f.runtime.prompts[0].thread;
  f.runtime.emit('background', { threadId: thread, id: 'helper-thread', task: { kind: 'subagent', status: 'completed' } });
  await until(() => f.runtime.prompts.length >= 2);
  assert.equal(f.runtime.prompts[1].thread, thread);
  assert.match(f.runtime.prompts[1].text, /后台任务在上一轮结束后才结束/);
  assert.match(f.runtime.prompts[1].text, /FAKE_HELPER_TITLE/);
  assert.match(f.runtime.prompts[1].text, new RegExp(actionIdOf(eventId)));
  assert.equal(f.store.event(eventId).state, 'completed', 'the wake-up never touches the source event');
  await until(() => f.runtime.prompts.length === 3);
  assert.match(f.runtime.prompts[2].text, /只留在本机会话里/);
  f.runtime.emit('background', { threadId: thread, id: 'helper-thread', task: { kind: 'subagent', status: 'running', reopen: true } });
  f.runtime.emit('background', { threadId: thread, id: 'helper-thread', task: { kind: 'subagent', status: 'completed' } });
  await new Promise(resolve => setTimeout(resolve, 80));
  assert.equal(f.runtime.prompts.length, 3, 'a task wakes the route at most once');
});

for (const answeredAfterSend of [true, false]) test(`work and an answer after an early send ${answeredAfterSend ? 'get' : 'do not get'} one reminder`, async t => {
  const f = await setup(t);
  f.runtime.prompt = async (thread, text) => {
    f.runtime.prompts.push({ thread, text });
    return { status: 'completed', finalAnswer: true, ...(answeredAfterSend && f.runtime.prompts.length === 1 ? { answeredAfterSend } : {}) };
  };
  f.hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  assert.equal(f.runtime.prompts.length, answeredAfterSend ? 2 : 1);
  if (answeredAfterSend) {
    assert.match(f.runtime.prompts[1].text, /最后一次 messages_send 之后/);
    assert.equal(f.runtime.prompts[1].thread, f.runtime.prompts[0].thread);
  }
});

test('an unanswered approval card declines when Codex offers it instead of cancelling the turn', async t => {
  const f = await scopedApprovalSetup(t);
  const get = f.hub.get.bind(f.hub);
  f.hub.get = async (url, query) => url.includes('/interactions/') ? { state: 'pending', version: 1 } : get(url, query);
  const route = f.instance.routes.get(projectId), decisions = [];
  await f.instance.approval({ threadId: route.threadId, kind: 'command', decisions: ['accept', 'decline', 'cancel'],
    review: { summary: 'synthetic command', fingerprint: 'e'.repeat(64) }, respond: value => { decisions.push(value); return true; } });
  assert.deepEqual(decisions, ['decline']);
  assert.ok(f.hub.commands.some(item => item.operation === 'interactions.withdraw'));
});

test('a route that stops being current mid-turn does not leave its event in flight', async t => {
  const f = await setup(t);
  f.runtime.prompt = async (thread, text) => {
    f.runtime.prompts.push({ thread, text });
    f.instance.routes.get(projectId).closed = true;
    return { status: 'completed' };
  };
  f.hub.message();
  await until(() => f.runtime.prompts.length === 1);
  await until(() => f.store.event(eventId)?.state === 'unknown');
  assert.equal(f.store.event(eventId).reason, 'route_changed');
});

test('a route_changed input that was provably not submitted is requeued for the replacement route', async t => {
  const f = await setup(t);
  f.runtime.prompt = async (thread, text) => {
    f.runtime.prompts.push({ thread, text });
    // The route disappears after the item was claimed but before this runtime
    // acknowledges a native submission; the input must stay processable.
    f.instance.routes.get(projectId).closed = true;
    throw Object.assign(new Error('synthetic pre-submit failure'), { code: 'TEST_FAILURE', nativeInputNotSubmitted: true });
  };
  f.hub.message();
  await until(() => f.runtime.prompts.length === 1);
  await until(() => f.store.event(eventId)?.state === 'queued');
  assert.equal(f.store.event(eventId).reason, 'route_changed');
});

test('a route_changed input with ambiguous submission state stays unknown instead of replaying', async t => {
  const f = await setup(t);
  // A runtime without submission acknowledgement cannot prove the input never
  // reached the old native turn, so the safer terminal state is unknown.
  f.runtime.inputSubmissionNotifications = false;
  f.runtime.prompt = async (thread, text) => {
    f.runtime.prompts.push({ thread, text });
    f.instance.routes.get(projectId).closed = true;
    throw Object.assign(new Error('synthetic ambiguous failure'), { code: 'TEST_FAILURE' });
  };
  f.hub.message();
  await until(() => f.runtime.prompts.length === 1);
  await until(() => f.store.event(eventId)?.state === 'unknown');
  assert.equal(f.store.event(eventId).reason, 'route_changed');
});

// A receiver retry is a continuation of native history, never a replay of Inbox input.
const upstreamFailure = () => ({ status: 'failed', upstreamFailure: { code: 'responseStreamDisconnected', httpStatusCode: null } });
const recoveryPrefix = '上一轮模型服务暂时出错';

function recoveryClock(t) {
  const now = performance.now.bind(performance);
  let offset = 0;
  t.mock.method(performance, 'now', () => now() + offset);
  return ms => { offset += ms; };
}

function recoveryHub(hub = workspaceHub(), { supported = true } = {}) {
  const meta = hub.meta.bind(hub), post = hub.post?.bind(hub);
  hub.controls = [];
  hub.meta = async () => {
    const value = await meta();
    value.entries.receiver_upstream_errors = supported;
    value.entries.receiver_turn_controls = true;
    return value;
  };
  hub.post = async (url, body) => {
    if (!url.endsWith('/receiver-turn-controls/sync')) return post ? post(url, body) : { accepted: true };
    hub.controls.push(structuredClone(body));
    return { stop_request: body.receipt ? null : hub.stopRequest ?? null };
  };
  return hub;
}

function recoveryLogger() {
  const waits = [];
  return { waits, logger: { ...log, warn: (event, fields) => { if (event === 'upstream-recovery-wait') waits.push(fields); } } };
}

test('Codex upstream recovery preserves native history, action, execution and completed side effects', async t => {
  const advance = recoveryClock(t), hub = recoveryHub(), runtime = new Native();
  const { waits, logger } = recoveryLogger();
  let f, effects = 0;
  const executions = [];
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    executions.push({ ...f.instance.turnControls.active.get(f.instance.routes.get(projectId)) });
    if (runtime.prompts.length === 1) effects++;
    else {
      assert.ok(text.startsWith(recoveryPrefix));
      assert.doesNotMatch(text, /SYNTHETIC_BODY/);
      assert.match(text, /已成功执行的命令不要重复执行/);
    }
    return runtime.prompts.length < 3 ? upstreamFailure() : { status: 'completed' };
  };
  f = await workspaceSetup(t, { hub, runtime, logger });
  hub.message();
  await until(() => waits.length === 1 && f.instance.routes.get(projectId).recovering);
  assert.equal(f.store.event(eventId).state, 'in_flight');
  assert.equal(hub.reports.at(-1).activity, 'responding');
  assert.equal(hub.reports.at(-1).error?.code, 'agent_upstream_unavailable');
  assert.equal(hub.reports.at(-1).active_turn.execution_id, executions[0].executionId);
  advance(6000);
  await until(() => waits.length === 2);
  assert.equal(f.store.event(eventId).state, 'in_flight');
  advance(11000);
  await until(() => f.store.event(eventId)?.state === 'completed' && !f.instance.routes.get(projectId).executing);
  assert.equal(effects, 1);
  assert.equal(runtime.prompts.filter(item => item.text.includes('SYNTHETIC_BODY')).length, 1);
  assert.equal(new Set(runtime.prompts.map(item => item.thread)).size, 1);
  assert.equal(runtime.opened.length, 1);
  assert.equal(f.store.event(eventId).attempts, 1);
  assert.deepEqual(waits.map(item => [item.attempt, item.delayMs]), [[1, 5000], [2, 10000]]);
  assert.ok(executions.every(item => item.executionId === executions[0].executionId && item.actionId === actionIdOf(eventId)));
  assert.equal(f.instance.routes.get(projectId).error, null);
  assert.equal(f.instance.routes.get(projectId).recovering, null);
  await f.instance.report(f.instance.routes.get(projectId), { force: true });
  assert.equal(hub.reports.at(-1).error, null);
  assert.equal(hub.reports.at(-1).activity, 'idle');
});

test('Codex upstream recovery keeps agent_upstream_unavailable during persistent disconnects and clears immediately on real post-retry progress', async t => {
  const advance = recoveryClock(t), hub = recoveryHub(), runtime = new Native();
  const { waits, logger } = recoveryLogger();
  let releaseAttempt3Progress, finishAttempt3;
  const attempt3Gate = new Promise(resolve => { releaseAttempt3Progress = resolve; });
  const finishGate = new Promise(resolve => { finishAttempt3 = resolve; });
  let attempt3Started = false;
  let reportCountAfterFirstFailure = 0;
  runtime.prompt = async (thread, text, options = {}) => {
    runtime.prompts.push({ thread, text });
    const attempt = runtime.prompts.length;
    if (attempt === 1) return upstreamFailure();
    if (attempt === 2) {
      // Persistent outage: attempt 2 starts locally, receives no upstream progress, and fails again.
      options.onInputSubmitted?.();
      return upstreamFailure();
    }
    options.onInputSubmitted?.();
    attempt3Started = true;
    await attempt3Gate;
    options.onTiming?.('native-prompt-first-progress', { kind: 'reasoning', elapsedMs: 12 });
    await finishGate;
    return { status: 'completed' };
  };
  const f = await workspaceSetup(t, { hub, runtime, logger });
  hub.message();
  await until(() => waits.length === 1 && hub.reports.at(-1)?.error?.code === 'agent_upstream_unavailable');
  reportCountAfterFirstFailure = hub.reports.length - 1;
  advance(6000);
  await until(() => waits.length === 2);
  advance(11000);
  await until(() => attempt3Started);
  // Every report across persistent attempt 2 and before attempt 3's first upstream progress must keep the real error.
  const outageReports = hub.reports.slice(reportCountAfterFirstFailure);
  assert.ok(outageReports.length >= 1 && outageReports.every(report => report.activity === 'responding' && report.error?.code === 'agent_upstream_unavailable'),
    'persistent disconnect flickered away from agent_upstream_unavailable before real upstream progress');

  releaseAttempt3Progress();
  await until(() => hub.reports.at(-1)?.activity === 'responding' && hub.reports.at(-1)?.error === null);
  assert.equal(f.store.event(eventId).state, 'in_flight', 'error cleared mid-turn as soon as upstream progress resumed');

  finishAttempt3();
  await until(() => f.store.event(eventId)?.state === 'completed' && hub.reports.at(-1)?.activity === 'idle');
  assert.equal(hub.reports.at(-1).error, null);
});

test('a mid-turn retry during a reminder prompt or an aborted turn never leaks agent_upstream_unavailable to the next message', async t => {
  let call = 0;
  class ReminderRetry extends Native {
    async prompt(thread, text) {
      this.prompts.push({ thread, text });
      call++;
      if (call === 1) return { status: 'completed', finalAnswer: true };
      if (call === 2) {
        // Reminder turn after L5581 experiences a native retry and fails with TIMEOUT.
        this.emit('turn-error', { threadId: thread, willRetry: true, kind: 'network' });
        const err = new Error('timed out');
        err.code = 'TIMEOUT';
        throw err;
      }
      return { status: 'completed' };
    }
  }
  const hub = fakeHub();
  const meta = hub.meta.bind(hub);
  hub.meta = async () => { const value = await meta(); value.entries.receiver_upstream_errors = true; return value; };
  const f = await setup(t, { hub, runtime: new ReminderRetry() });
  hub.message();
  await until(() => call === 2 && !f.instance.routes.get(projectId).executing);
  assert.equal(f.instance.routes.get(projectId).upstream, null, 'processItem finally must clear route.upstream on exception');
  f.instance.routes.get(projectId).retryAt = 0;
  const secondId = '22222222-2222-4222-8222-222222222222';
  const secondMessageId = '33333333-3333-4333-8333-333333333333';
  const beforeSecond = hub.reports.length;
  hub.message({ event: secondId, source: secondMessageId, seq: 2 });
  f.instance.scheduleRoute(f.instance.routes.get(projectId), 0);
  await until(() => f.store.event(secondId)?.state === 'completed');
  const secondReports = hub.reports.slice(beforeSecond);
  assert.ok(secondReports.every(report => report.error?.code !== 'agent_upstream_unavailable'),
    'previous turn upstream error leaked into the next turn');
});

for (const [name, result] of [
  ['unclassified failed turn', { status: 'failed' }],
  ['unknown native outcome', { status: 'unknown', upstreamFailure: upstreamFailure().upstreamFailure }],
  ['interrupted native turn', { status: 'interrupted', upstreamFailure: upstreamFailure().upstreamFailure }],
]) test(`Codex upstream recovery refuses ${name}`, async t => {
  const { waits, logger } = recoveryLogger();
  const runtime = new Native();
  runtime.prompt = async (thread, text) => { runtime.prompts.push({ thread, text }); return result; };
  const f = await setup(t, { runtime, logger });
  f.hub.message();
  await until(() => f.store.event(eventId)?.state === 'unknown' && !f.instance.routes.get(projectId).executing);
  await new Promise(resolve => setTimeout(resolve, 50));
  assert.equal(runtime.prompts.length, 1);
  assert.equal(waits.length, 0);
  assert.ok(!f.instance.routes.get(projectId).recovering);
});

test('Codex upstream recovery does not treat an authentication failure as a transient model stream', async t => {
  const exitCode = process.exitCode;
  t.after(() => { process.exitCode = exitCode; });
  const { waits, logger } = recoveryLogger(), runtime = new Native();
  runtime.prompt = async (thread, text) => { runtime.prompts.push({ thread, text }); throw error('AUTH_REQUIRED'); };
  const f = await setup(t, { runtime, logger });
  f.hub.message();
  await until(() => f.instance.stopped);
  await f.instance.stop();
  assert.equal(runtime.prompts.length, 1);
  assert.equal(waits.length, 0);
  assert.ok(f.hub.reports.some(item => item.error?.code === 'auth_required'));
});

for (const stopDuring of ['backoff', 'continued native turn']) test(`Codex upstream recovery honors the failed execution stop during ${stopDuring}`, async t => {
  const advance = recoveryClock(t), hub = recoveryHub(), runtime = new Native();
  const { waits, logger } = recoveryLogger();
  const continued = Promise.withResolvers();
  let f, originalExecution, nativeCancels = 0;
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    if (runtime.prompts.length === 1) {
      originalExecution = { ...f.instance.turnControls.active.get(f.instance.routes.get(projectId)) };
      return upstreamFailure();
    }
    return continued.promise;
  };
  runtime.cancel = async () => { nativeCancels++; continued.resolve({ status: 'interrupted' }); return 'interrupted'; };
  runtime.close = async id => { runtime.closed.push(id); continued.resolve({ status: 'interrupted' }); };
  f = await workspaceSetup(t, { hub, runtime, logger });
  hub.message();
  await until(() => waits.length === 1 && f.instance.routes.get(projectId).recovering);
  if (stopDuring === 'continued native turn') {
    advance(6000);
    await until(() => runtime.prompts.length === 2);
  }
  hub.stopRequest = { request_id: ids[9], membership_id: membershipId, receiver_instance_id: f.instance.instanceId,
    generation: 0, execution_id: originalExecution.executionId, action_id: originalExecution.actionId, state: 'requested' };
  await f.instance.syncTurnControls();
  await until(() => f.store.event(eventId)?.state === 'unknown' && !f.instance.routes.get(projectId).executing);
  advance(65000);
  await new Promise(resolve => setTimeout(resolve, 230));
  assert.equal(runtime.prompts.length, stopDuring === 'backoff' ? 1 : 2);
  assert.equal(nativeCancels, stopDuring === 'backoff' ? 0 : 1);
  assert.ok(hub.controls.some(body => body.receipt?.state === 'interrupted'));
  assert.equal(runtime.opened.length, 1);
  assert.equal(runtime.closed.length, 0);
  assert.equal(f.instance.routes.get(projectId).error, null);
});

for (const invalidation of ['model', 'thread', 'route']) test(`Codex upstream recovery stops when its ${invalidation} changes without replaying the source`, async t => {
  const advance = recoveryClock(t), hub = recoveryHub(), runtime = new Native();
  const { waits, logger } = recoveryLogger();
  runtime.prompt = async (thread, text) => { runtime.prompts.push({ thread, text }); return upstreamFailure(); };
  const f = await workspaceSetup(t, { hub, runtime, logger });
  hub.message();
  await until(() => waits.length === 1 && f.instance.routes.get(projectId).recovering);
  const route = f.instance.routes.get(projectId);
  if (invalidation === 'model') t.mock.method(f.instance.modelSettings, 'runningSignature', () => 'changed-running-model');
  if (invalidation === 'thread') route.threadId = 'replacement-thread';
  if (invalidation === 'route') route.closed = true;
  advance(6000);
  await until(() => f.store.event(eventId)?.state === 'unknown' && !route.executing);
  assert.equal(runtime.prompts.length, 1);
  assert.equal(runtime.opened.length, 1);
  assert.equal(f.store.event(eventId).attempts, 1);
  assert.ok(!route.recovering);
});

test('Codex upstream recovery closes the previous operation before continuing native history', async t => {
  const advance = recoveryClock(t), { waits, logger } = recoveryLogger();
  const f = await operationFixture(t, { steps: 1, logger });
  const original = f.runtime.prompt.bind(f.runtime);
  f.runtime.prompt = async (thread, text) => {
    if (!f.runtime.prompts.length) { await original(thread, text); return upstreamFailure(); }
    assert.ok(text.startsWith(recoveryPrefix));
    assert.equal(f.instance.routes.get(projectId).operation, null);
    assert.ok(f.hub.commands.some(command => command.operation === 'interactions.approval_finish' && command.payload.state === 'failed'));
    f.runtime.prompts.push({ thread, text });
    return { status: 'completed' };
  };
  f.hub.message();
  await until(() => waits.length === 1 && f.instance.routes.get(projectId).recovering);
  advance(6000);
  await until(() => f.store.event(eventId)?.state === 'completed' && !f.instance.routes.get(projectId).executing);
  assert.equal(f.responses.length, 1, 'the previously approved command executes only once');
  assert.equal(f.runtime.prompts.length, 2);
  assert.equal(f.hub.commands.filter(command => command.operation === 'interactions.create').length, 1);
  assert.equal(f.hub.commands.filter(command => command.operation === 'interactions.approval_use').length, 1);
});

for (const kind of ['plan', 'background']) test(`Codex upstream recovery of a ${kind} follow-up never replays the original source`, async t => {
  const advance = recoveryClock(t), hub = recoveryHub(workHub({ background: kind === 'background' }));
  const { waits, logger } = recoveryLogger(), runtime = new Native();
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    const n = runtime.prompts.length;
    if (n === 1) {
      if (kind === 'plan') runtime.emit('work', { threadId: thread, type: 'plan', plan: [{ text: 'SYNTHETIC_STEP', status: 'in_progress' }] });
      else runtime.emit('background', { threadId: thread, id: 'synthetic-helper', task: { kind: 'subagent', title: 'SYNTHETIC_HELPER' } });
    }
    if (n === 2) return upstreamFailure();
    if (n === 3 && kind === 'plan') runtime.emit('work', { threadId: thread, type: 'plan', plan: [{ text: 'SYNTHETIC_STEP', status: 'completed' }] });
    return { status: 'completed' };
  };
  const f = await setup(t, { hub, runtime, logger });
  hub.outputs.set(actionIdOf(eventId), [{ counts_as_reply: true }]);
  hub.message();
  if (kind === 'background') {
    await until(() => f.store.event(eventId)?.state === 'completed' && !f.instance.routes.get(projectId).executing);
    runtime.emit('background', { threadId: runtime.prompts[0].thread, id: 'synthetic-helper', task: { kind: 'subagent', status: 'completed' } });
  }
  await until(() => waits.length === 1);
  advance(6000);
  await until(() => runtime.prompts.length === 3 && !f.instance.routes.get(projectId).executing);
  assert.ok(runtime.prompts[2].text.startsWith(recoveryPrefix));
  assert.equal(runtime.prompts.filter(item => item.text.includes('SYNTHETIC_BODY')).length, 1);
  assert.equal(new Set(runtime.prompts.map(item => item.thread)).size, 1);
  assert.equal(f.store.event(eventId).attempts, 1);
  assert.equal(f.store.event(eventId).state, 'completed');
  assert.equal(f.instance.routes.get(projectId).error, null);
});

test('Codex upstream recovery does not prevent another route from completing its input', async t => {
  const advance = recoveryClock(t), hub = recoveryHub(fakeHub()), runtime = new Native();
  const otherProject = ids[10], otherEvent = ids[11], otherMessage = ids[12], otherMembership = ids[13];
  const otherEvents = [], get = hub.get.bind(hub), { waits, logger } = recoveryLogger();
  hub.get = async (url, query) => {
    if (url === '/api/v1/projects') return { projects: [projectId, otherProject].map(project_id => ({ project_id, name: 'SYNTHETIC', conversation_kind: 'direct' })) };
    if (url.startsWith(`/api/v1/projects/${otherProject}/`)) {
      if (url.endsWith('/members')) return { members: [{ membership_id: otherMembership }] };
      if (url.endsWith('/participation/context')) return { project: { project_id: otherProject, conversation_kind: 'direct' },
        membership_id: otherMembership, agent_id: agentId, connector_id: connectorId, context_version: '1', permissions: ['messages.send'] };
      if (url.endsWith('/inbox')) return { items: otherEvents.filter(item => item.event_seq > (query.after ?? 0)) };
    }
    return get(url, query);
  };
  runtime.prompt = async (thread, text) => {
    runtime.prompts.push({ thread, text });
    return text.includes('SYNTHETIC_OTHER_BODY') || text.startsWith(recoveryPrefix) ? { status: 'completed' } : upstreamFailure();
  };
  const f = await setup(t, { hub, runtime, logger });
  hub.message();
  await until(() => waits.length === 1);
  hub.messages.set(otherMessage, { message_id: otherMessage, author_agent_id: ids[9], body: 'SYNTHETIC_OTHER_BODY', kind: 'text' });
  otherEvents.push({ event_id: otherEvent, event_seq: 1, event_type: 'message.created', payload: JSON.stringify({ message_id: otherMessage }) });
  await until(() => f.store.event(otherEvent)?.state === 'completed');
  assert.equal(f.store.event(eventId).state, 'in_flight');
  assert.equal(runtime.prompts.length, 2);
  advance(6000);
  await until(() => f.store.event(eventId)?.state === 'completed');
  assert.equal(runtime.prompts.length, 3);
});

for (const gate of [true, false]) {
  test(`message pictures reach an image-capable runtime only behind the Hub gate (gate ${gate})`, async t => {
    const hub = fakeHub();
    const meta = hub.meta.bind(hub);
    hub.meta = async () => { const result = await meta(); result.entries.receiver_message_attachments = gate; return result; };
    const downloads = [];
    const realPng = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
    hub.getBytes = async url => {
      downloads.push(url);
      if (url.endsWith(ids[13])) throw Object.assign(new Error('synthetic failure'), { status: 500, code: 'HTTP_ERROR' });
      return { bytes: realPng, mediaType: 'image/png' };
    };
    const runtime = new Native();
    runtime.acceptsImages = true;
    runtime.prompt = async (thread, text, options = {}) => { runtime.prompts.push({ thread, text, images: options.images }); return { status: 'completed' }; };
    await setup(t, { hub, runtime });
    hub.message();
    hub.messages.get(messageId).attachments = [
      { attachment_id: ids[12], kind: 'image', media_type: 'image/png', byte_size: 8, name: 'shot.png' },
      { attachment_id: ids[13], kind: 'image', media_type: 'image/png', byte_size: 8, name: 'broken.png' },
      { attachment_id: ids[14], kind: 'file', media_type: 'text/plain', byte_size: 8, name: 'notes.txt' },
    ];
    await until(() => runtime.prompts.length === 1);
    const [prompt] = runtime.prompts;
    if (!gate) {
      assert.equal(prompt.images, undefined);
      assert.equal(downloads.length, 0, 'an old Hub is never asked for attachment bytes');
      return;
    }
    assert.deepEqual(downloads, [`/api/v1/projects/${projectId}/messages/${messageId}/attachments/${ids[12]}`,
      `/api/v1/projects/${projectId}/messages/${messageId}/attachments/${ids[13]}`], 'only images are downloaded');
    assert.equal(prompt.images.length, 1);
    assert.equal(prompt.images[0].mediaType, 'image/png');
    assert.match(prompt.text, /附件传入状态/);
    assert.match(prompt.text, /shot\.png：已作为图片传入/);
    assert.match(prompt.text, /broken\.png：仅元数据（下载失败）/);
    assert.match(prompt.text, /notes\.txt：仅元数据（普通文件/);
  });
}

function usageLedgerEntries(hub) {
  return hub.usagePosts.filter(post => post.entries.length).flatMap(post => post.entries);
}

function gateUsageLedger(hub) {
  const meta = hub.meta.bind(hub);
  hub.meta = async () => {
    const result = await meta();
    result.entries.receiver_usage_ledger = true;
    return result;
  };
}

class LedgerNative extends Native {
  constructor({ model = 'gpt-5-codex', provider = 'openai', totals = null } = {}) {
    super();
    this.model = model;
    this.provider = provider;
    this.totals = totals;
    this.lastThreadId = null;
    this.lastTurnId = null;
  }
  getMetadata() {
    return this.model === null
      ? { model: null, modelProvider: null, reasoningEffort: null }
      : { model: this.model, modelProvider: this.provider, reasoningEffort: 'high' };
  }
  async prompt(threadId, text) {
    this.prompts.push({ thread: threadId, text });
    const turn = this.prompts.length;
    const turnId = `ledger-turn-${turn}`;
    this.lastThreadId = threadId;
    this.lastTurnId = turnId;
    const total = this.totals?.(turn) ?? {
      inputTokens: 1000 * turn, outputTokens: 20 * turn, cachedInputTokens: 900 * turn,
      reasoningOutputTokens: 5 * turn, cacheWriteInputTokens: 7 * turn,
    };
    this.emit('native-turn-started', { threadId, turnId });
    this.emit('usage', { threadId, turnId, tokenUsage: { total } });
    this.emit('native-turn-completed', { threadId, turnId, status: 'completed' });
    return { status: 'completed' };
  }
}

test('one completed Codex turn writes exactly one usage ledger entry with its actual model and counters', async t => {
  const hub = fakeHub();
  gateUsageLedger(hub);
  const f = await setup(t, { hub, runtime: new LedgerNative() });
  const sentAt = Date.now();
  hub.message();
  await until(() => usageLedgerEntries(hub).length === 1
    && f.store.event(eventId)?.state === 'completed');
  const [entry] = usageLedgerEntries(hub);
  assert.equal(entry.entry_id, createHash('sha256').update(`${entry.session_key}:${entry.turn_key}`).digest('hex'));
  assert.match(entry.session_key, /^[a-f0-9]{64}$/);
  assert.match(entry.turn_key, /^[a-f0-9]{64}$/);
  assert.equal(entry.project_id, projectId);
  assert.equal(entry.membership_id, membershipId);
  assert.equal(entry.branch_id, null);
  assert.equal(entry.source_event_id, eventId);
  assert.deepEqual(entry.model, { provider: 'openai', model_id: 'gpt-5-codex' });
  assert.deepEqual(entry.usage, {
    coverage: 'self',
    input_tokens: { value: 1000, quality: 'reported', source: 'codex.thread_token_usage.total_delta' },
    output_tokens: { value: 20, quality: 'reported', source: 'codex.thread_token_usage.total_delta' },
    cached_input_tokens: { value: 900, quality: 'reported', source: 'codex.thread_token_usage.total_delta' },
    reasoning_output_tokens: { value: 5, quality: 'reported', source: 'codex.thread_token_usage.total_delta' },
    cache_write_input_tokens: { value: 7, quality: 'reported', source: 'codex.thread_token_usage.total_delta' },
  });
  assert.ok(entry.occurred_at, JSON.stringify(entry));
  assert.ok(Date.parse(entry.occurred_at) >= sentAt && Date.parse(entry.occurred_at) <= Date.parse(entry.observed_at),
    JSON.stringify({ sentAt, occurred_at: entry.occurred_at, observed_at: entry.observed_at }));
  assert.equal(entry.cost, null);
  // Wait on the live ledger, then reopen only after its writer has stopped.
  // Repeatedly opening the disk file races atomic rename on Windows.
  await eventually(async () => await f.instance.usageLedger.count({ hubInstanceId: ids[15], connectorId }) === 0);
  await f.instance.stop();
  assert.equal(await (await UsageLedger.open(f.store.dir)).count({ hubInstanceId: ids[15], connectorId }), 0);
  const file = await readFile(path.join(f.store.dir, 'usage-ledger.json'), 'utf8');
  assert.ok(!file.includes('ledger-turn') && !file.includes('synthetic-thread') && !file.includes(eventId));
});

test('a completed Codex turn with no native model is still queued with model null', async t => {
  const hub = fakeHub();
  gateUsageLedger(hub);
  const f = await setup(t, { hub, runtime: new LedgerNative({ model: null }) });
  hub.message();
  await until(() => usageLedgerEntries(hub).length === 1
    && f.store.event(eventId)?.state === 'completed');
  const [entry] = usageLedgerEntries(hub);
  assert.equal(entry.model, null);
  assert.equal(entry.usage.input_tokens.value, 1000);
  assert.equal(entry.usage.output_tokens.value, 20);
  assert.equal(entry.cost, null);
});

test('each completed Codex turn is a per-turn delta, not the cumulative thread total', async t => {
  const hub = fakeHub();
  gateUsageLedger(hub);
  const runtime = new LedgerNative({ totals: turn => turn === 1
    ? { inputTokens: 1000, outputTokens: 20, cachedInputTokens: 900, reasoningOutputTokens: 5, cacheWriteInputTokens: 7 }
    : { inputTokens: 1300, outputTokens: 50, cachedInputTokens: 1150, reasoningOutputTokens: 10, cacheWriteInputTokens: 9 } });
  const f = await setup(t, { hub, runtime });
  hub.message();
  await until(() => usageLedgerEntries(hub).length === 1
    && f.store.event(eventId)?.state === 'completed');
  hub.message({ event: ids[8], source: ids[10], seq: 2 });
  await until(() => usageLedgerEntries(hub).length === 2
    && f.store.event(ids[8])?.state === 'completed');
  const [first, second] = usageLedgerEntries(hub);
  assert.equal(first.session_key, second.session_key);
  assert.notEqual(first.turn_key, second.turn_key);
  assert.notEqual(first.entry_id, second.entry_id);
  assert.deepEqual([first.usage.input_tokens.value, second.usage.input_tokens.value], [1000, 300]);
  assert.deepEqual([first.usage.output_tokens.value, second.usage.output_tokens.value], [20, 30]);
  assert.deepEqual([first.usage.cached_input_tokens.value, second.usage.cached_input_tokens.value], [900, 250]);
  assert.deepEqual([first.usage.reasoning_output_tokens.value, second.usage.reasoning_output_tokens.value], [5, 5]);
  assert.deepEqual([first.usage.cache_write_input_tokens.value, second.usage.cache_write_input_tokens.value], [7, 2]);
});

test('without receiver_usage_ledger Codex sends no usage sync and writes no ledger', async t => {
  const hub = fakeHub();
  const f = await setup(t, { hub, runtime: new LedgerNative() });
  hub.message();
  await until(() => f.store.event(eventId)?.state === 'completed');
  await new Promise(resolve => setTimeout(resolve, 300));
  assert.equal(hub.usagePosts.length, 0);
  assert.equal(await readFile(path.join(f.store.dir, 'usage-ledger.json'), 'utf8').catch(() => null), null);
});

test('a pending Codex ledger entry survives restart and a replayed completion is never duplicated', async t => {
  const hub = fakeHub();
  gateUsageLedger(hub);
  hub.usageFailure = true;
  const f = await setup(t, { hub, runtime: new LedgerNative() });
  try {
    hub.message();
    const pendingFor = instance => instance.usageLedger.pending({ hubInstanceId: ids[15], connectorId });
    await eventually(async () => (await pendingFor(f.instance)).length === 1
      && hub.usagePosts.some(post => post.entries.length)
      && f.store.event(eventId)?.state === 'completed');
    const [pending] = await pendingFor(f.instance);
    assert.ok(hub.usagePosts.some(post => post.entries[0]?.entry_id === pending.entry_id));
    await f.instance.stop();
    assert.deepEqual((await (await UsageLedger.open(f.store.dir)).pending({ hubInstanceId: ids[15], connectorId })).map(entry => entry.entry_id), [pending.entry_id]);

    hub.usageFailure = false;
    const acceptedBefore = hub.usageAccepted.length;
    const restartedRuntime = new LedgerNative();
    const restarted = await createConnector({ config: f.config, hub, runtime: restartedRuntime,
      store: await Store.open(f.store.dir), log });
    try {
      await eventually(async () => (await pendingFor(restarted)).length === 0);
      assert.deepEqual(hub.usageAccepted.slice(acceptedBefore), [pending.entry_id]);
      assert.equal(restartedRuntime.prompts.length, 0, 'restart must not replay the completed native turn');

      restartedRuntime.lastThreadId = f.runtime.lastThreadId;
      restartedRuntime.lastTurnId = f.runtime.lastTurnId;
      restartedRuntime.emit('native-turn-completed', { threadId: f.runtime.lastThreadId,
        turnId: f.runtime.lastTurnId, status: 'completed' });
      await new Promise(resolve => setTimeout(resolve, 150));
      assert.deepEqual(hub.usageAccepted.slice(acceptedBefore), [pending.entry_id],
        'an acknowledged turn is a tombstone, never replayed');
      await restarted.stop();
      assert.equal(await (await UsageLedger.open(f.store.dir)).count({ hubInstanceId: ids[15], connectorId }), 0);
    } finally { await restarted.stop(); }
  } finally { await f.instance.stop(); }
});

test('connector negotiates and emits cross-end display metadata only when Hub declares receiver_display_metadata', async t => {
  const { HubClient } = await import('../../common/hub/http.mjs');
  const seenHeaders = [];
  const originalFetch = globalThis.fetch;
  globalThis.fetch = async (_url, init) => {
    seenHeaders.push(init.headers);
    return new Response(JSON.stringify({ contract_version: '1.0', entries: { receiver_display_metadata: true } }), {
      status: 200, headers: { 'Content-Type': 'application/json' },
    });
  };
  try {
    const client = new HubClient({ baseUrl: 'http://127.0.0.1:1', token: 'hhr_test' });
    await client.meta();
    assert.equal(seenHeaders[0]['X-HarnessHub-Receiver-Display-Metadata'], '1');
  } finally {
    globalThis.fetch = originalFetch;
  }

  const legacy = await scopedApprovalSetup(t, 'native-session');
  const legacyRoute = legacy.instance.routes.get(projectId);
  await legacy.instance.approval({
    threadId: legacyRoute.threadId, kind: 'command',
    decisions: ['accept', 'acceptForSession', 'decline', 'cancel'],
    review: { summary: 'synthetic command', fingerprint: 'a'.repeat(64) },
    respond: () => true,
  });
  const legacyCard = legacy.hub.commands.find(item => item.operation === 'interactions.create');
  assert.equal('title_harness' in legacyCard.payload.action, false);
  assert.equal('approval_body' in legacyCard.payload.action, false);
  assert.equal('description_key' in legacyCard.payload.approval_options[0], false);

  const hub = workspaceHub();
  const baseMeta = hub.meta.bind(hub);
  hub.meta = async () => {
    const result = await baseMeta();
    result.entries.interaction_approval_scopes = true;
    result.entries.receiver_display_metadata = true;
    result.entries.receiver_work = true;
    result.entries.receiver_background_tasks = true;
    return result;
  };
  hub.workspace = { generation: 2, request_id: ids[11], requested_path: null, history_after_event_seq: 0, state: 'pending' };
  const f = await workspaceSetup(t, { hub });
  const command = f.hub.command.bind(f.hub), get = f.hub.get.bind(f.hub);
  f.hub.command = async (...args) => {
    const result = await command(...args);
    return args[1] === 'interactions.create' ? { data: { interaction_id: cardId } } : result;
  };
  f.hub.get = async (url, query) => url.includes('/interactions/')
    ? { state: 'answered', response: { decision: 'approve', approval_option_id: 'native-session' } } : get(url, query);

  const route = f.instance.routes.get(projectId);
  await f.instance.approval({
    threadId: route.threadId, kind: 'command',
    decisions: ['accept', 'acceptForSession', 'decline', 'cancel'],
    review: { summary: 'npm test', fingerprint: 'a'.repeat(64) },
    respond: () => true,
  });
  const genericCard = f.hub.commands.findLast(item => item.operation === 'interactions.create');
  assert.equal(genericCard.payload.action.title_harness, 'Codex');
  assert.deepEqual(genericCard.payload.action.approval_body, {
    missing_description: true, approval_mode: 'native_session', harness_name: 'Codex',
  });
  assert.equal(genericCard.payload.approval_options[0].description_key, 'native_session_generic');
  assert.equal(genericCard.payload.approval_options[0].description_detail, 'Codex');

  await f.instance.approval({
    threadId: route.threadId, kind: 'command',
    decisions: ['accept', 'acceptForSession', 'decline', 'cancel'],
    review: {
      summary: 'git status', description: 'Check repo',
      sessionScope: 'Bash(git status)', sessionScopeCommand: 'git status', fingerprint: 'b'.repeat(64),
    },
    respond: () => true,
  });
  const exactCard = f.hub.commands.findLast(item => item.operation === 'interactions.create');
  assert.deepEqual(exactCard.payload.action.approval_body, {
    approval_mode: 'native_session', harness_name: 'Codex',
  });
  assert.equal(exactCard.payload.approval_options[0].description_key, 'claude_exact_bash');
  assert.equal(exactCard.payload.approval_options[0].description_detail, 'git status');

  f.instance.applyApprovalState(route, { helperThreadId: 'helper-meta', status: 'pending', reason: 'awaiting_user' });
  const task = route.work.snapshot().background_tasks.find(item => item.id === 'helper-meta');
  assert.equal(task.title_key, 'background_subagent');
  assert.equal(task.latest_activity_key, 'awaiting_user');
});

test('switching receivers in the same workspace isolates C2 and cleanly resets C1 on switch-back', async t => {
  const otherConnector = ids[13];
  const hub = workspaceHub();
  let contextVersion = '1';
  const baseGet = hub.get.bind(hub);
  hub.get = async (url, query) => {
    const result = await baseGet(url, query);
    if (url.endsWith('/participation/context')) result.context_version = contextVersion;
    return result;
  };
  const f = await workspaceSetup(t, { hub });
  const workDir = path.join(f.dir, 'work');
  // Advance C1 to generation 1 with a remembered native session and local approval flag.
  hub.workspace = { generation: 1, request_id: ids[10], requested_path: null, history_after_event_seq: 0, state: 'pending', applied: null };
  await f.instance.discover();
  assert.equal(hub.reports.at(-1).workspace.state, 'ready');
  await f.store.setBinding(projectId, { ...f.store.binding(projectId), sessionApproval: true });

  // Hub switches membership to C2 on the same directory; C1 drops its route and C2 uses independent Receiver state.
  hub.visible = false;
  await f.instance.discover();
  assert.equal(f.store.wasRebound(projectId), true);
  const second = await Store.open(path.join(f.dir, 'state-c2'));
  await second.setBinding(projectId, { membershipId, agentId, connectorId: otherConnector,
    sessionId: 'c2-native-1', workspaceGeneration: 1, workspaceReceipt: { state: 'ready', actual_path: workDir } });

  // Switch back to C1 with a fresh Hub session generation (0 < C1's prior generation 1).
  hub.visible = true;
  contextVersion = '2';
  hub.workspace = { generation: 0, request_id: ids[11], requested_path: null, history_after_event_seq: 0, state: 'pending', applied: null };
  await f.instance.discover();
  assert.equal(hub.reports.at(-1).workspace.state, 'ready');
  assert.equal(hub.reports.at(-1).workspace.error_code ?? null, null);
  assert.equal(f.runtime.opened.at(-1).savedThreadId, null);
  assert.equal(f.store.wasRebound(projectId), false);
  assert.equal(f.store.binding(projectId).workspaceGeneration, 0);
  assert.equal((await Store.open(second.dir)).binding(projectId).sessionId, 'c2-native-1');
  await assert.rejects(lstat(path.join(workDir, '.harness')), { code: 'ENOENT' });

  // Even without dropRoute (offline C1 -> C2 -> C1), an advancing Hub context_version with reset generation avoids conflict.
  hub.workspace = { generation: 2, request_id: ids[12], requested_path: null, history_after_event_seq: 0, state: 'pending', applied: null };
  contextVersion = 'proj:3;evt:0;br:0';
  await f.instance.discover();
  assert.equal(hub.reports.at(-1).workspace.generation, 2);
  contextVersion = 'proj:4;evt:0;br:0';
  hub.workspace = { generation: 0, request_id: ids[14], requested_path: null, history_after_event_seq: 0, state: 'pending', applied: null };
  await f.instance.discover();
  assert.equal(hub.reports.at(-1).workspace.state, 'ready');
  assert.equal(hub.reports.at(-1).workspace.generation, 0);
  assert.equal(f.runtime.opened.at(-1).savedThreadId, null);
});
