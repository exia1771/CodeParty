using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Data;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Overview;

/// <summary>
/// The 全景 work panel. Watching drives the conversation's poller (only while this page is visible). A task row
/// opens the step flyout; it follows refreshes of the same step and closes when the scope changes, the native
/// session is replaced or the step disappears. The file list fills the rest of the panel height and stays
/// virtualized; at its ends the wheel scrolls the page instead.
/// </summary>
public partial class SessionWorkView : UserControl
{
    public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(
        nameof(Group), typeof(GroupViewModel), typeof(SessionWorkView));

    public GroupViewModel? Group
    {
        get => (GroupViewModel?)GetValue(GroupProperty);
        set => SetValue(GroupProperty, value);
    }

    public static readonly DependencyProperty ShowsPlansProperty = DependencyProperty.Register(
        nameof(ShowsPlans), typeof(bool), typeof(SessionWorkView), new PropertyMetadata(true));

    /// <summary>
    /// Lists the friends' work cards (task list, execution history, task history). Off in 全景, whose friends are the pills above the
    /// composer (2026-11-07 user); on in a pill's details window.
    /// </summary>
    public bool ShowsPlans
    {
        get => (bool)GetValue(ShowsPlansProperty);
        set => SetValue(ShowsPlansProperty, value);
    }

    public static readonly DependencyProperty CompactFilesTileProperty = DependencyProperty.Register(
        nameof(CompactFilesTile), typeof(bool), typeof(SessionWorkView), new PropertyMetadata(false, OnCompactFilesTileChanged));

    /// <summary>Show only changed files, with the file list scrolling within the height supplied by the host.</summary>
    public bool CompactFilesTile
    {
        get => (bool)GetValue(CompactFilesTileProperty);
        set => SetValue(CompactFilesTileProperty, value);
    }

    public static readonly DependencyProperty CompactFilesCollapsedProperty = DependencyProperty.Register(
        nameof(CompactFilesCollapsed), typeof(bool), typeof(SessionWorkView), new PropertyMetadata(false));

    public bool CompactFilesCollapsed
    {
        get => (bool)GetValue(CompactFilesCollapsedProperty);
        set => SetValue(CompactFilesCollapsedProperty, value);
    }

    private const double DefaultFilesHeight = 420;
    private const double MinFilesHeight = 196;
    private readonly DispatcherTimer clock;
    private ConversationWorkViewModel? watched;
    private (Guid AgentId, string SessionKey, string EntryId, Guid? Scope)? openKey;
    private Button? flyoutInvoker;
    private Window? activityWindow;
    /// <summary>
    /// Heights the user dragged per friend (card bottom edge or the boundary between steps and activity); null = automatic.
    /// Kept across refreshes and native sessions: the height is a preference for that friend's card, not for one session.
    /// </summary>
    private readonly Dictionary<Guid, (double? Plan, double? Activity)> sectionHeights = [];
    private const double DefaultPlanMax = 320, DefaultActivityMax = 340, MinPlan = 64, MinActivity = 120, MaxSection = 1600;
    /// <summary>Friends whose card shows only what is running now; kept across refreshes, scopes and session switches.</summary>
    private readonly HashSet<Guid> collapsed = [];
    private DateTime flyoutClosedAt;
    private (Guid, string, string)? closedKey;
    private bool stepFollow = true;
    private bool stepAutoScroll;
    private ScrollViewer? page;

    public SessionWorkView()
    {
        InitializeComponent();
        clock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (_, _) => Tick();
        PlanCards.IsVisibleChanged += (_, _) => UpdateClock();
        DataContextChanged += (_, args) =>
        {
            activityWindow?.Close();
            if (args.OldValue is ConversationWorkViewModel old)
            {
                old.Changed -= OnWorkChanged;
                old.SetWatched(this, false);
            }
            CloseFlyout(restoreFocus: false);
            CloseHistory(restoreFocus: false);
            watched = args.NewValue as ConversationWorkViewModel;
            if (watched is not null) watched.Changed += OnWorkChanged;
            UpdateWatch();
            UpdateClock();
        };
        IsVisibleChanged += (_, _) =>
        {
            UpdateWatch();
            if (!IsVisible)
            {
                CloseFlyout(restoreFocus: false);
                CloseHistory(restoreFocus: false);
            }
            UpdateClock();
        };
        Loaded += (_, _) =>
        {
            if (page is not null) page.SizeChanged -= OnPageSizeChanged;
            page = Ancestor<ScrollViewer>(this);
            if (page is not null) page.SizeChanged += OnPageSizeChanged;
            UpdateWatch();
            UpdateClock();
        };
        Unloaded += (_, _) =>
        {
            watched?.SetWatched(this, false);
            CloseFlyout(restoreFocus: false);
            CloseHistory(restoreFocus: false);
            activityWindow?.Close();
            clock.Stop();
        };
        LayoutUpdated += (_, _) => FitFiles();
    }

    public bool IsFlyoutOpen => StepFlyout.IsOpen;

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args) => FitFiles();

    private void UpdateWatch() => watched?.SetWatched(this, IsLoaded && (IsVisible || activityWindow is not null));

    private void UpdateClock()
    {
        var inlineLive = IsVisible && (StepFlyout.IsOpen || PlanCards.IsVisible && watched?.Plans.Any(plan => plan.UnplannedActivity?.HasRunningActivity == true) == true);
        if (!IsLoaded || (!inlineLive && activityWindow is null))
        {
            clock.Stop();
            return;
        }
        if (clock.IsEnabled) return;
        Tick();
        clock.Start();
    }

    private void Tick()
    {
        if (!IsLoaded || (!IsVisible && activityWindow is null))
        {
            clock.Stop();
            return;
        }
        var now = DateTimeOffset.UtcNow;
        if (watched is { } work)
            foreach (var plan in work.Plans)
                if (plan.UnplannedActivity is { } activity)
                    foreach (var item in activity.Items)
                        if (item.IsRunning) item.Tick(now);
        if (StepFlyout.IsOpen) TickFlyout(now);
    }

    #region Step flyout

    private void OnEntryClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: WorkPlanEntryViewModel entry } row) return;
        var key = (entry.Owner.AgentId, entry.SessionKey, entry.Id);
        // StaysOpen=False closes on the same press that clicks the row again: treat it as a toggle.
        if (StepFlyout.IsOpen && openKey is { } open && (open.AgentId, open.SessionKey, open.EntryId) == key
            || closedKey == key && (DateTime.UtcNow - flyoutClosedAt).TotalMilliseconds < 300)
        {
            CloseFlyout(restoreFocus: true);
            closedKey = null;
            return;
        }
        OpenFlyout(entry, row);
    }

    /// <summary>Opens the timeline of one step next to its row (also used by checks).</summary>
    public void OpenFlyout(WorkPlanEntryViewModel entry, Button? row = null)
    {
        row ??= FindRow(entry.Owner.AgentId, entry.SessionKey, entry.Id);
        CloseHistory(restoreFocus: false);
        flyoutInvoker = row;
        openKey = (entry.Owner.AgentId, entry.SessionKey, entry.Id, watched?.Scope);
        stepFollow = true;
        stepAutoScroll = false;
        ShowEntry(entry);
        PlaceFlyout(row);
        StepFlyout.IsOpen = true;
        Motion.Pop(FlyoutRoot);
        UpdateClock();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FollowStepToEnd);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FlyoutClose.Focus());
    }

    /// <summary>The step's activity list: oldest first, so the newest activity is at the bottom.</summary>
    internal ScrollViewer? StepScrollViewer => StepItems.Template?.FindName("StepScroll", StepItems) as ScrollViewer;

    /// <summary>
    /// 2026-12-10 Exia C14: an opened step lands on its newest activity and keeps following new rows while the reader is at the
    /// bottom. Scrolling up to read history stops following; scrolling back to the bottom resumes it. No extra button.
    /// </summary>
    private void OnStepScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        // Expanded command/text panes have their own scroll viewers; only the step list changes its follow state.
        if (sender is not ScrollViewer scroll || !ReferenceEquals(args.OriginalSource, scroll)) return;
        if (args.ExtentHeightChange == 0 && args.VerticalChange == 0 && args.ViewportHeightChange == 0) return;
        if (stepAutoScroll)
        {
            // Our own jump to the end; virtualized rows may re-estimate the extent, which the next change follows again.
            stepAutoScroll = false;
            if (args.VerticalChange != 0) return;
        }
        if (args.VerticalChange == 0)
        {
            if (stepFollow) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FollowStepToEnd);
            return;
        }
        stepFollow = scroll.ScrollableHeight <= 0 || scroll.VerticalOffset >= scroll.ScrollableHeight - 2;
    }

    private void FollowStepToEnd()
    {
        if (!StepFlyout.IsOpen || !stepFollow || StepScrollViewer is not { } scroll) return;
        scroll.UpdateLayout();
        if (scroll.ScrollableHeight - scroll.VerticalOffset <= 0.5) return;
        stepAutoScroll = true;
        scroll.ScrollToEnd();
    }

    private void ShowEntry(WorkPlanEntryViewModel entry)
    {
        FlyoutRoot.DataContext = entry;
        FlyoutHero.SetResourceReference(Border.BackgroundProperty,
            entry.IsActive ? "Brush.Hero.Accent" : entry.IsLastActive ? "Brush.Hero.Warning" : "Brush.Hero.Neutral");
        TickFlyout(DateTimeOffset.UtcNow);
    }

    private void PlaceFlyout(Button? row)
    {
        var y = 0d;
        if (row is { IsVisible: true } && row.IsDescendantOf(this))
            y = row.TranslatePoint(new Point(0, 0), this).Y - 18;
        // Keep the flyout's top near its row but inside the panel's span.
        StepFlyout.VerticalOffset = Math.Max(-10, y);
        StepFlyout.HorizontalOffset = 6;
    }

    private void TickFlyout(DateTimeOffset now)
    {
        if (FlyoutRoot.DataContext is not WorkPlanEntryViewModel entry) return;
        FlyoutTimes.Text = entry.StartedAt is { } started
            ? WorkText.Clock(started, now) + (entry.CompletedAt is { } completed ? " → " + WorkText.Clock(completed, now) : " → …")
            : Loc.T("Work.0226");
        FlyoutElapsed.Text = entry.ElapsedText(now);
        foreach (var item in entry.Items) item.Tick(now);
    }

    private void OnWorkChanged(WorkChange change)
    {
        RefreshActivityWindow(change);
        // Cards are kept across refreshes (StableItems); their sections follow the new data in the same pass.
        if (PlanCards.IsVisible) UpdateWorkSectionLayouts();
        UpdateClock();
        RefreshHistory(change);
        if (!StepFlyout.IsOpen || openKey is not { } key || watched is null) return;
        // Stale: another scope, a cleared or replaced native session, or the step is gone.
        var entry = change.ScopeChanged || change.Cleared || key.Scope != watched.Scope ? null : watched.FindEntry(key.AgentId, key.SessionKey, key.EntryId);
        if (entry is null)
        {
            CloseFlyout(restoreFocus: false);
            return;
        }
        ShowEntry(entry);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!StepFlyout.IsOpen || openKey != key) return;
            flyoutInvoker = FindRow(key.AgentId, key.SessionKey, key.EntryId);
            PlaceFlyout(flyoutInvoker);
        });
    }

    private void OnFlyoutKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        CloseFlyout(restoreFocus: true);
        args.Handled = true;
    }

    private void OnFlyoutCloseClick(object sender, RoutedEventArgs args) => CloseFlyout(restoreFocus: true);

    private void OnFlyoutClosed(object? sender, EventArgs args)
    {
        UpdateClock();
        flyoutClosedAt = DateTime.UtcNow;
        closedKey = openKey is { } key ? (key.AgentId, key.SessionKey, key.EntryId) : null;
        openKey = null;
    }

    public void CloseFlyout(bool restoreFocus)
    {
        if (!StepFlyout.IsOpen)
        {
            openKey = null;
            return;
        }
        StepFlyout.IsOpen = false;
        if (restoreFocus && flyoutInvoker is { IsVisible: true } row) row.Focus();
    }

    /// <summary>The row on screen for a step: a folded card shows it as its single current row, the full list stays hidden.</summary>
    private Button? FindRow(Guid agentId, string sessionKey, string entryId) => Descendants<Button>(PlanCards)
        .Where(button => button.DataContext is WorkPlanEntryViewModel entry
            && entry.Owner.AgentId == agentId && entry.SessionKey == sessionKey && entry.Id == entryId)
        .OrderByDescending(button => button.IsVisible).FirstOrDefault();

    #endregion

    #region Unplanned activity

    private void OnOpenActivityWindow(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: WorkPlanEntryViewModel entry }) return;
        if (activityWindow is null)
        {
            var owner = Window.GetWindow(this);
            var window = new Window
            {
                Width = 480, Height = 580, MinWidth = 320, MinHeight = 290, Padding = new Thickness(8, 6, 10, 8),
                Owner = owner, ShowInTaskbar = true, ShowActivated = owner?.ShowActivated ?? true,
                WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
                ContentTemplate = (DataTemplate)FindResource("UnplannedTimelineTemplate"),
                Content = entry,
                Title = entry.Owner.Name + Loc.T("Work.0227")
            };
            HubWindowChrome.EnableEscapeClose(window);
            window.SetResourceReference(BackgroundProperty, "Brush.Surface.ReadingSolid");
            window.SetResourceReference(ForegroundProperty, "Brush.Text");
            window.SetResourceReference(FontFamilyProperty, "Font.Ui");
            window.Closed += (_, _) =>
            {
                activityWindow = null;
                UpdateWorkSectionLayouts();
                UpdateWatch();
                UpdateClock();
            };
            activityWindow = window;
            window.Show();
        }
        else
        {
            activityWindow.Content = entry;
            activityWindow.Title = entry.Owner.Name + Loc.T("Work.0227");
            if (activityWindow.WindowState == WindowState.Minimized) activityWindow.WindowState = WindowState.Normal;
            activityWindow.Activate();
        }
        UpdateWorkSectionLayouts();
        UpdateWatch();
        UpdateClock();
    }

    private void RefreshActivityWindow(WorkChange change)
    {
        if (activityWindow is not { Content: WorkPlanEntryViewModel entry } window) return;
        var current = change.Cleared ? null : watched?.FindEntry(entry.Owner.AgentId, entry.SessionKey, entry.Id);
        if (current is null) window.Close();
        else window.Content = current;
    }

    private void OnWorkSectionsLoaded(object sender, RoutedEventArgs args) => UpdateWorkSectionLayout((Grid)sender);

    /// <summary>
    /// A card's layout (fold, detached timeline, dragged heights) is set when its data arrives, i.e. during layout and before the
    /// first render; at Loaded the default layout would already have been drawn once (Render runs before Loaded) and flash.
    /// </summary>
    private void OnWorkSectionsDataContextChanged(object sender, DependencyPropertyChangedEventArgs args) => UpdateWorkSectionLayout((Grid)sender);

    private void UpdateWorkSectionLayouts()
    {
        foreach (var grid in Descendants<Grid>(PlanCards).Where(grid => grid.Name == "WorkSections"))
            UpdateWorkSectionLayout(grid);
    }

    private void UpdateWorkSectionLayout(Grid grid)
    {
        if (grid.DataContext is not WorkPlanViewModel plan) return;
        var detached = activityWindow?.Content is WorkPlanEntryViewModel activity
            && activity.Owner.AgentId == plan.Owner.AgentId && activity.SessionKey == plan.SessionKey;
        var compact = plan.CanCollapse && collapsed.Contains(plan.Owner.AgentId);
        var inline = plan.HasUnplannedActivity && !detached && !compact;
        var divider = (Thumb)grid.FindName("WorkSectionDivider");
        var timeline = (ContentControl)grid.FindName("InlineUnplannedTimeline");
        var steps = (ScrollViewer)grid.FindName("PlanEntriesScroll");
        ApplyCompact(grid, plan, compact, detached);
        steps.SetCurrentValue(VisibilityProperty, plan.HasPlan && !compact ? Visibility.Visible : Visibility.Collapsed);
        var showsSteps = plan.HasPlan && !compact;
        var canResize = showsSteps && inline;
        timeline.Visibility = inline ? Visibility.Visible : Visibility.Collapsed;
        divider.Visibility = canResize ? Visibility.Visible : Visibility.Collapsed;
        ((Thumb)grid.FindName("CardResizeGrip")).Visibility = showsSteps || inline ? Visibility.Visible : Visibility.Collapsed;
        var size = sectionHeights.GetValueOrDefault(plan.Owner.AgentId);
        Apply(steps, size.Plan, DefaultPlanMax);
        Apply(timeline, size.Activity, DefaultActivityMax);

        static void Apply(FrameworkElement section, double? height, double automaticMax)
        {
            section.Height = height ?? double.NaN;
            section.MaxHeight = height is null ? automaticMax : double.PositiveInfinity;
        }
    }

    /// <summary>The card's bottom edge: resizes the lowest visible section (activity when shown inline, else the steps).</summary>
    private void OnCardResizeDragDelta(object sender, DragDeltaEventArgs args)
    {
        if (sender is not Thumb { Parent: Grid { DataContext: WorkPlanViewModel plan } grid, IsVisible: true }) return;
        var steps = (ScrollViewer)grid.FindName("PlanEntriesScroll");
        var timeline = (ContentControl)grid.FindName("InlineUnplannedTimeline");
        var size = sectionHeights.GetValueOrDefault(plan.Owner.AgentId);
        if (timeline.IsVisible)
        {
            size.Activity = Math.Clamp(timeline.ActualHeight + args.VerticalChange, MinActivity, MaxSection);
            if (steps.IsVisible) size.Plan ??= steps.ActualHeight;
        }
        else if (steps.IsVisible)
            size.Plan = Math.Clamp(steps.ActualHeight + args.VerticalChange, MinPlan, MaxSection);
        else return;
        sectionHeights[plan.Owner.AgentId] = size;
        UpdateWorkSectionLayout(grid);
    }

    /// <summary>Double-click on the card's edge: back to the automatic heights.</summary>
    private void OnCardResizeReset(object sender, MouseButtonEventArgs args)
    {
        if (sender is not Thumb { Parent: Grid { DataContext: WorkPlanViewModel plan } grid }) return;
        sectionHeights.Remove(plan.Owner.AgentId);
        UpdateWorkSectionLayout(grid);
        args.Handled = true;
    }

    /// <summary>Resets one friend's card to automatic heights (also used by checks).</summary>
    public void ResetCardHeight(Guid agentId)
    {
        sectionHeights.Remove(agentId);
        UpdateWorkSectionLayouts();
    }

    /// <summary>
    /// “只看当前”（2026-11-07 user）: the card keeps its header, current task, Step N of M and track, plus the step in progress
    /// or the operation still running; the step list, the activity timeline and the history entry fold away.
    /// </summary>
    private void ApplyCompact(Grid grid, WorkPlanViewModel plan, bool compact, bool detached)
    {
        var toggle = (ToggleButton)grid.FindName("CollapseToggle");
        var current = (ContentControl)grid.FindName("CurrentOnly");
        var history = (Border)grid.FindName("HistoryRow");
        toggle.IsChecked = compact;
        var name = compact ? Loc.T("Work.0228") : Loc.T("Work.0195");
        toggle.ToolTip = name;
        AutomationProperties.SetName(toggle, name);
        // Content only while folded, so the expanded card has a single copy of every named element.
        current.Content = compact ? plan.Current : null;
        current.Visibility = compact && plan.Current is not null ? Visibility.Visible : Visibility.Collapsed;
        history.SetCurrentValue(VisibilityProperty, plan.HasHistory && !compact ? Visibility.Visible : Visibility.Collapsed);
    }

    private void OnCollapseClick(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton { DataContext: WorkPlanViewModel plan } toggle) return;
        if (!collapsed.Remove(plan.Owner.AgentId)) collapsed.Add(plan.Owner.AgentId);
        CloseFlyout(restoreFocus: false);
        if (toggle.FindName("WorkSections") is Grid grid) UpdateWorkSectionLayout(grid);
        toggle.Focus();
    }

    /// <summary>Folds or unfolds one friend's card (also used by checks).</summary>
    public void SetCollapsed(Guid agentId, bool value)
    {
        if (value) collapsed.Add(agentId);
        else collapsed.Remove(agentId);
        UpdateWorkSectionLayouts();
    }

    public bool IsCollapsed(Guid agentId) => collapsed.Contains(agentId);

    private void OnWorkSectionDragDelta(object sender, DragDeltaEventArgs args)
    {
        if (sender is not Thumb { Parent: Grid { DataContext: WorkPlanViewModel plan } grid, IsVisible: true }) return;
        var steps = (ScrollViewer)grid.FindName("PlanEntriesScroll");
        var timeline = (ContentControl)grid.FindName("InlineUnplannedTimeline");
        var delta = Math.Clamp(args.VerticalChange, Math.Min(MinPlan, steps.ActualHeight) - steps.ActualHeight,
            timeline.ActualHeight - Math.Min(160, timeline.ActualHeight));
        sectionHeights[plan.Owner.AgentId] = (steps.ActualHeight + delta, timeline.ActualHeight - delta);
        UpdateWorkSectionLayout(grid);
    }

    #endregion

    #region Task history flyout

    private Guid? historyAgent;
    private Button? historyInvoker;

    public bool IsHistoryOpen => HistoryFlyout.IsOpen;

    private void OnHistoryClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: WorkPlanViewModel plan } button) return;
        if (HistoryFlyout.IsOpen && historyAgent == plan.Owner.AgentId)
        {
            CloseHistory(restoreFocus: true);
            return;
        }
        OpenHistory(plan, button);
    }

    /// <summary>Opens one friend's task history next to the panel (also used by checks).</summary>
    public void OpenHistory(WorkPlanViewModel plan, Button? invoker = null)
    {
        CloseFlyout(restoreFocus: false);
        historyAgent = plan.Owner.AgentId;
        historyInvoker = invoker;
        HistoryRoot.DataContext = plan;
        var y = invoker is { IsVisible: true } && invoker.IsDescendantOf(this) ? invoker.TranslatePoint(new Point(0, 0), this).Y - 120 : 0;
        HistoryFlyout.VerticalOffset = Math.Max(-10, y);
        HistoryFlyout.HorizontalOffset = 6;
        HistoryFlyout.IsOpen = true;
        Motion.Pop(HistoryRoot);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => HistoryClose.Focus());
    }

    /// <summary>Follows refreshes of the same friend; an unchanged history keeps its rows (expansion, scroll) as they are.</summary>
    private void RefreshHistory(WorkChange change)
    {
        if (!HistoryFlyout.IsOpen || historyAgent is not { } agentId || watched is null) return;
        var next = change.Cleared ? null : watched.FindPlan(agentId);
        if (next is null || !next.HasHistory)
        {
            CloseHistory(restoreFocus: false);
            return;
        }
        if (HistoryRoot.DataContext is not WorkPlanViewModel shown) return;
        if (SameHistory(shown, next)) return;
        var expanded = shown.History.Where(task => task.IsExpanded).Select(task => task.TaskId).ToHashSet();
        foreach (var task in next.History) task.IsExpanded = expanded.Contains(task.TaskId);
        HistoryRoot.DataContext = next;
    }

    private static bool SameHistory(WorkPlanViewModel before, WorkPlanViewModel after) =>
        before.Owner.Name == after.Owner.Name && before.History.Count == after.History.Count &&
        before.History.Zip(after.History).All(pair => pair.First.TaskId == pair.Second.TaskId && pair.First.Status == pair.Second.Status &&
            pair.First.Title == pair.Second.Title && pair.First.StepsText == pair.Second.StepsText &&
            pair.First.IsPreviousSession == pair.Second.IsPreviousSession && pair.First.TimeText == pair.Second.TimeText);

    private void OnHistoryKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        CloseHistory(restoreFocus: true);
        args.Handled = true;
    }

    private void OnHistoryCloseClick(object sender, RoutedEventArgs args) => CloseHistory(restoreFocus: true);

    private void OnHistoryClosed(object? sender, EventArgs args) => historyAgent = null;

    public void CloseHistory(bool restoreFocus)
    {
        if (!HistoryFlyout.IsOpen)
        {
            historyAgent = null;
            return;
        }
        HistoryFlyout.IsOpen = false;
        if (restoreFocus)
        {
            var invoker = historyInvoker is { IsVisible: true } ? historyInvoker : Descendants<Button>(PlanCards)
                .FirstOrDefault(button => button.Name == "HistoryButton" && button.DataContext is WorkPlanViewModel plan && plan.Owner.AgentId == historyAgent);
            invoker?.Focus();
        }
    }

    #endregion

    #region Files list

    private static void OnCompactFilesTileChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not SessionWorkView { FilesList: { } files } view) return;
        files.MaxHeight = view.CompactFilesTile ? double.PositiveInfinity : DefaultFilesHeight;
        view.FitFiles();
    }

    /// <summary>Lets the virtualized list fill the page below everything else, never shorter than a few rows.</summary>
    private void FitFiles()
    {
        if (CompactFilesTile || page?.Content is not UIElement content || !FilesList.IsVisible) return;
        var top = FilesList.TranslatePoint(new Point(0, 0), content).Y;
        var bottom = FilesCard.Margin.Bottom + 8 + 2 + (TruncatedNote.IsVisible ? TruncatedNote.ActualHeight + 6 : 0);
        var height = Math.Max(MinFilesHeight, page.ViewportHeight - top - bottom - 4);
        if (Math.Abs(FilesList.MaxHeight - height) > 0.5) FilesList.MaxHeight = height;
    }

    /// <summary>
    /// Inner lists (steps, execution history, changed files): a list that can scroll keeps the wheel, also at its ends and
    /// over the text inside its rows, so the page never moves underneath (2026-11-07 user: “执行历史里的滚动现在不能锁定在这个容器里，
    /// 现在会滚到外面去”“改动文件所在的容器滚动条也是”). A list too short to scroll passes the wheel to the page, so the
    /// page is never stuck under a small card. A timeline popped out into its own window keeps its normal wheel.
    /// </summary>
    private void OnInnerWheel(object sender, MouseWheelEventArgs args)
    {
        if ((page is null && !CompactFilesTile) || sender is not Visual source || !source.IsDescendantOf(this)) return;
        var inner = source as ScrollViewer ?? Descendants<ScrollViewer>(source).FirstOrDefault();
        if (inner is null) return;
        if (inner.ScrollableHeight > 0.5)
        {
            args.Handled = true;
            inner.ScrollToVerticalOffset(Math.Clamp(inner.VerticalOffset - args.Delta / 120d * WheelStep, 0, inner.ScrollableHeight));
            return;
        }
        if (CompactFilesTile || page is null) return;
        args.Handled = true;
        page.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta) { RoutedEvent = MouseWheelEvent, Source = page });
    }

    /// <summary>Pixels per wheel notch inside the inner lists (all use pixel scrolling).</summary>
    private static double WheelStep => Math.Max(1, SystemParameters.WheelScrollLines) * 16;

    private void OnFileDoubleClick(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton == MouseButton.Left && sender is ListBoxItem { DataContext: WorkFileViewModel file }
            && LocalFilePath(file) is { } path && WorkspaceIndex.OpenWithDefaultApp(path))
            args.Handled = true;
    }

    private void OnFileMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is ContextMenu menu && menu.Items[0] is MenuItem reveal)
            reveal.IsEnabled = menu.PlacementTarget is ListBoxItem { DataContext: WorkFileViewModel file } && LocalFilePath(file) is not null;
    }

    private void OnRevealFile(object sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { DataContext: WorkFileViewModel file } && LocalFilePath(file) is { } path)
            WorkspaceIndex.RevealInExplorer(path);
    }

    private void OnCopyPath(object sender, RoutedEventArgs args)
    {
        if (sender is MenuItem { DataContext: WorkFileViewModel file }) ClipboardText.TrySet(file.Path);
    }

    private string? LocalFilePath(WorkFileViewModel file)
    {
        if (file.IsLastKnown || file.IsDeleted || Group is not { } group)
            return null;

        var workspace = group.Branches is { IsSupported: true } branches
            ? branches.ActivityMembers.FirstOrDefault(member => member.AgentId == file.Owner.AgentId)?.Workspace
            : group.WorkspaceSessions?.Members.FirstOrDefault(member => member.AgentId == file.Owner.AgentId)?.Workspace;
        var report = workspace is { State: "ready" } ? workspace.Applied : null;
        var folder = ReceiverWorkspacePaths.LocalPath(report);
        if (folder is null && group.WorkspaceSessions?.HasMembers != true) folder = group.ResourceFolder;
        if (folder is null || !Path.IsPathFullyQualified(WorkspaceIndex.MapWslPath(folder))) return null;

        var path = WorkspaceIndex.MapWslPath(file.Path);
        if (path.StartsWith('/') && report?.PathKind == "wsl")
            path = ReceiverWorkspacePaths.LocalPath(report with { ActualPath = path }) ?? path;
        if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)) return null;
        return WorkspaceIndex.For(folder)?.FileExists(path, out var fullPath) == true ? fullPath : null;
    }

    #endregion

    private static T? Ancestor<T>(DependencyObject start) where T : DependencyObject
    {
        for (var current = VisualTreeHelper.GetParent(start); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T found) return found;
        }
        return null;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
}
