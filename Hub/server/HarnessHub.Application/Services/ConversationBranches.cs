using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Branch ownership of messages and the shared rules of docs/contracts/conversation-branches.md.</summary>
internal static class ConversationBranches
{
    private static readonly JsonSerializerOptions StoredOptions = new(HarnessJson.Options)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
    };

    public static BusinessException Conflict(Project project, string message = "The conversation's active branch has changed; refresh before continuing.") =>
        new(BusinessErrorCodes.BranchConflict, message, new Dictionary<string, object?>
        {
            ["active_branch_id"] = project.ActiveBranchId,
            ["branch_revision"] = project.BranchRevision
        });

    /// <summary>The tracked active branch row, including an initial branch created in this unit of work.</summary>
    public static ConversationBranch ActiveBranch(IDataSession session, Project project) =>
        project.Branches.FirstOrDefault(branch => branch.BranchId == project.ActiveBranchId)
        ?? session.Query<ConversationBranch>().SingleOrDefault(branch => branch.BranchId == project.ActiveBranchId && branch.DeletedAt == null)
        ?? throw Fail.InvalidTransition("Create a conversation branch first.");

    /// <summary>
    /// branch-sessions.md §4: the command's target branch (desktop window, harness source event or explicit open branch),
    /// the primary branch when none was set (conversation-branches.md §3 for old clients and receivers).
    /// </summary>
    public static Guid Target(CommandContext context, Project project)
    {
        // A command may also write into another project (task conversation scopes); the bound branch is only its own.
        var branchId = context.ProjectId == project.Id ? context.Branch ?? project.ActiveBranchId : project.ActiveBranchId;
        if (branchId == Guid.Empty) throw Fail.InvalidTransition("Create a conversation branch first.");
        return branchId;
    }

    /// <summary>Every new message goes to the command's target branch, read in the same write transaction.</summary>
    public static void Place(CommandContext context, Project project, Message message) =>
        TargetBranch(context, project).RecordMessage(message, context.Now);

    public static ConversationBranch TargetBranch(CommandContext context, Project project)
    {
        var branchId = Target(context, project);
        return branchId == project.ActiveBranchId
            ? ActiveBranch(context.Session, project)
            : project.Branches.FirstOrDefault(item => item.BranchId == branchId)
              ?? context.Session.Query<ConversationBranch>().SingleOrDefault(item => item.ProjectId == project.Id &&
                  item.BranchId == branchId && item.DeletedAt == null)
              ?? throw Fail.NotFound("Branch");
    }

    /// <summary>A reply or thread never crosses branches: the target must be in the command's branch.</summary>
    public static void RequireActive(CommandContext context, Project project, Message message, string text)
    {
        if (message.BranchId != Target(context, project)) throw Conflict(project, text);
    }

    /// <summary>Keep legacy/import messages without branch rows visible; a tombstone explicitly hides its timeline.</summary>
    public static IQueryable<Message> VisibleMessages(IDataSession session) => session.QueryNoTracking<Message>()
        .Where(message => !session.QueryNoTracking<ConversationBranch>().Any(branch =>
            branch.BranchId == message.BranchId && branch.ProjectId == message.ProjectId &&
            (branch.DeletedAt != null || branch.HistoryClearedAfterSeq > 0 &&
                !session.QueryNoTracking<EventRecord>().Any(created => created.ProjectId == message.ProjectId &&
                    created.EntityId == message.Id && created.Type == "message.created" && created.Seq > branch.HistoryClearedAfterSeq))));

    /// <summary>
    /// branch-sessions.md §4.1: a card is answered in its own branch (each branch session is independent), so the
    /// command writes into that branch. A command already bound to another branch cannot answer it.
    /// </summary>
    public static void RequireCardActive(CommandContext context, Project project, Guid cardMessageId)
    {
        var branchId = context.Session.Query<Message>().Where(message => message.Id == cardMessageId && message.ProjectId == project.Id)
            .Select(message => (Guid?)message.BranchId).SingleOrDefault();
        if (branchId is not { } owner) return;
        if (context.Branch is { } bound && bound != owner)
            throw Conflict(project, "This card belongs to another branch.");
        context.Branch = owner;
    }

    /// <summary>§4: the participation context version changes with the project, its events and the active branch.</summary>
    public static string ContextVersion(Project project, long eventCursor) =>
        $"proj:{project.Version};evt:{eventCursor};br:{project.BranchRevision}";

    /// <summary>branch-sessions.md §5: a branch session's context also changes with its branch and generation.</summary>
    public static string ContextVersion(Project project, long eventCursor, Guid branchId, long generation) =>
        ContextVersion(project, eventCursor) + $";bs:{branchId:N}.{generation}";

    public static IQueryable<ConversationBranch> VisibleBranches(IDataSession session, Guid projectId) =>
        session.QueryNoTracking<ConversationBranch>().Where(branch =>
            branch.ProjectId == projectId && branch.DeletedAt == null &&
            ((branch.SideQuestionSourceBranchId == null && branch.SideQuestionSourceMessageId == null) ||
             branch.LastMessageAt != null || branch.MessageCount > 0));

    public static int NextOrdinal(IDataSession session, Guid projectId)
    {
        if (VisibleBranches(session, projectId).Count() >= ConversationBranchLimits.BranchesPerConversation)
            throw Fail.Validation($"A conversation may hold at most {ConversationBranchLimits.BranchesPerConversation} branches.", "branches");
        // Deleted branches retain their ordinals.
        return (session.Query<ConversationBranch>().Where(row => row.ProjectId == projectId)
            .Max(row => (int?)row.Ordinal) ?? 0) + 1;
    }

    public static void ValidateNewBranchStart(bool isAdmin, Guid? branchId, Guid? expectedBranchId, StartSideQuestionInput? sideQuestion)
    {
        if (!isAdmin)
            throw Fail.Forbidden("Only the desktop user can start a new branch.");
        if (branchId is not null)
            throw Fail.Validation("Starting a new branch must not specify branch_id.", "branch_id");
        if (expectedBranchId is not null)
            throw Fail.Validation("Starting a new branch must not specify expected_branch_id.", "expected_branch_id");
        if (sideQuestion is not null)
            throw Fail.Validation("Choose either a new branch or a side question.", "side_question");
    }

    /// <summary>
    /// Validates atomic side-question start metadata (conversation-branches.md §5).
    /// Returns the locked recipient (null for the default direct friend).
    /// </summary>
    public static Guid? ValidateSideQuestionStart(
        IDataSession session,
        Project project,
        StartSideQuestionInput sideQuestion,
        bool checkExistence = true)
    {
        if (project.IsTaskConversation)
            throw Fail.InvalidTransition("Side questions are not available in task conversations.");
        if (sideQuestion.SourceBranchId == Guid.Empty)
            throw Fail.Validation("A side question requires a source branch.", "side_question.source_branch_id");
        if (sideQuestion.SourceMessageId is { } sourceMessageId && sourceMessageId == Guid.Empty)
            throw Fail.Validation("side_question.source_message_id must not be empty.", "side_question.source_message_id");

        Guid targetAgentId;
        if (project.IsDirect)
        {
            if (project.DirectAgentId is not { } directAgent)
                throw Fail.InvalidTransition("The direct conversation has no target friend.");
            targetAgentId = sideQuestion.RecipientAgentId ?? directAgent;
        }
        else
        {
            if (sideQuestion.RecipientAgentId is not { } recipient || recipient == Guid.Empty)
                throw Fail.Validation("请为旁问选择一位好友。", "side_question.recipient_agent_id");
            targetAgentId = recipient;
        }

        var defaultDirect = project.IsDirect && targetAgentId == project.DirectAgentId;
        if (!checkExistence)
            return defaultDirect ? null : targetAgentId;

        var sourceBranchExists = session.QueryNoTracking<ConversationBranch>().Any(branch =>
            branch.ProjectId == project.Id && branch.BranchId == sideQuestion.SourceBranchId && branch.DeletedAt == null);
        if (!sourceBranchExists)
            throw Fail.NotFound("Branch");

        if (sideQuestion.SourceMessageId is { } anchorId)
        {
            var anchorVisible = VisibleSideQuestionSources(session, project.Id)
                .Any(message => message.BranchId == sideQuestion.SourceBranchId && message.Id == anchorId);
            if (!anchorVisible)
                throw Fail.NotFound("Message");
        }

        var member = session.QueryNoTracking<ProjectMember>()
            .SingleOrDefault(item => item.ProjectId == project.Id && item.AgentId == targetAgentId);
        if (project.IsDirect && !defaultDirect && member?.ScopeBranchId is null)
            throw Fail.Validation("旁问只能发给当前私聊好友。", "side_question.recipient_agent_id");
        if (member is null)
            throw Fail.Validation("The target agent is not a member of this project.", "side_question.recipient_agent_id");

        if (member.ScopeBranchId is { } scopeBranchId && scopeBranchId != sideQuestion.SourceBranchId)
            throw Fail.NotFound("Member");

        var agent = session.QueryNoTracking<Agent>().SingleOrDefault(item => item.Id == targetAgentId);
        if (agent is null || agent.Archived)
            throw Fail.Validation("The target agent is archived or missing.", "side_question.recipient_agent_id");

        return defaultDirect ? null : targetAgentId;
    }

    // Imported messages can be visible without a branch row, but a side question needs a navigable source.
    public static IQueryable<Message> VisibleSideQuestionSources(IDataSession session, Guid projectId) =>
        VisibleMessages(session).Where(message => message.ProjectId == projectId &&
            session.QueryNoTracking<ConversationBranch>().Any(branch => branch.ProjectId == projectId &&
                branch.BranchId == message.BranchId && branch.DeletedAt == null));

    private static (HashSet<Guid> VisibleMessageIds, HashSet<Guid> VisibleBranchOnlySideQuestionIds) VisibleSources(
        IDataSession session, Guid projectId, IReadOnlyList<ConversationBranch> branches)
    {
        var messageIds = branches.Where(row => row.SideQuestionSourceMessageId.HasValue)
            .Select(row => row.SideQuestionSourceMessageId!.Value).Distinct().ToArray();
        var visibleMessageIds = messageIds.Length == 0 ? [] : VisibleSideQuestionSources(session, projectId)
            .Where(message => messageIds.Contains(message.Id)).Select(message => message.Id).ToHashSet();

        var anchorless = branches
            .Where(row => row.SideQuestionSourceBranchId.HasValue && !row.SideQuestionSourceMessageId.HasValue)
            .ToList();
        var visibleBranchOnly = new HashSet<Guid>();
        if (anchorless.Count > 0)
        {
            var sourceBranchIds = anchorless.Select(row => row.SideQuestionSourceBranchId!.Value).Distinct().ToArray();
            var liveSources = session.QueryNoTracking<ConversationBranch>()
                .Where(row => row.ProjectId == projectId && row.DeletedAt == null && sourceBranchIds.Contains(row.BranchId))
                .Select(row => new { row.BranchId, row.HistoryClearedAfterSeq })
                .ToDictionary(row => row.BranchId, row => row.HistoryClearedAfterSeq);
            var clearedSideBranchIds = anchorless
                .Where(row => liveSources.TryGetValue(row.SideQuestionSourceBranchId!.Value, out var cleared) && cleared > 0)
                .Select(row => row.BranchId)
                .ToArray();
            var firstSeqs = clearedSideBranchIds.Length == 0
                ? new Dictionary<Guid, long>()
                : (from message in session.QueryNoTracking<Message>()
                   join created in session.QueryNoTracking<EventRecord>() on message.Id equals created.EntityId
                   where message.ProjectId == projectId && clearedSideBranchIds.Contains(message.BranchId)
                         && created.ProjectId == projectId && created.Type == "message.created"
                   group created.Seq by message.BranchId into grouped
                   select new { BranchId = grouped.Key, FirstSeq = grouped.Min() })
                  .ToDictionary(item => item.BranchId, item => item.FirstSeq);

            foreach (var row in anchorless)
            {
                if (!liveSources.TryGetValue(row.SideQuestionSourceBranchId!.Value, out var clearedAfterSeq)) continue;
                if (clearedAfterSeq == 0 || (firstSeqs.TryGetValue(row.BranchId, out var firstSeq) && firstSeq > clearedAfterSeq))
                    visibleBranchOnly.Add(row.BranchId);
            }
        }

        return (visibleMessageIds, visibleBranchOnly);
    }

    private static ConversationBranchView View(ConversationBranch branch, Guid activeBranchId,
        bool showSourceBranch, bool showSourceMessage) => new()
    {
        BranchId = branch.BranchId,
        ProjectId = branch.ProjectId,
        SideQuestionSourceBranchId = showSourceBranch ? branch.SideQuestionSourceBranchId : null,
        SideQuestionSourceMessageId = showSourceMessage ? branch.SideQuestionSourceMessageId : null,
        IsSideQuestion = branch.IsSideQuestion,
        SideQuestionRecipientAgentId = branch.SideQuestionRecipientAgentId,
        Ordinal = branch.Ordinal,
        Title = branch.Title,
        TitleIsCustom = branch.CustomTitle is not null,
        IsActive = branch.BranchId == activeBranchId,
        MessageCount = branch.MessageCount,
        WorkspacePath = branch.WorkspacePath,
        WorkspaceFolderLocked = branch.LastMessageAt is not null,
        HistoryClearedAfterSeq = branch.HistoryClearedAfterSeq,
        CreatedAt = branch.CreatedAt,
        LastActiveAt = branch.LastActiveAt,
        Version = branch.Version,
        NotifyUnmentionedMembers = branch.NotifyUnmentionedMembers
    };

    private static ConversationBranchView View(ConversationBranch branch, Guid activeBranchId,
        HashSet<Guid> visibleMessageIds, HashSet<Guid> visibleBranchOnlySideQuestionIds)
    {
        var showSourceMessage = branch.SideQuestionSourceMessageId is { } id && visibleMessageIds.Contains(id);
        var showSourceBranch = branch.SideQuestionSourceMessageId.HasValue
            ? showSourceMessage
            : branch.SideQuestionSourceBranchId.HasValue && visibleBranchOnlySideQuestionIds.Contains(branch.BranchId);
        return View(branch, activeBranchId, showSourceBranch, showSourceMessage);
    }

    /// <summary>View for a branch freshly created in the current write transaction (before events flush).</summary>
    public static ConversationBranchView ViewNewBranch(ConversationBranch branch, Guid activeBranchId) =>
        View(branch, activeBranchId,
            showSourceBranch: branch.SideQuestionSourceBranchId.HasValue,
            showSourceMessage: branch.SideQuestionSourceMessageId.HasValue);

    public static ConversationBranchView View(IDataSession session, Project project, ConversationBranch branch)
    {
        var (visibleMessageIds, visibleBranchOnly) = VisibleSources(session, project.Id, [branch]);
        var summaries = BranchTraceSummaries.ForProject(session, project, [branch]);
        return View(branch, project.ActiveBranchId, visibleMessageIds, visibleBranchOnly) with
        {
            EstimatedTokens = BranchTokenEstimates.ForProject(session, project, [branch])[branch.BranchId],
            LatestTraceSummary = summaries.GetValueOrDefault(branch.BranchId)
        };
    }

    public static ConversationBranchesView ListView(IDataSession session, Project project, DateTimeOffset now, bool includeWorkspace = true)
    {
        var rows = VisibleBranches(session, project.Id).ToList();
        var (visibleMessageIds, visibleBranchOnly) = VisibleSources(session, project.Id, rows);
        var estimates = BranchTokenEstimates.ForProject(session, project, rows);
        var summaries = includeWorkspace ? BranchTraceSummaries.ForProject(session, project, rows) : null;
        var sessions = BranchSessionProjections.List(session, project, now);
        var background = BranchSessionProjections.CurrentRunningBackgroundTasks(session).Where(item => item.ProjectId == project.Id).ToList();
        var ordered = rows.OrderByDescending(branch => branch.BranchId == project.ActiveBranchId)
            .ThenByDescending(branch => branch.LastActiveAt).ThenByDescending(branch => branch.Ordinal)
            .Select(branch => View(branch, project.ActiveBranchId, visibleMessageIds, visibleBranchOnly) with
            { WorkspacePath = includeWorkspace ? branch.WorkspacePath : null,
                WorkspaceFolderLocked = includeWorkspace ? branch.LastMessageAt is not null : null,
                SessionSummary = BranchSessionProjections.Summary(sessions, branch.BranchId, background),
                EstimatedTokens = estimates[branch.BranchId],
                LatestTraceSummary = summaries?.GetValueOrDefault(branch.BranchId) }).ToArray();
        return new ConversationBranchesView
        {
            ProjectId = project.Id,
            ActiveBranchId = project.ActiveBranchId,
            BranchRevision = project.BranchRevision,
            Branches = ordered
        };
    }

    public static ParticipationBranchView ParticipationView(IDataSession session, Project project) =>
        ParticipationView(session, project, project.ActiveBranchId);

    /// <summary>branch-sessions.md §5: the branch a branch session's context belongs to.</summary>
    public static ParticipationBranchView ParticipationView(IDataSession session, Project project, Guid branchId)
    {
        var branch = session.QueryNoTracking<ConversationBranch>().Single(item => item.BranchId == branchId);
        return new ParticipationBranchView
        {
            BranchId = branch.BranchId, Ordinal = branch.Ordinal, Title = branch.Title, BranchRevision = project.BranchRevision
        };
    }

    /// <summary>§2: 1–60 UTF-16 units after trimming, no control characters, valid Unicode; null keeps/returns the automatic title.</summary>
    public static string? ValidateTitle(string? title)
    {
        if (title is null) return null;
        var trimmed = title.Trim();
        if (trimmed.Length is 0 or > ConversationBranchLimits.TitleMaxLength || trimmed.Any(char.IsControl))
            throw Fail.Validation($"title must be 1-{ConversationBranchLimits.TitleMaxLength} characters without control characters.", "title");
        for (var index = 0; index < trimmed.Length; index++)
        {
            if (char.IsHighSurrogate(trimmed[index]))
            {
                if (++index >= trimmed.Length || !char.IsLowSurrogate(trimmed[index])) throw Fail.Validation("title must be valid Unicode.", "title");
            }
            else if (char.IsLowSurrogate(trimmed[index])) throw Fail.Validation("title must be valid Unicode.", "title");
        }
        return trimmed;
    }

    /// <summary>
    /// §5.2 for one automatic route: busy, active-run and capability checks of a create/switch. An offline route
    /// never blocks; its unanswered request is superseded by the new one.
    /// </summary>
    public static void RequireCanSwitch(CommandContext context, ProjectMember member)
    {
        var activeRuns = (from run in context.Session.Query<Run>()
                          join task in context.Session.Query<TaskItem>() on run.TaskId equals task.Id
                          where task.ProjectId == member.ProjectId && run.AgentId == member.AgentId
                          select run.ExecutionState).ToList();
        if (activeRuns.Any(RunStateRules.IsActive))
            throw new BusinessException(BusinessErrorCodes.ActiveRunExists,
                "Finish or stop the active execution before changing the conversation branch.",
                new Dictionary<string, object?> { ["membership_id"] = member.MembershipId });

        var report = context.Session.Query<ReceiverReport>()
            .SingleOrDefault(item => item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId &&
                                    item.ConnectorId == member.ParticipationConnectorId);
        if (report is null) return;
        ReceiverReportCommand? state;
        try { state = JsonSerializer.Deserialize<ReceiverReportCommand>(report.StateJson, StoredOptions); }
        catch (JsonException) { state = null; }
        if (state is null || !state.Capabilities.TryGetValue(ReceiverCapabilityKeys.WorkspaceSessions, out var capability) ||
            capability is null || capability.State != ReceiverCapabilityStates.Supported)
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                "A member's receiver does not support workspace sessions, so it cannot follow a branch change.",
                new Dictionary<string, object?> { ["membership_id"] = member.MembershipId });

        var lease = context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == report.ConnectorId);
        var online = report.StoppedAt is null && lease?.IsHeldBy(report.ReceiverInstanceId, context.Now) == true;
        if (!online) return;
        var workspace = WorkspaceBindings.Receipt(member);
        var answered = workspace is not null && workspace.Generation == member.SessionGeneration && workspace.RequestId == member.SessionRequestId;
        if (member.SessionRequestId is not null && !answered)
            throw Busy(member, "A member's receiver has not answered its previous session request yet.");
        var recoveringFailure = answered && workspace!.State == "failed";
        if (state.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser ||
            (state.Activity == ReceiverActivities.Queued && !recoveringFailure) ||
            state.Queue.InFlight > 0 || (state.Queue.Queued > 0 && !recoveringFailure) || state.Queue.WaitingUser > 0)
            throw Busy(member, "A member's receiver is busy; wait for the current turn to finish.");
    }

    private static BusinessException Busy(ProjectMember member, string text) =>
        new(BusinessErrorCodes.ResourceBusy, text, new Dictionary<string, object?> { ["membership_id"] = member.MembershipId });
}
