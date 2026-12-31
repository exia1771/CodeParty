using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Events;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Instance control synchronization independent of project membership and inboxes.</summary>
public sealed class ReceiverModelSettingsService(IDataSessionFactory sessions, IPrincipalAccessor accessor, IClock clock,
    IEventNotifier notifier, ReceiverModelCatalogRefresh modelCatalogRefresh) : IReceiverModelSettingsService
{
    private static readonly ReceiverModelCatalog EmptyCatalog = CreateEmptyCatalog();

    public async Task<ReceiverModelSettingsIntentView> ReadIntentAsync(Guid receiverInstanceId, bool supportsBranchOverrides,
        bool supportsServiceTiers, CancellationToken cancellationToken = default)
    {
        if (receiverInstanceId == Guid.Empty) throw Fail.Validation("A receiver instance is required.", "receiver_instance_id");
        if (supportsServiceTiers && !supportsBranchOverrides)
            throw Fail.Validation("supports_service_tiers requires supports_branch_overrides=true.", "supports_service_tiers");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var lease = RequireLease(session, receiverInstanceId, clock.UtcNow);
        var settings = session.QueryNoTracking<ReceiverModelSettings>().SingleOrDefault(item => item.ConnectorId == lease.ConnectorId);
        return new ReceiverModelSettingsIntentView
        {
            ConnectorId = lease.ConnectorId,
            ReceiverInstanceId = lease.ReceiverInstanceId,
            Revision = settings?.Revision ?? 0,
            Desired = ReceiverModelSettingsRules.Read<ReceiverModelSelection>(settings?.DesiredJson),
            RouteOverrides = supportsBranchOverrides ? RouteModelSettingsRules.Overrides(session, lease.ConnectorId, supportsServiceTiers) : null
        };
    }

    public async Task<ReceiverModelSettingsView> SyncAsync(ReceiverModelSettingsSync command, CancellationToken cancellationToken = default)
    {
        if (command is null || command.ReceiverInstanceId == Guid.Empty) throw Fail.Validation("A receiver instance is required.", "receiver_instance_id");
        var submittedCatalog = command.Catalog is { } submitted ? ReceiverModelSettingsRules.ValidateCatalog(submitted) : null;
        if (submittedCatalog is not null && command.NativeDefault is not null)
            throw Fail.Validation("Include native_default inside a submitted catalog.", "native_default");
        if (submittedCatalog is null && command.CatalogRefresh?.Success == true)
            throw Fail.Validation("A successful catalog refresh requires a catalog.", "catalog");
        ReceiverModelSettingsRules.ValidateNativeDefault(command.NativeDefault, "native_default");
        // receiver-route-model-settings.md §3: new fields only from an instance that implements the extension.
        var supportsRoutes = command.SupportsRouteOverrides == true;
        var supportsBranches = supportsRoutes && command.SupportsBranchOverrides == true;
        var supportsServiceTiers = command.SupportsServiceTiers == true;
        if (command.SupportsBranchOverrides == true && !supportsRoutes)
            throw Fail.Validation("supports_branch_overrides requires supports_route_overrides=true.", "supports_branch_overrides");
        if (supportsServiceTiers && !supportsBranches)
            throw Fail.Validation("supports_service_tiers requires supports_branch_overrides=true.", "supports_service_tiers");
        if (!supportsServiceTiers && submittedCatalog is not null && ReceiverModelSettingsRules.HasSpeedMetadata(submittedCatalog))
            throw Fail.Validation("Speed metadata requires supports_service_tiers=true.", "catalog");
        if (command.RouteReceipts is { } routeReceipts)
        {
            if (!supportsRoutes) throw Fail.Validation("route_receipts require supports_route_overrides=true.", "route_receipts");
            if (routeReceipts.Count > RouteModelSettingsRules.MaxRouteReceipts)
                throw Fail.Validation($"At most {RouteModelSettingsRules.MaxRouteReceipts} route receipts per synchronization.", "route_receipts");
            var seen = new HashSet<(Guid, Guid, Guid?)>();
            for (var index = 0; index < routeReceipts.Count; index++)
            {
                if (routeReceipts[index] is not { } item || !seen.Add((item.ProjectId, item.MembershipId, item.BranchId)))
                    throw Fail.Validation("Each route may appear once per synchronization.", $"route_receipts[{index}]");
                if (item.ServiceTier is not null && !supportsServiceTiers)
                    throw Fail.Validation("An explicit service tier requires supports_service_tiers=true.", $"route_receipts[{index}].service_tier");
            }
        }
        // Polls carrying only already-observed state must not queue behind desktop writes.
        if (command.CatalogRefresh is null && command.RouteReceipts is (null or { Count: 0 }))
        {
            await using var snapshot = await sessions.BeginReadAsync(cancellationToken);
            var observedAt = clock.UtcNow;
            var currentLease = RequireLease(snapshot, command.ReceiverInstanceId, observedAt);
            var observed = snapshot.QueryNoTracking<ReceiverModelSettings>()
                .SingleOrDefault(item => item.ConnectorId == currentLease.ConnectorId);
            var nextCatalog = ResolveCatalog(submittedCatalog, command.NativeDefault, ReadCatalog(observed));
            if (observed is not null && observed.ReceiverInstanceId == currentLease.ReceiverInstanceId
                && observed.InstallationId == currentLease.InstallationId && observed.AccessTokenId == accessor.Current.TokenId
                && observed.SupportsRouteOverrides == supportsBranches && observed.SupportsServiceTiers == supportsServiceTiers
                && observed.CatalogVersion == nextCatalog.Version
                && observed.CatalogJson == ReceiverModelSettingsRules.Json(nextCatalog)
                && (command.Receipt is null || observed.ReceiptJson == ReceiverModelSettingsRules.Json(command.Receipt)))
            {
                if (submittedCatalog is not null) modelCatalogRefresh.Published(observed, observedAt);
                return ReadView(snapshot, currentLease.ConnectorId, observed, observedAt, supportsBranches, supportsServiceTiers);
            }
        }

        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var now = clock.UtcNow;
        var lease = RequireLease(session, command.ReceiverInstanceId, now);
        var connectorId = lease.ConnectorId;
        var row = session.Query<ReceiverModelSettings>().SingleOrDefault(item => item.ConnectorId == connectorId);
        var previousCatalog = ReadCatalog(row);
        var previousDefault = previousCatalog?.NativeDefault;
        var catalog = ResolveCatalog(submittedCatalog, command.NativeDefault, previousCatalog);
        if (row is null) { row = ReceiverModelSettings.Create(connectorId); session.Add(row); }
        else if (row.CatalogVersion != catalog.Version)
        {
            // A later catalog can restore the same options. It still needs fresh native confirmations.
            var routes = session.Query<BranchRouteModelSetting>().Where(item => item.ConnectorId == connectorId
                && item.OverrideJson != null && item.ReceiptJson != null).ToList();
            foreach (var route in routes)
            {
                if (RouteModelSettingsRules.Override(route)?.ServiceTier is not null) route.ClearReceipt();
            }
        }
        row.Observe(lease.InstallationId, command.ReceiverInstanceId, accessor.Current.TokenId!.Value,
            catalog.Version, ReceiverModelSettingsRules.Json(catalog), now);
        row.DeclareRouteOverrides(supportsBranches, supportsServiceTiers);
        if (command.Receipt is { } receipt)
        {
            if (receipt.Revision < 0) throw Fail.Validation("The receipt revision must be nonnegative.", "receipt.revision");
            if (receipt.Revision > row.Revision)
                throw new BusinessException(BusinessErrorCodes.VersionConflict, "The receipt is for a future settings revision.");
            if (receipt.Revision == row.Revision)
            {
                var desired = ReceiverModelSettingsRules.Read<ReceiverModelSelection>(row.DesiredJson);
                ReceiverModelSettingsRules.ValidateReceipt(receipt, desired, catalog);
                row.Acknowledge(ReceiverModelSettingsRules.Json(receipt), now);
            }
            // A delayed older revision cannot overwrite the latest acknowledgement.
        }
        var canonicalRoutes = new HashSet<(Guid ProjectId, Guid MembershipId, Guid BranchId)>();
        var changes = new CommandContext(session, accessor.Current, null, now, Guid.NewGuid(), "model-sync");
        if (previousDefault != catalog.NativeDefault)
        {
            foreach (var member in session.Query<ProjectMember>().Where(item => item.ParticipationConnectorId == connectorId).ToList())
                changes.EmitFor(member.ProjectId, "receiver.model_default_updated", member.AgentId, null,
                    new { membership_id = member.MembershipId });
        }
        for (var index = 0; supportsBranches && index < (command.RouteReceipts?.Count ?? 0); index++)
        {
            var routeReceipt = command.RouteReceipts![index];
            var canonicalBranch = routeReceipt.BranchId ?? (
                from project in session.Query<Project>()
                join member in session.Query<ProjectMember>() on project.Id equals member.ProjectId
                where project.Id == routeReceipt.ProjectId && member.MembershipId == routeReceipt.MembershipId
                select member.ScopeBranchId ?? (Guid?)project.ActiveBranchId).SingleOrDefault() ?? Guid.Empty;
            if (!canonicalRoutes.Add((routeReceipt.ProjectId, routeReceipt.MembershipId, canonicalBranch)))
                throw Fail.Validation("Each branch route may appear once per synchronization.", $"route_receipts[{index}]");
            if (RouteModelSettingsRules.Accept(session, connectorId, row, catalog, supportsServiceTiers, routeReceipt, $"route_receipts[{index}]", out var route))
            {
                var member = session.Query<ProjectMember>().Single(item => item.ProjectId == routeReceipt.ProjectId && item.MembershipId == routeReceipt.MembershipId);
                var project = session.Query<Project>().Single(item => item.Id == routeReceipt.ProjectId);
                var currentGeneration = RouteModelSettingsRules.SessionGeneration(session, member, project, canonicalBranch);
                var existingStored = ReceiverModelSettingsRules.Read<RouteModelSettingsRules.StoredReceipt>(route!.ReceiptJson);
                var nextApplied = routeReceipt.State == "applied"
                    ? routeReceipt
                    : RouteModelSettingsRules.ActiveApplied(existingStored, command.ReceiverInstanceId, currentGeneration, catalog);
                var receiptJson = ReceiverModelSettingsRules.Json(new RouteModelSettingsRules.StoredReceipt
                    { ReceiverInstanceId = command.ReceiverInstanceId, SessionGeneration = currentGeneration, Receipt = routeReceipt, Applied = nextApplied });
                if (route.ReceiptJson == receiptJson) continue;
                route.Acknowledge(receiptJson);
                // The desktop refetches the authorized route view. Observer events carry no selection details.
                if (routeReceipt.RouteRevision > 0 || routeReceipt.ConnectorRevision is not null)
                    changes.EmitFor(project.Id, "receiver.model_override_updated", member.AgentId, null,
                        new { membership_id = member.MembershipId, branch_id = canonicalBranch });
            }
        }
        var cursor = await changes.FlushEventsAsync(cancellationToken);
        await session.SaveChangesAsync(cancellationToken);
        var result = ReadView(session, connectorId, row, now, supportsBranches, supportsServiceTiers);
        await session.CommitAsync(cancellationToken);
        if (submittedCatalog is not null && command.CatalogRefresh?.Success != false)
            modelCatalogRefresh.Published(row, now);
        if (command.CatalogRefresh is { } refresh)
            modelCatalogRefresh.Complete(connectorId, command.ReceiverInstanceId, refresh);
        foreach (var projectId in changes.Events.Select(change => change.ProjectId).Distinct())
            notifier.Notify(projectId, cursor);
        return result;
    }

    private ReceiverLease RequireLease(IDataSession session, Guid instanceId, DateTimeOffset now)
    {
        var connectorId = ReceiverModelSettingsRules.RequireReceiver(session, accessor.Current, now);
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        return lease?.IsHeldBy(instanceId, now) == true ? lease
            : throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Model settings require the current live receiver lease.");
    }

    private static ReceiverModelSettingsView ReadView(IDataSession session, Guid connectorId, ReceiverModelSettings row,
        DateTimeOffset now, bool supportsBranches, bool supportsServiceTiers)
    {
        var view = ReceiverModelSettingsRules.View(session, connectorId, row, now);
        return supportsBranches ? view with { RouteOverrides = RouteModelSettingsRules.Overrides(session, connectorId, supportsServiceTiers) } : view;
    }

    private static ReceiverModelCatalog? ReadCatalog(ReceiverModelSettings? row) =>
        ReceiverModelSettingsRules.Read<ReceiverModelCatalog>(row?.CatalogJson);

    private static ReceiverModelCatalog ResolveCatalog(ReceiverModelCatalog? submitted, ReceiverNativeModelDefault? nativeDefault,
        ReceiverModelCatalog? saved)
    {
        var catalog = submitted ?? ((saved ?? EmptyCatalog) with { NativeDefault = nativeDefault });
        return WithNativeDefault(catalog, saved?.NativeDefault);
    }

    private static ReceiverModelCatalog CreateEmptyCatalog()
    {
        var catalog = new ReceiverModelCatalog { Models = [], Version = string.Empty };
        return catalog with { Version = ReceiverModelSettingsRules.CatalogHash(catalog) };
    }

    private static ReceiverModelCatalog WithNativeDefault(ReceiverModelCatalog catalog, ReceiverNativeModelDefault? previousDefault)
    {
        // Only positive native evidence replaces the cached default.
        var reportedDefault = catalog.NativeDefault;
        if (reportedDefault is { ReasoningEffort: null } && previousDefault is not null
            && reportedDefault.ModelId == previousDefault.ModelId && reportedDefault.Provider == previousDefault.Provider)
            reportedDefault = reportedDefault with { ReasoningEffort = previousDefault.ReasoningEffort };
        return catalog with { NativeDefault = reportedDefault ?? previousDefault };
    }
}
