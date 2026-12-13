using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

public sealed record ChatActivitySnapshotQuery
{
    public const int MaxReferences = 200;
    public const int MaxPageSize = 200;
    public const int MaxUsageSamplesPerTurn = 100;

    public bool IncludeHistory { get; init; } = true;
    public long? BeforeSequence { get; init; }
    public long? AfterSequence { get; init; }
    public int Limit { get; init; } = 100;
    public IReadOnlyList<ActivityTurnRef> Turns { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeContext { get; init; }
}

/// <summary>One actual observed plan version in this logical action. Null entries mean details were not recorded.</summary>
public sealed record ChatActivityPlanSnapshot(string ActivityId, Guid? SessionTaskId, DateTimeOffset? PlanUpdatedAt,
    int? StepsTotal, int? StepsCompleted, int? StepsInProgress, IReadOnlyList<ReceiverWorkPlanEntry>? Entries);

/// <summary>One completed native turn from the existing usage ledger, not a session or logical-action total.</summary>
public sealed record ChatActivityUsageView(string EntryId, DateTimeOffset? OccurredAt, DateTimeOffset ObservedAt,
    ReceiverUsageModel? Model, ReceiverRuntimeUsage Usage, long? TurnDurationMs,
    ReceiverOutputThroughput? OutputThroughput, ReceiverCostEstimate? Cost);

/// <summary>Accepted user steering input for display only. It does not change delivery attribution.</summary>
public sealed record ChatActivityDisplayAnchor(Guid MessageId, DateTimeOffset ReceivedAt);

/// <summary>Historical observation only. LastExecution is not live or a stop capability. LastOutcome is independently observed.</summary>
public sealed record ChatActivitySnapshotView
{
    public required ActivityTurnAttribution Attribution { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatActivityDisplayAnchor? DisplayAnchor { get; init; }
    /// <summary>Verified steering inputs in receipt order, including the latest. Older gateways omit this field.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ChatActivityDisplayAnchor>? DisplayAnchors { get; init; }
    public long? Sequence { get; init; }
    public DateTimeOffset? FirstStartedAt { get; init; }
    public DateTimeOffset? ObservedAt { get; init; }
    public ReceiverActiveTurn? LastExecution { get; init; }
    public ReceiverOutcome? LastOutcome { get; init; }
    public ChatActivityPlanSnapshot? Plan { get; init; }
    /// <summary>Last context observation recorded for this action while its execution was active.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReceiverRuntimeContext? Context { get; init; }
    public IReadOnlyList<ChatActivityUsageView> Usage { get; init; } = [];
    public bool UsageHasMore { get; init; }
}

/// <summary>Cursors cover enumerated turn observations only, not explicitly requested details.</summary>
public sealed record ChatActivitySnapshotPage(Guid ProjectId, Guid BranchId, IReadOnlyList<ChatActivitySnapshotView> Items,
    bool HasMore, long LatestSequence, long? NextSequence = null, string Coverage = "partial");
