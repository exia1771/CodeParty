using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels.Background;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// In-place detail popup content for one background command task.
/// Has no close/minimize chrome; hosted by <see cref="BackgroundTaskDetailPopupHost"/> which dismisses on blur / outside click / Esc.
/// </summary>
public partial class CommandActivityDetailView : UserControl
{
    private const double DefaultWidth = 460;
    private const double DefaultHeight = 520;
    private const double CardOuterPadding = 24;

    public static readonly DependencyProperty IsSnapshotStaleProperty = DependencyProperty.Register(
        nameof(IsSnapshotStale), typeof(bool), typeof(CommandActivityDetailView), new PropertyMetadata(false));

    private readonly DispatcherTimer clock;
    private BackgroundTasksViewModel? ownerModel;
    private BackgroundTaskItemViewModel? item;
    private bool detached = true;

    public CommandActivityDetailView()
    {
        InitializeComponent();
        clock = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (_, _) => item?.Tick(DateTimeOffset.UtcNow);
    }

    public event Action? CloseRequested;

    public BackgroundTaskItemViewModel? Item => item;

    public bool IsSnapshotStale
    {
        get => (bool)GetValue(IsSnapshotStaleProperty);
        private set => SetValue(IsSnapshotStaleProperty, value);
    }

    public void Attach(BackgroundTasksViewModel model, BackgroundTaskItemViewModel task)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(task);
        Detach();

        ownerModel = model;
        item = task;
        detached = false;
        DataContext = task;

        IsSnapshotStale = model.IsStale;
        model.PropertyChanged += OnOwnerPropertyChanged;
        model.SetOpen(this, true);
        task.Tick(DateTimeOffset.UtcNow);
        clock.Start();
    }

    public void Detach()
    {
        if (detached) return;
        detached = true;
        clock.Stop();
        if (ownerModel is not null)
        {
            ownerModel.PropertyChanged -= OnOwnerPropertyChanged;
            ownerModel.SetOpen(this, false);
        }
        ownerModel = null;
        item = null;
        IsSnapshotStale = false;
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

    private void OnOwnerPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (ownerModel is not null)
            IsSnapshotStale = ownerModel.IsStale;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        CloseRequested?.Invoke();
        args.Handled = true;
    }
}
