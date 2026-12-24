using System.Globalization;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class ReceiverRuntimeSnapshots
{
    internal readonly record struct Key(Guid MembershipId, Guid BranchId, Guid ConnectorId, long Generation, string SessionKey);
    internal readonly record struct SnapshotEntryKey(Guid BranchId, long Generation, string SessionKey);

    private static readonly JsonSerializerOptions StoredOptions = new(HarnessJson.Options)
    { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip };

    public static ReceiverRuntime? ReadRuntime(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<ReceiverRuntime>(json, StoredOptions); }
        catch (JsonException) { return null; }
    }

    public static HashSet<SnapshotEntryKey> CandidateEntryKeys(
        ProjectMember member,
        Project project,
        IEnumerable<BranchSession> branchSessions)
    {
        var keys = new HashSet<SnapshotEntryKey>();
        if (BranchSessions.IsOpen(member) &&
            Scope(member, member, BranchSessions.BaseBranch(member, project)) is { } baseKey)
        {
            keys.Add(new SnapshotEntryKey(baseKey.BranchId, baseKey.Generation, baseKey.SessionKey));
        }

        foreach (var row in branchSessions)
        {
            if (row.SessionClosedAt is null &&
                Scope(member, row, row.BranchId) is { } branchKey)
            {
                keys.Add(new SnapshotEntryKey(branchKey.BranchId, branchKey.Generation, branchKey.SessionKey));
            }
        }

        return keys;
    }

    public static Dictionary<SnapshotEntryKey, ReceiverRuntimeSnapshot> LoadTracked(
        IDataSession session,
        Guid projectId,
        Guid membershipId,
        Guid connectorId,
        IReadOnlyCollection<SnapshotEntryKey> candidateKeys)
    {
        if (candidateKeys.Count == 0)
        {
            return [];
        }

        if (candidateKeys.Count == 1)
        {
            SnapshotEntryKey single = default;
            foreach (var item in candidateKeys)
            {
                single = item;
                break;
            }

            var row = session.Query<ReceiverRuntimeSnapshot>().SingleOrDefault(item =>
                item.ProjectId == projectId &&
                item.MembershipId == membershipId &&
                item.BranchId == single.BranchId &&
                item.ConnectorId == connectorId &&
                item.Generation == single.Generation &&
                item.SessionKey == single.SessionKey);
            var result = new Dictionary<SnapshotEntryKey, ReceiverRuntimeSnapshot>(1);
            if (row is not null)
            {
                result[single] = row;
            }

            return result;
        }

        var keySet = candidateKeys as HashSet<SnapshotEntryKey> ?? [.. candidateKeys];
        var branchIds = keySet.Select(item => item.BranchId).Distinct().ToArray();
        var generations = keySet.Select(item => item.Generation).Distinct().ToArray();
        var sessionKeys = keySet.Select(item => item.SessionKey).Distinct().ToArray();
        return session.Query<ReceiverRuntimeSnapshot>()
            .Where(item =>
                item.ProjectId == projectId &&
                item.MembershipId == membershipId &&
                item.ConnectorId == connectorId &&
                sessionKeys.Contains(item.SessionKey) &&
                generations.Contains(item.Generation) &&
                branchIds.Contains(item.BranchId))
            .AsEnumerable()
            .Select(item => (Row: item, Key: new SnapshotEntryKey(item.BranchId, item.Generation, item.SessionKey)))
            .Where(entry => keySet.Contains(entry.Key))
            .ToDictionary(entry => entry.Key, entry => entry.Row);
    }

    public static void Record(
        IDataSession session,
        ProjectMember member,
        IRouteSession route,
        Guid branchId,
        ReceiverRuntime runtime,
        IDictionary<SnapshotEntryKey, ReceiverRuntimeSnapshot>? preloaded = null)
    {
        if (Scope(member, route, branchId) is not { } key || Summary(runtime) is not { } summary) return;
        var entryKey = new SnapshotEntryKey(key.BranchId, key.Generation, key.SessionKey);
        ReceiverRuntimeSnapshot? row;
        if (preloaded is not null)
        {
            preloaded.TryGetValue(entryKey, out row);
        }
        else
        {
            row = session.Query<ReceiverRuntimeSnapshot>().SingleOrDefault(item => item.ProjectId == member.ProjectId &&
                item.MembershipId == key.MembershipId && item.BranchId == key.BranchId && item.ConnectorId == key.ConnectorId &&
                item.Generation == key.Generation && item.SessionKey == key.SessionKey);
        }

        if (row is not null)
        {
            if (summary.ObservedAt < row.ObservedAt) return;
            if (summary.Context?.CompactionCount is null &&
                ReadRuntime(row.RuntimeJson)?.Context?.CompactionCount is { } count)
            {
                // The count belongs to the session. Keep it across observations that lack a
                // count, without carrying past occupancy into a new observation.
                var context = summary.Context ?? new ReceiverRuntimeContext
                {
                    UsedTokens = new CounterValue { Quality = MetricQuality.Unknown },
                    WindowTokens = new WindowValue { Quality = MetricQuality.Unknown },
                    Basis = ContextBasis.Unknown
                };
                summary = summary with { Context = context with { CompactionCount = count } };
            }
        }

        var json = JsonSerializer.Serialize(summary, HarnessJson.Options);
        if (row is null)
        {
            row = ReceiverRuntimeSnapshot.Create(member.ProjectId, key.MembershipId, key.BranchId,
                key.ConnectorId, key.Generation, key.SessionKey, summary.ObservedAt, json);
            session.Add(row);
            if (preloaded is not null) preloaded[entryKey] = row;
        }
        else
        {
            row.Record(summary.ObservedAt, json);
        }
    }

    public static IReadOnlyDictionary<Key, ReceiverRuntimeSnapshot> Load(IDataSession session, Project project,
        IEnumerable<(ProjectMember Member, IRouteSession Route)> routes)
    {
        var scopes = routes.Select(item => Scope(item.Member, item.Route, BranchSessions.BranchOf(item.Route, project)))
            .OfType<Key>().ToHashSet();
        var sessionKeys = scopes.Select(key => key.SessionKey).Distinct().ToArray();
        return session.QueryNoTracking<ReceiverRuntimeSnapshot>()
            .Where(row => row.ProjectId == project.Id && sessionKeys.Contains(row.SessionKey))
            .AsEnumerable().Select(row => (Row: row, Key: new Key(row.MembershipId, row.BranchId, row.ConnectorId, row.Generation, row.SessionKey)))
            .Where(item => scopes.Contains(item.Key)).ToDictionary(item => item.Key, item => item.Row);
    }

    public static ReceiverHistoricalRuntime? Read(ProjectMember member, IRouteSession route, Guid branchId,
        IReadOnlyDictionary<Key, ReceiverRuntimeSnapshot> rows)
    {
        if (Scope(member, route, branchId) is not { } key) return null;
        if (rows.TryGetValue(key, out var row) && ReadRuntime(row.RuntimeJson) is { } runtime)
            return new ReceiverHistoricalRuntime { Runtime = runtime, ObservedAt = row.ObservedAt, Generation = key.Generation };
        // An old extra-branch row records runtime only for a matching accepted branch element;
        // opening another generation clears it. The old aggregate base runtime has no such stamp.
        return route is BranchSession branch && ReadRuntime(branch.RuntimeJson) is { } legacy && Summary(legacy) is { } summary
            ? new ReceiverHistoricalRuntime { Runtime = summary, ObservedAt = summary.ObservedAt, Generation = key.Generation } : null;
    }

    private static Key? Scope(ProjectMember member, IRouteSession route, Guid branchId)
    {
        if (member.ParticipationConnectorId is not { } connectorId || route.SessionCloseReason == RouteSessionCloseReasons.BranchDeleted ||
            route is BranchSession branch && branch.ConnectorId != connectorId) return null;
        // Connector switches reset the base's generation counter, so its request identifies the
        // binding when the same connector and number are seen again.
        var sessionKey = route.SessionGeneration == 0
            ? "legacy-" + member.ReceiverRoutingRevision.ToString(CultureInfo.InvariantCulture)
            : route.SessionRequestId?.ToString("N");
        return sessionKey is null ? null : new Key(member.MembershipId, branchId, connectorId, route.SessionGeneration, sessionKey);
    }

    private static ReceiverRuntime? Summary(ReceiverRuntime runtime)
    {
        var sessionCosts = runtime.CostEstimates?.Session;
        if (runtime.Model is null && runtime.Reasoning is null && runtime.Context is null && runtime.SessionUsage is null &&
            sessionCosts is null) return null;
        return new ReceiverRuntime
        {
            ObservedAt = runtime.ObservedAt, Model = runtime.Model, Reasoning = runtime.Reasoning,
            Context = runtime.Context is { } context ? context with { PublicSummary = null } : null,
            SessionUsage = runtime.SessionUsage,
            CostEstimates = sessionCosts is null ? null : new ReceiverCostEstimates { Session = sessionCosts }
        };
    }
}
