import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { once } from 'node:events';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import test from 'node:test';
import { BROWSER_PREVIEW_TOOLS, CONTROLLED_SITE_TABS_AVAILABLE, callBrowserPreviewTool, closeBrowserPreviews, launchBrowserPreviewEngine } from '../browser-preview.mjs';
import { decodeFrameHeader } from '../browser-frame-stream.mjs';

const PROJECT = '11111111-1111-4111-8111-111111111111';
const MEMBER = '22222222-2222-4222-8222-222222222222';
const RECEIVER = '33333333-3333-4333-8333-333333333333';
const REQUEST = '44444444-4444-4444-8444-444444444444';
const BRANCH = '55555555-5555-4555-8555-555555555555';
const USAGE = '66666666-6666-4666-8666-666666666666';

const smoke = { skip: process.env.HARNESSHUB_BROWSER_SMOKE !== '1'
  ? 'Set HARNESSHUB_BROWSER_SMOKE=1 for isolated Chromium multi-tab candidate smoke.' : false, timeout: 120000 };
const guardedTabsSmoke = { ...smoke, skip: smoke.skip || (!CONTROLLED_SITE_TABS_AVAILABLE
  ? 'The controlled link candidate is unavailable.' : false) };

async function listen(t, handler) {
  const server = createServer(handler);
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => new Promise(resolve => { server.close(resolve); server.closeAllConnections(); }));
  return `http://127.0.0.1:${server.address().port}`;
}

const html = (res, body) => { res.setHeader('content-type', 'text/html; charset=utf-8'); res.end(body); };
const wait = async predicate => {
  for (let i = 0; i < 250; i++) { const value = predicate(); if (value) return value; await delay(20); }
  assert.fail('Timed out waiting for real browser tab state');
};

async function fixture(t, { enableSiteTabs, failGuardOnLaunch = 0 } = {}) {
  const scratch = path.resolve(process.env.HARNESSHUB_TEST_SCRATCH ?? os.tmpdir());
  const workspace = await mkdtemp(path.join(scratch, 'hh-browser-tabs-'));
  t.after(async () => {
    await closeBrowserPreviews();
    assert.match(path.relative(scratch, workspace), /^hh-browser-tabs-[^\\/]+$/);
    await rm(workspace, { recursive: true, force: true });
  });
  let deniedRequests = 0, authorizationUnavailable = false, launches = 0, sites;
  const contexts = [], browsers = [];
  const denied = await listen(t, (_req, res) => { deniedRequests++; html(res, '<h1>Not approved</h1>'); });
  const second = await listen(t, (_req, res) => html(res, '<title>Second site</title><h1>Second site</h1><input id="field">'));
  const root = await listen(t, (req, res) => {
    if (req.url === '/login') return html(res, '<title>First tab</title><h1 id="label">Before</h1><button id="change" onclick="label.textContent=\'After\'">Change</button><form><input id="user"><input id="pw" type="password"></form>');
    return html(res, `<title>Root tab</title><h1>Root</h1><a id="blank" target="_blank" href="/login">First</a>
      <a id="second" target="_blank" href="${second}/second">Second</a>
      <button id="window" onclick="window.open('${second}/second')">Dynamic popup</button>
      <a id="denied" target="_blank" href="${denied}/landing">Denied</a><input id="field">`);
  });
  sites = [{ origin: root }, { origin: second }];
  const reports = [], sockets = [];
  const bridge = { meta: { entries: { receiver_browser_previews: true, receiver_browser_preview_stream: true, receiver_browser_interactive: true } },
    config: { projectId: PROJECT, membershipId: MEMBER, workspace, baseUrl: 'https://hub.example.invalid', token: 'synthetic',
      localContext: { projectId: PROJECT, membershipId: MEMBER, generation: 1, receiverInstanceId: RECEIVER, requestId: REQUEST, branchId: BRANCH } },
    hub: { async post(_url, body) { reports.push(body); return { accepted: true }; } } };
  class Socket {
    constructor() { this.sent = []; this.frames = []; this.readyState = 0; this.bufferedAmount = 0; this.listeners = new Map(); sockets.push(this); }
    addEventListener(name, handler) { this.listeners.set(name, handler); }
    emit(name, event) { this.listeners.get(name)?.(event); }
    send(data) { if (typeof data === 'string') this.sent.push(JSON.parse(data)); else this.frames.push(decodeFrameHeader(data)); }
    receive(message) { this.emit('message', { data: JSON.stringify(message) }); }
    connect(withTabs) {
      this.readyState = 1; this.emit('open', {});
      this.receive({ type: 'welcome', viewer_count: 1, capabilities: ['control-v1', 'navigation-notice-v1', ...(withTabs ? ['tabs-v1'] : [])],
        settings: { revision: 1, fps: 5, height: 720, quality: 'auto' } });
    }
    close(code = 1000) { this.readyState = 3; this.emit('close', { code }); }
  }
  const options = { ...(enableSiteTabs == null ? {} : { enableSiteTabs }), allowLoopback: true, testOrigins: [root, second],
    idleIntervalMs: 60000, siteAuthorizations: async () => {
      if (authorizationUnavailable) throw new Error('synthetic authorization unavailable');
      return sites;
    },
    webSocketFactory: () => new Socket(), launchEngine: async arg => {
      const browser = await launchBrowserPreviewEngine(arg);
      browsers.push(browser);
      const launch = ++launches;
      return { async newContext(opts) { const context = await browser.newContext(opts); contexts.push(context); return context; },
        ...(launch !== failGuardOnLaunch ? { newBrowserCDPSession: browser.newBrowserCDPSession.bind(browser) } : {}),
        on: browser.on.bind(browser), close: browser.close.bind(browser) };
    } };
  const call = (name, args) => callBrowserPreviewTool(bridge, name, args, options);
  const opened = await call('browser_open_site', { url: `${root}/start`, title: 'Synthetic tabs' });
  return { opened, options, call, reports, sockets, root, second, denied, contexts, browsers,
    get deniedRequests() { return deniedRequests; }, get pages() { return contexts.flatMap(context => context.pages()); },
    get context() { return contexts[0]; }, setSites(value) { sites = value; }, setAuthorizationUnavailable(value) { authorizationUnavailable = value; } };
}

test('controlled tab tool has bounded operations and no arbitrary URL input', () => {
  const tab = BROWSER_PREVIEW_TOOLS.find(tool => tool.name === 'browser_tab');
  assert.deepEqual(tab.inputSchema.properties.action.enum, ['list', 'select', 'close']);
  assert.ok(!tab.inputSchema.properties.url);
  assert.ok(BROWSER_PREVIEW_TOOLS.find(tool => tool.name === 'browser_click').inputSchema.properties.epoch);
});

test('actual Chromium independently guarded normal-link tabs, page identity and lifecycle', guardedTabsSmoke, async t => {
  // Exercise the actual registered candidate default, not a special testing override.
  const f = await fixture(t), socket = f.sockets[0], preview_id = f.opened.preview_id;
  assert.equal(socket.sent.length, 0);
  socket.connect(true);
  assert.ok(socket.sent[0].capabilities.includes('tabs-v1'));
  const tabs = () => socket.sent.filter(message => message.type === 'tabs_state').at(-1);
  const first = await wait(() => tabs());
  assert.equal(first.tabs.length, 1);
  const rootTab = first.active_tab_id;
  const rootPage = f.context.pages()[0];
  await f.context.addCookies([{ name: 'synthetic-tab-isolation', value: 'root-only', url: f.root }]);
  const ref = state => ({ preview_id, tab_id: state.active_tab_id, epoch: state.epoch });
  await f.call('browser_click', { ...ref(first), selector: '#blank' });
  const popup = await wait(() => tabs()?.tabs.length === 2 && tabs().active_tab_id !== rootTab && tabs());
  assert.equal(f.pages.length, 2);
  assert.equal(f.contexts.length, 2);
  assert.notEqual(f.contexts[0], f.contexts[1]);
  assert.notEqual(f.browsers[0], f.browsers[1]);
  const firstPage = f.pages.find(page => page !== rootPage);
  assert.equal(new URL(firstPage.url()).pathname, '/login');
  assert.equal((await f.contexts[1].cookies(f.root)).some(cookie => cookie.name === 'synthetic-tab-isolation'), false);
  await assert.rejects(f.call('browser_click', { ...ref(first), selector: '#change' }), { code: 'BROWSER_TAB_REJECTED' });
  assert.equal(await firstPage.locator('#label').textContent(), 'Before');
  const observed = await f.call('browser_observe', { preview_id });
  assert.equal(observed.active_tab_id, popup.active_tab_id);
  assert.equal(f.reports.at(-1).tab_epoch, observed.epoch);
  await f.call('browser_click', { ...ref(observed), selector: '#change' });
  assert.equal(await firstPage.locator('#label').textContent(), 'After');

  // Prepare a credential while the first tab is still active; a later tab switch must reject it.
  const expiry = new Date(Date.now() + 60000).toISOString();
  socket.receive({ type: 'browser_login_prepare', usage_id: USAGE, site_origin: f.root, control_revision: 0, expires_at: expiry });
  const prepare = await wait(() => socket.sent.find(message => message.type === 'browser_login_prepared' && message.usage_id === USAGE));
  assert.equal(prepare.ready, true);
  const selectRoot = await f.call('browser_tab', { preview_id, action: 'select', tab_id: rootTab, epoch: tabs().epoch });
  assert.equal(selectRoot.active_tab_id, rootTab);
  socket.receive({ type: 'login_request', usage_id: USAGE, site_origin: f.root, expires_at: expiry,
    page_generation_expected: prepare.page_generation, control_revision_expected: prepare.control_revision,
    document_origin_expected: f.root, form_origin_expected: f.root, username: 'synthetic', secret: 'synthetic-test-value' });
  const result = await wait(() => socket.sent.find(message => message.type === 'login_result' && message.usage_id === USAGE));
  assert.equal(result.status, 'rejected');
  assert.equal(await firstPage.locator('#pw').inputValue(), '');

  const reloaded = await f.call('browser_reload', ref(selectRoot));
  assert.equal(reloaded.active_tab_id, rootTab);
  assert.ok(reloaded.epoch > selectRoot.epoch);
  assert.equal(await firstPage.locator('#label').textContent(), 'After');
  const secondLink = await rootPage.locator('#second').boundingBox();
  await f.call('browser_click', { ...ref(reloaded), x: Math.round(secondLink.x + secondLink.width / 2),
    y: Math.round(secondLink.y + secondLink.height / 2) });
  const third = await wait(() => tabs()?.tabs.length === 3 && tabs().site_origin === f.second && tabs());
  await wait(() => socket.frames.some(frame => frame.epoch === third.epoch));

  // Explicit user control; switching changes epoch and stale input never reaches a new page.
  socket.receive({ type: 'control', controller: 'user', revision: 1 });
  await wait(() => socket.sent.some(message => message.type === 'control_state' && message.revision === 1 && message.applied));
  socket.receive({ type: 'tab_action', action: 'select', tab_id: rootTab, epoch: third.epoch, control_revision: 1 });
  const ack = await wait(() => socket.sent.find(message => message.type === 'tab_action_ack' && message.epoch === third.epoch));
  assert.equal(ack.accepted, true);
  const afterSelect = tabs();
  assert.equal(afterSelect.active_tab_id, rootTab);
  assert.ok(afterSelect.epoch > third.epoch);
  socket.receive({ type: 'input', event: 'text_input', text: 'stale', input_seq: 1, control_revision: 1,
    tab_id: third.active_tab_id, epoch: third.epoch });
  assert.equal((await wait(() => socket.sent.find(message => message.type === 'input_ack' && message.input_seq === 1))).accepted, false);
  await assert.rejects(f.call('browser_tab', { preview_id, action: 'select', tab_id: third.active_tab_id, epoch: afterSelect.epoch }),
    { code: 'BROWSER_PREVIEW_CONTROL_PAUSED' });
  socket.receive({ type: 'control', controller: 'user', revision: 2 });
  await wait(() => socket.sent.some(message => message.type === 'control_state' && message.revision === 2 && message.applied));
  await rootPage.locator('#field').focus(); // synthetic observation fixture only, no desktop input shortcut
  socket.receive({ type: 'input', event: 'text_input', text: 'fresh', input_seq: 1, control_revision: 2,
    tab_id: rootTab, epoch: afterSelect.epoch });
  assert.equal((await wait(() => socket.sent.find(message => message.type === 'input_ack' && message.input_seq === 1 && message.control_revision === 2))).accepted, true);
  assert.equal(await rootPage.locator('#field').inputValue(), 'fresh');
  socket.receive({ type: 'control', controller: 'agent', revision: 3 });
  await wait(() => socket.sent.some(message => message.type === 'control_state' && message.revision === 3 && message.applied));

  await assert.rejects(f.call('browser_click', { ...ref(tabs()), selector: '#denied' }),
    error => error.code === 'BROWSER_TAB_REJECTED' && error.details.reason === 'site_not_allowed');
  await wait(() => socket.sent.some(message => message.type === 'navigation_notice' && message.reason === 'popup_blocked'));
  await delay(300);
  assert.equal(f.deniedRequests, 0, 'unapproved direct popup must not reach its synthetic endpoint');
  assert.equal(tabs().tabs.length, 3);
  assert.equal(tabs().active_tab_id, rootTab);
  const noticeCount = socket.sent.filter(message => message.type === 'navigation_notice' && message.reason === 'popup_blocked').length;
  await f.call('browser_click', { ...ref(tabs()), selector: '#window' }).catch(error => {
    assert.ok(['BROWSER_TAB_REJECTED', 'BROWSER_PREVIEW_ACTION_FAILED', 'BROWSER_PREVIEW_NAVIGATION_BLOCKED'].includes(error.code));
  });
  await wait(() => socket.sent.filter(message => message.type === 'navigation_notice' && message.reason === 'popup_blocked').length > noticeCount);
  await wait(() => f.pages.length === 3);
  assert.equal(tabs().tabs.length, 3, 'dynamic popup was not adopted as a tab');
  const closedActive = await f.call('browser_tab', { preview_id, action: 'close', tab_id: rootTab, epoch: tabs().epoch });
  assert.equal(closedActive.tabs.length, 2);
  assert.notEqual(closedActive.active_tab_id, rootTab);
  assert.equal(f.pages.length, 2);
  assert.equal(f.browsers[0].isConnected(), false);
  const closedOther = await f.call('browser_tab', { preview_id, action: 'close', tab_id: closedActive.tabs.find(tab => tab.tab_id !== closedActive.active_tab_id).tab_id, epoch: closedActive.epoch });
  assert.equal(closedOther.tabs.length, 1);
  await assert.rejects(f.call('browser_tab', { preview_id, action: 'close', tab_id: closedOther.active_tab_id, epoch: closedOther.epoch }), { code: 'BROWSER_TAB_REJECTED' });
  await f.call('browser_close', { preview_id });
  assert.equal(f.pages.length, 0);
  assert.ok(f.browsers.every(browser => !browser.isConnected()));
  assert.equal(f.reports.at(-1).state, 'closed');
});

test('actual isolated Chromium keeps the explicit off path single-page', smoke, async t => {
  const f = await fixture(t, { enableSiteTabs: false }), socket = f.sockets[0], preview_id = f.opened.preview_id;
  socket.connect(true);
  assert.ok(!socket.sent[0].capabilities.includes('tabs-v1'));
  const rootPage = f.context.pages()[0];
  await wait(() => socket.sent.some(message => message.type === 'applied'));
  for (const selector of ['#blank', '#window', '#denied']) {
    const prior = socket.sent.filter(message => message.type === 'navigation_notice' && message.reason === 'popup_blocked').length;
    // Chromium may report the click as interrupted when the guard closes its new target.
    // Accept that truthful failure only alongside an actual popup notice and unchanged page.
    await f.call('browser_click', { preview_id, selector }).catch(error => {
      assert.ok(['BROWSER_PREVIEW_ACTION_FAILED', 'BROWSER_PREVIEW_NAVIGATION_BLOCKED'].includes(error.code));
    });
    await wait(() => socket.sent.filter(message => message.type === 'navigation_notice' && message.reason === 'popup_blocked').length > prior);
    await wait(() => f.context.pages().length === 1);
    assert.equal(f.context.pages()[0], rootPage);
    assert.ok(!socket.sent.some(message => message.type === 'tabs_state'));
  }
  assert.equal(f.deniedRequests, 0);
  await assert.rejects(f.call('browser_tab', { preview_id, action: 'list' }), { code: 'BROWSER_TAB_REJECTED' });
  await f.call('browser_fill', { preview_id, selector: '#field', value: 'synthetic' });
  assert.equal(await rootPage.locator('#field').inputValue(), 'synthetic');
  await f.call('browser_reload', { preview_id });
  assert.equal(f.context.pages()[0], rootPage);
  assert.equal(new URL(rootPage.url()).origin, f.root);
  await f.call('browser_close', { preview_id });
  assert.equal(f.context.pages().length, 0);
  assert.equal(f.reports.at(-1).state, 'closed');
});

test('controlled link fails closed on fresh authorization or new renderer guard failure', guardedTabsSmoke, async t => {
  const f = await fixture(t, { enableSiteTabs: true, failGuardOnLaunch: 2 }), socket = f.sockets[0], preview_id = f.opened.preview_id;
  socket.connect(true);
  const tabs = () => socket.sent.filter(message => message.type === 'tabs_state').at(-1);
  const before = await wait(() => tabs());
  const args = { preview_id, tab_id: before.active_tab_id, epoch: before.epoch, selector: '#blank' };
  f.setAuthorizationUnavailable(true);
  await assert.rejects(f.call('browser_click', args), { code: 'BROWSER_TAB_REJECTED' });
  assert.equal(f.browsers.length, 1);
  assert.equal(tabs().active_tab_id, before.active_tab_id);
  f.setAuthorizationUnavailable(false);
  await assert.rejects(f.call('browser_click', args), error => ['BROWSER_PREVIEW_UNAVAILABLE', 'BROWSER_TAB_REJECTED'].includes(error.code));
  assert.equal(f.browsers.length, 2);
  assert.equal(f.browsers[1].isConnected(), false);
  assert.equal(f.pages.length, 1);
  assert.equal(tabs().tabs.length, 1);
  assert.equal(tabs().epoch, before.epoch);
  await f.call('browser_close', { preview_id });
  assert.ok(f.browsers.every(browser => !browser.isConnected()));
});

test('revoking a nonactive controlled tab closes the entire authorized preview', guardedTabsSmoke, async t => {
  const f = await fixture(t, { enableSiteTabs: true }), socket = f.sockets[0], preview_id = f.opened.preview_id;
  socket.connect(true);
  const tabs = () => socket.sent.filter(message => message.type === 'tabs_state').at(-1);
  const root = await wait(() => tabs());
  const opened = await f.call('browser_click', { preview_id, tab_id: root.active_tab_id, epoch: root.epoch, selector: '#second' });
  assert.equal(opened.tabs.length, 2);
  await f.call('browser_tab', { preview_id, action: 'select', tab_id: root.active_tab_id, epoch: opened.epoch });
  assert.equal(tabs().active_tab_id, root.active_tab_id);
  f.setSites([{ origin: f.root }]);
  await wait(() => f.reports.at(-1)?.state === 'closed');
  assert.equal(f.pages.length, 0);
  assert.ok(f.browsers.every(browser => !browser.isConnected()));
});

test('native background page close advances membership epoch and releases active input', guardedTabsSmoke, async t => {
  const f = await fixture(t), socket = f.sockets[0], preview_id = f.opened.preview_id;
  socket.connect(true);
  const tabs = () => socket.sent.filter(message => message.type === 'tabs_state').at(-1);
  const first = await wait(() => tabs());
  const rootPage = f.pages[0];
  const opened = await f.call('browser_click', { preview_id, tab_id: first.active_tab_id, epoch: first.epoch, selector: '#blank' });
  const background = f.pages.find(page => page !== rootPage);
  const active = await f.call('browser_tab', { preview_id, action: 'select', tab_id: first.active_tab_id, epoch: opened.epoch });
  await rootPage.evaluate(() => {
    window.syntheticReleased = 0;
    document.addEventListener('keyup', event => { if (event.key === 'Shift') window.syntheticReleased++; });
  });
  socket.receive({ type: 'control', controller: 'user', revision: 1 });
  await wait(() => socket.sent.some(message => message.type === 'control_state' && message.revision === 1 && message.applied));
  socket.receive({ type: 'input', event: 'key_down', key: 'Shift', input_seq: 1, control_revision: 1,
    tab_id: active.active_tab_id, epoch: active.epoch });
  assert.equal((await wait(() => socket.sent.find(message => message.type === 'input_ack' && message.input_seq === 1))).accepted, true);
  await background.close(); // Synthetic normal native page lifecycle, not a popup adoption.
  const closed = await wait(() => tabs().tabs.length === 1 && tabs());
  assert.equal(closed.active_tab_id, first.active_tab_id);
  assert.ok(closed.epoch > active.epoch);
  assert.equal(await rootPage.evaluate(() => window.syntheticReleased), 1);
  const membershipByEpoch = new Map();
  for (const state of socket.sent.filter(message => message.type === 'tabs_state')) {
    const ids = state.tabs.map(tab => tab.tab_id);
    if (membershipByEpoch.has(state.epoch)) assert.deepEqual(ids, membershipByEpoch.get(state.epoch));
    membershipByEpoch.set(state.epoch, ids);
  }
  await f.call('browser_close', { preview_id });
  assert.ok(f.browsers.every(browser => !browser.isConnected()));
});

test('actual isolated Chromium older Hub never enables new tabs', smoke, async t => {
  const f = await fixture(t, { enableSiteTabs: true }), socket = f.sockets[0], preview_id = f.opened.preview_id;
  socket.connect(false);
  await wait(() => socket.sent.some(message => message.type === 'applied'));
  await f.call('browser_click', { preview_id, selector: '#blank' }).catch(error => {
    assert.ok(['BROWSER_PREVIEW_ACTION_FAILED', 'BROWSER_PREVIEW_NAVIGATION_BLOCKED'].includes(error.code));
  });
  await wait(() => socket.sent.some(message => message.type === 'navigation_notice' && message.reason === 'popup_blocked'));
  await delay(150);
  assert.equal(f.context.pages().length, 1);
  assert.ok(!socket.sent.some(message => message.type === 'tabs_state'));
  await assert.rejects(f.call('browser_tab', { preview_id, action: 'list' }), { code: 'BROWSER_TAB_REJECTED' });
  await f.call('browser_close', { preview_id });
});
