using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Membership;
using HarnessHub.Application.Services;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Security;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Interactions;

/// <summary>Business acceptance by the desktop user; never an execution permission grant.</summary>
internal static class TaskAcceptanceRules
{
    internal sealed record Binding(TaskAcceptanceView View, long Generation, Guid? SessionRequestId);

    public static Binding? Read(Interaction interaction) => interaction.AcceptanceJson is null ? null
        : JsonSerializer.Deserialize<Binding>(interaction.AcceptanceJson, HarnessJson.Options);

    public static bool Enabled(IDataSession session, Project project) => project.GroupProjectId is { } parent
        ? session.QueryNoTracking<Project>().Any(row => row.Id == parent && row.ArchivedAt == null && row.AllowHarnessAcceptanceRequests)
        : project.AllowHarnessAcceptanceRequests;

    public static void ValidateShape(CreateInteractionCommand command)
    {
        if (command.Kind != InteractionKinds.TaskAcceptance)
        {
            if (command.Acceptance is not null) throw Fail.Validation("acceptance is only allowed for task_acceptance.", "acceptance");
            return;
        }
        if (command.TaskId is null || command.TaskId == Guid.Empty || command.Acceptance is not { ExpectedTaskVersion: > 0 } acceptance || acceptance.ArtifactId == Guid.Empty)
            throw Fail.Validation("Task acceptance requires task_id, expected_task_version and artifact_id.", "acceptance");
        if (command.RunId is not null || command.Action is not null || command.ReceiverContext is not null ||
            command.OperationContext is not null || command.ApprovalOptions is not null)
            throw Fail.Validation("Task acceptance cannot grant tool, native-session or operation approval.", "acceptance");
    }

    /// <summary>Also runs before idempotent replay, so revoked send authority cannot be replayed.</summary>
    public static ProjectMember AuthorizeCreate(CommandContext context, CreateInteractionCommand command)
    {
        context.RequirePermission(PermissionNames.MessagesSend);
        context.RequirePermission(PermissionNames.RunsExecute);
        ValidateShape(command);
        var project = context.Session.Query<Project>().Single(row => row.Id == context.ProjectId);
        if (!Enabled(context.Session, project)) throw Fail.Forbidden("Harness acceptance requests are disabled for this group.");
        var task = context.Session.Query<TaskItem>().SingleOrDefault(row => row.ProjectId == project.Id && row.Id == command.TaskId)
            ?? throw Fail.NotFound("Task");
        context.RequireOwnerOrAdmin(task);
        var member = context.Session.Query<ProjectMember>().SingleOrDefault(row => row.ProjectId == project.Id && row.AgentId == context.Principal.AgentId);
        if (member is null || member.MembershipId != command.MembershipId || member.ParticipationConnectorId != context.Principal.ConnectorId)
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "Only the task owner's selected receiver may request acceptance.");
        var report = context.Session.QueryNoTracking<ReceiverReport>().SingleOrDefault(row => row.ProjectId == project.Id && row.MembershipId == member.MembershipId);
        var lease = context.Session.QueryNoTracking<ReceiverLease>().SingleOrDefault(row => row.ConnectorId == context.Principal.ConnectorId);
        if (report is null || report.StoppedAt is not null || report.ConnectorId != member.ParticipationConnectorId ||
            lease?.IsHeldBy(report.ReceiverInstanceId, context.Now) != true)
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The selected receiver must be online to request acceptance.");
        return member;
    }

    public static Binding Capture(CommandContext context, CreateInteractionCommand command, ProjectMember member)
    {
        var task = context.Session.Query<TaskItem>().Single(row => row.ProjectId == context.ProjectId && row.Id == command.TaskId);
        if (task.Version != command.Acceptance!.ExpectedTaskVersion)
            throw Fail.VersionConflict(command.Acceptance.ExpectedTaskVersion, task.Version, DomainEnumText.ToWire(task.State));
        if (task.State is not (TaskState.Ready or TaskState.InReview) || task.ArchivedAt is not null || task.CurrentArtifactId != command.Acceptance.ArtifactId)
            throw Fail.InvalidTransition("Acceptance must reference a ready task's current artifact.");
        var root = context.Session.Query<TaskItem>().Single(row => row.Id == task.RootTaskId && row.ProjectId == task.ProjectId);
        if (root.ArchivedAt is not null || TaskStateRules.IsTerminal(root.State)) throw Fail.InvalidTransition("The delegation has ended or been archived.");
        var artifact = context.Session.QueryNoTracking<Artifact>().SingleOrDefault(row => row.Id == command.Acceptance.ArtifactId)
            ?? throw Fail.NotFound("Artifact");
        return new(new TaskAcceptanceView
        {
            TaskId = task.Id, TaskVersion = task.Version, ArtifactId = artifact.Id, RevisionDigest = artifact.RevisionDigest,
            TaskTitle = task.Title, Acceptance = task.Acceptance.ToArray()
        }, member.SessionGeneration, member.SessionRequestId);
    }

    public static (string Reason, string? Detail)? StaleReason(IDataSession session, Interaction interaction)
    {
        if (interaction.Kind != InteractionKinds.TaskAcceptance || !interaction.IsPending) return null;
        var binding = Read(interaction);
        if (binding is null) return (InteractionCloseReasons.Superseded, "The acceptance binding is unavailable.");
        var project = session.QueryNoTracking<Project>().SingleOrDefault(row => row.Id == interaction.ProjectId);
        if (project is null || project.ArchivedAt is not null || project.TaskArchivedAt is not null || project.TaskDirectoryUnavailable ||
            TaskConversations.LocalDirectoryMissing(session, project))
            return (InteractionCloseReasons.TaskClosed, "The delegation or its directory is unavailable.");
        if (!Enabled(session, project)) return (InteractionCloseReasons.Withdrawn, "Harness acceptance requests are disabled.");
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(row => row.ProjectId == project.Id && row.AgentId == interaction.RequesterAgentId);
        var agent = session.QueryNoTracking<Agent>().SingleOrDefault(row => row.Id == interaction.RequesterAgentId);
        var connector = session.QueryNoTracking<Connector>().SingleOrDefault(row => row.Id == interaction.RequesterConnectorId);
        if (member is null || member.MembershipId != interaction.MembershipId || member.ParticipationConnectorId != interaction.RequesterConnectorId ||
            member.SessionGeneration != binding.Generation || member.SessionRequestId != binding.SessionRequestId)
            return (InteractionCloseReasons.SessionChanged, "The selected receiver or workspace generation has changed.");
        if (agent is null || agent.Archived || !agent.HasPermission(PermissionNames.MessagesSend) || !agent.HasPermission(PermissionNames.RunsExecute) ||
            connector?.CanAccess(project.Id) != true || !ProjectMembership.IsActiveMember(session, project.Id, agent.Id) ||
            (project.GroupProjectId is { } parent && (!connector.CanAccess(parent) || !ProjectMembership.IsActiveMember(session, parent, agent.Id))))
            return (InteractionCloseReasons.RequesterLeft, "The requesting member no longer has acceptance-request authority.");
        var task = session.QueryNoTracking<TaskItem>().SingleOrDefault(row => row.Id == binding.View.TaskId && row.ProjectId == project.Id);
        var root = task is null ? null : session.QueryNoTracking<TaskItem>().SingleOrDefault(row => row.Id == task.RootTaskId && row.ProjectId == project.Id);
        if (task is null || root is null || task.ArchivedAt is not null || root.ArchivedAt is not null || TaskStateRules.IsTerminal(task.State) || TaskStateRules.IsTerminal(root.State))
            return (InteractionCloseReasons.TaskClosed, null);
        if (task.OwnerAgentId != interaction.RequesterAgentId || task.Version != binding.View.TaskVersion || task.CurrentArtifactId != binding.View.ArtifactId)
            return (InteractionCloseReasons.Superseded, "The task owner, version or current artifact has changed.");
        return null;
    }
}
