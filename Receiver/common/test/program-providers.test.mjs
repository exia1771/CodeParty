import test from 'node:test';
import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { lstat, mkdir, mkdtemp, readFile, realpath, readdir, rm, symlink, utimes, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { HarnessUpdateManager } from '../harness-updates.mjs';
import { allProgramIntegrationNames, listProgramProviders, normalizeProgramDownloads, officialNpmUpdatePackage, resolveProgramExecutable } from '../program-providers.mjs';
import { setProgramProxy } from '../program-transfer.mjs';

const exec = promisify(execFile);
const fixed = { integration: 'codex-app-server', sourceId: 'npm', execute: true };
const errorCode = code => error => error?.code === code;

async function fixture(t, { withNpm = true } = {}) {
  const root = await mkdtemp(path.join(os.tmpdir(), 'harness-program-provider-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const prefix = path.join(root, 'prefix');
  await mkdir(prefix);
  const npmRoot = process.platform === 'win32' ? path.join(prefix, 'node_modules', 'npm') : path.join(prefix, 'lib', 'node_modules', 'npm');
  const npmEntry = path.join(npmRoot, 'bin', 'npm-cli.js');
  if (withNpm) { await mkdir(path.dirname(npmEntry), { recursive: true }); await writeFile(npmEntry, '// fixed test npm entry; no network\n'); }
  return { root, prefix, npmRoot, npmEntry, stateDir: path.join(root, 'state') };
}

function manager(f, options = {}) {
  return new HarnessUpdateManager({ stateDir: f.stateDir, npmPrefix: f.prefix, ...options });
}

test('program identity resolves only the registered Receiver configuration section on the supported platform', async () => {
  const config = { codex: { executable: 'synthetic-codex' }, dsh: { executable: 'synthetic-dsh' }, claude: { executable: 'synthetic-claude' } };
  assert.equal(await resolveProgramExecutable('codex-app-server', config, { platform: 'win32' }), 'synthetic-codex');
  assert.equal(await resolveProgramExecutable('dsh-acp', config, { platform: 'linux' }), 'synthetic-dsh');
  assert.equal(await resolveProgramExecutable('claude-code', config, { platform: 'win32' }), null);
  assert.equal(await resolveProgramExecutable('claude-code', config, { platform: 'linux' }), 'synthetic-claude');
  assert.equal(await resolveProgramExecutable('antigravity', config, { platform: 'linux' }), null);
  assert.equal(await resolveProgramExecutable('not-a-receiver', config), null);
});

test('Codex program inventory follows the same vanished desktop build as the native launcher, with no update adapter', async t => {
  const f = await fixture(t);
  const bin = path.join(f.root, 'OpenAI', 'Codex', 'bin');
  const vanished = path.join(bin, 'removed-build', 'codex.exe');
  const first = path.join(bin, 'older-build', 'codex.exe');
  const latest = path.join(bin, 'newer-build', 'codex.exe');
  for (const [entry, modified] of [[first, 1000], [latest, 2000]]) {
    await mkdir(path.dirname(entry), { recursive: true });
    await writeFile(entry, 'synthetic executable');
    await utimes(entry, modified, modified);
  }
  assert.equal(await resolveProgramExecutable('codex-app-server', { codex: { executable: first } }), first);
  assert.equal(await resolveProgramExecutable('codex-app-server', { codex: { executable: path.join(f.root, 'unrelated', 'codex.exe') } }), path.join(f.root, 'unrelated', 'codex.exe'));
  const resolved = await resolveProgramExecutable('codex-app-server', { codex: { executable: vanished } });
  assert.equal(resolved, latest);
  const updates = manager(f, { probeVersion: async () => '1.2.3' });
  const before = await updates.inspect({ harness: 'codex', executable: first });
  const after = await updates.inspect({ harness: 'codex', executable: resolved });
  assert.equal(after.install_id, before.install_id);
  assert.equal(after.source, 'desktop-app');
  assert.equal(after.installed_version, '1.2.3');
  assert.equal(after.update.supported, false);
});

test('only explicitly allowed implemented Receiver providers are listed for the actual platform', () => {
  const windows = allProgramIntegrationNames('win32');
  assert.deepEqual(windows, ['codex-app-server', 'dsh-acp', 'antigravity', 'minimax-code']);
  assert.deepEqual(allProgramIntegrationNames('linux'), ['codex-app-server', 'dsh-acp', 'claude-code', 'antigravity', 'minimax-code']);
  assert.deepEqual(listProgramProviders([], { platform: 'linux' }), []);
  assert.deepEqual(listProgramProviders(['unknown', 'claude-code'], { platform: 'win32' }), []);
  const providers = listProgramProviders([...windows, 'claude-code'], { platform: 'win32' });
  const codex = providers.find(provider => provider.harness === 'codex');
  const dsh = providers.find(provider => provider.harness === 'dsh');
  const agy = providers.find(provider => provider.harness === 'antigravity');
  const mcode = providers.find(provider => provider.harness === 'mcode');
  assert.equal(mcode.downloads.find(source => source.kind === 'npm-package').package_name, '@minimax-ai/code');
  assert.deepEqual(mcode.update_sources, [{ source: 'npm-global', adapter: 'npm', package_name: '@minimax-ai/code' }]);
  assert.equal(codex.downloads.find(source => source.kind === 'npm-package').package_name, '@openai/codex');
  assert.equal(dsh.downloads.find(source => source.kind === 'npm-package').package_name, '@deepseek-ai/dsh');
  assert.equal(agy.downloads.every(source => source.kind === 'official-page'), true);
  assert.deepEqual(agy.update_sources, []);
  assert.equal(officialNpmUpdatePackage('claude', '@anthropic-ai/claude-code'), true);
  assert.equal(officialNpmUpdatePackage('codex', '@deepseek-ai/dsh'), false);
  assert.equal(officialNpmUpdatePackage('antigravity', 'antigravity'), false);
  codex.downloads[0].package_name = 'other';
  assert.equal(listProgramProviders(['codex-app-server'])[0].downloads[0].package_name, '@openai/codex');
});

test('main program sources are alternatives; only the exact Claude Receiver SDK is an additional optional component', async () => {
  const sdkPackage = '@anthropic-ai/claude-agent-sdk';
  const manifest = JSON.parse(await readFile(new URL('../../claude-code/package.json', import.meta.url), 'utf8'));
  const providers = listProgramProviders(allProgramIntegrationNames('linux'), { platform: 'linux' });
  for (const provider of providers.filter(item => item.harness !== 'claude')) {
    assert.ok(provider.downloads.every(source => source.component_id === 'program' && source.component_label === provider.display_name && source.component_optional === false));
  }
  const claude = providers.find(provider => provider.harness === 'claude');
  const program = claude.downloads.filter(source => source.component_id === 'program');
  assert.deepEqual(program.map(source => source.kind), ['npm-package', 'official-page']);
  assert.ok(program.every(source => source.component_label === 'Claude Code' && source.component_optional === false && source.version === undefined));
  const sdk = claude.downloads.filter(source => source.component_id !== 'program');
  assert.deepEqual(sdk, [{ id: 'agent-sdk', label: sdk[0].label, kind: 'npm-package', package_name: sdkPackage,
    component_id: 'agent-sdk', component_label: 'Claude Agent SDK', component_optional: true, version: manifest.dependencies[sdkPackage] }]);
  assert.deepEqual(claude.update_sources, [{ source: 'npm-global', adapter: 'npm', package_name: '@anthropic-ai/claude-code' }]);
  assert.equal(officialNpmUpdatePackage('claude', sdkPackage), false);
  assert.deepEqual(listProgramProviders(['claude-code'], { platform: 'win32' }), []);
});

test('strict provider metadata rejects invalid component fields, conflicting alternatives, duplicate IDs and nonexact pins', () => {
  const npm = { id: 'npm', label: 'NPM', kind: 'npm-package', package_name: '@openai/codex' };
  const page = { id: 'official', label: 'Official', kind: 'official-page', url: 'https://example.com' };
  const strict = downloads => normalizeProgramDownloads(downloads, 'Codex', { strict: true });
  for (const extra of [{ component_id: '' }, { component_id: 'group/other' }, { component_id: null },
    { component_label: '' }, { component_label: '\u0000' }, { component_label: 123 }, { component_optional: 'true' },
    { component_optional: null }, { version: 'latest' }, { version: '^1.2.3' }, { version: '1.2.3\n' }, { version: null }]) {
    assert.throws(() => strict([{ ...npm, ...extra }]), /Invalid Receiver download source/);
  }
  assert.throws(() => strict([{ ...page, version: '1.2.3' }]), /Invalid Receiver download source/);
  assert.throws(() => strict([npm, { ...page, component_label: 'Different' }]), /Ambiguous Receiver/);
  assert.throws(() => strict([npm, { ...page, component_optional: true }]), /Ambiguous Receiver/);
  assert.throws(() => strict([npm, { ...page, id: npm.id }]), /Ambiguous Receiver/);
  assert.equal(strict([{ ...npm, version: '1.2.3-alpha.1+build' }])[0].version, '1.2.3-alpha.1+build');
});

test('official pages need the single confirmation and never create local files or start npm', async t => {
  const f = await fixture(t, { withNpm: false });
  const m = manager(f, { platform: 'win32', runner() { throw Error('unexpected execution'); }, npmView() { throw Error('unexpected npm'); } });
  await assert.rejects(m.downloadProgram({ ...fixed, sourceId: 'official', execute: false }), errorCode('EXECUTION_DISABLED'));
  await assert.rejects(m.downloadProgram({ ...fixed, execute: 'true' }), errorCode('EXECUTION_DISABLED'));
  assert.deepEqual(await m.downloadProgram({ ...fixed, sourceId: 'official' }),
    { ok: true, kind: 'official-page', url: 'https://github.com/openai/codex', integration: 'codex-app-server', harness: 'codex', source_id: 'official' });
  await assert.rejects(m.downloadProgram({ ...fixed, integration: 'claude-code', sourceId: 'official' }), errorCode('UNSUPPORTED_INTEGRATION'));
  await assert.rejects(m.downloadProgram({ ...fixed, integration: 'antigravity' }), errorCode('UNSUPPORTED_SOURCE'));
  assert.equal((await m.downloadProgram({ ...fixed, integration: 'antigravity', sourceId: 'cli' })).url,
    'https://antigravity.google/docs/getting-started?tab=cli');
  await assert.rejects(m.downloadProgram({ ...fixed, packageName: 'unrelated' }), errorCode('INVALID_ARGUMENT'));
  await assert.rejects(m.downloadProgram({ ...fixed, destination: f.root }), errorCode('INVALID_ARGUMENT'));
  await assert.rejects(m.downloadProgram({ ...fixed, sourceId: '../file' }), errorCode('INVALID_ARGUMENT'));
  await assert.rejects(lstat(f.stateDir), errorCode('ENOENT'));
});

test('NPM download packs one fixed official exact version into a unique verified directory, never installing', async t => {
  const f = await fixture(t);
  const version = '1.2.3-alpha.1+build';
  const payload = Buffer.from('fixed downloaded test package');
  const calls = [];
  const m = manager(f, { npmView: name => { assert.equal(name, '@openai/codex'); return version; }, runner: async request => {
    calls.push(request);
    assert.equal(request.file, process.execPath);
    assert.equal(request.npmEntry, await realpath(f.npmEntry));
    assert.deepEqual(request.args, ['pack', `@openai/codex@${version}`, '--json', '--ignore-scripts', '--pack-destination', request.destination, '--cache', request.cacheDir]);
    assert.equal(request.cwd, request.destination);
    const filename = 'openai-codex-1.2.3-alpha.1+build.tgz';
    await writeFile(path.join(request.destination, filename), payload);
    return { ok: true, stdout: JSON.stringify([{ name: request.packageName, version, filename, size: payload.length }]) };
  } });
  const first = await m.downloadProgram(fixed);
  const second = await m.downloadProgram(fixed);
  assert.equal(first.kind, 'npm-package');
  assert.equal(first.version, version);
  assert.equal(first.package_name, '@openai/codex');
  assert.equal(first.size_bytes, payload.length);
  assert.deepEqual(await readFile(first.file_path), payload);
  assert.notEqual(first.file_path, second.file_path);
  assert.equal(path.dirname(path.dirname(first.file_path)), await realpath(path.join(f.stateDir, 'downloads')));
  assert.equal(calls.length, 2);
  assert.deepEqual(await readdir(f.stateDir), ['downloads']); // no installs/jobs/maintenance/global allow switch
});

test('the download-only SDK uses the Receiver pin instead of latest; obtaining it never grants update permission', async t => {
  const f = await fixture(t);
  const sdk = listProgramProviders(['claude-code'], { platform: 'linux' })[0].downloads.find(source => source.id === 'agent-sdk');
  let packs = 0;
  const m = manager(f, { platform: 'linux', probeVersion: async () => sdk.version,
    npmView: () => { throw new Error('a pinned SDK must not query latest'); }, runner: async request => {
      packs++;
      assert.equal(request.operation, 'download');
      assert.equal(request.packageName, sdk.package_name);
      assert.equal(request.version, sdk.version);
      assert.deepEqual(request.args, ['pack', `${sdk.package_name}@${sdk.version}`, '--json', '--ignore-scripts', '--pack-destination', request.destination, '--cache', request.cacheDir]);
      const filename = `anthropic-ai-claude-agent-sdk-${sdk.version}.tgz`;
      await writeFile(path.join(request.destination, filename), 'sdk fixture');
      return { ok: true, stdout: JSON.stringify([{ name: sdk.package_name, version: sdk.version, filename, size: 11 }]) };
    } });
  const request = { integration: 'claude-code', sourceId: sdk.id, execute: true };
  await assert.rejects(m.downloadProgram({ ...request, execute: false }), errorCode('EXECUTION_DISABLED'));
  await assert.rejects(m.downloadProgram({ ...request, version: '999.0.0' }), errorCode('INVALID_ARGUMENT'));
  const result = await m.downloadProgram(request);
  assert.equal(result.version, sdk.version);
  assert.equal(result.package_name, sdk.package_name);
  assert.equal(await readFile(result.file_path, 'utf8'), 'sdk fixture');
  assert.equal(packs, 1);
  assert.deepEqual(await readdir(f.stateDir), ['downloads']);

  // Even an SDK placed in the same npm global prefix is not an approved CLI update target.
  const sdkRoot = path.join(path.dirname(f.npmRoot), ...sdk.package_name.split('/'));
  const executable = path.join(sdkRoot, 'bin', 'fixture.js');
  await mkdir(path.dirname(executable), { recursive: true });
  await writeFile(path.join(sdkRoot, 'package.json'), JSON.stringify({ name: sdk.package_name, version: sdk.version, bin: { fixture: 'bin/fixture.js' } }));
  await writeFile(executable, '// never execute this fixture\n');
  const install = await m.inspect({ harness: 'claude', executable, npmPrefix: f.prefix });
  assert.equal(install.package_name, sdk.package_name);
  assert.equal(install.update.supported, false);
  await assert.rejects(m.request({ installId: install.install_id, toVersion: '999.0.0', execute: true }), errorCode('UNSUPPORTED_SOURCE'));
  assert.equal(packs, 1);
});

test('the actual process path invokes only the selected npm-cli and exact pack argument array', async t => {
  const f = await fixture(t);
  const proxy = 'http://fixture-proxy.example:8080';
  await setProgramProxy(f.stateDir, { mode: 'proxy', url: proxy, no_proxy: 'localhost' }, {});
  // A synthetic npm script, not a real registry request. This exercises the
  // actual Node entry, child-only proxy configuration, and observed cache
  // progress as well as the injected-runner tests.
  await writeFile(f.npmEntry, `const fs=require('node:fs'),path=require('node:path');
    const a=process.argv.slice(2);
    if(process.env.HTTP_PROXY!==${JSON.stringify(proxy)} || process.env.npm_config_https_proxy!==${JSON.stringify(proxy)} || process.env.NO_PROXY!=='localhost') process.exitCode=3;
    else if(a[0]==='view' && a[1]==='@deepseek-ai/dsh' && a[2]==='version' && a[3]==='--json' && a.length===4) console.log(JSON.stringify('2.3.4'));
    else if(a[0]==='pack' && a[1]==='@deepseek-ai/dsh@2.3.4' && a[2]==='--json' && a[3]==='--ignore-scripts' && a[4]==='--pack-destination' && a[6]==='--cache' && a.length===8 && process.env.npm_config_cache===a[7]){
      const content=path.join(a[7],'_cacache','content-v2','synthetic'); fs.mkdirSync(content,{recursive:true});
      fs.writeFileSync(path.join(content,'new-bytes'),Buffer.alloc(4096));
      const filename='deepseek-ai-dsh-2.3.4.tgz'; fs.writeFileSync(path.join(a[5],filename),'fixture');
      console.log(JSON.stringify([{name:'@deepseek-ai/dsh',version:'2.3.4',filename,size:7}]));
    } else process.exitCode=2;`);
  const progress = [];
  const result = await manager(f).downloadProgram({ integration: 'dsh-acp', sourceId: 'npm', execute: true,
    onProgress: sample => progress.push(sample) });
  assert.equal(result.version, '2.3.4');
  assert.equal(await readFile(result.file_path, 'utf8'), 'fixture');
  assert.ok(progress.length >= 2);
  assert.equal(progress[0].bytes_received, 0);
  assert.equal(progress.at(-1).bytes_received, 4096);
  assert.equal(progress.at(-1).total_bytes, null);
  assert.equal(progress.at(-1).metric, 'npm_cache_bytes');
  assert.equal(progress.at(-1).phase, 'downloading');
  assert.equal((await readdir(f.stateDir)).some(name => name.startsWith('download-cache-')), false);
});

test('missing or escaped npm entry and non-exact versions fail before packing', async t => {
  const f = await fixture(t, { withNpm: false });
  const never = () => { throw Error('must not execute pack'); };
  const missing = manager(f, { runner: never, npmView: never });
  await assert.rejects(missing.downloadProgram(fixed), error => error.code === 'NPM_ENTRY_UNAVAILABLE' && error.details.official_url === 'https://github.com/openai/codex');
  const outside = path.join(f.root, 'foreign-npm');
  await mkdir(path.join(outside, 'bin'), { recursive: true });
  await writeFile(path.join(outside, 'bin', 'npm-cli.js'), '// fixed unrelated entry');
  await mkdir(path.dirname(f.npmRoot), { recursive: true });
  try {
    await symlink(outside, f.npmRoot, process.platform === 'win32' ? 'junction' : 'dir');
    await assert.rejects(missing.downloadProgram(fixed), errorCode('NPM_ENTRY_UNAVAILABLE'));
    await rm(f.npmRoot); // Only the fixture link itself.
  } catch (error) { if (!['EPERM', 'EACCES'].includes(error.code)) throw error; }
  await mkdir(path.dirname(f.npmEntry), { recursive: true });
  await writeFile(f.npmEntry, '// fixed test entry');
  for (const version of ['latest', '1.02.3', '1.2.3-..', '1.2.3-001', '1.2.3;not-a-version', null])
    await assert.rejects(manager(f, { npmView: () => version, runner: never }).downloadProgram(fixed), errorCode('CANDIDATE_UNAVAILABLE'));
  await assert.rejects(lstat(f.stateDir), errorCode('ENOENT'));
});

test('pack receipt mismatch, traversal, missing/directory output, size mismatch and runner failure never report a downloaded package', async t => {
  const f = await fixture(t);
  const outside = path.join(f.root, 'outside.tgz');
  await writeFile(outside, 'fixed outside data');
  const normal = { name: '@openai/codex', version: '1.2.3', filename: 'openai-codex-1.2.3.tgz' };
  for (const [mode, patch] of [['wrong-name', { name: 'unrelated' }], ['version', { version: '1.2.4' }],
    ['traversal', { filename: '../outside.tgz' }], ['absolute', { filename: outside }], ['missing', {}],
    ['directory', {}], ['size', { size: 999 }]]) {
    const m = manager(f, { npmView: () => normal.version, runner: async request => {
      const file = path.join(request.destination, normal.filename);
      if (mode === 'directory') await mkdir(file);
      else if (!['missing', 'traversal', 'absolute'].includes(mode)) await writeFile(file, 'fixture');
      return { ok: true, stdout: JSON.stringify([{ ...normal, ...patch }]) };
    } });
    await assert.rejects(m.downloadProgram(fixed), errorCode('DOWNLOAD_VERIFY_FAILED'), mode);
  }
  await assert.rejects(manager(f, { npmView: () => normal.version, runner: async () => ({ ok: false }) }).downloadProgram(fixed), errorCode('DOWNLOAD_FAILED'));
  assert.equal(await readFile(outside, 'utf8'), 'fixed outside data');
});

test('CLI lists platform providers and refuses arbitrary download options; official page is returned, never opened', async () => {
  const cli = fileURLToPath(new URL('../../scripts/harness-updates-cli.mjs', import.meta.url));
  const run = async (...args) => {
    const output = await exec(process.execPath, [cli, ...args], { windowsHide: true, timeout: 10_000 });
    return JSON.parse(output.stdout);
  };
  const result = await run('downloads', '--all');
  assert.deepEqual(result.providers.map(provider => provider.integration), allProgramIntegrationNames());
  assert.equal((await run('download', '--integration', 'codex-app-server', '--source', 'official', '--execute')).url,
    'https://github.com/openai/codex');
  for (const [args, code] of [
    [['download', '--integration', 'codex-app-server', '--source', 'npm'], 'EXECUTION_DISABLED'],
    [['download', '--integration', 'codex-app-server', '--source', 'official', '--execute', '--package', 'unrelated'], 'INVALID_ARGUMENT'],
  ]) await assert.rejects(run(...args), error => JSON.parse(error.stdout).code === code);
});

test('download provider labels and mismatch errors follow explicit language option', async () => {
  const zhProviders = listProgramProviders(['antigravity'], { platform: 'win32', lang: 'zh-CN' });
  const enProviders = listProgramProviders(['antigravity'], { platform: 'win32', lang: 'en' });
  assert.notEqual(zhProviders[0].downloads[0].label, enProviders[0].downloads[0].label);
  assert.equal(enProviders[0].downloads[0].label, 'Official downloads');

  const cli = fileURLToPath(new URL('../../scripts/harness-updates-cli.mjs', import.meta.url));
  const runLang = async lang => {
    try {
      await exec(process.execPath, [cli, '--lang', lang, 'unknown-cmd'], { windowsHide: true, timeout: 10_000 });
      assert.fail('expected CLI error');
    } catch (error) {
      return JSON.parse(error.stdout);
    }
  };
  const zhOut = await runLang('zh-CN');
  const enOut = await runLang('en');
  assert.match(zhOut.message, /未知命令/);
  assert.match(enOut.message, /Unknown command/);
});
