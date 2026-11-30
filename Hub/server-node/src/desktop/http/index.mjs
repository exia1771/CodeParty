/** Public entry point for the worker-side `/desktop/v1` HTTP adapter. No route is installed here. */
export { createDesktopHttpAdapter } from './adapter.mjs';
export { payloadTooLarge, readRequestBody } from './body.mjs';
export { createDesktopSessionRegistry, parseDesktopSessionId, DEFAULT_SESSION_LEASE_MS } from './session.mjs';
