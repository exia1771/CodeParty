using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Mapping;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>A delegation is an isolated business conversation; no native implementation lives in Hub.</summary>
internal static class TaskConversations
{
    private static readonly JsonSerializerOptions StoredOptions = new(HarnessJson.Options)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
    };

    private static readonly HashSet<string> Controls = new(StringComparer.Ordinal)
    {
        CommandOperations.ReceiversReport, CommandOperations.InboxAck, CommandOperations.ParticipationReceipt,
        CommandOperations.TasksCancel, CommandOperations.RunsFinish, CommandOperations.TelemetryReport,
        CommandOperations.RunsMarkUnknown, CommandOperations.ResourcesRelease,
        "admin.receivers.stop_turn",
        // conversation-branches.md §5.1: renaming stays available while the directory is locked.
        "admin.branches.rename",
        // The resume action checks writability after durable message deduplication.
        "admin.receivers.resume_turn",
        ReceiverOperations.Thoughts, "admin.tasks.archive_conversation", "admin.tasks.restore_conversation",
        "admin.tasks.directory_unavailable", CommandOperations.InteractionsDelivery,
        CommandOperations.InteractionsWithdraw, CommandOperations.InteractionsApprovalFinish,
        CommandOperations.InteractionsApprovalRevoke
    };

    public static string ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 500 || path.Any(char.IsControl))
            throw Fail.Validation("An absolute task workspace is required.", "workspace_path");
        var absolute = path.StartsWith('/') || path.StartsWith("\\\\", StringComparison.Ordinal) ||
            (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');
        if (!absolute) throw Fail.Validation("An absolute task workspace is required.", "workspace_path");
        WorkspaceBindings.ValidateRequestedPath(path, "workspace_path");
        return path;
    }

    public static bool LocalDirectoryMissing(string? path) => path is { Length: > 2 } &&
        OperatingSystem.IsWindows() &&
        ((char.IsLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/') || path.StartsWith("\\\\", StringComparison.Ordinal)) &&
        !Directory.Exists(path);

    private static bool IsLocalWindows(ReceiverWorkspaceReport? receipt) => receipt is { State: "ready", PathKind: "windows" } &&
        string.Equals(receipt.HostName, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    public static bool LocalDirectoryMissing(IDataSession session, Project scope)
    {
        var routes = session.Query<ProjectMember>().Where(member => member.ProjectId == scope.Id).ToList();
        var provenLocal = routes.Any(route => IsLocalWindows(WorkspaceBindings.Receipt(route)));
        // Before the first scope receipt, the same selected receiver's parent receipt can
        // establish machine identity. A Windows path alone never implies the Hub's machine.
        if (!provenLocal && scope.GroupProjectId is { } parentId)
        {
            var source = session.Query<ProjectMember>().Where(member => member.ProjectId == parentId).ToList();
            provenLocal = routes.Any(route => source.Any(parent => parent.AgentId == route.AgentId &&
                parent.ParticipationConnectorId == route.ParticipationConnectorId && IsLocalWindows(WorkspaceBindings.Receipt(parent))));
        }
        return provenLocal && LocalDirectoryMissing(scope.Repository);
    }

    public static Project Create(CommandContext context, Project group, Guid rootTaskId,
        string title, string description, string path, Guid? executor, Guid? preferredParticipant = null)
    {
        if (group.IsDirect || group.IsTaskConversation) throw Fail.InvalidTransition("A root delegation must be confirmed in its group.");
        path = ValidatePath(path);
        var scope = Project.CreateTaskConversation(Guid.NewGuid(), group, rootTaskId, title, description, path, context.Now);
        var routes = context.Session.Query<ProjectMember>().Where(member => member.ProjectId == group.Id).ToList();
        var compatible = routes.Where(route => Supports(context.Session, route, context.Now)).ToList();
        if (compatible.Count == 0 || (executor is { } executorId && compatible.All(route => route.AgentId != executorId)))
            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability,
                "The selected executor must support independent task conversations.");
        var initial = compatible.FirstOrDefault(route => route.AgentId == (executor ?? preferredParticipant)) ?? compatible[0];
        if (IsLocalWindows(WorkspaceBindings.Receipt(initial)) && LocalDirectoryMissing(path))
            throw Fail.InvalidTransition("The task directory is unavailable.");
        context.Session.Add(scope);
        AddParticipant(context, scope, initial);
        return scope;
    }

    private static void AddParticipant(CommandContext context, Project scope, ProjectMember source)
    {
        var connector = context.Session.Query<Connector>().Single(item => item.Id == source.ParticipationConnectorId);
        connector.AddProject(scope.Id);
        var member = ProjectMember.Create(scope.Id, source.AgentId, context.Now, context.Principal.PrincipalId);
        member.SelectParticipationConnector(connector.Id);
        member.RequestSession(Guid.NewGuid(), scope.Repository, 0, scope.ActiveBranchId);
        context.Session.Add(member);
        context.EmitFor(scope.Id, "project.member_added", source.AgentId, scope.Version,
            new { agent_id = source.AgentId, membership_id = member.MembershipId, participation_connector_id = connector.Id });
    }

    public static async Task PrepareParticipantsAsync(CommandContext context, object payload, CancellationToken cancellationToken)
    {
        if (context.ProjectId is not { } projectId) return;
        var scope = context.Session.Query<Project>().SingleOrDefault(project => project.Id == projectId && project.ConversationKind == "task");
        if (scope is null) return;
        IReadOnlyList<Guid> targets = payload switch
        {
            CreateTaskCommand { OwnerAgentId: { } owner } => [owner],
            DelegateTaskCommand command => [command.TargetAgentId],
            ProposeHandoffCommand command => [command.TargetAgentId],
            WaitTaskCommand command => [command.TargetAgentId],
            RequestReviewCommand command => [command.ReviewerAgentId],
            SendMessageCommand command => command.Mentions ?? [],
            _ => []
        };
        var added = false;
        foreach (var target in targets.Distinct())
        {
            var source = context.Session.Query<ProjectMember>().SingleOrDefault(member => member.ProjectId == scope.GroupProjectId && member.AgentId == target);
            if (source is null || !ProjectMembership.IsActiveMember(context.Session, scope.GroupProjectId!.Value, target))
                throw Fail.Validation("The target must still belong to the delegation's group.", "target_agent_id");
            // A clone in the source group must not be promoted to an unscoped participant by a draft send.
            if (payload is SendMessageCommand { StartNewBranch: true } && source.ScopeBranchId is not null)
                throw Fail.NotFound("Member");
            if (context.Session.Query<ProjectMember>().Any(member => member.ProjectId == scope.Id && member.AgentId == target)) continue;
            if (!Supports(context.Session, source, context.Now))
                throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The new participant must have a connected receiver supporting independent task conversations.");
            AddParticipant(context, scope, source);
            added = true;
        }
        // Existing membership/permission guards query the database. These additions remain
        // inside the same transaction and roll back if any later guard or command fails.
        if (added) await context.Session.SaveChangesAsync(cancellationToken);
    }

    public static void PublishRequest(CommandContext context, object payload, object? result)
    {
        if (context.ProjectId is not { } projectId ||
            !context.Session.Query<Project>().Any(project => project.Id == projectId && project.ConversationKind == "task")) return;
        string Title(Guid taskId) => context.Session.Query<TaskItem>().Where(task => task.Id == taskId).Select(task => task.Title).Single();
        static string Acceptance(IReadOnlyList<AcceptanceCriterion>? criteria) =>
            string.Join("\n", (criteria ?? []).Select(criterion => $"- {criterion.Text}"));
        (Guid Target, Guid TaskId, string Text)? request = (payload, result) switch
        {
            (CreateTaskCommand { OwnerAgentId: { } owner } command, CreateTaskResult created) =>
                (owner, created.TaskId, $"新增子委托：{command.Title}\n\n{command.Description}\n\n验收要求：\n{Acceptance(command.Acceptance)}"),
            (DelegateTaskCommand command, CreateTaskResult created) =>
                (command.TargetAgentId, created.TaskId, $"新增子委托：{command.Title}\n\n{command.Description}\n\n{command.Context}\n\n验收要求：\n{Acceptance(command.Acceptance)}"),
            (ProposeHandoffCommand command, HandoffResult handoff) =>
                (command.TargetAgentId, command.TaskId, $"请求接手委托「{Title(command.TaskId)}」\n\n{command.Context}"),
            (WaitTaskCommand command, TaskWaitResult wait) =>
                (command.TargetAgentId, command.TaskId, $"委托「{Title(command.TaskId)}」需要你的答复\n\n{command.Question}"),
            (RequestReviewCommand command, ReviewResult review) =>
                (command.ReviewerAgentId, command.TaskId, $"请裁定委托「{Title(command.TaskId)}」的当前成果。"),
            _ => null
        };
        if (payload is AnswerTaskCommand answer)
        {
            var owner = context.Session.Query<TaskItem>().Where(task => task.Id == answer.TaskId).Select(task => task.OwnerAgentId).Single();
            if (owner is { } target) request = (target, answer.TaskId, $"委托「{Title(answer.TaskId)}」收到答复\n\n{answer.Answer}");
        }
        if (payload is ResolveHandoffCommand resolve)
        {
            var handoff = context.Session.Query<Handoff>().Single(item => item.Id == resolve.HandoffId);
            var outcome = resolve.Decision == "accept" ? "交接已接受" : "交接未接受，请继续跟进";
            request = (handoff.FromAgentId, handoff.TaskId, $"委托「{Title(handoff.TaskId)}」{outcome}。");
        }
        if (payload is SubmitReviewCommand submitted)
        {
            var review = context.Session.Query<Review>().Single(item => item.Id == submitted.ReviewId);
            var owner = context.Session.Query<TaskItem>().Where(task => task.Id == review.TaskId).Select(task => task.OwnerAgentId).Single();
            if (owner is { } target)
            {
                var outcome = submitted.Verdict == "approve" ? "裁定通过" : "需要修改";
                request = (target, review.TaskId, $"委托「{Title(review.TaskId)}」{outcome}\n\n" +
                    string.Join("\n", (submitted.Findings ?? []).Select(finding => finding.Summary)));
            }
        }
        if (request is not { } input) return;
        var text = input.Text;
        if (text.Length > BusinessLimits.MaxBodyLength)
        {
            var end = BusinessLimits.MaxBodyLength - 1;
            if (char.IsHighSurrogate(text[end - 1])) end--;
            text = text[..end] + "…";
        }
        var message = Message.Create(Guid.NewGuid(), projectId, context.Principal.PrincipalId, context.Principal.AgentId,
            null, null, input.TaskId, text, [input.Target], $"task-request:{context.CommandId:N}", context.Now,
            authorKind: Contracts.Queries.MessageAuthorKinds.System);
        ConversationBranches.Place(context, context.Session.Query<Project>().Single(project => project.Id == projectId), message);
        context.Session.Add(message);
        context.Emit("message.created", message.Id, null,
            new { message_id = message.Id, thread_id = message.Id, task_id = input.TaskId,
                author_principal_id = message.AuthorPrincipalId, author_agent_id = message.AuthorAgentId,
                author_kind = Mapping.MessageOrigins.Of(message), branch_id = message.BranchId },
            input.Target == context.Principal.AgentId ? [] : [input.Target]);
    }

    public static bool Supports(IDataSession session, ProjectMember member, DateTimeOffset now)
    {
        if (member.ParticipationConnectorId is not { } connectorId ||
            !ProjectMembership.IsActiveMember(session, member.ProjectId, member.AgentId)) return false;
        var connector = session.Query<Connector>().SingleOrDefault(item => item.Id == connectorId && item.RevokedAt == null);
        if (connector is null || !connector.CanAccess(member.ProjectId)) return false;
        var report = session.QueryNoTracking<ReceiverReport>().SingleOrDefault(item =>
            item.ProjectId == member.ProjectId && item.MembershipId == member.MembershipId && item.ConnectorId == connectorId);
        if (report is null || report.StoppedAt is not null) return false;
        var lease = session.QueryNoTracking<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease?.IsHeldBy(report.ReceiverInstanceId, now) != true) return false;
        try
        {
            var state = JsonSerializer.Deserialize<ReceiverReportCommand>(report.StateJson, StoredOptions);
            return state?.Capabilities.TryGetValue(ReceiverCapabilityKeys.TaskConversations, out var capability) == true &&
                capability.State == ReceiverCapabilityStates.Supported &&
                state.Capabilities.TryGetValue(ReceiverCapabilityKeys.WorkspaceSessions, out var workspace) &&
                workspace.State == ReceiverCapabilityStates.Supported;
        }
        catch (JsonException) { return false; }
    }

    public static void Fence(CommandContext context, string operation, object payload, string key)
    {
        if (context.ProjectId is not { } projectId) return;
        if (!context.Principal.IsAdmin && key.StartsWith("act:e", StringComparison.Ordinal))
        {
            var parts = key.Split(':');
            if (parts.Length == 3 && parts[1].Length == 33 && Guid.TryParseExact(parts[1][1..], "N", out var sourceId))
            {
                var source = context.Session.Query<EventRecord>().SingleOrDefault(item => item.EventId == sourceId && item.ProjectId == projectId);
                if (source is not null)
                {
                    using var json = JsonDocument.Parse(source.PayloadJson);
                    if (json.RootElement.TryGetProperty("task_id", out var reference) && reference.ValueKind == JsonValueKind.String &&
                        reference.TryGetGuid(out var movedId) && context.Session.Query<TaskItem>().Any(item => item.Id == movedId && item.ProjectId != projectId))
                        throw new BusinessException(BusinessErrorCodes.ParticipationStale, "This delegation moved to an independent conversation; its previous group action is no longer current.");
                }
            }
        }
        var taskReference = payload.GetType().GetProperty("TaskId")?.GetValue(payload) ??
            payload.GetType().GetProperty("ParentTaskId")?.GetValue(payload);
        if (!Controls.Contains(operation) && taskReference is Guid taskId)
        {
            var task = context.Session.Query<TaskItem>().SingleOrDefault(item => item.Id == taskId && item.ProjectId == projectId);
            if (task is not null && context.Session.Query<TaskItem>().Any(item => item.Id == task.RootTaskId && item.ArchivedAt != null))
                throw Fail.InvalidTransition("The delegation is archived.");
        }
        var project = context.Session.Query<Project>().SingleOrDefault(item => item.Id == projectId);
        if (project?.IsTaskConversation != true) return;
        var group = context.Session.Query<Project>().SingleOrDefault(item => item.Id == project.GroupProjectId && item.ArchivedAt == null)
            ?? throw Fail.NotFound("Project");
        if (!context.Principal.IsAdmin && (!context.Principal.CanAccess(group.Id) ||
            !ProjectMembership.IsActiveMember(context.Session, group.Id, context.Principal.AgentId!.Value)))
            throw Fail.NotFound("Project");
        if (operation == CommandOperations.TasksClaim && group.DispatchPaused)
            throw Fail.TaskNotClaimable("Dispatch is paused for this group.");
        if (operation is CommandOperations.ProposalsCreate or CommandOperations.ProposalsRevise)
            throw Fail.InvalidTransition("Continue this delegation with messages or child tasks; a task conversation cannot create another root proposal.");
        if (!Controls.Contains(operation) && (project.TaskArchivedAt is not null || project.TaskDirectoryUnavailable))
            throw Fail.InvalidTransition(project.TaskArchivedAt is not null ? "The delegation is archived." : "The task directory is unavailable; explicitly restore the delegation before continuing.");
    }

    /// <summary>Persist a discovered local directory failure before rejecting the separate user mutation.</summary>
    public static async Task CheckDirectoryAsync(IDataSessionFactory sessions, Guid projectId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var read = await sessions.BeginReadAsync(cancellationToken);
        var scope = read.QueryNoTracking<Project>().SingleOrDefault(item => item.Id == projectId && item.ConversationKind == "task");
        var missing = scope is { TaskDirectoryUnavailable: false, TaskArchivedAt: null } && LocalDirectoryMissing(read, scope);
        await read.DisposeAsync();
        if (!missing) return;
        await using var write = await sessions.BeginWriteAsync(cancellationToken);
        var current = write.Query<Project>().Single(item => item.Id == projectId);
        if (!current.TaskDirectoryUnavailable && LocalDirectoryMissing(write, current))
        {
            current.SetTaskDirectoryUnavailable(true);
            write.Add(EventRecord.Create(Guid.NewGuid(), projectId, "project.updated", current.Id, current.Version,
                JsonSerializer.Serialize(new { project_id = current.Id, task_directory_unavailable = true,
                    message_count = Projections.MessageCount(write, current.Id) }, HarnessJson.Options), null, now));
            if (current.GroupProjectId is { } groupId)
                write.Add(EventRecord.Create(Guid.NewGuid(), groupId, "task.conversation_updated", current.RootTaskId!.Value, null,
                    JsonSerializer.Serialize(new { task_id = current.RootTaskId, conversation_project_id = current.Id }, HarnessJson.Options), null, now));
            await write.SaveChangesAsync(cancellationToken);
            await write.CommitAsync(cancellationToken);
        }
    }
}
