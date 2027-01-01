using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.KeyVault;

public static class KeyVaultContract
{
    public const string Capability = "key-vault/1";
    public const int MaxEntriesPerTenant = 256;
    public const int MaxGrantsPerEntry = 64;
    public const int MaxDevicesPerGrant = 16;
    public const int MaxPurposesPerEntryOrGrant = 16;
    public const int MaxDisplayNameChars = 100;
    public const int MaxAccountLabelChars = 120;
    public const int MaxDescriptionChars = 1000;
    public const int MaxNoteChars = 240;
    public const int MaxPurposeChars = 80;
    public const int MaxSiteDomainChars = 253;
    public const int MaxSiteOriginChars = 270;
    public const int MaxSecretChars = 16_384;
    public const int DefaultLeaseSeconds = 60;
    public const int MinLeaseSeconds = 5;
    public const int MaxLeaseSeconds = 300;
}

public static class KeyVaultEntryCategories
{
    public const string General = "general";
    public const string WebsiteAccount = "website_account";
}

public static class KeyVaultWebsitePurposes
{
    public const string BrowserLogin = "browser_login";
}

public static class KeyVaultCredentialKinds
{
    public const string Token = "token";
    public const string ApiKey = "api_key";
    public const string UsernamePassword = "username_password";
}

public static class KeyVaultOwnerKinds
{
    public const string User = "user";
    public const string Agent = "agent";
}

public static class KeyVaultActorKinds
{
    public const string User = "user";
    public const string Agent = "agent";
    public const string System = "system";
}

public static class KeyVaultEntryStatuses
{
    public const string PendingApproval = "pending_approval";
    public const string Active = "active";
    public const string Revoked = "revoked";
}

public static class KeyVaultSecretHealthStates
{
    public const string Ok = "ok";
    public const string Missing = "missing";
    public const string Unreadable = "unreadable";
}

public static class KeyVaultConsumptionStatuses
{
    public const string Supported = "supported";
    public const string NoRegisteredConsumer = "no_registered_consumer";
}

public static class KeyVaultSecretActions
{
    public const string Keep = "keep";
    public const string Replace = "replace";
    public const string Clear = "clear";
}

public static class KeyVaultScopeKinds
{
    public const string AnyAuthorizedSession = "any_authorized_session";
    public const string Project = "project";
    public const string Branch = "branch";
}

public static class KeyVaultGrantStatuses
{
    public const string Active = "active";
    public const string Expired = "expired";
    public const string Revoked = "revoked";
}

public static class KeyVaultUsageStatuses
{
    public const string InUse = "in_use";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Revoked = "revoked";
    public const string Expired = "expired";
    public const string Denied = "denied";
}

public static class KeyVaultAuditActions
{
    public const string EntryCreated = "entry_created";
    public const string EntryUpdated = "entry_updated";
    public const string EntryApproved = "entry_approved";
    public const string EntryRotated = "entry_rotated";
    public const string EntryRevoked = "entry_revoked";
    public const string EntryDeleted = "entry_deleted";
    public const string MetadataRead = "metadata_read";
    public const string GrantSaved = "grant_saved";
    public const string GrantRevoked = "grant_revoked";
    public const string UsageStarted = "usage_started";
    public const string UsageSucceeded = "usage_succeeded";
    public const string UsageFailed = "usage_failed";
    public const string UsageDenied = "usage_denied";
    public const string UsageRevoked = "usage_revoked";
    public const string UsageExpired = "usage_expired";
}

/// <summary>Write-only secret mutation. Command results never echo plaintext; ToString() is redacted.</summary>
public sealed record KeyVaultSecretEdit
{
    [JsonPropertyName("action")]
    public required string Action { get; init; }

    [JsonPropertyName("value")]
    public string? Value { get; init; }

    public override string ToString() => "KeyVaultSecretEdit (credential redacted)";
}

/// <summary>Write-only credential payload for create/update/rotate. ToString() is redacted.</summary>
public sealed record KeyVaultCredentialsDraft
{
    [JsonPropertyName("token")]
    public KeyVaultSecretEdit? Token { get; init; }

    [JsonPropertyName("api_key")]
    public KeyVaultSecretEdit? ApiKey { get; init; }

    [JsonPropertyName("username")]
    public KeyVaultSecretEdit? Username { get; init; }

    [JsonPropertyName("password")]
    public KeyVaultSecretEdit? Password { get; init; }

    public override string ToString() => "KeyVaultCredentialsDraft (redacted)";
}

public sealed record KeyVaultConsumerCapabilityView
{
    [JsonPropertyName("consumer_key")]
    public required string ConsumerKey { get; init; }

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("supported_kinds")]
    public required IReadOnlyList<string> SupportedKinds { get; init; }

    [JsonPropertyName("supported_purposes")]
    public required IReadOnlyList<string> SupportedPurposes { get; init; }
}

public static class KeyVaultConsumerKeys
{
    public const string ReceiverBrowserLogin = "receiver_browser_login";
}

public sealed record KeyVaultGrantDeviceView
{
    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }

    [JsonPropertyName("installation_id")]
    public required Guid InstallationId { get; init; }

    [JsonPropertyName("display_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }
}

public sealed record KeyVaultGrantView
{
    [JsonPropertyName("grant_id")]
    public required Guid GrantId { get; init; }

    [JsonPropertyName("entry_id")]
    public required Guid EntryId { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("agent_display_name")]
    public string? AgentDisplayName { get; init; }

    [JsonPropertyName("scope_kind")]
    public required string ScopeKind { get; init; }

    [JsonPropertyName("project_id")]
    public Guid? ProjectId { get; init; }

    [JsonPropertyName("project_name")]
    public string? ProjectName { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("allowed_purposes")]
    public required IReadOnlyList<string> AllowedPurposes { get; init; }

    [JsonPropertyName("consumer_key")]
    public string? ConsumerKey { get; init; }

    [JsonPropertyName("site_origin")]
    public string? SiteOrigin { get; init; }

    [JsonPropertyName("device_bindings")]
    public IReadOnlyList<KeyVaultGrantDeviceView> DeviceBindings { get; init; } = Array.Empty<KeyVaultGrantDeviceView>();

    [JsonPropertyName("note")]
    public string? Note { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }

    [JsonPropertyName("revoked_at")]
    public DateTimeOffset? RevokedAt { get; init; }
}

/// <summary>Desktop admin only. Match both IDs and secret versions before displaying in Key Vault.</summary>
public sealed record KeyVaultUsernameView
{
    [JsonPropertyName("entry_id")]
    public required Guid EntryId { get; init; }

    [JsonPropertyName("secret_version")]
    public required int SecretVersion { get; init; }

    [JsonPropertyName("username")]
    public required string Username { get; init; }

    public override string ToString() => "KeyVaultUsernameView (username redacted)";
}

/// <summary>Metadata-only credential entry view. Never returns decrypted secret fields or raw usernames.</summary>
public sealed record KeyVaultEntryView
{
    [JsonPropertyName("entry_id")]
    public required Guid EntryId { get; init; }

    [JsonPropertyName("version")]
    public required int Version { get; init; }

    [JsonPropertyName("secret_version")]
    public required int SecretVersion { get; init; }

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("account_label")]
    public string? AccountLabel { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("category")]
    public string Category { get; init; } = KeyVaultEntryCategories.General;

    [JsonPropertyName("site_domain")]
    public string? SiteDomain { get; init; }

    [JsonPropertyName("site_origin")]
    public string? SiteOrigin { get; init; }

    [JsonPropertyName("owner_kind")]
    public required string OwnerKind { get; init; }

    [JsonPropertyName("owner_agent_id")]
    public Guid? OwnerAgentId { get; init; }

    [JsonPropertyName("owner_display_name")]
    public string? OwnerDisplayName { get; init; }

    [JsonPropertyName("created_in_project_id")]
    public Guid? CreatedInProjectId { get; init; }

    [JsonPropertyName("created_in_branch_id")]
    public Guid? CreatedInBranchId { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("allowed_purposes")]
    public required IReadOnlyList<string> AllowedPurposes { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("secret_health")]
    public required string SecretHealth { get; init; }

    [JsonPropertyName("has_secret")]
    public required bool HasSecret { get; init; }

    [JsonPropertyName("has_username")]
    public required bool HasUsername { get; init; }

    [JsonPropertyName("has_password")]
    public required bool HasPassword { get; init; }

    [JsonPropertyName("secret_hint")]
    public string? SecretHint { get; init; }

    [JsonPropertyName("username_hint")]
    public string? UsernameHint { get; init; }

    [JsonPropertyName("consumable")]
    public required bool Consumable { get; init; }

    [JsonPropertyName("consumption_status")]
    public required string ConsumptionStatus { get; init; }

    [JsonPropertyName("supported_consumers")]
    public required IReadOnlyList<string> SupportedConsumers { get; init; }

    [JsonPropertyName("active_lease_count")]
    public required int ActiveLeaseCount { get; init; }

    [JsonPropertyName("grants")]
    public required IReadOnlyList<KeyVaultGrantView> Grants { get; init; }

    [JsonPropertyName("created_at")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("updated_at")]
    public required DateTimeOffset UpdatedAt { get; init; }

    [JsonPropertyName("rotated_at")]
    public DateTimeOffset? RotatedAt { get; init; }

    [JsonPropertyName("revoked_at")]
    public DateTimeOffset? RevokedAt { get; init; }

    [JsonPropertyName("last_used_at")]
    public DateTimeOffset? LastUsedAt { get; init; }
}

public sealed record KeyVaultUsageRecordView
{
    [JsonPropertyName("usage_id")]
    public required Guid UsageId { get; init; }

    [JsonPropertyName("entry_id")]
    public required Guid EntryId { get; init; }

    [JsonPropertyName("entry_display_name")]
    public required string EntryDisplayName { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("category")]
    public string Category { get; init; } = KeyVaultEntryCategories.General;

    [JsonPropertyName("site_domain")]
    public string? SiteDomain { get; init; }

    [JsonPropertyName("site_origin")]
    public string? SiteOrigin { get; init; }

    [JsonPropertyName("grant_id")]
    public Guid? GrantId { get; init; }

    [JsonPropertyName("secret_version")]
    public required int SecretVersion { get; init; }

    [JsonPropertyName("consumer_key")]
    public string? ConsumerKey { get; init; }

    [JsonPropertyName("agent_id")]
    public Guid? AgentId { get; init; }

    [JsonPropertyName("agent_display_name")]
    public string? AgentDisplayName { get; init; }

    [JsonPropertyName("membership_id")]
    public Guid? MembershipId { get; init; }

    [JsonPropertyName("connector_id")]
    public Guid? ConnectorId { get; init; }

    [JsonPropertyName("project_id")]
    public Guid? ProjectId { get; init; }

    [JsonPropertyName("project_name")]
    public string? ProjectName { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("native_session_ref")]
    public string? NativeSessionRef { get; init; }

    [JsonPropertyName("purpose")]
    public required string Purpose { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("outcome_code")]
    public string? OutcomeCode { get; init; }

    [JsonPropertyName("is_active_session")]
    public required bool IsActiveSession { get; init; }

    [JsonPropertyName("started_at")]
    public required DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("completed_at")]
    public DateTimeOffset? CompletedAt { get; init; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; init; }

    [JsonPropertyName("device_connector_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DeviceConnectorId { get; init; }

    [JsonPropertyName("device_installation_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DeviceInstallationId { get; init; }

    [JsonPropertyName("device_display_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceDisplayName { get; init; }
}

/// <summary>Immutable fixed access/grant/mutation log unaffected by later editable entry descriptions.</summary>
public sealed record KeyVaultAccessLogView
{
    [JsonPropertyName("audit_id")]
    public required Guid AuditId { get; init; }

    [JsonPropertyName("entry_id")]
    public required Guid EntryId { get; init; }

    [JsonPropertyName("entry_display_name_snapshot")]
    public required string EntryDisplayNameSnapshot { get; init; }

    [JsonPropertyName("category")]
    public string Category { get; init; } = KeyVaultEntryCategories.General;

    [JsonPropertyName("site_domain_snapshot")]
    public string? SiteDomainSnapshot { get; init; }

    [JsonPropertyName("site_origin_snapshot")]
    public string? SiteOriginSnapshot { get; init; }

    [JsonPropertyName("grant_id")]
    public Guid? GrantId { get; init; }

    [JsonPropertyName("usage_id")]
    public Guid? UsageId { get; init; }

    [JsonPropertyName("action")]
    public required string Action { get; init; }

    [JsonPropertyName("actor_kind")]
    public required string ActorKind { get; init; }

    [JsonPropertyName("actor_agent_id")]
    public Guid? ActorAgentId { get; init; }

    [JsonPropertyName("actor_display_name_snapshot")]
    public string? ActorDisplayNameSnapshot { get; init; }

    [JsonPropertyName("target_agent_id")]
    public Guid? TargetAgentId { get; init; }

    [JsonPropertyName("target_display_name_snapshot")]
    public string? TargetDisplayNameSnapshot { get; init; }

    [JsonPropertyName("project_id")]
    public Guid? ProjectId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("purpose_snapshot")]
    public string? PurposeSnapshot { get; init; }

    [JsonPropertyName("fixed_summary")]
    public required string FixedSummary { get; init; }

    [JsonPropertyName("sanitized_note")]
    public string? SanitizedNote { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("occurred_at")]
    public required DateTimeOffset OccurredAt { get; init; }

    [JsonPropertyName("device_connector_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DeviceConnectorId { get; init; }

    [JsonPropertyName("device_installation_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DeviceInstallationId { get; init; }

    [JsonPropertyName("device_display_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceDisplayName { get; init; }
}

/// <summary>Browser-password-manager style grouping for website_account entries sharing a canonical domain.</summary>
public sealed record KeyVaultWebsiteDomainGroupView
{
    [JsonPropertyName("site_domain")]
    public required string SiteDomain { get; init; }

    [JsonPropertyName("origins")]
    public required IReadOnlyList<string> Origins { get; init; }

    [JsonPropertyName("total_accounts")]
    public required int TotalAccounts { get; init; }

    [JsonPropertyName("active_accounts")]
    public required int ActiveAccounts { get; init; }

    [JsonPropertyName("pending_approval_accounts")]
    public required int PendingApprovalAccounts { get; init; }

    [JsonPropertyName("revoked_accounts")]
    public required int RevokedAccounts { get; init; }

    [JsonPropertyName("granted_friends_count")]
    public required int GrantedFriendsCount { get; init; }

    [JsonPropertyName("active_lease_count")]
    public required int ActiveLeaseCount { get; init; }

    [JsonPropertyName("entry_ids")]
    public required IReadOnlyList<Guid> EntryIds { get; init; }

    [JsonPropertyName("latest_updated_at")]
    public required DateTimeOffset LatestUpdatedAt { get; init; }

    [JsonPropertyName("latest_used_at")]
    public DateTimeOffset? LatestUsedAt { get; init; }
}

public sealed record KeyVaultCatalogView
{
    [JsonPropertyName("consumers")]
    public required IReadOnlyList<KeyVaultConsumerCapabilityView> Consumers { get; init; }

    [JsonPropertyName("entries")]
    public required IReadOnlyList<KeyVaultEntryView> Entries { get; init; }

    [JsonPropertyName("active_sessions")]
    public required IReadOnlyList<KeyVaultUsageRecordView> ActiveSessions { get; init; }

    [JsonPropertyName("website_domains")]
    public IReadOnlyList<KeyVaultWebsiteDomainGroupView> WebsiteDomains { get; init; } = Array.Empty<KeyVaultWebsiteDomainGroupView>();
}

public sealed record KeyVaultFriendCatalogView
{
    [JsonPropertyName("consumers")]
    public required IReadOnlyList<KeyVaultConsumerCapabilityView> Consumers { get; init; }

    [JsonPropertyName("entries")]
    public required IReadOnlyList<KeyVaultEntryView> Entries { get; init; }

    [JsonPropertyName("website_domains")]
    public IReadOnlyList<KeyVaultWebsiteDomainGroupView> WebsiteDomains { get; init; } = Array.Empty<KeyVaultWebsiteDomainGroupView>();
}

public sealed record CreateKeyVaultEntryCommand
{
    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("account_label")]
    public string? AccountLabel { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("category")]
    public string? Category { get; init; }

    [JsonPropertyName("site_domain")]
    public string? SiteDomain { get; init; }

    [JsonPropertyName("site_origin")]
    public string? SiteOrigin { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("allowed_purposes")]
    public IReadOnlyList<string>? AllowedPurposes { get; init; }

    [JsonPropertyName("project_id")]
    public Guid? ProjectId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("credentials")]
    public required KeyVaultCredentialsDraft Credentials { get; init; }

    public override string ToString() => "CreateKeyVaultEntryCommand (credentials redacted)";
}

public sealed record UpdateKeyVaultEntryCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("account_label")]
    public string? AccountLabel { get; init; }

    [JsonPropertyName("site_domain")]
    public string? SiteDomain { get; init; }

    [JsonPropertyName("site_origin")]
    public string? SiteOrigin { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("allowed_purposes")]
    public IReadOnlyList<string>? AllowedPurposes { get; init; }

    [JsonPropertyName("credentials")]
    public KeyVaultCredentialsDraft? Credentials { get; init; }

    public override string ToString() => "UpdateKeyVaultEntryCommand (credentials redacted)";
}

public sealed record UpdateKeyVaultEntryMetadataCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("account_label")]
    public string? AccountLabel { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("allowed_purposes")]
    public IReadOnlyList<string>? AllowedPurposes { get; init; }
}

public sealed record ApproveKeyVaultEntryCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }
}

public sealed record RotateKeyVaultEntryCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("expected_secret_version")]
    public required int ExpectedSecretVersion { get; init; }

    [JsonPropertyName("credentials")]
    public required KeyVaultCredentialsDraft Credentials { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }

    public override string ToString() => "RotateKeyVaultEntryCommand (credentials redacted)";
}

public sealed record RevokeKeyVaultEntryCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

public sealed record DeleteKeyVaultEntryCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }
}

public sealed record SaveKeyVaultGrantCommand
{
    [JsonPropertyName("grant_id")]
    public Guid? GrantId { get; init; }

    [JsonPropertyName("expected_version")]
    public int? ExpectedVersion { get; init; }

    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("scope_kind")]
    public required string ScopeKind { get; init; }

    [JsonPropertyName("project_id")]
    public Guid? ProjectId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("allowed_purposes")]
    public required IReadOnlyList<string> AllowedPurposes { get; init; }

    [JsonPropertyName("consumer_key")]
    public string? ConsumerKey { get; init; }

    [JsonPropertyName("site_origin")]
    public string? SiteOrigin { get; init; }

    [JsonPropertyName("allowed_receiver_connector_ids")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? AllowedReceiverConnectorIds { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }

    [JsonPropertyName("expires_at")]
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed record RevokeKeyVaultGrantCommand
{
    [JsonPropertyName("expected_version")]
    public required int ExpectedVersion { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

public sealed record RevokeKeyVaultLeaseCommand
{
    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

public sealed record KeyVaultAuditQuery
{
    [JsonPropertyName("entry_id")]
    public Guid? EntryId { get; init; }

    [JsonPropertyName("agent_id")]
    public Guid? AgentId { get; init; }

    [JsonPropertyName("project_id")]
    public Guid? ProjectId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("category")]
    public string? Category { get; init; }

    [JsonPropertyName("site_domain")]
    public string? SiteDomain { get; init; }

    [JsonPropertyName("site_origin")]
    public string? SiteOrigin { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonPropertyName("action")]
    public string? Action { get; init; }

    [JsonPropertyName("active_only")]
    public bool ActiveOnly { get; init; }

    [JsonPropertyName("cursor")]
    public string? Cursor { get; init; }
}

public sealed record BrowserLoginRequest
{
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("receiver_instance_id")]
    public required Guid ReceiverInstanceId { get; init; }

    [JsonPropertyName("generation")]
    public required long Generation { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("preview_id")]
    public required Guid PreviewId { get; init; }

    [JsonPropertyName("entry_id")]
    public required Guid EntryId { get; init; }

    [JsonPropertyName("grant_id")]
    public Guid? GrantId { get; init; }

    [JsonPropertyName("site_origin")]
    public required string SiteOrigin { get; init; }

    [JsonPropertyName("lease_seconds")]
    public int? LeaseSeconds { get; init; }

    [JsonPropertyName("native_session_ref")]
    public string? NativeSessionRef { get; init; }
}

public sealed record BrowserLoginResult
{
    [JsonPropertyName("usage_id")]
    public required Guid UsageId { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("outcome_code")]
    public string? OutcomeCode { get; init; }

    [JsonPropertyName("site_origin")]
    public string? SiteOrigin { get; init; }

    [JsonPropertyName("actual_origin")]
    public string? ActualOrigin { get; init; }

    [JsonPropertyName("safe_summary")]
    public string? SafeSummary { get; init; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset StartedAt { get; init; }

    [JsonPropertyName("completed_at")]
    public DateTimeOffset? CompletedAt { get; init; }
}
