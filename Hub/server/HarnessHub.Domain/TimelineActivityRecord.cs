namespace HarnessHub.Domain;

/// <summary>One immutable, desktop-only observation of a bounded activity summary or verified checklist. No raw tool or thought payload.</summary>
public sealed class TimelineActivityRecord
{
    public long Id { get; private set; }
    public Guid ProjectId { get; init; }
    public Guid AgentId { get; init; }
    public Guid MembershipId { get; init; }
    public Guid BranchId { get; init; }
    public Guid ConnectorId { get; init; }
    public string SessionKey { get; init; } = string.Empty;
    public string ActivityId { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Subtype { get; init; } = string.Empty;
    public string? Summary { get; init; }
    /// <summary>Bounded, Receiver-redacted command for desktop member history only.</summary>
    public string? CommandPreview { get; init; }
    public string Status { get; init; } = string.Empty;
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public DateTimeOffset ObservedAt { get; init; }
    public long? DurationMs { get; init; }
    public string TimeSource { get; init; } = string.Empty;
    public Guid? SessionTaskId { get; init; }
    public string? PlanEntryId { get; init; }
    public string? TurnKey { get; init; }
    public Guid? SourceEventId { get; init; }
    /// <summary>Only the validated plan entries of this observed version; no tools, thought text or raw prompts.</summary>
    public string? PlanEntriesJson { get; init; }
    public int? StepsTotal { get; init; }
    public int? StepsCompleted { get; init; }
    public int? StepsInProgress { get; init; }
    public DateTimeOffset? PlanUpdatedAt { get; init; }
    /// <summary>The project event cursor at first observation, only a history-clear visibility fence; not a causal anchor.</summary>
    public long FirstObservedEventSeq { get; init; }
}
