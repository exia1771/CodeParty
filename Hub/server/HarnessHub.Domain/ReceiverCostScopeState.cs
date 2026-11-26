namespace HarnessHub.Domain;

/// <summary>Retained cumulative cost snapshot, independent of project/route/receiver-report lifetime.</summary>
public sealed class ReceiverCostScopeState
{
    private ReceiverCostScopeState() { }
    public Guid ConnectorId { get; private set; }
    public string ScopeId { get; private set; } = string.Empty;
    public Guid AgentId { get; private set; }
    public long Revision { get; private set; }
    public string EstimateJson { get; private set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; private set; }

    public static ReceiverCostScopeState Create(Guid connectorId, string scopeId, Guid agentId) =>
        new() { ConnectorId = connectorId, ScopeId = scopeId, AgentId = agentId };

    public void Update(long revision, string estimateJson, DateTimeOffset at)
    {
        Revision = revision;
        EstimateJson = estimateJson;
        UpdatedAt = at;
    }
}
