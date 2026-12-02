using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.KeyVault;

public sealed partial class KeyVaultService
{
    public async Task<BrowserLoginResult> ExecuteBrowserLoginAsync(
        Guid projectId,
        BrowserLoginRequest request,
        CancellationToken cancellationToken = default)
    {
        if (projectId == Guid.Empty) throw Fail.Validation("project_id is required.", "project_id");
        if (request is null) throw Fail.Validation("A browser login request payload is required.");
        if (request.MembershipId == Guid.Empty || request.ReceiverInstanceId == Guid.Empty ||
            request.PreviewId == Guid.Empty || request.EntryId == Guid.Empty || request.Generation < 0)
            throw Fail.Validation("Valid membership, receiver instance, generation, preview, and entry identifiers are required.");
        if (request.GrantId == Guid.Empty) throw Fail.Validation("grant_id must not be empty when specified.", "grant_id");
        if (request.BranchId == Guid.Empty) throw Fail.Validation("branch_id must not be empty when specified.", "branch_id");

        var (_, normalizedSiteOrigin) = KeyVaultSanitizer.NormalizeHttpsSiteOrigin(request.SiteOrigin, "site_origin");
        var sanitizedNote = KeyVaultSanitizer.SanitizeNote(request.NativeSessionRef);
        var startedAt = clock.UtcNow;
        var ttlSeconds = Math.Clamp(request.LeaseSeconds ?? 30, KeyVaultContract.MinLeaseSeconds, 30);
        var expiresAt = startedAt.AddSeconds(ttlSeconds);

        var principal = await authenticator.RevalidateAsync(accessor.Current, cancellationToken);
        if (principal.Kind != PrincipalKind.Connector || principal.ConnectorId is not { } connectorId ||
            principal.AgentId is not { } agentId || principal.TokenId is not { } tokenId)
            throw Fail.Forbidden("Only an authenticated friend receiver connector may trigger browser_login.");
        if (!principal.CanAccess(projectId)) throw Fail.NotFound("Project");

        if (!consumers.TryGetValue(KeyVaultConsumerKeys.ReceiverBrowserLogin, out var rawConsumer) ||
            rawConsumer is not KeyVaultBrowserLoginConsumer loginConsumer)
        {
            throw new BusinessException(BusinessErrorCodes.KeyVaultConsumerUnavailable,
                "No verified browser login consumer integration is available.");
        }

        Guid targetBranchId;
        Guid membershipId;
        Guid installationId;
        string? deviceDisplayName;
        KeyVaultEntry entrySnapshot;
        Guid preMatchedGrantId;
        int entrySecretVersion;

        await using (var session = await sessions.BeginWriteAsync(cancellationToken))
        {
            SweepExpiredLeasesLocked(session, startedAt);
            var caller = RequireFriendCaller(session, principal, projectId, request.BranchId);
            if (caller.Member is null || caller.Member.MembershipId != request.MembershipId ||
                caller.Member.ParticipationConnectorId != connectorId || caller.EffectiveBranchId is not { } resolvedBranchId)
                throw Fail.Forbidden("The requested membership route does not belong to this authenticated receiver.");
            membershipId = caller.Member.MembershipId;
            targetBranchId = resolvedBranchId;

            var endpoint = ReceiverEndpointProfiles.Find(session, connectorId);
            if (endpoint is not { InstallationId: { } boundInstallationId } || boundInstallationId == Guid.Empty)
                throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "The receiver device installation identity is not paired.");
            installationId = boundInstallationId;

            var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
            if (lease is null || lease.InstallationId != installationId || !lease.IsHeldBy(request.ReceiverInstanceId, startedAt))
                throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Browser login requires the current live receiver device lease.");

            deviceDisplayName = TruncateDeviceDisplayName(KeyVaultSanitizer.SanitizeNote(
                caller.Connector.DisplayName ?? endpoint.DisplayName ?? caller.Connector.HarnessName));

            var route = BranchSessions.Find(session, caller.Member, caller.Project!, targetBranchId)
                ?? throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The browser session route is no longer active.");
            if (route.SessionGeneration != request.Generation || WorkspaceBindings.Receipt(route) is not { State: "ready" })
                throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The browser workspace generation is stale.");

            var entry = session.QueryNoTracking<KeyVaultEntry>()
                .SingleOrDefault(item => item.Id == request.EntryId && item.DeletedAt == null)
                ?? throw Fail.NotFound("Key vault entry");
            entrySnapshot = entry;
            entrySecretVersion = entry.SecretVersion;

            if (entry.Category != KeyVaultEntryCategories.WebsiteAccount ||
                entry.Kind != KeyVaultCredentialKinds.UsernamePassword)
            {
                await PersistBrowserLoginDeniedAsync(session, entry, caller, membershipId, grantId: null, targetBranchId,
                    request.NativeSessionRef, sanitizedNote, "entry_not_website_account", startedAt,
                    connectorId, installationId, deviceDisplayName, cancellationToken);
                throw Fail.Validation("Only website_account username_password entries support browser_login.", "entry_id");
            }

            if (entry.Status == KeyVaultEntryStatuses.Revoked)
            {
                await PersistBrowserLoginDeniedAsync(session, entry, caller, membershipId, grantId: null, targetBranchId,
                    request.NativeSessionRef, sanitizedNote, "entry_revoked", startedAt,
                    connectorId, installationId, deviceDisplayName, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultCredentialRevoked, "The Key Vault entry has been revoked.");
            }

            if (entry.Status != KeyVaultEntryStatuses.Active)
            {
                await PersistBrowserLoginDeniedAsync(session, entry, caller, membershipId, grantId: null, targetBranchId,
                    request.NativeSessionRef, sanitizedNote, "entry_pending_approval", startedAt,
                    connectorId, installationId, deviceDisplayName, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultGrantRequired, "The Key Vault entry has not been approved by the user.");
            }

            if (!string.Equals(entry.SiteOrigin, normalizedSiteOrigin, StringComparison.Ordinal))
            {
                await PersistBrowserLoginDeniedAsync(session, entry, caller, membershipId, grantId: null, targetBranchId,
                    request.NativeSessionRef, sanitizedNote, "site_origin_mismatch", startedAt,
                    connectorId, installationId, deviceDisplayName, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultGrantRequired, "The requested site_origin does not match this credential entry.");
            }

            var secretRowsCheck = session.QueryNoTracking<KeyVaultSecretField>()
                .Where(f => f.EntryId == entry.Id)
                .ToDictionary(f => f.FieldKey, StringComparer.Ordinal);
            KeyVaultSanitizer.RejectSecretInMetadata(
                ReadExistingPlaintextsBestEffort(entry, secretRowsCheck),
                noteOrReason: request.NativeSessionRef,
                noteFieldName: "native_session_ref");

            var candidateGrants = session.QueryNoTracking<KeyVaultGrant>()
                .Where(g => g.EntryId == entry.Id && g.AgentId == agentId)
                .ToList();
            if (request.GrantId is { } explicitGrantId)
                candidateGrants = candidateGrants.Where(g => g.Id == explicitGrantId).ToList();

            var (matchedGrant, denialCode) = MatchGrantForBrowserLogin(
                candidateGrants, entry.SiteOrigin, projectId, targetBranchId, connectorId, installationId, startedAt);
            if (matchedGrant is null)
            {
                await PersistBrowserLoginDeniedAsync(session, entry, caller, membershipId, candidateGrants.FirstOrDefault()?.Id,
                    targetBranchId, request.NativeSessionRef, sanitizedNote, denialCode, startedAt,
                    connectorId, installationId, deviceDisplayName, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultGrantRequired,
                    denialCode == "device_not_authorized"
                        ? "This receiver device is not authorized on the Key Vault grant."
                        : "You do not hold a valid authorization grant for this website account and device.");
            }
            preMatchedGrantId = matchedGrant.Id;

            if (!browserPreviews.TryValidatePreviewForBrowserLogin(
                    projectId, targetBranchId, request.PreviewId, membershipId, connectorId, tokenId,
                    request.ReceiverInstanceId, request.Generation, normalizedSiteOrigin,
                    expectedStreamId: null, expectedControlRevision: null,
                    out var previewDenialCode, out _, out _))
            {
                await PersistBrowserLoginDeniedAsync(session, entry, caller, membershipId, preMatchedGrantId,
                    targetBranchId, request.NativeSessionRef, sanitizedNote, previewDenialCode ?? "preview_not_active", startedAt,
                    connectorId, installationId, deviceDisplayName, cancellationToken);
                throw new BusinessException(
                    previewDenialCode == "control_takeover_active" ? BusinessErrorCodes.ResourceBusy : BusinessErrorCodes.ParticipationStale,
                    $"Browser preview is not ready for authorized login ({previewDenialCode}).");
            }
        }

        // Step 1: Pre-verify isolated page DOM, origin, and control state BEFORE decrypting secrets.
        var usageId = Guid.NewGuid();
        var prepAttempt = await browserPreviews.PrepareBrowserLoginAsync(
            usageId, projectId, targetBranchId, request.PreviewId, membershipId, connectorId, tokenId,
            request.ReceiverInstanceId, request.Generation, normalizedSiteOrigin, expiresAt, cancellationToken);

        var (prepValid, prepDenialCode, verifiedDocOrigin) = ValidatePrepareAttempt(prepAttempt, usageId, request.PreviewId, normalizedSiteOrigin);
        if (!prepValid)
        {
            await using var denySession = await sessions.BeginWriteAsync(cancellationToken);
            var caller = RequireFriendCaller(denySession, principal, projectId, request.BranchId);
            await PersistBrowserLoginDeniedAsync(denySession, entrySnapshot, caller, membershipId, preMatchedGrantId,
                targetBranchId, request.NativeSessionRef, sanitizedNote, prepDenialCode!, clock.UtcNow,
                connectorId, installationId, deviceDisplayName, cancellationToken);
            return new BrowserLoginResult
            {
                UsageId = usageId,
                Status = KeyVaultUsageStatuses.Denied,
                OutcomeCode = prepDenialCode,
                SiteOrigin = normalizedSiteOrigin,
                ActualOrigin = verifiedDocOrigin,
                SafeSummary = $"Authorized browser login was denied prior to decryption ({prepDenialCode}).",
                StartedAt = startedAt,
                CompletedAt = clock.UtcNow
            };
        }

        // Step 2: Re-verify grant, device, entry, and preview control in a fresh transaction before decrypting.
        var step2Now = clock.UtcNow;
        if (step2Now >= expiresAt)
        {
            await using var expSession = await sessions.BeginWriteAsync(cancellationToken);
            var caller = RequireFriendCaller(expSession, principal, projectId, request.BranchId);
            await PersistBrowserLoginDeniedAsync(expSession, entrySnapshot, caller, membershipId, preMatchedGrantId,
                targetBranchId, request.NativeSessionRef, sanitizedNote, "expired", step2Now,
                connectorId, installationId, deviceDisplayName, cancellationToken);
            return new BrowserLoginResult
            {
                UsageId = usageId,
                Status = KeyVaultUsageStatuses.Denied,
                OutcomeCode = "expired",
                SiteOrigin = normalizedSiteOrigin,
                ActualOrigin = verifiedDocOrigin,
                SafeSummary = "Browser login prepare window expired prior to execution.",
                StartedAt = startedAt,
                CompletedAt = step2Now
            };
        }

        KeyVaultResolvedSecret? resolvedSecret = null;
        string? agentNameSnapshot;
        Guid actualGrantId;

        await using (var session = await sessions.BeginWriteAsync(cancellationToken))
        {
            var caller = RequireFriendCaller(session, principal, projectId, request.BranchId);
            agentNameSnapshot = caller.Agent.Name;

            var endpoint = ReceiverEndpointProfiles.Find(session, connectorId);
            var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
            if (endpoint is not { InstallationId: { } activeInstall } || activeInstall != installationId ||
                lease is null || !lease.IsHeldBy(request.ReceiverInstanceId, step2Now))
            {
                await PersistBrowserLoginDeniedAsync(session, entrySnapshot, caller, membershipId, preMatchedGrantId,
                    targetBranchId, request.NativeSessionRef, sanitizedNote, "device_not_authorized", step2Now,
                    connectorId, installationId, deviceDisplayName, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Receiver device authorization changed prior to login.");
            }

            var entry = session.Query<KeyVaultEntry>()
                .SingleOrDefault(item => item.Id == request.EntryId && item.DeletedAt == null);
            if (entry is null || entry.Status != KeyVaultEntryStatuses.Active ||
                entry.Category != KeyVaultEntryCategories.WebsiteAccount ||
                entry.SecretVersion != entrySecretVersion ||
                !string.Equals(entry.SiteOrigin, normalizedSiteOrigin, StringComparison.Ordinal))
            {
                await PersistBrowserLoginDeniedAsync(session, entrySnapshot, caller, membershipId, preMatchedGrantId,
                    targetBranchId, request.NativeSessionRef, sanitizedNote, "entry_changed_or_revoked", step2Now,
                    connectorId, installationId, deviceDisplayName, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultCredentialRevoked, "The Key Vault entry is no longer valid for this login.");
            }

            var grant = session.Query<KeyVaultGrant>()
                .SingleOrDefault(g => g.Id == preMatchedGrantId && g.EntryId == entry.Id && g.AgentId == agentId);
            var (matchedGrant, denialCode) = grant is null
                ? (null, "grant_revoked")
                : MatchGrantForBrowserLogin([grant], entry.SiteOrigin, projectId, targetBranchId, connectorId, installationId, step2Now);
            if (matchedGrant is null)
            {
                await PersistBrowserLoginDeniedAsync(session, entry, caller, membershipId, preMatchedGrantId,
                    targetBranchId, request.NativeSessionRef, sanitizedNote, denialCode, step2Now,
                    connectorId, installationId, deviceDisplayName, cancellationToken);
                throw new BusinessException(BusinessErrorCodes.KeyVaultGrantRequired, "The Key Vault authorization grant is no longer active.");
            }
            actualGrantId = matchedGrant.Id;

            if (!browserPreviews.TryValidatePreviewForBrowserLogin(
                    projectId, targetBranchId, request.PreviewId, membershipId, connectorId, tokenId,
                    request.ReceiverInstanceId, request.Generation, normalizedSiteOrigin,
                    prepAttempt.StreamId, prepAttempt.ControlRevision,
                    out var recheckFail, out _, out _))
            {
                await PersistBrowserLoginDeniedAsync(session, entry, caller, membershipId, actualGrantId,
                    targetBranchId, request.NativeSessionRef, sanitizedNote, recheckFail ?? "preview_changed", step2Now,
                    connectorId, installationId, deviceDisplayName, cancellationToken);
                return new BrowserLoginResult
                {
                    UsageId = usageId,
                    Status = KeyVaultUsageStatuses.Denied,
                    OutcomeCode = recheckFail ?? "preview_changed",
                    SiteOrigin = normalizedSiteOrigin,
                    ActualOrigin = verifiedDocOrigin,
                    SafeSummary = $"Browser login blocked prior to credential release ({recheckFail ?? "preview_changed"}).",
                    StartedAt = startedAt,
                    CompletedAt = step2Now
                };
            }

            var secretRows = session.Query<KeyVaultSecretField>()
                .Where(f => f.EntryId == entry.Id)
                .ToDictionary(f => f.FieldKey, StringComparer.Ordinal);
            resolvedSecret = UnprotectEntrySecret(entry, secretRows);

            var inUse = KeyVaultUsageLog.StartInUse(
                usageId, entry.Id, entry.DisplayName, entry.Kind, actualGrantId, entry.SecretVersion,
                KeyVaultConsumerKeys.ReceiverBrowserLogin, agentId, agentNameSnapshot, membershipId, connectorId,
                projectId, caller.Project?.Name, targetBranchId, sanitizedNote,
                KeyVaultWebsitePurposes.BrowserLogin, sanitizedNote, startedAt, expiresAt,
                entry.Category, entry.SiteDomain, entry.SiteOrigin,
                connectorId, installationId, deviceDisplayName);
            session.Add(inUse);
            session.Add(KeyVaultAuditLog.Create(
                Guid.NewGuid(), entry.Id, entry.DisplayName, actualGrantId, usageId,
                KeyVaultAuditActions.UsageStarted, KeyVaultOwnerKinds.Agent, agentId, agentNameSnapshot,
                agentId, agentNameSnapshot, projectId, targetBranchId, KeyVaultWebsitePurposes.BrowserLogin,
                $"Friend '{agentNameSnapshot}' started Key Vault consumption via '{KeyVaultConsumerKeys.ReceiverBrowserLogin}' for 'browser_login'.",
                sanitizedNote, KeyVaultUsageStatuses.InUse, step2Now,
                entry.Category, entry.SiteDomain, entry.SiteOrigin,
                connectorId, installationId, deviceDisplayName));
            await session.SaveChangesAsync(cancellationToken);
            await session.CommitAsync(cancellationToken);
        }

        var step2Context = new KeyVaultBrowserLoginConsumer.Step2Context
        {
            UsageId = usageId,
            ProjectId = projectId,
            BranchId = targetBranchId,
            PreviewId = request.PreviewId,
            MembershipId = membershipId,
            ConnectorId = connectorId,
            TokenId = tokenId,
            ReceiverInstanceId = request.ReceiverInstanceId,
            Generation = request.Generation,
            SiteOrigin = normalizedSiteOrigin,
            ExpectedStreamId = prepAttempt.StreamId!.Value,
            ExpectedControlRevision = prepAttempt.ControlRevision,
            ExpectedPageGeneration = prepAttempt.Response!.PageGeneration,
            ExpiresAt = expiresAt
        };

        KeyVaultConsumerOutcome? outcome = null;
        string? unhandledOutcomeCode = null;
        string? safeSummary = null;
        try
        {
            using var scope = loginConsumer.BeginStep2Scope(step2Context);
            var execContext = new KeyVaultExecutionContext
            {
                UsageId = usageId,
                EntryId = request.EntryId,
                SecretVersion = entrySecretVersion,
                GrantId = actualGrantId,
                AgentId = agentId,
                MembershipId = membershipId,
                ConnectorId = connectorId,
                ProjectId = projectId,
                BranchId = targetBranchId,
                NativeSessionRef = sanitizedNote,
                Purpose = KeyVaultWebsitePurposes.BrowserLogin,
                StartedAt = startedAt,
                ExpiresAt = expiresAt
            };
            outcome = await loginConsumer.ExecuteAsync(resolvedSecret!, execContext, cancellationToken);
            safeSummary = KeyVaultSanitizer.SanitizeNote(outcome.SafeSummary, resolvedSecret);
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

        return new BrowserLoginResult
        {
            UsageId = usageId,
            Status = finalStatus,
            OutcomeCode = finalCode,
            SiteOrigin = normalizedSiteOrigin,
            // Do not fall back to Step 1 verifiedDocOrigin: Step 2 ActualOrigin must reflect only Receiver's reported login_result origin.
            ActualOrigin = step2Context.ActualOrigin,
            SafeSummary = safeSummary,
            StartedAt = startedAt,
            CompletedAt = completedAt
        };
    }

    private static (bool Valid, string? FailureCode, string? NormalizedDocOrigin) ValidatePrepareAttempt(
        BrowserLoginPrepareAttempt attempt,
        Guid expectedUsageId,
        Guid expectedPreviewId,
        string expectedSiteOrigin)
    {
        if (attempt.FailureCode is not null)
            return (false, attempt.FailureCode, null);
        var response = attempt.Response;
        if (!attempt.Enqueued || response is null ||
            response.UsageId != expectedUsageId || response.PreviewId != expectedPreviewId)
            return (false, "prepare_invalid", null);

        string? normalizedDoc = null;
        if (!string.IsNullOrWhiteSpace(response.DocumentOrigin))
        {
            try { (_, normalizedDoc) = KeyVaultSanitizer.NormalizeHttpsSiteOrigin(response.DocumentOrigin, "document_origin"); }
            catch { normalizedDoc = null; }
        }

        if (!response.Ready)
            return (false, response.Reason ?? "page_unavailable", normalizedDoc);
        if (!string.Equals(response.Controller, BrowserPreviewControllers.Agent, StringComparison.Ordinal))
            return (false, "not_agent_control", normalizedDoc);
        if (response.ControlRevision != attempt.ControlRevision)
            return (false, "stale_control_revision", normalizedDoc);
        if (response.PageGeneration < 0)
            return (false, "page_unavailable", normalizedDoc);
        if (normalizedDoc is null || !string.Equals(normalizedDoc, expectedSiteOrigin, StringComparison.Ordinal))
            return (false, "origin_mismatch", normalizedDoc);

        string? normalizedForm = null;
        if (!string.IsNullOrWhiteSpace(response.FormOrigin))
        {
            try { (_, normalizedForm) = KeyVaultSanitizer.NormalizeHttpsSiteOrigin(response.FormOrigin, "form_origin"); }
            catch { normalizedForm = null; }
        }
        if (normalizedForm is null || !string.Equals(normalizedForm, expectedSiteOrigin, StringComparison.Ordinal))
            return (false, "cross_origin_form", normalizedDoc);
        if (!response.HasPasswordField)
            return (false, "password_field_missing", normalizedDoc);
        if (response.HasCrossOriginIframe)
            return (false, "cross_origin_iframe", normalizedDoc);

        return (true, null, normalizedDoc);
    }

    private static (KeyVaultGrant? Grant, string DenialCode) MatchGrantForBrowserLogin(
        IReadOnlyList<KeyVaultGrant> grants,
        string? entrySiteOrigin,
        Guid projectId,
        Guid branchId,
        Guid callerConnectorId,
        Guid callerInstallationId,
        DateTimeOffset now)
    {
        if (grants.Count == 0) return (null, "grant_required");

        var hasActive = false;
        var sawExpired = false;
        var sawOriginMismatch = false;
        var sawScopeMismatch = false;
        var sawConsumerMismatch = false;
        var sawPurposeMismatch = false;
        var sawDeviceDenied = false;

        foreach (var grant in grants)
        {
            if (grant.Status != KeyVaultGrantStatuses.Active) continue;
            if (grant.ExpiresAt is { } exp && exp <= now) { sawExpired = true; continue; }
            hasActive = true;

            if (!string.Equals(grant.SiteOrigin, entrySiteOrigin, StringComparison.Ordinal))
            { sawOriginMismatch = true; continue; }

            var scopeOk = grant.ScopeKind switch
            {
                KeyVaultScopeKinds.AnyAuthorizedSession => true,
                KeyVaultScopeKinds.Project => grant.ProjectId == projectId,
                KeyVaultScopeKinds.Branch => grant.ProjectId == projectId && grant.BranchId == branchId,
                _ => false
            };
            if (!scopeOk) { sawScopeMismatch = true; continue; }

            if (grant.ConsumerKey is not null &&
                !string.Equals(grant.ConsumerKey, KeyVaultConsumerKeys.ReceiverBrowserLogin, StringComparison.Ordinal))
            { sawConsumerMismatch = true; continue; }

            if (!grant.AllowedPurposes.Contains(KeyVaultWebsitePurposes.BrowserLogin, StringComparer.Ordinal))
            { sawPurposeMismatch = true; continue; }

            var bindings = ReadGrantDevices(grant.DeviceBindingsJson);
            if (!bindings.Any(b => b.ConnectorId == callerConnectorId && b.InstallationId == callerInstallationId))
            { sawDeviceDenied = true; continue; }

            return (grant, string.Empty);
        }

        if (!hasActive) return (null, sawExpired ? "grant_expired" : "grant_revoked");
        if (sawOriginMismatch) return (null, "site_origin_mismatch");
        if (sawPurposeMismatch) return (null, "purpose_mismatch");
        if (sawConsumerMismatch) return (null, "consumer_mismatch");
        if (sawScopeMismatch) return (null, "scope_denied");
        if (sawDeviceDenied) return (null, "device_not_authorized");
        return (null, "grant_required");
    }

    private static async Task PersistBrowserLoginDeniedAsync(
        IDataSession session,
        KeyVaultEntry entry,
        FriendCallerContext caller,
        Guid membershipId,
        Guid? grantId,
        Guid branchId,
        string? nativeSessionRef,
        string? sanitizedNote,
        string outcomeCode,
        DateTimeOffset now,
        Guid deviceConnectorId,
        Guid deviceInstallationId,
        string? deviceDisplayName,
        CancellationToken cancellationToken)
    {
        var usage = KeyVaultUsageLog.RecordDenied(
            Guid.NewGuid(),
            entry.Id,
            entry.DisplayName,
            entry.Kind,
            grantId,
            entry.SecretVersion,
            KeyVaultConsumerKeys.ReceiverBrowserLogin,
            caller.Agent.Id,
            caller.Agent.Name,
            membershipId,
            caller.Connector.Id,
            caller.Project?.Id,
            caller.Project?.Name,
            branchId,
            nativeSessionRef,
            KeyVaultWebsitePurposes.BrowserLogin,
            sanitizedNote,
            outcomeCode,
            now,
            entry.Category,
            entry.SiteDomain,
            entry.SiteOrigin,
            deviceConnectorId,
            deviceInstallationId,
            deviceDisplayName);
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
            KeyVaultWebsitePurposes.BrowserLogin,
            $"Denied Key Vault consumption for '{caller.Agent.Name}' ({outcomeCode}).",
            sanitizedNote,
            KeyVaultUsageStatuses.Denied,
            now,
            entry.Category,
            entry.SiteDomain,
            entry.SiteOrigin,
            deviceConnectorId,
            deviceInstallationId,
            deviceDisplayName));
        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
    }

    private static string? TruncateDeviceDisplayName(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : (value.Length <= 100 ? value : value[..100]);
}
