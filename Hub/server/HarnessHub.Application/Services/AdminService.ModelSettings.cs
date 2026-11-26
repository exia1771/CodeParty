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
        return ReceiverModelSettingsRules.View(session, connectorId, row, clock.UtcNow);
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
                ReceiverModelSettingsRules.ValidateSelection(catalog, command.Provider, command.ModelId, command.ReasoningEffort);
                if (row.Revision == long.MaxValue) throw new BusinessException(BusinessErrorCodes.VersionConflict, "The settings revision cannot be advanced.");
                var desired = new ReceiverModelSelection { Revision = row.Revision + 1, Provider = command.Provider, ModelId = command.ModelId, ReasoningEffort = command.ReasoningEffort };
                row.Request(desired.Revision, ReceiverModelSettingsRules.Json(desired), context.Now);
                return Task.FromResult(ReceiverModelSettingsRules.View(context.Session, connectorId, row, context.Now));
            }, cancellationToken: cancellationToken,
            authorize: context =>
            {
                context.RequireAdmin();
                _ = ReceiverModelSettingsRules.RequireActiveConnector(context.Session, connectorId);
                return Task.CompletedTask;
            });
}
