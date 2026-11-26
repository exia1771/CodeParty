using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Mapping;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public Task<CommandResult<ProjectView>> OpenTaskConversationAsync(Guid groupProjectId,
        OpenTaskConversationCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.tasks.open_conversation", groupProjectId, options, command, context =>
        {
            context.RequireAdmin();
            var group = context.Session.Query<Project>().SingleOrDefault(item => item.Id == groupProjectId && item.ArchivedAt == null)
                ?? throw Fail.NotFound("Project");
            var task = context.Session.Query<TaskItem>().SingleOrDefault(item => item.Id == command.TaskId && item.ProjectId == groupProjectId && item.ParentTaskId == null)
                ?? throw Fail.NotFound("Task");
            RequireTaskVersion(task, command.ExpectedVersion);
            if (task.ArchivedAt is not null) throw Fail.InvalidTransition("An archived delegation cannot open another native conversation.");
            var tasks = context.Session.Query<TaskItem>().Where(item => item.RootTaskId == task.Id).ToList();
            var ids = tasks.Select(item => item.Id).ToArray();
            if (context.Session.Query<ExecutionApproval>().Any(item => ids.Contains(item.TaskId) && item.State == "pending"))
                throw new BusinessException(BusinessErrorCodes.ResourceBusy, "Decide or withdraw pending execution requests before opening an independent conversation.");
            if (context.Session.Query<Interaction>().Any(item => item.ProjectId == groupProjectId && item.TaskId != null && ids.Contains(item.TaskId.Value) &&
                (item.State == "pending" || item.OperationState == "active" || (item.State == "answered" && item.DeliveryState != "applied"))))
                throw new BusinessException(BusinessErrorCodes.ResourceBusy, "Resolve the delegation's pending native questions and approvals before opening an independent conversation.");
            var runs = context.Session.Query<Run>().Where(item => ids.Contains(item.TaskId)).ToList();
            if (runs.Any(item => RunStateRules.IsActive(item.ExecutionState)))
                throw new BusinessException(BusinessErrorCodes.ActiveRunExists, "Finish or stop all delegation runs before opening an independent conversation.");
            if (context.Session.Query<ResourceClaim>().Any(item => runs.Select(run => run.Id).Contains(item.RunId)))
                throw new BusinessException(BusinessErrorCodes.ResourceBusy, "Release the delegation's execution resources first.");
            foreach (var route in context.Session.Query<ProjectMember>().Where(item => item.ProjectId == groupProjectId && item.ParticipationConnectorId != null).ToList())
                if (TaskConversations.Supports(context.Session, route, context.Now)) WorkspaceBindings.RequireCanRequest(context, route);
            var scope = TaskConversations.Create(context, group, task.Id, task.Title, task.Description, command.WorkspacePath, task.OwnerAgentId);
            foreach (var item in tasks) item.MoveToConversation(scope.Id);
            // Retain the original public timeline and import only explicitly requested task text.
            // Never copy thoughts, unrelated messages, native sessions or an entire group transcript.
            if (command.IncludeHistory)
            {
                var history = context.Session.Query<Message>().Where(item => item.ProjectId == group.Id && item.TaskId != null && ids.Contains(item.TaskId.Value))
                    .OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.Id).Take(50).ToList();
                history.Reverse();
                var text = string.Join("\n\n", history.Select(message => $"[{message.CreatedAt:O}] {message.Body}"));
                if (text.Length > 32000) text = text[^32000..];
                scope.SetTaskHistory(text);
            }
            // Legacy execution approval rows must follow their task scope. Historical message cards stay in the original timeline.
            foreach (var approval in context.Session.Query<ExecutionApproval>().Where(item => ids.Contains(item.TaskId)).ToList())
                approval.MoveToConversation(scope.Id);
            context.Emit("task.conversation_opened", task.Id, task.Version,
                new { task_id = task.Id, conversation_project_id = scope.Id });
            return Task.FromResult(Projections.ToView(context.Session, scope));
        }, cancellationToken: cancellationToken);

    public Task<CommandResult<ProjectView>> ArchiveTaskConversationAsync(Guid groupProjectId,
        TaskConversationCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.tasks.archive_conversation", groupProjectId, options, command, context =>
        {
            context.RequireAdmin();
            var scope = context.Session.Query<Project>().SingleOrDefault(item => item.GroupProjectId == groupProjectId && item.RootTaskId == command.TaskId);
            var taskProjectId = scope?.Id ?? groupProjectId;
            var root = context.Session.Query<TaskItem>().SingleOrDefault(item => item.Id == command.TaskId && item.ParentTaskId == null &&
                item.ProjectId == taskProjectId) ?? throw Fail.NotFound("Task");
            RequireTaskVersion(root, command.ExpectedVersion);
            var tasks = context.Session.Query<TaskItem>().Where(item => item.RootTaskId == root.Id).ToList();
            var ids = tasks.Select(item => item.Id).ToArray();
            var canceled = new List<Guid>();
            foreach (var task in tasks)
                if (!TaskStateRules.IsTerminal(task.State)) { task.Cancel(); canceled.Add(task.Id); }
            foreach (var wait in context.Session.Query<TaskWait>().Where(item => ids.Contains(item.TaskId) && item.Status == WaitStatus.Pending).ToList()) wait.Cancel();
            foreach (var handoff in context.Session.Query<Handoff>().Where(item => ids.Contains(item.TaskId) && item.State == HandoffState.Pending).ToList()) handoff.Resolve(HandoffState.Canceled, context.Now);
            foreach (var run in context.Session.Query<Run>().Where(item => ids.Contains(item.TaskId)).ToList())
                if (RunStateRules.IsActive(run.ExecutionState)) run.RequestCancellation();
            foreach (var approval in context.Session.Query<ExecutionApproval>().Where(item => ids.Contains(item.TaskId) && item.State == "pending").ToList()) approval.Close(context.Now);
            root.Archive(context.Now);
            scope?.ArchiveTaskConversation(context.Now);
            var recipients = context.Session.Query<ProjectMember>().Where(item => item.ProjectId == taskProjectId).Select(item => item.AgentId).ToArray();
            if (canceled.Count > 0)
                context.EmitFor(taskProjectId, "task.canceled", root.Id, root.Version,
                    new { task_id = root.Id, affected_task_ids = canceled, reason = "Archived by user" }, recipients);
            if (scope is not null)
                context.EmitFor(scope.Id, "project.updated", scope.Id, scope.Version,
                    new { project_id = scope.Id, task_archived_at = scope.TaskArchivedAt,
                        message_count = Projections.MessageCount(context.Session, scope.Id) });
            context.Emit("task.conversation_archived", root.Id, root.Version,
                new { task_id = root.Id, conversation_project_id = scope?.Id });
            return Task.FromResult(Projections.ToView(context.Session, scope ?? context.Session.Query<Project>().Single(item => item.Id == groupProjectId)));
        }, cancellationToken: cancellationToken);

    public Task<CommandResult<ProjectView>> RestoreTaskConversationAsync(Guid groupProjectId,
        TaskConversationCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.tasks.restore_conversation", groupProjectId, options, command, context =>
        {
            context.RequireAdmin();
            var (scope, root) = LoadTaskConversation(context, groupProjectId, command.TaskId);
            RequireTaskVersion(root, command.ExpectedVersion);
            if (scope.TaskArchivedAt is not null) throw Fail.InvalidTransition("An archived delegation cannot resume execution.");
            if (!scope.TaskDirectoryUnavailable) throw Fail.InvalidTransition("The delegation directory is not locked.");
            _ = TaskConversations.ValidatePath(scope.Repository!);
            if (TaskConversations.LocalDirectoryMissing(context.Session, scope))
                throw Fail.InvalidTransition("The task directory is unavailable.");
            var taskIds = context.Session.Query<TaskItem>().Where(item => item.RootTaskId == root.Id).Select(item => item.Id).ToArray();
            var active = context.Session.Query<Run>().Where(item => taskIds.Contains(item.TaskId)).ToList();
            if (active.Any(item => RunStateRules.IsActive(item.ExecutionState)))
                throw new BusinessException(BusinessErrorCodes.ActiveRunExists, "Wait for the previous execution to stop before restoring the delegation.");
            var cutoff = context.Session.Query<EventRecord>().Where(item => item.ProjectId == scope.Id).Select(item => (long?)item.Seq).Max() ?? 0;
            foreach (var member in context.Session.Query<ProjectMember>().Where(item => item.ProjectId == scope.Id).ToList())
                member.RequestSession(Guid.NewGuid(), scope.Repository, cutoff, scope.ActiveBranchId);
            scope.SetTaskDirectoryUnavailable(false);
            root.Touch();
            context.EmitFor(scope.Id, "receiver.session_requested", scope.Id, scope.Version,
                new { project_id = scope.Id, task_id = root.Id, branch_id = scope.ActiveBranchId, session_mode = "fresh" });
            context.Emit("task.conversation_restored", root.Id, root.Version,
                new { task_id = root.Id, conversation_project_id = scope.Id });
            return Task.FromResult(Projections.ToView(context.Session, scope));
        }, cancellationToken: cancellationToken);

    public Task<CommandResult<ProjectView>> MarkTaskDirectoryUnavailableAsync(Guid scopeProjectId,
        TaskDirectoryUnavailableCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.tasks.directory_unavailable", scopeProjectId, options, command, context =>
        {
            context.RequireAdmin();
            var scope = context.Session.Query<Project>().SingleOrDefault(item => item.Id == scopeProjectId && item.ConversationKind == "task")
                ?? throw Fail.NotFound("Task conversation");
            if (scope.Version != command.ExpectedVersion) throw Fail.VersionConflict(command.ExpectedVersion, scope.Version, "task");
            scope.SetTaskDirectoryUnavailable(true);
            context.Emit("project.updated", scope.Id, scope.Version,
                new { project_id = scope.Id, task_directory_unavailable = true,
                    message_count = Projections.MessageCount(context.Session, scope.Id) });
            return Task.FromResult(Projections.ToView(context.Session, scope));
        }, cancellationToken: cancellationToken);

    private static (Project Scope, TaskItem Root) LoadTaskConversation(CommandContext context, Guid groupProjectId, Guid taskId)
    {
        var scope = context.Session.Query<Project>().SingleOrDefault(item => item.GroupProjectId == groupProjectId && item.RootTaskId == taskId)
            ?? throw Fail.NotFound("Task conversation");
        var root = context.Session.Query<TaskItem>().Single(item => item.Id == taskId && item.ProjectId == scope.Id);
        return (scope, root);
    }

    private static void RequireTaskVersion(TaskItem task, int expected)
    {
        if (task.Version != expected) throw Fail.VersionConflict(expected, task.Version, DomainEnumText.ToWire(task.State));
    }
}
