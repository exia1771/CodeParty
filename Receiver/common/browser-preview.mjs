// Receiver-owned, optional browser for an explicitly selected local web project. All page
// resources come from a validated in-memory artifact at a synthetic origin; no URL supplied by
// a model is ever navigated and no real user's browser, profile or debugging endpoint is used.
import { createHash, randomUUID } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';
import { packWebArtifact, validWebArtifactPath } from './web-artifacts.mjs';
import { msg } from './locale.mjs';
import { BrowserPreviewStream, DEFAULT_STREAM_SETTINGS, MAX_FRAME_BYTES, jpegQualityFor, qualityLadder } from './browser-frame-stream.mjs';

const WIDTH = 1280, HEIGHT = 720;
const IDLE_INTERVAL_MS = 5000, HEARTBEAT_MS = 20000;
const DRAFT_INTERVAL_MS = 1500, MAX_DRAFT_SOURCE_BYTES = 64 * 1024;
const MAX_DRAFTS_PER_ROUTE = 4;
const ACTION_TIMEOUT_MS = 5000, NAVIGATION_TIMEOUT_MS = 10000, REPORT_TIMEOUT_MS = 5000;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const requireBrowser = createRequire(new URL('./browser-preview/package.json', import.meta.url));
const BROWSER_ENGINE_PACKAGE = 'playwright-core';
const BROWSER_ENGINE_VERSION = (() => {
  try {
    const manifest = JSON.parse(readFileSync(new URL('./browser-preview/package.json', import.meta.url), 'utf8'));
    return manifest.dependencies?.[BROWSER_ENGINE_PACKAGE] ?? null;
  } catch { return null; }
})();
const BROWSER_INSTALL_HINT = `npm install -g ${BROWSER_ENGINE_PACKAGE}@${BROWSER_ENGINE_VERSION ?? '<version>'}`;
const installed = new Map();
const drafts = new Map();
const pending = new Map();
const opening = new Set();

export class BrowserPreviewError extends Error {
  constructor(code, message, details = {}) {
    super(message);
    this.name = 'BrowserPreviewError';
    this.code = code;
    this.details = details;
  }
}

const unavailable = message => new BrowserPreviewError('BROWSER_PREVIEW_UNAVAILABLE', message);
const invalid = message => new BrowserPreviewError('BROWSER_PREVIEW_INVALID_ARGUMENT', message);
const noPreview = () => new BrowserPreviewError('BROWSER_PREVIEW_NOT_FOUND', '当前会话没有此浏览器预览，请先重新打开。');
const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const uuid = value => typeof value === 'string' && UUID.test(value);
const string = description => ({ type: 'string', description });
const integer = (min, max) => ({ type: 'integer', minimum: min, maximum: max });
const schema = (properties, required) => ({ type: 'object', properties, required, additionalProperties: false });
const previewId = string('ID returned by browser_open in the current bound session.');

export const BROWSER_PREVIEW_TOOLS = [
  { name: 'browser_open', description: 'Open an isolated browser for a selected local HTML project and report its frame; not for arbitrary URLs.',
    inputSchema: schema({ root: string('Workspace-relative POSIX directory; "." explicitly selects the workspace root.'),
      entry: string('HTML/HTM path relative to root.'), title: string('Short human-readable preview title.') }, ['root', 'entry', 'title']) },
  { name: 'browser_snapshot', description: 'Capture and report the current rendered page frame.', inputSchema: schema({ preview_id: previewId }, ['preview_id']) },
  { name: 'browser_click', description: 'Click a CSS selector or viewport coordinates in the currently open local page.',
    inputSchema: schema({ preview_id: previewId, selector: string('One CSS selector; alternatively use both x and y.'),
      x: integer(0, WIDTH - 1), y: integer(0, HEIGHT - 1) }, ['preview_id']) },
  { name: 'browser_fill', description: 'Fill one input within the local page using a CSS selector.',
    inputSchema: schema({ preview_id: previewId, selector: string('One CSS selector.'), value: string('Input text; up to 2000 characters.') }, ['preview_id', 'selector', 'value']) },
  { name: 'browser_scroll', description: 'Scroll the current local page by bounded viewport deltas.',
    inputSchema: schema({ preview_id: previewId, delta_x: integer(-2000, 2000), delta_y: integer(-2000, 2000) }, ['preview_id', 'delta_x', 'delta_y']) },
  { name: 'browser_reload', description: 'Refresh the selected directory and reopen its original HTML entry.',
    inputSchema: schema({ preview_id: previewId }, ['preview_id']) },
  { name: 'browser_close', description: 'Close the isolated browser and remove its live preview.',
    inputSchema: schema({ preview_id: previewId }, ['preview_id']) },
];

export const WEB_DRAFT_TOOLS = [
  { name: 'web_draft_open',
    description: 'Share incremental saved-file snapshots of a selected local HTML project; Browser Use is separate.',
    inputSchema: schema({ root: string('Workspace-relative POSIX directory; "." explicitly selects the workspace root.'),
      entry: string('Existing HTML/HTM entry relative to root. An empty HTML file is allowed.'),
      title: string('Short human-readable draft title.') }, ['root', 'entry', 'title']) },
  { name: 'web_draft_close', description: 'Stop sharing this temporary draft; separate Browser Use stays open.',
    inputSchema: schema({ preview_id: string('Draft preview UUID returned by web_draft_open.') }, ['preview_id']) },
];

const browserTools = new Set(BROWSER_PREVIEW_TOOLS.map(tool => tool.name));
export const isBrowserPreviewTool = name => browserTools.has(name);
const webDraftTools = new Set(WEB_DRAFT_TOOLS.map(tool => tool.name));
export const isWebDraftTool = name => webDraftTools.has(name);

function cancelled(signal) {
  if (!signal?.aborted) return;
  if (signal.reason instanceof Error && typeof signal.reason.code === 'string') throw signal.reason;
  throw new BrowserPreviewError('BROWSER_PREVIEW_CANCELLED', '浏览器预览操作已取消。');
}

function routeBinding(bridge, webDraft = false) {
  const cfg = bridge?.config, ctx = cfg?.localContext;
  if (bridge?.meta?.entries?.receiver_browser_previews !== true || typeof bridge.hub?.post !== 'function')
    throw unavailable('当前 Hub 未启用接收端浏览器预览能力。');
  if (webDraft && bridge.meta.entries.receiver_web_drafts !== true)
    throw unavailable('当前 Hub 未启用聊天内网页草稿预览能力。');
  if (!ctx || !uuid(cfg.projectId) || !uuid(cfg.membershipId) || ctx.projectId !== cfg.projectId || ctx.membershipId !== cfg.membershipId
    || !uuid(ctx.receiverInstanceId) || !Number.isSafeInteger(ctx.generation) || ctx.generation < 0
    || !uuid(ctx.branchId) || !uuid(ctx.requestId))
    throw unavailable('当前接收端会话没有有效的浏览器预览绑定；请重新打开会话。');
  const identity = { membership_id: cfg.membershipId, receiver_instance_id: ctx.receiverInstanceId,
    generation: ctx.generation, workspace_request_id: ctx.requestId, branch_id: ctx.branchId };
  if (typeof cfg.workspace !== 'string' || !path.isAbsolute(cfg.workspace))
    throw unavailable('当前接收端没有已确认的工作区。');
  return { identity, key: JSON.stringify([cfg.projectId, identity, path.resolve(cfg.workspace)]), cfg };
}

function exactArgs(args, allowed) {
  if (!object(args) || Object.keys(args).some(key => !allowed.includes(key)))
    throw invalid('浏览器预览参数无效；不支持任意 URL、命令或其他参数。');
}

function selectorOf(value) {
  if (typeof value !== 'string' || !value.trim() || value.length > 240 || /\p{Cc}/u.test(value) || value.includes('>>'))
    throw invalid('请提供一个长度不超过 240 字符的 CSS 选择器。');
  return `css=${value}`;
}

const boundedInteger = (value, min, max) => Number.isSafeInteger(value) && value >= min && value <= max;

function parseAction(name, args) {
  if (name === 'browser_open' || name === 'web_draft_open') {
    exactArgs(args, ['root', 'entry', 'title']);
    if (!(args.root === '.' || validWebArtifactPath(args.root)) || !validWebArtifactPath(args.entry) || !/\.html?$/i.test(args.entry)
      || typeof args.title !== 'string' || !args.title.trim() || args.title.length > 200 || /\p{Cc}/u.test(args.title))
      throw invalid('请选择工作区内相对目录、HTML 入口和标题。');
    return { root: args.root, entry: args.entry, title: args.title.trim() };
  }
  if (!uuid(args?.preview_id)) throw invalid('preview_id 必须为当前打开的浏览器 UUID。');
  const request = { preview_id: args.preview_id.toLowerCase() };
  switch (name) {
    case 'browser_click': {
      exactArgs(args, ['preview_id', 'selector', 'x', 'y']);
      if (args.selector != null) {
        if (args.x != null || args.y != null) throw invalid('CSS 选择器或坐标只能二选一。');
        return { ...request, selector: selectorOf(args.selector) };
      }
      if (!boundedInteger(args.x, 0, WIDTH - 1) || !boundedInteger(args.y, 0, HEIGHT - 1))
        throw invalid('点击坐标必须在浏览器可见视口内。');
      return { ...request, x: args.x, y: args.y };
    }
    case 'browser_fill':
      exactArgs(args, ['preview_id', 'selector', 'value']);
      if (typeof args.value !== 'string' || args.value.length > 2000 || args.value.includes('\0')) throw invalid('输入文本不得超过 2000 字符。');
      return { ...request, selector: selectorOf(args.selector), value: args.value };
    case 'browser_scroll':
      exactArgs(args, ['preview_id', 'delta_x', 'delta_y']);
      if (!boundedInteger(args.delta_x, -2000, 2000) || !boundedInteger(args.delta_y, -2000, 2000))
        throw invalid('滚动距离必须为 -2000 至 2000 的整数。');
      return { ...request, delta_x: args.delta_x, delta_y: args.delta_y };
    case 'browser_snapshot':
    case 'browser_reload':
    case 'browser_close':
    case 'web_draft_close':
      exactArgs(args, ['preview_id']);
      return request;
    default:
      throw invalid('未知浏览器预览操作。');
  }
}

/** Do not pass Receiver credentials or unrelated process environment variables to Chromium. */
function browserEnvironment() {
  const allowed = new Set(['path', 'systemroot', 'windir', 'temp', 'tmp', 'tmpdir', 'programfiles', 'programfiles(x86)',
    'programdata', 'localappdata', 'appdata', 'userprofile', 'homedrive', 'homepath', 'home', 'lang', 'lc_all',
    'lc_ctype', 'display', 'wayland_display', 'xdg_runtime_dir', 'ld_library_path']);
  return Object.fromEntries(Object.entries(process.env).filter(([key]) => allowed.has(key.toLowerCase())));
}

/** Walk up from a resolved entry point to the package.json that owns it. */
function modulePackage(entry, name) {
  let dir = path.dirname(entry);
  for (;;) {
    const file = path.join(dir, 'package.json');
    if (existsSync(file)) {
      try {
        const manifest = JSON.parse(readFileSync(file, 'utf8'));
        if (manifest.name === name) return { root: dir, manifest };
      } catch { /* keep walking */ }
    }
    const parent = path.dirname(dir);
    if (parent === dir) return null;
    dir = parent;
  }
}

/**
 * Read-only availability probe for the optional preview engine. It never installs anything and
 * never throws; callers use it to report an accurate state instead of assuming the package was
 * installed next to the Receiver. Resolution still follows Node's normal ancestor lookup, so a
 * source checkout with common/browser-preview/node_modules keeps working.
 */
export function browserPreviewStatus(resolver = requireBrowser, { expectedVersion = BROWSER_ENGINE_VERSION } = {}) {
  let entry;
  try { entry = resolver.resolve(BROWSER_ENGINE_PACKAGE); }
  catch {
    return {
      available: false, modulePath: null, installedVersion: null, expectedVersion, code: 'PLAYWRIGHT_MISSING',
      reason: `Browser preview engine is not installed in a node_modules directory reachable from the Receiver. Install it into the same npm prefix: ${BROWSER_INSTALL_HINT}`,
    };
  }
  const found = typeof entry === 'string' ? modulePackage(entry, BROWSER_ENGINE_PACKAGE) : null;
  const installedVersion = found?.manifest.version ?? null;
  if (expectedVersion && installedVersion && installedVersion !== expectedVersion) {
    return {
      available: false, modulePath: entry, installedVersion, expectedVersion, code: 'VERSION_MISMATCH',
      reason: `Installed ${BROWSER_ENGINE_PACKAGE} ${installedVersion}, expected ${expectedVersion}. Install the pinned version: ${BROWSER_INSTALL_HINT}`,
    };
  }
  return { available: true, modulePath: entry, installedVersion, expectedVersion, code: null, reason: null };
}

/** The pinned engine is optional; no automatic installation, external executable path or attach. */
export async function launchBrowserPreviewEngine({ signal } = {}) {
  cancelled(signal);
  let chromium;
  try { ({ chromium } = requireBrowser('playwright-core')); }
  catch {
    throw unavailable(msg(
      `未安装浏览器预览依赖。请在与接收端相同的 npm prefix 安装 ${BROWSER_ENGINE_PACKAGE}@${BROWSER_ENGINE_VERSION ?? '固定版本'}。`,
      `Browser preview dependency is not installed. Install ${BROWSER_ENGINE_PACKAGE}@${BROWSER_ENGINE_VERSION ?? 'the pinned version'} into the same npm prefix as the Receiver.`));
  }
  for (const channel of ['chromium', 'msedge', 'chrome']) {
    cancelled(signal);
    try {
      return await chromium.launch({ channel, headless: true, chromiumSandbox: true, timeout: 8000,
        env: browserEnvironment(),
        args: ['--disable-background-networking', '--disable-component-update', '--disable-domain-reliability',
          '--disable-sync', '--no-pings', '--force-webrtc-ip-handling-policy=disable_non_proxied_udp'] });
    } catch { cancelled(signal); }
  }
  throw unavailable('无法启动独立 Chromium/Edge/Chrome 浏览器（或系统浏览器沙箱不可用）。请在接收端准备受支持的浏览器。');
}

const MIME_TYPES = new Map([
  ['.html', 'text/html; charset=utf-8'], ['.htm', 'text/html; charset=utf-8'], ['.css', 'text/css; charset=utf-8'],
  ['.js', 'text/javascript; charset=utf-8'], ['.mjs', 'text/javascript; charset=utf-8'], ['.json', 'application/json'],
  ['.txt', 'text/plain; charset=utf-8'], ['.xml', 'application/xml'], ['.png', 'image/png'], ['.jpg', 'image/jpeg'],
  ['.jpeg', 'image/jpeg'], ['.gif', 'image/gif'], ['.webp', 'image/webp'], ['.svg', 'image/svg+xml'],
  ['.ico', 'image/x-icon'], ['.avif', 'image/avif'], ['.woff', 'font/woff'], ['.woff2', 'font/woff2'],
  ['.ttf', 'font/ttf'], ['.otf', 'font/otf'], ['.mp4', 'video/mp4'], ['.webm', 'video/webm'],
  ['.mp3', 'audio/mpeg'], ['.wav', 'audio/wav'], ['.wasm', 'application/wasm'],
]);
const PREVIEW_HEADERS = {
  'cache-control': 'no-store',
  'x-content-type-options': 'nosniff',
  'x-dns-prefetch-control': 'off',
  'referrer-policy': 'no-referrer',
  'cross-origin-resource-policy': 'same-origin',
  'cross-origin-opener-policy': 'same-origin',
  'permissions-policy': 'camera=(), microphone=(), geolocation=(), usb=(), payment=(), clipboard-read=(), clipboard-write=()',
  'content-security-policy': "default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; media-src 'self' data: blob:; connect-src 'self'; frame-src 'self'; worker-src 'none'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'self'; manifest-src 'self'",
};

function relativeUrl(origin, relative) {
  return `${origin}/${relative.split('/').map(part => encodeURIComponent(part)).join('/')}`;
}

function servedPath(origin, url) {
  try {
    const parsed = new URL(url);
    if (parsed.origin !== origin || parsed.username || parsed.password || !parsed.pathname.startsWith('/')) return null;
    const segments = parsed.pathname.slice(1).split('/').map(part => decodeURIComponent(part));
    if (segments.some(part => part.includes('/'))) return null;
    const name = segments.join('/');
    return validWebArtifactPath(name) ? name : null;
  } catch { return null; }
}

/** Only explicit files in this immutable, verified page tree can satisfy a request. */
async function serveArtifact(preview, route) {
  const request = route.request();
  const name = servedPath(preview.origin, request.url());
  const bytes = name && preview.files.get(name);
  const method = request.method();
  if (!bytes || !['GET', 'HEAD'].includes(method) || request.isNavigationRequest() && !/\.html?$/i.test(name)) {
    await route.abort('blockedbyclient').catch(() => {});
    return;
  }
  await route.fulfill({ status: 200, contentType: MIME_TYPES.get(path.posix.extname(name).toLowerCase()) ?? 'application/octet-stream',
    headers: PREVIEW_HEADERS, body: method === 'HEAD' ? Buffer.alloc(0) : bytes }).catch(() => {});
}

async function collectTree(preview, cfg, signal) {
  const packed = await packWebArtifact({ workspace: cfg.workspace, root: preview.root, entry: preview.entry, title: preview.title,
    artifact_id: preview.artifactId, excludedRoots: [cfg.stateDir, cfg.cacheDir, cfg.localContext?.memoryRoot, ...(cfg.harnessRoots ?? [])], signal });
  return { artifactId: packed.manifest.artifact_id, revision: packed.manifest.revision,
    files: new Map(packed.manifest.files.map(file => [file.path, Buffer.from(file.content_base64, 'base64')])) };
}

function installTree(preview, tree) {
  preview.artifactId = tree.artifactId;
  preview.treeRevision = tree.revision;
  preview.files = tree.files;
}

async function snapshotTree(preview, cfg, signal) {
  installTree(preview, await collectTree(preview, cfg, signal));
}

/** Complete prefix: never introduce a replacement character by slicing a UTF-8 codepoint. */
function draftSource(bytes) {
  let end = Math.min(bytes.length, MAX_DRAFT_SOURCE_BYTES);
  if (end < bytes.length) while (end > 0 && (bytes[end] & 0xc0) === 0x80) end -= 1;
  try {
    return { source_text: new TextDecoder('utf-8', { fatal: true, ignoreBOM: true }).decode(bytes.subarray(0, end)),
      source_truncated: end < bytes.length };
  } catch {
    throw new BrowserPreviewError('BROWSER_PREVIEW_SOURCE_INVALID', '网页草稿入口不是可验证的 UTF-8 HTML，未发布新的源码快照。');
  }
}

function allowedDocument(preview) {
  const name = servedPath(preview.origin, preview.page.url());
  return Boolean(name && /\.html?$/i.test(name) && preview.files.has(name));
}

async function navigateEntry(preview) {
  await preview.page.goto(relativeUrl(preview.origin, preview.entry), { waitUntil: 'load', timeout: NAVIGATION_TIMEOUT_MS });
  if (!allowedDocument(preview))
    throw new BrowserPreviewError('BROWSER_PREVIEW_NAVIGATION_BLOCKED', '浏览器只能打开当前选定网页作品内的 HTML 页面。');
}

async function checkDocument(preview) {
  if (allowedDocument(preview)) return;
  // A denied link or a script attempting to leave the local artifact does not become a shared
  // arbitrary browser tab. Restore the chosen HTML page (never the attempted destination).
  await navigateEntry(preview);
  throw new BrowserPreviewError('BROWSER_PREVIEW_NAVIGATION_BLOCKED', '已拦截离开选定网页作品的导航。');
}

async function captureFrame(preview, signal) {
  cancelled(signal);
  await checkDocument(preview);
  for (const quality of preview.qualityLadder ?? qualityLadder(DEFAULT_STREAM_SETTINGS.quality)) {
    cancelled(signal);
    const bytes = await preview.page.screenshot({ type: 'jpeg', quality, scale: 'css', fullPage: false, timeout: ACTION_TIMEOUT_MS });
    if (Buffer.isBuffer(bytes) && bytes.length > 3 && bytes[0] === 0xff && bytes[1] === 0xd8 && bytes.length <= MAX_FRAME_BYTES) {
      preview.lastFrameQuality = quality;
      return bytes;
    }
  }
  throw new BrowserPreviewError('BROWSER_PREVIEW_FRAME_FAILED', '无法捕获符合大小上限的真实浏览器画面。');
}

function reportedResult(preview, action, state = 'open', frame = true, viewport = null) {
  viewport = viewport ?? preview.viewport ?? { width: WIDTH, height: HEIGHT };
  return { preview_id: preview.id, state, sequence: preview.sequence, title: preview.title, entry: preview.entry,
    action, reported: true, ...(frame ? { width: viewport.width, height: viewport.height } : {}),
    ...(preview.kind === 'web-draft' ? { kind: preview.kind,
      ...(state === 'open' ? { rendered: frame, source_truncated: preview.source.source_truncated, render_error: preview.renderError ?? null } : {}) } : {}) };
}

async function report(preview, action, { signal, frame = null, closed = false, viewport } = {}) {
  cancelled(signal);
  const webDraft = preview.kind === 'web-draft';
  if (!closed && !webDraft && !frame) throw invalid('普通浏览器预览需要真实画面。');
  const size = viewport ?? preview.viewport ?? { width: WIDTH, height: HEIGHT };
  const body = { ...preview.binding.identity, preview_id: preview.id, state: closed ? 'closed' : 'open',
    sequence: ++preview.sequence, title: preview.title, entry: preview.entry, action,
    ...(webDraft ? { kind: 'web-draft', ...(!closed ? preview.source : {}) } : {}),
    ...(!closed && frame ? { width: size.width, height: size.height,
      frame_type: 'image/jpeg', frame_base64: frame.toString('base64') } : {}) };
  const deadline = AbortSignal.timeout(REPORT_TIMEOUT_MS);
  const reportSignal = signal ? AbortSignal.any([signal, deadline]) : deadline;
  try {
    const reply = await preview.bridge.hub.post(`/api/v1/projects/${preview.binding.cfg.projectId}/browser-previews/report`, body,
      { retries: 0, signal: reportSignal });
    cancelled(signal);
    if (reply?.accepted === false) throw new Error('report rejected');
  } catch (error) {
    cancelled(signal);
    // A stale or revoked binding cannot keep reading the old workspace in the background.
    // An ordinary network outage remains retryable; the Hub will expire its previous snapshot.
    if (!closed && [401, 403, 404, 409, 410].includes(error?.status))
      await disposePreview(preview);
    throw new BrowserPreviewError('BROWSER_PREVIEW_REPORT_FAILED', '浏览器状态已改变，但 Hub 未确认收到真实画面。',
      { preview_id: preview.id, state: closed ? 'closed' : 'open', action, reported: false });
  }
  preview.reportedAt = Date.now();
  if (frame) preview.reportedHash = createHash('sha256').update(frame).digest('hex');
  if (webDraft && !closed) {
    preview.reportedRevision = preview.treeRevision;
    preview.reportedWithFrame = Boolean(frame);
    if (frame) preview.renderError = null;
  }
  return reportedResult(preview, action, closed ? 'closed' : 'open', !closed && Boolean(frame), viewport);
}

async function captureAndReport(preview, action, signal, heartbeatMs = HEARTBEAT_MS) {
  const captured = await withPreviewPage(preview, async () => ({
    frame: await captureFrame(preview, signal),
    viewport: { ...(preview.viewport ?? { width: WIDTH, height: HEIGHT }) },
  }));
  if (action === 'idle' && Date.now() - preview.reportedAt < heartbeatMs
    && createHash('sha256').update(captured.frame).digest('hex') === preview.reportedHash) return null;
  return await report(preview, action, { frame: captured.frame, viewport: captured.viewport, signal });
}

async function serialize(key, operation) {
  const previous = pending.get(key);
  const current = (previous ? previous.catch(() => {}) : Promise.resolve()).then(operation);
  pending.set(key, current);
  try { return await current; }
  finally { if (pending.get(key) === current) pending.delete(key); }
}

async function disposePreview(preview) {
  if (preview.closed) return;
  preview.closed = true;
  stopIdle(preview);
  try { preview.stream?.stop(); } catch { /* socket already gone */ }
  preview.stream = null;
  preview.abort.abort();
  if (installed.get(preview.binding.key) === preview) installed.delete(preview.binding.key);
  if (preview.draftKey && drafts.get(preview.draftKey) === preview) drafts.delete(preview.draftKey);
  await disposeRenderer(preview);
  if (preview.kind === 'web-draft') {
    preview.frame = null;
    preview.source = null;
    preview.files = new Map();
  }
}

async function disposeRenderer(preview) {
  const context = preview.context, browser = preview.browser;
  preview.context = null; preview.browser = null; preview.page = null;
  await context?.close().catch(() => {});
  await browser?.close().catch(() => {});
}

async function closePreview(preview, signal) {
  if (!preview.closing) preview.closing = (async () => {
    await disposePreview(preview);
    // Cleanup is independent of network availability; a failed final report is not a fake receipt.
    if (preview.sequence === 0) return null;
    return await report(preview, 'close', { closed: true, signal });
  })();
  return await preview.closing;
}

function startIdle(preview, intervalMs, heartbeatMs) {
  if (preview.closed || preview.timer) return;
  preview.timer = setInterval(() => {
    if (preview.closed || pending.has(preview.binding.key)) return;
    void serialize(preview.binding.key, async () => {
      if (preview.closed) return;
      try { await captureAndReport(preview, 'idle', preview.abort.signal, heartbeatMs); }
      catch { /* Temporary failures aren't confirmations; next bounded heartbeat retries. */ }
    });
  }, intervalMs);
  preview.timer.unref?.();
}

function stopIdle(preview) {
  if (!preview.timer) return;
  clearInterval(preview.timer);
  preview.timer = null;
}

/** One page-level mutex: screenshots, viewport changes and AI actions never interleave. */
function createPageMutex() {
  let tail = Promise.resolve();
  return operation => {
    const previous = tail;
    let release;
    tail = new Promise(resolve => { release = resolve; });
    return previous.then(operation).finally(release);
  };
}

function withPreviewPage(preview, operation) {
  return preview.withPage ? preview.withPage(operation) : operation();
}

/** Same isolated Chromium boundary for Browser Use and draft rendering. */
async function initializeRenderer(preview, launchEngine, signal) {
  const browser = await launchEngine({ signal });
  // Shutdown might have happened during native launch, before there was any browser to dispose.
  if (preview.closed || signal?.aborted) { await browser.close().catch(() => {}); cancelled(signal); }
  preview.browser = browser;
  browser.on('disconnected', () => {
    if (preview.closed || preview.browser !== browser) return;
    if (preview.kind === 'web-draft') {
      preview.frame = null;
      preview.renderedRevision = null;
      preview.renderError = {
        code: 'BROWSER_PREVIEW_UNAVAILABLE',
        message: msg('隔离浏览器已经退出，草稿仍可共享已验证的源码。', 'The isolated browser exited; validated source remains shareable for the draft.'),
      };
      preview.renderDisabled = true;
      void disposeRenderer(preview).catch(() => {});
    } else { void closePreview(preview).catch(() => {}); }
  });
  cancelled(signal);
  preview.context = await browser.newContext({ viewport: { ...(preview.viewport ?? { width: WIDTH, height: HEIGHT }) }, deviceScaleFactor: 1,
    offline: true, serviceWorkers: 'block', acceptDownloads: false, javaScriptEnabled: true, bypassCSP: false,
    permissions: [] });
  cancelled(signal);
  // All HTTP(S) data comes from the validated artifact; the offline context is additionally
  // fenced against workers, sockets and page-controlled WebRTC/WebTransport.
  if (typeof preview.context.routeWebSocket !== 'function') throw unavailable('浏览器预览引擎版本缺少请求隔离能力。');
  await preview.context.route('**/*', route => serveArtifact(preview, route));
  await preview.context.routeWebSocket('**/*', route => route.close().catch(() => {}));
  await preview.context.addInitScript(() => {
    for (const key of ['RTCPeerConnection', 'webkitRTCPeerConnection', 'WebTransport']) {
      try { Object.defineProperty(globalThis, key, { value: undefined, configurable: false, writable: false }); }
      catch { /* Chromium may already disable the feature. */ }
    }
  });
  preview.page = await preview.context.newPage();
  preview.page.setDefaultTimeout(ACTION_TIMEOUT_MS);
  preview.context.on('page', page => { if (page !== preview.page) void page.close().catch(() => {}); });
  preview.page.on('dialog', dialog => { void dialog.dismiss().catch(() => {}); });
  preview.page.on('download', download => { void download.cancel().catch(() => {}); });
  cancelled(signal);
}

async function startStreaming(preview, { webSocketFactory, idleIntervalMs, heartbeatMs }) {
  if (preview.bridge?.meta?.entries?.receiver_browser_preview_stream !== true) return false;
  const cfg = preview.binding.cfg;
  if (typeof cfg.baseUrl !== 'string' || typeof cfg.token !== 'string' || !cfg.token) return false;
  let url;
  try {
    const parsed = new URL(cfg.baseUrl);
    parsed.protocol = parsed.protocol === 'https:' ? 'wss:' : 'ws:';
    parsed.pathname = `/api/v1/projects/${cfg.projectId}/browser-previews/stream`;
    parsed.search = '';
    parsed.hash = '';
    url = parsed.toString();
  } catch { return false; }
  const stream = new BrowserPreviewStream({
    url,
    token: cfg.token,
    previewId: preview.id,
    openedAt: preview.openedAt,
    hello: preview.binding.identity,
    socketFactory: webSocketFactory ?? ((socketUrl, socketOptions) => new globalThis.WebSocket(socketUrl, socketOptions)),
    viewport: () => preview.viewport,
    withPage: preview.withPage,
    jpegQuality: () => preview.lastFrameQuality ?? jpegQualityFor(preview.streamSettings.quality),
    capture: async () => {
      if (preview.closed || !preview.page) return null;
      // An explicit MCP action currently owns the page; skip this frame instead of queueing it.
      if (pending.has(preview.binding.key)) return null;
      const bytes = await captureFrame(preview, preview.abort.signal);
      return { bytes, width: preview.viewport.width, height: preview.viewport.height,
        quality: preview.lastFrameQuality ?? jpegQualityFor(preview.streamSettings.quality) };
    },
    applySettings: async settings => {
      if (preview.closed || !preview.page) return { ...preview.viewport, quality: preview.streamSettings.quality };
      const height = settings.height === 1080 ? 1080 : 720;
      const next = { width: height === 1080 ? 1920 : 1280, height };
      // Only a successful native resize is committed; a failed one keeps the old frame geometry.
      if (!preview.viewport || preview.viewport.width !== next.width || preview.viewport.height !== next.height)
        await preview.page.setViewportSize(next);
      preview.streamSettings = { ...settings };
      preview.qualityLadder = qualityLadder(settings.quality);
      preview.viewport = next;
      preview.reportedHash = null;
      return { ...next, quality: settings.quality };
    },
    onViewers: count => {
      // Modern observers want the binary stream; with none, old Desktop polling still needs
      // the low-frequency HTTP snapshot (5s idle) so it never freezes on the first frame.
      if (count > 0) stopIdle(preview);
      else startIdle(preview, idleIntervalMs, heartbeatMs);
    },
    onState: ({ state }) => {
      if (state === 'degraded') startIdle(preview, idleIntervalMs, heartbeatMs);
    },
    onTerminate: () => {
      // Authorization loss is not a transport outage: never keep uploading HTTP snapshots afterwards.
      void disposePreview(preview).catch(() => {});
    },
  });
  preview.stream = stream;
  stream.start();
  return true;
}

async function openPreview(bridge, binding, request, { launchEngine, signal, idleIntervalMs, heartbeatMs, webSocketFactory }) {
  cancelled(signal);
  const preview = { ...request, id: randomUUID(), binding, bridge, sequence: 0, closed: false, abort: new AbortController(),
    reportedAt: 0, reportedHash: null, openedAt: performance.now(), viewport: { width: WIDTH, height: HEIGHT },
    streamSettings: { ...DEFAULT_STREAM_SETTINGS }, qualityLadder: qualityLadder(DEFAULT_STREAM_SETTINGS.quality), stream: null,
    withPage: createPageMutex() };
  const scopedSignal = signal ? AbortSignal.any([signal, preview.abort.signal]) : preview.abort.signal;
  preview.origin = `https://preview-${preview.id}.harnesshub.invalid`;
  opening.add(preview);
  try {
    await snapshotTree(preview, binding.cfg, scopedSignal);
    const previous = installed.get(binding.key);
    if (previous) await closePreview(previous, signal).catch(() => {});
    cancelled(scopedSignal);
    await initializeRenderer(preview, launchEngine, scopedSignal);
    await navigateEntry(preview);
    const receipt = await captureAndReport(preview, 'open', scopedSignal);
    cancelled(scopedSignal);
    installed.set(binding.key, preview);
    startIdle(preview, idleIntervalMs, heartbeatMs);
    try { await startStreaming(preview, { webSocketFactory, idleIntervalMs, heartbeatMs }); }
    catch { /* stay on the HTTP snapshot path */ }
    return receipt;
  } catch (error) {
    await closePreview(preview).catch(() => {});
    cancelled(signal);
    if (error instanceof BrowserPreviewError || /^WEB_ARTIFACT_[A-Z_]+$/.test(error?.code ?? '')) throw error;
    throw unavailable('无法创建隔离浏览器或渲染选定网页入口。');
  } finally { opening.delete(preview); }
}

function keyForDraft(binding, root, entry) {
  return JSON.stringify([binding.key, 'web-draft', root, entry]);
}

function activeDrafts(binding) {
  return [...new Set([...drafts.values(), ...opening])].filter(preview =>
    preview.kind === 'web-draft' && preview.binding.key === binding.key && !preview.closed);
}

function refreshDraftTree(preview, tree) {
  if (preview.treeRevision === tree.revision) return false;
  // The entire file tree and UTF-8 prefix are validated before replacing the last good snapshot.
  const source = draftSource(tree.files.get(preview.entry));
  installTree(preview, tree);
  preview.source = source;
  preview.frame = null;
  preview.renderedRevision = null;
  return true;
}

async function renderDraft(preview, signal) {
  if (preview.closed || preview.renderDisabled) return null;
  try {
    if (!preview.page) {
      if (preview.nextRenderAt && Date.now() < preview.nextRenderAt) return null;
      await initializeRenderer(preview, preview.launchEngine, signal);
    }
    await navigateEntry(preview);
    const frame = await captureFrame(preview, signal);
    cancelled(signal);
    preview.frame = frame;
    preview.renderedRevision = preview.treeRevision;
    preview.renderError = null;
    return frame;
  } catch (error) {
    cancelled(signal);
    preview.frame = null;
    preview.renderedRevision = null;
    if (error?.code === 'BROWSER_PREVIEW_UNAVAILABLE') {
      // Missing package/browser cannot be repaired by a polling timer. The draft itself remains
      // useful in source-only mode; reopening is sufficient after the operator prepares it.
      preview.renderDisabled = true;
      preview.renderError = { code: error.code, message: error.message };
    } else {
      preview.renderError = {
        code: 'BROWSER_PREVIEW_FRAME_FAILED',
        message: msg('当前网页未能完成真实渲染；已保留经过验证的源码。', 'Could not render a live frame for this page; validated source is preserved.'),
      };
      preview.nextRenderAt = Date.now() + IDLE_INTERVAL_MS;
    }
    await disposeRenderer(preview);
    return null;
  }
}

async function syncDraft(preview, signal, heartbeatMs) {
  cancelled(signal);
  let changed;
  try {
    const tree = await collectTree(preview, preview.binding.cfg, signal);
    changed = refreshDraftTree(preview, tree);
    preview.waiting = false;
  } catch {
    cancelled(signal);
    // Atomic editors may leave an entry temporarily absent, a half-written UTF-8 sequence or a
    // changing directory. Keep the last verified view and do NOT heartbeat it as a fresh snapshot.
    // A later valid tree resumes the same preview; the ordinary Hub age/lease shows stale data.
    preview.waiting = true;
    return;
  }
  if (preview.closed) return;
  if (preview.reportedRevision !== preview.treeRevision) {
    // Never send a previous revision's frame with current source. Source is visible immediately.
    await report(preview, 'reload', { signal });
  }
  if (preview.closed) return;
  if (changed || preview.renderedRevision !== preview.treeRevision || !preview.frame) {
    if (!preview.renderDisabled && (!preview.nextRenderAt || Date.now() >= preview.nextRenderAt)) await renderDraft(preview, signal);
  }
  if (preview.closed) return;
  if (preview.frame && preview.reportedWithFrame !== true) {
    await report(preview, 'snapshot', { frame: preview.frame, signal });
  } else if (!preview.frame && preview.reportedWithFrame === true) {
    // A disconnected/failed renderer is no longer a current actual frame.
    await report(preview, 'snapshot', { signal });
  } else if (Date.now() - preview.reportedAt >= heartbeatMs) {
    // With no content change, heartbeat reuses the real frame captured for this exact saved
    // revision. This is a saved-file draft preview, not an autonomous browser interaction loop.
    await report(preview, 'idle', { signal, frame: preview.frame ?? null });
  }
}

function startDraftPolling(preview, intervalMs, heartbeatMs) {
  const key = preview.draftKey;
  preview.timer = setInterval(() => {
    if (preview.closed || pending.has(key)) return;
    void serialize(key, async () => {
      if (preview.closed) return;
      try { await syncDraft(preview, preview.abort.signal, heartbeatMs); }
      catch { /* A failed report or transient tree read is never represented as new content. */ }
    });
  }, intervalMs);
  preview.timer.unref?.();
}

async function openDraft(bridge, binding, request, { launchEngine, signal, draftIntervalMs, heartbeatMs }) {
  cancelled(signal);
  const draftKey = keyForDraft(binding, request.root, request.entry);
  const previous = drafts.get(draftKey);
  if (previous && !previous.closed) await closePreview(previous, signal).catch(() => {});
  if (activeDrafts(binding).length >= MAX_DRAFTS_PER_ROUTE)
    throw invalid('当前会话打开的网页草稿过多，请先关闭不再编辑的一项。');
  const preview = { ...request, kind: 'web-draft', draftKey, id: randomUUID(), binding, bridge,
    launchEngine, sequence: 0, closed: false, abort: new AbortController(), reportedAt: 0,
    reportedRevision: null, reportedWithFrame: false, frame: null, renderedRevision: null, renderError: null };
  const scopedSignal = signal ? AbortSignal.any([signal, preview.abort.signal]) : preview.abort.signal;
  preview.origin = `https://preview-${preview.id}.harnesshub.invalid`;
  opening.add(preview);
  try {
    refreshDraftTree(preview, await collectTree(preview, binding.cfg, scopedSignal));
    // Publish the verified source first, even when the optional browser is not installed.
    let receipt = await report(preview, 'open', { signal: scopedSignal });
    cancelled(scopedSignal);
    drafts.set(draftKey, preview);
    const frame = await renderDraft(preview, scopedSignal);
    if (frame && !preview.closed) {
      try { receipt = await report(preview, 'snapshot', { signal: scopedSignal, frame }); }
      catch (error) {
        cancelled(scopedSignal);
        // Source publication was confirmed. Keep it live and retry delivery rather than falsely
        // confirming that a rendered frame has reached the Hub.
        preview.renderError = {
          code: error.code ?? 'BROWSER_PREVIEW_REPORT_FAILED',
          message: msg('真实画面已捕获，Hub 尚未确认接收。', 'Live frame captured; Hub has not confirmed receipt yet.'),
        };
      }
    }
    cancelled(scopedSignal);
    startDraftPolling(preview, draftIntervalMs, heartbeatMs);
    return { ...receipt, action: 'open', rendered: preview.reportedWithFrame === true, render_error: preview.renderError ?? null,
      sequence: preview.reportedWithFrame ? preview.sequence : receipt.sequence };
  } catch (error) {
    await closePreview(preview).catch(() => {});
    cancelled(signal);
    if (error instanceof BrowserPreviewError || /^WEB_ARTIFACT_[A-Z_]+$/.test(error?.code ?? '')) throw error;
    throw unavailable('无法打开经过验证的网页草稿。');
  } finally { opening.delete(preview); }
}

/** A successful publication withdraws only the draft for this exact bound source tree/entry. */
export async function closeWebDraftForArtifact(bridge, { root, entry } = {}) {
  let binding;
  try { binding = routeBinding(bridge, true); } catch { return false; }
  if (!(root === '.' || validWebArtifactPath(root)) || !validWebArtifactPath(entry)) return false;
  const draftKey = keyForDraft(binding, root, entry);
  // It may be sending the first source while the isolated engine is still launching.
  const starting = [...opening].find(preview => preview.draftKey === draftKey && !preview.closed);
  const matching = starting ?? drafts.get(draftKey);
  if (matching && !matching.closed) {
    matching.bridge = bridge;
    await closePreview(matching);
    return true;
  }
  return await serialize(draftKey, async () => {
    const preview = drafts.get(draftKey);
    if (!preview || preview.closed) return false;
    preview.bridge = bridge;
    await closePreview(preview);
    return true;
  });
}

/** The only model-callable actions; no generic Playwright API, eval, URL navigation or shell. */
export async function callBrowserPreviewTool(bridge, name, args, { signal, launchEngine = launchBrowserPreviewEngine,
  idleIntervalMs = IDLE_INTERVAL_MS, heartbeatMs = HEARTBEAT_MS, draftIntervalMs = DRAFT_INTERVAL_MS,
  webSocketFactory } = {}) {
  const webDraft = isWebDraftTool(name);
  if (!isBrowserPreviewTool(name) && !webDraft) throw invalid('未知浏览器预览工具。');
  cancelled(signal);
  const binding = routeBinding(bridge, webDraft), request = parseAction(name, args);
  if (webDraft) {
    if (name === 'web_draft_open') return await serialize(keyForDraft(binding, request.root, request.entry),
      () => openDraft(bridge, binding, request, { launchEngine, signal, draftIntervalMs, heartbeatMs }));
    const preview = activeDrafts(binding).find(preview => preview.id === request.preview_id);
    if (!preview) throw noPreview();
    preview.bridge = bridge;
    // Abort an in-flight render promptly; close reports have a later monotonic sequence.
    return await closePreview(preview, signal);
  }
  return await serialize(binding.key, async () => {
    cancelled(signal);
    if (name === 'browser_open') return await openPreview(bridge, binding, request,
      { launchEngine, signal, idleIntervalMs, heartbeatMs, webSocketFactory });
    const preview = installed.get(binding.key);
    if (!preview || preview.closed || preview.id !== request.preview_id) throw noPreview();
    preview.bridge = bridge;
    if (name === 'browser_close') return await closePreview(preview, signal);
    const action = name.slice('browser_'.length);
    const scopedSignal = signal ? AbortSignal.any([signal, preview.abort.signal]) : preview.abort.signal;
    try {
      // The action and its confirmation frame are one page-locked unit: a concurrent settings
      // resize can never land between the click and the screenshot.
      const captured = await withPreviewPage(preview, async () => {
        if (name !== 'browser_reload') await checkDocument(preview);
        switch (name) {
          case 'browser_click':
            if (request.selector) await preview.page.locator(request.selector).click({ timeout: ACTION_TIMEOUT_MS });
            else {
              const viewport = preview.viewport ?? { width: WIDTH, height: HEIGHT };
              await preview.page.mouse.click(Math.round(request.x * viewport.width / WIDTH),
                Math.round(request.y * viewport.height / HEIGHT));
            }
            break;
          case 'browser_fill': await preview.page.locator(request.selector).fill(request.value, { timeout: ACTION_TIMEOUT_MS }); break;
          case 'browser_scroll': {
            const viewport = preview.viewport ?? { width: WIDTH, height: HEIGHT };
            await preview.page.mouse.wheel(Math.round(request.delta_x * viewport.width / WIDTH),
              Math.round(request.delta_y * viewport.height / HEIGHT));
            break;
          }
          case 'browser_reload':
            await snapshotTree(preview, binding.cfg, scopedSignal);
            await navigateEntry(preview);
            break;
          case 'browser_snapshot': break;
        }
        return { frame: await captureFrame(preview, scopedSignal), viewport: { ...preview.viewport } };
      });
      return await report(preview, action, { frame: captured.frame, viewport: captured.viewport, signal: scopedSignal });
    } catch (error) {
      cancelled(scopedSignal);
      if (error instanceof BrowserPreviewError || /^WEB_ARTIFACT_[A-Z_]+$/.test(error?.code ?? '')) throw error;
      // Playwright can surface the blocked navigation as a locator error; restore before returning.
      if (!allowedDocument(preview)) await withPreviewPage(preview, () => checkDocument(preview));
      throw new BrowserPreviewError('BROWSER_PREVIEW_ACTION_FAILED', '浏览器操作未完成；请确认本地页面上的目标仍可用。');
    }
  });
}

/** Called by the owning MCP server on EOF/shutdown. Never leaves an idle timer or browser alive. */
export async function closeBrowserPreviews() {
  await Promise.allSettled([...new Set([...installed.values(), ...drafts.values(), ...opening])].map(preview => closePreview(preview)));
}
