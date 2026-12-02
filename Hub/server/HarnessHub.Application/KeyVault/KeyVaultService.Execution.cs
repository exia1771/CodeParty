using System.Security.Cryptography;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Domain;

namespace HarnessHub.Application.KeyVault;

public sealed partial class KeyVaultService
{
    public Task<CommandResult<KeyVaultUsageRecordView>> RevokeLeaseAsync(
        Guid usageId,
        RevokeKeyVaultLeaseCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
        => executor.ExecuteAdminAsync("admin.key_vault.leases.revoke", null, options,
            new { usageId, command },
            context =>
            {
                context.RequireAdmin();
                if (usageId == Guid.Empty) throw Fail.Validation("usage_id is required.", "usage_id");
                var usage = context.Session.Query<KeyVaultUsageLog>().SingleOrDefault(u => u.Id == usageId)
                    ?? throw Fail.NotFound("Key vault usage lease");
                if (usage.Status != KeyVaultUsageStatuses.InUse)
                    throw Fail.InvalidTransition("The usage lease is no longer active.");
                if (usage.ExpiresAt is { } exp && exp <= context.Now)
                {
                    usage.MarkExpired(context.Now);
                    context.Session.Add(KeyVaultAuditLog.Create(
                        Guid.NewGuid(),
                        usage.EntryId,
                        usage.EntryDisplayNameSnapshot,
                        usage.GrantId,
                        usage.Id,
                        KeyVaultAuditActions.UsageExpired,
                        KeyVaultOwnerKinds.User,
                        null,
                        null,
                        usage.AgentId,
                        usage.AgentDisplayNameSnapshot,
                        usage.ProjectId,
                        usage.BranchId,
                        usage.Purpose,
                        "Active lease expired prior to administrator termination.",
                        null,
                        KeyVaultUsageStatuses.Expired,
                        context.Now,
                        usage.CategorySnapshot,
                        usage.SiteDomainSnapshot,
                        usage.SiteOriginSnapshot,
                        usage.DeviceConnectorId,
                        usage.DeviceInstallationId,
                        usage.DeviceDisplayName));
                    throw new BusinessException(BusinessErrorCodes.KeyVaultLeaseExpired, "The usage lease has already expired.");
                }

                usage.MarkRevoked("lease_revoked", context.Now);
                var existingRows = context.Session.QueryNoTracking<KeyVaultSecretField>()
                    .Where(f => f.EntryId == usage.EntryId)
                    .ToDictionary(f => f.FieldKey, StringComparer.Ordinal);
                var existingEntry = context.Session.QueryNoTracking<KeyVaultEntry>()
                    .SingleOrDefault(e => e.Id == usage.EntryId && e.DeletedAt == null);
                var knownSecrets = existingEntry is null
                    ? Array.Empty<string>()
                    : ReadExistingPlaintextsBestEffort(existingEntry, existingRows);
                KeyVaultSanitizer.RejectSecretInMetadata(knownSecrets, noteOrReason: command?.Reason, noteFieldName: "reason");
                var note = KeyVaultSanitizer.SanitizeNote(command?.Reason);
                context.Session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(),
                    usage.EntryId,
                    usage.EntryDisplayNameSnapshot,
                    usage.GrantId,
                    usage.Id,
                    KeyVaultAuditActions.UsageRevoked,
                    KeyVaultOwnerKinds.User,
                    null,
                    null,
                    usage.AgentId,
                    usage.AgentDisplayNameSnapshot,
                    usage.ProjectId,
                    usage.BranchId,
                    usage.Purpose,
                    "Administrator terminated active Key Vault lease.",
                    note,
                    KeyVaultUsageStatuses.Revoked,
                    context.Now,
                    usage.CategorySnapshot,
                    usage.SiteDomainSnapshot,
                    usage.SiteOriginSnapshot,
                    usage.DeviceConnectorId,
                    usage.DeviceInstallationId,
                    usage.DeviceDisplayName));

                var agentNames = LoadAgentNames(context.Session, new[] { usage.AgentId });
                var projectNames = LoadProjectNames(context.Session, new[] { usage.ProjectId });
                return Task.FromResult(ToUsageView(usage, agentNames, projectNames, context.Now));
            },
            cancellationToken: cancellationToken,
            authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    /// <summary>
    /// Internal trusted-boundary execution coordinator. Only verified registered <see cref="IKeyVaultConsumer"/>
    /// integrations may invoke decrypted credential material inside Hub memory; plaintext never leaves this boundary.
    /// </summary>
    public async Task<KeyVaultConsumeResult> ExecuteWithCredentialAsync(
        KeyVaultConsumeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) throw Fail.Validation("A Key Vault consume request is required.");
        if (request.EntryId == Guid.Empty) throw Fail.Validation("entry_id is required.", "entry_id");

        var purpose = KeyVaultSanitizer.NormalizeSinglePurpose(request.Purpose, "purpose");
        var consumerKey = KeyVaultSanitizer.NormalizeConsumerKey(request.ConsumerKey)
            ?? throw Fail.Validation("consumer_key is required.", "consumer_key");
        var leaseSeconds = Math.Clamp(
            request.LeaseSeconds ?? KeyVaultContract.DefaultLeaseSeconds,
            KeyVaultContract.MinLeaseSeconds,
            KeyVaultContract.MaxLeaseSeconds);

        var principal = accessor.Current;
        var startedAt = clock.UtcNow;
        var expiresAt = startedAt.AddSeconds(leaseSeconds);

        Guid usageId = Guid.NewGuid();
        Guid entryId = request.EntryId;
        int entrySecretVersion = 0;
        string entryDisplaySnapshot = string.Empty;
        Guid grantId = Guid.Empty;
        Guid agentId = Guid.Empty;
        string agentNameSnapshot = string.Empty;
        Guid? membershipId = null;
        Guid? connectorId = principal.ConnectorId;
        Guid? projectId = request.ProjectId;
        Guid? branchId = request.BranchId;
        string? noteSanitized = null;
        string? safeSummary = null;
        IKeyVaultConsumer? consumer = null;
        KeyVaultResolvedSecret? resolvedSecret = null;

        // Reject obvious secret patterns in request.Note prior to opening/committing any audit state.
        KeyVaultSanitizer.RejectSecretInMetadata(Array.Empty<string?>(), noteOrReason: request.Note);

        // Transaction 1: expire stale leases, validate caller/entry/grant/consumer, decrypt inside memory, record in_use.
        await using (var session = await sessions.BeginWriteAsync(cancellationToken))
        {
            SweepExpiredLeasesLocked(session, startedAt);
            var caller = RequireFriendCaller(session, principal, request.ProjectId, request.BranchId);
            agentId = caller.Agent.Id;
            agentNameSnapshot = caller.Agent.Name;
            membershipId = caller.Member?.MembershipId;
            branchId = caller.EffectiveBranchId;

            var entry = session.Query<KeyVaultEntry>()
                .SingleOrDefault(e => e.Id == request.EntryId && e.DeletedAt == null)
                ?? throw Fail.NotFound("Key vault entry");
            entryDisplaySnapshot = entry.DisplayName;
            entrySecretVersion = entry.SecretVersion;
            noteSanitized = KeyVaultSanitizer.SanitizeNote(request.Note);

            if (!consumers.TryGetValue(consumerKey, out consumer) ||
                !consumer.Descriptor.SupportedKinds.Contains(entry.Kind, StringComparer.Ordinal))
            {
                await PersistDeniedAsync(session, entry, caller, membershipId, grantId: null, consumerKey, purpose,
                    branchId, request.NativeSessionRef, noteSanitized, "no_registered_consumer", startedAt, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultConsumerUnavailable,
                    "No verified Hub consumer integration supports this credential operation.");
            }

            if (consumer.Descriptor.SupportedPurposes.Count > 0 &&
                !consumer.Descriptor.SupportedPurposes.Contains(purpose, StringComparer.Ordinal))
            {
                await PersistDeniedAsync(session, entry, caller, membershipId, grantId: null, consumerKey, purpose,
                    branchId, request.NativeSessionRef, noteSanitized, "purpose_unsupported_by_consumer", startedAt, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultGrantRequired,
                    "The requested purpose is not supported by this consumer.");
            }

            if (entry.Status == KeyVaultEntryStatuses.Revoked)
            {
                await PersistDeniedAsync(session, entry, caller, membershipId, grantId: null, consumerKey, purpose,
                    branchId, request.NativeSessionRef, noteSanitized, "entry_revoked", startedAt, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultCredentialRevoked,
                    "The Key Vault entry has been revoked.");
            }

            if (entry.Status != KeyVaultEntryStatuses.Active)
            {
                await PersistDeniedAsync(session, entry, caller, membershipId, grantId: null, consumerKey, purpose,
                    branchId, request.NativeSessionRef, noteSanitized, "entry_pending_approval", startedAt, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultGrantRequired,
                    "The Key Vault entry has not been approved by the user.");
            }

            var candidateGrants = session.Query<KeyVaultGrant>()
                .Where(g => g.EntryId == entry.Id && g.AgentId == agentId)
                .ToList();
            var (matchedGrant, denialCode) = MatchGrant(candidateGrants, entry.Category, entry.SiteOrigin, consumerKey, purpose, caller.Project?.Id, caller.EffectiveBranchId, startedAt);
            if (matchedGrant is null)
            {
                await PersistDeniedAsync(session, entry, caller, membershipId, candidateGrants.FirstOrDefault()?.Id,
                    consumerKey, purpose, branchId, request.NativeSessionRef, noteSanitized, denialCode, startedAt, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultGrantRequired,
                    "You do not hold a valid authorization grant for this Key Vault credential, purpose, and scope.");
            }

            grantId = matchedGrant.Id;
            var secretRows = session.Query<KeyVaultSecretField>()
                .Where(f => f.EntryId == entry.Id)
                .ToDictionary(f => f.FieldKey, StringComparer.Ordinal);

            try
            {
                resolvedSecret = UnprotectEntrySecret(entry, secretRows);
            }
            catch (BusinessException ex) when (ex.Code == BusinessErrorCodes.KeyVaultSecretUnreadable)
            {
                entry.MarkUnreadable(startedAt);
                var failedUsage = KeyVaultUsageLog.StartInUse(
                    usageId, entry.Id, entry.DisplayName, entry.Kind, matchedGrant.Id, entry.SecretVersion,
                    consumerKey, agentId, agentNameSnapshot, membershipId, connectorId,
                    request.ProjectId, caller.Project?.Name, branchId, request.NativeSessionRef,
                    purpose, noteSanitized, startedAt, expiresAt,
                    entry.Category, entry.SiteDomain, entry.SiteOrigin);
                failedUsage.MarkFailed("secret_unreadable", startedAt);
                session.Add(failedUsage);
                session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(), entry.Id, entry.DisplayName, matchedGrant.Id, usageId,
                    KeyVaultAuditActions.UsageFailed, KeyVaultOwnerKinds.Agent, agentId, agentNameSnapshot,
                    agentId, agentNameSnapshot, request.ProjectId, branchId, purpose,
                    $"Credential consumption failed for '{agentNameSnapshot}': stored secret is unreadable.",
                    noteSanitized, KeyVaultUsageStatuses.Failed, startedAt,
                    entry.Category, entry.SiteDomain, entry.SiteOrigin));
                await session.SaveChangesAsync(cancellationToken);
                await session.CommitAsync(cancellationToken);
                throw;
            }

            try
            {
                KeyVaultSanitizer.RejectSecretInMetadata(
                    resolvedSecret,
                    noteOrReason: request.Note);
            }
            catch
            {
                resolvedSecret.Dispose();
                throw;
            }

            var inUse = KeyVaultUsageLog.StartInUse(
                usageId, entry.Id, entry.DisplayName, entry.Kind, matchedGrant.Id, entry.SecretVersion,
                consumerKey, agentId, agentNameSnapshot, membershipId, connectorId,
                request.ProjectId, caller.Project?.Name, branchId, request.NativeSessionRef,
                purpose, noteSanitized, startedAt, expiresAt,
                entry.Category, entry.SiteDomain, entry.SiteOrigin);
            session.Add(inUse);
            session.Add(KeyVaultAuditLog.Create(
                Guid.NewGuid(), entry.Id, entry.DisplayName, matchedGrant.Id, usageId,
                KeyVaultAuditActions.UsageStarted, KeyVaultOwnerKinds.Agent, agentId, agentNameSnapshot,
                agentId, agentNameSnapshot, request.ProjectId, branchId, purpose,
                $"Friend '{agentNameSnapshot}' started Key Vault consumption via '{consumerKey}' for '{purpose}'.",
                noteSanitized, KeyVaultUsageStatuses.InUse, startedAt,
                entry.Category, entry.SiteDomain, entry.SiteOrigin));

            await session.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);
        }

        // Invoke consumer outside DB transaction lock while holding resolvedSecret in memory only.
        KeyVaultConsumerOutcome? outcome = null;
        string? unhandledOutcomeCode = null;
        try
        {
            var execContext = new KeyVaultExecutionContext
            {
                UsageId = usageId,
                EntryId = entryId,
                SecretVersion = entrySecretVersion,
                GrantId = grantId,
                AgentId = agentId,
                MembershipId = membershipId,
                ConnectorId = connectorId,
                ProjectId = projectId,
                BranchId = branchId,
                NativeSessionRef = request.NativeSessionRef,
                Purpose = purpose,
                StartedAt = startedAt,
                ExpiresAt = expiresAt
            };
            outcome = await consumer!.ExecuteAsync(resolvedSecret!, execContext, cancellationToken);
            safeSummary = KeyVaultSanitizer.SanitizeNote(outcome?.SafeSummary, resolvedSecret);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            unhandledOutcomeCode = "cancelled";
            await FinalizeUsageAsync(usageId, succeeded: false, unhandledOutcomeCode, CancellationToken.None);
            throw;
        }
        catch (Exception)
        {
            unhandledOutcomeCode = "consumer_exception";
        }
        finally
        {
            resolvedSecret?.Dispose();
        }

        var finalSucceeded = outcome is { Succeeded: true };
        var finalCode = outcome?.OutcomeCode ?? unhandledOutcomeCode ?? (finalSucceeded ? null : "consumer_failed");
        var finalStatus = await FinalizeUsageAsync(usageId, finalSucceeded, finalCode, CancellationToken.None);
        var completedAt = clock.UtcNow;

        return new KeyVaultConsumeResult
        {
            UsageId = usageId,
            Status = finalStatus,
            OutcomeCode = finalCode,
            SafeSummary = safeSummary,
            StartedAt = startedAt,
            CompletedAt = completedAt
        };
    }

    public async Task<int> SweepExpiredLeasesAsync(CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var count = SweepExpiredLeasesLocked(session, clock.UtcNow);
        if (count > 0)
        {
            await session.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);
        }
        return count;
    }

    private async Task<string> FinalizeUsageAsync(
        Guid usageId,
        bool succeeded,
        string? outcomeCode,
        CancellationToken cancellationToken)
    {
        var finishedAt = clock.UtcNow;
        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var usage = session.Query<KeyVaultUsageLog>().Single(u => u.Id == usageId);

        if (usage.Status == KeyVaultUsageStatuses.Revoked)
        {
            return KeyVaultUsageStatuses.Revoked;
        }

        if (usage.ExpiresAt is { } exp && exp <= finishedAt)
        {
            usage.MarkExpired(finishedAt);
            session.Add(KeyVaultAuditLog.Create(
                Guid.NewGuid(), usage.EntryId, usage.EntryDisplayNameSnapshot, usage.GrantId, usage.Id,
                KeyVaultAuditActions.UsageExpired, KeyVaultActorKinds.System, null, null,
                usage.AgentId, usage.AgentDisplayNameSnapshot, usage.ProjectId, usage.BranchId, usage.Purpose,
                $"Key Vault lease expired before completion for '{usage.AgentDisplayNameSnapshot}'.",
                usage.SanitizedNote, KeyVaultUsageStatuses.Expired, finishedAt,
                usage.CategorySnapshot, usage.SiteDomainSnapshot, usage.SiteOriginSnapshot,
                usage.DeviceConnectorId, usage.DeviceInstallationId, usage.DeviceDisplayName));
            await session.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);
            return KeyVaultUsageStatuses.Expired;
        }

        if (succeeded)
        {
            usage.MarkSucceeded(finishedAt, outcomeCode);
            session.Add(KeyVaultAuditLog.Create(
                Guid.NewGuid(), usage.EntryId, usage.EntryDisplayNameSnapshot, usage.GrantId, usage.Id,
                KeyVaultAuditActions.UsageSucceeded, KeyVaultOwnerKinds.Agent, usage.AgentId, usage.AgentDisplayNameSnapshot,
                usage.AgentId, usage.AgentDisplayNameSnapshot, usage.ProjectId, usage.BranchId, usage.Purpose,
                $"Key Vault consumption succeeded for '{usage.AgentDisplayNameSnapshot}' ({usage.Purpose}).",
                usage.SanitizedNote, KeyVaultUsageStatuses.Succeeded, finishedAt,
                usage.CategorySnapshot, usage.SiteDomainSnapshot, usage.SiteOriginSnapshot,
                usage.DeviceConnectorId, usage.DeviceInstallationId, usage.DeviceDisplayName));
        }
        else
        {
            var normalizedCode = string.IsNullOrWhiteSpace(outcomeCode) ? "consumer_failed" : outcomeCode.Trim();
            usage.MarkFailed(normalizedCode, finishedAt);
            session.Add(KeyVaultAuditLog.Create(
                Guid.NewGuid(), usage.EntryId, usage.EntryDisplayNameSnapshot, usage.GrantId, usage.Id,
                KeyVaultAuditActions.UsageFailed, KeyVaultOwnerKinds.Agent, usage.AgentId, usage.AgentDisplayNameSnapshot,
                usage.AgentId, usage.AgentDisplayNameSnapshot, usage.ProjectId, usage.BranchId, usage.Purpose,
                $"Key Vault consumption failed for '{usage.AgentDisplayNameSnapshot}' ({normalizedCode}).",
                usage.SanitizedNote, KeyVaultUsageStatuses.Failed, finishedAt,
                usage.CategorySnapshot, usage.SiteDomainSnapshot, usage.SiteOriginSnapshot,
                usage.DeviceConnectorId, usage.DeviceInstallationId, usage.DeviceDisplayName));
        }

        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        return usage.Status;
    }

    private KeyVaultResolvedSecret UnprotectEntrySecret(
        KeyVaultEntry entry,
        IReadOnlyDictionary<string, KeyVaultSecretField> rows)
    {
        if (!HasRequiredSecretFields(entry))
        {
            throw new BusinessException(BusinessErrorCodes.KeyVaultSecretUnreadable,
                "Required credential fields are missing.");
        }

        string? token = null, apiKey = null, username = null, password = null;
        try
        {
            if (entry.Kind == KeyVaultCredentialKinds.Token)
            {
                if (!rows.TryGetValue("token", out var row) || row.SecretVersion != entry.SecretVersion)
                    throw new KeyVaultSecretException(BusinessErrorCodes.KeyVaultSecretUnreadable, "Missing or stale secret slot.");
                token = UnprotectSafe(entry.Id, entry.SecretVersion, "token", row.Ciphertext);
            }
            else if (entry.Kind == KeyVaultCredentialKinds.ApiKey)
            {
                if (!rows.TryGetValue("api_key", out var row) || row.SecretVersion != entry.SecretVersion)
                    throw new KeyVaultSecretException(BusinessErrorCodes.KeyVaultSecretUnreadable, "Missing or stale secret slot.");
                apiKey = UnprotectSafe(entry.Id, entry.SecretVersion, "api_key", row.Ciphertext);
            }
            else if (entry.Kind == KeyVaultCredentialKinds.UsernamePassword)
            {
                if (!rows.TryGetValue("username", out var uRow) || uRow.SecretVersion != entry.SecretVersion ||
                    !rows.TryGetValue("password", out var pRow) || pRow.SecretVersion != entry.SecretVersion)
                    throw new KeyVaultSecretException(BusinessErrorCodes.KeyVaultSecretUnreadable, "Missing or stale secret slot.");
                username = UnprotectSafe(entry.Id, entry.SecretVersion, "username", uRow.Ciphertext);
                password = UnprotectSafe(entry.Id, entry.SecretVersion, "password", pRow.Ciphertext);
            }

            return new KeyVaultResolvedSecret(entry.Kind, token, apiKey, username, password);
        }
        catch (Exception ex) when (ex is KeyVaultSecretException or CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new BusinessException(BusinessErrorCodes.KeyVaultSecretUnreadable,
                "The stored Key Vault secret is unreadable with the current protection key.");
        }
    }

    private static (KeyVaultGrant? Grant, string DenialCode) MatchGrant(
        IReadOnlyList<KeyVaultGrant> grants,
        string entryCategory,
        string? entrySiteOrigin,
        string consumerKey,
        string purpose,
        Guid? projectId,
        Guid? branchId,
        DateTimeOffset now)
    {
        if (grants.Count == 0) return (null, "grant_required");

        var hasActive = false;
        var sawExpired = false;
        var sawOriginMismatch = false;
        var sawScopeMismatch = false;
        var sawConsumerMismatch = false;
        var sawPurposeMismatch = false;

        foreach (var grant in grants)
        {
            if (grant.Status != KeyVaultGrantStatuses.Active) continue;
            if (grant.ExpiresAt is { } exp && exp <= now) { sawExpired = true; continue; }
            hasActive = true;

            if (entryCategory == KeyVaultEntryCategories.WebsiteAccount &&
                !string.Equals(grant.SiteOrigin, entrySiteOrigin, StringComparison.Ordinal))
            { sawOriginMismatch = true; continue; }

            var scopeOk = grant.ScopeKind switch
            {
                KeyVaultScopeKinds.AnyAuthorizedSession => true,
                KeyVaultScopeKinds.Project => projectId is { } pid && grant.ProjectId == pid,
                KeyVaultScopeKinds.Branch => projectId is { } pid && grant.ProjectId == pid && branchId is { } bid && grant.BranchId == bid,
                _ => false
            };
            if (!scopeOk) { sawScopeMismatch = true; continue; }

            if (grant.ConsumerKey is not null && !string.Equals(grant.ConsumerKey, consumerKey, StringComparison.Ordinal))
            { sawConsumerMismatch = true; continue; }

            if (!grant.AllowedPurposes.Contains(purpose, StringComparer.Ordinal))
            { sawPurposeMismatch = true; continue; }

            return (grant, string.Empty);
        }

        if (!hasActive) return (null, sawExpired ? "grant_expired" : "grant_revoked");
        if (sawOriginMismatch) return (null, "site_origin_mismatch");
        if (sawPurposeMismatch) return (null, "purpose_mismatch");
        if (sawConsumerMismatch) return (null, "consumer_mismatch");
        if (sawScopeMismatch) return (null, "scope_denied");
        return (null, "grant_required");
    }

    private static async Task PersistDeniedAsync(
        IDataSession session,
        KeyVaultEntry entry,
        FriendCallerContext caller,
        Guid? membershipId,
        Guid? grantId,
        string? consumerKey,
        string purpose,
        Guid? branchId,
        string? nativeSessionRef,
        string? sanitizedNote,
        string outcomeCode,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var usage = KeyVaultUsageLog.RecordDenied(
            Guid.NewGuid(),
            entry.Id,
            entry.DisplayName,
            entry.Kind,
            grantId,
            entry.SecretVersion,
            consumerKey,
            caller.Agent.Id,
            caller.Agent.Name,
            membershipId,
            caller.Connector.Id,
            caller.Project?.Id,
            caller.Project?.Name,
            branchId,
            nativeSessionRef,
            purpose,
            sanitizedNote,
            outcomeCode,
            now,
            entry.Category,
            entry.SiteDomain,
            entry.SiteOrigin);
        session.Add(usage);
        session.Add(KeyVaultAuditLog.Create(
            Guid.NewGuid(),
            entry.Id,
            entry.DisplayName,
            grantId,
            usage.Id,
            KeyVaultAuditActions.UsageDenied,
            KeyVaultOwnerKinds.Agent,
            caller.Agent.Id,
            caller.Agent.Name,
            caller.Agent.Id,
            caller.Agent.Name,
            caller.Project?.Id,
            branchId,
            purpose,
            $"Denied Key Vault consumption for '{caller.Agent.Name}' ({outcomeCode}).",
            sanitizedNote,
            KeyVaultUsageStatuses.Denied,
            now,
            entry.Category,
            entry.SiteDomain,
            entry.SiteOrigin));
        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
    }

    internal static void RevokeAgentAccess(IDataSession session, Guid agentId, DateTimeOffset now)
    {
        var grants = session.Query<KeyVaultGrant>()
            .Where(g => g.AgentId == agentId && g.Status == KeyVaultGrantStatuses.Active)
            .ToList();
        var entries = grants.Select(g => g.EntryId).Distinct().ToList();
        var entryInfo = entries.Count == 0
            ? new Dictionary<Guid, KeyVaultEntry>()
            : session.QueryNoTracking<KeyVaultEntry>()
                .Where(e => entries.Contains(e.Id))
                .ToDictionary(e => e.Id);

        foreach (var grant in grants)
        {
            grant.Revoke(now);
            entryInfo.TryGetValue(grant.EntryId, out var grantedEntry);
            session.Add(KeyVaultAuditLog.Create(
                Guid.NewGuid(),
                grant.EntryId,
                grantedEntry?.DisplayName ?? string.Empty,
                grant.Id,
                usageId: null,
                KeyVaultAuditActions.GrantRevoked,
                KeyVaultActorKinds.System,
                null,
                null,
                agentId,
                LoadAgentName(session, agentId),
                grant.ProjectId,
                grant.BranchId,
                null,
                "Revoked Key Vault grant after friend archival.",
                null,
                KeyVaultGrantStatuses.Revoked,
                now,
                grantedEntry?.Category ?? KeyVaultEntryCategories.General,
                grantedEntry?.SiteDomain,
                grant.SiteOrigin ?? grantedEntry?.SiteOrigin));
        }

        var leases = session.Query<KeyVaultUsageLog>()
            .Where(u => u.AgentId == agentId && u.Status == KeyVaultUsageStatuses.InUse)
            .ToList();
        foreach (var lease in leases)
        {
            TerminateLeaseOnIdentityLoss(session, lease, "agent_archived", now);
        }
    }

    internal static void RevokeConnectorLeases(IDataSession session, Guid connectorId, DateTimeOffset now)
    {
        var leases = session.Query<KeyVaultUsageLog>()
            .Where(u => u.ConnectorId == connectorId && u.Status == KeyVaultUsageStatuses.InUse)
            .ToList();
        foreach (var lease in leases)
        {
            TerminateLeaseOnIdentityLoss(session, lease, "connector_revoked", now);
        }
    }

    private static void TerminateLeaseOnIdentityLoss(IDataSession session, KeyVaultUsageLog lease, string reasonCode, DateTimeOffset now)
    {
        if (lease.ExpiresAt is { } exp && exp <= now)
        {
            lease.MarkExpired(now);
            session.Add(KeyVaultAuditLog.Create(
                Guid.NewGuid(), lease.EntryId, lease.EntryDisplayNameSnapshot, lease.GrantId, lease.Id,
                KeyVaultAuditActions.UsageExpired, KeyVaultActorKinds.System, null, null,
                lease.AgentId, lease.AgentDisplayNameSnapshot, lease.ProjectId, lease.BranchId, lease.Purpose,
                "Active Key Vault lease expired prior to identity revocation.",
                lease.SanitizedNote, KeyVaultUsageStatuses.Expired, now,
                lease.CategorySnapshot, lease.SiteDomainSnapshot, lease.SiteOriginSnapshot,
                lease.DeviceConnectorId, lease.DeviceInstallationId, lease.DeviceDisplayName));
        }
        else
        {
            lease.MarkRevoked(reasonCode, now);
            session.Add(KeyVaultAuditLog.Create(
                Guid.NewGuid(), lease.EntryId, lease.EntryDisplayNameSnapshot, lease.GrantId, lease.Id,
                KeyVaultAuditActions.UsageRevoked, KeyVaultActorKinds.System, null, null,
                lease.AgentId, lease.AgentDisplayNameSnapshot, lease.ProjectId, lease.BranchId, lease.Purpose,
                $"Terminated active Key Vault lease ({reasonCode}).",
                lease.SanitizedNote, KeyVaultUsageStatuses.Revoked, now,
                lease.CategorySnapshot, lease.SiteDomainSnapshot, lease.SiteOriginSnapshot,
                lease.DeviceConnectorId, lease.DeviceInstallationId, lease.DeviceDisplayName));
        }
    }

    private static void RevokeActiveLeases(
        IDataSession session,
        Guid entryId,
        Guid? grantId,
        string reasonCode,
        DateTimeOffset now,
        string entryDisplaySnapshot,
        string actorKind,
        Guid? actorAgentId,
        string? actorNameSnapshot,
        string categorySnapshot = KeyVaultEntryCategories.General,
        string? siteDomainSnapshot = null,
        string? siteOriginSnapshot = null)
    {
        var query = session.Query<KeyVaultUsageLog>()
            .Where(u => u.EntryId == entryId && u.Status == KeyVaultUsageStatuses.InUse);
        if (grantId is { } gid) query = query.Where(u => u.GrantId == gid);

        foreach (var lease in query.ToList())
        {
            if (lease.ExpiresAt is { } exp && exp <= now)
            {
                lease.MarkExpired(now);
                session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(), entryId, entryDisplaySnapshot, lease.GrantId, lease.Id,
                    KeyVaultAuditActions.UsageExpired, KeyVaultActorKinds.System, null, null,
                    lease.AgentId, lease.AgentDisplayNameSnapshot, lease.ProjectId, lease.BranchId, lease.Purpose,
                    "Active Key Vault lease expired prior to revocation.",
                    lease.SanitizedNote, KeyVaultUsageStatuses.Expired, now,
                    lease.CategorySnapshot, lease.SiteDomainSnapshot, lease.SiteOriginSnapshot,
                    lease.DeviceConnectorId, lease.DeviceInstallationId, lease.DeviceDisplayName));
            }
            else
            {
                lease.MarkRevoked(reasonCode, now);
                session.Add(KeyVaultAuditLog.Create(
                    Guid.NewGuid(), entryId, entryDisplaySnapshot, lease.GrantId, lease.Id,
                    KeyVaultAuditActions.UsageRevoked, actorKind, actorAgentId, actorNameSnapshot,
                    lease.AgentId, lease.AgentDisplayNameSnapshot, lease.ProjectId, lease.BranchId, lease.Purpose,
                    $"Terminated active Key Vault lease ({reasonCode}).",
                    lease.SanitizedNote, KeyVaultUsageStatuses.Revoked, now,
                    categorySnapshot, siteDomainSnapshot, siteOriginSnapshot,
                    lease.DeviceConnectorId, lease.DeviceInstallationId, lease.DeviceDisplayName));
            }
        }
    }

    private static int SweepExpiredLeasesLocked(IDataSession session, DateTimeOffset now)
    {
        var candidates = session.Query<KeyVaultUsageLog>()
            .Where(u => u.Status == KeyVaultUsageStatuses.InUse && u.ExpiresAt != null)
            .ToList();
        var expiredCount = 0;
        foreach (var lease in candidates)
        {
            if (lease.ExpiresAt is not { } exp || exp > now) continue;
            lease.MarkExpired(now);
            expiredCount++;
            session.Add(KeyVaultAuditLog.Create(
                Guid.NewGuid(), lease.EntryId, lease.EntryDisplayNameSnapshot, lease.GrantId, lease.Id,
                KeyVaultAuditActions.UsageExpired, KeyVaultActorKinds.System, null, null,
                lease.AgentId, lease.AgentDisplayNameSnapshot, lease.ProjectId, lease.BranchId, lease.Purpose,
                $"Key Vault lease expired at {exp:O}.",
                lease.SanitizedNote, KeyVaultUsageStatuses.Expired, now,
                lease.CategorySnapshot, lease.SiteDomainSnapshot, lease.SiteOriginSnapshot,
                lease.DeviceConnectorId, lease.DeviceInstallationId, lease.DeviceDisplayName));
        }
        return expiredCount;
    }
}
