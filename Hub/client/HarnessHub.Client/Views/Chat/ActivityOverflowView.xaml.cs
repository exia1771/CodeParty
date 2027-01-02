using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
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
/// Shared member list for chat and pop-out hosts. The background task viewer is
/// only attached to its data when requested through an external search result.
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

    public static readonly DependencyProperty MemberRowsProperty = DependencyProperty.Register(
        nameof(MemberRows), typeof(IEnumerable), typeof(ActivityOverflowView), new PropertyMetadata(null));

    public static readonly DependencyProperty HeadingTextProperty = DependencyProperty.Register(
        nameof(HeadingText), typeof(string), typeof(ActivityOverflowView), new PropertyMetadata(Loc.T("Chat.0522")));

    public static readonly DependencyProperty TurnFeedbackTextProperty = DependencyProperty.Register(
        nameof(TurnFeedbackText), typeof(string), typeof(ActivityOverflowView), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty HasTurnFeedbackProperty = DependencyProperty.Register(
        nameof(HasTurnFeedback), typeof(bool), typeof(ActivityOverflowView), new PropertyMetadata(false));

    public static readonly DependencyProperty IsTurnFeedbackErrorProperty = DependencyProperty.Register(
        nameof(IsTurnFeedbackError), typeof(bool), typeof(ActivityOverflowView), new PropertyMetadata(false));

    public static readonly DependencyProperty CanUndoPauseProperty = DependencyProperty.Register(
        nameof(CanUndoPause), typeof(bool), typeof(ActivityOverflowView), new PropertyMetadata(false));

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
    private ReceiverTurnControlsViewModel? observedTurnControls;
    private readonly HashSet<ActivityRowViewModel> watchedRows = [];
    private readonly Dictionary<ActivityRowViewModel, MemberListSection> rowSectionState = [];
    private readonly Dictionary<ActivityRowViewModel, ContentPresenter> memberCardCache = [];
    private readonly ObservableCollection<object> groupedMemberItems = [];
    private readonly MemberSectionHeader workingHeader = new(Loc.T("Members.Section.Working"), 0, isFirst: true);
    private readonly MemberSectionHeader pausedHeader = new(Loc.T("Member.0063"), 0, isFirst: false);
    private readonly MemberSectionHeader idleHeader = new(Loc.T("Members.Section.Idle"), 0, isFirst: false);
    private readonly MemberSectionHeader abnormalHeader = new(Loc.T("Members.Section.Abnormal"), 0, isFirst: false);
    private ActivityRowViewModel? trackedTurnRow;
    private string? trackedTurnPendingAction;
    private bool dismissedTurnError;
    private BackgroundTasksViewModel? observedBackground;
    private bool hostBackgroundAttached;
    private bool isShowingBackgroundTasks;
    private int transitionGeneration;
    private readonly DispatcherTimer backgroundClock;
    private readonly DispatcherTimer avatarHoverTimer;
    private Button? pendingHoverAvatar;
    private Button? activeHoverAvatar;
    private readonly BackgroundTaskDetailPopupHost taskDetailHost = new();
    private readonly MemberDetailPopupHost memberDetailHost = new();
    private bool dragging;
    private Point dragOrigin;
    private FrameworkElement? dragHeader;
    private ICommand? popOutMemberCommand;
    private bool showingDraftMembers;

    public ActivityOverflowView()
    {
        InitializeComponent();
        AddHandler(FriendActivityBubbleView.OpenRoundFlyoutRequestedEvent, new EventHandler<RoundFlyoutRoutedEventArgs>((_, args) =>
        {
            if (args.Bubble.Group == EffectiveGroup)
                ResolveChatView()?.ToggleBubbleActivityFlyout(args.Bubble, args.Mode, args.Anchor);
        }));
        AddHandler(FriendActivityBubbleView.OpenSubagentRequestedEvent, new EventHandler<BackgroundTaskRoutedEventArgs>((_, args) =>
        {
            OnSubagentAnchorRequested(args.Task, args.Anchor ?? this);
        }));
        AddHandler(FriendActivityBubbleView.JumpToMessageRequestedEvent,
            new EventHandler<MessageIdRoutedEventArgs>((_, args) => LocateMessage(args.MessageId)));
        backgroundClock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        backgroundClock.Tick += (_, _) => observedBackground?.Tick(DateTimeOffset.UtcNow);
        avatarHoverTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        avatarHoverTimer.Tick += OnAvatarHoverTick;
        HookHeaderDrag(OverflowHeader);
        HookHeaderDrag(BackgroundTasksView.HeaderBar);
        BackgroundTasksView.BackRequested += () => ShowMembers(restoreFocus: true);
        BackgroundTasksView.CloseRequested += () => { CloseTaskDetailPopup(restoreFocus: false); CloseMemberDetailPopup(restoreFocus: false); CloseRequested?.Invoke(); };
        BackgroundTasksView.SubagentAnchorRequested += OnSubagentAnchorRequested;
        BackgroundTasksView.CommandAnchorRequested += OnCommandAnchorRequested;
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
            CloseAvatarHoverCard();
            CloseTaskDetailPopup(restoreFocus: false);
            CloseMemberDetailPopup(restoreFocus: false);
            ShowMembers(restoreFocus: false, animate: false);
            if (!hostBackgroundAttached) DetachBackgroundViewer();
            DetachObservers();
        };
        IsVisibleChanged += (_, _) => OnViewVisibilityChanged();
    }

    private void LocateMessage(Guid messageId)
    {
        if (ResolveChatView() is not { } chat || EffectiveHost is not IChatHost host || host.SelectedGroup != EffectiveGroup) return;
        host.HideMembersTile();
        _ = chat.NavigateFromListAsync(new ChatNavigationTarget(MessageId: messageId));
    }

    private ChatView? ResolveChatView()
    {
        if (Chat is { } chat) return chat;
        for (var window = HostWindow(); window is not null; window = window.Owner)
        {
            if (window is MainWindow main) return main.ChatView;
            if (window is ChatWindow conversation) return conversation.Chat;
        }
        return null;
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

    public ObservableCollection<object> GroupedMemberItems => groupedMemberItems;

    public string TurnFeedbackText
    {
        get => (string)GetValue(TurnFeedbackTextProperty);
        private set => SetValue(TurnFeedbackTextProperty, value);
    }

    public bool HasTurnFeedback
    {
        get => (bool)GetValue(HasTurnFeedbackProperty);
        private set => SetValue(HasTurnFeedbackProperty, value);
    }

    public bool IsTurnFeedbackError
    {
        get => (bool)GetValue(IsTurnFeedbackErrorProperty);
        private set => SetValue(IsTurnFeedbackErrorProperty, value);
    }

    public bool CanUndoPause
    {
        get => (bool)GetValue(CanUndoPauseProperty);
        private set => SetValue(CanUndoPauseProperty, value);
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

    public ICommand PopOutMemberCommand => popOutMemberCommand ??= new Mvvm.RelayCommand(member =>
    {
        CloseMemberDetailPopup(restoreFocus: false);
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

    /// <summary>True while this card's 「全部成员」 page (and its WorkspaceErrorRow) is actively shown.</summary>
    internal bool IsMembersPageVisible => IsVisible && !isShowingBackgroundTasks;

    /// <summary>Raised when <see cref="IsMembersPageVisible"/> may have changed (card visibility or in-card page switch).</summary>
    internal event EventHandler? MembersPageVisibilityChanged;

    /// <summary>The in-place detail popup host for background commands and subagents.</summary>
    public BackgroundTaskDetailPopupHost TaskDetailPopup => taskDetailHost;

    public void CloseTaskDetailPopup(bool restoreFocus) => taskDetailHost.Close(restoreFocus);

    /// <summary>The in-place detail popup host for member profile details.</summary>
    public MemberDetailPopupHost MemberDetailPopup => memberDetailHost;

    public void CloseMemberDetailPopup(bool restoreFocus) => memberDetailHost.Close(restoreFocus);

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
    internal ChatView? Chat { get; set; }
    public event Action<ActivityRowViewModel>? TurnRequested;
    public event Action<BackgroundTaskItemViewModel>? SubagentRequested;

    /// <summary>Host override for opening a command detail window; when unset the view opens it against its host window.</summary>
    public event Action<BackgroundTaskItemViewModel>? CommandRequested;

    /// <summary>Slides this card from 「全部成员」 to 「后台任务」 (instant when reduced motion is active).</summary>
    public void ShowBackgroundTasks(bool focusFirst = true, bool animate = true, Guid? agentId = null)
    {
        if (observedBackground is not { IsAvailable: true } background) return;
        BackgroundTasksView.DataContext = background;
        BackgroundTasksView.FilterByFriend(agentId);
        CloseAvatarHoverCard();
        CloseMemberDetailPopup(restoreFocus: false);
        if (isShowingBackgroundTasks)
        {
            if (focusFirst) BackgroundTasksView.FocusFirst();
            return;
        }

        isShowingBackgroundTasks = true;
        TransitionPages(toBackground: true, animate: animate);
        MembersPageVisibilityChanged?.Invoke(this, EventArgs.Empty);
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
        CloseTaskDetailPopup(restoreFocus: false);
        isShowingBackgroundTasks = false;
        BackgroundTasksView.FilterByFriend(null);
        TransitionPages(toBackground: false, animate: animate);
        MembersPageVisibilityChanged?.Invoke(this, EventArgs.Empty);
        backgroundClock.Stop();
        observedBackground?.SetOpen(this, false);
        if (restoreFocus && IsShown)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (!isShowingBackgroundTasks) FocusFirst();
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
            if (!toBackground) BackgroundTasksView.DataContext = null;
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
                if (!toBackground) BackgroundTasksView.DataContext = null;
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

    private void OnSubagentAnchorRequested(BackgroundTaskItemViewModel item, FrameworkElement anchor)
    {
        CloseMemberDetailPopup(restoreFocus: false);
        if (SubagentRequested is { } handler)
        {
            handler.Invoke(item);
            return;
        }

        if (observedBackground is { } background)
        {
            Func<Guid, CancellationToken, Task>? jump = NavigateToMessage is { } navigate && EffectiveGroup is { } group
                ? (messageId, token) => navigate(group, messageId, token)
                : null;
            taskDetailHost.Open(HostWindow(), background, item, anchor, jump);
        }
    }

    private void OnCommandAnchorRequested(BackgroundTaskItemViewModel item, FrameworkElement anchor)
    {
        CloseMemberDetailPopup(restoreFocus: false);
        if (CommandRequested is { } handler)
        {
            handler.Invoke(item);
            return;
        }

        if (observedBackground is { } background)
        {
            taskDetailHost.Open(HostWindow(), background, item, anchor);
        }
    }

    private void OnCurrentActivityClick(object sender, RoutedEventArgs args)
    {
        CloseMemberDetailPopup(restoreFocus: false);
        if (sender is not FrameworkElement { DataContext: ActivityRowViewModel { CanLocateActivity: true, ActivityTarget: { } target } row } anchor)
            return;
        if (ResolveChatView() is { } chat)
        {
            chat.OpenMemberActivityFlyout(row, target, anchor);
            args.Handled = true;
        }
    }

    private void OnStepClick(object sender, RoutedEventArgs args)
    {
        CloseMemberDetailPopup(restoreFocus: false);
        if (sender is not FrameworkElement { DataContext: ActivityRowViewModel { LiveActivity: { } bubble } } anchor)
            return;
        if (ResolveChatView() is { } chat)
        {
            chat.ToggleBubbleActivityFlyout(bubble, ActivityFlyoutMode.Plan, anchor);
            args.Handled = true;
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
            MembersPageVisibilityChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        CloseAvatarHoverCard();
        CloseTaskDetailPopup(restoreFocus: false);
        CloseMemberDetailPopup(restoreFocus: false);
        if (isShowingBackgroundTasks)
        {
            backgroundClock.Stop();
            observedBackground?.SetOpen(this, false);
        }
        MembersPageVisibilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private Window? HostWindow() => Window.GetWindow(this) ?? FallbackHostWindow;

    private void SyncBackgroundAttachment()
    {
        var next = showingDraftMembers ? null : EffectiveGroup?.Background;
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

    internal void FocusMember(ActivityRowViewModel row)
    {
        if (OverflowItems.ItemContainerGenerator.ContainerFromItem(row) is not FrameworkElement container) return;
        container.BringIntoView();
        FindDescendant<Button>(container, button => button.Name == "OverflowWho")?.Focus();
    }
    public void FocusFirst()
    {
        if (isShowingBackgroundTasks)
        {
            BackgroundTasksView.FocusFirst();
            return;
        }

        for (var index = 0; index < OverflowItems.Items.Count; index++)
        {
            if (OverflowItems.Items[index] is ActivityRowViewModel
                && OverflowItems.ItemContainerGenerator.ContainerFromIndex(index) is DependencyObject container
                && FindDescendant<Button>(container, button => button.Name == "OverflowWho") is { IsVisible: true } button)
            {
                button.Focus();
                return;
            }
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
            OverflowScroll.Margin = new Thickness(4, 4, 4, 6);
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
        var group = Group ?? (host is null ? layout?.Group : host.SelectedGroup);
        var draft = group?.IsNewConversation == true;

        ObserveHost(host as INotifyPropertyChanged);
        ObserveLayout(layout);
        if (layout?.Group is { } layoutGroup && !ReferenceEquals(layoutGroup, group)) layout = null;
        ObserveGroup(group);
        ObserveWorkspaceSessions(draft ? null : group?.WorkspaceSessions);
        ObserveTurnControls(draft ? null : group?.TurnControls);

        if (!ReferenceEquals(EffectiveHost, host))
        {
            EffectiveHost = host;
        }

        if (!ReferenceEquals(EffectiveGroup, group) || showingDraftMembers != draft)
        {
            showingDraftMembers = draft;
            CloseAvatarHoverCard();
            CloseTaskDetailPopup(restoreFocus: false);
            CloseMemberDetailPopup(restoreFocus: false);
            ShowMembers(restoreFocus: false, animate: false);
            ClearCachedCards();
            EffectiveGroup = group;
            trackedTurnRow = null;
            trackedTurnPendingAction = null;
            dismissedTurnError = false;
            UpdateTurnFeedback();
            if (SessionFeedback is not null) SessionFeedback.Visibility = Visibility.Collapsed;
            BackgroundTasksView.DataContext = null;
            SyncBackgroundAttachment();
            if (draft) OverflowScroll.ScrollToTop();
        }

        // Resolve once per context change. A PriorityBinding between two properties of this same root
        // can spin in WPF's CombineSources while the popup attaches to its presentation source.
        MemberProfileCommand = ResolveOpenMemberCommand();
        CommandManager.InvalidateRequerySuggested();
        // A standalone member host may load before the conversation list.
        if (group is not null) _ = group.ChatStream;

        var rows = draft ? null : (IReadOnlyCollection<ActivityRowViewModel>?)(layout?.AllMemberRows ?? group?.Activity.AllRows);
        ObserveRows(rows as INotifyCollectionChanged);
        if (!ReferenceEquals(MemberRows, rows))
        {
            MemberRows = rows;
        }

        RebuildGroupedItems(rows);
        UpdateHeadingAndTools(host, group, rows);
        UpdateTurnFeedback();
    }

    private void ObserveTurnControls(ReceiverTurnControlsViewModel? next)
    {
        if (ReferenceEquals(observedTurnControls, next)) return;
        if (observedTurnControls is not null)
            PropertyChangedEventManager.RemoveHandler(observedTurnControls, OnTurnControlsChanged, string.Empty);
        observedTurnControls = next;
        if (observedTurnControls is not null)
            PropertyChangedEventManager.AddHandler(observedTurnControls, OnTurnControlsChanged, string.Empty);
    }

    private void OnTurnControlsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnTurnControlsChanged(sender, args));
            return;
        }
        if (args.PropertyName is null or "" or nameof(ReceiverTurnControlsViewModel.Error))
            dismissedTurnError = false;
        UpdateTurnFeedback();
    }

    internal void AttachMemberCard(ActivityRowViewModel row, MemberCardSlot slot)
    {
        if (!memberCardCache.TryGetValue(row, out var presenter))
        {
            presenter = new ContentPresenter
            {
                Content = row,
                ContentTemplate = (DataTemplate)FindResource("MemberCardContentTemplate"),
                Focusable = false
            };
            memberCardCache[row] = presenter;
        }
        else if (!ReferenceEquals(presenter.Content, row))
        {
            presenter.Content = row;
        }

        if (ReferenceEquals(slot.Child, presenter)) return;
        if (VisualTreeHelper.GetParent(presenter) is Decorator visualHost && !ReferenceEquals(visualHost, slot))
            visualHost.Child = null;
        else if (presenter.Parent is Decorator logicalHost && !ReferenceEquals(logicalHost, slot))
            logicalHost.Child = null;
        slot.Child = presenter;
    }

    private void DisposeCachedCard(ActivityRowViewModel row)
    {
        if (!memberCardCache.Remove(row, out var presenter)) return;
        DetachCardPresenter(presenter);
    }

    private void ClearCachedCards()
    {
        if (memberCardCache.Count == 0) return;
        foreach (var presenter in memberCardCache.Values)
            DetachCardPresenter(presenter);
        memberCardCache.Clear();
    }

    private void DetachCardPresenter(ContentPresenter presenter)
    {
        if (FindDescendant<Button>(presenter, button => button.Name == "OverflowWho") is { } avatar)
            CloseAvatarHoverCard(avatar);
        if (VisualTreeHelper.GetParent(presenter) is Decorator visualHost)
            visualHost.Child = null;
        else if (presenter.Parent is Decorator logicalHost)
            logicalHost.Child = null;
        presenter.Content = null;
    }

    private void RebuildGroupedItems(IEnumerable? source)
    {
        var all = source?.OfType<ActivityRowViewModel>().ToList() ?? [];
        var currentSet = all.ToHashSet();
        foreach (var stale in watchedRows.Where(r => !currentSet.Contains(r)).ToArray())
        {
            PropertyChangedEventManager.RemoveHandler(stale, OnMemberRowPropertyChanged, string.Empty);
            watchedRows.Remove(stale);
            rowSectionState.Remove(stale);
            DisposeCachedCard(stale);
        }
        foreach (var row in all)
        {
            if (watchedRows.Add(row))
                PropertyChangedEventManager.AddHandler(row, OnMemberRowPropertyChanged, string.Empty);
        }

        var sections = all.ToLookup(row => row.ListSection);
        var desired = new List<object>(all.Count + 4);
        void AppendSection(MemberListSection section, MemberSectionHeader header, string titleKey)
        {
            if (!sections.Contains(section)) return;
            var rows = sections[section];
            header.Update(Loc.T(titleKey), rows.Count(), isFirst: desired.Count == 0);
            desired.Add(header);
            desired.AddRange(rows);
        }
        AppendSection(MemberListSection.Working, workingHeader, "Members.Section.Working");
        AppendSection(MemberListSection.Paused, pausedHeader, "Member.0063");
        AppendSection(MemberListSection.Idle, idleHeader, "Members.Section.Idle");
        AppendSection(MemberListSection.Abnormal, abnormalHeader, "Members.Section.Abnormal");

        // Working, paused and idle share the unified member card (cached per row across section moves).
        static MemberListSection TemplateFor(ActivityRowViewModel row) =>
            row.ListSection == MemberListSection.Abnormal ? MemberListSection.Abnormal : MemberListSection.Working;
        var focused = Keyboard.FocusedElement as UIElement;
        var restoreFocus = focused is not null && FindAncestor<ActivityOverflowView>(focused) == this;
        var mutated = false;
        var desiredSet = desired.ToHashSet(ReferenceEqualityComparer.Instance);
        for (var i = groupedMemberItems.Count - 1; i >= 0; i--)
        {
            var item = groupedMemberItems[i];
            if (!desiredSet.Contains(item)
                || (item is ActivityRowViewModel r && rowSectionState.TryGetValue(r, out var prevSection) && prevSection != TemplateFor(r)))
            {
                if (item is ActivityRowViewModel removed && (!desiredSet.Contains(item) || TemplateFor(removed) == MemberListSection.Abnormal))
                    DisposeCachedCard(removed);
                groupedMemberItems.RemoveAt(i);
                mutated = true;
            }
        }
        for (var i = 0; i < desired.Count; i++)
        {
            if (desired[i] is ActivityRowViewModel r) rowSectionState[r] = TemplateFor(r);
            if (i < groupedMemberItems.Count && ReferenceEquals(groupedMemberItems[i], desired[i])) continue;
            var at = groupedMemberItems.IndexOf(desired[i]);
            if (at >= 0) groupedMemberItems.Move(at, i);
            else groupedMemberItems.Insert(i, desired[i]);
            mutated = true;
        }

        if (mutated && restoreFocus && focused is not null && !ReferenceEquals(Keyboard.FocusedElement, focused))
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (IsLoaded && IsVisible && focused.IsVisible && focused.IsEnabled && focused.Focusable
                    && FindAncestor<ActivityOverflowView>(focused) == this
                    && (Keyboard.FocusedElement is null or Window))
                {
                    focused.Focus();
                }
            });
        }
    }

    private void OnMemberRowPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => OnMemberRowPropertyChanged(sender, args));
            return;
        }
        if (args.PropertyName is null or "" or nameof(ActivityRowViewModel.IsWorking) or nameof(ActivityRowViewModel.IsWorkingSection)
            or nameof(ActivityRowViewModel.IsIdleSection) or nameof(ActivityRowViewModel.IsAbnormalSection) or nameof(ActivityRowViewModel.ListSection)
            or nameof(ActivityRowViewModel.AvatarConnection) or nameof(ActivityRowViewModel.HasWorkspaceFailure)
            or nameof(ActivityRowViewModel.LiveActivity) or nameof(ActivityRowViewModel.HasWorkspaceWarning) or nameof(ActivityRowViewModel.HasTurn)
            or nameof(ActivityRowViewModel.TurnAction) or nameof(ActivityRowViewModel.TurnEnabled))
        {
            RebuildGroupedItems(MemberRows);
            UpdateTurnFeedback();
        }
    }

    private void UpdateTurnFeedback()
    {
        var error = !showingDraftMembers && !dismissedTurnError ? EffectiveGroup?.TurnControls?.Error : null;
        if (!string.IsNullOrWhiteSpace(error))
        {
            TurnFeedbackText = error;
            IsTurnFeedbackError = true;
            CanUndoPause = false;
            HasTurnFeedback = true;
            return;
        }

        if (trackedTurnRow is { } row)
        {
            if (row.TurnAction == "stopping" || (row.TurnAction == "stop" && trackedTurnPendingAction == "stop"))
            {
                if (row.TurnAction == "stopping") trackedTurnPendingAction = null;
                TurnFeedbackText = Loc.F("Members.Turn.StopSent", row.Name);
                IsTurnFeedbackError = false;
                CanUndoPause = false;
                HasTurnFeedback = true;
                return;
            }
            if (row.TurnAction == "resume")
            {
                trackedTurnPendingAction = null;
                TurnFeedbackText = Loc.F("Members.Turn.PausedUndo", row.Name);
                IsTurnFeedbackError = false;
                CanUndoPause = row.TurnEnabled;
                HasTurnFeedback = true;
                return;
            }
            if (row.TurnAction == "resuming" || trackedTurnPendingAction == "resume")
            {
                if (row.TurnAction == "resuming") trackedTurnPendingAction = null;
                TurnFeedbackText = Loc.T("Chat.0071");
                IsTurnFeedbackError = false;
                CanUndoPause = false;
                HasTurnFeedback = true;
                return;
            }
            trackedTurnRow = null;
            trackedTurnPendingAction = null;
        }

        TurnFeedbackText = string.Empty;
        IsTurnFeedbackError = false;
        CanUndoPause = false;
        HasTurnFeedback = false;
    }

    private void OnUndoResumeClick(object sender, RoutedEventArgs args)
    {
        if (trackedTurnRow is not { TurnAction: "resume", TurnEnabled: true } row) return;
        trackedTurnPendingAction = "resume";
        if (TurnRequested is { } handler)
            handler.Invoke(row);
        else if (EffectiveGroup is { } group)
            _ = group.Activity.ToggleTurnAsync(row);
        UpdateTurnFeedback();
        args.Handled = true;
    }

    private void OnDismissTurnFeedbackClick(object sender, RoutedEventArgs args)
    {
        trackedTurnRow = null;
        trackedTurnPendingAction = null;
        dismissedTurnError = true;
        UpdateTurnFeedback();
        args.Handled = true;
    }

    private void UpdateHeadingAndTools(object? host, GroupViewModel? group, IReadOnlyCollection<ActivityRowViewModel>? rows)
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

        var count = group?.IsNewConversation == true ? group.NewConversationMembers.Count : rows?.Count ?? group?.Members.Count ?? 0;
        var heading = Loc.F("Chat.0068", count);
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
        ObserveTurnControls(null);
        ObserveRows(null);
        foreach (var row in watchedRows)
            PropertyChangedEventManager.RemoveHandler(row, OnMemberRowPropertyChanged, string.Empty);
        watchedRows.Clear();
        rowSectionState.Clear();
        ClearCachedCards();
    }

    private void OnHostPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or "" or nameof(IChatHost.SelectedGroup) or nameof(MainWindowViewModel.ShowsGroupTools)
            or nameof(MainWindowViewModel.OpenMemberCommand))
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
        if (!ReferenceEquals(sender, observedGroup)) return;
        if (args.PropertyName is null or "" or nameof(GroupViewModel.IsNewConversation))
        {
            SyncContext();
            return;
        }
        if (args.PropertyName == nameof(GroupViewModel.WorkspaceSessions))
        {
            ObserveWorkspaceSessions(showingDraftMembers ? null : EffectiveGroup?.WorkspaceSessions);
        }
        if (args.PropertyName == nameof(GroupViewModel.TurnControls))
        {
            ObserveTurnControls(showingDraftMembers ? null : EffectiveGroup?.TurnControls);
            UpdateTurnFeedback();
        }
        if (args.PropertyName is nameof(GroupViewModel.Members) or nameof(GroupViewModel.MemberSummary)
            or nameof(GroupViewModel.DirectFriend))
        {
            UpdateHeadingAndTools(EffectiveHost, EffectiveGroup, MemberRows as IReadOnlyCollection<ActivityRowViewModel>);
        }
    }

    private void OnRowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        RebuildGroupedItems(MemberRows);
        UpdateHeadingAndTools(EffectiveHost, EffectiveGroup, MemberRows as IReadOnlyCollection<ActivityRowViewModel>);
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
        CloseAvatarHoverCard();
        CloseTaskDetailPopup(restoreFocus: false);
        CloseMemberDetailPopup(restoreFocus: false);
        CloseRequested?.Invoke();
    }

    private ICommand? ResolvePopOutCommand() => EffectiveHost switch
    {
        MainWindowViewModel main => main.PopOutCommand,
        ChatWindowViewModel chat => chat.PopOutCommand,
        { } host => TypeDescriptor.GetProperties(host)[nameof(MainWindowViewModel.PopOutCommand)]?.GetValue(host) as ICommand,
        _ => null
    };

    private void OnAvatarClick(object sender, RoutedEventArgs args)
    {
        CloseAvatarHoverCard(sender as Button);
        if (sender is Button { DataContext: ActivityRowViewModel { Member: { } member } } avatar)
        {
            CloseTaskDetailPopup(restoreFocus: false);
            memberDetailHost.Open(HostWindow(), EffectiveGroup, member, avatar);
        }
    }

    private void OnAvatarMouseEnter(object sender, MouseEventArgs args)
    {
        if (sender is not Button { ToolTip: System.Windows.Controls.ToolTip } avatar) return;
        if (!ReferenceEquals(activeHoverAvatar, avatar)) CloseAvatarHoverCard();
        pendingHoverAvatar = avatar;
        avatarHoverTimer.Stop();
        avatarHoverTimer.Start();
    }

    private void OnAvatarMouseLeave(object sender, MouseEventArgs args)
    {
        if (sender is not Button avatar || avatar.IsMouseOver) return;
        if (ReferenceEquals(pendingHoverAvatar, avatar))
        {
            pendingHoverAvatar = null;
            avatarHoverTimer.Stop();
        }
        if (ReferenceEquals(activeHoverAvatar, avatar) || avatar.ToolTip is System.Windows.Controls.ToolTip { IsOpen: true })
            CloseAvatarHoverCard(avatar);
    }

    private void OnAvatarPreviewMouseDown(object sender, MouseButtonEventArgs args)
    {
        CloseAvatarHoverCard(sender as Button);
    }

    private void OnAvatarHoverTick(object? sender, EventArgs args)
    {
        avatarHoverTimer.Stop();
        var avatar = pendingHoverAvatar;
        pendingHoverAvatar = null;
        if (avatar is null || !IsVisible || !avatar.IsLoaded || !avatar.IsVisible || !avatar.IsMouseOver
            || memberDetailHost.IsOpen || taskDetailHost.IsOpen
            || avatar.ToolTip is not System.Windows.Controls.ToolTip tip)
            return;

        if (!ReferenceEquals(activeHoverAvatar, avatar)) CloseAvatarHoverCard();
        tip.PlacementTarget = avatar;
        tip.IsOpen = true;
        activeHoverAvatar = avatar;
    }

    private void CloseAvatarHoverCard(Button? specific = null)
    {
        if (specific is null || ReferenceEquals(pendingHoverAvatar, specific))
        {
            pendingHoverAvatar = null;
            avatarHoverTimer.Stop();
        }
        if (activeHoverAvatar is { ToolTip: System.Windows.Controls.ToolTip activeTip }
            && (specific is null || ReferenceEquals(activeHoverAvatar, specific)))
        {
            if (activeTip.IsOpen) activeTip.IsOpen = false;
            activeTip.ClearValue(System.Windows.Controls.ToolTip.PlacementTargetProperty);
            activeHoverAvatar = null;
        }
        if (specific?.ToolTip is System.Windows.Controls.ToolTip specificTip && specificTip.IsOpen)
        {
            specificTip.IsOpen = false;
            specificTip.ClearValue(System.Windows.Controls.ToolTip.PlacementTargetProperty);
        }
    }

    private void OnOverflowScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (Math.Abs(args.VerticalChange) > 0.1 || Math.Abs(args.HorizontalChange) > 0.1)
            CloseAvatarHoverCard();
    }

    private void OnInviteClick(object sender, RoutedEventArgs args)
    {
        CloseMemberDetailPopup(restoreFocus: false);
        if (!KeepOpenOnNavigation && CloseRequested is not null)
        {
            // Let Button.Command open the invite dialog before the popup closes.
            Dispatcher.BeginInvoke(() => CloseRequested?.Invoke());
        }
    }

    private void OnRecoverWorkspaceClick(object sender, RoutedEventArgs args)
    {
        CloseMemberDetailPopup(restoreFocus: false);
        if (sender is FrameworkElement { DataContext: ActivityRowViewModel { WorkspaceFailure: { } failure } }
            && EffectiveGroup is { } group)
            failure.OpenPrimaryRecovery(HostWindow(), Members.MemberMenu.CaptureHostScope(this, group));
    }
    private void OnRowTurnClick(object sender, RoutedEventArgs args)
    {
        CloseMemberDetailPopup(restoreFocus: false);
        if (sender is not FrameworkElement { DataContext: ActivityRowViewModel row })
        {
            return;
        }

        trackedTurnRow = row;
        trackedTurnPendingAction = row.TurnAction;
        dismissedTurnError = false;
        if (TurnRequested is { } handler)
        {
            handler.Invoke(row);
        }
        else if (EffectiveGroup is { } group)
        {
            _ = group.Activity.ToggleTurnAsync(row);
        }
        UpdateTurnFeedback();
    }

    private void OnRowMenuOpened(object sender, RoutedEventArgs args)
    {
        CloseAvatarHoverCard();
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: ActivityRowViewModel { Member: { } member } } } menu)
        {
            return;
        }

        Members.MemberMenu.Build(menu, EffectiveGroup, member, openDetail: null, restarted: restarted =>
        {
            trackingSessionFeedback = restarted;
            if (SessionFeedback is null) return;
            SessionFeedback.Visibility = restarted && !string.IsNullOrEmpty(EffectiveGroup?.WorkspaceSessions?.ActionableFeedbackText)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }, includeConversationShortcuts: false);
    }

    private void OnKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape)
        {
            return;
        }

        if (activeHoverAvatar is { ToolTip: System.Windows.Controls.ToolTip { IsOpen: true } })
        {
            CloseAvatarHoverCard();
            args.Handled = true;
            return;
        }

        if (memberDetailHost.IsOpen)
        {
            memberDetailHost.Close(restoreFocus: true);
            args.Handled = true;
            return;
        }

        if (taskDetailHost.IsOpen)
        {
            taskDetailHost.Close(restoreFocus: true);
            args.Handled = true;
            return;
        }

        if (isShowingBackgroundTasks)
        {
            ShowMembers(restoreFocus: true);
            args.Handled = true;
            return;
        }

        if (KeepOpenOnNavigation && EnsureHostVisible is null) return;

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

public sealed class MemberSectionHeader : Mvvm.ObservableObject
{
    private string title;
    private int count;
    private bool isFirst;

    public MemberSectionHeader(string title, int count, bool isFirst)
    {
        this.title = title;
        this.count = count;
        this.isFirst = isFirst;
    }

    public string Title => title;
    public int Count => count;
    public Thickness TopMargin => isFirst ? new Thickness(8, 4, 8, 4) : new Thickness(8, 12, 8, 4);

    public void Update(string title, int count, bool isFirst)
    {
        var changed = this.title != title || this.count != count || this.isFirst != isFirst;
        if (!changed) return;
        this.title = title;
        this.count = count;
        this.isFirst = isFirst;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(TopMargin));
    }
}

internal sealed class MemberCardSlot : Decorator
{
    public MemberCardSlot()
    {
        DataContextChanged += (_, _) => AttachToOwner();
        Loaded += (_, _) => AttachToOwner();
    }

    protected override void OnVisualParentChanged(DependencyObject oldParent)
    {
        base.OnVisualParentChanged(oldParent);
        if (VisualTreeHelper.GetParent(this) is null)
        {
            if (Child is not null) Child = null;
            return;
        }

        AttachToOwner();
    }

    private void AttachToOwner()
    {
        if (DataContext is not ActivityRowViewModel row) return;
        for (var node = VisualTreeHelper.GetParent(this); node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ActivityOverflowView owner)
            {
                owner.AttachMemberCard(row, this);
                return;
            }
        }
    }
}

public sealed class MemberSectionTemplateSelector : DataTemplateSelector
{
    public DataTemplate? HeaderTemplate { get; set; }
    public DataTemplate? WorkingTemplate { get; set; }
    public DataTemplate? IdleTemplate { get; set; }
    public DataTemplate? AbnormalTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object? item, DependencyObject container) => item switch
    {
        MemberSectionHeader => HeaderTemplate,
        ActivityRowViewModel { ListSection: MemberListSection.Abnormal } => AbnormalTemplate,
        ActivityRowViewModel { ListSection: MemberListSection.Idle } => IdleTemplate ?? WorkingTemplate,
        ActivityRowViewModel => WorkingTemplate,
        _ => base.SelectTemplate(item, container)
    };
}
