using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;

namespace HarnessHub.Client.Behaviors;

/// <summary>Abstraction over Win32 taskbar flashing so window attention lifecycle is deterministically testable.</summary>
public interface ITaskbarFlasher
{
    /// <summary>
    /// Requests the taskbar button for <paramref name="window"/> to flash <paramref name="count"/> times.
    /// Returns <see langword="true"/> when the request was dispatched to a valid window handle (regardless of
    /// Win32 <c>FlashWindowEx</c>'s return value, which reports prior active state rather than success).
    /// </summary>
    bool Flash(Window window, uint count);

    void Stop(Window window);
}

/// <summary>
/// Win32 <c>FlashWindowEx</c> taskbar flasher: flashes the taskbar button (<c>FLASHW_TRAY</c>) <c>count</c> times
/// (default 3) without stealing focus, then leaves the taskbar icon steadily highlighted until the window is
/// activated or <see cref="Stop"/> is called.
/// </summary>
public sealed class Win32TaskbarFlasher : ITaskbarFlasher
{
    internal const uint FlashStopFlag = 0;
    internal const uint FlashTrayFlag = 0x00000002;

    internal delegate bool NativeFlashWindowEx(ref FlashWindowInfo info);

    private readonly NativeFlashWindowEx invoke;

    public Win32TaskbarFlasher() : this(FlashWindowEx)
    {
    }

    internal Win32TaskbarFlasher(NativeFlashWindowEx invoke)
    {
        this.invoke = invoke;
    }

    public bool Flash(Window window, uint count)
    {
        if (count == 0) return false;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;
        var info = new FlashWindowInfo
        {
            Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
            Handle = handle,
            Flags = FlashTrayFlag,
            Count = count,
            Timeout = 0
        };
        // Per Win32 documentation, FlashWindowEx returns whether the window caption was active
        // BEFORE the call — NOT whether flashing succeeded. A background window normally returns
        // false while still flashing its taskbar button, so dispatch to a valid HWND counts as started.
        _ = invoke(ref info);
        return true;
    }

    public void Stop(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var info = new FlashWindowInfo
        {
            Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
            Handle = handle,
            Flags = FlashStopFlag,
            Count = 0,
            Timeout = 0
        };
        _ = invoke(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FlashWindowInfo
    {
        public uint Size;
        public IntPtr Handle;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashWindowInfo info);
}

/// <summary>
/// Coordinates per-conversation focus detection, Windows taskbar flashing (3 flashes then steady highlight
/// until the user genuinely activates the target conversation), and optional tray balloon notifications
/// for <see cref="MainWindowViewModel.UserMentioned"/>.
/// </summary>
public sealed class MentionAttentionCoordinator : IDisposable
{
    public const uint DefaultFlashCount = 3;
    private const int RecentMessageCapacity = 256;

    private readonly MainWindow mainWindow;
    private readonly MainWindowViewModel viewModel;
    private readonly Action<string, string, Action>? notifyTray;
    private readonly Action<bool>? revealMainWindow;
    private readonly ITaskbarFlasher flasher;
    private readonly Func<Window, bool> isWindowActive;

    private readonly HashSet<(GroupViewModel Group, Guid? BranchId)> mainPendingGroups = [];
    private readonly HashSet<ChatWindow> flashingChatWindows = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ChatWindow> observedChatWindows = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<Guid> recentMessageOrder = new();
    private readonly HashSet<Guid> recentMessageIds = [];

    private bool mainFlashing;
    private bool disposed;
    private CancellationTokenSource? notificationNavigation;
    private GroupViewModel? observedSelectedGroup;
    private ConversationBranchesViewModel? observedSelectedBranches;

    public MentionAttentionCoordinator(
        MainWindow mainWindow,
        MainWindowViewModel viewModel,
        Action<string, string, Action>? notifyTray = null,
        Action<bool>? revealMainWindow = null,
        ITaskbarFlasher? flasher = null,
        Func<Window, bool>? isWindowActive = null)
    {
        this.mainWindow = mainWindow;
        this.viewModel = viewModel;
        this.notifyTray = notifyTray;
        this.revealMainWindow = revealMainWindow;
        this.flasher = flasher ?? new Win32TaskbarFlasher();
        this.isWindowActive = isWindowActive ?? (static window => window.IsActive);

        mainWindow.Activated += OnMainWindowActivated;
        mainWindow.StateChanged += OnMainWindowStateChanged;
        mainWindow.IsVisibleChanged += OnMainWindowVisibleChanged;
        mainWindow.Closed += OnMainWindowClosed;
        mainWindow.ChatWindowOpened += ObserveChatWindow;
        foreach (var open in mainWindow.OpenChatWindows)
        {
            ObserveChatWindow(open);
        }

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.ConversationRemoved += OnConversationRemoved;
        ObserveSelectedBranch();
    }

    internal bool IsMainWindowFlashing => mainFlashing;

    internal int PendingMainGroupCount => mainPendingGroups.Count;

    internal bool IsChatWindowFlashing(ChatWindow window) => flashingChatWindows.Contains(window);

    public void HandleMention(GroupViewModel group, MessageItemViewModel message)
    {
        if (disposed || mainWindow.IsClosed) return;
        if (message.MessageId is { } messageId && !RememberMessage(messageId)) return;

        // Canonicalize to (sourceGroup, branchId) so dual callbacks from a main ProjectConnection and a
        // branch-pinned ProjectConnection for the same MessageId always make the exact same focus & target
        // decision regardless of arrival order.
        var sourceGroup = group.BranchViewSource ?? group;
        var branchId = message.HasAttentionBranch ? message.AttentionBranchId : ResolveBranchId(group);
        var branchWindow = ResolveOpenBranchWindow(group, sourceGroup, branchId);
        var popOutWindow = mainWindow.FindOpenChatWindow(sourceGroup);
        if (popOutWindow is { IsClosed: true }) popOutWindow = null;

        var mainShowsSameBranch = ReferenceEquals(viewModel.SelectedGroup, sourceGroup)
            && MatchesDisplayedBranch(sourceGroup, branchId);
        var popOutShowsSameBranch = popOutWindow is not null
            && MatchesDisplayedBranch(popOutWindow.ViewModel.SelectedGroup, branchId);

        // If the user is genuinely focused on ANY window currently displaying this exact conversation/branch, suppress.
        if (branchWindow is not null && IsFocused(branchWindow))
        {
            StopChatWindowFlash(branchWindow);
            ClearMainPendingGroup(sourceGroup, branchId);
            return;
        }

        if (popOutShowsSameBranch && IsFocused(popOutWindow!))
        {
            StopChatWindowFlash(popOutWindow!);
            ClearMainPendingGroup(sourceGroup, branchId);
            return;
        }

        if (mainShowsSameBranch && IsFocused(mainWindow))
        {
            if (branchWindow is not null) StopChatWindowFlash(branchWindow);
            ClearMainPendingGroup(sourceGroup, branchId);
            return;
        }

        // Deterministic target priority independent of callback order:
        // 1. Dedicated open branch ChatWindow for (projectId, branchId)
        // 2. Open conversation pop-out ChatWindow for sourceGroup
        // 3. MainWindow (for non-branch mentions, or tray fallback if a branch window already closed)
        if (branchWindow is not null)
        {
            AlertChatWindow(branchWindow.ViewModel.SelectedGroup, message, branchId, branchWindow);
            return;
        }

        if (popOutShowsSameBranch && !group.IsBranchView)
        {
            AlertChatWindow(sourceGroup, message, branchId, popOutWindow!);
            return;
        }

        if (group.IsBranchView)
        {
            // Dedicated branch window already closed during delivery: do not mis-flash mainWindow or another chat.
            NotifyTray(group, message, branchId);
            return;
        }

        AlertMainWindow(sourceGroup, message, branchId);
    }

    private static Guid? ResolveBranchId(GroupViewModel group) =>
        group.IsBranchView
            ? group.PinnedBranchId
            : group.Branches?.ViewedBranchId ?? group.PinnedBranchId;

    private static bool MatchesDisplayedBranch(GroupViewModel displayedGroup, Guid? branchId) =>
        branchId is null || ResolveBranchId(displayedGroup) == branchId;

    private ChatWindow? ResolveOpenBranchWindow(GroupViewModel arrivingGroup, GroupViewModel sourceGroup, Guid? branchId)
    {
        if (arrivingGroup.IsBranchView && ResolveBranchId(arrivingGroup) == branchId && mainWindow.FindOpenChatWindow(arrivingGroup) is { IsClosed: false } direct)
        {
            return direct;
        }

        if (sourceGroup.ProjectId is { } projectId && branchId is { } targetBranchId)
        {
            return mainWindow.FindOpenBranchWindow(projectId, targetBranchId);
        }

        return null;
    }

    internal void NotifyWindowActivatedForTest(Window window)
    {
        if (disposed) return;
        if (ReferenceEquals(window, mainWindow))
        {
            ReconcileMainWindowAttention();
        }
        else if (window is ChatWindow chatWindow)
        {
            OnChatWindowActivated(chatWindow, EventArgs.Empty);
        }
    }

    private void AlertChatWindow(GroupViewModel group, MessageItemViewModel message, Guid? branchId, ChatWindow chatWindow)
    {
        ObserveChatWindow(chatWindow);
        if (CanFlashTaskbar(chatWindow))
        {
            if (flasher.Flash(chatWindow, DefaultFlashCount))
            {
                flashingChatWindows.Add(chatWindow);
            }
        }

        NotifyTray(group, message, branchId, chatWindow);
    }

    private void AlertMainWindow(GroupViewModel group, MessageItemViewModel message, Guid? branchId)
    {
        mainPendingGroups.Add((group, branchId));
        if (CanFlashTaskbar(mainWindow))
        {
            if (flasher.Flash(mainWindow, DefaultFlashCount))
            {
                mainFlashing = true;
            }
        }

        NotifyTray(group, message, branchId);
    }

    private void NotifyTray(GroupViewModel group, MessageItemViewModel message, Guid? branchId, ChatWindow? window = null)
    {
        if (notifyTray is null) return;
        var preview = message.Body.ReplaceLineEndings(" ").Trim();
        if (preview.Length > 80) preview = preview[..80] + "…";
        var messageId = message.MessageId;
        notifyTray(Loc.F("Host.0003", message.AuthorName, group.Name), preview,
            () => _ = OpenNotificationAsync(group, branchId, messageId, window));
    }

    private async Task OpenNotificationAsync(GroupViewModel group, Guid? branchId, Guid? messageId, ChatWindow? window)
    {
        var sourceGroup = group.BranchViewSource ?? group;
        if (disposed || mainWindow.IsClosed || !viewModel.Groups.Contains(sourceGroup)) return;
        notificationNavigation?.Cancel();
        using var navigation = new CancellationTokenSource();
        notificationNavigation = navigation;
        var token = navigation.Token;

        try
        {
            if (window is null or { IsClosed: true } || !MatchesDisplayedBranch(window.ViewModel.SelectedGroup, branchId))
            {
                window = ResolveOpenBranchWindow(group, sourceGroup, branchId);
                if (window is null && group.IsBranchView && sourceGroup.ProjectId is { } project && branchId is { } branch)
                {
                    viewModel.OpenBranchWindow(sourceGroup, branch);
                    window = mainWindow.FindOpenBranchWindow(project, branch);
                }
                if (window is null && mainWindow.FindOpenChatWindow(sourceGroup) is { IsClosed: false } popOut
                    && MatchesDisplayedBranch(popOut.ViewModel.SelectedGroup, branchId))
                    window = popOut;
            }

            ClearMainPendingGroup(sourceGroup, branchId);
            if (window is null)
            {
                revealMainWindow?.Invoke(false);
                await mainWindow.NavigateToConversationMessageAsync(sourceGroup, branchId, messageId, token);
                return;
            }

            if (!window.IsVisible) window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            StopChatWindowFlash(window);
            if (messageId is not { } id) return;
            window.Chat.SearchPalette.Close(restoreFocus: false);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
            var destination = window.ViewModel.SelectedGroup;
            if (!window.IsClosed && window.Chat.IsLoaded && MatchesDisplayedBranch(destination, branchId))
                await window.Chat.JumpToMessageAsync(destination, id, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested && window is { IsClosed: false })
                window.Chat.ShowLocateFeedback(Loc.T("Chat.0783"));
        }
        finally
        {
            if (ReferenceEquals(notificationNavigation, navigation)) notificationNavigation = null;
        }
    }

    private void ObserveChatWindow(ChatWindow chatWindow)
    {
        if (disposed || chatWindow.IsClosed || !observedChatWindows.Add(chatWindow)) return;
        chatWindow.Activated += OnChatWindowActivated;
        chatWindow.StateChanged += OnChatWindowStateChanged;
        chatWindow.Closing += OnChatWindowClosing;
        chatWindow.Closed += OnChatWindowClosed;
    }

    private void OnChatWindowActivated(object? sender, EventArgs args)
    {
        if (sender is not ChatWindow chatWindow) return;
        if (!chatWindow.IsVisible || chatWindow.WindowState == WindowState.Minimized) return;
        StopChatWindowFlash(chatWindow);
        var selected = chatWindow.ViewModel.SelectedGroup;
        ClearMainPendingGroup(selected.BranchViewSource ?? selected, ResolveBranchId(selected));
    }

    private void OnChatWindowStateChanged(object? sender, EventArgs args)
    {
        if (sender is ChatWindow chatWindow && IsFocused(chatWindow))
        {
            OnChatWindowActivated(chatWindow, args);
        }
    }

    private void OnChatWindowClosing(object? sender, CancelEventArgs args)
    {
        if (!args.Cancel && sender is ChatWindow chatWindow)
        {
            StopChatWindowFlash(chatWindow);
        }
    }

    private void OnChatWindowClosed(object? sender, EventArgs args)
    {
        if (sender is not ChatWindow chatWindow) return;
        chatWindow.Activated -= OnChatWindowActivated;
        chatWindow.StateChanged -= OnChatWindowStateChanged;
        chatWindow.Closing -= OnChatWindowClosing;
        chatWindow.Closed -= OnChatWindowClosed;
        observedChatWindows.Remove(chatWindow);
        StopChatWindowFlash(chatWindow);
    }

    private void OnMainWindowActivated(object? sender, EventArgs args) => ReconcileMainWindowAttention();

    private void OnMainWindowStateChanged(object? sender, EventArgs args) => ReconcileMainWindowAttention();

    private void OnMainWindowVisibleChanged(object? sender, DependencyPropertyChangedEventArgs args)
    {
        if (!mainWindow.IsVisible && mainFlashing)
        {
            StopMainWindowFlash();
        }
        else if (mainWindow.IsVisible)
        {
            ReconcileMainWindowAttention();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainWindowViewModel.SelectedGroup))
        {
            ObserveSelectedBranch();
            ReconcileMainWindowAttention();
        }
    }

    private void ObserveSelectedBranch()
    {
        if (observedSelectedGroup is not null) observedSelectedGroup.PropertyChanged -= OnSelectedGroupChanged;
        if (observedSelectedBranches is not null) observedSelectedBranches.PropertyChanged -= OnSelectedBranchesChanged;
        observedSelectedGroup = viewModel.SelectedGroup;
        observedSelectedBranches = observedSelectedGroup?.Branches;
        if (observedSelectedGroup is not null) observedSelectedGroup.PropertyChanged += OnSelectedGroupChanged;
        if (observedSelectedBranches is not null) observedSelectedBranches.PropertyChanged += OnSelectedBranchesChanged;
    }

    private void OnSelectedGroupChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(GroupViewModel.Branches)) ObserveSelectedBranch();
    }

    private void OnSelectedBranchesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ConversationBranchesViewModel.ViewedBranchId)) ReconcileMainWindowAttention();
    }

    private void OnConversationRemoved(GroupViewModel group)
    {
        mainPendingGroups.RemoveWhere(item => ReferenceEquals(item.Group, group));
        StopMainIfNoPending();
    }

    private void OnMainWindowClosed(object? sender, EventArgs args) => Dispose();

    private void ReconcileMainWindowAttention()
    {
        if (disposed || !IsFocused(mainWindow)) return;
        if (viewModel.SelectedGroup is { } selected)
        {
            ClearMainPendingGroup(selected, ResolveBranchId(selected));
            if (selected.ProjectId is { } projectId && ResolveBranchId(selected) is { } branchId
                && mainWindow.FindOpenBranchWindow(projectId, branchId) is { } matchingBranchWindow)
            {
                StopChatWindowFlash(matchingBranchWindow);
            }
        }
    }

    private void ClearMainPendingGroup(GroupViewModel group, Guid? branchId)
    {
        mainPendingGroups.RemoveWhere(item => ReferenceEquals(item.Group, group) && (item.BranchId is null || item.BranchId == branchId));
        StopMainIfNoPending();
    }

    private void StopMainIfNoPending()
    {
        if (mainPendingGroups.Count == 0 && mainFlashing)
        {
            StopMainWindowFlash();
        }
    }

    private void StopMainWindowFlash()
    {
        mainFlashing = false;
        if (!mainWindow.IsClosed)
        {
            flasher.Stop(mainWindow);
        }
    }

    private void StopChatWindowFlash(ChatWindow chatWindow)
    {
        if (flashingChatWindows.Remove(chatWindow) && !chatWindow.IsClosed)
        {
            flasher.Stop(chatWindow);
        }
    }

    private bool IsFocused(Window window) =>
        window.IsVisible && window.WindowState != WindowState.Minimized && isWindowActive(window);

    private static bool CanFlashTaskbar(Window window) =>
        window.IsVisible && window.ShowInTaskbar;

    private bool RememberMessage(Guid messageId)
    {
        if (!recentMessageIds.Add(messageId)) return false;
        recentMessageOrder.Enqueue(messageId);
        while (recentMessageOrder.Count > RecentMessageCapacity)
        {
            recentMessageIds.Remove(recentMessageOrder.Dequeue());
        }

        return true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        notificationNavigation?.Cancel();

        mainWindow.Activated -= OnMainWindowActivated;
        mainWindow.StateChanged -= OnMainWindowStateChanged;
        mainWindow.IsVisibleChanged -= OnMainWindowVisibleChanged;
        mainWindow.Closed -= OnMainWindowClosed;
        mainWindow.ChatWindowOpened -= ObserveChatWindow;
        viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        viewModel.ConversationRemoved -= OnConversationRemoved;
        if (observedSelectedGroup is not null) observedSelectedGroup.PropertyChanged -= OnSelectedGroupChanged;
        if (observedSelectedBranches is not null) observedSelectedBranches.PropertyChanged -= OnSelectedBranchesChanged;

        foreach (var chatWindow in observedChatWindows.ToArray())
        {
            chatWindow.Activated -= OnChatWindowActivated;
            chatWindow.StateChanged -= OnChatWindowStateChanged;
            chatWindow.Closing -= OnChatWindowClosing;
            chatWindow.Closed -= OnChatWindowClosed;
            StopChatWindowFlash(chatWindow);
        }

        observedChatWindows.Clear();
        flashingChatWindows.Clear();
        mainPendingGroups.Clear();
        if (mainFlashing)
        {
            StopMainWindowFlash();
        }
    }
}
