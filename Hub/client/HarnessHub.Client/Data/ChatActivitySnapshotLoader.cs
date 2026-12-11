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
/// <item><description>Walks durable turn history via <c>HasMore</c> / <c>NextSequence</c> (<c>BeforeSequence</c> for older, <c>AfterSequence</c> for newer) — never using <c>Sequence</c> as a message position or timestamp.</description></item>
/// <item><description>Requests on-demand turn details via <c>Turns</c> (chunked to <see cref="ChatActivitySnapshotQuery.MaxReferences"/> = 200) because existing observations update plan/outcome/usage without creating a new sequence.</description></item>
/// <item><description>Checks gateway generation before <c>endpointUnsupported</c>, enforces branch / clear-history fences, and issues zero RPCs against older Hubs lacking <c>chat_activity_snapshots</c>.</description></item>
/// </list>
/// </summary>
public sealed class ChatActivitySnapshotLoader : IDisposable
{
    private static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(150);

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
    private long oldestSequence = long.MaxValue;
    private long newestSequence;
    private bool paused = true;
    private bool busy;
    private bool again;
    private bool pendingDetailRefresh;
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

    /// <summary>Number of RPC requests sent (diagnostics &amp; checks).</summary>
    public int Reads { get; private set; }

    /// <summary>True when older durable turn observations exist beyond <see cref="OldestSequence"/>.</summary>
    public bool HasMoreHistory { get; private set; }

    /// <summary>Coverage reported by the Hub (always "partial" per contract).</summary>
    public string Coverage { get; private set; } = "partial";

    /// <summary>Lowest durable observation sequence paged so far, or null before first history page.</summary>
    public long? OldestSequence => oldestSequence < long.MaxValue ? oldestSequence : null;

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

    /// <summary>Immediately runs pending snapshot history + turn-detail reads (deterministic entry for checks).</summary>
    public Task FlushAsync(bool refreshKnownTurns = false, CancellationToken cancellationToken = default)
    {
        coalesceTimer.Stop();
        if (refreshKnownTurns) pendingDetailRefresh = true;
        return RefreshAsync(cancellationToken);
    }

    /// <summary>Walks older durable turn observations backward using <c>BeforeSequence</c> / <c>NextSequence</c>.</summary>
    public async Task<bool> LoadOlderAsync(CancellationToken externalToken = default)
    {
        if (disposed || paused || busy || !HasMoreHistory || oldestSequence <= 1 || oldestSequence == long.MaxValue)
            return false;

        SyncGatewayGeneration();
        if (!gateway.SupportsChatActivitySnapshots || endpointUnsupported) return false;

        var branch = ShownBranch?.Invoke();
        if (branch is not { } branchId || branchId == Guid.Empty) return false;

        busy = true;
        var capturedGeneration = generation;
        var capturedGatewayGen = gateway.Generation;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, externalToken);
            Reads++;
            var query = new ChatActivitySnapshotQuery
            {
                IncludeHistory = true,
                BeforeSequence = oldestSequence,
                Limit = 100
            };
            var page = await gateway.AdminAsync(
                capturedGatewayGen, linked.Token,
                admin => admin.GetChatActivitySnapshotsAsync(projectId, branchId, query, linked.Token));

            if (disposed || paused || capturedGeneration != generation || capturedGatewayGen != gateway.Generation
                || ShownBranch?.Invoke() != branchId || page.ProjectId != projectId || page.BranchId != branchId)
            {
                return false;
            }

            ApplyPageState(page, isOlderHistory: true, isInitialHistory: false);
            return true;
        }
        catch (HarnessHubBusinessException ex) when (ex.Code == BusinessErrorCodes.UnsupportedCapability)
        {
            if (capturedGatewayGen == gateway.Generation)
                endpointUnsupported = true;
            return false;
        }
        catch (Exception ex) when (ex is NotImplementedException or NotSupportedException or MissingMethodException)
        {
            if (capturedGatewayGen == gateway.Generation)
                endpointUnsupported = true;
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            busy = false;
            if (again && !disposed && !paused)
            {
                again = false;
                RequestRefresh();
            }
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) => RequestRefresh();

    private void ResetCursors()
    {
        initialLoaded = false;
        oldestSequence = long.MaxValue;
        newestSequence = 0;
        HasMoreHistory = false;
        Coverage = "partial";
        queriedTurns.Clear();
        pendingDetailRefresh = false;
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
        var capturedGeneration = generation;
        var capturedGatewayGen = gateway.Generation;
        var refreshDetails = pendingDetailRefresh;
        pendingDetailRefresh = false;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, externalToken);
            var token = linked.Token;

            var turnsToQuery = GatherTurnRefs(branchId, includeAlreadyQueried: refreshDetails);
            var maxRefs = ChatActivitySnapshotQuery.MaxReferences;
            var offset = 0;

            // First request: read initial or incremental durable history, piggybacking the first chunk of Turns.
            var needHistory = !initialLoaded || refreshDetails || newestSequence > 0;
            if (needHistory || turnsToQuery.Count > 0)
            {
                var firstChunk = Slice(turnsToQuery, ref offset, maxRefs);
                var query = !initialLoaded
                    ? new ChatActivitySnapshotQuery
                    {
                        IncludeHistory = true,
                        Limit = 100,
                        Turns = firstChunk
                    }
                    : needHistory
                        ? new ChatActivitySnapshotQuery
                        {
                            IncludeHistory = true,
                            AfterSequence = newestSequence,
                            Limit = 100,
                            Turns = firstChunk
                        }
                        : new ChatActivitySnapshotQuery
                        {
                            IncludeHistory = false,
                            Limit = 100,
                            Turns = firstChunk
                        };

                Reads++;
                var page = await gateway.AdminAsync(
                    capturedGatewayGen, token,
                    admin => admin.GetChatActivitySnapshotsAsync(projectId, branchId, query, token));

                if (IsStale(capturedGeneration, capturedGatewayGen, branchId, token)) return;
                if (page.ProjectId == projectId && page.BranchId == branchId)
                {
                    foreach (var turn in firstChunk) queriedTurns.Add((turn.MembershipId, turn.ActionId));
                    ApplyPageState(page, isOlderHistory: false, isInitialHistory: !initialLoaded);
                }

                // Drain any remaining >200 known turn references via IncludeHistory=false detail chunks.
                while (offset < turnsToQuery.Count)
                {
                    if (IsStale(capturedGeneration, capturedGatewayGen, branchId, token)) return;
                    var chunk = Slice(turnsToQuery, ref offset, maxRefs);
                    var detailQuery = new ChatActivitySnapshotQuery
                    {
                        IncludeHistory = false,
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
                        ApplyPageState(detailPage, isOlderHistory: false, isInitialHistory: false);
                    }
                }
            }
        }
        catch (HarnessHubBusinessException ex) when (ex.Code == BusinessErrorCodes.UnsupportedCapability)
        {
            if (capturedGatewayGen == gateway.Generation)
                endpointUnsupported = true;
        }
        catch (Exception ex) when (ex is NotImplementedException or NotSupportedException or MissingMethodException)
        {
            if (capturedGatewayGen == gateway.Generation)
                endpointUnsupported = true;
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
            if (again && !disposed && !paused && !lifetime.IsCancellationRequested)
            {
                again = false;
                RequestRefresh();
            }
        }
    }

    private bool IsStale(int capturedGeneration, long capturedGatewayGen, Guid branchId, CancellationToken token) =>
        disposed || paused || capturedGeneration != generation || capturedGatewayGen != gateway.Generation
        || ShownBranch?.Invoke() != branchId || token.IsCancellationRequested;

    private void ApplyPageState(ChatActivitySnapshotPage page, bool isOlderHistory, bool isInitialHistory)
    {
        Coverage = string.IsNullOrWhiteSpace(page.Coverage) ? "partial" : page.Coverage;

        if (isInitialHistory)
        {
            initialLoaded = true;
            HasMoreHistory = page.HasMore;
            newestSequence = Math.Max(newestSequence, page.LatestSequence);
            if (page.NextSequence is { } next)
                oldestSequence = Math.Min(oldestSequence, next);
        }
        else if (isOlderHistory)
        {
            HasMoreHistory = page.HasMore;
            if (page.NextSequence is { } next)
                oldestSequence = Math.Min(oldestSequence, next);
        }
        else if (page.NextSequence is { } next)
        {
            newestSequence = Math.Max(newestSequence, next);
        }

        foreach (var item in page.Items)
        {
            if (item.Sequence is { } seq)
            {
                if (isInitialHistory || isOlderHistory)
                    oldestSequence = Math.Min(oldestSequence, seq);
                newestSequence = Math.Max(newestSequence, seq);
            }
        }

        if (group.DefaultTurnAnchorResolver.ApplySnapshotPage(page))
            group.RefreshChatStream();
    }

    private List<ActivityTurnRef> GatherTurnRefs(Guid branchId, bool includeAlreadyQueried)
    {
        var seen = new HashSet<(Guid MembershipId, string ActionId)>();
        var list = new List<ActivityTurnRef>();

        void Add(Guid? membershipId, string? actionId)
        {
            if (membershipId is not { } mem || mem == Guid.Empty) return;
            var action = actionId?.Trim();
            if (!ActivityAttributionLoader.IsValidActionId(action)) return;
            if (!includeAlreadyQueried && queriedTurns.Contains((mem, action!))) return;
            if (seen.Add((mem, action!)))
                list.Add(new ActivityTurnRef(mem, action!));
        }

        // 1. Confirmed turns already discovered via GetActivityAttributionsAsync or prior snapshots.
        foreach (var confirmed in group.DefaultTurnAnchorResolver.GetConfirmedTurns(branchId))
            Add(confirmed.MembershipId, confirmed.ActionId);

        // 2. Active turns & last outcomes on current conversation members.
        foreach (var member in group.Members)
        {
            Add(member.MembershipId, member.Receiver.ActiveTurn?.ActionId);
            Add(member.MembershipId, member.Receiver.LastOutcome?.ActionId);
        }
        if (group.IsDirect && group.DirectFriend is { } direct)
        {
            Add(direct.MembershipId, direct.Receiver.ActiveTurn?.ActionId);
            Add(direct.MembershipId, direct.Receiver.LastOutcome?.ActionId);
        }

        // 3. Active turn-control targets.
        if (group.TurnControls is { } controls)
        {
            foreach (var target in controls.Targets)
                Add(target.View.MembershipId, target.View.ActiveTurn.ActionId);
        }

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
