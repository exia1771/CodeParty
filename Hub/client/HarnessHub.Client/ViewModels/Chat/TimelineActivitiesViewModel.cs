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
    private readonly CancellationTokenSource lifetime = new();
    private long oldest = long.MaxValue;
    private long newest;
    private int generation;
    private bool busy;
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

    /// <summary>True when the last applied page walked older history and should keep the reader's viewport.</summary>
    public bool LastChangePrepended { get; private set; }

    /// <summary>Raised after a page is applied or the collection is reset.</summary>
    public event Action? Changed;

    public void Start()
    {
        if (disposed || active || !IsSupported) return;
        active = true;
        timer?.Start();
        _ = RefreshAsync(initial: true);
    }

    public void Stop()
    {
        active = false;
        timer?.Stop();
        generation++;
    }

    /// <summary>Branch or clear reset: discard the old cursors and any in-flight page before the first read.</summary>
    public void Reset()
    {
        generation++;
        busy = false;
        oldest = long.MaxValue;
        newest = 0;
        HasMoreHistory = false;
        Coverage = "partial";
        LastChangePrepended = false;
        Items.Clear();
        Changed?.Invoke();
        if (active) _ = RefreshAsync(initial: true);
    }

    public async Task LoadOlderAsync()
    {
        if (!active || busy || !HasMoreHistory) return;
        var branch = branchId();
        if (branch is not { } id) return;
        var version = generation;
        busy = true;
        try
        {
            var page = await gateway.AdminAsync(admin => admin.GetTimelineActivitiesAsync(projectId, id,
                new TimelineActivityQuery(BeforeSequence: oldest, Limit: TimelineActivityLimits.MaxPageSize)));
            if (version == generation) Apply(page, prepend: true);
        }
        catch (Exception)
        {
            // Keep the rows already read; the next activation can retry.
        }
        finally
        {
            busy = false;
        }
    }

    public void ApplyPage(TimelineActivityPage page) => Apply(page, prepend: false);

    /// <summary>Initial page uses no cursor; later reads use the largest observed sequence.</summary>
    private async Task RefreshAsync(bool initial = false)
    {
        if (!active || busy || disposed) return;
        var branch = branchId();
        if (branch is not { } id) return;
        var version = generation;
        busy = true;
        try
        {
            var query = initial || newest == 0
                ? new TimelineActivityQuery(Limit: TimelineActivityLimits.MaxPageSize)
                : new TimelineActivityQuery(AfterSequence: newest, Limit: TimelineActivityLimits.MaxPageSize);
            var page = await gateway.AdminAsync(admin => admin.GetTimelineActivitiesAsync(projectId, id, query));
            if (version == generation) Apply(page, prepend: false, initial: initial);
        }
        catch (Exception)
        {
            // A silent read failure keeps the last known rows; the timer backs off naturally.
        }
        finally
        {
            busy = false;
        }
    }

    private void Apply(TimelineActivityPage page, bool prepend, bool initial = false)
    {
        if (page.ProjectId != projectId || page.BranchId != branchId()) return;
        Coverage = string.IsNullOrWhiteSpace(page.Coverage) ? "partial" : page.Coverage;
        if (prepend) HasMoreHistory = page.HasMore;
        else if (initial && page.Items.Count > 0) HasMoreHistory = page.HasMore;

        foreach (var item in page.Items)
        {
            var existing = Items.FirstOrDefault(row => row.View.ActivityId == item.ActivityId);
            if (existing is not null)
            {
                if (item.Sequence > existing.View.Sequence)
                {
                    var index = Items.IndexOf(existing);
                    Items[index] = new ChatListActivityRowViewModel(item) { IsExpanded = existing.IsExpanded };
                }
                continue;
            }
            Items.Add(new ChatListActivityRowViewModel(item));
        }

        var ordered = Items.Select((row, index) => (row, index))
            .OrderBy(item => item.row.StartedAt)
            .ThenBy(item => item.row.View.Sequence)
            .Select(item => item.row)
            .ToArray();
        if (!ordered.SequenceEqual(Items))
        {
            Items.Clear();
            foreach (var row in ordered) Items.Add(row);
        }

        if (Items.Count > 0)
        {
            oldest = Items.Min(row => row.View.Sequence);
            newest = Math.Max(newest, Items.Max(row => row.View.Sequence));
        }
        if (initial) newest = Math.Max(newest, page.LatestSequence);
        if (page.NextSequence is { } next)
        {
            if (prepend) oldest = Math.Min(oldest, next);
            else newest = Math.Max(newest, next);
        }
        LastChangePrepended = prepend;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        disposed = true;
        Stop();
        lifetime.Cancel();
        timer?.Stop();
        Items.Clear();
    }
}
