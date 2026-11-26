using System.Text.Json;
using HarnessHub.Client.Data;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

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
            const string selectedMeaning = "高亮表示已保存的权限设置，实际应用状态单独显示。";
            if (!UsesReceiverPermissions) return "对支持的好友应用此权限；不支持的好友保留原权限。" + selectedMeaning;
            var hint = "仅修改当前可用好友的会话权限；不支持、离线或未开启会话的好友会跳过。关闭的会话下次开启生效。升级服务后可保存会话共同默认权限。" + selectedMeaning;
            var targets = ReceiverTargets().Where(target => target.Problem is null).ToArray();
            if (ReceiverSnapshotReady && targets.Select(target => ConfiguredMode(target.Member) ?? ObservedMode(target.Member)).Distinct().Count() > 1)
                hint += "\n当前好友设置不同：" + string.Join("；", targets.Select(target => target.Member.Name + "：" +
                    ((ConfiguredMode(target.Member) ?? ObservedMode(target.Member)) switch
                    {
                        ReceiverPermissionModes.WorkspaceWrite => "工作区可写",
                        ReceiverPermissionModes.FullAccess => "完全权限",
                        _ => "尚未确认"
                    })));
            return hint;
        }
    }

    public string? ChoiceStateFor(string mode)
    {
        if (!UsesReceiverPermissions || !ReceiverSnapshotReady) return null;
        if (isSubmitting && receiverSave is { } saving && saving.Branch == BranchId
            && saving.Generation == gateway.Generation && saving.Mode == mode) return "保存中";
        var targets = ReceiverTargets().Where(target => target.Problem is null).ToArray();
        if (SelectedMode != mode)
            return SelectedMode is null && targets.Any(target => (ConfiguredMode(target.Member) ?? ObservedMode(target.Member)) == mode)
                ? "部分好友" : null;
        if (writeOutcomeUnknown && writeErrorMode == mode) return "保存结果未确认";
        if (readError is not null) return "状态未更新";
        var failed = targets.Count(target => target.Member.Workspace is { } workspace
            && workspace.PermissionChange is { State: "failed" } change && change.Revision == workspace.PermissionRevision);
        if (failed > 0) return failed == targets.Length ? "应用失败" : "部分失败";
        var closed = targets.Count(target => branches.IsPermissionSessionClosed(BranchId!.Value, target.Member.MembershipId));
        if (closed == targets.Length) return "下次开启生效";
        if (targets.Any(target => target.Member.Workspace is { } workspace
            && workspace.PermissionChange is { State: "deferred" } change && change.Revision == workspace.PermissionRevision)) return "下一轮生效";
        if (targets.Any(target => target.Member.Workspace is { } workspace
            && workspace.PermissionChange is { State: "applying" } change && change.Revision == workspace.PermissionRevision)) return "应用中";
        if (closed > 0) return "部分下次开启生效";
        return targets.All(target => ObservedMode(target.Member) == mode) ? "已应用" : "等待应用";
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
                    WriteError("当前连接或会话已变化，请重新打开权限菜单。", null, permissionMode: mode);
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
        if (member.ParticipationConnectorId is null) return "未选择接入端";
        if (member.Receiver?.Capabilities is not { } capabilities) return "接入端尚未报告权限能力";
        if (!capabilities.TryGetValue(ReceiverCapabilityKeys.LivePermissionModes, out var capability)) return "接入端尚未报告原位切换权限能力";
        if (capability.State != ReceiverCapabilityStates.Supported) return "接入端不支持原位切换权限";
        if (branches.PermissionModeUnavailableReason(branch, member) is { } problem) return problem;
        if (branches.IsPermissionSessionClosed(branch, member.MembershipId)
            && (!capabilities.TryGetValue(ReceiverCapabilityKeys.SessionPermissionModes, out var nextSession)
                || nextSession.State != ReceiverCapabilityStates.Supported)) return "接入端不支持下次会话的权限预设";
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
            WriteError("当前连接或会话已变化，请重新打开权限菜单。", null, permissionMode: mode);
            return;
        }
        if (!CanEdit || mode is not (ReceiverPermissionModes.WorkspaceWrite or ReceiverPermissionModes.FullAccess))
        {
            WriteError(DisabledReason ?? "权限设置正在保存", null, permissionMode: mode);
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
                if (!group.CanManageConversation) { problems.Add("没有管理此会话的权限"); break; }
                if (selection.Completed) continue;
                var target = ReceiverTargets().FirstOrDefault(target => target.Member.MembershipId == selection.Command.MembershipId);
                if (target is null || target.Problem is not null
                    || !SameRoute(selection.Command, CommandFor(target.Member, branch.Value, mode), includeRevision: !selection.OutcomeUnknown))
                {
                    problems.Add(selection.Name + "：" + (target?.Problem ?? "会话状态已变化，请重新打开权限菜单"));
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
                    problems.Add(selection.Name + "：" + (!knownFailure ? "结果未确认，重新选择时核对原请求；" : string.Empty) + UiError.From(exception).Message);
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
