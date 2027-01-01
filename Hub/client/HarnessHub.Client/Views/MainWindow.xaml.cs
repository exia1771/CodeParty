using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Settings;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views;

public partial class MainWindow : Window
{
    private UIElement? watchedFocus;

    private double expandedRailWidth = 340; // 2026-11-10 一期：分支树需要放下时间、Token 与行内按钮
    private double overviewWidth = 340;
    private bool applyingLayout;
    private HwndSource? frameSource;
    private bool frameUpdatePending;
    private ShellLayoutPlan layout;

    private readonly MainWindowViewModel viewModel;
    private readonly AppearanceManager appearance;
    private readonly Stack<IInputElement?> focusBeforeOverlays = new();
    private IInputElement? focusBeforeMemberDetail;
    private AllSettingsWindow? allSettingsWindow;
    private Shell.UsageDashboardWindow? usageDashboardWindow;
    private bool isClosed;
    private bool askingToClose;
    private bool closingRelatedWindows;
    private readonly Dictionary<GroupViewModel, ChatWindow> chatWindows = [];
    private readonly Dictionary<GroupViewModel, Shell.GroupDetailWindow> groupDetailWindows = [];
    private readonly Dictionary<string, Shell.DialogHostWindow> dialogWindows = [];
    private readonly Dictionary<string, string> dialogTitleKeys = new(StringComparer.Ordinal)
    {
        ["member-detail"] = "Shell.0119",
        ["invite"] = "Shell.0121",
        ["group-settings"] = "Shell.0122",
        ["access"] = "Shell.0123",
        ["delete-confirm"] = "Settings.0104",
        ["edit-friend"] = "Shell.0124",
        ["overview"] = "Shell.0126"
    };
    private readonly HashSet<string> pendingDialogs = [];
    private readonly Dictionary<string, Window> preferredDialogOwners = new(StringComparer.Ordinal);

    public MainWindow(MainWindowViewModel viewModel)
    {
        ApplyFonts(viewModel.Settings);
        InitializeComponent();
        AppLocalization.Current.SyncWindowLanguage(this);
        // 2026-11-24: focus inside hidden floating tiles goes back to the chat composer.
        OverviewPane.FocusStranded += (_, _) => ChatView.FocusComposer();
        OverviewPane.TileLayoutStore = viewModel.TileLayoutStore;
        OverviewPane.AttachMemberPanel(ChatView);
        OverviewPane.HostWindow = this;
        OverviewPane.EnsureHostVisible = () =>
        {
            viewModel.ShowMembersTile();
        };
        OverviewPane.NavigateToMessage = (group, messageId, token) => ChatView.JumpToMessageAsync(group, messageId, token);
        this.viewModel = viewModel;
        viewModel.InviteRequested += OnInviteRequested;
        viewModel.PromptDirectWorkspaceDirectoryAsync = (connector, initialPath) =>
            Task.FromResult(Members.ConversationReceiverWindow.PickConnectorDirectory(
                this, viewModel.Gateway, connector, viewModel.SelectedGroup?.Name ?? connector.Label, initialPath));
        DataContext = viewModel;
        appearance = new AppearanceManager(this);
        Motion.SetUserReduced(viewModel.Settings.IsReducedMotion);
        appearance.Applying += (_, _) => ChatView.HoldReadingPosition();
        appearance.Applied += (_, _) => OnAppearanceApplied();
        AppLocalization.Current.LanguageChanged += OnLanguageChanged;

        SourceInitialized += (_, _) =>
        {
            frameSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            frameSource?.AddHook(OnWindowFrameMessage);
            FitWindowFrame();
            Behaviors.WindowCorners.Apply(this);
            appearance.Attach();
            ApplyAppearance();
        };
        Closed += (_, _) =>
        {
            isClosed = true;
            Motion.ReducedMotionChanged -= OnReducedMotionChanged;
            AppLocalization.Current.LanguageChanged -= OnLanguageChanged;
            viewModel.InviteRequested -= OnInviteRequested;
            OverviewPane.TileLayoutStore = null;
            StopRailTransition();
            if (frameSource is { IsDisposed: false } source) source.RemoveHook(OnWindowFrameMessage);
            viewModel.ActivateRequested -= BringToFront;
            appearance.Detach();
        };
        MinWidth = ShellLayout.WindowMinWidth;
        MinHeight = ShellLayout.WindowMinHeight;
        Root.SizeChanged += (_, _) => OnWidthChanged();
        Loaded += (_, _) => ApplyLayout();
        RailScrim.MouseLeftButtonDown += (_, _) => viewModel.IsRailExpanded = false;
        // Remember what the user dragged a splitter to (mouse or arrow keys), not what a narrow window forced.
        RailSplitter.DragCompleted += (_, _) => RememberRailWidth();
        ChatView.Header.SizeChanged += (_, _) => UpdateChatInset();
        ChatView.Header.IsVisibleChanged += (_, _) => UpdateChatInset();
        RailSplitter.KeyUp += (_, _) => RememberRailWidth();
        OverviewSplitter.DragCompleted += (_, _) => RememberOverviewWidth();
        OverviewSplitter.KeyUp += (_, _) => RememberOverviewWidth();
        StateChanged += (_, _) =>
        {
            // Fit synchronously, before the first frame in the new state is laid out: deferring it let a restored
            // or maximized window render once with the wrong margin and then jump (2026-11-07 user report).
            FitWindowFrame();
            ScheduleWindowFrame();
            UpdateAmbient();
            UpdateBackground();
        };
        // Hidden to the tray counts as background too.
        IsVisibleChanged += (_, _) => UpdateBackground();
        Activated += (_, _) => UpdateAmbient();
        Deactivated += (_, _) => UpdateAmbient();
        Motion.ReducedMotionChanged += OnReducedMotionChanged;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewGotKeyboardFocus += OnPreviewLauncherFocus;
        GotKeyboardFocus += OnGotKeyboardFocus;
        viewModel.PropertyChanged += OnViewModelChanged;
        viewModel.PopOutRequested += ShowChatWindow;
        viewModel.GroupDetailRequested += ShowGroupDetail;
        viewModel.ConversationRemoved += group =>
        {
            if (chatWindows.TryGetValue(group, out var window))
            {
                window.Close();
            }

            if (groupDetailWindows.TryGetValue(group, out var detail))
            {
                detail.Close();
            }
        };
        viewModel.ActivateRequested += BringToFront;
        viewModel.SearchRequested += OpenSearchPalette;
        viewModel.SearchNavigationRequested += NavigateSearchResultAsync;
        viewModel.Settings.PropertyChanged += OnSettingsChanged;
        ChatView.PreviewMouseDown += (_, _) => viewModel.NoteMainChatOpened();
        ChatView.PreviewKeyDown += (_, _) => viewModel.NoteMainChatOpened();
        Loaded += async (_, _) =>
        {
            ChatView.FocusComposer();
            await viewModel.InitializeAsync();
            PrepareFriendsPopup();
        };
        Closing += (_, _) =>
        {
            viewModel.SaveChatWindows();
            viewModel.TileLayoutStore.Flush();
        };
        Closed += (_, _) =>
        {
            allSettingsWindow?.Close();
            usageDashboardWindow?.Close();
            viewModel.Shutdown();
        };
        Closed += (_, _) =>
        {
            pendingDialogs.Clear();
            preferredDialogOwners.Clear();
            foreach (var window in dialogWindows.Values.ToList())
            {
                window.ForceClose();
            }

            dialogWindows.Clear();
            foreach (var window in chatWindows.Values.ToList())
            {
                window.Close();
            }
        };
    }

    private void ApplyAppearance() =>
        appearance.Apply(viewModel.Settings.Theme, viewModel.Settings.IsMaterialEnabled, viewModel.Settings.IsSeeThroughGlass);

    private void OnLanguageChanged(object? sender, EventArgs eventArgs)
    {
        if (isClosed) return;
        viewModel.Settings.MaterialStatus = DescribeMaterial();
        viewModel.Settings.SeeThroughStatus = DescribeSeeThrough();
        foreach (var (key, window) in dialogWindows)
        {
            if (dialogTitleKeys.TryGetValue(key, out var titleKey))
            {
                window.Title = Loc.T(titleKey);
            }
        }
    }

    /// <summary>Window-level follow-ups; also runs when Windows itself changes theme or contrast.</summary>
    private void OnAppearanceApplied()
    {
        var settings = viewModel.Settings;
        GlassCard.MaterialEffectsEnabled = appearance.MaterialActive;
        Backdrop.Visibility = appearance.MaterialActive ? Visibility.Visible : Visibility.Collapsed;
        // See-through: the window tint turns translucent over the acrylic, and the glow blobs get a little
        // stronger so the glass picks up the group's colors like light through tinted crystal.
        Root.SetResourceReference(Panel.BackgroundProperty, appearance.SeeThroughActive ? "Brush.Backdrop" : "Brush.BackdropSolid");
        // With the frame extended DWM draws (and hit-tests) the system minimize / maximize / close on the glass;
        // ours would sit on top of them, so they step aside until see-through is turned off again.
        CaptionButtons.Visibility = appearance.SeeThroughActive ? Visibility.Collapsed : Visibility.Visible;
        ApplyCaptionInset(chatReachesCorner);
        Backdrop.Intensity = appearance.SeeThroughActive
            ? appearance.IsDark ? (byte)0x26 : (byte)0x34
            : appearance.IsDark ? (byte)0x12 : (byte)0x18;
        Backdrop.Refresh();
        settings.MaterialStatus = DescribeMaterial();
        settings.SeeThroughStatus = DescribeSeeThrough();
        UpdateAmbient();
        if (allSettingsWindow is not null)
        {
            appearance.ApplyTitleBar(allSettingsWindow);

            // Its role edit windows follow too.
            foreach (Window owned in allSettingsWindow.OwnedWindows)
            {
                appearance.ApplyTitleBar(owned);
            }
        }
        if (usageDashboardWindow is not null)
        {
            appearance.ApplyTitleBar(usageDashboardWindow);
        }

        foreach (var window in dialogWindows.Values)
        {
            ApplyOwnedTitleBars(window);
        }

        foreach (var window in chatWindows.Values)
        {
            appearance.ApplyTitleBar(window);
            window.ApplyMaterial(appearance.MaterialActive, appearance.IsDark, appearance.SeeThroughActive);
            foreach (Window owned in window.OwnedWindows)
            {
                ApplyOwnedTitleBars(owned);
            }
        }
    }

    private void ApplyOwnedTitleBars(Window window)
    {
        appearance.ApplyTitleBar(window);
        foreach (Window owned in window.OwnedWindows)
        {
            ApplyOwnedTitleBars(owned);
        }
    }

    /// <summary>One detail window per group (rail context menu "查看详情"); asking again brings it to the front.</summary>
    private void ShowGroupDetail(GroupViewModel group)
    {
        if (groupDetailWindows.TryGetValue(group, out var open))
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }

        var window = new Shell.GroupDetailWindow(group, viewModel, this);
        window.Closed += (_, _) => groupDetailWindows.Remove(group);
        groupDetailWindows[group] = window;
        window.Show();
    }

    private void ShowChatWindow(GroupViewModel group)
    {
        viewModel.NotePopOutOpened(group);
        if (chatWindows.TryGetValue(group, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var context = viewModel.AttachPopOut(group);
        if (group.QuestionSource is { } source && chatWindows.Values.FirstOrDefault(candidate =>
            candidate.ViewModel.SelectedGroup.ProjectId == group.ProjectId &&
            candidate.ViewModel.SelectedGroup.QuestionSource == source && candidate.CanReplaceQuestion) is { } browser)
        {
            var previous = browser.ViewModel;
            chatWindows.Remove(previous.SelectedGroup);
            chatWindows[group] = browser;
            AttachDialogOwners(browser, context);
            browser.ReplaceQuestion(context);
            viewModel.DetachPopOut(previous);
            if (browser.WindowState == WindowState.Minimized) browser.WindowState = WindowState.Normal;
            browser.Activate();
            return;
        }
        var step = 32 * (chatWindows.Count % 6);
        var window = new ChatWindow(context, appearance.ApplyTitleBar)
        {
            Left = (WindowState == WindowState.Maximized ? 0 : Left) + 120 + step,
            Top = (WindowState == WindowState.Maximized ? 0 : Top) + 60 + step
        };
        window.SourceInitialized += (_, _) =>
        {
            appearance.ApplyTitleBar(window);
            window.ApplyMaterial(appearance.MaterialActive, appearance.IsDark, appearance.SeeThroughActive);
        };
        window.Activated += (_, _) =>
        {
            if (!closingRelatedWindows && !isClosed) viewModel.NotePopOutOpened(window.ViewModel.SelectedGroup);
        };
        // The rail can open quick settings while the chat retains keyboard focus.
        window.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || !viewModel.IsSettingsOpen) return;
            viewModel.IsSettingsOpen = false;
            args.Handled = true;
        };
        window.PreviewMouseDown += (_, _) =>
        {
            if (viewModel.IsSettingsOpen) viewModel.IsSettingsOpen = false;
        };
        AttachDialogOwners(window, context);
        window.Closed += (_, _) =>
        {
            if (preferredDialogOwners.TryGetValue("group-settings", out var preferred) && ReferenceEquals(preferred, window))
            {
                preferredDialogOwners.Remove("group-settings");
            }
            if (preferredDialogOwners.TryGetValue("edit-friend", out var preferredEditor) && ReferenceEquals(preferredEditor, window))
            {
                preferredDialogOwners.Remove("edit-friend");
            }
            chatWindows.Remove(window.ViewModel.SelectedGroup);
            viewModel.DetachPopOut(window.ViewModel);
            if (!closingRelatedWindows && !isClosed) viewModel.SaveChatWindows();
        };
        chatWindows[group] = window;
        ChatWindowOpened?.Invoke(window);
        window.Show();
    }

    private void AttachDialogOwners(ChatWindow window, ChatWindowViewModel context)
    {
        void OnGroupSettingsRequested() => preferredDialogOwners["group-settings"] = window;
        void OnFriendEditorRequested()
        {
            // An open editor keeps its window and draft; a second request only brings it forward.
            if (!viewModel.IsEditFriendOpen) preferredDialogOwners["edit-friend"] = window;
        }
        context.GroupSettingsRequested += OnGroupSettingsRequested;
        context.FriendEditorRequested += OnFriendEditorRequested;
    }

    internal bool IsClosed => isClosed;

    internal IReadOnlyCollection<ChatWindow> OpenChatWindows => chatWindows.Values;

    internal Shell.DialogHostWindow? FindOpenDialogWindow(string key) =>
        dialogWindows.TryGetValue(key, out var window) ? window : null;

    internal event Action<ChatWindow>? ChatWindowOpened;

    internal ChatWindow? FindOpenChatWindow(GroupViewModel group) =>
        chatWindows.TryGetValue(group, out var window) ? window : null;

    internal ChatWindow? FindOpenBranchWindow(Guid projectId, Guid branchId) =>
        chatWindows.Values.FirstOrDefault(window =>
            !window.IsClosed
            && window.ViewModel.SelectedGroup is { IsBranchView: true, ProjectId: { } p, PinnedBranchId: { } b }
            && p == projectId
            && b == branchId);

    public Task RestoreLastChatWindowAsync() => viewModel.ReopenPopOutsAsync();

    private void BringToFront()
    {
        if (isClosed) return;
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    /// <summary>One "全部设置" window at a time; asking again brings it back to the front.</summary>
    private void ShowAllSettings() =>
        ShowSingletonWindow(
            ref allSettingsWindow,
            () => new AllSettingsWindow(viewModel, appearance.ApplyTitleBar),
            () => viewModel.IsAllSettingsOpen = false,
            ResolveSingletonCaller(allSettingsWindow, explicitCaller: true));

    /// <summary>One global usage dashboard window at a time; asking again brings it back to the front.</summary>
    private void ShowUsageDashboard() =>
        ShowSingletonWindow(
            ref usageDashboardWindow,
            () => new Shell.UsageDashboardWindow(viewModel.UsageDashboard, appearance.ApplyTitleBar),
            () => viewModel.IsUsageDashboardOpen = false,
            ResolveSingletonCaller(usageDashboardWindow, explicitCaller: false));

    /// <summary>
    /// The window the user asked from: an explicit caller, else the window they are working in (so two
    /// conversation windows stay apart). Asking from inside the open window itself keeps the caller it has.
    /// </summary>
    private Window ResolveSingletonCaller(Window? open, bool explicitCaller)
    {
        if (explicitCaller && AllSettingsWindow.ConsumePendingReturnFocusWindow() is { } pending) return pending;
        var active = Application.Current?.Windows
            .OfType<Window>()
            .FirstOrDefault(window => window.IsLoaded && window.IsVisible && window.IsActive);
        if (active is null) return this;
        return ReferenceEquals(active, open) ? OwnedWindowFocus.GetReturnTarget(active) ?? this : active;
    }

    private void ShowSingletonWindow<TWindow>(ref TWindow? slot, Func<TWindow> create, Action onClosed, Window caller)
        where TWindow : Window
    {
        // Native ownership couples z-order and minimization. Only remember where to return on close.
        if (!IsUsableDialogOwner(caller)) caller = this;
        if (slot is not null)
        {
            OwnedWindowFocus.SetReturnTarget(slot, caller);
            OwnedWindowFocus.ActivateAndFocus(slot, caller);
            return;
        }

        var window = create();
        OwnedWindowFocus.SetReturnTarget(window, caller);
        WindowMonitor.PlaceIndependentWindow(window, caller);
        window.SourceInitialized += (_, _) => appearance.ApplyTitleBar(window);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(allSettingsWindow, window)) allSettingsWindow = null;
            if (ReferenceEquals(usageDashboardWindow, window)) usageDashboardWindow = null;
            onClosed();
        };
        slot = window;
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, caller);
    }

    private string DescribeMaterial()
    {
        if (SystemParameters.HighContrast)
        {
            return Loc.T("Shell.0110");
        }

        if (!appearance.MaterialRequested)
        {
            return Loc.T("Shell.0111");
        }

        if (!appearance.MaterialActive)
        {
            return Loc.T("Shell.0112");
        }

        return AppearanceManager.IsMicaSupported ? Loc.T("Shell.0113") : Loc.T("Shell.0114");
    }

    private string DescribeSeeThrough()
    {
        if (!appearance.SeeThroughRequested)
        {
            return Loc.T("Decision.0012");
        }

        if (appearance.SeeThroughActive)
        {
            return Loc.T("Branch.0155");
        }

        if (SystemParameters.HighContrast)
        {
            return Loc.T("Shell.0115");
        }

        if (!appearance.MaterialRequested)
        {
            return Loc.T("Shell.0116");
        }

        return appearance.MaterialActive
            ? Loc.T("Shell.0117")
            : Loc.T("Shell.0118");
    }

    private static void ApplyFonts(SettingsViewModel settings) =>
        FontAppearance.Apply(settings);

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        switch (eventArgs.PropertyName)
        {
            case nameof(SettingsViewModel.TextFonts):
            case nameof(SettingsViewModel.UseChatFontForComposer):
                ApplyFonts(viewModel.Settings);
                break;
            case nameof(SettingsViewModel.Theme):
            case nameof(SettingsViewModel.IsMaterialEnabled):
            case nameof(SettingsViewModel.IsSeeThroughGlass):
                ApplyAppearance();
                break;
            case nameof(SettingsViewModel.IsReducedMotion):
                Motion.SetUserReduced(viewModel.Settings.IsReducedMotion);
                ApplyLayout();
                UpdateAmbient();
                break;
            case nameof(SettingsViewModel.IsAmbientMotion):
                UpdateAmbient();
                break;
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        switch (eventArgs.PropertyName)
        {
            case nameof(MainWindowViewModel.IsMemberDetailOpen):
                if (viewModel.IsMemberDetailOpen && !dialogWindows.ContainsKey("member-detail"))
                {
                    focusBeforeMemberDetail = Keyboard.FocusedElement is UIElement focused && IsAncestorOf(focused) ? focused : null;
                }
                SyncDialogWindow("member-detail", () => viewModel.IsMemberDetailOpen, Loc.T("Shell.0119"),
                    () =>
                    {
                        var view = new Members.MemberDetailView();
                        return (view, (Action)view.FocusFirst);
                    },
                    432, 640, 360, 380,
                    modal: false,
                    canClose: null,
                    onUserClose: () => viewModel.DetailMember = null);
                break;
            case nameof(MainWindowViewModel.IsSettingsOpen):
                TrackOverlayFocus(viewModel.IsSettingsOpen, () => Settings.FocusClose());
                break;
            case nameof(MainWindowViewModel.IsAllSettingsOpen):
                if (viewModel.IsAllSettingsOpen)
                {
                    ShowAllSettings();
                }

                break;
            case nameof(MainWindowViewModel.IsUsageDashboardOpen):
                if (viewModel.IsUsageDashboardOpen)
                {
                    ShowUsageDashboard();
                }

                break;
            case nameof(MainWindowViewModel.IsRightPanelPreferred):
                ApplyLayout();
                break;
            case nameof(MainWindowViewModel.IsFriendsSection):
            case nameof(MainWindowViewModel.IsDirectChat):
                ApplyLayout();
                break;
            case nameof(MainWindowViewModel.IsRailExpanded):
                animateRailNext = !applyingLayout;
                ApplyLayout();
                break;
            case nameof(MainWindowViewModel.SelectedGroup):
                // Picking a conversation from the floating list puts the reader into it.
                if (layout.RailOverlay) viewModel.IsRailExpanded = false;
                break;
            case nameof(MainWindowViewModel.IsCreateGroupOpen):
                SyncCreateGroup();
                break;
            case nameof(MainWindowViewModel.IsInviteOpen):
                SyncDialogWindow("invite", () => viewModel.IsInviteOpen, Loc.T("Shell.0121"),
                    () =>
                    {
                        var view = new Shell.InviteDialog();
                        return (view, (Action)view.FocusFirst);
                    },
                    560, 560, 440, 380,
                    modal: false,
                    canClose: () => viewModel.CloseInviteCommand.CanExecute(null),
                    onUserClose: () => Execute(viewModel.CloseInviteCommand));
                break;
            case nameof(MainWindowViewModel.IsGroupSettingsOpen):
                SyncDialogWindow("group-settings", () => viewModel.IsGroupSettingsOpen, Loc.T("Shell.0122"),
                    () =>
                    {
                        var view = new Shell.GroupSettingsDialog { ApplyTitleBar = appearance.ApplyTitleBar };
                        return (view, (Action)view.FocusFirst);
                    },
                    540, 720, 400, 420,
                    modal: false,
                    canClose: () => viewModel.CloseGroupSettingsCommand.CanExecute(null),
                    onUserClose: () => Execute(viewModel.CloseGroupSettingsCommand));
                break;
            case nameof(MainWindowViewModel.IsAccessOpen):
                SyncDialogWindow("access", () => viewModel.IsAccessOpen, Loc.T("Shell.0123"),
                    () =>
                    {
                        var view = new Shell.AccessDialog();
                        return (view, (Action)view.FocusFirst);
                    },
                    560, 620, 440, 420,
                    modal: false,
                    canClose: () => viewModel.CloseAccessCommand.CanExecute(null),
                    onUserClose: () => Execute(viewModel.CloseAccessCommand));
                break;
            case nameof(MainWindowViewModel.IsDeleteConfirmOpen):
                FriendSurface?.Sync();
                SyncDialogWindow("delete-confirm", () => viewModel.IsDeleteConfirmOpen, Loc.T("Settings.0104"),
                    () =>
                    {
                        var view = new Shell.DeleteConfirmDialog();
                        return (view, (Action)view.FocusFirst);
                    },
                    440, 260, 360, 210,
                    modal: true,
                    canClose: () => viewModel.CloseDeleteConfirmCommand.CanExecute(null),
                    onUserClose: () => Execute(viewModel.CloseDeleteConfirmCommand));
                break;
            case nameof(MainWindowViewModel.IsEditFriendOpen):
                // An editor requested from a detached chat stays with that window.
                if (!HasDetachedFriendEditor)
                {
                    SyncFriendSurface();
                    break;
                }
                SyncDialogWindow("edit-friend", () => viewModel.IsEditFriendOpen, Loc.T("Shell.0124"),
                    () =>
                    {
                        var view = new Shell.EditFriendDialog();
                        return (view, (Action)view.FocusFirst);
                    },
                    520, 680, 420, 440,
                    modal: false,
                    canClose: () => viewModel.CloseEditFriendCommand.CanExecute(null),
                    onUserClose: () => Execute(viewModel.CloseEditFriendCommand),
                    allowReparent: false);
                FriendSurface?.Sync();
                break;
            case nameof(MainWindowViewModel.IsFriendsOpen):
                if (!viewModel.IsFriendsOpen && FriendSurface?.HasDirectory == true && viewModel.IsEditFriendOpen && !HasDetachedFriendEditor)
                    viewModel.CloseEditFriendWithHost();
                SyncFriendSurface();
                break;
            case nameof(MainWindowViewModel.FriendsDialogFriends):
                FriendSurface?.Sync();
                break;
            case nameof(MainWindowViewModel.IsOverviewOpen):
                SyncDialogWindow("overview", () => viewModel.IsOverviewOpen, Loc.T("Shell.0126"),
                    () =>
                    {
                        var view = new Overview.OverviewPanel { IsFloating = true };
                        return (view, (Action)view.FocusFirst);
                    },
                    440, 680, 340, 380,
                    modal: false,
                    canClose: null,
                    onUserClose: () => viewModel.IsOverviewOpen = false);
                break;
        }
    }

    /// <summary>
    /// Watches the focused element: when it collapses (an action section hides after it ran, a button
    /// is replaced by its result) WPF leaves focus on an invisible element, so move it back into the
    /// topmost open overlay instead of leaving the keyboard stranded behind the scrim.
    /// </summary>
    private void OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs eventArgs)
    {
        if (watchedFocus is not null)
        {
            watchedFocus.IsVisibleChanged -= OnFocusedVisibilityChanged;
        }

        watchedFocus = eventArgs.NewFocus as UIElement;
        if (watchedFocus is not null)
        {
            watchedFocus.IsVisibleChanged += OnFocusedVisibilityChanged;
        }
    }

    private void OnFocusedVisibilityChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.NewValue is not false || TopOverlayFocus() is not { } focusOverlay)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsActive && Keyboard.FocusedElement is not UIElement { IsVisible: true })
            {
                focusOverlay();
            }
        });
    }

    private void OnInviteRequested(IChatHost? host)
    {
        preferredDialogOwners["invite"] = host switch
        {
            ChatWindowViewModel chat when chatWindows.TryGetValue(chat.SelectedGroup, out var popOut) => popOut,
            null when dialogWindows.TryGetValue("group-settings", out var editor) => editor,
            _ => this
        };
    }

    private void SyncDialogWindow(
        string key,
        Func<bool> getIsOpen,
        string title,
        Func<(UIElement View, Action Focus)> create,
        double width,
        double height,
        double minWidth,
        double minHeight,
        bool modal,
        Func<bool>? canClose,
        Action onUserClose,
        bool allowReparent = true)
    {
        if (!getIsOpen())
        {
            pendingDialogs.Remove(key);
            preferredDialogOwners.Remove(key);
            if (dialogWindows.Remove(key, out var closing))
            {
                closing.ForceClose();
            }

            return;
        }

        if (dialogWindows.TryGetValue(key, out var existing))
        {
            if (preferredDialogOwners.Remove(key, out var preferred)
                && !modal
                && allowReparent
                && IsUsableDialogOwner(preferred)
                && !ReferenceEquals(existing.Owner, preferred))
            {
                existing.Owner = preferred;
            }

            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        if (!pendingDialogs.Add(key)) return;
        // Present after the caller's property-change and any window hand-off have completed
        // (in particular, closing a group detail before opening its editor).
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            pendingDialogs.Remove(key);
            if (isClosed || !getIsOpen() || dialogWindows.ContainsKey(key))
            {
                preferredDialogOwners.Remove(key);
                return;
            }
            var owner = ResolveDialogOwner(key, modal);
            var (view, focus) = create();
            var window = CreateDialogHost(key, owner, title, view, width, height, minWidth, minHeight, canClose, onUserClose, focus);
            window.ShowInTaskbar = !modal;
            dialogWindows[key] = window;
            if (modal) window.ShowDialog();
            else window.Show();
        });
    }

    private Window? ResolveDialogOwner(string key, bool modal)
    {
        if (modal)
        {
            preferredDialogOwners.Remove(key);
            return ActiveModalOwner();
        }

        if (preferredDialogOwners.Remove(key, out var preferred) && IsUsableDialogOwner(preferred))
        {
            return preferred;
        }

        return IsUsableDialogOwner(this) ? this : null;
    }

    private static bool IsUsableDialogOwner(Window? candidate) =>
        candidate is { IsLoaded: true, IsVisible: true, WindowState: not WindowState.Minimized };

    private Window? ActiveModalOwner() =>
        (Window?)dialogWindows.Values.FirstOrDefault(window => IsUsableDialogOwner(window) && window.IsActive)
            ?? (Window?)chatWindows.Values.FirstOrDefault(window => !window.IsClosed && IsUsableDialogOwner(window) && window.IsActive)
            ?? (IsUsableDialogOwner(this) ? this : null);

    private Shell.DialogHostWindow CreateDialogHost(
        string key,
        Window? owner,
        string title,
        UIElement view,
        double width,
        double height,
        double minWidth,
        double minHeight,
        Func<bool>? canClose,
        Action onUserClose,
        Action focus)
    {
        var window = new Shell.DialogHostWindow(owner, title, view, viewModel, width, height, minWidth, minHeight, canClose, onUserClose, focus);
        window.SourceInitialized += (_, _) => appearance.ApplyTitleBar(window);
        window.Closed += (_, _) =>
        {
            if (dialogWindows.TryGetValue(key, out var current) && ReferenceEquals(current, window))
            {
                dialogWindows.Remove(key);
                // Closing an owner also closes its owned windows, bypassing their Closing event.
                if (key == "invite" && viewModel.IsInviteOpen) viewModel.IsInviteOpen = false;
                if (key == "member-detail" && viewModel.IsMemberDetailOpen) viewModel.DetailMember = null;
                if (key == "edit-friend" && viewModel.IsEditFriendOpen) viewModel.CloseEditFriendWithHost();
            }
            if (key == "member-detail")
            {
                var target = focusBeforeMemberDetail;
                focusBeforeMemberDetail = null;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (isClosed || !IsActive) return;
                    if (target is UIElement { IsVisible: true } element && IsAncestorOf(element)) element.Focus();
                    else if (viewModel.IsChatSection) ChatView.FocusComposer();
                });
            }

        };
        return window;
    }

    /// <summary>Where focus belongs in the topmost open overlay (same order as Esc closes them); null when none is open.</summary>
    private Action? TopOverlayFocus() =>
        CreateGroupSurface is { } create ? create.FocusFirst :
        FriendSurface is { } popup ? popup.FocusFirst : viewModel.IsSettingsOpen ? Settings.FocusClose : null;

    internal Shell.CreateGroupDialog? CreateGroupSurface => CreateGroupLayer.Content as Shell.CreateGroupDialog;
    private IInputElement? beforeCreateGroup;

    private void SyncCreateGroup()
    {
        if (isClosed) return;
        if (viewModel.IsCreateGroupOpen)
        {
            if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
            if (!IsActive) Activate();
            if (CreateGroupSurface is { } current)
            {
                current.FocusFirst();
                return;
            }
            if (viewModel.IsSettingsOpen) viewModel.IsSettingsOpen = false;
            beforeCreateGroup = Keyboard.FocusedElement;
            Rail.CloseHoverCard(restoreFocus: false);
            FriendsLayer.IsEnabled = false;
            CreateGroupLayer.Content = new Shell.CreateGroupDialog();
            CreateGroupLayer.Visibility = Visibility.Visible;
            UpdateOverlayBackground();
        }
        else if (CreateGroupSurface is not null)
        {
            CreateGroupLayer.Visibility = Visibility.Collapsed;
            CreateGroupLayer.Content = null;
            FriendsLayer.IsEnabled = true;
            UpdateOverlayBackground();
            var target = beforeCreateGroup;
            beforeCreateGroup = null;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (CreateGroupSurface is not null || !IsActive || isClosed) return;
                if (target is UIElement { IsVisible: true, IsEnabled: true } element && IsAncestorOf(element)
                    && (FriendSurface is null || FriendsLayer.IsAncestorOf(element)) && element.Focus()) return;
                if (TopOverlayFocus() is { } focus) focus();
                else if (viewModel.IsChatSection) ChatView.FocusComposer();
            });
        }
    }

    // Starting a conversation from the friends list stacks the two surfaces temporarily.
    private void UpdateOverlayBackground()
    {
        var covered = FriendSurface is not null || CreateGroupSurface is not null;
        MainSurface.IsHitTestVisible = !covered;
        if (!covered) MainSurface.Effect = null;
        else if (!SystemParameters.HighContrast && RenderCapability.Tier >= 0x20000)
            MainSurface.Effect ??= new System.Windows.Media.Effects.BlurEffect { Radius = 5 };
    }

    internal bool HasDetachedFriendEditor => preferredDialogOwners.ContainsKey("edit-friend")
        || pendingDialogs.Contains("edit-friend") || dialogWindows.ContainsKey("edit-friend");
    private IInputElement? beforeFriends;
    internal Shell.FriendsPopup? FriendSurface => FriendsLayer.Content as Shell.FriendsPopup;

    private Shell.FriendsPopup? preparedFriends;

    private void PrepareFriendsPopup()
    {
        // Build only the empty controls at idle. Never reuse a bound editor, its drafts or login state.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (isClosed || !IsVisible || FriendSurface is not null || preparedFriends is not null) return;
            preparedFriends = new Shell.FriendsPopup(this, viewModel);
        });
    }

    private void SyncFriendSurface()
    {
        if (isClosed) return;
        if (viewModel.IsFriendsOpen || (viewModel.IsEditFriendOpen && !HasDetachedFriendEditor))
        {
            if (FriendSurface is { } open)
            {
                open.Sync();
                return;
            }

            if (viewModel.IsSettingsOpen) viewModel.IsSettingsOpen = false;
            beforeFriends = Keyboard.FocusedElement;
            Rail.CloseHoverCard(restoreFocus: false);
            var popup = preparedFriends ?? new Shell.FriendsPopup(this, viewModel);
            preparedFriends = null;
            FriendsLayer.Content = popup;
            FriendsLayer.Visibility = Visibility.Visible;
            UpdateOverlayBackground();
        }
        else if (FriendSurface is not null)
        {
            FriendsLayer.Visibility = Visibility.Collapsed;
            FriendsLayer.Content = null;
            PrepareFriendsPopup();
            UpdateOverlayBackground();
            var target = beforeFriends;
            beforeFriends = null;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (CreateGroupSurface is not null || FriendSurface is not null || !IsActive || isClosed) return;
                if (target is UIElement { IsVisible: true, IsEnabled: true } element && IsAncestorOf(element)) element.Focus();
                else if (viewModel.IsChatSection) ChatView.FocusComposer();
            });
        }
    }

    /// <summary>Move focus into an opened overlay and give it back to the invoker on close.</summary>
    private void TrackOverlayFocus(bool opened, Action focusOverlay)
    {
        // Overlays can stack (drawer → member detail), so each close returns to its own invoker.
        if (opened)
        {
            focusBeforeOverlays.Push(IsActive ? Keyboard.FocusedElement : null);
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (IsActive && viewModel.IsSettingsOpen) focusOverlay();
            });
            return;
        }

        var target = focusBeforeOverlays.Count > 0 ? focusBeforeOverlays.Pop() : null;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsActive) return;
            if (target is UIElement { IsVisible: true } element)
            {
                element.Focus();
            }
            else
            {
                ChatView.FocusComposer();
            }
        });
    }

    // Only these shared actions live exclusively on the main rail. Let an active pop-out
    // keep focus through both native mouse activation and ButtonBase.Focus on mouse down.
    private bool IsPopOutLauncher(DependencyObject? hit)
    {
        // Hit testing the rest of the main window can return a text Run, not a visual.
        if (IsActive || hit is not Visual || !chatWindows.Values.Any(chat => chat.IsActive)) return false;
        return IsHit(Rail.SettingsAction) || IsHit(Rail.UsageDashboardAction)
            || IsHit(Settings.CloseButton) || IsHit(Settings.AllSettingsAction) || IsHit(Settings.UpdateSettingsAction);

        bool IsHit(UIElement button) => hit == button || button.IsAncestorOf(hit);
    }

    private void OnPreviewLauncherFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (Mouse.LeftButton == MouseButtonState.Pressed && IsPopOutLauncher(args.NewFocus as DependencyObject))
            args.Handled = true;
    }

    private IntPtr OnWindowFrameMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int windowPosChanged = 0x0047, settingChange = 0x001a, displayChange = 0x007e, dpiChanged = 0x02e0;
        const int sysCommand = 0x0112, scClose = 0xF060;
        const int mouseActivate = 0x0021, leftButtonDown = 0x0201, noActivate = 3;
        if (message == mouseActivate && (lParam.ToInt64() >> 16) == leftButtonDown
            && IsPopOutLauncher(InputHitTest(Mouse.GetPosition(this)) as DependencyObject))
        {
            handled = true;
            return new IntPtr(noActivate);
        }

        // Alt+F4 and the taskbar's 关闭窗口 arrive as SC_CLOSE: ask first when other windows would close with this one.
        if (message == sysCommand && (wParam.ToInt64() & 0xFFF0) == scClose && !askingToClose && RelatedWindows().Count > 0)
        {
            handled = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, RequestClose);
            return IntPtr.Zero;
        }

        if (WindowState == WindowState.Maximized && message is (windowPosChanged or settingChange or displayChange or dpiChanged))
            ScheduleWindowFrame();
        return IntPtr.Zero;
    }

    private void ScheduleWindowFrame()
    {
        if (frameUpdatePending) return;
        frameUpdatePending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!isClosed) FitWindowFrame();
            frameUpdatePending = false;
        });
    }

    private void FitWindowFrame()
    {
        // A minimized window keeps the margin of the state it will restore to. Resetting it here re-flowed the
        // whole window during the taskbar minimize animation and again on restore, which read as content jitter.
        if (WindowState == WindowState.Minimized) return;
        MaximizedWindowFrame.UpdateLegacyGlassFrame(this);
        var margin = WindowState == WindowState.Maximized && frameSource is { } source
            ? MaximizedWindowFrame.Fit(source)
            : new Thickness(0);
        if (Root.Margin != margin) Root.Margin = margin;
    }

    private void RememberRailWidth()
    {
        if (layout.RailDocked && RailDetailColumn.ActualWidth >= ShellLayout.RailExpandedMinWidth) expandedRailWidth = RailDetailColumn.ActualWidth;
    }

    private void RememberOverviewWidth()
    {
        if (layout.RightDocked && OverviewColumn.ActualWidth >= ShellLayout.RightMinWidth) overviewWidth = OverviewColumn.ActualWidth;
    }

    /// <summary>
    /// Recompute the docked/overlay presentation without changing the user's expanded state.
    /// Only the detail list floats when the permanent track and side panels need the space.
    /// </summary>
    private void OnWidthChanged()
    {
        ApplyLayout();
    }

    /// <summary>
    /// Splits the width by <see cref="ShellLayout.Plan"/>: the chat column always keeps its minimum; the expanded
    /// list docks (or floats over the chat when the user opens it in a narrow window); the right panel docks,
    /// is hidden by the user, or opens as a dialog in narrow windows. Widths the user dragged are remembered.
    /// </summary>
    private void ApplyLayout()
    {
        if (isClosed || (!IsLoaded && Root.ActualWidth <= 0)) return;
        var width = Root.ActualWidth > 0 ? Root.ActualWidth : Width;

        layout = ShellLayout.Plan(width, viewModel.IsRailExpanded, expandedRailWidth, viewModel.IsRightPanelPreferred, overviewWidth,
            rightAvailable: false);
        applyingLayout = true;
        try
        {
            viewModel.IsCompact = layout.IsCompact;
        }
        finally
        {
            applyingLayout = false;
        }

        ApplyRailLayout(layout, width, animateRailNext);
        animateRailNext = false;

        // 2026-11-24: Floating overview tiles sit directly over the chat area without occupying a column,
        // so toggling their visibility never changes the chat width or rewraps messages.
        OverviewColumn.MinWidth = 0;
        OverviewColumn.MaxWidth = 0;
        OverviewColumn.Width = new GridLength(0);
        OverviewGap.Width = new GridLength(0);
        OverviewSplitter.Visibility = Visibility.Collapsed;
        OverviewFrame.Visibility = Visibility.Collapsed;
        // The header spans the whole row, so the chat header always reaches the caption buttons.
        ApplyCaptionInset(chatReachesCorner: true);
        UpdateChatInset();
    }

    /// <summary>
    /// The floating tiles overlay sits directly over the chat body below the header; chat width stays constant
    /// (<c>BodyInsetRight = 0</c>) regardless of whether the tiles are visible.
    /// </summary>
    private void UpdateChatInset() => OverviewPane.SyncChatOverlay(ChatView);

    /// <summary>The pane reaching the top-right corner keeps a slot free in its header for the caption buttons.</summary>
    private void ApplyCaptionInset(bool chatReachesCorner)
    {
        this.chatReachesCorner = chatReachesCorner;
        // See-through shows the system caption buttons, which are a little wider than ours (DWM reports their bounds).
        var width = appearance.SystemCaptionButtonsWidth() is { } system ? Math.Max(system, CaptionArea.ButtonsWidth) : CaptionArea.ButtonsWidth;
        CaptionArea.SetInset(ChatView, chatReachesCorner ? width : 0);
        CaptionArea.SetInset(OverviewPane, chatReachesCorner ? 0 : width);
    }

    private bool chatReachesCorner;

    private void OnMinimizeClick(object sender, RoutedEventArgs args) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs args) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs args) => RequestClose();

    /// <summary>
    /// The user asked to close the main window (close button, Alt+F4, taskbar). Pop-out conversations and the other
    /// windows belong to it, so say they close too and let the user back out (2026-11-08 user: “主会话关闭时会提示会把所有关联窗口一起关闭”).
    /// Exiting from the tray menu closes without asking.
    /// </summary>
    private void RequestClose()
    {
        if (isClosed || askingToClose) return;
        var related = RelatedWindows();
        if (related.Count == 0)
        {
            Close();
            return;
        }

        askingToClose = true;
        bool confirmed;
        try
        {
            var conversations = related.OfType<ChatWindow>().Count();
            var others = related.Count - conversations;
            var what = (conversations, others) switch
            {
                ( > 0, > 0) => Loc.F("Shell.0127", conversations, others),
                ( > 0, _) => Loc.F("Shell.0128", conversations),
                _ => Loc.F("Shell.0129", others)
            };
            confirmed = Shell.ConfirmWindow.AskAsync(this, new ConfirmRequest(
                Loc.T("Shell.0130"),
                Loc.F("Shell.0131", what),
                Loc.T("Shell.0132"),
                () => Task.FromResult<string?>(null),
                Loc.T("Shell.0133"))).Result;
        }
        finally
        {
            askingToClose = false;
        }

        if (!confirmed || isClosed) return;
        // These windows close with the main window, including when the host hides it to the tray.
        viewModel.CaptureClosingPopOuts();
        closingRelatedWindows = true;
        try
        {
            foreach (var window in RelatedWindows())
            {
                window.Close();
            }
        }
        finally { closingRelatedWindows = false; }

        Close();
    }

    /// <summary>Every other open window of the app (pop-outs, settings, details, previews), not counting confirmations.</summary>
    private List<Window> RelatedWindows() =>
        Application.Current is { } app
            ? app.Windows.OfType<Window>().Where(window => window != this && window.IsVisible && window is not Shell.ConfirmWindow).ToList()
            : chatWindows.Values.Cast<Window>().ToList();

    private void UpdateBackground() => viewModel.SetBackground(!IsVisible || WindowState == WindowState.Minimized);

    private void OnReducedMotionChanged()
    {
        if (isClosed) return;
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.BeginInvoke(UpdateAmbient);
            return;
        }

        UpdateAmbient();
    }

    /// <summary>The background only drifts when it can actually be seen (active main window with see-through glass) and motion is not reduced.</summary>
    private void UpdateAmbient() => Backdrop.SetAmbient(
        viewModel.Settings.IsAmbientMotion && IsActive && WindowState != WindowState.Minimized
        && appearance.SeeThroughActive && !Motion.IsReduced);

    private Task NavigateSearchResultAsync(GroupViewModel group, Guid? branchId, Guid messageId) =>
        NavigateToConversationMessageAsync(group, branchId, messageId);

    internal async Task NavigateToConversationMessageAsync(GroupViewModel group, Guid? branchId, Guid? messageId,
        CancellationToken cancellationToken = default)
    {
        if (isClosed || cancellationToken.IsCancellationRequested) return;
        BringToFront();
        ChatView.SearchPalette.Close(restoreFocus: false);
        viewModel.IsFriendsSection = false;
        viewModel.DetailMember = null;
        viewModel.IsSettingsOpen = false;
        viewModel.IsOverviewOpen = false;
        if (layout.RailOverlay) viewModel.IsRailExpanded = false;
        var chat = ChatView;
        try
        {
            var destination = await viewModel.SelectSearchTargetAsync(group, branchId, cancellationToken);
            if (destination.IsBranchView)
            {
                if (FindOpenChatWindow(destination) is not { } window) return;
                chat = window.Chat;
                chat.SearchPalette.Close(restoreFocus: false);
            }
            if (messageId is not { } idToLocate) return;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, cancellationToken);
            if (isClosed || !chat.IsLoaded || viewModel.SelectedGroup != group ||
                branchId is { } id && id != Guid.Empty && destination.Branches?.ViewedBranchId != id) return;
            await chat.JumpToMessageAsync(destination, idToLocate, cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!isClosed && !cancellationToken.IsCancellationRequested && viewModel.SelectedGroup == group)
                chat.ShowLocateFeedback(Loc.T("Chat.0783"));
        }
    }

    private void OpenSearchPalette()
    {
        if (viewModel.IsDeleteConfirmOpen || viewModel.IsEditFriendOpen || viewModel.IsAccessOpen || viewModel.IsCreateGroupOpen
            || viewModel.IsInviteOpen || viewModel.IsGroupSettingsOpen || viewModel.IsFriendsOpen)
        {
            return;
        }

        viewModel.DetailMember = null;
        viewModel.IsSettingsOpen = false;
        viewModel.IsOverviewOpen = false;
        if (layout.RailOverlay)
        {
            viewModel.IsRailExpanded = false;
        }

        if (viewModel.IsFriendsSection)
        {
            // The chat is collapsed behind the friend profile: show it, then open once it is laid out.
            viewModel.IsFriendsSection = false;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ChatView.OpenSearchPalette());
            return;
        }

        ChatView.OpenSearchPalette();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (PopupLayers.Children.Count != 0) return;
        if (eventArgs.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (CreateGroupSurface is { } createSearch)
            {
                createSearch.Search();
                eventArgs.Handled = true;
                return;
            }
            if (FriendSurface is { } searchPopup)
            {
                searchPopup.Search();
                eventArgs.Handled = true;
                return;
            }
            if (viewModel.OpenSearchCommand.CanExecute(null))
            {
                viewModel.OpenSearchCommand.Execute(null);
                eventArgs.Handled = true;
            }

            return;
        }

        if (eventArgs.Key != Key.Escape)
        {
            return;
        }

        // The open search palette handles its own Esc (back from a topic page, else close and restore focus).
        if (ChatView.SearchPalette.IsOpen && ChatView.SearchPalette.IsKeyboardFocusWithin)
        {
            return;
        }

        // An open drop-down or @ list closes itself first; only the next Esc closes the dialog around it.
        if (Keyboard.FocusedElement is TextBox composer && MentionPicker.GetIsOpen(composer))
        {
            return;
        }

        if (Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }
            || (Keyboard.FocusedElement is ComboBoxItem item && ItemsControl.ItemsControlFromItemContainer(item) is ComboBox { IsDropDownOpen: true }))
        {
            return;
        }

        // The inline editor owns Escape: closing the overlay here would save its draft on focus loss.
        var inlineEditor = eventArgs.OriginalSource as TextBox ?? Keyboard.FocusedElement as TextBox;
        if (inlineEditor is { DataContext: ViewModels.Branches.ConversationBranchItemViewModel { IsEditing: true } }
            && RailDetailsHost.IsAncestorOf(inlineEditor))
        {
            return;
        }

        // Close the top-most layer only.
        if (Rail.IsHoverCardOpen)
        {
            Rail.CloseHoverCard(restoreFocus: true);
        }
        else if (viewModel.IsDeleteConfirmOpen)
        {
            Execute(viewModel.CloseDeleteConfirmCommand);
        }
        else if (CreateGroupSurface is { } create)
        {
            create.Escape();
        }
        else if (FriendSurface is { } friends)
        {
            friends.Escape();
        }
        else if (viewModel.IsEditFriendOpen)
        {
            Execute(viewModel.CloseEditFriendCommand);
        }
        else if (viewModel.IsAccessOpen)
        {
            Execute(viewModel.CloseAccessCommand);
        }
        else if (viewModel.IsInviteOpen)
        {
            Execute(viewModel.CloseInviteCommand);
        }
        else if (viewModel.IsGroupSettingsOpen)
        {
            Execute(viewModel.CloseGroupSettingsCommand);
        }
        else if (viewModel.IsFriendsOpen)
        {
            Execute(viewModel.CloseFriendsCommand);
        }
        else if (viewModel.IsMemberDetailOpen)
        {
            viewModel.DetailMember = null;
        }
        else if (viewModel.IsSettingsOpen)
        {
            viewModel.IsSettingsOpen = false;
        }
        else if (viewModel.IsOverviewOpen)
        {
            viewModel.IsOverviewOpen = false;
        }
        else if (layout.RailOverlay)
        {
            viewModel.IsRailExpanded = false;
        }
        else if (ChatView.SearchPalette.IsOpen)
        {
            ChatView.SearchPalette.Close();
        }
        else if (viewModel.SelectedGroup is { IsAsking: true } asking)
        {
            if (ChatInput.GetIsComposing(ChatView.Composer)) return;
            Execute(asking.CancelReplyCommand);
        }
        else if (viewModel.SelectedGroup is { ReplyTarget: not null } answering)
        {
            // Esc drops a pending 回复; the inline thread itself stays unfolded until the reader folds it.
            Execute(answering.CancelReplyCommand);
        }
        else
        {
            return;
        }

        eventArgs.Handled = true;
    }

    private void OnQuickSettingsVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is not true) return;
        // Anchor the card's lower left above the icon, independent of hover/press scaling.
        var gear = Rail.SettingsAction;
        var center = gear.TranslatePoint(new Point(gear.ActualWidth / 2, gear.ActualHeight / 2), Root);
        var top = center.Y - gear.ActualHeight / 2 + gear.BorderThickness.Top;
        Settings.Margin = new Thickness(center.X, 16, 0, Root.ActualHeight - top + 4);
        Motion.Pop(Settings);
        Settings.RenderTransformOrigin = new Point(0, 1);
    }

    private void OnSettingsScrimClick(object sender, MouseButtonEventArgs eventArgs) => viewModel.IsSettingsOpen = false;

    private static void Execute(ICommand command)
    {
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }
}
