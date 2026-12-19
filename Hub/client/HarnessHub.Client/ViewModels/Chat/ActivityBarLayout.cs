using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// One chat window's layout for the shared activity / merged-member rows (2026-11-08; 2026-11-17 merged member dock).
/// A conversation may be shown by a main window and a pop-out at once; each window computes its own slot capacity,
/// composer-width band, narrow wrapping, overflow slot, and popup list.
/// </summary>
public sealed class ActivityBarLayout : ObservableObject, IDisposable
{
    private const double PillSlotWidth = ActivityBarViewModel.MinPillWidth + 6;

    /// <summary>Compact +N button width plus its left margin; reserved only when the full budget overflows.</summary>
    public const double OverflowButtonWidth = 38;

    private readonly ActivityBarViewModel model;
    private readonly GroupViewModel? group;
    private readonly HashSet<ActivityRowViewModel> watched = [];
    private ReceiverTurnControlsViewModel? turnControls;
    private double availableWidth = double.NaN;
    private double bandWidth = double.NaN;
    private int capacity = ActivityBarViewModel.MaxRows;
    private int columns = 1;
    private bool pillsShown = true;
    private bool hasOverflow;
    private string? overflowText;
    private string? overflowTip;
    private string? overflowHeading;
    private bool hasHiddenWorkspaceFailures;
    private bool hasRows;
    private bool hasWorkingRows;
    private int workingCount;

    /// <summary>Actively running members on the current branch for the main-session composer indicator popup.</summary>
    public ObservableCollection<ActivityRowViewModel> WorkingRows { get; } = [];
    public bool HasWorkingRows => hasWorkingRows;
    public int WorkingCount => workingCount;
    private bool syncing;
    private bool disposed;

    public ActivityBarLayout(ActivityBarViewModel model) : this(model, null) { }

    public ActivityBarLayout(ActivityBarViewModel model, GroupViewModel? group)
    {
        this.model = model;
        this.group = group;
        model.AllRows.CollectionChanged += OnRowsChanged;
        model.Rows.CollectionChanged += OnRowsChanged;
        model.PropertyChanged += OnModelChanged;
        if (group is not null)
        {
            group.Thinking.Cleared += OnGroupActivityChanged;
            group.Work.Changed += OnWorkChanged;
            group.PropertyChanged += OnGroupPropertyChanged;
            group.WorkspaceFailuresChanged += OnGroupActivityChanged;
            WatchTurnControls(group.TurnControls);
        }
        Sync();
        ObserveLanguage(nameof(OverflowHeading));
    }

    public GroupViewModel? Group => group;

    /// <summary>The pills this window shows (working friends first, then workspace warnings, stopped/recorded, idle members).</summary>
    public ObservableCollection<ActivityRowViewModel> Rows { get; } = [];

    /// <summary>Every conversation member and their real status/progress; always populated regardless of <see cref="HasOverflow"/>.</summary>
    public ObservableCollection<ActivityRowViewModel> AllMemberRows { get; } = [];

    /// <summary>When <see cref="HasOverflow"/> is true, drives the clickable “+N” popup with every member and real status.</summary>
    public ObservableCollection<ActivityRowViewModel> OverflowRows { get; } = [];

    /// <summary>
    /// Workspace failures that do not currently appear inside an <see cref="ActivityBarViewModel"/> pill
    /// (when friend activity pills are hidden or more members failed than visible pill slots).
    /// </summary>
    public ObservableCollection<WorkspaceFailureRow> HiddenWorkspaceFailures { get; } = [];

    public bool HasHiddenWorkspaceFailures => HiddenWorkspaceFailures.Count > 0;

    /// <summary>Equal slots this window divides the line into (0–3).</summary>
    public int Capacity => capacity;

    /// <summary>Columns for the UniformGrid: matches the visible pills when uncrowded, else the bounded capacity.</summary>
    public int Columns => columns;

    /// <summary>Bounded bar width for this chat window; <c>NaN</c> until the first layout width arrives.</summary>
    public double BandWidth => bandWidth;

    // The band itself only shows the pills that fit; a compact +N opens the existing all-member
    // window for the rest. No wrapping and no extra pill slot: the band height stays fixed.
    public bool IsOverflowWrapped => false;
    public bool HasOverflow => AllMemberRows.Count > Rows.Count;
    public string? OverflowText => HasOverflow ? $"+{AllMemberRows.Count - Rows.Count}" : null;
    public string? OverflowTip => HasOverflow ? OverflowHeading : null;
    public string OverflowHeading => Loc.F("Chat.0068", AllMemberRows.Count);
    public bool HasRows => Rows.Count > 0;

    /// <summary>The available horizontal budget in DIPs; each window reports its own, never the shared model.</summary>
    public void SetAvailableWidth(double width)
    {
        if (disposed || double.IsNaN(width) || width <= 0) return;
        if (Math.Abs(width - availableWidth) < 0.5) return;
        availableWidth = width;
        Sync();
    }

    /// <summary>Whether activity pills are visible in the chat view (when hidden, all workspace failures fall back to the notice strip).</summary>
    internal void SetPillsShown(bool value)
    {
        if (disposed || pillsShown == value) return;
        pillsShown = value;
        Sync();
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs args) => Sync();

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ActivityBarViewModel.WorkingCount) or nameof(ActivityBarViewModel.HasOverflow)
            or nameof(ActivityBarViewModel.OverflowText) or null or "")
        {
            Sync();
        }
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (group is null) return;
        if (args.PropertyName is nameof(GroupViewModel.TurnControls) or null or "")
            WatchTurnControls(group.TurnControls);
        // Summary text and DirectFriend are announced on each receiver report.
        // Row changes and roster updates already cover membership and ordering.
        if (args.PropertyName is nameof(GroupViewModel.Members) or nameof(GroupViewModel.TurnControls) or null or "")
        {
            OnGroupActivityChanged();
        }
    }

    private void OnWorkChanged(WorkChange change) => OnGroupActivityChanged();

    private void OnGroupActivityChanged()
    {
        if (!syncing) Sync();
    }

    private void OnTurnControlsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ReceiverTurnControlsViewModel.CanStop) or null or "")
            OnGroupActivityChanged();
    }

    private void WatchTurnControls(ReceiverTurnControlsViewModel? next)
    {
        if (ReferenceEquals(turnControls, next)) return;
        if (turnControls is not null) turnControls.PropertyChanged -= OnTurnControlsChanged;
        turnControls = next;
        if (turnControls is not null) turnControls.PropertyChanged += OnTurnControlsChanged;
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs args)
    {
        // Rows use OnPropertyChanged(string.Empty) for state/name changes; a tick only raises elapsed and cannot change slot layout.
        if (args.PropertyName is "" or nameof(ActivityRowViewModel.IsWorking) or nameof(ActivityRowViewModel.HasWorkspaceWarning)
            or nameof(ActivityRowViewModel.Status) or nameof(ActivityRowViewModel.IsStopped) or nameof(ActivityRowViewModel.IsRecord) or nameof(ActivityRowViewModel.IsIdle)
            or nameof(ActivityRowViewModel.IsSwitchingModel) or nameof(ActivityRowViewModel.HasPendingModelSwitch)
            or nameof(ActivityRowViewModel.HasMember) or nameof(ActivityRowViewModel.Name))
        {
            Sync();
        }
    }

    private void Sync()
    {
        if (disposed || syncing) return;
        syncing = true;
        try
        {
            SyncCore();
        }
        finally
        {
            syncing = false;
        }
    }

    private void SyncCore()
    {
        var source = model.AllRows.Count > 0 ? model.AllRows : model.Rows;
        var all = source
            .OrderBy(row => row.IsWorking ? 0 : row.HasWorkspaceWarning ? 1 : row.IsStopped || row.IsRecord ? 2 : 3)
            .ThenBy(row => row.Name, StringComparer.Ordinal)
            .ThenBy(row => row.Key, StringComparer.Ordinal)
            .ToArray();
        WatchRows(all);

        var effectiveWidth = availableWidth;
        capacity = ComputeCapacity(all.Length, effectiveWidth);
        if (all.Length > capacity && !double.IsNaN(effectiveWidth) && effectiveWidth > 0)
        {
            // The full budget cannot fit every row, so make room for the compact +N as well.
            effectiveWidth = Math.Max(1, availableWidth - OverflowButtonWidth);
            capacity = ComputeCapacity(all.Length, effectiveWidth);
        }
        var visible = capacity > 0 ? all.Take(capacity).ToArray() : [];
        SyncCollection(Rows, visible);
        SyncCollection(AllMemberRows, all);
        SyncCollection(OverflowRows, all.Skip(visible.Length).ToArray());
        var working = all.Where(row => row.IsWorking && !string.Equals(row.Status, "paused", StringComparison.Ordinal)).ToArray();
        SyncCollection(WorkingRows, working);
        SetProperty(ref workingCount, working.Length, nameof(WorkingCount));
        SetProperty(ref hasWorkingRows, working.Length > 0, nameof(HasWorkingRows));
        SetProperty(ref hasOverflow, HasOverflow, nameof(HasOverflow));
        SetProperty(ref overflowText, OverflowText, nameof(OverflowText));
        SetProperty(ref overflowTip, OverflowTip, nameof(OverflowTip));
        SetProperty(ref overflowHeading, OverflowHeading, nameof(OverflowHeading));

        var shownMemberIds = pillsShown
            ? visible
                .Select(row => row.Member?.MembershipId)
                .Where(id => id is { } mid && mid != Guid.Empty)
                .Select(id => id!.Value)
                .ToHashSet()
            : [];
        IReadOnlyList<WorkspaceFailureRow> hiddenFailures = group is null
            ? []
            : group.WorkspaceFailures.Where(item => !shownMemberIds.Contains(item.MembershipId)).ToArray();
        SyncCollection(HiddenWorkspaceFailures, hiddenFailures);
        SetProperty(ref hasHiddenWorkspaceFailures, HasHiddenWorkspaceFailures, nameof(HasHiddenWorkspaceFailures));

        var nextColumns = visible.Length == 0 ? 1 : visible.Length;
        var nextBandWidth = visible.Length == 0 ? double.NaN : ComputeBandWidth(effectiveWidth);

        if (nextColumns != columns)
        {
            columns = nextColumns;
            OnPropertyChanged(nameof(Columns));
        }

        if (!(double.IsNaN(nextBandWidth) && double.IsNaN(bandWidth))
            && (double.IsNaN(nextBandWidth) != double.IsNaN(bandWidth) || Math.Abs(nextBandWidth - bandWidth) >= 0.5))
        {
            bandWidth = nextBandWidth;
            OnPropertyChanged(nameof(BandWidth));
        }

        SetProperty(ref hasRows, HasRows, nameof(HasRows));
    }

    private void WatchRows(IReadOnlyList<ActivityRowViewModel> current)
    {
        foreach (var row in current)
        {
            if (watched.Add(row)) row.PropertyChanged += OnRowChanged;
        }

        foreach (var row in watched.Where(row => !current.Contains(row)).ToArray())
        {
            row.PropertyChanged -= OnRowChanged;
            watched.Remove(row);
        }
    }

    private static void SyncCollection<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        if (desired.Count == target.Count && desired.Select((row, index) => EqualityComparer<T>.Default.Equals(row, target[index])).All(same => same)) return;
        for (var index = target.Count - 1; index >= 0; index--)
            if (!desired.Contains(target[index])) target.RemoveAt(index);
        for (var index = 0; index < desired.Count; index++)
        {
            var at = target.IndexOf(desired[index]);
            if (at < 0) target.Insert(index, desired[index]);
            else if (at != index) target.Move(at, index);
        }
    }

    private static int ComputeCapacity(int totalRows, double width)
    {
        if (totalRows <= 0) return 0;
        var maxSlots = Math.Min(ActivityBarViewModel.MaxRows, totalRows);
        if (double.IsNaN(width) || width <= 0) return maxSlots;
        for (var slots = maxSlots; slots >= 1; slots--)
        {
            if (slots * PillSlotWidth <= width + 0.5) return slots;
        }

        return 1;
    }

    private static double ComputeBandWidth(double width)
    {
        if (double.IsNaN(width) || width <= 0) return double.NaN;
        return Math.Floor(width);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        model.AllRows.CollectionChanged -= OnRowsChanged;
        model.Rows.CollectionChanged -= OnRowsChanged;
        model.PropertyChanged -= OnModelChanged;
        if (group is not null)
        {
            group.Thinking.Cleared -= OnGroupActivityChanged;
            group.Work.Changed -= OnWorkChanged;
            group.PropertyChanged -= OnGroupPropertyChanged;
            group.WorkspaceFailuresChanged -= OnGroupActivityChanged;
        }
        WatchTurnControls(null);
        foreach (var row in watched) row.PropertyChanged -= OnRowChanged;
        watched.Clear();
    }
}
