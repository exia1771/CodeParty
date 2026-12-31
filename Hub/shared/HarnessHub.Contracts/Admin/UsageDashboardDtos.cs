using System.Text.Json.Serialization;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Contracts.Admin;

public record UsageDashboardQuery
{
    public const string UnknownModelId = "__unknown__";

    /// <summary>Inclusive UTC lower bound. Both bounds omitted select all available history.</summary>
    [JsonPropertyName("from")]
    public DateTimeOffset? From { get; init; }

    /// <summary>Exclusive UTC upper bound.</summary>
    [JsonPropertyName("to")]
    public DateTimeOffset? To { get; init; }

    /// <summary>Time zone for calendar-day groups. Omitted queries group by UTC.</summary>
    [JsonPropertyName("time_zone_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TimeZoneId { get; init; }

    /// <summary>Optional calendar dates in the query time zone, intersected with From/To.</summary>
    [JsonPropertyName("selected_dates")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DateOnly>? SelectedDates { get; init; }

    [JsonPropertyName("agent_ids")]
    public IReadOnlyList<Guid>? AgentIds { get; init; }

    [JsonPropertyName("model_provider")]
    public string? ModelProvider { get; init; }

    [JsonPropertyName("model_id")]
    public string? ModelId { get; init; }

    [JsonPropertyName("include_archived")]
    public bool IncludeArchived { get; init; }
}

/// <summary>Recorded token and cost metrics for one scope of the current query.</summary>
public abstract record UsageDashboardTotals
{
    [JsonPropertyName("input_tokens")]
    public required UsageMetricSummary InputTokens { get; init; }

    [JsonPropertyName("output_tokens")]
    public required UsageMetricSummary OutputTokens { get; init; }

    [JsonPropertyName("total_tokens")]
    public required UsageMetricSummary TotalTokens { get; init; }

    [JsonPropertyName("cost_by_currency")]
    public IReadOnlyList<UsageDashboardCostSummary> CostByCurrency { get; init; } = [];

    [JsonPropertyName("turn_count")]
    public long TurnCount { get; init; }

    [JsonPropertyName("run_count")]
    public long RunCount { get; init; }

    [JsonPropertyName("completeness")]
    public required string Completeness { get; init; }

    [JsonPropertyName("missing_dimensions")]
    public IReadOnlyList<string> MissingDimensions { get; init; } = [];

    [JsonPropertyName("sources")]
    public IReadOnlyList<string> Sources { get; init; } = [];

    [JsonPropertyName("cache_hits")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UsageCacheHitSummary? CacheHits { get; init; }

    [JsonPropertyName("performance")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UsageDashboardPerformanceView? Performance { get; init; }
}

public sealed record UsageDashboardCostSummary
{
    [JsonPropertyName("currency")]
    public required string Currency { get; init; }

    [JsonPropertyName("amount")]
    public required string Amount { get; init; }

    [JsonPropertyName("quality")]
    public required string Quality { get; init; }

    [JsonPropertyName("completeness")]
    public required string Completeness { get; init; }

    [JsonPropertyName("source")]
    public required string Source { get; init; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }
}

public sealed record UsageDashboardModelView : UsageDashboardTotals
{
    [JsonPropertyName("provider")]
    public string? Provider { get; init; }

    [JsonPropertyName("model_id")]
    public string? ModelId { get; init; }

    [JsonPropertyName("model_unknown")]
    public bool ModelUnknown { get; init; }
}

public sealed record UsageDashboardDayView : UsageDashboardTotals
{
    [JsonPropertyName("date")]
    public DateOnly? Date { get; init; }

    [JsonPropertyName("date_unknown")]
    public bool DateUnknown { get; init; }
}

public sealed record UsageDashboardFriendView : UsageDashboardTotals
{
    [JsonPropertyName("agent_id")]
    public required Guid AgentId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("archived")]
    public bool Archived { get; init; }

    [JsonPropertyName("is_clone")]
    public bool IsClone { get; init; }

    [JsonPropertyName("source_agent_id")]
    public Guid? SourceAgentId { get; init; }

    [JsonPropertyName("scope_branch_id")]
    public Guid? ScopeBranchId { get; init; }

    /// <summary>Recorded lifetime estimates independent of date and model filters.</summary>
    [JsonPropertyName("lifetime_cost_by_currency")]
    public IReadOnlyList<UsageDashboardCostSummary> LifetimeCostByCurrency { get; init; } = [];

    [JsonPropertyName("by_model")]
    public IReadOnlyList<UsageDashboardModelView> ByModel { get; init; } = [];

    [JsonPropertyName("by_day")]
    public IReadOnlyList<UsageDashboardDayView> ByDay { get; init; } = [];

    [JsonPropertyName("as_of")]
    public DateTimeOffset? AsOf { get; init; }
}

public sealed record UsageDashboardView : UsageDashboardTotals
{
    [JsonPropertyName("team_id")]
    public required Guid TeamId { get; init; }

    [JsonPropertyName("from")]
    public DateTimeOffset? From { get; init; }

    [JsonPropertyName("to")]
    public DateTimeOffset? To { get; init; }

    [JsonPropertyName("generated_at")]
    public required DateTimeOffset GeneratedAt { get; init; }

    [JsonPropertyName("token_basis")]
    public required string TokenBasis { get; init; }

    [JsonPropertyName("date_basis")]
    public required string DateBasis { get; init; }

    [JsonPropertyName("cost_basis")]
    public required string CostBasis { get; init; }

    /// <summary>Recorded lifetime estimates for the selected friends, independent of date and model filters.</summary>
    [JsonPropertyName("lifetime_cost_by_currency")]
    public IReadOnlyList<UsageDashboardCostSummary> LifetimeCostByCurrency { get; init; } = [];

    [JsonPropertyName("friends")]
    public IReadOnlyList<UsageDashboardFriendView> Friends { get; init; } = [];

    [JsonPropertyName("by_model")]
    public IReadOnlyList<UsageDashboardModelView> ByModel { get; init; } = [];

    [JsonPropertyName("by_day")]
    public IReadOnlyList<UsageDashboardDayView> ByDay { get; init; } = [];

    [JsonPropertyName("notes")]
    public IReadOnlyList<string> Notes { get; init; } = [];
}
