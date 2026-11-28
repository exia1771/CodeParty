using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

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
public sealed record BranchMemberInput(MemberView Member, BranchSessionView? Session, bool SessionsKnown, bool UnsupportedHere, string PrimaryTitle, int IdleCloseMinutes);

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
        RetryResumeCommand = new RelayCommand(() => { if (CanRetry) _ = this.retry(this, true); }, () => CanRetry);
        RetryFreshCommand = new RelayCommand(() => { if (CanRetry) _ = this.retry(this, false); }, () => CanRetry);
    }

    private MemberView Member => input.Member;
    private BranchSessionView? Session => input.Session;

    public Guid MembershipId => Member.MembershipId;
    public Guid? ConnectorId => Member.ParticipationConnectorId;
    public string Name => Member.Name;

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

    private string? ActivityText => CurrentReceiver is { } current
        ? ReceiverTurnFacts.IsPauseCurrent(current) ? "已暂停"
            : ReceiverTurnFacts.IsConfirmedEnded(current) ? "本轮已结束"
            : current.Activity switch
            {
                ReceiverActivities.Responding => "正在思考",
                ReceiverActivities.WaitingUser => "等你决定",
                ReceiverActivities.Queued => "排队中",
                ReceiverActivities.Blocked when current.Error?.Code == BranchSessionView.ModelUnavailableErrorCode => "模型不可用 · 请重新选择",
                ReceiverActivities.Blocked => "接入受阻",
                // 2026-11-06: an idle session whose last native turn did not complete says so (the message outcome may
                // still read "replied" — runtime.turn.outcome is the native turn's own end state).
                ReceiverActivities.Idle => LastTurnText(current.Runtime?.Turn?.Outcome),
                _ => null
            }
        : Session?.ConnectorId is not null && IsOnline ? "运行状态未知" : null;

    public bool IsOnline => Receiver is { Status: ReceiverStatuses.Live, ExpiresAt: { } expires } && expires > now;

    internal static string? LastTurnText(string? outcome) => outcome switch
    {
        ReceiverTurnOutcomes.Cancelled => "空闲 · 上一轮被中断",
        ReceiverTurnOutcomes.Error => "空闲 · 上一轮出错",
        ReceiverTurnOutcomes.Blocked => "空闲 · 上一轮受阻",
        _ => null
    };

    private ReceiverWorkspaceView? Workspace => Session?.Workspace;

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
            if (!input.SessionsKnown) return "正在读取当前分支的会话状态，请稍候。";
            if (input.UnsupportedHere) return $"这个好友的接入端不支持同时开启多个会话，只在主分支「{input.PrimaryTitle}」里回复。";
            if (Session is null) return "这个好友在当前分支还没有开过会话；在这个分支发一条消息就会开启。";
            if (!IsOnline) return "接入端离线，连接后才能重试恢复。";
            if (!HasCapability(ReceiverCapabilityKeys.WorkspaceSessions) || !IsBase && !HasCapability(ReceiverCapabilityKeys.BranchSessions))
                return "这个接入端尚不支持在当前分支重试恢复。";
            if (Session.ConnectorId is { } connector && connector != Member.ParticipationConnectorId)
                return "接入端已更换；在这个分支发一条消息就会重新启动会话。";
            if (IsRetrying) return "正在提交上一项会话请求，请稍候。";
            if (Phase == BranchMemberPhase.Pending) return "上一次会话请求还在等待接入端确认。";
            if (Phase == BranchMemberPhase.Closed) return null;
            if (Phase == BranchMemberPhase.Failed)
            {
                if (IsBase && Member.ActiveRunCount > 0)
                    return "好友正在执行工作，结束后再重试恢复。";
                if (CurrentReceiver is { } failedReceiver && (failedReceiver.ActiveTurn is not null
                    || failedReceiver.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser
                    || failedReceiver.Queue is { InFlight: > 0 } or { WaitingUser: > 0 }
                    || failedReceiver.WaitingInteractionIds is { Count: > 0 }))
                    return "好友正在处理消息或等待批准，结束后再重试恢复。";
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
                    ? "还没有收到这个分支的运行状态，稍后再试。"
                    : "好友正在这个分支处理消息或等待批准，结束后再重试恢复。";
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
            if (!input.SessionsKnown) return "正在读取当前分支的会话状态，请稍候。";
            if (input.UnsupportedHere) return $"这个好友的接入端不支持同时开启多个会话，只在主分支「{input.PrimaryTitle}」里回复。";
            if (Session is null) return "这个好友在当前分支还没有开过会话；在这个分支发一条消息就会开启。";
            if (!IsOnline) return "接入端离线，连接后才能重开会话。";
            if (!HasCapability(ReceiverCapabilityKeys.WorkspaceSessions) || !IsBase && !HasCapability(ReceiverCapabilityKeys.BranchSessions))
                return "这个接入端尚不支持在当前分支重开会话。";
            if (Session.ConnectorId is { } connector && connector != Member.ParticipationConnectorId)
                return "接入端已更换；在这个分支发一条消息就会重新启动会话。";
            if (IsRetrying) return "正在提交上一项会话请求，请稍候。";
            if (Phase == BranchMemberPhase.Pending) return "上一次会话请求还在等待接入端确认。";
            if (Phase == BranchMemberPhase.Closed) return null;
            if (Phase == BranchMemberPhase.Failed) return CanRetry ? null : "好友正在处理消息或等待批准，结束后再重开。";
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
                    ? "还没有收到这个分支的运行状态，稍后再试。"
                    : "好友正在这个分支处理消息或等待批准，结束后再重开。";
        }
    }

    public string StateText => Phase switch
    {
        BranchMemberPhase.Unknown => "正在读取会话状态",
        BranchMemberPhase.Unsupported => "接收端不支持同时开启多个会话",
        BranchMemberPhase.Closed => ClosedText(Session?.CloseReason),
        BranchMemberPhase.Pending => IsOnline ? "启动中 · 等待接入端确认" : "离线 · 接入端重连后启动",
        BranchMemberPhase.Failed => "没能启动：" + FailureText(Confirmed?.ErrorCode),
        BranchMemberPhase.Ready => (ActivityText ?? ReadyText()) + BackgroundSuffix(),
        _ => string.Empty
    };

    /// <summary>The reason line: why it did not resume, what a retry does, where an unsupported friend works.</summary>
    public string? DetailText
    {
        get
        {
            switch (Phase)
            {
                case BranchMemberPhase.Unsupported:
                    return $"ta 只在主分支「{input.PrimaryTitle}」里回复，在这里发的消息 ta 收不到。";
                case BranchMemberPhase.Failed:
                    return IsOnline
                        ? "可在好友头像右键菜单点击“重试恢复”恢复此分支的原会话；其他好友和分支不受影响。失败期间的消息保留在历史，需要处理时请重新发送。"
                        : "接入端离线，重连后可在好友头像右键菜单重试恢复。";
                case BranchMemberPhase.Ready:
                    if (CurrentReceiver?.Error is { } receiverError)
                        return ReceiverStatusViewModel.ErrorText(receiverError.Code);
                    if (ActivityText == "等你决定")
                        return CurrentReceiver?.WaitingInteractionIds?.Count switch
                        {
                            1 => "有一张卡片等你处理，处理后会自动继续。",
                            int count when count > 1 => $"有 {count} 张卡片等你处理，处理后会自动继续。",
                            _ => "接入端正在等你决定。"
                        };
                    if (ActivityText == "运行状态未知") return "会话已就绪，但尚未收到这个分支的有效运行状态。";
                    if (!isEmptyBranch && Confirmed is { NativeHistory: BranchNativeHistories.NotResumed } report)
                        return "原因：" + ResumeReason(report.ResumeErrorCode) + (report.TranscriptSeeded == true ? "；已把这个分支的聊天记录作为背景交给新会话" : string.Empty);
                    if (IsCaveat && Confirmed?.NativeHistory is null)
                        return SupportsBranches ? "接收端没有说明是否恢复" : "接收端未支持分支，无法确认是否恢复了原会话";
                    if (!IsOnline) return "接入端当前离线";
                    if (Session is { Foreground: false }) return $"没有窗口显示这个会话，空闲 {input.IdleCloseMinutes} 分钟后断开，之后发消息会恢复。";
                    return null;
                default:
                    return null;
            }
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
        return minutes == 0 ? " · 后台即将断开" : $" · 后台剩余 {minutes} 分钟";
    }

    private static string ClosedText(string? reason) => reason switch
    {
        null => "未开启 · 发消息即启动",
        "idle" => "已空闲断开 · 发消息即恢复",
        "hub_restart" => "Hub 重启后已断开 · 发消息即恢复",
        "capability_lost" => "接收端不再支持多个会话，已断开",
        "connector_changed" => "接入端已更换 · 发消息即重新启动",
        _ => "已断开 · 发消息即恢复"
    };

    private string ReadyText() => isEmptyBranch
        ? Confirmed?.NativeHistory is BranchNativeHistories.New or BranchNativeHistories.NotResumed ? "已新开会话" : "运行中"
        : (Workspace?.SessionMode, Confirmed?.NativeHistory) switch
    {
        (_, BranchNativeHistories.Resumed) => "已恢复这个分支的原会话",
        (_, BranchNativeHistories.NotResumed) => "未能恢复原会话，已新开会话",
        (BranchSessionModes.Fresh, BranchNativeHistories.New) => "已新开会话",
        (BranchSessionModes.Fresh, null) => "已新开会话（接收端未回报分支）",
        (BranchSessionModes.Resume, null) => "运行中 · 未确认是否恢复",
        (null, _) => "运行中",
        _ => "运行中"
    };

    private static string ResumeReason(string? code) => code switch
    {
        BranchResumeErrorCodes.NoNativeSession => "接收端没有保存这个分支的原生会话",
        BranchResumeErrorCodes.NotFound => "原生会话已不存在",
        BranchResumeErrorCodes.Unsupported => "原生端不支持恢复会话",
        BranchResumeErrorCodes.WorkspaceChanged => "工作区已更换",
        BranchResumeErrorCodes.NativeRejected => "原生端拒绝或无法确认恢复",
        _ => "接收端未说明"
    };

    private static string FailureText(string? code) => code switch
    {
        "directory_unavailable" => "目录不存在或无法访问",
        "invalid_path" => "接入端无法使用这个目录",
        "state_conflict" => "工作区状态冲突",
        "native_start_failed" => "原生会话启动失败",
        "busy" => "接入端正忙",
        "unsupported" => "接入端不支持这次会话操作",
        _ => "接入端没有完成启动"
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
        foreach (var name in new[] { nameof(Name), nameof(Generation), nameof(BranchId), nameof(RequestId), nameof(IsOnline), nameof(Phase), nameof(StateText), nameof(DetailText),
            nameof(Tone), nameof(CanRetry), nameof(ShowsRetry), nameof(AccessibleName), nameof(IsCaveat), nameof(IsBase), nameof(IsTracked),
            nameof(RestartBlockedReason) })
            OnPropertyChanged(name);
        CommandManager.InvalidateRequerySuggested();
    }
}
