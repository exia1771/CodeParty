using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Overview;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

public partial class ChatView : UserControl
{
    private void OnMessageBodyToggleLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton { Tag: SelectableMessage { Parent: StackPanel viewport } body } toggle) return;
        toggle.Loaded -= OnMessageBodyToggleLoaded;
        MessageBodyFold.Attach(body, viewport, toggle);
    }

    /// <summary>
    /// Keyboard path for the avatar runtime card (2026-11-08): tabbing to the avatar opens the same ToolTip the pointer
    /// uses, Esc closes it, and Enter / Space still reach the Button command untouched.
    /// </summary>
    private void OnAvatarKeyboardFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (sender is not Button { ToolTip: ToolTip tip } button) return;
        // A pointer click already opens the card through ToolTipService; don't pin it open after the pointer leaves.
        if (button.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed) return;
        tip.PlacementTarget = button;
        tip.DataContext = button.DataContext;
        tip.IsOpen = true;
    }

    private void OnAvatarKeyboardBlur(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (sender is Button { ToolTip: ToolTip tip }) tip.IsOpen = false;
    }

    private void OnAvatarPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || sender is not Button { ToolTip: ToolTip tip } || !tip.IsOpen) return;
        tip.IsOpen = false;
        args.Handled = true;
    }

    private void OnAvatarMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;
        if (menu.PlacementTarget is Button { Tag: GroupViewModel group, CommandParameter: ViewModels.Members.MemberViewModel member } button)
        {
            var resolved = group.ResolveCurrentMember(member);
            Members.MemberMenu.Build(menu, group, resolved, button.Command ?? ResolveOpenMemberCommand(), SetSessionFeedbackVisible,
                openModelPicker: ReferenceEquals(group, ObservedGroup) ? () => OpenModelPickerPopup(resolved) : null,
                host: DataContext as IChatHost,
                sourceMessageId: button.DataContext switch
                {
                    MessageItemViewModel message => message.MessageId,
                    InteractionCardViewModel card => card.MessageId,
                    _ => null
                });
            return;
        }
        menu.Items.Clear();
        menu.IsOpen = false;
    }

    private void OnDirectHeaderMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;
        menu.Items.Clear();
        if (ObservedGroup is { IsDirect: true, DirectFriend: { } friend })
        {
            Members.MemberMenu.Build(menu, ObservedGroup, friend, ResolveOpenMemberCommand(), SetSessionFeedbackVisible,
                host: DataContext as IChatHost);
            if (menu.Items.Count > 0) return;
        }
        menu.IsOpen = false;
    }

    private void OnOpenExtensions(object sender, RoutedEventArgs args)
    {
        if ((DataContext as IChatHost)?.SelectedGroup?.WorkspaceSessions?.Extensions is { } extensions)
            ConversationExtensionsWindow.Open(extensions, Window.GetWindow(this));
    }

    private void OnFallbackRecoverClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: WorkspaceFailureRow row })
            RecoverWorkspaceFromFailure(row);
    }

    private void OnFallbackRecoveryMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: WorkspaceFailureRow row } } menu) return;
        Members.MemberMenu.Build(menu, ObservedGroup, row.Member, ResolveOpenMemberCommand(), SetSessionFeedbackVisible,
            openModelPicker: () => OpenModelPickerPopup(row.Member),
            host: DataContext as IChatHost);
    }

    private void RecoverWorkspaceFromFailure(WorkspaceFailureRow row)
    {
        if (ObservedGroup is not { } group || !group.WorkspaceFailures.Contains(row)) return;
        row.OpenPrimaryRecovery(Window.GetWindow(this), Members.MemberMenu.CaptureHostScope(this, group));
    }

    internal ActivityOverflowView? MemberPanel { get; set; }

    private void OnMembersAndTasksClick(object sender, RoutedEventArgs args)
    {
        if (ObservedGroup is null || DataContext is not IChatHost host || MemberPanel is not { } panel) return;
        if (host.IsMembersTileVisible)
        {
            host.HideMembersTile();
            MembersAndTasksButton.Focus();
            return;
        }
        ListFilterPopup.IsOpen = false;
        SearchPalette.Close(restoreFocus: false);
        host.ShowMembersTile();
        panel.ShowMembers(restoreFocus: false, animate: false);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, panel.FocusFirst);
    }

    private void OnAttachFileClick(object sender, RoutedEventArgs args)
    {
        if (ObservedGroup is not { CanSend: true } group) return;
        var paths = ComposerAttachmentInput.PickFiles(Window.GetWindow(this));
        if (paths.Length > 0 && ReferenceEquals(ObservedGroup, group))
        {
            group.Composer.AddFiles(paths);
            FocusComposer();
        }
    }

    private void OnOpenBrowserPreviews(object sender, RoutedEventArgs args)
    {
        if ((DataContext as IChatHost)?.IsBrowserUseEnabled == true
            && ObservedGroup is { ProjectId: { } projectId, Branches: { ViewedBranchId: { } branchId, SupportsBrowserPreviews: true } branches } group)
            Preview.BrowserPreviewWindow.Open(
                branches.BrowserPreviewGateway,
                projectId,
                branchId,
                group.HeaderTitle,
                Window.GetWindow(this),
                branches.GetBrowserSiteMembers(),
                () => (DataContext as IChatHost)?.CanOpenWebsiteSettings == true,
                siteOrigin => (DataContext as IChatHost)?.OpenWebsiteSettings(siteOrigin));
    }

    /// <summary>One persisted common permission policy for the shown branch.</summary>
    private async void OnOpenSessionPermissions(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || (DataContext as IChatHost)?.SelectedGroup is not { Branches: { } branches } group) return;
        await branches.PermissionSettings.RefreshAsync();
        if (!button.IsVisible || !ReferenceEquals((DataContext as IChatHost)?.SelectedGroup?.Branches, branches)) return;
        Action? openBrowserSites = branches.CanConfigureBrowserSites()
            ? () =>
            {
                if (ObservedGroup?.Branches?.CreateBrowserSites() is { } sitesModel)
                {
                    Members.BrowserSitesWindow.Open(Window.GetWindow(this), sitesModel);
                }
            }
            : null;
        var menu = PermissionMenu.BuildSessionMenu(branches.PermissionSettings, PermissionMenu.CreateScope(button, group), openBrowserSites);
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.Closed += (_, _) => { if (ReferenceEquals(button.ContextMenu, menu)) button.ContextMenu = null; };
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>Header branch button: this conversation's branch window (one per conversation, owned by this window).</summary>
    private void OnOpenBranches(object sender, RoutedEventArgs args) => OpenBranches();

    /// <summary>
    /// The pill's ⌄ half (2026-11-06): a quick list of this conversation's branches with their session state. Choosing one
    /// shows it in this window (a branch window opens it in its own window instead); nothing moves a friend's session.
    /// </summary>
    private async void OnOpenBranchMenu(object sender, RoutedEventArgs args)
    {
        if ((DataContext as IChatHost)?.SelectedGroup is not { Branches: { IsSupported: true } branches } || sender is not Button arrow) return;
        try { await branches.EnsureListAsync(); }
        catch (Exception) { } // the list read reports its own failure in the branch window; the menu shows what is known
        if (!arrow.IsVisible || !ReferenceEquals((DataContext as IChatHost)?.SelectedGroup?.Branches, branches)) return;
        var menu = BuildBranchMenu(branches);
        menu.PlacementTarget = ConversationHeading;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.VerticalOffset = 4;
        menu.Closed += (_, _) => { if (arrow.IsVisible) arrow.Focus(); };
        menu.IsOpen = true;
    }

    public ContextMenu BuildBranchMenu(ViewModels.Branches.ConversationBranchesViewModel branches)
    {
        var menu = new ContextMenu();
        menu.SetResourceReference(Control.BackgroundProperty, "Brush.Surface.Card");
        menu.SetResourceReference(Control.BorderBrushProperty, "Brush.Border");
        menu.SetResourceReference(Control.ForegroundProperty, "Brush.Text");
        System.Windows.Automation.AutomationProperties.SetName(menu, Loc.T("Chat.0703"));
        // Most recently active first (the list order); the last activity on the right; at most QuickListLimit rows, the rest in 管理.
        var quick = branches.QuickListBranches;
        foreach (var item in quick)
        {
            var entry = new MenuItem { Header = BranchMenuHeader(item, branches.HasUnsupportedMembers), IsChecked = item.IsViewed, Tag = item,
                InputGestureText = item.LastActiveShortText };
            System.Windows.Automation.AutomationProperties.SetName(entry, (item.IsViewed ? Loc.T("Chat.0704") : string.Empty) + item.AccessibleName);
            entry.Click += (_, _) =>
            {
                if (!item.IsViewed && branches.RequestSwitchCommand.CanExecute(item)) branches.RequestSwitchCommand.Execute(item);
            };
            menu.Items.Add(entry);
        }
        var total = branches.OrdinaryBranches.Count();
        if (total == 0) menu.Items.Add(new MenuItem { Header = Loc.T("Chat.0705"), IsEnabled = false });
        if (total > quick.Count)
        {
            var more = new MenuItem { Header = Loc.F("Chat.0706", total) };
            more.Click += (_, _) => OpenBranches();
            menu.Items.Add(more);
        }
        menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = Loc.T("Chat.0707") };
        manage.Click += (_, _) => OpenBranches();
        menu.Items.Add(manage);
        return menu;
    }

    /// <summary>"标题 · 运行中 · 2 位好友 · 3 条新消息"; the state is written out, never only a color.</summary>
    private static StackPanel BranchMenuHeader(ViewModels.Branches.ConversationBranchItemViewModel item, bool primaryMatters)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var title = new TextBlock
        {
            Text = item.Title, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = item.IsViewed ? FontWeights.SemiBold : FontWeights.Normal
        };
        var detail = " · " + item.SessionText + (item.IsActive && primaryMatters ? Loc.T("Chat.0708") : string.Empty) + (item.HasUnread ? " · " + item.UnreadText : string.Empty);
        var status = new TextBlock { Text = detail, FontSize = 12, Margin = new Thickness(2, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        status.SetResourceReference(TextBlock.ForegroundProperty, item.HasUnread ? "Brush.AccentStrong" : "Brush.TextMuted");
        panel.Children.Add(title);
        panel.Children.Add(status);
        return panel;
    }

    /// <summary>
    /// Width kept free below the header for the main window's right panel (上 1 下 2, 2026-11-10 第三轮): the header spans the whole
    /// row, every other row stops short of the panel. 0 in pop-out windows.
    /// </summary>
    public double BodyInsetRight
    {
        get => RightSlot.Width.Value;
        set
        {
            var width = Math.Max(0, value);
            if (Math.Abs(RightSlot.Width.Value - width) > 0.25) RightSlot.Width = new GridLength(width);
        }
    }

    /// <summary>Height of the header row, so the right panel and its splitter start just below it.</summary>
    public FrameworkElement Header => HeaderBar;

    private INotifyPropertyChanged? tileHost;

    /// <summary>Keeps header host-driven tools synced (floating tiles toggle is retired in Phase 1).</summary>
    private void SyncPanelToggle()
    {
        if (tileHost is not null)
        {
            PropertyChangedEventManager.RemoveHandler(tileHost, OnTileHostChanged, nameof(IChatHost.IsBrowserUseEnabled));
        }
        tileHost = DataContext as INotifyPropertyChanged;
        if (tileHost is not null)
        {
            PropertyChangedEventManager.AddHandler(tileHost, OnTileHostChanged, nameof(IChatHost.IsBrowserUseEnabled));
        }
        UpdateBrowserPreviewButton();
    }

    private void OnTileHostChanged(object? sender, PropertyChangedEventArgs args) => SyncPanelToggle();

    private void UpdateBrowserPreviewButton()
    {
        var enabled = (DataContext as IChatHost)?.IsBrowserUseEnabled == true
            && ObservedGroup?.Branches?.SupportsBrowserPreviews == true;
        BrowserPreviewButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        RefreshWebDraftScope();
    }

    public ConversationBranchesWindow? OpenBranches()
    {
        if ((DataContext as IChatHost)?.SelectedGroup is not { Branches: { IsSupported: true } branches } group) return null;
        return ConversationBranchesWindow.Open(branches, group.Name, Window.GetWindow(this));
    }

    /// <summary>Delete / Backspace on a focused @extension chip removes it and returns to the composer.</summary>
    private void OnExtensionChipKeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (eventArgs.Key is not (Key.Delete or Key.Back)
            || sender is not FrameworkElement { DataContext: ExtensionReferenceViewModel reference }
            || DataContext is not IChatHost { SelectedGroup: { } group }) return;
        group.RemoveExtensionReferenceCommand.Execute(reference);
        FocusComposer();
        eventArgs.Handled = true;
    }

    /// <summary>Delete / Backspace on a focused @branch chip removes it and returns to the composer.</summary>
    private void OnBranchChipKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key is not (Key.Delete or Key.Back) || sender is not FrameworkElement { DataContext: ViewModels.Branches.BranchReferenceViewModel reference }) return;
        args.Handled = true;
        ObservedGroup?.RemoveBranchReference(reference);
        Composer.Focus();
    }

    private ViewModels.Branches.ConversationBranchesViewModel? observedBranches;
    private System.Collections.Specialized.INotifyCollectionChanged? observedAttachmentItems;
    private ComposerAttachmentsViewModel? observedComposer;

    /// <summary>"切换到该分支" from a search hit asks the conversation's view to show the branch window.</summary>
    private void ObserveBranches(GroupViewModel? group)
    {
        var next = group?.Branches;
        if (ReferenceEquals(observedBranches, next)) return;
        if (observedBranches is not null)
        {
            observedBranches.ShowRequested -= OnBranchesShowRequested;
            observedBranches.ViewedBranchChanged -= OnViewedBranchResetAttachmentsScroll;
        }
        observedBranches = next;
        if (next is not null)
        {
            next.ShowRequested += OnBranchesShowRequested;
            next.ViewedBranchChanged += OnViewedBranchResetAttachmentsScroll;
        }
    }

    private void OnViewedBranchResetAttachmentsScroll()
    {
        ClearLocateFeedback();
        RefreshWebDraftScope();
        CancelComposerPosition();
        if (FindAttachmentScroller() is { } scroller) scroller.ScrollToHorizontalOffset(0);
        ScheduleAttachmentStripUpdate();
    }

    private void OnBranchesShowRequested()
    {
        if (IsVisible) OpenBranches();
    }

    private void OnObservedBranchesChanged(object? sender, PropertyChangedEventArgs args)
    {
        ObserveBranches(ObservedGroup);
        RefreshWebDraftScope();
        UpdateBrowserPreviewButton();
    }

    public static readonly DependencyProperty SearchProperty = DependencyProperty.Register(
        nameof(Search), typeof(ConversationSearchViewModel), typeof(ChatView), new PropertyMetadata(null));

    public ConversationSearchViewModel? Search
    {
        get => (ConversationSearchViewModel?)GetValue(SearchProperty);
        set => SetValue(SearchProperty, value);
    }

    private INotifyPropertyChanged? observedOwner;
    private SettingsViewModel? observedSettings;
    private MainWindowViewModel? earlyOwner;
    private ConversationSearchViewModel? observedSearch;
    private CancellationTokenSource? navigation;
    private CancellationTokenSource? composerPosition;
    private readonly LocalCommand composerSendCommand;
    public ICommand ComposerSendCommand => composerSendCommand;
    public static RoutedCommand RetryMessageCommand { get; } = new(nameof(RetryMessageCommand), typeof(ChatView));

    /// <summary>Bubble is the existing presentation and the default; list is the compact candidate.</summary>
    public static readonly DependencyProperty IsListModeProperty = DependencyProperty.Register(
        nameof(IsListMode), typeof(bool), typeof(ChatView), new PropertyMetadata(false, OnIsListModeChanged));

    public bool IsListMode
    {
        get => (bool)GetValue(IsListModeProperty);
        set => SetValue(IsListModeProperty, value);
    }

    public void SetListMode(bool list) => IsListMode = list;

    private static void OnIsListModeChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args) =>
        ((ChatView)owner).ApplyListMode();

    private void OnBubbleTabClick(object sender, RoutedEventArgs args)
    {
        BubbleTab.IsChecked = true;
        SetListMode(false);
    }

    private void OnListTabClick(object sender, RoutedEventArgs args)
    {
        ListTab.IsChecked = true;
        SetListMode(true);
    }

    /// <summary>Raised when chat requests focusing a stable entity in list mode (used on Chat/List integration).</summary>
    public event Action<ChatNavigationTarget>? ListNavigationRequested;

    /// <summary>Most recent cross-tab target requested from chat to list (also verifiable in checks).</summary>
    public ChatNavigationTarget? LastListNavigationTarget { get; private set; }

    /// <summary>Switches to list mode and reveals the target by stable identity (never transient display objects).</summary>
    public void NavigateToList(ChatNavigationTarget target)
    {
        LastListNavigationTarget = target;
        SetListMode(true);
        ListNavigationRequested?.Invoke(target);
        if (!target.HasStableIdentity) return;

        var request = new ChatListLocateRequest(
            MessageId: target.MessageId,
            InteractionId: target.InteractionId,
            ActivityId: target.ActivityId,
            SessionTaskId: target.SessionTaskId,
            AgentId: target.AgentId);

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsListMode) return;
            _ = ListSurface.NavigateOrLoadAsync(request);
        });
    }

    /// <summary>Switches from list mode back to chat mode and locates a stable message/card target.</summary>
    public async Task NavigateFromListAsync(ChatNavigationTarget target, CancellationToken cancellationToken = default)
    {
        SetListMode(false);
        if (ObservedGroup is not { } group) return;

        var messageId = target.MessageId;
        if (messageId is null && target.InteractionId is { } interactionId)
        {
            messageId = group.TimelineItems.OfType<InteractionCardViewModel>()
                .FirstOrDefault(card => card.InteractionId == interactionId)?.MessageId
                ?? group.TimelineItems.OfType<ApprovalRunViewModel>()
                    .SelectMany(run => run.Cards)
                    .FirstOrDefault(card => card.InteractionId == interactionId)?.MessageId;
        }
        if (messageId is null && target.SessionTaskId is { } taskId)
        {
            var bubble = group.ChatItems.OfType<FriendActivityBubbleViewModel>()
                .FirstOrDefault(b => b.Plan?.CurrentTask?.TaskId == taskId);
            messageId = bubble?.CurrentMessage?.MessageId ?? bubble?.AnchorRootMessageId;
        }

        if (messageId is { } resolvedId)
        {
            await JumpToMessageByIdSafeAsync(resolvedId, cancellationToken);
        }
    }

    private void OnListLocateInChatRequested(ChatListLocateRequest request)
    {
        if (request.IsEmpty) return;
        var target = new ChatNavigationTarget(
            BranchId: ObservedGroup?.Branches?.ViewedBranchId,
            MessageId: request.MessageId,
            InteractionId: request.InteractionId,
            ActivityId: request.ActivityId,
            SessionTaskId: request.SessionTaskId,
            AgentId: request.AgentId);
        _ = NavigateFromListAsync(target);
    }

    private void OnListOpenOffPagePendingRequested(ChatListLocateRequest request) =>
        _ = OpenOffPagePendingAsync(request);

    private async Task OpenOffPagePendingAsync(ChatListLocateRequest request)
    {
        if (ObservedGroup is not { } group) return;

        if (!request.IsEmpty)
        {
            var existing = ListSurface.NavigateTo(request, clearFiltersWhenHidden: false);
            if (existing == ChatListLocateResult.Revealed) return;
            if (existing == ChatListLocateResult.HiddenByFilter
                && ListSurface.NavigateTo(request, clearFiltersWhenHidden: true) == ChatListLocateResult.Revealed)
                return;
        }

        var branchId = group.Branches?.ViewedBranchId;
        ListSurface.SetOffPagePendingOpening(true);
        try
        {
            var loaded = false;
            if (request.MessageId is { } messageId && DataContext is IChatHost owner)
            {
                try
                {
                    await owner.NavigateToMessageAsync(messageId, CancellationToken.None);
                    loaded = true;
                }
                catch (InvalidOperationException) { }
                catch (NotSupportedException) { }
            }

            if (!loaded && ReferenceEquals(ObservedGroup, group) && group.Branches?.ViewedBranchId == branchId)
            {
                var edge = group.TimelineItems.OfType<HistoryEdgeViewModel>().FirstOrDefault(item => item.HasMore);
                if (edge?.LoadCommand.CanExecute(null) == true)
                {
                    edge.LoadCommand.Execute(null);
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (edge.IsLoading && DateTime.UtcNow < deadline && ReferenceEquals(ObservedGroup, group))
                        await Task.Delay(25);
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                }
            }

            if (!ReferenceEquals(ObservedGroup, group) || group.Branches?.ViewedBranchId != branchId) return;

            if (!request.IsEmpty)
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                var result = ListSurface.NavigateTo(request, clearFiltersWhenHidden: false);
                if (result == ChatListLocateResult.HiddenByFilter)
                    result = ListSurface.NavigateTo(request, clearFiltersWhenHidden: true);
                if (result == ChatListLocateResult.Revealed)
                {
                    ListSurface.SetOffPagePendingOpening(false);
                    return;
                }
                ListSurface.SetOffPagePendingOpening(false, Loc.T("Chat.List.OffPagePendingLoadFailed"));
                return;
            }

            ListSurface.SetOffPagePendingOpening(false);
        }
        catch (OperationCanceledException)
        {
            ListSurface.SetOffPagePendingOpening(false);
        }
        catch (Exception)
        {
            ListSurface.SetOffPagePendingOpening(false, Loc.T("Chat.List.OffPagePendingLoadFailed"));
        }
    }

    private void ApplyListMode()
    {
        if (BubbleTab is null || ListTab is null) return;
        BubbleTab.IsChecked = !IsListMode;
        ListTab.IsChecked = IsListMode;
        ListFilterPopup.IsOpen = false;
        CloseActivityFlyout(restoreFocus: false);
        if (IsListMode)
        {
            navigation?.Cancel();
            ClearLocateFeedback();
            ConversationLocationHighlight.Clear(this);
            StickyRoot.Visibility = Visibility.Collapsed;
            ListSurface.Activate();
        }
        else Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateStickyRoot);
    }

    private void OnListFilterClick(object sender, RoutedEventArgs args)
    {
        if (ListFilterButton.IsChecked != true || ListSurface.Filter is null)
        {
            ListFilterPopup.IsOpen = false;
            return;
        }
        SearchPalette.Close(restoreFocus: false);
        (DataContext as IChatHost)?.HideMembersTile();
        ListFilterPopup.IsOpen = true;
        if (ListFilterPopup.IsOpen && ListFilterButton.IsKeyboardFocused && InputManager.Current.MostRecentInputDevice is KeyboardDevice)
            ListFilterPanel.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void OnListFilterKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || !ListFilterPopup.IsOpen) return;
        args.Handled = true;
        ListFilterButton.IsChecked = false;
        ListFilterPopup.IsOpen = false;
        ListFilterButton.Focus();
    }

    private void OnListFilterPopupClosed(object? sender, EventArgs args) => ListFilterButton.IsChecked = false;

    static ChatView()
    {
        ChatScroll.IsMessageItem = item => item is ChatItemViewModel
            and not DayDividerViewModel
            and not HistoryEdgeViewModel
            and not FlatThreadBarViewModel
            and not OldRoundActivityViewModel
            and not MessageItemViewModel { IsReply: true };
    }

    private static bool IsChatItemsSource(object? itemsSource, GroupViewModel group) =>
        ReferenceEquals(itemsSource, group.ChatItems) || ReferenceEquals(itemsSource, group.TimelineItems);

    public ChatView()
    {
        composerSendCommand = new LocalCommand(SendFromComposer, () => ObservedGroup?.SendCommand.CanExecute(null) == true);
        InitializeComponent();
        InitializeWebDraftObservation();
        // Esc in the composer (or on its cancel-reply button) drops a pending 回复 (bubbling, so the @ picker gets Esc first).
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && (Composer.IsKeyboardFocusWithin || CancelReplyButton.IsKeyboardFocusWithin)
                && ObservedGroup is { ReplyTarget: not null } group)
            {
                group.CancelReplyCommand.Execute(null);
                FocusComposer();
                args.Handled = true;
            }
        };
        // Align the measured card to the trigger even if the toolbar wraps onto another line.
        ListFilterPopup.CustomPopupPlacementCallback = static (card, button, _) =>
        [
            new(new Point(button.Width - card.Width, button.Height), PopupPrimaryAxis.Horizontal),
            new(new Point(0, button.Height), PopupPrimaryAxis.Horizontal),
            new(new Point(button.Width - card.Width, -card.Height), PopupPrimaryAxis.Horizontal)
        ];
        SetBinding(ObservedGroupProperty, new Binding(nameof(IChatHost.SelectedGroup)));
        SetBinding(HostShowsFriendActivityProperty, new Binding("Settings.ShowFriendActivity") { FallbackValue = true });
        MessageHistory.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => UpdateStickyRoot()));
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Find,
            (_, args) =>
            {
                OpenSearchPalette();
                args.Handled = true;
            },
            (_, args) => { args.CanExecute = Search?.CanOpen == true; args.Handled = true; }));
        InputBindings.Add(new KeyBinding(ApplicationCommands.Find, new KeyGesture(Key.F, ModifierKeys.Control)));
        CommandBindings.Add(new CommandBinding(RetryMessageCommand,
            (_, args) => RetryMessage(args.Parameter),
            (_, args) => args.CanExecute = args.Parameter is MessageItemViewModel message && message.RetryCommand?.CanExecute(null) == true));
        SearchPalette.Closed += OnSearchPaletteClosed;
        DataContextChanged += (_, _) => BindHistoryInventory();
        DataContextChanged += (_, _) => SyncPanelToggle();
        InitializeChatColumn();
        InitializeComposerResize();
        Loaded += (_, _) =>
        {
            BindHistoryInventory();
            EnsureActivityLayout();
            UpdateActivityShown();
        };
        Unloaded += (_, _) =>
        {
            CancelComposerPosition();
            ClearLocateFeedback();
            StopObservingOwner();
            ObservedGroup?.Activity.SetShown(this, false);
            ObservedGroup?.Work.SetWatched(this, false);
            ListFilterPopup.IsOpen = false;
            CloseActivityFlyout(restoreFocus: false);
            CloseModelPickerPopup(restoreFocus: false);
            ObserveAttachmentItems(null);
            if (observedComposer is not null) observedComposer.Removed -= OnComposerAttachmentRemoved;
            observedComposer = null;
            SetActivityLayout(null);
        };
        ActivityFlyoutContent.CloseRequested += () => CloseActivityFlyout(restoreFocus: true);
        ActivityFlyoutContent.PopOutRequested += () =>
        {
            if (flyoutModel is { CanPopOut: true, Member: { } member } && ObservedGroup is { } shown)
            {
                CloseActivityFlyout(restoreFocus: false);
                ActivityDetailWindow.Open(shown, member, Window.GetWindow(this));
            }
        };
        AddHandler(FriendActivityBubbleView.ViewInListRequestedEvent, new EventHandler<NavigationTargetRoutedEventArgs>((_, args) =>
        {
            args.Handled = true;
            NavigateToList(args.Target);
        }));
        AddHandler(FriendActivityBubbleView.JumpToMessageRequestedEvent, new EventHandler<MessageIdRoutedEventArgs>((_, args) =>
        {
            args.Handled = true;
            _ = JumpToMessageByIdSafeAsync(args.MessageId);
        }));
        AddHandler(FriendActivityBubbleView.RecoverWorkspaceRequestedEvent, new EventHandler<WorkspaceFailureRoutedEventArgs>((_, args) =>
        {
            args.Handled = true;
            RecoverWorkspaceFromFailure(args.Failure);
        }));
        AddHandler(FriendActivityBubbleView.OpenActivityDetailRequestedEvent, new EventHandler<MemberRoutedEventArgs>((_, args) =>
        {
            args.Handled = true;
            if (ObservedGroup is { } shown)
                ActivityDetailWindow.Open(shown, args.Member, Window.GetWindow(this));
        }));
        AddHandler(FriendActivityBubbleView.OpenModelPickerRequestedEvent, new EventHandler<MemberRoutedEventArgs>((_, args) =>
        {
            args.Handled = true;
            OpenModelPickerPopup(args.Member);
        }));
        AddHandler(FriendActivityBubbleView.OpenRoundFlyoutRequestedEvent, new EventHandler<RoundFlyoutRoutedEventArgs>((_, args) =>
        {
            args.Handled = true;
            ToggleBubbleActivityFlyout(args.Bubble, args.Mode, args.Anchor);
        }));
        AddHandler(FriendActivityBubbleView.OpenSubagentRequestedEvent, new EventHandler<BackgroundTaskRoutedEventArgs>((_, args) =>
        {
            args.Handled = true;
            if (args.Task is { } task) OpenSubagentEntry(task);
        }));
        AddHandler(FriendActivityBubbleView.OpenCommandTaskRequestedEvent, new EventHandler<BackgroundTaskRoutedEventArgs>((_, args) =>
        {
            args.Handled = true;
            if (args.Task is { } task) OpenCommandTaskEntry(task);
        }));
        AddHandler(FriendActivityBubbleView.OpenBackgroundTasksPanelRequestedEvent, new EventHandler<BackgroundTaskRoutedEventArgs>((_, args) =>
        {
            args.Handled = true;
            OpenBackgroundTasksPanelEntry(args.Task, args.AgentId);
        }));
        ListSurface.LocateInChatRequested += OnListLocateInChatRequested;
        ListSurface.OpenOffPagePendingRequested += OnListOpenOffPagePendingRequested;
        IsVisibleChanged += (_, _) => UpdateActivityShown();
        BindHistoryInventory();
    }

    public void FocusComposer() => Composer.Focus();

    /// <summary>
    /// Cancel-reply, dismiss-notice and send stay keyboard-focusable for Tab users, so clicking or activating them
    /// moves focus back to the composer before their row collapses or the button disables after clearing the draft.
    /// </summary>
    private void OnComposerActionClick(object sender, RoutedEventArgs args) => FocusComposer();

    private void OnComposerActionLostFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (args.NewFocus is not null || sender is not UIElement element || (element.IsVisible && element.IsEnabled))
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsLoaded || !IsVisible || SearchPalette.IsOpen || ListFilterPopup.IsOpen || ActivityFlyout.IsOpen || ModelPickerWindow?.IsActive == true)
            {
                return;
            }

            if (Keyboard.FocusedElement is null or UIElement { IsVisible: false } or UIElement { IsEnabled: false })
            {
                FocusComposer();
            }
        });
    }

    private static readonly DependencyProperty ObservedGroupProperty = DependencyProperty.Register(
        nameof(ObservedGroup), typeof(GroupViewModel), typeof(ChatView),
        new PropertyMetadata(null, (target, args) => ((ChatView)target).OnObservedGroupChanged((GroupViewModel?)args.OldValue, (GroupViewModel?)args.NewValue)));

    /// <summary>The conversation shown here; followed for 回复 focus requests and the inline thread's sticky root.</summary>
    private GroupViewModel? ObservedGroup => (GroupViewModel?)GetValue(ObservedGroupProperty);

    /// <summary>This window's own pill capacity / “+N”; two windows on one conversation must not resize each other (2026-11-08).</summary>
    public static readonly DependencyProperty ActivityLayoutProperty = DependencyProperty.Register(
        nameof(ActivityLayout), typeof(ActivityBarLayout), typeof(ChatView), new PropertyMetadata(null));

    public ActivityBarLayout? ActivityLayout
    {
        get => (ActivityBarLayout?)GetValue(ActivityLayoutProperty);
        private set => SetValue(ActivityLayoutProperty, value);
    }

    private void EnsureActivityLayout()
    {
        if (ActivityLayout is null && ObservedGroup is { } group)
        {
            SetActivityLayout(group);
        }
    }

    private void SetActivityLayout(GroupViewModel? group)
    {
        var oldLayout = ActivityLayout;
        var nextLayout = group is null ? null : new ActivityBarLayout(group.Activity, group);
        if (MessageHistory.ActualWidth > 0) nextLayout?.SetAvailableWidth(ActivityWidth);

        ActivityLayout = nextLayout;
        oldLayout?.Dispose();
    }

    private void OnObservedGroupChanged(GroupViewModel? previous, GroupViewModel? next)
    {
        CancelComposerPosition();
        previous?.Activity.SetShown(this, false);
        previous?.Work.SetWatched(this, false);
        SetActivityLayout(next);
        if (BarSessionFeedback is not null) BarSessionFeedback.Visibility = Visibility.Collapsed;
        ClearLocateFeedback();
        ListFilterPopup.IsOpen = false;
        CloseActivityFlyout(restoreFocus: false);
        if (previous is not null)
        {
            ActivityDetailWindow.CloseFor(previous);
            SubagentActivityWindow.CloseFor(previous.Background);
            CommandActivityWindow.CloseFor(previous.Background);
        }
        CloseModelPickerPopup(restoreFocus: false);
        if (next is not null) Dispatcher.BeginInvoke(UpdateActivityShown);
        if (previous is not null)
        {
            previous.ComposerFocusRequested -= OnComposerFocusRequested;
            previous.ComposerQuoteInserted -= OnComposerQuoteInserted;
            previous.TopLevelSentWithoutComposer -= OnTopLevelSentWithoutComposer;
            CanExecuteChangedEventManager.RemoveHandler(previous.SendCommand, OnSendAvailabilityChanged);
            PropertyChangedEventManager.RemoveHandler(previous, OnObservedThreadChanged, nameof(GroupViewModel.Thread));
            PropertyChangedEventManager.RemoveHandler(previous, OnObservedBranchesChanged, nameof(GroupViewModel.Branches));
            PropertyChangedEventManager.RemoveHandler(previous, OnObservedWorkspaceSessionsChanged, nameof(GroupViewModel.WorkspaceSessions));
            ConversationBranchesWindow.CloseFor(previous.Branches, Window.GetWindow(this));
        }
        if (next is not null)
        {
            next.ComposerFocusRequested += OnComposerFocusRequested;
            next.ComposerQuoteInserted += OnComposerQuoteInserted;
            next.TopLevelSentWithoutComposer += OnTopLevelSentWithoutComposer;
            CanExecuteChangedEventManager.AddHandler(next.SendCommand, OnSendAvailabilityChanged);
            PropertyChangedEventManager.AddHandler(next, OnObservedThreadChanged, nameof(GroupViewModel.Thread));
            PropertyChangedEventManager.AddHandler(next, OnObservedBranchesChanged, nameof(GroupViewModel.Branches));
            PropertyChangedEventManager.AddHandler(next, OnObservedWorkspaceSessionsChanged, nameof(GroupViewModel.WorkspaceSessions));
        }
        composerSendCommand.RaiseCanExecuteChanged();
        ObserveBranches(next);
        ObserveWorkspaceSessions(next?.WorkspaceSessions);
        RefreshWebDraftScope();
        UpdateBrowserPreviewButton();
        ObserveAttachmentItems(next?.Composer.Items);
        if (observedComposer is not null) observedComposer.Removed -= OnComposerAttachmentRemoved;
        observedComposer = next?.Composer;
        if (observedComposer is not null) observedComposer.Removed += OnComposerAttachmentRemoved;
        if (FindAttachmentScroller() is { } scroller) scroller.ScrollToHorizontalOffset(0);
        ScheduleAttachmentStripUpdate();
        UpdateStickyRoot();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ScheduleAttachmentStripUpdate();
    }

    private void ObserveAttachmentItems(System.Collections.Specialized.INotifyCollectionChanged? items)
    {
        if (ReferenceEquals(observedAttachmentItems, items)) return;
        if (observedAttachmentItems is not null) observedAttachmentItems.CollectionChanged -= OnComposerAttachmentItemsChanged;
        observedAttachmentItems = items;
        if (observedAttachmentItems is not null) observedAttachmentItems.CollectionChanged += OnComposerAttachmentItemsChanged;
    }

    private void OnComposerAttachmentItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset && FindAttachmentScroller() is { } scroller)
            scroller.ScrollToHorizontalOffset(0);
        ScheduleAttachmentStripUpdate();
    }

    private void ScheduleAttachmentStripUpdate()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateAttachmentStripState));
    }

    private void OnComposerAttachmentsStripVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) =>
        ScheduleAttachmentStripUpdate();

    private void OnComposerAttachmentsStripLayoutChanged(object sender, SizeChangedEventArgs args) =>
        UpdateAttachmentStripState();

    private void OnComposerAttachmentsScrollChanged(object sender, ScrollChangedEventArgs args) =>
        UpdateAttachmentStripState();

    private void OnComposerAttachmentsPreviewMouseWheel(object sender, MouseWheelEventArgs args)
    {
        if (args.Delta == 0 || FindAttachmentScroller() is not { } scroller || scroller.ScrollableWidth <= 0.5) return;
        var next = Math.Clamp(scroller.HorizontalOffset - args.Delta / 2.0, 0, scroller.ScrollableWidth);
        scroller.ScrollToHorizontalOffset(next);
        UpdateAttachmentStripState();
        args.Handled = true;
    }

    private void OnComposerAttachmentsScrollLeft(object sender, RoutedEventArgs args) => ScrollAttachmentStrip(-1);

    private void OnComposerAttachmentsScrollRight(object sender, RoutedEventArgs args) => ScrollAttachmentStrip(1);

    private void ScrollAttachmentStrip(int direction)
    {
        if (FindAttachmentScroller() is not { } scroller || scroller.ScrollableWidth <= 0.5) return;
        var step = Math.Max(72, scroller.ViewportWidth * 0.75);
        var next = Math.Clamp(scroller.HorizontalOffset + direction * step, 0, scroller.ScrollableWidth);
        scroller.ScrollToHorizontalOffset(next);
        UpdateAttachmentStripState();
        if (direction < 0 && !ComposerAttachmentsLeftButton.IsEnabled)
        {
            if (ComposerAttachmentsRightButton.IsEnabled && ComposerAttachmentsLeftButton.IsKeyboardFocused) ComposerAttachmentsRightButton.Focus();
            else if (ComposerAttachmentsLeftButton.IsKeyboardFocused) FocusComposer();
        }
        else if (direction > 0 && !ComposerAttachmentsRightButton.IsEnabled)
        {
            if (ComposerAttachmentsLeftButton.IsEnabled && ComposerAttachmentsRightButton.IsKeyboardFocused) ComposerAttachmentsLeftButton.Focus();
            else if (ComposerAttachmentsRightButton.IsKeyboardFocused) FocusComposer();
        }
    }

    private ScrollViewer? FindAttachmentScroller()
    {
        if (ComposerAttachments.Template is null) ComposerAttachments.ApplyTemplate();
        return ComposerAttachments.Template?.FindName("PART_AttachmentScroller", ComposerAttachments) as ScrollViewer;
    }

    private void UpdateAttachmentStripState()
    {
        if (!ComposerAttachmentsStrip.IsVisible || FindAttachmentScroller() is not { } scroller)
        {
            ComposerAttachmentsLeftButton.Visibility = Visibility.Collapsed;
            ComposerAttachmentsRightButton.Visibility = Visibility.Collapsed;
            ComposerAttachmentsLeftButton.IsEnabled = false;
            ComposerAttachmentsRightButton.IsEnabled = false;
            return;
        }

        var available = Math.Max(0, ComposerAttachmentsStrip.ActualWidth - ComposerAttachments.Margin.Left - ComposerAttachments.Margin.Right);
        var overflows = available > 1 && scroller.ExtentWidth > available + 0.5;
        if (!overflows)
        {
            ComposerAttachmentsLeftButton.Visibility = Visibility.Collapsed;
            ComposerAttachmentsRightButton.Visibility = Visibility.Collapsed;
            ComposerAttachmentsLeftButton.IsEnabled = false;
            ComposerAttachmentsRightButton.IsEnabled = false;
            if (scroller.HorizontalOffset > 0.5) scroller.ScrollToHorizontalOffset(0);
            return;
        }

        var wasHidden = ComposerAttachmentsLeftButton.Visibility != Visibility.Visible;
        ComposerAttachmentsLeftButton.Visibility = Visibility.Visible;
        ComposerAttachmentsRightButton.Visibility = Visibility.Visible;
        if (wasHidden) ComposerAttachmentsStrip.UpdateLayout();

        var maxOffset = Math.Max(0, scroller.ScrollableWidth);
        var offset = Math.Clamp(scroller.HorizontalOffset, 0, maxOffset);
        ComposerAttachmentsLeftButton.IsEnabled = offset > 0.5;
        ComposerAttachmentsRightButton.IsEnabled = maxOffset > 0.5 && offset < maxOffset - 0.5;
    }

    private void OnComposerAttachmentRemoved(int index)
    {
        if (Window.GetWindow(this) is not { IsActive: true }) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsLoaded || !IsVisible || Window.GetWindow(this) is not { IsActive: true }) return;
            var list = (ItemsControl)FindName("ComposerAttachments");
            if (list is { Items.Count: > 0 } && list.ItemContainerGenerator.ContainerFromIndex(Math.Clamp(index, 0, list.Items.Count - 1)) is { } container
                && FirstFocusable(container) is { } target)
            {
                target.Focus();
                return;
            }
            Composer.Focus();
        });
    }

    private static UIElement? FirstFocusable(DependencyObject root)
    {
        if (root is UIElement { Focusable: true, IsVisible: true } self) return self;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FirstFocusable(VisualTreeHelper.GetChild(root, index)) is { } found) return found;
        return null;
    }

    private void OnComposerFocusRequested()
    {
        HoldComposerBubble(ObservedGroup?.ReplyTarget?.MessageId);
        if (Window.GetWindow(this) is not { IsActive: true }) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsLoaded && IsVisible && Window.GetWindow(this) is { IsActive: true }) Composer.Focus();
        });
    }

    private void OnComposerQuoteInserted()
    {
        HoldComposerBubble(ObservedGroup?.PendingQuotes.LastOrDefault()?.SourceMessageId);
        if (Composer is null) return;
        ComposerQuotesScroller?.ScrollToEnd();
        if (Window.GetWindow(this) is not { IsActive: true }) return;
        Composer.Focus();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (Window.GetWindow(this) is not { IsActive: true }) return;
            ComposerQuotesScroller?.ScrollToEnd();
            Composer.Focus();
        });
    }

    private void OnMessageContextMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;

        var owner = menu.PlacementTarget as FrameworkElement;
        var message = owner?.DataContext as MessageItemViewModel ?? menu.DataContext as MessageItemViewModel;
        var group = ResolveMenuGroup(owner) ?? ObservedGroup;

        if (owner is not null)
        {
            System.Windows.Data.BindingOperations.GetBindingExpression(owner, FrameworkElement.TagProperty)?.UpdateTarget();
            if (group is not null && !ReferenceEquals(owner.Tag, group))
            {
                owner.SetCurrentValue(FrameworkElement.TagProperty, group);
            }
        }

        if (message is not null && !ReferenceEquals(menu.DataContext, message))
        {
            menu.SetCurrentValue(FrameworkElement.DataContextProperty, message);
        }

        RefreshContextMenuBindings(menu);
    }

    private void OnMessageContextMenuClosed(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;
        if (DependencyPropertyHelper.GetValueSource(menu, FrameworkElement.DataContextProperty).BaseValueSource != BaseValueSource.Local)
        {
            menu.InvalidateProperty(FrameworkElement.DataContextProperty);
        }
    }

    private static GroupViewModel? ResolveMenuGroup(DependencyObject? target)
    {
        GroupViewModel? tagged = null;
        for (var current = target; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ListBox { Tag: GroupViewModel listGroup }) return listGroup;
            if (current is ChatHistoryHost { SelectedGroup: { } hostGroup }) return hostGroup;
            if (tagged is null && current is FrameworkElement { Tag: GroupViewModel fallbackGroup }) tagged = fallbackGroup;
        }

        return tagged;
    }

    private static void RefreshContextMenuBindings(ContextMenu menu)
    {
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            System.Windows.Data.BindingOperations.GetBindingExpression(item, MenuItem.CommandProperty)?.UpdateTarget();
            System.Windows.Data.BindingOperations.GetBindingExpression(item, MenuItem.CommandParameterProperty)?.UpdateTarget();
            System.Windows.Data.BindingOperations.GetBindingExpression(item, MenuItem.CommandTargetProperty)?.UpdateTarget();
            System.Windows.Data.BindingOperations.GetBindingExpression(item, UIElement.VisibilityProperty)?.UpdateTarget();
            System.Windows.Data.BindingOperations.GetBindingExpression(item, HeaderedItemsControl.HeaderProperty)?.UpdateTarget();
        }
    }

    private void OnSendAvailabilityChanged(object? sender, EventArgs args) => composerSendCommand.RaiseCanExecuteChanged();

    private bool HoldComposerBubble(Guid? sourceId)
    {
        if (sourceId is not { } id || IsListMode || MessageHistory.ActiveList is not { } list || !ChatScroll.HoldBubble(list, id))
            return false;
        CancelComposerPosition();
        navigation?.Cancel();
        return true;
    }

    private void SendFromComposer()
    {
        if (ObservedGroup is not { } group || !group.SendCommand.CanExecute(null)) return;
        var sourceId = group.ReplyTarget?.MessageId ?? group.PendingQuotes.LastOrDefault()?.SourceMessageId;
        if (HoldComposerBubble(sourceId))
        {
            // Supplying the callback also prevents a delayed confirmation from
            // unfolding a different, outer thread while the reader is browsing.
            group.SendFromComposer((thread, message, _) =>
            {
                if (thread is null && MessageHistory.ActiveList is { } list) ChatScroll.TrackLocalAppend(list, message);
            });
            return;
        }
        TrackComposerPosition(group, group.SendFromComposer);
    }

    private void OnTopLevelSentWithoutComposer(MessageItemViewModel message)
    {
        if (ObservedGroup is { } group && IsLoaded && IsVisible)
            TrackComposerPosition(group, onSent => onSent(null, message, null));
    }

    private void RetryMessage(object? parameter)
    {
        if (ObservedGroup is { } group && parameter is MessageItemViewModel { RetryCommand: { } retry } && retry.CanExecute(null))
            TrackComposerPosition(group, onSent => retry.Execute(onSent));
    }

    private void TrackComposerPosition(GroupViewModel group, Action<ComposerMessageSent> send)
    {
        CancelComposerPosition();
        navigation?.Cancel();
        var source = new CancellationTokenSource();
        composerPosition = source;
        var token = source.Token;
        var branchId = group.Branches?.ViewedBranchId;
        var initialList = MessageHistory.ActiveList is { } shown && IsChatItemsSource(shown.ItemsSource, group)
            ? shown : null;
        var initialVersion = initialList is null ? 0 : ChatScroll.NavigationVersion(initialList);
        send((thread, message, confirmation) =>
        {
            if (thread is null && initialList is not null) ChatScroll.TrackLocalAppend(initialList, message);
            _ = PositionSentMessageAsync(group, branchId, initialList, initialVersion, thread, message, confirmation, source, token);
        });
    }

    private void CancelComposerPosition()
    {
        if (composerPosition is not { } source) return;
        composerPosition = null;
        source.Cancel();
        source.Dispose();
    }

    private async Task PositionSentMessageAsync(GroupViewModel group, Guid? branchId, ListBox? initialList, int initialVersion,
        ThreadViewModel? thread, MessageItemViewModel message, Task? confirmation, CancellationTokenSource source, CancellationToken token)
    {
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(composerPosition, source)
            && ReferenceEquals((DataContext as IChatHost)?.SelectedGroup, group)
            && group.Branches?.ViewedBranchId == branchId
            && (thread is null || group.ContainsInlineThread(thread) && thread.Replies.Contains(message));
        bool CanStart() => Current() && (initialList is null || ReferenceEquals(MessageHistory.ActiveList, initialList)
            && ChatScroll.NavigationVersion(initialList) == initialVersion);

        try
        {
            if (confirmation is not null)
            {
                await confirmation.WaitAsync(token);
                if (message.MessageId is null || message.IsFailed) return;
            }

            var until = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < until && CanStart())
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
                if (!CanStart()) return;
                if (!MessageHistory.IsPreparing && MessageHistory.ActiveList is { IsLoaded: true } list
                    && IsChatItemsSource(list.ItemsSource, group))
                {
                    using var hold = ChatScroll.HoldNavigation(list, () =>
                    {
                        if (ReferenceEquals(composerPosition, source)) CancelComposerPosition();
                    });
                    var version = ChatScroll.NavigationVersion(list);
                    bool CanReveal() => Current() && hold.IsCurrent && ReferenceEquals(MessageHistory.ActiveList, list)
                        && !MessageHistory.IsPreparing && ChatScroll.NavigationVersion(list) == version;
                    if (thread is not null)
                    {
                        if (confirmation is not null) thread.Root.IsThreadFolded = false;
                        if (!thread.Root.IsThreadExpanded) return;
                    }
                    var scrollItem = thread is not null && list.Items.Contains(message) ? message : thread?.TimelineRoot ?? message;
                    await ChatScroll.ScrollToElementAsync(list, scrollItem,
                        row => FindItemElement(row, message, bubble: true), token, CanReveal,
                        thread is not null ? ReplyTopInset : StickyTopInset,
                        highlightItem: message, navigation: hold, markLocation: false);
                    return;
                }
                await Task.Delay(16, token);
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { /* The message stays sent if the view cannot realize its container. */ }
        finally
        {
            if (ReferenceEquals(composerPosition, source))
            {
                composerPosition = null;
                source.Dispose();
            }
        }
    }

    private double StickyTopInset() => StickyRoot.Visibility == Visibility.Visible ? StickyRoot.ActualHeight + 12 : 24;

    private double ReplyTopInset() => StickyRoot.Visibility == Visibility.Visible ? Math.Max(56, StickyRoot.ActualHeight + 12) : 56;

    internal Task NavigateReplyCueAsync(Guid messageId) => OnJumpRequestedAsync(messageId, CancellationToken.None);

    private void OnObservedThreadChanged(object? sender, PropertyChangedEventArgs args) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateStickyRoot);

    /// <summary>
    /// While reading down an unfolded thread whose root has scrolled away above, the root stays pinned at the top
    /// as a compact bar (2026-11-02 user: 向下滑动固定被回复窗口到顶部). Click jumps back; the chevron folds the replies.
    /// </summary>
    private void UpdateStickyRoot()
    {
        if (IsListMode)
        {
            if (StickyRoot.Visibility != Visibility.Collapsed) StickyRoot.Visibility = Visibility.Collapsed;
            return;
        }

        MessageItemViewModel? pinned = null;
        if (ObservedGroup is { } group && group.ChatStream.ExpandedThreads.Count > 0
            && MessageHistory.ActiveList is { IsLoaded: true } list && ReferenceEquals(list.ItemsSource, group.ChatItems)
            && FindVisualDescendant<VirtualizingPanel>(list) is { } panel)
        {
            // Spans can overlap. Use the actual first readable reply, not the
            // earliest root whose range happens to cross the viewport.
            var firstTop = list.ActualHeight;
            foreach (var child in panel.Children)
            {
                if (child is not ListBoxItem { IsVisible: true, ActualHeight: > 0 } container) continue;
                var root = container.DataContext switch
                {
                    MessageItemViewModel message => message.ChatRoot,
                    FriendActivityBubbleViewModel { IsChatChild: true } bubble => bubble.HostedMessage?.ChatRoot,
                    _ => null
                };
                if (root is null) continue;
                var top = container.TranslatePoint(default, list).Y;
                if (top >= firstTop || top + container.ActualHeight <= 48) continue;
                var target = root.InlineThread is { } thread && group.TryGetExpandedChatThreadSpan(thread, out var index, out _)
                    ? group.ChatItems[index] : root.InlineThread?.TimelineRoot ?? root;
                if (list.ItemContainerGenerator.ContainerFromItem(target) is FrameworkElement rootRow)
                {
                    if (rootRow.TranslatePoint(default, list).Y >= -24) continue;
                }
                else if (list.Items.IndexOf(target) >= list.ItemContainerGenerator.IndexFromContainer(container)) continue;
                pinned = root;
                firstTop = top;
            }
        }

        if (!ReferenceEquals(StickyRoot.DataContext, pinned)) StickyRoot.DataContext = pinned;
        StickyCount.DataContext = pinned is null ? null : (object?)ObservedGroup!.ChatStream.ThreadBar(pinned) ?? pinned.InlineThread;
        StickyRoot.Visibility = pinned is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (FindVisualDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private async void OnStickyJump(object sender, RoutedEventArgs args)
    {
        CancelComposerPosition();
        navigation?.Cancel();
        if (StickyRoot.DataContext is MessageItemViewModel root && MessageHistory.ActiveList is { } list)
        {
            var target = ResolveThreadRootDisplayTarget(list, root);
            try
            {
                await ChatScroll.ScrollToItemAsync(list, target, CancellationToken.None,
                    () => ReferenceEquals(MessageHistory.ActiveList, list), smooth: true);
            }
            catch (OperationCanceledException) { }
            catch (InvalidOperationException) { }
        }
    }

    private async void OnStickyFold(object sender, RoutedEventArgs args)
    {
        if (StickyRoot.DataContext is not MessageItemViewModel root || MessageHistory.ActiveList is not { } list) return;
        // Hold the first readable neighbour before removing replies, just like the inline toggle.
        bool SurvivesFold(MessageItemViewModel message)
        {
            for (var parent = message.ChatRoot; parent is not null; parent = parent.ChatRoot)
                if (parent == root) return false;
            return true;
        }

        var panel = FindVisualDescendant<VirtualizingStackPanel>(list);
        var neighbour = panel?.Children.OfType<ListBoxItem>()
            .Where(item => item.IsVisible && item.DataContext is MessageItemViewModel other && SurvivesFold(other))
            .Select(item => (Row: item, Top: item.TranslatePoint(default, list).Y))
            .Where(item => item.Top < list.ActualHeight && item.Top + item.Row.ActualHeight > StickyTopInset())
            .OrderBy(item => item.Top).FirstOrDefault().Row;
        if (neighbour is not null && panel is not null)
        {
            var relativeTop = panel.GetItemOffset(neighbour) - panel.VerticalOffset;
            ToggleThread(root, neighbour);
            // Start the next measure at the retained row, before virtualization can
            // recycle it. HoldExpansion corrects any height changes during layout.
            panel.SetVerticalOffset(Math.Max(0, panel.GetItemOffset(neighbour) - relativeTop));
            return;
        }
        ToggleThread(root);
        if (!ReferenceEquals(MessageHistory.ActiveList, list)) return;

        // All visible replies disappeared. Return to the folded root.
        try
        {
            await ChatScroll.ScrollToItemAsync(list, ResolveThreadRootDisplayTarget(list, root), CancellationToken.None,
                () => ReferenceEquals(MessageHistory.ActiveList, list));
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }
    }

    private object ResolveThreadRootDisplayTarget(ListBox list, MessageItemViewModel root)
    {
        var target = (object)(root.InlineThread?.TimelineRoot ?? root);
        if (!list.Items.Contains(target) && ObservedGroup is { } group && root.MessageId is { } rootId
            && group.ChatStream.ResolveDisplayItem(rootId) is { } hosted && list.Items.Contains(hosted))
        {
            return hosted;
        }
        return target;
    }

    private void OnSideQuestionsClick(object sender, RoutedEventArgs args)
    {
        if (sender is not ButtonBase button || ObservedGroup?.Branches is not { } branches) return;
        args.Handled = true;
        if (button.ContextMenu is { IsOpen: true } shown)
        {
            shown.IsOpen = false;
            return;
        }

        var targets = branches.SideQuestions;
        if (button.DataContext is FlatThreadBarViewModel bar)
        {
            targets = targets.Where(item => item.SideQuestionSourceMessageId == bar.Root.MessageId).ToArray();
            if (targets.Count == 1)
            {
                branches.OpenWindowCommand.Execute(targets[0]);
                return;
            }
        }

        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        foreach (var item in targets)
            menu.Items.Add(new MenuItem
            {
                Header = item.Title,
                Command = branches.OpenWindowCommand,
                CommandParameter = item
            });

        button.ContextMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (!ReferenceEquals(button.ContextMenu, menu)) return;
            button.ContextMenu = null;
        };
        menu.IsOpen = true;
    }

    private void OnFlatThreadToggle(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: FlatThreadBarViewModel bar } button) return;
        args.Handled = true;
        ToggleThread(bar.Root, button);
    }

    private void OnThreadToggle(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: MessageItemViewModel root } button) return;
        args.Handled = true;
        ToggleThread(root, button);
    }

    private void ToggleThread(MessageItemViewModel root, FrameworkElement? anchor = null)
    {
        if (ObservedGroup is not { } group) return;
        CancelComposerPosition();
        navigation?.Cancel();
        if (anchor is not null)
        {
            // The loading caption alone can still fit within the bottom tolerance.
            // Do not re-pin before the first page of replies arrives.
            var loading = root.HasThread && !root.IsThreadExpanded && root.InlineThread is null or { IsLoading: true };
            ChatScroll.HoldExpansion(anchor, resumeFollow: !loading);
        }
        else HoldReadingPosition();
        if (group.ChatStream.ToggleLocalThread(root))
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateStickyRoot);
            return;
        }
        if (group.ThreadOpener is not null)
        {
            group.ToggleThreadCommand.Execute(root);
        }
        else if (root.InlineThread is not null)
        {
            root.IsThreadFolded = !root.IsThreadFolded;
        }
        else
        {
            return;
        }
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateStickyRoot);
    }

    private void OnChatRootClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: MessageItemViewModel { ChatRoot.MessageId: { } id } }) return;
        args.Handled = true;
        _ = JumpToMessageByIdSafeAsync(id);
    }

    private void OnQuoteJumpClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ComposerQuoteViewModel { SourceMessageId: null } legacy })
        {
            legacy.IsExpanded = !legacy.IsExpanded;
            args.Handled = true;
            return;
        }
        var source = (sender as FrameworkElement)?.DataContext switch
        {
            MessageItemViewModel reply => reply.QuoteJumpTargetId,
            ComposerQuoteViewModel quote => quote.SourceMessageId,
            _ => null
        };
        if (source is not { } targetId) return;
        args.Handled = true;
        _ = JumpToMessageByIdSafeAsync(targetId);
    }

    private DispatcherTimer? locateFeedbackTimer;

    internal void ShowLocateFeedback(string message)
    {
        if (ChatLocateFeedback is null || string.IsNullOrWhiteSpace(message)) return;
        ChatLocateFeedback.Text = message;
        ChatLocateFeedback.ToolTip = message;
        ChatLocateFeedback.Visibility = Visibility.Visible;
        if (locateFeedbackTimer is null)
        {
            locateFeedbackTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
            locateFeedbackTimer.Tick += (_, _) => ClearLocateFeedback();
        }
        locateFeedbackTimer.Stop();
        locateFeedbackTimer.Start();
    }

    private void ClearLocateFeedback()
    {
        locateFeedbackTimer?.Stop();
        if (ChatLocateFeedback is null) return;
        ChatLocateFeedback.Visibility = Visibility.Collapsed;
        ChatLocateFeedback.Text = string.Empty;
        ChatLocateFeedback.ToolTip = null;
    }

    private static string FormatLocateError(Exception exception) => exception switch
    {
        HarnessHubBusinessException business => business.Code switch
        {
            BusinessErrorCodes.NotFound or BusinessErrorCodes.Forbidden => Loc.T("Chat.0161"),
            BusinessErrorCodes.InvalidCursor => Loc.T("Chat.0162"),
            BusinessErrorCodes.ValidationError => Loc.T("Chat.0163"),
            _ => Loc.T("Chat.0164")
        },
        InvalidOperationException invalid when !string.IsNullOrWhiteSpace(invalid.Message) => invalid.Message,
        _ => Loc.T("Chat.0783")
    };

    private async Task JumpToMessageByIdSafeAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        if (ObservedGroup is not { } group) return;
        ClearLocateFeedback();
        if (messageId == Guid.Empty)
        {
            ShowLocateFeedback(Loc.T("Conn.0004"));
            return;
        }
        if (IsListMode) SetListMode(false);

        if (cancellationToken.IsCancellationRequested) return;
        group.ChatStream.ExpandForNavigation(messageId);
        // Fast-path: if target is already projected in ChatItems (or inside an anchored friend bubble),
        // jump and highlight directly without requiring a network round-trip.
        if (group.ChatStream.ResolveDisplayItem(messageId) is { } displayItem
            && MessageHistory.ActiveList is { IsLoaded: true } list
            && list.Items.Contains(displayItem))
        {
            CancelComposerPosition();
            navigation?.Cancel();
            using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            navigation = source;
            var token = source.Token;
            try
            {
                await ChatScroll.ScrollToItemAsync(list, displayItem, token,
                    () => !token.IsCancellationRequested && !IsListMode && list.IsVisible
                        && ReferenceEquals(ObservedGroup, group) && ReferenceEquals(MessageHistory.ActiveList, list),
                    smooth: true);
                return;
            }
            catch (OperationCanceledException) { return; }
            catch (InvalidOperationException)
            {
                if (token.IsCancellationRequested || IsListMode || !ReferenceEquals(ObservedGroup, group)) return;
            }
            finally { if (ReferenceEquals(navigation, source)) navigation = null; }
        }

        // Otherwise load via host navigation (which may load older history or unfold a thread).
        try
        {
            await OnJumpRequestedAsync(messageId, cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(ObservedGroup, group))
                ShowLocateFeedback(FormatLocateError(ex));
        }
    }
    /// <summary>Call before a theme swap re-templates the messages.</summary>
    public void HoldReadingPosition()
    {
        if (MessageHistory.ActiveList is { } list)
        {
            ChatScroll.HoldPosition(list);
        }
    }

    private void BindHistoryInventory()
    {
        StopObservingOwner();
        ObserveSettings();
        Search = (DataContext as IChatHost)?.Search;
        observedSearch = Search;
        if (observedSearch is not null) observedSearch.JumpRequested += OnJumpRequestedAsync;
        if (DataContext is MainWindowViewModel selectionOwner)
        {
            earlyOwner = selectionOwner;
            earlyOwner.ConversationChanging += OnConversationChanging;
        }
        else if (DataContext is INotifyPropertyChanged owner)
        {
            observedOwner = owner;
            PropertyChangedEventManager.AddHandler(owner, OnOwnerSelectionChanged, nameof(IChatHost.SelectedGroup));
        }
        MessageHistory.PrepareFor((DataContext as IChatHost)?.SelectedGroup);
        if (DataContext is MainWindowViewModel main)
        {
            BindingOperations.SetBinding(MessageHistory, ChatHistoryHost.AvailableGroupsProperty,
                new Binding(nameof(MainWindowViewModel.Groups)) { Source = main, Mode = BindingMode.OneWay });
        }
        else
        {
            // Pop-out windows own one fixed group; avoid binding to a nonexistent Groups property.
            BindingOperations.ClearBinding(MessageHistory, ChatHistoryHost.AvailableGroupsProperty);
            MessageHistory.AvailableGroups = null;
        }
    }

    /// <summary>
    /// 搜索聊天记录 (Ctrl+F anywhere in the window, the rail's search icon): the in-window palette over this conversation.
    /// Opening it again while open returns to its search box.
    /// </summary>
    public void OpenSearchPalette()
    {
        if (Search?.CanOpen != true) return;
        ListFilterPopup.IsOpen = false;
        (DataContext as IChatHost)?.HideMembersTile();
        SearchPalette.Open(Search);
    }

    /// <summary>After Esc the palette has put focus back; after a jump (or a forced close) the composer takes it.</summary>
    private void OnSearchPaletteClosed()
    {
        if (!IsVisible) return;
        if (Keyboard.FocusedElement is not Visual focused || SearchPalette.IsAncestorOf(focused)) FocusComposer();
    }

    private void StopObservingOwner()
    {
        navigation?.Cancel();
        ConversationLocationHighlight.Clear(this);
        SearchPalette.Close(restoreFocus: false);
        if (observedSearch is not null)
        {
            observedSearch.JumpRequested -= OnJumpRequestedAsync;
            observedSearch.CloseHistoryWindows();
        }
        observedSearch = null;
        if (earlyOwner is not null) earlyOwner.ConversationChanging -= OnConversationChanging;
        earlyOwner = null;
        if (observedOwner is not null)
            PropertyChangedEventManager.RemoveHandler(observedOwner, OnOwnerSelectionChanged, nameof(IChatHost.SelectedGroup));
        observedOwner = null;
        if (observedSettings is not null) observedSettings.PropertyChanged -= OnSettingsChanged;
        observedSettings = null;
    }

    private static readonly DependencyProperty HostShowsFriendActivityProperty = DependencyProperty.Register(
        nameof(HostShowsFriendActivity), typeof(bool), typeof(ChatView),
        new PropertyMetadata(true, (target, _) => ((ChatView)target).UpdateActivityShown()));

    private bool HostShowsFriendActivity => (bool)GetValue(HostShowsFriendActivityProperty);

    private SettingsViewModel? Settings =>
        (DataContext as MainWindowViewModel)?.Settings ?? (DataContext as ChatWindowViewModel)?.Settings;

    private bool ShowsFriendActivity => Settings?.ShowFriendActivity ?? HostShowsFriendActivity;

    private void ObserveSettings()
    {
        var next = Settings;
        if (ReferenceEquals(observedSettings, next)) return;
        if (observedSettings is not null) observedSettings.PropertyChanged -= OnSettingsChanged;
        observedSettings = next;
        if (next is not null) next.PropertyChanged += OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SettingsViewModel.ShowFriendActivity) or null or "")
            UpdateActivityShown();
    }

    private void OnConversationChanging(GroupViewModel? group)
    {
        CancelComposerPosition();
        ClearLocateFeedback();
        navigation?.Cancel();
        ConversationLocationHighlight.Clear(this);
        ListFilterPopup.IsOpen = false;
        SearchPalette.Close(restoreFocus: false);
        CloseActivityFlyout(restoreFocus: false);
        CloseModelPickerPopup(restoreFocus: false);
        MessageHistory.PrepareFor(group);
    }

    private void OnOwnerSelectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        MessageHistory.PrepareFor((DataContext as IChatHost)?.SelectedGroup);
    }

    /// <summary>
    /// Navigates to <paramref name="messageId"/> strictly within <paramref name="expectedGroup"/> using the existing
    /// jump-by-ID path (used by standalone subagent activity windows for confirmed <c>MessageId</c> receipts).
    /// </summary>
    public Task JumpToMessageAsync(GroupViewModel expectedGroup, Guid messageId, CancellationToken cancellationToken = default)
    {
        if (DataContext is not IChatHost owner || !ReferenceEquals(owner.SelectedGroup, expectedGroup))
            throw new InvalidOperationException(Loc.T("Chat.0711"));
        return OnJumpRequestedAsync(messageId, cancellationToken);
    }

    internal FriendActivityBubbleViewModel? FindMemberActivity(GroupViewModel group, ViewModels.Members.MemberViewModel member)
    {
        if (!ReferenceEquals((DataContext as IChatHost)?.SelectedGroup, group)) return null;
        var key = ActivityBarViewModel.MemberKey(member);
        var bubbles = group.ChatItems.OfType<FriendActivityBubbleViewModel>();
        return bubbles.LastOrDefault(bubble => bubble.MemberKey == key && !bubble.IsHistoricalSnapshot)
            ?? bubbles.LastOrDefault(bubble => bubble.MemberKey == key);
    }

    internal async Task JumpToMemberActivityAsync(GroupViewModel group, ViewModels.Members.MemberViewModel member)
    {
        var branch = group.Branches?.ViewedBranchId;
        if (FindMemberActivity(group, member) is null) return;
        ClearLocateFeedback();
        if (IsListMode) SetListMode(false);
        CancelComposerPosition();
        navigation?.Cancel();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        if (group.Branches?.ViewedBranchId != branch || FindMemberActivity(group, member) is not { } bubble
            || MessageHistory.ActiveList is not { } list || !list.Items.Contains(bubble)) return;

        bool Current() => IsLoaded && !IsListMode && ReferenceEquals((DataContext as IChatHost)?.SelectedGroup, group)
            && group.Branches?.ViewedBranchId == branch && ReferenceEquals(MessageHistory.ActiveList, list);
        try { await ChatScroll.ScrollToItemAsync(list, bubble, CancellationToken.None, Current, smooth: true); }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { if (Current()) ShowLocateFeedback(Loc.T("Chat.0001")); }
    }

    private async Task OnJumpRequestedAsync(Guid messageId, CancellationToken cancellationToken)
    {
        if (DataContext is not IChatHost owner || owner.SelectedGroup is not { } group)
            throw new InvalidOperationException(Loc.T("Shell.0070"));
        ClearLocateFeedback();
        if (IsListMode) SetListMode(false);
        CancelComposerPosition();
        navigation?.Cancel();
        ConversationLocationHighlight.Clear(this);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        navigation = source;
        var token = source.Token;
        // A newly attached history still resets its list and scrolls to the end. Taking a hold
        // before that reset cancels the jump. In this case ScrollToElementAsync takes its own
        // hold below, once the target history is ready and bound to this group.
        using var hold = !MessageHistory.IsPreparing && MessageHistory.ActiveList is { } initial
            && IsChatItemsSource(initial.ItemsSource, group) ? ChatScroll.HoldNavigation(initial, source.Cancel) : null;
        bool Current() => !token.IsCancellationRequested && !IsListMode && IsLoaded && ReferenceEquals(DataContext, owner) &&
            ReferenceEquals(owner.SelectedGroup, group) && hold?.IsCurrent != false;
        try
        {
            var target = await owner.NavigateToMessageAsync(messageId, token);
            token.ThrowIfCancellationRequested();
            if (!Current() || !ReferenceEquals(target.Group, group)) throw new OperationCanceledException(token);
            group.ChatStream.ExpandForNavigation(messageId);
            var until = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < until)
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
                if (!Current()) throw new OperationCanceledException(token);
                if (target.Thread is { } ownerThread && !group.ContainsInlineThread(ownerThread))
                    throw new OperationCanceledException(token);

                group.ChatStream.ExpandForNavigation(messageId);
                if (!MessageHistory.IsPreparing && MessageHistory.ActiveList is { IsLoaded: true } list
                    && IsChatItemsSource(list.ItemsSource, group) && target.Thread?.IsLoading != true)
                {
                    bool StillHere() => Current() && !MessageHistory.IsPreparing
                        && ReferenceEquals(MessageHistory.ActiveList, list) && IsChatItemsSource(list.ItemsSource, group);
                    var outer = target.OuterItem ?? target.Item;
                    var resolved = group.ChatStream.ResolveDisplayItem(messageId);
                    var row = resolved ?? outer;
                    try
                    {
                        if (target.Thread is { } thread && resolved is null)
                        {
                            await RevealInlineReplyAsync(list, thread, target.Item, token,
                                () => StillHere() && group.ContainsInlineThread(thread), ReplyTopInset, hold);
                        }
                        else if (list.Items.Contains(row))
                        {
                            var insideCard = row is ApprovalRunViewModel && !ReferenceEquals(row, target.Item);
                            await ChatScroll.ScrollToElementAsync(list, row,
                                insideCard ? container => FindItemElement(container, target.Item) : null,
                                token, StillHere, topInset: target.Thread is not null || group.ChatStream.DisplayParent(messageId) is not null
                                    ? ReplyTopInset : null, highlightItem: row, navigation: hold);
                        }
                        else
                        {
                            await Task.Delay(16, token);
                            continue;
                        }
                        Window.GetWindow(this)?.Activate();
                        return;
                    }
                    catch (OperationCanceledException) when (StillHere() && !list.Items.Contains(row)
                        && (group.ChatStream.DisplayParent(messageId) is not null
                            || group.ChatStream.MessageHost(messageId) is not null))
                    {
                        // The projected row disappeared, but the user did not cancel or switch chats.
                    }
                }
                await Task.Delay(16, token);
            }
            throw new InvalidOperationException(Loc.T("Chat.0001"));
        }
        finally { if (ReferenceEquals(navigation, source)) navigation = null; }
    }

    /// <summary>
    /// Brings a reply of an unfolded thread into view inside the main timeline and marks it. When replies are
    /// projected directly into the virtualized timeline, scrolls straight to the reply container without
    /// realizing the whole thread; falls back to searching inside the root container otherwise.
    /// </summary>
    public static async Task<bool> RevealInlineReplyAsync(ListBox list, ThreadViewModel thread, object item, CancellationToken token, Func<bool> current,
        Func<double>? topInset = null, ChatScroll.NavigationHold? navigation = null, bool markLocation = true)
    {
        thread.Root.IsThreadFolded = false;
        if (list.Items.Contains(item))
        {
            await ChatScroll.ScrollToElementAsync(list, item, null, token, current,
                topInset ?? (() => 56), highlightItem: item, navigation: navigation, markLocation: markLocation);
            return true;
        }
        await ChatScroll.ScrollToElementAsync(list, thread.TimelineRoot, root => FindItemElement(root, item), token, current,
            topInset ?? (() => 56), highlightItem: item, navigation: navigation, markLocation: markLocation);
        return true;
    }

    /// <summary>The element showing <paramref name="item"/> inside a realized timeline row (an inline reply).</summary>
    private static FrameworkElement? FindItemElement(DependencyObject root, object item, bool bubble = false)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is FrameworkElement element && ReferenceEquals(element.DataContext, item)
                && (bubble ? element.Name == "Bubble" : element is ContentPresenter)) return element;
            if (FindItemElement(child, item, bubble) is { } nested) return nested;
        }
        return null;
    }

    private void OnNewMessagesClick(object sender, RoutedEventArgs eventArgs)
    {
        if (MessageHistory.ActiveList is not { } list)
        {
            return;
        }
        CancelComposerPosition();
        ChatScroll.ScrollToEnd(list, readerInitiated: true);

        // The button hides once the reader is at the bottom; keep keyboard focus in the conversation.
        list.Focus();
    }

    /// <summary>Keyboard primary action for the focused item: expand a card, load older history, retry a failed send, expand long code.</summary>
    private void OnChatItemKeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (eventArgs.Key is not (Key.Enter or Key.Space) || eventArgs.OriginalSource != sender)
        {
            return;
        }

        var item = ((FrameworkElement)sender).DataContext;
        if (item is MessageItemViewModel { IsFailed: true } message)
        {
            RetryMessage(message);
            eventArgs.Handled = true;
            return;
        }
        var command = item switch
        {
            InteractionCardViewModel card => card.ToggleCardCommand,
            DecisionCardViewModel card => card.ToggleCardCommand,
            ApprovalRunViewModel run => run.ToggleCardCommand,
            HistoryEdgeViewModel edge => edge.LoadCommand,
            MessageItemViewModel { IsCodeLong: true } code => code.ToggleCodeCommand,
            _ => null
        };
        if (command?.CanExecute(null) == true)
        {
            command.Execute(null);
            eventArgs.Handled = true;
        }
    }

    private ICommand? ResolveOpenMemberCommand() =>
        (DataContext as MainWindowViewModel)?.OpenMemberCommand
        ?? (DataContext as ChatWindowViewModel)?.OpenMemberCommand
        ?? ObservedGroup?.OpenMemberCommand;

    private ConversationWorkspaceViewModel? observedWorkspaceSessions;
    private bool trackingSessionFeedback;

    internal bool IsObserving(GroupViewModel? group) => group is not null && ReferenceEquals(ObservedGroup, group);

    internal void NotifySessionFeedback(bool restarted) => SetSessionFeedbackVisible(restarted);

    private void SetSessionFeedbackVisible(bool restarted)
    {
        if (BarSessionFeedback is null) return;
        trackingSessionFeedback = restarted;
        BarSessionFeedback.Visibility = restarted && !string.IsNullOrEmpty(ObservedGroup?.WorkspaceSessions?.ActionableFeedbackText)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnObservedWorkspaceSessionsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => ObserveWorkspaceSessions(ObservedGroup?.WorkspaceSessions));
            return;
        }
        ObserveWorkspaceSessions(ObservedGroup?.WorkspaceSessions);
    }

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
        if (BarSessionFeedback is null) return;
        if (!string.IsNullOrEmpty(ObservedGroup?.WorkspaceSessions?.ActionableFeedbackText))
        {
            if (trackingSessionFeedback)
                BarSessionFeedback.Visibility = Visibility.Visible;
        }
        else
        {
            trackingSessionFeedback = false;
            BarSessionFeedback.Visibility = Visibility.Collapsed;
        }
    }

    private static readonly DependencyPropertyKey ModelPickerWindowPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(ModelPickerWindow), typeof(ModelPickerWindow), typeof(ChatView), new PropertyMetadata(null));

    /// <summary>The open non-modal model picker window for this chat view; null while closed.</summary>
    public ModelPickerWindow? ModelPickerWindow
    {
        get => (ModelPickerWindow?)GetValue(ModelPickerWindowPropertyKey.DependencyProperty);
        private set => SetValue(ModelPickerWindowPropertyKey, value);
    }

    /// <summary>The open composer model picker view (also used by checks); null while closed.</summary>
    public ModelPickerPopupView? ModelPickerView => ModelPickerWindow is { IsVisible: true } window ? window.PickerContent : null;

    /// <summary>The open composer model picker view model (also used by checks); null while closed.</summary>
    public ModelPickerPopupViewModel? ModelPickerPopupModel => ModelPickerWindow is { IsVisible: true } window ? window.ViewModel : null;

    private void OnModelButtonClick(object sender, RoutedEventArgs args)
    {
        var owner = Window.GetWindow(this);
        var open = ModelPickerWindow ?? (owner is not null && ObservedGroup is { } group ? ModelPickerWindow.FindOpen(owner, group) : null);
        if (open is not null && !ReferenceEquals(open, ModelPickerWindow))
        {
            ModelPickerWindow = open;
            open.Closed += OnModelPickerWindowClosed;
        }
        if (ModelPickerWindow is { WindowState: WindowState.Minimized } minimized)
        {
            OwnedWindowFocus.ActivateAndFocus(minimized, owner, minimized.PickerContent.FocusDefault);
            return;
        }
        if (ModelPickerWindow is { IsVisible: true })
        {
            CloseModelPickerPopup(restoreFocus: true);
            return;
        }
        OpenModelPickerPopup();
    }

    public ModelPickerPopupViewModel? OpenModelPickerPopup(ViewModels.Members.MemberViewModel? member = null)
    {
        if (ObservedGroup is not { HasModelPicker: true } group) return null;
        if (Window.GetWindow(this) is not { } owner) return null;
        member = member is not null ? group.ResolveCurrentMember(member) : null;
        var existing = ModelPickerWindow ?? ModelPickerWindow.FindOpen(owner, group);
        if (existing is not null && !ReferenceEquals(existing, ModelPickerWindow))
        {
            ModelPickerWindow = existing;
            existing.Closed += OnModelPickerWindowClosed;
        }
        if (ModelPickerWindow is { IsVisible: true } current && (member is not null || current.WindowState == WindowState.Minimized))
        {
            if (member is not null) current.SelectMember(member);
            OwnedWindowFocus.ActivateAndFocus(current, owner, current.PickerContent.FocusDefault);
            return current.ViewModel;
        }
        ListFilterPopup.IsOpen = false;
        CloseActivityFlyout(restoreFocus: false);
        CloseModelPickerPopup(restoreFocus: false);

        var window = new ModelPickerWindow(owner, group, ModelButton);
        if (member is not null) window.SelectMember(member);
        ModelPickerWindow = window;
        window.Closed += OnModelPickerWindowClosed;
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner, window.PickerContent.FocusDefault);
        return window.ViewModel;
    }

    public void CloseModelPickerPopup(bool restoreFocus)
    {
        if (ModelPickerWindow is not { } window) return;
        window.Closed -= OnModelPickerWindowClosed;
        ModelPickerWindow = null;
        if (window.IsLoaded || window.IsVisible) window.Close();
        if (restoreFocus && Window.GetWindow(this)?.IsActive == true && ModelButton is { IsVisible: true }) ModelButton.Focus();
    }

    private void OnModelPickerWindowClosed(object? sender, EventArgs args)
    {
        if (sender is not ModelPickerWindow window) return;
        window.Closed -= OnModelPickerWindowClosed;
        if (ReferenceEquals(window, ModelPickerWindow)) ModelPickerWindow = null;
        if (Window.GetWindow(this)?.IsActive == true && IsVisible && ModelButton is { IsVisible: true }) ModelButton.Focus();
    }

    private ActivityFlyoutViewModel? flyoutModel;
    private FrameworkElement? flyoutAnchor;
    private (string Key, ActivityFlyoutMode Mode)? flyoutKey, closedFlyoutKey;
    private DateTime flyoutClosedAt;

    /// <summary>The in-place task plan / activity flyout opened from a bubble's Step or tool count button.</summary>
    public ActivityFlyoutViewModel? ActivityFlyoutModel => ActivityFlyout.IsOpen ? flyoutModel : null;

    private void ToggleBubbleActivityFlyout(FriendActivityBubbleViewModel bubble, ActivityFlyoutMode mode, FrameworkElement anchor)
    {
        if (ObservedGroup is not { } group) return;
        var key = (bubble.BubbleKey, mode);
        if (ActivityFlyout.IsOpen && flyoutKey == key || closedFlyoutKey == key && (DateTime.UtcNow - flyoutClosedAt).TotalMilliseconds < 300)
        {
            CloseActivityFlyout(restoreFocus: true);
            closedFlyoutKey = null;
            return;
        }
        OpenBubbleActivityFlyout(group, bubble, mode, anchor);
    }

    private void OpenBubbleActivityFlyout(GroupViewModel group, FriendActivityBubbleViewModel bubble, ActivityFlyoutMode mode, FrameworkElement anchor)
    {
        ListFilterPopup.IsOpen = false;
        if (ActivityFlyout.IsOpen) ActivityFlyout.IsOpen = false;
        flyoutModel?.Dispose();
        flyoutModel = new ActivityFlyoutViewModel(group, bubble.Member, mode, bubble);
        ActivityFlyoutContent.DataContext = flyoutModel;
        flyoutAnchor = anchor;
        flyoutKey = (bubble.BubbleKey, mode);
        ActivityFlyout.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ActivityFlyout.CustomPopupPlacementCallback = null;
        ActivityFlyout.PlacementRectangle = Rect.Empty;
        ActivityFlyout.PlacementTarget = anchor;
        ActivityFlyout.HorizontalOffset = -14;
        ActivityFlyout.VerticalOffset = 2;
        ActivityFlyout.IsOpen = true;
        Motion.Pop(ActivityFlyoutContent.FlyoutRoot);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, ActivityFlyoutContent.FocusFirst);
    }

    private void OnActivityFlyoutClosed(object? sender, EventArgs eventArgs)
    {
        flyoutClosedAt = DateTime.UtcNow;
        closedFlyoutKey = flyoutKey;
        flyoutKey = null;
        ActivityFlyoutContent.DataContext = null;
        flyoutModel?.Dispose();
        flyoutModel = null;
    }

    /// <summary>Closes any open round plan/activity flyout and optionally restores focus to its anchor button.</summary>
    public void CloseActivityFlyout(bool restoreFocus)
    {
        if (!ActivityFlyout.IsOpen) return;
        var anchor = flyoutAnchor;
        flyoutKey = null;
        ActivityFlyout.IsOpen = false;
        closedFlyoutKey = null;
        if (restoreFocus && anchor is { IsVisible: true }) anchor.Focus();
    }

    private void OnOldRoundTaskClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ViewModels.Background.BackgroundTaskItemViewModel task } anchor) return;
        args.Handled = true;
        if (task.IsSubagent) OpenSubagentEntry(task);
        else if (task.IsCommand) OpenCommandTaskEntry(task);
        else OpenBackgroundTasksPanelEntry(task);
    }

    private void OpenSubagentEntry(ViewModels.Background.BackgroundTaskItemViewModel task)
    {
        if (ObservedGroup is not { } group) return;
        CloseActivityFlyout(restoreFocus: false);
        SubagentActivityWindow.Open(
            group.Background,
            task,
            Window.GetWindow(this),
            (messageId, token) => JumpToMessageAsync(group, messageId, token));
    }

    private void OpenCommandTaskEntry(ViewModels.Background.BackgroundTaskItemViewModel task)
    {
        if (ObservedGroup is not { } group) return;
        CloseActivityFlyout(restoreFocus: false);
        CommandActivityWindow.Open(group.Background, task, Window.GetWindow(this));
    }

    private void OpenBackgroundTasksPanelEntry(ViewModels.Background.BackgroundTaskItemViewModel? focusTask, Guid? agentId = null)
    {
        if (ObservedGroup is null || DataContext is not IChatHost host || MemberPanel is not { } panel) return;
        CloseActivityFlyout(restoreFocus: false);
        host.ShowMembersTile();
        panel.ShowBackgroundTasks(focusFirst: focusTask is null, agentId: agentId);
        if (focusTask is not null) panel.FocusTask(focusTask);
    }

    /// <summary>Compat no-op: the bottom +N button is retired in Phase 1.</summary>
    internal bool TryGetExposedActivityOverflowBounds(Visual relativeTo, out Rect bounds)
    {
        bounds = Rect.Empty;
        return false;
    }

    /// <summary>Keeps activity and live plan/work snapshots active while this chat view displays the conversation.</summary>
    private void UpdateActivityShown()
    {
        var visible = IsLoaded && IsVisible;
        ObservedGroup?.Activity.SetShown(this, visible);
        ObservedGroup?.Work.SetWatched(this, visible);
        ActivityLayout?.SetPillsShown(ShowsFriendActivity);
        UpdateActivityCapacity();
    }

    private void UpdateActivityCapacity()
    {
        if (MessageHistory.ActualWidth <= 0) return;
        ActivityLayout?.SetAvailableWidth(ActivityWidth);
    }

    private void OnChatItemLoaded(object sender, RoutedEventArgs eventArgs) => PlayEntrance((FrameworkElement)sender);

    private void OnChatItemUnloaded(object sender, RoutedEventArgs eventArgs) => Motion.ResetEntrance((FrameworkElement)sender);

    private void OnChatItemDataContextChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
    {
        var element = (FrameworkElement)sender;
        Motion.ResetEntrance(element);
        if (element.IsLoaded)
        {
            PlayEntrance(element);
        }
    }

    private static void PlayEntrance(FrameworkElement element)
    {
        // Recycled containers re-bind instead of reloading; either way each item animates once.
        if (element.DataContext is not ChatItemViewModel item) return;
        if (item.ConsumeReturnedFromActivity())
        {
            Motion.EnterHandBack(element);
            return;
        }
        if (item.IsNew)
        {
            item.IsNew = false;
            Motion.Enter(element, offsetY: 14);
        }
    }
}
