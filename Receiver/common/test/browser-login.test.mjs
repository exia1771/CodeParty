import assert from 'node:assert/strict';
import test from 'node:test';
import { authorizeBrowserLoginFill, prepareBrowserLogin } from '../browser-login.mjs';

const PAGE = { documentOrigin: 'https://example.com', formOrigin: 'https://example.com',
  hasPasswordField: true, hasCrossOriginIframe: false, generation: 4 };
const CONTROL = { controller: 'agent', revision: 7 };
const PREPARE = { previewId: '11111111-1111-4111-8111-111111111111',
  usageId: '22222222-2222-4222-8222-222222222222', siteOrigin: 'https://example.com' };

test('prepare reports ready only for the matching agent-controlled page', () => {
  const ready = prepareBrowserLogin({ ...PREPARE, page: PAGE, control: CONTROL });
  assert.equal(ready.ready, true);
  assert.equal(ready.reason, null);
  assert.equal(ready.page_generation, 4);
  assert.equal(ready.control_revision, 7);
  assert.equal('secret' in ready, false);
  assert.equal(JSON.stringify(ready).includes('S3cret!'), false);

  assert.equal(prepareBrowserLogin({ ...PREPARE, page: PAGE, control: { controller: 'user', revision: 7 } }).reason,
    'not_agent_control');
  assert.equal(prepareBrowserLogin({ ...PREPARE, page: { ...PAGE, documentOrigin: 'https://evil.example' }, control: CONTROL }).reason,
    'origin_mismatch');
  assert.equal(prepareBrowserLogin({ ...PREPARE, page: { ...PAGE, hasPasswordField: false }, control: CONTROL }).reason,
    'password_field_missing');
  assert.equal(prepareBrowserLogin({ ...PREPARE, page: { ...PAGE, formOrigin: 'https://evil.example' }, control: CONTROL }).reason,
    'cross_origin_form');
  assert.equal(prepareBrowserLogin({ ...PREPARE, page: { ...PAGE, hasCrossOriginIframe: true }, control: CONTROL }).reason,
    'cross_origin_iframe');
});

test('fill is refused unless the one-time request still matches page and control', () => {
  const base = { usage_id: PREPARE.usageId, preview_id: PREPARE.previewId, site_origin: 'https://example.com',
    document_origin_expected: 'https://example.com', form_origin_expected: 'https://example.com',
    page_generation_expected: 4, control_revision_expected: 7, username: '合成账号', secret: 'S3cret!',
    expires_at: new Date(Date.now() + 30000).toISOString() };
  const ok = authorizeBrowserLoginFill({ request: base, page: PAGE, control: CONTROL });
  assert.equal(ok.ok, true);
  assert.equal(ok.username, '合成账号');

  assert.equal(authorizeBrowserLoginFill({ request: { ...base, expires_at: new Date(Date.now() - 5000).toISOString() },
    page: PAGE, control: CONTROL }).reason, 'expired');
  assert.equal(authorizeBrowserLoginFill({ request: base, page: { ...PAGE, generation: 5 }, control: CONTROL }).reason,
    'page_unavailable');
  assert.equal(authorizeBrowserLoginFill({ request: base, page: PAGE, control: { controller: 'user', revision: 7 } }).reason,
    'not_agent_control');
  assert.equal(authorizeBrowserLoginFill({ request: base, page: PAGE, control: { controller: 'agent', revision: 8 } }).reason,
    'stale_control_revision');
  assert.equal(authorizeBrowserLoginFill({ request: { ...base, document_origin_expected: 'https://evil.example' },
    page: PAGE, control: CONTROL }).reason, 'origin_mismatch');
  assert.equal(authorizeBrowserLoginFill({ request: { ...base, form_origin_expected: null },
    page: { ...PAGE, formOrigin: 'https://evil.example' }, control: CONTROL }).reason, 'cross_origin_form');
});

test('prepare rejects a stale control revision and an expired request', () => {
  const request = { control_revision: 6, expires_at: new Date(Date.now() + 30000).toISOString() };
  const stale = prepareBrowserLogin({ ...PREPARE, page: PAGE, control: CONTROL, request });
  assert.equal(stale.ready, false);
  assert.equal(stale.reason, 'stale_control_revision');

  const expired = prepareBrowserLogin({ ...PREPARE, page: PAGE, control: CONTROL,
    request: { control_revision: 7, expires_at: new Date(Date.now() - 5000).toISOString() } });
  assert.equal(expired.ready, false);
  assert.equal(expired.reason, 'expired');
  assert.equal('secret' in expired, false);
});
