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

    // Imported messages can be visible without a branch row, but a side question needs a navigable source.
    public static IQueryable<Message> VisibleSideQuestionSources(IDataSession session, Guid projectId) =>
        VisibleMessages(session).Where(message => message.ProjectId == projectId &&
            session.QueryNoTracking<ConversationBranch>().Any(branch => branch.ProjectId == projectId &&
                branch.BranchId == message.BranchId && branch.DeletedAt == null));

    private static HashSet<Guid> VisibleSourceIds(IDataSession session, Guid projectId, IReadOnlyList<ConversationBranch> branches)
    {
        var ids = branches.Where(row => row.SideQuestionSourceMessageId.HasValue)
            .Select(row => row.SideQuestionSourceMessageId!.Value).Distinct().ToArray();
        return ids.Length == 0 ? [] : VisibleSideQuestionSources(session, projectId)
            .Where(message => ids.Contains(message.Id)).Select(message => message.Id).ToHashSet();
    }

    private static ConversationBranchView View(ConversationBranch branch, Guid activeBranchId, HashSet<Guid> visibleSourceIds)
    {
        var showSource = branch.SideQuestionSourceMessageId is { } id && visibleSourceIds.Contains(id);
        return new()
        {
            BranchId = branch.BranchId,
            ProjectId = branch.ProjectId,
            SideQuestionSourceBranchId = showSource ? branch.SideQuestionSourceBranchId : null,
            SideQuestionSourceMessageId = showSource ? branch.SideQuestionSourceMessageId : null,
            IsSideQuestion = branch.SideQuestionSourceMessageId.HasValue,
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
    }

    public static ConversationBranchView View(IDataSession session, Project project, ConversationBranch branch) =>
        View(branch, project.ActiveBranchId, VisibleSourceIds(session, project.Id, [branch])) with
        { EstimatedTokens = BranchTokenEstimates.ForProject(session, project, [branch])[branch.BranchId] };

    public static ConversationBranchesView ListView(IDataSession session, Project project, DateTimeOffset now, bool includeWorkspace = true)
    {
        var rows = session.QueryNoTracking<ConversationBranch>().Where(branch => branch.ProjectId == project.Id && branch.DeletedAt == null).ToList();
        var visibleSourceIds = VisibleSourceIds(session, project.Id, rows);
        var estimates = BranchTokenEstimates.ForProject(session, project, rows);
        var sessions = BranchSessionProjections.List(session, project, now);
        var background = BranchSessionProjections.CurrentRunningBackgroundTasks(session).Where(item => item.ProjectId == project.Id).ToList();
        var ordered = rows.OrderByDescending(branch => branch.BranchId == project.ActiveBranchId)
            .ThenByDescending(branch => branch.LastActiveAt).ThenByDescending(branch => branch.Ordinal)
            .Select(branch => View(branch, project.ActiveBranchId, visibleSourceIds) with
            { WorkspacePath = includeWorkspace ? branch.WorkspacePath : null,
                WorkspaceFolderLocked = includeWorkspace ? branch.LastMessageAt is not null : null,
                SessionSummary = BranchSessionProjections.Summary(sessions, branch.BranchId, background),
                EstimatedTokens = estimates[branch.BranchId] }).ToArray();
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
