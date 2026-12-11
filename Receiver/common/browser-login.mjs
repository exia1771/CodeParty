// Phase-2 browser_login policy for one isolated preview. The Hub decrypts the credential and
// sends it once; this module only decides whether the bound page/control state still matches the
// authorized origin, generation and revision before anything is filled. It never logs, stores or
// echoes the secret, and it does not submit forms.

export const LOGIN_REASONS = Object.freeze(['not_agent_control', 'stale_control_revision', 'origin_mismatch',
  'password_field_missing', 'cross_origin_form', 'cross_origin_iframe', 'page_unavailable', 'expired']);

export class BrowserLoginError extends Error {
  constructor(code, message) {
    super(message);
    this.name = 'BrowserLoginError';
    this.code = code;
  }
}

const originOf = value => {
  try { return new URL(value).origin; } catch { return null; }
};

function prepared(previewId, usageId, reason, page, control) {
  return { type: 'browser_login_prepared', usage_id: usageId, preview_id: previewId, ready: false,
    page_generation: page?.generation ?? 0, control_revision: control?.revision ?? 0,
    controller: control?.controller ?? 'agent', document_origin: page?.documentOrigin ?? null,
    form_origin: page?.formOrigin ?? null, has_password_field: page?.hasPasswordField === true,
    has_cross_origin_iframe: page?.hasCrossOriginIframe === true, reason };
}

/** Step 1: no credential is involved; answer only with observed facts and a fixed reason code. */
export function prepareBrowserLogin({ previewId, usageId, siteOrigin, page, control, request = null, now = Date.now() }) {
  const expires = Date.parse(request?.expires_at ?? '');
  const reason = !page || !page.documentOrigin ? 'page_unavailable'
    : control?.controller !== 'agent' ? 'not_agent_control'
    : request && Number.isSafeInteger(request.control_revision) && request.control_revision !== control?.revision
      ? 'stale_control_revision'
    : request && Number.isFinite(expires) && now > expires + 2000 ? 'expired'
    : originOf(page.documentOrigin) !== originOf(siteOrigin) ? 'origin_mismatch'
    : page.hasPasswordField !== true ? 'password_field_missing'
    : page.hasCrossOriginIframe === true ? 'cross_origin_iframe'
    : page.formOrigin && originOf(page.formOrigin) !== originOf(siteOrigin) ? 'cross_origin_form'
    : null;
  if (reason) return prepared(previewId, usageId, reason, page, control);
  return { ...prepared(previewId, usageId, null, page, control), ready: true };
}

/** Step 2: re-check freshness, generation, revision and origins before touching the DOM. */
export function authorizeBrowserLoginFill({ request, page, control, now = Date.now() }) {
  const fail = reason => ({ ok: false, reason });
  if (!page || !page.documentOrigin) return fail('page_unavailable');
  const expires = Date.parse(request?.expires_at ?? '');
  if (!Number.isFinite(expires) || now > expires + 2000) return fail('expired');
  if (control?.controller !== 'agent') return fail('not_agent_control');
  if (request.control_revision_expected !== control?.revision) return fail('stale_control_revision');
  if (request.page_generation_expected !== page.generation) return fail('page_unavailable');
  if (originOf(request.site_origin) !== originOf(page.documentOrigin)
    || originOf(request.document_origin_expected) !== originOf(page.documentOrigin)) return fail('origin_mismatch');
  if (page.formOrigin && originOf(page.formOrigin) !== originOf(request.site_origin)) return fail('cross_origin_form');
  if (request.form_origin_expected && originOf(request.form_origin_expected) !== originOf(page.formOrigin)) return fail('cross_origin_form');
  if (page.hasPasswordField !== true) return fail('password_field_missing');
  if (page.hasCrossOriginIframe === true) return fail('cross_origin_iframe');
  // The caller fills exactly these values into the password form and drops the references; the
  // secret is never copied into an ack or a log by this module.
  return { ok: true, username: request.username ?? '', secret: request.secret, form_origin: page.formOrigin };
}
