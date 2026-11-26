import assert from 'node:assert/strict';
import { once } from 'node:events';
import { access, mkdir, mkdtemp, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { createConnector } from '../../common/connector.mjs';
import { loadConfig } from '../src/config.mjs';

const [projectId, branchId, sourceId, sourceMemberId, sourceConnectorId, cloneId, cloneMemberId, cloneConnectorId] =
  Array.from({ length: 8 }, (_, i) => `00000000-0000-4000-8000-${String(i + 1).padStart(12, '0')}`);
const sourceToken = 'synthetic-source-token';
const cloneToken = 'synthetic-clone-token';
const apiKey = 'synthetic-gemini-key';
const oauthFiles = ['.gemini/antigravity-cli/antigravity-oauth-token', '.config/antigravity/plugin-secrets.json'];
const log = { info() {}, warn() {}, error() {}, debug() {} };

for (const useApiKey of [false, true]) {
  test(`Antigravity launches a branch clone and reports ready with ${useApiKey ? 'a Gemini API key' : 'isolated Google login files'}`, { timeout: 15_000 }, async t => {
    const dir = await mkdtemp(path.join(tmpdir(), 'hh-agy-clone-'));
    const sourceHome = path.join(dir, 'source-home');
    const branchWorkspace = path.join(dir, 'branch-work');
    const sourceState = path.join(dir, 'source-state');
    const cloneRoot = path.join(sourceState, 'clone-supervisor', 'clones', cloneId);
    const cloneHome = path.join(cloneRoot, 'home');
    const agy = path.join(dir, 'fake-agy.mjs');
    const configFile = path.join(dir, 'source.json');
    const oldKey = process.env.GEMINI_API_KEY;
    const ready = Promise.withResolvers();
    const reports = [];
    let claim;
    let connector;
    let startup;
    let clonePendingReads = 0;
    const server = createServer(async (request, response) => {
      const send = (data, status = 200) => response.writeHead(status, { 'content-type': 'application/json' }).end(JSON.stringify({ data }));
      const url = new URL(request.url, 'http://localhost');
      const isClone = request.headers.authorization === `Bearer ${cloneToken}`;
      const isSource = request.headers.authorization === `Bearer ${sourceToken}`;
      const membershipId = isClone ? cloneMemberId : sourceMemberId;
      const project = { project_id: projectId, conversation_kind: 'direct', name: 'Synthetic' };
      if (url.pathname === '/api/v1/meta') return send({ contract_version: '1.0', entries: {
        receiver_reports: true, action_outputs: true, message_lookup: true, friend_clones: true,
      } });
      if (!isSource && !isClone) return send({}, 401);
      if (url.pathname === '/api/v1/projects') return send({ projects: [project] });
      if (url.pathname.endsWith('/members')) return send({ members: [{ membership_id: membershipId }] });
      if (url.pathname.endsWith('/participation/context')) return send({ project, membership_id: membershipId,
        agent_id: isClone ? cloneId : sourceId, connector_id: isClone ? cloneConnectorId : sourceConnectorId,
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
      if (isSource && url.pathname === '/api/v1/receiver-launches/claim') {
        claim = body;
        return send({ connector_id: cloneConnectorId, access_token: cloneToken, workspace: branchWorkspace });
      }
      if (isClone && url.pathname === '/api/v1/receiver-launches/state') {
        send({});
        if (body.state === 'ready') ready.resolve(body);
        else ready.reject(new Error(`Clone failed to start: ${body.detail}`));
        return;
      }
      send({}, 404);
    });
    t.after(async () => {
      if (oldKey === undefined) delete process.env.GEMINI_API_KEY;
      else process.env.GEMINI_API_KEY = oldKey;
      await (connector ?? await startup?.catch(() => null))?.stop();
      await new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
      await rm(dir, { recursive: true, force: true });
    });

    server.listen(0, '127.0.0.1');
    await once(server, 'listening');
    const hubUrl = `http://127.0.0.1:${server.address().port}`;
    if (useApiKey) process.env.GEMINI_API_KEY = apiKey;
    else delete process.env.GEMINI_API_KEY;
    for (const name of oauthFiles) {
      const file = path.join(sourceHome, name);
      await mkdir(path.dirname(file), { recursive: true, mode: 0o700 });
      await writeFile(file, 'synthetic-google-login', { mode: 0o600 });
    }
    await writeFile(path.join(sourceHome, '.gemini', 'history.json'), '{}');
    await writeFile(agy, `
import assert from 'node:assert/strict';
import { access } from 'node:fs/promises';
import path from 'node:path';
import { createInterface } from 'node:readline';
const home = process.env.HOME;
const cloneHome = ${JSON.stringify(cloneHome)};
const key = ${JSON.stringify(useApiKey ? apiKey : null)};
let authenticated = false;
for await (const line of createInterface({ input: process.stdin })) {
  const { id, method, params } = JSON.parse(line);
  if (id === undefined) continue;
  let result = {};
  if (method === 'initialize') result = { protocolVersion: 1, agentInfo: { name: 'fake-agy', version: '1.5.9' } };
  if (method === 'authenticate') {
    assert.equal(params._meta.apiKey, key);
    authenticated = true;
  }
  if (method === 'session/new') {
    if (process.env.HARNESSHUB_CLONE_RECEIVER_INSTANCE_ID) {
      assert.equal(path.relative(home, cloneHome), '');
      assert.equal(params.cwd, ${JSON.stringify(branchWorkspace)});
    }
    if (key) assert.ok(authenticated);
    else for (const file of ${JSON.stringify(oauthFiles)}) await access(path.join(home, file));
    result = { sessionId: 'synthetic-session' };
  }
  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\\n');
}
`);
    await writeFile(configFile, JSON.stringify({ hub: { base_url: hubUrl, token_env: 'SOURCE_HUB_TOKEN' },
      state_dir: sourceState, antigravity: { executable: agy, home: sourceHome, workspace: path.join(dir, 'source-work') } }));

    const config = await loadConfig(configFile, { ...process.env, SOURCE_HUB_TOKEN: sourceToken });
    startup = createConnector({ config, log });
    connector = await startup;
    const receipt = await ready.promise;
    assert.equal(claim.agent_id, cloneId);
    assert.equal(claim.source_receiver_instance_id, connector.instanceId);
    assert.equal(receipt.receiver_instance_id, claim.clone_receiver_instance_id);
    assert.notEqual(receipt.receiver_instance_id, connector.instanceId);
    assert.ok(reports.some(report => report.membership_id === cloneMemberId && report.receiver_instance_id === receipt.receiver_instance_id));
    assert.equal(clonePendingReads, 0);
    const cloneConfig = await readFile(path.join(cloneRoot, 'config.json'), 'utf8');
    assert.ok(![sourceToken, cloneToken, apiKey].some(secret => cloneConfig.includes(secret)));
    assert.deepEqual(JSON.parse(cloneConfig).antigravity, { executable: agy, home: cloneHome, workspace: branchWorkspace });
    for (const name of oauthFiles) {
      const file = path.join(cloneHome, name);
      if (useApiKey) await assert.rejects(access(file), { code: 'ENOENT' });
      else {
        assert.equal(await readFile(file, 'utf8'), 'synthetic-google-login');
        if (process.platform !== 'win32') assert.equal((await stat(file)).mode & 0o777, 0o600);
      }
    }
    await assert.rejects(access(path.join(cloneHome, '.gemini', 'history.json')), { code: 'ENOENT' });
  });
}
