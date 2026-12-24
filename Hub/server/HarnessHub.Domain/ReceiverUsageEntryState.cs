namespace HarnessHub.Domain;

/// <summary>
/// One immutable, completed native turn reported by a Receiver. Identity is the connector-scoped
/// opaque entry id; native session/turn identifiers never enter the Hub.
/// </summary>
public sealed class ReceiverUsageEntryState
{
    private ReceiverUsageEntryState()
    {
    }

    public Guid ConnectorId { get; private set; }
    public string EntryId { get; private set; } = string.Empty;
    public string SessionKey { get; private set; } = string.Empty;
    public string TurnKey { get; private set; } = string.Empty;
    public Guid AgentId { get; private set; }
    public Guid TeamId { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid MembershipId { get; private set; }
    public Guid? BranchId { get; private set; }
    public string ProjectKind { get; private set; } = "group";

    /// <summary>Hub event that delivered the triggering message; the token consumer is the Receiver.</summary>
    public Guid? SourceEventId { get; private set; }
    public bool ActivitySourceConfirmed { get; private set; }

    public string? TurnSnapshotJson { get; private set; }

    public void ConfirmActivitySource(string? turnSnapshotJson = null)
    {
        ActivitySourceConfirmed = true;
        TurnSnapshotJson = turnSnapshotJson;
    }

    /// <summary>Native turn completion time; null means unknown date attribution.</summary>
    public DateTimeOffset? OccurredAt { get; private set; }

    public DateTimeOffset ObservedAt { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }

    public string? ModelProvider { get; private set; }
    public string? ModelId { get; private set; }

    public string UsageJson { get; private set; } = "{}";
    public string? CostJson { get; private set; }

    /// <summary>Wall-clock duration of this completed turn, including tools and waits.</summary>
    public long? TurnDurationMs { get; private set; }

    /// <summary>Paired throughput sample JSON for this complete turn; null when not reported.</summary>
    public string? OutputThroughputJson { get; private set; }

    /// <summary>membership, inbox_history or historical_message; how the receiver attribution was proved.</summary>
    public string Attribution { get; private set; } = "membership";

    /// <summary>True when a task's Run telemetry already covers this activity; excluded from dashboard token totals.</summary>
    public bool CoveredByRun { get; private set; }

    public static ReceiverUsageEntryState Create(
        Guid connectorId,
        string entryId,
        string sessionKey,
        string turnKey,
        Guid agentId,
        Guid teamId,
        Guid projectId,
        Guid membershipId,
        Guid? branchId,
        string projectKind,
        Guid? sourceEventId,
        DateTimeOffset? occurredAt,
        DateTimeOffset observedAt,
        DateTimeOffset receivedAt,
        string? modelProvider,
        string? modelId,
        string usageJson,
        string? costJson,
        long? turnDurationMs,
        string? outputThroughputJson,
        string attribution,
        bool coveredByRun)
    {
        return new ReceiverUsageEntryState
        {
            ConnectorId = connectorId,
            EntryId = entryId,
            SessionKey = sessionKey,
            TurnKey = turnKey,
            AgentId = agentId,
            TeamId = teamId,
            ProjectId = projectId,
            MembershipId = membershipId,
            BranchId = branchId,
            ProjectKind = projectKind,
            SourceEventId = sourceEventId,
            OccurredAt = occurredAt,
            ObservedAt = observedAt,
            ReceivedAt = receivedAt,
            ModelProvider = modelProvider,
            ModelId = modelId,
            UsageJson = usageJson,
            CostJson = costJson,
            TurnDurationMs = turnDurationMs,
            OutputThroughputJson = outputThroughputJson,
            Attribution = attribution,
            CoveredByRun = coveredByRun
        };
    }
}
