import { test } from 'node:test';
import assert from 'node:assert/strict';
import { once } from 'node:events';
import { request as httpRequest } from 'node:http';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';

import { findProgramDownload, normalizeProgramProviders } from '../server.mjs';
import { listProgramProviders } from '../../common/program-providers.mjs';

test('normalizes only current integrations and fixed allowed sources', () => {
  const providers = normalizeProgramProviders([
    {
      integration: 'codex-app-server', harness: 'codex', display_name: 'Codex',
      downloads: [
        { id: 'npm-official', label: '官方 npm 包', kind: 'npm-package', package_name: '@openai/codex' },
        { id: 'official-page', label: '官方下载页', kind: 'official-page', url: 'https://example.com/codex' },
        { id: 'bad-url', label: '坏 URL', kind: 'official-page', url: 'javascript:alert(1)' },
        { id: 'insecure-url', label: '非 HTTPS', kind: 'official-page', url: 'http://example.com/insecure' },
        { id: 'bad-kind', label: '坏类型', kind: 'exe' },
      ],
      update_sources: ['npm'],
    },
    { integration: 'not-supported', display_name: 'No', downloads: [{ id: 'x', label: 'X', kind: 'npm-package' }] },
  ], ['codex-app-server']);
  assert.equal(providers.length, 1);
  assert.equal(providers[0].integration, 'codex-app-server');
  assert.deepEqual(providers[0].downloads.map(item => item.id), ['npm-official', 'official-page']);
  assert.ok(providers[0].downloads.every(source => source.component_id === 'program' && source.component_label === 'Codex' && source.component_optional === false));
  assert.equal(providers[0].downloads[1].url, 'https://example.com/codex');
  assert.equal(findProgramDownload(providers, 'codex-app-server', 'npm-official')?.source.kind, 'npm-package');
  assert.equal(findProgramDownload(providers, 'codex-app-server', 'missing'), null);
  assert.equal(findProgramDownload(providers, 'other', 'npm-official'), null);
});

test('API projection preserves optional components and exact pins but filters invalid or ambiguous components', () => {
  const [claude] = listProgramProviders(['claude-code'], { platform: 'linux' });
  assert.ok(claude);
  const providers = normalizeProgramProviders({ programs: [claude, ...listProgramProviders(['codex-app-server'])] }, ['claude-code']);
  assert.deepEqual(providers, [claude]);
  const sdk = claude.downloads.find(source => source.id === 'agent-sdk');
  assert.deepEqual(findProgramDownload(providers, 'claude-code', 'agent-sdk')?.source, sdk);
  assert.deepEqual(normalizeProgramProviders(providers, []), []);

  const malformed = { ...claude, downloads: [...claude.downloads,
    { ...sdk, id: 'bad-pin', version: '~0.3.0' },
    { ...sdk, id: 'bad-option', component_optional: 'false' },
    { ...sdk, id: 'bad-component', component_id: '../sdk' },
    { ...sdk, id: 'bad-label', component_label: null },
    { ...sdk, id: 'duplicate', component_id: 'extra', component_label: 'Extra' },
    { ...sdk, id: 'duplicate', component_id: 'other', component_label: 'Other' },
    { id: 'contradictory', label: 'Alternative', kind: 'official-page', url: 'https://example.com/install', component_label: 'Not Claude' },
    { id: 'pinned-page', label: 'Not an npm package', kind: 'official-page', url: 'https://example.com/install', version: '1.2.3' },
  ] };
  assert.deepEqual(normalizeProgramProviders([malformed], ['claude-code'])[0].downloads, [sdk]);
});

test('providers without a usable fixed source are omitted', () => {
  const providers = normalizeProgramProviders([
    { integration: 'claude-code', display_name: 'Claude', downloads: [{ id: '', label: '', kind: 'npm-package' }] },
  ], ['claude-code']);
  assert.deepEqual(providers, []);
});

import { createActions, createServer } from '../server.mjs';

function describe(integration = 'codex-app-server') {
  return [
    'hub\thttp://127.0.0.1:5617',
    'systemd\tno',
    `integration\t${integration}\tHarnessHub test receiver\t\t\tCODEX_BIN\t\t`,
    `target\t${integration}\tsvc\t/tmp/config\t/tmp/data\t/tmp/svc.service`,
    '',
  ].join('\n');
}

async function testEnvironment(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'receiver-download-api-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  return { ...process.env, HARNESSHUB_UPDATE_STATE_DIR: root };
}

test('download action requires explicit authorization and only accepts the declared source', async t => {
  const providers = normalizeProgramProviders([{
    integration: 'codex-app-server', harness: 'codex', display_name: 'Codex',
    downloads: [
      { id: 'official-page', label: '官网', kind: 'official-page', url: 'https://example.com/download' },
      { id: 'npm-official', label: 'npm 包', kind: 'npm-package', package_name: '@openai/codex' },
    ],
  }], ['codex-app-server']);
  const run = async args => args[0] === 'describe' ? { ok: true, output: describe() } : { ok: true, output: '' };
  const calls = [];
  const actions = createActions({ platform: 'linux', env: await testEnvironment(t), run, providers: async () => providers,
    programDownloader: async (_manager, request) => {
      calls.push(request);
      return request.sourceId === 'official-page'
        ? { ok: true, kind: 'official-page', url: 'https://example.com/download', label: '官网' }
        : { ok: true, kind: 'npm-package', version: '1.2.3', file_path: 'synthetic/package.tgz' };
    } });

  const denied = await actions.harnessProgramDownload({ integration: 'codex-app-server', sourceId: 'official-page' });
  assert.equal(denied.ok, false);
  assert.equal(denied.code, 'EXPLICIT_AUTHORIZATION_REQUIRED');

  const page = await actions.harnessProgramDownload({ integration: 'codex-app-server', sourceId: 'official-page', execute: true });
  assert.deepEqual(page, { ok: true, kind: 'official-page', url: 'https://example.com/download', label: '官网' });

  const unknown = await actions.harnessProgramDownload({ integration: 'codex-app-server', sourceId: 'arbitrary-url', execute: true });
  assert.equal(unknown.ok, false);
  assert.equal(unknown.code, 'PROGRAM_SOURCE_NOT_FOUND');

  const npm = await actions.harnessProgramDownload({ integration: 'codex-app-server', sourceId: 'npm-official', execute: true });
  assert.deepEqual(npm, { ok: true, kind: 'npm-package', version: '1.2.3', file_path: 'synthetic/package.tgz' });
  assert.deepEqual(calls, [
    { integration: 'codex-app-server', sourceId: 'official-page', execute: true },
    { integration: 'codex-app-server', sourceId: 'npm-official', execute: true },
  ]);
  await assert.rejects(actions.harnessProgramDownload({ integration: 'unimplemented', sourceId: 'npm', execute: true }), { status: 400 });
});

test('API selects a component source by ID only, requiring authorization for each download', async t => {
  const calls = [];
  const run = async args => args[0] === 'describe' ? { ok: true, output: describe('claude-code') } : { ok: true, output: '' };
  const actions = createActions({ platform: 'linux', env: await testEnvironment(t), run,
    providers: async names => {
      assert.deepEqual(names, ['claude-code']);
      return normalizeProgramProviders(listProgramProviders(names, { platform: 'linux' }), names);
    },
    programDownloader: async (_manager, request) => { calls.push(request); return { ok: true, kind: 'npm-package' }; },
  });
  const request = { integration: 'claude-code', sourceId: 'agent-sdk' };
  assert.equal((await actions.harnessProgramDownload(request)).code, 'EXPLICIT_AUTHORIZATION_REQUIRED');
  assert.equal((await actions.harnessProgramDownload({ ...request, sourceId: 'unknown-dependency', execute: true })).code, 'PROGRAM_SOURCE_NOT_FOUND');
  assert.equal((await actions.harnessProgramDownload({ ...request, execute: true, version: 'latest', package_name: 'unrelated' })).ok, true);
  assert.equal((await actions.harnessProgramDownload({ ...request, sourceId: 'npm', execute: true })).ok, true);
  assert.deepEqual(calls, [{ ...request, execute: true }, { ...request, sourceId: 'npm', execute: true }]);
  await assert.rejects(actions.harnessProgramDownload({ ...request, integration: 'codex-app-server', execute: true }), { status: 400 });
});

test('production action uses a registered Receiver and its real official source, not a caller-supplied URL', async t => {
  const run = async args => args[0] === 'describe' ? { ok: true, output: describe() } : { ok: true, output: '' };
  const actions = createActions({ platform: 'linux', run, env: await testEnvironment(t) });
  const page = await actions.harnessProgramDownload({ integration: 'codex-app-server', sourceId: 'official', execute: true,
    url: 'https://example.invalid/not-a-provider', package_name: 'fake-package' });
  assert.equal(page.ok, true);
  assert.equal(page.kind, 'official-page');
  assert.equal(page.url, 'https://github.com/openai/codex');
});

async function loopback(t, actions) {
  const { server, token } = createServer({ port: 0, actions, state: async () => ({}) });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => new Promise(resolve => server.close(resolve)));
  return (url, value) => new Promise((resolve, reject) => {
    const body = value === undefined ? null : JSON.stringify(value);
    const req = httpRequest({ host: '127.0.0.1', port: server.address().port, path: url,
      method: body === null ? 'GET' : 'POST', headers: { Host: '127.0.0.1:0', 'X-UI-Token': token,
        ...(body === null ? {} : { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(body) }) } }, res => {
      let data = '';
      res.on('data', chunk => { data += chunk; });
      res.on('end', () => resolve({ status: res.statusCode, result: JSON.parse(data) }));
    });
    req.on('error', reject);
    req.end(body ?? undefined);
  });
}

test('program proxy HTTP settings are isolated and do not return proxy credentials', async t => {
  const env = await testEnvironment(t);
  const actions = createActions({ platform: 'linux', env });
  const api = await loopback(t, actions);
  assert.equal((await api('/api/harness-program-proxy')).result.mode, 'inherit');
  const marked = await api('/api/harness-program-proxy', { mode: 'proxy',
    url: 'http://fixture-user:fixture-secret@127.0.0.1:7890', no_proxy: 'localhost' });
  assert.equal(marked.status, 200);
  assert.equal(marked.result.ok, true);
  assert.equal(marked.result.mode, 'proxy');
  assert.equal(marked.result.editable_url, null);
  assert.equal(JSON.stringify(marked.result).includes('fixture-secret'), false);
  const saved = await api('/api/harness-program-proxy');
  assert.equal(saved.result.mode, 'proxy');
  assert.equal(saved.result.no_proxy, 'localhost');
  assert.equal(JSON.stringify(saved.result).includes('fixture-secret'), false);
  assert.equal((await api('/api/harness-program-proxy', { mode: 'direct' })).result.mode, 'direct');
});

test('download progress is readable while the original POST is still running and duplicate requests do not start another transfer', async t => {
  const env = await testEnvironment(t);
  const run = async args => args[0] === 'describe' ? { ok: true, output: describe() } : { ok: true, output: '' };
  let release, entered;
  const gate = new Promise(resolve => { release = resolve; });
  const observed = new Promise(resolve => { entered = resolve; });
  const calls = [];
  const progress = { phase: 'downloading', bytes_received: 4096, bytes_per_second: 1024,
    total_bytes: null, metric: 'npm_cache_bytes', observed_at: new Date().toISOString() };
  const actions = createActions({ platform: 'linux', env, run, programDownloader: async (_manager, request) => {
    calls.push(request);
    await request.onProgress(progress);
    entered();
    await gate;
    return { ok: true, kind: 'npm-package', version: '1.2.3', file_path: 'synthetic/package.tgz', size_bytes: 4096 };
  } });
  const api = await loopback(t, actions);
  const body = { integration: 'codex-app-server', sourceId: 'npm', requestId: 'synthetic-download', execute: true };
  const pending = api('/api/harness-program-download', body);
  await observed;
  try {
    const current = await api('/api/harness-program-download-progress?requestId=synthetic-download');
    assert.equal(current.result.download.state, 'downloading');
    assert.deepEqual(current.result.download.progress, progress);
    const state = await api('/api/state');
    assert.equal(state.result.program_downloads[0].request_id, body.requestId);
    assert.equal((await api('/api/harness-program-download', body)).result.code, 'DOWNLOAD_IN_PROGRESS');
    assert.equal((await api('/api/harness-program-download', { ...body, requestId: 'duplicate-source' })).result.code, 'DOWNLOAD_IN_PROGRESS');
    assert.equal(calls.length, 1);
  } finally { release(); }
  const result = await pending;
  assert.equal(result.result.ok, true);
  const terminal = await api('/api/harness-program-download-progress?requestId=synthetic-download');
  assert.equal(terminal.result.download.state, 'succeeded');
  assert.equal(terminal.result.download.file_path, 'synthetic/package.tgz');
  assert.deepEqual((await api('/api/harness-program-download', body)).result, result.result);
  assert.equal(calls.length, 1);
});

test('Windows offers the same verified sources and never invents an unsupported Claude CLI', async t => {
  const env = await testEnvironment(t);
  const providers = normalizeProgramProviders(listProgramProviders(
    ['codex-app-server', 'dsh-acp', 'antigravity', 'claude-code'], { platform: 'win32' }), null);
  assert.deepEqual(providers.map(item => item.integration), ['codex-app-server', 'dsh-acp', 'antigravity']);
  const run = async args => args[0] === 'describe' ? { ok: true, output: describe() } : { ok: true, output: '' };
  const calls = [];
  const actions = createActions({ platform: 'win32', env, run, providers: async () => providers,
    programDownloader: async (_manager, request) => {
      calls.push(request);
      return request.sourceId === 'official'
        ? { ok: true, kind: 'official-page', url: 'https://github.com/openai/codex' }
        : { ok: true, kind: 'npm-package', version: '1.2.3', file_path: 'synthetic/package.tgz' };
    } });
  const page = await actions.harnessProgramDownload({ integration: 'codex-app-server', sourceId: 'official', execute: true });
  assert.equal(page.ok, true);
  assert.equal(page.kind, 'official-page');
  const npm = await actions.harnessProgramDownload({ integration: 'codex-app-server', sourceId: 'npm', execute: true });
  assert.equal(npm.ok, true);
  assert.equal(npm.kind, 'npm-package');
  await assert.rejects(actions.harnessProgramDownload({ integration: 'claude-code', sourceId: 'npm', execute: true }), { status: 400 });
  assert.deepEqual(calls.map(item => item.sourceId), ['official', 'npm']);
});
