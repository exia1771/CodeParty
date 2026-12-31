using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<ReceiverModelSettingsView> GetReceiverModelSettingsAsync(Guid connectorId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = ReceiverModelSettingsRules.RequireActiveConnector(session, connectorId);
        var row = session.QueryNoTracking<ReceiverModelSettings>().SingleOrDefault(item => item.ConnectorId == connectorId);
        var now = clock.UtcNow;
        var view = ReceiverModelSettingsRules.View(session, connectorId, row, now, desktop: true);
        return view with { CatalogFresh = view.Online && modelCatalogRefresh.IsFresh(row, now) };
    }

    public async Task<ReceiverModelSettingsView> RefreshReceiverModelCatalogAsync(Guid connectorId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        Guid instanceId;
        await using (var session = await sessions.BeginReadAsync(cancellationToken))
            instanceId = RequireCatalogReceiver(session, connectorId);

        // Release the read session while the receiver publishes the refreshed catalog.
        await RefreshCatalogAsync(connectorId, instanceId, cancellationToken);
        return await GetReceiverModelSettingsAsync(connectorId, cancellationToken);
    }

    private Guid RequireCatalogReceiver(IDataSession session, Guid connectorId)
    {
        _ = ReceiverModelSettingsRules.RequireActiveConnector(session, connectorId);
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease is null || lease.LeaseExpiresAt <= clock.UtcNow)
            throw CatalogRefreshFailure("offline", "The selected receiver is offline.");
        return lease.ReceiverInstanceId;
    }

    private async Task RefreshCatalogAsync(Guid connectorId, Guid instanceId, CancellationToken cancellationToken)
    {
        var refreshed = await modelCatalogRefresh.RequestAsync(connectorId, instanceId, cancellationToken);
        if (refreshed is null)
            throw CatalogRefreshFailure("timeout", "The receiver did not acknowledge the catalog refresh.");
        if (!refreshed.Value)
            throw CatalogRefreshFailure("config_invalid", "The receiver could not read its saved model catalog.");
    }

    public Task<CommandResult<ReceiverModelSettingsView>> RequestReceiverModelSettingsAsync(Guid connectorId,
        RequestReceiverModelSettingsCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.receiver_model_settings.request", null, options, new { connector_id = connectorId, command },
            context =>
            {
                var row = context.Session.Query<ReceiverModelSettings>().SingleOrDefault(item => item.ConnectorId == connectorId);
                if (row is null || !ReceiverModelSettingsRules.IsOnline(context.Session, row, context.Now))
                    throw new BusinessException(BusinessErrorCodes.ResourceBusy, "The receiver must provide a current catalog while connected.");
                if (command.ExpectedRevision < 0 || command.ExpectedRevision != row.Revision || command.ExpectedCatalogVersion != row.CatalogVersion)
                    throw new BusinessException(BusinessErrorCodes.VersionConflict, "The model catalog or settings revision changed; refresh before selecting.");
                var catalog = ReceiverModelSettingsRules.Read<ReceiverModelCatalog>(row.CatalogJson)!;
                if (command.ModelId is { } modelId)
                {
                    ReceiverModelSettingsRules.ValidateSelection(catalog, command.Provider, modelId, command.ReasoningEffort);
                    if (row.Revision == long.MaxValue)
                        throw new BusinessException(BusinessErrorCodes.VersionConflict, "The settings revision cannot be advanced.");
                    var desired = new ReceiverModelSelection
                        { Revision = row.Revision + 1, Provider = command.Provider, ModelId = modelId, ReasoningEffort = command.ReasoningEffort };
                    row.Request(desired.Revision, ReceiverModelSettingsRules.Json(desired), context.Now);
                }
                else if (command.ExpectedNewConversationServiceTierRevision is null || command.Provider is not null || command.ReasoningEffort is not null)
                    throw Fail.Validation("Only a speed-only request can omit the model.", "model_id");

                if (command.ExpectedNewConversationServiceTierRevision is { } speedRevision)
                    NewConversationModelDefaults.SetSpeed(context.Session, row, catalog, speedRevision, command.NewConversationServiceTier, context.Now);
                else if (command.NewConversationServiceTier is not null)
                    throw Fail.Validation("A speed change requires its revision.", "expected_new_conversation_service_tier_revision");
                return Task.FromResult(ReceiverModelSettingsRules.View(context.Session, connectorId, row, context.Now, desktop: true));
            }, cancellationToken: cancellationToken,
            authorize: context =>
            {
                context.RequireAdmin();
                _ = ReceiverModelSettingsRules.RequireActiveConnector(context.Session, connectorId);
                return Task.CompletedTask;
            });
}
