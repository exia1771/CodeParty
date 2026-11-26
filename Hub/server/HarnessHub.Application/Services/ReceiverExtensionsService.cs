using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed class ReceiverExtensionsService(IDataSessionFactory sessions, IPrincipalAccessor accessor, IClock clock) : IReceiverExtensionsService
{
    public async Task<ReceiverExtensionsView> SyncAsync(ReceiverExtensionsSync command, CancellationToken cancellationToken = default)
    {
        if (command is null || command.ReceiverInstanceId == Guid.Empty) throw Fail.Validation("A receiver instance is required.", "receiver_instance_id");
        var catalog = ReceiverExtensionsRules.ValidateCatalog(command.Catalog);
        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var now = clock.UtcNow;
        var connectorId = ReceiverModelSettingsRules.RequireReceiver(session, accessor.Current, now);
        var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease?.IsHeldBy(command.ReceiverInstanceId, now) != true)
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Extension synchronization requires the current live receiver lease.");
        SharedMcpRules.ValidateAdvertised(session, connectorId, catalog);
        var row = session.Query<ReceiverExtensionCatalogState>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (row is null) { row = ReceiverExtensionCatalogState.Create(connectorId); session.Add(row); }
        row.Observe(lease.InstallationId, command.ReceiverInstanceId, accessor.Current.TokenId!.Value,
            catalog.Version, ReceiverModelSettingsRules.Json(catalog), command.SkillRequestsSupported, now);
        await session.SaveChangesAsync(cancellationToken);
        var result = ReceiverExtensionsRules.View(session, connectorId, row, now);
        if (command.IncludeSharedMcp == true)
            result = result with { SharedMcp = SharedMcpRules.Catalog(session, SharedMcpRules.ConnectorTeam(session, connectorId)) };
        await session.CommitAsync(cancellationToken);
        return result;
    }
}
