namespace HarnessHub.Domain;

public sealed record TaskCheckDefinition(string CheckId, string EvidenceKind);

public sealed record EvidenceRecord(
    string CheckId,
    string Kind,
    string Status,
    string RevisionDigest,
    string? Command,
    int? ExitCode,
    string? ReportLocation,
    string? PublicSummary);

public sealed record ReviewFindingRecord(string Summary, string? Severity, string? Location);

public sealed class Message
{
    private Message()
    {
    }

    public Guid Id { get; private set; }

    public Guid ProjectId { get; private set; }

    public string AuthorPrincipalId { get; private set; } = string.Empty;

    public Guid? AuthorAgentId { get; private set; }

    /// <summary>Persisted origin classified at message creation time ("user", "friend", or "system"); null only on unmigrated rows.</summary>
    public string? AuthorKind { get; private set; }

    /// <summary>The authenticated receiver's display name at send time.</summary>
    public string? AuthorConnectorName { get; private set; }

    public Guid? ParentMessageId { get; private set; }

    /// <summary>The message actually replied to; ParentMessageId is the flattened thread root.</summary>
    public Guid? ReplyToMessageId { get; private set; }

    public Guid? TaskId { get; private set; }

    public string Kind { get; private set; } = "text";

    public string Body { get; private set; } = string.Empty;

    /// <summary>Set for kind "interaction": the card this message places in the timeline.</summary>
    public Guid? InteractionId { get; private set; }

    /// <summary>Set for kind "proposal": the task proposal this card shows.</summary>
    public Guid? ProposalId { get; private set; }

    /// <summary>Set for kind "execution_approval": the execution request this card shows.</summary>
    public Guid? ExecutionApprovalId { get; private set; }

    public List<Guid> Mentions { get; private set; } = new();

    public string ClientMessageId { get; private set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>conversation-branches.md §3: the project's active branch at write time; assigned by the server only.</summary>
    public Guid BranchId { get; private set; }

    /// <summary>Ordered @branch references of a desktop message (§7); null when none.</summary>
    public List<Guid>? ContextBranchIds { get; private set; }

    /// <summary>Server-normalized immutable JSON array of @mcp / @skill references; null when none.</summary>
    public string? ExtensionMentionsJson { get; private set; }

    public void PlaceInBranch(Guid branchId)
    {
        if (BranchId != Guid.Empty && BranchId != branchId)
            throw new InvalidOperationException("A message cannot move between branches.");
        BranchId = branchId;
    }

    public void ReferenceBranches(IReadOnlyList<Guid> branchIds) =>
        ContextBranchIds = branchIds.Count == 0 ? null : branchIds.ToList();

    public void ReferenceExtensions(string? extensionMentionsJson) =>
        ExtensionMentionsJson = string.IsNullOrWhiteSpace(extensionMentionsJson) ? null : extensionMentionsJson;

    public static Message Create(
        Guid id,
        Guid projectId,
        string authorPrincipalId,
        Guid? authorAgentId,
        Guid? parentMessageId,
        Guid? replyToMessageId,
        Guid? taskId,
        string body,
        IEnumerable<Guid> mentions,
        string clientMessageId,
        DateTimeOffset createdAt,
        string? authorConnectorName = null,
        string? authorKind = null)
    {
        if (authorKind is not null and not ("user" or "friend" or "system"))
        {
            throw new ArgumentOutOfRangeException(nameof(authorKind), authorKind, "Author kind must be user, friend, or system.");
        }

        return new Message
        {
            Id = id,
            ProjectId = projectId,
            AuthorPrincipalId = authorPrincipalId,
            AuthorAgentId = authorAgentId,
            AuthorKind = authorKind,
            AuthorConnectorName = authorConnectorName,
            ParentMessageId = parentMessageId,
            ReplyToMessageId = replyToMessageId,
            TaskId = taskId,
            Kind = "text",
            Body = body,
            Mentions = mentions.Distinct().OrderBy(m => m).ToList(),
            ClientMessageId = clientMessageId,
            CreatedAt = createdAt
        };
    }

    /// <summary>The timeline entry for a Harness question / approval; the body explains it to older clients.</summary>
    public static Message CreateInteractionCard(
        Guid id,
        Guid projectId,
        string authorPrincipalId,
        Guid authorAgentId,
        Guid? taskId,
        Guid interactionId,
        string body,
        DateTimeOffset createdAt)
    {
        return new Message
        {
            Id = id,
            ProjectId = projectId,
            AuthorPrincipalId = authorPrincipalId,
            AuthorAgentId = authorAgentId,
            AuthorKind = "friend",
            TaskId = taskId,
            Kind = "interaction",
            Body = body,
            InteractionId = interactionId,
            Mentions = new List<Guid>(),
            ClientMessageId = $"interaction:{interactionId:N}",
            CreatedAt = createdAt
        };
    }

    /// <summary>The timeline entry for a task proposal; only the local user's card decision confirms it.</summary>
    public static Message CreateProposalCard(
        Guid id,
        Guid projectId,
        string authorPrincipalId,
        Guid authorAgentId,
        Guid proposalId,
        string body,
        DateTimeOffset createdAt)
    {
        return new Message
        {
            Id = id,
            ProjectId = projectId,
            AuthorPrincipalId = authorPrincipalId,
            AuthorAgentId = authorAgentId,
            AuthorKind = "friend",
            Kind = "proposal",
            Body = body,
            ProposalId = proposalId,
            Mentions = new List<Guid>(),
            ClientMessageId = $"proposal:{proposalId:N}",
            CreatedAt = createdAt
        };
    }

    /// <summary>The timeline entry for an executor's request to start a task.</summary>
    public static Message CreateExecutionApprovalCard(
        Guid id,
        Guid projectId,
        string authorPrincipalId,
        Guid authorAgentId,
        Guid taskId,
        Guid approvalId,
        string body,
        DateTimeOffset createdAt)
    {
        return new Message
        {
            Id = id,
            ProjectId = projectId,
            AuthorPrincipalId = authorPrincipalId,
            AuthorAgentId = authorAgentId,
            AuthorKind = "friend",
            TaskId = taskId,
            Kind = "execution_approval",
            Body = body,
            ExecutionApprovalId = approvalId,
            Mentions = new List<Guid>(),
            ClientMessageId = $"execution:{approvalId:N}",
            CreatedAt = createdAt
        };
    }
}

/// <summary>
/// An image or file sent with a message (acp-participation §16). The bytes live content-addressed
/// in the data directory under <see cref="StorageRef"/>; this row is the metadata the desktop shows.
/// </summary>
public sealed class MessageAttachment
{
    private MessageAttachment()
    {
    }

    public Guid Id { get; private set; }

    public Guid MessageId { get; private set; }

    public Guid ProjectId { get; private set; }

    /// <summary>Position in the message, 0-based, in the order the sender gave.</summary>
    public int Ordinal { get; private set; }

    /// <summary>"image" or "file"; decided by the bytes, not by the caller's hint.</summary>
    public string Kind { get; private set; } = "file";

    public string Name { get; private set; } = string.Empty;

    public string MediaType { get; private set; } = "application/octet-stream";

    public long ByteSize { get; private set; }

    /// <summary>Lowercase hex SHA-256 of the bytes; the replay comparison key.</summary>
    public string Sha256 { get; private set; } = string.Empty;

    /// <summary>"attachments/&lt;sha256&gt;.&lt;ext&gt;", relative to the data directory.</summary>
    public string StorageRef { get; private set; } = string.Empty;

    public int? Width { get; private set; }

    public int? Height { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static MessageAttachment Create(
        Guid id,
        Guid messageId,
        Guid projectId,
        int ordinal,
        string kind,
        string name,
        string mediaType,
        long byteSize,
        string sha256,
        string storageRef,
        int? width,
        int? height,
        DateTimeOffset createdAt) => new()
    {
        Id = id,
        MessageId = messageId,
        ProjectId = projectId,
        Ordinal = ordinal,
        Kind = kind,
        Name = name,
        MediaType = mediaType,
        ByteSize = byteSize,
        Sha256 = sha256,
        StorageRef = storageRef,
        Width = width,
        Height = height,
        CreatedAt = createdAt
    };
}

public sealed class TaskItem
{
    private TaskItem()
    {
    }

    public Guid Id { get; private set; }

    public Guid ProjectId { get; private set; }

    public Guid? ParentTaskId { get; private set; }

    public Guid RootTaskId { get; private set; }

    public string Title { get; private set; } = string.Empty;

    public string Description { get; private set; } = string.Empty;

    public List<string> Acceptance { get; private set; } = new();

    public Guid? OwnerAgentId { get; private set; }

    public TaskState State { get; private set; }

    public int Version { get; private set; }

    public string? BlockingReason { get; private set; }

    public Guid? CurrentArtifactId { get; private set; }

    public List<TaskCheckDefinition> RequiredChecks { get; private set; } = new();

    public string CreatedBy { get; private set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? ArchivedAt { get; private set; }

    public void Archive(DateTimeOffset at)
    {
        if (ArchivedAt is not null) return;
        ArchivedAt = at;
        Version++;
    }

    public void MoveToConversation(Guid projectId)
    {
        ProjectId = projectId;
        Version++;
    }

    public static TaskItem Create(
        Guid id,
        Guid projectId,
        Guid? parentTaskId,
        Guid rootTaskId,
        string title,
        string description,
        IEnumerable<string> acceptance,
        Guid? ownerAgentId,
        TaskState initialState,
        IEnumerable<TaskCheckDefinition> requiredChecks,
        string createdBy,
        DateTimeOffset createdAt)
    {
        return new TaskItem
        {
            Id = id,
            ProjectId = projectId,
            ParentTaskId = parentTaskId,
            RootTaskId = rootTaskId,
            Title = title,
            Description = description,
            Acceptance = acceptance.ToList(),
            OwnerAgentId = ownerAgentId,
            State = initialState,
            Version = 1,
            RequiredChecks = requiredChecks.ToList(),
            CreatedBy = createdBy,
            CreatedAt = createdAt
        };
    }

    /// <summary>Increments the version for a change that only affects a directly related row.</summary>
    public void Touch() => Version++;

    public void SetInitialOwner(Guid? ownerAgentId) => OwnerAgentId = ownerAgentId;

    public void Claim(Guid ownerAgentId)
    {
        OwnerAgentId = ownerAgentId;
        CurrentArtifactId = null;
        State = TaskState.Running;
        BlockingReason = null;
        Version++;
    }

    public void SetWaiting()
    {
        State = TaskState.Waiting;
        Version++;
    }

    public void Resume(bool hasActiveRun)
    {
        State = hasActiveRun ? TaskState.Running : TaskState.Ready;
        BlockingReason = null;
        Version++;
    }

    public void SetReadyAfterArtifact(Guid artifactId)
    {
        CurrentArtifactId = artifactId;
        State = TaskState.Ready;
        BlockingReason = null;
        Version++;
    }

    public void RequestReview()
    {
        State = TaskState.InReview;
        BlockingReason = null;
        Version++;
    }

    public void SetReviewReverted()
    {
        State = TaskState.Ready;
        BlockingReason = null;
        Version++;
    }

    public void Block(string reason)
    {
        State = TaskState.Blocked;
        BlockingReason = reason;
        Version++;
    }

    public void Fail()
    {
        State = TaskState.Failed;
        BlockingReason = null;
        Version++;
    }

    public void Complete()
    {
        State = TaskState.Completed;
        BlockingReason = null;
        Version++;
    }

    public void Cancel()
    {
        State = TaskState.Canceled;
        BlockingReason = null;
        Version++;
    }

    public void Retry(TaskState state)
    {
        State = state;
        BlockingReason = null;
        Version++;
    }

    public void TransferOwnership(Guid ownerAgentId)
    {
        OwnerAgentId = ownerAgentId;
        State = TaskState.Ready;
        BlockingReason = null;
        Version++;
    }

    public void AdoptArtifact(Guid artifactId)
    {
        CurrentArtifactId = artifactId;
        State = TaskState.Ready;
        BlockingReason = null;
        Version++;
    }
}

public sealed class TaskDependency
{
    private TaskDependency()
    {
    }

    public Guid TaskId { get; private set; }

    public Guid DependsOnId { get; private set; }

    public static TaskDependency Create(Guid taskId, Guid dependsOnId) => new() { TaskId = taskId, DependsOnId = dependsOnId };
}

public sealed class TaskWait
{
    private TaskWait()
    {
    }

    public Guid Id { get; private set; }

    public Guid TaskId { get; private set; }

    public string Question { get; private set; } = string.Empty;

    public Guid TargetAgentId { get; private set; }

    public string? Answer { get; private set; }

    public WaitStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? AnsweredAt { get; private set; }

    public static TaskWait Create(Guid id, Guid taskId, string question, Guid targetAgentId, DateTimeOffset createdAt)
    {
        return new TaskWait
        {
            Id = id,
            TaskId = taskId,
            Question = question,
            TargetAgentId = targetAgentId,
            Status = WaitStatus.Pending,
            CreatedAt = createdAt
        };
    }

    public void RecordAnswer(string answer, DateTimeOffset answeredAt)
    {
        Answer = answer;
        Status = WaitStatus.Answered;
        AnsweredAt = answeredAt;
    }

    public void Cancel()
    {
        Status = WaitStatus.Canceled;
    }
}

public sealed class Run
{
    private Run()
    {
    }

    public Guid Id { get; private set; }

    public Guid TaskId { get; private set; }

    public Guid AgentId { get; private set; }

    public Guid ReporterConnectorId { get; private set; }

    public int AttemptNumber { get; private set; }

    public RunState ExecutionState { get; private set; }

    public string? ExternalReference { get; private set; }

    public string? ResourceId { get; private set; }

    public Guid? BaseArtifactId { get; private set; }

    public ConfirmationSource? ConfirmationSource { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? EndedAt { get; private set; }

    public string? PublicSummary { get; private set; }

    public static Run Create(
        Guid id,
        Guid taskId,
        Guid agentId,
        Guid reporterConnectorId,
        int attemptNumber,
        string? resourceId,
        Guid? baseArtifactId,
        DateTimeOffset? startedAt)
    {
        return new Run
        {
            Id = id,
            TaskId = taskId,
            AgentId = agentId,
            ReporterConnectorId = reporterConnectorId,
            AttemptNumber = attemptNumber,
            ExecutionState = RunState.Accepted,
            ResourceId = resourceId,
            BaseArtifactId = baseArtifactId,
            StartedAt = startedAt
        };
    }

    public void Start(DateTimeOffset at)
    {
        ExecutionState = RunState.Running;
        StartedAt ??= at;
    }

    public void Finish(RunState state, string? publicSummary, DateTimeOffset at, ConfirmationSource source)
    {
        ExecutionState = state;
        PublicSummary = publicSummary;
        EndedAt = at;
        ConfirmationSource = source;
    }

    public void MarkUnknown()
    {
        ExecutionState = RunState.Unknown;
    }

    public void RequestCancellation()
    {
        ExecutionState = RunState.CancelRequested;
    }

    public void InterruptByUser(DateTimeOffset at)
    {
        ExecutionState = RunState.Interrupted;
        EndedAt = at;
        ConfirmationSource = HarnessHub.Domain.ConfirmationSource.User;
    }
}

public sealed class Handoff
{
    private Handoff()
    {
    }

    public Guid Id { get; private set; }

    public Guid TaskId { get; private set; }

    public Guid FromAgentId { get; private set; }

    public Guid ToAgentId { get; private set; }

    public string Context { get; private set; } = string.Empty;

    public HandoffState State { get; private set; }

    public int Version { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? ResolvedAt { get; private set; }

    public static Handoff Create(Guid id, Guid taskId, Guid fromAgentId, Guid toAgentId, string context, DateTimeOffset createdAt)
    {
        return new Handoff
        {
            Id = id,
            TaskId = taskId,
            FromAgentId = fromAgentId,
            ToAgentId = toAgentId,
            Context = context,
            State = HandoffState.Pending,
            Version = 1,
            CreatedAt = createdAt
        };
    }

    public void Resolve(HandoffState state, DateTimeOffset at)
    {
        State = state;
        ResolvedAt = at;
        Version++;
    }
}

public sealed class Artifact
{
    private Artifact()
    {
    }

    public Guid Id { get; private set; }

    public Guid TaskId { get; private set; }

    public Guid RunId { get; private set; }

    public string RevisionDigest { get; private set; } = string.Empty;

    public string BaseRevision { get; private set; } = string.Empty;

    public string? Repository { get; private set; }

    public string Location { get; private set; } = string.Empty;

    public List<EvidenceRecord> Evidence { get; private set; } = new();

    /// <summary>The executor's report: what was done and how it was checked. Null when none was sent.</summary>
    public string? Summary { get; private set; }

    /// <summary>Unfinished items / known gaps the executor reported.</summary>
    public List<string> OpenItems { get; private set; } = new();

    public DateTimeOffset CreatedAt { get; private set; }

    public static Artifact Create(
        Guid id,
        Guid taskId,
        Guid runId,
        string revisionDigest,
        string baseRevision,
        string? repository,
        string location,
        IEnumerable<EvidenceRecord> evidence,
        DateTimeOffset createdAt,
        string? summary = null,
        IEnumerable<string>? openItems = null)
    {
        return new Artifact
        {
            Id = id,
            TaskId = taskId,
            RunId = runId,
            RevisionDigest = revisionDigest,
            BaseRevision = baseRevision,
            Repository = repository,
            Location = location,
            Evidence = evidence.ToList(),
            Summary = summary,
            OpenItems = openItems?.ToList() ?? new List<string>(),
            CreatedAt = createdAt
        };
    }
}

public sealed class Review
{
    private Review()
    {
    }

    public Guid Id { get; private set; }

    public Guid TaskId { get; private set; }

    public Guid ArtifactId { get; private set; }

    public Guid ReviewerAgentId { get; private set; }

    /// <summary>The reviewer is the artifact's author (自查); fixed when the review is requested.</summary>
    public bool SelfReview { get; private set; }

    public ReviewState State { get; private set; }

    public ReviewVerdict? Verdict { get; private set; }

    public List<ReviewFindingRecord> Findings { get; private set; } = new();

    public int Version { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? SubmittedAt { get; private set; }

    public static Review Create(
        Guid id,
        Guid taskId,
        Guid artifactId,
        Guid reviewerAgentId,
        DateTimeOffset createdAt,
        bool selfReview = false)
    {
        return new Review
        {
            Id = id,
            TaskId = taskId,
            ArtifactId = artifactId,
            ReviewerAgentId = reviewerAgentId,
            SelfReview = selfReview,
            State = ReviewState.Pending,
            Version = 1,
            CreatedAt = createdAt
        };
    }

    public void Submit(ReviewVerdict verdict, IEnumerable<ReviewFindingRecord> findings, DateTimeOffset at)
    {
        Verdict = verdict;
        Findings = findings.ToList();
        State = verdict == ReviewVerdict.Approve ? ReviewState.Approved : ReviewState.ChangesRequested;
        SubmittedAt = at;
        Version++;
    }

    public void Supersede()
    {
        State = ReviewState.Superseded;
        Version++;
    }
}
