using System.Globalization;
using HarnessHub.Contracts.Admin;

namespace HarnessHub.Client.ViewModels;

/// <summary>One connector the hub knows, as "发现好友" shows it: who, through what, and when it last connected.</summary>
public sealed record ConnectionEntry(string FriendName, string HarnessText, string EntryType, DateTimeOffset? LastSeenAt, bool IsRevoked, int ActiveTokenCount)
{
    public static ConnectionEntry From(ConnectorView connector) => new(
        connector.AgentName ?? "未命名好友",
        connector.HarnessName is null
            ? "接入方未声明"
            : connector.HarnessVersion is null ? connector.HarnessName : $"{connector.HarnessName} {connector.HarnessVersion}",
        connector.EntryType,
        connector.LastSeenAt,
        connector.RevokedAt is not null,
        connector.ActiveTokenCount);

    /// <summary>Seen within the last few minutes.</summary>
    public bool IsRecent => !IsRevoked && LastSeenAt is { } seen && DateTimeOffset.Now - seen < TimeSpan.FromMinutes(5);

    public string LastSeenText
    {
        get
        {
            if (IsRevoked)
            {
                return "接入已撤销";
            }

            if (LastSeenAt is not { } seen)
            {
                return ActiveTokenCount > 0 ? "已发凭据，还没连过 hub" : "还没有可用凭据";
            }

            var ago = DateTimeOffset.Now - seen;
            return ago switch
            {
                { TotalMinutes: < 1 } => "刚刚连过",
                { TotalHours: < 1 } => $"{(int)ago.TotalMinutes} 分钟前连过",
                { TotalDays: < 1 } => $"{(int)ago.TotalHours} 小时前连过",
                _ => $"{seen.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture)} 连过"
            };
        }
    }

    /// <summary>Only what the connector declared; the entry type (http, the retired mcp) is not shown.</summary>
    public string Detail => HarnessText;

    public override string ToString() => $"{FriendName}，{LastSeenText}，{Detail}";
}
