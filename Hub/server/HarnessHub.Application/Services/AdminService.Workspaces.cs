using HarnessHub.Application.Errors;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;
using HarnessHub.Contracts.Serialization;
using System.Text.Json;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public Task<CommandResult<ReceiverWorkspaceView>> RequestReceiverSessionAsync(
        Guid projectId,
        RequestReceiverSessionCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default) => executor.ExecuteAdminAsync(
            "admin.receivers.request_session", projectId, options, command,
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null)
                    ?? throw Fail.NotFound("Project");
                var member = context.Session.Query<ProjectMember>()
                    .SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == command.MembershipId)
                    ?? throw Fail.NotFound("Membership");
                if (member.ParticipationConnectorId is null)
                {
                    throw Fail.Validation("Choose a participation connector first.", "membership_id");
                }
                if (command.ExpectedGeneration is < 0)
                    throw Fail.Validation("expected_generation must be nonnegative.", "expected_generation");
                if (command.BranchId == Guid.Empty)
                    throw Fail.Validation("branch_id must identify a branch.", "branch_id");
                if (command.BranchId is not null && command.ExpectedGeneration is null)
                    throw Fail.Validation("An explicit branch requires expected_generation.", "expected_generation");
                if (command.ExpectedRequestId == Guid.Empty)
                    throw Fail.Validation("expected_request_id must identify a session request.", "expected_request_id");
                if (command.ExpectedRequestId is not null && command.ExpectedGeneration is null)
                    throw Fail.Validation("expected_request_id requires expected_generation.", "expected_generation");
                if (command.BranchId is { } branch && !context.Session.Query<ConversationBranch>()
                    .Any(item => item.ProjectId == projectId && item.BranchId == branch && item.DeletedAt == null))
                    throw Fail.NotFound("Branch");
                if (command.BranchId is { } explicitBranch && explicitBranch != BranchSessions.BaseBranch(member, project) &&
                    !BranchSessions.Supports(context.Session, member))
                    throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The selected receiver does not support branch sessions.");
                var selected = BranchSessions.Find(context.Session, member, project, command.BranchId)
                    ?? throw Fail.NotFound("Branch session");
                var boundBranch = BranchSessions.BranchOf(selected, project);
                if (!context.Session.Query<ConversationBranch>()
                    .Any(item => item.ProjectId == projectId && item.BranchId == boundBranch && item.DeletedAt == null))
                    throw Fail.NotFound("Branch");
                if (member.ReceiverRoutingAutomatic)
                {
                    if (command.ChangeWorkspace)
                        throw Fail.Validation("请从会话的文件夹入口更改自动选端所用的目录。", "change_workspace");
                    var currentBranch = context.Session.Query<ConversationBranch>().Single(item => item.BranchId == boundBranch);
                    var matched = ConversationReceivers.Resolve(context, project, member, currentBranch);
                    if (matched.Connector?.Id != member.ParticipationConnectorId)
                        throw ConversationReceivers.Unmatched(member, matched.Reason ?? "no_match");
                }
                var checksReceiverIdentity = command.ExpectedReceiverInstanceId is not null || command.ExpectedConnectorId is not null;
                if (command.PermissionMode is { } permissionMode &&
                    (permissionMode is not (ReceiverPermissionModes.WorkspaceWrite or ReceiverPermissionModes.FullAccess) ||
                     !checksReceiverIdentity || command.ResumeBranchSession == true || command.ChangeWorkspace))
                    throw Fail.Validation("A permission change requires a known mode, a fresh session and the current receiver identity.", "permission_mode");
                if (checksReceiverIdentity && (command.ExpectedGeneration is null || command.ExpectedReceiverInstanceId is null || command.ExpectedConnectorId is null ||
                    command.ExpectedReceiverInstanceId == Guid.Empty || command.ExpectedConnectorId == Guid.Empty))
                    throw Fail.Validation("Approval session reset requires expected_generation, expected_connector_id and expected_receiver_instance_id together.", "expected_receiver_instance_id");
                if (command.ExpectedGeneration is { } expected && selected.SessionGeneration != expected ||
                    command.ExpectedRequestId is { } requestId && selected.SessionRequestId != requestId)
                    throw new BusinessException(BusinessErrorCodes.ParticipationStale,
                        "The native session generation has changed; refresh before starting another session.");
                if (checksReceiverIdentity)
                {
                    var expectedConnector = command.ExpectedConnectorId!.Value;
                    var expectedInstance = command.ExpectedReceiverInstanceId!.Value;
                    var lease = context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == expectedConnector);
                    var report = context.Session.Query<ReceiverReport>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == member.MembershipId);
                    if (member.ParticipationConnectorId != expectedConnector || lease?.IsHeldBy(expectedInstance, context.Now) != true ||
                        report is null || report.StoppedAt is not null || report.ConnectorId != expectedConnector || report.ReceiverInstanceId != expectedInstance ||
                        selected is BranchSession checkedBranch && (checkedBranch.ConnectorId != expectedConnector ||
                            checkedBranch.ReportInstanceId is { } reportingInstance && reportingInstance != expectedInstance))
                        throw new BusinessException(BusinessErrorCodes.ParticipationStale,
                            "The approval receiver has changed or is unavailable; refresh before starting another session.");
                    if (command.PermissionMode is not null)
                    {
                        var state = JsonSerializer.Deserialize<ReceiverReportCommand>(report.StateJson, HarnessJson.Options);
                        if (state?.Capabilities.TryGetValue(ReceiverCapabilityKeys.SessionPermissionModes, out var capability) != true ||
                            capability?.State != ReceiverCapabilityStates.Supported)
                            throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The selected receiver does not support session permissions.");
                    }
                }
                if (!command.ChangeWorkspace && command.RequestedPath is not null)
                {
                    throw Fail.Validation("requested_path requires change_workspace.", "requested_path");
                }
                // Branch folders are changed through branch settings or receiver selection, not a per-branch session request.
                if (selected is BranchSession && command.ChangeWorkspace)
                    throw Fail.Validation("Change the member workspace through its base session.", "change_workspace");
                var receipt = WorkspaceBindings.Receipt(selected);
                var workspaceFailed = receipt is { State: "failed" } &&
                    receipt.Generation == selected.SessionGeneration &&
                    receipt.RequestId == selected.SessionRequestId;
                var recoveringFailedWorkspace = workspaceFailed && !project.ReceiversLocked;
                if (project.IsTaskConversation && command.ChangeWorkspace &&
                    !string.Equals(command.RequestedPath, project.Repository, StringComparison.Ordinal))
                    throw Fail.InvalidTransition("The delegation directory is fixed and cannot be changed.");
                if (project.IsTaskConversation && project.TaskDirectoryUnavailable)
                    throw Fail.InvalidTransition("Use the delegation's explicit restore action to recover its directory.");
                if (command.ResumeBranchSession == true && command.BranchId == boundBranch && selected is ProjectMember
                    && !command.ChangeWorkspace && !checksReceiverIdentity
                    && ReceiverLaunchService.TryRequestCloneReconnect(context, member, boundBranch))
                {
                    // Reuse the saved session and its inbox. A failed native workspace
                    // needs a new resume generation to try opening that session again.
                    if (workspaceFailed)
                        WorkspaceBindings.Request(context, member, WorkspaceBindings.DesiredPath(member, project), BranchSessionModes.Resume,
                            branchWorkspace: WorkspaceBindings.BranchOverridePath(context.Session, member, project, boundBranch),
                            explicitBranchWorkspace: true, preserveHistoryCutoff: true);
                    return Task.FromResult(WorkspaceBindings.ToView(context.Session, member, selected, project));
                }
                var currentPath = WorkspaceBindings.DesiredMemberPath(context.Session, member, project, boundBranch, selected);
                var path = command.ChangeWorkspace
                    ? CommandValidation.OptionalText(command.RequestedPath, "requested_path", 500)
                    : currentPath;
                path = string.IsNullOrWhiteSpace(path) ? null : path;
                WorkspaceBindings.ValidateRequestedPath(path, "requested_path");
                if (command.ChangeWorkspace && path is not null)
                {
                    if (!WorkspaceBindings.IsAbsolutePath(path))
                        throw Fail.Validation("The workspace path must be absolute.", "requested_path");
                    var endpoint = ReceiverEndpointProfiles.Find(context.Session, member.ParticipationConnectorId.Value);
                    if (endpoint is not null && !WorkspaceBindings.MatchesPathKind(path, endpoint.PathKind))
                        throw Fail.Validation("The workspace path does not match the receiver path kind.", "requested_path");
                }
                var changesFolder = command.ChangeWorkspace &&
                    !string.Equals(path, currentPath, StringComparison.Ordinal);
                if (changesFolder && !recoveringFailedWorkspace) WorkspaceBindings.RequireFolderUnlocked(context, projectId);
                if (selected is BranchSession selectedBranch) RequireBranchCanRequest(context, member, selectedBranch);
                else WorkspaceBindings.RequireCanRequest(context, member, allowOffline: changesFolder);
                if (selected is ProjectMember && command.ChangeWorkspace && !recoveringFailedWorkspace &&
                    !string.Equals(path, currentPath, StringComparison.Ordinal) &&
                    BranchSessions.OpenRows(context.Session, member).Count > 0)
                    throw new BusinessException(BusinessErrorCodes.ResourceBusy,
                        "Close the other branch sessions before changing their shared workspace.");
                ConversationBranch? branchRow = null;
                var updatedBranchWorkspace = false;
                if (command.ChangeWorkspace && path is not null && !project.ReceiversLocked && !project.IsTaskConversation)
                {
                    MemberConnectorWorkspaces.Upsert(
                        context.Session, member, member.ParticipationConnectorId.Value, boundBranch, path, context.Now);
                    if (project.IsDirect)
                    {
                        branchRow = context.Session.Query<ConversationBranch>()
                            .SingleOrDefault(item => item.ProjectId == projectId && item.BranchId == boundBranch && item.DeletedAt == null);
                        if (branchRow is not null && !string.Equals(branchRow.WorkspacePath, path, StringComparison.Ordinal))
                        {
                            branchRow.SetWorkspacePath(path);
                            EmitBranchUpdated(context, branchRow);
                            updatedBranchWorkspace = true;
                        }
                    }
                }
                else if (selected is ProjectMember && !project.IsDirect && !project.IsTaskConversation)
                {
                    branchRow = context.Session.Query<ConversationBranch>()
                        .SingleOrDefault(item => item.ProjectId == projectId && item.BranchId == boundBranch && item.DeletedAt == null);
                }
                // conversation-branches.md §5.4: a retry after a failed switch reopens this branch's native session.
                var mode = command.ResumeBranchSession == true && !changesFolder ? BranchSessionModes.Resume : BranchSessionModes.Fresh;
                var keepGroupBase = !project.IsDirect && !project.IsTaskConversation &&
                    (branchRow?.WorkspacePath is not null || boundBranch != project.ActiveBranchId);
                var requestedBase = (command.ChangeWorkspace && !keepGroupBase) || selected is BranchSession
                    ? path
                    : WorkspaceBindings.DesiredPath(selected, project);
                var overrideWorkspace = command.ChangeWorkspace
                    ? path
                    : WorkspaceBindings.BranchOverridePath(context.Session, member, project, boundBranch);
                // A branch clone resuming while its prior lease is still active must not advance
                // its inbox cutoff past queued/offline messages before the clone recovers.
                var preserveCloneCutoff = selected is ProjectMember && member.ScopeBranchId == boundBranch
                    && mode == BranchSessionModes.Resume && !command.ChangeWorkspace && !checksReceiverIdentity;
                if (selected is BranchSession row)
                    RequestExtraBranchSession(context, member, row, requestedBase, mode, command.PermissionMode, overrideWorkspace);
                else WorkspaceBindings.Request(context, member, requestedBase, mode, command.PermissionMode, overrideWorkspace,
                    explicitBranchWorkspace: true, preserveHistoryCutoff: preserveCloneCutoff);
                if (!project.ReceiversLocked && !project.IsTaskConversation &&
                    (changesFolder || recoveringFailedWorkspace || updatedBranchWorkspace))
                {
                    member.BumpReceiverRoutingRevision();
                    ConversationReceivers.EmitChanged(context, member);
                }
                if (command.PermissionMode is not null)
                {
                    var policyBranch = context.Session.Query<ConversationBranch>().Single(item => item.BranchId == boundBranch);
                    BranchPermissionPolicies.SetOverride(context, policyBranch, member.MembershipId, command.PermissionMode);
                    BranchPermissionPolicies.Changed(context, policyBranch);
                }
                return Task.FromResult(WorkspaceBindings.ToView(context.Session, member, selected, project));
            }, cancellationToken: cancellationToken);

    private static void RequestExtraBranchSession(CommandContext context, ProjectMember member, BranchSession row,
        string? path, string mode, string? permissionMode = null, string? branchWorkspace = null)
    {
        var cutoff = context.Session.Query<EventRecord>().Where(item => item.ProjectId == row.ProjectId)
            .Select(item => (long?)item.Seq).Max() ?? 0;
        row.Reconnect(member.ParticipationConnectorId!.Value);
        row.RequestSession(Guid.NewGuid(), path, cutoff, row.BranchId, mode,
            permissionMode ?? BranchPermissionPolicies.SessionMode(context.Session, row.BranchId, member),
            preservePermissionMode: permissionMode is not null || BranchPermissionPolicies.PreserveSessionMode(context.Session, row.BranchId, member),
            branchWorkspace: branchWorkspace);
        row.TouchSession(context.Now);
        if (mode == BranchSessionModes.Fresh)
        {
            ReceiverWorkRules.Clear(context.Session, row.ProjectId, member.MembershipId, row.BranchId);
            SessionTasks.Interrupt(context.Session, row.ProjectId, member.MembershipId, row.BranchId, context.Now);
        }
        BranchSessions.EmitRequested(context, member, row, row.BranchId);
    }

    private static void RequireBranchCanRequest(CommandContext context, ProjectMember member, BranchSession row, bool allowOffline = false)
    {
        if (row.ConnectorId != member.ParticipationConnectorId)
            throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The branch session belongs to a previous receiver.");
        var report = context.Session.Query<ReceiverReport>().SingleOrDefault(item => item.ProjectId == member.ProjectId &&
            item.MembershipId == member.MembershipId && item.ConnectorId == member.ParticipationConnectorId);
        var lease = report is null ? null : context.Session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == report.ConnectorId);
        var receipt = WorkspaceBindings.Receipt(row);
        if (report is null || report.StoppedAt is not null || lease?.IsHeldBy(report.ReceiverInstanceId, context.Now) != true)
        {
            if (allowOffline && (row.SessionRequestId is null || receipt is not null)) return;
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "The receiver must be connected before retrying a branch session.");
        }
        var answered = receipt is not null && receipt.Generation == row.SessionGeneration && receipt.RequestId == row.SessionRequestId;
        if (row.IsOpen && row.SessionRequestId is not null && !answered)
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "A branch session request is already pending.");
        var pendingCard = (from card in context.Session.Query<Interaction>()
                           join message in context.Session.Query<Message>() on card.MessageId equals message.Id
                           where card.ProjectId == member.ProjectId && card.MembershipId == member.MembershipId &&
                               card.RequesterConnectorId == member.ParticipationConnectorId && card.State == "pending" && message.BranchId == row.BranchId
                           select card.Id).Any();
        if (pendingCard)
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "Answer or close the branch's pending interaction before retrying its session.");
        if (BranchSessionProjections.CurrentRunningBackgroundTasks(context.Session).Any(task => task.ProjectId == member.ProjectId &&
            task.MembershipId == member.MembershipId && task.BranchId == row.BranchId && task.ConnectorId == member.ParticipationConnectorId &&
            task.ReceiverInstanceId == report.ReceiverInstanceId && task.Generation == row.SessionGeneration))
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "Wait for the branch's background work to finish before retrying its session.");
        if (!row.IsOpen) return;
        var state = ReceiverTurnControls.ReadBranch(row);
        if (state is null || row.ReportInstanceId != report.ReceiverInstanceId)
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "The branch session state is unknown; wait for a current receiver report.");
        var recoveringFailure = answered && receipt!.State == "failed";
        if (state.ActiveTurn is not null || state.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser ||
            state.Activity == ReceiverActivities.Queued && !recoveringFailure || state.Queue.InFlight > 0 ||
            state.Queue.Queued > 0 && !recoveringFailure || state.Queue.WaitingUser > 0)
            throw new BusinessException(BusinessErrorCodes.ResourceBusy, "The branch session is busy; wait for its current turn to finish.");
    }
}
