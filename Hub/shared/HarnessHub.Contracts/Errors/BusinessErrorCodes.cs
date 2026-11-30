namespace HarnessHub.Contracts.Errors;

/// <summary>Stable business error codes shared by in-process, HTTP and future MCP entries.</summary>
public static class BusinessErrorCodes
{
    public const string ServiceUnreachable = "SERVICE_UNREACHABLE";
    public const string DesktopUnauthorized = "DESKTOP_UNAUTHORIZED";
    public const string InvalidCursor = "INVALID_CURSOR";
    public const string UnsupportedContractVersion = "UNSUPPORTED_CONTRACT_VERSION";
    public const string Unauthenticated = "UNAUTHENTICATED";
    public const string TokenRevoked = "TOKEN_REVOKED";
    public const string Forbidden = "FORBIDDEN";
    public const string NotFound = "NOT_FOUND";
    public const string ParentNotFound = "PARENT_NOT_FOUND";
    public const string VersionConflict = "VERSION_CONFLICT";
    public const string IdempotencyConflict = "IDEMPOTENCY_CONFLICT";
    public const string TaskNotClaimable = "TASK_NOT_CLAIMABLE";
    public const string ResourceBusy = "RESOURCE_BUSY";
    public const string FolderLocked = "folder_locked";
    public const string ActiveRunExists = "ACTIVE_RUN_EXISTS";
    public const string ReviewStale = "REVIEW_STALE";
    public const string ParticipationStale = "PARTICIPATION_STALE";
    public const string ParticipationConflict = "PARTICIPATION_CONFLICT";
    public const string InteractionClosed = "INTERACTION_CLOSED";
    public const string ExecutionApprovalRequired = "EXECUTION_APPROVAL_REQUIRED";

    /// <summary>A new root task may only come from a confirmed proposal; tasks.create is for children.</summary>
    public const string ProposalRequired = "PROPOSAL_REQUIRED";

    /// <summary>An announced receiver's token does not match the one bound when it was accepted (receiver-discovery §3).</summary>
    public const string DiscoveryConflict = "DISCOVERY_CONFLICT";

    /// <summary>Another receiver installation holds the connector lease; details carry retry_after_seconds.</summary>
    public const string ReceiverConflict = "RECEIVER_CONFLICT";

    /// <summary>A team role still has friends; give them another role first (team-roles §3).</summary>
    public const string RoleInUse = "ROLE_IN_USE";

    /// <summary>The active branch or branch revision changed, or the target lives in a non-active branch (conversation-branches.md §9).</summary>
    public const string BranchConflict = "BRANCH_CONFLICT";
    public const string TelemetryConflict = "TELEMETRY_CONFLICT";
    public const string StaleReport = "STALE_REPORT";
    public const string UsageGroupConflict = "USAGE_GROUP_CONFLICT";
    public const string PayloadTooLarge = "PAYLOAD_TOO_LARGE";
    public const string AttachmentUploadOffset = "ATTACHMENT_UPLOAD_OFFSET";
    public const string AttachmentUploadExpired = "ATTACHMENT_UPLOAD_EXPIRED";
    public const string AttachmentUploadIncomplete = "ATTACHMENT_UPLOAD_INCOMPLETE";
    public const string AttachmentContentMismatch = "CONTENT_MISMATCH";
    public const string ValidationError = "VALIDATION_ERROR";
    public const string InvalidTransition = "INVALID_TRANSITION";
    public const string CyclicDependency = "CYCLIC_DEPENDENCY";
    public const string MetricRegression = "METRIC_REGRESSION";
    public const string UnsupportedCapability = "UNSUPPORTED_CAPABILITY";
    public const string RateLimited = "RATE_LIMITED";
    public const string StorageBusy = "STORAGE_BUSY";
    public const string DecisionNotConfigured = "DECISION_NOT_CONFIGURED";
    public const string DecisionUnsupportedCapability = "DECISION_UNSUPPORTED_CAPABILITY";
    public const string DecisionInvalidRequest = "DECISION_INVALID_REQUEST";
    public const string DecisionContentBlocked = "DECISION_CONTENT_BLOCKED";
    public const string DecisionProviderAuthFailed = "DECISION_PROVIDER_AUTH_FAILED";
    public const string DecisionProviderConfigError = "DECISION_PROVIDER_CONFIG_ERROR";
    public const string DecisionRateLimited = "DECISION_RATE_LIMITED";
    public const string DecisionProviderUnavailable = "DECISION_PROVIDER_UNAVAILABLE";
    public const string DecisionProviderTimeout = "DECISION_PROVIDER_TIMEOUT";
    public const string DecisionProxyError = "DECISION_PROXY_ERROR";
    public const string DecisionProviderProtocolError = "DECISION_PROVIDER_PROTOCOL_ERROR";
    public const string KeyVaultSecretUnreadable = "KEY_VAULT_SECRET_UNREADABLE";
    public const string KeyVaultCredentialRevoked = "KEY_VAULT_CREDENTIAL_REVOKED";
    public const string KeyVaultGrantRequired = "KEY_VAULT_GRANT_REQUIRED";
    public const string KeyVaultConsumerUnavailable = "KEY_VAULT_CONSUMER_UNAVAILABLE";
    public const string KeyVaultLeaseExpired = "KEY_VAULT_LEASE_EXPIRED";
    public const string InternalError = "INTERNAL_ERROR";
}

public static class BusinessErrorStatus
{
    /// <summary>HTTP status mapping from the backend contract, section 12.</summary>
    public static int GetHttpStatus(string code) => code switch
    {
        BusinessErrorCodes.ServiceUnreachable => 503,
        BusinessErrorCodes.DesktopUnauthorized => 401,
        BusinessErrorCodes.InvalidCursor => 400,
        BusinessErrorCodes.UnsupportedContractVersion => 400,
        BusinessErrorCodes.Unauthenticated => 401,
        BusinessErrorCodes.TokenRevoked => 401,
        BusinessErrorCodes.Forbidden => 403,
        BusinessErrorCodes.NotFound => 404,
        BusinessErrorCodes.ParentNotFound => 404,
        BusinessErrorCodes.VersionConflict => 409,
        BusinessErrorCodes.IdempotencyConflict => 409,
        BusinessErrorCodes.TaskNotClaimable => 409,
        BusinessErrorCodes.ResourceBusy => 409,
        BusinessErrorCodes.FolderLocked => 409,
        BusinessErrorCodes.ActiveRunExists => 409,
        BusinessErrorCodes.ReviewStale => 409,
        BusinessErrorCodes.ParticipationStale => 409,
        BusinessErrorCodes.ParticipationConflict => 409,
        BusinessErrorCodes.InteractionClosed => 409,
        BusinessErrorCodes.ExecutionApprovalRequired => 409,
        BusinessErrorCodes.ProposalRequired => 409,
        BusinessErrorCodes.DiscoveryConflict => 409,
        BusinessErrorCodes.ReceiverConflict => 409,
        BusinessErrorCodes.RoleInUse => 409,
        BusinessErrorCodes.BranchConflict => 409,
        BusinessErrorCodes.TelemetryConflict => 409,
        BusinessErrorCodes.StaleReport => 409,
        BusinessErrorCodes.UsageGroupConflict => 409,
        BusinessErrorCodes.PayloadTooLarge => 413,
        BusinessErrorCodes.AttachmentUploadOffset => 409,
        BusinessErrorCodes.AttachmentUploadExpired => 410,
        BusinessErrorCodes.AttachmentUploadIncomplete => 409,
        BusinessErrorCodes.AttachmentContentMismatch => 422,
        BusinessErrorCodes.ValidationError => 422,
        BusinessErrorCodes.InvalidTransition => 422,
        BusinessErrorCodes.CyclicDependency => 422,
        BusinessErrorCodes.MetricRegression => 422,
        BusinessErrorCodes.UnsupportedCapability => 422,
        BusinessErrorCodes.RateLimited => 429,
        BusinessErrorCodes.StorageBusy => 503,
        BusinessErrorCodes.DecisionNotConfigured => 409,
        BusinessErrorCodes.DecisionUnsupportedCapability or BusinessErrorCodes.DecisionInvalidRequest or
            BusinessErrorCodes.DecisionContentBlocked or BusinessErrorCodes.DecisionProviderConfigError => 422,
        BusinessErrorCodes.DecisionProviderAuthFailed or BusinessErrorCodes.DecisionProviderProtocolError => 502,
        BusinessErrorCodes.DecisionRateLimited => 429,
        BusinessErrorCodes.DecisionProviderUnavailable or BusinessErrorCodes.DecisionProxyError => 503,
        BusinessErrorCodes.DecisionProviderTimeout => 504,
        BusinessErrorCodes.KeyVaultGrantRequired => 403,
        BusinessErrorCodes.KeyVaultSecretUnreadable or BusinessErrorCodes.KeyVaultCredentialRevoked or BusinessErrorCodes.KeyVaultLeaseExpired => 409,
        BusinessErrorCodes.KeyVaultConsumerUnavailable => 422,
        _ => 500
    };

    public static bool IsRetryable(string code) => code switch
    {
        BusinessErrorCodes.ServiceUnreachable => true,
        BusinessErrorCodes.StorageBusy => true,
        BusinessErrorCodes.RateLimited => true,
        BusinessErrorCodes.DecisionRateLimited or BusinessErrorCodes.DecisionProviderUnavailable or BusinessErrorCodes.DecisionProviderTimeout => true,
        _ => false
    };
}
