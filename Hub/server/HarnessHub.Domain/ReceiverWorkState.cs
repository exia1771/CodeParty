namespace HarnessHub.Domain;

/// <summary>
/// The latest receivers.work snapshot of one route (docs/contracts/receiver-work.md §5): desktop-only
/// display data the receiver states about its current native session. One row per (project, membership, branch): conversation-branches.md §8.
/// </summary>
public sealed class ReceiverWorkState
{
    private ReceiverWorkState() { }

    public long Id { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid AgentId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid BranchId { get; private set; }
    public Guid ConnectorId { get; private set; }
    public Guid ReceiverInstanceId { get; private set; }
    public long Generation { get; private set; }
    public string SessionKey { get; private set; } = string.Empty;
    public long Revision { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }
    public string SnapshotJson { get; private set; } = "{}";

    public static ReceiverWorkState Create(Guid projectId, Guid agentId, Guid membershipId, Guid branchId) => new()
    {
        ProjectId = projectId, AgentId = agentId, MembershipId = membershipId, BranchId = branchId
    };

    /// <summary>Whether this row belongs to the same revision stream (receiver instance, generation and native session).</summary>
    public bool SameStream(Guid connectorId, Guid receiverInstanceId, long generation, string sessionKey) =>
        ConnectorId == connectorId && ReceiverInstanceId == receiverInstanceId && Generation == generation &&
        string.Equals(SessionKey, sessionKey, StringComparison.Ordinal);

    public void Replace(Guid connectorId, Guid receiverInstanceId, long generation, string sessionKey, long revision,
        string snapshotJson, DateTimeOffset receivedAt)
    {
        ConnectorId = connectorId;
        ReceiverInstanceId = receiverInstanceId;
        Generation = generation;
        SessionKey = sessionKey;
        Revision = revision;
        SnapshotJson = snapshotJson;
        ReceivedAt = receivedAt;
    }

    /// <summary>Rewrites the stored snapshot only (thinking text cleared); revision and route stay unchanged.</summary>
    public void RewriteSnapshot(string snapshotJson) => SnapshotJson = snapshotJson;
}
