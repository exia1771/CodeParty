using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Background;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Member-themed background tasks list panel embedded inside <see cref="ActivityOverflowView"/> for the in-card
/// 「全部成员 ↔ 后台任务」 slide transition.
/// Clicking a subagent card raises <see cref="SubagentRequested"/> for its standalone activity-history window;
/// clicking a command card raises <see cref="CommandRequested"/> for its standalone detail window. Other kinds keep
/// the existing inline expansion.
/// </summary>
public partial class BackgroundTasksPanelView : UserControl
{
    private int focusGeneration;
    public static readonly DependencyProperty ShowsBackProperty = DependencyProperty.Register(
        nameof(ShowsBack), typeof(bool), typeof(BackgroundTasksPanelView), new PropertyMetadata(true));

    public static readonly DependencyProperty ShowsCloseProperty = DependencyProperty.Register(
        nameof(ShowsClose), typeof(bool), typeof(BackgroundTasksPanelView), new PropertyMetadata(false));
    public static readonly DependencyProperty ShowsMinimizeProperty = DependencyProperty.Register(
        nameof(ShowsMinimize), typeof(bool), typeof(BackgroundTasksPanelView), new PropertyMetadata(false));

    public static readonly DependencyProperty ListMaxHeightProperty = DependencyProperty.Register(
        nameof(ListMaxHeight), typeof(double), typeof(BackgroundTasksPanelView),
        new PropertyMetadata(double.PositiveInfinity, (target, args) =>
        {
            ((BackgroundTasksPanelView)target).TaskList.MaxHeight = (double)args.NewValue;
        }));

    public BackgroundTasksPanelView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => ClearFriendFilter();
        Unloaded += (_, _) => ClearFriendFilter();
    }

    private BackgroundTasksViewModel? conversation;
    private Guid friendId;

    internal void FilterByFriend(Guid? agentId)
    {
        ClearFriendFilter();
        if (agentId is not { } id || DataContext is not BackgroundTasksViewModel model) return;
        conversation = model;
        friendId = id;
        var list = new BackgroundTasksViewModel();
        list.UpdateFriendList(model, id);
        PanelRoot.DataContext = list;
        model.PropertyChanged += OnConversationChanged;
        model.ScopeReset += ClearFriendFilter;
    }

    private void OnConversationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(BackgroundTasksViewModel.Items) or nameof(BackgroundTasksViewModel.BranchTitle)
            && conversation is not null && PanelRoot.DataContext is BackgroundTasksViewModel list)
            list.UpdateFriendList(conversation, friendId);
    }

    private void ClearFriendFilter()
    {
        if (conversation is null) return;
        conversation.PropertyChanged -= OnConversationChanged;
        conversation.ScopeReset -= ClearFriendFilter;
        conversation = null;
        PanelRoot.ClearValue(DataContextProperty);
    }

    public bool ShowsBack
    {
        get => (bool)GetValue(ShowsBackProperty);
        set => SetValue(ShowsBackProperty, value);
    }

    public bool ShowsClose
    {
        get => (bool)GetValue(ShowsCloseProperty);
        set => SetValue(ShowsCloseProperty, value);
    }

    public bool ShowsMinimize
    {
        get => (bool)GetValue(ShowsMinimizeProperty);
        set => SetValue(ShowsMinimizeProperty, value);
    }

    public double ListMaxHeight
    {
        get => (double)GetValue(ListMaxHeightProperty);
        set => SetValue(ListMaxHeightProperty, value);
    }

    /// <summary>Header element so parent hosts (popup / non-modal window) can attach drag handlers consistently.</summary>
    public FrameworkElement HeaderBar => PanelHeader;

    public event Action? BackRequested;
    public event Action? CloseRequested;
    public event Action<BackgroundTaskItemViewModel>? SubagentRequested;
    public event Action<BackgroundTaskItemViewModel>? CommandRequested;
    internal event Action<BackgroundTaskItemViewModel, FrameworkElement>? SubagentAnchorRequested;
    internal event Action<BackgroundTaskItemViewModel, FrameworkElement>? CommandAnchorRequested;

    public void FocusFirst()
    {
        if (TryFocusFirstContainer()) return;
        if (TaskList.Items.Count > 0)
        {
            var generation = ++focusGeneration;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (generation != focusGeneration || !IsVisible) return;
                if (!TryFocusFirstContainer()) FocusHeaderFallback();
            });
            return;
        }

        FocusHeaderFallback();
    }

    public void FocusTask(BackgroundTaskItemViewModel item)
    {
        var generation = ++focusGeneration;
        if (TaskList.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem)
        {
            TaskList.ScrollIntoView(item);
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (generation != focusGeneration || !IsVisible) return;
            if (TaskList.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem container)
            {
                TaskList.ScrollIntoView(item);
                if (TaskList.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem realized) return;
                container = realized;
            }
            container.BringIntoView();
            if (Descendant<Button>(container, "Header") is { } header) header.Focus();
            if (Descendant<Border>(container, "Flash") is { } flash) Highlight(flash);
        });
    }

    private bool TryFocusFirstContainer()
    {
        if (TaskList.Items.Count > 0 && TaskList.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem container
            && Descendant<Button>(container, "Header") is { IsVisible: true } header)
        {
            header.Focus();
            return true;
        }

        return false;
    }

    private void FocusHeaderFallback()
    {
        if (BackButton.IsVisible)
        {
            BackButton.Focus();
            return;
        }

        if (CloseButton.IsVisible) CloseButton.Focus();
    }

    private void OnCardDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is DependencyObject card && Descendant<Border>(card, "Flash") is { } flash)
        {
            flash.BeginAnimation(OpacityProperty, null);
            flash.Opacity = 0;
        }
    }

    private static void Highlight(Border flash)
    {
        flash.BeginAnimation(OpacityProperty, null);
        flash.Opacity = 0;
        if (Motion.IsReduced) return;
        var animation = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(1600) };
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(0.12), Motion.EaseOut));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(0.45)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1), Motion.EaseOut));
        animation.Freeze();
        flash.BeginAnimation(OpacityProperty, animation);
    }

    private void OnCardHeaderClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: BackgroundTaskItemViewModel item } header) return;
        var anchor = FindCardAnchor(header) ?? header;
        if (item.IsSubagent)
        {
            if (SubagentAnchorRequested is { } anchored) anchored.Invoke(item, anchor);
            else SubagentRequested?.Invoke(item);
            return;
        }

        if (item.IsCommand)
        {
            if (CommandAnchorRequested is { } anchored) anchored.Invoke(item, anchor);
            else CommandRequested?.Invoke(item);
            return;
        }

        item.ToggleCommand.Execute(null);
    }

    private static FrameworkElement? FindCardAnchor(DependencyObject start)
    {
        for (var current = VisualTreeHelper.GetParent(start); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement { Name: "Card" } card) return card;
        }
        return null;
    }

    private void OnBackClick(object sender, RoutedEventArgs args) => BackRequested?.Invoke();

    private void OnCloseClick(object sender, RoutedEventArgs args) => CloseRequested?.Invoke();

    private void OnPanelKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        if (ShowsBack) BackRequested?.Invoke();
        else CloseRequested?.Invoke();
        args.Handled = true;
    }

    /// <summary>Up / Down move between card headers (the list is virtualized, so the next card is realized first).</summary>
    private void OnListKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key is not (Key.Up or Key.Down) || args.OriginalSource is not Button { Name: "Header", DataContext: BackgroundTaskItemViewModel item }) return;
        var index = TaskList.Items.IndexOf(item) + (args.Key == Key.Down ? 1 : -1);
        args.Handled = true;
        if (index < 0 || index >= TaskList.Items.Count) return;
        var next = TaskList.Items[index];
        TaskList.ScrollIntoView(next);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (TaskList.ItemContainerGenerator.ContainerFromItem(next) is ListBoxItem container && Descendant<Button>(container, "Header") is { } header)
                header.Focus();
        });
    }

    /// <summary>At either end of an inner text block the wheel scrolls the outer task list.</summary>
    private void OnInnerWheel(object sender, MouseWheelEventArgs args)
    {
        if (sender is not ScrollViewer inner || inner.ScrollableHeight <= 0)
        {
            Forward(args);
            return;
        }

        var atTop = inner.VerticalOffset <= 0;
        var atBottom = inner.VerticalOffset >= inner.ScrollableHeight - 0.5;
        if (args.Delta > 0 && atTop || args.Delta < 0 && atBottom) Forward(args);
    }

    private void Forward(MouseWheelEventArgs args)
    {
        if (Descendant<ScrollViewer>(TaskList, null) is not { } outer) return;
        args.Handled = true;
        outer.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta) { RoutedEvent = MouseWheelEvent, Source = outer });
    }

    private static T? Descendant<T>(DependencyObject parent, string? name) where T : FrameworkElement
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value && (name is null || value.Name == name)) return value;
            if (Descendant<T>(child, name) is { } nested) return nested;
        }
        return null;
    }
}
