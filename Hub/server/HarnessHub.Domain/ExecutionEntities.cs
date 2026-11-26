namespace HarnessHub.Domain;

public sealed class ExecutionSpan
{
    private ExecutionSpan()
    {
    }

    public Guid Id { get; private set; }

    public Guid RunId { get; private set; }

    public Guid? ParentSpanId { get; private set; }

    public SpanKind Kind { get; private set; }

    public string Label { get; private set; } = string.Empty;

    public string? ExternalReference { get; private set; }

    public long LatestSeq { get; private set; }

    public string? LatestReportJson { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static ExecutionSpan Create(
        Guid id,
        Guid runId,
        Guid? parentSpanId,
        SpanKind kind,
        string label,
        string? externalReference,
        DateTimeOffset createdAt)
    {
        return new ExecutionSpan
        {
            Id = id,
            RunId = runId,
            ParentSpanId = parentSpanId,
            Kind = kind,
            Label = label,
            ExternalReference = externalReference,
            LatestSeq = 0,
            CreatedAt = createdAt
        };
    }

    public void RecordLatest(long seq, string reportJson)
    {
        LatestSeq = seq;
        LatestReportJson = reportJson;
    }
}

public sealed class TelemetryReport
{
    private TelemetryReport()
    {
    }

    public Guid SpanId { get; private set; }

    public long Seq { get; private set; }

    public Guid ReportId { get; private set; }

    public string CanonicalHash { get; private set; } = string.Empty;

    public string ReportJson { get; private set; } = string.Empty;

    public DateTimeOffset ReceivedAt { get; private set; }

    public static TelemetryReport Create(Guid spanId, long seq, Guid reportId, string canonicalHash, string reportJson, DateTimeOffset receivedAt)
    {
        return new TelemetryReport
        {
            SpanId = spanId,
            Seq = seq,
            ReportId = reportId,
            CanonicalHash = canonicalHash,
            ReportJson = reportJson,
            ReceivedAt = receivedAt
        };
    }
}

public sealed class UsageGroup
{
    private UsageGroup()
    {
    }

    public Guid ProjectId { get; private set; }

    public string UsageGroupId { get; private set; } = string.Empty;

    public Guid OwnerSpanId { get; private set; }

    public static UsageGroup Create(Guid projectId, string usageGroupId, Guid ownerSpanId)
    {
        return new UsageGroup
        {
            ProjectId = projectId,
            UsageGroupId = usageGroupId,
            OwnerSpanId = ownerSpanId
        };
    }
}

public sealed class EventRecord
{
    private EventRecord()
    {
    }

    public long Seq { get; private set; }

    public Guid EventId { get; private set; }

    public Guid ProjectId { get; private set; }

    public string Type { get; private set; } = string.Empty;

    public Guid EntityId { get; private set; }

    public int? EntityVersion { get; private set; }

    public string PayloadJson { get; private set; } = "{}";

    public Guid? CausedByCommandId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static EventRecord Create(
        Guid eventId,
        Guid projectId,
        string type,
        Guid entityId,
        int? entityVersion,
        string payloadJson,
        Guid? causedByCommandId,
        DateTimeOffset createdAt)
    {
        return new EventRecord
        {
            EventId = eventId,
            ProjectId = projectId,
            Type = type,
            EntityId = entityId,
            EntityVersion = entityVersion,
            PayloadJson = payloadJson,
            CausedByCommandId = causedByCommandId,
            CreatedAt = createdAt
        };
    }
}

public sealed class InboxEntry
{
    private InboxEntry()
    {
    }

    public Guid Id { get; private set; }

    public Guid RecipientAgentId { get; private set; }

    public long EventSeq { get; private set; }

    /// <summary>Optional delivery-time route for ambient group participation; null for legacy directed entries.</summary>
    public Guid? MembershipId { get; private set; }

    public Guid? ConnectorId { get; private set; }

    public DateTimeOffset? AcknowledgedAt { get; private set; }

    /// <summary>branch-sessions.md §4.4: the branch the event belongs to; null = the route's base session (legacy rows).</summary>
    public Guid? BranchId { get; private set; }

    public static InboxEntry Create(Guid id, Guid recipientAgentId, long eventSeq, Guid? membershipId = null, Guid? connectorId = null,
        Guid? branchId = null)
    {
        return new InboxEntry
        {
            Id = id,
            RecipientAgentId = recipientAgentId,
            EventSeq = eventSeq,
            MembershipId = membershipId,
            ConnectorId = connectorId,
            BranchId = branchId
        };
    }

    public void Acknowledge(DateTimeOffset at)
    {
        AcknowledgedAt ??= at;
    }
}

public sealed class CommandRecord
{
    private CommandRecord()
    {
    }

    public Guid Id { get; private set; }

    public string PrincipalId { get; private set; } = string.Empty;

    public string Operation { get; private set; } = string.Empty;

    public string IdempotencyKey { get; private set; } = string.Empty;

    public string RequestHash { get; private set; } = string.Empty;

    public string ResponseJson { get; private set; } = string.Empty;

    public long EventCursor { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Project scope of the command; null for global commands and rows written before it existed.</summary>
    public Guid? ProjectId { get; private set; }

    /// <summary>Public object the command wrote, for action-output lookups; null when not a listed output.</summary>
    public string? EntityKind { get; private set; }

    public Guid? EntityId { get; private set; }

    public static CommandRecord Create(
        Guid id,
        string principalId,
        string operation,
        string idempotencyKey,
        string requestHash,
        string responseJson,
        long eventCursor,
        DateTimeOffset createdAt,
        Guid? projectId = null,
        string? entityKind = null,
        Guid? entityId = null)
    {
        return new CommandRecord
        {
            Id = id,
            PrincipalId = principalId,
            Operation = operation,
            IdempotencyKey = idempotencyKey,
            RequestHash = requestHash,
            ResponseJson = responseJson,
            EventCursor = eventCursor,
            CreatedAt = createdAt,
            ProjectId = projectId,
            EntityKind = entityKind,
            EntityId = entityId
        };
    }
}

public sealed class ResourceClaim
{
    private ResourceClaim()
    {
    }

    public Guid ProjectId { get; private set; }

    public string ResourceId { get; private set; } = string.Empty;

    public Guid RunId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static ResourceClaim Create(Guid projectId, string resourceId, Guid runId, DateTimeOffset createdAt)
    {
        return new ResourceClaim
        {
            ProjectId = projectId,
            ResourceId = resourceId,
            RunId = runId,
            CreatedAt = createdAt
        };
    }
}
