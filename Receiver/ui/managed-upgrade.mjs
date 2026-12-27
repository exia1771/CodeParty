// Console installs are immutable, side-by-side copies. Only switch the instances
// confirmed for the old copy. Never accept a program path supplied by the page.
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { connectionSettings } from '../common/connection-settings.mjs';
import { compareVersions } from '../common/harness-updates.mjs';
import { msg } from '../common/locale.mjs';
import { installedPrograms } from '../common/program-install.mjs';
import { isProgramDownloadVersion, programProviderForIntegration } from '../common/program-providers.mjs';

function fail(zh, en) {
  throw Object.assign(new Error(msg(zh, en)), { status: 409, code: 'PROGRAM_SWITCH_FAILED' });
}

export async function prepareUpgrade(manager, integration, upgrade, sourceId) {
  const { fromVersion, toVersion, targets } = upgrade;
  if (!isProgramDownloadVersion(fromVersion) || !isProgramDownloadVersion(toVersion)
    || compareVersions(toVersion, fromVersion) !== 1 || !Array.isArray(targets) || !targets.length
    || new Set(targets.map(item => item?.target)).size !== targets.length) {
    fail('请选择要更新的实例和更高版本。', 'Choose receiver instances and a newer version.');
  }
  const provider = programProviderForIntegration(integration.name);
  const section = provider.settings_section ?? provider.harness;
  const receivers = targets.map(item => {
    const instance = integration.targets.find(t => t.target === item?.target);
    if (!instance || !item.connectionVersion) fail('实例已变化，请刷新。', 'Receiver changed. Refresh the page.');
    return { instance, version: item.connectionVersion };
  });
  if (provider.standalone && sourceId === provider.standalone.sourceId) {
    const connections = await Promise.all(receivers.map(({ instance }) => readConnection(instance, section)));
    const executable = connections[0]?.executable;
    if (!executable || connections.some((item, index) => item?.version !== receivers[index].version ||
      !item.executable || path.relative(executable, item.executable) !== '')) {
      fail('实例的程序位置或连接设置已变化，请刷新。', 'Receiver connection changed. Refresh the page.');
    }
    const original = await manager.inspect({ harness: provider.harness, executable, freshProbe: true });
    const from = original.standalone_upgrade;
    if (!from || from.version !== fromVersion || from.candidate_version !== toVersion || original.running.maintenance || original.active_job)
      fail('独立版安装或候选版本已变化，请重新检查更新。', 'Standalone installation or candidate changed. Check for updates again.');
    return { from, toVersion, receivers, provider, section, standalone: true };
  }
  const programs = await installedPrograms(manager.stateDir, integration.name);
  const from = programs.find(item => item.version === fromVersion);
  const installed = programs.find(item => item.version === toVersion);
  if (!from) fail('原安装已变化，请刷新。', 'Original install changed. Refresh the page.');
  return { from, installed, toVersion, receivers, provider, section };
}

async function readConnection(instance, section) {
  const config = JSON.parse(await readFile(path.join(instance.configDir, 'config.json'), 'utf8'));
  return connectionSettings(config, section);
}

async function changeEntry(exec, instance, section, current, executable) {
  const saved = await exec([instance.target, 'connection', 'set', current.version],
    JSON.stringify({ hubUrl: current.hubUrl, executable }) + '\n');
  if (!saved.ok) return null;
  const actual = await readConnection(instance, section);
  return actual?.executable === executable ? actual : null;
}

async function restart(exec, status, instance, previousPid, ready) {
  const result = await exec([instance.target, 'restart'], '');
  if (!result.ok) return false;
  const deadline = Date.now() + 30_000;
  do {
    const next = await status(instance);
    if (next.active === 'active' && (!previousPid || (next.mainPid && next.mainPid !== previousPid))) {
      if (!ready || await ready(next.mainPid)) return true;
    }
    if (next.active === 'failed') return false;
    await sleep(500);
  } while (Date.now() < deadline);
  // A missing receipt does not prove a new worker failed. It may already be
  // handling requests, so do not issue a second restart on a timeout.
  fail(`${instance.target} 重启回执超时，请检查运行版本。`, `Restart unconfirmed for ${instance.target}. Check the running version.`);
}

export async function switchUpgrade(plan, { manager, requestId, exec, serial, status, phase, nodeSupervisor }) {
  const { from, toVersion, receivers, provider, section } = plan;
  const next = plan.standalone ? plan.installed
    : (await installedPrograms(manager.stateDir, provider.integration)).find(item => item.version === toVersion);
  if (!next) fail('未找到确认的新版程序，请重新检查更新。', 'Requested version not installed. Check for updates again.');
  const inspect = executable => manager.inspect({ harness: provider.harness, executable, freshProbe: true });
  const before = await inspect(from.path);
  const after = await inspect(next.path);
  if (!before.install_id || !after.install_id || before.install_id === after.install_id || after.probed_version !== toVersion
    || (plan.standalone && (before.standalone_upgrade?.version !== from.version || after.standalone_upgrade?.version !== toVersion))) {
    fail('新版程序版本未核实，未切换。', 'New program version could not be verified. No switch made.');
  }
  if (before.active_job || after.active_job || after.running?.maintenance) {
    fail('程序正在维护，请稍后重试。', 'Program under maintenance. Try again later.');
  }
  const installId = before.install_id;
  const reason = 'switch:' + requestId;
  // The Node supervisor reports the Connector PID. Legacy service managers
  // may instead report the PID of a wrapper process.
  async function workerReady(pid) {
    const snapshot = await manager.instances({ installId: after.install_id });
    const worker = snapshot.instances.find(row => !row.stale && row.pid === pid);
    if (!worker || worker.activity === 'starting') return false;
    if (worker.running_version && worker.running_version !== toVersion) {
      fail(`接收端运行版本与目标版本 ${toVersion} 不一致。`, `Running version does not match ${toVersion}.`);
    }
    return true;
  }
  await manager.maintenance({ installId, active: true, reason, expectedReason: null });
  try {
    phase('draining');
    const deadline = Date.now() + 600_000;
    while (true) {
      // Release the action queue between samples, so finishing work and other
      // instance actions are not blocked during a long drain.
      const done = await serial(async () => {
        const pending = [];
        for (const { instance, version } of receivers) {
          const current = await readConnection(instance, section);
          if (current?.version !== version || !current.executable || path.relative(from.path, current.executable) !== '') {
            fail(`${instance.target} 的程序位置或连接设置已变化，请刷新。`, `${instance.target} connection changed. Refresh the page.`);
          }
          const state = await status(instance);
          if (state.externalManaged || !(state.active === 'active' || (['inactive', 'failed'].includes(state.active) && !state.mainPid))) {
            fail(`${instance.target} 的运行状态无法确认。`, `Cannot confirm the state of ${instance.target}.`);
          }
          pending.push({ instance, current, state });
        }
        const running = pending.filter(item => item.state.active === 'active');
        if (running.length) {
          const observed = await manager.instances({ installId });
          if (!observed.confirmed_idle || observed.alive < running.length) return false;
          if (nodeSupervisor && running.some(({ state }) => !state.mainPid
            || !observed.instances.some(row => !row.stale && row.pid === state.mainPid))) return false;
        }
        if ((await manager.maintenanceState(installId)).reason !== reason) {
          fail('程序维护状态已变化。', 'Program maintenance changed.');
        }
        phase('switching');
        for (const { instance, current, state } of pending) {
          const changed = await changeEntry(exec, instance, section, current, next.path);
          if (!changed) fail(`${instance.target} 程序位置保存失败，请检查连接设置。`, `Could not save the program for ${instance.target}. Check connection settings.`);
          if (state.active !== 'active') continue;
          if (await restart(exec, status, instance, state.mainPid, nodeSupervisor && workerReady)) continue;
          const restored = await changeEntry(exec, instance, section, changed, from.path);
          if (restored && await restart(exec, status, instance).catch(() => false)) {
            fail(`${instance.target} 新版重启失败，已恢复旧版。`, `${instance.target} restart failed. Previous version restored.`);
          }
          fail(`${instance.target} 重启和恢复未确认，请检查程序位置及服务状态。`, `Check the executable and service for ${instance.target}. Restart and recovery unconfirmed.`);
        }
        return running.map(item => item.instance);
      });
      if (done) return { restarted: done, installId: after.install_id };
      if (Date.now() >= deadline) fail('等待接收端空闲超时，未切换。', 'Timed out waiting for idle receivers. No switch made.');
      await sleep(1500);
    }
  } finally {
    await manager.maintenance({ installId, active: false, expectedReason: reason });
  }
}
