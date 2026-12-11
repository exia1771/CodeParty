// Receiver-owned, optional browser for an explicitly selected local web project. All page
// resources come from a validated in-memory artifact at a synthetic origin; no URL supplied by
// a model is ever navigated and no real user's browser, profile or debugging endpoint is used.
import { createHash, randomUUID } from 'node:crypto';
import { lookup as dnsLookup } from 'node:dns/promises';
import { existsSync, readFileSync } from 'node:fs';
import { isIP } from 'node:net';
import { createRequire } from 'node:module';
import path from 'node:path';
import { packWebArtifact, validWebArtifactPath } from './web-artifacts.mjs';
import { msg } from './locale.mjs';
import { BrowserPreviewStream, DEFAULT_STREAM_SETTINGS, MAX_FRAME_BYTES, jpegQualityFor, qualityLadder } from './browser-frame-stream.mjs';
import { PreviewControl } from './browser-control.mjs';
import { SitePolicyError, isPrivateHost, navigationAllowed, normalizeSiteAuthorizations, reportEntry, resourceAllowed, validateSiteTarget } from './browser-sites.mjs';
import { authorizeBrowserLoginFill, prepareBrowserLogin } from './browser-login.mjs';

const WIDTH = 1280, HEIGHT = 720;
const IDLE_INTERVAL_MS = 5000, HEARTBEAT_MS = 20000;
const DRAFT_INTERVAL_MS = 1500, MAX_DRAFT_SOURCE_BYTES = 64 * 1024;
const MAX_DRAFTS_PER_ROUTE = 4;
const MAX_SITE_TABS = 4;
// Controlled tabs use one independently guarded browser/context per page, not native
// popup adoption or multiple primary targets in the original guard's browser.
// The controlled-link candidate only; each renderer must still establish its own guard.
export const CONTROLLED_SITE_TABS_AVAILABLE = true;
const SITE_TABS_ENABLED_BY_DEFAULT = true;
const SITE_TABS_REGISTERED = SITE_TABS_ENABLED_BY_DEFAULT && CONTROLLED_SITE_TABS_AVAILABLE;
const ACTION_TIMEOUT_MS = 5000, NAVIGATION_TIMEOUT_MS = 10000, REPORT_TIMEOUT_MS = 5000;
const DNS_TTL_MS = 60000;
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
const tabRef = SITE_TABS_REGISTERED ? {
  tab_id: string('Active tab ID returned by browser_observe/snapshot; required for writes when tabs are enabled.'),
  epoch: integer(1, 0xffffffff) } : {};
const BROWSER_TAB_TOOL = { name: 'browser_tab', description: 'List, select or close approved site tabs in one preview; select/close require the observed tab ID and epoch. See tool_help("browser").',
  inputSchema: schema({ preview_id: previewId, action: { type: 'string', enum: ['list', 'select', 'close'] },
    tab_id: string('Target tab ID.'), epoch: integer(1, 0xffffffff) }, ['preview_id', 'action']) };

export const BROWSER_PREVIEW_TOOLS = [
  { name: 'browser_open', description: 'Open an isolated browser for a selected local HTML project and report its frame; not for arbitrary URLs.',
    inputSchema: schema({ root: string('Workspace-relative POSIX directory; "." explicitly selects the workspace root.'),
      entry: string('HTML/HTM path relative to root.'), title: string('Short human-readable preview title.') }, ['root', 'entry', 'title']) },
  { name: 'browser_snapshot', description: 'Capture and report the current rendered page frame.', inputSchema: schema({ preview_id: previewId }, ['preview_id']) },
  { name: 'browser_click', description: SITE_TABS_REGISTERED ? 'Click a CSS selector or viewport coordinates on the active page. Use its observed tab_id and epoch when tabs are enabled.'
      : 'Click a CSS selector or viewport coordinates in the currently open local page.',
    inputSchema: schema({ preview_id: previewId, ...tabRef, selector: string('One CSS selector; alternatively use both x and y.'),
      x: integer(0, WIDTH - 1), y: integer(0, HEIGHT - 1) }, ['preview_id']) },
  { name: 'browser_fill', description: 'Fill one input on the active page using a CSS selector.',
    inputSchema: schema({ preview_id: previewId, ...tabRef, selector: string('One CSS selector.'), value: string('Input text; up to 2000 characters.') }, ['preview_id', 'selector', 'value']) },
  { name: 'browser_scroll', description: 'Scroll the active page by bounded viewport deltas.',
    inputSchema: schema({ preview_id: previewId, ...tabRef, delta_x: integer(-2000, 2000), delta_y: integer(-2000, 2000) }, ['preview_id', 'delta_x', 'delta_y']) },
  { name: 'browser_reload', description: 'Reload the active approved site tab, or refresh the selected local HTML project.',
    inputSchema: schema({ preview_id: previewId, ...tabRef }, ['preview_id']) },
  { name: 'browser_close', description: 'Close the isolated browser and remove its live preview.',
    inputSchema: schema({ preview_id: previewId }, ['preview_id']) },
  { name: 'browser_open_site', description: 'Open a site the user approved for this session; needs the Browser Interactive capability and fails closed without a trusted authorization set.',
    inputSchema: schema({ url: string('Absolute HTTPS URL inside an approved site origin (or the loopback test origin).'),
      title: string('Short human-readable preview title.') }, ['url', 'title']) },
  { name: 'browser_observe', description: 'List actionable elements on the current page with stable selectors and bounds.',
    inputSchema: schema({ preview_id: previewId }, ['preview_id']) },
  ...(SITE_TABS_REGISTERED ? [BROWSER_TAB_TOOL] : []),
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
  if (name === 'browser_open_site') {
    exactArgs(args, ['url', 'title']);
    if (typeof args.title !== 'string' || !args.title.trim() || args.title.length > 200 || /\p{Cc}/u.test(args.title))
      throw invalid('请提供站点标题。');
    return { url: args.url, title: args.title.trim() };
  }
  if (name === 'browser_open' || name === 'web_draft_open') {
    exactArgs(args, ['root', 'entry', 'title']);
    if (!(args.root === '.' || validWebArtifactPath(args.root)) || !validWebArtifactPath(args.entry) || !/\.html?$/i.test(args.entry)
      || typeof args.title !== 'string' || !args.title.trim() || args.title.length > 200 || /\p{Cc}/u.test(args.title))
      throw invalid('请选择工作区内相对目录、HTML 入口和标题。');
    return { root: args.root, entry: args.entry, title: args.title.trim() };
  }
  if (!uuid(args?.preview_id)) throw invalid('preview_id 必须为当前打开的浏览器 UUID。');
  const request = { preview_id: args.preview_id.toLowerCase() };
  const readTabRef = () => {
    if (args.tab_id == null && args.epoch == null) return {};
    if (!uuid(args.tab_id) || !boundedInteger(args.epoch, 1, 0xffffffff)) throw invalid('tab_id and epoch must identify the observed tab state.');
    return { tab_id: args.tab_id.toLowerCase(), epoch: args.epoch };
  };
  switch (name) {
    case 'browser_click': {
      exactArgs(args, ['preview_id', 'selector', 'x', 'y', 'tab_id', 'epoch']);
      const tab = readTabRef();
      if (args.selector != null) {
        if (args.x != null || args.y != null) throw invalid('CSS 选择器或坐标只能二选一。');
        return { ...request, ...tab, selector: selectorOf(args.selector) };
      }
      if (!boundedInteger(args.x, 0, WIDTH - 1) || !boundedInteger(args.y, 0, HEIGHT - 1))
        throw invalid('点击坐标必须在浏览器可见视口内。');
      return { ...request, ...tab, x: args.x, y: args.y };
    }
    case 'browser_fill':
      exactArgs(args, ['preview_id', 'selector', 'value', 'tab_id', 'epoch']);
      if (typeof args.value !== 'string' || args.value.length > 2000 || args.value.includes('\0')) throw invalid('输入文本不得超过 2000 字符。');
      return { ...request, ...readTabRef(), selector: selectorOf(args.selector), value: args.value };
    case 'browser_scroll':
      exactArgs(args, ['preview_id', 'delta_x', 'delta_y', 'tab_id', 'epoch']);
      if (!boundedInteger(args.delta_x, -2000, 2000) || !boundedInteger(args.delta_y, -2000, 2000))
        throw invalid('滚动距离必须为 -2000 至 2000 的整数。');
      return { ...request, ...readTabRef(), delta_x: args.delta_x, delta_y: args.delta_y };
    case 'browser_tab': {
      exactArgs(args, ['preview_id', 'action', 'tab_id', 'epoch']);
      if (args.action === 'list' && args.tab_id == null && args.epoch == null) return { ...request, action: args.action };
      if (['select', 'close'].includes(args.action) && args.tab_id != null && args.epoch != null)
        return { ...request, action: args.action, ...readTabRef() };
      throw invalid('Choose list, or select/close with the observed tab ID and epoch.');
    }
    case 'browser_reload':
      exactArgs(args, ['preview_id', 'tab_id', 'epoch']);
      return { ...request, ...readTabRef() };
    case 'browser_snapshot':
    case 'browser_observe':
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
          '--disable-sync', '--no-pings', '--force-webrtc-ip-handling-policy=disable_non_proxied_udp',
          '--disable-features=BackForwardCache,Prerender2', '--disable-quic'] });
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

/** True only when the request demonstrably belongs to this preview's primary page. */
function requestBelongsToPrimaryPage(preview, request) {
  if (typeof request?.frame !== 'function') return typeof preview.page?.frames !== 'function';
  try {
    const frame = request.frame();
    if (!frame || typeof frame.page !== 'function') return false;
    return frame.page() === preview.page;
  } catch { return false; }
}

/** Only explicit files in this immutable, verified page tree can satisfy a request. */
async function serveArtifact(preview, route) {
  try {
    const request = route.request();
    if (preview.closed || !requestBelongsToPrimaryPage(preview, request)) {
      await route.abort('blockedbyclient').catch(() => {});
      return;
    }
    const name = servedPath(preview.origin, request.url());
    const bytes = name && preview.files.get(name);
    const method = request.method();
    if (!bytes || !['GET', 'HEAD'].includes(method) || request.isNavigationRequest() && !/\.html?$/i.test(name)) {
      await route.abort('blockedbyclient').catch(() => {});
      return;
    }
    await route.fulfill({ status: 200, contentType: MIME_TYPES.get(path.posix.extname(name).toLowerCase()) ?? 'application/octet-stream',
      headers: PREVIEW_HEADERS, body: method === 'HEAD' ? Buffer.alloc(0) : bytes }).catch(() => {});
  } catch {
    await route.abort('blockedbyclient').catch(() => {});
  }
}

function originOfHttpUrl(raw) {
  if (typeof raw !== 'string' || !/^https?:/i.test(raw)) return null;
  try { return new URL(raw).origin; } catch { return null; }
}

function headerValue(headers, name) {
  if (!headers || typeof headers !== 'object') return '';
  const target = name.toLowerCase();
  for (const [key, value] of Object.entries(headers)) {
    if (key.toLowerCase() === target && typeof value === 'string') return value.trim().toLowerCase();
  }
  return '';
}

const DOCUMENT_FETCH_DESTS = new Set(['document', 'iframe', 'frame', 'fencedframe', 'object', 'embed']);

/** Classify a CDP Fetch.requestPaused event conservatively: unknown/missing types fail closed as documents. */
function isDocumentFetchEvent(evt) {
  const resourceType = evt?.resourceType;
  if (!resourceType || resourceType === 'Document' || resourceType === 'Object') return true;
  const dest = headerValue(evt?.request?.headers, 'sec-fetch-dest');
  if (DOCUMENT_FETCH_DESTS.has(dest)) return true;
  return headerValue(evt?.request?.headers, 'sec-fetch-mode') === 'navigate';
}

function siteOptionsOf(preview) {
  return { allowLoopback: preview.allowLoopback === true, testOrigins: preview.testOrigins ?? [] };
}

/**
 * Every request of an external page is checked: documents per hop stay on approved sites,
 * subresources stay public-only.
 *
 * Hostname classification is not a network boundary by itself: a public-looking name can resolve to
 * a loopback/LAN address (including DNS rebinding). Resolve before continuing and fail closed when
 * any answer is private. The browser still performs its own lookup afterwards, so this narrows the
 * window rather than making the destination provable; the documented residual risk stays honest.
 */
async function destinationIsPublic(preview, rawUrl, { bypassCache = false } = {}) {
  let parsed;
  try { parsed = new URL(rawUrl); } catch { return false; }
  if (preview.allowLoopback && (preview.testOrigins ?? []).includes(parsed.origin)) return true;
  const host = parsed.hostname.replace(/^\[|\]$/g, '');
  if (!host || isPrivateHost(host)) return false;
  if (isIP(host)) return true; // already verified non-private above (including IPv4-mapped IPv6)
  const cache = preview.dnsCache ??= new Map();
  if (!bypassCache) {
    const cached = cache.get(host);
    if (cached && Date.now() - cached.at < DNS_TTL_MS) return cached.public;
  }
  let recorded;
  try {
    const resolver = preview.resolver ?? (name => dnsLookup(name, { all: true }));
    const answers = await resolver(host);
    const addresses = (Array.isArray(answers) ? answers : [answers])
      .map(item => typeof item === 'string' ? item : item?.address).filter(value => typeof value === 'string' && value);
    recorded = addresses.length > 0 && addresses.every(address => !isPrivateHost(address));
  } catch { recorded = false; }
  cache.set(host, { at: Date.now(), public: recorded });
  return recorded;
}

/**
 * Re-read the bound authorization set. Concurrent callers coalesce on one in-flight fetch; new
 * document navigations and revocation polling pass `force: true` so revocations take effect
 * immediately and unverified fetches fail closed.
 */
async function refreshSiteAuthorizations(preview, { force = false } = {}) {
  // Independently isolated renderers share one route/authorization lifecycle.
  preview = preview.ownerPreview ?? preview;
  if (preview.revoked) return { ok: false, revoked: true };
  if (typeof preview.siteSource !== 'function') return { ok: true, revoked: false };
  const now = Date.now();
  if (!force) {
    if (preview.sitesRefreshPromise) return await preview.sitesRefreshPromise;
    if (now - (preview.sitesFetchedAt ?? 0) < 2000) return { ok: true, revoked: false };
  } else if (preview.sitesRefreshPromise) {
    await preview.sitesRefreshPromise.catch(() => {});
    if (preview.revoked) return { ok: false, revoked: true };
  }
  const run = (async () => {
    try {
      const view = await preview.siteSource();
      const raw = Array.isArray(view) ? view : view?.sites;
      const revision = Number.isSafeInteger(view?.revision) ? view.revision : null;
      // An older fetch never overwrites a newer revocation/re-grant.
      if (revision != null && preview.sitesRevision != null && revision < preview.sitesRevision) {
        return { ok: true, revoked: Boolean(preview.revoked) };
      }
      const sites = normalizeSiteAuthorizations(raw, siteOptionsOf(preview));
      if (revision != null) preview.sitesRevision = revision;
      preview.sitesFetchedAt = Date.now();
      if (sites.length) {
        preview.authorizations = sites;
        return { ok: true, revoked: false };
      }
      preview.authorizations = [];
      preview.revoked = true;
      return { ok: false, revoked: true };
    } catch (error) {
      // Loss of token, lease, membership or branch is an authorization revocation, not a retryable blip.
      if ([401, 403, 404, 409, 410].includes(error?.status)) {
        preview.authorizations = [];
        preview.revoked = true;
        return { ok: false, revoked: true };
      }
      return { ok: false, revoked: false };
    }
  })();
  preview.sitesRefreshPromise = run;
  try { return await run; }
  finally { if (preview.sitesRefreshPromise === run) preview.sitesRefreshPromise = null; }
}

/** Single authoritative policy decision shared by Browser CDP Fetch and Playwright context.route. */
async function evaluateExternalRequest(preview, { url, isDocument, frameBelongsToPrimary, documentOrigin }) {
  if (preview.closed || preview.ownerPreview?.closed || preview.revoked) return { allowed: false, revoked: true, isDocument, ownFrame: frameBelongsToPrimary };
  if (!frameBelongsToPrimary) return { allowed: false, revoked: false, isDocument, ownFrame: false };
  const options = siteOptionsOf(preview);
  const refresh = await refreshSiteAuthorizations(preview, { force: isDocument });
  const revokedNow = refresh.revoked || (!preview.navigatingEntry && siteDocumentRevoked(preview.ownerPreview ?? preview));
  if (revokedNow) {
    preview.revoked = true;
    preview.authorizations = [];
    void closePreview(preview).catch(() => {});
    return { allowed: false, revoked: true, isDocument, ownFrame: true };
  }
  // Cannot reliably verify the current site grant for a new document navigation: fail closed.
  if (isDocument && !refresh.ok) return { allowed: false, revoked: false, isDocument: true, ownFrame: true };

  let allowed;
  if (isDocument) {
    allowed = navigationAllowed(url, preview.authorizations ?? [], options);
  } else {
    // Subresources must belong to a currently authorized document; never fall back to a stale initial grant.
    const origin = documentOrigin ?? originOfHttpUrl(preview.page?.url());
    const authorization = origin ? (preview.authorizations ?? []).find(site => site.origin === origin) ?? null : null;
    allowed = resourceAllowed(url, authorization, options);
  }
  if (allowed) allowed = await destinationIsPublic(preview, url, { bypassCache: isDocument });
  return { allowed, revoked: false, isDocument, ownFrame: true };
}

async function guardSiteRequest(preview, route) {
  try {
    const request = route.request();
    const url = request.url();
    const isDocument = Boolean(request.isNavigationRequest());
    const frameBelongsToPrimary = requestBelongsToPrimaryPage(preview, request);
    let documentOrigin = null;
    if (!isDocument && frameBelongsToPrimary) {
      try { documentOrigin = originOfHttpUrl(request.frame?.()?.url?.()); } catch { documentOrigin = null; }
    }
    const decision = await evaluateExternalRequest(preview, { url, isDocument, frameBelongsToPrimary, documentOrigin });
    if (!decision.allowed) {
      if (!decision.revoked) {
        preview.blockedRequests = (preview.blockedRequests ?? 0) + 1;
        if (decision.isDocument && decision.ownFrame) preview.stream?.notifyNavigationBlocked('navigation_blocked');
      }
      await route.abort(decision.isDocument ? 'aborted' : 'blockedbyclient').catch(() => {});
      return;
    }
    await route.continue().catch(() => {});
  } catch {
    await route.abort('blockedbyclient').catch(() => {});
  }
}

async function guardSiteFetch(preview, browserCdp, evt) {
  const requestId = evt?.requestId;
  if (!requestId) return;
  try {
    const url = evt.request?.url ?? '';
    const isDocument = isDocumentFetchEvent(evt);
    const frameId = evt.frameId ?? null;
    const frameBelongsToPrimary = Boolean(frameId)
      && !preview.blockedTargetIds?.has(frameId)
      && Boolean(preview.allowedFrameIds?.has(frameId));
    const documentOrigin = !isDocument && frameBelongsToPrimary
      ? (preview.frameOrigins?.get(frameId) ?? (frameId === preview.primaryFrameId ? originOfHttpUrl(preview.page?.url()) : null))
      : null;
    const decision = await evaluateExternalRequest(preview, { url, isDocument, frameBelongsToPrimary, documentOrigin });
    if (!decision.allowed) {
      if (!decision.revoked) {
        preview.blockedRequests = (preview.blockedRequests ?? 0) + 1;
        if (decision.isDocument && decision.ownFrame) preview.stream?.notifyNavigationBlocked('navigation_blocked');
      }
      await browserCdp.send('Fetch.failRequest', { requestId, errorReason: decision.isDocument ? 'Aborted' : 'BlockedByClient' }).catch(() => {});
      return;
    }
    await browserCdp.send('Fetch.continueRequest', { requestId }).catch(() => {});
  } catch {
    await browserCdp.send('Fetch.failRequest', { requestId, errorReason: 'BlockedByClient' }).catch(() => {});
  }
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

function childFrameAllowed(url, authorizations, options) {
  if (!url || url === 'about:blank') return true;
  return navigationAllowed(url, authorizations, options);
}

function allowedDocument(preview) {
  if (preview.activeRenderer) return allowedDocument(preview.activeRenderer);
  if (preview.closed || preview.revoked || !preview.page) return false;
  if (preview.external) {
    const options = siteOptionsOf(preview);
    const authorizations = preview.authorizations ?? [];
    if (!navigationAllowed(preview.page.url(), authorizations, options)) return false;
    if (typeof preview.page.frames === 'function') {
      const mainFrame = typeof preview.page.mainFrame === 'function' ? preview.page.mainFrame() : null;
      for (const frame of preview.page.frames()) {
        if (!frame || frame === mainFrame) continue;
        let frameUrl = '';
        try { frameUrl = frame.url(); } catch { return false; }
        if (!childFrameAllowed(frameUrl, authorizations, options)) return false;
      }
    }
    return true;
  }
  const name = servedPath(preview.origin, preview.page.url());
  return Boolean(name && /\.html?$/i.test(name) && preview.files.has(name));
}

function recoveryUrlFor(preview) {
  if (preview.activeRenderer) return recoveryUrlFor(preview.activeRenderer);
  if (!preview.external) return relativeUrl(preview.origin, preview.entry);
  const options = siteOptionsOf(preview);
  const authorizations = preview.authorizations ?? [];
  if (preview.lastApprovedUrl && navigationAllowed(preview.lastApprovedUrl, authorizations, options))
    return preview.lastApprovedUrl;
  if (preview.targetUrl && navigationAllowed(preview.targetUrl, authorizations, options))
    return preview.targetUrl;
  return null;
}

async function navigateEntry(preview, overrideTarget = null) {
  if (preview.activeRenderer) return navigateEntry(preview.activeRenderer, overrideTarget);
  const target = overrideTarget ?? (preview.external ? recoveryUrlFor(preview) : relativeUrl(preview.origin, preview.entry));
  if (!target) {
    preview.revoked = true;
    void closePreview(preview).catch(() => {});
    throw new BrowserPreviewError('BROWSER_PREVIEW_NAVIGATION_BLOCKED', '当前没有仍获准的站点地址，已关闭浏览器预览。');
  }
  preview.navigatingEntry = true;
  try {
    await preview.page.goto(target, { waitUntil: 'load', timeout: NAVIGATION_TIMEOUT_MS });
  } finally {
    preview.navigatingEntry = false;
  }
  if (!allowedDocument(preview))
    throw new BrowserPreviewError('BROWSER_PREVIEW_NAVIGATION_BLOCKED',
      preview.external ? '目标不在本次会话获准的站点起源内。' : '浏览器只能打开当前选定网页作品内的 HTML 页面。');
  if (preview.external) {
    preview.initialNavigationCommitted = true;
    preview.lastApprovedUrl = preview.page.url();
  }
}

async function checkDocument(preview) {
  if (preview.activeRenderer) return checkDocument(preview.activeRenderer);
  if (allowedDocument(preview)) return;
  if (preview.revoked) {
    void closePreview(preview).catch(() => {});
    throw new BrowserPreviewError('BROWSER_PREVIEW_NAVIGATION_BLOCKED', '站点授权已撤销，已关闭浏览器预览。');
  }
  // A denied link or a script attempting to leave the approved page does not become a shared
  // arbitrary browser tab. Restore the last approved entry (never the attempted destination).
  const safeTarget = recoveryUrlFor(preview);
  if (!safeTarget) {
    preview.revoked = true;
    void closePreview(preview).catch(() => {});
  } else {
    await navigateEntry(preview, safeTarget);
  }
  throw new BrowserPreviewError('BROWSER_PREVIEW_NAVIGATION_BLOCKED',
    preview.external ? '已拦截离开获准站点的导航。' : '已拦截离开选定网页作品的导航。');
}

function scheduleDocumentEnforcement(preview) {
  if (preview.activeRenderer) return scheduleDocumentEnforcement(preview.activeRenderer);
  if (preview.closed || preview.enforcingDocument || preview.navigatingEntry) return;
  preview.enforcingDocument = true;
  void withPreviewPage(preview, async () => {
    try {
      if (preview.closed || preview.navigatingEntry) return;
      if (allowedDocument(preview)) return;
      const safeTarget = preview.revoked ? null : recoveryUrlFor(preview);
      if (!safeTarget) {
        preview.revoked = true;
        await closePreview(preview).catch(() => {});
        return;
      }
      await navigateEntry(preview, safeTarget).catch(async () => {
        preview.revoked = true;
        await closePreview(preview).catch(() => {});
      });
    } finally {
      preview.enforcingDocument = false;
    }
  }).catch(() => { preview.enforcingDocument = false; });
}

async function captureFrame(preview, signal) {
  cancelled(signal);
  await checkDocument(preview);
  for (const quality of preview.qualityLadder ?? qualityLadder(DEFAULT_STREAM_SETTINGS.quality)) {
    cancelled(signal);
    const bytes = await preview.page.screenshot({ type: 'jpeg', quality, scale: 'css', fullPage: false, timeout: ACTION_TIMEOUT_MS });
    if (Buffer.isBuffer(bytes) && bytes.length > 3 && bytes[0] === 0xff && bytes[1] === 0xd8 && bytes.length <= MAX_FRAME_BYTES) {
      preview.lastFrameQuality = quality;
      preview.lastFrameEncoding = 'jpeg';
      return bytes;
    }
  }
  throw new BrowserPreviewError('BROWSER_PREVIEW_FRAME_FAILED', '无法捕获符合大小上限的真实浏览器画面。');
}

function currentSite(preview) {
  preview = preview.activeRenderer ?? preview;
  const candidates = [preview.page?.url(), preview.lastApprovedUrl, preview.targetUrl];
  for (const raw of candidates) {
    if (typeof raw !== 'string' || !/^https?:/i.test(raw)) continue;
    try {
      const url = new URL(raw);
      return { origin: url.origin, entry: reportEntry(url) };
    } catch { /* try next */ }
  }
  return null;
}

/** Stream frames may be lossless PNG; HTTP snapshots keep the smaller JPEG path. */
async function captureStreamFrame(preview, signal, maxBytes) {
  cancelled(signal);
  await checkDocument(preview);
  if (preview.streamSettings.quality === 'original') {
    cancelled(signal);
    const png = await preview.page.screenshot({ type: 'png', scale: 'css', fullPage: false, timeout: ACTION_TIMEOUT_MS });
    const cap = Number.isSafeInteger(maxBytes) ? maxBytes : MAX_FRAME_BYTES;
    if (Buffer.isBuffer(png) && png.length > 8 && png[0] === 0x89 && png[1] === 0x50 && png[2] === 0x4e && png[3] === 0x47
      && png.length <= cap) {
      preview.lastFrameQuality = 0;
      preview.lastFrameEncoding = 'png';
      return { bytes: png, width: preview.viewport.width, height: preview.viewport.height, encoding: 'png', quality: 0 };
    }
  }
  const bytes = await captureFrame(preview, signal);
  return { bytes, width: preview.viewport.width, height: preview.viewport.height,
    encoding: 'jpeg', quality: preview.lastFrameQuality ?? jpegQualityFor(preview.streamSettings.quality) };
}

function reportedResult(preview, action, state = 'open', frame = true, viewport = null, snapshot = null) {
  viewport = viewport ?? preview.viewport ?? { width: WIDTH, height: HEIGHT };
  const tabs = snapshot?.tabs;
  return { preview_id: preview.id, state, sequence: preview.sequence, title: preview.title, entry: snapshot?.site?.entry ?? preview.entry,
    ...(tabs ? { epoch: tabs.epoch, active_tab_id: tabs.active_tab_id, tabs: tabs.tabs } : {}),
    action, reported: true, ...(frame ? { width: viewport.width, height: viewport.height } : {}),
    ...(preview.kind === 'web-draft' ? { kind: preview.kind,
      ...(state === 'open' ? { rendered: frame, source_truncated: preview.source.source_truncated, render_error: preview.renderError ?? null } : {}) } : {}) };
}

async function report(preview, action, { signal, frame = null, closed = false, viewport, snapshot } = {}) {
  cancelled(signal);
  const webDraft = preview.kind === 'web-draft';
  if (!closed && !webDraft && !frame) throw invalid('普通浏览器预览需要真实画面。');
  const size = viewport ?? preview.viewport ?? { width: WIDTH, height: HEIGHT };
  const site = preview.external ? snapshot?.site ?? currentSite(preview) : null;
  const body = { ...preview.binding.identity, preview_id: preview.id, state: closed ? 'closed' : 'open',
    sequence: ++preview.sequence, title: preview.title, entry: site?.entry ?? preview.entry, action,
    ...(site ? { site_origin: site.origin } : {}),
    ...(!closed && snapshot?.tabs ? { tab_epoch: snapshot.tabs.epoch } : {}),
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
  return reportedResult(preview, action, closed ? 'closed' : 'open', !closed && Boolean(frame), viewport, snapshot);
}

async function captureAndReport(preview, action, signal, heartbeatMs = HEARTBEAT_MS) {
  const captured = await withPreviewPage(preview, () => capturePageSnapshot(preview, async () => ({
    frame: await captureFrame(preview, signal),
    viewport: { ...(preview.viewport ?? { width: WIDTH, height: HEIGHT }) },
  })));
  if (action === 'idle' && Date.now() - preview.reportedAt < heartbeatMs
    && createHash('sha256').update(captured.frame).digest('hex') === preview.reportedHash) return null;
  return await report(preview, action, { frame: captured.frame, viewport: captured.viewport, signal, snapshot: captured });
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
  if (preview.revokeTimer) { clearInterval(preview.revokeTimer); preview.revokeTimer = null; }
  preview.abort.abort();
  if (installed.get(preview.binding.key) === preview) installed.delete(preview.binding.key);
  if (preview.draftKey && drafts.get(preview.draftKey) === preview) drafts.delete(preview.draftKey);
  if (preview.renderers) {
    const renderers = [...preview.renderers];
    preview.renderers.clear();
    preview.tabs?.clear();
    preview.activeRenderer = null;
    preview.page = null;
    await Promise.allSettled(renderers.map(renderer => disposeOwnedRenderer(renderer)));
  } else await disposeRenderer(preview);
  if (preview.kind === 'web-draft') {
    preview.frame = null;
    preview.source = null;
    preview.files = new Map();
  }
}

async function disposeRenderer(preview) {
  const pageCdp = preview.pageCdp, browserCdp = preview.browserCdp;
  const context = preview.context, browser = preview.browser;
  preview.pageCdp = null; preview.browserCdp = null;
  preview.context = null; preview.browser = null; preview.page = null;
  // Close the isolated browser while the guard still owns its interception channel.
  await context?.close().catch(() => {});
  await browser?.close().catch(() => {});
  await pageCdp?.detach?.().catch(() => {});
  await browserCdp?.detach?.().catch(() => {});
}

async function closePreview(preview, signal) {
  if (preview.ownerPreview) return closePreview(preview.ownerPreview, signal);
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

const safeTabTitle = value => typeof value === 'string'
  ? value.replace(/\p{Cc}/gu, ' ').replace(/\s+/g, ' ').trim().slice(0, 160) : '';

function siteOfPage(preview, page) {
  try {
    const url = page.url();
    if (!navigationAllowed(url, preview.authorizations ?? [], {
      allowLoopback: preview.allowLoopback, testOrigins: preview.testOrigins })) return null;
    const parsed = new URL(url);
    return { origin: parsed.origin, entry: reportEntry(parsed) };
  } catch { return null; }
}

function tabState(preview) {
  const active = preview.tabs?.get(preview.page), site = siteOfPage(preview, preview.page);
  if (!preview.tabEverNegotiated || !active || active.closed || !site || !allowedDocument(active.renderer)) return null;
  return { type: 'tabs_state', epoch: preview.tabEpoch, active_tab_id: active.id,
    // Native close may arrive while a capture holds the mutex. Keep the last committed
    // membership until removeSiteTab removes it and advances the epoch under that mutex.
    tabs: [...preview.tabs.values()].map(tab => ({ tab_id: tab.id, title: tab.title || 'Tab' })),
    site_origin: site.origin, entry: site.entry };
}

/** Only mutate the selected page while holding the shared capture/control mutex. */
function changeTabEpoch(preview) {
  preview.tabEpoch += 1;
  preview.pageGeneration = (preview.pageGeneration ?? 0) + 1;
  preview.loginPrepared = null;
  preview.reportedHash = null;
}

function queueTabSync(preview) {
  if (!preview.tabEverNegotiated || preview.closed || preview.tabSyncPending) return;
  preview.tabSyncPending = true;
  void withPreviewPage(preview, async () => {
    preview.tabSyncPending = false;
    if (!preview.closed) await syncTabs(preview);
  }).catch(() => {});
}

async function releaseTabInputs(preview, page) {
  for (const release of preview.control?.drainHeldInputs?.() ?? [])
    await releaseInput(preview, release, page).catch(() => {});
}

/** Capture/title publication, and native navigation that occurred during an input, meet here. */
async function syncTabs(preview, force = false) {
  if (!preview.tabEverNegotiated || preview.closed) return null;
  if (preview.tabReleasePage) {
    const page = preview.tabReleasePage;
    preview.tabReleasePage = null;
    await releaseTabInputs(preview, page);
  }
  for (const tab of preview.tabs.values()) {
    if (tab.closed || !tab.dirty) continue;
    tab.dirty = false;
    const site = allowedDocument(tab.renderer) ? siteOfPage(preview, tab.page) : null;
    // The native title is optional display metadata, never a URL or authorization source.
    tab.title = site ? safeTabTitle(await tab.page.title?.().catch(() => '') ?? '')
      || safeTabTitle(site.entry) || 'Tab' : 'Tab';
  }
  const state = tabState(preview);
  if (!state || !preview.tabNegotiated) return state;
  const signature = JSON.stringify(state);
  if (force || preview.lastTabSignature !== signature) {
    if (!preview.stream?.notifyTabsState(state)) return null;
    preview.lastTabSignature = signature;
  }
  return state;
}

/** The site/epoch in a report or stream packet describes the same page as its image. */
async function capturePageSnapshot(preview, capture) {
  if (!preview.tabEverNegotiated) return capture();
  await syncTabs(preview);
  const page = preview.page, epoch = preview.tabEverNegotiated ? preview.tabEpoch : null;
  const result = await capture();
  const tabs = await syncTabs(preview);
  if (preview.closed || preview.page !== page || (epoch !== null && preview.tabEpoch !== epoch))
    throw new BrowserPreviewError('BROWSER_PREVIEW_FRAME_FAILED', 'Tab changed during capture; observe the current page again.');
  if (epoch !== null && !tabs) throw tabError('tabs_unavailable');
  return { ...result, tabs, ...(preview.external ? { site: currentSite(preview) } : {}), ...(tabs ? { epoch: tabs.epoch } : {}) };
}

function observeSiteDocument(preview, tab, loader) {
  if (preview.closed || tab.closed) return;
  if (loader != null && tab.loaderId === loader) return;
  tab.loaderId = loader;
  tab.dirty = true;
  if (preview.activeRenderer === tab.renderer) {
    if (preview.tabEverNegotiated) {
      changeTabEpoch(preview);
      preview.tabReleasePage = tab.page;
    } else {
      preview.pageGeneration = (preview.pageGeneration ?? 0) + 1;
      preview.loginPrepared = null;
    }
  }
  queueTabSync(preview);
}

/** One fixed primary page per isolated renderer. Guard callbacks never follow the active tab alias. */
async function createGuardedTab(owner, target, signal, beforeNavigate = null) {
  const renderer = { ownerPreview: owner, kind: 'site', external: true, closed: false,
    targetUrl: target.url, lastApprovedUrl: target.url, initialNavigationCommitted: false,
    allowLoopback: owner.allowLoopback, testOrigins: owner.testOrigins, resolver: owner.resolver,
    withPage: owner.withPage,
    get viewport() { return owner.viewport; },
    get stream() { return owner.stream; },
    get authorizations() { return owner.authorizations; },
    set authorizations(value) { owner.authorizations = value; },
    get revoked() { return owner.revoked; },
    set revoked(value) { owner.revoked = value; },
    get blockedRequests() { return owner.blockedRequests; },
    set blockedRequests(value) { owner.blockedRequests = value; } };
  const tab = { id: randomUUID(), renderer, page: null, title: '', dirty: true, closed: false, loaderId: null, trusted: false };
  renderer.onDocumentChanged = loader => observeSiteDocument(owner, tab, loader);
  renderer.onNativeClose = () => {
    if (renderer.closed || owner.closed) return;
    renderer.closed = true;
    tab.closed = true;
    if (owner.tabs.has(tab.page)) void withPreviewPage(owner, () => removeSiteTab(owner, tab)).catch(() => closePreview(owner).catch(() => {}));
  };
  owner.renderers.add(renderer); // Includes pending launches, so preview shutdown disposes them too.
  try {
    await initializeRenderer(renderer, owner.launchEngine, signal);
    if (renderer.closed || owner.closed || !renderer.documentIdentityTrusted) throw tabError('page_unavailable');
    if (beforeNavigate) await beforeNavigate();
    await navigateEntry(renderer);
    cancelled(signal);
    if (renderer.closed || owner.closed || !renderer.initialNavigationCommitted || !renderer.documentLoaderId
      || !allowedDocument(renderer)) throw tabError('page_unavailable');
    tab.page = renderer.page;
    tab.loaderId = renderer.documentLoaderId;
    tab.trusted = true;
    tab.page.on('load', () => { tab.dirty = true; queueTabSync(owner); });
    return tab;
  } catch (error) {
    await disposeOwnedRenderer(renderer);
    throw error;
  }
}

async function disposeOwnedRenderer(renderer) {
  renderer.closed = true;
  renderer.ownerPreview.renderers?.delete(renderer);
  await disposeRenderer(renderer);
}

async function activateSiteTab(preview, tab, sourceStillCurrent = null) {
  const refresh = await refreshSiteAuthorizations(preview, { force: true });
  if (refresh.revoked || siteDocumentRevoked(preview)) {
    preview.revoked = true;
    void closePreview(preview).catch(() => {});
    return false;
  }
  if (!refresh.ok || preview.closed || tab.closed || !tab.trusted || !allowedDocument(tab.renderer)
    || (sourceStillCurrent && !sourceStillCurrent())) return false;
  if (preview.page !== tab.page) {
    const oldPage = preview.page;
    // Release held input on the OLD page before the active pointer changes.
    await releaseTabInputs(preview, oldPage);
    if (preview.tabReleasePage === oldPage) preview.tabReleasePage = null;
    await tab.page.setViewportSize(preview.viewport);
    if (preview.closed || tab.closed || !allowedDocument(tab.renderer) || (sourceStillCurrent && !sourceStillCurrent())) return false;
    preview.activeRenderer = tab.renderer;
    preview.page = tab.page;
    changeTabEpoch(preview);
  }
  return true;
}

async function removeSiteTab(preview, tab, sourceStillCurrent = null) {
  if (preview.closed || !preview.tabs?.has(tab.page) || (sourceStillCurrent && !sourceStillCurrent())) return false;
  const wasActive = preview.page === tab.page;
  // Every membership change advances the epoch. Release held input on the current
  // page even when closing a background tab; never deliver it to a replacement.
  await releaseTabInputs(preview, preview.page);
  if (sourceStillCurrent && !sourceStillCurrent()) return false;
  preview.tabs.delete(tab.page);
  tab.closed = true;
  await disposeOwnedRenderer(tab.renderer);
  changeTabEpoch(preview);
  if (!preview.tabs.size) {
    void closePreview(preview).catch(() => {});
    return true;
  }
  if (wasActive) {
    const remaining = [...preview.tabs.values()].reverse();
    let selected = false;
    for (const next of remaining) {
      try { if (await activateSiteTab(preview, next)) { selected = true; break; } } catch { /* try an existing allowed page */ }
    }
    if (!selected) { void closePreview(preview).catch(() => {}); return false; }
  }
  await syncTabs(preview);
  return true;
}

function tabError(reason) {
  return new BrowserPreviewError('BROWSER_TAB_REJECTED', 'The browser tab operation was not applied; observe the current tab state.', { reason });
}

/** Read only the explicit link under this click. Never accept a caller-supplied tab URL,
 * execute a page popup handler, or adopt an unverified native popup. */
async function directNewTabLink(preview, request) {
  const viewport = preview.viewport ?? { width: WIDTH, height: HEIGHT };
  return preview.page.evaluate(({ selector, x, y }) => {
    let node;
    if (selector) {
      try {
        const matches = document.querySelectorAll(selector);
        if (matches.length !== 1) return null;
        node = matches[0];
      } catch { return null; }
    } else node = document.elementFromPoint(x, y);
    const anchor = node?.closest?.('a');
    if (!(anchor instanceof HTMLAnchorElement) || anchor.ownerDocument !== document
      || anchor.getAttribute('target')?.toLowerCase() !== '_blank') return null;
    const rect = anchor.getBoundingClientRect(), style = getComputedStyle(anchor);
    if (!anchor.hasAttribute('href') || anchor.hasAttribute('download') || anchor.hasAttribute('onclick')
      || style.visibility !== 'visible' || style.display === 'none' || rect.width <= 0 || rect.height <= 0)
      return { unsupported: true };
    return { href: anchor.href };
  // parseAction prefixes validated CSS selectors for Playwright; DOM querySelectorAll uses plain CSS.
  }, { selector: request.selector?.slice('css='.length) ?? null, x: Math.round((request.x ?? 0) * viewport.width / WIDTH),
    y: Math.round((request.y ?? 0) * viewport.height / HEIGHT) });
}

/** A positive controlled-link action is a separate guarded navigation, not a native popup.
 * All source checks and the final active-page commit happen under the existing page mutex. */
async function openControlledLink(preview, request, signal) {
  if (!preview.tabNegotiated || !preview.activeRenderer) return false;
  const source = preview.activeRenderer, page = preview.page, epoch = preview.tabEpoch, generation = preview.pageGeneration;
  const link = await directNewTabLink(preview, request);
  if (!link) return false;
  let noticed = false;
  const reject = reason => {
    if (!noticed) { preview.stream?.notifyNavigationBlocked('popup_blocked'); noticed = true; }
    noticed = true;
    throw tabError(reason);
  };
  if (link.unsupported || !link.href) reject('unsupported_link');
  if (preview.tabs.size >= MAX_SITE_TABS) reject('tab_limit');
  const sameSource = () => !preview.closed && preview.tabNegotiated && preview.activeRenderer === source && preview.page === page
    && preview.tabEpoch === epoch && preview.pageGeneration === generation && allowedDocument(source);
  const verifySource = async () => {
    if (!sameSource()) reject('stale_epoch');
    const current = await directNewTabLink(preview, request);
    if (!sameSource() || current?.href !== link.href) reject('stale_epoch');
    const refresh = await refreshSiteAuthorizations(preview, { force: true });
    if (refresh.revoked || siteDocumentRevoked(preview)) {
      preview.revoked = true;
      void closePreview(preview).catch(() => {});
      reject('page_unavailable');
    }
    if (!refresh.ok || !sameSource()) reject('page_unavailable');
    try { return validateSiteTarget(link.href, preview.authorizations, siteOptionsOf(preview)); }
    catch { reject('site_not_allowed'); }
  };
  // Playwright's trial checks the selected link is actionable without executing its click script.
  if (request.selector) await page.locator(request.selector).click({ trial: true, timeout: ACTION_TIMEOUT_MS });
  const target = await verifySource();
  let tab;
  try {
    tab = await createGuardedTab(preview, target, signal, verifySource);
    await verifySource();
    if (!preview.tabNegotiated || !await activateSiteTab(preview, tab, sameSource)) reject('page_unavailable');
    preview.tabs.set(tab.page, tab);
    if (!await syncTabs(preview, true) || !preview.tabNegotiated) {
      void closePreview(preview).catch(() => {});
      reject('tabs_unavailable');
    }
    return true;
  } catch (error) {
    if (tab && !preview.tabs.has(tab.page)) await disposeOwnedRenderer(tab.renderer);
    else if (tab) void closePreview(preview).catch(() => {});
    if (!noticed) preview.stream?.notifyNavigationBlocked('popup_blocked');
    if (error instanceof BrowserPreviewError) throw error;
    reject('page_unavailable');
  }
}

function tabReferenceError(preview, request, { active = false } = {}) {
  if (!preview.tabEverNegotiated) return request.tab_id != null || request.epoch != null ? 'tabs_unavailable' : null;
  if (!preview.tabNegotiated) return 'tabs_unavailable';
  if (request.epoch !== preview.tabEpoch || !uuid(request.tab_id)) return 'stale_epoch';
  if (active && preview.tabs.get(preview.page)?.id !== request.tab_id) return 'stale_epoch';
  return null;
}

async function applyTabAction(preview, request) {
  const reason = tabReferenceError(preview, request);
  if (reason || !preview.tabNegotiated) throw tabError(reason ?? 'tabs_unavailable');
  const tab = [...preview.tabs.values()].find(item => item.id === request.tab_id);
  if (!tab || tab.closed) throw tabError('tab_not_found');
  const sourceStillCurrent = () => !preview.closed && preview.tabNegotiated && preview.tabEpoch === request.epoch;
  if (request.action === 'select') {
    if (!await activateSiteTab(preview, tab, sourceStillCurrent)) throw tabError('stale_epoch');
  } else if (request.action === 'close') {
    if (preview.tabs.size <= 1) throw tabError('last_tab');
    if (!await removeSiteTab(preview, tab, sourceStillCurrent)) throw tabError('stale_epoch');
  } else throw tabError('action_failed');
  const state = await syncTabs(preview, true);
  if (!state) throw tabError('tabs_unavailable');
  return state;
}

function notifyPopupBlocked(preview, fromCdp = false) {
  if (!preview.external) return;
  const owner = preview.ownerPreview ?? preview;
  if (fromCdp) {
    preview.pendingPopupNotices = (preview.pendingPopupNotices ?? 0) + 1;
    owner.popupBlockedCount = (owner.popupBlockedCount ?? 0) + 1;
    preview.stream?.notifyNavigationBlocked('popup_blocked');
    return;
  }
  if ((preview.pendingPopupNotices ?? 0) > 0) {
    preview.pendingPopupNotices -= 1;
    return;
  }
  owner.popupBlockedCount = (owner.popupBlockedCount ?? 0) + 1;
  preview.stream?.notifyNavigationBlocked('popup_blocked');
}

/**
 * External sites require verifiable browser-level redirect/target interception and page-level
 * document lifecycle tracking. If the engine cannot establish either layer, fail closed.
 */
async function installExternalNavigationGuard(preview) {
  if (typeof preview.context?.newCDPSession !== 'function' || typeof preview.browser?.newBrowserCDPSession !== 'function') {
    preview.documentIdentityTrusted = false;
    throw unavailable('当前浏览器预览引擎缺少可靠的导航授权拦截能力，已拒绝打开外站。');
  }
  let pageCdp, browserCdp;
  try {
    pageCdp = await preview.context.newCDPSession(preview.page);
    await pageCdp.send('Page.enable');
    const frameTree = await pageCdp.send('Page.getFrameTree');
    const targetInfoReply = await pageCdp.send('Target.getTargetInfo');
    const primaryFrameId = frameTree?.frameTree?.frame?.id;
    const primaryTargetId = targetInfoReply?.targetInfo?.targetId;
    const primaryBrowserContextId = targetInfoReply?.targetInfo?.browserContextId ?? null;
    if (typeof primaryFrameId !== 'string' || !primaryFrameId || typeof primaryTargetId !== 'string' || !primaryTargetId)
      throw new Error('missing primary target/frame identity');

    preview.pageCdp = pageCdp;
    preview.primaryFrameId = primaryFrameId;
    preview.primaryTargetId = primaryTargetId;
    preview.primaryBrowserContextId = primaryBrowserContextId;
    preview.allowedFrameIds = new Set([primaryFrameId]);
    preview.blockedTargetIds = new Set();
    preview.frameOrigins = new Map();
    preview.documentIdentityTrusted = true;

    pageCdp.on('Page.frameAttached', ({ frameId } = {}) => {
      if (typeof frameId === 'string' && frameId) preview.allowedFrameIds.add(frameId);
    });
    pageCdp.on('Page.frameDetached', ({ frameId } = {}) => {
      if (typeof frameId === 'string' && frameId && frameId !== primaryFrameId) {
        preview.allowedFrameIds.delete(frameId);
        preview.frameOrigins.delete(frameId);
      }
    });
    // loaderId is assigned by the browser per document; page script cannot forge it. Same-document
    // pushState emits Page.navigatedWithinDocument instead and must keep the prepared generation.
    pageCdp.on('Page.frameNavigated', ({ frame } = {}) => {
      if (!frame || preview.closed) return;
      const frameUrl = typeof frame.url === 'string' ? frame.url : '';
      const frameOrigin = originOfHttpUrl(frameUrl);
      if (frame.id) {
        if (frameOrigin) preview.frameOrigins.set(frame.id, frameOrigin);
        else preview.frameOrigins.delete(frame.id);
      }
      const options = siteOptionsOf(preview);
      const authorizations = preview.authorizations ?? [];
      if (!frame.parentId) {
        preview.documentLoaderId = frame.loaderId ?? null;
        preview.pageGeneration = (preview.pageGeneration ?? 0) + 1;
        if (navigationAllowed(frameUrl, authorizations, options)) {
          preview.initialNavigationCommitted = true;
          preview.lastApprovedUrl = frameUrl;
        } else if (preview.initialNavigationCommitted || (frameUrl && frameUrl !== 'about:blank')) {
          preview.blockedRequests = (preview.blockedRequests ?? 0) + 1;
          preview.stream?.notifyNavigationBlocked('navigation_blocked');
          scheduleDocumentEnforcement(preview);
        }
        preview.onDocumentChanged?.(frame.loaderId ?? null);
      } else if (!childFrameAllowed(frameUrl, authorizations, options)) {
        preview.blockedRequests = (preview.blockedRequests ?? 0) + 1;
        preview.stream?.notifyNavigationBlocked('navigation_blocked');
        scheduleDocumentEnforcement(preview);
      }
    });

    browserCdp = await preview.browser.newBrowserCDPSession();
    preview.browserCdp = browserCdp;
    await browserCdp.send('Target.setDiscoverTargets', { discover: true });
    browserCdp.on('Target.targetCreated', ({ targetInfo } = {}) => {
      if (!targetInfo?.targetId || preview.closed) return;
      if (targetInfo.type === 'page' && targetInfo.targetId !== primaryTargetId) {
        preview.blockedTargetIds.add(targetInfo.targetId);
        preview.allowedFrameIds.delete(targetInfo.targetId);
        notifyPopupBlocked(preview, true);
        void browserCdp.send('Target.closeTarget', { targetId: targetInfo.targetId }).catch(() => {});
        return;
      }
      if (targetInfo.type === 'iframe') {
        const sameContext = !primaryBrowserContextId || !targetInfo.browserContextId
          || targetInfo.browserContextId === primaryBrowserContextId;
        if (sameContext && !preview.blockedTargetIds.has(targetInfo.openerId))
          preview.allowedFrameIds.add(targetInfo.targetId);
      }
    });
    browserCdp.on('Target.targetDestroyed', ({ targetId } = {}) => {
      if (!targetId || targetId === primaryTargetId) return;
      preview.allowedFrameIds.delete(targetId);
      preview.blockedTargetIds.delete(targetId);
      preview.frameOrigins.delete(targetId);
    });

    // Browser-level Fetch intercepts every network hop, including HTTP 3xx redirect targets,
    // cross-origin OOPIFs, popups and worker requests that Playwright context.route cannot see.
    await browserCdp.send('Fetch.enable', { patterns: [{ urlPattern: '*', requestStage: 'Request' }] });
    browserCdp.on('Fetch.requestPaused', evt => { void guardSiteFetch(preview, browserCdp, evt); });
  } catch {
    preview.documentIdentityTrusted = false;
    await pageCdp?.detach?.().catch(() => {});
    await browserCdp?.detach?.().catch(() => {});
    preview.pageCdp = null;
    preview.browserCdp = null;
    throw unavailable('无法建立外站导航授权拦截通道，已拒绝打开外站。');
  }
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
    } else if (preview.onNativeClose) preview.onNativeClose();
    else { void closePreview(preview).catch(() => {}); }
  });
  cancelled(signal);
  preview.context = await browser.newContext({ viewport: { ...(preview.viewport ?? { width: WIDTH, height: HEIGHT }) }, deviceScaleFactor: 1,
    offline: !preview.external, serviceWorkers: 'block', acceptDownloads: false, javaScriptEnabled: true, bypassCSP: false,
    permissions: [] });
  cancelled(signal);
  // All HTTP(S) data comes from the validated artifact; the offline context is additionally
  // fenced against workers, sockets and page-controlled WebRTC/WebTransport.
  if (typeof preview.context.routeWebSocket !== 'function') throw unavailable('浏览器预览引擎版本缺少请求隔离能力。');
  await preview.context.route('**/*', route => preview.external ? guardSiteRequest(preview, route) : serveArtifact(preview, route));
  await preview.context.routeWebSocket('**/*', route => route.close().catch(() => {}));
  await preview.context.addInitScript(() => {
    for (const key of ['RTCPeerConnection', 'webkitRTCPeerConnection', 'WebTransport', 'SharedWorker']) {
      try { Object.defineProperty(globalThis, key, { value: undefined, configurable: false, writable: false }); }
      catch { /* Chromium may already disable the feature. */ }
    }
  });
  preview.page = await preview.context.newPage();
  preview.page.setDefaultTimeout(ACTION_TIMEOUT_MS);
  // Refresh, in-page links, redirects and site switches all obey mandatory browser-level authorization.
  if (preview.external) await installExternalNavigationGuard(preview);
  preview.context.on('page', page => {
    if (page === preview.page) return;
    page.on?.('dialog', dialog => { void dialog.dismiss().catch(() => {}); });
    page.on?.('download', download => { void download.cancel().catch(() => {}); });
    notifyPopupBlocked(preview, false);
    void page.close({ runBeforeUnload: false }).catch(() => {});
  });
  preview.page.on('dialog', dialog => { void dialog.dismiss().catch(() => {}); });
  preview.page.on('download', download => { void download.cancel().catch(() => {}); });
  const onNativeClose = () => {
    if (preview.closed || preview.kind === 'web-draft') return;
    if (preview.onNativeClose) preview.onNativeClose();
    else void closePreview(preview).catch(() => {});
  };
  preview.page.on('close', onNativeClose);
  preview.page.on('crash', onNativeClose);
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
    capture: async maxFrameBytes => {
      if (preview.closed || !preview.page) return null;
      // An explicit MCP action currently owns the page; skip this frame instead of queueing it.
      if (pending.has(preview.binding.key)) return null;
      return await capturePageSnapshot(preview, () => captureStreamFrame(preview, preview.abort.signal, maxFrameBytes));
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
      preview.control?.setViewport(next);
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
      if (state !== 'degraded') return;
      preview.tabNegotiated = false;
      preview.lastTabSignature = null;
      startIdle(preview, idleIntervalMs, heartbeatMs);
      // A dropped control channel must not leave a key or mouse button pressed on the page.
      const page = preview.page, released = preview.control?.releaseLocal('disconnected');
      if (released?.applied && released.releases.length) {
        void withPreviewPage(preview, async () => {
          for (const release of released.releases) await releaseInput(preview, release, page);
        }).catch(() => {});
      }
    },
    onTerminate: () => {
      // Authorization loss is not a transport outage: never keep uploading HTTP snapshots afterwards.
      void disposePreview(preview).catch(() => {});
    },
    interactive: preview.external === true && preview.bridge?.meta?.entries?.receiver_browser_interactive === true,
    tabs: preview.external === true && preview.tabsEnabled === true,
    onTabsNegotiated: negotiated => withPreviewPage(preview, async () => {
      if (!preview.tabsEnabled || preview.closed) return;
      if (!negotiated) {
        if (preview.tabEverNegotiated) void closePreview(preview).catch(() => {});
        return;
      }
      preview.tabNegotiated = true;
      preview.tabEverNegotiated = true;
      preview.lastTabSignature = null;
      await syncTabs(preview, true);
    }),
    onControl: message => queueControl(preview, () => withPreviewPage(preview, async () => {
      if (!preview.control || preview.closed) return null;
      const applied = preview.control.applyControl({ controller: message.controller, revision: message.revision,
        reason: message.reason ?? null });
      // A stale control revision is not echoed as applied; the Hub already owns the newer state.
      if (!applied.applied) return null;
      for (const release of applied.releases) {
        await releaseInput(preview, release).catch(() => {});
      }
      return applied.state;
    })),
    onTabAction: message => queueControl(preview, () => withPreviewPage(preview, async () => {
      const ack = reason => ({ type: 'tab_action_ack', epoch: message.epoch, accepted: !reason, reason: reason ?? null });
      if (!preview.tabNegotiated || preview.closed) return ack('tabs_unavailable');
      if (!preview.control?.confirmed || preview.control.controller !== 'user'
        || message.control_revision !== preview.control.revision) return ack('not_in_control');
      try { await applyTabAction(preview, message); return ack(null); }
      catch (error) { return ack(error?.details?.reason ?? 'action_failed'); }
    })),
    onLoginPrepare: message => queueControl(preview, async () => {
      if (!preview.control || preview.closed) return null;
      return withPreviewPage(preview, async () => {
        if (preview.closed || !(preview.activeRenderer ?? preview).documentIdentityTrusted) {
          return prepareBrowserLogin({ previewId: preview.id, usageId: message.usage_id,
            siteOrigin: message.site_origin, page: null, control: loginControl(preview), request: message });
        }
        const refresh = await refreshSiteAuthorizations(preview, { force: true });
        if (!refresh.ok || !allowedDocument(preview)) {
          if (refresh.revoked || siteDocumentRevoked(preview)) void closePreview(preview).catch(() => {});
          return prepareBrowserLogin({ previewId: preview.id, usageId: message.usage_id,
            siteOrigin: message.site_origin, page: null, control: loginControl(preview), request: message });
        }
        const page = await loginPageFacts(preview).catch(() => null);
        const prepared = prepareBrowserLogin({ previewId: preview.id, usageId: message.usage_id,
          siteOrigin: message.site_origin, page, control: loginControl(preview), request: message });
        if (prepared.ready) {
          const expires = Date.parse(message.expires_at ?? '');
          preview.loginPrepared = { usageId: message.usage_id, generation: prepared.page_generation,
            revision: prepared.control_revision, expires, tabId: preview.tabs?.get(preview.page)?.id ?? null };
        }
        return prepared;
      });
    }),
    onLoginRequest: message => queueControl(preview, async () => {
      if (!preview.control || preview.closed) return null;
      return withPreviewPage(preview, async () => {
        if (preview.closed || !(preview.activeRenderer ?? preview).documentIdentityTrusted) {
          preview.loginPrepared = null;
          return loginResult(preview, message, 'rejected', 'page_unavailable', null);
        }
        const refresh = await refreshSiteAuthorizations(preview, { force: true });
        if (!refresh.ok || !allowedDocument(preview)) {
          preview.loginPrepared = null;
          if (refresh.revoked || siteDocumentRevoked(preview)) void closePreview(preview).catch(() => {});
          return loginResult(preview, message, 'rejected', 'page_unavailable', null);
        }
        const page = await loginPageFacts(preview).catch(() => null);
        // Execute only for the exact preparation this preview handed out, once.
        const prepared = preview.loginPrepared;
        if (!prepared || prepared.usageId !== message.usage_id || Date.now() > (prepared.expires ?? 0) + 2000
          || (preview.tabEverNegotiated && (!preview.tabNegotiated || prepared.tabId !== preview.tabs?.get(preview.page)?.id
            || prepared.generation !== page?.generation || prepared.revision !== preview.control.revision))) {
          return loginResult(preview, message, 'rejected', 'page_unavailable', page?.documentOrigin);
        }
        preview.loginPrepared = null;
        const allowed = authorizeBrowserLoginFill({ request: message, page, control: loginControl(preview) });
        if (!allowed.ok) return loginResult(preview, message, 'rejected', allowed.reason, page?.documentOrigin);
        try {
          await fillBrowserLogin(preview, message, page?.generation);
          // The one shared success code with the Hub: credentials were filled, never submitted.
          return loginResult(preview, message, 'succeeded', 'filled', page.documentOrigin);
        } catch {
          return loginResult(preview, message, 'rejected', 'action_failed', page?.documentOrigin);
        }
      });
    }),
    onInput: message => queueControl(preview, async () => {
      if (!preview.control || preview.closed) return null;
      return withPreviewPage(preview, async () => {
        if (tabReferenceError(preview, message, { active: true }))
          return { type: 'input_ack', input_seq: message.input_seq, control_revision: message.control_revision,
            accepted: false, reason: 'stale_revision' };
        // Normalize and apply under the same page lock as setViewportSize.
        const prepared = preview.control.prepareInput(message);
        if (!prepared.ok) {
          for (const release of prepared.releases ?? []) await releaseInput(preview, release).catch(() => {});
          return prepared.ack;
        }
        if (preview.external && (preview.revoked || !allowedDocument(preview))) {
          const reason = preview.revoked ? 'action_failed' : 'navigation_blocked';
          if (preview.revoked) void closePreview(preview).catch(() => {});
          else scheduleDocumentEnforcement(preview);
          const failed = preview.control.abandon(prepared, reason);
          for (const release of failed.releases) await releaseInput(preview, release).catch(() => {});
          return failed.ack;
        }
        try {
          await applyInput(preview, prepared.event);
          const done = preview.control.complete(prepared);
          for (const release of done.releases) await releaseInput(preview, release).catch(() => {});
          await syncTabs(preview);
          return done.ack;
        } catch {
          const failed = preview.control.abandon(prepared, 'action_failed');
          for (const release of failed.releases) await releaseInput(preview, release).catch(() => {});
          return failed.ack;
        }
      });
    }),
  });
  preview.stream = stream;
  stream.start();
  return true;
}

async function selectSiteAuthorizations(bridge, options) {
  let view;
  try {
    if (typeof options?.siteAuthorizations === 'function') view = await options.siteAuthorizations(bridge);
    else if (typeof bridge?.hub?.browserSites === 'function') {
      const cfg = bridge.config ?? {}, ctx = cfg.localContext ?? {};
      view = await bridge.hub.browserSites({ projectId: cfg.projectId, membershipId: cfg.membershipId,
        branchId: ctx.branchId, receiverInstanceId: ctx.receiverInstanceId });
    } else throw new Error('no trusted source');
  } catch {
    throw new BrowserPreviewError('BROWSER_SITE_NOT_AUTHORIZED', '当前会话没有可信的站点授权来源，未打开任何外站。');
  }
  const raw = Array.isArray(view) ? view : view?.sites;
  const revision = Number.isSafeInteger(view?.revision) ? view.revision : null;
  const sites = normalizeSiteAuthorizations(raw, { allowLoopback: options.allowLoopback === true,
    testOrigins: options.testOrigins ?? [] });
  if (!sites.length)
    throw new BrowserPreviewError('BROWSER_SITE_NOT_AUTHORIZED', '当前会话没有获准的站点起源，未打开任何外站。');
  return { sites, revision };
}

function siteDocumentRevoked(preview) {
  if (preview.revoked) return true;
  if (preview.renderers) return [...preview.renderers].some(renderer => !renderer.closed && siteDocumentRevoked(renderer));
  if (!preview.external || !preview.page) return false;
  const options = siteOptionsOf(preview);
  const authorizations = preview.authorizations ?? [];
  if (!authorizations.length) return true;
  if (preview.initialNavigationCommitted && !recoveryUrlFor(preview)) return true;
  const current = preview.page.url() ?? '';
  if (/^https?:/i.test(current) && !navigationAllowed(current, authorizations, options)) return true;
  if (typeof preview.page.frames === 'function') {
    const mainFrame = typeof preview.page.mainFrame === 'function' ? preview.page.mainFrame() : null;
    for (const frame of preview.page.frames()) {
      if (!frame || frame === mainFrame) continue;
      let frameUrl = '';
      try { frameUrl = frame.url(); } catch { return true; }
      if (/^https?:/i.test(frameUrl) && !navigationAllowed(frameUrl, authorizations, options)) return true;
    }
  }
  return false;
}

/** Revocation must reach the process that owns the page even when the tab makes no requests. */
function startRevocationWatch(preview) {
  if (typeof preview.siteSource !== 'function' || preview.revokeTimer) return;
  preview.revokeTimer = setInterval(() => {
    if (preview.closed) return;
    void (async () => {
      const refresh = await refreshSiteAuthorizations(preview, { force: true });
      if (!preview.closed && (refresh.revoked || siteDocumentRevoked(preview))) {
        preview.revoked = true;
        preview.authorizations = [];
        await closePreview(preview).catch(() => {});
      }
    })();
  }, 2000);
  preview.revokeTimer.unref?.();
}

async function openSite(bridge, binding, request, options) {
  const { signal } = options;
  cancelled(signal);
  if (bridge.meta?.entries?.receiver_browser_interactive !== true)
    throw unavailable('当前 Hub 未启用外站交互预览能力。');
  const { sites, revision } = await selectSiteAuthorizations(bridge, options);
  let target;
  try {
    target = validateSiteTarget(request.url, sites, { allowLoopback: options.allowLoopback === true,
      testOrigins: options.testOrigins ?? [] });
  } catch (error) {
    if (error instanceof SitePolicyError)
      throw new BrowserPreviewError('BROWSER_SITE_NOT_ALLOWED', error.message, { reason: error.code });
    throw error;
  }
  const previous = installed.get(binding.key);
  if (previous) await closePreview(previous, signal).catch(() => {});
  const id = randomUUID();
  const preview = { ...request, kind: 'site', external: true, id, binding, bridge, sequence: 0,
    closed: false, abort: new AbortController(), reportedAt: 0, reportedHash: null, openedAt: performance.now(),
    viewport: { width: WIDTH, height: HEIGHT }, streamSettings: { ...DEFAULT_STREAM_SETTINGS },
    qualityLadder: qualityLadder(DEFAULT_STREAM_SETTINGS.quality), stream: null, withPage: createPageMutex(),
    targetUrl: target.url, lastApprovedUrl: target.url, initialNavigationCommitted: false,
    authorizations: sites, sitesRevision: revision, sitesFetchedAt: Date.now(),
    authorization: sites.find(site => site.origin === target.origin),
    siteOrigin: target.origin, entry: target.entry, allowLoopback: options.allowLoopback === true,
    testOrigins: options.testOrigins ?? [], resolver: options.resolver ?? null,
    siteSource: typeof options.siteAuthorizations === 'function'
      ? () => options.siteAuthorizations(bridge)
      : (typeof bridge.hub?.browserSites === 'function'
        ? () => bridge.hub.browserSites({ projectId: binding.cfg.projectId, membershipId: binding.cfg.membershipId,
          branchId: binding.identity.branch_id, receiverInstanceId: binding.identity.receiver_instance_id })
        : null),
    control: new PreviewControl({ previewId: id, branchId: binding.identity.branch_id }) };
  preview.tabsEnabled = CONTROLLED_SITE_TABS_AVAILABLE && options.enableSiteTabs === true
    && bridge.meta?.entries?.receiver_browser_preview_stream === true;
  const scopedSignal = signal ? AbortSignal.any([signal, preview.abort.signal]) : preview.abort.signal;
  opening.add(preview);
  try {
    if (preview.tabsEnabled) {
      preview.renderers = new Set();
      preview.tabs = new Map();
      preview.launchEngine = options.launchEngine ?? launchBrowserPreviewEngine;
      preview.tabEpoch = 1;
      const tab = await createGuardedTab(preview, target, scopedSignal);
      preview.tabs.set(tab.page, tab);
      preview.activeRenderer = tab.renderer;
      preview.page = tab.page;
      preview.pageGeneration = 1;
    } else {
      await initializeRenderer(preview, options.launchEngine ?? launchBrowserPreviewEngine, scopedSignal);
      await navigateEntry(preview);
    }
    const receipt = await captureAndReport(preview, 'open', scopedSignal);
    cancelled(scopedSignal);
    installed.set(binding.key, preview);
    startIdle(preview, options.idleIntervalMs ?? IDLE_INTERVAL_MS, options.heartbeatMs ?? HEARTBEAT_MS);
    try { await startStreaming(preview, options); } catch { /* HTTP snapshots remain */ }
    startRevocationWatch(preview);
    return receipt;
  } catch (error) {
    await closePreview(preview).catch(() => {});
    cancelled(signal);
    if (error instanceof BrowserPreviewError) throw error;
    throw unavailable('无法打开获准的外站页面。');
  } finally { opening.delete(preview); }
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

/** Read-only enumeration for the model; refs are stable selectors inside this isolated page. */
async function observeElements(preview) {
  const elements = await preview.page.evaluate(() => {
    const seen = new Set();
    const selector = 'a[href], button, input, textarea, select, [role="button"], [role="link"], [onclick], [contenteditable="true"]';
    const nodes = [...document.querySelectorAll(selector)].slice(0, 400);
    const items = [];
    for (const node of nodes) {
      const rect = node.getBoundingClientRect();
      if (rect.width < 1 || rect.height < 1) continue;
      if (node.closest('[aria-hidden="true"]')) continue;
      let ref = node.getAttribute('data-hh-ref');
      if (!ref) {
        ref = `e${items.length + 1}`;
        node.setAttribute('data-hh-ref', ref);
      }
      if (seen.has(ref)) continue;
      seen.add(ref);
      const tag = node.tagName.toLowerCase();
      const labelled = node.getAttribute('aria-label')
        || node.labels?.[0]?.innerText
        || (node.id ? document.querySelector(`label[for="${CSS.escape(node.id)}"]`)?.innerText : '')
        || node.getAttribute('placeholder') || node.getAttribute('title') || node.getAttribute('alt') || '';
      // Never read a form's current value: password, verification code and typed text stay out of
      // everything the friend's tools can see. Only non-form controls may fall back to visible text.
      const name = (labelled || (['input', 'textarea', 'select'].includes(tag) ? '' : node.innerText || ''))
        .replace(/\s+/g, ' ').trim().slice(0, 80);
      const type = (node.getAttribute('type') || '').toLowerCase();
      items.push({ ref, selector: `[data-hh-ref="${ref}"]`, tag,
        role: node.getAttribute('role') || null, type: type || null,
        sensitive: type === 'password' || /one-time-code/.test(node.getAttribute('autocomplete') || ''),
        name, disabled: Boolean(node.disabled),
        bounds: { x: Math.round(rect.x), y: Math.round(rect.y), width: Math.round(rect.width), height: Math.round(rect.height) } });
      if (items.length >= 120) break;
    }
    return items;
  });
  return Array.isArray(elements) ? elements : [];
}

/** Apply one already-authorized human input to the page; resolution is reported back to the Hub. */
async function applyInput(preview, event) {
  switch (event.type) {
    case 'mouse':
      // A bare down/up would press wherever the pointer last was; the event's coordinates rule.
      await preview.page.mouse.move(event.x, event.y);
      if (event.action === 'down') await preview.page.mouse.down({ button: event.button });
      else if (event.action === 'up') await preview.page.mouse.up({ button: event.button });
      return;
    case 'wheel':
      await preview.page.mouse.move(event.x, event.y);
      await preview.page.mouse.wheel(event.delta_x, event.delta_y);
      return;
    case 'key':
      if (event.action === 'down') await preview.page.keyboard.down(event.key);
      else await preview.page.keyboard.up(event.key);
      return;
    case 'text':
      await preview.page.keyboard.insertText(event.text);
      return;
    case 'release_all': {
      // Take the held set atomically; a control(agent) racing this path gets an empty list.
      for (const release of preview.control?.drainHeldInputs?.() ?? []) await releaseInput(preview, release);
      return;
    }
    default:
      throw new BrowserPreviewError('BROWSER_PREVIEW_ACTION_FAILED', '未知的人工输入。');
  }
}

/** Facts for browser_login: the live top document, its form action, and cross-origin frames. */
async function loginPageFacts(preview) {
  const page = preview.page, generation = preview.pageGeneration ?? 0;
  if (preview.closed || !(preview.activeRenderer ?? preview).documentIdentityTrusted || !allowedDocument(preview)
    || (preview.tabEverNegotiated && (!preview.tabNegotiated || !preview.tabs?.get(page)?.trusted))) return null;
  const facts = await page.evaluate(() => {
    const formPassword = document.querySelector('form input[type="password"]');
    const password = formPassword ?? document.querySelector('input[type="password"]');
    const form = password?.form ?? null;
    let formOrigin = null;
    if (form) {
      try { formOrigin = new URL(form.getAttribute('action') || location.href, location.href).origin; }
      catch { formOrigin = 'invalid://form-action'; }
      for (const control of form.querySelectorAll('[formaction]')) {
        try {
          const overrideOrigin = new URL(control.getAttribute('formaction') || location.href, location.href).origin;
          if (overrideOrigin !== location.origin) { formOrigin = overrideOrigin; break; }
        } catch { formOrigin = 'invalid://form-action'; break; }
      }
    }
    const domCrossOriginIframe = [...document.querySelectorAll('iframe')].some(frame => {
      try { return new URL(frame.getAttribute('src') || 'about:blank', location.href).origin !== location.origin; }
      catch { return true; }
    });
    return { documentOrigin: location.origin, formOrigin, hasPasswordField: Boolean(password), hasCrossOriginIframe: domCrossOriginIframe };
  });
  let frameCrossOrigin = false;
  if (typeof page.frames === 'function') {
    const mainFrame = typeof page.mainFrame === 'function' ? page.mainFrame() : null;
    const expectedOrigin = originOfHttpUrl(page.url());
    for (const frame of page.frames()) {
      if (!frame || frame === mainFrame) continue;
      let frameUrl = '';
      try { frameUrl = frame.url(); } catch { frameCrossOrigin = true; break; }
      if (!frameUrl || frameUrl === 'about:blank') continue;
      const childOrigin = originOfHttpUrl(frameUrl);
      if (!childOrigin || !expectedOrigin || childOrigin !== expectedOrigin) {
        frameCrossOrigin = true;
        break;
      }
    }
  }
  if (preview.closed || page !== preview.page || generation !== preview.pageGeneration || !allowedDocument(preview)) return null;
  return { ...facts, hasCrossOriginIframe: Boolean(facts?.hasCrossOriginIframe || frameCrossOrigin), generation };
}

function loginControl(preview) {
  return { controller: preview.control?.controller ?? 'agent', revision: preview.control?.revision ?? 0 };
}

function loginResult(preview, message, status, outcomeCode, actualOrigin) {
  return { type: 'login_result', usage_id: message.usage_id, preview_id: preview.id, status,
    outcome_code: outcomeCode ?? null, actual_origin: actualOrigin ?? null };
}

/** Fill the bound username/password fields once. Never submits; the secret is not echoed. */
async function fillBrowserLogin(preview, request, generation) {
  const username = typeof request.username === 'string' ? request.username : '';
  const page = preview.page;
  const verify = () => {
    if (preview.closed || !(preview.activeRenderer ?? preview).documentIdentityTrusted || page !== preview.page || generation !== preview.pageGeneration
      || !allowedDocument(preview) || (preview.tabEverNegotiated && !preview.tabNegotiated)) throw tabError('stale_epoch');
  };
  verify();
  const password = page.locator('form:has(input[type="password"]) input[type="password"]').first();
  const formScoped = await password.count().catch(() => 0) > 0;
  verify();
  if (username) {
    // A site's search box often sits above the login form; never fill anything outside that form.
    const field = formScoped
      ? page.locator('form:has(input[type="password"]) input:not([type="password"]):not([type="hidden"]):not([type="submit"]):not([type="checkbox"])').first()
      : page.locator('input[type="password"]').first().locator('xpath=preceding::input[1]');
    if (await field.count().catch(() => 0)) { verify(); await field.fill(username); }
  }
  verify();
  await (formScoped ? password : page.locator('input[type="password"]').first()).fill(String(request.secret ?? ''));
}

/** Control and input share one chain: a hand-back never races a release_all mid-apply. */
function queueControl(preview, operation) {
  const previous = preview.controlChain ?? Promise.resolve();
  const next = previous.then(operation, operation);
  preview.controlChain = next.then(() => {}, () => {});
  return next;
}

async function releaseInput(preview, release, page = preview.page) {
  if (release.type === 'key_up') await page?.keyboard.up(release.key);
  else if (release.type === 'mouse_up') await page?.mouse.up({ button: release.button });
}

/** The only model-callable actions; no generic Playwright API, eval, URL navigation or shell. */
export async function callBrowserPreviewTool(bridge, name, args, { signal, launchEngine = launchBrowserPreviewEngine,
  idleIntervalMs = IDLE_INTERVAL_MS, heartbeatMs = HEARTBEAT_MS, draftIntervalMs = DRAFT_INTERVAL_MS,
  webSocketFactory, siteAuthorizations, allowLoopback = false, testOrigins = [], resolver,
  enableSiteTabs = SITE_TABS_ENABLED_BY_DEFAULT } = {}) {
  const webDraft = isWebDraftTool(name);
  if (!isBrowserPreviewTool(name) && !webDraft && !(name === 'browser_tab' && enableSiteTabs)) throw invalid('未知浏览器预览工具。');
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
    if (name === 'browser_open_site') return await openSite(bridge, binding, request,
      { launchEngine, signal, idleIntervalMs, heartbeatMs, webSocketFactory, siteAuthorizations,
        allowLoopback, testOrigins, resolver, enableSiteTabs });
    const preview = installed.get(binding.key);
    if (!preview || preview.closed || preview.id !== request.preview_id) throw noPreview();
    preview.bridge = bridge;
    if (name === 'browser_close') return await closePreview(preview, signal);
    const action = name.slice('browser_'.length);
    const scopedSignal = signal ? AbortSignal.any([signal, preview.abort.signal]) : preview.abort.signal;
    const requireAgentControl = () => {
      if (preview.control?.controller === 'user')
        throw new BrowserPreviewError('BROWSER_PREVIEW_CONTROL_PAUSED', '用户正在接管该标签页，好友输入已暂停。');
    };
    if (name === 'browser_tab') {
      const captured = await withPreviewPage(preview, async () => {
        if (!preview.tabNegotiated) throw tabError('tabs_unavailable');
        const state = await syncTabs(preview);
        if (!state) throw tabError('tabs_unavailable');
        if (request.action === 'list') return { tabs: state };
        requireAgentControl();
        await applyTabAction(preview, request);
        return capturePageSnapshot(preview, async () => ({ frame: await captureFrame(preview, scopedSignal), viewport: { ...preview.viewport } }));
      });
      if (request.action === 'list') return { preview_id: preview.id, state: 'open', epoch: captured.tabs.epoch,
        active_tab_id: captured.tabs.active_tab_id, tabs: captured.tabs.tabs };
      return report(preview, 'snapshot', { frame: captured.frame, viewport: captured.viewport, signal: scopedSignal, snapshot: captured });
    }
    if (name === 'browser_observe') {
      const captured = await withPreviewPage(preview, () => capturePageSnapshot(preview, async () => {
        await checkDocument(preview);
        return { elements: await observeElements(preview), frame: await captureFrame(preview, scopedSignal),
          viewport: { ...preview.viewport } };
      }));
      const receipt = await report(preview, 'snapshot', { frame: captured.frame, viewport: captured.viewport, signal: scopedSignal, snapshot: captured });
      return { ...receipt, elements: captured.elements, blocked_requests: preview.blockedRequests ?? 0 };
    }
    try {
      // The action and its confirmation frame are one page-locked unit: a concurrent settings
      // resize can never land between the click and the screenshot.
      const captured = await withPreviewPage(preview, async () => {
        if (action !== 'snapshot') {
          requireAgentControl();
          await syncTabs(preview);
          const reason = tabReferenceError(preview, request, { active: true });
          if (reason) throw tabError(reason);
        }
        if (name !== 'browser_reload') await checkDocument(preview);
        switch (name) {
          case 'browser_click': {
            if (await openControlledLink(preview, request, scopedSignal)) break;
            const blockedBefore = preview.popupBlockedCount ?? 0;
            if (request.selector) await preview.page.locator(request.selector).click({ timeout: ACTION_TIMEOUT_MS });
            else {
              const viewport = preview.viewport ?? { width: WIDTH, height: HEIGHT };
              await preview.page.mouse.click(Math.round(request.x * viewport.width / WIDTH),
                Math.round(request.y * viewport.height / HEIGHT));
            }
            if (preview.tabNegotiated && (preview.popupBlockedCount ?? 0) > blockedBefore) throw tabError('unsupported_popup');
            break;
          }
          case 'browser_fill': await preview.page.locator(request.selector).fill(request.value, { timeout: ACTION_TIMEOUT_MS }); break;
          case 'browser_scroll': {
            const viewport = preview.viewport ?? { width: WIDTH, height: HEIGHT };
            await preview.page.mouse.wheel(Math.round(request.delta_x * viewport.width / WIDTH),
              Math.round(request.delta_y * viewport.height / HEIGHT));
            break;
          }
          case 'browser_reload':
            if (preview.external) {
              // Refresh authorization and validate current document before reloading a live external tab.
              const refresh = await refreshSiteAuthorizations(preview, { force: true });
              if (!refresh.ok) {
                if (refresh.revoked) void closePreview(preview).catch(() => {});
                throw new BrowserPreviewError('BROWSER_PREVIEW_NAVIGATION_BLOCKED', '无法确认当前站点的授权状态，已阻止刷新。');
              }
              await checkDocument(preview);
              await preview.page.reload({ waitUntil: 'load', timeout: NAVIGATION_TIMEOUT_MS });
              if (!allowedDocument(preview)) await checkDocument(preview);
            } else {
              await snapshotTree(preview, binding.cfg, scopedSignal);
              await navigateEntry(preview);
            }
            break;
          case 'browser_snapshot': break;
        }
        return capturePageSnapshot(preview, async () => ({ frame: await captureFrame(preview, scopedSignal), viewport: { ...preview.viewport } }));
      });
      return await report(preview, action, { frame: captured.frame, viewport: captured.viewport, signal: scopedSignal, snapshot: captured });
    } catch (error) {
      cancelled(signal);
      if (error instanceof BrowserPreviewError || /^WEB_ARTIFACT_[A-Z_]+$/.test(error?.code ?? '')) throw error;
      cancelled(scopedSignal);
      // Playwright can surface the blocked navigation as a locator error; restore before returning.
      if (!allowedDocument(preview)) await withPreviewPage(preview, () => checkDocument(preview));
      throw new BrowserPreviewError('BROWSER_PREVIEW_ACTION_FAILED', '浏览器操作未完成；请确认本地页面上的目标仍可用。');
    }
  });
}

/**
 * Apply a workspace snapshot's browser_sites to live previews. A removed document origin closes
 * the tab; a removed resource origin only narrows what later requests may load.
 */
export async function applyBrowserSitesSnapshot(snapshot) {
  if (!snapshot || !Array.isArray(snapshot.workspaces)) return;
  for (const preview of new Set(installed.values())) {
    if (!preview.external || preview.closed) continue;
    const identity = preview.binding.identity;
    // ReceiverWorkspaceIntentView carries project_id/membership_id and nests the branch under
    // workspace; match the whole binding so a shared membership cannot cross branches.
    const workspace = snapshot.workspaces.find(item => item
      && item.membership_id === identity.membership_id
      && (!item.project_id || item.project_id === preview.binding.cfg.projectId)
      && (!(item.branch_id ?? item.workspace?.branch_id) || (item.branch_id ?? item.workspace?.branch_id) === identity.branch_id));
    const view = workspace?.browser_sites;
    if (!view || !Array.isArray(view.sites)) continue;
    if (Number.isSafeInteger(view.revision) && preview.sitesRevision != null && view.revision < preview.sitesRevision) continue;
    const sites = normalizeSiteAuthorizations(view.sites, siteOptionsOf(preview));
    if (Number.isSafeInteger(view.revision)) preview.sitesRevision = view.revision;
    preview.authorizations = sites;
    if (!sites.length || siteDocumentRevoked(preview)) {
      preview.revoked = true;
      preview.authorizations = [];
      await closePreview(preview).catch(() => {});
    }
  }
}

/** Called by the owning MCP server on EOF/shutdown. Never leaves an idle timer or browser alive. */
export async function closeBrowserPreviews() {
  await Promise.allSettled([...new Set([...installed.values(), ...drafts.values(), ...opening])].map(preview => closePreview(preview)));
}
