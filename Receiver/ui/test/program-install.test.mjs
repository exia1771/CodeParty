import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, mkdtemp, readFile, readdir, rm, truncate, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { setTimeout as sleep } from 'node:timers/promises';
import { HarnessUpdateManager } from '../../common/harness-updates.mjs';
import { transferProgressView } from '../app/src/lib/program-transfer.ts';
import { createActions } from '../server.mjs';

async function liveRate(actions, requestId) {
  for (let i = 0; i < 80; i++) {
    const record = actions.programDownloadProgress(requestId).download;
    if (record?.progress?.bytes_per_second > 0 && record.state === 'downloading') return record.progress;
    await sleep(50);
  }
  assert.fail('no live transfer rate received');
}

test('install a verified previous download, rediscover it after restart and pass it to the receiver', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'managed-program-test-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const env = { ...process.env, HARNESSHUB_UPDATE_STATE_DIR: dir, HARNESSHUB_NPM_PREFIX: path.join(dir, 'npm-prefix') };
  const npmDir = path.join(env.HARNESSHUB_NPM_PREFIX, process.platform === 'win32' ? '' : 'lib', 'node_modules', 'npm', 'bin');
  const id = randomUUID(), version = '1.2.3', integration = 'dsh-acp';
  const target = path.join(dir, 'downloads', id);
  await mkdir(target, { recursive: true });
  await mkdir(npmDir, { recursive: true });
  const bytes = Buffer.from('test package');
  const digest = 'sha512-' + createHash('sha512').update(bytes).digest('base64');
  await writeFile(path.join(target, 'deepseek-ai-dsh-1.2.3.tgz'), bytes);
  await writeFile(path.join(npmDir, 'npm-cli.js'), `
    const fs = require('node:fs'), path = require('node:path'), args = process.argv.slice(2);
    if (args.join(' ') === 'view @deepseek-ai/dsh@1.2.3 dist.integrity --json') console.log(JSON.stringify(${JSON.stringify(digest)}));
    else if (args[0] === 'install' && args.includes('--global=false') && fs.readFileSync(args.at(-1), 'utf8') === 'test package') {
      const cache = path.join(process.env.npm_config_cache, '_cacache', 'tmp');
      fs.mkdirSync(cache, { recursive: true });
      fs.writeFileSync(path.join(cache, 'dependency'), Buffer.alloc(65536));
      setTimeout(() => {}, 2200);
      const pkg = path.join(process.cwd(), 'node_modules/@deepseek-ai/dsh');
      fs.mkdirSync(pkg, { recursive: true });
      fs.writeFileSync(path.join(pkg, 'package.json'), JSON.stringify({ name: '@deepseek-ai/dsh', version: '1.2.3', bin: { dsh: 'bin.js' } }));
      fs.writeFileSync(path.join(pkg, 'bin.js'), "console.log('1.2.3')");
    } else process.exitCode = 1;
  `);
  let chosen;
  const run = async (args, input, options) => {
    if (args[0] === 'describe') return { ok: true, output: 'hub\thttp://127.0.0.1:5617\nintegration\tdsh-acp\tDSH\t\t\tDSH_BIN\t\t' };
    if (args[1] === 'install') chosen = options.env.DSH_BIN;
    return { ok: true, output: '' };
  };
  const archive = path.join(target, 'deepseek-ai-dsh-1.2.3.tgz');
  let downloads = 0;
  const actions = createActions({ env, run, platform: 'linux', programDownloader: async () => {
    downloads++;
    return { ok: true, kind: 'npm-package', file_path: archive, version };
  } });
  const request = { integration, sourceId: 'npm', execute: true, autoInstall: true, requestId: randomUUID() };
  await writeFile(archive, 'changed');
  await assert.rejects(actions.harnessProgramDownload(request), /校验值|checksum|integrity/i);
  const failedRequestId = request.requestId;
  const failed = actions.programDownloadProgress(failedRequestId).download;
  assert.equal(failed.state, 'failed');
  assert.equal(failed.error?.code, 'DOWNLOAD_FAILED');
  assert.match(failed.error?.message ?? '', /校验值|checksum|integrity/i);
  assert.deepEqual(await actions.candidates(integration), []);
  await writeFile(archive, bytes);
  request.requestId = randomUUID();
  const pending = actions.harnessProgramDownload(request);
  const progress = await liveRate(actions, request.requestId);
  assert.equal(progress.phase, 'installing');
  assert.match(transferProgressView(progress).rate, /KiB\/s/);
  const installed = await pending;
  assert.equal(installed.kind, 'installed', installed.output);
  assert.equal((await actions.harnessProgramDownload(request)).kind, 'installed');
  assert.equal(downloads, 2);
  assert.deepEqual((await readdir(path.join(env.HARNESSHUB_UPDATE_STATE_DIR, 'programs', integration)))
    .filter(name => name.startsWith('.install-')), []);
  const retained = actions.programDownloads().find(item => item.request_id === failedRequestId);
  assert.equal(retained?.state, 'failed');
  assert.match(retained?.error?.message ?? '', /校验值|checksum|integrity/i);
  const restarted = createActions({ env, run });
  const [program] = await restarted.candidates(integration);
  assert.equal(program.version, version);
  const manager = new HarnessUpdateManager({ env, npmView: () => '1.2.4' });
  assert.equal((await manager.managedPrograms(integration))[0].path, program.path);
  assert.equal((await manager.managedPrograms(integration, { check: true }))[0].candidate_version, '1.2.4');
  assert.ok((await restarted.install({ integration, bin: program.path })).ok);
  assert.equal(chosen, program.path);
  assert.match(await readFile(chosen, 'utf8'), /1\.2\.3/);
});

test('MiniMax Code auto-install accepts a large archive without a size cap and rejects empty archives', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'managed-minimax-test-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const env = { ...process.env, HARNESSHUB_UPDATE_STATE_DIR: dir, HARNESSHUB_NPM_PREFIX: path.join(dir, 'npm-prefix') };
  const npmDir = path.join(env.HARNESSHUB_NPM_PREFIX, process.platform === 'win32' ? '' : 'lib', 'node_modules', 'npm', 'bin');
  const id = randomUUID(), version = '0.8.2', integration = 'minimax-code';
  const target = path.join(dir, 'downloads', id);
  const archive = path.join(target, `minimax-ai-code-${version}.tgz`);
  await mkdir(target, { recursive: true });
  await mkdir(npmDir, { recursive: true });
  await writeFile(archive, '');
  const mib = 1024 * 1024;
  const hash = createHash('sha512'), block = Buffer.alloc(mib);
  const archiveMiB = 257;
  for (let i = 0; i < archiveMiB; i++) hash.update(block);
  const digest = 'sha512-' + hash.digest('base64');
  await writeFile(path.join(npmDir, 'npm-cli.js'), `
    const fs = require('node:fs'), path = require('node:path'), args = process.argv.slice(2);
    if (args.join(' ') === 'view @minimax-ai/code@0.8.2 dist.integrity --json') console.log(JSON.stringify(${JSON.stringify(digest)}));
    else if (args[0] === 'install' && args.includes('--global=false') && fs.statSync(args.at(-1)).size === ${archiveMiB * mib}) {
      const pkg = path.join(process.cwd(), 'node_modules/@minimax-ai/code');
      fs.mkdirSync(pkg, { recursive: true });
      fs.writeFileSync(path.join(pkg, 'package.json'), JSON.stringify({ name: '@minimax-ai/code', version: '0.8.2', bin: { mcode: 'bin.js' } }));
      fs.writeFileSync(path.join(pkg, 'bin.js'), "console.log('0.8.2')");
    } else process.exitCode = 1;
  `);
  const run = async args => args[0] === 'describe'
    ? { ok: true, output: 'hub\thttp://127.0.0.1:5617\nintegration\tminimax-code\tMiniMax Code\t\t\tMCODE_BIN\t\t' }
    : { ok: true, output: '' };
  const actions = createActions({ env, run, platform: 'linux', programDownloader: async () => ({
    ok: true, kind: 'npm-package', file_path: archive, version,
  }) });
  const request = () => ({ integration, sourceId: 'npm', execute: true, autoInstall: true, requestId: randomUUID() });
  await assert.rejects(actions.harnessProgramDownload(request()), /程序包为空|archive is empty/);
  await truncate(archive, archiveMiB * mib);
  assert.equal((await actions.harnessProgramDownload(request())).kind, 'installed');
  assert.equal((await actions.candidates(integration))[0].version, version);
});

test('native Windows uses the same fixed official source instead of disabling downloads', async () => {
  const run = async args => args[0] === 'describe'
    ? { ok: true, output: 'hub\thttp://127.0.0.1:5617\nintegration\tcodex-app-server\tCodex\t\t\tCODEX_BIN\t\t\n' }
    : { ok: true, output: '' };
  const actions = createActions({ platform: 'win32', run,
    providers: async () => [{ integration: 'codex-app-server', harness: 'codex', display_name: 'Codex',
      downloads: [{ id: 'official', label: 'Official', kind: 'official-page', url: 'https://github.com/openai/codex' }] }],
    programDownloader: async () => ({ ok: true, kind: 'official-page', url: 'https://github.com/openai/codex' }),
  });
  const result = await actions.harnessProgramDownload({ integration: 'codex-app-server', sourceId: 'official', execute: true });
  assert.equal(result.ok, true);
  assert.equal(result.kind, 'official-page');
});

test('Linux Antigravity download publishes file growth before the CLI is installed', { skip: process.platform !== 'linux' }, async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'agy-progress-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const payload = '#!/bin/sh\necho 1.2.3\n#' + 'x'.repeat(65536) + '\n';
  const release = path.join(dir, 'fixture');
  await writeFile(release, payload);
  const manifest = { version: '1.2.3', sha512: createHash('sha512').update(payload).digest('hex'),
    url: 'https://storage.googleapis.com/antigravity-public/antigravity-cli/synthetic' };
  await writeFile(path.join(dir, 'curl'), [
    '#!/bin/sh', 'while [ "$#" -gt 0 ]; do',
    '  if [ "$1" = --output ]; then head -c 65536 "$TEST_RELEASE" > "$2"; sleep 2; tail -c +65537 "$TEST_RELEASE" >> "$2"; exit; fi',
    '  shift', 'done', "echo '" + JSON.stringify(manifest) + "'",
  ].join('\n'), { mode: 0o755 });
  const env = { ...process.env, PATH: dir + ':' + process.env.PATH, HARNESSHUB_UPDATE_STATE_DIR: dir, TEST_RELEASE: release };
  const actions = createActions({ env, run: async () => ({ ok: true, output: 'integration\tantigravity\tAntigravity\t\t\tANTIGRAVITY_BIN\t\t' }) });
  const requestId = randomUUID();
  const pending = actions.harnessProgramDownload({ requestId, integration: 'antigravity', sourceId: 'cli', execute: true, autoInstall: true });
  const progress = await liveRate(actions, requestId);
  assert.equal(progress.phase, 'downloading');
  assert.equal(progress.metric, 'file_bytes');
  assert.match(transferProgressView(progress).rate, /KiB\/s/);
  assert.equal((await pending).kind, 'installed');
  assert.ok(actions.programDownloadProgress(requestId).download.last_transfer.bytes_per_second > 0);
});
