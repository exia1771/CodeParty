import { test } from 'node:test';
import assert from 'node:assert/strict';
import { programRows, jobsForProgram, installSource } from '../app/src/lib/program-list.ts';

const codex = {
  integration: 'codex-app-server', harness: 'codex', display_name: 'Codex', downloads: [
    { id: 'npm', kind: 'npm-package', label: 'NPM 程序包', package_name: '@openai/codex' },
    { id: 'official', kind: 'official-page', label: '官方发布页', url: 'https://example.invalid/codex' },
  ],
};
const claude = {
  integration: 'claude-code', harness: 'claude', display_name: 'Claude Code', downloads: [
    { id: 'npm', kind: 'npm-package', label: 'NPM 程序包', package_name: '@anthropic-ai/claude-code', component_id: 'program', component_label: 'Claude Code' },
    { id: 'official', kind: 'official-page', label: '官方发布页', url: 'https://example.invalid/claude', component_id: 'program', component_label: 'Claude Code' },
    { id: 'agent-sdk', kind: 'npm-package', label: '固定依赖', package_name: '@anthropic-ai/claude-agent-sdk', version: '0.3.319', component_id: 'agent-sdk', component_label: 'Claude Agent SDK', component_optional: true },
  ],
};
function install(id, executable, extra = {}) {
  return {
    install_id: id, harness: 'codex', source: 'npm-global', entry_point: executable,
    installed_version: '1.0.0', candidate_version: '1.1.0', package_name: '@openai/codex',
    update: { supported: true, available: true, state: 'available' }, ...extra,
  };
}
function target(name, updates, executable = null) { return { target: name, updates, executable }; }

test('one compact row per physical install; no second download-only card for an installed provider', () => {
  const shared = install('hi_one', '/opt/codex');
  const second = install('hi_two', '/home/demo/bin/codex', { candidate_version: '1.0.0', update: { supported: true, available: false, state: 'up_to_date' } });
  const rows = programRows([codex, claude], [
    { name: codex.integration, targets: [target('codex', shared), target('codex@shared', shared), target('codex@other', second)] },
    { name: 'unimplemented', targets: [target('unimplemented', install('hi_unlisted', '/not-visible'))] },
  ]);
  assert.deepEqual(rows.map(row => [row.name, row.path, row.action]), [
    ['Codex', '/opt/codex', 'update'], ['Codex', '/home/demo/bin/codex', null], ['Claude Code', null, 'download'],
    ['Claude Agent SDK', null, 'download'],
  ]);
  assert.equal(rows[0].card.targets.length, 2);
  assert.equal(rows[1].version, '1.0.0');
  const sdk = rows[3];
  assert.equal(sdk.optional, true);
  assert.equal(sdk.version, '0.3.319');
  assert.equal(sdk.source.id, 'agent-sdk');
  assert.equal(sdk.latestJob, null);
});

test('managed files supply installed rows without an instance or a recent download receipt', () => {
  const copy = { path: '/private/codex/bin/codex.js', version: '1.0.0' };
  const provider = { ...codex, managed_installs: [copy] };
  const [row] = programRows([provider], []);
  assert.deepEqual([row.path, row.version, row.action], [copy.path, copy.version, null]);
  const rows = programRows([provider], [{ name: codex.integration, targets: [target('codex', install('id', copy.path))] }]);
  assert.equal(rows.length, 1);
  assert.equal(rows[0].managed.path, copy.path);
  assert.equal(rows[0].action, 'update');
  assert.equal(programRows([{ ...provider, managed_installs: [{ ...copy, candidate_version: '1.1.0' }] }], [])[0].action, 'install-newer');
});

test('unknown or unconfigured installation never gains update authority', () => {
  const missing = install(null, '/configured/missing', { installed_version: null });
  const rows = programRows([codex, claude], [
    { name: codex.integration, targets: [target('codex', missing), target('codex@same', missing)] },
    { name: claude.integration, targets: [target('claude', null, '/configured/claude')] },
  ]);
  assert.equal(rows.length, 3);
  assert.deepEqual(rows.map(row => [row.path, row.version, row.action]), [
    ['/configured/missing', null, 'download'], ['/configured/claude', null, 'download'],
    [null, '0.3.319', 'download'],
  ]);
});

test('persistent active update retains one install row, known launch entry and no repeat action', () => {
  const active = { job_id: 'job', install_id: 'hi_one', harness: 'codex', state: 'installing',
    from_version: '1.0.0', to_version: '1.1.0', updated_at: '2026-11-26T13:00:00Z' };
  const rows = programRows([codex], [{ name: codex.integration, targets: [
    target('codex', install('hi_one', '/old/package/bin.js', { launch_entry: '/prefix/bin/codex', installed_version: null })),
  ] }], [active]);
  assert.equal(rows[0].action, null);
  assert.equal(rows[0].activeJob.job_id, active.job_id);
  assert.equal(rows[0].path, '/prefix/bin/codex');
  assert.equal(rows[0].version, null, 'unverified installed version is not invented during installation');
  const restoring = { ...active, state: 'failed', restore_managed: true, restore_targets: ['codex'], restoration: { state: 'restoring' } };
  assert.equal(programRows([codex], [{ name: codex.integration, targets: [
    target('codex', install('hi_one', '/prefix/bin/codex')),
  ] }], [restoring])[0].action, null);
});

test('failed historical job stays in a missing-entry row without authorizing its update or another physical install', () => {
  const missing = install(null, '/prefix/bin/codex', { installed_version: null, error_code: 'ENTRY_MISSING' });
  const failingJob = { job_id: 'known', harness: 'codex', install_id: 'old-id', entry_point: '/old/package/bin.js',
    launch_entry: '/prefix/bin/codex', state: 'failed', updated_at: '2026-11-26T13:00:00Z', error: { code: 'VERSION_MISMATCH' } };
  const unrelated = { ...failingJob, job_id: 'unrelated', launch_entry: '/other/bin/codex' };
  const wrongHarness = { ...failingJob, job_id: 'wrong', harness: 'claude' };
  const row = programRows([codex], [{ name: codex.integration, targets: [target('codex', missing)] }],
    [failingJob, unrelated, wrongHarness])[0];
  assert.equal(row.action, 'download');
  assert.equal(row.latestJob.job_id, 'known');
  assert.deepEqual(jobsForProgram(row, [failingJob, unrelated, wrongHarness]).map(item => item.job_id), ['known']);
});

test('one click chooses the CLI package or native installer for each provider', () => {
  assert.equal(installSource(codex).id, 'npm');
  assert.equal(installSource(claude).id, 'npm');
  assert.equal(installSource({ integration: 'antigravity', downloads: [{ id: 'cli' }] }).id, 'cli');
});
