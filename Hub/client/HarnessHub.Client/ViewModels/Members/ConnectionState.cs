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

    public static ConnectionStatus DemoMember { get; } = new(ConnectionState.Demo, "演示 · 未接入", "演示成员没有真实接入端，不代表在线。");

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
            return new(ConnectionState.NotConnected, "未接入", "还没有可用的接入端：在好友资料里配置接入后，ta 才能读群和发言。");
        }

        if (receiver.HasReport)
        {
            if (receiver.IsStopped)
            {
                return new(ConnectionState.NotSeen, "没连上", receiver.Reason ?? "自动接收程序已停止。");
            }

            if (!receiver.IsLive)
            {
                return new(ConnectionState.Lost, "失联", receiver.Reason ?? "接收程序超过有效期没有上报。");
            }

            return receiver.Tone switch
            {
                ReceiverTone.Problem => new(ConnectionState.Blocked, "接入受阻", receiver.Reason ?? "接收端报告受阻。"),
                ReceiverTone.Attention => new(ConnectionState.WaitingUser, "等你决定", receiver.Reason ?? "ta 在等你处理一张卡片。"),
                _ when receiver.IsResponding => new(ConnectionState.Busy, "正在回应", "接收端已把消息交给 Harness，正在回应。"),
                _ when hasActiveRuns == true => new(ConnectionState.Busy, "正在执行", "自动接收端在线，ta 有正在进行的执行。"),
                _ when receiver.IsQueued => new(ConnectionState.Busy, "排队中", receiver.Reason ?? "有消息在排队，接收端会按顺序处理。"),
                _ when receiver.IsStarting => new(ConnectionState.Ready, "已连上 · 正在启动", "接收端在线，正在启动 Harness 会话。"),
                _ => new(ConnectionState.Ready, "已连上 · 待命", "自动接收端在线，有新消息会自己醒来回应。")
            };
        }

        if (connectorLastSeenAt is not { } seenAt)
        {
            return new(ConnectionState.NotSeen, "没连上", "接入端还没有连过 Hub。");
        }

        if (now - seenAt > RecentWindow)
        {
            return new(ConnectionState.NotSeen, "没连上", $"接入端最近 5 分钟没有请求（上次是{Ago(seenAt, now)}）。");
        }

        return hasActiveRuns switch
        {
            true => new(ConnectionState.Busy, "正在执行", "接入端最近有请求，ta 有正在进行的执行。"),
            false => new(ConnectionState.Ready, "已连上 · 待命", "接入端最近 5 分钟有请求。"),
            null => new(ConnectionState.Ready, "已连上", "接入端最近 5 分钟有请求。")
        };
    }

    private static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var ago = now - at;
        return ago switch
        {
            { TotalHours: < 1 } => $" {(int)ago.TotalMinutes} 分钟前",
            { TotalDays: < 1 } => $" {(int)ago.TotalHours} 小时前",
            _ => $" {at.ToLocalTime():M月d日 HH:mm}"
        };
    }
}
