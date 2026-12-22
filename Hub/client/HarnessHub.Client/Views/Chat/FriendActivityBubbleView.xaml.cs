using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

public sealed class MessageIdRoutedEventArgs(RoutedEvent routedEvent, Guid messageId) : RoutedEventArgs(routedEvent)
{
    public Guid MessageId { get; } = messageId;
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
    RoutedEvent routedEvent, BackgroundTaskItemViewModel task, FrameworkElement? anchor = null) : RoutedEventArgs(routedEvent)
{
    public BackgroundTaskItemViewModel Task { get; } = task;
    public FrameworkElement? Anchor { get; } = anchor;
}

public partial class FriendActivityBubbleView : UserControl
{
    public static readonly RoutedEvent JumpToMessageRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(JumpToMessageRequested), RoutingStrategy.Bubble, typeof(EventHandler<MessageIdRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public static readonly RoutedEvent OpenRoundFlyoutRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(OpenRoundFlyoutRequested), RoutingStrategy.Bubble, typeof(EventHandler<RoundFlyoutRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public static readonly RoutedEvent OpenSubagentRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(OpenSubagentRequested), RoutingStrategy.Bubble, typeof(EventHandler<BackgroundTaskRoutedEventArgs>), typeof(FriendActivityBubbleView));

    public event EventHandler<MessageIdRoutedEventArgs> JumpToMessageRequested
    {
        add => AddHandler(JumpToMessageRequestedEvent, value);
        remove => RemoveHandler(JumpToMessageRequestedEvent, value);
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

    public FriendActivityBubbleView()
    {
        InitializeComponent();
        Unloaded += (_, _) => { CloseMetricPopup(); DetachMetricHost(); };
        DataContextChanged += (_, _) => CloseMetricPopup();
        IsVisibleChanged += (_, _) => { if (!IsVisible) CloseMetricPopup(); };
    }

    private FriendActivityBubbleViewModel? Bubble => DataContext as FriendActivityBubbleViewModel;

    private void OnSubagentItemClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: BackgroundTaskItemViewModel task } anchor)
        {
            RaiseEvent(new BackgroundTaskRoutedEventArgs(OpenSubagentRequestedEvent, task, anchor));
            args.Handled = true;
        }
    }

    private void OnPendingClick(object sender, RoutedEventArgs args)
    {
        if (Bubble?.ActivePendingInteraction is { } card)
            RaiseEvent(new MessageIdRoutedEventArgs(JumpToMessageRequestedEvent, card.MessageId));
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

    private void OpenTaskPickerMenu(FrameworkElement anchor, IReadOnlyList<BackgroundTaskItemViewModel> tasks)
    {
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
                // Defer past ContextMenu teardown so exiting MenuMode does not steal focus from the opened in-place popup.
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (IsLoaded && IsVisible)
                        RaiseEvent(new BackgroundTaskRoutedEventArgs(OpenSubagentRequestedEvent, task, anchor));
                });
            };
            menu.Items.Add(item);
        }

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
    private KeyEventHandler? metricHostKeyDown;

    /// <summary>
    /// 状态栏徽标的点击浮窗（2026-12-13 Exia：“这些状态栏不要使用悬浮提示了……改为一种 popup 点击提示，增加对应的图标等富文本，排列整齐”）。
    /// 悬浮只留一行用途说明；详情在这里按「图标 · 名称 · 值」三列对齐，空值不占行。
    /// 浮窗等这次按下结束才打开：按下途中会话列表会先拿走、再释放鼠标捕获，浮窗此时打开就拿不到捕获，
    /// 点击外部收起会失效。StaysOpen=False 的浮窗被同一次按下收起后，这次点击仍会交给徽标，所以再点同一个徽标是收起而不是立刻重开。
    /// </summary>
    private void OpenMetricPopup(object sender, RoutedEventArgs args, string icon, string title,
        IReadOnlyList<(string Icon, string Label, string Value)> rows)
    {
        if (sender is not FrameworkElement anchor) return;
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
        metricHostKeyDown = OnMetricHostPreviewKeyDown;
        host.AddHandler(UIElement.MouseLeftButtonUpEvent, metricHostUp, true);
        host.AddHandler(UIElement.MouseLeftButtonDownEvent, metricHostDown, true);
        host.AddHandler(UIElement.PreviewKeyDownEvent, metricHostKeyDown, true);
        host.Deactivated += OnMetricHostDeactivated;
    }

    private void DetachMetricHost()
    {
        if (metricHost is not { } host) return;
        if (metricHostUp is { } up) host.RemoveHandler(UIElement.MouseLeftButtonUpEvent, up);
        if (metricHostDown is { } down) host.RemoveHandler(UIElement.MouseLeftButtonDownEvent, down);
        if (metricHostKeyDown is { } keyDown) host.RemoveHandler(UIElement.PreviewKeyDownEvent, keyDown);
        host.Deactivated -= OnMetricHostDeactivated;
        metricHost = null;
        metricHostUp = null;
        metricHostDown = null;
        metricHostKeyDown = null;
    }

    private void OnMetricHostDeactivated(object? sender, EventArgs args) => CloseMetricPopup();

    private void OnMetricHostPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || metricPopup is not { IsOpen: true }) return;
        var restore = metricAnchor;
        CloseMetricPopup();
        restore?.Focus();
        args.Handled = true;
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

    private void OnElapsedClick(object sender, RoutedEventArgs args) => OpenMetricPopup(sender, args, "Clock", Loc.T("Chat.Activity.Elapsed"),
        [("Clock", Loc.T("Chat.Activity.Elapsed"), Bubble?.ElapsedText ?? string.Empty)]);

    private void OnContextClick(object sender, RoutedEventArgs args) => OpenMetricPopup(sender, args, "Token", Loc.T("Chat.Activity.ContextLabel"),
        [("Token", Loc.T("Chat.Activity.ContextLabel"), Bubble?.LiveContextText ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.LiveContextDetail ?? string.Empty)]);

    private void OnCacheHitClick(object sender, RoutedEventArgs args) => OpenMetricPopup(sender, args, "Cache", Loc.T("Chat.Activity.CacheHitLabel"),
        [("Cache", Bubble?.LiveCacheHitLabel ?? Loc.T("Chat.Activity.CacheHitLabel"), Bubble?.LiveCacheHitText ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.LiveCacheHitDetail ?? string.Empty)]);

    private void OnThroughputClick(object sender, RoutedEventArgs args) => OpenMetricPopup(sender, args, Bubble?.ModelSpeedIcon ?? "Speedometer", Loc.T("Chat.Activity.SpeedLabel"),
        [("Speedometer", Loc.T("Chat.Activity.SpeedLabel"), Bubble?.LiveThroughputLine ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.LiveThroughputDetail ?? string.Empty)]);

    private void OnPendingModelSwitchClick(object sender, RoutedEventArgs args) => OpenMetricPopup(sender, args, "Warning", Loc.T("Chat.Activity.ModelSwitchLabel"),
        [("Warning", Loc.T("Chat.Activity.ModelSwitchLabel"), Bubble?.PendingModelSwitchTip ?? string.Empty)]);

}
