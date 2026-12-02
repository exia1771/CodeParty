using System.Text.Json;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public Task<CommandResult<ReceiverWorkspaceView>> RequestReceiverPermissionModeAsync(Guid projectId,
        RequestReceiverPermissionModeCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.receivers.permission_mode", projectId, options, command, context =>
        {
            context.RequireAdmin();
            var project = context.Session.Query<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null)
                ?? throw Fail.NotFound("Project");
            var member = LoadRoute(context.Session, projectId, command.MembershipId);
            if (command.PermissionMode is not (ReceiverPermissionModes.WorkspaceWrite or ReceiverPermissionModes.FullAccess) ||
                command.ExpectedGeneration < 0 || command.ExpectedPermissionRevision < 0 || command.BranchId == Guid.Empty ||
                command.ExpectedConnectorId == Guid.Empty || command.ExpectedReceiverInstanceId == Guid.Empty || command.ExpectedRequestId == Guid.Empty)
                throw Fail.Validation("A permission update requires a known mode and current session identity.", "permission_mode");
            if (!context.Session.Query<ConversationBranch>().Any(item => item.ProjectId == projectId && item.BranchId == command.BranchId && item.DeletedAt == null))
                throw Fail.NotFound("Branch");
            var route = BranchSessions.Find(context.Session, member, project, command.BranchId) ?? throw Fail.NotFound("Branch session");
            var report = context.Session.Query<ReceiverReport>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == member.MembershipId);
            var lease = context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == command.ExpectedConnectorId);
            var open = BranchSessions.IsOpen(route);
            if (member.ParticipationConnectorId != command.ExpectedConnectorId ||
                route.SessionGeneration != command.ExpectedGeneration || route.SessionRequestId != command.ExpectedRequestId ||
                report is null || report.StoppedAt is not null || report.ConnectorId != command.ExpectedConnectorId ||
                report.ReceiverInstanceId != command.ExpectedReceiverInstanceId || lease?.IsHeldBy(command.ExpectedReceiverInstanceId, context.Now) != true ||
                route is BranchSession branch && (branch.ConnectorId != command.ExpectedConnectorId || open && branch.ReportInstanceId != command.ExpectedReceiverInstanceId))
                throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The native session or receiver changed; refresh before switching permissions.");
            if (route.PermissionRevision != command.ExpectedPermissionRevision)
                throw new BusinessException(BusinessErrorCodes.VersionConflict, "The permission selection changed; refresh before switching again.");
            var state = JsonSerializer.Deserialize<ReceiverReportCommand>(report.StateJson, HarnessJson.Options);
            if (state?.Capabilities.TryGetValue(ReceiverCapabilityKeys.LivePermissionModes, out var capability) != true || capability?.State != ReceiverCapabilityStates.Supported)
                throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The receiver does not support changing permissions in the current session.");
            var receipt = WorkspaceBindings.Receipt(route);
            if (open && (receipt is not { State: "ready" } || receipt.Generation != route.SessionGeneration || receipt.RequestId != route.SessionRequestId ||
                BranchSessionProjections.Read(context.Session, project, member, route, context.Now) is not { Session: ReceiverSessionStates.Ready }))
                throw new BusinessException(BusinessErrorCodes.ResourceBusy, "The native session must be ready before changing its permissions.");
            // A closed session has no current native receipt. Store only its next-open
            // selection: do not activate it, change generation or fabricate an acknowledgement.
            // Intentionally does not inspect active runs, prompts, background tools or pending approvals.
            // The receiver applies at its native boundary and reports deferred when that boundary is not yet available.
            var settingsBranch = context.Session.Query<ConversationBranch>().Single(item => item.BranchId == command.BranchId);
            BranchPermissionPolicies.SetOverride(context, settingsBranch, member.MembershipId, command.PermissionMode);
            BranchPermissionPolicies.Changed(context, settingsBranch);
            route.RequestPermissionMode(command.PermissionMode);
            context.Emit("receiver.permission_mode_requested", member.AgentId, null, new
            {
                membership_id = member.MembershipId, branch_id = command.BranchId,
                generation = route.SessionGeneration, permission_revision = route.PermissionRevision
            });
            return Task.FromResult(WorkspaceBindings.ToView(context.Session, member, route, project));
        }, cancellationToken: cancellationToken);
}
