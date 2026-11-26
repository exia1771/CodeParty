import { test } from 'node:test';
import assert from 'node:assert/strict';
import { chmod, mkdir, mkdtemp, readFile, stat, writeFile } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { detectSources, dshYaml, followRows, writeFollowPatch } from '../src/native-follow.mjs';
import { dshSection } from '../src/config.mjs';

// JSON is valid YAML: a stand-in for DSH's dialect keeps these tests dependency-free.
const json = { yaml: { load: text => JSON.parse(text), dump: value => JSON.stringify(value) }, schema: null };
const SYNTHETIC_KEY = 'SYNTHETIC_FOLLOWED_KEY_VALUE';

async function source({ credentialsMode = 0o600 } = {}) {
  const home = await mkdtemp(path.join(os.tmpdir(), 'hh-follow-source-'));
  await mkdir(path.join(home, 'profiles', 'web'), { recursive: true });
  await mkdir(path.join(home, 'profiles', 'tui'), { recursive: true });
  await writeFile(path.join(home, 'profiles', 'web', 'cordis.patch.yml'), JSON.stringify([
    { id: 'locale', config: { locale: 'zh' } },
    { id: 'llm-pi-ai', name: '@deepseek-ai/dsh-llm-pi-ai', config: { providers: { 'opencode-go': { apiKeyEnv: 'OPENCODE_GO_API_KEY', models: [{ id: 'm1' }] } } } },
    { insert: [{ id: 'mcp-local', name: '@deepseek-ai/dsh-mcp-client', config: { command: '/usr/bin/fixed' } }] },
    { id: 'agent-default-model', config: { provider: 'opencode-go', model: 'm1' } },
  ]));
  await writeFile(path.join(home, 'profiles', 'tui', 'cordis.patch.yml'), '[]');
  await writeFile(path.join(home, 'cordis.patch.yml'), JSON.stringify([{ id: 'llm-pi-ai', config: { providers: { other: { apiKeyEnv: 'OTHER_KEY' } } } }]));
  await writeFile(path.join(home, '.credentials.yaml'), JSON.stringify({ version: 1, refs: { DEEPSEEK_API_KEY: SYNTHETIC_KEY, OPENCODE_GO_API_KEY: 'SYNTHETIC_OTHER' }, records: {} }));
  await chmod(path.join(home, '.credentials.yaml'), credentialsMode);
  return home;
}

test('only provider routes and the credentials location are taken from the followed DSH setup', async () => {
  const home = await source();
  const result = await followRows({ home, profile: 'web' }, json);
  assert.deepEqual(result.rows.map(row => row.id), ['llm-pi-ai', 'llm-pi-ai'], 'profile layer, then home layer, nothing else');
  assert.deepEqual(result.providers, ['opencode-go', 'other']);
  assert.equal(result.credentials, path.join(home, '.credentials.yaml'));
  assert.equal(result.credentialState, 'ok');

  const state = await mkdtemp(path.join(os.tmpdir(), 'hh-follow-state-'));
  const written = await writeFollowPatch({ follow: { home, profile: 'web' }, executable: '/unused', stateDir: state, keyName: 'DEEPSEEK_API_KEY', dialect: json });
  const overlay = JSON.parse(await readFile(written.file, 'utf8'));
  assert.deepEqual(overlay.map(row => row.id), ['llm-pi-ai', 'llm-pi-ai', 'credentials']);
  assert.deepEqual(overlay.at(-1).config, { path: path.join(home, '.credentials.yaml') });
  assert.equal(JSON.stringify(overlay).includes('mcp-local'), false, 'extensions of the source are never carried over');
  assert.equal(JSON.stringify(overlay).includes(SYNTHETIC_KEY), false, 'the overlay names the store, it never holds a key');
  assert.equal((await stat(written.file)).mode & 0o777, 0o600);
  assert.equal(written.key, SYNTHETIC_KEY, 'the default provider key can come from the followed store');
  assert.deepEqual(written.secrets.sort(), ['SYNTHETIC_OTHER', SYNTHETIC_KEY].sort(), 'every stored value joins the receiver\'s redaction set');
  const absent = await writeFollowPatch({ follow: { home, profile: 'web' }, executable: '/unused', stateDir: state, keyName: 'NOT_STORED', dialect: json });
  assert.equal(absent.key, null);
});

test('a followed store DSH would refuse is reported instead of launched', async () => {
  const home = await source({ credentialsMode: 0o644 });
  const state = await mkdtemp(path.join(os.tmpdir(), 'hh-follow-state-'));
  // A deleted or mistyped source fails closed instead of running on the receiver's own settings.
  await assert.rejects(writeFollowPatch({ follow: { home, profile: 'renamed' }, executable: '/unused', stateDir: state, dialect: json }),
    { code: 'NATIVE_FOLLOW_UNREADABLE' });
  await assert.rejects(writeFollowPatch({ follow: { home: path.join(home, 'gone'), profile: null }, executable: '/unused', stateDir: state, dialect: json }),
    { code: 'NATIVE_FOLLOW_UNREADABLE' });
  await assert.rejects(writeFollowPatch({ follow: { home, profile: 'web' }, executable: '/unused', stateDir: state, dialect: json }),
    { code: 'NATIVE_FOLLOW_CREDENTIALS_INSECURE' });
  await writeFile(path.join(home, 'profiles', 'web', 'cordis.patch.yml'), '{ not yaml');
  await chmod(path.join(home, '.credentials.yaml'), 0o600);
  await assert.rejects(followRows({ home, profile: 'web' }, json), { code: 'NATIVE_FOLLOW_UNREADABLE' });
});

test('detection lists every profile of a local DSH home, providers first, never the receiver home', async () => {
  const home = await source();
  const receiver = await mkdtemp(path.join(os.tmpdir(), 'hh-follow-receiver-'));
  const sources = await detectSources({ executable: '/unused', receiverHome: receiver, homes: [home, receiver], dialect: json });
  assert.deepEqual(sources.map(item => item.profile), ['web', 'tui']);
  assert.deepEqual(sources[0].providers, ['opencode-go', 'other']);
  assert.equal(sources[0].credentials, 'ok');
  assert.deepEqual(sources[1].providers, ['other'], 'the home layer applies to every profile');
  assert.deepEqual(await detectSources({ executable: '/unused', receiverHome: home, homes: [home], dialect: json }), []);
});

test('following relaxes the receiver key requirement and rejects malformed sources', () => {
  const base = { dsh: { executable: '/usr/bin/dsh', home: '/tmp/hh-receiver-home' } };
  assert.throws(() => dshSection(base, {}), { code: 'CONFIG_INVALID' });
  const followed = dshSection({ ...base, native_follow: { home: '/home/u/.dsh', profile: 'web' } }, {});
  assert.deepEqual(followed.dsh.follow, { home: '/home/u/.dsh', profile: 'web' });
  assert.equal(followed.dsh.apiKeyOptional, true);
  assert.equal(followed.dsh.followDir, '/tmp/hh-receiver-home/connector-state');
  assert.throws(() => dshSection({ ...base, native_follow: { home: 'relative' } }, {}), { code: 'CONFIG_INVALID' });
  assert.throws(() => dshSection({ ...base, native_follow: { home: '/x', profile: 'Bad Name' } }, {}), { code: 'CONFIG_INVALID' });
});

const installed = process.env.DSH_EXECUTABLE ?? path.join(path.dirname(process.execPath), 'dsh');
test('the real DSH dialect keeps !!js expressions of a followed route', { skip: existsSync(installed) ? false : 'DSH is not installed next to node' }, async () => {
  const dialect = await dshYaml(installed);
  const home = await mkdtemp(path.join(os.tmpdir(), 'hh-follow-dialect-'));
  await mkdir(path.join(home, 'profiles', 'web'), { recursive: true });
  await writeFile(path.join(home, 'profiles', 'web', 'cordis.patch.yml'),
    '- id: llm-pi-ai\n  config:\n    providers:\n      fixed:\n        baseURL: !!js "process.env.FIXED_BASE"\n        apiKeyEnv: FIXED_KEY\n');
  const state = await mkdtemp(path.join(os.tmpdir(), 'hh-follow-state-'));
  const { file } = await writeFollowPatch({ follow: { home, profile: 'web' }, executable: installed, stateDir: state, dialect });
  const text = await readFile(file, 'utf8');
  assert.match(text, /!!js 'process\.env\.FIXED_BASE'|!!js "process\.env\.FIXED_BASE"|!!js process\.env\.FIXED_BASE/);
  assert.deepEqual(dialect.yaml.load(text, { schema: dialect.schema })[0].config.providers.fixed.baseURL, { __jsExpr: 'process.env.FIXED_BASE' });
});
