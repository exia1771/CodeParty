import assert from 'node:assert/strict';
import { once } from 'node:events';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { EMPTY_CUSTOM_ENV_VERSION, saveCustomEnv } from '../../common/custom-env.mjs';
import { loadConfig } from '../src/config.mjs';
import { createConnector } from '../src/connector.mjs';

const [projectId, branchId, sourceId, sourceMember, sourceConnector, cloneId, cloneMember, cloneConnector] =
  Array.from({ length: 8 }, (_, i) => `00000000-0000-4000-8000-${String(i + 1).padStart(12, '0')}`);
const sourceToken = 'synthetic-source-token';
const cloneToken = 'synthetic-clone-token';
const modelKey = 'synthetic-dsh-key';
const providerKey = 'synthetic-provider-key';
const log = { info() {}, warn() {}, error() {}, debug() {} };

for (const followsNative of [false, true]) {
  test(`DSH launches a branch clone with ${followsNative ? 'a followed profile' : 'a managed model key'}`,
    { timeout: 15_000 }, async t => {
      const dir = await mkdtemp(path.join(tmpdir(), 'hh-dsh-clone-'));
      const executable = path.join(dir, 'synthetic-dsh.mjs');
      const sourceHome = path.join(dir, 'source-home');
      const branchWorkspace = path.join(dir, 'branch-workspace');
      const sourceState = path.join(dir, 'source-state');
      const configFile = path.join(dir, 'source.json');
      const cloneDir = path.join(sourceState, 'clone-supervisor', 'clones', cloneId);
      const cloneHome = path.join(cloneDir, 'home');
      const follow = { home: path.join(dir, 'followed-home'), profile: 'web' };
      const followProvidesKey = followsNative && process.platform !== 'win32';
      const ready = Promise.withResolvers();
      const reports = [];
      let claim;
      let source;
      let clonePendingReads = 0;

      const server = createServer(async (request, response) => {
        const send = (data, status = 200) => response.writeHead(status, { 'content-type': 'application/json' })
          .end(JSON.stringify({ data }));
        const url = new URL(request.url, 'http://localhost');
        const isClone = request.headers.authorization === `Bearer ${cloneToken}`;
        const project = { project_id: projectId, conversation_kind: 'direct', name: 'Synthetic' };
        const membershipId = isClone ? cloneMember : sourceMember;
        if (url.pathname === '/api/v1/meta') return send({ contract_version: '1.0', entries: { friend_clones: true } });
        if (!isClone && request.headers.authorization !== `Bearer ${sourceToken}`) return send({}, 401);
        if (url.pathname === '/api/v1/projects') return send({ projects: [project] });
        if (url.pathname.endsWith('/members')) return send({ members: [
          { membership_id: sourceMember }, { membership_id: cloneMember },
        ] });
        if (url.pathname.endsWith('/participation/context') && url.searchParams.get('membership_id') !== membershipId)
          return send({}, 500);
        if (url.pathname.endsWith('/participation/context')) return send({ project, membership_id: membershipId,
          agent_id: isClone ? cloneId : sourceId, connector_id: isClone ? cloneConnector : sourceConnector,
          context_version: '1', permissions: ['messages.send', 'runs.execute'] });
        if (url.pathname.endsWith('/snapshot')) return send({ event_cursor: 1 });
        if (url.pathname.endsWith('/inbox')) return send({ items: [] });
        if (url.pathname === '/api/v1/receiver-launches/pending') {
          if (isClone) { clonePendingReads++; return send({}, 403); }
          return send(claim ? [] : [{ agent_id: cloneId, branch_id: branchId, workspace: branchWorkspace }]);
        }
        const chunks = [];
        for await (const chunk of request) chunks.push(chunk);
        const body = chunks.length ? JSON.parse(Buffer.concat(chunks)) : null;
        if (url.pathname.endsWith('/commands')) {
          if (isClone && body.operation === 'receivers.report') reports.push(body.payload);
          return send({});
        }
        if (!isClone && url.pathname === '/api/v1/receiver-launches/claim') {
          claim = body;
          return send({ connector_id: cloneConnector, membership_id: cloneMember, access_token: cloneToken, workspace: branchWorkspace });
        }
        if (isClone && url.pathname === '/api/v1/receiver-launches/state') {
          send({});
          if (body.state === 'ready') ready.resolve(body);
          else ready.reject(new Error(`Clone startup failed (${body.detail})`));
          return;
        }
        send({}, 404);
      });
      t.after(async () => {
        await source?.stop();
        await new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
        await rm(dir, { recursive: true, force: true });
      });
      server.keepAliveTimeout = 100;
      server.listen(0, '127.0.0.1');
      await once(server, 'listening');
      const hubUrl = `http://127.0.0.1:${server.address().port}`;
      const env = { SYNTHETIC_DSH_MODEL_KEY: followProvidesKey ? undefined : modelKey,
        SYNTHETIC_DSH_PROVIDER_KEY: providerKey, SYNTHETIC_SOURCE_HUB_TOKEN: sourceToken,
        HARNESSHUB_UPDATE_STATE_DIR: path.join(dir, 'program-updates'),
        HARNESSHUB_MEMORY_STATE_DIR: path.join(dir, 'memory') };
      for (const [name, value] of Object.entries(env)) {
        const previous = process.env[name];
        t.after(() => { if (previous === undefined) delete process.env[name]; else process.env[name] = previous; });
        if (value === undefined) delete process.env[name];
        else process.env[name] = value;
      }
      await mkdir(branchWorkspace);
      if (followsNative) {
        const profileDir = path.join(follow.home, 'profiles', follow.profile);
        const yamlDir = path.join(dir, 'node_modules', 'js-yaml');
        await mkdir(profileDir, { recursive: true });
        await mkdir(yamlDir, { recursive: true });
        await writeFile(path.join(yamlDir, 'index.js'),
          'module.exports = { Type: class {}, JSON_SCHEMA: { extend() {} }, load: JSON.parse, dump: JSON.stringify };');
        await writeFile(path.join(profileDir, 'cordis.patch.yml'), JSON.stringify([{ id: 'llm-pi-ai', config: {} }]));
        if (followProvidesKey) await writeFile(path.join(follow.home, '.credentials.yaml'),
          JSON.stringify({ refs: { SYNTHETIC_DSH_MODEL_KEY: modelKey } }), { mode: 0o600 });
      }
      await writeFile(executable, `
import assert from 'node:assert/strict';
import { createInterface } from 'node:readline';
const isClone = Boolean(process.env.HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID);
assert.ok(process.env.SYNTHETIC_DSH_MODEL_KEY === ${JSON.stringify(modelKey)});
if (isClone) {
  assert.equal(process.env.DSH_HOME, ${JSON.stringify(cloneHome)});
  assert.ok(process.env.SYNTHETIC_DSH_PROVIDER_KEY === ${JSON.stringify(providerKey)});
  assert.equal(process.env.SYNTHETIC_SOURCE_HUB_TOKEN, undefined);
  assert.equal(process.argv.includes('--patch'), ${followsNative});
}
for await (const line of createInterface({ input: process.stdin })) {
  const { id, method, params } = JSON.parse(line);
  if (id === undefined) continue;
  let result = {};
  if (method === 'initialize') result = { protocolVersion: 1, agentCapabilities: { mcpCapabilities: { http: true } } };
  if (method === 'session/new') {
    if (isClone) assert.equal(params.cwd, ${JSON.stringify(branchWorkspace)});
    result = { sessionId: 'synthetic-session' };
  }
  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\\n');
}
`);
      await writeFile(configFile, JSON.stringify({ hub: { base_url: hubUrl, token_env: 'SYNTHETIC_SOURCE_HUB_TOKEN' },
        state_dir: sourceState, quotas: { enabled: false }, ...(followsNative ? { native_follow: follow } : {}),
        dsh: { executable, home: sourceHome, workspace: path.join(dir, 'source-workspace'),
          api_key_env: 'SYNTHETIC_DSH_MODEL_KEY', stdout_guard: 'off', extra_env: { DSH_HOME: sourceHome },
          model: 'synthetic-model', reasoning_effort: '' } }));
      await saveCustomEnv(configFile, EMPTY_CUSTOM_ENV_VERSION, { entries: [
        { name: 'SYNTHETIC_DSH_PROVIDER_KEY', secret: true, value: providerKey },
      ] });
      source = await createConnector({ config: await loadConfig(configFile), log });

      const receipt = await ready.promise;
      assert.equal(claim.source_receiver_instance_id, source.instanceId);
      assert.equal(receipt.receiver_instance_id, claim.clone_receiver_instance_id);
      assert.notEqual(receipt.receiver_instance_id, source.instanceId);
      assert.ok(reports.some(report => report.membership_id === cloneMember && report.receiver_instance_id === receipt.receiver_instance_id));
      assert.equal(clonePendingReads, 0);
      const cloneFile = path.join(cloneDir, 'config.json');
      const raw = await readFile(cloneFile, 'utf8');
      assert.ok(![sourceToken, cloneToken, modelKey, providerKey].some(secret => raw.includes(secret)));
      const childConfig = await loadConfig(cloneFile, { ...process.env, HARNESSHUB_TOKEN: cloneToken }, { cloneSourceConfig: configFile });
      assert.equal(childConfig.stateDir, path.join(cloneDir, 'state'));
      assert.equal(childConfig.dsh.home, cloneHome);
      assert.equal(childConfig.dsh.workspace, branchWorkspace);
      assert.deepEqual(childConfig.dsh.follow, followsNative ? follow : null);
      assert.ok(childConfig.dsh.customSecretValues.includes(providerKey));
    });
}
