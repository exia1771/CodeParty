import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import http, { createServer } from 'node:http';
import { link, mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import test from 'node:test';
import { BROWSER_PREVIEW_TOOLS, BrowserPreviewError, callBrowserPreviewTool, closeBrowserPreviews, launchBrowserPreviewEngine,
  isBrowserPreviewTool } from '../browser-preview.mjs';

const PROJECT = '11111111-1111-4111-8111-111111111111';
const MEMBER = '22222222-2222-4222-8222-222222222222';
const RECEIVER = '33333333-3333-4333-8333-333333333333';
const REQUEST = '44444444-4444-4444-8444-444444444444';
const BRANCH = '55555555-5555-4555-8555-555555555555';
const hash = data => createHash('sha256').update(data).digest('hex');
const title = 'Synthetic local web preview';
const openArgs = { root: 'site', entry: 'index.html', title };
const idleLong = { idleIntervalMs: 60000 };

function fakeEngine({ withCdp = true, failFetchEnable = false } = {}) {
  const calls = [], routes = { http: null, ws: null };
  const engine = { calls, routes, closed: false, contextOptions: null, frameCounter: 0, frameBytes: null, onEvents: {},
    cdpCalls: [], fetchDecisions: [], closedTargets: [], pageCdp: null, browserCdp: null, childFrames: [] };
  const mainFrame = {
    url: () => page.currentUrl,
    page: () => page,
  };
  const page = {
    currentUrl: 'about:blank', events: {},
    url() { return this.currentUrl; },
    mainFrame() { return mainFrame; },
    frames() { return [mainFrame, ...engine.childFrames]; },
    setDefaultTimeout(ms) { calls.push(['timeout', ms]); },
    on(name, handler) { this.events[name] = handler; },
    async goto(url, options) {
      calls.push(['goto', url, options]);
      const route = makeRoute(url, { navigation: true, frame: mainFrame });
      await routes.http(route);
      if (route.aborted) { this.currentUrl = 'about:blank'; throw new Error('synthetic navigation denied'); }
      this.currentUrl = url;
      engine.frameCounter += 1;
      engine.pageCdp?.emit('Page.frameNavigated', { frame: { id: 'frame-primary', loaderId: `loader-${engine.frameCounter}`, url } });
    },
    async reload(options) {
      calls.push(['reload', options]);
      const route = makeRoute(this.currentUrl, { navigation: true, frame: mainFrame });
      await routes.http(route);
      if (route.aborted) throw new Error('synthetic reload denied');
      engine.frameCounter += 1;
      engine.pageCdp?.emit('Page.frameNavigated', { frame: { id: 'frame-primary', loaderId: `loader-${engine.frameCounter}`, url: this.currentUrl } });
    },
    locator(selector) {
      return {
        click: async () => { calls.push(['click', selector]); engine.frameCounter += 1; },
        fill: async value => { calls.push(['fill', selector, value]); engine.frameCounter += 1; },
      };
    },
    mouse: {
      click: async (x, y) => { calls.push(['mouse', x, y]); engine.frameCounter += 1; },
      wheel: async (x, y) => { calls.push(['wheel', x, y]); engine.frameCounter += 1; },
      move: async (x, y) => { calls.push(['mouse-move', x, y]); },
      down: async options => { calls.push(['mouse-down', options?.button ?? 'left']); },
      up: async options => { calls.push(['mouse-up', options?.button ?? 'left']); },
    },
    keyboard: {
      down: async key => { calls.push(['key-down', key]); },
      up: async key => { calls.push(['key-up', key]); },
      insertText: async text => { calls.push(['text', text]); },
    },
    async evaluate(fn) { calls.push(['evaluate', typeof fn]); return []; },
    async setViewportSize(size) {
      if (engine.viewportDelayMs) await delay(engine.viewportDelayMs);
      calls.push(['viewport', size.width, size.height, this.viewportSize?.width ?? null]);
      this.viewportSize = size;
    },
    async screenshot(options) {
      calls.push(['screenshot', options, this.viewportSize?.width ?? null]);
      return engine.frameBytes ?? Buffer.from([0xff, 0xd8, engine.frameCounter % 256, 0xff, 0xd9]);
    },
  };
  const makeCdp = kind => {
    const listeners = new Map();
    return {
      detached: false,
      on(name, handler) {
        if (!listeners.has(name)) listeners.set(name, []);
        listeners.get(name).push(handler);
      },
      emit(name, payload) {
        for (const handler of listeners.get(name) ?? []) handler(payload);
      },
      async send(method, params = {}) {
        engine.cdpCalls.push([kind, method, params]);
        if (method === 'Fetch.enable' && failFetchEnable) throw new Error('synthetic fetch enable failed');
        if (method === 'Page.getFrameTree') return { frameTree: { frame: { id: 'frame-primary', url: page.currentUrl } } };
        if (method === 'Target.getTargetInfo') return { targetInfo: { targetId: 'target-primary', browserContextId: 'ctx-1', type: 'page' } };
        if (method === 'Target.closeTarget') engine.closedTargets.push(params.targetId);
        if (method === 'Fetch.continueRequest') engine.fetchDecisions.push({ requestId: params.requestId, action: 'continue' });
        if (method === 'Fetch.failRequest') engine.fetchDecisions.push({ requestId: params.requestId, action: 'fail', errorReason: params.errorReason });
        return {};
      },
      async detach() { this.detached = true; },
    };
  };
  const context = {
    events: {}, page, closed: false,
    async route(pattern, handler) { calls.push(['http-route', pattern]); routes.http = handler; },
    async routeWebSocket(pattern, handler) { calls.push(['websocket-route', pattern]); routes.ws = handler; },
    async addInitScript(script) { calls.push(['init-script', typeof script]); },
    async newPage() { return page; },
    ...(withCdp ? { async newCDPSession() { engine.pageCdp = makeCdp('page'); return engine.pageCdp; } } : {}),
    on(name, handler) { this.events[name] = handler; },
    async close() { this.closed = true; },
  };
  const browser = {
    async newContext(options) { engine.contextOptions = options; return context; },
    ...(withCdp ? { async newBrowserCDPSession() { engine.browserCdp = makeCdp('browser'); return engine.browserCdp; } } : {}),
    on(name, handler) { engine.onEvents[name] = handler; },
    async close() { engine.closed = true; },
  };
  engine.context = context;
  engine.page = page;
  engine.mainFrame = mainFrame;
  engine.launch = async () => browser;
  return engine;
}

function makeRoute(url, { method = 'GET', navigation = false, frame = null } = {}) {
  return {
    response: null, aborted: false, abortReason: null,
    request: () => ({
      url: () => url,
      method: () => method,
      isNavigationRequest: () => navigation,
      ...(frame ? { frame: () => frame } : {}),
    }),
    async abort(reason = 'failed') { this.aborted = true; this.abortReason = reason; },
    async fulfill(response) { this.response = response; },
    async continue() { this.continued = true; },
  };
}

const PUBLIC_DNS = async () => [{ address: '93.184.216.34', family: 4 }];

async function fixture(t) {
  const scratch = path.resolve(process.env.HARNESSHUB_TEST_SCRATCH ?? os.tmpdir());
  const root = await mkdtemp(path.join(scratch, 'hh-browser-preview-'));
  t.after(async () => {
    await closeBrowserPreviews();
    assert.match(path.relative(scratch, root), /^hh-browser-preview-[^\\/]+$/);
    await rm(root, { recursive: true, force: true });
  });
  const workspace = path.join(root, 'work'), site = path.join(workspace, 'site');
  await mkdir(path.join(site, 'assets'), { recursive: true });
  await writeFile(path.join(site, 'index.html'), '<!doctype html><link rel="stylesheet" href="assets/style.css"><h1>Local page</h1>');
  await writeFile(path.join(site, 'assets', 'style.css'), 'h1 { color: blue; }');
  await writeFile(path.join(site, 'assets', '示例.js'), 'console.info("synthetic");');
  await writeFile(path.join(workspace, 'not-selected.html'), '<p>outside selected site</p>');
  const hub = {
    reports: [], fail: false,
    async post(endpoint, body, options) {
      this.reports.push({ endpoint, body, options });
      if (this.fail) throw new Error('synthetic transport outage');
      return { accepted: true };
    },
  };
  const bridge = { meta: { entries: { receiver_browser_previews: true } }, hub,
    config: { workspace, projectId: PROJECT, membershipId: MEMBER,
      localContext: { projectId: PROJECT, membershipId: MEMBER, generation: 4, receiverInstanceId: RECEIVER,
        requestId: REQUEST, branchId: BRANCH } } };
  return { root, workspace, site, hub, bridge };
}

const call = (f, name, args, engine, options = {}) =>
  callBrowserPreviewTool(f.bridge, name, args, { ...idleLong, launchEngine: engine?.launch, ...options });

test('tool inventory is bounded and the capability plus exact native route are required', async t => {
  const f = await fixture(t), engine = fakeEngine();
  assert.equal(BROWSER_PREVIEW_TOOLS.length, 10);
  assert.ok(BROWSER_PREVIEW_TOOLS.every(tool => isBrowserPreviewTool(tool.name) && tool.name.length <= 20
    && tool.inputSchema.additionalProperties === false));
  assert.equal(isBrowserPreviewTool('browser_eval'), false);
  await assert.rejects(callBrowserPreviewTool({ ...f.bridge, meta: {} }, 'browser_open', openArgs, { launchEngine: engine.launch }),
    { code: 'BROWSER_PREVIEW_UNAVAILABLE' });
  await assert.rejects(callBrowserPreviewTool({ ...f.bridge, config: { ...f.bridge.config, localContext: null } },
    'browser_open', openArgs, { launchEngine: engine.launch }), { code: 'BROWSER_PREVIEW_UNAVAILABLE' });
  await assert.rejects(callBrowserPreviewTool({ ...f.bridge, config: { ...f.bridge.config,
    localContext: { ...f.bridge.config.localContext, requestId: null } } },
    'browser_open', openArgs, { launchEngine: engine.launch }), { code: 'BROWSER_PREVIEW_UNAVAILABLE' });
  for (const args of [{ ...openArgs, url: 'https://not-supported.invalid/' }, { ...openArgs, root: '..' },
    { ...openArgs, entry: 'https://not-supported.invalid/' }, { ...openArgs, root: f.site }]) {
    await assert.rejects(call(f, 'browser_open', args, engine), { code: 'BROWSER_PREVIEW_INVALID_ARGUMENT' });
  }
  assert.equal(engine.calls.length, 0);
  assert.equal(f.hub.reports.length, 0);
});

test('actual browser adapter is restricted to selected relative content and sends exact frame/report identity', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const receipt = await call(f, 'browser_open', openArgs, engine);
  assert.equal(receipt.reported, true);
  assert.equal(receipt.sequence, 1);
  const { body, endpoint, options } = f.hub.reports[0];
  assert.equal(endpoint, `/api/v1/projects/${PROJECT}/browser-previews/report`);
  assert.equal(options.retries, 0);
  assert.deepEqual(body, { membership_id: MEMBER, receiver_instance_id: RECEIVER, generation: 4,
    workspace_request_id: REQUEST, branch_id: BRANCH, preview_id: receipt.preview_id, state: 'open', sequence: 1,
    title, entry: 'index.html', action: 'open', width: 1280, height: 720, frame_type: 'image/jpeg',
    frame_base64: Buffer.from([0xff, 0xd8, 1, 0xff, 0xd9]).toString('base64') });
  assert.equal(engine.contextOptions.offline, true);
  assert.equal(engine.contextOptions.serviceWorkers, 'block');
  assert.equal(engine.contextOptions.acceptDownloads, false);
  assert.equal(engine.contextOptions.bypassCSP, false);
  assert.deepEqual(engine.contextOptions.permissions, []);
  assert.deepEqual(engine.contextOptions.viewport, { width: 1280, height: 720 });
  const origin = new URL(engine.page.url()).origin;
  const own = makeRoute(`${origin}/assets/style.css?revision=1`, { frame: engine.mainFrame });
  await engine.routes.http(own);
  assert.equal(own.response.contentType, 'text/css; charset=utf-8');
  assert.equal(own.response.body.toString(), 'h1 { color: blue; }');
  assert.match(own.response.headers['content-security-policy'], /connect-src 'self'/);
  assert.match(own.response.headers['content-security-policy'], /worker-src 'none'/);
  const unicode = makeRoute(`${origin}/assets/${encodeURIComponent('示例.js')}`, { frame: engine.mainFrame });
  await engine.routes.http(unicode);
  assert.equal(unicode.response.body.toString(), 'console.info("synthetic");');
  const head = makeRoute(`${origin}/assets/style.css`, { method: 'HEAD', frame: engine.mainFrame });
  await engine.routes.http(head);
  assert.equal(head.response.body.length, 0);
  for (const route of [
    makeRoute('https://outside.invalid/file.html', { navigation: true, frame: engine.mainFrame }), makeRoute('file:///not-allowed', { frame: engine.mainFrame }),
    makeRoute(`${origin}/not-selected.html`, { navigation: true, frame: engine.mainFrame }), makeRoute(`${origin}/assets%2Fstyle.css`, { frame: engine.mainFrame }),
    makeRoute(`${origin}/index.html`, { method: 'POST', frame: engine.mainFrame }), makeRoute(`${origin}/assets/style.css`, { navigation: true, frame: engine.mainFrame }),
  ]) {
    await engine.routes.http(route);
    assert.equal(route.aborted, true);
    assert.equal(route.response, null);
  }
  let wsClosed = false;
  await engine.routes.ws({ close: async () => { wsClosed = true; } });
  assert.equal(wsClosed, true);
  let popupClosed = false;
  engine.context.events.page({ close: async () => { popupClosed = true; } });
  await delay(0);
  assert.equal(popupClosed, true);
});

test('bounded current-page click, fill, scroll, reload and close produce monotonic actual frame reports', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const opened = await call(f, 'browser_open', openArgs, engine);
  const preview_id = opened.preview_id;
  const local = { preview_id };
  for (const [name, args] of [
    ['browser_click', { ...local, selector: '#button' }], ['browser_click', { ...local, x: 120, y: 30 }],
    ['browser_fill', { ...local, selector: 'input', value: 'fixed test input' }],
    ['browser_scroll', { ...local, delta_x: 0, delta_y: 600 }], ['browser_snapshot', local],
  ]) await call(f, name, args, engine);
  await writeFile(path.join(f.site, 'assets', 'style.css'), 'h1 { color: red; }');
  await call(f, 'browser_reload', local, engine);
  const own = makeRoute(`${new URL(engine.page.url()).origin}/assets/style.css`, { frame: engine.mainFrame });
  await engine.routes.http(own);
  assert.equal(own.response.body.toString(), 'h1 { color: red; }');
  assert.ok(engine.calls.some(call => call[0] === 'fill' && call[1] === 'css=input'));
  assert.ok(engine.calls.some(call => call[0] === 'mouse' && call[1] === 120 && call[2] === 30));
  const closed = await call(f, 'browser_close', local, engine);
  assert.equal(closed.state, 'closed');
  assert.equal(engine.closed, true);
  assert.equal(engine.context.closed, true);
  assert.deepEqual(f.hub.reports.map(report => report.body.sequence), Array.from({ length: 8 }, (_, i) => i + 1));
  assert.deepEqual(f.hub.reports.map(report => report.body.action), ['open', 'click', 'click', 'fill', 'scroll', 'snapshot', 'reload', 'close']);
  assert.equal('frame_base64' in f.hub.reports.at(-1).body, false);
  assert.equal('width' in f.hub.reports.at(-1).body, false);
  assert.ok(!JSON.stringify(f.hub.reports.map(item => item.body)).includes('fixed test input'));
  await assert.rejects(call(f, 'browser_snapshot', local, engine), { code: 'BROWSER_PREVIEW_NOT_FOUND' });
});

test('browser capture omits the bound private memory directory within a selected page', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const memoryRoot = path.join(f.site, 'receiver-memory');
  await mkdir(path.join(memoryRoot, '.harness', 'v2', 'fixture-hub'), { recursive: true });
  await writeFile(path.join(memoryRoot, '.harness', 'v2', 'fixture-hub', 'global.json'), 'synthetic note');
  await writeFile(path.join(memoryRoot, 'private-metadata.txt'), 'synthetic private root marker');
  f.bridge.config.localContext = { ...f.bridge.config.localContext, memoryRoot };
  await call(f, 'browser_open', openArgs, engine);
  const route = makeRoute(`${new URL(engine.page.url()).origin}/receiver-memory/private-metadata.txt`);
  await engine.routes.http(route);
  assert.equal(route.response, null);
  assert.equal(route.aborted, true);
});

test('browser capture rejects a tree with multiply-linked ordinary files before rendering it', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const first = path.join(f.site, 'assets', 'ordinary.txt'), second = path.join(f.site, 'assets', 'second-fixture.txt');
  await writeFile(first, 'synthetic public asset');
  try { await link(first, second); }
  catch (error) { if (['EPERM', 'ENOTSUP', 'EOPNOTSUPP', 'EXDEV'].includes(error.code)) return t.skip('Test filesystem does not support hard links'); throw error; }
  await assert.rejects(call(f, 'browser_open', openArgs, engine), { code: 'WEB_ARTIFACT_PATH_DENIED' });
  assert.ok(!engine.calls.some(call => ['goto', 'screenshot'].includes(call[0])));
  assert.ok(!f.hub.reports.some(report => report.body.frame_base64));
  await rm(second);
  const opened = await call(f, 'browser_open', openArgs, engine);
  assert.ok(opened.preview_id);
});

test('old preview IDs, wrong branch/generation and invalid action arguments cannot control a preview', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const opened = await call(f, 'browser_open', openArgs, engine), local = { preview_id: opened.preview_id };
  await assert.rejects(call(f, 'browser_snapshot', { preview_id: MEMBER }, engine), { code: 'BROWSER_PREVIEW_NOT_FOUND' });
  const otherBinding = { ...f.bridge, config: { ...f.bridge.config,
    localContext: { ...f.bridge.config.localContext, generation: 5 } } };
  await assert.rejects(callBrowserPreviewTool(otherBinding, 'browser_click', { ...local, x: 0, y: 0 }),
    { code: 'BROWSER_PREVIEW_NOT_FOUND' });
  for (const [name, args] of [['browser_click', { ...local, x: 1280, y: 0 }], ['browser_click', { ...local, x: 0, y: 0, selector: '#button' }],
    ['browser_click', { ...local, selector: 'div >> text=other' }], ['browser_fill', { ...local, selector: 'input', value: 'a'.repeat(2001) }],
    ['browser_scroll', { ...local, delta_x: 0, delta_y: 2001 }], ['browser_snapshot', { ...local, url: 'https://outside.invalid/' }]]) {
    await assert.rejects(call(f, name, args, engine), { code: 'BROWSER_PREVIEW_INVALID_ARGUMENT' });
  }
  assert.equal(f.hub.reports.length, 1);
  engine.page.currentUrl = 'https://outside.invalid/';
  await assert.rejects(call(f, 'browser_snapshot', local, engine), { code: 'BROWSER_PREVIEW_NAVIGATION_BLOCKED' });
  assert.ok(engine.page.url().endsWith('/index.html'));
});

test('engine unavailability, frame over-limit, report failure and browser shutdown never fake a confirmation', async t => {
  const f = await fixture(t);
  await assert.rejects(callBrowserPreviewTool(f.bridge, 'browser_open', openArgs, { launchEngine: async () => {
    throw new BrowserPreviewError('BROWSER_PREVIEW_UNAVAILABLE', 'synthetic unavailable');
  } }), { code: 'BROWSER_PREVIEW_UNAVAILABLE' });
  const engine = fakeEngine();
  engine.frameBytes = Buffer.alloc(768 * 1024 + 1, 255);
  engine.frameBytes[1] = 0xd8;
  await assert.rejects(call(f, 'browser_open', openArgs, engine), { code: 'BROWSER_PREVIEW_FRAME_FAILED' });
  assert.equal(engine.closed, true);
  assert.equal(f.hub.reports.length, 0);

  const failedOpen = fakeEngine();
  f.hub.fail = true;
  await assert.rejects(call(f, 'browser_open', openArgs, failedOpen), { code: 'BROWSER_PREVIEW_REPORT_FAILED' });
  assert.equal(failedOpen.closed, true);
  f.hub.fail = false;
  const ready = fakeEngine(), opened = await call(f, 'browser_open', openArgs, ready), args = { preview_id: opened.preview_id };
  f.hub.fail = true;
  await assert.rejects(call(f, 'browser_snapshot', args, ready), error => error.code === 'BROWSER_PREVIEW_REPORT_FAILED' && error.details.reported === false);
  f.hub.fail = false;
  const snapshot = await call(f, 'browser_snapshot', args, ready);
  assert.equal(snapshot.sequence, 3, 'retry uses a later sequence even when an older report was not confirmed');
  f.hub.fail = true;
  await assert.rejects(call(f, 'browser_close', args, ready), { code: 'BROWSER_PREVIEW_REPORT_FAILED' });
  assert.equal(ready.closed, true);
  assert.equal(ready.context.closed, true);
  assert.equal(f.hub.reports.at(-1).body.state, 'closed');
});

test('idle frames report changes or a bounded heartbeat; shutdown removes all timers and browsers', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const opened = await call(f, 'browser_open', openArgs, engine, { idleIntervalMs: 25, heartbeatMs: 150 });
  // Equal frames may be skipped until a heartbeat; a changed frame should be delivered.
  engine.frameCounter += 1;
  async function waitForReport(previous) {
    const deadline = Date.now() + 2000;
    while (f.hub.reports.length <= previous && Date.now() < deadline) await delay(20);
    assert.ok(f.hub.reports.length > previous, 'idle frame not delivered');
  }
  await waitForReport(1);
  assert.equal(f.hub.reports[1].body.action, 'idle');
  const before = f.hub.reports.length;
  await waitForReport(before);
  assert.equal(f.hub.reports.at(-1).body.preview_id, opened.preview_id);
  await closeBrowserPreviews();
  assert.equal(engine.closed, true);
  assert.equal(f.hub.reports.at(-1).body.state, 'closed');
  const count = f.hub.reports.length;
  await delay(120);
  assert.equal(f.hub.reports.length, count);
});

function jpegSize(bytes) {
  let offset = 2;
  while (offset + 4 <= bytes.length) {
    if (bytes[offset++] !== 0xff) return null;
    while (bytes[offset] === 0xff) offset++;
    const marker = bytes[offset++];
    if (marker === 0xd9 || marker === 0xda) break;
    if (marker >= 0xd0 && marker <= 0xd7) continue;
    const count = bytes.readUInt16BE(offset);
    if (count < 2 || offset + count > bytes.length) return null;
    if ([0xc0, 0xc1, 0xc2].includes(marker) && count >= 7)
      return [bytes.readUInt16BE(offset + 5), bytes.readUInt16BE(offset + 3)];
    offset += count;
  }
  return null;
}

test('actual isolated Chromium/Edge preview smoke (explicit opt-in)', {
  skip: process.env.HARNESSHUB_BROWSER_SMOKE !== '1' ? 'Set HARNESSHUB_BROWSER_SMOKE=1 after restoring the isolated Playwright dependency.' : false,
  timeout: 60000,
}, async t => {
  const f = await fixture(t);
  // Synthetic project only. Never connect to the user's normal browser or any external target.
  await writeFile(path.join(f.site, 'index.html'),
    '<!doctype html><link rel="stylesheet" href="assets/style.css"><h1 id="label">Before</h1><input id="text"><button id="change">Click</button><p id="local">checking</p><p id="external">checking</p><script src="assets/logic.js"></script>');
  await writeFile(path.join(f.site, 'assets', 'logic.js'),
    "document.getElementById('change').addEventListener('click', () => { document.getElementById('label').textContent = 'After'; });" +
    "fetch('assets/style.css').then(r => r.text()).then(() => document.getElementById('local').textContent = 'relative asset available');" +
    "fetch('https://outside.invalid/').then(() => document.getElementById('external').textContent = 'unexpected').catch(() => document.getElementById('external').textContent = 'external blocked');");
  let actualContext;
  const launchEngine = async options => {
    const browser = await launchBrowserPreviewEngine(options);
    return { async newContext(options) { actualContext = await browser.newContext(options); return actualContext; },
      on: browser.on.bind(browser), close: browser.close.bind(browser) };
  };
  const opened = await callBrowserPreviewTool(f.bridge, 'browser_open', openArgs, { ...idleLong, launchEngine });
  const local = { preview_id: opened.preview_id };
  const page = actualContext.pages()[0];
  await page.getByText('relative asset available').waitFor({ state: 'visible', timeout: 5000 });
  await page.getByText('external blocked').waitFor({ state: 'visible', timeout: 5000 });
  const first = Buffer.from(f.hub.reports[0].body.frame_base64, 'base64');
  assert.ok(first.length > 1000 && first.length <= 768 * 1024);
  assert.deepEqual([...first.subarray(0, 2)], [0xff, 0xd8]);
  assert.deepEqual(jpegSize(first), [1280, 720]);
  await callBrowserPreviewTool(f.bridge, 'browser_click', { ...local, selector: '#change' }, idleLong);
  assert.equal(await page.locator('#label').textContent(), 'After');
  const second = Buffer.from(f.hub.reports.at(-1).body.frame_base64, 'base64');
  assert.notEqual(hash(second), hash(first), 'real page changes after a real browser click');
  await callBrowserPreviewTool(f.bridge, 'browser_fill', { ...local, selector: '#text', value: 'synthetic text' }, idleLong);
  assert.equal(await page.locator('#text').inputValue(), 'synthetic text');
  await callBrowserPreviewTool(f.bridge, 'browser_scroll', { ...local, delta_x: 0, delta_y: 100 }, idleLong);
  await writeFile(path.join(f.site, 'index.html'), '<!doctype html><h1>Reloaded own project</h1>');
  await callBrowserPreviewTool(f.bridge, 'browser_reload', local, idleLong);
  const reloaded = Buffer.from(f.hub.reports.at(-1).body.frame_base64, 'base64');
  assert.notEqual(hash(reloaded), hash(second));
  await callBrowserPreviewTool(f.bridge, 'browser_close', local, idleLong);
  assert.equal(f.hub.reports.at(-1).body.state, 'closed');
});


test('opt-in stream opens one websocket after the open report and then stops HTTP idle snapshots', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const sockets = [];
  class TestSocket {
    constructor(url, options) {
      this.url = url; this.options = options; this.readyState = 0; this.bufferedAmount = 0;
      this.sent = []; this.listeners = new Map(); sockets.push(this);
    }
    addEventListener(name, handler) {
      if (!this.listeners.has(name)) this.listeners.set(name, []);
      this.listeners.get(name).push(handler);
    }
    emit(name, event = {}) { for (const handler of this.listeners.get(name) ?? []) handler(event); }
    send(data) { this.sent.push(data); }
    close(code = 1000, reason = '') { this.readyState = 3; this.emit('close', { code, reason }); }
    control() { return this.sent.filter(item => typeof item === 'string').map(item => JSON.parse(item)); }
  }
  const bridge = { ...f.bridge,
    meta: { entries: { receiver_browser_previews: true, receiver_browser_preview_stream: true } },
    config: { ...f.bridge.config, baseUrl: 'https://hub.example.test', token: 'synthetic-token' } };
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open', openArgs, {
    idleIntervalMs: 40, heartbeatMs: 40, launchEngine: engine.launch,
    webSocketFactory: (url, options) => new TestSocket(url, options),
  });
  assert.equal(receipt.reported, true);
  assert.equal(f.hub.reports.length, 1, 'the open report is still the discovery/lifecycle path');
  const socket = sockets[0];
  assert.equal(socket.url, 'wss://hub.example.test/api/v1/projects/' + PROJECT + '/browser-previews/stream');
  assert.equal(socket.options.headers.Authorization, 'Bearer synthetic-token');
  assert.deepEqual(socket.options.protocols, ['harnesshub.browser-frame.v1']);

  socket.readyState = 1;
  socket.emit('open', {});
  const hello = socket.control().find(item => item.type === 'hello');
  assert.equal(hello.preview_id, receipt.preview_id);
  assert.equal(hello.generation, 4);

  socket.emit('message', { data: JSON.stringify({ type: 'welcome', stream_id: 'stream', viewer_count: 1,
    settings: { revision: 1, fps: 30, height: 1080, quality: 'sharp' } }) });
  await delay(160);
  assert.equal(engine.page.viewportSize.width, 1920);
  assert.equal(engine.page.viewportSize.height, 1080);
  const frame = socket.sent.find(item => Buffer.isBuffer(item));
  assert.ok(frame, 'a binary frame reaches the Hub');
  assert.equal(frame.readUInt16BE(16), 1920);
  assert.equal(frame.readUInt16BE(18), 1080);
  const reportsWhileStreaming = f.hub.reports.length;
  await delay(120);
  assert.equal(f.hub.reports.length, reportsWhileStreaming, 'no HTTP idle snapshot while a modern viewer is active');

  socket.emit('message', { data: JSON.stringify({ type: 'settings', revision: 2, fps: 5, height: 720, quality: 'auto' }) });
  await delay(60);
  assert.equal(engine.page.viewportSize.width, 1280);
  assert.equal(engine.page.viewportSize.height, 720);

  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: receipt.preview_id }, { launchEngine: engine.launch });
  assert.equal(socket.readyState, 3);
  assert.equal(f.hub.reports.at(-1).body.action, 'close', 'close still uses the HTTP lifecycle report');
});

test('stream without modern viewers keeps the low-frequency HTTP snapshot for old Desktop', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const sockets = [];
  class TestSocket {
    constructor(url, options) {
      this.url = url; this.options = options; this.readyState = 0; this.bufferedAmount = 0;
      this.sent = []; this.listeners = new Map(); sockets.push(this);
    }
    addEventListener(name, handler) {
      if (!this.listeners.has(name)) this.listeners.set(name, []);
      this.listeners.get(name).push(handler);
    }
    emit(name, event = {}) { for (const handler of this.listeners.get(name) ?? []) handler(event); }
    send(data) { this.sent.push(data); }
    close(code = 1000, reason = '') { this.readyState = 3; this.emit('close', { code, reason }); }
    control() { return this.sent.filter(item => typeof item === 'string').map(item => JSON.parse(item)); }
  }
  const bridge = { ...f.bridge,
    meta: { entries: { receiver_browser_previews: true, receiver_browser_preview_stream: true } },
    config: { ...f.bridge.config, baseUrl: 'https://hub.example.test', token: 'synthetic-token' } };
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open', openArgs, {
    idleIntervalMs: 30, heartbeatMs: 30, launchEngine: engine.launch,
    webSocketFactory: (url, options) => new TestSocket(url, options),
  });
  const socket = sockets[0];
  socket.readyState = 1;
  socket.emit('open', {});
  socket.emit('message', { data: JSON.stringify({ type: 'welcome', stream_id: 'stream', viewer_count: 0,
    settings: { revision: 1, fps: 30, height: 720, quality: 'auto' } }) });
  await delay(120);
  const withZero = f.hub.reports.length;
  assert.ok(withZero >= 2, 'old Desktop polling still gets fresh HTTP snapshots while no modern viewer exists');
  assert.equal(socket.sent.filter(item => Buffer.isBuffer(item)).length, 0, 'no high-frequency WS capture with zero viewers');

  socket.emit('message', { data: JSON.stringify({ type: 'viewers', count: 1 }) });
  await delay(120);
  const highFrequencyFrom = f.hub.reports.length;
  assert.ok(socket.sent.filter(item => Buffer.isBuffer(item)).length > 0, 'modern viewer starts the binary stream');
  await delay(80);
  assert.equal(f.hub.reports.length, highFrequencyFrom, 'HTTP idle stops once a modern viewer is active');

  socket.emit('message', { data: JSON.stringify({ type: 'viewers', count: 0 }) });
  await delay(120);
  assert.ok(f.hub.reports.length > highFrequencyFrom, 'HTTP idle resumes when the last modern viewer leaves');

  const beforeDrop = f.hub.reports.length;
  socket.emit('close', { code: 1006, reason: 'transport' });
  await delay(120);
  assert.ok(f.hub.reports.length > beforeDrop, 'a transport drop keeps the HTTP lifecycle snapshot alive');
  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: receipt.preview_id }, { launchEngine: engine.launch });
});


test('a settings resize and a concurrent AI action share one page lock', async t => {
  const f = await fixture(t), engine = fakeEngine();
  engine.viewportDelayMs = 80;
  const sockets = [];
  class TestSocket {
    constructor(url, options) {
      this.url = url; this.options = options; this.readyState = 0; this.bufferedAmount = 0;
      this.sent = []; this.listeners = new Map(); sockets.push(this);
    }
    addEventListener(name, handler) {
      if (!this.listeners.has(name)) this.listeners.set(name, []);
      this.listeners.get(name).push(handler);
    }
    emit(name, event = {}) { for (const handler of this.listeners.get(name) ?? []) handler(event); }
    send(data) { this.sent.push(data); }
    close(code = 1000, reason = '') { this.readyState = 3; this.emit('close', { code, reason }); }
    control() { return this.sent.filter(item => typeof item === 'string').map(item => JSON.parse(item)); }
  }
  const bridge = { ...f.bridge,
    meta: { entries: { receiver_browser_previews: true, receiver_browser_preview_stream: true } },
    config: { ...f.bridge.config, baseUrl: 'https://hub.example.test', token: 'synthetic-token' } };
  const open = await callBrowserPreviewTool(bridge, 'browser_open', openArgs, {
    idleIntervalMs: 60000, heartbeatMs: 60000, launchEngine: engine.launch,
    webSocketFactory: (url, options) => new TestSocket(url, options),
  });
  const socket = sockets[0];
  socket.readyState = 1;
  socket.emit('open', {});
  socket.emit('message', { data: JSON.stringify({ type: 'welcome', stream_id: 's', viewer_count: 1,
    settings: { revision: 1, fps: 5, height: 720, quality: 'auto' } }) });
  await delay(40);
  engine.viewportDelayMs = 80;
  const from = engine.calls.length;
  socket.emit('message', { data: JSON.stringify({ type: 'settings', revision: 2, fps: 5, height: 1080, quality: 'sharp' }) });
  await delay(15);
  const receipt = await callBrowserPreviewTool(bridge, 'browser_click', { preview_id: open.preview_id, x: 640, y: 360 },
    { launchEngine: engine.launch });
  assert.equal(receipt.width, 1920);
  assert.equal(receipt.height, 1080);
  const slice = engine.calls.slice(from);
  const viewport = slice.findIndex(call => call[0] === 'viewport' && call[1] === 1920);
  const mouse = slice.findIndex(call => call[0] === 'mouse');
  const shot = slice.findIndex(call => call[0] === 'screenshot' && call[2] === 1920);
  assert.ok(viewport >= 0 && mouse > viewport, 'the click waits for the committed 1080p viewport');
  assert.deepEqual(slice[mouse].slice(1, 3), [960, 540], 'coordinates use the committed viewport');
  assert.ok(shot > viewport, 'the confirmation frame is captured after the resize');
  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: open.preview_id }, { launchEngine: engine.launch });
});

test('HTTP fallback captures never straddle a viewport resize', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const sockets = [];
  class TestSocket {
    constructor(url, options) {
      this.url = url; this.options = options; this.readyState = 0; this.bufferedAmount = 0;
      this.sent = []; this.listeners = new Map(); sockets.push(this);
    }
    addEventListener(name, handler) {
      if (!this.listeners.has(name)) this.listeners.set(name, []);
      this.listeners.get(name).push(handler);
    }
    emit(name, event = {}) { for (const handler of this.listeners.get(name) ?? []) handler(event); }
    send(data) { this.sent.push(data); }
    close(code = 1000, reason = '') { this.readyState = 3; this.emit('close', { code, reason }); }
    control() { return this.sent.filter(item => typeof item === 'string').map(item => JSON.parse(item)); }
  }
  const bridge = { ...f.bridge,
    meta: { entries: { receiver_browser_previews: true, receiver_browser_preview_stream: true } },
    config: { ...f.bridge.config, baseUrl: 'https://hub.example.test', token: 'synthetic-token' } };
  const open = await callBrowserPreviewTool(bridge, 'browser_open', openArgs, {
    idleIntervalMs: 25, heartbeatMs: 25, launchEngine: engine.launch,
    webSocketFactory: (url, options) => new TestSocket(url, options),
  });
  const socket = sockets[0];
  socket.readyState = 1;
  socket.emit('open', {});
  socket.emit('message', { data: JSON.stringify({ type: 'welcome', stream_id: 's', viewer_count: 0,
    settings: { revision: 1, fps: 30, height: 720, quality: 'auto' } }) });
  await delay(80);
  engine.viewportDelayMs = 60;
  const from = engine.calls.length;
  socket.emit('message', { data: JSON.stringify({ type: 'settings', revision: 2, fps: 30, height: 1080, quality: 'auto' }) });
  await delay(200);
  const slice = engine.calls.slice(from);
  const viewport = slice.findIndex(call => call[0] === 'viewport' && call[1] === 1920);
  const shotsAfter = slice.slice(viewport + 1).filter(call => call[0] === 'screenshot');
  assert.ok(viewport >= 0, 'the resize happened');
  assert.ok(shotsAfter.length > 0, 'idle fallback keeps capturing after the resize');
  assert.ok(shotsAfter.every(call => call[2] === 1920), 'no idle screenshot is taken at the old geometry after resize');
  const last = f.hub.reports.at(-1).body;
  assert.equal(last.width, 1920);
  assert.equal(last.height, 1080);
  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: open.preview_id }, { launchEngine: engine.launch });
});

test('external sites open only through a trusted authorization set and keep the report sanitized', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const bridge = { ...f.bridge, meta: { entries: { receiver_browser_previews: true, receiver_browser_interactive: true } } };
  const callSite = (args, options = {}) => callBrowserPreviewTool(bridge, 'browser_open_site', args,
    { ...idleLong, launchEngine: engine.launch, resolver: PUBLIC_DNS,
      siteAuthorizations: async () => [{ origin: 'https://example.com',
      resource_origins: ['https://static.example.com'] }], ...options });

  await assert.rejects(callSite({ url: 'https://example.com/page?token=secret#frag', title: 'Synthetic site' },
    { siteAuthorizations: undefined }), { code: 'BROWSER_SITE_NOT_AUTHORIZED' });
  await assert.rejects(callSite({ url: 'https://evil.example/', title: 'Nope' }), { code: 'BROWSER_SITE_NOT_ALLOWED' });

  const receipt = await callSite({ url: 'https://example.com/page?token=secret#frag', title: 'Synthetic site' });
  assert.equal(receipt.reported, true);
  const { body } = f.hub.reports.find(report => report.body.action === 'open');
  assert.equal(body.entry, 'https://example.com/page');
  assert.equal(body.site_origin, 'https://example.com');
  assert.doesNotMatch(JSON.stringify(body), /token=secret/);

  const approved = makeRoute('https://static.example.com/app.js', { frame: engine.mainFrame });
  await engine.routes.http(approved);
  assert.equal(approved.continued, true);
  // Public subresources of an approved document load without per-host approval; private ones do not.
  const crossOriginCdn = makeRoute('https://cdn.example.net/app.js', { frame: engine.mainFrame });
  await engine.routes.http(crossOriginCdn);
  assert.equal(crossOriginCdn.continued, true);
  const privateResource = makeRoute('https://127.0.0.1/app.js', { frame: engine.mainFrame });
  await engine.routes.http(privateResource);
  assert.equal(privateResource.aborted, true);
  const redirect = makeRoute('https://evil.example/login', { navigation: true, frame: engine.mainFrame });
  await engine.routes.http(redirect);
  assert.equal(redirect.aborted, true);
  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: receipt.preview_id }, { launchEngine: engine.launch });
});

test('interactive preview resizes pointer coordinates and reports blocked navigation separately from popup closure', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const bridge = { ...f.bridge,
    meta: { entries: { receiver_browser_previews: true, receiver_browser_preview_stream: true, receiver_browser_interactive: true } },
    config: { ...f.bridge.config, baseUrl: 'https://hub.example.test', token: 'synthetic-token' } };
  let socket;
  class TestSocket {
    constructor() { this.readyState = 0; this.bufferedAmount = 0; this.sent = []; this.listeners = new Map(); socket = this; }
    addEventListener(name, handler) { this.listeners.set(name, handler); }
    emit(name, event) { this.listeners.get(name)?.(event); }
    send(data) { if (typeof data === 'string') this.sent.push(JSON.parse(data)); }
    close(code = 1000) { this.readyState = 3; this.emit('close', { code }); }
  }
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open_site', { url: 'https://example.com/start', title }, {
    ...idleLong, launchEngine: engine.launch, resolver: PUBLIC_DNS,
    siteAuthorizations: async () => [{ origin: 'https://example.com', resource_origins: [] }],
    webSocketFactory: () => new TestSocket(),
  });
  const send = message => socket.emit('message', { data: JSON.stringify(message) });
  const waitFor = async predicate => {
    for (let i = 0; i < 150; i++) { if (predicate()) return; await delay(20); }
    assert.fail('timed out waiting for browser stream event');
  };
  socket.readyState = 1;
  socket.emit('open', {});
  send({ type: 'welcome', stream_id: 'stream', viewer_count: 1, capabilities: ['layout-viewport-v1', 'navigation-notice-v1'],
    settings: { revision: 1, fps: 5, height: 720, quality: 'auto' } });
  await waitFor(() => socket.sent.some(m => m.type === 'applied' && m.revision === 1));
  send({ type: 'control', controller: 'user', revision: 1 });
  await waitFor(() => socket.sent.some(m => m.type === 'control_state' && m.applied === true));
  let seq = 0;
  const click = async (w, h, x, y) => {
    for (const event of ['mouse_down', 'mouse_up']) {
      send({ type: 'input', control_revision: 1, input_seq: ++seq, event, x, y, viewport_width: w, viewport_height: h, button: 'left' });
      await waitFor(() => socket.sent.some(m => m.type === 'input_ack' && m.input_seq === seq && m.accepted));
    }
    assert.deepEqual(engine.calls.filter(c => c[0] === 'mouse-move').slice(-2), [['mouse-move', x, y], ['mouse-move', x, y]]);
  };
  await click(1280, 720, 1000, 600);
  for (const [revision, height, width] of [[2, 1080, 1920], [3, 720, 1280]]) {
    send({ type: 'settings', revision, fps: 5, height, quality: 'auto' });
    await waitFor(() => socket.sent.some(m => m.type === 'applied' && m.revision === revision));
    await click(width, height, width - 100, height - 100);
  }
  const sameSite = makeRoute('https://example.com/other', { navigation: true, frame: engine.mainFrame });
  await engine.routes.http(sameSite);
  assert.equal(sameSite.continued, true);
  const rejectedResource = makeRoute('https://127.0.0.1/image.png', { frame: engine.mainFrame });
  await engine.routes.http(rejectedResource);
  assert.equal(rejectedResource.aborted, true);
  const rejectedNav = makeRoute('https://other.example/path', { navigation: true, frame: engine.mainFrame });
  await engine.routes.http(rejectedNav);
  assert.equal(rejectedNav.aborted, true);
  let popupClosed = false;
  engine.context.events.page({ async close() { popupClosed = true; } });
  assert.equal(popupClosed, true);
  await waitFor(() => socket.sent.filter(m => m.type === 'navigation_notice').length === 2);
  assert.deepEqual(socket.sent.filter(m => m.type === 'navigation_notice').map(m => m.reason), ['navigation_blocked', 'popup_blocked']);
  await click(1280, 720, 500, 400); // navigation block does not revoke human control
  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: receipt.preview_id }, { launchEngine: engine.launch });
});

test('actual isolated Chromium/Edge interactive pointer coordinates after viewport changes (explicit opt-in)', {
  skip: process.env.HARNESSHUB_BROWSER_SMOKE !== '1' ? 'Set HARNESSHUB_BROWSER_SMOKE=1 after restoring the isolated Playwright dependency.' : false,
  timeout: 60000,
}, async t => {
  const f = await fixture(t);
  const server = createServer((request, response) => {
    response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
    response.end(`<!doctype html><style>#target {position:absolute;left:72vw;top:70vh;width:100px;height:44px}</style>
      <button id="target">Synthetic target</button><script>
      window.pointer = null; window.clicks = 0;
      document.addEventListener('mousemove', e => window.pointer = [e.clientX, e.clientY]);
      document.getElementById('target').addEventListener('click', () => window.clicks++);
      </script>`);
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => { server.closeAllConnections(); server.close(); });
  const origin = `http://127.0.0.1:${server.address().port}`;
  const bridge = { ...f.bridge,
    meta: { entries: { receiver_browser_previews: true, receiver_browser_preview_stream: true, receiver_browser_interactive: true } },
    config: { ...f.bridge.config, baseUrl: 'https://hub.example.test', token: 'synthetic-token' } };
  let context, socket;
  const launchEngine = async options => {
    const browser = await launchBrowserPreviewEngine(options);
    return { async newContext(options) { context = await browser.newContext(options); return context; },
      newBrowserCDPSession: browser.newBrowserCDPSession.bind(browser),
      on: browser.on.bind(browser), close: browser.close.bind(browser) };
  };
  class TestSocket {
    constructor() { this.readyState = 0; this.bufferedAmount = 0; this.sent = []; this.listeners = new Map(); socket = this; }
    addEventListener(name, handler) { this.listeners.set(name, handler); }
    emit(name, event) { this.listeners.get(name)?.(event); }
    send(data) { if (typeof data === 'string') this.sent.push(JSON.parse(data)); }
    close(code = 1000) { this.readyState = 3; this.emit('close', { code }); }
  }
  const opened = await callBrowserPreviewTool(bridge, 'browser_open_site', { url: `${origin}/`, title }, {
    ...idleLong, launchEngine, allowLoopback: true, testOrigins: [origin],
    siteAuthorizations: async () => [{ origin, resource_origins: [] }],
    webSocketFactory: () => new TestSocket(),
  });
  const page = context.pages()[0];
  const send = message => socket.emit('message', { data: JSON.stringify(message) });
  const waitFor = async predicate => {
    for (let i = 0; i < 250; i++) { if (predicate()) return; await delay(20); }
    assert.fail('timed out waiting for interactive browser acknowledgement');
  };
  socket.readyState = 1;
  socket.emit('open', {});
  send({ type: 'welcome', stream_id: 'stream', viewer_count: 1, capabilities: ['layout-viewport-v1'],
    settings: { revision: 1, fps: 5, height: 720, quality: 'auto' } });
  await waitFor(() => socket.sent.some(m => m.type === 'applied' && m.revision === 1));
  send({ type: 'control', controller: 'user', revision: 1 });
  await waitFor(() => socket.sent.some(m => m.type === 'control_state' && m.applied));
  let seq = 0;
  for (const [revision, width, height] of [[1, 1280, 720], [2, 1920, 1080], [3, 1280, 720]]) {
    if (revision > 1) {
      send({ type: 'settings', revision, fps: 5, height, quality: 'auto' });
      await waitFor(() => socket.sent.some(m => m.type === 'applied' && m.revision === revision));
    }
    assert.deepEqual(page.viewportSize(), { width, height });
    const rect = await page.locator('#target').boundingBox();
    const x = Math.round(rect.x + rect.width / 2), y = Math.round(rect.y + rect.height / 2);
    for (const event of ['mouse_move', 'mouse_down', 'mouse_up']) {
      send({ type: 'input', control_revision: 1, input_seq: ++seq, event, x, y, viewport_width: width, viewport_height: height, button: 'left' });
      await waitFor(() => socket.sent.some(m => m.type === 'input_ack' && m.input_seq === seq && m.accepted));
    }
    assert.deepEqual(await page.evaluate(() => window.pointer), [x, y], `${height}p actual browser pointer position`);
    assert.equal(await page.evaluate(() => window.clicks), revision, `${height}p actual browser target click`);
  }
  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: opened.preview_id }, idleLong);
});

test('browser_observe never exposes form values and marks password/OTP fields', async t => {
  const f = await fixture(t);
  const nodes = [
    { tagName: 'INPUT', id: 'pw', disabled: false, innerText: '', value: 'S3cret!password', labels: [],
      attrs: { type: 'password', autocomplete: 'current-password', placeholder: '密码', 'data-hh-ref': 'e1' },
      getAttribute(name) { return this.attrs[name] ?? null; }, closest() { return null; },
      getBoundingClientRect() { return { x: 1, y: 2, width: 120, height: 30 }; } },
    { tagName: 'INPUT', id: 'otp', disabled: false, innerText: '', value: '123456', labels: [],
      attrs: { type: 'text', autocomplete: 'one-time-code', 'aria-label': '验证码', 'data-hh-ref': 'e2' },
      getAttribute(name) { return this.attrs[name] ?? null; }, closest() { return null; },
      getBoundingClientRect() { return { x: 1, y: 40, width: 120, height: 30 }; } },
    { tagName: 'BUTTON', id: 'go', disabled: false, innerText: '登录', labels: [],
      attrs: { 'data-hh-ref': 'e3' },
      getAttribute(name) { return this.attrs[name] ?? null; }, closest() { return null; },
      getBoundingClientRect() { return { x: 1, y: 80, width: 80, height: 30 }; } },
  ];
  const engine = fakeEngine();
  engine.page.evaluate = async fn => {
    const previous = { document: globalThis.document, CSS: globalThis.CSS };
    globalThis.document = { querySelectorAll: () => nodes, querySelector: () => null };
    globalThis.CSS = { escape: value => value };
    try { return await fn(); } finally { globalThis.document = previous.document; globalThis.CSS = previous.CSS; }
  };
  const receipt = await call(f, 'browser_open', openArgs, engine);
  const observed = await call(f, 'browser_observe', { preview_id: receipt.preview_id }, engine);
  const serialized = JSON.stringify(observed.elements);
  assert.doesNotMatch(serialized, /S3cret|123456/);
  assert.deepEqual(observed.elements.map(item => [item.tag, item.name, item.sensitive]), [
    ['input', '密码', true], ['input', '验证码', true], ['button', '登录', false],
  ]);
  await call(f, 'browser_close', { preview_id: receipt.preview_id }, engine);
});

test('a hostname that resolves to a private address is denied before it loads', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const bridge = { ...f.bridge, meta: { entries: { receiver_browser_previews: true, receiver_browser_interactive: true } } };
  const resolver = async host => {
    if (host === 'metadata.example') return [{ address: '169.254.169.254', family: 4 }];
    if (host === 'broken.example') throw new Error('synthetic resolver failure');
    return [{ address: '93.184.216.34', family: 4 }];
  };
  const options = { ...idleLong, launchEngine: engine.launch, resolver,
    siteAuthorizations: async () => [{ origin: 'https://rebind.example', resource_origins: [] }] };
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: 'https://rebind.example/page', title: 'Rebind' }, options);

  const metadata = makeRoute('https://metadata.example/app.js', { frame: engine.mainFrame });
  await engine.routes.http(metadata);
  assert.equal(metadata.aborted, true, 'a private DNS answer must abort the request');
  const broken = makeRoute('https://broken.example/app.js', { frame: engine.mainFrame });
  await engine.routes.http(broken);
  assert.equal(broken.aborted, true, 'resolution failure fails closed');
  const publicCdn = makeRoute('https://cdn.example.net/app.js', { frame: engine.mainFrame });
  await engine.routes.http(publicCdn);
  assert.equal(publicCdn.continued, true);
  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: receipt.preview_id }, { launchEngine: engine.launch });
});

test('reloading an external page refreshes the live tab instead of the local artifact', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const bridge = { ...f.bridge, meta: { entries: { receiver_browser_previews: true, receiver_browser_interactive: true } } };
  const options = { ...idleLong, launchEngine: engine.launch, resolver: PUBLIC_DNS,
    siteAuthorizations: async () => [{ origin: 'https://example.com', resource_origins: [] }] };
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: 'https://example.com/login', title: 'Synthetic site' }, options);
  const reloaded = await callBrowserPreviewTool(bridge, 'browser_reload', { preview_id: receipt.preview_id }, options);
  assert.equal(reloaded.reported, true);
  assert.ok(engine.calls.some(entry => entry[0] === 'reload'));
  const last = f.hub.reports.at(-1).body;
  assert.equal(last.entry, 'https://example.com/login');
  assert.equal(last.site_origin, 'https://example.com');
  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: receipt.preview_id }, options);
});

test('the default site provider pulls the bound authorization set from the Hub', async t => {
  const f = await fixture(t), engine = fakeEngine();
  let asked = null;
  const bridge = { ...f.bridge, meta: { entries: { receiver_browser_previews: true, receiver_browser_interactive: true } },
    hub: { ...f.hub, async browserSites(query) { asked = query; return [{ origin: 'https://example.com', resource_origins: [] }]; } } };
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: 'https://example.com/page', title: 'Bound site' }, { ...idleLong, launchEngine: engine.launch, resolver: PUBLIC_DNS });
  assert.equal(receipt.reported, true);
  assert.equal(asked.projectId, PROJECT);
  assert.equal(asked.membershipId, MEMBER);
  assert.equal(asked.branchId, BRANCH);
  assert.equal(asked.receiverInstanceId, RECEIVER);
  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: receipt.preview_id }, { launchEngine: engine.launch });
});

test('removing the current document origin while another site remains closes the tab', async t => {
  const f = await fixture(t), engine = fakeEngine();
  let revision = 1, sites = [{ origin: 'https://a.example', resource_origins: [] }];
  const bridge = { ...f.bridge, meta: { entries: { receiver_browser_previews: true, receiver_browser_interactive: true } },
    hub: { ...f.hub, async browserSites() { return { revision, sites }; } } };
  const options = { ...idleLong, launchEngine: engine.launch, resolver: PUBLIC_DNS };
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: 'https://a.example/start', title: 'Site A' }, options);
  revision = 2;
  sites = [{ origin: 'https://b.example', resource_origins: [] }];
  await delay(2100);
  const navigation = makeRoute('https://a.example/next', { navigation: true, frame: engine.mainFrame });
  await engine.routes.http(navigation);
  await delay(30);
  assert.equal(navigation.aborted, true);
  assert.ok(f.hub.reports.some(item => item.body.action === 'close'), 'a revoking refresh must close the tab');
  assert.equal(f.hub.reports.at(-1).body.entry, 'https://a.example/start');
  void receipt;
});

test('an idle external tab still closes when its document origin is revoked', async t => {
  const f = await fixture(t), engine = fakeEngine();
  let revision = 1, sites = [{ origin: 'https://a.example', resource_origins: [] }];
  const bridge = { ...f.bridge, meta: { entries: { receiver_browser_previews: true, receiver_browser_interactive: true } },
    hub: { ...f.hub, async browserSites() { return { revision, sites }; } } };
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: 'https://a.example/start', title: 'Idle revoke' }, { ...idleLong, launchEngine: engine.launch, resolver: PUBLIC_DNS });
  revision = 2;
  sites = [{ origin: 'https://b.example', resource_origins: [] }];
  await delay(2300);
  assert.ok(f.hub.reports.some(item => item.body.action === 'close'), 'idle tab must close on revocation');
  assert.equal(receipt.preview_id.length, 36);
});

test('external sites fail closed when browser lacks verifiable CDP navigation interception', async t => {
  const f = await fixture(t);
  const bridge = { ...f.bridge, meta: { entries: { receiver_browser_previews: true, receiver_browser_interactive: true } } };
  const baseOptions = { ...idleLong, resolver: PUBLIC_DNS,
    siteAuthorizations: async () => [{ origin: 'https://example.com', resource_origins: [] }] };

  const noCdp = fakeEngine({ withCdp: false });
  await assert.rejects(callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: 'https://example.com/start', title: 'No CDP' }, { ...baseOptions, launchEngine: noCdp.launch }),
    { code: 'BROWSER_PREVIEW_UNAVAILABLE' });
  assert.equal(noCdp.closed, true, 'browser must be disposed when navigation guard cannot initialize');

  const fetchFail = fakeEngine({ withCdp: true, failFetchEnable: true });
  await assert.rejects(callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: 'https://example.com/start', title: 'Fetch fail' }, { ...baseOptions, launchEngine: fetchFail.launch }),
    { code: 'BROWSER_PREVIEW_UNAVAILABLE' });
  assert.equal(fetchFail.closed, true, 'browser must be disposed when Fetch.enable fails');
  assert.equal(f.hub.reports.length, 0);
});

test('browser-level CDP Fetch enforces redirect hops, private subresource redirects, and positive frame ownership', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const bridge = { ...f.bridge,
    meta: { entries: { receiver_browser_previews: true, receiver_browser_preview_stream: true, receiver_browser_interactive: true } },
    config: { ...f.bridge.config, baseUrl: 'https://hub.example.test', token: 'synthetic-token' } };
  let socket;
  class TestSocket {
    constructor() { this.readyState = 0; this.bufferedAmount = 0; this.sent = []; this.listeners = new Map(); socket = this; }
    addEventListener(name, handler) { this.listeners.set(name, handler); }
    emit(name, event) { this.listeners.get(name)?.(event); }
    send(data) { if (typeof data === 'string') this.sent.push(JSON.parse(data)); }
    close(code = 1000) { this.readyState = 3; this.emit('close', { code }); }
  }
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: 'https://a.example/start', title: 'Redirect guard' }, {
      ...idleLong, launchEngine: engine.launch, resolver: PUBLIC_DNS,
      siteAuthorizations: async () => [{ origin: 'https://a.example' }, { origin: 'https://b.example' }],
      webSocketFactory: () => new TestSocket(),
    });
  socket.readyState = 1;
  socket.emit('open', {});
  socket.emit('message', { data: JSON.stringify({ type: 'welcome', stream_id: 's', viewer_count: 0,
    capabilities: ['navigation-notice-v1'], settings: { revision: 1, fps: 5, height: 720, quality: 'auto' } }) });
  await delay(30);

  const waitDecision = async requestId => {
    for (let i = 0; i < 50; i++) {
      const hit = engine.fetchDecisions.find(item => item.requestId === requestId);
      if (hit) return hit;
      await delay(10);
    }
    assert.fail(`timed out waiting for decision on ${requestId}`);
  };

  // Approved 302 redirect hop to second authorized origin succeeds.
  engine.browserCdp.emit('Fetch.requestPaused', {
    requestId: 'req-ok-b', frameId: 'frame-primary', resourceType: 'Document', redirectedRequestId: 'req-prev',
    request: { url: 'https://b.example/landing', headers: {} },
  });
  assert.equal((await waitDecision('req-ok-b')).action, 'continue');

  // Unapproved 302 redirect hop fails closed with Aborted and notifies desktop.
  engine.browserCdp.emit('Fetch.requestPaused', {
    requestId: 'req-denied-doc', frameId: 'frame-primary', resourceType: 'Document', redirectedRequestId: 'req-prev-2',
    request: { url: 'https://evil.example/landing', headers: {} },
  });
  assert.deepEqual(await waitDecision('req-denied-doc'), { requestId: 'req-denied-doc', action: 'fail', errorReason: 'Aborted' });

  // Subresource 302 redirect to IPv4-mapped loopback fails closed.
  engine.browserCdp.emit('Fetch.requestPaused', {
    requestId: 'req-denied-ipv6', frameId: 'frame-primary', resourceType: 'Image', redirectedRequestId: 'req-prev-3',
    request: { url: 'https://[::ffff:127.0.0.1]/pixel.png', headers: {} },
  });
  assert.deepEqual(await waitDecision('req-denied-ipv6'), { requestId: 'req-denied-ipv6', action: 'fail', errorReason: 'BlockedByClient' });

  // Popup target is immediately closed and its Fetch request (even to an approved origin!) is rejected.
  engine.browserCdp.emit('Target.targetCreated', { targetInfo: { targetId: 'target-popup', type: 'page', browserContextId: 'ctx-1' } });
  assert.ok(engine.closedTargets.includes('target-popup'));
  engine.browserCdp.emit('Fetch.requestPaused', {
    requestId: 'req-popup', frameId: 'target-popup', resourceType: 'Document',
    request: { url: 'https://a.example/popup-action', headers: {} },
  });
  assert.deepEqual(await waitDecision('req-popup'), { requestId: 'req-popup', action: 'fail', errorReason: 'Aborted' });

  // Orphan / unknown target request (e.g. SharedWorker without allowed frameId) fails closed.
  engine.browserCdp.emit('Fetch.requestPaused', {
    requestId: 'req-orphan', frameId: 'unknown-worker-frame', resourceType: 'XHR',
    request: { url: 'https://a.example/api', headers: {} },
  });
  assert.deepEqual(await waitDecision('req-orphan'), { requestId: 'req-orphan', action: 'fail', errorReason: 'BlockedByClient' });

  // Secondary context.on('page') callback for the same popup closes cleanly without duplicating popup_blocked.
  let secondaryClosed = false;
  engine.context.events.page({ async close() { secondaryClosed = true; } });
  assert.equal(secondaryClosed, true);

  // context.route also rejects requests belonging to a non-primary page or lacking verifiable frame ownership.
  const foreignRoute = makeRoute('https://a.example/other', { navigation: true, frame: { page: () => ({}), url: () => 'https://a.example/' } });
  await engine.routes.http(foreignRoute);
  assert.equal(foreignRoute.aborted, true);
  const unknownFrameRoute = makeRoute('https://a.example/other', { navigation: true });
  await engine.routes.http(unknownFrameRoute);
  assert.equal(unknownFrameRoute.aborted, true);

  const notices = socket.sent.filter(m => m.type === 'navigation_notice').map(m => m.reason);
  assert.deepEqual(notices, ['navigation_blocked', 'popup_blocked']);

  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: receipt.preview_id }, { launchEngine: engine.launch });
});

test('original PNG stream, browser_observe, browser_reload, and non-HTTP documents fail closed', async t => {
  const f = await fixture(t), engine = fakeEngine();
  const pngBytes = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00, 0x00]);
  const bridge = { ...f.bridge,
    meta: { entries: { receiver_browser_previews: true, receiver_browser_preview_stream: true, receiver_browser_interactive: true } },
    config: { ...f.bridge.config, baseUrl: 'https://hub.example.test', token: 'synthetic-token' } };
  let socket;
  class TestSocket {
    constructor() { this.readyState = 0; this.bufferedAmount = 0; this.sent = []; this.listeners = new Map(); socket = this; }
    addEventListener(name, handler) { this.listeners.set(name, handler); }
    emit(name, event) { this.listeners.get(name)?.(event); }
    send(data) { this.sent.push(data); }
    close(code = 1000) { this.readyState = 3; this.emit('close', { code }); }
  }
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: 'https://example.com/start', title: 'Original stream guard' }, {
      ...idleLong, launchEngine: engine.launch, resolver: PUBLIC_DNS,
      siteAuthorizations: async () => [{ origin: 'https://example.com' }],
      webSocketFactory: () => new TestSocket(),
    });
  socket.readyState = 1;
  socket.emit('open', {});
  socket.emit('message', { data: JSON.stringify({ type: 'welcome', stream_id: 's', viewer_count: 1,
    capabilities: ['quality-original-v1', 'navigation-notice-v1'],
    settings: { revision: 1, fps: 15, height: 720, quality: 'original' } }) });
  await delay(80);

  // Switch frame bytes to PNG and simulate unauthorized blob: document drift.
  engine.frameBytes = pngBytes;
  engine.page.currentUrl = 'blob:https://example.com/11111111-2222-3333-4444-555555555555';
  const shotsBefore = engine.calls.filter(c => c[0] === 'screenshot' && c[1]?.type === 'png').length;
  await delay(120);
  // captureStreamFrame must detect the unauthorized blob: URL and restore https://example.com/start instead of streaming PNG.
  assert.equal(engine.page.url(), 'https://example.com/start');
  assert.ok(engine.calls.some(c => c[0] === 'goto' && c[1] === 'https://example.com/start'));
  void shotsBefore;

  // Subresources must NOT fall back to stale initial authorization when current document is non-HTTP.
  engine.page.currentUrl = 'about:blank';
  const subresource = makeRoute('https://cdn.example.net/app.js', { frame: engine.mainFrame });
  await engine.routes.http(subresource);
  assert.equal(subresource.aborted, true, 'about:blank must not inherit stale preview.authorization');

  // browser_observe must refuse to evaluate DOM on an unauthorized document.
  const evalsBefore = engine.calls.filter(c => c[0] === 'evaluate').length;
  await assert.rejects(callBrowserPreviewTool(bridge, 'browser_observe', { preview_id: receipt.preview_id },
    { launchEngine: engine.launch }), { code: 'BROWSER_PREVIEW_NAVIGATION_BLOCKED' });
  assert.equal(engine.calls.filter(c => c[0] === 'evaluate').length, evalsBefore, 'DOM must not be evaluated before checkDocument');

  // Unauthorized child frame also fails allowedDocument.
  engine.childFrames.push({ url: () => 'https://unapproved.example/frame', page: () => engine.page });
  await assert.rejects(callBrowserPreviewTool(bridge, 'browser_snapshot', { preview_id: receipt.preview_id },
    { launchEngine: engine.launch }), { code: 'BROWSER_PREVIEW_NAVIGATION_BLOCKED' });
  engine.childFrames.length = 0;

  await callBrowserPreviewTool(bridge, 'browser_close', { preview_id: receipt.preview_id }, { launchEngine: engine.launch });
});

test('authorization loss, transient verification failure, and Site A -> B recovery all fail closed', async t => {
  const f = await fixture(t), engine = fakeEngine();
  let revision = 1;
  let sites = [{ origin: 'https://a.example' }, { origin: 'https://b.example' }];
  let sourceError = null;
  let fetchCount = 0;
  const bridge = { ...f.bridge,
    meta: { entries: { receiver_browser_previews: true, receiver_browser_interactive: true } },
    hub: { ...f.hub, async browserSites() {
      fetchCount += 1;
      await delay(15);
      if (sourceError) throw sourceError;
      return { revision, sites };
    } } };
  const receipt = await callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: 'https://a.example/start', title: 'Auth fail closed' },
    { ...idleLong, launchEngine: engine.launch, resolver: PUBLIC_DNS });

  // Approved switch from Site A -> Site B updates lastApprovedUrl.
  await engine.page.goto('https://b.example/work');
  assert.equal(engine.page.url(), 'https://b.example/work');

  // Transient siteSource failure must deny new document navigation instead of failing open.
  sourceError = new Error('synthetic transient hub outage');
  const blockedOnError = makeRoute('https://b.example/next', { navigation: true, frame: engine.mainFrame });
  await engine.routes.http(blockedOnError);
  assert.equal(blockedOnError.aborted, true, 'unverifiable document navigation must fail closed');
  assert.equal(engine.closed, false, 'transient outage does not permanently destroy still-valid open tab');
  sourceError = null;

  // Revoking Site A while on Site B keeps Site B open, and recovery restores Site B (never revoked Site A).
  revision = 2;
  sites = [{ origin: 'https://b.example' }];
  engine.page.currentUrl = 'https://evil.example/drifted';
  await assert.rejects(callBrowserPreviewTool(bridge, 'browser_snapshot', { preview_id: receipt.preview_id },
    { launchEngine: engine.launch }), { code: 'BROWSER_PREVIEW_NAVIGATION_BLOCKED' });
  assert.equal(engine.page.url(), 'https://b.example/work', 'recovery must return to still-approved Site B, not revoked Site A');

  // HTTP 401/403 from siteSource immediately revokes and closes the tab on reload or navigation.
  sourceError = Object.assign(new Error('token revoked'), { status: 401 });
  const reloadsBefore = engine.calls.filter(c => c[0] === 'reload').length;
  await assert.rejects(callBrowserPreviewTool(bridge, 'browser_reload', { preview_id: receipt.preview_id },
    { launchEngine: engine.launch }), { code: 'BROWSER_PREVIEW_NAVIGATION_BLOCKED' });
  assert.equal(engine.calls.filter(c => c[0] === 'reload').length, reloadsBefore, 'browser_reload must not reload after auth loss');
  await delay(30);
  assert.equal(engine.closed, true, '401 from siteSource must close the preview');
  assert.ok(fetchCount >= 3);
});

test('actual isolated Chromium enforces site authorization across allowed/disallowed navigations, 302 redirects, iframes, popups, blob and revocation (explicit opt-in)', {
  skip: process.env.HARNESSHUB_BROWSER_SMOKE !== '1' ? 'Set HARNESSHUB_BROWSER_SMOKE=1 after restoring the isolated Playwright dependency.' : false,
  timeout: 60000,
}, async t => {
  const f = await fixture(t);
  const hits = { siteA: [], siteB: [], siteC: [] };
  const startServer = (bucket, handler) => new Promise(resolve => {
    const server = http.createServer((req, res) => { hits[bucket].push(req.url); handler(req, res); });
    server.listen(0, '127.0.0.1', () => resolve({ server, origin: `http://127.0.0.1:${server.address().port}` }));
  });
  const siteC = await startServer('siteC', (_req, res) => {
    res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
    res.end('<h1>DISALLOWED SITE C</h1>');
  });
  const siteB = await startServer('siteB', (req, res) => {
    if (req.url === '/redir-c') { res.writeHead(302, { location: `${siteC.origin}/from-b` }); res.end(); return; }
    res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
    res.end(`<h1>APPROVED SITE B</h1><a id="to-c" href="${siteC.origin}/direct">c</a><a id="to-c-redir" href="/redir-c">rc</a>`);
  });
  const siteA = await startServer('siteA', (req, res) => {
    if (req.url === '/redir-b') { res.writeHead(302, { location: `${siteB.origin}/landing` }); res.end(); return; }
    if (req.url === '/redir-c') { res.writeHead(302, { location: `${siteC.origin}/doc` }); res.end(); return; }
    if (req.url === '/redir-img-c') { res.writeHead(302, { location: `${siteC.origin}/img.png` }); res.end(); return; }
    if (req.url === '/popup-approved') { res.writeHead(200, { 'content-type': 'text/html' }); res.end('POPUP'); return; }
    if (req.url === '/page2') { res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' }); res.end('<h1>APPROVED PAGE 2</h1><a id="go-b" href="/redir-b">b</a>'); return; }
    res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
    res.end(`<!doctype html><h1>APPROVED SITE A</h1>
      <a id="next" href="/page2">next</a>
      <a id="bad-redir" href="/redir-c">bad-redir</a>
      <a id="pop-ok" href="/popup-approved" target="_blank">pop-ok</a>
      <a id="pop-bad" href="${siteC.origin}/pop" target="_blank">pop-bad</a>
      <img src="/redir-img-c" alt="">
      <iframe src="/redir-c"></iframe>`);
  });
  t.after(() => { siteA.server.close(); siteB.server.close(); siteC.server.close(); });

  let revision = 1;
  let sites = [{ origin: siteA.origin, resource_origins: [] }, { origin: siteB.origin, resource_origins: [] }];
  const bridge = { ...f.bridge,
    meta: { entries: { receiver_browser_previews: true, receiver_browser_interactive: true } },
    hub: { ...f.hub, async browserSites() { return { revision, sites }; } } };
  let actualContext;
  const cdpAudit = { fetchEnabled: false, targetDiscoverEnabled: false, failedRequests: [], closedTargets: [] };
  const launchEngine = async options => {
    const browser = await launchBrowserPreviewEngine(options);
    return {
      async newContext(ctxOptions) { actualContext = await browser.newContext(ctxOptions); return actualContext; },
      async newBrowserCDPSession() {
        const session = await browser.newBrowserCDPSession();
        const pausedUrls = new Map();
        session.on('Fetch.requestPaused', evt => {
          if (evt?.requestId && evt?.request?.url) pausedUrls.set(evt.requestId, evt.request.url);
        });
        const rawSend = session.send.bind(session);
        session.send = async (method, params) => {
          if (method === 'Fetch.enable') cdpAudit.fetchEnabled = true;
          if (method === 'Target.setDiscoverTargets') cdpAudit.targetDiscoverEnabled = true;
          if (method === 'Target.closeTarget' && params?.targetId) cdpAudit.closedTargets.push(params.targetId);
          if (method === 'Fetch.failRequest' && params?.requestId) {
            cdpAudit.failedRequests.push({ url: pausedUrls.get(params.requestId) ?? null, errorReason: params.errorReason });
          }
          return await rawSend(method, params);
        };
        return session;
      },
      on: browser.on.bind(browser),
      close: browser.close.bind(browser),
    };
  };
  const siteOpts = { ...idleLong, launchEngine, allowLoopback: true, testOrigins: [siteA.origin, siteB.origin] };
  const opened = await callBrowserPreviewTool(bridge, 'browser_open_site',
    { url: `${siteA.origin}/`, title: 'Real Chromium Guard' }, siteOpts);
  const firstFrame = Buffer.from(f.hub.reports[0].body.frame_base64, 'base64');
  assert.ok(firstFrame.length > 1000 && firstFrame[0] === 0xff && firstFrame[1] === 0xd8, 'real Chromium must render a real JPEG frame');
  assert.equal(cdpAudit.fetchEnabled, true, 'real browser-level CDP Fetch.enable must be active');
  assert.equal(cdpAudit.targetDiscoverEnabled, true, 'real browser-level Target.setDiscoverTargets must be active');
  const page = actualContext.pages()[0];
  await delay(200);

  // 1. Disallowed 302 redirect (main frame) is blocked; page stays on Site A and Site C gets 0 requests.
  await callBrowserPreviewTool(bridge, 'browser_click', { preview_id: opened.preview_id, selector: '#bad-redir' }, siteOpts);
  assert.equal(page.url(), `${siteA.origin}/`);
  assert.ok(hits.siteA.includes('/redir-c'), 'real Chromium must actually hit Site A /redir-c to exercise 302 redirect guard');
  assert.ok(hits.siteA.includes('/redir-img-c'), 'real Chromium must actually hit Site A /redir-img-c to exercise subresource 302 guard');
  assert.ok(cdpAudit.failedRequests.some(item => item.url === `${siteC.origin}/doc` && item.errorReason === 'Aborted'),
    'browser CDP Fetch must explicitly abort the 302 document redirect to Site C');
  assert.ok(cdpAudit.failedRequests.some(item => item.url === `${siteC.origin}/img.png` && item.errorReason === 'BlockedByClient'),
    'browser CDP Fetch must explicitly block the 302 image redirect to Site C');
  assert.equal(hits.siteC.length, 0, 'disallowed 302 doc/img/iframe redirects must never reach Site C');

  // 2. Popups to both approved and disallowed targets are closed with zero requests reaching targets.
  await callBrowserPreviewTool(bridge, 'browser_click', { preview_id: opened.preview_id, selector: '#pop-ok' }, siteOpts);
  await callBrowserPreviewTool(bridge, 'browser_click', { preview_id: opened.preview_id, selector: '#pop-bad' }, siteOpts);
  await delay(150);
  assert.equal(actualContext.pages().length, 1);
  assert.ok(cdpAudit.closedTargets.length >= 2, 'real Target.closeTarget must close both popup targets');
  assert.ok(!hits.siteA.includes('/popup-approved'), 'popup targeting an approved site must not execute a request');
  assert.equal(hits.siteC.length, 0);

  // 3. Non-HTTP blob: navigation is detected and automatically restored to the last approved URL.
  let sawBlob = false;
  page.on('framenavigated', frame => {
    if (frame === page.mainFrame() && frame.url().startsWith('blob:')) sawBlob = true;
  });
  await page.evaluate(() => {
    const blob = new Blob(['<h1>BLOB</h1>'], { type: 'text/html' });
    location.href = URL.createObjectURL(blob);
  });
  for (let i = 0; i < 60 && (!sawBlob || page.url() !== `${siteA.origin}/`); i++) await delay(50);
  assert.equal(sawBlob, true, 'test setup must actually enter blob: navigation');
  await page.locator('#next').waitFor({ state: 'visible', timeout: 5000 });
  assert.equal(page.url(), `${siteA.origin}/`, 'blob: main-frame navigation must be recovered to approved site');

  // 4. Allowed same-site navigation and allowed 302 redirect to Site B both succeed.
  await callBrowserPreviewTool(bridge, 'browser_click', { preview_id: opened.preview_id, selector: '#next' }, siteOpts);
  await page.waitForURL(`${siteA.origin}/page2`, { timeout: 5000 });
  assert.equal(page.url(), `${siteA.origin}/page2`);
  await callBrowserPreviewTool(bridge, 'browser_click', { preview_id: opened.preview_id, selector: '#go-b' }, siteOpts);
  await page.waitForURL(`${siteB.origin}/landing`, { timeout: 5000 });
  assert.equal(page.url(), `${siteB.origin}/landing`);
  assert.ok(hits.siteA.includes('/redir-b') && hits.siteB.includes('/landing'));

  // 5. Direct link & 302 redirect from Site B -> disallowed Site C are blocked; page stays on Site B.
  await callBrowserPreviewTool(bridge, 'browser_click', { preview_id: opened.preview_id, selector: '#to-c' }, siteOpts);
  await callBrowserPreviewTool(bridge, 'browser_click', { preview_id: opened.preview_id, selector: '#to-c-redir' }, siteOpts);
  assert.equal(page.url(), `${siteB.origin}/landing`);
  assert.ok(hits.siteB.includes('/redir-c'), 'real Chromium must hit Site B /redir-c before CDP aborts the 302 hop');
  assert.ok(cdpAudit.failedRequests.some(item => item.url === `${siteC.origin}/from-b` && item.errorReason === 'Aborted'));
  assert.equal(hits.siteC.length, 0, 'Site C must receive zero requests across all navigation vectors');

  const observed = await callBrowserPreviewTool(bridge, 'browser_observe', { preview_id: opened.preview_id }, siteOpts);
  assert.ok(observed.blocked_requests >= 5, `expected >= 5 recorded blocked navigations/requests, got ${observed.blocked_requests}`);

  // 6. Revoking Site A blocks history.back() (BFCache disabled + Fetch rejects revoked Site A).
  const siteAHitsBeforeBack = hits.siteA.length;
  revision = 2;
  sites = [{ origin: siteB.origin, resource_origins: [] }];
  await page.evaluate(() => { history.back(); });
  await delay(250);
  assert.equal(page.url(), `${siteB.origin}/landing`, 'history.back() must not resurrect revoked Site A');
  assert.equal(hits.siteA.length, siteAHitsBeforeBack, 'revoked Site A must receive zero new requests on history.back()');

  // 7. Revoking Site B closes the live preview cleanly.
  revision = 3;
  sites = [];
  await delay(2300);
  assert.ok(f.hub.reports.some(item => item.body.action === 'close'));
});
