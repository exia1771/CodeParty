using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Floating or standalone member/activity panel: displays every conversation member with live progress or honest
/// idle/unknown status, profile navigation (<c>OverflowWho</c>), execution details, stop/continue toggle, member
/// context menu with session restart feedback (<c>SessionFeedback</c>), group invite (<c>InviteButton</c>), and
/// in-card slide transition between 「全部成员」 and 「后台任务」 (honoring reduced motion, member card theme,
/// task filter, and search reveal).
/// </summary>
public partial class ActivityOverflowView : UserControl, IBackgroundTasksViewer
{
    public static readonly DependencyProperty HostProperty = DependencyProperty.Register(
        nameof(Host), typeof(IChatHost), typeof(ActivityOverflowView),
        new PropertyMetadata(null, OnSourceDependencyChanged));

    public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(
        nameof(Group), typeof(GroupViewModel), typeof(ActivityOverflowView),
        new PropertyMetadata(null, OnSourceDependencyChanged));

    public static readonly DependencyProperty LayoutProperty = DependencyProperty.Register(
        nameof(Layout), typeof(ActivityBarLayout), typeof(ActivityOverflowView),
        new PropertyMetadata(null, OnSourceDependencyChanged));

    public static readonly DependencyProperty EffectiveHostProperty = DependencyProperty.Register(
        nameof(EffectiveHost), typeof(object), typeof(ActivityOverflowView), new PropertyMetadata(null));

    public static readonly DependencyProperty EffectiveGroupProperty = DependencyProperty.Register(
        nameof(EffectiveGroup), typeof(GroupViewModel), typeof(ActivityOverflowView), new PropertyMetadata(null));

    public static readonly DependencyProperty EffectiveShowsGroupToolsProperty = DependencyProperty.Register(
        nameof(EffectiveShowsGroupTools), typeof(bool), typeof(ActivityOverflowView), new PropertyMetadata(false));

    public static readonly DependencyProperty EffectiveShowsDecisionToolProperty = DependencyProperty.Register(
        nameof(EffectiveShowsDecisionTool), typeof(bool), typeof(ActivityOverflowView), new PropertyMetadata(false));

    public static readonly DependencyProperty MemberRowsProperty = DependencyProperty.Register(
        nameof(MemberRows), typeof(IEnumerable), typeof(ActivityOverflowView), new PropertyMetadata(null));

    public static readonly DependencyProperty HeadingTextProperty = DependencyProperty.Register(
        nameof(HeadingText), typeof(string), typeof(ActivityOverflowView), new PropertyMetadata(Loc.T("Chat.0522")));

    public static readonly DependencyProperty MemberProfileCommandProperty = DependencyProperty.Register(
        nameof(MemberProfileCommand), typeof(ICommand), typeof(ActivityOverflowView), new PropertyMetadata(null));

    /// <summary>
    /// True when the view fills a window / panel instead of sizing itself as a popup card: no fixed 364-DIP width,
    /// no 360-DIP list cap, and the list takes the remaining height. The “+N” window sets this; the popup and the
    /// embedded Overview host leave it false so their existing footprint is unchanged.
    /// </summary>
    public static readonly DependencyProperty FillsHostProperty = DependencyProperty.Register(
        nameof(FillsHost), typeof(bool), typeof(ActivityOverflowView),
        new PropertyMetadata(false, (target, _) => ((ActivityOverflowView)target).ApplyHostMode()));

    /// <summary>
    /// Shows the header's close button (default). Embedded views can opt out; overview tiles keep their own close button
    /// but use ConfigureOverviewTile to let Tab continue into the chat.
    /// </summary>
    public static readonly DependencyProperty ShowsCloseProperty = DependencyProperty.Register(
        nameof(ShowsClose), typeof(bool), typeof(ActivityOverflowView), new PropertyMetadata(true, (target, args) =>
        {
            var root = ((ActivityOverflowView)target).OverflowRoot;
            var embedded = !(bool)args.NewValue;
            KeyboardNavigation.SetTabNavigation(root, embedded ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.Cycle);
            KeyboardNavigation.SetDirectionalNavigation(root, embedded ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.Contained);
        }));

    private INotifyPropertyChanged? observedHost;
    private INotifyPropertyChanged? observedLayout;
    private INotifyPropertyChanged? observedGroup;
    private INotifyCollectionChanged? observedRows;
    private BackgroundTasksViewModel? observedBackground;
    private bool hostBackgroundAttached;
    private bool isShowingBackgroundTasks;
    private int transitionGeneration;
    private readonly DispatcherTimer backgroundClock;
    private bool dragging;
    private Point dragOrigin;
    private FrameworkElement? dragHeader;
    private DispatcherTimer? profileTimer;
    private ICommand? profileClickCommand;
    private ICommand? popOutMemberCommand;

    public ActivityOverflowView()
    {
        InitializeComponent();
        backgroundClock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        backgroundClock.Tick += (_, _) => observedBackground?.Tick(DateTimeOffset.UtcNow);
        HookHeaderDrag(OverflowHeader);
        HookHeaderDrag(BackgroundTasksView.HeaderBar);
        BackgroundTasksView.BackRequested += () => ShowMembers(restoreFocus: true);
        BackgroundTasksView.CloseRequested += () => { CancelPendingProfile(); CloseRequested?.Invoke(); };
        BackgroundTasksView.SubagentRequested += OnSubagentRequested;
        BackgroundTasksView.CommandRequested += OnCommandRequested;
        DataContextChanged += (_, _) => SyncContext();
        Loaded += (_, _) =>
        {
            AppLocalization.Current.LanguageChanged += OnLanguageChanged;
            SyncContext();
            SyncBackgroundAttachment();
        };
        Unloaded += (_, _) =>
        {
            AppLocalization.Current.LanguageChanged -= OnLanguageChanged;
            CancelPendingProfile();
            ShowMembers(restoreFocus: false, animate: false);
            if (!hostBackgroundAttached) DetachBackgroundViewer();
            DetachObservers();
        };
        IsVisibleChanged += (_, _) => OnViewVisibilityChanged();
    }

    private void OnLanguageChanged(object? sender, EventArgs args) => SyncContext();

    public IChatHost? Host
    {
        get => (IChatHost?)GetValue(HostProperty);
        set => SetValue(HostProperty, value);
    }

    public GroupViewModel? Group
    {
        get => (GroupViewModel?)GetValue(GroupProperty);
        set => SetValue(GroupProperty, value);
    }

    public ActivityBarLayout? Layout
    {
        get => (ActivityBarLayout?)GetValue(LayoutProperty);
        set => SetValue(LayoutProperty, value);
    }

    public object? EffectiveHost
    {
        get => GetValue(EffectiveHostProperty);
        private set => SetValue(EffectiveHostProperty, value);
    }

    public GroupViewModel? EffectiveGroup
    {
        get => (GroupViewModel?)GetValue(EffectiveGroupProperty);
        private set => SetValue(EffectiveGroupProperty, value);
    }

    public bool EffectiveShowsGroupTools
    {
        get => (bool)GetValue(EffectiveShowsGroupToolsProperty);
        private set => SetValue(EffectiveShowsGroupToolsProperty, value);
    }

    public bool EffectiveShowsDecisionTool
    {
        get => (bool)GetValue(EffectiveShowsDecisionToolProperty);
        private set => SetValue(EffectiveShowsDecisionToolProperty, value);
    }

    public IEnumerable? MemberRows
    {
        get => (IEnumerable?)GetValue(MemberRowsProperty);
        private set => SetValue(MemberRowsProperty, value);
    }

    public string HeadingText
    {
        get => (string)GetValue(HeadingTextProperty);
        private set => SetValue(HeadingTextProperty, value);
    }

    public ICommand? MemberProfileCommand
    {
        get => (ICommand?)GetValue(MemberProfileCommandProperty);
        private set => SetValue(MemberProfileCommandProperty, value);
    }

    public bool FillsHost
    {
        get => (bool)GetValue(FillsHostProperty);
        set => SetValue(FillsHostProperty, value);
    }

    public bool ShowsClose
    {
        get => (bool)GetValue(ShowsCloseProperty);
        set => SetValue(ShowsCloseProperty, value);
    }

    /// <summary>
    /// While true, opening a profile / invite / popped-out chat leaves this view (and therefore its window) open.
    /// The non-modal “+N” window sets this and lets its child controls handle Escape.
    /// </summary>
    public bool KeepOpenOnNavigation { get; set; }

    internal void ConfigureOverviewTile()
    {
        KeyboardNavigation.SetTabNavigation(OverflowRoot, KeyboardNavigationMode.Continue);
        KeyboardNavigation.SetDirectionalNavigation(OverflowRoot, KeyboardNavigationMode.Continue);
        OverflowMinimize.Visibility = Visibility.Collapsed;
        BackgroundTasksView.ShowsMinimize = false;
        OverflowClose.ToolTip = Loc.T("Chat.0527");
        System.Windows.Automation.AutomationProperties.SetName(OverflowClose, Loc.T("Chat.0527"));
    }

    public ICommand ProfileClickCommand => profileClickCommand ??= new Mvvm.RelayCommand(QueueProfile,
        member => MemberProfileCommand?.CanExecute(member) == true);

    public ICommand PopOutMemberCommand => popOutMemberCommand ??= new Mvvm.RelayCommand(member =>
    {
        CancelPendingProfile();
        if (ResolvePopOutCommand() is { } command && command.CanExecute(member))
        {
            command.Execute(member);
            if (!KeepOpenOnNavigation) CloseRequested?.Invoke();
        }
    }, member => ResolvePopOutCommand()?.CanExecute(member) == true);

    /// <summary>
    /// Host window owning this member tile, used to determine reveal priority and window ownership even if
    /// the floating tiles overlay started collapsed.
    /// </summary>
    public Window? FallbackHostWindow { get; set; }

    /// <summary>
    /// Callback invoked when a search hit reveals a background task while the floating tiles overlay is hidden,
    /// so the host shows the member tile first before switching in-card to 「后台任务」.
    /// </summary>
    public Action? EnsureHostVisible { get; set; }

    /// <summary>
    /// Conversation-scoped jump-by-ID callback forwarded to <see cref="SubagentActivityWindow"/> for confirmed
    /// <c>MessageId</c> receipts inside subagent operation history.
    /// </summary>
    public Func<GroupViewModel, Guid, CancellationToken, Task>? NavigateToMessage { get; set; }

    /// <summary>True while this card is displaying the in-card 「后台任务」 page.</summary>
    public bool IsShowingBackgroundTasks => isShowingBackgroundTasks;

    /// <summary>Whether the most recent 「全部成员 ↔ 后台任务」 transition played a slide animation (false under reduced motion).</summary>
    internal bool LastTransitionAnimated { get; private set; }

    /// <summary>
    /// Keeps this view attached as a viewer of the viewed group's background model while the host window is open —
    /// even if the floating tiles overlay started collapsed — and detaches on close.
    /// </summary>
    public void SetHostBackgroundAttachment(bool attached)
    {
        hostBackgroundAttached = attached;
        if (attached)
        {
            SyncContext();
            SyncBackgroundAttachment();
            return;
        }

        ShowMembers(restoreFocus: false, animate: false);
        DetachBackgroundViewer();
    }

    public event Action? CloseRequested;
    public event Action<ActivityRowViewModel>? DetailRequested;
    public event Action<ActivityRowViewModel>? TurnRequested;
    public event Action<BackgroundTaskItemViewModel>? SubagentRequested;

    /// <summary>Host override for opening a command detail window; when unset the view opens it against its host window.</summary>
    public event Action<BackgroundTaskItemViewModel>? CommandRequested;

    /// <summary>Slides this card from 「全部成员」 to 「后台任务」 (instant when reduced motion is active).</summary>
    public void ShowBackgroundTasks(bool focusFirst = true, bool animate = true)
    {
        if (observedBackground is not { IsAvailable: true } background) return;
        CancelPendingProfile();
        if (isShowingBackgroundTasks)
        {
            if (focusFirst) BackgroundTasksView.FocusFirst();
            return;
        }

        isShowingBackgroundTasks = true;
        TransitionPages(toBackground: true, animate: animate);
        if (IsVisible)
        {
            background.SetOpen(this, true);
            background.Tick(DateTimeOffset.UtcNow);
            backgroundClock.Start();
            background.TryResolveReveal();
        }
        if (focusFirst)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (isShowingBackgroundTasks && IsVisible) BackgroundTasksView.FocusFirst();
            });
        }
    }

    /// <summary>Slides this card back from 「后台任务」 to 「全部成员」 (instant when reduced motion is active).</summary>
    public void ShowMembers(bool restoreFocus = true, bool animate = true)
    {
        if (!isShowingBackgroundTasks) return;
        isShowingBackgroundTasks = false;
        TransitionPages(toBackground: false, animate: animate);
        backgroundClock.Stop();
        observedBackground?.SetOpen(this, false);
        if (restoreFocus && IsShown)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (!isShowingBackgroundTasks && BackgroundTasksOpenButton.IsVisible)
                    BackgroundTasksOpenButton.Focus();
            });
        }
    }

    #region IBackgroundTasksViewer

    public bool IsShown => IsLoaded && IsVisible;

    private bool CanEnsureHostVisible =>
        (EnsureHostVisible is not null || EffectiveHost is IChatHost { ShowsTilesToggle: true, IsTilesVisible: false })
        && HostWindow() is { IsVisible: true };

    public bool CanReveal =>
        observedBackground is { IsAvailable: true }
        && (IsShown || CanEnsureHostVisible);

    public int RevealPriority
    {
        get
        {
            if (HostWindow() is not { } window) return 0;
            if (window.IsActive) return 3;
            var active = Application.Current?.Windows.OfType<Window>().FirstOrDefault(item => item.IsActive);
            for (var owner = active?.Owner; owner is not null; owner = owner.Owner)
            {
                if (ReferenceEquals(owner, window)) return 2;
            }
            return ReferenceEquals(Application.Current?.MainWindow, window) ? 1 : 0;
        }
    }

    public void OpenForReveal()
    {
        if (observedBackground is not { IsAvailable: true }) return;
        if (HostWindow() is { IsActive: false } window) window.Activate();
        if (!IsShown)
        {
            RevealHostTiles();
        }
        ShowBackgroundTasks(focusFirst: false);
    }

    public void FocusTask(BackgroundTaskItemViewModel item)
    {
        if (!IsShown)
        {
            RevealHostTiles();
        }
        if (!isShowingBackgroundTasks)
        {
            ShowBackgroundTasks(focusFirst: false);
        }
        BackgroundTasksView.FocusTask(item);
    }

    #endregion

    private void RevealHostTiles()
    {
        if (EnsureHostVisible is { } ensure)
        {
            ensure();
        }
        else if (EffectiveHost is IChatHost { ShowsTilesToggle: true, IsTilesVisible: false } host)
        {
            host.ToggleTiles();
        }
    }

    private void TransitionPages(bool toBackground, bool animate)
    {
        var generation = ++transitionGeneration;
        var incoming = toBackground ? (FrameworkElement)BackgroundTasksView : GroupHost;
        var outgoing = toBackground ? (FrameworkElement)GroupHost : BackgroundTasksView;
        var incomingTranslate = Motion.EnsureTranslate(incoming);
        var outgoingTranslate = Motion.EnsureTranslate(outgoing);

        incoming.BeginAnimation(OpacityProperty, null);
        outgoing.BeginAnimation(OpacityProperty, null);
        incomingTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        outgoingTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        incoming.CacheMode = null;
        outgoing.CacheMode = null;

        if (!animate || Motion.IsReduced)
        {
            LastTransitionAnimated = false;
            incoming.Opacity = 1;
            incomingTranslate.X = 0;
            incoming.IsHitTestVisible = true;
            incoming.Visibility = Visibility.Visible;
            outgoing.Opacity = 1;
            outgoingTranslate.X = 0;
            outgoing.IsHitTestVisible = true;
            outgoing.Visibility = Visibility.Collapsed;
            return;
        }

        LastTransitionAnimated = true;
        var width = PageViewport.ActualWidth > 1 ? PageViewport.ActualWidth
            : OverflowRoot.ActualWidth > 1 ? OverflowRoot.ActualWidth : 340d;
        var enterFrom = toBackground ? width : -width * 0.35;
        var leaveTo = toBackground ? -width * 0.35 : width;

        incoming.Visibility = Visibility.Visible;
        incoming.IsHitTestVisible = true;
        incoming.Opacity = 0.25;
        incomingTranslate.X = enterFrom;

        outgoing.Visibility = Visibility.Visible;
        outgoing.IsHitTestVisible = false;
        outgoing.Opacity = 1;
        outgoingTranslate.X = 0;

        // Let WPF finish the single natural layout pass for the newly visible page before starting the
        // 220 ms slide clock (no synchronous UpdateLayout), and cache both surfaces only while sliding.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (generation != transitionGeneration) return;
            var actualWidth = PageViewport.ActualWidth > 1 ? PageViewport.ActualWidth : width;
            var startX = toBackground ? actualWidth : -actualWidth * 0.35;
            var endX = toBackground ? -actualWidth * 0.35 : actualWidth;
            incomingTranslate.X = startX;
            incoming.CacheMode = new BitmapCache();
            outgoing.CacheMode = new BitmapCache();

            var enterSlide = new DoubleAnimation(startX, 0, Motion.Expand) { EasingFunction = Motion.EaseOut };
            var enterFade = new DoubleAnimation(0.25, 1, Motion.Expand) { EasingFunction = Motion.EaseOut };
            var leaveSlide = new DoubleAnimation(0, endX, Motion.Expand) { EasingFunction = Motion.EaseOut };
            var leaveFade = new DoubleAnimation(1, 0, Motion.Expand) { EasingFunction = Motion.EaseOut };

            leaveSlide.Completed += (_, _) =>
            {
                if (generation != transitionGeneration) return;
                incoming.BeginAnimation(OpacityProperty, null);
                incomingTranslate.BeginAnimation(TranslateTransform.XProperty, null);
                incoming.CacheMode = null;
                incoming.Opacity = 1;
                incomingTranslate.X = 0;
                outgoing.BeginAnimation(OpacityProperty, null);
                outgoingTranslate.BeginAnimation(TranslateTransform.XProperty, null);
                outgoing.CacheMode = null;
                outgoing.Visibility = Visibility.Collapsed;
                outgoing.Opacity = 1;
                outgoingTranslate.X = 0;
                outgoing.IsHitTestVisible = true;
            };

            enterSlide.Freeze();
            enterFade.Freeze();
            leaveFade.Freeze();

            incomingTranslate.BeginAnimation(TranslateTransform.XProperty, enterSlide, HandoffBehavior.SnapshotAndReplace);
            incoming.BeginAnimation(OpacityProperty, enterFade, HandoffBehavior.SnapshotAndReplace);
            outgoingTranslate.BeginAnimation(TranslateTransform.XProperty, leaveSlide, HandoffBehavior.SnapshotAndReplace);
            outgoing.BeginAnimation(OpacityProperty, leaveFade, HandoffBehavior.SnapshotAndReplace);
        });
    }

    private void OnOpenBackgroundTasksClick(object sender, RoutedEventArgs args) => ShowBackgroundTasks(focusFirst: true);

    private void OnSubagentRequested(BackgroundTaskItemViewModel item)
    {
        if (SubagentRequested is { } handler)
        {
            handler.Invoke(item);
            return;
        }

        if (observedBackground is { } background)
        {
            OpenSubagentWindow(background, item);
        }
    }

    private void OpenSubagentWindow(BackgroundTasksViewModel background, BackgroundTaskItemViewModel item)
    {
        Func<Guid, CancellationToken, Task>? jump = NavigateToMessage is { } navigate && EffectiveGroup is { } group
            ? (messageId, token) => navigate(group, messageId, token)
            : null;
        SubagentActivityWindow.Open(background, item, HostWindow(), jump);
    }

    private void OnCommandRequested(BackgroundTaskItemViewModel item)
    {
        if (CommandRequested is { } handler)
        {
            handler.Invoke(item);
            return;
        }

        if (observedBackground is { } background)
        {
            CommandActivityWindow.Open(background, item, HostWindow());
        }
    }

    private void OnViewVisibilityChanged()
    {
        if (IsVisible)
        {
            SyncBackgroundAttachment();
            if (isShowingBackgroundTasks && observedBackground is { IsAvailable: true } background)
            {
                background.SetOpen(this, true);
                background.Tick(DateTimeOffset.UtcNow);
                backgroundClock.Start();
                background.TryResolveReveal();
            }
            return;
        }

        if (isShowingBackgroundTasks)
        {
            backgroundClock.Stop();
            observedBackground?.SetOpen(this, false);
        }
    }

    private Window? HostWindow() => Window.GetWindow(this) ?? FallbackHostWindow;

    private void SyncBackgroundAttachment()
    {
        var next = EffectiveGroup?.Background;
        if (!ReferenceEquals(observedBackground, next))
        {
            DetachBackgroundViewer();
            observedBackground = next;
            if (observedBackground is not null)
                PropertyChangedEventManager.AddHandler(observedBackground, OnBackgroundPropertyChanged, nameof(BackgroundTasksViewModel.IsAvailable));
        }

        if (observedBackground is not null && (IsLoaded || hostBackgroundAttached))
        {
            observedBackground.Attach(this);
        }
    }

    private void DetachBackgroundViewer()
    {
        if (observedBackground is null) return;
        backgroundClock.Stop();
        PropertyChangedEventManager.RemoveHandler(observedBackground, OnBackgroundPropertyChanged, nameof(BackgroundTasksViewModel.IsAvailable));
        observedBackground.Detach(this);
        observedBackground = null;
    }

    private void OnBackgroundPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (observedBackground is { IsAvailable: false })
        {
            ShowMembers(restoreFocus: false, animate: false);
        }
    }

    public void FocusFirst()
    {
        if (isShowingBackgroundTasks)
        {
            BackgroundTasksView.FocusFirst();
            return;
        }

        if (OverflowItems.Items.Count > 0 && OverflowItems.ItemContainerGenerator.ContainerFromIndex(0) is DependencyObject first
            && (FindDescendant<Button>(first, button => button.Name == "OverflowRowDetail")
                ?? FindDescendant<Button>(first, button => button.Name == "OverflowWho")) is { IsVisible: true } button)
        {
            button.Focus();
            return;
        }

        if (InviteButton.IsVisible)
        {
            InviteButton.Focus();
            return;
        }

        if (OverflowClose.IsVisible) OverflowClose.Focus();
    }

    private void ApplyHostMode()
    {
        if (FillsHost)
        {
            // Window / docked host: use the full width and let the list own the remaining height.
            OverflowRoot.Width = double.NaN;
            OverflowRoot.MinWidth = 0;
            OverflowRoot.HorizontalAlignment = HorizontalAlignment.Stretch;
            OverflowRoot.VerticalAlignment = VerticalAlignment.Stretch;
            OverflowRoot.Margin = new Thickness(0);
            OverflowScroll.MaxHeight = double.PositiveInfinity;
            OverflowScroll.Margin = new Thickness(2, 2, 0, 0);
            OverflowScroll.VerticalAlignment = VerticalAlignment.Stretch;
            BackgroundTasksView.ListMaxHeight = double.PositiveInfinity;
            return;
        }

        // Popup / embedded card: keep the compact 364-DIP footprint and the bounded scroll area.
        OverflowRoot.Width = 364;
        OverflowRoot.MinWidth = 280;
        OverflowRoot.HorizontalAlignment = HorizontalAlignment.Stretch;
        OverflowRoot.VerticalAlignment = VerticalAlignment.Stretch;
        OverflowRoot.Margin = new Thickness(14, 14, 14, 8);
        OverflowScroll.MaxHeight = 360;
        OverflowScroll.Margin = new Thickness(6, 4, 4, 8);
        OverflowScroll.VerticalAlignment = VerticalAlignment.Stretch;
        BackgroundTasksView.ListMaxHeight = 360;
    }

    private static void OnSourceDependencyChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        ((ActivityOverflowView)target).SyncContext();
    }

    private void SyncContext()
    {
        var host = Host ?? DataContext as IChatHost;
        var layout = Layout ?? DataContext as ActivityBarLayout;
        var group = Group ?? layout?.Group ?? host?.SelectedGroup;

        ObserveHost(host as INotifyPropertyChanged);
        ObserveLayout(layout);
        ObserveGroup(group);
        ObserveWorkspaceSessions(group?.WorkspaceSessions);

        if (!ReferenceEquals(EffectiveHost, host))
        {
            CancelPendingProfile();
            EffectiveHost = host;
        }

        if (!ReferenceEquals(EffectiveGroup, group))
        {
            CancelPendingProfile();
            ShowMembers(restoreFocus: false, animate: false);
            EffectiveGroup = group;
            if (SessionFeedback is not null) SessionFeedback.Visibility = Visibility.Collapsed;
            BindingOperations.GetBindingExpression(BackgroundTasksEntry, DataContextProperty)?.UpdateTarget();
            BindingOperations.GetBindingExpression(BackgroundTasksView, DataContextProperty)?.UpdateTarget();
            SyncBackgroundAttachment();
        }

        // Resolve once per context change. A PriorityBinding between two properties of this same root
        // can spin in WPF's CombineSources while the popup attaches to its presentation source.
        MemberProfileCommand = ResolveOpenMemberCommand();
        CommandManager.InvalidateRequerySuggested();

        var rows = (IReadOnlyCollection<ActivityRowViewModel>?)(layout?.AllMemberRows ?? group?.Activity.AllRows);
        ObserveRows(rows as INotifyCollectionChanged);
        if (!ReferenceEquals(MemberRows, rows))
        {
            MemberRows = rows;
        }

        UpdateHeadingAndTools(host, layout, group, rows);
    }

    private void UpdateHeadingAndTools(object? host, ActivityBarLayout? layout, GroupViewModel? group, IReadOnlyCollection<ActivityRowViewModel>? rows)
    {
        var showsTools = host switch
        {
            MainWindowViewModel main => main.ShowsGroupTools,
            ChatWindowViewModel chat => chat.ShowsGroupTools,
            _ => group is { IsDirect: false, IsTaskConversation: false }
        };
        if (EffectiveShowsGroupTools != showsTools)
        {
            EffectiveShowsGroupTools = showsTools;
        }

        var showsDecision = host switch
        {
            MainWindowViewModel main => main.ShowsDecisionGroupTool,
            ChatWindowViewModel chat => chat.ShowsDecisionGroupTool,
            _ => false
        };
        if (EffectiveShowsDecisionTool != showsDecision)
        {
            EffectiveShowsDecisionTool = showsDecision;
        }

        var count = rows?.Count ?? group?.Members.Count ?? 0;
        var heading = count > 0 || layout is null ? Loc.F("Chat.0068", count) : layout.OverflowHeading;
        if (HeadingText != heading)
        {
            HeadingText = heading;
        }
    }

    private void ObserveHost(INotifyPropertyChanged? next)
    {
        if (ReferenceEquals(observedHost, next)) return;
        if (observedHost is not null) PropertyChangedEventManager.RemoveHandler(observedHost, OnHostPropertyChanged, string.Empty);
        observedHost = next;
        if (observedHost is not null) PropertyChangedEventManager.AddHandler(observedHost, OnHostPropertyChanged, string.Empty);
    }

    private void ObserveLayout(INotifyPropertyChanged? next)
    {
        if (ReferenceEquals(observedLayout, next)) return;
        if (observedLayout is not null) PropertyChangedEventManager.RemoveHandler(observedLayout, OnLayoutPropertyChanged, string.Empty);
        observedLayout = next;
        if (observedLayout is not null) PropertyChangedEventManager.AddHandler(observedLayout, OnLayoutPropertyChanged, string.Empty);
    }

    private void ObserveGroup(INotifyPropertyChanged? next)
    {
        if (ReferenceEquals(observedGroup, next)) return;
        if (observedGroup is not null) PropertyChangedEventManager.RemoveHandler(observedGroup, OnGroupPropertyChanged, string.Empty);
        observedGroup = next;
        if (observedGroup is not null) PropertyChangedEventManager.AddHandler(observedGroup, OnGroupPropertyChanged, string.Empty);
    }

    private ConversationWorkspaceViewModel? observedWorkspaceSessions;
    private bool trackingSessionFeedback;

    private void ObserveWorkspaceSessions(ConversationWorkspaceViewModel? next)
    {
        if (!ReferenceEquals(observedWorkspaceSessions, next))
        {
            trackingSessionFeedback = false;
            if (observedWorkspaceSessions is not null)
                PropertyChangedEventManager.RemoveHandler(observedWorkspaceSessions, OnWorkspaceSessionsChanged, nameof(ConversationWorkspaceViewModel.ActionableFeedbackText));
            observedWorkspaceSessions = next;
            if (observedWorkspaceSessions is not null)
                PropertyChangedEventManager.AddHandler(observedWorkspaceSessions, OnWorkspaceSessionsChanged, nameof(ConversationWorkspaceViewModel.ActionableFeedbackText));
        }

        UpdateSessionFeedbackVisibility();
    }

    private void OnWorkspaceSessionsChanged(object? sender, PropertyChangedEventArgs args) =>
        UpdateSessionFeedbackVisibility();

    private void UpdateSessionFeedbackVisibility()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(UpdateSessionFeedbackVisibility);
            return;
        }
        if (SessionFeedback is null) return;
        if (!string.IsNullOrEmpty(EffectiveGroup?.WorkspaceSessions?.ActionableFeedbackText))
        {
            if (trackingSessionFeedback)
                SessionFeedback.Visibility = Visibility.Visible;
        }
        else
        {
            trackingSessionFeedback = false;
            SessionFeedback.Visibility = Visibility.Collapsed;
        }
    }

    private void ObserveRows(INotifyCollectionChanged? next)
    {
        if (ReferenceEquals(observedRows, next)) return;
        if (observedRows is not null) CollectionChangedEventManager.RemoveHandler(observedRows, OnRowsCollectionChanged);
        observedRows = next;
        if (observedRows is not null) CollectionChangedEventManager.AddHandler(observedRows, OnRowsCollectionChanged);
    }

    private void DetachObservers()
    {
        ObserveHost(null);
        ObserveLayout(null);
        ObserveGroup(null);
        ObserveWorkspaceSessions(null);
        ObserveRows(null);
    }

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or "" or nameof(IChatHost.SelectedGroup) or nameof(MainWindowViewModel.ShowsGroupTools)
            or nameof(MainWindowViewModel.ShowsDecisionGroupTool) or nameof(MainWindowViewModel.OpenMemberCommand))
        {
            SyncContext();
        }
    }

    private void OnLayoutPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or "" or nameof(ActivityBarLayout.Group) or nameof(ActivityBarLayout.OverflowHeading)
            or nameof(ActivityBarLayout.OverflowTip))
        {
            SyncContext();
        }
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnGroupPropertyChanged(sender, args));
            return;
        }
        if (args.PropertyName is null or "" or nameof(GroupViewModel.WorkspaceSessions))
        {
            ObserveWorkspaceSessions(EffectiveGroup?.WorkspaceSessions);
        }
        if (args.PropertyName is null or "" or nameof(GroupViewModel.Members) or nameof(GroupViewModel.MemberSummary)
            or nameof(GroupViewModel.DirectFriend))
        {
            UpdateHeadingAndTools(EffectiveHost, Layout ?? DataContext as ActivityBarLayout, EffectiveGroup, MemberRows as IReadOnlyCollection<ActivityRowViewModel>);
        }
    }

    private void OnRowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        UpdateHeadingAndTools(EffectiveHost, Layout ?? DataContext as ActivityBarLayout, EffectiveGroup, MemberRows as IReadOnlyCollection<ActivityRowViewModel>);
    }

    private ICommand? ResolveOpenMemberCommand() => EffectiveHost switch
    {
        MainWindowViewModel main => main.OpenMemberCommand,
        ChatWindowViewModel chat => chat.OpenMemberCommand,
        { } host => TypeDescriptor.GetProperties(host)[nameof(MainWindowViewModel.OpenMemberCommand)]?.GetValue(host) as ICommand
            ?? EffectiveGroup?.OpenMemberCommand,
        _ => EffectiveGroup?.OpenMemberCommand
    };

    private void OnCloseClick(object sender, RoutedEventArgs args)
    {
        CancelPendingProfile();
        CloseRequested?.Invoke();
    }

    private ICommand? ResolvePopOutCommand() => EffectiveHost switch
    {
        MainWindowViewModel main => main.PopOutCommand,
        ChatWindowViewModel chat => chat.PopOutCommand,
        { } host => TypeDescriptor.GetProperties(host)[nameof(MainWindowViewModel.PopOutCommand)]?.GetValue(host) as ICommand,
        _ => null
    };

    private void QueueProfile(object? member)
    {
        CancelPendingProfile();
        var command = MemberProfileCommand;
        if (command?.CanExecute(member) != true) return;
        var group = EffectiveGroup;
        // Keep the row present until the OS double-click interval expires. Otherwise the first click
        // closes its popup before a real second click can open the friend's latest direct conversation.
        profileTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(GetDoubleClickTime())
        };
        profileTimer.Tick += (_, _) =>
        {
            CancelPendingProfile();
            if (!IsLoaded || !IsVisible || !ReferenceEquals(group, EffectiveGroup) || !command.CanExecute(member)) return;
            command.Execute(member);
            if (!KeepOpenOnNavigation) CloseRequested?.Invoke();
        };
        profileTimer.Start();
    }

    private void CancelPendingProfile()
    {
        profileTimer?.Stop();
        profileTimer = null;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDoubleClickTime();

    private void OnDecisionRulesClick(object sender, RoutedEventArgs args)
    {
        CancelPendingProfile();
        if (!KeepOpenOnNavigation && CloseRequested is not null)
        {
            // Let Button.Command open the Decision rules window before the popup closes.
            Dispatcher.BeginInvoke(() => CloseRequested?.Invoke());
        }
    }

    private void OnInviteClick(object sender, RoutedEventArgs args)
    {
        if (!KeepOpenOnNavigation && CloseRequested is not null)
        {
            // Let Button.Command open the invite dialog before the popup closes.
            Dispatcher.BeginInvoke(() => CloseRequested?.Invoke());
        }
    }

    private async void OnRemoveMemberClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ActivityRowViewModel { Member: { } member } }
            || EffectiveGroup is not { } group || !group.CanRemoveMember(member)) return;

        CancelPendingProfile();
        var effect = member.IsClone ? Loc.T("Chat.0528") : Loc.T("Chat.0529");
        await Shell.ConfirmWindow.AskAsync(Window.GetWindow(this), new ConfirmRequest(
            Loc.T("Chat.0519"), Loc.F("Chat.0530", member.Name, group.Name, effect), Loc.T("Chat.0531"),
            () => group.RemoveMemberAsync(member), Loc.T("Chat.0532")));
    }

    private void OnRowDetailClick(object sender, RoutedEventArgs args)
    {
        CancelPendingProfile();
        if (sender is not FrameworkElement element || element.DataContext is not ActivityRowViewModel row)
        {
            return;
        }

        if (row is { HasWorkspaceWarning: true, WorkspaceFailure: { } failure } && EffectiveGroup is { } effectiveGroup)
        {
            if (failure.OpenPrimaryRecovery(Window.GetWindow(this), Members.MemberMenu.CaptureHostScope(this, effectiveGroup)))
            {
                if (!KeepOpenOnNavigation) CloseRequested?.Invoke();
                return;
            }
        }

        if (DetailRequested is { } handler)
        {
            handler.Invoke(row);
        }
        else if (EffectiveGroup is { } group && row.Member is { AgentId: not null } member)
        {
            ActivityDetailWindow.Open(group, member, Window.GetWindow(this));
        }
    }

    private void OnRowTurnClick(object sender, RoutedEventArgs args)
    {
        CancelPendingProfile();
        if (sender is not FrameworkElement { DataContext: ActivityRowViewModel row })
        {
            return;
        }

        if (TurnRequested is { } handler)
        {
            handler.Invoke(row);
        }
        else if (EffectiveGroup is { } group)
        {
            _ = group.Activity.ToggleTurnAsync(row);
        }
    }

    private void OnMemberTipOpening(object sender, ToolTipEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ActivityRowViewModel { Member: { } member }, ToolTip: ToolTip tip })
        {
            return;
        }

        if (EffectiveGroup is not { } group || member.AgentId is not { } agentId)
        {
            tip.ContentTemplate = null;
            tip.Content = member.MemberTip;
            return;
        }

        tip.Content = OverviewPanel.BuildHoverCard(group, member, agentId);
        tip.ContentTemplate = (DataTemplate)FindResource("MemberRuntimeCardTemplate");
    }

    private void OnRowMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: ActivityRowViewModel { Member: { } member } } target } menu)
        {
            return;
        }

        var openDetail = target is ButtonBase { Name: "OverflowWho" }
            ? MemberProfileCommand
            : target is ButtonBase { Command: { } buttonCommand }
            ? buttonCommand
            : ResolveOpenMemberCommand();
        Members.MemberMenu.Build(menu, EffectiveGroup, member, openDetail, restarted =>
        {
            trackingSessionFeedback = restarted;
            if (SessionFeedback is null) return;
            SessionFeedback.Visibility = restarted && !string.IsNullOrEmpty(EffectiveGroup?.WorkspaceSessions?.ActionableFeedbackText)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }, host: EffectiveHost as IChatHost);
    }

    private void OnKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape)
        {
            return;
        }

        if (isShowingBackgroundTasks)
        {
            ShowMembers(restoreFocus: true);
            args.Handled = true;
            return;
        }

        if (KeepOpenOnNavigation && EnsureHostVisible is null) return;

        CancelPendingProfile();
        CloseRequested?.Invoke();
        args.Handled = true;
    }

    private void HookHeaderDrag(FrameworkElement header)
    {
        header.PreviewMouseLeftButtonDown += OnHeaderMouseDown;
        header.PreviewMouseMove += OnHeaderMouseMove;
        header.PreviewMouseLeftButtonUp += OnHeaderMouseUp;
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Left || FindAncestor<Button>(args.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        // In the non-modal window the header is another drag surface; the window chrome already resizes from all edges.
        if (Window.GetWindow(this) is ActivityOverflowWindow { WindowState: WindowState.Normal } window)
        {
            try
            {
                window.DragMove();
                args.Handled = true;
            }
            catch (InvalidOperationException)
            {
                // The physical button was released before DragMove started; leave the click to the row underneath.
            }
            return;
        }

        // Only a popup moves with its header; a docked list (right panel) leaves the press alone.
        if (Parent is not Popup || sender is not FrameworkElement header) return;

        dragging = true;
        dragHeader = header;
        dragOrigin = ScreenPoint(args);
        header.CaptureMouse();
        args.Handled = true;
    }

    private void OnHeaderMouseMove(object sender, MouseEventArgs args)
    {
        if (!dragging || args.LeftButton != MouseButtonState.Pressed || Parent is not Popup popup)
        {
            return;
        }

        var point = ScreenPoint(args);
        var delta = point - dragOrigin;
        if (Math.Abs(delta.X) < 0.5 && Math.Abs(delta.Y) < 0.5)
        {
            return;
        }

        popup.HorizontalOffset += delta.X;
        popup.VerticalOffset += delta.Y;
        dragOrigin = point;
    }

    private void OnHeaderMouseUp(object sender, MouseButtonEventArgs args)
    {
        if (!dragging)
        {
            return;
        }

        dragging = false;
        dragHeader?.ReleaseMouseCapture();
        dragHeader = null;
    }

    private Point ScreenPoint(MouseEventArgs args)
    {
        var device = PointToScreen(args.GetPosition(this));
        return PresentationSource.FromVisual(this)?.CompositionTarget is { } target ? target.TransformFromDevice.Transform(device) : device;
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }

    private static T? FindDescendant<T>(DependencyObject parent, Func<T, bool> predicate) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match && predicate(match)) return match;
            if (FindDescendant(child, predicate) is { } nested) return nested;
        }

        return null;
    }
}
