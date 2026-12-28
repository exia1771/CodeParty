import assert from 'node:assert/strict';
import { once } from 'node:events';
import { test } from 'node:test';
import { pathToFileURL } from 'node:url';
import { createServer } from '../server.mjs';

// Opt in with an existing Playwright Core module entry and a Chromium executable.
// No installed Receiver, real Hub, Harness account, system service or network download is used.
const modulePath = process.env.RECEIVER_UI_TEST_BROWSER_MODULE;
const browserPath = process.env.RECEIVER_UI_TEST_BROWSER_BIN;
const options = { skip: !modulePath && !browserPath ? 'isolated Chromium test is opt-in' : false, timeout: 45_000 };
const targetId = 'codex-app-server@acceptance';
const oldVersion = '1.2.3';
const newVersion = '1.3.0';
const followVersion = 'a'.repeat(64);
const nextFollowVersion = 'b'.repeat(64);
const source = { home: '/synthetic/native setup', profile: null, label: '/synthetic/native setup', providers: [], credentials: 'unknown' };

function fixture({ ambiguous = false } = {}) {
  const calls = [];
  const install = {
    version: 1, harness: 'codex', install_id: 'hi_synthetic', source: 'npm-global', entry_point: '/synthetic/bin/codex',
    installed_version: oldVersion, running_version: oldVersion, candidate_version: newVersion,
    update: { state: 'available', available: true, supported: true, adapter: 'npm' },
    running: { instances: 1, busy: false, maintenance: false },
    instances: { alive: 1, stale: 0, busy: false, queued: 0, background: 0, waiting: 0, confirmed_idle: true, instances: [] },
  };
  const target = {
    target: targetId, service: 'synthetic-receiver', instance: 'acceptance', active: 'active', mainPid: 42001,
    mode: 'token', secrets: {}, extensionSecrets: [], needsMigration: false, login: null,
    proxy: null, proxyReady: true, experimental: null, executable: install.entry_point,
    settings: null, extensions: null, status: { tone: 'ok', text: 'Synthetic ready' }, lastEventAt: null,
    nativeFollow: { follow: null, invalid: false, version: followVersion }, updates: install,
  };
  const state = {
    hub: { url: 'http://127.0.0.1:5617', reachable: true, discovery: true }, credentialSaved: true, systemd: false,
    updates: { allow_execute: true, programs: [{ integration: 'codex-app-server', harness: 'codex', display_name: 'Codex', downloads: [] }], jobs: { active: [], recent: [] } },
    integrations: [{ name: 'codex-app-server', description: 'Synthetic Codex', secrets: [], login: [], binVar: 'CODEX_BIN', experimental: null, native: ['follow'], targets: [target] }],
  };
  let followAttempts = 0;
  const actions = {
    harnessUpdateMaintenance: async body => {
      calls.push({ action: 'maintenance', ...body });
      install.running.maintenance = body.active;
      return { ok: true, active: body.active };
    },
    action: async body => {
      calls.push({ ...body });
      assert.equal(body.target, targetId);
      assert.ok(['stop', 'start'].includes(body.action), 'fixture does not authorize any other lifecycle action');
      const running = body.action === 'start';
      target.active = running ? 'active' : 'inactive';
      target.mainPid = running ? 42002 : 0;
      install.instances.alive = install.running.instances = running ? 1 : 0;
      return { ok: true };
    },
    harnessUpdateRequest: async body => {
      calls.push({ action: 'request', ...body });
      return ambiguous ? { ok: false, output: 'SYNTHETIC_RECEIPT_LOST' }
        : { ok: false, job_submitted: false, output: 'SYNTHETIC_PRE_SUBMISSION_REFUSAL' };
    },
    nativeFollowInfo: async () => ({ ok: true, saved: target.nativeFollow, detected: { sources: [source] } }),
    nativeFollow: async body => {
      calls.push({ action: 'follow', ...body });
      if (++followAttempts === 1) {
        target.nativeFollow.version = nextFollowVersion;
        return { ok: false, output: 'SYNTHETIC_FOLLOW_CONFLICT' };
      }
      assert.equal(body.expectedVersion, nextFollowVersion);
      target.nativeFollow = { follow: body.follow, invalid: false, version: 'c'.repeat(64) };
      target.restartRequired = true;
      target.restartReason = 'follow';
      return { ok: true, output: 'Synthetic follow saved' };
    },
    stopLogins: () => {},
  };
  return { calls, state, target, install, actions };
}

async function withPage(t, f, run) {
  assert.ok(modulePath && browserPath, 'set both RECEIVER_UI_TEST_BROWSER_MODULE and RECEIVER_UI_TEST_BROWSER_BIN');
  const { chromium } = await import(pathToFileURL(modulePath).href);
  const { server } = createServer({ port: 0, lang: 'en', actions: f.actions, state: async () => f.state });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  let browser;
  try {
    browser = await chromium.launch({ executablePath: browserPath, headless: true });
    t.diagnostic(`Chromium ${browser.version()}, 420 CSS px; synthetic loopback only`);
    const context = await browser.newContext({ viewport: { width: 420, height: 900 }, locale: 'en-US', reducedMotion: 'reduce' });
    const origin = `http://127.0.0.1:${server.address().port}`;
    await context.route('**/*', route => new URL(route.request().url()).origin === origin ? route.continue() : route.abort());
    const page = await context.newPage();
    page.setDefaultTimeout(12_000);
    await run(page, origin + '/?lang=en');
  } finally {
    await browser?.close();
    server.closeAllConnections();
    await new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
  }
}

for (const [section, integration] of [
  ['codex', 'codex-app-server'], ['minimax', 'minimax-code'], ['claude', 'claude-code'],
  ['dsh', 'dsh-acp'], ['antigravity', 'antigravity'],
]) {
  test(`${section} limits local defaults to catalog choices at narrow width`, options, async t => {
    const f = fixture();
    const codex = section === 'codex';
    const hasWindow = codex || section === 'minimax';
    const dsh = section === 'dsh';
    const alpha = dsh ? JSON.stringify(['deepseek', 'alpha']) : 'alpha';
    const beta = dsh ? JSON.stringify(['deepseek', 'beta']) : 'beta';
    const selectedEffort = dsh ? 'Provider default' : 'high';
    f.state.integrations[0].name = integration;
    f.target.target = `${integration}@acceptance`;
    f.target.settings = { section, version: '1'.repeat(64), model: alpha, reasoning_effort: null,
      models: [{ model_id: alpha, reasoning_efforts: dsh ? ['', 'high'] : ['high'] }, { model_id: beta, reasoning_efforts: [] }] };
    if (section === 'claude') f.target.settings.models.push({ model_id: 'default', reasoning_efforts: [] });
    f.actions.settings = async ({ settings }) => {
      f.target.settings = { ...settings, section, version: '2'.repeat(64) };
      return { ok: true };
    };
    await withPage(t, f, async (page, base) => {
      await page.goto(base + `#/${f.target.target}/models`);
      const window = page.getByLabel('alpha Context window', { exact: true });
      const summaries = page.getByRole('switch', { name: 'Concurrent reasoning summaries' });
      if (codex) {
        assert.equal(await summaries.isChecked(), false);
        await summaries.focus();
        await page.keyboard.press('Space');
        assert.equal(await summaries.isChecked(), true);
        await window.fill('400000');
        await page.getByLabel('alpha Auto-compact at', { exact: true }).fill('350000');
        await page.getByRole('button', { name: 'Close receiver details' }).click();
        await page.getByRole('article').getByRole('img', { name: 'Unsaved changes' }).waitFor();
        await page.getByRole('button', { name: 'Open ' + f.target.target }).click();
        await page.getByRole('tab', { name: 'Models & Pricing' }).click();
        assert.equal(await window.inputValue(), '400000');
        assert.equal(await summaries.isChecked(), true);
      } else if (hasWindow) {
        await window.selectOption('400000');
      }
      const initial = page.getByRole('combobox', { name: 'Initial model' });
      await initial.waitFor();
      const effort = page.getByRole('combobox', { name: 'Initial reasoning effort' });
      const defaults = page.locator('details').filter({ has: initial });
      assert.equal(await defaults.locator('input, output').count(), 0);
      assert.equal(await defaults.getByRole('combobox').count(), codex ? 3 : 2);
      assert.deepEqual(await initial.locator('option').allTextContents(), ['Use native default', alpha, beta]);
      if (codex) {
        assert.ok((await summaries.boundingBox()).y < (await initial.boundingBox()).y);
        await page.getByRole('combobox', { name: 'Codex default speed' }).selectOption('default');
      }
      await effort.selectOption({ label: 'high' });
      await initial.selectOption({ label: beta });
      assert.equal(await effort.locator('option:checked').textContent(), 'Use native default');
      assert.deepEqual(await effort.locator('option').allTextContents(), ['Use native default']);
      await initial.selectOption({ label: alpha });
      await effort.selectOption({ label: selectedEffort });
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 420);
      const save = page.getByRole('button', { name: /^Save Settings/ });
      await save.click();
      await save.waitFor({ state: 'hidden' });
      assert.equal(f.target.settings.models[0].context_window_tokens, hasWindow ? 400_000 : undefined);
      assert.equal(f.target.settings.models[1].context_window_tokens, undefined);
      assert.equal(f.target.settings.models[0].auto_compact_token_limit, codex ? 350_000 : undefined);
      assert.equal(f.target.settings.concurrent_reasoning_summaries, codex ? true : undefined);
      assert.equal(f.target.settings.default_speed, codex ? 'default' : undefined);
      assert.equal(f.target.settings.model, alpha);
      assert.equal(f.target.settings.reasoning_effort, dsh ? '' : 'high');
      await page.reload();
      if (hasWindow) assert.equal(await window.inputValue(), '400000');
      assert.equal(await effort.locator('option:checked').textContent(), selectedEffort);
      if (codex) assert.equal(await summaries.isChecked(), true);
      else assert.equal(await summaries.count(), 0);
      await page.getByRole('button', { name: `Remove ${alpha}`, exact: true }).click();
      assert.equal(await save.isDisabled(), true);
      await initial.selectOption(beta);
      assert.equal(await save.isEnabled(), true);
    });
  });
}

test('a saved executable stays in the dropdown while candidates load and falls back to manual for unknown paths', options, async t => {
  const f = fixture();
  f.target.connectionVersion = 'a'.repeat(64);
  f.target.hubUrl = f.state.hub.url;
  const candidates = Promise.withResolvers();
  f.actions.candidates = () => candidates.promise;
  await withPage(t, f, async (page, base) => {
    await page.goto(base + `#/${targetId}/overview`);
    const location = page.getByRole('combobox', { name: 'codex-app-server executable' });
    const path = page.getByRole('textbox', { name: /Absolute path to executable/ });
    assert.equal(await location.inputValue(), f.target.executable);
    assert.equal(await path.count(), 0);
    candidates.resolve([{ path: f.target.executable, label: 'Synthetic Codex' }]);
    await location.locator('option:checked').filter({ hasText: 'Synthetic Codex' }).waitFor({ state: 'attached' });
    assert.equal(await path.count(), 0);
    f.actions.candidates = async () => [];
    await page.reload();
    assert.equal(await path.inputValue(), f.target.executable);
    assert.equal(await location.inputValue(), 'custom');
  });
});

test('the combined catalog edits shared rates and reasoning levels without dropping price-only entries', options, async t => {
  const f = fixture();
  f.state.integrations[0].native.push('models');
  let reads = 0;
  f.actions.nativeModels = async () => {
    reads++;
    return { ok: true, models: [
      { model_id: 'alpha', reasoning_efforts: ['medium', 'high', 'persistent'] },
      { model_id: 'alpha', provider: 'second', reasoning_efforts: ['low', 'high'] },
      { model_id: 'beta', reasoning_efforts: [] },
    ] };
  };
  f.target.settings = { section: 'codex', version: '1'.repeat(64), model: null, reasoning_effort: null,
    models: [{ model_id: 'alpha', reasoning_efforts: ['medium'] },
      { model_id: 'alpha', provider: 'second', reasoning_efforts: ['high'] },
      { model_id: 'beta', reasoning_efforts: [] }],
    prices: [{ model_id: 'alpha', currency: 'USD', input_per_million: '1.5' },
      { model_id: 'legacy', currency: 'CNY', cache_read_per_million: '0' }] };
  f.actions.settings = async ({ settings }) => {
    f.target.settings = { ...settings, section: 'codex', version: '2'.repeat(64) };
    return { ok: true };
  };
  await withPage(t, f, async (page, base) => {
    await page.goto(base + `#/${targetId}/models`);
    const picker = page.getByRole('button', { name: 'alpha reasoning levels' }).first();
    await picker.click();
    const menu = page.locator('.effort-popup');
    assert.deepEqual(await menu.locator('label').allTextContents(), ['medium']);
    await page.keyboard.press('Escape');
    assert.equal(reads, 0);
    const importModels = page.getByRole('button', { name: 'Import from Codex' });
    await importModels.click();
    await page.getByRole('textbox', { name: 'Filter models' }).waitFor();
    await page.getByRole('button', { name: 'Cancel', exact: true }).click();
    await page.getByRole('tab', { name: 'Overview' }).click();
    await page.getByRole('tab', { name: 'Models & Pricing' }).click();
    await picker.click();
    assert.equal(reads, 1);
    assert.deepEqual(await menu.locator('label').allTextContents(), ['medium', 'high', 'persistent']);
    assert.ok(await menu.evaluate(el => el.children[2].getBoundingClientRect().top - el.children[0].getBoundingClientRect().bottom >= 6));
    assert.equal(await page.getByRole('button', { name: 'Bulk reasoning levels' }).count(), 0);
    assert.equal(await page.getByRole('button', { name: 'beta reasoning levels' }).isDisabled(), true);
    await menu.locator('label').filter({ hasText: 'high' }).click({ position: { x: 125, y: 8 } });
    assert.ok(await menu.getByLabel('high', { exact: true }).isChecked());
    await menu.getByLabel('persistent', { exact: true }).check();
    const bounds = await menu.boundingBox();
    assert.ok(bounds.x >= 0 && bounds.x + bounds.width <= 420 && bounds.y >= 0 && bounds.y + bounds.height <= 900);
    await page.keyboard.press('Escape');
    await menu.waitFor({ state: 'hidden' });
    assert.equal(await picker.evaluate(el => el === document.activeElement), true);
    assert.equal(await picker.innerText(), 'medium, high, persistent');
    await page.emulateMedia({ reducedMotion: 'no-preference', colorScheme: 'dark' });
    const line = picker.locator('.effort-summary .scrolling');
    await line.waitFor();
    assert.equal(await line.evaluate(el => getComputedStyle(el).animationName), 'effort-scroll');
    await page.emulateMedia({ reducedMotion: 'reduce' });
    assert.equal(await line.evaluate(el => getComputedStyle(el).animationName), 'none');
    await importModels.click();
    await page.getByRole('textbox', { name: 'Filter models' }).waitFor();
    assert.equal(reads, 2);
    await page.getByRole('button', { name: 'Cancel', exact: true }).click();
    await page.getByRole('button', { name: 'alpha reasoning levels' }).last().click();
    assert.deepEqual(await menu.locator('label').allTextContents(), ['low', 'high']);
    await menu.getByLabel('low', { exact: true }).check();
    await page.keyboard.press('Escape');
    const rates = page.getByLabel('alpha Input per 1M tokens');
    await rates.first().fill('2.75');
    assert.equal(await rates.last().inputValue(), '2.75');
    await page.getByLabel('beta Output per 1M tokens').fill('0');
    const currency = page.getByRole('combobox', { name: 'beta currency' });
    await currency.click();
    await page.getByRole('option', { name: 'EUR', exact: true }).click();
    await page.getByRole('listbox', { name: 'beta currency' }).waitFor({ state: 'hidden' });
    assert.equal(await currency.inputValue(), 'EUR');
    await currency.fill('usd');
    await page.getByLabel('Price model ID row 1').fill('alpha-legacy');
    await page.keyboard.press('Tab');
    for (const width of [420, 1024, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      assert.ok(await page.locator('.drawer .content').evaluate(el => el.scrollWidth <= el.clientWidth));
      assert.ok((await currency.boundingBox()).y > (await page.getByLabel('Model ID row 3').boundingBox()).y);
    }
    const save = page.getByRole('button', { name: /^Save Settings/ });
    await save.click();
    await save.waitFor({ state: 'hidden' });
    const { models, prices } = f.target.settings;
    assert.deepEqual(models.map(row => row.reasoning_efforts), [['medium', 'high', 'persistent'], ['high', 'low'], []]);
    assert.deepEqual(prices.map(row => row.model_id), ['alpha', 'alpha-legacy', 'beta']);
    assert.equal(prices[0].input_per_million, '2.75');
    assert.equal(prices[1].cache_read_per_million, '0');
    assert.equal(prices[2].output_per_million, '0');
    assert.equal(prices[2].currency, 'USD');
    await page.getByRole('button', { name: 'Remove beta', exact: true }).click();
    assert.equal(await page.getByLabel('Price model ID row 2').inputValue(), 'beta');
    await page.getByRole('button', { name: 'Remove price for beta' }).click();
    assert.equal(await page.getByLabel('Price model ID row 2').count(), 0);
  });
});

test('Codex preserves unlisted defaults without offering manual or Provider-specific model choices', options, async t => {
  const f = fixture();
  f.target.settings = { section: 'codex', version: '1'.repeat(64), model: 'legacy', reasoning_effort: 'high',
    models: [{ provider: 'custom', model_id: 'other', reasoning_efforts: ['low'] }] };
  f.actions.settings = async ({ settings }) => {
    f.target.settings = { ...settings, section: 'codex', version: '2'.repeat(64) };
    return { ok: true };
  };
  await withPage(t, f, async (page, base) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.emulateMedia({ colorScheme: 'dark' });
    await page.goto(base + `#/${targetId}/models`);
    const initial = page.getByRole('combobox', { name: 'Initial model' });
    assert.equal(await initial.inputValue(), 'legacy');
    assert.deepEqual(await initial.locator('option:enabled').allTextContents(), ['Use native default']);
    await page.getByRole('switch', { name: 'Concurrent reasoning summaries' }).press('Space');
    const save = page.getByRole('button', { name: /^Save Settings/ });
    await save.click();
    await save.waitFor({ state: 'hidden' });
    assert.equal(f.target.settings.model, 'legacy');
    assert.equal(f.target.settings.reasoning_effort, 'high');
    assert.equal(f.target.settings.concurrent_reasoning_summaries, true);
    await initial.selectOption('');
    await page.getByRole('button', { name: 'Remove other', exact: true }).click();
    assert.deepEqual(await initial.locator('option').allTextContents(), ['Use native default']);
    assert.equal(await page.locator('details input').count(), 0);
  });
});

async function openPrograms(page) {
  await page.getByRole('button', { name: 'Toggle navigation' }).click();
  await page.getByRole('button', { name: /Program Updates/ }).click();
}

test('Program Updates offers deletion only for unassigned copies, confirms the path and refreshes', options, async t => {
  const f = fixture();
  const provider = f.state.updates.programs[0];
  const current = { version: oldVersion, path: f.target.executable };
  const unused = { version: '0.9.0', path: '/synthetic/programs/codex-app-server/0.9.0/node_modules/@openai/codex/bin/codex.js' };
  provider.managed_installs = [current, unused];
  f.actions.harnessProgramRemove = async body => {
    f.calls.push(body);
    provider.managed_installs = [current];
    return { ok: true };
  };
  await withPage(t, f, async (page, base) => {
    await page.goto(base);
    await openPrograms(page);
    const remove = page.getByRole('button', { name: 'Delete Codex 0.9.0' });
    await remove.waitFor();
    assert.equal(await page.getByRole('button', { name: /^Delete Codex/ }).count(), 1);
    await remove.click();
    const dialog = page.getByRole('dialog');
    await dialog.getByText(unused.path, { exact: true }).waitFor();
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 420);
    await dialog.locator(':focus').waitFor({ state: 'attached' });
    await page.keyboard.press('Escape');
    await dialog.waitFor({ state: 'hidden' });
    assert.deepEqual(f.calls, []);
    await remove.click();
    await dialog.getByRole('button', { name: 'Confirm Delete' }).click();
    await remove.waitFor({ state: 'hidden' });
    assert.deepEqual(f.calls, [{ integration: provider.integration, version: unused.version, execute: true }]);
    assert.equal(await page.locator('[data-program="codex-app-server"]').count(), 1);
  });
});

async function openUpdate(page, base) {
  await page.goto(base);
  await openPrograms(page);
  const update = page.getByRole('button', { name: 'Update Codex', exact: true });
  await update.focus();
  await page.keyboard.press('Enter');
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('button', { name: 'Confirm Update', exact: true }).waitFor();
  assert.match(await dialog.innerText(), /1\.3\.0.*receivers/s);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 420);
  // Preact focuses the dialog in a mount effect after it becomes visible.
  await dialog.locator(':focus').waitFor({ state: 'attached' });
  return { dialog, update };
}

test('standalone Windows Codex checks and confirms a side-by-side update from WSL', options, async t => {
  const f = fixture();
  const path = '/mnt/c/Users/test/AppData/Local/HarnessHub/harnesshub-codex-app-server/cli/1.2.3/codex.exe';
  f.target.executable = path;
  f.target.connectionVersion = 'a'.repeat(64);
  Object.assign(f.install, { source: 'standalone', entry_point: path, candidate_version: null,
    standalone_upgrade: { version: oldVersion, path, source_id: 'official', candidate_version: null },
    update: { supported: false, available: false, state: 'unsupported', adapter: 'none' } });
  f.state.updates.programs[0].downloads = [{ id: 'npm', kind: 'npm-package', label: 'npm' },
    { id: 'official', kind: 'official-page', label: 'Official' }];
  f.actions.harnessUpdateCheckAll = async () => {
    f.install.standalone_upgrade.candidate_version = f.install.candidate_version = newVersion;
    return { ok: true };
  };
  f.actions.programDownloadProgress = () => ({ ok: false });
  f.actions.harnessProgramDownload = async body => {
    f.calls.push(body);
    const next = path.replace('1.2.3/codex.exe', '1.3.0/bin/codex.exe');
    f.target.executable = f.install.entry_point = next;
    f.install.installed_version = newVersion;
    f.install.candidate_version = null;
    Object.assign(f.install.standalone_upgrade, { version: newVersion, path: next, candidate_version: null });
    return { ok: true, kind: 'switched', version: newVersion };
  };
  await withPage(t, f, async (page, base) => {
    await page.goto(base);
    await openPrograms(page);
    const row = page.locator('[data-program="codex-app-server"]');
    await row.getByText('Standalone', { exact: true }).waitFor();
    await page.getByRole('button', { name: 'Check Updates', exact: true }).click();
    await row.getByRole('button', { name: 'Update Codex', exact: true }).click();
    assert.equal(f.calls.length, 0);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 420);
    await page.getByRole('dialog').getByRole('button', { name: 'Confirm Update', exact: true }).click();
    await row.getByText(newVersion, { exact: true }).waitFor();
    assert.equal(f.calls.length, 1);
    assert.equal(f.calls[0].sourceId, 'official');
    assert.deepEqual(f.calls[0].upgrade, { fromVersion: oldVersion, toVersion: newVersion,
      targets: [{ target: targetId, connectionVersion: f.target.connectionVersion }] });
  });
});

for (const batch of [false, true]) {
  test('managed upgrade confirms and switches the selected receiver ' + (batch ? 'via Update All' : 'from its row'), options, async t => {
    const f = fixture();
    f.target.connectionVersion = 'd'.repeat(64);
    f.install.candidate_version = null;
    f.install.update = { supported: false, available: false, state: 'unsupported', adapter: 'none' };
    const provider = f.state.updates.programs[0];
    provider.downloads = [{ id: 'npm', kind: 'npm-package', label: 'npm' }];
    const old = { version: oldVersion, path: f.target.executable, installed_candidate_version: newVersion };
    const next = { version: newVersion, path: '/synthetic/new/codex' };
    provider.managed_installs = [old, next];
    if (batch) {
      const path = '/synthetic/first/mcode';
      f.state.updates.programs.push({ ...provider, integration: 'minimax-code', harness: 'mcode', display_name: 'MiniMax Code',
        managed_installs: [{ version: oldVersion, path, candidate_version: newVersion }] });
      f.state.integrations.push({ ...f.state.integrations[0], name: 'minimax-code', targets: [{
        ...f.target, target: 'minimax-code', executable: path, connectionVersion: 'e'.repeat(64),
        updates: { ...f.install, install_id: 'hi_minimax', harness: 'mcode', entry_point: path },
      }] });
    }
    f.actions.harnessProgramDownload = async body => {
      f.calls.push(body);
      if (body.integration === 'minimax-code') {
        f.state.program_downloads = [{ request_id: body.requestId, integration: body.integration, source_id: body.sourceId,
          state: 'failed', from_version: oldVersion, error: { message: 'minimax-code restart failed' } }];
        return { ok: false, output: 'minimax-code restart failed' };
      }
      f.target.executable = f.install.entry_point = next.path;
      f.install.installed_version = newVersion;
      return { ok: true, kind: 'switched', version: newVersion };
    };
    f.actions.programDownloadProgress = () => ({ ok: false });
    await withPage(t, f, async (page, base) => {
      if (batch) {
        await page.goto(base);
        await openPrograms(page);
        await page.getByRole('button', { name: 'Update All (2)', exact: true }).click();
      } else {
        const { dialog } = await openUpdate(page, base);
        assert.ok((await dialog.innerText()).includes(targetId));
      }
      assert.deepEqual(f.calls, []);
      assert.match(await page.getByRole('dialog').innerText(), /previous version is deleted if unused/);
      await page.getByRole('dialog').getByRole('button', { name: batch ? 'Confirm Update All' : 'Confirm Update', exact: true }).click();
      await page.getByRole('button', { name: 'Update Codex', exact: true }).waitFor({ state: 'hidden' });
      if (batch) {
        await page.getByText('1 program update(s) did not finish', { exact: true }).waitFor();
        await page.locator('[data-program="minimax-code"]').getByText(/minimax-code restart failed/).waitFor();
        assert.equal(await page.getByRole('button', { name: 'View Logs' }).count(), 0);
        await page.locator('[data-program="minimax-code"]').getByRole('button', { name: / Logs$/ }).click();
        await page.getByRole('log', { name: 'Operation log' }).waitFor();
        assert.equal(f.calls[1].upgrade.targets[0].target, 'minimax-code');
      }
      assert.equal(f.calls.length, batch ? 2 : 1);
      assert.deepEqual(f.calls[0].upgrade, { fromVersion: oldVersion, toVersion: newVersion,
        targets: [{ target: targetId, connectionVersion: f.target.connectionVersion }] });
    });
  });
}

test('narrow Program Updates: Escape cancels without mutation; confirmed rejection restores original service', options, async t => {
  const f = fixture();
  await withPage(t, f, async (page, base) => {
    const { dialog, update } = await openUpdate(page, base);
    assert.deepEqual(f.calls, []);
    await page.keyboard.press('Escape');
    await dialog.waitFor({ state: 'hidden' });
    // Preact's unmount effect restores focus after the dialog disappears from DOM.
    await page.waitForFunction(() => document.activeElement?.getAttribute('aria-label') === 'Update Codex');
    assert.deepEqual(f.calls, []);
    await page.keyboard.press('Enter');
    await dialog.getByRole('button', { name: 'Confirm Update', exact: true }).click();
    await page.getByRole('alert').filter({ hasText: /SYNTHETIC_PRE_SUBMISSION_REFUSAL/ }).waitFor();
    await update.waitFor();
    assert.equal(await update.isEnabled(), true);
    assert.deepEqual(f.calls.map(call => call.action), ['maintenance', 'stop', 'request', 'maintenance', 'start']);
    const [mark, , request, clear] = f.calls;
    assert.equal(mark.active, true);
    assert.equal(clear.active, false);
    assert.equal(mark.target, targetId);
    assert.equal(clear.target, targetId);
    assert.equal(mark.reason, `ui:${request.requestId}`);
    assert.equal(clear.reason, mark.reason);
    assert.equal(request.target, targetId);
    assert.equal(request.expectedInstalledVersion, oldVersion);
    assert.equal(request.toVersion, newVersion);
    assert.equal(request.execute, true);
    assert.deepEqual(request.restoreTargets, [targetId]);
    assert.equal(f.target.active, 'active');
    assert.equal(f.install.installed_version, oldVersion);
  });
});

test('unconfirmed update receipt leaves maintenance held without local clear, restart or resubmission', options, async t => {
  const f = fixture({ ambiguous: true });
  await withPage(t, f, async (page, base) => {
    const { dialog } = await openUpdate(page, base);
    await dialog.getByRole('button', { name: 'Confirm Update', exact: true }).click();
    const warning = page.getByRole('alert').filter({ hasText: /SYNTHETIC_RECEIPT_LOST/ });
    await warning.waitFor();
    assert.match(await warning.innerText(), /maintenance lock retained/i);
    assert.deepEqual(f.calls.map(call => call.action), ['maintenance', 'stop', 'request']);
    assert.equal(f.install.running.maintenance, true);
    assert.equal(f.target.active, 'inactive');
    assert.equal(await page.getByRole('button', { name: /^Update All/ }).isDisabled(), true);
    assert.equal(await page.getByRole('button', { name: 'Check Updates', exact: true }).isEnabled(), true);
  });
});

test('NativeFollow preserves selection after failed CAS, reloads version and only offers explicit restart after successful save', options, async t => {
  const f = fixture();
  await withPage(t, f, async (page, base) => {
    await page.goto(base + `#/${targetId}/access`);
    const group = page.getByRole('radiogroup', { name: 'Follow source' });
    // The label is the accessible radio name; use a name match rather than a CSS implementation detail.
    const radio = group.getByRole('radio', { name: /synthetic\/native setup/ });
    await radio.check();
    const save = page.getByRole('button', { name: 'Save Follow Setting', exact: true });
    await save.focus();
    await page.keyboard.press('Enter');
    await page.getByRole('alert').filter({ hasText: /SYNTHETIC_FOLLOW_CONFLICT/ }).waitFor();
    assert.equal(await radio.isChecked(), true);
    assert.equal(f.target.nativeFollow.follow, null);
    assert.equal(await page.getByRole('button', { name: 'Restart Now', exact: true }).count(), 0);
    await save.click();
    const followSection = page.locator('section.section').filter({ has: group });
    await followSection.getByRole('button', { name: 'Restart Now', exact: true }).waitFor();
    assert.deepEqual(f.calls.map(call => call.action), ['follow', 'follow']);
    assert.deepEqual(f.calls.map(call => call.expectedVersion), [followVersion, nextFollowVersion]);
    assert.deepEqual(f.calls.at(-1).follow, { home: source.home, profile: null });
    assert.equal(f.target.restartRequired, true);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 420);
    assert.equal(await save.isDisabled(), true);
  });
});

test('dashboard filters, per-instance actions, nested confirmation and focus return', options, async t => {
  const f = fixture();
  f.state.manager = 'node';
  const other = { ...f.target, target: 'codex-app-server@external', instance: 'external', externalManaged: true,
    active: 'inactive', status: { tone: 'off', text: 'Externally stopped' } };
  f.state.integrations[0].targets.push(other);
  await withPage(t, f, async (page, base) => {
    await page.goto(base);
    const cards = page.getByRole('article');
    await cards.first().waitFor();
    assert.equal(await cards.count(), 2);
    assert.equal(await page.title(), 'Code Party · Receiver Web UI');
    await page.getByRole('button', { name: 'List view' }).click();
    await page.getByRole('button', { name: /^Stopped/ }).click();
    assert.equal(await cards.count(), 1);
    assert.equal(await cards.getAttribute('aria-label'), other.target);
    await cards.getByRole('button', { name: 'More actions' }).click();
    assert.equal(await cards.getByRole('button', { name: /Start|Restart/ }).count(), 0);
    await page.keyboard.press('Escape');
    await page.getByRole('button', { name: /^Running/ }).click();
    assert.equal(await cards.count(), 1);
    const open = cards.getByRole('button', { name: 'Open ' + targetId });
    await open.click();
    const drawer = page.getByRole('dialog', { name: targetId, exact: true });
    await drawer.waitFor();
    assert.equal(new URL(page.url()).hash, '#/' + targetId + '/overview');
    await drawer.getByRole('button', { name: 'Stop', exact: true }).click();
    const confirm = page.getByRole('dialog', { name: 'Stop ' + targetId });
    await confirm.waitFor();
    await page.keyboard.press('Escape');
    await confirm.waitFor({ state: 'hidden' });
    assert.deepEqual(f.calls, []);
    await drawer.getByRole('tab', { name: 'Credentials & Proxy' }).click();
    assert.equal(new URL(page.url()).hash, '#/' + targetId + '/access');
    assert.equal(await drawer.getByRole('combobox', { name: 'Switch instance' }).count(), 0);
    await drawer.focus();
    await page.keyboard.press('j');
    assert.equal(new URL(page.url()).hash, '#/' + other.target + '/access');
    await page.keyboard.press('Escape');
    await page.getByRole('dialog').waitFor({ state: 'hidden' });
    assert.equal(await open.evaluate(element => element === document.activeElement), true);
    await page.getByRole('button', { name: 'More actions' }).click();
    await page.getByRole('button', { name: 'Stop', exact: true }).click();
    await confirm.getByRole('button', { name: 'Stop', exact: true }).click();
    await page.getByRole('button', { name: /^Running\s*0/ }).waitFor();
    assert.equal(f.calls.length, 1);
    assert.equal(f.calls[0].target, targetId);
    assert.equal(f.calls[0].action, 'stop');
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 420);
  });
});

test('compact navigation, constant drawer width, themed select and one log scroll area', options, async t => {
  const f = fixture();
  f.target.settings = { section: 'codex', version: '1'.repeat(64), models: [{ model_id: 'alpha', reasoning_efforts: ['high'] }] };
  f.actions.logs = async () => Array.from({ length: 120 }, (_, i) => 'synthetic log ' + i).join('\n');
  await withPage(t, f, async (page, base) => {
    await page.setViewportSize({ width: 1440, height: 768 });
    await page.goto(base);
    const sidebar = page.locator('.sidebar');
    const sort = page.getByLabel('Sort', { exact: true });
    if (await page.evaluate(() => CSS.supports('appearance', 'base-select'))) {
      assert.equal(await sort.evaluate(el => getComputedStyle(el, '::picker-icon').display), 'none');
      await sort.click();
      assert.ok(await sort.evaluate(el => el.options[1].getBoundingClientRect().top > el.options[0].getBoundingClientRect().bottom));
      await page.keyboard.press('Escape');
    }
    await page.evaluate(() => document.fonts.ready);
    const iconTops = () => sidebar.locator('.brand img, nav button .icon:first-child, .hub .beacon')
      .evaluateAll(icons => icons.map(icon => icon.getBoundingClientRect().top));
    const expandedTops = await iconTops();
    await sidebar.getByRole('button', { name: 'Collapse sidebar' }).locator('img').click();
    assert.ok((await sidebar.boundingBox()).width < 90);
    assert.deepEqual(await iconTops(), expandedTops);
    await sidebar.locator('.brand img').waitFor();
    assert.equal(await sidebar.locator('nav button .icon:first-child:visible').count(), 4);
    await sidebar.getByRole('button', { name: /Program Updates/ }).click();
    await sidebar.getByRole('button', { name: 'Receivers', exact: true }).click();
    await sidebar.getByRole('button', { name: 'Expand sidebar' }).locator('img').click();
    assert.deepEqual(await iconTops(), expandedTops);
    const logIcon = page.getByRole('article').getByRole('button', { name: 'View Logs' });
    const logPath = await logIcon.locator('path').getAttribute('d');
    await page.getByRole('button', { name: 'Open ' + targetId }).click();
    const panel = page.locator('.drawer');
    const width = (await panel.boundingBox()).width;
    await page.getByRole('tab', { name: 'Models & Pricing' }).click();
    assert.equal((await panel.boundingBox()).width, width);
    const model = page.getByLabel('Initial model', { exact: true });
    if (await page.evaluate(() => CSS.supports('appearance', 'base-select'))) {
      for (const colorScheme of ['light', 'dark']) {
        await page.emulateMedia({ colorScheme });
        await model.click();
        assert.ok(await model.evaluate(el => el.matches(':open') &&
          el.options[1].getBoundingClientRect().top - el.options[0].getBoundingClientRect().bottom >= 4 &&
          getComputedStyle(el, '::picker(select)').borderRadius !== '0px' &&
          getComputedStyle(el.querySelector('option:checked')).backgroundColor !== getComputedStyle(el.querySelector('option:not(:checked)')).backgroundColor));
        await page.keyboard.press('Escape');
        await page.locator('select:open').waitFor({ state: 'hidden' });
        assert.equal(await panel.isVisible(), true);
      }
    }
    await page.getByRole('tab', { name: 'Logs' }).click();
    assert.equal(await page.getByRole('tab', { name: 'Logs' }).locator('path').getAttribute('d'), logPath);
    assert.equal((await panel.boundingBox()).width, width);
    await page.locator('.log-line').first().waitFor();
    for (const width of [1440, 420]) {
      await page.setViewportSize({ width, height: 768 });
      assert.ok(await panel.locator('.content').evaluate(el => el.scrollHeight <= el.clientHeight && el.scrollWidth <= el.clientWidth));
      assert.ok(await panel.locator('.log-view').evaluate(el => el.scrollHeight > el.clientHeight && el.clientHeight > 100));
    }
  });
});

test('desktop cards open the correct repair field, support search, theme and language changes', options, async t => {
  const f = fixture();
  f.target.secrets = { SYNTHETIC_KEY: false };
  f.state.integrations[0].secrets = ['SYNTHETIC_KEY'];
  await withPage(t, f, async (page, base) => {
    await page.setViewportSize({ width: 1366, height: 768 });
    await page.goto(base);
    await page.getByRole('button', { name: 'Enter Value' }).click();
    const input = page.locator('[data-access-focus="secret:SYNTHETIC_KEY"] input');
    await input.waitFor();
    await page.waitForFunction(() => document.activeElement?.closest('[data-access-focus="secret:SYNTHETIC_KEY"]') != null);
    await page.keyboard.press('Escape');
    await page.keyboard.press('Control+k');
    await page.getByRole('combobox', { name: 'Search commands' }).fill('acceptance');
    await page.keyboard.press('Enter');
    await page.getByRole('dialog', { name: targetId }).waitFor();
    await page.keyboard.press('Escape');
    await page.getByRole('button', { name: 'Settings', exact: true }).click();
    await page.getByRole('combobox', { name: 'Theme' }).selectOption('dark');
    assert.equal(await page.locator('html').getAttribute('data-theme'), 'dark');
    await page.getByRole('button', { name: 'Language' }).click();
    await page.getByRole('combobox', { name: 'Language' }).selectOption('zh-CN');
    await page.keyboard.press('Escape');
    await page.getByRole('heading', { name: '接收端' }).waitFor();
    assert.equal(await page.title(), 'Code Party · Receiver Web UI');
    assert.deepEqual(f.calls, []);
  });
});
