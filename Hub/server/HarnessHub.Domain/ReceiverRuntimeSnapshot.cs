namespace HarnessHub.Domain;

/// <summary>The last reported runtime summary of one native session binding, independent of its live lease.</summary>
public sealed class ReceiverRuntimeSnapshot
{
    private ReceiverRuntimeSnapshot() { }

    public Guid ProjectId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid BranchId { get; private set; }
    public Guid ConnectorId { get; private set; }
    public long Generation { get; private set; }
    /// <summary>The session request, or the receiver selection revision for a generation-zero binding.</summary>
    public string SessionKey { get; private set; } = string.Empty;
    public DateTimeOffset ObservedAt { get; private set; }
    public string RuntimeJson { get; private set; } = string.Empty;

    public static ReceiverRuntimeSnapshot Create(Guid projectId, Guid membershipId, Guid branchId, Guid connectorId,
        long generation, string sessionKey, DateTimeOffset observedAt, string runtimeJson) => new()
    {
        ProjectId = projectId, MembershipId = membershipId, BranchId = branchId, ConnectorId = connectorId,
        Generation = generation, SessionKey = sessionKey, ObservedAt = observedAt, RuntimeJson = runtimeJson
    };

    public void Record(DateTimeOffset observedAt, string runtimeJson)
    {
        if (observedAt < ObservedAt) return;
        ObservedAt = observedAt;
        RuntimeJson = runtimeJson;
    }
}
