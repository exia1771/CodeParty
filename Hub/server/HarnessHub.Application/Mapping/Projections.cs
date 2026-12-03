using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;
using HarnessHub.Domain;

namespace HarnessHub.Application.Mapping;

/// <summary>DTO projections shared by desktop and HTTP reads. No persistence types leak outward.</summary>
public static class Projections
{
    /// <summary>Reads the team's user call name and conversation-wide public message count.</summary>
    public static ProjectView ToView(IDataSession session, Project project) =>
        ToView(project, AuthorNames.UserCallName(session, project.TeamId), MessageCount(session, project.Id));

    public static int MessageCount(IDataSession session, Guid projectId) =>
        session.QueryNoTracking<Message>().Count(message => message.ProjectId == projectId);

    public static ProjectView ToView(Project project, string? userCallName, int messageCount) => new()
    {
        MessageCount = messageCount,
        ProjectId = project.Id,
        TeamId = project.TeamId,
        Name = project.Name,
        UserCallName = userCallName,
        ConversationKind = project.ConversationKind,
        DirectAgentId = project.DirectAgentId,
        GroupProjectId = project.GroupProjectId,
        RootTaskId = project.RootTaskId,
        TaskDescription = project.TaskDescription,
        TaskHistory = project.TaskHistory,
        TaskDirectoryUnavailable = project.TaskDirectoryUnavailable,
        TaskArchivedAt = project.TaskArchivedAt,
        Repository = project.Repository,
        DefaultBranch = project.DefaultBranch,
        AvatarRef = project.AvatarRef,
        DispatchPaused = project.DispatchPaused,
        NotifyUnmentionedMembers = project.NotifyUnmentionedMembers,
        IdleCloseMinutes = project.IdleCloseMinutes,
        ExecutionApproval = project.ExecutionApproval,
        ReviewPolicy = project.ReviewPolicy,
        AllowHarnessAcceptanceRequests = project.AllowHarnessAcceptanceRequests,
        SwitchHarnessOnBranchView = project.SwitchHarnessOnBranchView,
        ReceiversLocked = project.ReceiversLocked,
        Version = project.Version,
        CreatedAt = project.CreatedAt,
        PinnedAt = project.PinnedAt,
        HiddenAt = project.HiddenAt,
        ArchivedAt = project.ArchivedAt,
        ActiveBranchId = project.ActiveBranchId,
        BranchRevision = project.BranchRevision
    };

    public static MemberView ToView(
        Agent agent,
        int activeRunCount,
        DateTimeOffset? joinedAt = null,
        string? addedByPrincipalId = null,
        Guid membershipId = default,
        Guid? participationConnectorId = null,
        string? participationState = null,
        string? participationContextVersion = null,
        DateTimeOffset? participationUpdatedAt = null,
        int activeConnectorCount = 0,
        DateTimeOffset? connectorLastSeenAt = null,
        string? roleDisplayName = null) => new()
    {
        AgentId = agent.Id,
        MembershipId = membershipId,
        ParticipationConnectorId = participationConnectorId,
        ParticipationState = participationState,
        ParticipationContextVersion = participationContextVersion,
        ParticipationUpdatedAt = participationUpdatedAt,
        Name = agent.Name,
        Role = agent.Role,
        Responsibilities = agent.Responsibilities,
        AvatarRef = agent.AvatarRef,
        Permissions = agent.Permissions.ToArray(),
        Archived = agent.Archived,
        ShowThoughts = agent.ShowThoughts,
        Version = agent.Version,
        ActiveRunCount = activeRunCount,
        JoinedAt = joinedAt,
        AddedByPrincipalId = addedByPrincipalId,
        ActiveConnectorCount = activeConnectorCount,
        ConnectorLastSeenAt = connectorLastSeenAt,
        RoleDisplayName = roleDisplayName
    };

    public static MessageView ToView(
        Message message,
        string? authorName,
        int replyCount = 0,
        DateTimeOffset? lastReplyAt = null,
        IReadOnlyList<MessageAttachment>? attachments = null) => new()
    {
        MessageId = message.Id,
        ClientMessageId = message.ClientMessageId,
        ProjectId = message.ProjectId,
        ParentMessageId = message.ParentMessageId,
        ReplyToMessageId = message.ReplyToMessageId,
        ThreadId = message.ParentMessageId ?? message.Id,
        TaskId = message.TaskId,
        AuthorPrincipalId = message.AuthorPrincipalId,
        AuthorAgentId = message.AuthorAgentId,
        AuthorKind = MessageOrigins.Of(message),
        AuthorName = authorName,
        AuthorConnectorName = message.AuthorConnectorName,
        Kind = message.Kind,
        Body = message.Body,
        InteractionId = message.InteractionId,
        ProposalId = message.ProposalId,
        ExecutionApprovalId = message.ExecutionApprovalId,
        Mentions = message.Mentions.ToArray(),
        ReplyCount = replyCount,
        LastReplyAt = lastReplyAt,
        Attachments = attachments is { Count: > 0 }
            ? attachments.OrderBy(a => a.Ordinal).Select(ToView).ToArray()
            : [],
        CreatedAt = message.CreatedAt,
        BranchId = message.BranchId,
        ContextBranchIds = message.ContextBranchIds?.ToArray(),
        ExtensionMentions = Services.SharedSkillRules.ReadMessageMentions(message.ExtensionMentionsJson)
    };

    public static MessageAttachmentView ToView(MessageAttachment attachment) => new()
    {
        AttachmentId = attachment.Id,
        Kind = attachment.Kind,
        Name = attachment.Name,
        MediaType = attachment.MediaType,
        ByteSize = attachment.ByteSize,
        Width = attachment.Width,
        Height = attachment.Height,
        StorageRef = attachment.StorageRef
    };

    public static TaskSummaryView ToSummary(TaskItem task, string? ownerName) => new()
    {
        TaskId = task.Id,
        ProjectId = task.ProjectId,
        ParentTaskId = task.ParentTaskId,
        RootTaskId = task.RootTaskId,
        Title = task.Title,
        Description = task.Description,
        ArchivedAt = task.ArchivedAt,
        OwnerAgentId = task.OwnerAgentId,
        OwnerName = ownerName,
        State = DomainEnumText.ToWire(task.State),
        Version = task.Version,
        BlockingReason = task.BlockingReason,
        CurrentArtifactId = task.CurrentArtifactId,
        CreatedAt = task.CreatedAt
    };

    public static RunView ToView(Run run) => new()
    {
        RunId = run.Id,
        TaskId = run.TaskId,
        AgentId = run.AgentId,
        ReporterConnectorId = run.ReporterConnectorId,
        AttemptNumber = run.AttemptNumber,
        ExecutionState = DomainEnumText.ToWire(run.ExecutionState),
        ExternalReference = run.ExternalReference,
        ResourceId = run.ResourceId,
        BaseArtifactId = run.BaseArtifactId,
        ConfirmationSource = run.ConfirmationSource switch
        {
            HarnessHub.Domain.ConfirmationSource.Harness => "harness",
            HarnessHub.Domain.ConfirmationSource.User => "user",
            _ => null
        },
        StartedAt = run.StartedAt,
        EndedAt = run.EndedAt
    };

    public static ArtifactView ToView(Artifact artifact) => new()
    {
        ArtifactId = artifact.Id,
        TaskId = artifact.TaskId,
        RunId = artifact.RunId,
        BaseRevision = artifact.BaseRevision,
        RevisionDigest = artifact.RevisionDigest,
        Repository = artifact.Repository,
        Location = artifact.Location,
        Evidence = artifact.Evidence.Select(ToDto).ToArray(),
        Summary = artifact.Summary,
        OpenItems = artifact.OpenItems.ToArray(),
        CreatedAt = artifact.CreatedAt
    };

    public static ReviewView ToView(Review review) => new()
    {
        ReviewId = review.Id,
        TaskId = review.TaskId,
        ArtifactId = review.ArtifactId,
        ReviewerAgentId = review.ReviewerAgentId,
        SelfReview = review.SelfReview,
        State = DomainEnumText.ToWire(review.State),
        Verdict = review.Verdict is null ? null : DomainEnumText.ToWire(review.Verdict.Value),
        Findings = review.Findings.Select(f => new ReviewFinding
        {
            Summary = f.Summary,
            Severity = f.Severity,
            Location = f.Location
        }).ToArray(),
        Version = review.Version,
        CreatedAt = review.CreatedAt,
        SubmittedAt = review.SubmittedAt
    };

    public static TaskWaitView ToView(TaskWait wait) => new()
    {
        WaitId = wait.Id,
        Question = wait.Question,
        TargetAgentId = wait.TargetAgentId,
        Answer = wait.Answer,
        Status = DomainEnumText.ToWire(wait.Status),
        CreatedAt = wait.CreatedAt,
        AnsweredAt = wait.AnsweredAt
    };

    public static HandoffView ToView(Handoff handoff) => new()
    {
        HandoffId = handoff.Id,
        TaskId = handoff.TaskId,
        FromAgentId = handoff.FromAgentId,
        ToAgentId = handoff.ToAgentId,
        Context = handoff.Context,
        State = DomainEnumText.ToWire(handoff.State),
        Version = handoff.Version,
        CreatedAt = handoff.CreatedAt,
        ResolvedAt = handoff.ResolvedAt
    };

    private static ArtifactEvidence ToDto(EvidenceRecord evidence) => new()
    {
        CheckId = evidence.CheckId,
        Kind = evidence.Kind,
        Status = evidence.Status,
        RevisionDigest = evidence.RevisionDigest,
        Command = evidence.Command,
        ExitCode = evidence.ExitCode,
        ReportLocation = evidence.ReportLocation,
        PublicSummary = evidence.PublicSummary
    };
}
