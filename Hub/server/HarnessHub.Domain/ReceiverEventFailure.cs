namespace HarnessHub.Domain;

/// <summary>A terminal pre-submission failure and at most one explicit redelivery of that event.</summary>
public sealed class ReceiverEventFailure
{
    private ReceiverEventFailure() { }
    public Guid FailureId { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid ConnectorId { get; private set; }
    public Guid ReceiverInstanceId { get; private set; }
    public Guid EventId { get; private set; }
    public Guid BranchId { get; private set; }
    public long Generation { get; private set; }
    public string ErrorCode { get; private set; } = string.Empty;
    public int Attempts { get; private set; }
    public DateTimeOffset FailedAt { get; private set; }
    public Guid? RetryEventId { get; private set; }
    public DateTimeOffset? RetriedAt { get; private set; }

    public static ReceiverEventFailure Create(Guid projectId, Guid membershipId, Guid connectorId, Guid instanceId,
        Guid eventId, Guid branchId, long generation, string errorCode, int attempts, DateTimeOffset failedAt) => new()
        {
            FailureId = Guid.NewGuid(), ProjectId = projectId, MembershipId = membershipId, ConnectorId = connectorId,
            ReceiverInstanceId = instanceId, EventId = eventId, BranchId = branchId, Generation = generation,
            ErrorCode = errorCode, Attempts = attempts, FailedAt = failedAt
        };

    public void Retried(Guid eventId, DateTimeOffset at)
    {
        if (RetryEventId is not null) throw new InvalidOperationException("This event has already been redelivered.");
        RetryEventId = eventId;
        RetriedAt = at;
    }
}
