// Explicit opt-in real DSH probe. All MCP/model/home data are local synthetic fixtures.
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, writeFile, rm, readFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { DshExtensions, supportsDshExtensions } from '../src/acp/extensions.mjs';
import { AcpProcess } from '../src/acp/process.mjs';
import { loadExtensionDefinitions, extensionCatalog } from '../../common/extensions.mjs';
import { dshInstallationVersion, KNOWN_DSH_VERSIONS } from '../src/command-review.mjs';
import { createConnector } from '../src/connector.mjs';
import { LOCAL_SERVER_NAME } from '../../common/local-attachments.mjs';

const executable = process.argv[2];
assert.ok(executable && path.isAbsolute(executable));
const version = await dshInstallationVersion(executable);
assert.ok(supportsDshExtensions(version), 'installation must be eligible for controlled extensions');
if (process.argv.includes('--probe-unlisted-release')) KNOWN_DSH_VERSIONS.delete(version);
const expectCompatibilityProbe = !KNOWN_DSH_VERSIONS.has(version);
const root = await mkdtemp(path.join(tmpdir(), 'hh-dsh-extensions-'));
const home = path.join(root, 'home'), cwd = path.join(root, 'workspace');
const processes = [];
let connector;
const captured = [];
// The connector's own reminder after a turn that ended without a public reply (the synthetic model never
// posts to the Hub) is a receiver feature, not a native turn: count directed turns separately.
const REMINDER = '你刚才这一轮的最终回答只留在本机会话里';
const lastUserText = body => {
  const last = [...(body.messages ?? [])].reverse().find(message => message.role === 'user');
  return typeof last?.content === 'string' ? last.content : (last?.content ?? []).map(part => part.text ?? '').join('');
};
const directed = () => captured.filter(body => !lastUserText(body).startsWith(REMINDER));
const server = createServer(async (request, response) => {
  let body = ''; for await (const chunk of request) body += chunk;
  if (request.url.startsWith('/mcp')) {
    if (request.method !== 'POST') { response.writeHead(405).end(); return; }
    const frame = JSON.parse(body);
    if (!('id' in frame)) { response.writeHead(202).end(); return; }
    const result = frame.method === 'initialize'
      ? { protocolVersion: frame.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'synthetic', version: '1' } }
      : { tools: [{ name: 'fixture_tool', description: 'Synthetic fixture.', inputSchema: { type: 'object', properties: {} } }] };
    response.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify({ jsonrpc: '2.0', id: frame.id, result }));
  } else if (request.url === '/v1/messages' || request.url === '/messages') {
    captured.push(JSON.parse(body));
    response.writeHead(200, { 'content-type': 'text/event-stream' });
    const send = (event, data) => response.write(`event: ${event}\ndata: ${JSON.stringify(data)}\n\n`);
    send('message_start', { type: 'message_start', message: { id: 'msg_fixture', type: 'message', role: 'assistant', content: [],
      model: 'deepseek-v4-flash', stop_reason: null, stop_sequence: null, usage: { input_tokens: 1, output_tokens: 0 } } });
    send('content_block_start', { type: 'content_block_start', index: 0, content_block: { type: 'text', text: '' } });
    send('content_block_delta', { type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text: 'Synthetic fixture complete.' } });
    send('content_block_stop', { type: 'content_block_stop', index: 0 });
    send('message_delta', { type: 'message_delta', delta: { stop_reason: 'end_turn', stop_sequence: null }, usage: { output_tokens: 1 } });
    send('message_stop', { type: 'message_stop' }); response.end();
  } else response.writeHead(404).end();
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const url = `http://127.0.0.1:${server.address().port}`;
try {
  await mkdir(home); await mkdir(cwd);
  const fixture = async (location, name) => {
    await mkdir(path.dirname(location), { recursive: true });
    await writeFile(location, `---\nname: ${name}\ndescription: Synthetic probe fixture.\n---\nSynthetic instructions.\n`);
  };
  const first = path.join(root, 'skills', 'a', 'SKILL.md'), second = path.join(root, 'skills', 'b', 'SKILL.md');
  await fixture(first, 'fixture-a'); await fixture(second, 'fixture-b');
  await fixture(path.join(cwd, '.dsh', 'skills', 'ambient', 'SKILL.md'), 'fixture-ambient');
  await fixture(path.join(home, 'skills', 'user', 'SKILL.md'), 'fixture-user');
  const definitions = await loadExtensionDefinitions([
    { extension_id: 'fixture-a', kind: 'skill', display_name: 'A', skill: { path: first } },
    { extension_id: 'fixture-b', kind: 'skill', display_name: 'B', skill: { path: second } },
    { extension_id: 'fixture-mcp', kind: 'mcp', display_name: 'MCP', mcp: { transport: 'http', url: `${url}/mcp/selected` } },
  ]);
  const control = new DshExtensions(definitions), catalog = extensionCatalog(definitions, true);
  const config = { executable, home, workspace: cwd, profile: 'acp', apiKeyEnv: 'DEEPSEEK_API_KEY', apiKey: 'SYNTHETIC',
    extraEnv: { DEEPSEEK_BASE_URL: url }, guard: 'tagged', guardTags: ['[llm-deepseek-account]'] };
  const open = async (route, ids, saved = null) => {
    const intent = { catalog_version: catalog.version, extension_ids: ids,
      definition_versions: Object.fromEntries(catalog.entries.filter(entry => ids.includes(entry.extension_id)).map(entry => [entry.extension_id, entry.definition_version])) };
    const state = await control.prepare({ intent, stateDir: path.join(root, 'state'), route, config, version, cwd });
    const process = new AcpProcess({ ...config, home: state.home, profile: state.profile, extensionInventory: true });
    processes.push(process); await process.start();
    await process.initialize({ clientName: 'synthetic-probe', clientVersion: '1' });
    const params = { cwd, mcpServers: [{ type: 'http', name: 'HarnessHub', url: `${url}/mcp/hub`, headers: [] }, ...state.servers] };
    const answer = await process.peer.request(saved ? 'session/resume' : 'session/new', { ...params, ...(saved ? { sessionId: saved } : {}) }, 30000);
    const sessionId = saved ?? answer.sessionId;
    const receipt = await control.verify(process, sessionId, state, intent);
    assert.equal(receipt.state, 'applied');
    return { process, state, sessionId, intent };
  };
  const a = await open('route-a', ['fixture-a', 'fixture-mcp']);
  // Confirm the two upstream rejection conditions that older connector mocks missed.
  await assert.rejects(a.process.peer.request('session/resume', { cwd, mcpServers: [], sessionId: a.sessionId }, 30000), { code: -32602 });
  await assert.rejects(open('route-wrong-home', ['fixture-a', 'fixture-mcp'], a.sessionId), { code: -32602 });
  const b = await open('route-b', ['fixture-b']);
  const empty = await open('route-empty', []);
  assert.deepEqual((await a.process.inventory(a.sessionId)).skills.map(skill => skill.name), ['fixture-a']);
  assert.deepEqual((await b.process.inventory(b.sessionId)).skills.map(skill => skill.name), ['fixture-b']);
  await control.verify(a.process, a.sessionId, a.state, a.intent);
  await control.verify(empty.process, empty.sessionId, empty.state, empty.intent);
  for (const item of [a, b, empty, a]) {
    await control.verify(item.process, item.sessionId, item.state, item.intent);
    const result = await item.process.peer.request('session/prompt', { sessionId: item.sessionId,
      prompt: [{ type: 'text', text: 'Synthetic extension probe.' }] }, 30000);
    assert.equal(result.stopReason, 'end_turn');
  }
  const requestHas = (index, value) => JSON.stringify(captured[index]).includes(value);
  assert.equal(requestHas(0, 'fixture-a'), true); assert.equal(requestHas(0, 'fixture-b'), false);
  assert.equal(requestHas(1, 'fixture-b'), true); assert.equal(requestHas(1, 'fixture-a'), false);
  assert.equal(requestHas(2, 'fixture-a') || requestHas(2, 'fixture-b') || requestHas(2, 'fixture-ambient'), false);
  assert.equal(requestHas(3, 'fixture-a'), true);
  await a.process.peer.request('session/close', { sessionId: a.sessionId }, 15000);
  await a.process.stop();
  const resumed = await open('route-a', ['fixture-a', 'fixture-mcp'], a.sessionId);
  assert.equal(resumed.sessionId, a.sessionId);
  await writeFile(first, 'changed synthetic fixture');
  await assert.rejects(control.verify(resumed.process, resumed.sessionId, resumed.state, resumed.intent), { code: 'EXTENSIONS_CATALOG_CHANGED' });
  assert.equal(captured.length, 4);
  // Exercise the real product Connector, including routing, durable intent and receipts.
  const id = value => `00000000-0000-4000-8000-${String(value).padStart(12, '0')}`;
  const projectIds = [id(1), id(2), id(3)], connectorId = id(10), membershipId = id(11), agentId = id(12);
  // Restore the original fixture after the deliberate invalidation test.
  await fixture(first, 'fixture-a');
  const currentDefinitions = await loadExtensionDefinitions(definitions);
  const productCatalog = extensionCatalog(currentDefinitions, true);
  const choose = ids => ({ catalog_version: productCatalog.version, extension_ids: ids,
    definition_versions: Object.fromEntries(productCatalog.entries.filter(entry => ids.includes(entry.extension_id)).map(entry => [entry.extension_id, entry.definition_version])) });
  const desired = [choose(['fixture-a', 'fixture-mcp']), choose(['fixture-b']), null];
  const workspaces = projectIds.map((_, index) => ({ generation: 0, request_id: null, requested_path: null,
    history_after_event_seq: 0, state: 'pending', branch_id: id(100 + index), session_mode: null,
    ...(desired[index] ? { extensions: desired[index] } : {}) }));
  const workspaceListeners = new Set();
  let workspaceRevision = 0, workspaceReads = 0;
  const events = [], reports = [], logCodes = [];
  let killAtInputBoundary = false;
  const killManagedChild = async (selectedId = null) => {
    const children = (await readFile(`/proc/${process.pid}/task/${process.pid}/children`, 'utf8')).trim().split(/\s+/).filter(Boolean);
    for (const child of children) {
      const environment = await readFile(`/proc/${child}/environ`, 'utf8').catch(() => '');
      const nativeHome = environment.split('\0').find(entry => entry.startsWith('DSH_HOME='))?.slice('DSH_HOME='.length);
      if (!nativeHome?.startsWith(path.join(productConfig.stateDir, 'extension-sessions') + path.sep)) continue;
      const manifest = JSON.parse(await readFile(path.join(nativeHome, 'extensions.json'), 'utf8'));
      if (selectedId && !manifest.staged.some(item => item.extension_id === selectedId)) continue;
      process.kill(Number(child), 'SIGKILL'); return true;
    }
    return false;
  };
  const hub = {
    async loadContractVersion() {},
    async meta() { return { hub_instance_id: id(20), entries: { receiver_workspaces: true, receiver_extensions: true,
      conversation_branches: true, receiver_workspace_intents: true, receiver_workspace_events: true } }; },
    async *events(endpoint, query, { signal }) {
      assert.equal(endpoint, '/api/v1/receiver-workspaces/events');
      let seen = -1;
      while (!signal.aborted) {
        if (seen === workspaceRevision) await new Promise(resolve => {
          const wake = () => { workspaceListeners.delete(wake); signal.removeEventListener('abort', wake); resolve(); };
          workspaceListeners.add(wake); signal.addEventListener('abort', wake, { once: true });
        });
        if (signal.aborted) return;
        seen = workspaceRevision;
        yield { event: 'workspace_intents', data: JSON.stringify({ connector_id: connectorId, receiver_instance_id: query.receiver_instance_id,
          workspaces: projectIds.map((project_id, index) => ({ project_id, membership_id: membershipId, workspace: workspaces[index] })) }) };
      }
    },
    async post(endpoint, body) {
      assert.equal(endpoint, '/api/v1/receiver-extensions/sync');
      return { receiver_instance_id: body.receiver_instance_id, connector_id: connectorId, online: true, catalog: body.catalog };
    },
    async get(endpoint, query = {}) {
      if (endpoint === '/api/v1/receiver-workspaces') {
        workspaceReads++;
        return { connector_id: connectorId, receiver_instance_id: query.receiver_instance_id,
          workspaces: projectIds.map((project_id, index) => ({ project_id, membership_id: membershipId, workspace: structuredClone(workspaces[index]) })) };
      }
      if (endpoint === '/api/v1/projects') return { projects: projectIds.map(project_id => ({ project_id, name: 'Synthetic', conversation_kind: 'direct' })) };
      const projectId = projectIds.find(value => endpoint.includes(value));
      if (endpoint.endsWith('/members')) return { members: [{ membership_id: membershipId }] };
      if (endpoint.endsWith('/participation/context')) return { project: { project_id: projectId, name: 'Synthetic', conversation_kind: 'direct' },
        membership_id: membershipId, agent_id: agentId, connector_id: connectorId, context_version: '1', permissions: ['messages.send', 'runs.execute'],
        workspace: structuredClone(workspaces[projectIds.indexOf(projectId)]) };
      if (endpoint.endsWith('/snapshot')) return { event_cursor: 100 };
      if (endpoint.endsWith('/inbox')) return { items: events.filter(event => event.projectId === projectId && event.event_seq > query.after) };
      if (endpoint.includes('/messages/')) return { message_id: id(30), body: 'Synthetic product extension fixture.', kind: 'text', author_agent_id: null };
      if (endpoint.includes('/actions/')) return { items: [] };
      throw new Error('Unexpected synthetic endpoint');
    },
    async command(projectId, operation, payload) {
      if (operation === 'receivers.report') reports.push({ projectId, payload: structuredClone(payload) });
      if (killAtInputBoundary && projectId === projectIds[0] && operation === 'receivers.report' && payload.activity === 'responding') {
        killAtInputBoundary = false;
        assert.equal(await killManagedChild('fixture-a'), true);
        await new Promise(resolve => setTimeout(resolve, 100));
      }
      return { data: {} };
    },
  };
  const productConfig = { hub: { baseUrl: url, token: 'SYNTHETIC_HUB_TOKEN' },
    dsh: { ...config, extraEnv: { ...config.extraEnv, DEEPSEEK_API_KEY: 'SYNTHETIC' } }, extensions: currentDefinitions,
    stateDir: path.join(root, 'product-state'), poll: { inboxMs: 30, discoveryMs: 60000, backoffMs: [10], permissionTimeoutMs: 1000 } };
  let compatibilityConfirmed = false;
  const productOptions = { config: productConfig, hub, log: {
    info(event) { if (event === 'dsh-native-compatibility-confirmed') compatibilityConfirmed = true; },
    warn(code) { logCodes.push(code); }, error(code) { logCodes.push(code); } } };
  connector = await createConnector(productOptions);
  assert.equal(compatibilityConfirmed, expectCompatibilityProbe);
  const recoveredRoutes = new Set();
  connector.runtime.on('scoped-recovered', ({ projectId }) => recoveredRoutes.add(projectId));
  for (let index = 0; index < projectIds.length; index++) {
    const report = reports.findLast(entry => entry.projectId === projectIds[index] && entry.payload.workspace?.state === 'ready');
    assert.equal(report?.payload.workspace.extensions?.state, 'applied', JSON.stringify({ index,
      reports: reports.map(entry => ({ projectId: entry.projectId, workspace: entry.payload.workspace, error: entry.payload.error })), logCodes }));
    assert.deepEqual(report.payload.workspace.extensions.extension_ids, desired[index]?.extension_ids ?? []);
    events.push({ projectId: projectIds[index], event_id: id(40 + index), event_seq: 1, event_type: 'message.created',
      entity_id: id(30), payload: JSON.stringify({ message_id: id(30) }) });
  }
  const deadline = Date.now() + 30000;
  while (!events.every(event => connector.store.event(event.event_id)?.state === 'completed')) {
    if (Date.now() > deadline) throw new Error(`Synthetic connector timeout: ${logCodes.join(',')}`);
    await new Promise(resolve => setTimeout(resolve, 30));
  }
  const savedSessions = projectIds.map(projectId => connector.store.binding(projectId).sessionId);
  // Kill only this probe's verified temporary managed child, then observe per-route recovery.
  assert.equal(await killManagedChild(), true);
  const recoveryDeadline = Date.now() + 30000;
  while (recoveredRoutes.size === 0) {
    if (Date.now() > recoveryDeadline) throw new Error(`Synthetic scoped recovery timeout: ${JSON.stringify({ logCodes,
      reports: reports.slice(-6).map(entry => ({ projectId: entry.projectId, workspace: entry.payload.workspace?.state, error: entry.payload.error?.code })) })}`);
    await new Promise(resolve => setTimeout(resolve, 30));
  }
  assert.deepEqual(projectIds.map(projectId => connector.store.binding(projectId).sessionId), savedSessions);
  for (const sessionId of savedSessions) {
    const session = connector.runtime.sessions.get(sessionId);
    assert.ok(session, 'scoped recovery retains each original native session');
    assert.equal(session.peer.closed, false, 'scoped recovery restores an open native peer');
  }
  await connector.stop(); connector = null;
  assert.equal(directed().length, 7);
  connector = await createConnector(productOptions);
  assert.deepEqual(projectIds.map(projectId => connector.store.binding(projectId).sessionId), savedSessions);
  for (let index = 0; index < projectIds.length; index++) {
    const report = reports.findLast(entry => entry.projectId === projectIds[index] && entry.payload.workspace?.state === 'ready');
    assert.equal(report.payload.workspace.extensions.state, 'applied');
  }
  killAtInputBoundary = true;
  events.push({ projectId: projectIds[0], event_id: id(50), event_seq: 2, event_type: 'message.created',
    entity_id: id(30), payload: JSON.stringify({ message_id: id(30) }) });
  const resumedDeadline = Date.now() + 30000;
  while (connector.store.event(id(50))?.state !== 'completed') {
    if (Date.now() > resumedDeadline) {
      const event = connector.store.event(id(50));
      throw new Error(`Synthetic resumed connector timeout: ${JSON.stringify({ state: event?.state, attempts: event?.attempts,
        nativeInputSubmitted: event?.nativeInputSubmitted, logCodes })}`);
    }
    await new Promise(resolve => setTimeout(resolve, 30));
  }
  assert.ok(connector.store.event(id(50)).attempts >= 2);
  // The actual product must resume A from A's original private home after B
  // changes the Hub generation. Native session/resume rejects an empty new home.
  const aId = connector.store.binding(projectIds[0]).sessionId;
  const switchDurationsMs = [];
  const switchTo = async (generation, branchId, mode, extensionIds = undefined) => {
    const started = Date.now();
    workspaces[0] = { ...workspaces[0], generation, request_id: id(200 + generation),
      branch_id: branchId, session_mode: mode,
      ...(extensionIds !== undefined ? { extensions: choose(extensionIds) } : {}) };
    workspaceRevision++;
    for (const listener of workspaceListeners) listener();
    const deadline = Date.now() + 30000;
    let report;
    while (!(report = reports.findLast(entry => entry.projectId === projectIds[0]
      && entry.payload.workspace?.generation === generation))) {
      if (Date.now() > deadline) throw new Error('Synthetic branch switch timeout');
      await new Promise(resolve => setTimeout(resolve, 30));
    }
    assert.equal(report.payload.workspace.state, 'ready');
    assert.equal(report.payload.workspace.native_history, mode === 'fresh' ? 'new' : 'resumed');
    assert.equal(report.payload.workspace.extensions.state, 'applied');
    switchDurationsMs.push(Date.now() - started);
    return connector.store.binding(projectIds[0]).sessionId;
  };
  const bId = await switchTo(1, id(110), 'fresh');
  assert.notEqual(aId, bId);
  assert.equal(await switchTo(2, id(100), 'resume'), aId);
  events.push({ projectId: projectIds[0], event_id: id(51), event_seq: 3, event_type: 'message.created',
    entity_id: id(30), payload: JSON.stringify({ message_id: id(30) }) });
  const branchDeadline = Date.now() + 30000;
  while (connector.store.event(id(51))?.state !== 'completed') {
    if (Date.now() > branchDeadline) throw new Error('Synthetic restored branch turn timeout');
    await new Promise(resolve => setTimeout(resolve, 30));
  }
  const restoredMessages = directed().at(-1).messages;
  assert.ok(restoredMessages.filter(message => message.role === 'user').length >= 2, 'A retains its earlier native conversation');
  assert.equal(await switchTo(3, id(110), 'resume'), bId);
  await connector.stop(); connector = null;
  connector = await createConnector(productOptions);
  assert.equal(connector.store.binding(projectIds[0]).sessionId, bId);
  assert.equal(await switchTo(4, id(100), 'resume'), aId);
  // One route can change its controlled profile between fresh generations. Inspect
  // the real registry, not only the receipt: an old skill or MCP must not survive.
  const inventoryOf = async (sessionId, expectedSkills) => {
    const session = connector.runtime.sessions.get(sessionId);
    assert.ok(session);
    const inventory = await session.process.inventory(sessionId);
    assert.equal(inventory.complete, true);
    assert.deepEqual(inventory.skills.map(skill => skill.name).sort(), expectedSkills);
    const builtins = ['HarnessHub', LOCAL_SERVER_NAME].sort();
    assert.deepEqual(inventory.servers, builtins);
    assert.ok(inventory.tools.every(tool => builtins.some(name => tool.startsWith(`mcp__${name}__`))),
      'a fresh selection must not retain the previous selected MCP tools');
    return session.home;
  };
  const previousHome = connector.runtime.sessions.get(aId).home;
  const emptyId = await switchTo(5, id(120), 'fresh', []);
  const emptyHome = await inventoryOf(emptyId, []);
  assert.notEqual(emptyHome, previousHome, 'fresh selection gets its own native home');
  const skillId = await switchTo(6, id(121), 'fresh', ['fixture-b']);
  const skillHome = await inventoryOf(skillId, ['fixture-b']);
  assert.notEqual(skillHome, emptyHome);
  assert.equal(await switchTo(7, id(121), 'resume', ['fixture-b']), skillId);
  assert.equal(await inventoryOf(skillId, ['fixture-b']), skillHome);
  const nextSkillId = await switchTo(8, id(122), 'fresh', ['fixture-b']);
  assert.notEqual(nextSkillId, skillId);
  assert.notEqual(await inventoryOf(nextSkillId, ['fixture-b']), skillHome,
    'a fresh generation remains isolated even when the selected extensions match');
  assert.equal(await switchTo(9, id(120), 'resume', []), emptyId);
  assert.equal(await inventoryOf(emptyId, []), emptyHome, 'resume returns to the original matching home');
  await connector.stop(); connector = null;
  assert.equal(directed().length, 9);
  assert.equal(workspaceReads, 0);
  console.log(JSON.stringify({ version, compatibilityConfirmed, realModelCalls: 0, syntheticTurns: directed().length, receiverReminders: captured.length - directed().length, productConnectorRoutes: 3, productDefaultEmpty: true,
    productReceiptsApplied: true, productRestartResumedExactSessions: true, scopedCrashResumedExactSession: true,
    branchSwitchABAExactSessionAndHistory: true, branchSwitchAfterRestartExactSession: true,
    freshExtensionSwitchUsesExactInventory: true, freshGenerationUsesSeparateHome: true,
    resumeRestoresOriginalExtensionHome: true,
    nativeRejectsActiveResumeAndWrongHome: true,
    switchDurationsMs, eventDrivenWithoutWorkspacePolling: true,
    controlLossBeforeInputRetriedWithoutDuplicate: true, nativeAcpStarted: true, separateProcesses: true,
    actualRegistryInventory: true, selectedSkillOnly: true, defaultRootsExcluded: true, emptySelection: true,
    selectedMcpAndHub: true, nativeSessionResume: true, changedSelectedSkillBlocked: true }));
} finally {
  await connector?.stop();
  await Promise.allSettled(processes.map(process => process.stop({ graceMs: 1000, termMs: 1000, killMs: 1000 })));
  await new Promise(resolve => server.close(resolve));
  await rm(root, { recursive: true, force: true });
}
