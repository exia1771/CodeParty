using System.Globalization;
using HarnessHub.Contracts.Admin;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>One connector the hub knows, as "发现好友" shows it: who, through what, and when it last connected.</summary>
public sealed record ConnectionEntry(string FriendName, string HarnessText, string EntryType, DateTimeOffset? LastSeenAt, bool IsRevoked, int ActiveTokenCount)
{
    public static ConnectionEntry From(ConnectorView connector) => new(
        connector.AgentName ?? Loc.T("Conn.0083"),
        connector.HarnessName is null
            ? Loc.T("Conn.0084")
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
                return Loc.T("Conn.0085");
            }

            if (LastSeenAt is not { } seen)
            {
                return ActiveTokenCount > 0 ? Loc.T("Conn.0086") : Loc.T("Conn.0087");
            }

            var ago = DateTimeOffset.Now - seen;
            return ago switch
            {
                { TotalMinutes: < 1 } => Loc.T("Conn.0088"),
                { TotalHours: < 1 } => Loc.F("Conn.0089", (int)ago.TotalMinutes),
                { TotalDays: < 1 } => Loc.F("Conn.0090", (int)ago.TotalHours),
                _ => Loc.F("Conn.0091", seen.ToLocalTime().ToString(Loc.T("Usage.0048"), CultureInfo.InvariantCulture))
            };
        }
    }

    /// <summary>Only what the connector declared; the entry type (http, the retired mcp) is not shown.</summary>
    public string Detail => HarnessText;

    public override string ToString() => $"{FriendName}，{LastSeenText}，{Detail}";
}
