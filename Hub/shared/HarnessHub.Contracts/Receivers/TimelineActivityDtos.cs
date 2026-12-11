using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Desktop-only, immutable activity observations. Not chat messages or model context.</summary>
public static class TimelineActivityLimits
{
    public const int MaxAttributions = 256;
    public const int MaxToolsPerSync = 256;
    public const int RetainedVersionsPerRoute = 2000;
    public const int MaxPageSize = 200;
}

public sealed record TimelineActivityAttribution
{
    public required string ItemId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TurnKey { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Skill { get; init; }
    /// <summary>Source delivery event observed for this exact native turn; opt-in only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SourceEventId { get; init; }
}

/// <summary>Before and after are mutually exclusive, exclusive sequence boundaries.</summary>
public sealed record TimelineActivityQuery(long? BeforeSequence = null, long? AfterSequence = null, int Limit = 100);

public sealed record TimelineActivityPage(Guid ProjectId, Guid BranchId, IReadOnlyList<TimelineActivityView> Items,
    bool HasMore, long LatestSequence, long? NextSequence = null, string Coverage = "partial");

public sealed record TimelineActivityView
{
    public required long Sequence { get; init; }
    public required string ActivityId { get; init; }
    public required Guid AgentId { get; init; }
    public required Guid MembershipId { get; init; }
    public required Guid BranchId { get; init; }
    public required string SessionKey { get; init; }
    public required string Kind { get; init; }
    public required string Subtype { get; init; }
    public string? Summary { get; init; }
    public required string Status { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public required DateTimeOffset ObservedAt { get; init; }
    public long? DurationMs { get; init; }
    public required string TimeSource { get; init; }
    public Guid? SessionTaskId { get; init; }
    public string? PlanEntryId { get; init; }
    public string? TurnKey { get; init; }
    public int? StepsTotal { get; init; }
    public int? StepsCompleted { get; init; }
    public int? StepsInProgress { get; init; }
    public DateTimeOffset? PlanUpdatedAt { get; init; }
}
