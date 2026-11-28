import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { ExtensionControl } from '../extension-control.mjs';
import { msg, runWithLang } from '../locale.mjs';
import { SkillRequestsControl } from '../skill-requests.mjs';
import { extensionConfigVersion, loadExtensionDefinitions } from '../extensions.mjs';
import { sharedExtensionId } from '../shared-mcp.mjs';

const ids = {
  hub: '00000000-0000-4000-8000-000000000001',
  connector: '00000000-0000-4000-8000-000000000002',
  instance: '00000000-0000-4000-8000-000000000003',
  request: '00000000-0000-4000-8000-000000000004',
  sharedMcp: '00000000-0000-4000-8000-000000000005',
  sharedTeam: '00000000-0000-4000-8000-000000000006',
};
const fixedExtension = { extension_id: 'fixture.docs', kind: 'mcp', display_name: '固定示例',
  mcp: { transport: 'http', url: 'https://example.invalid/mcp' } };
const timestamp = '2026-11-08T00:00:00.000Z';

async function workspace(t, { extensions = [fixedExtension], skill = true } = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'hh-skill-requests-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const configFile = path.join(root, 'config.json');
  const skillDir = path.join(root, 'review');
  if (skill) {
    await mkdir(skillDir);
    await writeFile(path.join(skillDir, 'SKILL.md'), '# Fixed synthetic Skill\n');
  }
  await writeFile(configFile, `${JSON.stringify({ hub: { token_env: 'FIXTURE_HUB_TOKEN' }, codex: { model: 'fixed' }, extensions }, null, 2)}\n`);
  return { root, configFile, skillDir, skillFile: path.join(skillDir, 'SKILL.md') };
}

function request(overrides = {}) {
  return { request_id: ids.request, connector_id: ids.connector, path: '/fixed/review/SKILL.md',
    display_name: '固定审查', description: '固定合成 Skill', status: 'pending',
    created_at: timestamp, updated_at: timestamp, ...overrides };
}

function fakeHub(requests, { failReports = 0 } = {}) {
  const gets = [], posts = [];
  let reportFailures = failReports;
  return {
    gets,
    posts,
    hub: {
      get: async (url, query) => {
        gets.push({ url, query });
        return { connector_id: ids.connector, requests: structuredClone(requests) };
      },
      post: async (url, body) => {
        posts.push({ url, body: structuredClone(body) });
        if (reportFailures > 0) {
          reportFailures--;
          throw Object.assign(new Error('fixed report failure'), { code: 'NETWORK', status: 0 });
        }
        return { request_id: body.request_id, connector_id: ids.connector, status: body.status, error: body.error };
      },
    },
  };
}

function syncOptions(hub, control, extensions, log = null) {
  control.configure(true, control.configFile);
  return { hub, instanceId: ids.instance, renew: async () => true, extensions, log };
}

async function configuredExtensions(t, definitions = [fixedExtension], options = {}) {
  const control = new ExtensionControl(await loadExtensionDefinitions(definitions), options);
  control.configure(true, ids.hub, true);
  return control;
}

test('a pending Skill request writes one local definition, reports saved and stays idempotent', async t => {
  const fixture = await workspace(t);
  const pending = request({ path: fixture.skillFile });
  const fake = fakeHub([pending]);
  const changed = [];
  const extensions = await configuredExtensions(t, [fixedExtension], { onChange: list => changed.push(list) });
  const control = new SkillRequestsControl();
  control.configure(true, fixture.configFile);

  await control.sync(syncOptions(fake.hub, control, extensions));

  const saved = JSON.parse(await readFile(fixture.configFile, 'utf8'));
  assert.equal(saved.extensions.length, 2);
  assert.deepEqual(saved.extensions.find(item => item.extension_id === fixedExtension.extension_id),
    { ...fixedExtension, mcp: { ...fixedExtension.mcp, headers_env: {} } });
  const skill = saved.extensions.find(item => item.kind === 'skill');
  assert.match(skill.extension_id, /^skill-[a-f0-9]{12}$/);
  assert.equal(skill.display_name, '固定审查');
  assert.equal(skill.description, '固定合成 Skill');
  assert.equal(skill.skill.path, fixture.skillFile);
  assert.match(skill.definition_version, /^[a-f0-9]{64}$/);

  assert.equal(fake.gets.length, 1);
  assert.equal(fake.gets[0].url, '/api/v1/receiver-skill-requests');
  assert.deepEqual(fake.gets[0].query, { receiver_instance_id: ids.instance });
  assert.equal(fake.posts.length, 1);
  assert.equal(fake.posts[0].url, '/api/v1/receiver-skill-requests/report');
  assert.deepEqual(fake.posts[0].body, { receiver_instance_id: ids.instance, request_id: ids.request, status: 'saved' });

  assert.ok(extensions.definitions.some(item => item.extension_id === skill.extension_id));
  assert.ok(extensions.catalog.entries.some(item => item.extension_id === skill.extension_id));
  assert.equal(extensions.synced, false);
  assert.deepEqual(changed.at(-1), extensions.definitions);

  // The same in-memory control does not answer the same request twice.
  await control.sync(syncOptions(fake.hub, control, extensions));
  assert.equal(fake.posts.length, 1);
  assert.equal(JSON.parse(await readFile(fixture.configFile, 'utf8')).extensions.length, 2);

  // A restarted control sees the existing path and reports saved without another write.
  const reloaded = await loadExtensionDefinitions(JSON.parse(await readFile(fixture.configFile, 'utf8')).extensions);
  const restartedExtensions = new ExtensionControl(reloaded);
  restartedExtensions.configure(true, ids.hub, true);
  const restarted = new SkillRequestsControl();
  restarted.configure(true, fixture.configFile);
  await restarted.sync(syncOptions(fake.hub, restarted, restartedExtensions));
  assert.equal(fake.posts.length, 2);
  assert.equal(fake.posts[1].body.status, 'saved');
  assert.equal(JSON.parse(await readFile(fixture.configFile, 'utf8')).extensions.length, 2);
  assert.equal(restartedExtensions.definitions.filter(item => item.kind === 'skill').length, 1);
});

test('a missing SKILL.md is reported failed and leaves config unchanged', async t => {
  const fixture = await workspace(t);
  const before = await readFile(fixture.configFile, 'utf8');
  const fake = fakeHub([request({ path: path.join(fixture.root, 'missing', 'SKILL.md') })]);
  const extensions = await configuredExtensions(t);
  const control = new SkillRequestsControl();
  control.configure(true, fixture.configFile);

  await control.sync(syncOptions(fake.hub, control, extensions));

  assert.equal(fake.posts.length, 1);
  assert.equal(fake.posts[0].body.status, 'failed');
  assert.equal(fake.posts[0].body.error, msg('SKILL.md 不存在', 'SKILL.md not found'));
  assert.equal(fake.posts[0].body.error.includes(fixture.root), false);
  assert.equal(await readFile(fixture.configFile, 'utf8'), before);
  assert.equal(extensions.definitions.length, 1);
});

test('a parent directory without the SKILL.md file is failed, not saved', async t => {
  const fixture = await workspace(t);
  await rm(fixture.skillFile);
  const before = await readFile(fixture.configFile, 'utf8');
  const fake = fakeHub([request({ path: fixture.skillFile })]);
  const extensions = await configuredExtensions(t);
  const control = new SkillRequestsControl();
  control.configure(true, fixture.configFile);

  await control.sync(syncOptions(fake.hub, control, extensions));

  assert.equal(fake.posts.length, 1);
  assert.equal(fake.posts[0].body.status, 'failed');
  assert.equal(fake.posts[0].body.error, msg('SKILL.md 不存在', 'SKILL.md not found'));
  assert.equal(await readFile(fixture.configFile, 'utf8'), before);
  assert.equal(extensions.definitions.length, 1);
});

test('a path whose basename is not SKILL.md is reported failed without touching config', async t => {
  const fixture = await workspace(t);
  const before = await readFile(fixture.configFile, 'utf8');
  const fake = fakeHub([request({ path: path.join(fixture.root, 'README.md') })]);
  const extensions = await configuredExtensions(t);
  const control = new SkillRequestsControl();
  control.configure(true, fixture.configFile);

  await control.sync(syncOptions(fake.hub, control, extensions));

  assert.equal(fake.posts.length, 1);
  assert.equal(fake.posts[0].body.status, 'failed');
  assert.equal(fake.posts[0].body.error, msg('路径不是 SKILL.md', 'Path is not SKILL.md'));
  assert.equal(await readFile(fixture.configFile, 'utf8'), before);
});

test('a failed report keeps the request retryable and never duplicates the definition', async t => {
  const fixture = await workspace(t);
  const fake = fakeHub([request({ path: fixture.skillFile })], { failReports: 1 });
  const extensions = await configuredExtensions(t);
  const control = new SkillRequestsControl();
  control.configure(true, fixture.configFile);

  await control.sync(syncOptions(fake.hub, control, extensions));

  const afterFirst = JSON.parse(await readFile(fixture.configFile, 'utf8'));
  assert.equal(afterFirst.extensions.filter(item => item.kind === 'skill').length, 1);
  assert.equal(fake.posts.length, 1);
  assert.equal(control.seen.size, 0);

  await control.sync(syncOptions(fake.hub, control, extensions));
  const afterSecond = JSON.parse(await readFile(fixture.configFile, 'utf8'));
  assert.equal(afterSecond.extensions.filter(item => item.kind === 'skill').length, 1);
  assert.equal(fake.posts.length, 2);
  assert.equal(fake.posts[1].body.status, 'saved');
  assert.equal(control.seen.size, 1);
});

test('a disabled or missing config control never fetches and an old Hub 404 is quiet', async t => {
  const fixture = await workspace(t);
  const fake = fakeHub([request({ path: fixture.skillFile })]);
  const control = new SkillRequestsControl();

  control.configure(false, fixture.configFile);
  await control.sync({ hub: fake.hub, instanceId: ids.instance, renew: async () => true, extensions: null, log: null });
  control.configure(true, null);
  await control.sync({ hub: fake.hub, instanceId: ids.instance, renew: async () => true, extensions: null, log: null });
  control.configure(true, path.join(fixture.root, 'missing-config.json'));
  await control.sync({ hub: fake.hub, instanceId: ids.instance, renew: async () => true, extensions: null, log: null });
  assert.equal(fake.gets.length, 0);
  assert.equal(fake.posts.length, 0);

  const oldHub = { get: async () => { const error = new Error('not found'); error.status = 404; throw error; },
    post: async () => { throw new Error('must not report'); } };
  control.configure(true, fixture.configFile);
  await control.sync({ hub: oldHub, instanceId: ids.instance, renew: async () => true, extensions: null, log: null });
});

test('an unconfigured ExtensionControl still receives the config write for later sync', async t => {
  const fixture = await workspace(t);
  const pending = request({ path: fixture.skillFile });
  const fake = fakeHub([pending]);
  const extensions = new ExtensionControl([]);
  const control = new SkillRequestsControl();
  control.configure(true, fixture.configFile);

  await control.sync(syncOptions(fake.hub, control, extensions));

  const saved = JSON.parse(await readFile(fixture.configFile, 'utf8'));
  const skill = saved.extensions.find(item => item.kind === 'skill');
  assert.equal(skill.skill.path, fixture.skillFile);
  assert.equal(fake.posts[0].body.status, 'saved');
  assert.ok(extensions.localDefinitions.some(item => item.extension_id === skill.extension_id));
  assert.equal(extensions.definitions.length, 0);
});

test('a CAS conflict retry restores the concurrently added definition into the live catalog', async t => {
  const fixture = await workspace(t);
  const [definition] = await loadExtensionDefinitions([{ extension_id: 'skill-racing', kind: 'skill',
    display_name: '并发 Skill', skill: { path: fixture.skillFile } }]);
  let conflicted = false;
  const control = new SkillRequestsControl({
    save: async (file) => {
      if (!conflicted) {
        conflicted = true;
        const config = JSON.parse(await readFile(file, 'utf8'));
        config.extensions.push(definition);
        await writeFile(file, `${JSON.stringify(config, null, 2)}\n`);
        throw Object.assign(new Error('fixed conflict'), { code: 'EXTENSIONS_CONFLICT' });
      }
      throw new Error('the retry branch should not save again');
    },
  });
  control.configure(true, fixture.configFile);
  const fake = fakeHub([request({ path: fixture.skillFile })]);
  const extensions = new ExtensionControl([]);
  extensions.configure(true, ids.hub, true);

  await control.sync(syncOptions(fake.hub, control, extensions));

  assert.equal(fake.posts.length, 1);
  assert.equal(fake.posts[0].body.status, 'saved');
  assert.ok(extensions.definitions.some(item => item.extension_id === 'skill-racing'));
  assert.ok(extensions.catalog.entries.some(item => item.extension_id === 'skill-racing'));
});

test('an existing config Skill is restored into the live catalog before reporting saved', async t => {
  const fixture = await workspace(t);
  const [definition] = await loadExtensionDefinitions([{ extension_id: 'skill-existing', kind: 'skill',
    display_name: '已有 Skill', skill: { path: fixture.skillFile } }]);
  const config = JSON.parse(await readFile(fixture.configFile, 'utf8'));
  config.extensions.push(definition);
  await writeFile(fixture.configFile, `${JSON.stringify(config, null, 2)}\n`);
  const fake = fakeHub([request({ path: fixture.skillFile })]);
  const extensions = new ExtensionControl([]);
  extensions.configure(true, ids.hub, true);
  const control = new SkillRequestsControl();
  control.configure(true, fixture.configFile);

  await control.sync(syncOptions(fake.hub, control, extensions));

  assert.equal(fake.posts.length, 1);
  assert.equal(fake.posts[0].body.status, 'saved');
  assert.ok(extensions.definitions.some(item => item.extension_id === 'skill-existing'));
  assert.ok(extensions.catalog.entries.some(item => item.extension_id === 'skill-existing'));
});

test('addLocalDefinition keeps shared MCP definitions and publishes the new catalog entry', async t => {
  const fixture = await workspace(t, { skill: false });
  await mkdir(fixture.skillDir);
  await writeFile(fixture.skillFile, '# Fixed synthetic local Skill\n');

  const shared = { mcp_id: ids.sharedMcp, team_id: ids.sharedTeam, version: 1,
    extension_id: sharedExtensionId(ids.sharedMcp, 1), display_name: '共享示例',
    mcp: { transport: 'http', url: 'https://example.invalid/shared' } };
  const changed = [];
  const control = new ExtensionControl(await loadExtensionDefinitions([fixedExtension]), {
    onChange: definitions => changed.push(definitions),
  });
  control.configure(true, ids.hub, true, true);
  const hub = { post: async (url, body) => ({ connector_id: ids.connector, receiver_instance_id: ids.instance,
    catalog: body.catalog, online: true, shared_mcp: [shared] }) };
  await control.sync({ hub, instanceId: ids.instance, renew: async () => true });
  assert.ok(control.definitions.some(item => item.extension_id === shared.extension_id));

  const [definition] = await loadExtensionDefinitions([{ extension_id: 'skill-local-fixture', kind: 'skill',
    display_name: '本地 Skill', skill: { path: fixture.skillFile } }]);
  const returned = control.addLocalDefinition(definition);

  assert.deepEqual(returned, control.definitions);
  assert.equal(control.synced, false);
  assert.ok(control.definitions.some(item => item.extension_id === shared.extension_id));
  assert.ok(control.definitions.some(item => item.extension_id === 'skill-local-fixture'));
  assert.ok(control.localDefinitions.some(item => item.extension_id === 'skill-local-fixture'));
  assert.equal(control.localDefinitions.some(item => item.extension_id === shared.extension_id), false);
  assert.deepEqual(control.catalog.entries.map(item => item.extension_id).sort(),
    [definition.extension_id, fixedExtension.extension_id, shared.extension_id].sort());
  assert.deepEqual(changed.at(-1), control.definitions);
  assert.equal(extensionConfigVersion(control.localDefinitions),
    extensionConfigVersion(await loadExtensionDefinitions([fixedExtension, definition])));
});

test('skill request failure messages follow active language (zh-CN and en)', async t => {
  const fixture = await workspace(t, { skill: false });
  const fake = fakeHub([request({ request_id: 'missing-zh', path: path.join(fixture.root, 'missing-zh', 'SKILL.md') })]);
  const extensions = new ExtensionControl([]);
  extensions.configure(true, ids.hub, true);
  const control = new SkillRequestsControl();
  control.configure(true, fixture.configFile);
  await runWithLang('zh-CN', () => control.sync(syncOptions(fake.hub, control, extensions)));
  assert.equal(fake.posts[0].body.error, 'SKILL.md 不存在');

  const fakeEn = fakeHub([request({ request_id: 'missing-en', path: path.join(fixture.root, 'missing-en', 'SKILL.md') })]);
  await runWithLang('en', () => control.sync(syncOptions(fakeEn.hub, control, extensions)));
  assert.equal(fakeEn.posts[0].body.error, 'SKILL.md not found');
});
