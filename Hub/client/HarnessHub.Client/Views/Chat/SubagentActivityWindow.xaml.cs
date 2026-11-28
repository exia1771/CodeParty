using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Standalone non-modal activity-history window for one subagent (helper) background task.
/// Reuses <see cref="ActivityDetailWindow"/>'s chrome, owner inheritance, Esc close, and multi-window model:
/// one window per <c>(BackgroundTasksViewModel, BackgroundTaskKey)</c>, multiple helpers open side by side,
/// re-clicking the same helper activates the existing window, and branch/conversation switches close stale windows.
/// </summary>
public partial class SubagentActivityWindow : Window
{
    private static readonly Dictionary<(BackgroundTasksViewModel Model, BackgroundTaskKey Key), SubagentActivityWindow> windows = [];

    private readonly BackgroundTasksViewModel ownerModel;
    private readonly BackgroundTaskItemViewModel item;
    private readonly DispatcherTimer clock;
    private Func<Guid, CancellationToken, Task>? jumpToMessage;
    private CancellationTokenSource? jumpCts;
    private ScrollViewer? timelineScroll;
    private bool followBottom = true;
    private bool pendingScrollToEnd;
    private int unseenAdditions;
    private bool closing;

    private SubagentActivityWindow(BackgroundTasksViewModel model, BackgroundTaskItemViewModel item, Window? opener, int cascadeIndex,
        Func<Guid, CancellationToken, Task>? jumpToMessage)
    {
        InitializeComponent();
        ownerModel = model;
        this.item = item;
        this.jumpToMessage = jumpToMessage;
        DataContext = item;

        var resolvedOwner = opener is ActivityOverflowWindow overflow ? overflow.Owner : opener;
        if (resolvedOwner is { IsLoaded: true })
        {
            Owner = resolvedOwner;
            ShowActivated = resolvedOwner.ShowActivated;
            ShowInTaskbar = true;
        }
        else if (opener is not null)
        {
            ShowActivated = opener.ShowActivated;
            ShowInTaskbar = true;
        }

        if (cascadeIndex > 0 && Owner is { IsLoaded: true } owner)
        {
            var step = 26 * (cascadeIndex % 6);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Math.Max(SystemParameters.VirtualScreenLeft + 16, owner.Left + (owner.ActualWidth - Width) / 2 + step);
            Top = Math.Max(SystemParameters.VirtualScreenTop + 16, owner.Top + (owner.ActualHeight - Height) / 2 + step);
        }

        clock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (_, _) => item.Tick(DateTimeOffset.UtcNow);

        ownerModel.ScopeReset += OnScopeReset;
        item.Operations.CollectionChanged += OnOperationsChanged;
        ownerModel.WatchHistory(item, this, watching: true);
        item.Tick(DateTimeOffset.UtcNow);
        clock.Start();

        Loaded += (_, _) =>
        {
            if (followBottom && item.HasOperations) ScrollToLatest();
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            Close();
            args.Handled = true;
        };
        Closed += OnWindowClosed;
    }

    public BackgroundTaskItemViewModel Item => item;

    internal ScrollViewer? TimelineScrollViewer => GetTimelineScroll();

    internal static int OpenCount => windows.Count;

    internal static SubagentActivityWindow? FindOpen(BackgroundTasksViewModel model, BackgroundTaskKey key) =>
        windows.TryGetValue((model, key), out var window) ? window : null;

    /// <summary>Opens a standalone window for <paramref name="item"/> or brings its existing window forward.</summary>
    public static SubagentActivityWindow Open(BackgroundTasksViewModel model, BackgroundTaskItemViewModel item, Window? opener,
        Func<Guid, CancellationToken, Task>? jumpToMessage = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(item);

        var key = (model, item.Key);
        if (windows.TryGetValue(key, out var existing))
        {
            if (jumpToMessage is not null) existing.jumpToMessage = jumpToMessage;
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var window = new SubagentActivityWindow(model, item, opener, windows.Count, jumpToMessage);
        windows.Add(key, window);
        window.Show();
        return window;
    }

    /// <summary>Closes all subagent activity windows belonging to <paramref name="model"/>.</summary>
    public static void CloseFor(BackgroundTasksViewModel model)
    {
        foreach (var window in windows.Where(pair => ReferenceEquals(pair.Key.Model, model)).Select(pair => pair.Value).ToArray())
        {
            window.Close();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel)
        {
            closing = true;
            OwnedWindowFocus.ReturnToOwner(this);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs args) => Close();

    private void OnScopeReset()
    {
        if (!closing) Close();
    }

    private void OnWindowClosed(object? sender, EventArgs args)
    {
        closing = true;
        jumpCts?.Cancel();
        jumpCts?.Dispose();
        jumpCts = null;
        clock.Stop();
        ownerModel.ScopeReset -= OnScopeReset;
        item.Operations.CollectionChanged -= OnOperationsChanged;
        ownerModel.WatchHistory(item, this, watching: false);
        windows.Remove((ownerModel, item.Key));
    }

    private async void OnJumpMessageClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: BackgroundTaskOperationItem { MessageId: { } messageId } }) return;
        if (jumpToMessage is not { } jump)
        {
            JumpNoticeText.Text = Loc.T("Chat.0782");
            JumpNoticeText.Visibility = Visibility.Visible;
            return;
        }

        jumpCts?.Cancel();
        jumpCts?.Dispose();
        var cts = new CancellationTokenSource();
        jumpCts = cts;
        JumpNoticeText.Visibility = Visibility.Collapsed;
        JumpNoticeText.Text = string.Empty;

        try
        {
            await jump(messageId, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!closing && ReferenceEquals(jumpCts, cts))
            {
                JumpNoticeText.Text = string.IsNullOrWhiteSpace(ex.Message) ? Loc.T("Chat.0783") : ex.Message;
                JumpNoticeText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (ReferenceEquals(jumpCts, cts))
            {
                jumpCts = null;
            }
            cts.Dispose();
        }
    }

    private ScrollViewer? GetTimelineScroll()
    {
        if (timelineScroll is not null) return timelineScroll;
        timelineScroll = OperationsList.Template?.FindName("PART_TimelineScroll", OperationsList) as ScrollViewer;
        return timelineScroll;
    }

    private void ScrollToLatest()
    {
        pendingScrollToEnd = true;
        if (item.Operations.Count > 0)
        {
            OperationsList.ScrollIntoView(item.Operations[^1]);
        }
        GetTimelineScroll()?.ScrollToEnd();
    }

    private void OnTimelineScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (sender is not ScrollViewer scroll) return;
        timelineScroll = scroll;
        var atBottom = scroll.ScrollableHeight <= 1
            || scroll.VerticalOffset >= scroll.ScrollableHeight - 24;

        if (pendingScrollToEnd)
        {
            if (!atBottom && args.ExtentHeightChange != 0)
            {
                scroll.ScrollToEnd();
                return;
            }

            pendingScrollToEnd = false;
            followBottom = atBottom;
            if (followBottom && unseenAdditions > 0)
            {
                unseenAdditions = 0;
                NewActivityButton.Visibility = Visibility.Collapsed;
            }
            return;
        }

        // Virtualized lists can report small ExtentHeightChange while the user scrolls through variable-height
        // items: only auto-pin to bottom when extent grew without a user scroll delta.
        if (args.ExtentHeightChange != 0 && args.VerticalChange == 0 && followBottom)
        {
            pendingScrollToEnd = true;
            scroll.ScrollToEnd();
            return;
        }

        followBottom = atBottom;
        if (followBottom && unseenAdditions > 0)
        {
            unseenAdditions = 0;
            NewActivityButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnOperationsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            unseenAdditions = 0;
            NewActivityButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (args.Action != NotifyCollectionChangedAction.Add) return;
        if (followBottom)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (followBottom && IsLoaded) ScrollToLatest();
            });
            return;
        }

        unseenAdditions += args.NewItems?.Count ?? 1;
        NewActivityButton.Content = Loc.F("Chat.0516", unseenAdditions);
        NewActivityButton.Visibility = Visibility.Visible;
    }

    private void OnNewActivityClick(object sender, RoutedEventArgs args)
    {
        followBottom = true;
        unseenAdditions = 0;
        NewActivityButton.Visibility = Visibility.Collapsed;
        ScrollToLatest();
    }
}
