using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Background;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// In-place detail popup content for one subagent (helper) background task.
/// Has no close/minimize chrome; hosted by <see cref="BackgroundTaskDetailPopupHost"/> which dismisses on blur / outside click / Esc.
/// </summary>
public partial class SubagentActivityDetailView : UserControl
{
    private const double DefaultWidth = 420;
    private const double DefaultHeight = 540;
    private const double CardOuterPadding = 24;

    private readonly DispatcherTimer clock;
    private BackgroundTasksViewModel? ownerModel;
    private BackgroundTaskItemViewModel? item;
    private Func<Guid, CancellationToken, Task>? jumpToMessage;
    private CancellationTokenSource? jumpCts;
    private ScrollViewer? timelineScroll;
    private bool followBottom = true;
    private bool pendingScrollToEnd;
    private int unseenAdditions;
    private bool detached = true;

    public SubagentActivityDetailView()
    {
        InitializeComponent();
        clock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (_, _) => item?.Tick(DateTimeOffset.UtcNow);
        Loaded += (_, _) =>
        {
            if (followBottom && item is { HasOperations: true }) ScrollToLatest();
        };
    }

    public event Action? CloseRequested;

    public BackgroundTaskItemViewModel? Item => item;

    internal ScrollViewer? TimelineScrollViewer => GetTimelineScroll();

    public void Attach(
        BackgroundTasksViewModel model,
        BackgroundTaskItemViewModel task,
        Func<Guid, CancellationToken, Task>? jump = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(task);
        Detach();

        ownerModel = model;
        item = task;
        jumpToMessage = jump;
        detached = false;
        followBottom = true;
        pendingScrollToEnd = false;
        unseenAdditions = 0;
        timelineScroll = null;
        NewActivityButton.Visibility = Visibility.Collapsed;
        JumpNoticeText.Visibility = Visibility.Collapsed;
        JumpNoticeText.Text = string.Empty;

        DataContext = task;
        task.Operations.CollectionChanged += OnOperationsChanged;
        model.WatchHistory(task, this, watching: true);
        task.Tick(DateTimeOffset.UtcNow);
        clock.Start();

        if (IsLoaded && task.HasOperations)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollToLatest);
    }

    public void Detach()
    {
        if (detached) return;
        detached = true;
        jumpCts?.Cancel();
        jumpCts?.Dispose();
        jumpCts = null;
        clock.Stop();
        if (item is not null)
        {
            item.Operations.CollectionChanged -= OnOperationsChanged;
            ownerModel?.WatchHistory(item, this, watching: false);
        }
        ownerModel = null;
        item = null;
        jumpToMessage = null;
        DataContext = null;
    }

    public void ApplyWorkAreaBounds(double maxWorkWidth, double maxWorkHeight)
    {
        var usableWidth = Math.Max(PopupCard.MinWidth, maxWorkWidth - CardOuterPadding - 16);
        var usableHeight = Math.Max(PopupCard.MinHeight, maxWorkHeight - CardOuterPadding - 16);
        PopupCard.Width = Math.Min(DefaultWidth, usableWidth);
        var height = Math.Min(DefaultHeight, usableHeight);
        PopupCard.MaxHeight = Math.Max(PopupCard.MinHeight, usableHeight);
        PopupCard.Height = height;
    }

    public void FocusDefault() => PopupCard.Focus();

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        CloseRequested?.Invoke();
        args.Handled = true;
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
            if (!detached && ReferenceEquals(jumpCts, cts))
            {
                JumpNoticeText.Text = string.IsNullOrWhiteSpace(ex.Message) ? Loc.T("Chat.0783") : ex.Message;
                JumpNoticeText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (ReferenceEquals(jumpCts, cts))
                jumpCts = null;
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
        if (item is null) return;
        pendingScrollToEnd = true;
        if (item.Operations.Count > 0)
            OperationsList.ScrollIntoView(item.Operations[^1]);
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
                if (followBottom && IsLoaded && !detached) ScrollToLatest();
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
