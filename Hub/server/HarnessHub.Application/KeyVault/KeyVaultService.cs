using System.Security.Cryptography;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Application.Serialization;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.KeyVault;

/// <summary>
/// Tenant-scoped Key Vault coordination: isolated encrypted credentials, user/friend ownership,
/// per-friend/purpose/session grants, rotation/revocation, immutable access logs, and real consumer execution.
/// </summary>
public sealed partial class KeyVaultService : IKeyVaultService
{
    private static readonly string[] TokenFields = ["token"];
    private static readonly string[] ApiKeyFields = ["api_key"];
    private static readonly string[] UsernamePasswordFields = ["username", "password"];

    private readonly IDataSessionFactory sessions;
    private readonly CommandExecutor executor;
    private readonly IPrincipalAccessor accessor;
    private readonly IClock clock;
    private readonly IKeyVaultSecretProtector secretProtector;
    private readonly IReadOnlyDictionary<string, IKeyVaultConsumer> consumers;
    private readonly HarnessHubServerOptions serverOptions;
    private readonly IConnectorAuthenticator authenticator;
    private readonly BrowserPreviewService browserPreviews;

    public KeyVaultService(
        IDataSessionFactory sessions,
        CommandExecutor executor,
        IPrincipalAccessor accessor,
        IClock clock,
        IKeyVaultSecretProtector secretProtector,
        IEnumerable<IKeyVaultConsumer> consumers,
        HarnessHubServerOptions serverOptions,
        IConnectorAuthenticator authenticator,
        BrowserPreviewService browserPreviews)
    {
        this.sessions = sessions;
        this.executor = executor;
        this.accessor = accessor;
        this.clock = clock;
        this.secretProtector = secretProtector;
        this.consumers = consumers.ToDictionary(c => c.Descriptor.ConsumerKey, StringComparer.Ordinal);
        this.serverOptions = serverOptions;
        this.authenticator = authenticator;
        this.browserPreviews = browserPreviews;
    }

    private void RequireAdmin()
    {
        if (!accessor.Current.IsAdmin)
            throw Fail.Forbidden("Key Vault administration is available only to the desktop administrator.");
    }

    // ------------------------------------------------------------------ Desktop Administration

    public async Task<KeyVaultCatalogView> GetCatalogAsync(CancellationToken cancellationToken = default)
    {
        RequireAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var now = clock.UtcNow;
        var entries = session.QueryNoTracking<KeyVaultEntry>()
            .Where(item => item.DeletedAt == null)
            .OrderByDescending(item => item.UpdatedAt)
            .ToList();
        var entryIds = entries.Select(item => item.Id).ToHashSet();
        var grants = session.QueryNoTracking<KeyVaultGrant>()
            .Where(item => entryIds.Contains(item.EntryId))
            .OrderByDescending(item => item.UpdatedAt)
            .ToList();
        var activeUsages = session.QueryNoTracking<KeyVaultUsageLog>()
            .Where(item => item.Status == KeyVaultUsageStatuses.InUse)
            .OrderByDescending(item => item.StartedAt)
            .ToList()
            .Where(item => IsEffectivelyActive(item, now))
            .ToList();

        var agentNames = LoadAgentNames(session, entries.Select(e => e.OwnerAgentId)
            .Concat(grants.Select(g => (Guid?)g.AgentId))
            .Concat(activeUsages.Select(u => u.AgentId)));
        var projectNames = LoadProjectNames(session, grants.Select(g => g.ProjectId)
            .Concat(activeUsages.Select(u => u.ProjectId)));

        var leaseCounts = activeUsages.GroupBy(u => u.EntryId).ToDictionary(g => g.Key, g => g.Count());
        var grantMap = grants.GroupBy(g => g.EntryId).ToDictionary(g => g.Key, g => (IReadOnlyList<KeyVaultGrant>)g.ToArray());
        var lastUsedByEntry = LoadLastUsedAtByEntry(session, entryIds);

        return new KeyVaultCatalogView
        {
            Consumers = ConsumerViews(),
            Entries = entries.Select(entry => ToEntryView(
                entry,
                grantMap.GetValueOrDefault(entry.Id, Array.Empty<KeyVaultGrant>()),
                leaseCounts.GetValueOrDefault(entry.Id, 0),
                lastUsedByEntry.GetValueOrDefault(entry.Id),
                includeUsernameHint: true,
                agentNames,
                projectNames,
                now)).ToArray(),
            ActiveSessions = activeUsages.Select(u => ToUsageView(u, agentNames, projectNames, now)).ToArray(),
            WebsiteDomains = BuildWebsiteDomainGroups(entries, grantMap, leaseCounts, lastUsedByEntry, now, friendOnlyAgentId: null)
        };
    }

    internal async Task<IReadOnlyList<KeyVaultUsernameView>> GetAdminUsernamesAsync(string category, CancellationToken cancellationToken)
    {
        RequireAdmin();
        if (category is not (KeyVaultEntryCategories.General or KeyVaultEntryCategories.WebsiteAccount))
            throw Fail.Validation("category must be general or website_account.", "category");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        // Filter before materialization. This query must never fetch passwords, tokens or API keys.
        var rows = from entry in session.QueryNoTracking<KeyVaultEntry>()
                   join field in session.QueryNoTracking<KeyVaultSecretField>() on entry.Id equals field.EntryId
                   where entry.DeletedAt == null && entry.Category == category &&
                         entry.Kind == KeyVaultCredentialKinds.UsernamePassword &&
                         entry.HasUsername && field.FieldKey == "username" && field.SecretVersion == entry.SecretVersion
                   select new { field.EntryId, field.SecretVersion, field.Ciphertext };

        var usernames = new List<KeyVaultUsernameView>();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                usernames.Add(new KeyVaultUsernameView
                {
                    EntryId = row.EntryId,
                    SecretVersion = row.SecretVersion,
                    Username = UnprotectSafe(row.EntryId, row.SecretVersion, "username", row.Ciphertext)
                });
            }
            catch (BusinessException ex) when (ex.Code == BusinessErrorCodes.KeyVaultSecretUnreadable)
            {
                // The desktop falls back to this entry's hint. A failed read never changes its state.
            }
        }
        return usernames;
    }

    public async Task<KeyVaultEntryView> GetAdminEntryAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        RequireAdmin();
        if (entryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var entry = session.QueryNoTracking<KeyVaultEntry>()
            .SingleOrDefault(item => item.Id == entryId && item.DeletedAt == null)
            ?? throw Fail.NotFound("Key vault entry");
        var now = clock.UtcNow;
        var grants = session.QueryNoTracking<KeyVaultGrant>()
            .Where(item => item.EntryId == entryId)
            .OrderByDescending(item => item.UpdatedAt)
            .ToList();
        var activeCount = session.QueryNoTracking<KeyVaultUsageLog>()
            .Where(item => item.EntryId == entryId && item.Status == KeyVaultUsageStatuses.InUse)
            .ToList()
            .Count(item => IsEffectivelyActive(item, now));
        var lastUsedAt = LoadLastUsedAtByEntry(session, [entry.Id]).GetValueOrDefault(entry.Id);
        var agentNames = LoadAgentNames(session, grants.Select(g => (Guid?)g.AgentId).Append(entry.OwnerAgentId));
        var projectNames = LoadProjectNames(session, grants.Select(g => g.ProjectId));
        return ToEntryView(entry, grants, activeCount, lastUsedAt, includeUsernameHint: true, agentNames, projectNames, now);
    }

    public Task<CommandResult<KeyVaultEntryView>> CreateAdminEntryAsync(
        CreateKeyVaultEntryCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteAdminAsync("admin.key_vault.entries.create", null, options, command,
            context =>
            {
                context.RequireAdmin();
                return Task.FromResult(CreateEntryCore(
                    context.Session,
                    context.Principal,
                    command,
                    KeyVaultOwnerKinds.User,
                    ownerAgentId: null,
                    createdInProjectId: command.ProjectId,
                    createdInBranchId: command.BranchId,
                    initialStatus: KeyVaultEntryStatuses.Active,
                    actorKind: KeyVaultOwnerKinds.User,
                    actorAgentId: null,
                    actorDisplayName: null,
                    context.Now));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                context.RequireAdmin();
                return Task.CompletedTask;
            });

    public Task<CommandResult<KeyVaultEntryView>> UpdateAdminEntryAsync(
        Guid entryId,
        UpdateKeyVaultEntryCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteAdminAsync("admin.key_vault.entries.update", null, options,
            new { entryId, command },
            async context =>
            {
                context.RequireAdmin();
                if (entryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");
                if (command is null) throw Fail.Validation("An entry update payload is required.");

                var entry = RequireEntryForUpdate(context.Session, entryId, command.ExpectedVersion);
                var existingRows = context.Session.Query<KeyVaultSecretField>()
                    .Where(item => item.EntryId == entry.Id)
                    .ToDictionary(item => item.FieldKey, StringComparer.Ordinal);
                var knownSecrets = ReadExistingPlaintextsBestEffort(entry, existingRows)
                    .Concat(ExtractDraftPlaintexts(command.Credentials));
                KeyVaultSanitizer.RejectSecretInMetadata(
                    knownSecrets,
                    command.DisplayName,
                    command.AccountLabel,
                    command.Description,
                    command.AllowedPurposes,
                    siteDomain: command.SiteDomain,
                    siteOrigin: command.SiteOrigin);

                var displayName = KeyVaultSanitizer.ValidateDisplayName(command.DisplayName);
                var accountLabel = KeyVaultSanitizer.NormalizeAccountLabel(command.AccountLabel);
                if (accountLabel is null && entry.Category == KeyVaultEntryCategories.WebsiteAccount)
                    accountLabel = entry.AccountLabel ?? GenerateWebsiteAccountLabel(entry.Id);
                var description = KeyVaultSanitizer.NormalizeDescription(command.Description);
                var purposes = KeyVaultSanitizer.NormalizePurposes(command.AllowedPurposes, requireNonEmpty: false, "allowed_purposes");

                string? nextSiteDomain = null;
                string? nextSiteOrigin = null;
                var previousSiteDomain = entry.SiteDomain;
                var previousSiteOrigin = entry.SiteOrigin;
                var originChanged = false;
                if (entry.Category == KeyVaultEntryCategories.General)
                {
                    _ = KeyVaultSanitizer.ValidateAndNormalizeWebsiteBinding(
                        KeyVaultEntryCategories.General,
                        entry.Kind,
                        command.SiteOrigin,
                        command.SiteDomain);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(command.SiteOrigin))
                    {
                        (nextSiteDomain, nextSiteOrigin) = KeyVaultSanitizer.ValidateAndNormalizeWebsiteBinding(
                            entry.Category,
                            entry.Kind,
                            command.SiteOrigin,
                            command.SiteDomain);
                    }
                    else
                    {
                        nextSiteDomain = entry.SiteDomain;
                        nextSiteOrigin = entry.SiteOrigin;
                        if (!string.IsNullOrWhiteSpace(command.SiteDomain))
                        {
                            var explicitDomain = KeyVaultSanitizer.NormalizeWebsiteHost(command.SiteDomain, "site_domain");
                            if (!string.Equals(explicitDomain, entry.SiteDomain, StringComparison.Ordinal))
                                throw Fail.Validation("Provide matching site_origin when changing the website domain.", "site_domain");
                        }
                    }

                    EnsureUniqueWebsiteAccountLabel(
                        context.Session,
                        entry.Category,
                        nextSiteDomain,
                        accountLabel,
                        excludeEntryId: entry.Id);
                    originChanged = !string.Equals(previousSiteOrigin, nextSiteOrigin, StringComparison.Ordinal);
                }

                entry.UpdateMetadata(displayName, accountLabel, description, purposes, context.Now, nextSiteDomain, nextSiteOrigin);
                var secretChanged = false;
                if (command.Credentials is not null)
                {
                    secretChanged = ApplySecretEdits(
                        context.Session,
                        entry,
                        command.Credentials,
                        requireAllPresent: entry.Status == KeyVaultEntryStatuses.Active,
                        isRotation: false,
                        context.Now,
                        bumpEntryVersion: false);
                }

                if (originChanged)
                {
                    var activeGrants = context.Session.Query<KeyVaultGrant>()
                        .Where(g => g.EntryId == entry.Id && g.Status == KeyVaultGrantStatuses.Active)
                        .ToList();
                    if (activeGrants.Count > 0)
                    {
                        var grantedAgents = LoadAgentNames(context.Session, activeGrants.Select(g => (Guid?)g.AgentId));
                        foreach (var grant in activeGrants)
                        {
                            grant.Revoke(context.Now);
                            context.Session.Add(KeyVaultAuditLog.Create(
                                Guid.NewGuid(),
                                entry.Id,
                                entry.DisplayName,
                                grantId: grant.Id,
                                usageId: null,
                                action: KeyVaultAuditActions.GrantRevoked,
                                actorKind: KeyVaultActorKinds.User,
                                actorAgentId: null,
                                actorDisplayNameSnapshot: null,
                                targetAgentId: grant.AgentId,
                                targetDisplayNameSnapshot: grantedAgents.GetValueOrDefault(grant.AgentId),
                                projectId: grant.ProjectId,
                                branchId: grant.BranchId,
                                purposeSnapshot: null,
                                fixedSummary: "Administrator changed website origin and revoked existing grant.",
                                sanitizedNote: "site_origin_changed",
                                status: grant.Status,
                                occurredAt: context.Now,
                                categorySnapshot: entry.Category,
                                siteDomainSnapshot: previousSiteDomain,
                                siteOriginSnapshot: previousSiteOrigin));
                        }
                    }

                    RevokeActiveLeases(context.Session, entry.Id, grantId: null, "site_origin_changed", context.Now,
                        entry.DisplayName, KeyVaultActorKinds.User, null, null,
                        entry.Category, previousSiteDomain, previousSiteOrigin);
                }

                if (secretChanged)
                {
                    RevokeActiveLeases(context.Session, entry.Id, grantId: null, "credential_updated", context.Now,
                        entry.DisplayName, KeyVaultActorKinds.User, null, null,
                        entry.Category, entry.SiteDomain, entry.SiteOrigin);
                }

                context.Session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(),
                    entry.Id,
                    entry.DisplayName,
                    grantId: null,
                    usageId: null,
                    action: secretChanged ? KeyVaultAuditActions.EntryRotated : KeyVaultAuditActions.EntryUpdated,
                    actorKind: KeyVaultActorKinds.User,
                    actorAgentId: null,
                    actorDisplayNameSnapshot: null,
                    targetAgentId: entry.OwnerAgentId,
                    targetDisplayNameSnapshot: LoadAgentName(context.Session, entry.OwnerAgentId),
                    projectId: null,
                    branchId: null,
                    purposeSnapshot: null,
                    fixedSummary: secretChanged
                        ? $"Administrator updated metadata and rotated secret (secret_version={entry.SecretVersion})."
                        : originChanged
                            ? "Administrator updated website origin and entry metadata."
                            : "Administrator updated entry metadata.",
                    sanitizedNote: null,
                    status: entry.Status,
                    occurredAt: context.Now,
                    categorySnapshot: entry.Category,
                    siteDomainSnapshot: entry.SiteDomain,
                    siteOriginSnapshot: entry.SiteOrigin));

                await context.Session.SaveChangesAsync(cancellationToken);
                return BuildAdminEntryView(context.Session, entry, context.Now);
            },
            cancellationToken: cancellationToken,
            authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<KeyVaultEntryView>> ApproveEntryAsync(
        Guid entryId,
        ApproveKeyVaultEntryCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteAdminAsync("admin.key_vault.entries.approve", null, options,
            new { entryId, command },
            async context =>
            {
                context.RequireAdmin();
                if (entryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");
                if (command is null) throw Fail.Validation("An approval payload is required.");

                var entry = RequireEntryForUpdate(context.Session, entryId, command.ExpectedVersion);
                if (entry.Status == KeyVaultEntryStatuses.Revoked)
                    throw new BusinessException(BusinessErrorCodes.KeyVaultCredentialRevoked, "A revoked Key Vault entry cannot be approved.");
                if (entry.Status == KeyVaultEntryStatuses.Active)
                    throw Fail.InvalidTransition("The Key Vault entry is already active.");
                if (!HasRequiredSecretFields(entry))
                    throw Fail.Validation("Required credential fields must be set before activating the entry.", "credentials");
                if (entry.SecretHealth == KeyVaultSecretHealthStates.Unreadable)
                    throw new BusinessException(BusinessErrorCodes.KeyVaultSecretUnreadable, "Replace or rotate unreadable credentials before activating.");

                var approveRows = context.Session.QueryNoTracking<KeyVaultSecretField>()
                    .Where(item => item.EntryId == entry.Id)
                    .ToDictionary(item => item.FieldKey, StringComparer.Ordinal);
                KeyVaultSanitizer.RejectSecretInMetadata(
                    ReadExistingPlaintextsBestEffort(entry, approveRows),
                    noteOrReason: command.Note);

                entry.Approve(context.Now);
                var note = KeyVaultSanitizer.SanitizeNote(command.Note);
                context.Session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(),
                    entry.Id,
                    entry.DisplayName,
                    grantId: null,
                    usageId: null,
                    action: KeyVaultAuditActions.EntryApproved,
                    actorKind: KeyVaultOwnerKinds.User,
                    actorAgentId: null,
                    actorDisplayNameSnapshot: null,
                    targetAgentId: entry.OwnerAgentId,
                    targetDisplayNameSnapshot: LoadAgentName(context.Session, entry.OwnerAgentId),
                    projectId: entry.CreatedInProjectId,
                    branchId: entry.CreatedInBranchId,
                    purposeSnapshot: null,
                    fixedSummary: "Administrator approved Key Vault entry.",
                    sanitizedNote: note,
                    status: entry.Status,
                    occurredAt: context.Now,
                    categorySnapshot: entry.Category,
                    siteDomainSnapshot: entry.SiteDomain,
                    siteOriginSnapshot: entry.SiteOrigin));

                await context.Session.SaveChangesAsync(cancellationToken);
                return BuildAdminEntryView(context.Session, entry, context.Now);
            },
            cancellationToken: cancellationToken,
            authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<KeyVaultEntryView>> RotateEntryAsync(
        Guid entryId,
        RotateKeyVaultEntryCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteAdminAsync("admin.key_vault.entries.rotate", null, options,
            new { entryId, command },
            async context =>
            {
                context.RequireAdmin();
                if (entryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");
                if (command is null) throw Fail.Validation("A rotation payload is required.");

                var entry = RequireEntryForUpdate(context.Session, entryId, command.ExpectedVersion);
                if (entry.SecretVersion != command.ExpectedSecretVersion)
                    throw Fail.VersionConflict(command.ExpectedSecretVersion, entry.SecretVersion, "key_vault_secret");
                if (entry.Status == KeyVaultEntryStatuses.Revoked)
                    throw new BusinessException(BusinessErrorCodes.KeyVaultCredentialRevoked, "A revoked Key Vault entry cannot be rotated.");

                var rotateExistingRows = context.Session.QueryNoTracking<KeyVaultSecretField>()
                    .Where(item => item.EntryId == entry.Id)
                    .ToDictionary(item => item.FieldKey, StringComparer.Ordinal);
                KeyVaultSanitizer.RejectSecretInMetadata(
                    ReadExistingPlaintextsBestEffort(entry, rotateExistingRows).Concat(ExtractDraftPlaintexts(command.Credentials)),
                    noteOrReason: command.Note);

                var changed = ApplySecretEdits(
                    context.Session,
                    entry,
                    command.Credentials,
                    requireAllPresent: true,
                    isRotation: true,
                    context.Now,
                    bumpEntryVersion: true);
                if (!changed)
                    throw Fail.Validation("Provide replacement credential values when rotating.", "credentials");

                RevokeActiveLeases(context.Session, entry.Id, grantId: null, "credential_rotated", context.Now,
                    entry.DisplayName, KeyVaultOwnerKinds.User, null, null,
                    entry.Category, entry.SiteDomain, entry.SiteOrigin);
                var note = KeyVaultSanitizer.SanitizeNote(command.Note, ExtractDraftPlaintexts(command.Credentials));
                context.Session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(),
                    entry.Id,
                    entry.DisplayName,
                    grantId: null,
                    usageId: null,
                    action: KeyVaultAuditActions.EntryRotated,
                    actorKind: KeyVaultOwnerKinds.User,
                    actorAgentId: null,
                    actorDisplayNameSnapshot: null,
                    targetAgentId: entry.OwnerAgentId,
                    targetDisplayNameSnapshot: LoadAgentName(context.Session, entry.OwnerAgentId),
                    projectId: null,
                    branchId: null,
                    purposeSnapshot: null,
                    fixedSummary: $"Administrator rotated credential to secret_version={entry.SecretVersion}.",
                    sanitizedNote: note,
                    status: entry.Status,
                    occurredAt: context.Now,
                    categorySnapshot: entry.Category,
                    siteDomainSnapshot: entry.SiteDomain,
                    siteOriginSnapshot: entry.SiteOrigin));

                await context.Session.SaveChangesAsync(cancellationToken);
                return BuildAdminEntryView(context.Session, entry, context.Now);
            },
            cancellationToken: cancellationToken,
            authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<KeyVaultEntryView>> RevokeAdminEntryAsync(
        Guid entryId,
        RevokeKeyVaultEntryCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteAdminAsync("admin.key_vault.entries.revoke", null, options,
            new { entryId, command },
            async context =>
            {
                context.RequireAdmin();
                if (entryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");
                if (command is null) throw Fail.Validation("A revocation payload is required.");

                var entry = RequireEntryForUpdate(context.Session, entryId, command.ExpectedVersion);
                if (entry.Status == KeyVaultEntryStatuses.Revoked)
                    throw new BusinessException(BusinessErrorCodes.KeyVaultCredentialRevoked, "The Key Vault entry is already revoked.");

                var revokeRows = context.Session.QueryNoTracking<KeyVaultSecretField>()
                    .Where(item => item.EntryId == entry.Id)
                    .ToDictionary(item => item.FieldKey, StringComparer.Ordinal);
                KeyVaultSanitizer.RejectSecretInMetadata(
                    ReadExistingPlaintextsBestEffort(entry, revokeRows),
                    noteOrReason: command.Reason,
                    noteFieldName: "reason");

                entry.Revoke(context.Now);
                var activeGrants = context.Session.Query<KeyVaultGrant>()
                    .Where(g => g.EntryId == entry.Id && g.Status == KeyVaultGrantStatuses.Active)
                    .ToList();
                foreach (var grant in activeGrants)
                {
                    grant.Revoke(context.Now);
                }

                RevokeActiveLeases(context.Session, entry.Id, grantId: null, "entry_revoked", context.Now,
                    entry.DisplayName, KeyVaultOwnerKinds.User, null, null,
                    entry.Category, entry.SiteDomain, entry.SiteOrigin);
                var note = KeyVaultSanitizer.SanitizeNote(command.Reason);
                context.Session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(),
                    entry.Id,
                    entry.DisplayName,
                    grantId: null,
                    usageId: null,
                    action: KeyVaultAuditActions.EntryRevoked,
                    actorKind: KeyVaultOwnerKinds.User,
                    actorAgentId: null,
                    actorDisplayNameSnapshot: null,
                    targetAgentId: entry.OwnerAgentId,
                    targetDisplayNameSnapshot: LoadAgentName(context.Session, entry.OwnerAgentId),
                    projectId: null,
                    branchId: null,
                    purposeSnapshot: null,
                    fixedSummary: "Administrator revoked Key Vault entry.",
                    sanitizedNote: note,
                    status: entry.Status,
                    occurredAt: context.Now,
                    categorySnapshot: entry.Category,
                    siteDomainSnapshot: entry.SiteDomain,
                    siteOriginSnapshot: entry.SiteOrigin));

                await context.Session.SaveChangesAsync(cancellationToken);
                return BuildAdminEntryView(context.Session, entry, context.Now);
            },
            cancellationToken: cancellationToken,
            authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<OkResult>> DeleteAdminEntryAsync(
        Guid entryId,
        DeleteKeyVaultEntryCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteAdminAsync("admin.key_vault.entries.delete", null, options,
            new { entryId, command },
            context =>
            {
                context.RequireAdmin();
                if (entryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");
                if (command is null) throw Fail.Validation("A delete payload is required.");

                var entry = RequireEntryForUpdate(context.Session, entryId, command.ExpectedVersion);
                entry.Delete(context.Now);
                var activeGrants = context.Session.Query<KeyVaultGrant>()
                    .Where(g => g.EntryId == entry.Id && g.Status == KeyVaultGrantStatuses.Active)
                    .ToList();
                foreach (var grant in activeGrants) grant.Revoke(context.Now);

                RevokeActiveLeases(context.Session, entry.Id, grantId: null, "entry_deleted", context.Now,
                    entry.DisplayName, KeyVaultOwnerKinds.User, null, null,
                    entry.Category, entry.SiteDomain, entry.SiteOrigin);

                var secrets = context.Session.Query<KeyVaultSecretField>()
                    .Where(item => item.EntryId == entry.Id)
                    .ToList();
                foreach (var secret in secrets) context.Session.Remove(secret);

                context.Session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(),
                    entry.Id,
                    entry.DisplayName,
                    grantId: null,
                    usageId: null,
                    action: KeyVaultAuditActions.EntryDeleted,
                    actorKind: KeyVaultOwnerKinds.User,
                    actorAgentId: null,
                    actorDisplayNameSnapshot: null,
                    targetAgentId: entry.OwnerAgentId,
                    targetDisplayNameSnapshot: LoadAgentName(context.Session, entry.OwnerAgentId),
                    projectId: null,
                    branchId: null,
                    purposeSnapshot: null,
                    fixedSummary: "Administrator deleted Key Vault entry and wiped stored ciphertext.",
                    sanitizedNote: null,
                    status: "deleted",
                    occurredAt: context.Now,
                    categorySnapshot: entry.Category,
                    siteDomainSnapshot: entry.SiteDomain,
                    siteOriginSnapshot: entry.SiteOrigin));

                return Task.FromResult(new OkResult { Ok = true });
            },
            cancellationToken: cancellationToken,
            authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<KeyVaultEntryView>> SaveGrantAsync(
        Guid entryId,
        SaveKeyVaultGrantCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteAdminAsync("admin.key_vault.grants.save", null, options,
            new { entryId, command },
            async context =>
            {
                context.RequireAdmin();
                if (entryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");
                if (command is null) throw Fail.Validation("A grant payload is required.");

                var entry = context.Session.Query<KeyVaultEntry>()
                    .SingleOrDefault(item => item.Id == entryId && item.DeletedAt == null)
                    ?? throw Fail.NotFound("Key vault entry");
                if (entry.Status == KeyVaultEntryStatuses.Revoked)
                    throw new BusinessException(BusinessErrorCodes.KeyVaultCredentialRevoked, "Cannot grant access to a revoked Key Vault entry.");
                if (entry.Status != KeyVaultEntryStatuses.Active)
                    throw Fail.InvalidTransition("Approve the Key Vault entry before granting usage.");
                if (!HasRequiredSecretFields(entry))
                    throw Fail.Validation("Required credential fields must be stored before granting usage.", "credentials");

                if (command.AgentId == Guid.Empty) throw Fail.Validation("agent_id is required.", "agent_id");
                var agent = context.Session.Query<Agent>().SingleOrDefault(a => a.Id == command.AgentId)
                    ?? throw Fail.NotFound("Agent");
                if (agent.Archived)
                    throw Fail.Validation("Cannot grant Key Vault access to an archived friend.", "agent_id");

                var scopeKind = KeyVaultSanitizer.ValidateScopeKind(command.ScopeKind);
                Guid? projectId = null;
                Guid? branchId = null;
                if (scopeKind == KeyVaultScopeKinds.AnyAuthorizedSession)
                {
                    if (command.ProjectId is not null || command.BranchId is not null)
                        throw Fail.Validation("project_id and branch_id must be omitted when scope_kind is any_authorized_session.", "scope_kind");
                }
                else
                {
                    if (command.ProjectId is not { } pid || pid == Guid.Empty)
                        throw Fail.Validation("project_id is required for project and branch grants.", "project_id");
                    var project = context.Session.Query<Project>().SingleOrDefault(p => p.Id == pid && p.ArchivedAt == null)
                        ?? throw Fail.NotFound("Project");
                    if (project.TeamId != agent.TeamId)
                        throw Fail.Validation("The granted friend and project must belong to the same team.", "project_id");
                    projectId = pid;
                    if (scopeKind == KeyVaultScopeKinds.Branch)
                    {
                        if (command.BranchId is not { } bid || bid == Guid.Empty)
                            throw Fail.Validation("branch_id is required for branch grants.", "branch_id");
                        var branch = context.Session.Query<ConversationBranch>()
                            .SingleOrDefault(b => b.BranchId == bid && b.ProjectId == pid && b.DeletedAt == null)
                            ?? throw Fail.NotFound("Branch");
                        branchId = branch.BranchId;
                    }
                    else if (command.BranchId is not null)
                    {
                        throw Fail.Validation("branch_id must be omitted when scope_kind is project.", "branch_id");
                    }
                }

                var purposes = KeyVaultSanitizer.NormalizePurposes(command.AllowedPurposes, requireNonEmpty: true, "allowed_purposes");
                var consumerKey = KeyVaultSanitizer.NormalizeConsumerKey(command.ConsumerKey);
                if (consumerKey is not null && !consumers.ContainsKey(consumerKey))
                {
                    throw new BusinessException(BusinessErrorCodes.KeyVaultConsumerUnavailable,
                        "No verified consumer integration matching consumer_key is available.");
                }
                if (consumerKey is not null && consumers.TryGetValue(consumerKey, out var consumer) &&
                    !consumer.Descriptor.SupportedKinds.Contains(entry.Kind, StringComparer.Ordinal))
                {
                    throw Fail.Validation("The selected consumer does not support this credential kind.", "consumer_key");
                }

                if (command.ExpiresAt is { } expires && expires <= context.Now)
                    throw Fail.Validation("expires_at must be in the future.", "expires_at");

                var grantSecretRows = context.Session.QueryNoTracking<KeyVaultSecretField>()
                    .Where(item => item.EntryId == entry.Id)
                    .ToDictionary(item => item.FieldKey, StringComparer.Ordinal);
                KeyVaultSanitizer.RejectSecretInMetadata(
                    ReadExistingPlaintextsBestEffort(entry, grantSecretRows),
                    purposes: command.AllowedPurposes,
                    noteOrReason: command.Note,
                    siteOrigin: command.SiteOrigin);

                string? grantSiteOrigin = null;
                if (entry.Category == KeyVaultEntryCategories.WebsiteAccount)
                {
                    // Saved intranet/HTTP accounts are storage-only: a grant is an autofill permission
                    // and stays limited to public HTTPS origins.
                    try
                    {
                        _ = KeyVaultSanitizer.NormalizeHttpsSiteOrigin(entry.SiteOrigin, "site_origin");
                    }
                    catch (HarnessHubBusinessException)
                    {
                        throw Fail.Validation(
                            "Only public HTTPS website accounts can be granted for browser login.",
                            "site_origin");
                    }

                    if (!string.IsNullOrWhiteSpace(command.SiteOrigin))
                    {
                        var (_, requestedOrigin) = KeyVaultSanitizer.NormalizeHttpsSiteOrigin(command.SiteOrigin, "site_origin");
                        if (!string.Equals(requestedOrigin, entry.SiteOrigin, StringComparison.Ordinal))
                            throw Fail.Validation("Grant site_origin must match the website account's bound site_origin.", "site_origin");
                    }
                    grantSiteOrigin = entry.SiteOrigin;
                }
                else if (!string.IsNullOrWhiteSpace(command.SiteOrigin))
                {
                    throw Fail.Validation("site_origin is only allowed when granting a website_account entry.", "site_origin");
                }

                var sanitizedNote = KeyVaultSanitizer.SanitizeNote(command.Note);
                var existingPlaintexts = ReadExistingPlaintextsBestEffort(entry, grantSecretRows);
                var resolvedDevices = command.AllowedReceiverConnectorIds is null
                    ? null
                    : ResolveGrantDeviceBindings(context.Session, agent.Id, entry.Category, command.AllowedReceiverConnectorIds, existingPlaintexts);
                var serializedDevices = resolvedDevices is null || resolvedDevices.Count == 0
                    ? null
                    : JsonSerializer.Serialize(resolvedDevices, HarnessJson.Options);

                var existingGrants = context.Session.Query<KeyVaultGrant>()
                    .Where(g => g.EntryId == entry.Id)
                    .ToList();

                KeyVaultGrant grant;
                if (command.GrantId is { } gid)
                {
                    grant = existingGrants.SingleOrDefault(g => g.Id == gid)
                        ?? throw Fail.NotFound("Key vault grant");
                    if (grant.Status == KeyVaultGrantStatuses.Revoked)
                        throw Fail.InvalidTransition("A revoked grant cannot be edited; create a new grant.");
                    if (command.ExpectedVersion is { } ev && ev != grant.Version)
                        throw Fail.VersionConflict(ev, grant.Version, "key_vault_grant");
                    if (grant.AgentId != command.AgentId)
                        throw Fail.Validation("Cannot reassign an existing grant to a different friend.", "agent_id");
                    grant.Update(
                        scopeKind,
                        projectId,
                        branchId,
                        purposes,
                        consumerKey,
                        sanitizedNote,
                        command.ExpiresAt,
                        context.Now,
                        grantSiteOrigin,
                        updateDeviceBindings: resolvedDevices is not null,
                        deviceBindingsJson: serializedDevices);
                }
                else
                {
                    if (existingGrants.Count(g => g.Status == KeyVaultGrantStatuses.Active) >= KeyVaultContract.MaxGrantsPerEntry)
                        throw Fail.Validation($"At most {KeyVaultContract.MaxGrantsPerEntry} grants are allowed per entry.", "grants");
                    grant = KeyVaultGrant.Create(Guid.NewGuid(), entry.Id, command.AgentId, scopeKind,
                        projectId, branchId, purposes, consumerKey, sanitizedNote, command.ExpiresAt, context.Now,
                        grantSiteOrigin, serializedDevices);
                    context.Session.Add(grant);
                }

                var auditDevices = ReadGrantDevices(grant.DeviceBindingsJson);
                var singleAuditDevice = auditDevices.Count == 1 ? auditDevices[0] : null;
                context.Session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(),
                    entry.Id,
                    entry.DisplayName,
                    grantId: grant.Id,
                    usageId: null,
                    action: KeyVaultAuditActions.GrantSaved,
                    actorKind: KeyVaultOwnerKinds.User,
                    actorAgentId: null,
                    actorDisplayNameSnapshot: null,
                    targetAgentId: agent.Id,
                    targetDisplayNameSnapshot: agent.Name,
                    projectId: projectId,
                    branchId: branchId,
                    purposeSnapshot: string.Join(",", purposes),
                    fixedSummary: auditDevices.Count > 0
                        ? $"Administrator saved Key Vault grant for '{agent.Name}' ({scopeKind}, devices={auditDevices.Count})."
                        : $"Administrator saved Key Vault grant for '{agent.Name}' ({scopeKind}).",
                    sanitizedNote: sanitizedNote,
                    status: grant.Status,
                    occurredAt: context.Now,
                    categorySnapshot: entry.Category,
                    siteDomainSnapshot: entry.SiteDomain,
                    siteOriginSnapshot: grantSiteOrigin ?? entry.SiteOrigin,
                    deviceConnectorId: singleAuditDevice?.ConnectorId,
                    deviceInstallationId: singleAuditDevice?.InstallationId,
                    deviceDisplayName: singleAuditDevice?.DisplayName));

                await context.Session.SaveChangesAsync(cancellationToken);
                return BuildAdminEntryView(context.Session, entry, context.Now);
            },
            cancellationToken: cancellationToken,
            authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<KeyVaultEntryView>> RevokeGrantAsync(
        Guid entryId,
        Guid grantId,
        RevokeKeyVaultGrantCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteAdminAsync("admin.key_vault.grants.revoke", null, options,
            new { entryId, grantId, command },
            async context =>
            {
                context.RequireAdmin();
                if (entryId == Guid.Empty || grantId == Guid.Empty)
                    throw Fail.Validation("entry_id and grant_id are required.");
                if (command is null) throw Fail.Validation("A revocation payload is required.");

                var entry = context.Session.Query<KeyVaultEntry>()
                    .SingleOrDefault(item => item.Id == entryId && item.DeletedAt == null)
                    ?? throw Fail.NotFound("Key vault entry");
                var grant = context.Session.Query<KeyVaultGrant>()
                    .SingleOrDefault(item => item.Id == grantId && item.EntryId == entryId)
                    ?? throw Fail.NotFound("Key vault grant");
                if (command.ExpectedVersion != grant.Version)
                    throw Fail.VersionConflict(command.ExpectedVersion, grant.Version, "key_vault_grant");
                if (grant.Status == KeyVaultGrantStatuses.Revoked)
                    throw Fail.InvalidTransition("The grant is already revoked.");

                var grantRevokeSecretRows = context.Session.QueryNoTracking<KeyVaultSecretField>()
                    .Where(item => item.EntryId == entry.Id)
                    .ToDictionary(item => item.FieldKey, StringComparer.Ordinal);
                KeyVaultSanitizer.RejectSecretInMetadata(
                    ReadExistingPlaintextsBestEffort(entry, grantRevokeSecretRows),
                    noteOrReason: command.Reason,
                    noteFieldName: "reason");

                grant.Revoke(context.Now);
                RevokeActiveLeases(context.Session, entry.Id, grant.Id, "grant_revoked", context.Now,
                    entry.DisplayName, KeyVaultOwnerKinds.User, null, null,
                    entry.Category, entry.SiteDomain, grant.SiteOrigin ?? entry.SiteOrigin);
                var note = KeyVaultSanitizer.SanitizeNote(command.Reason);
                var targetName = LoadAgentName(context.Session, grant.AgentId);
                context.Session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(),
                    entry.Id,
                    entry.DisplayName,
                    grantId: grant.Id,
                    usageId: null,
                    action: KeyVaultAuditActions.GrantRevoked,
                    actorKind: KeyVaultOwnerKinds.User,
                    actorAgentId: null,
                    actorDisplayNameSnapshot: null,
                    targetAgentId: grant.AgentId,
                    targetDisplayNameSnapshot: targetName,
                    projectId: grant.ProjectId,
                    branchId: grant.BranchId,
                    purposeSnapshot: null,
                    fixedSummary: $"Administrator revoked Key Vault grant for '{targetName ?? grant.AgentId.ToString("D")}'.",
                    sanitizedNote: note,
                    status: grant.Status,
                    occurredAt: context.Now,
                    categorySnapshot: entry.Category,
                    siteDomainSnapshot: entry.SiteDomain,
                    siteOriginSnapshot: grant.SiteOrigin ?? entry.SiteOrigin));

                await context.Session.SaveChangesAsync(cancellationToken);
                return BuildAdminEntryView(context.Session, entry, context.Now);
            },
            cancellationToken: cancellationToken,
            authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public async Task<PageResult<KeyVaultUsageRecordView>> GetUsageHistoryAsync(
        KeyVaultAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        RequireAdmin();
        query ??= new KeyVaultAuditQuery();
        var now = clock.UtcNow;

        DateTimeOffset? beforeAt = null;
        Guid beforeId = default;
        if (!string.IsNullOrWhiteSpace(query.Cursor))
        {
            if (!CursorCodec.TryDecode(query.Cursor, out var decodedAt, out beforeId))
                throw new BusinessException(BusinessErrorCodes.InvalidCursor, "cursor is invalid.");
            beforeAt = decodedAt;
        }

        var filterCategory = string.IsNullOrWhiteSpace(query.Category)
            ? null
            : KeyVaultSanitizer.ValidateCategory(query.Category, defaultToGeneral: false);
        var filterDomain = string.IsNullOrWhiteSpace(query.SiteDomain)
            ? null
            : KeyVaultSanitizer.NormalizeWebsiteHost(query.SiteDomain, "site_domain");
        string? filterOrigin = null;
        if (!string.IsNullOrWhiteSpace(query.SiteOrigin))
            (_, filterOrigin) = KeyVaultSanitizer.NormalizeWebsiteSiteOrigin(query.SiteOrigin, "site_origin");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        IQueryable<KeyVaultUsageLog> q = session.QueryNoTracking<KeyVaultUsageLog>();
        if (query.EntryId is { } eid) q = q.Where(item => item.EntryId == eid);
        if (query.AgentId is { } aid) q = q.Where(item => item.AgentId == aid);
        if (query.ProjectId is { } pid) q = q.Where(item => item.ProjectId == pid);
        if (query.BranchId is { } bid) q = q.Where(item => item.BranchId == bid);
        if (filterCategory is not null) q = q.Where(item => item.CategorySnapshot == filterCategory);
        if (filterDomain is not null) q = q.Where(item => item.SiteDomainSnapshot == filterDomain);
        if (filterOrigin is not null) q = q.Where(item => item.SiteOriginSnapshot == filterOrigin);
        if (query.ActiveOnly)
        {
            q = q.Where(item => item.Status == KeyVaultUsageStatuses.InUse);
        }
        else if (!string.IsNullOrWhiteSpace(query.Status))
        {
            var s = query.Status.Trim();
            if (s == KeyVaultUsageStatuses.Expired)
            {
                q = q.Where(item => item.Status == KeyVaultUsageStatuses.Expired || item.Status == KeyVaultUsageStatuses.InUse);
            }
            else
            {
                q = q.Where(item => item.Status == s);
            }
        }

        // Evaluate effective expiration accurately across SQLite timestamps.
        var allMatching = q.OrderByDescending(item => item.StartedAt).ThenByDescending(item => item.Id).ToList()
            .Where(item =>
            {
                var effectiveStatus = EffectiveUsageStatus(item, now);
                if (query.ActiveOnly && effectiveStatus != KeyVaultUsageStatuses.InUse) return false;
                if (!string.IsNullOrWhiteSpace(query.Status) &&
                    !string.Equals(effectiveStatus, query.Status.Trim(), StringComparison.Ordinal)) return false;
                if (beforeAt is not null)
                {
                    if (item.StartedAt > beforeAt.Value) return false;
                    if (item.StartedAt == beforeAt.Value && item.Id.CompareTo(beforeId) >= 0) return false;
                }
                return true;
            })
            .ToList();

        var pageSize = serverOptions.PageSizeEffective;
        var hasMore = allMatching.Count > pageSize;
        var pageRows = allMatching.Take(pageSize).ToList();
        var agentNames = LoadAgentNames(session, pageRows.Select(r => r.AgentId));
        var projectNames = LoadProjectNames(session, pageRows.Select(r => r.ProjectId));

        return new PageResult<KeyVaultUsageRecordView>
        {
            Items = pageRows.Select(r => ToUsageView(r, agentNames, projectNames, now)).ToArray(),
            NextCursor = hasMore && pageRows.Count > 0 ? CursorCodec.Encode(pageRows[^1].StartedAt, pageRows[^1].Id) : null
        };
    }

    public async Task<PageResult<KeyVaultAccessLogView>> GetAuditLogsAsync(
        KeyVaultAuditQuery query,
        CancellationToken cancellationToken = default)
    {
        RequireAdmin();
        query ??= new KeyVaultAuditQuery();

        DateTimeOffset? beforeAt = null;
        Guid beforeId = default;
        if (!string.IsNullOrWhiteSpace(query.Cursor))
        {
            if (!CursorCodec.TryDecode(query.Cursor, out var decodedAt, out beforeId))
                throw new BusinessException(BusinessErrorCodes.InvalidCursor, "cursor is invalid.");
            beforeAt = decodedAt;
        }

        var filterCategory = string.IsNullOrWhiteSpace(query.Category)
            ? null
            : KeyVaultSanitizer.ValidateCategory(query.Category, defaultToGeneral: false);
        var filterDomain = string.IsNullOrWhiteSpace(query.SiteDomain)
            ? null
            : KeyVaultSanitizer.NormalizeWebsiteHost(query.SiteDomain, "site_domain");
        string? filterOrigin = null;
        if (!string.IsNullOrWhiteSpace(query.SiteOrigin))
            (_, filterOrigin) = KeyVaultSanitizer.NormalizeWebsiteSiteOrigin(query.SiteOrigin, "site_origin");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        IQueryable<KeyVaultAuditLog> q = session.QueryNoTracking<KeyVaultAuditLog>();
        if (query.EntryId is { } eid) q = q.Where(item => item.EntryId == eid);
        if (query.AgentId is { } aid) q = q.Where(item => item.ActorAgentId == aid || item.TargetAgentId == aid);
        if (query.ProjectId is { } pid) q = q.Where(item => item.ProjectId == pid);
        if (query.BranchId is { } bid) q = q.Where(item => item.BranchId == bid);
        if (filterCategory is not null) q = q.Where(item => item.CategorySnapshot == filterCategory);
        if (filterDomain is not null) q = q.Where(item => item.SiteDomainSnapshot == filterDomain);
        if (filterOrigin is not null) q = q.Where(item => item.SiteOriginSnapshot == filterOrigin);
        if (!string.IsNullOrWhiteSpace(query.Action))
        {
            var action = query.Action.Trim();
            q = q.Where(item => item.Action == action);
        }
        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            var status = query.Status.Trim();
            q = q.Where(item => item.Status == status);
        }

        var pageSize = serverOptions.PageSizeEffective;
        var ordered = q.OrderByDescending(item => item.OccurredAt).ThenByDescending(item => item.Id);
        var rows = beforeAt is null
            ? ordered.Take(pageSize + 1).ToList()
            : ordered.Where(item => item.OccurredAt < beforeAt.Value).Take(pageSize + 1).ToList();
        if (beforeAt is not null)
        {
            var ties = q.Where(item => item.OccurredAt == beforeAt.Value).ToList()
                .Where(item => item.Id.CompareTo(beforeId) < 0);
            rows = rows.Concat(ties)
                .OrderByDescending(item => item.OccurredAt)
                .ThenByDescending(item => item.Id)
                .Take(pageSize + 1)
                .ToList();
        }

        var hasMore = rows.Count > pageSize;
        if (hasMore) rows.RemoveAt(rows.Count - 1);

        return new PageResult<KeyVaultAccessLogView>
        {
            Items = rows.Select(ToAuditView).ToArray(),
            NextCursor = hasMore && rows.Count > 0 ? CursorCodec.Encode(rows[^1].OccurredAt, rows[^1].Id) : null
        };
    }

    // ------------------------------------------------------------------ Friend / Connector Endpoints

    public Task<KeyVaultFriendCatalogView> ListVisibleEntriesAsync(
        Guid? projectId = null,
        Guid? branchId = null,
        CancellationToken cancellationToken = default) =>
        ListVisibleEntriesAsync(projectId, branchId, category: null, siteDomain: null, siteOrigin: null, cancellationToken);

    public async Task<KeyVaultFriendCatalogView> ListVisibleEntriesAsync(
        Guid? projectId,
        Guid? branchId,
        string? category,
        string? siteDomain,
        string? siteOrigin,
        CancellationToken cancellationToken = default)
    {
        var filterCategory = string.IsNullOrWhiteSpace(category)
            ? null
            : KeyVaultSanitizer.ValidateCategory(category, defaultToGeneral: false);
        var filterDomain = string.IsNullOrWhiteSpace(siteDomain)
            ? null
            : KeyVaultSanitizer.NormalizeWebsiteHost(siteDomain, "site_domain");
        string? filterOrigin = null;
        if (!string.IsNullOrWhiteSpace(siteOrigin))
            (_, filterOrigin) = KeyVaultSanitizer.NormalizeWebsiteSiteOrigin(siteOrigin, "site_origin");

        var principal = accessor.Current;
        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var caller = RequireFriendCaller(session, principal, projectId, branchId);
        var now = clock.UtcNow;

        var entries = session.QueryNoTracking<KeyVaultEntry>()
            .Where(item => item.DeletedAt == null)
            .OrderByDescending(item => item.UpdatedAt)
            .ToList();
        var entryById = entries.ToDictionary(e => e.Id);
        var activeGrants = session.QueryNoTracking<KeyVaultGrant>()
            .Where(g => g.AgentId == caller.Agent.Id && g.Status == KeyVaultGrantStatuses.Active)
            .ToList()
            .Where(g => (g.ExpiresAt is null || g.ExpiresAt > now) &&
                        entryById.TryGetValue(g.EntryId, out var grantedEntry) &&
                        GrantMatchesEntryBinding(g, grantedEntry))
            .ToList();
        var entriesWithAnyAgentGrant = activeGrants
            .Select(g => g.EntryId)
            .ToHashSet();
        var grantsByEntry = activeGrants
            .Where(g => GrantMatchesSessionScope(g, caller.Project?.Id, caller.EffectiveBranchId))
            .GroupBy(g => g.EntryId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<KeyVaultGrant>)g.ToArray());

        var visible = entries.Where(entry =>
                IsEntryVisibleToFriend(
                    entry,
                    caller,
                    entriesWithAnyAgentGrant.Contains(entry.Id),
                    grantsByEntry.ContainsKey(entry.Id)) &&
                (filterCategory is null || string.Equals(entry.Category, filterCategory, StringComparison.Ordinal)) &&
                (filterDomain is null || string.Equals(entry.SiteDomain, filterDomain, StringComparison.Ordinal)) &&
                (filterOrigin is null || string.Equals(entry.SiteOrigin, filterOrigin, StringComparison.Ordinal)))
            .ToList();

        // Metadata listing is strictly NOT usage: audit only metadata_read, zero UsageLog/in_use records.
        foreach (var entry in visible)
        {
            session.Add(KeyVaultAuditLog.Create(
                Guid.NewGuid(),
                entry.Id,
                entry.DisplayName,
                grantId: null,
                usageId: null,
                action: KeyVaultAuditActions.MetadataRead,
                actorKind: KeyVaultOwnerKinds.Agent,
                actorAgentId: caller.Agent.Id,
                actorDisplayNameSnapshot: caller.Agent.Name,
                targetAgentId: caller.Agent.Id,
                targetDisplayNameSnapshot: caller.Agent.Name,
                projectId: projectId,
                branchId: branchId,
                purposeSnapshot: null,
                fixedSummary: $"Friend '{caller.Agent.Name}' listed Key Vault entry metadata.",
                sanitizedNote: null,
                status: entry.Status,
                occurredAt: now,
                categorySnapshot: entry.Category,
                siteDomainSnapshot: entry.SiteDomain,
                siteOriginSnapshot: entry.SiteOrigin));
        }

        var agentNames = LoadAgentNames(session, visible.Select(e => e.OwnerAgentId).Append(caller.Agent.Id));
        var projectNames = LoadProjectNames(session, grantsByEntry.Values.SelectMany(g => g).Select(g => g.ProjectId));
        var emptyLeases = new Dictionary<Guid, int>();
        var lastUsedByEntry = LoadLastUsedAtByEntry(session, visible.Select(e => e.Id).ToArray());
        var catalog = new KeyVaultFriendCatalogView
        {
            Consumers = ConsumerViews(),
            Entries = visible.Select(entry => ToEntryView(
                entry,
                grantsByEntry.GetValueOrDefault(entry.Id, Array.Empty<KeyVaultGrant>()),
                activeLeaseCount: 0,
                lastUsedByEntry.GetValueOrDefault(entry.Id),
                includeUsernameHint: false,
                agentNames,
                projectNames,
                now)).ToArray(),
            WebsiteDomains = BuildWebsiteDomainGroups(visible, grantsByEntry, emptyLeases, lastUsedByEntry, now, friendOnlyAgentId: caller.Agent.Id)
        };

        if (visible.Count > 0)
        {
            await session.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);
        }

        return catalog;
    }

    public async Task<KeyVaultEntryView> GetVisibleEntryAsync(
        Guid entryId,
        Guid? projectId = null,
        Guid? branchId = null,
        CancellationToken cancellationToken = default)
    {
        if (entryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");
        var principal = accessor.Current;
        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var caller = RequireFriendCaller(session, principal, projectId, branchId);
        var now = clock.UtcNow;

        var entry = session.QueryNoTracking<KeyVaultEntry>()
            .SingleOrDefault(item => item.Id == entryId && item.DeletedAt == null)
            ?? throw Fail.NotFound("Key vault entry");
        var allEntryGrants = session.QueryNoTracking<KeyVaultGrant>()
            .Where(g => g.EntryId == entry.Id && g.AgentId == caller.Agent.Id && g.Status == KeyVaultGrantStatuses.Active)
            .ToList()
            .Where(g => (g.ExpiresAt is null || g.ExpiresAt > now) && GrantMatchesEntryBinding(g, entry))
            .ToArray();
        var grants = allEntryGrants
            .Where(g => GrantMatchesSessionScope(g, caller.Project?.Id, caller.EffectiveBranchId))
            .ToArray();

        if (!IsEntryVisibleToFriend(entry, caller, allEntryGrants.Length > 0, grants.Length > 0))
            throw Fail.NotFound("Key vault entry");

        // Record immutable metadata_read audit; never emits KeyVaultUsageLog or active lease.
        session.Add(KeyVaultAuditLog.Create(
            Guid.NewGuid(),
            entry.Id,
            entry.DisplayName,
            grantId: grants.FirstOrDefault()?.Id,
            usageId: null,
            action: KeyVaultAuditActions.MetadataRead,
            actorKind: KeyVaultOwnerKinds.Agent,
            actorAgentId: caller.Agent.Id,
            actorDisplayNameSnapshot: caller.Agent.Name,
            targetAgentId: caller.Agent.Id,
            targetDisplayNameSnapshot: caller.Agent.Name,
            projectId: projectId,
            branchId: branchId,
            purposeSnapshot: null,
            fixedSummary: $"Friend '{caller.Agent.Name}' inspected Key Vault entry metadata.",
            sanitizedNote: null,
            status: entry.Status,
            occurredAt: now,
            categorySnapshot: entry.Category,
            siteDomainSnapshot: entry.SiteDomain,
            siteOriginSnapshot: entry.SiteOrigin));

        var agentNames = LoadAgentNames(session, new[] { entry.OwnerAgentId, caller.Agent.Id });
        var projectNames = LoadProjectNames(session, grants.Select(g => g.ProjectId));
        var lastUsedAt = LoadLastUsedAtByEntry(session, [entry.Id]).GetValueOrDefault(entry.Id);
        var view = ToEntryView(entry, grants, activeLeaseCount: 0, lastUsedAt, includeUsernameHint: false, agentNames, projectNames, now);

        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);

        return view;
    }

    public Task<CommandResult<KeyVaultEntryView>> CreateFriendEntryAsync(
        CreateKeyVaultEntryCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteGlobalAsync("key_vault.entries.create", options, command,
            context =>
            {
                if (context.Principal.IsAdmin)
                    throw Fail.Forbidden("Use the desktop administration service to create user entries.");
                var caller = RequireFriendCaller(context.Session, context.Principal, command.ProjectId, command.BranchId);
                return Task.FromResult(CreateEntryCore(
                    context.Session,
                    context.Principal,
                    command,
                    KeyVaultOwnerKinds.Agent,
                    ownerAgentId: caller.Agent.Id,
                    createdInProjectId: command.ProjectId,
                    createdInBranchId: command.BranchId,
                    initialStatus: KeyVaultEntryStatuses.PendingApproval,
                    actorKind: KeyVaultOwnerKinds.Agent,
                    actorAgentId: caller.Agent.Id,
                    actorDisplayName: caller.Agent.Name,
                    context.Now));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                if (context.Principal.IsAdmin)
                    throw Fail.Forbidden("Use the desktop administration service to create user entries.");
                _ = RequireFriendCaller(context.Session, context.Principal, command.ProjectId, command.BranchId);
                return Task.CompletedTask;
            });

    public Task<CommandResult<KeyVaultEntryView>> UpdateFriendEntryMetadataAsync(
        Guid entryId,
        UpdateKeyVaultEntryMetadataCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteGlobalAsync("key_vault.entries.update_metadata", options,
            new { entryId, command },
            context =>
            {
                if (context.Principal.IsAdmin)
                    throw Fail.Forbidden("Use the desktop administration service to update entries.");
                var caller = RequireFriendCaller(context.Session, context.Principal, projectId: null, branchId: null);
                if (entryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");
                if (command is null) throw Fail.Validation("An entry metadata payload is required.");

                var entry = context.Session.Query<KeyVaultEntry>()
                    .SingleOrDefault(item => item.Id == entryId && item.DeletedAt == null)
                    ?? throw Fail.NotFound("Key vault entry");
                var hasGrant = context.Session.QueryNoTracking<KeyVaultGrant>().Any(g =>
                    g.EntryId == entry.Id && g.AgentId == caller.Agent.Id && g.Status == KeyVaultGrantStatuses.Active &&
                    (g.ExpiresAt == null || g.ExpiresAt > context.Now));
                if (entry.OwnerKind != KeyVaultOwnerKinds.Agent || entry.OwnerAgentId != caller.Agent.Id)
                    throw hasGrant
                        ? Fail.Forbidden("Friends may only maintain metadata of entries they created.")
                        : Fail.NotFound("Key vault entry");
                if (entry.CreatedInProjectId is not null)
                    caller = RequireFriendCaller(context.Session, context.Principal, entry.CreatedInProjectId, entry.CreatedInBranchId);
                if (entry.Status == KeyVaultEntryStatuses.Revoked)
                    throw new BusinessException(BusinessErrorCodes.KeyVaultCredentialRevoked, "Cannot update a revoked entry.");
                if (command.ExpectedVersion != entry.Version)
                    throw Fail.VersionConflict(command.ExpectedVersion, entry.Version, "key_vault_entry");

                var secretRows = context.Session.QueryNoTracking<KeyVaultSecretField>()
                    .Where(item => item.EntryId == entry.Id)
                    .ToDictionary(item => item.FieldKey, StringComparer.Ordinal);
                KeyVaultSanitizer.RejectSecretInMetadata(
                    ReadExistingPlaintextsBestEffort(entry, secretRows),
                    command.DisplayName,
                    command.AccountLabel,
                    command.Description,
                    command.AllowedPurposes);

                var displayName = KeyVaultSanitizer.ValidateDisplayName(command.DisplayName);
                var accountLabel = KeyVaultSanitizer.NormalizeAccountLabel(command.AccountLabel);
                if (accountLabel is null && entry.Category == KeyVaultEntryCategories.WebsiteAccount)
                    accountLabel = entry.AccountLabel ?? GenerateWebsiteAccountLabel(entry.Id);
                var description = KeyVaultSanitizer.NormalizeDescription(command.Description);
                var purposes = KeyVaultSanitizer.NormalizePurposes(command.AllowedPurposes, requireNonEmpty: false, "allowed_purposes");

                EnsureUniqueWebsiteAccountLabel(
                    context.Session,
                    entry.Category,
                    entry.SiteDomain,
                    accountLabel,
                    excludeEntryId: entry.Id);

                entry.UpdateMetadata(displayName, accountLabel, description, purposes, context.Now);
                context.Session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(),
                    entry.Id,
                    entry.DisplayName,
                    grantId: null,
                    usageId: null,
                    action: KeyVaultAuditActions.EntryUpdated,
                    actorKind: KeyVaultOwnerKinds.Agent,
                    actorAgentId: caller.Agent.Id,
                    actorDisplayNameSnapshot: caller.Agent.Name,
                    targetAgentId: caller.Agent.Id,
                    targetDisplayNameSnapshot: caller.Agent.Name,
                    projectId: entry.CreatedInProjectId,
                    branchId: entry.CreatedInBranchId,
                    purposeSnapshot: null,
                    fixedSummary: $"Friend '{caller.Agent.Name}' updated own entry metadata.",
                    sanitizedNote: null,
                    status: entry.Status,
                    occurredAt: context.Now,
                    categorySnapshot: entry.Category,
                    siteDomainSnapshot: entry.SiteDomain,
                    siteOriginSnapshot: entry.SiteOrigin));

                return Task.FromResult(BuildFriendEntryView(context.Session, entry, caller.Agent.Id, context.Now,
                    caller.Project?.Id, caller.EffectiveBranchId));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                if (context.Principal.IsAdmin)
                    throw Fail.Forbidden("Use the desktop administration service to update entries.");
                _ = RequireFriendCaller(context.Session, context.Principal, null, null);
                return Task.CompletedTask;
            });

    public Task<CommandResult<KeyVaultEntryView>> RevokeOwnPendingEntryAsync(
        Guid entryId,
        RevokeKeyVaultEntryCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteGlobalAsync("key_vault.entries.revoke", options,
            new { entryId, command },
            context =>
            {
                if (context.Principal.IsAdmin)
                    throw Fail.Forbidden("Use the desktop administration service to revoke entries.");
                var caller = RequireFriendCaller(context.Session, context.Principal, projectId: null, branchId: null);
                if (entryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");
                if (command is null) throw Fail.Validation("A revocation payload is required.");

                var entry = context.Session.Query<KeyVaultEntry>()
                    .SingleOrDefault(item => item.Id == entryId && item.DeletedAt == null)
                    ?? throw Fail.NotFound("Key vault entry");
                if (entry.OwnerKind != KeyVaultOwnerKinds.Agent || entry.OwnerAgentId != caller.Agent.Id)
                    throw Fail.NotFound("Key vault entry");
                if (entry.CreatedInProjectId is not null)
                    caller = RequireFriendCaller(context.Session, context.Principal, entry.CreatedInProjectId, entry.CreatedInBranchId);
                if (entry.Status != KeyVaultEntryStatuses.PendingApproval)
                    throw Fail.Forbidden("Only pending entries created by this friend may be withdrawn by the friend.");
                if (command.ExpectedVersion != entry.Version)
                    throw Fail.VersionConflict(command.ExpectedVersion, entry.Version, "key_vault_entry");

                var secretRows = context.Session.QueryNoTracking<KeyVaultSecretField>()
                    .Where(item => item.EntryId == entry.Id)
                    .ToDictionary(item => item.FieldKey, StringComparer.Ordinal);
                KeyVaultSanitizer.RejectSecretInMetadata(
                    ReadExistingPlaintextsBestEffort(entry, secretRows),
                    noteOrReason: command.Reason,
                    noteFieldName: "reason");

                entry.Revoke(context.Now);
                var note = KeyVaultSanitizer.SanitizeNote(command.Reason);
                context.Session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(),
                    entry.Id,
                    entry.DisplayName,
                    grantId: null,
                    usageId: null,
                    action: KeyVaultAuditActions.EntryRevoked,
                    actorKind: KeyVaultOwnerKinds.Agent,
                    actorAgentId: caller.Agent.Id,
                    actorDisplayNameSnapshot: caller.Agent.Name,
                    targetAgentId: caller.Agent.Id,
                    targetDisplayNameSnapshot: caller.Agent.Name,
                    projectId: entry.CreatedInProjectId,
                    branchId: entry.CreatedInBranchId,
                    purposeSnapshot: null,
                    fixedSummary: $"Friend '{caller.Agent.Name}' withdrew pending Key Vault entry.",
                    sanitizedNote: note,
                    status: entry.Status,
                    occurredAt: context.Now,
                    categorySnapshot: entry.Category,
                    siteDomainSnapshot: entry.SiteDomain,
                    siteOriginSnapshot: entry.SiteOrigin));

                return Task.FromResult(BuildFriendEntryView(context.Session, entry, caller.Agent.Id, context.Now,
                    caller.Project?.Id, caller.EffectiveBranchId));
            },
            cancellationToken: cancellationToken,
            authorize: context =>
            {
                if (context.Principal.IsAdmin)
                    throw Fail.Forbidden("Use the desktop administration service to revoke entries.");
                _ = RequireFriendCaller(context.Session, context.Principal, null, null);
                return Task.CompletedTask;
            });

    // ------------------------------------------------------------------ Shared Core & Helpers

    private KeyVaultEntryView CreateEntryCore(
        IDataSession session,
        ExecutionPrincipal principal,
        CreateKeyVaultEntryCommand command,
        string ownerKind,
        Guid? ownerAgentId,
        Guid? createdInProjectId,
        Guid? createdInBranchId,
        string initialStatus,
        string actorKind,
        Guid? actorAgentId,
        string? actorDisplayName,
        DateTimeOffset now)
    {
        if (command is null) throw Fail.Validation("A Key Vault entry payload is required.");
        if (command.Credentials is null) throw Fail.Validation("credentials are required.", "credentials");

        KeyVaultSanitizer.RejectSecretInMetadata(
            ExtractDraftPlaintexts(command.Credentials),
            command.DisplayName,
            command.AccountLabel,
            command.Description,
            command.AllowedPurposes,
            siteDomain: command.SiteDomain,
            siteOrigin: command.SiteOrigin);

        var existingCount = session.Query<KeyVaultEntry>().Count(e => e.DeletedAt == null);
        if (existingCount >= KeyVaultContract.MaxEntriesPerTenant)
            throw Fail.Validation($"At most {KeyVaultContract.MaxEntriesPerTenant} active/stored Key Vault entries are allowed.", "entries");

        var category = KeyVaultSanitizer.ValidateCategory(command.Category);
        var kind = KeyVaultSanitizer.ValidateKind(command.Kind);
        var (siteDomain, siteOrigin) = KeyVaultSanitizer.ValidateAndNormalizeWebsiteBinding(
            category,
            kind,
            command.SiteOrigin,
            command.SiteDomain);
        var displayName = KeyVaultSanitizer.ValidateDisplayName(command.DisplayName);
        var entryId = Guid.NewGuid();
        var accountLabel = KeyVaultSanitizer.NormalizeAccountLabel(command.AccountLabel);
        // The compact website-account editor only asks for address, name and credentials; when the
        // caller omits account_label the server keeps a stable non-sensitive identifier per entry.
        if (accountLabel is null && category == KeyVaultEntryCategories.WebsiteAccount)
            accountLabel = GenerateWebsiteAccountLabel(entryId);
        var description = KeyVaultSanitizer.NormalizeDescription(command.Description);
        var purposes = KeyVaultSanitizer.NormalizePurposes(command.AllowedPurposes, requireNonEmpty: false, "allowed_purposes");

        EnsureUniqueWebsiteAccountLabel(session, category, siteDomain, accountLabel);

        if (createdInProjectId is { } pid)
        {
            if (pid == Guid.Empty) throw Fail.Validation("project_id must be a valid UUID.", "project_id");
            var project = session.QueryNoTracking<Project>().SingleOrDefault(p => p.Id == pid && p.ArchivedAt == null)
                ?? throw Fail.NotFound("Project");
            if (createdInBranchId is { } bid)
            {
                if (bid == Guid.Empty) throw Fail.Validation("branch_id must be a valid UUID.", "branch_id");
                _ = session.QueryNoTracking<ConversationBranch>()
                    .SingleOrDefault(b => b.BranchId == bid && b.ProjectId == pid && b.DeletedAt == null)
                    ?? throw Fail.NotFound("Branch");
            }
        }
        else if (createdInBranchId is not null)
        {
            throw Fail.Validation("project_id is required when branch_id is provided.", "project_id");
        }

        var entry = KeyVaultEntry.Create(
            entryId,
            displayName,
            accountLabel,
            kind,
            ownerKind,
            ownerAgentId,
            principal.PrincipalId,
            principal.ConnectorId,
            createdInProjectId,
            createdInBranchId,
            description,
            purposes,
            initialStatus,
            now,
            category,
            siteDomain,
            siteOrigin);
        session.Add(entry);

        _ = ApplySecretEdits(
            session,
            entry,
            command.Credentials,
            requireAllPresent: true,
            isRotation: false,
            now,
            bumpEntryVersion: false);

        session.Add(KeyVaultAuditLog.Create(
            Guid.NewGuid(),
            entry.Id,
            entry.DisplayName,
            grantId: null,
            usageId: null,
            action: KeyVaultAuditActions.EntryCreated,
            actorKind: actorKind,
            actorAgentId: actorAgentId,
            actorDisplayNameSnapshot: actorDisplayName,
            targetAgentId: ownerAgentId,
            targetDisplayNameSnapshot: actorDisplayName,
            projectId: createdInProjectId,
            branchId: createdInBranchId,
            purposeSnapshot: purposes.Count > 0 ? string.Join(",", purposes) : null,
            fixedSummary: actorKind == KeyVaultOwnerKinds.User
                ? category == KeyVaultEntryCategories.WebsiteAccount
                    ? $"Administrator created website_account Key Vault entry '{entry.DisplayName}' ({siteOrigin})."
                    : $"Administrator created {kind} Key Vault entry '{entry.DisplayName}'."
                : category == KeyVaultEntryCategories.WebsiteAccount
                    ? $"Friend '{actorDisplayName}' submitted website_account Key Vault entry '{entry.DisplayName}' ({siteOrigin}) pending approval."
                    : $"Friend '{actorDisplayName}' submitted {kind} Key Vault entry '{entry.DisplayName}' pending approval.",
            sanitizedNote: null,
            status: entry.Status,
            occurredAt: now,
            categorySnapshot: entry.Category,
            siteDomainSnapshot: entry.SiteDomain,
            siteOriginSnapshot: entry.SiteOrigin));

        return actorKind == KeyVaultOwnerKinds.User
            ? BuildAdminEntryView(session, entry, now)
            : BuildFriendEntryView(session, entry, ownerAgentId!.Value, now, createdInProjectId, createdInBranchId);
    }

    private bool ApplySecretEdits(
        IDataSession session,
        KeyVaultEntry entry,
        KeyVaultCredentialsDraft draft,
        bool requireAllPresent,
        bool isRotation,
        DateTimeOffset now,
        bool bumpEntryVersion)
    {
        var allowedFields = ExpectedFields(entry.Kind);
        var edits = new Dictionary<string, KeyVaultSecretEdit>(StringComparer.Ordinal);
        AddDraftField(edits, "token", draft.Token, allowedFields);
        AddDraftField(edits, "api_key", draft.ApiKey, allowedFields);
        AddDraftField(edits, "username", draft.Username, allowedFields);
        AddDraftField(edits, "password", draft.Password, allowedFields);

        foreach (var (field, edit) in edits)
        {
            if (edit.Action is not (KeyVaultSecretActions.Keep or KeyVaultSecretActions.Replace or KeyVaultSecretActions.Clear))
                throw Fail.Validation("Secret action must be keep, replace, or clear.", field);
            if (edit.Action == KeyVaultSecretActions.Replace)
                KeyVaultSanitizer.ValidateSecretValue(edit.Value, field);
            else if (!string.IsNullOrEmpty(edit.Value))
                throw Fail.Validation("Do not send a value unless action is replace.", field);
        }

        var hasMutation = edits.Values.Any(e => e.Action != KeyVaultSecretActions.Keep);
        var existingRows = session.Query<KeyVaultSecretField>()
            .Where(item => item.EntryId == entry.Id)
            .ToDictionary(item => item.FieldKey, StringComparer.Ordinal);

        var targetSecretVersion = hasMutation
            ? (existingRows.Count == 0 && !isRotation && entry.SecretVersion == 1 ? 1 : checked(entry.SecretVersion + 1))
            : entry.SecretVersion;

        var plainValues = new Dictionary<string, string>(StringComparer.Ordinal);
        var clearFields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in allowedFields)
        {
            var edit = edits.GetValueOrDefault(field);
            if (edit is null || edit.Action == KeyVaultSecretActions.Keep)
            {
                if (existingRows.TryGetValue(field, out var stored) && hasMutation && targetSecretVersion != entry.SecretVersion)
                {
                    plainValues[field] = UnprotectSafe(entry.Id, stored.SecretVersion, field, stored.Ciphertext);
                }
            }
            else if (edit.Action == KeyVaultSecretActions.Replace)
            {
                plainValues[field] = edit.Value!;
            }
            else if (edit.Action == KeyVaultSecretActions.Clear)
            {
                clearFields.Add(field);
            }
        }

        var nextHasToken = WillExist("token", entry.HasToken, edits, existingRows, clearFields);
        var nextHasApiKey = WillExist("api_key", entry.HasApiKey, edits, existingRows, clearFields);
        var nextHasUsername = WillExist("username", entry.HasUsername, edits, existingRows, clearFields);
        var nextHasPassword = WillExist("password", entry.HasPassword, edits, existingRows, clearFields);

        if (requireAllPresent)
        {
            var missing = entry.Kind switch
            {
                KeyVaultCredentialKinds.Token => !nextHasToken ? "token" : null,
                KeyVaultCredentialKinds.ApiKey => !nextHasApiKey ? "api_key" : null,
                KeyVaultCredentialKinds.UsernamePassword => !nextHasUsername ? "username" : (!nextHasPassword ? "password" : null),
                _ => "credentials"
            };
            if (missing is not null)
                throw Fail.Validation($"Required credential field '{missing}' is missing.", missing);
        }

        if (hasMutation)
        {
            foreach (var field in clearFields)
            {
                if (existingRows.TryGetValue(field, out var row))
                {
                    session.Remove(row);
                    existingRows.Remove(field);
                }
            }

            foreach (var (field, plaintext) in plainValues)
            {
                var ciphertext = ProtectSafe(entry.Id, targetSecretVersion, field, plaintext);
                if (existingRows.TryGetValue(field, out var existingRow))
                {
                    existingRow.UpdateCiphertext(targetSecretVersion, ciphertext, now);
                }
                else
                {
                    session.Add(KeyVaultSecretField.Create(entry.Id, field, targetSecretVersion, ciphertext, now));
                }
            }

            var hint = KeyVaultSanitizer.ComputeHint(
                entry.Kind,
                plainValues.GetValueOrDefault("token") ?? (nextHasToken ? entry.SecretHint : null),
                plainValues.GetValueOrDefault("api_key") ?? (nextHasApiKey ? entry.SecretHint : null),
                nextHasUsername,
                nextHasPassword);
            var usernameHint = nextHasUsername
                ? (plainValues.TryGetValue("username", out var nextPlainUsername)
                    ? KeyVaultSanitizer.ComputeUsernameHint(nextPlainUsername)
                    : entry.UsernameHint)
                : null;
            var health = HasRequiredFieldsFlags(entry.Kind, nextHasToken, nextHasApiKey, nextHasUsername, nextHasPassword)
                ? KeyVaultSecretHealthStates.Ok
                : KeyVaultSecretHealthStates.Missing;

            entry.ApplySecretState(
                targetSecretVersion,
                nextHasToken,
                nextHasApiKey,
                nextHasUsername,
                nextHasPassword,
                hint,
                usernameHint,
                health,
                isRotation,
                now,
                bumpEntryVersion);
        }

        return hasMutation;
    }

    private static bool WillExist(
        string field,
        bool currentFlag,
        IReadOnlyDictionary<string, KeyVaultSecretEdit> edits,
        IReadOnlyDictionary<string, KeyVaultSecretField> existingRows,
        IReadOnlySet<string> cleared)
    {
        if (cleared.Contains(field)) return false;
        if (edits.TryGetValue(field, out var edit) && edit.Action == KeyVaultSecretActions.Replace) return true;
        return currentFlag && existingRows.ContainsKey(field);
    }

    private static void AddDraftField(
        IDictionary<string, KeyVaultSecretEdit> target,
        string field,
        KeyVaultSecretEdit? edit,
        string[] allowedFields)
    {
        if (edit is null) return;
        if (!allowedFields.Contains(field, StringComparer.Ordinal))
            throw Fail.Validation($"Field '{field}' is not valid for this credential kind.", field);
        target[field] = edit;
    }

    private static string[] ExpectedFields(string kind) => kind switch
    {
        KeyVaultCredentialKinds.Token => TokenFields,
        KeyVaultCredentialKinds.ApiKey => ApiKeyFields,
        KeyVaultCredentialKinds.UsernamePassword => UsernamePasswordFields,
        _ => Array.Empty<string>()
    };

    private static bool HasRequiredSecretFields(KeyVaultEntry entry) =>
        HasRequiredFieldsFlags(entry.Kind, entry.HasToken, entry.HasApiKey, entry.HasUsername, entry.HasPassword);

    private static bool HasRequiredFieldsFlags(string kind, bool hasToken, bool hasApiKey, bool hasUsername, bool hasPassword) => kind switch
    {
        KeyVaultCredentialKinds.Token => hasToken,
        KeyVaultCredentialKinds.ApiKey => hasApiKey,
        KeyVaultCredentialKinds.UsernamePassword => hasUsername && hasPassword,
        _ => false
    };

    private static KeyVaultEntry RequireEntryForUpdate(IDataSession session, Guid entryId, int expectedVersion)
    {
        var entry = session.Query<KeyVaultEntry>()
            .SingleOrDefault(item => item.Id == entryId && item.DeletedAt == null)
            ?? throw Fail.NotFound("Key vault entry");
        if (expectedVersion != entry.Version)
            throw Fail.VersionConflict(expectedVersion, entry.Version, "key_vault_entry");
        return entry;
    }

    private string ProtectSafe(Guid entryId, int secretVersion, string fieldKey, string plaintext)
    {
        try
        {
            return secretProtector.Protect(entryId, secretVersion, fieldKey, plaintext);
        }
        catch (Exception ex) when (ex is KeyVaultSecretException or CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new BusinessException(BusinessErrorCodes.KeyVaultSecretUnreadable,
                "The Key Vault protection key is unavailable or misconfigured.");
        }
    }

    private string UnprotectSafe(Guid entryId, int secretVersion, string fieldKey, string ciphertext)
    {
        try
        {
            return secretProtector.Unprotect(entryId, secretVersion, fieldKey, ciphertext);
        }
        catch (Exception ex) when (ex is KeyVaultSecretException or CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new BusinessException(BusinessErrorCodes.KeyVaultSecretUnreadable,
                "The stored Key Vault secret is unreadable with the current protection key.");
        }
    }

    private static IReadOnlyList<string> ExtractDraftPlaintexts(KeyVaultCredentialsDraft? draft)
    {
        if (draft is null) return Array.Empty<string>();
        var list = new List<string>(4);
        if (!string.IsNullOrEmpty(draft.Token?.Value)) list.Add(draft.Token.Value);
        if (!string.IsNullOrEmpty(draft.ApiKey?.Value)) list.Add(draft.ApiKey.Value);
        if (!string.IsNullOrEmpty(draft.Username?.Value)) list.Add(draft.Username.Value);
        if (!string.IsNullOrEmpty(draft.Password?.Value)) list.Add(draft.Password.Value);
        return list;
    }

    private IReadOnlyList<string> ReadExistingPlaintextsBestEffort(
        KeyVaultEntry entry,
        IReadOnlyDictionary<string, KeyVaultSecretField> rows)
    {
        if (entry.SecretHealth == KeyVaultSecretHealthStates.Unreadable)
            return Array.Empty<string>();

        var result = new List<string>(rows.Count);
        foreach (var row in rows.Values)
        {
            if (row.SecretVersion != entry.SecretVersion) continue;
            try
            {
                var value = secretProtector.Unprotect(entry.Id, row.SecretVersion, row.FieldKey, row.Ciphertext);
                if (!string.IsNullOrEmpty(value)) result.Add(value);
            }
            catch (Exception ex) when (ex is KeyVaultSecretException or CryptographicException or IOException or UnauthorizedAccessException)
            {
                // Best-effort scan: never block admin cleanup/rotation when an old ciphertext is unreadable.
            }
        }
        return result;
    }

    private static bool GrantMatchesSessionScope(KeyVaultGrant grant, Guid? sessionProjectId, Guid? sessionBranchId) =>
        grant.ScopeKind switch
        {
            KeyVaultScopeKinds.AnyAuthorizedSession => true,
            KeyVaultScopeKinds.Project => sessionProjectId is { } pid && grant.ProjectId == pid,
            KeyVaultScopeKinds.Branch => sessionProjectId is { } pid && grant.ProjectId == pid &&
                                         sessionBranchId is { } bid && grant.BranchId == bid,
            _ => false
        };

    private static bool OriginMatchesSessionScope(KeyVaultEntry entry, Guid? sessionProjectId, Guid? sessionBranchId)
    {
        if (entry.CreatedInProjectId is { } originProjectId)
        {
            if (sessionProjectId != originProjectId) return false;
            if (entry.CreatedInBranchId is { } originBranchId && sessionBranchId != originBranchId)
                return false;
        }
        return true;
    }

    private static bool IsEntryVisibleToFriend(
        KeyVaultEntry entry,
        FriendCallerContext caller,
        bool hasAnyAgentGrant,
        bool hasMatchingGrant)
    {
        if (hasMatchingGrant) return true;
        var isOwner = entry.OwnerKind == KeyVaultOwnerKinds.Agent && entry.OwnerAgentId == caller.Agent.Id;
        if (!isOwner) return false;
        if (hasAnyAgentGrant) return false;
        return OriginMatchesSessionScope(entry, caller.Project?.Id, caller.EffectiveBranchId);
    }

    private sealed record FriendCallerContext(
        Agent Agent,
        Connector Connector,
        Project? Project,
        ProjectMember? Member,
        Guid? EffectiveBranchId);

    private static FriendCallerContext RequireFriendCaller(
        IDataSession session,
        ExecutionPrincipal principal,
        Guid? projectId,
        Guid? branchId)
    {
        if (principal.Kind != PrincipalKind.Connector || principal.AgentId is not { } agentId || principal.ConnectorId is not { } connectorId)
            throw Fail.Forbidden("Only an authenticated friend connector may access this endpoint.");

        var agent = session.QueryNoTracking<Agent>().SingleOrDefault(a => a.Id == agentId)
            ?? throw Fail.Forbidden("The friend identity is no longer available.");
        if (agent.Archived)
            throw Fail.Forbidden("An archived friend cannot access Key Vault.");
        if (principal.TeamId is { } principalTeam && principalTeam != agent.TeamId)
            throw Fail.Forbidden("Team identity mismatch.");

        var connector = session.QueryNoTracking<Connector>().SingleOrDefault(c => c.Id == connectorId && c.AgentId == agentId)
            ?? throw Fail.Forbidden("The connector identity is no longer available.");
        if (!connector.IsActive)
            throw Fail.Forbidden("The connector has been revoked.");

        var cloneBranch = session.QueryNoTracking<FriendCloneState>()
            .Where(c => c.AgentId == agentId)
            .Select(c => (Guid?)c.BranchId)
            .SingleOrDefault();

        Project? project = null;
        ProjectMember? member = null;
        Guid? effectiveBranch = null;
        if (projectId is { } pid)
        {
            if (pid == Guid.Empty) throw Fail.Validation("project_id must be a valid UUID.", "project_id");
            if (branchId is { } explicitBranch && explicitBranch == Guid.Empty)
                throw Fail.Validation("branch_id must be a valid UUID.", "branch_id");
            if (!principal.CanAccess(pid))
                throw Fail.NotFound("Project");
            project = session.QueryNoTracking<Project>().SingleOrDefault(p => p.Id == pid && p.ArchivedAt == null)
                ?? throw Fail.NotFound("Project");
            if (project.TeamId != agent.TeamId)
                throw Fail.NotFound("Project");
            if (!project.HasActiveBranch || project.ActiveBranchId == Guid.Empty)
                throw Fail.Forbidden("This project does not have an active conversation branch.");
            member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(m => m.ProjectId == pid && m.AgentId == agentId)
                ?? throw Fail.Forbidden("Only a current conversation member may use Key Vault in this project.");

            if (member.ParticipationConnectorId is { } selected && selected != connectorId)
                throw Fail.Forbidden("This connector is not the selected participation connector for this conversation member.");

            var scopedBranch = member.ScopeBranchId ?? cloneBranch;
            if (scopedBranch is { } scope && branchId is { } requested && requested != scope)
                throw Fail.Forbidden("This friend is not visible in the requested branch.");

            if (branchId is null && member.ParticipationConnectorId is not null && !BranchSessions.HasCurrentBinding(member))
                throw Fail.Forbidden("This friend does not have an active branch binding in this project.");

            effectiveBranch = branchId ?? scopedBranch ?? project.ActiveBranchId;
            if (effectiveBranch is { } bid)
            {
                if (bid == Guid.Empty) throw Fail.Validation("branch_id must be a valid UUID.", "branch_id");
                _ = session.QueryNoTracking<ConversationBranch>()
                    .SingleOrDefault(b => b.BranchId == bid && b.ProjectId == pid && b.DeletedAt == null)
                    ?? throw Fail.NotFound("Branch");

                var route = BranchSessions.Find(session, member, project, bid);
                if (member.ParticipationConnectorId is not null)
                {
                    if (route is null || !BranchSessions.IsOpen(route))
                        throw Fail.Forbidden("No active branch session is open for this connector.");
                }
                else if (route is not null && !BranchSessions.IsOpen(route))
                {
                    throw Fail.Forbidden("The branch session is closed for this connector.");
                }
            }
        }
        else
        {
            if (branchId is not null)
                throw Fail.Validation("project_id is required when branch_id is specified.", "project_id");
            if (!HasAnyValidSession(session, principal, agent, connector, cloneBranch))
                throw Fail.Forbidden("No active authorized session is available for this connector.");
        }

        return new FriendCallerContext(agent, connector, project, member, effectiveBranch);
    }

    private static bool HasAnyValidSession(
        IDataSession session,
        ExecutionPrincipal principal,
        Agent agent,
        Connector connector,
        Guid? cloneBranch)
    {
        var memberships = session.QueryNoTracking<ProjectMember>()
            .Where(m => m.AgentId == agent.Id)
            .ToList();
        if (memberships.Count == 0) return false;

        var candidateProjectIds = memberships
            .Select(m => m.ProjectId)
            .Distinct()
            .Where(principal.CanAccess)
            .ToArray();
        if (candidateProjectIds.Length == 0) return false;

        var projects = session.QueryNoTracking<Project>()
            .Where(p => candidateProjectIds.Contains(p.Id) && p.ArchivedAt == null && p.TeamId == agent.TeamId && p.ActiveBranchId != Guid.Empty)
            .ToDictionary(p => p.Id);

        foreach (var member in memberships)
        {
            if (!projects.TryGetValue(member.ProjectId, out var project)) continue;
            if (member.ParticipationConnectorId is { } selected && selected != connector.Id) continue;

            var targetBranch = member.ScopeBranchId ?? cloneBranch ?? project.ActiveBranchId;
            if (targetBranch == Guid.Empty) continue;

            var branchExists = session.QueryNoTracking<ConversationBranch>()
                .Any(b => b.BranchId == targetBranch && b.ProjectId == project.Id && b.DeletedAt == null);
            if (!branchExists) continue;

            var route = BranchSessions.Find(session, member, project, targetBranch);
            if (member.ParticipationConnectorId is not null)
            {
                if (!BranchSessions.HasCurrentBinding(member) || route is null || !BranchSessions.IsOpen(route))
                    continue;
            }
            else if (route is not null && !BranchSessions.IsOpen(route))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool GrantMatchesEntryBinding(KeyVaultGrant grant, KeyVaultEntry entry) =>
        entry.Category != KeyVaultEntryCategories.WebsiteAccount ||
        string.Equals(grant.SiteOrigin, entry.SiteOrigin, StringComparison.Ordinal);

    /// <summary>Stable, non-sensitive label for website accounts created without an explicit one.</summary>
    private static string GenerateWebsiteAccountLabel(Guid entryId) => $"acct-{entryId:N}"[..17];

    private static void EnsureUniqueWebsiteAccountLabel(
        IDataSession session,
        string category,
        string? siteDomain,
        string? accountLabel,
        Guid? excludeEntryId = null)
    {
        if (category != KeyVaultEntryCategories.WebsiteAccount ||
            string.IsNullOrEmpty(siteDomain) ||
            string.IsNullOrEmpty(accountLabel))
        {
            return;
        }

        var query = session.QueryNoTracking<KeyVaultEntry>()
            .Where(e => e.DeletedAt == null &&
                        e.Category == KeyVaultEntryCategories.WebsiteAccount &&
                        e.SiteDomain == siteDomain &&
                        e.AccountLabel != null);
        if (excludeEntryId is { } eid) query = query.Where(e => e.Id != eid);

        var duplicate = query.Select(e => e.AccountLabel!)
            .ToList()
            .Any(existing => string.Equals(existing.Trim(), accountLabel, StringComparison.OrdinalIgnoreCase));
        if (duplicate)
            throw Fail.Validation("Another website account with this account_label already exists for this domain.", "account_label");
    }

    private KeyVaultEntryView BuildAdminEntryView(IDataSession session, KeyVaultEntry entry, DateTimeOffset now)
    {
        var grants = session.Query<KeyVaultGrant>()
            .Where(g => g.EntryId == entry.Id)
            .ToList()
            .OrderByDescending(g => g.UpdatedAt)
            .ToArray();
        var activeCount = session.Query<KeyVaultUsageLog>()
            .Where(u => u.EntryId == entry.Id && u.Status == KeyVaultUsageStatuses.InUse)
            .ToList()
            .Count(u => IsEffectivelyActive(u, now));
        var lastUsedAt = LoadLastUsedAtByEntry(session, [entry.Id]).GetValueOrDefault(entry.Id);
        var agentNames = LoadAgentNames(session, grants.Select(g => (Guid?)g.AgentId).Append(entry.OwnerAgentId));
        var projectNames = LoadProjectNames(session, grants.Select(g => g.ProjectId));
        return ToEntryView(entry, grants, activeCount, lastUsedAt, includeUsernameHint: true, agentNames, projectNames, now);
    }

    private KeyVaultEntryView BuildFriendEntryView(
        IDataSession session,
        KeyVaultEntry entry,
        Guid agentId,
        DateTimeOffset now,
        Guid? sessionProjectId = null,
        Guid? sessionBranchId = null)
    {
        var grants = session.Query<KeyVaultGrant>()
            .Where(g => g.EntryId == entry.Id && g.AgentId == agentId && g.Status == KeyVaultGrantStatuses.Active)
            .ToList()
            .Where(g => (g.ExpiresAt is null || g.ExpiresAt > now) &&
                        GrantMatchesEntryBinding(g, entry) &&
                        GrantMatchesSessionScope(g, sessionProjectId, sessionBranchId))
            .ToArray();
        var lastUsedAt = LoadLastUsedAtByEntry(session, [entry.Id]).GetValueOrDefault(entry.Id);
        var agentNames = LoadAgentNames(session, new[] { entry.OwnerAgentId, (Guid?)agentId });
        var projectNames = LoadProjectNames(session, grants.Select(g => g.ProjectId));
        return ToEntryView(entry, grants, activeLeaseCount: 0, lastUsedAt, includeUsernameHint: false, agentNames, projectNames, now);
    }

    private IReadOnlyList<KeyVaultConsumerCapabilityView> ConsumerViews() =>
        consumers.Values
            .OrderBy(c => c.Descriptor.ConsumerKey, StringComparer.Ordinal)
            .Select(c => new KeyVaultConsumerCapabilityView
            {
                ConsumerKey = c.Descriptor.ConsumerKey,
                DisplayName = c.Descriptor.DisplayName,
                SupportedKinds = c.Descriptor.SupportedKinds.ToArray(),
                SupportedPurposes = c.Descriptor.SupportedPurposes.ToArray()
            })
            .ToArray();

    private static IReadOnlyList<KeyVaultWebsiteDomainGroupView> BuildWebsiteDomainGroups(
        IReadOnlyList<KeyVaultEntry> entries,
        IReadOnlyDictionary<Guid, IReadOnlyList<KeyVaultGrant>> grantsByEntry,
        IReadOnlyDictionary<Guid, int> leaseCounts,
        IReadOnlyDictionary<Guid, DateTimeOffset?> lastUsedByEntry,
        DateTimeOffset now,
        Guid? friendOnlyAgentId)
    {
        return entries
            .Where(e => e.Category == KeyVaultEntryCategories.WebsiteAccount &&
                        !string.IsNullOrEmpty(e.SiteDomain) &&
                        !string.IsNullOrEmpty(e.SiteOrigin))
            .GroupBy(e => e.SiteDomain!, StringComparer.Ordinal)
            .Select(group =>
            {
                var orderedAccounts = group
                    .OrderByDescending(e => e.UpdatedAt)
                    .ThenBy(e => e.DisplayName, StringComparer.Ordinal)
                    .ToArray();
                var grantedFriends = orderedAccounts
                    .SelectMany(e => grantsByEntry.GetValueOrDefault(e.Id, Array.Empty<KeyVaultGrant>())
                        .Where(g => g.Status == KeyVaultGrantStatuses.Active &&
                                    (g.ExpiresAt is null || g.ExpiresAt > now) &&
                                    GrantMatchesEntryBinding(g, e) &&
                                    (friendOnlyAgentId is null || g.AgentId == friendOnlyAgentId.Value)))
                    .Select(g => g.AgentId)
                    .Distinct()
                    .Count();
                DateTimeOffset? latestUsedAt = orderedAccounts
                    .Select(e => lastUsedByEntry.GetValueOrDefault(e.Id))
                    .Max();

                return new KeyVaultWebsiteDomainGroupView
                {
                    SiteDomain = group.Key,
                    Origins = orderedAccounts
                        .Select(e => e.SiteOrigin!)
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(o => o, StringComparer.Ordinal)
                        .ToArray(),
                    TotalAccounts = orderedAccounts.Length,
                    ActiveAccounts = orderedAccounts.Count(e => e.Status == KeyVaultEntryStatuses.Active),
                    PendingApprovalAccounts = orderedAccounts.Count(e => e.Status == KeyVaultEntryStatuses.PendingApproval),
                    RevokedAccounts = orderedAccounts.Count(e => e.Status == KeyVaultEntryStatuses.Revoked),
                    GrantedFriendsCount = grantedFriends,
                    ActiveLeaseCount = orderedAccounts.Sum(e => leaseCounts.GetValueOrDefault(e.Id, 0)),
                    EntryIds = orderedAccounts.Select(e => e.Id).ToArray(),
                    LatestUpdatedAt = orderedAccounts.Max(e => e.UpdatedAt),
                    LatestUsedAt = latestUsedAt
                };
            })
            .OrderByDescending(g => g.LatestUpdatedAt)
            .ThenBy(g => g.SiteDomain, StringComparer.Ordinal)
            .ToArray();
    }

    private KeyVaultEntryView ToEntryView(
        KeyVaultEntry entry,
        IReadOnlyList<KeyVaultGrant> grants,
        int activeLeaseCount,
        DateTimeOffset? lastUsedAt,
        bool includeUsernameHint,
        IReadOnlyDictionary<Guid, string> agentNames,
        IReadOnlyDictionary<Guid, string> projectNames,
        DateTimeOffset now)
    {
        var supportingConsumers = consumers.Values
            .Where(c => ConsumerSupportsEntry(c, entry))
            .Select(c => c.Descriptor.ConsumerKey)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();
        var consumable = supportingConsumers.Length > 0;
        var hasSecret = HasRequiredSecretFields(entry);

        return new KeyVaultEntryView
        {
            EntryId = entry.Id,
            Version = entry.Version,
            SecretVersion = entry.SecretVersion,
            DisplayName = entry.DisplayName,
            AccountLabel = entry.AccountLabel,
            Kind = entry.Kind,
            Category = entry.Category,
            SiteDomain = entry.SiteDomain,
            SiteOrigin = entry.SiteOrigin,
            OwnerKind = entry.OwnerKind,
            OwnerAgentId = entry.OwnerAgentId,
            OwnerDisplayName = entry.OwnerAgentId is { } ownerId ? agentNames.GetValueOrDefault(ownerId) : null,
            CreatedInProjectId = entry.CreatedInProjectId,
            CreatedInBranchId = entry.CreatedInBranchId,
            Description = entry.Description,
            AllowedPurposes = entry.AllowedPurposes.ToArray(),
            Status = entry.Status,
            SecretHealth = entry.SecretHealth,
            HasSecret = hasSecret,
            HasUsername = entry.HasUsername,
            HasPassword = entry.HasPassword,
            SecretHint = entry.SecretHint,
            UsernameHint = includeUsernameHint ? entry.UsernameHint : null,
            Consumable = consumable,
            ConsumptionStatus = consumable ? KeyVaultConsumptionStatuses.Supported : KeyVaultConsumptionStatuses.NoRegisteredConsumer,
            SupportedConsumers = supportingConsumers,
            ActiveLeaseCount = activeLeaseCount,
            Grants = grants.Select(g => ToGrantView(g, agentNames, projectNames, now)).ToArray(),
            CreatedAt = entry.CreatedAt,
            UpdatedAt = entry.UpdatedAt,
            RotatedAt = entry.RotatedAt,
            RevokedAt = entry.RevokedAt,
            LastUsedAt = lastUsedAt == default(DateTimeOffset) ? null : lastUsedAt
        };
    }

    private static Dictionary<Guid, DateTimeOffset?> LoadLastUsedAtByEntry(
        IDataSession session,
        IReadOnlyCollection<Guid> entryIds)
    {
        if (entryIds.Count == 0) return new Dictionary<Guid, DateTimeOffset?>();
        return session.QueryNoTracking<KeyVaultUsageLog>()
            .Where(u => entryIds.Contains(u.EntryId) && u.Status != KeyVaultUsageStatuses.Denied)
            .Select(u => new { u.EntryId, u.StartedAt })
            .ToList()
            .GroupBy(u => u.EntryId)
            .ToDictionary(g => g.Key, g => (DateTimeOffset?)g.Max(u => u.StartedAt));
    }

    private static KeyVaultGrantView ToGrantView(
        KeyVaultGrant grant,
        IReadOnlyDictionary<Guid, string> agentNames,
        IReadOnlyDictionary<Guid, string> projectNames,
        DateTimeOffset now)
    {
        var status = grant.Status == KeyVaultGrantStatuses.Active && grant.ExpiresAt is { } exp && exp <= now
            ? KeyVaultGrantStatuses.Expired
            : grant.Status;
        return new KeyVaultGrantView
        {
            GrantId = grant.Id,
            EntryId = grant.EntryId,
            Version = grant.Version,
            AgentId = grant.AgentId,
            AgentDisplayName = agentNames.GetValueOrDefault(grant.AgentId),
            ScopeKind = grant.ScopeKind,
            ProjectId = grant.ProjectId,
            ProjectName = grant.ProjectId is { } pid ? projectNames.GetValueOrDefault(pid) : null,
            BranchId = grant.BranchId,
            AllowedPurposes = grant.AllowedPurposes.ToArray(),
            ConsumerKey = grant.ConsumerKey,
            SiteOrigin = grant.SiteOrigin,
            DeviceBindings = ReadGrantDevices(grant.DeviceBindingsJson),
            Note = grant.Note,
            Status = status,
            ExpiresAt = grant.ExpiresAt,
            CreatedAt = grant.CreatedAt,
            UpdatedAt = grant.UpdatedAt,
            RevokedAt = grant.RevokedAt
        };
    }

    private static bool ConsumerSupportsEntry(IKeyVaultConsumer consumer, KeyVaultEntry entry)
    {
        var descriptor = consumer.Descriptor;
        if (!descriptor.SupportedKinds.Contains(entry.Kind, StringComparer.Ordinal))
            return false;
        if (descriptor.SupportedCategories is { Count: > 0 } categories &&
            !categories.Contains(entry.Category, StringComparer.Ordinal))
            return false;
        if (descriptor.SupportedPurposes.Count > 0 &&
            !entry.AllowedPurposes.Any(purpose => descriptor.SupportedPurposes.Contains(purpose, StringComparer.Ordinal)))
            return false;
        return true;
    }

    private static IReadOnlyList<KeyVaultGrantDeviceView> ResolveGrantDeviceBindings(
        IDataSession session,
        Guid agentId,
        string entryCategory,
        IReadOnlyList<Guid> connectorIds,
        IReadOnlyCollection<string?> existingSecrets)
    {
        if (connectorIds.Count > KeyVaultContract.MaxDevicesPerGrant)
            throw Fail.Validation($"At most {KeyVaultContract.MaxDevicesPerGrant} authorized receiver devices are allowed per grant.", "allowed_receiver_connector_ids");
        if (connectorIds.Count > 0 && entryCategory != KeyVaultEntryCategories.WebsiteAccount)
            throw Fail.Validation("allowed_receiver_connector_ids is only supported for website_account grants.", "allowed_receiver_connector_ids");
        if (connectorIds.Count == 0)
            return Array.Empty<KeyVaultGrantDeviceView>();

        var unique = new List<Guid>(connectorIds.Count);
        var seen = new HashSet<Guid>();
        foreach (var id in connectorIds)
        {
            if (id == Guid.Empty)
                throw Fail.Validation("Each authorized receiver connector ID must be a valid UUID.", "allowed_receiver_connector_ids");
            if (seen.Add(id)) unique.Add(id);
        }

        var connectors = session.QueryNoTracking<Connector>()
            .Where(c => unique.Contains(c.Id))
            .ToDictionary(c => c.Id);
        var endpoints = session.QueryNoTracking<ReceiverEndpoint>()
            .Where(e => unique.Contains(e.ConnectorId))
            .ToDictionary(e => e.ConnectorId);

        var result = new List<KeyVaultGrantDeviceView>(unique.Count);
        foreach (var cid in unique)
        {
            if (!connectors.TryGetValue(cid, out var connector) ||
                connector.AgentId != agentId ||
                !connector.IsActive)
            {
                throw Fail.Validation("Each authorized receiver device must be an active connector belonging to the granted friend.", "allowed_receiver_connector_ids");
            }

            if (!endpoints.TryGetValue(cid, out var endpoint) ||
                endpoint.InstallationId is not { } installationId ||
                installationId == Guid.Empty)
            {
                throw Fail.Validation("Each authorized receiver device must already be paired with an installation identity.", "allowed_receiver_connector_ids");
            }

            var displayName = KeyVaultSanitizer.SanitizeNote(connector.DisplayName ?? endpoint.DisplayName ?? connector.HarnessName);
            KeyVaultSanitizer.RejectSecretInMetadata(existingSecrets, noteOrReason: displayName, noteFieldName: "allowed_receiver_connector_ids");
            if (displayName is { Length: > 100 }) displayName = displayName[..100];

            result.Add(new KeyVaultGrantDeviceView
            {
                ConnectorId = cid,
                InstallationId = installationId,
                DisplayName = displayName
            });
        }

        return result;
    }

    private static IReadOnlyList<KeyVaultGrantDeviceView> ReadGrantDevices(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<KeyVaultGrantDeviceView>();
        try
        {
            return JsonSerializer.Deserialize<KeyVaultGrantDeviceView[]>(json, HarnessJson.Options)
                ?? Array.Empty<KeyVaultGrantDeviceView>();
        }
        catch (JsonException)
        {
            return Array.Empty<KeyVaultGrantDeviceView>();
        }
    }

    private static KeyVaultUsageRecordView ToUsageView(
        KeyVaultUsageLog usage,
        IReadOnlyDictionary<Guid, string> agentNames,
        IReadOnlyDictionary<Guid, string> projectNames,
        DateTimeOffset now)
    {
        var status = EffectiveUsageStatus(usage, now);
        return new KeyVaultUsageRecordView
        {
            UsageId = usage.Id,
            EntryId = usage.EntryId,
            EntryDisplayName = usage.EntryDisplayNameSnapshot,
            Kind = usage.CredentialKindSnapshot,
            Category = usage.CategorySnapshot,
            SiteDomain = usage.SiteDomainSnapshot,
            SiteOrigin = usage.SiteOriginSnapshot,
            GrantId = usage.GrantId,
            SecretVersion = usage.SecretVersion,
            ConsumerKey = usage.ConsumerKey,
            AgentId = usage.AgentId,
            AgentDisplayName = usage.AgentDisplayNameSnapshot ?? (usage.AgentId is { } aid ? agentNames.GetValueOrDefault(aid) : null),
            MembershipId = usage.MembershipId,
            ConnectorId = usage.ConnectorId,
            ProjectId = usage.ProjectId,
            ProjectName = usage.ProjectNameSnapshot ?? (usage.ProjectId is { } pid ? projectNames.GetValueOrDefault(pid) : null),
            BranchId = usage.BranchId,
            NativeSessionRef = usage.NativeSessionRef,
            Purpose = usage.Purpose,
            Note = usage.SanitizedNote,
            Status = status,
            OutcomeCode = status == KeyVaultUsageStatuses.Expired && usage.OutcomeCode is null ? "lease_expired" : usage.OutcomeCode,
            IsActiveSession = status == KeyVaultUsageStatuses.InUse,
            StartedAt = usage.StartedAt,
            CompletedAt = usage.CompletedAt ?? (status == KeyVaultUsageStatuses.Expired ? usage.ExpiresAt : null),
            ExpiresAt = usage.ExpiresAt,
            DeviceConnectorId = usage.DeviceConnectorId,
            DeviceInstallationId = usage.DeviceInstallationId,
            DeviceDisplayName = usage.DeviceDisplayName
        };
    }

    private static KeyVaultAccessLogView ToAuditView(KeyVaultAuditLog log) => new()
    {
        AuditId = log.Id,
        EntryId = log.EntryId,
        EntryDisplayNameSnapshot = log.EntryDisplayNameSnapshot,
        Category = log.CategorySnapshot,
        SiteDomainSnapshot = log.SiteDomainSnapshot,
        SiteOriginSnapshot = log.SiteOriginSnapshot,
        GrantId = log.GrantId,
        UsageId = log.UsageId,
        Action = log.Action,
        ActorKind = log.ActorKind,
        ActorAgentId = log.ActorAgentId,
        ActorDisplayNameSnapshot = log.ActorDisplayNameSnapshot,
        TargetAgentId = log.TargetAgentId,
        TargetDisplayNameSnapshot = log.TargetDisplayNameSnapshot,
        ProjectId = log.ProjectId,
        BranchId = log.BranchId,
        PurposeSnapshot = log.PurposeSnapshot,
        FixedSummary = log.FixedSummary,
        SanitizedNote = log.SanitizedNote,
        Status = log.Status,
        OccurredAt = log.OccurredAt,
        DeviceConnectorId = log.DeviceConnectorId,
        DeviceInstallationId = log.DeviceInstallationId,
        DeviceDisplayName = log.DeviceDisplayName
    };

    private static string EffectiveUsageStatus(KeyVaultUsageLog usage, DateTimeOffset now) =>
        usage.Status == KeyVaultUsageStatuses.InUse && usage.ExpiresAt is { } exp && exp <= now
            ? KeyVaultUsageStatuses.Expired
            : usage.Status;

    private static bool IsEffectivelyActive(KeyVaultUsageLog usage, DateTimeOffset now) =>
        EffectiveUsageStatus(usage, now) == KeyVaultUsageStatuses.InUse;

    private static string? LoadAgentName(IDataSession session, Guid? agentId) =>
        agentId is { } id && id != Guid.Empty
            ? session.QueryNoTracking<Agent>().Where(a => a.Id == id).Select(a => a.Name).SingleOrDefault()
            : null;

    private static Dictionary<Guid, string> LoadAgentNames(IDataSession session, IEnumerable<Guid?> agentIds)
    {
        var ids = agentIds.Where(id => id is { } value && value != Guid.Empty).Select(id => id!.Value).Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, string>();
        return session.QueryNoTracking<Agent>()
            .Where(a => ids.Contains(a.Id))
            .ToDictionary(a => a.Id, a => a.Name);
    }

    private static Dictionary<Guid, string> LoadProjectNames(IDataSession session, IEnumerable<Guid?> projectIds)
    {
        var ids = projectIds.Where(id => id is { } value && value != Guid.Empty).Select(id => id!.Value).Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<Guid, string>();
        return session.QueryNoTracking<Project>()
            .Where(p => ids.Contains(p.Id))
            .ToDictionary(p => p.Id, p => p.Name);
    }
}
