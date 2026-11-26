using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// 搜索聊天记录 as an in-window command palette (2026-11-10, replaces the separate search / history / topic windows).
/// The host calls <see cref="Open"/> with its long-lived <see cref="ConversationSearchViewModel"/>; the palette only drives
/// that model (queries and navigation stay in it, off the Dispatcher). Typing searches after a short pause, Up/Down move the
/// selection while the caret stays in the box, Enter jumps (the chat scrolls and marks the hit, then the palette closes),
/// Esc goes back from a topic page or closes and restores focus. An IME composition never triggers Enter or Esc.
/// </summary>
public partial class SearchPalette : UserControl
{
    private static readonly DependencyPropertyKey IsOpenPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsOpen), typeof(bool), typeof(SearchPalette), new PropertyMetadata(false));

    /// <summary>Bindable (e.g. a rail toggle's checked state).</summary>
    public static readonly DependencyProperty IsOpenProperty = IsOpenPropertyKey.DependencyProperty;

    /// <summary>Pause after the last keystroke before the search runs by itself.</summary>
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(320);

    private readonly DispatcherTimer typing;
    private readonly List<ConversationSearchViewModel> pages = [];
    private ConversationSearchViewModel? model;
    private IInputElement? focusBeforeOpen;
    private bool closing;
    private bool queryPending;
    private DispatcherOperation? locate;
    private int locateGeneration;

    public SearchPalette()
    {
        InitializeComponent();
        typing = new DispatcherTimer(DispatcherPriority.Input) { Interval = TypingPause };
        typing.Tick += OnTypingPause;
        EnterCommand = new RelayCommand(EnterFromKeyword);
        JumpHitCommand = new RelayCommand(value => { if (value is MessageSearchHitViewModel hit) _ = ActivateHitAsync(hit); },
            value => model is { } owner && value is MessageSearchHitViewModel hit && owner.JumpHitCommand.CanExecute(hit));
        RevealCommand = new RelayCommand(value => { if (value is BackgroundTaskSearchHitViewModel hit) _ = RevealAsync(hit); },
            value => model is { } owner && value is BackgroundTaskSearchHitViewModel hit && owner.RevealBackgroundHitCommand.CanExecute(hit));
        DetailJumpCommand = new RelayCommand(value => { if (value is HistoryMessageViewModel message) _ = JumpHistoryAsync(message); },
            value => CurrentPage is { } page && value is HistoryMessageViewModel message && page.JumpCommand.CanExecute(message));
        SizeChanged += (_, _) => FitCard();
        ContextList.PreviewMouseWheel += (_, _) => CancelLocation();
        ContextList.PreviewMouseDown += (_, _) => CancelLocation();
        ContextList.PreviewKeyDown += (_, args) => { if (args.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End) CancelLocation(); };
    }

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        private set => SetValue(IsOpenPropertyKey, value);
    }

    /// <summary>Raised once per close (Esc, scrim, successful jump, or the host closing it).</summary>
    public event Action? Closed;

    /// <summary>The search model shown, while open.</summary>
    public ConversationSearchViewModel? Model => IsOpen ? model : null;

    /// <summary>Enter in the search box: search now if the text changed, else open the selected result.</summary>
    public ICommand EnterCommand { get; }

    /// <summary>"跳转到会话" for a message hit; closes the palette once the chat shows the message.</summary>
    public ICommand JumpHitCommand { get; }

    /// <summary>"查看" for a 后台任务 hit; closes the palette once the header flyout shows it.</summary>
    public ICommand RevealCommand { get; }

    /// <summary>"跳转到会话" for a message on a topic / context page.</summary>
    public ICommand DetailJumpCommand { get; }

    /// <summary>The topic / read-only context page on top, or null on the results page.</summary>
    private ConversationSearchViewModel? CurrentPage => pages.Count > 0 ? pages[^1] : null;

    /// <summary>
    /// Shows the palette for <paramref name="search"/> and focuses the search box. Opening it again while it is open returns
    /// to the results page and selects the keyword, so Ctrl+F always lands in the box.
    /// </summary>
    public void Open(ConversationSearchViewModel search)
    {
        ArgumentNullException.ThrowIfNull(search);
        if (IsOpen && ReferenceEquals(model, search))
        {
            CloseTopicPages();
            FocusKeyword(selectAll: true);
            return;
        }
        if (IsOpen) Close(restoreFocus: false);
        if (!search.CanOpen) return;
        search.Open();
        if (!search.IsOpen) return;
        model = search;
        Attach(search);
        focusBeforeOpen = Keyboard.FocusedElement is { } focused && !(focused is System.Windows.Media.Visual visual && IsAncestorOf(visual)) ? focused : null;
        DataContext = search;
        queryPending = search.Query.Length > 0;
        IsOpen = true;
        ShowPage(null);
        Visibility = Visibility.Visible;
        Layer.IsHitTestVisible = true;
        FitCard();
        AnimateIn();
        FocusKeyword(selectAll: true);
    }

    /// <summary>Closes and puts keyboard focus back where it was before opening.</summary>
    public void Close() => Close(restoreFocus: true);

    /// <summary>
    /// Closes the palette: cancels pending searches / navigation still running in the model, drops topic pages, and clears the
    /// model's query (the model itself stays reusable). <paramref name="restoreFocus"/> false leaves focus to the host.
    /// </summary>
    public void Close(bool restoreFocus)
    {
        if (!IsOpen || closing) return;
        closing = true;
        try
        {
            IsOpen = false;
            typing.Stop();
            CancelLocation();
            var owner = model;
            if (owner is not null)
            {
                Detach(owner);
                owner.CloseHistoryWindows();
                owner.Close();
            }
            foreach (var page in pages.ToArray()) DetachPage(page);
            pages.Clear();
            Layer.IsHitTestVisible = false;
            var previous = focusBeforeOpen;
            focusBeforeOpen = null;
            if (restoreFocus && previous is UIElement { IsVisible: true, IsEnabled: true, Focusable: true } element) element.Focus();
            else if (restoreFocus && previous is ContentElement { IsEnabled: true, Focusable: true } content) content.Focus();
            AnimateOut();
        }
        finally { closing = false; }
        Closed?.Invoke();
    }

    private void Attach(ConversationSearchViewModel search)
    {
        search.HistoryRequested += OnTopicRequested;
        search.HistoryClosed += OnModelClosed;
        search.Results.CollectionChanged += OnResultsChanged;
        search.BackgroundResults.CollectionChanged += OnBackgroundResultsChanged;
        search.PropertyChanged += OnModelPropertyChanged;
    }

    private void Detach(ConversationSearchViewModel search)
    {
        search.HistoryRequested -= OnTopicRequested;
        search.HistoryClosed -= OnModelClosed;
        search.Results.CollectionChanged -= OnResultsChanged;
        search.BackgroundResults.CollectionChanged -= OnBackgroundResultsChanged;
        search.PropertyChanged -= OnModelPropertyChanged;
    }

    /// <summary>
    /// A changed query (typed into the box) waits for a typing pause; any search of the current text (Enter, the model, a
    /// retry) settles that pause. Following the model rather than the box keeps reopening with a kept query from searching.
    /// </summary>
    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!IsOpen || closing || sender is not ConversationSearchViewModel owner) return;
        if (args.PropertyName == nameof(ConversationSearchViewModel.Query))
        {
            queryPending = true;
            typing.Stop();
            if (!string.IsNullOrWhiteSpace(owner.Query)) typing.Start();
        }
        else if (args.PropertyName == nameof(ConversationSearchViewModel.IsSearching) && owner.IsSearching)
        {
            typing.Stop();
            queryPending = false;
        }
    }

    /// <summary>The model closed underneath (conversation switched, deleted branch, disposed): the palette goes too.</summary>
    private void OnModelClosed()
    {
        if (!closing && IsOpen) Close(restoreFocus: false);
    }

    // ---- 搜索页：输入、选择、Enter ----

    private void OnTypingPause(object? sender, EventArgs args)
    {
        // Wait out an open IME composition: the candidate text is not the query yet.
        if (!IsOpen || ChatInput.GetIsComposing(Keyword)) { if (!IsOpen) typing.Stop(); return; }
        typing.Stop();
        if (model is { } owner && !string.IsNullOrWhiteSpace(owner.Query)) RunSearch(owner);
    }

    private void RunSearch(ConversationSearchViewModel owner)
    {
        typing.Stop();
        queryPending = false;
        if (owner.SearchCommand.CanExecute(null)) owner.SearchCommand.Execute(null);
    }

    private void EnterFromKeyword()
    {
        if (!IsOpen || model is not { } owner || CurrentPage is not null) return;
        if (queryPending || typing.IsEnabled) { RunSearch(owner); return; }
        if (owner.IsSearching) return;
        ActivateSelection();
    }

    private ListBox ActiveList => model?.ShowsBackground == true ? BackgroundList : ResultList;

    private void ActivateSelection()
    {
        var list = ActiveList;
        var item = list.SelectedItem ?? (list.Items.Count > 0 ? list.Items[0] : null);
        if (item is MessageSearchHitViewModel hit) _ = ActivateHitAsync(hit);
        else if (item is BackgroundTaskSearchHitViewModel background) _ = RevealAsync(background);
    }

    private void MoveSelection(int delta)
    {
        var list = ActiveList;
        var count = list.Items.Count;
        if (count == 0) return;
        var index = list.SelectedIndex < 0 ? (delta > 0 ? 0 : count - 1) : Math.Clamp(list.SelectedIndex + delta, 0, count - 1);
        list.SelectedIndex = index;
        list.ScrollIntoView(list.Items[index]);
    }

    private void OnResultsChanged(object? sender, NotifyCollectionChangedEventArgs args) => QueueFirstSelection(ResultList);

    private void OnBackgroundResultsChanged(object? sender, NotifyCollectionChangedEventArgs args) => QueueFirstSelection(BackgroundList);

    /// <summary>The first result is preselected so Enter right after a search opens it.</summary>
    private void QueueFirstSelection(ListBox list) => Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
    {
        if (IsOpen && list.SelectedIndex < 0 && list.Items.Count > 0) list.SelectedIndex = 0;
    });

    private async Task ActivateHitAsync(MessageSearchHitViewModel hit)
    {
        if (model is not { } owner) return;
        if (!hit.CanJumpHere)
        {
            // A branch window cannot browse away: open the hit's branch in its own window instead.
            if (hit.OffersSwitch && owner.SwitchHitBranchCommand.CanExecute(hit)) owner.SwitchHitBranchCommand.Execute(hit);
            return;
        }
        if (!owner.JumpHitCommand.CanExecute(hit)) return;
        await owner.JumpHitAsync(hit);
        if (IsOpen && ReferenceEquals(model, owner) && owner.NavigationSucceeded) Close(restoreFocus: false);
    }

    private async Task RevealAsync(BackgroundTaskSearchHitViewModel hit)
    {
        if (model is not { } owner || !owner.RevealBackgroundHitCommand.CanExecute(hit)) return;
        await owner.RevealBackgroundHitAsync(hit);
        if (IsOpen && ReferenceEquals(model, owner) && owner.NavigationSucceeded) Close(restoreFocus: false);
    }

    private void OnResultClick(object sender, MouseButtonEventArgs args)
    {
        if (args.Handled || sender is not ListBoxItem item) return;
        if (item.DataContext is MessageSearchHitViewModel hit) _ = ActivateHitAsync(hit);
        else if (item.DataContext is BackgroundTaskSearchHitViewModel background) _ = RevealAsync(background);
        args.Handled = true;
    }

    private void OnResultKeyDown(object sender, KeyEventArgs args)
    {
        if (sender is not ListBoxItem { DataContext: MessageSearchHitViewModel hit } card) return;
        if (args.Key == Key.Enter && args.OriginalSource == sender && Keyboard.Modifiers == ModifierKeys.None)
        {
            _ = ActivateHitAsync(hit);
            args.Handled = true;
            return;
        }
        OpenMenuFromKeyboard(card, args);
    }

    private void OnBackgroundResultKeyDown(object sender, KeyEventArgs args)
    {
        if (sender is not ListBoxItem { DataContext: BackgroundTaskSearchHitViewModel hit } card) return;
        if (args.Key == Key.Enter && args.OriginalSource == sender && Keyboard.Modifiers == ModifierKeys.None)
        {
            _ = RevealAsync(hit);
            args.Handled = true;
            return;
        }
        OpenMenuFromKeyboard(card, args);
    }

    private static void OpenMenuFromKeyboard(FrameworkElement card, KeyEventArgs args)
    {
        if (args.Key != Key.Apps && !(args.Key == Key.F10 && args.KeyboardDevice.Modifiers == ModifierKeys.Shift) || card.ContextMenu is not { } menu) return;
        menu.PlacementTarget = card;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
        args.Handled = true;
    }

    private void OnResultMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;
        if (menu.PlacementTarget is not FrameworkElement { Tag: ConversationSearchViewModel source, DataContext: MessageSearchHitViewModel hit })
        {
            menu.IsOpen = false;
            return;
        }
        // Native menus are detached from the visual tree. Freeze the explicit row identity at opening, so selection changes
        // or recycled containers cannot retarget an open menu.
        var topic = (MenuItem)menu.Items[0];
        topic.Visibility = hit.HasThread ? Visibility.Visible : Visibility.Collapsed;
        topic.Command = source.OpenHitThreadCommand;
        topic.CommandParameter = hit;
        ToolTipService.SetToolTip(topic, hit.TopicTip);
        var jump = (MenuItem)menu.Items[1];
        jump.Command = JumpHitCommand;
        jump.CommandParameter = hit;
        // Groups browse locally: a hit in another branch can still jump (the branch opens first, friends stay where they are).
        jump.Visibility = hit.CanJumpHere ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(jump, hit.JumpTip);
        // A hit in another branch: read-only context, or (branch windows) opening that branch's own window.
        var view = (MenuItem)menu.Items[2];
        view.Visibility = hit.IsOtherBranch ? Visibility.Visible : Visibility.Collapsed;
        view.Command = source.ViewHitContextCommand;
        view.CommandParameter = hit;
        var switchItem = (MenuItem)menu.Items[3];
        switchItem.Visibility = hit.OffersSwitch ? Visibility.Visible : Visibility.Collapsed;
        switchItem.Command = source.SwitchHitBranchCommand;
        switchItem.CommandParameter = hit;
    }

    private void OnBackgroundMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;
        if (menu.PlacementTarget is not FrameworkElement { Tag: ConversationSearchViewModel, DataContext: BackgroundTaskSearchHitViewModel hit })
        {
            menu.IsOpen = false;
            return;
        }
        var reveal = (MenuItem)menu.Items[0];
        reveal.Command = RevealCommand;
        reveal.CommandParameter = hit;
        ToolTipService.SetToolTip(reveal, hit.RevealTip);
    }

    // ---- 话题 / 只读上下文子页 ----

    private void OnTopicRequested(ConversationSearchViewModel page)
    {
        if (!IsOpen) { page.Dispose(); return; }
        page.HistoryRequested += OnTopicRequested;
        page.HistoryClosed += OnPageClosed;
        PropertyChangedEventManager.AddHandler(page, OnPageRevision, nameof(ConversationSearchViewModel.ContextRevision));
        pages.Add(page);
        ShowPage(page);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (IsOpen && ReferenceEquals(CurrentPage, page)) BackButton.Focus(); });
    }

    private void DetachPage(ConversationSearchViewModel page)
    {
        page.HistoryRequested -= OnTopicRequested;
        page.HistoryClosed -= OnPageClosed;
        PropertyChangedEventManager.RemoveHandler(page, OnPageRevision, nameof(ConversationSearchViewModel.ContextRevision));
    }

    /// <summary>A page closed (back, deleted branch, conversation switched): drop it and every page opened from it.</summary>
    private void OnPageClosed()
    {
        var closed = pages.FindIndex(page => !page.IsOpen);
        if (closed < 0) return;
        foreach (var page in pages.Skip(closed).ToArray())
        {
            DetachPage(page);
            pages.Remove(page);
            page.Dispose();
        }
        if (!IsOpen) return;
        ShowPage(CurrentPage);
        if (CurrentPage is null) FocusResults();
    }

    private void CloseTopicPages()
    {
        if (pages.Count == 0) return;
        // Disposing the first page closes it and the pages opened from it; OnPageClosed drops them all.
        pages[0].Dispose();
        if (pages.Count > 0) OnPageClosed();
    }

    private void GoBack()
    {
        if (CurrentPage is { } page) page.Dispose();
    }

    private void ShowPage(ConversationSearchViewModel? page)
    {
        CancelLocation();
        DetailView.DataContext = page;
        DetailView.Visibility = page is null ? Visibility.Collapsed : Visibility.Visible;
        ResultsView.Visibility = page is null ? Visibility.Visible : Visibility.Collapsed;
        if (page is not null) Motion.Enter(DetailView, offsetX: 14, offsetY: 0, duration: Motion.Feedback + Motion.Feedback);
        QueueLocation();
    }

    private void FocusResults()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsOpen || CurrentPage is not null) return;
            var list = ActiveList;
            if (list.SelectedItem is { } item && list.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container) container.Focus();
            else Keyword.Focus();
        });
    }

    private async Task JumpHistoryAsync(HistoryMessageViewModel message)
    {
        if (CurrentPage is not { } page || !page.JumpCommand.CanExecute(message)) return;
        await page.JumpAsync(message);
        if (IsOpen && page.NavigationSucceeded) Close(restoreFocus: false);
    }

    private void OnHistoryMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;
        if (menu.PlacementTarget is not FrameworkElement { Tag: ConversationSearchViewModel, DataContext: HistoryMessageViewModel message })
        {
            menu.IsOpen = false;
            return;
        }
        var jump = (MenuItem)menu.Items[0];
        jump.Command = DetailJumpCommand;
        jump.CommandParameter = message;
    }

    private void OnHistoryCardKeyDown(object sender, KeyEventArgs args)
    {
        // Keep the existing text-selection and file-link menus when a native text child owns focus.
        if (args.OriginalSource != sender || sender is not FrameworkElement card) return;
        var message = card.DataContext as HistoryMessageViewModel ?? (card as ContentControl)?.Content as HistoryMessageViewModel;
        if (args.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && message is not null)
        {
            if (DetailJumpCommand.CanExecute(message)) DetailJumpCommand.Execute(message);
            args.Handled = true;
            return;
        }
        OpenMenuFromKeyboard(card, args);
    }

    private void OnPageRevision(object? sender, PropertyChangedEventArgs args)
    {
        if (ReferenceEquals(sender, CurrentPage)) QueueLocation();
    }

    private void CancelLocation()
    {
        locateGeneration++;
        locate?.Abort();
        locate = null;
    }

    /// <summary>Scrolls the topic / context page to its target message (header in view) once it is laid out.</summary>
    private void QueueLocation()
    {
        CancelLocation();
        if (CurrentPage is not { } page) return;
        var request = locateGeneration;
        var revision = page.ContextRevision;
        var items = page.ContextItems;
        var target = items.FirstOrDefault(item => item.IsTarget) ?? items.FirstOrDefault();
        if (target is null) return;
        bool Current() => request == locateGeneration && IsOpen && IsVisible && ReferenceEquals(CurrentPage, page) && revision == page.ContextRevision && ReferenceEquals(items, page.ContextItems);
        void Schedule(Action action) => locate = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { locate = null; if (Current()) action(); });
        Schedule(() =>
        {
            ContextList.ScrollIntoView(target);
            Schedule(() =>
            {
                if (ContextList.ItemContainerGenerator.ContainerFromItem(target) is not ListBoxItem container) return;
                container.BringIntoView(new Rect(0, 0, container.ActualWidth, Math.Min(64, container.ActualHeight)));
                ContextList.SelectedItem = target;
                // Keyboard users continue from the located message (Up/Down/Enter); a pointer user keeps their focus.
                if (BackButton.IsKeyboardFocused || ContextList.IsKeyboardFocusWithin) container.Focus();
            });
        });
    }

    // ---- 键盘、遮罩、尺寸、动效 ----

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (!IsOpen) return;
        // While the IME owns the key (candidate window open), Enter / Esc / arrows belong to the composition.
        if (args.ImeProcessedKey != Key.None || args.Key == Key.ImeProcessed || ChatInput.GetIsComposing(Keyword)) return;
        var modifiers = Keyboard.Modifiers;
        switch (args.Key)
        {
            case Key.Escape when modifiers == ModifierKeys.None:
                if (CurrentPage is not null) GoBack();
                else Close(restoreFocus: true);
                args.Handled = true;
                return;
            case Key.F when modifiers == ModifierKeys.Control:
                CloseTopicPages();
                FocusKeyword(selectAll: true);
                args.Handled = true;
                return;
        }
        if (CurrentPage is not null || ResultList.IsKeyboardFocusWithin || BackgroundList.IsKeyboardFocusWithin) return;
        switch (args.Key)
        {
            case Key.Down when modifiers == ModifierKeys.None: MoveSelection(1); break;
            case Key.Up when modifiers == ModifierKeys.None: MoveSelection(-1); break;
            case Key.PageDown when modifiers == ModifierKeys.None: MoveSelection(6); break;
            case Key.PageUp when modifiers == ModifierKeys.None: MoveSelection(-6); break;
            case Key.Enter when !(Keyboard.FocusedElement is ButtonBase button && IsAncestorOf(button)):
                // Handled here so the IME-safe ChatInput hook never inserts a line break (Shift+Enter) into the query.
                if (modifiers == ModifierKeys.None) EnterFromKeyword();
                break;
            default: return;
        }
        args.Handled = true;
    }

    private void OnScrimMouseDown(object sender, MouseButtonEventArgs args)
    {
        Close(restoreFocus: true);
        args.Handled = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs args) => Close(restoreFocus: true);

    private void OnBackClick(object sender, RoutedEventArgs args) => GoBack();

    private void FocusKeyword(bool selectAll)
    {
        void Apply()
        {
            if (!IsOpen || CurrentPage is not null || !Keyword.IsVisible) return;
            Keyword.Focus();
            if (selectAll) Keyword.SelectAll();
        }
        Apply();
        // The palette may only become visible after the host's layout pass (section switches, first show).
        Dispatcher.BeginInvoke(DispatcherPriority.Input, Apply);
    }

    /// <summary>A centered card at most 640 px wide near the top; shorter windows give it nearly the whole height.</summary>
    private void FitCard()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var top = ActualHeight < 520 ? 12 : 56;
        Card.Margin = new Thickness(12, top, 12, 12);
        Card.Width = Math.Max(0, Math.Min(640, ActualWidth - 24));
        Card.MaxHeight = Math.Max(160, ActualHeight - top - 12);
    }

    private void AnimateIn()
    {
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        Scrim.BeginAnimation(OpacityProperty, null);
        Scrim.Opacity = 1;
        if (!Motion.IsReduced)
        {
            Scrim.Opacity = 0;
            Motion.To(Scrim, OpacityProperty, 1, Motion.Feedback);
        }
        Motion.Pop(Card);
    }

    /// <summary>A short fade, interrupted by reopening; reduced motion hides at once.</summary>
    private void AnimateOut()
    {
        if (Motion.IsReduced || !IsVisible)
        {
            BeginAnimation(OpacityProperty, null);
            Visibility = Visibility.Collapsed;
            Opacity = 1;
            return;
        }
        var fade = new DoubleAnimation(0, new Duration(Motion.Feedback)) { EasingFunction = Motion.EaseOut };
        fade.Completed += (_, _) =>
        {
            if (IsOpen) return;
            BeginAnimation(OpacityProperty, null);
            Visibility = Visibility.Collapsed;
            Opacity = 1;
        };
        BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }
}
