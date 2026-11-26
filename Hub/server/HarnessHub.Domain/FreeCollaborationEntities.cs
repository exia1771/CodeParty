namespace HarnessHub.Domain;

/// <summary>
/// A task a friend drafted with the user in chat. It becomes a task only when the local user
/// confirms the card; declined and withdrawn proposals never start anything.
/// </summary>
public sealed class TaskProposal
{
    private TaskProposal()
    {
    }

    public Guid Id { get; private set; }

    public Guid ProjectId { get; private set; }

    public Guid MessageId { get; private set; }

    public Guid ProposerAgentId { get; private set; }

    /// <summary>Recorded as the created_by of the task a confirmation creates.</summary>
    public string ProposerPrincipalId { get; private set; } = string.Empty;

    public string Title { get; private set; } = string.Empty;

    public string Description { get; private set; } = string.Empty;

    public List<string> Acceptance { get; private set; } = new();

    public Guid? SuggestedExecutorAgentId { get; private set; }

    /// <summary>pending, confirmed, declined or withdrawn.</summary>
    public string State { get; private set; } = string.Empty;

    /// <summary>Content revision, starting at 1; a decision is bound to the version, not only the revision.</summary>
    public int Revision { get; private set; }

    public int Version { get; private set; }

    public Guid? TaskId { get; private set; }

    public Guid? ExecutionApprovalId { get; private set; }

    public string? DecisionNote { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsPending => State == "pending";

    public static TaskProposal Create(
        Guid id,
        Guid projectId,
        Guid messageId,
        Guid proposerAgentId,
        string proposerPrincipalId,
        string title,
        string description,
        IEnumerable<string> acceptance,
        Guid? suggestedExecutorAgentId,
        DateTimeOffset createdAt)
    {
        return new TaskProposal
        {
            Id = id,
            ProjectId = projectId,
            MessageId = messageId,
            ProposerAgentId = proposerAgentId,
            ProposerPrincipalId = proposerPrincipalId,
            Title = title,
            Description = description,
            Acceptance = acceptance.ToList(),
            SuggestedExecutorAgentId = suggestedExecutorAgentId,
            State = "pending",
            Revision = 1,
            Version = 1,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };
    }

    /// <summary>Replaces the whole content; the same card keeps showing the latest revision.</summary>
    public void Revise(
        string title,
        string description,
        IEnumerable<string> acceptance,
        Guid? suggestedExecutorAgentId,
        DateTimeOffset at)
    {
        RequirePending();
        Title = title;
        Description = description;
        Acceptance = acceptance.ToList();
        SuggestedExecutorAgentId = suggestedExecutorAgentId;
        Revision++;
        Version++;
        UpdatedAt = at;
    }

    public void Withdraw(string? reason, DateTimeOffset at) => Resolve("withdrawn", reason, at);

    public void Decline(string? note, DateTimeOffset at) => Resolve("declined", note, at);

    public void Confirm(Guid taskId, Guid? executionApprovalId, string? note, DateTimeOffset at)
    {
        Resolve("confirmed", note, at);
        TaskId = taskId;
        ExecutionApprovalId = executionApprovalId;
    }

    private void Resolve(string state, string? note, DateTimeOffset at)
    {
        RequirePending();
        State = state;
        DecisionNote = note;
        DecidedAt = at;
        UpdatedAt = at;
        Version++;
    }

    private void RequirePending()
    {
        if (!IsPending)
        {
            throw new InvalidOperationException("Only a pending proposal can change.");
        }
    }
}

/// <summary>
/// The local user's permission for one executor to start one task. It is bound to the pair, so
/// retries by the same executor reuse it and a new executor needs its own.
/// </summary>
public sealed class ExecutionApproval
{
    private ExecutionApproval()
    {
    }

    public Guid Id { get; private set; }

    public Guid ProjectId { get; private set; }

    public void MoveToConversation(Guid projectId) => ProjectId = projectId;

    public Guid TaskId { get; private set; }

    public Guid ExecutorAgentId { get; private set; }

    /// <summary>Null when granted together with a proposal confirmation.</summary>
    public Guid? RequestedByAgentId { get; private set; }

    /// <summary>The card message of a request; null for a proposal-sourced approval.</summary>
    public Guid? MessageId { get; private set; }

    /// <summary>request or proposal.</summary>
    public string Source { get; private set; } = string.Empty;

    /// <summary>pending, approved, rejected, withdrawn or closed.</summary>
    public string State { get; private set; } = string.Empty;

    public string? Note { get; private set; }

    public string? DecisionNote { get; private set; }

    public int Version { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    public bool IsPending => State == "pending";

    public static ExecutionApproval CreateRequest(
        Guid id,
        Guid projectId,
        Guid taskId,
        Guid executorAgentId,
        Guid messageId,
        string? note,
        DateTimeOffset createdAt)
    {
        return new ExecutionApproval
        {
            Id = id,
            ProjectId = projectId,
            TaskId = taskId,
            ExecutorAgentId = executorAgentId,
            RequestedByAgentId = executorAgentId,
            MessageId = messageId,
            Source = "request",
            State = "pending",
            Note = note,
            Version = 1,
            CreatedAt = createdAt
        };
    }

    /// <summary>Approved in the same decision that confirmed the proposal.</summary>
    public static ExecutionApproval CreateFromProposal(
        Guid id,
        Guid projectId,
        Guid taskId,
        Guid executorAgentId,
        string? decisionNote,
        DateTimeOffset createdAt)
    {
        return new ExecutionApproval
        {
            Id = id,
            ProjectId = projectId,
            TaskId = taskId,
            ExecutorAgentId = executorAgentId,
            Source = "proposal",
            State = "approved",
            DecisionNote = decisionNote,
            Version = 1,
            CreatedAt = createdAt,
            DecidedAt = createdAt
        };
    }

    public void Approve(string? note, DateTimeOffset at) => Resolve("approved", note, at);

    public void Reject(string? note, DateTimeOffset at) => Resolve("rejected", note, at);

    public void Withdraw(string? reason, DateTimeOffset at) => Resolve("withdrawn", reason, at);

    /// <summary>The task ended while the request was still undecided.</summary>
    public void Close(DateTimeOffset at) => Resolve("closed", null, at);

    private void Resolve(string state, string? note, DateTimeOffset at)
    {
        if (!IsPending)
        {
            throw new InvalidOperationException("Only a pending execution request can change.");
        }

        State = state;
        DecisionNote = note;
        DecidedAt = at;
        Version++;
    }
}
