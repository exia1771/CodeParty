using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class ReceiverEndpointProfiles
{
    private static readonly TimeSpan LegacyPresence = TimeSpan.FromSeconds(90);

    internal static ReceiverEndpoint? Find(IDataSession session, Guid connectorId) =>
        session.QueryNoTracking<ReceiverEndpoint>().SingleOrDefault(item => item.ConnectorId == connectorId);

    internal static string? DefaultWorkspace(IDataSession session, Guid connectorId) => Find(session, connectorId)?.DefaultWorkspace;

    internal static string? DisplayName(IDataSession session, Connector connector) =>
        connector.DisplayName ?? Find(session, connector.Id)?.DisplayName ?? connector.HarnessName;

    internal static void RequireInstallation(IDataSession session, Guid connectorId, Guid installationId)
    {
        if (Find(session, connectorId)?.InstallationId is { } expected && expected != installationId)
            throw new BusinessException(BusinessErrorCodes.ParticipationConflict,
                "该接入 Token 已配对到另一安装实例。请在好友资料生成新的 Token。");
    }

    internal static bool IsReady(ReceiverEndpoint? endpoint, ReceiverLease? lease, DateTimeOffset now) =>
        endpoint is { InstallationId: { } installationId, ReceiverInstanceId: { } instanceId } &&
        lease is not null && lease.InstallationId == installationId && lease.IsHeldBy(instanceId, now);

    private static ReceiverLease? Lease(IDataSession session, Guid connectorId) =>
        session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);

    internal static bool CanInvite(IDataSession session, Connector connector, DateTimeOffset now)
    {
        var tokens = session.QueryNoTracking<AccessToken>().Where(item => item.ConnectorId == connector.Id && item.RevokedAt == null).ToArray();
        return IsAvailable(connector, Find(session, connector.Id), Lease(session, connector.Id), now,
            tokens.Any(token => token.IsUsable(now)));
    }

    private static bool IsAvailable(Connector connector, ReceiverEndpoint? endpoint, ReceiverLease? lease, DateTimeOffset now, bool hasToken) =>
        connector.IsActive && hasToken && (endpoint is null
            ? (lease is null ? connector.LastSeenAt > now - LegacyPresence : lease.LeaseExpiresAt > now)
            : IsReady(endpoint, lease, now));

    internal static ConnectorView Decorate(IDataSession session, Connector connector, ConnectorView view, DateTimeOffset now)
    {
        var endpoint = Find(session, connector.Id);
        var lease = Lease(session, connector.Id);
        return view with
        {
            DisplayName = connector.DisplayName ?? endpoint?.DisplayName,
            ReceiverPending = endpoint is { InstallationId: null },
            IsReceiverOnline = endpoint is null ? view.IsReceiverOnline : connector.IsActive && IsReady(endpoint, lease, now),
            CanInvite = IsAvailable(connector, endpoint, lease, now, view.ActiveTokenCount > 0),
            ReceiverDefaultWorkspace = endpoint?.DefaultWorkspace,
            ReceiverPathKind = endpoint?.PathKind,
            ReceiverBrowseRoots = endpoint?.BrowseRoots.ToArray() ?? Array.Empty<string>(),
            ReceiverDeviceFingerprint = endpoint?.DeviceFingerprint,
            ReceiverInstallationId = endpoint?.InstallationId
        };
    }
}
