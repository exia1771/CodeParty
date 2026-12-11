// External-site policy for Browser Use. The Receiver never trusts a model-provided URL and never
// invents an allowlist: the Hub delivers the sites a user approved for this bound session. The
// site list bounds documents and navigation; public subresources of an approved page load without
// per-host approval. Missing authorization fails closed.
//
// Loopback HTTP exists only for an explicit synthetic test double; production rejects loopback,
// private networks and cloud metadata hosts for both documents and subresources.

const MAX_SITES = 16;
const MAX_RESOURCE_ORIGINS = 32;
const MAX_ORIGIN_LENGTH = 255;
const MAX_URL_LENGTH = 2048;
const LOOPBACK = new Set(['127.0.0.1', 'localhost', '[::1]', '::1']);

export class SitePolicyError extends Error {
  constructor(code, message, details = {}) {
    super(message);
    this.name = 'SitePolicyError';
    this.code = code;
    this.details = details;
  }
}

function isLoopback(hostname) {
  return LOOPBACK.has(hostname.toLowerCase());
}

function isPrivateIPv4(octets) {
  if (octets.length !== 4 || octets.some(n => !Number.isInteger(n) || n < 0 || n > 255)) return true;
  const [a, b, c] = octets;
  return a === 0 || a === 10 || a === 127 || (a === 169 && b === 254) || (a === 172 && b >= 16 && b <= 31)
    || (a === 192 && b === 168) || (a === 100 && b >= 64 && b <= 127)
    || (a === 192 && b === 0 && (c === 0 || c === 2)) || (a === 198 && (b === 18 || b === 19)) || a >= 224;
}

function parseIPv6Hextets(host) {
  if (!host || host.includes('%')) return null;
  const sides = host.split('::');
  if (sides.length > 2) return null;
  const parsePart = (part, allowIPv4Tail) => {
    if (!part) return [];
    const tokens = part.split(':');
    const out = [];
    for (let i = 0; i < tokens.length; i++) {
      const token = tokens[i];
      if (allowIPv4Tail && i === tokens.length - 1 && token.includes('.')) {
        const ipv4 = token.split('.');
        if (ipv4.length !== 4 || ipv4.some(p => !/^\d{1,3}$/.test(p))) return null;
        const nums = ipv4.map(Number);
        if (nums.some(n => n > 255)) return null;
        out.push((nums[0] << 8) | nums[1], (nums[2] << 8) | nums[3]);
      } else {
        if (!/^[0-9a-f]{1,4}$/i.test(token)) return null;
        out.push(parseInt(token, 16));
      }
    }
    return out;
  };
  const left = parsePart(sides[0], sides.length === 1);
  if (!left) return null;
  if (sides.length === 1) return left.length === 8 ? left : null;
  const right = parsePart(sides[1], true);
  if (!right || left.length + right.length >= 8) return null;
  return [...left, ...new Array(8 - left.length - right.length).fill(0), ...right];
}

function isPrivateIPv6(host) {
  const h = parseIPv6Hextets(host);
  if (!h) return true; // Malformed IPv6 fails closed.
  const allZero = h.every(v => v === 0);
  if (allZero) return true; // ::
  if (h[0] === 0 && h[1] === 0 && h[2] === 0 && h[3] === 0 && h[4] === 0 && h[5] === 0 && h[6] === 0 && h[7] === 1)
    return true; // ::1
  if (h[0] === 0 && h[1] === 0 && h[2] === 0 && h[3] === 0 && h[4] === 0 && h[5] === 0xffff)
    return isPrivateIPv4([h[6] >> 8, h[6] & 0xff, h[7] >> 8, h[7] & 0xff]); // ::ffff:0:0/96
  if (h[0] === 0 && h[1] === 0 && h[2] === 0 && h[3] === 0 && h[4] === 0 && h[5] === 0)
    return true; // ::/96 deprecated IPv4-compatible
  if (h[0] === 0x0064 && h[1] === 0xff9b && h[2] === 0 && h[3] === 0 && h[4] === 0 && h[5] === 0)
    return isPrivateIPv4([h[6] >> 8, h[6] & 0xff, h[7] >> 8, h[7] & 0xff]); // NAT64 64:ff9b::/96
  if (h[0] === 0x0064 && h[1] === 0xff9b && h[2] === 1) return true; // NAT64 local-use 64:ff9b:1::/48
  if (h[0] === 0x0100 && h[1] === 0 && h[2] === 0 && h[3] === 0) return true; // Discard 100::/64
  if (h[0] === 0x2001 && h[1] === 0x0db8) return true; // Documentation 2001:db8::/32
  if ((h[0] & 0xfe00) === 0xfc00) return true; // Unique local fc00::/7
  if ((h[0] & 0xffc0) === 0xfe80) return true; // Link-local fe80::/10
  if ((h[0] & 0xffc0) === 0xfec0) return true; // Site-local fec0::/10
  if ((h[0] & 0xff00) === 0xff00) return true; // Multicast ff00::/8
  return false;
}

/** Reject loopback, RFC1918, link-local, special-use and metadata hosts in production. */
export function isPrivateHost(hostname) {
  if (typeof hostname !== 'string') return true;
  const host = hostname.toLowerCase().replace(/^\[|\]$/g, '');
  if (!host || host.endsWith('.')) return true;
  if (host === 'localhost' || host.endsWith('.localhost') || host === 'localhost.localdomain'
    || host === 'invalid' || host.endsWith('.invalid') || host.endsWith('.local') || host.endsWith('.internal'))
    return true;
  if (host.includes(':')) return isPrivateIPv6(host);
  const octets = host.split('.');
  if (octets.length !== 4 || octets.some(part => !/^\d{1,3}$/.test(part))) return false;
  return isPrivateIPv4(octets.map(Number));
}

function parse(raw) {
  if (typeof raw !== 'string' || !raw || raw.length > MAX_URL_LENGTH || /[\p{Cc}\s]/u.test(raw))
    throw new SitePolicyError('BROWSER_SITE_INVALID', '站点地址无效。');
  let url;
  try { url = new URL(raw); } catch { throw new SitePolicyError('BROWSER_SITE_INVALID', '站点地址不是合法 URL。'); }
  if (url.username || url.password)
    throw new SitePolicyError('BROWSER_SITE_CREDENTIALS', '站点地址不得包含用户名或密码。');
  return url;
}

function loopbackTestOrigin(url, allowLoopback, testOrigins) {
  return allowLoopback && url.protocol === 'http:' && isLoopback(url.hostname)
    && Array.isArray(testOrigins) && testOrigins.includes(url.origin);
}

/** Canonical `scheme://host[:port]` for an approved site; paths, queries and fragments are invalid. */
export function normalizeSiteOrigin(raw, { allowLoopback = false, testOrigins = [] } = {}) {
  const url = parse(raw);
  if (url.pathname !== '/' || url.search || url.hash)
    throw new SitePolicyError('BROWSER_SITE_ORIGIN_INVALID', '站点起源只能包含协议、主机和端口。');
  const test = loopbackTestOrigin(url, allowLoopback, testOrigins);
  if (url.protocol !== 'https:' && !test)
    throw new SitePolicyError('BROWSER_SITE_SCHEME', '只允许 HTTPS 站点起源。');
  if (isPrivateHost(url.hostname) && !test)
    throw new SitePolicyError('BROWSER_SITE_PRIVATE_HOST', '不允许把回环或私网地址作为正式站点。');
  if (url.origin.length > MAX_ORIGIN_LENGTH)
    throw new SitePolicyError('BROWSER_SITE_ORIGIN_INVALID', '站点起源过长。');
  return url.origin;
}

/**
 * Normalize the Hub-delivered authorization set: `[{ origin, resource_origins: [] }]`.
 * One malformed site is dropped, never widened; an empty result fails closed.
 */
export function normalizeSiteAuthorizations(sites, { allowLoopback = false, testOrigins = [] } = {}) {
  if (!Array.isArray(sites)) return [];
  const normalized = [];
  for (const site of sites) {
    let origin;
    try { origin = normalizeSiteOrigin(site?.origin, { allowLoopback, testOrigins }); }
    catch { continue; }
    const resources = [];
    for (const raw of Array.isArray(site?.resource_origins) ? site.resource_origins : []) {
      try {
        const resource = normalizeSiteOrigin(raw, { allowLoopback, testOrigins });
        if (resource !== origin && !resources.includes(resource)) resources.push(resource);
      } catch { /* drop the unapproved resource origin */ }
      if (resources.length >= MAX_RESOURCE_ORIGINS) break;
    }
    const existing = normalized.find(item => item.origin === origin);
    if (existing) {
      for (const resource of resources) if (!existing.resource_origins.includes(resource)) existing.resource_origins.push(resource);
    } else if (normalized.length < MAX_SITES) {
      normalized.push({ origin, resource_origins: resources });
    }
  }
  return normalized;
}

function authorizationFor(origin, authorizations) {
  return Array.isArray(authorizations) ? authorizations.find(item => item.origin === origin) ?? null : null;
}

/** Validate a target URL against the approved sites and derive its sanitized report entry. */
export function validateSiteTarget(raw, authorizations, options = {}) {
  const url = parse(raw);
  if (url.hash) url.hash = '';
  const test = loopbackTestOrigin(url, options.allowLoopback, options.testOrigins);
  if (url.protocol !== 'https:' && !test)
    throw new SitePolicyError('BROWSER_SITE_SCHEME', '只允许 HTTPS 站点。');
  if (isPrivateHost(url.hostname) && !test)
    throw new SitePolicyError('BROWSER_SITE_PRIVATE_HOST', '不允许访问回环或私网地址。');
  const authorization = authorizationFor(url.origin, authorizations);
  if (!authorization)
    throw new SitePolicyError('BROWSER_SITE_NOT_ALLOWED', '该站点不在本次会话获准的起源内。');
  return { url: url.toString(), origin: url.origin, entry: reportEntry(url), resource_origins: [...authorization.resource_origins] };
}

/** What the Hub/Desktop may store: origin plus path, never query, fragment or credentials. */
export function reportEntry(raw) {
  const url = raw instanceof URL ? raw : parse(raw);
  const path = url.pathname && url.pathname !== '/' ? url.pathname : '/';
  return `${url.origin}${path}`;
}

/** A document navigation is allowed only when it stays inside one approved site. */
export function navigationAllowed(raw, authorizations, options = {}) {
  try {
    const url = parse(raw);
    const test = loopbackTestOrigin(url, options.allowLoopback, options.testOrigins);
    if (url.protocol !== 'https:' && !test) return false;
    if (isPrivateHost(url.hostname) && !test) return false;
    return Boolean(authorizationFor(url.origin, authorizations));
  } catch { return false; }
}

/**
 * Subresources of an authorized document load from any public origin. The approved site list stays
 * a document/navigation boundary: a page may pull its own CDN, fonts, scripts or API traffic without
 * the user enumerating every host, but that never turns a resource origin into a browsable site.
 * Private, loopback and credential-bearing URLs stay rejected for production pages.
 */
export function resourceAllowed(raw, authorization, options = {}) {
  try {
    const url = parse(raw);
    if (url.username || url.password) return false;
    const test = loopbackTestOrigin(url, options.allowLoopback, options.testOrigins);
    if (url.protocol !== 'https:' && !test) return false;
    if (isPrivateHost(url.hostname) && !test) return false;
    return Boolean(authorization);
  } catch { return false; }
}
