using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Branches;

public enum BranchMemberPhase
{
    /// <summary>The session list was not read yet.</summary>
    Unknown,

    /// <summary>The friend's receiver cannot run several branches and works in another branch (BS-9).</summary>
    Unsupported,

    /// <summary>No open session in this branch: never started, or closed (idle, Hub restart, …). Sending starts / resumes it.</summary>
    Closed,
    Pending,
    Ready,
    Failed
}

/// <summary>What one friend's row is built from: the snapshot member plus that friend's session in the shown branch.</summary>
/// <param name="Session">The friend's session in the shown branch from the service list; null when there is none (or not read).</param>
/// <param name="SessionsKnown">The service list was read at least once, so a missing session really means "not started".</param>
/// <param name="UnsupportedHere">The receiver lacks branch_sessions and its base session is in another branch.</param>
public sealed record BranchMemberInput(MemberView Member, BranchSessionView? Session, bool SessionsKnown, bool UnsupportedHere, string PrimaryTitle, int IdleCloseMinutes)
{
    public MemberViewModel? Profile { get; init; }
    public Guid? TargetBranchId { get; init; }
}

public sealed record BranchMemberActivity(ActivityRowViewModel Row, bool HasStep, bool HasOperation,
    FriendActivityBubbleViewModel? Tools, ChatRuntimeViewModel? Runtime);

/// <summary>
/// One auto-participating friend's session in the branch a window shows (branch-sessions.md §11, receipts per CB-C1 §5.4),
/// from the service's session list and the receiver report only: pending is never shown as running, "resumed" only when
/// the receiver said so, an old receiver without branch fields is "未确认是否恢复", an offline friend is "重连后启动",
/// and a friend whose receiver cannot run several branches is "不支持" outside its own branch.
/// </summary>
public sealed class BranchMemberStatusViewModel : ObservableObject
{
    private readonly Func<BranchMemberStatusViewModel, bool, Task> retry;
    private BranchMemberInput input;
    private DateTimeOffset now;
    private bool isRetrying;
    private bool isEmptyBranch;
    private string? error;

    public BranchMemberStatusViewModel(BranchMemberInput input, DateTimeOffset now, Func<BranchMemberStatusViewModel, bool, Task> retry)
    {
        this.input = input;
        this.now = now;
        this.retry = retry;
        if (Profile is { } profile) PropertyChangedEventManager.AddHandler(profile, OnProfileChanged, string.Empty);
        RetryResumeCommand = new RelayCommand(() => { if (CanRetry) _ = this.retry(this, true); }, () => CanRetry);
        RetryFreshCommand = new RelayCommand(() => { if (CanRetry) _ = this.retry(this, false); }, () => CanRetry);
    }

    private MemberView Member => input.Member;
    private BranchSessionView? Session => input.Session;

    public Guid MembershipId => Member.MembershipId;
    public Guid? ConnectorId => Member.ParticipationConnectorId;
    public string Name => Member.Name;
    public MemberViewModel? Profile => input.Profile;
    public string Initial => Profile?.Initial ?? (string.IsNullOrWhiteSpace(Name) ? "?" : StringInfo.GetNextTextElement(Name));
    public bool IsClone => !MemberVisibility.IsOrdinary(Member);
    public string? HarnessName => Member.Quota?.Sources.FirstOrDefault(source => source.ConnectorId == ConnectorId)?.HarnessName
        ?? Profile?.HarnessName;

    public string? ModelText
    {
        get
        {
            if (CurrentReceiver?.Runtime?.Model is { } model && (model.DisplayName ?? model.Id) is { Length: > 0 } name)
                return ModelLabel.Of(model.Provider, name);
            // A shared profile belongs to the open chat. Never show that route's model on a different branch.
            if (Profile?.RouteModelSettings is not { } route || route.BranchId != (input.TargetBranchId ?? BranchId)
                || route.MembershipId != MembershipId || route.ConnectorId != ConnectorId) return null;
            if (route.Effective is { ModelId.Length: > 0 } configured)
                return ModelLabel.Of(configured.Provider, configured.ModelId);
            return route.Effective.Source == RouteModelSources.NativeDefault && route.Catalog?.NativeDefault is { ModelId.Length: > 0 } fallback
                ? ModelLabel.Of(fallback.Provider, fallback.ModelId) : null;
        }
    }

    private void OnProfileChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MemberViewModel.RouteModelSettings)) OnPropertyChanged(nameof(ModelText));
        if (args.PropertyName is nameof(MemberViewModel.HarnessName)) OnPropertyChanged(nameof(HarnessName));
    }

    /// <summary>The shown session's identity, used to fence a retry to this branch and request.</summary>
    public long Generation => Workspace?.Generation ?? 0;

    public Guid? BranchId => Session?.BranchId;

    public Guid? RequestId => Workspace?.RequestId;

    /// <summary>This row is the friend's base session (the member row).</summary>
    public bool IsBase => Session?.IsBase == true;

    public ICommand RetryResumeCommand { get; }
    public ICommand RetryFreshCommand { get; }

    public bool IsRetrying
    {
        get => isRetrying;
        set { if (SetProperty(ref isRetrying, value)) Raise(); }
    }

    public string? Error
    {
        get => error;
        set => SetProperty(ref error, value);
    }

    private ReceiverStatusView? Receiver => Member.Receiver;

    private ReceiverStatusView? CurrentReceiver => BranchReceiverProjection.Receiver(Member, Session, now);

    private BranchMemberActivity? activity;
    public BranchMemberActivity? Activity => activity;

    // An open session alone does not prove the receiver is executing a turn. The two reports
    // can arrive in either order when a viewer changes branches or an execution resumes.
    internal void SetActivity(ActivityRowViewModel? row, WorkPlanViewModel? plan = null)
    {
        BranchMemberActivity? next = null;
        if (row?.Member is { Receiver: { IsProgressConfirmed: true, ActiveTurn: { } shown } } profile &&
            Phase == BranchMemberPhase.Ready &&
            BranchReceiverProjection.Receiver(Member, Session, DateTimeOffset.UtcNow) is
                { Activity: ReceiverActivities.Responding, ActiveTurn: { NativeProgressAt: not null } turn } current &&
            !ReceiverTurnFacts.IsPauseCurrent(current) && !ReceiverTurnFacts.IsConfirmedEnded(current) &&
            shown.ExecutionId == turn.ExecutionId && shown.ActionId == turn.ActionId)
        {
            // The activity bar can retain the most recent finished operation between calls.
            // Here only a running item in this branch's current work snapshot is a current operation.
            if (plan?.BranchId != BranchId || plan?.MembershipId != MembershipId || plan.IsLastKnown) plan = null;
            var running = plan?.CurrentOperation;
            var tools = row.LiveActivity is { IsHistoricalSnapshot: false } live &&
                (live.ActionId == turn.ActionId || (live.ActionId is null && plan != null && live.Plan == plan)) ? live : null;
            next = new(row, row.HasStep && plan?.Current is { IsActive: true },
                running != null && row.ActivityTarget?.ItemId == running.Id && row.ActivityTarget.SessionKey == plan!.SessionKey,
                tools, profile.ChatRuntime is { IsHistorical: false } runtime ? runtime : null);
        }
        SetProperty(ref activity, next, nameof(Activity));
    }

    public string RowStatus => Phase == BranchMemberPhase.Closed && Session?.CloseReason is null
        ? Loc.T("Branch.0070") : StateText;
    public string? RowDetail => DescribeSession(includeIdleNotice: false);

    private string? ActivityText => CurrentReceiver is { } current
        ? ReceiverTurnFacts.IsPauseCurrent(current) ? Loc.T("Member.0063")
            : ReceiverTurnFacts.IsConfirmedEnded(current) ? Loc.T("Branch.0004")
            : current.Activity switch
            {
                ReceiverActivities.Responding when current.Error?.Code == ReceiverErrorCodes.AgentUpstreamUnavailable => Loc.T("Member.0077"),
                ReceiverActivities.Responding => current.ActiveTurn?.NativeProgressAt is not null ? Loc.T("Usage.0033") : Loc.T("Member.TurnProcessingUnconfirmed"),
                ReceiverActivities.WaitingUser => Loc.T("Member.0059"),
                ReceiverActivities.Queued => Loc.T("Branch.0006"),
                ReceiverActivities.Blocked when current.Error?.Code == BranchSessionView.ModelUnavailableErrorCode => Loc.T("Branch.0007"),
                ReceiverActivities.Blocked => Loc.T("Branch.0008"),
                // 2026-11-06: an idle session whose last native turn did not complete says so (the message outcome may
                // still read "replied" — runtime.turn.outcome is the native turn's own end state).
                ReceiverActivities.Idle => LastTurnText(current.Runtime?.Turn?.Outcome),
                _ => null
            }
        : Session?.ConnectorId is not null && IsOnline ? Loc.T("Branch.0009") : null;

    public bool IsOnline => Receiver is { Status: ReceiverStatuses.Live, ExpiresAt: { } expires } && expires > now;

    internal static string? LastTurnText(string? outcome) => outcome switch
    {
        ReceiverTurnOutcomes.Cancelled => Loc.T("Branch.0010"),
        ReceiverTurnOutcomes.Error => Loc.T("Branch.0011"),
        ReceiverTurnOutcomes.Blocked => Loc.T("Branch.0012"),
        _ => null
    };

    private ReceiverWorkspaceView? Workspace => Session?.Workspace;
    internal ReceiverWorkspaceView? WorkspaceView => Workspace;

    private ReceiverWorkspaceReport? Confirmed => Workspace is { Applied: { } applied } workspace
        && applied.Generation == workspace.Generation && applied.RequestId == workspace.RequestId ? applied : null;

    /// <summary>A requested generation exists, so the start summary counts this friend.</summary>
    public bool IsTracked => Session is { State: "open" } && Workspace is { SessionMode: not null } && !input.UnsupportedHere;

    public BranchMemberPhase Phase
    {
        get
        {
            if (!input.SessionsKnown) return BranchMemberPhase.Unknown;
            if (input.UnsupportedHere) return BranchMemberPhase.Unsupported;
            if (Session is not { State: "open" }) return BranchMemberPhase.Closed;
            return Workspace?.State switch
            {
                "pending" => BranchMemberPhase.Pending,
                "failed" => BranchMemberPhase.Failed,
                "ready" when Confirmed is { State: "ready" } => BranchMemberPhase.Ready,
                // Generation 0 (never requested) has nothing to confirm: it is not "starting".
                "ready" when Workspace?.SessionMode is null => BranchMemberPhase.Ready,
                "ready" => BranchMemberPhase.Pending,
                _ => BranchMemberPhase.Pending
            };
        }
    }

    private bool HasCapability(string key) =>
        Receiver?.Capabilities?.GetValueOrDefault(key)?.State == ReceiverCapabilityStates.Supported;

    /// <summary>The receiver declared conversation_branches; otherwise resume can never be confirmed.</summary>
    public bool SupportsBranches => HasCapability(ReceiverCapabilityKeys.ConversationBranches);

    /// <summary>Ready, but without a confirmed resume: not_resumed, or an old receiver that cannot say.</summary>
    public bool IsCaveat => !isEmptyBranch && Phase == BranchMemberPhase.Ready && Workspace?.SessionMode == BranchSessionModes.Resume
        && Confirmed?.NativeHistory != BranchNativeHistories.Resumed;

    public bool CanRetry => ShowsRetry && Confirmed is { State: "failed" } && IsOnline && !IsRetrying
        && (!IsBase || Member.ActiveRunCount == 0)
        && (CurrentReceiver ?? (IsBase ? Receiver : null)) is
        {
            ActiveTurn: null,
            Session: not ReceiverSessionStates.Starting,
            Activity: ReceiverActivities.Idle or ReceiverActivities.Blocked or ReceiverActivities.Queued,
            Queue: null or { InFlight: 0, WaitingUser: 0 },
            WaitingInteractionIds: not { Count: > 0 }
        };

    public bool ShowsRetry => Phase == BranchMemberPhase.Failed && HasCapability(ReceiverCapabilityKeys.WorkspaceSessions)
        && (IsBase || HasCapability(ReceiverCapabilityKeys.BranchSessions));

    /// <summary>
    /// Availability reason for the avatar context menu's "重试恢复" action in the shown branch.
    /// In Failed state it stays clickable whenever the receiver is online and not actively running a turn,
    /// so stale/missing branch activity snapshots never trap a failed friend behind a disabled menu item.
    /// </summary>
    public string? RetryResumeBlockedReason
    {
        get
        {
            if (!input.SessionsKnown) return Loc.T("Work.0018");
            if (input.UnsupportedHere) return Loc.F("Branch.0013", input.PrimaryTitle);
            if (Session is null) return Loc.T("Branch.0014");
            if (!IsOnline) return Loc.T("Branch.0015");
            if (!HasCapability(ReceiverCapabilityKeys.WorkspaceSessions) || !IsBase && !HasCapability(ReceiverCapabilityKeys.BranchSessions))
                return Loc.T("Branch.0016");
            if (Session.ConnectorId is { } connector && connector != Member.ParticipationConnectorId)
                return Loc.T("Branch.0017");
            if (IsRetrying) return Loc.T("Branch.0018");
            if (Phase == BranchMemberPhase.Pending) return Loc.T("Work.0021");
            if (Phase == BranchMemberPhase.Closed) return null;
            if (Phase == BranchMemberPhase.Failed)
            {
                if (IsBase && Member.ActiveRunCount > 0)
                    return Loc.T("Branch.0019");
                if (CurrentReceiver is { } failedReceiver && (failedReceiver.ActiveTurn is not null
                    || failedReceiver.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser
                    || failedReceiver.Queue is { InFlight: > 0 } or { WaitingUser: > 0 }
                    || failedReceiver.WaitingInteractionIds is { Count: > 0 }))
                    return Loc.T("Branch.0020");
                return null;
            }
            return CurrentReceiver is
            {
                ActiveTurn: null,
                Session: not ReceiverSessionStates.Starting,
                Activity: ReceiverActivities.Idle or ReceiverActivities.Blocked,
                Queue: { InFlight: 0, Queued: 0, WaitingUser: 0 },
                WaitingInteractionIds: not { Count: > 0 }
            }
                ? null
                : CurrentReceiver is null
                    ? Loc.T("Branch.0021")
                    : Loc.T("Branch.0022");
        }
    }

    /// <summary>
    /// 头像菜单 “重开原生会话（仅此好友·当前分支）” on an extra branch (branch-sessions.md §5.1): why a fresh request for this
    /// branch's own session cannot be sent now, or null when it can. A session closed by idle / Hub restart can be reopened;
    /// one that was never opened cannot (sending opens it, BS-4). Base rows are judged by the workspace panel instead.
    /// </summary>
    public string? RestartBlockedReason
    {
        get
        {
            if (!input.SessionsKnown) return Loc.T("Work.0018");
            if (input.UnsupportedHere) return Loc.F("Branch.0013", input.PrimaryTitle);
            if (Session is null) return Loc.T("Branch.0014");
            if (!IsOnline) return Loc.T("Work.0031");
            if (!HasCapability(ReceiverCapabilityKeys.WorkspaceSessions) || !IsBase && !HasCapability(ReceiverCapabilityKeys.BranchSessions))
                return Loc.T("Branch.0023");
            if (Session.ConnectorId is { } connector && connector != Member.ParticipationConnectorId)
                return Loc.T("Branch.0017");
            if (IsRetrying) return Loc.T("Branch.0018");
            if (Phase == BranchMemberPhase.Pending) return Loc.T("Work.0021");
            if (Phase == BranchMemberPhase.Closed) return null;
            if (Phase == BranchMemberPhase.Failed) return CanRetry ? null : Loc.T("Work.0034");
            return CurrentReceiver is
            {
                ActiveTurn: null,
                Session: not ReceiverSessionStates.Starting,
                Activity: ReceiverActivities.Idle or ReceiverActivities.Blocked,
                Queue: { InFlight: 0, Queued: 0, WaitingUser: 0 },
                WaitingInteractionIds: not { Count: > 0 }
            }
                ? null
                : CurrentReceiver is null
                    ? Loc.T("Branch.0021")
                    : Loc.T("Branch.0024");
        }
    }

    public string StateText => Phase switch
    {
        BranchMemberPhase.Unknown => Loc.T("Work.0019"),
        BranchMemberPhase.Unsupported => Loc.T("Branch.0025"),
        BranchMemberPhase.Closed => ClosedText(Session?.CloseReason),
        BranchMemberPhase.Pending => IsOnline ? Loc.T("Branch.0026") : Loc.T("Branch.0027"),
        BranchMemberPhase.Failed => Loc.T("Branch.0028") + FailureText(Confirmed?.ErrorCode),
        BranchMemberPhase.Ready => (ActivityText ?? ReadyText()) + BackgroundSuffix(),
        _ => string.Empty
    };

    private bool IsWaitingActivity => CurrentReceiver is { } current
        && !ReceiverTurnFacts.IsPauseCurrent(current)
        && !ReceiverTurnFacts.IsConfirmedEnded(current)
        && current.Activity == ReceiverActivities.WaitingUser;

    private bool IsUnknownActivity => CurrentReceiver is null && Session?.ConnectorId is not null && IsOnline;

    /// <summary>The reason line: why it did not resume, what a retry does, where an unsupported friend works.</summary>
    public string? DetailText => DescribeSession(includeIdleNotice: true);

    private string? DescribeSession(bool includeIdleNotice)
    {
        switch (Phase)
        {
            case BranchMemberPhase.Unsupported:
                return Loc.F("Branch.0029", input.PrimaryTitle);
            case BranchMemberPhase.Failed:
                return IsOnline
                    ? Loc.T("Branch.0030")
                    : Loc.T("Branch.0031");
            case BranchMemberPhase.Ready:
                if (CurrentReceiver?.Error is { } receiverError)
                    return ReceiverStatusViewModel.ErrorText(receiverError.Code);
                if (IsWaitingActivity)
                    return CurrentReceiver?.WaitingInteractionIds?.Count switch
                    {
                        1 => Loc.T("Branch.0032"),
                        int count when count > 1 => Loc.F("Branch.0033", count),
                        _ => Loc.T("Branch.0034")
                    };
                if (IsUnknownActivity) return Loc.T("Branch.0035");
                if (!isEmptyBranch && Confirmed is { NativeHistory: BranchNativeHistories.NotResumed } report)
                    return Loc.T("Branch.0036") + ResumeReason(report.ResumeErrorCode) + (report.TranscriptSeeded == true ? Loc.T("Branch.0037") : string.Empty);
                if (IsCaveat && Confirmed?.NativeHistory is null)
                    return SupportsBranches ? Loc.T("Branch.0038") : Loc.T("Branch.0039");
                if (!IsOnline) return Loc.T("Branch.0040");
                if (includeIdleNotice && Session is { Foreground: false }) return Loc.F("Branch.0041", input.IdleCloseMinutes);
                return null;
            default:
                return null;
        }
    }

    /// <summary>ok / pending / warn / fail / off; the text always says the same, so state never depends on color alone.</summary>
    public string Tone => Phase switch
    {
        BranchMemberPhase.Failed => "fail",
        BranchMemberPhase.Pending => "pending",
        BranchMemberPhase.Unsupported => "warn",
        BranchMemberPhase.Closed or BranchMemberPhase.Unknown => "off",
        BranchMemberPhase.Ready when CurrentReceiver?.Activity == ReceiverActivities.Blocked => "fail",
        BranchMemberPhase.Ready when IsCaveat => "warn",
        _ => "ok"
    };

    public string AccessibleName => $"{Name}：{StateText}" + (DetailText is { } detail ? $"。{detail}" : string.Empty);

    private string BackgroundSuffix()
    {
        if (Session is not { Foreground: false, IdleDeadlineAt: { } deadline }) return string.Empty;
        var minutes = Math.Max(0, (int)Math.Ceiling((deadline - now).TotalMinutes));
        return minutes == 0 ? Loc.T("Branch.0042") : Loc.F("Branch.0043", minutes);
    }

    private static string ClosedText(string? reason) => reason switch
    {
        null => Loc.T("Branch.0044"),
        "idle" => Loc.T("Branch.0045"),
        "hub_restart" => Loc.T("Branch.0046"),
        "capability_lost" => Loc.T("Branch.0047"),
        "connector_changed" => Loc.T("Branch.0048"),
        _ => Loc.T("Branch.0049")
    };

    private string ReadyText() => isEmptyBranch
        ? Confirmed?.NativeHistory is BranchNativeHistories.New or BranchNativeHistories.NotResumed ? Loc.T("Branch.0050") : Loc.T("Background.0027")
        : (Workspace?.SessionMode, Confirmed?.NativeHistory) switch
    {
        (_, BranchNativeHistories.Resumed) => Loc.T("Branch.0051"),
        (_, BranchNativeHistories.NotResumed) => Loc.T("Branch.0052"),
        (BranchSessionModes.Fresh, BranchNativeHistories.New) => Loc.T("Branch.0050"),
        (BranchSessionModes.Fresh, null) => Loc.T("Branch.0053"),
        (BranchSessionModes.Resume, null) => Loc.T("Branch.0054"),
        (null, _) => Loc.T("Background.0027"),
        _ => Loc.T("Background.0027")
    };

    private static string ResumeReason(string? code) => code switch
    {
        BranchResumeErrorCodes.NoNativeSession => Loc.T("Branch.0055"),
        BranchResumeErrorCodes.NotFound => Loc.T("Branch.0056"),
        BranchResumeErrorCodes.Unsupported => Loc.T("Branch.0057"),
        BranchResumeErrorCodes.WorkspaceChanged => Loc.T("Branch.0058"),
        BranchResumeErrorCodes.NativeRejected => Loc.T("Branch.0059"),
        _ => Loc.T("Branch.0060")
    };

    private static string FailureText(string? code) => code switch
    {
        "directory_unavailable" => Loc.T("Branch.0061"),
        "invalid_path" => Loc.T("Branch.0062"),
        "state_conflict" => Loc.T("Branch.0063"),
        "native_start_failed" => Loc.T("Branch.0064"),
        "busy" => Loc.T("Branch.0065"),
        "unsupported" => Loc.T("Work.0041"),
        _ => Loc.T("Branch.0066")
    };

    internal void SetEmptyBranch(bool value)
    {
        if (isEmptyBranch == value) return;
        isEmptyBranch = value;
        Raise();
    }

    internal void Update(BranchMemberInput value, DateTimeOffset at)
    {
        // A retry's answer may be newer than a list read that raced it: keep the newer generation of the same session.
        if (input.Session is { } current && value.Session is { } incoming && current.IsBase == incoming.IsBase
            && current.BranchId == incoming.BranchId && incoming.Workspace.Generation < current.Workspace.Generation)
            value = value with { Session = incoming with { Workspace = current.Workspace } };
        if (Profile != value.Profile)
        {
            if (Profile is { } previous) PropertyChangedEventManager.RemoveHandler(previous, OnProfileChanged, string.Empty);
            if (value.Profile is { } next) PropertyChangedEventManager.AddHandler(next, OnProfileChanged, string.Empty);
        }
        input = value;
        now = at;
        Raise();
    }

    /// <summary>A retry was accepted: only this session's new generation is pending until the receiver answers.</summary>
    internal void ApplyWorkspace(ReceiverWorkspaceView workspace, DateTimeOffset at)
    {
        if (Session is not { } session || workspace.BranchId != session.BranchId || workspace.Generation < session.Workspace.Generation) return;
        Update(input with { Session = session with { Workspace = workspace, State = "open", CloseReason = null } }, at);
    }

    private void Raise()
    {
        OnPropertyChanged(nameof(RowDetail));
        OnPropertyChanged(nameof(RowStatus));
        OnPropertyChanged(nameof(Initial));
        OnPropertyChanged(nameof(ModelText));
        OnPropertyChanged(nameof(HarnessName));
        OnPropertyChanged(nameof(IsClone));
        foreach (var name in new[] { nameof(Name), nameof(Profile), nameof(Generation), nameof(BranchId), nameof(RequestId), nameof(IsOnline), nameof(Phase), nameof(StateText), nameof(DetailText),
            nameof(Tone), nameof(CanRetry), nameof(ShowsRetry), nameof(AccessibleName), nameof(IsCaveat), nameof(IsBase), nameof(IsTracked),
            nameof(RestartBlockedReason) })
            OnPropertyChanged(name);
        CommandManager.InvalidateRequerySuggested();
    }
}
