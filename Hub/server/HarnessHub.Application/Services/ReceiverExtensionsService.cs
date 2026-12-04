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
        var unified = command.IncludeUnifiedExtensions == true;
        // Hub shared MCP/Skill distribution is retired: keep historical rows intact in storage,
        // stop auto-distributing them, and return empty arrays when legacy opt-in flags are set so
        // older Receivers never fail with EXTENSIONS_UNCONFIRMED.
        if (command.IncludeSharedMcp == true || unified)
            result = result with { SharedMcp = [] };
        if (unified)
            result = result with { SharedSkills = [] };
        await session.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<SharedSkillDetailView> GetSharedSkillBundleAsync(Guid skillId, int version, Guid receiverInstanceId, CancellationToken cancellationToken = default)
    {
        if (skillId == Guid.Empty) throw Fail.Validation("A valid skill_id is required.", "skill_id");
        if (version < 1) throw Fail.Validation("A positive version is required.", "version");
        if (receiverInstanceId == Guid.Empty) throw Fail.Validation("A receiver instance is required.", "receiver_instance_id");
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var now = clock.UtcNow;
        var connectorId = ReceiverModelSettingsRules.RequireReceiver(session, accessor.Current, now);
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease?.IsHeldBy(receiverInstanceId, now) != true)
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Skill bundle download requires the current live receiver lease.");
        throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
            "Hub shared Skill distribution is retired; install Skills locally on each Receiver.");
    }
}
