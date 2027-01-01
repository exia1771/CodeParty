using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;

internal static partial class ConversationBranchChecks
{
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    public static void CheckWindowLifetime()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var hub = new BranchHub();
        var model = new MainWindowViewModel(new WindowInfo(), hub.Queries, hub.Commands, hub.Admin, hub.Events,
            new AvatarStore(Path.Combine(Path.GetTempPath(), "HarnessHub-branch-window-lifetime")));
        var main = new MainWindow(model) { Width = 1320, Height = 840 };
        var messages = new List<string>();
        main.StateChanged += (_, _) => messages.Add("state=" + main.WindowState);
        main.Activated += (_, _) => messages.Add("main activated");
        main.Deactivated += (_, _) => messages.Add("main deactivated");
        main.Show();
        main.Activate();
        var handle = new WindowInteropHelper(main).Handle;
        var source = HwndSource.FromHwnd(handle)!;
        HwndSourceHook hook = (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message == 0x0112) messages.Add($"syscommand=0x{wParam.ToInt64():X}");
            if (message == 0x0005) messages.Add($"size={wParam.ToInt64()}");
            if (message == 0x001C) messages.Add($"activate-app={wParam.ToInt64()}");
            if (message == 0x0086) messages.Add($"activate-frame={wParam.ToInt64()}");
            return IntPtr.Zero;
        };
        source.AddHook(hook);
        ChatWindow? pop = null;
        ConversationBranchesWindow? branches = null;
        try
        {
            WaitFor(() => !model.IsLoading, "empty main window initialization");
            var group = new GroupViewModel("Synthetic branch lifetime", "Synthetic data", [], [],
                new HarnessHub.Client.Data.ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
            model.Groups.Add(group);
            model.SelectedGroup = group;
            WaitFor(() => group.Branches is { IsSupported: true, IsListLoaded: true }, "main window branch list");
            WaitFor(() => hub.ForegroundCalls.LastOrDefault()?.Count == 1, "initial chat foreground");
            var initial = hub.ForegroundCalls.Last().Single();
            model.Section = RailSection.Friends;
            WaitFor(() => hub.ForegroundCalls.LastOrDefault()?.Count == 0, "friends hides the chat");
            model.Section = RailSection.Conversations;
            WaitFor(() => hub.ForegroundCalls.LastOrDefault()?.Contains(initial) == true, "returning to chat restores foreground");
            var chat = (ChatView)main.FindName("ChatView");
            model.IsRailExpanded = true;
            var rail = (FrameworkElement)main.FindName("RailDetails");
            WaitFor(() => Descendants<Button>(rail).Any(b => b.Name == "BranchMain" && b.IsVisible), "visible rail branch");
            var target = (Grid)Descendants<Button>(rail).First(b => b.Name == "BranchMain" && b.IsVisible).Parent;
            var menu = target.ContextMenu!;
            menu.PlacementTarget = target;
            menu.IsOpen = true;
            Drain();
            var manage = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, HarnessHub.Client.Localization.Loc.T("Chat.0707")));
            manage.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            WaitFor(() => PopupSurface.Find<ConversationBranchesWindow>(main) is not null, "branch manager from rail menu");
            branches = PopupSurface.Find<ConversationBranchesWindow>(main)!;
            branches.Closed += (_, _) => messages.Add("branches closed");
            WaitFor(() => branches.Model.Branches.Count == 5, "branch rows");
            Assert(main.IsActive && main.IsAncestorOf(branches), "manager was not hosted by the invoking window");
            var view = Descendants<Button>(branches).First(button => button.Name == "BranchAction"
                && button.DataContext is ConversationBranchItemViewModel { BranchId: var id } && id == hub.B2);
            Assert(view.Focus(), "branch row did not take keyboard focus");
            Click(view);
            WaitFor(() => branches.Model.PreviewBranch?.BranchId == hub.B2, "preview second branch");
            Assert(branches.Model.ViewedBranchId == initial && hub.ForegroundCalls.Last().Single() == initial,
                "preview changed the foreground chat");
            Click(branches.SwitchButton);
            WaitFor(() => branches.Model.ViewedBranchId == hub.B2, "view second branch");
            var row = (Button)branches.FindName("WindowButton");
            Assert(row.IsVisible && row.CommandParameter == view.DataContext && row.Focus(), "wrong branch window action");
            Click(row);
            WaitFor(() => Application.Current.Windows.OfType<ChatWindow>().Any(), "branch pop-out");
            pop = Application.Current.Windows.OfType<ChatWindow>().Single();
            WaitFor(() => hub.ForegroundCalls.LastOrDefault()?.Contains(hub.B2) == true, "visible branch pop-out");
            pop.Activate();
            messages.Add($"pop active={pop.IsActive}; branch active={branches.IsKeyboardFocusWithin}");
            Click((Button)pop.FindName("CloseButton"));
            WaitFor(() => !Application.Current.Windows.OfType<ChatWindow>().Any(), "closed branch pop-out");
            messages.Add($"after pop: branch active={branches.IsKeyboardFocusWithin}; main active={main.IsActive}");
            main.Activate();
            WaitFor(() => main.IsActive, "return to popup host");
            messages.Add("closing branches");
            Click(branches.CloseButton);
            WaitFor(() => PopupSurface.Find<ConversationBranchesWindow>(main) is null, "closed branch manager");
            Drain();
            Assert(main.IsVisible && main.WindowState != WindowState.Minimized && !IsIconic(handle) && main.IsActive,
                "closing the manager changed window state: " + string.Join(", ", messages));
            Assert(!messages.Skip(messages.LastIndexOf("closing branches")+1).Any(item => item is "main activated" or "main deactivated" or "activate-app=0")
                && messages.Contains("branches closed"), "closing an in-window dialog switched windows");
            branches = chat.OpenBranches()!;
            CancelEventHandler cancel = (_, args) => args.Cancel = true;
            branches.Closing += cancel;
            branches.Close();
            Drain();
            Assert(branches.IsVisible && branches.IsKeyboardFocusWithin && main.IsActive,
                "canceling branch window closure moved focus to the owner");
            branches.Closing -= cancel;
            var other = new Window { Width = 120, Height = 80, ShowInTaskbar = false };
            other.Show();
            try
            {
                other.Activate();
                Assert(other.IsActive && !branches.IsKeyboardFocusWithin, "unrelated window did not take focus for background-close check");
                branches.Close();
                Drain();
                Assert(other.IsActive && !main.IsActive, "closing an inactive branch manager stole focus from another window");
            }
            finally { other.Close(); }
            Console.WriteLine("PASS: closing branch pop-out, then branch manager, keeps the main window visible (" + string.Join(", ", messages) + ")");
        }
        finally
        {
            source.RemoveHook(hook);
            if (pop is { IsLoaded: true }) pop.Close();
            if (branches is { IsLoaded: true }) branches.Close();
            main.Close();
        }
    }

    private static void Click(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();

    private sealed class WindowInfo : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("HarnessHub", "1.0");
    }
}
