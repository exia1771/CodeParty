using System.Globalization;
using System.Numerics;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Telemetry;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    private const string LedgerSource = "receiver_usage_ledger";
    private const string LifetimeSource = "receiver.configured_prices";

    public async Task<UsageDashboardView> GetUsageDashboardAsync(
        Guid teamId,
        UsageDashboardQuery query,
        CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        query ??= new();
        var timeZone = ResolveUsageTimeZone(query.TimeZoneId);
        var selectedDates = ResolveUsageDates(query);
        if (query.From is { } from && query.To is { } to && to <= from)
            throw Fail.Validation("to must be later than from.", "to");
        if (query.From is { } start && query.To is { } end && UsageRangeTooLong(start, end, query.TimeZoneId, timeZone))
            throw Fail.Validation("A dashboard range may span at most 366 days.", "to");
        if (query.AgentIds is { Count: > 100 })
            throw Fail.Validation("At most 100 friends can be queried at once.", "agent_ids");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = session.QueryNoTracking<Team>().SingleOrDefault(team => team.Id == teamId)
            ?? throw Fail.NotFound("Team");

        var selectedIds = query.AgentIds?.Where(id => id != Guid.Empty).Distinct().ToArray() ?? [];
        var agents = session.QueryNoTracking<Agent>()
            .Where(agent => agent.TeamId == teamId).ToDictionary(agent => agent.Id);
        var cloneSources = session.QueryNoTracking<FriendCloneState>()
            .Where(clone => clone.TeamId == teamId).ToDictionary(clone => clone.AgentId, clone => clone.SourceAgentId);
        var sourceByAgent = agents.Keys.ToDictionary(id => id, id => DashboardSource(id, agents, cloneSources));
        var selectedSources = selectedIds.Where(sourceByAgent.ContainsKey).Select(id => sourceByAgent[id]).ToHashSet();
        var friendGroups = sourceByAgent.GroupBy(pair => pair.Value, pair => pair.Key)
            .Where(group => (query.IncludeArchived || !agents[group.Key].Archived) &&
                (selectedIds.Length == 0 || selectedSources.Contains(group.Key)))
            .OrderBy(group => agents[group.Key].Name, StringComparer.Ordinal).ThenBy(group => group.Key).ToArray();
        var agentIds = friendGroups.SelectMany(group => group).ToArray();

        var entries = session.QueryNoTracking<ReceiverUsageEntryState>()
            .Where(row => row.TeamId == teamId && !row.CoveredByRun && agentIds.Contains(row.AgentId))
            .ToList();
        var lifetime = AgentLifetimeCosts.Load(session, agentIds);

        var unknownDatesExcluded = 0;
        if (query.From is not null || query.To is not null || selectedDates is not null)
        {
            unknownDatesExcluded = entries.Count(row => row.OccurredAt is null);
            entries = entries.Where(row =>
                row.OccurredAt is { } at &&
                (query.From is null || at >= query.From.Value.ToUniversalTime()) &&
                (query.To is null || at < query.To.Value.ToUniversalTime()) &&
                (selectedDates is null || selectedDates.Contains(UsageDate(at, timeZone)))).ToList();
        }

        if (query.ModelProvider is not null || query.ModelId is not null)
            entries = entries.Where(row => MatchesDashboardModel(query, row.ModelProvider, row.ModelId)).ToList();

        var runRows = LoadRunUsage(session, teamId, agentIds, query, timeZone, selectedDates);
        var generatedAt = clock.UtcNow;
        var usageBySource = entries.ToLookup(row => sourceByAgent[row.AgentId]);
        var runsBySource = runRows.ToLookup(row => sourceByAgent[row.AgentId]);
        var friends = new List<UsageDashboardFriendView>(friendGroups.Length);
        foreach (var group in friendGroups)
        {
            var rows = usageBySource[group.Key].ToArray();
            var agentRuns = runsBySource[group.Key].ToArray();
            var total = new TotalsBuilder(LedgerSource);
            foreach (var row in rows) total.Add(row);
            foreach (var run in agentRuns) total.AddRun(run.Usage, run.CachePair, run.Provider, run.ModelId, run.StartedAt, run.EndedAt, RunTelemetrySource);
            var byModel = BuildModels(rows, agentRuns);
            var byDay = BuildDays(rows, agentRuns, timeZone);
            var lifetimeView = SumLifetime(group.Select(id => lifetime[id]));
            friends.Add(total.ToFriend(agents[group.Key], lifetimeView, byModel, byDay,
                rows.Length == 0 ? null : rows.Max(row => row.ReceivedAt)));
        }

        var all = new TotalsBuilder(LedgerSource);
        foreach (var row in entries) all.Add(row);
        foreach (var run in runRows) all.AddRun(run.Usage, run.CachePair, run.Provider, run.ModelId, run.StartedAt, run.EndedAt, RunTelemetrySource);
        var allModels = BuildModels(entries, runRows);
        var allDays = BuildDays(entries, runRows, timeZone);

        var lifetimeTotal = SumLifetime(lifetime.Values);
        var notes = Localization.ServerText.UsageDashboardNotes(unknownDatesExcluded, entries.Count == 0);

        var view = all.ToView(teamId, query, generatedAt, lifetimeTotal);
        return view with { Friends = friends, ByModel = allModels, ByDay = allDays, Notes = notes };
    }

    private static HashSet<DateOnly>? ResolveUsageDates(UsageDashboardQuery query)
    {
        if (query.SelectedDates is { Count: 0 or > 366 })
            throw Fail.Validation("Select between 1 and 366 calendar days.", "selected_dates");
        return query.SelectedDates?.ToHashSet();
    }

    private static TimeZoneInfo ResolveUsageTimeZone(string? id)
    {
        if (id is null) return TimeZoneInfo.Utc;
        if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var timeZone)) return timeZone;
        throw Fail.Validation("Specify a recognized time zone ID.", "time_zone_id");
    }

    private static DateOnly UsageDate(DateTimeOffset instant, TimeZoneInfo timeZone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, timeZone).DateTime);

    private static bool UsageRangeTooLong(DateTimeOffset from, DateTimeOffset to, string? timeZoneId, TimeZoneInfo timeZone) =>
        timeZoneId is null
            ? to - from > TimeSpan.FromDays(366)
            : UsageDate(to.AddTicks(-1), timeZone).DayNumber - UsageDate(from, timeZone).DayNumber >= 366;

    private static Guid DashboardSource(Guid id, IReadOnlyDictionary<Guid, Agent> agents, IReadOnlyDictionary<Guid, Guid> cloneSources)
    {
        if (!cloneSources.ContainsKey(id)) return id;
        var visited = new HashSet<Guid> { id };
        while (cloneSources.TryGetValue(id, out var source) && agents.ContainsKey(source) && visited.Add(source))
            id = source;
        return id;
    }

    private const string RunTelemetrySource = "run_telemetry";

    private static IReadOnlyList<UsageDashboardModelView> BuildModels(
        IReadOnlyList<ReceiverUsageEntryState> rows, IReadOnlyList<RunUsageRow> runs)
    {
        var groups = new Dictionary<(string? Provider, string? ModelId), TotalsBuilder>(new ModelKeyComparer());
        foreach (var row in rows)
        {
            var key = (row.ModelProvider, row.ModelId);
            if (!groups.TryGetValue(key, out var builder)) groups[key] = builder = new TotalsBuilder(LedgerSource);
            builder.Add(row);
        }
        foreach (var run in runs)
        {
            var key = (run.Provider, run.ModelId);
            if (!groups.TryGetValue(key, out var builder)) groups[key] = builder = new TotalsBuilder(RunTelemetrySource);
            builder.AddRun(run.Usage, run.CachePair, run.Provider, run.ModelId, run.StartedAt, run.EndedAt, RunTelemetrySource);
        }
        return groups.OrderBy(pair => pair.Key.Provider ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.ModelId ?? string.Empty, StringComparer.Ordinal)
            .Select(pair => pair.Value.ToModel(pair.Key.Provider, pair.Key.ModelId)).ToArray();
    }

    private static IReadOnlyList<UsageDashboardDayView> BuildDays(
        IReadOnlyList<ReceiverUsageEntryState> rows, IReadOnlyList<RunUsageRow> runs, TimeZoneInfo timeZone)
    {
        var groups = new Dictionary<string, (DateOnly? Date, TotalsBuilder Builder)>(StringComparer.Ordinal);
        void Add(DateOnly? date, string source, Action<TotalsBuilder> add)
        {
            var key = date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
            if (!groups.TryGetValue(key, out var entry))
            {
                entry = (date, new TotalsBuilder(source));
                groups[key] = entry;
            }
            add(entry.Builder);
        }
        foreach (var row in rows)
        {
            Add(row.OccurredAt is { } at ? UsageDate(at, timeZone) : null, LedgerSource,
                builder => builder.Add(row));
        }
        foreach (var run in runs)
        {
            var started = run.StartedAt;
            Add(UsageDate(started, timeZone), RunTelemetrySource, builder =>
                builder.AddRun(run.Usage, run.CachePair, run.Provider, run.ModelId, started, run.EndedAt, RunTelemetrySource));
        }
        return groups.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value.Builder.ToDay(pair.Value.Date)).ToArray();
    }

    private static IReadOnlyList<RunUsageRow> LoadRunUsage(
        IDataSession session, Guid teamId, Guid[] agentIds, UsageDashboardQuery query,
        TimeZoneInfo timeZone, HashSet<DateOnly>? selectedDates)
    {
        var runs = (from run in session.QueryNoTracking<Run>()
                    join task in session.QueryNoTracking<TaskItem>() on run.TaskId equals task.Id
                    join project in session.QueryNoTracking<Project>() on task.ProjectId equals project.Id
                    where project.TeamId == teamId && agentIds.Contains(run.AgentId)
                    select run).ToList();
        var rows = new List<RunUsageRow>();
        foreach (var run in runs)
        {
            var started = run.StartedAt ?? default;
            if (started == default) continue;
            if (query.From is { } from && started < from.ToUniversalTime()) continue;
            if (query.To is { } to && started >= to.ToUniversalTime()) continue;
            if (selectedDates is not null && !selectedDates.Contains(UsageDate(started, timeZone))) continue;
            var spans = session.QueryNoTracking<ExecutionSpan>().Where(span => span.RunId == run.Id).ToList();
            if (spans.Count == 0) continue;
            var latest = (
                from report in session.QueryNoTracking<TelemetryReport>()
                join span in session.QueryNoTracking<ExecutionSpan>() on report.SpanId equals span.Id
                where span.RunId == run.Id && report.Seq == span.LatestSeq
                select new { report.SpanId, report.ReportJson }).ToDictionary(row => row.SpanId, row => row.ReportJson);
            var models = new HashSet<(string? Provider, string? Id)>();
            UsageNode? Build(ExecutionSpan span)
            {
                var report = latest.TryGetValue(span.Id, out var json)
                    ? JsonSerializer.Deserialize<RuntimeReport>(json, HarnessJson.Options) : null;
                if (report?.Model is { Id: { } modelId }) models.Add((report.Model.Provider, modelId));
                var children = spans.Where(child => child.ParentSpanId == span.Id)
                    .Select(Build).Where(node => node is not null).Select(node => node!).ToArray();
                return UsageAggregation.FromReport(report, children);
            }
            var root = spans.Where(span => span.Kind == SpanKind.Root).Select(Build).FirstOrDefault();
            if (root is null) continue;
            var usage = UsageAggregation.AggregateUsage([root]);
            var model = models.Count == 1 ? models.First() : (null, null);
            if (!MatchesDashboardModel(query, model.Item1, model.Item2)) continue;
            rows.Add(new RunUsageRow(run.AgentId, started, run.EndedAt, model.Item1, model.Item2, usage, CachePair.FromRun(root)));
        }
        return rows;
    }

    private static bool MatchesDashboardModel(UsageDashboardQuery query, string? provider, string? modelId)
    {
        var providerFilter = query.ModelProvider?.Trim();
        var modelFilter = query.ModelId?.Trim();
        return (providerFilter is null || (providerFilter == UsageDashboardQuery.UnknownModelId
                ? modelId is null : string.Equals(provider, providerFilter, StringComparison.Ordinal)))
            && (modelFilter is null || (modelFilter == UsageDashboardQuery.UnknownModelId
                ? modelId is null : string.Equals(modelId, modelFilter, StringComparison.Ordinal)));
    }

    private sealed record RunUsageRow(Guid AgentId, DateTimeOffset StartedAt, DateTimeOffset? EndedAt, string? Provider, string? ModelId, UsageAggregate Usage, CachePair? CachePair);

    private static IReadOnlyList<UsageDashboardCostSummary> SumLifetime(IEnumerable<AgentLifetimeCostView> values)
    {
        var sums = new SortedDictionary<string, BigInteger>(StringComparer.Ordinal);
        DateTimeOffset? updatedAt = null;
        foreach (var value in values)
        {
            foreach (var amount in value.Estimate.Amounts)
            {
                sums[amount.Currency] = sums.GetValueOrDefault(amount.Currency) + AgentLifetimeCosts.Units(amount.Amount);
            }
            if (value.UpdatedAt is { } at && (updatedAt is null || at > updatedAt)) updatedAt = at;
        }

        return sums.Select(pair => new UsageDashboardCostSummary
        {
            Currency = pair.Key,
            Amount = AgentLifetimeCosts.Format(pair.Value),
            Quality = "estimated",
            Completeness = "partial",
            Source = LifetimeSource,
            UpdatedAt = updatedAt
        }).ToArray();
    }

    private sealed class ModelKeyComparer : IEqualityComparer<(string? ModelProvider, string? ModelId)>
    {
        public bool Equals((string? ModelProvider, string? ModelId) x, (string? ModelProvider, string? ModelId) y) =>
            string.Equals(x.ModelProvider, y.ModelProvider, StringComparison.Ordinal) &&
            string.Equals(x.ModelId, y.ModelId, StringComparison.Ordinal);

        public int GetHashCode((string? ModelProvider, string? ModelId) obj) =>
            HashCode.Combine(obj.ModelProvider, obj.ModelId);
    }

    private sealed class TotalsBuilder
    {
        private readonly HashSet<string> sources = new(StringComparer.Ordinal);
        private readonly MetricAccumulator input = new();
        private readonly MetricAccumulator output = new();
        private readonly MetricAccumulator cached = new();
        private readonly CacheHitAccumulator cacheHits = new();
        private readonly MetricAccumulator reasoning = new();
        private readonly SortedDictionary<string, (BigInteger Amount, bool Partial)> costs = new(StringComparer.Ordinal);
        private long turns;
        private long runs;
        private double? turnDurationMs;
        private long turnDurationSamples;
        private double? runDurationMs;
        private long runDurationSamples;
        private readonly Dictionary<(string Scope, string Timing, string Token), (long Tokens, long Elapsed, long Count)> throughput = new();
        private bool anyMissingCost;
        private bool modelUnknown;
        private bool dateUnknown;
        private DateTimeOffset? asOf;

        public TotalsBuilder(string source)
        {
            sources.Add(source);
        }

        public ReceiverRuntimeUsage AddTurn(string usageJson, string? costJson)
        {
            var usage = JsonSerializer.Deserialize<ReceiverRuntimeUsage>(usageJson, HarnessJson.Options)
                ?? throw new InvalidOperationException("Unreadable turn usage.");
            turns++;
            input.Add(usage.InputTokens);
            output.Add(usage.OutputTokens);
            var cost = costJson is null ? null : JsonSerializer.Deserialize<ReceiverCostEstimate>(costJson, HarnessJson.Options);
            if (cost is { Amounts.Count: > 0 })
            {
                foreach (var amount in cost.Amounts)
                {
                    var current = costs.GetValueOrDefault(amount.Currency);
                    costs[amount.Currency] = (current.Amount + AgentLifetimeCosts.Units(amount.Amount),
                        current.Partial || cost.Completeness != "complete");
                }
            }
            else anyMissingCost = true;
            return usage;
        }

        public void Add(ReceiverUsageEntryState row)
        {
            var usage = AddTurn(row.UsageJson, row.CostJson);
            cacheHits.Add(CachePair.FromUsage(usage), LedgerSource);
            cached.Add(usage.CachedInputTokens);
            reasoning.Add(usage.ReasoningOutputTokens);
            modelUnknown |= row.ModelId is null;
            dateUnknown |= row.OccurredAt is null;
            if (row.TurnDurationMs is > 0 and var duration)
            {
                turnDurationMs = (turnDurationMs ?? 0) + duration;
                turnDurationSamples++;
            }
            var sample = row.OutputThroughputJson is null ? null
                : JsonSerializer.Deserialize<ReceiverOutputThroughput>(row.OutputThroughputJson, HarnessJson.Options);
            if (sample is not null && sample.OutputTokens.Value is { } tokens &&
                sample.ElapsedMs.Value is > 0 and var elapsed)
            {
                var key = (sample.Scope, sample.TimingBasis, sample.TokenBasis);
                var current = throughput.GetValueOrDefault(key);
                throughput[key] = (current.Tokens + tokens, current.Elapsed + elapsed, current.Count + 1);
            }
            if (row.ReceivedAt > (asOf ?? DateTimeOffset.MinValue)) asOf = row.ReceivedAt;
        }

        public void AddRun(UsageAggregate usage, CachePair? cachePair, string? provider, string? modelId, DateTimeOffset at, DateTimeOffset? endedAt, string source)
        {
            runs++;
            cacheHits.Add(cachePair, source);
            sources.Add(source);
            if (endedAt is { } ended && ended > at)
            {
                runDurationMs = (runDurationMs ?? 0) + (ended - at).TotalMilliseconds;
                runDurationSamples++;
            }
            modelUnknown |= modelId is null;
            dateUnknown |= at == default;
            input.Add(usage.InputTokens);
            output.Add(usage.OutputTokens);
            if (usage.CachedInputTokens.Value is { } c) cached.Add(c, usage.CachedInputTokens.Quality);
            if (usage.ReasoningOutputTokens.Value is { } r) reasoning.Add(r, usage.ReasoningOutputTokens.Quality);
            foreach (var cost in usage.CostByCurrency)
            {
                var current = costs.GetValueOrDefault(cost.Currency);
                costs[cost.Currency] = (current.Amount + AgentLifetimeCosts.Units(
                    cost.Amount.ToString("0.############################", CultureInfo.InvariantCulture)),
                    current.Partial || cost.Completeness != UsageAggregation.Complete);
            }
            if (at > (asOf ?? DateTimeOffset.MinValue)) asOf = at;
        }

        public BranchUsageView ToBranch(Guid projectId, Guid branchId, long historyClearedAfterSeq) => new()
        {
            ProjectId = projectId,
            BranchId = branchId,
            HistoryClearedAfterSeq = historyClearedAfterSeq,
            TurnCount = turns,
            InputTokens = input.ToView(),
            OutputTokens = output.ToView(),
            CostByCurrency = CostView(),
            CostCompleteness = costs.Count == 0 ? "unknown" :
                anyMissingCost || costs.Values.Any(value => value.Partial) ? "partial" : "complete"
        };

        public UsageDashboardModelView ToModel(string? provider, string? modelId) => new()
        {
            Provider = provider,
            ModelId = modelId,
            ModelUnknown = modelId is null,
            InputTokens = input.ToView(),
            OutputTokens = output.ToView(),
            TotalTokens = Total(),
            CostByCurrency = CostView(),
            TurnCount = turns,
            RunCount = runs,
            Completeness = Completeness(),
            MissingDimensions = Missing(),
            Sources = sources.ToArray(),
            CacheHits = cacheHits.ToView(),
            Performance = PerformanceView()
        };

        public UsageDashboardDayView ToDay(DateOnly? date) => new()
        {
            Date = date,
            DateUnknown = date is null,
            InputTokens = input.ToView(),
            OutputTokens = output.ToView(),
            TotalTokens = Total(),
            CostByCurrency = CostView(),
            TurnCount = turns,
            RunCount = runs,
            Completeness = Completeness(),
            MissingDimensions = Missing(),
            Sources = sources.ToArray(),
            CacheHits = cacheHits.ToView(),
            Performance = PerformanceView()
        };

        public UsageDashboardFriendView ToFriend(Agent agent, IReadOnlyList<UsageDashboardCostSummary> lifetime,
            IReadOnlyList<UsageDashboardModelView> byModel, IReadOnlyList<UsageDashboardDayView> byDay, DateTimeOffset? last)
        {
            return new()
            {
                AgentId = agent.Id,
                Name = agent.Name,
                Archived = agent.Archived,
                InputTokens = input.ToView(),
                OutputTokens = output.ToView(),
                TotalTokens = Total(),
                CostByCurrency = CostView(),
                TurnCount = turns,
                RunCount = runs,
                Completeness = Completeness(),
                MissingDimensions = Missing(),
                Sources = sources.ToArray(),
                LifetimeCostByCurrency = lifetime,
                ByModel = byModel,
                ByDay = byDay,
                AsOf = last ?? asOf,
                CacheHits = cacheHits.ToView(),
                Performance = PerformanceView()
            };
        }

        public UsageDashboardView ToView(Guid teamId, UsageDashboardQuery query, DateTimeOffset generatedAt,
            IReadOnlyList<UsageDashboardCostSummary> lifetime)
        {
            var bases = Localization.ServerText.UsageDashboardBases(clientTimeZone: query.TimeZoneId is not null);
            return new()
            {
                TeamId = teamId,
                From = query.From,
                To = query.To,
                GeneratedAt = generatedAt,
                TokenBasis = bases.TokenBasis,
                DateBasis = bases.DateBasis,
                CostBasis = bases.CostBasis,
                InputTokens = input.ToView(),
                OutputTokens = output.ToView(),
                TotalTokens = Total(),
                CostByCurrency = CostView(),
                TurnCount = turns,
                RunCount = runs,
                Completeness = Completeness(),
                MissingDimensions = Missing(),
                Sources = sources.ToArray(),
                LifetimeCostByCurrency = lifetime,
                CacheHits = cacheHits.ToView(),
                Performance = PerformanceView()
            };
        }

        private UsageDashboardPerformanceView PerformanceView() => new()
        {
            AverageTurnDurationMs = turnDurationSamples == 0 ? null : turnDurationMs / turnDurationSamples,
            TurnDurationSampleCount = turnDurationSamples,
            AverageRunDurationMs = runDurationSamples == 0 ? null : runDurationMs / runDurationSamples,
            RunDurationSampleCount = runDurationSamples,
            OutputThroughput = throughput.OrderBy(pair => pair.Key.Scope, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Timing, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Token, StringComparer.Ordinal)
                .Select(pair => new UsageDashboardThroughputView
                {
                    Scope = pair.Key.Scope,
                    TimingBasis = pair.Key.Timing,
                    TokenBasis = pair.Key.Token,
                    TokensPerSecond = pair.Value.Elapsed <= 0 ? 0 : pair.Value.Tokens * 1000d / pair.Value.Elapsed,
                    SampleCount = pair.Value.Count,
                    Quality = "reported"
                }).ToArray()
        };

        private UsageMetricSummary Total()
        {
            if (input.Value is not { } i || output.Value is not { } o) return new() { Value = null, Quality = "unknown", Completeness = "unknown" };
            return new()
            {
                Value = MetricAccumulator.SafeAdd(i, o),
                Quality = input.Estimated || output.Estimated ? "estimated" : "reported",
                Completeness = input.Complete && output.Complete ? "complete" : "partial"
            };
        }

        private string Completeness()
        {
            if (input.Value is null && output.Value is null && runs == 0) return "unknown";
            return input.Complete && output.Complete && !anyMissingCost && costs.Values.All(value => !value.Partial)
                ? "complete" : "partial";
        }

        private IReadOnlyList<string> Missing()
        {
            var missing = new List<string>();
            if (input.Value is null || output.Value is null || !input.Complete || !output.Complete) missing.Add("usage");
            if (modelUnknown) missing.Add("model");
            if (dateUnknown) missing.Add("date");
            if (costs.Count == 0 || anyMissingCost) missing.Add("cost");
            return missing;
        }

        private IReadOnlyList<UsageDashboardCostSummary> CostView() => costs.Select(pair => new UsageDashboardCostSummary
        {
            Currency = pair.Key,
            Amount = AgentLifetimeCosts.Format(pair.Value.Amount),
            Quality = "estimated",
            Completeness = pair.Value.Partial || anyMissingCost ? "partial" : "complete",
            Source = LifetimeSource
        }).ToArray();
    }

    private sealed class MetricAccumulator
    {
        public long? Value { get; private set; }
        public bool Estimated { get; private set; }
        public bool Complete { get; private set; } = true;

        public void Add(CounterValue counter) => Add(counter.Value, counter.Quality);

        public void Add(long? value, MetricQuality quality)
        {
            if (value is null || quality is MetricQuality.Unknown or MetricQuality.Unsupported or MetricQuality.NotApplicable)
            {
                Complete = false;
                return;
            }
            Value = Value is { } current ? SafeAdd(current, value.Value) : value;
            if (quality == MetricQuality.Estimated) Estimated = true;
        }

        public void Add(UsageMetricAggregate aggregate)
        {
            if (aggregate.Value is null)
            {
                Complete = false;
                return;
            }
            Value = Value is { } current ? SafeAdd(current, aggregate.Value.Value) : aggregate.Value;
            if (aggregate.Quality == MetricQuality.Estimated) Estimated = true;
            if (aggregate.Completeness != UsageAggregation.Complete) Complete = false;
        }

        public static long SafeAdd(long left, long right)
        {
            if (right > 0 && left > long.MaxValue - right) return long.MaxValue;
            if (right < 0 && left < long.MinValue - right) return long.MinValue;
            return left + right;
        }

        public UsageMetricSummary ToView() => new()
        {
            Value = Value,
            Quality = Value is null ? "unknown" : Estimated ? "estimated" : "reported",
            Completeness = Value is null ? "unknown" : Complete ? "complete" : "partial"
        };
    }
}
