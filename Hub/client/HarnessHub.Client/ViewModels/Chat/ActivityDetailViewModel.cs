using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// One friend's live details, opened from a row of the activity bar (2026-11-07 user: “点击弹个窗口显示详情好了，内容就复用之前的活动历史
/// 任务清单啥的，允许弹出多个不同的”): the shared compact member status on top, and below it the same 全景 work panel
/// (task list, execution history, task history, changed files) scoped to this friend through <see cref="Work"/>, a mirror of the
/// conversation's work fed from the same reads. The running operation itself is read from the step's activity history below
/// (2026-12-10 C14 removed the duplicated top strip). It keeps the work snapshots coming while open and says so when the friend stops.
/// The title follows the same state as the header (2026-11-07 user: “修复好友显示已停止思考，但是窗口显示正在执行”), and the header's
/// button stops this friend's current execution (2026-11-07 user: “查看思考状态没啥用，直接替换为停止执行按钮”).
/// </summary>
public sealed class ActivityDetailViewModel : ObservableObject, IDisposable
{
    private readonly GroupViewModel group;
    private WorkBuild? mirrored;
    private readonly Action<WorkChange> onWork;
    private bool disposed;
    private ReceiverTurnControlsViewModel? controls;

    public ActivityDetailViewModel(GroupViewModel group, MemberViewModel member)
    {
        this.group = group;
        Member = member;
        AgentId = member.AgentId!.Value;
        onWork = _ => Refresh();
        TurnCommand = new RelayCommand(() => { if (Member.MembershipId is { } id && controls is { } turn) _ = turn.ToggleMemberAsync(id); }, () => CanToggle);
        Member.PropertyChanged += OnMemberChanged;
        group.Thinking.EntriesChanged += Refresh;
        group.Work.Changed += onWork;
        group.PropertyChanged += OnGroupChanged;
        group.WorkspaceFailuresChanged += Refresh;
        Watch(group.TurnControls);
        Work.SetScope(AgentId);
        group.Work.SetWatched(this, true);
        Refresh();
    }

    /// <summary>This friend's slice of the conversation's work, for a <c>SessionWorkView</c> in the details window.</summary>
    public ConversationWorkViewModel Work { get; } = new();

    public Guid AgentId { get; }
    public MemberViewModel Member { get; }
    public WorkspaceFailureRow? WorkspaceFailure { get; private set; }
    public bool HasWorkspaceFailure => WorkspaceFailure is not null;
    public string? WorkspaceFailureTitle => WorkspaceFailure?.ShortStatusText;
    public string? WorkspaceFailureDetail => WorkspaceFailure?.Detail;
    public string WorkspaceRecoveryLabel => WorkspaceFailure?.PrimaryActionLabel ?? Loc.T("Chat.0799");
    public string Name { get; private set; } = string.Empty;
    /// <summary>The window title says what the header says: 正在执行 only while the friend is shown as thinking.</summary>
    public string Title => string.IsNullOrEmpty(TitleState) ? Name : $"{Name} · {TitleState}";
    public string TitleState { get; private set; } = string.Empty;

    public bool IsThinking { get; private set; }
    public bool IsRetrying { get; private set; }
    /// <summary>thinking / retrying / stopped: the status dot on the avatar, same as the pill.</summary>
    public string Status => IsRetrying ? "retrying" : IsThinking ? "thinking" : "stopped";
    public string StateText { get; private set; } = string.Empty;
    public string ElapsedText { get; private set; } = string.Empty;
    public bool HasElapsed => ElapsedText.Length > 0;

    public string? StepBadge { get; private set; }
    public string? StepText { get; private set; }
    public bool HasStep => StepBadge is not null;
    public string? PlanText { get; private set; }

    /// <summary>
    /// The same stop / continue toggle as the pill (2026-11-07 user: “改成在药丸上加一个停止/继续这个切换按钮”): stops the running
    /// execution (a pause the receiver confirms), or continues the confirmed pause.
    /// </summary>
    public ICommand TurnCommand { get; }
    public MemberTurnAction Turn { get; private set; }
    public bool CanToggle { get; private set; }
    public bool IsResume => Turn is MemberTurnAction.Resume or MemberTurnAction.Resuming;
    public string TurnIcon => IsResume ? "Play" : "Stop";
    public string TurnText => Turn switch
    {
        MemberTurnAction.Stopping => Loc.T("Chat.0085"),
        MemberTurnAction.Resume => Loc.T("Chat.0086"),
        MemberTurnAction.Resuming => Loc.T("Chat.0087"),
        _ => Loc.T("Chat.0088")
    };
    public string TurnTip { get; private set; } = string.Empty;
    /// <summary>The last stop / continue of this friend failed (from the conversation's turn controls).</summary>
    public string? TurnError { get; private set; }
    public bool HasTurnError => TurnError is not null;

    private void Refresh()
    {
        if (disposed) return;
        var prevName = Name;
        var prevIsThinking = IsThinking;
        var prevIsRetrying = IsRetrying;
        var prevStateText = StateText;
        var prevElapsedText = ElapsedText;
        var prevStepBadge = StepBadge;
        var prevStepText = StepText;
        var prevPlanText = PlanText;
        var prevWorkspaceFailure = WorkspaceFailure;
        var prevTurn = Turn;
        var prevCanToggle = CanToggle;
        var prevTurnTip = TurnTip;
        var prevTurnError = TurnError;

        var now = group.Clock.GetUtcNow();
        var entry = group.Thinking.Entries.FirstOrDefault(item => item.AgentId == AgentId);
        Name = Member.Name;
        IsThinking = entry is not null;
        IsRetrying = entry?.Retrying == true;
        StateText = Member.CompactStatusLine;
        TitleState = StateText;
        ElapsedText = entry?.Since is { } since ? WorkText.Duration(now - since) : string.Empty;
        RefreshStop();

        var plan = group.Work.FindPlan(AgentId);
        var step = plan?.Current is { IsActive: true } current ? current : null;
        StepBadge = step is null ? null : $"Step {step.Index} of {step.Total}";
        StepText = step?.Text;
        PlanText = plan is { HasPlan: true } ? Loc.F("Chat.0091", plan.ProgressText, plan.StateText) : null;
        // No step in progress: the newest timeline (a finished last step keeps receiving activity).
        var source = step ?? plan?.LatestTimeline;
        foreach (var item in source?.Items ?? []) item.Tick(now);
        WorkspaceFailure = group.WorkspaceFailures.FirstOrDefault(item =>
            item.Member.AgentId == AgentId
            || (Member.MembershipId is { } mid && mid != Guid.Empty && item.MembershipId == mid));

        var nonElapsedChanged = prevIsThinking != IsThinking
            || prevIsRetrying != IsRetrying
            || prevStateText != StateText
            || prevStepBadge != StepBadge
            || prevStepText != StepText
            || prevPlanText != PlanText
            || !ReferenceEquals(prevWorkspaceFailure, WorkspaceFailure)
            || prevTurn != Turn
            || prevCanToggle != CanToggle
            || prevTurnError != TurnError;
        if (nonElapsedChanged)
        {
            OnPropertyChanged(string.Empty);
        }
        else
        {
            if (prevName != Name)
            {
                OnPropertyChanged(nameof(Name));
                OnPropertyChanged(nameof(Title));
            }
            if (prevTurnTip != TurnTip)
            {
                OnPropertyChanged(nameof(TurnTip));
            }
            if (prevElapsedText != ElapsedText)
            {
                OnPropertyChanged(nameof(ElapsedText));
                if ((prevElapsedText.Length > 0) != HasElapsed)
                    OnPropertyChanged(nameof(HasElapsed));
            }
        }

        Mirror(now);
    }

    private void OnMemberChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MemberViewModel.CompactStatusLine)
            or nameof(MemberViewModel.Name)
            or nameof(MemberViewModel.MembershipId)
            or null or "")
        {
            Refresh();
        }
    }

    private void OnGroupChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(GroupViewModel.TurnControls) or null or "") Watch(group.TurnControls);
    }

    private void Watch(ReceiverTurnControlsViewModel? next)
    {
        if (ReferenceEquals(controls, next)) return;
        if (controls is not null) controls.PropertyChanged -= OnControlsChanged;
        controls = next;
        if (controls is not null) controls.PropertyChanged += OnControlsChanged;
        if (!disposed) { RefreshStop(); OnPropertyChanged(string.Empty); }
    }

    private void OnControlsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (disposed || args.PropertyName is not (nameof(ReceiverTurnControlsViewModel.CanStop) or nameof(ReceiverTurnControlsViewModel.Error)
            or nameof(ReceiverTurnControlsViewModel.IsBusy) or nameof(ReceiverTurnControlsViewModel.StatusText) or null or "")) return;
        RefreshStop();
        OnPropertyChanged(string.Empty);
    }

    private void RefreshStop()
    {
        var prevTurn = Turn;
        var prevCanToggle = CanToggle;
        var membership = Member.MembershipId;
        var target = membership is { } id ? controls?.TargetFor(id) : null;
        (Turn, CanToggle) = membership is { } member && controls is { } turn ? turn.TurnFor(member) : (MemberTurnAction.None, false);
        TurnTip = Turn switch
        {
            MemberTurnAction.Stop when CanToggle => Loc.F("Chat.0094", Name),
            MemberTurnAction.Stop => controls?.IsBusy == true ? Loc.T("Settings.0005") : Loc.T("Chat.0095"),
            MemberTurnAction.Stopping => Loc.T("Chat.0076"),
            MemberTurnAction.Resume => CanToggle ? Loc.F("Chat.0077", Name) : Loc.T("Chat.0078"),
            MemberTurnAction.Resuming => Loc.T("Chat.0071"),
            _ => IsThinking ? Loc.F("Chat.0096", Name) : Loc.F("Chat.0097", Name)
        };
        TurnError = controls?.ErrorFor(membership);
        if (prevTurn != Turn || prevCanToggle != CanToggle)
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Same read, this friend only; an unchanged read is not re-projected (cards, rows and scroll stay).</summary>
    private void Mirror(DateTimeOffset now)
    {
        var build = group.Work.Build;
        if (ReferenceEquals(build, mirrored)) return;
        if (build.IsEmpty) Work.Clear();
        else Work.ApplyBuilt(build, WorkProjection.Create(build, AgentId, mirrored, now, Work.Plans), AgentId);
        mirrored = build;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Member.PropertyChanged -= OnMemberChanged;
        group.Thinking.EntriesChanged -= Refresh;
        group.Work.Changed -= onWork;
        group.PropertyChanged -= OnGroupChanged;
        group.WorkspaceFailuresChanged -= Refresh;
        if (controls is not null) controls.PropertyChanged -= OnControlsChanged;
        group.Work.SetWatched(this, false);
    }
}
