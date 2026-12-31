using System.Globalization;
using System.Numerics;
using System.Text.Json;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<RequestUsageView> GetRequestUsageAsync(Guid teamId, RequestUsageQuery query, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        query ??= new();
        var timeZone = ResolveUsageTimeZone(query.TimeZoneId);
        var selectedDates = ResolveUsageDates(query);
        if (query.Offset < 0 || query.Limit is < 1 or > 500)
            throw Fail.Validation("Request usage requires offset >= 0 and limit 1..500.", "limit");
        if (query.From is { } from && query.To is { } to && (to <= from || UsageRangeTooLong(from, to, query.TimeZoneId, timeZone)))
            throw Fail.Validation("The date range must be positive and at most 366 days.", "to");
        if (query.AgentIds is { Count: > 100 })
            throw Fail.Validation("At most 100 friends can be queried at once.", "agent_ids");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = session.QueryNoTracking<Team>().SingleOrDefault(team => team.Id == teamId) ?? throw Fail.NotFound("Team");
        var agents = session.QueryNoTracking<Agent>().Where(agent => agent.TeamId == teamId).ToDictionary(agent => agent.Id);
        var cloneSources = session.QueryNoTracking<FriendCloneState>().Where(clone => clone.TeamId == teamId)
            .ToDictionary(clone => clone.AgentId, clone => clone.SourceAgentId);
        var sourceByAgent = agents.Keys.ToDictionary(id => id, id => DashboardSource(id, agents, cloneSources));
        var selected = query.AgentIds?.Where(id => id != Guid.Empty).Distinct().ToArray() ?? [];
        var selectedSources = selected.Where(sourceByAgent.ContainsKey).Select(id => sourceByAgent[id]).ToHashSet();
        var agentIds = sourceByAgent.Where(pair => (query.IncludeArchived || !agents[pair.Value].Archived) &&
                (selected.Length == 0 || selectedSources.Contains(pair.Value))).Select(pair => pair.Key).ToArray();

        var records = (from request in session.QueryNoTracking<ReceiverRequestUsageState>()
                       join parent in session.QueryNoTracking<ReceiverUsageEntryState>()
                           on new { request.ConnectorId, request.EntryId } equals new { parent.ConnectorId, parent.EntryId }
                       where parent.TeamId == teamId && agentIds.Contains(parent.AgentId)
                       select new { request.EntryJson, parent.ConnectorId, parent.AgentId, parent.ProjectId, parent.MembershipId, parent.BranchId }).ToList();
        var rows = records.Select(record => new RequestUsageRow
        {
            ConnectorId = record.ConnectorId, AgentId = record.AgentId, SourceAgentId = sourceByAgent[record.AgentId],
            ProjectId = record.ProjectId, MembershipId = record.MembershipId, BranchId = record.BranchId,
            Entry = JsonSerializer.Deserialize<ReceiverRequestUsageEntry>(record.EntryJson, HarnessJson.Options)!
        }).Where(row => MatchesDashboardModel(query, row.Entry.Model?.Provider, row.Entry.Model?.ModelId)).ToArray();

        var excluded = 0;
        if (query.From is not null || query.To is not null || selectedDates is not null)
        {
            excluded = rows.Count(row => row.Entry.OccurredAt is null);
            rows = rows.Where(row => row.Entry.OccurredAt is { } at &&
                (query.From is null || at >= query.From) && (query.To is null || at < query.To) &&
                (selectedDates is null || selectedDates.Contains(UsageDate(at, timeZone)))).ToArray();
        }

        return new()
        {
            TeamId = teamId, GeneratedAt = clock.UtcNow, Totals = SummarizeRequests(rows),
            Friends = rows.GroupBy(row => row.SourceAgentId).OrderBy(group => agents[group.Key].Name, StringComparer.Ordinal)
                .ThenBy(group => group.Key).Select(group => new RequestUsageGroup
                { AgentId = group.Key, Name = agents[group.Key].Name, Totals = SummarizeRequests(group.ToArray()) }).ToArray(),
            ByModel = rows.GroupBy(row => (row.Entry.Model?.Provider, row.Entry.Model?.ModelId))
                .OrderBy(group => group.Key.Provider, StringComparer.Ordinal).ThenBy(group => group.Key.ModelId, StringComparer.Ordinal)
                .Select(group => new RequestUsageGroup { Provider = group.Key.Provider, ModelId = group.Key.ModelId,
                    Totals = SummarizeRequests(group.ToArray()) }).ToArray(),
            ByDay = rows.GroupBy(row => row.Entry.OccurredAt is { } at ? UsageDate(at, timeZone) : (DateOnly?)null)
                .OrderBy(group => group.Key).Select(group => new RequestUsageGroup { Date = group.Key, Totals = SummarizeRequests(group.ToArray()) }).ToArray(),
            Rows = rows.OrderByDescending(row => row.Entry.OccurredAt).ThenBy(row => row.ConnectorId)
                .ThenBy(row => row.Entry.RequestId, StringComparer.Ordinal).Skip(query.Offset).Take(query.Limit).ToArray(),
            Offset = query.Offset, Limit = query.Limit, UnknownDatesExcluded = excluded
        };
    }

    private static RequestUsageTotals SummarizeRequests(IReadOnlyList<RequestUsageRow> rows)
    {
        var input = new MetricAccumulator();
        var cacheHits = new CacheHitAccumulator();
        var output = new MetricAccumulator();
        var durations = new List<long>();
        var ttfts = new List<long>();
        var costs = new SortedDictionary<string, (BigInteger Sum, int Count, bool Partial)>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var entry = row.Entry;
            cacheHits.Add(CachePair.FromUsage(entry.Usage), "receiver_request_usage");
            input.Add(entry.Usage.InputTokens);
            output.Add(entry.Usage.OutputTokens);
            if (entry.DurationMs?.Value is { } duration) durations.Add(duration);
            if (entry.TtftMs?.Value is { } ttft) ttfts.Add(ttft);
            if (entry.Cost is not { } cost) continue;
            foreach (var amount in cost.Amounts)
            {
                var previous = costs.GetValueOrDefault(amount.Currency);
                costs[amount.Currency] = (previous.Sum + AgentLifetimeCosts.Units(amount.Amount), previous.Count + 1,
                    previous.Partial || cost.Completeness != "complete");
            }
        }
        return new()
        {
            CacheHits = cacheHits.ToView(), RequestCount = rows.Count, InputTokens = input.ToView(), OutputTokens = output.ToView(),
            TotalTokens = input.Value is { } i && output.Value is { } o
                ? new() { Value = MetricAccumulator.SafeAdd(i, o), Quality = input.Estimated || output.Estimated ? "estimated" : "reported",
                    Completeness = input.Complete && output.Complete ? "complete" : "partial" }
                : new() { Value = null, Quality = "unknown", Completeness = "unknown" },
            CostByCurrency = costs.Select(pair => new UsageDashboardCostSummary
            {
                Currency = pair.Key, Amount = AgentLifetimeCosts.Format(pair.Value.Sum), Quality = "estimated",
                Completeness = pair.Value.Partial || pair.Value.Count != rows.Count ? "partial" : "complete", Source = LifetimeSource
            }).ToArray(),
            AverageDurationMs = durations.Count == 0 ? null : durations.Average(value => (double)value),
            DurationSampleCount = durations.Count,
            AverageTtftMs = ttfts.Count == 0 ? null : ttfts.Average(value => (double)value),
            TtftSampleCount = ttfts.Count,
            StatusCounts = rows.GroupBy(row => row.Entry.Status).ToDictionary(group => group.Key, group => group.Count()),
            HttpStatusCounts = rows.GroupBy(row => row.Entry.HttpStatus?.Value?.ToString(CultureInfo.InvariantCulture) ?? "unknown")
                .ToDictionary(group => group.Key, group => group.Count())
        };
    }
}
