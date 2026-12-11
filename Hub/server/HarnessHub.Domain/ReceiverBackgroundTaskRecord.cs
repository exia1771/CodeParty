namespace HarnessHub.Domain;

/// <summary>
/// One background task (sub-agent / background command) a route's receiver reported
/// (docs/contracts/receiver-background-tasks.md §4): desktop-only history, one row per
/// (project, membership, branch, session_key, task_id). Rows outlive the snapshot that carried them.
/// </summary>
public sealed class ReceiverBackgroundTaskRecord
{
    private ReceiverBackgroundTaskRecord() { }

    public long Id { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid AgentId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid BranchId { get; private set; }
    public string SessionKey { get; private set; } = string.Empty;
    public string TaskId { get; private set; } = string.Empty;
    public Guid ConnectorId { get; private set; }
    public Guid ReceiverInstanceId { get; private set; }
    public long Generation { get; private set; }
    public string Kind { get; private set; } = string.Empty;
    public string Status { get; private set; } = string.Empty;
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }
    public string TaskJson { get; private set; } = "{}";
    public Guid? SourceEventId { get; private set; }

    public void BindSource(Guid sourceEventId) => SourceEventId ??= sourceEventId;

    public static ReceiverBackgroundTaskRecord Create(Guid projectId, Guid agentId, Guid membershipId, Guid branchId,
        string sessionKey, string taskId) => new()
    {
        ProjectId = projectId, AgentId = agentId, MembershipId = membershipId, BranchId = branchId,
        SessionKey = sessionKey, TaskId = taskId
    };

    /// <summary>Full replacement with the latest reported state and the stream that reported it.</summary>
    public void Replace(Guid connectorId, Guid receiverInstanceId, long generation, string kind, string status,
        DateTimeOffset startedAt, DateTimeOffset updatedAt, string taskJson, DateTimeOffset receivedAt)
    {
        ConnectorId = connectorId;
        ReceiverInstanceId = receiverInstanceId;
        Generation = generation;
        Kind = kind;
        Status = status;
        StartedAt = startedAt;
        UpdatedAt = updatedAt;
        TaskJson = taskJson;
        ReceivedAt = receivedAt;
    }
}
