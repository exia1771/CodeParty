// End-to-end verification of ui/server.mjs in Node runtime mode (no service.sh / systemd)
// and verification of compiled frontend UI bundles under ui/dist/.
import assert from 'node:assert/strict';
import { once } from 'node:events';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { test } from 'node:test';
import { collectState, createActions, createServer } from '../server.mjs';
import { acquireInstanceLock, resolveSharedPaths, targetInstance } from '../../scripts/runtime-config.mjs';
import { createRuntimeController } from '../../scripts/runtime-control.mjs';

async function isolatedEnv(t) {
  const dir = await mkdtemp(path.join(tmpdir(), 'cp-ui-node-runtime-'));
  t.after(() => rm(dir, { recursive: true, force: true, maxRetries: 5 }).catch(() => {}));
  return {
    dir,
    env: {
      ...process.env,
      HARNESSHUB_RECEIVER_HOME: dir,
      HARNESSHUB_UPDATE_STATE_DIR: path.join(dir, 'updates'),
      HUB_URL: 'http://127.0.0.1:5617',
    },
  };
}

test('ui/server collectState and createActions operate natively in Node runtime mode without service.sh', async t => {
  const { dir, env } = await isolatedEnv(t);
  const fakeDsh = path.join(dir, 'dsh.mjs');
  await writeFile(fakeDsh, 'if (process.argv.includes("--version")) console.log("1.0.0");\n');

  const shared = resolveSharedPaths(env);
  const ctrl = createRuntimeController({ shared, env });
  const token = 'hhc.66666666-6666-4666-8666-666666666666.uinode';
  await ctrl.install('dsh-acp@ui', {
    hubUrl: 'http://127.0.0.1:5617',
    bin: fakeDsh,
    token,
    acceptExperimental: true,
    enable: true,
    startNow: false,
  });

  // Bare environment (no HUB_URL / UI_PORT) defaults cleanly to 127.0.0.1:5617
  const bareDir = await mkdtemp(path.join(tmpdir(), 'cp-ui-bare-'));
  t.after(() => rm(bareDir, { recursive: true, force: true, maxRetries: 5 }).catch(() => {}));
  const bareState = await collectState({
    PATH: process.env.PATH,
    SYSTEMROOT: process.env.SYSTEMROOT,
    HARNESSHUB_RECEIVER_HOME: bareDir,
    HARNESSHUB_UPDATE_STATE_DIR: path.join(bareDir, 'updates'),
  });
  assert.equal(bareState.hub.url, 'http://127.0.0.1:5617');
  assert.equal(bareState.manager, 'node');

  const actions = createActions({ env });
  const state = await collectState(env);
  assert.equal(state.manager, 'node');
  assert.equal(state.systemd, false);
  assert.equal(state.platform, process.platform);

  const dshGroup = state.integrations.find(i => i.name === 'dsh-acp');
  assert.ok(dshGroup);
  const target = dshGroup.targets.find(item => item.target === 'dsh-acp@ui');
  assert.ok(target);
  assert.equal(target.autostart, true);
  assert.equal(target.mode, 'token');
  assert.equal(target.executable, fakeDsh);

  // Ephemeral port 0 host test + authenticated /api/state + autostart toggle
  const { server, token: uiToken } = createServer({
    port: 0,
    env,
    actions,
    state: () => collectState(env),
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => { server.closeAllConnections(); server.close(); });
  const port = server.address().port;

  const stateRes = await fetch(`http://127.0.0.1:${port}/api/state`, {
    headers: { Host: `127.0.0.1:${port}`, 'X-UI-Token': uiToken },
  });
  assert.equal(stateRes.status, 200);
  const payload = await stateRes.json();
  assert.equal(payload.manager, 'node');
  assert.ok(payload.capabilities);
  assert.equal(typeof payload.capabilities.browserPreview?.available, 'boolean');
  assert.equal(typeof payload.capabilities.claudeCode?.available, 'boolean');
  assert.equal(JSON.stringify(payload).includes(token), false);

  const toggleRes = await fetch(`http://127.0.0.1:${port}/api/action`, {
    method: 'POST',
    headers: { Host: `127.0.0.1:${port}`, 'X-UI-Token': uiToken, 'Content-Type': 'application/json' },
    body: JSON.stringify({ target: 'dsh-acp@ui', action: 'autostart-disable' }),
  });
  assert.equal(toggleRes.status, 200);
  const toggleJson = await toggleRes.json();
  assert.equal(toggleJson.ok, true);

  const updated = await collectState(env);
  const updatedTarget = updated.integrations.find(i => i.name === 'dsh-acp').targets.find(item => item.target === 'dsh-acp@ui');
  assert.equal(updatedTarget.autostart, false);

  // Externally managed lock marks UI target read-only and blocks UI stop action
  const uiInst = targetInstance(shared, 'dsh-acp@ui');
  const extLock = await acquireInstanceLock(uiInst, { mode: 'run' });
  try {
    const extState = await collectState(env);
    const extTarget = extState.integrations.find(i => i.name === 'dsh-acp').targets.find(item => item.target === 'dsh-acp@ui');
    assert.equal(extTarget.active, 'active');
    assert.equal(extTarget.externalManaged, true);
    assert.match(extTarget.managementHint ?? '', /只读|read-only/i);

    const stopRes = await fetch(`http://127.0.0.1:${port}/api/action`, {
      method: 'POST',
      headers: { Host: `127.0.0.1:${port}`, 'X-UI-Token': uiToken, 'Content-Type': 'application/json' },
      body: JSON.stringify({ target: 'dsh-acp@ui', action: 'stop' }),
    });
    assert.equal(stopRes.status, 200);
    const stopBody = await stopRes.json();
    assert.equal(stopBody.ok, false);
    assert.match(stopBody.output ?? '', /只读|read-only/i);
  } finally {
    await extLock.release();
  }
});

test('frontend build suppresses systemd warning and sudo dialog in Node manager mode', async () => {
  const appSrc = fileURLToPath(new URL('../app/src/App.tsx', import.meta.url));
  const appText = await readFile(appSrc, 'utf8');
  assert.match(appText, /state\.value\.manager !== 'node'/);
  assert.match(appText, /legacyServices\.length > 0/);

  const headerText = await readFile(fileURLToPath(new URL('../app/src/components/Header.tsx', import.meta.url)), 'utf8');
  assert.match(headerText, /随总控自启/);

  const deployedHtml = await readFile(new URL('../dist/index.html', import.meta.url), 'utf8');
  const scriptPath = deployedHtml.match(/<script[^>]+src="(\/assets\/[^"/]+\.js)"/i)?.[1];
  assert.ok(scriptPath);
  const bundle = await readFile(new URL(`../dist${scriptPath}`, import.meta.url), 'utf8');
  assert.match(bundle, /codeparty-receiver up/);
  assert.match(bundle, /随总控自启/);
  assert.match(bundle, /可选依赖状态|Optional capabilities/);
  assert.match(bundle, /外部托管（只读）|External \(Read-Only\)/);
});
