using HarnessHub.Application.Abstractions;
using HarnessHub.Domain;

namespace HarnessHub.Application.Membership;

/// <summary>
/// Connection facts of one friend over its non-revoked connectors: how many there are and the
/// latest time any of them authenticated or reported (null when none was ever seen).
/// </summary>
internal readonly record struct ConnectorPresence(int ActiveCount, DateTimeOffset? LastSeenAt)
{
    public static readonly ConnectorPresence None = new(0, null);

    /// <summary>One query for every requested friend; friends without a live connector are absent.</summary>
    public static IReadOnlyDictionary<Guid, ConnectorPresence> Load(IDataSession session, IReadOnlyCollection<Guid> agentIds)
    {
        if (agentIds.Count == 0)
        {
            return new Dictionary<Guid, ConnectorPresence>();
        }

        var ids = agentIds.Distinct().ToArray();

        // Timestamps are stored as text, so the max is taken in memory over the few live rows.
        return session.QueryNoTracking<Connector>()
            .Where(connector => ids.Contains(connector.AgentId) && connector.RevokedAt == null)
            .Select(connector => new { connector.AgentId, connector.LastSeenAt })
            .ToList()
            .GroupBy(row => row.AgentId)
            .ToDictionary(
                group => group.Key,
                group => new ConnectorPresence(group.Count(), group.Max(row => row.LastSeenAt)));
    }

    public static ConnectorPresence For(IDataSession session, Guid agentId) =>
        Load(session, new[] { agentId }).GetValueOrDefault(agentId, None);
}
