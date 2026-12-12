using System.Collections.ObjectModel;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// Bounded desktop reader for the timeline-activity contract. It keeps the two cursors apart:
/// history walks <c>NextSequence</c> down, increments walk the largest observed sequence up, and
/// <c>LatestSequence</c> is only the high-water mark. A branch clear resets everything instead of
/// upserting old observations into the new history.
/// </summary>
public sealed class TimelineActivitiesViewModel : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly Func<Guid?> branchId;
    private readonly DispatcherTimer? timer;
    private long oldest = long.MaxValue;
    private long newest;
    private int generation;
    private bool refreshing;
    private bool loadingOlder;
    private bool active;
    private bool disposed;

    public TimelineActivitiesViewModel(ServiceGateway gateway, Guid projectId, Func<Guid?> branchId)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.branchId = branchId;
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Interval };
        timer.Tick += (_, _) => _ = RefreshAsync();
    }

    public ObservableCollection<ChatListActivityRowViewModel> Items { get; } = [];

    public bool IsSupported => gateway.SupportsTimelineActivities;

    public bool HasMoreHistory { get; private set; }

    public string Coverage { get; private set; } = "partial";

    /// <summary>Raised after a page is applied or the collection is reset.</summary>
    public event Action? Changed;

    public void Start()
    {
        if (disposed || active || !IsSupported) return;
        active = true;
        timer?.Start();
        _ = RefreshAsync();
    }

    public void Stop()
    {
        active = false;
        timer?.Stop();
        generation++;
        refreshing = loadingOlder = false;
    }

    /// <summary>Branch or clear reset: discard the old cursors and any in-flight page before the first read.</summary>
    public void Reset()
    {
        generation++;
        refreshing = loadingOlder = false;
        oldest = long.MaxValue;
        newest = 0;
        HasMoreHistory = false;
        Coverage = "partial";
        Items.Clear();
        Changed?.Invoke();
        if (active) _ = RefreshAsync();
    }

    public async Task LoadOlderAsync(CancellationToken cancellationToken = default)
    {
        if (!active || loadingOlder || !HasMoreHistory || branchId() is not { } id) return;
        var version = generation;
        loadingOlder = true;
        try
        {
            // History and polling walk independent cursors. Do not drop a user's click during a poll.
            var page = await gateway.AdminAsync(gateway.Generation, cancellationToken, admin =>
                admin.GetTimelineActivitiesAsync(projectId, id,
                    new TimelineActivityQuery(BeforeSequence: oldest, Limit: TimelineActivityLimits.MaxPageSize), cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (version == generation) Apply(page, prepend: true);
        }
        finally
        {
            if (version == generation) loadingOlder = false;
        }
    }

    public void ApplyPage(TimelineActivityPage page) => Apply(page, prepend: false);

    /// <summary>Initial page uses no cursor; later reads use the largest observed sequence.</summary>
    internal async Task RefreshAsync()
    {
        if (!active || refreshing || disposed || branchId() is not { } id) return;
        var version = generation;
        refreshing = true;
        try
        {
            while (version == generation)
            {
                var after = newest;
                var query = new TimelineActivityQuery(AfterSequence: after == 0 ? null : after, Limit: TimelineActivityLimits.MaxPageSize);
                var page = await gateway.AdminAsync(admin => admin.GetTimelineActivitiesAsync(projectId, id, query));
                if (version != generation) return;
                Apply(page, prepend: false, initial: after == 0);
                // HasMore on the descending first page points into history, not the live tail.
                if (after == 0 || !page.HasMore || newest <= after) break;
            }
        }
        catch (Exception)
        {
            // A silent read failure keeps the last known rows; the timer backs off naturally.
        }
        finally
        {
            if (version == generation) refreshing = false;
        }
    }

    private void Apply(TimelineActivityPage page, bool prepend, bool initial = false)
    {
        if (page.ProjectId != projectId || page.BranchId != branchId()) return;
        Coverage = string.IsNullOrWhiteSpace(page.Coverage) ? "partial" : page.Coverage;
        // The raw page boundary may be a superseded version absent from the displayed items.
        if (initial || prepend)
        {
            HasMoreHistory = page.HasMore;
            if (page.NextSequence is { } next) oldest = Math.Min(oldest, next);
            else if (page.Items.Count > 0) oldest = Math.Min(oldest, page.Items.Min(item => item.Sequence));
        }
        if (!prepend)
        {
            if (page.Items.Count > 0) newest = Math.Max(newest, page.Items.Max(item => item.Sequence));
            if (!initial && page.NextSequence is { } next) newest = Math.Max(newest, next);
        }
        if (page.Items.Count == 0 && !prepend && !initial) return;

        foreach (var item in page.Items)
        {
            var existing = Items.FirstOrDefault(row => row.View.ActivityId == item.ActivityId);
            if (existing is not null)
            {
                existing.FirstSequence = Math.Min(existing.FirstSequence, item.Sequence);
                if (item.Sequence > existing.View.Sequence)
                {
                    var index = Items.IndexOf(existing);
                    Items[index] = new ChatListActivityRowViewModel(item)
                    {
                        FirstSequence = existing.FirstSequence,
                        PlanEntries = existing.PlanEntries,
                        IsExpanded = existing.IsExpanded
                    };
                }
                continue;
            }
            Items.Add(new ChatListActivityRowViewModel(item));
        }

        var ordered = Items.OrderBy(row => row.StartedAt).ThenBy(row => row.FirstSequence).ToArray();
        if (!ordered.SequenceEqual(Items))
        {
            Items.Clear();
            foreach (var row in ordered) Items.Add(row);
        }

        Changed?.Invoke();
    }

    public void Dispose()
    {
        disposed = true;
        Stop();
        Items.Clear();
    }
}
