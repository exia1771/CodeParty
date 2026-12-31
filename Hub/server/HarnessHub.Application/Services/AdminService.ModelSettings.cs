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
        return ReceiverModelSettingsRules.View(session, connectorId, row, clock.UtcNow, desktop: true);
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
