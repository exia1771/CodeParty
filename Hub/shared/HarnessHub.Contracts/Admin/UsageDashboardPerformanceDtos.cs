using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Admin;

public sealed record UsageDashboardPerformanceView
{
    [JsonPropertyName("average_turn_duration_ms")]
    public double? AverageTurnDurationMs { get; init; }

    [JsonPropertyName("turn_duration_sample_count")]
    public long TurnDurationSampleCount { get; init; }

    [JsonPropertyName("average_run_duration_ms")]
    public double? AverageRunDurationMs { get; init; }

    [JsonPropertyName("run_duration_sample_count")]
    public long RunDurationSampleCount { get; init; }

    [JsonPropertyName("output_throughput")]
    public IReadOnlyList<UsageDashboardThroughputView> OutputThroughput { get; init; } = [];
}

/// <summary>One average over non-overlapping samples that share all three bases.</summary>
public sealed record UsageDashboardThroughputView
{
    [JsonPropertyName("scope")]
    public required string Scope { get; init; }

    [JsonPropertyName("timing_basis")]
    public required string TimingBasis { get; init; }

    [JsonPropertyName("token_basis")]
    public required string TokenBasis { get; init; }

    /// <summary>Sum of the sample tokens divided by the summed sample duration in seconds.</summary>
    [JsonPropertyName("tokens_per_second")]
    public required double TokensPerSecond { get; init; }

    [JsonPropertyName("sample_count")]
    public required long SampleCount { get; init; }

    [JsonPropertyName("quality")]
    public required string Quality { get; init; }
}
