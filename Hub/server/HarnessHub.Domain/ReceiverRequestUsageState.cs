namespace HarnessHub.Domain;

/// <summary>Request-only view ledger. Parent is an already authenticated completed turn.</summary>
public sealed class ReceiverRequestUsageState
{
    private ReceiverRequestUsageState() { }

    public Guid ConnectorId { get; private set; }
    public string RequestId { get; private set; } = "";
    public string EntryId { get; private set; } = "";
    public string RequestKey { get; private set; } = "";
    public string Source { get; private set; } = "";
    public long Revision { get; private set; }
    public string EntryJson { get; private set; } = "";

    public static ReceiverRequestUsageState Create(Guid connectorId, string requestId, string entryId,
        string requestKey, string source, long revision, string entryJson) => new()
    {
        ConnectorId = connectorId, RequestId = requestId, EntryId = entryId, RequestKey = requestKey,
        Source = source, Revision = revision, EntryJson = entryJson
    };

    public void Update(long revision, string entryJson)
    {
        Revision = revision;
        EntryJson = entryJson;
    }
}
