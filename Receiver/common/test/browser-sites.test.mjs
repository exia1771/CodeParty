import assert from 'node:assert/strict';
import test from 'node:test';
import { SitePolicyError, isPrivateHost, navigationAllowed, normalizeSiteAuthorizations, reportEntry,
  resourceAllowed, validateSiteTarget } from '../browser-sites.mjs';

const SITES = [
  { origin: 'https://tieba.baidu.com', resource_origins: ['https://static.tieba.baidu.com'] },
  { origin: 'https://example.com' },
];

test('the Hub authorization set normalizes and drops malformed entries', () => {
  const sites = normalizeSiteAuthorizations([
    { origin: 'https://tieba.baidu.com/', resource_origins: ['https://static.tieba.baidu.com/', 'https://tieba.baidu.com'] },
    { origin: 'http://plain.example' },
    { origin: 'https://10.0.0.4' },
    { origin: 'https://user:pass@example.com' },
    'not a site',
  ]);
  assert.deepEqual(sites, [{ origin: 'https://tieba.baidu.com', resource_origins: ['https://static.tieba.baidu.com'] }]);
  assert.deepEqual(normalizeSiteAuthorizations(undefined), []);
  assert.deepEqual(normalizeSiteAuthorizations([]), []);
});

test('a target must match an approved site and no query leaks into the report entry', () => {
  const target = validateSiteTarget('https://tieba.baidu.com/f?kw=%E5%90%88%E6%88%90', SITES);
  assert.equal(target.origin, 'https://tieba.baidu.com');
  assert.equal(target.entry, 'https://tieba.baidu.com/f');
  assert.deepEqual(target.resource_origins, ['https://static.tieba.baidu.com']);

  assert.throws(() => validateSiteTarget('https://evil.example/f', SITES), SitePolicyError);
  assert.throws(() => validateSiteTarget('http://tieba.baidu.com/', SITES), SitePolicyError);
  assert.throws(() => validateSiteTarget('file:///etc/passwd', SITES), SitePolicyError);
  assert.throws(() => validateSiteTarget('javascript:alert(1)', SITES), SitePolicyError);
});

test('private, loopback and metadata hosts stay out of production sites and resources', () => {
  for (const host of [
    '127.0.0.1', '10.1.2.3', '192.168.1.9', '169.254.169.254', '100.64.0.1', '192.0.0.1', '198.18.0.1', '224.0.0.1', '240.0.0.1',
    'localhost', 'sub.localhost', 'localhost.', 'localhost.localdomain', 'printer.local', 'printer.local.', 'svc.internal', 'test.invalid',
    '::', '::1', 'fe80::1', 'fe90::1', 'febf::1', 'fec0::1', 'fc00::1', 'fd12::1', 'ff02::1',
    '::ffff:127.0.0.1', '::ffff:7f00:1', '::ffff:169.254.169.254', '::ffff:a9fe:a9fe', '::ffff:10.0.0.1',
    '::7f00:1', '64:ff9b::127.0.0.1', '64:ff9b::7f00:1', '64:ff9b:1::1', '2001:db8::1', 'fe80::1%eth0', '::bad::1',
  ])
    assert.equal(isPrivateHost(host), true, host);
  for (const pub of ['tieba.baidu.com', 'example.com', '93.184.216.34', '2606:2800:220:1:248:1893:25c8:1946', '::ffff:93.184.216.34'])
    assert.equal(isPrivateHost(pub), false, pub);
  assert.deepEqual(normalizeSiteAuthorizations([
    { origin: 'https://169.254.169.254' },
    { origin: 'https://[::ffff:127.0.0.1]' },
    { origin: 'https://[::ffff:7f00:1]' },
    { origin: 'https://sub.localhost' },
    { origin: 'https://localhost.' },
  ]), []);
  const site = [{ origin: 'https://example.com', resource_origins: [] }];
  assert.equal(resourceAllowed('http://169.254.169.254/latest/meta-data', site[0]), false);
  assert.equal(resourceAllowed('https://127.0.0.1/logo.png', site[0]), false);
  assert.equal(resourceAllowed('https://[::ffff:127.0.0.1]/logo.png', site[0]), false);
  assert.equal(resourceAllowed('https://[::]/logo.png', site[0]), false);
  assert.equal(resourceAllowed('https://app.localhost/logo.png', site[0]), false);
});

test('the synthetic loopback test double needs an explicit test origin', () => {
  const before = [{ origin: 'http://127.0.0.1:9123' }];
  assert.deepEqual(normalizeSiteAuthorizations(before, { allowLoopback: true }), []);
  const options = { allowLoopback: true, testOrigins: ['http://127.0.0.1:9123'] };
  const sites = normalizeSiteAuthorizations(before, options);
  assert.deepEqual(sites, [{ origin: 'http://127.0.0.1:9123', resource_origins: [] }]);
  const target = validateSiteTarget('http://127.0.0.1:9123/demo/page.html?x=1', sites, options);
  assert.equal(target.entry, 'http://127.0.0.1:9123/demo/page.html');
  assert.throws(() => validateSiteTarget('http://localhost:9123/', sites, options), SitePolicyError);
});

test('an authorized document may load public subresources without an explicit origin allowlist', () => {
  const tieba = SITES[0];
  assert.equal(resourceAllowed('https://tieba.baidu.com/a.js', tieba), true);
  assert.equal(resourceAllowed('https://static.tieba.baidu.com/a.js', tieba), true);
  assert.equal(resourceAllowed('https://cdn.example.net/a.js', tieba), true);
  assert.equal(resourceAllowed('https://example.com/a.js', tieba), true);
  assert.equal(resourceAllowed('https://user:pw@cdn.example.net/a.js', tieba), false);
  assert.equal(resourceAllowed('file:///etc/passwd', tieba), false);
  assert.equal(resourceAllowed('data:image/png;base64,AAA', tieba), false);
  // A resource origin still needs an authorized document to hang off; it never becomes a site.
  assert.equal(resourceAllowed('https://cdn.example.net/a.js', null), false);
});

test('resource permission never widens the browsable site set', () => {
  const tieba = SITES[0];
  assert.equal(resourceAllowed('https://example.com/a.js', tieba), true);
  assert.equal(navigationAllowed('https://example.com/', [tieba]), false);
  assert.equal(navigationAllowed('https://evil.example/login', SITES), false);
});

test('navigation checks apply to every redirect hop, not just the first URL', () => {
  assert.equal(navigationAllowed('https://tieba.baidu.com/f', SITES), true);
  assert.equal(navigationAllowed('https://evil.example/login', SITES), false);
  assert.equal(navigationAllowed('http://tieba.baidu.com/f', SITES), false);
  assert.equal(navigationAllowed('http://127.0.0.1:9123/x', [{ origin: 'http://127.0.0.1:9123' }],
    { allowLoopback: true, testOrigins: ['http://127.0.0.1:9123'] }), true);
  assert.equal(navigationAllowed('http://127.0.0.1:9123/x', [{ origin: 'http://127.0.0.1:9123' }], { allowLoopback: true }), false);
});

test('report entries never carry query, fragment or credentials', () => {
  assert.equal(reportEntry('https://example.com/a/b?token=secret#frag'), 'https://example.com/a/b');
  assert.equal(reportEntry('https://example.com/'), 'https://example.com/');
  assert.equal(reportEntry('https://example.com'), 'https://example.com/');
});
