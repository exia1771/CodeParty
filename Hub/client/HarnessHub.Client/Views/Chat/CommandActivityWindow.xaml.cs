using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels.Background;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Standalone non-modal detail window for one background command.
/// Reuses the helper activity window's lifecycle: one window per <c>(BackgroundTasksViewModel, BackgroundTaskKey)</c>,
/// several commands open side by side, re-clicking the same command activates the existing window, and a branch or
/// conversation switch closes stale windows. The card itself no longer expands inline; command, live status, output,
/// exit code, times and copy actions all live here.
/// </summary>
public partial class CommandActivityWindow : Window
{
    public static readonly DependencyProperty IsSnapshotStaleProperty = DependencyProperty.Register(
        nameof(IsSnapshotStale), typeof(bool), typeof(CommandActivityWindow), new PropertyMetadata(false));

    private static readonly Dictionary<(BackgroundTasksViewModel Model, BackgroundTaskKey Key), CommandActivityWindow> windows = [];

    private readonly BackgroundTasksViewModel ownerModel;
    private readonly BackgroundTaskItemViewModel item;
    private readonly DispatcherTimer clock;
    private bool closing;
    private bool closed;
    private bool detached;

    private CommandActivityWindow(BackgroundTasksViewModel model, BackgroundTaskItemViewModel item, Window? opener, int cascadeIndex)
    {
        InitializeComponent();
        ownerModel = model;
        this.item = item;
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

        IsSnapshotStale = ownerModel.IsStale;
        ownerModel.ScopeReset += OnScopeReset;
        ownerModel.PropertyChanged += OnOwnerPropertyChanged;
        ownerModel.TaskRemoved += OnTaskRemoved;
        ownerModel.SetOpen(this, true);
        item.Tick(DateTimeOffset.UtcNow);
        clock.Start();

        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            Close();
            args.Handled = true;
        };
        Closed += OnWindowClosed;
    }

    public BackgroundTaskItemViewModel Item => item;

    /// <summary>True while the last poll failed and the task list still shows an older snapshot.</summary>
    public bool IsSnapshotStale
    {
        get => (bool)GetValue(IsSnapshotStaleProperty);
        private set => SetValue(IsSnapshotStaleProperty, value);
    }

    internal static int OpenCount => windows.Count;

    internal static CommandActivityWindow? FindOpen(BackgroundTasksViewModel model, BackgroundTaskKey key) =>
        windows.TryGetValue((model, key), out var window) ? window : null;

    /// <summary>Opens a standalone window for <paramref name="item"/> or brings its existing window forward.</summary>
    public static CommandActivityWindow Open(BackgroundTasksViewModel model, BackgroundTaskItemViewModel item, Window? opener)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(item);

        var key = (model, item.Key);
        if (windows.TryGetValue(key, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }

        var window = new CommandActivityWindow(model, item, opener, windows.Count);
        windows.Add(key, window);
        window.Show();
        return window;
    }

    /// <summary>Closes all command detail windows belonging to <paramref name="model"/>.</summary>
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

    private void OnOwnerPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        // IsStale is raised together with the list state; syncing on every state change keeps an open window
        // from presenting a failed poll's last snapshot as live.
        IsSnapshotStale = ownerModel.IsStale;
    }

    private void OnTaskRemoved(BackgroundTaskKey key)
    {
        if (key != item.Key || closing) return;

        // A successful snapshot no longer contains this task. Detach from the model and the window table immediately
        // so no stale VM stays reachable, then let the dispatcher finish the actual window close.
        closing = true;
        RemoveWindowMapping();
        DetachFromModel();
        // If the same task reappears before this close runs, a new window may already own the key.
        // The delayed close only targets this instance and becomes a no-op once this window is closed.
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => { if (!closed) Close(); }));
    }

    private void DetachFromModel()
    {
        if (detached) return;
        detached = true;
        clock.Stop();
        ownerModel.ScopeReset -= OnScopeReset;
        ownerModel.PropertyChanged -= OnOwnerPropertyChanged;
        ownerModel.TaskRemoved -= OnTaskRemoved;
        ownerModel.SetOpen(this, false);
    }

    /// <summary>Removes this window from the shared table only if it is still the current instance for the key.</summary>
    private void RemoveWindowMapping()
    {
        var key = (ownerModel, item.Key);
        if (windows.TryGetValue(key, out var current) && ReferenceEquals(current, this))
            windows.Remove(key);
    }

    private void OnWindowClosed(object? sender, EventArgs args)
    {
        closing = true;
        closed = true;
        DetachFromModel();
        RemoveWindowMapping();
    }
}
