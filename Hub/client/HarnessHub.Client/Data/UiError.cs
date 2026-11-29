using HarnessHub.Contracts.Errors;
using HarnessHub.Remote;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>A failure translated for people: short wording plus whether trying again can help.</summary>
public sealed record UiError(string Message, string? Code, bool Retryable)
{
    public bool IsVersionConflict => Code == BusinessErrorCodes.VersionConflict;

    public static UiError From(Exception exception) => exception switch
    {
        DesktopTransportException transport => new UiError(
            Connection.ServerConnection.DescribeTransport(transport), transport.Code, transport.Retryable),
        HarnessHubBusinessException business => new UiError(Describe(business), business.Code, business.Retryable),
        AggregateException { InnerException: { } inner } => From(inner),
        Connection.ServerNotConnectedException => new UiError(
            Connection.ServerConnection.Describe(Connection.ServerConnectionState.NotConfigured, null), null, false),
        // A call that began on a connection generation retired by a switch: its view is being replaced.
        ObjectDisposedException => new UiError(Loc.T("Conn.0021"), null, true),
        _ => new UiError(Loc.T("Conn.0022"), null, true)
    };

    private static string Describe(HarnessHubBusinessException business) => business.Code switch
    {
        BusinessErrorCodes.ServiceUnreachable => Loc.T("Conn.0023"),
        BusinessErrorCodes.DesktopUnauthorized => Loc.T("Conn.0024"),
        BusinessErrorCodes.UnsupportedContractVersion => Loc.T("Conn.0025"),
        BusinessErrorCodes.VersionConflict => Loc.T("Conn.0026"),
        BusinessErrorCodes.IdempotencyConflict => Loc.T("Conn.0027"),
        BusinessErrorCodes.StorageBusy => Loc.T("Conn.0028"),
        BusinessErrorCodes.ResourceBusy => Loc.T("Conn.0029"),
        BusinessErrorCodes.UnsupportedCapability => Loc.T("Conn.0030"),
        BusinessErrorCodes.ParticipationStale => Loc.T("Conn.0031"),
        BusinessErrorCodes.ValidationError when TargetField(business) is { } field => field switch
        {
            "reviewer_agent_id" => Loc.T("Conn.0032"),
            _ => Loc.T("Conn.0033")
        },
        BusinessErrorCodes.ValidationError or BusinessErrorCodes.PayloadTooLarge => Loc.F("Conn.0034", business.Message),
        BusinessErrorCodes.NotFound or BusinessErrorCodes.ParentNotFound => Loc.T("Conn.0035"),
        BusinessErrorCodes.Forbidden => Loc.T("Conn.0036"),
        BusinessErrorCodes.TokenRevoked => Loc.T("Conn.0105"),
        BusinessErrorCodes.InvalidTransition => Loc.T("Conn.0037"),
        // 2026-11-08: the service refuses a folder change once the conversation has any record (code agreed with the server side).
        BusinessErrorCodes.DecisionNotConfigured => Loc.T("Conn.0038"),
        BusinessErrorCodes.DecisionUnsupportedCapability => Loc.T("Conn.0039"),
        BusinessErrorCodes.DecisionInvalidRequest => Loc.F("Conn.0040", business.Message),
        BusinessErrorCodes.DecisionContentBlocked => Loc.T("Conn.0041"),
        BusinessErrorCodes.DecisionProviderAuthFailed => Loc.T("Conn.0042"),
        BusinessErrorCodes.DecisionProviderConfigError => Loc.T("Conn.0043"),
        BusinessErrorCodes.DecisionRateLimited => Loc.T("Conn.0044"),
        BusinessErrorCodes.DecisionProviderUnavailable => Loc.T("Conn.0045"),
        BusinessErrorCodes.DecisionProviderTimeout => Loc.T("Conn.0046"),
        BusinessErrorCodes.DecisionProxyError => Loc.T("Conn.0047"),
        BusinessErrorCodes.DecisionProviderProtocolError => Loc.T("Conn.0048"),
        BusinessErrorCodes.FolderLocked => Loc.T("Conn.0049"),
        _ => business.Message
    };

    /// <summary>The member field a validation failure names, when it is about who was picked.</summary>
    private static string? TargetField(HarnessHubBusinessException business) =>
        business.Details?.GetValueOrDefault("field") is string field &&
        field is "owner_agent_id" or "target_agent_id" or "reviewer_agent_id" or "to_agent_id"
            ? field
            : null;
}
