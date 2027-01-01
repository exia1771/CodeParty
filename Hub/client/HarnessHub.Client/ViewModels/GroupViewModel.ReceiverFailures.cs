using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels;

public sealed partial class GroupViewModel
{
    private readonly Dictionary<(Guid BranchKey, Guid MembershipId), WorkspacePreflightFailure> preflightWorkspaceFailures = [];

    private sealed record WorkspacePreflightFailure(Guid MembershipId, Guid? BranchId, string Error, long ObservedGeneration);

    public ReceiverEventFailuresViewModel ReceiverFailures { get; } = new();

    public ObservableCollection<WorkspaceFailureRow> WorkspaceFailures { get; } = [];

    public bool HasWorkspaceFailures => WorkspaceFailures.Count > 0;

    internal event Action? WorkspaceFailuresChanged;

    internal void RecordPreflightWorkspaceSelection(Guid membershipId, Guid? branchId, string? error)
    {
        if (membershipId == Guid.Empty) return;
        var resolvedBranchId = branchId ?? Branches?.ViewedBranchId ?? Branches?.ActiveBranchId;
        var branchKey = resolvedBranchId ?? Guid.Empty;
        var observedGeneration = FindCurrentWorkspace(membershipId, resolvedBranchId)?.Generation ?? 0;
        var message = string.IsNullOrWhiteSpace(error) ? Loc.T("Chat.0800") : error.Trim();
        preflightWorkspaceFailures[(branchKey, membershipId)] = new WorkspacePreflightFailure(membershipId, resolvedBranchId, message, observedGeneration);
        RefreshWorkspaceFailures();
    }

    internal void ClearPreflightWorkspaceFailure(Guid membershipId, Guid? branchId)
    {
        if (membershipId == Guid.Empty) return;
        if (preflightWorkspaceFailures.Remove((branchId ?? Guid.Empty, membershipId)))
            RefreshWorkspaceFailures();
    }

    internal void OnWorkspaceRecoveryApplied(Guid membershipId, Guid? branchId)
    {
        ClearPreflightWorkspaceFailure(membershipId, branchId);
        if (Branches is { } branches)
            _ = branches.RefreshAsync();
    }

    private ReceiverWorkspaceView? FindCurrentWorkspace(Guid membershipId, Guid? branchId)
    {
        if (branchId is { } targetBranchId && Branches?.FindWorkspace(membershipId, targetBranchId) is { } branchWorkspace)
            return branchWorkspace;
        if (WorkspaceSessions?.Members.FirstOrDefault(item => item.MembershipId == membershipId) is { } wsMember)
        {
            var ws = wsMember.Workspace;
            if (branchId is null || ws?.BranchId == branchId) return ws;
        }
        return null;
    }

    private bool TryTakeOrUpdatePreflight(Guid membershipId, Guid? viewedBranchId, ReceiverWorkspaceView? workspace, out WorkspacePreflightFailure? preflight)
    {
        (Guid BranchKey, Guid MembershipId)? matchKey = null;
        if (viewedBranchId is { } vb)
        {
            if (preflightWorkspaceFailures.ContainsKey((vb, membershipId)))
                matchKey = (vb, membershipId);
        }
        else if (Branches is { IsSupported: true, ActiveBranchId: { } active })
        {
            if (preflightWorkspaceFailures.ContainsKey((active, membershipId)))
                matchKey = (active, membershipId);
        }
        else
        {
            var wsBranchKey = workspace?.BranchId ?? Guid.Empty;
            if (preflightWorkspaceFailures.ContainsKey((wsBranchKey, membershipId)))
                matchKey = (wsBranchKey, membershipId);
            else if (preflightWorkspaceFailures.ContainsKey((Guid.Empty, membershipId)))
                matchKey = (Guid.Empty, membershipId);
            else
            {
                var first = preflightWorkspaceFailures.Keys.FirstOrDefault(item => item.MembershipId == membershipId);
                if (first.MembershipId == membershipId) matchKey = first;
            }
        }

        if (matchKey is not { } key || !preflightWorkspaceFailures.TryGetValue(key, out preflight))
        {
            preflight = null;
            return false;
        }

        if (workspace is not null
            && !string.Equals(workspace.State, "failed", StringComparison.OrdinalIgnoreCase)
            && workspace.Generation > preflight.ObservedGeneration)
        {
            preflightWorkspaceFailures.Remove(key);
            preflight = null;
            return false;
        }

        return true;
    }

    internal void RefreshWorkspaceFailures()
    {
        var viewedBranchId = Branches?.ViewedBranchId;
        ReceiverWorkspaceView? WorkspaceFor(MemberViewModel member) =>
            member.MembershipId is { } mid ? FindCurrentWorkspace(mid, viewedBranchId) : null;

        if (IsDirect && DirectFriend is { } directFriend)
            directFriend.UpdateWorkspace(WorkspaceFor(directFriend));

        var candidates = new List<MemberViewModel>();
        var seen = new HashSet<Guid>();
        if (IsDirect && DirectFriend is { MembershipId: { } directMid } && directMid != Guid.Empty && seen.Add(directMid))
            candidates.Add(DirectFriend);
        foreach (var member in Members)
        {
            if (member.MembershipId is { } mid && mid != Guid.Empty && seen.Add(mid))
                candidates.Add(member);
        }

        var items = new List<WorkspaceFailureRow>();
        foreach (var member in candidates)
        {
            var membershipId = member.MembershipId!.Value;
            var workspace = WorkspaceFor(member);
            var hasReceiptFailure = workspace is { State: "failed" };
            var hasPreflight = TryTakeOrUpdatePreflight(membershipId, viewedBranchId, workspace, out var preflight);
            if (!hasReceiptFailure && !hasPreflight)
            {
                member.UpdateWorkspaceFailureKey(null);
                continue;
            }

            var branchRow = Branches?.Members.FirstOrDefault(item => item.MembershipId == membershipId);
            var errorCode = workspace is null ? null : WorkspaceMemberViewModel.Confirmed(workspace)?.ErrorCode ?? workspace.Applied?.ErrorCode;
            var requiresSelection = hasPreflight || WorkspaceFailureRow.IsSelectionErrorCode(errorCode);
            var errorText = hasReceiptFailure
                ? WorkspaceMemberViewModel.FailureText(errorCode)
                : preflight!.Error;
            var shortStatusKey = WorkspaceFailureRow.ShortStatusKeyFor(errorCode, hasPreflight);
            member.UpdateWorkspaceFailureKey(shortStatusKey);
            var shortStatus = Loc.T(shortStatusKey);
            var effectiveWorkspace = workspace ?? new ReceiverWorkspaceView
            {
                Generation = 0,
                RequestId = null,
                HistoryAfterEventSeq = 0,
                RequestedPath = branchRow?.WorkspaceView?.RequestedPath,
                State = "selection_required",
                BranchId = preflight?.BranchId ?? viewedBranchId
            };
            var gateway = Branches?.Gateway ?? WorkspaceSessions?.Gateway;
            var canChoose = gateway?.SupportsConversationReceiverWorkspaces == true
                && !ReceiversLocked && !IsTaskConversation && CanManageConversation && member.ScopeBranchId is null;
            var canSwitch = !ReceiversLocked && Branches?.CanConfigureReceiver(member) == true;
            var canRetry = hasReceiptFailure && (branchRow?.CanRetry == true || (!IsTaskConversation && CanManageConversation));
            var existing = WorkspaceFailures.FirstOrDefault(item => item.MembershipId == membershipId
                && item.Generation == effectiveWorkspace.Generation
                && item.RequestId == effectiveWorkspace.RequestId
                && item.ConnectorId == member.ParticipationConnectorId
                && item.WorkspaceBranchId == effectiveWorkspace.BranchId
                && item.HasReceiptFailure == hasReceiptFailure);
            if (existing is not null)
            {
                existing.Refresh(member, branchRow, effectiveWorkspace, errorText, canRetry, canChoose, canSwitch,
                    hasReceiptFailure, requiresSelection, shortStatus, shortStatusKey);
                items.Add(existing);
            }
            else
            {
                items.Add(new WorkspaceFailureRow(this, member, branchRow, effectiveWorkspace, errorText, canRetry, canChoose, canSwitch,
                    hasReceiptFailure, requiresSelection, shortStatus, shortStatusKey));
            }
        }

        foreach (var stale in WorkspaceFailures)
        {
            if (!items.Contains(stale))
                stale.CancelActiveRecovery();
        }
        if (WorkspaceFailures.Count == 0 && items.Count == 0) return;

        WorkspaceFailures.Clear();
        foreach (var item in items) WorkspaceFailures.Add(item);
        OnPropertyChanged(nameof(HasWorkspaceFailures));
        WorkspaceFailuresChanged?.Invoke();
    }
}

public sealed class WorkspaceFailureRow : ObservableObject
{
    private readonly GroupViewModel group;
    private MemberViewModel member;
    private BranchMemberStatusViewModel? branchMember;
    private ReceiverWorkspaceView workspace;
    private string errorText;
    private string shortStatusText;
    private string? shortStatusKey;
    private bool canRetry;
    private bool canChooseFolder;
    private bool canSwitchReceiver;
    private bool hasReceiptFailure;
    private bool requiresDirectorySelection;
    private bool isBusy;
    private string? error;
    private CancellationTokenSource? activeRecoveryCts;
    private long recoveryAttemptSerial;

    internal WorkspaceFailureRow(
        GroupViewModel group,
        MemberViewModel member,
        BranchMemberStatusViewModel? branchMember,
        ReceiverWorkspaceView workspace,
        string errorText,
        bool canRetry,
        bool canChooseFolder,
        bool canSwitchReceiver,
        bool hasReceiptFailure = true,
        bool requiresDirectorySelection = false,
        string? shortStatusText = null,
        string? shortStatusKey = null)
    {
        this.group = group;
        this.member = member;
        this.branchMember = branchMember;
        this.workspace = workspace;
        this.errorText = errorText;
        this.canRetry = canRetry;
        this.canChooseFolder = canChooseFolder;
        this.canSwitchReceiver = canSwitchReceiver;
        this.hasReceiptFailure = hasReceiptFailure;
        this.requiresDirectorySelection = requiresDirectorySelection;
        this.shortStatusKey = shortStatusKey;
        this.shortStatusText = string.IsNullOrWhiteSpace(shortStatusText)
            ? requiresDirectorySelection ? Loc.T("Chat.0796") : Loc.T("Chat.0795")
            : shortStatusText;
        RetryCommand = new RelayCommand(ExecuteRetry, () => !IsBusy && CanRetry);
    }

    internal static bool IsSelectionErrorCode(string? errorCode) => errorCode is
        "workspace_selection_required" or "workspace_required" or "invalid_workspace_path";

    internal static string ShortStatusKeyFor(string? errorCode, bool requiresSelection) =>
        requiresSelection || IsSelectionErrorCode(errorCode) ? "Chat.0796"
        : string.Equals(errorCode, "directory_unavailable", StringComparison.OrdinalIgnoreCase) ? "Chat.0797"
        : "Chat.0795";

    public Guid MembershipId => member.MembershipId ?? Guid.Empty;
    public Guid? ConnectorId => member.ParticipationConnectorId;
    public Guid? WorkspaceBranchId => workspace.BranchId;
    public long Generation => workspace.Generation;
    public Guid? RequestId => workspace.RequestId;
    public string MemberName => member.Name;
    public string? RequestedPath => workspace.RequestedPath;
    public MemberViewModel Member => member;
    public bool HasReceiptFailure => hasReceiptFailure;
    public bool RequiresDirectorySelection => requiresDirectorySelection;
    public string ShortStatusText => shortStatusKey is not null ? Loc.T(shortStatusKey) : shortStatusText;
    public string ErrorSummary => errorText;
    public string PrimaryActionLabel => CanChooseFolder || CanSwitchReceiver ? Loc.T("Chat.0799") : Overview.MemberSessionAction.Title;
    public string Title => Loc.F("Chat.0787", member.Name, errorText);
    public string Detail
    {
        get
        {
            var pathPart = !string.IsNullOrWhiteSpace(workspace.RequestedPath)
                ? Loc.F("Chat.0788", workspace.RequestedPath)
                : requiresDirectorySelection
                    ? Loc.T("Chat.0800")
                    : Loc.T("Chat.0789");
            return $"{pathPart} · {Loc.T("Chat.0785")}";
        }
    }
    public bool CanRetry => canRetry;
    internal bool CanRetryBranch => HasReceiptFailure && RetryCommand.CanExecute(null)
        && branchMember?.RetryFreshCommand.CanExecute(null) == true;
    public bool CanChooseFolder => canChooseFolder;
    public bool CanSwitchReceiver => canSwitchReceiver;
    public bool IsBusy { get => isBusy; private set { if (SetProperty(ref isBusy, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string? Error { get => error; private set => SetProperty(ref error, value); }
    public ICommand RetryCommand { get; }
    public string AccessibleText => $"{Title} {Detail} {Error}";

    internal void Refresh(
        MemberViewModel nextMember,
        BranchMemberStatusViewModel? nextBranchMember,
        ReceiverWorkspaceView nextWorkspace,
        string nextErrorText,
        bool nextCanRetry,
        bool nextCanChoose,
        bool nextCanSwitch,
        bool nextHasReceiptFailure = true,
        bool nextRequiresDirectorySelection = false,
        string? nextShortStatusText = null,
        string? nextShortStatusKey = null)
    {
        var expectedState = nextHasReceiptFailure ? "failed" : nextWorkspace.State;
        var targetChanged = (nextMember.MembershipId ?? Guid.Empty) != MembershipId
            || nextMember.ParticipationConnectorId != ConnectorId
            || nextHasReceiptFailure != hasReceiptFailure
            || nextWorkspace.Generation != Generation
            || nextWorkspace.RequestId != RequestId
            || nextWorkspace.BranchId != WorkspaceBranchId
            || (nextHasReceiptFailure && !string.Equals(expectedState, "failed", StringComparison.Ordinal));

        member = nextMember;
        branchMember = nextBranchMember;
        workspace = nextWorkspace;
        errorText = nextErrorText;
        canRetry = nextCanRetry;
        canChooseFolder = nextCanChoose;
        canSwitchReceiver = nextCanSwitch;
        hasReceiptFailure = nextHasReceiptFailure;
        requiresDirectorySelection = nextRequiresDirectorySelection;
        shortStatusKey = nextShortStatusKey;
        shortStatusText = string.IsNullOrWhiteSpace(nextShortStatusText)
            ? nextRequiresDirectorySelection ? Loc.T("Chat.0796") : Loc.T("Chat.0795")
            : nextShortStatusText;
        if (targetChanged) CancelActiveRecovery();
        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

    internal void CancelActiveRecovery()
    {
        ++recoveryAttemptSerial;
        var cts = activeRecoveryCts;
        activeRecoveryCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
        if (isBusy) SetBusy(false);
    }

    internal ConversationReceiverPickerViewModel? CreateRecoveryPicker(Func<bool>? hostScopeIsCurrent = null)
    {
        if (group.ProjectId is not { } targetProjectId) return null;
        var targetBranches = group.Branches;
        var targetGateway = targetBranches?.Gateway ?? group.WorkspaceSessions?.Gateway;
        if (targetGateway is null) return null;

        var targetMembershipId = MembershipId;
        var targetBranchId = WorkspaceBranchId ?? targetBranches?.ViewedBranchId ?? targetBranches?.ActiveBranchId;
        var targetGeneration = Generation;
        var targetRequestId = RequestId;
        var targetHasReceiptFailure = HasReceiptFailure;
        var targetGatewayGeneration = targetGateway.Generation;
        if (targetMembershipId == Guid.Empty) return null;

        bool IsPickerScopeCurrent()
        {
            if (hostScopeIsCurrent is not null && !hostScopeIsCurrent()) return false;
            if (group.ProjectId != targetProjectId || !ReferenceEquals(group.Branches, targetBranches)) return false;
            var currentGateway = targetBranches?.Gateway ?? group.WorkspaceSessions?.Gateway;
            if (!ReferenceEquals(currentGateway, targetGateway) || targetGateway.Generation != targetGatewayGeneration) return false;
            if (targetBranches is not null && !MatchesBranchScope(targetBranches, targetBranchId)) return false;
            if (!group.WorkspaceFailures.Contains(this)) return false;
            if (MembershipId != targetMembershipId || HasReceiptFailure != targetHasReceiptFailure) return false;
            if (targetHasReceiptFailure && (Generation != targetGeneration || RequestId != targetRequestId)) return false;
            return true;
        }

        if (!IsPickerScopeCurrent()) return null;

        return new ConversationReceiverPickerViewModel(
            targetGateway,
            targetProjectId,
            targetMembershipId,
            targetBranchId,
            $"{group.Name} · {MemberName}",
            IsPickerScopeCurrent,
            group.ReceiversLocked,
            group.IsDirect,
            onApplied: () => group.OnWorkspaceRecoveryApplied(targetMembershipId, targetBranchId),
            requireWorkspaceConfirmation: RequiresDirectorySelection,
            defaultConnectorId: Member?.DefaultConnectorId);
    }

    internal bool OpenPrimaryRecovery(System.Windows.Window? owner, Func<bool>? hostScopeIsCurrent = null)
    {
        if (IsBusy) return false;
        if (owner is not null && (CanChooseFolder || CanSwitchReceiver) && CreateRecoveryPicker(hostScopeIsCurrent) is { } picker)
        {
            Views.Members.ConversationReceiverWindow.Open(owner, picker);
            return true;
        }
        if (CanRetry)
        {
            ExecuteRetry();
            return true;
        }
        return false;
    }

    private static bool MatchesBranchScope(ConversationBranchesViewModel branches, Guid? targetBranchId)
    {
        if (targetBranchId is { } expectedBranchId)
        {
            if (branches.ViewedBranchId is { } currentViewed)
                return currentViewed == expectedBranchId;
            if (branches.ActiveBranchId is { } currentActive)
                return currentActive == expectedBranchId;
            return true;
        }
        return branches.ViewedBranchId is null && branches.ActiveBranchId is null;
    }

    internal async Task RecoverChooseFolderAsync(
        Func<ServiceGateway, ConnectorOption, string, string?, string?> pickDirectory,
        Func<bool>? hostScopeIsCurrent = null)
    {
        if (IsBusy) return;
        if (group.ProjectId is not { } targetProjectId || group.Branches is not { } targetBranches) return;
        var targetGateway = targetBranches.Gateway;
        if (!targetGateway.SupportsConversationReceiverWorkspaces) return;

        var targetMembershipId = MembershipId;
        var initialViewedBranchId = targetBranches.ViewedBranchId;
        var targetBranchId = WorkspaceBranchId ?? initialViewedBranchId ?? targetBranches.ActiveBranchId;
        var targetConnectorId = ConnectorId;
        var targetGeneration = Generation;
        var targetRequestId = RequestId;
        var targetHasReceiptFailure = HasReceiptFailure;
        var targetGatewayGeneration = targetGateway.Generation;
        var targetMemberName = MemberName;
        var targetRequestedPath = RequestedPath;
        if (targetMembershipId == Guid.Empty || (targetHasReceiptFailure && targetBranchId == Guid.Empty)) return;

        var attemptId = ++recoveryAttemptSerial;
        var attemptCts = new CancellationTokenSource();
        var oldCts = activeRecoveryCts;
        activeRecoveryCts = attemptCts;
        oldCts?.Cancel();
        oldCts?.Dispose();

        Guid? lockedConnectorId = targetConnectorId;

        bool IsRecoveryTargetValid()
        {
            if (recoveryAttemptSerial != attemptId || attemptCts.IsCancellationRequested) return false;
            if (hostScopeIsCurrent is not null && !hostScopeIsCurrent()) return false;
            if (group.ProjectId != targetProjectId || !ReferenceEquals(group.Branches, targetBranches)) return false;
            if (!ReferenceEquals(targetBranches.Gateway, targetGateway) || targetGateway.Generation != targetGatewayGeneration) return false;
            if (!MatchesBranchScope(targetBranches, targetBranchId)) return false;
            if (!group.WorkspaceFailures.Contains(this)) return false;
            if (MembershipId != targetMembershipId || HasReceiptFailure != targetHasReceiptFailure) return false;
            if (Generation != targetGeneration || RequestId != targetRequestId) return false;
            if (targetHasReceiptFailure && !string.Equals(workspace.State, "failed", StringComparison.Ordinal)) return false;
            if (workspace.BranchId is { } rowBranchId && targetBranchId is { } bId && rowBranchId != bId) return false;
            if (lockedConnectorId is { } expectedConn && ConnectorId != expectedConn) return false;

            if (group.Members.FirstOrDefault(item => item.MembershipId == targetMembershipId) is { } liveMember &&
                lockedConnectorId is { } expectedLiveConn &&
                liveMember.ParticipationConnectorId != expectedLiveConn)
            {
                return false;
            }

            if (targetHasReceiptFailure)
            {
                if (targetBranches.Members.FirstOrDefault(item => item.MembershipId == targetMembershipId)?.WorkspaceView is { } liveBranchWs)
                {
                    if (!string.Equals(liveBranchWs.State, "failed", StringComparison.Ordinal) ||
                        liveBranchWs.Generation != targetGeneration ||
                        liveBranchWs.RequestId != targetRequestId ||
                        (liveBranchWs.BranchId is { } liveBranchId && targetBranchId is { } expBranch && liveBranchId != expBranch))
                    {
                        return false;
                    }
                }
                else if (group.WorkspaceSessions?.Members.FirstOrDefault(item => item.MembershipId == targetMembershipId)?.Workspace is { } liveWs &&
                    (liveWs.BranchId is null || targetBranchId is null || liveWs.BranchId == targetBranchId))
                {
                    if (!string.Equals(liveWs.State, "failed", StringComparison.Ordinal) ||
                        liveWs.Generation != targetGeneration ||
                        liveWs.RequestId != targetRequestId)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        if (!IsRecoveryTargetValid())
        {
            if (ReferenceEquals(activeRecoveryCts, attemptCts)) activeRecoveryCts = null;
            attemptCts.Dispose();
            return;
        }

        void OnBranchPropertyChanged(object? _, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(ConversationBranchesViewModel.ViewedBranchId) or nameof(ConversationBranchesViewModel.ActiveBranchId))
            {
                if (!IsRecoveryTargetValid())
                    CancelActiveRecovery();
            }
        }

        targetBranches.PropertyChanged += OnBranchPropertyChanged;
        SetBusy(true, Loc.T("Chat.0793"));

        try
        {
            using var picker = new ConversationReceiverPickerViewModel(
                targetGateway,
                targetProjectId,
                targetMembershipId,
                targetBranchId,
                $"{group.Name} · {targetMemberName}",
                IsRecoveryTargetValid,
                group.ReceiversLocked,
                group.IsDirect,
                requireWorkspaceConfirmation: true,
                defaultConnectorId: Member?.DefaultConnectorId);
            using var cancelRegistration = attemptCts.Token.Register(picker.Dispose);

            var loaded = await picker.LoadAsync();
            if (!IsRecoveryTargetValid() || !picker.IsScopeCurrent) return;
            if (!loaded || picker.CurrentView is not { } receiver)
            {
                SetError(picker.Error ?? Loc.T("Member.0235"));
                return;
            }

            if (lockedConnectorId is { } expectedBeforeLoad &&
                receiver.ConnectorId is { } serverConnector &&
                serverConnector != expectedBeforeLoad)
            {
                return;
            }
            lockedConnectorId ??= receiver.ConnectorId;
            if (!IsRecoveryTargetValid() || lockedConnectorId is not { } resolvedConnectorId) return;

            var choice = picker.Choices.FirstOrDefault(item => !item.Automatic && item.ConnectorId == resolvedConnectorId);
            if (choice is null)
            {
                SetError(Loc.T("Member.0235"));
                return;
            }
            if (!Equals(picker.Selected, choice))
                picker.Selected = choice;

            if (picker.SelectedConnectorView is not { } connectorView || picker.SelectedConnectorOption is not { } option)
            {
                SetError(Loc.T("Member.0235"));
                return;
            }

            var picked = pickDirectory(targetGateway, option, targetMemberName, targetRequestedPath);
            if (!IsRecoveryTargetValid() || !picker.IsScopeCurrent) return;
            if (string.IsNullOrWhiteSpace(picked))
            {
                SetError(Loc.T("Chat.0794"));
                return;
            }

            await picker.ApplyPickedDirectoryAsync(picked);
            if (!IsRecoveryTargetValid() || !picker.IsScopeCurrent) return;
            if (!string.IsNullOrWhiteSpace(picker.WorkspaceError))
            {
                SetError(picker.WorkspaceError);
                return;
            }

            if (picker.SelectedConnectorView?.ConnectorId != resolvedConnectorId) return;
            var applied = await picker.ApplyAsync();
            if (!IsRecoveryTargetValid() || !picker.IsScopeCurrent) return;
            if (!applied)
            {
                SetError(picker.Error);
                return;
            }

            SetBusy(false);
            group.OnWorkspaceRecoveryApplied(targetMembershipId, targetBranchId);
            await targetBranches.RefreshAsync();
            if (!ReferenceEquals(group.Branches, targetBranches) ||
                !ReferenceEquals(targetBranches.Gateway, targetGateway) ||
                targetGateway.Generation != targetGatewayGeneration)
            {
                return;
            }
            await targetBranches.RefreshSessionsAsync();
        }
        catch (OperationCanceledException) when (attemptCts.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (IsRecoveryTargetValid()) SetError(UiError.From(exception).Message);
        }
        finally
        {
            targetBranches.PropertyChanged -= OnBranchPropertyChanged;
            if (ReferenceEquals(activeRecoveryCts, attemptCts))
            {
                activeRecoveryCts = null;
                if (isBusy) SetBusy(false);
            }
            attemptCts.Dispose();
        }
    }

    internal void SetBusy(bool value, string? statusError = null)
    {
        IsBusy = value;
        if (statusError is not null || !value) Error = statusError;
    }

    internal void SetError(string? message)
    {
        IsBusy = false;
        Error = message;
    }

    private void ExecuteRetry()
    {
        if (branchMember is { CanRetry: true })
        {
            if (branchMember.RetryFreshCommand.CanExecute(null))
                branchMember.RetryFreshCommand.Execute(null);
            return;
        }
        Overview.MemberSessionAction.For(group, member).Restart();
    }
}
