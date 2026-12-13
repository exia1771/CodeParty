using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Members;

namespace HarnessHub.Client.Views.Chat;

/// <summary>Keep the vertical wheel bubbling to the conversation, even over a marker.</summary>
public sealed class HistoryMarkerScroller : ScrollViewer
{
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Shift || ScrollableWidth <= 0) return;
        if (e.Delta < 0) LineRight();
        else LineLeft();
        e.Handled = true;
    }
}

public sealed class NavigationTargetRoutedEventArgs(RoutedEvent routedEvent, ChatNavigationTarget target) : RoutedEventArgs(routedEvent)
{
    public ChatNavigationTarget Target { get; } = target;
}

public sealed class MessageIdRoutedEventArgs(RoutedEvent routedEvent, Guid messageId) : RoutedEventArgs(routedEvent)
{
    public Guid MessageId { get; } = messageId;
}

public sealed class WorkspaceFailureRoutedEventArgs(RoutedEvent routedEvent, WorkspaceFailureRow failure) : RoutedEventArgs(routedEvent)
{
    public WorkspaceFailureRow Failure { get; } = failure;
}

public sealed class MemberRoutedEventArgs(RoutedEvent routedEvent, MemberViewModel member) : RoutedEventArgs(routedEvent)
{
    public MemberViewModel Member { get; } = member;
}

public sealed class RoundFlyoutRoutedEventArgs(
    RoutedEvent routedEvent,
    FriendActivityBubbleViewModel bubble,
    ActivityFlyoutMode mode,
    FrameworkElement anchor) : RoutedEventArgs(routedEvent)
{
    public FriendActivityBubbleViewModel Bubble { get; } = bubble;
    public ActivityFlyoutMode Mode { get; } = mode;
    public FrameworkElement Anchor { get; } = anchor;
}

public sealed class BackgroundTaskRoutedEventArgs(
    RoutedEvent routedEvent,
    BackgroundTaskItemViewModel? task,
    FrameworkElement? anchor,
    Guid? agentId = null) : RoutedEventArgs(routedEvent)
{
    public Guid? AgentId { get; } = agentId;
    public BackgroundTaskItemViewModel? Task { get; } = task;
    public FrameworkElement? Anchor { get; } = anchor;
}

public partial class FriendActivityBubbleView : UserControl
{
    public static readonly RoutedEvent ViewInListRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(ViewInListRequested), RoutingStrategy.Bubble, typeof(EventHandler<NavigationTargetRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public static readonly RoutedEvent JumpToMessageRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(JumpToMessageRequested), RoutingStrategy.Bubble, typeof(EventHandler<MessageIdRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public static readonly RoutedEvent RecoverWorkspaceRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(RecoverWorkspaceRequested), RoutingStrategy.Bubble, typeof(EventHandler<WorkspaceFailureRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public static readonly RoutedEvent OpenActivityDetailRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(OpenActivityDetailRequested), RoutingStrategy.Bubble, typeof(EventHandler<MemberRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public static readonly RoutedEvent OpenModelPickerRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(OpenModelPickerRequested), RoutingStrategy.Bubble, typeof(EventHandler<MemberRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public static readonly RoutedEvent OpenRoundFlyoutRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(OpenRoundFlyoutRequested), RoutingStrategy.Bubble, typeof(EventHandler<RoundFlyoutRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public static readonly RoutedEvent OpenSubagentRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(OpenSubagentRequested), RoutingStrategy.Bubble, typeof(EventHandler<BackgroundTaskRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public static readonly RoutedEvent OpenCommandTaskRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(OpenCommandTaskRequested), RoutingStrategy.Bubble, typeof(EventHandler<BackgroundTaskRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public static readonly RoutedEvent OpenBackgroundTasksPanelRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(OpenBackgroundTasksPanelRequested), RoutingStrategy.Bubble, typeof(EventHandler<BackgroundTaskRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public event EventHandler<NavigationTargetRoutedEventArgs> ViewInListRequested
    {
        add => AddHandler(ViewInListRequestedEvent, value);
        remove => RemoveHandler(ViewInListRequestedEvent, value);
    }

    public event EventHandler<MessageIdRoutedEventArgs> JumpToMessageRequested
    {
        add => AddHandler(JumpToMessageRequestedEvent, value);
        remove => RemoveHandler(JumpToMessageRequestedEvent, value);
    }

    public event EventHandler<WorkspaceFailureRoutedEventArgs> RecoverWorkspaceRequested
    {
        add => AddHandler(RecoverWorkspaceRequestedEvent, value);
        remove => RemoveHandler(RecoverWorkspaceRequestedEvent, value);
    }

    public event EventHandler<MemberRoutedEventArgs> OpenActivityDetailRequested
    {
        add => AddHandler(OpenActivityDetailRequestedEvent, value);
        remove => RemoveHandler(OpenActivityDetailRequestedEvent, value);
    }

    public event EventHandler<MemberRoutedEventArgs> OpenModelPickerRequested
    {
        add => AddHandler(OpenModelPickerRequestedEvent, value);
        remove => RemoveHandler(OpenModelPickerRequestedEvent, value);
    }

    public event EventHandler<RoundFlyoutRoutedEventArgs> OpenRoundFlyoutRequested
    {
        add => AddHandler(OpenRoundFlyoutRequestedEvent, value);
        remove => RemoveHandler(OpenRoundFlyoutRequestedEvent, value);
    }

    public event EventHandler<BackgroundTaskRoutedEventArgs> OpenSubagentRequested
    {
        add => AddHandler(OpenSubagentRequestedEvent, value);
        remove => RemoveHandler(OpenSubagentRequestedEvent, value);
    }

    public event EventHandler<BackgroundTaskRoutedEventArgs> OpenCommandTaskRequested
    {
        add => AddHandler(OpenCommandTaskRequestedEvent, value);
        remove => RemoveHandler(OpenCommandTaskRequestedEvent, value);
    }

    public event EventHandler<BackgroundTaskRoutedEventArgs> OpenBackgroundTasksPanelRequested
    {
        add => AddHandler(OpenBackgroundTasksPanelRequestedEvent, value);
        remove => RemoveHandler(OpenBackgroundTasksPanelRequestedEvent, value);
    }

    public FriendActivityBubbleView()
    {
        InitializeComponent();
        ActivityBodyFold.Attach(BodyText, BodyViewport, BodyToggle);
        Unloaded += (_, _) => DetachMetricHost();
    }

    private FriendActivityBubbleViewModel? Bubble => DataContext as FriendActivityBubbleViewModel;

    private BubbleHistoryEntryViewModel? visibleSelection;

    private void OnHistoryClick(object sender, RoutedEventArgs args)
    {
        if (args.OriginalSource is Button) KeepHistoryVisible();
    }

    private void KeepHistoryVisible()
    {
        ChatScroll.HoldExpansion(HistoryNavigation);
        var owner = Bubble;
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (Bubble == owner && HistoryNavigation.IsVisible)
                HistoryNavigation.BringIntoView(new Rect(0, -36, HistoryNavigation.ActualWidth, HistoryNavigation.ActualHeight + 80));
        });
    }

    private void OnHistoryKeyDown(object sender, KeyEventArgs args)
    {
        if (Bubble is not { ShowsHistoryNavigation: true } bubble || Keyboard.Modifiers != ModifierKeys.None) return;
        var index = (args.OriginalSource as Button)?.DataContext is BubbleHistoryEntryViewModel item
            ? item.Index : bubble.SelectedIndex;
        switch (args.Key)
        {
            case Key.Home: index = 0; break;
            case Key.End: index = bubble.TotalEntryCount - 1; break;
            case Key.Left: index = Math.Max(0, index - 1); break;
            case Key.Right: index = Math.Min(bubble.TotalEntryCount - 1, index + 1); break;
            default: return;
        }
        args.Handled = true;
        KeepHistoryVisible();
        bubble.SelectEntry(index);
        if (HistorySegmentsBar.ItemContainerGenerator.ContainerFromIndex(index) is ContentPresenter container)
            container.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        RevealSelectedMarker();
    }

    private void OnHistorySelectionChanged(object sender, System.Windows.Data.DataTransferEventArgs args)
    {
        if (args.TargetObject != HistorySegmentsBar || visibleSelection == Bubble?.CurrentEntry) return;
        visibleSelection = Bubble?.CurrentEntry;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RevealSelectedMarker);
    }

    private void OnHistoryScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (args.ViewportWidthChange != 0 || args.ExtentWidthChange != 0) RevealSelectedMarker();
    }

    private void RevealSelectedMarker()
    {
        if (Bubble is not { ShowsHistoryNavigation: true } bubble || HistoryViewport.ScrollableWidth <= 0 ||
            HistorySegmentsBar.ItemContainerGenerator.ContainerFromIndex(bubble.SelectedIndex) is not FrameworkElement marker) return;
        var x = marker.TranslatePoint(default, HistorySegmentsBar).X;
        if (x < HistoryViewport.HorizontalOffset)
            HistoryViewport.ScrollToHorizontalOffset(x);
        else if (x + marker.ActualWidth > HistoryViewport.HorizontalOffset + HistoryViewport.ViewportWidth)
            HistoryViewport.ScrollToHorizontalOffset(x + marker.ActualWidth - HistoryViewport.ViewportWidth);
    }

    private IChatHost? FindHost()
    {
        for (DependencyObject? current = this; current is not null; current = System.Windows.Media.VisualTreeHelper.GetParent(current))
        {
            if (current is ChatView view) return view.DataContext as IChatHost;
        }
        return null;
    }

    private ICommand? ResolveOpenMemberCommand()
    {
        var host = FindHost();
        return (host as MainWindowViewModel)?.OpenMemberCommand
            ?? (host as ChatWindowViewModel)?.OpenMemberCommand
            ?? Bubble?.Group.OpenMemberCommand;
    }

    private void OnAvatarClick(object sender, RoutedEventArgs args)
    {
        if (Bubble?.Member is not { } member) return;
        if (ResolveOpenMemberCommand() is { } command && command.CanExecute(member))
            command.Execute(member);
    }

    private void OnAvatarMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;
        if (Bubble is not { } bubble)
        {
            menu.Items.Clear();
            menu.IsOpen = false;
            return;
        }
        MemberMenu.Build(menu, bubble.Group, bubble.Member, ResolveOpenMemberCommand(),
            openModelPicker: () => RaiseEvent(new MemberRoutedEventArgs(OpenModelPickerRequestedEvent, bubble.Member)),
            host: FindHost());
    }

    private void OnBubbleMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;
        menu.Items.Clear();
        if (Bubble is not { CurrentMessage: { } message, Group: { } group })
        {
            menu.IsOpen = false;
            return;
        }

        if (message.IsFailed)
        {
            menu.Items.Add(new MenuItem
            {
                Header = Loc.T("Chat.0588"),
                Command = ChatView.RetryMessageCommand,
                CommandParameter = message,
                CommandTarget = BubbleSurface
            });
        }
        if (message.ShowsReplyAction)
        {
            menu.Items.Add(new MenuItem
            {
                Header = Loc.T("Chat.0063"),
                Command = group.ReplyCommand,
                CommandParameter = message,
                InputGestureText = "Enter"
            });
        }
        if (message.HasBody)
        {
            menu.Items.Add(new MenuItem
            {
                Header = Loc.T("Chat.0809"),
                Command = group.QuoteCommand,
                CommandParameter = message
            });
        }
        menu.Items.Add(new MenuItem
        {
            Header = Loc.T("Chat.0064"),
            Command = group.CopyCommand,
            CommandParameter = message
        });
        if (message.ShowsThreadToggle)
        {
            menu.Items.Add(new MenuItem
            {
                Header = message.ThreadToggleText,
                Command = group.ToggleThreadCommand,
                CommandParameter = message
            });
        }
        if (menu.Items.Count == 0) menu.IsOpen = false;
    }

    private void OnBubbleColumnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.WidthChanged) ProcessFooter.MinWidth = Math.Clamp(args.NewSize.Width - 2, 0, 492);
    }

    private void OnPendingRowSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!args.WidthChanged) return;
        var stacked = args.NewSize.Width < 480;
        DockPanel.SetDock(PendingActions, stacked ? Dock.Bottom : Dock.Right);
        PendingActions.Margin = stacked ? new Thickness(0, 8, 0, 0) : new Thickness(14, 0, 0, 0);
    }

    private void OnStepClick(object sender, RoutedEventArgs args)
    {
        if (Bubble is not { HasStep: true } bubble || sender is not FrameworkElement anchor) return;
        RaiseEvent(new RoundFlyoutRoutedEventArgs(OpenRoundFlyoutRequestedEvent, bubble, ActivityFlyoutMode.Plan, anchor));
    }

    private void OnToolsClick(object sender, RoutedEventArgs args)
    {
        if (Bubble is not { HasTools: true } bubble || sender is not FrameworkElement anchor) return;
        RaiseEvent(new RoundFlyoutRoutedEventArgs(OpenRoundFlyoutRequestedEvent, bubble, ActivityFlyoutMode.Activity, anchor));
    }

    private void OnSubagentsClick(object sender, RoutedEventArgs args)
    {
        if (Bubble is not { SubagentTasks: { Count: > 0 } tasks } || sender is not FrameworkElement anchor) return;
        if (tasks.Count == 1)
        {
            RaiseEvent(new BackgroundTaskRoutedEventArgs(OpenSubagentRequestedEvent, tasks[0], anchor));
            return;
        }
        OpenTaskPickerMenu(anchor, tasks);
    }

    private void OnBackgroundTasksClick(object sender, RoutedEventArgs args)
    {
        if (Bubble is not { BackgroundCommandTasks: { Count: > 0 } tasks } || sender is not FrameworkElement anchor) return;
        if (tasks.Count == 1)
        {
            var single = tasks[0];
            RaiseEvent(new BackgroundTaskRoutedEventArgs(
                single.IsCommand ? OpenCommandTaskRequestedEvent : OpenBackgroundTasksPanelRequestedEvent,
                single, anchor));
            return;
        }
        OpenTaskPickerMenu(anchor, tasks);
    }

    private void OpenTaskPickerMenu(FrameworkElement anchor, IReadOnlyList<BackgroundTaskItemViewModel> tasks)
    {
        var agentId = tasks[0].Owner.AgentId;
        var menu = new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty, "Brush.Surface.Card");
        menu.SetResourceReference(Control.BorderBrushProperty, "Brush.Border");
        menu.SetResourceReference(Control.ForegroundProperty, "Brush.Text");

        foreach (var task in tasks)
        {
            var item = new MenuItem
            {
                Header = task,
                HeaderTemplate = (DataTemplate)FindResource("TaskMenuHeader"),
                Icon = new HubIcon { Kind = task.KindIcon, Width = 13, Height = 13 }
            };
            System.Windows.Automation.AutomationProperties.SetName(item, task.WindowTitle);
            item.Click += (_, _) =>
            {
                var routed = task.IsSubagent
                    ? OpenSubagentRequestedEvent
                    : task.IsCommand
                        ? OpenCommandTaskRequestedEvent
                        : OpenBackgroundTasksPanelRequestedEvent;
                RaiseEvent(new BackgroundTaskRoutedEventArgs(routed, task, anchor));
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var openAll = new MenuItem
        {
            Header = Loc.T("Chat.Activity.OpenAllBackground"),
            Icon = new HubIcon { Kind = "Tasks", Width = 13, Height = 13 }
        };
        openAll.Click += (_, _) =>
            RaiseEvent(new BackgroundTaskRoutedEventArgs(OpenBackgroundTasksPanelRequestedEvent, null, anchor, agentId));
        menu.Items.Add(openAll);

        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    private Popup? metricPopup;
    private FrameworkElement? metricAnchor;
    private bool closingMetricPopup;
    private bool metricDismissedByPress;
    private FrameworkElement? metricDismissedAnchor;
    private Window? metricHost;
    private MouseButtonEventHandler? metricHostUp;
    private MouseButtonEventHandler? metricHostDown;

    /// <summary>
    /// 状态栏徽标的点击浮窗（2026-12-13 Exia：“这些状态栏不要使用悬浮提示了……改为一种 popup 点击提示，增加对应的图标等富文本，排列整齐”）。
    /// 悬浮只留一行用途说明；详情在这里按「图标 · 名称 · 值」三列对齐，空值不占行。
    /// 浮窗等这次按下结束才打开：按下途中会话列表会先拿走、再释放鼠标捕获，浮窗此时打开就拿不到捕获，
    /// 点击外部收起会失效。StaysOpen=False 的浮窗被同一次按下收起后，这次点击仍会交给徽标，所以再点同一个徽标是收起而不是立刻重开。
    /// </summary>
    private void OpenMetricPopup(object sender, MouseButtonEventArgs args, string icon, string title,
        IReadOnlyList<(string Icon, string Label, string Value)> rows)
    {
        if (args.ChangedButton != MouseButton.Left || sender is not FrameworkElement anchor) return;
        args.Handled = true;

        // 这次按下先把浮窗收起、又落到同一个徽标上：保持收起，不重开。
        if (metricDismissedByPress && ReferenceEquals(metricDismissedAnchor, anchor))
        {
            metricDismissedByPress = false;
            metricDismissedAnchor = null;
            return;
        }

        // 浮窗还开着：这次点击是收起。
        if (ReferenceEquals(metricAnchor, anchor) && metricPopup is { IsOpen: true })
        {
            CloseMetricPopup();
            return;
        }

        CloseMetricPopup();
        var popup = new MetricPopup
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            Child = BuildMetricCard(icon, title, rows)
        };
        popup.Dismissed += () =>
        {
            // 不是我们自己收起的：记下是哪个徽标的浮窗，等这次按下结束再清（Closed 要等淡出动画）。
            if (closingMetricPopup || !ReferenceEquals(metricPopup, popup)) return;
            metricDismissedByPress = true;
            metricDismissedAnchor = anchor;
        };
        popup.Closed += (_, _) =>
        {
            // 只认自己还持有的那个浮窗；切换或收起时已经记过账的关闭不再覆盖。
            if (!ReferenceEquals(metricPopup, popup)) return;
            metricPopup = null;
            metricAnchor = null;
        };
        metricPopup = popup;
        metricAnchor = anchor;
        AttachMetricHost();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (ReferenceEquals(metricPopup, popup)) popup.IsOpen = true;
        });
    }

    private void CloseMetricPopup()
    {
        var popup = metricPopup;
        metricPopup = null;
        metricAnchor = null;
        if (popup is not { IsOpen: true }) return;
        closingMetricPopup = true;
        popup.IsOpen = false;
        closingMetricPopup = false;
    }

    private void AttachMetricHost()
    {
        if (Window.GetWindow(this) is not { } host || ReferenceEquals(host, metricHost)) return;
        DetachMetricHost();
        metricHost = host;
        metricHostUp = OnMetricHostMouseUp;
        metricHostDown = OnMetricHostMouseDown;
        host.AddHandler(UIElement.MouseLeftButtonUpEvent, metricHostUp, true);
        host.AddHandler(UIElement.MouseLeftButtonDownEvent, metricHostDown, true);
    }

    private void DetachMetricHost()
    {
        if (metricHost is not { } host) return;
        if (metricHostUp is { } up) host.RemoveHandler(UIElement.MouseLeftButtonUpEvent, up);
        if (metricHostDown is { } down) host.RemoveHandler(UIElement.MouseLeftButtonDownEvent, down);
        metricHost = null;
        metricHostUp = null;
        metricHostDown = null;
    }

    /// <summary>这次按下结束：之后落到徽标上的点击是新的一次按下。</summary>
    private void OnMetricHostMouseUp(object sender, MouseButtonEventArgs args)
    {
        metricDismissedByPress = false;
        metricDismissedAnchor = null;
    }

    /// <summary>浮窗被这次按下收起、但按下不在那个徽标上：之后的点击不算同一次按下。</summary>
    private void OnMetricHostMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (metricDismissedAnchor is not { } anchor || IsWithin(args.OriginalSource, anchor)) return;
        metricDismissedByPress = false;
        metricDismissedAnchor = null;
    }

    private static bool IsWithin(object? source, DependencyObject ancestor)
    {
        for (var node = source as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, ancestor)) return true;
        }

        return false;
    }

    /// <summary>浮窗：IsOpen 变成 false 的那一刻同步通知（Closed 要等淡出动画才触发）。</summary>
    private sealed class MetricPopup : Popup
    {
        public event Action? Dismissed;

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == IsOpenProperty && e.NewValue is false) Dismissed?.Invoke();
        }
    }

    private static Border BuildMetricCard(string icon, string title, IReadOnlyList<(string Icon, string Label, string Value)> rows)
    {
        var grid = new Grid { MinWidth = 220, MaxWidth = 320 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleIcon = new HubIcon { Kind = icon, Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(titleIcon, 0);
        var titleText = new TextBlock
        {
            Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(6, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleText, 1);
        Grid.SetColumnSpan(titleText, 2);
        grid.Children.Add(titleIcon);
        grid.Children.Add(titleText);

        var row = 1;
        foreach (var (rowIcon, label, value) in rows)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var glyph = new HubIcon { Kind = rowIcon, Width = 13, Height = 13, Margin = new Thickness(0, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            Grid.SetRow(glyph, row);
            Grid.SetColumn(glyph, 0);
            var name = new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(6, 1, 12, 0), VerticalAlignment = VerticalAlignment.Top };
            name.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
            Grid.SetRow(name, row);
            Grid.SetColumn(name, 1);
            var text = new TextBlock { Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0), VerticalAlignment = VerticalAlignment.Top };
            text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 2);
            grid.Children.Add(glyph);
            grid.Children.Add(name);
            grid.Children.Add(text);
            row++;
        }

        var card = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 10, 12, 10), BorderThickness = new Thickness(1), Child = grid };
        card.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        card.SetResourceReference(EffectProperty, "Effect.Floating");
        return card;
    }

    private void OnElapsedClick(object sender, MouseButtonEventArgs args) => OpenMetricPopup(sender, args, "Clock", Loc.T("Chat.Activity.Elapsed"),
        [("Clock", Loc.T("Chat.Activity.Elapsed"), Bubble?.ElapsedText ?? string.Empty)]);

    private void OnContextClick(object sender, MouseButtonEventArgs args) => OpenMetricPopup(sender, args, "Token", Loc.T("Chat.Activity.ContextLabel"),
        [("Token", Loc.T("Chat.Activity.ContextLabel"), Bubble?.LiveContextText ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.LiveContextDetail ?? string.Empty)]);

    private void OnCacheHitClick(object sender, MouseButtonEventArgs args) => OpenMetricPopup(sender, args, "Cache", Loc.T("Chat.Activity.CacheHitLabel"),
        [("Cache", Bubble?.LiveCacheHitLabel ?? Loc.T("Chat.Activity.CacheHitLabel"), Bubble?.LiveCacheHitText ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.LiveCacheHitDetail ?? string.Empty)]);

    private void OnSnapshotContextClick(object sender, MouseButtonEventArgs args) => OpenMetricPopup(sender, args, "Token", Loc.T("Chat.Activity.ContextLabel"),
        [("Token", Loc.T("Chat.Activity.ContextLabel"), Bubble?.SnapshotContextText ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.SnapshotContextDetail ?? string.Empty)]);

    private void OnSnapshotCacheHitClick(object sender, MouseButtonEventArgs args) => OpenMetricPopup(sender, args, "Cache", Loc.T("Chat.Activity.CacheHitLabel"),
        [("Cache", Bubble?.SnapshotCacheHitLabel ?? Loc.T("Chat.Activity.CacheHitLabel"), Bubble?.SnapshotCacheHitText ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.SnapshotCacheHitDetail ?? string.Empty)]);

    private void OnThroughputClick(object sender, MouseButtonEventArgs args) => OpenMetricPopup(sender, args, Bubble?.ModelSpeedIcon ?? "Speedometer", Loc.T("Chat.Activity.SpeedLabel"),
        [("Speedometer", Loc.T("Chat.Activity.SpeedLabel"), Bubble?.LiveThroughputLine ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.LiveThroughputDetail ?? string.Empty)]);

    private void OnRecordedSpeedClick(object sender, MouseButtonEventArgs args) => OpenMetricPopup(sender, args, "Speedometer", Loc.T("Chat.Activity.LastSpeed"),
        [("Speedometer", Loc.T("Chat.Activity.LastSpeed"), Bubble?.RecordedSpeed ?? string.Empty)]);

    private void OnRecordedUsageClick(object sender, MouseButtonEventArgs args) => OpenMetricPopup(sender, args, "BarChart", Loc.T("Chat.Activity.RecordedUsageLabel"),
        [("BarChart", Loc.T("Chat.Activity.RecordedUsageLabel"), Bubble?.RecordedUsageCountText ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.RecordedUsageSummaryText ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.RecordedUsageMoreHint ?? string.Empty)]);

    private void OnPendingModelSwitchClick(object sender, MouseButtonEventArgs args) => OpenMetricPopup(sender, args, "Warning", Loc.T("Chat.Activity.ModelSwitchLabel"),
        [("Warning", Loc.T("Chat.Activity.ModelSwitchLabel"), Bubble?.PendingModelSwitchTip ?? string.Empty)]);

    private void OnLocateInChatClick(object sender, RoutedEventArgs args)
    {
        if (Bubble?.LocateMessageTargetId is not { } targetId) return;
        RaiseEvent(new MessageIdRoutedEventArgs(JumpToMessageRequestedEvent, targetId));
    }

    private void OnQuoteClick(object sender, RoutedEventArgs args)
    {
        if (Bubble?.CurrentMessage?.QuoteJumpTargetId is not { } targetId) return;
        RaiseEvent(new MessageIdRoutedEventArgs(JumpToMessageRequestedEvent, targetId));
    }

    private void OnLocateUnloadedAnchorClick(object sender, RoutedEventArgs args)
    {
        if (Bubble?.UnloadedAnchorMessageId is not { } targetId) return;
        RaiseEvent(new MessageIdRoutedEventArgs(JumpToMessageRequestedEvent, targetId));
    }

    private void OnRecoverWorkspaceClick(object sender, RoutedEventArgs args)
    {
        if (Bubble?.WorkspaceFailure is not { } failure) return;
        RaiseEvent(new WorkspaceFailureRoutedEventArgs(RecoverWorkspaceRequestedEvent, failure));
    }

    private void OnCopyPendingCommand(object sender, RoutedEventArgs args)
    {
        if (Bubble?.ActivePendingInteraction is { HasActionCommandText: true } card)
            Presentation.ClipboardText.TrySet(card.ActionCommandText);
    }
}
