using HarnessHub.Client.Localization;
namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// What the avatar's corner dot says: first whether the friend is connected at all, then, only
/// when connected, whether it is busy or needs the user. Shape and text carry it too, never color alone.
/// </summary>
public enum ConnectionState
{
    /// <summary>No non-revoked connector (grey ring).</summary>
    NotConnected,

    /// <summary>Has a connector, but no live receiver and no request in the last few minutes (grey ring).</summary>
    NotSeen,

    /// <summary>The receiver's report expired (grey ring).</summary>
    Lost,

    /// <summary>Demo member: there is no real connection to report (grey ring, labeled 演示).</summary>
    Demo,

    /// <summary>Live receiver idle, or a recent request through a connector (green dot).</summary>
    Ready,

    /// <summary>Receiver responding / queued, or an active run (warm dot with an inner dot).</summary>
    Busy,

    /// <summary>Receiver waiting on the user's card (yellow dot with a clock).</summary>
    WaitingUser,

    /// <summary>Receiver blocked or erroring (red dot with "!").</summary>
    Blocked
}

/// <summary>The dot's state with the words shown on hover and read by screen readers.</summary>
public sealed record ConnectionStatus(ConnectionState State, string Text, string Detail)
{
    /// <summary>A connector request within this window counts as connected when no receiver reports.</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(5);

    public string AccessibleText => $"{Text}。{Detail}";

    public static ConnectionStatus DemoMember => new(ConnectionState.Demo, Loc.T("Member.0206"), Loc.T("Member.0207"));

    /// <summary>
    /// The single place the dot is decided. Uses reported data only: the friend's connector count and
    /// last authenticated request, the group's receiver report, and whether the friend has an active
    /// run. <paramref name="hasActiveRuns"/> is null when unknown (a friend seen outside any open
    /// group), and then a connected friend is shown as "已连上" without claiming 待命.
    /// Returns null when even the connector count is unknown, so no dot is drawn.
    /// </summary>
    public static ConnectionStatus? Evaluate(
        int? activeConnectorCount,
        DateTimeOffset? connectorLastSeenAt,
        ReceiverStatusViewModel receiver,
        bool? hasActiveRuns,
        DateTimeOffset now)
    {
        if (activeConnectorCount is not { } connectors)
        {
            return null;
        }

        if (connectors == 0)
        {
            return new(ConnectionState.NotConnected, Loc.T("Member.0208"), Loc.T("Member.0209"));
        }

        if (receiver.HasReport)
        {
            if (receiver.IsStopped)
            {
                return new(ConnectionState.NotSeen, Loc.T("Member.0210"), receiver.Reason ?? Loc.T("Member.0211"));
            }

            if (!receiver.IsLive)
            {
                return new(ConnectionState.Lost, Loc.T("Member.0212"), receiver.Reason ?? Loc.T("Member.0213"));
            }

            return receiver.Tone switch
            {
                ReceiverTone.Problem => new(ConnectionState.Blocked, Loc.T("Branch.0008"), receiver.Reason ?? Loc.T("Member.0214")),
                ReceiverTone.Attention => new(ConnectionState.WaitingUser, Loc.T("Member.0059"), receiver.Reason ?? Loc.T("Member.0215")),
                _ when receiver.IsResponding => receiver.IsProgressConfirmed
                    ? new(ConnectionState.Busy, Loc.T("Usage.0033"), Loc.T("Member.TurnWorkingDetail"))
                    : new(ConnectionState.Busy, Loc.T("Member.TurnProcessingUnconfirmed"), Loc.T("Member.TurnProcessingUnconfirmedDetail")),
                _ when hasActiveRuns == true => new(ConnectionState.Busy, Loc.T("Chat.0090"), Loc.T("Member.0218")),
                _ when receiver.IsQueued => new(ConnectionState.Busy, Loc.T("Branch.0006"), receiver.Reason ?? Loc.T("Member.0219")),
                _ when receiver.IsStarting => new(ConnectionState.Ready, Loc.T("Member.0220"), Loc.T("Member.0221")),
                _ => new(ConnectionState.Ready, Loc.T("Member.0222"), Loc.T("Member.0223"))
            };
        }

        if (connectorLastSeenAt is not { } seenAt)
        {
            return new(ConnectionState.NotSeen, Loc.T("Member.0210"), Loc.T("Member.0224"));
        }

        if (now - seenAt > RecentWindow)
        {
            return new(ConnectionState.NotSeen, Loc.T("Member.0210"), Loc.F("Member.0225", Ago(seenAt, now)));
        }

        return hasActiveRuns switch
        {
            true => new(ConnectionState.Busy, Loc.T("Chat.0090"), Loc.T("Member.0226")),
            false => new(ConnectionState.Ready, Loc.T("Member.0222"), Loc.T("Member.0227")),
            null => new(ConnectionState.Ready, Loc.T("Member.0228"), Loc.T("Member.0227"))
        };
    }

    private static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var ago = now - at;
        return ago switch
        {
            { TotalHours: < 1 } => Loc.F("Member.0229", (int)ago.TotalMinutes),
            { TotalDays: < 1 } => Loc.F("Member.0230", (int)ago.TotalHours),
            _ => Loc.F("Member.0231", at.ToLocalTime())
        };
    }
}
