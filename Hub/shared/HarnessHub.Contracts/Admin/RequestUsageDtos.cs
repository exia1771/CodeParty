using System.Text.Json.Serialization;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Contracts.Admin;

public sealed record RequestUsageQuery : UsageDashboardQuery
{
    [JsonPropertyName("offset")]
    public int Offset { get; init; }
    [JsonPropertyName("limit")]
    public int Limit { get; init; } = 100;
}

public sealed record RequestUsageTotals
{
    [JsonPropertyName("cache_hits")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UsageCacheHitSummary? CacheHits { get; init; }

    [JsonPropertyName("request_count")]
    public long RequestCount { get; init; }
    [JsonPropertyName("input_tokens")]
    public required UsageMetricSummary InputTokens { get; init; }
    [JsonPropertyName("output_tokens")]
    public required UsageMetricSummary OutputTokens { get; init; }
    [JsonPropertyName("total_tokens")]
    public required UsageMetricSummary TotalTokens { get; init; }
    [JsonPropertyName("cost_by_currency")]
    public IReadOnlyList<UsageDashboardCostSummary> CostByCurrency { get; init; } = [];
    [JsonPropertyName("average_duration_ms")]
    public double? AverageDurationMs { get; init; }
    [JsonPropertyName("duration_sample_count")]
    public int DurationSampleCount { get; init; }
    [JsonPropertyName("average_ttft_ms")]
    public double? AverageTtftMs { get; init; }
    [JsonPropertyName("ttft_sample_count")]
    public int TtftSampleCount { get; init; }
    [JsonPropertyName("status_counts")]
    public IReadOnlyDictionary<string, int> StatusCounts { get; init; } = new Dictionary<string, int>();
    [JsonPropertyName("http_status_counts")]
    public IReadOnlyDictionary<string, int> HttpStatusCounts { get; init; } = new Dictionary<string, int>();
}

public sealed record RequestUsageGroup
{
    [JsonPropertyName("agent_id")]
    public Guid? AgentId { get; init; }
    [JsonPropertyName("name")]
    public string? Name { get; init; }
    [JsonPropertyName("provider")]
    public string? Provider { get; init; }
    [JsonPropertyName("model_id")]
    public string? ModelId { get; init; }
    [JsonPropertyName("date")]
    public DateOnly? Date { get; init; }
    [JsonPropertyName("totals")]
    public required RequestUsageTotals Totals { get; init; }
}

public sealed record RequestUsageRow
{
    [JsonPropertyName("connector_id")]
    public required Guid ConnectorId { get; init; }
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }
    [JsonPropertyName("source_agent_id")]
    public required Guid SourceAgentId { get; init; }
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }
    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }
    [JsonPropertyName("entry")]
    public required ReceiverRequestUsageEntry Entry { get; init; }
}

public sealed record RequestUsageView
{
    [JsonPropertyName("team_id")]
    public required Guid TeamId { get; init; }
    [JsonPropertyName("generated_at")]
    public required DateTimeOffset GeneratedAt { get; init; }
    /// <summary>Partial observation of requests associated with completed turns; never a complete API inventory.</summary>
    [JsonPropertyName("coverage")]
    public string Coverage { get; init; } = "partial";
    [JsonPropertyName("totals")]
    public required RequestUsageTotals Totals { get; init; }
    [JsonPropertyName("friends")]
    public IReadOnlyList<RequestUsageGroup> Friends { get; init; } = [];
    [JsonPropertyName("by_model")]
    public IReadOnlyList<RequestUsageGroup> ByModel { get; init; } = [];
    [JsonPropertyName("by_day")]
    public IReadOnlyList<RequestUsageGroup> ByDay { get; init; } = [];
    [JsonPropertyName("rows")]
    public IReadOnlyList<RequestUsageRow> Rows { get; init; } = [];
    [JsonPropertyName("offset")]
    public int Offset { get; init; }
    [JsonPropertyName("limit")]
    public int Limit { get; init; }
    [JsonPropertyName("unknown_dates_excluded")]
    public int UnknownDatesExcluded { get; init; }
}
