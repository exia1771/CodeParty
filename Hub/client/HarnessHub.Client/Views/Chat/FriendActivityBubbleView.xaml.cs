using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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
