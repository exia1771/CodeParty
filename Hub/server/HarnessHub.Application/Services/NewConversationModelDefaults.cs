using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>The connector's speed preference is sampled once, when a new conversation gets its first branch.</summary>
internal static class NewConversationModelDefaults
{
    internal static void SetSpeed(IDataSession session, ReceiverModelSettings settings, ReceiverModelCatalog catalog,
        long expectedRevision, string? tier, DateTimeOffset now)
    {
        if (!settings.SupportsServiceTiers)
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The receiver does not support branch speeds.");
        if (expectedRevision != settings.NewConversationServiceTierRevision || expectedRevision == long.MaxValue ||
            !IsDefaultConnector(session, settings.ConnectorId))
            throw new BusinessException(BusinessErrorCodes.VersionConflict, "The default receiver or its speed changed. Refresh before saving.");
        if (tier is not null && Selection(settings, catalog, tier) is null)
            throw Fail.Validation("The speed requires an available default model and reasoning effort.", "new_conversation_service_tier");

        settings.SetNewConversationServiceTier(tier, now);
    }

    internal static void Initialize(IDataSession session, Project project, ProjectMember member)
    {
        if (!project.HasActiveBranch || member.ParticipationConnectorId is not { } connectorId) return;
        // A new instance can hold the lease before it has published its own model capabilities.
        var settings = (from item in session.QueryNoTracking<ReceiverModelSettings>()
                        join lease in session.QueryNoTracking<ReceiverLease>() on item.ConnectorId equals lease.ConnectorId
                        where item.ConnectorId == connectorId && item.SupportsServiceTiers && item.NewConversationServiceTier != null
                            && item.ReceiverInstanceId == lease.ReceiverInstanceId && item.InstallationId == lease.InstallationId
                        select item).SingleOrDefault();
        if (settings?.NewConversationServiceTier is not { } tier || !IsDefaultConnector(session, connectorId)) return;

        // Catalog changes must not guess a replacement model or send an unsupported tier.
        var catalog = ReceiverModelSettingsRules.Read<ReceiverModelCatalog>(settings.CatalogJson)!;
        if (Selection(settings, catalog, tier) is not { } selection) return;
        var route = BranchRouteModelSetting.Create(project.Id, member.MembershipId, project.ActiveBranchId, connectorId);
        route.Request(ReceiverModelSettingsRules.Json(selection));
        session.Add(route);
    }

    private static bool IsDefaultConnector(IDataSession session, Guid connectorId)
    {
        var friend = (from connector in session.QueryNoTracking<Connector>()
                      join agent in session.QueryNoTracking<Agent>() on connector.AgentId equals agent.Id
                      where connector.Id == connectorId
                      select new { agent.Id, agent.DefaultConnectorId }).Single();
        if (friend.DefaultConnectorId is { } selected) return selected == connectorId;
        // Match the profile picker: pending pairings don't count as another usable receiver.
        var pending = session.QueryNoTracking<ReceiverEndpoint>().Where(item => item.InstallationId == null);
        return !session.QueryNoTracking<Connector>().Any(item => item.AgentId == friend.Id && item.Id != connectorId &&
            item.RevokedAt == null && !pending.Any(endpoint => endpoint.ConnectorId == item.Id));
    }

    private static RouteModelSettingsRules.StoredOverride? Selection(ReceiverModelSettings settings, ReceiverModelCatalog catalog, string tier)
    {
        var desired = ReceiverModelSettingsRules.Read<ReceiverModelSelection>(settings.DesiredJson);
        var native = desired is null ? catalog.NativeDefault : null;
        var modelId = desired?.ModelId ?? native?.ModelId;
        if (modelId is null) return null;
        var provider = desired?.Provider ?? native?.Provider;
        var effort = desired?.ReasoningEffort ?? native?.ReasoningEffort;
        var models = catalog.Models.Where(item => item.ModelId == modelId).ToArray();
        var model = models.SingleOrDefault(item => item.Provider == provider);
        if (native is not null)
        {
            // A native report can omit its provider. Only an unambiguous catalog identity is usable.
            if (model is null && models.Length == 1 && (provider is null || models[0].Provider is null)) model = models[0];
            if (model is null) return null;
            var efforts = model.ReasoningEfforts;
            if (efforts.Count == 0) effort = null;
            else if (!efforts.Contains(effort, StringComparer.Ordinal))
            {
                effort = IsDefault(effort) ? efforts.FirstOrDefault(IsDefault)
                    : efforts.FirstOrDefault(item => string.Equals(item, effort, StringComparison.OrdinalIgnoreCase));
            }
        }
        if (model is null || !ReceiverModelSettingsRules.Contains(catalog, model.Provider, modelId, effort) ||
            !ReceiverModelSettingsRules.SupportsServiceTier(catalog, model.Provider, modelId, tier)) return null;
        return new RouteModelSettingsRules.StoredOverride
            { Provider = model.Provider, ModelId = modelId, ReasoningEffort = effort, ServiceTier = tier };

        static bool IsDefault(string? effort) => string.IsNullOrEmpty(effort) ||
            effort.Equals("default", StringComparison.OrdinalIgnoreCase) ||
            effort.Equals("provider default", StringComparison.OrdinalIgnoreCase);
    }
}
