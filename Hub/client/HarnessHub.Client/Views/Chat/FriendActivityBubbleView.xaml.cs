using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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

    private readonly MetricPopupHost metrics;
    internal Popup? MetricPopup => metrics.Current;
    internal bool DismissMetric() => metrics.DismissAndFocus();

    public FriendActivityBubbleView()
    {
        InitializeComponent();
        metrics = new MetricPopupHost(this);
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

    private void OnCompactionMetricMouseButton(object sender, MouseButtonEventArgs args) => args.Handled = true;

    private void OnSubagentsClick(object sender, RoutedEventArgs args)
    {
        if (Bubble is not { SubagentTasks: { Count: > 0 } tasks } bubble || sender is not FrameworkElement anchor) return;
        if (tasks.Count == 1)
        {
            RaiseEvent(new BackgroundTaskRoutedEventArgs(OpenSubagentRequestedEvent, tasks[0], anchor));
            return;
        }
        OpenTaskPickerMenu(anchor, bubble);
    }

    private void OpenTaskPickerMenu(FrameworkElement anchor, FriendActivityBubbleViewModel bubble)
    {
        var menu = new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty, "Brush.Surface.Card");
        menu.SetResourceReference(Control.BorderBrushProperty, "Brush.Border");
        menu.SetResourceReference(Control.ForegroundProperty, "Brush.Text");

        foreach (var task in bubble.SubagentTasks)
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
                    if (IsLoaded && IsVisible && Bubble == bubble
                        && bubble.SubagentTasks.FirstOrDefault(current => current.Key == task.Key) is { } selected)
                        RaiseEvent(new BackgroundTaskRoutedEventArgs(OpenSubagentRequestedEvent, selected, anchor));
                });
            };
            menu.Items.Add(item);
        }

        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    private void OnElapsedClick(object sender, RoutedEventArgs args) => metrics.Open(sender, args, "Clock", Loc.T("Chat.Activity.Elapsed"),
        [("Clock", Loc.T("Chat.Activity.Elapsed"), Bubble?.ElapsedText ?? string.Empty)]);

    private void OnContextClick(object sender, RoutedEventArgs args) => metrics.Open(sender, args, "Token", Loc.T("Chat.Activity.ContextLabel"),
        [("Token", Loc.T("Chat.Activity.ContextLabel"), Bubble?.LiveContextText ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.LiveContextDetail ?? string.Empty)]);

    private void OnCacheHitClick(object sender, RoutedEventArgs args) => metrics.Open(sender, args, "Cache", Loc.T("Chat.Activity.CacheHitLabel"),
        [("Cache", Bubble?.LiveCacheHitLabel ?? Loc.T("Chat.Activity.CacheHitLabel"), Bubble?.LiveCacheHitText ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.LiveCacheHitDetail ?? string.Empty)]);

    private void OnThroughputClick(object sender, RoutedEventArgs args) => metrics.Open(sender, args, Bubble?.ModelSpeedIcon ?? "Speedometer", Loc.T("Chat.Activity.SpeedLabel"),
        [("Speedometer", Loc.T("Chat.Activity.SpeedLabel"), Bubble?.LiveThroughputLine ?? string.Empty),
         ("Info", Loc.T("Chat.Activity.DetailLabel"), Bubble?.LiveThroughputDetail ?? string.Empty)]);

    private void OnPendingModelSwitchClick(object sender, RoutedEventArgs args) => metrics.Open(sender, args, "Warning", Loc.T("Chat.Activity.ModelSwitchLabel"),
        [("Warning", Loc.T("Chat.Activity.ModelSwitchLabel"), Bubble?.PendingModelSwitchTip ?? string.Empty)]);

}
