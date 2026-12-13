namespace HarnessHub.Domain;

/// <summary>One explicitly observed logical action in a branch. Not a live execution or permission.</summary>
public sealed class ChatActivityTurnRecord
{
    private ChatActivityTurnRecord() { }

    public long Id { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid BranchId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid AgentId { get; private set; }
    public Guid ConnectorId { get; private set; }
    public Guid SourceEventId { get; private set; }
    public DateTimeOffset? FirstStartedAt { get; private set; }
    public Guid? LastExecutionId { get; private set; }
    public DateTimeOffset? LastExecutionStartedAt { get; private set; }
    public DateTimeOffset? NativeProgressAt { get; private set; }
    public string? LastOutcome { get; private set; }
    public DateTimeOffset? LastOutcomeAt { get; private set; }
    public DateTimeOffset ObservedAt { get; private set; }
    public string? ContextJson { get; private set; }
    public DateTimeOffset? ContextObservedAt { get; private set; }
    public Guid? DisplayAnchorMessageId { get; private set; }
    public DateTimeOffset? DisplayAnchorReceivedAt { get; private set; }
    public string? PreviousDisplayAnchorsJson { get; private set; }

    public void ObserveDisplayAnchors(Guid latestMessageId, DateTimeOffset latestReceivedAt,
        string? previousAnchorsJson, DateTimeOffset observedAt)
    {
        DisplayAnchorMessageId = latestMessageId;
        DisplayAnchorReceivedAt = latestReceivedAt;
        PreviousDisplayAnchorsJson = previousAnchorsJson;
        ObservedAt = observedAt;
    }

    public static ChatActivityTurnRecord Create(Guid projectId, Guid branchId, Guid membershipId,
        Guid agentId, Guid connectorId, Guid sourceEventId, DateTimeOffset observedAt) => new()
    {
        ProjectId = projectId, BranchId = branchId, MembershipId = membershipId, AgentId = agentId,
        ConnectorId = connectorId, SourceEventId = sourceEventId, ObservedAt = observedAt
    };

    public void ObserveExecution(Guid executionId, DateTimeOffset startedAt, DateTimeOffset? nativeProgressAt, DateTimeOffset observedAt)
    {
        FirstStartedAt ??= startedAt;
        if (LastExecutionId != executionId)
        {
            LastExecutionId = executionId;
            LastExecutionStartedAt = startedAt;
            NativeProgressAt = nativeProgressAt;
            ObservedAt = observedAt;
        }
        else if (NativeProgressAt is null && nativeProgressAt is not null)
        {
            NativeProgressAt = nativeProgressAt;
            ObservedAt = observedAt;
        }
    }

    public void ObserveOutcome(string outcome, DateTimeOffset at, DateTimeOffset observedAt)
    {
        if (LastOutcomeAt is not null && at.ToUnixTimeMilliseconds() <= LastOutcomeAt.Value.ToUnixTimeMilliseconds()) return;
        LastOutcome = outcome;
        LastOutcomeAt = at;
        ObservedAt = observedAt;
    }

    public void ObserveContext(string contextJson, DateTimeOffset sampledAt, DateTimeOffset observedAt)
    {
        ContextObservedAt = sampledAt;
        if (string.Equals(ContextJson, contextJson, StringComparison.Ordinal)) return;
        ContextJson = contextJson;
        ObservedAt = observedAt;
    }
}
