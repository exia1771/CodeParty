namespace HarnessHub.Domain;

public enum TaskState
{
    Pending,
    Ready,
    Running,
    Waiting,
    InReview,
    Blocked,
    Completed,
    Failed,
    Canceled
}

public enum RunState
{
    Accepted,
    Running,
    CancelRequested,
    Succeeded,
    Failed,
    Interrupted,
    Unknown
}

public enum WaitStatus
{
    Pending,
    Answered,
    Canceled
}

public enum HandoffState
{
    Pending,
    Accepted,
    Rejected,
    Canceled
}

public enum ReviewState
{
    Pending,
    Approved,
    ChangesRequested,
    Superseded
}

public enum ReviewVerdict
{
    Approve,
    RequestChanges
}

public enum SpanKind
{
    Root,
    SubAgent
}

public enum ConfirmationSource
{
    Harness,
    User
}

public static class DomainEnumText
{
    public static string ToWire(TaskState value) => value switch
    {
        TaskState.Pending => "pending",
        TaskState.Ready => "ready",
        TaskState.Running => "running",
        TaskState.Waiting => "waiting",
        TaskState.InReview => "in_review",
        TaskState.Blocked => "blocked",
        TaskState.Completed => "completed",
        TaskState.Failed => "failed",
        TaskState.Canceled => "canceled",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static string ToWire(RunState value) => value switch
    {
        RunState.Accepted => "accepted",
        RunState.Running => "running",
        RunState.CancelRequested => "cancel_requested",
        RunState.Succeeded => "succeeded",
        RunState.Failed => "failed",
        RunState.Interrupted => "interrupted",
        RunState.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static string ToWire(WaitStatus value) => value switch
    {
        WaitStatus.Pending => "pending",
        WaitStatus.Answered => "answered",
        WaitStatus.Canceled => "canceled",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static string ToWire(HandoffState value) => value switch
    {
        HandoffState.Pending => "pending",
        HandoffState.Accepted => "accepted",
        HandoffState.Rejected => "rejected",
        HandoffState.Canceled => "canceled",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static string ToWire(ReviewState value) => value switch
    {
        ReviewState.Pending => "pending",
        ReviewState.Approved => "approved",
        ReviewState.ChangesRequested => "changes_requested",
        ReviewState.Superseded => "superseded",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static string ToWire(ReviewVerdict value) => value switch
    {
        ReviewVerdict.Approve => "approve",
        ReviewVerdict.RequestChanges => "request_changes",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };

    public static string ToWire(SpanKind value) => value switch
    {
        SpanKind.Root => "root",
        SpanKind.SubAgent => "sub_agent",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };
}

/// <summary>Task states that still participate in business work and cancellation propagation.</summary>
public static class TaskStateRules
{
    public static bool IsTerminal(TaskState state) => state is TaskState.Completed or TaskState.Canceled;

    public static bool IsActive(TaskState state) => state is TaskState.Running or TaskState.Waiting;

    public static bool CanBeClaimed(TaskState state) => state == TaskState.Ready;

    public static bool CanWait(TaskState state) => state is TaskState.Running or TaskState.Waiting;

    public static bool CanRetry(TaskState state) => state is TaskState.Failed or TaskState.Blocked;

    public static bool CanAdopt(TaskState state) => state is TaskState.Pending or TaskState.Ready or TaskState.Blocked;

    public static bool CanSubmitArtifact(TaskState state) => state is TaskState.Running or TaskState.Waiting or TaskState.Blocked or TaskState.Ready or TaskState.Pending;

    public static bool CanRequestReview(TaskState state) => state == TaskState.Ready;
}

public static class RunStateRules
{
    public static bool IsActive(RunState state) => state is RunState.Accepted or RunState.Running or RunState.CancelRequested or RunState.Unknown;

    public static bool HoldsResource(RunState state) => IsActive(state);

    public static bool CanStart(RunState state) => state == RunState.Accepted;

    public static bool CanFinish(RunState state) => state is RunState.Accepted or RunState.Running or RunState.CancelRequested or RunState.Unknown;

    public static bool CanMarkUnknown(RunState state) => state is RunState.Accepted or RunState.Running or RunState.CancelRequested;
}
