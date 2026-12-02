namespace HarnessHub.Domain;

/// <summary>
/// Metadata-only Key Vault entry record. Encrypted secret payloads live exclusively in
/// <see cref="KeyVaultSecretField"/> so ordinary listings and audit queries never project them.
/// </summary>
public sealed class KeyVaultEntry
{
    private KeyVaultEntry() { }

    public Guid Id { get; private set; }
    public int Version { get; private set; }
    public int SecretVersion { get; private set; }
    public string DisplayName { get; private set; } = string.Empty;
    public string? AccountLabel { get; private set; }
    public string Kind { get; private set; } = string.Empty;
    public string Category { get; private set; } = "general";
    public string? SiteDomain { get; private set; }
    public string? SiteOrigin { get; private set; }
    public string OwnerKind { get; private set; } = string.Empty;
    public Guid? OwnerAgentId { get; private set; }
    public string CreatedByPrincipalId { get; private set; } = string.Empty;
    public Guid? CreatedByConnectorId { get; private set; }
    public Guid? CreatedInProjectId { get; private set; }
    public Guid? CreatedInBranchId { get; private set; }
    public string? Description { get; private set; }
    public List<string> AllowedPurposes { get; private set; } = new();
    public string Status { get; private set; } = "pending_approval";
    public bool HasToken { get; private set; }
    public bool HasApiKey { get; private set; }
    public bool HasUsername { get; private set; }
    public bool HasPassword { get; private set; }
    public string? SecretHint { get; private set; }
    public string? UsernameHint { get; private set; }
    public string SecretHealth { get; private set; } = "ok";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? RotatedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }

    public static KeyVaultEntry Create(
        Guid id,
        string displayName,
        string? accountLabel,
        string kind,
        string ownerKind,
        Guid? ownerAgentId,
        string createdByPrincipalId,
        Guid? createdByConnectorId,
        Guid? createdInProjectId,
        Guid? createdInBranchId,
        string? description,
        IReadOnlyList<string> allowedPurposes,
        string initialStatus,
        DateTimeOffset now,
        string category = "general",
        string? siteDomain = null,
        string? siteOrigin = null) =>
        new()
        {
            Id = id,
            Version = 1,
            SecretVersion = 1,
            DisplayName = displayName,
            AccountLabel = accountLabel,
            Kind = kind,
            Category = category,
            SiteDomain = siteDomain,
            SiteOrigin = siteOrigin,
            OwnerKind = ownerKind,
            OwnerAgentId = ownerAgentId,
            CreatedByPrincipalId = createdByPrincipalId,
            CreatedByConnectorId = createdByConnectorId,
            CreatedInProjectId = createdInProjectId,
            CreatedInBranchId = createdInBranchId,
            Description = description,
            AllowedPurposes = allowedPurposes.ToList(),
            Status = initialStatus,
            SecretHealth = "missing",
            CreatedAt = now,
            UpdatedAt = now
        };

    public void UpdateMetadata(
        string displayName,
        string? accountLabel,
        string? description,
        IReadOnlyList<string> allowedPurposes,
        DateTimeOffset now,
        string? siteDomain = null,
        string? siteOrigin = null)
    {
        DisplayName = displayName;
        AccountLabel = accountLabel;
        if (Category == "website_account" && siteDomain is not null && siteOrigin is not null)
        {
            SiteDomain = siteDomain;
            SiteOrigin = siteOrigin;
        }
        Description = description;
        AllowedPurposes = allowedPurposes.ToList();
        Version = checked(Version + 1);
        UpdatedAt = now;
    }

    public void ApplySecretState(
        int secretVersion,
        bool hasToken,
        bool hasApiKey,
        bool hasUsername,
        bool hasPassword,
        string? secretHint,
        string? usernameHint,
        string secretHealth,
        bool isRotation,
        DateTimeOffset now,
        bool bumpVersion = true)
    {
        SecretVersion = secretVersion;
        HasToken = hasToken;
        HasApiKey = hasApiKey;
        HasUsername = hasUsername;
        HasPassword = hasPassword;
        SecretHint = secretHint;
        UsernameHint = usernameHint;
        SecretHealth = secretHealth;
        if (isRotation) RotatedAt = now;
        if (bumpVersion) Version = checked(Version + 1);
        UpdatedAt = now;
    }

    public void MarkUnreadable(DateTimeOffset now)
    {
        SecretHealth = "unreadable";
        UpdatedAt = now;
    }

    public void Approve(DateTimeOffset now)
    {
        Status = "active";
        Version = checked(Version + 1);
        UpdatedAt = now;
    }

    public void Revoke(DateTimeOffset now)
    {
        Status = "revoked";
        RevokedAt ??= now;
        Version = checked(Version + 1);
        UpdatedAt = now;
    }

    public void Delete(DateTimeOffset now)
    {
        if (Status != "revoked")
        {
            Status = "revoked";
            RevokedAt ??= now;
        }
        HasToken = false;
        HasApiKey = false;
        HasUsername = false;
        HasPassword = false;
        SecretHint = null;
        UsernameHint = null;
        SecretHealth = "missing";
        DeletedAt ??= now;
        Version = checked(Version + 1);
        UpdatedAt = now;
    }
}

/// <summary>Encrypted ciphertext slot for a single secret field of a Key Vault entry.</summary>
public sealed class KeyVaultSecretField
{
    private KeyVaultSecretField() { }

    public Guid EntryId { get; private set; }
    public string FieldKey { get; private set; } = string.Empty;
    public int SecretVersion { get; private set; }
    public string Ciphertext { get; private set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; private set; }

    public static KeyVaultSecretField Create(Guid entryId, string fieldKey, int secretVersion, string ciphertext, DateTimeOffset now) =>
        new()
        {
            EntryId = entryId,
            FieldKey = fieldKey,
            SecretVersion = secretVersion,
            Ciphertext = ciphertext,
            UpdatedAt = now
        };

    public void UpdateCiphertext(int secretVersion, string ciphertext, DateTimeOffset now)
    {
        SecretVersion = secretVersion;
        Ciphertext = ciphertext;
        UpdatedAt = now;
    }
}

/// <summary>Explicit user-configured authorization scoping one Key Vault entry to a friend, purpose, and session/branch.</summary>
public sealed class KeyVaultGrant
{
    private KeyVaultGrant() { }

    public Guid Id { get; private set; }
    public Guid EntryId { get; private set; }
    public int Version { get; private set; }
    public Guid AgentId { get; private set; }
    public string ScopeKind { get; private set; } = "project";
    public Guid? ProjectId { get; private set; }
    public Guid? BranchId { get; private set; }
    public List<string> AllowedPurposes { get; private set; } = new();
    public string? ConsumerKey { get; private set; }
    public string? SiteOrigin { get; private set; }
    public string? DeviceBindingsJson { get; private set; }
    public string? Note { get; private set; }
    public string Status { get; private set; } = "active";
    public DateTimeOffset? ExpiresAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }

    public static KeyVaultGrant Create(
        Guid id,
        Guid entryId,
        Guid agentId,
        string scopeKind,
        Guid? projectId,
        Guid? branchId,
        IReadOnlyList<string> allowedPurposes,
        string? consumerKey,
        string? note,
        DateTimeOffset? expiresAt,
        DateTimeOffset now,
        string? siteOrigin = null,
        string? deviceBindingsJson = null) =>
        new()
        {
            Id = id,
            EntryId = entryId,
            Version = 1,
            AgentId = agentId,
            ScopeKind = scopeKind,
            ProjectId = projectId,
            BranchId = branchId,
            AllowedPurposes = allowedPurposes.ToList(),
            ConsumerKey = consumerKey,
            SiteOrigin = siteOrigin,
            DeviceBindingsJson = deviceBindingsJson,
            Note = note,
            Status = "active",
            ExpiresAt = expiresAt,
            CreatedAt = now,
            UpdatedAt = now
        };

    public void Update(
        string scopeKind,
        Guid? projectId,
        Guid? branchId,
        IReadOnlyList<string> allowedPurposes,
        string? consumerKey,
        string? note,
        DateTimeOffset? expiresAt,
        DateTimeOffset now,
        string? siteOrigin = null,
        bool updateDeviceBindings = false,
        string? deviceBindingsJson = null)
    {
        ScopeKind = scopeKind;
        ProjectId = projectId;
        BranchId = branchId;
        AllowedPurposes = allowedPurposes.ToList();
        ConsumerKey = consumerKey;
        SiteOrigin = siteOrigin;
        if (updateDeviceBindings) DeviceBindingsJson = deviceBindingsJson;
        Note = note;
        ExpiresAt = expiresAt;
        Version = checked(Version + 1);
        UpdatedAt = now;
    }

    public void Revoke(DateTimeOffset now)
    {
        Status = "revoked";
        RevokedAt ??= now;
        Version = checked(Version + 1);
        UpdatedAt = now;
    }
}

/// <summary>
/// Execution/consumption ledger for trusted-boundary credential usage and denied attempts.
/// Metadata reads never insert rows here.
/// </summary>
public sealed class KeyVaultUsageLog
{
    private KeyVaultUsageLog() { }

    public Guid Id { get; private set; }
    public Guid EntryId { get; private set; }
    public string EntryDisplayNameSnapshot { get; private set; } = string.Empty;
    public string CredentialKindSnapshot { get; private set; } = string.Empty;
    public string CategorySnapshot { get; private set; } = "general";
    public string? SiteDomainSnapshot { get; private set; }
    public string? SiteOriginSnapshot { get; private set; }
    public Guid? GrantId { get; private set; }
    public int SecretVersion { get; private set; }
    public string? ConsumerKey { get; private set; }
    public Guid? AgentId { get; private set; }
    public string? AgentDisplayNameSnapshot { get; private set; }
    public Guid? MembershipId { get; private set; }
    public Guid? ConnectorId { get; private set; }
    public Guid? ProjectId { get; private set; }
    public string? ProjectNameSnapshot { get; private set; }
    public Guid? BranchId { get; private set; }
    public string? NativeSessionRef { get; private set; }
    public string Purpose { get; private set; } = string.Empty;
    public string? SanitizedNote { get; private set; }
    public string Status { get; private set; } = "in_use";
    public string? OutcomeCode { get; private set; }
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public DateTimeOffset? ExpiresAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public Guid? DeviceConnectorId { get; private set; }
    public Guid? DeviceInstallationId { get; private set; }
    public string? DeviceDisplayName { get; private set; }

    public static KeyVaultUsageLog StartInUse(
        Guid id,
        Guid entryId,
        string entryDisplayNameSnapshot,
        string credentialKindSnapshot,
        Guid grantId,
        int secretVersion,
        string consumerKey,
        Guid agentId,
        string? agentDisplayNameSnapshot,
        Guid? membershipId,
        Guid? connectorId,
        Guid? projectId,
        string? projectNameSnapshot,
        Guid? branchId,
        string? nativeSessionRef,
        string purpose,
        string? sanitizedNote,
        DateTimeOffset startedAt,
        DateTimeOffset expiresAt,
        string categorySnapshot = "general",
        string? siteDomainSnapshot = null,
        string? siteOriginSnapshot = null,
        Guid? deviceConnectorId = null,
        Guid? deviceInstallationId = null,
        string? deviceDisplayName = null) =>
        new()
        {
            Id = id,
            EntryId = entryId,
            EntryDisplayNameSnapshot = entryDisplayNameSnapshot,
            CredentialKindSnapshot = credentialKindSnapshot,
            CategorySnapshot = categorySnapshot,
            SiteDomainSnapshot = siteDomainSnapshot,
            SiteOriginSnapshot = siteOriginSnapshot,
            GrantId = grantId,
            SecretVersion = secretVersion,
            ConsumerKey = consumerKey,
            AgentId = agentId,
            AgentDisplayNameSnapshot = agentDisplayNameSnapshot,
            MembershipId = membershipId,
            ConnectorId = connectorId,
            ProjectId = projectId,
            ProjectNameSnapshot = projectNameSnapshot,
            BranchId = branchId,
            NativeSessionRef = nativeSessionRef,
            Purpose = purpose,
            SanitizedNote = sanitizedNote,
            Status = "in_use",
            StartedAt = startedAt,
            ExpiresAt = expiresAt,
            DeviceConnectorId = deviceConnectorId,
            DeviceInstallationId = deviceInstallationId,
            DeviceDisplayName = deviceDisplayName
        };

    public static KeyVaultUsageLog RecordDenied(
        Guid id,
        Guid entryId,
        string entryDisplayNameSnapshot,
        string credentialKindSnapshot,
        Guid? grantId,
        int secretVersion,
        string? consumerKey,
        Guid? agentId,
        string? agentDisplayNameSnapshot,
        Guid? membershipId,
        Guid? connectorId,
        Guid? projectId,
        string? projectNameSnapshot,
        Guid? branchId,
        string? nativeSessionRef,
        string purpose,
        string? sanitizedNote,
        string outcomeCode,
        DateTimeOffset now,
        string categorySnapshot = "general",
        string? siteDomainSnapshot = null,
        string? siteOriginSnapshot = null,
        Guid? deviceConnectorId = null,
        Guid? deviceInstallationId = null,
        string? deviceDisplayName = null) =>
        new()
        {
            Id = id,
            EntryId = entryId,
            EntryDisplayNameSnapshot = entryDisplayNameSnapshot,
            CredentialKindSnapshot = credentialKindSnapshot,
            CategorySnapshot = categorySnapshot,
            SiteDomainSnapshot = siteDomainSnapshot,
            SiteOriginSnapshot = siteOriginSnapshot,
            GrantId = grantId,
            SecretVersion = secretVersion,
            ConsumerKey = consumerKey,
            AgentId = agentId,
            AgentDisplayNameSnapshot = agentDisplayNameSnapshot,
            MembershipId = membershipId,
            ConnectorId = connectorId,
            ProjectId = projectId,
            ProjectNameSnapshot = projectNameSnapshot,
            BranchId = branchId,
            NativeSessionRef = nativeSessionRef,
            Purpose = purpose,
            SanitizedNote = sanitizedNote,
            Status = "denied",
            OutcomeCode = outcomeCode,
            StartedAt = now,
            CompletedAt = now,
            DeviceConnectorId = deviceConnectorId,
            DeviceInstallationId = deviceInstallationId,
            DeviceDisplayName = deviceDisplayName
        };

    public void MarkSucceeded(DateTimeOffset now, string? outcomeCode = null)
    {
        Status = "succeeded";
        OutcomeCode = outcomeCode;
        CompletedAt = now;
    }

    public void MarkFailed(string outcomeCode, DateTimeOffset now)
    {
        Status = "failed";
        OutcomeCode = outcomeCode;
        CompletedAt = now;
    }

    public void MarkRevoked(string outcomeCode, DateTimeOffset now)
    {
        Status = "revoked";
        OutcomeCode = outcomeCode;
        RevokedAt ??= now;
        CompletedAt ??= now;
    }

    public void MarkExpired(DateTimeOffset now)
    {
        Status = "expired";
        OutcomeCode = "lease_expired";
        CompletedAt ??= now;
    }
}

/// <summary>
/// Immutable append-only audit log recording lifecycle mutations, authorization changes,
/// metadata reads, and consumption outcomes with frozen snapshots independent of editable descriptions.
/// </summary>
public sealed class KeyVaultAuditLog
{
    private KeyVaultAuditLog() { }

    public Guid Id { get; private set; }
    public Guid EntryId { get; private set; }
    public string EntryDisplayNameSnapshot { get; private set; } = string.Empty;
    public string CategorySnapshot { get; private set; } = "general";
    public string? SiteDomainSnapshot { get; private set; }
    public string? SiteOriginSnapshot { get; private set; }
    public Guid? GrantId { get; private set; }
    public Guid? UsageId { get; private set; }
    public string Action { get; private set; } = string.Empty;
    public string ActorKind { get; private set; } = string.Empty;
    public Guid? ActorAgentId { get; private set; }
    public string? ActorDisplayNameSnapshot { get; private set; }
    public Guid? TargetAgentId { get; private set; }
    public string? TargetDisplayNameSnapshot { get; private set; }
    public Guid? ProjectId { get; private set; }
    public Guid? BranchId { get; private set; }
    public string? PurposeSnapshot { get; private set; }
    public string FixedSummary { get; private set; } = string.Empty;
    public string? SanitizedNote { get; private set; }
    public string Status { get; private set; } = string.Empty;
    public DateTimeOffset OccurredAt { get; private set; }
    public Guid? DeviceConnectorId { get; private set; }
    public Guid? DeviceInstallationId { get; private set; }
    public string? DeviceDisplayName { get; private set; }

    public static KeyVaultAuditLog Create(
        Guid id,
        Guid entryId,
        string entryDisplayNameSnapshot,
        Guid? grantId,
        Guid? usageId,
        string action,
        string actorKind,
        Guid? actorAgentId,
        string? actorDisplayNameSnapshot,
        Guid? targetAgentId,
        string? targetDisplayNameSnapshot,
        Guid? projectId,
        Guid? branchId,
        string? purposeSnapshot,
        string fixedSummary,
        string? sanitizedNote,
        string status,
        DateTimeOffset occurredAt,
        string categorySnapshot = "general",
        string? siteDomainSnapshot = null,
        string? siteOriginSnapshot = null,
        Guid? deviceConnectorId = null,
        Guid? deviceInstallationId = null,
        string? deviceDisplayName = null) =>
        new()
        {
            Id = id,
            EntryId = entryId,
            EntryDisplayNameSnapshot = entryDisplayNameSnapshot,
            CategorySnapshot = categorySnapshot,
            SiteDomainSnapshot = siteDomainSnapshot,
            SiteOriginSnapshot = siteOriginSnapshot,
            GrantId = grantId,
            UsageId = usageId,
            Action = action,
            ActorKind = actorKind,
            ActorAgentId = actorAgentId,
            ActorDisplayNameSnapshot = actorDisplayNameSnapshot,
            TargetAgentId = targetAgentId,
            TargetDisplayNameSnapshot = targetDisplayNameSnapshot,
            ProjectId = projectId,
            BranchId = branchId,
            PurposeSnapshot = purposeSnapshot,
            FixedSummary = fixedSummary,
            SanitizedNote = sanitizedNote,
            Status = status,
            OccurredAt = occurredAt,
            DeviceConnectorId = deviceConnectorId,
            DeviceInstallationId = deviceInstallationId,
            DeviceDisplayName = deviceDisplayName
        };
}
