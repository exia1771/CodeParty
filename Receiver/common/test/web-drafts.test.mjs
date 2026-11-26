import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, realpath, rm, writeFile, unlink } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import test from 'node:test';
import { BrowserPreviewError, WEB_DRAFT_TOOLS, isWebDraftTool, isBrowserPreviewTool, callBrowserPreviewTool,
  closeBrowserPreviews, closeWebDraftForArtifact, launchBrowserPreviewEngine } from '../browser-preview.mjs';

const id = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const PROJECT = id(1), MEMBERSHIP = id(2), RECEIVER = id(3), REQUEST = id(4), BRANCH = id(5);
const args = { root: 'site', entry: 'index.html', title: 'Synthetic saved-file draft' };
const digest = bytes => createHash('sha256').update(bytes).digest();
const fakeFrame = bytes => Buffer.concat([Buffer.from([0xff, 0xd8]), digest(bytes), Buffer.from([0xff, 0xd9])]);

async function until(check, label, timeout = 5000) {
  const deadline = Date.now() + timeout;
  while (!check() && Date.now() < deadline) await delay(15);
  assert.ok(check(), label);
}

function engineFixture() {
  const engine = { launches: 0, closed: false, screenshots: 0, requests: [], pageEvents: {}, browserEvents: {}, route: null };
  const makeRoute = url => ({
    body: null, failed: false,
    request: () => ({ url: () => url, method: () => 'GET', isNavigationRequest: () => /\.html$/.test(url) }),
    async abort() { this.failed = true; },
    async fulfill(result) { this.body = result.body; },
  });
  const page = {
    current: 'about:blank', bytes: Buffer.alloc(0),
    url() { return this.current; },
    setDefaultTimeout() {},
    on(name, callback) { engine.pageEvents[name] = callback; },
    async goto(url) {
      this.current = url;
      const entry = makeRoute(url);
      const css = makeRoute(`${new URL(url).origin}/assets/site.css`);
      await engine.route(entry);
      await engine.route(css);
      if (entry.failed || !entry.body) throw new Error('fixture entry missing');
      this.bytes = Buffer.concat([entry.body, css.body ?? Buffer.alloc(0)]);
      engine.requests.push(url);
    },
    async screenshot() {
      engine.screenshots += 1;
      return fakeFrame(this.bytes);
    },
    locator: () => ({ click: async () => {}, fill: async () => {} }),
    mouse: { click: async () => {}, wheel: async () => {} },
  };
  const context = {
    async route(_pattern, handler) { engine.route = handler; },
    async routeWebSocket() {}, async addInitScript() {}, on() {},
    async newPage() { return page; }, async close() {},
  };
  const browser = {
    async newContext(options) { engine.contextOptions = options; return context; },
    on(name, callback) { engine.browserEvents[name] = callback; },
    async close() { engine.closed = true; },
  };
  engine.launch = async () => { engine.launches += 1; return browser; };
  engine.browser = browser;
  return engine;
}

async function fixture(t, { capability = true } = {}) {
  const scratch = path.resolve(process.env.HARNESSHUB_TEST_SCRATCH ?? os.tmpdir());
  const base = await mkdtemp(path.join(scratch, 'hh-web-draft-'));
  t.after(async () => {
    await closeBrowserPreviews();
    assert.match(path.relative(scratch, base), /^hh-web-draft-[^\\/]+$/);
    await rm(base, { recursive: true, force: true });
  });
  const workspace = await realpath(base), site = path.join(workspace, 'site');
  await mkdir(path.join(site, 'assets'), { recursive: true });
  const entry = path.join(site, 'index.html'), css = path.join(site, 'assets', 'site.css');
  await writeFile(entry, '');
  await writeFile(css, 'p{color:blue}');
  const hub = {
    reports: [], attempts: [], fail: null,
    async post(endpoint, body, options) {
      assert.equal(endpoint, `/api/v1/projects/${PROJECT}/browser-previews/report`);
      assert.equal(options.retries, 0);
      this.attempts.push(body);
      const failure = this.fail?.(body);
      if (failure) throw failure;
      this.reports.push(body);
      return { accepted: true };
    },
  };
  const bridge = { hub, meta: { entries: { receiver_browser_previews: true, receiver_web_drafts: capability } },
    config: { workspace, projectId: PROJECT, membershipId: MEMBERSHIP,
      localContext: { projectId: PROJECT, membershipId: MEMBERSHIP, generation: 3, receiverInstanceId: RECEIVER, requestId: REQUEST, branchId: BRANCH } } };
  return { workspace, site, entry, css, bridge, hub };
}

const short = { draftIntervalMs: 40, heartbeatMs: 10000, idleIntervalMs: 60000 };
const call = (f, name, input, engine, options = {}) =>
  callBrowserPreviewTool(f.bridge, name, input, { ...short, launchEngine: engine?.launch, ...options });
const draftReports = (f, previewId) => f.hub.reports.filter(report => report.kind === 'web-draft' && (!previewId || report.preview_id === previewId));
const frames = (f, previewId) => draftReports(f, previewId).filter(report => report.state === 'open' && report.frame_base64);

test('draft tools require both negotiated capabilities and exact route before reading or launching', async t => {
  const f = await fixture(t, { capability: false }), engine = engineFixture();
  assert.deepEqual(WEB_DRAFT_TOOLS.map(tool => tool.name), ['web_draft_open', 'web_draft_close']);
  assert.equal(isWebDraftTool('web_draft_open'), true);
  assert.equal(isBrowserPreviewTool('web_draft_open'), false);
  await assert.rejects(call(f, 'web_draft_open', args, engine), { code: 'BROWSER_PREVIEW_UNAVAILABLE' });
  assert.equal(engine.launches, 0);
  assert.equal(f.hub.reports.length, 0);
  f.bridge.meta.entries.receiver_web_drafts = true;
  const wrong = { ...f.bridge, config: { ...f.bridge.config,
    localContext: { ...f.bridge.config.localContext, projectId: id(9) } } };
  await assert.rejects(callBrowserPreviewTool(wrong, 'web_draft_open', args, { launchEngine: engine.launch }),
    { code: 'BROWSER_PREVIEW_UNAVAILABLE' });
  await assert.rejects(call(f, 'web_draft_open', { ...args, root: '../other' }, engine),
    { code: 'BROWSER_PREVIEW_INVALID_ARGUMENT' });
  assert.equal(engine.launches, 0);
});

test('empty draft opens source-only first, then real frame; subsequent entry and resource edits increment the same preview', async t => {
  const f = await fixture(t), engine = engineFixture();
  const opened = await call(f, 'web_draft_open', args, engine);
  assert.equal(opened.kind, 'web-draft');
  assert.equal(opened.rendered, true);
  const preview = opened.preview_id;
  const first = draftReports(f, preview);
  assert.equal(first.length, 2);
  assert.deepEqual(first.map(r => [r.sequence, r.action, r.source_text, Boolean(r.frame_base64)]), [
    [1, 'open', '', false], [2, 'snapshot', '', true],
  ]);
  assert.equal(first[0].source_truncated, false);
  assert.equal('width' in first[0], false);
  assert.equal('frame_type' in first[0], false);
  assert.equal(first[1].width, 1280);
  assert.equal(first[1].height, 720);
  assert.equal(engine.contextOptions.offline, true);
  assert.equal(engine.contextOptions.serviceWorkers, 'block');
  const one = '<!doctype html><p>First saved version</p>';
  await writeFile(f.entry, one);
  await until(() => frames(f, preview).some(r => r.source_text === one), 'first edit produces a real frame');
  const frameOne = frames(f, preview).at(-1).frame_base64;
  const two = '<!doctype html><p>Second saved version</p>';
  await writeFile(f.entry, two);
  await until(() => frames(f, preview).some(r => r.source_text === two), 'second edit produces a real frame');
  const frameTwo = frames(f, preview).at(-1).frame_base64;
  assert.notEqual(frameOne, frameTwo);
  const beforeCss = frames(f, preview).length;
  await writeFile(f.css, 'p{color:red}');
  await until(() => frames(f, preview).length > beforeCss, 'a changed relative asset also causes a new frame');
  assert.notEqual(frames(f, preview).at(-1).frame_base64, frameTwo);
  const reports = draftReports(f, preview);
  assert.deepEqual(reports.map(r => r.sequence), reports.map((_, i) => i + 1));
  for (const report of reports) {
    assert.equal(report.membership_id, MEMBERSHIP);
    assert.equal(report.receiver_instance_id, RECEIVER);
    assert.equal(report.workspace_request_id, REQUEST);
    assert.equal(report.branch_id, BRANCH);
    assert.equal(report.preview_id, preview);
    if (report.action === 'reload') assert.equal('frame_base64' in report, false, 'no previous-frame/new-source mismatch');
  }
  const closed = await call(f, 'web_draft_close', { preview_id: preview }, engine);
  assert.equal(closed.state, 'closed');
  assert.equal(engine.closed, true);
  const terminal = draftReports(f, preview).at(-1);
  assert.equal(terminal.state, 'closed');
  assert.equal('source_text' in terminal, false);
  assert.equal('source_truncated' in terminal, false);
  assert.equal('frame_base64' in terminal, false);
  assert.equal('width' in terminal, false);
});

test('unchanged saved contents are deduplicated until a bounded heartbeat; closing stops polling', async t => {
  const f = await fixture(t), engine = engineFixture();
  const opened = await call(f, 'web_draft_open', args, engine, { heartbeatMs: 250 });
  assert.equal(draftReports(f).length, 2);
  await delay(110);
  assert.equal(draftReports(f).length, 2, 'unchanged tree does not repeatedly emit frames');
  assert.equal(engine.screenshots, 1);
  await until(() => draftReports(f).some(r => r.action === 'idle'), 'heartbeat for still valid saved snapshot');
  const heartbeat = draftReports(f).at(-1);
  assert.equal(heartbeat.source_text, '');
  assert.equal(heartbeat.frame_base64, frames(f).at(0).frame_base64);
  await call(f, 'web_draft_close', { preview_id: opened.preview_id }, engine);
  const count = f.hub.reports.length;
  await writeFile(f.entry, '<p>closed draft must not publish</p>');
  await delay(150);
  assert.equal(f.hub.reports.length, count);
});

test('missing renderer remains truthful source-only, truncates at complete UTF-8 prefix and follows edits', async t => {
  const f = await fixture(t);
  const source = 'a'.repeat(65535) + '界' + 'tail';
  await writeFile(f.entry, source);
  let launches = 0;
  const engine = { launch: async () => {
    launches += 1;
    throw new BrowserPreviewError('BROWSER_PREVIEW_UNAVAILABLE', 'synthetic optional engine missing');
  } };
  const opened = await call(f, 'web_draft_open', args, engine);
  assert.equal(opened.rendered, false);
  assert.equal(opened.render_error.code, 'BROWSER_PREVIEW_UNAVAILABLE');
  assert.equal(opened.source_truncated, true);
  const report = draftReports(f)[0];
  assert.equal(Buffer.byteLength(report.source_text, 'utf8'), 65535);
  assert.equal(report.source_text, 'a'.repeat(65535));
  assert.equal(report.source_truncated, true);
  assert.equal('frame_base64' in report, false);
  assert.equal('width' in report, false);
  await writeFile(f.entry, '<p>新版</p>');
  await until(() => draftReports(f).some(r => r.source_text === '<p>新版</p>'), 'source-only mode continues to follow edits');
  assert.equal(draftReports(f).at(-1).source_truncated, false);
  assert.equal('frame_base64' in draftReports(f).at(-1), false);
  assert.equal(launches, 1, 'missing optional engine is not repeatedly launched by the polling timer');
});

test('unsafe or temporarily invalid edited trees never replace the last good draft', async t => {
  const f = await fixture(t), engine = engineFixture();
  await writeFile(f.entry, '<p>valid first</p>');
  const opened = await call(f, 'web_draft_open', args, engine);
  const count = draftReports(f).length;
  await unlink(f.entry);
  await delay(150);
  assert.equal(draftReports(f).length, count);
  await writeFile(f.entry, Buffer.from([0xff, 0x00, 0x80]));
  await delay(150);
  assert.equal(draftReports(f).length, count, 'invalid UTF-8 does not publish replacement text');
  await writeFile(f.entry, '<p>valid second</p>');
  await until(() => frames(f, opened.preview_id).some(r => r.source_text === '<p>valid second</p>'), 'saved valid tree resumes same draft');
  assert.equal(draftReports(f).at(-1).preview_id, opened.preview_id);
});

test('draft slots are independent from normal Browser Use and final publication closes only the matching draft', async t => {
  const f = await fixture(t), browser = engineFixture(), first = engineFixture(), second = engineFixture();
  await mkdir(path.join(f.workspace, 'other'));
  await writeFile(path.join(f.workspace, 'other', 'index.html'), '');
  const normal = await call(f, 'browser_open', args, browser);
  const draftOne = await call(f, 'web_draft_open', args, first);
  const draftTwo = await call(f, 'web_draft_open', { ...args, root: 'other', title: 'Other draft' }, second);
  assert.notEqual(draftOne.preview_id, draftTwo.preview_id);
  assert.notEqual(draftOne.preview_id, normal.preview_id);
  assert.equal(await closeWebDraftForArtifact(f.bridge, { root: 'site', entry: 'not-matching.html' }), false);
  await assert.rejects(call(f, 'web_draft_close', { preview_id: normal.preview_id }, browser),
    { code: 'BROWSER_PREVIEW_NOT_FOUND' });
  await assert.rejects(call(f, 'browser_snapshot', { preview_id: draftOne.preview_id }, browser),
    { code: 'BROWSER_PREVIEW_NOT_FOUND' });
  assert.equal(await closeWebDraftForArtifact(f.bridge, args), true);
  assert.equal(first.closed, true);
  assert.equal(second.closed, false);
  assert.equal(browser.closed, false);
  assert.equal(await closeWebDraftForArtifact(f.bridge, args), false);
  const ordinary = await call(f, 'browser_snapshot', { preview_id: normal.preview_id }, browser);
  assert.equal(ordinary.reported, true);
  assert.equal('kind' in f.hub.reports.at(-1), false);
  await closeBrowserPreviews();
  assert.equal(second.closed, true);
  assert.equal(browser.closed, true);
});

test('frame delivery failure never reports a rendered success; later update retries the actual frame', async t => {
  const f = await fixture(t), engine = engineFixture();
  let lost = true;
  f.hub.fail = report => {
    if (lost && report.frame_base64) { lost = false; return new Error('synthetic lost report'); }
    return null;
  };
  const opened = await call(f, 'web_draft_open', args, engine);
  assert.equal(opened.reported, true, 'source report really succeeded');
  assert.equal(opened.rendered, false, 'frame delivery has not been confirmed');
  assert.equal(opened.render_error.code, 'BROWSER_PREVIEW_REPORT_FAILED');
  assert.equal(draftReports(f).length, 1);
  await until(() => frames(f, opened.preview_id).length > 0, 'captured frame later delivered');
  assert.equal(frames(f).at(-1).sequence, 3);
});

test('shutdown during native renderer launch retracts the source card and closes the eventual browser', async t => {
  const f = await fixture(t), engine = engineFixture();
  let released, started = false;
  const pending = callBrowserPreviewTool(f.bridge, 'web_draft_open', args, {
    ...short, launchEngine: async () => { started = true; return await new Promise(resolve => { released = resolve; }); },
  });
  await until(() => started && draftReports(f).length === 1, 'source is visible while engine is opening');
  await closeBrowserPreviews();
  released(engine.browser);
  await assert.rejects(pending, { code: 'BROWSER_PREVIEW_CANCELLED' });
  assert.equal(engine.closed, true);
  assert.deepEqual(draftReports(f).map(r => [r.sequence, r.state]), [[1, 'open'], [2, 'closed']]);
});

test('a lost receiver lease stops draft rendering and polling instead of reading a retired route forever', async t => {
  const f = await fixture(t), engine = engineFixture();
  const opened = await call(f, 'web_draft_open', args, engine);
  f.hub.fail = report => report.state === 'open' ? Object.assign(new Error('synthetic stale lease'), { status: 409 }) : null;
  await writeFile(f.entry, '<p>after lease lost</p>');
  await until(() => engine.closed, 'stale lease closes local renderer');
  await assert.rejects(call(f, 'web_draft_close', { preview_id: opened.preview_id }, engine), { code: 'BROWSER_PREVIEW_NOT_FOUND' });
  const count = f.hub.attempts.length;
  await delay(150);
  assert.equal(f.hub.attempts.length, count);
});

test('actual isolated Chromium draft follows saved files progressively (explicit opt-in)', {
  skip: process.env.HARNESSHUB_BROWSER_SMOKE !== '1' ? 'Set HARNESSHUB_BROWSER_SMOKE=1 for the isolated real browser.' : false,
  timeout: 60000,
}, async t => {
  const f = await fixture(t);
  const first = '<!doctype html><link rel="stylesheet" href="assets/site.css"><p>First</p>';
  await writeFile(f.entry, first);
  const opened = await callBrowserPreviewTool(f.bridge, 'web_draft_open', args, {
    launchEngine: launchBrowserPreviewEngine, draftIntervalMs: 250, heartbeatMs: 10000,
  });
  assert.equal(opened.rendered, true, opened.render_error?.message);
  const firstFrame = frames(f).at(-1).frame_base64;
  const second = '<!doctype html><link rel="stylesheet" href="assets/site.css"><p>Second saved draft</p>';
  await writeFile(f.entry, second);
  await until(() => frames(f, opened.preview_id).some(r => r.source_text === second), 'real first incremental frame', 10000);
  const secondFrame = frames(f).at(-1).frame_base64;
  assert.notEqual(firstFrame, secondFrame);
  const third = '<!doctype html><link rel="stylesheet" href="assets/site.css"><h1>Third saved draft</h1>';
  await writeFile(f.entry, third);
  await until(() => frames(f, opened.preview_id).some(r => r.source_text === third), 'real second incremental frame', 10000);
  const thirdFrame = frames(f).at(-1).frame_base64;
  assert.notEqual(secondFrame, thirdFrame);
  await closeWebDraftForArtifact(f.bridge, args);
  assert.equal(draftReports(f).at(-1).state, 'closed');
});
