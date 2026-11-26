export function normalizeHubUrl(value) {
  if (typeof value !== 'string' || /[\u0000-\u001f\u007f]/.test(value)) throw new Error('Enter an absolute HTTP or HTTPS Hub address.');
  const url = new URL(value);
  if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.search || url.hash) {
    throw new Error('The Hub address must use HTTP or HTTPS without credentials, a query or a fragment.');
  }
  return url.origin + url.pathname.replace(/\/+$/, '');
}

export function requireManagedHubScope(value, environment) {
  const expected = environment.HARNESSHUB_MANAGED_HUB_URL;
  if (!expected) return;
  try {
    if (normalizeHubUrl(value) === normalizeHubUrl(expected)) return;
  } catch { /* Invalid configuration. */ }
  throw Object.assign(new Error('The saved credentials belong to a different Hub address.'), { code: 'CONFIG_INVALID' });
}
