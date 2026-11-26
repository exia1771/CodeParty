using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Telemetry;

public enum MetricQuality
{
    [JsonStringEnumMemberName("reported")] Reported,
    [JsonStringEnumMemberName("estimated")] Estimated,
    [JsonStringEnumMemberName("configured")] Configured,
    [JsonStringEnumMemberName("unknown")] Unknown,
    [JsonStringEnumMemberName("unsupported")] Unsupported,
    [JsonStringEnumMemberName("not_applicable")] NotApplicable
}

public enum ModelBasis
{
    [JsonStringEnumMemberName("effective")] Effective,
    [JsonStringEnumMemberName("configured")] Configured,
    [JsonStringEnumMemberName("unknown")] Unknown
}

public enum ReasoningBasis
{
    [JsonStringEnumMemberName("effective")] Effective,
    [JsonStringEnumMemberName("configured")] Configured,
    [JsonStringEnumMemberName("unknown")] Unknown,
    [JsonStringEnumMemberName("unsupported")] Unsupported,
    [JsonStringEnumMemberName("not_applicable")] NotApplicable
}

public enum ActivityState
{
    [JsonStringEnumMemberName("idle")] Idle,
    [JsonStringEnumMemberName("thinking")] Thinking,
    [JsonStringEnumMemberName("planning")] Planning,
    [JsonStringEnumMemberName("working")] Working,
    [JsonStringEnumMemberName("waiting")] Waiting,
    [JsonStringEnumMemberName("reviewing")] Reviewing,
    [JsonStringEnumMemberName("blocked")] Blocked,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("interrupted")] Interrupted,
    [JsonStringEnumMemberName("unknown")] Unknown
}

public enum ContextBasis
{
    [JsonStringEnumMemberName("exact_window")] ExactWindow,
    [JsonStringEnumMemberName("estimated_window")] EstimatedWindow,
    [JsonStringEnumMemberName("unknown")] Unknown
}

public enum UsageCoverage
{
    [JsonStringEnumMemberName("self")] Self,
    [JsonStringEnumMemberName("subtree")] Subtree
}

public enum ChildrenVisibility
{
    [JsonStringEnumMemberName("complete")] Complete,
    [JsonStringEnumMemberName("partial")] Partial,
    [JsonStringEnumMemberName("unknown")] Unknown
}

public sealed record CounterValue
{
    [JsonPropertyName("value")]
    public long? Value { get; init; }

    [JsonPropertyName("quality")]
    public required MetricQuality Quality { get; init; }

    [JsonPropertyName("source")]
    public string? Source { get; init; }
}

public sealed record WindowValue
{
    [JsonPropertyName("value")]
    public long? Value { get; init; }

    [JsonPropertyName("quality")]
    public required MetricQuality Quality { get; init; }

    [JsonPropertyName("source")]
    public string? Source { get; init; }
}

public sealed record RuntimeModel
{
    [JsonPropertyName("provider")]
    public string? Provider { get; init; }

    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; init; }

    [JsonPropertyName("basis")]
    public required ModelBasis Basis { get; init; }

    [JsonPropertyName("source")]
    public string? Source { get; init; }
}

public sealed record RuntimeReasoning
{
    [JsonPropertyName("effort_raw")]
    public string? EffortRaw { get; init; }

    [JsonPropertyName("basis")]
    public required ReasoningBasis Basis { get; init; }

    [JsonPropertyName("source")]
    public string? Source { get; init; }
}

public sealed record RuntimeActivity
{
    [JsonPropertyName("state")]
    public required ActivityState State { get; init; }

    [JsonPropertyName("summary")]
    public string? Summary { get; init; }
}

public sealed record RuntimeContext
{
    [JsonPropertyName("used_tokens")]
    public required CounterValue UsedTokens { get; init; }

    [JsonPropertyName("window_tokens")]
    public required WindowValue WindowTokens { get; init; }

    [JsonPropertyName("basis")]
    public required ContextBasis Basis { get; init; }

    [JsonPropertyName("compaction_count")]
    public long? CompactionCount { get; init; }

    [JsonPropertyName("public_summary")]
    public string? PublicSummary { get; init; }
}

public sealed record RuntimeUsage
{
    [JsonPropertyName("coverage")]
    public required UsageCoverage Coverage { get; init; }

    [JsonPropertyName("input_tokens")]
    public required CounterValue InputTokens { get; init; }

    [JsonPropertyName("output_tokens")]
    public required CounterValue OutputTokens { get; init; }

    [JsonPropertyName("cached_input_tokens")]
    public required CounterValue CachedInputTokens { get; init; }

    [JsonPropertyName("reasoning_output_tokens")]
    public required CounterValue ReasoningOutputTokens { get; init; }
}

public sealed record RuntimeCost
{
    [JsonPropertyName("amount")]
    public string? Amount { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("quality")]
    public required MetricQuality Quality { get; init; }

    [JsonPropertyName("coverage")]
    public required UsageCoverage Coverage { get; init; }

    [JsonPropertyName("basis")]
    public string? Basis { get; init; }

    [JsonPropertyName("source")]
    public string? Source { get; init; }
}

/// <summary>Full snapshot for one execution span. Structure contract: docs/contracts/runtime-report.schema.json.</summary>
public sealed record RuntimeReport
{
    [JsonPropertyName("contract_version")]
    public required string ContractVersion { get; init; }

    [JsonPropertyName("report_id")]
    public required Guid ReportId { get; init; }

    [JsonPropertyName("run_id")]
    public required Guid RunId { get; init; }

    [JsonPropertyName("span_id")]
    public required Guid SpanId { get; init; }

    [JsonPropertyName("seq")]
    public required long Seq { get; init; }

    [JsonPropertyName("observed_at")]
    public required DateTimeOffset ObservedAt { get; init; }

    [JsonPropertyName("usage_group_id")]
    public required string UsageGroupId { get; init; }

    [JsonPropertyName("model")]
    public required RuntimeModel Model { get; init; }

    [JsonPropertyName("reasoning")]
    public required RuntimeReasoning Reasoning { get; init; }

    [JsonPropertyName("activity")]
    public required RuntimeActivity Activity { get; init; }

    [JsonPropertyName("context")]
    public required RuntimeContext Context { get; init; }

    [JsonPropertyName("usage")]
    public required RuntimeUsage Usage { get; init; }

    [JsonPropertyName("cost")]
    public required RuntimeCost Cost { get; init; }

    [JsonPropertyName("children_visibility")]
    public required ChildrenVisibility ChildrenVisibility { get; init; }

    [JsonPropertyName("extensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, JsonElement>? Extensions { get; init; }
}

public sealed record RuntimeReportValidationResult
{
    public required bool IsValid { get; init; }

    public required IReadOnlyList<string> Errors { get; init; }

    public static RuntimeReportValidationResult Valid { get; } = new() { IsValid = true, Errors = Array.Empty<string>() };
}

public interface IRuntimeReportValidator
{
    RuntimeReportValidationResult Validate(RuntimeReport report);
}
