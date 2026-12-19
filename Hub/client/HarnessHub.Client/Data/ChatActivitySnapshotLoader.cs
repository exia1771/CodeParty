using System.Collections.Specialized;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Data;

/// <summary>
/// Event-driven desktop reader for <see cref="HarnessHub.Contracts.IAdminService.GetChatActivitySnapshotsAsync"/>.
/// Consumes Sol's official <see cref="ChatActivitySnapshotQuery"/> / <see cref="ChatActivitySnapshotPage"/> DTOs
/// gated by <see cref="ServiceGateway.SupportsChatActivitySnapshots"/> with zero duplicate client DTOs.
/// <list type="bullet">
/// <item><description>Separates durable history pagination (<c>IncludeHistory=true</c>, <c>BeforeSequence</c>/<c>AfterSequence</c>, <c>NextSequence</c>, <c>HasMore</c>) from on-demand <c>Turns</c> detail reads (<c>IncludeHistory=false</c>) so detail sequences never corrupt history cursors.</description></item>
/// <item><description>Drains incremental continuation pages along <c>NextSequence</c> while <c>HasMore</c> is true, never skipping intermediate unread history.</description></item>
/// <item><description>Checks gateway generation before <c>endpointUnsupported</c>, enforces branch / clear-history fences, and issues zero RPCs against older Hubs lacking <c>chat_activity_snapshots</c>.</description></item>
/// </list>
/// </summary>
public sealed class ChatActivitySnapshotLoader : IDisposable
{
    private const int MaxIncrementalPagesPerRefresh = 20;
    private const int HistoricalTurnsPerReport = 24;
    private static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(150);

    private enum PageKind
    {
        InitialHistory,
        OlderHistory,
        IncrementalHistory,
        DetailOnly
    }

    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly GroupViewModel group;
    private readonly DispatcherTimer coalesceTimer;
    private readonly CancellationTokenSource lifetime = new();

    private readonly HashSet<(Guid MembershipId, string ActionId)> queriedTurns = [];

    private long lastGatewayGeneration;
    private bool endpointUnsupported;
    private Guid? trackedBranchId;
    private int generation;
    private bool initialLoaded;
    private long? oldestHistorySequence;
    private long afterHistorySequence;
    private bool hasMoreHistory;
    private bool paused = true;
    private bool busy;
    private Task? inFlight;
    private bool again;
    private bool pendingDetailRefresh;
    private bool pendingRuntimeRefresh;
    private int historyReviewIndex;
    private readonly HashSet<(Guid MembershipId, string ActionId)> previousActive = [];
    private bool disposed;

    public ChatActivitySnapshotLoader(ServiceGateway gateway, Guid projectId, GroupViewModel group, Dispatcher dispatcher)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.group = group;
        lastGatewayGeneration = gateway.Generation;

        coalesceTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = CoalesceDelay };
        coalesceTimer.Tick += (_, _) =>
        {
            coalesceTimer.Stop();
            _ = RefreshAsync();
        };

        group.TimelineItems.CollectionChanged += OnCollectionChanged;
        group.Activity.AllRows.CollectionChanged += OnCollectionChanged;
    }

    /// <summary>The currently viewed branch; null when the Hub has no branch scope.</summary>
    public Func<Guid?>? ShownBranch { get; set; }

    /// <summary>Raised whenever <see cref="HasMoreHistory"/> changes so the real history edge stays synchronized.</summary>
    public event EventHandler? HistoryStateChanged;

    /// <summary>Number of RPC requests sent (diagnostics &amp; checks).</summary>
    public int Reads { get; private set; }

    /// <summary>True when older durable turn observations exist beyond <see cref="OldestSequence"/>.</summary>
    public bool HasMoreHistory => hasMoreHistory;

    /// <summary>Coverage reported by the Hub (always "partial" per contract).</summary>
    public string Coverage { get; private set; } = "partial";

    /// <summary>Lowest durable observation sequence paged so far, or null before first non-empty history page.</summary>
    public long? OldestSequence => oldestHistorySequence;

    /// <summary>Highest durable observation sequence confirmed along the incremental history cursor.</summary>
    public long AfterHistorySequence => afterHistorySequence;

    public bool IsSupported
    {
        get
        {
            SyncGatewayGeneration();
            return gateway.SupportsChatActivitySnapshots && !endpointUnsupported;
        }
    }

    public void SetPaused(bool value)
    {
        if (paused == value) return;
        paused = value;
        if (paused)
        {
            coalesceTimer.Stop();
            generation++;
            return;
        }
        RequestRefresh(refreshKnownTurns: true);
    }

    /// <summary>Branch switch: discard old cursors and in-flight responses, then schedule fresh snapshot reads.</summary>
    public void Restart()
    {
        generation++;
        coalesceTimer.Stop();
        ResetCursors();
        trackedBranchId = ShownBranch?.Invoke();
        if (!paused && !disposed) RequestRefresh(refreshKnownTurns: true);
    }

    /// <summary>Branch history cleared: drop pre-clear cached snapshots and cursors for that branch.</summary>
    public void ResetForHistoryClear(Guid branchId)
    {
        generation++;
        coalesceTimer.Stop();
        ResetCursors();
        group.DefaultTurnAnchorResolver.ClearBranch(branchId);
        group.RefreshChatStream();
        if (!paused && !disposed) RequestRefresh(refreshKnownTurns: true);
    }

    /// <summary>Reconnect / resync: re-check gateway capability and refresh active/known turn details.</summary>
    public void OnReconnect()
    {
        SyncGatewayGeneration();
        queriedTurns.Clear();
        pendingDetailRefresh = true;
        if (!paused && !disposed) RequestRefresh(refreshKnownTurns: true);
    }

    /// <summary>Schedules a coalesced snapshot history / detail refresh.</summary>
    public void RequestRefresh(bool refreshKnownTurns = false)
    {
        if (disposed || paused || lifetime.IsCancellationRequested) return;
        if (refreshKnownTurns) pendingDetailRefresh = true;
        if (busy)
        {
            again = true;
            return;
        }
        if (!coalesceTimer.IsEnabled) coalesceTimer.Start();
    }

    // Receiver heartbeats can arrive together for every active member. Keep
    // current details hot without requesting the entire branch on every report.
    internal void RequestRuntimeRefresh()
    {
        if (disposed || paused) return;
        pendingRuntimeRefresh = true;
        RequestRefresh();
    }

    /// <summary>Immediately runs pending snapshot history + turn-detail reads (deterministic entry for checks).</summary>
    public async Task FlushAsync(bool refreshKnownTurns = false, CancellationToken cancellationToken = default)
    {
        coalesceTimer.Stop();
        if (refreshKnownTurns) pendingDetailRefresh = true;
        if (inFlight is { IsCompleted: false } current)
        {
            try { await current.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { return; }
        }
        await RefreshAsync(cancellationToken);
    }

    /// <summary>Walks older durable turn observations backward using <c>BeforeSequence</c> / <c>NextSequence</c>.</summary>
    public async Task<bool> LoadOlderAsync(CancellationToken externalToken = default, bool throwOnError = false)
    {
        if (disposed || paused || lifetime.IsCancellationRequested || externalToken.IsCancellationRequested)
            return false;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, externalToken);
        var token = linked.Token;

        // Wait for any in-flight refresh so user-triggered older-history clicks are never silently dropped.
        while (inFlight is { IsCompleted: false } current)
        {
            try
            {
                await current.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                if (throwOnError) throw;
                return false;
            }
        }

        if (disposed || paused || token.IsCancellationRequested) return false;
        SyncGatewayGeneration();
        if (!gateway.SupportsChatActivitySnapshots || endpointUnsupported)
        {
            SetHasMoreHistory(false);
            return false;
        }
        if (!hasMoreHistory || oldestHistorySequence is not { } before || before <= 1)
            return false;

        var branch = ShownBranch?.Invoke();
        if (branch is not { } branchId || branchId == Guid.Empty) return false;

        busy = true;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inFlight = gate.Task;
        var capturedGeneration = generation;
        var capturedGatewayGen = gateway.Generation;
        try
        {
            Reads++;
            var query = new ChatActivitySnapshotQuery
            {
                IncludeHistory = true,
                IncludeContext = gateway.SupportsChatActivitySnapshotContext,
                BeforeSequence = before,
                Limit = 100
            };
            var page = await gateway.AdminAsync(
                capturedGatewayGen, token,
                admin => admin.GetChatActivitySnapshotsAsync(projectId, branchId, query, token));

            if (IsStale(capturedGeneration, capturedGatewayGen, branchId, token)
                || page.ProjectId != projectId || page.BranchId != branchId)
            {
                return false;
            }

            ApplyPageState(page, PageKind.OlderHistory, beforeCursor: before);
            return true;
        }
        catch (HarnessHubBusinessException ex) when (ex.Code == BusinessErrorCodes.UnsupportedCapability)
        {
            if (capturedGatewayGen == gateway.Generation)
            {
                endpointUnsupported = true;
                SetHasMoreHistory(false);
            }
            return false;
        }
        catch (Exception ex) when (ex is NotImplementedException or NotSupportedException or MissingMethodException)
        {
            if (capturedGatewayGen == gateway.Generation)
            {
                endpointUnsupported = true;
                SetHasMoreHistory(false);
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            if (throwOnError) throw;
            return false;
        }
        catch (Exception)
        {
            if (throwOnError) throw;
            return false;
        }
        finally
        {
            busy = false;
            inFlight = null;
            gate.TrySetResult();
            if (again && !disposed && !paused && !lifetime.IsCancellationRequested)
            {
                again = false;
                RequestRefresh();
            }
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) => RequestRefresh();

    private void SetHasMoreHistory(bool value)
    {
        if (hasMoreHistory == value) return;
        hasMoreHistory = value;
        HistoryStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ResetCursors()
    {
        initialLoaded = false;
        oldestHistorySequence = null;
        afterHistorySequence = 0;
        SetHasMoreHistory(false);
        Coverage = "partial";
        queriedTurns.Clear();
        pendingDetailRefresh = false;
        pendingRuntimeRefresh = false;
        historyReviewIndex = 0;
        previousActive.Clear();
    }

    private void SyncGatewayGeneration()
    {
        var currentGen = gateway.Generation;
        if (currentGen == lastGatewayGeneration) return;
        lastGatewayGeneration = currentGen;
        endpointUnsupported = false;
        generation++;
        ResetCursors();
        group.DefaultTurnAnchorResolver.ClearAll();
    }

    private async Task RefreshAsync(CancellationToken externalToken = default)
    {
        if (disposed || paused || lifetime.IsCancellationRequested || externalToken.IsCancellationRequested) return;
        if (busy)
        {
            again = true;
            return;
        }

        SyncGatewayGeneration();
        if (!gateway.SupportsChatActivitySnapshots || endpointUnsupported) return;

        var branch = ShownBranch?.Invoke();
        if (branch is not { } branchId || branchId == Guid.Empty) return;

        if (trackedBranchId != branchId)
        {
            trackedBranchId = branchId;
            ResetCursors();
        }

        busy = true;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inFlight = gate.Task;
        var capturedGeneration = generation;
        var capturedGatewayGen = gateway.Generation;
        var refreshDetails = pendingDetailRefresh;
        pendingDetailRefresh = false;
        var runtime = pendingRuntimeRefresh;
        pendingRuntimeRefresh = false;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, externalToken);
            var token = linked.Token;
            var freshlyReadTurns = new HashSet<(Guid MembershipId, string ActionId)>();

            // 1. Durable history stream (strictly separate from on-demand Turns detail reads).
            if (!initialLoaded)
            {
                var initialQuery = new ChatActivitySnapshotQuery
                {
                    IncludeHistory = true,
                    IncludeContext = gateway.SupportsChatActivitySnapshotContext,
                    Limit = 100
                };
                Reads++;
                var page = await gateway.AdminAsync(
                    capturedGatewayGen, token,
                    admin => admin.GetChatActivitySnapshotsAsync(projectId, branchId, initialQuery, token));

                if (IsStale(capturedGeneration, capturedGatewayGen, branchId, token)) return;
                if (page.ProjectId == projectId && page.BranchId == branchId)
                {
                    RecordReturnedTurns(page, freshlyReadTurns);
                    ApplyPageState(page, PageKind.InitialHistory);
                }
            }
            else
            {
                // Drain incremental continuation pages along NextSequence until HasMore is false.
                var pagesRead = 0;
                while (pagesRead < MaxIncrementalPagesPerRefresh)
                {
                    if (IsStale(capturedGeneration, capturedGatewayGen, branchId, token)) return;
                    var cursorBefore = afterHistorySequence;
                    var incrementalQuery = new ChatActivitySnapshotQuery
                    {
                        IncludeHistory = true,
                        IncludeContext = gateway.SupportsChatActivitySnapshotContext,
                        AfterSequence = cursorBefore,
                        Limit = 100
                    };
                    Reads++;
                    var page = await gateway.AdminAsync(
                        capturedGatewayGen, token,
                        admin => admin.GetChatActivitySnapshotsAsync(projectId, branchId, incrementalQuery, token));

                    if (IsStale(capturedGeneration, capturedGatewayGen, branchId, token)) return;
                    if (page.ProjectId != projectId || page.BranchId != branchId) break;

                    RecordReturnedTurns(page, freshlyReadTurns);
                    ApplyPageState(page, PageKind.IncrementalHistory);
                    pagesRead++;

                    if (!page.HasMore) break;
                    if (page.NextSequence is not { } nextAfter || nextAfter <= cursorBefore) break;
                    if (pagesRead == MaxIncrementalPagesPerRefresh) again = true;
                }
            }

            // 2. On-demand turn details (IncludeHistory=false, chunked to MaxReferences=200).
            // Never mutates durable history cursors even when returned items carry higher/lower Sequences.
            var turnsToQuery = GatherTurnRefs(branchId, refreshDetails, runtime, freshlyReadTurns);
            var maxRefs = ChatActivitySnapshotQuery.MaxReferences;
            var offset = 0;
            while (offset < turnsToQuery.Count)
            {
                if (IsStale(capturedGeneration, capturedGatewayGen, branchId, token)) return;
                var chunk = Slice(turnsToQuery, ref offset, maxRefs);
                var detailQuery = new ChatActivitySnapshotQuery
                {
                    IncludeHistory = false,
                    IncludeContext = gateway.SupportsChatActivitySnapshotContext,
                    Limit = 100,
                    Turns = chunk
                };

                Reads++;
                var detailPage = await gateway.AdminAsync(
                    capturedGatewayGen, token,
                    admin => admin.GetChatActivitySnapshotsAsync(projectId, branchId, detailQuery, token));

                if (IsStale(capturedGeneration, capturedGatewayGen, branchId, token)) return;
                if (detailPage.ProjectId == projectId && detailPage.BranchId == branchId)
                {
                    foreach (var turn in chunk) queriedTurns.Add((turn.MembershipId, turn.ActionId));
                    ApplyPageState(detailPage, PageKind.DetailOnly);
                }
            }
        }
        catch (HarnessHubBusinessException ex) when (ex.Code == BusinessErrorCodes.UnsupportedCapability)
        {
            if (capturedGatewayGen == gateway.Generation)
            {
                endpointUnsupported = true;
                SetHasMoreHistory(false);
            }
        }
        catch (Exception ex) when (ex is NotImplementedException or NotSupportedException or MissingMethodException)
        {
            if (capturedGatewayGen == gateway.Generation)
            {
                endpointUnsupported = true;
                SetHasMoreHistory(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            busy = false;
            inFlight = null;
            gate.TrySetResult();
            if (again && !disposed && !paused && !lifetime.IsCancellationRequested)
            {
                again = false;
                RequestRefresh();
            }
        }
    }

    private void RecordReturnedTurns(ChatActivitySnapshotPage page, HashSet<(Guid MembershipId, string ActionId)> freshlyRead)
    {
        foreach (var item in page.Items)
        {
            var key = (item.Attribution.MembershipId, item.Attribution.ActionId);
            freshlyRead.Add(key);
            queriedTurns.Add(key);
        }
    }

    private bool IsStale(int capturedGeneration, long capturedGatewayGen, Guid branchId, CancellationToken token) =>
        disposed || paused || capturedGeneration != generation || capturedGatewayGen != gateway.Generation
        || ShownBranch?.Invoke() != branchId || token.IsCancellationRequested;

    private void ApplyPageState(ChatActivitySnapshotPage page, PageKind kind, long? beforeCursor = null)
    {
        Coverage = string.IsNullOrWhiteSpace(page.Coverage) ? "partial" : page.Coverage;

        switch (kind)
        {
            case PageKind.InitialHistory:
                initialLoaded = true;
                oldestHistorySequence = page.NextSequence;
                // Descending initial history starts at the branch's latest durable observation;
                // never derive either cursor from item.Sequence values in page.Items.
                afterHistorySequence = Math.Max(afterHistorySequence, page.LatestSequence);
                SetHasMoreHistory(page.HasMore && oldestHistorySequence is > 1);
                break;

            case PageKind.OlderHistory:
                if (page.NextSequence is { } nextOlder && (beforeCursor is null || nextOlder < beforeCursor.Value))
                {
                    oldestHistorySequence = oldestHistorySequence is { } current
                        ? Math.Min(current, nextOlder)
                        : nextOlder;
                    SetHasMoreHistory(page.HasMore && oldestHistorySequence is > 1);
                }
                else
                {
                    SetHasMoreHistory(false);
                }
                break;

            case PageKind.IncrementalHistory:
                // Ascending AfterSequence history: advance strictly from page.NextSequence,
                // never from page.LatestSequence or item.Sequence values in page.Items.
                if (page.NextSequence is { } nextAfter)
                    afterHistorySequence = Math.Max(afterHistorySequence, nextAfter);
                break;

            case PageKind.DetailOnly:
                // On-demand Turns detail chunks never alter durable history cursors.
                break;
        }

        if (group.DefaultTurnAnchorResolver.ApplySnapshotPage(page))
            group.RefreshChatStream();
    }

    private List<ActivityTurnRef> GatherTurnRefs(
        Guid branchId,
        bool includeAlreadyQueried,
        bool runtime,
        HashSet<(Guid MembershipId, string ActionId)> exclude)
    {
        var seen = new HashSet<(Guid MembershipId, string ActionId)>();
        var list = new List<ActivityTurnRef>();

        void Add(Guid? membershipId, string? actionId, bool force)
        {
            if (membershipId is not { } mem || mem == Guid.Empty) return;
            var action = actionId?.Trim();
            if (!ActivityAttributionLoader.IsValidActionId(action)) return;
            var key = (mem, action!);
            if (exclude.Contains(key)) return;
            if (!includeAlreadyQueried && !force && queriedTurns.Contains(key)) return;
            if (seen.Add(key))
                list.Add(new ActivityTurnRef(mem, action!));
        }

        // Fetch the previous targets once more when a receiver advances to a new
        // execution before its final sample has appeared in the incremental page.
        if (runtime)
        {
            foreach (var previous in previousActive) Add(previous.MembershipId, previous.ActionId, true);
            previousActive.Clear();
        }
        void Active(Guid? membershipId, string? actionId)
        {
            if (membershipId is { } id && actionId is not null) previousActive.Add((id, actionId));
            Add(membershipId, actionId, runtime);
        }
        foreach (var member in group.Members)
        {
            Active(member.MembershipId, member.Receiver.ActiveTurn?.ActionId);
            Add(member.MembershipId, member.Receiver.LastOutcome?.ActionId, runtime);
        }
        if (group.IsDirect && group.DirectFriend is { } direct)
        {
            Active(direct.MembershipId, direct.Receiver.ActiveTurn?.ActionId);
            Add(direct.MembershipId, direct.Receiver.LastOutcome?.ActionId, runtime);
        }
        if (group.TurnControls is { } controls)
        {
            foreach (var target in controls.Targets)
                Active(target.View.MembershipId, target.View.ActiveTurn.ActionId);
        }

        // AfterSequence discovers new turns, but late plan/usage details on an
        // existing turn retain its sequence. Rotate through those known turns.
        // New references and explicit full refreshes never wait for the rotation.
        var confirmed = group.DefaultTurnAnchorResolver.GetConfirmedTurns(branchId);
        var count = runtime && !includeAlreadyQueried ? Math.Min(confirmed.Count, HistoricalTurnsPerReport) : 0;
        for (var i = 0; i < confirmed.Count; i++)
        {
            var turn = confirmed[(historyReviewIndex + i) % confirmed.Count];
            Add(turn.MembershipId, turn.ActionId, i < count);
        }
        if (confirmed.Count != 0) historyReviewIndex = (historyReviewIndex + count) % confirmed.Count;

        return list;
    }

    private static List<T> Slice<T>(List<T> source, ref int offset, int max)
    {
        if (offset >= source.Count) return [];
        var count = Math.Min(max, source.Count - offset);
        var batch = source.GetRange(offset, count);
        offset += count;
        return batch;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        coalesceTimer.Stop();
        group.TimelineItems.CollectionChanged -= OnCollectionChanged;
        group.Activity.AllRows.CollectionChanged -= OnCollectionChanged;
        try { lifetime.Cancel(); } catch { }
        lifetime.Dispose();
    }
}
