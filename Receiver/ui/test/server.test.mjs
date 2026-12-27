import { test } from 'node:test';
import assert from 'node:assert/strict';
import { once } from 'node:events';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { EventEmitter } from 'node:events';
import { PassThrough } from 'node:stream';
import {
  browseRootsOf, createActions, createServer, describeStatus, envNames, failureHint, maskProxy, parseDescribe, parseLoginStatus, proxyOf, settingsOf, summarizeJournal, terminalProxyOf,
  extensionsOf, extensionSecretsOf, resolveUiOptions, HEALTH_APP, CSP,
} from '../server.mjs';
import { saveBrowseRoots } from '../../common/browse-roots-cli.mjs';
import { configuredBrowseRootsState, writeEndpointProfileSnapshot } from '../../common/endpoint-profile.mjs';
import { validateSettings } from '../../common/runtime-settings.mjs';
import { extensionConfigVersion, loadExtensionDefinitions, normalizeExtensions } from '../../common/extensions.mjs';
import { reconcileNativeExtensions, settleImportedDefinitions } from '../../common/native-extensions.mjs';
import { readCustomEnvState } from '../../common/custom-env.mjs';
import { currentLang, msg, runWithLang } from '../../common/locale.mjs';
// The page's pure editor logic (TypeScript with erasable syntax only; node strips the types).
import * as browseRootsUi from '../app/src/lib/browse-roots.ts';
import * as draftUi from '../app/src/lib/draft.ts';
import * as settingsUi from '../app/src/lib/settings.ts';
import * as extensionsUi from '../app/src/lib/extensions.ts';
import * as logsUi from '../app/src/lib/logs.ts';

const DESCRIBE = [
  'hub\thttp://127.0.0.1:5617',
  'credential\t/home/u/.config/harnesshub/receiver-credential.env',
  'systemd\tyes',
  'integration\tdsh-acp\tHarnessHub DSH ACP receiver\tDEEPSEEK_API_KEY',
  'target\tdsh-acp\tharnesshub-dsh-connector\t/home/u/.config/harnesshub-dsh\t/home/u/.local/share/harnesshub-dsh\t/etc/systemd/system/harnesshub-dsh-connector.service',
  '',
].join('\n');

test('describe output parses into integrations and installed targets', () => {
  const state = parseDescribe(DESCRIBE);
  assert.equal(state.hubUrl, 'http://127.0.0.1:5617');
  assert.equal(state.systemd, true);
  assert.deepEqual(state.integrations[0].secrets, ['DEEPSEEK_API_KEY']);
  assert.equal(state.integrations[0].targets[0].service, 'harnesshub-dsh-connector');
});

test('env files yield names only', () => {
  assert.deepEqual([...envNames('DEEPSEEK_API_KEY=sk-x\nEMPTY=\n# comment\nOTHER=y\n')], ['DEEPSEEK_API_KEY', 'OTHER']);
});

test('the journal summary keeps the last event and forgets failures before a newer start', () => {
  const lines = [
    'Started harnesshub-dsh-connector.service',
    '{"ts":"1","level":"error","event":"startup-failed","code":"NETWORK","message":"0 NETWORK: fetch failed"}',
    '{"ts":"2","level":"info","event":"discovery-mode"}',
    '{"ts":"3","level":"info","event":"discovery-pending","discoveryId":"d1"}',
    '{"ts":"4","level":"info","event":"event-queued"}',
  ].join('\n');
  assert.deepEqual(summarizeJournal(lines), { last: { event: 'discovery-pending', at: '3' }, failure: null });
  const failed = summarizeJournal('{"ts":"5","level":"error","event":"startup-failed","code":"DISCOVERY_UNSUPPORTED","message":"no"}');
  assert.equal(failed.failure.code, 'DISCOVERY_UNSUPPORTED');
});

test('status lines tell the user what to do next', () => {
  const journal = event => ({ last: { event, at: 't' }, failure: null });
  assert.equal(describeStatus({ active: 'active', journal: journal('connector-started') }).tone, 'ok');
  assert.match(describeStatus({ active: 'active', journal: journal('discovery-pending') }, 'zh-CN').text, /发现好友/);
  assert.match(describeStatus({ active: 'active', journal: journal('discovery-pending') }, 'en').text, /Discover Friends/);
  assert.equal(describeStatus({ active: 'active', journal: journal('discovery-retry') }).tone, 'warn');
  const migrate = describeStatus({ active: 'failed', exitStatus: '5', journal: { last: null, failure: { code: 'CONFIG_INVALID', message: 'dsh.api_key_source "hub" is no longer supported' } } }, 'zh-CN');
  assert.equal(migrate.tone, 'error');
  assert.match(migrate.text, /一键迁移/);
  assert.match(describeStatus({ active: 'failed', exitStatus: '5', journal: { last: null, failure: { code: 'CONFIG_INVALID', message: 'dsh.api_key_source "hub" is no longer supported' } } }, 'en').text, /One-Click Migrate/);
  assert.match(describeStatus({ active: 'failed', exitStatus: '3', journal: { last: null, failure: null } }, 'zh-CN').text, /凭据/);
  assert.match(describeStatus({ active: 'failed', exitStatus: '3', journal: { last: null, failure: null } }, 'en').text, /Credential/);
  assert.equal(describeStatus({ active: 'inactive', exitStatus: '0', journal: { last: null, failure: null } }).tone, 'off');
  assert.match(failureHint({ code: 'AUTH_REQUIRED', message: 'The Hub rejected the receiver credential (TOKEN_REVOKED)' }, false, 'zh-CN'), /重新生成/);
  assert.match(failureHint({ code: 'AUTH_REQUIRED', message: 'The Hub rejected the receiver credential (TOKEN_REVOKED)' }, false, 'en'), /regenerate/);
});

test('authenticated Hub activity keeps a bounded journal from looking disconnected', () => {
  const lines = [JSON.stringify({ ts: '0', event: 'connector-started' }),
    ...Array.from({ length: 450 }, (_, i) => JSON.stringify({ ts: String(i + 1), event: 'context-refreshed' }))];
  const journal = summarizeJournal(lines.slice(-400).join('\n'));
  assert.equal(journal.last.event, 'hub-connected');
  assert.equal(describeStatus({ active: 'active', mode: 'token', journal }).tone, 'ok');
  const pending = summarizeJournal([JSON.stringify({ ts: '1', event: 'discovery-accepted' }), lines[1]].join('\n'));
  assert.equal(pending.last.event, 'hub-connected');
  const unknown = summarizeJournal(JSON.stringify({ ts: '1', event: 'event-queued' }));
  assert.equal(describeStatus({ active: 'active', mode: 'token', journal: unknown }).tone, 'wait');
});

test('routine Hub activity preserves a native warning and respects the next lifecycle event', () => {
  const entries = [{ ts: '1', event: 'native-error', kind: 'auth' },
    { ts: '2', event: 'context-refreshed' }];
  const summarize = () => summarizeJournal(entries.map(entry => JSON.stringify(entry)).join('\n'));
  assert.equal(describeStatus({ active: 'active', journal: summarize() }).tone, 'warn');
  entries.push({ ts: '3', event: 'discovery-mode' });
  assert.equal(describeStatus({ active: 'active', journal: summarize() }).tone, 'wait');
  entries.push({ ts: '4', event: 'context-refreshed' });
  assert.equal(describeStatus({ active: 'active', journal: summarize() }).tone, 'ok');
  assert.equal(describeStatus({ active: 'inactive', journal: summarize() }).tone, 'off');
});

/** A fake service.sh that records every call with its stdin. */
function recorder(dir, { fail = new Set() } = {}) {
  const calls = [];
  const describe = DESCRIBE.replaceAll('/home/u/.config/harnesshub-dsh', dir);
  return {
    calls,
    run: async (args, input) => {
      calls.push({ args, input });
      if (args[0] === 'describe') return { ok: true, code: 0, output: describe };
      const key = args.join(' ');
      return fail.has(key) ? { ok: false, code: 1, output: `错误：${key}` } : { ok: true, code: 0, output: `ok ${key}` };
    },
  };
}

test('install stores the token and secrets first, then installs with nothing on stdin', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-actions-'));
  const fake = recorder(dir);
  const actions = createActions({ run: fake.run });
  const result = await actions.install({ integration: 'dsh-acp', instance: 'work', secrets: { DEEPSEEK_API_KEY: ' sk-x ' }, token: 'tok' });
  assert.equal(result.ok, true);
  assert.deepEqual(fake.calls.filter(call => call.args[0] !== 'describe'), [
    { args: ['dsh-acp@work', 'token'], input: 'tok\n' },
    { args: ['dsh-acp@work', 'secret', 'DEEPSEEK_API_KEY'], input: 'sk-x\n' },
    { args: ['dsh-acp@work', 'install'], input: '' },
  ]);
  // Outputs never echo the secret values.
  assert.equal(result.output.includes('sk-x'), false);
});

test('a failing step stops the rest', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-actions-'));
  const fake = recorder(dir, { fail: new Set(['dsh-acp@work secret DEEPSEEK_API_KEY']) });
  const result = await createActions({ run: fake.run }).install({ integration: 'dsh-acp', instance: 'work', secrets: { DEEPSEEK_API_KEY: 'sk"x' } });
  assert.equal(result.ok, false);
  assert.equal(fake.calls.some(call => call.args[1] === 'install'), false);
});

test('inputs are validated before service.sh runs', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-actions-'));
  const fake = recorder(dir);
  const actions = createActions({ run: fake.run });
  await assert.rejects(() => actions.install({ integration: 'nope' }), { status: 400 });
  await assert.rejects(() => actions.install({ integration: 'dsh-acp', instance: 'Bad Name' }), { status: 400 });
  await assert.rejects(() => actions.install({ integration: 'dsh-acp', secrets: { OTHER_KEY: 'x' } }), { status: 400 });
  await assert.rejects(() => actions.secret({ target: 'dsh-acp', name: 'DEEPSEEK_API_KEY', value: 'a\nb' }), { status: 400 });
  await assert.rejects(() => actions.action({ target: 'dsh-acp@missing', action: 'start' }), { status: 400 });
  await assert.rejects(() => actions.action({ target: 'dsh-acp', action: 'rm -rf' }), { status: 400 });
  await assert.rejects(() => actions.action({ target: '../x', action: 'start' }), { status: 400 });
  assert.equal(fake.calls.some(call => call.args[0] !== 'describe'), false);
});

test('migration stores the key then reinstalls; uninstall --purge maps from purge', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-actions-'));
  const fake = recorder(dir);
  const actions = createActions({ run: fake.run });
  await actions.migrate({ target: 'dsh-acp', secrets: { DEEPSEEK_API_KEY: 'sk-x' } });
  await actions.action({ target: 'dsh-acp', action: 'purge' });
  assert.deepEqual(fake.calls.filter(call => call.args[0] !== 'describe').map(call => call.args), [
    ['dsh-acp', 'secret', 'DEEPSEEK_API_KEY'], ['dsh-acp', 'install'], ['dsh-acp', 'uninstall', '--purge'],
  ]);
});

test('saving the credential marks discovery instances for a manual restart instead of restarting them', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-actions-'));
  const fake = recorder(dir);
  const actions = createActions({ run: fake.run });
  const first = await actions.credential({ credential: 'hhr_x' });
  assert.deepEqual(fake.calls.filter(call => call.args[0] !== 'describe').map(call => call.args), [['credential']]);
  assert.equal(fake.calls[0].input, 'hhr_x\n');
  assert.match(first.output, /待重启|marked for restart/);
  assert.deepEqual(JSON.parse(await readFile(path.join(dir, 'restart-required.json'), 'utf8')).reason, 'credential');
  fake.calls.length = 0;
  await writeFile(path.join(dir, 'token.env'), 'HARNESSHUB_TOKEN=t\n');
  await actions.credential({ credential: 'hhr_x' });
  assert.deepEqual(fake.calls.filter(call => call.args[0] !== 'describe').map(call => call.args), [['credential']]);
});

async function listen(options = {}) {
  const { server, token } = createServer({
    port: 0, token: 'test-token',
    state: async () => ({ ok: true }),
    actions: { action: async body => ({ ok: true, output: body.action }), logs: async () => 'log' },
    ...options,
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  return { server, token, port: server.address().port };
}

function request(port, pathName, { host, token, method = 'GET', body, type } = {}) {
  return new Promise((resolve, reject) => {
    const http = import('node:http');
    http.then(({ request: send }) => {
      const req = send({ host: '127.0.0.1', port, path: pathName, method, headers: {
        Host: host ?? `127.0.0.1:${port}`, ...(token ? { 'X-UI-Token': token } : {}), ...(type ? { 'Content-Type': type } : {}),
      } }, response => {
        let text = '';
        response.on('data', chunk => { text += chunk; });
        response.on('end', () => resolve({ status: response.statusCode, headers: response.headers, text }));
      });
      req.on('error', reject);
      req.end(body);
    });
  });
}

test('the server only answers loopback hosts and token-bearing API calls', async t => {
  // createServer builds the host list from the port it is given, so bind first and recreate.
  const probe = await listen();
  const port = probe.port;
  probe.server.close();
  const { server } = createServer({ port, token: 'test-token', state: async () => ({ ok: true }), actions: { action: async body => ({ ok: true, output: body.action }) } });
  server.listen(port, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => server.close());

  const health = await request(port, '/api/health');
  assert.equal(health.status, 200);
  assert.deepEqual(JSON.parse(health.text), { app: HEALTH_APP });
  assert.equal((await request(port, '/api/health', { host: 'evil.example:80' })).status, 403);

  const page = await request(port, '/');
  assert.equal(page.status, 200);
  assert.match(page.text, /name="ui-token" content="test-token"/);
  assert.equal(page.headers['content-security-policy'], CSP);
  assert.match(CSP, /script-src 'self';/);
  assert.equal(/unsafe-inline|unsafe-eval/.test(CSP), false);
  assert.equal(page.text.includes('__UI_TOKEN__'), false);
  assert.equal(/<script(?![^>]*\bsrc=)[^>]*>/.test(page.text), false, 'the built page has no inline script');

  // Built assets: served without the token (they hold no secrets), still only for loopback hosts.
  const script = page.text.match(/src="(\/assets\/[^"]+\.js)"/)[1];
  const asset = await request(port, script);
  assert.equal(asset.status, 200);
  assert.match(asset.headers['content-type'], /javascript/);
  assert.equal((await request(port, script, { host: 'evil.example:80' })).status, 403);
  assert.equal((await request(port, '/assets/missing.js')).status, 404);
  assert.equal((await request(port, '/assets/../server.mjs')).status, 404);
  assert.equal((await request(port, '/assets/%2e%2e%2fserver.mjs')).status, 404);
  assert.equal((await request(port, '/assets/index.html')).status, 404);

  assert.equal((await request(port, '/', { host: 'evil.example:80' })).status, 403);
  assert.equal((await request(port, '/api/state', { host: `attacker.test:${port}`, token: 'test-token' })).status, 403);
  assert.equal((await request(port, '/api/state')).status, 403);
  assert.equal((await request(port, '/api/state', { token: 'wrong-token' })).status, 403);
  assert.equal((await request(port, '/api/state', { token: 'test-token' })).status, 200);
  assert.equal((await request(port, '/api/state', { host: `localhost:${port}`, token: 'test-token' })).status, 200);

  const text = await request(port, '/api/action', { method: 'POST', token: 'test-token', body: '{"target":"dsh-acp","action":"start"}', type: 'text/plain' });
  assert.equal(text.status, 400, 'a simple cross-site form post is refused');
  const posted = await request(port, '/api/action', { method: 'POST', token: 'test-token', body: '{"target":"dsh-acp","action":"start"}', type: 'application/json' });
  assert.equal(JSON.parse(posted.text).output, 'start');
});

// ----- official sign-in, proxy, experimental ------------------------------------------------
const NOTE = 'Codex app-server 是实验性接口';
const CODEX_DESCRIBE = (dir) => [
  'hub\thttp://127.0.0.1:5617',
  'credential\t/home/u/.config/harnesshub/receiver-credential.env',
  'systemd\tyes',
  `integration\tcodex-app-server\tHarnessHub Codex app-server receiver\t\tdevice browser api_key\tCODEX_BIN\t${NOTE}`,
  `target\tcodex-app-server@win\tharnesshub-codex-app-server-win\t${dir}\t${dir}/data\t${dir}/unit.service`,
  '',
].join('\n');
const WIN_EXE = '/mnt/c/Users/u/AppData/Local/OpenAI/Codex/bin/abc/codex.exe';

function codexRecorder(dir) {
  const calls = [];
  return {
    calls,
    run: async (args, input, options) => {
      calls.push({ args, input, bin: options?.env?.CODEX_BIN });
      if (args[0] === 'describe') return { ok: true, code: 0, output: CODEX_DESCRIBE(dir) };
      if (args[1] === 'candidates') return { ok: true, code: 0, output: `/usr/bin/codex\tWSL 里的 Codex\n${WIN_EXE}\tWindows 桌面端的 Codex\n/opt/node_modules/@deepseek-ai/dsh/lib/bin.js\tDSH\n` };
      return { ok: true, code: 0, output: `ok ${args.join(' ')}` };
    },
  };
}

/** A child process stand-in for a sign-in that the test drives by hand. */
function fakeChild() {
  const child = new EventEmitter();
  child.stdout = new PassThrough();
  child.stderr = new PassThrough();
  child.pid = 999999;
  child.kill = () => { child.killed = true; setImmediate(() => child.emit('close', null)); };
  return child;
}

test('describe carries sign-in methods, the executable variable and the experimental note', () => {
  const [integration] = parseDescribe(CODEX_DESCRIBE('/c')).integrations;
  assert.deepEqual(integration.login, ['device', 'browser', 'api_key']);
  assert.equal(integration.binVar, 'CODEX_BIN');
  assert.equal(integration.experimental, NOTE);
  assert.deepEqual(integration.secrets, []);
  const [dsh] = parseDescribe(DESCRIBE).integrations;
  assert.deepEqual(dsh.login, []);
  assert.equal(dsh.experimental, null);
});

test('a Harness that is not signed in is told apart from a rejected Hub token', () => {
  assert.match(runWithLang('zh-CN', () => failureHint({ code: 'CODEX_AUTH_REQUIRED', message: '' })), /登录/);
  assert.match(runWithLang('en', () => failureHint({ code: 'CODEX_AUTH_REQUIRED', message: '' })), /sign in/i);
  assert.match(runWithLang('zh-CN', () => failureHint({ code: 'AUTH_REQUIRED', message: '' })), /接入 Token/);
  assert.match(runWithLang('en', () => failureHint({ code: 'AUTH_REQUIRED', message: '' })), /access token/i);
  assert.match(runWithLang('zh-CN', () => failureHint({ code: 'DISCOVERY_CONFLICT', message: '' })), /删除这位好友/);
  assert.match(runWithLang('en', () => failureHint({ code: 'DISCOVERY_CONFLICT', message: '' })), /delete the friend/i);
  const failure = { code: 'MINIMAX_AUTH_REQUIRED', message: 'MiniMax Code authentication required.' };
  assert.match(failureHint(failure, false, 'zh-CN'), /MiniMax 登录/);
  assert.match(failureHint({ ...failure, code: 'AUTH_REQUIRED' }, false, 'zh-CN'), /MiniMax 登录/);
  const journal = summarizeJournal(JSON.stringify({ ts: '2026-12-12T09:00:00Z', event: 'harness-auth-required', code: failure.code }));
  assert.equal(journal.failure.code, failure.code);
  assert.match(describeStatus({ active: 'failed', journal, minimaxLoginPending: true }, 'zh-CN').text, /重启该接收端后生效/);
});

test('sign-in status and proxy are read without exposing secrets', () => {
  assert.deepEqual(parseLoginStatus('signed_in\tChatGPT 账号\n'), { state: 'signed_in', summary: 'ChatGPT 账号' });
  assert.deepEqual(parseLoginStatus('signed_out\t未登录'), { state: 'signed_out', summary: '未登录' });
  assert.equal(parseLoginStatus('错误：x').state, 'unknown');
  assert.equal(maskProxy('http://user:secret@127.0.0.1:7890'), 'http://***@127.0.0.1:7890');
  assert.equal(maskProxy('http://tok3n@proxy:8080'), 'http://***@proxy:8080', 'a bare token is user-info too');
  assert.equal(maskProxy('socks5h://127.0.0.1:1080'), 'socks5h://127.0.0.1:1080');
  const proxy = proxyOf('HTTPS_PROXY=http://user:secret@127.0.0.1:7890\nNO_PROXY=127.0.0.1,localhost\n');
  assert.deepEqual(proxy, { url: 'http://***@127.0.0.1:7890', noProxy: '127.0.0.1,localhost' });
  assert.equal(proxyOf(''), null);
});

test('an experimental install needs the confirmation and passes it on; the executable must be a listed one', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-codex-'));
  const fake = codexRecorder(dir);
  const actions = createActions({ run: fake.run, env: { HARNESSHUB_UPDATE_STATE_DIR: dir } });
  await assert.rejects(() => actions.install({ integration: 'codex-app-server', instance: 'win' }), { status: 400 });
  await assert.rejects(() => actions.install({ integration: 'codex-app-server', instance: 'x', acceptExperimental: true, bin: '/tmp/evil' }), { status: 400 });
  assert.equal(fake.calls.some(call => call.args[1] === 'install'), false);
  const result = await actions.install({ integration: 'codex-app-server', instance: 'two', acceptExperimental: true, bin: WIN_EXE });
  assert.equal(result.ok, true);
  const install = fake.calls.find(call => call.args[1] === 'install');
  assert.deepEqual(install.args, ['codex-app-server@two', 'install', '--accept-experimental']);
  assert.equal(install.bin, WIN_EXE);
  assert.deepEqual((await actions.candidates('codex-app-server')).map(item => item.path), ['/usr/bin/codex', WIN_EXE]);
});

test('the proxy is set through stdin and can be cleared', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-codex-'));
  const fake = codexRecorder(dir);
  const actions = createActions({ run: fake.run });
  await actions.proxy({ target: 'codex-app-server@win', url: 'http://u:p@127.0.0.1:7890', noProxy: 'corp.internal' });
  await actions.proxy({ target: 'codex-app-server@win', clear: true });
  await assert.rejects(() => actions.proxy({ target: 'codex-app-server@win', url: 'http://a\nb' }), { status: 400 });
  const calls = fake.calls.filter(call => call.args[1] === 'proxy');
  assert.deepEqual(calls.map(call => [call.args.slice(1), call.input]), [
    [['proxy', 'set'], 'http://u:p@127.0.0.1:7890\ncorp.internal\n'],
    [['proxy', 'clear'], ''],
  ]);
});

test('model settings go through the installed instance CLI without starting or restarting it', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-settings-'));
  const fake = codexRecorder(dir);
  const actions = createActions({ run: fake.run });
  const settings = { model: 'fixed-model', reasoning_effort: 'high' };
  assert.equal((await actions.settings({ target: 'codex-app-server@win', settings })).ok, true);
  const calls = fake.calls.filter(call => call.args[0] !== 'describe');
  assert.deepEqual(calls.map(call => call.args), [['codex-app-server@win', 'settings', 'set']]);
  assert.deepEqual(JSON.parse(calls[0].input), settings);
  await assert.rejects(() => actions.settings({ target: 'codex-app-server@missing', settings }), { status: 400 });
  await assert.rejects(() => actions.settings({ target: 'codex-app-server@win', settings: { ...settings, extra: true } }), { status: 400 });
  const version = settingsOf({ codex: {} }).version;
  // Claude Code installs keep their settings under `claude` (claude-code/service.conf INTEGRATION_SETTINGS_SECTION).
  assert.deepEqual({ ...settingsOf({ claude: { model: 'sonnet', reasoning_effort: null } }), version: undefined },
    { section: 'claude', model: 'sonnet', reasoning_effort: null, version: undefined });
  // Antigravity installs keep their settings under `antigravity` (antigravity/service.conf INTEGRATION_SETTINGS_SECTION).
  assert.deepEqual({ ...settingsOf({ antigravity: { model: 'gemini-3.8-flash', reasoning_effort: 'high' } }), version: undefined },
    { section: 'antigravity', model: 'gemini-3.8-flash', reasoning_effort: 'high', version: undefined });
  // The runtime-config registration's section wins over the legacy sniff order
  // (MiniMax Code registers `minimax` while its program harness is `mcode`).
  assert.deepEqual({ ...settingsOf({ codex: { model: 'legacy' }, antigravity: { model: 'registered', reasoning_effort: 'high' } }, 'antigravity'), version: undefined },
    { section: 'antigravity', model: 'registered', reasoning_effort: 'high', version: undefined });
  await actions.settings({ target: 'codex-app-server@win', settings, expectedVersion: version });
  assert.deepEqual(fake.calls.at(-1).args, ['codex-app-server@win', 'settings', 'set', version]);
  await assert.rejects(() => actions.settings({ target: 'codex-app-server@win', settings, expectedVersion: 'invalid' }), { status: 400 });
});

test('MiniMax model settings expose the default context window and round-trip the native choice', () => {
  const settings = settingsOf({ minimax: {} }, 'minimax');
  const form = settingsUi.settingsToForm(settings);
  assert.equal(form.contextWindowTokens, 1_000_000);
  for (const value of [400_000, null]) {
    const json = settingsUi.settingsToJson({ ...form, contextWindowTokens: value });
    const parsed = settingsUi.jsonToSettingsForm(json, 'minimax');
    const payload = validateSettings(settingsUi.formToSettings(parsed.form), 'minimax');
    const saved = settingsOf({ minimax: payload }, 'minimax');
    assert.equal(settingsUi.settingsToForm(saved).contextWindowTokens, value);
  }
});

test('Codex context limits validate and round-trip through the model settings form', () => {
  const defaults = settingsOf({ codex: {} }, 'codex');
  const form = settingsUi.settingsToForm(defaults);
  assert.equal(form.contextWindowTokens, undefined);
  assert.equal(form.autoCompactTokenLimit, undefined);
  const edited = { ...form, contextWindowTokens: 872_000, autoCompactTokenLimit: 750_000 };
  const parsed = settingsUi.jsonToSettingsForm(settingsUi.settingsToJson(edited), 'codex');
  const payload = validateSettings(settingsUi.formToSettings(parsed.form), 'codex');
  assert.equal(payload.context_window_tokens, 872_000);
  assert.equal(payload.auto_compact_token_limit, 750_000);
  assert.equal(settingsUi.settingsToForm(settingsOf({ codex: payload })).autoCompactTokenLimit, 750_000);
  assert.equal(settingsUi.formToSettings({ ...edited, autoCompactTokenLimit: null }).auto_compact_token_limit, null);
  assert.equal(settingsUi.settingsProblems({ ...edited, autoCompactTokenLimit: 1.5 }).length, 1);
  assert.ok(settingsUi.jsonToSettingsForm('{"auto_compact_token_limit":0}', 'codex').error);
});

test('model rows preserve local limits through JSON, import and initial model references', () => {
  for (const section of ['codex', 'minimax']) {
    const row = { model_id: 'm', reasoning_efforts: ['high'], context_window_tokens: 400_000,
      ...(section === 'codex' ? { auto_compact_token_limit: 350_000 } : {}) };
    const form = settingsUi.settingsToForm(settingsOf({ [section]: { model: 'm' }, models: [row] }, section));
    const updated = settingsUi.mergeImported(form, [{ model_id: 'm', reasoning_efforts: ['low'] }],
      { selected: [settingsUi.modelImportKey(row, false)], overwrite: true }).form;
    const parsed = settingsUi.jsonToSettingsForm(settingsUi.settingsToJson(updated), section);
    assert.deepEqual(validateSettings(settingsUi.formToSettings(parsed.form), section).models, [{ ...row, reasoning_efforts: ['low'] }]);
    assert.equal(settingsUi.modelLimits(parsed.form, parsed.form.models[0]).window, 400_000);
    parsed.form.models[0].contextWindowTokens = null;
    assert.equal(settingsUi.modelLimits(parsed.form, parsed.form.models[0]).window, null);
    parsed.form.models[0].contextWindowTokens = 0;
    assert.ok(settingsUi.settingsProblems(parsed.form).length);
    assert.ok(settingsUi.jsonToSettingsForm(settingsUi.settingsToJson(parsed.form), section).error);
  }
});

test('a legal full Unicode model directory crosses the authenticated HTTP body boundary', async t => {
  const probe = await listen();
  const port = probe.port;
  await new Promise(resolve => probe.server.close(resolve));
  let received;
  const { server } = createServer({ port, token: 'test-token', state: async () => ({}),
    actions: { settings: async body => { received = body; return { ok: true }; } } });
  server.listen(port, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => server.close());
  const settings = { model: null, reasoning_effort: null, models: Array.from({ length: 32 }, (_, index) => ({
    model_id: `${index}${'模'.repeat(510)}`, reasoning_efforts: Array.from({ length: 16 }, (_, level) => `${level}${'级'.repeat(62)}`) })),
    prices: Array.from({ length: 32 }, (_, index) => ({ model_id: `${index}${'模'.repeat(510)}`, currency: 'USD',
      input_per_million: '999999999999999999.999999', output_per_million: '999999999999999999.999999',
      cache_read_per_million: '999999999999999999.999999', cache_write_per_million: '999999999999999999.999999' })) };
  const body = JSON.stringify({ target: 'codex-app-server', settings });
  assert.ok(Buffer.byteLength(body) > 64 * 1024 && Buffer.byteLength(body) < 256 * 1024);
  const response = await request(port, '/api/settings', { method: 'POST', token: 'test-token', type: 'application/json', body });
  assert.equal(response.status, 200);
  assert.deepEqual(received.settings, settings);
});

test('settings draft follows clean external changes, keeps drafts on conflict, blocks stale saves and resets after its own save', () => {
  const price = { model_id: 'priced-model', currency: 'USD', input_per_million: '1.25', output_per_million: '2', cache_read_per_million: '0', cache_write_per_million: null };
  const initial = { section: 'codex', model: 'initial-default', reasoning_effort: null, models: [{ model_id: 'initial-model', reasoning_efforts: [] }], prices: [price], version: 'a'.repeat(64) };
  const saved = { section: 'codex', model: 'saved-default', reasoning_effort: null, models: [{ model_id: 'saved-model', reasoning_efforts: ['high'] }], prices: [{ ...price, currency: 'CNY' }], version: 'b'.repeat(64) };
  const kind = settingsUi.settingsKind;
  let draft = draftUi.createDraft(kind, initial);
  assert.equal(draft.form.models[0].noEffort, true);
  draft = draftUi.syncDraft(kind, draft, { ...initial, model: 'external-default', version: 'c'.repeat(64) });
  assert.equal(draft.form.model, 'external-default', 'clean editor failed to follow external changes');
  const edited = { ...draft.form, model: 'draft', prices: draft.form.prices.map(row => ({ ...row, amounts: { ...row.amounts, input_per_million: '99' } })) };
  draft = draftUi.editDraft(draft, edited);
  draft = draftUi.syncDraft(kind, draft, initial);
  assert.equal(draft.form.model, 'draft');
  assert.equal(draft.form.prices[0].amounts.input_per_million, '99', 'external refresh discarded price draft');
  assert.equal(draft.conflict, true);
  assert.equal(draftUi.canSave(draft), false, 'stale draft could be submitted');
  draft = draftUi.reloadDraft(kind, draft);
  assert.equal(draft.form.model, 'initial-default');
  assert.equal(draft.form.prices[0].amounts.input_per_million, '1.25');
  assert.equal(draft.form.prices[0].amounts.cache_write_per_million, '');
  assert.equal(draftUi.canSave(draft), true);
  draft = draftUi.editDraft(draft, { ...draft.form, prices: draft.form.prices.map(row => ({ ...row, currency: 'usd' })) });
  const payload = settingsUi.formToSettings(draft.form);
  assert.equal(draft.baseline, initial.version, 'save must carry the version the draft started from');
  assert.deepEqual(payload.prices, [price]);
  assert.deepEqual(validateSettings(payload, 'codex').prices, [price], 'page payload must pass the server validator');
  draft = draftUi.beginSave(draft);
  draft = draftUi.syncDraft(kind, draft, saved); // the page's own post-save refresh
  draft = draftUi.endSave(kind, draft, true);
  assert.equal(draft.baseline, saved.version);
  assert.equal(draft.form.model, 'saved-default');
  assert.equal(draft.form.prices[0].currency, 'CNY');
  assert.equal(draft.conflict, false, 'own post-save refresh was misclassified as an external conflict');
  assert.equal(draft.dirty, false);
  // A save whose refresh was never seen cannot be followed by another possibly stale save.
  const unseen = draftUi.endSave(kind, draftUi.beginSave(draftUi.editDraft(draft, { ...draft.form, model: 'x' })), true);
  assert.equal(unseen.conflict, true);
  // A failed save keeps the draft but still notices a change that arrived meanwhile.
  let failing = draftUi.beginSave(draftUi.editDraft(draft, { ...draft.form, model: 'y' }));
  failing = draftUi.syncDraft(kind, failing, { ...saved, version: 'd'.repeat(64) });
  failing = draftUi.endSave(kind, failing, false);
  assert.equal(failing.form.model, 'y');
  assert.equal(failing.conflict, true);
});

test('settings form checks problems before saving and round-trips through raw JSON', () => {
  const form = settingsUi.settingsToForm({ section: 'dsh', model: null, reasoning_effort: '', version: 'a'.repeat(64),
    models: [{ model_id: '["deepseek","v4"]', reasoning_efforts: ['', 'high'] }], prices: [] });
  assert.equal(form.effort, '');
  assert.equal(settingsUi.formToSettings({ ...form, effort: null }).reasoning_effort, null);
  assert.deepEqual(settingsUi.modelEfforts(settingsUi.formToSettings(form).models, true).get('["deepseek","v4"]'), ['', 'high']);
  assert.deepEqual(settingsUi.settingsProblems(form), []);
  const broken = { ...form,
    models: [...form.models, { ...form.models[0], key: 'k2', efforts: [] }],
    prices: [{ key: 'p', model_id: 'm', currency: 'us', amounts: { input_per_million: '-1', output_per_million: '1.1234567', cache_read_per_million: '', cache_write_per_million: '0' } }] };
  const messages = settingsUi.settingsProblems(broken, 'zh-CN').map(item => item.message).join('\n');
  assert.match(messages, /重复/);
  assert.match(messages, /至少勾选一个级别/);
  assert.match(messages, /币种/);
  assert.match(messages, /输入单价/);
  assert.match(messages, /输出单价/);
  const messagesEn = settingsUi.settingsProblems(broken, 'en').map(item => item.message).join('\n');
  assert.match(messagesEn, /Duplicates row/);
  assert.match(messagesEn, /at least one effort level/i);
  assert.match(messagesEn, /Currency must be/);
  assert.match(messagesEn, /Input/);
  assert.match(messagesEn, /Output/);
  const json = settingsUi.settingsToJson(form);
  const parsed = settingsUi.jsonToSettingsForm(json, 'dsh');
  assert.deepEqual(settingsUi.formToSettings(parsed.form), settingsUi.formToSettings(form));
  assert.equal(validateSettings(settingsUi.formToSettings(parsed.form), 'dsh').reasoning_effort, '');
  assert.match(settingsUi.jsonToSettingsForm('{', 'dsh', 'zh-CN').error, /JSON/);
  assert.match(settingsUi.jsonToSettingsForm('{"model":null,"extra":1}', 'dsh', 'zh-CN').error, /extra/);
  assert.match(settingsUi.jsonToSettingsForm('{', 'dsh', 'en').error, /JSON/);
  assert.match(settingsUi.jsonToSettingsForm('{"model":null,"extra":1}', 'dsh', 'en').error, /extra/);
  assert.deepEqual(settingsUi.unpricedModels(form), ['["deepseek","v4"]']);
});

test('settings editor preserves optional providers and permits same model under different providers', () => {
  const models = [{ provider: 'alpha', model_id: 'same', reasoning_efforts: [] },
    { provider: 'beta', model_id: 'same', reasoning_efforts: ['high'] }, { model_id: 'same', reasoning_efforts: [] }];
  const form = settingsUi.settingsToForm({ section: 'codex', model: null, reasoning_effort: null, models });
  assert.deepEqual(settingsUi.settingsProblems(form), []);
  assert.deepEqual(settingsUi.unpricedModels(form), ['same']);
  const parsed = settingsUi.jsonToSettingsForm(settingsUi.settingsToJson(form), 'codex');
  assert.deepEqual(settingsUi.formToSettings(parsed.form).models, models);
  assert.deepEqual(validateSettings(settingsUi.formToSettings(parsed.form), 'codex').models.map(item => item.provider), [undefined, 'alpha', 'beta']);
  form.models[1].provider = 'alpha';
  assert.match(settingsUi.settingsProblems(form, 'zh-CN').map(item => item.message).join(), /重复/);
  assert.match(settingsUi.settingsProblems(form, 'en').map(item => item.message).join(), /Duplicates row/);
  form.models[1].provider = 'x\n';
  assert.match(settingsUi.settingsProblems(form, 'zh-CN').map(item => item.message).join(), /Provider/);
  assert.match(settingsUi.settingsProblems(form, 'en').map(item => item.message).join(), /Provider/);
});

test('native settings failure is visible while the service is still active', () => {
  const journal = summarizeJournal('{"ts":"2026-10-31T00:00:00Z","event":"session-settings-failed","code":"RUNTIME_SETTINGS_INVALID"}');
  const statusZh = describeStatus({ active: 'active', sub: 'running', exitStatus: '0', journal, mode: 'discovery' }, 'zh-CN');
  assert.equal(statusZh.tone, 'warn');
  assert.match(statusZh.text, /修正模型设置并重启/);
  assert.match(statusZh.text, /新开会话/);
  const statusEn = describeStatus({ active: 'active', sub: 'running', exitStatus: '0', journal, mode: 'discovery' }, 'en');
  assert.equal(statusEn.tone, 'warn');
  assert.match(statusEn.text, /fix model settings, restart/);
  assert.match(statusEn.text, /New Session/);
});

test('extension editor keeps drafts on external updates and saves through the authenticated CLI without restart', async () => {
  const definitions = [{ extension_id: 'fixture.docs', kind: 'mcp', display_name: 'Fixed docs',
    mcp: { transport: 'http', url: 'https://example.invalid/mcp', headers_env: {}, bearer_token_env: 'FIXTURE_TOKEN' } }];
  const local = extensionsOf({ codex: {}, extensions: definitions });
  // Claude Code verifies exclusive loading per session, so its catalog is exclusive like Codex.
  assert.equal(extensionsOf({ claude: {}, extensions: definitions }).exclusive, true);
  // MiniMax keeps a local MCP catalog but has no verified per-session native isolation yet.
  assert.equal(extensionsOf({ minimax: {}, extensions: definitions }).exclusive, false);
  assert.equal(extensionsOf({ minimax: {}, extensions: definitions }).definitions.length, 1);
  assert.equal(extensionsOf({ claude: {}, extensions: definitions }).version, local.version);
  assert.equal(JSON.stringify(local).includes('FIXTURE_TOKEN'), true, 'local editor needs variable names, never values');
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-extensions-'));
  const fake = recorder(dir), actions = createActions({ run: fake.run });
  await actions.extensions({ target: 'dsh-acp', definitions, expectedVersion: local.version });
  const writes = fake.calls.filter(call => call.args[1] === 'extensions');
  assert.equal(writes.length, 1);
  assert.deepEqual(writes[0].args, ['dsh-acp', 'extensions', 'set', local.version]);
  assert.equal(fake.calls.some(call => ['restart', 'start'].includes(call.args[1])), false);
  await assert.rejects(actions.extensions({ target: 'dsh-acp', definitions, expectedVersion: local.version + '\n' }), { status: 400 });
  const kind = extensionsUi.extensionsKind;
  const saved = { ...local, version: 'c'.repeat(64) };
  let draft = draftUi.createDraft(kind, local);
  draft = draftUi.editDraft(draft, { rows: draft.form.rows.map(row => ({ ...row, display_name: 'Draft name' })) });
  draft = draftUi.syncDraft(kind, draft, { ...local, version: 'b'.repeat(64) });
  assert.equal(draft.form.rows[0].display_name, 'Draft name');
  assert.equal(draftUi.canSave(draft), false);
  draft = draftUi.createDraft(kind, local);
  assert.equal(draftUi.canSave(draft), true);
  const sent = extensionsUi.formToDefinitions(draft.form);
  assert.equal(draft.baseline, local.version);
  assert.equal(sent[0].mcp.bearer_token_env, 'FIXTURE_TOKEN');
  assert.deepEqual(normalizeExtensions(sent), local.definitions, 'form round trip changed the definition');
  draft = draftUi.endSave(kind, draftUi.syncDraft(kind, draftUi.beginSave(draft), saved), true);
  assert.equal(draft.baseline, saved.version);
  assert.equal(draft.conflict, false);
});

test('extension form validates rows like the server and round-trips stdio, skill and JSON definitions', () => {
  const definitions = [
    { extension_id: 'tool', display_name: 'Tool', kind: 'mcp', mcp: { transport: 'stdio', command: '/usr/bin/tool', args: ['--a', 'b c'], env: { KEY: 'TOOL_KEY' } } },
    { extension_id: 'notes', display_name: 'Notes', kind: 'skill', description: 'Fixed', skill: { path: '/home/u/skills/notes/SKILL.md' } },
  ];
  const form = extensionsUi.extensionsToForm({ definitions, version: 'a'.repeat(64) });
  assert.equal(extensionsUi.extensionProblems(form).size, 0);
  assert.deepEqual(normalizeExtensions(extensionsUi.formToDefinitions(form)), normalizeExtensions(definitions));
  const parsed = extensionsUi.jsonToExtensionsForm(JSON.stringify(definitions));
  assert.deepEqual(extensionsUi.formToDefinitions(parsed.form), extensionsUi.formToDefinitions(form));
  assert.match(extensionsUi.jsonToExtensionsForm('{}', 'zh-CN').error, /数组/);
  assert.match(extensionsUi.jsonToExtensionsForm('{}', 'en').error, /array/);
  const bad = { rows: [
    { ...form.rows[1], skillPath: 'relative/SKILL.md' },
    { ...extensionsUi.newExtensionRow('mcp'), extension_id: 'hub', display_name: 'X', url: 'https://u:p@example.invalid/mcp',
      headers: [{ key: 'h', name: 'X-Key', value: 'not a name' }] },
  ] };
  const problemsZh = [...extensionsUi.extensionProblems(bad, 'zh-CN').values()].flat().join('\n');
  assert.match(problemsZh, /Skill 目录或 SKILL\.md 要写绝对路径/);
  assert.match(problemsZh, /保留名/);
  assert.match(problemsZh, /账号/);
  assert.match(problemsZh, /环境变量名/);
  const problemsEn = [...extensionsUi.extensionProblems(bad, 'en').values()].flat().join('\n');
  assert.match(problemsEn, /Skill directory or SKILL\.md must be an absolute path/);
  assert.match(problemsEn, /reserved/);
  assert.match(problemsEn, /credentials/);
  assert.match(problemsEn, /env variable name/);
  const shared = { version: 'a'.repeat(64), bindings: { keep: '/opt/keep', gone: '/opt/old' }, entries: [
    { mcp_id: 'gone', display_name: 'Gone', mcp: { transport: 'stdio', command: null } },
    { mcp_id: 'new', display_name: 'New', mcp: { transport: 'stdio', command: null } },
    { mcp_id: 'web', display_name: 'Web', mcp: { transport: 'http', url: 'https://example.invalid' } },
  ] };
  assert.deepEqual(extensionsUi.bindingsToSave(shared, { bindings: { gone: '  ', new: '/opt/new', web: '/ignored' } }), { keep: '/opt/keep', new: '/opt/new' });
});

test('log lines from journalctl are split into time, level, event and fields', () => {
  const lines = logsUi.parseLogs([
    '2026-11-07T10:00:01+0800 host node[1]: {"ts":"2026-11-07T02:00:01.000Z","level":"error","event":"startup-failed","code":"NETWORK"}',
    '2026-11-07T10:00:02+0800 host systemd[1]: Started fixed.service.',
    '-- Boot abc --',
  ].join('\n'));
  assert.equal(lines.length, 2);
  assert.deepEqual([lines[0].time, lines[0].level, lines[0].event, lines[0].fields], ['10:00:01', 'error', 'startup-failed', [['code', 'NETWORK']]]);
  assert.equal(lines[1].level, 'plain');
  assert.equal(logsUi.matchesFilter(lines[0], 'network', new Set(['error'])), true);
  assert.equal(logsUi.matchesFilter(lines[0], '', new Set(['info'])), false);
});

test('only registered extension credential references can use the local secret action; no value is returned', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-extension-secrets-'));
  const definition = { extension_id: 'fixed', kind: 'mcp', display_name: 'Fixed', mcp: {
    transport: 'http', url: 'https://example.invalid/mcp', bearer_token_env: 'FIXTURE_MCP_KEY' } };
  await writeFile(path.join(dir, 'config.json'), JSON.stringify({ codex: {}, extensions: [definition] }));
  const fake = recorder(dir), actions = createActions({ run: fake.run });
  assert.deepEqual(extensionSecretsOf({ extensions: [definition] }), ['FIXTURE_MCP_KEY']);
  assert.deepEqual(extensionSecretsOf({ hub: { token_env: 'FIXTURE_MCP_KEY' }, extensions: [definition] }), []);
  const result = await actions.secret({ target: 'dsh-acp', name: 'FIXTURE_MCP_KEY', value: 'SYNTHETIC_EXTENSION_SECRET' });
  assert.equal(result.ok, true);
  assert.equal(result.output.includes('SYNTHETIC_EXTENSION_SECRET'), false);
  const stored = await readFile(path.join(dir, 'custom-env.env'), 'utf8');
  assert.match(stored, /FIXTURE_MCP_KEY=SYNTHETIC_EXTENSION_SECRET/);
  assert.equal(fake.calls.some(call => call.args[1] === 'secret'), false, 'the key is saved through the shared env source, not service stdin');
  await assert.rejects(actions.secret({ target: 'dsh-acp', name: 'UNREGISTERED_KEY', value: 'SYNTHETIC_EXTENSION_SECRET' }), { status: 400 });
  await assert.rejects(actions.secret({ target: 'dsh-acp', name: 'HARNESSHUB_TOKEN', value: 'SYNTHETIC_EXTENSION_SECRET' }), { status: 400 });
  await writeFile(path.join(dir, 'config.json'), JSON.stringify({ codex: {}, extensions: [] }));
  await assert.rejects(actions.secret({ target: 'dsh-acp', name: 'FIXTURE_MCP_KEY', value: 'SYNTHETIC_EXTENSION_SECRET' }), { status: 400 });
});

test('global environment saves once at the receiver root and marks every instance for a manual restart', async () => {
  const root = await mkdtemp(path.join(tmpdir(), 'ui-global-env-'));
  const configDir = path.join(root, 'dsh-acp', 'config');
  const calls = [];
  const actions = createActions({
    env: { ...process.env, HARNESSHUB_RECEIVER_HOME: root },
    platform: 'linux',
    run: async (args, input) => {
      calls.push({ args, input });
      if (args[0] === 'describe') {
        return { ok: true, output: [
          'hub\thttp://127.0.0.1:5617',
          'credential\t' + path.join(root, 'receiver-credential.env'),
          'systemd\tno',
          'integration\tdsh-acp\tDSH\tDEEPSEEK_API_KEY\t\t\t\t',
          `target\tdsh-acp\tharnesshub-dsh\t${configDir}\t${path.join(root, 'dsh-acp', 'data')}\t`,
        ].join('\n') };
      }
      return { ok: true, output: 'ok' };
    },
  });
  const saved = await actions.customEnv({
    scope: 'global',
    target: 'dsh-acp',
    expectedVersion: '0'.repeat(64),
    entries: [{ name: 'GLOBAL_FLAG', secret: false, value: '1' }],
  });
  assert.equal(saved.ok, true);
  assert.match(await readFile(path.join(root, 'custom-env.env'), 'utf8'), /GLOBAL_FLAG=1/);
  assert.equal(JSON.parse(await readFile(path.join(configDir, 'restart-required.json'), 'utf8')).reason, 'env');
  assert.equal(calls.some(call => call.args[1] === 'env'), false, 'global saves do not go through per-instance stdin');
});

test('shared MCP binding edits only send local commands through the existing CLI with a CAS version', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-shared-bindings-'));
  const fake = recorder(dir), actions = createActions({ run: fake.run });
  const id = '00000000-0000-4000-8000-000000000001', bindings = { [id]: path.join(dir, 'fixed-server') };
  const version = 'a'.repeat(64);
  await actions.sharedBindings({ target: 'dsh-acp', bindings, expectedVersion: version });
  assert.deepEqual(fake.calls.at(-1).args, ['dsh-acp', 'extensions', 'bindings-set', version]);
  assert.deepEqual(JSON.parse(fake.calls.at(-1).input), bindings);
  assert.equal(fake.calls.some(call => ['start', 'restart'].includes(call.args[1])), false);
  await assert.rejects(actions.sharedBindings({ target: 'dsh-acp', bindings: { [id]: 'relative' }, expectedVersion: version }));
});

test('an API key sign-in goes on stdin; a device sign-in runs as a job the page follows and can cancel', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-codex-'));
  const fake = codexRecorder(dir);
  const started = [];
  const actions = createActions({ run: fake.run, start: args => { const child = fakeChild(); started.push({ args, child }); return child; } });
  await assert.rejects(() => actions.login({ target: 'codex-app-server@win', method: 'password' }), { status: 400 });
  await actions.login({ target: 'codex-app-server@win', method: 'api_key', key: ' sk-test ' });
  assert.deepEqual(fake.calls.find(call => call.args[1] === 'login').input, 'sk-test\n');

  const first = await actions.login({ target: 'codex-app-server@win', method: 'device' });
  assert.equal(started.length, 1);
  assert.deepEqual(started[0].args, ['codex-app-server@win', 'login', 'device']);
  const again = await actions.login({ target: 'codex-app-server@win', method: 'device' });
  assert.equal(again.job, first.job, 'one sign-in per instance');
  await assert.rejects(() => actions.login({ target: 'codex-app-server@win', method: 'api_key', key: 'sk-x' }), { status: 400 }, 'no API key sign-in while another runs');
  started[0].child.stdout.write('1. Open \u001b[94mhttps://auth.openai.com/codex/device\u001b[0m\r\n2. Code \u001b[94mABCD-12345\u001b[0m\n');
  await new Promise(resolve => setImmediate(resolve));
  const progress = actions.loginProgress(first.job);
  assert.equal(progress.done, false);
  assert.equal(progress.output, '1. Open https://auth.openai.com/codex/device\n2. Code ABCD-12345\n');
  started[0].child.emit('close', 0);
  assert.deepEqual({ done: actions.loginProgress(first.job).done, ok: actions.loginProgress(first.job).ok }, { done: true, ok: true });

  const second = await runWithLang('zh-CN', () => actions.login({ target: 'codex-app-server@win', method: 'browser' }));
  assert.notEqual(second.job, first.job);
  runWithLang('zh-CN', () => actions.loginCancel({ job: second.job }));
  const cancelled = actions.loginProgress(second.job);
  assert.equal(cancelled.done, true);
  assert.equal(cancelled.ok, false);
  assert.match(cancelled.output, /已取消/);
  assert.equal(started[1].child.killed, true);

  // Shutting the page down stops what is still running.
  await new Promise(resolve => setImmediate(resolve));
  await actions.login({ target: 'codex-app-server@win', method: 'device' });
  actions.stopLogins();
  assert.equal(started[2].child.killed, true);
});

test('a sign-in nobody finishes stops at the timeout', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-codex-'));
  const child = fakeChild();
  const actions = createActions({ run: codexRecorder(dir).run, start: () => child, loginTimeoutMs: 30 });
  const { job } = await runWithLang('zh-CN', () => actions.login({ target: 'codex-app-server@win', method: 'device' }));
  await new Promise(resolve => setTimeout(resolve, 80));
  const progress = actions.loginProgress(job);
  assert.equal(progress.done, true);
  assert.match(progress.output, /超时/);

  const enChild = fakeChild();
  const enActions = createActions({ run: codexRecorder(dir).run, start: () => enChild, loginTimeoutMs: 30 });
  const enLogin = await runWithLang('en', () => enActions.login({ target: 'codex-app-server@win', method: 'device' }));
  await new Promise(resolve => setTimeout(resolve, 80));
  assert.match(enActions.loginProgress(enLogin.job).output, /timed out/i);
});

test('an authorization code goes to the running sign-in\'s stdin and is never echoed back', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-codex-'));
  const child = fakeChild();
  child.stdin = new PassThrough();
  const written = [];
  child.stdin.on('data', chunk => written.push(String(chunk)));
  const actions = createActions({ run: codexRecorder(dir).run, start: () => child });
  await assert.rejects(async () => actions.loginCode({ job: 'missing', code: 'x' }), { status: 400 });
  const { job } = await actions.login({ target: 'codex-app-server@win', method: 'browser' });
  child.stdout.write('If the browser didn\'t open, visit: https://claude.com/cai/oauth/authorize?code=true\nPaste code here if prompted >');
  for (const code of ['', 'two\nlines', 'has space', 'x'.repeat(2049)]) {
    await assert.rejects(async () => actions.loginCode({ job, code }), { status: 400 }, JSON.stringify(code.slice(0, 20)));
  }
  const answer = actions.loginCode({ job, code: ' abc123#state-xyz ' });
  assert.equal(answer.ok, true);
  const callbackUrl = `https://antigravity.google/oauth-callback?state=${'s'.repeat(64)}&code=4/0Aean${'c'.repeat(520)}&scope=openid`;
  assert.equal(actions.loginCode({ job, code: callbackUrl }).ok, true);
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(written, ['abc123#state-xyz\n', `${callbackUrl}\n`]);
  assert.ok(!actions.loginProgress(job).output.includes('abc123'), 'the code is not part of the followed output');
  child.emit('close', 0);
  await assert.rejects(async () => actions.loginCode({ job, code: 'late' }), { status: 400 });
});

test('the terminal proxy is offered to fill in only when it carries no account', () => {
  assert.deepEqual(terminalProxyOf({ HTTPS_PROXY: 'http://127.0.0.1:7897' }), { url: 'http://127.0.0.1:7897', fill: 'http://127.0.0.1:7897' });
  assert.deepEqual(terminalProxyOf({ http_proxy: 'http://u:secret@10.0.0.1:3128' }), { url: 'http://***@10.0.0.1:3128', fill: null });
  assert.equal(terminalProxyOf({}), null);
  assert.equal(terminalProxyOf({ HTTPS_PROXY: 'http://x:1/$(id)' }), null);
});

test('a turn the Harness keeps retrying explains the long "thinking"', () => {
  const journal = lines => summarizeJournal(lines.join('\n'));
  const retrying = journal([
    '{"ts":"1","level":"info","event":"connector-started","projects":1}',
    '{"ts":"2","level":"warn","event":"native-retrying","kind":"network"}',
  ]);
  assert.deepEqual(retrying.last, { event: 'native-retrying', at: '2', kind: 'network' });
  const statusZh = describeStatus({ active: 'active', journal: retrying }, 'zh-CN');
  assert.equal(statusZh.tone, 'warn');
  assert.match(statusZh.text, /代理/);
  const statusEn = describeStatus({ active: 'active', journal: retrying }, 'en');
  assert.equal(statusEn.tone, 'warn');
  assert.match(statusEn.text, /proxy port/i);
  const done = journal(['{"ts":"3","level":"info","event":"turn-done","outcome":"no_public_reply","status":"completed"}']);
  assert.deepEqual(describeStatus({ active: 'active', journal: done }, 'zh-CN'), { tone: 'ok', text: '工作中（上一轮没有在 Hub 发言）' });
  assert.deepEqual(describeStatus({ active: 'active', journal: done }, 'en'), { tone: 'ok', text: 'Working (no public reply on last turn)' });
  const refused = journal(['{"ts":"4","level":"warn","event":"codex-request-unsupported","method":"mcpServer/elicitation/request"}']);
  assert.match(describeStatus({ active: 'active', journal: refused }).text, /mcpServer\/elicitation\/request/);
});

test('the overview stops showing a retry when Codex resumes or the turn ends', () => {
  const retry = { ts: '1', event: 'native-retrying', kind: 'limited' };
  const status = (...entries) => describeStatus({ active: 'active', journal: summarizeJournal(
    [retry, ...entries].map(entry => JSON.stringify(entry)).join('\n'),
  ) }, 'zh-CN');
  assert.match(status({ ts: '2', event: 'context-refreshed' }).text, /正在重试/);
  assert.match(status({ ts: '2', event: 'native-prompt-ended', status: 'failed' }).text, /正在重试/);
  assert.equal(status({ ts: '2', event: 'native-retrying-recovered' }).tone, 'ok');
  assert.equal(status({ ts: '2', event: 'native-prompt-ended', status: 'completed' }).tone, 'ok');
  assert.equal(status({ ts: '2', event: 'native-prompt-ended', status: 'interrupted' }).tone, 'ok');
  assert.match(status({ ts: '2', event: 'event-failed', code: 'TIMEOUT' }).text, /上一轮.*没有完成/);
  assert.match(status({ ts: '2', event: 'turn-done', status: 'failed' }).text, /上一轮.*没有完成/);
  assert.match(status({ ts: '2', event: 'native-prompt-ended', status: 'completed' },
    { ...retry, ts: '3' }).text, /正在重试/);
});


test('model price settings reach the same installed CLI with explicit free and unknown values', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-price-settings-'));
  const fake = codexRecorder(dir);
  const actions = createActions({ run: fake.run });
  const settings = { model: null, reasoning_effort: null, prices: [{ model_id: 'fixed-model', currency: 'USD',
    input_per_million: '1', output_per_million: '2', cache_read_per_million: '0', cache_write_per_million: null }] };
  const result = await actions.settings({ target: 'codex-app-server@win', settings });
  assert.equal(result.ok, true);
  assert.deepEqual(JSON.parse(fake.calls.at(-1).input), settings);
  assert.deepEqual(fake.calls.at(-1).args, ['codex-app-server@win', 'settings', 'set']);
});

test('browseRootsOf inspects configured roots, drop reasons and live published snapshot; saveBrowseRoots enforces CAS', async () => {
  const { mkdir } = await import('node:fs/promises');
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-browse-roots-'));
  const workspace = path.join(dir, 'workspace');
  const extra = path.join(dir, 'extra');
  const missing = path.join(dir, 'missing');
  const stateDir = path.join(dir, 'state');
  await mkdir(workspace, { recursive: true });
  await mkdir(extra, { recursive: true });
  const configFile = path.join(dir, 'config.json');
  const initialConfig = { hub: { base_url: 'http://127.0.0.1:5617', browse_roots: [extra, missing] }, dsh: { workspace }, state_dir: stateDir };
  await writeFile(configFile, JSON.stringify(initialConfig, null, 2));
  await writeEndpointProfileSnapshot(stateDir, {
    profile: { display_name: 'Test', default_workspace: workspace, path_kind: 'posix', browse_roots: [workspace] },
    installationId: 'inst-1',
    instanceId: 'run-1',
    pid: 4242,
    syncedAt: '2026-11-24T12:00:00.000Z',
  });

  // Non-blocking poll returns config + snapshot immediately even when directory diagnostics are stalled.
  let releaseInspect;
  let inspectCalls = 0;
  const slowInspect = async () => {
    inspectCalls++;
    await new Promise(resolve => { releaseInspect = resolve; });
    return { defaultWorkspace: workspace, pathKind: 'posix', published: [workspace, extra], entries: [
      { raw: workspace, source: 'default_workspace', status: 'published', reason: null, canonical: workspace },
      { raw: extra, source: 'config', status: 'published', reason: null, canonical: extra },
      { raw: missing, source: 'config', status: 'dropped', reason: 'not_found', canonical: null },
    ], limit: 16 };
  };
  const immediate = await browseRootsOf(initialConfig, 'dsh', {}, {
    targetKey: 'dsh-acp-nonblocking', active: 'active', mainPid: 4242, waitDiagnostics: false, inspect: slowInspect,
  });
  assert.deepEqual(immediate.configured, [extra, missing]);
  assert.deepEqual(immediate.live?.browseRoots, [workspace]);
  assert.equal(immediate.live?.isCurrent, true);
  assert.equal(immediate.diagnostics?.state, 'pending');
  assert.equal(immediate.effective, null);
  assert.equal(inspectCalls, 1);

  // Stopped or mismatched PID marks snapshot as last published ("上次发布"), not current.
  const stoppedView = await browseRootsOf(initialConfig, 'dsh', {}, {
    targetKey: 'dsh-acp-nonblocking', active: 'inactive', mainPid: null, waitDiagnostics: false, inspect: slowInspect,
  });
  assert.equal(stoppedView.live?.isCurrent, false);
  assert.match(browseRootsUi.browseRootsPublishedTitle(stoppedView, false), /上次对外发布/);
  const oldPidView = await browseRootsOf(initialConfig, 'dsh', {}, {
    targetKey: 'dsh-acp-nonblocking', active: 'active', mainPid: 9999, waitDiagnostics: false, inspect: slowInspect,
  });
  assert.equal(oldPidView.live?.isCurrent, false);
  assert.match(browseRootsUi.browseRootsPublishedTitle(oldPidView, true, 'zh-CN'), /上次对外发布/);
  assert.match(browseRootsUi.browseRootsPublishedTitle(oldPidView, true, 'en'), /Previously published/);

  // Once background diagnostics resolve, cached result is served without re-probing.
  releaseInspect();
  await new Promise(resolve => setTimeout(resolve, 10));
  const info = await browseRootsOf(initialConfig, 'dsh', {}, {
    targetKey: 'dsh-acp-nonblocking', active: 'active', mainPid: 4242, waitDiagnostics: false, inspect: slowInspect,
  });
  assert.equal(inspectCalls, 1);
  assert.equal(info.diagnostics?.state, 'ready');
  assert.deepEqual(info.configured, [extra, missing]);
  assert.deepEqual(info.effective, [workspace, extra]);
  assert.deepEqual(info.live?.browseRoots, [workspace]);
  assert.equal(info.entries.find(item => item.raw === missing)?.reason, 'not_found');
  assert.equal(browseRootsUi.browseRootsPendingRestart(info, true), true);
  assert.equal(browseRootsUi.browseRootsPendingRestart(info, false), false);
  assert.equal(browseRootsUi.browseRootsPendingRestart(oldPidView, true), false);

  const initialVersion = configuredBrowseRootsState(initialConfig).version;
  await assert.rejects(() => saveBrowseRoots(configFile, '0'.repeat(64), { roots: [extra] }), { code: 'SETTINGS_CONFLICT' });
  await saveBrowseRoots(configFile, initialVersion, { roots: [extra] });
  const saved = JSON.parse(await readFile(configFile, 'utf8'));
  assert.deepEqual(saved.hub.browse_roots, [extra]);

  const nextVersion = configuredBrowseRootsState(saved).version;
  await saveBrowseRoots(configFile, nextVersion, { roots: [] });
  const cleared = JSON.parse(await readFile(configFile, 'utf8'));
  assert.equal('browse_roots' in cleared.hub, false);
});

test('browseRoots UI action validates inputs and forwards CAS save to service CLI', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-browse-roots-act-'));
  const fake = recorder(dir);
  const actions = createActions({ run: fake.run });
  const version = 'a'.repeat(64);

  await assert.rejects(() => actions.browseRoots({ target: 'dsh-acp', expectedVersion: 'bad', roots: ['/ok'] }), { status: 400 });
  await assert.rejects(() => actions.browseRoots({ target: 'dsh-acp', expectedVersion: version, roots: ['relative/path'] }), { status: 400 });
  await assert.rejects(() => actions.browseRoots({ target: 'dsh-acp', expectedVersion: version, roots: ['/tmp/.harness/x'] }), { status: 400 });
  assert.equal(fake.calls.some(call => call.args[1] === 'browse-roots'), false);

  const result = await actions.browseRoots({ target: 'dsh-acp', expectedVersion: version, roots: ['/mnt/d/Projects', 'D:\\Work'] });
  assert.equal(result.ok, true);
  assert.deepEqual(fake.calls.at(-1).args, ['dsh-acp', 'browse-roots', 'set', version]);
  assert.deepEqual(JSON.parse(fake.calls.at(-1).input), { roots: ['/mnt/d/Projects', 'D:\\Work'] });

  const formValid = browseRootsUi.validateBrowseRootsForm([
    { key: '1', value: '/home/user/repo' },
    { key: '2', value: 'D:\\Projects' },
  ]);
  assert.equal(formValid.ok, true);
  const formInvalid = browseRootsUi.validateBrowseRootsForm([{ key: '1', value: 'relative' }]);
  assert.equal(formInvalid.ok, false);
  assert.ok(formInvalid.rowErrors['1']);
});

test('createServer isolates X-UI-Lang and Accept-Language across concurrent HTTP requests', async () => {
  const net = await import('node:net');
  const probe = net.createServer();
  probe.listen(0, '127.0.0.1');
  await once(probe, 'listening');
  const { port } = probe.address();
  await new Promise(resolve => probe.close(resolve));

  const { server, token } = createServer({
    port,
    lang: 'zh-CN',
    env: {},
    state: async () => {
      await new Promise(resolve => setTimeout(resolve, currentLang() === 'zh-CN' ? 20 : 5));
      return { lang: currentLang(), status: msg('状态正常', 'Healthy') };
    },
    actions: {
      action: async body => {
        await new Promise(resolve => setTimeout(resolve, currentLang() === 'en' ? 20 : 5));
        return { ok: true, lang: currentLang(), output: `${body.name}:${msg('已完成', 'Done')}` };
      },
    },
  });
  server.listen(port, '127.0.0.1');
  await once(server, 'listening');
  try {
    const base = `http://127.0.0.1:${port}`;
    const headers = { 'X-UI-Token': token };
    const [zhState, enState, zhAcceptState, enAcceptAction, zhAction] = await Promise.all([
      fetch(`${base}/api/state`, { headers: { ...headers, 'X-UI-Lang': 'zh-CN' } }).then(r => r.json()),
      fetch(`${base}/api/state`, { headers: { ...headers, 'X-UI-Lang': 'en' } }).then(r => r.json()),
      fetch(`${base}/api/state`, { headers: { ...headers, 'Accept-Language': 'zh-TW,zh;q=0.9' } }).then(r => r.json()),
      fetch(`${base}/api/action`, {
        method: 'POST',
        headers: { ...headers, 'Content-Type': 'application/json', 'Accept-Language': 'fr-FR,en;q=0.8' },
        body: JSON.stringify({ name: 'start' }),
      }).then(r => r.json()),
      fetch(`${base}/api/action`, {
        method: 'POST',
        headers: { ...headers, 'Content-Type': 'application/json', 'X-UI-Lang': 'zh-CN', 'Accept-Language': 'en-US' },
        body: JSON.stringify({ name: 'stop' }),
      }).then(r => r.json()),
    ]);
    assert.deepEqual(zhState, { lang: 'zh-CN', status: '状态正常' });
    assert.deepEqual(enState, { lang: 'en', status: 'Healthy' });
    assert.deepEqual(zhAcceptState, { lang: 'zh-CN', status: '状态正常' });
    assert.deepEqual(enAcceptAction, { ok: true, lang: 'en', output: 'start:Done' });
    assert.deepEqual(zhAction, { ok: true, lang: 'zh-CN', output: 'stop:已完成' });
  } finally {
    await new Promise(resolve => server.close(resolve));
  }
});

test('the console CLI persists port and Hub URL and keeps the old environment defaults', () => {
  assert.deepEqual(resolveUiOptions([], {}), { port: 5619, hubUrl: null, noOpen: false, args: [] });
  assert.deepEqual(resolveUiOptions([], { UI_PORT: '5620', UI_NO_OPEN: '1' }),
    { port: 5620, hubUrl: null, noOpen: true, args: [] });
  assert.deepEqual(
    resolveUiOptions(['--port', '5621', '--hub-url', 'https://hub.example.com/', '--no-open'], {}),
    { port: 5621, hubUrl: 'https://hub.example.com', noOpen: true, args: [] },
  );
  assert.deepEqual(resolveUiOptions(['--port=5622', '--hub-url=https://hub.example.com'], {}),
    { port: 5622, hubUrl: 'https://hub.example.com', noOpen: false, args: [] });
  for (const args of [['--port'], ['--port', '0'], ['--port', '65536'], ['--port', 'abc'], ['--hub-url'], ['--hub-url', 'https://user:pass@hub.example.com']]) {
    assert.ok(resolveUiOptions(args, {}).error, `${args.join(' ')} is rejected`);
  }
});

test('customEnv UI helper and createActions allow key names, preserve secrets, and write the shared env files', async () => {
  const dir = await mkdtemp(path.join(tmpdir(), 'ui-custom-env-'));
  await writeFile(path.join(dir, 'config.json'), JSON.stringify({ hub: { base_url: 'http://127.0.0.1:5617' }, dsh: { api_key_env: 'DEEPSEEK_API_KEY' } }));
  const customEnvUi = await import('../app/src/lib/custom-env.ts');
  const calls = [];
  const actions = createActions({
    run: async (args, input) => {
      calls.push({ args, input });
      if (args[0] === 'describe') {
        return {
          ok: true,
          output: [
            'hub\thttp://127.0.0.1:5617',
            'credential\t/tmp/cred.env',
            'systemd\tyes',
            'integration\tdsh-acp\tDSH\tDEEPSEEK_API_KEY\t\t\t\t',
            `target\tdsh-acp\tharnesshub-dsh\t${dir}\t${path.join(dir, 'data')}\t/tmp/unit.service`,
          ].join('\n'),
        };
      }
      return { ok: true, output: 'ok' };
    },
  });

  // 1. UI helper: keeping untouched secret sends { keep: true } without exposing value;
  //    switching secret -> plain with empty value is blocked; reserved names are blocked.
  const kept = customEnvUi.validateCustomEnvForm([
    { key: '1', name: 'DO_NOT_TRACK', secret: false, value: '1', savedSecret: false, savedName: 'DO_NOT_TRACK', savedHasValue: true },
    { key: '2', name: 'MY_SECRET_HEADER', secret: true, value: '', savedSecret: true, savedName: 'MY_SECRET_HEADER', savedHasValue: true },
  ], ['DEEPSEEK_API_KEY'], 'en');
  assert.equal(kept.ok, true);
  assert.deepEqual(kept.entries, [
    { name: 'DO_NOT_TRACK', secret: false, keep: false, value: '1' },
    { name: 'MY_SECRET_HEADER', secret: true, keep: true },
  ]);

  const secretToPlainEmpty = customEnvUi.validateCustomEnvForm([
    { key: '2', name: 'MY_SECRET_HEADER', secret: false, value: '', savedSecret: true, savedName: 'MY_SECRET_HEADER', savedHasValue: true },
  ], [], 'en');
  assert.equal(secretToPlainEmpty.ok, false);
  assert.ok(secretToPlainEmpty.rowErrors['2']);

  const reservedCheck = customEnvUi.validateCustomEnvForm([
    { key: '1', name: 'HARNESSHUB_TOKEN', secret: true, value: 'val', savedSecret: false, savedName: null, savedHasValue: false },
    { key: '2', name: 'HTTP_PROXY', secret: false, value: 'http://127.0.0.1:7890', savedSecret: false, savedName: null, savedHasValue: false },
    { key: '3', name: 'DEEPSEEK_API_KEY', secret: true, value: 'val', savedSecret: false, savedName: null, savedHasValue: false },
  ], ['DEEPSEEK_API_KEY'], 'zh-CN');
  assert.equal(reservedCheck.ok, false);
  assert.ok(reservedCheck.rowErrors['1']);
  assert.ok(reservedCheck.rowErrors['2']);
  assert.equal(reservedCheck.rowErrors['3'], undefined, 'a declared key is one editable source, not a conflict');
  const declaredPlain = customEnvUi.validateCustomEnvForm([
    { key: '4', name: 'DEEPSEEK_API_KEY', secret: false, value: 'plain-echo', savedSecret: false, savedName: null, savedHasValue: false },
  ], ['DEEPSEEK_API_KEY'], 'en');
  assert.equal(declaredPlain.ok, false);
  assert.match(declaredPlain.rowErrors['4'], /secret/i);

  // 2. Backend action rejects product-reserved names and accepts the declared key.
  const configFile = path.join(dir, 'config.json');
  let version = (await readCustomEnvState(configFile)).version;
  await assert.rejects(
    () => actions.customEnv({
      target: 'dsh-acp',
      expectedVersion: version,
      entries: [{ name: 'LD_PRELOAD', secret: false, value: '/evil.so' }],
    }),
    error => error.status === 400,
  );
  const keySaved = await actions.customEnv({
    target: 'dsh-acp',
    expectedVersion: version,
    entries: [{ name: 'DEEPSEEK_API_KEY', secret: true, value: 'never-echo-secret-42' }],
  });
  assert.equal(keySaved.ok, true);
  assert.equal(keySaved.output.includes('never-echo-secret-42'), false);
  assert.match(await readFile(path.join(dir, 'custom-env.env'), 'utf8'), /DEEPSEEK_API_KEY=never-echo-secret-42/);

  // 3. A normal save writes the same pair and caches no value in argv or output.
  version = (await readCustomEnvState(configFile)).version;
  calls.length = 0;
  const saved = await actions.customEnv({
    target: 'dsh-acp',
    expectedVersion: version,
    entries: [
      { name: 'DO_NOT_TRACK', secret: false, value: '1' },
      { name: 'DEEPSEEK_API_KEY', secret: true, keep: true },
    ],
  });
  assert.equal(saved.ok, true);
  const data = await readFile(path.join(dir, 'custom-env.env'), 'utf8');
  assert.match(data, /DO_NOT_TRACK=1/);
  assert.match(data, /DEEPSEEK_API_KEY=never-echo-secret-42/);
  assert.equal(calls.some(call => call.args[1] === 'env'), false, 'environment saves no longer go through service stdin');
});

test('extension discovery and import use their registered API paths', async t => {
  const calls = [];
  const { server, port } = await listen({ actions: {
    extensionsDiscover: async body => { calls.push(['discover', body.target]); return { ok: true, definitions: [] }; },
    extensionsImport: async body => { calls.push(['import', body.target, body.ids]); return { ok: true, pending: true, added: body.ids }; },
  } });
  t.after(() => server.close());
  const discover = await request(port, `/api/extensions/discover?target=${encodeURIComponent('dsh-acp@local')}`, { token: 'test-token' });
  assert.equal(discover.status, 200);
  assert.deepEqual(JSON.parse(discover.text), { ok: true, definitions: [] });
  const imported = await request(port, '/api/extensions/import', { method: 'POST', token: 'test-token',
    type: 'application/json', body: JSON.stringify({ target: 'dsh-acp@local', ids: ['native-x'], expectedVersion: 'a'.repeat(64) }) });
  assert.equal(imported.status, 200);
  assert.equal(JSON.parse(imported.text).pending, true);
  assert.deepEqual(calls, [['discover', 'dsh-acp@local'], ['import', 'dsh-acp@local', ['native-x']]]);
});


test('extension import through the real actions discovers, imports, refreshes, and rejects stale CAS', async t => {
  const home = await mkdtemp(path.join(tmpdir(), 'hhx-ui-home-'));
  const configDir = await mkdtemp(path.join(tmpdir(), 'hhx-ui-config-'));
  const dataDir = await mkdtemp(path.join(tmpdir(), 'hhx-ui-data-'));
  t.after(() => Promise.all([home, configDir, dataDir].map(dir => rm(dir, { recursive: true, force: true }))));
  await mkdir(path.join(home, 'skills', 'demo'), { recursive: true });
  await writeFile(path.join(home, 'skills', 'demo', 'SKILL.md'), '---\nname: Demo\ndescription: Synthetic test skill.\n---\n# Demo\n');
  const configFile = path.join(configDir, 'config.json');
  await writeFile(configFile, JSON.stringify({ harness: { kind: 'claude-code' }, native_follow: { home }, extensions: [] }, null, 2) + '\n');
  const target = 'claude-code@local';
  const describe = [
    'hub\thttp://127.0.0.1:5617', 'systemd\tno',
    'integration\tclaude-code\tClaude Code\tCLAUDE_TOKEN',
    `target\t${target}\t${target}\t${configDir}\t${dataDir}\t/tmp/claude.service`, '',
  ].join('\n');
  const actions = createActions({ env: { ...process.env }, run: async args => ({ ok: true, output: args[0] === 'describe' ? describe : '' }) });
  const probe = await listen();
  const port = probe.port;
  probe.server.close();
  const { server } = createServer({ port, token: 'test-token', state: async () => ({}), actions });
  server.listen(port, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => server.close());

  const discovered = await request(port, `/api/extensions/discover?target=${encodeURIComponent(target)}`, { token: 'test-token' });
  assert.equal(discovered.status, 200);
  const discovery = JSON.parse(discovered.text);
  const skill = discovery.definitions.find(item => item.kind === 'skill');
  assert.ok(skill, 'the followed Skill is discovered');

  const emptyVersion = extensionConfigVersion([]);
  const restartFile = path.join(configDir, 'restart-required.json');
  const savedCatalog = await request(port, '/api/extensions', { method: 'POST', token: 'test-token',
    type: 'application/json', body: JSON.stringify({ target, definitions: [], expectedVersion: emptyVersion }) });
  assert.equal(savedCatalog.status, 200);
  assert.equal(JSON.parse(await readFile(restartFile, 'utf8')).reason, 'extension');
  await rm(restartFile, { force: true });

  const imported = await request(port, '/api/extensions/import', { method: 'POST', token: 'test-token',
    type: 'application/json', body: JSON.stringify({ target, ids: [skill.extension_id], expectedVersion: emptyVersion }) });
  assert.equal(imported.status, 200);
  assert.equal(JSON.parse(imported.text).pending, true);
  const saved = JSON.parse(await readFile(configFile, 'utf8'));
  assert.equal(saved.extensions[0].import_source, 'native');
  assert.equal(saved.extensions[0].import_origin.length, 16);
  assert.equal(JSON.parse(await readFile(restartFile, 'utf8')).reason, 'extension');

  await writeFile(path.join(home, 'skills', 'demo', 'SKILL.md'), '---\nname: Demo\ndescription: Synthetic test skill.\n---\n# Demo changed\n');
  const stale = await request(port, '/api/extensions/import', { method: 'POST', token: 'test-token',
    type: 'application/json', body: JSON.stringify({ target, ids: [skill.extension_id], expectedVersion: emptyVersion }) });
  assert.equal(stale.status, 409);

  const current = JSON.parse(await readFile(configFile, 'utf8'));
  const refreshed = await request(port, '/api/extensions/import', { method: 'POST', token: 'test-token',
    type: 'application/json', body: JSON.stringify({ target, ids: [skill.extension_id],
      expectedVersion: extensionConfigVersion(current.extensions) }) });
  assert.equal(refreshed.status, 200);
  assert.deepEqual(JSON.parse(refreshed.text).updated, [skill.extension_id]);
});


test('editing an imported row through the form drops its claim instead of being deleted', async () => {
  const [loaded] = await loadExtensionDefinitions([{ extension_id: 'native-x', kind: 'mcp', display_name: 'X',
    mcp: { transport: 'http', url: 'https://a.example/mcp', headers_env: {} },
    import_source: 'native', import_origin: 'a'.repeat(16) }]);
  loaded.import_version = loaded.definition_version;

  const untouched = await settleImportedDefinitions([extensionsUi.rowToDefinition(extensionsUi.definitionToRow(loaded))]);
  assert.equal(untouched[0].import_source, 'native');
  assert.equal(untouched[0].definition_version, loaded.import_version, 'an unchanged save rewrites the digest');

  const row = extensionsUi.definitionToRow(loaded);
  row.url = 'https://b.example/mcp';
  const edited = extensionsUi.rowToDefinition(row);
  assert.equal(edited.definition_version, undefined, 'the form does not carry a digest');
  const settled = await settleImportedDefinitions([edited]);
  assert.equal(settled[0].import_source, undefined, 'a changed definition drops native management');
  const { definitions, result } = reconcileNativeExtensions(settled, [],
    { ids: [], removeMissing: true, complete: true, origin: 'a'.repeat(16) });
  assert.deepEqual(result.removed, []);
  assert.equal(definitions.length, 1, 'the edited extension itself is kept');
});
