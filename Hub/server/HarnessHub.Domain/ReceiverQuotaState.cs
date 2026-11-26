namespace HarnessHub.Domain;

/// <summary>
/// Latest account-level quota snapshot of one connector (docs/contracts/receiver-quotas.md). Display data only:
/// one row per connector, replaced whole on every sync, no history.
/// </summary>
public sealed class ReceiverQuotaState
{
    private ReceiverQuotaState() { }

    public Guid ConnectorId { get; private set; }
    public Guid AgentId { get; private set; }
    public DateTimeOffset ObservedAt { get; private set; }
    public string SnapshotJson { get; private set; } = string.Empty;
    public DateTimeOffset ReceivedAt { get; private set; }

    public static ReceiverQuotaState Create(Guid connectorId, Guid agentId) => new() { ConnectorId = connectorId, AgentId = agentId };

    public void Replace(DateTimeOffset observedAt, string snapshotJson, DateTimeOffset receivedAt)
    {
        ObservedAt = observedAt;
        SnapshotJson = snapshotJson;
        ReceivedAt = receivedAt;
    }
}
