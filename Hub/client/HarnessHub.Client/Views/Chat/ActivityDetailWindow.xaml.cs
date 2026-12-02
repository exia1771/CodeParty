using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// One friend's execution details from the activity bar: one window per (conversation, friend), several friends side by side.
/// Opening it again brings the existing one forward; switching the conversation closes the previous conversation's windows.
/// Each friend's window keeps its size and position (and maximized state) across openings and restarts (2026-11-07 user:
/// “记住每个好友窗口的大小和位置”), in <see cref="ShellLayoutStore"/>; a place no longer on any screen falls back to the owner's centre.
/// </summary>
public partial class ActivityDetailWindow : Window
{
    private static readonly Dictionary<(GroupViewModel Group, Guid AgentId), ActivityDetailWindow> windows = [];
    private readonly GroupViewModel group;
    private readonly DispatcherTimer saveLater;
    private readonly ShellLayoutStore? store = ShellLayoutStore.Shared;

    private ActivityDetailWindow(GroupViewModel group, ActivityDetailViewModel model, Window? opener)
    {
        InitializeComponent();
        this.group = group;
        Model = model;
        DataContext = model;
        WorkView.Group = group;
        if (opener is not null)
        {
            // The list and its details belong to the chat, so closing or minimizing the list leaves the details visible.
            Owner = opener is ActivityOverflowWindow ? opener.Owner : opener;
            ShowActivated = opener.ShowActivated;
            ShowInTaskbar = true;
        }
        Restore();
        saveLater = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(600) };
        saveLater.Tick += (_, _) => { saveLater.Stop(); SaveBounds(); };
        SizeChanged += (_, _) => ScheduleSave();
        LocationChanged += (_, _) => ScheduleSave();
        StateChanged += (_, _) => ScheduleSave();
        Closing += (_, e) =>
        {
            saveLater.Stop();
            SaveBounds();
            if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
        };
        Closed += (_, _) =>
        {
            windows.Remove((group, model.AgentId));
            model.Dispose();
        };
        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) { Close(); args.Handled = true; } };
    }

    public ActivityDetailViewModel Model { get; }

    private void OnCloseClick(object sender, RoutedEventArgs args) => Close();

    private void OnRecoverWorkspaceClick(object sender, RoutedEventArgs args)
    {
        if (Model.WorkspaceFailure is { } failure)
            failure.OpenPrimaryRecovery(this, () => IsLoaded && ReferenceEquals(DataContext, Model));
    }

    private void OnAvatarMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;
        Members.MemberMenu.Build(menu, group, Model.Member, group.OpenMemberCommand);
    }

    public static ActivityDetailWindow Open(GroupViewModel group, MemberViewModel member, Window? owner)
    {
        if (windows.TryGetValue((group, member.AgentId!.Value), out var existing))
        {
            OwnedWindowFocus.ActivateAndFocus(existing, owner);
            return existing;
        }
        var window = new ActivityDetailWindow(group, new ActivityDetailViewModel(group, member), owner);
        windows.Add((group, member.AgentId!.Value), window);
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner);
        return window;
    }

    /// <summary>The conversation is no longer shown here: its detail windows close.</summary>
    public static void CloseFor(GroupViewModel group)
    {
        foreach (var window in windows.Where(pair => ReferenceEquals(pair.Key.Group, group)).Select(pair => pair.Value).ToArray()) window.Close();
    }

    private void Restore()
    {
        if (store?.ActivityWindow(Model.AgentId) is not { } saved) return;
        Width = Math.Max(MinWidth, saved.Width);
        Height = Math.Max(MinHeight, saved.Height);
        if (IsOnScreen(saved))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = saved.Left;
            Top = saved.Top;
        }
        if (saved.Maximized) WindowState = WindowState.Maximized;
    }

    /// <summary>At least a strip of the title bar (120 × 32) must land on the virtual screen, or the window could not be grabbed.</summary>
    private static bool IsOnScreen(ShellLayoutStore.WindowBounds bounds)
    {
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var title = Rect.Intersect(screen, new Rect(bounds.Left, bounds.Top, bounds.Width, 32));
        return !title.IsEmpty && title.Width >= 120 && title.Height >= 16;
    }

    private void ScheduleSave()
    {
        if (!IsLoaded || store is null) return;
        saveLater.Stop();
        saveLater.Start();
    }

    private void SaveBounds()
    {
        if (store is null || !IsLoaded) return;
        // Maximized or minimized: keep the normal bounds the window returns to, and whether it was maximized.
        var normal = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (normal.IsEmpty || normal.Width <= 0 || normal.Height <= 0) return;
        _ = store.SaveActivityWindowAsync(Model.AgentId, new ShellLayoutStore.WindowBounds(normal.Left, normal.Top, normal.Width, normal.Height,
            WindowState == WindowState.Maximized, DateTimeOffset.UtcNow));
    }

    /// <summary>The window's normal bounds as they would be saved now (also used by checks).</summary>
    public void SaveBoundsNow()
    {
        saveLater.Stop();
        SaveBounds();
    }
}
