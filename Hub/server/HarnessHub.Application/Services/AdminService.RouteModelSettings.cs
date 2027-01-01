using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Desktop-only conversation model picker (docs/contracts/receiver-route-model-settings.md §4).</summary>
public sealed partial class AdminService
{
    public async Task<RouteModelSettingsView> GetNewBranchModelSettingsAsync(Guid projectId, Guid membershipId,
        bool refreshCatalog = false, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        var preview = await ReadPreviewAsync();
        if (!refreshCatalog) return preview;
        if (preview.ConnectorId is not { } connectorId)
            throw CatalogRefreshFailure("offline", "This friend has no selected receiver.");
        await RefreshReceiverModelCatalogAsync(connectorId, cancellationToken);
        var refreshed = await ReadPreviewAsync();
        if (refreshed.ConnectorId != connectorId)
            throw new BusinessException(BusinessErrorCodes.ParticipationConflict, "The selected receiver changed during refresh.");
        return refreshed;

        async Task<RouteModelSettingsView> ReadPreviewAsync()
        {
            await using var session = await sessions.BeginReadAsync(cancellationToken);
            LoadLiveProject(session, projectId);
            var project = session.Query<Project>().Single(item => item.Id == projectId);
            var member = LoadRoute(session, projectId, membershipId);
            if (member.ScopeBranchId is not null || project.DirectAgentId is { } direct && member.AgentId != direct)
                throw Fail.NotFound("Membership");
            var now = clock.UtcNow;
            var connector = ConversationReceivers.NewBranchConnector(session, project, member, now);
            var row = connector is { } id
                ? session.QueryNoTracking<ReceiverModelSettings>().SingleOrDefault(item => item.ConnectorId == id) : null;
            var lease = row is null ? null : session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == row.ConnectorId);
            var desired = ReceiverModelSettingsRules.Read<ReceiverModelSelection>(row?.DesiredJson);
            var online = ReceiverModelSettingsRules.IsOnline(session, row, now);
            return new RouteModelSettingsView
            {
                ProjectId = projectId, MembershipId = membershipId, AgentId = member.AgentId, ConnectorId = connector,
                Supported = row is { SupportsRouteOverrides: true } && lease?.ReceiverInstanceId == row.ReceiverInstanceId
                    && lease.InstallationId == row.InstallationId,
                Online = online, CatalogFresh = online && modelCatalogRefresh.IsFresh(row, now),
                Catalog = ReceiverModelSettingsRules.Read<ReceiverModelCatalog>(row?.CatalogJson),
                ConnectorDesired = desired, Effective = RouteModelSettingsRules.Effective(null, desired),
                RouteRevision = 0, SessionActive = false
            };
        }
    }

    public async Task<RouteModelSettingsView> GetRouteModelSettingsAsync(Guid projectId, Guid membershipId,
        Guid? branchId = null, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        LoadLiveProject(session, projectId);
        var project = session.Query<Project>().Single(item => item.Id == projectId);
        var member = LoadRoute(session, projectId, membershipId);
        var branch = RequireModelBranch(session, project, member, branchId);
        return RouteModelSettingsRules.View(session, member, branch.BranchId, clock.UtcNow, catalogs: modelCatalogRefresh);
    }

    public async Task<RouteModelSettingsView> RefreshRouteModelCatalogAsync(Guid projectId, Guid membershipId,
        Guid? branchId = null, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        Guid connectorId, instanceId;
        await using (var session = await sessions.BeginReadAsync(cancellationToken))
        {
            LoadLiveProject(session, projectId);
            var project = session.Query<Project>().Single(item => item.Id == projectId);
            var member = LoadRoute(session, projectId, membershipId);
            branchId = RequireModelBranch(session, project, member, branchId).BranchId;
            if (member.ParticipationConnectorId is not { } selected)
                throw CatalogRefreshFailure("offline", "This friend has no selected receiver.");
            connectorId = selected;
            instanceId = RequireCatalogReceiver(session, selected);
        }

        await RefreshCatalogAsync(connectorId, instanceId, cancellationToken);
        var view = await GetRouteModelSettingsAsync(projectId, membershipId, branchId, cancellationToken);
        if (view.ConnectorId != connectorId)
            throw new BusinessException(BusinessErrorCodes.ParticipationConflict, "The selected receiver changed during refresh.");
        return view;
    }

    private static BusinessException CatalogRefreshFailure(string state, string message) =>
        new(BusinessErrorCodes.ResourceBusy, message, new Dictionary<string, object?> { ["catalog_refresh"] = state });

    public Task<CommandResult<RouteModelSettingsView>> RequestRouteModelOverrideAsync(Guid projectId,
        RequestRouteModelOverrideCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.receivers.route_model_override", projectId, options, command, context =>
        {
            context.RequireAdmin();
            var member = LoadRoute(context.Session, projectId, command.MembershipId);
            LoadLiveProject(context.Session, projectId);
            var project = context.Session.Query<Project>().Single(item => item.Id == projectId);
            var branch = RequireModelBranch(context.Session, project, member, command.BranchId);
            if (member.ParticipationConnectorId is not { } connectorId || connectorId != command.ExpectedConnectorId)
                throw new BusinessException(BusinessErrorCodes.ParticipationConflict,
                    "The conversation's selected receiver has changed; refresh before choosing a model.");

            var setting = context.Session.Query<BranchRouteModelSetting>().SingleOrDefault(item =>
                item.ProjectId == projectId && item.MembershipId == member.MembershipId && item.BranchId == branch.BranchId);
            setting?.Rebind(connectorId);
            var revision = setting?.Revision ?? 0;
            var row = context.Session.Query<ReceiverModelSettings>().SingleOrDefault(item => item.ConnectorId == connectorId);
            var lease = context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
            var online = row is not null && ReceiverModelSettingsRules.IsOnline(context.Session, row, context.Now);
            var currentIdentity = row is not null && lease?.ReceiverInstanceId == row.ReceiverInstanceId && lease.InstallationId == row.InstallationId;
            var catalog = ReceiverModelSettingsRules.Read<ReceiverModelCatalog>(row?.CatalogJson);
            var desired = ReceiverModelSettingsRules.Read<ReceiverModelSelection>(row?.DesiredJson);
            RouteModelSettingsRules.StoredOverride? nextOverride = null;
            string? overrideJson = null;
            if (command.ModelId is null)
            {
                // Clearing only needs the route; the receiver inherits on its next sync even when offline.
                if (command.ReasoningEffort is not null || command.Provider is not null)
                    throw Fail.Validation("provider and reasoning_effort require model_id; send all null to follow the friend setting.", "reasoning_effort");
                if (command.ServiceTier is not null)
                    throw Fail.Validation("service_tier requires model_id.", "service_tier");
                if (command.ExpectedRouteRevision != revision)
                    throw new BusinessException(BusinessErrorCodes.VersionConflict, "The conversation model setting changed; refresh before choosing.");
            }
            else
            {
                nextOverride = ValidateModelOverride(command, row, catalog, online, revision);
                overrideJson = ReceiverModelSettingsRules.Json(nextOverride);
            }

            var stored = ReceiverModelSettingsRules.Read<RouteModelSettingsRules.StoredReceipt>(setting?.ReceiptJson);
            var generation = RouteModelSettingsRules.SessionGeneration(context.Session, member, project, branch.BranchId);
            var applied = currentIdentity
                ? RouteModelSettingsRules.ActiveApplied(stored, row!.ReceiverInstanceId, generation, catalog) : null;
            var isApplying = currentIdentity && stored?.Receipt is { State: "applying" } applyingReceipt
                && applyingReceipt.RouteRevision == revision
                && stored.ReceiverInstanceId == row!.ReceiverInstanceId && stored.SessionGeneration == generation;
            var effective = RouteModelSettingsRules.Effective(nextOverride, desired);
            string? nextReceiptJson = null;
            if (applied is not null && currentIdentity)
            {
                var receiverInstanceId = row!.ReceiverInstanceId;
                if (!isApplying && online && RouteModelSettingsRules.MatchesSelection(applied, effective))
                {
                    var restored = new RouteModelReceipt
                    {
                        ProjectId = projectId,
                        MembershipId = member.MembershipId,
                        BranchId = branch.BranchId,
                        SessionGeneration = generation,
                        RouteRevision = checked(revision + 1),
                        ConnectorRevision = nextOverride is null ? desired?.Revision : null,
                        State = "applied",
                        Provider = effective.Provider,
                        ModelId = effective.ModelId,
                        ReasoningEffort = effective.ReasoningEffort,
                        ServiceTier = effective.ServiceTier
                    };
                    nextReceiptJson = ReceiverModelSettingsRules.Json(new RouteModelSettingsRules.StoredReceipt
                    {
                        ReceiverInstanceId = receiverInstanceId,
                        SessionGeneration = generation,
                        Receipt = restored,
                        Applied = restored
                    });
                }
                else
                {
                    nextReceiptJson = ReceiverModelSettingsRules.Json(new RouteModelSettingsRules.StoredReceipt
                    {
                        ReceiverInstanceId = receiverInstanceId,
                        SessionGeneration = generation,
                        Receipt = null,
                        Applied = applied
                    });
                }
            }

            if (setting is null)
            {
                setting = BranchRouteModelSetting.Create(projectId, member.MembershipId, branch.BranchId, connectorId);
                context.Session.Add(setting);
            }
            setting.Request(overrideJson, nextReceiptJson);
            context.Emit("receiver.model_override_requested", member.AgentId, null,
                new { membership_id = member.MembershipId, branch_id = branch.BranchId, revision = setting.Revision });
            return Task.FromResult(RouteModelSettingsRules.View(context.Session, member, branch.BranchId, context.Now, setting));
        }, cancellationToken: cancellationToken);

    private static RouteModelSettingsRules.StoredOverride ValidateModelOverride(RequestRouteModelOverrideCommand command,
        ReceiverModelSettings? row, ReceiverModelCatalog? catalog, bool online, long revision)
    {
        if (row is null || !online || catalog is null) throw RouteModelSettingsRules.Busy();
        if (!row.SupportsRouteOverrides)
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                "The friend's receiver does not support conversation-only model settings.");
        if (command.ExpectedCatalogVersion != row.CatalogVersion || command.ExpectedRouteRevision != revision)
            throw new BusinessException(BusinessErrorCodes.VersionConflict, "The model catalog or conversation setting changed; refresh before choosing.");
        if (command.ModelId is not { } modelId)
            throw Fail.Validation("Choose a model for the new conversation.", "model_id");
        ReceiverModelSettingsRules.ValidateSelection(catalog, command.Provider, modelId, command.ReasoningEffort);
        if (command.ServiceTier is { } tier && !ReceiverModelSettingsRules.SupportsServiceTier(catalog, command.Provider, modelId, tier))
            throw Fail.Validation("The service tier is unavailable for the selected model.", "service_tier");
        return new RouteModelSettingsRules.StoredOverride
            { Provider = command.Provider, ModelId = modelId, ReasoningEffort = command.ReasoningEffort, ServiceTier = command.ServiceTier };
    }

    // PrepareDelivery may rebind automatic receivers. Check the tracked member after routing and
    // store the override in the first message transaction, before any receiver can see the delivery.
    internal static void ApplyNewBranchModels(CommandContext context, Project project, Guid branchId,
        IReadOnlyList<RequestRouteModelOverrideCommand> choices)
    {
        context.RequireAdmin();
        var seen = new HashSet<Guid>();
        foreach (var choice in choices)
        {
            if (choice is null || choice.BranchId is not null || !seen.Add(choice.MembershipId))
                throw Fail.Validation("Specify one model per member without a branch ID.", "new_branch_models");
            var member = LoadRoute(context.Session, project.Id, choice.MembershipId);
            if (member.ScopeBranchId is not null || project.DirectAgentId is { } direct && member.AgentId != direct)
                throw Fail.NotFound("Membership");
            if (member.ParticipationConnectorId is not { } connector || connector != choice.ExpectedConnectorId)
                throw new BusinessException(BusinessErrorCodes.ParticipationConflict, "The selected receiver changed. Refresh the model picker.");
            var row = context.Session.QueryNoTracking<ReceiverModelSettings>().SingleOrDefault(item => item.ConnectorId == connector);
            var catalog = ReceiverModelSettingsRules.Read<ReceiverModelCatalog>(row?.CatalogJson);
            var selection = ValidateModelOverride(choice, row, catalog, ReceiverModelSettingsRules.IsOnline(context.Session, row, context.Now), 0);
            var setting = BranchRouteModelSetting.Create(project.Id, member.MembershipId, branchId, connector);
            setting.Request(ReceiverModelSettingsRules.Json(selection));
            context.Session.Add(setting);
            context.Emit("receiver.model_override_requested", member.AgentId, null,
                new { membership_id = member.MembershipId, branch_id = branchId, revision = setting.Revision });
        }
    }

    private static ProjectMember LoadRoute(IDataSession session, Guid projectId, Guid membershipId)
    {
        var member = session.Query<ProjectMember>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == membershipId)
            ?? throw Fail.NotFound("Membership");
        if (session.Query<Agent>().Any(agent => agent.Id == member.AgentId && agent.Archived)) throw Fail.NotFound("Membership");
        return member;
    }

    private static ConversationBranch RequireModelBranch(IDataSession session, Project project, ProjectMember member, Guid? branchId)
    {
        var target = branchId ?? member.ScopeBranchId ?? project.ActiveBranchId;
        if (!BranchScope.Includes(session, member, target, project)) throw Fail.NotFound("Membership");
        return session.Query<ConversationBranch>().SingleOrDefault(item => item.ProjectId == project.Id && item.BranchId == target && item.DeletedAt == null)
            ?? throw Fail.NotFound("Branch");
    }
}
