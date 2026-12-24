using System.Text.Json.Serialization;
using HarnessHub.Contracts.Queries;

namespace HarnessHub.Contracts.Admin;

public sealed record BranchUsageView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("history_cleared_after_seq")]
    public required long HistoryClearedAfterSeq { get; init; }

    [JsonPropertyName("turn_count")]
    public required long TurnCount { get; init; }

    [JsonPropertyName("input_tokens")]
    public required UsageMetricSummary InputTokens { get; init; }

    [JsonPropertyName("output_tokens")]
    public required UsageMetricSummary OutputTokens { get; init; }

    [JsonPropertyName("cost_by_currency")]
    public required IReadOnlyList<UsageDashboardCostSummary> CostByCurrency { get; init; }

    [JsonPropertyName("cost_completeness")]
    public required string CostCompleteness { get; init; }
}
