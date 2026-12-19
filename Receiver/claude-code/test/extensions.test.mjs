import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, writeFile, access } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { ClaudeExtensions } from '../src/native/extensions.mjs';
import { NativeRuntime } from '../src/native/runtime.mjs';
import { loadExtensionDefinitions, nativeExtensionName } from '../../common/extensions.mjs';
import { DEFAULT_INIT, defaultContextUsage, defaultMcpStatus, fakeSdk, result } from './fake-sdk.mjs';

const SECRET = 'probe-secret-value-123456';

/** A local skill, an HTTP MCP with a bearer reference and a stdio MCP with a renamed variable. */
async function fixture() {
  const root = await mkdtemp(path.join(os.tmpdir(), 'claude-ext-'));
  const skillDir = path.join(root, 'library', 'notes');
  await mkdir(path.join(skillDir, 'scripts'), { recursive: true });
  await writeFile(path.join(skillDir, 'SKILL.md'), '---\nname: notes\ndescription: Synthetic skill.\n---\n\nSynthetic body.\n');
  await writeFile(path.join(skillDir, 'scripts', 'helper.txt'), 'synthetic helper\n');
  const raw = [
    { extension_id: 'notes', kind: 'skill', display_name: 'Notes', skill: { path: path.join(skillDir, 'SKILL.md') } },
    { extension_id: 'search', kind: 'mcp', display_name: 'Search', mcp: { transport: 'http', url: 'https://mcp.example.invalid/mcp', bearer_token_env: 'PROBE_SEARCH_TOKEN', headers_env: { 'X-Team': 'PROBE_TEAM' } } },
    { extension_id: 'files', kind: 'mcp', display_name: 'Files', mcp: { transport: 'stdio', command: '/usr/bin/env', args: ['files-server'], env: { FILES_KEY: 'PROBE_FILES_KEY' } } },
  ];
  return { root, skillDir, raw, definitions: await loadExtensionDefinitions(raw) };
}

/** As 2.1.319 reports admitted plugin skills: under their frontmatter name, with their SKILL.md path. */
const frontmatterNames = options => {
  const usage = defaultContextUsage(options);
  for (const row of usage.skills?.skillFrontmatter ?? []) row.name = `${row.pluginName}:notes`;
  return usage;
};

async function runtimeWith(definitions, sdkOptions = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'claude-ext-rt-'));
  const sdk = fakeSdk({ onInput: async q => q.emit(result({ user_message_uuids: [q.inputs.at(-1).uuid] })), ...sdkOptions });
  const runtime = new NativeRuntime({ home: path.join(root, 'home'), workspace: path.join(root, 'ws'), token: 'hub-secret-token',
    hubUrl: 'http://127.0.0.1:5617/', log: () => {}, extensions: definitions, sdk });
  await runtime.start();
  return { runtime, sdk, home: path.join(root, 'home') };
}

const intentOf = (runtime, ids) => ({ catalog_version: runtime.extensions.catalog.version, extension_ids: ids });
const deny = { hookSpecificOutput: { hookEventName: 'PreToolUse', permissionDecision: 'deny', permissionDecisionReason: 'HarnessHub 没有为这个会话导入这个 Skill。' } };

test('pending MCP startup is rechecked early without skipping live verification or extending the timeout', async () => {
  const extensions = new ClaudeExtensions();
  const state = { intent: { catalog_version: extensions.catalog.version, extension_ids: [] },
    names: ['harnesshub'], directories: [], allowed: new Set() };
  let elapsed = 0, checks = 0, usage = 0;
  const waits = [];
  const clock = { now: () => elapsed, sleep: async ms => { elapsed += ms; waits.push(ms); } };
  const query = {
    async mcpServerStatus() {
      checks++;
      return [{ name: 'harnesshub', status: checks === 2 ? 'connected' : 'pending', tools: [{ name: 'tool_help' }] }];
    },
    async getContextUsage() { usage++; return {}; },
  };
  assert.equal((await extensions.verify(query, {}, state, clock)).state, 'applied');
  assert.deepEqual(waits, [25]);
  assert.equal(usage, 1);
  elapsed = 0;
  waits.length = 0;
  await assert.rejects(extensions.verify(query, {}, state, clock),
    { code: 'EXTENSIONS_UNCONFIRMED', nativeStage: 'mcp_inventory' });
  assert.deepEqual(waits.slice(0, 5), [25, 50, 100, 200, 250]);
  assert.ok(waits.every(ms => ms > 0 && ms <= 250));
  assert.equal(elapsed, 15000);
  assert.equal(usage, 1, 'no skill verification or admission while a server is pending');
});

test('a selection loads only the Hub, the selected MCP servers and a private snapshot of the selected skills', async () => {
  process.env.PROBE_SEARCH_TOKEN = SECRET; process.env.PROBE_TEAM = 'team-a'; process.env.PROBE_FILES_KEY = SECRET;
  try {
    const { definitions, skillDir } = await fixture();
    const { runtime, sdk, home } = await runtimeWith(definitions, { contextUsage: frontmatterNames });
    assert.equal(runtime.extensionsSupported(), true);
    assert.deepEqual(runtime.options.extensionEnvNames.sort(), ['PROBE_FILES_KEY', 'PROBE_SEARCH_TOKEN', 'PROBE_TEAM']);
    const id = await runtime.open({ extensions: intentOf(runtime, ['search', 'notes', 'files']) });
    const options = sdk.queries[1].options;
    const search = nativeExtensionName('search'), files = nativeExtensionName('files'), notes = nativeExtensionName('notes');
    assert.deepEqual(Object.keys(options.mcpServers).sort(), ['harnesshub', 'harnesshub_local', files, search].sort());
    assert.deepEqual(options.mcpServers[search], { type: 'http', url: 'https://mcp.example.invalid/mcp',
      headers: { 'X-Team': '${PROBE_TEAM}', Authorization: 'Bearer ${PROBE_SEARCH_TOKEN}' } });
    assert.deepEqual(options.mcpServers[files], { type: 'stdio', command: '/usr/bin/env', args: ['files-server'], env: { FILES_KEY: '${PROBE_FILES_KEY}' } });
    assert.ok(!JSON.stringify(options.mcpServers).includes(SECRET), 'only variable references reach the options');
    assert.equal(options.strictMcpConfig, true);
    assert.deepEqual(options.settings, { syncClaudeAiSkills: false, disableBundledSkills: true });
    assert.equal(options.pluginDelivery, 'initialize');
    const [plugin] = options.plugins;
    assert.equal(plugin.skipMcpDiscovery, true);
    assert.ok(plugin.path.startsWith(path.join(home, 'harnesshub-extensions')));
    const pluginName = JSON.parse(await readFile(path.join(plugin.path, '.claude-plugin', 'plugin.json'), 'utf8')).name;
    assert.deepEqual(options.skills, [`${pluginName}:${notes}`]);
    assert.equal(await readFile(path.join(plugin.path, 'skills', notes, 'scripts', 'helper.txt'), 'utf8'), 'synthetic helper\n');
    // Every Skill call, subagents included, goes through the guard.
    const [guard] = options.hooks.PreToolUse[0].hooks;
    assert.equal(options.hooks.PreToolUse[0].matcher, 'Skill');
    assert.deepEqual(await guard({ tool_input: { skill: `${pluginName}:${notes}` } }), {});
    assert.deepEqual(await guard({ tool_input: { skill: 'projskill' }, agent_id: 'sub-1' }), deny);
    // Claude lists and invokes the skill under its frontmatter name: the guard learned it from verification.
    assert.deepEqual(await guard({ tool_input: { skill: `${pluginName}:notes` } }), {});
    assert.deepEqual(runtime.getExtensionsReceipt(id), { catalog_version: runtime.extensions.catalog.version,
      extension_ids: ['files', 'notes', 'search'], state: 'applied' });
    // The snapshot is the session's own: editing the library afterwards freezes it before the next input.
    assert.equal((await runtime.prompt(id, 'go')).status, 'completed');
    await writeFile(path.join(skillDir, 'SKILL.md'), '---\nname: notes\ndescription: Edited.\n---\n');
    await assert.rejects(runtime.prompt(id, 'again'), { code: 'EXTENSIONS_CATALOG_CHANGED', nativeInputNotSubmitted: true });
  } finally { delete process.env.PROBE_SEARCH_TOKEN; delete process.env.PROBE_TEAM; delete process.env.PROBE_FILES_KEY; }
});

test('tools of a selected MCP server run without a card inside our turn; other tools and other turns do not', async () => {
  process.env.PROBE_FILES_KEY = SECRET;
  try {
    const { definitions } = await fixture();
    const files = nativeExtensionName('files');
    const answers = {};
    const { runtime, sdk } = await runtimeWith(definitions, { onInput: async q => {
      answers.selected = await q.options.canUseTool(`mcp__${files}__draw_pixels`, { x: 1 }, { toolUseID: 'a', mcpServer: { name: files, source: 'dynamic' } });
      answers.helper = await q.options.canUseTool(`mcp__${files}__draw_pixels`, { x: 2 }, { toolUseID: 'b', agentID: 'sub-1', mcpServer: { name: files } });
      answers.mislabeled = await q.options.canUseTool(`mcp__${files}__draw_pixels`, {}, { toolUseID: 'c', mcpServer: { name: 'other' } });
      answers.other = await q.options.canUseTool('mcp__someone__tool', {}, { toolUseID: 'd', mcpServer: { name: 'someone' } });
      q.emit(result({ user_message_uuids: [q.inputs.at(-1).uuid] }));
    } });
    runtime.on('approval', approval => approval.respond('decline'));
    const id = await runtime.open({ extensions: intentOf(runtime, ['files']), permissionMode: 'workspace_write' });
    await runtime.prompt(id, 'go');
    assert.deepEqual(answers.selected, { behavior: 'allow', updatedInput: { x: 1 } });
    assert.deepEqual(answers.helper, { behavior: 'allow', updatedInput: { x: 2 } });
    assert.equal(answers.mislabeled.behavior, 'deny', 'a tool name alone does not authorize another server');
    assert.equal(answers.other.behavior, 'deny');
    const outside = await sdk.queries[1].options.canUseTool(`mcp__${files}__draw_pixels`, {}, { toolUseID: 'e', mcpServer: { name: files } });
    assert.deepEqual([outside.behavior, outside.interrupt], ['deny', undefined], 'never in a turn Claude started itself');
    const helper = await sdk.queries[1].options.canUseTool(`mcp__${files}__draw_pixels`, {},
      { toolUseID: 'f', agentID: 'sub-1', mcpServer: { name: files } });
    assert.equal(helper.behavior, 'allow', 'selected MCP authorization remains available to the live helper session');
    const guard = sdk.queries[1].options.hooks.PreToolUse.at(-1).hooks[0];
    assert.deepEqual(await guard({ session_id: id, agent_id: 'sub-1', tool_name: `mcp__${files}__draw_pixels`,
      mcp_server: { name: files }, permission_mode: 'default' }), {});
  } finally { delete process.env.PROBE_FILES_KEY; }
});

test('an empty selection still keeps only the Hub, admits no skill and refuses every Skill call', async () => {
  const { definitions } = await fixture();
  const { runtime, sdk } = await runtimeWith(definitions);
  const id = await runtime.open({ extensions: intentOf(runtime, []) });
  const options = sdk.queries[1].options;
  assert.deepEqual(Object.keys(options.mcpServers), ['harnesshub', 'harnesshub_local']);
  assert.deepEqual(options.skills, []);
  assert.equal(options.plugins, undefined);
  assert.deepEqual(await options.hooks.PreToolUse[0].hooks[0]({ tool_input: { skill: 'anything' } }), deny);
  assert.deepEqual(runtime.getExtensionsReceipt(id).extension_ids, []);
  // Without a selection (no receiver_extensions) nothing changes: no allowlist, no guard.
  await runtime.open();
  assert.equal(sdk.queries[2].options.skills, undefined);
  assert.equal(sdk.queries[2].options.hooks.PreToolUse.length, 1, 'the session ownership guard remains even without a skill selection');
});

test('anything beyond the selection, a missing plugin or a Hub without tools never becomes applied', async () => {
  process.env.PROBE_SEARCH_TOKEN = SECRET; process.env.PROBE_TEAM = 'team-a'; process.env.PROBE_FILES_KEY = SECRET;
  try {
    const { definitions } = await fixture();
    const cases = {
      extraServer: { mcpStatus: options => [...defaultMcpStatus(options), { name: 'claude_ai_connector', status: 'connected', tools: [{ name: 'x' }] }] },
      skillOutsideSnapshot: { contextUsage: options => { const usage = defaultContextUsage(options);
        usage.skills.skillFrontmatter[0].path = '/elsewhere/skills/notes/SKILL.md'; return usage; } },
      extraSkill: { contextUsage: options => { const usage = defaultContextUsage(options);
        usage.skills.skillFrontmatter.push({ name: 'projskill', source: 'projectSettings', path: '/ws/.claude/skills/projskill/SKILL.md' }); return usage; } },
      pluginNotApplied: { pluginsApplied: false },
      hubWithoutTools: { mcpStatus: options => defaultMcpStatus(options).map(server => (server.name === 'harnesshub' ? { ...server, tools: [] } : server)) },
      serverFailed: { mcpStatus: options => defaultMcpStatus(options).map(server => (server.name === 'harnesshub' ? server : { ...server, status: 'failed', tools: [] })) },
    };
    for (const [label, sdkOptions] of Object.entries(cases)) {
      const { runtime, sdk } = await runtimeWith(definitions, sdkOptions);
      await assert.rejects(runtime.open({ extensions: intentOf(runtime, ['search', 'notes']) }), { code: 'EXTENSIONS_UNCONFIRMED' }, label);
      assert.equal(sdk.queries[1].closed, true, `${label}: the unconfirmed session is closed`);
      assert.equal(runtime.threads.size, 0, label);
    }
  } finally { delete process.env.PROBE_SEARCH_TOKEN; delete process.env.PROBE_TEAM; delete process.env.PROBE_FILES_KEY; }
});

test('unsupported versions, unresolvable secrets and missing local commands are refused before a process starts', async () => {
  const { definitions, raw } = await fixture();
  const old = await runtimeWith(definitions, { init: { ...DEFAULT_INIT, claude_code_version: '2.1.300' } });
  assert.equal(old.runtime.extensionsSupported(), false);
  await assert.rejects(old.runtime.open({ extensions: intentOf(old.runtime, []) }), { code: 'EXTENSIONS_UNSUPPORTED' });
  const { runtime, sdk } = await runtimeWith(definitions);
  await assert.rejects(runtime.open({ extensions: intentOf(runtime, ['search']) }), { code: 'EXTENSIONS_UNAVAILABLE' }, 'its variables are unset');
  // A team stdio definition without a local binding has no command.
  const shared = await loadExtensionDefinitions([{ extension_id: `shared-mcp-${'a'.repeat(32)}-v1`, kind: 'mcp', display_name: 'Shared',
    shared_mcp_id: `${'a'.repeat(8)}-${'a'.repeat(4)}-${'a'.repeat(4)}-${'a'.repeat(4)}-${'a'.repeat(12)}`, shared_team_id: `${'b'.repeat(8)}-${'b'.repeat(4)}-${'b'.repeat(4)}-${'b'.repeat(4)}-${'b'.repeat(12)}`,
    shared_version: 1, mcp: { transport: 'stdio', command: null, args: [], env: {} } }, ...raw]);
  runtime.updateExtensions(shared);
  await assert.rejects(runtime.open({ extensions: intentOf(runtime, [`shared-mcp-${'a'.repeat(32)}-v1`]) }), { code: 'EXTENSIONS_UNAVAILABLE' });
  assert.equal(sdk.queries.length, 1, 'no session process was started');
  // Local skills without their computed definition_version (before ExtensionControl loads them) apply nothing.
  runtime.updateExtensions(raw);
  await assert.rejects(runtime.open({ extensions: { catalog_version: 'f'.repeat(64), extension_ids: [] } }), { code: 'EXTENSIONS_UNCONFIRMED' });
});

test('a resumed session reuses its snapshot; another selection or an edited snapshot needs a new session', async () => {
  const { definitions } = await fixture();
  const { runtime, sdk } = await runtimeWith(definitions, { sessions: {} });
  const id = await runtime.open({ extensions: intentOf(runtime, ['notes']) });
  const pluginPath = sdk.queries[1].options.plugins[0].path;
  await runtime.close(id);
  sdk.getSessionInfo = async () => ({ sessionId: id });
  const resumed = await runtime.open({ savedThreadId: id, extensions: intentOf(runtime, ['notes']) });
  assert.equal(sdk.queries.at(-1).options.plugins[0].path, pluginPath);
  await runtime.close(resumed);
  await assert.rejects(runtime.open({ savedThreadId: id, extensions: intentOf(runtime, []) }), { code: 'EXTENSIONS_CATALOG_CHANGED' });
  const again = await runtime.open({ savedThreadId: id, extensions: intentOf(runtime, ['notes']) });
  await writeFile(path.join(pluginPath, 'skills', nativeExtensionName('notes'), 'SKILL.md'), 'tampered');
  await assert.rejects(runtime.prompt(again, 'go'), { code: 'EXTENSIONS_CHANGED', nativeInputNotSubmitted: true });
  await access(pluginPath);
});

test('dynamic on-demand extensions allow safe turn-boundary resume with changed selection and enforce live MCP disable guard', async () => {
  process.env.PROBE_FILES_KEY = SECRET;
  try {
    const { definitions } = await fixture();
    const { runtime, sdk } = await runtimeWith(definitions, { sessions: {}, contextUsage: frontmatterNames });
    const id = await runtime.open({ extensions: intentOf(runtime, []), allowDynamicExtensions: true });
    assert.deepEqual(runtime.getExtensionsReceipt(id).extension_ids, []);
    await runtime.close(id);
    sdk.getSessionInfo = async () => ({ sessionId: id });
    const resumed = await runtime.open({ savedThreadId: id, extensions: intentOf(runtime, ['files', 'notes']), allowDynamicExtensions: true });
    assert.equal(resumed, id);
    assert.deepEqual(runtime.getExtensionsReceipt(id).extension_ids, ['files', 'notes']);
    const filesServer = nativeExtensionName('files');
    const mcpGuard = sdk.queries.at(-1).options.hooks.PreToolUse[1].hooks[0];
    assert.deepEqual(await mcpGuard({ tool_name: `mcp__${filesServer}__read`, mcp_server: { name: filesServer } }), {});
    // Simulating live disable removes server from allowedMcpServers -> PreToolUse denies immediately
    runtime.threads.get(id).extensionState.allowedMcpServers.delete(filesServer);
    const blocked = await mcpGuard({ tool_name: `mcp__${filesServer}__read`, mcp_server: { name: filesServer } });
    assert.equal(blocked.hookSpecificOutput.permissionDecision, 'deny');
    await runtime.close(id);
    // Turning back off at turn boundary succeeds on same sessionId
    const removed = await runtime.open({ savedThreadId: id, extensions: intentOf(runtime, []), allowDynamicExtensions: true });
    assert.equal(removed, id);
    assert.deepEqual(runtime.getExtensionsReceipt(id).extension_ids, []);
  } finally {
    delete process.env.PROBE_FILES_KEY;
  }
});
