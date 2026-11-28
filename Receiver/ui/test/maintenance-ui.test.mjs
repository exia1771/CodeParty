import { test } from 'node:test';
import assert from 'node:assert/strict';

import {
  candidateAvailable,
  canRequestMaintenance,
  canRestoreInstall,
  checkFailureMessage,
  didNotSubmitUpdate,
  groupInstalls,
  groupMaintainable,
  installStatus,
  installWriteBlocked,
  instancesGone,
  jobInProgress,
  matchesUpdateJob,
  serverManagedJob,
  serviceStopped,
  shouldRestore,
} from '../app/src/lib/maintenance.ts';

function install(overrides = {}) {
  return {
    version: 1, harness: 'claude', install_id: 'hi_test', source: 'npm-global',
    installed_version: '1.2.3', running_version: null, candidate_version: '1.3.0',
    update: { state: 'available', available: true, supported: true, adapter: 'npm' },
    running: { instances: 0, busy: false, maintenance: false },
    ...overrides,
  };
}

test('candidateAvailable is strictly newer; equal, older and unknown are false', () => {
  assert.equal(candidateAvailable('1.2.3', '1.3.0'), true);
  assert.equal(candidateAvailable('1.2.3', '1.2.3'), false);
  assert.equal(candidateAvailable('1.2.3', '1.2.0'), false);
  assert.equal(candidateAvailable(null, '1.3.0'), false);
  assert.equal(candidateAvailable('1.2.3', null), false);
});

test('maintenance requires a real available update; explicit confirmation is enforced by the request', () => {
  assert.equal(canRequestMaintenance(install()), true);
  assert.equal(canRequestMaintenance(install({ update: { ...install().update, available: false } })), false);
  assert.equal(canRequestMaintenance(install({ install_id: null })), false);
});

test('an active install or server-owned restoration cannot grant a new update', () => {
  const active = { job_id: 'one', state: 'installing', from_version: '1.2.3', to_version: '1.3.0' };
  const restoring = { ...active, state: 'failed', restore_managed: true, restore_targets: ['dsh-acp'], restoration: { state: 'pending' } };
  assert.equal(jobInProgress(active), true);
  assert.equal(jobInProgress(restoring), true);
  assert.equal(jobInProgress({ ...restoring, restoration: { state: 'restoring' } }), true);
  assert.equal(jobInProgress({ ...restoring, restoration: null }), true);
  assert.equal(jobInProgress({ ...restoring, restoration: { state: 'skipped' } }), false);
  assert.equal(jobInProgress({ ...restoring, restoration: { state: 'succeeded' } }), false);
  for (const item of [
    install({ active_job: active }),
    install({ active_job: restoring }),
    install({ update: { ...install().update, state: 'updating' } }),
    install({ update: { ...install().update, state: 'restoring' } }),
    install({ running: { ...install().running, maintenance: true } }),
  ]) {
    assert.equal(installWriteBlocked(item), true);
    assert.equal(canRequestMaintenance(item), false);
  }
  assert.equal(installStatus(install({ active_job: active, error_code: 'ENTRY_MISSING' })).kind, 'updating',
    'an entry temporarily absent during install is not an unknown completed version');
  assert.equal(installStatus(install({ active_job: restoring })).kind, 'restoring');
});

test('request loss requires matching durable receipt; only explicit pre-submission rejection permits local restoration', () => {
  assert.equal(didNotSubmitUpdate(null), false);
  assert.equal(didNotSubmitUpdate({ ok: false, output: 'timeout' }), false);
  assert.equal(didNotSubmitUpdate({ ok: true }), false);
  assert.equal(didNotSubmitUpdate({ ok: false, job_submitted: false }), true);
  assert.equal(didNotSubmitUpdate({ ok: true, up_to_date: true, job: null }), true);
  const job = { job_id: 'one', request_id: 'req', install_id: 'hi_test', to_version: '1.3.0', restore_targets: [] };
  assert.equal(matchesUpdateJob(job, 'req', 'hi_test', '1.3.0'), true);
  assert.equal(matchesUpdateJob(job, 'other', 'hi_test', '1.3.0'), false);
  assert.equal(matchesUpdateJob(job, 'req', 'another', '1.3.0'), false);
  assert.equal(matchesUpdateJob(job, 'req', 'hi_test', '1.2.0'), false);
  assert.equal(serverManagedJob(job), true, 'even an empty durable restoration plan owns the job');
  assert.equal(serverManagedJob(null, true), true);
  assert.equal(serverManagedJob(null), false);
  assert.equal(didNotSubmitUpdate({ ok: false, job_submitted: false, job }), false, 'contradictory response cannot prove no submission');
  assert.equal(canRestoreInstall(install(), install(), '1.2.3'), true);
  for (const changed of [install({ install_id: 'other' }), install({ error_code: 'ENTRY_MISSING' }),
    install({ installed_version: '0.1.0' }), install({ installed_version: null })]) {
    assert.equal(canRestoreInstall(changed, install(), '1.2.3'), false);
  }
});

test('check-all keeps each failed target and reason visible', () => {
  const list = [
    { ok: true, target: 'claude-code' },
    { ok: false, target: 'dsh-acp', error: { code: 'ENTRY_MISSING', message: '无法识别入口。' } },
    { ok: false, target: 'codex-app-server@work', error: { code: 'CHECK_FAILED' } },
  ];
  assert.equal(checkFailureMessage(list), 'dsh-acp：ENTRY_MISSING：无法识别入口。\ncodex-app-server@work：CHECK_FAILED：检查失败。');
  assert.equal(checkFailureMessage(list, 'en'), 'dsh-acp: ENTRY_MISSING: 无法识别入口。\ncodex-app-server@work: CHECK_FAILED: Check failed.');
});
test('groupMaintainable deduplicates a physical install and drops latest/disabled entries', () => {
  const shared = install();
  const targets = [
    { target: 'claude', updates: shared },
    { target: 'claude@2', updates: shared },
    { target: 'claude@latest', updates: install({ install_id: 'hi_latest', update: { ...install().update, available: false, state: 'up_to_date' } }) },
  ];
  const groups = groupMaintainable(targets);
  assert.equal(groups.length, 1);
  assert.equal(groups[0].targets.length, 2);
});

test('stop evidence rejects deactivating, unknown and missing states', () => {
  assert.equal(serviceStopped('inactive'), true);
  assert.equal(serviceStopped('failed'), true);
  assert.equal(serviceStopped('inactive', 123), false);
  assert.equal(serviceStopped('failed', 456), false);
  assert.equal(serviceStopped('inactive', 0), true);
  assert.equal(serviceStopped('active'), false);
  assert.equal(serviceStopped('deactivating'), false);
  assert.equal(serviceStopped('activating'), false);
  assert.equal(serviceStopped('unknown'), false);
  assert.equal(serviceStopped(undefined), false);
});

test('missing instance data is unknown, not zero live instances', () => {
  assert.equal(instancesGone({ alive: 0 }), true);
  assert.equal(instancesGone({ alive: 1 }), false);
  assert.equal(instancesGone(null), false);
  assert.equal(instancesGone(undefined), false);
});

test('services are restored before an update starts or only after a confirmed terminal job', () => {
  assert.equal(shouldRestore(false, null), true);
  assert.equal(shouldRestore(true, 'requested'), false);
  assert.equal(shouldRestore(true, 'draining'), false);
  assert.equal(shouldRestore(true, 'installing'), false);
  assert.equal(shouldRestore(true, 'verifying'), false);
  assert.equal(shouldRestore(true, 'unknown'), false);
  assert.equal(shouldRestore(true, 'succeeded'), true);
  assert.equal(shouldRestore(true, 'failed'), true);
  assert.equal(shouldRestore(true, 'blocked'), true);
  assert.equal(shouldRestore(true, 'cancelled'), true);
});


test('global cards include latest/read-only installs and merge targets of the same install', () => {
  const available = install();
  const latest = install({ install_id: 'hi_latest', update: { ...install().update, available: false, state: 'up_to_date' } });
  const sdk = install({ install_id: 'hi_sdk', source: 'sdk', update: { ...install().update, available: false, supported: false, state: 'unsupported', reason: 'bundled_with_host' } });
  const cards = groupInstalls([
    { target: 'a', updates: available },
    { target: 'b', updates: available },
    { target: 'c', updates: latest },
    { target: 'd', updates: sdk },
  ]);
  assert.equal(cards.length, 3);
  assert.equal(cards.find(card => card.key === 'hi_test')?.targets.length, 2);
  assert.ok(cards.some(card => card.key === 'hi_latest'));
  assert.ok(cards.some(card => card.key === 'hi_sdk'));
});


test('display status distinguishes unchecked, unknown, latest, blocked and read-only', () => {
  assert.equal(installStatus(install()).text, '有可用更新');
  assert.equal(installStatus(install({ update: { ...install().update, available: true, state: 'blocked' } })).text, '有更新，等待相关接收端空闲');
  assert.equal(installStatus(install({ update: { ...install().update, available: false, state: 'unknown' }, candidate_version: null })).text, '尚未检查');
  assert.equal(installStatus(install({
    update: { ...install().update, available: false, state: 'unknown' },
    candidate_version: null, candidate_checked_at: '2026-11-25T00:00:00Z',
  })).text, '版本未知');
  assert.equal(installStatus(install({ update: { ...install().update, available: false, state: 'up_to_date' } })).text, '已是最新');
  assert.equal(installStatus(install({ update: { ...install().update, available: false, supported: false }, source: 'sdk' })).text, '只读来源');

  assert.equal(installStatus(install(), 'en').text, 'Update available');
  assert.equal(installStatus(install({ update: { ...install().update, available: true, state: 'blocked' } }), 'en').text, 'Update ready, waiting for idle receivers');
  assert.equal(installStatus(install({ update: { ...install().update, available: false, state: 'unknown' }, candidate_version: null }), 'en').text, 'Not checked yet');
  assert.equal(installStatus(install({
    update: { ...install().update, available: false, state: 'unknown' },
    candidate_version: null, candidate_checked_at: '2026-11-25T00:00:00Z',
  }), 'en').text, 'Unknown version');
  assert.equal(installStatus(install({ update: { ...install().update, available: false, state: 'up_to_date' } }), 'en').text, 'Up to date');
  assert.equal(installStatus(install({ update: { ...install().update, available: false, supported: false }, source: 'sdk' }), 'en').text, 'Read-only source');
});
