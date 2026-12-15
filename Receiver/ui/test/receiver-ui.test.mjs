import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { parseQueryLang, resolveBrowserLang, resolveEffectiveLang } from '../app/src/lib/i18n.ts';
import { readinessOf } from '../app/src/lib/readiness.ts';
import { latestDownloadBySource } from '../app/src/lib/program-transfer.ts';

const app = fileURLToPath(new URL('../app/src/', import.meta.url));
const read = file => readFile(app + file, 'utf8');

test('Receiver console presents Code Party as the shared product brand and supports zh-CN / en UI switching', async () => {
  const index = await readFile(new URL('../app/index.html', import.meta.url), 'utf8');
  const sidebar = await read('components/Sidebar.tsx');
  assert.match(index, /<title>Code Party · 接收端驿站<\/title>/);
  assert.match(sidebar, /<strong>\{t\('接收端驿站', 'Receiver Station'\)\}<\/strong>\s*<span>Code Party<\/span>/);
  assert.match(sidebar, /value="auto".*跟随系统.*value="zh-CN">简体中文.*value="en">English/s);
  const deployedIndex = await readFile(new URL('../dist/index.html', import.meta.url), 'utf8');
  assert.match(deployedIndex, /<title>Code Party · 接收端驿站<\/title>/);
  const scriptPath = deployedIndex.match(/<script[^>]+src="(\/assets\/[^"/]+\.js)"/i)?.[1];
  assert.ok(scriptPath, 'deployed HTML must load its built JavaScript asset');
  const deployedScript = await readFile(new URL(`../dist${scriptPath}`, import.meta.url), 'utf8');
  assert.match(deployedScript, /接收端驿站/);
  assert.match(deployedScript, /Receiver Station/);
  assert.match(deployedScript, /Code Party/);

  assert.equal(resolveBrowserLang(['zh-CN', 'en-US']), 'zh-CN');
  assert.equal(resolveBrowserLang(['zh-TW']), 'zh-CN');
  assert.equal(resolveBrowserLang(['en-US', 'zh-CN']), 'en');
  assert.equal(resolveBrowserLang(['ja-JP']), 'en');
  assert.equal(resolveBrowserLang([]), 'en');
  assert.equal(resolveEffectiveLang('auto', ['zh-HK']), 'zh-CN');
  assert.equal(resolveEffectiveLang('auto', ['fr-FR']), 'en');
  assert.equal(resolveEffectiveLang('en', ['zh-CN']), 'en');
  assert.equal(resolveEffectiveLang('zh-CN', ['en-US']), 'zh-CN');
  assert.equal(resolveEffectiveLang('auto', ['zh-CN'], parseQueryLang('?lang=en')), 'en');
});

test('readiness separates blockers from attention, direct actions and ready checks', () => {
  const tr = zh => zh;
  const target = {
    target: 'dsh-acp', service: 'harnesshub-dsh-connector', instance: null, active: 'active', mode: 'discovery',
    secrets: { DEEPSEEK_API_KEY: false }, extensionSecrets: [], needsMigration: false, login: null,
    proxy: null, proxyReady: true, experimental: null, executable: null,
    status: { tone: 'ok', text: 'Working' }, lastEventAt: null,
  };
  const integration = { name: 'dsh-acp', description: 'DSH', secrets: ['DEEPSEEK_API_KEY'], login: [], binVar: null, experimental: null, targets: [], native: ['follow', 'models'] };
  const blocked = readinessOf(integration, target, true, tr);
  assert.equal(blocked.state, 'blocked');
  assert.equal(blocked.blocking, 1);
  assert.equal(blocked.open.length, 1);
  assert.equal(blocked.open[0].action.kind, 'secret');
  assert.equal(blocked.open[0].action.focus, 'secret:DEEPSEEK_API_KEY');

  const ready = readinessOf(integration, {
    ...target, secrets: { DEEPSEEK_API_KEY: true },
    login: { state: 'signed_in', summary: 'DSH account' },
    proxy: { url: 'http://127.0.0.1:7890', noProxy: '' },
  }, true, tr);
  assert.equal(ready.state, 'ready');
  assert.equal(ready.blocking, 0);
  assert.equal(ready.attention, 0);
  assert.equal(ready.ready, ready.total);
  assert.ok(ready.total >= 4);

  const activeBase = { ...target, secrets: { DEEPSEEK_API_KEY: true } };
  const warn = readinessOf(integration, { ...activeBase, status: { tone: 'warn', text: 'Cannot reach the model service; retrying' } }, true, tr);
  assert.equal(warn.state, 'attention');
  assert.equal(warn.items.find(item => item.id === 'service').severity, 'attention');
  assert.match(warn.items.find(item => item.id === 'service').detail, /retrying/);

  const wait = readinessOf(integration, { ...activeBase, active: 'activating', status: { tone: 'wait', text: 'Connecting' } }, true, tr);
  assert.equal(wait.state, 'attention');
  assert.match(wait.items.find(item => item.id === 'service').title, /连接|启动|starting|connecting/i);

  const error = readinessOf(integration, { ...activeBase, status: { tone: 'error', text: 'Model service failed' } }, true, tr);
  assert.equal(error.state, 'blocked');
  assert.equal(error.items.find(item => item.id === 'service').severity, 'block');
  assert.match(error.items.find(item => item.id === 'service').detail, /failed/);

  const healthyButBlocked = readinessOf(integration, { ...activeBase, secrets: { DEEPSEEK_API_KEY: false } }, true, tr);
  assert.equal(healthyButBlocked.state, 'blocked');
  assert.equal(healthyButBlocked.items.find(item => item.id === 'service').severity, 'ready');
  assert.ok(healthyButBlocked.open.some(item => item.id === 'secret:DEEPSEEK_API_KEY'));

  const migration = readinessOf(integration, { ...activeBase, needsMigration: true }, true, tr);
  assert.equal(migration.state, 'blocked');
  assert.ok(migration.open.some(item => item.id === 'migration'));

  const invalidSettings = readinessOf(integration, { ...activeBase, settings: { invalid: true } }, true, tr);
  assert.equal(invalidSettings.state, 'blocked');
  assert.equal(invalidSettings.open.find(item => item.id === 'settings').action.kind, 'models');

  const noCredential = readinessOf(integration, { ...target, mode: 'none', secrets: {} }, false, tr);
  assert.equal(noCredential.open[0].action.kind, 'credential');

  const external = readinessOf(integration, {
    ...target, secrets: { DEEPSEEK_API_KEY: true }, active: 'inactive',
    externalManaged: true, managementHint: 'started by the IDE',
  }, true, tr);
  assert.equal(external.state, 'attention');
  assert.equal(external.open[0].id, 'service');
  assert.equal(external.open[0].detail, 'started by the IDE');
});

test('sidebar, header and overview share the compact readiness projection', async () => {
  const sidebar = await read('components/Sidebar.tsx');
  const header = await read('components/Header.tsx');
  const overview = await read('tabs/Overview.tsx');
  const styles = await read('styles.css');
  const access = await read('tabs/Access.tsx');
  assert.match(sidebar, /readinessOf\(/);
  assert.match(sidebar, /roster-health/);
  assert.match(sidebar, /blocked && attention/);
  assert.match(sidebar, /\{health\}/);
  assert.match(header, /readiness-pill/);
  assert.match(header, /readiness\.attention/);
  assert.match(header, /readiness\.state === 'ready'/);
  assert.match(overview, /readiness-summary/);
  assert.match(overview, /readiness-details/);
  assert.match(overview, /readyItems\.map/);
  assert.match(overview, /openAccess\(action\.focus\)/);
  assert.match(access, /data-access-focus="login"/);
  assert.match(access, /accessFocus\.value/);
  assert.match(styles, /--space-4:\s*16px/);
  assert.match(styles, /\.readiness-summary\.is-blocked/);
  assert.match(styles, /@media \(max-width: 520px\)[\s\S]*?\.readiness-summary \{ flex-wrap: wrap; \}/);
  assert.match(styles, /\.section \{[^}]*backdrop-filter: none/s);
});

test('adding a receiver starts on the pairing Token path, not discovery', async () => {
  const source = await read('dialogs/AddReceiver.tsx');
  assert.match(source, /useState<'discovery' \| 'token'>\('token'\)/);
  assert.doesNotMatch(source, /credentialSaved \? 'discovery'/);
  assert.match(source, /好友编辑 → 接收端/);
  assert.match(source, /Edit Friend → Receiver/);
  assert.match(source, /discovery.*发现好友.*Friend Discovery/);
});

test('program failures use the newest receipt per source and keep history out of current state', () => {
  const failed = { request_id: 'old', integration: 'codex', source_id: 'program', state: 'failed', updated_at: '2026-01-01T00:00:00Z',
    error: { code: 'CHECKSUM_MISMATCH', message: 'old failure' } };
  const retrying = { request_id: 'retry', integration: 'codex', source_id: 'program', state: 'downloading', updated_at: '2026-01-01T00:01:00Z' };
  const succeeded = { request_id: 'new', integration: 'codex', source_id: 'program', state: 'succeeded', updated_at: '2026-01-01T00:02:00Z' };
  const other = { request_id: 'other', integration: 'dsh', source_id: 'program', state: 'failed', updated_at: '2026-01-01T00:00:30Z' };
  assert.equal(latestDownloadBySource([failed, retrying]).find(item => item.integration === 'codex').state, 'downloading');
  assert.equal(latestDownloadBySource([failed, succeeded]).find(item => item.integration === 'codex').state, 'succeeded');
  assert.equal(latestDownloadBySource([succeeded, failed]).find(item => item.integration === 'codex').state, 'succeeded');
  assert.equal(latestDownloadBySource([failed, other]).find(item => item.integration === 'dsh').state, 'failed');
});

test('editor tabs share inline save failures, pending-restart state and program failure entry', async () => {
  const ui = await read('components/ui.tsx');
  const applied = await read('components/AppliedState.tsx');
  const models = await read('tabs/Models.tsx');
  const extensions = await read('tabs/Extensions.tsx');
  const access = await read('tabs/Access.tsx');
  const programs = await read('tabs/GlobalUpdates.tsx');
  const mock = await read('../../app/scripts/mock-server.mjs');
  assert.match(ui, /error\?: string \| null/);
  assert.match(ui, /\(!error \|\| conflict \|\| problems\.length > 0\)/);
  assert.match(ui, /savebar-error/);
  assert.match(ui, /重试保存/);
  assert.match(applied, /当前接收端仍在用旧配置/);
  for (const source of [models, extensions]) {
    assert.match(source, /<RestartNotice target={target} \/>/);
    assert.match(source, /error={saveError}/);
  }
  assert.match(access, /<RestartNotice target={target} \/>/);
  assert.match(access, /saveError/);
  assert.match(programs, /rowFailure/);
  assert.match(programs, /program-attention/);
  assert.match(programs, /program-failure/);
  assert.match(programs, /查看日志/);
  assert.match(programs, /latestDownloadBySource\(allDownloads\(\)\)/);
  assert.match(programs, /key: 'download:' \+ download\.request_id/);
  assert.match(programs, /key: 'job:' \+ job\.job_id/);
  assert.match(programs, /return Boolean\(row\.optional \|\| \(!row\.card && !row\.managed\)\)/);
  assert.match(programs, /下载属于来源操作/);
  assert.match(mock, /managed_installs: \[/);
  assert.match(mock, /Codex\/1\.0\.0\/codex\.exe/);
  assert.match(mock, /Codex\/1\.0\.1\/codex\.exe/);
  assert.match(mock, /--download-retrying/);
  assert.match(mock, /--download-recovered/);
});

test('a receiver without a native extension catalog still exposes shared MCP and uses the registered display name', async () => {
  const header = await read('components/Header.tsx');
  const dialogs = await read('dialogs/AddReceiver.tsx');
  const extensions = await read('tabs/Extensions.tsx');
  const access = await read('tabs/Access.tsx');
  assert.match(header, /item\.id === 'extensions'.*target\.sharedMcp\?\.entries\?\.length/);
  assert.match(dialogs, /item\.displayName \?\? item\.name/);
  assert.match(extensions, /\{target\.extensions \? <LocalCatalog target=\{target\} \/> : null\}/);
  assert.match(access, /case 'cn'/);
  assert.match(access, /case 'global'/);
});

test('the key card wraps by its own width and keeps the save action on a new row', async () => {
  const css = await read('styles.css');
  assert.match(css, /container-type:\s*inline-size/);
  assert.match(css, /@container \(max-width: 440px\)/);
  assert.match(css, /\.secret-row > \.btn\s*\{[^}]*width:\s*100%/s);
  assert.match(css, /\.secret-row\s*\{[^}]*flex-wrap:\s*wrap/s);
});

test('access tab stacks credentials on the left and custom env on the right, collapsing cleanly on narrow viewports', async () => {
  const access = await read('tabs/Access.tsx');
  const css = await read('styles.css');
  const accessBody = access.slice(access.indexOf('export function Access('));
  assert.match(
    accessBody,
    /<NativeFollow[\s\S]*?<div class="access-grid">\s*<div class="access-stack">[\s\S]*?<Login[\s\S]*?<Section title=\{t\('密钥', 'Keys'\)\}[\s\S]*?<Proxy[\s\S]*?<Token[\s\S]*?<\/div>\s*<CustomEnv[\s\S]*?<\/div>/,
  );
  assert.match(css, /\.access-grid\s*\{\s*display:\s*grid;\s*grid-template-columns:\s*minmax\(0,\s*[^)]+\)\s+minmax\(0,\s*[^)]+\)/);
  assert.match(css, /\.access-stack\s*\{[^}]*flex-direction:\s*column;[^}]*min-width:\s*0/s);
  assert.match(css, /@media \(max-width: 1180px\)\s*\{[^}]*\.access-grid\s*\{\s*grid-template-columns:\s*minmax\(0,\s*1fr\)/s);
  assert.match(css, /\.custom-env-row-main\s*\{[^}]*display:\s*grid;[^}]*minmax\(0,\s*1fr\)[^}]*min-width:\s*0/s);
  assert.match(css, /\.custom-env-name,\s*\.custom-env-value\s*\{[^}]*width:\s*100%;[^}]*min-width:\s*0;[^}]*max-width:\s*100%/s);
  assert.match(css, /@container \(max-width: 680px\)\s*\{[\s\S]*?\.custom-env-row-main > \.btn-icon\s*\{\s*grid-column:\s*3;\s*grid-row:\s*1;[\s\S]*?\.custom-env-value\s*\{\s*grid-column:\s*1 \/ -1;\s*grid-row:\s*2;/);
  assert.match(css, /@container \(max-width: 360px\)\s*\{[\s\S]*?\.custom-env-row-main > \.btn-icon\s*\{\s*grid-column:\s*2;\s*grid-row:\s*1;[\s\S]*?\.custom-env-row-main > \.segmented\s*\{\s*grid-column:\s*1 \/ -1;\s*grid-row:\s*2;/);
});

test('aurora background spans the full shell height instead of clipping at a fixed viewport edge', async () => {
  const app = await read('App.tsx');
  const css = await read('styles.css');
  assert.match(app, /<div class="shell">\s*<div class="aurora"/);
  assert.match(css, /\.shell\s*\{[^}]*position:\s*relative;[^}]*min-height:\s*100vh/s);
  assert.match(css, /\.aurora\s*\{\s*position:\s*absolute;\s*inset:\s*0;\s*overflow:\s*hidden;[^}]*z-index:\s*0/s);
  assert.doesNotMatch(css, /\.aurora\s*\{[^}]*position:\s*fixed/s);
});


test('program updates is a global sidebar entry, not a per-instance tab', async () => {
  const store = await read('store.ts');
  assert.doesNotMatch(store, /label: '程序维护'/);
  assert.match(store, /globalPage/);
  assert.match(store, /openUpdates/);
  const sidebar = await read('components/Sidebar.tsx');
  assert.match(sidebar, /程序更新/);
  assert.match(sidebar, /Program Updates/);
  assert.match(sidebar, /openUpdates/);
  const app = await read('App.tsx');
  assert.match(app, /globalPage\.value === 'updates'/);
  assert.match(app, /GlobalUpdates/);
  assert.doesNotMatch(app, /active === 'updates'/);
  const page = await read('tabs/GlobalUpdates.tsx');
  const mark = page.indexOf('/api/harness-update-maintenance');
  const stop = page.indexOf("lifecycle(item, 'stop')");
  assert.ok(mark >= 0 && stop > mark, 'maintenance must be marked before stopping the service');
  assert.match(page, /confirmed_idle/);
  assert.match(page, /harness-update-request/);
  assert.match(page, /execute: true/);
  assert.match(page, /serviceStopped\(fresh\.active, fresh\.mainPid\)/);
  assert.match(page, /全部更新/);
  assert.match(page, /确认更新/);
  assert.match(page, /installStatus/);
  assert.match(page, /checking\.value \|\| Boolean\(operation\.value\) \|\| Boolean\(siteBusy\.value\)/);
  assert.doesNotMatch(page, /当前不可维护/);
  assert.match(page, /harness-program-download/);
  assert.match(page, /autoInstall: !optional/);
  assert.match(page, /class="program-list"/);
  assert.match(page, /programRows\(/);
  assert.match(page, /class="program-row"/);
  assert.match(page, /title=\{row\.path\}/);
  assert.match(page, /row\.optional/);
  assert.match(page, /program-hint/);
  assert.match(page, /OptionalDependencyRows/);
  assert.match(page, /function LogDialog/);
  assert.match(page, /role="log"/);
  assert.match(page, /sourceId: source\.id/);
  assert.match(page, /restoreTargets: originallyRunning\.map/);
  assert.match(page, /didNotSubmitUpdate\(requested\)/);
  assert.match(page, /serverManagedJob\(accepted/);
  assert.match(page, /waitForFresh\(refresh, check/);
  assert.match(page, /if \(!jobStarted\) \{\s+const clearError/);
  assert.match(page, /operation\.value = null;\s+releaseSiteBusy\(\);[\s\S]*?void refresh\(\);/);
  assert.match(page, /disabled=\{checkLocked\(\)\}>\{t\('检查更新'/);
  assert.match(page, /activeProgramWrites\(\)/);
  assert.match(page, /checkFailureMessage\(result\.results/);
  assert.match(page, /jobsForProgram\(row, allJobs\(\)\)/);
  assert.match(page, /harness-program-proxy/);
  assert.match(page, /type="text" class="input mono" value=\{url\}/);
  assert.match(page, /harness-program-download-progress\?requestId=/);
  assert.match(page, /<progress aria-label=\{view\.text\} max=\{view\.total \?\? 1\} value=\{view\.value\}/);
  assert.doesNotMatch(page, /← 返回|closeGlobalPage|class="update-card"|操作结果/);
  assert.doesNotMatch(page, /allow_execute/);
  assert.doesNotMatch(page, /维护账本|心跳表/);
});

test('the local page exposes check, maintenance and actual-execution endpoints', async () => {
  const server = await readFile(new URL('../server.mjs', import.meta.url), 'utf8');
  for (const route of ['harness-update-check', 'harness-update-maintenance', 'harness-update-request', 'harness-update-allow', 'harness-update-cancel']) {
    assert.match(server, new RegExp(`'${route}'`));
  }
});
