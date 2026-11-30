/**
 * Structured gateway / tenant-runtime failure carrying HTTP status and wire code,
 * matching `GatewayFailure` in `TenantRegistry.cs` / `TenantWorkers.cs`.
 */
export class TenantRuntimeError extends Error {
  /**
   * @param {number} statusCode
   * @param {string} code
   * @param {string} message
   * @param {{ cause?: unknown }} [options]
   */
  constructor(statusCode, code, message, options = {}) {
    super(message, options.cause !== undefined ? { cause: options.cause } : undefined);
    this.name = 'TenantRuntimeError';
    this.statusCode = statusCode;
    this.code = code;
  }
}
