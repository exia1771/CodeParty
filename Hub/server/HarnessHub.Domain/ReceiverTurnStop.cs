namespace HarnessHub.Domain;

/// <summary>Durable desktop intent and truthful receipt for precisely one receiver prompt attempt.</summary>
public sealed class ReceiverTurnStop
{
    private ReceiverTurnStop() { }
    public long Id { get; private set; }
    public Guid RequestId { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid ConnectorId { get; private set; }
    public Guid ReceiverInstanceId { get; private set; }
    public long Generation { get; private set; }
    public Guid ExecutionId { get; private set; }
    public string ActionId { get; private set; } = string.Empty;
    public string State { get; private set; } = "requested";
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public string? ErrorCode { get; private set; }
    /// <summary>branch-sessions.md §8: the branch session of the stopped turn; null = the route's base session.</summary>
    public Guid? BranchId { get; private set; }

    public static ReceiverTurnStop Create(Guid projectId, Guid membershipId, Guid connectorId,
        Guid receiverInstanceId, long generation, Guid executionId, string actionId, DateTimeOffset at, Guid? branchId = null) => new()
    {
        RequestId = Guid.NewGuid(), ProjectId = projectId, MembershipId = membershipId,
        ConnectorId = connectorId, ReceiverInstanceId = receiverInstanceId, Generation = generation,
        ExecutionId = executionId, ActionId = actionId, RequestedAt = at, BranchId = branchId
    };

    public void Complete(string state, string? errorCode, DateTimeOffset at)
    {
        if (State != "requested") return;
        State = state;
        ErrorCode = errorCode;
        CompletedAt = at;
    }
}
