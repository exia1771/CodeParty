using System.Text.Json;
using HarnessHub.Client.Data;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Branches;

public sealed partial class BranchPermissionSettingsViewModel
{
    private long? receiverReadGeneration;
    private readonly Dictionary<Guid, ReceiverSelection> unknownReceiverSelections = [];
    private (Guid Branch, long Generation, string Mode)? receiverSave;

    private sealed record ReceiverTarget(MemberView Member, string? Problem);
    private sealed class ReceiverSelection(string name, RequestReceiverPermissionModeCommand command, string key, long connectionGeneration)
    {
        public string Name { get; } = name;
        public RequestReceiverPermissionModeCommand Command { get; } = command;
        public string Key { get; } = key;
        public long ConnectionGeneration { get; } = connectionGeneration;
        public bool Completed { get; set; }
        public bool OutcomeUnknown { get; set; }
    }

    public bool UsesReceiverPermissions => !gateway.SupportsBranchPermissionSettings && gateway.SupportsLivePermissionModes;
    private bool ReceiverSnapshotReady => receiverReadGeneration == gateway.Generation && branches.HasSessionSnapshot;

    /// <summary>Highlight the service's saved setting. Native application is a separate, potentially deferred fact.</summary>
    public string? SelectedMode
    {
        get
        {
            if (!UsesReceiverPermissions) return Settings?.DefaultPermissionMode;
            if (!ReceiverSnapshotReady) return null;
            var targets = ReceiverTargets().Where(target => target.Problem is null).ToArray();
            if (targets.Length == 0) return null;
            var modes = targets.Select(target => ConfiguredMode(target.Member) ?? ObservedMode(target.Member)).Distinct().ToArray();
            return modes.Length == 1 ? modes[0] : null;
        }
    }

    public string SelectionHint
    {
        get
        {
            var selectedMeaning = Loc.T("Settings.0190");
            if (!UsesReceiverPermissions) return Loc.T("Settings.0191") + selectedMeaning;
            var hint = Loc.T("Settings.0192") + selectedMeaning;
            var targets = ReceiverTargets().Where(target => target.Problem is null).ToArray();
            if (ReceiverSnapshotReady && targets.Select(target => ConfiguredMode(target.Member) ?? ObservedMode(target.Member)).Distinct().Count() > 1)
                hint += Loc.T("Settings.0193") + string.Join("；", targets.Select(target => target.Member.Name + "：" +
                    ((ConfiguredMode(target.Member) ?? ObservedMode(target.Member)) switch
                    {
                        ReceiverPermissionModes.WorkspaceWrite => Loc.T("Settings.0194"),
                        ReceiverPermissionModes.FullAccess => Loc.T("Settings.0195"),
                        _ => Loc.T("Settings.0196")
                    })));
            return hint;
        }
    }

    public string? ChoiceStateFor(string mode)
    {
        if (!UsesReceiverPermissions || !ReceiverSnapshotReady) return null;
        if (isSubmitting && receiverSave is { } saving && saving.Branch == BranchId
            && saving.Generation == gateway.Generation && saving.Mode == mode) return Loc.T("Settings.0197");
        var targets = ReceiverTargets().Where(target => target.Problem is null).ToArray();
        if (SelectedMode != mode)
            return SelectedMode is null && targets.Any(target => (ConfiguredMode(target.Member) ?? ObservedMode(target.Member)) == mode)
                ? Loc.T("Settings.0198") : null;
        if (writeOutcomeUnknown && writeErrorMode == mode) return Loc.T("Settings.0199");
        if (readError is not null) return Loc.T("Settings.0200");
        var failed = targets.Count(target => target.Member.Workspace is { } workspace
            && workspace.PermissionChange is { State: "failed" } change && change.Revision == workspace.PermissionRevision);
        if (failed > 0) return failed == targets.Length ? Loc.T("Settings.0201") : Loc.T("Settings.0202");
        var closed = targets.Count(target => branches.IsPermissionSessionClosed(BranchId!.Value, target.Member.MembershipId));
        if (closed == targets.Length) return Loc.T("Settings.0203");
        if (targets.Any(target => target.Member.Workspace is { } workspace
            && workspace.PermissionChange is { State: "deferred" } change && change.Revision == workspace.PermissionRevision)) return Loc.T("Settings.0204");
        if (targets.Any(target => target.Member.Workspace is { } workspace
            && workspace.PermissionChange is { State: "applying" } change && change.Revision == workspace.PermissionRevision)) return Loc.T("Settings.0205");
        if (closed > 0) return Loc.T("Settings.0206");
        return targets.All(target => ObservedMode(target.Member) == mode) ? Loc.T("Settings.0207") : Loc.T("Settings.0208");
    }

    private static string? ConfiguredMode(MemberView member) => member.Workspace?.PermissionMode is
        ReceiverPermissionModes.WorkspaceWrite or ReceiverPermissionModes.FullAccess ? member.Workspace.PermissionMode : null;

    /// <summary>Only CAS identity and availability matter; heartbeat timestamps do not rebuild a focused menu.</summary>
    public string? ChoiceIdentity => UsesReceiverPermissions ? JsonSerializer.Serialize(new
    {
        Generation = gateway.Generation,
        Branch = BranchId,
        Ready = ReceiverSnapshotReady,
        Targets = ReceiverTargets().Select(target => new
        {
            target.Member.MembershipId,
            target.Member.ParticipationConnectorId,
            Instance = target.Member.Receiver?.ReceiverInstanceId,
            Generation = target.Member.Workspace?.Generation,
            Request = target.Member.Workspace?.RequestId,
            Revision = target.Member.Workspace?.PermissionRevision,
            target.Problem
        }).ToArray()
    }) : null;

    /// <summary>Called while rendering, so opening another connection or changing a native route cannot retarget an old choice.</summary>
    public Func<Task> CaptureSelection(string mode, string idempotencyKey, Func<bool>? isCurrent = null)
    {
        var branch = BranchId;
        var generation = gateway.Generation;
        if (!UsesReceiverPermissions)
        {
            var version = Settings?.Version;
            return async () =>
            {
                if (isCurrent?.Invoke() == false || lifetime.IsCancellationRequested) return;
                if (gateway.Generation != generation || branch is null || BranchId != branch || !gateway.SupportsBranchPermissionSettings)
                {
                    WriteError(Loc.T("Settings.0209"), null, permissionMode: mode);
                    return;
                }
                if (version is { } revision) await SelectAsync(branch.Value, revision, null, mode, idempotencyKey);
            };
        }
        ReceiverSelection[] selections = branch is not { } branchId ? [] : ReceiverTargets().Where(target => target.Problem is null).Select(target =>
        {
            var member = target.Member;
            var command = CommandFor(member, branchId, mode);
            if (unknownReceiverSelections.TryGetValue(member.MembershipId, out var prior)
                && prior.ConnectionGeneration == generation && prior.Command.PermissionMode == mode
                && SameRoute(prior.Command, command, includeRevision: false)) return prior;
            return new ReceiverSelection(member.Name, command, idempotencyKey + ":" + member.MembershipId.ToString("N"), generation);
        }).ToArray();
        return () => SelectReceiverPermissionsAsync(branch, generation, mode, selections, isCurrent);
    }

    private static RequestReceiverPermissionModeCommand CommandFor(MemberView member, Guid branch, string mode) => new()
    {
        BranchId = branch, MembershipId = member.MembershipId, PermissionMode = mode,
        ExpectedConnectorId = member.ParticipationConnectorId!.Value,
        ExpectedReceiverInstanceId = member.Receiver!.ReceiverInstanceId!.Value,
        ExpectedGeneration = member.Workspace!.Generation, ExpectedRequestId = member.Workspace.RequestId,
        ExpectedPermissionRevision = member.Workspace.PermissionRevision
    };

    private static bool SameRoute(RequestReceiverPermissionModeCommand left, RequestReceiverPermissionModeCommand right, bool includeRevision) =>
        left.BranchId == right.BranchId && left.MembershipId == right.MembershipId
        && left.ExpectedConnectorId == right.ExpectedConnectorId && left.ExpectedReceiverInstanceId == right.ExpectedReceiverInstanceId
        && left.ExpectedGeneration == right.ExpectedGeneration && left.ExpectedRequestId == right.ExpectedRequestId
        && (!includeRevision || left.ExpectedPermissionRevision == right.ExpectedPermissionRevision);

    private IReadOnlyList<ReceiverTarget> ReceiverTargets() => BranchId is not { } branch ? []
        : branches.ActivityMembers.Where(member => !member.Archived).OrderBy(member => member.Name, StringComparer.Ordinal)
            .ThenBy(member => member.MembershipId).Select(member => new ReceiverTarget(member, ReceiverProblem(member, branch))).ToArray();

    private string? ReceiverProblem(MemberView member, Guid branch)
    {
        if (member.ParticipationConnectorId is null) return Loc.T("Settings.0210");
        if (member.Receiver?.Capabilities is not { } capabilities) return Loc.T("Settings.0211");
        if (!capabilities.TryGetValue(ReceiverCapabilityKeys.LivePermissionModes, out var capability)) return Loc.T("Settings.0212");
        if (capability.State != ReceiverCapabilityStates.Supported) return Loc.T("Settings.0213");
        if (branches.PermissionModeUnavailableReason(branch, member) is { } problem) return problem;
        if (branches.IsPermissionSessionClosed(branch, member.MembershipId)
            && (!capabilities.TryGetValue(ReceiverCapabilityKeys.SessionPermissionModes, out var nextSession)
                || nextSession.State != ReceiverCapabilityStates.Supported)) return Loc.T("Settings.0214");
        return null;
    }

    private string? ObservedMode(MemberView member)
    {
        if (BranchId is not { } branch || member.Workspace is not { } workspace) return null;
        if (branches.IsPermissionSessionClosed(branch, member.MembershipId)) return workspace.PermissionMode;
        return workspace.PermissionRevision == 0 ? workspace.Applied?.PermissionMode
            : workspace.PermissionChange is { State: "applied" } change && change.Revision == workspace.PermissionRevision
                ? change.PermissionMode : null;
    }

    private IEnumerable<string> ReceiverProblems(string mode)
    {
        foreach (var target in ReceiverTargets())
        {
            if (target.Problem is { } problem) yield return target.Member.Name + "：" + problem;
            else if (target.Member.Workspace is { PermissionMode: var desired, PermissionChange: { State: "failed" } change }
                && desired == mode) yield return target.Member.Name + "：" + ProblemReason(change.ErrorCode);
        }
    }

    private async Task RefreshReceiverPermissionsAsync(Guid branch)
    {
        var serial = ++readSerial;
        var generation = gateway.Generation;
        isReading = true;
        settings = null;
        Changed();
        try
        {
            await branches.RefreshSessionsAsync();
            if (serial != readSerial || BranchId != branch || gateway.Generation != generation || lifetime.IsCancellationRequested) return;
            receiverReadGeneration = generation;
            readError = branches.SessionReadError;
        }
        finally
        {
            if (serial == readSerial) { isReading = false; Changed(); }
        }
    }

    private void OnSessionStateChanged()
    {
        if (UsesReceiverPermissions) Changed();
    }

    private void ResetReceiverSelection()
    {
        receiverReadGeneration = null;
        unknownReceiverSelections.Clear();
        receiverSave = null;
    }

    private async Task SelectReceiverPermissionsAsync(Guid? branch, long generation, string mode, ReceiverSelection[] selections, Func<bool>? isCurrent)
    {
        if (lifetime.IsCancellationRequested || isSubmitting || isCurrent?.Invoke() == false) return;
        if (branch is null || BranchId != branch || generation != gateway.Generation || !UsesReceiverPermissions)
        {
            WriteError(Loc.T("Settings.0209"), null, permissionMode: mode);
            return;
        }
        if (!CanEdit || mode is not (ReceiverPermissionModes.WorkspaceWrite or ReceiverPermissionModes.FullAccess))
        {
            WriteError(DisabledReason ?? Loc.T("Settings.0215"), null, permissionMode: mode);
            return;
        }
        if (selections.Length == 0) return;
        readSerial++;
        isReading = false;
        isSubmitting = true;
        receiverSave = (branch.Value, generation, mode);
        readError = writeError = null;
        writeErrorMode = null;
        writeOutcomeUnknown = false;
        ClearWriteNotice();
        Changed();
        var problems = new List<string>();
        var unknown = false;
        try
        {
            foreach (var selection in selections)
            {
                if (lifetime.IsCancellationRequested || isCurrent?.Invoke() == false || branch != BranchId || generation != gateway.Generation) break;
                if (!group.CanManageConversation) { problems.Add(Loc.T("Settings.0216")); break; }
                if (selection.Completed) continue;
                var target = ReceiverTargets().FirstOrDefault(target => target.Member.MembershipId == selection.Command.MembershipId);
                if (target is null || target.Problem is not null
                    || !SameRoute(selection.Command, CommandFor(target.Member, branch.Value, mode), includeRevision: !selection.OutcomeUnknown))
                {
                    problems.Add(selection.Name + "：" + (target?.Problem ?? Loc.T("Settings.0217")));
                    continue;
                }
                try
                {
                    await gateway.AdminAsync(admin => admin.RequestReceiverPermissionModeAsync(projectId, selection.Command,
                        new CommandOptions { IdempotencyKey = selection.Key }, lifetime.Token));
                    selection.Completed = true;
                    if (branch == BranchId && generation == gateway.Generation && !lifetime.IsCancellationRequested)
                        unknownReceiverSelections.Remove(selection.Command.MembershipId);
                }
                catch (Exception exception)
                {
                    var knownFailure = exception is NotSupportedException || exception is HarnessHubBusinessException
                        { Code: not (BusinessErrorCodes.ServiceUnreachable or BusinessErrorCodes.UnsupportedContractVersion) };
                    selection.OutcomeUnknown = !knownFailure;
                    selection.Completed = knownFailure;
                    if (branch == BranchId && generation == gateway.Generation && !lifetime.IsCancellationRequested)
                    {
                        if (knownFailure) unknownReceiverSelections.Remove(selection.Command.MembershipId);
                        else unknownReceiverSelections[selection.Command.MembershipId] = selection;
                    }
                    unknown |= !knownFailure;
                    problems.Add(selection.Name + "：" + (!knownFailure ? Loc.T("Settings.0218") : string.Empty) + UiError.From(exception).Message);
                }
            }
            if (branch == BranchId && generation == gateway.Generation && !lifetime.IsCancellationRequested && problems.Count > 0)
                WriteError(string.Join("\n", problems), null, outcomeUnknown: unknown, permissionMode: mode);
        }
        finally
        {
            isSubmitting = false;
            if (receiverSave is { } saving && saving.Branch == branch && saving.Generation == generation) receiverSave = null;
            Changed();
        }
        if (branch == BranchId && generation == gateway.Generation && !lifetime.IsCancellationRequested) await RefreshAsync();
    }
}
