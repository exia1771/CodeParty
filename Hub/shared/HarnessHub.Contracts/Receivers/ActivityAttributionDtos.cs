namespace HarnessHub.Contracts.Receivers;

/// <summary>Display-only proof of the delivered action. A logical turn is scoped by branch, membership and action.</summary>
public sealed record ActivityTurnRef(Guid MembershipId, string ActionId);

public sealed record ActivityBackgroundRef(Guid MembershipId, string SessionKey, string TaskId);

public sealed record ActivityBackgroundSource(string TaskId, Guid SourceEventId);

public sealed record ActivityAttributionQuery
{
    public const int MaxReferencesPerKind = 200;
    public IReadOnlyList<ActivityTurnRef> Turns { get; init; } = [];
    public IReadOnlyList<Guid> MessageIds { get; init; } = [];
    public IReadOnlyList<string> ActivityIds { get; init; } = [];
    public IReadOnlyList<ActivityBackgroundRef> BackgroundTasks { get; init; } = [];
}

/// <summary>SourceMessageId names the directly delivered message (or the answered card).
/// AnchorMessageId is an independently verified visible user message; null is unknown.</summary>
public sealed record ActivityTurnAttribution(Guid MembershipId, Guid AgentId, string ActionId, Guid SourceEventId,
    Guid? SourceMessageId, Guid? AnchorMessageId);

public sealed record ActivityMessageAttribution(Guid MessageId, ActivityTurnAttribution Attribution);
public sealed record ActivityItemAttribution(string ActivityId, ActivityTurnAttribution Attribution);
public sealed record ActivityBackgroundAttribution(ActivityBackgroundRef BackgroundTask, ActivityTurnAttribution Attribution);

/// <summary>Only proven links appear. Omitted entries are unknown, not evidence of no activity.</summary>
public sealed record ActivityAttributionPage(Guid ProjectId, Guid BranchId,
    IReadOnlyList<ActivityTurnAttribution> Turns, IReadOnlyList<ActivityMessageAttribution> Messages,
    IReadOnlyList<ActivityItemAttribution> Activities, IReadOnlyList<ActivityBackgroundAttribution> BackgroundTasks);
