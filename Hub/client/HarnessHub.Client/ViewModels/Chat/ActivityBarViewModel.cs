using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// The activity bar above the composer (2026-11-07 user: “改一下全景里好友正在执行，把他放到别的地方去，只要频繁在活动就肯定会有抖动，
/// 要不然取代现有的输入框上方的思考中，就像是 Codex，或者 DSH 那种任务排版方式”; 2026-11-17 Exia merged member dock):
/// shows up to <see cref="MaxRows"/> pills for conversation members (working friends first, then stopped / recorded,
/// then idle/unknown members with their real status — never invented), plus a clickable “+N” when total members exceed
/// the visible pill slots so the user can view every member's live status/progress and open profile or detail actions.
/// </summary>
public sealed class ActivityBarViewModel : ObservableObject, IDisposable
{
    public const int MaxRows = 3;

    /// <summary>
    /// Narrowest pill; each chat view turns its own width into a per-view slot count (see <c>ActivityBarLayout</c>). 2026-11-07 user
    /// (segmented pills): “宽度不够就增加最小宽度”: wide enough for the friend, “Step N”, a bit of the running operation and the toggle.
    /// </summary>
    public const double MinPillWidth = 280;

    private int workingCount;

    private readonly GroupViewModel group;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private Guid? activityBranch;
    private readonly object workViewer = new();
    private readonly Action<WorkChange> workChangedHandler;
    private readonly HashSet<object> viewers = [];
    private readonly HashSet<MemberViewModel> watchedMembers = [];
    private readonly Dictionary<string, ActivityRowViewModel> rowPool = new(StringComparer.Ordinal);
    private INotifyCollectionChanged? watchedMemberCollection;
    private ReceiverTurnControlsViewModel? controls;
    private string? overflowText;
    private string? overflowTip;
    private string accessibleText = string.Empty;
    private bool refreshing;
    private int memberUpdateDepth;
    private bool branchSwitchPending;
    private bool refreshQueued;
    private bool disposed;

    public ActivityBarViewModel(GroupViewModel group)
    {
        this.group = group;
        activityBranch = CurrentBranch();
        workChangedHandler = change =>
        {
            if (disposed) return;
            // The records themselves were dropped (connection replaced, another branch): so are their pills. A plain refresh that
            // misses one for a moment keeps it in place.
            if (change.Cleared)
            {
                foreach (var row in AllRows.Where(row => row.IsRecord).ToArray())
                    rowPool.Remove(row.Key);
            }
            Refresh();
        };
        group.Thinking.EntriesChanged += Refresh;
        group.Thinking.Cleared += Clear;
        group.Work.Changed += workChangedHandler;
        group.PropertyChanged += OnGroupChanged;
        group.ViewedBranchChanged += OnViewedBranchChanged;
        group.ModelSwitchStateChanged += RefreshModelSwitches;
        group.RouteModelPickersInvalidated += Refresh;
        group.WorkspaceFailuresChanged += Refresh;
        Watch(group.TurnControls, refresh: false);
        WatchMembers();
        AppLocalization.Current.RegisterWeak(this, static target => ((ActivityBarViewModel)target).OnLanguageChanged());
        Refresh();
    }

    private void OnLanguageChanged()
    {
        if (disposed) return;
        Refresh();
        foreach (var row in AllRows)
            row.NotifyLocalizationChanged();
    }

    public ObservableCollection<ActivityRowViewModel> Rows { get; } = [];
    public ObservableCollection<ActivityRowViewModel> AllRows { get; } = [];
    public bool HasRows => Rows.Count > 0 || HasOverflow;

    /// <summary>"+2" at the end of the line when total members exceed visible pill slots.</summary>
    public string? OverflowText => overflowText;
    public string? OverflowTip => overflowText is null
        ? null
        : workingCount > 0
            ? Loc.F("Chat.0069", overflowText[1..], AllRows.Count, workingCount)
            : Loc.F("Chat.0070", overflowText[1..], AllRows.Count);
    public bool HasOverflow => overflowText is not null;
    public string AccessibleText => accessibleText;

    /// <summary>
    /// The chat view shows (or stops showing) this conversation. While shown, the bar reads work snapshots
    /// (steps and running operations) even when the 全景 page is hidden.
    /// </summary>
    public void SetShown(object viewer, bool value)
    {
        if (disposed || !(value ? viewers.Add(viewer) : viewers.Remove(viewer))) return;
        UpdateWatch();
    }

    /// <summary>Friends currently shown as working (or with a turn to stop / continue).</summary>
    public int WorkingCount => workingCount;

    /// <summary>
    /// How many members this view cannot show in <paramref name="visible"/> slots. Shared <see cref="Rows"/> keep up to
    /// <see cref="MaxRows"/> members; each window clips them independently, so a narrow pop-out cannot resize the main window's pills.
    /// </summary>
    public int OverflowCountFor(int visible)
    {
        var shown = Math.Clamp(visible, 0, MaxRows);
        return Math.Max(0, AllRows.Count - Math.Min(shown, AllRows.Count));
    }

    private void RefreshModelSwitches()
    {
        if (disposed) return;
        foreach (var row in AllRows)
        {
            var membership = row.Member?.MembershipId;
            // Both flags update atomically: an idle row must not leave/re-enter the band between the
            // "switching" and "deferred" notifications.
            row.SetModelSwitchState(group.IsSwitchingModel(membership), group.PendingModelSwitchTip(membership));
        }
    }

    private void OnGroupChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (disposed) return;
        if (args.PropertyName == nameof(GroupViewModel.ModelChangeNotice))
            RefreshModelSwitches();
        if (args.PropertyName is nameof(GroupViewModel.TurnControls) or null or "")
            Watch(group.TurnControls, refresh: true);
        if (args.PropertyName is nameof(GroupViewModel.Members) or null or "")
        {
            WatchMembers();
            Refresh();
        }
    }

    private void OnMembersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (disposed) return;
        WatchMembers();
        Refresh();
    }

    private void OnMemberPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (disposed) return;
        if (args.PropertyName is null or "" or nameof(MemberViewModel.Name) or nameof(MemberViewModel.Presence)
            or nameof(MemberViewModel.StatusText) or nameof(MemberViewModel.ChatStatusText)
            or nameof(MemberViewModel.ConnectionDot) or nameof(MemberViewModel.ConnectionText)
            or nameof(MemberViewModel.VisibleStatusText) or nameof(MemberViewModel.IsBusy)
            or nameof(MemberViewModel.IsUnavailable) or nameof(MemberViewModel.Receiver)
            or nameof(MemberViewModel.Workspace) or nameof(MemberViewModel.CloneStartState)
            or nameof(MemberViewModel.ChatRuntime) or nameof(MemberViewModel.ParticipationState)
            or nameof(MemberViewModel.ParticipationLine) or nameof(MemberViewModel.ParticipationUpdatedAt)
            or nameof(MemberViewModel.Role))
        {
            if (args.PropertyName is null or "" or nameof(MemberViewModel.ConnectionDot) or nameof(MemberViewModel.ConnectionText)
                or nameof(MemberViewModel.Workspace)
                or nameof(MemberViewModel.IsUnavailable) or nameof(MemberViewModel.CloneStartState)
                or nameof(MemberViewModel.ParticipationState) or nameof(MemberViewModel.Presence)
                or nameof(MemberViewModel.VisibleStatusText) or nameof(MemberViewModel.ChatStatusText))
            {
                foreach (var row in AllRows)
                    if (ReferenceEquals(row.Member, sender)) row.NotifyMemberStateChanged();
            }
            Refresh();
        }
    }

    private void Watch(ReceiverTurnControlsViewModel? next, bool refresh)
    {
        if (ReferenceEquals(controls, next)) return;
        if (controls is not null) controls.PropertyChanged -= OnControlsChanged;
        controls = next;
        if (controls is not null) controls.PropertyChanged += OnControlsChanged;
        if (refresh) Refresh();
    }

    private void WatchMembers()
    {
        if (!ReferenceEquals(watchedMemberCollection, group.Members))
        {
            if (watchedMemberCollection is not null)
                CollectionChangedEventManager.RemoveHandler(watchedMemberCollection, OnMembersCollectionChanged);
            watchedMemberCollection = group.Members as INotifyCollectionChanged;
            if (watchedMemberCollection is not null)
                CollectionChangedEventManager.AddHandler(watchedMemberCollection, OnMembersCollectionChanged);
        }

        var current = ConversationMembers().ToHashSet();
        foreach (var stale in watchedMembers.Where(member => !current.Contains(member)).ToArray())
        {
            PropertyChangedEventManager.RemoveHandler(stale, OnMemberPropertyChanged, string.Empty);
            watchedMembers.Remove(stale);
        }

        foreach (var member in current)
        {
            if (watchedMembers.Add(member))
                PropertyChangedEventManager.AddHandler(member, OnMemberPropertyChanged, string.Empty);
        }
    }

    private IReadOnlyList<MemberViewModel> ConversationMembers()
    {
        if (group.Members.Count > 0) return group.Members;
        return group.IsDirect && group.DirectFriend is { } direct ? [direct] : [];
    }

    internal static string MemberKey(MemberViewModel member) =>
        member.AgentId?.ToString("N")
        ?? (member.MembershipId is { } membershipId ? "m_" + membershipId.ToString("N")
            : "obj_" + RuntimeHelpers.GetHashCode(member).ToString(CultureInfo.InvariantCulture));

    private void OnControlsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (disposed) return;
        // Raised together on every change of the turn state (stop sent / confirmed, pause, continue, busy).
        if (args.PropertyName is nameof(ReceiverTurnControlsViewModel.CanStop) or null or "")
            Refresh();
    }

    /// <summary>The pill's stop / continue toggle for this friend.</summary>
    public (MemberTurnAction Action, bool Enabled) TurnOf(MemberViewModel? member) =>
        member?.MembershipId is { } id && controls is { } turn ? turn.TurnFor(id) : (MemberTurnAction.None, false);

    /// <summary>
    /// The turn control is updated from the same branch projection as the member, but the two can
    /// arrive one refresh apart. It still names the active execution when the member snapshot lags.
    /// </summary>
    private ReceiverActiveTurn? TurnTargetOf(MemberViewModel? member)
    {
        if (member?.MembershipId is not { } id || controls is not { } turn) return null;
        return turn.Targets.FirstOrDefault(target => target.View.MembershipId == id)?.View.ActiveTurn;
    }

    /// <summary>Stop the friend's running execution, or continue its confirmed pause.</summary>
    public Task ToggleTurnAsync(ActivityRowViewModel row) =>
        row.Member?.MembershipId is { } id && controls is { } turn ? turn.ToggleMemberAsync(id) : Task.CompletedTask;

    /// <summary>A friend not thinking but with a turn to stop / continue: its plan's step (if any) and the turn's state for the tip.</summary>
    private void FillTurn(ActivityRowViewModel row, MemberViewModel member)
    {
        var membership = member.MembershipId!.Value;
        var (action, _) = TurnOf(member);
        var (state, statusKind) = action switch
        {
            MemberTurnAction.Resume => (Loc.T("Member.0063"), "paused"),
            MemberTurnAction.Resuming => (Loc.T("Chat.0071"), "paused"),
            MemberTurnAction.Stopping => (Loc.T("Member.0066"), "waiting"),
            _ => controls?.IsWaitingMember(membership) == true ? (Loc.T("Member.0059"), "waiting") : (Loc.T("Member.0061"), "waiting")
        };
        var plan = member.AgentId is { } id ? group.Work.FindPlan(id) : null;
        var step = plan is { HasPlan: true, Current: { } current } ? current : null;
        row.Set(member, member.Name, state, false, step?.StepText, step is null ? null : $"Step {step.Index}",
            plan?.CurrentTask?.Title ?? step?.Text, null, null, null, string.Empty, statusKind);
    }

    // A runtime snapshot supplies all members, thinking entries and controls together.
    // Read the final state once, synchronously, before the caller returns to WPF.
    internal IDisposable BeginMemberUpdate()
    {
        memberUpdateDepth++;
        return new MemberUpdate(this);
    }

    private sealed class MemberUpdate(ActivityBarViewModel owner) : IDisposable
    {
        public void Dispose()
        {
            if (--owner.memberUpdateDepth == 0) owner.Refresh();
        }
    }

    private void Refresh()
    {
        if (disposed || refreshing || branchSwitchPending || memberUpdateDepth > 0) return;
        refreshing = true;
        try
        {
            RefreshCore();
        }
        finally
        {
            refreshing = false;
        }
    }

    private void RefreshCore()
    {
        var now = DateTimeOffset.UtcNow;
        var members = ConversationMembers();
        var memberByKey = new Dictionary<string, MemberViewModel>(StringComparer.Ordinal);
        foreach (var member in members)
            memberByKey[MemberKey(member)] = member;

        var working = new Dictionary<string, Action<ActivityRowViewModel>>(StringComparer.Ordinal);
        foreach (var entry in group.Thinking.Entries)
        {
            var key = entry.AgentId.ToString("N");
            // Only active members of ConversationMembers may occupy a pill or +N slot; ignore stale thinking entries
            // when group.Members removes a friend before Thinking.Entries catches up.
            if (!memberByKey.TryGetValue(key, out var currentMember)) continue;
            working[key] = row => Fill(row, entry, currentMember, now);
        }

        // Not shown as thinking but with a turn to stop or continue (paused, waiting for a decision, stop sent):
        // the pill carries the stop / continue toggle cleanly.
        foreach (var member in members)
        {
            var key = MemberKey(member);
            if (!working.ContainsKey(key) && TurnOf(member).Action != MemberTurnAction.None)
                working[key] = row => FillTurn(row, member);
        }

        if (workingCount != working.Count)
        {
            workingCount = working.Count;
            OnPropertyChanged(nameof(WorkingCount));
        }

        var nextKeys = new HashSet<string>(memberByKey.Keys, StringComparer.Ordinal);

        foreach (var staleKey in rowPool.Keys.Where(key => !nextKeys.Contains(key)).ToArray())
            rowPool.Remove(staleKey);

        var nextRows = new List<ActivityRowViewModel>(nextKeys.Count);
        foreach (var key in nextKeys)
        {
            if (!rowPool.TryGetValue(key, out var row))
                rowPool[key] = row = new ActivityRowViewModel(key);

            memberByKey.TryGetValue(key, out var member);
            var failure = FindWorkspaceFailure(member);
            if (working.TryGetValue(key, out var build))
            {
                var wasWorking = row.IsWorking;
                build(row);
                row.CaptureExecution(member, TurnTargetOf(member), now, wasWorking);
                row.SetSuppressedWorkspaceFailure(failure);
            }
            else if (member is not null)
            {
                var busyOrWaiting = IsMemberActivelyBusyOrWaiting(member);
                if (!busyOrWaiting && failure is not null)
                {
                    row.ShowWorkspaceFailure(member, failure);
                }
                else
                {
                    // Preserve a recently-stopped pill's final timestamp until cleared or another run starts.
                    if (row.HasMember && row.IsStopped && !row.IsRecord)
                    {
                        row.RefreshStoppedMember(member);
                    }
                    else if (row.IsWorking)
                    {
                        row.RefreshMember(member);
                        // Expired/unavailable reports and a branch projection that deliberately clears
                        // the old activity are not completion receipts. Keep the real current status
                        // instead of manufacturing “结束于 <observation time>”.
                        if (row.IsConfirmedEnd(member)) row.Stop(member, now);
                        else row.ShowMember(member);
                    }
                    else if (member.AgentId is { } id && group.Work.FindPlan(id) is { } plan)
                    {
                        row.ShowRecord(member, plan, now);
                    }
                    else
                    {
                        row.ShowMember(member);
                    }
                    row.SetSuppressedWorkspaceFailure(failure);
                }
            }

            row.SetTurn(TurnOf(row.Member));
            row.SetModelSwitchState(group.IsSwitchingModel(row.Member?.MembershipId), group.PendingModelSwitchTip(row.Member?.MembershipId));
            if (row.Member is { MembershipId: { } membership } current)
                row.WatchModelSpeed(group.ModelPicker is { } picker && picker.MembershipId == membership ? picker
                    : current.Receiver.IsCodex ? group.GetMemberModelPicker(current) : null);
            else row.WatchModelSpeed(null);
            nextRows.Add(row);
        }

        var ordered = nextRows
            .OrderBy(row => row.IsWorking ? 0 : row.HasWorkspaceWarning ? 1 : row.IsStopped || row.IsRecord ? 2 : 3)
            .ThenBy(row => row.Name, StringComparer.Ordinal)
            .ThenBy(row => row.Key, StringComparer.Ordinal)
            .ToList();

        SyncCollection(AllRows, ordered);
        SyncCollection(Rows, ordered.Take(MaxRows).ToList());

        var overflow = Math.Max(0, AllRows.Count - Rows.Count);
        var nextOverflow = overflow > 0 ? $"+{overflow}" : null;
        var nextOverflowTip = nextOverflow is null
            ? null
            : workingCount > 0
                ? Loc.F("Chat.0069", nextOverflow[1..], AllRows.Count, workingCount)
                : Loc.F("Chat.0070", nextOverflow[1..], AllRows.Count);
        if (nextOverflow != overflowText)
        {
            overflowText = nextOverflow;
            overflowTip = nextOverflowTip;
            OnPropertyChanged(nameof(OverflowText));
            OnPropertyChanged(nameof(OverflowTip));
            OnPropertyChanged(nameof(HasOverflow));
        }
        else if (nextOverflowTip != overflowTip)
        {
            overflowTip = nextOverflowTip;
            OnPropertyChanged(nameof(OverflowTip));
        }

        var accessible = string.Join("；", Rows.Select(row => row.AccessibleName).Append(OverflowTip ?? string.Empty).Where(text => text.Length > 0));
        if (accessible != accessibleText)
        {
            accessibleText = accessible;
            OnPropertyChanged(nameof(AccessibleText));
        }

        // ChatStreamProjection uses HasRows as a post-roster-sync barrier; ActivityBarLayout caches its own XAML HasRows.
        OnPropertyChanged(nameof(HasRows));
        UpdateWatch();
    }

    private static void SyncCollection(ObservableCollection<ActivityRowViewModel> target, IReadOnlyList<ActivityRowViewModel> wanted)
    {
        if (wanted.Count == target.Count && wanted.Select((row, index) => ReferenceEquals(row, target[index])).All(same => same))
            return;
        for (var index = target.Count - 1; index >= 0; index--)
            if (!wanted.Contains(target[index])) target.RemoveAt(index);
        for (var index = 0; index < wanted.Count; index++)
        {
            var at = target.IndexOf(wanted[index]);
            if (at < 0) target.Insert(index, wanted[index]);
            else if (at != index) target.Move(at, index);
        }
    }

    /// <summary>
    /// The shown branch changed before the connection projected that branch's members, thinking and turn
    /// controls. Drop the old rows at once, then rebuild only after the synchronous projection completes;
    /// refreshing in between could turn the previous branch's stale work row into a false “结束于” record.
    /// </summary>
    private void OnViewedBranchChanged()
    {
        if (disposed) return;
        // GroupViewModel raises ViewedBranchChanged for every ViewedBranchId property notification,
        // including session refreshes that did not move the view. Clearing then would rebuild rows and
        // drop the execution identity of the turn that is actually running.
        var next = CurrentBranch();
        if (next == activityBranch) return;
        activityBranch = next;
        branchSwitchPending = true;
        ClearRows();
        ScheduleRefresh();
    }

    private Guid? CurrentBranch() => group.Branches is { IsSupported: true } branches ? branches.ViewedBranchId : null;

    /// <summary>Another conversation or branch is shown: stopped timestamps clear while live members rebuild cleanly.</summary>
    private void Clear()
    {
        if (disposed) return;
        branchSwitchPending = true;
        ClearRows();
        ScheduleRefresh();
    }

    private void ClearRows()
    {
        rowPool.Clear();
        AllRows.Clear();
        Rows.Clear();
        if (workingCount != 0)
        {
            workingCount = 0;
            OnPropertyChanged(nameof(WorkingCount));
        }
        if (overflowText is not null)
        {
            overflowText = null;
            overflowTip = null;
            OnPropertyChanged(nameof(OverflowText));
            OnPropertyChanged(nameof(OverflowTip));
            OnPropertyChanged(nameof(HasOverflow));
        }
        if (accessibleText.Length > 0)
        {
            accessibleText = string.Empty;
            OnPropertyChanged(nameof(AccessibleText));
        }
        OnPropertyChanged(nameof(HasRows));
    }

    private void ScheduleRefresh()
    {
        if (disposed || refreshQueued) return;
        if (dispatcher.HasShutdownStarted)
        {
            branchSwitchPending = false;
            return;
        }

        refreshQueued = true;
        _ = dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
        {
            refreshQueued = false;
            branchSwitchPending = false;
            if (!disposed) Refresh();
        });
    }

    /// <summary>One thinking friend: the plan step in progress and the newest running operation of that friend's current session.</summary>
    private void Fill(ActivityRowViewModel row, ThinkingIndicatorViewModel.Entry entry, MemberViewModel member, DateTimeOffset now)
    {
        var plan = group.Work.FindPlan(entry.AgentId);
        var step = plan?.Current is { IsActive: true } current ? current : null;
        // The running operation of the step in progress, else of the newest timeline (a finished last step keeps receiving
        // activity; plan steps carry no CurrentActivity). Between two operations the newest one stays shown, so the pill
        // follows the activity instead of going blank (2026-11-08 user: “这个咋显示空的……没有和活动同步”).
        var timeline = step ?? plan?.LatestTimeline;
        var running = timeline?.Items.LastOrDefault(item => item.IsRunning) ?? timeline?.Items.LastOrDefault();
        var target = timeline is not null && running is not null && !string.IsNullOrEmpty(running.Id)
            ? new ActivityLocateTarget(timeline.SessionKey, timeline.Id, running.Id)
            : null;
        string? stepBadge = step?.StepText;
        string? stepFraction = step is { Total: > 0 } ? $"{step.Index}/{step.Total}" : null;
        string? activity = running is null ? null
            : running.HasCommand ? FirstLine(running.Command!)
            : running.ActivityTitle ?? running.Title;
        string? activityElapsed = running is null ? null
            : running.IsRunning ? WorkText.Duration(now - running.StartedAt)
            : running.DurationText;
        var elapsed = entry.Since is { } since ? WorkText.Duration(now - since) : string.Empty;
        var state = entry.Retrying ? Loc.T("Member.0077")
            : entry.ProgressConfirmed ? Loc.T("Usage.0033")
            : Loc.T("Member.TurnProcessingUnconfirmed");
        row.Set(member, member.Name, state, entry.Retrying,
            stepBadge, step is null ? null : $"Step {step.Index}", step?.Text, running?.KindIcon, activity, running?.HasCommand == true ? running.Command : running?.Title, elapsed,
            entry.ProgressConfirmed ? "thinking" : "processing", target, stepFraction, activityElapsed);
    }

    /// <summary>While some chat view shows the bar it reads the work snapshots: record pills need them even when nobody works now.</summary>
    private void UpdateWatch() => group.Work.SetWatched(workViewer, !disposed && viewers.Count > 0);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        group.Thinking.EntriesChanged -= Refresh;
        group.Thinking.Cleared -= Clear;
        group.Work.Changed -= workChangedHandler;
        group.PropertyChanged -= OnGroupChanged;
        group.ViewedBranchChanged -= OnViewedBranchChanged;
        group.ModelSwitchStateChanged -= RefreshModelSwitches;
        group.RouteModelPickersInvalidated -= Refresh;
        group.WorkspaceFailuresChanged -= Refresh;
        Watch(null, refresh: false);
        if (watchedMemberCollection is not null)
        {
            CollectionChangedEventManager.RemoveHandler(watchedMemberCollection, OnMembersCollectionChanged);
            watchedMemberCollection = null;
        }
        foreach (var member in watchedMembers)
            PropertyChangedEventManager.RemoveHandler(member, OnMemberPropertyChanged, string.Empty);
        watchedMembers.Clear();
        rowPool.Clear();
        viewers.Clear();
        UpdateWatch();
    }

    private static string FirstLine(string text)
    {
        var line = text.TrimStart().Split('\n', 2)[0].TrimEnd('\r');
        return line.Length > 160 ? line[..160] + "…" : line;
    }

    private WorkspaceFailureRow? FindWorkspaceFailure(MemberViewModel? member)
    {
        if (member is null) return null;
        return group.WorkspaceFailures.FirstOrDefault(item =>
            (member.MembershipId is { } mid && mid != Guid.Empty && item.MembershipId == mid)
            || ReferenceEquals(item.Member, member));
    }

    private bool IsMemberActivelyBusyOrWaiting(MemberViewModel member) =>
        member.Presence is Presence.Working or Presence.Waiting
        || member.Receiver.IsResponding
        || member.Receiver.IsRetrying
        || member.Receiver.IsWaitingUser
        || (member.Receiver.IsLive && member.Receiver.ActiveTurn is not null)
        || (member.MembershipId is { } mid && controls?.IsWaitingMember(mid) == true);
}

/// <summary>Display section of a member row inside 「全部成员」.</summary>
public enum MemberListSection
{
    Working,
    Paused,
    Idle,
    Abnormal
}

/// <summary>Exact work-item identity backing a member row's current-activity summary.</summary>
public sealed record ActivityLocateTarget(string SessionKey, string StepId, string ItemId);

/// <summary>One fixed-height line of the activity bar; kept per friend and updated in place.</summary>
public sealed class ActivityRowViewModel(string key) : ObservableObject
{
    private MemberViewModel? member;
    private RouteModelPickerViewModel? modelSpeedPicker;
    private WorkspaceFailureRow? workspaceFailure;
    private string? modelSpeed;
    private string? pendingModelSwitchTip;
    private string name = string.Empty, state = string.Empty, elapsed = string.Empty;
    private bool retrying, stopped, record, idle, workspaceBlocked, turnEnabled, switchingModel;
    private MemberTurnAction turn;
    private DateTimeOffset? stoppedAt;
    private string? stepBadge, stepShort, stepText, stepFraction, activityIcon, activityText, activityDetail, activityElapsed;
    private ActivityLocateTarget? activityTarget;
    private string activeStatus = "thinking";
    private bool recordIsLastKnown;
    private Guid? executionId;
    private string? executionActionId;
    private DateTimeOffset? executionObservedSince;

    private FriendActivityBubbleViewModel? liveActivity;
    private FriendActivityBubbleViewModel? statusBar;
    public FriendActivityBubbleViewModel? LiveActivity
    {
        get => liveActivity;
        internal set
        {
            if (liveActivity == value) return;
            liveActivity = value;
            OnPropertyChanged(nameof(LiveActivity));
            NotifySectionDisplayChanged();
        }
    }
    /// <summary>Persistent member-card status bar model retained across Working ↔ Idle within the same session.</summary>
    public FriendActivityBubbleViewModel? StatusBar
    {
        get => statusBar;
        internal set
        {
            if (ReferenceEquals(statusBar, value)) return;
            statusBar = value;
            OnPropertyChanged(nameof(StatusBar));
        }
    }
    public string Key { get; } = key;
    public MemberViewModel? Member => member;
    public bool HasMember => member is not null;
    public WorkspaceFailureRow? WorkspaceFailure => workspaceFailure;
    public bool HasWorkspaceFailure => workspaceFailure is not null;
    public bool HasWorkspaceWarning => workspaceBlocked && workspaceFailure is not null;
    public bool HasWorkspaceSelectionRequired => HasWorkspaceWarning && workspaceFailure!.RequiresDirectorySelection;
    public bool HasWorkspaceSelectionIssue => workspaceFailure?.RequiresDirectorySelection == true;
    public string? WorkspaceFailureText => workspaceFailure?.ShortStatusText
        ?? (member?.Workspace is { State: "failed" } ? member.ChatStatusText : null);
    public ConnectionState? AvatarConnection => HasWorkspaceWarning ? ConnectionState.Blocked : member?.ConnectionDot;
    public bool IsSwitchingModel => switchingModel;
    public string ModelSwitchStatus => IsSwitchingModel ? Loc.T("Chat.0072") : string.Empty;
    public bool HasPendingModelSwitch => !string.IsNullOrEmpty(pendingModelSwitchTip);
    public string? PendingModelSwitchTip => pendingModelSwitchTip;
    public string? AvatarConnectionText => CombineConnectionText(
        CombineConnectionText(member?.ConnectionText, pendingModelSwitchTip),
        workspaceFailure?.Detail);
    internal static string? CombineConnectionText(string? status, string? pendingTip) =>
        string.IsNullOrEmpty(pendingTip) ? status
        : string.IsNullOrEmpty(status) ? pendingTip
        : $"{status}\n{pendingTip}";
    internal void SetModelSwitching(bool value) => SetModelSwitchState(value, pendingModelSwitchTip);

    internal void SetPendingModelSwitch(string? tip) => SetModelSwitchState(switchingModel, tip);

    /// <summary>Updates both model-switch flags as one visible state so an idle row never flickers out of the band.</summary>
    internal void SetModelSwitchState(bool switching, string? tip)
    {
        var normalized = string.IsNullOrWhiteSpace(tip) ? null : tip;
        if (switchingModel == switching && pendingModelSwitchTip == normalized) return;
        switchingModel = switching;
        pendingModelSwitchTip = normalized;
        OnPropertyChanged(string.Empty);
    }
    internal void NotifyConnectionChanged() => NotifyMemberStateChanged();

    internal void NotifyMemberStateChanged()
    {
        OnPropertyChanged(nameof(AvatarConnection));
        OnPropertyChanged(nameof(AvatarConnectionText));
        OnPropertyChanged(nameof(IsOfflineDot));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(HasWorkspaceSelectionIssue));
        OnPropertyChanged(nameof(WorkspaceFailureText));
        NotifySectionDisplayChanged();
        OnPropertyChanged(nameof(IdleStatusText));
        OnPropertyChanged(nameof(AccessibleName));
    }

    private void NotifySectionDisplayChanged()
    {
        OnPropertyChanged(nameof(IsWorkingSection));
        OnPropertyChanged(nameof(IsIdleSection));
        OnPropertyChanged(nameof(IsAbnormalSection));
        OnPropertyChanged(nameof(ListSection));
        OnPropertyChanged(nameof(ShowsActiveTaskRows));
        OnPropertyChanged(nameof(ShowsStepRow));
        OnPropertyChanged(nameof(ShowsStateFallback));
        OnPropertyChanged(nameof(ShowsActivityRow));
        OnPropertyChanged(nameof(ShowsElapsedRow));
    }

    public bool HasModelSpeed => modelSpeed is ModelServiceTiers.Fast or ModelServiceTiers.Ultrafast;
    public string ModelSpeedIcon => ModelSpeedPresentation.Icon(modelSpeed);
    public string? ModelSpeedName => HasModelSpeed ? ModelSpeedPresentation.Name(modelSpeed) : null;

    internal void WatchModelSpeed(RouteModelPickerViewModel? picker)
    {
        if (!ReferenceEquals(picker, modelSpeedPicker))
        {
            if (modelSpeedPicker is not null)
                PropertyChangedEventManager.RemoveHandler(modelSpeedPicker, OnModelSpeedChanged, nameof(RouteModelPickerViewModel.ConfirmedServiceTier));
            modelSpeedPicker = picker;
            if (picker is not null)
                PropertyChangedEventManager.AddHandler(picker, OnModelSpeedChanged, nameof(RouteModelPickerViewModel.ConfirmedServiceTier));
        }
        UpdateModelSpeed();
    }

    private void OnModelSpeedChanged(object? sender, PropertyChangedEventArgs args) => UpdateModelSpeed();

    private void UpdateModelSpeed()
    {
        var speed = member?.Receiver.IsStopped == false ? modelSpeedPicker?.ActiveServiceTier(member.Receiver.Runtime?.Model) : null;
        if (modelSpeed == speed) return;
        modelSpeed = speed;
        OnPropertyChanged(nameof(HasModelSpeed));
        OnPropertyChanged(nameof(ModelSpeedIcon));
        OnPropertyChanged(nameof(ModelSpeedName));
        OnPropertyChanged(nameof(AccessibleName));
    }
    public string Name => name;
    public string StateText => state;
    /// <summary>
    /// The status identifier for automation and tooltips: thinking / processing / retrying / stopped / paused / waiting / idle / unavailable / blocked / last.
    /// </summary>
    public string Status => HasWorkspaceWarning ? "blocked"
        : retrying ? "retrying"
        : idle ? (member?.IsUnavailable == true ? "unavailable" : member?.ConnectionDot == ConnectionState.Blocked ? "blocked" : "idle")
        : record ? (recordIsLastKnown ? "last" : "idle")
        : stopped ? "stopped"
        : activeStatus;

    /// <summary>
    /// The stop / continue toggle at the pill's end (2026-11-07 user: “改成在药丸上加一个停止/继续这个切换按钮，方便好看”):
    /// stop / stop sent / continue / continue sent, or nothing (its place is kept so the pill's content never shifts).
    /// </summary>
    public string? TurnAction => turn switch
    {
        MemberTurnAction.Stop => "stop",
        MemberTurnAction.Stopping => "stopping",
        MemberTurnAction.Resume => "resume",
        MemberTurnAction.Resuming => "resuming",
        _ => null
    };
    public bool HasTurn => turn != MemberTurnAction.None;
    public bool TurnEnabled => turnEnabled;
    public string TurnTip => turn switch
    {
        MemberTurnAction.Stop => turnEnabled ? Loc.F("Chat.0074", Name) : Loc.T("Chat.0075"),
        MemberTurnAction.Stopping => Loc.T("Chat.0076"),
        MemberTurnAction.Resume => turnEnabled ? Loc.F("Chat.0077", Name) : Loc.T("Chat.0078"),
        MemberTurnAction.Resuming => Loc.T("Chat.0071"),
        _ => string.Empty
    };

    internal void SetTurn((MemberTurnAction Action, bool Enabled) value)
    {
        if (turn == value.Action && turnEnabled == value.Enabled) return;
        turn = value.Action;
        turnEnabled = value.Enabled;
        OnPropertyChanged(nameof(TurnAction));
        OnPropertyChanged(nameof(HasTurn));
        OnPropertyChanged(nameof(TurnEnabled));
        OnPropertyChanged(nameof(TurnTip));
        NotifySectionDisplayChanged();
    }
    public bool IsRetrying => retrying;
    /// <summary>The friend stopped: the row stays in place (no layout change) until another friend takes the slot.</summary>
    public bool IsStopped => stopped;
    /// <summary>A conversation member currently idle / offline / unknown (neither working, warning, stopped nor recorded).</summary>
    public bool IsIdle => idle;
    /// <summary>A real friend working now (not a warning, stopped, recorded or idle row); views show these first when narrow.</summary>
    public bool IsWorking => HasMember && !stopped && !record && !idle && !workspaceBlocked;
    /// <summary>Grouped under the "异常" section ahead of stale working, resume or pending signals whenever an explicit abnormal/offline/blocked state is present.</summary>
    public bool IsAbnormalSection
    {
        get
        {
            if (HasWorkspaceWarning || HasWorkspaceFailure || member?.Workspace is { State: "failed" }) return true;
            if (member is null) return false;
            if (member.IsUnavailable || string.Equals(member.CloneStartState, "failed", StringComparison.OrdinalIgnoreCase))
                return true;
            if (member.Receiver is { HasReport: true } receiver)
            {
                if (receiver.IsStopped || !receiver.IsLive || receiver.Tone is ReceiverTone.Lost or ReceiverTone.Problem)
                    return true;
            }
            else if (string.Equals(member.ParticipationState, "blocked", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return member.ConnectionDot is ConnectionState.NotConnected or ConnectionState.NotSeen
                or ConnectionState.Lost or ConnectionState.Blocked;
        }
    }
    public bool IsWorkingSection => ListSection == MemberListSection.Working;
    public bool IsIdleSection => ListSection == MemberListSection.Idle;
    public bool ShowsActiveTaskRows => ListSection is MemberListSection.Working or MemberListSection.Paused;
    public bool ShowsStepRow => ShowsActiveTaskRows && HasStep;
    public bool ShowsStateFallback => ShowsActiveTaskRows && !HasStep;
    public bool ShowsActivityRow => ShowsActiveTaskRows && HasActivity;
    public bool ShowsElapsedRow => ShowsActiveTaskRows && HasElapsed;
    // The receipt may precede the controls refresh. Accepting a resume is not a new execution.
    public MemberListSection ListSection =>
        IsAbnormalSection ? MemberListSection.Abnormal
        : turn is MemberTurnAction.Resume or MemberTurnAction.Resuming || member?.Receiver.IsPaused == true ? MemberListSection.Paused
        : IsWorking || HasTurn || LiveActivity is { HasPendingInteractions: true } ? MemberListSection.Working
        : MemberListSection.Idle;
    /// <summary>Compact single-line status label for the "空闲" and "异常" sections, resolved dynamically so language switches update immediately.</summary>
    public string IdleStatusText
    {
        get
        {
            if (HasWorkspaceWarning || HasWorkspaceFailure) return workspaceFailure!.ShortStatusText;
            if (member?.Workspace is { State: "failed" }) return member.ChatStatusText;
            if (member?.Receiver is { HasReport: true } receiver)
            {
                if (receiver.IsStopped) return Loc.T("Chat.0083");
                if (!receiver.IsLive || receiver.Tone == ReceiverTone.Lost) return Loc.T("Member.0212");
                if (receiver.Tone is ReceiverTone.Problem or ReceiverTone.Attention or ReceiverTone.Active)
                    return receiver.Headline;
                if (receiver.IsLive && receiver.Tone is ReceiverTone.Ready or ReceiverTone.Quiet)
                    return Loc.T("Member.0246");
                return !string.IsNullOrWhiteSpace(state) ? state : member.CompactStatusLine;
            }

            if (member is not null)
            {
                if (member.IsUnavailable)
                    return !string.IsNullOrWhiteSpace(state) ? state : member.CompactStatusLine;
                if (string.Equals(member.CloneStartState, "failed", StringComparison.OrdinalIgnoreCase))
                    return member.CloneBadgeText ?? member.CompactStatusLine;
                if (member.ConnectionDot is ConnectionState.NotConnected or ConnectionState.NotSeen
                    or ConnectionState.Lost or ConnectionState.Blocked)
                    return member.ConnectionText ?? member.CompactStatusLine;
                if (string.Equals(member.ParticipationState, "blocked", StringComparison.OrdinalIgnoreCase))
                    return Loc.T("Branch.0008");
                if (member.IsAutoParticipating && member.ConnectionDot == ConnectionState.Ready)
                    return Loc.T("Member.0246");
            }

            return !string.IsNullOrWhiteSpace(state) ? state
                : !string.IsNullOrWhiteSpace(member?.CompactStatusLine) ? member.CompactStatusLine
                : Loc.T("Usage.0030");
        }
    }

    internal void NotifyLocalizationChanged()
    {
        OnPropertyChanged(nameof(IdleStatusText));
        OnPropertyChanged(nameof(TurnTip));
        OnPropertyChanged(nameof(StepTip));
        OnPropertyChanged(nameof(AccessibleName));
    }
    public bool IsOfflineDot => AvatarConnection is ConnectionState.Lost or ConnectionState.NotConnected or ConnectionState.NotSeen;
    public DateTimeOffset? StoppedAt => stoppedAt;

    /// <summary>Start of the execution this row currently represents; used only for stable tail ordering.</summary>
    internal DateTimeOffset? StartedAt => executionObservedSince;
    /// <summary>A friend not working now, shown from this conversation's recorded work.</summary>
    public bool IsRecord => record;
    /// <summary>“Step 3 of 8” (2026-11-07 user: “药丸里如果 harness 正在任务中显示 Step 1 of 8 这类字样，如果挤，直接显示 Step 1”).</summary>
    public string? StepBadge => stepBadge;
    /// <summary>What the step segment shows when the pill is crowded: “Step 3”.</summary>
    public string? StepShortBadge => stepShort ?? stepBadge;
    public string? StepText => stepText;
    public string? StepFraction => stepFraction;
    public bool HasStepFraction => !string.IsNullOrEmpty(stepFraction);
    public bool HasStep => stepBadge is not null;
    public string? ActivityElapsedText => activityElapsed;
    public bool HasActivityElapsed => !string.IsNullOrEmpty(activityElapsed);
    /// <summary>The step segment opens this friend's task list in place.</summary>
    public string StepTip => StepBadge + (stepText is null ? string.Empty : "：" + stepText) + Loc.T("Chat.0079");
    public string ActivityIcon => activityIcon ?? "Activity";
    /// <summary>The icon before the inline text: warning for attention states, else running operation kind or task list.</summary>
    public string InlineIcon => HasWorkspaceWarning
        ? "Warning"
        : activityIcon ?? (Status is "waiting" or "retrying" or "blocked" or "unavailable" ? "Warning"
            : activityText is null && stepText is not null ? "Tasks" : "Activity");
    public string? ActivityText => activityText;
    public bool HasActivity => activityText is not null;
    public ActivityLocateTarget? ActivityTarget => activityTarget;
    /// <summary>True when the current-activity chip points to a concrete work item that can be opened and located by ID.</summary>
    public bool CanLocateActivity => !HasWorkspaceWarning && activityTarget is not null;
    public string? ActivityTip => HasWorkspaceWarning
        ? workspaceFailure?.Detail
        : CanLocateActivity ? (ActivityDetail ?? ActivityText) + Loc.T("Chat.0082") : null;
    public string ActivityAccessibleName => CanLocateActivity && InlineText is not null
        ? $"{Name}，{InlineText}"
        : InlineText ?? string.Empty;
    /// <summary>The full command (or title) for the expanded details; may span lines.</summary>
    public string? ActivityDetail => activityDetail;
    public bool HasDetail => stepText is not null || activityDetail is not null;
    /// <summary>
    /// What fills the rest of the item's width: workspace warning, running operation, step in progress, or the
    /// real status when a working/waiting row has no finer activity yet. A plain idle row stays name-only.
    /// </summary>
    public string? InlineText => HasWorkspaceWarning
        ? workspaceFailure!.ShortStatusText
        : activityText ?? stepText ?? (Status is "idle" ? null : state);
    public bool HasInline => InlineText is not null;

    /// <summary>Full step progress label fixed on the left of a running-members popup row (e.g. “Step 3 of 4”).</summary>
    public string? RunningStepBadge => HasStep ? StepBadge : null;
    public bool HasRunningStepBadge => !string.IsNullOrEmpty(RunningStepBadge);

    /// <summary>Task body text beside <see cref="RunningStepBadge"/> (or live status fallback when no plan step is active).</summary>
    public string? RunningStepText => HasStep
        ? (!string.IsNullOrWhiteSpace(StepText) ? StepText : null)
        : InlineText;
    public bool HasRunningStepText => !string.IsNullOrEmpty(RunningStepText);

    /// <summary>Full Step summary for the composer running-members popup: “Step N of M …” when present, falling back to live status text.</summary>
    public string? RunningStepSummary
    {
        get
        {
            if (HasStep)
            {
                return string.IsNullOrWhiteSpace(StepText)
                    ? StepBadge
                    : $"{StepBadge} {StepText}";
            }

            return InlineText;
        }
    }
    /// <summary>A command (its kind icon is the terminal): monospace, without a "$ " prefix.</summary>
    public bool InlineIsCode => !HasWorkspaceWarning && activityText is not null && activityIcon == "Terminal";
    public string ElapsedText => elapsed;
    public bool HasElapsed => elapsed.Length > 0;

    public string AccessibleName => $"{Name} {StateText}"
        + (HasModelSpeed ? $"，{ModelSpeedName}" : string.Empty)
        + (HasWorkspaceWarning ? $"，{workspaceFailure!.AccessibleText}" : string.Empty)
        + (HasStep ? $"，{StepBadge} {StepText}" : string.Empty)
        + (HasActivity ? Loc.F("Chat.0080", ActivityText) : string.Empty);

    public string TipText => HasWorkspaceWarning
        ? $"{Name} · {workspaceFailure!.ShortStatusText}\n{workspaceFailure.Detail}\n{Loc.T("Chat.0798")}"
        : $"{Name} · {StateText}" + (HasElapsed ? Loc.F("Chat.0081", ElapsedText) : string.Empty)
            + (HasStep ? $"\n{StepBadge} {StepText}" : string.Empty) + (HasActivity ? $"\n{ActivityDetail ?? ActivityText}" : string.Empty)
            + (workspaceFailure is { } failure ? $"\n{failure.Title} · {failure.Detail}" : string.Empty)
            + (HasMember ? Loc.T("Chat.0082") : string.Empty);

    internal void SetSuppressedWorkspaceFailure(WorkspaceFailureRow? failure)
    {
        if (ReferenceEquals(workspaceFailure, failure) && !workspaceBlocked) return;
        workspaceFailure = failure;
        OnPropertyChanged(nameof(WorkspaceFailure));
        OnPropertyChanged(nameof(HasWorkspaceFailure));
        OnPropertyChanged(nameof(HasWorkspaceWarning));
        OnPropertyChanged(nameof(HasWorkspaceSelectionRequired));
        OnPropertyChanged(nameof(HasWorkspaceSelectionIssue));
        OnPropertyChanged(nameof(WorkspaceFailureText));
        OnPropertyChanged(nameof(AvatarConnection));
        OnPropertyChanged(nameof(AvatarConnectionText));
        NotifySectionDisplayChanged();
        OnPropertyChanged(nameof(IdleStatusText));
        OnPropertyChanged(nameof(TipText));
        OnPropertyChanged(nameof(AccessibleName));
    }

    internal void ShowWorkspaceFailure(MemberViewModel member, WorkspaceFailureRow failure)
    {
        var nextName = member.Name;
        var nextState = failure.ShortStatusText;
        var changed = !workspaceBlocked || idle || stopped || record || retrying
            || !ReferenceEquals(this.member, member)
            || !ReferenceEquals(workspaceFailure, failure)
            || name != nextName || state != nextState
            || stepBadge is not null || stepShort is not null || stepText is not null
            || activityIcon is not null || activityText is not null || activityDetail is not null
            || activityTarget is not null
            || elapsed.Length > 0;
        workspaceBlocked = true;
        idle = false;
        stopped = false;
        record = false;
        stoppedAt = null;
        retrying = false;
        activeStatus = "blocked";
        this.member = member;
        workspaceFailure = failure;
        name = nextName;
        state = nextState;
        stepBadge = stepShort = stepText = stepFraction = activityIcon = activityText = activityDetail = activityElapsed = null;
        activityTarget = null;
        elapsed = string.Empty;
        if (changed) OnPropertyChanged(string.Empty);
        else
        {
            OnPropertyChanged(nameof(TipText));
            OnPropertyChanged(nameof(AvatarConnectionText));
            OnPropertyChanged(nameof(AccessibleName));
        }
    }

    internal void RefreshMember(MemberViewModel member)
    {
        if (ReferenceEquals(this.member, member) && name == member.Name) return;
        this.member = member;
        name = member.Name;
        OnPropertyChanged(string.Empty);
    }

    internal void RefreshStoppedMember(MemberViewModel member)
    {
        RefreshMember(member);
    }

    /// <summary>A member pill without active execution or recorded plan: shows only real status (never invented).</summary>
    internal void ShowMember(MemberViewModel member)
    {
        var nextName = member.Name;
        var nextState = member.VisibleStatusText is { Length: > 0 } visible ? visible : member.ChatStatusText;
        var changed = !idle || workspaceBlocked || stopped || record || retrying || !ReferenceEquals(this.member, member)
            || name != nextName || state != nextState
            || stepBadge is not null || stepShort is not null || stepText is not null
            || activityIcon is not null || activityText is not null || activityDetail is not null
            || activityTarget is not null
            || elapsed.Length > 0;
        if (!changed) return;
        workspaceBlocked = false;
        idle = true;
        stopped = false;
        record = false;
        stoppedAt = null;
        retrying = false;
        this.member = member;
        name = nextName;
        state = nextState;
        stepBadge = stepShort = stepText = stepFraction = activityIcon = activityText = activityDetail = activityElapsed = null;
        activityTarget = null;
        elapsed = string.Empty;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>A record pill: "上次" (an earlier receiver instance / session) or "空闲", the step or task, and when it was recorded.</summary>
    internal void ShowRecord(MemberViewModel member, Overview.Work.WorkPlanViewModel plan, DateTimeOffset now)
    {
        var nextName = member.Name;
        var nextState = plan.IsLastKnown ? Loc.T("Chat.0073") : Loc.T("Usage.0030");
        var nextBadge = !plan.HasPlan ? null : plan.Current is { } current ? $"Step {current.Index} of {current.Total}" : plan.IsAllDone ? Loc.T("Ui.0063") : plan.ProgressText;
        var nextShort = plan.HasPlan && plan.Current is { } shortCurrent ? $"Step {shortCurrent.Index}" : null;
        var nextStepText = plan.CurrentTask?.Title ?? plan.Current?.Text ?? plan.UnplannedActivity?.Items.FirstOrDefault()?.Title;
        var nextElapsed = Overview.Work.WorkText.Clock(plan.UpdatedAt, now);
        var changed = workspaceBlocked || !stopped || !record || idle || retrying || !ReferenceEquals(this.member, member)
            || name != nextName || state != nextState
            || stepBadge != nextBadge || stepShort != nextShort || stepText != nextStepText
            || activityIcon is not null || activityText is not null || activityDetail is not null
            || activityTarget is not null;
        var ticked = elapsed != nextElapsed;
        workspaceBlocked = false;
        idle = false;
        stopped = true;
        record = true;
        recordIsLastKnown = plan.IsLastKnown;
        stoppedAt = plan.UpdatedAt;
        this.member = member;
        name = nextName;
        state = nextState;
        retrying = false;
        stepBadge = nextBadge;
        stepShort = nextShort;
        stepText = nextStepText;
        activityIcon = null;
        activityText = activityDetail = null;
        activityTarget = null;
        elapsed = nextElapsed;
        if (changed) OnPropertyChanged(string.Empty);
        else if (ticked)
        {
            OnPropertyChanged(nameof(ElapsedText));
            OnPropertyChanged(nameof(HasElapsed));
            OnPropertyChanged(nameof(TipText));
        }
    }

    /// <summary>
    /// Remembers which execution this pill represents while it is shown as working. A Thinking entry
    /// intentionally outlives ActiveTurn for three seconds; clearing the identity in that tail used to
    /// let any historical outcome match the new execution.
    /// </summary>
    internal void CaptureExecution(MemberViewModel? member, ReceiverActiveTurn? controlTurn, DateTimeOffset observedAt, bool wasWorking)
    {
        var receiver = member?.Receiver;
        if ((receiver?.ActiveTurn ?? controlTurn) is { } active)
        {
            if (executionId != active.ExecutionId || !string.Equals(executionActionId, active.ActionId, StringComparison.Ordinal))
            {
                executionId = active.ExecutionId;
                executionActionId = active.ActionId;
                executionObservedSince = active.StartedAt;
            }
            else
            {
                executionObservedSince ??= active.StartedAt;
            }
            return;
        }

        if (receiver?.TurnStop is { } stop && executionId is null && executionActionId is null)
        {
            executionId = stop.ExecutionId;
            executionActionId = stop.ActionId;
            executionObservedSince = stop.RequestedAt;
            return;
        }

        // No current identity (an old receiver, or the three-second Thinking tail after ActiveTurn
        // cleared): keep the last real execution. For an identity-less run, pin the first observation
        // so a receipt from before this round cannot be treated as its end.
        if (executionId is null && executionActionId is null && (!wasWorking || executionObservedSince is null))
            executionObservedSince = observedAt;
    }

    /// <summary>
    /// A live receiver's own end receipt for this execution: a matching outcome, a completed stop, or an
    /// explicit stopped report. Expiry, an unknown old-Hub projection and a branch switch are not ends.
    /// </summary>
    internal bool IsConfirmedEnd(MemberViewModel member)
    {
        var receiver = member.Receiver;
        if (receiver.IsStopped)
            return receiver.StoppedAt is not { } stoppedAt || executionObservedSince is not { } since || stoppedAt >= since;
        if (!receiver.IsLive || !receiver.HasReport || member.IsUnavailable) return false;
        if (receiver.LastOutcome is { } outcome && MatchesExecution(outcome.ActionId, null, outcome.At)) return true;
        if (receiver.TurnStop is { CompletedAt: { } completed } stop && MatchesExecution(stop.ActionId, stop.ExecutionId, completed)) return true;
        return false;
    }

    /// <summary>Greys the row: "已停止", the receiver's real end time where known, else the observation time.</summary>
    internal void Stop(MemberViewModel member, DateTimeOffset observedAt)
    {
        var at = EndTimeOf(member) ?? observedAt;
        workspaceBlocked = false;
        idle = false;
        stopped = true;
        record = false;
        stoppedAt = at;
        state = Loc.T("Chat.0083");
        retrying = false;
        stepBadge = stepShort = stepText = activityDetail = null;
        activityTarget = null;
        activityIcon = "Check";
        activityText = Loc.T("Chat.0084") + at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        OnPropertyChanged(string.Empty);
    }

    private DateTimeOffset? EndTimeOf(MemberViewModel member)
    {
        var receiver = member.Receiver;
        if (receiver.LastOutcome is { } outcome && MatchesExecution(outcome.ActionId, null, outcome.At)) return outcome.At;
        if (receiver.TurnStop is { CompletedAt: { } completed } stop && MatchesExecution(stop.ActionId, stop.ExecutionId, completed)) return completed;
        if (receiver.IsStopped && receiver.StoppedAt is { } stoppedAt &&
            (executionObservedSince is not { } since || stoppedAt >= since)) return stoppedAt;
        return null;
    }

    private bool MatchesExecution(string? actionId, Guid? execution, DateTimeOffset? at)
    {
        // A known action id must match. Old receivers can omit it; then the receipt time must still
        // belong to the execution observed by this row, never to an earlier turn.
        if (executionActionId is not null && actionId is not null &&
            !string.Equals(actionId, executionActionId, StringComparison.Ordinal)) return false;
        if (executionId is not null && execution is not null && execution != executionId) return false;
        if (executionObservedSince is { } since && at is { } time && time < since) return false;
        return executionActionId is not null || executionObservedSince is not null;
    }

    internal void Set(MemberViewModel? member, string name, string state, bool retrying, string? stepBadge, string? stepShort, string? stepText,
        string? activityIcon, string? activityText, string? activityDetail, string elapsed, string status = "thinking",
        ActivityLocateTarget? activityTarget = null, string? stepFraction = null, string? activityElapsed = null)
    {
        var changed = workspaceBlocked || idle || stopped || record || !ReferenceEquals(this.member, member) || this.name != name || this.state != state || this.retrying != retrying
            || this.activeStatus != status
            || this.stepBadge != stepBadge || this.stepShort != stepShort || this.stepText != stepText || this.stepFraction != stepFraction
            || this.activityIcon != activityIcon
            || this.activityText != activityText || this.activityDetail != activityDetail || this.activityTarget != activityTarget;
        workspaceBlocked = false;
        idle = false;
        stopped = false;
        record = false;
        recordIsLastKnown = false;
        activeStatus = status;
        stoppedAt = null;
        this.member = member;
        this.name = name;
        this.state = state;
        this.retrying = retrying;
        this.stepBadge = stepBadge;
        this.stepShort = stepShort;
        this.stepText = stepText;
        this.stepFraction = stepFraction;
        this.activityIcon = activityIcon;
        this.activityText = activityText;
        this.activityDetail = activityDetail;
        this.activityTarget = activityTarget;
        var ticked = this.elapsed != elapsed || this.activityElapsed != activityElapsed;
        this.elapsed = elapsed;
        this.activityElapsed = activityElapsed;
        if (changed) OnPropertyChanged(string.Empty);
        else if (ticked)
        {
            OnPropertyChanged(nameof(ElapsedText));
            OnPropertyChanged(nameof(HasElapsed));
            OnPropertyChanged(nameof(ShowsElapsedRow));
            OnPropertyChanged(nameof(ActivityElapsedText));
            OnPropertyChanged(nameof(HasActivityElapsed));
            OnPropertyChanged(nameof(TipText));
        }
    }

}
