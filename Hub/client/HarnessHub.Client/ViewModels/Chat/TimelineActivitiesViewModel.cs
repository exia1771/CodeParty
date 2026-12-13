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

    // Null indicates a structural change. Revisions map the previously displayed
    // observations to replacements without retaining a second copy of the feed.
    internal event Action<IReadOnlyDictionary<TimelineActivityView, TimelineActivityView>?>? PageApplied;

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
        PageApplied?.Invoke(null);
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
            var before = oldest;
            var page = await gateway.AdminAsync(gateway.Generation, cancellationToken, async admin =>
                Prepare(await admin.GetTimelineActivitiesAsync(projectId, id,
                    new TimelineActivityQuery(BeforeSequence: before, Limit: TimelineActivityLimits.MaxPageSize), cancellationToken)));
            cancellationToken.ThrowIfCancellationRequested();
            if (version == generation) Apply(page, prepend: true);
        }
        finally
        {
            if (version == generation) loadingOlder = false;
        }
    }

    public void ApplyPage(TimelineActivityPage page) => Apply(Prepare(page), prepend: false);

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
                var batch = await gateway.AdminAsync(async admin =>
                    Prepare(await admin.GetTimelineActivitiesAsync(projectId, id, query)));
                if (version != generation) return;
                Apply(batch, prepend: false, initial: after == 0);
                // HasMore on the descending first page points into history, not the live tail.
                if (after == 0 || !batch.Page.HasMore || newest <= after) break;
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

    private sealed record PreparedPage(TimelineActivityPage Page,
        Dictionary<string, (TimelineActivityView Latest, long First)> Rows, long MinSequence, long MaxSequence);

    // ServiceGateway runs the read delegate on the thread pool. Only immutable observations
    // cross this boundary. The visible rows may change while an older page is in flight.
    private static PreparedPage Prepare(TimelineActivityPage page)
    {
        var rows = new Dictionary<string, (TimelineActivityView Latest, long First)>(StringComparer.Ordinal);
        long min = long.MaxValue, max = 0;
        foreach (var item in page.Items)
        {
            min = Math.Min(min, item.Sequence);
            max = Math.Max(max, item.Sequence);
            if (rows.TryGetValue(item.ActivityId, out var prior))
                rows[item.ActivityId] = (item.Sequence > prior.Latest.Sequence ? item : prior.Latest,
                    Math.Min(prior.First, item.Sequence));
            else
                rows.Add(item.ActivityId, (item, item.Sequence));
        }
        return new PreparedPage(page, rows, min, max);
    }

    private void Apply(PreparedPage batch, bool prepend, bool initial = false)
    {
        var page = batch.Page;
        if (page.ProjectId != projectId || page.BranchId != branchId()) return;
        Coverage = string.IsNullOrWhiteSpace(page.Coverage) ? "partial" : page.Coverage;
        // The raw page boundary may be a superseded version absent from the displayed items.
        if (initial || prepend)
        {
            HasMoreHistory = page.HasMore;
            if (page.NextSequence is { } next) oldest = Math.Min(oldest, next);
            else if (page.Items.Count > 0) oldest = Math.Min(oldest, batch.MinSequence);
        }
        if (!prepend)
        {
            if (page.Items.Count > 0) newest = Math.Max(newest, batch.MaxSequence);
            if (!initial && page.NextSequence is { } next) newest = Math.Max(newest, next);
        }
        if (page.Items.Count == 0 && !prepend && !initial) return;

        var indices = new Dictionary<string, int>(Items.Count, StringComparer.Ordinal);
        for (var i = 0; i < Items.Count; i++) indices[Items[i].View.ActivityId] = i;
        var reorder = false;
        Dictionary<TimelineActivityView, TimelineActivityView>? revisions = new(ReferenceEqualityComparer.Instance);
        foreach (var (id, (item, first)) in batch.Rows)
        {
            if (!indices.TryGetValue(id, out var index))
            {
                Items.Add(new ChatListActivityRowViewModel(item) { FirstSequence = first });
                reorder = true;
                revisions = null;
                continue;
            }

            var existing = Items[index];
            reorder |= first < existing.FirstSequence;
            existing.FirstSequence = Math.Min(existing.FirstSequence, first);
            if (item.Sequence <= existing.View.Sequence) continue;
            var replacement = new ChatListActivityRowViewModel(item)
            {
                FirstSequence = existing.FirstSequence,
                PlanEntries = existing.PlanEntries,
                IsExpanded = existing.IsExpanded
            };
            reorder |= replacement.StartedAt != existing.StartedAt;
            var old = existing.View;
            if (old.Kind != "tool" || item.Kind != "tool" || old.MembershipId != item.MembershipId
                || old.AgentId != item.AgentId || old.BranchId != item.BranchId
                || old.SessionKey != item.SessionKey || old.TurnKey != item.TurnKey)
                revisions = null;
            revisions?.Add(old, item);
            Items[index] = replacement;
        }

        if (reorder)
        {
            var ordered = Items.OrderBy(row => row.StartedAt).ThenBy(row => row.FirstSequence).ToArray();
            if (!ordered.SequenceEqual(Items))
            {
                Items.Clear();
                foreach (var row in ordered) Items.Add(row);
            }
        }

        PageApplied?.Invoke(reorder ? null : revisions);
        Changed?.Invoke();
    }

    public void Dispose()
    {
        disposed = true;
        Stop();
        Items.Clear();
    }
}
