using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.FreeCollaboration;
using HarnessHub.Application.Mapping;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Security;
using HarnessHub.Application.Serialization;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Branches;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class QueryService : IQueryService
{
    private readonly IDataSessionFactory sessions;
    private readonly IPrincipalAccessor accessor;
    private readonly HarnessHubServerOptions options;
    private readonly IClock clock;

    public QueryService(
        IDataSessionFactory sessions,
        IPrincipalAccessor accessor,
        HarnessHubServerOptions options,
        IClock clock)
    {
        this.sessions = sessions;
        this.accessor = accessor;
        this.options = options;
        this.clock = clock;
    }

    public async Task<ProjectsResult> GetProjectsAsync(CancellationToken cancellationToken = default, bool includeTaskConversations = false)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var principal = accessor.Current;

        List<Project> projects;
        if (principal.IsAdmin)
        {
            projects = session.QueryNoTracking<Project>()
                .Where(p => p.ArchivedAt == null)
                .OrderBy(p => p.CreatedAt)
                .ToList();
        }
        else
        {
            var memberProjectIds = principal.AgentId is null
                ? new List<Guid>()
                : session.QueryNoTracking<ProjectMember>()
                    .Where(member => member.AgentId == principal.AgentId.Value)
                    .Select(member => member.ProjectId)
                    .ToList();
            var visible = memberProjectIds
                .Where(principal.AllowedProjectIds.Contains)
                .Distinct()
                .ToArray();

            projects = session.QueryNoTracking<Project>()
                .Where(p => visible.Contains(p.Id) && p.ArchivedAt == null)
                .OrderBy(p => p.CreatedAt)
                .ToList();
        }

        var groups = session.QueryNoTracking<Project>().Where(project => project.ArchivedAt == null).ToDictionary(project => project.Id);
        projects = projects.Where(project => (includeTaskConversations || !project.IsTaskConversation) &&
            (!project.IsTaskConversation || (groups.ContainsKey(project.GroupProjectId!.Value) &&
                (principal.IsAdmin || ProjectMembership.IsActiveMember(session, project.GroupProjectId.Value, principal.AgentId!.Value))))).ToList();
        var userCallNames = AuthorNames.UserCallNames(session);
        return new ProjectsResult { Projects = projects.Select(project => ConnectorProjectView(session, project, userCallNames) with
            { ActiveTaskConversationCount = CountActiveTaskConversations(session, project.Id) }).ToArray() };
    }

    public Task<ParticipationContextView> GetParticipationContextAsync(
        Guid projectId,
        Guid membershipId,
        CancellationToken cancellationToken = default) =>
        GetParticipationContextAsync(projectId, membershipId, null, cancellationToken);

    /// <summary>branch-sessions.md §5: <paramref name="branchId"/> selects one of the route's open sessions; omitted = conversation-branches.md behaviour.</summary>
    public async Task<ParticipationContextView> GetParticipationContextAsync(
        Guid projectId,
        Guid membershipId,
        Guid? branchId,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var principal = accessor.Current;
        if (principal.IsAdmin || principal.AgentId is null || principal.ConnectorId is null)
        {
            throw Fail.Forbidden("Participation context is available only to the selected connector.");
        }

        var project = LoadProject(session, projectId);
        if (!principal.AllowedProjectIds.Contains(projectId))
        {
            throw Fail.NotFound("Project");
        }

        var member = session.QueryNoTracking<ProjectMember>()
            .SingleOrDefault(item => item.ProjectId == projectId && item.AgentId == principal.AgentId.Value)
            ?? throw Fail.NotFound("Membership");
        if (member.MembershipId != membershipId)
        {
            throw new BusinessException(
                BusinessErrorCodes.ParticipationStale,
                "The membership generation is no longer current.");
        }

        if (member.ParticipationConnectorId is null ||
            member.ParticipationConnectorId != principal.ConnectorId)
        {
            throw Fail.Forbidden("Only the selected participation connector may load this context.");
        }

        // branch-sessions.md §5: an explicit branch reads that branch session; it must be open.
        IRouteSession route = member;
        var contextBranch = member.ScopeBranchId ?? project.ActiveBranchId;
        if (!project.HasActiveBranch || (branchId is null && !BranchSessions.HasCurrentBinding(member)))
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "There is no open session in this branch.");
        if (branchId is { } requested)
        {
            route = BranchSessions.Find(session, member, project, requested) ?? throw new BusinessException(
                BusinessErrorCodes.ParticipationStale, "There is no open session in this branch.");
            if (!BranchSessions.IsOpen(route))
                throw new BusinessException(BusinessErrorCodes.ParticipationStale, "There is no open session in this branch.");
            contextBranch = requested;
        }

        const int limit = 50;
        // conversation-branches.md §4: only the context's branch enters the participation context.
        IReadOnlyList<MessageView> messageViews;
        bool truncated;
        if (route.SessionGeneration > 0)
        {
            // When generation > 0, messages[] is always empty and never reads authors or attachments;
            // keep exact Truncated parity without loading bodies, author names, or attachments.
            truncated = ConversationBranches.VisibleMessages(session)
                .Where(message => message.ProjectId == projectId && message.BranchId == contextBranch)
                .Select(message => message.Id)
                .Take(limit + 1)
                .Count() > limit;
            messageViews = Array.Empty<MessageView>();
        }
        else
        {
            var messages = ConversationBranches.VisibleMessages(session)
                .Where(message => message.ProjectId == projectId && message.BranchId == contextBranch)
                .OrderByDescending(message => message.CreatedAt)
                .ThenByDescending(message => message.Id)
                .Take(limit + 1)
                .ToList();
            var contextMessages = messages.Take(limit).ToList();
            var authorNames = AuthorNames.Load(session, contextMessages);
            var contextAttachments = LoadAttachments(session, contextMessages);
            messageViews = contextMessages
                .Select(message => Projections.ToView(
                    message,
                    authorNames.Of(message),
                    attachments: AttachmentsOf(contextAttachments, message)))
                .ToArray();
            truncated = messages.Count > limit;
        }
        var self = session.QueryNoTracking<Agent>().Single(agent => agent.Id == principal.AgentId.Value);
        var eventCursor = session.QueryNoTracking<EventRecord>()
            .Where(record => record.ProjectId == projectId)
            .Select(record => (long?)record.Seq)
            .Max() ?? 0;

        return new ParticipationContextView
        {
            Workspace = WorkspaceBindings.ToView(session, member, route, project),
            Branch = ConversationBranches.ParticipationView(session, project, contextBranch),
            MembershipId = member.MembershipId,
            AgentId = principal.AgentId.Value,
            ConnectorId = principal.ConnectorId.Value,
            AgentName = self.Name,
            Role = !self.HasRoleSnapshot
                ? null
                : new ParticipationRoleView
                {
                    Key = self.Role,
                    DisplayName = self.RoleDisplayName ?? string.Empty,
                    Prompt = self.RolePrompt,
                    Version = self.RoleVersion > 0 ? self.RoleVersion : 1
                },
            AgentPreferences = self.Responsibilities,
            AgentVersion = self.Version,
            ShowThoughts = self.ShowThoughts,
            Project = ConnectorProjectView(session, project),
            Permissions = principal.Permissions.OrderBy(item => item, StringComparer.Ordinal).ToArray(),
            ContextVersion = branchId is null
                ? ConversationBranches.ContextVersion(project, eventCursor)
                : ConversationBranches.ContextVersion(project, eventCursor, contextBranch, route.SessionGeneration),
            GeneratedAt = clock.UtcNow,
            Messages = messageViews,
            // Delegation records remain available to legacy readers, not in new model context.
            Tasks = [],
            Reviews = [],
            Truncated = truncated,
            MaterialGaps = ["Artifact locations are references; file contents are not included."]
        };
    }

    public async Task<MembersResult> GetMembersAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var project = LoadProject(session, projectId);
        return BuildMembers(session, project, projectId);
    }

    public async Task<FriendClonePreviewView> GetFriendClonePreviewAsync(Guid projectId, FriendClonePreviewQuery query,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        return AdminService.Preview(session, projectId, query, requireDesktop: false);
    }

    public async Task<MembersResult> GetBranchMembersAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var project = LoadProject(session, projectId);
        var branch = session.QueryNoTracking<ConversationBranch>().SingleOrDefault(item =>
                item.ProjectId == projectId && item.BranchId == branchId && item.DeletedAt == null)
            ?? throw Fail.NotFound("Conversation branch");
        var members = BuildMembers(session, project, projectId);
        return members with
        {
            Members = members.Members.Where(member => BranchScope.Includes(branch, member.ScopeBranchId, member.AgentId)).ToArray()
        };
    }

    private MembersResult BuildMembers(IDataSession session, Project project, Guid projectId)
    {
        var members = ProjectMembership.ReadMembers(session, project, projectId);
        var attached = AttachReceivers(session, projectId, members.Members);
        var agentIds = attached.Select(member => member.AgentId).ToArray();
        var clones = session.QueryNoTracking<FriendCloneState>()
            .Where(item => agentIds.Contains(item.AgentId)).ToDictionary(item => item.AgentId);
        return members with
        {
            Members = attached.Select(member => clones.TryGetValue(member.AgentId, out var clone)
                ? member with
                {
                    ScopeBranchId = clone.BranchId,
                    SourceAgentId = clone.SourceAgentId,
                    CloneStartState = clone.StartState,
                    CloneStartDetail = clone.StartDetail
                }
                : member).ToArray()
        };
    }

    public Task<PageResult<MessageView>> GetMessagesAsync(
        Guid projectId,
        string? before,
        Guid? threadId,
        CancellationToken cancellationToken = default) =>
        ReadMessagesAsync(projectId, null, before, threadId, flatTimeline: false, cancellationToken);

    public Task<PageResult<MessageView>> GetBranchMessagesAsync(
        Guid projectId,
        Guid branchId,
        string? before,
        Guid? threadId,
        CancellationToken cancellationToken = default) =>
        ReadMessagesAsync(projectId, branchId, before, threadId, flatTimeline: false, cancellationToken);

    public Task<PageResult<MessageView>> GetTimelineMessagesAsync(
        Guid projectId,
        Guid? branchId,
        string? before,
        CancellationToken cancellationToken = default) =>
        ReadMessagesAsync(projectId, branchId, before, null, flatTimeline: true, cancellationToken);

    private async Task<PageResult<MessageView>> ReadMessagesAsync(
        Guid projectId, Guid? branchId, string? before, Guid? threadId, bool flatTimeline, CancellationToken cancellationToken)
    {
        var desktopOnly = branchId.HasValue || flatTimeline;
        if (desktopOnly && !accessor.Current.IsAdmin)
            throw Fail.Forbidden("Only the desktop user may browse branch history or the flat message timeline.");

        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var project = LoadProject(session, projectId);
        if (branchId is null && !project.HasActiveBranch)
            return new PageResult<MessageView> { Items = [], EventCursor = ProjectEventCursor(session, projectId) };
        if (branchId is { } requested && !session.QueryNoTracking<ConversationBranch>().Any(branch =>
            branch.ProjectId == projectId && branch.BranchId == requested && branch.DeletedAt == null))
            throw Fail.NotFound("Conversation branch");

        return ReadBranchMessages(session, project, branchId ?? project.ActiveBranchId, before, threadId,
            requireBoundCursor: desktopOnly, flatTimeline);
    }

    private PageResult<MessageView> ReadBranchMessages(
        IDataSession session, Project project, Guid branchId, string? before, Guid? threadId, bool requireBoundCursor, bool flatTimeline)
    {
        var projectId = project.Id;
        DateTimeOffset? beforeAt = null;
        Guid beforeId = default;
        if (!string.IsNullOrWhiteSpace(before))
        {
            if (!CursorCodec.TryDecode(before, out var decodedAt, out var decodedId, out var cursorBranch))
            {
                throw new BusinessException(BusinessErrorCodes.InvalidCursor, "before is not a valid message cursor.");
            }

            if ((requireBoundCursor && cursorBranch is null) || (cursorBranch is { } boundBranch && boundBranch != branchId))
                throw ConversationBranches.Conflict(project, "The cursor belongs to another branch; read from the start.");
            beforeAt = decodedAt;
            beforeId = decodedId;
        }

        if (threadId is { } requestedThread)
        {
            var threadBranch = ConversationBranches.VisibleMessages(session).Where(m => m.Id == requestedThread && m.ProjectId == projectId)
                .Select(m => (Guid?)m.BranchId).SingleOrDefault();
            if (threadBranch is { } owner && owner != branchId)
                throw ConversationBranches.Conflict(project, "The thread belongs to another branch.");
            if (requireBoundCursor && threadBranch is null)
                throw Fail.NotFound("Thread");
        }

        var query = ConversationBranches.VisibleMessages(session).Where(m => m.ProjectId == projectId && m.BranchId == branchId);
        if (threadId is { } root)
            query = query.Where(m => m.Id == root || m.ParentMessageId == root);
        else if (!flatTimeline)
            query = query.Where(m => m.ParentMessageId == null);

        var pageSize = options.PageSizeEffective;
        var ordered = query.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id);

        // Guid comparison is not translated by the SQLite provider, so ties on the
        // millisecond timestamp are filtered in memory after a narrow SQL fetch.
        var rows = beforeAt is null
            ? ordered.Take(pageSize + 1).ToList()
            : ordered
                .Where(m => m.CreatedAt < beforeAt.Value)
                .Take(pageSize + 1)
                .ToList();

        if (beforeAt is not null)
        {
            var ties = query
                .Where(m => m.CreatedAt == beforeAt.Value)
                .ToList()
                .Where(m => m.Id.CompareTo(beforeId) < 0)
                .OrderByDescending(m => m.Id);

            rows = rows
                .Concat(ties)
                .OrderByDescending(m => m.CreatedAt)
                .ThenByDescending(m => m.Id)
                .Take(pageSize + 1)
                .ToList();
        }

        var hasMore = rows.Count > pageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        rows.Reverse();

        var names = AuthorNames.Load(session, rows);
        var replyStats = LoadReplyStats(session, rows);
        var attachments = LoadAttachments(session, rows);
        var cardRows = rows.Where(message => message.ParentMessageId is null).ToArray();
        var cards = LoadHistoryCards(session, projectId, cardRows);
        var eventCursor = ProjectEventCursor(session, projectId);

        return new PageResult<MessageView>
        {
            Items = rows.Select(m =>
            {
                var (replyCount, lastReplyAt) = ReplyStatsOf(replyStats, m);
                return Projections.ToView(
                    m,
                    names.Of(m),
                    replyCount,
                    lastReplyAt,
                    AttachmentsOf(attachments, m)) with { DesktopInteraction = cards.GetValueOrDefault(m.Id) };
            }).ToArray(),
            NextCursor = hasMore && rows.Count > 0 ? CursorCodec.Encode(rows[0].CreatedAt, rows[0].Id, branchId) : null,
            EventCursor = eventCursor
        };
    }

    private static long ProjectEventCursor(IDataSession session, Guid projectId) =>
        session.QueryNoTracking<EventRecord>()
            .Where(record => record.ProjectId == projectId)
            .Select(record => (long?)record.Seq)
            .Max() ?? 0;

    /// <summary>
    /// conversation-branches.md §4: a delegation's handoff history belongs to its first branch only, so a connector
    /// reading the scope while a later branch is active gets no task_history (task_description stays).
    /// </summary>
    private ProjectView ConnectorProjectView(IDataSession session, Project project, IReadOnlyDictionary<Guid, string?>? userCallNames = null)
    {
        var view = userCallNames is null
            ? Projections.ToView(session, project)
            : Projections.ToView(project, userCallNames.GetValueOrDefault(project.TeamId), Projections.MessageCount(session, project.Id));
        if (accessor.Current.IsAdmin) return view;
        // Receivers from before per-member directories fall back to this field in generation 0.
        if (project.ReceiversLocked) view = view with { Repository = null };
        if (project.TaskHistory is null) return view;
        var ordinal = session.QueryNoTracking<ConversationBranch>().Where(branch => branch.BranchId == project.ActiveBranchId)
            .Select(branch => branch.Ordinal).SingleOrDefault();
        return ordinal == 1 ? view : view with { TaskHistory = null };
    }

    public async Task<PageResult<TaskSummaryView>> GetTasksAsync(
        Guid projectId,
        string? state,
        string? cursor,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);

        TaskState? stateFilter = null;
        if (!string.IsNullOrWhiteSpace(state))
        {
            stateFilter = ParseTaskState(state);
            if (stateFilter is null)
            {
                throw Fail.Validation("state is not a valid task state.", "state");
            }
        }

        DateTimeOffset? afterAt = null;
        Guid afterId = default;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!CursorCodec.TryDecode(cursor, out var decodedAt, out var decodedId))
            {
                throw new BusinessException(BusinessErrorCodes.InvalidCursor, "cursor is not a valid task cursor.");
            }

            afterAt = decodedAt;
            afterId = decodedId;
        }

        var visibleProjects = VisibleTaskProjects(session, projectId);
        var taskProjectIds = visibleProjects.Keys.ToArray();
        var query = session.QueryNoTracking<TaskItem>().Where(t => t.ProjectId == projectId ||
            (taskProjectIds.Contains(t.ProjectId) && t.ParentTaskId == null));
        if (stateFilter is not null)
        {
            query = query.Where(t => t.State == stateFilter.Value);
        }

        var pageSize = options.PageSizeEffective;
        var ordered = query.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id);
        var rows = afterAt is null
            ? ordered.Take(pageSize + 1).ToList()
            : ordered
                .Where(t => t.CreatedAt > afterAt.Value)
                .Take(pageSize + 1)
                .ToList();

        if (afterAt is not null)
        {
            var ties = query
                .Where(t => t.CreatedAt == afterAt.Value)
                .ToList()
                .Where(t => t.Id.CompareTo(afterId) > 0)
                .OrderBy(t => t.Id);

            rows = ties
                .Concat(rows)
                .OrderBy(t => t.CreatedAt)
                .ThenBy(t => t.Id)
                .Take(pageSize + 1)
                .ToList();
        }

        var hasMore = rows.Count > pageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var ownerIds = rows.Where(t => t.OwnerAgentId is not null).Select(t => t.OwnerAgentId!.Value).Distinct().ToArray();
        var names = session.QueryNoTracking<Agent>()
            .Where(a => ownerIds.Contains(a.Id))
            .ToDictionary(a => a.Id, a => a.Name);

        return new PageResult<TaskSummaryView>
        {
            Items = rows
                .Select(t => ToTaskSummary(t, t.OwnerAgentId is null ? null : names.GetValueOrDefault(t.OwnerAgentId.Value), visibleProjects))
                .ToArray(),
            NextCursor = hasMore && rows.Count > 0 ? CursorCodec.Encode(rows[^1].CreatedAt, rows[^1].Id) : null
        };
    }

    public async Task<TaskDetailView> GetTaskAsync(Guid projectId, Guid taskId, CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);

        var visibleProjects = VisibleTaskProjects(session, projectId);
        var taskProjectIds = visibleProjects.Keys.ToArray();
        var task = session.QueryNoTracking<TaskItem>()
            .SingleOrDefault(t => t.Id == taskId && (t.ProjectId == projectId || taskProjectIds.Contains(t.ProjectId)))
            ?? throw Fail.NotFound("Task");

        var ownerName = task.OwnerAgentId is null
            ? null
            : session.QueryNoTracking<Agent>()
                .Where(a => a.Id == task.OwnerAgentId.Value)
                .Select(a => a.Name)
                .SingleOrDefault();

        var children = session.QueryNoTracking<TaskItem>()
            .Where(t => t.ParentTaskId == task.Id)
            .OrderBy(t => t.CreatedAt)
            .ToList();

        var childOwnerIds = children.Where(c => c.OwnerAgentId is not null).Select(c => c.OwnerAgentId!.Value).Distinct().ToArray();
        var childOwners = session.QueryNoTracking<Agent>()
            .Where(a => childOwnerIds.Contains(a.Id))
            .ToDictionary(a => a.Id, a => a.Name);

        var dependencies = session.QueryNoTracking<TaskDependency>()
            .Where(d => d.TaskId == task.Id)
            .Select(d => d.DependsOnId)
            .ToList();

        var runs = session.QueryNoTracking<Run>().Where(r => r.TaskId == task.Id).OrderBy(r => r.AttemptNumber).ToList();
        var artifacts = session.QueryNoTracking<Artifact>().Where(a => a.TaskId == task.Id).OrderBy(a => a.CreatedAt).ToList();
        var reviews = session.QueryNoTracking<Review>().Where(r => r.TaskId == task.Id).OrderBy(r => r.CreatedAt).ToList();
        var waits = session.QueryNoTracking<TaskWait>().Where(w => w.TaskId == task.Id).OrderBy(w => w.CreatedAt).ToList();
        var handoffs = session.QueryNoTracking<Handoff>().Where(h => h.TaskId == task.Id).OrderBy(h => h.CreatedAt).ToList();
        var approvals = session.QueryNoTracking<ExecutionApproval>()
            .Where(item => item.TaskId == task.Id)
            .ToList()
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.Id)
            .ToList();
        var approvalNames = FreeCollaborationRules.AgentNames(
            session,
            approvals.Select(item => (Guid?)item.ExecutorAgentId).ToArray());
        var approvalTitles = new Dictionary<Guid, string> { [task.Id] = task.Title };

        return new TaskDetailView
        {
            Task = ToTaskSummary(task, ownerName, visibleProjects),
            Description = task.Description,
            Acceptance = task.Acceptance.Select(text => new HarnessHub.Contracts.Commands.AcceptanceCriterion { Text = text }).ToArray(),
            RequiredChecks = task.RequiredChecks
                .Select(c => new HarnessHub.Contracts.Commands.RequiredCheck
                {
                    CheckId = c.CheckId,
                    EvidenceKind = c.EvidenceKind
                })
                .ToArray(),
            Dependencies = dependencies,
            Children = children
                .Select(c => Projections.ToSummary(
                    c,
                    c.OwnerAgentId is null ? null : childOwners.GetValueOrDefault(c.OwnerAgentId.Value)))
                .ToArray(),
            Runs = runs.Select(Projections.ToView).ToArray(),
            Artifacts = artifacts.Select(Projections.ToView).ToArray(),
            Reviews = reviews.Select(Projections.ToView).ToArray(),
            Waits = waits.Select(Projections.ToView).ToArray(),
            Handoffs = handoffs.Select(Projections.ToView).ToArray(),
            ExecutionApprovals = approvals
                .Select(item => FreeCollaborationRules.ToView(item, approvalNames, approvalTitles))
                .ToArray()
        };
    }

    public async Task<PageResult<InboxItemView>> GetInboxAsync(
        Guid projectId,
        long after,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);

        var principal = accessor.Current;
        if (principal.IsAdmin || principal.AgentId is null)
        {
            return new PageResult<InboxItemView> { Items = Array.Empty<InboxItemView>() };
        }

        if (after < 0)
        {
            throw Fail.Validation("after must be non-negative.", "after");
        }

        var pageSize = options.PageSizeEffective;
        var membership = session.QueryNoTracking<ProjectMember>().Single(member =>
            member.ProjectId == projectId && member.AgentId == principal.AgentId.Value);
        var membershipId = membership.MembershipId;
        var selectedConnectorId = membership.ParticipationConnectorId;
        var rows = (
            from inbox in session.QueryNoTracking<InboxEntry>()
            join evt in session.QueryNoTracking<EventRecord>() on inbox.EventSeq equals evt.Seq
            where inbox.RecipientAgentId == principal.AgentId.Value &&
                  evt.ProjectId == projectId &&
                  inbox.EventSeq > after &&
                  ((inbox.MembershipId == null && inbox.ConnectorId == null) ||
                   (inbox.MembershipId == membershipId && inbox.ConnectorId == selectedConnectorId &&
                    inbox.ConnectorId == principal.ConnectorId))
            orderby inbox.EventSeq
            select new { inbox, evt })
            .Take(pageSize + 1)
            .ToList();

        var hasMore = rows.Count > pageSize;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        return new PageResult<InboxItemView>
        {
            Items = rows.Select(row => new InboxItemView
            {
                EventSeq = row.evt.Seq,
                EventId = row.evt.EventId,
                EventType = row.evt.Type,
                EntityId = row.evt.EntityId,
                PayloadJson = row.evt.PayloadJson,
                CreatedAt = row.evt.CreatedAt,
                AcknowledgedAt = row.inbox.AcknowledgedAt,
                BranchId = row.inbox.BranchId
            }).ToArray(),
            NextCursor = hasMore && rows.Count > 0 ? rows[^1].evt.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture) : null
        };
    }

    private Project LoadProject(IDataSession session, Guid projectId)
    {
        var principal = accessor.Current;
        if (!principal.CanAccess(projectId))
        {
            throw Fail.NotFound("Project");
        }

        // An archived project answers exactly like an unknown one, for the desktop as well.
        var project = session.QueryNoTracking<Project>().SingleOrDefault(p => p.Id == projectId && p.ArchivedAt == null)
            ?? throw Fail.NotFound("Project");

        if (project.IsTaskConversation && (!session.QueryNoTracking<Project>().Any(group => group.Id == project.GroupProjectId && group.ArchivedAt == null) ||
            (!principal.IsAdmin && !ProjectMembership.IsActiveMember(session, project.GroupProjectId!.Value, principal.AgentId!.Value))))
            throw Fail.NotFound("Project");

        if (!principal.IsAdmin &&
            !ProjectMembership.IsMember(session, projectId, principal.AgentId))
        {
            throw Fail.NotFound("Project");
        }

        return project;
    }

    private static TaskState? ParseTaskState(string state) => state switch
    {
        "pending" => TaskState.Pending,
        "ready" => TaskState.Ready,
        "running" => TaskState.Running,
        "waiting" => TaskState.Waiting,
        "in_review" => TaskState.InReview,
        "blocked" => TaskState.Blocked,
        "completed" => TaskState.Completed,
        "failed" => TaskState.Failed,
        "canceled" => TaskState.Canceled,
        _ => null
    };

    /// <summary>Exact reply count and newest reply time for each thread root in <paramref name="messages"/>.</summary>
    private static IReadOnlyDictionary<Guid, (int Count, DateTimeOffset Last)> LoadReplyStats(
        IDataSession session,
        IReadOnlyList<Message> messages)
    {
        var rootIds = messages.Where(message => message.ParentMessageId is null).Select(message => message.Id).ToArray();
        if (rootIds.Length == 0)
        {
            return new Dictionary<Guid, (int Count, DateTimeOffset Last)>();
        }

        return ConversationBranches.VisibleMessages(session)
            .Where(message => message.ParentMessageId != null && rootIds.Contains(message.ParentMessageId.Value))
            .GroupBy(message => message.ParentMessageId)
            .Select(group => new { RootId = group.Key!.Value, Count = group.Count(), Last = group.Max(message => message.CreatedAt) })
            .ToList()
            .ToDictionary(
                group => group.RootId,
                group => (group.Count, group.Last));
    }

    /// <summary>Reply statistics only belong to a root message; a reply carries no count of its own.</summary>
    private static (int Count, DateTimeOffset? Last) ReplyStatsOf(
        IReadOnlyDictionary<Guid, (int Count, DateTimeOffset Last)> stats,
        Message message) =>
        message.ParentMessageId is null && stats.TryGetValue(message.Id, out var value)
            ? (value.Count, value.Last)
            : (0, null);

    /// <summary>One query for the attachments of a whole page, grouped by message and in sender order.</summary>
    private static IReadOnlyDictionary<Guid, IReadOnlyList<MessageAttachment>> LoadAttachments(
        IDataSession session,
        IReadOnlyList<Message> messages)
    {
        var messageIds = messages.Select(message => message.Id).ToArray();
        if (messageIds.Length == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<MessageAttachment>>();
        }

        return session.QueryNoTracking<MessageAttachment>()
            .Where(attachment => messageIds.Contains(attachment.MessageId))
            .ToList()
            .GroupBy(attachment => attachment.MessageId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<MessageAttachment>)group.OrderBy(attachment => attachment.Ordinal).ToArray());
    }

    private static IReadOnlyList<MessageAttachment>? AttachmentsOf(
        IReadOnlyDictionary<Guid, IReadOnlyList<MessageAttachment>> attachments,
        Message message) =>
        attachments.TryGetValue(message.Id, out var list) ? list : null;
}
