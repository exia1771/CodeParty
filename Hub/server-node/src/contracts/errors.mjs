/**
 * Business error codes, HTTP status mapping, and wire language helpers matching
 * `BusinessErrorCodes.cs`, `BusinessErrorStatus`, and `HarnessLanguage.cs`.
 */

export const BUSINESS_ERROR_CODES = Object.freeze({
  ServiceUnreachable: 'SERVICE_UNREACHABLE',
  DesktopUnauthorized: 'DESKTOP_UNAUTHORIZED',
  InvalidCursor: 'INVALID_CURSOR',
  UnsupportedContractVersion: 'UNSUPPORTED_CONTRACT_VERSION',
  Unauthenticated: 'UNAUTHENTICATED',
  TokenRevoked: 'TOKEN_REVOKED',
  Forbidden: 'FORBIDDEN',
  NotFound: 'NOT_FOUND',
  ParentNotFound: 'PARENT_NOT_FOUND',
  VersionConflict: 'VERSION_CONFLICT',
  IdempotencyConflict: 'IDEMPOTENCY_CONFLICT',
  TaskNotClaimable: 'TASK_NOT_CLAIMABLE',
  ResourceBusy: 'RESOURCE_BUSY',
  FolderLocked: 'folder_locked',
  ActiveRunExists: 'ACTIVE_RUN_EXISTS',
  ReviewStale: 'REVIEW_STALE',
  ParticipationStale: 'PARTICIPATION_STALE',
  ParticipationConflict: 'PARTICIPATION_CONFLICT',
  InteractionClosed: 'INTERACTION_CLOSED',
  ExecutionApprovalRequired: 'EXECUTION_APPROVAL_REQUIRED',
  ProposalRequired: 'PROPOSAL_REQUIRED',
  DiscoveryConflict: 'DISCOVERY_CONFLICT',
  ReceiverConflict: 'RECEIVER_CONFLICT',
  RoleInUse: 'ROLE_IN_USE',
  BranchConflict: 'BRANCH_CONFLICT',
  TelemetryConflict: 'TELEMETRY_CONFLICT',
  StaleReport: 'STALE_REPORT',
  UsageGroupConflict: 'USAGE_GROUP_CONFLICT',
  PayloadTooLarge: 'PAYLOAD_TOO_LARGE',
  AttachmentUploadOffset: 'ATTACHMENT_UPLOAD_OFFSET',
  AttachmentUploadExpired: 'ATTACHMENT_UPLOAD_EXPIRED',
  AttachmentUploadIncomplete: 'ATTACHMENT_UPLOAD_INCOMPLETE',
  AttachmentContentMismatch: 'CONTENT_MISMATCH',
  ValidationError: 'VALIDATION_ERROR',
  InvalidTransition: 'INVALID_TRANSITION',
  CyclicDependency: 'CYCLIC_DEPENDENCY',
  MetricRegression: 'METRIC_REGRESSION',
  UnsupportedCapability: 'UNSUPPORTED_CAPABILITY',
  RateLimited: 'RATE_LIMITED',
  StorageBusy: 'STORAGE_BUSY',
  DecisionNotConfigured: 'DECISION_NOT_CONFIGURED',
  DecisionUnsupportedCapability: 'DECISION_UNSUPPORTED_CAPABILITY',
  DecisionInvalidRequest: 'DECISION_INVALID_REQUEST',
  DecisionContentBlocked: 'DECISION_CONTENT_BLOCKED',
  DecisionProviderAuthFailed: 'DECISION_PROVIDER_AUTH_FAILED',
  DecisionProviderConfigError: 'DECISION_PROVIDER_CONFIG_ERROR',
  DecisionRateLimited: 'DECISION_RATE_LIMITED',
  DecisionProviderUnavailable: 'DECISION_PROVIDER_UNAVAILABLE',
  DecisionProviderTimeout: 'DECISION_PROVIDER_TIMEOUT',
  DecisionProxyError: 'DECISION_PROXY_ERROR',
  DecisionProviderProtocolError: 'DECISION_PROVIDER_PROTOCOL_ERROR',
  KeyVaultSecretUnreadable: 'KEY_VAULT_SECRET_UNREADABLE',
  KeyVaultCredentialRevoked: 'KEY_VAULT_CREDENTIAL_REVOKED',
  KeyVaultGrantRequired: 'KEY_VAULT_GRANT_REQUIRED',
  KeyVaultConsumerUnavailable: 'KEY_VAULT_CONSUMER_UNAVAILABLE',
  KeyVaultLeaseExpired: 'KEY_VAULT_LEASE_EXPIRED',
  InternalError: 'INTERNAL_ERROR',
});

const HTTP_STATUS_MAP = Object.freeze({
  [BUSINESS_ERROR_CODES.ServiceUnreachable]: 503,
  [BUSINESS_ERROR_CODES.DesktopUnauthorized]: 401,
  [BUSINESS_ERROR_CODES.InvalidCursor]: 400,
  [BUSINESS_ERROR_CODES.UnsupportedContractVersion]: 400,
  [BUSINESS_ERROR_CODES.Unauthenticated]: 401,
  [BUSINESS_ERROR_CODES.TokenRevoked]: 401,
  [BUSINESS_ERROR_CODES.Forbidden]: 403,
  [BUSINESS_ERROR_CODES.NotFound]: 404,
  [BUSINESS_ERROR_CODES.ParentNotFound]: 404,
  [BUSINESS_ERROR_CODES.VersionConflict]: 409,
  [BUSINESS_ERROR_CODES.IdempotencyConflict]: 409,
  [BUSINESS_ERROR_CODES.TaskNotClaimable]: 409,
  [BUSINESS_ERROR_CODES.ResourceBusy]: 409,
  [BUSINESS_ERROR_CODES.FolderLocked]: 409,
  [BUSINESS_ERROR_CODES.ActiveRunExists]: 409,
  [BUSINESS_ERROR_CODES.ReviewStale]: 409,
  [BUSINESS_ERROR_CODES.ParticipationStale]: 409,
  [BUSINESS_ERROR_CODES.ParticipationConflict]: 409,
  [BUSINESS_ERROR_CODES.InteractionClosed]: 409,
  [BUSINESS_ERROR_CODES.ExecutionApprovalRequired]: 409,
  [BUSINESS_ERROR_CODES.ProposalRequired]: 409,
  [BUSINESS_ERROR_CODES.DiscoveryConflict]: 409,
  [BUSINESS_ERROR_CODES.ReceiverConflict]: 409,
  [BUSINESS_ERROR_CODES.RoleInUse]: 409,
  [BUSINESS_ERROR_CODES.BranchConflict]: 409,
  [BUSINESS_ERROR_CODES.TelemetryConflict]: 409,
  [BUSINESS_ERROR_CODES.StaleReport]: 409,
  [BUSINESS_ERROR_CODES.UsageGroupConflict]: 409,
  [BUSINESS_ERROR_CODES.PayloadTooLarge]: 413,
  [BUSINESS_ERROR_CODES.AttachmentUploadOffset]: 409,
  [BUSINESS_ERROR_CODES.AttachmentUploadExpired]: 410,
  [BUSINESS_ERROR_CODES.AttachmentUploadIncomplete]: 409,
  [BUSINESS_ERROR_CODES.AttachmentContentMismatch]: 422,
  [BUSINESS_ERROR_CODES.ValidationError]: 422,
  [BUSINESS_ERROR_CODES.InvalidTransition]: 422,
  [BUSINESS_ERROR_CODES.CyclicDependency]: 422,
  [BUSINESS_ERROR_CODES.MetricRegression]: 422,
  [BUSINESS_ERROR_CODES.UnsupportedCapability]: 422,
  [BUSINESS_ERROR_CODES.RateLimited]: 429,
  [BUSINESS_ERROR_CODES.StorageBusy]: 503,
  [BUSINESS_ERROR_CODES.DecisionNotConfigured]: 409,
  [BUSINESS_ERROR_CODES.DecisionUnsupportedCapability]: 422,
  [BUSINESS_ERROR_CODES.DecisionInvalidRequest]: 422,
  [BUSINESS_ERROR_CODES.DecisionContentBlocked]: 422,
  [BUSINESS_ERROR_CODES.DecisionProviderConfigError]: 422,
  [BUSINESS_ERROR_CODES.DecisionProviderAuthFailed]: 502,
  [BUSINESS_ERROR_CODES.DecisionProviderProtocolError]: 502,
  [BUSINESS_ERROR_CODES.DecisionRateLimited]: 429,
  [BUSINESS_ERROR_CODES.DecisionProviderUnavailable]: 503,
  [BUSINESS_ERROR_CODES.DecisionProxyError]: 503,
  [BUSINESS_ERROR_CODES.DecisionProviderTimeout]: 504,
  [BUSINESS_ERROR_CODES.KeyVaultGrantRequired]: 403,
  [BUSINESS_ERROR_CODES.KeyVaultSecretUnreadable]: 409,
  [BUSINESS_ERROR_CODES.KeyVaultCredentialRevoked]: 409,
  [BUSINESS_ERROR_CODES.KeyVaultLeaseExpired]: 409,
  [BUSINESS_ERROR_CODES.KeyVaultConsumerUnavailable]: 422,
});

const RETRYABLE_CODES = new Set([
  BUSINESS_ERROR_CODES.ServiceUnreachable,
  BUSINESS_ERROR_CODES.StorageBusy,
  BUSINESS_ERROR_CODES.RateLimited,
  BUSINESS_ERROR_CODES.DecisionRateLimited,
  BUSINESS_ERROR_CODES.DecisionProviderUnavailable,
  BUSINESS_ERROR_CODES.DecisionProviderTimeout,
]);

/**
 * Resolve HTTP status code for a Hub business error code.
 * @param {string} code
 * @returns {number}
 */
export function getHttpStatus(code) {
  return Object.hasOwn(HTTP_STATUS_MAP, code) ? HTTP_STATUS_MAP[code] : 500;
}

/**
 * Return whether a business error code is retryable by default.
 * @param {string} code
 * @returns {boolean}
 */
export function isRetryableCode(code) {
  return RETRYABLE_CODES.has(code);
}

/**
 * Structured domain/application error preserving business code, details, and retryability.
 */
export class BusinessError extends Error {
  /**
   * @param {string} code
   * @param {string} message
   * @param {{ details?: Record<string, unknown> | null, retryable?: boolean, cause?: unknown }} [options]
   */
  constructor(code, message, options = {}) {
    super(message, options.cause !== undefined ? { cause: options.cause } : undefined);
    this.name = 'BusinessError';
    this.code = code;
    this.details = options.details ?? null;
    this.retryable = options.retryable ?? isRetryableCode(code);
    this.httpStatus = getHttpStatus(code);
  }
}

export const Fail = Object.freeze({
  validation(message, field = null) {
    return new BusinessError(
      BUSINESS_ERROR_CODES.ValidationError,
      message,
      field ? { details: { field } } : {},
    );
  },
  forbidden(message) {
    return new BusinessError(BUSINESS_ERROR_CODES.Forbidden, message);
  },
  notFound(entity = 'Resource') {
    return new BusinessError(BUSINESS_ERROR_CODES.NotFound, `${entity} was not found.`);
  },
  versionConflict(message = 'The entity version does not match.') {
    return new BusinessError(BUSINESS_ERROR_CODES.VersionConflict, message);
  },
  idempotencyConflict(message = 'Idempotency-Key was reused with a different request.') {
    return new BusinessError(BUSINESS_ERROR_CODES.IdempotencyConflict, message);
  },
});

export const HARNESS_LANGUAGE = Object.freeze({
  zhCn: 'zh-CN',
  en: 'en',
});

/**
 * Normalize a language tag to `zh-CN`, `en`, or `null` (system/unspecified).
 * Mirrors `HarnessLanguage.Normalize`.
 * @param {string | null | undefined} value
 * @returns {'zh-CN' | 'en' | null}
 */
export function normalizeLanguage(value) {
  if (typeof value !== 'string' || value.trim().length === 0) return null;
  const token = value.trim();
  if (token.toLowerCase() === 'system') return null;
  const primary = token.split(/[-_]/, 2)[0].toLowerCase();
  if (primary === 'zh') return HARNESS_LANGUAGE.zhCn;
  if (primary === 'en') return HARNESS_LANGUAGE.en;
  return null;
}

/**
 * Parse an HTTP `Accept-Language` header into `zh-CN`, `en`, or `null`.
 * Mirrors `HarnessLanguage.ParseAcceptLanguage` q-value & tie-breaking behavior.
 * @param {string | null | undefined} headerValue
 * @returns {'zh-CN' | 'en' | null}
 */
export function parseAcceptLanguage(headerValue) {
  if (typeof headerValue !== 'string' || headerValue.trim().length === 0) return null;

  let best = null;
  let bestQ = -1;
  let bestOrder = Number.MAX_SAFE_INTEGER;

  const parts = headerValue.split(',');
  for (let index = 0; index < parts.length; index += 1) {
    const rawPart = parts[index].trim();
    if (!rawPart) continue;
    const segments = rawPart.split(';').map((item) => item.trim()).filter(Boolean);
    if (segments.length === 0) continue;

    const tag = segments[0];
    if (!tag || tag === '*') continue;

    let q = 1.0;
    let validQ = true;
    for (let s = 1; s < segments.length; s += 1) {
      if (!segments[s].toLowerCase().startsWith('q=')) continue;
      const qStr = segments[s].slice(2);
      if (!/^(0(\.[0-9]+)?|1(\.0+)?)$/.test(qStr)) {
        validQ = false;
      } else {
        q = Number(qStr);
      }
      break;
    }
    if (!validQ || q <= 0) continue;

    const primary = tag.split(/[-_]/, 2)[0];
    if (!primary || !/^[A-Za-z]/.test(primary)) continue;
    const primaryLower = primary.toLowerCase();
    if (primaryLower === 'system' || primaryLower === 'auto' || primaryLower === 'default') {
      continue;
    }

    const resolved = primaryLower === 'zh' ? HARNESS_LANGUAGE.zhCn : HARNESS_LANGUAGE.en;
    if (q > bestQ || (Math.abs(q - bestQ) < 1e-9 && index < bestOrder)) {
      best = resolved;
      bestQ = q;
      bestOrder = index;
    }
  }

  return best;
}
