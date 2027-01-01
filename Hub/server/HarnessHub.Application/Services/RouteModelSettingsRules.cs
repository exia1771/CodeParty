using System.Text.Json.Serialization;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Conversation-route model overrides (docs/contracts/receiver-route-model-settings.md).</summary>
internal static class RouteModelSettingsRules
{
    public const int MaxRouteReceipts = 200;

    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
        { "pending", "deferred", "applying", "applied", "failed" };
    private static readonly HashSet<string> Errors = new(StringComparer.Ordinal)
        { "unsupported", "native_rejected", "unconfirmed", "catalog_changed", "unavailable" };

    internal sealed record StoredOverride
    {
        [JsonPropertyName("provider")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Provider { get; init; }
        [JsonPropertyName("model_id")] public required string ModelId { get; init; }
        [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; init; }
        [JsonPropertyName("service_tier")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ServiceTier { get; init; }
    }

    internal sealed record StoredReceipt
    {
        [JsonPropertyName("receiver_instance_id")] public required Guid ReceiverInstanceId { get; init; }
        [JsonPropertyName("session_generation")] public long? SessionGeneration { get; init; }
        [JsonPropertyName("receipt")] public RouteModelReceipt? Receipt { get; init; }
        [JsonPropertyName("applied")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public RouteModelReceipt? Applied { get; init; }
    }

    public static RouteModelReceipt? ActiveApplied(StoredReceipt? stored, Guid receiverInstanceId, long? generation, ReceiverModelCatalog? catalog)
    {
        if (stored is null || generation is null || stored.ReceiverInstanceId != receiverInstanceId || stored.SessionGeneration != generation)
            return null;
        var applied = stored.Applied ?? (stored.Receipt?.State == "applied" ? stored.Receipt : null);
        if (applied is null || applied.State != "applied") return null;
        if (applied.ServiceTier is { } tier &&
            !ReceiverModelSettingsRules.SupportsServiceTier(catalog, applied.Provider, applied.ModelId ?? string.Empty, tier))
            return null;
        return applied;
    }

    public static bool MatchesSelection(RouteModelReceipt applied, RouteModelEffectiveSelection effective) =>
        applied.Provider == effective.Provider
        && applied.ModelId == effective.ModelId
        && applied.ReasoningEffort == effective.ReasoningEffort
        && applied.ServiceTier == effective.ServiceTier;

    public static StoredOverride? Override(BranchRouteModelSetting? setting) => ReceiverModelSettingsRules.Read<StoredOverride>(setting?.OverrideJson);

    /// <summary>§3.1 for one receipt of the syncing instance; false means "ignore" (unknown route, old revision).</summary>
    public static bool Accept(IDataSession session, Guid connectorId, ReceiverModelSettings row, ReceiverModelCatalog catalog,
        bool supportsServiceTiers, RouteModelReceipt receipt, string field, out BranchRouteModelSetting? route)
    {
        route = null;
        var member = session.Query<ProjectMember>()
            .SingleOrDefault(item => item.ProjectId == receipt.ProjectId && item.MembershipId == receipt.MembershipId);
        if (member is null || member.ParticipationConnectorId != connectorId) return false;
        var project = session.Query<Project>().SingleOrDefault(item => item.Id == receipt.ProjectId);
        if (project is null) return false;
        var branchId = receipt.BranchId ?? member.ScopeBranchId ?? project.ActiveBranchId;
        if (!session.Query<ConversationBranch>().Any(item => item.ProjectId == receipt.ProjectId && item.BranchId == branchId && item.DeletedAt == null)) return false;
        var generation = SessionGeneration(session, member, project, branchId);
        if (generation is null || receipt.SessionGeneration is { } claimed && claimed != generation) return false;
        route = session.Query<BranchRouteModelSetting>().SingleOrDefault(item =>
            item.ProjectId == receipt.ProjectId && item.MembershipId == receipt.MembershipId && item.BranchId == branchId);
        route?.Rebind(connectorId);
        var revision = route?.Revision ?? 0;
        if (receipt.RouteRevision < revision) return false;
        if (receipt.RouteRevision > revision)
            throw Fail.Validation("A route receipt cannot be ahead of the route revision.", field);
        if (receipt.State is null || !States.Contains(receipt.State) ||
            (receipt.State == "failed" ? !Errors.Contains(receipt.ErrorCode ?? "") : receipt.ErrorCode is not null))
            throw Fail.Validation("The route receipt state or error code is invalid.", field);
        var current = Override(route);
        if (current is not null)
        {
            if (current.ServiceTier is not null && !supportsServiceTiers) return false;
            if (receipt.ConnectorRevision is not null || receipt.ModelId != current.ModelId || receipt.ReasoningEffort != current.ReasoningEffort
                || receipt.Provider != current.Provider || receipt.ServiceTier != current.ServiceTier)
                throw Fail.Validation("An overridden route must confirm exactly its override.", field);
            if (receipt.State == "applied" && current.ServiceTier is { } tier &&
                !ReceiverModelSettingsRules.SupportsServiceTier(catalog, current.Provider, current.ModelId, tier))
                throw Fail.Validation("An applied receipt requires an available service tier.", field);
            if (route is null) { route = BranchRouteModelSetting.Create(receipt.ProjectId, receipt.MembershipId, branchId, connectorId); session.Add(route); }
            return true;
        }
        var desired = ReceiverModelSettingsRules.Read<ReceiverModelSelection>(row.DesiredJson);
        if (desired is not null)
        {
            if (receipt.ConnectorRevision is null || receipt.ConnectorRevision > desired.Revision)
                throw Fail.Validation("An inheriting route must confirm the current friend-level revision.", field);
            if (receipt.ConnectorRevision < desired.Revision) return false;
            if (receipt.ModelId != desired.ModelId || receipt.ReasoningEffort != desired.ReasoningEffort
                || receipt.Provider != desired.Provider || receipt.ServiceTier is not null)
                throw Fail.Validation("An inheriting route must confirm the friend-level selection.", field);
            if (route is null) { route = BranchRouteModelSetting.Create(receipt.ProjectId, receipt.MembershipId, branchId, connectorId); session.Add(route); }
            return true;
        }
        if (receipt.ConnectorRevision is not null || receipt.ModelId is not null || receipt.ReasoningEffort is not null ||
            receipt.Provider is not null || receipt.ServiceTier is not null)
            throw Fail.Validation("Without any selection the route runs the native default.", field);
        if (route is null) { route = BranchRouteModelSetting.Create(receipt.ProjectId, receipt.MembershipId, branchId, connectorId); session.Add(route); }
        return true;
    }

    /// <summary>§3: every route of this connector (as the selected one) with a revision; null model means inherit.</summary>
    public static IReadOnlyList<RouteModelOverrideView> Overrides(IDataSession session, Guid connectorId, bool supportsServiceTiers)
    {
        var routes = (from setting in session.QueryNoTracking<BranchRouteModelSetting>()
                      join member in session.QueryNoTracking<ProjectMember>() on new { setting.ProjectId, setting.MembershipId } equals new { member.ProjectId, member.MembershipId }
                      join branch in session.QueryNoTracking<ConversationBranch>() on setting.BranchId equals branch.BranchId
                      join agent in session.QueryNoTracking<Agent>() on member.AgentId equals agent.Id
                      where member.ParticipationConnectorId == connectorId && setting.ConnectorId == connectorId && setting.Revision > 0
                          && (member.ScopeBranchId == null || member.ScopeBranchId == setting.BranchId ||
                              member.ScopeBranchId == branch.SideQuestionSourceBranchId && member.AgentId == branch.SideQuestionRecipientAgentId)
                          && branch.DeletedAt == null && !agent.Archived
                      select setting).ToList();
        return routes.OrderBy(setting => setting.ProjectId).ThenBy(setting => setting.MembershipId).ThenBy(setting => setting.BranchId)
            .Select(setting => (Setting: setting, Override: Override(setting)))
            .Where(item => supportsServiceTiers || item.Override?.ServiceTier is null)
            .Select(item => new RouteModelOverrideView
            {
                ProjectId = item.Setting.ProjectId, MembershipId = item.Setting.MembershipId, BranchId = item.Setting.BranchId,
                Revision = item.Setting.Revision, Provider = item.Override?.Provider, ModelId = item.Override?.ModelId,
                ReasoningEffort = item.Override?.ReasoningEffort, ServiceTier = item.Override?.ServiceTier
            }).ToArray();
    }

    public static RouteModelSettingsView View(IDataSession session, ProjectMember member, Guid branchId, DateTimeOffset now,
        BranchRouteModelSetting? pending = null, bool includeReceiverBusy = true, ReceiverModelCatalogRefresh? catalogs = null)
    {
        var setting = pending ?? session.QueryNoTracking<BranchRouteModelSetting>().SingleOrDefault(item =>
            item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId && item.BranchId == branchId);
        if (setting?.ConnectorId != member.ParticipationConnectorId) setting = null;
        var revision = setting?.Revision ?? 0;
        var current = Override(setting);
        RouteModelOverrideView? overrideView = current is null ? null : new RouteModelOverrideView
        {
            ProjectId = member.ProjectId, MembershipId = member.MembershipId, BranchId = branchId, Revision = revision,
            Provider = current.Provider, ModelId = current.ModelId, ReasoningEffort = current.ReasoningEffort, ServiceTier = current.ServiceTier
        };
        if (member.ParticipationConnectorId is not { } connectorId)
        {
            return new RouteModelSettingsView
            {
                ProjectId = member.ProjectId, MembershipId = member.MembershipId, BranchId = branchId, AgentId = member.AgentId, ConnectorId = null,
                Supported = false, Online = false, RouteRevision = revision, Override = overrideView,
                Effective = Effective(current, null)
            };
        }
        var row = session.QueryNoTracking<ReceiverModelSettings>().SingleOrDefault(item => item.ConnectorId == connectorId);
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        var currentIdentity = row is not null && lease?.ReceiverInstanceId == row.ReceiverInstanceId && lease.InstallationId == row.InstallationId;
        var catalog = ReceiverModelSettingsRules.Read<ReceiverModelCatalog>(row?.CatalogJson);
        var desired = ReceiverModelSettingsRules.Read<ReceiverModelSelection>(row?.DesiredJson);
        var stored = ReceiverModelSettingsRules.Read<StoredReceipt>(setting?.ReceiptJson);
        var project = session.QueryNoTracking<Project>().Single(item => item.Id == member.ProjectId);
        var generation = SessionGeneration(session, member, project, branchId);
        var route = BranchSessions.Find(session, member, project, branchId);
        var state = route is null ? null : BranchSessionProjections.Read(session, project, member, route, now);
        // Only a receipt of the current instance for the current intent is shown; anything else reads as pending.
        var receipt = currentIdentity && generation is { } activeGeneration
            ? CurrentReceipt(stored, current, desired, revision, row!.ReceiverInstanceId, activeGeneration) : null;
        if (receipt?.State == "applied" && current?.ServiceTier is { } tier &&
            !ReceiverModelSettingsRules.SupportsServiceTier(catalog, current.Provider, current.ModelId, tier))
            receipt = null;
        var appliedReceipt = currentIdentity
            ? ActiveApplied(stored, row!.ReceiverInstanceId, generation, catalog) : null;
        var online = ReceiverModelSettingsRules.IsOnline(session, row, now);
        return new RouteModelSettingsView
        {
            ProjectId = member.ProjectId,
            MembershipId = member.MembershipId,
            BranchId = branchId,
            AgentId = member.AgentId,
            ConnectorId = connectorId,
            Supported = currentIdentity && row!.SupportsRouteOverrides,
            Online = online,
            CatalogFresh = online && catalogs?.IsFresh(row, now) == true,
            SessionActive = generation is not null && (receipt?.State is "applied" or "applying" or "deferred" ||
                appliedReceipt is not null ||
                state?.Session == ReceiverSessionStates.Ready),
            ReceiverBusy = includeReceiverBusy
                ? currentIdentity && BranchSessionProjections.HasModelSwitchWork(session, connectorId, lease, desired, now) : null,
            Catalog = catalog,
            ConnectorDesired = desired,
            RouteRevision = revision,
            Override = overrideView,
            Effective = Effective(current, desired),
            Receipt = receipt,
            AppliedReceipt = appliedReceipt
        };
    }

    public static bool HasFailedReceipt(IDataSession session, ProjectMember member, Guid branchId, Guid receiverInstanceId,
        long generation, ReceiverModelSelection? desired)
    {
        var setting = session.QueryNoTracking<BranchRouteModelSetting>().SingleOrDefault(item => item.ProjectId == member.ProjectId &&
            item.MembershipId == member.MembershipId && item.BranchId == branchId && item.ConnectorId == member.ParticipationConnectorId);
        if (setting is null) return false;
        var stored = ReceiverModelSettingsRules.Read<StoredReceipt>(setting.ReceiptJson);
        return CurrentReceipt(stored, Override(setting), desired, setting.Revision, receiverInstanceId, generation)?.State == "failed";
    }

    private static RouteModelReceipt? CurrentReceipt(StoredReceipt? stored, StoredOverride? current, ReceiverModelSelection? desired,
        long revision, Guid receiverInstanceId, long generation) =>
        stored?.Receipt is { } receipt && stored.ReceiverInstanceId == receiverInstanceId && stored.SessionGeneration == generation &&
        receipt.RouteRevision == revision && (current is not null || receipt.ConnectorRevision == desired?.Revision) &&
        receipt.ServiceTier == current?.ServiceTier ? receipt : null;

    public static long? SessionGeneration(IDataSession session, ProjectMember member, Project project, Guid branchId)
    {
        if (BranchSessions.BaseBranch(member, project) == branchId)
            return BranchSessions.IsOpen(member) ? member.SessionGeneration : null;
        if (!BranchScope.Includes(session, member, branchId, project)) return null;
        return session.QueryNoTracking<BranchSession>().Where(item => item.ProjectId == project.Id &&
            item.MembershipId == member.MembershipId && item.BranchId == branchId && item.SessionClosedAt == null)
            .Select(item => (long?)item.SessionGeneration).SingleOrDefault();
    }

    internal static RouteModelEffectiveSelection Effective(StoredOverride? current, ReceiverModelSelection? desired) =>
        current is not null
            ? new RouteModelEffectiveSelection { Source = RouteModelSources.Override, Provider = current.Provider, ModelId = current.ModelId,
                ReasoningEffort = current.ReasoningEffort, ServiceTier = current.ServiceTier }
            : desired is not null
                ? new RouteModelEffectiveSelection { Source = RouteModelSources.Connector, Provider = desired.Provider, ModelId = desired.ModelId, ReasoningEffort = desired.ReasoningEffort }
                : new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault };

    public static BusinessException Busy() =>
        new(BusinessErrorCodes.ResourceBusy, "The receiver must provide a current catalog while connected.");
}
