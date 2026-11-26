namespace HarnessHub.Domain;

/// <summary>
/// Cooperative per-connector lease for an external receiver (docs/contracts/acp-participation.md §5.3).
/// It only orders reports; it never gates inbox reads or MCP writes.
/// </summary>
public sealed class ReceiverLease
{
    private ReceiverLease()
    {
    }

    public Guid ConnectorId { get; private set; }

    public Guid InstallationId { get; private set; }

    public Guid ReceiverInstanceId { get; private set; }

    public DateTimeOffset InstanceStartedAt { get; private set; }

    /// <summary>Highest seq accepted from the current instance across report and renew.</summary>
    public long MaxSeq { get; private set; }

    public DateTimeOffset LeaseExpiresAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static ReceiverLease Create(Guid connectorId) => new() { ConnectorId = connectorId };

    public bool IsHeldBy(Guid receiverInstanceId, DateTimeOffset at) =>
        ReceiverInstanceId == receiverInstanceId && at < LeaseExpiresAt;

    /// <summary>Takes the lease for a new instance (seq restarts) or keeps it for the current one.</summary>
    public void Accept(
        Guid installationId,
        Guid receiverInstanceId,
        DateTimeOffset instanceStartedAt,
        long seq,
        TimeSpan ttl,
        DateTimeOffset at)
    {
        if (ReceiverInstanceId != receiverInstanceId)
        {
            InstallationId = installationId;
            ReceiverInstanceId = receiverInstanceId;
            InstanceStartedAt = instanceStartedAt;
        }

        MaxSeq = seq;
        LeaseExpiresAt = at + ttl;
        UpdatedAt = at;
    }
}

/// <summary>
/// The current state of one receiver route (project + membership). One row per route, overwritten;
/// the validated public state is stored as server-serialized JSON with no free text.
/// </summary>
public sealed class ReceiverReport
{
    private ReceiverReport()
    {
    }

    public Guid Id { get; private set; }

    public Guid ProjectId { get; private set; }

    public Guid AgentId { get; private set; }

    public Guid MembershipId { get; private set; }

    public Guid ConnectorId { get; private set; }

    public Guid InstallationId { get; private set; }

    public Guid ReceiverInstanceId { get; private set; }

    public DateTimeOffset InstanceStartedAt { get; private set; }

    public long Seq { get; private set; }

    public string Session { get; private set; } = string.Empty;

    public string Activity { get; private set; } = string.Empty;

    public string StateJson { get; private set; } = "{}";

    public DateTimeOffset ReportedAt { get; private set; }

    /// <summary>Lease expiry as of this report; the live lease wins while this instance holds it.</summary>
    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset? StoppedAt { get; private set; }

    /// <summary>
    /// Latest accepted chat-level runtime of this route (acp-participation §15.1), server-serialized;
    /// display data only, never part of usage totals. Null when none was reported.
    /// </summary>
    public string? RuntimeJson { get; private set; }

    /// <summary>observed_at of <see cref="RuntimeJson"/>; an older runtime is dropped.</summary>
    public DateTimeOffset? RuntimeObservedAt { get; private set; }

    public static ReceiverReport Create(Guid id, Guid projectId, Guid agentId, Guid membershipId) => new()
    {
        Id = id,
        ProjectId = projectId,
        AgentId = agentId,
        MembershipId = membershipId
    };

    public void Update(
        Guid connectorId,
        Guid installationId,
        Guid receiverInstanceId,
        DateTimeOffset instanceStartedAt,
        long seq,
        string session,
        string activity,
        string stateJson,
        DateTimeOffset expiresAt,
        DateTimeOffset at)
    {
        // Runtime describes the native session observed by this receiver instance.
        if (ConnectorId != connectorId || ReceiverInstanceId != receiverInstanceId)
        {
            ClearRuntime();
        }

        ConnectorId = connectorId;
        InstallationId = installationId;
        ReceiverInstanceId = receiverInstanceId;
        InstanceStartedAt = instanceStartedAt;
        Seq = seq;
        Session = session;
        Activity = activity;
        StateJson = stateJson;
        ExpiresAt = expiresAt;
        ReportedAt = at;
        StoppedAt = null;
    }

    public void Renew(DateTimeOffset expiresAt)
    {
        ExpiresAt = expiresAt;
    }

    public void Stop(DateTimeOffset at)
    {
        StoppedAt ??= at;
    }

    /// <summary>Overwrites the runtime unless it was observed before the stored one; returns whether it was taken.</summary>
    public bool RecordRuntime(string runtimeJson, DateTimeOffset observedAt)
    {
        if (RuntimeObservedAt is not null && observedAt < RuntimeObservedAt.Value)
        {
            return false;
        }

        RuntimeJson = runtimeJson;
        RuntimeObservedAt = observedAt;
        return true;
    }

    public void ClearRuntime()
    {
        RuntimeJson = null;
        RuntimeObservedAt = null;
    }
}

/// <summary>
/// One turn's thinking text under the turn's first public reply (acp-participation §15.2).
/// Desktop display data only: never returned over HTTP / MCP, never logged.
/// </summary>
public sealed class MessageThought
{
    private MessageThought()
    {
    }

    public Guid MessageId { get; private set; }

    public Guid ProjectId { get; private set; }

    public Guid AgentId { get; private set; }

    public string Text { get; private set; } = string.Empty;

    public int ChunkCount { get; private set; }

    public bool Truncated { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static MessageThought Create(
        Guid messageId,
        Guid projectId,
        Guid agentId,
        string text,
        int chunkCount,
        bool truncated,
        DateTimeOffset at) => new()
    {
        MessageId = messageId,
        ProjectId = projectId,
        AgentId = agentId,
        Text = text,
        ChunkCount = chunkCount,
        Truncated = truncated,
        CreatedAt = at,
        UpdatedAt = at
    };

    /// <summary>The same action submitted again replaces the earlier text.</summary>
    public void Replace(string text, int chunkCount, bool truncated, DateTimeOffset at)
    {
        Text = text;
        ChunkCount = chunkCount;
        Truncated = truncated;
        UpdatedAt = at;
    }
}

/// <summary>Single row identifying this data directory to receivers (meta hub_instance_id).</summary>
public sealed class HubInstance
{
    private HubInstance()
    {
    }

    public int Id { get; private set; }

    public Guid InstanceId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static HubInstance Create(Guid instanceId, DateTimeOffset at) => new()
    {
        Id = 1,
        InstanceId = instanceId,
        CreatedAt = at
    };
}
