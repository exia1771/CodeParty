import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import provider, { resolveOfficialExecutable } from '../program-management.mjs';
import {
  allProgramIntegrationNames, listProgramProviders, programPathMismatch, programProviderForHarness,
  programProviderForSettingsSection, resolveProgramExecutable,
} from '../../common/program-providers.mjs';

async function fixture(layout) {
  const root = await mkdtemp(path.join(tmpdir(), 'mcode-provider-'));
  const packageRoot = layout === 'win32'
    ? path.join(root, 'releases', '0.8.2', 'node_modules', '@minimax-ai', 'code')
    : path.join(root, 'releases', '0.8.2', 'lib', 'node_modules', '@minimax-ai', 'code');
  await mkdir(packageRoot, { recursive: true });
  await writeFile(path.join(packageRoot, 'package.json'), JSON.stringify({ name: '@minimax-ai/code', bin: { mcode: 'cli.js', 'mcode-tools': 'tools.js' } }));
  await writeFile(path.join(packageRoot, 'cli.js'), '');
  await writeFile(path.join(root, 'current'), '0.8.2\n');
  const launcher = layout === 'win32' ? path.join(root, 'mcode.cmd') : path.join(root, 'bin', 'mcode');
  await mkdir(path.dirname(launcher), { recursive: true });
  await writeFile(launcher, '');
  return { root, launcher, cli: path.join(packageRoot, 'cli.js') };
}

test('provider matches the Receiver program contract and registry', () => {
  assert.equal(provider.version, 1);
  assert.equal(provider.integration, 'minimax-code');
  assert.equal(provider.harness, 'mcode');
  assert.equal(provider.settings_section, 'minimax');
  assert.equal(provider.display_name, 'MiniMax Code');
  assert.deepEqual([...provider.platforms], ['win32', 'linux']);
  assert.deepEqual(provider.update_sources.map(item => item.package_name), ['@minimax-ai/code']);
  assert.ok(provider.downloads.some(item => item.kind === 'npm-package' && item.package_name === '@minimax-ai/code'));
  assert.ok(provider.downloads.some(item => item.kind === 'official-page' && item.url.startsWith('https://github.com/MiniMax-AI/minimax-code')));

  assert.ok(allProgramIntegrationNames('win32').includes('minimax-code'));
  assert.ok(allProgramIntegrationNames('linux').includes('minimax-code'));
  assert.equal(programProviderForHarness('mcode')?.integration, 'minimax-code');
  const listed = listProgramProviders(['minimax-code'], { platform: 'linux', lang: 'en' })[0];
  assert.equal(listed.display_name, 'MiniMax Code');
  assert.ok(listed.downloads.some(item => item.label === 'NPM package'));
  assert.ok(listed.downloads.some(item => item.label === 'Official repository and setup'));
});

test('settings section maps to the provider while its harness stays mcode', async t => {
  assert.equal(programProviderForSettingsSection('minimax')?.integration, 'minimax-code');
  assert.equal(programProviderForSettingsSection('mcode'), null);

  const f = await fixture(process.platform === 'win32' ? 'win32' : 'linux');
  const previous = process.env.MCODE_INSTALL_DIR;
  process.env.MCODE_INSTALL_DIR = f.root;
  t.after(async () => {
    if (previous === undefined) delete process.env.MCODE_INSTALL_DIR;
    else process.env.MCODE_INSTALL_DIR = previous;
    await rm(f.root, { recursive: true, force: true });
  });
  assert.equal(await resolveProgramExecutable('minimax-code', { minimax: { executable: f.launcher } }), f.cli);

  process.env.MCODE_INSTALL_DIR = path.join(f.root, 'absent');
  assert.equal(await resolveProgramExecutable('minimax-code', { mcode: { executable: f.launcher } }), null);
  assert.match(await programPathMismatch('codex', f.cli), /MiniMax Code/);
});

test('official POSIX installer layout resolves to the release cli.js', async t => {
  const f = await fixture('linux');
  t.after(() => rm(f.root, { recursive: true, force: true }));
  assert.equal(await resolveOfficialExecutable({}, { platform: 'linux', root: f.root }), f.cli);
  assert.equal(await resolveOfficialExecutable({ executable: f.launcher }, { platform: 'linux', root: f.root }), f.cli);
  assert.equal(await resolveOfficialExecutable({ executable: f.root }, { platform: 'linux', root: f.root }), f.cli);
  assert.equal(await resolveOfficialExecutable({ executable: f.cli }, { platform: 'linux', root: f.root }), null);
});

test('official Windows launcher resolves without the npm-shim parser', async t => {
  const f = await fixture('win32');
  t.after(() => rm(f.root, { recursive: true, force: true }));
  assert.equal(await resolveOfficialExecutable({}, { platform: 'win32', root: f.root }), f.cli);
  assert.equal(await resolveOfficialExecutable({ executable: f.launcher }, { platform: 'win32', root: f.root }), f.cli);
  const npmShim = path.join(tmpdir(), 'npm-global', 'mcode.cmd');
  assert.equal(await resolveOfficialExecutable({ executable: npmShim }, { platform: 'win32', root: f.root }), null);
});

test('missing, malformed, or escaping release pointers fall back to the configured entry', async t => {
  const f = await fixture('linux');
  t.after(() => rm(f.root, { recursive: true, force: true }));
  await writeFile(path.join(f.root, 'current'), '../0.8.2\n');
  assert.equal(await resolveOfficialExecutable({ executable: f.launcher }, { platform: 'linux', root: f.root }), null);

  await writeFile(path.join(f.root, 'current'), '0.8.2\n');
  const packageRoot = path.join(f.root, 'releases', '0.8.2', 'lib', 'node_modules', '@minimax-ai', 'code');
  await writeFile(path.join(packageRoot, 'package.json'), JSON.stringify({ bin: { mcode: '../../../../escape.js' } }));
  assert.equal(await resolveOfficialExecutable({}, { platform: 'linux', root: f.root }), null);

  const other = path.join(f.root, 'other', 'mcode');
  assert.equal(await resolveOfficialExecutable({ executable: other }, { platform: 'linux', root: f.root }), null);
  assert.equal(await resolveOfficialExecutable({}, { platform: 'linux', root: path.join(f.root, 'absent') }), null);
});
