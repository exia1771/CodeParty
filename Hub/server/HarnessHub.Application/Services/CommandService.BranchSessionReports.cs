using System.Text.Json;
using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class CommandService
{
    /// <summary>
    /// branch-sessions.md §7, inside the accepted report's transaction: each element describes one of the route's open
    /// branch sessions. Shape rules are the top-level ones (the element is validated as the same report with its state
    /// swapped in); an element whose session is closed or has moved to another generation is ignored, a structurally
    /// wrong one fails the whole report.
    /// </summary>
    private void RecordBranchSessionReports(
        CommandContext context,
        Guid projectId,
        Guid connectorId,
        ProjectMember member,
        Project project,
        IReadOnlyDictionary<Guid, BranchSession> branchSessionsByBranch,
        ref Dictionary<ReceiverRuntimeSnapshots.SnapshotEntryKey, ReceiverRuntimeSnapshot>? snapshots,
        ReceiverReportCommand command,
        bool sameReceiver)
    {
        // Each accepted aggregate report is authoritative. Missing entries (including
        // stale generations below) are unknown, never the previous report's idle/turn.
        // An instance replacement also drops its predecessor's runtime, even for a branch omitted in the new report.
        foreach (var row in branchSessionsByBranch.Values)
        {
            if (row.SessionClosedAt is null) row.ClearReport(clearRuntime: !sameReceiver);
        }
        // A scoped clone owns just its base session. Older receivers may still report a superseded extra row.
        if (member.ScopeBranchId is not null || command.BranchSessions is not { } elements) return;
        if (!command.Capabilities.TryGetValue(ReceiverCapabilityKeys.BranchSessions, out var capability) ||
            capability?.State != ReceiverCapabilityStates.Supported)
            throw Fail.Validation("branch_sessions requires the branch_sessions capability.", "branch_sessions");

        var baseBranch = BranchSessions.BaseBranch(member, project);
        var seen = new HashSet<Guid>();
        for (var index = 0; index < elements.Count; index++)
        {
            var field = $"branch_sessions[{index}]";
            var element = elements[index] ?? throw Fail.Validation("A branch session entry is required.", field);
            if (element.BranchId == Guid.Empty || element.BranchId == baseBranch)
                throw Fail.Validation("A branch session entry must name a branch other than the base session's.", field + ".branch_id");
            if (!seen.Add(element.BranchId)) throw Fail.Validation("Each branch appears at most once.", field + ".branch_id");

            // The same report rules, scoped to this session.
            var scoped = command with
            {
                Session = element.Session, Activity = element.Activity, ActivitySince = element.ActivitySince,
                WaitingInteractionIds = element.WaitingInteractionIds, Queue = element.Queue, ActiveTurn = element.ActiveTurn,
                LastOutcome = element.LastOutcome, Error = element.Error, Runtime = element.Runtime, Workspace = element.Workspace,
                SteeredInput = element.SteeredInput,
                BranchSessions = null
            };
            ValidateReceiverReport(context, projectId, connectorId, scoped);
            var runtimeJson = element.Runtime is null ? null : ValidateReceiverRuntime(element.Runtime, context.Now);

            if (!branchSessionsByBranch.TryGetValue(element.BranchId, out var row) ||
                !row.IsOpen || row.ConnectorId != connectorId || row.SessionGeneration != element.Generation ||
                row.SessionRequestId != element.RequestId)
                continue;
            ReceiverTurnControls.ValidateActive(context, member, row, element.BranchId, element.ActiveTurn, element.Activity, element.Queue,
                field + ".active_turn");
            ReceiverTurnSteering.ValidateReceipt(context, member, row, element.BranchId, element.SteeredInput, field + ".steered_input");
            if (element.Workspace is not null)
            {
                WorkspaceBindings.ValidateReceipt(row, element.Workspace, project.ActiveBranchId);
                row.RecordWorkspace(JsonSerializer.Serialize(WorkspaceBindings.MergePermissionReceipt(row, element.Workspace), HarnessJson.Options));
            }
            row.RecordReport(JsonSerializer.Serialize(element with { Workspace = null, Runtime = null }, HarnessJson.Options),
                command.ReceiverInstanceId, context.Now);
            if (element.Runtime is { } runtime)
            {
                snapshots ??= ReceiverRuntimeSnapshots.LoadTracked(
                    context.Session,
                    projectId,
                    member.MembershipId,
                    connectorId,
                    ReceiverRuntimeSnapshots.CandidateEntryKeys(member, project, branchSessionsByBranch.Values));
                ReceiverRuntimeSnapshots.Record(context.Session, member, row, row.BranchId, runtime, snapshots);
            }
            if (runtimeJson is not null && !string.Equals(row.RuntimeJson, runtimeJson, StringComparison.Ordinal))
            {
                row.RecordRuntime(runtimeJson);
                context.Emit("conversation.branch_updated", row.BranchId, null, new { branch_id = row.BranchId });
            }
            if (element.Activity != ReceiverActivities.Idle || element.Queue.Queued > 0 || element.Queue.InFlight > 0 || element.Queue.WaitingUser > 0)
                row.TouchSession(context.Now);
        }
    }
}
