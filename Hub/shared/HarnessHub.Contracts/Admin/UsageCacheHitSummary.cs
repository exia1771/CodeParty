using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Admin;

/// <summary>Weighted cache-read ratio over comparable observed records only.</summary>
public sealed record UsageCacheHitSummary
{
    [JsonPropertyName("hit_rate")]
    public double? HitRate { get; init; }
    [JsonPropertyName("input_tokens")]
    public string? InputTokens { get; init; }
    [JsonPropertyName("cached_input_tokens")]
    public string? CachedInputTokens { get; init; }
    [JsonPropertyName("sample_count")]
    public long SampleCount { get; init; }
    [JsonPropertyName("record_count")]
    public long RecordCount { get; init; }
    [JsonPropertyName("estimated_sample_count")]
    public long EstimatedSampleCount { get; init; }
    [JsonPropertyName("quality")]
    public required string Quality { get; init; }
    [JsonPropertyName("completeness")]
    public required string Completeness { get; init; }
    [JsonPropertyName("sources")]
    public IReadOnlyList<string> Sources { get; init; } = [];
    [JsonPropertyName("estimated_sources")]
    public IReadOnlyList<string> EstimatedSources { get; init; } = [];
}
