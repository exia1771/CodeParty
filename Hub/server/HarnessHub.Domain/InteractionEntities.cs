namespace HarnessHub.Domain;

/// <summary>
/// A question or approval a Harness raised in a group. The single source of truth for its
/// answer and for what the requesting connector reported after the answer; the chat message
/// only places it in the timeline.
/// </summary>
public sealed class Interaction
{
    private Interaction()
    {
    }

    public Guid Id { get; private set; }

    public Guid ProjectId { get; private set; }

    public Guid MessageId { get; private set; }

    public Guid RequesterAgentId { get; private set; }

    public Guid RequesterConnectorId { get; private set; }

    /// <summary>Membership generation at creation; a re-invite makes the request stale.</summary>
    public Guid MembershipId { get; private set; }

    public string Kind { get; private set; } = string.Empty;

    public string Title { get; private set; } = string.Empty;

    public string? Body { get; private set; }

    public string BodyFormat { get; private set; } = "plain";

    /// <summary>Immutable task acceptance snapshot and the route that requested it.</summary>
    public string? AcceptanceJson { get; private set; }

    /// <summary>Serialized options; parsed by the application layer.</summary>
    public string OptionsJson { get; private set; } = "[]";

    /// <summary>Serialized ordered multi_step questions; null for the legacy single-question kinds.</summary>
    public string? StepsJson { get; private set; }

    /// <summary>Serialized ordered answers for a multi_step card; null otherwise.</summary>
    public string? ResponseStepAnswersJson { get; private set; }

    public int? MinSelections { get; private set; }

    public int? MaxSelections { get; private set; }

    public bool AllowText { get; private set; }

    /// <summary>Serialized tool action for tool approvals.</summary>
    public string? ActionJson { get; private set; }

    public string? ReceiverContextJson { get; private set; }

    public string ApprovalOptionsJson { get; private set; } = "[]";

    public string? OperationContextJson { get; private set; }
    public Guid? ActivitySourceEventId { get; private set; }

    public void BindActivitySource(Guid sourceEventId) => ActivitySourceEventId ??= sourceEventId;

    public string? OperationState { get; private set; }

    /// <summary>Fingerprint to canonical action hash, recorded before native acceptance.</summary>
    public string OperationActionsJson { get; private set; } = "{}";

    public string NativeRef { get; private set; } = string.Empty;

    public Guid? TaskId { get; private set; }

    public Guid? RunId { get; private set; }

    /// <summary>pending, answered or closed.</summary>
    public string State { get; private set; } = string.Empty;

    public string? CloseReason { get; private set; }

    public string? CloseDetail { get; private set; }

    public int Version { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset? ClosedAt { get; private set; }

    public string? ResponseDecision { get; private set; }

    public string? ResponseApprovalOptionId { get; private set; }

    public List<string> ResponseOptionIds { get; private set; } = new();

    public string? ResponseText { get; private set; }

    public string? AnsweredBy { get; private set; }

    public DateTimeOffset? AnsweredAt { get; private set; }

    public string? DeliveryState { get; private set; }

    public string? DeliveryDetail { get; private set; }

    public DateTimeOffset? DeliveryUpdatedAt { get; private set; }

    public bool IsPending => State == "pending";

    public static Interaction Create(
        Guid id,
        Guid projectId,
        Guid messageId,
        Guid requesterAgentId,
        Guid requesterConnectorId,
        Guid membershipId,
        string kind,
        string title,
        string? body,
        string optionsJson,
        int? minSelections,
        int? maxSelections,
        bool allowText,
        string? actionJson,
        string nativeRef,
        Guid? taskId,
        Guid? runId,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt,
        string? receiverContextJson = null,
        string approvalOptionsJson = "[]",
        string? operationContextJson = null,
        string bodyFormat = "plain",
        string? acceptanceJson = null,
        string? stepsJson = null)
    {
        return new Interaction
        {
            Id = id,
            ProjectId = projectId,
            MessageId = messageId,
            RequesterAgentId = requesterAgentId,
            RequesterConnectorId = requesterConnectorId,
            MembershipId = membershipId,
            Kind = kind,
            Title = title,
            Body = body,
            BodyFormat = bodyFormat,
            AcceptanceJson = acceptanceJson,
            OptionsJson = optionsJson,
            StepsJson = stepsJson,
            MinSelections = minSelections,
            MaxSelections = maxSelections,
            AllowText = allowText,
            ActionJson = actionJson,
            ReceiverContextJson = receiverContextJson,
            ApprovalOptionsJson = approvalOptionsJson,
            OperationContextJson = operationContextJson,
            OperationState = operationContextJson is null ? null : "pending",
            NativeRef = nativeRef,
            TaskId = taskId,
            RunId = runId,
            State = "pending",
            Version = 1,
            CreatedAt = createdAt,
            ExpiresAt = expiresAt
        };
    }

    public void Answer(string? decision, IEnumerable<string> optionIds, string? text, string answeredBy, DateTimeOffset at, string? approvalOptionId = null, string? stepAnswersJson = null)
    {
        if (!IsPending)
        {
            throw new InvalidOperationException("Only a pending interaction can be answered.");
        }

        State = "answered";
        ResponseDecision = decision;
        ResponseApprovalOptionId = approvalOptionId;
        ResponseOptionIds = optionIds.ToList();
        ResponseText = text;
        ResponseStepAnswersJson = stepAnswersJson;
        AnsweredBy = answeredBy;
        AnsweredAt = at;
        DeliveryState = "pending_delivery";
        DeliveryUpdatedAt = at;
        Version++;
    }

    public void Close(string reason, string? detail, DateTimeOffset at)
    {
        if (!IsPending)
        {
            throw new InvalidOperationException("Only a pending interaction can be closed.");
        }

        State = "closed";
        CloseReason = reason;
        CloseDetail = detail;
        ClosedAt = at;
        Version++;
    }

    public void ReportDelivery(string state, string? detail, DateTimeOffset at)
    {
        if (State != "answered")
        {
            throw new InvalidOperationException("Delivery is reported only after an answer.");
        }

        DeliveryState = state;
        DeliveryDetail = detail;
        DeliveryUpdatedAt = at;
        Version++;
    }

    public void SetOperationState(string state)
    {
        if (OperationContextJson is null) throw new InvalidOperationException("No operation is bound to this request.");
        if (OperationState == state) return;
        OperationState = state;
        Version++;
    }

    public void RecordOperationActions(string actionsJson)
    {
        OperationActionsJson = actionsJson;
        Version++;
    }
}
