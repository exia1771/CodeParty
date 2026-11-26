using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// One friend's live details, opened from a row of the activity bar (2026-11-07 user: “点击弹个窗口显示详情好了，内容就复用之前的活动历史
/// 任务清单啥的，允许弹出多个不同的”): state and time and the full running operation on top, and below it the same 全景 work panel
/// (task list, execution history, task history, changed files) scoped to this friend through <see cref="Work"/>, a mirror of the
/// conversation's work fed from the same reads. It keeps the work snapshots coming while open and says so when the friend stops.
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
        group.Thinking.EntriesChanged += Refresh;
        group.Work.Changed += onWork;
        group.PropertyChanged += OnGroupChanged;
        Watch(group.TurnControls);
        Work.SetScope(AgentId);
        group.Work.SetWatched(this, true);
        Refresh();
    }

    /// <summary>This friend's slice of the conversation's work, for a <c>SessionWorkView</c> in the details window.</summary>
    public ConversationWorkViewModel Work { get; } = new();

    public Guid AgentId { get; }
    public MemberViewModel Member { get; }
    public string Name => Member.Name;
    /// <summary>The window title says what the header says: 正在执行 only while the friend is shown as thinking.</summary>
    public string Title => $"{Name} · {TitleState}";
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

    public string ActivityIcon { get; private set; } = "Activity";
    public string? ActivityLabel { get; private set; }
    public string? ActivityText { get; private set; }
    public bool HasActivity => ActivityText is not null;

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
        MemberTurnAction.Stopping => "停止请求中…",
        MemberTurnAction.Resume => "继续执行",
        MemberTurnAction.Resuming => "继续已发送…",
        _ => "停止执行"
    };
    public string TurnTip { get; private set; } = string.Empty;
    /// <summary>The last stop / continue of this friend failed (from the conversation's turn controls).</summary>
    public string? TurnError { get; private set; }
    public bool HasTurnError => TurnError is not null;

    private void Refresh()
    {
        if (disposed) return;
        var now = DateTimeOffset.UtcNow;
        var entry = group.Thinking.Entries.FirstOrDefault(item => item.AgentId == AgentId);
        IsThinking = entry is not null;
        IsRetrying = entry?.Retrying == true;
        var paused = entry is null && Member.Receiver.IsPaused;
        StateText = entry is null ? paused ? "已暂停" : "已停止" : entry.Retrying ? "连不上服务，重试中" : "思考中";
        TitleState = entry is null ? paused ? "已暂停" : "已停止" : entry.Retrying ? "重试中" : "正在执行";
        if (entry?.Since is { } since) ElapsedText = WorkText.Duration(now - since);
        RefreshStop();

        var plan = group.Work.FindPlan(AgentId);
        var step = plan?.Current is { IsActive: true } current ? current : null;
        StepBadge = step is null ? null : $"Step {step.Index} of {step.Total}";
        StepText = step?.Text;
        PlanText = plan is { HasPlan: true } ? $"任务清单 {plan.ProgressText} · {plan.StateText}" : null;
        // No step in progress: the newest timeline (a finished last step keeps receiving activity).
        var source = step ?? plan?.LatestTimeline;
        var running = source?.Items.LastOrDefault(item => item.IsRunning);
        foreach (var item in source?.Items ?? []) item.Tick(now);
        ActivityIcon = running?.KindIcon ?? "Activity";
        ActivityLabel = running is null ? null
            : $"{running.KindLabel} · {running.StatusLabel} · 已运行 {running.DurationText}"
              + (source!.RunningCount > 1 ? $" · 另有 {source.RunningCount - 1} 项运行中" : string.Empty);
        ActivityText = running is null ? null : running.HasCommand ? running.Command : running.ActivityTitle ?? running.Title;
        OnPropertyChanged(string.Empty);
        Mirror(now);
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
        var membership = Member.MembershipId;
        var target = membership is { } id ? controls?.TargetFor(id) : null;
        (Turn, CanToggle) = membership is { } member && controls is { } turn ? turn.TurnFor(member) : (MemberTurnAction.None, false);
        TurnTip = Turn switch
        {
            MemberTurnAction.Stop when CanToggle => $"停止 {Name} 当前这一轮执行，之后可以继续",
            MemberTurnAction.Stop => controls?.IsBusy == true ? "正在发送…" : "这一轮已停止或接入端暂时无法停止",
            MemberTurnAction.Stopping => "已请求停止，等待接入端确认",
            MemberTurnAction.Resume => CanToggle ? $"继续 {Name} 已暂停的会话" : "已暂停，当前暂不可继续",
            MemberTurnAction.Resuming => "继续已发送，等待回应",
            _ => IsThinking ? $"{Name} 的接入端暂不支持停止当前执行" : $"{Name} 当前没有在执行"
        };
        var label = target?.Label ?? Name;
        TurnError = controls?.Error is { } error && error.StartsWith(label + "：", StringComparison.Ordinal) ? error : null;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Same read, this friend only; an unchanged read is not re-projected (cards, rows and scroll stay).</summary>
    private void Mirror(DateTimeOffset now)
    {
        var build = group.Work.Build;
        if (ReferenceEquals(build, mirrored)) return;
        if (build.IsEmpty) Work.Clear();
        else Work.ApplyBuilt(build, WorkProjection.Create(build, AgentId, mirrored, now), AgentId);
        mirrored = build;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        group.Thinking.EntriesChanged -= Refresh;
        group.Work.Changed -= onWork;
        group.PropertyChanged -= OnGroupChanged;
        if (controls is not null) controls.PropertyChanged -= OnControlsChanged;
        group.Work.SetWatched(this, false);
    }
}
